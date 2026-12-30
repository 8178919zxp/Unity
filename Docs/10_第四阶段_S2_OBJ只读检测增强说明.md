# 第四阶段 S2（第三步）：OBJ 只读检测能力增强

> 工程：`D:\develop\Projects\AssetRepairTool-Dev`  
> Unity：`6000.3.31f1`，Windows x64（Mono），离线桌面软件  
> 基线提交：`6e0d9d6`（S2 第二步验收补充）  
> 前序文档：`Docs/05_第四阶段技术准备与方案.md`、`Docs/07_第四阶段_S1_模型域统一接口说明.md`、`Docs/08_第四阶段_S2_OBJ只读解析原型说明.md`、`Docs/09_第四阶段_S2_OBJ写入与读写往返说明.md`  
> 日期：2026-12-30

---

## 1. 步骤范围与接口确认

本步骤只完善 **OBJ 只读检测能力**：

- 新增 `Assets/Scripts/Model/ObjSemanticInspector.cs`，在成功解析出的 `ModelDocument` 上执行只读语义检测；
- `ObjModelCodec.Inspect(string fullPath)` 在解析成功时返回「解析阶段问题 + 语义检测问题」的完整检测报告；解析失败时仍返回带 `ErrorCode`、具体问题代码与 `line N` 位置的 Error 报告；
- 不实现自动修复、不接入 UI、不修改源文件、不改变导出/写入策略、不引入第三方依赖。

**现有结构确认与最小扩展：**

1. `ModelInspectionReport` 已具备严重级别（Error/Warning/Info）、问题代码、说明、位置、计数、`IsClean`、`InspectionSupported`、`ErrorCode` 与 `Summary`，无需重构即可承载全部检测规则。
2. `ModelDocument` / `ModelFace` / `ModelNode` / `ModelMaterial` 不需要扩展。解析器未保存每个 `v/vt/vn/f` 的源行号，因此语义问题的位置使用**文档下标/名称**（如 `顶点 #3`、`面 #0`、`材质 #0「name」`、`节点 #2「Empty」`、`网格 #0`）；语法/索引/浮点等致命解析错误仍使用精确行号 `line N`。
3. 唯一的最小扩展：`ModelInspectionReport.Unsupported(...)` 增加可选参数 `issueCode` 与 `location`（默认值保持原有 `inspection_not_supported` / `inspection_unavailable` 与空位置行为，已有调用与测试不受影响），使解析失败报告可给出 `invalid_index`、`invalid_float`、`empty_file` 等具体问题代码与行号。

**Read 与 Inspect 的职责划分：**

- `Read(path)`：返回 `ModelDocument` 与**解析阶段报告**（语法/指令警告、额外分量警告、`empty_geometry`、`mtl_not_parsed` Info），保持 S2 第一步/第二步已验收的契约与既有 514 项测试；
- `Inspect(path)`：在 `Read` 的解析报告基础上追加语义检测问题（缺失属性、退化面、重复顶点、零法线、超大坐标、未使用数据、材质/节点一致性等），是完整的只读检测入口；
- 两者在解析失败时的 Error 报告一致（同一个 `CreateFailure` 路径，带具体错误码与行号）。

---

## 2. 检测规则、问题代码与级别

### 2.1 致命解析错误（Error，`InspectionSupported=false`，带 `line N`）

| 问题代码 | 触发条件 | 位置 |
|---|---|---|
| `invalid_path` | 路径为空/非法/指向目录 | 空 |
| `file_not_found` | 文件不存在 | 空 |
| `unreadable` | 文件信息或内容不可读（占用/权限/IO） | 空 |
| `empty_file` | 0 字节空文件 | 空 |
| `invalid_encoding` | 非法 UTF-8 字节序列 | 空 |
| `limit_exceeded` | 文件过大、超长行、顶点/面/节点/材质数量超限、单面角点超限 | `line N`（行级） |
| `invalid_index` | 顶点/纹理坐标/法线索引为 0、越界、负数越界、角点索引不是整数 | `line N` |
| `invalid_float` | `v/vt/vn` 数值为 `NaN`、`Infinity`（含溢出如 `1e999`）或非数字文本 | `line N` |
| `invalid_face` | 面角点格式非法（斜杠过多、截断缺少法线索引等） | `line N` |
| `invalid_format` | 其它语法错误（分量不足、面角点少于 3 等） | `line N` |
| `inspection_error` | 检测过程发生未预期异常（兜底） | 空 |

