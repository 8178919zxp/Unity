using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>
    /// 功能模块页面控制器的基类。
    /// 负责实例化 UXML 模板、绑定“导入 / 修复操作”占位按钮并写入占位日志；
    /// 各具体模块继承后只需提供名称与页面模板，后续可在此扩展各自独立的业务逻辑。
    /// </summary>
    public abstract class ModulePageController
    {
        protected ModulePageController(
            ModuleType moduleType,
            string moduleName,
            string pageTitle,
            VisualTreeAsset template,
            LoggingService logging)
        {
            ModuleType = moduleType;
            ModuleName = moduleName;
            PageTitle = pageTitle;
            Logging = logging;

            Root = template.Instantiate();
            Root.AddToClassList("module-page");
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

        /// <summary>导入按钮的日志描述对象，例如“模型文件”。</summary>
        protected abstract string ImportItemLabel { get; }

        /// <summary>
        /// 绑定页面中的按钮事件。由主控制器在页面挂载后调用一次。
        /// </summary>
        public virtual void Initialize()
        {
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
        }

        private void OnImportClicked()
        {
            Logging.Add(
                ModuleName,
                $"「导入{ImportItemLabel}」为界面占位操作，尚未接入实际文件读取与解析",
                LogResult.Placeholder);
        }

        private void OnPlaceholderAction(string actionName)
        {
            Logging.Add(
                ModuleName,
                $"「{actionName}」为界面占位操作，尚未接入实际处理逻辑",
                LogResult.Placeholder);
        }
    }
}
