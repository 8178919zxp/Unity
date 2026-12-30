using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Images;
using AssetRepairTool.Logging;
using AssetRepairTool.Model;
using AssetRepairTool.Recheck;

namespace AssetRepairTool.Services
{
    // ------------------------------------------------------------ 检测记录与存储

    /// <summary>单条素材的图片检测记录：报告只在真实检测完成的状态下存在。</summary>
    public sealed class ImageInspectionEntry
    {
        public ImageInspectionEntry(string assetId, string fileName, ImageInspectionState state,
            ImageInspectionReport report, string message, AssetFileSnapshot snapshot)
        {
            AssetId = assetId ?? string.Empty;
            FileName = fileName ?? string.Empty;
            State = state;
            Report = report;
            Message = message ?? string.Empty;
            Snapshot = snapshot;
        }

        public string AssetId { get; }
        public string FileName { get; }
        public ImageInspectionState State { get; }
        public ImageInspectionReport Report { get; }
        public string Message { get; }
        public AssetFileSnapshot Snapshot { get; }

        public bool IsReportState =>
            State == ImageInspectionState.Clean ||
            State == ImageInspectionState.HasWarnings ||
            State == ImageInspectionState.HasErrors;

        public bool HasReport => IsReportState && Report != null;

        public ImageInspectionEntry AsStale(string reason)
        {
            return new ImageInspectionEntry(AssetId, FileName, ImageInspectionState.Stale, null,
                string.IsNullOrWhiteSpace(reason) ? "文件状态已变化，原检测报告已失效。" : reason, Snapshot);
        }
    }

    public sealed class ImageInspectionReportStore
    {
        private readonly Dictionary<string, ImageInspectionEntry> _entries = new Dictionary<string, ImageInspectionEntry>(StringComparer.Ordinal);

