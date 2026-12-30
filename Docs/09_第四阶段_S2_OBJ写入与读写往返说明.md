# 第四阶段 S2（第二步）：OBJ 写入能力与读写往返

> 工程：`D:\develop\Projects\AssetRepairTool-Dev`  
> Unity：`6000.3.31f1`，Windows x64（Mono），离线桌面软件  
> 基线提交：`f2e4c5f`（S2 第一步：OBJ 只读解析原型）  
> 前序文档：`Docs/05_第四阶段技术准备与方案.md`、`Docs/07_第四阶段_S1_模型域统一接口说明.md`、`Docs/08_第四阶段_S2_OBJ只读解析原型说明.md`  
> 日期：2026-12-30
>
> **验收补充**：2026-12-30 11:41 桌面解锁后已在最终构建上补跑原有 35 项界面回归，**35/35 通过**（见 §6.4；本轮未修改任何业务代码）。
>
> **后续步骤**：S2 第三步「OBJ 只读检测能力增强」见 `Docs/10_第四阶段_S2_OBJ只读检测增强说明.md`。

---

## 1. 步骤范围

本步骤在 S2 第一步只读解析原型的基础上，实现 **OBJ 写入能力** 与 **读写往返验证**：

- 在 `Assets/Scripts/Model/ObjModelCodec.cs` 中实现 `Write(ModelDocument, outputPath, ModelWriteOptions)`，并声明 `ModelCapabilities.Write`；
- 导出采用「另存新文件」方式，禁止覆盖源文件或写入源目录，默认不覆盖已有输出文件；
- 对当前 `ModelDocument` 无法无损表达的信息不静默丢弃，能够拒绝的明确拒绝并返回错误，无法写入的（纹理、原 `mtllib`、材质 `Kd` 的读取）在成功信息/文档中明确说明限制；
- 新增 43 项写入与读写往返自动化测试（全量 514 项通过）。

**未实现/未改动**：自动修复算法、检测→修复闭环、UI 接入、S0 文件复检门禁、`ModelInfoReader`、`AssetImportService`、第三阶段稳定代码、`Packages/manifest.json`、`Main.unity`。未引入任何第三方依赖。

`ObjModelCodec` 能力声明现为：`Recognize | Read | Inspect | Write | Mesh | Normals | TexCoords | Materials | Hierarchy`；仍**不声明** `Textures / Skins / Animations`。`Write` 只接受 `.obj` 输出路径（大小写不敏感）。

---

## 2. 写入所需信息的可表达性确认

对照 S2 第一步的映射与本步骤需求，逐项确认：

| 信息 | `ModelDocument` 表达 | 写出方式 | 往返结果 |
|---|---|---|---|
| `v` 顶点 | `ModelMesh.Positions`（`ModelVector3`） | `v x y z`，`G9` 格式 | 精确一致 |
| `vt` 纹理坐标 | `ModelMesh.TexCoords`（`ModelVector2`） | `vt u v`，`G9` 格式 | 精确一致 |
| `vn` 法线 | `ModelMesh.Normals`（`ModelVector3`） | `vn x y z`，`G9` 格式 | 精确一致 |
| `f` 面（含多边形） | `ModelFace.PositionIndices / TexCoordIndices / NormalIndices`（0 基下标，`-1` 缺失） | 按角点数量与顺序输出 `v`、`v/vt`、`v//vn`、`v/vt/vn`，不三角化 | 角点数量、顺序、缺失属性一致 |
| 正/负索引 | 解析阶段已统一为 0 基下标 | 统一输出**正索引**（下标 + 1），与源文件正负写法无关 | 语义一致，不产生索引错乱 |
| `o` 对象 / `g` 分组 | `ModelDocument.Hierarchy`（`Name`、`ParentIndex`） + `ModelFace.NodeIndex` | 根节点写 `o`，子节点写 `g`；面按节点顺序归属 | 名称/父子关系/面归属一致 |
| 材质引用 | `ModelDocument.Materials` + `ModelFace.MaterialIndex` | 生成配套 `.mtl`（`newmtl` + `Kd`），OBJ 内写 `mtllib` 与 `usemtl` | 材质名称、顺序、面材质引用一致 |
| `MaterialLibraryReferences` | 已保留（只读原型字段） | **不原样写回**（见 §4） | 由生成的配套 MTL 替代，原引用不保留 |
| `Mesh.Name` | 可读写字段 | OBJ 无网格名语法，不写出 | 重新读取后为输出文件名（已知限制） |
| `ModelNode.MeshIndex` | 节点字段 | OBJ 无对应语法，不写出 | 重新读取后按解析器规则为 `0`（已知限制） |
| `Texture` / `DiffuseTextureIndex` | 已建模 | 不导出 `map_Kd`、不复制纹理；成功消息明确说明 | 重新读取后贴图关联为 `-1`（已知限制） |
| 解析期未保存的信息（`v` 的 w/顶点颜色、`vt` 的 w、未知指令等） | 未保存（读取时已告警） | 不会出现在输出中 | 无（读取阶段已明确警告） |

