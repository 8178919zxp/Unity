# 第四阶段 S3：OBJ 自动修复模块整改总结与结项报告

> 工程：`D:\develop\Projects\AssetRepairTool-Dev`  
> 基线/结项验证 HEAD：`dab1bd4`（`fix: harden OBJ parser diagnostics and geometry validation`）  
> 分支：`main`  
> Unity：`6000.3.31f1`，目标平台 Windows 10/11 x64（Mono）  
> 编写日期：2026-12-30  
> 结论：**S3 OBJ 自动修复模块（含审查整改四批与夹具可复现化）正式结项**；图片、音频、天空盒模块未在本阶段开发。

---

## 1. S3 模块定位与范围

### 1.1 模块目标

在 S2 已完成的 OBJ 只读解析、只读语义检测、检测报告 UI 基础上，交付一个**安全、可复现、有校验兜底**的 OBJ 自动修复试点闭环：

1. 用户导入 OBJ 并在 3D 模型页执行检测、查看真实检测报告；
2. 选择三项低风险修复规则、通过 Windows 原生保存对话框指定独立输出路径；
3. 生成只读修复预览（不写文件、不写操作日志）；
4. 用户确认后执行修复：内存深拷贝并重映射索引 → 另存新 OBJ/配套 MTL → 重新读取 → 重新检测 → 数据一致性/MTL/源文件保护校验；
5. 展示成功/失败/无需修复结果、失败清理与残留信息；全程不修改源 OBJ 与源 MTL。

### 1.2 已实现功能（已开发并验收）

| 类别 | 已实现内容 |
|---|---|
| OBJ 解析 | `ObjModelCodec` 只读解析 `v/vt/vn/f/o/g/mtllib/usemtl`；正负索引、四种面角点形式、多边形保序不三角化、严格 UTF-8（BOM/LF/CRLF）、资源上限；解析警告上限与真实/展示/截断计数；UTF-8 错误行号与 0 基字节偏移 |
| OBJ 语义检测 | `ObjSemanticInspector`：缺失法线/UV（模型级）、无面、退化面、零面积面、重复顶点、零法线、超大坐标、未使用顶点/UV/法线/材质、无材质/无节点面、空节点、重复节点名、材质库/MTL 引用提示、非法材质/节点引用、`invalid_face_index` 防御；每代码最多展示 100 条并保留真实总数 |
| 修复规则 | `remove_unused_vertices`（`unused_vertex`）、`remove_unused_texcoords`（`unused_texcoord`）、`remove_unused_normals`（`unused_normal`） |
| 修复编排 | `ModelRepairRuleRegistry`、`ModelRepairService`（预览/执行）、`ModelRepairPreview`、`ModelRepairResult`、16 种 `ModelRepairStatus`（含 `FidelityLoss`） |
| 安全机制 | 源 OBJ + 实际引用 MTL 一致性快照（`ModelSourceSnapshot`）、源文件写前/写后 SHA-256 校验、事务提交/回滚（`ObjFileCommitTransaction`）、文件身份清理（长度 + SHA-256）、路径真实化（`PathRealPathHelper`）、不覆盖已有文件、不写源目录/子目录 |
| MTL 校验 | `ObjMtlReader` 最小严格解析：仅支持 `newmtl` + `Kd`；修复后校验输出 OBJ 的 `mtllib` 唯一指向、MTL 存在/可解析、材质数量/名称/顺序/`Kd` 数值及 `usemtl` 对应 |
| 数据保真 | 无法无损保留的 OBJ/MTL 特性在预览阶段阻断为 `FidelityLoss`；安全规范化（注释/空白/负索引写法/浮点文本等）明确说明 |
| UI | 3D 模型页检测报告卡片（结论、计数、筛选、虚拟化问题列表、详情）；自动修复卡片（三规则复选、输出路径、只读预览、确认执行、成功/失败/无需修复结果）；`WindowsSaveFilePicker`（COM `IFileSaveDialog`） |
| 生命周期 | 检测报告按 `AssetItem.Id` + `FileSnapshot` 绑定；修复预览同素材重复点击幂等、快照变化/切换/删除/清空/重导失效、切模块复检、Dispose 退订 |
| 测试资源 | 仓库内 `Tests/TestData/Phase3/Readers/`：114 个夹具、8 份哈希基线、6 个相对路径生成脚本、`manifest.sha256.json`、`.gitattributes` |

### 1.3 不支持的功能（明确未实现）

