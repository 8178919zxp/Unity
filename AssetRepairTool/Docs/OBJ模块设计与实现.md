# OBJ 模块设计与实现

> OBJ 是本项目**唯一完成「解析 → 语义检测 → 自动修复 → 写后复验」全闭环并经过独立代码审查与四批整改**的模块（S3 结项）。本文由各阶段实现说明、独立审查与四批整改记录（历史阶段原稿，不随公开仓库发布）提炼合并，只保留仍有价值的设计、接口约定、整改结论与限制。

---

## 1. 模块定位与范围

目标：在「3D 模型处理」页对 OBJ 做**只读解析 + 只读语义检测 + 三条低风险自动修复**，修复另存为新文件，绝不改源文件。

已实现（已开发并验收）：

| 类别 | 内容 |
|---|---|
| 解析 | `ObjModelCodec` 只读解析 `v / vt / vn / f / o / g / mtllib / usemtl`；正负索引、四种面角点形式、多边形保序不三角化、严格 UTF-8（含 BOM/LF/CRLF）、资源上限、解析警告上限与真实/展示/截断计数、UTF-8 错误行号与 0 基字节偏移 |
| 语义检测 | `ObjSemanticInspector`：缺失法线/UV、无面、退化面、零面积面、重复顶点、零法线、超大坐标、未使用顶点/UV/法线/材质、无材质/无节点面、空节点、重复节点名、材质库/MTL 引用提示、非法材质/节点引用、`invalid_face_index` 防御；每代码最多展示 100 条并保留真实总数 |
| 修复规则 | `remove_unused_vertices`、`remove_unused_texcoords`、`remove_unused_normals` 三条 |
| 编排 | `ModelRepairRuleRegistry`、`ModelRepairService`（预览/执行）、`ModelRepairPreview`、`ModelRepairResult`、`ModelRepairStatus`（含 `FidelityLoss` 等 16 种状态） |
| 安全机制 | 源 OBJ + 实际引用 MTL 一致性快照（`ModelSourceSnapshot`）、源写前/写后 SHA-256 校验、事务提交/回滚（`ObjFileCommitTransaction`）、文件身份清理（长度 + SHA-256）、真实路径解析（`PathRealPathHelper`）、不覆盖已有文件、不写源目录/子目录 |
| MTL 校验 | `ObjMtlReader` 最小严格解析：仅支持 `newmtl` + `Kd`；修复后校验输出 OBJ 的 `mtllib` 唯一指向、MTL 存在/可解析、材质数量/名称/顺序/`Kd` 数值及 `usemtl` 对应 |
| 数据保真 | 无法无损保留的特性在预览阶段阻断为 `FidelityLoss`；允许的规范化（注释/空白/负索引写法/浮点文本等）必须明确告知 |
| UI | 3D 模型页检测报告卡片（结论、计数、筛选、虚拟化问题列表、详情）；自动修复卡片（三规则复选、输出路径、只读预览、确认执行、成功/失败/无需修复结果）；Windows 原生保存对话框（COM `IFileSaveDialog`） |
| 生命周期 | 报告按素材 ID + 快照绑定；修复预览重复点击幂等、快照变化/切换/删除/清空/重导失效、切模块复检、释放时退订事件 |
| 测试资产 | `Tests/TestData/Phase3/Readers/`：114 个夹具、8 份哈希基线、6 个相对路径生成脚本、`manifest.sha256.json`、`.gitattributes` 防行尾转换 |

明确不做（S3 范围外）：不自动补全缺失法线/UV；不修退化面/零面积面/重复顶点/零法线/超大坐标；不处理材质/节点一致性修复；不处理纹理；不解析或导出 FBX/GLB/DAE；不支持多网格/嵌套乱序节点；不做异步进度/取消；不原地写回。

## 2. 源码结构

| 位置 | 职责 |
|---|---|
| `Assets/Scripts/Model/ObjModelCodec.cs` | OBJ 只读解析 + 规范化写入（G9 精度 `InvariantCulture`）；OBJ 文件上限 64 MB |
| `Assets/Scripts/Model/ObjSemanticInspector.cs` | 语义检测规则与问题生成 |
| `Assets/Scripts/Model/Repair/` | 三条修复规则、规则注册表、结果与状态定义 |
| `Assets/Scripts/Model/ObjMtlReader.cs` | MTL 最小严格解析（`newmtl` + `Kd`）；MTL 上限 4 MB |
| `Assets/Scripts/Services/` | `ModelInspectionService`、`ModelRepairService`（预览/执行/事务/写后复验） |
| `Assets/Editor/` | `ReaderSelfTest` 及各模块自测（OBJ 部分为 `partial class` 分文件） |

