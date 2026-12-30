using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AssetRepairTool.AssetData;
using AssetRepairTool.Audio;
using AssetRepairTool.Images;
using AssetRepairTool.Logging;
using AssetRepairTool.Recheck;
using AssetRepairTool.Services;
using AssetRepairTool.Skybox;
using UnityEngine;

namespace AssetRepairTool.Core
{
    /// <summary>
    /// 独立构建中的可选运行时冒烟测试：命令行带 -art-smoke-test 时，在真实 Player（Mono）里
    /// 用临时夹具跑图片 / 音频 / 天空盒三个模块的检测与修复闭环，输出到 Player 日志后退出。
    /// 不修改仓库夹具、不改用户文件、不参与正常启动流程；与编辑器内 ReaderSelfTest 互补。
    /// </summary>
    public static class RuntimeSmokeTest
    {
        private const string Switch = "-art-smoke-test";
        public static int LastFailedCount { get; private set; } = -1;

        public static bool TryRun()
        {
            string[] args;
            try { args = Environment.GetCommandLineArgs(); }
            catch (Exception) { return false; }
            bool requested = false;
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], Switch, StringComparison.OrdinalIgnoreCase)) requested = true;
            if (!requested) return false;

            int passed = 0, failed = 0;
            string root = Path.Combine(Path.GetTempPath(), "art-runtime-smoke-" + Guid.NewGuid().ToString("N"));
            string src = Path.Combine(root, "src");
            string outDir = Path.Combine(root, "out");
            try
            {
                Directory.CreateDirectory(src);
                Directory.CreateDirectory(outDir);
                byte[] png = MakePng(32, 32);
                byte[] wav = MakeWav(64);
                byte[] garbage = Encoding.ASCII.GetBytes("TRAILING-GARBAGE-1234567890");

                var logging = new LoggingService();
                var recheck = new AssetFileRecheckService();
                var gate = new AssetTaskGate(logging, recheck);
                var rules = ImageRepairRuleRegistry.CreateDefault();
                var imageService = new ImageRepairService(logging, gate, recheck, rules);
                var audioService = new AudioRepairService(logging, gate, recheck);
                var skyboxService = new SkyboxRepairService(logging, gate, recheck, rules);

                // 图片：IEND 后无效尾部 -> 清理并另存
                byte[] tailed = Concat(png, garbage);
                string pngPath = Write(src, "smoke_png.png", tailed);
                AssetItem pngItem = Item(ModuleType.Image, pngPath);
                var imageInspect = imageService.Inspect(pngItem);
                Check(imageInspect != null && imageInspect.HasReport && imageInspect.State == ImageInspectionState.HasWarnings,
                    "IMG 检测应报告可修复警告", ref passed, ref failed);
                string pngOut = Path.Combine(outDir, "png_fixed.png");
                var imageResult = imageService.Execute(pngItem, pngOut);
                Check(imageResult.Success && imageResult.SourceUnchanged && imageResult.OutputPayloadEquivalent,
                    "IMG 修复闭环成功且源未改动", ref passed, ref failed);
                Check(File.Exists(pngOut) && new FileInfo(pngOut).Length == png.Length,
                    "IMG 输出清理尾部且未重新编码", ref passed, ref failed);

                // 音频：RIFF 大小字段错误 -> 修正并另存
                byte[] badRiff = (byte[])wav.Clone();
                WavStructureParser.WriteLe32(badRiff, 4, 0);
                string wavPath = Write(src, "smoke_wav.wav", badRiff);
                AssetItem wavItem = Item(ModuleType.Audio, wavPath);
                var audioInspect = audioService.Inspect(wavItem);
                Check(audioInspect != null && audioInspect.HasReport && audioInspect.State == AudioInspectionState.HasWarnings,
                    "AUD 检测应报告可修复警告", ref passed, ref failed);
                string wavOut = Path.Combine(outDir, "wav_fixed.wav");
                var audioResult = audioService.Execute(wavItem, wavOut);
                Check(audioResult.Success && audioResult.SourceUnchanged && audioResult.OutputReinspectionPassed,
                    "AUD 修复闭环成功且写后检测通过", ref passed, ref failed);

                // 天空盒：六面检查 + 标准化另存
                string[] names = { "sky_px.png", "sky_nx.png", "sky_py.png", "sky_ny.png", "sky_pz.png", "sky_nz.png" };
                var items = new List<AssetItem>();
                for (int i = 0; i < names.Length; i++)
                {
                    string path = Write(src, names[i], png);
                    items.Add(Item(ModuleType.Skybox, path));
                }
                SkyboxReport skyReport = skyboxService.Inspect(items);
                Check(skyReport.IsReady && skyReport.Faces.Count == 6,
                    "SKY 正常六面检查就绪", ref passed, ref failed);
                var skyResult = skyboxService.Execute(items, outDir);
                Check(skyResult.Success && skyResult.SourceUnchanged && skyResult.OutputPayloadEquivalent,
                    "SKY 标准化另存成功且源未改动", ref passed, ref failed);
                int outputs = 0;
                for (int i = 0; i < SkyboxInspector.FaceKeys.Length; i++)
                    if (File.Exists(Path.Combine(outDir, SkyboxInspector.FaceKeys[i] + ".png"))) outputs++;
                Check(outputs == 6, "SKY 输出六面标准命名文件齐全", ref passed, ref failed);

                Check(logging != null, "LOG 日志服务可用", ref passed, ref failed);
            }
            catch (Exception ex)
            {
                failed++;
                Debug.LogError("[RuntimeSmokeTest] 执行异常：" + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch (Exception ex) { Debug.LogWarning("[RuntimeSmokeTest] 临时目录清理失败：" + ex.Message); }
            }

            LastFailedCount = failed;
            Debug.Log($"[RuntimeSmokeTest] SUMMARY passed={passed} failed={failed} (Player / Mono / Windows x64)");
            return true;
        }

        private static void Check(bool condition, string message, ref int passed, ref int failed)
        {
            if (condition) { passed++; Debug.Log("[RuntimeSmokeTest] PASS " + message); }
            else { failed++; Debug.LogError("[RuntimeSmokeTest] FAIL " + message); }
        }

        private static AssetItem Item(ModuleType module, string path)
        {
            AssetFileSnapshots.TryCapture(path, true, out AssetFileSnapshot snapshot, out _);
            string ext = Path.GetExtension(path);
            AssetInfo info;
            if (module == ModuleType.Image) info = new ImageAssetInfo("图片", 32, 32);
            else if (module == ModuleType.Audio) info = AudioAssetInfo.BasicOnly("WAV", "冒烟测试样本");
            else info = new SkyboxAssetInfo("PNG");
            return new AssetItem(module, Path.GetFileName(path), Path.GetFullPath(path), ext,
                new FileInfo(path).Length, AssetImportStatus.Ready, info, null, null, null, snapshot);
        }

        private static string Write(string dir, string name, byte[] bytes)
        {
            string path = Path.Combine(dir, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private static byte[] Concat(byte[] a, byte[] b)
        {
            var result = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, result, 0, a.Length);
            Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
            return result;
        }

        /// <summary>构造结构合法的最小 PNG：签名 + IHDR + IDAT + IEND，CRC 用图片模块同一实现计算。</summary>
        private static byte[] MakePng(int width, int height)
        {
            using (var ms = new MemoryStream())
            {
                ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
                var ihdr = new byte[13];
                WriteBe32(ihdr, 0, (uint)width);
                WriteBe32(ihdr, 4, (uint)height);
                ihdr[8] = 8;   // bit depth
                ihdr[9] = 2;   // truecolor
                AppendChunk(ms, "IHDR", ihdr);
                // 结构检测只校验块链/CRC/边界，不解压 DEFLATE；IDAT 放一个占位载荷即可。
                AppendChunk(ms, "IDAT", new byte[] { 0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01 });
                AppendChunk(ms, "IEND", Array.Empty<byte>());
                return ms.ToArray();
            }
        }

        private static void AppendChunk(MemoryStream ms, string type, byte[] data)
        {
            var length = new byte[4];
            WriteBe32(length, 0, (uint)data.Length);
            ms.Write(length, 0, 4);
            byte[] typeBytes = Encoding.ASCII.GetBytes(type);
            ms.Write(typeBytes, 0, 4);
            if (data.Length > 0) ms.Write(data, 0, data.Length);
            var crcSource = new byte[4 + data.Length];
            Buffer.BlockCopy(typeBytes, 0, crcSource, 0, 4);
            if (data.Length > 0) Buffer.BlockCopy(data, 0, crcSource, 4, data.Length);
            var crcBytes = new byte[4];
            WriteBe32(crcBytes, 0, ImageStructureParser.Crc32(crcSource, 0, crcSource.Length));
            ms.Write(crcBytes, 0, 4);
        }

        private static void WriteBe32(byte[] b, int offset, uint value)
        {
            b[offset] = (byte)(value >> 24);
            b[offset + 1] = (byte)(value >> 16);
            b[offset + 2] = (byte)(value >> 8);
            b[offset + 3] = (byte)value;
        }

        /// <summary>构造标准 44 字节 PCM WAV 头 + 固定音频载荷。</summary>
        private static byte[] MakeWav(int payloadLength)
        {
            int total = 44 + payloadLength;
            var b = new byte[total];
            b[0] = (byte)'R'; b[1] = (byte)'I'; b[2] = (byte)'F'; b[3] = (byte)'F';
            WavStructureParser.WriteLe32(b, 4, (uint)(total - 8));
            b[8] = (byte)'W'; b[9] = (byte)'A'; b[10] = (byte)'V'; b[11] = (byte)'E';
            b[12] = (byte)'f'; b[13] = (byte)'m'; b[14] = (byte)'t'; b[15] = (byte)' ';
            WavStructureParser.WriteLe32(b, 16, 16);
            b[20] = 1; b[22] = 1; // PCM / 单声道
            WavStructureParser.WriteLe32(b, 24, 8000);
            WavStructureParser.WriteLe32(b, 28, 16000);
            b[32] = 2; b[34] = 16;
            b[36] = (byte)'d'; b[37] = (byte)'a'; b[38] = (byte)'t'; b[39] = (byte)'a';
            WavStructureParser.WriteLe32(b, 40, (uint)payloadLength);
            for (int i = 0; i < payloadLength; i++) b[44 + i] = (byte)(i * 7);
            return b;
        }
    }
}
