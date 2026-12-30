# 第四阶段 S3（第二步）：OBJ 自动修复规则内核与底层测试

> 工程：`D:\develop\Projects\AssetRepairTool-Dev`  
> Unity：`6000.3.31f1`，Windows x64（Mono）  
> 基线提交：`cf89159`（S2 第四步：OBJ 检测报告 UI 集成）  
> 日期：2026-12-30

---

## 1. 步骤范围与约束

本步骤只实现**纯内存修复规则内核、公共辅助类、测试夹具与底层测试**：

- 实现 `IModelRepairRule`、`ModelRepairRuleResult`、`ModelRepairContext`、`ObjIndexRemapHelper`、`UnusedVertexRepairRule`、`UnusedTexCoordRepairRule`、`UnusedNormalRepairRule`；
- 未实现 `ModelRepairService` / `ModelRepairPreview` / `ModelRepairResult` / `ModelRepairRuleRegistry`；
- 未修改 `ModelPage.uxml`、`Modules.uss`、`ModelPageController`、`MainViewController`、OBJ 解析器、OBJ 写入器、`ObjSemanticInspector` 与既有检测规则；
- 未实现文件写入、UI、保存路径对话框，未引入第三方依赖，未修改既有 634 项断言。

## 2. 文件清单

### 新增（`Assets/Scripts/Model/Repair/`）

| 文件 | 说明 |
|---|---|
| `IModelRepairRule.cs` | 修复规则统一接口：`RuleId / DisplayName / TargetIssueCodes / Apply(ModelRepairContext)`；约定纯内存、不修改输入、成功返回深拷贝新文档、失败返回失败结果且不返回文档 |
| `ModelRepairContext.cs` | 规则执行上下文，仅携带待修复 `ModelDocument`（可为 null，由规则明确失败） |
| `ModelRepairRuleResult.cs` | 单条规则结果：`RuleId / Success / Document / RemovedCount / Message / HasChanges`；成功必须带深拷贝文档、失败 `Document=null`、`RemovedCount=0` |
| `ObjIndexRemapHelper.cs` | 公共辅助：文档契约整篇校验、完整深拷贝、使用情况统计、索引映射、面重建；三条规则共用 |
| `UnusedVertexRepairRule.cs` | 未使用顶点规则（`remove_unused_vertices`，目标 `unused_vertex`） |
| `UnusedTexCoordRepairRule.cs` | 未使用 UV 规则（`remove_unused_texcoords`，目标 `unused_texcoord`） |
| `UnusedNormalRepairRule.cs` | 未使用法线规则（`remove_unused_normals`，目标 `unused_normal`） |

### 修改

| 文件 | 修改内容 |
|---|---|
| `Assets/Editor/ReaderSelfTest.cs` | 新增 `TestObjRepairRules()`、`TestObjRepairRuleEdgeCases()`、规则/夹具/快照/隔离/富文档辅助方法，Run() 增加两处调用；原有 634 项断言未改 |

### 工程外新增（不纳入仓库）

- `testdata/phase3/readers/repair/`：14 个真实 OBJ 修复测试夹具 + `hashes-before-s3-step2.json`；
- `.workbuddy/ui_verify/make_repair_fixtures.py`：夹具生成脚本；
- 证据归档 `Docs/screenshots/phase4-s3-step2/`。

## 3. 规则实现

### 3.1 公共流程（`ObjIndexRemapHelper`）

1. **整篇文档校验**（失败立即返回 `Failed`，不返回任何文档、不修改源文档）：
   - `document == null` 或 `Meshes.Count == 0` 明确失败；网格/面/节点/材质/纹理为 null 失败；
   - 层级节点 `ParentIndex`、`MeshIndex` 范围；材质 `DiffuseTextureIndex` 范围；
   - 每个面：顶点索引数量 ≥3 且全部 `[0, PosCount)`；UV/法线数组为空或长度等于顶点数，非空时每个值 `-1` 或缺省均允许、`<-1` 或 `>= Count` 失败；材质索引 `[-1, Materials.Count)`；节点索引 `[-1, Hierarchy.Count)`；
   - 任一属性非法时整篇文档失败（其他规则也不会部分修复）。
