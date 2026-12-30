using System;
using System.Collections.Generic;

namespace AssetRepairTool.Images
{
    public enum ImageIssueSeverity { Info = 0, Warning = 1, Error = 2 }

    public enum ImageRepairDisposition
    {
        None = 0,
        AutoRepairable = 1,
        DetectOnly = 2,
        NeedsManual = 3
    }

    /// <summary>图片检测记录状态：与模型模块一致地区分"检测结果"与"未能完成检测"。</summary>
    public enum ImageInspectionState
    {
        Clean = 0,
        HasWarnings = 1,
        HasErrors = 2,
        FileCheckFailed = 3,
        UnsupportedFormat = 4,
        InspectionFailed = 5,
        Stale = 6
    }

    public static class ImageIssueCodes
    {
        public const string PngInvalidSignature = "png_invalid_signature";
        public const string PngLeadingData = "png_leading_data";
        public const string PngTruncatedChunk = "png_truncated_chunk";
        public const string PngInvalidChunkType = "png_invalid_chunk_type";
        public const string PngChunkLengthOutOfBounds = "png_chunk_length_out_of_bounds";
        public const string PngMissingIhdr = "png_missing_ihdr";
        public const string PngInvalidIhdr = "png_invalid_ihdr";
        public const string PngIhdrCrcMismatch = "png_ihdr_crc_mismatch";
        public const string PngPlteCrcMismatch = "png_plte_crc_mismatch";
        public const string PngAncillaryCrcMismatch = "png_ancillary_crc_mismatch";
        public const string PngIdatCrcMismatch = "png_idat_crc_mismatch";
        public const string PngUnknownCriticalChunk = "png_unknown_critical_chunk";
        public const string PngMissingPlte = "png_missing_plte";
        public const string PngInvalidPlte = "png_invalid_plte";
        public const string PngMissingIdat = "png_missing_idat";
        public const string PngIdatNotConsecutive = "png_idat_not_consecutive";
        public const string PngMissingIend = "png_missing_iend";
        public const string PngTrailingData = "png_trailing_data";
        public const string PngTrailingEmbeddedImage = "png_trailing_data_embedded_image";

        public const string JpegInvalidSoi = "jpeg_invalid_soi";
        public const string JpegLeadingData = "jpeg_leading_data";
        public const string JpegInvalidSegmentLength = "jpeg_invalid_segment_length";
        public const string JpegTruncatedSegment = "jpeg_truncated_segment";
        public const string JpegMissingSof = "jpeg_missing_sof";
        public const string JpegInvalidSof = "jpeg_invalid_sof";
        public const string JpegMissingSos = "jpeg_missing_sos";
        public const string JpegTruncatedEntropyData = "jpeg_truncated_entropy_data";
        public const string JpegMissingEoi = "jpeg_missing_eoi";
        public const string JpegDnlMarker = "jpeg_dnl_marker";
        public const string JpegMpfMultiPicture = "jpeg_mpf_multi_picture";
        public const string JpegExoticSof = "jpeg_exotic_sof";
        public const string JpegTrailingData = "jpeg_trailing_data";
        public const string JpegTrailingEmbeddedImage = "jpeg_trailing_data_embedded_image";

        public const string BmpInvalidSignature = "bmp_invalid_signature";
        public const string BmpTruncatedHeader = "bmp_truncated_header";
        public const string BmpInvalidDibSize = "bmp_invalid_dib_size";
        public const string BmpInvalidDimensions = "bmp_invalid_dimensions";
        public const string BmpUnsupportedVariant = "bmp_unsupported_variant";
        public const string BmpInvalidPixelOffset = "bmp_invalid_pixel_offset";
        public const string BmpInvalidPalette = "bmp_invalid_palette";
        public const string BmpTruncatedPixelData = "bmp_truncated_pixel_data";
        public const string BmpDeclaredSizeMismatch = "bmp_declared_file_size_mismatch";
    }

