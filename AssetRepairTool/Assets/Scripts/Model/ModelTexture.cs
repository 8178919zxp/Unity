namespace AssetRepairTool.Model
{
    /// <summary>
    /// 纹理引用。Path 保留源文件中的引用形式（相对或绝对），本阶段不读取纹理内容、不复制纹理文件。
    /// </summary>
    public sealed class ModelTexture
    {
        /// <summary>纹理名称（可选）。</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>源文件中的纹理引用路径（例如 OBJ 的 map_Kd 路径）；可能为相对路径。</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>纹理数据是否嵌入模型文件内部（OBJ 为 false；FBX/GLB 等格式后续可能为 true）。</summary>
        public bool IsEmbedded { get; set; }
    }
}