- 不自动补全缺失法线/UV；
- 不修复退化面、零面积面、重复顶点、零法线、超大坐标；
- 不删除未使用材质、不修复材质/节点一致性、不处理空节点/重名节点；
- 不解析/修复/导出贴图纹理引用，不处理 `map_*`、`Ka/Ks/Ke/Ns/Ni/d/Tr/illum` 等 MTL 属性；
- 不修复多网格、嵌套/乱序节点、材质面后空 `usemtl` 等写入器不支持的文档；
- 不执行原地修复、不覆盖已有输出、不自动回写源文件；
- 不提供异步进度/取消（当前同步执行）；
- 不实现 FBX、GLB/glTF、DAE 的修复/导出，也不支持 FBX 动画/蒙皮高保真往返。

### 1.4 后续可扩展方向（规划，尚未实现）

- S4/S7：GLB/glTF、FBX、DAE 编解码原型评估与接入（见 `Docs/05`，均为未实现规划）；
- 更多修复规则（需单独设计、预览、回滚与验收）；
- MTL 更丰富子集与纹理处理（需重新评估写入器能力边界）；
- S9 统一后台任务流（进度/取消/批量）；
- 修复输出自动导入或批量修复；
- 更细的路径/文件系统隔离（符号链接、并发锁语义增强）。

---

## 2. 完整技术架构

### 2.1 组件清单与职责

| 组件 | 职责 |
|---|---|
| `ObjModelCodec` | `IModelCodec` 实现：格式/能力声明、`Read`、`Inspect`、`Write`；内部 `ObjParser`、`ObjWriter`、UTF-8 预校验、警告上限与计数 |
| `ModelCodecRegistry` | 按格式 ID/扩展名注册、查找、读写检测分派与异常兜底 |
| `ObjSemanticInspector` | 只读语义检测；`BuildReport` 合并解析报告真实计数；`ClassifyArea` 面积分类索引防御 |
| `ModelInspectionReport` / `ModelInspectionIssue` | 问题等级/代码/描述/位置、真实总数、展示/截断计数、实际/展示/截断警告数 |
| `ModelInspectionService` / `ModelInspectionReportStore` | 检测编排、门禁复检、状态归一化、按 `AssetItem.Id` 存储与失效清理 |
| `ModelInspectionPresenter` | 检测报告纯 C# 视图状态（结论/计数/筛选/选中详情/空状态） |
| `ModelRepairRuleRegistry` | 修复规则注册（默认 OBJ 顺序：顶点→UV→法线），重复/非法原子拒绝 |
| `IModelRepairRule` / 三条规则 | 纯内存深拷贝与索引重映射；不读写磁盘 |
| `ObjIndexRemapHelper` | 整篇文档契约校验、深拷贝、逐网格使用统计、旧→新映射、面重建 |
| `ModelRepairService` | 预览/执行编排：门禁、快照、读取/检测、保真/纹理/写入器兼容预检、规则执行、输出路径保护、写入、重新读取/检测、数据/MTL/报告/源文件校验、失败清理、日志与结果 |
| `ModelRepairPreview` / `ModelRepairResult` / `ModelRepairStatus` | 预览、结果（含源/输出/MTL 路径、时间、规则、前后计数/报告、清理/回滚/残留、失败原因）与状态 |
| `ModelRepairPresenter` / `ModelRepairFlow` | 修复 UI 纯 C# 视图状态/失效状态机与流程编排（保存路径、预览、执行、异常/生命周期） |
| `ModelPageController` / `ModulePageController` / `MainViewController` | UI 绑定、生命周期、组合根（注册 `ObjModelCodec`、修复规则/服务、保存对话框），全部在 `Assets/Scripts` 编辑器/运行时层（`ReaderSelfTest` 在 `Assets/Editor`） |
| `AssetTaskGate` / `IFileRecheckService` / `AssetFileSnapshot` | 检测/修复操作前统一文件状态复检与日志；导入快照 |
| `ModelSourceSnapshot` | 源 OBJ + 实际存在 MTL 复制到临时目录并计算 SHA-256；同一快照用于读取/检测/规则；写前写后校验活源；清理残留上报 |
| `ObjMtlReader` | 最小严格 MTL 读取/校验（`newmtl` + `Kd`） |
| `ObjFileCommitTransaction` / `ObjWriteTransaction` | 临时文件提交、已有文件备份/回滚、文件身份（长度+SHA-256）校验、结构化残留与事务详情 |
| `PathRealPathHelper` | Windows `GetFinalPathNameByHandleW` 真实路径、目录包含判断、非法文件名/设备名校验 |
| `WindowsSaveFilePicker` / `FileDialogInterop` | COM `IFileSaveDialog` 原生保存对话框（默认名 `_repaired.obj`、过滤 `*.obj`、默认目录避开源目录） |
| `LoggingService` | 操作日志；预览只读不写日志，执行/门禁/失败写入日志 |

### 2.2 调用关系图

