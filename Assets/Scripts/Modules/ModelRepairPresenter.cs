using System;
using System.Collections.Generic;
using System.Text;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Model;
using AssetRepairTool.Recheck;
using AssetRepairTool.Services;

namespace AssetRepairTool.Modules
{
    /// <summary>自动修复区域的界面阶段。</summary>
    public enum ModelRepairPhase
    {
        /// <summary>没有选中模型。</summary>
        NoSelection = 0,

        /// <summary>选中的不是受支持的 OBJ 模型。</summary>
        Unsupported = 1,

        /// <summary>已选 OBJ，尚未生成预览。</summary>
        Idle = 2,

        /// <summary>预览就绪且允许执行。</summary>
        PreviewReady = 3,

        /// <summary>预览确认没有可修复内容（无需修复）。</summary>
        PreviewNoChanges = 4,

        /// <summary>预览被阻断，不可执行。</summary>
        PreviewBlocked = 5,

        /// <summary>旧预览已失效（规则/输出路径/素材变化或文件状态变化）。</summary>
        PreviewInvalidated = 6,

        /// <summary>正在同步执行修复（用于界面禁用与“正在修复”状态）。</summary>
        Executing = 7,

        /// <summary>修复成功并通过修复后验证。</summary>
        Succeeded = 8,

        /// <summary>修复失败（含复检失败、输出路径、写入、校验或异常）。</summary>
        Failed = 9,

        /// <summary>执行时发现无需修复（未生成文件）。</summary>
        NoChangesResult = 10
    }

    /// <summary>状态文字配色语义，供 Controller 映射到 USS 类。</summary>
    public enum ModelRepairTone
    {
        Muted = 0,
        Info = 1,
        Ok = 2,
        Warn = 3,
        Error = 4
    }

    /// <summary>界面上的单条修复规则选项。</summary>
    public sealed class ModelRepairRuleOption
    {
        public ModelRepairRuleOption(string ruleId, string displayName)
        {
            RuleId = ruleId ?? string.Empty;
            DisplayName = displayName ?? string.Empty;
        }

        public string RuleId { get; }

        public string DisplayName { get; }
    }

    /// <summary>
    /// 3D 模型自动修复区域的纯 C# 视图状态（不依赖 UnityEngine/UI Toolkit，便于底层自动化测试）：
    /// - 规则选择（默认三项全选，可任意取消，顺序固定顶点→UV→法线）；
    /// - 输出路径、预览、结果与执行中状态；
    /// - 预览绑定当前素材 ID 与导入时文件快照；规则/输出路径/素材变化时旧预览立即失效，绝不把过期预览当作可执行；
    /// - 预览只读，NoChanges 显示为“无需修复”，失败明确显示原因与清理/残留信息，不伪装成功。
    /// </summary>
    public sealed class ModelRepairPresenter
    {
        /// <summary>界面提供的三条 OBJ 修复规则（默认固定顺序与默认文案）。</summary>
        public static readonly IReadOnlyList<ModelRepairRuleOption> RuleOptions = new[]
        {
            new ModelRepairRuleOption(UnusedVertexRepairRule.RuleIdValue, "删除未使用顶点"),
            new ModelRepairRuleOption(UnusedTexCoordRepairRule.RuleIdValue, "删除未使用 UV"),
            new ModelRepairRuleOption(UnusedNormalRepairRule.RuleIdValue, "删除未使用法线")
        };

        private readonly HashSet<string> _selectedRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private bool _hasSelection;
        private bool _isSupported;
        private string _assetId = string.Empty;
        private string _fileName = string.Empty;
        private AssetFileSnapshot _snapshot;

        private string _outputPath = string.Empty;
        private string _outputError = string.Empty;

        private ModelRepairPreview _preview;
        private IReadOnlyList<string> _previewRuleIds = Array.Empty<string>();
        private bool _previewInvalidated;
        private bool _previewBuildFailed;
        private string _invalidReason = string.Empty;

        private ModelRepairResult _result;
        private string _executionError = string.Empty;
        private string _executionOutputPath = string.Empty;
        private bool _executing;

        public ModelRepairPresenter()
        {
            for (int i = 0; i < RuleOptions.Count; i++)
            {
                _selectedRules.Add(RuleOptions[i].RuleId);
            }
        }

        // ------------------------------------------------------------------ 基本状态

        public bool HasSelection => _hasSelection;

        /// <summary>当前选中的是否为受支持的 OBJ 模型。</summary>
        public bool IsSupportedSelection => _hasSelection && _isSupported;

        public string AssetId => _assetId;

        public string FileName => _fileName;

