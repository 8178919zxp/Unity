using System;
using System.Collections.Generic;

namespace AssetRepairTool.Images
{
    public sealed class ImageRepairContext
    {
        public ImageRepairContext(byte[] bytes, string formatId)
        {
            SourceBytes = bytes;
            FormatId = formatId ?? string.Empty;
        }

        /// <summary>只读约定：规则不得修改该数组。</summary>
        public byte[] SourceBytes { get; }
        public string FormatId { get; }
    }

    public sealed class ImageRepairRuleResult
    {
        private ImageRepairRuleResult(string ruleId, bool success, byte[] output, string summary, string message)
        {
            RuleId = ruleId;
            Success = success;
            OutputBytes = output;
            ChangeSummary = summary ?? string.Empty;
            Message = message ?? string.Empty;
        }

        public string RuleId { get; }
        public bool Success { get; }
        public byte[] OutputBytes { get; }
        public string ChangeSummary { get; }
        public string Message { get; }
        public bool HasChanges => Success && OutputBytes != null;

        public static ImageRepairRuleResult Succeeded(string ruleId, byte[] output, string summary)
        {
            return new ImageRepairRuleResult(ruleId, true, output, summary, string.Empty);
        }

        public static ImageRepairRuleResult Failed(string ruleId, string message)
        {
            return new ImageRepairRuleResult(ruleId, false, null, string.Empty, message);
        }
    }

    public interface IImageRepairRule
    {
        string RuleId { get; }
        string DisplayName { get; }
        string FormatId { get; }
        string TargetIssueCode { get; }
        ImageRepairRuleResult Apply(ImageRepairContext context);
    }

    /// <summary>规则注册：与模型模块规则注册表保持同样的"按格式注册 + 固定顺序"模式。</summary>
    public sealed class ImageRepairRuleRegistry
    {
        private readonly Dictionary<string, List<IImageRepairRule>> _rules =
            new Dictionary<string, List<IImageRepairRule>>(StringComparer.Ordinal);

