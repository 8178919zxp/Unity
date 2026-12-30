using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using AssetRepairTool.AssetData;
using AssetRepairTool.Audio;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Model;
using AssetRepairTool.Recheck;

namespace AssetRepairTool.Services
{
    public enum AudioInspectionState
    {
        Clean, HasWarnings, HasErrors, FileCheckFailed, UnsupportedFormat, InspectionFailed, Stale
    }

    public enum AudioRepairStatus
    {
        Ready, Success, NoChanges, InvalidRequest, FileCheckFailed, UnsupportedFormat,
        ReadFailed, UnrepairableIssues, RuleFailed, OutputPathInvalid, OutputFileExists,
        WriteFailed, VerificationFailed, SourceModified, LimitExceeded
    }

    public sealed class AudioInspectionEntry
    {
        public AudioInspectionEntry(string assetId, string fileName, AudioInspectionState state,
            WavReport report, string message, AssetFileSnapshot snapshot)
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
        public AudioInspectionState State { get; }
        public WavReport Report { get; }
        public string Message { get; }
        public AssetFileSnapshot Snapshot { get; }
        public bool HasReport => Report != null &&
            (State == AudioInspectionState.Clean || State == AudioInspectionState.HasWarnings || State == AudioInspectionState.HasErrors);
        public AudioInspectionEntry AsStale(string reason)
        {
            return new AudioInspectionEntry(AssetId, FileName, AudioInspectionState.Stale, null, reason, Snapshot);
        }
    }

    public sealed class AudioInspectionReportStore
    {
        private readonly Dictionary<string, AudioInspectionEntry> _entries = new Dictionary<string, AudioInspectionEntry>(StringComparer.Ordinal);
        public void Set(AudioInspectionEntry e) { if (e != null && !string.IsNullOrEmpty(e.AssetId)) _entries[e.AssetId] = e; }
        public bool TryGet(string id, out AudioInspectionEntry e) { if (string.IsNullOrEmpty(id)) { e = null; return false; } return _entries.TryGetValue(id, out e); }
        public AudioInspectionEntry Invalidate(string id, string reason)
        {
            if (!_entries.TryGetValue(id, out var current)) return null;
            var stale = current.AsStale(reason);
            _entries[id] = stale;
            return stale;
        }
        public int Prune(IReadOnlyList<AssetItem> items)
        {
            var valid = new HashSet<string>(StringComparer.Ordinal);
            if (items != null) for (int i = 0; i < items.Count; i++) if (items[i] != null) valid.Add(items[i].Id);
            var remove = new List<string>();
            foreach (string key in _entries.Keys) if (!valid.Contains(key)) remove.Add(key);
            for (int i = 0; i < remove.Count; i++) _entries.Remove(remove[i]);
            return remove.Count;
        }
    }

    public sealed class AudioRepairPreview
    {
        public string SourcePath { get; set; }
        public string OutputPath { get; set; }
        public AudioRepairStatus Status { get; set; }
        public bool CanExecute => Status == AudioRepairStatus.Ready;
        public string BlockingReason { get; set; } = string.Empty;
        public WavReport BeforeReport { get; set; }
        public WavReport PredictedAfterReport { get; set; }
        public IReadOnlyList<string> PlannedRules { get; set; } = Array.Empty<string>();
        public long PredictedOutputLength { get; set; }
        public string PredictedOutputSha256 { get; set; } = string.Empty;
        internal byte[] RepairedBytes { get; set; }
    }

