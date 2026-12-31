# 素材修复工具（AssetRepairTool）

一个用 Unity `6000.3.31f1` 开发的 **Windows 桌面端素材检测与修复工具**，用于 Unity 开发岗位招聘测试作品。目标不是通用图片/音频编辑器，而是：**对常见美术素材做真实、可验证、不会静默破坏数据的字节级结构检测与安全修复**。

- 四个模块（3D 模型 / 图片 / 音频 / 天空盒）都有实际功能；
- 四个模块均具备「导入 → 检测 → 问题详情 → 规则选择 → 预览 → 输出路径 → 执行 → 写后重新检测 → 结果展示」的闭环；
- 修复是可验证的**结构修复**，不把重新编码、缩放或另存说成「恢复丢失的图像/音频内容」；
- 原文件只读、不覆盖源文件；失败清理不完整输出；全过程有操作日志。

> 本目录是一个完整独立的 Unity 工程（用 Unity Hub 以 `AssetRepairTool/` 为工程根目录打开）。它由原开发仓库通过 `git subtree` 导入到作品集仓库的 `AssetRepairTool/` 子目录，**38 个原始提交及其 commit hash 完整保留**，未重写历史。

## 下载 Windows 运行版（免安装）

不打开 Unity 也能直接使用——请从 **GitHub Releases** 下载 Windows x64 免安装版：

- **下载地址**：<https://github.com/8178919zxp/Unity/releases>
- **版本 / 平台**：`v0.1.0` / Windows 10/11 x64
- **附件**：`AssetRepairTool-Windows-x64-v0.1.0.zip`（解压后约 91.35 MB）
- **使用步骤**：下载 ZIP → 解压到任意目录（无需安装）→ 双击 `AssetRepairTool.exe`
- **离线运行**：无需安装 Unity、.NET 或 VC++ 运行库，无需联网
- **注意**：GitHub 仓库页面 `Code → Download ZIP` 得到的是**源码**，**不是可运行软件**；可执行程序只在 Releases 附件中提供，源码仓库不包含 `Build/`。

完整文档入口：[`Docs/README.md`](Docs/README.md)。用户操作说明见 [`Docs/用户使用手册.md`](Docs/用户使用手册.md)。

## 一、模块功能

| 模块 | 检测 | 自动修复 |
| --- | --- | --- |
| 3D 模型 | `ObjModelCodec` 只读解析、`ObjSemanticInspector` 语义检测、统一检测报告；`.fbx/.glb/.dae` 仅基础信息读取 | 三条 OBJ 规则：删除未使用顶点 / 未使用 UV / 未使用法线 |
| 图片 | `ImageStructureParser` 统一解析内核，覆盖 PNG 块链与 CRC、JPEG 段链/熵扫描/MPF 防护、BMP 文件头/DIB/`bfOffBits`/像素完整性；问题按等级、代码、位置、原因、处置方式展示 | 三条安全规则：`png_strip_trailing_data`、`jpeg_strip_trailing_data`、`bmp_fix_file_size` |
| 音频 | `WavStructureParser`：RIFF/WAVE、chunk 边界、`fmt ` PCM 参数自洽、`data` 长度、截断与附加块；MP3/OGG/FLAC 仅基础信息读取与格式状态展示 | 两条只改 4 字节长度字段的规则：`wav_fix_data_size`、`wav_fix_riff_size` |
| 天空盒 | 六面命名识别（`px/nx/...`、`right/left/...`）、数量/重复/未知面、格式与尺寸一致性检查，逐面复用图片解析器 | 「标准化另存」：把六面统一另存为标准命名，并顺带应用已验证的图片安全规则 |

统一工程模式：`AssetTaskGate` 任务前文件状态复检 → 统一检测报告（7 态）→ 规则注册 → 纯内存预览 → 重建可信预览后执行 → 临时文件写入 + `File.Move` 不覆盖 → 基于真实输出文件的写后重新检测 → 载荷等价与源 SHA-256 校验 → 失败清理与残留记录 → `LoggingService` 操作日志。四模块共用同一套 `card--inspection` / `card--repair` UI 交互与保存机制。

