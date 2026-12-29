using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Services;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>
    /// 图片处理页面控制器：展示格式与像素宽高，并在限额内使用最多一张 Texture2D 显示预览。
    /// 预览失败、超限或不可预览只影响预览区域，不影响已导入的素材记录与基础信息。
    /// </summary>
    public sealed class ImagePageController : ModulePageController
    {
        private readonly ImagePreviewLoader _previewLoader = new ImagePreviewLoader();
        private readonly Image _previewImage;
        private readonly VisualElement _previewPlaceholder;
        private readonly Label _previewTitle;
        private readonly Label _previewDesc;

        public ImagePageController(VisualTreeAsset template, LoggingService logging, AssetImportService importService, AssetTaskGate taskGate)
            : base(ModuleType.Image, "图片处理", "图片处理", template, logging, importService, taskGate)
        {
            _previewImage = Root.Q<Image>("preview-image");
            _previewPlaceholder = Root.Q<VisualElement>("preview-placeholder");
            _previewTitle = Root.Q<Label>("preview-title");
            _previewDesc = Root.Q<Label>("preview-desc");

            if (_previewImage == null || _previewPlaceholder == null || _previewTitle == null || _previewDesc == null)
            {
                Debug.LogError("[ImagePageController] 图片页缺少预览节点（preview-image / preview-placeholder / preview-title / preview-desc）。");
            }
        }

        protected override string ImportItemLabel => "图片文件";

        protected override void UpdateDetail(AssetItem item)
        {
            if (item == null)
            {
                SetDetailMeta("未选择图片");
                SetText("detail-file-name", null);
                SetText("detail-format", null);
                SetText("detail-dimensions", null);
                SetText("detail-size", null);
                SetText("detail-path", null);
                SetText("detail-imported", null);
                return;
            }

            var info = item.Info as ImageAssetInfo;
            SetDetailMeta(item.FileName, item.FullPath);
            SetText("detail-file-name", item.FileName, item.FullPath);
            SetText("detail-format", item.FormatName);
            SetText("detail-dimensions", info != null ? $"{info.Width} × {info.Height} 像素" : null);
            SetText("detail-size", item.SizeDetailText);
            SetText("detail-path", item.FullPath, item.FullPath);
            SetText("detail-imported", item.ImportedAtText);
        }

        protected override void OnSelectedItemChanged(AssetItem item)
        {
            ImagePreviewLoadResult result = _previewLoader.Load(item);
            if (result.HasTexture && _previewImage != null && _previewPlaceholder != null)
            {
                _previewImage.image = result.Texture;
                _previewImage.scaleMode = ScaleMode.ScaleToFit;
                _previewImage.RemoveFromClassList("hidden");
                _previewPlaceholder.AddToClassList("hidden");
                return;
            }

            ClearPreviewVisual();
            if (_previewTitle != null)
            {
                _previewTitle.text = string.IsNullOrEmpty(result.Title) ? "图片预览占位区域" : result.Title;
            }

            if (_previewDesc != null)
            {
                _previewDesc.text = string.IsNullOrEmpty(result.Description)
                    ? "导入并选择 PNG / JPG 后将在此显示预览"
                    : result.Description;
            }
        }

        public override void OnActivated()
        {
            // 从其他模块切回图片页时，如果之前有选中项则按当前规则重新加载预览。
            if (SelectedItem != null)
            {
                OnSelectedItemChanged(SelectedItem);
            }
        }

        public override void OnDeactivated()
        {
            // 离开图片模块时释放预览纹理，保证不长期占用纹理内存。
            _previewLoader.Release();
            ClearPreviewVisual();
        }

        private void ClearPreviewVisual()
        {
            if (_previewImage != null)
            {
                _previewImage.image = null;
                _previewImage.AddToClassList("hidden");
            }

            if (_previewPlaceholder != null)
            {
                _previewPlaceholder.RemoveFromClassList("hidden");
            }
        }

        public override void Dispose()
        {
            _previewLoader.Release();
            ClearPreviewVisual();
            base.Dispose();
        }
    }
}
