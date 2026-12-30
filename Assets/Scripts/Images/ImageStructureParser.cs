using System;
using System.Collections.Generic;
using System.Text;

namespace AssetRepairTool.Images
{
    /// <summary>
    /// PNG / JPEG / BMP 只读结构解析器。
    /// 文件路径检测、修复后内存字节检测、写后重新检测全部调用本类的同一个 Parse 实现，
    /// 避免"文件检测"和"内存检测"出现两套逻辑。不解码像素、不重编码、不修改输入字节。
    /// 检测范围：签名、块/段链边界与长度、CRC 一致性、关键数据块、结束标记、尾部数据、BMP 头部与像素长度。
    /// CRC 不匹配只说明"CRC 字段与当前块数据不一致"，本模块一律只检测、不自动修复。
    /// </summary>
    public static class ImageStructureParser
    {
        public const long MaxFileBytes = 64L * 1024 * 1024;

        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        private static readonly uint[] CrcTable = BuildCrcTable();

        public static string FormatIdForExtension(string extension)
        {
            if (string.IsNullOrEmpty(extension)) return string.Empty;
            string ext = extension.ToLowerInvariant();
            if (ext == ".png") return "png";
            if (ext == ".jpg" || ext == ".jpeg") return "jpeg";
            if (ext == ".bmp") return "bmp";
            return string.Empty;
        }

        /// <summary>解析字节数组；bytes 为 null 时返回"无法读取"的错误报告，不抛异常。</summary>
        public static ImageStructureInfo Parse(byte[] bytes, string formatId)
        {
            var info = new ImageStructureInfo { FormatId = formatId ?? string.Empty };
            var issues = new List<ImageInspectionIssue>();

            if (bytes == null)
            {
                issues.Add(new ImageInspectionIssue(ImageIssueSeverity.Error, "image_unreadable",
                    "无法读取图片字节数据。", "文件", ImageRepairDisposition.DetectOnly));
                info.Report = new ImageInspectionReport(formatId, issues);
                return info;
            }

            info.Length = bytes.Length;
            if (formatId == "png") ParsePng(bytes, info, issues);
            else if (formatId == "jpeg") ParseJpeg(bytes, info, issues);
            else if (formatId == "bmp") ParseBmp(bytes, info, issues);
            else
            {
                issues.Add(new ImageInspectionIssue(ImageIssueSeverity.Error, "image_unsupported_format",
                    "当前版本暂不支持该图片格式的结构检测（支持 PNG / JPEG / BMP）。", "文件",
                    ImageRepairDisposition.DetectOnly));
                info.Supported = false;
            }

            // 问题上限：避免异常文件产生海量条目拖垮 UI（与 S3 报告截断策略一致的精神）。
            if (issues.Count > 200)
            {
                issues.RemoveRange(200, issues.Count - 200);
                issues.Add(new ImageInspectionIssue(ImageIssueSeverity.Warning, "image_issue_limit_reached",
                    "问题数量过多，仅展示前 200 条。", "报告", ImageRepairDisposition.None));
            }

            info.Report = new ImageInspectionReport(formatId, issues);
            return info;
        }

        // ---------------------------------------------------------------- PNG

        private static void ParsePng(byte[] b, ImageStructureInfo info, List<ImageInspectionIssue> issues)
        {
            info.Supported = true;
            if (b.Length < 8 || !Matches(b, 0, PngSignature))
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngInvalidSignature,
                    "PNG 文件签名无效或文件为空；无法按 PNG 结构解析。", "偏移 0",
                    ImageRepairDisposition.NeedsManual);
                return;
            }

            int offset = 8;
            bool hasIhdr = false, hasPlte = false, hasIdat = false, idatClosed = false, hasIend = false;
            bool allCrcValid = true, boundaryError = false, unknownCritical = false;
            bool invalidIhdr = false, invalidPlte = false, idatNotConsecutive = false;
            int colorType = -1, bitDepth = -1, interlace = -1;
            int chunkIndex = 0;
            long iendEnd = 0;

