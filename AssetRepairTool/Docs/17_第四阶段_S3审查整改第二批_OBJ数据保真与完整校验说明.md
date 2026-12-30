# 第四阶段 S3 审查整改第二批：OBJ 数据保真与完整校验说明

## 一、范围与基线

- 基线：`main` / `f242cb8`（第一批整改），工作区干净。
- 本批处理：**P2-05（未建模 OBJ 特性导致的数据丢失）、P3-02（完整数据比较遗漏字段）、P3-03（报告白名单与 100 条截断）、P3-04（根级 g 导出语义变化）**。
- 约束遵守：未扩展 `ModelDocument/ModelMesh/ModelFace/ModelMaterial/ModelTexture`；未引入第三方依赖；未改动第一批事务/身份校验/快照核心流程（仅在 `ModelSourceSnapshot` 追加只读查询方法 `TryGetSnapshotPath`，供保真校验从同一快照读取源 MTL）；未改动三条修复规则、`ObjIndexRemapHelper`、`ModelRepairRuleRegistry`、UI UXML/USS/Controller/Flow；未进入第三批。

## 二、修改与新增文件

**修改**
- `Assets/Scripts/Model/ObjModelCodec.cs`（解析器告警分类，不改解析数学）：
  - `s` 指令：`s off` / `s 0` → Info `normalized_smoothing_off`（安全规范化）；`s 1` / 其他数值 / `s on` / 缺参数 → Warning `unsupported_smoothing`（阻断）；
  - `l` → Warning `unsupported_line_element`（阻断）；`p` → Warning `unsupported_point_element`（阻断）；
  - `v` 额外分量：第 4 分量 `w == 1` → Info `normalized_vertex_w`（安全规范化）；`w != 1` 或无法解析为有限数值 → Warning `unsupported_vertex_w`（阻断）；5 个及以上分量（顶点颜色/扩展）→ Warning `unsupported_vertex_color`（阻断）；
  - `vt` 单分量 → Warning `partial_component`（安全规范化，v 缺省 0）；`vt` >2 分量与 `vn` >3 分量 → Warning `unsupported_component`（阻断）；
  - `g` 一行多个名称 → Warning `multiple_group_names`（阻断）；无前置 `o` 的根级 `g` → Warning `root_group_promoted_to_object`（阻断）；
  - 其余未识别指令保持 Warning `unsupported_directive`（阻断）；空的 `o/g/mtllib/usemtl` 参数保持 Warning `empty_directive_argument`（安全规范化）。
- `Assets/Scripts/Model/ModelInspectionReport.cs`：新增 `TotalIssueCount`（实际总数）、`ListedIssueCount`（展示条数，含截断提示）、`TruncatedIssueCount`（被截断条数）、`GetTotalIssueCount(code)`、`ActualCodeCounts`，以及 `CreateWithTotals(...)`（校验实际计数不小于展示条数）。
- `Assets/Scripts/Model/ObjSemanticInspector.cs`：`IssueCollector` 统计解析阶段既有问题与语义问题的真实每代码总数，报告通过 `CreateWithTotals` 输出真实计数。
- `Assets/Scripts/Services/ModelRepairStatus.cs`：新增 `FidelityLoss = 16`（存在无法无损保留的数据）。
- `Assets/Scripts/Modules/ModelRepairPresenter.cs`：`StatusDisplayName` 增加 `FidelityLoss → "存在无法无损保留的数据"`。
- `Assets/Scripts/Services/ModelSourceSnapshot.cs`：新增 `TryGetSnapshotPath(originalPath, out snapshotPath)`（只读查询）。
- `Assets/Scripts/Services/ModelRepairService.cs`：
  - 新增 `CheckObjFidelity`：扫描解析报告，命中任一保真阻断代码即返回 `FidelityLoss`（列出代码与具体原因，最多 8 条），安全规范化代码作为非阻断提示；
  - 新增 `ApplyMaterialLibraryFidelity`：对实际存在的源 MTL 严格使用最小 MTL 读取器；不支持指令/格式错误、多 MTL 同材质 Kd 冲突、MTL 额外材质、OBJ 材质缺失定义均 `FidelityLoss` 阻断；仅 `newmtl/Kd` 且材质集合一致时把源 `Kd` 合并入工作文档材质，使输出 MTL 精确保留源数值；
  - `Execute` 校验顺序调整：先校验输出 MTL（得到实际 `Kd` 映射），再用该映射参与 `CompareRepairedDocuments` 的材质颜色比较（OBJ 解析器不读 MTL，重读文档材质颜色为默认值，真实颜色以 MTL 为准）；
  - `CompareRepairedDocuments` 补全：材质 `DiffuseColor`、`DiffuseTextureIndex`、`Textures` 明细（名称/路径/嵌入）、节点 `MeshIndex`（期望 `>=0` 严格一致，期望 `-1` 允许 `-1/0`）；新增公开入口 `CompareDocumentsForVerification` 供测试复用；
  - `CompareRepairReports` 改为基于真实问题总数：目标代码清零按 `GetTotalIssueCount`；所有代码并集按真实总数比较，禁止增加；取消 `materials_without_mtllib/mtllib_without_materials/mtl_not_parsed` 的无条件白名单，仅保留：`missing_texcoords/missing_normals`（修复后确实无该类属性时）、`mtl_not_parsed`（含材质且新增不超过 1 条时）；
  - `AppendRepairWarnings`：始终提示安全规范化范围，附加保真/源材质库保留提示；更新 MTL 规范化提示文案（不再宣称“源 MTL 内容不会保留”）。