> 上述 Error 不创建 `ModelDocument`，`ErrorCode` 为 `InvalidFormat` / `InvalidData` / `LimitExceeded` / `FileNotFound` / `InvalidPath` / `Unreadable` / `UnexpectedError`，`IsClean=false`，不会被当作检测通过。

### 2.2 语义检测：Warning

| 问题代码 | 级别 | 触发条件 | 位置 | 说明（不修改文件） |
|---|---|---|---|---|
| `missing_normals` | Warning | 含面，但模型完全没有法线（`vn` 数量为 0） | `网格 #0` | OBJ 允许省略；提示可能影响光照/着色，不是 Error |
| `missing_texcoords` | Warning | 含面，但模型完全没有纹理坐标（`vt` 数量为 0） | `网格 #0` | OBJ 允许省略；提示贴图可能无法正确映射，不是 Error |
| `no_faces` | Warning | 有顶点/UV/法线数据但没有任何面 | `网格 #0` | 不含几何面；不重复刷 `unused_*` / `missing_*` |
| `degenerate_face` | Warning | 面角点数 < 3，或面内出现重复顶点索引（含同一顶点多次、不同角点共用同一索引） | `面 #N` | 退化/无效几何，属于可修复候选 |
| `zero_area_face` | Warning | 角点索引不重复，但 Newell 法面积向量长度 ≤ `1e-10 × 最大边长平方`（共线或位置重合） | `面 #N` | 零面积面；相对阈值避免小尺度模型误报 |
| `duplicate_vertex` | Warning | 两个 `v` 的坐标精确相同（`-0` 与 `0` 视为相同） | `顶点 #N`（指向后出现的顶点，消息给出首次顶点） | 顶点冗余，可合并但可能影响索引引用 |
| `zero_normal` | Warning | `vn` 为 `(0, 0, 0)` | `法线 #N` | 无法提供有效方向 |
| `extreme_coordinate` | Warning | 顶点任一坐标绝对值 > `1e15`（仍是有限 float） | `顶点 #N` | 异常量级，可能是单位/导出错误 |

### 2.3 语义检测：Info

| 问题代码 | 级别 | 触发条件 | 位置 |
|---|---|---|---|
| `unused_vertex` | Info | 顶点未被任何面引用（含面无数据时不逐条报告，改由 `no_faces` 提示） | `顶点 #N` |
| `unused_texcoord` | Info | 纹理坐标未被任何面引用 | `纹理坐标 #N` |
| `unused_normal` | Info | 法线未被任何面引用 | `法线 #N` |
| `unused_material` | Info | `usemtl` 声明的材质未被任何面引用 | `材质 #N「name」` |
| `face_without_material` | Info | 文档已声明材质，但仍有面 `MaterialIndex=-1`（位于首个 `usemtl` 之前或空 `usemtl` 之后；消息给出数量与首个面） | `面 #首个N` |
| `face_without_node` | Info | 文档已声明对象/分组节点，但仍有面 `NodeIndex=-1`（消息给出数量与首个面） | `面 #首个N` |
| `materials_without_mtllib` | Info | 使用了 `usemtl` 材质，但全文没有 `mtllib` 引用 | `材质 #0「name」` |
| `mtllib_without_materials` | Info | 声明了 `mtllib` 引用，但未使用任何 `usemtl` 材质 | `材质库引用「name」` |
| `empty_node` | Info | 层级节点及其所有子节点均没有归属面（父对象仅通过子分组持有面不算空） | `节点 #N「name」` |
| `duplicate_node_name` | Info | 同级（相同 `ParentIndex`）存在重名节点（消息给出首次节点） | `节点 #N「name」` |
| `mtl_not_parsed` | Info | 解析阶段已有：存在 `mtllib` 引用但未解析 MTL 内容（保持不变） | 空 |

### 2.4 防御性 Error（解析器当前不会产生，用于文档健壮性）

| 问题代码 | 级别 | 条件 | 位置 |
|---|---|---|---|
| `invalid_material_reference` | Error | 面 `MaterialIndex < -1` 或 ≥ 材质数量 | `面 #N` |
| `invalid_node_reference` | Error | 面 `NodeIndex < -1` 或 ≥ 层级节点数量 | `面 #N` |

### 2.5 严重级别判定原则

- **Error**：文件无法可靠解析（非法索引、NaN/Infinity、截断、空文件、超限、编码错误）或文档引用越界；`InspectionSupported=false` / `IsClean=false`。
- **Warning**：文件可解析、不影响数据结构正确性，但存在可能影响显示、几何质量或保真度的问题（缺失整类法线/UV、退化/零面积面、重复顶点、零法线、超大坐标、无面）。OBJ 规范允许省略 `vn/vt`，因此**不会把缺失属性判为 Error**。
- **Info**：冗余/未使用数据、可选元数据缺失（`mtllib`）、空节点/重名节点、MTL 未解析等提示；仅有 Info 时 `IsClean` 仍为 `true`（与 S1 定义一致）。

