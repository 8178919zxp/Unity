using System;
using System.Collections.Generic;
using System.IO;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Import;
using AssetRepairTool.Logging;
using AssetRepairTool.Platform;
using AssetRepairTool.Services;
using UnityEditor;
using UnityEngine;

namespace AssetRepairTool.EditorTools
{
    /// <summary>
    /// 第四步读取器与第三步服务逻辑的自动化自测（仅在编辑器中运行，不进入运行时构建）。
    /// 使用 testdata/phase3/readers 下的真实二进制文件验证信息读取、失败不入列表、
    /// 去重、移除、清空与日志；结果写入 Editor 日志，并可通过环境变量导出 JSON。
    /// </summary>
    public static class ReaderSelfTest
    {
        [Serializable]
        private sealed class TestSummary
        {
            public int passed;
            public int failed;
            public string[] failures;
            public int logEntries;
        }

        private static readonly List<string> Failures = new List<string>();
        private static int _passed;
        private static string _dir;

        public static void Run()
        {
            Failures.Clear();
            _passed = 0;

            _dir = Environment.GetEnvironmentVariable("ASSET_REPAIR_TEST_DIR");
            if (string.IsNullOrWhiteSpace(_dir))
            {
                _dir = @"D:\WorkBuddyprojects\Unity_project\testdata\phase3\readers";
            }

            if (!Directory.Exists(_dir))
            {
                throw new DirectoryNotFoundException("测试目录不存在：" + _dir);
            }

            var logging = new LoggingService();
            AssetInfoReaderRegistry registry = AssetInfoReaderRegistry.CreateDefault();
            IFilePicker picker = FilePickerFactory.Create();
            using (var service = new AssetImportService(logging, picker, registry))
            {
                var changedModules = new List<ModuleType>();
                service.ModuleListChanged += module => changedModules.Add(module);

                TestModel(service, logging);
                TestAudio(service, logging);
                TestImage(service, logging);
                TestSkybox(service, logging);

                Check(changedModules.Contains(ModuleType.Model3D), "Model3D 列表变更事件应被触发");
                Check(changedModules.Contains(ModuleType.Audio), "Audio 列表变更事件应被触发");
                Check(changedModules.Contains(ModuleType.Image), "Image 列表变更事件应被触发");
                Check(changedModules.Contains(ModuleType.Skybox), "Skybox 列表变更事件应被触发");
                Check(logging.Entries.Count > 0, "操作日志应记录导入/移除/清空过程");
                Check(registry.HasReader(ModuleType.Model3D) && registry.HasReader(ModuleType.Audio) &&
                      registry.HasReader(ModuleType.Image) && registry.HasReader(ModuleType.Skybox),
                    "默认注册表应包含四个模块读取器");
            }

            var summary = new TestSummary
            {
                passed = _passed,
                failed = Failures.Count,
                failures = Failures.ToArray(),
                logEntries = logging.Entries.Count
            };

            string outputPath = Environment.GetEnvironmentVariable("ASSET_REPAIR_TEST_OUT");
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                try
                {
                    string outputDirectory = Path.GetDirectoryName(outputPath);
                    if (!string.IsNullOrEmpty(outputDirectory))
                    {
                        Directory.CreateDirectory(outputDirectory);
                    }

                    File.WriteAllText(outputPath, JsonUtility.ToJson(summary, true));
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[ReaderSelfTest] 无法写入结果文件：" + ex.Message);
                }
            }

            Debug.Log($"[ReaderSelfTest] SUMMARY passed={_passed} failed={Failures.Count} logEntries={logging.Entries.Count}");
            foreach (string failure in Failures)
            {
                Debug.LogError("[ReaderSelfTest][FAIL] " + failure);
            }

            if (Failures.Count > 0)
            {
                throw new InvalidOperationException($"ReaderSelfTest 失败 {Failures.Count} 项。");
            }
        }

