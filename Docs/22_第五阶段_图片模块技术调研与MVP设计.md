# 第五阶段：图片模块技术调研与 MVP 设计

> 工程：`D:\develop\Projects\AssetRepairTool-Dev`  
> 分支 / 基线：`main` / `3666c17`（`docs: finalize S3 OBJ repair audit and handoff`）  
> Unity：`6000.3.31f1`，Windows 10/11 x64（Mono，离线运行）  
> 编写日期：2026-12-30  
> 性质：**技术调研与设计文档，只分析、不编码**。本文不修改任何业务代码、UXML/USS 或测试；不对 OBJ、音频、天空盒模块做任何设计变更。  
> 前置结论：第四阶段 S3 OBJ 自动修复模块已正式结项；图片模块当前仅具备只读导入、宽高读取与限额预览，三个修复按钮均为界面占位。

---

## 0. 结论摘要

1. **图片模块缺口明确**：现有 `ImageHeaderReader` 只读文件头（PNG 签名 + IHDR、JPEG 到 SOF、BMP 到 DIB 头），**不校验块/段长度字段、CRC、IDAT 压缩流、EOI/IEND 结束标记、像素数据完整性**；三个“修复操作”按钮（修复损坏图片 / 格式转换 / 元数据清理）全部走 `js-placeholder-action` 占位路径。因此“能导入”不等于“图片完整可用”。
2. **MVP 选择“字节级结构检测 + 5 条可证明不改变像素数据的结构修复规则”**：
   - 检测报告：PNG / JPEG / BMP 三种格式的只读结构检测（统一问题代码、等级、位置、**可修复性分类**）；
   - 自动修复（只改结构字段/尾部字节，不重编码、不解码像素）：
     - PNG：`png_strip_trailing_data`（IEND 后多余字节）、`png_fix_chunk_crc`（数据已通过校验的 CRC 错误）、`png_append_iend`（IDAT 流完整但缺 IEND）；
     - JPEG：`jpeg_strip_trailing_data`（EOI 后多余字节）；
     - BMP：`bmp_fix_file_size`（`bfSize` 与文件实际长度不一致）；
   - 其余问题（截断、zlib/Adler-32 错误、非法尺寸、缺失 PLTE、段长度错误、缺 EOI 等）**只检测、不自动修复**，并明确标注“无法可靠恢复”。
3. **不纳入 MVP**：降噪、亮度/对比度、色彩校正等像素内容处理；格式转换；元数据清理；JPEG 截断恢复；任何“解码后重新编码/另存”伪装修复。
4. **零新增第三方依赖**：MVP 全部用纯 C# 自研（PNG/JPEG/BMP 结构解析 + 表驱动 CRC-32 / Adler-32），压缩流校验复用 BCL `System.IO.Compression.DeflateStream`；**不引入 OpenCV、ImageSharp、SkiaSharp 等库**。预计发布体积增量 < 0.5 MB（仅代码增量），相对 400 MB 约束可忽略。
5. **沿用 S3 已验证的工程模式**（检测报告 / 规则注册 / 只读预览 / 门禁复检 / 事务写入 / 写后重新检测与字节等价验证 / 失败清理 / 操作日志 / UI 状态机），但**新建图片领域模型**，不复用 `IModelCodec`、`ModelDocument`、`IModelRepairRule`、`ModelInspectionReport` 等 OBJ/模型领域接口。

---

## 1. 现有工程分析

### 1.1 基线核对

| 项目 | 实测结果 |
|---|---|
| `git rev-parse HEAD` | `3666c173cf07fe437fa37c5365a8c5269622dae5`（`main`） |
| `git status --porcelain` | 空（工作区干净，无未跟踪文件） |
| Unity 版本 | `6000.3.31f1 (52445af23368)`（`ProjectSettings/ProjectVersion.txt`） |
| API 兼容级别 | `apiCompatibilityLevel: 6`（.NET Standard 2.1） |
| 脚本后端 | Mono（`scriptingBackend: {}` 默认；`Build/MonoBleedingEdge` 存在） |
| 包依赖 | `Packages/manifest.json` 仅 Unity 内置模块（含 `com.unity.modules.imageconversion`），**无任何第三方包** |
| 现有构建 | `ProjectSetup.BuildWindows` 输出 `Build/AssetRepairTool.exe`；`Docs/21` 记录最新 `BuildSummary.totalSize = 91,109,967` 字节 |
| 现有测试入口 | `AssetRepairTool.EditorTools.ReaderSelfTest.Run`（`Assets/Editor/ReaderSelfTest.cs`，仅编辑器，不进入 Player） |

### 1.2 逐项代码检查结果

| # | 关注点 | 关键文件 | 现状 | 对图片模块的含义 |
|---|---|---|---|---|
| 1 | 图片模块控制器与页面 | `Assets/Scripts/Modules/ImagePageController.cs`（125 行）、`ModulePageController.cs`、`MainViewController.cs`、`ImagePage.uxml` | 继承 `ModulePageController`；只处理选中项 → 详情文本 + 预览；`OnTaskAction` 对 `.js-placeholder-action` 按钮统一做门禁复检后写占位日志；`MainViewController` 用 4 个参数构造 `ImagePageController` | 可扩展为检测/修复卡片；需要新增构造函数参数注入图片服务；占位按钮不能直接复用为真实入口 |
| 2 | 图片信息读取器 | `Assets/Scripts/Import/ImageHeaderReader.cs`（388 行）、`ImageInfoReader.cs` | 按扩展名分派：PNG 校验 8 字节签名与 IHDR 前 13 字节（**不校验 IHDR CRC、不检查后续块、不检查 IEND、不校验颜色类型/位深组合**）；JPEG 扫描到首个 SOF（**不检查 SOS/EOI/熵数据/尾部**）；BMP 读取 14 + DIB 头（**不检查 bfSize/bfOffBits/像素数据**）；异常统一转错误码 | 导入器是“浅层门禁”，其宽松行为必须保留（否则会改变既有导入测试断言）；**结构检测需要独立的新解析器**，不复用也不修改 `ImageHeaderReader` |
| 3 | AssetData 数据模型 | `AssetItem.cs`、`ImageAssetInfo.cs`、`AssetFormatCatalog.cs`、`ImportErrorCode.cs` | `AssetItem` 持有 `FileSnapshot`；`ImageAssetInfo` 只有 `FormatName/Width/Height/PixelCount`；图片格式目录 `.png/.jpg/.jpeg/.bmp`；`AssetItem` 强制 `Info` 类型兼容 | 图片修复结果不需要写回 `ImageAssetInfo`；输出文件不自动入列表（与 S3 一致）；新增代码只读 `AssetItem`，不改其结构 |
| 4 | AssetImportService | `Assets/Scripts/Services/AssetImportService.cs`（472 行） | 路径规范化 → 存在性 → 大小 → 格式目录 → 去重 → 读取器 → 捕获快照 → 入列表；任一失败不入列表；只读不写盘 | 图片检测/修复只接受已导入的 `AssetItem` 与快照，不绕过导入直接吃任意路径；导入阶段的快照已具备 |
| 5 | 图片预览 | `ImagePreviewLoader.cs`（195 行）、`ImagePreviewDecision` | 仅 PNG/JPG/JPEG；文件 ≤ 8 MB 且像素 ≤ 800 万；同一时间最多 1 张 `Texture2D`；`LoadImage` 失败只影响预览；BMP 不预览；`Evaluate` 不访问磁盘 | 预览限额（8 MB / 8 MP）与检测/修复限额是**两套独立常量**，不能混用；`img_png_header_only_100x80.png` 可以导入并可尝试预览，但实际解码失败——正说明需要结构检测 |
| 6 | 文件快照与复检 | `AssetFileSnapshot.cs`、`AssetFileSnapshotPolicy.cs`、`AssetFileSnapshots.cs`、`AssetFileRecheckService.cs`、`FileRecheckResult.cs` | 导入时记录路径/大小/修改时间，≤ 32 MB 追加 SHA-256；> 32 MB 退化为“大小 + 时间”弱判定；复检只读、不缓存、不写日志 | 直接复用，不改；注意 > 32 MB 图片在门禁只能弱判定，因此修复服务自身必须另做源文件 SHA-256 写前写后校验（同 S3 的 `ModelSourceSnapshot` 思路） |
| 7 | AssetTaskGate | `Assets/Scripts/Services/AssetTaskGate.cs`（106 行） | 四模块共用；未选择/无快照/复检失败均阻止并写日志；成功也写一条“复检通过”日志 | 直接复用：检测与修复执行前必须调用 `CheckBeforeTask(ModuleType.Image, item, taskName)`；只读预览不写日志 |
| 8 | 日志系统 | `LoggingService.cs`、`LogEntry.cs`、`LogPanelView.cs` | 内存环形 200 条；`LogResult` = Success/Info/Placeholder/Warning/Error；类别文本用 `AssetFormatCatalog.GetModuleDisplayName`（“图片处理”） | 直接复用，日志类别固定“图片处理”；预览只读不写日志、执行/门禁/失败写日志，与 S3 一致 |
| 9 | 图片 UXML/USS | `ImagePage.uxml`（111 行）、`Modules.uss`（1218 行） | 页面含 header、列表卡片、预览 + 详情卡片、`修复操作` 占位卡片（3 个 `js-placeholder-action`）；USS 已有完整 `inspect-*` / `repair-*` 样式（S2/S3 沉淀） | 新增“图片结构检测”卡片与“图片结构修复”卡片可直接复用 `card--inspection` / `inspect-*` / `repair-*` 类名；移除“修复损坏图片”占位按钮，其余两个占位保留并如实标注 |
| 10 | 测试体系与构建配置 | `ReaderSelfTest.cs`（9093 行，1239 项断言）、`Tests/TestData/Phase3/Readers/`（114 夹具 + 生成脚本 + 基线）、`ProjectSetup.cs` | 编辑器静态方法自测（非 Unity Test Framework），默认测试目录由 `Application.dataPath` 推导；夹具随仓库归档、`.gitattributes` 保证 `* -text`；构建 `BuildWindows` 输出 `summary.totalSize` | 新增图片夹具放 `Tests/TestData/Phase4/Images/`，沿用 manifest/基线/生成脚本/README 约定；新增测试方法在 `Run()` 注册，保留全部旧断言 |

### 1.3 现有图片模块能力边界与缺口

| 编号 | 现状 | 缺口（本阶段要解决的） |
|---|---|---|
| G1 | 导入时仅读文件头 | 无法发现 CRC 错误、尾部垃圾、缺 IEND/EOI、IDAT 流损坏、块/段长度越界 |
| G2 | `Stage` 层无图片领域模型 | 无检测报告、问题代码、可修复性分类 |
| G3 | 无图片修复规则/服务 | 无预览、执行、写后验证、清理、源文件保护闭环 |
| G4 | 三个修复按钮是占位 | 无真实交互与状态机；文案“检测并尝试恢复头部或数据损坏的图片”过度承诺，需要改写 |
| G5 | `ImagePageController` 未接入检测/修复服务 | `MainViewController` 也未构造图片服务 |
| G6 | `ImageHeaderReader` 对损坏文件仍可能放行（头部合法即 Ready） | 这是“允许导入以进行修复”的合理前提，但需要独立检测来揭示真实状态 |
| G7 | 测试夹具只有 6 个图片正常/失败样例 | 缺少结构损坏矩阵（CRC、长度、截断、异常编码等） |

### 1.4 可复用与不可强行复用的 S3 模式

| 可直接复用（模式/工具） | 说明 |
|---|---|
| `AssetTaskGate` / `IFileRecheckService` / `AssetFileSnapshot` | 通用门禁与快照，无需改动 |
| `LoggingService` | 通用日志 |
| `PathRealPathHelper` | 通用路径真实化/包含判断/非法文件名检查（虽位于 `AssetRepairTool.Model` 命名空间，但属于纯工具，不依赖 OBJ 数据结构） |
| `WindowsSaveFilePicker` / `IFileSavePicker` | 通用原生保存对话框 |
| S3 的“报告存储按 `AssetItem.Id` + `FileSnapshot` 绑定”模式 | 用于 `ImageInspectionReportStore` / `ImageRepairPresenter` 失效逻辑 |
| S3 的 `Presented 状态机 → Flow → Service` 三层拆分 | 用于图片修复 UI 编排 |
| `inspect-*` / `repair-*` USS 样式类 | 图片页直接复用 |

| 不应强行复用 | 原因 |
|---|---|
| `IModelCodec` / `ModelCodecRegistry` / `ModelDocument` / `ModelReadResult` / `ModelWriteResult` | 以“解析成统一文档再写出”为中心，面向 OBJ 网格；图片修复是字节/块级操作，不需要统一像素文档，硬套会产生空实现或语义扭曲 |
| `ModelInspectionReport` / `ModelInspectionIssue` / `ModelCapabilities` / `ModelErrorCode` | 字段与枚举语义绑定模型能力（如 `FidelityLoss`、`WriterIncompatible`）；图片需要独立的 `Repairability` 维度与错误码 |
| `IModelRepairRule` / `ModelRepairRuleResult`（`RemovedCount`） | 模型规则以“删除条目数”为核心；图片规则以“修复的块/字段与字节变化说明”为核心，指标不同 |
| `ModelSourceSnapshot`（OBJ + MTL 多文件） | 图片为单文件，且无依赖库；图片只需单文件快照 + SHA-256 |
| `ObjFileCommitTransaction`（`IObjFileSystem`） | 命名与错误码属模型域；语义（临时文件提交、身份校验、不覆盖、失败清理）可借鉴，但图片应实现独立的、更简单的 `ImageFileCommitTransaction`，避免跨域耦合 |

---

## 2. 技术调研

### 2.1 A. 图片文件结构修复

#### 2.1.1 PNG 结构要点（规范事实）

