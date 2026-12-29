using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Services;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>天空盒处理页面控制器：仅读取基础文件信息，不转换、不预览实际内容。</summary>
    public sealed class SkyboxPageController : ModulePageController
    {
        public SkyboxPageController(VisualTreeAsset template, LoggingService logging, AssetImportService importService, AssetTaskGate taskGate)
            : base(ModuleType.Skybox, "天空盒处理", "天空盒处理", template, logging, importService, taskGate)
        {
        }

        protected override string ImportItemLabel => "天空盒文件";

        protected override void UpdateDetail(AssetItem item)
        {
            if (item == null)
            {
                SetDetailMeta("未选择天空盒");
                SetText("detail-file-name", null);
                SetText("detail-format", null);
                SetText("detail-size", null);
                SetText("detail-path", null);
                SetText("detail-imported", null);
                return;
            }

            SetDetailMeta(item.FileName, item.FullPath);
            SetText("detail-file-name", item.FileName, item.FullPath);
            SetText("detail-format", item.FormatName);
            SetText("detail-size", item.SizeDetailText);
            SetText("detail-path", item.FullPath, item.FullPath);
            SetText("detail-imported", item.ImportedAtText);
        }
    }
}
