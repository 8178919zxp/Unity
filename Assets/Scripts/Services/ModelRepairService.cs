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

        /// <summary>源 OBJ 解析阶段标记为“无法无损保留”的问题代码（命中任一即阻断自动修复）。</summary>
        private static readonly HashSet<string> FidelityBlockingCodes =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "unsupported_directive",
                "unsupported_smoothing",
                "unsupported_line_element",
                "unsupported_point_element",
                "unsupported_vertex_w",
                "unsupported_vertex_color",
                "unsupported_component",
                "multiple_group_names",
                "root_group_promoted_to_object"
            };

        /// <summary>安全规范化记录（不阻断修复，在预览中作为非阻断提示展示）。</summary>
        private static readonly HashSet<string> SafeNormalizationCodes =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "normalized_smoothing_off",
                "normalized_vertex_w",
                "partial_component",
                "empty_directive_argument"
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
        /// 读取/检测基于临时快照（源 OBJ 与依赖 MTL 同一份字节视图），调用结束即清理快照。
        /// </summary>
        public ModelRepairPreview BuildPreview(AssetItem item, string outputPath, IReadOnlyList<string> selectedRuleIds = null)
        {
            PreviewBuildResult built = BuildPreviewCore(item, outputPath, selectedRuleIds, recheckFile: true, retainSnapshotOnReady: false);
            return built.Preview;
        }

        /// <summary>执行一次完整修复（同步）：门禁复检 → 快照/预览 → 写入新文件 → 重新读取/检测/MTL 校验 → 失败清理。</summary>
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

            // 2. 建立源文件快照并重新构建预览（保留快照用于写入前后一致性校验）。
            PreviewBuildResult built = BuildPreviewCore(item, outputPath, selectedRuleIds, recheckFile: false, retainSnapshotOnReady: true);
            ModelSourceSnapshot snapshot = built.Snapshot;
            ModelRepairResult result;
            try
            {
                result = ExecuteWithBuiltPreview(item, outputPath, repairedAt, built);
            }
            catch (Exception ex)
            {
                string message = $"修复执行时发生异常：{ex.GetType().Name}: {ex.Message}";
                _logging.Add(ModuleName, $"「{TaskName}」失败：「{item.FileName}」{message}", LogResult.Error);
                ModelRepairPreview failedPreview = built.Preview;
                result = CreateResult(
                    ModelRepairStatus.UnexpectedError,
                    false,
                    item,
                    failedPreview != null ? failedPreview.OutputPath : NormalizeOutputForDisplay(outputPath),
                    failedPreview != null ? failedPreview.MaterialLibraryOutputPath : string.Empty,
                    repairedAt,
                    failedPreview != null ? failedPreview.PlannedRules : null,
                    failedPreview != null ? failedPreview.TotalRemovedCount : 0,
                    failedPreview != null ? failedPreview.BeforeReport : null,
                    null,
                    false,
                    true,
                    false,
                    true,
                    message,
                    string.Empty);
            }
            finally
            {
                if (snapshot != null)
                {
                    snapshot.Dispose();
                }
            }

            if (snapshot != null && snapshot.HasResidualFiles)
            {
                result = AppendSnapshotResidual(result, snapshot);
            }

            return result;
        }

        private ModelRepairResult ExecuteWithBuiltPreview(AssetItem item, string outputPath, DateTime repairedAt, PreviewBuildResult built)
        {
            ModelRepairPreview preview = built.Preview;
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
            Dictionary<string, string> baseline = built.BaselineHashes;

            // 3. 写入前再次校验活源文件（源 OBJ 及依赖 MTL）与快照基线一致。
            if (!VerifyLiveAgainstBaseline(baseline, out string changedBeforePath, out string liveErrorBefore))
            {
                string blockedReason = $"写入前检测到源文件发生变化，已阻止修复：{liveErrorBefore}";
                _logging.Add(ModuleName, $"「{TaskName}」已阻止：「{item.FileName}」{blockedReason}", LogResult.Error);
                return CreateResult(
                    ModelRepairStatus.SourceModified,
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
                    false,
                    false,
                    true,
                    blockedReason,
                    string.Empty);
            }

            // 4. 通过现有编解码器注册表写入新文件（默认不覆盖；事务回滚/清理结果结构化返回）。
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
                bool sourceUnchanged = VerifyLiveAgainstBaseline(baseline, out string changedPath, out string liveError);
                if (!sourceUnchanged)
                {
                    status = ModelRepairStatus.SourceModified;
                    reason = $"写入失败且检测到源文件发生变化（{changedPath}）：{reason}";
                }

                bool rollbackAttempted = writeResult != null && writeResult.RollbackAttempted;
                bool rollbackSucceeded = writeResult == null || writeResult.RollbackSucceeded;
                bool originalRestored = writeResult == null || writeResult.OriginalFilesRestored;
                var residual = new List<string>();
                if (writeResult != null)
                {
                    for (int i = 0; i < writeResult.ResidualPaths.Count; i++)
                    {
                        residual.Add(writeResult.ResidualPaths[i]);
                    }
                }

                string detail = writeResult != null ? writeResult.TransactionDetail : string.Empty;
                bool cleanupAttempted = rollbackAttempted;
                bool cleanupSucceeded = rollbackSucceeded && residual.Count == 0;

                string failureReason = $"写入输出文件失败：{reason}";
                if (rollbackAttempted)
                {
                    failureReason += rollbackSucceeded
                        ? "（已回滚本次写入）"
                        : "（回滚失败" + (residual.Count > 0 ? "，可能残留文件：" + JoinPaths(residual) : string.Empty) + "）";
                }
                else if (residual.Count > 0)
                {
                    failureReason += "（可能残留文件：" + JoinPaths(residual) + "）";
                }

                if (!originalRestored)
                {
                    failureReason += "；原有文件未能恢复";
                }

                if (!string.IsNullOrEmpty(detail))
                {
                    failureReason += " 事务详情：" + detail;
                }

                _logging.Add(ModuleName, $"「{TaskName}」失败：「{item.FileName}」{failureReason}", LogResult.Error);
                return CreateResult(
                    status,
                    false,
                    item,
                    outputFull,
                    mtlOutput,
                    repairedAt,
                    preview.PlannedRules,
                    preview.TotalRemovedCount,
                    preview.BeforeReport,
                    null,
                    true,
                    sourceUnchanged,
                    cleanupAttempted,
                    cleanupSucceeded,
                    failureReason,
                    string.Empty,
                    rollbackAttempted,
                    rollbackSucceeded,
                    originalRestored,
                    residual,
                    detail);
            }

            string writtenOutput = string.IsNullOrWhiteSpace(writeResult.OutputPath) ? outputFull : writeResult.OutputPath;
            bool expectsMtl = preview.RepairedDocument != null && preview.RepairedDocument.Materials.Count > 0;
            string writtenMtl = expectsMtl ? mtlOutput : string.Empty;

            // 写入成功后立即记录本次创建文件的身份（长度 + SHA-256），供失败清理前校验，避免误删被外部替换的文件。
            var outputIdentities = new List<ProtectedFileIdentity> { CaptureFileIdentity(writtenOutput) };
            if (!string.IsNullOrEmpty(writtenMtl) &&
                !string.Equals(writtenMtl, writtenOutput, StringComparison.OrdinalIgnoreCase))
            {
                outputIdentities.Add(CaptureFileIdentity(writtenMtl));
            }

            // 5. 修复后重新读取、重新检测、数据一致性、配套 MTL、报告差异校验。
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
                        string mtlFailure;
                        Dictionary<string, ModelVector3> mtlColors;
                        if (!VerifyOutputMaterialLibrary(
                                preview.RepairedDocument,
                                afterRead.Document,
                                preview.MaterialLibraryOutputPath,
                                out mtlFailure,
                                out mtlColors))
                        {
                            verifyFailure = "修复后配套材质库校验失败：" + mtlFailure;
                        }
                        else
                        {
                            // 真实 OBJ 解析器不读取 MTL，重新读取文档中的材质颜色为默认值；
                            // 材质颜色以刚校验通过的输出 MTL 实际 Kd 为准参与完整比较。
                            string documentMismatch;
                            if (!CompareRepairedDocuments(preview.RepairedDocument, afterRead.Document, out documentMismatch, mtlColors))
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
            }
            catch (Exception ex)
            {
                verifyFailure = $"修复后校验发生异常：{ex.GetType().Name}: {ex.Message}";
            }

            bool sourceUnchangedAfterWrite = VerifyLiveAgainstBaseline(baseline, out string changedSourcePath, out string liveErrorAfter);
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
                    writtenMtl,
                    repairedAt,
                    preview,
                    afterReport,
                    sourceUnchanged: false,
                    outputIdentities);
            }

            if (!string.IsNullOrEmpty(verifyFailure))
            {
                return FailAfterWrite(
                    ModelRepairStatus.VerificationFailed,
                    verifyFailure,
                    item,
                    writtenOutput,
                    writtenMtl,
                    repairedAt,
                    preview,
                    afterReport,
                    sourceUnchangedAfterWrite,
                    outputIdentities);
            }

            // 6. 全部校验通过：写入成功结果与日志。
            string rulesText = FormatRulesText(preview.PlannedRules);
            string mtlText = expectsMtl ? $"；配套材质库 {writtenMtl} 已校验通过" : string.Empty;
            string summary = $"修复成功：{rulesText}；输出 {writtenOutput}{mtlText}；修复后重新检测通过（错误 {afterReport.ErrorCount}，警告 {afterReport.WarningCount}，提示 {afterReport.InfoCount}）；源文件与源 MTL 未修改。";
            _logging.Add(
                ModuleName,
                $"「{TaskName}」完成：「{item.FileName}」→「{writtenOutput}」；{rulesText}；问题 {preview.BeforeErrorCount}/{preview.BeforeWarningCount}/{preview.BeforeInfoCount} → {afterReport.ErrorCount}/{afterReport.WarningCount}/{afterReport.InfoCount}（错误/警告/提示）；已重新读取并检测通过，源文件未修改。",
                LogResult.Success);

            return CreateResult(
                ModelRepairStatus.Success,
                true,
                item,
                writtenOutput,
                writtenMtl,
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
            bool sourceUnchanged,
            IReadOnlyList<ProtectedFileIdentity> outputIdentities)
        {
            List<string> residual;
            bool cleanupAttempted;
            bool cleanupSucceeded;
            string cleanupError;
            CleanupOutputs(outputIdentities, out residual, out cleanupAttempted, out cleanupSucceeded, out cleanupError);
            string failureReason = verifyFailure + (cleanupAttempted
                ? (cleanupSucceeded
                    ? "（已清理本次生成的输出文件）"
                    : $"（清理输出文件失败：{cleanupError}）")
                : string.Empty);
            if (cleanupAttempted && !cleanupSucceeded && residual.Count > 0)
            {
                failureReason += " 可能残留文件：" + JoinPaths(residual);
            }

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
                string.Empty,
                false,
                true,
                true,
                residual,
                cleanupError);
        }

        private sealed class PreviewBuildResult
        {
            public ModelRepairPreview Preview;
            public ModelSourceSnapshot Snapshot;
            public Dictionary<string, string> BaselineHashes;
        }

        private PreviewBuildResult PreviewOnly(ModelRepairPreview preview)
        {
            return new PreviewBuildResult { Preview = preview };
        }

        private PreviewBuildResult AbortWithSnapshot(ModelSourceSnapshot snapshot, ModelRepairPreview preview)
        {
            if (snapshot != null)
            {
                snapshot.Dispose();
                if (snapshot.HasResidualFiles)
                {
                    preview = AppendPreviewNote(preview, "另：临时读取快照清理失败，可能残留：" + JoinPaths(snapshot.ResidualPaths));
                }
            }

            return new PreviewBuildResult { Preview = preview };
        }

        private static ModelRepairPreview AppendPreviewNote(ModelRepairPreview preview, string note)
        {
            if (preview == null || string.IsNullOrEmpty(note))
            {
                return preview;
            }

            string reason = string.IsNullOrEmpty(preview.BlockingReason) ? note : preview.BlockingReason + "（" + note + "）";
            return new ModelRepairPreview(
                preview.AssetId,
                preview.FileName,
                preview.SourcePath,
                preview.OutputPath,
                preview.Snapshot,
                preview.Status,
                reason,
                preview.BeforeReport,
                preview.PlannedRules,
                preview.TotalRemovedCount,
                preview.Warnings,
                preview.SourceDocument,
                preview.RepairedDocument,
                preview.MaterialLibraryOutputPath);
        }

        private static ModelRepairPreview AppendPreviewWarning(ModelRepairPreview preview, string warning)
        {
            if (preview == null || string.IsNullOrEmpty(warning))
            {
                return preview;
            }

            var warnings = new List<string>();
            for (int i = 0; i < preview.Warnings.Count; i++)
            {
                warnings.Add(preview.Warnings[i]);
            }

            warnings.Add(warning);
            return new ModelRepairPreview(
                preview.AssetId,
                preview.FileName,
                preview.SourcePath,
                preview.OutputPath,
                preview.Snapshot,
                preview.Status,
                preview.BlockingReason,
                preview.BeforeReport,
                preview.PlannedRules,
                preview.TotalRemovedCount,
                warnings.AsReadOnly(),
                preview.SourceDocument,
                preview.RepairedDocument,
                preview.MaterialLibraryOutputPath);
        }

        private static ModelRepairResult AppendSnapshotResidual(ModelRepairResult result, ModelSourceSnapshot snapshot)
        {
            var residual = new List<string>();
            for (int i = 0; i < result.ResidualPaths.Count; i++)
            {
                residual.Add(result.ResidualPaths[i]);
            }

            for (int i = 0; i < snapshot.ResidualPaths.Count; i++)
            {
                if (!residual.Contains(snapshot.ResidualPaths[i]))
                {
                    residual.Add(snapshot.ResidualPaths[i]);
                }
            }

            string detail = result.TransactionDetail;
            string snapshotNote = "临时读取快照清理失败，可能残留：" + JoinPaths(snapshot.ResidualPaths);
            if (!string.IsNullOrEmpty(snapshot.CleanupError))
            {
                snapshotNote += "（" + snapshot.CleanupError + "）";
            }

            detail = string.IsNullOrEmpty(detail) ? snapshotNote : detail + "；" + snapshotNote;
            string failureReason = result.FailureReason;
            string summary = result.Summary;
            if (!string.IsNullOrEmpty(failureReason))
            {
                failureReason += "；" + snapshotNote;
            }
            else if (!string.IsNullOrEmpty(summary))
            {
                summary += "；" + snapshotNote;
            }
            else
            {
                failureReason = snapshotNote;
            }

            return new ModelRepairResult(
                result.Status,
                result.Verified,
                result.AssetId,
                result.FileName,
                result.SourcePath,
                result.OutputPath,
                result.MaterialLibraryOutputPath,
                result.RepairedAt,
                result.Snapshot,
                result.Rules,
                result.TotalRemovedCount,
                result.BeforeReport,
                result.AfterReport,
                result.SourceHashVerified,
                result.SourceUnchanged,
                result.CleanupAttempted,
                result.CleanupSucceeded,
                failureReason,
                summary,
                result.WriteRollbackAttempted,
                result.WriteRollbackSucceeded,
                result.OriginalFilesRestored,
                residual.AsReadOnly(),
                detail);
        }

        private PreviewBuildResult BuildPreviewCore(
            AssetItem item,
            string outputPath,
            IReadOnlyList<string> selectedRuleIds,
            bool recheckFile,
            bool retainSnapshotOnReady)
        {
            string displayOutput = NormalizeOutputForDisplay(outputPath);

            // 1. 请求与素材校验。
            if (item == null)
            {
                return PreviewOnly(BlockedPreview(
                    ModelRepairStatus.InvalidRequest,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "未选择素材文件，请先在列表中选择一条记录后再执行修复。"));
            }

            if (item.ModuleType != ModuleType.Model3D)
            {
                return PreviewOnly(BlockedPreview(
                    ModelRepairStatus.InvalidRequest,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "所选素材不属于 3D 模型模块，无法执行 OBJ 修复。"));
            }

            if (item.FileSnapshot == null)
            {
                return PreviewOnly(BlockedPreview(
                    ModelRepairStatus.FileCheckFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "未记录导入时的文件快照，无法复检原文件状态；请移除该记录后重新导入，再执行修复。"));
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
                    return PreviewOnly(BlockedPreview(
                        ModelRepairStatus.FileCheckFailed,
                        item,
                        displayOutput,
                        null,
                        null,
                        0,
                        null,
                        $"复检文件状态时发生异常：{ex.GetType().Name}: {ex.Message}"));
                }

                if (recheck == null || !recheck.IsValid)
                {
                    string reason = recheck != null && !string.IsNullOrWhiteSpace(recheck.Message)
                        ? recheck.Message
                        : "文件状态复检未通过，无法确认原文件状态。";
                    return PreviewOnly(BlockedPreview(
                        ModelRepairStatus.FileCheckFailed,
                        item,
                        displayOutput,
                        null,
                        null,
                        0,
                        null,
                        reason));
                }
            }

            // 3. 格式识别与修复规则格式支持。
            if (!_codecRegistry.TryGetByExtension(item.Extension, out IModelCodec codec) ||
                codec == null ||
                !codec.Capabilities.Has(ModelCapabilities.Read) ||
                !codec.CanRead(item.Extension))
            {
                string formatName = string.IsNullOrWhiteSpace(item.FormatName) ? "该格式" : item.FormatName;
                return PreviewOnly(BlockedPreview(
                    ModelRepairStatus.UnsupportedFormat,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    $"当前版本暂不支持 {formatName}（{item.Extension}）格式的自动修复，目前仅支持 OBJ 模型。"));
            }

            IReadOnlyList<IModelRepairRule> availableRules;
            if (!_ruleRegistry.TryGetRules(codec.FormatId, out availableRules) ||
                availableRules == null ||
                availableRules.Count == 0)
            {
                string formatName = string.IsNullOrWhiteSpace(item.FormatName) ? codec.FormatId : item.FormatName;
                return PreviewOnly(BlockedPreview(
                    ModelRepairStatus.UnsupportedFormat,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    $"当前版本暂不支持 {formatName}（{item.Extension}）格式的自动修复，目前仅支持 OBJ 模型。"));
            }

            // 4. 建立源文件一致性快照（源 OBJ 复制到临时目录并校验复制期间未变化）；
            //    后续 Read / Inspect / 规则应用 / 写入全部基于同一份快照。
            ModelSourceSnapshot snapshot = ModelSourceSnapshot.TryCreateObj(item.FullPath, out string snapshotError);
            if (snapshot == null)
            {
                return PreviewOnly(BlockedPreview(
                    ModelRepairStatus.FileCheckFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    snapshotError));
            }

            ModelReadResult readResult;
            try
            {
                readResult = _codecRegistry.Read(snapshot.SnapshotObjPath);
            }
            catch (Exception ex)
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.ReadFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    $"读取模型时发生异常：{ex.GetType().Name}: {ex.Message}"));
            }

            if (readResult == null)
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.ReadFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "读取模型未返回结果。"));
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
                return AbortWithSnapshot(snapshot, BlockedPreview(status, item, displayOutput, null, null, 0, null, message));
            }

            ModelDocument sourceDocument = readResult.Document;
            // 文档来源回写为原始源文件路径（供写入器源文件保护与结果展示使用）。
            sourceDocument.SourcePath = item.FullPath;

            // 4b. 依赖 MTL 一并纳入同一份快照，并再次确认活源文件未发生变化。
            string sourceDir = Path.GetDirectoryName(item.FullPath) ?? string.Empty;
            if (!snapshot.AttachMaterialLibraries(sourceDocument.MaterialLibraryReferences, sourceDir, out string mtlSnapshotError))
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.FileCheckFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "建立源材质库快照失败：" + mtlSnapshotError,
                    sourceDocument));
            }

            if (!snapshot.VerifyLiveUnchanged(out _, out string liveError))
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.FileCheckFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "读取源文件期间源文件发生变化：" + liveError,
                    sourceDocument));
            }

            // 5. 获取修复前完整检测报告（基于同一快照，文件路径映射回原始源文件）。
            ModelInspectionReport beforeReport;
            try
            {
                beforeReport = _codecRegistry.Inspect(snapshot.SnapshotObjPath);
            }
            catch (Exception ex)
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.InspectionFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    $"检测模型时发生异常：{ex.GetType().Name}: {ex.Message}",
                    sourceDocument));
            }

            if (beforeReport == null)
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.InspectionFailed,
                    item,
                    displayOutput,
                    null,
                    null,
                    0,
                    null,
                    "检测器未返回检测报告，无法安全执行修复。",
                    sourceDocument));
            }

            beforeReport = beforeReport.WithFilePath(item.FullPath);

            if (!beforeReport.InspectionSupported || beforeReport.ErrorCode == ModelErrorCode.UnexpectedError)
            {
                string message = string.IsNullOrWhiteSpace(beforeReport.Summary)
                    ? "检测未成功完成，无法安全执行修复。"
                    : beforeReport.Summary;
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.InspectionFailed,
                    item,
                    displayOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    message,
                    sourceDocument));
            }

            if (beforeReport.ErrorCount > 0)
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.InspectionFailed,
                    item,
                    displayOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    $"模型存在 {beforeReport.ErrorCount} 个检测错误，当前自动修复仅处理未使用数据类问题，请先处理错误后再执行修复。",
                    sourceDocument));
            }

            // 5a. 数据保真校验（必须在规则执行与写入前阻断，不能等写出后才发现丢失）：
            //   - 源 OBJ 解析阶段标记为无法无损保留的特性；
            //   - 源材质库（mtllib 实际指向的 MTL）内容与 OBJ 材质的一致性，并将源 Kd 合并入工作文档。
            var fidelityNotes = new List<string>();
            string objFidelityError = CheckObjFidelity(beforeReport, fidelityNotes);
            if (objFidelityError != null)
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.FidelityLoss,
                    item,
                    displayOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    objFidelityError,
                    sourceDocument));
            }

            string mtlFidelityError = ApplyMaterialLibraryFidelity(sourceDocument, snapshot, out List<string> mtlNotes);
            if (mtlFidelityError != null)
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.FidelityLoss,
                    item,
                    displayOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    mtlFidelityError,
                    sourceDocument));
            }

            if (mtlNotes != null && mtlNotes.Count > 0)
            {
                fidelityNotes.AddRange(mtlNotes);
            }

            // 5b. 纹理引用硬阻断（服务层独立保护，不依赖 UI 警告；写入器同样硬拒绝）。
            string textureBlock = CheckDocumentTextures(sourceDocument, "源模型");
            if (textureBlock != null)
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.WriterIncompatible,
                    item,
                    displayOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    textureBlock,
                    sourceDocument));
            }

            // 6. 解析选中的修复规则（保持注册表固定顺序）。
            List<IModelRepairRule> selectedRules = SelectRules(availableRules, selectedRuleIds, out string ruleSelectionError);
            if (ruleSelectionError != null)
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.InvalidRequest,
                    item,
                    displayOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    ruleSelectionError,
                    sourceDocument));
            }

            // 7. 输出路径预检。
            string normalizedOutput = displayOutput;
            ModelRepairStatus outputStatus;
            string outputError;
            if (!ValidateOutputPath(item.FullPath, outputPath, sourceDocument, out normalizedOutput, out outputStatus, out outputError))
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    outputStatus,
                    item,
                    normalizedOutput,
                    beforeReport,
                    null,
                    0,
                    null,
                    outputError,
                    sourceDocument));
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
                    return AbortWithSnapshot(snapshot, BlockedPreview(
                        ModelRepairStatus.RuleFailed,
                        item,
                        normalizedOutput,
                        beforeReport,
                        plannedRules.AsReadOnly(),
                        totalRemoved,
                        null,
                        $"修复规则「{rule.DisplayName}」（{rule.RuleId}）执行异常：{ex.GetType().Name}: {ex.Message}",
                        sourceDocument));
                }

                if (ruleResult == null || !ruleResult.Success || ruleResult.Document == null)
                {
                    string detail = ruleResult != null && !string.IsNullOrWhiteSpace(ruleResult.Message)
                        ? ruleResult.Message
                        : "规则未返回有效结果。";
                    return AbortWithSnapshot(snapshot, BlockedPreview(
                        ModelRepairStatus.RuleFailed,
                        item,
                        normalizedOutput,
                        beforeReport,
                        plannedRules.AsReadOnly(),
                        totalRemoved,
                        null,
                        $"修复规则「{rule.DisplayName}」（{rule.RuleId}）执行失败：{detail}",
                        sourceDocument));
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
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.NoChanges,
                    item,
                    normalizedOutput,
                    beforeReport,
                    plannedRules.AsReadOnly(),
                    0,
                    null,
                    "未发现可自动修复的问题（未使用顶点/UV/法线均为 0），不会生成修复文件。",
                    sourceDocument));
            }

            // 9. 非阻断提示（安全规范化记录、预期报告变化、写入器规范化、未修复问题）。
            var warnings = new List<string>();
            AppendRepairWarnings(warnings, sourceDocument, workingDocument, beforeReport, fidelityNotes);

            // 10. 写入器文档兼容性预检（不修改写入器；实际写出仍由写入器再次校验）。
            string compatibilityError = ValidateDocumentForObjWriter(workingDocument);
            if (compatibilityError != null)
            {
                return AbortWithSnapshot(snapshot, BlockedPreview(
                    ModelRepairStatus.WriterIncompatible,
                    item,
                    normalizedOutput,
                    beforeReport,
                    plannedRules.AsReadOnly(),
                    totalRemoved,
                    warnings.AsReadOnly(),
                    "当前 OBJ 写入器无法无损写出修复后的模型：" + compatibilityError,
                    sourceDocument));
            }

            string mtlOutput = workingDocument.Materials.Count > 0
                ? Path.Combine(Path.GetDirectoryName(normalizedOutput) ?? string.Empty, Path.GetFileNameWithoutExtension(normalizedOutput) + ".mtl")
                : string.Empty;

            ModelRepairPreview readyPreview = new ModelRepairPreview(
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

            var baseline = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> pair in snapshot.BaselineHashes)
            {
                baseline[pair.Key] = pair.Value;
            }

            if (retainSnapshotOnReady)
            {
                return new PreviewBuildResult
                {
                    Preview = readyPreview,
                    Snapshot = snapshot,
                    BaselineHashes = baseline
                };
            }

            snapshot.Dispose();
            if (snapshot.HasResidualFiles)
            {
                readyPreview = AppendPreviewWarning(
                    readyPreview,
                    "临时读取快照清理失败，可能残留：" + JoinPaths(snapshot.ResidualPaths) +
                    (string.IsNullOrEmpty(snapshot.CleanupError) ? string.Empty : "（" + snapshot.CleanupError + "）"));
            }

            return new PreviewBuildResult { Preview = readyPreview };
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
            ModelInspectionReport beforeReport,
            IReadOnlyList<string> fidelityNotes)
        {
            warnings.Add("写入器会规范化注释、空行、空白、负索引写法与浮点文本表示（不改变几何、索引与属性语义）；以下说明多项安全规范化与数据保真处理。");
            if (fidelityNotes != null)
            {
                for (int i = 0; i < fidelityNotes.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(fidelityNotes[i]) && !warnings.Contains(fidelityNotes[i]))
                    {
                        warnings.Add(fidelityNotes[i]);
                    }
                }
            }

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
                warnings.Add("写入器将生成配套 MTL（仅 newmtl/Kd）并在输出 OBJ 写入新的 mtllib；原 mtllib 引用写法与源 MTL 注释/额外记录不会保留（源 MTL 仅含 newmtl/Kd 时已校验并保留材质名称与 Kd），重新检测时 mtllib 相关提示（materials_without_mtllib/mtllib_without_materials/mtl_not_parsed）可能变化，属于预期规范化。");
            }
            else if (source.MaterialLibraryReferences.Count > 0)
            {
                warnings.Add("源文件无材质但声明了 mtllib 引用；写入器不会写出原 mtllib，mtllib_without_materials/mtl_not_parsed 等提示可能消失，属于预期规范化。");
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

            string fileNameError;
            if (!PathRealPathHelper.ValidateFileName(Path.GetFileName(fullOutput), out fileNameError))
            {
                error = $"输出文件名非法：{fileNameError}";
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
                // 按系统真实路径比较，防止通过符号链接、目录联接（junction）或 8.3 短名绕过源文件/源目录保护。
                if (PathRealPathHelper.AreSamePath(fullOutput, fullSource))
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
                    if (PathRealPathHelper.IsSameOrInsideDirectory(outputDir, sourceDir))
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

                string mtlNameError;
                if (!PathRealPathHelper.ValidateFileName(mtlName, out mtlNameError))
                {
                    error = $"配套材质库文件名非法：{mtlNameError}";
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

        // ------------------------------------------------------------------ 数据保真校验（P2-05 / P3-04）

        /// <summary>
        /// 检查解析阶段记录的数据保真问题：
        /// - 命中无法无损保留的代码（顶点颜色、非单位 w、vt/vn 多余分量、s 平滑组、l/p 元素、未知指令、
        ///   一行多组名、根级 g）→ 返回阻断原因并列出具体问题（保守策略，不在写入后才发现丢失）；
        /// - 安全规范化标记（s off/s 0、w=1、单分量 vt、空参数指令等）仅记录为提示，不阻断。
        /// </summary>
        private static string CheckObjFidelity(ModelInspectionReport report, List<string> notes)
        {
            if (report == null)
            {
                return null;
            }

            var blockingMessages = new List<string>();
            var blockingCodes = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < report.Issues.Count; i++)
            {
                ModelInspectionIssue issue = report.Issues[i];
                if (issue == null)
                {
                    continue;
                }

                if (FidelityBlockingCodes.Contains(issue.Code))
                {
                    if (seen.Add(issue.Code))
                    {
                        blockingCodes.Add(issue.Code);
                    }

                    if (blockingMessages.Count < 8 && !blockingMessages.Contains(issue.Message))
                    {
                        blockingMessages.Add(issue.Message);
                    }
                }
                else if (SafeNormalizationCodes.Contains(issue.Code))
                {
                    string note = "【" + issue.Code + "】" + issue.Message;
                    if (notes != null && notes.Count < 8 && !notes.Contains(note))
                    {
                        notes.Add(note);
                    }
                }
            }

            if (blockingMessages.Count == 0)
            {
                return null;
            }

            return "源模型包含当前无法无损保留的 OBJ 特性（" + string.Join("、", blockingCodes) + "），已阻止自动修复：" +
                   string.Join("；", blockingMessages) +
                   "。当前版本仅支持可无损往返的 OBJ 网格子集；上述内容在写出时会丢失，因此不允许修复。";
        }

        /// <summary>
        /// 源材质库保真校验与 Kd 合并：
        /// - 对源 OBJ 的 mtllib 实际指向且存在的每个 MTL，使用最小 MTL 读取器严格解析（仅 newmtl + Kd）；
        ///   包含 map_Kd/Ks/Ka/Ns/d/illum 等任何不支持指令或格式错误 → 阻断（无法保证源 MTL 无损保留）；
        /// - 多个 MTL 对同一材质定义不同 Kd → 阻断；
        /// - MTL 中定义的材质集合必须与 OBJ 使用的材质集合完全一致：额外材质无法保留 → 阻断；缺失定义无法确认原始参数 → 阻断；
        /// - 全部通过时把源 MTL 的 Kd 合并到源文档材质（规则深拷贝会保留），使输出 MTL 保留源材质颜色。
        /// mtllib 引用但文件不存在的项按既有规范化处理（不阻断，由写入器重新生成最小 MTL）。
        /// </summary>
        private static string ApplyMaterialLibraryFidelity(ModelDocument sourceDocument, ModelSourceSnapshot snapshot, out List<string> notes)
        {
            notes = new List<string>();
            if (sourceDocument == null)
            {
                return null;
            }

            var kdByName = new Dictionary<string, ModelVector3>(StringComparer.Ordinal);
            var sourceMtlNames = new HashSet<string>(StringComparer.Ordinal);
            string sourceDir = Path.GetDirectoryName(sourceDocument.SourcePath ?? string.Empty) ?? string.Empty;
            string mergedFiles = string.Empty;

            for (int i = 0; i < sourceDocument.MaterialLibraryReferences.Count; i++)
            {
                string reference = sourceDocument.MaterialLibraryReferences[i];
                if (string.IsNullOrWhiteSpace(reference))
                {
                    continue;
                }

                string fullReference;
                try
                {
                    string candidate = Path.IsPathRooted(reference) ? reference : Path.Combine(sourceDir, reference);
                    fullReference = Path.GetFullPath(candidate);
                }
                catch (Exception)
                {
                    continue;
                }

                if (!File.Exists(fullReference))
                {
                    continue; // 引用的材质库文件不存在：不涉及原 MTL 内容丢失，沿用既有规范化
                }

                string readPath = fullReference;
                if (snapshot != null && snapshot.TryGetSnapshotPath(fullReference, out string snapshotPath) && !string.IsNullOrEmpty(snapshotPath))
                {
                    readPath = snapshotPath;
                }

                ObjMtlReadResult mtlRead = ObjMtlReader.Read(readPath);
                if (!mtlRead.Success || mtlRead.Document == null)
                {
                    return $"源材质库「{Path.GetFileName(fullReference)}」包含当前无法无损保留的内容（{mtlRead.ErrorCode}）：{mtlRead.Message} " +
                           "当前修复仅支持仅含 newmtl 与 Kd 的 MTL 子集，写出时无法保留贴图/光照/透明度等属性，已阻止自动修复。";
                }

                for (int mi = 0; mi < mtlRead.Document.Materials.Count; mi++)
                {
                    ObjMtlMaterial mtlMaterial = mtlRead.Document.Materials[mi];
                    sourceMtlNames.Add(mtlMaterial.Name);
                    if (kdByName.TryGetValue(mtlMaterial.Name, out ModelVector3 existing))
                    {
                        if (existing.X != mtlMaterial.DiffuseColor.X ||
                            existing.Y != mtlMaterial.DiffuseColor.Y ||
                            existing.Z != mtlMaterial.DiffuseColor.Z)
                        {
                            return $"多个源材质库对材质「{mtlMaterial.Name}」定义了不同的 Kd，无法确认原始材质参数，已阻止自动修复。";
                        }
                    }
                    else
                    {
                        kdByName[mtlMaterial.Name] = mtlMaterial.DiffuseColor;
                    }
                }

                mergedFiles = string.IsNullOrEmpty(mergedFiles)
                    ? Path.GetFileName(fullReference)
                    : mergedFiles + "、" + Path.GetFileName(fullReference);
            }

            if (sourceMtlNames.Count == 0)
            {
                return null;
            }

            var docNames = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < sourceDocument.Materials.Count; i++)
            {
                ModelMaterial material = sourceDocument.Materials[i];
                if (material == null)
                {
                    return $"源模型材质 #{i} 为空，无法确认与源材质库的对应关系。";
                }

                if (!docNames.Add(material.Name))
                {
                    return $"源模型材质名称重复「{material.Name}」，无法确认与源材质库的对应关系。";
                }
            }

            foreach (string mtlName in sourceMtlNames)
            {
                if (!docNames.Contains(mtlName))
                {
                    return $"源材质库（{mergedFiles}）包含 OBJ 未引用的额外材质「{mtlName}」，当前修复只重写 OBJ 使用的材质，无法原样保留额外材质定义，已阻止自动修复。";
                }
            }

            for (int i = 0; i < sourceDocument.Materials.Count; i++)
            {
                ModelMaterial material = sourceDocument.Materials[i];
                if (!kdByName.TryGetValue(material.Name, out ModelVector3 kd))
                {
                    return $"OBJ 使用的材质「{material.Name}」在源材质库（{mergedFiles}）中缺少 newmtl/Kd 定义，无法确认原始材质参数，已阻止自动修复。";
                }

                material.DiffuseColor = new ModelVector3(kd.X, kd.Y, kd.Z);
            }

            notes.Add($"已校验源材质库（{mergedFiles}，仅 newmtl/Kd 子集）并将 {sourceDocument.Materials.Count} 个材质的 Kd 保留到输出 MTL。");
            return null;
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

            string textureBlock = CheckDocumentTextures(document, "修复后的模型");
            if (textureBlock != null)
            {
                return textureBlock;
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

        /// <summary>
        /// 纹理引用硬阻断：只要文档含纹理列表或任一材质引用纹理（当前 OBJ 写入器不导出纹理与贴图，
        /// 无法保证纹理信息保真），服务层即阻止修复，独立于 UI 警告。
        /// </summary>
        private static string CheckDocumentTextures(ModelDocument document, string label)
        {
            if (document == null)
            {
                return null;
            }

            if (document.Textures.Count > 0)
            {
                return $"{label}包含 {document.Textures.Count} 个纹理引用（当前 OBJ 写入器不导出纹理与贴图，无法无损写出），已阻止自动修复。";
            }

            for (int i = 0; i < document.Materials.Count; i++)
            {
                ModelMaterial material = document.Materials[i];
                if (material != null && material.DiffuseTextureIndex >= 0)
                {
                    return $"{label}材质 #{i}（{material.Name}）引用了纹理（DiffuseTextureIndex={material.DiffuseTextureIndex}；当前 OBJ 写入器不导出纹理与贴图，无法无损写出），已阻止自动修复。";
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

        // ------------------------------------------------------------------ 源文件保护与输出文件身份

        private sealed class ProtectedFileIdentity
        {
            public string Path;
            public bool Available;
            public long Length;
            public string Sha256;
            public string Detail;
        }

        private static bool VerifyLiveAgainstBaseline(
            IReadOnlyDictionary<string, string> baseline,
            out string changedPath,
            out string error)
        {
            changedPath = string.Empty;
            error = null;
            if (baseline == null || baseline.Count == 0)
            {
                error = "未记录源文件基线哈希，无法校验源文件状态。";
                return false;
            }

            foreach (KeyValuePair<string, string> pair in baseline)
            {
                try
                {
                    if (!File.Exists(pair.Key))
                    {
                        changedPath = pair.Key;
                        error = $"源文件不存在：{pair.Key}";
                        return false;
                    }

                    string actual = ComputeSha256(pair.Key);
                    if (!string.Equals(actual, pair.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        changedPath = pair.Key;
                        error = $"源文件内容已变化：{pair.Key}";
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    changedPath = pair.Key;
                    error = $"无法读取源文件状态（{pair.Key}）：{ex.Message}";
                    return false;
                }
            }

            return true;
        }

        /// <summary>记录本次写入成功后输出文件的身份（长度 + SHA-256）；无法读取时 Available=false 并记录原因。</summary>
        private static ProtectedFileIdentity CaptureFileIdentity(string path)
        {
            var identity = new ProtectedFileIdentity { Path = path ?? string.Empty };
            if (string.IsNullOrEmpty(path))
            {
                identity.Detail = "输出路径为空";
                return identity;
            }

            try
            {
                if (!File.Exists(path))
                {
                    identity.Detail = "写入成功后未找到输出文件";
                    return identity;
                }

                identity.Length = new FileInfo(path).Length;
                identity.Sha256 = ComputeSha256ForIdentity(path);
                identity.Available = true;
            }
            catch (Exception ex)
            {
                identity.Available = false;
                identity.Detail = $"{ex.GetType().Name}: {ex.Message}";
            }

            return identity;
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

        private static string ComputeSha256ForIdentity(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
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

        private static string JoinPaths(IReadOnlyList<string> paths)
        {
            if (paths == null || paths.Count == 0)
            {
                return "（路径未记录）";
            }

            var list = new List<string>();
            for (int i = 0; i < paths.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(paths[i]) && !list.Contains(paths[i]))
                {
                    list.Add(paths[i]);
                }
            }

            return list.Count == 0 ? "（路径未记录）" : string.Join("；", list);
        }

        // ------------------------------------------------------------------ 修复后校验

        /// <summary>
        /// 修复前后完整文档一致性比较（供修复校验与自动化测试复用）：
        /// 覆盖网格结构、顶点/UV/法线、面索引与属性、MaterialIndex、材质名称/漫反射颜色/纹理引用索引、
        /// 纹理明细、节点名称/父子关系/关联网格索引；允许写入器已知规范化（网格名称、源路径、空数组与全 -1 等价）。
        /// </summary>
        public static bool CompareDocumentsForVerification(ModelDocument expected, ModelDocument actual, out string error)
        {
            return CompareRepairedDocuments(expected, actual, out error);
        }

        private static bool CompareRepairedDocuments(
            ModelDocument expected,
            ModelDocument actual,
            out string error,
            IReadOnlyDictionary<string, ModelVector3> actualMaterialColors = null)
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

                // Node.MeshIndex：期望值 >=0 时必须一致；期望为 -1（未指定关联）时允许重新读取得到 -1 或 0。
                if (a.MeshIndex >= 0)
                {
                    if (a.MeshIndex != b.MeshIndex)
                    {
                        error = $"层级节点 #{i}（{a.Name}）关联网格索引不一致（期望 {a.MeshIndex}，实际 {b.MeshIndex}）。";
                        return false;
                    }
                }
                else if (b.MeshIndex != -1 && b.MeshIndex != 0)
                {
                    error = $"层级节点 #{i}（{a.Name}）关联网格索引不一致（期望未指定，实际 {b.MeshIndex}）。";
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

                ModelVector3 actualColor = b.DiffuseColor;
                if (actualMaterialColors != null && actualMaterialColors.TryGetValue(a.Name, out ModelVector3 mtlColor))
                {
                    actualColor = mtlColor;
                }

                if (a.DiffuseColor.X != actualColor.X ||
                    a.DiffuseColor.Y != actualColor.Y ||
                    a.DiffuseColor.Z != actualColor.Z)
                {
                    error = $"材质 #{i}（{a.Name}）漫反射颜色不一致（期望 {a.DiffuseColor}，实际 {actualColor}）。";
                    return false;
                }

                if (a.DiffuseTextureIndex != b.DiffuseTextureIndex)
                {
                    error = $"材质 #{i}（{a.Name}）纹理引用索引不一致（期望 {a.DiffuseTextureIndex}，实际 {b.DiffuseTextureIndex}）。";
                    return false;
                }
            }

            if (expected.Textures.Count != actual.Textures.Count)
            {
                error = $"纹理数量不一致（期望 {expected.Textures.Count}，实际 {actual.Textures.Count}）。";
                return false;
            }

            for (int i = 0; i < expected.Textures.Count; i++)
            {
                ModelTexture a = expected.Textures[i];
                ModelTexture b = actual.Textures[i];
                if (a == null || b == null)
                {
                    error = $"纹理 #{i} 为空。";
                    return false;
                }

                if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal) ||
                    !string.Equals(a.Path, b.Path, StringComparison.Ordinal) ||
                    a.IsEmbedded != b.IsEmbedded)
                {
                    error = $"纹理 #{i} 明细不一致（期望 名称「{a.Name}」路径「{a.Path}」嵌入={a.IsEmbedded}，实际 名称「{b.Name}」路径「{b.Path}」嵌入={b.IsEmbedded}）。";
                    return false;
                }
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

        /// <summary>
        /// 校验配套材质库是否与修复后文档构成完整交付单元：
        /// - 文档无材质：输出 OBJ 不得含任何 mtllib 引用，重新读取也不得出现材质；
        /// - 文档有材质：输出 OBJ 的 mtllib 必须且只能是预期输出 MTL 文件名；MTL 文件必须存在且通过最小 MTL 严格解析
        ///   （仅支持 newmtl + Kd）；材质数量、名称、顺序、Kd 数值必须与修复后文档完全一致；
        ///   输出 OBJ 中 usemtl 形成的材质序列必须与 MTL 定义一致（所有引用均可对应）。
        /// </summary>
        private static bool VerifyOutputMaterialLibrary(
            ModelDocument repairedDocument,
            ModelDocument rereadDocument,
            string expectedMtlPath,
            out string error,
            out Dictionary<string, ModelVector3> verifiedColors)
        {
            error = null;
            verifiedColors = new Dictionary<string, ModelVector3>(StringComparer.Ordinal);
            if (rereadDocument == null)
            {
                error = "缺少重新读取的输出文档。";
                return false;
            }

            int expectedCount = repairedDocument != null ? repairedDocument.Materials.Count : 0;
            if (expectedCount == 0)
            {
                if (rereadDocument.MaterialLibraryReferences.Count > 0)
                {
                    error = "修复后文档无材质，但输出 OBJ 声明了 mtllib 引用：" + string.Join("、", rereadDocument.MaterialLibraryReferences);
                    return false;
                }

                if (rereadDocument.Materials.Count > 0)
                {
                    error = $"修复后文档无材质，但重新读取的输出 OBJ 出现 {rereadDocument.Materials.Count} 个材质定义。";
                    return false;
                }

                return true;
            }

            string expectedMtlName = string.IsNullOrEmpty(expectedMtlPath) ? string.Empty : Path.GetFileName(expectedMtlPath);
            if (expectedMtlName.Length == 0)
            {
                error = "修复后文档含材质，但缺少预期配套 MTL 路径。";
                return false;
            }

            // 1. 输出 OBJ 只能引用预期输出 MTL。
            if (rereadDocument.MaterialLibraryReferences.Count != 1 ||
                !string.Equals((rereadDocument.MaterialLibraryReferences[0] ?? string.Empty).Trim(), expectedMtlName, StringComparison.Ordinal))
            {
                string actual = rereadDocument.MaterialLibraryReferences.Count == 0
                    ? "无"
                    : string.Join("、", rereadDocument.MaterialLibraryReferences);
                error = $"输出 OBJ 的 mtllib 引用必须且只能是预期配套材质库「{expectedMtlName}」，实际：{actual}。";
                return false;
            }

            // 2. MTL 必须存在、可读且通过最小 MTL 严格解析。
            if (Directory.Exists(expectedMtlPath))
            {
                error = $"配套 MTL 路径是目录：{expectedMtlPath}";
                return false;
            }

            if (!File.Exists(expectedMtlPath))
            {
                error = $"配套 MTL 文件不存在：{expectedMtlPath}";
                return false;
            }

            ObjMtlReadResult mtlRead = ObjMtlReader.Read(expectedMtlPath);
            if (!mtlRead.Success || mtlRead.Document == null)
            {
                error = $"配套 MTL 校验失败（{mtlRead.ErrorCode}）：{mtlRead.Message}";
                return false;
            }

            // 3. 材质数量、名称、顺序与 Kd 数值必须与修复后文档一致。
            List<ObjMtlMaterial> mtlMaterials = mtlRead.Document.Materials;
            if (mtlMaterials.Count != expectedCount)
            {
                error = $"配套 MTL 材质数量（{mtlMaterials.Count}）与修复后文档材质数量（{expectedCount}）不一致。";
                return false;
            }

            for (int i = 0; i < expectedCount; i++)
            {
                ModelMaterial expected = repairedDocument.Materials[i];
                ObjMtlMaterial actual = mtlMaterials[i];
                if (expected == null)
                {
                    error = $"修复后文档材质 #{i} 为空。";
                    return false;
                }

                if (actual == null || !string.Equals(actual.Name, expected.Name, StringComparison.Ordinal))
                {
                    error = $"配套 MTL 材质 #{i} 名称不一致（期望「{expected.Name}」，实际「{(actual != null ? actual.Name : "缺失")}」）。";
                    return false;
                }

                if (actual.DiffuseColor.X != expected.DiffuseColor.X ||
                    actual.DiffuseColor.Y != expected.DiffuseColor.Y ||
                    actual.DiffuseColor.Z != expected.DiffuseColor.Z)
                {
                    error = $"配套 MTL 材质 #{i}（{expected.Name}）的 Kd 数值不一致（期望 {expected.DiffuseColor}，实际 {actual.DiffuseColor}）。";
                    return false;
                }

                verifiedColors[expected.Name] = actual.DiffuseColor;
            }

            // 4. 输出 OBJ 的 usemtl 引用序列必须与 MTL 定义一致（所有材质引用均可对应）。
            if (rereadDocument.Materials.Count != mtlMaterials.Count)
            {
                error = $"输出 OBJ 的 usemtl 材质数量（{rereadDocument.Materials.Count}）与配套 MTL 材质数量（{mtlMaterials.Count}）不一致（存在无法对应的 usemtl 或漏写材质）。";
                return false;
            }

            for (int i = 0; i < mtlMaterials.Count; i++)
            {
                ModelMaterial used = rereadDocument.Materials[i];
                if (used == null || !string.Equals(used.Name, mtlMaterials[i].Name, StringComparison.Ordinal))
                {
                    error = $"输出 OBJ 的 usemtl 材质 #{i}（{(used != null ? used.Name : "缺失")}）与配套 MTL 材质 #{i}（{mtlMaterials[i].Name}）不一致。";
                    return false;
                }

                if (!string.Equals(used.Name, repairedDocument.Materials[i].Name, StringComparison.Ordinal))
                {
                    error = $"输出 OBJ 的 usemtl 材质 #{i}（{used.Name}）与修复后文档材质 #{i}（{repairedDocument.Materials[i].Name}）不一致。";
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
            // 目标问题按“真实问题总数”判断，不能依赖可能被 100 条展示上限截断的 Issues 列表。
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
                int remaining = after.GetTotalIssueCount(code);
                if (remaining > 0)
                {
                    error = $"目标问题未消除：「{code}」仍有 {remaining} 个（真实总数）。";
                    return false;
                }
            }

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

            // 按真实问题总数逐一代码比较（包含未逐条展示的截断条目）。
            var allCodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (string code in before.ActualCodeCounts.Keys)
            {
                allCodes.Add(code);
            }

            foreach (string code in after.ActualCodeCounts.Keys)
            {
                allCodes.Add(code);
            }

            foreach (string code in allCodes)
            {
                int beforeCount = before.GetTotalIssueCount(code);
                int afterCount = after.GetTotalIssueCount(code);
                if (afterCount <= beforeCount)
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

                // 含材质模型由写入器生成新的 mtllib 时，允许出现 1 条 mtl_not_parsed（仅此规范化提示）。
                if (code == "mtl_not_parsed" && afterCount <= 1 && repairedDocument != null && repairedDocument.Materials.Count > 0)
                {
                    continue;
                }

                error = $"修复后检测出现新增或增加的问题代码「{code}」（修复前 {beforeCount} 个，修复后 {afterCount} 个，真实总数）。";
                return false;
            }

            return true;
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

        /// <summary>
        /// 清理本次写入成功后生成的输出文件：删除前校验文件身份（长度 + SHA-256），
        /// 若文件已被外部修改/替换则不删除并记入残留；不触碰任何非本次生成的文件。
        /// </summary>
        private static void CleanupOutputs(
            IReadOnlyList<ProtectedFileIdentity> identities,
            out List<string> residualPaths,
            out bool attempted,
            out bool succeeded,
            out string error)
        {
            residualPaths = new List<string>();
            attempted = false;
            succeeded = true;
            var errors = new List<string>();
            if (identities == null)
            {
                error = string.Empty;
                return;
            }

            for (int i = 0; i < identities.Count; i++)
            {
                ProtectedFileIdentity identity = identities[i];
                if (identity == null || string.IsNullOrEmpty(identity.Path))
                {
                    continue;
                }

                string path = identity.Path;
                try
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    attempted = true;
                    if (identity.Available)
                    {
                        long actualLength;
                        string actualSha;
                        try
                        {
                            actualLength = new FileInfo(path).Length;
                            actualSha = ComputeSha256ForIdentity(path);
                        }
                        catch (Exception ex)
                        {
                            succeeded = false;
                            AddResidual(residualPaths, path);
                            errors.Add($"{path}：无法校验文件身份，未删除（{ex.Message}）");
                            continue;
                        }

                        if (actualLength != identity.Length ||
                            !string.Equals(actualSha, identity.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            succeeded = false;
                            AddResidual(residualPaths, path);
                            errors.Add($"{path}：文件已被外部修改或替换，未删除");
                            continue;
                        }
                    }

                    File.Delete(path);
                    if (File.Exists(path))
                    {
                        succeeded = false;
                        AddResidual(residualPaths, path);
                        errors.Add($"{path} 仍存在");
                    }
                }
                catch (Exception ex)
                {
                    attempted = true;
                    succeeded = false;
                    AddResidual(residualPaths, path);
                    errors.Add($"{path}：{ex.Message}");
                }
            }

            error = string.Join("；", errors);
        }

        private static void AddResidual(List<string> residual, string path)
        {
            if (!string.IsNullOrEmpty(path) && !residual.Contains(path))
            {
                residual.Add(path);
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
            string summary,
            bool writeRollbackAttempted = false,
            bool writeRollbackSucceeded = true,
            bool originalFilesRestored = true,
            IReadOnlyList<string> residualPaths = null,
            string transactionDetail = "")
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
                summary,
                writeRollbackAttempted,
                writeRollbackSucceeded,
                originalFilesRestored,
                residualPaths,
                transactionDetail);
        }
    }
}
