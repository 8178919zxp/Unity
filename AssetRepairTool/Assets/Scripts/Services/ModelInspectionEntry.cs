using System;
using AssetRepairTool.AssetData;
using AssetRepairTool.Model;
using AssetRepairTool.Recheck;

namespace AssetRepairTool.Services
{
    /// <summary>
    /// 单条素材当前检测记录的状态。严格区分“模型自身检测结果”和“未能完成检测”的原因：
    /// Clean / HasWarnings / ModelErrors 来自编解码器实际检测报告；
    /// FileCheckFailed / UnsupportedFormat / InspectionFailed 表示检测未执行或执行失败（不得当作模型错误或检测通过）；
    /// Stale 表示已有报告因文件状态变化而失效。
    /// </summary>
    public enum ModelInspectionState
    {
        /// <summary>检测完成：无 Error 且无 Warning（允许存在 Info）。</summary>
        Clean = 0,

        /// <summary>检测完成：无 Error 但存在 Warning。</summary>
        HasWarnings = 1,

        /// <summary>检测完成：模型文件本身存在 Error（解析失败或检测报告含 Error）。</summary>
        ModelErrors = 2,

        /// <summary>检测未执行：任务前文件状态复检失败（缺失、被修改、不可读等）。</summary>
        FileCheckFailed = 3,

        /// <summary>检测未执行：当前版本暂不支持该格式的语义检测。</summary>
        UnsupportedFormat = 4,

        /// <summary>检测失败：检测器执行异常或未返回可用报告。</summary>
        InspectionFailed = 5,

        /// <summary>报告已失效：检测后文件状态发生变化或绑定信息不一致。</summary>
        Stale = 6
    }

    /// <summary>
    /// 与具体 <see cref="AssetItem.Id"/> 以及检测时的 <see cref="AssetFileSnapshot"/> 绑定的检测记录（不可变）。
    /// 报告只在 Clean / HasWarnings / ModelErrors 状态下存在；其它状态 Report 为 null，
    /// 避免把“格式不支持 / 复检失败 / 检测器异常”伪装成模型自身的问题列表。
    /// </summary>
    public sealed class ModelInspectionEntry
    {
        private ModelInspectionEntry(
            string assetId,
            string fileName,
            string fullPath,
            ModelInspectionState state,
            ModelInspectionReport report,
            string message,
            DateTime inspectedAt,
            AssetFileSnapshot snapshot)
        {
            AssetId = assetId;
            FileName = fileName ?? string.Empty;
            FullPath = fullPath ?? string.Empty;
            State = state;
            Report = report;
            Message = message ?? string.Empty;
            InspectedAt = inspectedAt;
            Snapshot = snapshot;
        }

        /// <summary>绑定到的素材记录 ID（唯一键，不使用文件名或路径作为键）。</summary>
        public string AssetId { get; }

        public string FileName { get; }

        public string FullPath { get; }

        public ModelInspectionState State { get; }

        /// <summary>仅在 Clean / HasWarnings / ModelErrors 时非空。</summary>
        public ModelInspectionReport Report { get; }

        public string Message { get; }

        public DateTime InspectedAt { get; }

        /// <summary>检测时素材记录所持有的文件快照（同一对象引用）；用于判断报告是否仍然对应当前文件状态。</summary>
        public AssetFileSnapshot Snapshot { get; }

        /// <summary>该状态是否来自真实检测报告（模型域检测结果）。</summary>
        public bool IsReportState =>
            State == ModelInspectionState.Clean ||
            State == ModelInspectionState.HasWarnings ||
            State == ModelInspectionState.ModelErrors;

        /// <summary>是否持有可展示问题列表的检测报告。</summary>
        public bool HasReport => IsReportState && Report != null;

        /// <summary>由真实检测报告创建记录。</summary>
        public static ModelInspectionEntry FromReport(
            AssetItem item,
            ModelInspectionState state,
            ModelInspectionReport report,
            DateTime inspectedAt)
        {
            if (item == null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            if (state != ModelInspectionState.Clean &&
                state != ModelInspectionState.HasWarnings &&
                state != ModelInspectionState.ModelErrors)
            {
                throw new ArgumentOutOfRangeException(nameof(state), "由报告创建的检测记录状态只能是 Clean / HasWarnings / ModelErrors。");
            }

            if (report == null)
            {
                throw new ArgumentNullException(nameof(report));
            }

            return new ModelInspectionEntry(
                item.Id,
                item.FileName,
                item.FullPath,
                state,
                report,
                report.Summary,
                inspectedAt,
                item.FileSnapshot);
        }

        /// <summary>创建“未能完成检测”的记录（复检失败 / 格式暂不支持 / 检测器异常）。</summary>
        public static ModelInspectionEntry Failure(
            AssetItem item,
            ModelInspectionState state,
            string message,
            DateTime inspectedAt)
        {
            if (item == null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            if (state != ModelInspectionState.FileCheckFailed &&
                state != ModelInspectionState.UnsupportedFormat &&
                state != ModelInspectionState.InspectionFailed)
            {
                throw new ArgumentOutOfRangeException(nameof(state), "失败记录状态只能是 FileCheckFailed / UnsupportedFormat / InspectionFailed。");
            }

            return new ModelInspectionEntry(
                item.Id,
                item.FileName,
                item.FullPath,
                state,
                null,
                string.IsNullOrWhiteSpace(message) ? "未能完成检测。" : message,
                inspectedAt,
                item.FileSnapshot);
        }

        /// <summary>把当前记录标记为已失效：保留绑定信息与检测时间，移除旧报告与问题列表。</summary>
        public ModelInspectionEntry AsStale(string reason)
        {
            return new ModelInspectionEntry(
                AssetId,
                FileName,
                FullPath,
                ModelInspectionState.Stale,
                null,
                string.IsNullOrWhiteSpace(reason) ? "文件状态已发生变化，原检测报告已失效。" : reason,
                InspectedAt,
                Snapshot);
        }
    }
}