        // ------------------------------------------------------------------ 模型
        private static void TestModel(AssetImportService service, LoggingService logging)
        {
            AssetImportResult ok = service.ImportPath(ModuleType.Model3D, Fixture("model_sample.fbx"));
            Check(ok.Success, "3D: 导入 model_sample.fbx 应成功");
            Check(ok.Item != null && ok.Item.Status == AssetImportStatus.Ready, "3D: 状态应为 Ready");
            Check(ok.Item != null && ok.Item.Info is ModelAssetInfo, "3D: Info 应为 ModelAssetInfo");
            Check(ok.Item != null && ok.Item.FormatName == "FBX", "3D: 格式名应为 FBX");
            Check(ok.Item != null && ok.Item.FileSize == new FileInfo(Fixture("model_sample.fbx")).Length, "3D: 文件大小应与磁盘一致");
            Check(ok.Item != null && ok.Item.Extension == ".fbx" && ok.Item.FullPath == Fixture("model_sample.fbx"), "3D: 扩展名与完整路径应正确");
            Check(service.GetCount(ModuleType.Model3D) == 1, "3D: 成功导入后列表应为 1 条");

            // 路径大小写不同仍视为重复
            int logsBefore = logging.Entries.Count;
            AssetImportResult dup = service.ImportPath(ModuleType.Model3D, Fixture("MODEL_SAMPLE.FBX"));
            Check(!dup.Success && dup.ErrorCode == ImportErrorCode.Duplicate && dup.Item == null, "3D: 重复文件应返回 Duplicate 且不携带 Item");
            Check(HasLog(logging, logsBefore, LogResult.Warning, "已存在"), "3D: 重复导入应写入提示日志");
            Check(service.GetCount(ModuleType.Model3D) == 1, "3D: 重复导入不应新增记录");

            logsBefore = logging.Entries.Count;
            AssetImportResult empty = service.ImportPath(ModuleType.Model3D, Fixture("model_empty.fbx"));
            Check(!empty.Success && empty.ErrorCode == ImportErrorCode.EmptyFile && empty.Item == null, "3D: 0 字节文件应返回 EmptyFile");
            Check(HasLog(logging, logsBefore, LogResult.Error, "0 字节"), "3D: 空文件应写入失败日志");
            Check(service.GetCount(ModuleType.Model3D) == 1, "3D: 空文件不应新增记录");

            logsBefore = logging.Entries.Count;
            AssetImportResult unsupported = service.ImportPath(ModuleType.Model3D, Fixture("unsupported_note.txt"));
            Check(!unsupported.Success && unsupported.ErrorCode == ImportErrorCode.UnsupportedFormat, "3D: .txt 应返回 UnsupportedFormat");
            Check(HasLog(logging, logsBefore, LogResult.Error, "不支持的文件格式"), "3D: 不支持格式应写入失败日志");
            Check(service.GetCount(ModuleType.Model3D) == 1, "3D: 不支持格式不应新增记录");

            AssetImportResult directory = service.ImportPath(ModuleType.Model3D, _dir);
            Check(!directory.Success && directory.ErrorCode == ImportErrorCode.NotAFile, "3D: 目录路径应返回 NotAFile");
            Check(service.GetCount(ModuleType.Model3D) == 1, "3D: 目录路径不应新增记录");

            AssetImportResult missing = service.ImportPath(ModuleType.Model3D, Path.Combine(_dir, "not_exist_model.fbx"));
            Check(!missing.Success && missing.ErrorCode == ImportErrorCode.FileNotFound, "3D: 不存在文件应返回 FileNotFound");
            Check(service.GetCount(ModuleType.Model3D) == 1, "3D: 不存在文件不应新增记录");

            logsBefore = logging.Entries.Count;
            AssetItem removed = service.Remove(ModuleType.Model3D, ok.Item.Id);
            Check(removed != null && removed.Id == ok.Item.Id, "3D: 移除记录应返回被移除项");
            Check(service.GetCount(ModuleType.Model3D) == 0, "3D: 移除后列表应为 0 条");
            Check(File.Exists(Fixture("model_sample.fbx")), "3D: 移除记录不得删除磁盘文件");
            Check(HasLog(logging, logsBefore, LogResult.Info, "未删除磁盘文件"), "3D: 移除日志应说明未删除磁盘文件");
            Check(service.Remove(ModuleType.Model3D, ok.Item.Id) == null, "3D: 重复移除应返回 null");
            Check(service.Clear(ModuleType.Model3D) == 0 && service.GetCount(ModuleType.Model3D) == 0, "3D: 空列表清空应返回 0");
        }