结论：对于 S2 第一步解析得到的 OBJ 文档，几何、面顺序、层级、材质引用均可**语义无损往返**；文本格式（注释、空行、原始正负索引写法、浮点写法、原始 `mtllib`）不保证逐字节一致。

---

## 3. 写入规则

### 3.1 输出顺序与格式

`WriteObjTextFile` 按以下顺序写出（UTF-8 无 BOM、`\n` 换行、`InvariantCulture`）：

1. 注释头 `# Exported by Asset Repair Tool (OBJ writer)`；
2. 当文档含材质时写一行 `mtllib <输出文件基名>.mtl`；
3. 全部 `v`、`vt`、`vn`（保持 `ModelMesh` 中的列表顺序）；
4. 先写 `NodeIndex == -1` 的面（无节点归属），再按 `Hierarchy` 顺序写各节点指令（`o` / `g`）及其归属面，面保持原始顺序；
5. 若存在未被任何面引用的材质，在末尾以 `usemtl <名称>` 保留（不产生面），避免静默丢弃。

浮点使用 `value.ToString("G9", CultureInfo.InvariantCulture)`：对 IEEE 754 单精度可保证往返解析后数值精确一致（测试用 `1.2345678f`、`-0.6666667f`、`0.000001234567f` 等精确比对验证）。

### 3.2 材质顺序保持

OBJ 材质顺序由 `usemtl` 首次出现顺序决定。写出某一面的材质前，先按原材质列表顺序补充声明所有下标更小且尚未声明的材质（包括未被面引用的材质），再声明当前材质；全部面写完后补充剩余未声明材质。这样重新读取后的材质列表顺序始终与原 `ModelDocument.Materials` 一致（测试：`A(已用) / B(未用) / C(已用)` → 写出 `usemtl A`、`usemtl B`、`usemtl C` → 重新读取仍为 `A/B/C`，面材质下标为 `2`）。

### 3.3 文档校验与可拒绝的无损约束

写出前 `ValidateDocument` 对文档做只读校验；无法在不丢信息前提下写出的情况直接返回 `InvalidData`，不创建任何输出文件：

| 情况 | 说明 |
|---|---|
| 文档为 `null` / 无网格 / 网格无顶点且无面 | 拒绝导出空 OBJ |
| 网格数 > 1 | 当前写出模型只支持单网格，多网格无法无损表达 |
| 顶点/UV/法线含 `NaN`、`Infinity` | 拒绝写出无效数值 |
| 面顶点数 < 3，索引越界（顶点/UV/法线/材质/节点） | 拒绝非法索引 |
| UV 或法线索引非空但长度 ≠ 顶点数 | 拒绝不完整面 |
| 材质名为空、重复、含换行或 `#` 或首尾空白 | OBJ 按名称/行语法引用材质，无法无损写出 |
| 节点/对象名为空（仅允许根对象为空）、含换行或 `#` 或首尾空白 | 防止行语法被破坏 |
| 子节点父下标非法、父节点不是根对象（超过对象→分组两层）、分组节点未紧跟所属对象 | OBJ `o/g` 语法无法无损表达嵌套或乱序 |
| 面的 `NodeIndex` 在节点面之后出现 `-1`，或节点下标回退到旧节点 | OBJ 无法在不新建节点的情况下重入旧节点 |
| 已使用材质后又出现 `MaterialIndex == -1` 的面 | OBJ 没有恢复「无材质」状态的标准指令 |
| 材质 `DiffuseTextureIndex` 越界或为 `null` 纹理 | 文档数据无效 |

