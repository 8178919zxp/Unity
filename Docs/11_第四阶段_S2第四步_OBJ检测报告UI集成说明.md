# 第四阶段 S2（第四步）：OBJ 检测报告 UI 集成

> 工程：`D:\develop\Projects\AssetRepairTool-Dev`  
> Unity：`6000.3.31f1`，Windows x64（Mono），离线桌面软件  
> 基线提交：`f9cb4f1`（S2 第三步：OBJ 只读检测增强）  
> 本阶段提交：`1ea3cf3`（检测服务/报告管理/Presenter 与底层自测）、`91b462f`（3D 模型页检测报告 UI 接入）、本文档提交  
> 前序文档：`Docs/05`、`Docs/07`、`Docs/08`、`Docs/09`、`Docs/10`  
> 日期：2026-12-30

---

## 1. 步骤范围与约束确认

本步骤只做 **检测报告 UI 集成**，把已完成的 OBJ 只读语义检测能力接入 3D 模型模块：

- 在 3D 模型模块增加“检测模型”操作：仅对已成功导入且通过 `AssetTaskGate` / `IFileRecheckService` 文件状态复检的素材执行；通过 `ModelCodecRegistry.Inspect()` 分派检测；不绕过素材管理直接读取任意文件；
- 增加“模型检测报告”卡片：当前模型名、检测按钮、检测状态、Error/Warning/Info 计数、检测结论、问题等级筛选、问题数量、问题列表、问题详情与空状态；
- 检测报告与 `AssetItem.Id` 及检测时的 `AssetFileSnapshot` 同时绑定，处理切换模型、删除、清空、同路径重新导入、文件变化、重复检测、切换模块/关闭程序等生命周期；
- **未实现自动修复**，**未修改** `ObjModelCodec` 解析/写入/`ObjSemanticInspector` 检测规则、`ModelDocument`、`ModelInspectionReport`、`AssetItem`、`AssetImportService`、S0 门禁、其他三个模块的 UXML/USS/控制器、既有测试断言、原始验收工程与 MCP 测试副本；**未引入任何第三方依赖**（`Packages/manifest.json` 未变）。

**执行前置确认（用户已同意）：**

1. 检测采用**同步执行**，本阶段不引入后台线程与取消机制；
2. 移除修复操作中的“检测模型完整性”占位按钮，由新检测卡片中的真实“检测模型”按钮替代；其余两个修复占位保留；
3. 新检测卡片位于 `page-grid`（文件列表 + 素材详情）与“修复操作”卡片之间；
4. 选中已有检测报告的模型时自动执行只读文件状态复检，发现文件变化使旧报告失效；
5. 报告同时绑定 `AssetItem.Id` 与检测时的 `FileSnapshot`；明确区分模型错误 / 文件复检失败 / 格式暂不支持 / 检测器异常；切换模型不重复完整检测；切换筛选同步更新列表、数量、选中问题与详情；三种分辨率下不挤压原有列表、详情与日志区。

**同步执行评估结论**：现有导入、读取、图片预览均为主线程同步；OBJ 解析已有文件 64MB、行 1M 字符、数量上限、同类问题 100 条合并等资源上限，典型检测耗时毫秒级；同步在按钮事件内完成后无挂起回调，天然规避取消/销毁对象访问问题。控制器仍保留重入与销毁保护；后台化留待 S9 任务流统一评估。

---

## 2. 设计

### 2.1 检测服务与报告管理（纯 C#，`Assets/Scripts/Services/`）

