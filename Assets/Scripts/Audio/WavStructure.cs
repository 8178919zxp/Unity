using System;
using System.Collections.Generic;
using System.Text;

namespace AssetRepairTool.Audio
{
    public enum WavIssueSeverity { Info = 0, Warning = 1, Error = 2 }

    public sealed class WavIssue
    {
        public WavIssue(WavIssueSeverity severity, string code, string message, string location, bool autoRepairable = false, string ruleId = "")
        {
            Severity = severity;
            Code = code ?? string.Empty;
            Message = message ?? string.Empty;
            Location = location ?? string.Empty;
            AutoRepairable = autoRepairable;
            RuleId = ruleId ?? string.Empty;
        }
        public WavIssueSeverity Severity { get; }
        public string Code { get; }
        public string Message { get; }
        public string Location { get; }
        public bool AutoRepairable { get; }
        public string RuleId { get; }
        public string SeverityText => Severity == WavIssueSeverity.Error ? "Error" : Severity == WavIssueSeverity.Warning ? "Warning" : "Info";
    }

    public sealed class WavReport
    {
        public WavReport(IReadOnlyList<WavIssue> issues)
        {
            Issues = issues ?? Array.Empty<WavIssue>();
            int e = 0, w = 0;
            for (int i = 0; i < Issues.Count; i++)
            {
                if (Issues[i].Severity == WavIssueSeverity.Error) e++;
                else if (Issues[i].Severity == WavIssueSeverity.Warning) w++;
            }
            ErrorCount = e;
            WarningCount = w;
            Summary = e > 0 ? $"发现 {e} 个错误、{w} 个警告。" : w > 0 ? $"结构检测通过，存在 {w} 个警告。" : "结构检测通过，未发现问题。";
        }
        public IReadOnlyList<WavIssue> Issues { get; }
        public int ErrorCount { get; }
        public int WarningCount { get; }
        public string Summary { get; }
        public bool IsClean => ErrorCount == 0 && WarningCount == 0;
        public int CountOf(string code)
        {
            int count = 0;
            for (int i = 0; i < Issues.Count; i++) if (Issues[i].Code == code) count++;
            return count;
        }
    }

    /// <summary>解析器输出：结构信息供修复规则复用；规则会重新 Parse 当前字节，不信任调用方状态。</summary>
    public sealed class WavInfo
    {
        public WavReport Report { get; set; }
        public long Length { get; set; }
        public uint RiffSize { get; set; }
        public bool ChainValid { get; set; }
        public bool HasFmt { get; set; }
        public bool HasData { get; set; }
        public long DataHeaderOffset { get; set; }   // data 块 ID 起始偏移
        public long DataOffset { get; set; }         // data 载荷起始偏移
        public uint DataSize { get; set; }
        public long ChainEnd { get; set; }           // 按声明长度走到的块链末尾（含奇数字节对齐）
        public bool DataIsLastChunk { get; set; }
        public bool RiffFixable { get; set; }
        public bool DataSizeFixable { get; set; }
        public uint CorrectDataSize { get; set; }
    }

    /// <summary>
    /// WAV（RIFF/WAVE）只读结构解析：RIFF 头、块链边界、fmt / data 关键块、长度字段与截断检查。
    /// 不解码音频样本、不重编码；MP3/OGG/FLAC 保持现有基础信息读取，不做结构检测。
    /// data 块按规范惯例视为最后一个块，避免把音频载荷误解析成新的块头。
    /// </summary>
    public static class WavStructureParser
    {
        public const long MaxFileBytes = 64L * 1024 * 1024;
        public const string FixRiffSizeRuleId = "wav_fix_riff_size";
        public const string FixDataSizeRuleId = "wav_fix_data_size";

        public static bool IsSupportedExtension(string extension)
        {
            return string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase);
        }