### 3.4 配套 MTL 与 `mtllib` 处理

- 文档含材质：生成与输出 OBJ 同目录、同基名的 `.mtl` 文件，内容仅 `newmtl <名称>` 与 `Kd r g b`（来自 `ModelMaterial.DiffuseColor`）；OBJ 第一行区写 `mtllib <基名>.mtl`。
- 文档无材质：**不生成 MTL，也不写 `mtllib`**（即使 `MaterialLibraryReferences` 非空）。
- 原 `MaterialLibraryReferences` 不会原样写回：避免导出 OBJ 无条件引用未随文件一起提供、实际不存在的材质库；成功消息会明确说明原引用数量与替代方式。
- 输出文件名（基名）含**空白字符或 `#`** 且含材质时，生成的 `mtllib` / `newmtl` 无法被可靠重新解析，直接以 `InvalidOutputPath` 拒绝并提示修改输出文件名（测试覆盖 `has space.obj`）。
- 纹理（`map_Kd` 等）不写出、纹理文件不复制；若文档含纹理引用，成功消息明确提示「纹理引用/纹理列表未导出」。

### 3.5 源文件保护与路径安全

`CheckSourceProtection` 基于 `ModelDocument.SourcePath`（解析得到的规范化完整路径）执行：

1. 输出路径与源文件路径相同（忽略大小写）→ `InvalidOutputPath`（即使 `AllowOverwrite=true` 也拒绝）；
2. 输出目录与源目录相同，或位于源目录的子目录中 → `InvalidOutputPath`（提示另选独立输出目录）；
3. `SourcePath` 为空（程序构造的文档）时不做源目录限制；
4. 路径比较基于 `Path.GetFullPath` 字符串规范化，**不解析符号链接/目录联接**（已知限制，见 §7）。

此外：输出路径为空/非法、输出路径是目录、输出目录不存在、输出扩展名非 `.obj`（`UnsupportedFormat`）均在写入前拒绝。

### 3.6 另存新文件、覆盖策略与原子提交

- **默认 `AllowOverwrite = false`**：输出 OBJ 或配套 MTL 任一已存在时，在写入任何临时文件前返回 `OutputFileExists`，已有文件保持不变。
- **允许覆盖**：先把已存在的目标文件改名为同目录备份（`*.bak-<guid>`），再把写入完成的临时文件移动到最终路径；全部成功后删除备份。
- **临时文件**：先写 `.<文件名>.<guid>.tmpobj` / `.tmpmtl`（同目录，保证同卷移动）；`finally` 中无论成功失败都删除临时文件。
- **失败回滚**：`TryCommit` 捕获 `IOException` 等异常 → 删除已提交的新文件、把备份移回原路径，返回 `IoError`；不留下半成品或看似成功的错误文件。
- 所有失败路径均不会留下输出文件（测试断言输出路径不存在或无临时/备份文件）。

---

## 4. 错误码与典型场景

