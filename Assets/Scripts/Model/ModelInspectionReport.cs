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
        private readonly ModelInspectionIssue[] _issues;

        private ModelInspectionReport(
            string formatId,
            string filePath,
            ModelCapabilities capabilities,
            bool inspectionSupported,
            ModelErrorCode errorCode,
            string summary,
            ModelInspectionIssue[] issues)
        {
            FormatId = formatId ?? string.Empty;
            FilePath = filePath ?? string.Empty;
            Capabilities = capabilities;
            InspectionSupported = inspectionSupported;
            ErrorCode = errorCode;
            Summary = summary ?? string.Empty;
            _issues = issues ?? Array.Empty<ModelInspectionIssue>();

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
        public int WarningCount { get; }
        public int InfoCount { get; }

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
                list);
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
                issues: new[] { issue });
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
                _issues);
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