- 8 字节签名：`89 50 4E 47 0D 0A 1A 0A`。
- 块结构：`length(4, BE，仅数据长度) | type(4, ASCII 字母) | data | crc(4, BE)`；CRC-32 覆盖 `type + data`，多项式 `0xEDB88320`（反射），初值/异或 `0xFFFFFFFF`。
- 首块必须是 `IHDR`（长度 13）：`width(4) | height(4) | bitDepth(1) | colorType(1) | compression(1=0) | filter(1=0) | interlace(1=0/1)`。
- 合法位深/颜色类型组合：`0(灰度): 1/2/4/8/16`，`2(真彩): 8/16`，`3(索引): 1/2/4/8`，`4(灰度+α): 8/16`，`6(真彩+α): 8/16`。
- `PLTE`：索引色（3）必需且在 `IDAT` 前，长度必须为 3 的倍数、1–256 项；真彩/真彩 α 可选；灰度类禁止。
- `IDAT`：至少一个且必须连续；数据为单个 zlib 流（`CMF/FLG` 2 字节 + deflate 数据 + `Adler-32` 4 字节大端；`CM=8`、`CINFO≤7`、`(CMF<<8|FLG)%31==0`、无预设字典）。
- 解压后原始数据：非隔行 = `height × (1 + rowBytes)`，`rowBytes = ceil(width × channels × bitDepth / 8)`，每行首字节为滤波类型 `0–4`；Adam7 隔行（interlace=1）为 7 个 pass 的 `passHeight × (1 + passRowBytes)` 之和（pass 宽高按 7 组起止/步长计算，宽或高为 0 的 pass 跳过）。
- `IEND`：长度 0，必须为最后一块；其后的任何字节都属非规范尾部数据。
- 关键块（critical）：`IHDR/PLTE/IDAT/IEND`；其余为辅助块（`tEXt/zTXt/iTXt/iCCP/pHYs/gAMA/cHRM/sRGB/tIME/...`、APNG 的 `acTL/fcTL/fdAT` 等）。未知关键块必须拒绝解码，未知辅助块可忽略。
- 安全注意：块长度最大 `2^31-1`，必须做 64 位边界计算防止整型溢出；解压后长度必须与 IHDR 推导值严格相等（防解压炸弹，流式计数并提前中止）。

#### 2.1.2 PNG 问题分类与可修复性

| 问题代码（建议） | 等级 | 检测方法 | 可自动修复？ | 规则 / 说明 |
|---|---|---|---|---|
| `png_invalid_signature` | Error | 前 8 字节比对 | 否（仅检测） | 签名错误/文件为空；签名不在偏移 0 时另报 `png_leading_data` |
| `png_leading_data` | Warning | 在前 N 字节内找到合法签名且其 IHDR 校验通过 | 否（MVP 只检测） | 可考虑后续 `png_strip_leading_data`，MVP 不自动裁剪（避免拼接文件误切） |
| `png_truncated_ihdr` / `png_missing_ihdr` / `png_ihdr_not_first` / `png_duplicate_ihdr` | Error | 块链解析 + CRC | 否 | 结构缺失/顺序错误无法可靠重建 |
| `png_invalid_ihdr` | Error | 尺寸 0/超限、非法位深/颜色类型组合、compression/filter≠0、interlace∉{0,1} | 否（需人工） | 参数矛盾；不猜测用户意图 |
| `png_missing_plte` / `png_invalid_plte` / `png_unexpected_plte` | Error / Error / Error | 颜色类型 3 无 PLTE、长度非 3 倍数或 0/超 256、灰度类带 PLTE | 否（需人工） | 调色板内容无法重建 |
| `png_chunk_length_out_of_bounds` | Error | 块长度超出文件剩余字节、或块数/offset 溢出 | 否 | 真实长度未知；启发式重同步风险高，MVP 不做 |
| `png_invalid_chunk_type` | Error | 类型 4 字节非 ASCII 字母 | 否 | 文件结构已失真 |
| `png_chunk_crc_mismatch` | Error | 逐块 CRC-32 比对 | **条件修复**：`png_fix_chunk_crc` | 仅当该块落在文件边界内；`IDAT` 还要求整段 zlib 流校验通过（解压长度+Adler-32 正确）才重算；`IHDR/PLTE` 需字段合法；未知关键块不修；对辅助块重算时提示“无法证明数据未被改写，仅恢复校验一致性” |
| `png_idat_not_consecutive` / `png_missing_idat` | Error | 块序列检查 | 否 | 无法可靠重排/补数据 |
| `png_zlib_header_invalid` | Error | CMF/FLG 检查 | 否 | 压缩流头非法 |
| `png_idat_inflate_failed` | Error | `DeflateStream` 解压 `IDAT` 连续数据（跳过 2 字节头、末尾 4 字节 Adler-32） | 否（数据损坏/截断） | **截断/坏流无法恢复**；只检测 |
| `png_idat_adler32_mismatch` | Error | 解压流式 Adler-32 比对 | 否 | 内容校验失败，不能简单改 Adler-32 冒充通过 |
| `png_scanline_size_mismatch` | Error | 解压字节数 ≠ IHDR 推导值 | 否 | 尺寸或像素数据不一致，不能确定哪一边错了 |
| `png_unknown_critical_chunk` | Error | 类型首字母大写且非已知关键块 | 否 | 无法安全处理 |
| `png_missing_iend` | Error | 到文件尾未遇到 IEND | **条件修复**：`png_append_iend` | 仅当文件恰好停在块边界、`IDAT` 解压完整（长度+Adler-32 正确）且块链合法时补 12 字节标准 IEND；否则改报 `png_truncated_idat`/`png_truncated_chunk`（只检测） |
| `png_truncated_chunk` / `png_truncated_idat` | Error | 块数据/CRC 不足、zlib 流不完整 | 否 | 压缩数据缺失，无法恢复 |
| `png_trailing_data` | Warning | IEND 结束偏移 < 文件长度 | **是**：`png_strip_trailing_data` | 仅当块链完整走到 IEND、尾部不以 PNG 签名/JPEG SOI 开头（防拼接文件）时裁掉尾部 |
| `png_decoder_accepts_lenient` 说明 | Info（非问题） | 不适用 | — | 检测“结构合规”不等于解码器一定能还原正确画面，也不评价色彩/内容语义 |

> 补充：APNG 的 `acTL/fcTL/fdAT` 都属于辅助块，我们的块链校验与“不改变未涉及块字节”的规则会完整保留它们；MVP 不把 APNG 当特殊格式，结构合规即通过。

#### 2.1.3 JPEG 结构要点与问题分类

- 以 `FF D8`（SOI）开始，随后为若干标记段：`FF <marker>` + 2 字节大端长度（含长度字段自身，必须 ≥ 2）+ 载荷；无长度标记：`SOI(D8)`、`EOI(D9)`、`RST0–7(D0–D7)`、`TEM(01)`。
- `SOF0–3/5–7/9–11/13–15` 的载荷：`precision(1) | height(2) | width(2) | Nf(1) | 3×Nf`（长度必须等于 `8+3×Nf`）。
- `SOS(DA)` 后是熵编码数据：`FF 00` 为字节填充，`FF D0–D7` 为重启标记（继续扫描），`FF FF` 为填充；遇到其他 `FF xx` 则当前扫描结束、回到标记解析。
- 渐进式 JPEG 有多个 `SOS` 扫描，直到 `EOI` 才结束。
- **关键陷阱**：EXIF（APP1）中内嵌缩略图包含自己的 `SOI/EOI`；不能通过“找最后一个 `FF D9`”判断文件结尾，必须按段长与熵扫描规则走完整链。
- **多图 JPEG（MPO）**：主图 EOI 后可能紧跟第二张图（以 `FF D8` 开头）。尾部清理规则必须把“尾部以 `FF D8` 开头”视为追加图像数据，**不自动裁剪**，只报告。

| 问题代码（建议） | 等级 | 检测方法 | 可自动修复？ | 说明 |
|---|---|---|---|---|
| `jpeg_invalid_soi` | Error | 前 2 字节 | 否 | 非 JPEG 或损坏 |
| `jpeg_leading_data` | Warning | 偏移 0 非 SOI 但在前 N 字节找到合法 SOI + 可走通段链 | 否（MVP 只检测） | 同 PNG 裁剪风险 |
| `jpeg_truncated_segment` / `jpeg_invalid_segment_length` | Error | 段头不足 2/4 字节、长度 < 2、长度超出文件尾 | 否 | 长度错误无法判定真实载荷边界 |
| `jpeg_missing_sof` / `jpeg_invalid_sof` | Error | 未遇到 SOF、尺寸 0、分量数非法、长度不等 | 否（需人工） | — |
| `jpeg_missing_sos` | Error | 段链结束仍未遇到 SOS | 否 | — |
| `jpeg_truncated_entropy_data` | Error | 熵扫描在非标记处到达文件尾 | 否 | 压缩数据截断，**补 EOI 不能恢复丢失的 MCU**，禁止宣称已修复 |
| `jpeg_missing_eoi` | Error | 扫描走完后未遇到 EOI | 否（只检测） | 与上一条区分：结构上无法证明熵数据完整；不自动补 EOI |
| `jpeg_trailing_data` | Warning | 正常走完整段链到 EOI 后仍有字节 | **是**：`jpeg_strip_trailing_data` | 尾部以 `FF D8` 开头 → 报 `jpeg_additional_image_data`（只检测），不裁剪 |
| `jpeg_exotic_sof` | Info/Warning | SOF3 无损、SOF5–7/9–15 差分/算术等 | 否 | 结构可检测，但本工具不解码/不校验其熵编码；文案说明“未验证像素可解码性” |
| `jpeg_multiple_images` | Warning | EOI 后跟合法 SOI | 否（需人工） | MPO/拼接图，不自动裁剪新增图示 |
| `jpeg_zero_height_dnl` | Info/Error | SOF 高为 0（由扫描内 DNL 定义） | 否 | 结构遍历可继续，但不自动修复；标注“特殊编码” |

> 说明：JPEG 的熵编码正确性（Huffman/算术解码、量化、IDCT）不在本工具校验范围，MVP 只校验**容器结构**与尾部字节；因此 JPEG 的自动修复仅有“尾部清理”一条。这是有意的能力边界，避免用“重新编码”冒充恢复。

#### 2.1.4 BMP 结构要点与问题分类

- 文件头 14 字节：`"BM" | bfSize(4,LE) | reserved(4) | bfOffBits(4)`。
- DIB 头 `biSize`：12（OS/2 CORE：宽高为 16 位）、40（INFO）、52/56（V2/V3，含位域掩码）、108（V4）、124（V5）。
- INFO 头起：`width(4, 有符号) | height(4, 有符号；负值=自顶向下) | planes(2) | bitCount(2) | compression(4) | sizeImage(4) | ...`。
- 未压缩（BI_RGB）像素数据长度 = 行对齐 `rowStride = ((width × bitCount + 31) / 32) × 4` × `|height|`；调色板条目 4 字节（CORE 为 3 字节）。
- `bfOffBits` 必须 ≥ 头部+调色板/掩码末尾，且 ≤ 文件长度。

| 问题代码（建议） | 等级 | 检测方法 | 可自动修复？ | 说明 |
|---|---|---|---|---|
| `bmp_invalid_signature` | Error | 前 2 字节 | 否 | — |
| `bmp_truncated_header` / `bmp_invalid_dib_size` | Error | 文件长度 < 14+biSize、biSize 不在支持集合 | 否（需人工） | — |
| `bmp_invalid_dimensions` | Error | width ≤ 0、height = 0 或 `int.MinValue` | 否（需人工） | 不猜测尺寸 |
| `bmp_unsupported_bpp_or_compression` | Warning/Info | 非支持位深（1/4/8/16/24/32）或压缩（0/1/2/3/6 以外） | 否 | 结构检测可继续，但不解码像素 |
| `bmp_declared_file_size_mismatch` | Warning | `bfSize != 文件实际长度` | **是**：`bmp_fix_file_size` | 前提：DIB 合法、`bfOffBits` 合法、未压缩且文件未截断；仅改文件头 4 字节为实际长度 |
| `bmp_invalid_pixel_offset` | Error | `bfOffBits` 小于头部末或大于文件长度 | 否（MVP 只检测） | 调色板/掩码大小随 DIB 版本变化，推断偏移存在风险 |
| `bmp_truncated_pixel_data` | Error | 实际长度 < `bfOffBits + 所需像素字节`（未压缩） | 否（禁止补零伪造像素） | 截断缺失的像素无法恢复 |
| `bmp_invalid_palette` | Error | 索引色调色板不足/越界 | 否 | — |

#### 2.1.5 明确“只能检测、不能自动修复”的总清单

- 任何**压缩像素数据缺失/损坏**：PNG `IDAT` 截断、deflate 失败、Adler-32 错误、解压长度不符；JPEG 熵数据截断、缺 SOF/SOS/EOI；BMP 像素数据截断。原因：丢失的信息不在文件里，无法无损恢复。
- 任何**关键结构缺失/非法**：PNG 缺 IHDR/PLTE/IDAT、非法 IHDR、未知关键块；JPEG 非法 SOF/段长度；BMP 非法 DIB/尺寸/调色板。
- 任何**长度字段与实际不符且无法唯一确定真值**：PNG 块长度越界、JPEG 段长度异常。不得用“扫描猜测下一个块/标记”的启发式方法自动改写（可能误把数据当块头，造成二次破坏）；MVP 只检测并提示“需人工/源文件重新获取”。
- **需要人工处理**：文件本身无可用像素数据 → 从原始来源重新导出/下载；需要改变像素观感（降噪/亮度/色彩）→ 人工用图像工具处理并确认（属于编辑而非修复）；格式转换/元数据清理 → 不在本模块 MVP 范围。

#### 2.1.6 关于“重新编码 / 重新保存不是恢复”的硬性约束

- 对 PNG/JPEG 做 `解码 → 重新编码` 不能找回丢失的像素或压缩数据；JPEG 还会产生**代际损失**（再次有损压缩），并可能丢失 EXIF/ICC/色彩管理信息；PNG 重编码会改变字节、可能丢失辅助块与压缩参数。
- 因此本设计规定：**所有 MVP 修复规则只允许做“局部结构写入”**（删除 IEND/EOI 之后的尾部字节、补标准 IEND、重算已通过数据校验的 CRC、改写 BMP `bfSize`），并且写后必须通过**“像素/载荷数据等价校验”**（见 §6.3），证明被修复的内容与源文件承载的图像数据逐字节一致。任何需要重编码的能力都不允许命名为“恢复/修复”。
- 未来的“格式转换/元数据清理/内容增强”必须独立功能、独立文案、明确标注“有损/修改”，不得混入“损坏修复”入口。

### 2.2 B. 图片内容处理调研