### 2.6 缺失属性的检测粒度（明确限制）

本步骤只做**模型级**缺失判断：`normals.Count == 0` → `missing_normals`，`texCoords.Count == 0` → `missing_texcoords`。不对「同一文件中部分面缺法线/UV、部分面完整」的混合情况逐面报 Warning。原因：

1. OBJ 允许一个文件混用 `f v`、`f v/vt`、`f v//vn`、`f v/vt/vn`，这类混合写法是合法语法；
2. 既有已验收夹具 `obj_basic.obj` 正包含 `f 1 2 3`（无 UV/法线）的合法混合面，既有测试要求其 Inspect 报告为 0 警告 1 条 Info 且 `IsClean=true`；
3. 逐面缺失的精确位置如需源行号，需要扩展 `ModelFace` 保存行号；本步骤按「最小扩展」原则未修改数据结构，已在 §7 列为限制。

---

## 3. 检测实现要点

- 位置与计数：全部基于解析后的只读文档（不访问磁盘、不保存状态、不修改文件或 `ModelDocument`）；
- 复杂度：顶点去重 O(V)、面检查 O(总角点数)、未使用扫描 O(V+VT+VN+F)、节点归属 O(节点数×深度，OBJ 最大深度 2)、同级重名 O(节点数)；
- 零面积判定：Newell 法以 `double` 累加面积向量（防 float 溢出），与最大边长平方做相对比较；
- 重复顶点：`Dictionary<PositionKey,int>` 精确比较坐标（`-0` 归一化为 `0`，避免哈希不一致）；
- **问题条数上限**：同一问题代码最多逐条列出 `MaxIssuesPerCode = 100` 条，超出部分不逐条创建对象，统一合并为一条 `issue_limit_reached`（级别与首个超出问题相同，位置为首个未列出项，说明包含总数与省略数）。防止畸形/超大文件生成海量问题对象占用内存；解析阶段问题（已由解析器聚合）不计入该上限；
- 汇总说明：`OBJ 只读检测完成：错误 E，警告 W，提示 I；顶点…，纹理坐标…，法线…，面…，层级节点…，材质…。`（计数为最终 `Issues` 列表中各级别条数）。

---

## 4. 修改文件清单

### 新增

| 文件 | 说明 |
|---|---|
| `Assets/Scripts/Model/ObjSemanticInspector.cs` | 只读语义检测器与问题收集上限实现（internal，纯 C#，无 UnityEngine/第三方依赖） |
| `Docs/10_第四阶段_S2_OBJ只读检测增强说明.md` | 本文档 |
| `Docs/screenshots/phase4-s2-inspect/` | 检测自测结果、35 项 UI 回归结果、Player 日志、夹具哈希清单 |
| 工程外：`testdata/phase3/readers/obj-inspect/`（13 个真实 OBJ 夹具 + 哈希清单）、生成脚本 `.workbuddy/ui_verify/make_obj_inspect_fixtures.py` | 真实文件测试夹具（不纳入仓库） |

### 修改

| 文件 | 修改内容 |
|---|---|
| `Assets/Scripts/Model/ModelInspectionReport.cs` | `Unsupported(...)` 增加可选 `issueCode` / `location` 参数（默认行为不变，保留原有代码回退规则） |
| `Assets/Scripts/Model/ObjModelCodec.cs` | `Inspect()` 在解析成功后调用 `ObjSemanticInspector.BuildReport`；解析失败/异常路径补充具体问题代码与位置；`LineError` 携带问题代码/位置；数值错误→`invalid_float`、索引错误→`invalid_index`、角点格式错误→`invalid_face` |
| `Assets/Editor/ReaderSelfTest.cs` | 新增 `TestObjSemanticInspect`（29 项断言）与 `HasIssue` / `IssueMessageContains` / `ObjInspectFixture` 辅助；原 514 项断言保留未改 |
| `Docs/09_第四阶段_S2_OBJ写入与读写往返说明.md` | 顶部增加后续步骤文档指引 |

### 未修改

