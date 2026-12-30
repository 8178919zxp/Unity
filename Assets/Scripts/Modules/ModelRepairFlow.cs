using System;
using System.Collections.Generic;
using System.IO;
using AssetRepairTool.AssetData;
using AssetRepairTool.Platform;
using AssetRepairTool.Services;

namespace AssetRepairTool.Modules
{
    /// <summary>保存对话框交互结果。</summary>
    public enum SavePathPickOutcome
    {
        /// <summary>用户选择了输出路径，已写入 Presenter 并使旧预览失效。</summary>
        Chosen = 0,

        /// <summary>用户取消对话框，不改变任何状态，也不会执行修复。</summary>
        Cancelled = 1,

        /// <summary>对话框不可用/失败，原因记录在 Presenter.OutputErrorText。</summary>
        Failed = 2,

        /// <summary>当前没有可操作的受支持模型（未选择/非 OBJ/正在执行）。</summary>
        NotAvailable = 3
    }

    /// <summary>
    /// 3D 模型自动修复的界面编排（纯 C#，不依赖 UnityEngine）：
    /// 串联 <see cref="ModelRepairPresenter"/>、<see cref="ModelRepairService"/> 与 <see cref="IFileSavePicker"/>。
    /// 职责：
    /// - 选择输出路径（默认 源文件名_repaired.obj，取消不改状态、不执行）；
    /// - 生成只读预览（由服务层复检/读取/检测并校验路径，Presenter 只绑定结果）；
    /// - 执行修复：BeginExecute 进入“正在修复”状态并锁定参数，CompleteExecute 再次交由服务层复检/重建预览/写入/重新检测，
    ///   服务层异常或选中项变化时如实失败并恢复状态，绝不把旧预览直接当作执行结果；
    /// - 源文件状态变化时使旧预览失效。
    /// </summary>
    public sealed class ModelRepairFlow
    {
        private readonly ModelRepairService _service;
        private readonly IFileSavePicker _savePicker;
        private readonly ModelRepairPresenter _presenter = new ModelRepairPresenter();

        private AssetItem _currentItem;
        private bool _hasPendingExecution;
        private AssetItem _pendingItem;
        private string _pendingOutputPath = string.Empty;
        private IReadOnlyList<string> _pendingRuleIds = Array.Empty<string>();

        public ModelRepairFlow(ModelRepairService service, IFileSavePicker savePicker)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _savePicker = savePicker ?? throw new ArgumentNullException(nameof(savePicker));
        }

        public ModelRepairPresenter Presenter => _presenter;

        public AssetItem CurrentItem => _currentItem;

        public bool HasPendingExecution => _hasPendingExecution;

        /// <summary>
        /// 切换选中素材（null 表示清空选中）：重置输出路径、预览、结果与执行状态。
        /// 幂等约定：同一素材（相同 Id 且同一 FileSnapshot 引用）重复选中不重置任何修复状态，
        /// 也不取消同一素材的排队执行；不同素材或同一 Id 的新快照按切换处理并重置。
        /// </summary>
        public void SelectAsset(AssetItem item)
        {
            bool sameSelection = IsSameAssetSelection(_currentItem, item);
            _currentItem = item;
            _presenter.SetSelection(item);
            if (sameSelection)
            {
                return;
            }

            if (_hasPendingExecution)
            {
                // 排队执行期间切换素材：标记取消，CompleteExecute 将不再调用服务写入。
                _hasPendingExecution = false;
                _pendingItem = null;
                _pendingOutputPath = string.Empty;
                _pendingRuleIds = Array.Empty<string>();
            }
        }

        /// <summary>判断两次选中是否代表同一素材状态（相同 Id 且同一 FileSnapshot 引用）。</summary>
        public static bool IsSameAssetSelection(AssetItem first, AssetItem second)
        {
            if (first == null || second == null)
            {
                return false;
            }

            return string.Equals(first.Id ?? string.Empty, second.Id ?? string.Empty, StringComparison.Ordinal) &&
                   ReferenceEquals(first.FileSnapshot, second.FileSnapshot);
        }

        /// <summary>勾选/取消一条修复规则；状态变化时使旧预览失效。</summary>
        public bool SetRuleSelected(string ruleId, bool selected)
        {
            return _presenter.SetRuleSelected(ruleId, selected);
        }