```text
MainViewController（组合根）
 ├─ 创建 LoggingService / AssetImportService / AssetFileRecheckService / AssetTaskGate
 ├─ 创建 ModelCodecRegistry → 注册 ObjModelCodec
 ├─ 创建 ModelInspectionService → ModelInspectionReportStore
 ├─ 创建 ModelRepairService（ModelRepairRuleRegistry.CreateDefault()）
 ├─ 创建 FilePickerFactory.Create() / CreateSavePicker()
 └─ ModelPageController
      ├─ AssetListView / ModulePageController（选中、删除、清空、刷新）
      ├─ 检测：ModelInspectionPresenter ← ModelInspectionService
      │     └─ AssetTaskGate → IFileRecheckService
      │     └─ ModelCodecRegistry → ObjModelCodec.Inspect
      │            └─ ObjParser + ObjSemanticInspector
      └─ 修复：ModelRepairFlow → ModelRepairPresenter
            ├─ IFileSavePicker（WindowsSaveFilePicker）
            └─ ModelRepairService
                 ├─ AssetTaskGate / IFileRecheckService（写日志）
                 ├─ ModelSourceSnapshot（源 OBJ + 源 MTL 快照/SHA-256）
                 ├─ ModelCodecRegistry
                 │    ├─ ObjModelCodec.Read / Inspect → ObjSemanticInspector
                 │    └─ ObjModelCodec.Write → ObjWriter → ObjFileCommitTransaction
                 │                               └─ PathRealPathHelper / ObjMtlReader（校验辅助）
                 ├─ ModelRepairRuleRegistry → UnusedVertex/TexCoord/NormalRepairRule
                 │                              └─ ObjIndexRemapHelper
                 ├─ ObjMtlReader（源 MTL 保真校验 + 输出 MTL/材质校验）
                 ├─ PathRealPathHelper（输出路径真实路径保护）
                 └─ LoggingService
```

### 2.3 检测与修复主流程

**检测**：导入成功（生成 `AssetFileSnapshot`）→ 3D 页选中 OBJ → `AssetTaskGate` 复检 → `ModelCodecRegistry.Inspect` → 解析报告（警告/信息）→ `ObjSemanticInspector` 追加语义问题并合并真实计数 → 报告绑定 `AssetItem.Id + FileSnapshot` 存入 store → UI 展示结论/计数/筛选列表/详情。

**修复**：选中 OBJ → 规则默认三项全选 → 选择独立输出 `.obj` 路径 → `BuildPreview`（只读，不写文件/日志）→ 复检 + 源快照 + 读取/检测 + 保真/纹理/写入器兼容/输出路径预检 + 内存执行规则得到修复文档与精确删除数 → 展示预览 → 用户确认 `Execute` → 门禁复检 → 重新基于源快照建立预览 → 捕获源 OBJ/MTL 基线 → `Write`（默认不覆盖）→ 重新 `Read`/`Inspect` 输出 → 数据一致性/MTL/报告/源文件指纹校验 → 成功保留输出，任一失败按状态清理本次输出并报告残留。

---

## 3. 三条自动修复规则

三条规则均为纯内存操作：先对整篇文档做契约校验（网格/面/节点/材质/纹理非 null、层级/材质/面各类索引范围与长度），任一非法立即失败且不返回部分修复文档；随后完整深拷贝文档及内部集合，绝不修改源 `ModelDocument`/`ModelMesh`/`ModelFace`。多网格文档按各网格局部索引独立处理，不跨网格混用。

| 规则 | RuleId | 目标检测代码 | 触发/删除逻辑 | 角点数组与 `-1` 处理 |
|---|---|---|---|---|
| 删除未使用顶点 | `remove_unused_vertices` | `unused_vertex` | 扫描全部面 `PositionIndices` 统计引用；删除未被任何面引用的顶点，按原顺序保留被引用顶点，建立旧→新映射并重映射全部面的顶点索引 | 顶点索引必填非负；不改变面顺序、角点数量、材质/节点引用 |
| 删除未使用 UV | `remove_unused_texcoords` | `unused_texcoord` | 仅统计面 `TexCoordIndices` 中 `>=0` 的索引；删除未引用 UV，按原顺序保留并重映射有效索引 | `-1` 保留为缺失标记，不参与映射；空数组保持为空；若全部 UV 被删光，将面 UV 数组规范化为空数组；不生成 UV |
| 删除未使用法线 | `remove_unused_normals` | `unused_normal` | 仅统计面 `NormalIndices` 中 `>=0` 的索引；删除未引用法线并重映射 | 同 UV：保留 `-1`、空数组；整类删光规范化为空数组；不生成法线 |

要点：

