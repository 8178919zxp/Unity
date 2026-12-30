using System;
using System.Collections.Generic;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Model;
using AssetRepairTool.Recheck;

namespace AssetRepairTool.Services
{
    /// <summary>
    /// 3D 模型只读检测服务（同步执行）：把已经导入的模型素材经统一任务门禁复检后，
    /// 通过 <see cref="ModelCodecRegistry"/> 分派到编解码器 Inspect() 获取检测报告，并把结果写入报告存储。
    /// 职责边界：
    /// - 只对已导入的 <see cref="AssetItem"/> 执行，不接收任意路径，不直接读取文件；
    /// - 不实现检测规则、不修改解析/写入算法、不修改源文件；
    /// - 明确区分模型自身错误、文件状态复检失败、格式暂不支持、检测器执行异常四类结果；
    /// - 切换选中模型时只提供只读文件状态复检（<see cref="RevalidateSelection"/>），不重复执行完整检测。
    /// </summary>
    public sealed class ModelInspectionService
    {
        /// <summary>操作日志与门禁使用的任务名称。</summary>
        public const string TaskName = "检测模型";

        private const string ModuleName = "3D 模型";

        private readonly LoggingService _logging;
        private readonly AssetTaskGate _taskGate;
        private readonly IFileRecheckService _recheck;
        private readonly ModelCodecRegistry _registry;
        private readonly ModelInspectionReportStore _store;

        public ModelInspectionService(
            LoggingService logging,
            AssetTaskGate taskGate,
            IFileRecheckService recheck,
            ModelCodecRegistry registry,
            ModelInspectionReportStore store = null)
        {
            _logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _taskGate = taskGate ?? throw new ArgumentNullException(nameof(taskGate));
            _recheck = recheck ?? throw new ArgumentNullException(nameof(recheck));
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _store = store ?? new ModelInspectionReportStore();
        }

        /// <summary>当前检测记录存储（按素材 ID 绑定）。</summary>
        public ModelInspectionReportStore Store => _store;

        /// <summary>
        /// 对指定素材执行一次完整只读检测并替换其旧记录。
        /// item 为 null（未选择素材）或不属于 3D 模型模块时返回 null 且不写入任何记录。
        /// 任何失败路径都返回非空的失败记录并替换旧记录，不会把旧报告当作本次结果。
        /// </summary>
        public ModelInspectionEntry Inspect(AssetItem item)
        {
            return Inspect(item, DateTime.Now);
        }

        /// <summary>供测试指定检测时间的重载。</summary>
        public ModelInspectionEntry Inspect(AssetItem item, DateTime inspectedAt)
        {
            if (item == null)
            {
                // 统一门禁会写入“未选择素材”日志并阻止任务。
                _taskGate.CheckBeforeTask(ModuleType.Model3D, null, TaskName);
                return null;
            }

            if (item.ModuleType != ModuleType.Model3D)
            {
                _logging.Add(ModuleName, $"「{TaskName}」未执行：「{item.FileName}」不属于 3D 模型模块。", LogResult.Warning);
                return null;
            }

            // 1. 任务前统一文件状态复检（只读，写日志）。
            FileRecheckResult recheck = _taskGate.CheckBeforeTask(ModuleType.Model3D, item, TaskName);
            if (recheck == null || !recheck.IsValid)
            {
                string reason = recheck != null && !string.IsNullOrWhiteSpace(recheck.Message)
                    ? recheck.Message
                    : "文件状态复检未通过，未执行检测。";
                ModelInspectionEntry failed = ModelInspectionEntry.Failure(
                    item,
                    ModelInspectionState.FileCheckFailed,
                    reason,
                    inspectedAt);
                _store.Set(failed);
                return failed;
            }

            // 2. 通过注册表按扩展名识别格式并分派 Inspect；注册表内部已兜底 codec 异常与 null 报告。
            ModelInspectionReport report;
            try
            {
                report = _registry.Inspect(item.FullPath);
            }
            catch (Exception ex)
            {
                ModelInspectionEntry failed = ModelInspectionEntry.Failure(
                    item,
                    ModelInspectionState.InspectionFailed,
                    $"检测器执行异常：{ex.GetType().Name}: {ex.Message}",
                    inspectedAt);
                _store.Set(failed);
                _logging.Add(ModuleName, $"「{TaskName}」失败：「{item.FileName}」{failed.Message}", LogResult.Error);
                return failed;
            }

            if (report == null)
            {
                ModelInspectionEntry failed = ModelInspectionEntry.Failure(
                    item,
                    ModelInspectionState.InspectionFailed,
                    "检测器执行异常：编解码器未返回检测报告。",
                    inspectedAt);
                _store.Set(failed);
                _logging.Add(ModuleName, $"「{TaskName}」失败：「{item.FileName}」{failed.Message}", LogResult.Error);
                return failed;
            }

            return ApplyReport(item, report, inspectedAt);
        }