        // ------------------------------------------------------------------ 音频
        private static void TestAudio(AssetImportService service, LoggingService logging)
        {
            CheckWavPcm16(service, "wav_pcm16_mono_44100.wav", 44100, 1, 16, 0.25d);
            CheckWavPcm8(service, "wav_pcm8_stereo_22050.wav", 22050, 2, 8, 4500d / 44100d);
            CheckWavPcm16(service, "wav_pcm24_stereo_48000.wav", 48000, 2, 24, 0.05d);
            CheckWavPcm16(service, "wav_float32_stereo_48000.wav", 48000, 2, 32, 0.1d);
            CheckWavPcm16(service, "wav_float64_mono_96000.wav", 96000, 1, 64, 0.02d);
            CheckWavPcm16(service, "wav_extensible_pcm16.wav", 44100, 2, 16, 0.1d);
            CheckWavPcm16(service, "wav_extensible_float32.wav", 48000, 2, 32, 0.05d);
            CheckWavPcm8(service, "wav_pcm8_odd_padded.wav", 8000, 1, 8, 21d / 8000d);
            CheckWavPcm8(service, "wav_pcm8_odd_nopad.wav", 8000, 1, 8, 21d / 8000d);

            // 异常 ByteRate：安全处理为 Partial，时长为 null，不伪造
            AssetImportResult zeroRate = service.ImportPath(ModuleType.Audio, Fixture("wav_byterate_zero.wav"));
            Check(zeroRate.Success && zeroRate.Item != null && zeroRate.Item.Status == AssetImportStatus.Partial,
                "WAV ByteRate=0 应以 Partial 状态成功导入");
            var zeroInfo = zeroRate.Item != null ? zeroRate.Item.Info as AudioAssetInfo : null;
            Check(zeroInfo != null && zeroInfo.MetadataParsed && zeroInfo.SampleRate == 44100 && zeroInfo.Channels == 1 &&
                  zeroInfo.BitsPerSample == 16 && zeroInfo.DurationSeconds == null,
                "WAV ByteRate=0：应保留基础参数、时长为 null");
            Check(zeroInfo != null && zeroInfo.MetadataNote.Contains("ByteRate"), "WAV ByteRate=0：应记录异常说明");

            AssetImportResult wrongRate = service.ImportPath(ModuleType.Audio, Fixture("wav_byterate_wrong.wav"));
            Check(wrongRate.Success && wrongRate.Item != null && wrongRate.Item.Status == AssetImportStatus.Partial &&
                  ((AudioAssetInfo)wrongRate.Item.Info).DurationSeconds == null,
                "WAV ByteRate 错误值应以 Partial 导入且时长为 null");

            // 其他音频格式：Partial + 基础信息，不伪造参数
            foreach (string fileName in new[] { "audio_dummy.mp3", "audio_dummy.ogg", "audio_dummy.flac" })
            {
                int before = logging.Entries.Count;
                AssetImportResult result = service.ImportPath(ModuleType.Audio, Fixture(fileName));
                Check(result.Success && result.Item != null && result.Item.Status == AssetImportStatus.Partial,
                    $"{fileName}: 应返回 Partial 成功");
                var info = result.Item != null ? result.Item.Info as AudioAssetInfo : null;
                Check(info != null && !info.MetadataParsed && info.SampleRate == null && info.Channels == null &&
                      info.BitsPerSample == null && info.DurationSeconds == null && !string.IsNullOrEmpty(info.MetadataNote),
                    $"{fileName}: 不应填充任何音频参数");
                Check(HasLog(logging, before, LogResult.Warning, "暂不支持解析"), $"{fileName}: 应写提示日志");
            }

            int countBeforeFailures = service.GetCount(ModuleType.Audio);
            Check(countBeforeFailures == 14, $"音频成功导入数应为 14，实际 {countBeforeFailures}");

            // 失败类 WAV（均不得入列表）
            CheckAudioFailure(service, logging, "wav_adpcm_unsupported.wav", ImportErrorCode.UnsupportedEncoding, "不支持的 WAV 编码");
            CheckAudioFailure(service, logging, "wav_extensible_bad_subformat.wav", ImportErrorCode.UnsupportedEncoding, "扩展子格式");
            CheckAudioFailure(service, logging, "wav_blockalign_wrong.wav", ImportErrorCode.InvalidFileHeader, "BlockAlign");
            CheckAudioFailure(service, logging, "wav_empty.wav", ImportErrorCode.EmptyFile, "0 字节");
            CheckAudioFailure(service, logging, "wav_truncated_tiny.wav", ImportErrorCode.InvalidFileHeader, null);
            CheckAudioFailure(service, logging, "wav_truncated_half.wav", ImportErrorCode.InvalidFileHeader, null);
            CheckAudioFailure(service, logging, "wav_data_overrun.wav", ImportErrorCode.InvalidFileHeader, null);
            CheckAudioFailure(service, logging, "wav_missing_fmt.wav", ImportErrorCode.InvalidFileHeader, "fmt");
            CheckAudioFailure(service, logging, "wav_missing_data.wav", ImportErrorCode.InvalidFileHeader, "data");
            CheckAudioFailure(service, logging, "wav_not_riff.wav", ImportErrorCode.InvalidFileHeader, "WAV");
            Check(service.GetCount(ModuleType.Audio) == countBeforeFailures, "音频失败用例不应改变列表数量");

            int logsBefore = logging.Entries.Count;
            int cleared = service.Clear(ModuleType.Audio);
            Check(cleared == countBeforeFailures && service.GetCount(ModuleType.Audio) == 0, "音频: 清空应移除全部记录");
            Check(HasLog(logging, logsBefore, LogResult.Info, "未删除任何磁盘文件"), "音频: 清空日志应说明未删除磁盘文件");
            foreach (string f in new[] { "wav_pcm16_mono_44100.wav", "wav_float32_stereo_48000.wav", "audio_dummy.mp3" })
            {
                Check(File.Exists(Fixture(f)), "音频: 清空不得删除磁盘文件 " + f);
            }
        }

