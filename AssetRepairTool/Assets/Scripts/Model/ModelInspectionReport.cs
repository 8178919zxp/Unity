using System;
using System.Collections.Generic;
using System.Text;

namespace AssetRepairTool.Model
{
    /// <summary>检测问题严重级别。</summary>
    public enum ModelIssueSeverity
    {
        /// <summary>提示信息，不影响文件可用性。</summary>
        Info = 0,

        /// <summary>警告：可能影响使用或保真，但不阻止读取。</summary>
        Warning = 1,

        /// <summary>错误：文件损坏、无法解析或能力不支持等需要处理的问题。</summary>
        Error = 2
    }

    /// <summary>检测报告中的单条问题。Code 用于程序判断（如 missing_normals），Message 用于界面/日志展示。</summary>
    public sealed class ModelInspectionIssue
    {
        public ModelInspectionIssue(ModelIssueSeverity severity, string code, string message, string location = "")
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new ArgumentException("问题代码不能为空。", nameof(code));
            }

            if (string.IsNullOrWhiteSpace(message))
            {
                throw new ArgumentException("问题说明不能为空。", nameof(message));
            }

            Severity = severity;
            Code = code.Trim();
            Message = message;
            Location = location ?? string.Empty;
        }

        public ModelIssueSeverity Severity { get; }

        /// <summary>机器可读的问题代码，例如 "missing_normals"、"unsupported_capability"。</summary>
        public string Code { get; }

        /// <summary>中文问题说明，可直接展示到界面或写入操作日志。</summary>
        public string Message { get; }

        /// <summary>可选的位置信息（例如面/行号），无则为空字符串。</summary>
        public string Location { get; }

        public override string ToString()
        {
            return string.IsNullOrEmpty(Location)
                ? $"[{Severity}] {Code}: {Message}"
                : $"[{Severity}] {Code} @ {Location}: {Message}";
        }
    }

    /// <summary>
    /// 只读模型检测报告：描述某个文件的检测能力依据、问题列表与汇总。
    /// 当编解码器未声明 Inspect 能力或检测过程异常时，通过 Unsupported 创建报告，
    /// 此时 InspectionSupported 为 false 且 ErrorCode 非 None，不能把报告当作“检测通过”。
    /// </summary>
    public sealed class ModelInspectionReport
    {
        private const string IssueLimitMarkerCode = "issue_limit_reached";

        private readonly ModelInspectionIssue[] _issues;
        private readonly Dictionary<string, int> _actualCodeCounts;

        private ModelInspectionReport(
            string formatId,
            string filePath,
            ModelCapabilities capabilities,
            bool inspectionSupported,
            ModelErrorCode errorCode,
            string summary,
            ModelInspectionIssue[] issues,
            IReadOnlyDictionary<string, int> actualCodeCounts,
            int? actualWarningCount = null)
        {
            FormatId = formatId ?? string.Empty;
            FilePath = filePath ?? string.Empty;
            Capabilities = capabilities;
            InspectionSupported = inspectionSupported;
            ErrorCode = errorCode;
            Summary = summary ?? string.Empty;
            _issues = issues ?? Array.Empty<ModelInspectionIssue>();

            _actualCodeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            if (actualCodeCounts != null)
            {
                foreach (KeyValuePair<string, int> pair in actualCodeCounts)
                {
                    if (!string.IsNullOrEmpty(pair.Key) && pair.Value > 0)
                    {
                        _actualCodeCounts[pair.Key] = pair.Value;
                    }
                }
            }
            else
            {
                for (int i = 0; i < _issues.Length; i++)
                {
                    string code = _issues[i].Code ?? string.Empty;
                    if (!_actualCodeCounts.TryGetValue(code, out int current))
                    {
                        current = 0;
                    }

                    _actualCodeCounts[code] = current + 1;
                }
            }

            int errors = 0;
            int warnings = 0;
            int infos = 0;
            for (int i = 0; i < _issues.Length; i++)
            {
                switch (_issues[i].Severity)
                {
                    case ModelIssueSeverity.Error:
                        errors++;
                        break;
                    case ModelIssueSeverity.Warning:
                        warnings++;
                        break;
                    default:
                        infos++;
                        break;
                }
            }

            ErrorCount = errors;
            WarningCount = warnings;
            InfoCount = infos;

            int displayedWarnings = 0;
            for (int i = 0; i < _issues.Length; i++)
            {
                if (_issues[i].Severity == ModelIssueSeverity.Warning &&
                    !string.Equals(_issues[i].Code, IssueLimitMarkerCode, StringComparison.Ordinal))
                {
                    displayedWarnings++;
                }
            }

            if (actualWarningCount.HasValue && actualWarningCount.Value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(actualWarningCount), "实际警告数量不能为负数。");
            }

            if (actualWarningCount.HasValue && actualWarningCount.Value < displayedWarnings)
            {
                throw new ArgumentException(
                    $"实际警告数量（{actualWarningCount.Value}）不能小于已展示警告数量（{displayedWarnings}）。",
                    nameof(actualWarningCount));
            }

            DisplayedWarningCount = displayedWarnings;
            ActualWarningCount = actualWarningCount ?? displayedWarnings;
            TruncatedWarningCount = ActualWarningCount - displayedWarnings;

            int total = 0;
            foreach (KeyValuePair<string, int> pair in _actualCodeCounts)
            {
                total += pair.Value;
            }

            TotalIssueCount = total;
            ListedIssueCount = _issues.Length;
            int listedActual = 0;
            for (int i = 0; i < _issues.Length; i++)
            {
                if (!string.Equals(_issues[i].Code, IssueLimitMarkerCode, StringComparison.Ordinal))
                {
                    listedActual++;
                }
            }

            TruncatedIssueCount = total > listedActual ? total - listedActual : 0;
        }

        /// <summary>被检测格式 ID；未知格式时可能为空字符串。</summary>
        public string FormatId { get; }

        /// <summary>被检测的文件路径（按调用方传入原样保留）。</summary>
        public string FilePath { get; }

        /// <summary>检测时依据的编解码器能力声明。</summary>
        public ModelCapabilities Capabilities { get; }

        /// <summary>本次检测是否由支持 Inspect 能力的编解码器执行。</summary>
        public bool InspectionSupported { get; }

        /// <summary>检测过程的结果码：正常完成为 None，未支持/失败时为对应错误码。</summary>
        public ModelErrorCode ErrorCode { get; }

        /// <summary>人类可读的汇总说明。</summary>
        public string Summary { get; }

        public IReadOnlyList<ModelInspectionIssue> Issues => _issues;

        public int ErrorCount { get; }

        /// <summary>报告中列出的 Warning 级问题条数（含 issue_limit_reached 截断提示条目）。</summary>
        public int WarningCount { get; }

        public int InfoCount { get; }

        /// <summary>实际警告总数（含因解析警告上限未逐条列出的条目，不含截断提示条目）。</summary>
        public int ActualWarningCount { get; }

        /// <summary>报告中逐条展示的实际警告条目数（不含 issue_limit_reached 截断提示）。</summary>
        public int DisplayedWarningCount { get; }

        /// <summary>因展示上限被截断、未逐条列出的警告条目数（ActualWarningCount - DisplayedWarningCount）。</summary>
        public int TruncatedWarningCount { get; }

        /// <summary>实际检出问题总数（按真实计数，不受展示截断影响）。</summary>
        public int TotalIssueCount { get; }

        /// <summary>报告中实际列出的问题条数（含 issue_limit_reached 截断提示条目）。</summary>
        public int ListedIssueCount { get; }

        /// <summary>被展示上限截断、未逐条列出但计入实际总数的问题条数。</summary>
        public int TruncatedIssueCount { get; }

        /// <summary>按问题代码查询实际问题总数（包含被展示截断的条目）。</summary>
        public int GetTotalIssueCount(string code)
        {
            if (string.IsNullOrEmpty(code))
            {
                return 0;
            }

            return _actualCodeCounts.TryGetValue(code, out int count) ? count : 0;
        }

        /// <summary>各问题代码的实际总数快照（只读）。</summary>
        public IReadOnlyDictionary<string, int> ActualCodeCounts => _actualCodeCounts;

        public bool HasErrors => ErrorCount > 0;
        public bool HasWarnings => WarningCount > 0;

        /// <summary>检测受支持、无错误且无警告时为 true（仅含 Info 不影响“干净”判定）。</summary>
        public bool IsClean => InspectionSupported && ErrorCode == ModelErrorCode.None && !HasErrors && !HasWarnings;

        /// <summary>创建正常完成的检测报告。issues 可为空；summary 为空时自动生成汇总文案。</summary>
        public static ModelInspectionReport Create(
            string formatId,
            string filePath,
            ModelCapabilities capabilities,
            IEnumerable<ModelInspectionIssue> issues = null,
            string summary = null)
        {
            if (string.IsNullOrWhiteSpace(formatId))
            {
                throw new ArgumentException("检测报告的格式 ID 不能为空。", nameof(formatId));
            }

            ModelInspectionIssue[] list = MaterializeIssues(issues);
            string resolvedSummary = string.IsNullOrWhiteSpace(summary)
                ? BuildDefaultSummary(formatId.Trim().ToLowerInvariant(), list)
                : summary;
            return new ModelInspectionReport(
                formatId.Trim().ToLowerInvariant(),
                filePath,
                capabilities,
                inspectionSupported: true,
                errorCode: ModelErrorCode.None,
                resolvedSummary,
                list,
                null);
        }

        /// <summary>
        /// 创建带真实问题计数的检测报告（用于报告展示被按代码截断时仍能按实际总数校验）：
        /// actualCodeCounts 必须覆盖所有展示问题代码且计数不小于展示条数（不含 issue_limit_reached 提示条目）。
        /// </summary>
        public static ModelInspectionReport CreateWithTotals(
            string formatId,
            string filePath,
            ModelCapabilities capabilities,
            IEnumerable<ModelInspectionIssue> issues,
            string summary,
            IReadOnlyDictionary<string, int> actualCodeCounts,
            int? actualWarningCount = null)
        {
            if (string.IsNullOrWhiteSpace(formatId))
            {
                throw new ArgumentException("检测报告的格式 ID 不能为空。", nameof(formatId));
            }

            if (actualCodeCounts == null)
            {
                throw new ArgumentNullException(nameof(actualCodeCounts));
            }

            ModelInspectionIssue[] list = MaterializeIssues(issues);
            var listedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < list.Length; i++)
            {
                string code = list[i].Code ?? string.Empty;
                if (string.Equals(code, IssueLimitMarkerCode, StringComparison.Ordinal))
                {
                    continue;
                }

                listedCounts.TryGetValue(code, out int current);
                listedCounts[code] = current + 1;
            }

            foreach (KeyValuePair<string, int> pair in listedCounts)
            {
                if (!actualCodeCounts.TryGetValue(pair.Key, out int actual) || actual < pair.Value)
                {
                    throw new ArgumentException(
                        $"实际问题计数缺少问题代码「{pair.Key}」或小于展示条数（展示 {pair.Value}）。",
                        nameof(actualCodeCounts));
                }
            }

            foreach (KeyValuePair<string, int> pair in actualCodeCounts)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value < 0)
                {
                    throw new ArgumentException("实际问题计数不能包含空代码或负数。", nameof(actualCodeCounts));
                }
            }

            string resolvedSummary = string.IsNullOrWhiteSpace(summary)
                ? BuildDefaultSummary(formatId.Trim().ToLowerInvariant(), list)
                : summary;
            return new ModelInspectionReport(
                formatId.Trim().ToLowerInvariant(),
                filePath,
                capabilities,
                inspectionSupported: true,
                errorCode: ModelErrorCode.None,
                resolvedSummary,
                list,
                actualCodeCounts,
                actualWarningCount);
        }

        /// <summary>
        /// 创建“未能执行检测”的报告（无对应编解码器、未声明 Inspect 能力、路径非法或检测异常）。
        /// 报告始终包含一条 Error 级别问题，IsClean 为 false。
        /// issueCode 为空时按既有规则回退为 inspection_not_supported / inspection_unavailable；
        /// 编解码器可传入更具体的问题代码（如 invalid_index）与位置（如 line 4）。
        /// </summary>
        public static ModelInspectionReport Unsupported(
            string formatId,
            string filePath,
            ModelCapabilities capabilities,
            string message,
            ModelErrorCode errorCode = ModelErrorCode.UnsupportedCapability,
            string issueCode = null,
            string location = "")
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                throw new ArgumentException("检测失败说明不能为空。", nameof(message));
            }

            ModelErrorCode resolvedCode = errorCode == ModelErrorCode.None
                ? ModelErrorCode.UnsupportedCapability
                : errorCode;
            string resolvedIssueCode = !string.IsNullOrWhiteSpace(issueCode)
                ? issueCode.Trim()
                : (resolvedCode == ModelErrorCode.UnsupportedCapability
                    ? "inspection_not_supported"
                    : "inspection_unavailable");
            var issue = new ModelInspectionIssue(ModelIssueSeverity.Error, resolvedIssueCode, message, location ?? string.Empty);
            return new ModelInspectionReport(
                formatId ?? string.Empty,
                filePath,
                capabilities,
                inspectionSupported: false,
                errorCode: resolvedCode,
                summary: message,
                issues: new[] { issue },
                actualCodeCounts: null);
        }

        /// <summary>返回仅文件路径不同的报告副本（用于把基于临时快照的检测结果映射回原始源文件路径）。</summary>
        public ModelInspectionReport WithFilePath(string filePath)
        {
            return new ModelInspectionReport(
                FormatId,
                filePath ?? string.Empty,
                Capabilities,
                InspectionSupported,
                ErrorCode,
                Summary,
                _issues,
                _actualCodeCounts,
                ActualWarningCount);
        }

        private static ModelInspectionIssue[] MaterializeIssues(IEnumerable<ModelInspectionIssue> issues)
        {
            if (issues == null)
            {
                return Array.Empty<ModelInspectionIssue>();
            }

            var list = new List<ModelInspectionIssue>();
            foreach (ModelInspectionIssue issue in issues)
            {
                if (issue == null)
                {
                    throw new ArgumentException("检测问题列表中不能包含 null。", nameof(issues));
                }

                list.Add(issue);
            }

            return list.ToArray();
        }

        private static string BuildDefaultSummary(string formatId, ModelInspectionIssue[] issues)
        {
            int errors = 0;
            int warnings = 0;
            int infos = 0;
            for (int i = 0; i < issues.Length; i++)
            {
                switch (issues[i].Severity)
                {
                    case ModelIssueSeverity.Error:
                        errors++;
                        break;
                    case ModelIssueSeverity.Warning:
                        warnings++;
                        break;
                    default:
                        infos++;
                        break;
                }
            }

            var builder = new StringBuilder();
            builder.Append("格式 ").Append(formatId).Append(" 检测完成：错误 ")
                .Append(errors).Append("，警告 ").Append(warnings).Append("，提示 ").Append(infos).Append("。");
            return builder.ToString();
        }
    }
}
