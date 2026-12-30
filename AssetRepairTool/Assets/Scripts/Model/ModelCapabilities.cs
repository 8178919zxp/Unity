using System;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型编解码器声明支持的能力。不同格式天然能力不同：
    /// 例如 OBJ 不支持骨骼与动画，部分格式可能只有只读识别/检测能力而不支持写回。
    /// 调用方与界面必须读取能力声明，不能假设所有格式的读取、检测、写入能力一致。
    /// </summary>
    [Flags]
    public enum ModelCapabilities
    {
        /// <summary>未声明任何能力（注册表拒绝注册此状态的编解码器）。</summary>
        None = 0,

        /// <summary>仅能识别该格式（格式/扩展名层面，不解析内容）。</summary>
        Recognize = 1 << 0,

        /// <summary>可以读取并解析为 ModelDocument。</summary>
        Read = 1 << 1,

        /// <summary>可以生成只读检测报告（ModelInspectionReport）。</summary>
        Inspect = 1 << 2,

        /// <summary>可以导出/写回为文件（仍必须另存为新文件，不覆盖源文件）。</summary>
        Write = 1 << 3,

        /// <summary>支持读取/写出基础网格（顶点与面）。</summary>
        Mesh = 1 << 4,

        /// <summary>支持顶点法线。</summary>
        Normals = 1 << 5,

        /// <summary>支持纹理坐标。</summary>
        TexCoords = 1 << 6,

        /// <summary>支持材质定义与引用。</summary>
        Materials = 1 << 7,

        /// <summary>支持纹理引用（外部路径或嵌入数据）。</summary>
        Textures = 1 << 8,

        /// <summary>支持节点层级。</summary>
        Hierarchy = 1 << 9,

        /// <summary>支持骨骼蒙皮信息。</summary>
        Skins = 1 << 10,

        /// <summary>支持动画信息。</summary>
        Animations = 1 << 11
    }

    /// <summary>能力位判断辅助方法。</summary>
    public static class ModelCapabilityExtensions
    {
        /// <summary>判断 capacity 是否同时包含 flag 中的全部能力位（flag 为 None 时返回 false）。</summary>
        public static bool Has(this ModelCapabilities capabilities, ModelCapabilities flag)
        {
            return flag != ModelCapabilities.None && (capabilities & flag) == flag;
        }
    }
}
