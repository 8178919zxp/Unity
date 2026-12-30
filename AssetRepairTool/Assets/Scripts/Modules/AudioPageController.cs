using System;
using System.Collections.Generic;
using System.IO;
using AssetRepairTool.AssetData;
using AssetRepairTool.Audio;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Platform;
using AssetRepairTool.Recheck;
using AssetRepairTool.Services;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>
    /// 音频页：保留既有 WAV 参数展示与其它格式的状态展示，接入 WAV 结构检测、规则勾选、
    /// 修复预览、输出路径选择与修复执行。检测记录按素材 ID 绑定，切换素材/规则/路径使旧预览失效。
    /// </summary>
    public sealed class AudioPageController : ModulePageController
    {
        private readonly AudioRepairService _audioService;
        private readonly IFileSavePicker _savePicker;
        private readonly VisualElement _issueList;
        private readonly Label _inspectStatus;
        private readonly Label _repairStatus;
        private readonly Toggle _ruleData;
        private readonly Toggle _ruleRiff;

        private AudioInspectionEntry _entry;
        private AudioRepairPreview _preview;
        private AudioRepairResult _result;
        private string _outputPath = string.Empty;
        private readonly List<VisualElement> _rows = new List<VisualElement>();

        public AudioPageController(
            VisualTreeAsset template,
            LoggingService logging,
            AssetImportService importService,
            AssetTaskGate taskGate,
            AudioRepairService audioService,
            IFileSavePicker savePicker,
            IFileRecheckService recheckService)
            : base(ModuleType.Audio, "音频处理", "音频处理", template, logging, importService, taskGate)
        {
            _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
            _savePicker = savePicker ?? throw new ArgumentNullException(nameof(savePicker));
            _issueList = Root.Q<VisualElement>("aud-issue-list");
            _inspectStatus = Root.Q<Label>("aud-inspect-status");
            _repairStatus = Root.Q<Label>("aud-repair-status");
            _ruleData = Root.Q<Toggle>("aud-rule-data");
            _ruleRiff = Root.Q<Toggle>("aud-rule-riff");
            if (_issueList == null || _inspectStatus == null || _ruleData == null || _ruleRiff == null)
                Debug.LogError("[AudioPageController] 音频页缺少检测/修复节点。");

            Bind("btn-audio-inspect", OnInspectClicked);
            Bind("btn-audio-choose-output", OnChooseOutputClicked);
            Bind("btn-audio-preview", OnPreviewClicked);
            Bind("btn-audio-execute", OnExecuteClicked);
            _ruleData.value = true;
            _ruleRiff.value = true;
            _ruleData.RegisterValueChangedCallback(_ => InvalidatePreview());
            _ruleRiff.RegisterValueChangedCallback(_ => InvalidatePreview());
            ResetCards();
        }

        protected override string ImportItemLabel => "音频文件";

        private void Bind(string name, Action action)
        {
            Button button = Root.Q<Button>(name);
            if (button == null) { Debug.LogError($"[AudioPageController] 缺少按钮：{name}"); return; }
            button.clicked += action;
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
                SetText("detail-duration", null);
                SetText("detail-sample", null);
                SetText("detail-channels", null);
                return;
            }

            var info = item.Info as AudioAssetInfo;
            string metaText;
            string metaTooltip;
            if (info == null || !info.MetadataParsed)
            {
                metaText = "部分信息 · 暂不支持解析参数";
                metaTooltip = info != null && !string.IsNullOrEmpty(info.MetadataNote) ? info.MetadataNote : item.FullPath;
            }
            else if (item.Status == AssetImportStatus.Partial)
            {
                metaText = "部分信息 · ByteRate 异常";
                metaTooltip = info.MetadataNote;
            }
            else
            {
                metaText = item.FileName;
                metaTooltip = item.FullPath;
            }

            SetDetailMeta(metaText, metaTooltip);
            SetText("detail-file-name", item.FileName, item.FullPath);
            SetText("detail-format", item.FormatName);
            SetText("detail-size", item.SizeDetailText);
            SetText("detail-path", item.FullPath, item.FullPath);
            SetText("detail-imported", item.ImportedAtText);

            if (info == null || !info.MetadataParsed)
            {
                SetText("detail-duration", "暂不支持解析");
                SetText("detail-sample", "暂不支持解析");
                SetText("detail-channels", "暂不支持解析");
                return;
            }

            if (info.DurationSeconds.HasValue)
            {
                double seconds = info.DurationSeconds.Value;
                SetText("detail-duration", $"{info.DurationText}（{seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} 秒）");
            }
            else if (!string.IsNullOrEmpty(info.MetadataNote) && info.MetadataNote.Contains("ByteRate"))
            {
                SetText("detail-duration", "未计算（ByteRate 异常）", info.MetadataNote);
            }
            else
            {
                SetText("detail-duration", "暂不支持解析");
            }

            SetText("detail-sample", info.SampleRate.HasValue && info.BitsPerSample.HasValue
                ? $"{info.SampleRate.Value} Hz / {info.BitsPerSample.Value} bit" : "暂不支持解析");
            SetText("detail-channels", info.Channels.HasValue ? $"{info.Channels.Value} 声道" : "暂不支持解析");
        }

        protected override void OnSelectedItemChanged(AssetItem item)
        {
            _entry = item != null ? _audioService.RevalidateSelection(item) : null;
            _outputPath = string.Empty;
            ResetCards();
            RenderInspection();
        }

        protected override void OnItemsRefreshed(IReadOnlyList<AssetItem> items)
        {
            _audioService.Prune(items);
        }

        public override void OnActivated()
        {
            if (SelectedItem != null)
            {
                AudioInspectionEntry current = _audioService.RevalidateSelection(SelectedItem);
                if (current != _entry)
                {
                    _entry = current;
                    RenderInspection();
                }
            }
        }

        // ------------------------------------------------------------ 检测

        private void OnInspectClicked()
        {
            if (SelectedItem == null) { SetText("aud-inspect-message", "请先选择一个音频文件。"); return; }
            _entry = _audioService.Inspect(SelectedItem);
            RenderInspection();
            InvalidatePreview();
        }

        private void RenderInspection()
        {
            for (int i = 0; i < _rows.Count; i++) _rows[i].RemoveFromHierarchy();
            _rows.Clear();
            SetText("aud-inspect-name", SelectedItem != null ? SelectedItem.FileName : "未选择音频");
            SetText("aud-inspect-status", "尚未检测");
            SetText("aud-inspect-message", "选择一个 WAV 文件后点击“检测音频”；其他格式仅展示基础信息状态。");
            ApplyState(_inspectStatus, "muted");
            if (_entry == null) return;

            SetText("aud-inspect-status", StateTitle(_entry.State));
            SetText("aud-inspect-message", _entry.Message);
            ApplyState(_inspectStatus, _entry.State == AudioInspectionState.Clean ? "ok"
                : _entry.State == AudioInspectionState.HasErrors ? "error"
                : _entry.State == AudioInspectionState.HasWarnings ? "warn" : "muted");
            if (!_entry.HasReport) return;

            WavReport report = _entry.Report;
            for (int i = 0; i < report.Issues.Count; i++)
            {
                WavIssue issue = report.Issues[i];
                var row = new VisualElement();
                row.AddToClassList("inspect-issue-row");
                var severity = new Label(issue.SeverityText);
                severity.AddToClassList("inspect-issue__severity");
                severity.AddToClassList("inspect-issue__severity--" + issue.SeverityText.ToLowerInvariant());
                var code = new Label(issue.Code);
                code.AddToClassList("inspect-issue__code");
                var message = new Label(issue.Message);
                message.AddToClassList("inspect-issue__message");
                var location = new Label(issue.Location);
                location.AddToClassList("inspect-issue__location");
                row.Add(severity);
                row.Add(code);
                row.Add(message);
                row.Add(location);
                _issueList.Add(row);
                _rows.Add(row);
            }
            if (report.Issues.Count == 0)
            {
                var clean = new Label("结构检测通过，未发现问题。");
                clean.AddToClassList("repair-block__text");
                _issueList.Add(clean);
                _rows.Add(clean);
            }
        }

        private static string StateTitle(AudioInspectionState state)
        {
            switch (state)
            {
                case AudioInspectionState.Clean: return "检测通过";
                case AudioInspectionState.HasWarnings: return "存在警告";
                case AudioInspectionState.HasErrors: return "存在结构错误";
                case AudioInspectionState.UnsupportedFormat: return "暂不支持结构检测";
                case AudioInspectionState.FileCheckFailed: return "复检未通过";
                case AudioInspectionState.InspectionFailed: return "检测失败";
                case AudioInspectionState.Stale: return "报告已失效";
                default: return "尚未检测";
            }
        }

        private static void ApplyState(Label label, string modifier)
        {
            if (label == null) return;
            label.RemoveFromClassList("inspect-state--ok");
            label.RemoveFromClassList("inspect-state--warn");
            label.RemoveFromClassList("inspect-state--error");
            label.RemoveFromClassList("inspect-state--muted");
            label.AddToClassList("inspect-state--" + modifier);
        }

        // ------------------------------------------------------------ 修复

        private IReadOnlyList<string> SelectedRuleIds()
        {
            var ids = new List<string>();
            if (_ruleData.value) ids.Add(WavStructureParser.FixDataSizeRuleId);
            if (_ruleRiff.value) ids.Add(WavStructureParser.FixRiffSizeRuleId);
            return ids;
        }

        private void ResetCards()
        {
            _preview = null;
            _result = null;
            SetText("aud-repair-name", SelectedItem != null ? SelectedItem.FileName : "未选择音频");
            SetText("aud-output-path", string.IsNullOrEmpty(_outputPath) ? "尚未选择输出路径" : _outputPath);
            SetText("aud-error", "");
            SetText("aud-preview-output", null);
            SetText("aud-preview-before", null);
            SetText("aud-preview-verdict", "尚未生成修复预览。");
            SetText("aud-preview-rules", null);
            SetText("aud-result-status", "尚未执行修复");
            SetText("aud-result-output", null);
            SetText("aud-result-verified", null);
            SetText("aud-result-reason", null);
            SetText("aud-result-cleanup", null);
            SetRepairStatus("未就绪", "muted");
        }

        private void SetRepairStatus(string text, string modifier)
        {
            if (_repairStatus == null) return;
            _repairStatus.text = text;
            _repairStatus.RemoveFromClassList("repair-state--muted");
            _repairStatus.RemoveFromClassList("repair-state--info");
            _repairStatus.RemoveFromClassList("repair-state--ok");
            _repairStatus.RemoveFromClassList("repair-state--warn");
            _repairStatus.RemoveFromClassList("repair-state--error");
            _repairStatus.AddToClassList("repair-state--" + modifier);
        }

        private void InvalidatePreview()
        {
            _preview = null;
            _result = null;
            SetText("aud-preview-output", null);
            SetText("aud-preview-before", null);
            SetText("aud-preview-verdict", "尚未生成修复预览。");
            SetText("aud-preview-rules", null);
            SetText("aud-result-status", "尚未执行修复");
            SetText("aud-result-output", null);
            SetText("aud-result-verified", null);
            SetText("aud-result-reason", null);
            SetText("aud-result-cleanup", null);
            SetRepairStatus("预览已失效，请重新生成", "muted");
        }

        private void OnChooseOutputClicked()
        {
            if (SelectedItem == null) { SetText("aud-error", "请先选择一个音频文件。"); return; }
            string baseName = Path.GetFileNameWithoutExtension(SelectedItem.FileName);
            var request = new FileSaveRequest
            {
                Title = "选择 WAV 修复输出文件",
                SuggestedFileName = baseName + "_repaired.wav",
                DefaultExtension = "wav"
            };
            try
            {
                string parent = Path.GetDirectoryName(Path.GetDirectoryName(SelectedItem.FullPath));
                if (Directory.Exists(parent)) request.InitialDirectory = parent;
            }
            catch (Exception) { }
            request.Filters.Add(new FileFilter("WAV 音频文件 (*.wav)", "*.wav"));
            FilePickResult result;
            try { result = _savePicker.PickSaveFile(request); }
            catch (Exception ex) { SetText("aud-error", $"打开保存对话框失败：{ex.Message}"); return; }
            if (result == null || result.Status != FilePickStatus.Success ||
                result.Paths == null || result.Paths.Length == 0 || string.IsNullOrWhiteSpace(result.Paths[0]))
            {
                if (result != null && result.Status != FilePickStatus.Cancelled)
                    SetText("aud-error", string.IsNullOrWhiteSpace(result.ErrorMessage) ? "无法打开系统保存对话框。" : result.ErrorMessage);
                return;
            }
            _outputPath = result.Paths[0];
            SetText("aud-output-path", _outputPath);
            SetText("aud-error", "");
            InvalidatePreview();
        }

        private void OnPreviewClicked()
        {
            if (SelectedItem == null) { SetText("aud-error", "请先选择一个音频文件。"); return; }
            _preview = _audioService.BuildPreview(SelectedItem, _outputPath, SelectedRuleIds());
            SetText("aud-preview-output", string.IsNullOrEmpty(_preview.OutputPath) ? "尚未选择输出路径" : _preview.OutputPath);
            SetText("aud-preview-before", _preview.BeforeReport != null
                ? $"错误 {_preview.BeforeReport.ErrorCount} / 警告 {_preview.BeforeReport.WarningCount} · {_preview.BeforeReport.Summary}" : null);
            if (_preview.CanExecute)
            {
                SetText("aud-preview-verdict", AudioRepairService.StatusText(_preview.Status) + " · 可执行修复");
                SetText("aud-preview-rules", string.Join("；", _preview.PlannedRules));
                SetRepairStatus("预览就绪", "ok");
                SetText("aud-error", "");
            }
            else
            {
                SetText("aud-preview-verdict", AudioRepairService.StatusText(_preview.Status));
                SetRepairStatus(AudioRepairService.StatusText(_preview.Status), "warn");
                SetText("aud-error", _preview.BlockingReason);
            }
        }

        private void OnExecuteClicked()
        {
            if (SelectedItem == null) { SetText("aud-error", "请先选择一个音频文件。"); return; }
            if (_preview == null || !_preview.CanExecute)
            {
                SetText("aud-error", "请先生成有效的修复预览，再执行修复。");
                return;
            }
            _result = _audioService.Execute(SelectedItem, _outputPath, SelectedRuleIds());
            SetText("aud-result-status", AudioRepairService.StatusText(_result.Status));
            SetText("aud-result-output", string.IsNullOrEmpty(_result.OutputPath) ? null : _result.OutputPath);
            SetText("aud-result-verified", _result.Success
                ? "写后重新检测通过 · 载荷等价校验通过 · 源文件 SHA-256 未变化"
                : (_result.OutputReinspectionPassed ? "写后重新检测通过" : "未通过或未执行"));
            SetText("aud-result-reason", string.IsNullOrEmpty(_result.FailureReason) ? null : _result.FailureReason);
            SetText("aud-result-cleanup", _result.CleanupAttempted
                ? (_result.CleanupSucceeded ? "已清理本次创建的不完整输出" : "清理未完成，残留：" + string.Join(", ", _result.ResidualPaths))
                : "无需清理");
            SetRepairStatus(_result.Success ? "修复成功" : AudioRepairService.StatusText(_result.Status),
                _result.Success ? "ok" : "error");
            SetText("aud-error", _result.Success ? "" : _result.FailureReason);
        }
    }
}
