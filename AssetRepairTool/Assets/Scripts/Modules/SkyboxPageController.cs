using System;
using System.Collections.Generic;
using System.IO;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Platform;
using AssetRepairTool.Services;
using AssetRepairTool.Skybox;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>
    /// 天空盒页：保留既有导入与详情展示，接入六面检查、规则化另存预览、输出目录选择与执行结果。
    /// 列表变化、选中变化与输出目录变化都会使旧预览失效。
    /// </summary>
    public sealed class SkyboxPageController : ModulePageController
    {
        private readonly SkyboxRepairService _skyboxService;
        private readonly IFileSavePicker _savePicker;
        private readonly VisualElement _issueList;
        private readonly Label _inspectStatus;
        private readonly Label _repairStatus;
        private readonly List<VisualElement> _rows = new List<VisualElement>();

        private SkyboxReport _report;
        private SkyboxRepairPreview _preview;
        private string _outputDirectory = string.Empty;

        public SkyboxPageController(
            VisualTreeAsset template,
            LoggingService logging,
            AssetImportService importService,
            AssetTaskGate taskGate,
            SkyboxRepairService skyboxService,
            IFileSavePicker savePicker)
            : base(ModuleType.Skybox, "天空盒处理", "天空盒处理", template, logging, importService, taskGate)
        {
            _skyboxService = skyboxService ?? throw new ArgumentNullException(nameof(skyboxService));
            _savePicker = savePicker ?? throw new ArgumentNullException(nameof(savePicker));
            _issueList = Root.Q<VisualElement>("sky-issue-list");
            _inspectStatus = Root.Q<Label>("sky-inspect-status");
            _repairStatus = Root.Q<Label>("sky-repair-status");
            if (_issueList == null || _inspectStatus == null || _repairStatus == null)
                Debug.LogError("[SkyboxPageController] 天空盒页缺少检测/修复节点。");

            Bind("btn-skybox-inspect", OnInspectClicked);
            Bind("btn-skybox-choose-output", OnChooseOutputClicked);
            Bind("btn-skybox-preview", OnPreviewClicked);
            Bind("btn-skybox-execute", OnExecuteClicked);
            ResetCards();
        }

        protected override string ImportItemLabel => "天空盒文件";

        private IReadOnlyList<AssetItem> CurrentItems() { return ImportService.GetItems(ModuleType.Skybox); }

        private void Bind(string name, Action action)
        {
            Button button = Root.Q<Button>(name);
            if (button == null) { Debug.LogError($"[SkyboxPageController] 缺少按钮：{name}"); return; }
            button.clicked += action;
        }

        protected override void UpdateDetail(AssetItem item)
        {
            if (item == null)
            {
                SetDetailMeta("未选择天空盒");
                SetText("detail-file-name", null);
                SetText("detail-format", null);
                SetText("detail-size", null);
                SetText("detail-path", null);
                SetText("detail-imported", null);
                return;
            }

            SetDetailMeta(item.FileName, item.FullPath);
            SetText("detail-file-name", item.FileName, item.FullPath);
            SetText("detail-format", item.FormatName);
            SetText("detail-size", item.SizeDetailText);
            SetText("detail-path", item.FullPath, item.FullPath);
            SetText("detail-imported", item.ImportedAtText);
        }

        protected override void OnItemsRefreshed(IReadOnlyList<AssetItem> items)
        {
            _report = null;
            ClearIssues();
            SetText("sky-inspect-count", $"{items?.Count ?? 0} 个文件");
            SetText("sky-inspect-status", "尚未检测");
            SetText("sky-inspect-message", "六面集合发生变化，请重新检测。");
            ApplyState(_inspectStatus, "muted");
            for (int i = 0; i < SkyboxInspector.FaceKeys.Length; i++)
                SetText("sky-face-" + SkyboxInspector.FaceKeys[i], "未检测");
            ResetCards();
        }

        protected override void OnSelectedItemChanged(AssetItem item)
        {
            InvalidatePreview();
        }

        // ------------------------------------------------------------ 六面检查

        private void OnInspectClicked()
        {
            IReadOnlyList<AssetItem> items = CurrentItems();
            _report = _skyboxService.Inspect(items);
            RenderInspection(items);
            InvalidatePreview();
        }

        private void ClearIssues()
        {
            for (int i = 0; i < _rows.Count; i++) _rows[i].RemoveFromHierarchy();
            _rows.Clear();
        }

        private void RenderInspection(IReadOnlyList<AssetItem> items)
        {
            ClearIssues();
            SetText("sky-inspect-count", $"{items?.Count ?? 0} 个文件");
            if (_report == null) return;

            string title = _report.ErrorCount > 0 ? "存在结构/一致性错误"
                : _report.WarningCount > 0 ? "检查通过（有警告）" : "六面检查通过";
            SetText("sky-inspect-status", title);
            SetText("sky-inspect-message", _report.Summary);
            ApplyState(_inspectStatus, _report.ErrorCount > 0 ? "error"
                : _report.WarningCount > 0 ? "warn" : "ok");

            for (int i = 0; i < _report.Issues.Count; i++)
            {
                SkyboxIssue issue = _report.Issues[i];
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
            if (_report.Issues.Count == 0)
            {
                var clean = new Label("六面检查通过，未发现问题。");
                clean.AddToClassList("repair-block__text");
                _issueList.Add(clean);
                _rows.Add(clean);
            }

            var byKey = new Dictionary<string, SkyboxFace>(StringComparer.Ordinal);
            for (int i = 0; i < _report.Faces.Count; i++) byKey[_report.Faces[i].Key] = _report.Faces[i];
            for (int i = 0; i < SkyboxInspector.FaceKeys.Length; i++)
            {
                string key = SkyboxInspector.FaceKeys[i];
                if (!byKey.TryGetValue(key, out SkyboxFace face))
                {
                    SetText("sky-face-" + key, "缺失");
                    continue;
                }
                string text = face.SizeKnown
                    ? $"{face.Item.FileName} · {face.Width}×{face.Height}"
                    : $"{face.Item.FileName} · 尺寸未知";
                if (face.StructureReport != null && face.StructureReport.ErrorCount > 0) text += " · 结构错误";
                SetText("sky-face-" + key, text, face.Item.FullPath);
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

        // ------------------------------------------------------------ 标准化另存

        private void ResetCards()
        {
            _preview = null;
            SetText("sky-repair-name", _report == null ? "未检测" : (_report.IsReady ? "六面就绪" : "六面检查未通过"));
            SetText("sky-output-dir", string.IsNullOrEmpty(_outputDirectory) ? "尚未选择输出目录" : _outputDirectory);
            SetText("sky-error", "");
            SetText("sky-preview-dir", null);
            SetText("sky-preview-files", null);
            SetText("sky-preview-verdict", "尚未生成另存预览。");
            SetText("sky-preview-rules", null);
            SetText("sky-result-status", "尚未执行另存");
            SetText("sky-result-dir", null);
            SetText("sky-result-verified", null);
            SetText("sky-result-reason", null);
            SetText("sky-result-cleanup", null);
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
            SetText("sky-preview-dir", null);
            SetText("sky-preview-files", null);
            SetText("sky-preview-verdict", "尚未生成另存预览。");
            SetText("sky-preview-rules", null);
            SetText("sky-result-status", "尚未执行另存");
            SetText("sky-result-dir", null);
            SetText("sky-result-verified", null);
            SetText("sky-result-reason", null);
            SetText("sky-result-cleanup", null);
            SetRepairStatus("预览已失效，请重新生成", "muted");
        }

        private void OnChooseOutputClicked()
        {
            // 平台层只有原生「另存为」对话框：让用户选定目标目录下的一个占位文件名，只取其所在目录。
            var request = new FileSaveRequest
            {
                Title = "选择天空盒六面输出目录（仅使用所选目录）",
                SuggestedFileName = "_skybox_output.png",
                DefaultExtension = "png"
            };
            request.Filters.Add(new FileFilter("占位文件名（不会创建）", "*.png"));
            FilePickResult result;
            try { result = _savePicker.PickSaveFile(request); }
            catch (Exception ex) { SetText("sky-error", $"打开保存对话框失败：{ex.Message}"); return; }
            if (result == null || result.Status != FilePickStatus.Success ||
                result.Paths == null || result.Paths.Length == 0 || string.IsNullOrWhiteSpace(result.Paths[0]))
            {
                if (result != null && result.Status != FilePickStatus.Cancelled)
                    SetText("sky-error", string.IsNullOrWhiteSpace(result.ErrorMessage) ? "无法打开系统保存对话框。" : result.ErrorMessage);
                return;
            }
            try { _outputDirectory = Path.GetDirectoryName(Path.GetFullPath(result.Paths[0])); }
            catch (Exception ex) { SetText("sky-error", $"输出目录无效：{ex.Message}"); return; }
            SetText("sky-output-dir", _outputDirectory);
            SetText("sky-error", "");
            InvalidatePreview();
        }

        private void OnPreviewClicked()
        {
            _preview = _skyboxService.BuildPreview(CurrentItems(), _outputDirectory);
            SetText("sky-preview-dir", string.IsNullOrEmpty(_preview.OutputDirectory) ? null : _preview.OutputDirectory);
            if (_preview.CanExecute)
            {
                SetText("sky-preview-files", string.Join("、", _preview.OutputFiles)
                    + $"（共 {_preview.PredictedTotalBytes} 字节）");
                SetText("sky-preview-verdict", SkyboxRepairService.StatusText(_preview.Status) + " · 可执行");
                SetText("sky-preview-rules", _preview.PlannedRules.Count > 0
                    ? string.Join("；", _preview.PlannedRules) : "无结构修复；仅统一命名另存，不改动图片内容。");
                SetRepairStatus("预览就绪", "ok");
                SetText("sky-error", "");
            }
            else
            {
                SetText("sky-preview-files", null);
                SetText("sky-preview-verdict", SkyboxRepairService.StatusText(_preview.Status));
                SetText("sky-preview-rules", null);
                SetRepairStatus(SkyboxRepairService.StatusText(_preview.Status), "warn");
                SetText("sky-error", _preview.BlockingReason);
            }
        }

        private void OnExecuteClicked()
        {
            if (_preview == null || !_preview.CanExecute)
            {
                SetText("sky-error", "请先生成有效的另存预览，再执行标准化另存。");
                return;
            }
            SkyboxRepairResult result = _skyboxService.Execute(CurrentItems(), _outputDirectory);
            SetText("sky-result-status", SkyboxRepairService.StatusText(result.Status));
            SetText("sky-result-dir", string.IsNullOrEmpty(result.OutputDirectory) ? null : result.OutputDirectory);
            SetText("sky-result-verified", result.Success
                ? "写后重新检测通过 · 载荷等价校验通过 · 源文件 SHA-256 未变化"
                : (result.OutputReinspectionPassed ? "写后重新检测通过" : "未通过或未执行"));
            SetText("sky-result-reason", string.IsNullOrEmpty(result.FailureReason) ? null : result.FailureReason);
            SetText("sky-result-cleanup", result.CleanupAttempted
                ? (result.CleanupSucceeded ? "已清理本次创建的不完整输出" : "清理未完成，残留：" + string.Join(", ", result.ResidualPaths))
                : "无需清理");
            SetRepairStatus(result.Success ? "另存成功" : SkyboxRepairService.StatusText(result.Status),
                result.Success ? "ok" : "error");
            SetText("sky-error", result.Success ? "" : result.FailureReason);
        }
    }
}