        public void Register(IImageRepairRule rule)
        {
            if (rule == null || string.IsNullOrEmpty(rule.FormatId) || string.IsNullOrEmpty(rule.RuleId)) return;
            if (!_rules.TryGetValue(rule.FormatId, out var list))
            {
                list = new List<IImageRepairRule>();
                _rules[rule.FormatId] = list;
            }
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].RuleId, rule.RuleId, StringComparison.Ordinal)) return;
            }
            list.Add(rule);
        }

        public bool TryGetRules(string formatId, out IReadOnlyList<IImageRepairRule> rules)
        {
            if (!string.IsNullOrEmpty(formatId) && _rules.TryGetValue(formatId, out var list))
            {
                rules = list.AsReadOnly();
                return true;
            }
            rules = Array.Empty<IImageRepairRule>();
            return false;
        }

        public IReadOnlyList<IImageRepairRule> GetRules(string formatId)
        {
            TryGetRules(formatId, out var rules);
            return rules;
        }

        public static ImageRepairRuleRegistry CreateDefault()
        {
            var registry = new ImageRepairRuleRegistry();
            registry.Register(new PngStripTrailingDataRule());
            registry.Register(new JpegStripTrailingDataRule());
            registry.Register(new BmpFixFileSizeRule());
            return registry;
        }
    }

    internal static class RuleHelper
    {
        /// <summary>规则自行重新解析当前输入，不信任调用方的中间状态。</summary>
        public static ImageStructureInfo Parse(byte[] bytes, string formatId)
        {
            return ImageStructureParser.Parse(bytes, formatId);
        }

        public static byte[] Prefix(byte[] source, long length)
        {
            var output = new byte[length];
            Buffer.BlockCopy(source, 0, output, 0, (int)length);
            return output;
        }

        public static bool HasAutoRepairableIssue(ImageInspectionReport report, string code)
        {
            if (report == null) return false;
            for (int i = 0; i < report.Issues.Count; i++)
            {
                var issue = report.Issues[i];
                if (string.Equals(issue.Code, code, StringComparison.Ordinal) &&
                    issue.Disposition == ImageRepairDisposition.AutoRepairable) return true;
            }
            return false;
        }
    }

    /// <summary>PNG：块链完整且尾部不含其它图像容器签名时，清理 IEND 之后的非规范尾部字节。</summary>
    public sealed class PngStripTrailingDataRule : IImageRepairRule
    {
        public string RuleId => "png_strip_trailing_data";
        public string DisplayName => "清理 PNG 尾部数据";
        public string FormatId => "png";
        public string TargetIssueCode => ImageIssueCodes.PngTrailingData;

        public ImageRepairRuleResult Apply(ImageRepairContext context)
        {
            try
            {
                if (context == null || context.SourceBytes == null)
                    return ImageRepairRuleResult.Failed(RuleId, "缺少输入字节数据。");
                ImageStructureInfo s = RuleHelper.Parse(context.SourceBytes, "png");
                if (!s.PngChainComplete || !s.PngAllCrcValid || !s.PngHasIend)
                    return ImageRepairRuleResult.Failed(RuleId, "PNG 块链不完整或存在 CRC 错误，无法确定可信的 IEND 边界。");
                if (s.PngIendEndOffset <= 0 || s.PngIendEndOffset >= s.Length)
                    return ImageRepairRuleResult.Failed(RuleId, "IEND 之后没有需要清理的尾部数据。");
                if (!s.PngTrailingSafe)
                    return ImageRepairRuleResult.Failed(RuleId, "尾部含其它图片容器签名，可能是拼接/附加图像，不自动裁剪。");
                if (!RuleHelper.HasAutoRepairableIssue(s.Report, TargetIssueCode))
                    return ImageRepairRuleResult.Failed(RuleId, "检测报告未标记该问题为可自动修复。");

                long removed = s.Length - s.PngIendEndOffset;
                byte[] output = RuleHelper.Prefix(context.SourceBytes, s.PngIendEndOffset);
                return ImageRepairRuleResult.Succeeded(RuleId, output,
                    $"删除 IEND 后 {removed} 字节（输出为源的严格前缀，块内容未改动）");
            }
            catch (Exception ex)
            {
                return ImageRepairRuleResult.Failed(RuleId, $"规则执行异常：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>JPEG：无 MPF/DNL、段链完整、尾部不含附加图像签名时，清理 EOI 之后的尾部字节。</summary>
    public sealed class JpegStripTrailingDataRule : IImageRepairRule
    {
        public string RuleId => "jpeg_strip_trailing_data";
        public string DisplayName => "清理 JPEG 尾部数据";
        public string FormatId => "jpeg";
        public string TargetIssueCode => ImageIssueCodes.JpegTrailingData;

        public ImageRepairRuleResult Apply(ImageRepairContext context)
        {
            try
            {
                if (context == null || context.SourceBytes == null)
                    return ImageRepairRuleResult.Failed(RuleId, "缺少输入字节数据。");
                ImageStructureInfo s = RuleHelper.Parse(context.SourceBytes, "jpeg");
                if (!s.JpegChainComplete)
                    return ImageRepairRuleResult.Failed(RuleId, "JPEG 段链/熵扫描不完整，无法确认唯一可信的 EOI。");
                if (s.JpegHasMpf || s.JpegHasDnl)
                    return ImageRepairRuleResult.Failed(RuleId, "检测到 MPF 多图或 DNL 特殊编码，禁止自动清理尾部。");
                if (s.JpegEoiEndOffset <= 0 || s.JpegEoiEndOffset >= s.Length)
                    return ImageRepairRuleResult.Failed(RuleId, "EOI 之后没有需要清理的尾部数据。");
                if (!s.JpegTrailingSafe)
                    return ImageRepairRuleResult.Failed(RuleId, "尾部区域含图像容器签名，无法确认是否合法附加图像，不自动清理。");
                if (!RuleHelper.HasAutoRepairableIssue(s.Report, TargetIssueCode))
                    return ImageRepairRuleResult.Failed(RuleId, "检测报告未标记该问题为可自动修复。");

                long removed = s.Length - s.JpegEoiEndOffset;
                byte[] output = RuleHelper.Prefix(context.SourceBytes, s.JpegEoiEndOffset);
                return ImageRepairRuleResult.Succeeded(RuleId, output,
                    $"删除 EOI 后 {removed} 字节（输出为源的严格前缀，段与熵数据未改动）");
            }
            catch (Exception ex)
            {
                return ImageRepairRuleResult.Failed(RuleId, $"规则执行异常：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>BMP：仅在支持的未压缩 DIB、偏移合法、像素数据完整时修正 bfSize 字段。</summary>
    public sealed class BmpFixFileSizeRule : IImageRepairRule
    {
        public string RuleId => "bmp_fix_file_size";
        public string DisplayName => "修正 BMP bfSize";
        public string FormatId => "bmp";
        public string TargetIssueCode => ImageIssueCodes.BmpDeclaredSizeMismatch;

        public ImageRepairRuleResult Apply(ImageRepairContext context)
        {
            try
            {
                if (context == null || context.SourceBytes == null)
                    return ImageRepairRuleResult.Failed(RuleId, "缺少输入字节数据。");
                ImageStructureInfo s = RuleHelper.Parse(context.SourceBytes, "bmp");
                if (!s.BmpSupportedVariant)
                    return ImageRepairRuleResult.Failed(RuleId, "不支持的 BMP 变体，无法可靠计算像素数据范围。");
                if (!s.BmpOffBitsValid || !s.BmpPixelComplete)
                    return ImageRepairRuleResult.Failed(RuleId, "bfOffBits 非法或未压缩像素数据不完整，不允许仅凭文件长度改写 bfSize。");
                if (s.Length > uint.MaxValue || s.Length <= 0)
                    return ImageRepairRuleResult.Failed(RuleId, "文件实际长度无法由 32 位 bfSize 表示。");
                if (s.BmpDeclaredSize == (uint)s.Length)
                    return ImageRepairRuleResult.Failed(RuleId, "bfSize 已等于文件实际长度，无需修复。");
                if (!RuleHelper.HasAutoRepairableIssue(s.Report, TargetIssueCode))
                    return ImageRepairRuleResult.Failed(RuleId, "检测报告未标记该问题为可自动修复。");

                var output = new byte[context.SourceBytes.Length];
                Buffer.BlockCopy(context.SourceBytes, 0, output, 0, output.Length);
                ImageStructureParser.WriteLe32(output, 2, (uint)output.Length);
                return ImageRepairRuleResult.Succeeded(RuleId, output,
                    $"bfSize {s.BmpDeclaredSize} → {output.Length}（仅文件头 4 字节变化）");
            }
            catch (Exception ex)
            {
                return ImageRepairRuleResult.Failed(RuleId, $"规则执行异常：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