        private ModelInspectionEntry ApplyReport(AssetItem item, ModelInspectionReport report, DateTime inspectedAt)
        {
            ModelErrorCode errorCode = report.ErrorCode;

            // 格式暂不支持：无对应编解码器，或编解码器未声明 Inspect 能力。
            if (errorCode == ModelErrorCode.UnsupportedFormat || errorCode == ModelErrorCode.UnsupportedCapability)
            {
                string extension = string.IsNullOrWhiteSpace(item.Extension) ? "(未知扩展名)" : item.Extension;
                string formatName = string.IsNullOrWhiteSpace(item.FormatName) ? "该格式" : item.FormatName;
                string message = $"当前版本暂不支持 {formatName}（{extension}）格式的语义检测，目前仅支持 OBJ 模型。";
                ModelInspectionEntry unsupported = ModelInspectionEntry.Failure(
                    item,
                    ModelInspectionState.UnsupportedFormat,
                    message,
                    inspectedAt);
                _store.Set(unsupported);
                _logging.Add(ModuleName, $"「{TaskName}」未执行：「{item.FileName}」{message}", LogResult.Warning);
                return unsupported;
            }

            // 复检通过后、检测执行前文件状态又发生变化或无法访问：归为文件状态复检失败。
            if (errorCode == ModelErrorCode.InvalidPath ||
                errorCode == ModelErrorCode.FileNotFound ||
                errorCode == ModelErrorCode.Unreadable ||
                errorCode == ModelErrorCode.IoError)
            {
                string detail = string.IsNullOrWhiteSpace(report.Summary) ? "检测时无法访问模型文件。" : report.Summary;
                string message = $"检测前文件状态发生变化或无法读取：{detail}";
                ModelInspectionEntry failed = ModelInspectionEntry.Failure(
                    item,
                    ModelInspectionState.FileCheckFailed,
                    message,
                    inspectedAt);
                _store.Set(failed);
                _logging.Add(ModuleName, $"「{TaskName}」已阻止：「{item.FileName}」{message}", LogResult.Error);
                return failed;
            }

            // 检测器执行异常（注册表兜底 UnexpectedError）。
            if (errorCode == ModelErrorCode.UnexpectedError)
            {
                string detail = string.IsNullOrWhiteSpace(report.Summary) ? "检测器执行时发生未知异常。" : report.Summary;
                string message = $"检测器执行异常：{detail}";
                ModelInspectionEntry failed = ModelInspectionEntry.Failure(
                    item,
                    ModelInspectionState.InspectionFailed,
                    message,
                    inspectedAt);
                _store.Set(failed);
                _logging.Add(ModuleName, $"「{TaskName}」失败：「{item.FileName}」{message}", LogResult.Error);
                return failed;
            }

            // 有错误报告：解析失败（InspectionSupported=false 且带 Error）或正常报告含 Error，均属于模型内容/格式问题。
            if (report.ErrorCount > 0 || !report.InspectionSupported)
            {
                if (report.ErrorCount <= 0)
                {
                    ModelInspectionEntry unusable = ModelInspectionEntry.Failure(
                        item,
                        ModelInspectionState.InspectionFailed,
                        "检测器执行异常：未返回可用的检测结果。",
                        inspectedAt);
                    _store.Set(unusable);
                    _logging.Add(ModuleName, $"「{TaskName}」失败：「{item.FileName}」{unusable.Message}", LogResult.Error);
                    return unusable;
                }

                ModelInspectionEntry errors = ModelInspectionEntry.FromReport(
                    item,
                    ModelInspectionState.ModelErrors,
                    report,
                    inspectedAt);
                _store.Set(errors);
                _logging.Add(
                    ModuleName,
                    $"「{TaskName}」完成：「{item.FileName}」发现模型错误 {report.ErrorCount} 个、警告 {report.WarningCount} 个、提示 {report.InfoCount} 个。",
                    LogResult.Error);
                return errors;
            }

            if (!report.InspectionSupported || report.ErrorCode != ModelErrorCode.None)
            {
                ModelInspectionEntry unusable = ModelInspectionEntry.Failure(
                    item,
                    ModelInspectionState.InspectionFailed,
                    "检测器执行异常：检测结果状态异常。",
                    inspectedAt);
                _store.Set(unusable);
                _logging.Add(ModuleName, $"「{TaskName}」失败：「{item.FileName}」{unusable.Message}", LogResult.Error);
                return unusable;
            }

            if (report.WarningCount > 0)
            {
                ModelInspectionEntry warnings = ModelInspectionEntry.FromReport(
                    item,
                    ModelInspectionState.HasWarnings,
                    report,
                    inspectedAt);
                _store.Set(warnings);
                _logging.Add(
                    ModuleName,
                    $"「{TaskName}」完成：「{item.FileName}」存在警告 {report.WarningCount} 个、错误 0 个、提示 {report.InfoCount} 个。",
                    LogResult.Warning);
                return warnings;
            }

            // 无 Error 无 Warning：检测通过（Info 不影响通过）。
            ModelInspectionEntry clean = ModelInspectionEntry.FromReport(
                item,
                ModelInspectionState.Clean,
                report,
                inspectedAt);
            _store.Set(clean);
            _logging.Add(
                ModuleName,
                $"「{TaskName}」完成：「{item.FileName}」检测通过（错误 0，警告 0，提示 {report.InfoCount}）。",
                LogResult.Success);
            return clean;
        }

