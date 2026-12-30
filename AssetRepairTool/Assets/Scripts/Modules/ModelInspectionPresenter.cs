using System;
using System.Collections.Generic;
using AssetRepairTool.Model;
using AssetRepairTool.Services;

namespace AssetRepairTool.Modules
{
    /// <summary>检测问题列表的筛选条件。</summary>
    public enum ModelIssueFilter
    {
        /// <summary>全部问题。</summary>
        All = 0,

        /// <summary>仅 Error。</summary>
        Error = 1,

        /// <summary>仅 Warning。</summary>
        Warning = 2,

        /// <summary>仅 Info。</summary>
        Info = 3
    }

    /// <summary>
    /// 3D 模型检测报告区域的纯 C# 视图状态映射（不依赖 UnityEngine/UI Toolkit，便于底层自动化测试）：
    /// 把当前选中的模型或其检测记录映射为状态、结论、计数、筛选后的问题列表、空状态、当前选中问题与详情文本。
    /// 规则：
    /// - 没有记录时只能是“尚未检测”，失败/不支持/失效状态绝不能显示为“检测通过”；
    /// - 只有真实检测报告状态（Clean / HasWarnings / ModelErrors）才展示问题列表与计数；
    /// - 切换筛选条件时同步重建列表、更新数量，并把被隐藏的当前选中问题清除（详情区不再显示它）。
    /// </summary>
    public sealed class ModelInspectionPresenter
    {
        private readonly List<ModelInspectionIssue> _filtered = new List<ModelInspectionIssue>();
        private string _fileName = string.Empty;
        private bool _hasSelection;
        private ModelInspectionEntry _entry;
        private ModelIssueFilter _filter = ModelIssueFilter.All;
        private ModelInspectionIssue _selectedIssue;

        /// <summary>当前是否有选中的模型。</summary>
        public bool HasSelection => _hasSelection;

        /// <summary>当前模型对应的检测记录；未检测或未选中时为 null。</summary>
        public ModelInspectionEntry Entry => _entry;

        /// <summary>当前模型是否已有检测记录。</summary>
        public bool HasEntry => _entry != null;

        /// <summary>当前检测状态；尚未检测时为 null。</summary>
        public ModelInspectionState? State => _entry != null ? (ModelInspectionState?)_entry.State : null;

        /// <summary>当前筛选条件。</summary>
        public ModelIssueFilter Filter => _filter;

        /// <summary>顶部显示的当前模型名称。</summary>
        public string ModelName => _hasSelection
            ? (string.IsNullOrWhiteSpace(_fileName) ? "未命名模型" : _fileName)
            : "未选择模型";

        /// <summary>当前筛选条件下的问题列表（只读）。</summary>
        public IReadOnlyList<ModelInspectionIssue> FilteredIssues => _filtered;

        /// <summary>供列表控件绑定的筛选后问题集合（只读视图；调用方不得修改）。</summary>
        public System.Collections.IList FilteredIssueItems => _filtered.AsReadOnly();

        /// <summary>当前筛选条件下的问题数量。</summary>
        public int FilteredIssueCount => _filtered.Count;

        /// <summary>当前记录是否持有可展示的检测报告。</summary>
        public bool HasReport => _entry != null && _entry.HasReport;

        public int ErrorCount => HasReport ? _entry.Report.ErrorCount : 0;
        public int WarningCount => HasReport ? _entry.Report.WarningCount : 0;
        public int InfoCount => HasReport ? _entry.Report.InfoCount : 0;
        public int TotalIssueCount => HasReport ? _entry.Report.Issues.Count : 0;

        /// <summary>问题列表区域是否应显示问题条目。</summary>
        public bool HasIssues => _filtered.Count > 0;

