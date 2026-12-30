# 第四阶段 S3：OBJ 自动修复模块独立代码审查报告

> 工程：`D:\develop\Projects\AssetRepairTool-Dev`  
> 分支：`main`，HEAD：`d6bf1c6`，工作区干净（审查期间未改动源码/测试/夹具/配置）  
> 审查日期：2026-12-30  
> 审查范围：素材导入 → 文件状态复检 → OBJ 解析 → 语义检测 → 检测报告 UI → 修复规则 → 修复预览/执行 → OBJ/MTL 写入 → 重新读取/检测 → 数据一致性/报告校验 → 源文件保护 → 失败清理 → UI 结果展示，以及 Windows 原生保存对话框与现有测试。

---

## 1. 审查范围与 Git 基线

| 项目 | 实际状态 |
|---|---|
| 分支 / HEAD | `main` / `d6bf1c6` |
| 工作区 | 干净（审查开始时 `git status --porcelain` 为空） |
| 最近 S3 提交 | `80412f6`（规则内核）→ `b1d4882`（预览与执行服务）→ `d6bf1c6`（UI 接入） |
| 受保护工程 `Smoke.unity` | `AssetRepairTool` 与 `AssetRepairTool-MCP-Test` 均为 `95e9a7f4e273c825c379fe0edf3d2f2296cb3549b5e1332d2113e9564f2220fb`（未变化） |
| 代码目录 | `Assets/Scripts/Model/`、`Model/Repair/`、`Services/`、`Modules/`、`Platform/`、`Platform/Windows/`、`UI/`、`Editor/ReaderSelfTest.cs`；不存在 `Assets/Scripts/Interop/` |
| 已阅读文档 | `Docs/05/07/08/09/10/11/12/13/14` 及实际命名对应文档 |

审查方式：逐文件源码阅读 + 调用链核对 + 现有自动化自测复跑 + 在现有独立构建上复现关键 UI 状态缺陷；未修改任何源码、测试、夹具、配置或既有文档，仅新增本报告文件。

---

## 2. 整体架构与调用链

```
导入（AssetImportService / ModelInfoReader / AssetFileSnapshotPolicy 快照）
  → 选中模型（ModelPageController / AssetListView）
  → 检测：AssetTaskGate.CheckBeforeTask → ModelInspectionService → ModelCodecRegistry.Inspect
        → ObjModelCodec.Inspect = Parse(严格 UTF-8/资源上限) + ObjSemanticInspector(只读语义)
        → ModelInspectionReportStore（按 AssetItem.Id 绑定 + FileSnapshot）→ ModelInspectionPresenter → UI
  → 修复：
        ModelPageController（UXML/USS）
          → ModelRepairFlow（纯 C# 编排：保存路径/预览/执行状态）
            → ModelRepairPresenter（视图状态；预览绑定 Id+Snapshot；规则/路径/素材变化即失效）
            → IFileSavePicker（WindowsSaveFilePicker / COM IFileSaveDialog）
            → ModelRepairService.BuildPreview：静默复检 → Read → Inspect(再次解析) → 规则预检/应用 → 路径与写入器兼容性预检
            → ModelRepairService.Execute：AssetTaskGate 复检 → 再 BuildPreview → 源 OBJ/源 MTL SHA-256
                  → ModelCodecRegistry.Write（ObjModelCodec→ObjWriter：临时文件+提交/回滚，OBJ + 最小 MTL）
                  → 重新 Read → 重新 Inspect → CompareRepairedDocuments → CompareRepairReports
                  → 源文件指纹校验 → 失败 CleanupOutputs → ModelRepairResult / 日志 → UI
```

核心设计合理：规则纯内存且完整深拷贝；服务层对“预览只读、执行重检、禁止覆盖/源目录、失败清理、重新检测与数据一致性”覆盖较完整；UI 通过 Presenter/Flow 隔离，测试可覆盖主要状态机。

---

## 3. 各模块审查结果