| 类型 | 职责 |
|---|---|
| `ModelInspectionState`（`ModelInspectionEntry.cs`） | 7 种状态：`Clean`（检测通过）、`HasWarnings`（存在警告）、`ModelErrors`（模型存在错误）、`FileCheckFailed`（文件状态复检失败）、`UnsupportedFormat`（格式暂不支持）、`InspectionFailed`（检测器执行异常）、`Stale`（报告已失效）。 |
| `ModelInspectionEntry` | 不可变记录：`AssetId`、`FileName`、`FullPath`、`State`、`Report`（仅 Clean/HasWarnings/ModelErrors 非空）、`Message`、`InspectedAt`、`Snapshot`（**检测时的 `AssetFileSnapshot` 同一对象引用**）。 |
| `ModelInspectionReportStore` | 以 `AssetItem.Id` 为唯一键的纯内存存储：`Set`（同 ID 替换旧记录）、`TryGet/Get`、`Invalidate`（转为 Stale、丢弃旧报告、保留绑定与检测时间）、`Remove`、`Clear`、`Prune(validIds)`。 |
| `ModelInspectionService` | 检测编排：未选择/非模型素材拦截 → `AssetTaskGate.CheckBeforeTask("检测模型")` 复检并写日志 → `ModelCodecRegistry.Inspect(path)` → 按报告/错误码归入上述状态 → 写入 Store 并写结果日志；含 `RevalidateSelection(item)`（选中/切回模块时只做只读复检与 ID/快照绑定校验，不调用 Inspect）与 `Prune(items)`。 |

**状态映射与四类区分：**

| 结果 | 判定条件 | 界面状态 / 结论 | Report |
|---|---|---|---|
| 检测通过 | 支持 Inspect、`ErrorCode==None`、`ErrorCount==0`、`WarningCount==0`（允许 Info） | 检测通过 / 检测通过 | 保留 |
| 存在警告 | 支持 Inspect、无 Error、`WarningCount>0` | 存在警告 / 存在警告 | 保留 |
| 模型存在错误 | 报告含 Error；或解析失败（`InspectionSupported=false` 且带 Error，如 `InvalidFormat/InvalidData/LimitExceeded`） | 检测失败：模型存在错误 / 检测失败（模型存在错误） | 保留（展示真实问题） |
| 文件状态复检失败 | 门禁复检失败；或复检通过后检测前文件又变化/不可读（`InvalidPath/FileNotFound/Unreadable/IoError`） | 未执行：文件状态复检失败 / 未执行检测（文件状态复检失败） | null |
| 格式暂不支持 | 未注册扩展名或编解码器未声明 Inspect（`UnsupportedFormat/UnsupportedCapability`） | 未执行：格式暂不支持 / 未执行检测（格式暂不支持）；文案明确“当前版本暂不支持 X（.fbx）格式的语义检测，目前仅支持 OBJ 模型” | null（不伪造模型问题） |
| 检测器执行异常 | 注册表兜底 `UnexpectedError`、报告为 null、服务捕获异常或返回不可用报告 | 检测失败：检测器执行异常 / 检测失败（检测器执行异常） | null |
| 报告已失效 | 选中/激活时复检失败，或记录快照/路径与当前素材不一致 | 报告已失效 / 报告已失效（清除旧问题与旧结论） | null |

规则：`ModelInspectionEntry.FromReport` 只接受三种报告状态且报告非空；`Failure` 只接受三种失败状态且报告为 null；`AsStale` 丢弃报告。因此格式不支持、复检失败、检测器异常不会被渲染成模型自身问题列表，也不会显示为“检测通过”。

**报告生命周期：**

- **绑定**：报告按 `AssetItem.Id` 查找，不使用文件名或路径做键；同时保存并校验检测时的 `AssetFileSnapshot` **对象引用**与 `FullPath`。同一 ID 但快照对象不一致 → 旧报告失效（`RevalidateSelection` 中 `ReferenceEquals` 校验）。
- **切换模型 / 切回模块**：调用 `RevalidateSelection` 只做文件只读复检，不重复执行 `Inspect`；通过则保留原记录，失败则 `Invalidate` 为 `Stale`。单元测试用计数编解码器验证 `InspectCalls` 不增加。
- **删除当前 / 清空列表**：基类 `RefreshFromService` 末尾新增空实现钩子 `OnItemsRefreshed(items)`；模型页在钩子中 `Prune` 掉不在列表中的 ID；选中项被移除时基类已调用 `OnSelectedItemChanged(null)`，界面显示未选择/尚未检测。
- **同路径重新导入**：`ImportService` 为新记录生成新 `Id`，旧记录已被 `Prune` 清理；新素材无记录显示“尚未检测”。若文件在删除后变化，需重新导入获得新快照才能再次检测（旧快照会被门禁正确阻止）。
- **重复检测**：新结果直接 `Set` 覆盖同 ID 旧记录；旧报告对象不保留。
- **检测失败**：失败记录替换旧记录并携带失败原因；旧报告不再显示。
- **切换模块 / 关闭程序**：同步执行无挂起任务；各模块页面独立持有各自控制器，模型记录只在模型页；`OnDeactivated` 保留当前展示，`Dispose` 取消按钮订阅并清空列表数据源与 Presenter。

