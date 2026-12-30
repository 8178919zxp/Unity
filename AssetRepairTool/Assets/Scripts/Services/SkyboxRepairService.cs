using System;
using System.Collections.Generic;
using System.IO;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Images;
using AssetRepairTool.Import;
using AssetRepairTool.Logging;
using AssetRepairTool.Model;
using AssetRepairTool.Recheck;
using AssetRepairTool.Skybox;

namespace AssetRepairTool.Services
{
    public enum SkyboxRepairStatus
    {
        Ready, Success, InvalidRequest, FileCheckFailed, UnrepairableIssues, RuleFailed,
        OutputPathInvalid, OutputFileExists, WriteFailed, VerificationFailed, SourceModified, LimitExceeded
    }

    public sealed class SkyboxRepairPreview
    {
        public string OutputDirectory { get; set; } = string.Empty;
        public SkyboxRepairStatus Status { get; set; }
        public bool CanExecute => Status == SkyboxRepairStatus.Ready;
        public string BlockingReason { get; set; } = string.Empty;
        public SkyboxReport BeforeReport { get; set; }
        public IReadOnlyList<string> PlannedRules { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> OutputFiles { get; set; } = Array.Empty<string>();
        public long PredictedTotalBytes { get; set; }
        internal Dictionary<string, byte[]> Outputs { get; set; }
        internal Dictionary<string, string> OutputHashes { get; set; }
    }

    public sealed class SkyboxRepairResult
    {
        public SkyboxRepairStatus Status { get; set; }
        public bool Success => Status == SkyboxRepairStatus.Success;
        public string OutputDirectory { get; set; } = string.Empty;
        public IReadOnlyList<string> OutputFiles { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> Rules { get; set; } = Array.Empty<string>();
        public SkyboxReport BeforeReport { get; set; }
        public string FailureReason { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public bool SourceUnchanged { get; set; }
        public bool OutputReinspectionPassed { get; set; }
        public bool OutputPayloadEquivalent { get; set; }
        public bool CleanupAttempted { get; set; }
        public bool CleanupSucceeded { get; set; }
        public IReadOnlyList<string> ResidualPaths { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// 天空盒模块最小可用服务：六面只读检查 + 标准化另存（统一 px/nx/py/ny/pz/nz 命名、
    /// 顺带应用图片模块已验证的安全结构规则）+ 写后重新检测 + 源文件保护 + 失败清理。
    /// 复用统一门禁、复检、日志、路径工具与图片规则注册表；不解码像素、不缩放、不重编码。
    /// </summary>
    public sealed class SkyboxRepairService
    {
        public const string InspectTaskName = "检测天空盒";
        public const string RepairTaskName = "修复天空盒";
        private const string ModuleName = "天空盒处理";

        private readonly LoggingService _logging;
        private readonly AssetTaskGate _taskGate;
        private readonly IFileRecheckService _recheck;
        private readonly ImageRepairRuleRegistry _rules;

        public SkyboxRepairService(LoggingService logging, AssetTaskGate taskGate,
            IFileRecheckService recheck, ImageRepairRuleRegistry rules)
        {
            _logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _taskGate = taskGate ?? throw new ArgumentNullException(nameof(taskGate));
            _recheck = recheck ?? throw new ArgumentNullException(nameof(recheck));
            _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        }

        /// <summary>六面检查：先经统一门禁复检，再执行只读检查并写操作日志。</summary>
        public SkyboxReport Inspect(IReadOnlyList<AssetItem> items)
        {
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i] == null) continue;
                    FileRecheckResult gate = _taskGate.CheckBeforeTask(ModuleType.Skybox, items[i], InspectTaskName);
                    if (gate == null || !gate.IsValid)
                    {
                        var failed = new List<SkyboxIssue>
                        {
                            new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_file_check_failed",
                                $"「{items[i].FileName}」文件状态复检未通过，未执行检测。", "文件列表")
                        };
                        var report = new SkyboxReport(failed, Array.Empty<SkyboxFace>());
                        _logging.Add(ModuleName, $"「{InspectTaskName}」失败：{failed[0].Message}", LogResult.Error);
                        return report;
                    }
                }
            }
            SkyboxReport result = SkyboxInspector.Inspect(items);
            LogResult level = result.ErrorCount > 0 ? LogResult.Error
                : result.WarningCount > 0 ? LogResult.Warning : LogResult.Success;
            _logging.Add(ModuleName,
                $"「{InspectTaskName}」完成：{items?.Count ?? 0} 个文件 · 错误 {result.ErrorCount}、警告 {result.WarningCount}。{result.Summary}", level);
            return result;
        }