| 场景 | 返回 |
|---|---|
| 文档 `null` / 空文档 / 多网格 / 非法字段 / NaN / 顺序无法表达 | `InvalidData`，消息指明具体原因 |
| 输出路径为空、是目录、目录不存在、与源相同/在源目录内、有材质时文件名含空白或 `#` | `InvalidOutputPath` |
| 输出扩展名不是 `.obj` | `UnsupportedFormat` |
| 输出 OBJ 或 MTL 已存在且 `AllowOverwrite=false` | `OutputFileExists` |
| 写入/移动/备份失败（如输出文件被其他进程占用） | `IoError`，回滚并保留原文件 |
| 成功 | `Success`，`OutputPath` 为规范化完整输出路径，`Message` 汇总导出数量并说明 mtllib/纹理限制 |

`options` 传 `null` 时按 `ModelWriteOptions.Default`（不覆盖）处理。

---

## 5. 修改文件清单

### 修改

| 文件 | 修改内容 |
|---|---|
| `Assets/Scripts/Model/ObjModelCodec.cs` | 能力新增 `Write`；`CanWrite` 生效；实现 `ObjWriter`（路径/源保护校验、文档校验、OBJ 与配套 MTL 写出、材质顺序保持、`G9` 浮点、`mtllib` 引用安全校验、临时文件原子提交与回滚、成功信息限制说明） |
| `Assets/Editor/ReaderSelfTest.cs` | 更新原有能力/`CanWrite` 断言（不再把 `Write` 视为未实现）；移除旧的「写入未实现」断言；新增 `TestObjModelCodecWrite`、`NewSimpleObjDocument`、`NoTempFiles`、`SameObjSemantics` 辅助，共 43 项写入/往返断言 |
| `Docs/08_第四阶段_S2_OBJ只读解析原型说明.md` | 顶部增加「后续步骤见 Docs/09」说明，保留第一步记录 |

### 新增

| 文件 | 说明 |
|---|---|
| `Docs/09_第四阶段_S2_OBJ写入与读写往返说明.md` | 本文档 |
| `Docs/screenshots/phase4-s2/reader-selftest-s2-write.json` | 本步骤全量自测结果（`passed=514, failed=0, logEntries=113`） |
| `Docs/screenshots/phase4-s2/write-regression-ui-checks.json` | 最终构建 35 项界面回归检查结果（35 项全部通过，含补充验收复跑） |
| `Docs/screenshots/phase4-s2/write-regression-player-1600x900.log` | 1600×900 独立构建回归 Player 日志（无异常，预览纹理 4 次加载 / 4 次释放） |
| `Docs/screenshots/phase4-s2/write-regression-player-1920x1080.log` | 1920×1080 独立构建回归 Player 日志（无异常/警告） |
| `Docs/screenshots/phase4-s2/write-build-startup-player.log` | 首次尝试回归时的独立程序启动日志（保留为锁屏中断的现场记录） |

### 未修改

`ModelInfoReader`、`AssetInfoReaderRegistry`、`AssetImportService`、`AssetItem`、`AssetFileSnapshotPolicy`、`AssetTaskGate`、`ModulePageController` 及四个页面控制器、`MainViewController`、UXML/USS、`Main.unity`、`Packages/manifest.json`、`ProjectSettings`、原有测试夹具与既有文档/截图、受保护工程。

---

## 6. 测试结果

### 6.1 自动化自测（真实文件，非测试桩）

命令：Unity 6000.3.31f1 批处理执行 `AssetRepairTool.EditorTools.ReaderSelfTest.Run`，测试目录 `testdata\phase3\readers`。

结果：**`passed=514, failed=0, failures=[], logEntries=113`**（S2 第一步 471 项全部保留，新增 **43 项**写入/往返断言）。Unity 退出码 0，日志无 `error CS` / `warning CS`。

新增 43 项覆盖：

- 能力声明含 `Write`、不含 `Textures/Skins/Animations`；`CanWrite` 大小写/空白兼容并拒绝其他扩展名；
- 真实夹具往返（比较语义：几何数值精确相等、面索引与顺序、节点/材质名称与顺序、面归属与材质引用）：
  - `obj_basic.obj`：多对象、分组、双材质；原 `mtllib` 不写回，生成配套 `.mtl` 并写 `mtllib obj_basic_out.mtl`；
  - `obj_negative_indices.obj`：写出的面索引全部为正索引；
  - `obj_polygon.obj`：5/6 角点多边形保留原始角点数与顺序，不三角化；
  - `obj_missing_attributes.obj`：缺失 UV/法线的 `-1` 模式与混合角点往返一致；
  - `obj_中文路径.obj`：中文输出目录（含空格）与中文文件名、中文对象/分组/材质名称往返成功并生成 MTL；
