namespace AssetRepairTool.Recheck
{
    /// <summary>
    /// 导入阶段是否计算 SHA-256 内容指纹的策略。
    /// 默认只对不超过 32 MB 的文件计算指纹：既能让大多数素材在任务前做“强复检”，
    /// 又避免在导入时对超大文件做耗时哈希（导入操作运行在主线程）。
    /// 超过阈值的文件仍会记录大小与修改时间，任务前复检会退回“弱判定”并在结果说明中明确标注。
    /// </summary>
    public sealed class AssetFileSnapshotPolicy
    {
        /// <summary>默认的内容指纹大小上限：32 MB。</summary>
        public const long DefaultMaxHashFileSizeBytes = 32L * 1024 * 1024;

        /// <summary>默认策略：文件 &gt; 0 字节且 ≤ 32 MB 时计算 SHA-256。</summary>
        public static AssetFileSnapshotPolicy Default { get; } =
            new AssetFileSnapshotPolicy(DefaultMaxHashFileSizeBytes);

        public AssetFileSnapshotPolicy(long maxHashFileSizeBytes)
        {
            if (maxHashFileSizeBytes < 0)
            {
                throw new System.ArgumentOutOfRangeException(
                    nameof(maxHashFileSizeBytes),
                    "内容指纹大小上限不能为负数。");
            }

            MaxHashFileSizeBytes = maxHashFileSizeBytes;
        }

        /// <summary>允许计算内容指纹的最大文件字节数；0 表示导入时一律不计算内容指纹。</summary>
        public long MaxHashFileSizeBytes { get; }

        /// <summary>根据文件字节数判断导入时是否计算 SHA-256 内容指纹。</summary>
        public bool ShouldComputeHash(long fileSize)
        {
            return fileSize > 0 && MaxHashFileSizeBytes > 0 && fileSize <= MaxHashFileSizeBytes;
        }
    }
}