**载荷等价护栏**：PNG/JPEG 修复输出必须是源的严格前缀；BMP 只允许 `bfSize` 4 字节不同；WAV 只允许 RIFF/data 两个长度字段不同。任何非预期字节变化一律判失败。检测与修复统一 64 MB 上限。

## 二、快速开始

### 直接运行（推荐）

1. 打开 <https://github.com/8178919zxp/Unity/releases>，下载 `v0.1.0` 的 `AssetRepairTool-Windows-x64-v0.1.0.zip`。
2. 解压到任意目录，双击 `AssetRepairTool.exe`，看到主界面「素材修复工具 V0.1.0」即启动成功。
3. 详细操作见 [`Docs/用户使用手册.md`](Docs/用户使用手册.md)。

### 从源码打开 / 构建

1. Unity Hub → Open → 选择本目录（`AssetRepairTool/`），编辑器版本 `6000.3.31f1`。
2. 打开主场景 `Assets/Scenes/Main.unity`，进入 Play Mode 即可使用四模块页面。
3. 编辑器自动化自测（命令行批处理）：
   ```
   Unity.exe -batchmode -nographics -quit -projectPath "<本目录绝对路径>" -executeMethod AssetRepairTool.EditorTools.ReaderSelfTest.Run -logFile "<日志路径>"
   ```
4. Windows x64 独立构建：
   ```
   Unity.exe -batchmode -nographics -quit -projectPath "<本目录绝对路径>" -executeMethod AssetRepairTool.EditorTools.ProjectSetup.BuildWindows -logFile "<日志路径>"
   ```
   产物为 `Build/AssetRepairTool.exe`（`Build/` 已被忽略，不入库，发布通过 GitHub Releases 提供）。
5. 独立构建运行时冒烟（真实 Player / Mono）：
   ```
   AssetRepairTool.exe -batchmode -nographics -art-smoke-test -logFile "<日志路径>"
   ```

## 三、目录结构

```
AssetRepairTool/
├── Assets/
│   ├── Editor/             # ReaderSelfTest.Run、各模块自测、ProjectSetup.BuildWindows
│   ├── Scenes/Main.unity   # 主场景
│   ├── Scripts/            # Core / AssetData / Import / Platform / Recheck / Logging /
│   │                       # Model / Images / Audio / Skybox / Services / Modules / UI
│   └── UI/UXML|USS/        # 四模块页面与统一样式
├── Packages/manifest.json  # 仅 Unity 内置模块，无第三方包
├── ProjectSettings/        # 工程设置
├── Docs/                   # 7 篇核心公开文档 + images/ 6 张精选截图
├── Tests/TestData/         # 可复现测试夹具（*.gitattributes 禁止行尾转换）
└── .gitignore              # 忽略 Library/Temp/Obj/Logs/Build/UserSettings 等生成目录
```

`MainViewController` 是唯一组合根，构造并注入日志、导入、复检、门禁、规则注册表与各模块服务；四个页面控制器依赖同一批服务实例。

## 四、技术选型

| 约束 | 落地方式 |
| --- | --- |
| Unity 6000.3.31f1 / Windows x64 / 离线 | 纯 C# + BCL + Unity 自带 Mono，无网络调用、无外部服务 |
| 不引入大型运行环境 / 第三方库 | 0 个第三方 DLL；不引入 OpenCV、NAudio、System.Drawing、独立 .NET 运行时 |
| 发布包 ≤ 400 MB | 构建主体 `91,354,447` 字节（87.11 MiB / 91.35 MB），远低于 400 MB |
| 数据安全 | CRC-32 / SHA-256、文件快照复检、严格前缀与字段级载荷等价、临时文件 + 原子移动、不覆盖 |
| 招聘测试作品，控制复杂度 | 复用 S3 OBJ 模块已验证的工程模式；新模块只做少量安全规则，宁可少实现也不实现不可靠修复 |

