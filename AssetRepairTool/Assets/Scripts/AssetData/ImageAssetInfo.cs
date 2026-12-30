using System;

namespace AssetRepairTool.AssetData
{
    /// <summary>
    /// 图片素材基础信息：格式与像素宽高（由文件头读取，不整图解码）。
    /// </summary>
    public sealed class ImageAssetInfo : AssetInfo
    {
        public ImageAssetInfo(string formatName, int width, int height)
            : base(formatName)
        {
            if (width <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width), "图片宽度必须大于 0。");
            }

            if (height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(height), "图片高度必须大于 0。");
            }

            Width = width;
            Height = height;
        }

        public int Width { get; }

        public int Height { get; }

        public long PixelCount => (long)Width * Height;

        /// <summary>界面显示用的尺寸文本，例如“1280 × 720”。</summary>
        public string DimensionText => $"{Width} × {Height}";
    }
}