        /// <summary>只读预览：不改源文件、不生成最终输出、不写操作日志。</summary>
        public SkyboxRepairPreview BuildPreview(IReadOnlyList<AssetItem> items, string outputDirectory)
        {
            return BuildPreviewCore(items, outputDirectory);
        }

        public SkyboxRepairResult Execute(IReadOnlyList<AssetItem> items, string outputDirectory)
        {
            if (items == null || items.Count == 0)
            {
                _taskGate.CheckBeforeTask(ModuleType.Skybox, null, RepairTaskName);
                return Fail(SkyboxRepairStatus.InvalidRequest, "未导入天空盒贴图。");
            }
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] == null) continue;
                FileRecheckResult gate = _taskGate.CheckBeforeTask(ModuleType.Skybox, items[i], RepairTaskName);
                if (gate == null || !gate.IsValid)
                {
                    _logging.Add(ModuleName, $"「{RepairTaskName}」已阻止：「{items[i].FileName}」文件状态复检未通过。", LogResult.Error);
                    return Fail(SkyboxRepairStatus.FileCheckFailed, "文件状态复检未通过。");
                }
            }

            // 与图片/音频模块一致：重建一份可信的新预览，直接使用其内存结果，不重复应用规则。
            SkyboxRepairPreview preview = BuildPreviewCore(items, outputDirectory);
            if (!preview.CanExecute)
            {
                _logging.Add(ModuleName, $"「{RepairTaskName}」未执行：{StatusText(preview.Status)} · {preview.BlockingReason}", LogResult.Warning);
                return Fail(preview.Status, preview.BlockingReason);
            }

            var baselines = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < preview.BeforeReport.Faces.Count; i++)
                baselines[preview.BeforeReport.Faces[i].Key] = ImageRepairService.ComputeSha256(preview.BeforeReport.Faces[i].Item.FullPath);

            var created = new List<string>();
            var temps = new List<string>();
            try
            {
                for (int i = 0; i < preview.BeforeReport.Faces.Count; i++)
                {
                    SkyboxFace face = preview.BeforeReport.Faces[i];
                    byte[] bytes = preview.Outputs[face.Key];
                    string target = Path.Combine(preview.OutputDirectory, face.OutputFileName);
                    string temp = Path.Combine(preview.OutputDirectory, ".art-sky-" + Guid.NewGuid().ToString("N") + ".tmp");
                    File.WriteAllBytes(temp, bytes);
                    temps.Add(temp);
                    if (ImageRepairService.ComputeSha256(temp) != preview.OutputHashes[face.Key])
                        throw new IOException("临时文件哈希与预览预测值不一致。");
                    if (File.Exists(target))
                        return Failure(SkyboxRepairStatus.OutputFileExists,
                            $"输出文件已存在，未覆盖任何文件：{target}", preview, temps, created);
                    File.Move(temp, target);
                    temps.Remove(temp);
                    created.Add(target);
                }
            }
            catch (Exception ex)
            {
                return Failure(SkyboxRepairStatus.WriteFailed,
                    $"写入失败：{ex.GetType().Name}: {ex.Message}", preview, temps, created);
            }

            string failure = null;
            SkyboxRepairStatus failureStatus = SkyboxRepairStatus.VerificationFailed;
            bool reinspected = true, equivalent = true;
            try
            {
                for (int i = 0; i < preview.BeforeReport.Faces.Count; i++)
                {
                    SkyboxFace face = preview.BeforeReport.Faces[i];
                    if (ImageRepairService.ComputeSha256(face.Item.FullPath) != baselines[face.Key])
                    {
                        failure = $"源文件在修复期间发生变化：{face.Item.FileName}";
                        failureStatus = SkyboxRepairStatus.SourceModified;
                        break;
                    }
                    string target = Path.Combine(preview.OutputDirectory, face.OutputFileName);
                    byte[] written = File.ReadAllBytes(target);
                    byte[] expected = preview.Outputs[face.Key];
                    if (!SameBytes(expected, written)) { failure = $"输出内容与预览预测值不一致：{face.OutputFileName}"; break; }
                    ImageInspectionReport after = ImageStructureParser.Parse(written, face.FormatId).Report;
                    if (after.ErrorCount > 0) { reinspected = false; failure = $"写后重新检测仍存在结构错误：{face.OutputFileName}"; break; }
                    ImageHeaderResult header = ImageHeaderReader.Read(target, face.Extension);
                    if (!header.Success || header.Width != face.Width || header.Height != face.Height)
                    { failure = $"写后尺寸校验失败：{face.OutputFileName}"; break; }
                    byte[] source = File.ReadAllBytes(face.Item.FullPath);
                    if (!VerifyFaceEquivalence(source, written, face.FormatId))
                    { equivalent = false; failure = $"载荷等价校验失败：{face.OutputFileName} 存在非预期字节变化。"; break; }
                }
            }
            catch (Exception ex) { failure = $"写后验证异常：{ex.GetType().Name}: {ex.Message}"; }

            if (failure != null)
                return Failure(failureStatus, failure, preview, temps, created, reinspected, equivalent);

            var result = new SkyboxRepairResult
            {
                Status = SkyboxRepairStatus.Success,
                OutputDirectory = preview.OutputDirectory,
                OutputFiles = preview.OutputFiles,
                Rules = preview.PlannedRules,
                BeforeReport = preview.BeforeReport,
                SourceUnchanged = true,
                OutputReinspectionPassed = true,
                OutputPayloadEquivalent = true,
                Summary = $"标准化另存完成：输出 6 张 {string.Join("、", preview.OutputFiles)} 到新目录；"
                    + (preview.PlannedRules.Count > 0 ? $"同时应用 {preview.PlannedRules.Count} 条安全结构规则；" : "未改动任何图片内容；")
                    + "源文件未修改，写后重新检测通过。"
            };
            _logging.Add(ModuleName,
                $"「{RepairTaskName}」成功：{result.OutputDirectory} · {string.Join("；", preview.PlannedRules)}", LogResult.Success);
            return result;
        }

        private SkyboxRepairPreview BuildPreviewCore(IReadOnlyList<AssetItem> items, string outputDirectory)
        {
            var preview = new SkyboxRepairPreview
            {
                OutputDirectory = string.IsNullOrWhiteSpace(outputDirectory) ? string.Empty : outputDirectory.Trim(),
                Status = SkyboxRepairStatus.InvalidRequest
            };
            if (items == null || items.Count == 0)
                return Block(preview, SkyboxRepairStatus.InvalidRequest, "请先导入六面天空盒贴图。");
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] == null || items[i].FileSnapshot == null)
                    return Block(preview, SkyboxRepairStatus.InvalidRequest, "素材缺少导入快照。");
                try
                {
                    FileRecheckResult quiet = _recheck.Recheck(items[i].FileSnapshot);
                    if (quiet == null || !quiet.IsValid)
                        return Block(preview, SkyboxRepairStatus.FileCheckFailed, $"只读文件状态复检未通过：{items[i].FileName}");
                }
                catch (Exception ex) { return Block(preview, SkyboxRepairStatus.FileCheckFailed, $"复检异常：{ex.Message}"); }
            }

            SkyboxReport report = SkyboxInspector.Inspect(items);
            preview.BeforeReport = report;
            if (report.CountOf("skybox_face_size_limit") > 0)
                return Block(preview, SkyboxRepairStatus.LimitExceeded,
                    "有贴图超过单面 64 MB 上限；不读取超大文件内容，也不生成输出。");
            if (report.ErrorCount > 0)
                return Block(preview, SkyboxRepairStatus.UnrepairableIssues,
                    $"六面检查发现 {report.ErrorCount} 个错误；仅在六面数量、格式、尺寸与结构自洽时执行标准化另存，其余问题只检测不自动修复。");
            if (!report.IsReady)
                return Block(preview, SkyboxRepairStatus.UnrepairableIssues, "六面集合不完整。");

            if (!ValidateOutputDirectory(items, preview.OutputDirectory, out string normalized,
                out SkyboxRepairStatus pathStatus, out string pathError))
            {
                preview.OutputDirectory = normalized;
                return Block(preview, pathStatus, pathError);
            }
            preview.OutputDirectory = normalized;

            var outputs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            var planned = new List<string>();
            var fileNames = new List<string>();
            long total = 0;
            for (int i = 0; i < report.Faces.Count; i++)
            {
                SkyboxFace face = report.Faces[i];
                byte[] source;
                try
                {
                    var info = new FileInfo(face.Item.FullPath);
                    if (!info.Exists || info.Length <= 0)
                        return Block(preview, SkyboxRepairStatus.FileCheckFailed, $"无法读取贴图：{face.Item.FileName}");
                    if (info.Length > SkyboxInspector.MaxFaceBytes)
                        return Block(preview, SkyboxRepairStatus.LimitExceeded, $"贴图超过单面 64 MB 上限：{face.Item.FileName}");
                    source = File.ReadAllBytes(face.Item.FullPath);
                }
                catch (Exception ex)
                {
                    return Block(preview, SkyboxRepairStatus.FileCheckFailed,
                        $"无法读取贴图：{face.Item.FileName} · {ex.GetType().Name}: {ex.Message}");
                }

                byte[] current = source;
                IReadOnlyList<IImageRepairRule> rules = _rules.GetRules(face.FormatId);
                for (int r = 0; r < rules.Count; r++)
                {
                    IImageRepairRule rule = rules[r];
                    ImageRepairRuleResult applied = rule.Apply(new ImageRepairContext(current, face.FormatId));
                    if (applied.HasChanges)
                    {
                        current = applied.OutputBytes;
                        planned.Add($"{face.Key}.{face.Extension.TrimStart('.')} · {rule.DisplayName}");
                    }
                }
                ImageInspectionReport predicted = ImageStructureParser.Parse(current, face.FormatId).Report;
                if (predicted.ErrorCount > 0)
                    return Block(preview, SkyboxRepairStatus.RuleFailed, $"预测输出仍存在结构错误：{face.Item.FileName}");
                if (!VerifyFaceEquivalence(source, current, face.FormatId))
                    return Block(preview, SkyboxRepairStatus.RuleFailed, $"规则产生了非预期字节变化：{face.Item.FileName}");

                outputs[face.Key] = current;
                hashes[face.Key] = ImageRepairService.ComputeSha256(current);
                fileNames.Add(face.OutputFileName);
                total += current.Length;
            }
            preview.Outputs = outputs;
            preview.OutputHashes = hashes;
            preview.PlannedRules = planned;
            preview.OutputFiles = fileNames;
            preview.PredictedTotalBytes = total;
            if (!ValidateNoExistingOutputs(preview, out string existsError))
                return Block(preview, SkyboxRepairStatus.OutputFileExists, existsError);
            preview.Status = SkyboxRepairStatus.Ready;
            return preview;
        }

        private static bool ValidateOutputDirectory(IReadOnlyList<AssetItem> items, string raw,
            out string normalized, out SkyboxRepairStatus status, out string error)
        {
            normalized = string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim();
            status = SkyboxRepairStatus.OutputPathInvalid;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(raw)) { error = "输出目录为空，请先选择输出目录。"; return false; }
            try { normalized = Path.GetFullPath(raw.Trim()); }
            catch (Exception ex) { error = $"输出目录非法：{ex.Message}"; return false; }
            if (!Directory.Exists(normalized)) { error = "输出目录不存在，请先选择已存在的目录。"; return false; }
            for (int i = 0; i < items.Count; i++)
            {
                string sourceDir = Path.GetDirectoryName(items[i].FullPath);
                if (!string.IsNullOrEmpty(sourceDir) && PathRealPathHelper.IsSameOrInsideDirectory(normalized, sourceDir))
                { error = "输出目录不能与任一源贴图目录相同，也不能是其子目录。"; return false; }
            }
            return true;
        }

        private static bool ValidateNoExistingOutputs(SkyboxRepairPreview preview, out string error)
        {
            error = string.Empty;
            for (int i = 0; i < preview.OutputFiles.Count; i++)
            {
                string path = Path.Combine(preview.OutputDirectory, preview.OutputFiles[i]);
                if (File.Exists(path)) { error = $"输出文件已存在，禁止覆盖：{path}"; return false; }
            }
            return true;
        }

        /// <summary> PNG/JPEG 输出必须是源的严格前缀；BMP 只允许 bfSize 4 字节不同；其余必须逐字节相同。</summary>
        private static bool VerifyFaceEquivalence(byte[] source, byte[] output, string formatId)
        {
            if (source == null || output == null) return false;
            if (formatId == "png" || formatId == "jpeg")
            {
                if (output.Length > source.Length) return false;
                for (int i = 0; i < output.Length; i++) if (source[i] != output[i]) return false;
                return true;
            }
            if (formatId == "bmp")
            {
                if (source.Length != output.Length) return false;
                for (int i = 0; i < output.Length; i++)
                {
                    if (source[i] == output[i]) continue;
                    if (i < 2 || i >= 6) return false;
                }
                return true;
            }
            return SameBytes(source, output);
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private SkyboxRepairResult Failure(SkyboxRepairStatus status, string reason, SkyboxRepairPreview preview,
            List<string> temps, List<string> created, bool reinspected = false, bool equivalent = false)
        {
            bool attempted = false, succeeded = true;
            var residual = new List<string>();
            for (int i = 0; i < temps.Count; i++)
            {
                if (!File.Exists(temps[i])) continue;
                attempted = true;
                try { File.Delete(temps[i]); } catch { succeeded = false; residual.Add(temps[i]); }
            }
            for (int i = 0; i < created.Count; i++)
            {
                string path = created[i];
                if (!File.Exists(path)) continue;
                attempted = true;
                string name = Path.GetFileName(path);
                string expected = preview.OutputHashes != null && name != null
                    ? FindHashByFileName(preview, name) : null;
                try
                {
                    if (expected != null && ImageRepairService.ComputeSha256(path) == expected) File.Delete(path);
                    else { succeeded = false; residual.Add(path); }
                }
                catch { succeeded = false; residual.Add(path); }
            }
            _logging.Add(ModuleName, $"「{RepairTaskName}」失败：{reason}"
                + (residual.Count > 0 ? $" · 残留：{string.Join(", ", residual)}" : string.Empty), LogResult.Error);
            return new SkyboxRepairResult
            {
                Status = status,
                OutputDirectory = preview != null ? preview.OutputDirectory : string.Empty,
                FailureReason = reason,
                Summary = $"修复未完成：{reason}",
                Rules = preview != null ? preview.PlannedRules : Array.Empty<string>(),
                BeforeReport = preview != null ? preview.BeforeReport : null,
                OutputReinspectionPassed = reinspected,
                OutputPayloadEquivalent = equivalent,
                CleanupAttempted = attempted,
                CleanupSucceeded = succeeded,
                ResidualPaths = residual
            };
        }

        private static string FindHashByFileName(SkyboxRepairPreview preview, string fileName)
        {
            for (int i = 0; i < preview.BeforeReport.Faces.Count; i++)
            {
                SkyboxFace face = preview.BeforeReport.Faces[i];
                if (string.Equals(face.OutputFileName, fileName, StringComparison.OrdinalIgnoreCase)
                    && preview.OutputHashes.TryGetValue(face.Key, out string hash)) return hash;
            }
            return null;
        }

        private static SkyboxRepairResult Fail(SkyboxRepairStatus status, string reason)
        {
            return new SkyboxRepairResult { Status = status, FailureReason = reason, Summary = $"修复未执行：{reason}" };
        }

        private static SkyboxRepairPreview Block(SkyboxRepairPreview preview, SkyboxRepairStatus status, string reason)
        {
            preview.Status = status;
            preview.BlockingReason = reason;
            preview.Outputs = null;
            preview.OutputHashes = null;
            return preview;
        }

        public static string StatusText(SkyboxRepairStatus status)
        {
            switch (status)
            {
                case SkyboxRepairStatus.Ready: return "预览就绪，可执行标准化另存";
                case SkyboxRepairStatus.Success: return "标准化另存成功";
                case SkyboxRepairStatus.InvalidRequest: return "请求无效";
                case SkyboxRepairStatus.FileCheckFailed: return "文件状态复检未通过";
                case SkyboxRepairStatus.UnrepairableIssues: return "六面检查存在无法自动修复的问题";
                case SkyboxRepairStatus.RuleFailed: return "规则前提或预测校验失败";
                case SkyboxRepairStatus.OutputPathInvalid: return "输出目录非法";
                case SkyboxRepairStatus.OutputFileExists: return "输出文件已存在";
                case SkyboxRepairStatus.WriteFailed: return "写入失败";
                case SkyboxRepairStatus.VerificationFailed: return "写后验证失败";
                case SkyboxRepairStatus.SourceModified: return "源文件被修改";
                case SkyboxRepairStatus.LimitExceeded: return "超出大小上限";
                default: return "未知错误";
            }
        }
    }
}