    public sealed class AudioRepairResult
    {
        public AudioRepairStatus Status { get; set; }
        public bool Success => Status == AudioRepairStatus.Success;
        public string OutputPath { get; set; } = string.Empty;
        public string FailureReason { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public IReadOnlyList<string> Rules { get; set; } = Array.Empty<string>();
        public WavReport BeforeReport { get; set; }
        public WavReport AfterReport { get; set; }
        public bool SourceUnchanged { get; set; }
        public bool OutputReinspectionPassed { get; set; }
        public bool OutputPayloadEquivalent { get; set; }
        public bool CleanupAttempted { get; set; }
        public bool CleanupSucceeded { get; set; }
        public IReadOnlyList<string> ResidualPaths { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// 音频模块（WAV）最小可用服务：RIFF 结构检测 + 两条安全的 4 字节长度字段修复 +
    /// 只读预览 + 另存执行 + 写后重新检测 + 源文件保护 + 失败清理。
    /// 复用统一门禁、复检、日志与路径工具；不解码音频、不重编码、不引入任何音频库。
    /// </summary>
    public sealed class AudioRepairService
    {
        public const string InspectTaskName = "检测音频";
        public const string RepairTaskName = "修复音频";
        private const string ModuleName = "音频处理";
        private static readonly string[] RuleOrder = { WavStructureParser.FixDataSizeRuleId, WavStructureParser.FixRiffSizeRuleId };

        private readonly LoggingService _logging;
        private readonly AssetTaskGate _taskGate;
        private readonly IFileRecheckService _recheck;
        private readonly AudioInspectionReportStore _store = new AudioInspectionReportStore();

        public AudioRepairService(LoggingService logging, AssetTaskGate taskGate, IFileRecheckService recheck)
        {
            _logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _taskGate = taskGate ?? throw new ArgumentNullException(nameof(taskGate));
            _recheck = recheck ?? throw new ArgumentNullException(nameof(recheck));
        }

        public AudioInspectionReportStore Store => _store;

        public AudioInspectionEntry Inspect(AssetItem item)
        {
            if (item == null)
            {
                _taskGate.CheckBeforeTask(ModuleType.Audio, null, InspectTaskName);
                return null;
            }
            if (item.ModuleType != ModuleType.Audio) return null;
            FileRecheckResult gate = _taskGate.CheckBeforeTask(ModuleType.Audio, item, InspectTaskName);
            if (gate == null || !gate.IsValid)
            {
                var failed = new AudioInspectionEntry(item.Id, item.FileName, AudioInspectionState.FileCheckFailed,
                    null, "文件状态复检未通过，未执行检测。", item.FileSnapshot);
                _store.Set(failed);
                return failed;
            }
            if (!WavStructureParser.IsSupportedExtension(item.Extension))
            {
                var unsupported = new AudioInspectionEntry(item.Id, item.FileName, AudioInspectionState.UnsupportedFormat,
                    null, $"{item.FormatName} 目前仅支持基础信息读取与格式状态展示，暂不提供 RIFF 结构检测（仅 WAV）。", item.FileSnapshot);
                _store.Set(unsupported);
                _logging.Add(ModuleName, $"「{InspectTaskName}」未执行：「{item.FileName}」{unsupported.Message}", LogResult.Warning);
                return unsupported;
            }

            byte[] bytes;
            AudioRepairStatus read = TryRead(item.FullPath, out bytes);
            if (read != AudioRepairStatus.Ready)
            {
                var failed = new AudioInspectionEntry(item.Id, item.FileName,
                    read == AudioRepairStatus.LimitExceeded ? AudioInspectionState.InspectionFailed : AudioInspectionState.FileCheckFailed,
                    null, "无法读取音频文件或超过 64 MB 上限。", item.FileSnapshot);
                _store.Set(failed);
                _logging.Add(ModuleName, $"「{InspectTaskName}」失败：「{item.FileName}」{failed.Message}", LogResult.Error);
                return failed;
            }

            WavReport report = WavStructureParser.Parse(bytes).Report;
            AudioInspectionState state = report.ErrorCount > 0 ? AudioInspectionState.HasErrors
                : report.WarningCount > 0 ? AudioInspectionState.HasWarnings : AudioInspectionState.Clean;
            var entry = new AudioInspectionEntry(item.Id, item.FileName, state, report, report.Summary, item.FileSnapshot);
            _store.Set(entry);
            LogResult level = state == AudioInspectionState.HasErrors ? LogResult.Error
                : state == AudioInspectionState.HasWarnings ? LogResult.Warning : LogResult.Success;
            _logging.Add(ModuleName,
                $"「{InspectTaskName}」完成：「{item.FileName}」错误 {report.ErrorCount}、警告 {report.WarningCount}。{report.Summary}", level);
            return entry;
        }

        public AudioInspectionEntry RevalidateSelection(AssetItem item)
        {
            if (item == null || item.ModuleType != ModuleType.Audio) return null;
            if (!_store.TryGet(item.Id, out var entry) || !entry.HasReport) return entry;
            if (entry.Snapshot == null || item.FileSnapshot == null || !ReferenceEquals(entry.Snapshot, item.FileSnapshot))
                return _store.Invalidate(item.Id, "文件快照已变化，原检测报告已失效，请重新检测。");
            try
            {
                FileRecheckResult result = _recheck.Recheck(item.FileSnapshot);
                if (result == null || !result.IsValid) return _store.Invalidate(item.Id, "文件状态已变化，原检测报告已失效。");
            }
            catch (Exception ex) { return _store.Invalidate(item.Id, $"复检异常：{ex.Message}，报告已失效。"); }
            return entry;
        }

        public int Prune(IReadOnlyList<AssetItem> items) { return _store.Prune(items); }

        /// <summary>只读预览：不改源文件、不生成最终输出、不写操作日志。</summary>
        public AudioRepairPreview BuildPreview(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds = null)
        {
            return BuildPreviewCore(item, outputPath, selectedRuleIds);
        }

        public AudioRepairResult Execute(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds = null)
        {
            if (item == null)
            {
                _taskGate.CheckBeforeTask(ModuleType.Audio, null, RepairTaskName);
                return Fail(AudioRepairStatus.InvalidRequest, "未选择音频文件。");
            }
            FileRecheckResult gate = _taskGate.CheckBeforeTask(ModuleType.Audio, item, RepairTaskName);
            if (gate == null || !gate.IsValid)
            {
                _logging.Add(ModuleName, $"「{RepairTaskName}」已阻止：「{item.FileName}」文件状态复检未通过。", LogResult.Error);
                return Fail(AudioRepairStatus.FileCheckFailed, "文件状态复检未通过。");
            }

            AudioRepairPreview preview = BuildPreviewCore(item, outputPath, selectedRuleIds);
            if (!preview.CanExecute)
            {
                _logging.Add(ModuleName,
                    $"「{RepairTaskName}」未执行：「{item.FileName}」{StatusText(preview.Status)} · {preview.BlockingReason}", LogResult.Warning);
                return Fail(preview.Status, preview.BlockingReason);
            }

            byte[] output = preview.RepairedBytes;
            string baseline = Sha256(item.FullPath);
            string predictedHash = preview.PredictedOutputSha256;
            string temp = null;
            bool created = false;
            try
            {
                string dir = Path.GetDirectoryName(preview.OutputPath);
                temp = Path.Combine(dir, ".art-wav-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllBytes(temp, output);
                if (Sha256(temp) != predictedHash) throw new IOException("临时文件哈希与预览预测值不一致。");
                if (File.Exists(preview.OutputPath))
                    return Failure(AudioRepairStatus.OutputFileExists, "输出文件已存在，未覆盖任何文件。", preview, temp, false, predictedHash);
                File.Move(temp, preview.OutputPath);
                temp = null;
                created = true;
            }
            catch (Exception ex)
            {
                return Failure(AudioRepairStatus.WriteFailed, $"写入失败：{ex.GetType().Name}: {ex.Message}", preview, temp, false, predictedHash);
            }

            string failure = null;
            AudioRepairStatus failureStatus = AudioRepairStatus.VerificationFailed;
            WavReport after = null;
            bool reinspected = false, equivalent = false;
            try
            {
                if (Sha256(item.FullPath) != baseline)
                {
                    failure = "源文件在修复期间发生变化。";
                    failureStatus = AudioRepairStatus.SourceModified;
                }
                else
                {
                    byte[] written = File.ReadAllBytes(preview.OutputPath);
                    after = WavStructureParser.Parse(written).Report;
                    reinspected = after.ErrorCount == 0 && after.CountOf("wav_riff_size_mismatch") == 0 && after.CountOf("wav_data_size_mismatch") == 0;
                    equivalent = Equivalent(preview.SourcePath, output, written);
                    if (!reinspected) failure = "写后重新检测仍存在结构错误或长度不一致。";
                    else if (!equivalent) failure = "载荷等价校验失败：输出存在非长度字段的字节变化。";
                    else if (Sha256(preview.OutputPath) != predictedHash) failure = "输出哈希与预览预测值不一致。";
                }
            }
            catch (Exception ex) { failure = $"写后验证异常：{ex.GetType().Name}: {ex.Message}"; }

            if (failure != null)
                return Failure(failureStatus, failure, preview, null, created, predictedHash, after, reinspected, equivalent);

            var result = new AudioRepairResult
            {
                Status = AudioRepairStatus.Success,
                OutputPath = preview.OutputPath,
                Rules = preview.PlannedRules,
                BeforeReport = preview.BeforeReport,
                AfterReport = after,
                SourceUnchanged = true,
                OutputReinspectionPassed = true,
                OutputPayloadEquivalent = true,
                Summary = $"修复完成：应用 {preview.PlannedRules.Count} 条长度字段规则，另存新文件；源文件未修改，写后重新检测通过。"
            };
            _logging.Add(ModuleName,
                $"「{RepairTaskName}」成功：「{item.FileName}」→ {result.OutputPath} · {string.Join("；", preview.PlannedRules)}", LogResult.Success);
            return result;
        }

        private AudioRepairPreview BuildPreviewCore(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds)
        {
            var preview = new AudioRepairPreview
            {
                SourcePath = item != null ? item.FullPath : string.Empty,
                OutputPath = string.IsNullOrWhiteSpace(outputPath) ? string.Empty : outputPath.Trim(),
                Status = AudioRepairStatus.InvalidRequest
            };
            if (item == null || item.ModuleType != ModuleType.Audio || item.FileSnapshot == null)
                return Block(preview, AudioRepairStatus.InvalidRequest, "未选择有效音频素材或缺少导入快照。");
            try
            {
                FileRecheckResult quiet = _recheck.Recheck(item.FileSnapshot);
                if (quiet == null || !quiet.IsValid) return Block(preview, AudioRepairStatus.FileCheckFailed, "只读文件状态复检未通过。");
            }
            catch (Exception ex) { return Block(preview, AudioRepairStatus.FileCheckFailed, $"复检异常：{ex.Message}"); }
            if (!WavStructureParser.IsSupportedExtension(item.Extension))
                return Block(preview, AudioRepairStatus.UnsupportedFormat, "仅 WAV 支持 RIFF 结构检测与修复；其他格式保持基础信息读取。");

            byte[] bytes;
            AudioRepairStatus read = TryRead(item.FullPath, out bytes);
            if (read != AudioRepairStatus.Ready)
                return Block(preview, read, read == AudioRepairStatus.LimitExceeded ? "音频文件超过 64 MB 上限。" : "无法读取音频文件。");

            WavInfo before = WavStructureParser.Parse(bytes);
            preview.BeforeReport = before.Report;
            if (before.Report.ErrorCount > 0)
                return Block(preview, AudioRepairStatus.UnrepairableIssues,
                    $"音频存在 {before.Report.ErrorCount} 个结构错误；只在结构自洽时修正长度字段，其余问题只检测不自动修复。");

            bool selectAll = selectedRuleIds == null;
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            if (!selectAll)
            {
                if (selectedRuleIds.Count == 0) return Block(preview, AudioRepairStatus.InvalidRequest, "未选择任何修复规则。");
                for (int i = 0; i < selectedRuleIds.Count; i++) wanted.Add(selectedRuleIds[i]);
            }

            byte[] current = bytes;
            var planned = new List<string>();
            for (int i = 0; i < RuleOrder.Length; i++)
            {
                string rule = RuleOrder[i];
                if (!selectAll && !wanted.Contains(rule)) continue;
                bool targeted = HasAutoRepairableIssue(before.Report, rule);
                byte[] fixedBytes = WavStructureParser.ApplyFix(current, rule);
                if (fixedBytes != null)
                {
                    current = fixedBytes;
                    planned.Add(rule == WavStructureParser.FixDataSizeRuleId ? "修正 data 块长度" : "修正 RIFF 大小字段");
                }
                else if (targeted)
                {
                    return Block(preview, AudioRepairStatus.RuleFailed, $"规则 {rule} 前提校验失败，已阻止。");
                }
            }
            preview.PlannedRules = planned;
            if (planned.Count == 0) return Block(preview, AudioRepairStatus.NoChanges, "所选规则均无可修复的问题，未生成任何输出文件。");

            WavReport predicted = WavStructureParser.Parse(current).Report;
            preview.PredictedAfterReport = predicted;
            if (predicted.ErrorCount > 0) return Block(preview, AudioRepairStatus.UnrepairableIssues, "预测输出仍存在结构错误，已阻止执行。");

            if (!ValidateOutputPath(item.FullPath, preview.OutputPath, out string normalized, out AudioRepairStatus pathStatus, out string pathError))
            {
                preview.OutputPath = normalized;
                return Block(preview, pathStatus, pathError);
            }
            preview.OutputPath = normalized;
            preview.RepairedBytes = current;
            preview.PredictedOutputLength = current.Length;
            preview.PredictedOutputSha256 = Sha256(current);
            preview.Status = AudioRepairStatus.Ready;
            return preview;
        }

        private static bool HasAutoRepairableIssue(WavReport report, string ruleId)
        {
            for (int i = 0; i < report.Issues.Count; i++)
                if (report.Issues[i].AutoRepairable && report.Issues[i].RuleId == ruleId) return true;
            return false;
        }

        private static bool ValidateOutputPath(string source, string raw, out string normalized,
            out AudioRepairStatus status, out string error)
        {
            normalized = string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim();
            status = AudioRepairStatus.OutputPathInvalid;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(raw)) { error = "输出路径为空，请先选择输出路径。"; return false; }
            try { normalized = Path.GetFullPath(raw.Trim()); }
            catch (Exception ex) { error = $"输出路径非法：{ex.Message}"; return false; }
            if (Directory.Exists(normalized)) { error = "输出路径是目录。"; return false; }
            if (!PathRealPathHelper.ValidateFileName(Path.GetFileName(normalized), out string nameError))
            { error = $"输出文件名非法：{nameError}"; return false; }
            if (!string.Equals(Path.GetExtension(normalized), ".wav", StringComparison.OrdinalIgnoreCase))
            { error = "输出扩展名必须为 .wav。"; return false; }
            if (PathRealPathHelper.AreSamePath(normalized, source)) { error = "输出不能与源文件相同。"; return false; }
            string parent = Path.GetDirectoryName(normalized);
            string sourceDir = Path.GetDirectoryName(source);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) { error = "输出目录不存在。"; return false; }
            if (!string.IsNullOrEmpty(sourceDir) && PathRealPathHelper.IsSameOrInsideDirectory(parent, sourceDir))
            { error = "输出不能位于源文件所在目录或其子目录。"; return false; }
            if (File.Exists(normalized)) { status = AudioRepairStatus.OutputFileExists; error = "输出文件已存在，禁止覆盖。"; return false; }
            return true;
        }

        /// <summary>只允许 RIFF 大小字段 [4,8) 与 data 长度字段变化，其余字节（音频样本）完全一致。</summary>
        private static bool Equivalent(string sourcePath, byte[] expected, byte[] written)
        {
            if (expected == null || written == null || expected.Length != written.Length) return false;
            byte[] source = File.ReadAllBytes(sourcePath);
            if (source.Length != written.Length) return false;
            WavInfo info = WavStructureParser.Parse(source);
            for (int i = 0; i < written.Length; i++)
            {
                if (expected[i] != written[i]) return false;
                if (source[i] == written[i]) continue;
                bool riffSizeField = i >= 4 && i < 8;
                bool dataSizeField = info.DataHeaderOffset >= 0 && i >= info.DataHeaderOffset + 4 && i < info.DataHeaderOffset + 8;
                if (!riffSizeField && !dataSizeField) return false;
            }
            return true;
        }

        private AudioRepairResult Failure(AudioRepairStatus status, string reason, AudioRepairPreview preview,
            string temp, bool created, string predictedHash, WavReport after = null,
            bool reinspected = false, bool equivalent = false)
        {
            bool attempted = false, succeeded = true;
            var residual = new List<string>();
            if (temp != null && File.Exists(temp))
            {
                attempted = true;
                try { File.Delete(temp); } catch { succeeded = false; residual.Add(temp); }
            }
            if (created && preview != null && File.Exists(preview.OutputPath))
            {
                attempted = true;
                try
                {
                    if (Sha256(preview.OutputPath) == predictedHash) File.Delete(preview.OutputPath);
                    else { succeeded = false; residual.Add(preview.OutputPath); }
                }
                catch { succeeded = false; residual.Add(preview.OutputPath); }
            }
            _logging.Add(ModuleName, $"「{RepairTaskName}」失败：{reason}" +
                (residual.Count > 0 ? $" · 残留：{string.Join(", ", residual)}" : string.Empty), LogResult.Error);
            return new AudioRepairResult
            {
                Status = status,
                OutputPath = preview != null ? preview.OutputPath : string.Empty,
                FailureReason = reason,
                Summary = $"修复未完成：{reason}",
                Rules = preview != null ? preview.PlannedRules : Array.Empty<string>(),
                BeforeReport = preview != null ? preview.BeforeReport : null,
                AfterReport = after,
                OutputReinspectionPassed = reinspected,
                OutputPayloadEquivalent = equivalent,
                CleanupAttempted = attempted,
                CleanupSucceeded = succeeded,
                ResidualPaths = residual
            };
        }

        private static AudioRepairResult Fail(AudioRepairStatus status, string reason)
        {
            return new AudioRepairResult { Status = status, FailureReason = reason, Summary = $"修复未执行：{reason}" };
        }

        private static AudioRepairPreview Block(AudioRepairPreview preview, AudioRepairStatus status, string reason)
        {
            preview.Status = status;
            preview.BlockingReason = reason;
            preview.RepairedBytes = null;
            return preview;
        }

        public static string StatusText(AudioRepairStatus status)
        {
            switch (status)
            {
                case AudioRepairStatus.Ready: return "预览就绪，可执行修复";
                case AudioRepairStatus.Success: return "修复成功";
                case AudioRepairStatus.NoChanges: return "无可修复变化";
                case AudioRepairStatus.InvalidRequest: return "请求无效";
                case AudioRepairStatus.FileCheckFailed: return "文件状态复检未通过";
                case AudioRepairStatus.UnsupportedFormat: return "不支持的格式";
                case AudioRepairStatus.ReadFailed: return "读取失败";
                case AudioRepairStatus.UnrepairableIssues: return "存在无法自动修复的结构问题";
                case AudioRepairStatus.RuleFailed: return "规则前提不满足";
                case AudioRepairStatus.OutputPathInvalid: return "输出路径非法";
                case AudioRepairStatus.OutputFileExists: return "输出文件已存在";
                case AudioRepairStatus.WriteFailed: return "写入失败";
                case AudioRepairStatus.VerificationFailed: return "写后验证失败";
                case AudioRepairStatus.SourceModified: return "源文件被修改";
                case AudioRepairStatus.LimitExceeded: return "超出大小上限";
                default: return "未知错误";
            }
        }

        private static AudioRepairStatus TryRead(string path, out byte[] bytes)
        {
            bytes = null;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0) return AudioRepairStatus.ReadFailed;
                if (info.Length > WavStructureParser.MaxFileBytes) return AudioRepairStatus.LimitExceeded;
                bytes = File.ReadAllBytes(path);
                return AudioRepairStatus.Ready;
            }
            catch (Exception) { return AudioRepairStatus.ReadFailed; }
        }

        public static string Sha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant();
        }

        public static string Sha256(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