- **规则前整篇校验**：非法索引、越界/负索引、非法材质/节点/纹理引用、null 面等直接失败，不做部分修复；无面网格不执行删除（与检测器只报 `no_faces` 一致）；0 删除时仍返回深拷贝新文档。
- **组合顺序**：默认顺序 顶点→UV→法线；三条规则属性相互独立，不同顺序最终文档语义一致；重复应用幂等；某条规则 0 删除不影响其他规则。
- **精确数量**：规则删除数由文档实际统计，不受检测报告每代码 100 条展示上限影响（如 105 个未使用项仍精确删除 105 个）。
- **多 Mesh**：每条规则逐网格独立统计/重映射，各网格的顶点/UV/法线索引空间互不串用；但当前 `ObjWriter` 仅支持单网格写出，服务层会对多网格文档返回 `WriterIncompatible`，因此 UI 修复仅能对单网格 OBJ 成功执行。
- **修复前预览**：`BuildPreview` 在内存运行规则并返回每条规则名称/实际删除数/总删除数/修复前报告/警告/阻断原因；不写文件、不写日志、不改源文档/源 MTL。无可修复项返回 `NoChanges`，不会伪装为成功。
- **修复后验证**：写入后重新读取/检测输出 OBJ：
  1. 本次实际应用规则的目标问题代码按**真实问题总数**必须为 0；
  2. 不允许出现新 Error；各问题代码真实计数不得高于修复前（仅允许删除全部 UV/法线后新增对应 `missing_texcoords`/`missing_normals`，以及含材质时允许 `mtl_not_parsed` ≤1 等有明确条件的规范化项）；
  3. 完整数据比较：网格结构、顶点/UV/法线数值与顺序、面数量/角点/全部索引/材质/节点、材质名称与 `Kd`（以校验通过的输出 MTL 实际值参与颜色比较）、`DiffuseTextureIndex`、纹理明细、节点名称/父子/`MeshIndex`；允许写入器已知规范化（网格名、源路径、节点 `MeshIndex` 未指定、空数组与全 `-1` 等价、MTL 内容/`mtllib` 规范化）；
  4. 输出 OBJ 只能引用预期输出 MTL，MTL 必须存在且通过最小 MTL 严格解析，材质数量/名称/顺序/`Kd` 与 `usemtl` 对应一致；
  5. 源 OBJ 与源 MTL 写前写后 SHA-256 必须与基线一致；否则 `SourceModified` 并清理输出。
- **不支持的输入**：解析失败、存在 Error 的文档、纹理引用/纹理列表、源 MTL 含 `newmtl`/`Kd` 之外指令或额外/缺失材质、源 OBJ 含顶点颜色/非单位 w/额外分量/s 平滑组/`l`/`p`/未知指令/一行多组名/根级 `g` 等无法无损保留特性 → 预览阶段按 `FidelityLoss`/`OutputPathInvalid`/`WriterIncompatible` 等阻断，不执行写入。

---

## 4. 四批代码整改记录

> 独立审查报告：`Docs/15_第四阶段_S3_OBJ自动修复模块独立代码审查报告.md`（提交 `e267368`），结论为“有条件通过”，要求整改 P2-01～P2-06 并评估 P3 项。  
> S3 基础实现提交：`80412f6`（规则内核）→ `b1d4882`（预览/执行服务）→ `d6bf1c6`（UI 接入）。

### 4.1 第一批：文件完整性、MTL 依赖验证、事务安全、路径安全（提交 `f242cb8`）

| 项目 | 内容 |
|---|---|
| 原问题/根因 | P2-02：修复后仅验证 OBJ，未验证配套 MTL 是否存在/可解析/材质一致；P2-03：`ObjWriter` 回滚静默吞异常，写失败可能残留无提示；P2-04：复检→读取→检测→记录哈希之间存在 TOCTOU 窗口；P2-06：纹理引用仅警告不拒绝；P3-01：清理按路径直接删存在窄竞态误删风险；P3-07：符号链接/目录联接/8.3 短名可绕过源目录字符串保护 |
| 解决方案 | 新增 `ObjMtlReader` 最小严格 MTL（仅 `newmtl`+`Kd`，拒绝贴图/光照/透明度/重复/非法 UTF-8 等）；`VerifyOutputMaterialLibrary` 校验输出 `mtllib` 唯一、MTL 存在可读、材质数量/名称/顺序/`Kd`/`usemtl`；新增 `ObjFileCommitTransaction` 替代静默回滚，记录回滚/恢复/残留/详情，删除前校验文件身份（长度+SHA-256）；`ModelSourceSnapshot` 将源 OBJ+实际 MTL 复制到临时快照并在写前/写后校验活源哈希；纹理引用在写入器与服务层硬拒绝；`PathRealPathHelper` 以 `GetFinalPathNameByHandleW` 做真实路径/目录包含校验及 Windows 文件名校验 |
| 主要修改文件 | `ObjMtlReader.cs`、`ObjWriteTransaction.cs`、`PathRealPathHelper.cs`、`ModelSourceSnapshot.cs`（新增）；`ModelWriteResult.cs`、`ModelInspectionReport.cs`、`ObjModelCodec.cs`、`ModelRepairResult.cs`、`ModelRepairService.cs`、`ModelRepairPresenter.cs`、`ReaderSelfTest.cs` |
| 测试结果 | 1022 passed / 0 failed（旧 923 全保留；纹理旧断言按“硬拒绝”收紧 1→3 项，净增 99）；编译 0/0；x64 构建 91,094,095 字节；UI 224/224（46 截图）+ 35/35；日志无异常；夹具哈希不变 |
| 已知限制 | 并发无法绝对原子隔离，仅通过共享只读打开+二次哈希+写前写后校验发现并拒绝；快照复制增加大文件 I/O；真实路径解析失败时退化为词法比较；事务失败注入测试使用受控 `IObjFileSystem` 替身，真实文件端到端覆盖成功/拒绝/清理路径 |