- `Assets/Editor/ReaderSelfTest.cs`：新增第二批测试；按行为变更更新既有断言（见第五节）。

**新增（工程外）**
- `testdata/phase3/readers/fidelity/`：16 个真实 OBJ 夹具 + `hashes-before-s3-batch2.json`（生成脚本 `.workbuddy/ui_verify/make_fidelity_fixtures.py`）。
- 工程外 UI 回归脚本副本 `verify_s3_batch2_reg.py`、`verify_s3_batch2_35reg.py`。

**文档与证据**
- `Docs/screenshots/phase4-s3-batch2/`（测试 JSON、UI 回归 JSON/log、Player 日志、构建摘要、夹具哈希校验、关键截图）。

## 三、保真分类（P2-05 / P3-04）

| 类别 | 内容 | 处理 |
|---|---|---|
| 安全规范化（允许） | 注释、空行、空白、大小写、原始浮点文本、正负索引写法、换行风格；`s off` / `s 0`；`v x y z 1`（单位 w）；`vt` 单分量（v 按约定为 0）；空的 `o/g/mtllib/usemtl` 参数；`mtllib` 引用但文件不存在（输出由写入器重新生成最小 MTL）；源 MTL 仅 `newmtl/Kd` 且材质集合与 OBJ 一致（含定义顺序不同，按名称匹配合并 Kd） | 允许修复；预览 `Warnings` 明确列出规范化项 |
| 必须阻断（无法保留） | 顶点颜色/`v` 超过 4 分量；非单位 `w` 或无法解析的 w；`vt` >2 分量；`vn` >3 分量；`s 1`/其他平滑组启用；`l`；`p`；未识别指令；`g` 一行多个名称；根级 `g`（会被写成 `o`）；源 MTL 含 `map_Kd`/`Ks`/`Ka`/`Ns`/`d`/`illum` 等不支持指令或格式错误；源 MTL 含 OBJ 未引用额外材质；OBJ 材质在源 MTL 中缺失定义；多 MTL 对同一材质 Kd 冲突；纹理引用（第一批已硬拒绝） | 预览阶段返回 `FidelityLoss` 并展示具体代码与原因；执行同样阻断且不写任何文件 |
| 保守阻断 | 无法可靠判断是否等价的输入（如 `s` 缺参数、`v` 第 4 分量非数值、5 分量等） | 一律归入阻断，不放宽 |

**重要说明**：源 MTL 保真不能只靠“输出 MTL 通过 newmtl/Kd 校验”。本批对实际存在的源 MTL 做严格子集解析与材质集合一致校验，并把源 `Kd` 合并入输出，保证输出 MTL 的材质名称与 Kd 与源一致；任何超出子集的内容在预览阶段阻断。

## 四、报告真实计数（P3-03）

- 报告同时保留：
  - `ListedIssueCount` / `Issues`：展示条数（按代码每类最多 100 条 + `issue_limit_reached` 提示条目）；
  - `TotalIssueCount` / `ActualCodeCounts`：实际总条数与每代码真实总数；
  - `TruncatedIssueCount`：被截断未逐条列出的条数。
- 修复后校验：目标问题必须按真实总数清零；所有代码按真实总数比较，修复后出现任意代码总数增加即失败（白名单仅保留有明确文档理由的 `missing_texcoords`/`missing_normals` 与 `mtl_not_parsed` 例外，且附带条件）。
- 旧行为对照（已测试证明）：目标代码展示 0 条但真实总数 5 → 旧逻辑会误判成功，新逻辑失败；`duplicate_vertex` 展示 100 vs 100 但真实总数 150→160 → 旧逻辑漏检，新逻辑失败；`materials_without_mtllib` 新增不再被无条件放行。

## 五、行为变更与旧测试调整说明