`ModelDocument`、`ModelGeometry`、`ModelNode`、`ModelMaterial`、`ModelTexture`、`ModelCapabilities`、`ModelReadResult`、`ModelWriteResult`、`ModelWriteOptions`、`ModelCodecRegistry`、`ObjModelCodec` 的 `Read/Write` 行为、`AssetImportService`、`AssetItem`、S0 门禁、UI 与页面控制器、UXML/USS、`Main.unity`、`Packages/manifest.json`、原有测试夹具与既有验收截图。

---

## 5. 测试结果

### 5.1 真实 OBJ 检测夹具（13 个，工程外 `testdata\phase3\readers\obj-inspect\`）

| 夹具 | 覆盖目标 |
|---|---|
| `inspect_clean.obj` | 法线/UV/材质/对象分组齐全且全部使用；期望 0 错误 0 警告、仅 `mtl_not_parsed` Info、`IsClean` |
| `inspect_missing_attributes.obj` | 整体缺少 `vn/vt`；期望 2 条 Warning、0 Error |
| `inspect_degenerate_faces.obj` | 重复索引面 + 共线零面积面 + 正常面；期望 `degenerate_face`（面 #0）与 `zero_area_face`（面 #1） |
| `inspect_duplicate_vertex.obj` | 两个顶点坐标相同且都被面引用；期望 `duplicate_vertex`（顶点 #3，指向 #0） |
| `inspect_zero_normal.obj` | `vn 0 0 0`；期望 `zero_normal`（法线 #0） |
| `inspect_extreme_coordinate.obj` | `v 1e16 0 0`（有限但超阈值）；期望 `extreme_coordinate`（顶点 #0） |
| `inspect_unused_data.obj` | 未使用顶点/纹理坐标/法线/材质各 1；期望 4 条 Info + `mtl_not_parsed`，`IsClean=true` |
| `inspect_material_no_mtllib.obj` | `usemtl` 无 `mtllib`；期望 `materials_without_mtllib` |
| `inspect_material_face_mix.obj` | `usemtl` 之前的面无材质；期望 `face_without_material`，且已用材质不误报未使用 |
| `inspect_mtllib_unused.obj` | `mtllib` 无 `usemtl`；期望 `mtllib_without_materials` |
| `inspect_nodes.obj` | Root/Sub 有面不误报、Empty 空节点、同级重名 Dup；期望 `empty_node`（节点 #2）与 `duplicate_node_name`（节点 #4） |
| `inspect_face_without_node.obj` | `o` 之前的面无归属；期望 `face_without_node`（面 #0） |
| `inspect_no_faces.obj` | 仅有顶点/属性；期望 `no_faces`，不刷 `unused_*`/`missing_*` |

另复用既有畸形夹具验证 Inspect 致命错误的代码与行号：`obj_invalid_index_out_of_range.obj`、`obj_invalid_index_zero.obj`、`obj_invalid_negative_index.obj`、`obj_invalid_missing_uv_target.obj`、`obj_invalid_nan.obj`、`obj_invalid_infinity.obj`、`obj_invalid_number_format.obj`、`obj_truncated_face.obj`、`obj_invalid_face_too_few.obj`、`obj_invalid_missing_component.obj`、`obj_empty.obj`、`obj_not_exist.obj`、空白路径。

### 5.2 全量自动化自测

命令：Unity 6000.3.31f1 批处理执行 `AssetRepairTool.EditorTools.ReaderSelfTest.Run`。

结果：**`passed=543, failed=0, failures=[], logEntries=113`**。原有 514 项全部保留通过，新增 **29 项** OBJ 检测断言（全部基于真实 OBJ 夹具或自测临时生成的真实 OBJ 文件，无测试桩）：

- 干净模型 0 错误/0 警告/1 Info/`IsClean`，且 `Read` 报告保持解析阶段契约；
- 缺失 `vn/vt` 为 Warning 而非 Error；缺属性不影响 `Read` 报告；
- 退化面（重复索引）、零面积面、重复顶点、零法线、超大坐标的代码/级别/位置/说明；
- 未使用顶点/UV/法线/材质 + `mtl_not_parsed` 共 5 条 Info 且 `IsClean`；材质一致性（`materials_without_mtllib`、`face_without_material`、`mtllib_without_materials`、不误报 `unused_material`）；节点一致性（空节点、父对象不误报、同级重名、`face_without_node`）；
- 无面模型 `no_faces` Warning，不重复刷未使用/缺失问题；
- 致命解析错误的问题代码与精确行号：`invalid_index`（line 3/4）、`invalid_float`（NaN/Infinity/非数字，line 1）、`invalid_face`（line 8）、`invalid_format`（line 1/3）、`empty_file`、`file_not_found`、`invalid_path`；
- 报告上限：临时生成 105 个未使用顶点的 OBJ，`unused_vertex` 列出 100 条 + 1 条 `issue_limit_reached`（位置 `顶点 #103`，说明含“共 105 个 / 另有 5 个”）。

