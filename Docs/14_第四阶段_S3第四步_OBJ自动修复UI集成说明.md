# 第四阶段 S3（第四步）：OBJ 自动修复服务接入 3D 模型页面

> 工程：`D:\develop\Projects\AssetRepairTool-Dev`  
> Unity：`6000.3.31f1`，Windows x64（Mono）  
> 基线提交：`b1d4882`（S3 第三步：修复预览与执行服务）  
> 日期：2026-12-30

---

## 1. 步骤范围

本步骤把已完成的服务层（`ModelRepairService`、`ModelRepairRuleRegistry`、三条未使用数据修复规则、`ModelInspectionService`、`AssetTaskGate`）接入 3D 模型页面，完成“导入 OBJ → 检测/修复 → 选择规则与输出路径 → 预览 → 确认执行 → 重新读取/检测验证 → 结果展示”的用户闭环：

- 新增 Windows 原生“另存为”保存对话框（`IFileSaveDialog` COM，不引入第三方依赖）；
- 新增纯 C# 修复界面状态与编排（`ModelRepairPresenter`、`ModelRepairFlow`）；
- 在 `ModelPage.uxml` / `Modules.uss` 增加“模型自动修复（OBJ）”卡片，`ModelPageController` 接入控制器与生命周期；
- 未修改 `ObjModelCodec`、`ObjSemanticInspector`、模型数据结构、三条修复规则、`ModelRepairService` 核心业务流程、既有夹具与断言，未实现其他格式修复/自动修复新规则。

## 2. 文件清单

### 新增

| 文件 | 说明 |
|---|---|
| `Assets/Scripts/Platform/FileSaveRequest.cs` | 保存对话框请求参数（标题/初始目录/建议文件名/默认扩展名/过滤器） |
| `Assets/Scripts/Platform/IFileSavePicker.cs` | 保存对话框抽象，复用 `FilePickResult`（Success/Cancelled/Unavailable/Failed） |
| `Assets/Scripts/Platform/Windows/WindowsSaveFilePicker.cs` | Windows COM `IFileSaveDialog` 保存实现（STA COM、模态、资源成对释放、异常兜底为 Failed） |
| `Assets/Scripts/Modules/ModelRepairPresenter.cs` | 纯 C# 修复区视图状态：规则选择、输出路径、预览/结果/执行中状态、预览失效、文案与清理/残留提示 |
| `Assets/Scripts/Modules/ModelRepairFlow.cs` | 纯 C# 交互编排：选择输出路径（含取消/失败）、只读预览、Begin/Complete 执行、异常兜底、源文件复检失效 |
| `Docs/14_第四阶段_S3第四步_OBJ自动修复UI集成说明.md` | 本文档 |
| `Docs/screenshots/phase4-s3-step4/` | 自动化测试 JSON、Player 日志、构建报告、夹具哈希校验与关键截图 |

### 修改

| 文件 | 修改内容 |
|---|---|
| `Assets/Scripts/Platform/Windows/FileDialogInterop.cs` | 新增 `CLSID_FileSaveDialog` 与 `IFileSaveDialog` 接口声明（前段 vtable 与 `IFileDialog` 一致） |
| `Assets/Scripts/Platform/FilePickerFactory.cs` | 新增 `CreateSavePicker()` 与非 Windows 占位 `UnsupportedFileSavePicker` |
| `Assets/UI/UXML/Modules/ModelPage.uxml` | 在检测卡片与“修复操作”卡片之间新增“模型自动修复（OBJ）”卡片；更新页头/提示/详情文案；保留另两个占位操作 |
| `Assets/UI/USS/Modules.uss` | 新增修复卡片、状态色、规则复选框、输出路径、按钮/错误提示、左右预览/结果面板、可滚动提示区样式 |
| `Assets/Scripts/Modules/ModelPageController.cs` | 注入 `ModelRepairService`/`IFileSavePicker`/`IFileRecheckService`；绑定规则/输出/预览/执行事件；一帧延迟执行显示“正在修复…”；刷新预览与结果；选中/列表/模块激活/销毁生命周期 |
| `Assets/Scripts/UI/MainViewController.cs` | 组合根注册 `ModelRepairRuleRegistry.CreateDefault()`，创建 `ModelRepairService` 与保存对话框，复用同一 `IFileRecheckService` |
| `Assets/Editor/ReaderSelfTest.cs` | 新增 `TestModelRepairPresenter()`、`TestModelRepairFlow()`、`TestModelPageRepairUiWiring()` 及 `StubFileSavePicker`（新增 99 项断言，原有 824 项未改） |

### 工程外新增（不纳入仓库）

- `.workbuddy/ui_verify/verify_s3_ui_regression.py`（三分辨率 + 1600 额外场景真实鼠标回归）
- `.workbuddy/ui_verify/verify_s3_step4_35reg.py`（既有 35 项回归，输出到独立目录）

