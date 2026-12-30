namespace AssetRepairTool.AssetData
{
    /// <summary>
    /// 列表中素材记录的导入状态。
    /// 只包含成功进入列表的记录：导入失败统一由 AssetImportResult 返回，不会创建 AssetItem。
    /// </summary>
    public enum AssetImportStatus
    {
        /// <summary>本阶段要求的基础信息已完整读取。</summary>
        Ready,

        /// <summary>已导入并读取基础文件信息，但部分类型专属信息暂不支持解析（例如 MP3/OGG/FLAC 音频参数）。</summary>
        Partial
    }
}