        public void Set(ImageInspectionEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.AssetId)) return;
            _entries[entry.AssetId] = entry;
        }

        public bool TryGet(string assetId, out ImageInspectionEntry entry)
        {
            if (string.IsNullOrEmpty(assetId)) { entry = null; return false; }
            return _entries.TryGetValue(assetId, out entry);
        }

        public ImageInspectionEntry Invalidate(string assetId, string reason)
        {
            if (!_entries.TryGetValue(assetId, out var current)) return null;
            ImageInspectionEntry stale = current.AsStale(reason);
            _entries[assetId] = stale;
            return stale;
        }

        public void Remove(string assetId)
        {
            if (!string.IsNullOrEmpty(assetId)) _entries.Remove(assetId);
        }

        public void Clear() { _entries.Clear(); }

        public int Prune(IReadOnlyList<AssetItem> items)
        {
            var valid = new HashSet<string>(StringComparer.Ordinal);
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i] != null && !string.IsNullOrEmpty(items[i].Id)) valid.Add(items[i].Id);
                }
            }
            var remove = new List<string>();
            foreach (string key in _entries.Keys)
            {
                if (!valid.Contains(key)) remove.Add(key);
            }
            for (int i = 0; i < remove.Count; i++) _entries.Remove(remove[i]);
            return remove.Count;
        }
    }

    // ------------------------------------------------------------ 修复状态与结果

    public enum ImageRepairStatus
    {
        Ready,
        Success,
        NoChanges,
        InvalidRequest,
        FileCheckFailed,
        UnsupportedFormat,
        ReadFailed,
        InspectionFailed,
        UnrepairableIssues,
        RuleFailed,
        OutputPathInvalid,
        OutputFileExists,
        WriteFailed,
        VerificationFailed,
        SourceModified,
        LimitExceeded,
        UnexpectedError
    }

    public sealed class ImageRepairRuleSummary
    {
        public ImageRepairRuleSummary(string ruleId, string displayName, string changeSummary)
        {
            RuleId = ruleId ?? string.Empty;
            DisplayName = displayName ?? string.Empty;
            ChangeSummary = changeSummary ?? string.Empty;
        }
        public string RuleId { get; }
        public string DisplayName { get; }
        public string ChangeSummary { get; }
    }

    public sealed class ImageRepairPreview
    {
        public string AssetId { get; set; }
        public string FileName { get; set; }
        public string FormatId { get; set; }
        public string SourcePath { get; set; }
        public string OutputPath { get; set; }
        public ImageRepairStatus Status { get; set; }
        public bool CanExecute => Status == ImageRepairStatus.Ready;
        public bool HasChanges => RepairedBytes != null;
        public string BlockingReason { get; set; } = string.Empty;
        public ImageInspectionReport BeforeReport { get; set; }
        public ImageInspectionReport PredictedAfterReport { get; set; }
        public IReadOnlyList<ImageRepairRuleSummary> PlannedRules { get; set; } = Array.Empty<ImageRepairRuleSummary>();
        public IReadOnlyList<string> Warnings { get; set; } = Array.Empty<string>();
        public string PredictedOutputSha256 { get; set; } = string.Empty;
        public long PredictedOutputLength { get; set; }

        /// <summary>内部使用：执行时只采用"自己重建的那份可信预览"的字节，不重复应用规则。</summary>
        internal byte[] RepairedBytes { get; set; }
    }

    public sealed class ImageRepairResult
    {
        public ImageRepairStatus Status { get; set; }
        public bool Success => Status == ImageRepairStatus.Success;
        public string OutputPath { get; set; } = string.Empty;
        public string FailureReason { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public IReadOnlyList<ImageRepairRuleSummary> Rules { get; set; } = Array.Empty<ImageRepairRuleSummary>();
        public ImageInspectionReport BeforeReport { get; set; }
        public ImageInspectionReport AfterReport { get; set; }
        public bool SourceUnchanged { get; set; }
        public bool OutputPayloadEquivalent { get; set; }
        public bool OutputReinspectionPassed { get; set; }
        public bool CleanupAttempted { get; set; }
        public bool CleanupSucceeded { get; set; }
        public IReadOnlyList<string> ResidualPaths { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// 图片检测 + 修复预览 + 修复执行服务（同步主线程）。
    /// 复用统一的 AssetTaskGate / IFileRecheckService / LoggingService / PathRealPathHelper，
    /// 检测与规则共用 ImageStructureParser 单一解析内核。
    /// 安全边界：只读源文件、源 SHA-256 写前写后校验、不覆盖已有输出、写后基于输出文件重新检测、
    /// 载荷等价校验、失败清理本次创建的输出文件。
    /// </summary>
    public sealed class ImageRepairService
    {
        public const string InspectTaskName = "检测图片";
        public const string RepairTaskName = "修复图片";
        private const string ModuleName = "图片处理";

        private readonly LoggingService _logging;
        private readonly AssetTaskGate _taskGate;
        private readonly IFileRecheckService _recheck;
        private readonly ImageRepairRuleRegistry _rules;
        private readonly ImageInspectionReportStore _store = new ImageInspectionReportStore();

        public ImageRepairService(LoggingService logging, AssetTaskGate taskGate,
            IFileRecheckService recheck, ImageRepairRuleRegistry rules)
        {
            _logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _taskGate = taskGate ?? throw new ArgumentNullException(nameof(taskGate));
            _recheck = recheck ?? throw new ArgumentNullException(nameof(recheck));
            _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        }

        public ImageInspectionReportStore Store => _store;

        // ------------------------------------------------------------ 检测

        public ImageInspectionEntry Inspect(AssetItem item)
        {
            if (item == null)
            {
                _taskGate.CheckBeforeTask(ModuleType.Image, null, InspectTaskName);
                return null;
            }
            if (item.ModuleType != ModuleType.Image)
            {
                _logging.Add(ModuleName, $"「{InspectTaskName}」未执行：「{item.FileName}」不属于图片模块。", LogResult.Warning);
                return null;
            }

            FileRecheckResult gate = _taskGate.CheckBeforeTask(ModuleType.Image, item, InspectTaskName);
            if (gate == null || !gate.IsValid)
            {
                var failed = new ImageInspectionEntry(item.Id, item.FileName, ImageInspectionState.FileCheckFailed,
                    null, "文件状态复检未通过，未执行检测：" + (gate != null ? gate.Message : "无结果"), item.FileSnapshot);
                _store.Set(failed);
                return failed;
            }

            string formatId = ImageStructureParser.FormatIdForExtension(item.Extension);
            if (string.IsNullOrEmpty(formatId))
            {
                var unsupported = new ImageInspectionEntry(item.Id, item.FileName, ImageInspectionState.UnsupportedFormat,
                    null, "当前版本暂不支持该图片格式的结构检测（支持 PNG / JPEG / BMP）。", item.FileSnapshot);
                _store.Set(unsupported);
                _logging.Add(ModuleName, $"「{InspectTaskName}」未执行：「{item.FileName}」{unsupported.Message}", LogResult.Warning);
                return unsupported;
            }

            byte[] bytes;
            ImageRepairStatus readStatus = TryReadAll(item.FullPath, out bytes);
            if (readStatus != ImageRepairStatus.Ready)
            {
                ImageInspectionState state = readStatus == ImageRepairStatus.LimitExceeded
                    ? ImageInspectionState.InspectionFailed : ImageInspectionState.FileCheckFailed;
                var failed = new ImageInspectionEntry(item.Id, item.FileName, state, null,
                    $"读取图片文件失败或超出 {ImageStructureParser.MaxFileBytes / 1024 / 1024} MB 上限。", item.FileSnapshot);
                _store.Set(failed);
                _logging.Add(ModuleName, $"「{InspectTaskName}」失败：「{item.FileName}」{failed.Message}", LogResult.Error);
                return failed;
            }

            ImageInspectionReport report;
            try
            {
                report = ImageStructureParser.Parse(bytes, formatId).Report;
            }
            catch (Exception ex)
            {
                var failed = new ImageInspectionEntry(item.Id, item.FileName, ImageInspectionState.InspectionFailed,
                    null, $"检测器执行异常：{ex.GetType().Name}: {ex.Message}", item.FileSnapshot);
                _store.Set(failed);
                _logging.Add(ModuleName, $"「{InspectTaskName}」失败：「{item.FileName}」{failed.Message}", LogResult.Error);
                return failed;
            }

            ImageInspectionState finalState = report.ErrorCount > 0 ? ImageInspectionState.HasErrors
                : report.WarningCount > 0 ? ImageInspectionState.HasWarnings : ImageInspectionState.Clean;
            var entry = new ImageInspectionEntry(item.Id, item.FileName, finalState, report, report.Summary, item.FileSnapshot);
            _store.Set(entry);
            LogResult level = finalState == ImageInspectionState.HasErrors ? LogResult.Error
                : finalState == ImageInspectionState.HasWarnings ? LogResult.Warning : LogResult.Success;
            _logging.Add(ModuleName,
                $"「{InspectTaskName}」完成：「{item.FileName}」错误 {report.ErrorCount}、警告 {report.WarningCount}、提示 {report.InfoCount}。{report.Summary}",
                level);
            return entry;
        }

        public ImageInspectionEntry RevalidateSelection(AssetItem item)
        {
            if (item == null || item.ModuleType != ModuleType.Image) return null;
            if (!_store.TryGet(item.Id, out var entry)) return null;
            if (!entry.IsReportState || entry.State == ImageInspectionState.Stale) return entry;
            if (entry.Snapshot == null || item.FileSnapshot == null || !ReferenceEquals(entry.Snapshot, item.FileSnapshot))
                return _store.Invalidate(item.Id, "检测时的文件快照与当前素材记录不一致，原检测报告已失效，请重新检测。");
            try
            {
                FileRecheckResult result = _recheck.Recheck(item.FileSnapshot);
                if (result == null || !result.IsValid)
                    return _store.Invalidate(item.Id, "文件状态已发生变化，原检测报告已失效，请重新检测。");
            }
            catch (Exception ex)
            {
                return _store.Invalidate(item.Id, $"复检异常：{ex.GetType().Name}: {ex.Message}，原检测报告已失效。");
            }
            return entry;
        }

        public int Prune(IReadOnlyList<AssetItem> items) { return _store.Prune(items); }

        // ------------------------------------------------------------ 预览

        /// <summary>只读预览：不修改源文件、不生成最终修复文件、不写操作日志；只在内存中计算预测结果。</summary>
        public ImageRepairPreview BuildPreview(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds = null)
        {
            return BuildPreviewCore(item, outputPath, selectedRuleIds);
        }

        /// <summary>
        /// 执行：门禁复检（写日志）→ 重建一份可信预览 → 直接采用该预览的修复字节 →
        /// 事务写入 → 基于输出文件重新检测与载荷等价校验 → 失败清理 → 结果/日志。
        /// 不在 Execute 内第二次独立应用规则。
        /// </summary>
        public ImageRepairResult Execute(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds = null)
        {
            if (item == null)
            {
                _taskGate.CheckBeforeTask(ModuleType.Image, null, RepairTaskName);
                return Fail(ImageRepairStatus.InvalidRequest, "未选择图片文件，任务未执行。", null);
            }

            FileRecheckResult gate = _taskGate.CheckBeforeTask(ModuleType.Image, item, RepairTaskName);
            if (gate == null || !gate.IsValid)
            {
                string reason = "文件状态复检未通过：" + (gate != null ? gate.Message : "无结果");
                _logging.Add(ModuleName, $"「{RepairTaskName}」已阻止：「{item.FileName}」{reason}", LogResult.Error);
                return Fail(ImageRepairStatus.FileCheckFailed, reason, null);
            }

            ImageRepairPreview preview = BuildPreviewCore(item, outputPath, selectedRuleIds);
            if (!preview.CanExecute)
            {
                LogResult level = IsMinorStatus(preview.Status) ? LogResult.Warning : LogResult.Error;
                _logging.Add(ModuleName,
                    $"「{RepairTaskName}」未执行：「{item.FileName}」{StatusText(preview.Status)} · {preview.BlockingReason}", level);
                return Fail(preview.Status, preview.BlockingReason, null);
            }

            byte[] output = preview.RepairedBytes;
            string sourcePath = item.FullPath;
            string baselineHash = ComputeSha256(sourcePath);
            string predictedHash = preview.PredictedOutputSha256;
            string tempPath = null;
            bool outputCreated = false;

            try
            {
                string outputDir = Path.GetDirectoryName(preview.OutputPath);
                tempPath = Path.Combine(outputDir, ".art-image-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllBytes(tempPath, output);
                if (ComputeSha256(tempPath) != predictedHash)
                    throw new IOException("临时文件哈希与预览预测值不一致。");
                if (File.Exists(preview.OutputPath))
                {
                    return FinishFailure(ImageRepairStatus.OutputFileExists, "输出文件已存在，未覆盖任何文件。",
                        preview, tempPath, false, predictedHash);
                }
                File.Move(tempPath, preview.OutputPath);
                tempPath = null;
                outputCreated = true;
            }
            catch (Exception ex)
            {
                return FinishFailure(ImageRepairStatus.WriteFailed, $"写入输出文件失败：{ex.GetType().Name}: {ex.Message}",
                    preview, tempPath, false, predictedHash);
            }

            // 写后验证：全部基于真实输出文件重新读取，与内存检测使用同一解析内核。
            string failure = null;
            ImageRepairStatus failureStatus = ImageRepairStatus.VerificationFailed;
            ImageInspectionReport after = null;
            bool payloadEquivalent = false;
            bool reinspectionPassed = false;
            try
            {
                if (ComputeSha256(sourcePath) != baselineHash)
                {
                    failure = "源文件在修复期间发生变化（SHA-256 不一致）。";
                    failureStatus = ImageRepairStatus.SourceModified;
                }
                else
                {
                    byte[] written = File.ReadAllBytes(preview.OutputPath);
                    after = ImageStructureParser.Parse(written, preview.FormatId).Report;
                    reinspectionPassed = after.ErrorCount == 0 && after.CountOf(FirstTargetCode(preview)) == 0;
                    if (!reinspectionPassed) failure = "写后重新检测仍存在错误或目标问题未消除。";
                    payloadEquivalent = VerifyPayloadEquivalence(preview, output, written);
                    if (failure == null && !payloadEquivalent) failure = "载荷等价校验失败：输出与预期局部结构修改不一致。";
                    if (failure == null && ComputeSha256(preview.OutputPath) != predictedHash)
                        failure = "输出文件哈希与预览预测值不一致。";
                }
            }
            catch (Exception ex)
            {
                failure = $"写后验证异常：{ex.GetType().Name}: {ex.Message}";
            }

            if (failure != null)
            {
                return FinishFailure(failureStatus, failure, preview, null, outputCreated, predictedHash,
                    after, payloadEquivalent, reinspectionPassed);
            }

            var result = new ImageRepairResult
            {
                Status = ImageRepairStatus.Success,
                OutputPath = preview.OutputPath,
                Rules = preview.PlannedRules,
                BeforeReport = preview.BeforeReport,
                AfterReport = after,
                SourceUnchanged = true,
                OutputPayloadEquivalent = true,
                OutputReinspectionPassed = true,
                Summary = $"修复完成：应用 {preview.PlannedRules.Count} 条规则，另存 {Path.GetFileName(preview.OutputPath)}；源文件未修改，写后重新检测与载荷等价校验通过。"
            };
            _logging.Add(ModuleName,
                $"「{RepairTaskName}」成功：「{item.FileName}」→ {result.OutputPath} · {result.Summary} · {FormatRules(preview.PlannedRules)}",
                LogResult.Success);
            return result;
        }

        // ------------------------------------------------------------ 预览内核

        private ImageRepairPreview BuildPreviewCore(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds)
        {
            var preview = new ImageRepairPreview
            {
                AssetId = item != null ? item.Id : string.Empty,
                FileName = item != null ? item.FileName : string.Empty,
                SourcePath = item != null ? item.FullPath : string.Empty,
                OutputPath = string.IsNullOrWhiteSpace(outputPath) ? string.Empty : outputPath.Trim(),
                Status = ImageRepairStatus.InvalidRequest
            };
            if (item == null || item.ModuleType != ModuleType.Image || item.FileSnapshot == null)
            {
                return Block(preview, ImageRepairStatus.InvalidRequest, "未选择有效图片素材或缺少导入快照。");
            }

            try
            {
                FileRecheckResult quiet = _recheck.Recheck(item.FileSnapshot);
                if (quiet == null || !quiet.IsValid)
                    return Block(preview, ImageRepairStatus.FileCheckFailed, "只读文件状态复检未通过：" + (quiet != null ? quiet.Message : "无结果"));
            }
            catch (Exception ex)
            {
                return Block(preview, ImageRepairStatus.FileCheckFailed, $"复检异常：{ex.GetType().Name}: {ex.Message}");
            }

            preview.FormatId = ImageStructureParser.FormatIdForExtension(item.Extension);
            if (string.IsNullOrEmpty(preview.FormatId))
                return Block(preview, ImageRepairStatus.UnsupportedFormat, "当前版本暂不支持该图片格式的结构检测与修复。");

            byte[] bytes;
            ImageRepairStatus read = TryReadAll(item.FullPath, out bytes);
            if (read != ImageRepairStatus.Ready)
                return Block(preview, read, read == ImageRepairStatus.LimitExceeded
                    ? "图片超过 64 MB 上限，未执行检测。" : "无法读取图片文件。");

            ImageStructureInfo before = ImageStructureParser.Parse(bytes, preview.FormatId);
            preview.BeforeReport = before.Report;
            if (before.Report.HasErrors)
                return Block(preview, ImageRepairStatus.UnrepairableIssues,
                    $"图片存在 {before.Report.ErrorCount} 个结构错误；本版本只在结构完全合法时执行尾部/字段级修复，其余问题只检测不自动修复。");

            IReadOnlyList<IImageRepairRule> available = _rules.GetRules(preview.FormatId);
            List<IImageRepairRule> selected;
            if (!SelectRules(available, selectedRuleIds, out selected, out string selectionError))
                return Block(preview, ImageRepairStatus.InvalidRequest, selectionError);

            byte[] current = bytes;
            var summaries = new List<ImageRepairRuleSummary>();
            var warnings = new List<string>();
            for (int i = 0; i < selected.Count; i++)
            {
                IImageRepairRule rule = selected[i];
                bool targeted = HasAutoRepairableIssue(before.Report, rule.TargetIssueCode);
                ImageRepairRuleResult applied = rule.Apply(new ImageRepairContext(current, preview.FormatId));
                if (applied.Success && applied.OutputBytes != null)
                {
                    current = applied.OutputBytes;
                    summaries.Add(new ImageRepairRuleSummary(rule.RuleId, rule.DisplayName, applied.ChangeSummary));
                }
                else if (targeted)
                {
                    return Block(preview, ImageRepairStatus.RuleFailed,
                        $"规则「{rule.DisplayName}」前提校验失败：{applied.Message}");
                }
            }

            preview.PlannedRules = summaries;
            if (summaries.Count == 0)
                return Block(preview, ImageRepairStatus.NoChanges, "所选规则均无可修复的问题，未生成任何输出文件。");

            ImageInspectionReport predicted = ImageStructureParser.Parse(current, preview.FormatId).Report;
            preview.PredictedAfterReport = predicted;
            if (predicted.HasErrors)
                return Block(preview, ImageRepairStatus.UnrepairableIssues, "预测输出仍存在结构错误，已阻止执行。");

            if (!ValidateOutputPath(item.FullPath, preview.OutputPath, preview.FormatId,
                    out string normalized, out ImageRepairStatus pathStatus, out string pathError))
            {
                preview.OutputPath = normalized;
                return Block(preview, pathStatus, pathError);
            }
            preview.OutputPath = normalized;

            warnings.Add("修复结果另存为新文件，源文件保持只读、绝不覆盖。");
            warnings.Add("本模块只做局部结构写入，不解码/重编码像素，不等于恢复丢失的图像内容。");
            if (preview.FormatId == "jpeg")
                warnings.Add("JPEG 仅校验容器结构与尾部字节，不验证 Huffman/量化等熵编码正确性；MPF 多图与特殊编码一律不自动清理。");
            if (preview.FormatId == "bmp")
                warnings.Add("BMP 仅在未压缩 BI_RGB、偏移合法、像素数据完整时改写 bfSize 4 字节。");
            preview.Warnings = warnings;
            preview.RepairedBytes = current;
            preview.PredictedOutputLength = current.Length;
            preview.PredictedOutputSha256 = ComputeSha256(current);
            preview.Status = ImageRepairStatus.Ready;
            return preview;
        }

        private static bool SelectRules(IReadOnlyList<IImageRepairRule> available,
            IReadOnlyList<string> ids, out List<IImageRepairRule> selected, out string error)
        {
            selected = new List<IImageRepairRule>();
            error = string.Empty;
            if (ids == null)
            {
                for (int i = 0; i < available.Count; i++) selected.Add(available[i]);
                return true;
            }
            if (ids.Count == 0)
            {
                error = "未选择任何修复规则。";
                return false;
            }
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < ids.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(ids[i])) { error = "存在空的规则 ID。"; return false; }
                wanted.Add(ids[i]);
            }
            for (int i = 0; i < available.Count; i++)
            {
                if (wanted.Remove(available[i].RuleId)) selected.Add(available[i]);
            }
            if (wanted.Count > 0)
            {
                error = "存在未知或跨格式的修复规则 ID。";
                return false;
            }
            return true;
        }

        private static bool HasAutoRepairableIssue(ImageInspectionReport report, string code)
        {
            if (report == null) return false;
            for (int i = 0; i < report.Issues.Count; i++)
            {
                if (string.Equals(report.Issues[i].Code, code, StringComparison.Ordinal) &&
                    report.Issues[i].Disposition == ImageRepairDisposition.AutoRepairable) return true;
            }
            return false;
        }

        private static bool ValidateOutputPath(string sourcePath, string raw, string formatId,
            out string normalized, out ImageRepairStatus status, out string error)
        {
            normalized = string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim();
            status = ImageRepairStatus.OutputPathInvalid;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "输出路径为空，请先选择输出路径。";
                return false;
            }
            try
            {
                normalized = Path.GetFullPath(raw.Trim());
            }
            catch (Exception ex)
            {
                error = $"输出路径非法：{ex.Message}";
                return false;
            }
            if (Directory.Exists(normalized))
            {
                error = "输出路径是目录，不能作为输出文件。";
                return false;
            }
            if (!PathRealPathHelper.ValidateFileName(Path.GetFileName(normalized), out string nameError))
            {
                error = $"输出文件名非法：{nameError}";
                return false;
            }
            string ext = Path.GetExtension(normalized).ToLowerInvariant();
            if (ImageStructureParser.FormatIdForExtension(ext) != formatId)
            {
                error = $"输出扩展名 {ext} 与源格式 {formatId} 不一致。";
                return false;
            }
            if (PathRealPathHelper.AreSamePath(normalized, sourcePath))
            {
                error = "输出路径不能与源文件相同（禁止覆盖原文件）。";
                return false;
            }
            string parent = Path.GetDirectoryName(normalized);
            string sourceDir = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            {
                error = "输出目录不存在。";
                return false;
            }
            if (!string.IsNullOrEmpty(sourceDir) && PathRealPathHelper.IsSameOrInsideDirectory(parent, sourceDir))
            {
                error = "输出不能位于源文件所在目录或其子目录，请另选目录。";
                return false;
            }
            if (File.Exists(normalized))
            {
                status = ImageRepairStatus.OutputFileExists;
                error = "输出文件已存在，禁止覆盖，请另选路径。";
                return false;
            }
            return true;
        }

        // ------------------------------------------------------------ 校验与清理

        private static bool VerifyPayloadEquivalence(ImageRepairPreview preview, byte[] expected, byte[] written)
        {
            if (expected == null || written == null || expected.Length != written.Length) return false;
            // 写入字节必须与预览计算出的字节完全一致（前缀/4 字节字段差异已由规则保证）。
            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] != written[i]) return false;
            }
            // 与源文件对比：PNG/JPEG 为严格前缀；BMP 仅 4 字节 bfSize 不同且等长。
            byte[] source = File.ReadAllBytes(preview.SourcePath);
            if (preview.FormatId == "bmp")
            {
                if (source.Length != written.Length) return false;
                for (int i = 0; i < written.Length; i++)
                {
                    if ((i >= 2 && i < 6) || source[i] == written[i]) continue;
                    return false;
                }
                return true;
            }
            if (written.Length > source.Length) return false;
            for (int i = 0; i < written.Length; i++)
            {
                if (source[i] != written[i]) return false;
            }
            return true;
        }

        private ImageRepairResult FinishFailure(ImageRepairStatus status, string reason, ImageRepairPreview preview,
            string tempPath, bool outputCreated, string predictedHash,
            ImageInspectionReport after = null, bool payloadEquivalent = false, bool reinspectionPassed = false)
        {
            bool cleanupAttempted = false, cleanupSucceeded = true;
            var residual = new List<string>();
            if (tempPath != null && File.Exists(tempPath))
            {
                cleanupAttempted = true;
                try { File.Delete(tempPath); }
                catch { cleanupSucceeded = false; residual.Add(tempPath); }
            }
            if (outputCreated && preview != null && !string.IsNullOrEmpty(preview.OutputPath) && File.Exists(preview.OutputPath))
            {
                cleanupAttempted = true;
                try
                {
                    // 身份校验：只删除本次创建的、哈希与预测值一致的输出文件。
                    if (ComputeSha256(preview.OutputPath) == predictedHash) File.Delete(preview.OutputPath);
                    else { cleanupSucceeded = false; residual.Add(preview.OutputPath); }
                }
                catch { cleanupSucceeded = false; residual.Add(preview.OutputPath); }
            }
            var result = new ImageRepairResult
            {
                Status = status,
                OutputPath = preview != null ? preview.OutputPath : string.Empty,
                FailureReason = reason,
                Summary = $"修复未完成：{reason}",
                Rules = preview != null ? preview.PlannedRules : Array.Empty<ImageRepairRuleSummary>(),
                BeforeReport = preview != null ? preview.BeforeReport : null,
                AfterReport = after,
                OutputPayloadEquivalent = payloadEquivalent,
                OutputReinspectionPassed = reinspectionPassed,
                CleanupAttempted = cleanupAttempted,
                CleanupSucceeded = cleanupSucceeded,
                ResidualPaths = residual
            };
            _logging.Add(ModuleName, $"「{RepairTaskName}」失败：{reason}" +
                (residual.Count > 0 ? $" · 残留文件：{string.Join(", ", residual)}" : string.Empty), LogResult.Error);
            return result;
        }

        private static ImageRepairResult Fail(ImageRepairStatus status, string reason, ImageRepairPreview preview)
        {
            return new ImageRepairResult
            {
                Status = status,
                FailureReason = reason,
                Summary = $"修复未执行：{reason}",
                OutputPath = preview != null ? preview.OutputPath : string.Empty
            };
        }

        private static ImageRepairPreview Block(ImageRepairPreview preview, ImageRepairStatus status, string reason)
        {
            preview.Status = status;
            preview.BlockingReason = reason;
            preview.RepairedBytes = null;
            return preview;
        }

        private static bool IsMinorStatus(ImageRepairStatus status)
        {
            return status == ImageRepairStatus.NoChanges || status == ImageRepairStatus.InvalidRequest ||
                   status == ImageRepairStatus.UnsupportedFormat || status == ImageRepairStatus.OutputFileExists;
        }

        private static string FirstTargetCode(ImageRepairPreview preview)
        {
            if (preview != null && preview.PlannedRules.Count > 0 && preview.BeforeReport != null)
            {
                // 目标问题代码由规则摘要反查：三条规则各自对应唯一警告代码。
                string rule = preview.PlannedRules[0].RuleId;
                if (rule == "png_strip_trailing_data") return ImageIssueCodes.PngTrailingData;
                if (rule == "jpeg_strip_trailing_data") return ImageIssueCodes.JpegTrailingData;
                if (rule == "bmp_fix_file_size") return ImageIssueCodes.BmpDeclaredSizeMismatch;
            }
            return string.Empty;
        }

        public static string StatusText(ImageRepairStatus status)
        {
            switch (status)
            {
                case ImageRepairStatus.Ready: return "预览就绪，可执行修复";
                case ImageRepairStatus.Success: return "修复成功";
                case ImageRepairStatus.NoChanges: return "无可修复变化";
                case ImageRepairStatus.InvalidRequest: return "请求无效";
                case ImageRepairStatus.FileCheckFailed: return "文件状态复检未通过";
                case ImageRepairStatus.UnsupportedFormat: return "不支持的图片格式";
                case ImageRepairStatus.ReadFailed: return "读取失败";
                case ImageRepairStatus.InspectionFailed: return "检测失败";
                case ImageRepairStatus.UnrepairableIssues: return "存在无法自动修复的结构问题";
                case ImageRepairStatus.RuleFailed: return "修复规则前提不满足";
                case ImageRepairStatus.OutputPathInvalid: return "输出路径非法";
                case ImageRepairStatus.OutputFileExists: return "输出文件已存在";
                case ImageRepairStatus.WriteFailed: return "写入失败";
                case ImageRepairStatus.VerificationFailed: return "写后验证失败";
                case ImageRepairStatus.SourceModified: return "源文件被修改";
                case ImageRepairStatus.LimitExceeded: return "超出大小上限";
                default: return "未知错误";
            }
        }

        public static string FormatRules(IReadOnlyList<ImageRepairRuleSummary> rules)
        {
            if (rules == null || rules.Count == 0) return "无规则";
            var parts = new List<string>();
            for (int i = 0; i < rules.Count; i++) parts.Add($"{rules[i].DisplayName}（{rules[i].ChangeSummary}）");
            return string.Join("；", parts);
        }

        // ------------------------------------------------------------ 文件辅助

        private static ImageRepairStatus TryReadAll(string path, out byte[] bytes)
        {
            bytes = null;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0) return ImageRepairStatus.ReadFailed;
                if (info.Length > ImageStructureParser.MaxFileBytes) return ImageRepairStatus.LimitExceeded;
                bytes = File.ReadAllBytes(path);
                return ImageRepairStatus.Ready;
            }
            catch (Exception)
            {
                return ImageRepairStatus.ReadFailed;
            }
        }

        public static string ComputeSha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        public static string ComputeSha256(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
            }
        }
    }
}