### 4.2 第二批：OBJ 数据保真、静默数据丢失防护、问题计数准确性（提交 `a311e96`）

| 项目 | 内容 |
|---|---|
| 原问题/根因 | P2-05：未建模特性（顶点颜色、非单位 w、`vt`/`vn` 多余分量、`s` 平滑组、`l`/`p`、未知指令、一行多组名、根级 `g`、源 MTL 不支持指令/额外材质）会在写回时静默丢失；P3-02：数据比较遗漏材质颜色、纹理明细、`Node.MeshIndex`；P3-03：报告每代码 100 条截断使修复校验可能用展示条数误判；P3-04：根级 `g` 导出为 `o` 语义变化 |
| 解决方案 | 解析器增加保真分类：阻断码（`unsupported_vertex_w`/`unsupported_vertex_color`/`unsupported_component`/`unsupported_smoothing`/`unsupported_line_element`/`unsupported_point_element`/`unsupported_directive`/`multiple_group_names`/`root_group_promoted_to_object`）与安全规范化码（`normalized_vertex_w`、`normalized_smoothing_off`、`partial_component`、`empty_directive_argument`）；服务层 `CheckObjFidelity` 命中阻断码即 `FidelityLoss`；`ApplyMaterialLibraryFidelity` 校验实际存在源 MTL，仅接受 `newmtl`+`Kd` 且材质集合与 OBJ 使用集合完全一致（无额外/缺失/多 MTL 冲突），通过后把 `Kd` 按名称合并入工作文档；数据比较补齐材质颜色/纹理引用索引/纹理明细/`Node.MeshIndex` 并公开 `CompareDocumentsForVerification`；检测报告新增 `TotalIssueCount/ListedIssueCount/TruncatedIssueCount/GetTotalIssueCount/ActualCodeCounts/CreateWithTotals`，检测器输出每代码真实总数；修复报告校验改用真实总数并收紧白名单；根级 `g` 直接阻断 |
| 主要修改文件 | `ObjModelCodec.cs`、`ModelInspectionReport.cs`、`ObjSemanticInspector.cs`、`ModelRepairStatus.cs`、`ModelRepairService.cs`、`ModelSourceSnapshot.cs`、`ModelRepairPresenter.cs`、`ReaderSelfTest.cs`；新增 `testdata` 保真夹具 16 个（已归档到 `Tests/TestData/Phase3/Readers/fidelity`） |
| 测试结果 | 1151 passed / 0 failed（1022 保留，净增 129）；编译 0/0；x64 构建 91,104,335 字节；UI 224/224 + 35/35；日志无异常；夹具哈希不变 |
| 已知限制 | 仅支持可无损往返的 OBJ 网格子集，超出子集一律 `FidelityLoss` 不降级；`vt` 单分量仍为 Warning 但允许修复；无 `mtllib`/引用文件不存在时生成默认 `Kd=0.8` MTL 属规范化；行为收紧后更新了 3 处旧断言预期（`obj_unknown_directives` 分类、`obj_unsupported_extras` 拆分、旧测试源 MTL 改为与 OBJ 匹配），详见 `Docs/17` |

### 4.3 第三批：重复选择幂等、UI 测试移除反射（提交 `cc2cfd1`）

