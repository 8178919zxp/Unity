using System;
using System.Collections.Generic;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 统一的模型文档：各格式编解码器读取后的中间表示，也是写回/导出的输入。
    /// 本阶段只包含 S2/S3 实际需要的数据（层级、网格、材质、纹理引用、警告、能力声明）；
    /// 蒙皮与动画仅通过 ModelCapabilities 声明能力位，数据建模待对应格式接入时扩展。
    /// </summary>
    public sealed class ModelDocument
    {
        public ModelDocument(string sourceFormat, ModelCapabilities capabilities, string sourcePath = "")
        {
            string normalizedFormat = NormalizeFormatId(sourceFormat);
            if (normalizedFormat.Length == 0)
            {
                throw new ArgumentException("源格式 ID 不能为空。", nameof(sourceFormat));
            }

            SourceFormat = normalizedFormat;
            Capabilities = capabilities;
            SourcePath = sourcePath ?? string.Empty;
        }

        /// <summary>源格式 ID（小写、无点，例如 "obj"）。</summary>
        public string SourceFormat { get; }

        /// <summary>源文件完整路径；用于导出时防止写回源文件，程序构造的文档可为空。</summary>
        public string SourcePath { get; set; }

        /// <summary>生成该文档的编解码器声明的能力快照。</summary>
        public ModelCapabilities Capabilities { get; }

        /// <summary>节点层级（对象/组）。</summary>
        public List<ModelNode> Hierarchy { get; } = new List<ModelNode>();

        /// <summary>网格列表。</summary>
        public List<ModelMesh> Meshes { get; } = new List<ModelMesh>();

        /// <summary>材质列表。</summary>
        public List<ModelMaterial> Materials { get; } = new List<ModelMaterial>();

        /// <summary>纹理引用列表。</summary>
        public List<ModelTexture> Textures { get; } = new List<ModelTexture>();

        /// <summary>材质库引用列表（例如 OBJ 的 mtllib 文件名，按出现顺序保留；本原型不解析库文件内容）。</summary>
        public List<string> MaterialLibraryReferences { get; } = new List<string>();

        /// <summary>读取阶段的非致命警告文本（致命问题通过 ModelReadResult / 检测报告表达）。</summary>
        public List<string> Warnings { get; } = new List<string>();

        private static string NormalizeFormatId(string formatId)
        {
            if (string.IsNullOrWhiteSpace(formatId))
            {
                return string.Empty;
            }

            string normalized = formatId.Trim().ToLowerInvariant();
            if (normalized.StartsWith(".", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(1);
            }

            return normalized;
        }
    }
}