2. **统计使用情况**：按网格独立扫描全部面；顶点统计 `PositionIndices`；UV/法线仅统计 `>=0` 的索引，`-1` 不参与映射；`Faces.Count == 0` 的网格不做任何删除（与检测器仅报 `no_faces`、不报 `unused_*` 的语义一致）。
3. **生成映射**：全部未使用项删除，剩余项按原始顺序保留并分配连续新下标；`旧→新` 映射完整；删除数为精确统计值。
4. **深拷贝**：新建 `ModelDocument`（保留 `SourceFormat / Capabilities / SourcePath`），逐项复制并重建所有可变集合与对象：`Hierarchy`（每节点新建）、`Meshes`（每网格新建，Positions/TexCoords/Normals 值列表复制，`Faces` 每面新建且数组克隆）、`Materials`（新建，保留名称/漫反射颜色/纹理索引）、`Textures`（新建，保留名称/路径/嵌入标记）、`MaterialLibraryReferences`、`Warnings`。即使删除数为 0 也返回完整深拷贝，不共享任何可变集合/对象/非空数组。
5. **重映射**：仅替换目标属性列表；重建面时保留面顺序、角点数量/顺序、`MaterialIndex`、`NodeIndex`；`-1` 原样保留；空数组保持为空；若目标属性被全部删除，将对应面数组规范化为空数组（保留缺失属性语义），不生成任何缺失属性数据。

### 3.2 三条规则

| 规则 | 删除对象 | 重映射字段 | 特殊处理 |
|---|---|---|---|
| 未使用顶点 | 未被任何面 `PositionIndices` 引用的顶点 | `ModelFace.PositionIndices`（全部非负） | 不改变坐标值、面/角点数量与顺序 |
| 未使用 UV | 未被任何面 `TexCoordIndices` 中 `>=0` 值引用的 UV | `ModelFace.TexCoordIndices` | `-1` 保留；空数组保持空；全部删除时规范化为空数组；不生成 UV |
| 未使用法线 | 未被任何面 `NormalIndices` 中 `>=0` 值引用的法线 | `ModelFace.NormalIndices` | 同 UV；不生成法线 |

多网格：按网格本地索引独立统计/重映射，网格间互不串用；材质/节点为文档级索引，保持不变。三条规则相互独立，执行顺序不影响最终语义（默认顺序顶点→UV→法线）。

## 4. 测试夹具（14 个，`testdata/phase3/readers/repair/`）

| 夹具 | 覆盖目标 |
|---|---|
| `repair_unused_vertex.obj` | 未使用顶点在开头/中间/末尾；UV/法线全引用 |
| `repair_unused_texcoord.obj` | 未使用 UV 在开头/中间/末尾 |
| `repair_unused_normal.obj` | 未使用法线在开头/中间/末尾 |
| `repair_all_three_polygons.obj` | 三种未使用数据 + 三角形/四边形/五边形 + 混合面属性（纯 v、v/vt、v//vn、v/vt/vn）+ 多节点 `o/g` + 多材质 `usemtl/mtllib` + 多面共享顶点/UV/法线 |
| `repair_negative_indices.obj` | 负索引解析为 0 基下标后的重映射（末尾各 1 个未使用） |
| `repair_all_texcoords_unused.obj` | 全部 UV 未使用（删光并规范化空数组） |
| `repair_all_normals_unused.obj` | 全部法线未使用（删光并规范化空数组） |
| `repair_mixed_missing_optional.obj` | 部分角点缺失 UV/法线的 `-1`、混合面属性、未使用 UV/法线 |
| `repair_no_unused.obj` | 全部数据被引用，无可删除项 |
| `repair_no_faces.obj` | 无面模型，规则不删除任何数据 |
| `repair_comment_only.obj` | 仅注释的空网格文档 |
| `repair_materials_unused.obj` | 含未使用材质 + 未使用顶点（保持材质顺序与面材质引用） |
| `repair_material_reset.obj` | 材质面后空 `usemtl`（规则保留 `MaterialIndex=0/-1`；写入器限制留给后续服务层） |
| `repair_large_unused.obj` | 超过 100 个未使用顶点/UV/法线（各 105 个），验证精确删除数不受检测报告 100 条上限影响 |

