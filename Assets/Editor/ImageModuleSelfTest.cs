using System;
using System.Collections.Generic;
using System.IO;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Images;
using AssetRepairTool.Logging;
using AssetRepairTool.Recheck;
using AssetRepairTool.Services;
using UnityEngine;

namespace AssetRepairTool.EditorTools
{
    /// <summary>
    /// 图片模块代表性自测（编辑器内运行，不进入 Player）：
    /// 正常文件 / 明显损坏 / 边界情况 / 修复前后结果 / 原始文件保护 / 异常处理。
    /// 复用第三阶段真实夹具作为正常样本，其余损坏样本在临时目录按需生成，不污染仓库夹具。
    /// </summary>
    public static partial class ReaderSelfTest
    {
        public static void TestImageModule()
        {
            string root = Path.Combine(Path.GetTempPath(), "art-image-test-" + Guid.NewGuid().ToString("N"));
            string src = Path.Combine(root, "src");
            string outputDir = Path.Combine(root, "out");
            try
            {
                Directory.CreateDirectory(src);
                Directory.CreateDirectory(outputDir);
                string fixture = _dir;

                byte[] png = File.ReadAllBytes(Path.Combine(fixture, "img_png_640x360.png"));
                byte[] jpeg = File.ReadAllBytes(Path.Combine(fixture, "img_jpg_progressive.jpg"));
                byte[] bmp = File.ReadAllBytes(Path.Combine(fixture, "img_bmp_topdown_48x30.bmp"));
                byte[] garbage = System.Text.Encoding.ASCII.GetBytes("TRAILING-GARBAGE-1234567890");

                string pngOk = Write(src, "png_ok.png", png);
                string pngTail = Write(src, "png_tail.png", ImgConcat(png, garbage));
                string pngEmbedded = Write(src, "png_embedded.png", ImgConcat(png, png));
                string pngBadCrc = Write(src, "png_bad_crc.png", ImgFlip(png, 29)); // IHDR CRC 区域
                string pngTruncated = Write(src, "png_truncated.png", ImgTake(png, 40));
                string jpegOk = Write(src, "jpeg_ok.jpg", jpeg);
                string jpegTail = Write(src, "jpeg_tail.jpg", ImgConcat(jpeg, garbage));
                string jpegEmbedded = Write(src, "jpeg_embedded.jpg", ImgConcat(jpeg, jpeg));
                string jpegMpf = Write(src, "jpeg_mpf.jpg", ImgConcat(ImgInsertMpf(jpeg), garbage));
                string bmpOk = Write(src, "bmp_ok.bmp", bmp);
                string bmpSize = Write(src, "bmp_size.bmp", ImgPatch32Le(bmp, 2, 0));
                string bmpTruncated = Write(src, "bmp_truncated.bmp", ImgTake(bmp, bmp.Length - 8));
                string bmpVariant = Write(src, "bmp_bitfields.bmp", ImgPatch32Le(bmp, 30, 3));

                // ---------- 1. 正常文件：结构检测通过 ----------
                ImageInspectionReport okPng = ImageStructureParser.Parse(png, "png").Report;
                Check(okPng.ErrorCount == 0 && okPng.WarningCount == 0, "IMG 正常 PNG 检测应无错误无警告");
                ImageInspectionReport okJpeg = ImageStructureParser.Parse(jpeg, "jpeg").Report;
                Check(okJpeg.ErrorCount == 0, "IMG 正常 JPEG 检测应无错误");
                ImageInspectionReport okBmp = ImageStructureParser.Parse(bmp, "bmp").Report;
                Check(okBmp.ErrorCount == 0, "IMG 正常 BMP 检测应无错误");
                Check(ImageStructureParser.FormatIdForExtension(".jpeg") == "jpeg" &&
                      ImageStructureParser.FormatIdForExtension(".PNG") == "png" &&
                      ImageStructureParser.FormatIdForExtension(".gif") == "", "IMG 扩展名到格式的分派正确");

                // ---------- 2. 明显损坏 / 边界：问题分类与可修复性 ----------
                ImageStructureInfo tailPngInfo = ImageStructureParser.Parse(File.ReadAllBytes(pngTail), "png");
                Check(tailPngInfo.Report.CountOf(ImageIssueCodes.PngTrailingData) == 1 &&
                      ImgDisposition(tailPngInfo.Report, ImageIssueCodes.PngTrailingData) == ImageRepairDisposition.AutoRepairable,
                      "IMG PNG 尾部垃圾应被标为可自动修复");
                Check(tailPngInfo.PngChainComplete && tailPngInfo.PngIendEndOffset == png.Length,
                      "IMG PNG 尾部垃圾场景下 IEND 边界应精确定位");

                ImageInspectionReport badCrc = ImageStructureParser.Parse(File.ReadAllBytes(pngBadCrc), "png").Report;
                Check(badCrc.ErrorCount > 0 && ImgDisposition(badCrc, ImageIssueCodes.PngIhdrCrcMismatch) == ImageRepairDisposition.DetectOnly,
                      "IMG IHDR CRC 错误必须只检测、不自动重算");
                ImageInspectionReport truncatedPng = ImageStructureParser.Parse(File.ReadAllBytes(pngTruncated), "png").Report;
                Check(truncatedPng.ErrorCount > 0, "IMG 截断 PNG 应报告结构错误");
                ImageInspectionReport embeddedPng = ImageStructureParser.Parse(File.ReadAllBytes(pngEmbedded), "png").Report;
                Check(embeddedPng.CountOf(ImageIssueCodes.PngTrailingEmbeddedImage) == 1,
                      "IMG PNG 尾部拼接另一张图片必须只检测");

                ImageInspectionReport tailJpeg = ImageStructureParser.Parse(File.ReadAllBytes(jpegTail), "jpeg").Report;
                Check(tailJpeg.CountOf(ImageIssueCodes.JpegTrailingData) == 1 &&
                      ImgDisposition(tailJpeg, ImageIssueCodes.JpegTrailingData) == ImageRepairDisposition.AutoRepairable,
                      "IMG JPEG 尾部垃圾应被标为可自动修复");
                ImageInspectionReport embeddedJpeg = ImageStructureParser.Parse(File.ReadAllBytes(jpegEmbedded), "jpeg").Report;
                Check(embeddedJpeg.CountOf(ImageIssueCodes.JpegTrailingEmbeddedImage) == 1,
                      "IMG JPEG 尾部追加图片必须只检测");
                ImageInspectionReport mpfJpeg = ImageStructureParser.Parse(File.ReadAllBytes(jpegMpf), "jpeg").Report;
                Check(mpfJpeg.CountOf(ImageIssueCodes.JpegMpfMultiPicture) == 1 &&
                      mpfJpeg.CountOf(ImageIssueCodes.JpegTrailingData) == 0,
                      "IMG APP2 MPF 存在时禁止自动裁剪尾部");
                ImageInspectionReport noSof = ImageStructureParser.Parse(File.ReadAllBytes(Path.Combine(fixture, "jpg_no_sof.jpg")), "jpeg").Report;
                Check(noSof.ErrorCount > 0, "IMG 缺 SOF 的 JPEG 应报告结构错误");

                ImageInspectionReport sizeBmp = ImageStructureParser.Parse(File.ReadAllBytes(bmpSize), "bmp").Report;
                Check(ImgDisposition(sizeBmp, ImageIssueCodes.BmpDeclaredSizeMismatch) == ImageRepairDisposition.AutoRepairable,
                      "IMG BMP bfSize 错误且像素完整时应可自动修复");
                ImageInspectionReport cutBmp = ImageStructureParser.Parse(File.ReadAllBytes(bmpTruncated), "bmp").Report;
                Check(cutBmp.CountOf(ImageIssueCodes.BmpTruncatedPixelData) == 1 &&
                      ImgDisposition(cutBmp, ImageIssueCodes.BmpDeclaredSizeMismatch) == ImageRepairDisposition.DetectOnly,
                      "IMG BMP 像素截断时禁止仅凭文件长度改 bfSize");
                ImageInspectionReport variantBmp = ImageStructureParser.Parse(File.ReadAllBytes(bmpVariant), "bmp").Report;
                Check(variantBmp.CountOf(ImageIssueCodes.BmpUnsupportedVariant) == 1,
                      "IMG 压缩 BMP 变体应标为不支持而非损坏");

                // ---------- 3. 修复规则：只处理目标问题、前提再校验 ----------
                var registry = ImageRepairRuleRegistry.CreateDefault();
                Check(registry.GetRules("png").Count == 1 && registry.GetRules("jpeg").Count == 1 && registry.GetRules("bmp").Count == 1,
                      "IMG 默认注册 3 条安全规则");

                var pngRule = new PngStripTrailingDataRule();
                ImageRepairRuleResult pngFixed = pngRule.Apply(new ImageRepairContext(File.ReadAllBytes(pngTail), "png"));
                Check(pngFixed.Success && pngFixed.OutputBytes.Length == png.Length, "IMG PNG 规则输出应为源的严格前缀");
                Check(!pngRule.Apply(new ImageRepairContext(File.ReadAllBytes(pngEmbedded), "png")).Success,
                      "IMG PNG 规则不得裁剪拼接图片");
                Check(!pngRule.Apply(new ImageRepairContext(File.ReadAllBytes(pngBadCrc), "png")).Success,
                      "IMG PNG CRC 错误时规则前提不满足");
                var jpegRule = new JpegStripTrailingDataRule();
                Check(jpegRule.Apply(new ImageRepairContext(File.ReadAllBytes(jpegTail), "jpeg")).Success,
                      "IMG JPEG 规则应清理安全尾部");
                Check(!jpegRule.Apply(new ImageRepairContext(File.ReadAllBytes(jpegMpf), "jpeg")).Success,
                      "IMG JPEG 规则遇 MPF 必须失败");
                var bmpRule = new BmpFixFileSizeRule();
                ImageRepairRuleResult bmpFixed = bmpRule.Apply(new ImageRepairContext(File.ReadAllBytes(bmpSize), "bmp"));
                Check(bmpFixed.Success && ImgOnlyBfSizeDiffers(File.ReadAllBytes(bmpSize), bmpFixed.OutputBytes),
                      "IMG BMP 规则只改 bfSize 4 字节");
                Check(!bmpRule.Apply(new ImageRepairContext(File.ReadAllBytes(bmpTruncated), "bmp")).Success,
                      "IMG BMP 像素截断时规则必须失败");
                Check(!bmpRule.Apply(new ImageRepairContext(File.ReadAllBytes(bmpVariant), "bmp")).Success,
                      "IMG 不支持的 BMP 变体不得修复");

                // ---------- 4. 服务：检测记录、状态与失效 ----------
                var logging = new LoggingService();
                var recheck = new AssetFileRecheckService();
                var gate = new AssetTaskGate(logging, recheck);
                var service = new ImageRepairService(logging, gate, recheck, registry);
                AssetItem okItem = ImgItem(pngOk);
                ImageInspectionEntry entry = service.Inspect(okItem);
                Check(entry != null && entry.State == ImageInspectionState.Clean && entry.HasReport,
                      "IMG 检测服务正常图片应为 Clean");
                Check(service.RevalidateSelection(okItem) == entry, "IMG 有效报告的只读复检应保持幂等");
                Check(service.Prune(new List<AssetItem> { okItem }) == 0, "IMG 有效记录不应被清理");
                Check(service.Prune(new List<AssetItem>()) == 1, "IMG 移除素材后记录应被清理");

                AssetItem tailItem = ImgItem(pngTail);
                ImageInspectionEntry tailEntry = service.Inspect(tailItem);
                Check(tailEntry.State == ImageInspectionState.HasWarnings, "IMG 尾部垃圾检测应为 HasWarnings");

                // ---------- 5. 修复前后结果 + 原始文件保护 ----------
                string beforeHash = ImageRepairService.ComputeSha256(pngTail);
                string output = Path.Combine(outputDir, "png_tail_repaired.png");
                ImageRepairPreview noPath = service.BuildPreview(tailItem, string.Empty);
                Check(noPath.Status == ImageRepairStatus.OutputPathInvalid, "IMG 未选择输出路径时预览应阻止");
                ImageRepairPreview preview = service.BuildPreview(tailItem, output);
                Check(preview.CanExecute && preview.PlannedRules.Count == 1 &&
                      preview.PredictedOutputLength == png.Length, "IMG 有效预览应就绪且预测长度正确");
                Check(preview.PredictedAfterReport != null && preview.PredictedAfterReport.WarningCount == 0,
                      "IMG 预测输出的重新检测应无警告");
                Check(ImageRepairService.ComputeSha256(pngTail) == beforeHash, "IMG 预览阶段不得修改源文件");

                ImageRepairResult result = service.Execute(tailItem, output);
                Check(result.Success && result.OutputReinspectionPassed && result.OutputPayloadEquivalent && result.SourceUnchanged,
                      "IMG 执行修复应成功并通过写后重新检测/载荷等价/源保护");
                Check(File.Exists(output) && new FileInfo(output).Length == png.Length, "IMG 输出文件应为清理后的 PNG");
                Check(ImageRepairService.ComputeSha256(pngTail) == beforeHash, "IMG 执行后源文件 SHA-256 不变");
                Check(ImageStructureParser.Parse(File.ReadAllBytes(output), "png").Report.IsClean,
                      "IMG 输出文件重新检测应通过");

                ImageRepairResult blocked = service.Execute(tailItem, output);
                Check(blocked.Status == ImageRepairStatus.OutputFileExists && !blocked.Success,
                      "IMG 输出已存在时必须阻止且不得覆盖");
                Check(ImageRepairService.ComputeSha256(output) == preview.PredictedOutputSha256,
                      "IMG 拒绝覆盖后原输出文件保持完好");

                // JPEG / BMP 端到端修复
                string jpegOut = Path.Combine(outputDir, "jpeg_tail_repaired.jpg");
                ImageRepairResult jpegResult = service.Execute(ImgItem(jpegTail), jpegOut);
                Check(jpegResult.Success && File.Exists(jpegOut), "IMG JPEG 尾部清理端到端成功");
                string bmpOut = Path.Combine(outputDir, "bmp_size_repaired.bmp");
                ImageRepairResult bmpResult = service.Execute(ImgItem(bmpSize), bmpOut);
                Check(bmpResult.Success && File.Exists(bmpOut), "IMG BMP bfSize 修复端到端成功");
                Check(ImageStructureParser.Parse(File.ReadAllBytes(bmpOut), "bmp").Report.CountOf(ImageIssueCodes.BmpDeclaredSizeMismatch) == 0,
                      "IMG BMP 输出重新检测不再报告 bfSize 不一致");

                // 不可修复场景：结构错误 / MPF / 拼接图一律阻止
                Check(service.BuildPreview(ImgItem(pngBadCrc), Path.Combine(outputDir, "crc.png")).Status == ImageRepairStatus.UnrepairableIssues,
                      "IMG CRC 错误文件应阻止自动修复");
                Check(service.Execute(ImgItem(jpegMpf), Path.Combine(outputDir, "mpf.jpg")).Status != ImageRepairStatus.Success,
                      "IMG MPF 多图文件不得自动修复");
                Check(service.Execute(ImgItem(pngOk), Path.Combine(outputDir, "clean.png")).Status == ImageRepairStatus.NoChanges,
                      "IMG 正常文件应返回无可修复变化");
                Check(!File.Exists(Path.Combine(outputDir, "clean.png")), "IMG 无变化时不产生输出文件");

                // ---------- 6. 异常处理：不存在文件 / 超限 ----------
                Check(service.BuildPreview(ImgItem(Path.Combine(src, "missing.png")), Path.Combine(outputDir, "x.png")).Status == ImageRepairStatus.InvalidRequest,
                      "IMG 缺少导入快照的文件应返回请求无效");
                string gone = Write(src, "gone.png", png);
                AssetItem goneItem = ImgItem(gone);
                File.Delete(gone);
                Check(service.BuildPreview(goneItem, Path.Combine(outputDir, "gone.png")).Status == ImageRepairStatus.FileCheckFailed,
                      "IMG 导入后文件消失应返回复检失败");
                string huge = Path.Combine(src, "huge.png");
                using (var fs = new FileStream(huge, FileMode.Create, FileAccess.Write))
                {
                    fs.SetLength(ImageStructureParser.MaxFileBytes + 1);
                }
                Check(service.BuildPreview(ImgItem(huge), Path.Combine(outputDir, "huge.png")).Status == ImageRepairStatus.LimitExceeded,
                      "IMG 超过 64 MB 上限应安全返回 LimitExceeded");
                Check(ImageStructureParser.Parse(null, "png").Report.HasErrors, "IMG 空输入应返回错误报告而不崩溃");
                Check(ImageStructureParser.Parse(new byte[] { 1, 2, 3 }, "unknown").Report.HasErrors,
                      "IMG 不支持格式应返回错误报告");
            }
            catch (Exception ex)
            {
                Check(false, "IMG 测试执行异常：" + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch (Exception ex) { Debug.LogWarning("[ReaderSelfTest] 图片模块临时目录清理失败：" + ex.Message); }
            }
        }

        // ------------------------------------------------------------ 测试辅助

        private static AssetItem ImgItem(string path)
        {
            AssetFileSnapshots.TryCapture(path, true, out AssetFileSnapshot snapshot, out _);
            long size = File.Exists(path) ? new FileInfo(path).Length : 0;
            return new AssetItem(
                ModuleType.Image,
                Path.GetFileName(path),
                Path.GetFullPath(path),
                Path.GetExtension(path),
                size,
                AssetImportStatus.Ready,
                new ImageAssetInfo("图片", 1, 1),
                null, null, null, snapshot);
        }

        private static string Write(string dir, string name, byte[] bytes)
        {
            string path = Path.Combine(dir, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private static byte[] ImgConcat(byte[] a, byte[] b)
        {
            var result = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, result, 0, a.Length);
            Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
            return result;
        }

        private static byte[] ImgTake(byte[] a, int count)
        {
            int length = Math.Min(count, a.Length);
            var result = new byte[length];
            Buffer.BlockCopy(a, 0, result, 0, length);
            return result;
        }

        private static byte[] ImgFlip(byte[] a, int offset)
        {
            var result = (byte[])a.Clone();
            if (offset >= 0 && offset < result.Length) result[offset] ^= 0xFF;
            return result;
        }

        private static byte[] ImgPatch32Le(byte[] a, int offset, uint value)
        {
            var result = (byte[])a.Clone();
            ImageStructureParser.WriteLe32(result, offset, value);
            return result;
        }

        private static byte[] ImgInsertMpf(byte[] jpeg)
        {
            // 在 SOI 之后插入一个结构合法的 APP2 "MPF\0" 段，使段链仍可走通。
            byte[] payload = { 0x4D, 0x50, 0x46, 0x00, 0x00, 0x00 };
            int segLen = 2 + payload.Length;
            var segment = new byte[2 + segLen];
            segment[0] = 0xFF;
            segment[1] = 0xE2;
            segment[2] = (byte)(segLen >> 8);
            segment[3] = (byte)(segLen & 0xFF);
            Buffer.BlockCopy(payload, 0, segment, 4, payload.Length);
            var result = new byte[2 + segment.Length + Math.Max(0, jpeg.Length - 2)];
            result[0] = 0xFF;
            result[1] = 0xD8;
            Buffer.BlockCopy(segment, 0, result, 2, segment.Length);
            if (jpeg.Length > 2) Buffer.BlockCopy(jpeg, 2, result, 2 + segment.Length, jpeg.Length - 2);
            return result;
        }

        private static ImageRepairDisposition ImgDisposition(ImageInspectionReport report, string code)
        {
            for (int i = 0; i < report.Issues.Count; i++)
            {
                if (string.Equals(report.Issues[i].Code, code, StringComparison.Ordinal)) return report.Issues[i].Disposition;
            }
            return ImageRepairDisposition.None;
        }

        private static bool ImgOnlyBfSizeDiffers(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (i >= 2 && i < 6) continue;
                if (a[i] != b[i]) return false;
            }
            return true;
        }
    }
}