### 2.2 纯 C# Presenter（`Assets/Scripts/Modules/ModelInspectionPresenter.cs`）

不依赖 `UnityEngine` / UI Toolkit，供控制器绑定与底层自测复用：

- 输入：`SetNoSelection()`、`SetSelection(entry, fileName)`（entry 可为 null 表示尚未检测）、`SetFilter(ModelIssueFilter)`、`SelectIssue(index)`（`<0` 清除，越界返回 false）。
- 输出：`ModelName`、`StatusText`、`ConclusionText`、`Message`、`ErrorCount/WarningCount/InfoCount/TotalIssueCount`、`FilteredIssues`（只读）、`FilterCountText`（如 `当前筛选：Warning · 2 条（共 4 条）`）、`EmptyStateText`、`SelectedIssue/SelectedFilteredIndex`、详情文本（等级/中文标签/代码/位置/描述）。
- 切换筛选：重建筛选列表并同步数量；若原选中问题被筛选隐藏则立即清除选中，详情区回到“请选择一条问题查看详情”；若仍可见则保留选中并更新下标。切换模型或重新检测会清除上一个选中问题。

### 2.3 3D 模型页 UI（`ModelPage.uxml` / `Modules.uss` / `ModelPageController.cs`）

布局（自上而下，新卡片位于 `page-grid` 与“修复操作”之间）：

1. 卡片标题栏：`模型检测报告` · 当前模型名（省略号+tooltip）· `检测模型` 主按钮；
2. 状态行：检测状态标签（绿/黄/红/灰配色）+ 说明/失败原因（单行省略+tooltip）；
3. 统计区：`Error`、`Warning`、`Info` 三个计数盒 + “检测结论”盒；
4. 筛选行：`筛选` + `全部 / Error / Warning / Info` 胶囊按钮（选中高亮）+ 当前筛选数量文本；
5. 问题区：左侧虚拟化 `ListView`（`FixedHeight`、固定行高 32、行循环绑定，支持滚动与大量问题性能）+ 空状态文案；右侧“问题详情”（等级、问题代码、位置、可滚动的问题描述）。

交互：`检测模型` 调用 `ModelInspectionService.Inspect(SelectedItem)` 后刷新整套面板；筛选按钮调用 `Presenter.SetFilter` 后刷新列表/数量/选中/详情；点击问题行调用 `Presenter.SelectIssue` 更新详情；`detail-structure` 对 OBJ 诚实显示“支持 OBJ 只读检测（不修改源文件）”，其他格式“暂不支持语义检测（当前仅支持 OBJ）”；页头/提示文案同步更新，修复占位按钮保留两个。

**组合根**：`MainViewController` 创建 `AssetFileRecheckService`、`AssetTaskGate`，注册 `new ObjModelCodec()` 到 `ModelCodecRegistry`，创建 `ModelInspectionService` 并注入 `ModelPageController`；其他页面构造未变。

---

## 3. 文件清单

### 新增

