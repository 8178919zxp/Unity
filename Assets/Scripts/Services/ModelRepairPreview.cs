using System.Collections.Generic;
using AssetRepairTool.Model;
using AssetRepairTool.Recheck;

namespace AssetRepairTool.Services
{
    /// <summary>修复规则摘要：用于预览“准备执行的规则/预计删除数量”和结果“实际执行的规则”。</summary>
    public sealed class ModelRepairRuleSummary
    {
        public ModelRepairRuleSummary(string ruleId, string displayName, int removedCount, IReadOnlyList<string> targetIssueCodes)
        {
            RuleId = ruleId ?? string.Empty;
            DisplayName = displayName ?? string.Empty;
            RemovedCount = removedCount < 0 ? 0 : removedCount;
            var codes = new List<string>();
            if (targetIssueCodes != null)
            {
                for (int i = 0; i < targetIssueCodes.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(targetIssueCodes[i]))
                    {
                        codes.Add(targetIssueCodes[i]);
                    }
                }
            }

            TargetIssueCodes = codes.AsReadOnly();
        }

        public string RuleId { get; }

        public string DisplayName { get; }

        /// <summary>该规则预计/实际删除的条目数量。</summary>
        public int RemovedCount { get; }

        public IReadOnlyList<string> TargetIssueCodes { get; }
    }

    /// <summary>
    /// 修复前预览（只读、不写文件、不写操作日志）：
    /// 绑定 <see cref="AssetItem.Id"/> 与检测时的 <see cref="AssetFileSnapshot"/>，
    /// 展示源/输出路径、修复前检测报告、准备执行的规则与预计删除数量、非阻断风险提示与阻断原因。
    /// 无法准确预测的写入器深层校验以实际写入为准（已在预览提示中明确标注风险）。
    /// </summary>
    public sealed class ModelRepairPreview
    {
        internal ModelRepairPreview(
            string assetId,
            string fileName,
            string sourcePath,
            string outputPath,
            AssetFileSnapshot snapshot,
            ModelRepairStatus status,
            string blockingReason,
            ModelInspectionReport beforeReport,
            IReadOnlyList<ModelRepairRuleSummary> plannedRules,
            int totalRemovedCount,
            IReadOnlyList<string> warnings,
            ModelDocument sourceDocument,
            ModelDocument repairedDocument,
            string materialLibraryOutputPath)
        {
            AssetId = assetId ?? string.Empty;
            FileName = fileName ?? string.Empty;
            SourcePath = sourcePath ?? string.Empty;
            OutputPath = outputPath ?? string.Empty;
            Snapshot = snapshot;
            Status = status;
            BlockingReason = blockingReason ?? string.Empty;
            BeforeReport = beforeReport;
            PlannedRules = plannedRules ?? new List<ModelRepairRuleSummary>().AsReadOnly();
            TotalRemovedCount = totalRemovedCount < 0 ? 0 : totalRemovedCount;
            Warnings = warnings ?? new List<string>().AsReadOnly();
            SourceDocument = sourceDocument;
            RepairedDocument = repairedDocument;
            MaterialLibraryOutputPath = materialLibraryOutputPath ?? string.Empty;
        }

        public string AssetId { get; }

        public string FileName { get; }

        public string SourcePath { get; }

        /// <summary>规范化后的输出路径；路径非法时保留原始输入文本（可能为空）。</summary>
        public string OutputPath { get; }

        /// <summary>预览所绑定素材的文件快照（引用同一对象，用于判断预览是否已过期）。</summary>
        public AssetFileSnapshot Snapshot { get; }

        public ModelRepairStatus Status { get; }

        /// <summary>是否满足执行条件；仅当 Status 为 Ready 时为 true。</summary>
        public bool CanExecute => Status == ModelRepairStatus.Ready;

        /// <summary>是否至少有一条规则会实际删除数据。</summary>
        public bool HasChanges => TotalRemovedCount > 0;

        /// <summary>阻断原因（CanExecute 为 true 时为空）。</summary>
        public string BlockingReason { get; }

        /// <summary>修复前检测报告；源文件无法读取/检测未执行时可能为 null。</summary>
        public ModelInspectionReport BeforeReport { get; }

        /// <summary>准备执行且实际会删除数据的规则（按固定执行顺序，仅包含 RemovedCount &gt; 0 的规则）。</summary>
        public IReadOnlyList<ModelRepairRuleSummary> PlannedRules { get; }

        /// <summary>预计删除的条目总数。</summary>
        public int TotalRemovedCount { get; }

        /// <summary>非阻断提示：预期报告变化、写入器规范化、未修复问题等。</summary>
        public IReadOnlyList<string> Warnings { get; }

        public int BeforeErrorCount => BeforeReport != null ? BeforeReport.ErrorCount : 0;

        public int BeforeWarningCount => BeforeReport != null ? BeforeReport.WarningCount : 0;

        public int BeforeInfoCount => BeforeReport != null ? BeforeReport.InfoCount : 0;

        /// <summary>源文档（内部使用，不对外暴露可变文档）。</summary>
        internal ModelDocument SourceDocument { get; }

        /// <summary>规则处理后的内存文档（仅 CanExecute 时非空，内部用于执行写入）。</summary>
        internal ModelDocument RepairedDocument { get; }

        /// <summary>如修复后文档含材质，写入器将生成的配套 MTL 完整路径；否则为空字符串。</summary>
        internal string MaterialLibraryOutputPath { get; }
    }
}
