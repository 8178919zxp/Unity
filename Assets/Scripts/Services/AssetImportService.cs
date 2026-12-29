using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Import;
using AssetRepairTool.Logging;
using AssetRepairTool.Platform;
using AssetRepairTool.Recheck;

namespace AssetRepairTool.Services
{
    /// <summary>
    /// 素材导入服务：统一管理四个模块的列表、文件选择、格式与去重校验、信息读取调度、
    /// 移除/清空操作以及全部操作日志。只读访问磁盘文件，不写入、不删除、不复制任何用户素材。
    /// </summary>
    public sealed class AssetImportService : IDisposable
    {
        private readonly LoggingService _logging;
        private readonly IFilePicker _filePicker;
        private readonly AssetInfoReaderRegistry _readers;
        private readonly AssetFileSnapshotPolicy _snapshotPolicy;
        private readonly Dictionary<ModuleType, AssetList> _lists = new Dictionary<ModuleType, AssetList>();
        private readonly Dictionary<ModuleType, Action> _listHandlers = new Dictionary<ModuleType, Action>();
        private bool _disposed;

        /// <summary>任一模块的列表内容发生变化（新增 / 移除 / 清空）时触发，参数为模块类型。</summary>
        public event Action<ModuleType> ModuleListChanged;

        public AssetImportService(
            LoggingService logging,
            IFilePicker filePicker,
            AssetInfoReaderRegistry readers,
            AssetFileSnapshotPolicy snapshotPolicy = null)
        {
            _logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
            _readers = readers ?? throw new ArgumentNullException(nameof(readers));
            _snapshotPolicy = snapshotPolicy ?? AssetFileSnapshotPolicy.Default;

            // 初始化四个模块各自的独立列表；切换页面不会丢失其他模块的记录。
            foreach (ModuleType moduleType in (ModuleType[])Enum.GetValues(typeof(ModuleType)))
            {
                var list = new AssetList(moduleType);
                Action handler = () => ModuleListChanged?.Invoke(moduleType);
                list.Changed += handler;
                _lists[moduleType] = list;
                _listHandlers[moduleType] = handler;
            }
        }

        /// <summary>获取模块当前列表（只读视图）。</summary>
        public IReadOnlyList<AssetItem> GetItems(ModuleType moduleType)
        {
            return GetList(moduleType).Items;
        }

        /// <summary>获取模块当前记录数量。</summary>
        public int GetCount(ModuleType moduleType)
        {
            return GetList(moduleType).Count;
        }

        /// <summary>判断指定路径是否已存在于模块列表中。</summary>
        public bool ContainsPath(ModuleType moduleType, string fullPath)
        {
            return GetList(moduleType).ContainsPath(fullPath);
        }

        /// <summary>
        /// 弹出当前模块的原生文件选择对话框（允许多选），并对选中的每个文件执行导入。
        /// 用户取消时返回 Cancelled 结果且不改变列表。
        /// </summary>
        public IReadOnlyList<AssetImportResult> ImportFromPicker(ModuleType moduleType)
        {
            string moduleName = AssetFormatCatalog.GetModuleDisplayName(moduleType);

            var request = new FilePickerRequest
            {
                Title = AssetFormatCatalog.GetPickerTitle(moduleType),
                AllowMultiple = true
            };

            foreach (FileFilter filter in AssetFormatCatalog.BuildFileFilters(moduleType, includeAllFiles: true))
            {
                request.Filters.Add(filter);
            }

            FilePickResult pickResult;
            try
            {
                pickResult = _filePicker.PickFiles(request);
            }
            catch (Exception ex)
            {
                string message = $"无法打开文件选择对话框：{ex.GetType().Name}: {ex.Message}";
                _logging.Add(moduleName, message, LogResult.Error);
                return new[] { AssetImportResult.Failed(ImportErrorCode.PickerFailed, message, ex.HResult) };
            }

            if (pickResult == null)
            {
                const string message = "文件选择对话框未返回结果。";
                _logging.Add(moduleName, "导入失败：" + message, LogResult.Error);
                return new[] { AssetImportResult.Failed(ImportErrorCode.PickerFailed, message) };
            }

            switch (pickResult.Status)
            {
                case FilePickStatus.Cancelled:
                    _logging.Add(moduleName, "已取消导入。", LogResult.Info);
                    return new[] { AssetImportResult.Cancelled("已取消导入") };

                case FilePickStatus.Success:
                    if (pickResult.Paths == null || pickResult.Paths.Length == 0)
                    {
                        const string message = "文件对话框未返回任何文件路径。";
                        _logging.Add(moduleName, "导入失败：" + message, LogResult.Error);
                        return new[] { AssetImportResult.Failed(ImportErrorCode.PickerFailed, message) };
                    }

                    return ImportPaths(moduleType, pickResult.Paths);

                case FilePickStatus.Unavailable:
                {
                    string message = string.IsNullOrWhiteSpace(pickResult.ErrorMessage)
                        ? "当前平台不支持文件选择对话框。"
                        : pickResult.ErrorMessage;
                    _logging.Add(moduleName, "无法打开文件选择对话框：" + message, LogResult.Error);
                    return new[] { AssetImportResult.Failed(ImportErrorCode.PickerUnavailable, message) };
                }

                default:
                {
                    string message = string.IsNullOrWhiteSpace(pickResult.ErrorMessage)
                        ? "文件选择对话框返回失败。"
                        : pickResult.ErrorMessage;
                    _logging.Add(moduleName, "无法打开文件选择对话框：" + message, LogResult.Error);
                    return new[] { AssetImportResult.Failed(ImportErrorCode.PickerFailed, message, pickResult.HResult) };
                }
            }
        }