| 能力 | 技术本质 | 是否需要完整像素解码 | 最小实现代价 | 结论 |
|---|---|---|---|---|
| 简单降噪（如 3×3 中值/均值） | 邻域滤波 | 是（解码为 RGB/RGBA 缓冲） | 滤波本身几十行；难点在**编解码管线**与重编码质量/压缩 | **不进 MVP**，列 P2 |
| 亮度 / 对比度 | 逐通道 LUT（如 `out = clamp((in-128)*c + 128 + b)`） | 是 | 同上；PNG 需重写全 IDAT，JPEG 需重编码（有损） | **不进 MVP**，列 P2 |
| 色彩校正（白平衡/饱和度/色偏） | 通道增益/矩阵/色温 | 是 | 需要色彩空间与 ICC 语义，误判风险高 | **不进 MVP**，列 P2 |
| 格式转换 / 元数据清理 | 重编码 / 重写容器 | 是 | 明确改变字节与画质，不属于“修复” | 不纳入本阶段 |

结论：**MVP 不做内容处理**。理由不是“做不了”，而是：
1. 内容处理是“修改/增强”，与“损坏修复”的语义和验收标准不同；混在一起会诱导把“重编码”包装成“恢复”。
2. 自研 JPEG 解码/编码成本高、质量与兼容性风险大，为一个非修复能力引入数千行高风险代码不划算。
3. 引入第三方图像库需要为**体积、许可证、依赖兼容、Unity/Mono 适配**付出持续成本，而 MVP 不需要。
4. 即使后续要做，也应作为独立“图片增强”功能（单独文档、单独验收、单独输出命名），且 JPEG 输出必须明确提示有损。

**是否有必要引入 OpenCV 或其他图像处理库？**
- OpenCV/OpenCvSharp：功能远超需求（特征/几何/滤波/编解码全套），Windows x64 原生 `opencv_world` DLL 常见为数十 MB 级；本项目只有 3 个简单像素操作 + 5 个字节级结构规则。**无必要，不引入**。
- 其他库的适用边界见 §2.3。

### 2.3 C. 技术选型比较

#### 2.3.1 约束条件

1. Unity `6000.3.31f1`，.NET Standard 2.1 / Mono，Windows 10/11 x64，**完全离线**运行；
2. C# 优先，避免原生 DLL 加载/位数/运行库依赖；
3. 许可证必须允许闭源商业分发，且不要求用户另装运行环境（如 VC++ Redistributable、.NET Runtime、Python 等）；
4. 发布体积约束 ≤ 400 MB（当前开发构建 `summary.totalSize ≈ 91.1 MB`，尚有余量但不能滥用）；
5. CPU/内存可控（软件在主线程同步运行，需设严格上限），不得依赖 GPU；
6. 引入前必须评估维护成本与许可证合规文本。

#### 2.3.2 候选方案对比（MVP：结构解析 + 结构修复）

| 方案 | 语言/形态 | 许可证 | 典型体积增量（量级估计） | Unity 6000 适配 | 对“结构修复”的适配度 | 结论 |
|---|---|---|---|---|---|---|
| **自研纯 C# 结构解析 + BCL `DeflateStream`** | 纯托管源码 | 自有代码 | **< 0.5 MB**（仅程序集代码增量） | 无依赖，.NET Standard 2.1 直接可用 | **完全可控**：块/段级定位、精确 CRC/Adler 校验、局部字节写入 | **MVP 选用** |
| Unity 内置 `ImageConversion`（`Texture2D.LoadImage` / `EncodeToPNG` / `EncodeToJPG`） | 引擎内置模块（已在 `manifest.json`） | Unity 许可（随引擎） | 0 新依赖（模块已启用） | 原生支持，但需主线程、需图形/纹理内存 | 只做“整图解码/编码”，**是宽松解码器**，无法做块级 CRC/长度校验，不能证明局部结构修改；重编码 ≠ 修复 | MVP 不用；P2 内容处理可作候选编码器（有损/元数据丢失需明确告知） |
| StbImageSharp / StbImageWriteSharp | 纯 C#（stb_image 移植） | Public Domain / MIT（`Unlicense OR MIT`） | 包约 113 KB，DLL 约 100–300 KB | netstandard2.0，无原生依赖 | 宽松解码器（适合容错预览/内容处理），**不是严格校验器**；写 PNG 压缩选项有限 | MVP 不用；**P2 内容处理首选解码候选** |
| SixLabors.ImageSharp | 纯 C# | **Six Labors Split License 1.0**（3.2+ 构建需许可证密钥；4.x 起直接依赖需有效许可） | 约 1–2 MB + 传递依赖（System.Buffers/Unsafe 等） | 3.x 起面向 net6+；2.x 较旧，Unity 下依赖冲突风险 | 功能强（像素处理/多格式），但许可证与 Unity 适配成本高；解码偏宽容 | **不采用** |
| SkiaSharp | 托管封装 + 原生 `libSkiaSharp.dll` | MIT（封装）；原生内含 libjpeg-turbo/libpng/libwebp/zlib 等 | 原生 DLL 约 10 MB 级（x64） | 需带 `runtimes/win-x64/native` DLL，注意加载路径 | 编解码/绘制能力完整，但对 5 条字节级规则过重 | 不采用（MVP）；仅在需要高性能内容处理时再评估 |
| OpenCvSharp / OpenCV | 托管封装 + 原生 `opencv_world` | Apache 2.0 / BSD-3 | 原生 DLL 数十 MB（常见 60–80 MB 级） | 原生运行时依赖、版本匹配复杂 | 功能严重溢出；不做结构级修复 | **不采用** |
| Magick.NET | 托管 + 原生 ImageMagick | Apache 2.0 | 原生数十 MB | 部署复杂、启动慢 | 过重 | 不采用 |
| 原生 libpng / libjpeg-turbo / zlib（P/Invoke） | 原生 C 库 | zlib / libpng / BSD 风格 | 约 1–3 MB | 需自行编译/维护 Windows x64 二进制、ABI 与许可证文本 | libpng 校验严格但低层修补需绕开高层 API；总体不如纯 C# 可控 | 不采用（MVP） |

#### 2.3.3 选型结论

1. **MVP：自研纯 C# 结构检测与修补**：
   - PNG：自研块链解析、CRC-32（查表）、zlib 头检查、`Adler-32`、解压长度校验（`DeflateStream` 流式解压，末尾 4 字节作 Adler、前 2 字节作 zlib 头，避免依赖 .NET 6+ 才有的 `ZLibStream`）；Adam7 期望长度计算；
   - JPEG：自研段链 + 熵扫描遍历（处理 `FF00` 填充、`RST` 重启、多 SOS、APP1 内嵌缩略图）；
   - BMP：自研头解析与未压缩像素长度计算。
   - **不新增任何 NuGet/DLL/原生库**；`Packages/manifest.json` 不变。
2. **P2（内容处理，需单独立项）候选**：
   - 解码：优先评估 `StbImageSharp`（体积小、纯 C#、Public Domain/MIT）或复用 Unity 内置 `Texture2D.LoadImage`（零新依赖但主线程）；
   - 编码：PNG 可由 Unity `EncodeToPNG` 或 `StbImageWriteSharp`；JPEG 仅 Unity `EncodeToJPG`（有损，必须提示）；
   - 若后续要做 ICC/EXIF 保留、批量高性能处理，再单独评估 SkiaSharp 并提交许可证清单与体积实测。
3. **明确拒绝**：OpenCV/OpenCvSharp（体积与复杂度不匹配）、ImageSharp（许可证与依赖风险）、Magick.NET（体积过大）。

---

## 3. MVP 功能范围

### 3.1 范围总览

| 纳入 MVP | 不纳入 MVP |
|---|---|
| PNG / JPEG / BMP **只读结构检测**与统一检测报告（问题代码/等级/位置/可修复性分类） | 像素内容处理（降噪、亮度/对比度、色彩校正） |
| PNG 3 条结构修复规则、JPEG 1 条、BMP 1 条（共 5 条） | JPEG 截断恢复、PNG 截断恢复、缺失 PLTE/IHDR 重建 |
| 修复预览（只读）、执行（另存新文件，绝不覆盖）、写后验证、失败清理、源文件保护 | 格式转换、元数据清理/压缩、EXIF 修复、缩略图处理 |
| 检测报告卡片 + 修复卡片 + 保存对话框 + 操作日志 + 状态机/失效逻辑 | 批量修复、异步任务/取消、后台进度 |
| 自动化夹具与测试、构建与体积核对 | 对输出文件自动重新导入列表（保持与 S3 一致：不自动导入） |

### 3.2 功能清单（每项按 8 个字段说明）

#### F1 图片结构检测（PNG / JPEG / BMP）

| 字段 | 说明 |
|---|---|
| 1. 输入格式 | 已在图片模块导入的 `AssetItem`（`.png` / `.jpg` / `.jpeg` / `.bmp`）；只读访问 `item.FullPath`，先经 `AssetTaskGate` 复检；流式读取，检测上限 256 MB（超限返回 `LimitExceeded`，不整文件载入） |
| 2. 检测内容 | PNG：签名、块链边界、IHDR 字段合法性与组合、PLTE、IDAT 连续性、zlib/deflate/Adler-32/期望字节数、IEND、尾部数据、未知关键块、前导数据、块 CRC；JPEG：SOI、段长度、SOF 字段、SOS 与熵扫描、EOI、尾部数据、多图/嵌入缩略图、异常 SOF；BMP：`BM`、DIB 头类型/长度、尺寸、位深/压缩、`bfSize`、`bfOffBits`、未压缩像素长度、调色板 |
| 3. 自动修复规则 | 检测本身不修复；每条问题标注 `Disposition`（`AutoRepairable` / `DetectOnly` / `NeedsManual`）与可选 `SuggestedRuleId` |
| 4. 无法修复时处理 | 报告保留该问题，界面详情显示“只能检测、无法可靠自动修复”的原因；不提供一键“继续修复”误导；必要时提示从源文件重新获取 |
| 5. 修复输出方式 | 不产生输出文件；结果写入 `ImageInspectionReportStore`（按 `AssetItem.Id` + `FileSnapshot` 绑定） |
| 6. 修复前后验证方法 | 不适用（检测只读）；检测报告只由当前文件解析得到，旧报告在文件变化/重导/删除后失效 |
| 7. 对原文件的保护方式 | 只读打开（`FileShare.ReadWrite`），不写入、不创建任何文件；检测前后不改变源文件 |
| 8. 测试方法 | 夹具矩阵 + 自测断言问题代码/等级/位置/可修复性；正常样本零 Error；异常样本不崩溃、不误报；`ReaderSelfTest` 自动化覆盖 |

#### F2 PNG 尾部数据清理（规则 `png_strip_trailing_data`）

| 字段 | 说明 |
|---|---|
| 1. 输入格式 | `.png` 文件；前提：块链从签名完整走到 `IEND`（`IEND` 长度 0、CRC 正确），且 `IEND` 结束偏移 < 文件长度 |
| 2. 检测内容 | 问题代码 `png_trailing_data`（Warning，位置=尾部起始偏移与字节数）；安全护栏：尾部起始字节若为 PNG 签名或 JPEG `SOI` 则改判 `png_trailing_data_embedded_image`（只检测），不自动裁剪 |
| 3. 自动修复规则 | 输出 = `source[0 .. endOfIEND]`，删除 IEND 后全部字节；不触碰任何块内容 |
| 4. 无法修复时处理 | 块链本身非法、或 `IEND` 不存在、或尾部疑似拼接文件 → 不提供该修复（问题为 `DetectOnly`），执行被阻止并说明原因 |
| 5. 修复输出方式 | 用户通过保存对话框选择输出路径（默认 `{源文件名}_repaired.png`），另存新文件；默认目录为源目录的父目录；禁止覆盖已有文件、禁止源目录/子目录 |
| 6. 修复前后验证方法 | 写后重新解析输出：`IEND` 为最后一块、无尾部、无 Error；**字节等价校验**：输出应为源文件的严格前缀（`输出长度 == IEND 结束偏移` 且逐字节一致）；重新检测无新增问题 |
| 7. 对原文件的保护方式 | 门禁复检 + 只读快照（临时目录副本 + SHA-256）+ 写前写后源 SHA-256 校验；只写输出路径；失败清理仅删除本次创建的文件 |
| 8. 测试方法 | 夹具：正常 PNG 尾部附加文本/随机字节/NUL 填充/另一个 PNG 字节；自动化断言输出为源前缀、问题消失、源哈希不变；人工用系统看图器确认画面一致 |

#### F3 PNG 块 CRC 重算（规则 `png_fix_chunk_crc`）

| 字段 | 说明 |
|---|---|
| 1. 输入格式 | `.png`；块链边界完整（每块长度在文件内、type 合法），存在 1 个或多个 `png_chunk_crc_mismatch` |
| 2. 检测内容 | 逐块 CRC-32；记录位置（块序号/类型/偏移）；`IDAT` 的 CRC 错误必须与“压缩流损坏”区分：只有当**串联 IDAT 数据能完整解压、解压字节数等于 IHDR 期望值、Adler-32 一致**时，才判定为“仅校验字段错误、可重算” |
| 3. 自动修复规则 | 对每个 CRC 错误块按 `type+data` 重算 CRC 并写回 4 字节；`IDAT` 仅在上条校验通过时重算；`IHDR/PLTE` 需字段本身合法；未知关键块不修（阻断）；辅助块允许重算并在预览/结果中明确提示“无法证明辅助块内容未被改写，仅恢复校验一致性” |
| 4. 无法修复时处理 | 若 `IDAT` 解压失败/长度不符/Adler 不符 → 该 CRC 问题判为 `DetectOnly`（实际是数据损坏），预览阻断；未知/非法关键块 → 阻断；提示“数据已损坏，无法证明仅 CRC 错误” |
| 5. 修复输出方式 | 同 F2，另存 `*_repaired.png`；除被重算块的 4 字节 CRC 外，其余字节逐字节保持不变 |
| 6. 修复前后验证方法 | 写后重新检测：0 个 CRC 错误、0 Error；逐块比对源与输出：`(type, data)` 序列完全一致，仅 CRC 字段不同；`IDAT` 解压后原始像素流 SHA-256 必须与源一致（强等价）；源文件 SHA-256 不变 |
| 7. 对原文件的保护方式 | 同 F2 |
| 8. 测试方法 | 夹具：仅 IDAT CRC 错误、仅 tEXt CRC 错误、IHDR CRC 错误、PLTE CRC 错误、多个块 CRC 错误、CRC 错误 + IDAT 数据被改（应只检测）、CRC 错误 + 未知关键块（阻断）；自动化断言仅 4 字节变化与像素流哈希一致；人工确认看图器可正常打开 |

