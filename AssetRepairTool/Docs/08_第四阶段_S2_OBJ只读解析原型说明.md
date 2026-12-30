# 第四阶段 S2（第一步）：OBJ 只读解析原型

> 工程：`D:\develop\Projects\AssetRepairTool-Dev`  
> Unity：`6000.3.31f1`，Windows x64（Mono），离线桌面软件  
> 基线提交：`318b782`（第四阶段 S1）  
> 对应方案：`Docs/05_第四阶段技术准备与方案.md` §8 步骤 **S2**、§9 验收标准；`Docs/07_第四阶段_S1_模型域统一接口说明.md`  
> 日期：2026-12-29
>
> **后续步骤**：本文件保留 S2 第一步（只读解析原型）的记录；第二步「OBJ 写入与读写往返」见 `Docs/09_第四阶段_S2_OBJ写入与读写往返说明.md`（`ObjModelCodec` 现已声明 `Write` 能力并实现导出）。

---

## 1. 步骤范围

本次只完成 **S2 的第一步：OBJ 只读解析原型**。未实现 OBJ 写入/导出、MTL 内容解析、修复算法、检测→修复闭环或 UI 接入；未修改现有 UI、导入流程、S0 复检门禁、`ModelInfoReader`、`AssetInfoReaderRegistry`、`AssetImportService` 与第三阶段稳定代码。

新增 `Assets/Scripts/Model/ObjModelCodec.cs`，实现 `IModelCodec` 的：

- `Read(string fullPath)`：只读解析为 `ModelDocument` + 检测报告；
- `Inspect(string fullPath)`：只读检测（复用解析结果生成报告）；
- `Write(...)`：**未实现**，固定返回 `UnsupportedCapability`（能力声明中也不含 `Write`）。

能力声明：`Recognize | Read | Inspect | Mesh | Normals | TexCoords | Materials | Hierarchy`；不声明 `Write / Textures / Skins / Animations`。`CanRead` 仅接受 `.obj`（大小写、空白兼容），`CanWrite` 始终为 `false`。

---

## 2. 现有接口无法无损表达的问题与最小扩展

按 S1 设计，`ModelDocument` 已有 `Hierarchy / Meshes / Materials / Textures / Warnings / Capabilities`，但对照 OBJ 语义发现两处信息无法无损表达：

1. **面的 `o/g` 归属**：`ModelFace` 只有 `MaterialIndex`，没有面级的对象/分组字段；`ModelNode.MeshIndex` 只能把整张网格关联到节点，无法让同一全局顶点数组中的不同面归属不同 `o/g`。若拆成每节点一个网格，要么复制全部全局顶点（$O(分组数×顶点数)$ 内存放大），要么重排局部索引（丢失原索引/未引用顶点），均违背“无损/资源可控”。
2. **`mtllib` 材质库引用**：`ModelMaterial` 只保存材质名，无法保留库文件引用（特别是已声明但尚未被 `usemtl` 使用的库）。

**处理方式（先说明，再采用向后兼容的最小增量扩展，不改既有构造签名、不破坏 S1 测试与代码）：**

| 文件 | 增量扩展 | 说明 |
|---|---|---|
| `Assets/Scripts/Model/ModelGeometry.cs` | `ModelFace.NodeIndex`（可读写属性，默认 `-1`，小于 -1 抛 `ArgumentOutOfRangeException`） | 指向 `ModelDocument.Hierarchy` 的节点下标；`-1` 表示未归属任何 `o/g`。不改变 `ModelFace` 构造函数。 |
| `Assets/Scripts/Model/ModelDocument.cs` | `MaterialLibraryReferences`（`List<string>`，只读列表属性） | 按出现顺序保留 `mtllib` 库文件名（如 `materials.mtl`）；不解析库内容。 |
| `Assets/Scripts/Model/ModelErrorCode.cs` | 新增枚举值 `LimitExceeded` | 文件过大、行过长、顶点/面/节点/材质数量超限时使用，避免与格式错误混淆。 |

映射策略：

```text
全部 v / vt / vn → 按源文件顺序放入单个 ModelMesh（保持原始全局索引，不重排、不丢弃未引用数据）
面 f             → 同一 ModelMesh.Faces；保留角点数量/顺序；MaterialIndex 指向材质；NodeIndex 指向当前 o/g 节点
o 对象           → Hierarchy 根节点（ParentIndex=-1，MeshIndex=0）
g 分组           → 当前对象节点的子节点（ParentIndex=当前对象，无对象时为 -1）
mtllib           → ModelDocument.MaterialLibraryReferences（按出现顺序；按空白拆分多库；不解析 MTL）
usemtl           → ModelDocument.Materials（按首次出现去重，大小写敏感）；面记录 MaterialIndex
```

