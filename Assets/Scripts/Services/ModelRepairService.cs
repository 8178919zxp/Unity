using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Model;
using AssetRepairTool.Recheck;

namespace AssetRepairTool.Services
{
    /// <summary>
    /// 3D 模型自动修复服务（同步执行、纯内存规则 + 现有写入器）：
    /// - 预览：静默只读复检 → 读取/检测源模型 → 按规则注册表在内存中应用修复规则 → 输出路径/写入器兼容性预检，
    ///   不写任何文件、不写操作日志；
    /// - 执行：统一门禁复检并写日志 → 重新构建预览 → 通过 ModelCodecRegistry.Write 另存新文件（默认不覆盖）
    ///   → 重新读取/重新检测 → 数据一致性/报告差异/源文件指纹校验 → 失败清理本次输出；
    /// - 绝不写源 OBJ/源 MTL；不支持除 OBJ 修复规则注册表已注册格式以外的格式；不实现 UI。
    /// </summary>
    public sealed class ModelRepairService
    {
        /// <summary>操作日志与统一门禁使用的任务名称。</summary>
        public const string TaskName = "修复模型";

        private const string ModuleName = "3D 模型";

        private static readonly HashSet<string> AllowedReportNormalizationInfoCodes =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "materials_without_mtllib",
                "mtllib_without_materials",
                "mtl_not_parsed"
            };

        private readonly LoggingService _logging;
        private readonly AssetTaskGate _taskGate;
        private readonly IFileRecheckService _recheck;
        private readonly ModelCodecRegistry _codecRegistry;
        private readonly ModelRepairRuleRegistry _ruleRegistry;

        public ModelRepairService(
            LoggingService logging,
            AssetTaskGate taskGate,
            IFileRecheckService recheck,
            ModelCodecRegistry codecRegistry,
            ModelRepairRuleRegistry ruleRegistry)
        {
            _logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _taskGate = taskGate ?? throw new ArgumentNullException(nameof(taskGate));
            _recheck = recheck ?? throw new ArgumentNullException(nameof(recheck));
            _codecRegistry = codecRegistry ?? throw new ArgumentNullException(nameof(codecRegistry));
            _ruleRegistry = ruleRegistry ?? throw new ArgumentNullException(nameof(ruleRegistry));
        }

        /// <summary>
        /// 生成修复前预览（只读，不写输出文件、不写操作日志）。
        /// selectedRuleIds 为 null 时使用该格式注册表中的全部规则（默认固定顺序）；空集合视为非法请求。
        /// </summary>
        public ModelRepairPreview BuildPreview(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds = null)
        {
            return BuildPreviewCore(item, outputPath, selectedRuleIds, recheckFile: true);
        }

        /// <summary>执行一次完整修复（同步）：门禁复检 → 预览 → 写入新文件 → 重新读取/检测校验 → 失败清理。</summary>
        public ModelRepairResult Execute(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds = null)
        {
            return Execute(item, outputPath, selectedRuleIds, DateTime.Now);
        }