#### F4 PNG 缺失 IEND 补齐（规则 `png_append_iend`）

| 字段 | 说明 |
|---|---|
| 1. 输入格式 | `.png`；签名与块链前缀合法（各块边界/CRC 正确），文件恰好结束在最后一个块的 CRC 之后（不在块中途），无 `IEND` |
| 2. 检测内容 | 问题 `png_missing_iend`（Error，位置=EOF）；判定可修复前提：存在合法 `IHDR` 与至少一个 `IDAT`、IDAT 连续、zlib 头合法、整段 deflate 解压成功、解压长度=期望字节数、Adler-32 正确（即像素数据完整，仅缺结束标记） |
| 3. 自动修复规则 | 在文件末尾追加标准 12 字节 `IEND`：`00 00 00 00 49 45 4E 44 AE 42 60 82`；不改任何已有字节 |
| 4. 无法修复时处理 | 若 IDAT 不完整/解压失败/长度不符/最后块被截断 → 改判 `png_truncated_idat` 或 `png_truncated_chunk`（`DetectOnly`），预览阻断，明确说明“像素数据不完整，补 IEND 不能恢复图像” |
| 5. 修复输出方式 | 另存 `*_repaired.png`；文件大小 = 源大小 + 12 字节 |
| 6. 修复前后验证方法 | 写后重新检测：无 `png_missing_iend`、无 Error、IEND 为最后一块；输出前 N 字节与源完全一致、后 12 字节为固定 IEND；IDAT 解压像素流哈希与源一致；源 SHA-256 不变 |
| 7. 对原文件的保护方式 | 同 F2 |
| 8. 测试方法 | 夹具：完整 PNG 删除 IEND；完整 PNG 删除 IEND 且尾部有垃圾（需按固定顺序组合 CRC/尾部规则，MVP 通过规则顺序处理）；截断 IDAT 的缺 IEND 文件（必为只检测）；自动化断言输出可由严格解析器走通且像素流哈希不变；人工用看图器/浏览器打开确认 |

#### F5 JPEG 尾部数据清理（规则 `jpeg_strip_trailing_data`）

| 字段 | 说明 |
|---|---|
| 1. 输入格式 | `.jpg` / `.jpeg`；按完整段链 + 熵扫描从 `SOI` 走到 `EOI` 无结构错误，且 `EOI` 结束偏移 < 文件长度 |
| 2. 检测内容 | 问题 `jpeg_trailing_data`（Warning，位置=EOI 后偏移与字节数）；护栏：尾部以 `FF D8` 开头 → `jpeg_additional_image_data`（只检测，不裁剪）；尾部是否包含 EXIF 缩略图不影响判断（缩略图在 APP1 段内，已在段链中跳过） |
| 3. 自动修复规则 | 输出 = `source[0 .. EOI+2)`，删除 EOI 后全部字节；不修改任何段/熵数据 |
| 4. 无法修复时处理 | 段链/熵数据本身异常（截断、缺 EOI、非法长度）→ 该问题为 `DetectOnly`，预览阻断；多图 JPEG → 只检测并说明“检测到追加图像，不自动裁剪” |
| 5. 修复输出方式 | 另存 `*_repaired.jpg`（保留源扩展名形态） |
| 6. 修复前后验证方法 | 写后重新检测：走通段链到 EOI、无尾部、无 Error；**前缀等价校验**：输出与源的前 `len(output)` 字节逐字节一致；源 SHA-256 不变 |
| 7. 对原文件的保护方式 | 同 F2 |
| 8. 测试方法 | 夹具：正常基线/渐进式 JPEG 尾部附加文本/随机字节/NUL/第二张 JPEG 起始；含 EXIF 缩略图（内嵌 `FFD9`）的 JPEG 加尾部（验证不误判）；自动化断言前缀等价与 EOI 定位；人工看图器打开确认 |

#### F6 BMP 文件大小字段修复（规则 `bmp_fix_file_size`）

| 字段 | 说明 |
|---|---|
| 1. 输入格式 | `.bmp`；`BM` 签名、DIB 头（12/40/52/56/108/124）合法、尺寸合法、位深/压缩在支持集合内；`bfOffBits` 在合法范围内；未压缩（BI_RGB）时文件长度 ≥ `bfOffBits + 行对齐像素字节`（未截断） |
| 2. 检测内容 | 问题 `bmp_declared_file_size_mismatch`（Warning，位置=文件头偏移 2，记录声明值与实际值） |
| 3. 自动修复规则 | 将文件头偏移 `0x02..0x05` 的 `bfSize` 改写为文件实际长度（4 字节小端）；不改其他任何字节 |
| 4. 无法修复时处理 | 像素数据截断 → `bmp_truncated_pixel_data`（DetectOnly，禁止补零）；`bfOffBits` 越界、RLE/位域等压缩格式无法确定所需长度 → 只检测；DIB/尺寸非法 → 检测并建议人工处理 |
| 5. 修复输出方式 | 另存 `*_repaired.bmp` |
| 6. 修复前后验证方法 | 写后重新检测：`bfSize == 实际长度`、无 Error；**字节差异校验**：输出与源等长，仅偏移 2–5 共 4 字节不同，其余逐字节一致；源 SHA-256 不变 |
| 7. 对原文件的保护方式 | 同 F2 |
| 8. 测试方法 | 夹具：24 位/32 位/自顶向下/CORE 头正常 BMP；`bfSize=0`、`bfSize` 偏大、偏小（均未截断）；截断像素的 BMP（应只检测）；RLE8/BITFIELDS 样本（仅检测不误修）；自动化断言 4 字节差异；人工用看图器打开 |

> 规则执行顺序（同一格式内固定）：PNG = `png_fix_chunk_crc` → `png_append_iend` → `png_strip_trailing_data`（原因：CRC 必须先修正，后续“IDAT 完整/块链合法”的前提才能成立；缺 IEND 时先补 IEND，之后才能识别并裁剪尾部）；JPEG/BMP 各自单规则。用户可勾选规则子集；未选规则对应的问题必须保留并在预览中显示“未选择修复，执行后仍将保留”。

### 3.3 三类问题清单（必须区分）

| 类别 | 问题 |
|---|---|
| **真实可自动修复**（字节级、可验证等价） | PNG 尾部数据、PNG 仅 CRC 字段错误的块（IDAT 需压缩流完整校验）、PNG 压缩流完整但缺 IEND；JPEG 尾部数据；BMP `bfSize` 不一致 |
| **只能检测、无法可靠恢复** | PNG：签名错误/前导数据、IHDR 缺失/非法/重复、PLTE 缺失/非法、块长度越界、IDAT 截断/zlib 头非法/deflate 失败/Adler-32 错误/解压长度不符、缺 IDAT、IDAT 不连续、未知关键块、缺 IEND 且 IDAT 不完整、尾部疑似拼接图；JPEG：SOI 错误/前导数据、段截断/长度非法、缺/非法 SOF、缺 SOS、缺 EOI、熵数据截断、附加图像（MPO）、异常 SOF 的像素可解码性；BMP：签名/头截断/DIB 非法、尺寸非法、偏移越界、像素数据截断、调色板不足、不支持的压缩/位深 |
| **需要人工处理** | 像素/压缩数据已丢失 → 从原始来源重新导出/下载；需要改变观感（降噪/亮度/对比度/色彩）；格式转换、元数据清理；文件被占用/权限不足（处理后重试） |

### 3.4 明确排除的功能与理由

| 排除项 | 理由 |
|---|---|
| JPEG 截断文件“补 EOI” | 补 EOI 只能让解析终止，丢失的 MCU 不会回来；属伪修复 |
| PNG 截断 IDAT 部分解码/补行 | 需要猜测像素；不是无损恢复 |
| 块/段长度字段错误重同步 | 启发式定位可能二次破坏；只检测 |
| 图片格式转换、元数据清理、压缩 | 既有占位按钮保留为占位，不属于“修复”；P2 另行评估 |
| 内容增强（降噪/亮度/对比度/色彩） | 见 §2.2；P2 单独立项 |
| 自动重新导入输出 | 与 S3 一致，保持手工导入确认；避免列表被自动改写 |
| 异步/取消/批量 | 当前全项目为同步主线程；统一在后续任务流阶段处理 |

---

## 4. 模块架构

### 4.1 分层与组件

```text
UI 层（Assets/UI + Assets/Scripts/Modules）
  ImagePage.uxml / Modules.uss（复用 inspect-* / repair-*）
  ImagePageController ── ImageInspectionPresenter（纯 C# 视图状态）
        │                     ImageRepairPresenter + ImageRepairFlow（纯 C# 编排）
        ▼
服务层（Assets/Scripts/Services）
  ImageInspectionService + ImageInspectionEntry + ImageInspectionReportStore
  ImageRepairService（预览/执行/验证/清理/日志）
  ImageSourceSnapshot（单文件临时快照 + SHA-256）
  ImageFileCommitTransaction（临时文件 → 身份校验 → 不覆盖提交 → 失败清理）
        │
领域层（Assets/Scripts/Images —— 纯 C#，不依赖 UnityEngine）
  ImageInspectionReport / ImageInspectionIssue / ImageRepairDisposition / ImageErrorCode
  ImageFormatRegistry（png / jpeg / bmp 分派）
  Png: PngParser / PngInspector / PngCrc32 / PngZlibValidator
  Jpeg: JpegSegmentWalker / JpegInspector
  Bmp: BmpHeaderParser / BmpInspector
  Repair: IImageRepairRule / ImageRepairContext / ImageRepairRuleResult / ImageRepairRuleRegistry
          + 5 条规则类
        │
兼容复用（不修改）
  AssetTaskGate / IFileRecheckService / AssetFileSnapshot / LoggingService
  PathRealPathHelper / WindowsSaveFilePicker / ImagePreviewLoader
```

### 4.2 目录与文件规划

```text
Assets/Scripts/Images/
  ImageErrorCode.cs
  ImageInspectionIssue.cs          // ImageIssueSeverity + ImageRepairDisposition
  ImageInspectionReport.cs
  ImageFormatRegistry.cs           // 扩展名 → 格式 ID（.png→png；.jpg/.jpeg→jpeg；.bmp→bmp）
  IImageFormatInspector.cs
  Png/PngConstants.cs
  Png/PngCrc32.cs
  Png/PngStructure.cs              // 块列表（类型/长度/偏移/CRC 状态/数据范围）
  Png/PngParser.cs
  Png/PngInspector.cs
  Png/PngZlibValidator.cs
  Jpeg/JpegMarker.cs
  Jpeg/JpegStructure.cs            // 段列表 + 扫描范围 + EOI 偏移 + 错误位置
  Jpeg/JpegSegmentWalker.cs
  Jpeg/JpegInspector.cs
  Bmp/BmpStructure.cs
  Bmp/BmpHeaderParser.cs
  Bmp/BmpInspector.cs
  Repair/IImageRepairRule.cs
  Repair/ImageRepairContext.cs
  Repair/ImageRepairRuleResult.cs
  Repair/ImageRepairRuleRegistry.cs
  Repair/PngFixChunkCrcRule.cs
  Repair/PngAppendIendRule.cs
  Repair/PngStripTrailingDataRule.cs
  Repair/JpegStripTrailingDataRule.cs
  Repair/BmpFixFileSizeRule.cs
Assets/Scripts/Services/
  ImageInspectionEntry.cs
  ImageInspectionReportStore.cs
  ImageInspectionService.cs
  ImageRepairStatus.cs
  ImageRepairPreview.cs            // + ImageRepairRuleSummary
  ImageRepairResult.cs
  ImageRepairService.cs
  ImageSourceSnapshot.cs
  ImageFileCommitTransaction.cs
Assets/Scripts/Modules/
  ImageInspectionPresenter.cs
  ImageRepairPresenter.cs
  ImageRepairFlow.cs
  ImagePageController.cs           // 修改：接入检测/修复
Assets/UI/UXML/Modules/ImagePage.uxml   // 修改：新增两卡片，移除/保留占位
Assets/UI/USS/Modules.uss               // 尽量复用；必要时新增少量 image-* 类
Assets/Scripts/UI/MainViewController.cs // 修改：组合根创建图片服务并注入
Assets/Editor/ReaderSelfTest.cs         // 修改：新增测试，保留全部旧断言
Tests/TestData/Phase4/Images/           // 新增夹具 + scripts + manifest + README
```

> 命名注意：命名空间建议 `AssetRepairTool.Images`（避免与 `UnityEngine.UIElements.Image` 及任何名为 `Image` 的类型产生歧义；图片域内不定义名为 `Image` 的类型）。

### 4.3 与 S3 模式映射

| S3 既有模式 | 图片模块对应 | 差异 |
|---|---|---|
| `ObjModelCodec` + `ModelCodecRegistry` | `PngInspector`/`JpegInspector`/`BmpInspector` + `ImageFormatRegistry` | 只有 Inspect，不做统一文档 Read/Write |
| `ModelInspectionReport` / `ModelInspectionIssue` | `ImageInspectionReport` / `ImageInspectionIssue` | 新增 `ImageRepairDisposition` 与 `SuggestedRuleId`；新增按格式的 `FormatId` |
| `ModelInspectionService` / `Entry` / `Store` | `ImageInspectionService` / `ImageInspectionEntry` / `ImageInspectionReportStore` | 状态枚举按图片场景：`Clean / HasWarnings / HasErrors / FileCheckFailed / UnsupportedFormat / InspectionFailed / Stale` |
| `ModelInspectionPresenter` | `ImageInspectionPresenter` | 同样支持等级筛选、列表选中、详情；详情额外显示“可修复性/建议规则” |
| `ModelRepairRuleRegistry` + `IModelRepairRule` | `ImageRepairRuleRegistry` + `IImageRepairRule` | 规则按格式注册；结果以“变化数 + 变化说明 + 输出字节”表达，而非删除条目数 |
| `ModelRepairService`（预览/执行/验证/清理） | `ImageRepairService` | 输入/输出为字节数组与文件；验证加入“载荷等价校验”；其余流程原则一致 |
| `ModelRepairPreview / Result / Status` | `ImageRepairPreview / Result / Status` | 字段适配图片（输出格式、变化描述、等价校验标志、AfterReport） |
| `ModelRepairPresenter / Flow` | `ImageRepairPresenter / Flow` | 复用同一套状态/幂等/失效语义；保存对话框过滤对应图片扩展名 |
| `ModelSourceSnapshot` | `ImageSourceSnapshot` | 单文件 |
| `ObjFileCommitTransaction` | `ImageFileCommitTransaction` | 不覆盖模式（无备份分支）；代码量更小 |
| `ModelPageController` | `ImagePageController` | 保持 `ModulePageController` 基类；新增 `OnItemsRefreshed` 清理 store |
| `ModelPage.uxml` 检测/修复卡片 | `ImagePage.uxml` 新增卡片 | 复用 `inspect-*`/`repair-*` 类名与结构 |