    public sealed class ImageInspectionIssue
    {
        public ImageInspectionIssue(
            ImageIssueSeverity severity,
            string code,
            string message,
            string location,
            ImageRepairDisposition disposition = ImageRepairDisposition.DetectOnly,
            string suggestedRuleId = "")
        {
            Severity = severity;
            Code = code ?? string.Empty;
            Message = message ?? string.Empty;
            Location = location ?? string.Empty;
            Disposition = disposition;
            SuggestedRuleId = suggestedRuleId ?? string.Empty;
        }

        public ImageIssueSeverity Severity { get; }
        public string Code { get; }
        public string Message { get; }
        public string Location { get; }
        public ImageRepairDisposition Disposition { get; }
        public string SuggestedRuleId { get; }

        public string SeverityText
        {
            get
            {
                if (Severity == ImageIssueSeverity.Error) return "Error";
                if (Severity == ImageIssueSeverity.Warning) return "Warning";
                return "Info";
            }
        }

        public string DispositionText
        {
            get
            {
                if (Disposition == ImageRepairDisposition.AutoRepairable) return "可自动修复";
                if (Disposition == ImageRepairDisposition.NeedsManual) return "需人工处理";
                if (Disposition == ImageRepairDisposition.DetectOnly) return "只能检测，无法可靠自动修复";
                return "提示";
            }
        }
    }

    /// <summary>统一检测报告：只承载问题列表、计数与结论，不含解析器内部结构。</summary>
    public sealed class ImageInspectionReport
    {
        public ImageInspectionReport(string formatId, IReadOnlyList<ImageInspectionIssue> issues, string summary = null)
        {
            FormatId = formatId ?? string.Empty;
            Issues = issues ?? Array.Empty<ImageInspectionIssue>();
            int errors = 0, warnings = 0, infos = 0;
            for (int i = 0; i < Issues.Count; i++)
            {
                if (Issues[i].Severity == ImageIssueSeverity.Error) errors++;
                else if (Issues[i].Severity == ImageIssueSeverity.Warning) warnings++;
                else infos++;
            }
            ErrorCount = errors;
            WarningCount = warnings;
            InfoCount = infos;
            Summary = string.IsNullOrWhiteSpace(summary) ? BuildDefaultSummary() : summary;
        }

        public string FormatId { get; }
        public IReadOnlyList<ImageInspectionIssue> Issues { get; }
        public int ErrorCount { get; }
        public int WarningCount { get; }
        public int InfoCount { get; }
        public string Summary { get; }
        public bool HasErrors => ErrorCount > 0;
        public bool IsClean => ErrorCount == 0 && WarningCount == 0;

        public int CountOf(string code)
        {
            int count = 0;
            for (int i = 0; i < Issues.Count; i++)
            {
                if (string.Equals(Issues[i].Code, code, StringComparison.Ordinal)) count++;
            }
            return count;
        }

        private string BuildDefaultSummary()
        {
            if (ErrorCount > 0) return $"发现 {ErrorCount} 个错误、{WarningCount} 个警告。";
            if (WarningCount > 0) return $"结构检测通过，存在 {WarningCount} 个警告。";
            return "结构检测通过，未发现问题。";
        }
    }

    /// <summary>
    /// 解析器内部结构信息（不展示给 UI，检测与修复规则共用同一份解析结果）。
    /// 修复规则通过 ImageStructureParser.Parse 重新获得该结构，不信任调用方传入的中间状态。
    /// </summary>
    public sealed class ImageStructureInfo
    {
        public string FormatId { get; set; }
        public long Length { get; set; }
        public bool Supported { get; set; }
        public ImageInspectionReport Report { get; set; }

        // PNG
        public bool PngChainComplete { get; set; }
        public bool PngAllCrcValid { get; set; }
        public bool PngHasIend { get; set; }
        public long PngIendEndOffset { get; set; }
        public bool PngTrailingSafe { get; set; }

        // JPEG
        public bool JpegChainComplete { get; set; }
        public bool JpegHasMpf { get; set; }
        public bool JpegHasDnl { get; set; }
        public long JpegEoiEndOffset { get; set; }
        public bool JpegTrailingSafe { get; set; }

        // BMP
        public bool BmpSupportedVariant { get; set; }
        public bool BmpOffBitsValid { get; set; }
        public bool BmpPixelComplete { get; set; }
        public uint BmpDeclaredSize { get; set; }
    }
}