## 3. 解析与检测要点

- **解析不丢信息**：保留顶点、UV、法线、面角点、节点/组、材质引用；写入器只支持能无损表达的子集，其余在预览阶段阻断。
- **严格 UTF-8**：非法字节给出所在行号与 0 基字节偏移，便于定位。
- **防御式检测**：`invalid_face_index` 等异常引用不会导致越界或崩溃；警告种类超过 1024 时合并溢出桶并保留真实总数。
- **问题分级**：语义问题按 Error / Warning / Info 与问题代码输出，界面可筛选；「真实计数」与「当前展示条数」分离，不虚报总数。

## 4. 三条自动修复规则

| 规则 ID | 显示名 | 触发问题 | 行为 |
|---|---|---|---|
| `remove_unused_vertices` | 删除未使用顶点 | `unused_vertex` | 移除未被任何面引用的顶点并重映射索引 |
| `remove_unused_texcoords` | 删除未使用 UV | `unused_texcoord` | 移除未被引用的 UV 并重映射 |
| `remove_unused_normals` | 删除未使用法线 | `unused_normal` | 移除未被引用的法线并重映射 |

规则约定：

- 规则是**纯内存文档变换**，不修改输入数组；应用前自行重新解析当前字节并校验前提；
- 规则只删除确实未被引用的记录，不改变几何与引用关系（删除后重映射保持引用等价）；
- 三条规则可单选或多选，按规则链顺序应用；不勾选任何规则时结果「无需修复」。

![OBJ 检测报告（路径字段已脱敏）](images/05-obj-inspection.png)

## 5. 预览、执行与写事务

1. **预览**（`BuildPreview`）：静默复检 → 重新检测 → 应用选中规则 → 预测写后检测 → 校验输出路径与保真性 → 生成预览；**不写文件、不写操作日志**。
2. **执行**（`Execute`）：重新生成可信预览并直接使用其结果（不重复应用规则）；执行过程中再次复检。
3. **写入**：先写临时文件 → 校验 → `ObjFileCommitTransaction` 原子提交到目标路径（不覆盖已有文件）；若引用 MTL，则同步写出配套 MTL 并校验一致；任一环节失败则回滚/清理本次输出并记录残留。
4. **写后复验**：重新读取输出 OBJ 与 MTL → 重新检测 → 数据一致性/MTL 校验 → 源 OBJ 与源 MTL 写前/写后 SHA-256 比对；通过后才报告成功，并给出实际删除的顶点/UV/法线数量。
5. **结果状态**：成功 / 失败 / 无需修复；失败按 `ModelRepairStatus` 给出原因（如预览失效、输出路径非法、写入失败、`FidelityLoss`、`WriterIncompatible` 等）。

![OBJ 自动修复预览（输出路径已脱敏）](images/06-obj-repair-preview.png)

## 6. 数据保真与 MTL

### 6.1 允许的规范化（非逐字节保留，需知悉）

输出 OBJ 会统一正索引、保留多边形角点数与顺序、浮点按 G9 规格化输出；源文件中的**注释、空行、空白、原始浮点文本、正负索引写法、原 `mtllib` 写法、源 MTL 注释/额外内容、网格名、源路径、纹理**不会保留。几何、索引、材质名称与 `Kd`、节点等按校验保留。该差异属文档化行为，不是静默丢失。

### 6.2 阻断而非降级

以下情况在预览阶段即阻断修复（`FidelityLoss` / `WriterIncompatible`），不写输出：

- 多网格、嵌套/乱序节点、根级组名、一行多组名；
- 顶点颜色、非单位 `w`、`vt`/`vn` 多余分量、`s` 平滑组（`s off`/`s 0` 之外）、`l`/`p` 图元、未知指令、重复/非法材质名、材质面后无材质面；
- 任何 `Textures.Count > 0` 或材质 `DiffuseTextureIndex >= 0` 的文档（即使直接构造）——纹理引用硬拒绝；
- MTL 含不支持指令、额外材质、缺失材质或多 `mtllib` 冲突；
- 有材质时输出基名含空白/`#` 等。

### 6.3 MTL 子集