| 项目 | 内容 |
|---|---|
| 原问题/根因 | P2-01：`AssetListView` 行点击无条件触发 `SelectAsset`，重复点击已选素材清空输出路径/有效预览/结果/规则勾选；P3-08：UI 接线测试通过反射读取 `Clickable` 私有字段，脆弱且绑定实现细节 |
| 解决方案 | Presenter/Flow/Controller 三层按“相同 `AssetItem.Id` + 同一 `FileSnapshot` 引用”实现幂等：重复点击保留输出路径、有效预览、结果、规则与同素材排队执行，但仍执行检测复检与 `IFileRecheckService` 文件复检（源文件变化/复检失败时旧预览失效）；相同 Id 新快照/不同素材完整重置并取消排队；删除/清空/同路径重导清理；新增 `ModulePageController.TrySelectAsset` 与 `ModelPageController` 受控测试入口（`IsRepairUiBound`、`SimulateRepairButtonForTesting`、`SimulateRepairRuleToggleForTesting`），删除反射用法（`System.Reflection`/`GetField`/`BindingFlags` 为 0） |
| 主要修改文件 | `ModelRepairPresenter.cs`、`ModelRepairFlow.cs`、`ModulePageController.cs`、`ModelPageController.cs`、`ReaderSelfTest.cs` |
| 测试结果 | 1210 passed / 0 failed（1151 保留，净增 59）；编译 0/0；x64 构建 91,105,359 字节；UI 224/224 + 35/35 + 重复点击专项真实鼠标 22/22；日志无异常；夹具哈希不变 |
| 已知限制 | 重复点击仍触发只读文件复检与检测面板刷新（有意保留）；受控测试入口仍影响 `ModelPageController` 少量状态但非正式用户界面逻辑 |

### 4.4 测试夹具与回归环境可复现化（提交 `b7f4df8`、`ac0221c`）

| 项目 | 内容 |
|---|---|
| 原问题/根因 | 第三批发现全部夹具/基线/生成脚本位于仓库外个人绝对路径，干净克隆无法运行 `ReaderSelfTest` |
| 解决方案 | 新增 `Tests/TestData/Phase3/Readers/` 归档 114 个夹具、8 份基线、6 个基于 `__file__` 相对路径脚本、`manifest.sha256.json`、`README.md`、`.gitattributes`（`* -text` 禁止行尾转换）；`ReaderSelfTest` 优先 `ASSET_REPAIR_TEST_DIR`，默认 `Application.dataPath/../Tests/TestData/Phase3/Readers`，缺目录/子目录明确抛错 |
| 主要修改文件 | `ReaderSelfTest.cs`；新增 `Tests/TestData/Phase3/Readers/**`、`Docs/19_*` |
| 测试结果 | 1210 passed / 0 failed（归档迁移，无逻辑新增）；6 个脚本临时副本运行后夹具/基线逐字节一致；外部目录隔离及独立干净克隆下 1210/1210；编译 0/0；x64 构建 91,105,359 字节；UI 224/224 + 35/35；114 夹具哈希一致 |
| 已知限制 | 3 个后续图片夹具与 3 份历史基线 JSON 无生成脚本，按原始字节归档；生成脚本默认写归档目录，验证时需复制到临时副本；`make_readers_fixtures.py` 依赖 Python `Pillow`，其余标准库 |

### 4.5 第四批：解析警告上限、UTF-8 编码诊断、几何索引防御（提交 `dab1bd4`）

| 项目 | 内容 |
|---|---|
| 原问题/根因 | P3-05：解析警告对象无上限；报告无法区分真实/展示/截断警告数；非法 UTF-8 缺行号/字节位置；P3-06：`IsZeroArea` 直接按面索引访问顶点数组，缺少负索引/越界/空数组防御，非法数据可能抛出越界异常或被误判零面积 |
| 解决方案 | 解析器 `MaxParseWarnings=100`，超限后不再创建警告对象，保留 `ActualWarningCount/DisplayedWarningCount/TruncatedWarningCount` 并追加 `issue_limit_reached`；未知指令最多跟踪 1024 类后合并溢出警告；`ModelInspectionReport` 新增实际/展示/截断警告计数；`Inspect` 合并解析真实计数；流式严格 UTF-8 预校验定位 `line N, byte M`（1 基行号、0 基字节偏移），无法定位时标记 `unknown`；`ObjSemanticInspector.ClassifyArea` 索引防御返回 `InvalidData`，`InspectMesh` 前置校验并报 Error `invalid_face_index`，跳过零面积误判且不影响合法数据 |
| 主要修改文件 | `ObjModelCodec.cs`、`ModelInspectionReport.cs`、`ObjSemanticInspector.cs`、`AssemblyInfo.cs`（InternalsVisibleTo）、`ReaderSelfTest.cs`、`Docs/20_*` |
| 测试结果 | 1239 passed / 0 failed（1210 保留，新增 29：诊断 16 + 几何 13）；编译 0/0；x64 构建 91,109,967 字节；UI 224/224 + 35/35；日志无异常；114 夹具哈希不变 |
| 已知限制 | 超过 1024 种不同未知指令时超出部分合并为 1 条溢出警告（实际警告计数按已跟踪类+溢出桶统计）；编码校验与解析分两次读取（仍受 64MB 上限）；并发修改由快照流程处理，非内核级原子隔离；`invalid_face_index` 分支通过内存构造文档覆盖（正常解析入口已拒绝非法索引） |