## 3. UI 设计与交互流程

### 3.1 卡片结构（位于检测卡片与“修复操作”之间）

1. **标题行**：`模型自动修复（OBJ）` + 当前模型名 + 状态胶囊（未选择模型/暂不支持/尚未生成预览/预览就绪/无需修复/无法执行修复/预览已失效/预览生成失败/正在修复…/修复成功/修复失败）。
2. **引导/原因行**：单行省略 + tooltip（固定高度，失败/阻断长文案不会挤压下方控件；完整原因同时在预览判定/结果区换行显示）。
3. **修复规则**：三个复选框（删除未使用顶点 / 删除未使用 UV / 删除未使用法线），默认全选，可按任意组合取消。
4. **输出路径行**：路径显示 + “选择输出路径…”按钮；下方固定高度错误提示行。
5. **操作行**：“生成修复预览” + “执行修复”（主按钮）+ 只读/复检说明。
6. **左右面板**：
   - 左“修复预览”：源文件、输出路径、修复前检测结论、预计删除总数、执行判定、各规则预计删除数量、提示与风险（可滚动，最高 58px）；
   - 右“修复结果”：结果状态、输出文件（含配套 MTL）、检测对比（修复前→修复后）、重新验证、失败原因、输出清理、实际/计划删除数量。

### 3.2 交互流程

- 未选择素材：提示“请在左侧文件列表中选择一个 OBJ 模型文件后再进行自动修复”，所有操作与规则控件禁用；非 OBJ 提示“当前版本仅支持 OBJ 模型的自动修复，所选文件暂不支持”，操作禁用。
- 选中 OBJ：规则默认三项全选，按钮默认禁用直到选择输出路径；提示先选择输出路径。
- 选择输出路径：调用原生保存对话框，默认文件名 `源文件名_repaired.obj`、默认扩展名 `obj`、过滤器 `OBJ 模型文件 (*.obj)`，初始目录优先取源目录父级（避开非法的源目录）；取消不改任何状态、不写日志、不执行；失败/不可用显示明确错误。
- 生成修复预览：启用条件为受支持 OBJ + 已选输出路径 + 至少一项规则；由 `ModelRepairService.BuildPreview` 做复检/读取/检测/路径与写入器兼容性校验；只读、不产生文件与操作日志；`NoChanges` 明确显示“无需修复”且不可执行；阻断显示具体原因；未计算的阻断预览明确标注“未估算删除数量/未计算”，不伪造 0 删除。
- 执行修复：仅当存在有效、未失效且绑定当前素材 ID + 文件快照的 `Ready` 预览时可点击；点击后立即切换“正在修复…”并禁用按钮/规则/路径，延迟一帧执行同步修复（`ModelRepairService.Execute` 内部再次走统一门禁复检并重建预览/写入/重新读取/检测/清理）；异常/失败同样恢复按钮状态并如实展示。
- 成功后：结果区展示输出路径、配套 MTL、实际删除数量、修复前后检测对比、重新验证通过、源文件与源 MTL 未修改；操作日志记录成功条目。失败后：展示失败状态与具体原因、是否清理输出；清理失败列出可能残留的 OBJ/MTL 路径；`NoChanges` 不显示为成功。
- 切换筛选/规则/路径/素材：任何规则勾选或输出路径变化、切换/清空素材、预览生成后再改规则或路径，旧预览立即失效且执行按钮禁用。
- 全部流程不修改源文件；修复结果另存到独立目录新文件，可重新导入并通过只读检测。

### 3.3 布局保证

- 新卡片插入在 `page-grid` / 检测卡片之后、“修复操作”占位卡片之前，不改动列表、详情、检测卡片原有高度和坐标（既有 35 项回归坐标不受影响）；
- 不压缩底部固定日志面板；页面整体在工作区 ScrollView 内滚动；
- 1280×720、1600×900、1920×1080 三种分辨率下修复卡片与预览/结果面板均正常显示，长文本换行不挤压其他控件，提示与风险区可滚动。

## 4. 服务层接入方式

- `ModelPageController` 不复用/不复制任何修复逻辑：只调用 `ModelRepairFlow`，由 Flow 调用 `ModelRepairService.BuildPreview/Execute`。
- `ModelRepairFlow` 在 `BeginExecute` 锁定素材/输出路径/规则，`CompleteExecute` 再次确认当前选中素材未发生变化，然后交给服务层执行；服务层内部重新门禁复检、重建预览，不把 UI 中的旧预览直接当作执行依据。
- 预览不写操作日志（符合“预览只读”约束）；执行由 `AssetTaskGate.CheckBeforeTask("修复模型")` 与 `ModelRepairService` 统一写日志（成功/失败/未执行），UI 不再重复写日志。
- 预览/结果数据绑定 `AssetItem.Id` 与 `AssetFileSnapshot` 引用：`ModelRepairPresenter.SetPreview` 拒绝不匹配的预览；`CanExecute` 校验 `AssetId`、`Snapshot` 引用与 `Status==Ready`；`ModelRepairFlow.CompleteExecute` 再次校验素材引用与 ID。

