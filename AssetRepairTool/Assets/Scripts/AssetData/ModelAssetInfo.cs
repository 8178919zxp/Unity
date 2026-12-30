namespace AssetRepairTool.AssetData
{
    /// <summary>
    /// 3D 模型的基础信息。本阶段只识别格式并读取文件基础信息，不解析网格、骨骼或动画结构。
    /// </summary>
    public sealed class ModelAssetInfo : AssetInfo
    {
        public ModelAssetInfo(string formatName)
            : base(formatName)
        {
        }
    }
}