---

## 5. 测试体系

### 5.1 现有测试资产

| 资产 | 数量/位置 | 说明 |
|---|---|---|
| 自动化测试 | **1239 项**，`Assets/Editor/ReaderSelfTest.cs` | 入口 `AssetRepairTool.EditorTools.ReaderSelfTest.Run`；编辑器中运行，不进入 Player；结果 JSON 含 `passed/failed/failures/logEntries` |
| 真实鼠标 UI 回归 | **224 项** | 1280×720、1600×900、1920×1080 + 1600×900 额外场景（保存对话框、规则失效、执行失败、`NoChanges`、MTL、模块切换、清空/重导等）；48 张截图为完整一轮典型输出 |
| 既有 UI 回归 | **35 项** | 第三阶段独立构建界面回归，持续保留 |
| 归档夹具 | **114 个**，`Tests/TestData/Phase3/Readers/` | 根 45、`obj` 18、`obj-inspect` 13、`repair` 14、`fidelity` 16、`wav-boundary` 8；10,183,634 字节 |
| 哈希基线 | 8 份 | `hashes-before-readers.json`（42）、`hashes-after-ui.json`（45）、`baselines/hashes-before-phase3-final.json`（45）、`baselines/hashes-wav-boundary-before.json`（8）、`obj`/`obj-inspect`/`repair`/`fidelity` 子目录基线各 1 份（合计 111 条，另有 3 个后续图片夹具由根目录 45 条基线覆盖） |
| 生成脚本 | 6 个，`Tests/.../scripts/` | `make_readers_fixtures.py`（Pillow）、`make_obj_fixtures.py`、`make_obj_inspect_fixtures.py`、`make_repair_fixtures.py`、`make_fidelity_fixtures.py`、`make_wav_boundary_fixtures.py`；全部基于脚本相对路径 |
| 清单与校验 | `manifest.sha256.json`、`.gitattributes` | 记录每个夹具路径/分类/大小/SHA-256/生成脚本；`* -text` 确保克隆检出字节不变 |

### 5.2 在另一台电脑运行自动化测试

1. 克隆仓库（保证 `Tests/TestData/Phase3/Readers` 随仓库检出，`.gitattributes` 会保证夹具字节一致）；
2. 用 Unity `6000.3.31f1` 打开/批处理工程（首次导入会生成 `Library`）；
3. 执行：

```text
Unity.exe -batchmode -nographics -quit -projectPath <仓库根目录> ^
  -executeMethod AssetRepairTool.EditorTools.ReaderSelfTest.Run ^
  -logFile <日志路径>
```

- 默认夹具目录为 `<仓库根>/Tests/TestData/Phase3/Readers`（由 `Application.dataPath` 推导），**不需要个人绝对路径**；
- 可选环境变量：`ASSET_REPAIR_TEST_DIR` 显式覆盖测试根目录；`ASSET_REPAIR_WAV_BOUNDARY_DIR` 覆盖 WAV 边界目录；`ASSET_REPAIR_TEST_OUT` 导出 JSON；
- 指定目录不存在或缺少 `obj/obj-inspect/repair/fidelity/wav-boundary` 任一子目录时抛明确异常（退出码非 0），不会静默跳过或误报通过；
- 迁移/独立环境验证：归档阶段在独立干净克隆（无外部夹具目录）中隔离原外部目录后运行，1239 之前基线 1210/1210 通过；夹具 114 个与基线逐字节一致。

### 5.3 UI 回归脚本说明

224 项与 35 项真实鼠标回归脚本位于开发工作区外的辅助目录（`.workbuddy/ui_verify`），用于本机桌面自动化验收，不随正式工程仓库分发；脚本中的截图输出路径与外部临时目录常量需在迁移环境按实际路径调整（不影响 `ReaderSelfTest` 的可复现性）。证据归档在 `Docs/screenshots/phase4-s3-*`。

### 5.4 当前最终验证结果（2026-12-30）

- 自动化测试：`passed=1239, failed=0, failures=[], logEntries=113`；
- Unity 编译：0 error / 0 warning；
- 224 项真实鼠标 UI 回归：224/224；
- 35 项既有界面回归：35/35；
- Player 日志：无 `Exception`/`NullReference`/`MissingReference`；
- 114 个归档夹具 SHA-256：0 变更；
- 受保护工程 `Smoke.unity`：仍为 `95e9a7f4e273c825c379fe0edf3d2f2296cb3549b5e1332d2113e9564f2220fb`。

---

## 6. 已知限制

