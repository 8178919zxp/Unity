namespace AssetRepairTool.Model
{
    /// <summary>
    /// 材质定义（当前仅包含 S2/S3 需要的名称、漫反射颜色与贴图引用下标；
    /// PBR/透明度等属性待对应格式接入时按需扩展）。
    /// </summary>
    public sealed class ModelMaterial
    {
        /// <summary>材质名称（例如 OBJ usemtl / MTL newmtl 名称）。</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>漫反射颜色（RGB，默认 0.8）。</summary>
        public ModelVector3 DiffuseColor { get; set; } = new ModelVector3(0.8f, 0.8f, 0.8f);

        /// <summary>漫反射贴图下标（指向 ModelDocument.Textures）；-1 表示未引用贴图。</summary>
        public int DiffuseTextureIndex { get; set; } = -1;
    }
}