        /// <summary>批量导入路径列表；每个文件独立校验与记录日志，互不影响。</summary>
        public IReadOnlyList<AssetImportResult> ImportPaths(ModuleType moduleType, IEnumerable<string> paths)
        {
            var results = new List<AssetImportResult>();
            if (paths == null)
            {
                return results;
            }

            foreach (string path in paths)
            {
                results.Add(ImportPath(moduleType, path));
            }

            return results;
        }

        /// <summary>
        /// 导入单个本地文件（供对话框批量导入与后续拖拽/测试复用）。
        /// 完整流程：路径规范化 → 存在性/目录检查 → 格式识别 → 去重 → 只读信息读取 → 成功后才加入列表。
        /// 任何失败都不会在列表中留下记录。
        /// </summary>
        public AssetImportResult ImportPath(ModuleType moduleType, string rawPath)
        {
            AssetList list = GetList(moduleType);
            string moduleName = AssetFormatCatalog.GetModuleDisplayName(moduleType);

            // 1. 路径规范化
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return Reject(moduleName, ImportErrorCode.EmptyPath, "文件路径为空。", "导入失败：文件路径为空。", LogResult.Error);
            }

            if (!AssetPathHelper.TryNormalizeFullPath(rawPath, out string fullPath))
            {
                return Reject(moduleName, ImportErrorCode.EmptyPath, $"文件路径非法：{rawPath}", $"导入失败：文件路径非法：{rawPath}", LogResult.Error);
            }

            string fileName;
            string extension;
            try
            {
                fileName = Path.GetFileName(fullPath);
                extension = Path.GetExtension(fullPath);
            }
            catch (ArgumentException ex)
            {
                return Reject(moduleName, ImportErrorCode.EmptyPath, $"无法解析文件路径：{fullPath}", $"导入失败：无法解析文件路径：{fullPath}", LogResult.Error, ex.HResult);
            }

            // 2. 存在性与类型检查（先判断目录，再判断文件）
            if (Directory.Exists(fullPath))
            {
                return Reject(moduleName, ImportErrorCode.NotAFile, $"路径不是文件，而是目录：{fullPath}", $"导入失败：路径不是文件（目录）：{fullPath}", LogResult.Error);
            }

            if (!File.Exists(fullPath))
            {
                return Reject(moduleName, ImportErrorCode.FileNotFound, $"文件不存在：{fullPath}", $"导入失败：文件不存在：{fullPath}", LogResult.Error);
            }

            // 3. 读取基础文件大小（只访问文件元数据，不读取内容）
            long fileSize;
            try
            {
                var fileInfo = new FileInfo(fullPath);
                if (!fileInfo.Exists)
                {
                    return Reject(moduleName, ImportErrorCode.FileNotFound, $"文件不存在：{fullPath}", $"导入失败：文件不存在：{fullPath}", LogResult.Error);
                }

                fileSize = fileInfo.Length;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                string message = $"无法读取文件信息：{ex.Message}";
                _logging.Add(moduleName, $"导入失败：「{fileName}」{message}", LogResult.Error);
                return AssetImportResult.Failed(ImportErrorCode.Unreadable, message, ex.HResult);
            }

            if (fileSize <= 0)
            {
                return Reject(moduleName, ImportErrorCode.EmptyFile, $"文件为空（0 字节）：{fileName}", $"导入失败：文件为空（0 字节）：{fileName}", LogResult.Error);
            }

