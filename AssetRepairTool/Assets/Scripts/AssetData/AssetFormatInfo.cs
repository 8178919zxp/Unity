using System;

namespace AssetRepairTool.AssetData
{
    /// <summary>单个受支持格式的定义：扩展名与显示名称。</summary>
    public sealed class AssetFormatInfo
    {
        public AssetFormatInfo(string extension, string displayName)
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                throw new ArgumentException("扩展名不能为空。", nameof(extension));
            }

            if (string.IsNullOrWhiteSpace(displayName))
            {
                throw new ArgumentException("格式显示名不能为空。", nameof(displayName));
            }

            Extension = AssetFormatCatalog.NormalizeExtension(extension);
            DisplayName = displayName;
        }

        /// <summary>规范化扩展名（小写、带点），例如 ".png"。</summary>
        public string Extension { get; }

        /// <summary>格式显示名，例如 "PNG"。</summary>
        public string DisplayName { get; }

        /// <summary>对话框通配符，例如 "*.png"。</summary>
        public string Pattern => "*" + Extension;
    }
}