### 4.4 UI 设计（`ImagePage.uxml` / `ImagePageController`）

1. **布局顺序**：header → `page-grid`（列表 + 预览/详情）→ **图片结构检测卡片**（`card card--inspection`）→ **图片结构修复卡片**（`card card--repair`）→ 原“修复操作”占位卡片（仅保留“格式转换”“元数据清理”两个占位，文案不暗示已实现）。
2. **检测卡片**：标题“图片结构检测”；当前文件名；`检测图片` 按钮；状态/结论/计数（Error/Warning/Info）；等级筛选（全部/Error/Warning/Info）；问题列表（虚拟化或最多 100 条/代码，与 S3 一致）；问题详情（等级、问题代码、位置、可修复性、建议规则、描述）。
3. **修复卡片**：标题“图片结构修复”；当前文件名；规则勾选（按当前格式仅显示适用规则：PNG 3 条 / JPEG 1 条 / BMP 1 条）；输出路径（`选择输出路径…`，默认 `源文件名_repaired.原扩展名`，默认目录为源目录的父目录）；`生成修复预览`、`执行修复`；预览区（源、输出、修复前检测结论、计划规则及变化说明、执行判定、提示与风险）；结果区（状态、输出文件、检测对比、写入验证、失败原因、输出清理、实际执行规则）。
4. **状态机**（`ImageRepairPresenter`）：
   - `NoSelection` → `SelectedUnsupported`（非 PNG/JPEG/BMP 不应存在，但防御）→ `ReadyForPreview` → `PreviewBlocked`（不可修复问题/路径非法/无变化）→ `PreviewReady` → `Executing` → `Succeeded / Failed / NoChanges`；
   - 修改规则勾选、输出路径 → 旧预览失效（保留输入）；切换素材/重新导入/删除/清空 → 重置；源文件复检失败 → 预览失效并提示原因；重复点击相同素材（同 `Id` + 同 `FileSnapshot` 引用）保持幂等（沿用 S3 第三批语义）。
   - 预览与执行期间禁用冲突按钮；执行失败后恢复可预览状态。
5. **组合根**：`MainViewController` 创建 `ImageFormatRegistry`、`ImageInspectionService`、`ImageRepairService`，把现有 `_fileSavePicker`、`_taskGate`、`_recheckService` 注入 `ImagePageController`；四个模块互不影响。

### 4.5 生命周期与失效规则

| 事件 | 检测报告 | 修复预览/结果 |
|---|---|---|
| 导入成功（新 `Id`） | 无记录 → 显示“尚未检测” | 无 |
| 点击“检测图片” | `AssetTaskGate` 复检 → 全量检测 → `Store.Set` 覆盖旧记录 | 不自动清空已有修复结果，但若源文件状态已变由复检/快照判定 |
| 切换选中项 | 每个 `AssetItem.Id` 各自绑定 | 重置为该素材的初始状态（或无状态）；同素材幂等 |
| 切回图片页 / `OnActivated` | 对当前记录做只读复检；失败 → `Stale`（丢弃旧报告） | 复检失败 → 预览失效 |
| 文件被修改/替换/删除 | `RevalidateSelection` 失败 → `Stale` 并写日志 | 预览失效 |
| 移除记录 / 清空列表 / 重新导入 | `OnItemsRefreshed` → `Store.Prune(有效 Id)` | 选中项清空 → 重置 |
| 离开页面 `OnDeactivated` | 保留现状（与 3D 页一致） | 保留现状 |
| `Dispose` | 清空 store、退订事件 | 清空、退订事件、释放预览纹理（沿用 `ImagePreviewLoader.Release`） |

---

## 5. 数据结构与接口设计

> 以下为设计契约（尚未编码）。命名、字段与现有 `Assets/Scripts/...` 风格保持一致；纯 C# 类型不引用 `UnityEngine`。

### 5.1 问题/报告模型（`AssetRepairTool.Images`）

```csharp
public enum ImageIssueSeverity { Info = 0, Warning = 1, Error = 2 }

public enum ImageRepairDisposition
{
    None = 0,            // 仅提示（Info），不是缺陷
    AutoRepairable = 1,  // 存在注册规则可自动修复
    DetectOnly = 2,      // 只能检测，无法可靠自动恢复
    NeedsManual = 3      // 需人工处理（重新获取源文件/外部工具）
}

public sealed class ImageInspectionIssue
{
    public ImageIssueSeverity Severity { get; }
    public string Code { get; }                 // 如 "png_chunk_crc_mismatch"
    public string Message { get; }              // 中文说明，可直接展示/写日志
    public string Location { get; }             // 如 "块 #3 IDAT @ 0x00001024" / "EOI 后 +128 字节"
    public ImageRepairDisposition Disposition { get; }
    public string SuggestedRuleId { get; }      // 无则空字符串
}

public sealed class ImageInspectionReport
{
    public string FormatId { get; }             // "png" / "jpeg" / "bmp"
    public string FilePath { get; }
    public bool InspectionSupported { get; }
    public ImageErrorCode ErrorCode { get; }    // None 表示检测正常完成
    public string Summary { get; }
    public IReadOnlyList<ImageInspectionIssue> Issues { get; }
    public int ErrorCount { get; }
    public int WarningCount { get; }
    public int InfoCount { get; }
    public int TotalIssueCount { get; }         // 真实计数（含展示截断）
    public int ListedIssueCount { get; }
    public int TruncatedIssueCount { get; }
    public IReadOnlyDictionary<string, int> ActualCodeCounts { get; }
    public int GetTotalIssueCount(string code);
    public bool HasErrors { get; }
    public bool IsClean { get; }                // Supported && ErrorCode==None && 无 Error 且无 Warning

    public static ImageInspectionReport Create(string formatId, string filePath,
        IEnumerable<ImageInspectionIssue> issues = null, string summary = null);
    public static ImageInspectionReport CreateWithTotals(string formatId, string filePath,
        IEnumerable<ImageInspectionIssue> issues, string summary,
        IReadOnlyDictionary<string, int> actualCodeCounts);
    public static ImageInspectionReport Unsupported(string formatId, string filePath,
        string message, ImageErrorCode errorCode = ImageErrorCode.UnsupportedFormat);
    public ImageInspectionReport WithFilePath(string filePath);
}
```

`ImageErrorCode`：`None, InvalidPath, FileNotFound, Unreadable, UnsupportedFormat, LimitExceeded, InvalidData, UnexpectedError`。
报告规则：同代码问题展示上限（如每代码 100 条）+ 截断提示条目（`issue_limit_reached`），`TotalIssueCount` 与 `ActualCodeCounts` 保留真实值，与 S3 一致；`Unsupported(...)` 报告始终含 1 条 Error，`IsClean=false`。

### 5.2 格式注册与检测接口

```csharp
public interface IImageFormatInspector
{
    string FormatId { get; }                    // "png" / "jpeg" / "bmp"
    IReadOnlyList<string> Extensions { get; }   // ".png" / ".jpg",".jpeg" / ".bmp"
    ImageInspectionReport Inspect(string fullPath);
}

public sealed class ImageFormatRegistry
{
    // 注册时校验 FormatId 合法、扩展名小写带点、无重复扩展名；失败不半注册
    public void Register(IImageFormatInspector inspector);
    public bool TryGetByFormatId(string formatId, out IImageFormatInspector inspector);
    public bool TryGetByExtension(string extension, out IImageFormatInspector inspector);
    public ImageInspectionReport Inspect(string fullPath); // 异常/空报告统一兜底为 Unsupported 报告
    public static ImageFormatRegistry CreateDefault();     // png / jpeg / bmp
}
```

内部结构（实现细节，不对外暴露）：
- `PngStructure`：`List<PngChunk { Index, Type, Length, DataOffset, CrcOffset, CrcStored, CrcComputed, CrcValid, IsCritical }>`、`IhdrInfo`、`IendEndOffset`、`TrailingOffset`、`ChunkChainValid`；解析以 `ReadOnlySpan<byte>`/偏移描述，不复制块数据（修复时由规则按需拷贝）。
- `JpegStructure`：`List<JpegSegment { Marker, Offset, Length, DataOffset }>`、`SofInfo`、`EoiEndOffset`、`EntropyScanRanges`、`TrailingOffset`、`ChainValid`。
- `BmpStructure`：`DibSize`、`Width`、`Height`、`BitCount`、`Compression`、`PixelOffset`、`DeclaredFileSize`、`RequiredPixelBytes`、`PaletteBytes`。

### 5.3 修复规则接口

```csharp
public sealed class ImageRepairContext
{
    public string FormatId { get; }
    public byte[] SourceBytes { get; }          // 只读约定：规则不得修改该数组
    public ImageStructure Structure { get; }    // 已由服务解析并通过基础校验（格式对应）
    public int MaxOutputBytes { get; }          // 输出大小上限，超限失败
}

public sealed class ImageRepairRuleResult
{
    public string RuleId { get; }
    public bool Success { get; }
    public byte[] OutputBytes { get; }          // 成功时为新数组；失败为 null
    public int ChangeCount { get; }             // 修复的块/字段/字节数
    public string ChangeSummary { get; }        // 如 "删除 IEND 后 128 字节" / "重算 2 个块 CRC（IDAT、tEXt）"
    public string Message { get; }
    public bool HasChanges => Success && ChangeCount > 0;

    public static ImageRepairRuleResult Succeeded(string ruleId, byte[] output, int changeCount, string summary);
    public static ImageRepairRuleResult Failed(string ruleId, string message);
}

public interface IImageRepairRule
{
    string RuleId { get; }                      // 小写蛇形
    string DisplayName { get; }                 // 界面中文名
    string FormatId { get; }                    // 该规则适用格式
    IReadOnlyList<string> TargetIssueCodes { get; }
    ImageRepairRuleResult Apply(ImageRepairContext context); // 纯内存；不写盘、不修改输入
}

public sealed class ImageRepairRuleRegistry
{
    // 校验：formatId 合法；同格式不重复注册；规则非空；RuleId 同格式唯一；TargetIssueCodes 非空
    public void Register(string formatId, IEnumerable<IImageRepairRule> rules);
    public bool TryGetRules(string formatId, out IReadOnlyList<IImageRepairRule> rules);
    public static ImageRepairRuleRegistry CreateDefault();
}
```

`CreateDefault()` 默认顺序：
- `png`：`png_fix_chunk_crc`（`png_chunk_crc_mismatch`）→ `png_append_iend`（`png_missing_iend`）→ `png_strip_trailing_data`（`png_trailing_data`）
- `jpeg`：`jpeg_strip_trailing_data`（`jpeg_trailing_data`）
- `bmp`：`bmp_fix_file_size`（`bmp_declared_file_size_mismatch`）

规则契约（对应 S3 三条纪律）：
1. **纯内存**：只读 `context.SourceBytes` 与 `Structure`，返回新数组；失败不返回部分结果；
2. **不越权**：只处理目标问题；不删除/修改与目标无关的字节；
3. **可证明**：规则自身必须再次校验修复前提（不信任调用方），前提不满足返回 `Failed`（而不是输出可疑文件）。

### 5.4 服务层类型（`AssetRepairTool.Services`）

```csharp
public enum ImageInspectionState
{
    Clean, HasWarnings, HasErrors,
    FileCheckFailed, UnsupportedFormat, InspectionFailed, Stale
}

public sealed class ImageInspectionEntry
{
    public string AssetId { get; }
    public string FileName { get; }
    public string FullPath { get; }
    public ImageInspectionState State { get; }
    public ImageInspectionReport Report { get; }   // 仅前三种状态非空
    public string Message { get; }
    public DateTime InspectedAt { get; }
    public AssetFileSnapshot Snapshot { get; }     // 检测时的快照引用
    public bool IsReportState { get; }
    public bool HasReport { get; }
    // FromReport(...) / Failure(...) / AsStale(reason)
}

public sealed class ImageInspectionReportStore { /* Set / TryGet / Get / Invalidate / Remove / Clear / Prune */ }

public sealed class ImageInspectionService
{
    public const string TaskName = "检测图片";
    public ImageInspectionReportStore Store { get; }
    public ImageInspectionEntry Inspect(AssetItem item);              // 门禁 → 检测 → Store.Set → 日志
    public ImageInspectionEntry Inspect(AssetItem item, DateTime at);
    public ImageInspectionEntry RevalidateSelection(AssetItem item);  // 仅只读复检 + Id/快照绑定校验；失败转 Stale
    public int Prune(IReadOnlyList<AssetItem> items);
}
```

