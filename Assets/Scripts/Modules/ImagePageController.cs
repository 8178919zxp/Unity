using System;
using System.Collections.Generic;
using System.IO;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Images;
using AssetRepairTool.Logging;
using AssetRepairTool.Platform;
using AssetRepairTool.Recheck;
using AssetRepairTool.Services;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>
    /// 图片处理页面控制器：在既有导入/预览能力之上接入图片结构检测、规则勾选、修复预览、
    /// 输出路径选择与修复执行。检测报告与修复状态按素材 ID 绑定，切换素材/修改规则/切换路径会使旧预览失效。
    /// 复用统一的 AssetTaskGate / LoggingService / IFileSavePicker 与 inspect-* / repair-* USS 样式。
    /// </summary>
    public sealed class ImagePageController : ModulePageController
    {
        private const string PngRuleId = "png_strip_trailing_data";
        private const string JpegRuleId = "jpeg_strip_trailing_data";
        private const string BmpRuleId = "bmp_fix_file_size";

        private readonly ImagePreviewLoader _previewLoader = new ImagePreviewLoader();
        private readonly Image _previewImage;
        private readonly VisualElement _previewPlaceholder;
        private readonly Label _previewTitle;
        private readonly Label _previewDesc;

        private readonly ImageRepairService _imageService;
        private readonly IFileSavePicker _savePicker;
        private readonly VisualElement _inspectList;
        private readonly VisualElement _inspectEmpty;
        private readonly Label _inspectStatus;
        private readonly Label _repairStatus;
        private readonly Button[] _filterButtons = new Button[4];
        private readonly Toggle _rulePng;
        private readonly Toggle _ruleJpeg;
        private readonly Toggle _ruleBmp;
        private readonly List<ImageInspectionIssue> _visibleIssues = new List<ImageInspectionIssue>();
        private readonly List<VisualElement> _issueRows = new List<VisualElement>();

        private ImageInspectionEntry _entry;
        private ImageRepairPreview _preview;
        private ImageRepairResult _result;
        private string _outputPath = string.Empty;
        private int _filter; // 0 全部 1 Error 2 Warning 3 Info
        private int _selectedIssue = -1;

        public ImagePageController(
            VisualTreeAsset template,
            LoggingService logging,
            AssetImportService importService,
            AssetTaskGate taskGate,
            ImageRepairService imageService,
            IFileSavePicker savePicker,
            IFileRecheckService recheckService)
            : base(ModuleType.Image, "图片处理", "图片处理", template, logging, importService, taskGate)
        {
            _imageService = imageService ?? throw new ArgumentNullException(nameof(imageService));
            _savePicker = savePicker ?? throw new ArgumentNullException(nameof(savePicker));

            _previewImage = Root.Q<Image>("preview-image");
            _previewPlaceholder = Root.Q<VisualElement>("preview-placeholder");
            _previewTitle = Root.Q<Label>("preview-title");
            _previewDesc = Root.Q<Label>("preview-desc");
            _inspectList = Root.Q<VisualElement>("img-inspect-list");
            _inspectEmpty = Root.Q<VisualElement>("img-inspect-empty");
            _inspectStatus = Root.Q<Label>("img-inspect-status");
            _repairStatus = Root.Q<Label>("img-repair-status");
            _filterButtons[0] = Root.Q<Button>("btn-img-filter-all");
            _filterButtons[1] = Root.Q<Button>("btn-img-filter-error");
            _filterButtons[2] = Root.Q<Button>("btn-img-filter-warning");
            _filterButtons[3] = Root.Q<Button>("btn-img-filter-info");
            _rulePng = Root.Q<Toggle>("img-rule-png");
            _ruleJpeg = Root.Q<Toggle>("img-rule-jpeg");
            _ruleBmp = Root.Q<Toggle>("img-rule-bmp");

            if (_previewImage == null || _previewPlaceholder == null || _inspectList == null || _inspectStatus == null)
            {
                Debug.LogError("[ImagePageController] 图片页缺少检测/预览节点。");
            }

            WireButtons();
            _rulePng.value = true;
            _ruleJpeg.value = true;
            _ruleBmp.value = true;
            _rulePng.RegisterValueChangedCallback(_ => InvalidatePreview());
            _ruleJpeg.RegisterValueChangedCallback(_ => InvalidatePreview());
            _ruleBmp.RegisterValueChangedCallback(_ => InvalidatePreview());
            ResetInspectionCard();
            ResetRepairCard();
        }

        protected override string ImportItemLabel => "图片文件";

        private void WireButtons()
        {
            Bind("btn-image-inspect", OnInspectClicked);
            Bind("btn-img-choose-output", OnChooseOutputClicked);
            Bind("btn-img-preview", OnPreviewClicked);
            Bind("btn-img-execute", OnExecuteClicked);
            for (int i = 0; i < _filterButtons.Length; i++)
            {
                int index = i;
                if (_filterButtons[i] != null) _filterButtons[i].clicked += () => SetFilter(index);
            }
        }

        private void Bind(string name, Action action)
        {
            Button button = Root.Q<Button>(name);
            if (button == null)
            {
                Debug.LogError($"[ImagePageController] 缺少按钮：{name}");
                return;
            }
            button.clicked += action;
        }

        // ------------------------------------------------------------ 基类钩子

        protected override void UpdateDetail(AssetItem item)
        {
            if (item == null)
            {
                SetDetailMeta("未选择图片");
                SetText("detail-file-name", null);
                SetText("detail-format", null);
                SetText("detail-dimensions", null);
                SetText("detail-size", null);
                SetText("detail-path", null);
                SetText("detail-imported", null);
                return;
            }

            var info = item.Info as ImageAssetInfo;
            SetDetailMeta(item.FileName, item.FullPath);
            SetText("detail-file-name", item.FileName, item.FullPath);
            SetText("detail-format", item.FormatName);
            SetText("detail-dimensions", info != null ? $"{info.Width} × {info.Height} 像素" : null);
            SetText("detail-size", item.SizeDetailText);
            SetText("detail-path", item.FullPath, item.FullPath);
            SetText("detail-imported", item.ImportedAtText);
        }

        protected override void OnSelectedItemChanged(AssetItem item)
        {
            ImagePreviewLoadResult load = _previewLoader.Load(item);
            if (load.HasTexture && _previewImage != null && _previewPlaceholder != null)
            {
                _previewImage.image = load.Texture;
                _previewImage.scaleMode = ScaleMode.ScaleToFit;
                _previewImage.RemoveFromClassList("hidden");
                _previewPlaceholder.AddToClassList("hidden");
            }
            else
            {
                ClearPreviewVisual();
                if (_previewTitle != null) _previewTitle.text = string.IsNullOrEmpty(load.Title) ? "图片预览占位区域" : load.Title;
                if (_previewDesc != null) _previewDesc.text = string.IsNullOrEmpty(load.Description)
                    ? "导入并选择 PNG / JPG 后将在此显示预览" : load.Description;
            }

            // 选中项变化：重新绑定该素材已有的（有效的）检测记录，并清空旧预览/结果。
            _entry = item != null ? _imageService.RevalidateSelection(item) : null;
            _outputPath = string.Empty;
            _selectedIssue = -1;
            RenderInspection();
            ResetRepairCard();
        }

        protected override void OnItemsRefreshed(IReadOnlyList<AssetItem> items)
        {
            _imageService.Prune(items);
        }

        public override void OnActivated()
        {
            if (SelectedItem != null)
            {
                OnSelectedItemChanged(SelectedItem);
                ImageInspectionEntry current = _imageService.RevalidateSelection(SelectedItem);
                if (current != null && current.State != _entry?.State)
                {
                    _entry = current;
                    RenderInspection();
                }
            }
        }

        public override void OnDeactivated()
        {
            _previewLoader.Release();
            ClearPreviewVisual();
        }

        private void ClearPreviewVisual()
        {
            if (_previewImage != null)
            {
                _previewImage.image = null;
                _previewImage.AddToClassList("hidden");
            }
            if (_previewPlaceholder != null) _previewPlaceholder.RemoveFromClassList("hidden");
        }

        public override void Dispose()
        {
            _previewLoader.Release();
            ClearPreviewVisual();
            base.Dispose();
        }

        // ------------------------------------------------------------ 检测卡片

        private void OnInspectClicked()
        {
            if (SelectedItem == null)
            {
                SetText("img-inspect-message", "请先在左侧列表中选择一张图片。");
                return;
            }
            _entry = _imageService.Inspect(SelectedItem);
            _selectedIssue = -1;
            RenderInspection();
            InvalidatePreview();
        }

        private void SetFilter(int index)
        {
            _filter = index;
            _selectedIssue = -1;
            RenderInspection();
        }

        private void ResetInspectionCard()
        {
            SetText("img-inspect-name", "未选择图片");
            SetText("img-inspect-status", "尚未检测");
            SetText("img-inspect-message", "请选择一张 PNG / JPEG / BMP 图片后点击“检测图片”。");
            SetText("img-inspect-error-count", "0");
            SetText("img-inspect-warning-count", "0");
            SetText("img-inspect-info-count", "0");
            SetText("img-inspect-conclusion", "尚未检测");
            SetText("img-inspect-filter-count", "当前筛选：全部 · 0 条");
            ClearIssueRows();
            ShowIssueDetail(null);
        }

        private void RenderInspection()
        {
            ResetInspectionCard();
            SetText("img-inspect-name", SelectedItem != null ? SelectedItem.FileName : "未选择图片");
            for (int i = 0; i < _filterButtons.Length; i++)
            {
                if (_filterButtons[i] == null) continue;
                if (i == _filter) _filterButtons[i].AddToClassList("inspect-filter--active");
                else _filterButtons[i].RemoveFromClassList("inspect-filter--active");
            }

            ImageInspectionReport report = _entry != null ? _entry.Report : null;
            if (_entry == null)
            {
                SetText("img-inspect-message", "尚未检测；点击“检测图片”执行只读结构检测。");
                return;
            }
            if (!_entry.HasReport)
            {
                SetText("img-inspect-status", StateTitle(_entry.State));
                SetText("img-inspect-message", _entry.Message);
                SetText("img-inspect-conclusion", StateTitle(_entry.State));
                ApplyStateClass(_inspectStatus, _entry.State);
                SetText("img-inspect-empty-text", _entry.Message);
                return;
            }

            SetText("img-inspect-status", StateTitle(_entry.State));
            SetText("img-inspect-message", report.Summary);
            SetText("img-inspect-error-count", report.ErrorCount.ToString());
            SetText("img-inspect-warning-count", report.WarningCount.ToString());
            SetText("img-inspect-info-count", report.InfoCount.ToString());
            SetText("img-inspect-conclusion", StateTitle(_entry.State));
            ApplyStateClass(_inspectStatus, _entry.State);
            ApplyStateClass(Root.Q<Label>("img-inspect-conclusion"), _entry.State);

            _visibleIssues.Clear();
            for (int i = 0; i < report.Issues.Count; i++)
            {
                ImageInspectionIssue issue = report.Issues[i];
                if (_filter == 1 && issue.Severity != ImageIssueSeverity.Error) continue;
                if (_filter == 2 && issue.Severity != ImageIssueSeverity.Warning) continue;
                if (_filter == 3 && issue.Severity != ImageIssueSeverity.Info) continue;
                _visibleIssues.Add(issue);
            }

            string filterName = _filter == 1 ? "Error" : _filter == 2 ? "Warning" : _filter == 3 ? "Info" : "全部";
            SetText("img-inspect-filter-count", $"当前筛选：{filterName} · {_visibleIssues.Count} 条");
            BuildIssueRows();
            if (_visibleIssues.Count == 0)
            {
                SetText("img-inspect-empty-text", report.Issues.Count == 0
                    ? "结构检测通过，未发现问题。"
                    : "当前筛选下没有可显示的问题。");
            }
        }

        private void BuildIssueRows()
        {
            ClearIssueRows();
            for (int i = 0; i < _visibleIssues.Count; i++)
            {
                ImageInspectionIssue issue = _visibleIssues[i];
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
                int index = i;
                row.RegisterCallback<ClickEvent>(_ => SelectIssue(index));
                _inspectList.Add(row);
                _issueRows.Add(row);
            }
            if (_inspectEmpty != null)
                _inspectEmpty.style.display = _visibleIssues.Count == 0 ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void ClearIssueRows()
        {
            for (int i = 0; i < _issueRows.Count; i++) _issueRows[i].RemoveFromHierarchy();
            _issueRows.Clear();
            if (_inspectEmpty != null) _inspectEmpty.style.display = DisplayStyle.Flex;
        }

        private void SelectIssue(int index)
        {
            _selectedIssue = index;
            for (int i = 0; i < _issueRows.Count; i++)
            {
                if (i == index) _issueRows[i].AddToClassList("inspect-issue-row--selected");
                else _issueRows[i].RemoveFromClassList("inspect-issue-row--selected");
            }
            ShowIssueDetail(index >= 0 && index < _visibleIssues.Count ? _visibleIssues[index] : null);
        }

        private void ShowIssueDetail(ImageInspectionIssue issue)
        {
            SetText("img-detail-severity", issue != null ? issue.SeverityText : null);
            SetText("img-detail-code", issue != null ? issue.Code : null);
            SetText("img-detail-location", issue != null ? issue.Location : null);
            SetText("img-detail-disposition", issue != null ? issue.DispositionText : null);
            SetText("img-detail-message", issue != null ? issue.Message : "请选择一条问题查看原因。");
        }

        private static string StateTitle(ImageInspectionState state)
        {
            switch (state)
            {
                case ImageInspectionState.Clean: return "检测通过";
                case ImageInspectionState.HasWarnings: return "存在警告";
                case ImageInspectionState.HasErrors: return "存在结构错误";
                case ImageInspectionState.UnsupportedFormat: return "不支持的格式";
                case ImageInspectionState.FileCheckFailed: return "复检未通过";
                case ImageInspectionState.InspectionFailed: return "检测失败";
                case ImageInspectionState.Stale: return "报告已失效";
                default: return "尚未检测";
            }
        }

        private static void ApplyStateClass(Label label, ImageInspectionState state)
        {
            if (label == null) return;
            label.RemoveFromClassList("inspect-state--ok");
            label.RemoveFromClassList("inspect-state--warn");
            label.RemoveFromClassList("inspect-state--error");
            label.RemoveFromClassList("inspect-state--muted");
            if (state == ImageInspectionState.Clean) label.AddToClassList("inspect-state--ok");
            else if (state == ImageInspectionState.HasWarnings) label.AddToClassList("inspect-state--warn");
            else if (state == ImageInspectionState.HasErrors) label.AddToClassList("inspect-state--error");
            else label.AddToClassList("inspect-state--muted");
        }

        // ------------------------------------------------------------ 修复卡片

        private string CurrentFormatId => SelectedItem != null
            ? ImageStructureParser.FormatIdForExtension(SelectedItem.Extension) : string.Empty;

        private IReadOnlyList<string> SelectedRuleIds()
        {
            string format = CurrentFormatId;
            var ids = new List<string>();
            if (format == "png" && _rulePng.value) ids.Add(PngRuleId);
            else if (format == "jpeg" && _ruleJpeg.value) ids.Add(JpegRuleId);
            else if (format == "bmp" && _ruleBmp.value) ids.Add(BmpRuleId);
            return ids;
        }

        private void ResetRepairCard()
        {
            _preview = null;
            _result = null;
            SetText("img-repair-name", SelectedItem != null ? SelectedItem.FileName : "未选择图片");
            SetText("img-repair-hint", SelectedItem == null
                ? "请选择一张图片后再进行修复。"
                : "检测通过后选择规则与输出路径，生成预览并执行修复；源文件保持只读。");
            ApplyRepairStatus("未就绪", "muted");
            SetText("img-repair-output-path", string.IsNullOrEmpty(_outputPath) ? "尚未选择输出路径" : _outputPath);
            SetText("img-repair-error", "");
            ToggleVisibility(_rulePng, CurrentFormatId == "png");
            ToggleVisibility(_ruleJpeg, CurrentFormatId == "jpeg");
            ToggleVisibility(_ruleBmp, CurrentFormatId == "bmp");
            ResetPreviewPanel();
            ResetResultPanel();
        }

        private static void ToggleVisibility(VisualElement element, bool visible)
        {
            if (element != null) element.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void ApplyRepairStatus(string text, string modifier)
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
            ApplyRepairStatus("预览已失效，请重新生成", "muted");
            ResetPreviewPanel();
            ResetResultPanel();
        }

        private void ResetPreviewPanel()
        {
            SetText("img-preview-source", null);
            SetText("img-preview-output", null);
            SetText("img-preview-before", null);
            SetText("img-preview-size", null);
            SetText("img-preview-verdict", "尚未生成修复预览。");
            SetText("img-preview-rules", null);
            SetText("img-preview-warnings", null);
        }

        private void ResetResultPanel()
        {
            SetText("img-result-status", "尚未执行修复");
            SetText("img-result-output", null);
            SetText("img-result-reports", null);
            SetText("img-result-verified", null);
            SetText("img-result-reason", null);
            SetText("img-result-cleanup", null);
            SetText("img-result-rules", null);
        }

        private void OnChooseOutputClicked()
        {
            if (SelectedItem == null)
            {
                SetText("img-repair-error", "请先选择一张图片。");
                return;
            }
            string ext = Path.GetExtension(SelectedItem.FileName);
            if (string.IsNullOrEmpty(ext)) ext = "." + CurrentFormatId;
            string baseName = Path.GetFileNameWithoutExtension(SelectedItem.FileName);
            var request = new FileSaveRequest
            {
                Title = "选择图片修复输出文件",
                SuggestedFileName = baseName + "_repaired" + ext,
                DefaultExtension = ext.TrimStart('.')
            };
            try
            {
                string parent = Path.GetDirectoryName(Path.GetDirectoryName(SelectedItem.FullPath));
                if (Directory.Exists(parent)) request.InitialDirectory = parent;
            }
            catch (Exception) { /* 目录不可解析时由对话框使用默认目录 */ }
            request.Filters.Add(new FileFilter("图片文件 (*" + ext + ")", "*" + ext));

            FilePickResult result;
            try { result = _savePicker.PickSaveFile(request); }
            catch (Exception ex)
            {
                SetText("img-repair-error", $"打开保存对话框失败：{ex.GetType().Name}: {ex.Message}");
                return;
            }
            if (result == null || result.Status != FilePickStatus.Success ||
                result.Paths == null || result.Paths.Length == 0 || string.IsNullOrWhiteSpace(result.Paths[0]))
            {
                if (result != null && result.Status != FilePickStatus.Cancelled)
                    SetText("img-repair-error", string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? "无法打开系统保存对话框。" : result.ErrorMessage);
                return;
            }
            _outputPath = result.Paths[0];
            SetText("img-repair-output-path", _outputPath);
            SetText("img-repair-error", "");
            InvalidatePreview();
        }

        private void OnPreviewClicked()
        {
            if (SelectedItem == null)
            {
                SetText("img-repair-error", "请先选择一张图片。");
                return;
            }
            _result = null;
            ResetResultPanel();
            _preview = _imageService.BuildPreview(SelectedItem, _outputPath, SelectedRuleIds());
            RenderPreview();
        }

        private void RenderPreview()
        {
            ResetPreviewPanel();
            if (_preview == null) return;
            SetText("img-preview-source", _preview.SourcePath);
            SetText("img-preview-output", string.IsNullOrEmpty(_preview.OutputPath) ? "尚未选择输出路径" : _preview.OutputPath);
            SetText("img-preview-before", _preview.BeforeReport != null
                ? $"错误 {_preview.BeforeReport.ErrorCount} / 警告 {_preview.BeforeReport.WarningCount} · {_preview.BeforeReport.Summary}" : null);
            if (_preview.CanExecute)
            {
                SetText("img-preview-size", $"{_preview.PredictedOutputLength} 字节");
                SetText("img-preview-verdict", ImageRepairService.StatusText(_preview.Status) + " · 可执行修复");
                SetText("img-preview-rules", ImageRepairService.FormatRules(_preview.PlannedRules));
                SetText("img-preview-warnings", string.Join("\n", _preview.Warnings));
                ApplyRepairStatus("预览就绪", "ok");
                SetText("img-repair-error", "");
            }
            else
            {
                SetText("img-preview-verdict", ImageRepairService.StatusText(_preview.Status));
                ApplyRepairStatus(ImageRepairService.StatusText(_preview.Status), "warn");
                SetText("img-repair-error", _preview.BlockingReason);
            }
        }

        private void OnExecuteClicked()
        {
            if (SelectedItem == null)
            {
                SetText("img-repair-error", "请先选择一张图片。");
                return;
            }
            if (_preview == null || !_preview.CanExecute)
            {
                SetText("img-repair-error", "请先生成有效的修复预览，再执行修复。");
                return;
            }
            _result = _imageService.Execute(SelectedItem, _outputPath, SelectedRuleIds());
            RenderResult();
        }

        private void RenderResult()
        {
            ResetResultPanel();
            if (_result == null) return;
            SetText("img-result-status", ImageRepairService.StatusText(_result.Status));
            SetText("img-result-output", string.IsNullOrEmpty(_result.OutputPath) ? null : _result.OutputPath);
            SetText("img-result-reports", _result.BeforeReport != null && _result.AfterReport != null
                ? $"修复前 错误 {_result.BeforeReport.ErrorCount}/警告 {_result.BeforeReport.WarningCount} → 修复后 错误 {_result.AfterReport.ErrorCount}/警告 {_result.AfterReport.WarningCount}"
                : "—");
            SetText("img-result-verified", _result.Success
                ? "写后重新检测通过 · 载荷等价校验通过 · 源文件 SHA-256 未变化"
                : (_result.OutputReinspectionPassed ? "写后重新检测通过" : "未通过或未执行"));
            SetText("img-result-reason", string.IsNullOrEmpty(_result.FailureReason) ? null : _result.FailureReason);
            SetText("img-result-cleanup", _result.CleanupAttempted
                ? (_result.CleanupSucceeded ? "已清理本次创建的不完整输出" : "清理未完成，残留：" + string.Join(", ", _result.ResidualPaths))
                : "无需清理");
            SetText("img-result-rules", ImageRepairService.FormatRules(_result.Rules));
            ApplyRepairStatus(_result.Success ? "修复成功" : ImageRepairService.StatusText(_result.Status),
                _result.Success ? "ok" : "error");
            SetText("img-repair-error", _result.Success ? "" : _result.FailureReason);
        }
    }
}
