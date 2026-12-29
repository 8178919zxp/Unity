using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>3D 模型处理页面控制器（当前阶段仅提供界面占位）。</summary>
    public sealed class ModelPageController : ModulePageController
    {
        public ModelPageController(VisualTreeAsset template, LoggingService logging)
            : base(ModuleType.Model3D, "3D 模型", "3D 模型处理", template, logging)
        {
        }

        protected override string ImportItemLabel => "模型文件";
    }
}