        public static WavInfo Parse(byte[] b)
        {
            var info = new WavInfo { DataHeaderOffset = -1, DataOffset = -1 };
            var issues = new List<WavIssue>();
            if (b == null)
            {
                issues.Add(new WavIssue(WavIssueSeverity.Error, "wav_unreadable", "无法读取音频字节数据。", "文件"));
                info.Report = new WavReport(issues);
                return info;
            }
            info.Length = b.Length;

            if (b.Length < 12 || ReadAscii(b, 0, 4) != "RIFF" || ReadAscii(b, 8, 4) != "WAVE")
            {
                issues.Add(new WavIssue(WavIssueSeverity.Error, "wav_invalid_riff",
                    b.Length < 12 ? "RIFF 头不足 12 字节。" : "缺少 RIFF/WAVE 标识，不是有效的 WAV 容器。", "偏移 0"));
                info.Report = new WavReport(issues);
                return info;
            }

            uint riffSize = ReadLe32(b, 4);
            info.RiffSize = riffSize;
            long p = 12;
            long chainEnd = 12;
            bool boundaryError = false, invalidFmt = false, duplicateData = false, trailingLooksLikeChunk = false;

            while (p + 8 <= b.Length)
            {
                string id = ReadAscii(b, (int)p, 4);
                uint size = ReadLe32(b, (int)p + 4);
                long dataStart = p + 8;
                long padded = dataStart + size + (size % 2);

                if (id == "data")
                {
                    if (info.HasData) duplicateData = true;
                    info.HasData = true;
                    info.DataHeaderOffset = p;
                    info.DataOffset = dataStart;
                    info.DataSize = size;
                    chainEnd = padded;
                    p = padded;
                    break; // data 之后的字节一律视为音频载荷/尾部，不再当作块链解析
                }

                if (padded > b.Length)
                {
                    issues.Add(new WavIssue(WavIssueSeverity.Error, "wav_chunk_out_of_bounds",
                        $"块 {id} 声明 {size} 字节，超出文件剩余范围；不猜测真实长度。", $"偏移 {p}"));
                    boundaryError = true;
                    break;
                }
                if (id == "fmt ")
                {
                    info.HasFmt = true;
                    if (size < 16 || !ValidateFmt(b, dataStart, size))
                    {
                        invalidFmt = true;
                        issues.Add(new WavIssue(WavIssueSeverity.Error, "wav_invalid_fmt",
                            "fmt 块长度或 PCM 参数（声道/采样率/位深/块对齐/字节率）不合法。", $"偏移 {p}"));
                    }
                }
                chainEnd = padded;
                p = padded;
            }

            if (!info.HasData && p < b.Length && p + 8 > b.Length)
            {
                issues.Add(new WavIssue(WavIssueSeverity.Error, "wav_truncated_chunk",
                    $"块链末尾偏移 {p} 之后仅剩 {b.Length - p} 字节，不足以构成块头。", $"偏移 {p}"));
                boundaryError = true;
            }

            info.ChainEnd = chainEnd;
            info.DataIsLastChunk = info.HasData;
            if (duplicateData)
            {
                issues.Add(new WavIssue(WavIssueSeverity.Error, "wav_duplicate_data", "出现多个 data 块。", "块链"));
                boundaryError = true;
            }
            if (!info.HasFmt) issues.Add(new WavIssue(WavIssueSeverity.Error, "wav_missing_fmt", "缺少 fmt 格式块。", "块链"));
            if (!info.HasData) issues.Add(new WavIssue(WavIssueSeverity.Error, "wav_missing_data", "缺少 data 音频数据块。", "块链"));

            bool headerValid = !boundaryError && !invalidFmt && info.HasFmt && info.HasData && info.DataOffset >= 0;
            if (chainEnd < b.Length && headerValid)
            {
                // 尾部若以 4 个 ASCII 字母开头，可能是合法的附加块 ID，不做长度改写。
                string candidate = ReadAscii(b, (int)chainEnd, 4);
                trailingLooksLikeChunk = IsAsciiLetters(candidate);
            }

            info.ChainValid = headerValid && chainEnd == b.Length;
            // b.Length 为 int，必然可由 32 位的 RIFF 大小字段表示，无需额外范围比较。
            info.RiffFixable = info.ChainValid;
            info.CorrectDataSize = (uint)Math.Max(0, b.Length - info.DataOffset);
            info.DataSizeFixable = headerValid && info.HasData && chainEnd < b.Length && !trailingLooksLikeChunk;

            if (chainEnd > b.Length && headerValid)
            {
                issues.Add(new WavIssue(WavIssueSeverity.Error, "wav_truncated_data",
                    $"data 块声明 {info.DataSize} 字节，实际仅有 {Math.Max(0, b.Length - info.DataOffset)} 字节；音频数据被截断，无法恢复丢失样本。",
                    $"偏移 {info.DataOffset}"));
            }
            else if (info.DataSizeFixable)
            {
                issues.Add(new WavIssue(WavIssueSeverity.Warning, "wav_data_size_mismatch",
                    $"data 块声明 {info.DataSize} 字节，但文件在 data 之后还有 {b.Length - info.DataOffset} 字节音频载荷；块链与 fmt 均合法、尾部不含其它块头，可修正该 4 字节字段。",
                    $"偏移 {info.DataHeaderOffset + 4}", true, FixDataSizeRuleId));
            }
            else if (trailingLooksLikeChunk)
            {
                issues.Add(new WavIssue(WavIssueSeverity.Warning, "wav_extra_chunks_after_data",
                    "data 块之后还有疑似其它块的数据，无法确定真实音频载荷长度；只检测不自动改写。", $"偏移 {chainEnd}"));
            }

            if (riffSize != (uint)(b.Length - 8))
            {
                issues.Add(new WavIssue(WavIssueSeverity.Warning, "wav_riff_size_mismatch",
                    info.RiffFixable
                        ? $"RIFF 大小字段为 {riffSize}，文件实际长度减去头部为 {b.Length - 8}；块链与音频数据均已校验完整，可修正该 4 字节字段。"
                        : $"RIFF 大小字段为 {riffSize}，文件实际长度减去头部为 {b.Length - 8}，但块链/数据长度尚未自洽（建议先修正 data 长度），当前只检测。",
                    "偏移 4", info.RiffFixable, FixRiffSizeRuleId));
            }

            if (issues.Count > 200)
            {
                issues.RemoveRange(200, issues.Count - 200);
                issues.Add(new WavIssue(WavIssueSeverity.Warning, "wav_issue_limit_reached", "问题过多，仅展示前 200 条。", "报告"));
            }
            info.Report = new WavReport(issues);
            return info;
        }