            // 4. 格式识别（扩展名对照模块格式目录）
            if (!AssetFormatCatalog.TryGetFormat(moduleType, extension, out AssetFormatInfo formatInfo))
            {
                string displayExtension = string.IsNullOrWhiteSpace(extension) ? "(无扩展名)" : extension.ToLowerInvariant();
                string supported = AssetFormatCatalog.GetSupportedExtensionsText(moduleType);
                string message = $"不支持的文件格式：{displayExtension}；{moduleName}支持：{supported}";
                return Reject(moduleName, ImportErrorCode.UnsupportedFormat, message, $"导入失败：「{fileName}」{message}", LogResult.Error);
            }

            // 5. 去重检查（同一模块内按规范化路径忽略大小写比较）
            if (list.ContainsPath(fullPath))
            {
                string message = $"文件已存在于「{moduleName}」列表：{fileName}";
                return Reject(moduleName, ImportErrorCode.Duplicate, message, $"未导入：{message}", LogResult.Warning);
            }

            // 6. 调用对应模块的信息读取器（读取器同样只读访问文件）
            AssetInfoReadResult readResult;
            try
            {
                readResult = _readers.Read(moduleType, fullPath, formatInfo);
            }
            catch (Exception ex)
            {
                string message = $"读取文件信息时发生异常：{ex.GetType().Name}: {ex.Message}";
                _logging.Add(moduleName, $"导入失败：「{fileName}」{message}", LogResult.Error);
                return AssetImportResult.Failed(ImportErrorCode.UnexpectedError, message, ex.HResult);
            }

            if (readResult == null || !readResult.Success || readResult.Info == null)
            {
                ImportErrorCode errorCode = readResult != null ? readResult.ErrorCode : ImportErrorCode.InvalidFileHeader;
                if (errorCode == ImportErrorCode.None)
                {
                    errorCode = ImportErrorCode.InvalidFileHeader;
                }

                string detail = readResult != null ? readResult.Message : null;
                if (string.IsNullOrWhiteSpace(detail))
                {
                    detail = "无法解析文件信息。";
                }

                _logging.Add(moduleName, $"导入失败：「{fileName}」{detail}", LogResult.Error);
                return AssetImportResult.Failed(errorCode, detail, readResult != null ? readResult.HResult : 0);
            }

            // 7. 只有信息读取成功后才创建 AssetItem；失败路径不会走到这里。
            // 捕获导入时的文件状态快照（只读）。快照捕获失败不影响导入，只是后续任务无法通过复检。
            AssetFileSnapshot fileSnapshot = TryCaptureImportSnapshot(fullPath, fileName, extension, fileSize, out string snapshotFailure);
            AssetImportStatus status = readResult.IsPartial ? AssetImportStatus.Partial : AssetImportStatus.Ready;
            AssetItem item;
            try
            {
                item = new AssetItem(
                    moduleType,
                    fileName,
                    fullPath,
                    extension,
                    fileSize,
                    status,
                    readResult.Info,
                    DateTime.Now,
                    fileSnapshot: fileSnapshot);
            }
            catch (Exception ex)
            {
                string message = $"创建素材记录失败：{ex.Message}";
                _logging.Add(moduleName, $"导入失败：「{fileName}」{message}", LogResult.Error);
                return AssetImportResult.Failed(ImportErrorCode.UnexpectedError, message, ex.HResult);
            }

            // 8. 加入列表（列表自身再次保证去重；如果冲突则回滚为重复结果，不留下错误记录）
            if (!list.TryAdd(item))
            {
                string message = $"文件已存在于「{moduleName}」列表：{fileName}";
                return Reject(moduleName, ImportErrorCode.Duplicate, message, $"未导入：{message}", LogResult.Warning);
            }

            // 9. 写成功日志并返回成功结果
            string note = readResult.Message;
            if (status == AssetImportStatus.Partial)
            {
                if (string.IsNullOrWhiteSpace(note) && readResult.Info is AudioAssetInfo audioInfo)
                {
                    note = audioInfo.MetadataNote;
                }

                string suffix = string.IsNullOrWhiteSpace(note) ? string.Empty : $"（{note}）";
                _logging.Add(moduleName, $"已导入「{item.FileName}」· {item.FormatName} · {item.SizeText}{suffix}", LogResult.Warning);
                LogSnapshotMissIfNeeded(moduleName, item, snapshotFailure);
                return AssetImportResult.Succeeded(item, note);
            }

            _logging.Add(moduleName, $"已导入「{item.FileName}」· {item.FormatName} · {item.SizeText}", LogResult.Success);
            LogSnapshotMissIfNeeded(moduleName, item, snapshotFailure);
            return AssetImportResult.Succeeded(item);
        }

