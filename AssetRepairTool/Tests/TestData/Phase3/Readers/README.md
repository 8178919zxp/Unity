# Phase 3 Readers 测试夹具归档

本目录是 `AssetRepairTool` 第三、四阶段读取器 / OBJ 检测 / OBJ 自动修复自动化测试与界面回归所使用的可复现测试资源，已纳入 Git 版本控制。

## 目录结构

```
Tests/TestData/Phase3/Readers/
├── README.md                             本说明
├── manifest.sha256.json                  全部 114 个夹具的路径、分类、大小、SHA-256 与生成脚本映射
├── *.wav / *.png / *.jpg / *.bmp / *.fbx / *.obj / *.txt / *.mp3 / *.ogg / *.flac
│   └── 根目录夹具 45 个（读取器、预览策略、格式边界、图片容量边界等）
├── hashes-before-readers.json            根目录 42 个基础夹具的 SHA-256 基线
├── hashes-after-ui.json                  根目录 45 个夹具（含 3 个后续图片夹具）的 SHA-256 基线
├── baselines/
│   ├── hashes-before-phase3-final.json   根目录 45 个夹具的最终基线（size + sha256）
│   └── hashes-wav-boundary-before.json   8 个 WAV 边界夹具基线（原位于外部 results/）
├── obj/                                  18 个 OBJ 只读解析夹具 + hashes-before-s2.json
├── obj-inspect/                          13 个 OBJ 语义检测夹具 + hashes-before-s2-inspect.json
├── repair/                               14 个 OBJ 修复规则夹具 + hashes-before-s3-step2.json
├── fidelity/                             16 个 OBJ 数据保真夹具 + hashes-before-s3-batch2.json
├── wav-boundary/                         8 个 WAV RIFF 边界夹具
└── scripts/                              6 个 Python 生成脚本（仅使用脚本相对路径）
```

## 数量与基线关系

- 实际夹具文件共 **114 个**：
  - 根目录 45、`obj` 18、`obj-inspect` 13、`repair` 14、`fidelity` 16、`wav-boundary` 8。
- 各分类哈希基线合计 **111 条**：
  - `hashes-before-readers.json` 42 条（根目录基础夹具）；
  - `baselines/hashes-wav-boundary-before.json` 8 条；
  - `obj/hashes-before-s2.json` 18 条；
  - `obj-inspect/hashes-before-s2-inspect.json` 13 条；
  - `repair/hashes-before-s3-step2.json` 14 条；
  - `fidelity/hashes-before-s3-batch2.json` 16 条。
- 根目录另外 3 个夹具 `img_png_3000x3000.png`、`img_png_noise_1800.png`、`img_png_header_only_100x80.png` 为后续界面回归新增，无生成脚本，已原样归档，并由 `hashes-after-ui.json` 与 `baselines/hashes-before-phase3-final.json`（根目录 45 条完整基线）覆盖。
- 内容完全相同的夹具（按用途保留原文件名，不合并）：
  - `img_png_640x360.png` 与 `skybox_face_test.png`；
  - 空文件：`model_empty.fbx`、`obj/obj_empty.obj`、`wav_empty.wav`（分别用于空模型、空 OBJ、空 WAV 边界测试）。
- 经核对，114 个夹具均被 `Assets/Editor/ReaderSelfTest.cs` 或界面回归脚本引用，无未引用、重复命名或过时夹具需要删除。

## ReaderSelfTest 路径解析

入口：`AssetRepairTool.EditorTools.ReaderSelfTest.Run`。

1. 优先使用环境变量 `ASSET_REPAIR_TEST_DIR`（显式指定绝对或相对路径，解析为完整路径）。
2. 未设置时默认使用仓库内 `<ProjectRoot>/Tests/TestData/Phase3/Readers`（由 `Application.dataPath` 推导项目根目录，不含个人绝对路径）。
3. `ASSET_REPAIR_WAV_BOUNDARY_DIR` 可单独覆盖 WAV 边界目录，默认 `<测试根目录>/wav-boundary`。
4. 指定目录或默认目录不存在、或缺少 `obj / obj-inspect / repair / fidelity / wav-boundary` 任一子目录时，直接抛出带路径与原因的异常，不会跳过测试或误报通过。

## 生成脚本

`scripts/` 下脚本均通过 `Path(__file__).resolve()` 定位归档目录，可直接运行（文件内容与原始归档一致；运行会覆盖本目录对应分类的夹具与基线文件，建议在临时副本中验证）：

| 脚本 | 输出目录 | 基线文件 | 依赖 |
|---|---|---|---|
| `make_readers_fixtures.py` | 归档根目录（42 个基础夹具） | 不写基线 | Python 3 + Pillow |
| `make_obj_fixtures.py` | `obj/` | `obj/hashes-before-s2.json` | 标准库 |
| `make_obj_inspect_fixtures.py` | `obj-inspect/` | `obj-inspect/hashes-before-s2-inspect.json` | 标准库 |
| `make_repair_fixtures.py` | `repair/` | `repair/hashes-before-s3-step2.json` | 标准库 |
| `make_fidelity_fixtures.py` | `fidelity/` | `fidelity/hashes-before-s3-batch2.json` | 标准库 |
| `make_wav_boundary_fixtures.py` | `wav-boundary/` | `baselines/hashes-wav-boundary-before.json` | 标准库 |

说明：3 个后续图片夹具与 `hashes-before-readers.json`、`hashes-after-ui.json`、`baselines/hashes-before-phase3-final.json` 为历史归档基线，不由上述脚本重建；请勿在未核对哈希的情况下覆盖。

## 运行自动化测试

```text
Unity.exe -batchmode -nographics -quit -projectPath <ProjectRoot> ^
  -executeMethod AssetRepairTool.EditorTools.ReaderSelfTest.Run ^
  -logFile <LogPath>
```

可选环境变量：

- `ASSET_REPAIR_TEST_DIR`：覆盖测试根目录（不设置即使用本归档目录）；
- `ASSET_REPAIR_WAV_BOUNDARY_DIR`：覆盖 WAV 边界目录；
- `ASSET_REPAIR_TEST_OUT`：导出 JSON 汇总（passed / failed / failures / logEntries）。

## 发布包隔离

本目录位于项目根目录 `Tests/` 下，不在 `Assets/` 内，Unity 不会将其导入资源库或打入 Player 构建；`ReaderSelfTest` 位于 `Assets/Editor/`，仅编辑器编译。构建产物中不应出现任何夹具文件名或 `Tests/TestData` 路径。

## 约束

- 不得用脚本重新生成来覆盖原始外部测试资源或未核对的基线；归档夹具内容以原始文件字节为准。
- 新增或修改夹具时应同步更新 `manifest.sha256.json`、对应哈希基线与 README 数量说明。
- 测试只读使用夹具；需要写入的测试均复制到临时目录执行。
