namespace AssetRepairTool.AssetData
{
    /// <summary>
    /// 天空盒素材基础信息。本阶段只识别格式，不进行六面识别、预览或转换。
    /// </summary>
    public sealed class SkyboxAssetInfo : AssetInfo
    {
        public SkyboxAssetInfo(string formatName)
            : base(formatName)
        {
        }
    }
}