### 5.3 编译与 Windows x64 构建

| 验证项 | 结果 |
|---|---|
| Unity 编译 | **0 error / 0 warning** |
| Windows x64 构建 | 退出码 0，`Build Finished, Result: Success.`，0 错误（22.3 秒） |
| 构建大小 | **90,893,503 字节**（S2 第二步：90,883,775 → **+9,728 字节**） |

### 5.4 原有 35 项独立构建界面回归

- 脚本：`verify_s2_inspect_regression.py`（由既有 35 项脚本复制，仅调整输出目录并关闭 PyAutoGUI 安全保护）；
- 结果：退出码 **0**，`ALL_CHECKS_PASSED 35`，`ui-checks.json` **35 项全部通过、0 失败**，20 张截图输出到 `screenshots\phase4-s2-inspect-reg\`；
- Player 日志：`inspect-regression-player-1600x900.log`（2324 字节）`[ImagePreview] loaded=4 / released=4`，仅 1 条预期内解码失败警告（`img_png_header_only_100x80.png`），无 `Exception` / `NullReference` / `MissingReference`；`inspect-regression-player-1920x1080.log`（1710 字节）无异常与警告。

### 5.5 夹具与受保护工程

- 45 个原始夹具、8 个 WAV 边界夹具、18 个 OBJ 夹具、13 个新增检测夹具 SHA-256 前后完全一致（检测只读，未修改任何测试文件）；
- `AssetRepairTool` 与 `AssetRepairTool-MCP-Test` 的 `Smoke.unity` 仍为 `95e9a7f4e273c825…`；
- 无残留测试进程。

证据归档：`Docs/screenshots/phase4-s2-inspect/`（`reader-selftest-s2-inspect.json`、`inspect-regression-ui-checks.json`、两份 Player 日志、`obj-inspect-fixtures.sha256.txt`）。

---

## 6. 未纳入本步骤的内容

- 不实现自动修复（缺失法线/UV、重复顶点、零面积面等只报告不修改）；
- 不接入 UI / 导入流程 / S0 门禁 / 任务日志；
- 不改变 `ObjModelCodec.Write` 的任何校验、导出与覆盖策略；
- 不解析 MTL 内容（因此无法验证 `usemtl` 是否在 MTL 中有对应 `newmtl`，也无法检查纹理引用）；
- 不引入任何第三方依赖或模型数据模型扩展。

---

## 7. 已知限制

1. **缺失属性仅模型级检测**：同一文件中部分面缺法线/UV（如 `obj_basic.obj` 的 `f 1 2 3`）不会逐面告警；既有合法混合写法保持 `IsClean`。若后续需要逐面精确定位，需要为 `ModelFace` 增加源行号/缺失标记（涉及数据结构扩展，应在 S3 修复流程中评估）。
2. **语义问题无源行号**：位置使用 0 基文档下标/名称（如 `面 #0`、`顶点 #3`、`材质 #0「name」`）；仅致命解析错误提供 `line N`。这是不扩展数据模型的直接结果，文档中已明确。
3. **重复顶点按精确坐标**：不识别近重复（容差）顶点；浮点坐标仅归一化 `-0`/`0`。`zero_area_face` 使用相对 Newell 阈值，超大坐标导致的极端细长（sliver）三角形可能同时被判定为零面积/退化，属于合理告警。
4. **`extreme_coordinate` 为启发式阈值**：绝对值 > `1e15` 才提示 Warning；介于常见范围与阈值之间的异常值不告警。
5. **MTL/纹理未解析**：`materials_without_mtllib` / `mtllib_without_materials` 只能检查指令是否成对出现，不能确认 MTL 文件是否存在、`newmtl` 是否匹配或贴图文件是否可用；`mtl_not_parsed` Info 保留提示。
6. **报告条数上限**：同一问题代码最多逐条列出 100 条，超出合并为 `issue_limit_reached`（总数与首个被省略位置在说明与位置中给出）；解析阶段的聚合警告不受此上限影响。
7. **`Read` 报告不含语义检测问题**：完整检测请调用 `Inspect`；`Read` 报告保持 S2 第一/二步的解析阶段契约，以保持既有 514 项测试与调用方兼容。
8. **`empty_node` / `duplicate_node_name` 为 Info**：OBJ 对节点唯一性无强制要求，重名可能导致引用歧义但不阻止使用；仅作提示。