---

## 3. 解析支持范围

| OBJ 指令/语法 | 支持情况 |
|---|---|
| `v x y z` | ✅ 解析为 `ModelVector3`；小数点为 InvariantCulture；必须为有限数值 |
| `vt u [v] [w]` | ✅ 解析为 `ModelVector2`；仅 1 个分量时 `v=0` 并记录警告；多于 2 个分量忽略并记录警告 |
| `vn i j k` | ✅ 解析为 `ModelVector3`；多于 3 个数值忽略并记录警告 |
| `f` | ✅ 支持 `v`、`v/vt`、`v//vn`、`v/vt/vn` 四种角点形式，同一面可混合角点形式（缺失 UV/法线按角点记为 `-1`）；支持任意多边形且**保留原始顶点数量与顺序，不三角化**；至少 3 个角点 |
| 正索引 / 负索引 | ✅ 正索引 1 基、负索引相对“当前行之前已定义数量”解析为 0 基；索引 0、越界、整数溢出、引用尚未定义的数组均返回明确错误 |
| `o name` | ✅ 创建根节点；空名称创建空名节点并警告 |
| `g name` | ✅ 创建当前对象的子节点（无对象时为根节点）；空名称警告并回到当前对象/根；**一行多个组名按整行剩余文本记录为一个组名**（保留原文，不拆分多组归属） |
| `mtllib file...` | ✅ 按空白拆分并记录全部库文件名（保留顺序）；不读取/解析 MTL 内容 |
| `usemtl name` | ✅ 创建/复用 `ModelMaterial` 并作为后续面的 `MaterialIndex`；空名称警告并重置为无材质；材质名大小写敏感 |
| 注释 `#` 与空行 | ✅ 行内第一个 `#` 起视为注释；空行/纯注释行跳过 |
| 空白与 BOM | ✅ 支持 UTF-8（含 BOM），行首/行尾空白与多个空格/制表符；指令关键字大小写不敏感 |
| UTF-8 中文路径/内容 | ✅ 读取使用严格 UTF-8；中文路径、中文对象/组/材质名保持原样 |
| 未知指令（`s`、`vp`、`l`、`p`、曲线等） | ⚠️ **忽略但记录警告**：按指令名聚合（出现次数 + 首次行号），同时写入 `ModelDocument.Warnings` 与检测报告的 `unsupported_directive` 警告，不静默丢弃 |
| `v` 第 4/6 个分量（w / 顶点颜色）、`vt` 第 3 分量、`vn` 多余数值 | ⚠️ 当前数据结构不保存这些分量：解析继续，按类别聚合记录 `unsupported_component` / `partial_component` 警告 |
| 空文件（0 字节） | ❌ `InvalidData` |
| 仅注释/无几何数据 | ⚠️ 解析成功但记录 `empty_geometry` 警告 |
| 非法 UTF-8 字节 | ❌ `InvalidFormat`，说明编码错误 |

### 未支持范围（本原型明确不做）

