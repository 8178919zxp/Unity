using System;
using System.Collections.Generic;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Model;
using AssetRepairTool.Platform;
using AssetRepairTool.Recheck;
using AssetRepairTool.Services;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>
    /// 3D 模型处理页面控制器：真实导入基础信息，并通过“检测模型”接入 OBJ 只读语义检测报告。
    /// 检测同步执行（复用统一门禁复检与 ModelCodecRegistry 分派），界面只负责把
    /// ModelInspectionPresenter 的状态绑定到报告卡片；切换模型只做文件状态复检，不重复执行完整检测。
    /// </summary>
    public sealed class ModelPageController : ModulePageController
    {
        private const string StateOkClass = "inspect-state--ok";
        private const string StateWarnClass = "inspect-state--warn";
        private const string StateErrorClass = "inspect-state--error";
        private const string StateMutedClass = "inspect-state--muted";

        private const string RepairStateMutedClass = "repair-state--muted";
        private const string RepairStateInfoClass = "repair-state--info";
        private const string RepairStateOkClass = "repair-state--ok";
        private const string RepairStateWarnClass = "repair-state--warn";
        private const string RepairStateErrorClass = "repair-state--error";

        private readonly ModelInspectionService _inspection;
        private readonly ModelInspectionPresenter _presenter = new ModelInspectionPresenter();
        private readonly ModelRepairFlow _repairFlow;
        private readonly IFileRecheckService _recheckService;

        private readonly Button _inspectButton;
        private readonly Button _filterAllButton;
        private readonly Button _filterErrorButton;
        private readonly Button _filterWarningButton;
        private readonly Button _filterInfoButton;
        private readonly Label _modelNameLabel;
        private readonly Label _statusLabel;
        private readonly Label _messageLabel;
        private readonly Label _errorCountLabel;
        private readonly Label _warningCountLabel;
        private readonly Label _infoCountLabel;
        private readonly Label _conclusionLabel;
        private readonly Label _filterCountLabel;
        private readonly Label _emptyTextLabel;
        private readonly Label _detailSeverityLabel;
        private readonly Label _detailCodeLabel;
        private readonly Label _detailLocationLabel;
        private readonly Label _detailMessageLabel;
        private readonly VisualElement _emptyState;
        private readonly VisualElement _issueListHost;
        private readonly ListView _issueList;

        // 自动修复区域控件
        private readonly Toggle _ruleVertexToggle;
        private readonly Toggle _ruleTexCoordToggle;
        private readonly Toggle _ruleNormalToggle;
        private readonly Button _chooseOutputButton;
        private readonly Button _previewButton;
        private readonly Button _executeButton;
        private readonly Label _repairModelNameLabel;
        private readonly Label _repairStatusLabel;
        private readonly Label _repairHintLabel;
        private readonly Label _repairOutputPathLabel;
        private readonly Label _repairOutputErrorLabel;
        private readonly Label _repairActionNoteLabel;
        private readonly Label _previewSourceLabel;
        private readonly Label _previewOutputLabel;
        private readonly Label _previewBeforeLabel;
        private readonly Label _previewTotalLabel;
        private readonly Label _previewVerdictLabel;
        private readonly Label _previewRulesLabel;
        private readonly Label _previewWarningsLabel;
        private readonly Label _resultStatusLabel;
        private readonly Label _resultOutputLabel;
        private readonly Label _resultRulesLabel;
        private readonly Label _resultReportsLabel;
        private readonly Label _resultVerifiedLabel;
        private readonly Label _resultReasonLabel;
        private readonly Label _resultCleanupLabel;

        private bool _uiWired;
        private bool _inspecting;
        private bool _disposed;
        private int _repairExecutionToken;

        public ModelPageController(
            VisualTreeAsset template,
            LoggingService logging,
            AssetImportService importService,
            AssetTaskGate taskGate,
            ModelInspectionService inspectionService,
            ModelRepairService repairService,
            IFileSavePicker savePicker,
            IFileRecheckService recheckService)
            : base(ModuleType.Model3D, "3D 模型", "3D 模型处理", template, logging, importService, taskGate)
        {
            _inspection = inspectionService ?? throw new ArgumentNullException(nameof(inspectionService));
            _repairFlow = new ModelRepairFlow(
                repairService ?? throw new ArgumentNullException(nameof(repairService)),
                savePicker ?? throw new ArgumentNullException(nameof(savePicker)));
            _recheckService = recheckService ?? throw new ArgumentNullException(nameof(recheckService));

            _inspectButton = Root.Q<Button>("btn-inspect-model");
            _filterAllButton = Root.Q<Button>("btn-filter-all");
            _filterErrorButton = Root.Q<Button>("btn-filter-error");
            _filterWarningButton = Root.Q<Button>("btn-filter-warning");
            _filterInfoButton = Root.Q<Button>("btn-filter-info");
            _modelNameLabel = Root.Q<Label>("inspect-model-name");
            _statusLabel = Root.Q<Label>("inspect-status");
            _messageLabel = Root.Q<Label>("inspect-message");
            _errorCountLabel = Root.Q<Label>("inspect-error-count");
            _warningCountLabel = Root.Q<Label>("inspect-warning-count");
            _infoCountLabel = Root.Q<Label>("inspect-info-count");
            _conclusionLabel = Root.Q<Label>("inspect-conclusion");
            _filterCountLabel = Root.Q<Label>("inspect-filter-count");
            _emptyTextLabel = Root.Q<Label>("inspect-empty-text");
            _detailSeverityLabel = Root.Q<Label>("inspect-detail-severity");
            _detailCodeLabel = Root.Q<Label>("inspect-detail-code");
            _detailLocationLabel = Root.Q<Label>("inspect-detail-location");
            _detailMessageLabel = Root.Q<Label>("inspect-detail-message");
            _emptyState = Root.Q<VisualElement>("inspect-empty");
            _issueListHost = Root.Q<VisualElement>("inspect-list-host");

            if (_inspectButton == null || _filterAllButton == null || _filterErrorButton == null ||
                _filterWarningButton == null || _filterInfoButton == null ||
                _modelNameLabel == null || _statusLabel == null || _messageLabel == null ||
                _errorCountLabel == null || _warningCountLabel == null || _infoCountLabel == null ||
                _conclusionLabel == null || _filterCountLabel == null || _emptyTextLabel == null ||
                _detailSeverityLabel == null || _detailCodeLabel == null || _detailLocationLabel == null ||
                _detailMessageLabel == null || _emptyState == null || _issueListHost == null)
            {
                Debug.LogError("[ModelPageController] 模型页模板缺少检测报告节点（btn-inspect-model / inspect-*）。");
            }

            if (_issueListHost != null)
            {
                // 虚拟化列表：问题条数较多时只渲染可见行，保证滚动与界面性能。
                _issueList = new ListView
                {
                    virtualizationMethod = CollectionVirtualizationMethod.FixedHeight,
                    fixedItemHeight = 32f,
                    selectionType = SelectionType.None
                };
                _issueList.AddToClassList("inspect-issue-list");
                _issueList.style.flexGrow = 1f;
                _issueList.style.flexShrink = 1f;
                _issueList.makeItem = MakeIssueRow;
                _issueList.bindItem = BindIssueRow;
                _issueListHost.Add(_issueList);
            }

            // 自动修复区域控件（缺少节点时记录错误但不阻止页面其余部分工作）。
            _ruleVertexToggle = Root.Q<Toggle>("repair-rule-vertices");
            _ruleTexCoordToggle = Root.Q<Toggle>("repair-rule-texcoords");
            _ruleNormalToggle = Root.Q<Toggle>("repair-rule-normals");
            _chooseOutputButton = Root.Q<Button>("btn-repair-choose-output");
            _previewButton = Root.Q<Button>("btn-repair-preview");
            _executeButton = Root.Q<Button>("btn-repair-execute");
            _repairModelNameLabel = Root.Q<Label>("repair-model-name");
            _repairStatusLabel = Root.Q<Label>("repair-status");
            _repairHintLabel = Root.Q<Label>("repair-hint");
            _repairOutputPathLabel = Root.Q<Label>("repair-output-path");
            _repairOutputErrorLabel = Root.Q<Label>("repair-output-error");
            _repairActionNoteLabel = Root.Q<Label>("repair-action-note");
            _previewSourceLabel = Root.Q<Label>("repair-preview-source");
            _previewOutputLabel = Root.Q<Label>("repair-preview-output");
            _previewBeforeLabel = Root.Q<Label>("repair-preview-before");
            _previewTotalLabel = Root.Q<Label>("repair-preview-total");
            _previewVerdictLabel = Root.Q<Label>("repair-preview-verdict");
            _previewRulesLabel = Root.Q<Label>("repair-preview-rules");
            _previewWarningsLabel = Root.Q<Label>("repair-preview-warnings");
            _resultStatusLabel = Root.Q<Label>("repair-result-status");
            _resultOutputLabel = Root.Q<Label>("repair-result-output");
            _resultRulesLabel = Root.Q<Label>("repair-result-rules");
            _resultReportsLabel = Root.Q<Label>("repair-result-reports");
            _resultVerifiedLabel = Root.Q<Label>("repair-result-verified");
            _resultReasonLabel = Root.Q<Label>("repair-result-reason");
            _resultCleanupLabel = Root.Q<Label>("repair-result-cleanup");

            if (_ruleVertexToggle == null || _ruleTexCoordToggle == null || _ruleNormalToggle == null ||
                _chooseOutputButton == null || _previewButton == null || _executeButton == null ||
                _repairModelNameLabel == null || _repairStatusLabel == null || _repairHintLabel == null ||
                _repairOutputPathLabel == null || _repairOutputErrorLabel == null || _repairActionNoteLabel == null ||
                _previewSourceLabel == null || _previewOutputLabel == null || _previewBeforeLabel == null ||
                _previewTotalLabel == null || _previewVerdictLabel == null || _previewRulesLabel == null ||
                _previewWarningsLabel == null || _resultStatusLabel == null || _resultOutputLabel == null ||
                _resultRulesLabel == null || _resultReportsLabel == null || _resultVerifiedLabel == null ||
                _resultReasonLabel == null || _resultCleanupLabel == null)
            {
                Debug.LogError("[ModelPageController] 模型页模板缺少自动修复节点（btn-repair-* / repair-*）。");
            }

            // 规则默认三项全选（与 Presenter 默认状态一致，不触发变更事件）。
            ModelRepairPresenter repairPresenter = _repairFlow.Presenter;
            if (_ruleVertexToggle != null)
            {
                _ruleVertexToggle.SetValueWithoutNotify(repairPresenter.IsRuleSelected(UnusedVertexRepairRule.RuleIdValue));
            }

            if (_ruleTexCoordToggle != null)
            {
                _ruleTexCoordToggle.SetValueWithoutNotify(repairPresenter.IsRuleSelected(UnusedTexCoordRepairRule.RuleIdValue));
            }

            if (_ruleNormalToggle != null)
            {
                _ruleNormalToggle.SetValueWithoutNotify(repairPresenter.IsRuleSelected(UnusedNormalRepairRule.RuleIdValue));
            }

            _presenter.SetNoSelection();
            _repairFlow.SelectAsset(null);
            RefreshRepairPanel();
        }

        protected override string ImportItemLabel => "模型文件";

        public override void Initialize()
        {
            base.Initialize();
            if (_uiWired)
            {
                return;
            }

            _uiWired = true;
            if (_inspectButton != null)
            {
                _inspectButton.clicked += OnInspectClicked;
            }

            if (_filterAllButton != null)
            {
                _filterAllButton.clicked += OnFilterAllClicked;
            }

            if (_filterErrorButton != null)
            {
                _filterErrorButton.clicked += OnFilterErrorClicked;
            }

            if (_filterWarningButton != null)
            {
                _filterWarningButton.clicked += OnFilterWarningClicked;
            }

            if (_filterInfoButton != null)
            {
                _filterInfoButton.clicked += OnFilterInfoClicked;
            }

            if (_ruleVertexToggle != null)
            {
                _ruleVertexToggle.RegisterValueChangedCallback(OnRuleVertexChanged);
            }

            if (_ruleTexCoordToggle != null)
            {
                _ruleTexCoordToggle.RegisterValueChangedCallback(OnRuleTexCoordChanged);
            }

            if (_ruleNormalToggle != null)
            {
                _ruleNormalToggle.RegisterValueChangedCallback(OnRuleNormalChanged);
            }

            if (_chooseOutputButton != null)
            {
                _chooseOutputButton.clicked += OnChooseOutputClicked;
            }

            if (_previewButton != null)
            {
                _previewButton.clicked += OnPreviewClicked;
            }

            if (_executeButton != null)
            {
                _executeButton.clicked += OnExecuteClicked;
            }

            _presenter.SetNoSelection();
            RefreshInspectionPanel();
            RefreshRepairPanel();
        }

        protected override void UpdateDetail(AssetItem item)
        {
            if (item == null)
            {
                SetDetailMeta("未选择素材");
                SetText("detail-file-name", null);
                SetText("detail-format", null);
                SetText("detail-size", null);
                SetText("detail-path", null);
                SetText("detail-imported", null);
                SetText("detail-structure", null);
                return;
            }

            SetDetailMeta(item.FileName, item.FullPath);
            SetText("detail-file-name", item.FileName, item.FullPath);
            SetText("detail-format", item.FormatName);
            SetText("detail-size", item.SizeDetailText);
            SetText("detail-path", item.FullPath, item.FullPath);
            SetText("detail-imported", item.ImportedAtText);
            SetText(
                "detail-structure",
                string.Equals(item.Extension, ".obj", StringComparison.OrdinalIgnoreCase)
                    ? "支持 OBJ 只读检测与自动修复（输出另存新文件，不修改源文件）"
                    : "暂不支持语义检测与自动修复（当前仅支持 OBJ）");
        }

        /// <summary>
        /// 列表刷新钩子：清理已不在列表中的素材检测记录（删除/清空/重新导入前的旧记录）。
        /// 不执行检测，也不改变仍在列表中素材的报告。
        /// </summary>
        protected override void OnItemsRefreshed(IReadOnlyList<AssetItem> items)
        {
            if (_inspection == null)
            {
                return;
            }

            _inspection.Prune(items);
            if (SelectedItem != null)
            {
                // 选中项仍存在：同步结果（通常无变化，保留当前选中问题，不重置详情）。
                ModelInspectionEntry entry = _inspection.Store.Get(SelectedItem.Id);
                if (!_presenter.HasSelection || !ReferenceEquals(_presenter.Entry, entry))
                {
                    _presenter.SetSelection(entry, SelectedItem.FileName);
                }

                RefreshInspectionPanel();

                // 修复区与选中素材保持一致；同一素材（相同 Id 且同一快照引用）保留已有预览/结果，不做重置。
                if (!IsRepairSelectionCurrent(SelectedItem))
                {
                    InvalidateScheduledRepair();
                    _repairFlow.SelectAsset(SelectedItem);
                }

                RefreshRepairPanel();
            }
            else
            {
                if (_presenter.HasSelection)
                {
                    _presenter.SetNoSelection();
                    RefreshInspectionPanel();
                }

                InvalidateScheduledRepair();
                _repairFlow.SelectAsset(null);
                RefreshRepairPanel();
            }
        }

        /// <summary>
        /// 切换选中模型：只按素材 ID 取出记录并做只读文件状态复检（由服务完成），
        /// 文件状态变化则旧报告失效；不重复执行完整 OBJ 检测。
        /// 幂等约定：重复点击同一素材（相同 Id 且同一 FileSnapshot 引用）不清除输出路径/有效预览/执行结果/规则勾选，
        /// 但仍执行只读文件状态复检并刷新检测面板；不同素材或同一 Id 的新快照会重置修复状态。
        /// </summary>
        protected override void OnSelectedItemChanged(AssetItem item)
        {
            if (_disposed)
            {
                return;
            }

            bool sameSelection = IsRepairSelectionCurrent(item);
            if (!sameSelection)
            {
                InvalidateScheduledRepair();
                _repairFlow.SelectAsset(item);
            }

            RefreshRepairPanel();

            if (item == null)
            {
                _presenter.SetNoSelection();
                RefreshInspectionPanel();
                return;
            }

            ModelInspectionEntry entry = _inspection.RevalidateSelection(item);
            _presenter.SetSelection(entry, item.FileName);
            RefreshInspectionPanel();

            if (sameSelection)
            {
                // 重复点击同一素材：保留修复状态，但必须继续做文件状态复检；源文件被修改/复检失败时旧预览失效。
                ApplyRepairSourceRecheck(item);
                RefreshRepairPanel();
            }
        }

        /// <summary>当前修复流程是否已绑定到同一素材状态（相同 Id 且同一 FileSnapshot 引用）。</summary>
        private bool IsRepairSelectionCurrent(AssetItem item)
        {
            if (item == null)
            {
                return false;
            }

            ModelRepairFlow flow = _repairFlow;
            ModelRepairPresenter repairPresenter = flow.Presenter;
            return repairPresenter.HasSelection &&
                   flow.CurrentItem != null &&
                   ModelRepairFlow.IsSameAssetSelection(flow.CurrentItem, item);
        }

        /// <summary>对当前素材执行只读文件状态复检；复检失败或异常时使旧修复预览失效（保留历史结果），不写任何文件。</summary>
        private void ApplyRepairSourceRecheck(AssetItem item)
        {
            if (_disposed || item == null)
            {
                return;
            }

            FileRecheckResult recheck;
            try
            {
                recheck = item.FileSnapshot != null
                    ? _recheckService.Recheck(item.FileSnapshot)
                    : null;
            }
            catch (Exception ex)
            {
                _repairFlow.OnSourceFileRecheck(false, $"复检文件状态时发生异常：{ex.GetType().Name}: {ex.Message}");
                return;
            }

            if (recheck == null || !recheck.IsValid)
            {
                string message = recheck != null && !string.IsNullOrWhiteSpace(recheck.Message)
                    ? recheck.Message
                    : "未记录导入时的文件状态快照，无法确认源文件状态。";
                _repairFlow.OnSourceFileRecheck(false, message);
            }
        }

        public override void OnActivated()
        {
            // 从其他模块切回本页时，仅对当前选中模型做只读文件状态复检，不重新执行完整检测。
            if (_disposed || SelectedItem == null)
            {
                return;
            }

            ModelInspectionEntry entry = _inspection.RevalidateSelection(SelectedItem);
            _presenter.SetSelection(entry, SelectedItem.FileName);
            RefreshInspectionPanel();

            // 修复区：文件状态复检失败时使旧预览失效（不重新执行完整修复预览），保留历史结果记录。
            ApplyRepairSourceRecheck(SelectedItem);
            RefreshRepairPanel();
        }

        private void OnInspectClicked()
        {
            if (_disposed || _inspecting)
            {
                return;
            }

            _inspecting = true;
            try
            {
                AssetItem item = SelectedItem;
                if (item == null)
                {
                    // 未选择素材：经统一门禁写入阻止日志，不改变报告存储与界面状态。
                    _inspection.Inspect(null);
                    _presenter.SetNoSelection();
                    RefreshInspectionPanel();
                    return;
                }

                ModelInspectionEntry entry = _inspection.Inspect(item);
                if (!ReferenceEquals(SelectedItem, item))
                {
                    // 防御：同步执行期间选中项若发生变化，不把旧结果套到新选中项上。
                    ModelInspectionEntry current = _inspection.RevalidateSelection(SelectedItem);
                    _presenter.SetSelection(current, SelectedItem != null ? SelectedItem.FileName : string.Empty);
                }
                else
                {
                    _presenter.SetSelection(entry, item.FileName);
                }

                RefreshInspectionPanel();
            }
            finally
            {
                _inspecting = false;
            }
        }

        private void OnFilterAllClicked()
        {
            OnFilterClicked(ModelIssueFilter.All);
        }

        private void OnFilterErrorClicked()
        {
            OnFilterClicked(ModelIssueFilter.Error);
        }

        private void OnFilterWarningClicked()
        {
            OnFilterClicked(ModelIssueFilter.Warning);
        }

        private void OnFilterInfoClicked()
        {
            OnFilterClicked(ModelIssueFilter.Info);
        }

        private void OnFilterClicked(ModelIssueFilter filter)
        {
            if (_disposed)
            {
                return;
            }

            // Presenter 会同步重建筛选列表、更新数量，并清除被筛选隐藏的当前选中问题。
            _presenter.SetFilter(filter);
            RefreshInspectionPanel();
        }

        private void OnIssueRowClicked(int filteredIndex)
        {
            if (_disposed)
            {
                return;
            }

            if (_presenter.SelectIssue(filteredIndex))
            {
                RefreshInspectionPanel();
            }
        }

        private VisualElement MakeIssueRow()
        {
            var row = new VisualElement();
            row.AddToClassList("inspect-issue-row");

            var severity = new Label();
            severity.name = "issue-severity";
            severity.AddToClassList("inspect-issue__severity");

            var code = new Label();
            code.name = "issue-code";
            code.AddToClassList("inspect-issue__code");

            var message = new Label();
            message.name = "issue-message";
            message.AddToClassList("inspect-issue__message");

            var location = new Label();
            location.name = "issue-location";
            location.AddToClassList("inspect-issue__location");

            row.Add(severity);
            row.Add(code);
            row.Add(message);
            row.Add(location);

            row.RegisterCallback<ClickEvent>(_ =>
            {
                if (row.userData is int index)
                {
                    OnIssueRowClicked(index);
                }
            });

            return row;
        }

        private void BindIssueRow(VisualElement element, int index)
        {
            if (element == null)
            {
                return;
            }

            IReadOnlyList<ModelInspectionIssue> issues = _presenter.FilteredIssues;
            if (index < 0 || index >= issues.Count)
            {
                return;
            }

            ModelInspectionIssue issue = issues[index];
            element.userData = index;

            Label severity = element.Q<Label>("issue-severity");
            if (severity != null)
            {
                severity.text = ModelInspectionPresenter.SeverityDisplayName(issue.Severity);
                severity.EnableInClassList("inspect-issue__severity--error", issue.Severity == ModelIssueSeverity.Error);
                severity.EnableInClassList("inspect-issue__severity--warning", issue.Severity == ModelIssueSeverity.Warning);
                severity.EnableInClassList("inspect-issue__severity--info", issue.Severity == ModelIssueSeverity.Info);
            }

            Label code = element.Q<Label>("issue-code");
            if (code != null)
            {
                code.text = issue.Code;
                code.tooltip = issue.Code;
            }

            Label message = element.Q<Label>("issue-message");
            if (message != null)
            {
                message.text = issue.Message;
                message.tooltip = issue.Message;
            }

            Label location = element.Q<Label>("issue-location");
            if (location != null)
            {
                bool hasLocation = !string.IsNullOrWhiteSpace(issue.Location);
                location.text = hasLocation ? issue.Location : "—";
                location.tooltip = hasLocation ? issue.Location : string.Empty;
            }

            element.EnableInClassList("inspect-issue-row--selected", index == _presenter.SelectedFilteredIndex);
        }

        private void RefreshInspectionPanel()
        {
            if (_disposed)
            {
                return;
            }

            if (_modelNameLabel != null)
            {
                _modelNameLabel.text = _presenter.ModelName;
                _modelNameLabel.tooltip = SelectedItem != null ? SelectedItem.FullPath : string.Empty;
            }

            if (_statusLabel != null)
            {
                _statusLabel.text = _presenter.StatusText;
                ApplyStateClasses(_statusLabel, _presenter.State);
            }

            if (_messageLabel != null)
            {
                _messageLabel.text = _presenter.Message;
                _messageLabel.tooltip = _presenter.Message;
            }

            if (_errorCountLabel != null)
            {
                _errorCountLabel.text = _presenter.ErrorCount.ToString();
            }

            if (_warningCountLabel != null)
            {
                _warningCountLabel.text = _presenter.WarningCount.ToString();
            }

            if (_infoCountLabel != null)
            {
                _infoCountLabel.text = _presenter.InfoCount.ToString();
            }

            if (_conclusionLabel != null)
            {
                _conclusionLabel.text = _presenter.ConclusionText;
                ApplyStateClasses(_conclusionLabel, _presenter.State);
                _conclusionLabel.tooltip = _presenter.ConclusionText;
            }

            if (_filterCountLabel != null)
            {
                _filterCountLabel.text = _presenter.FilterCountText;
                _filterCountLabel.tooltip = _presenter.FilterCountText;
            }

            SetFilterActive(_filterAllButton, ModelIssueFilter.All);
            SetFilterActive(_filterErrorButton, ModelIssueFilter.Error);
            SetFilterActive(_filterWarningButton, ModelIssueFilter.Warning);
            SetFilterActive(_filterInfoButton, ModelIssueFilter.Info);

            bool hasIssues = _presenter.HasIssues;
            if (_issueListHost != null)
            {
                _issueListHost.EnableInClassList("hidden", !hasIssues);
            }

            if (_emptyState != null)
            {
                _emptyState.EnableInClassList("hidden", hasIssues);
            }

            if (_emptyTextLabel != null)
            {
                _emptyTextLabel.text = _presenter.EmptyStateText;
            }

            if (_issueList != null)
            {
                if (hasIssues)
                {
                    _issueList.itemsSource = _presenter.FilteredIssueItems;
                    _issueList.RefreshItems();
                }
                else
                {
                    _issueList.itemsSource = null;
                    _issueList.RefreshItems();
                }
            }

            ModelInspectionIssue selected = _presenter.SelectedIssue;
            if (_detailSeverityLabel != null)
            {
                _detailSeverityLabel.text = selected == null
                    ? "—"
                    : $"{_presenter.DetailSeverityText} · {_presenter.DetailSeverityLabel}";
                _detailSeverityLabel.EnableInClassList("inspect-detail__value--error", selected != null && selected.Severity == ModelIssueSeverity.Error);
                _detailSeverityLabel.EnableInClassList("inspect-detail__value--warning", selected != null && selected.Severity == ModelIssueSeverity.Warning);
                _detailSeverityLabel.EnableInClassList("inspect-detail__value--info", selected != null && selected.Severity == ModelIssueSeverity.Info);
            }

            if (_detailCodeLabel != null)
            {
                _detailCodeLabel.text = _presenter.DetailCodeText;
                _detailCodeLabel.tooltip = _presenter.DetailCodeText;
            }

            if (_detailLocationLabel != null)
            {
                _detailLocationLabel.text = _presenter.DetailLocationText;
                _detailLocationLabel.tooltip = _presenter.DetailLocationText;
            }

            if (_detailMessageLabel != null)
            {
                _detailMessageLabel.text = _presenter.DetailMessageText;
                _detailMessageLabel.tooltip = _presenter.DetailMessageText;
            }
        }

        private void SetFilterActive(Button button, ModelIssueFilter filter)
        {
            if (button == null)
            {
                return;
            }

            button.EnableInClassList("inspect-filter--active", _presenter.Filter == filter);
        }

        private static void ApplyStateClasses(Label label, ModelInspectionState? state)
        {
            if (label == null)
            {
                return;
            }

            label.RemoveFromClassList(StateOkClass);
            label.RemoveFromClassList(StateWarnClass);
            label.RemoveFromClassList(StateErrorClass);
            label.RemoveFromClassList(StateMutedClass);

            if (!state.HasValue)
            {
                label.AddToClassList(StateMutedClass);
                return;
            }

            switch (state.Value)
            {
                case ModelInspectionState.Clean:
                    label.AddToClassList(StateOkClass);
                    break;
                case ModelInspectionState.HasWarnings:
                case ModelInspectionState.UnsupportedFormat:
                    label.AddToClassList(StateWarnClass);
                    break;
                case ModelInspectionState.ModelErrors:
                case ModelInspectionState.FileCheckFailed:
                case ModelInspectionState.InspectionFailed:
                    label.AddToClassList(StateErrorClass);
                    break;
                default:
                    label.AddToClassList(StateMutedClass);
                    break;
            }
        }

        // ------------------------------------------------------------------ 自动修复区域事件与渲染

        private void OnRuleVertexChanged(ChangeEvent<bool> evt)
        {
            OnRuleToggled(UnusedVertexRepairRule.RuleIdValue, evt.newValue);
        }

        private void OnRuleTexCoordChanged(ChangeEvent<bool> evt)
        {
            OnRuleToggled(UnusedTexCoordRepairRule.RuleIdValue, evt.newValue);
        }

        private void OnRuleNormalChanged(ChangeEvent<bool> evt)
        {
            OnRuleToggled(UnusedNormalRepairRule.RuleIdValue, evt.newValue);
        }

        private void OnRuleToggled(string ruleId, bool selected)
        {
            if (_disposed)
            {
                return;
            }

            // Presenter 在规则确实变化时使旧预览/结果失效；无论是否变化都重新同步控件状态。
            _repairFlow.SetRuleSelected(ruleId, selected);
            RefreshRepairPanel();
        }

        private void OnChooseOutputClicked()
        {
            if (_disposed || _repairFlow.Presenter.IsExecuting || _repairFlow.HasPendingExecution)
            {
                return;
            }

            SavePathPickOutcome outcome = _repairFlow.ChooseOutputPath();
            if (outcome == SavePathPickOutcome.Cancelled)
            {
                // 用户取消：不改状态、不写日志、不执行修复。
                return;
            }

            RefreshRepairPanel();
        }

        private void OnPreviewClicked()
        {
            if (_disposed || _repairFlow.Presenter.IsExecuting || _repairFlow.HasPendingExecution)
            {
                return;
            }

            // 预览只读：由服务层复检/读取/检测并校验路径，不写文件、不写操作日志。
            _repairFlow.BuildPreview();
            RefreshRepairPanel();
        }

        private void OnExecuteClicked()
        {
            if (_disposed || _repairFlow.Presenter.IsExecuting || _repairFlow.HasPendingExecution)
            {
                return;
            }

            if (!_repairFlow.BeginExecute())
            {
                RefreshRepairPanel();
                return;
            }

            // 先切换为“正在修复…”并禁用按钮，再延迟一帧同步执行，确保状态可见且防重复点击。
            int token = ++_repairExecutionToken;
            RefreshRepairPanel();
            Root.schedule.Execute(() => RunScheduledRepair(token));
        }

        private void RunScheduledRepair(int token)
        {
            if (_disposed || token != _repairExecutionToken)
            {
                return;
            }

            try
            {
                _repairFlow.CompleteExecute();
            }
            catch (Exception ex)
            {
                _repairFlow.Presenter.SetExecutionException(
                    $"修复执行发生异常：{ex.GetType().Name}: {ex.Message}",
                    _repairFlow.Presenter.OutputPath);
            }

            if (_disposed)
            {
                return;
            }

            // 修复结束后只读复检当前模型的检测报告（源文件未变时保持原报告，若被外部修改则标记失效）。
            if (SelectedItem != null)
            {
                ModelInspectionEntry entry = _inspection.RevalidateSelection(SelectedItem);
                _presenter.SetSelection(entry, SelectedItem.FileName);
                RefreshInspectionPanel();
            }

            RefreshRepairPanel();
        }

        /// <summary>
        /// 受控自测辅助：修复卡片交互事件是否已绑定（初始化后为 true，Dispose 后为 false，重复 Initialize 不会重复绑定）。
        /// 仅暴露生命周期状态，正式界面不依赖该属性。
        /// </summary>
        public bool IsRepairUiBound => _uiWired;

        /// <summary>
        /// 受控自测辅助：以与点击修复卡片按钮相同的处理入口触发指定操作（choose / preview / execute），
        /// 供无法在无头环境派发 UI 指针事件的自动化测试使用；操作仍经过真实状态转换与文件复检。
        /// Dispose 后或未知操作返回 false 且不执行任何逻辑。
        /// </summary>
        public bool SimulateRepairButtonForTesting(string buttonName)
        {
            if (_disposed || !_uiWired)
            {
                return false;
            }

            switch (buttonName)
            {
                case "choose":
                    OnChooseOutputClicked();
                    return true;
                case "preview":
                    OnPreviewClicked();
                    return true;
                case "execute":
                    OnExecuteClicked();
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 受控自测辅助：切换指定修复规则（与复选框值变化回调走同一 OnRuleToggled 状态更新），
        /// 供无法在无头环境派发 UI 事件的自动化测试使用；返回规则状态是否发生变化。
        /// </summary>
        public bool SimulateRepairRuleToggleForTesting(string ruleId, bool selected)
        {
            if (_disposed || !_uiWired)
            {
                return false;
            }

            bool changed = _repairFlow.SetRuleSelected(ruleId, selected);
            RefreshRepairPanel();
            return changed;
        }

        private void InvalidateScheduledRepair()
        {
            _repairExecutionToken++;
            _repairFlow.AbortPendingExecution("所选素材或页面状态已变化，本次修复未执行。");
        }

        private void RefreshRepairPanel()
        {
            if (_disposed)
            {
                return;
            }

            ModelRepairPresenter presenter = _repairFlow.Presenter;
            bool interacting = !presenter.IsExecuting && !_repairFlow.HasPendingExecution;

            if (_repairModelNameLabel != null)
            {
                _repairModelNameLabel.text = presenter.ModelName;
                _repairModelNameLabel.tooltip = SelectedItem != null ? SelectedItem.FullPath : string.Empty;
            }

            if (_repairStatusLabel != null)
            {
                _repairStatusLabel.text = presenter.StatusText;
                _repairStatusLabel.tooltip = presenter.StatusText;
                ApplyRepairTone(_repairStatusLabel, presenter.StatusTone);
            }

            SetRepairText(_repairHintLabel, presenter.HintText);

            if (_ruleVertexToggle != null)
            {
                _ruleVertexToggle.SetValueWithoutNotify(presenter.IsRuleSelected(UnusedVertexRepairRule.RuleIdValue));
                _ruleVertexToggle.SetEnabled(presenter.IsSupportedSelection && interacting);
            }

            if (_ruleTexCoordToggle != null)
            {
                _ruleTexCoordToggle.SetValueWithoutNotify(presenter.IsRuleSelected(UnusedTexCoordRepairRule.RuleIdValue));
                _ruleTexCoordToggle.SetEnabled(presenter.IsSupportedSelection && interacting);
            }

            if (_ruleNormalToggle != null)
            {
                _ruleNormalToggle.SetValueWithoutNotify(presenter.IsRuleSelected(UnusedNormalRepairRule.RuleIdValue));
                _ruleNormalToggle.SetEnabled(presenter.IsSupportedSelection && interacting);
            }

            if (_repairOutputPathLabel != null)
            {
                _repairOutputPathLabel.text = presenter.HasOutputPath ? presenter.OutputPath : "尚未选择输出路径";
                _repairOutputPathLabel.tooltip = presenter.HasOutputPath ? presenter.OutputPath : string.Empty;
            }

            if (_repairOutputErrorLabel != null)
            {
                string outputError = presenter.OutputErrorText;
                bool hasOutputError = !string.Equals(outputError, "—", StringComparison.Ordinal);
                _repairOutputErrorLabel.text = hasOutputError ? outputError : string.Empty;
                _repairOutputErrorLabel.tooltip = hasOutputError ? outputError : string.Empty;
            }

            if (_repairActionNoteLabel != null)
            {
                _repairActionNoteLabel.text = presenter.IsExecuting || _repairFlow.HasPendingExecution
                    ? "正在修复并重新检测，请稍候…"
                    : "预览只读；确认预览有效后才能执行修复，执行时会重新复检并重建预览。";
            }

            if (_chooseOutputButton != null)
            {
                _chooseOutputButton.SetEnabled(presenter.CanChooseOutput && interacting);
            }

            if (_previewButton != null)
            {
                _previewButton.SetEnabled(presenter.CanBuildPreview && interacting);
            }

            if (_executeButton != null)
            {
                _executeButton.text = presenter.IsExecuting || _repairFlow.HasPendingExecution ? "正在修复…" : "执行修复";
                _executeButton.SetEnabled(presenter.CanExecute && interacting);
            }

            SetRepairText(_previewSourceLabel, presenter.PreviewSourceText);
            SetRepairText(_previewOutputLabel, presenter.PreviewOutputText);
            SetRepairText(_previewBeforeLabel, presenter.PreviewBeforeText);
            SetRepairText(_previewTotalLabel, presenter.PreviewTotalText);
            SetRepairText(_previewVerdictLabel, presenter.PreviewVerdictText);
            SetRepairText(_previewRulesLabel, presenter.PreviewRulesText);
            SetRepairText(_previewWarningsLabel, presenter.PreviewWarningsText);

            SetRepairText(_resultStatusLabel, presenter.ResultStatusText);
            SetRepairText(_resultOutputLabel, presenter.ResultOutputText);
            SetRepairText(_resultRulesLabel, presenter.ResultRulesText);
            SetRepairText(_resultReportsLabel, presenter.ResultReportsText);
            SetRepairText(_resultVerifiedLabel, presenter.ResultVerifiedText);
            SetRepairText(_resultReasonLabel, presenter.ResultFailureText);
            SetRepairText(_resultCleanupLabel, presenter.ResultCleanupText);

            if (_resultStatusLabel != null)
            {
                string text = presenter.ResultStatusText;
                bool ok = text.StartsWith("修复成功", StringComparison.Ordinal);
                bool failed = text.StartsWith("修复失败", StringComparison.Ordinal);
                _resultStatusLabel.EnableInClassList("repair-result--ok", ok);
                _resultStatusLabel.EnableInClassList("repair-result--error", failed);
            }
        }

        private static void SetRepairText(Label label, string text)
        {
            if (label == null)
            {
                return;
            }

            label.text = string.IsNullOrEmpty(text) ? "—" : text;
            label.tooltip = text ?? string.Empty;
        }

        private static void ApplyRepairTone(Label label, ModelRepairTone tone)
        {
            if (label == null)
            {
                return;
            }

            label.RemoveFromClassList(RepairStateMutedClass);
            label.RemoveFromClassList(RepairStateInfoClass);
            label.RemoveFromClassList(RepairStateOkClass);
            label.RemoveFromClassList(RepairStateWarnClass);
            label.RemoveFromClassList(RepairStateErrorClass);

            switch (tone)
            {
                case ModelRepairTone.Ok:
                    label.AddToClassList(RepairStateOkClass);
                    break;
                case ModelRepairTone.Info:
                    label.AddToClassList(RepairStateInfoClass);
                    break;
                case ModelRepairTone.Warn:
                    label.AddToClassList(RepairStateWarnClass);
                    break;
                case ModelRepairTone.Error:
                    label.AddToClassList(RepairStateErrorClass);
                    break;
                default:
                    label.AddToClassList(RepairStateMutedClass);
                    break;
            }
        }

        public override void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _repairExecutionToken++;
            _repairFlow.AbortPendingExecution("程序正在关闭，本次修复未执行。");
            _repairFlow.SelectAsset(null);

            if (_uiWired)
            {
                if (_inspectButton != null)
                {
                    _inspectButton.clicked -= OnInspectClicked;
                }

                if (_filterAllButton != null)
                {
                    _filterAllButton.clicked -= OnFilterAllClicked;
                }

                if (_filterErrorButton != null)
                {
                    _filterErrorButton.clicked -= OnFilterErrorClicked;
                }

                if (_filterWarningButton != null)
                {
                    _filterWarningButton.clicked -= OnFilterWarningClicked;
                }

                if (_filterInfoButton != null)
                {
                    _filterInfoButton.clicked -= OnFilterInfoClicked;
                }

                if (_ruleVertexToggle != null)
                {
                    _ruleVertexToggle.UnregisterValueChangedCallback(OnRuleVertexChanged);
                }

                if (_ruleTexCoordToggle != null)
                {
                    _ruleTexCoordToggle.UnregisterValueChangedCallback(OnRuleTexCoordChanged);
                }

                if (_ruleNormalToggle != null)
                {
                    _ruleNormalToggle.UnregisterValueChangedCallback(OnRuleNormalChanged);
                }

                if (_chooseOutputButton != null)
                {
                    _chooseOutputButton.clicked -= OnChooseOutputClicked;
                }

                if (_previewButton != null)
                {
                    _previewButton.clicked -= OnPreviewClicked;
                }

                if (_executeButton != null)
                {
                    _executeButton.clicked -= OnExecuteClicked;
                }

                _uiWired = false;
            }

            if (_issueList != null)
            {
                _issueList.itemsSource = null;
            }

            _presenter.SetNoSelection();
            base.Dispose();
        }
    }
}
