using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>天空盒处理页面控制器（当前阶段仅提供界面占位）。</summary>
    public sealed class SkyboxPageController : ModulePageController
    {
        public SkyboxPageController(VisualTreeAsset template, LoggingService logging)
            : base(ModuleType.Skybox, "天空盒处理", "天空盒处理", template, logging)
        {
        }

        protected override string ImportItemLabel => "天空盒文件";
    }
}
