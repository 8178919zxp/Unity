using System;
using System.Collections.Generic;
using AssetRepairTool.Model;
using AssetRepairTool.Recheck;

namespace AssetRepairTool.Services
{
    /// <summary>
    /// 单次模型修复结果记录：包含源/输出路径、时间、执行规则、修复前后报告与计数、
    /// 是否通过重新读取/检测/数据一致性/源文件保护校验、失败原因与输出清理状态。
    /// 仅在 Status 为 Success 时 Verified 与 Success 为 true。
    /// </summary>
    public sealed class ModelRepairResult
    {
        internal ModelRepairResult(
            ModelRepairStatus status,
            bool verified,
            string assetId,
            string fileName,
            string sourcePath,
            string outputPath,
            string materialLibraryOutputPath,
            DateTime repairedAt,
            AssetFileSnapshot snapshot,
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
            Status = status;
            Verified = verified;
            AssetId = assetId ?? string.Empty;
            FileName = fileName ?? string.Empty;
            SourcePath = sourcePath ?? string.Empty;
            OutputPath = outputPath ?? string.Empty;
            MaterialLibraryOutputPath = materialLibraryOutputPath ?? string.Empty;
            RepairedAt = repairedAt;
            Snapshot = snapshot;
            Rules = rules ?? new List<ModelRepairRuleSummary>().AsReadOnly();
            TotalRemovedCount = totalRemovedCount < 0 ? 0 : totalRemovedCount;
            BeforeReport = beforeReport;
            AfterReport = afterReport;
            SourceHashVerified = sourceHashVerified;
            SourceUnchanged = sourceUnchanged;
            CleanupAttempted = cleanupAttempted;
            CleanupSucceeded = cleanupSucceeded;
            FailureReason = failureReason ?? string.Empty;
            Summary = summary ?? string.Empty;
            WriteRollbackAttempted = writeRollbackAttempted;
            WriteRollbackSucceeded = writeRollbackSucceeded;
            OriginalFilesRestored = originalFilesRestored;
            ResidualPaths = residualPaths ?? new List<string>().AsReadOnly();
            TransactionDetail = transactionDetail ?? string.Empty;
        }

        public ModelRepairStatus Status { get; }

        /// <summary>是否修复成功（仅 Status == Success）。</summary>
        public bool Success => Status == ModelRepairStatus.Success;

        /// <summary>是否通过修复后全部校验（重新读取、重新检测、数据一致性、目标问题消除、无新增不允许问题、源文件未变）。</summary>
        public bool Verified { get; }

        public string AssetId { get; }

        public string FileName { get; }

        public string SourcePath { get; }

        /// <summary>实际输出 OBJ 路径（失败或未写入时可能为空/请求路径）。</summary>
        public string OutputPath { get; }

        /// <summary>本次生成的配套 MTL 路径；不生成 MTL 时为空字符串。</summary>
        public string MaterialLibraryOutputPath { get; }

        public DateTime RepairedAt { get; }

        /// <summary>本次修复绑定的素材文件快照。</summary>
        public AssetFileSnapshot Snapshot { get; }

        /// <summary>实际执行（产生删除）的修复规则列表。</summary>
        public IReadOnlyList<ModelRepairRuleSummary> Rules { get; }

        public int TotalRemovedCount { get; }

        /// <summary>修复前检测报告（保留原始文件对应的报告）。</summary>
        public ModelInspectionReport BeforeReport { get; }

        /// <summary>修复后重新检测报告；未写入或未执行重新检测时为 null。</summary>
        public ModelInspectionReport AfterReport { get; }

        public int BeforeErrorCount => BeforeReport != null ? BeforeReport.ErrorCount : 0;

        public int BeforeWarningCount => BeforeReport != null ? BeforeReport.WarningCount : 0;

        public int BeforeInfoCount => BeforeReport != null ? BeforeReport.InfoCount : 0;

        public int AfterErrorCount => AfterReport != null ? AfterReport.ErrorCount : 0;

        public int AfterWarningCount => AfterReport != null ? AfterReport.WarningCount : 0;

        public int AfterInfoCount => AfterReport != null ? AfterReport.InfoCount : 0;

        /// <summary>是否记录了源文件（及源 MTL）修复前后的 SHA-256 指纹并完成比对。</summary>
        public bool SourceHashVerified { get; }

        /// <summary>源文件与源 MTL 是否保持不变；未执行指纹比对时为 true（未写入任何文件）。</summary>
        public bool SourceUnchanged { get; }

        /// <summary>失败后是否尝试清理本次生成的输出文件。</summary>
        public bool CleanupAttempted { get; }

        /// <summary>清理是否成功（未需要清理时为 true）。</summary>
        public bool CleanupSucceeded { get; }

        /// <summary>写入失败后是否执行过写入事务回滚（删除本次已提交文件 / 恢复备份）。</summary>
        public bool WriteRollbackAttempted { get; }

        /// <summary>写入事务回滚是否完全成功（未涉及回滚时为 true）。</summary>
        public bool WriteRollbackSucceeded { get; }

        /// <summary>覆盖写入失败时原有文件是否已恢复（未涉及覆盖时为 true）。</summary>
        public bool OriginalFilesRestored { get; }

        /// <summary>失败后可能残留的文件路径：本次生成的输出文件、配套 MTL、写入临时/备份文件、临时快照残留等。</summary>
        public IReadOnlyList<string> ResidualPaths { get; }

        /// <summary>写入事务与清理诊断详情（回滚失败原因、残留说明、快照清理失败原因等）。</summary>
        public string TransactionDetail { get; }

        /// <summary>失败原因；成功时为空字符串。</summary>
        public string FailureReason { get; }

        /// <summary>成功摘要；失败时可为空。</summary>
        public string Summary { get; }
    }
}
