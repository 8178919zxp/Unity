using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Services;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>
    /// 音频处理页面控制器：WAV 显示解析出的时长/采样率/位深/声道；
    /// 其他格式显示“暂不支持解析”，不伪造参数。
    /// </summary>
    public sealed class AudioPageController : ModulePageController
    {
        public AudioPageController(VisualTreeAsset template, LoggingService logging, AssetImportService importService, AssetTaskGate taskGate)
            : base(ModuleType.Audio, "音频处理", "音频处理", template, logging, importService, taskGate)
        {
        }

        protected override string ImportItemLabel => "音频文件";

        protected override void UpdateDetail(AssetItem item)
        {
            if (item == null)
            {
                SetDetailMeta("未选择素材");
                SetText("detail-file-name", null);
                SetText("detail-format", null);
                SetText("detail-size", null);
                SetText("detail-path", null);
                SetText("detail-imported", null);
                SetText("detail-duration", null);
                SetText("detail-sample", null);
                SetText("detail-channels", null);
                return;
            }

            var info = item.Info as AudioAssetInfo;
            string metaText;
            string metaTooltip;
            if (info == null || !info.MetadataParsed)
            {
                metaText = "部分信息 · 暂不支持解析参数";
                metaTooltip = info != null && !string.IsNullOrEmpty(info.MetadataNote) ? info.MetadataNote : item.FullPath;
            }
            else if (item.Status == AssetImportStatus.Partial)
            {
                metaText = "部分信息 · ByteRate 异常";
                metaTooltip = info.MetadataNote;
            }
            else
            {
                metaText = item.FileName;
                metaTooltip = item.FullPath;
            }

            SetDetailMeta(metaText, metaTooltip);
            SetText("detail-file-name", item.FileName, item.FullPath);
            SetText("detail-format", item.FormatName);
            SetText("detail-size", item.SizeDetailText);
            SetText("detail-path", item.FullPath, item.FullPath);
            SetText("detail-imported", item.ImportedAtText);

            if (info == null || !info.MetadataParsed)
            {
                SetText("detail-duration", "暂不支持解析");
                SetText("detail-sample", "暂不支持解析");
                SetText("detail-channels", "暂不支持解析");
                return;
            }

            if (info.DurationSeconds.HasValue)
            {
                double seconds = info.DurationSeconds.Value;
                SetText("detail-duration", $"{info.DurationText}（{seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} 秒）");
            }
            else if (!string.IsNullOrEmpty(info.MetadataNote) && info.MetadataNote.Contains("ByteRate"))
            {
                SetText("detail-duration", "未计算（ByteRate 异常）", info.MetadataNote);
            }
            else
            {
                SetText("detail-duration", "暂不支持解析");
            }

            if (info.SampleRate.HasValue && info.BitsPerSample.HasValue)
            {
                SetText("detail-sample", $"{info.SampleRate.Value} Hz / {info.BitsPerSample.Value} bit");
            }
            else
            {
                SetText("detail-sample", "暂不支持解析");
            }

            SetText("detail-channels", info.Channels.HasValue ? $"{info.Channels.Value} 声道" : "暂不支持解析");
        }
    }
}