- 自建文档：`G9` 浮点精确往返；材质顺序保持（含未被面引用的中间材质）；配套 MTL 写出 `newmtl`/`Kd`；
- 纹理引用：明确消息提示未导出、不写 `map_Kd`、不复制纹理文件；
- 仅 `MaterialLibraryReferences` 无材质：不写 `mtllib`、不生成 MTL，消息说明原引用未写回；
- 校验失败（均不产生输出文件）：`null` 文档、空文档、空网格、多网格、顶点 NaN、法线 Infinity、面索引越界、重复材质名、含 `#` 材质名、节点名含换行、面节点回退、材质后出现无材质面；
- 路径/保护：空白路径、非 `.obj` 扩展名、输出为目录、输出目录不存在、有材质时文件名含空格；输出与源文件相同（`AllowOverwrite=true` 亦拒绝）、输出到源目录及其子目录、夹具文档写回源路径；
- 覆盖策略：默认拒绝已存在输出且原内容不变；`AllowOverwrite=true` 覆盖成功且无临时/备份残留；配套 MTL 已存在时拒绝且不产生 OBJ、不改动已有 MTL；
- 提交阶段 IO 失败：真实独占占用输出文件时返回 `IoError`，原文件内容保持 `ORIGINAL`，目录仅剩原文件且无临时/备份；
- 通过 `ModelCodecRegistry.Write` 分派导出成功；
- `options == null` 按默认选项正常导出。

### 6.2 编译与 Windows x64 构建

| 验证项 | 结果 |
|---|---|
| Unity 编译 | **0 error / 0 warning** |
| Windows x64 构建 | 退出码 0，`Build Finished, Result: Success.`，0 错误（23.3 秒） |
| 构建大小 | **90,883,775 字节**（S2 第一步：90,872,511 → **+11,264 字节**） |

### 6.3 夹具与受保护工程

- 45 个原始夹具、8 个 WAV 边界夹具、18 个 OBJ 夹具 SHA-256 前后完全一致；
- `AssetRepairTool` 与 `AssetRepairTool-MCP-Test` 的 `Assets/Scenes/Smoke.unity` SHA-256 仍为 `95e9a7f4e273c825…`；原始验收工程与 MCP 测试副本未被修改。

### 6.4 独立构建界面回归（35/35 通过）

**首次尝试（环境问题中断）**：最终构建完成后首次执行回归时，Windows 桌面会话处于锁屏状态（`LogonUI.exe` / `LockApp.exe` 运行），真实鼠标点击无法送达独立程序与原生文件对话框。当时独立程序已正常启动并创建 `素材修复工具` 主窗口（客户区 `1600×900`），随后在打开原生对话框处中止。该中断属于桌面锁屏造成的环境问题，不是代码或构建问题；未因该问题修改任何业务代码。

**补充验收（桌面解锁后复跑）**：