        /// <summary>
        /// 捕获导入时的文件状态快照：只读打开文件，按快照策略决定是否计算 SHA-256。
        /// 捕获失败或捕获期间文件状态与导入读取结果不一致时返回 null（不抛异常），由调用方决定如何记录。
        /// </summary>
        private AssetFileSnapshot TryCaptureImportSnapshot(
            string fullPath,
            string fileName,
            string extension,
            long fileSize,
            out string failureReason)
        {
            failureReason = string.Empty;
            bool computeHash = _snapshotPolicy.ShouldComputeHash(fileSize);

            AssetFileSnapshot snapshot;
            try
            {
                if (!AssetFileSnapshots.TryCapture(fullPath, computeHash, out snapshot, out string error))
                {
                    failureReason = string.IsNullOrWhiteSpace(error) ? "无法读取文件状态" : error;
                    return null;
                }
            }
            catch (Exception ex)
            {
                failureReason = $"捕获文件快照时发生异常：{ex.GetType().Name}: {ex.Message}";
                return null;
            }

            string normalizedExtension = AssetFormatCatalog.NormalizeExtension(extension);
            if (snapshot == null ||
                !string.Equals(snapshot.FullPath, fullPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(snapshot.FileName, fileName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(snapshot.Extension, normalizedExtension, StringComparison.OrdinalIgnoreCase) ||
                snapshot.FileSize != fileSize)
            {
                failureReason = "捕获期间文件状态与导入读取结果不一致";
                return null;
            }

            return snapshot;
        }

        private void LogSnapshotMissIfNeeded(string moduleName, AssetItem item, string failureReason)
        {
            if (item.FileSnapshot != null)
            {
                return;
            }

            string reason = string.IsNullOrWhiteSpace(failureReason) ? "原因未知" : failureReason;
            _logging.Add(
                moduleName,
                $"提示：「{item.FileName}」导入成功，但未能记录文件状态快照（{reason}）；后续任务前复检将无法通过，需重新导入该文件。",
                LogResult.Warning);
        }

        /// <summary>
        /// 从当前模块列表移除一条记录并写日志。只移除内存记录，不删除、不移动磁盘文件。
        /// 找不到记录时返回 null。
        /// </summary>
        public AssetItem Remove(ModuleType moduleType, string assetId)
        {
            AssetList list = GetList(moduleType);
            string moduleName = AssetFormatCatalog.GetModuleDisplayName(moduleType);

            if (string.IsNullOrWhiteSpace(assetId))
            {
                _logging.Add(moduleName, "移除失败：素材 ID 为空。", LogResult.Warning);
                return null;
            }

            AssetItem removed = list.Remove(assetId);
            if (removed == null)
            {
                _logging.Add(moduleName, $"移除失败：未找到记录（ID：{assetId}）。", LogResult.Warning);
                return null;
            }

            _logging.Add(moduleName, $"已移除「{removed.FileName}」的列表记录（仅移除记录，未删除磁盘文件）。", LogResult.Info);
            return removed;
        }

        /// <summary>
        /// 清空当前模块列表并写日志，返回移除的记录数量。只清空内存列表，不删除磁盘文件。
        /// </summary>
        public int Clear(ModuleType moduleType)
        {
            AssetList list = GetList(moduleType);
            int count = list.Count;
            if (count == 0)
            {
                return 0;
            }

            int removedCount = list.Clear();
            string moduleName = AssetFormatCatalog.GetModuleDisplayName(moduleType);
            _logging.Add(moduleName, $"已清空「{moduleName}」列表（共 {removedCount} 条记录，未删除任何磁盘文件）。", LogResult.Info);
            return removedCount;
        }

        private AssetImportResult Reject(
            string moduleName,
            ImportErrorCode errorCode,
            string message,
            string logMessage,
            LogResult logResult,
            int hresult = 0)
        {
            _logging.Add(moduleName, logMessage, logResult);
            return AssetImportResult.Failed(errorCode, message, hresult);
        }

        private AssetList GetList(ModuleType moduleType)
        {
            if (!_lists.TryGetValue(moduleType, out AssetList list))
            {
                throw new ArgumentOutOfRangeException(nameof(moduleType), $"未知模块类型：{moduleType}");
            }

            return list;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var pair in _lists)
            {
                if (_listHandlers.TryGetValue(pair.Key, out Action handler))
                {
                    pair.Value.Changed -= handler;
                }
            }

            _listHandlers.Clear();
            ModuleListChanged = null;
        }
    }
}