| 文件 | 说明 |
|---|---|
| `Assets/Scripts/Services/ModelInspectionEntry.cs`（+`.meta`） | 状态枚举与不可变检测记录（绑定素材 ID + 检测时文件快照） |
| `Assets/Scripts/Services/ModelInspectionReportStore.cs`（+`.meta`） | 按素材 ID 的报告存储、失效、清理 |
| `Assets/Scripts/Services/ModelInspectionService.cs`（+`.meta`） | 同步检测编排、四类结果归一化、选中复检、日志 |
| `Assets/Scripts/Modules/ModelInspectionPresenter.cs`（+`.meta`） | 纯 C# 视图状态映射（结论/计数/筛选/空状态/详情） |
| `Docs/11_第四阶段_S2第四步_OBJ检测报告UI集成说明.md` | 本文档 |
| `Docs/screenshots/phase4-s2-ui/` | 自测 JSON、UI 回归 JSON、Player 日志、构建摘要、夹具/受保护工程哈希校验、关键截图 9 张 |
| 工程外：`.workbuddy/ui_verify/verify_s2_ui_regression.py`、`verify_s2_ui_35reg.py` | 新真实鼠标回归脚本与既有 35 项脚本副本（不纳入仓库） |

### 修改

| 文件 | 修改内容 |
|---|---|
| `Assets/Scripts/Modules/ModulePageController.cs` | 仅新增空实现虚钩子 `OnItemsRefreshed(IReadOnlyList<AssetItem>)` 并在 `RefreshFromService` 末尾调用，原有逻辑不变 |
| `Assets/Scripts/Modules/ModelPageController.cs` | 注入检测服务；构建检测报告卡片控件与虚拟化问题列表；检测/筛选/选中事件；选中/激活仅复检；列表刷新清理；Dispose 退订 |
| `Assets/Scripts/Modules/ModelInspectionPresenter.cs` | 第二步提交后补充 `FilteredIssueItems` 只读 `IList` 供 `ListView.itemsSource` 绑定 |
| `Assets/Scripts/UI/MainViewController.cs` | 组合根创建并注册 `ObjModelCodec`、创建 `ModelInspectionService` 并注入模型页 |
| `Assets/UI/UXML/Modules/ModelPage.uxml` | 新增“模型检测报告”卡片；移除“检测模型完整性”占位项；更新说明文案 |
| `Assets/UI/USS/Modules.uss` | 新增检测卡片、状态色、计数盒、筛选胶囊、问题行、详情、空状态、滚动区样式 |
| `Assets/Editor/ReaderSelfTest.cs` | 新增 `TestModelInspectionService()` 与 `TestModelInspectionPresenter()` 共 91 项断言及辅助（服务/生命周期 61 项、Presenter 30 项）；Run() 增加两处调用；原有 543 项未改 |

### 未修改

`ObjModelCodec`、`ObjSemanticInspector`、`ModelInspectionReport`、`ModelDocument` 等模型域类型、`AssetItem`、`AssetImportService`、`AssetTaskGate`、`AssetFileRecheckService`、四个模块之外的 UI/日志、其他三个模块 UXML/USS/控制器、`Main.unity`、`ProjectSettings`、`Packages/manifest.json`、受保护工程、既有测试夹具与历史证据。

---

## 4. 测试与验收结果

### 4.1 底层自动化自测（`ReaderSelfTest`，真实 OBJ 夹具/临时副本/真实导入快照）

命令：Unity 6000.3.31f1 批处理执行 `AssetRepairTool.EditorTools.ReaderSelfTest.Run`。

结果：**`passed=634, failed=0, failures=[], logEntries=113`**。既有 **543 项全部保留通过**，新增 **91 项**（`543 + 91 = 634`）：