        private static void CheckWavPcm16(AssetImportService service, string fileName, int sampleRate, int channels, int bits, double expectedDuration)
        {
            AssetImportResult r = service.ImportPath(ModuleType.Audio, Fixture(fileName));
            Check(r.Success && r.Item != null && r.Item.Status == AssetImportStatus.Ready, $"{fileName}: 应 Ready 成功导入");
            var info = r.Item != null ? r.Item.Info as AudioAssetInfo : null;
            Check(info != null && info.MetadataParsed && info.SampleRate == sampleRate && info.Channels == channels &&
                  info.BitsPerSample == bits, $"{fileName}: 采样率/声道/位深应为 {sampleRate}/{channels}/{bits}");
            Check(info != null && info.DurationSeconds.HasValue && Math.Abs(info.DurationSeconds.Value - expectedDuration) < 1e-4,
                $"{fileName}: 时长应约为 {expectedDuration:F6}s，实际 {info?.DurationSeconds}");
            Check(r.Item != null && r.Item.FileSize == new FileInfo(Fixture(fileName)).Length, $"{fileName}: 文件大小应一致");
        }

        private static void CheckWavPcm8(AssetImportService service, string fileName, int sampleRate, int channels, int bits, double expectedDuration)
        {
            AssetImportResult r = service.ImportPath(ModuleType.Audio, Fixture(fileName));
            Check(r.Success && r.Item != null && r.Item.Status == AssetImportStatus.Ready, $"{fileName}: 应 Ready 成功导入");
            var info = r.Item != null ? r.Item.Info as AudioAssetInfo : null;
            Check(info != null && info.MetadataParsed && info.SampleRate == sampleRate && info.Channels == channels &&
                  info.BitsPerSample == bits, $"{fileName}: 采样率/声道/位深应为 {sampleRate}/{channels}/{bits}");
            Check(info != null && info.DurationSeconds.HasValue && Math.Abs(info.DurationSeconds.Value - expectedDuration) < 1e-4,
                $"{fileName}: 时长应约为 {expectedDuration:F6}s，实际 {info?.DurationSeconds}");
        }

        private static void CheckAudioFailure(AssetImportService service, LoggingService logging, string fileName, ImportErrorCode expectedCode, string messageContains)
        {
            int before = service.GetCount(ModuleType.Audio);
            int logsBefore = logging.Entries.Count;
            AssetImportResult r = service.ImportPath(ModuleType.Audio, Fixture(fileName));
            Check(!r.Success && r.Item == null && r.ErrorCode == expectedCode,
                $"{fileName}: 应失败且 Item=null，错误码 {expectedCode}，实际 {r.ErrorCode}");
            Check(HasLog(logging, logsBefore, LogResult.Error, messageContains), $"{fileName}: 应写入失败日志");
            Check(service.GetCount(ModuleType.Audio) == before, $"{fileName}: 失败不应新增记录");
        }