## 5. 保存文件对话框实现

- 复用既有平台抽象风格，新增 `IFileSavePicker`/`FileSaveRequest`，避免改动既有 `IFilePicker` 与测试桩；
- `WindowsSaveFilePicker` 通过 COM `CLSID_FileSaveDialog` 创建 `IFileSaveDialog`（Windows 10/11 x64 原生），所有 COM 对象逆序释放、原生过滤器内存统一释放、`CoInitializeEx/CoUninitialize` 成对；任何异常都转为 `FilePickResult.Failed`，不抛到 UI；
- 选项使用 `FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR`，不启用覆盖确认；`SetTitle("选择修复输出文件")`、`SetFileTypes("OBJ 模型文件 (*.obj)")`、`SetDefaultExtension("obj")`、`SetFolder`、`SetFileName`、`SetOkButtonLabel("保存")`；
- 对话框只负责让用户选路径；源目录/同路径/已存在/扩展名等合法性完全由 `ModelRepairService` 校验并在预览中明确阻断，不覆盖任何已有文件；
- 不引入第三方依赖，非 Windows 平台返回 `Unavailable` 占位。

## 6. 生命周期处理

| 场景 | 行为 |
|---|---|
| 切换选中模型 | `ModelRepairPresenter.SetSelection` 重置输出路径、预览、结果、执行状态，并使规则恢复默认三项全选（避免上一个模型的规则选择沿用到新模型）；`RefreshRepairPanel` 同步控件 |
| 删除当前模型 / 清空列表 | 基类清空选中后 `OnSelectedItemChanged(null)` 调用 `SelectAsset(null)`，清理路径/预览/结果/执行中状态；`OnItemsRefreshed` 兜底同步 |
| 重新导入相同路径 | 新 `AssetItem` 新 `Id`，自动选中并重置修复状态；旧预览绑定旧 ID 不会复用 |
| 规则/输出路径变化 | 立即失效旧预览与旧结果，执行按钮禁用，提示重新生成预览 |
| 源文件状态变化 | 切回模块 `OnActivated` 只读复检当前文件，复检失败调用 `OnSourceFileRecheck(false, message)` 使旧预览失效（保留历史结果记录）；执行/预览时服务层仍会重新复检 |
| 重复执行 / 执行中点击 | `_repairExecutionToken` 令牌 + `ModelRepairFlow.HasPendingExecution` + `Presenter.IsExecuting` 三重防重；执行期间禁用按钮/规则/路径，Click 事件直接返回 |
| 执行过程中排队切换素材/清空 | `InvalidateScheduledRepair` 递增令牌并 `AbortPendingExecution`，已排队的回调到达时令牌不匹配而直接返回，不写任何文件 |
| 切换模块 | 页面隐藏不销毁；状态保留；切回时复检通过保留原预览（执行按钮仍可用），失败则旧预览失效 |
| 页面销毁 | `Dispose` 递增令牌、放弃排队任务、清空 presenter、退订按钮点击与复选框回调（自测通过反射断言按钮处理器退订为 0、重复 Dispose 安全） |
| 执行异常 | `CompleteExecute` 捕获异常并调用 `SetExecutionException`，恢复非执行状态，展示失败原因与“手动检查输出路径”提示，不伪装成功 |

## 7. 测试结果

### 7.1 自动化自测（Unity 批处理）

命令：`Unity.exe -batchmode -nographics -quit -projectPath ... -executeMethod AssetRepairTool.EditorTools.ReaderSelfTest.Run`

- 结果：**`passed=923, failed=0, failures=[], logEntries=113`**（原有 824 项全部保留并通过 + 新增 **99 项**，其中 Presenter/Flow/控制器 UXML 接线测试）。
- 新增覆盖：未选中/非 OBJ、规则独立选择与默认全选、切换素材规则复位、规则/路径变化使预览失效、保存对话框取消/失败/异常/不可用/默认文件名与过滤、预览只读不写文件不写日志、预览成功/无需修复/阻断（非法路径/源目录/已存在/解析失败/源文件变化/缺失）、预览与素材 ID+快照不匹配拒绝绑定、重复执行与执行中禁用、执行成功（含源 OBJ 与源 MTL SHA-256 不变、输出重新读取检测通过、结果文案与清理文案）、执行期冲突失败不覆盖不伪装成功、排队切换素材/放弃任务不写文件、模块切换保留/失效预览、清空状态、控制器初始化与 Dispose 后事件处理器退订。
- Unity 编译：**0 error / 0 warning**。

