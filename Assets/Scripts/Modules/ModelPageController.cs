using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Services;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>3D 模型处理页面控制器：真实导入基础信息，不解析模型结构。</summary>
    public sealed class ModelPageController : ModulePageController
    {
        public ModelPageController(VisualTreeAsset template, LoggingService logging, AssetImportService importService, AssetTaskGate taskGate)
            : base(ModuleType.Model3D, "3D 模型", "3D 模型处理", template, logging, importService, taskGate)
        {
        }

        protected override string ImportItemLabel => "模型文件";

        protected override void UpdateDetail(AssetItem item)
        {
            if (item == null)
            {
                SetDetailMeta("未选择素材");
                SetText("detail-file-name", null);
                SetText("detail-format", null);
                SetText("detail-size", null);
                SetText("detail-path", null);
                SetText("detail-imported", null);
                SetText("detail-structure", null);
                return;
            }

            SetDetailMeta(item.FileName, item.FullPath);
            SetText("detail-file-name", item.FileName, item.FullPath);
            SetText("detail-format", item.FormatName);
            SetText("detail-size", item.SizeDetailText);
            SetText("detail-path", item.FullPath, item.FullPath);
            SetText("detail-imported", item.ImportedAtText);
            // 诚实标注：当前阶段并未解析模型结构。
            SetText("detail-structure", "暂未解析（后续阶段）");
        }
    }
}
