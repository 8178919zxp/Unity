# Unity 项目作品集

本仓库用于集中存放和展示 Unity 相关的练习作品与招聘测试项目。每个子目录是一个**独立**的项目，可单独打开、构建和阅读文档；根目录只负责作品集索引与通用忽略规则，不包含任何 Unity 工程文件。

## 下载 Windows 运行版（素材修复工具）

不想打开 Unity、想直接运行软件，请到 **GitHub Releases** 下载免安装版：

- **下载地址**：<https://github.com/8178919zxp/Unity/releases>
- **版本**：`v0.1.0`　**平台**：Windows 10/11 x64　**形式**：绿色免安装 ZIP（无需安装 Unity、.NET，无需联网）
- **使用步骤**：下载 `AssetRepairTool-Windows-x64-v0.1.0.zip` → 解压到任意目录 → 双击 `AssetRepairTool.exe`
- **注意**：GitHub 仓库页面上的 `Code → Download ZIP`（源码压缩包）**不包含可执行程序，不能直接运行**；可运行软件只在 Releases 附件中提供。

软件功能：3D 模型（OBJ）三条自动修复规则、图片（PNG/JPEG/BMP）三条安全修复规则、音频（WAV）两条长度字段修复规则、天空盒六面检查与标准化另存；全部本地离线、源文件只读、输出不覆盖。具体边界见项目文档。

完整技术文档入口：[`AssetRepairTool/Docs/README.md`](AssetRepairTool/Docs/README.md)。

## 仓库结构

| 目录 | 项目 | 说明 |
| --- | --- | --- |
| [`AssetRepairTool/`](AssetRepairTool/README.md) | 素材修复工具（AssetRepairTool） | Unity 6000.3.31f1 开发的 Windows 桌面端素材检测与修复工具；3D 模型 / 图片 / 音频 / 天空盒四个模块，含统一修复闭环与自动化测试 |

```
Unity/
├── README.md                  # 作品集索引（本文件）
├── .gitignore                 # 通用忽略规则
└── AssetRepairTool/           # 独立 Unity 工程
    ├── README.md              # 项目说明、下载方式与快速开始
    ├── Assets/                # 源码、UI、场景、编辑器测试
    ├── Packages/              # 包清单
    ├── ProjectSettings/       # 工程设置
    ├── Docs/                  # 5 篇正文文档 + 1 篇索引 + 6 张精选截图
    ├── Tests/                 # 可复现测试夹具
    └── .gitignore             # Unity 生成目录忽略规则
```

## 环境与约定

- 开发环境：Unity `6000.3.31f1`，Windows 10/11 x64，Mono / .NET Standard 2.1。
- 项目均为纯 C# + Unity BCL 实现，无第三方 DLL、无网络服务依赖，构建产物可离线运行。
- 仓库**不包含** `Library/`、`Temp/`、`Obj/`、`Logs/`、`Build/`、`UserSettings/` 等生成目录，也不包含 IDE 工程文件；这些由 Unity 打开工程时自动重建。
- 构建产物通过 GitHub Releases 提供，不提交进 Git。
- 每个子项目自带的 `.gitignore` 对生成目录做针对性保护；根目录 `.gitignore` 再做一层通用保护。
- 文档与代码保持一致，未实现的能力会明确标注为「暂不支持」，不把占位功能写成已实现。

## 如何查看

- **直接运行软件**：前往 [Releases](https://github.com/8178919zxp/Unity/releases) 下载 Windows x64 免安装版。
- **阅读文档**：从 [`AssetRepairTool/Docs/README.md`](AssetRepairTool/Docs/README.md) 文档索引进入，按推荐顺序阅读 5 篇正文文档（用户使用手册、需求分析与技术架构、模块功能与实现边界、OBJ 模块设计与实现、测试与验收报告）。
- **查看源码 / 自行构建**：用 Unity Hub 以 `AssetRepairTool/` 为工程根目录打开（编辑器版本 `6000.3.31f1`），打开主场景 `Assets/Scenes/Main.unity` 进入 Play Mode 即可使用四模块页面。

## 资产与文档状态

- 运行包（`v0.1.0`）：Windows x64 免安装 ZIP，解压后主体约 91.35 MB（87.11 MiB）；源码仓库不包含可执行文件。
- 核心测试：编辑器 `ReaderSelfTest` 1353 passed / 0 failed；独立构建 `-art-smoke-test` 9 passed / 0 failed（测试日志未随仓库公开，详见 [`AssetRepairTool/Docs/测试与验收报告.md`](AssetRepairTool/Docs/测试与验收报告.md)）。
- 历史阶段文档与原始验收证据（含本机路径）已移出公开仓库，不随仓库发布；公开文档只保留核心阅读版与脱敏截图。