        /// <summary>当前选中模型名称（未选择时为明确提示）。</summary>
        public string ModelName => _hasSelection
            ? (string.IsNullOrWhiteSpace(_fileName) ? "未命名模型" : _fileName)
            : "未选择模型";

        public bool IsExecuting => _executing;

        public bool HasPreview => _preview != null;

        public ModelRepairPreview Preview => _preview;

        public bool IsPreviewInvalidated => _previewInvalidated;

        public bool HasResult => _result != null || !string.IsNullOrEmpty(_executionError);

        public ModelRepairResult Result => _result;

        public string OutputPath => _outputPath;

        public bool HasOutputPath => !string.IsNullOrWhiteSpace(_outputPath);

        /// <summary>输出路径选择/对话框错误提示（成功选择路径或切换素材后清空）。</summary>
        public string OutputErrorText => string.IsNullOrEmpty(_outputError) ? "—" : _outputError;

        /// <summary>当前界面阶段。</summary>
        public ModelRepairPhase Phase
        {
            get
            {
                if (!_hasSelection)
                {
                    return ModelRepairPhase.NoSelection;
                }

                if (!_isSupported)
                {
                    return ModelRepairPhase.Unsupported;
                }

                if (_executing)
                {
                    return ModelRepairPhase.Executing;
                }

                if (_preview != null)
                {
                    if (_preview.Status == ModelRepairStatus.Ready)
                    {
                        return ModelRepairPhase.PreviewReady;
                    }

                    return _preview.Status == ModelRepairStatus.NoChanges
                        ? ModelRepairPhase.PreviewNoChanges
                        : ModelRepairPhase.PreviewBlocked;
                }

                if (_result != null)
                {
                    if (_result.Status == ModelRepairStatus.Success)
                    {
                        return ModelRepairPhase.Succeeded;
                    }

                    return _result.Status == ModelRepairStatus.NoChanges
                        ? ModelRepairPhase.NoChangesResult
                        : ModelRepairPhase.Failed;
                }

                if (!string.IsNullOrEmpty(_executionError))
                {
                    return ModelRepairPhase.Failed;
                }

                if (_previewInvalidated)
                {
                    return ModelRepairPhase.PreviewInvalidated;
                }

                return ModelRepairPhase.Idle;
            }
        }

        // ------------------------------------------------------------------ 按钮可用性

        public bool CanChooseOutput => _hasSelection && _isSupported && !_executing;

        public bool CanBuildPreview => _hasSelection && _isSupported && !_executing &&
                                       !string.IsNullOrWhiteSpace(_outputPath) && _selectedRules.Count > 0;

        /// <summary>
        /// 是否允许执行：必须有有效且未失效的可执行预览，且预览绑定的素材 ID 与快照仍与当前选中项一致。
        /// </summary>
        public bool CanExecute => _preview != null &&
                                  _preview.Status == ModelRepairStatus.Ready &&
                                  !_executing &&
                                  _hasSelection &&
                                  _isSupported &&
                                  string.Equals(_preview.AssetId, _assetId, StringComparison.Ordinal) &&
                                  ReferenceEquals(_preview.Snapshot, _snapshot);

        // ------------------------------------------------------------------ 状态文字与提示

        public string StatusText
        {
            get
            {
                switch (Phase)
                {
                    case ModelRepairPhase.NoSelection:
                        return "未选择模型";
                    case ModelRepairPhase.Unsupported:
                        return "暂不支持";
                    case ModelRepairPhase.Executing:
                        return "正在修复…";
                    case ModelRepairPhase.PreviewReady:
                        return "预览就绪：可执行修复";
                    case ModelRepairPhase.PreviewNoChanges:
                        return "无需修复";
                    case ModelRepairPhase.PreviewBlocked:
                        return "无法执行修复";
                    case ModelRepairPhase.Succeeded:
                        return "修复成功";
                    case ModelRepairPhase.NoChangesResult:
                        return "无需修复";
                    case ModelRepairPhase.Failed:
                        return "修复失败";
                    case ModelRepairPhase.PreviewInvalidated:
                        return _previewBuildFailed ? "预览生成失败" : "预览已失效";
                    default:
                        return "尚未生成预览";
                }
            }
        }

        public ModelRepairTone StatusTone
        {
            get
            {
                switch (Phase)
                {
                    case ModelRepairPhase.Succeeded:
                    case ModelRepairPhase.PreviewReady:
                        return ModelRepairTone.Ok;
                    case ModelRepairPhase.Unsupported:
                    case ModelRepairPhase.PreviewInvalidated:
                        return ModelRepairTone.Warn;
                    case ModelRepairPhase.Executing:
                    case ModelRepairPhase.PreviewNoChanges:
                    case ModelRepairPhase.NoChangesResult:
                        return ModelRepairTone.Info;
                    case ModelRepairPhase.Failed:
                    case ModelRepairPhase.PreviewBlocked:
                        return ModelRepairTone.Error;
                    default:
                        return ModelRepairTone.Muted;
                }
            }
        }