        /// <summary>
        /// 弹出系统保存对话框选择输出路径。取消时保持原状态不变；失败时在 Presenter 记录错误原因；
        /// 成功时更新输出路径并使旧预览失效。
        /// </summary>
        public SavePathPickOutcome ChooseOutputPath()
        {
            if (_presenter.IsExecuting || _hasPendingExecution)
            {
                return SavePathPickOutcome.NotAvailable;
            }

            AssetItem item = _currentItem;
            if (item == null || !_presenter.IsSupportedSelection)
            {
                return SavePathPickOutcome.NotAvailable;
            }

            FileSaveRequest request = CreateSaveRequest(item);
            FilePickResult result;
            try
            {
                result = _savePicker.PickSaveFile(request);
            }
            catch (Exception ex)
            {
                _presenter.SetOutputError($"打开保存对话框时发生异常：{ex.GetType().Name}: {ex.Message}");
                return SavePathPickOutcome.Failed;
            }

            if (result == null)
            {
                _presenter.SetOutputError("保存对话框未返回结果。");
                return SavePathPickOutcome.Failed;
            }

            switch (result.Status)
            {
                case FilePickStatus.Success:
                    if (result.Paths == null || result.Paths.Length == 0 || string.IsNullOrWhiteSpace(result.Paths[0]))
                    {
                        _presenter.SetOutputError("保存对话框未返回可用的输出路径。");
                        return SavePathPickOutcome.Failed;
                    }

                    _presenter.SetOutputPath(result.Paths[0]);
                    return SavePathPickOutcome.Chosen;

                case FilePickStatus.Cancelled:
                    return SavePathPickOutcome.Cancelled;

                default:
                    string message = string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? "无法打开系统保存对话框。"
                        : result.ErrorMessage;
                    _presenter.SetOutputError(message);
                    return SavePathPickOutcome.Failed;
            }
        }

        /// <summary>
        /// 生成修复预览（只读：不写文件、不写操作日志）。不满足条件时返回 null 且不改变有效状态。
        /// </summary>
        public ModelRepairPreview BuildPreview()
        {
            if (_presenter.IsExecuting || _hasPendingExecution)
            {
                return null;
            }

            if (!_presenter.CanBuildPreview)
            {
                return null;
            }

            AssetItem item = _currentItem;
            if (item == null)
            {
                return null;
            }

            IReadOnlyList<string> ruleIds = _presenter.SelectedRuleIds;
            ModelRepairPreview preview;
            try
            {
                preview = _service.BuildPreview(item, _presenter.OutputPath, ruleIds);
            }
            catch (Exception ex)
            {
                _presenter.SetPreviewError($"生成修复预览时发生异常：{ex.GetType().Name}: {ex.Message}");
                return null;
            }

            if (preview == null)
            {
                _presenter.SetPreviewError("修复服务未返回预览结果。");
                return null;
            }

            _presenter.SetPreview(preview, ruleIds);
            return preview;
        }

        /// <summary>
        /// 进入“正在修复”状态并锁定本次执行的素材、输出路径与规则。
        /// 仅当存在有效且绑定当前素材的可执行预览时成功；执行期间重复调用返回 false。
        /// </summary>
        public bool BeginExecute()
        {
            if (_hasPendingExecution || _presenter.IsExecuting)
            {
                return false;
            }

            if (!_presenter.CanExecute)
            {
                return false;
            }

            AssetItem item = _currentItem;
            if (item == null || !string.Equals(item.Id, _presenter.AssetId, StringComparison.Ordinal))
            {
                return false;
            }

            _pendingItem = item;
            _pendingOutputPath = _presenter.OutputPath;
            _pendingRuleIds = new List<string>(_presenter.SelectedRuleIds).AsReadOnly();

            if (!_presenter.BeginExecuting())
            {
                _pendingItem = null;
                _pendingOutputPath = string.Empty;
                _pendingRuleIds = Array.Empty<string>();
                return false;
            }

            _hasPendingExecution = true;
            return true;
        }

