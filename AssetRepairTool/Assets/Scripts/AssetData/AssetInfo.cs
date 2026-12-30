namespace AssetRepairTool.AssetData
{
    /// <summary>
    /// 素材类型专属信息对象的抽象基类。
    /// 每种素材使用独立子类保存自己的解析结果，避免把不同素材的属性堆在同一个类里。
    /// </summary>
    public abstract class AssetInfo
    {
        protected AssetInfo(string formatName)
        {
            FormatName = formatName ?? string.Empty;
        }

        /// <summary>识别出的格式显示名，例如 PNG、WAV、FBX。</summary>
        public string FormatName { get; }
    }
}