        /// <summary>顶部引导/说明文字（未选择、不支持、预览结论、失败原因等）。</summary>
        public string HintText
        {
            get
            {
                if (!_hasSelection)
                {
                    return "请在左侧文件列表中选择一个 OBJ 模型文件后再进行自动修复。";
                }

                if (!_isSupported)
                {
                    return "当前版本仅支持 OBJ 模型的自动修复，所选文件暂不支持。";
                }

                if (_executing)
                {
                    return "正在执行修复并重新检测，请稍候…";
                }

                if (_preview != null)
                {
                    if (_preview.Status == ModelRepairStatus.Ready)
                    {
                        return "预览已生成：请核对下方预览后点击“执行修复”。修复结果将另存为新文件，不会修改源文件。";
                    }

                    if (_preview.Status == ModelRepairStatus.NoChanges)
                    {
                        return string.IsNullOrWhiteSpace(_preview.BlockingReason)
                            ? "未发现可自动修复的问题（未使用顶点/UV/法线均为 0），无需修复。"
                            : _preview.BlockingReason;
                    }

                    return string.IsNullOrWhiteSpace(_preview.BlockingReason)
                        ? "当前无法执行修复。"
                        : _preview.BlockingReason;
                }

                if (_result != null)
                {
                    if (_result.Status == ModelRepairStatus.Success)
                    {
                        return string.IsNullOrWhiteSpace(_result.Summary) ? "修复完成，已通过修复后重新检测。" : _result.Summary;
                    }

                    if (_result.Status == ModelRepairStatus.NoChanges)
                    {
                        return string.IsNullOrWhiteSpace(_result.FailureReason)
                            ? "未发现可自动修复的问题，无需修复（未生成文件）。"
                            : _result.FailureReason;
                    }

                    return string.IsNullOrWhiteSpace(_result.FailureReason) ? "修复失败。" : _result.FailureReason;
                }

                if (!string.IsNullOrEmpty(_executionError))
                {
                    return _executionError;
                }

                if (_outputError.Length > 0)
                {
                    return "输出路径选择失败，请重新选择输出路径。";
                }

                if (_previewInvalidated)
                {
                    string prefix = _previewBuildFailed ? "生成修复预览失败：" : "旧预览已失效：";
                    return string.IsNullOrEmpty(_invalidReason)
                        ? "请重新生成修复预览。"
                        : prefix + _invalidReason + (_previewBuildFailed ? string.Empty : " 请重新生成修复预览。");
                }

                if (string.IsNullOrWhiteSpace(_outputPath))
                {
                    return "请先点击“选择输出路径…”指定新的 .obj 输出位置（不能位于源文件所在目录，且不会覆盖已有文件）。";
                }

                if (_selectedRules.Count == 0)
                {
                    return "请至少选择一项修复规则。";
                }

                return "点击“生成修复预览”查看预计删除数量与风险提示；预览只读，不会写入任何文件或产生操作日志。";
            }
        }

        // ------------------------------------------------------------------ 规则与输出路径

        public IReadOnlyList<string> SelectedRuleIds
        {
            get
            {
                var selected = new List<string>(RuleOptions.Count);
                for (int i = 0; i < RuleOptions.Count; i++)
                {
                    if (_selectedRules.Contains(RuleOptions[i].RuleId))
                    {
                        selected.Add(RuleOptions[i].RuleId);
                    }
                }

                return selected.AsReadOnly();
            }
        }

        public int SelectedRuleCount => _selectedRules.Count;

        public bool IsRuleSelected(string ruleId)
        {
            string canonical = CanonicalRuleId(ruleId);
            return canonical != null && _selectedRules.Contains(canonical);
        }

        /// <summary>切换一条规则的选中状态；状态确实变化时使旧预览/结果失效并返回 true。</summary>
        public bool SetRuleSelected(string ruleId, bool selected)
        {
            string canonical = CanonicalRuleId(ruleId);
            if (canonical == null)
            {
                return false;
            }

            bool currently = _selectedRules.Contains(canonical);
            if (currently == selected)
            {
                return false;
            }

            if (selected)
            {
                _selectedRules.Add(canonical);
            }
            else
            {
                _selectedRules.Remove(canonical);
            }

            InvalidatePreview("修复规则选择已变化，旧预览已失效。", clearResult: true);
            return true;
        }

