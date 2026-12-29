using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>音频处理页面控制器（当前阶段仅提供界面占位）。</summary>
    public sealed class AudioPageController : ModulePageController
    {
        public AudioPageController(VisualTreeAsset template, LoggingService logging)
            : base(ModuleType.Audio, "音频处理", "音频处理", template, logging)
        {
        }

        protected override string ImportItemLabel => "音频文件";
    }
}