### 7.2 Windows x64 独立构建

- `ProjectSetup.BuildWindows`：`Succeeded`，错误 0，总大小 **91,066,447 字节**（上一阶段 90,953,071，增加 113,376 字节，+0.12%）。
- 证据：`Docs/screenshots/phase4-s3-step4/build-s3-step4.txt`。

### 7.3 真实鼠标交互回归（新增脚本）

- `verify_s3_ui_regression.py`：**`ALL_CHECKS_PASSED 224`，224/224 通过**，退出码 0。
- 覆盖 1280×720、1600×900、1920×1080（`-popupwindow`）：
  - 导入真实 OBJ/FBX 文件、选中模型、原生保存对话框取消与选择输出路径；
  - 生成预览（只读，不产生文件）→ 取消法线规则旧预览失效且执行按钮禁用、点击不写文件 → 重新勾选规则并重新预览 → 执行修复生成输出 OBJ + 配套 MTL；
  - 修复前后源 OBJ SHA-256 不变；
  - 输出结果重新导入 → 重新检测；
  - 截图记录修复卡片、无效预览、成功/结果面板与三种分辨率布局。
- 1600×900 额外场景：非 OBJ 不支持提示且选路径不弹对话框；输出位于源目录阻断；输出文件已存在阻断且不覆盖；预览后外部创建输出文件 → 执行失败显示具体原因、不覆盖、不伪装成功、清理说明「未生成本次输出文件，无需清理」；无需修复（`NoChanges`）不显示成功且不生成文件、点击执行无效；仅选 UV 规则执行成功且输出 v/vt/vn/f = 8/3/3/6（只删除未使用 UV，未选规则数据保持）；含材质/MTL 模型完整修复后源 OBJ 与源 MTL SHA-256 均不变；模块切换复检通过保留预览（执行按钮高亮蓝色像素=869），源文件被外部修改后切回模块预览失效（执行按钮高亮蓝色像素=0）且点击执行不生成文件；清空列表后状态清理。
- 证据：`Docs/screenshots/phase4-s3-step4/repair-ui-checks.json`、`repair-ui-run.log`、`Docs/screenshots/phase4-s3-step4/*.png`（完整 48 张截图位于 `D:\WorkBuddyprojects\Unity_project\screenshots\phase4-s3-step4-reg\`）。

### 7.4 既有 35 项独立构建界面回归

- `verify_s3_step4_35reg.py`：**`ALL_CHECKS_PASSED 35`，35/35 通过**，0 失败。
- 证据：`existing35-ui-checks.json`、日志归档于 `Docs/screenshots/phase4-s3-step4/`。

### 7.5 Player 日志

- 新增 4 份日志（1280/1600/1920/1600-extra）：无 `Exception` / `NullReferenceException` / `MissingReferenceException`；
- 既有 35 项两份日志：无 `Exception` / `NullReferenceException` / `MissingReferenceException`；
- 无残留 `AssetRepairTool` 进程。

### 7.6 夹具哈希与受保护工程

- 42 原始 + 8 WAV 边界 + 18 OBJ + 13 OBJ 检测 + 14 S3 修复夹具：逐项与基线比对 **0 缺失、0 变更**（`fixtures-sha256-verify.txt`）；
- `AssetRepairTool` 与 `AssetRepairTool-MCP-Test` 的 `Smoke.unity` 仍为 `95e9a7f4e273c825c379fe0edf3d2f2296cb3549b5e1332d2113e9564f2220fb`，未修改受保护工程。

## 8. 已知限制与后续建议

- 修复为同步执行：执行前通过一帧延迟显示“正在修复…”并禁用控件，但超大模型仍可能短暂阻塞 UI；无进度/取消，建议在 S9 统一任务流中后台化。
- 仅支持 OBJ 的删除未使用顶点/UV/法线三项规则；其它问题（退化面/零面积面/重复顶点/缺失属性/零法线/材质与节点一致性/MTL 与纹理路径、FBX/GLB/DAE）未实现，UI 明确提示“暂不支持”。
- 保存对话框只做路径选择，不校验/不覆盖已有文件；合法性由预览阻断并展示原因；不解析符号链接/目录联接。
- 修复结果不会自动导入素材列表，需要用户手动导入输出文件（可重新导入并通过检测，已回归验证）。
- 清理失败时仅展示可能残留路径，不自动重试删除；需用户手动检查。
- 规则选择在切换选中素材时恢复默认三项全选，同一素材内保持用户选择。
- 预览与结果面板在 1280×720/1600×900 下需要页面内滚动查看完整预览/结果（未压缩原有列表、详情与固定日志区域）。
