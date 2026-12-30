# 素材修复工具（AssetRepairTool）

一个用 Unity `6000.3.31f1` 开发的 **Windows 桌面端素材检测与修复工具**，用于 Unity 开发岗位招聘测试作品。目标不是通用图片/音频编辑器，而是：**对常见美术素材做真实、可验证、不会静默破坏数据的字节级结构检测与安全修复**。

- 四个模块（3D 模型 / 图片 / 音频 / 天空盒）都有实际功能；
- 3D 模型、图片、音频、天空盒均具备「导入 → 检测 → 问题详情 → 规则选择 → 预览 → 输出路径 → 执行 → 写后重新检测 → 结果展示」的闭环；
- 修复是可验证的**结构修复**，不把重新编码、缩放或另存说成「恢复丢失的图像/音频内容」；
- 原文件只读、不默认覆盖；失败清理不完整输出；全过程有操作日志。

> 本目录是一个完整独立的 Unity 工程（用 Unity Hub 以 `AssetRepairTool/` 为工程根目录打开）。它由原开发仓库通过 `git subtree` 导入到作品集仓库的 `AssetRepairTool/` 子目录，**38 个原始提交及其 commit hash 完整保留**，未重写历史。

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

1. Unity Hub → Open → 选择本目录（`AssetRepairTool/`），编辑器版本 `6000.3.31f1`。
2. 打开主场景 `Assets/Scenes/Main.unity`，进入 Play Mode 即可使用四模块页面。
3. 编辑器自动化自测（命令行批处理，已验证）：
   ```
   Unity.exe -batchmode -nographics -quit -projectPath "<本目录绝对路径>" -executeMethod AssetRepairTool.EditorTools.ReaderSelfTest.Run -logFile "<日志路径>"
   ```
4. Windows x64 独立构建：
   ```
   Unity.exe -batchmode -nographics -quit -projectPath "<本目录绝对路径>" -executeMethod AssetRepairTool.EditorTools.ProjectSetup.BuildWindows -logFile "<日志路径>"
   ```
   产物为 `Build/AssetRepairTool.exe`（`Build/` 已被忽略，不入库）。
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
├── Docs/                   # 01–23 阶段说明、审查报告、验收截图、交付与答辩材料
├── Tests/TestData/         # 可复现测试夹具（*.gitattributes 禁止行尾转换）
└── .gitignore              # 忽略 Library/Temp/Obj/Logs/Build/UserSettings 等生成目录
```

`MainViewController` 是唯一组合根，构造并注入日志、导入、复检、门禁、规则注册表与各模块服务；四个页面控制器依赖同一批服务实例。

## 四、技术选型

| 约束 | 落地方式 |
| --- | --- |
| Unity 6000.3.31f1 / Windows x64 / 离线 | 纯 C# + BCL + Unity 自带 Mono，无网络调用、无外部服务 |
| 不引入大型运行环境 / 第三方库 | 0 个第三方 DLL；不引入 OpenCV、NAudio、System.Drawing、独立 .NET 运行时 |
| 发布包 ≤ 400 MB | 实际构建 ≈ 87.1 MB |
| 数据安全 | CRC-32 / SHA-256、文件快照复检、严格前缀与字段级载荷等价、临时文件 + 原子移动、不覆盖 |
| 招聘测试作品，控制复杂度 | 复用 S3 OBJ 模块已验证的工程模式；新模块只做少量安全规则，宁可少实现也不实现不可靠修复 |

## 五、已实现 / 暂不支持

**已实现**：四类素材导入与基础信息读取、文件完整性复检、OBJ 解析检测与三条修复规则及多轮安全整改、图片三格式解析检测与三条尾部/长度字段修复、WAV RIFF 检测与两条长度字段修复、六面天空盒检测与标准化另存、预览/执行/写后验证/日志/UI 统一流程、编辑器全量自测与独立构建运行时冒烟。

**暂不支持（代码与文档均未宣称实现）**：图片内容处理（降噪/亮度/对比度/色彩校正）、格式转换、PNG CRC 重算与缺失 IEND 修复、严格 DEFLATE 位级验证器（IDAT CRC 条件修复的前置闸门）、音频截断恢复与重编码、天空盒接缝校正/分辨率统一/HDR、FBX/GLB/DAE 与 MP3/OGG/FLAC 的解析修复、异步与批量队列、原生目录选择器、UI 鼠标交互自动化回归。

## 六、测试与构建

| 项 | 结果 |
| --- | --- |
| `ReaderSelfTest.Run` | 1353 passed / 0 failed（含 OBJ 原有 1239 项断言，未删改），编译 0 error / 0 warning |
| 独立构建冒烟 `-art-smoke-test` | `passed=9 failed=0`，退出码 0；常规启动日志无 Exception / Error / Crash |
| `ProjectSetup.BuildWindows` | `Succeeded`，`91,354,447` 字节（≈87.1 MB），错误 0 |
| 依赖 | 105 个 DLL 全为 Unity 引擎模块与项目程序集，Mono 随包分发，可离线运行 |

## 七、文档索引

- `Docs/01`–`Docs/04`：初始化、界面骨架、第三阶段导入与结项审查。
- `Docs/05`–`Docs/21`：第四阶段 S0–S3 技术方案、OBJ 解析/检测/修复、四批安全整改与结项报告。
- `Docs/22_第五阶段_图片模块技术调研与MVP设计.md`：图片模块调研、选型、MVP、风险清单与设计整改记录。
- `Docs/23_招聘测试交付说明与答辩材料.md`：**推荐先读**，含需求分析、整体架构、接口与数据结构、10 个需求澄清问题及默认假设、已实现/部分支持/暂不支持清单、测试与构建信息、技术风险与扩展方向、15 分钟讲解提纲、常见答辩问题及参考答案。
- `Docs/screenshots/`：各阶段界面回归与验收截图，被上述文档直接引用。