```csharp
public enum ImageRepairStatus
{
    Ready,                  // 仅用于预览
    Success, NoChanges, InvalidRequest, FileCheckFailed, UnsupportedFormat,
    ReadFailed, InspectionFailed, UnrepairableIssues, RuleFailed,
    OutputPathInvalid, OutputFileExists, WriteFailed, VerificationFailed,
    SourceModified, LimitExceeded, UnexpectedError
}

public sealed class ImageRepairRuleSummary
{
    public string RuleId { get; }
    public string DisplayName { get; }
    public int ChangeCount { get; }
    public string ChangeSummary { get; }
    public IReadOnlyList<string> TargetIssueCodes { get; }
}

public sealed class ImageRepairPreview
{
    public string AssetId { get; }
    public string FileName { get; }
    public string FormatId { get; }
    public string SourcePath { get; }
    public string OutputPath { get; }
    public AssetFileSnapshot Snapshot { get; }
    public ImageRepairStatus Status { get; }
    public bool CanExecute { get; }              // Status == Ready
    public bool HasChanges { get; }              // 至少一条规则产生变化
    public string BlockingReason { get; }
    public ImageInspectionReport BeforeReport { get; }
    public ImageInspectionReport PredictedAfterReport { get; } // 仅内存组装修复后字节的检测结果
    public IReadOnlyList<ImageRepairRuleSummary> PlannedRules { get; } // 仅含 ChangeCount > 0
    public int TotalChangeCount { get; }
    public IReadOnlyList<string> Warnings { get; }
    public string PredictedOutputSha256 { get; }
    public long PredictedOutputLength { get; }
    internal byte[] RepairedBytes { get; }       // 仅 CanExecute 时非空，内部用于执行
}

public sealed class ImageRepairResult
{
    public ImageRepairStatus Status { get; }
    public bool Success { get; }                 // Status == Success
    public bool Verified { get; }                // 写后全部校验通过
    public string AssetId { get; }
    public string FileName { get; }
    public string FormatId { get; }
    public string SourcePath { get; }
    public string OutputPath { get; }
    public DateTime RepairedAt { get; }
    public AssetFileSnapshot Snapshot { get; }
    public IReadOnlyList<ImageRepairRuleSummary> Rules { get; }
    public int TotalChangeCount { get; }
    public ImageInspectionReport BeforeReport { get; }
    public ImageInspectionReport AfterReport { get; }
    public bool SourceHashVerified { get; }
    public bool SourceUnchanged { get; }
    public bool OutputPayloadEquivalent { get; }      // 载荷等价校验（见 §6.3）
    public bool OutputReinspectionPassed { get; }
    public bool CleanupAttempted { get; }
    public bool CleanupSucceeded { get; }
    public IReadOnlyList<string> ResidualPaths { get; }
    public string FailureReason { get; }
    public string Summary { get; }
    public string TransactionDetail { get; }
}

public sealed class ImageRepairService
{
    public const string TaskName = "修复图片";
    public ImageRepairService(LoggingService logging, AssetTaskGate taskGate,
        IFileRecheckService recheck, ImageFormatRegistry formats, ImageRepairRuleRegistry rules);

    // 只读：不写文件、不写操作日志
    public ImageRepairPreview BuildPreview(AssetItem item, string outputPath,
        IReadOnlyList<string> selectedRuleIds = null);

    // 门禁复检（写日志）→ 内部重建预览 → 快照 → 规则 → 事务写入 → 写后验证 → 失败清理 → 结果/日志
    public ImageRepairResult Execute(AssetItem item, string outputPath,
        IReadOnlyList<string> selectedRuleIds = null, DateTime? repairedAt = null);
}
```

`ImageSourceSnapshot`（简化自 `ModelSourceSnapshot`）：把源文件复制到 `%TEMP%/AssetRepairTool/image-snap-<guid>/`，复制时流式 SHA-256 并与活源二次比对；提供 `OriginalPath/SnapshotPath/Sha256/FileLength`、`VerifyLiveUnchanged()`、`Dispose()`（清理失败记录 `ResidualPaths`）。

`ImageFileCommitTransaction`（简化自 `ObjFileCommitTransaction`）：`Commit(tempPath, finalPath)` 语义为“目标不存在才提交”：校验临时文件身份（长度+SHA-256）→ 再查目标不存在 → `File.Move` → 失败清理临时文件；不实现覆盖分支（本模块不允许覆盖已有输出）；返回 `ErrorCode/Message/CleanupReport`。

### 5.5 UI 层类型（`AssetRepairTool.Modules`）

| 类型 | 职责 |
|---|---|
| `ImageInspectionPresenter` | 纯 C#：`SetNoSelection/SetSelection(entry, fileName)/SetFilter/SelectIssue`；输出状态、计数、筛选列表、详情（含可修复性/建议规则）、空状态文案 |
| `ImageRepairPresenter` | 纯 C#：素材选择、当前格式可用规则、勾选集合、输出路径/错误、预览、结果、阶段、`CanChooseOutput/CanBuildPreview/CanExecute`、状态/提示/预览/结果文案格式化、`InvalidatePreview` |
| `ImageRepairFlow` | 纯 C#：`SelectAsset`（幂等：同 `Id` + 同 `FileSnapshot` 引用）、`SetRuleSelected`、`ChooseOutputPath`（`IFileSavePicker`，默认名/过滤/父目录）、`BuildPreview`、`BeginExecute`/`CompleteExecute`/`AbortPendingExecution`、`OnSourceFileRecheck` |
| `ImagePageController` | 绑定 UXML 控件、按钮事件、列表/选中生命周期；`OnSelectedItemChanged` 同时驱动预览与检测/修复选中状态；`OnItemsRefreshed` 清理 store；`OnActivated` 复检；`OnDeactivated/Dispose` 释放纹理与退订；保留受控测试入口（如 `SimulateRepairButtonForTesting`，与 S3 一致） |

---

## 6. 修复流程

### 6.1 检测流程

```text
用户点击“检测图片”
 → ImageInspectionService.Inspect(item)
   1. item == null → AssetTaskGate 未选择日志，返回 null
   2. item.ModuleType != Image → 警告日志，返回 null
   3. AssetTaskGate.CheckBeforeTask(Image, item, "检测图片")：只读复检 + 日志；失败 → 记录 Failure(FileCheckFailed)
   4. ImageFormatRegistry.Inspect(item.FullPath)（按扩展名分派；流式读取，上限 256 MB）
        PNG: 校验签名 → 遍历块（长度/边界/CRC）→ IHDR 校验 → PLTE/IDAT 序列 → IDAT zlib/deflate/Adler/长度 → IEND/尾部
        JPEG: SOI → 段链（含 SOS 熵扫描/重启/填充）→ SOF 校验 → EOI/尾部/多图
        BMP: BM → DIB 头 → 尺寸/位深/压缩 → bfSize/bfOffBits/像素长度/调色板
        → 问题列表（Severity/Code/Message/Location/Disposition/SuggestedRuleId）+ 真实计数
   5. 状态归一化：InspectionSupported=false / ErrorCode!=None → InspectionFailed；
      有 Error → HasErrors；无 Error 有 Warning → HasWarnings；否则 Clean
   6. Store.Set(entry)；写日志（成功/警告/错误）
 → ImageInspectionPresenter 刷新卡片
```

补充：检测对同一文件不缓存解析结果；`Store` 只保存报告对象。检测失败（不支持/异常/超限）不伪造问题列表。

### 6.2 预览 `BuildPreview`（只读，不写文件、不写操作日志）

1. 校验请求：`item != null` 且属于 `ModuleType.Image` 且 `FileSnapshot != null`；否则 `InvalidRequest` / `FileCheckFailed`。
2. 静默只读复检（直接调 `IFileRecheckService.Recheck(snapshot)`，不写日志）；失败 `FileCheckFailed`。
3. 解析格式：扩展名 → `ImageFormatRegistry`；未注册 → `UnsupportedFormat`。读取文件：空/不存在/不可读/超 64 MB → `FileCheckFailed` / `LimitExceeded`。
4. 建立 `ImageSourceSnapshot`（复制到临时目录 + SHA-256；后续读取/检测/规则都基于快照字节；失败清理临时目录）。
5. 检测源 → `BeforeReport`：
   - `InspectionSupported == false` 或 `ErrorCode != None` → `InspectionFailed`；
   - 报告有 Error **且** 其中存在 `AutoRepairable` 以外的问题 → 仍继续到第 7 步组合判定（以便 UI 能展示“哪些问题可修、哪些不可修”），但最终若仍有未解决 Error → 状态 `UnrepairableIssues`。
6. 解析选中的规则：`null` = 该格式全部规则（固定注册顺序）；空集合/空字符串/未知 ID/跨格式规则 → `InvalidRequest`。
7. 在内存按固定顺序应用选中规则（每条规则输出新字节数组，作为下一条输入；记录每条 `ChangeCount/ChangeSummary`；未产生变化的规则不进入 `PlannedRules`）；任何规则失败 → `RuleFailed` 并附原因；中间/最终输出超上限 → `LimitExceeded`。
8. 对最终修复字节做内存检测 → `PredictedAfterReport`；若仍存在 Error（包括未选规则对应的可修复问题，或不可修复问题）：
   - 若 Error 全部是“未选规则对应的可修复问题”且至少有一条规则产生变化：预览状态 `Ready` 但 `Warnings` 明确写出“未选择规则对应的错误将保留”（与 S3“未选择规则对应的问题保留”一致）；若没有任何变化 → `NoChanges`；
   - 若存在 `DetectOnly/NeedsManual` 的 Error → `UnrepairableIssues`（阻断，`BlockingReason` 列出剩余不可修复问题代码）。
9. 输出路径预检：非空；父目录存在；输出不是目录；输出扩展名对应 `FormatId` 与源一致（`.jpg/.jpeg` 视为同一格式）；输出路径不得等于源、不得位于源文件所在目录或其子目录（父目录/真实路径双重判断，复用 `PathRealPathHelper`）；输出文件不得已存在；文件名合法（`ValidateFileName`，拒绝保留设备名/非法字符/尾部空格点）；否则 `OutputPathInvalid` / `OutputFileExists`。
10. 生成提示 `Warnings`：如 CRC 修复的“仅恢复校验字段”提示；未选择规则的未修复问题；JPEG 结构检测不校验熵编码的说明；输出会改变文件大小等。
11. 全部通过 → `Status = Ready`，内部保存 `RepairedBytes`、预测输出长度/SHA-256、计划规则，返回预览。

**无变化判定**：所有选中规则 `ChangeCount == 0` 且源报告无需要处理的 Error → `NoChanges`（不产生输出）。若用户只勾选了某条规则而该规则对应问题不存在、同时存在其他未解决 Error → `NoChanges`/`UnrepairableIssues` 按上序判定，绝不伪装成功。

### 6.3 执行 `Execute`

```text
1. 校验请求（同预览第 1 步；未选择经 AssetTaskGate 写“未执行”日志）
2. AssetTaskGate.CheckBeforeTask(Image, item, "修复图片") —— 写日志；失败 FileCheckFailed
3. 内部重新执行预览构建（不重复写复检日志；基于新快照重新读取/检测/计算规则）
   预览未 Ready：按状态返回结果并写日志（NoChanges/InvalidRequest/UnsupportedFormat → Warning；
   InspectionFailed/UnrepairableIssues/FileCheckFailed/... → Error），不写任何输出文件
4. 记录基线：ImageSourceSnapshot 已含源 SHA-256（写前基线）
5. 应用选中规则得到最终输出字节（重新执行，不信任旧预览字节）
6. 写入输出：在输出目录创建临时文件（同目录，确保同卷）→ 写入字节并 flush/关闭
   → 校验临时文件长度/哈希 == 预期 → 目标不存在检查（已存在则 OutputFileExists）
   → Move 到最终路径（ImageFileCommitTransaction）；任何失败映射 WriteFailed/OutputFileExists/
     OutputPathInvalid 并清理临时文件
7. 写后验证（全部为文件级，基于输出文件重新读取）：
   a. 重新检测：ImageFormatRegistry.Inspect(outputPath) 成功、ErrorCode==None、InspectionSupported==true；
      目标问题代码（本次应用规则所消除的代码）真实计数必须为 0；
      不允许新增 Error / 新增 Warning 代码（允许问题总数减少；Info 除外）；
      若源报告存在未选规则对应的 Warning，允许保留（不判失败）；
   b. 载荷等价校验（按格式，见下表）；
   c. 源文件保护：重新计算活源 SHA-256 == 基线（且快照字节哈希 == 基线）；不一致 → SourceModified；
   d. 输出大小/哈希 == 规则预测值（预测仅在相同输入与规则下成立；已通过重新执行保证）
8. 任一步失败：删除本次创建的输出文件（长度+SHA-256 身份校验后删除；若目标在提交前已存在则绝不触碰）；
   记录 CleanupAttempted/CleanupSucceeded/ResidualPaths；返回对应失败状态（VerificationFailed /
   SourceModified / WriteFailed 等）
9. 全部通过：返回 Success（Verified=true、SourceHashVerified=true、SourceUnchanged=true、
   OutputPayloadEquivalent=true、OutputReinspectionPassed=true、FailureReason=""）；写成功日志
   （含输出路径、执行规则及变化、修复前后问题计数、验证结论、源文件未修改）
```

**载荷等价校验矩阵（写后验证的核心）**

| 格式 | 期望的字节级差异 | 强等价校验 |
|---|---|---|
| PNG | 仅：删除 IEND 后尾部字节（前缀）、追加 12 字节标准 IEND、被修复块的 4 字节 CRC | 逐块比较 `(Type, Data)` 序列与源完全相同（除新增 IEND）；对源与输出的 IDAT 串联数据分别解压，**解压后原始扫描线字节 SHA-256 必须一致**（证明像素数据未被改动/重编码）；IHDR 13 字节一致 |
| JPEG | 仅：删除 EOI 后尾部字节 | 输出长度 ≤ 源长度，且输出是源的逐字节前缀；段链 + 熵扫描走通到 EOI |
| BMP | 仅：偏移 `0x02..0x05` 的 `bfSize` 4 字节 | 输出与源等长；除 `[2,6)` 外全部字节一致；`bfSize` 等于实际长度 |

> 若校验规则本身因源文件/输出在验证期间被外部并发修改而失败，按失败处理并清理输出（不做“容忍”）。

### 6.4 失败清理与残留

- 仅清理**本次运行创建**的临时文件与输出文件；清理前校验文件身份（长度 + SHA-256），不删除任何运行前已存在的文件（若输出路径原本存在，预览/提交阶段已拒绝）。
- 清理失败时保留在 `ResidualPaths` 并在结果/日志中明确告知，绝不静默忽略。
- 快照临时目录同样在 `finally` 清理，清理失败并入 `ResidualPaths`。

### 6.5 原文件保护与路径安全

| 保护点 | 机制 |
|---|---|
| 原文件不被写入 | 全流程只读打开源文件；源只用于读取/快照/哈希；输出走独立路径；禁源目录与子目录 |
| 源文件未被篡改/替换 | 导入快照（门禁）+ 执行前 `ImageSourceSnapshot` SHA-256 基线 + 写后复算活源 SHA-256；不一致 `SourceModified` 并清理输出 |
| 不覆盖已有文件 | 输出路径预检 + 提交前再次检查 + `File.Move` 不覆盖语义；已存在 → `OutputFileExists` |
| 路径真实化 | `PathRealPathHelper.ResolveRealPath` 解析已存在父目录真实路径，判断是否位于源目录；符号链接/联接处理沿用其能力与已知限制 |
| 非法输出名 | `PathRealPathHelper.ValidateFileName` + 扩展名校验 + 目录存在校验 + 非目录校验 |
| 并发修改 | 快照 + 复制后二次哈希 + 写前/写后校验，发现变化即拒绝（非内核级原子隔离，与 S3 同级别承诺） |
| 大文件/异常输入 | 检测流式 + 上限；修复整文件上限 64 MB；解压长度/像素/尺寸上限；所有解析 64 位边界计算；每代码问题展示上限；异常统一兜底为失败结果，不崩溃、不留下半成品 |

