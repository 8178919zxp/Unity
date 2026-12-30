using AssetRepairTool.AssetData;
using AssetRepairTool.Core;

namespace AssetRepairTool.Import
{
    /// <summary>图片基础信息读取器：校验文件头并读取像素宽高，不整图解码。</summary>
    public sealed class ImageInfoReader : IAssetInfoReader
    {
        public AssetInfoReadResult Read(ModuleType moduleType, string fullPath, AssetFormatInfo format)
        {
            if (format == null)
            {
                return AssetInfoReadResult.Failed(ImportErrorCode.InvalidFileHeader, "缺少图片格式信息。");
            }

            ImageHeaderResult headerResult = ImageHeaderReader.Read(fullPath, format.Extension);
            if (!headerResult.Success)
            {
                return AssetInfoReadResult.Failed(headerResult.ErrorCode, headerResult.ErrorMessage, headerResult.HResult);
            }

            return AssetInfoReadResult.Ready(new ImageAssetInfo(format.DisplayName, headerResult.Width, headerResult.Height));
        }
    }
}