## 五、已实现 / 部分支持 / 暂不支持

**已实现**：四类素材导入与基础信息读取、文件完整性复检；OBJ 解析检测与三条修复规则及多轮安全整改；图片 PNG/JPEG/BMP 解析检测与三条安全规则（PNG/JPEG 尾部清理、BMP `bfSize`）；WAV RIFF 检测与两条长度字段修复；天空盒六面检测与标准化另存；预览/执行/写后验证/日志/UI 统一流程；编辑器全量自测与独立构建运行时冒烟。

**部分支持**：FBX/GLB/DAE 仅导入与基础信息，不解析修复；MP3/OGG/FLAC 仅基础信息；PNG CRC 错误、缺失 IEND、JPEG 多图/复杂编码、不支持的 BMP 变体等只检测并说明处置；天空盒不做像素级一致性判断。

**暂不支持**：图片内容处理（降噪/亮度/对比度/色彩校正）、格式转换、PNG CRC 重算与缺失 IEND 修复、严格 DEFLATE 位级验证器（IDAT CRC 条件修复的前置闸门）、音频截断恢复与重编码、天空盒接缝校正/分辨率统一/HDR、FBX/GLB/DAE 与 MP3/OGG/FLAC 的解析修复、云端与 AI、异步与批量队列、原生目录选择器。界面占位项已明确标注未实现。

完整边界见 [`Docs/模块功能与实现边界.md`](Docs/模块功能与实现边界.md)。

## 六、测试与构建

| 项 | 结果 |
| --- | --- |
| `ReaderSelfTest.Run` | 1353 passed / 0 failed（含 OBJ 原有 1239 项断言，未删改），编译 0 error / 0 warning |
| 独立构建冒烟 `-art-smoke-test` | `passed=9 failed=0`，退出码 0（覆盖图片/音频/天空盒/日志，不含 OBJ）；常规启动日志无 Exception / Error / Crash |
| `ProjectSetup.BuildWindows` | `Succeeded`，`91,354,447` 字节（87.11 MiB / 91.35 MB），错误 0 |
| 依赖 | 105 个 DLL 全为 Unity 引擎模块与项目程序集，Mono 随包分发，可离线运行 |

> 说明：上述测试日志/构建日志保存在开发机本地，**未随本仓库公开**；公开记录与可核实范围见 [`Docs/测试与验收报告.md`](Docs/测试与验收报告.md)。仓库提供自测入口与 `Tests/TestData/` 夹具可自行复测。

## 七、文档索引

公开文档只保留 7 篇核心文档（历史阶段原稿与原始验收证据含本机路径，已移出公开仓库，不再随仓库发布）：

- [`Docs/README.md`](Docs/README.md)：文档索引与推荐阅读顺序（**从这里开始**）。
- [`Docs/用户使用手册.md`](Docs/用户使用手册.md)：启动、界面、四模块操作、提示含义、FAQ。
- [`Docs/需求分析与技术架构.md`](Docs/需求分析与技术架构.md)：需求假设、技术选型、分层架构、统一流程、安全护栏。
- [`Docs/模块功能与实现边界.md`](Docs/模块功能与实现边界.md)：四模块已实现 / 部分支持 / 暂不支持；图片设计稿 5 条规则与实际 3 条的差异说明。
- [`Docs/OBJ模块设计与实现.md`](Docs/OBJ模块设计与实现.md)：OBJ 解析、语义检测、三条规则、事务写入、MTL 保真、四批整改结论。
- [`Docs/测试与验收报告.md`](Docs/测试与验收报告.md)：自测、冒烟、构建产物、运行复验、声明核对表。
- [`Docs/招聘答辩材料.md`](Docs/招聘答辩材料.md)：15 分钟讲解提纲、答辩问答与演示建议。
- [`Docs/images/`](Docs/images/)：6 张精选脱敏截图。
