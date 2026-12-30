using AssetRepairTool.AssetData;
using AssetRepairTool.Core;

namespace AssetRepairTool.Import
{
    /// <summary>
    /// 音频基础信息读取器。
    /// - WAV：解析文件头参数（采样率、声道、位深、时长）；
    /// - MP3 / OGG / FLAC：本阶段仅读取基础文件信息，返回 Partial，不伪造音频参数。
    /// </summary>
    public sealed class AudioInfoReader : IAssetInfoReader
    {
        public AssetInfoReadResult Read(ModuleType moduleType, string fullPath, AssetFormatInfo format)
        {
            if (format == null)
            {
                return AssetInfoReadResult.Failed(ImportErrorCode.InvalidFileHeader, "缺少音频格式信息。");
            }

            if (format.Extension == ".wav")
            {
                WavHeaderResult wavResult = WavHeaderReader.Read(fullPath);
                if (!wavResult.Success)
                {
                    return AssetInfoReadResult.Failed(wavResult.ErrorCode, wavResult.ErrorMessage, wavResult.HResult);
                }

                WavHeaderInfo header = wavResult.Header;
                var info = new AudioAssetInfo(
                    format.DisplayName,
                    true,
                    header.SampleRate,
                    header.Channels,
                    header.BitsPerSample,
                    header.DurationSeconds,
                    header.Note);

                if (header.IsPartial)
                {
                    return AssetInfoReadResult.Partial(info, header.Note);
                }

                return AssetInfoReadResult.Ready(info);
            }

            // 其他音频格式仅做扩展名识别，不读取/猜测时长、采样率、声道等参数。
            string note = $"{format.DisplayName} 音频参数暂不支持解析，仅读取基础文件信息。";
            AudioAssetInfo basicInfo = AudioAssetInfo.BasicOnly(format.DisplayName, note);
            return AssetInfoReadResult.Partial(basicInfo, note);
        }
    }
}