        /// <summary>顶部检测状态文本。</summary>
        public string StatusText
        {
            get
            {
                if (!_hasSelection || _entry == null)
                {
                    return "尚未检测";
                }

                switch (_entry.State)
                {
                    case ModelInspectionState.Clean:
                        return "检测通过";
                    case ModelInspectionState.HasWarnings:
                        return "存在警告";
                    case ModelInspectionState.ModelErrors:
                        return "检测失败：模型存在错误";
                    case ModelInspectionState.FileCheckFailed:
                        return "未执行：文件状态复检失败";
                    case ModelInspectionState.UnsupportedFormat:
                        return "未执行：格式暂不支持";
                    case ModelInspectionState.InspectionFailed:
                        return "检测失败：检测器执行异常";
                    case ModelInspectionState.Stale:
                        return "报告已失效";
                    default:
                        return "尚未检测";
                }
            }
        }

        /// <summary>检测结论文本（明确区分模型错误、复检失败、格式不支持、检测器异常）。</summary>
        public string ConclusionText
        {
            get
            {
                if (!_hasSelection || _entry == null)
                {
                    return "尚未检测";
                }

                switch (_entry.State)
                {
                    case ModelInspectionState.Clean:
                        return "检测通过";
                    case ModelInspectionState.HasWarnings:
                        return "存在警告";
                    case ModelInspectionState.ModelErrors:
                        return "检测失败（模型存在错误）";
                    case ModelInspectionState.FileCheckFailed:
                        return "未执行检测（文件状态复检失败）";
                    case ModelInspectionState.UnsupportedFormat:
                        return "未执行检测（格式暂不支持）";
                    case ModelInspectionState.InspectionFailed:
                        return "检测失败（检测器执行异常）";
                    case ModelInspectionState.Stale:
                        return "报告已失效";
                    default:
                        return "尚未检测";
                }
            }
        }

        /// <summary>当前记录/选中项的说明文本（检测汇总或失败原因）。</summary>
        public string Message
        {
            get
            {
                if (!_hasSelection)
                {
                    return "请在左侧文件列表中选择一个模型文件。";
                }

                if (_entry == null)
                {
                    return "尚未检测。点击“检测模型”执行只读检测，不会修改源文件。";
                }

                return string.IsNullOrWhiteSpace(_entry.Message) ? "—" : _entry.Message;
            }
        }

        /// <summary>当前筛选条件与数量提示文本。</summary>
        public string FilterCountText
        {
            get
            {
                string name = FilterDisplayName(_filter);
                if (!HasReport)
                {
                    return $"当前筛选：{name} · 0 条";
                }

                return $"当前筛选：{name} · {_filtered.Count} 条（共 {TotalIssueCount} 条）";
            }
        }

        /// <summary>
        /// 问题列表为空时的空状态说明；列表有内容时为空字符串。
        /// 未选择、未检测、失败、不支持、失效与筛选无结果分别给出明确文案。
        /// </summary>
        public string EmptyStateText
        {
            get
            {
                if (_filtered.Count > 0)
                {
                    return string.Empty;
                }

                if (!_hasSelection)
                {
                    return "请先在左侧文件列表中选择一个模型文件，再点击“检测模型”。";
                }

                if (_entry == null)
                {
                    return "尚未检测。点击“检测模型”对当前模型执行只读检测，检测过程不会修改源文件。";
                }

                if (!HasReport)
                {
                    return string.IsNullOrWhiteSpace(_entry.Message) ? "当前没有可展示的检测结果。" : _entry.Message;
                }

                if (_filter == ModelIssueFilter.All)
                {
                    return "未发现任何问题。";
                }

                return $"当前筛选条件下没有 {FilterDisplayName(_filter)} 问题。";
            }
        }

        /// <summary>当前选中的问题（筛选后列表中的对象）；无选中时为 null。</summary>
        public ModelInspectionIssue SelectedIssue => _selectedIssue;

        /// <summary>当前选中问题在筛选后列表中的下标；无选中时为 -1。</summary>
        public int SelectedFilteredIndex => _selectedIssue == null ? -1 : _filtered.IndexOf(_selectedIssue);

        public bool HasSelectedIssue => _selectedIssue != null;

        public string DetailSeverityText => _selectedIssue == null ? "—" : SeverityDisplayName(_selectedIssue.Severity);

        public string DetailSeverityLabel => _selectedIssue == null ? "—" : SeverityDisplayLabel(_selectedIssue.Severity);

        public string DetailCodeText => _selectedIssue == null ? "—" : _selectedIssue.Code;

