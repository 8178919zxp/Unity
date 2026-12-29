using System;

namespace AssetRepairTool.AssetData
{
    /// <summary>
    /// 音频素材信息。所有参数均可空：未解析或格式暂不支持时保持 null，绝不伪造数值。
    /// </summary>
    public sealed class AudioAssetInfo : AssetInfo
    {
        public AudioAssetInfo(
            string formatName,
            bool metadataParsed,
            int? sampleRate,
            int? channels,
            int? bitsPerSample,
            double? durationSeconds,
            string metadataNote = "")
            : base(formatName)
        {
            MetadataParsed = metadataParsed;
            SampleRate = sampleRate;
            Channels = channels;
            BitsPerSample = bitsPerSample;
            DurationSeconds = durationSeconds;
            MetadataNote = metadataNote ?? string.Empty;
        }

        /// <summary>是否已解析出音频参数（当前阶段仅 WAV 为 true）。</summary>
        public bool MetadataParsed { get; }

        /// <summary>采样率（Hz）；未解析时为 null。</summary>
        public int? SampleRate { get; }

        /// <summary>声道数；未解析时为 null。</summary>
        public int? Channels { get; }

        /// <summary>位深（bit）；未解析时为 null。</summary>
        public int? BitsPerSample { get; }

        /// <summary>时长（秒）；未解析或无法计算时为 null。</summary>
        public double? DurationSeconds { get; }

        /// <summary>参数解析限制或说明，例如“该格式音频参数暂不支持解析”。</summary>
        public string MetadataNote { get; }

        /// <summary>仅读取基础文件信息、不解析音频参数时使用。</summary>
        public static AudioAssetInfo BasicOnly(string formatName, string metadataNote)
        {
            return new AudioAssetInfo(formatName, false, null, null, null, null, metadataNote);
        }

        /// <summary>格式化时长（mm:ss.ff）；无法解析时返回“—”。</summary>
        public string DurationText
        {
            get
            {
                if (!DurationSeconds.HasValue || double.IsNaN(DurationSeconds.Value) || double.IsInfinity(DurationSeconds.Value))
                {
                    return "—";
                }

                TimeSpan time = TimeSpan.FromSeconds(Math.Max(0d, DurationSeconds.Value));
                return time.TotalHours >= 1
                    ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds / 10:00}"
                    : $"{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds / 10:00}";
            }
        }
    }
}