        /// <summary>供测试指定修复时间的重载。</summary>
        public ModelRepairResult Execute(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds, DateTime repairedAt)
        {
            if (item == null)
            {
                _taskGate.CheckBeforeTask(ModuleType.Model3D, null, TaskName);
                return CreateResult(
                    ModelRepairStatus.InvalidRequest,
                    false,
                    null,
                    NormalizeOutputForDisplay(outputPath),
                    string.Empty,
                    repairedAt,
                    null,
                    0,
                    null,
                    null,
                    false,
                    true,
                    false,
                    true,
                    "未选择素材文件，请先在列表中选择一条记录后再执行修复。",
                    string.Empty);
            }

            if (item.ModuleType != ModuleType.Model3D)
            {
                _logging.Add(ModuleName, $"「{TaskName}」未执行：「{item.FileName}」不属于 3D 模型模块。", LogResult.Warning);
                return CreateResult(
                    ModelRepairStatus.InvalidRequest,
                    false,
                    item,
                    NormalizeOutputForDisplay(outputPath),
                    string.Empty,
                    repairedAt,
                    null,
                    0,
                    null,
                    null,
                    false,
                    true,
                    false,
                    true,
                    "所选素材不属于 3D 模型模块，无法执行 OBJ 修复。",
                    string.Empty);
            }

            // 1. 统一任务前文件状态复检（只读，写日志）。
            FileRecheckResult recheck = _taskGate.CheckBeforeTask(ModuleType.Model3D, item, TaskName);
            if (recheck == null || !recheck.IsValid)
            {
                string reason = recheck != null && !string.IsNullOrWhiteSpace(recheck.Message)
                    ? recheck.Message
                    : "文件状态复检未通过，未执行修复。";
                return CreateResult(
                    ModelRepairStatus.FileCheckFailed,
                    false,
                    item,
                    NormalizeOutputForDisplay(outputPath),
                    string.Empty,
                    repairedAt,
                    null,
                    0,
                    null,
                    null,
                    false,
                    true,
                    false,
                    true,
                    reason,
                    string.Empty);
            }

            // 2. 重新构建预览（不重复复检；保证规则/输出路径/文档全部有效）。
            ModelRepairPreview preview = BuildPreviewCore(item, outputPath, selectedRuleIds, recheckFile: false);
            if (!preview.CanExecute)
            {
                string reason = string.IsNullOrWhiteSpace(preview.BlockingReason) ? "修复无法执行。" : preview.BlockingReason;
                LogResult logResult = preview.Status == ModelRepairStatus.NoChanges ||
                                      preview.Status == ModelRepairStatus.InvalidRequest ||
                                      preview.Status == ModelRepairStatus.UnsupportedFormat
                    ? LogResult.Warning
                    : LogResult.Error;
                _logging.Add(ModuleName, $"「{TaskName}」未执行：「{item.FileName}」{reason}", logResult);
                return CreateResult(
                    preview.Status,
                    false,
                    item,
                    preview.OutputPath,
                    string.Empty,
                    repairedAt,
                    preview.PlannedRules,
                    preview.TotalRemovedCount,
                    preview.BeforeReport,
                    null,
                    false,
                    true,
                    false,
                    true,
                    reason,
                    string.Empty);
            }

            string outputFull = preview.OutputPath;
            string mtlOutput = preview.MaterialLibraryOutputPath;

            // 3. 记录源文件及源 MTL 内容指纹（用于修复后验证源文件未被修改）。
            Dictionary<string, string> protectedHashes = CaptureProtectedHashes(item.FullPath, preview.SourceDocument, out string hashError);
            if (!string.IsNullOrEmpty(hashError) || protectedHashes.Count == 0)
            {
                string hashReason = string.IsNullOrEmpty(hashError) ? "无法读取源文件内容指纹。" : hashError;
                string message = $"无法记录源文件状态指纹，已阻止修复：{hashReason}";
                _logging.Add(ModuleName, $"「{TaskName}」已阻止：「{item.FileName}」{message}", LogResult.Error);
                return CreateResult(
                    ModelRepairStatus.FileCheckFailed,
                    false,
                    item,
                    outputFull,
                    string.Empty,
                    repairedAt,
                    preview.PlannedRules,
                    preview.TotalRemovedCount,
                    preview.BeforeReport,
                    null,
                    false,
                    true,
                    false,
                    true,
                    message,
                    string.Empty);
            }

            // 4. 通过现有编解码器注册表写入新文件（默认不覆盖）。
            ModelWriteResult writeResult;
            try
            {
                writeResult = _codecRegistry.Write(preview.RepairedDocument, outputFull, ModelWriteOptions.Default);
            }
            catch (Exception ex)
            {
                writeResult = ModelWriteResult.Failed(
                    ModelErrorCode.UnexpectedError,
                    $"写入模型时发生异常：{ex.GetType().Name}: {ex.Message}");
            }

            if (writeResult == null || !writeResult.Success)
            {
                ModelRepairStatus status = MapWriteFailure(writeResult);
                string reason = writeResult != null && !string.IsNullOrWhiteSpace(writeResult.Message)
                    ? writeResult.Message
                    : "写入器未返回结果。";
                bool sourceUnchanged = ProtectedFilesUnchanged(protectedHashes, out string changedPath);
                if (!sourceUnchanged)
                {
                    status = ModelRepairStatus.SourceModified;
                    reason = $"写入失败且检测到源文件发生变化（{changedPath}）：{reason}";
                }

                string failureReason = $"写入输出文件失败：{reason}";
                _logging.Add(ModuleName, $"「{TaskName}」失败：「{item.FileName}」{failureReason}", LogResult.Error);
                return CreateResult(
                    status,
                    false,
                    item,
                    outputFull,
                    string.Empty,
                    repairedAt,
                    preview.PlannedRules,
                    preview.TotalRemovedCount,
                    preview.BeforeReport,
                    null,
                    true,
                    sourceUnchanged,
                    false,
                    true,
                    failureReason,
                    string.Empty);
            }

            string writtenOutput = string.IsNullOrWhiteSpace(writeResult.OutputPath) ? outputFull : writeResult.OutputPath;

            // 5. 修复后重新读取、重新检测、数据一致性、报告差异校验。
            ModelReadResult afterRead = null;
            ModelInspectionReport afterReport = null;
            string verifyFailure = null;
            try
            {
                afterRead = _codecRegistry.Read(writtenOutput);
                if (afterRead == null || !afterRead.Success || afterRead.Document == null)
                {
                    verifyFailure = "修复后重新读取失败："
                        + (afterRead != null && !string.IsNullOrWhiteSpace(afterRead.Message)
                            ? afterRead.Message
                            : "读取器未返回有效文档。");
                }
                else
                {
                    afterReport = _codecRegistry.Inspect(writtenOutput);
                    if (afterReport == null)
                    {
                        verifyFailure = "修复后重新检测失败：检测器未返回检测报告。";
                    }
                    else if (!afterReport.InspectionSupported || afterReport.ErrorCode != ModelErrorCode.None)
                    {
                        verifyFailure = "修复后重新检测失败："
                            + (string.IsNullOrWhiteSpace(afterReport.Summary) ? "检测未成功完成。" : afterReport.Summary);
                    }
                    else
                    {
                        string documentMismatch;
                        if (!CompareRepairedDocuments(preview.RepairedDocument, afterRead.Document, out documentMismatch))
                        {
                            verifyFailure = "修复后数据一致性校验失败：" + documentMismatch;
                        }
                        else
                        {
                            string reportError;
                            if (!CompareRepairReports(preview.BeforeReport, afterReport, preview.RepairedDocument, preview.PlannedRules, out reportError))
                            {
                                verifyFailure = "修复后检测报告校验失败：" + reportError;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                verifyFailure = $"修复后校验发生异常：{ex.GetType().Name}: {ex.Message}";
            }

            bool sourceUnchangedAfterWrite = ProtectedFilesUnchanged(protectedHashes, out string changedSourcePath);
            if (!sourceUnchangedAfterWrite)
            {
                string modifiedReason = $"修复过程中检测到源文件发生变化（{changedSourcePath}），拒绝将本次修复判定为成功。";
                if (!string.IsNullOrEmpty(verifyFailure))
                {
                    modifiedReason += " 原校验结果：" + verifyFailure;
                }

                return FailAfterWrite(
                    ModelRepairStatus.SourceModified,
                    modifiedReason,
                    item,
                    writtenOutput,
                    mtlOutput,
                    repairedAt,
                    preview,
                    afterReport,
                    sourceUnchanged: false);
            }

            if (!string.IsNullOrEmpty(verifyFailure))
            {
                return FailAfterWrite(
                    ModelRepairStatus.VerificationFailed,
                    verifyFailure,
                    item,
                    writtenOutput,
                    mtlOutput,
                    repairedAt,
                    preview,
                    afterReport,
                    sourceUnchangedAfterWrite);
            }

            // 6. 全部校验通过：写入成功结果与日志。
            string rulesText = FormatRulesText(preview.PlannedRules);
            string summary = $"修复成功：{rulesText}；输出 {writtenOutput}；修复后重新检测通过（错误 {afterReport.ErrorCount}，警告 {afterReport.WarningCount}，提示 {afterReport.InfoCount}）；源文件未修改。";
            _logging.Add(
                ModuleName,
                $"「{TaskName}」完成：「{item.FileName}」→「{writtenOutput}」；{rulesText}；问题 {preview.BeforeErrorCount}/{preview.BeforeWarningCount}/{preview.BeforeInfoCount} → {afterReport.ErrorCount}/{afterReport.WarningCount}/{afterReport.InfoCount}（错误/警告/提示）；已重新读取并检测通过，源文件未修改。",
                LogResult.Success);

            return CreateResult(
                ModelRepairStatus.Success,
                true,
                item,
                writtenOutput,
                mtlOutput,
                repairedAt,
                preview.PlannedRules,
                preview.TotalRemovedCount,
                preview.BeforeReport,
                afterReport,
                true,
                true,
                false,
                true,
                string.Empty,
                summary);
        }

        private ModelRepairResult FailAfterWrite(
            ModelRepairStatus status,
            string verifyFailure,
            AssetItem item,
            string writtenOutput,
            string mtlOutput,
            DateTime repairedAt,
            ModelRepairPreview preview,
            ModelInspectionReport afterReport,
            bool sourceUnchanged)
        {
            string cleanupError = CleanupOutputs(writtenOutput, mtlOutput, out bool cleanupAttempted, out bool cleanupSucceeded);
            string failureReason = verifyFailure + (cleanupAttempted
                ? (cleanupSucceeded
                    ? "（已清理本次生成的输出文件）"
                    : $"（清理输出文件失败：{cleanupError}）")
                : string.Empty);
            _logging.Add(ModuleName, $"「{TaskName}」失败：「{item.FileName}」{failureReason}", LogResult.Error);
            return CreateResult(
                status,
                false,
                item,
                writtenOutput,
                mtlOutput,
                repairedAt,
                preview.PlannedRules,
                preview.TotalRemovedCount,
                preview.BeforeReport,
                afterReport,
                true,
                sourceUnchanged,
                cleanupAttempted,
                cleanupSucceeded,
                failureReason,
                string.Empty);
        }

        private ModelRepairPreview BuildPreviewCore(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds, bool recheckFile)
        {
            string displayOutput = NormalizeOutputForDisplay(outputPath);

            // 1. 请求与素材校验。
            if (item == null)
            {
                return BlockedPreview(
                    ModelRepairStatus.InvalidRequest,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "未选择素材文件，请先在列表中选择一条记录后再执行修复。");
            }

            if (item.ModuleType != ModuleType.Model3D)
            {
                return BlockedPreview(
                    ModelRepairStatus.InvalidRequest,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "所选素材不属于 3D 模型模块，无法执行 OBJ 修复。");
            }

            if (item.FileSnapshot == null)
            {
                return BlockedPreview(
                    ModelRepairStatus.FileCheckFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "未记录导入时的文件快照，无法复检原文件状态；请移除该记录后重新导入，再执行修复。");
            }

            // 2. 只读文件状态复检（预览静默执行，不写日志；执行时由门禁写日志）。
            if (recheckFile)
            {
                FileRecheckResult recheck;
                try
                {
                    recheck = _recheck.Recheck(item.FileSnapshot);
                }
                catch (Exception ex)
                {
                    return BlockedPreview(
                        ModelRepairStatus.FileCheckFailed,
                        item,
                        displayOutput,
                        null,
                        null,
                        0,
                        null,
                        $"复检文件状态时发生异常：{ex.GetType().Name}: {ex.Message}");
                }

                if (recheck == null || !recheck.IsValid)
                {
                    string reason = recheck != null && !string.IsNullOrWhiteSpace(recheck.Message)
                        ? recheck.Message
                        : "文件状态复检未通过，无法确认原文件状态。";
                    return BlockedPreview(
                        ModelRepairStatus.FileCheckFailed,
                        item,
                        displayOutput,
                        null,
                        null,
                        0,
                        null,
                        reason);
                }
            }

            // 3. 格式识别与修复规则格式支持。
            if (!_codecRegistry.TryGetByExtension(item.Extension, out IModelCodec codec) ||
                codec == null ||
                !codec.Capabilities.Has(ModelCapabilities.Read) ||
                !codec.CanRead(item.Extension))
            {
                string formatName = string.IsNullOrWhiteSpace(item.FormatName) ? "该格式" : item.FormatName;
                return BlockedPreview(
                    ModelRepairStatus.UnsupportedFormat,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    $"当前版本暂不支持 {formatName}（{item.Extension}）格式的自动修复，目前仅支持 OBJ 模型。");
            }

            IReadOnlyList<IModelRepairRule> availableRules;
            if (!_ruleRegistry.TryGetRules(codec.FormatId, out availableRules) ||
                availableRules == null ||
                availableRules.Count == 0)
            {
                string formatName = string.IsNullOrWhiteSpace(item.FormatName) ? codec.FormatId : item.FormatName;
                return BlockedPreview(
                    ModelRepairStatus.UnsupportedFormat,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    $"当前版本暂不支持 {formatName}（{item.Extension}）格式的自动修复，目前仅支持 OBJ 模型。");
            }

            // 4. 读取源模型文档。
            ModelReadResult readResult;
            try
            {
                readResult = _codecRegistry.Read(item.FullPath);
            }
            catch (Exception ex)
            {
                return BlockedPreview(
                    ModelRepairStatus.ReadFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    $"读取模型时发生异常：{ex.GetType().Name}: {ex.Message}");
            }

            if (readResult == null)
            {
                return BlockedPreview(
                    ModelRepairStatus.ReadFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "读取模型未返回结果。");
            }

            if (!readResult.Success || readResult.Document == null)
            {
                ModelRepairStatus status;
                if (readResult.ErrorCode == ModelErrorCode.UnsupportedFormat ||
                    readResult.ErrorCode == ModelErrorCode.UnsupportedCapability)
                {
                    status = ModelRepairStatus.UnsupportedFormat;
                }
                else if (readResult.ErrorCode == ModelErrorCode.InvalidPath ||
                         readResult.ErrorCode == ModelErrorCode.FileNotFound ||
                         readResult.ErrorCode == ModelErrorCode.Unreadable ||
                         readResult.ErrorCode == ModelErrorCode.IoError)
                {
                    status = ModelRepairStatus.FileCheckFailed;
                }
                else
                {
                    status = ModelRepairStatus.ReadFailed;
                }

                string message = string.IsNullOrWhiteSpace(readResult.Message) ? "读取模型文件失败。" : readResult.Message;
                return BlockedPreview(status, item, displayOutput, null, null, 0, null, message);
            }

            ModelDocument sourceDocument = readResult.Document;

            // 5. 获取修复前完整检测报告。
            ModelInspectionReport beforeReport;
            try
            {
                beforeReport = _codecRegistry.Inspect(item.FullPath);
            }
            catch (Exception ex)
            {
                return BlockedPreview(
                    ModelRepairStatus.InspectionFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    $"检测模型时发生异常：{ex.GetType().Name}: {ex.Message}",
                    sourceDocument);
            }

            if (beforeReport == null)
            {
                return BlockedPreview(
                    ModelRepairStatus.InspectionFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "检测器未返回检测报告，无法安全执行修复。",
                    sourceDocument);
            }

            if (!beforeReport.InspectionSupported || beforeReport.ErrorCode == ModelErrorCode.UnexpectedError)
            {
                string message = string.IsNullOrWhiteSpace(beforeReport.Summary)
                    ? "检测未成功完成，无法安全执行修复。"
                    : beforeReport.Summary;
                return BlockedPreview(
                    ModelRepairStatus.InspectionFailed,
                    item,
                    displayOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    message,
                    sourceDocument);
            }

            if (beforeReport.ErrorCount > 0)
            {
                return BlockedPreview(
                    ModelRepairStatus.InspectionFailed,
                    item,
                    displayOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    $"模型存在 {beforeReport.ErrorCount} 个检测错误，当前自动修复仅处理未使用数据类问题，请先处理错误后再执行修复。",
                    sourceDocument);
            }

            // 6. 解析选中的修复规则（保持注册表固定顺序）。
            List<IModelRepairRule> selectedRules = SelectRules(availableRules, selectedRuleIds, out string ruleSelectionError);
            if (ruleSelectionError != null)
            {
                return BlockedPreview(
                    ModelRepairStatus.InvalidRequest,
                    item,
                    displayOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    ruleSelectionError,
                    sourceDocument);
            }

            // 7. 输出路径预检。
            string normalizedOutput = displayOutput;
            ModelRepairStatus outputStatus;
            string outputError;
            if (!ValidateOutputPath(item.FullPath, outputPath, sourceDocument, out normalizedOutput, out outputStatus, out outputError))
            {
                return BlockedPreview(
                    outputStatus,
                    item,
                    normalizedOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    outputError,
                    sourceDocument);
            }

            // 8. 在内存中顺序应用修复规则（深拷贝新文档，不修改 sourceDocument）。
            var plannedRules = new List<ModelRepairRuleSummary>();
            int totalRemoved = 0;
            ModelDocument workingDocument = sourceDocument;
            for (int i = 0; i < selectedRules.Count; i++)
            {
                IModelRepairRule rule = selectedRules[i];
                ModelRepairRuleResult ruleResult;
                try
                {
                    ruleResult = rule.Apply(new ModelRepairContext(workingDocument));
                }
                catch (Exception ex)
                {
                    return BlockedPreview(
                        ModelRepairStatus.RuleFailed,
                        item,
                        normalizedOutput,
                        beforeReport,
                        plannedRules.AsReadOnly(),
                        totalRemoved,
                        null,
                        $"修复规则「{rule.DisplayName}」（{rule.RuleId}）执行异常：{ex.GetType().Name}: {ex.Message}",
                        sourceDocument);
                }

                if (ruleResult == null || !ruleResult.Success || ruleResult.Document == null)
                {
                    string detail = ruleResult != null && !string.IsNullOrWhiteSpace(ruleResult.Message)
                        ? ruleResult.Message
                        : "规则未返回有效结果。";
                    return BlockedPreview(
                        ModelRepairStatus.RuleFailed,
                        item,
                        normalizedOutput,
                        beforeReport,
                        plannedRules.AsReadOnly(),
                        totalRemoved,
                        null,
                        $"修复规则「{rule.DisplayName}」（{rule.RuleId}）执行失败：{detail}",
                        sourceDocument);
                }

                if (ruleResult.RemovedCount > 0)
                {
                    plannedRules.Add(new ModelRepairRuleSummary(rule.RuleId, rule.DisplayName, ruleResult.RemovedCount, rule.TargetIssueCodes));
                    totalRemoved += ruleResult.RemovedCount;
                }

                workingDocument = ruleResult.Document;
            }

            if (totalRemoved == 0)
            {
                return BlockedPreview(
                    ModelRepairStatus.NoChanges,
                    item,
                    normalizedOutput,
                    beforeReport,
                    plannedRules.AsReadOnly(),
                    0,
                    null,
                    "未发现可自动修复的问题（未使用顶点/UV/法线均为 0），不会生成修复文件。",
                    sourceDocument);
            }

            // 9. 非阻断提示（预期报告变化、写入器规范化、未修复问题）。
            var warnings = new List<string>();
            AppendRepairWarnings(warnings, sourceDocument, workingDocument, beforeReport);

            // 10. 写入器文档兼容性预检（不修改写入器；实际写出仍由写入器再次校验）。
            string compatibilityError = ValidateDocumentForObjWriter(workingDocument);
            if (compatibilityError != null)
            {
                return BlockedPreview(
                    ModelRepairStatus.WriterIncompatible,
                    item,
                    normalizedOutput,
                    beforeReport,
                    plannedRules.AsReadOnly(),
                    totalRemoved,
                    warnings.AsReadOnly(),
                    "当前 OBJ 写入器无法无损写出修复后的模型：" + compatibilityError,
                    sourceDocument);
            }

            string mtlOutput = workingDocument.Materials.Count > 0
                ? Path.Combine(Path.GetDirectoryName(normalizedOutput) ?? string.Empty, Path.GetFileNameWithoutExtension(normalizedOutput) + ".mtl")
                : string.Empty;

            return new ModelRepairPreview(
                item.Id,
                item.FileName,
                item.FullPath,
                normalizedOutput,
                item.FileSnapshot,
                ModelRepairStatus.Ready,
                string.Empty,
                beforeReport,
                plannedRules.AsReadOnly(),
                totalRemoved,
                warnings.AsReadOnly(),
                sourceDocument,
                workingDocument,
                mtlOutput);
        }

        private static ModelRepairPreview BlockedPreview(
            ModelRepairStatus status,
            AssetItem item,
            string outputPath,
            ModelInspectionReport beforeReport,
            IReadOnlyList<ModelRepairRuleSummary> plannedRules,
            int totalRemoved,
            IReadOnlyList<string> warnings,
            string reason,
            ModelDocument sourceDocument = null)
        {
            return new ModelRepairPreview(
                item != null ? item.Id : string.Empty,
                item != null ? item.FileName : string.Empty,
                item != null ? item.FullPath : string.Empty,
                outputPath ?? string.Empty,
                item != null ? item.FileSnapshot : null,
                status,
                reason,
                beforeReport,
                plannedRules,
                totalRemoved,
                warnings,
                sourceDocument,
                null,
                string.Empty);
        }

        private static List<IModelRepairRule> SelectRules(
            IReadOnlyList<IModelRepairRule> availableRules,
            IReadOnlyList<string> selectedRuleIds,
            out string error)
        {
            error = null;
            if (selectedRuleIds == null)
            {
                var all = new List<IModelRepairRule>(availableRules.Count);
                for (int i = 0; i < availableRules.Count; i++)
                {
                    all.Add(availableRules[i]);
                }

                return all;
            }

            if (selectedRuleIds.Count == 0)
            {
                error = "未选择任何修复规则，无法执行修复。";
                return null;
            }

            var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < selectedRuleIds.Count; i++)
            {
                string raw = selectedRuleIds[i];
                string id = string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim();
                if (id.Length == 0)
                {
                    error = "修复规则 ID 不能为空。";
                    return null;
                }

                requested.Add(id);
            }

            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < availableRules.Count; i++)
            {
                string id = availableRules[i].RuleId == null ? string.Empty : availableRules[i].RuleId.Trim();
                if (id.Length > 0)
                {
                    known.Add(id);
                }
            }

            foreach (string id in requested)
            {
                if (!known.Contains(id))
                {
                    error = $"未知的修复规则：{id}。";
                    return null;
                }
            }

            var selected = new List<IModelRepairRule>();
            for (int i = 0; i < availableRules.Count; i++)
            {
                string id = availableRules[i].RuleId == null ? string.Empty : availableRules[i].RuleId.Trim();
                if (requested.Contains(id))
                {
                    selected.Add(availableRules[i]);
                }
            }

            return selected;
        }

        private static void AppendRepairWarnings(
            List<string> warnings,
            ModelDocument source,
            ModelDocument repaired,
            ModelInspectionReport beforeReport)
        {
            bool beforeHasTexCoords = AnyMeshHasTexCoords(source);
            bool afterHasTexCoords = AnyMeshHasTexCoords(repaired);
            bool afterHasFaces = AnyMeshHasFaces(repaired);
            if (beforeHasTexCoords && !afterHasTexCoords && afterHasFaces)
            {
                warnings.Add("已删除全部未使用 UV：修复后模型不再包含纹理坐标，重新检测可能出现 missing_texcoords 警告（原 UV 未被任何面引用，属于预期提示）。");
            }

            bool beforeHasNormals = AnyMeshHasNormals(source);
            bool afterHasNormals = AnyMeshHasNormals(repaired);
            if (beforeHasNormals && !afterHasNormals && afterHasFaces)
            {
                warnings.Add("已删除全部未使用法线：修复后模型不再包含法线，重新检测可能出现 missing_normals 警告（原法线未被任何面引用，属于预期提示）。");
            }

            if (repaired.Materials.Count > 0)
            {
                warnings.Add("写入器将生成配套 MTL（仅 newmtl/Kd）并在输出 OBJ 写入新的 mtllib；原 mtllib 引用与 MTL 内容不会保留，重新检测时 mtllib 相关提示（materials_without_mtllib/mtllib_without_materials/mtl_not_parsed）可能变化，属于预期规范化。");
            }
            else if (source.MaterialLibraryReferences.Count > 0)
            {
                warnings.Add("源文件无材质但声明了 mtllib 引用；写入器不会写出原 mtllib，mtllib_without_materials/mtl_not_parsed 等提示可能消失，属于预期规范化。");
            }

            bool hasTextureReference = source.Textures.Count > 0;
            for (int i = 0; i < source.Materials.Count && !hasTextureReference; i++)
            {
                if (source.Materials[i] != null && source.Materials[i].DiffuseTextureIndex >= 0)
                {
                    hasTextureReference = true;
                }
            }

            if (hasTextureReference)
            {
                warnings.Add("当前 OBJ 写入器不导出纹理引用与贴图，修复输出不包含纹理关联。");
            }

            if (beforeReport != null && beforeReport.WarningCount > 0)
            {
                warnings.Add("修复前检测报告存在警告；本次修复仅清理未使用数据，其他警告（如退化面、缺失属性等）不会由本次修复处理，可能继续保留。");
            }
        }

        private static bool AnyMeshHasTexCoords(ModelDocument document)
        {
            if (document == null)
            {
                return false;
            }

            for (int i = 0; i < document.Meshes.Count; i++)
            {
                if (document.Meshes[i] != null && document.Meshes[i].TexCoords.Count > 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool AnyMeshHasNormals(ModelDocument document)
        {
            if (document == null)
            {
                return false;
            }

            for (int i = 0; i < document.Meshes.Count; i++)
            {
                if (document.Meshes[i] != null && document.Meshes[i].Normals.Count > 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool AnyMeshHasFaces(ModelDocument document)
        {
            if (document == null)
            {
                return false;
            }

            for (int i = 0; i < document.Meshes.Count; i++)
            {
                if (document.Meshes[i] != null && document.Meshes[i].Faces.Count > 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static string NormalizeOutputForDisplay(string rawOutputPath)
        {
            if (string.IsNullOrWhiteSpace(rawOutputPath))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(rawOutputPath.Trim());
            }
            catch (Exception)
            {
                return rawOutputPath.Trim();
            }
        }

        private static bool ValidateOutputPath(
            string sourcePath,
            string rawOutputPath,
            ModelDocument document,
            out string normalizedOutput,
            out ModelRepairStatus status,
            out string error)
        {
            normalizedOutput = NormalizeOutputForDisplay(rawOutputPath);
            status = ModelRepairStatus.OutputPathInvalid;
            error = null;

            if (string.IsNullOrWhiteSpace(rawOutputPath))
            {
                error = "输出路径为空，请指定新的 .obj 输出文件。";
                return false;
            }

            string fullOutput;
            try
            {
                fullOutput = Path.GetFullPath(rawOutputPath.Trim());
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is SecurityException)
            {
                error = $"输出路径非法：{rawOutputPath}（{ex.Message}）";
                return false;
            }

            normalizedOutput = fullOutput;

            if (Directory.Exists(fullOutput))
            {
                error = $"输出路径是目录，不能作为修复输出文件：{fullOutput}";
                return false;
            }

            if (!string.Equals(Path.GetExtension(fullOutput), ".obj", StringComparison.OrdinalIgnoreCase))
            {
                error = $"修复输出文件扩展名必须为 .obj：{rawOutputPath}";
                return false;
            }

            string outputDir;
            try
            {
                outputDir = Path.GetDirectoryName(fullOutput);
            }
            catch (Exception)
            {
                outputDir = null;
            }

            if (string.IsNullOrEmpty(outputDir) || !Directory.Exists(outputDir))
            {
                error = $"输出目录不存在：{outputDir}";
                return false;
            }

            string fullSource = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(sourcePath))
                {
                    fullSource = Path.GetFullPath(sourcePath);
                }
            }
            catch (Exception)
            {
                fullSource = null;
            }

            if (!string.IsNullOrEmpty(fullSource))
            {
                if (string.Equals(fullOutput, fullSource, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"输出路径不能与源文件相同（禁止覆盖原始素材）：{fullOutput}";
                    return false;
                }

                string sourceDir = null;
                try
                {
                    sourceDir = Path.GetDirectoryName(fullSource);
                }
                catch (Exception)
                {
                    sourceDir = null;
                }

                if (!string.IsNullOrEmpty(sourceDir))
                {
                    string normalizedOutputDir = TrimDirectory(outputDir);
                    string normalizedSourceDir = TrimDirectory(sourceDir);
                    if (string.Equals(normalizedOutputDir, normalizedSourceDir, StringComparison.OrdinalIgnoreCase) ||
                        normalizedOutputDir.StartsWith(normalizedSourceDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        error = $"输出目录不能与源素材所在目录相同或位于其子目录中：{outputDir}（源目录：{sourceDir}），请另选独立输出目录。";
                        return false;
                    }
                }
            }

            if (File.Exists(fullOutput))
            {
                status = ModelRepairStatus.OutputFileExists;
                error = $"输出文件已存在，修复不会覆盖已有文件：{fullOutput}";
                return false;
            }

            bool needMtl = document != null && document.Materials.Count > 0;
            if (needMtl)
            {
                string mtlName = Path.GetFileNameWithoutExtension(fullOutput) + ".mtl";
                if (ContainsUnsafeMtlNameChar(mtlName))
                {
                    error = $"输出文件名包含空白字符或 '#'，无法安全生成可重新解析的 mtllib 引用：{mtlName}，请修改输出文件名。";
                    return false;
                }

                string mtlFullPath = Path.Combine(outputDir, mtlName);
                if (Directory.Exists(mtlFullPath))
                {
                    error = $"配套材质库路径是目录：{mtlFullPath}";
                    return false;
                }

                if (File.Exists(mtlFullPath))
                {
                    status = ModelRepairStatus.OutputFileExists;
                    error = $"配套材质库文件已存在，修复不会覆盖已有文件：{mtlFullPath}";
                    return false;
                }
            }

            status = ModelRepairStatus.Ready;
            return true;
        }

        private static bool ContainsUnsafeMtlNameChar(string fileName)
        {
            for (int i = 0; i < fileName.Length; i++)
            {
                char c = fileName[i];
                if (c == '#' || char.IsWhiteSpace(c))
                {
                    return true;
                }
            }

            return false;
        }

        private static string TrimDirectory(string dir)
        {
            string full = Path.GetFullPath(dir);
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        // ------------------------------------------------------------------ 写入器文档兼容性预检（只读镜像现有 ObjWriter 校验规则，不修改写入器）

        private static string ValidateDocumentForObjWriter(ModelDocument document)
        {
            if (document.Meshes.Count == 0)
            {
                return "模型文档为空：没有网格数据，拒绝导出空 OBJ。";
            }

            if (document.Meshes.Count > 1)
            {
                return $"当前 OBJ 导出仅支持单网格文档（实际有 {document.Meshes.Count} 个网格），无法在不丢失信息的情况下写出。";
            }

            ModelMesh mesh = document.Meshes[0];
            if (mesh == null)
            {
                return "模型文档的网格为 null。";
            }

            if (mesh.Positions.Count == 0 && mesh.Faces.Count == 0)
            {
                return "模型文档为空：网格中没有顶点或面数据，拒绝导出空 OBJ。";
            }

            for (int i = 0; i < mesh.Positions.Count; i++)
            {
                if (!IsFinite(mesh.Positions[i]))
                {
                    return $"网格顶点 #{i} 包含 NaN 或 Infinity，无法写出有效 OBJ。";
                }
            }

            for (int i = 0; i < mesh.TexCoords.Count; i++)
            {
                ModelVector2 value = mesh.TexCoords[i];
                if (float.IsNaN(value.X) || float.IsInfinity(value.X) || float.IsNaN(value.Y) || float.IsInfinity(value.Y))
                {
                    return $"网格纹理坐标 #{i} 包含 NaN 或 Infinity，无法写出有效 OBJ。";
                }
            }

            for (int i = 0; i < mesh.Normals.Count; i++)
            {
                if (!IsFinite(mesh.Normals[i]))
                {
                    return $"网格法线 #{i} 包含 NaN 或 Infinity，无法写出有效 OBJ。";
                }
            }

            int currentRootIndex = -1;
            for (int i = 0; i < document.Hierarchy.Count; i++)
            {
                ModelNode node = document.Hierarchy[i];
                if (node == null)
                {
                    return $"层级节点 #{i} 为 null。";
                }

                bool isRoot = node.ParentIndex == -1;
                string nameError = ValidateObjName(node.Name, isRoot ? "对象名称" : "分组名称", isRoot);
                if (nameError != null)
                {
                    return $"层级节点 #{i}：{nameError}";
                }

                if (isRoot)
                {
                    currentRootIndex = i;
                }
                else
                {
                    if (node.ParentIndex < 0 || node.ParentIndex >= i)
                    {
                        return $"层级节点 #{i} 的父节点下标 {node.ParentIndex} 非法（必须指向之前声明的对象节点）。";
                    }

                    ModelNode parent = document.Hierarchy[node.ParentIndex];
                    if (parent == null)
                    {
                        return $"层级节点 #{i} 的父节点为 null。";
                    }

                    if (parent.ParentIndex != -1)
                    {
                        return $"层级节点 #{i} 的父节点不是根对象节点（当前 OBJ 导出不支持嵌套分组）。";
                    }

                    if (node.ParentIndex != currentRootIndex)
                    {
                        return $"层级节点 #{i}（{node.Name}）无法按 OBJ 的 o/g 顺序写出：分组节点必须紧跟在所属对象节点之后。";
                    }
                }
            }

            var materialNames = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < document.Materials.Count; i++)
            {
                ModelMaterial material = document.Materials[i];
                if (material == null)
                {
                    return $"材质 #{i} 为 null。";
                }

                string nameError = ValidateObjName(material.Name, "材质名称", false);
                if (nameError != null)
                {
                    return $"材质 #{i}：{nameError}";
                }

                if (!materialNames.Add(material.Name))
                {
                    return $"材质名称重复：「{material.Name}」；OBJ 材质按名称引用，无法无损写出重复名称。";
                }

                if (!IsFinite(material.DiffuseColor))
                {
                    return $"材质 #{i}（{material.Name}）的漫反射颜色包含 NaN 或 Infinity。";
                }

                int textureIndex = material.DiffuseTextureIndex;
                if (textureIndex < -1 || textureIndex >= document.Textures.Count)
                {
                    return $"材质 #{i}（{material.Name}）的 DiffuseTextureIndex={textureIndex} 超出纹理列表范围（{document.Textures.Count}）。";
                }

                if (textureIndex >= 0 && document.Textures[textureIndex] == null)
                {
                    return $"材质 #{i}（{material.Name}）引用的纹理 #{textureIndex} 为 null。";
                }
            }

            int lastNodeIndex = -1;
            bool hasNodeFace = false;
            bool hasMaterialFace = false;
            for (int fi = 0; fi < mesh.Faces.Count; fi++)
            {
                ModelFace face = mesh.Faces[fi];
                if (face == null)
                {
                    return $"面 #{fi} 为 null。";
                }

                int[] positions = face.PositionIndices;
                if (positions == null || positions.Length < 3)
                {
                    return $"面 #{fi} 顶点数少于 3。";
                }

                for (int j = 0; j < positions.Length; j++)
                {
                    if (positions[j] < 0 || positions[j] >= mesh.Positions.Count)
                    {
                        return $"面 #{fi} 的顶点索引 {positions[j]} 超出顶点列表范围（共 {mesh.Positions.Count} 个）。";
                    }
                }

                int[] texCoords = face.TexCoordIndices;
                if (texCoords != null && texCoords.Length != 0)
                {
                    if (texCoords.Length != positions.Length)
                    {
                        return $"面 #{fi} 的纹理坐标索引数量（{texCoords.Length}）与顶点数（{positions.Length}）不一致。";
                    }

                    for (int j = 0; j < texCoords.Length; j++)
                    {
                        if (texCoords[j] < -1 || texCoords[j] >= mesh.TexCoords.Count)
                        {
                            return $"面 #{fi} 的纹理坐标索引 {texCoords[j]} 超出纹理坐标列表范围（共 {mesh.TexCoords.Count} 个）。";
                        }
                    }
                }

                int[] normals = face.NormalIndices;
                if (normals != null && normals.Length != 0)
                {
                    if (normals.Length != positions.Length)
                    {
                        return $"面 #{fi} 的法线索引数量（{normals.Length}）与顶点数（{positions.Length}）不一致。";
                    }

                    for (int j = 0; j < normals.Length; j++)
                    {
                        if (normals[j] < -1 || normals[j] >= mesh.Normals.Count)
                        {
                            return $"面 #{fi} 的法线索引 {normals[j]} 超出法线列表范围（共 {mesh.Normals.Count} 个）。";
                        }
                    }
                }

                int materialIndex = face.MaterialIndex;
                if (materialIndex < -1 || materialIndex >= document.Materials.Count)
                {
                    return $"面 #{fi} 的材质索引 {materialIndex} 超出材质列表范围（共 {document.Materials.Count} 个）。";
                }

                int nodeIndex = face.NodeIndex;
                if (nodeIndex < -1 || nodeIndex >= document.Hierarchy.Count)
                {
                    return $"面 #{fi} 的节点索引 {nodeIndex} 超出层级节点范围（共 {document.Hierarchy.Count} 个）。";
                }

                if (nodeIndex == -1)
                {
                    if (hasNodeFace)
                    {
                        return $"面 #{fi} 无法按原顺序写出：未归属节点（NodeIndex=-1）的面出现在节点面之后。";
                    }
                }
                else if (hasNodeFace && nodeIndex < lastNodeIndex)
                {
                    return $"面 #{fi} 无法按原顺序写出：节点索引从 {lastNodeIndex} 回退到 {nodeIndex}（OBJ 的 o/g 无法在不新建节点的情况下重入旧节点）。";
                }
                else if (!hasNodeFace || nodeIndex != lastNodeIndex)
                {
                    hasNodeFace = true;
                    lastNodeIndex = nodeIndex;
                }

                if (materialIndex == -1)
                {
                    if (hasMaterialFace)
                    {
                        return $"面 #{fi} 无法写出：在已使用材质后出现无材质面（OBJ 没有恢复“无材质”状态的标准指令）。";
                    }
                }
                else
                {
                    hasMaterialFace = true;
                }
            }

            return null;
        }

        private static string ValidateObjName(string name, string label, bool allowEmpty)
        {
            if (name == null)
            {
                return $"{label}不能为 null。";
            }

            if (name.Length == 0 && !allowEmpty)
            {
                return $"{label}不能为空。";
            }

            if (name.IndexOf('\n') >= 0 || name.IndexOf('\r') >= 0)
            {
                return $"{label}不能包含换行符。";
            }

            if (name.IndexOf('#') >= 0)
            {
                return $"{label}不能包含 '#'（会被解析为注释）。";
            }

            if (name != name.Trim())
            {
                return $"{label}不能包含首尾空白：\"{name}\"。";
            }

            return null;
        }

        private static bool IsFinite(ModelVector3 value)
        {
            return !float.IsNaN(value.X) && !float.IsInfinity(value.X) &&
                   !float.IsNaN(value.Y) && !float.IsInfinity(value.Y) &&
                   !float.IsNaN(value.Z) && !float.IsInfinity(value.Z);
        }

        // ------------------------------------------------------------------ 源文件保护指纹

        private static Dictionary<string, string> CaptureProtectedHashes(string sourcePath, ModelDocument sourceDocument, out string error)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            error = null;
            try
            {
                string fullSource = Path.GetFullPath(sourcePath);
                if (!File.Exists(fullSource))
                {
                    error = $"源文件不存在：{fullSource}";
                    return result;
                }

                result[fullSource] = ComputeSha256(fullSource);

                string sourceDir = Path.GetDirectoryName(fullSource);
                if (sourceDocument != null && !string.IsNullOrEmpty(sourceDir))
                {
                    for (int i = 0; i < sourceDocument.MaterialLibraryReferences.Count; i++)
                    {
                        string reference = sourceDocument.MaterialLibraryReferences[i];
                        if (string.IsNullOrWhiteSpace(reference))
                        {
                            continue;
                        }

                        try
                        {
                            string candidate = Path.IsPathRooted(reference) ? reference : Path.Combine(sourceDir, reference);
                            string fullReference = Path.GetFullPath(candidate);
                            if (File.Exists(fullReference) && !result.ContainsKey(fullReference))
                            {
                                result[fullReference] = ComputeSha256(fullReference);
                            }
                        }
                        catch (Exception)
                        {
                            // 无法解析的 mtllib 引用不参与指纹校验（写入器不会触碰源 MTL）。
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                error = $"读取源文件失败：{ex.Message}";
            }

            return result;
        }

        private static bool ProtectedFilesUnchanged(Dictionary<string, string> expectedHashes, out string changedPath)
        {
            foreach (KeyValuePair<string, string> pair in expectedHashes)
            {
                try
                {
                    if (!File.Exists(pair.Key))
                    {
                        changedPath = pair.Key;
                        return false;
                    }

                    string actual = ComputeSha256(pair.Key);
                    if (!string.Equals(actual, pair.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        changedPath = pair.Key;
                        return false;
                    }
                }
                catch (Exception)
                {
                    changedPath = pair.Key;
                    return false;
                }
            }

            changedPath = string.Empty;
            return true;
        }

        private static string ComputeSha256(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                var builder = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }

        // ------------------------------------------------------------------ 修复后校验

        private static bool CompareRepairedDocuments(ModelDocument expected, ModelDocument actual, out string error)
        {
            error = null;
            if (expected == null || actual == null)
            {
                error = "重新读取的文档为空。";
                return false;
            }

            if (!string.Equals(expected.SourceFormat, actual.SourceFormat, StringComparison.OrdinalIgnoreCase))
            {
                error = $"文档格式不一致（期望 {expected.SourceFormat}，实际 {actual.SourceFormat}）。";
                return false;
            }

            if (expected.Meshes.Count != actual.Meshes.Count)
            {
                error = $"网格数量不一致（期望 {expected.Meshes.Count}，实际 {actual.Meshes.Count}）。";
                return false;
            }

            if (expected.Hierarchy.Count != actual.Hierarchy.Count)
            {
                error = $"层级节点数量不一致（期望 {expected.Hierarchy.Count}，实际 {actual.Hierarchy.Count}）。";
                return false;
            }

            for (int i = 0; i < expected.Hierarchy.Count; i++)
            {
                ModelNode a = expected.Hierarchy[i];
                ModelNode b = actual.Hierarchy[i];
                if (a == null || b == null || !string.Equals(a.Name, b.Name, StringComparison.Ordinal) || a.ParentIndex != b.ParentIndex)
                {
                    error = $"层级节点 #{i} 名称或父子关系不一致。";
                    return false;
                }
            }

            if (expected.Materials.Count != actual.Materials.Count)
            {
                error = $"材质数量不一致（期望 {expected.Materials.Count}，实际 {actual.Materials.Count}）。";
                return false;
            }

            for (int i = 0; i < expected.Materials.Count; i++)
            {
                ModelMaterial a = expected.Materials[i];
                ModelMaterial b = actual.Materials[i];
                if (a == null || b == null || !string.Equals(a.Name, b.Name, StringComparison.Ordinal))
                {
                    error = $"材质 #{i} 名称不一致。";
                    return false;
                }
            }

            if (expected.Textures.Count != actual.Textures.Count)
            {
                error = $"纹理数量不一致（期望 {expected.Textures.Count}，实际 {actual.Textures.Count}）。";
                return false;
            }

            for (int mi = 0; mi < expected.Meshes.Count; mi++)
            {
                ModelMesh a = expected.Meshes[mi];
                ModelMesh b = actual.Meshes[mi];
                if (a == null || b == null)
                {
                    error = $"网格 #{mi} 为空。";
                    return false;
                }

                if (a.Positions.Count != b.Positions.Count)
                {
                    error = $"网格 #{mi} 顶点数量不一致（期望 {a.Positions.Count}，实际 {b.Positions.Count}）。";
                    return false;
                }

                for (int i = 0; i < a.Positions.Count; i++)
                {
                    ModelVector3 p = a.Positions[i];
                    ModelVector3 q = b.Positions[i];
                    if (p.X != q.X || p.Y != q.Y || p.Z != q.Z)
                    {
                        error = $"网格 #{mi} 顶点 #{i} 坐标不一致。";
                        return false;
                    }
                }

                if (a.TexCoords.Count != b.TexCoords.Count)
                {
                    error = $"网格 #{mi} 纹理坐标数量不一致（期望 {a.TexCoords.Count}，实际 {b.TexCoords.Count}）。";
                    return false;
                }

                for (int i = 0; i < a.TexCoords.Count; i++)
                {
                    ModelVector2 t = a.TexCoords[i];
                    ModelVector2 u = b.TexCoords[i];
                    if (t.X != u.X || t.Y != u.Y)
                    {
                        error = $"网格 #{mi} 纹理坐标 #{i} 数值不一致。";
                        return false;
                    }
                }

                if (a.Normals.Count != b.Normals.Count)
                {
                    error = $"网格 #{mi} 法线数量不一致（期望 {a.Normals.Count}，实际 {b.Normals.Count}）。";
                    return false;
                }

                for (int i = 0; i < a.Normals.Count; i++)
                {
                    ModelVector3 n1 = a.Normals[i];
                    ModelVector3 n2 = b.Normals[i];
                    if (n1.X != n2.X || n1.Y != n2.Y || n1.Z != n2.Z)
                    {
                        error = $"网格 #{mi} 法线 #{i} 数值不一致。";
                        return false;
                    }
                }

                if (a.Faces.Count != b.Faces.Count)
                {
                    error = $"网格 #{mi} 面数量不一致（期望 {a.Faces.Count}，实际 {b.Faces.Count}）。";
                    return false;
                }

                for (int fi = 0; fi < a.Faces.Count; fi++)
                {
                    ModelFace fa = a.Faces[fi];
                    ModelFace fb = b.Faces[fi];
                    if (fa == null || fb == null)
                    {
                        error = $"网格 #{mi} 面 #{fi} 为空。";
                        return false;
                    }

                    int cornerCount = fa.PositionIndices.Length;
                    if (!IntArraysEqual(fa.PositionIndices, fb.PositionIndices))
                    {
                        error = $"网格 #{mi} 面 #{fi} 顶点索引不一致。";
                        return false;
                    }

                    if (!OptionalIndicesEquivalent(fa.TexCoordIndices, fb.TexCoordIndices, cornerCount))
                    {
                        error = $"网格 #{mi} 面 #{fi} 纹理坐标索引不一致。";
                        return false;
                    }

                    if (!OptionalIndicesEquivalent(fa.NormalIndices, fb.NormalIndices, cornerCount))
                    {
                        error = $"网格 #{mi} 面 #{fi} 法线索引不一致。";
                        return false;
                    }

                    if (fa.MaterialIndex != fb.MaterialIndex)
                    {
                        error = $"网格 #{mi} 面 #{fi} 材质索引不一致（期望 {fa.MaterialIndex}，实际 {fb.MaterialIndex}）。";
                        return false;
                    }

                    if (fa.NodeIndex != fb.NodeIndex)
                    {
                        error = $"网格 #{mi} 面 #{fi} 节点索引不一致（期望 {fa.NodeIndex}，实际 {fb.NodeIndex}）。";
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool IntArraysEqual(int[] a, int[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static bool OptionalIndicesEquivalent(int[] expected, int[] actual, int cornerCount)
        {
            int[] e = expected ?? Array.Empty<int>();
            int[] a = actual ?? Array.Empty<int>();

            bool expectedAllMissing = e.Length == 0 || AllNegative(e);
            bool actualAllMissing = a.Length == 0 || AllNegative(a);
            if (expectedAllMissing)
            {
                // 面没有任何该属性索引时，重新读取可能得到空数组或全 -1（等价“所有角点缺失”）。
                return actualAllMissing;
            }

            if (e.Length != cornerCount || a.Length != cornerCount)
            {
                return false;
            }

            for (int i = 0; i < cornerCount; i++)
            {
                if (e[i] < 0)
                {
                    if (a[i] >= 0)
                    {
                        return false;
                    }
                }
                else if (a[i] != e[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static bool AllNegative(int[] values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] >= 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool CompareRepairReports(
            ModelInspectionReport before,
            ModelInspectionReport after,
            ModelDocument repairedDocument,
            IReadOnlyList<ModelRepairRuleSummary> appliedRules,
            out string error)
        {
            error = null;
            if (before == null || after == null)
            {
                error = "修复前后检测报告缺失。";
                return false;
            }

            if (after.HasErrors || after.ErrorCount > 0)
            {
                error = $"修复后检测出现 Error（共 {after.ErrorCount} 条），判定修复失败。";
                return false;
            }

            // 只校验本次实际应用规则的目标问题必须消除；未选择规则对应的问题保留不算失败。
            var targetCodes = new HashSet<string>(StringComparer.Ordinal);
            if (appliedRules != null)
            {
                for (int i = 0; i < appliedRules.Count; i++)
                {
                    IReadOnlyList<string> codes = appliedRules[i].TargetIssueCodes;
                    for (int j = 0; j < codes.Count; j++)
                    {
                        if (!string.IsNullOrWhiteSpace(codes[j]))
                        {
                            targetCodes.Add(codes[j]);
                        }
                    }
                }
            }

            foreach (string code in targetCodes)
            {
                int remaining = CountReportCode(after, code);
                if (remaining > 0)
                {
                    error = $"目标问题未消除：「{code}」仍有 {remaining} 条。";
                    return false;
                }
            }

            Dictionary<string, int> beforeCounts = CountReportCodes(before);
            Dictionary<string, int> afterCounts = CountReportCodes(after);

            bool hasMesh = false;
            bool allMeshesNoTexCoords = true;
            bool allMeshesNoNormals = true;
            if (repairedDocument != null)
            {
                for (int mi = 0; mi < repairedDocument.Meshes.Count; mi++)
                {
                    ModelMesh mesh = repairedDocument.Meshes[mi];
                    if (mesh == null)
                    {
                        continue;
                    }

                    hasMesh = true;
                    if (mesh.TexCoords.Count > 0)
                    {
                        allMeshesNoTexCoords = false;
                    }

                    if (mesh.Normals.Count > 0)
                    {
                        allMeshesNoNormals = false;
                    }
                }
            }

            foreach (KeyValuePair<string, int> pair in afterCounts)
            {
                string code = pair.Key;
                int afterCount = pair.Value;

                // 写入器规范化导致的 mtllib/MTL 提示变化属于预期差异。
                if (AllowedReportNormalizationInfoCodes.Contains(code))
                {
                    continue;
                }

                // 删除全部 UV/法线后，模型级缺失属性警示可能新增（仅当修复后文档确实没有该类属性）。
                if (code == "missing_texcoords" && hasMesh && allMeshesNoTexCoords)
                {
                    continue;
                }

                if (code == "missing_normals" && hasMesh && allMeshesNoNormals)
                {
                    continue;
                }

                int beforeCount = beforeCounts.TryGetValue(code, out int existing) ? existing : 0;
                if (afterCount > beforeCount)
                {
                    error = $"修复后检测出现新增或增加的问题代码「{code}」（修复前 {beforeCount} 条，修复后 {afterCount} 条）。";
                    return false;
                }
            }

            return true;
        }

        private static int CountReportCode(ModelInspectionReport report, string code)
        {
            int count = 0;
            if (report == null)
            {
                return 0;
            }

            for (int i = 0; i < report.Issues.Count; i++)
            {
                if (string.Equals(report.Issues[i].Code, code, StringComparison.Ordinal))
                {
                    count++;
                }
            }

            return count;
        }

        private static Dictionary<string, int> CountReportCodes(ModelInspectionReport report)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            if (report == null)
            {
                return counts;
            }

            for (int i = 0; i < report.Issues.Count; i++)
            {
                string code = report.Issues[i].Code ?? string.Empty;
                if (counts.TryGetValue(code, out int current))
                {
                    counts[code] = current + 1;
                }
                else
                {
                    counts[code] = 1;
                }
            }

            return counts;
        }

        // ------------------------------------------------------------------ 清理、状态与结果辅助

        private static ModelRepairStatus MapWriteFailure(ModelWriteResult writeResult)
        {
            if (writeResult == null)
            {
                return ModelRepairStatus.WriteFailed;
            }

            switch (writeResult.ErrorCode)
            {
                case ModelErrorCode.OutputFileExists:
                    return ModelRepairStatus.OutputFileExists;
                case ModelErrorCode.InvalidOutputPath:
                case ModelErrorCode.InvalidPath:
                    return ModelRepairStatus.OutputPathInvalid;
                case ModelErrorCode.UnsupportedFormat:
                case ModelErrorCode.UnsupportedCapability:
                    return ModelRepairStatus.UnsupportedFormat;
                default:
                    return ModelRepairStatus.WriteFailed;
            }
        }

        private static string CleanupOutputs(string outputPath, string mtlOutputPath, out bool attempted, out bool succeeded)
        {
            attempted = false;
            succeeded = true;
            var errors = new List<string>();
            TryDeleteOutputFile(outputPath, ref attempted, ref succeeded, errors);
            if (!string.IsNullOrEmpty(mtlOutputPath) &&
                !string.Equals(mtlOutputPath, outputPath, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteOutputFile(mtlOutputPath, ref attempted, ref succeeded, errors);
            }

            return string.Join("；", errors);
        }

        private static void TryDeleteOutputFile(string path, ref bool attempted, ref bool succeeded, List<string> errors)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return;
            }

            attempted = true;
            try
            {
                File.Delete(path);
                if (File.Exists(path))
                {
                    succeeded = false;
                    errors.Add($"{path} 仍存在");
                }
            }
            catch (Exception ex)
            {
                succeeded = false;
                errors.Add($"{path}：{ex.Message}");
            }
        }

        private static string FormatRulesText(IReadOnlyList<ModelRepairRuleSummary> rules)
        {
            if (rules == null || rules.Count == 0)
            {
                return "未执行删除";
            }

            var parts = new List<string>(rules.Count);
            for (int i = 0; i < rules.Count; i++)
            {
                parts.Add($"{rules[i].DisplayName} {rules[i].RemovedCount} 个");
            }

            return string.Join("、", parts);
        }

        private static ModelRepairResult CreateResult(
            ModelRepairStatus status,
            bool verified,
            AssetItem item,
            string outputPath,
            string mtlOutputPath,
            DateTime repairedAt,
            IReadOnlyList<ModelRepairRuleSummary> rules,
            int totalRemovedCount,
            ModelInspectionReport beforeReport,
            ModelInspectionReport afterReport,
            bool sourceHashVerified,
            bool sourceUnchanged,
            bool cleanupAttempted,
            bool cleanupSucceeded,
            string failureReason,
            string summary)
        {
            return new ModelRepairResult(
                status,
                verified,
                item != null ? item.Id : string.Empty,
                item != null ? item.FileName : string.Empty,
                item != null ? item.FullPath : string.Empty,
                outputPath,
                mtlOutputPath,
                repairedAt,
                item != null ? item.FileSnapshot : null,
                rules,
                totalRemovedCount,
                beforeReport,
                afterReport,
                sourceHashVerified,
                sourceUnchanged,
                cleanupAttempted,
                cleanupSucceeded,
                failureReason,
                summary);
        }
    }
}