            while (offset < b.Length)
            {
                if (b.Length - offset < 8)
                {
                    Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngTruncatedChunk,
                        $"块头不足 8 字节，文件在偏移 {offset} 处被截断。", $"偏移 {offset}");
                    boundaryError = true;
                    break;
                }

                uint declaredLength = ReadBe32(b, offset);
                long dataOffset = (long)offset + 8;
                long crcOffset = dataOffset + declaredLength;
                long next = crcOffset + 4;
                if (declaredLength > int.MaxValue || next > b.Length)
                {
                    Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngChunkLengthOutOfBounds,
                        $"块 #{chunkIndex} 声明长度 {declaredLength} 字节，超出文件剩余范围；不猜测真实边界。",
                        $"偏移 {offset}");
                    boundaryError = true;
                    break;
                }

                string type = ReadAscii(b, offset + 4, 4);
                if (!IsAsciiLetters(type))
                {
                    Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngInvalidChunkType,
                        $"块 #{chunkIndex} 类型字节不是合法 ASCII 字母。", $"偏移 {offset}");
                    boundaryError = true;
                    break;
                }

                bool critical = IsUpperAscii(type[0]);
                uint storedCrc = ReadBe32(b, (int)crcOffset);
                uint computedCrc = Crc32(b, offset + 4, (int)(4 + declaredLength));
                if (storedCrc != computedCrc)
                {
                    allCrcValid = false;
                    string code = type == "IHDR" ? ImageIssueCodes.PngIhdrCrcMismatch
                        : type == "PLTE" ? ImageIssueCodes.PngPlteCrcMismatch
                        : type == "IDAT" ? ImageIssueCodes.PngIdatCrcMismatch
                        : ImageIssueCodes.PngAncillaryCrcMismatch;
                    Add(issues, ImageIssueSeverity.Error, code,
                        $"块 #{chunkIndex} {type} 的 CRC 与当前块数据不一致；只能证明校验字段与数据不符，无法证明只有 CRC 字段损坏，因此不自动重算。",
                        $"偏移 {crcOffset}");
                }

                if (type == "IHDR")
                {
                    if (chunkIndex != 0 || hasIhdr)
                    {
                        Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngMissingIhdr,
                            "IHDR 必须是第一个块且只能出现一次。", $"偏移 {offset}");
                        invalidIhdr = true;
                    }
                    else
                    {
                        hasIhdr = true;
                        if (declaredLength != 13)
                        {
                            invalidIhdr = true;
                        }
                        else
                        {
                            long width = ReadBe32(b, (int)dataOffset);
                            long height = ReadBe32(b, (int)dataOffset + 4);
                            bitDepth = b[(int)dataOffset + 8];
                            colorType = b[(int)dataOffset + 9];
                            int compression = b[(int)dataOffset + 10];
                            int filter = b[(int)dataOffset + 11];
                            interlace = b[(int)dataOffset + 12];
                            if (width <= 0 || height <= 0 || width > 1000000 || height > 1000000 ||
                                compression != 0 || filter != 0 || (interlace != 0 && interlace != 1) ||
                                !IsValidPngCombination(colorType, bitDepth))
                            {
                                invalidIhdr = true;
                            }
                        }
                        if (invalidIhdr)
                        {
                            Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngInvalidIhdr,
                                "IHDR 尺寸、位深/颜色类型组合或压缩/滤波/隔行字段不合法。", $"偏移 {dataOffset}",
                                ImageRepairDisposition.NeedsManual);
                        }
                    }
                }
                else if (type == "PLTE")
                {
                    hasPlte = true;
                    if (declaredLength == 0 || declaredLength % 3 != 0 || declaredLength > 768 ||
                        hasIdat || (colorType == 0 || colorType == 4))
                    {
                        invalidPlte = true;
                        Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngInvalidPlte,
                            "PLTE 长度、出现位置或颜色类型不合法。", $"偏移 {dataOffset}");
                    }
                }
                else if (type == "IDAT")
                {
                    if (idatClosed) idatNotConsecutive = true;
                    hasIdat = true;
                }
                else if (type == "IEND")
                {
                    hasIend = true;
                    if (declaredLength != 0)
                    {
                        Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngInvalidChunkType,
                            "IEND 块长度必须为 0。", $"偏移 {offset}");
                        boundaryError = true;
                    }
                    iendEnd = next;
                }
                else if (critical)
                {
                    unknownCritical = true;
                    Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngUnknownCriticalChunk,
                        $"未知关键块 {type}：解码器必须拒绝，本工具不做兼容处理。", $"偏移 {offset}");
                }

                if (type != "IDAT" && hasIdat) idatClosed = true;
                chunkIndex++;
                offset = (int)next;
                if (hasIend) break;
            }

            if (idatNotConsecutive)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngIdatNotConsecutive,
                    "IDAT 块不连续；zlib 数据被其他块打断。", "块链", ImageRepairDisposition.NeedsManual);
            }
            if (!hasIhdr && !invalidIhdr)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngMissingIhdr,
                    "缺少 IHDR 块。", "块链");
            }
            if (colorType == 3 && !hasPlte)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngMissingPlte,
                    "索引色 PNG 缺少 PLTE 调色板。", "块链", ImageRepairDisposition.NeedsManual);
            }
            if (!hasIdat)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngMissingIdat,
                    "缺少 IDAT 图像数据块。", "块链");
            }
            if (!hasIend)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.PngMissingIend,
                    "未找到 IEND 结束块；本版本不自动补 IEND（无法证明压缩流完整）。", "块链");
            }

            bool chainComplete = !boundaryError && !invalidIhdr && !invalidPlte && !idatNotConsecutive &&
                                hasIhdr && hasIdat && hasIend && allCrcValid && !unknownCritical;
            info.PngChainComplete = chainComplete;
            info.PngAllCrcValid = allCrcValid;
            info.PngHasIend = hasIend;
            info.PngIendEndOffset = iendEnd;

            if (hasIend && iendEnd < b.Length)
            {
                bool containsImage = ContainsKnownImageSignature(b, (int)iendEnd);
                info.PngTrailingSafe = !containsImage;
                if (containsImage)
                {
                    Add(issues, ImageIssueSeverity.Warning, ImageIssueCodes.PngTrailingEmbeddedImage,
                        "IEND 之后的尾部数据中包含其它图片容器签名，可能是拼接/附加图像；不自动裁剪。",
                        $"IEND 后 {b.Length - iendEnd} 字节");
                }
                else
                {
                    Add(issues, ImageIssueSeverity.Warning, ImageIssueCodes.PngTrailingData,
                        $"IEND 之后存在 {b.Length - iendEnd} 字节非规范尾部数据。",
                        $"IEND 后 {b.Length - iendEnd} 字节",
                        chainComplete ? ImageRepairDisposition.AutoRepairable : ImageRepairDisposition.DetectOnly,
                        chainComplete ? "png_strip_trailing_data" : "");
                }
            }
        }

        private static bool IsValidPngCombination(int colorType, int bitDepth)
        {
            if (colorType == 0) return bitDepth == 1 || bitDepth == 2 || bitDepth == 4 || bitDepth == 8 || bitDepth == 16;
            if (colorType == 2 || colorType == 4 || colorType == 6) return bitDepth == 8 || bitDepth == 16;
            if (colorType == 3) return bitDepth == 1 || bitDepth == 2 || bitDepth == 4 || bitDepth == 8;
            return false;
        }

        // ---------------------------------------------------------------- JPEG

        private static void ParseJpeg(byte[] b, ImageStructureInfo info, List<ImageInspectionIssue> issues)
        {
            info.Supported = true;
            if (b.Length < 2 || b[0] != 0xFF || b[1] != 0xD8)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.JpegInvalidSoi,
                    "JPEG 缺少 SOI（FF D8）起始标记。", "偏移 0", ImageRepairDisposition.NeedsManual);
                return;
            }

            int p = 2;
            bool hasSof = false, hasSos = false, hasEoi = false, hasMpf = false, hasDnl = false;
            bool structureError = false, zeroHeight = false, exoticSof = false;
            int sosCount = 0;
            long eoiEnd = 0;

            while (p < b.Length)
            {
                if (b[p] != 0xFF)
                {
                    Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.JpegInvalidSegmentLength,
                        $"偏移 {p} 处不是标记起始字节 FF，段链已失真。", $"偏移 {p}");
                    structureError = true;
                    break;
                }

                int q = p;
                while (q < b.Length && b[q] == 0xFF) q++;   // FF FF 填充
                if (q >= b.Length)
                {
                    Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.JpegTruncatedSegment,
                        "文件在标记填充字节处结束。", $"偏移 {p}");
                    structureError = true;
                    break;
                }

                byte marker = b[q];
                int markerOffset = q;
                p = q + 1;

                if (marker == 0xD9)
                {
                    hasEoi = true;
                    eoiEnd = p;
                    break;
                }
                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0xD8)
                {
                    continue; // 无长度标记（TEM / RST / 附加 SOI）
                }
                if (p + 2 > b.Length)
                {
                    Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.JpegTruncatedSegment,
                        "段长度字段不完整。", $"偏移 {markerOffset}");
                    structureError = true;
                    break;
                }

                int segLen = (b[p] << 8) | b[p + 1];
                if (segLen < 2 || (long)p + segLen > b.Length)
                {
                    Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.JpegInvalidSegmentLength,
                        $"标记 FF{marker:X2} 声明长度 {segLen} 字节，超出文件范围或小于 2。", $"偏移 {markerOffset}");
                    structureError = true;
                    break;
                }

                int dataStart = p + 2;
                int dataLength = segLen - 2;

                if (marker == 0xE2 && dataLength >= 4 &&
                    b[dataStart] == 0x4D && b[dataStart + 1] == 0x50 && b[dataStart + 2] == 0x46 && b[dataStart + 3] == 0x00)
                {
                    hasMpf = true;
                }
                if (IsSofMarker(marker))
                {
                    hasSof = true;
                    if (dataLength < 6 || dataLength != 6 + 3 * b[dataStart + 5] ||
                        ReadBe16(b, dataStart + 1) == 0 || ReadBe16(b, dataStart + 3) == 0 || b[dataStart + 5] == 0)
                    {
                        Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.JpegInvalidSof,
                            "SOF 帧头长度、尺寸或分量数不合法。", $"偏移 {markerOffset}",
                            ImageRepairDisposition.NeedsManual);
                        structureError = true;
                    }
                    if (ReadBe16(b, dataStart + 1) == 0) zeroHeight = true;
                    if (marker != 0xC0 && marker != 0xC1 && marker != 0xC2) exoticSof = true;
                }

                p = dataStart + dataLength;
                if (marker != 0xDA) continue;

                // SOS 之后的熵编码数据：状态机处理 FF00 填充、FF FF 填充、RST 重启与 DNL。
                hasSos = true;
                sosCount++;
                bool scanEndedAtMarker = false;
                while (p < b.Length)
                {
                    if (b[p] != 0xFF) { p++; continue; }
                    int r = p + 1;
                    while (r < b.Length && b[r] == 0xFF) r++;
                    if (r >= b.Length) break;
                    byte m = b[r];
                    if (m == 0x00) { p = r + 1; continue; }              // 字节填充，属于数据
                    if (m >= 0xD0 && m <= 0xD7) { p = r + 1; continue; } // 重启标记，继续扫描
                    if (m == 0xDC)                                       // DNL 定义行数
                    {
                        hasDnl = true;
                        if (r + 5 > b.Length) { p = b.Length; break; }
                        p = r + 5;
                        continue;
                    }
                    p = r - 1; // 让外层段链循环读取该 FF 与其后的标记
                    scanEndedAtMarker = true;
                    break;
                }

                if (!scanEndedAtMarker)
                {
                    Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.JpegTruncatedEntropyData,
                        "熵编码扫描在遇到结束标记前到达文件末尾；补 EOI 不能恢复丢失的图像数据。", $"偏移 {p}");
                    structureError = true;
                    break;
                }
            }

            if (!hasSof) Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.JpegMissingSof, "缺少 SOF 帧头。", "段链");
            if (!hasSos) Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.JpegMissingSos, "缺少 SOS 扫描起始标记。", "段链");
            if (!hasEoi) Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.JpegMissingEoi,
                "未找到 EOI 结束标记；本版本不自动补 EOI。", "段链");
            if (hasMpf) Add(issues, ImageIssueSeverity.Warning, ImageIssueCodes.JpegMpfMultiPicture,
                "检测到 APP2 MPF 多图标记，主图 EOI 后可能是合法附加图像；禁止自动裁剪，需专用工具处理。", "APP2 MPF");
            if (hasDnl) Add(issues, ImageIssueSeverity.Warning, ImageIssueCodes.JpegDnlMarker,
                "检测到 DNL 定义行数标记，属于特殊编码；不自动清理尾部数据。", "熵扫描");
            if (exoticSof) Add(issues, ImageIssueSeverity.Info, ImageIssueCodes.JpegExoticSof,
                "非基线/非渐进常规 SOF 编码；仅校验容器结构，不验证像素可解码性。", "SOF");

            bool chainComplete = !structureError && hasSof && hasSos && hasEoi && sosCount > 0;
            info.JpegChainComplete = chainComplete;
            info.JpegHasMpf = hasMpf;
            info.JpegHasDnl = hasDnl || zeroHeight;
            info.JpegEoiEndOffset = eoiEnd;

            if (hasEoi && eoiEnd < b.Length)
            {
                bool safe = chainComplete && !hasMpf && !info.JpegHasDnl &&
                            !ContainsKnownImageSignature(b, (int)eoiEnd);
                info.JpegTrailingSafe = safe;
                if (safe)
                {
                    Add(issues, ImageIssueSeverity.Warning, ImageIssueCodes.JpegTrailingData,
                        $"EOI 之后存在 {b.Length - eoiEnd} 字节非规范尾部数据，未发现多图或其它图像容器签名。",
                        $"EOI 后 {b.Length - eoiEnd} 字节",
                        ImageRepairDisposition.AutoRepairable, "jpeg_strip_trailing_data");
                }
                else
                {
                    Add(issues, ImageIssueSeverity.Warning, ImageIssueCodes.JpegTrailingEmbeddedImage,
                        $"EOI 之后存在 {b.Length - eoiEnd} 字节数据，但无法确认其中不含合法附加图像（MPF/DNL/结构异常/容器签名），一律不自动清理。",
                        $"EOI 后 {b.Length - eoiEnd} 字节");
                }
            }
        }

        private static bool IsSofMarker(byte marker)
        {
            if (marker < 0xC0 || marker > 0xCF) return false;
            return marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
        }

        // ---------------------------------------------------------------- BMP

        private static void ParseBmp(byte[] b, ImageStructureInfo info, List<ImageInspectionIssue> issues)
        {
            info.Supported = true;
            if (b.Length < 14 || b[0] != 0x42 || b[1] != 0x4D)
            {
                Add(issues, ImageIssueSeverity.Error, b.Length < 14 ? ImageIssueCodes.BmpTruncatedHeader : ImageIssueCodes.BmpInvalidSignature,
                    b.Length < 14 ? "BMP 文件头不足 14 字节。" : "BMP 缺少 BM 签名。", "偏移 0",
                    ImageRepairDisposition.NeedsManual);
                return;
            }

            uint declaredSize = ReadLe32(b, 2);
            uint pixelOffset = ReadLe32(b, 10);
            uint dibSize = ReadLe32(b, 14); // BITMAPFILEHEADER 为 14 字节，DIB 头紧随其后
            info.BmpDeclaredSize = declaredSize;

            if (b.Length < 14L + dibSize)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.BmpTruncatedHeader,
                    $"DIB 头声明 {dibSize} 字节，但文件长度不足。", "偏移 14");
                return;
            }

            if (dibSize != 12 && dibSize != 40 && dibSize != 52 && dibSize != 56 && dibSize != 108 && dibSize != 124)
            {
                info.BmpSupportedVariant = false;
                AddUnsupportedBmp(issues, $"DIB 头大小 {dibSize} 属于不支持的 BMP 变体，无法可靠计算像素数据范围。");
                ReportBmpSizeMismatch(info, issues, declaredSize, false);
                return;
            }

            bool core = dibSize == 12;
            long width, height;
            int planes, bitCount;
            uint compression = 0;
            uint clrUsed = 0;
            if (core)
            {
                width = ReadLe16(b, 18);
                height = (short)ReadLe16(b, 20);
                planes = ReadLe16(b, 22);
                bitCount = ReadLe16(b, 24);
            }
            else
            {
                width = (int)ReadLe32(b, 18);
                height = (int)ReadLe32(b, 22);
                planes = ReadLe16(b, 26);
                bitCount = ReadLe16(b, 28);
                compression = ReadLe32(b, 30);
                if (b.Length >= 50) clrUsed = ReadLe32(b, 46);
            }

            bool bitCountSupported = core
                ? (bitCount == 1 || bitCount == 4 || bitCount == 8 || bitCount == 24)
                : (bitCount == 1 || bitCount == 4 || bitCount == 8 || bitCount == 16 || bitCount == 24 || bitCount == 32);
            if (planes != 1 || !bitCountSupported || compression != 0)
            {
                info.BmpSupportedVariant = false;
                AddUnsupportedBmp(issues,
                    $"planes={planes}、位深={bitCount}、compression={compression} 属于不支持的 BMP 变体（仅支持 planes=1 且未压缩 BI_RGB），不推断像素长度。");
                ReportBmpSizeMismatch(info, issues, declaredSize, false);
                return;
            }
            info.BmpSupportedVariant = true;

            if (width <= 0 || height == 0 || height == int.MinValue)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.BmpInvalidDimensions,
                    "BMP 宽度/高度非法。", "DIB 头", ImageRepairDisposition.NeedsManual);
                ReportBmpSizeMismatch(info, issues, declaredSize, false);
                return;
            }

            long paletteEntries = clrUsed != 0 ? clrUsed : (bitCount <= 8 ? (1L << bitCount) : 0L);
            long paletteBytes = paletteEntries * (core ? 3L : 4L);
            long headerEnd = 14L + dibSize;
            long minOffset = headerEnd + paletteBytes;
            if (minOffset > b.Length)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.BmpInvalidPalette,
                    "索引色调色板数据超出文件长度。", $"偏移 {headerEnd}", ImageRepairDisposition.DetectOnly);
                ReportBmpSizeMismatch(info, issues, declaredSize, false);
                return;
            }

            long offset = pixelOffset;
            bool offBitsValid = offset >= minOffset && offset <= b.Length;
            info.BmpOffBitsValid = offBitsValid;
            if (!offBitsValid)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.BmpInvalidPixelOffset,
                    $"bfOffBits={offset} 小于头部+调色板末尾 {minOffset} 或超出文件长度，不自动推断偏移。", "偏移 10");
            }

            long rowStride = ((width * bitCount + 31) / 32) * 4;
            long requiredPixels = rowStride * Math.Abs(height);
            bool pixelComplete = offBitsValid && requiredPixels <= b.Length - offset;
            info.BmpPixelComplete = pixelComplete;
            if (!pixelComplete && offBitsValid)
            {
                Add(issues, ImageIssueSeverity.Error, ImageIssueCodes.BmpTruncatedPixelData,
                    $"未压缩像素数据不足：需要 {requiredPixels} 字节，实际仅有 {b.Length - offset} 字节；禁止补零伪造像素。",
                    $"偏移 {offset}");
            }

            // b.Length 为 int，天然可由 32 位 bfSize 表示；此处显式记录该前提，供规则侧复核。
            bool fixable = info.BmpSupportedVariant && offBitsValid && pixelComplete;
            ReportBmpSizeMismatch(info, issues, declaredSize, fixable);
        }

        private static void ReportBmpSizeMismatch(ImageStructureInfo info, List<ImageInspectionIssue> issues, uint declared, bool fixable)
        {
            if (declared == (uint)info.Length) return;
            string message = fixable
                ? $"bfSize 声明 {declared} 字节，文件实际长度 {info.Length} 字节；DIB、偏移与未压缩像素数据均已校验通过，可修正该 4 字节字段。"
                : $"bfSize 声明 {declared} 字节，文件实际长度 {info.Length} 字节，但不满足严格前提（支持的未压缩 DIB、合法 bfOffBits、完整像素数据、长度可表示），因此只检测不修改。";
            Add(issues, ImageIssueSeverity.Warning, ImageIssueCodes.BmpDeclaredSizeMismatch, message, "偏移 2",
                fixable ? ImageRepairDisposition.AutoRepairable : ImageRepairDisposition.DetectOnly,
                fixable ? "bmp_fix_file_size" : "");
        }

        private static void AddUnsupportedBmp(List<ImageInspectionIssue> issues, string detail)
        {
            Add(issues, ImageIssueSeverity.Warning, ImageIssueCodes.BmpUnsupportedVariant,
                detail + " 这是" + "不支持的变体说明，不等同于文件损坏。", "DIB 头");
        }

        // ---------------------------------------------------------------- helpers

        private static void Add(List<ImageInspectionIssue> issues, ImageIssueSeverity severity, string code,
            string message, string location, ImageRepairDisposition disposition = ImageRepairDisposition.DetectOnly,
            string ruleId = "")
        {
            issues.Add(new ImageInspectionIssue(severity, code, message, location, disposition, ruleId));
        }

        /// <summary>尾部区域任意偏移是否含已知图像容器签名（用于阻止误裁合法附加图像）。</summary>
        private static bool ContainsKnownImageSignature(byte[] b, int start)
        {
            if (start < 0 || start >= b.Length) return false;
            for (int i = start; i < b.Length; i++)
            {
                if (b[i] == 0xFF && i + 1 < b.Length && b[i + 1] == 0xD8) return true; // JPEG SOI
                if (i + 8 <= b.Length && Matches(b, i, PngSignature)) return true;
                if (i + 6 <= b.Length)
                {
                    string head = ReadAscii(b, i, 4);
                    if (head == "GIF8" && (b[i + 4] == '7' || b[i + 4] == '9')) return true;
                    if (head == "RIFF" && i + 12 <= b.Length && ReadAscii(b, i + 8, 4) == "WEBP") return true;
                }
                if (i + 4 <= b.Length &&
                    ((b[i] == 0x49 && b[i + 1] == 0x49 && b[i + 2] == 0x2A && b[i + 3] == 0x00) ||
                     (b[i] == 0x4D && b[i + 1] == 0x4D && b[i + 2] == 0x00 && b[i + 3] == 0x2A))) return true; // TIFF
            }
            return false;
        }

        private static bool Matches(byte[] b, int offset, byte[] pattern)
        {
            if (offset < 0 || offset + pattern.Length > b.Length) return false;
            for (int i = 0; i < pattern.Length; i++)
            {
                if (b[offset + i] != pattern[i]) return false;
            }
            return true;
        }

        private static bool IsAsciiLetters(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length != 4) return false;
            for (int i = 0; i < 4; i++)
            {
                char c = text[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))) return false;
            }
            return true;
        }

        private static bool IsUpperAscii(char c) { return c >= 'A' && c <= 'Z'; }

        private static string ReadAscii(byte[] b, int offset, int count)
        {
            if (offset < 0 || offset + count > b.Length) return string.Empty;
            var sb = new StringBuilder(count);
            for (int i = 0; i < count; i++) sb.Append((char)b[offset + i]);
            return sb.ToString();
        }

        public static uint ReadBe32(byte[] b, int offset)
        {
            return ((uint)b[offset] << 24) | ((uint)b[offset + 1] << 16) | ((uint)b[offset + 2] << 8) | b[offset + 3];
        }

        public static int ReadBe16(byte[] b, int offset) { return (b[offset] << 8) | b[offset + 1]; }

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

        public static uint Crc32(byte[] b, int offset, int count)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < count; i++)
            {
                crc = CrcTable[(crc ^ b[offset + i]) & 0xFF] ^ (crc >> 8);
            }
            return crc ^ 0xFFFFFFFFu;
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                }
                table[n] = c;
            }
            return table;
        }
    }
}
