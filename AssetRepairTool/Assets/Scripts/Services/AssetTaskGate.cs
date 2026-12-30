using System;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Recheck;

namespace AssetRepairTool.Services
{
    /// <summary>
    /// 素材任务执行前的统一文件状态复检门禁（3D / 音频 / 图片 / 天空盒四个模块共用）。
    /// 职责：
    /// - 只读调用 <see cref="IFileRecheckService"/> 检查原文件是否仍与导入时一致；
    /// - 写入统一格式的操作日志；
    /// - 返回复检结果，调用方在 IsValid 为 false 时必须阻止任务继续执行，并把 Message 展示到界面。
    /// 本类不修改文件、不修改列表、不执行任何修复/导出操作，也不做文件监控或后台轮询。
    /// </summary>
    public sealed class AssetTaskGate
    {
        private readonly LoggingService _logging;
        private readonly IFileRecheckService _recheck;

        public AssetTaskGate(LoggingService logging, IFileRecheckService recheck)
        {
            _logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _recheck = recheck ?? throw new ArgumentNullException(nameof(recheck));
        }

        /// <summary>
        /// 任务执行前复检指定素材的原文件状态。任何情况下都不向外抛异常，统一返回复检结果。
        /// item 为 null（未选择素材）或缺少导入快照时，返回 InvalidSnapshot 并阻止任务。
        /// </summary>
        public FileRecheckResult CheckBeforeTask(ModuleType moduleType, AssetItem item, string taskName)
        {
            string moduleName = AssetFormatCatalog.GetModuleDisplayName(moduleType);
            string taskText = string.IsNullOrWhiteSpace(taskName) ? "任务" : taskName.Trim();

            if (item == null)
            {
                const string noSelectionMessage = "未选择素材文件，请先在列表中选择一条记录后再执行任务。";
                _logging.Add(moduleName, $"「{taskText}」未执行：{noSelectionMessage}", LogResult.Warning);
                return FileRecheckResult.Fail(
                    FileRecheckStatus.InvalidSnapshot,
                    noSelectionMessage,
                    string.Empty,
                    null);
            }

            if (item.FileSnapshot == null)
            {
                const string noSnapshotMessage = "未记录导入时的文件快照，无法复检原文件状态；请移除该记录后重新导入，再执行任务。";
                _logging.Add(moduleName, $"「{taskText}」已阻止：「{item.FileName}」{noSnapshotMessage}", LogResult.Warning);
                return FileRecheckResult.Fail(
                    FileRecheckStatus.InvalidSnapshot,
                    noSnapshotMessage,
                    item.FullPath,
                    null);
            }

            FileRecheckResult result;
            try
            {
                result = _recheck.Recheck(item.FileSnapshot);
            }
            catch (Exception ex)
            {
                string message = $"复检文件状态时发生异常：{ex.GetType().Name}: {ex.Message}";
                _logging.Add(moduleName, $"「{taskText}」已阻止：「{item.FileName}」{message}", LogResult.Error);
                return FileRecheckResult.Fail(
                    FileRecheckStatus.Unreadable,
                    message,
                    item.FullPath,
                    item.FileSnapshot);
            }

            if (result == null)
            {
                const string nullMessage = "文件状态复检未返回结果，无法确认原文件状态。";
                _logging.Add(moduleName, $"「{taskText}」已阻止：「{item.FileName}」{nullMessage}", LogResult.Error);
                return FileRecheckResult.Fail(
                    FileRecheckStatus.Unreadable,
                    nullMessage,
                    item.FullPath,
                    item.FileSnapshot);
            }

            if (!result.IsValid)
            {
                _logging.Add(
                    moduleName,
                    $"「{taskText}」已阻止：「{item.FileName}」{result.Message}",
                    LogResult.Error);
                return result;
            }

            string verification = result.ContentHashVerified
                ? "已校验 SHA-256 内容指纹"
                : "未记录内容指纹，仅比对大小与修改时间";
            string touchedNote = result.TimestampChanged ? "；修改时间有变化但内容指纹一致，按未改动处理" : string.Empty;
            _logging.Add(
                moduleName,
                $"文件状态复检通过：「{item.FileName}」· {verification}{touchedNote}",
                LogResult.Success);
            return result;
        }
    }
}