- OBJ 写入/导出与修复（`Write` 返回 `UnsupportedCapability`；能力声明不含 `Write`）；
- MTL 文件内容解析（`newmtl / Kd / Ks / Ns / d / map_Kd` 等），因此 `Textures` 能力未声明、纹理引用为空；
- `s` 平滑组、`vp`、`l`、`p`、曲线/曲面等指令的语义（仅警告忽略）；
- 顶点颜色、齐次坐标 `w` 的保存（仅警告忽略）；
- 前向引用（面只能引用该行之前已定义的 `v/vt/vn`，OBJ 规范通常如此）；
- 一行 `g` 的多个组名拆分与“面同属多组”（按整行记录为一个组名）；
- 多行续行（`\` 续行）、非 UTF-8 编码（如 GBK/ANSI/UTF-16）；
- 文件名含空格的单个 `mtllib` 路径（按空白拆分）；
- 三角化、法线/切线与面法向计算、去重、修复；
- UI/导入流程接入（S3/S9 范围）。

---

## 4. 资源上限与错误处理

公开常量（`ObjModelCodec`）：

| 限制 | 值 | 超限行为 |
|---|---|---|
| 文件大小 `MaxFileSizeBytes` | 64 MB | 读取前检查文件长度，返回 `LimitExceeded`（不读内容） |
| 单行字符数 `MaxLineLength` | 1,048,576 | 有限行读取器超过上限即停止累积、消费到行尾并返回 `LimitExceeded` + 行号，避免长行无限分配 |
| 顶点数 `MaxVertexCount` | 2,000,000 | 返回 `LimitExceeded` + 行号 |
| 纹理坐标数 `MaxTexCoordCount` | 2,000,000 | 同上 |
| 法线数 `MaxNormalCount` | 2,000,000 | 同上 |
| 面数 `MaxFaceCount` | 2,000,000 | 同上 |
| 单面角点数 `MaxVerticesPerFace` | 65,536 | 在解析索引前检查，返回 `LimitExceeded` |
| 层级节点数 `MaxNodeCount` | 100,000 | 同上 |
| 材质数 `MaxMaterialCount` | 100,000 | 同上 |
| 材质库引用数 `MaxMaterialLibraryReferences` | 10,000 | 同上 |

其它错误处理：

- 空路径/非法路径/目录 → `InvalidPath`；不存在 → `FileNotFound`；被独占占用/IO/权限错误 → `Unreadable`；0 字节 → `InvalidData`；无效 UTF-8 → `InvalidFormat`；未预期异常在最外层兜底为 `UnexpectedError`，不向调用方抛出；
- 数值只接受有限浮点数：`NaN`、`Infinity`、溢出（如 `1e999`）、非数字文本均返回 `InvalidFormat` 并带行号；
- 解析采用“首错即止”：遇到第一个致命错误返回失败结果，原文件不被修改、不产生部分列表/记录；
- `Read` 失败时 `Document == null`，并附带 `InspectionSupported=false`、`ErrorCode` 为实际失败码的检测报告；
- `Inspect` 正常完成时返回 `InspectionSupported=true` 的报告（含警告/Info 问题，`IsClean` 按严重级别判定）；失败时同上返回带错误码的不支持报告；
- `Inspect` 对含 `mtllib` 的文件追加一条 `Info` 级 `mtl_not_parsed` 问题，明确“仅记录引用、未解析 MTL 内容”（Info 不影响 `IsClean`）；该 Info 不写入 `Document.Warnings`。

---

## 5. 文件清单

### 新增

| 文件 | 说明 |
|---|---|
| `Assets/Scripts/Model/ObjModelCodec.cs` | OBJ 只读解析原型（`IModelCodec` 实现，含有限行读取器、解析器、错误/警告/上限处理） |
| `Docs/08_第四阶段_S2_OBJ只读解析原型说明.md` | 本文档 |
| `Docs/screenshots/phase4-s2/` | 自测结果、18 个 OBJ 夹具 SHA-256 清单、35 项回归检查与日志 |
| 工程外测试夹具 `testdata/phase3/readers/obj/`（18 个真实 `.obj`，由 `.workbuddy/ui_verify/make_obj_fixtures.py` 生成） | 正常/负索引/多边形/缺失属性/未知指令/额外分量/中文路径/11 个畸形或错误数值样例 |

### 修改

| 文件 | 修改内容 |
|---|---|
| `Assets/Scripts/Model/ModelGeometry.cs` | `ModelFace.NodeIndex` 增量属性（默认 -1，校验 < -1） |
| `Assets/Scripts/Model/ModelDocument.cs` | `MaterialLibraryReferences` 增量列表属性 |
| `Assets/Scripts/Model/ModelErrorCode.cs` | 新增 `LimitExceeded` 枚举值 |
| `Assets/Editor/ReaderSelfTest.cs` | 新增 `TestObjModelCodec()` 等 70 项 S2 断言与辅助方法（`ObjFixture`、`ExpectObjReadFailure`、`SequenceEqual` 等） |

### 未修改

`ModelInfoReader`、`AssetInfoReaderRegistry`、`AssetImportService`、`AssetItem`、S0 的 `AssetFileSnapshotPolicy / AssetTaskGate`、`ModulePageController`、四个页面控制器、`MainViewController`、UXML/USS、`Main.unity`、`Packages/manifest.json`、`ProjectSettings`、`Docs/01`–`Docs/07`、既有归档截图、既有测试夹具、原始验收工程与 MCP 测试副本。

---

## 6. 测试结果

### 6.1 夹具（真实 OBJ 文件，18 个）

`obj_basic.obj`（v/vt/vn、四种面角点形式、o/g、mtllib×2、usemtl×2、四边形/三角形）、`obj_negative_indices.obj`、`obj_polygon.obj`（五边形/六边形）、`obj_missing_attributes.obj`（缺失 UV/法线、混合角点）、`obj_unknown_directives.obj`（s/vp/l/自定义指令）、`obj_unsupported_extras.obj`（w/顶点颜色/多余分量/单分量 vt）、`obj_中文路径.obj`（中文路径与名称）、以及 11 个错误样例：`obj_empty.obj`、`obj_invalid_index_out_of_range.obj`、`obj_invalid_index_zero.obj`、`obj_invalid_negative_index.obj`、`obj_invalid_missing_uv_target.obj`、`obj_truncated_face.obj`、`obj_invalid_missing_component.obj`、`obj_invalid_face_too_few.obj`、`obj_invalid_nan.obj`、`obj_invalid_infinity.obj`、`obj_invalid_number_format.obj`。

### 6.2 自动化自测

```json
{ "passed": 471, "failed": 0, "failures": [], "logEntries": 113 }
```

- 原 401 项全部保留通过；新增 **70 项** S2 用例（全部基于真实 OBJ 文件或自测生成的临时 OBJ 文件，无测试桩）：
  - 能力/扩展名/注册表查找/只读写入拒绝；
  - 基础解析（顶点/UV/法线数值、四种角点形式、多边形面数、o/g 层级与面归属、材质与 mtllib 引用、报告 Info）；
  - 负索引、多边形保留原顶点数与顺序（不三角化）、缺失属性与混合角点 `-1`；
  - UTF-8 中文路径与中文对象/组/材质名；
  - 未知指令聚合警告（次数/首次行号/报告 `unsupported_directive`）、额外分量警告（不静默丢弃）；
  - 11 个非法/畸形/异常数值样例的 `InvalidFormat`/`InvalidData` 错误码、行号与消息，及对应失败检测报告；
  - 路径/目录/缺失文件/空白路径错误；`Inspect` 正常与失败；
  - 写入未实现（`UnsupportedCapability`，不创建文件，注册表同样拒绝）；
  - 临时文件验证：超长行（`MaxLineLength`）、单面顶点数超限（`MaxVerticesPerFace`）、文件过大（`MaxFileSizeBytes`，`SetLength` 不写入 64MB 数据）、顶点数超限（`MaxVertexCount`）、无效 UTF-8、被独占占用；
  - `ModelFace.NodeIndex` 非法值校验。
- 测试仅读取夹具；18 个 OBJ 夹具与既有 45 个原始夹具 + 8 个 WAV 边界夹具 SHA-256 前后完全一致。

### 6.3 编译、构建与回归

| 验证项 | 结果 |
|---|---|
| Unity 编译 | **0 error / 0 warning**（自测日志与构建日志均无 `error CS` / `warning CS`） |
| 自动化自测 | **471 通过 / 0 失败 / 113 条日志** |
| Windows x64 构建 | 退出码 0，`Build Finished, Result: Success.`，错误 0 |
| 构建大小 | **90,872,511 字节**（S1：90,858,687 → **+13,824 字节**） |
| 原有 35 项界面回归 | **35/35 通过**（1600×900、1920×1080；Player 日志无异常） |
| 受保护工程 | `AssetRepairTool` 与 `AssetRepairTool-MCP-Test` 的 `Smoke.unity` 仍为 `95e9a7f4…` |

证据归档：`Docs/screenshots/phase4-s2/`（`reader-selftest-s2.json`、`obj-fixtures.sha256.txt`、`phase3-regression-ui-checks.json`、回归 Player 日志）。

---

## 7. 已知问题与后续

1. **未实现写入/修复/UI 接入**：`Write` 返回 `UnsupportedCapability`，注册表写入同样被 `Capabilities` 拒绝；S2 后续步骤将实现 OBJ+MTL 导出、检测问题增强（缺失法线/UV、重复顶点等）与往返测试，S3 再接入修复闭环与 UI。
2. **MTL 内容未解析**：`mtllib` 仅保留库引用，`usemtl` 仅创建材质名；`ModelMaterial.DiffuseTextureIndex` 保持 -1，`Textures` 能力未声明，检测报告以 Info 提示 `mtl_not_parsed`。
3. **`g` 多组名**：一行 `g a b` 按整行文本记录为一个组名（保留原文，不表达“同面属于多组”）。
4. **额外分量不保存**：`v` 的 w/顶点颜色、`vt` 的 w、`vn` 多余数值只记录警告并忽略，`ModelVector2/3` 不丢弃已有 x/y/z、u/v；若后续需无损保存顶点颜色，需扩展数据模型（当前未改）。
5. **前向引用不支持**：面索引必须引用当前行之前已定义的 `v/vt/vn`；常见 OBJ 均满足，若遇前向引用会报越界错误并指明行号。
6. **失败即止**：首个致命错误中止解析并返回失败；错误文件不会产生部分 `ModelDocument`，失败报告不包含此前累积的非致命警告（`InspectionSupported=false`，`ErrorCode` 为实际失败码）。
7. **编码**：仅支持 UTF-8（含 BOM）；GBK/ANSI/UTF-16 会以 `InvalidFormat` 明确失败，不会误解析。
8. **性能**：逐行文本解析、按行 `Split` 分配；在 64 MB 上限内可接受，但大文件为同步解析（后续任务流按方案放到后台/进度/取消时再评估）。
