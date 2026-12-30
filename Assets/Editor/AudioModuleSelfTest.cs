using System;
using System.Collections.Generic;
using System.IO;
using AssetRepairTool.AssetData;
using AssetRepairTool.Audio;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using AssetRepairTool.Recheck;
using AssetRepairTool.Services;
using UnityEngine;

namespace AssetRepairTool.EditorTools
{
    /// <summary>音频（WAV）模块代表性自测：正常 / 损坏 / 边界 / 修复前后 / 源保护 / 异常处理。</summary>
    public static partial class ReaderSelfTest
    {
        public static void TestAudioModule()
        {
            string root = Path.Combine(Path.GetTempPath(), "art-audio-test-" + Guid.NewGuid().ToString("N"));
            string src = Path.Combine(root, "src");
            string outDir = Path.Combine(root, "out");
            try
            {
                Directory.CreateDirectory(src);
                Directory.CreateDirectory(outDir);
                byte[] normal = AudMakeWav(64);
                string okPath = Write(src, "ok.wav", normal);
                string riffPath = Write(src, "riff.wav", AudPatch(normal, 4, 0));
                string dataPath = Write(src, "data.wav", AudPatch(normal, 40, 32)); // data 长度字段在偏移 40
                byte[] both = AudPatch(normal, 40, 32);
                string bothPath = Write(src, "both.wav", AudPatch(both, 4, 0));
                string truncatedPath = Write(src, "truncated.wav", AudTake(AudPatch(normal, 40, 512), 60));
                string badFmtPath = Write(src, "badfmt.wav", AudPatch16(normal, 22, 0));
                string extraPath = Write(src, "extra.wav", AudAppendListChunk(normal));
                string notRiffPath = Write(src, "notriff.wav", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
                string mp3Path = Write(src, "sample.mp3", new byte[] { 0x49, 0x44, 0x33, 0x03, 0, 0, 0, 0 });

                // ---------- 正常 / 格式识别 ----------
                WavInfo ok = WavStructureParser.Parse(normal);
                Check(ok.Report.IsClean && ok.ChainValid && ok.HasFmt && ok.HasData,
                    "AUD 正常 WAV 结构检测通过");
                Check(WavStructureParser.IsSupportedExtension(".wav") && !WavStructureParser.IsSupportedExtension(".mp3"),
                    "AUD 仅 WAV 支持结构检测");

                // ---------- 明显损坏 / 边界 ----------
                WavInfo riff = WavStructureParser.Parse(File.ReadAllBytes(riffPath));
                Check(riff.Report.CountOf("wav_riff_size_mismatch") == 1 && riff.RiffFixable && riff.Report.ErrorCount == 0,
                    "AUD RIFF 大小错误在结构自洽时可修复");
                WavInfo data = WavStructureParser.Parse(File.ReadAllBytes(dataPath));
                Check(data.Report.CountOf("wav_data_size_mismatch") == 1 && data.DataSizeFixable && !data.RiffFixable,
                    "AUD data 长度偏小时应先修 data，RIFF 修复暂不可用");
                WavInfo truncated = WavStructureParser.Parse(File.ReadAllBytes(truncatedPath));
                Check(truncated.Report.CountOf("wav_truncated_data") == 1 && truncated.Report.ErrorCount > 0,
                    "AUD 音频数据截断应报告错误且不可恢复");
                Check(WavStructureParser.Parse(File.ReadAllBytes(badFmtPath)).Report.CountOf("wav_invalid_fmt") == 1,
                    "AUD 非法 PCM 参数应被检出");
                Check(WavStructureParser.Parse(File.ReadAllBytes(notRiffPath)).Report.CountOf("wav_invalid_riff") == 1,
                    "AUD 非 RIFF 文件应被检出");
                Check(WavStructureParser.Parse(File.ReadAllBytes(extraPath)).Report.CountOf("wav_extra_chunks_after_data") == 1,
                    "AUD data 后的其它块应只检测、不改写长度");
                Check(WavStructureParser.Parse(null).Report.ErrorCount > 0, "AUD 空输入不崩溃并返回错误报告");

                // ---------- 修复规则：只改 4 字节长度字段 ----------
                byte[] fixedRiff = WavStructureParser.ApplyFix(File.ReadAllBytes(riffPath), WavStructureParser.FixRiffSizeRuleId);
                Check(fixedRiff != null && WavStructureParser.Parse(fixedRiff).Report.IsClean,
                    "AUD 修正 RIFF 大小后重新检测通过");
                byte[] fixedData = WavStructureParser.ApplyFix(File.ReadAllBytes(dataPath), WavStructureParser.FixDataSizeRuleId);
                Check(fixedData != null && WavStructureParser.Parse(fixedData).Report.IsClean,
                    "AUD 修正 data 长度后重新检测通过");
                Check(AudOnlyLengthFieldsDiffer(File.ReadAllBytes(dataPath), fixedData, data),
                    "AUD data 修复不得改动音频样本字节");
                Check(WavStructureParser.ApplyFix(File.ReadAllBytes(truncatedPath), WavStructureParser.FixDataSizeRuleId) == null,
                    "AUD 截断数据不得应用长度修复");

                // ---------- 服务：检测状态、不支持格式、失效 ----------
                var logging = new LoggingService();
                var recheck = new AssetFileRecheckService();
                var gate = new AssetTaskGate(logging, recheck);
                var service = new AudioRepairService(logging, gate, recheck);
                AssetItem okItem = AudItem(okPath);
                AudioInspectionEntry clean = service.Inspect(okItem);
                Check(clean != null && clean.State == AudioInspectionState.Clean && clean.HasReport,
                    "AUD 检测服务正常 WAV 应为 Clean");
                Check(service.RevalidateSelection(okItem) == clean, "AUD 有效报告只读复检保持幂等");
                Check(service.Prune(new List<AssetItem> { okItem }) == 0, "AUD 有效记录不被清理");
                AudioInspectionEntry unsupported = service.Inspect(AudItem(mp3Path));
                Check(unsupported.State == AudioInspectionState.UnsupportedFormat,
                    "AUD MP3 应展示为暂不支持结构检测，而非解析异常");

                // ---------- 端到端：修复前后 / 源保护 / 失败场景 ----------
                AssetItem riffItem = AudItem(riffPath);
                string before = AudioRepairService.Sha256(riffPath);
                string output = Path.Combine(outDir, "riff_repaired.wav");
                Check(service.BuildPreview(riffItem, string.Empty).Status == AudioRepairStatus.OutputPathInvalid,
                    "AUD 未选择输出路径时预览应阻止");
                AudioRepairPreview preview = service.BuildPreview(riffItem, output);
                Check(preview.CanExecute && preview.PlannedRules.Count == 1 && preview.PredictedAfterReport.IsClean,
                    "AUD 有效预览应就绪且预测报告干净");
                Check(AudioRepairService.Sha256(riffPath) == before, "AUD 预览阶段不得修改源文件");
                AudioRepairResult result = service.Execute(riffItem, output);
                Check(result.Success && result.SourceUnchanged && result.OutputReinspectionPassed && result.OutputPayloadEquivalent,
                    "AUD 执行修复成功并通过写后验证与源保护");
                Check(AudioRepairService.Sha256(riffPath) == before, "AUD 执行后源文件 SHA-256 不变");
                Check(WavStructureParser.Parse(File.ReadAllBytes(output)).Report.IsClean, "AUD 输出文件重新检测通过");
                Check(service.Execute(riffItem, output).Status == AudioRepairStatus.OutputFileExists,
                    "AUD 输出已存在时必须阻止且不得覆盖");
                Check(AudioRepairService.Sha256(output) == preview.PredictedOutputSha256, "AUD 拒绝覆盖后输出保持完好");

                // 两个字段同时错误：按顺序链式修复
                string bothOut = Path.Combine(outDir, "both_repaired.wav");
                AudioRepairResult bothResult = service.Execute(AudItem(bothPath), bothOut);
                Check(bothResult.Success && bothResult.Rules.Count == 2 && File.Exists(bothOut),
                    "AUD data 与 RIFF 长度同时错误可按固定顺序修复");
                Check(WavStructureParser.Parse(File.ReadAllBytes(bothOut)).Report.IsClean,
                    "AUD 组合修复输出重新检测通过");

                Check(service.Execute(AudItem(truncatedPath), Path.Combine(outDir, "trunc.wav")).Status == AudioRepairStatus.UnrepairableIssues,
                    "AUD 截断文件应阻止自动修复");
                Check(service.Execute(AudItem(okPath), Path.Combine(outDir, "clean.wav")).Status == AudioRepairStatus.NoChanges,
                    "AUD 正常文件应返回无可修复变化");
                Check(!File.Exists(Path.Combine(outDir, "clean.wav")), "AUD 无变化时不产生输出文件");

                // ---------- 异常处理 ----------
                string gone = Write(src, "gone.wav", normal);
                AssetItem goneItem = AudItem(gone);
                File.Delete(gone);
                Check(service.BuildPreview(goneItem, Path.Combine(outDir, "gone.wav")).Status == AudioRepairStatus.FileCheckFailed,
                    "AUD 导入后文件消失应返回复检失败");
                string huge = Path.Combine(src, "huge.wav");
                using (var fs = new FileStream(huge, FileMode.Create, FileAccess.Write))
                    fs.SetLength(WavStructureParser.MaxFileBytes + 1);
                Check(service.BuildPreview(AudItem(huge), Path.Combine(outDir, "huge.wav")).Status == AudioRepairStatus.LimitExceeded,
                    "AUD 超过 64 MB 上限应安全返回");
            }
            catch (Exception ex)
            {
                Check(false, "AUD 测试执行异常：" + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch (Exception ex) { Debug.LogWarning("[ReaderSelfTest] 音频模块临时目录清理失败：" + ex.Message); }
            }
        }

        // ------------------------------------------------------------ 辅助

        private static AssetItem AudItem(string path)
        {
            AssetFileSnapshots.TryCapture(path, true, out AssetFileSnapshot snapshot, out _);
            long size = File.Exists(path) ? new FileInfo(path).Length : 0;
            return new AssetItem(ModuleType.Audio, Path.GetFileName(path), Path.GetFullPath(path),
                Path.GetExtension(path), size, AssetImportStatus.Ready,
                AudioAssetInfo.BasicOnly("WAV", "结构检测自测样本"), null, null, null, snapshot);
        }

        private static byte[] AudMakeWav(int payloadLength)
        {
            int total = 44 + payloadLength;
            var b = new byte[total];
            b[0] = (byte)'R'; b[1] = (byte)'I'; b[2] = (byte)'F'; b[3] = (byte)'F';
            WavStructureParser.WriteLe32(b, 4, (uint)(total - 8));
            b[8] = (byte)'W'; b[9] = (byte)'A'; b[10] = (byte)'V'; b[11] = (byte)'E';
            b[12] = (byte)'f'; b[13] = (byte)'m'; b[14] = (byte)'t'; b[15] = (byte)' ';
            WavStructureParser.WriteLe32(b, 16, 16);
            AudWrite16(b, 20, 1);      // PCM
            AudWrite16(b, 22, 1);      // 1 声道
            WavStructureParser.WriteLe32(b, 24, 8000);   // 采样率
            WavStructureParser.WriteLe32(b, 28, 16000);  // 字节率
            AudWrite16(b, 32, 2);      // blockAlign
            AudWrite16(b, 34, 16);     // 位深
            b[36] = (byte)'d'; b[37] = (byte)'a'; b[38] = (byte)'t'; b[39] = (byte)'a';
            WavStructureParser.WriteLe32(b, 40, (uint)payloadLength);
            for (int i = 0; i < payloadLength; i++) b[44 + i] = (byte)(i * 7);
            return b;
        }

        private static void AudWrite16(byte[] b, int offset, int value)
        {
            b[offset] = (byte)(value & 0xFF);
            b[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        private static byte[] AudPatch(byte[] source, int offset, uint value)
        {
            var copy = (byte[])source.Clone();
            WavStructureParser.WriteLe32(copy, offset, value);
            return copy;
        }

        private static byte[] AudPatch16(byte[] source, int offset, int value)
        {
            var copy = (byte[])source.Clone();
            AudWrite16(copy, offset, value);
            return copy;
        }

        private static byte[] AudTake(byte[] source, int count)
        {
            var copy = new byte[count];
            Buffer.BlockCopy(source, 0, copy, 0, count);
            return copy;
        }

        private static byte[] AudAppendListChunk(byte[] source)
        {
            var result = new byte[source.Length + 12];
            Buffer.BlockCopy(source, 0, result, 0, source.Length);
            int p = source.Length;
            result[p] = (byte)'L'; result[p + 1] = (byte)'I'; result[p + 2] = (byte)'S'; result[p + 3] = (byte)'T';
            WavStructureParser.WriteLe32(result, p + 4, 4);
            result[p + 8] = (byte)'I'; result[p + 9] = (byte)'N'; result[p + 10] = (byte)'F'; result[p + 11] = (byte)'O';
            return result;
        }

        private static bool AudOnlyLengthFieldsDiffer(byte[] a, byte[] b, WavInfo info)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] == b[i]) continue;
                bool riff = i >= 4 && i < 8;
                bool data = i >= info.DataHeaderOffset + 4 && i < info.DataHeaderOffset + 8;
                if (!riff && !data) return false;
            }
            return true;
        }
    }
}
