using System;
using System.IO;
using System.Security;
using System.Text;

namespace AssetRepairTool.Import
{
    /// <summary>图片文件头解析结果。</summary>
    public sealed class ImageHeaderResult
    {
        private ImageHeaderResult(bool success, int width, int height, AssetData.ImportErrorCode errorCode, string errorMessage, int hresult)
        {
            Success = success;
            Width = width;
            Height = height;
            ErrorCode = errorCode;
            ErrorMessage = errorMessage ?? string.Empty;
            HResult = hresult;
        }

        public bool Success { get; }
        public int Width { get; }
        public int Height { get; }
        public AssetData.ImportErrorCode ErrorCode { get; }
        public string ErrorMessage { get; }
        public int HResult { get; }

        public static ImageHeaderResult Ok(int width, int height)
        {
            return new ImageHeaderResult(true, width, height, AssetData.ImportErrorCode.None, string.Empty, 0);
        }

        public static ImageHeaderResult Fail(AssetData.ImportErrorCode errorCode, string message, int hresult = 0)
        {
            return new ImageHeaderResult(false, 0, 0, errorCode, message, hresult);
        }
    }

    /// <summary>
    /// 图片文件头解析器（只读，不整图解码）。
    /// 支持 PNG（签名 + IHDR）、JPEG（SOF 帧头扫描）、BMP（BM + DIB 头），
    /// 所有读取都在边界检查后进行，不把整张图片加载进内存。
    /// </summary>
    public static class ImageHeaderReader
    {
        private const int MaxJpegSegments = 4096;

        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        public static ImageHeaderResult Read(string fullPath, string extension)
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "缺少图片格式扩展名。");
            }

            string ext = extension.ToLowerInvariant();
            try
            {
                using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    switch (ext)
                    {
                        case ".png":
                            return ReadPng(stream);
                        case ".jpg":
                        case ".jpeg":
                            return ReadJpeg(stream);
                        case ".bmp":
                            return ReadBmp(stream);
                        default:
                            return ImageHeaderResult.Fail(AssetData.ImportErrorCode.UnsupportedFormat, $"不支持的图片格式：{ext}");
                    }
                }
            }
            catch (EndOfStreamException)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "图片文件头被截断，文件可能已损坏。");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.Unreadable, $"无法读取图片文件：{ex.Message}", ex.HResult);
            }
            catch (Exception ex)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.UnexpectedError, $"解析图片文件头时发生异常：{ex.Message}", ex.HResult);
            }
        }

        private static ImageHeaderResult ReadPng(FileStream stream)
        {
            long fileLength = stream.Length;
            // 8 字节签名 + 8 字节块头 + 13 字节 IHDR 数据 = 29 字节
            if (fileLength < 29)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "PNG 文件头被截断（缺少完整的 IHDR 块）。");
            }

            stream.Position = 0;
            byte[] signature = ReadExact(stream, 8);
            for (int i = 0; i < PngSignature.Length; i++)
            {
                if (signature[i] != PngSignature[i])
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "PNG 文件签名不匹配，可能不是 PNG 文件或已损坏。");
                }
            }

            byte[] chunkHeader = ReadExact(stream, 8);
            uint chunkLength = ReadU32Be(chunkHeader, 0);
            string chunkType = Encoding.ASCII.GetString(chunkHeader, 4, 4);
            if (chunkLength != 13 || chunkType != "IHDR")
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "PNG 文件头无效（首个块不是标准的 IHDR）。");
            }

            byte[] ihdr = ReadExact(stream, 13);
            uint width = ReadU32Be(ihdr, 0);
            uint height = ReadU32Be(ihdr, 4);
            if (width == 0 || height == 0)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "PNG 尺寸无效（宽或高为 0）。");
            }

            if (width > int.MaxValue || height > int.MaxValue)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "PNG 尺寸超出支持范围。");
            }

            return ImageHeaderResult.Ok((int)width, (int)height);
        }

        private static ImageHeaderResult ReadJpeg(FileStream stream)
        {
            long fileLength = stream.Length;
            if (fileLength < 4)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 文件头被截断。");
            }

            stream.Position = 0;
            int b0 = stream.ReadByte();
            int b1 = stream.ReadByte();
            if (b0 != 0xFF || b1 != 0xD8)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 文件签名不匹配（缺少 SOI 标记）。");
            }

            int segmentCount = 0;
            while (true)
            {
                if (++segmentCount > MaxJpegSegments)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 标记段数量异常（超过上限）。");
                }

                int prefix = stream.ReadByte();
                if (prefix < 0)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 未找到 SOF 帧头，文件可能被截断。");
                }

                if (prefix != 0xFF)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 文件结构异常（缺少标记前缀）。");
                }

                int marker;
                do
                {
                    marker = stream.ReadByte();
                    if (marker < 0)
                    {
                        return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 文件被截断。");
                    }
                }
                while (marker == 0xFF);

                if (marker == 0x00)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 文件结构异常（无效的 0xFF 0x00 序列）。");
                }

                // 无长度字段的独立标记
                if (marker == 0xD8)
                {
                    continue;
                }

                if (marker == 0xD9)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 在 SOF 帧头之前遇到结束标记。");
                }

                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    continue;
                }

                if (marker == 0xDA)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 在 SOF 帧头之前遇到扫描数据，文件结构异常。");
                }

                int lengthHigh = stream.ReadByte();
                int lengthLow = stream.ReadByte();
                if (lengthHigh < 0 || lengthLow < 0)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 标记段长度被截断。");
                }

                int segmentLength = (lengthHigh << 8) | lengthLow;
                if (segmentLength < 2)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 标记段长度无效。");
                }

                long payloadLength = segmentLength - 2;
                long dataStart = stream.Position;
                if (payloadLength > fileLength - dataStart)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 标记段超出文件末尾，文件可能被截断。");
                }

                if (IsSofMarker(marker))
                {
                    if (payloadLength < 6)
                    {
                        return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG SOF 帧头长度不足。");
                    }

                    byte[] sof = ReadExact(stream, 6);
                    int precision = sof[0];
                    int height = (sof[1] << 8) | sof[2];
                    int width = (sof[3] << 8) | sof[4];
                    int components = sof[5];
                    if (width <= 0 || height <= 0 || components <= 0)
                    {
                        return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 帧头尺寸或分量信息无效。");
                    }

                    if (segmentLength < 8 + 3 * components)
                    {
                        return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG SOF 帧头长度与分量数不匹配。");
                    }

                    // 采样精度通常为 8 / 12 / 16 bit；仅做基本合法性校验。
                    if (precision == 0)
                    {
                        return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "JPEG 采样精度信息无效。");
                    }

                    return ImageHeaderResult.Ok(width, height);
                }

                stream.Position = dataStart + payloadLength;
            }
        }

        private static ImageHeaderResult ReadBmp(FileStream stream)
        {
            long fileLength = stream.Length;
            if (fileLength < 18)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "BMP 文件头被截断。");
            }

            stream.Position = 0;
            byte[] fileHeader = ReadExact(stream, 18);
            if (fileHeader[0] != 0x42 || fileHeader[1] != 0x4D)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "BMP 文件签名不匹配（缺少 BM 标识）。");
            }

            uint dibSize = ReadU32Le(fileHeader, 14);
            if (dibSize < 12)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "BMP 头长度无效。");
            }

            long headerEnd = 14L + dibSize;
            if (headerEnd > fileLength)
            {
                return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "BMP 文件头被截断。");
            }

            if (dibSize == 12)
            {
                // BITMAPCOREHEADER：width / height 为 16 位无符号整数
                stream.Position = 18;
                byte[] core = ReadExact(stream, 4);
                int width = ReadU16Le(core, 0);
                int height = ReadU16Le(core, 2);
                if (width <= 0 || height <= 0)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "BMP 尺寸无效（宽或高为 0）。");
                }

                return ImageHeaderResult.Ok(width, height);
            }

            if (dibSize >= 40)
            {
                // BITMAPINFOHEADER 及扩展版本（V2~V5），前 8 字节布局一致
                stream.Position = 18;
                byte[] info = ReadExact(stream, 8);
                int width = ReadI32Le(info, 0);
                int rawHeight = ReadI32Le(info, 4);
                if (width <= 0)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "BMP 宽度无效（必须大于 0）。");
                }

                if (rawHeight == 0 || rawHeight == int.MinValue)
                {
                    return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, "BMP 高度无效。");
                }

                // 负高度表示自顶向下存储，取绝对值作为像素高度。
                int height = rawHeight < 0 ? -rawHeight : rawHeight;
                return ImageHeaderResult.Ok(width, height);
            }

            return ImageHeaderResult.Fail(AssetData.ImportErrorCode.InvalidFileHeader, $"不支持的 BMP 头类型（DIB 头大小 {dibSize}）。");
        }

        private static bool IsSofMarker(int marker)
        {
            switch (marker)
            {
                case 0xC0:
                case 0xC1:
                case 0xC2:
                case 0xC3:
                case 0xC5:
                case 0xC6:
                case 0xC7:
                case 0xC9:
                case 0xCA:
                case 0xCB:
                case 0xCD:
                case 0xCE:
                case 0xCF:
                    return true;
                default:
                    return false;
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

        private static int ReadU16Le(byte[] buffer, int offset)
        {
            return buffer[offset] | (buffer[offset + 1] << 8);
        }

        private static uint ReadU32Le(byte[] buffer, int offset)
        {
            return (uint)(buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24));
        }

        private static int ReadI32Le(byte[] buffer, int offset)
        {
            return buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24);
        }

        private static uint ReadU32Be(byte[] buffer, int offset)
        {
            return ((uint)buffer[offset] << 24) | ((uint)buffer[offset + 1] << 16) | ((uint)buffer[offset + 2] << 8) | buffer[offset + 3];
        }
    }
}