`ObjMtlReader` 仅解析 `newmtl` 与 `Kd`（3 个有限浮点）。`map_*`、`Ka/Ks/Ke/Ns/Ni/d/Tr/illum`、PBR 扩展、注释/续行、重复定义等均不支持；要求源 MTL 只包含可无损校验的子集。

## 7. 审查与四批整改结论（由历史审查与整改记录提炼）

S3 首次交付后进行了独立代码审查，并按四批完成整改，每批都有对应回归测试与构建验证，整改完成后结项。保留真正有价值的结论如下：

| 批次 / 编号 | 问题 | 整改结论 |
|---|---|---|
| 整改一（文件完整性与事务安全） | 写入失败、部分写入或异常路径下的输出清理与回滚不充分 | 补齐事务提交/回滚、失败清理与残留记录、源与 MTL 快照校验，确保任何失败都不会留下半成品或改动源文件 |
| 整改二 P2-05 / P3-04（数据保真） | 归一化写回可能造成用户未感知的信息丢失 | 建立保真分类：无法无损保留一律预览阻断为 `FidelityLoss`；允许的规范化显式告知 |
| 整改二 P3-03（报告真实计数） | 报告计数可能等于截断展示数而非真实总数 | 报告区分真实计数与展示计数，界面显示真实总数并限制每代码展示条数 |
| 整改三 P2-01（重复选中幂等） | 重复点击/重复生成预览可能产生不一致或重复结果 | 预览绑定素材与快照，重复操作幂等；快照变化/切换/删除/清空/重导即失效并复检 |
| 整改三 P3-08（测试去反射） | 测试依赖反射访问内部成员，重构易碎 | 移除测试中的反射依赖，改为公开/可测接口断言 |
| 整改四 P3-05（解析诊断） | 警告数量与编码错误定位不足 | 警告上限 1024（溢出合并并保留真实数）；严格 UTF-8 报错给出行号与字节偏移 |
| 整改四 P3-06（几何索引防御） | 非法面索引等异常输入存在越界风险 | 增加 `invalid_face_index` 等防御与内存边界测试 |
| 前置任务（夹具可复现） | 测试夹具散落、依赖机器路径导致回归不可复现 | 114 个夹具归档到仓库 `Tests/TestData`，相对路径解析、哈希基线 `manifest.sha256.json`、`.gitattributes` 固定行尾；干净克隆可复现 |

测试规模演进（可核实部分）：S3 结项阶段 1239 项通过 / 0 失败（其中干净克隆完整验证 1210 项，后续新增 29 项），随后图片/音频/天空盒模块累计到 **1353 项通过 / 0 失败**（最终日志见 [测试与验收报告](测试与验收报告.md)）。界面侧另记录 224 项真实鼠标回归与 35 项既有界面回归，脚本位于仓库外、未公开。

## 8. 已知限制

1. **OBJ 写入范围**：仅单网格、`v/vt/vn/f/o/g/usemtl/mtllib` 可无损表达的子集；写出统一正索引、保序、`InvariantCulture` G9；其余结构阻断。
2. **MTL 子集**：仅 `newmtl` + `Kd`；纹理与扩展属性不支持。
3. **非字节级保留**：见 §6.1，属规范化行为。
4. **其他格式**：FBX/GLB/DAE 未接入解析/修复/导出，不能宣称完整支持。
5. **执行与并发**：同步执行、无进度/取消；源保护依赖快照 + 双哈希 + 前后校验，不提供内核级原子隔离；极端文件系统/权限环境以系统 API 结果为准。
6. **测试资产**：UI 自动化脚本不在仓库内；语义 `invalid_face_index` 分支通过内存文档测试覆盖；解析警告超过 1024 种时合并溢出桶。
7. **历史数字**：S3 结项时的构建大小 91,109,967 字节与「400MB 尚未验证」是当时状态；最终构建与体积以 [测试与验收报告](测试与验收报告.md) 为准。

## 9. 复现方式

- 编辑器全量自测（含 OBJ）：用 Unity 6000.3.31f1 以 `-batchmode -nographics -quit -executeMethod AssetRepairTool.EditorTools.ReaderSelfTest.Run` 执行，日志会输出 `[ReaderSelfTest] SUMMARY passed=… failed=…`。
- 独立构建冒烟：`AssetRepairTool.exe -batchmode -nographics -art-smoke-test -logFile <日志>`（覆盖图片/音频/天空盒/日志，不含 OBJ）。
- 构建：`... -executeMethod AssetRepairTool.EditorTools.ProjectSetup.BuildWindows`，产物 `Build/AssetRepairTool.exe`。
