using System;
using System.Collections.Generic;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Services;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>
    /// 功能模块页面控制器的基类。
    /// 负责实例化 UXML 模板、接入 AssetImportService（导入/清空/移除/列表刷新）、
    /// 维护当前选中素材，并把详情渲染委托给子类；修复操作按钮仍保持界面占位。
    /// </summary>
    public abstract class ModulePageController : IDisposable
    {
        private bool _initialized;
        private bool _disposed;

        protected ModulePageController(
            ModuleType moduleType,
            string moduleName,
            string pageTitle,
            VisualTreeAsset template,
            LoggingService logging,
            AssetImportService importService)
        {
            ModuleType = moduleType;
            ModuleName = moduleName;
            PageTitle = pageTitle;
            Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            ImportService = importService ?? throw new ArgumentNullException(nameof(importService));

            Root = template.Instantiate();
            Root.AddToClassList("module-page");
            ListView = new AssetListView(Root);
        }

        /// <summary>模块类型，供主控制器建立页面映射。</summary>
        public ModuleType ModuleType { get; }

        /// <summary>模块简称，例如“3D 模型”“图片处理”，用于导航日志与操作日志的类型列。</summary>
        public string ModuleName { get; }

        /// <summary>页面标题，例如“3D 模型处理”。</summary>
        public string PageTitle { get; }

        /// <summary>页面根元素（TemplateContainer），由主控制器挂到工作区容器中。</summary>
        public VisualElement Root { get; }

        protected LoggingService Logging { get; }

        protected AssetImportService ImportService { get; }

        protected AssetListView ListView { get; }

        /// <summary>当前选中的素材记录；未选中时为 null。</summary>
        protected AssetItem SelectedItem { get; private set; }

        /// <summary>导入对象的描述，例如“模型文件”（保留给日志/扩展使用）。</summary>
        protected abstract string ImportItemLabel { get; }

        /// <summary>
        /// 初始化页面：绑定导入按钮、挂载列表事件、订阅服务列表变更并显示当前列表。
        /// 由主控制器在页面挂载后调用一次。子类须在构造函数中完成自身控件查询。
        /// </summary>
        public virtual void Initialize()
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;

            var importButton = Root.Q<Button>("btn-import");
            if (importButton != null)
            {
                importButton.clicked += OnImportClicked;
            }
            else
            {
                Debug.LogError($"[{GetType().Name}] 页面模板中缺少 btn-import 按钮。");
            }

            var actionButtons = Root.Query<Button>(className: "js-placeholder-action").ToList();
            foreach (var button in actionButtons)
            {
                // 先用局部变量保存按钮文字，避免闭包捕获循环变量引发的问题。
                string actionName = button.text;
                button.clicked += () => OnPlaceholderAction(actionName);
            }

            ListView.ItemSelected += OnListItemSelected;
            ListView.RemoveRequested += OnListItemRemoveRequested;
            ListView.ClearRequested += OnListClearRequested;
            ImportService.ModuleListChanged += OnModuleListChanged;

            RefreshFromService();
            UpdateDetail(null);
            OnSelectedItemChanged(null);
        }

        /// <summary>页面切换到前台时调用（图片页可在此恢复预览）。</summary>
        public virtual void OnActivated()
        {
        }

        /// <summary>页面切换到后台时调用（图片页在此释放预览纹理）。</summary>
        public virtual void OnDeactivated()
        {
        }

        /// <summary>根据选中的素材刷新详情区；item 为 null 时显示空状态。</summary>
        protected abstract void UpdateDetail(AssetItem item);

        /// <summary>选中项变化时的扩展钩子（图片页用于加载/释放预览）。</summary>
        protected virtual void OnSelectedItemChanged(AssetItem item)
        {
        }

        private void OnImportClicked()
        {
            IReadOnlyList<AssetImportResult> results = ImportService.ImportFromPicker(ModuleType);
            if (results == null || results.Count == 0)
            {
                return;
            }

            // 多选导入时自动选中最后一个成功导入的记录；失败/取消不会改变当前选中。
            AssetItem lastSuccess = null;
            for (int i = results.Count - 1; i >= 0; i--)
            {
                AssetImportResult result = results[i];
                if (result != null && result.Success && result.Item != null)
                {
                    lastSuccess = result.Item;
                    break;
                }
            }

            if (lastSuccess == null)
            {
                return;
            }

            IReadOnlyList<AssetItem> items = ImportService.GetItems(ModuleType);
            AssetItem inList = FindById(items, lastSuccess.Id) ?? lastSuccess;
            SelectItem(inList);
        }

        private void OnListItemSelected(AssetItem item)
        {
            if (item == null)
            {
                return;
            }

            SelectItem(item);
        }

        private void OnListItemRemoveRequested(AssetItem item)
        {
            if (item == null)
            {
                return;
            }

            ImportService.Remove(ModuleType, item.Id);
        }

        private void OnListClearRequested()
        {
            ImportService.Clear(ModuleType);
        }

        private void OnModuleListChanged(ModuleType moduleType)
        {
            if (moduleType == ModuleType)
            {
                RefreshFromService();
            }
        }

        /// <summary>从服务同步当前模块列表，并在选中项已被移除时重置详情与预览。</summary>
        protected void RefreshFromService()
        {
            if (_disposed)
            {
                return;
            }

            IReadOnlyList<AssetItem> items = ImportService.GetItems(ModuleType);

            if (SelectedItem != null && FindById(items, SelectedItem.Id) == null)
            {
                SelectedItem = null;
                UpdateDetail(null);
                OnSelectedItemChanged(null);
            }

            ListView.SetItems(items);
            ListView.SetSelected(SelectedItem != null ? SelectedItem.Id : null);
        }

        protected void SelectItem(AssetItem item)
        {
            SelectedItem = item;
            ListView.SetSelected(item != null ? item.Id : null);
            UpdateDetail(item);
            OnSelectedItemChanged(item);
        }

        private static AssetItem FindById(IReadOnlyList<AssetItem> items, string id)
        {
            if (items == null || string.IsNullOrEmpty(id))
            {
                return null;
            }

            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Id == id)
                {
                    return items[i];
                }
            }

            return null;
        }

        private void OnPlaceholderAction(string actionName)
        {
            Logging.Add(
                ModuleName,
                $"「{actionName}」为界面占位操作，尚未接入实际处理逻辑",
                LogResult.Placeholder);
        }

        // -------------------------- 详情区文本辅助方法 --------------------------

        protected void SetDetailMeta(string text, string tooltip = "")
        {
            Label meta = Root.Q<Label>("detail-meta");
            if (meta == null)
            {
                return;
            }

            meta.text = string.IsNullOrEmpty(text) ? "未选择素材" : text;
            meta.tooltip = tooltip ?? string.Empty;
        }

        protected void SetText(string labelName, string text)
        {
            SetText(labelName, text, string.Empty);
        }

        protected void SetText(string labelName, string text, string tooltip)
        {
            Label label = Root.Q<Label>(labelName);
            if (label == null)
            {
                return;
            }

            label.text = string.IsNullOrEmpty(text) ? "—" : text;
            label.tooltip = tooltip ?? string.Empty;
        }

        public virtual void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ImportService.ModuleListChanged -= OnModuleListChanged;
            ListView.ItemSelected -= OnListItemSelected;
            ListView.RemoveRequested -= OnListItemRemoveRequested;
            ListView.ClearRequested -= OnListClearRequested;
            ListView.Dispose();
            SelectedItem = null;
        }
    }
}