        /// <summary>设置输出路径；路径确实变化时使旧预览/结果失效并返回 true。</summary>
        public bool SetOutputPath(string outputPath)
        {
            string normalized = (outputPath ?? string.Empty).Trim();
            if (string.Equals(normalized, _outputPath ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            {
                _outputError = string.Empty;
                return false;
            }

            _outputPath = normalized;
            _outputError = string.Empty;
            InvalidatePreview("输出路径已变化，旧预览已失效。", clearResult: true);
            return true;
        }

        /// <summary>记录输出路径选择失败原因（不影响已选路径与已有预览）。</summary>
        public void SetOutputError(string message)
        {
            _outputError = message ?? string.Empty;
        }

        // ------------------------------------------------------------------ 预览

        /// <summary>记录一次预览结果；若预览的素材 ID/快照与当前选中项不匹配，则视为无效并拒绝绑定。</summary>
        public void SetPreview(ModelRepairPreview preview, IReadOnlyList<string> selectedRuleIds)
        {
            if (preview == null)
            {
                SetPreviewError("修复服务未返回预览结果。");
                return;
            }

            if (!_hasSelection ||
                !string.Equals(preview.AssetId, _assetId, StringComparison.Ordinal) ||
                !ReferenceEquals(preview.Snapshot, _snapshot))
            {
                ClearPreviewState();
                _previewInvalidated = true;
                _previewBuildFailed = true;
                _invalidReason = "预览与当前所选素材或文件快照不匹配，已拒绝使用该预览。";
                _result = null;
                _executionError = string.Empty;
                _executionOutputPath = string.Empty;
                return;
            }

            var ids = new List<string>();
            if (selectedRuleIds != null)
            {
                for (int i = 0; i < selectedRuleIds.Count; i++)
                {
                    string canonical = CanonicalRuleId(selectedRuleIds[i]);
                    if (canonical != null)
                    {
                        ids.Add(canonical);
                    }
                }
            }

            _preview = preview;
            _previewRuleIds = ids.AsReadOnly();
            _previewInvalidated = false;
            _previewBuildFailed = false;
            _invalidReason = string.Empty;
            _result = null;
            _executionError = string.Empty;
            _executionOutputPath = string.Empty;
            _outputError = string.Empty;
        }

        /// <summary>记录预览生成过程中的服务/异常失败（不伪装为可执行）。</summary>
        public void SetPreviewError(string message)
        {
            ClearPreviewState();
            _previewInvalidated = true;
            _previewBuildFailed = true;
            _invalidReason = string.IsNullOrWhiteSpace(message) ? "生成修复预览失败。" : message;
            _result = null;
            _executionError = string.Empty;
            _executionOutputPath = string.Empty;
        }

        /// <summary>
        /// 使旧预览失效。clearResult 为 true 时同时清除上一次结果（输入变化或素材变化）；
        /// 为 false 时仅清除预览（如切回模块时发现源文件状态变化），保留已有结果记录。
        /// </summary>
        public void InvalidatePreview(string reason, bool clearResult)
        {
            if (_preview != null)
            {
                ClearPreviewState();
                _previewInvalidated = true;
                _previewBuildFailed = false;
                _invalidReason = reason ?? string.Empty;
            }
            else if (_previewInvalidated && clearResult)
            {
                _invalidReason = string.IsNullOrWhiteSpace(reason) ? _invalidReason : reason;
            }

            if (clearResult)
            {
                _result = null;
                _executionError = string.Empty;
                _executionOutputPath = string.Empty;
            }
        }

        public string PreviewSourceText => _preview != null ? _preview.FileName : "—";

        public string PreviewOutputText => _preview != null
            ? (string.IsNullOrWhiteSpace(_preview.OutputPath) ? "—" : _preview.OutputPath)
            : "—";

        public string PreviewBeforeText => _preview != null ? FormatReportConclusion(_preview.BeforeReport) : "—";

        /// <summary>每条规则预计删除数量（包含预计删除 0 个的已选规则）。</summary>
        public string PreviewRulesText
        {
            get
            {
                if (_preview == null)
                {
                    return "—";
                }

                if (_previewRuleIds == null || _previewRuleIds.Count == 0)
                {
                    return "—";
                }

                if (!HasComputedPreviewPlan(_preview))
                {
                    return "—（预览被阻断，未估算删除数量）";
                }

                var lines = new List<string>(_previewRuleIds.Count);
                for (int i = 0; i < _previewRuleIds.Count; i++)
                {
                    string ruleId = _previewRuleIds[i];
                    int removed = 0;
                    if (_preview.PlannedRules != null)
                    {
                        for (int j = 0; j < _preview.PlannedRules.Count; j++)
                        {
                            ModelRepairRuleSummary summary = _preview.PlannedRules[j];
                            if (summary != null && string.Equals(summary.RuleId, ruleId, StringComparison.OrdinalIgnoreCase))
                            {
                                removed = summary.RemovedCount;
                                break;
                            }
                        }
                    }

                    lines.Add($"{RuleDisplayName(ruleId)}：预计删除 {removed} 个");
                }

                return string.Join("\n", lines);
            }
        }

        public string PreviewTotalText => _preview == null
            ? "—"
            : (HasComputedPreviewPlan(_preview) ? $"预计共删除 {_preview.TotalRemovedCount} 项" : "—（未计算）");

        public string PreviewVerdictText
        {
            get
            {
                if (_preview == null)
                {
                    if (_previewInvalidated)
                    {
                        return string.IsNullOrEmpty(_invalidReason) ? "预览已失效，请重新生成。" : "预览已失效：" + _invalidReason;
                    }

                    return "尚未生成修复预览。";
                }

                switch (_preview.Status)
                {
                    case ModelRepairStatus.Ready:
                        return "允许执行：点击“执行修复”另存新文件，不会修改源文件。";
                    case ModelRepairStatus.NoChanges:
                        return "无需修复：未发现可自动删除的未使用数据，不会执行修复或生成文件。";
                    default:
                        return "不可执行：" + (string.IsNullOrWhiteSpace(_preview.BlockingReason) ? "预览未通过校验。" : _preview.BlockingReason);
                }
            }
        }

        public string PreviewWarningsText
        {
            get
            {
                if (_preview == null)
                {
                    return "—";
                }

                IReadOnlyList<string> warnings = _preview.Warnings;
                if (warnings == null || warnings.Count == 0)
                {
                    return "无额外风险提示。";
                }

                var builder = new StringBuilder();
                for (int i = 0; i < warnings.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append('\n');
                    }

                    builder.Append(i + 1).Append(". ").Append(warnings[i]);
                }

                return builder.ToString();
            }
        }

        // ------------------------------------------------------------------ 执行

        /// <summary>进入“正在执行”状态（由 Flow 在确认可执行后调用）；返回是否成功进入。</summary>
        public bool BeginExecuting()
        {
            if (!CanExecute)
            {
                return false;
            }

            _executing = true;
            ClearPreviewState();
            _result = null;
            _executionError = string.Empty;
            _executionOutputPath = string.Empty;
            _outputError = string.Empty;
            return true;
        }

        /// <summary>记录修复结果（成功/无需修复/失败），退出执行中状态。</summary>
        public void SetResult(ModelRepairResult result)
        {
            _executing = false;
            if (result == null)
            {
                SetExecutionException("修复服务未返回结果，无法确认修复状态。", _outputPath);
                return;
            }

            ClearPreviewState();
            _result = result;
            _executionError = string.Empty;
            _executionOutputPath = result.OutputPath ?? string.Empty;
        }

        /// <summary>记录执行过程异常（不伪装成功，保留输出路径供用户手动检查）。</summary>
        public void SetExecutionException(string message, string outputPath)
        {
            _executing = false;
            ClearPreviewState();
            _result = null;
            _executionError = string.IsNullOrWhiteSpace(message) ? "修复执行发生异常。" : message;
            _executionOutputPath = outputPath ?? string.Empty;
        }

        /// <summary>执行被取消（例如排队期间所选素材变化），不修改任何文件。</summary>
        public void CancelExecuting(string reason)
        {
            _executing = false;
            ClearPreviewState();
            _result = null;
            _executionError = string.Empty;
            _executionOutputPath = string.Empty;
            _previewInvalidated = true;
            _previewBuildFailed = false;
            _invalidReason = string.IsNullOrWhiteSpace(reason) ? "本次修复未执行。" : reason;
        }

        /// <summary>兜底复位执行中标记（幂等）。</summary>
        public void EndExecuting()
        {
            _executing = false;
        }

        // ------------------------------------------------------------------ 结果区文本

        public string ResultStatusText
        {
            get
            {
                if (_result == null)
                {
                    return string.IsNullOrEmpty(_executionError) ? "尚未执行修复" : "修复失败：执行异常";
                }

                switch (_result.Status)
                {
                    case ModelRepairStatus.Success:
                        return "修复成功（已通过修复后验证）";
                    case ModelRepairStatus.NoChanges:
                        return "无需修复（未生成文件）";
                    default:
                        return "修复失败：" + StatusDisplayName(_result.Status);
                }
            }
        }

        public string ResultOutputText
        {
            get
            {
                if (_result == null)
                {
                    return string.IsNullOrEmpty(_executionError) || string.IsNullOrWhiteSpace(_executionOutputPath)
                        ? "—"
                        : _executionOutputPath;
                }

                if (string.IsNullOrWhiteSpace(_result.OutputPath))
                {
                    return "—";
                }

                return string.IsNullOrWhiteSpace(_result.MaterialLibraryOutputPath)
                    ? _result.OutputPath
                    : $"{_result.OutputPath}（配套材质库：{_result.MaterialLibraryOutputPath}）";
            }
        }

        public string ResultRulesText
        {
            get
            {
                if (_result == null)
                {
                    return "—";
                }

                if (_result.Rules == null || _result.Rules.Count == 0)
                {
                    if (_result.Status == ModelRepairStatus.NoChanges)
                    {
                        return "无删除项（无需修复）";
                    }

                    if (_result.Status == ModelRepairStatus.Success)
                    {
                        return _result.TotalRemovedCount > 0 ? $"共删除 {_result.TotalRemovedCount} 项" : "无删除项";
                    }

                    return "未执行删除";
                }

                bool actual = _result.Status == ModelRepairStatus.Success;
                var lines = new List<string>(_result.Rules.Count + 1);
                for (int i = 0; i < _result.Rules.Count; i++)
                {
                    ModelRepairRuleSummary summary = _result.Rules[i];
                    if (summary == null)
                    {
                        continue;
                    }

                    string displayName = string.IsNullOrWhiteSpace(summary.DisplayName)
                        ? RuleDisplayName(summary.RuleId)
                        : summary.DisplayName;
                    lines.Add($"{displayName}：{(actual ? "实际删除" : "计划删除")} {summary.RemovedCount} 个");
                }

                lines.Add($"共删除 {_result.TotalRemovedCount} 项");
                return string.Join("\n", lines);
            }
        }

        public string ResultReportsText
        {
            get
            {
                if (_result == null)
                {
                    return "—";
                }

                string before = _result.BeforeReport != null
                    ? FormatReportConclusion(_result.BeforeReport)
                    : "未获取到修复前报告";
                if (_result.AfterReport != null)
                {
                    return $"修复前：{before} → 修复后：{FormatReportConclusion(_result.AfterReport)}";
                }

                return $"修复前：{before} → 修复后未完成重新检测";
            }
        }

        public string ResultVerifiedText
        {
            get
            {
                if (_result == null)
                {
                    return string.IsNullOrEmpty(_executionError) ? "—" : "未执行修复后验证";
                }

                if (_result.Status == ModelRepairStatus.Success)
                {
                    return "是：已重新读取输出文件并通过检测与数据一致性校验，源文件与源 MTL 未修改";
                }

                if (_result.AfterReport != null)
                {
                    return "否：修复后重新检测/数据校验未通过";
                }

                return "未执行修复后验证（未生成可验证的输出文件）";
            }
        }

        public string ResultFailureText
        {
            get
            {
                if (_result == null)
                {
                    return string.IsNullOrEmpty(_executionError) ? "—" : _executionError;
                }

                if (_result.Status == ModelRepairStatus.Success)
                {
                    return "—";
                }

                if (!string.IsNullOrWhiteSpace(_result.FailureReason))
                {
                    return _result.FailureReason;
                }

                if (_result.Status == ModelRepairStatus.NoChanges)
                {
                    return "未发现可自动修复的问题，无需修复。";
                }

                return "修复失败。";
            }
        }

        public string ResultCleanupText
        {
            get
            {
                if (_result == null)
                {
                    if (string.IsNullOrEmpty(_executionError))
                    {
                        return "—";
                    }

                    return FormatExceptionCleanupText(_executionOutputPath);
                }

                return FormatCleanupText(
                    _result.Status == ModelRepairStatus.Success,
                    _result.CleanupAttempted,
                    _result.CleanupSucceeded,
                    _result.OutputPath,
                    _result.MaterialLibraryOutputPath,
                    _result.ResidualPaths,
                    _result.WriteRollbackAttempted,
                    _result.WriteRollbackSucceeded);
            }
        }

        // ------------------------------------------------------------------ 状态变更入口

        /// <summary>清空选中（未选择任何模型），同时清理输出路径、预览与结果。</summary>
        public void SetNoSelection()
        {
            _hasSelection = false;
            _isSupported = false;
            _assetId = string.Empty;
            _fileName = string.Empty;
            _snapshot = null;
            _outputPath = string.Empty;
            _outputError = string.Empty;
            ClearPreviewState();
            _result = null;
            _executionError = string.Empty;
            _executionOutputPath = string.Empty;
            _executing = false;
            ResetRuleSelectionToDefault();
        }

        /// <summary>
        /// 切换选中素材：清理输出路径、预览与结果，使旧预览立即失效；规则恢复默认三项全选，
        /// 避免上一个模型的规则选择意外沿用到新模型。规则勾选在当前模型内保持不变。
        /// 幂等约定：同一素材（相同 Id 且同一 FileSnapshot 引用）重复选中不做任何重置，
        /// 保留输出路径、有效预览、执行结果与用户规则勾选；相同 Id 但快照引用变化视为素材状态变化并重置。
        /// </summary>
        public void SetSelection(AssetItem item)
        {
            if (item == null)
            {
                ResetRuleSelectionToDefault();
                SetNoSelection();
                return;
            }

            if (_hasSelection &&
                string.Equals(_assetId, item.Id ?? string.Empty, StringComparison.Ordinal) &&
                ReferenceEquals(_snapshot, item.FileSnapshot))
            {
                _fileName = item.FileName ?? string.Empty;
                return;
            }

            _hasSelection = true;
            _isSupported = item.ModuleType == ModuleType.Model3D &&
                           string.Equals(item.Extension, ".obj", StringComparison.OrdinalIgnoreCase);
            _assetId = item.Id ?? string.Empty;
            _fileName = item.FileName ?? string.Empty;
            _snapshot = item.FileSnapshot;
            _outputPath = string.Empty;
            _outputError = string.Empty;
            ClearPreviewState();
            _result = null;
            _executionError = string.Empty;
            _executionOutputPath = string.Empty;
            _executing = false;
            ResetRuleSelectionToDefault();
        }

        private void ResetRuleSelectionToDefault()
        {
            _selectedRules.Clear();
            for (int i = 0; i < RuleOptions.Count; i++)
            {
                _selectedRules.Add(RuleOptions[i].RuleId);
            }
        }

        // ------------------------------------------------------------------ 静态文案格式化

        /// <summary>检测报告结论文本（与检测卡片口径一致）。</summary>
        public static string FormatReportConclusion(ModelInspectionReport report)
        {
            if (report == null)
            {
                return "未获取到检测报告";
            }

            string verdict;
            if (report.ErrorCount > 0)
            {
                verdict = "检测失败（模型存在错误）";
            }
            else if (report.WarningCount > 0)
            {
                verdict = "存在警告";
            }
            else
            {
                verdict = "检测通过";
            }

            return $"{verdict}（Error {report.ErrorCount} / Warning {report.WarningCount} / Info {report.InfoCount}）";
        }

        /// <summary>修复状态的中文名称。</summary>
        public static string StatusDisplayName(ModelRepairStatus status)
        {
            switch (status)
            {
                case ModelRepairStatus.Ready: return "预览就绪";
                case ModelRepairStatus.Success: return "修复成功";
                case ModelRepairStatus.NoChanges: return "无需修复";
                case ModelRepairStatus.InvalidRequest: return "请求非法";
                case ModelRepairStatus.FileCheckFailed: return "文件状态复检失败或源文件无法读取";
                case ModelRepairStatus.UnsupportedFormat: return "格式暂不支持";
                case ModelRepairStatus.ReadFailed: return "读取源模型失败";
                case ModelRepairStatus.InspectionFailed: return "检测未通过，无法修复";
                case ModelRepairStatus.RuleFailed: return "修复规则执行失败";
                case ModelRepairStatus.OutputPathInvalid: return "输出路径非法";
                case ModelRepairStatus.OutputFileExists: return "输出文件已存在";
                case ModelRepairStatus.WriterIncompatible: return "OBJ 写入器不兼容";
                case ModelRepairStatus.WriteFailed: return "写入输出文件失败";
                case ModelRepairStatus.VerificationFailed: return "修复后校验失败";
                case ModelRepairStatus.SourceModified: return "源文件发生变化";
                case ModelRepairStatus.UnexpectedError: return "未预期异常";
                case ModelRepairStatus.FidelityLoss: return "存在无法无损保留的数据";
                default: return status.ToString();
            }
        }

        /// <summary>失败后的输出清理说明；清理失败时列出可能残留的输出 OBJ 与配套 MTL 路径。</summary>
        public static string FormatCleanupText(
            bool success,
            bool cleanupAttempted,
            bool cleanupSucceeded,
            string outputPath,
            string mtlPath)
        {
            return FormatCleanupText(success, cleanupAttempted, cleanupSucceeded, outputPath, mtlPath, null, false, true);
        }

        /// <summary>
        /// 失败后的输出清理/回滚说明（带写入事务诊断）：
        /// - 成功：输出保留（可附临时/备份残留提示）；
        /// - 写入回滚成功/失败分别提示，失败时列出残留路径；
        /// - 校验失败后清理成功/失败分别提示，失败时列出残留路径（优先使用结构化 ResidualPaths）。
        /// </summary>
        public static string FormatCleanupText(
            bool success,
            bool cleanupAttempted,
            bool cleanupSucceeded,
            string outputPath,
            string mtlPath,
            IReadOnlyList<string> residualPaths,
            bool rollbackAttempted,
            bool rollbackSucceeded)
        {
            var residual = CollectResidual(residualPaths);
            if (success)
            {
                string text = string.IsNullOrWhiteSpace(mtlPath)
                    ? "修复成功，输出文件已保留。"
                    : $"修复成功，输出文件已保留（含配套材质库：{mtlPath}）。";
                if (residual.Count > 0)
                {
                    text += " 注意：临时/备份文件清理失败，可能残留：" + string.Join("；", residual) + "，请手动检查。";
                }

                return text;
            }

            if (rollbackAttempted)
            {
                if (rollbackSucceeded && residual.Count == 0)
                {
                    return "写入失败，已回滚本次写入（已删除本次提交的文件并恢复备份），未留下半成品。";
                }

                string rollbackResidual = residual.Count > 0
                    ? string.Join("；", residual)
                    : "（路径未记录，请手动检查输出目录）";
                return "写入回滚失败，可能残留文件：" + rollbackResidual + "，请手动检查并删除。";
            }

            if (cleanupAttempted)
            {
                if (cleanupSucceeded)
                {
                    return "已清理本次生成的输出文件，未留下半成品。";
                }

                var list = residual.Count > 0 ? residual : BuildResidual(outputPath, mtlPath);
                string residualText = list.Count > 0
                    ? string.Join("；", list)
                    : "（路径未记录，请手动检查输出目录）";
                return "清理失败，可能残留文件：" + residualText + "，请手动检查并删除。";
            }

            if (residual.Count > 0)
            {
                return "可能残留文件：" + string.Join("；", residual) + "，请手动检查并删除。";
            }

            return "未生成本次输出文件，无需清理。";
        }

        private static List<string> CollectResidual(IReadOnlyList<string> residualPaths)
        {
            var list = new List<string>();
            if (residualPaths == null)
            {
                return list;
            }

            for (int i = 0; i < residualPaths.Count; i++)
            {
                string path = residualPaths[i];
                if (!string.IsNullOrWhiteSpace(path) && !ContainsPath(list, path))
                {
                    list.Add(path);
                }
            }

            return list;
        }

        private static List<string> BuildResidual(string outputPath, string mtlPath)
        {
            var residual = new List<string>();
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                residual.Add(outputPath);
            }

            if (!string.IsNullOrWhiteSpace(mtlPath) &&
                !string.Equals(mtlPath, outputPath, StringComparison.OrdinalIgnoreCase))
            {
                residual.Add(mtlPath);
            }

            return residual;
        }

