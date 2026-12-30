using System;
using System.Collections.Generic;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Model;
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

        private readonly ModelInspectionService _inspection;
        private readonly ModelInspectionPresenter _presenter = new ModelInspectionPresenter();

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

        private bool _uiWired;
        private bool _inspecting;
        private bool _disposed;

        public ModelPageController(
            VisualTreeAsset template,
            LoggingService logging,
            AssetImportService importService,
            AssetTaskGate taskGate,
            ModelInspectionService inspectionService)
            : base(ModuleType.Model3D, "3D 模型", "3D 模型处理", template, logging, importService, taskGate)
        {
            _inspection = inspectionService ?? throw new ArgumentNullException(nameof(inspectionService));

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

            _presenter.SetNoSelection();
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

            _presenter.SetNoSelection();
            RefreshInspectionPanel();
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
                    ? "支持 OBJ 只读检测（不修改源文件）"
                    : "暂不支持语义检测（当前仅支持 OBJ）");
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
            }
            else if (_presenter.HasSelection)
            {
                _presenter.SetNoSelection();
                RefreshInspectionPanel();
            }
        }

        /// <summary>
        /// 切换选中模型：只按素材 ID 取出记录并做只读文件状态复检（由服务完成），
        /// 文件状态变化则旧报告失效；不重复执行完整 OBJ 检测。
        /// </summary>
        protected override void OnSelectedItemChanged(AssetItem item)
        {
            if (_disposed)
            {
                return;
            }

            if (item == null)
            {
                _presenter.SetNoSelection();
                RefreshInspectionPanel();
                return;
            }

            ModelInspectionEntry entry = _inspection.RevalidateSelection(item);
            _presenter.SetSelection(entry, item.FileName);
            RefreshInspectionPanel();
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

        public override void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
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