        /// <summary>
        /// 执行已锁定的修复任务（同步）。执行前再次确认选中素材未变化，执行时仍由服务层重新复检并重建预览；
        /// 无论成功、失败或异常都会退出“正在修复”状态。
        /// </summary>
        public ModelRepairResult CompleteExecute()
        {
            if (!_hasPendingExecution)
            {
                return null;
            }

            AssetItem item = _pendingItem;
            string outputPath = _pendingOutputPath;
            IReadOnlyList<string> ruleIds = _pendingRuleIds;
            try
            {
                if (item == null || _currentItem == null || !ReferenceEquals(_currentItem, item) ||
                    !string.Equals(_currentItem.Id, item.Id, StringComparison.Ordinal))
                {
                    _presenter.CancelExecuting("所选素材已变化，本次修复未执行。");
                    return null;
                }

                ModelRepairResult result;
                try
                {
                    result = _service.Execute(item, outputPath, ruleIds);
                }
                catch (Exception ex)
                {
                    _presenter.SetExecutionException($"修复执行发生异常：{ex.GetType().Name}: {ex.Message}", outputPath);
                    return null;
                }

                if (result == null)
                {
                    _presenter.SetExecutionException("修复服务未返回结果，无法确认修复状态。", outputPath);
                    return null;
                }

                _presenter.SetResult(result);
                return result;
            }
            finally
            {
                _hasPendingExecution = false;
                _pendingItem = null;
                _pendingOutputPath = string.Empty;
                _pendingRuleIds = Array.Empty<string>();
                _presenter.EndExecuting();
            }
        }

        /// <summary>放弃尚未真正开始的排队执行（例如页面销毁/切换素材），不触碰任何文件。</summary>
        public void AbortPendingExecution(string reason = null)
        {
            if (!_hasPendingExecution)
            {
                return;
            }

            _hasPendingExecution = false;
            _pendingItem = null;
            _pendingOutputPath = string.Empty;
            _pendingRuleIds = Array.Empty<string>();
            _presenter.CancelExecuting(string.IsNullOrWhiteSpace(reason) ? "本次修复未执行。" : reason);
        }

        /// <summary>切回模块或选中项复检后调用：文件状态不再有效时使旧预览失效（保留历史结果记录）。</summary>
        public void OnSourceFileRecheck(bool isValid, string message)
        {
            if (isValid)
            {
                return;
            }

            string reason = string.IsNullOrWhiteSpace(message)
                ? "源文件状态已发生变化，旧预览已失效，请重新导入或重新生成预览。"
                : "源文件状态已发生变化，旧预览已失效：" + message;
            _presenter.InvalidatePreview(reason, clearResult: false);
        }

        /// <summary>基于源模型构造保存对话框参数（默认文件名 源文件名_repaired.obj、仅 .obj 过滤）。</summary>
        public static FileSaveRequest CreateSaveRequest(AssetItem item)
        {
            var request = new FileSaveRequest
            {
                Title = "选择修复输出文件",
                SuggestedFileName = BuildSuggestedFileName(item != null ? item.FileName : null),
                DefaultExtension = "obj"
            };

            if (item != null)
            {
                request.InitialDirectory = ResolveInitialDirectory(item.FullPath);
            }

            request.Filters.Add(new FileFilter("OBJ 模型文件 (*.obj)", "*.obj"));
            return request;
        }

        private static string BuildSuggestedFileName(string sourceFileName)
        {
            string baseName = string.Empty;
            if (!string.IsNullOrWhiteSpace(sourceFileName))
            {
                try
                {
                    baseName = Path.GetFileNameWithoutExtension(sourceFileName);
                }
                catch (Exception)
                {
                    baseName = string.Empty;
                }
            }

            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = "model";
            }

            return baseName + "_repaired.obj";
        }

        private static string ResolveInitialDirectory(string sourceFullPath)
        {
            if (string.IsNullOrWhiteSpace(sourceFullPath))
            {
                return null;
            }

            try
            {
                string dir = Path.GetDirectoryName(sourceFullPath);
                if (string.IsNullOrEmpty(dir))
                {
                    return null;
                }

                // 输出不能位于源文件所在目录，默认从源目录的父目录开始，减少用户误选。
                string parent = Path.GetDirectoryName(dir);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    return parent;
                }

                return Directory.Exists(dir) ? dir : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
