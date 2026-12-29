using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>图片处理页面控制器（当前阶段仅提供界面占位）。</summary>
    public sealed class ImagePageController : ModulePageController
    {
        public ImagePageController(VisualTreeAsset template, LoggingService logging)
            : base(ModuleType.Image, "图片处理", "图片处理", template, logging)
        {
        }

        protected override string ImportItemLabel => "图片文件";
    }
}
