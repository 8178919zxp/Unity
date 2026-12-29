using System;
using System.IO;
using System.Security;
using System.Text;
using AssetRepairTool.AssetData;

namespace AssetRepairTool.Import
{
    /// <summary>从 WAV 文件头解析出的音频参数（不读取音频采样数据）。</summary>
    public sealed class WavHeaderInfo
    {
        public int FormatTag { get; set; }
        public int Channels { get; set; }
        public int SampleRate { get; set; }
        public int BitsPerSample { get; set; }
        public int BlockAlign { get; set; }
        public long ByteRate { get; set; }
        public long DataSize { get; set; }
        public double? DurationSeconds { get; set; }
        public bool IsPartial { get; set; }
        public string Note { get; set; } = string.Empty;
    }

    /// <summary>WAV 头部解析结果。</summary>
    public sealed class WavHeaderResult
    {
        private WavHeaderResult(bool success, WavHeaderInfo header, ImportErrorCode errorCode, string errorMessage, int hresult)
        {
            Success = success;
            Header = header;
            ErrorCode = errorCode;
            ErrorMessage = errorMessage ?? string.Empty;
            HResult = hresult;
        }

        public bool Success { get; }
        public WavHeaderInfo Header { get; }
        public ImportErrorCode ErrorCode { get; }
        public string ErrorMessage { get; }
        public int HResult { get; }

        public static WavHeaderResult Ok(WavHeaderInfo header)
        {
            return new WavHeaderResult(true, header, ImportErrorCode.None, string.Empty, 0);
        }

        public static WavHeaderResult Fail(ImportErrorCode errorCode, string message, int hresult = 0)
        {
            return new WavHeaderResult(false, null, errorCode, message, hresult);
        }
    }

    /// <summary>
    /// 只读 WAV 头解析器。
    /// 支持范围：RIFF/WAVE 容器；PCM（格式码 1，8/16/24/32 bit）、IEEE Float（格式码 3，32/64 bit），
    /// 以及子格式为 PCM / IEEE Float 的 WAVE_FORMAT_EXTENSIBLE（0xFFFE）。
    /// 只读取容器头与 fmt 块，不读取音频数据块内容；所有偏移与长度都做边界检查。
    /// </summary>
    public static class WavHeaderReader
    {
        private const int MaxChunks = 512;

        public static WavHeaderResult Read(string fullPath)
        {
            try
            {
                using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long fileLength = stream.Length;
                    if (fileLength < 12)
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV 文件头长度不足（少于 12 字节），文件可能被截断。");
                    }

                    stream.Position = 0;
                    byte[] riffHeader = ReadExact(stream, 12);
                    if (!Matches(riffHeader, 0, "RIFF") || !Matches(riffHeader, 8, "WAVE"))
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "不是有效的 WAV 文件（缺少 RIFF/WAVE 标识）。");
                    }

