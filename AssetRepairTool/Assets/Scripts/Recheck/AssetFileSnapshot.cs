using System;
using AssetRepairTool.AssetData;

namespace AssetRepairTool.Recheck
{
    /// <summary>
    /// 导入时记录的文件状态快照，作为后续复检的基准。
    /// 只保存元数据与可选的内容指纹，不保存文件内容，也不持有文件句柄。
    /// </summary>
    public sealed class AssetFileSnapshot
    {
        public AssetFileSnapshot(
            string fullPath,
            string fileName,
            string extension,
            long fileSize,
            DateTime lastWriteTimeUtc,
            string contentSha256 = null)
        {
            FullPath = fullPath ?? string.Empty;
            FileName = fileName ?? string.Empty;
            Extension = AssetFormatCatalog.NormalizeExtension(extension);
            FileSize = fileSize;
            LastWriteTimeUtc = lastWriteTimeUtc;
            ContentSha256 = string.IsNullOrWhiteSpace(contentSha256)
                ? null
                : contentSha256.Trim().ToLowerInvariant();
        }

        /// <summary>规范化后的完整路径。</summary>
        public string FullPath { get; }

        /// <summary>文件名（含扩展名）。</summary>
        public string FileName { get; }

        /// <summary>规范化扩展名（小写带点）。</summary>
        public string Extension { get; }

        /// <summary>导入时文件字节数。</summary>
        public long FileSize { get; }

        /// <summary>导入时文件最后写入时间（UTC）。</summary>
        public DateTime LastWriteTimeUtc { get; }

        /// <summary>可选的 SHA-256 内容指纹（小写十六进制）；未计算时为 null。</summary>
        public string ContentSha256 { get; }

        /// <summary>是否记录了内容指纹。</summary>
        public bool HasContentHash => !string.IsNullOrEmpty(ContentSha256);

        /// <summary>是否记录了有效的最后写入时间（默认值视为未记录）。</summary>
        public bool HasLastWriteTime => LastWriteTimeUtc != default;
    }
}
