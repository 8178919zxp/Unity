namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型写入选项。默认不允许覆盖已有文件，也不允许覆盖源文件（源文件只读是全局约束）。
    /// 后续格式如需导出材质库等选项，可按需在此扩展，避免把格式专属参数塞进 IModelCodec。
    /// </summary>
    public sealed class ModelWriteOptions
    {
        /// <summary>是否允许覆盖已存在的输出文件；默认 false。</summary>
        public bool AllowOverwrite { get; set; }

        /// <summary>每次返回一份全新的默认选项（AllowOverwrite=false），避免共享实例被意外修改。</summary>
        public static ModelWriteOptions Default => new ModelWriteOptions();
    }
}