## 5. 测试结果

命令：Unity 6000.3.31f1 批处理执行 `AssetRepairTool.EditorTools.ReaderSelfTest.Run`。

结果：**`passed=731, failed=0, failures=[], logEntries=113`**：

- 原有 **634 项全部保留通过**（断言零修改）；
- 新增 **97 项**（`TestObjRepairRules()` 与 `TestObjRepairRuleEdgeCases()` 及其辅助断言），覆盖：
  - 三条规则元数据（RuleId/名称/目标问题代码）；
  - 未使用顶点/UV/法线分别在数组开头/中间/末尾的删除数量、坐标/UV/法线数值与相对顺序、面/角点顺序、材质/节点/网格名保持；
  - 三种规则同时执行（多边形/混合面属性/多节点/多材质/共享索引）、重复执行幂等、执行顺序无关（法线→UV→顶点、UV→法线→顶点均与默认顺序语义一致）；
  - 某条规则删除数为 0 时不影响其他规则结果；
  - 负索引夹具、全部 UV/法线未使用、部分角点 `-1` 与空数组混合保留、无可删除项、无面模型、空网格；
  - 多网格富文档（2 网格、3 节点、2 材质、2 纹理、能力声明、源路径、`mtllib`、警告）：各规则独立与组合正确、字段完整保留；
  - 源文档不可变：每条规则执行前后完整快照（顶点/UV/法线/面全部索引/材质/节点/层级/纹理/能力/源路径/警告）逐项一致；返回文档与源文档不共享任何集合/节点/材质/纹理/面/非空数组引用；修改返回文档内部集合与数组后源文档仍不变；
  - 非法/越界索引与非法引用（顶点/UV/法线越界与 `<-1`、材质/节点/父节点越界、null 面、空上下文、null 文档、无网格空文档）全部明确失败且不返回部分修复文档、源文档不变；
  - 精确数量：`repair_large_unused.obj` 检测报告每类仅列 100 条并合并 `issue_limit_reached`，三条规则实际删除数量均为 105。

### 编译

Unity 编译：**0 error / 0 warning**。

### 夹具与受保护工程

- 原有 42 个基线夹具、8 个 WAV 边界夹具、18 个 OBJ 夹具、13 个 OBJ 检测夹具、新增 14 个修复夹具 SHA-256 全部与基线一致（0 变更）；
- `AssetRepairTool` 与 `AssetRepairTool-MCP-Test` 的 `Smoke.unity` 均仍为 `95e9a7f4e273c825c379fe0edf3d2f2296cb3549b5e1332d2113e9564f2220fb`。

## 6. 已知限制与未完成事项

- 本步骤只提供纯内存规则内核，不写文件、不做修复后重新检测/对比、不提供预览与执行编排（`ModelRepairService/Preview/Result/Registry` 留给第三步）；
- 规则仅支持三批未使用数据清理；其余检测问题（退化面、零面积面、重复顶点、缺失属性补全、零法线、超大坐标、未使用材质、节点/材质一致性、MTL/纹理等）不在本步骤实现；
- 规则对整篇文档做严格契约校验，任一属性索引非法都会使所有规则失败（不部分修复）；
- 无面网格不执行任何删除（与检测器语义一致）；无网格文档明确失败；
- 空数组使用 `Array.Empty<int>()` 单例，属于不可变共享（不视为共享可变集合）；
- 规则不解析 MTL、不校验写入器可写出性；后续服务层在写入前后使用现有 `ObjModelCodec.Write` 与重新读取/检测完成闭环。