        // ------------------------------------------------------------------ 图片
        private static void TestImage(AssetImportService service, LoggingService logging)
        {
            CheckImageOk(service, "img_png_640x360.png", "PNG", 640, 360);
            CheckImageOk(service, "img_jpg_progressive.jpg", "JPG", 800, 600);
            CheckImageOk(service, "img_bmp_320x200.bmp", "BMP", 320, 200);
            CheckImageOk(service, "img_bmp_topdown_48x30.bmp", "BMP", 48, 30);
            CheckImageOk(service, "img_bmp_core_20x10.bmp", "BMP", 20, 10);

            int count = service.GetCount(ModuleType.Image);
            Check(count == 5, $"图片成功导入数应为 5，实际 {count}");

            foreach (string fileName in new[]
                     {
                         "bad_sig.png", "png_truncated.png", "png_bad_ihdr.png", "bad_sig.jpg",
                         "jpg_truncated_segment.jpg", "jpg_no_sof.jpg", "bad_sig.bmp", "bmp_truncated.bmp"
                     })
            {
                int before = service.GetCount(ModuleType.Image);
                int logsBefore = logging.Entries.Count;
                AssetImportResult r = service.ImportPath(ModuleType.Image, Fixture(fileName));
                Check(!r.Success && r.Item == null && r.ErrorCode == ImportErrorCode.InvalidFileHeader,
                    $"{fileName}: 应返回 InvalidFileHeader，实际 {r.ErrorCode}");
                Check(HasLog(logging, logsBefore, LogResult.Error, null), $"{fileName}: 应写入失败日志");
                Check(service.GetCount(ModuleType.Image) == before, $"{fileName}: 失败不应新增记录");
            }

            AssetImportResult duplicate = service.ImportPath(ModuleType.Image, Fixture("img_png_640x360.png"));
            Check(!duplicate.Success && duplicate.ErrorCode == ImportErrorCode.Duplicate, "图片: 重复导入应返回 Duplicate");

            int cleared = service.Clear(ModuleType.Image);
            Check(cleared == 5 && service.GetCount(ModuleType.Image) == 0, "图片: 清空应移除 5 条记录");
            Check(File.Exists(Fixture("img_png_640x360.png")), "图片: 清空不得删除磁盘文件");
        }

        private static void CheckImageOk(AssetImportService service, string fileName, string expectedFormat, int width, int height)
        {
            AssetImportResult r = service.ImportPath(ModuleType.Image, Fixture(fileName));
            Check(r.Success && r.Item != null && r.Item.Status == AssetImportStatus.Ready, $"{fileName}: 应 Ready 成功导入");
            var info = r.Item != null ? r.Item.Info as ImageAssetInfo : null;
            Check(info != null && info.FormatName == expectedFormat && info.Width == width && info.Height == height,
                $"{fileName}: 应为 {expectedFormat} {width}x{height}，实际 {info?.FormatName} {info?.Width}x{info?.Height}");
            Check(r.Item != null && r.Item.FileSize == new FileInfo(Fixture(fileName)).Length, $"{fileName}: 文件大小应一致");
        }

        // ------------------------------------------------------------------ 天空盒
        private static void TestSkybox(AssetImportService service, LoggingService logging)
        {
            AssetImportResult ok = service.ImportPath(ModuleType.Skybox, Fixture("skybox_face_test.png"));
            Check(ok.Success && ok.Item != null && ok.Item.Status == AssetImportStatus.Ready, "天空盒: 应 Ready 成功导入");
            Check(ok.Item != null && ok.Item.Info is SkyboxAssetInfo && ok.Item.FormatName == "PNG", "天空盒: Info 应为 SkyboxAssetInfo/PNG");
            Check(ok.Item != null && ok.Item.FileSize == new FileInfo(Fixture("skybox_face_test.png")).Length, "天空盒: 文件大小应一致");
            Check(ok.Item != null && ok.Item.FullPath == Fixture("skybox_face_test.png"), "天空盒: 完整路径应正确");
            Check(service.GetCount(ModuleType.Skybox) == 1, "天空盒: 列表应为 1 条");

            int logsBefore = logging.Entries.Count;
            int cleared = service.Clear(ModuleType.Skybox);
            Check(cleared == 1 && service.GetCount(ModuleType.Skybox) == 0, "天空盒: 清空应移除 1 条记录");
            Check(HasLog(logging, logsBefore, LogResult.Info, "未删除任何磁盘文件"), "天空盒: 清空日志应说明未删除磁盘文件");
            Check(File.Exists(Fixture("skybox_face_test.png")), "天空盒: 清空不得删除磁盘文件");
        }

        // ------------------------------------------------------------------ 工具
        private static string Fixture(string fileName)
        {
            return Path.Combine(_dir, fileName);
        }

        private static bool HasLog(LoggingService logging, int fromIndex, LogResult expectedResult, string messageContains)
        {
            IReadOnlyList<LogEntry> entries = logging.Entries;
            for (int i = Math.Max(0, fromIndex); i < entries.Count; i++)
            {
                LogEntry entry = entries[i];
                if (entry.Result != expectedResult)
                {
                    continue;
                }

                if (string.IsNullOrEmpty(messageContains) || entry.Message.Contains(messageContains))
                {
                    return true;
                }
            }

            return false;
        }

        private static void Check(bool condition, string message)
        {
            if (condition)
            {
                _passed++;
            }
            else
            {
                Failures.Add(message);
                Debug.LogError("[ReaderSelfTest][FAIL] " + message);
            }
        }
    }
}