        /// <summary>
        /// 选中模型时校验其已有报告是否仍然有效：只做只读文件状态复检（以及素材 ID / 文件快照绑定校验），
        /// 不重复执行完整 OBJ 检测。发现文件变化、快照不一致或复检异常时把旧记录标记为 Stale 并返回新记录。
        /// 无记录时返回 null。
        /// </summary>
        public ModelInspectionEntry RevalidateSelection(AssetItem item)
        {
            if (item == null || item.ModuleType != ModuleType.Model3D)
            {
                return null;
            }

            if (!_store.TryGet(item.Id, out ModelInspectionEntry entry))
            {
                return null;
            }

            if (entry.State == ModelInspectionState.Stale || !entry.IsReportState)
            {
                // 已失效或本身是“未执行/失败”记录，无仍有效的报告需要再次校验。
                return entry;
            }

            // 报告必须同时绑定素材 ID 与检测时的文件快照（同一对象引用），并保持路径一致。
            if (entry.Snapshot == null ||
                item.FileSnapshot == null ||
                !ReferenceEquals(entry.Snapshot, item.FileSnapshot) ||
                !string.Equals(entry.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                return _store.Invalidate(item.Id, "检测时的文件快照与当前素材记录不一致，原检测报告已失效，请重新检测。");
            }

            FileRecheckResult result;
            try
            {
                result = _recheck.Recheck(item.FileSnapshot);
            }
            catch (Exception ex)
            {
                return _store.Invalidate(item.Id, $"复检文件状态时发生异常：{ex.GetType().Name}: {ex.Message}，原检测报告已失效。");
            }

            if (result == null || !result.IsValid)
            {
                string reason = result != null && !string.IsNullOrWhiteSpace(result.Message)
                    ? result.Message
                    : "文件状态复检未通过。";
                return _store.Invalidate(item.Id, $"文件状态已发生变化，原检测报告已失效：{reason}");
            }

            return entry;
        }

        /// <summary>
        /// 根据当前模块列表清理已不存在素材（被移除、清空或重新导入前的旧记录）的检测记录，返回清理数量。
        /// 不执行检测、不发日志。
        /// </summary>
        public int Prune(IReadOnlyList<AssetItem> currentItems)
        {
            var validIds = new List<string>();
            if (currentItems != null)
            {
                for (int i = 0; i < currentItems.Count; i++)
                {
                    AssetItem item = currentItems[i];
                    if (item != null && !string.IsNullOrEmpty(item.Id))
                    {
                        validIds.Add(item.Id);
                    }
                }
            }

            return _store.Prune(validIds);
        }
    }
}