**检测服务与生命周期（61 项）**
- 正常 OBJ 检测通过（0E/0W/1I）、记录绑定素材 ID 与检测时快照引用、写入存储、成功日志；
- Warning OBJ（0E/2W）、仅 Info OBJ 仍判通过且 5 条 Info、Error OBJ（1E，含 `invalid_index @ line 4`）判模型错误并写失败日志、Warning+Info 混合计数正确；
- 非 OBJ（FBX）提示“暂不支持语义检测、目前仅支持 OBJ”，不生成模型问题报告，日志为未执行/暂不支持；
- 未选择素材不执行、不改存储、写阻止日志；检测错误/不支持不破坏已有素材列表；
- 文件不存在、文件被修改（追加内容）、文件被占用不可读 → `FileCheckFailed` 替换旧报告并保留原因；检测器抛异常 → `InspectionFailed`（含异常信息），不伪装成模型错误；
- 重复检测新报告替换旧记录、存储数量不变、`InspectedAt` 更新；
- 选中已有报告只做复检：计数编解码器证明 `Inspect` 调用次数不增加、返回同一记录；
- 文件同大小内容变化后 `RevalidateSelection` → `Stale`（保留绑定与检测时间、报告为 null）且不重新检测；再次点击检测被门禁阻止为复检失败并替换；重新导入获得新快照/新 ID 后主动检测执行完整 Inspect 并生成新报告；
- 同一素材 ID 但快照对象不同 → 旧报告失效；同名/同路径不同 ID 不命中记录；快照失效后重新检测恢复；
- 切换不同模型按各自 ID 展示报告不串数据；未检测模型显示尚未检测；无选中显示空状态；
- 删除当前模型仅清理该素材记录、保留其他记录；清空列表清理全部记录；同路径重新导入生成新 ID 且为尚未检测，重新检测生成新报告。

**Presenter（30 项）**
- 计数（2E/2W/2I、仅 Info、空报告）、四类结论互不相同、空状态/筛选数量文本；
- All/Error/Warning/Info 筛选后列表内容与数量正确、总计数不变；
- 选中问题后详情展示等级/代码/位置/完整描述；切换筛选隐藏选中问题后立即清除选中与详情；仍可见时保留选中并更新下标；`SelectIssue(-1)` 清除、越界 false；切换模型清除旧选中；
- 格式不支持、文件复检失败、检测器异常、报告失效四状态均 0 计数、无问题列表、结论不为检测通过，且检测器异常不显示为模型错误；失效记录不携带报告但保留绑定。

### 4.2 编译与 Windows x64 构建

| 验证项 | 结果 |
|---|---|
| Unity 编译 | **0 error / 0 warning** |
| Windows x64 构建 | 退出码 0，`Build Finished, Result: Success.`，0 错误（13.1 秒）；`Build/AssetRepairTool.exe` 构建总大小 **90,953,071 字节**（S2 第三步 90,893,503 → **+59,568 字节**） |

### 4.3 新增真实鼠标 UI 回归（三种分辨率）

脚本：`.workbuddy/ui_verify/verify_s2_ui_regression.py`（真实启动独立构建、原生文件对话框导入夹具、真实鼠标点击、客户端区域截图）。