### 6.6 日志策略

| 场景 | 类别 | 结果 |
|---|---|---|
| 检测通过（无问题） | 图片处理 | Success |
| 检测完成但有 Warning / 有 Error | 图片处理 | Warning / Error |
| 检测未执行/失败（复检失败、格式不支持、异常、超限） | 图片处理 | Warning / Error |
| 生成预览 | — | 不写日志（只读） |
| 执行：无变化 | 图片处理 | Warning |
| 执行：成功 | 图片处理 | Success |
| 执行：任一失败/阻止 | 图片处理 | Warning / Error |
| 列表移除/清空/导入 | 图片处理 | 沿用 `AssetImportService` 既有日志 |

---

## 7. 风险与限制

| # | 风险/限制 | 影响 | 缓解与说明 | 剩余风险 |
|---|---|---|---|---|
| R1 | “CRC 错”与“数据坏”难以绝对区分 | 重算 CRC 可能掩盖底层数据变化 | IDAT 强制整段解压 + 长度 + Adler-32 三重校验；IHDR/PLTE 字段校验；未知关键块不修；辅助块重算时明确风险提示；写后载荷等价校验 | 辅助块内容被改写无法被发现（仅元数据，不影响像素） |
| R2 | 严禁把重编码当修复 | 误导用户、二次损失 | MVP 不含任何解码重编码路径；规则仅局部字节写入；结果/日志文案统一“结构修复” | 未来 P2 内容处理需单独文案与验收 |
| R3 | JPEG 结构检测不等价于“图片一定可解码” | 可能报告“结构通过”但某解码器失败（如少见的算术编码/损坏的熵表） | 报告文案与检测卡片明确“仅容器结构检测，不验证熵编码/像素”；异常 SOF 标 Info；提供 `jpeg_exotic_sof` 提示 | 真实坏熵编码但结构完整文件会被判“结构通过” |
| R4 | 宽松解码器（Unity `LoadImage`、浏览器）可能打开损坏文件 | 用户误解“能打开=修好了” | 检测以严格规范为准；导入仍宽松（为可修复提供入口）；界面区分“导入成功/检测有错/修复成功” | — |
| R5 | EXIF 内嵌缩略图/MPO | 误把缩略图 EOI 当文件结尾、误裁追加图像 | 段链按长度跳过 APP 段；EOI 仅按熵扫描后的真实标记定位；尾部以 `FF D8` 开头不自动裁剪并单列代码 | 其他追加数据容器（厂商私有）无法穷举，统一交用户确认 |
| R6 | PNG 大文件/解压炸弹/整型溢出 | 内存膨胀、卡顿或异常 | 检测 256 MB 流式上限；修复 64 MB 上限；解压流式计数并在超出期望长度时立即中止；尺寸/期望字节数上限（见 §10.2）；64 位算术 | 上限内最大文件仍可能造成主线程秒级卡顿 |
| R7 | 同步执行阻塞 UI | 大文件检测/写后验证卡顿 | 与 S3 一致同步；限额 + 流式；异步/进度/取消留给后续统一任务流 | 暂不解决 |
| R8 | 快照弱判定（> 32 MB 不计算 SHA-256） | 门禁对超大文件只能比大小+时间 | 服务层自建 `ImageSourceSnapshot` 强制 SHA-256 基线并写后复核 | 门禁本身仍弱，但服务层兜底 |
| R9 | 输出路径与源目录保护较严格 | 用户不能把输出放源目录 | 与 S3 一致，设计使然；保存对话框默认指向父目录 | 用户可能不解，需要提示文案 |
| R10 | 真实路径解析依赖系统 API | 极端文件系统/权限下退化为词法比较 | 复用 `PathRealPathHelper` 既有行为与限制说明 | 低概率 |
| R11 | BMP 规则覆盖面窄 | 仅 `bfSize` 可修 | 其余显式只检测并说明原因；不补像素、不猜偏移 | 用户可能期望更多自动修复，需文案管理预期 |
| R12 | 测试样本与真实相机/软件产物差异 | 边界情况漏检（如 DNL 为零高度、异常 APP 段、超大 ICC） | 结构解析对未识别辅助段一律按长度跳过；真实图片人工回归；错误统一不崩溃 | 未知厂商格式可能仅能“结构通过” |
| R13 | 临时快照/输出残留 | 磁盘残留文件 | 失败清理 + 身份校验 + `ResidualPaths` 如实上报 | 清理被占用时残留 |
| R14 | 输出不自动重新导入 | 用户需手动导入验证 | 与 S3 一致；结果区展示输出路径与复检结论，用户可手动导入 | — |
| R15 | `System.IO.Compression.DeflateStream` 行为差异 | 极端数据流解压报错/提前结束 | 写后重新检测 + 解压长度/Adler 双校验；夹具覆盖多块 IDAT、空 deflate、截断流；若实现时发现 Unity profile 行为异常，改用自研最小 inflate（仍零依赖） | 需在实现阶段用夹具实测确认 |

---

## 8. 测试计划

### 8.1 夹具方案

- 目录：`Tests/TestData/Phase4/Images/`（沿用 `Tests/TestData/Phase3/Readers/` 约定：Unity 不导入、不进入 Player 构建）。
- 组成：
  - `README.md`：目录说明、夹具清单、基线关系、脚本用法；
  - `scripts/make_image_fixtures.py`：仅用 Python 标准库（`struct`/`zlib`/`hashlib`/`base64`）生成绝大多数夹具（PNG 可完全构造；JPEG 以仓库内一个最小基线 JPEG 为母本做字节级变异并计算基线；BMP 用 `struct` 构造）；脚本基于 `__file__` 定位，运行会覆盖归档（验证时复制到临时副本运行）；
  - `manifest.sha256.json` + `baselines/hashes-before-image.json` + `.gitattributes`（`* -text`）；
  - 母本：复用现有 `Tests/TestData/Phase3/Readers/img_jpg_progressive.jpg`（3,379 字节）、`img_png_640x360.png`（1,487 字节）作为正常基线来源（只读引用，不修改 Phase3 目录）；如需极小基线 JPEG，可用脚本从母本裁剪/复制，不引入外部图片版权素材；
  - 超大文件类夹具（> 64 MB）**不入库**：测试运行时在系统临时目录按需生成截断/稀疏/重复块文件，用后删除。
- 新增夹具体积控制：单个 ≤ 50 KB（除复用现有 Phase3 大文件外），总量目标 < 2 MB。

### 8.2 用例矩阵

| 类别 | 夹具（建议命名） | 期望检测结果 | 期望修复行为 | 自动化/人工 |
|---|---|---|---|---|
| 正常 PNG | `png_ok_rgb8.png`、`png_ok_rgba8.png`、`png_ok_gray1.png`、`png_ok_gray16.png`、`png_ok_palette.png`、`png_ok_interlaced.png`、`png_ok_multi_idat.png`、`png_ok_apng_like_ancillary.png` | 无 Error；`IsClean=true`（Info 可有） | 规则均 0 变化 → `NoChanges` | 自动化 + 人工预览 |
| 正常 JPEG | `jpeg_ok_baseline.jpg`、`jpeg_ok_progressive.jpg`（复用）、`jpeg_ok_restart.jpg`、`jpeg_ok_exif_thumb.jpg`、`jpeg_ok_stuffed_ff00.jpg` | 无 Error | 0 变化 → `NoChanges` | 自动化 + 人工预览 |
| 正常 BMP | `bmp_ok_24.bmp`、`bmp_ok_32.bmp`、`bmp_ok_topdown.bmp`、`bmp_ok_core.bmp`（复用）、`bmp_ok_bitfields.bmp`、`bmp_ok_rle8.bmp` | 无 Error（RLE/BITFIELDS 仅结构） | 0 变化 | 自动化 + 人工预览 |
| PNG 尾部数据 | `png_trailing_text.png`、`png_trailing_zeros.png`、`png_trailing_random.png`、`png_trailing_another_png.png` | Warning `png_trailing_data`；末者 `png_trailing_data_embedded_image`（只检测） | 前三个自动清理成功；末者阻断 | 自动化 + 人工 |
| PNG 缺 IEND | `png_missing_iend.png`、`png_missing_iend_trailing.png`、`png_missing_iend_truncated_idat.png` | Error `png_missing_iend`（前两可修）；第三个 `png_truncated_idat`（只检测） | 前两按规则顺序（CRC→IEND→尾部）修复；第三个 `UnrepairableIssues` | 自动化 + 人工 |
| PNG CRC 错误 | `png_crc_bad_idat.png`、`png_crc_bad_ihdr.png`、`png_crc_bad_plte.png`、`png_crc_bad_text.png`、`png_crc_multi.png`、`png_crc_bad_idat_data_corrupt.png`、`png_crc_bad_unknown_critical.png` | Error `png_chunk_crc_mismatch`；数据损坏者同时 `png_idat_inflate_failed`/只检测；未知关键块只检测 | 可修者仅 4 字节/块变化；损坏者阻断 | 自动化 + 人工 |
| PNG 截断 | `png_truncated_8bytes.png`、`png_truncated_ihdr.png`、`png_truncated_chunk_header.png`、`png_truncated_chunk_data.png`、`png_truncated_idat.png` | `png_invalid_signature`/`png_truncated_ihdr`/`png_truncated_chunk`/`png_truncated_idat` 等 | 全部只检测，预览阻断 | 自动化 |
| PNG 长度字段错误 | `png_chunk_len_too_large.png`、`png_chunk_len_overflow.png` | `png_chunk_length_out_of_bounds`（Error，只检测） | 预览阻断，不自动改写 | 自动化 |
| PNG 非法 IHDR/PLTE | `png_bad_colortype.png`、`png_bad_bitdepth.png`、`png_zero_width.png`、`png_zero_height.png`、`png_bad_compression.png`、`png_bad_interlace.png`、`png_missing_plte.png`、`png_bad_plte_len.png`、`png_plte_in_gray.png` | `png_invalid_ihdr`/`png_missing_plte`/`png_invalid_plte`/`png_unexpected_plte` | 只检测/需人工 | 自动化 |
| PNG 压缩流异常 | `png_zlib_header_bad.png`、`png_adler_mismatch.png`、`png_scanline_short.png`、`png_scanline_long.png`、`png_unknown_critical.png` | 对应 Error（`png_zlib_header_invalid` 等） | 只检测，阻断 | 自动化 |
| PNG 前导/异常数据 | `png_leading_garbage.png`、`png_jpeg_bytes_with_png_ext.png`、`png_empty.png`（导入层已拒绝，服务层防御） | `png_leading_data`/`png_invalid_signature` | 只检测 | 自动化 |
| JPEG 尾部数据 | `jpeg_trailing_text.jpg`、`jpeg_trailing_zeros.jpg`、`jpeg_exif_thumb_trailing.jpg`、`jpeg_mpf_second_image.jpg` | Warning `jpeg_trailing_data`；MPF 为 `jpeg_additional_image_data`（只检测） | 前三自动清理；MPF 阻断 | 自动化 + 人工 |
| JPEG 截断/结构错误 | `jpeg_missing_eoi.jpg`、`jpeg_truncated_entropy.jpg`、`jpeg_truncated_segment.jpg`、`jpeg_bad_segment_len_zero.jpg`、`jpeg_segment_overrun.jpg`、`jpeg_no_sof.jpg`、`jpeg_bad_sof_dims.jpg`、`jpeg_no_sos.jpg`、`jpeg_leading_garbage.jpg` | `jpeg_missing_eoi`/`jpeg_truncated_entropy_data`/`jpeg_truncated_segment`/`jpeg_invalid_segment_length`/`jpeg_missing_sof`/`jpeg_invalid_sof`/`jpeg_missing_sos`/`jpeg_leading_data` | 全部只检测，绝不补 EOI | 自动化 |
| JPEG 特殊编码 | `jpeg_lossless_sof3.jpg`、`jpeg_arithmetic.jpg`、`jpeg_zero_height_dnl.jpg` | `jpeg_exotic_sof`（Info/Warning）或 `jpeg_zero_height_dnl` | 只检测；不自动修 | 自动化（结构）+ 人工确认文案 |
| BMP 字段错误 | `bmp_declared_size_zero.bmp`、`bmp_declared_size_small.bmp`、`bmp_declared_size_big.bmp` | Warning `bmp_declared_file_size_mismatch` | 自动改 `bfSize`（仅 4 字节变化） | 自动化 + 人工 |
| BMP 截断/异常 | `bmp_truncated_header.bmp`、`bmp_invalid_dib.bmp`、`bmp_width_zero.bmp`、`bmp_height_zero.bmp`、`bmp_height_intmin.bmp`、`bmp_offset_small.bmp`、`bmp_offset_big.bmp`、`bmp_truncated_pixels.bmp`、`bmp_bad_palette.bmp`、`bmp_bad_signature.bmp` | 对应 `bmp_*` Error | 全部只检测（禁止补零） | 自动化 |
| 不支持的图片格式 | `gif_sample.gif`、`webp_sample.webp`（放测试目录但**不入图片列表**：导入层按扩展名拒绝 `UnsupportedFormat`）；`.txt` 改名 `.png`（`png_invalid_signature`） | 导入拒绝或检测 `png_invalid_signature` | 不进入修复 | 自动化 |
| 超大图片/文件 | 运行时临时生成：`png_huge_dims_claim.png`（IHDR 声明 100000×100000，小 IDAT）、`png_zip_bomb_like.png`（高压缩比）、`png_over_64mb.png`（> 64 MB 触发 `LimitExceeded`）、`png_over_256mb.png`（检测流式上限） | `png_invalid_ihdr`/`png_scanline_size_mismatch`/`LimitExceeded` | 检测/修复均在限额处安全返回，不 OOM、不长时间占满内存 | 自动化（临时文件，慢用例单独计时） |
| 特殊编码/异常数据 | `png_zero_len_idat_chunks.png`（多个 0 长度 IDAT + 正常 IDAT）、`png_ancillary_after_idat.png`、`png_text_after_iend_chunk.png`（IEND 后拼接完整块 → 尾部）、`png_interlaced_truncated.png`、`jpeg_multiple_sos_progressive.jpg`、`jpeg_comment_and_app_segments.jpg` | 按规范给出精确代码（不误报正常辅助块/不误判 IEND 后数据） | 可修/只检测按规则 | 自动化 + 人工 |

