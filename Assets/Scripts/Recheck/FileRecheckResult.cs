using System;
using AssetRepairTool.AssetData;

namespace AssetRepairTool.Recheck
{
    /// <summary>
    /// 文件状态复检结果，供素材任务入口判断是否继续执行并向界面返回明确说明。
    /// </summary>
    public sealed class FileRecheckResult
    {
        private FileRecheckResult(
            FileRecheckStatus status,
            string message,
            string pathUsed,
            long? expectedSize,
            long? actualSize,
            DateTime? expectedLastWriteTimeUtc,
            DateTime? actualLastWriteTimeUtc,
            bool timestampChanged,
            bool contentHashVerified)
        {
            Status = status;
            Message = message ?? string.Empty;
            PathUsed = pathUsed ?? string.Empty;
            ExpectedSize = expectedSize;
            ActualSize = actualSize;
            ExpectedLastWriteTimeUtc = expectedLastWriteTimeUtc;
            ActualLastWriteTimeUtc = actualLastWriteTimeUtc;
            TimestampChanged = timestampChanged;
            ContentHashVerified = contentHashVerified;
        }

        public FileRecheckStatus Status { get; }

        /// <summary>仅当 Status 为 Ok 时为 true。</summary>
        public bool IsValid => Status == FileRecheckStatus.Ok;

        /// <summary>可直接展示到 UI / 操作日志的中文说明。</summary>
        public string Message { get; }

        /// <summary>本次实际检查使用的规范化路径；无效路径时可能为空。</summary>
        public string PathUsed { get; }

        public long? ExpectedSize { get; }
        public long? ActualSize { get; }
        public DateTime? ExpectedLastWriteTimeUtc { get; }
        public DateTime? ActualLastWriteTimeUtc { get; }

        /// <summary>最后写入时间是否与快照不同（Ok 且内容指纹一致时为 true，仅表示文件被触碰）。</summary>
        public bool TimestampChanged { get; }

        /// <summary>本次复检是否实际比较了 SHA-256 内容指纹。</summary>
        public bool ContentHashVerified { get; }

        internal static FileRecheckResult Ok(
            string message,
            string pathUsed,
            AssetFileSnapshot expected,
            long actualSize,
            DateTime actualLastWriteTimeUtc,
            bool timestampChanged,
            bool contentHashVerified)
        {
            return new FileRecheckResult(
                FileRecheckStatus.Ok,
                message,
                pathUsed,
                expected?.FileSize,
                actualSize,
                expected != null && expected.HasLastWriteTime ? expected.LastWriteTimeUtc : (DateTime?)null,
                actualLastWriteTimeUtc,
                timestampChanged,
                contentHashVerified);
        }

        internal static FileRecheckResult Fail(
            FileRecheckStatus status,
            string message,
            string pathUsed,
            AssetFileSnapshot expected,
            long? actualSize = null,
            DateTime? actualLastWriteTimeUtc = null)
        {
            return new FileRecheckResult(
                status,
                message,
                pathUsed,
                expected?.FileSize,
                actualSize,
                expected != null && expected.HasLastWriteTime ? expected.LastWriteTimeUtc : (DateTime?)null,
                actualLastWriteTimeUtc,
                false,
                false);
        }

        /// <summary>格式化大小与字节数，用于错误说明。</summary>
        internal static string FormatSize(long bytes)
        {
            return $"{FileSizeFormatter.Format(bytes)}（{bytes} 字节）";
        }
    }
}