1. **OBJ 写入支持范围**：当前仅支持单网格、`v/vt/vn/f/o/g/usemtl/mtllib` 可无损表达的子集；写出统一正索引、保留多边形角点数与顺序、`InvariantCulture` 浮点（G9 精度）；多网格、嵌套/乱序节点、重复/非法材质名、材质面后无材质面、有材质时输出基名含空白/`#` 等会被拒绝（`WriterIncompatible`/输出路径预检）。
2. **MTL 子集**：`ObjMtlReader` 仅支持 `newmtl` + `Kd`（3 个有限浮点）；`map_*`、`Ka/Ks/Ke/Ns/Ni/d/Tr/illum`、PBR 扩展、注释/续行/重复定义等均不支持；源 MTL 含不支持指令、额外材质、缺失材质或多 MTL 冲突时阻断修复。
3. **纹理引用**：当前 OBJ 写入器不导出纹理/贴图；任何 `Textures.Count > 0` 或材质 `DiffuseTextureIndex >= 0` 的文档在写入器与服务层均硬拒绝（即使直接构造 `ModelDocument`），不会静默丢失纹理关联。
4. **规范化写回的非字节级保留**：修复输出不保留原始注释、空行、空白、原始浮点文本、正负索引写法、原 `mtllib` 写法、源 MTL 注释/额外内容、网格名、源路径、纹理；几何/索引/材质名称与 `Kd`/节点等按校验保留。该差异属规范化和文档化行为。
5. **不支持的 OBJ/MTL 特性**：顶点颜色、非单位 `w`、`vt`/`vn` 多余分量、`s` 平滑组（`s off`/`s 0` 之外）、`l`/`p`、未知指令、一行多组名、根级 `g`、不支持的 MTL 指令/额外材质、纹理引用、多网格等无法无损保留输入一律在预览阶段阻断为 `FidelityLoss`/`WriterIncompatible`，不做降级或静默丢弃。
6. **其他格式**：本阶段仅实现/验证 OBJ；FBX、GLB/glTF、DAE 的读取/检测/修复/导出尚未接入，不能宣称完整支持；FBX 动画与蒙皮高保真往返尚未实现（相关 SDK/原型评估仍属后续规划）。
7. **执行与并发**：修复为同步执行，无进度/取消，超大文件可能短暂阻塞 UI；源文件保护采用快照+双哈希+前后校验，不提供内核级并发原子隔离（检测到变化即拒绝并清理输出）；符号链接/目录联接已通过真实路径解析覆盖，但极端文件系统/权限环境仍以系统 API 结果为准。
8. **测试资产**：UI 自动化脚本仍在仓库外，迁移需调整路径；解析警告超过 1024 种不同未知指令时合并溢出桶；语义 `invalid_face_index` 分支通过内存文档测试覆盖；干净克隆完整测试在归档阶段验证为 1210 项，之后新增测试沿用同一归档目录并在当前 HEAD 通过 1239 项。

---

## 7. 构建与交付情况

| 项目 | 现状 |
|---|---|
| Unity 版本 | `6000.3.31f1` |
| 目标平台 | Windows 10/11 x64（StandaloneWindows64） |
| 脚本后端 | Mono |
| 构建入口 | `AssetRepairTool.EditorTools.ProjectSetup.BuildWindows`（批处理 `-batchmode -nographics -quit -executeMethod ...`） |
| 最新开发构建 | 成功，0 错误，`BuildSummary.totalSize = 91,109,967` 字节（上一版 91,105,359，+4,608） |
| 发布包隔离 | `Assets/Editor/` 不进入 Player；根目录 `Tests/` 不在 `Assets/` 内，Unity 不导入；构建产物中未发现夹具文件名/`Tests/TestData`/`ReaderSelfTest` |
| 400MB 最终交付约束 | **尚未在最终发布阶段验证**；当前 91,109,967 字节为 Unity `summary.totalSize` 开发构建指标，不等同于最终安装包大小（安装包压缩、VC 运行库、最低系统依赖、签名与发布包清单需在最终发布阶段重新验证） |

---

## 8. 结项结论

- S3 目标闭环与独立审查整改四批全部完成并验收；
- 1239 项自动化测试、224 项真实鼠标 UI 回归、35 项既有 UI 回归全部通过；编译 0 error / 0 warning；Player 日志无异常；源文件保护、MTL 完整性、事务回滚、数据保真、路径安全、重复选择幂等、解析诊断与几何索引防御均已落地并有真实文件/内存边界测试覆盖；
- 未实现与规划功能已在第 1.3/1.4 节与第 6 节明确区分，不宣称超出当前 OBJ 子集的能力；
- **S3 正式结项，可进入下一阶段（图片模块等）评估；本结项任务不包含新功能开发。**