| 模块 | 结论 | 要点 |
|---|---|---|
| OBJ 解析器 | 基本可靠，存在边界/健壮性问题 | 正负索引解析、四种角点形式、混合 `-1`、多边形保序、严格 UTF-8、行号与资源上限实现正确；未知指令/额外分量聚合告警。发现问题：不支持/未建模数据在后续导出丢失（P2-05）；解析期警告未纳入 100 条截断（P3-05）；编码错误无行号（P3-05）；根级 `g` 语义（P3-04）；64MB 内超长行 token 分配为有界峰值（可接受）。 |
| OBJ 写入器 | 路径保护与提交机制良好，但存在验证/清理盲区 | G9 InvariantCulture、正索引、四种角点、多边形、材质顺序、mtllib 安全校验、不覆盖/源目录保护、临时文件+备份回滚实现正确。问题：不拒绝纹理引用文档（P2-06）；回滚失败被吞（P2-03）；源目录根 `C:\` 过度限制/符号链接与 8.3 路径未解析（P3-07）；根级 `g` 写为 `o`（P3-04）；不支持数据丢弃（P2-05）。 |
| 语义检测器 | 基本正确 | 未使用判定、重复顶点（精确值，-0 归一）、零面积（Newell+相对阈值）、零法线、极端坐标、材质/节点一致性、空节点沿父链传播、每代码 100 条上限均合理，不修改文档。问题：`IsZeroArea` 对畸形文档索引无防御（P3-06）；解析期警告绕过上限（P3-05）；缺失属性仅模型级/无行号为已记录设计取舍。 |
| 三条修复规则 | 正确、可信 | 使用统计仅统计面实际引用（UV/法线仅 `>=0`），按原顺序建立映射并重建面；保留多边形/面顺序/角点/材质/节点/多网格独立处理；`-1` 保留、删空规范化为空数组；0 删除返回深拷贝；源文档完整不可变且无引用共享；非法输入整篇拒绝不返回部分结果。未发现索引映射错误或误删已引用数据。 |
| 修复服务层 | 主流程完善，存在验证与竞态缺口 | 预览无写文件/无日志副作用；Id+Snapshot 绑定；执行重新复检/重建预览；默认不覆盖；目标代码清零+禁止新 Error+白名单；失败清理。问题：未验证输出 MTL 存在/内容（P2-02）；回滚失败被吞导致半成品（P2-03）；复检→读取/检测→哈希窗口 TOCTOU（P2-04）；清理窄竞态（P3-01）；数据比较遗漏字段（P3-02）；白名单/截断（P3-03）；输出路径边界（P3-07）。 |
| UI / Controller / Presenter / Flow | 交互闭环完整，存在状态误重置 | 事件订阅/退订、模块切换、防重复执行、令牌取消、异常恢复、NoChanges 展示、清理残留文案、布局适配均实现并测试通过。已确认缺陷：重复点击已选中的素材行会清空输出路径/预览/结果（P2-01，已用现有构建复现）。另：外部改文件无 watcher，执行时才阻断（设计取舍）。 |
| Windows 保存对话框 | COM 声明与资源释放审阅通过 | `CLSID_FileSaveDialog` / `IID_IFileSaveDialog`（`84bccd23-5fde-4cdb-aea4-af64b83d78ab`）与 `IFileDialog` 基础 vtable 顺序一致；`CoInitializeEx/CoUninitialize` 成对；`dialog/folderItem/resultItem` 与过滤器原生内存在 `finally` 释放；取消映射为 `Cancelled` 且不执行修复；Unicode 路径安全；不启用覆盖。未知：未做内存计数器级泄漏测量。 |
| 测试体系 | 数量充足、以真实夹具为主，有少量盲区 | 全量 923 通过；规则/服务大量使用真实 OBJ 夹具与真实写入器；桩仅用于错误注入（合理）。盲区见 P3-08：重复点击已选行、回滚失败、MTL 丢失验证、TOCTOU、根级 g、纹理拒绝、比较字段遗漏等无覆盖。 |

---

## 4. 测试执行结果

### 4.1 自动化自测（本次审查重新执行）

- 命令：`Unity.exe -batchmode -nographics -quit -projectPath D:\develop\Projects\AssetRepairTool-Dev -executeMethod AssetRepairTool.EditorTools.ReaderSelfTest.Run`
- 结果：**`passed=923, failed=0, failures=[], logEntries=113`**，退出码 0，无 `error CS` / `warning CS`；审查后工作区仍干净。
- 测试数量来源与累计：

| 阶段 | 累计断言 | 本阶段新增 |
|---|---:|---:|
| 第三阶段完成 | 226 | 226 |
| 第四阶段技术准备（WAV 边界/复检/3D 调研） | 278 | +52 |
| S0 文件状态复检门禁 | 317 | +39 |
| S1 模型域接口 | 401 | +84 |
| S2 第一步 OBJ 只读解析 | 471 | +70 |
| S2 第二步 OBJ 写入与往返 | 514 | +43 |
| S2 第三步 语义检测增强 | 543 | +29 |
| S2 第四步 检测报告 UI | 634 | +91 |
| S3 第二步 规则内核 | 731 | +97 |
| S3 第三步 预览与执行服务 | 824 | +93 |
| S3 第四步 UI 接入与保存对话框 | **923** | **+99** |

- 文件内 `Check(` 调用点 704 处，其余通过循环/辅助方法（如 `CheckRepairResultIsolated`、夹具列表）展开为 923 次断言；**未发现重复计数造假**。部分用例覆盖同一行为的不同层次（词法/规则/服务/UI 状态），属于分层回归；失败路径大量使用 `StubModelCodec`/`StubModelRepairRule` 注入异常，属于合理测试手段，核心成功路径使用真实 `ObjModelCodec` 与真实夹具。
- 测试设计瑕疵：`TestModelPageRepairUiWiring` 通过反射读取 UI Toolkit `Clickable` 私有委托字段计数验证退订，属于实现细节依赖，Unity 升级可能失效；且未模拟真实点击。UI 真实交互由外部鼠标回归覆盖，但未纳入 Unity 自动测试。

### 4.2 既有界面回归证据（同一提交 `d6bf1c6` 归档）

- 新增三分辨率 + 1600 额外场景真实鼠标回归：`Docs/screenshots/phase4-s3-step4/repair-ui-checks.json` 共 **224 项，224 通过**；
- 既有 35 项界面回归：**35/35 通过**；
- 构建证据：`Build Finished, Result: Success`，`大小=91066447 字节，错误=0`。
- 说明：本次审查未重复执行 9 分钟三分辨率鼠标回归（环境依赖桌面），已复核归档脚本、检查项与关键截图，并在现有构建上执行了 1 次额外复现（见 P2-01）。

### 4.3 夹具哈希

审查复核（只读）42 原始 + 8 WAV 边界 + 18 OBJ + 13 OBJ 检测 + 14 S3 修复夹具 SHA-256 全部与基线一致，0 变更。

---

## 5. 问题清单与严重程度

> 分级：P0 严重安全/源文件损坏/不可恢复丢失；P1 核心修复错误/重要数据丢失/错误报告成功；P2 重要边界/稳定性/明显体验；P3 轻微/质量/文档。  
> 本次未发现 P0/P1 级已确认缺陷。P2/P3 如下。

### P2-01【已确认缺陷】重复点击当前已选中素材行会清空输出路径、有效预览与历史结果

1. **编号**：P2-01
2. **严重程度**：P2（明显用户操作失误/状态丢失，不损坏磁盘文件）
3. **涉及文件/方法**：`Assets/Scripts/Modules/AssetListView.cs`（`CreateRow` 中 `ClickEvent` 无条件 `ItemSelected?.Invoke(item)`，L168-176）；`ModulePageController.SelectItem`（L241-248 无条件调用 `OnSelectedItemChanged`）；`ModelPageController.OnSelectedItemChanged`（L371-380 无条件 `InvalidateScheduledRepair()` + `_repairFlow.SelectAsset(item)`）。
4. **具体位置**：见上；`ModelRepairFlow.SelectAsset` → `ModelRepairPresenter.SetSelection` 清空 `_outputPath/_preview/_result` 并重置规则。
5. **触发条件**：选中 OBJ → 选择输出路径 → 生成预览（就绪）或执行成功 → 再次单击同一已选中行。
6. **实际影响**：输出路径、预览判定、结果面板、规则勾选全部被清空/复位，界面回到“尚未生成预览”；已获得的预览与执行结果记录丢失（操作日志保留）。不写文件，但用户误以为界面重置/软件异常，且需要重新选择路径与预览。
7. **测试覆盖**：**无**。现有自动测试只覆盖“切换不同素材/清空选中”；224 项 UI 回归未覆盖“预览后重复点击当前行”。
8. **建议修复**：在 `OnSelectedItemChanged` 或 `SelectItem` 对同一 `AssetItem.Id`（且引用相同）直接返回，仅按需刷新/只读复检检测报告，不重建修复流程状态；或在 `AssetListView` 对当前选中行点击不再触发 `ItemSelected`。
9. **是否阻止进入下一模块**：**建议阻止（低成本明确缺陷）**，进入图片模块前修复并补一条 UI 自动化断言。

**复现证据**（现有构建，1600×900）：
- `D:\WorkBuddyprojects\Unity_project\screenshots\phase4-s3-step4-review\01-before-reclick-preview-ready.png`：状态“预览就绪：可执行修复”，输出路径已设置，执行按钮可用。
- `D:\WorkBuddyprojects\Unity_project\screenshots\phase4-s3-step4-review\02-after-reclick-same-row.png`：再次点击同一行后状态“尚未生成预览”，输出路径清空、预览清空、执行按钮禁用。

---

### P2-02【已确认缺陷】修复后未验证配套 MTL 文件是否存在/可读/内容匹配，可能报告成功但 MTL 缺失或损坏

1. **编号**：P2-02
2. **严重程度**：P2（修复后验证盲区，可能“成功但输出不完整”）
3. **涉及文件/方法**：`ModelRepairService.Execute`（L255-337 只 `Read/Inspect` 输出 OBJ）；`CompareRepairedDocuments`（L1534-1706 忽略 `MaterialLibraryReferences`、`Textures` 内容与材质纹理字段）；`ObjModelCodec.Parse/BuildSuccess`（不解析 MTL，仅记录 `mtllib` 引用）；`ModelRepairService.CleanupOutputs`（对 MTL 只删不验）。
4. **具体位置**：`Execute` 写入后校验段；`mtlOutput` 只在结果记录与清理使用。
5. **触发条件**：含材质模型成功写入 OBJ+MTL 后，在验证完成前配套 `.mtl` 被外部删除/占用/截断/替换（或未来写入器 MTL 写出缺陷）；再次验证仍通过。
6. **实际影响**：`ModelRepairResult.Success=true`、`Verified=true`、UI 显示“修复成功（含配套材质库 …）”，但磁盘上 MTL 缺失/损坏，输出 OBJ 的 `mtllib` 悬空；重新导入本工具仍“检测通过”（因为不解析 MTL），用户无法从结果发现材质库丢失。`Verify` 仅覆盖 OBJ，未覆盖“OBJ 与 MTL 分别写入”的部分成功。
7. **测试覆盖**：仅覆盖正常成功时 MTL 存在；**无**验证阶段 MTL 丢失/损坏/内容不匹配的失败测试。
8. **建议修复**：写入后校验：若修复后文档 `Materials.Count>0`，断言 MTL 存在、可读、非空且可被最小解析；校验 `newmtl` 名称顺序与 `Kd` 数值和修复文档一致并纳入一致性检查；缺失/不匹配时走 `FailAfterWrite` 清理 OBJ+MTL。
9. **是否阻止进入下一模块**：**建议阻止**（补全修复后验证完整性，改动局部且可测试）。

---

### P2-03【已确认缺陷】写入提交回滚失败被静默吞掉，可能残留半成品，而服务/UI 误报“未生成本次输出文件，无需清理”

1. **编号**：P2-03
2. **严重程度**：P2（失败路径稳定性/结果报告不诚实，触发条件较苛刻）
3. **涉及文件/方法**：`ObjModelCodec.ObjWriter.TryCommit` / `Rollback`（L1626-1709）；`ModelRepairService.Execute` 写入失败分支（L219-250）；`ModelRepairPresenter.FormatCleanupText`（未生成分支）。
4. **具体位置**：`Rollback` 删除已提交文件与恢复备份均 `catch (Exception) { }` 静默；`Export` 返回失败只带原始 `commitError`；`Execute` 收到写失败后设置 `cleanupAttempted=false`、结果失败原因仅“写入输出文件失败：…”，UI 显示“未生成本次输出文件，无需清理”。
5. **触发条件**：含 MTL 文档提交阶段先成功移动 MTL、随后 OBJ 移动失败（外部创建/占用/权限），且 Rollback 删除已提交 MTL（或恢复备份）也因锁/权限失败；或 `AllowOverwrite=true` 时备份恢复失败。
6. **实际影响**：失败结果返回后输出目录仍残留本次生成的 MTL/OBJ 半成品或丢失原被覆盖文件（当前服务恒 `AllowOverwrite=false`，不涉及覆盖用户文件）；界面/结果却告知“未生成本次输出文件”，与事实不符，违背“不允许修复失败后留下半成品/准确记录残留”。
7. **测试覆盖**：**无**（回滚失败场景较难注入；现有测试仅覆盖正常回滚与清理失败保留）。
8. **建议修复**：`TryCommit/Rollback` 记录无法删除/恢复的文件路径并随 `ModelWriteResult` 返回；服务在写失败分支也检查并清理预期输出路径，把残留写入 `FailureReason` 与清理状态；不要把 cleanup 固定为未尝试。
9. **是否阻止进入下一模块**：建议在进入下一模块前或紧随 P2-02 一并修复（失败恢复可信度）。

---

### P2-04【已确认缺陷 / 竞态风险】源文件保护的 TOCTOU 窗口与两次独立解析不一致

1. **编号**：P2-04
2. **严重程度**：P2（并发修改边界；低概率，不损坏源文件，但可能产生跨版本输出或错误“源文件未修改”结论）
3. **涉及文件/方法**：`ModelRepairService.Execute`（L121-204：门禁复检 → `BuildPreviewCore(recheckFile:false)` → `CaptureProtectedHashes` → Write）；`BuildPreviewCore`（L447-483 复检 → L520-575 `Read` → L578-583 再次独立 `Inspect(item.FullPath)`）；`CaptureProtectedHashes`（L1436-1484）。
4. **具体位置**：如上。
5. **触发条件**：源 OBJ（或源 MTL）在以下窗口被其他进程修改：
   - 预览阶段“复检通过”之后、`Read` 之前/之后；
   - `Read` 与 `Inspect` 两次独立解析之间（`BeforeReport` 与 `sourceDocument` 来自不同文件版本）；
   - `Execute` 门禁复检之后、`CaptureProtectedHashes` 之前（修改后的文件被当作“执行前基准哈希”，写后比对自然通过；但文档/报告基于修改前内容，结果仍声称“源文件未修改”）。
6. **实际影响**：修复预览/输出可能基于与修复前检测报告不同版本的文件；修复后的报告比较可能失真（偶发 VerificationFailed 或错误通过）；源文件确实相对导入快照发生了变化，但结果可能报告 Success/“源文件未修改”。输出为新文件，源文件不被本程序修改。
7. **测试覆盖**：部分（覆盖了“预览前修改”“写入期间由 stub 修改源文件 → SourceModified”），**未覆盖**“复检之后、哈希记录之前”及“Read 与 Inspect 之间”修改窗口。
8. **建议修复**：在复检后立即记录源 OBJ/源 MTL 指纹（或直接与 `AssetFileSnapshot.Sha256` 比对，若快照有 SHA）；在 `Read` 与 `Inspect` 间对源文件做一次指纹/大小/时间比对；`Inspect` 尽量复用同一份已读文档的 `ObjSemanticInspector` 结果（或重新读取后校验哈希一致）；写后再比对同一基准指纹。
9. **是否阻止进入下一模块**：建议不阻塞，但应在进入图片模块前或紧随 S4 前修复（属于并发正确性加固）。

---

### P2-05【已确认缺陷 / 设计边界】OBJ 未建模特性（w/顶点颜色、未知指令如 `s`/`l`/`p`、额外分量等）在修复输出被丢弃，预览提示不准确且报告校验允许对应警告消失

1. **编号**：P2-05
2. **严重程度**：P2（对含非网格扩展特性的 OBJ 属重要数据丢失；解析阶段已有警告且文档列明边界，故不列 P1）
3. **涉及文件/方法**：`ObjModelCodec.ObjParser.ParseVertex/ParseTexCoord/ParseNormal/RecordUnknownDirective/MaterializeWarnings`（L535-648、843-911）；`ObjWriter.WriteObjTextFile`（L1400-1505 仅写 v/vt/vn/f/o/g/mtllib/usemtl）；`ModelRepairService.AppendRepairWarnings`（L881-929 未列出丢失项，仅泛化“其他警告可能继续保留”）；`CompareRepairReports`（L1851-1879 只禁止 after 计数增加，允许 `unsupported_directive`/`unsupported_component` 等警告消失）。
4. **具体位置**：如上。
5. **触发条件**：OBJ 含 `v x y z w`/顶点颜色、`vt u v w`、`vn` 多余分量、`s`/`l`/`p`/曲线/自定义指令等未建模数据，且同时存在至少一个未使用顶点/UV/法线；用户执行修复。
6. **实际影响**：修复成功输出 OBJ 不含这些分量/指令；修复前检测报告中的 `unsupported_component`/`unsupported_directive` 警告在修复后报告中消失（比较允许减少），结果仍 Success；预览仅提示“其他警告可能继续保留”，实际是被丢弃，用户无从预期。纯线/点/曲线模型无面时因 `no_faces` 不产生可修复项，暂不受影响；带面+线/点/颜色模型受影响。
7. **测试覆盖**：解析器测试覆盖未知指令/额外分量告警；写入器测试覆盖纹理/`mtllib`/额外字段已知限制；**无**“含未建模特性模型走修复并验证输出/预览告知”的测试。
8. **建议修复（二选一或组合）**：
   - 预览阶段检测到源文档/解析报告存在 `unsupported_directive`/`unsupported_component`（或源 OBJ 含未建模特性）时，列出具体将丢失项，默认阻断（`WriterIncompatible`）或要求显式确认；
   - 至少在结果与日志中明确列出丢弃项，并把修复前后报告比较中“警告减少”改为白名单显式列明可消失警告（仅 MTL/mtllib 规范化），避免把不支持特性的消失静默当正常。
9. **是否阻止进入下一模块**：建议在进入图片模块前明确产品策略并补测试；若接受“仅网格子集修复”，至少修正预览/日志提示。

---

### P2-06【已确认缺陷 / 当前 OBJ 链路不可达】写入器与修复预检不拒绝含纹理引用的文档，只提示不导出；修复预检也会放行

1. **编号**：P2-06
2. **严重程度**：P2（公共写入/修复服务能力边界；当前 OBJ 解析器不产生纹理，经 UI 暂不可达，属潜在风险）
3. **涉及文件/方法**：`ObjModelCodec.ObjWriter.ValidateDocument`（L1124-1359 仅校验纹理索引范围/非 null，不拒绝 `Textures.Count>0` 或 `DiffuseTextureIndex>=0`）；`WriteMtlTextFile`（只写 `newmtl/Kd`）；`BuildSuccessMessage`（只在成功消息提示“纹理引用/纹理列表未导出”）；`ModelRepairService.ValidateDocumentForObjWriter`（L1163-1395 同样不拒绝）；`AppendRepairWarnings`（L911-923 只加警告，`CanExecute` 仍为 true）；`CompareRepairedDocuments` 不比较纹理明细。
4. **具体位置**：如上。
5. **触发条件**：未来/外部编解码器或直接调用 `ObjModelCodec.Write` 的文档含 `Textures` 或 `DiffuseTextureIndex>=0`（当前 OBJ `Read` 不解析 MTL，`Textures` 恒空、索引恒 -1，修复路径不可达）。
6. **实际影响**：写入返回 `Success`，纹理引用/贴图关联被丢弃，仅在成功消息/预览警告中说明；若接入后续格式/解析 MTL 后走修复，会违反“不允许静默丢失纹理或其他不支持数据”，且数据一致性校验无法发现纹理丢失。
7. **测试覆盖**：仅覆盖“成功消息说明纹理不导出”；**无**“拒绝或显式确认”测试；修复服务测试未覆盖带纹理文档。
8. **建议修复**：`ObjWriter.ValidateDocument` 与 `ValidateDocumentForObjWriter` 对 `Textures.Count>0` 或任一 `DiffuseTextureIndex>=0` 返回 `InvalidData`/`WriterIncompatible`（或在产品确认后要求显式选项 `AllowDropTextures`）；同时补充数据一致性比较纹理字段。
9. **是否阻止进入下一模块**：不阻塞当前 S3（当前链路不可达），建议在接入 MTL/纹理解析或新格式前修复。

---

### P3-01【潜在风险】失败清理按路径直接删除，存在窄竞态可能误删外部替换文件

1. **编号**：P3-01
2. **严重程度**：P3（潜在风险，窗口极小）
3. **涉及文件/方法**：`ModelRepairService.CleanupOutputs` / `TryDeleteOutputFile`（L1951-1988）；`FailAfterWrite`（L366-401）。
4. **具体位置**：校验失败后按 `writtenOutput`/`mtlOutput` 路径 `File.Delete`，不校验文件身份/创建时间/大小/哈希。
5. **触发条件**：写入成功且验证失败之间（或验证期间），外部进程删除并新建同名文件，随后清理删除该外部文件。
6. **实际影响**：极端并发下误删外部进程刚创建的同路径文件；正常单机流程不受影响。
7. **测试覆盖**：无（仅覆盖删除/占用失败文案）。
8. **建议修复**：写前记录输出路径原本不存在；写后记录文件标识（如打开句柄/创建时间+长度/哈希），清理前确认仍是本次写入文件（或改名到临时后删除）；不匹配时保留并报告残留。
9. **是否阻止进入下一模块**：否。

---

### P3-02【潜在风险】数据一致性比较遗漏材质颜色、纹理索引/纹理明细、Node.MeshIndex 等字段

1. **编号**：P3-02
2. **严重程度**：P3（当前 OBJ 解析器恒为默认值，不可达；扩展格式/MTL 解析后可能漏检）
3. **涉及文件/方法**：`ModelRepairService.CompareRepairedDocuments`（L1534-1706）。
4. **具体位置**：材质比较仅 `Name`（L1578-1587）；纹理仅比较 `Count`（L1589-1593），不比较 `Path/Name/IsEmbedded`、`DiffuseColor`、`DiffuseTextureIndex`；节点仅比较 `Name/ParentIndex`（L1561-1570），不比较 `MeshIndex`。
5. **触发条件**：未来解析器读取 MTL 颜色/贴图或引入多网格写回后，错误写出这些字段变化不会被数据一致性校验发现。
6. **实际影响**：潜在修复成功但材质颜色/贴图/节点网格归属丢失；当前 OBJ 修复不可达。
7. **测试覆盖**：无针对上述字段的差异注入测试。
8. **建议修复**：扩展比较字段，或明确将不支持导出的字段在预检阶段拒绝。
9. **是否阻止进入下一模块**：否。

---

### P3-03【潜在风险】报告白名单与 100 条截断组合可能掩盖同代码问题数量增加

1. **编号**：P3-03
2. **严重程度**：P3（当前三规则不改变几何，暂不可达）
3. **涉及文件/方法**：`ModelRepairService.CompareRepairReports`（L1775-1882）、`CountReportCode/CountReportCodes`（L1884-1925）；`ObjSemanticInspector.IssueCollector`（L626-693）。
4. **具体位置**：白名单 3 个 Info 代码直接 `continue` 不比较；报告按代码最多列出 100 条 + 1 条 `issue_limit_reached`；`afterCount > beforeCount` 基于截断后的列表计数。
5. **触发条件**：某代码修复前实际 150 条（列出 100+溢出1），修复后 500 条（列出 100+溢出1）→ 计数相同不报错；或白名单 Info 代码出现/增加均跳过。
6. **实际影响**：未来规则/格式产生超 100 条新增同类问题时可漏检；当前规则保持几何不变，暂不可触发。
7. **测试覆盖**：测试了预览精确删除数不受 100 限制与 target 代码清零；无截断比较边界测试。
8. **建议修复**：让 `ModelInspectionReport` 暴露按代码真实总数（或解析 `issue_limit_reached` 总数），比较真实总数；白名单仅允许指定旧代码消失/转换，不允许任意增加。
9. **是否阻止进入下一模块**：否。

---

### P3-04【已确认缺陷 / 已知映射】根级 `g`（无前置 `o`）在写出后变成 `o`，层级语义变化

1. **编号**：P3-04
2. **严重程度**：P3（结构语义差异，几何/材质不变）
3. **涉及文件/方法**：`ObjModelCodec.ObjParser.ParseGroup`（L760-784，`ParentIndex = _currentObjectIndex`，无对象时为 -1）；`ObjWriter.WriteNodeDirective`（L1507-1517，`ParentIndex == -1` 一律写 `o`）。
4. **具体位置**：如上。
5. **触发条件**：OBJ 以 `g GroupName` 开头（此前无 `o`），后续有可修复的未使用数据；修复另存输出。
6. **实际影响**：输出中 `g GroupName` 变为 `o GroupName`；对象/分组语义改变，下游 DCC 可能按对象/组区分处理。`Docs/08` 已记录“无对象时 g 为根节点”，但 `Docs/09/14` 未明确写出 round-trip 会转为 `o`，也无测试。
7. **测试覆盖**：**无**（夹具均为 `o` 后接 `g` 或无 `g`）。
8. **建议修复**：`ModelNode` 增加节点类型（o/g）或文档明确声明并测试该归一化；或写入器对根级 group 无法表达时拒绝。
9. **是否阻止进入下一模块**：否。

---

### P3-05【已确认缺陷】解析期警告不受 `MaxIssuesPerCode` 限制；`invalid_encoding` 失败报告缺行号

1. **编号**：P3-05
2. **严重程度**：P3（健壮性/报告一致性）
3. **涉及文件/方法**：`ObjModelCodec.ObjParser.AddWarning`（L856-860，每行直接追加）、`MaterializeWarnings`（L862-911，仅聚合未知指令/额外分量）；`ObjSemanticInspector.IssueCollector.AddExisting`（L640-646，绕过上限）；`Parse` 捕获 `DecoderFallbackException`（L183-186，location 默认空）。
4. **具体位置**：如上。
5. **触发条件**：大量空参数指令（如 10,000 行 `o`/`usemtl`/`mtllib`）或大量 `vt` 单分量行；或文件含无效 UTF-8 字节。
6. **实际影响**：解析报告与 `ModelDocument.Warnings` 可产生上万条同代码警告，报告条数不受统一 100 条上限保护；检测卡片计数/列表虽虚拟化但问题总数与性能受影响。编码错误报告无 `line N`，不满足“致命解析失败带行号”的一致性要求。
7. **测试覆盖**：语义上限测试存在；无大量空指令警告/编码行号专项测试。
8. **建议修复**：将解析警告也纳入按代码截断/聚合（保留计数与首行）；`DecoderFallbackException` 无法直接得行号时至少标注“无法定位到具体行”。

---

### P3-06【潜在风险】`ObjSemanticInspector.IsZeroArea` 未防御越界顶点索引

1. **编号**：P3-06
2. **严重程度**：P3（当前内部入口不可达）
3. **涉及文件/方法**：`ObjSemanticInspector.InspectMesh`（L186-226）→ `IsZeroArea`（L494-527）。
4. **具体位置**：`positions[indices[j]]` 未检查索引范围。
5. **触发条件**：向 `ObjSemanticInspector.BuildReport` 传入含越界位置索引的畸形 `ModelDocument`（仅内部 API；`ObjParser` 构造的文档不会越界，`ObjIndexRemapHelper.ValidateDocument` 会拒绝）。
6. **实际影响**：抛出 `IndexOutOfRangeException`；若未来有其他编解码器复用语义检测/校验，会崩溃而非返回防御性 Error。
7. **测试覆盖**：规则非法索引测试存在；检测器非法位置索引防御测试无。
8. **建议修复**：`IsZeroArea` 前检查所有索引在范围内，越界则跳过/记录 Error（与材质/节点防御 Error 一致）。
9. **是否阻止进入下一模块**：否。

---

### P3-07【边界/设计取舍】输出路径校验的边界情况

1. **编号**：P3-07
2. **严重程度**：P3
3. **涉及文件/方法**：`ModelRepairService.ValidateOutputPath`（L1002-1139）、`TrimDirectory`（L1155-1159）；`ObjWriter.CheckSourceProtection`（L1058-1102）、`NormalizeDirectory`（L1118-1122）。
4. **具体位置**：如上。
5. **触发条件与影响**：
   - 符号链接/目录联接/Windows 8.3 短名：`Path.GetFullPath` 仅字符串规范化，不解析物理路径；经联接目录或短名可在物理上写入源目录/别名源文件而不被字符串比较发现（文档已注明符号链接限制，8.3 未列）。**潜在绕过路径保护**。
   - 源文件位于盘符根（如 `C:\model.obj`）：`NormalizeDirectory("C:\\")` 去除尾分隔符得到 `C:`，使所有 `C:\...` 输出被误判为源目录子目录，过度限制。
   - 非法文件名（`* ? " < > |`、保留设备名 `CON/NUL` 等）未在预览识别，预览显示可执行但执行时写入失败（`WriteFailed`），体验问题。
6. **测试覆盖**：覆盖常规同路径/源目录/子目录/扩展名/已存在/空白与 `#`；未覆盖符号链接、根目录、非法文件名字符。
7. **建议修复**：解析/规范化真实路径（如逐步 `DirectoryInfo` 或 Win32 `GetFinalPathNameByHandle`）；修正根目录比较；预览增加合法文件名字符检查。
8. **是否阻止进入下一模块**：否（已知限制需记录；若要求严格路径保护建议修复符号链接绕过）。

---

### P3-08【测试缺口/质量】关键边界缺少回归覆盖；UI 接线测试依赖反射私有字段

1. **编号**：P3-08
2. **严重程度**：P3
3. **涉及文件/方法**：`Assets/Editor/ReaderSelfTest.cs`（`TestModelPageRepairUiWiring`、服务/规则测试）；`.workbuddy/ui_verify/verify_s3_ui_regression.py`。
4. **缺口**：重复点击当前行（P2-01，仅本次手工复现）；输出 MTL 丢失/损坏验证（P2-02）；回滚失败残留（P2-03）；复检→哈希 TOCTOU（P2-04）；根级 `g` round-trip（P3-04）；纹理引用拒绝（P2-06）；数据比较字段遗漏（P3-02）；解析警告超量（P3-05）；`IsZeroArea` 越界（P3-06）。UI 接线测试用反射读 `Clickable` 私有委托验证退订，脆弱。
5. **建议**：将上述场景加入自动化测试（部分可用可注入 `IFileRecheckService`/自定义 codec/rule 实现）；UI 退订测试改为模拟真实点击或暴露受控测试钩子而非反射私有字段。
6. **是否阻止进入下一模块**：否，但修复 P2-01/02/03 时应同步补测试。

---

## 6. 高风险问题专项分析

1. **写入后材质/MTL/纹理是否可靠**：
   - 当前 OBJ 解析器不读 MTL，输出 MTL 为最小 `newmtl+Kd`（颜色恒默认 0.8），文档已声明；`mtllib` 统一替换为输出配套 MTL；材质顺序、名称、未使用材质保留、空材质面/材质重置拒绝等逻辑正确。
   - **不可靠点**：修复后验证不校验输出 MTL 是否存在/可读/内容一致（P2-02）；纹理引用仅提示不拒绝（P2-06）；回滚失败可能残留（P2-03）；提交/回滚对源 OBJ/MTL 不触碰（受保护）。
2. **多网格是否被错误接受**：
   - 规则层支持多网格独立重映射（有测试）；服务 `ValidateDocumentForObjWriter` 在预览第 10 步明确以 `WriterIncompatible` 拒绝 `Meshes.Count>1`；写入器 `ValidateDocument` 也拒绝；未发现绕过路径。结论：**不会写出/接受多网格**。
3. **规则是否可能因索引映射破坏模型**：
   - 三条规则使用统计、映射、`-1` 保留、删空规范化、面重建、深拷贝与整篇契约校验正确；测试覆盖开头/中间/末尾/全部未使用/共享/多边形/多网格/非法输入/顺序无关/幂等；未发现误删已引用数据。结论：**未发现 P0/P1 级规则缺陷**。
4. **源文件保护并发/路径绕过**：
   - 顺序保护（不写源 OBJ/源 MTL、不写源目录、默认不覆盖、源哈希前后校验）完整；**并发窗口**见 P2-04；**路径绕过**见 P3-07（符号链接/目录联接/8.3 短名），文档已承认符号链接限制；源目录根过度限制。
5. **OBJ/MTL 分别写入部分成功**：
   - 写入器先写两个临时文件再提交，正常与常规失败可回滚；**验证阶段不检查 MTL**（P2-02）与**回滚失败被吞**（P2-03）是两处真实缺口；失败清理可能误删外部替换文件（P3-01，窄竞态）。
6. **失败清理是否可能误删非本次文件**：
   - 正常路径只删 `writtenOutput`/`mtlOutput`，写前确认不存在、writer 拒绝覆盖，逻辑只删本次产物；极端并发下按路径无条件删除存在误删风险（P3-01）。
7. **报告白名单是否过宽**：
   - 3 个 MTL/mtllib Info 白名单与 `missing_texcoords/missing_normals` 条件在“当前三条未使用数据规则”范围内合理；但白名单无条件跳过 + 100 条截断存在未来漏检风险（P3-03）；**实际过宽点是允许 `unsupported_directive/unsupported_component` 等警告消失**，配合 P2-05 造成不支持数据丢失被当作正常修复（P2-05）。
8. **数据一致性校验遗漏**：
   - 几何/面/角点/UV/法线索引/材质索引/节点索引/层级名称父子/材质名称/纹理数量/网格数均比较；遗漏材质颜色、材质纹理索引、纹理内容、`Node.MeshIndex`（P3-02）；当前 OBJ 链路多数为默认值，扩展后需补。
9. **UI 生命周期旧预览/旧结果/重复任务**：
   - 防重复、令牌取消、异常恢复、清理残留展示、Id+Snapshot 绑定、NoChanges 语义均通过测试与代码核对；**已确认重复点击当前行重置状态（P2-01）**；外部文件变化无 watcher，旧预览可能显示可执行直至执行/切换模块复检（设计取舍，执行一定重新复检阻断）；模块切换保留/失效路径正确。
10. **Windows COM 保存对话框**：
    - CLSID/IID/vtable 基础顺序与调用方法一致；COM/原生内存释放覆盖成功/取消/失败/异常路径；不支持平台返回 Unavailable；中文/Unicode 使用 LPWStr/ShellItem 安全；未见资源泄漏或签名错误。未做内存计数器级验证，仅代码审阅 + 现有真实对话框回归。

---

## 7. 已确认缺陷、潜在风险、设计取舍与暂无法验证问题

### 已确认缺陷
- P2-01 重复点击已选素材行清空输出路径/预览/结果（已复现截图证据）。
- P2-02 修复后未验证配套 MTL 存在/内容。
- P2-03 提交回滚失败被吞，可能残留半成品并误报“未生成输出文件”。
- P2-04 复检→两次解析→哈希记录 TOCTOU 窗口（已确认代码顺序缺陷；并发场景未自动化复现）。
- P2-05 未建模 OBJ 特性在修复输出丢失，预览提示不准确、报告允许警告消失仍成功。
- P2-06 写入器/修复预检不拒绝纹理引用文档（当前 OBJ 链路不可达）。
- P3-04 根级 `g` 导出为 `o`。
- P3-05 解析期警告无上限；`invalid_encoding` 无行号。
- P3-07 路径边界（符号链接/8.3 绕过为潜在，根目录过度限制与非法文件名未预检为已确认边界行为）。

### 潜在风险
- P3-01 清理按路径删除的窄竞态误删外部文件。
- P3-02 数据一致性比较字段遗漏（扩展格式后）。
- P3-03 报告白名单 + 100 条截断组合的漏检（当前规则不可达）。
- P3-06 `IsZeroArea` 越界崩溃（当前入口不可达）。
- P3-08 测试盲区与反射脆弱性。

### 设计取舍/已记录限制
- 纯语义往返：不保留注释、原始浮点、正负索引写法、`mtllib` 原引用、MTL 内容；纹理不导出；`Mesh.Name`/`Node.MeshIndex` 规范化；单网格/两层 `o/g`/节点顺序/材质面后无材质面 等写入器拒绝条件。
- 检测缺失 UV/法线仅模型级、语义问题无源行号、每代码 100 条上限。
- 同步修复无进度/取消；无文件系统 watcher；快照 >32MB 无 SHA-256；不解析 MTL/符号链接。

### 暂无法验证
- 不同 Windows 版本/受控文件夹/网络路径下 `IFileSaveDialog` 行为与 COM 引用计数内存测量。
- 极端并发/文件锁/回滚失败的真实复现（结论基于源码路径）。
- 外部 DCC 对输出 OBJ 的兼容性（当前仅本工具重新解析验证）。

---

## 8. 是否建议通过 S3 验收

**建议：有条件通过。**  
核心修复闭环（解析→检测→规则→预览→写入→重读/重检→数据一致性→源保护→UI）实现完整且无 P0/P1 已确认缺陷，自动化 923/0 与既有界面回归 224/224、35/35、构建成功均支持 S3 主体验收。

但以下问题建议在进入图片模块前修复/明确处理：
1. **P2-01** 重复点击已选素材行清空修复状态（明确 UX 缺陷，修复成本低，需补测试）；
2. **P2-02** 修复后增加 MTL 存在/内容验证；
3. **P2-03** 写入回滚失败残留上报与清理；
4. **P2-04** 复检/哈希/解析顺序加固（至少将哈希记录前移至复检后并与快照比对、减少两次独立解析窗口）；
5. **P2-05** 明确不支持特性策略（预览阻断或明确列出丢失项，报告比较不再静默允许这些警告消失）；
6. **P2-06** 写入器/预检对纹理引用文档拒绝或显式需要确认（可随下一格式/MTL 解析前完成）。

若项目节奏要求立即进入图片模块，至少应先修复 P2-01/P2-02/P2-03（低风险、局部改动），P2-04/05/06 与 P3 项登记为后续修复项并记录风险。

---

## 9. 是否建议进入图片模块

**建议：修复上述指定的 P2-01/P2-02/P2-03 并完成对应回归后进入图片模块**（有条件通过）；若选择带着问题进入，应先书面确认 P2-04/P2-05/P2-06 的风险与处理计划。图片模块本身不复用 OBJ 编解码器，但复用 `AssetTaskGate`、文件复检、保存/导入流程与 UI 状态机模式；建议把 P2-01（选择事件幂等）与 P2-03（写入失败残留上报）作为公共经验在图片模块设计前修正，避免同类问题复制。

---

## 10. 后续改进建议

1. 选择/状态：`SelectItem` 增加同 ID 幂等保护，列表行点击不重复触发已选行；统一整理模块状态重置入口并为四模块补 UI 测试。
2. 修复后验证：增加输出文件清单验证（OBJ+MTL 存在/非空/最小 MTL 解析与预期材质名/颜色一致）；验证失败时统一清理并校验清理结果；写失败路径同样扫描残留。
3. 写入器：`TryCommit/Rollback` 返回残留列表；对纹理引用/未支持材质属性显式拒绝或选项控制；源路径保护解析真实路径并修正根目录边界。
4. 并发：复检后立即记录源文件/源 MTL 指纹并与 `AssetFileSnapshot` 比对；预览复用同一次读取结果进行语义检测；源读取采用显式一致快照策略。
5. 报告与能力边界：预览明确列出修复会丢失的未建模特性（`unsupported_directive`/`unsupported_component`）并默认阻断；报告比较仅对明确规范化项目放行，使用真实问题总数而非截断计数。
6. 解析器：解析警告纳入聚合/上限；编码错误补充可定位信息；对未支持但常见的 `s`/`l`/`p`/多组名/带引号 `mtllib` 给出更明确的能力提示；修复根级 `g` 表达或显式拒绝。
7. 测试：补充 P2-01/02/03/04/05/06 与 P3-04/05/06 自动化用例；UI 退订测试去反射化；将关键鼠标回归脚本纳入可重复流程并保留归档。
8. 文档：在 `Docs/09/14` 明确列出“根级 g→o、未建模特性在修复输出丢弃、MTL 不参与验证、同步执行无取消”等限制，并与实际行为保持一致。

---

### 审查结论

- **严重问题**：未发现 P0/P1 已确认缺陷（无源文件损坏、无核心索引映射错误、无自动覆盖已有文件/源文件问题）。
- **需修复的 P2**：P2-01（重复点击已选行清空状态，已复现）、P2-02（MTL 验证缺失）、P2-03（回滚失败残留误报）、P2-04（复检/解析/哈希 TOCTOU）、P2-05（未建模特性丢失与提示/报告放行）、P2-06（纹理引用未拒绝，当前不可达）。
- **总体建议**：**有条件通过 S3 验收**；先修复 P2-01/P2-02/P2-03 并补测试，再进入图片模块；P2-04/P2-05/P2-06 与 P3 列入后续修复计划。