1. `S2: 未知指令…`（`obj_unknown_directives.obj`）：旧断言要求 `s 1`、`s off`、`vp`、`l`、`custom_directive` 聚合为 4 条 `unsupported_directive`。按 P2-05 分类要求，现分为：`unsupported_smoothing`（s 1）、`normalized_smoothing_off`（s off，Info）、`unsupported_directive`×2（vp、custom_directive）、`unsupported_line_element`（l）；Warning 总数仍为 4，新增 1 条 Info。断言已更新为新分类预期，未删除/弱化。
2. `S2: 额外分量…`（`obj_unsupported_extras.obj`）：旧断言期望 `v ... 1` 与顶点颜色合并为一条“v 指令包含超过 3 个分量”警告。现拆分为 `normalized_vertex_w`（Info，w=1 安全规范化）与 `unsupported_vertex_color`（Warning，≥5 分量）；Warning 总数仍为 4，新增 1 条 Info。断言已更新。
3. `TestModelRepairService` 首个成功用例的源 MTL 准备：原先写入仅含 `newmtl original` 的 MTL（OBJ 实际使用 `mat_a`/`mat_b`），在新保真规则下属“额外材质 + 缺失定义”会被阻断。测试数据改为与 OBJ 材质一致的 `mat_a`/`mat_b` MTL（断言未改）；同时新增“额外材质阻断”“缺失定义阻断”等独立测试覆盖旧场景的新正确行为。
4. 安全规范化 `vt` 单分量（`partial_component`）保留 Warning 级别以兼容既有报告口径，但归类为允许不阻断；由真实夹具测试证明输出 `vt u 0` 语义等价。

## 六、测试与验收结果

- **Unity 编译**：0 error / 0 warning。
- **自动化自测**：**1151 passed / 0 failed / 113 logEntries**。
  - 第一批基线 1022 项全部保留通过（其中 3 项按上述行为变更更新预期，理由见第五节；其余 1019 项原断言未改）。
  - 净增 **129 项**断言，新增覆盖：
    - 10 类阻断夹具（顶点颜色、非单位 w、vt/vn 多余分量、s 1、l、p、未知指令、一行多组名、根级 g）：解析器保真代码 + 预览 `FidelityLoss` + 执行阻断 + 不生成文件 + 源文件不变 + 错误日志；
    - 6 类安全规范化夹具（w=1、vt 单分量、s off、s 0、综合安全规范化、空 g）：规范化标记、预览允许与提示、执行成功、目标问题消除、几何/UV/索引语义一致、源文件不变；
    - 根级 g 专项：确认内部映射为根节点且预览阻断说明“写出时变为 o 指令”；
    - 源 MTL：6 种不支持指令（map_Kd/Ks/Ka/Ns/d/illum）、额外材质、缺失定义、多 MTL Kd 冲突阻断；有效 newmtl/Kd（含定义顺序不同）按名称合并并精确保留源 Kd，源 OBJ/源 MTL 不变；
    - 完整数据比较 `CompareDocumentsForVerification`：网格数、顶点/UV/法线、面顶点/UV/法线索引（含 -1）、MaterialIndex、NodeIndex、节点名称/父子/MeshIndex、材质名称/颜色/纹理索引、纹理数量与名称/路径/嵌入明细；以及服务层 MeshIndex 不一致 → `VerificationFailed` 并清理；
    - 报告真实计数：`CreateWithTotals` 总数/展示/截断区分、非法计数拒绝、大批量夹具 100 展示/105 真实、截断隐藏目标（展示 0/真实 5）失败、展示相同但真实 150→160 增长检出、白名单收紧（`materials_without_mtllib` 新增失败）、Presenter `FidelityLoss` 名称。
- **Windows x64 构建**：成功，0 错误，大小 **91,104,335 字节**（上一版 91,094,095，+10,240）。
- **真实鼠标 UI 回归**：`verify_s3_batch2_reg.py`（1280×720/1600×900/1920×1080 + 1600 额外场景）**224/224 通过**（46 张截图）；`verify_s3_batch2_35reg.py` **35/35 通过**。
- **Player 日志**：4 份新回归日志 + 2 份旧回归日志无 `Exception`/`NullReferenceException`/`MissingReferenceException`；无残留 `AssetRepairTool` 进程；无残留快照目录。
- **测试夹具 SHA-256**：42 原始 + 8 WAV + 18 OBJ + 13 OBJ 检测 + 14 修复 + 16 新保真夹具全部与基线一致，0 变更。
- **受保护工程**：两个 `Smoke.unity` 仍为 `95e9a7f4e273c825c379fe0edf3d2f2296cb3549b5e1332d2113e9564f2220fb`。
- **证据**：`Docs/screenshots/phase4-s3-batch2/`。

## 七、已知限制与后续

- 当前仅支持可无损往返的 OBJ 网格子集；含平滑组、线/点元素、顶点颜色、非单位齐次坐标、多余分量、多组名、根级 g、非 newmtl/Kd 源 MTL 等输入会被明确阻断（`FidelityLoss`），不提供自动降级或特征保留。
- `s off`/`s 0`、`w=1`、单分量 `vt` 与注释/空行/负索引/浮点写法被视为安全规范化；`vt` 单分量保留 Warning 级别但允许修复。
- 无 `mtllib` 或 `mtllib` 指向不存在文件时，写入器会生成默认 Kd=0.8 的 MTL（无源 MTL 数据可丢失，列为规范化）。
- 大文件（≤64 MB）保真校验/快照仍为主线程同步执行。
- 后续待办：第三批 P2-01（重复点击已选素材行）与 P3-08（测试反射）；第四批 P3-05（解析警告上限/编码错误行号）与 P3-06（`IsZeroArea` 越界防御）。