- 结果：退出码 **0**，**`ALL_CHECKS_PASSED 92`**，`ui-checks.json` **92/92 通过**；截图 37 张保存到 `D:\WorkBuddyprojects\Unity_project\screenshots\phase4-s2-ui-reg\`（关键 9 张归档至 `Docs/screenshots/phase4-s2-ui/`）。
- 覆盖：
  - **1280×720**：初始布局、导入 4 个模型、选中混合问题模型检测（0E/2W/2I、存在警告）、滚动到报告列表、Warning/Error/All 筛选、选中问题详情、空状态；
  - **1600×900**：导入 6 个模型（clean / warn / error / info / mixed / fbx）；混合模型检测与 4 条问题列表、Error 筛选空状态、Warning 筛选、选中 Warning 问题详情、切 Info 筛选后详情清空、All 恢复；Error 模型检测（1E、检测失败：模型存在错误、`invalid_index @ line 4` 详情、切 Warning 筛选空状态）；clean 模型检测通过（0/0/1）；仅 Info 模型检测通过（0/0/5）且 Info 筛选 5 条；FBX 未执行/格式暂不支持且 0/0/0；切换音频模块再切回报告保持（仅复检）；删除当前模型后列表减少、详情/报告清空为未选择/尚未检测；清空列表后记录全部清理；同路径重新导入显示尚未检测，再次检测通过；
  - **1920×1080**：初始布局、导入 4 个模型、混合模型检测（报告卡片完整显示）、Warning/Info 筛选与详情选中。
- 校准修正：首次脚本运行发现 `Info` 筛选点击落在按钮左侧 1px 间隙（截图与上一张相同），修正筛选按钮中心横坐标后重跑 92/92 通过，并逐一抽查关键截图内容正确。
- Player 日志：三份日志（均 1710 字节）无 `Exception` / `NullReference` / `MissingReference` / `Error`；结束后无残留 `AssetRepairTool` 进程。

### 4.4 既有 35 项独立构建界面回归

- 脚本：`.workbuddy/ui_verify/verify_s2_ui_35reg.py`（由 `verify_s2_inspect_regression.py` 复制，仅输出目录改为 `screenshots/phase4-s2-ui-35reg`，断言未改）；
- 结果：退出码 **0**，`ALL_CHECKS_PASSED 35`，`ui-checks.json` **35 项全部通过、0 失败**；20 张截图输出；
- Player 日志：1600×900 `[ImagePreview] loaded=4 / released=4`，仅 1 条预期解码失败警告（`img_png_header_only_100x80.png`），无异常；1920×1080 无异常/警告。

### 4.5 夹具与受保护工程

- 42 个原始夹具（`hashes-before-readers.json` 基线）、8 个 WAV 边界夹具、18 个 OBJ 夹具、13 个 OBJ 检测夹具逐项 SHA-256 **全部一致、0 变更**（详见 `Docs/screenshots/phase4-s2-ui/fixtures-sha256-verify.txt`）；UI 回归使用的混合模型临时文件位于截图临时目录，不修改测试夹具；
- `AssetRepairTool` 与 `AssetRepairTool-MCP-Test` 的 `Smoke.unity` 均仍为 `95e9a7f4e273c825c379fe0edf3d2f2296cb3549b5e1332d2113e9564f2220fb`，两工程 `git status` 干净；
- 开发工程工作区干净，无残留测试进程。

---

## 5. 已知限制

1. **同步检测**：本阶段不提供进度条/取消/后台线程；超大 OBJ（接近 64MB 上限或问题极多）检测期间界面会短暂无响应，待 S9 统一任务流改为后台执行与进度/取消。
2. **仅支持 OBJ 语义检测**：FBX/GLB/DAE 可正常导入，但点击检测只给出“当前版本暂不支持”的明确提示（未执行状态），不伪装成模型错误；MTL/纹理仍未解析。
3. **页面内滚动**：在 1600×900 且列表模型较多时，新检测卡片位于首屏下方，需要滚动工作区查看完整问题列表/详情；未压缩原有列表、详情与底部日志（日志面板固定 200px 不受影响），1280×720 同样通过页面滚动查看；1920×1080 可完整显示检测卡片。
4. **仅展示检测结果**：不实现自动修复/导出；修复占位按钮仍为占位。
5. **报告绑定文件快照引用**：若未来复制出内容完全相同但对象不同的 `AssetFileSnapshot`，会保守判为失效并提示重新检测。
6. **问题列表虚拟化**：每行问题描述单行省略并通过 tooltip 展示全文，完整描述在右侧详情区可滚动查看；问题筛选文本数量使用英文级别名（Error/Warning/Info），结论使用中文。
7. **选中问题在列表刷新时保留**：删除/清空/重新导入触发列表刷新会清理对应记录；若当前选中素材仍存在则保留其当前选中问题。

## 6. 后续建议

- 按 `Docs/05` 推进 S3（OBJ 修复试点闭环：修复缺失法线/UV、退化面、重复顶点等 → 导出新 OBJ → 重新读取验证 → 输出路径/日志/UI 状态），复用本步骤的 `ModelInspectionService` / `ModelInspectionState` / Presenter 与报告卡片；
- S9 统一任务流时评估将检测/修复移至后台线程或独立工作进程，补充进度、取消、重复任务与关闭窗口处理；
- 后续如需逐面缺失法线/UV 检测与源行号，需要评估扩展 `ModelFace`/解析器保存行号（属于数据模型扩展，应在修复步骤设计确认后实施）。

证据归档：`Docs/screenshots/phase4-s2-ui/`（`reader-selftest-s2-ui.json`、`detection-ui-checks.json`、`existing35-ui-checks.json`、`detection-player-*.log`、`existing35-player-*.log`、`build-s2-ui.txt`、`fixtures-sha256-verify.txt`、关键截图 9 张）。