        private static bool ValidateFmt(byte[] b, long offset, uint size)
        {
            int o = (int)offset;
            if (o + 16 > b.Length) return false;
            int format = ReadLe16(b, o);
            int channels = ReadLe16(b, o + 2);
            uint sampleRate = ReadLe32(b, o + 4);
            uint byteRate = ReadLe32(b, o + 8);
            int blockAlign = ReadLe16(b, o + 12);
            int bits = ReadLe16(b, o + 14);
            if (format != 1) return false; // 仅支持 PCM
            if (channels <= 0 || channels > 8 || sampleRate == 0) return false;
            if (bits != 8 && bits != 16 && bits != 24 && bits != 32) return false;
            if (blockAlign != channels * bits / 8) return false;
            return byteRate == sampleRate * (uint)blockAlign;
        }

        private static bool IsAsciiLetters(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length != 4) return false;
            for (int i = 0; i < 4; i++)
            {
                char c = text[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == ' ')) return false;
            }
            return true;
        }

        /// <summary>两条安全修复：只改写 4 字节长度字段，不改任何音频样本。</summary>
        public static byte[] ApplyFix(byte[] source, string ruleId)
        {
            WavInfo info = Parse(source);
            var output = (byte[])source.Clone();
            if (ruleId == FixDataSizeRuleId && info.DataSizeFixable && info.DataSize != info.CorrectDataSize)
            {
                WriteLe32(output, (int)info.DataHeaderOffset + 4, info.CorrectDataSize);
                return output;
            }
            if (ruleId == FixRiffSizeRuleId && info.RiffFixable && info.RiffSize != (uint)(output.Length - 8))
            {
                WriteLe32(output, 4, (uint)(output.Length - 8));
                return output;
            }
            return null;
        }

        public static uint ReadLe32(byte[] b, int offset)
        {
            return b[offset] | ((uint)b[offset + 1] << 8) | ((uint)b[offset + 2] << 16) | ((uint)b[offset + 3] << 24);
        }

        public static int ReadLe16(byte[] b, int offset) { return b[offset] | (b[offset + 1] << 8); }

        public static void WriteLe32(byte[] b, int offset, uint value)
        {
            b[offset] = (byte)(value & 0xFF);
            b[offset + 1] = (byte)((value >> 8) & 0xFF);
            b[offset + 2] = (byte)((value >> 16) & 0xFF);
            b[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static string ReadAscii(byte[] b, int offset, int count)
        {
            if (offset < 0 || offset + count > b.Length) return string.Empty;
            var sb = new StringBuilder(count);
            for (int i = 0; i < count; i++) sb.Append((char)b[offset + i]);
            return sb.ToString();
        }
    }
}