### 8.3 自动化与人工的分工

| 验证内容 | 方式 |
|---|---|
| 结构检测问题代码/等级/位置/可修复性、报告计数与截断 | **自动化**（夹具 + `ReaderSelfTest` 断言） |
| 5 条规则的输出字节精确变化、幂等性、不修改输入、前提不满足即失败 | **自动化**（直接规则单测 + 服务级端到端，含临时输出目录、临时源副本，绝不写归档夹具） |
| 预览只读（不写文件/不写日志/不改源）、`NoChanges`、未选规则保留、阻断场景、输出路径保护（同源/源目录/子目录/已存在/非法名/目录不存在）、源被修改检测（`SourceModified`）、写后验证失败清理（注入篡改规则/篡改格式检测器/受控文件系统） | **自动化**（沿用 S3 的 `RepairTestEnv` 模式：临时目录 + 桩规则/桩检测器/可注入失败的 `IImageFileSystem`） |
| 检测/修复服务异常兜底、并发占用清理失败 `ResidualPaths`、`ImageFileCommitTransaction` 身份校验与不覆盖 | **自动化** |
| UI 状态机 / Presenter / Flow / 控制器受控入口（模拟点击、切素材、删除、清空、复检失效、重复选中幂等） | **自动化**（不依赖真实窗口） |
| 真实图片修复后的**视觉与第三方解码器兼容性**：系统照片查看器/浏览器/Unity `ImagePreviewLoader` 能否打开、画面与尺寸是否一致；EXIF 方向/缩略图显示；渐进式/隔行/调色板/16 位显示 | **人工**（仓库内小夹具 + 外部真实图片：相机/手机 JPEG、带 ICC/EXIF 的图片、8 MP 以上大图、Windows 10/11 多解码器） |
| 真实鼠标界面回归（三分辨率、保存对话框、模块切换、日志） | **人工/脚本 UI 回归**（沿用 S3 仓库外 UI 回归脚本模式） |
| 真实大文件（接近 64 MB/256 MB 上限）耗时与内存监控 | **人工 + 脚本计时**（记录在验收文档） |

### 8.4 自动化测试组织（`ReaderSelfTest.cs` 新增方法）

- `TestImageDomainModels()`：Issue/Report 构建、计数、截断、`CreateWithTotals`、`Unsupported`、`WithFilePath`、`Disposition` 校验；
- `TestPngInspector()` / `TestJpegInspector()` / `TestBmpInspector()`：逐夹具断言问题代码/等级/位置/计数；
- `TestImageFormatRegistry()`：注册校验、重复扩展名/非法 ID 拒绝且不半注册、未知格式兜底；
- `TestImageRepairRules()`：5 条规则直接调用（成功、幂等、前提不满足失败、输出为新数组且输入未被修改、变化字节精确匹配）；
- `TestImageRepairRuleRegistry()`：默认顺序、重复注册/空规则/空目标代码/跨格式规则拒绝；
- `TestImageInspectionService()`：门禁、状态归一化、Store 绑定/失效/Prune、日志；
- `TestImageInspectionPresenter()`：筛选、选中、详情、空状态；
- `TestImageRepairService()`：预览字段与只读、执行成功全链路（含写后重新检测+载荷等价+源哈希不变）、各失败状态、输出路径安全、未选规则、`NoChanges`、`UnrepairableIssues`、规则组合顺序、清理/残留、确定性（同输入同输出哈希）；
- `TestImageRepairPresenter()` / `TestImageRepairFlow()` / `TestImagePageRepairUiWiring()`：状态机、保存对话框结果处理、幂等/失效、控制器接线（受控入口，不用反射）。

所有断言在原 `Run()` 中追加调用；**旧 1239 项断言不改**。

### 8.5 验收门槛（建议写入后续步骤文档）

1. Unity 编译 0 error / 0 warning；
2. `ReaderSelfTest.Run` 全量通过，旧断言零删改；
3. 夹具哈希基线一致（新增夹具纳入 `Tests/TestData/Phase4/Images/manifest.sha256.json`，生成脚本在临时副本可重现）；
4. Windows x64 构建成功，记录 `totalSize` 与增量，确认仍远低于 400 MB 约束；
5. `Build/` 不包含测试夹具名、`Tests/TestData`、`ReaderSelfTest`；
6. 真实鼠标 UI 回归与 Player 日志无 `Exception`/`NullReference`/`MissingReference`；
7. 人工真实图片样本修复前后预览/第三方看图器验证记录。

---

## 9. 预计开发步骤

| 步骤 | 内容 | 交付/验证 | 明确不做 |
|---|---|---|---|
| **5-1 夹具与基线** | 新建 `Tests/TestData/Phase4/Images/`；`scripts/make_image_fixtures.py`（标准库）；生成全部结构夹具 + 基线 + manifest + README；复用 Phase3 正常图作对照 | 脚本在临时副本运行后哈希与归档一致；夹具清单评审通过 | 不改业务代码；不改 Phase3 夹具 |
| **5-2 图片域检测内核** | `Images/` 基础模型（Issue/Report/Registry/ErrorCode）；PNG 解析/CRC/zlib 校验；JPEG 段链+熵扫描；BMP 头解析；三类 Inspector；对应单测 | 检测单测全绿：正常零 Error、异常代码/位置准确、异常输入不崩溃、限额生效 | 不做规则、不做服务/UI |
| **5-3 检测服务与 UI** | `ImageInspectionEntry/Store/Service`、`ImageInspectionPresenter`；`ImagePage.uxml` 新增检测卡片、`ImagePageController` 接入、`MainViewController` 组合根；`OnItemsRefreshed` 清理、`OnActivated` 复检；UI 接线测试 | 检测服务/生命周期/UI 接线测试通过；旧测试保留 | 不改导入/读取器/预览行为；不动其他模块 |
| **5-4 修复规则内核** | `IImageRepairRule`、`ImageRepairContext/Result`、`ImageRepairRuleRegistry`；5 条规则实现（含前提再校验、固定顺序、幂等、字节等价测试） | 规则单测通过（含损坏数据阻断、仅 4 字节变化、前缀等价、像素流哈希不变） | 不做服务/UI |
| **5-5 预览与执行服务** | `ImageRepairStatus/Preview/Result`、`ImageSourceSnapshot`、`ImageFileCommitTransaction`、`ImageRepairService`；写后重新检测 + 载荷等价校验 + 源保护 + 清理 + 日志；服务级端到端与故障注入测试（桩规则/桩检测器/受控文件系统） | 服务测试全绿（成功/各类失败/路径安全/阻断/清理残留/确定性） | 不做 UI；不引入第三方依赖 |
| **5-6 修复 UI 编排与页面接入** | `ImageRepairPresenter`、`ImageRepairFlow`、`ImagePageController` 修复卡片接线；保存对话框（默认 `*_repaired.*`、对应格式过滤、父目录）；占位按钮调整；状态机/幂等/失效测试；真实鼠标 UI 回归脚本 | Flow/Presenter/控制器测试通过；UI 真实交互验收（三分辨率） | 不动 OBJ/音频/天空盒 UI 与逻辑 |
| **5-7 全量验证与结项** | 全量 `ReaderSelfTest.Run`；Windows x64 构建与体积核对；Player 日志检查；真实图片人工回归；编写阶段说明与结项报告；审查整改 | 编译 0/0；全量测试通过；构建成功并记录 `totalSize`；结项文档完成 | 不扩展到内容处理/格式转换/异步 |

每步独立提交（建议提交信息沿用现有 `feat/fix/docs/test` 风格，具体以执行时为准）；每步结束确认 `git status` 干净、旧测试全部保留通过。

---

## 10. 依赖与发布体积评估

### 10.1 依赖清单

| 依赖 | 类型 | MVP 是否引入 | 说明 |
|---|---|---|---|
| .NET BCL `System.IO.Compression.DeflateStream`、`System.Security.Cryptography.SHA256`、`System.IO` | 运行时内置（Mono / .NET Standard 2.1） | **使用** | 已在项目中使用（`AssetFileSnapshots` 已用 `SHA256`；无新增程序集） |
| `UnityEngine.UIElements` / `UnityEngine.ImageConversionModule` | Unity 内置（`manifest.json` 已有） | 仅复用现有预览 | 无新增模块 |
| 第三方托管/原生库 | — | **不引入** | `Packages/manifest.json` 不变；无 DLL、无 NuGet、无运行时安装要求 |
| Python 3（仅开发机） | 测试夹具生成脚本 | 仅开发/验证阶段 | 产物随仓库归档；终端用户不需要 Python |

说明：Unity 的 .NET Standard 2.1 profile 不保证提供 .NET 6+ 的 `ZLibStream`，设计上不依赖它；zlib 头/Adler-32 由自研代码处理，deflate 主体用 `DeflateStream`。

### 10.2 体积、CPU、内存评估

| 项目 | 现状 / 估计 | 说明 |
|---|---|---|
| 当前开发构建 `summary.totalSize` | 91,109,967 字节（约 86.9 MiB，`Docs/21`） | 目视 `Build/` 目录约 87 MB（不含 `Build/Probe` 86 MB）；`summary.totalSize` 是 Unity 开发构建指标，不等同最终安装包 |
| MVP 代码增量 | 预计 3,500–5,000 行 C#（约 0.15–0.25 MB 源码/IL），**估计构建增量 < 0.5 MB** | 无新 DLL、无新资源；实际以构建 `totalSize` 差值为准 |
| 相对 400 MB 约束余量 | 当前余量约 300 MB 以上 | 即使未来叠加 P2（StbImageSharp < 0.5 MB 或 SkiaSharp 约 10 MB 级），仍在约束内；仍须在最终发布阶段按安装包口径复验 |
| 检测 CPU（典型） | 正常 1–8 MP 图片：PNG 解压校验约数十毫秒；JPEG/BMP 段扫描 < 10 ms | 主线程同步，一次性操作 |
| 检测 CPU（上限） | 64 MB 压缩 PNG 解压校验约 0.5–1.5 秒量级 | 取决于 deflate 压缩比与机器；需在上限内实测记录 |
| 修复内存峰值 | 源字节数组 ≤ 64 MB + 输出字节数组 ≤ 64 MB + 小缓冲（解压块 64 KB 等）；**峰值约 130–150 MB**（64 MB 输入时） | 预览与执行各持一份快照/输出；执行结束即释放；大文件限制避免常态占用 |
| 检测内存峰值 | 流式读取，不整文件载入；< 1–2 MB 缓冲 | 报告仅保存元数据与问题列表（每代码上限 100 条） |
| 临时磁盘 | 快照副本 = 源文件大小（≤ 64 MB 修复上限）；输出 = 输出大小 | 位于 `%TEMP%/AssetRepairTool/` 与输出目录临时文件；结束清理并上报残留 |
| 限额建议（需实现时定稿） | 检测：256 MB 流式；修复：64 MB；尺寸：宽/高 ≤ 1,000,000 且像素 ≤ 100,000,000 且期望解压字节 ≤ 512 MB；每代码问题展示 ≤ 100 条 | 防止解压炸弹/整型溢出/列表爆炸；超限返回 `LimitExceeded` 或 `png_invalid_ihdr` |

### 10.3 与现有 8 MB / 800 万像素预览限额的关系

- 预览限额（`ImagePreviewLoader`：8 MB / 8,000,000 像素）保持不变，仅控制“是否生成 `Texture2D` 预览”；
- 检测/修复限额独立且更宽（见上表），因此“不能预览的大图”仍然可以检测和修复（检测报告/修复结果不依赖纹理）；
- 结果区 MVP 只显示文本与路径，不强制加载修复后纹理；若后续要“预览修复结果”，复用 `ImagePreviewLoader` 对输出路径创建临时 `AssetItem` 或提供 `LoadPath` 重载即可（P2，不在本阶段）。

### 10.4 后续 P2 选项的体积/许可证备忘（仅记录，不实施）

| 选项 | 许可证 | 体积量级 | 备注 |
|---|---|---|---|
| StbImageSharp + StbImageWriteSharp | Public Domain（Unlicense）/ MIT | 各约 0.1–0.3 MB | 纯 C#，netstandard2.0；适合解码与 PNG 写出；宽松解码器 |
| Unity `ImageConversion` | Unity 许可（内置模块） | 0 新增 | 主线程；RGBA32 内存 4 B/像素（8 MP ≈ 32 MB/张）；JPEG 编码有损；丢失非像素元数据 |
| SkiaSharp | MIT（原生内含 libjpeg-turbo/libpng/libwebp/zlib 等，需随附许可证文本） | 约 10 MB 级（x64） | 仅在高性能/多格式内容处理立项时评估 |
| OpenCvSharp | Apache 2.0 / BSD | 数十 MB 级 | 不推荐 |
| ImageSharp | Six Labors Split License 1.0（构建许可要求） | 约 1–2 MB + 依赖 | 不推荐（许可证/Unity 适配） |

---

## 11. 待确认的默认决策与下一步

在进入编码前，请确认以下默认决策（本文按“建议值”撰写；如有不同意见可在下一步指令中调整）：

| # | 决策点 | 本文默认建议 |
|---|---|---|
| 1 | MVP 是否接受“JPEG 仅支持尾部清理，截断/缺 EOI 只检测” | **接受**（补 EOI 不等于恢复像素） |
| 2 | 是否包含 BMP 的 `bfSize` 修复规则 | **包含**（4 字节局部修复，风险低） |
| 3 | 内容处理（降噪/亮度/对比度/色彩校正）与格式转换、元数据清理 | **全部排除出 MVP**，P2 另行立项；现有两个占位按钮保留占位 |
| 4 | PNG CRC 修复对辅助块的处理 | **允许重算但强制风险提示**；IDAT 必须通过解压+Adler+长度校验才允许；未知关键块不修 |
| 5 | 检测/修复限额 | 检测 256 MB / 修复 64 MB；尺寸 ≤ 1,000,000 且像素 ≤ 100,000,000；实现阶段用实测校准 |
| 6 | 检测/修复仍为同步主线程 | **是**（与 S3、导入、预览一致；异步留待统一任务流） |
| 7 | 输出是否自动重新导入列表 | **否**（与 S3 一致） |
| 8 | 是否允许覆盖已有输出文件 | **否**（`OutputFileExists` 阻止，用户另选路径） |

**下一步指令前本任务停止**：不新增代码、不修改 UXML/USS/测试、不提交其他文件；本次仅新增本文档并独立提交 `docs: design image repair module MVP`。