                    uint riffSize = ReadU32Le(riffHeader, 4);
                    long riffEnd = 8L + riffSize;
                    if (riffSize < 4 || riffEnd > fileLength)
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV RIFF 声明长度超出文件实际大小，文件可能被截断。");
                    }

                    // RIFF 声明范围是解析的唯一有效边界：范围外的字节（尾随数据/垃圾）不参与 Chunk 解析。
                    long scanEnd = riffEnd;
                    long offset = 12;
                    int chunkCount = 0;
                    bool fmtFound = false;
                    bool dataFound = false;
                    int formatTag = 0;
                    int channels = 0;
                    int sampleRate = 0;
                    long byteRate = 0;
                    int blockAlign = 0;
                    int bitsPerSample = 0;
                    long dataSize = 0;

                    while (offset < scanEnd && !(fmtFound && dataFound))
                    {
                        if (++chunkCount > MaxChunks)
                        {
                            return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV chunk 数量异常（超过上限）。");
                        }

                        if (scanEnd - offset < 8)
                        {
                            return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV chunk 头被截断（超出 RIFF 声明范围）。");
                        }

                        stream.Position = offset;
                        byte[] chunkHeader = ReadExact(stream, 8);
                        string chunkId = Encoding.ASCII.GetString(chunkHeader, 0, 4);
                        uint chunkSize = ReadU32Le(chunkHeader, 4);
                        long chunkDataOffset = offset + 8;

                        // 任何 Chunk 的数据都必须完整落在 RIFF 声明范围内，data 块同样不得越过 riffEnd。
                        if ((long)chunkSize > scanEnd - chunkDataOffset)
                        {
                            return WavHeaderResult.Fail(
                                ImportErrorCode.InvalidFileHeader,
                                $"WAV「{SafeChunkId(chunkId)}」块声明长度超出 RIFF 声明范围，文件可能已损坏或截断。");
                        }

                        if (chunkId == "fmt ")
                        {
                            if (chunkSize < 16)
                            {
                                return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV fmt 块长度不足（少于 16 字节）。");
                            }

                            stream.Position = chunkDataOffset;
                            int readLength = (int)Math.Min(chunkSize, 40u);
                            byte[] fmt = ReadExact(stream, readLength);

                            formatTag = ReadU16Le(fmt, 0);
                            channels = ReadU16Le(fmt, 2);
                            sampleRate = (int)ReadU32Le(fmt, 4);
                            byteRate = ReadU32Le(fmt, 8);
                            blockAlign = ReadU16Le(fmt, 12);
                            bitsPerSample = ReadU16Le(fmt, 14);

                            if (formatTag == 0xFFFE)
                            {
                                // WAVE_FORMAT_EXTENSIBLE：真实编码位于 SubFormat GUID 的前两个字节（小端）。
                                if (chunkSize < 40 || readLength < 40)
                                {
                                    return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAVE_FORMAT_EXTENSIBLE 的 fmt 块长度不足（少于 40 字节）。");
                                }

                                int cbSize = ReadU16Le(fmt, 16);
                                int subFormat = ReadU16Le(fmt, 24);
                                bool guidTailValid =
                                    fmt[26] == 0x00 && fmt[27] == 0x00 && fmt[28] == 0x00 && fmt[29] == 0x00 &&
                                    fmt[30] == 0x10 && fmt[31] == 0x00 && fmt[32] == 0x80 && fmt[33] == 0x00 &&
                                    fmt[34] == 0x00 && fmt[35] == 0xAA && fmt[36] == 0x00 && fmt[37] == 0x38 &&
                                    fmt[38] == 0x9B && fmt[39] == 0x71;

                                if (cbSize < 22 || !guidTailValid || (subFormat != 1 && subFormat != 3))
                                {
                                    return WavHeaderResult.Fail(
                                        ImportErrorCode.UnsupportedEncoding,
                                        $"不支持的 WAV 扩展子格式（子格式码 0x{subFormat:X4}），仅支持 PCM 与 IEEE Float。");
                                }

                                formatTag = subFormat;
                            }

                            fmtFound = true;
                        }
                        else if (chunkId == "data")
                        {
                            dataSize = chunkSize;
                            dataFound = true;
                        }

                        long chunkEnd = chunkDataOffset + chunkSize;
                        long paddedEnd = chunkEnd + (chunkSize & 1u);
                        if (paddedEnd > scanEnd)
                        {
                            // 奇数长度块按规范应补齐 1 字节；若缺少末尾补齐字节但数据正好结束于 RIFF 末尾，予以容忍。
                            if (chunkEnd == scanEnd)
                            {
                                offset = scanEnd;
                            }
                            else
                            {
                                return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV 块补齐字节超出 RIFF 声明范围，文件可能已损坏或截断。");
                            }
                        }
                        else
                        {
                            offset = paddedEnd;
                        }
                    }

                    if (!fmtFound)
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV 缺少 fmt 块。");
                    }

                    if (!dataFound)
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV 缺少 data 块。");
                    }

                    if (formatTag != 1 && formatTag != 3)
                    {
                        return WavHeaderResult.Fail(
                            ImportErrorCode.UnsupportedEncoding,
                            $"不支持的 WAV 编码（格式码 0x{formatTag:X4}），仅支持 PCM 与 IEEE Float。");
                    }

                    if (channels <= 0)
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV 声道数异常（必须大于 0）。");
                    }

                    if (sampleRate <= 0)
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV 采样率异常（必须大于 0）。");
                    }

                    if (bitsPerSample <= 0 || bitsPerSample % 8 != 0)
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, $"WAV 位深不受支持：{bitsPerSample} bit。");
                    }

                    int bytesPerSample = bitsPerSample / 8;
                    if (formatTag == 1)
                    {
                        if (bitsPerSample != 8 && bitsPerSample != 16 && bitsPerSample != 24 && bitsPerSample != 32)
                        {
                            return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, $"不支持的 PCM 位深：{bitsPerSample} bit（支持 8/16/24/32）。");
                        }
                    }
                    else if (bitsPerSample != 32 && bitsPerSample != 64)
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.UnsupportedEncoding, $"不支持的 IEEE Float 位深：{bitsPerSample} bit（支持 32/64）。");
                    }

                    long expectedBlockAlign = (long)channels * bytesPerSample;
                    if (expectedBlockAlign > ushort.MaxValue)
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV 块对齐超出范围。");
                    }

                    if (blockAlign <= 0 || blockAlign != expectedBlockAlign)
                    {
                        return WavHeaderResult.Fail(
                            ImportErrorCode.InvalidFileHeader,
                            $"WAV 块对齐（BlockAlign={blockAlign}）与声道数/位深不一致（应为 {expectedBlockAlign}）。");
                    }

                    if (dataSize <= 0)
                    {
                        return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV data 块长度为 0。");
                    }

                    long expectedByteRate = (long)sampleRate * blockAlign;
                    bool byteRateAbnormal = byteRate <= 0 || byteRate != expectedByteRate;

                    var info = new WavHeaderInfo
                    {
                        FormatTag = formatTag,
                        Channels = channels,
                        SampleRate = sampleRate,
                        BitsPerSample = bitsPerSample,
                        BlockAlign = blockAlign,
                        ByteRate = byteRate,
                        DataSize = dataSize
                    };

                    if (byteRateAbnormal)
                    {
                        // ByteRate 异常时不做除法，时长保持 null 并标记为部分信息，避免除零或给出不可信时长。
                        info.DurationSeconds = null;
                        info.IsPartial = true;
                        info.Note = $"WAV ByteRate 字段异常（头部值 {byteRate}，按采样率×块对齐应为 {expectedByteRate}），未计算时长。";
                    }
                    else
                    {
                        info.DurationSeconds = dataSize / (double)byteRate;
                        info.Note = string.Empty;
                    }

                    return WavHeaderResult.Ok(info);
                }
            }
            catch (EndOfStreamException)
            {
                return WavHeaderResult.Fail(ImportErrorCode.InvalidFileHeader, "WAV 文件在读取头部时意外结束，文件可能被截断。");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return WavHeaderResult.Fail(ImportErrorCode.Unreadable, $"无法读取 WAV 文件：{ex.Message}", ex.HResult);
            }
            catch (Exception ex)
            {
                return WavHeaderResult.Fail(ImportErrorCode.UnexpectedError, $"解析 WAV 文件时发生异常：{ex.Message}", ex.HResult);
            }
        }

        private static byte[] ReadExact(Stream stream, int count)
        {
            var buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0)
                {
                    throw new EndOfStreamException();
                }

                offset += read;
            }

            return buffer;
        }

        private static bool Matches(byte[] buffer, int offset, string ascii)
        {
            for (int i = 0; i < ascii.Length; i++)
            {
                if (buffer[offset + i] != (byte)ascii[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static int ReadU16Le(byte[] buffer, int offset)
        {
            return buffer[offset] | (buffer[offset + 1] << 8);
        }

        private static uint ReadU32Le(byte[] buffer, int offset)
        {
            return (uint)(buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24));
        }

        private static string SafeChunkId(string chunkId)
        {
            var chars = chunkId.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (chars[i] < 32 || chars[i] > 126)
                {
                    chars[i] = '?';
                }
            }

            return new string(chars);
        }
    }
}