- 环境确认：Windows 桌面已解锁，可正常截图并接收鼠标/键盘输入；Git 提交保持 `c633ab9`，工作区干净，运行前无残留 `AssetRepairTool` 进程。
- 脚本：`cd D:\WorkBuddyprojects\Unity_project\.workbuddy\ui_verify && python verify_s2_write_regression.py`
- 结果：脚本退出码 **0**，输出 `ALL_CHECKS_PASSED 35`；`ui-checks.json` 中 **35 项检查全部 `ok=true`、0 项失败**。
- 覆盖内容：独立程序启动与主窗口（1600×900 / 1920×1080）、四个模块原生文件对话框导入、3D 列表选中/移除、窗口缩放适配、图片 PNG/JPG 预览与 BMP 无预览、800 万像素与 8 MB 限额提示、损坏预览失败不影响导入、重复导入提示、不支持格式提示、音频 WAV 参数与 MP3/Ogg 部分信息、ByteRate 异常、ADPCM 拒绝、天空盒导入、移除/清空与日志记录。
- 输出：20 张客户端区域截图写入 `screenshots\phase4-s2-write-reg\`（工作区临时验收输出，未纳入仓库）；检查结果与日志归档至 `Docs/screenshots/phase4-s2/`：
  - `write-regression-ui-checks.json`：35 项检查，35 通过 / 0 失败；
  - `write-regression-player-1600x900.log`（2324 字节）：`[ImagePreview] loaded=4`、`released=4`，仅 1 条预期内的解码失败警告（`img_png_header_only_100x80.png`），**无 `Exception` / `NullReference` / `MissingReference`**；
  - `write-regression-player-1920x1080.log`（1710 字节）：无异常与警告。
- 回归后校验：45 个原始夹具、8 个 WAV 边界夹具、18 个 OBJ 夹具 SHA-256 前后完全一致；`AssetRepairTool` 与 `AssetRepairTool-MCP-Test` 的 `Smoke.unity` 仍为 `95e9a7f4e273c825…`；无残留测试进程；工作区仅有本轮文档与证据文件变更。

---

## 7. 已知问题与限制

1. **仅语义往返**：不保留原始注释、空行、正负索引写法（统一输出正索引）、浮点原始文本、原 `mtllib` 引用与原 MTL 内容。
2. **MTL 内容不解析**：读取端不解析 MTL，导出时写入的 `Kd` 重新读取后不会回到 `ModelMaterial.DiffuseColor`（读取器默认 `0.8`）；`newmtl` 名称与顺序保留。
3. **纹理不导出**：`Textures` 不声明、`map_Kd` 不写出、纹理文件不复制；重新读取后 `DiffuseTextureIndex == -1`。成功消息会明确提示。
4. **网格名与节点 `MeshIndex` 不写出**：重新读取后网格名为输出文件名、节点 `MeshIndex` 为 `0`。
5. **单网格限制**：含多个 `ModelMesh` 的文档直接拒绝导出（`InvalidData`），不做拆分或合并。
6. **层级限制**：仅支持对象→分组两层，分组必须紧跟所属对象；面节点不可回退。更复杂的层级需后续扩展表示或保留拒绝。
7. **符号链接/目录联接未解析**：源目录保护基于 `Path.GetFullPath` 字符串比较；若输出目录经由符号链接指向源目录，可能绕过同目录检查（当前默认不覆盖源文件，且 UI 尚未接入导出，风险有限；后续接入 UI 前建议按最终路径解析链接）。
8. **导出文件名限制**：含材质时，输出文件基名不能包含空白字符或 `#`（否则 `mtllib` 无法可靠重新解析），会明确拒绝。
9. **大文件**：写出为同步流式写入，未做取消/进度；与解析阶段一致，当前上限与内存策略在后续任务流阶段统一评估。

---

## 8. 后续（S3 接入方式）

- 修复流程在内存中生成新的 `ModelDocument` 后，调用 `ModelCodecRegistry.Write(document, outputPath, options)`（或直接 `ObjModelCodec.Write`）；输出目录必须与源素材目录分离，默认不覆盖已有文件；
- 若修复只做局部修改，建议基于源文档浅拷贝/修改并保留 `SourcePath`，由 `CheckSourceProtection` 继续强制「不得写回源文件/源目录」；
- 写入结果中的 `Message` 可直接作为操作日志内容（包含 mtllib/纹理限制说明）；失败时按 `ErrorCode` 与 `Message` 写入 Error 日志并阻止后续步骤；
- 后续若需要导出纹理或保留原 MTL，应扩展 `ModelWriteOptions`/MTL 解析，不应绕过当前的安全与校验约束。