        private static bool ContainsPath(List<string> list, string path)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], path, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>执行异常中断时的清理说明（无法确认输出状态时如实提示手动检查）。</summary>
        public static string FormatExceptionCleanupText(string outputPath)
        {
            return string.IsNullOrWhiteSpace(outputPath)
                ? "执行过程异常中断，未能确认输出文件状态，请手动检查输出位置。"
                : "执行过程异常中断，未能确认输出文件状态，请手动检查输出路径：" + outputPath;
        }

        // ------------------------------------------------------------------ 内部辅助

        private bool HasComputedPreviewPlan(ModelRepairPreview preview)
        {
            if (preview == null)
            {
                return false;
            }

            if (preview.Status == ModelRepairStatus.Ready || preview.Status == ModelRepairStatus.NoChanges)
            {
                return true;
            }

            return preview.PlannedRules != null && preview.PlannedRules.Count > 0;
        }

        private void ClearPreviewState()
        {
            _preview = null;
            _previewRuleIds = Array.Empty<string>();
            _previewInvalidated = false;
            _previewBuildFailed = false;
            _invalidReason = string.Empty;
        }

        private static string CanonicalRuleId(string ruleId)
        {
            if (string.IsNullOrWhiteSpace(ruleId))
            {
                return null;
            }

            string trimmed = ruleId.Trim();
            for (int i = 0; i < RuleOptions.Count; i++)
            {
                if (string.Equals(RuleOptions[i].RuleId, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return RuleOptions[i].RuleId;
                }
            }

            return null;
        }

        private static string RuleDisplayName(string ruleId)
        {
            for (int i = 0; i < RuleOptions.Count; i++)
            {
                if (string.Equals(RuleOptions[i].RuleId, ruleId, StringComparison.OrdinalIgnoreCase))
                {
                    return RuleOptions[i].DisplayName;
                }
            }

            return ruleId ?? string.Empty;
        }
    }
}
