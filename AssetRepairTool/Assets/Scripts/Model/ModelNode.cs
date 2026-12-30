namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型层级节点（对象/组的抽象）。当前只记录名称、父节点与关联网格；
    /// 变换、骨骼等字段未在本阶段建模，待对应格式（glTF/FBX）接入时再扩展。
    /// </summary>
    public sealed class ModelNode
    {
        /// <summary>节点名称（例如 OBJ 的 o / g 名称）。</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>父节点下标（指向 ModelDocument.Hierarchy）；-1 表示根节点。</summary>
        public int ParentIndex { get; set; } = -1;

        /// <summary>关联网格下标（指向 ModelDocument.Meshes）；-1 表示无关联网格。</summary>
        public int MeshIndex { get; set; } = -1;
    }
}
