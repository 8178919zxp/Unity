using System;
using AssetRepairTool.Core;
using AssetRepairTool.Recheck;

namespace AssetRepairTool.AssetData
{
    /// <summary>
    /// 列表中的统一素材记录。只在导入成功后创建；Status 仅允许 Ready 或 Partial。
    /// 类型专属信息保存在 Info（AssetInfo 派生对象）中；
    /// 导入时的文件状态快照保存在 FileSnapshot 中，供任务执行前复检原文件是否仍与导入时一致。
    /// </summary>
    public sealed class AssetItem
    {
        public AssetItem(
            ModuleType moduleType,
            string fileName,
            string fullPath,
            string extension,
            long fileSize,
            AssetImportStatus status,
            AssetInfo info,
            DateTime? importedAt = null,
            string id = null,
            string errorMessage = null,
            AssetFileSnapshot fileSnapshot = null)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                throw new ArgumentException("文件名不能为空。", nameof(fileName));
            }

            if (string.IsNullOrWhiteSpace(fullPath))
            {
                throw new ArgumentException("完整路径不能为空。", nameof(fullPath));
            }

            if (string.IsNullOrWhiteSpace(extension))
            {
                throw new ArgumentException("文件扩展名不能为空。", nameof(extension));
            }

            if (fileSize < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(fileSize), "文件大小不能为负数。");
            }

            if (info == null)
            {
                throw new ArgumentNullException(nameof(info));
            }

            if (!IsInfoCompatible(moduleType, info))
            {
                throw new ArgumentException($"素材类型 {moduleType} 与信息对象类型 {info.GetType().Name} 不匹配。", nameof(info));
            }

            if (status != AssetImportStatus.Ready && status != AssetImportStatus.Partial)
            {
                throw new ArgumentOutOfRangeException(nameof(status), "列表素材状态只能是 Ready 或 Partial。");
            }

            Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id;
            ModuleType = moduleType;
            FileName = fileName;
            FullPath = fullPath;
            Extension = AssetFormatCatalog.NormalizeExtension(extension);
            FileSize = fileSize;
            ImportedAt = importedAt ?? DateTime.Now;
            Status = status;
            Info = info;
            ErrorMessage = errorMessage ?? string.Empty;
            FileSnapshot = fileSnapshot;
        }

        /// <summary>会话内唯一标识（GUID，32 位十六进制字符串）。</summary>
        public string Id { get; }

        /// <summary>所属功能模块。</summary>
        public ModuleType ModuleType { get; }

        /// <summary>文件名称（含扩展名）。</summary>
        public string FileName { get; }

        /// <summary>规范化后的完整文件路径（只读引用，不复制原文件）。</summary>
        public string FullPath { get; }

        /// <summary>小写扩展名，带点，例如 ".png"。</summary>
        public string Extension { get; }

        /// <summary>文件字节数（来自 FileInfo，不读取文件内容）。</summary>
        public long FileSize { get; }

        /// <summary>导入时间。</summary>
        public DateTime ImportedAt { get; }

        /// <summary>导入状态：Ready 或 Partial。</summary>
        public AssetImportStatus Status { get; }

        /// <summary>类型专属信息对象。</summary>
        public AssetInfo Info { get; }

        /// <summary>错误信息；成功导入的记录为空字符串（失败不会创建 AssetItem）。</summary>
        public string ErrorMessage { get; }

        /// <summary>
        /// 导入时记录的文件状态快照（路径、大小、修改时间与可选 SHA-256 内容指纹）。
        /// 捕获失败时为 null，不影响导入成功；此后任务前复检会因缺少快照而阻止执行并提示重新导入。
        /// </summary>
        public AssetFileSnapshot FileSnapshot { get; }

        /// <summary>是否记录了导入时的文件状态快照。</summary>
        public bool HasFileSnapshot => FileSnapshot != null;

        /// <summary>格式显示名（来自 Info.FormatName）。</summary>
        public string FormatName => Info.FormatName;

        /// <summary>易读文件大小，例如 "8.66 KB"。</summary>
        public string SizeText => FileSizeFormatter.Format(FileSize);

        /// <summary>详情区使用的带精确字节数的大小文本。</summary>
        public string SizeDetailText => FileSizeFormatter.FormatWithExactBytes(FileSize);

        /// <summary>列表状态列文本：已导入 / 部分信息。</summary>
        public string StatusText => Status == AssetImportStatus.Partial ? "部分信息" : "已导入";

        /// <summary>界面显示的导入时间文本。</summary>
        public string ImportedAtText => ImportedAt.ToString("yyyy-MM-dd HH:mm:ss");

        private static bool IsInfoCompatible(ModuleType moduleType, AssetInfo info)
        {
            switch (moduleType)
            {
                case ModuleType.Model3D: return info is ModelAssetInfo;
                case ModuleType.Audio: return info is AudioAssetInfo;
                case ModuleType.Image: return info is ImageAssetInfo;
                case ModuleType.Skybox: return info is SkyboxAssetInfo;
                default: return false;
            }
        }
    }
}
