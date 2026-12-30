# Unity 项目作品集

本仓库用于集中存放和展示 Unity 相关的练习作品与招聘测试项目。每个子目录是一个**独立**的项目，可单独打开、构建和阅读文档；根目录只负责作品集索引与通用忽略规则，不包含任何 Unity 工程文件。

## 仓库结构

| 目录 | 项目 | 说明 |
| --- | --- | --- |
| [`AssetRepairTool/`](AssetRepairTool/README.md) | 素材修复工具（AssetRepairTool） | Unity 6000.3.31f1 开发的 Windows 桌面端素材检测与修复工具；3D 模型 / 图片 / 音频 / 天空盒四个模块，含完整修复闭环、自动化测试与答辩材料 |

```
Unity/
├── README.md                  # 作品集索引（本文件）
├── .gitignore                 # 通用忽略规则
└── AssetRepairTool/           # 独立 Unity 工程
    ├── README.md              # 项目说明与快速开始
    ├── Assets/                # 源码、UI、场景、编辑器测试
    ├── Packages/              # 包清单
    ├── ProjectSettings/       # 工程设置
    ├── Docs/                  # 阶段说明、审查报告、验收截图、交付文档
    ├── Tests/                 # 可复现测试夹具
    └── .gitignore             # Unity 生成目录忽略规则
```

## 环境与约定

- 开发环境：Unity `6000.3.31f1`，Windows 10/11 x64，Mono / .NET Standard 2.1。
- 项目均为纯 C# + Unity BCL 实现，无第三方 DLL、无网络服务依赖，构建产物可离线运行。
- 仓库**不包含** `Library/`、`Temp/`、`Obj/`、`Logs/`、`Build/`、`UserSettings/` 等生成目录，也不包含 IDE 工程文件；这些由 Unity 打开工程时自动重建。
- 每个子项目自带的 `.gitignore` 对生成目录做针对性保护；根目录 `.gitignore` 再做一层通用保护。
- 各项目文档与代码保持一致，未实现的能力会明确标注为「暂不支持」，不把占位功能写成已实现。

## 如何查看

进入对应子项目目录阅读其 `README.md`；用 Unity Hub 以该子目录为工程根目录打开即可。`AssetRepairTool` 的完整需求说明、架构、接口、测试结果与答辩材料见 [`AssetRepairTool/Docs/23_招聘测试交付说明与答辩材料.md`](AssetRepairTool/Docs/23_招聘测试交付说明与答辩材料.md)。