        public string DetailLocationText => _selectedIssue == null
            ? "—"
            : (string.IsNullOrWhiteSpace(_selectedIssue.Location) ? "（无位置信息）" : _selectedIssue.Location);

        public string DetailMessageText => _selectedIssue == null
            ? "请选择一条问题查看详情。"
            : _selectedIssue.Message;

        /// <summary>清空选中状态（未选择任何模型）。筛选条件保持不变。</summary>
        public void SetNoSelection()
        {
            _hasSelection = false;
            _fileName = string.Empty;
            _entry = null;
            _selectedIssue = null;
            _filtered.Clear();
        }

        /// <summary>
        /// 设置当前选中的模型及其检测记录（entry 可为 null，表示该模型尚未检测）。
        /// 会清除之前选中的问题并重建清单；筛选条件保持不变。
        /// </summary>
        public void SetSelection(ModelInspectionEntry entry, string fileName)
        {
            _hasSelection = true;
            _fileName = fileName ?? (entry != null ? entry.FileName : string.Empty);
            _entry = entry;
            _selectedIssue = null;
            RebuildFiltered();
        }

        /// <summary>切换筛选条件并同步清单、数量与当前选中问题（被筛选隐藏的问题会从详情区移除）。</summary>
        public void SetFilter(ModelIssueFilter filter)
        {
            _filter = filter;
            RebuildFiltered();
            if (_selectedIssue != null && !_filtered.Contains(_selectedIssue))
            {
                _selectedIssue = null;
            }
        }

        /// <summary>
        /// 选中筛选后列表中的一条问题并更新详情；index 小于 0 表示清除选中，越界返回 false 且不改变当前选中。
        /// </summary>
        public bool SelectIssue(int filteredIndex)
        {
            if (filteredIndex < 0)
            {
                _selectedIssue = null;
                return true;
            }

            if (filteredIndex >= _filtered.Count)
            {
                return false;
            }

            _selectedIssue = _filtered[filteredIndex];
            return true;
        }

        /// <summary>清除当前选中的问题（详情区回到占位提示）。</summary>
        public void ClearSelectedIssue()
        {
            _selectedIssue = null;
        }

        /// <summary>筛选条件的中文显示名。</summary>
        public static string FilterDisplayName(ModelIssueFilter filter)
        {
            switch (filter)
            {
                case ModelIssueFilter.Error: return "Error";
                case ModelIssueFilter.Warning: return "Warning";
                case ModelIssueFilter.Info: return "Info";
                default: return "全部";
            }
        }

        /// <summary>问题级别的界面显示名。</summary>
        public static string SeverityDisplayName(ModelIssueSeverity severity)
        {
            switch (severity)
            {
                case ModelIssueSeverity.Error: return "Error";
                case ModelIssueSeverity.Warning: return "Warning";
                default: return "Info";
            }
        }

        /// <summary>问题级别的中文名称。</summary>
        public static string SeverityDisplayLabel(ModelIssueSeverity severity)
        {
            switch (severity)
            {
                case ModelIssueSeverity.Error: return "错误";
                case ModelIssueSeverity.Warning: return "警告";
                default: return "提示";
            }
        }

        private void RebuildFiltered()
        {
            _filtered.Clear();
            if (_entry == null || !_entry.HasReport)
            {
                return;
            }

            IReadOnlyList<ModelInspectionIssue> issues = _entry.Report.Issues;
            for (int i = 0; i < issues.Count; i++)
            {
                ModelInspectionIssue issue = issues[i];
                if (MatchesFilter(issue, _filter))
                {
                    _filtered.Add(issue);
                }
            }
        }

        private static bool MatchesFilter(ModelInspectionIssue issue, ModelIssueFilter filter)
        {
            switch (filter)
            {
                case ModelIssueFilter.Error:
                    return issue.Severity == ModelIssueSeverity.Error;
                case ModelIssueFilter.Warning:
                    return issue.Severity == ModelIssueSeverity.Warning;
                case ModelIssueFilter.Info:
                    return issue.Severity == ModelIssueSeverity.Info;
                default:
                    return true;
            }
        }
    }
}
