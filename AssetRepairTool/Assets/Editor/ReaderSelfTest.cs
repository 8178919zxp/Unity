using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Import;
using AssetRepairTool.Logging;
using AssetRepairTool.Model;
using AssetRepairTool.Modules;
using AssetRepairTool.Platform;
using AssetRepairTool.Recheck;
using AssetRepairTool.Services;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.EditorTools
{
    /// <summary>
    /// 第三阶段自动化自测（仅在编辑器中运行，不进入运行时构建）：
    /// 默认使用仓库内 Tests/TestData/Phase3/Readers 下的真实夹具验证信息读取、失败不入列表、
    /// 去重、移除、清空、日志、格式目录、图片预览资格策略与对话框结果处理；
    /// 可通过 ASSET_REPAIR_TEST_DIR 显式指定其他夹具目录。
    /// 结果写入 Editor 日志，并可通过 ASSET_REPAIR_TEST_OUT 导出 JSON。
    /// </summary>
    public static partial class ReaderSelfTest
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
        private static string _wavBoundaryDir;

        public static void Run()
        {
            Failures.Clear();
            _passed = 0;

            _dir = ResolveTestDirectory();

            _wavBoundaryDir = Environment.GetEnvironmentVariable("ASSET_REPAIR_WAV_BOUNDARY_DIR");
            if (!string.IsNullOrWhiteSpace(_wavBoundaryDir))
            {
                try
                {
                    _wavBoundaryDir = Path.GetFullPath(_wavBoundaryDir.Trim());
                }
                catch (Exception ex)
                {
                    throw new DirectoryNotFoundException(
                        "ASSET_REPAIR_WAV_BOUNDARY_DIR 指定的目录路径无效：" + _wavBoundaryDir + "（" + ex.Message + "）。", ex);
                }
            }
            else
            {
                _wavBoundaryDir = Path.Combine(_dir, "wav-boundary");
            }

            EnsureTestDirectoryExists(_wavBoundaryDir, "WAV 边界测试目录");

            var logging = new LoggingService();
            AssetInfoReaderRegistry registry = AssetInfoReaderRegistry.CreateDefault();
            IFilePicker picker = FilePickerFactory.Create();
            using (var service = new AssetImportService(logging, picker, registry))
            {
                var changedModules = new List<ModuleType>();
                service.ModuleListChanged += module => changedModules.Add(module);

                TestModel(service, logging);
                TestAudio(service, logging);
                TestWavRiffBoundaries(service, logging);
                TestImage(service, logging);
                TestSkybox(service, logging);
                TestPreviewPolicy(service, logging);
                TestFormatsAndBatch(service, logging);
                TestPickerIntegration(logging);
                TestFileAccessAndReaderExceptions(logging);
                TestFileRecheck();
                TestTaskGateAndSnapshots(logging);
                TestModelDomain();
                TestObjModelCodec();
                TestObjModelCodecWrite();
                TestObjSemanticInspect();
                TestModelInspectionService();
                TestModelInspectionPresenter();
                TestObjRepairRules();
                TestObjRepairRuleEdgeCases();
                TestModelRepairRuleRegistry();
                TestModelRepairService();
                TestModelRepairPresenter();
                TestModelRepairFlow();
                TestModelPageRepairUiWiring();
                TestObjMtlReader();
                TestObjWriteTransaction();
                TestS3Batch1ServiceMtlVerification();
                TestS3Batch1SnapshotAndSourceProtection();
                TestS3Batch1TextureRejectionAndPathSafety();
                TestS3Batch1CleanupIdentity();
                TestS3Batch1ResultPresentation();
                TestS3Batch2ObjFidelity();
                TestS3Batch2SourceMtlFidelity();
                TestS3Batch2DocumentCompare();
                TestS3Batch2ReportTotalsAndWhitelist();
                TestS3Batch3RepeatedSelection();
                TestS3Batch3RepeatedSelectionController();
                TestS3Batch4ParserDiagnostics();
                TestS3Batch4GeometryIndexDefense();
                TestImageModule();
                TestAudioModule();
               TestSkyboxModule();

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

        private const string DefaultTestDirectoryRelativePath = "Tests/TestData/Phase3/Readers";

        /// <summary>
        /// 解析测试夹具目录：优先使用显式环境变量 ASSET_REPAIR_TEST_DIR；
        /// 未设置时使用仓库内默认目录 Tests/TestData/Phase3/Readers（相对于项目根目录，而非个人绝对路径）。
        /// 目录缺失时抛出带明确原因与查找位置的异常，绝不静默跳过测试或误报通过。
        /// </summary>
        private static string ResolveTestDirectory()
        {
            string configured = Environment.GetEnvironmentVariable("ASSET_REPAIR_TEST_DIR");
            string resolved;
            string source;
            if (!string.IsNullOrWhiteSpace(configured))
            {
                source = "ASSET_REPAIR_TEST_DIR";
                try
                {
                    resolved = Path.GetFullPath(configured.Trim());
                }
                catch (Exception ex)
                {
                    throw new DirectoryNotFoundException(
                        "ASSET_REPAIR_TEST_DIR 指定的测试目录路径无效：" + configured + "（" + ex.Message + "）。", ex);
                }

                if (!Directory.Exists(resolved))
                {
                    throw new DirectoryNotFoundException(
                        "ASSET_REPAIR_TEST_DIR 指定的测试目录不存在：" + resolved +
                        "。请检查环境变量，或取消设置以使用仓库内默认目录 " + DefaultTestDirectoryRelativePath + "。");
                }
            }
            else
            {
                source = "仓库内默认测试目录";
                string projectRoot;
                try
                {
                    projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                }
                catch (Exception ex)
                {
                    throw new DirectoryNotFoundException("无法解析 Unity 项目根目录（Application.dataPath=" + Application.dataPath + "）：" + ex.Message, ex);
                }

                resolved = Path.GetFullPath(Path.Combine(projectRoot, "Tests", "TestData", "Phase3", "Readers"));
                if (!Directory.Exists(resolved))
                {
                    throw new DirectoryNotFoundException(
                        "仓库内默认测试资源目录不存在：" + resolved +
                        "。请确认仓库中的 " + DefaultTestDirectoryRelativePath + " 已完整检出，或通过 ASSET_REPAIR_TEST_DIR 指定测试夹具目录。");
                }
            }

            EnsureRequiredTestLayout(resolved, source);
            return resolved;
        }

        private static void EnsureRequiredTestLayout(string root, string source)
        {
            string[] requiredDirectories = { "obj", "obj-inspect", "repair", "fidelity", "wav-boundary" };
            var missing = new List<string>();
            for (int i = 0; i < requiredDirectories.Length; i++)
            {
                string candidate = Path.Combine(root, requiredDirectories[i]);
                if (!Directory.Exists(candidate))
                {
                    missing.Add(requiredDirectories[i]);
                }
            }

            if (missing.Count > 0)
            {
                throw new DirectoryNotFoundException(
                    source + " 指向的测试资源目录不完整：" + root + "，缺少子目录：" + string.Join("、", missing.ToArray()) +
                    "。请重新检出完整测试资源，或检查 ASSET_REPAIR_TEST_DIR 是否指向正确的夹具根目录。");
            }
        }

        private static void EnsureTestDirectoryExists(string directory, string label)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                throw new DirectoryNotFoundException(
                    label + "不存在：" + (string.IsNullOrWhiteSpace(directory) ? "（路径为空）" : directory) +
                    "。请检查测试资源完整性或对应的目录环境变量。");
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

        // ------------------------------------------------------------------ WAV RIFF 边界（第四阶段准备）
        private static void TestWavRiffBoundaries(AssetImportService service, LoggingService logging)
        {
            // 合法文件 + RIFF 外尾随垃圾/伪造巨大 chunk 头：不得影响有效解析
            CheckWavBoundaryOk(service, "wav_valid_trailing_garbage_outside_riff.wav", 44100, 1, 16, 0.1d);
            // 末尾奇数 data 块缺补齐字节（RIFF 正好结束于数据末尾）+ RIFF 外垃圾：保持原有容忍行为
            CheckWavBoundaryOk(service, "wav_odd_nopad_trailing_outside_riff.wav", 8000, 1, 8, 21d / 8000d);
            // 末尾奇数 data 块含补齐字节 + RIFF 外垃圾
            CheckWavBoundaryOk(service, "wav_odd_padded_trailing_outside_riff.wav", 8000, 1, 8, 21d / 8000d);
            // RIFF 内 data 之后含正常 LIST/INFO 块
            CheckWavBoundaryOk(service, "wav_valid_list_after_data.wav", 44100, 1, 16, 0.1d);

            // 畸形文件：任何越过 RIFF 声明边界的块/头都必须被拒绝，且不进入列表
            CheckWavBoundaryFail(service, logging, "wav_data_crosses_riff_end.wav", "RIFF");
            CheckWavBoundaryFail(service, logging, "wav_data_outside_riff.wav", "data");
            CheckWavBoundaryFail(service, logging, "wav_partial_chunk_header_at_riff_end.wav", "chunk");
            CheckWavBoundaryFail(service, logging, "wav_riff_size_too_small.wav", "RIFF");

            Check(service.GetCount(ModuleType.Audio) == 0, "WavBoundary: 用例结束后音频列表应为 0 条");
        }

        private static void CheckWavBoundaryOk(
            AssetImportService service, string fileName, int sampleRate, int channels, int bits, double expectedDuration)
        {
            AssetImportResult r = service.ImportPath(ModuleType.Audio, WavBoundaryFixture(fileName));
            Check(r.Success && r.Item != null && r.Item.Status == AssetImportStatus.Ready,
                $"{fileName}: RIFF 边界合法样例应 Ready 导入，实际 {r.ErrorCode} / {r.Message}");
            var info = r.Item != null ? r.Item.Info as AudioAssetInfo : null;
            Check(info != null && info.MetadataParsed && info.SampleRate == sampleRate && info.Channels == channels &&
                  info.BitsPerSample == bits && info.DurationSeconds.HasValue &&
                  Math.Abs(info.DurationSeconds.Value - expectedDuration) < 1e-4,
                $"{fileName}: 参数/时长应与预期一致（{sampleRate}/{channels}/{bits}/{expectedDuration:F6}s）");

            if (r.Item != null)
            {
                AssetItem removed = service.Remove(ModuleType.Audio, r.Item.Id);
                Check(removed != null && removed.Id == r.Item.Id, $"{fileName}: 用例后应能移除列表记录");
            }
        }

        private static void CheckWavBoundaryFail(
            AssetImportService service, LoggingService logging, string fileName, string messageContains)
        {
            Check(service.GetCount(ModuleType.Audio) == 0, $"{fileName}: 失败用例开始前音频列表应为空");
            int logsBefore = logging.Entries.Count;
            AssetImportResult r = service.ImportPath(ModuleType.Audio, WavBoundaryFixture(fileName));
            Check(!r.Success && r.Item == null && r.ErrorCode == ImportErrorCode.InvalidFileHeader,
                $"{fileName}: 越界/畸形 RIFF 用例应返回 InvalidFileHeader 且不携带 Item，实际 {r.ErrorCode}");
            Check(r.Message.Contains("RIFF") || r.Message.Contains(messageContains),
                $"{fileName}: 错误信息应能说明边界问题，实际：{r.Message}");
            Check(HasLog(logging, logsBefore, LogResult.Error, messageContains),
                $"{fileName}: 应写入包含「{messageContains}」的失败日志");
            Check(service.GetCount(ModuleType.Audio) == 0, $"{fileName}: 失败不应新增列表记录");
        }

        private static string WavBoundaryFixture(string fileName)
        {
            return Path.Combine(_wavBoundaryDir, fileName);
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

        // ------------------------------------------------------------------ 图片预览资格（不访问磁盘）
        private static void TestPreviewPolicy(AssetImportService service, LoggingService logging)
        {
            // 允许预览：合法 PNG / JPG
            AssetImportResult png = service.ImportPath(ModuleType.Image, Fixture("img_png_640x360.png"));
            ImagePreviewDecision pngDecision = ImagePreviewLoader.Evaluate(png.Item);
            Check(png.Success && pngDecision.CanPreview, "Preview: 640x360 PNG 应允许预览");

            AssetImportResult jpg = service.ImportPath(ModuleType.Image, Fixture("img_jpg_progressive.jpg"));
            ImagePreviewDecision jpgDecision = ImagePreviewLoader.Evaluate(jpg.Item);
            Check(jpg.Success && jpgDecision.CanPreview, "Preview: 800x600 JPG 应允许预览");

            // 头部合法但完整像素无法解码的 PNG：资格判断只依赖头部信息，应允许尝试预览；
            // 实际解码失败不影响导入，由界面预览区和 Player 日志验证。
            AssetImportResult headerOnly = service.ImportPath(ModuleType.Image, Fixture("img_png_header_only_100x80.png"));
            Check(headerOnly.Success && ImagePreviewLoader.Evaluate(headerOnly.Item).CanPreview,
                "Preview: 100x80 头部合法 PNG 应允许尝试预览（解码失败不影响导入）");

            // BMP：允许导入但不提供预览
            AssetImportResult bmp = service.ImportPath(ModuleType.Image, Fixture("img_bmp_320x200.bmp"));
            ImagePreviewDecision bmpDecision = ImagePreviewLoader.Evaluate(bmp.Item);
            Check(bmp.Success && !bmpDecision.CanPreview && bmpDecision.Title == "暂不提供预览" &&
                  bmpDecision.Description.Contains("BMP"),
                "Preview: BMP 应跳过预览并明确提示格式限制");

            // 像素总数超限：3000x3000 = 900 万 > 800 万
            AssetImportResult bigPixels = service.ImportPath(ModuleType.Image, Fixture("img_png_3000x3000.png"));
            ImagePreviewDecision pixelDecision = ImagePreviewLoader.Evaluate(bigPixels.Item);
            Check(bigPixels.Success && bigPixels.Item.Info is ImageAssetInfo pixelInfo &&
                  pixelInfo.Width == 3000 && pixelInfo.Height == 3000 && pixelInfo.PixelCount == 9_000_000L,
                "Preview: 3000x3000 图片应成功导入且像素数为 9,000,000");
            Check(!pixelDecision.CanPreview && pixelDecision.Title == "已跳过预览" &&
                  pixelDecision.Description.Contains("800 万") && pixelDecision.Description.Contains("9,000,000"),
                "Preview: 超过 800 万像素应跳过预览并给出明确提示");

            // 文件大小超限：随机噪声 PNG 约 9.7 MB > 8 MB，但像素 324 万未超限
            AssetImportResult bigFile = service.ImportPath(ModuleType.Image, Fixture("img_png_noise_1800.png"));
            ImagePreviewDecision sizeDecision = ImagePreviewLoader.Evaluate(bigFile.Item);
            Check(bigFile.Success && bigFile.Item.Info is ImageAssetInfo noiseInfo &&
                  noiseInfo.Width == 1800 && noiseInfo.Height == 1800 && noiseInfo.PixelCount == 3_240_000L,
                "Preview: 1800x1800 噪声 PNG 应成功导入且像素数未超限");
            Check(bigFile.Item.FileSize > ImagePreviewLoader.MaxFileSizeBytes,
                $"Preview: 噪声 PNG 文件应大于 8 MB，实际 {bigFile.Item.FileSize} 字节");
            Check(!sizeDecision.CanPreview && sizeDecision.Title == "已跳过预览" &&
                  sizeDecision.Description.Contains("8 MB"),
                "Preview: 超过 8 MB 应跳过预览并给出明确提示");

            // 空选中：返回占位说明
            ImagePreviewDecision emptyDecision = ImagePreviewLoader.Evaluate(null);
            Check(!emptyDecision.CanPreview && emptyDecision.Title == "图片预览占位区域",
                "Preview: null 选中项应返回默认占位说明");

            // 加载器在“不预览”路径下不得创建纹理（这些调用可在批处理编辑器中安全执行）
            var loader = new ImagePreviewLoader();
            ImagePreviewLoadResult bmpLoad = loader.Load(bmp.Item);
            Check(!bmpLoad.HasTexture && bmpLoad.Texture == null && bmpLoad.Title == "暂不提供预览",
                "Preview Loader: BMP 应返回占位且不创建纹理");
            ImagePreviewLoadResult pixelLoad = loader.Load(bigPixels.Item);
            Check(!pixelLoad.HasTexture && pixelLoad.Texture == null && pixelLoad.Title == "已跳过预览",
                "Preview Loader: 超像素应返回占位且不创建纹理");
            ImagePreviewLoadResult sizeLoad = loader.Load(bigFile.Item);
            Check(!sizeLoad.HasTexture && sizeLoad.Texture == null && sizeLoad.Title == "已跳过预览",
                "Preview Loader: 超大文件应返回占位且不创建纹理");
            ImagePreviewLoadResult nullLoad = loader.Load(null);
            Check(!nullLoad.HasTexture && nullLoad.Texture == null && nullLoad.Title == "图片预览占位区域",
                "Preview Loader: null 应返回占位且不创建纹理");
            Check(loader.CurrentTexture == null && loader.LoadSuccessCount == 0 && loader.ReleaseCount == 0,
                "Preview Loader: 未加载纹理时应保持空状态且无释放计数");
            Check(ImagePreviewLoader.MaxFileSizeBytes == 8L * 1024 * 1024 && ImagePreviewLoader.MaxPixelCount == 8_000_000L,
                "Preview: 限额常量应为 8 MB / 800 万像素");

            int logsBefore = logging.Entries.Count;
            int cleared = service.Clear(ModuleType.Image);
            Check(cleared == 6 && service.GetCount(ModuleType.Image) == 0, "Preview: 清理后图片列表应为 0 条");
            Check(HasLog(logging, logsBefore, LogResult.Info, "未删除任何磁盘文件"), "Preview: 清空日志应说明未删除磁盘文件");
        }

        // ------------------------------------------------------------------ 格式目录与批量导入
        private static void TestFormatsAndBatch(AssetImportService service, LoggingService logging)
        {
            Check(AssetFormatCatalog.NormalizeExtension("PNG") == ".png" &&
                  AssetFormatCatalog.NormalizeExtension(".JpEg") == ".jpeg" &&
                  AssetFormatCatalog.NormalizeExtension(null) == string.Empty,
                "Format: 扩展名规范化应正确处理大小写与空值");

            Check(AssetFormatCatalog.TryGetFormat(ModuleType.Model3D, "FBX", out AssetFormatInfo fbx) && fbx.DisplayName == "FBX" &&
                  fbx.Pattern == "*.fbx",
                "Format: 3D 模型应识别 FBX 且通配符为 *.fbx");
            Check(AssetFormatCatalog.TryGetFormat(ModuleType.Audio, ".WAV", out AssetFormatInfo wav) && wav.DisplayName == "WAV",
                "Format: 音频应识别 .WAV");
            Check(AssetFormatCatalog.TryGetFormat(ModuleType.Image, ".jpg", out AssetFormatInfo jpg) && jpg.DisplayName == "JPG" &&
                  AssetFormatCatalog.TryGetFormat(ModuleType.Image, "jpeg", out AssetFormatInfo jpeg) && jpeg.DisplayName == "JPG",
                "Format: 图片应识别 .jpg / .jpeg 且显示名均为 JPG");
            Check(AssetFormatCatalog.TryGetFormat(ModuleType.Skybox, ".bmp", out AssetFormatInfo skyBmp) && skyBmp.DisplayName == "BMP",
                "Format: 天空盒应识别 .bmp");

            Check(!AssetFormatCatalog.TryGetFormat(ModuleType.Model3D, ".txt", out _) &&
                  !AssetFormatCatalog.TryGetFormat(ModuleType.Audio, ".fbx", out _) &&
                  !AssetFormatCatalog.TryGetFormat(ModuleType.Image, ".gif", out _) &&
                  !AssetFormatCatalog.TryGetFormat(ModuleType.Skybox, ".tga", out _),
                "Format: 未支持扩展名不应被识别");

            IReadOnlyList<FileFilter> filters = AssetFormatCatalog.BuildFileFilters(ModuleType.Image, includeAllFiles: true);
            Check(filters.Count == 2 && filters[0].Description.Contains("*.png") && filters[0].Description.Contains("*.bmp") &&
                  filters[1].Patterns.Count == 1 && filters[1].Patterns[0] == "*.*",
                "Format: 图片模块对话框过滤器应包含支持格式与所有文件");

            IReadOnlyList<AssetImportResult> batch = service.ImportPaths(ModuleType.Model3D, new[]
            {
                Fixture("model_sample.obj"),
                Fixture("not_exist_batch.fbx"),
                Fixture("model_sample.obj"),
                Fixture("unsupported_note.txt")
            });
            Check(batch.Count == 4, "Batch: 应返回 4 条逐文件结果");
            Check(batch[0].Success && batch[0].Item != null && batch[0].Item.FileName == "model_sample.obj" &&
                  batch[0].Item.Info is ModelAssetInfo,
                "Batch: 第 1 个合法文件应成功导入");
            Check(!batch[1].Success && batch[1].ErrorCode == ImportErrorCode.FileNotFound && batch[1].Item == null,
                "Batch: 第 2 个不存在文件应失败且不携带 Item");
            Check(!batch[2].Success && batch[2].ErrorCode == ImportErrorCode.Duplicate && batch[2].Item == null,
                "Batch: 第 3 个同批次重复文件应返回 Duplicate");
            Check(!batch[3].Success && batch[3].ErrorCode == ImportErrorCode.UnsupportedFormat && batch[3].Item == null,
                "Batch: 第 4 个不支持格式应返回 UnsupportedFormat");
            Check(service.GetCount(ModuleType.Model3D) == 1, "Batch: 仅合法文件进入列表，列表应为 1 条");
            service.Clear(ModuleType.Model3D);

            // 同一文件允许分别导入不同模块的列表（去重仅在当前模块内生效）
            AssetImportResult imageSame = service.ImportPath(ModuleType.Image, Fixture("skybox_face_test.png"));
            AssetImportResult skyboxSame = service.ImportPath(ModuleType.Skybox, Fixture("skybox_face_test.png"));
            Check(imageSame.Success && skyboxSame.Success, "CrossModule: 同一图片应允许分别导入图片与天空盒列表");
            Check(service.GetCount(ModuleType.Image) == 1 && service.GetCount(ModuleType.Skybox) == 1,
                "CrossModule: 两个模块列表应各自持有 1 条记录");
            service.Clear(ModuleType.Image);
            service.Clear(ModuleType.Skybox);
            Check(service.GetCount(ModuleType.Image) == 0 && service.GetCount(ModuleType.Skybox) == 0,
                "CrossModule: 清理后两个模块列表均应为空");
        }

        // ------------------------------------------------------------------ 文件选择器结果接入（使用桩实现，真实对话框已在第一步验证）
        private static void TestPickerIntegration(LoggingService logging)
        {
            AssetInfoReaderRegistry registry = AssetInfoReaderRegistry.CreateDefault();

            // 用户取消：属于正常信息，不改变列表
            FilePickerRequest captured = null;
            using (var service = new AssetImportService(
                       logging,
                       new StubFilePicker(request =>
                       {
                           captured = request;
                           return FilePickResult.Cancelled();
                       }),
                       registry))
            {
                int logsBefore = logging.Entries.Count;
                IReadOnlyList<AssetImportResult> results = service.ImportFromPicker(ModuleType.Model3D);
                Check(results.Count == 1 && !results[0].Success && results[0].ErrorCode == ImportErrorCode.Cancelled &&
                      results[0].Item == null,
                    "PickerStub: 取消应返回 Cancelled 且不携带 Item");
                Check(captured != null && captured.Title == "选择 3D 模型文件" && captured.AllowMultiple &&
                      captured.Filters.Count == 2,
                    "PickerStub: 请求应包含模块标题、多选与两个过滤器");
                Check(captured != null && captured.Filters[0].Patterns.Count > 0 && captured.Filters[0].Patterns[0] == "*.fbx" &&
                      captured.Filters[1].Patterns.Count == 1 && captured.Filters[1].Patterns[0] == "*.*",
                    "PickerStub: 过滤器应包含模块格式与所有文件");
                Check(service.GetCount(ModuleType.Model3D) == 0, "PickerStub: 取消不应改变列表");
                Check(HasLog(logging, logsBefore, LogResult.Info, "已取消导入"), "PickerStub: 取消应写入提示日志");
            }

            // 平台不支持
            using (var service = new AssetImportService(
                       logging,
                       new StubFilePicker(_ => FilePickResult.Unavailable("当前平台不支持本地文件对话框")),
                       registry))
            {
                int logsBefore = logging.Entries.Count;
                IReadOnlyList<AssetImportResult> results = service.ImportFromPicker(ModuleType.Audio);
                Check(results.Count == 1 && !results[0].Success && results[0].ErrorCode == ImportErrorCode.PickerUnavailable &&
                      results[0].Item == null,
                    "PickerStub: 不支持平台应返回 PickerUnavailable");
                Check(HasLog(logging, logsBefore, LogResult.Error, "当前平台不支持本地文件对话框"),
                    "PickerStub: 不支持平台应写入失败日志");
            }

            // 对话框失败（带 HRESULT）
            const int failedHr = unchecked((int)0x80004005);
            using (var service = new AssetImportService(
                       logging,
                       new StubFilePicker(_ => FilePickResult.Failed("对话框返回失败", failedHr)),
                       registry))
            {
                int logsBefore = logging.Entries.Count;
                IReadOnlyList<AssetImportResult> results = service.ImportFromPicker(ModuleType.Image);
                Check(results.Count == 1 && !results[0].Success && results[0].ErrorCode == ImportErrorCode.PickerFailed &&
                      results[0].HResult == failedHr && results[0].Item == null,
                    "PickerStub: 对话框失败应返回 PickerFailed 并保留 HRESULT");
                Check(HasLog(logging, logsBefore, LogResult.Error, "对话框返回失败"), "PickerStub: 对话框失败应写入失败日志");
            }

            // 选择器抛出异常：服务应兜底为失败结果，不能让异常冒出
            using (var service = new AssetImportService(
                       logging,
                       new StubFilePicker(_ => throw new InvalidOperationException("stub boom")),
                       registry))
            {
                int logsBefore = logging.Entries.Count;
                IReadOnlyList<AssetImportResult> results = service.ImportFromPicker(ModuleType.Model3D);
                Check(results.Count == 1 && !results[0].Success && results[0].ErrorCode == ImportErrorCode.PickerFailed &&
                      results[0].Item == null,
                    "PickerStub: 选择器异常应兜底为 PickerFailed 且不向外抛出");
                Check(HasLog(logging, logsBefore, LogResult.Error, "stub boom"), "PickerStub: 选择器异常应写入失败日志");
            }

            // 成功选择一组混合路径：逐个独立处理，合法的进入列表，失败的单独返回
            using (var service = new AssetImportService(
                       logging,
                       new StubFilePicker(_ => FilePickResult.Success(new[]
                       {
                           Fixture("model_sample.obj"),
                           Fixture("not_exist_picker.fbx"),
                           Fixture("unsupported_note.txt")
                       })),
                       registry))
            {
                IReadOnlyList<AssetImportResult> results = service.ImportFromPicker(ModuleType.Model3D);
                Check(results.Count == 3, "PickerStub: 批量结果应与选择数量一致");
                Check(results[0].Success && results[0].Item != null && results[0].Item.FileName == "model_sample.obj",
                    "PickerStub: 批量中合法文件应成功导入");
                Check(!results[1].Success && results[1].ErrorCode == ImportErrorCode.FileNotFound && results[1].Item == null,
                    "PickerStub: 批量中不存在文件应单独失败");
                Check(!results[2].Success && results[2].ErrorCode == ImportErrorCode.UnsupportedFormat && results[2].Item == null,
                    "PickerStub: 批量中不支持格式应单独失败");
                Check(service.GetCount(ModuleType.Model3D) == 1, "PickerStub: 仅合法文件进入列表");
                Check(service.Clear(ModuleType.Model3D) == 1, "PickerStub: 测试结束清理 1 条记录");
            }
        }

        // ------------------------------------------------------------------ 文件占用与读取器异常
        private static void TestFileAccessAndReaderExceptions(LoggingService logging)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "asset-repair-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string lockedModel = Path.Combine(tempDir, "locked_model.fbx");
                string lockedSkybox = Path.Combine(tempDir, "locked_skybox.png");
                File.WriteAllBytes(lockedModel, new byte[64]);
                File.WriteAllBytes(lockedSkybox, new byte[64]);

                AssetInfoReaderRegistry registry = AssetInfoReaderRegistry.CreateDefault();
                using (var holdModel = new FileStream(lockedModel, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var holdSkybox = new FileStream(lockedSkybox, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var service = new AssetImportService(
                           logging,
                           new StubFilePicker(_ => FilePickResult.Cancelled()),
                           registry))
                {
                    // 读取器层：文件被独占锁定时，只读打开应失败并返回 Unreadable。
                    AssetInfoReadResult modelRead = new ModelInfoReader().Read(
                        ModuleType.Model3D, lockedModel, new AssetFormatInfo(".fbx", "FBX"));
                    Check(!modelRead.Success && modelRead.ErrorCode == ImportErrorCode.Unreadable && modelRead.Info == null,
                        "FileAccess: 被独占占用的模型文件应由读取器返回 Unreadable");

                    AssetInfoReadResult skyRead = new SkyboxInfoReader().Read(
                        ModuleType.Skybox, lockedSkybox, new AssetFormatInfo(".png", "PNG"));
                    Check(!skyRead.Success && skyRead.ErrorCode == ImportErrorCode.Unreadable && skyRead.Info == null,
                        "FileAccess: 被独占占用的天空盒文件应由读取器返回 Unreadable");

                    // 服务层：无论占用错误来自元数据阶段还是读取器阶段，都必须失败、写日志且不进入列表。
                    int logsBefore = logging.Entries.Count;
                    AssetImportResult modelImport = service.ImportPath(ModuleType.Model3D, lockedModel);
                    Check(!modelImport.Success && modelImport.Item == null &&
                          modelImport.ErrorCode == ImportErrorCode.Unreadable,
                        $"FileAccess: 被占用模型文件应返回 Unreadable，实际 {modelImport.ErrorCode}");
                    Check(service.GetCount(ModuleType.Model3D) == 0, "FileAccess: 被占用模型文件不应进入列表");

                    AssetImportResult skyImport = service.ImportPath(ModuleType.Skybox, lockedSkybox);
                    Check(!skyImport.Success && skyImport.Item == null &&
                          skyImport.ErrorCode == ImportErrorCode.Unreadable &&
                          service.GetCount(ModuleType.Skybox) == 0,
                        "FileAccess: 被占用天空盒文件应返回 Unreadable 且不进入列表");
                    Check(HasLog(logging, logsBefore, LogResult.Error, null), "FileAccess: 被占用文件应写入失败日志");
                }
            }
            finally
            {
                try
                {
                    Directory.Delete(tempDir, true);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[ReaderSelfTest] 临时目录清理失败：" + ex.Message);
                }
            }

            // 读取器抛出未知异常：服务应返回 UnexpectedError（不再误报为文件头错误），不污染列表。
            var throwingRegistry = new AssetInfoReaderRegistry();
            throwingRegistry.Register(ModuleType.Model3D, new ThrowingReader());
            using (var service = new AssetImportService(
                       logging,
                       new StubFilePicker(_ => FilePickResult.Cancelled()),
                       throwingRegistry))
            {
                int logsBefore = logging.Entries.Count;
                AssetImportResult result = service.ImportPath(ModuleType.Model3D, Fixture("model_sample.fbx"));
                Check(!result.Success && result.Item == null && result.ErrorCode == ImportErrorCode.UnexpectedError,
                    $"ReaderException: 应返回 UnexpectedError 且不携带 Item，实际 {result.ErrorCode}");
                Check(service.GetCount(ModuleType.Model3D) == 0, "ReaderException: 失败不应留下任何列表记录");
                Check(HasLog(logging, logsBefore, LogResult.Error, "读取文件信息时发生异常"),
                    "ReaderException: 应写入包含异常类型的失败日志");
            }
        }

        // ------------------------------------------------------------------ 文件状态复检（第四阶段准备，独立组件不改导入流程）
        private static void TestFileRecheck()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "asset-repair-recheck-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                IFileRecheckService recheck = new AssetFileRecheckService();
                string file = Path.Combine(tempDir, "sample.fbx");
                byte[] original = { 1, 2, 3, 4, 5, 6, 7, 8 };
                File.WriteAllBytes(file, original);
                DateTime baseTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(file, baseTime);

                Check(AssetFileSnapshots.TryCapture(file, false, out AssetFileSnapshot snap, out string captureError),
                    "Recheck: 正常文件应能捕获快照，错误：" + captureError);
                Check(snap != null && snap.FileSize == 8 && snap.Extension == ".fbx" && snap.FileName == "sample.fbx" &&
                      !snap.HasContentHash && snap.HasLastWriteTime && Math.Abs((snap.LastWriteTimeUtc - baseTime).TotalSeconds) < 2,
                    "Recheck: 快照字段应与文件一致（不含内容指纹）");

                FileRecheckResult okNoHash = recheck.Recheck(snap);
                Check(okNoHash.IsValid && okNoHash.Status == FileRecheckStatus.Ok &&
                      !okNoHash.ContentHashVerified && !okNoHash.TimestampChanged && okNoHash.Message.Contains("文件状态正常"),
                    "Recheck: 未变文件（无指纹快照）应返回 Ok 且注明未验证内容指纹");

                Check(AssetFileSnapshots.TryCapture(file, true, out AssetFileSnapshot hashSnap, out captureError),
                    "Recheck: 正常文件应能捕获带 SHA-256 的快照，错误：" + captureError);
                Check(hashSnap != null && hashSnap.HasContentHash && hashSnap.ContentSha256.Length == 64,
                    "Recheck: SHA-256 内容指纹应为 64 位十六进制字符串");

                FileRecheckResult okHash = recheck.Recheck(hashSnap);
                Check(okHash.IsValid && okHash.ContentHashVerified && !okHash.TimestampChanged,
                    "Recheck: 未变文件（带指纹快照）应返回 Ok 且 ContentHashVerified=true");

                // 同扩展名迁移路径：通过 currentPath 重载检查，可复用同一快照
                string relocated = Path.Combine(tempDir, "relocated.fbx");
                File.WriteAllBytes(relocated, original);
                File.SetLastWriteTimeUtc(relocated, hashSnap.LastWriteTimeUtc);
                FileRecheckResult relocatedResult = recheck.Recheck(relocated, hashSnap);
                Check(relocatedResult.IsValid && relocatedResult.PathUsed == Path.GetFullPath(relocated),
                    "Recheck: 同扩展名新路径应可复用快照并通过复检");

                // 扩展名变化
                string otherExtension = Path.Combine(tempDir, "other.png");
                File.WriteAllBytes(otherExtension, new byte[8]);
                FileRecheckResult extResult = recheck.Recheck(otherExtension, hashSnap);
                Check(extResult.Status == FileRecheckStatus.ExtensionChanged && !extResult.IsValid &&
                      extResult.Message.Contains(".fbx") && extResult.Message.Contains(".png"),
                    "Recheck: 当前路径扩展名与快照不一致应返回 ExtensionChanged");

                // 非法路径与非法快照
                FileRecheckResult badPath = recheck.Recheck("bad\0path.fbx", hashSnap);
                Check(badPath.Status == FileRecheckStatus.InvalidPath && !badPath.IsValid,
                    "Recheck: 非法路径应返回 InvalidPath");
                FileRecheckResult badSnapshot = recheck.Recheck(new AssetFileSnapshot(string.Empty, string.Empty, string.Empty, -1, default));
                Check(badSnapshot.Status == FileRecheckStatus.InvalidSnapshot && !badSnapshot.IsValid,
                    "Recheck: 空/负大小快照应返回 InvalidSnapshot");

                // 路径变成目录
                string folderWithImageExtension = Path.Combine(tempDir, "folder.png");
                Directory.CreateDirectory(folderWithImageExtension);
                var folderSnapshot = new AssetFileSnapshot(folderWithImageExtension, "folder.png", ".png", 8, baseTime);
                FileRecheckResult folderResult = recheck.Recheck(folderSnapshot);
                Check(folderResult.Status == FileRecheckStatus.NotAFile && !folderResult.IsValid && folderResult.Message.Contains("目录"),
                    "Recheck: 原路径变为目录应返回 NotAFile");

                // 文件不存在 / 路径不存在时捕获失败
                string missingPath = Path.Combine(tempDir, "missing.fbx");
                var missingSnapshot = new AssetFileSnapshot(missingPath, "missing.fbx", ".fbx", 8, baseTime);
                FileRecheckResult missingResult = recheck.Recheck(missingSnapshot);
                Check(missingResult.Status == FileRecheckStatus.Missing && !missingResult.IsValid && missingResult.Message.Contains("不存在"),
                    "Recheck: 文件不存在应返回 Missing 并给出明确提示");
                Check(!AssetFileSnapshots.TryCapture(missingPath, false, out _, out string missingError) && missingError.Contains("不存在"),
                    "Recheck: 捕获不存在文件的快照应失败并说明原因");

                // 大小变化
                File.WriteAllBytes(file, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
                FileRecheckResult sizeResult = recheck.Recheck(hashSnap);
                Check(sizeResult.Status == FileRecheckStatus.SizeChanged && !sizeResult.IsValid &&
                      sizeResult.ExpectedSize == 8 && sizeResult.ActualSize == 10 && sizeResult.Message.Contains("大小已变化"),
                    "Recheck: 文件大小变化应返回 SizeChanged 并携带期望/实际大小");

                // 大小相同、时间相同、内容变化：有指纹快照应判 Replaced
                File.WriteAllBytes(file, new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 });
                File.SetLastWriteTimeUtc(file, hashSnap.LastWriteTimeUtc);
                FileRecheckResult replacedResult = recheck.Recheck(hashSnap);
                Check(replacedResult.Status == FileRecheckStatus.Replaced && !replacedResult.IsValid &&
                      replacedResult.Message.Contains("内容指纹"),
                    "Recheck: 同大小同时间但内容变化（有指纹）应返回 Replaced");

                // 内容恢复、仅修改时间变化：有指纹快照应仍为 Ok（触碰）且 TimestampChanged=true
                File.WriteAllBytes(file, original);
                File.SetLastWriteTimeUtc(file, hashSnap.LastWriteTimeUtc.AddMinutes(5));
                FileRecheckResult touchedResult = recheck.Recheck(hashSnap);
                Check(touchedResult.IsValid && touchedResult.Status == FileRecheckStatus.Ok &&
                      touchedResult.TimestampChanged && touchedResult.ContentHashVerified,
                    "Recheck: 内容指纹一致但修改时间变化应返回 Ok + TimestampChanged");

                // 无指纹快照：同大小但修改时间变化只能按启发式判 Replaced
                File.SetLastWriteTimeUtc(file, snap.LastWriteTimeUtc.AddMinutes(5));
                FileRecheckResult heuristicResult = recheck.Recheck(snap);
                Check(heuristicResult.Status == FileRecheckStatus.Replaced && !heuristicResult.IsValid &&
                      !heuristicResult.ContentHashVerified && heuristicResult.Message.Contains("修改时间"),
                    "Recheck: 无指纹快照在修改时间变化时应返回 Replaced（启发式）");

                // 无指纹快照：大小与修改时间一致 -> Ok，但说明未验证内容
                File.SetLastWriteTimeUtc(file, snap.LastWriteTimeUtc);
                FileRecheckResult okAgain = recheck.Recheck(snap);
                Check(okAgain.IsValid && !okAgain.ContentHashVerified,
                    "Recheck: 无指纹快照在大小/时间一致时应返回 Ok");

                // 文件被独占占用：存在但不可读 -> Unreadable
                using (var hold = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    FileRecheckResult lockedResult = recheck.Recheck(hashSnap);
                    Check(lockedResult.Status == FileRecheckStatus.Unreadable && !lockedResult.IsValid &&
                          lockedResult.Message.Contains("无法读取"),
                        "Recheck: 被独占占用的文件应返回 Unreadable");
                }
            }
            finally
            {
                try
                {
                    Directory.Delete(tempDir, true);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[ReaderSelfTest] 复检临时目录清理失败：" + ex.Message);
                }
            }
        }

        // ------------------------------------------------------------------ 第四阶段 S0：导入快照与统一任务门禁
        private static void TestTaskGateAndSnapshots(LoggingService logging)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "asset-repair-s0-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // ---------- 快照策略单元校验 ----------
                Check(AssetFileSnapshotPolicy.Default.MaxHashFileSizeBytes == 32L * 1024 * 1024,
                    "S0: 默认快照策略上限应为 32 MB");
                Check(AssetFileSnapshotPolicy.Default.ShouldComputeHash(1) &&
                      AssetFileSnapshotPolicy.Default.ShouldComputeHash(AssetFileSnapshotPolicy.DefaultMaxHashFileSizeBytes),
                    "S0: 默认策略对不超过 32 MB 的文件应计算内容指纹");
                Check(!AssetFileSnapshotPolicy.Default.ShouldComputeHash(AssetFileSnapshotPolicy.DefaultMaxHashFileSizeBytes + 1) &&
                      !AssetFileSnapshotPolicy.Default.ShouldComputeHash(0),
                    "S0: 默认策略对超过 32 MB 或 0 字节文件不应计算内容指纹");
                var tinyPolicy = new AssetFileSnapshotPolicy(4);
                Check(tinyPolicy.ShouldComputeHash(4) && !tinyPolicy.ShouldComputeHash(5),
                    "S0: 自定义策略应按字节上限判断是否计算内容指纹");
                Check(!new AssetFileSnapshotPolicy(0).ShouldComputeHash(1),
                    "S0: 上限为 0 表示导入时一律不计算内容指纹");
                bool negativePolicyRejected = false;
                try
                {
                    new AssetFileSnapshotPolicy(-1);
                }
                catch (ArgumentOutOfRangeException)
                {
                    negativePolicyRejected = true;
                }

                Check(negativePolicyRejected, "S0: 负数上限应被策略构造函数拒绝");

                // ---------- 默认策略导入：快照字段与 AssetItem 一致 ----------
                IFileRecheckService recheck = new AssetFileRecheckService();
                var gate = new AssetTaskGate(logging, recheck);
                AssetInfoReaderRegistry registry = AssetInfoReaderRegistry.CreateDefault();

                string modelFile = Path.Combine(tempDir, "model.fbx");
                string audioFile = Path.Combine(tempDir, "audio.wav");
                string imageFile = Path.Combine(tempDir, "image.png");
                string skyboxFile = Path.Combine(tempDir, "sky.png");
                File.Copy(Fixture("model_sample.fbx"), modelFile);
                File.Copy(Fixture("wav_pcm16_mono_44100.wav"), audioFile);
                File.Copy(Fixture("img_png_640x360.png"), imageFile);
                File.Copy(Fixture("skybox_face_test.png"), skyboxFile);

                using (var service = new AssetImportService(
                           logging,
                           new StubFilePicker(_ => FilePickResult.Cancelled()),
                           registry))
                {
                    AssetImportResult modelImport = service.ImportPath(ModuleType.Model3D, modelFile);
                    AssetImportResult audioImport = service.ImportPath(ModuleType.Audio, audioFile);
                    AssetImportResult imageImport = service.ImportPath(ModuleType.Image, imageFile);
                    AssetImportResult skyboxImport = service.ImportPath(ModuleType.Skybox, skyboxFile);
                    Check(modelImport.Success && audioImport.Success && imageImport.Success && skyboxImport.Success,
                        "S0: 四个模块的样例文件均应成功导入");

                    AssetItem modelItem = modelImport.Item;
                    Check(modelItem != null && modelItem.FileSnapshot != null && modelItem.HasFileSnapshot,
                        "S0: 导入成功后 AssetItem 应记录文件状态快照");
                    Check(modelItem != null && modelItem.FileSnapshot.FullPath == modelItem.FullPath &&
                          modelItem.FileSnapshot.FileName == modelItem.FileName &&
                          modelItem.FileSnapshot.Extension == modelItem.Extension &&
                          modelItem.FileSnapshot.FileSize == modelItem.FileSize,
                        "S0: 快照的路径/文件名/扩展名/大小应与 AssetItem 一致");
                    Check(modelItem != null && modelItem.FileSnapshot.HasContentHash &&
                          modelItem.FileSnapshot.ContentSha256.Length == 64 &&
                          modelItem.FileSnapshot.HasLastWriteTime,
                        "S0: 默认策略下小文件快照应包含 SHA-256 与最后写入时间");
                    Check(audioImport.Item != null && audioImport.Item.FileSnapshot != null &&
                          imageImport.Item != null && imageImport.Item.FileSnapshot != null &&
                          skyboxImport.Item != null && skyboxImport.Item.FileSnapshot != null,
                        "S0: 音频/图片/天空盒导入也应记录快照");

                    // 门禁通过：同一门禁服务四个模块均返回 Ok 且写成功日志
                    int passLogsBefore = logging.Entries.Count;
                    FileRecheckResult modelPass = gate.CheckBeforeTask(ModuleType.Model3D, modelItem, "检测模型完整性");
                    FileRecheckResult audioPass = gate.CheckBeforeTask(ModuleType.Audio, audioImport.Item, "检测音频完整性");
                    FileRecheckResult imagePass = gate.CheckBeforeTask(ModuleType.Image, imageImport.Item, "修复损坏图片");
                    FileRecheckResult skyboxPass = gate.CheckBeforeTask(ModuleType.Skybox, skyboxImport.Item, "检测贴图完整性");
                    Check(modelPass != null && modelPass.IsValid && modelPass.ContentHashVerified &&
                          audioPass != null && audioPass.IsValid &&
                          imagePass != null && imagePass.IsValid &&
                          skyboxPass != null && skyboxPass.IsValid,
                        "S0: 未改动文件的四模块任务前复检均应通过且校验内容指纹");
                    Check(HasLog(logging, passLogsBefore, LogResult.Success, "文件状态复检通过") &&
                          HasLog(logging, passLogsBefore, LogResult.Success, "SHA-256"),
                        "S0: 复检通过应写入注明已校验 SHA-256 的成功日志");

                    // 未选择素材：阻止
                    int noSelBefore = logging.Entries.Count;
                    FileRecheckResult noSel = gate.CheckBeforeTask(ModuleType.Model3D, null, "检测模型完整性");
                    Check(noSel != null && !noSel.IsValid && noSel.Status == FileRecheckStatus.InvalidSnapshot &&
                          noSel.Message.Contains("未选择素材"),
                        "S0: 未选择素材时门禁应返回 InvalidSnapshot 并给出中文说明");
                    Check(HasLog(logging, noSelBefore, LogResult.Warning, "未选择素材"),
                        "S0: 未选择素材应写入提示日志");

                    // ---------- 各状态阻止任务并写明确日志 ----------
                    // 模型：文件被删除 → Missing
                    File.Delete(modelFile);
                    int logsBefore = logging.Entries.Count;
                    FileRecheckResult missing = gate.CheckBeforeTask(ModuleType.Model3D, modelItem, "检测模型完整性");
                    Check(missing != null && !missing.IsValid && missing.Status == FileRecheckStatus.Missing &&
                          missing.Message.Contains("不存在"),
                        "S0: 原文件被删除时门禁应返回 Missing 并给出中文说明");
                    Check(HasLog(logging, logsBefore, LogResult.Error, "已阻止") &&
                          HasLog(logging, logsBefore, LogResult.Error, "不存在"),
                        "S0: 文件缺失阻止任务应写入包含原因的错误日志");
                    Check(service.GetCount(ModuleType.Model3D) == 1 && !File.Exists(modelFile),
                        "S0: 复检阻止任务不应改变列表记录，也不应重新创建文件");

                    // 模型：恢复原文件后追加字节 → SizeChanged
                    File.Copy(Fixture("model_sample.fbx"), modelFile, true);
                    using (var append = new FileStream(modelFile, FileMode.Append, FileAccess.Write, FileShare.None))
                    {
                        append.WriteByte(0x5A);
                    }

                    logsBefore = logging.Entries.Count;
                    FileRecheckResult sizeChanged = gate.CheckBeforeTask(ModuleType.Model3D, modelItem, "检测模型完整性");
                    Check(sizeChanged != null && !sizeChanged.IsValid && sizeChanged.Status == FileRecheckStatus.SizeChanged &&
                          sizeChanged.ExpectedSize == modelItem.FileSize &&
                          sizeChanged.ActualSize == new FileInfo(modelFile).Length &&
                          sizeChanged.Message.Contains("大小已变化"),
                        "S0: 文件大小变化时门禁应返回 SizeChanged 并携带期望/实际大小");
                    Check(HasLog(logging, logsBefore, LogResult.Error, "大小已变化"),
                        "S0: 文件大小变化阻止任务应写入明确日志");

                    // 模型：同大小同时间但内容变化 → Replaced（强判定依赖 SHA-256）
                    byte[] originalModel = File.ReadAllBytes(Fixture("model_sample.fbx"));
                    byte[] tampered = (byte[])originalModel.Clone();
                    tampered[0] ^= 0xFF;
                    File.WriteAllBytes(modelFile, tampered);
                    File.SetLastWriteTimeUtc(modelFile, modelItem.FileSnapshot.LastWriteTimeUtc);
                    logsBefore = logging.Entries.Count;
                    FileRecheckResult replaced = gate.CheckBeforeTask(ModuleType.Model3D, modelItem, "修复材质路径");
                    Check(replaced != null && !replaced.IsValid && replaced.Status == FileRecheckStatus.Replaced &&
                          replaced.ContentHashVerified == false && replaced.Message.Contains("内容指纹"),
                        "S0: 同大小同时间但内容变化时门禁应返回 Replaced");
                    Check(HasLog(logging, logsBefore, LogResult.Error, "已阻止") &&
                          HasLog(logging, logsBefore, LogResult.Error, "内容指纹"),
                        "S0: 疑似替换阻止任务应写入明确日志");
                    Check(service.GetCount(ModuleType.Model3D) == 1,
                        "S0: 疑似替换阻止任务不应改变列表记录");

                    // 音频：追加字节 → SizeChanged（复用同一门禁）
                    using (var appendAudio = new FileStream(audioFile, FileMode.Append, FileAccess.Write, FileShare.None))
                    {
                        appendAudio.WriteByte(0x00);
                    }

                    logsBefore = logging.Entries.Count;
                    FileRecheckResult audioSize = gate.CheckBeforeTask(ModuleType.Audio, audioImport.Item, "检测音频完整性");
                    Check(audioSize != null && !audioSize.IsValid && audioSize.Status == FileRecheckStatus.SizeChanged &&
                          HasLog(logging, logsBefore, LogResult.Error, "大小已变化"),
                        "S0: 音频模块任务前复检应阻止大小变化并写入日志");

                    // 图片：被独占占用 → Unreadable
                    logsBefore = logging.Entries.Count;
                    FileRecheckResult locked;
                    using (var holdImage = new FileStream(imageFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        locked = gate.CheckBeforeTask(ModuleType.Image, imageImport.Item, "移除冗余元数据");
                    }

                    Check(locked != null && !locked.IsValid && locked.Status == FileRecheckStatus.Unreadable &&
                          locked.Message.Contains("无法读取"),
                        "S0: 原文件被占用时门禁应返回 Unreadable 并给出中文说明");
                    Check(HasLog(logging, logsBefore, LogResult.Error, "已阻止") &&
                          HasLog(logging, logsBefore, LogResult.Error, "无法读取"),
                        "S0: 文件不可读阻止任务应写入明确日志");

                    // 天空盒：构造扩展名与路径不一致的快照 → ExtensionChanged
                    AssetFileSnapshot mismatchedSnapshot = new AssetFileSnapshot(
                        skyboxFile,
                        Path.GetFileName(skyboxFile),
                        ".jpg",
                        new FileInfo(skyboxFile).Length,
                        File.GetLastWriteTimeUtc(skyboxFile),
                        null);
                    var mismatchedSkyboxItem = new AssetItem(
                        ModuleType.Skybox,
                        Path.GetFileName(skyboxFile),
                        skyboxFile,
                        ".png",
                        new FileInfo(skyboxFile).Length,
                        AssetImportStatus.Ready,
                        new SkyboxAssetInfo("PNG"),
                        fileSnapshot: mismatchedSnapshot);
                    logsBefore = logging.Entries.Count;
                    FileRecheckResult extensionChanged = gate.CheckBeforeTask(ModuleType.Skybox, mismatchedSkyboxItem, "执行接缝校正");
                    Check(extensionChanged != null && !extensionChanged.IsValid &&
                          extensionChanged.Status == FileRecheckStatus.ExtensionChanged &&
                          extensionChanged.Message.Contains(".jpg") && extensionChanged.Message.Contains(".png"),
                        "S0: 扩展名不一致时门禁应返回 ExtensionChanged 并说明导入/当前扩展名");
                    Check(HasLog(logging, logsBefore, LogResult.Error, "已阻止") &&
                          HasLog(logging, logsBefore, LogResult.Error, "扩展名"),
                        "S0: 扩展名变化阻止任务应写入明确日志");

                    // 天空盒：删除文件 → Missing
                    File.Delete(skyboxFile);
                    logsBefore = logging.Entries.Count;
                    FileRecheckResult skyboxMissing = gate.CheckBeforeTask(ModuleType.Skybox, skyboxImport.Item, "统一面分辨率");
                    Check(skyboxMissing != null && !skyboxMissing.IsValid &&
                          skyboxMissing.Status == FileRecheckStatus.Missing &&
                          HasLog(logging, logsBefore, LogResult.Error, "已阻止"),
                        "S0: 天空盒文件缺失应被同一门禁阻止并写入日志");

                    // 门禁只读：复检前后未改动文件内容（重新生成原文件后测试通过路径的哈希不变）
                    File.WriteAllBytes(modelFile, originalModel);
                    File.SetLastWriteTimeUtc(modelFile, modelItem.FileSnapshot.LastWriteTimeUtc);
                    string beforeHash = AssetFileSnapshots.TryCapture(modelFile, true, out AssetFileSnapshot beforeSnap, out _)
                        ? beforeSnap.ContentSha256
                        : null;
                    FileRecheckResult passAgain = gate.CheckBeforeTask(ModuleType.Model3D, modelItem, "检测模型完整性");
                    string afterHash = AssetFileSnapshots.TryCapture(modelFile, true, out AssetFileSnapshot afterSnap, out _)
                        ? afterSnap.ContentSha256
                        : null;
                    Check(passAgain != null && passAgain.IsValid && beforeHash != null && beforeHash == afterHash,
                        "S0: 门禁复检只读，文件内容哈希在复检前后应一致");
                }

                // ---------- 无内容指纹（弱判定）快照 ----------
                string weakFile = Path.Combine(tempDir, "weak.fbx");
                File.Copy(Fixture("model_sample.fbx"), weakFile);
                using (var weakService = new AssetImportService(
                           logging,
                           new StubFilePicker(_ => FilePickResult.Cancelled()),
                           registry,
                           new AssetFileSnapshotPolicy(4)))
                {
                    AssetImportResult weakImport = weakService.ImportPath(ModuleType.Model3D, weakFile);
                    AssetItem weakItem = weakImport.Item;
                    Check(weakImport.Success && weakItem != null && weakItem.FileSnapshot != null &&
                          !weakItem.FileSnapshot.HasContentHash,
                        "S0: 超过自定义哈希上限的文件应导入成功但快照不含内容指纹");
                    int weakLogsBefore = logging.Entries.Count;
                    FileRecheckResult weakPass = gate.CheckBeforeTask(ModuleType.Model3D, weakItem, "优化动画数据");
                    Check(weakPass != null && weakPass.IsValid && !weakPass.ContentHashVerified &&
                          weakPass.Message.Contains("未记录内容指纹"),
                        "S0: 无内容指纹快照复检通过时应注明未验证内容指纹");
                    Check(HasLog(logging, weakLogsBefore, LogResult.Success, "未记录内容指纹"),
                        "S0: 弱判定复检通过日志应注明仅比对了大小与修改时间");
                }

                // ---------- 快照捕获失败不破坏导入 ----------
                string deletingFile = Path.Combine(tempDir, "delete_after_read.fbx");
                File.WriteAllBytes(deletingFile, new byte[] { 0x41, 0x42, 0x43, 0x44 });
                var deletingRegistry = new AssetInfoReaderRegistry();
                deletingRegistry.Register(ModuleType.Model3D, new DeletingModelReader());
                using (var deletingService = new AssetImportService(
                           logging,
                           new StubFilePicker(_ => FilePickResult.Cancelled()),
                           deletingRegistry))
                {
                    int deleteLogsBefore = logging.Entries.Count;
                    AssetImportResult deleteImport = deletingService.ImportPath(ModuleType.Model3D, deletingFile);
                    Check(deleteImport.Success && deleteImport.Item != null &&
                          deletingService.GetCount(ModuleType.Model3D) == 1,
                        "S0: 快照捕获失败不应破坏导入，记录仍应进入列表");
                    Check(deleteImport.Item != null && deleteImport.Item.FileSnapshot == null &&
                          !deleteImport.Item.HasFileSnapshot,
                        "S0: 快照捕获失败时 AssetItem.FileSnapshot 应为 null");
                    Check(HasLog(logging, deleteLogsBefore, LogResult.Warning, "未能记录文件状态快照"),
                        "S0: 快照捕获失败应写入提示日志");
                    FileRecheckResult noSnapshot = gate.CheckBeforeTask(ModuleType.Model3D, deleteImport.Item, "检测模型完整性");
                    Check(noSnapshot != null && !noSnapshot.IsValid &&
                          noSnapshot.Status == FileRecheckStatus.InvalidSnapshot &&
                          noSnapshot.Message.Contains("未记录导入时的文件快照"),
                        "S0: 缺少导入快照的素材在任务入口应被阻止并提示重新导入");
                }
            }
            finally
            {
                try
                {
                    Directory.Delete(tempDir, true);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[ReaderSelfTest] S0 临时目录清理失败：" + ex.Message);
                }
            }

            // ---------- 门禁异常兜底 ----------
            var modelFixture = Fixture("model_sample.fbx");
            AssetFileSnapshots.TryCapture(modelFixture, false, out AssetFileSnapshot fixtureSnap, out _);
            var fixtureItem = new AssetItem(
                ModuleType.Model3D,
                "model_sample.fbx",
                modelFixture,
                ".fbx",
                new FileInfo(modelFixture).Length,
                AssetImportStatus.Ready,
                new ModelAssetInfo("FBX"),
                fileSnapshot: fixtureSnap);

            int throwLogsBefore = logging.Entries.Count;
            var throwingGate = new AssetTaskGate(logging, new ThrowingRecheckService());
            FileRecheckResult thrown = throwingGate.CheckBeforeTask(ModuleType.Model3D, fixtureItem, "检测模型完整性");
            Check(thrown != null && !thrown.IsValid && thrown.Message.Contains("发生异常") &&
                  HasLog(logging, throwLogsBefore, LogResult.Error, "已阻止"),
                "S0: 复检服务抛出异常时门禁应兜底返回失败并写日志，不能向外抛出");

            int nullLogsBefore = logging.Entries.Count;
            var nullGate = new AssetTaskGate(logging, new NullRecheckService());
            FileRecheckResult nullResult = nullGate.CheckBeforeTask(ModuleType.Model3D, fixtureItem, "检测模型完整性");
            Check(nullResult != null && !nullResult.IsValid && nullResult.Message.Contains("未返回结果") &&
                  HasLog(logging, nullLogsBefore, LogResult.Error, "未返回结果"),
                "S0: 复检服务返回 null 时门禁应兜底返回失败并写日志");
        }

        // ------------------------------------------------------------------ 第四阶段 S1：模型域统一接口与只读检测报告
        private static void TestModelDomain()
        {
            // ---------- 能力位 ----------
            ModelCapabilities readInspectCaps = ModelCapabilities.Recognize | ModelCapabilities.Read | ModelCapabilities.Inspect;
            Check(readInspectCaps.Has(ModelCapabilities.Read) && readInspectCaps.Has(ModelCapabilities.Read | ModelCapabilities.Inspect),
                "S1: 能力位 Has 应能判断单项与组合能力");
            Check(!readInspectCaps.Has(ModelCapabilities.Write) && !readInspectCaps.Has(ModelCapabilities.Read | ModelCapabilities.Write),
                "S1: 未声明的能力位不应判定为支持");
            Check(!ModelCapabilities.None.Has(ModelCapabilities.None),
                "S1: Has(None) 应返回 false，避免把空能力当成支持");

            // ---------- ModelFace / ModelMesh / ModelDocument 数据结构 ----------
            var face = new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1, 2 }, new[] { 0, 0, 0 }, 1);
            Check(face.PositionIndices.Length == 3 && face.PositionIndices[2] == 2 &&
                  face.TexCoordIndices.Length == 3 && face.NormalIndices.Length == 3 && face.MaterialIndex == 1,
                "S1: ModelFace 应保存顶点/UV/法线索引与材质下标");
            int[] sourcePositions = { 3, 4, 5 };
            var copiedFace = new ModelFace(sourcePositions);
            sourcePositions[0] = 99;
            Check(copiedFace.PositionIndices[0] == 3 && copiedFace.TexCoordIndices.Length == 0 &&
                  copiedFace.NormalIndices.Length == 0 && copiedFace.MaterialIndex == -1,
                "S1: ModelFace 应复制索引数组，且可选属性默认空、材质默认 -1");
            var partialFace = new ModelFace(new[] { 0, 1, 2 }, new[] { -1, 0, 1 }, null, -1);
            Check(partialFace.TexCoordIndices[0] == -1 && partialFace.TexCoordIndices[1] == 0,
                "S1: ModelFace 的 -1 应表示该顶点缺少对应属性");

            Check(Throws<ArgumentNullException>(() => new ModelFace(null)),
                "S1: ModelFace 顶点索引为 null 应抛出 ArgumentNullException");
            Check(Throws<ArgumentException>(() => new ModelFace(new[] { 0, 1 })),
                "S1: ModelFace 少于 3 个顶点应抛出 ArgumentException");
            Check(Throws<ArgumentException>(() => new ModelFace(new[] { 0, -1, 2 })),
                "S1: ModelFace 顶点索引为负数应抛出 ArgumentException");
            Check(Throws<ArgumentException>(() => new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1 })),
                "S1: ModelFace UV 索引数量不一致应抛出 ArgumentException");
            Check(Throws<ArgumentException>(() => new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1, -2 })),
                "S1: ModelFace 属性索引小于 -1 应抛出 ArgumentException");
            Check(Throws<ArgumentOutOfRangeException>(() => new ModelFace(new[] { 0, 1, 2 }, materialIndex: -2)),
                "S1: ModelFace 材质索引小于 -1 应抛出 ArgumentOutOfRangeException");

            var capsuleCaps = ModelCapabilities.Recognize | ModelCapabilities.Read | ModelCapabilities.Mesh |
                              ModelCapabilities.Normals | ModelCapabilities.TexCoords | ModelCapabilities.Materials |
                              ModelCapabilities.Textures | ModelCapabilities.Hierarchy;
            var document = new ModelDocument("OBJ", capsuleCaps, @"C:\models\a.obj");
            Check(document.SourceFormat == "obj" && document.Capabilities == capsuleCaps &&
                  document.SourcePath == @"C:\models\a.obj" &&
                  document.Hierarchy.Count == 0 && document.Meshes.Count == 0 &&
                  document.Materials.Count == 0 && document.Textures.Count == 0 && document.Warnings.Count == 0,
                "S1: ModelDocument 应规范化格式 ID 并初始化空的层级/网格/材质/纹理/警告列表");
            document.Hierarchy.Add(new ModelNode { Name = "cube", ParentIndex = -1, MeshIndex = 0 });
            document.Meshes.Add(new ModelMesh { Name = "cube" });
            document.Meshes[0].Positions.Add(new ModelVector3(0f, 1f, 2f));
            document.Meshes[0].TexCoords.Add(new ModelVector2(0.5f, 0.25f));
            document.Meshes[0].Normals.Add(new ModelVector3(0f, 0f, 1f));
            document.Meshes[0].Faces.Add(face);
            document.Materials.Add(new ModelMaterial { Name = "mat0" });
            document.Textures.Add(new ModelTexture { Name = "diffuse", Path = "textures/d.png", IsEmbedded = false });
            document.Warnings.Add("示例警告");
            Check(document.Hierarchy.Count == 1 && document.Meshes.Count == 1 && document.Meshes[0].Positions.Count == 1 &&
                  document.Meshes[0].TexCoords.Count == 1 && document.Meshes[0].Normals.Count == 1 &&
                  document.Meshes[0].Faces.Count == 1 && document.Materials.Count == 1 &&
                  document.Textures.Count == 1 && document.Warnings.Count == 1,
                "S1: ModelDocument 文档元素列表应可正常填充");
            Check(Throws<ArgumentException>(() => new ModelDocument("  ", ModelCapabilities.Recognize)) &&
                  Throws<ArgumentException>(() => new ModelDocument(null, ModelCapabilities.Recognize)),
                "S1: ModelDocument 源格式为空应抛出 ArgumentException");
            Check(new ModelDocument(".obj", ModelCapabilities.Recognize).SourceFormat == "obj",
                "S1: ModelDocument 源格式带点写法应规范化为小写无点");

            // ---------- 检测问题 / 检测报告 ----------
            var infoIssue = new ModelInspectionIssue(ModelIssueSeverity.Info, "info_note", "提示信息", "line 1");
            Check(infoIssue.Code == "info_note" && infoIssue.Message == "提示信息" && infoIssue.Location == "line 1",
                "S1: ModelInspectionIssue 应保存级别/代码/说明/位置");
            Check(Throws<ArgumentException>(() => new ModelInspectionIssue(ModelIssueSeverity.Warning, " ", "说明")) &&
                  Throws<ArgumentException>(() => new ModelInspectionIssue(ModelIssueSeverity.Warning, "code", " ")),
                "S1: ModelInspectionIssue 代码或说明为空应抛出 ArgumentException");

            var report = ModelInspectionReport.Create("OBJ", @"C:\models\a.obj", capsuleCaps, new[]
            {
                new ModelInspectionIssue(ModelIssueSeverity.Error, "invalid_face_index", "面索引越界", "face 3"),
                new ModelInspectionIssue(ModelIssueSeverity.Warning, "missing_normals", "缺少法线"),
                new ModelInspectionIssue(ModelIssueSeverity.Info, "groups", "包含 2 个组")
            });
            Check(report.InspectionSupported && report.ErrorCode == ModelErrorCode.None &&
                  report.FormatId == "obj" && report.FilePath == @"C:\models\a.obj" &&
                  report.Capabilities == capsuleCaps && report.Issues.Count == 3,
                "S1: 检测报告应保留格式/路径/能力声明与问题列表");
            Check(report.ErrorCount == 1 && report.WarningCount == 1 && report.InfoCount == 1 &&
                  report.HasErrors && report.HasWarnings && !report.IsClean,
                "S1: 检测报告应按严重级别正确统计错误/警告/提示");
            Check(report.Summary.Contains("错误 1") && report.Summary.Contains("警告 1") && report.Summary.Contains("提示 1"),
                "S1: 未指定汇总说明时应自动生成包含各级别数量的汇总");
            var cleanReport = ModelInspectionReport.Create("obj", "a.obj", capsuleCaps);
            Check(cleanReport.IsClean && cleanReport.Issues.Count == 0 && !cleanReport.HasErrors && !cleanReport.HasWarnings &&
                  !string.IsNullOrWhiteSpace(cleanReport.Summary),
                "S1: 无问题检测报告应为干净并通过 IsClean 判定");
            var infoOnlyReport = ModelInspectionReport.Create("obj", "a.obj", capsuleCaps, new[] { infoIssue });
            Check(infoOnlyReport.IsClean && infoOnlyReport.InfoCount == 1 && !infoOnlyReport.HasWarnings,
                "S1: 仅含 Info 的检测报告不影响 IsClean 判定");
            var customSummary = ModelInspectionReport.Create("obj", "a.obj", capsuleCaps, null, "自定义汇总");
            Check(customSummary.Summary == "自定义汇总" && customSummary.IsClean,
                "S1: Create 应支持自定义汇总说明且 issue 列表可为空");
            Check(Throws<ArgumentException>(() => ModelInspectionReport.Create("", "a.obj", capsuleCaps)) &&
                  Throws<ArgumentException>(() => ModelInspectionReport.Create("obj", "a.obj", capsuleCaps, new ModelInspectionIssue[] { null })),
                "S1: 检测报告格式 ID 为空或问题列表含 null 应抛出 ArgumentException");

            var unsupportedReport = ModelInspectionReport.Unsupported("fbx", "a.fbx", ModelCapabilities.Recognize, "尚未支持该格式检测");
            Check(!unsupportedReport.InspectionSupported && unsupportedReport.ErrorCode == ModelErrorCode.UnsupportedCapability &&
                  !unsupportedReport.IsClean && unsupportedReport.HasErrors && unsupportedReport.ErrorCount == 1 &&
                  unsupportedReport.Issues.Count == 1 && unsupportedReport.Issues[0].Severity == ModelIssueSeverity.Error &&
                  unsupportedReport.Issues[0].Code == "inspection_not_supported" && unsupportedReport.Summary == "尚未支持该格式检测",
                "S1: Unsupported 检测报告应标记不支持、含 Error 问题且不能当作干净报告");
            var invalidPathReport = ModelInspectionReport.Unsupported(string.Empty, string.Empty, ModelCapabilities.None,
                "路径为空", ModelErrorCode.InvalidPath);
            Check(!invalidPathReport.InspectionSupported && invalidPathReport.ErrorCode == ModelErrorCode.InvalidPath &&
                  invalidPathReport.Issues.Count == 1 && invalidPathReport.Issues[0].Code == "inspection_unavailable",
                "S1: 非能力不支持原因（如路径非法）的 Unsupported 报告应保留对应错误码与问题代码");
            var defaultCodeReport = ModelInspectionReport.Unsupported("obj", "a.obj", ModelCapabilities.None, "未支持", ModelErrorCode.None);
            Check(defaultCodeReport.ErrorCode == ModelErrorCode.UnsupportedCapability,
                "S1: Unsupported 传入 None 错误码应回退为 UnsupportedCapability");
            Check(Throws<ArgumentException>(() => ModelInspectionReport.Unsupported("obj", "a.obj", ModelCapabilities.None, " ")),
                "S1: Unsupported 说明为空应抛出 ArgumentException");

            // ---------- 读取/写入结果与选项 ----------
            Check(Throws<ArgumentNullException>(() => ModelReadResult.Succeeded(null)),
                "S1: 读取成功结果缺少文档应抛出 ArgumentNullException");
            Check(Throws<ArgumentException>(() => ModelReadResult.Failed(ModelErrorCode.None, "x")),
                "S1: 读取失败结果错误码为 None 应抛出 ArgumentException");
            ModelReadResult readOk = ModelReadResult.Succeeded(document, report, "ok");
            Check(readOk.Success && readOk.Document == document && readOk.Report == report && readOk.ErrorCode == ModelErrorCode.None,
                "S1: 读取成功结果应携带文档/报告/说明且错误码为 None");
            ModelReadResult readFail = ModelReadResult.Failed(ModelErrorCode.InvalidFormat, "缺少顶点", report);
            Check(!readFail.Success && readFail.Document == null && readFail.ErrorCode == ModelErrorCode.InvalidFormat &&
                  readFail.Message == "缺少顶点" && readFail.Report == report,
                "S1: 读取失败结果不应携带文档，但可携带说明与检测报告");
            Check(Throws<ArgumentException>(() => ModelWriteResult.Succeeded(" ")) &&
                  Throws<ArgumentException>(() => ModelWriteResult.Failed(ModelErrorCode.None, "x")),
                "S1: 写入结果输出路径为空或失败错误码为 None 应抛出 ArgumentException");
            ModelWriteResult writeOk = ModelWriteResult.Succeeded(@"C:\out\a.obj", "done");
            Check(writeOk.Success && writeOk.OutputPath == @"C:\out\a.obj" && writeOk.ErrorCode == ModelErrorCode.None,
                "S1: 写入成功结果应携带输出路径与说明");
            ModelWriteResult writeFail = ModelWriteResult.Failed(ModelErrorCode.OutputFileExists, "已存在");
            Check(!writeFail.Success && writeFail.OutputPath == string.Empty && writeFail.ErrorCode == ModelErrorCode.OutputFileExists,
                "S1: 写入失败结果输出路径为空且保留错误码");
            ModelWriteOptions optDefault = ModelWriteOptions.Default;
            ModelWriteOptions optDefault2 = ModelWriteOptions.Default;
            optDefault.AllowOverwrite = true;
            Check(!optDefault2.AllowOverwrite && !ReferenceEquals(optDefault, optDefault2),
                "S1: ModelWriteOptions.Default 每次应返回独立实例且默认不允许覆盖");

            // ---------- 空注册表 ----------
            var empty = new ModelCodecRegistry();
            Check(empty.Count == 0 && empty.Codecs.Count == 0 &&
                  !empty.TryGetByFormatId("obj", out IModelCodec none1) && none1 == null &&
                  !empty.TryGetByExtension(".obj", out IModelCodec none2) && none2 == null &&
                  !empty.TryGetByFormatId(null, out _) && !empty.TryGetByExtension(" ", out _) &&
                  !empty.TryGetByExtension(".", out _),
                "S1: 空注册表 Count 为 0，按格式与扩展名查找均应返回 false（含非法输入）");
            ModelReadResult emptyRead = empty.Read(@"C:\models\a.obj");
            Check(!emptyRead.Success && emptyRead.Document == null && emptyRead.ErrorCode == ModelErrorCode.UnsupportedFormat &&
                  emptyRead.Message.Contains(".obj"),
                "S1: 空注册表读取已支持扩展名应返回 UnsupportedFormat 并说明扩展名");
            ModelReadResult emptyReadNoExt = empty.Read("no_extension_path");
            Check(!emptyReadNoExt.Success && emptyReadNoExt.ErrorCode == ModelErrorCode.InvalidPath,
                "S1: 读取无扩展名路径应返回 InvalidPath");
            ModelReadResult emptyReadBlank = empty.Read(" ");
            Check(!emptyReadBlank.Success && emptyReadBlank.ErrorCode == ModelErrorCode.InvalidPath,
                "S1: 读取空白路径应返回 InvalidPath");
            ModelInspectionReport emptyInspect = empty.Inspect(@"C:\models\a.obj");
            Check(!emptyInspect.InspectionSupported && emptyInspect.ErrorCode == ModelErrorCode.UnsupportedFormat &&
                  emptyInspect.HasErrors && !emptyInspect.IsClean,
                "S1: 空注册表检测应返回不支持且带错误码的报告");
            ModelInspectionReport emptyInspectPath = empty.Inspect(" ");
            Check(!emptyInspectPath.InspectionSupported && emptyInspectPath.ErrorCode == ModelErrorCode.InvalidPath,
                "S1: 检测空白路径应返回 InvalidPath 的不支持报告");
            ModelWriteResult emptyWrite = empty.Write(document, @"C:\out\a.obj");
            Check(!emptyWrite.Success && emptyWrite.ErrorCode == ModelErrorCode.UnsupportedFormat,
                "S1: 空注册表写入应返回 UnsupportedFormat");
            ModelWriteResult nullDocWrite = empty.Write(null, @"C:\out\a.obj");
            Check(!nullDocWrite.Success && nullDocWrite.ErrorCode == ModelErrorCode.InvalidData,
                "S1: 写入空文档应返回 InvalidData");
            ModelWriteResult blankOutWrite = empty.Write(document, " ");
            Check(!blankOutWrite.Success && blankOutWrite.ErrorCode == ModelErrorCode.InvalidPath,
                "S1: 写入空白输出路径应返回 InvalidPath");

            // ---------- 注册校验与格式查找 ----------
            Check(Throws<ArgumentNullException>(() => empty.Register(null)),
                "S1: 注册 null 编解码器应抛出 ArgumentNullException");
            Check(Throws<ArgumentException>(() => empty.Register(new StubModelCodec("", new[] { ".obj" }, ModelCapabilities.Recognize))),
                "S1: 注册空 FormatId 应抛出 ArgumentException");
            Check(Throws<ArgumentException>(() => empty.Register(new StubModelCodec("bad/id", new[] { ".obj" }, ModelCapabilities.Recognize))),
                "S1: 注册含非法字符的 FormatId 应抛出 ArgumentException");
            Check(Throws<ArgumentException>(() => empty.Register(new StubModelCodec("obj", new[] { ".obj" }, ModelCapabilities.None))),
                "S1: 注册未声明任何能力的编解码器应抛出 ArgumentException");
            Check(Throws<ArgumentException>(() => empty.Register(new StubModelCodec("obj", null, ModelCapabilities.Recognize))) &&
                  Throws<ArgumentException>(() => empty.Register(new StubModelCodec("obj", new string[0], ModelCapabilities.Recognize))) &&
                  Throws<ArgumentException>(() => empty.Register(new StubModelCodec("obj", new[] { " " }, ModelCapabilities.Recognize))) &&
                  Throws<ArgumentException>(() => empty.Register(new StubModelCodec("obj", new[] { ".obj", "OBJ" }, ModelCapabilities.Recognize))),
                "S1: 扩展名为空/为空列表/非法/重复声明时应抛出 ArgumentException");
            Check(empty.Count == 0, "S1: 上述非法注册失败后注册表应保持为空（无半注册状态）");

            var objCodec = new StubModelCodec("obj", new[] { "OBJ" }, ModelCapabilities.Recognize | ModelCapabilities.Read | ModelCapabilities.Inspect);
            objCodec.ReadHandler = path => ModelReadResult.Succeeded(
                new ModelDocument("obj", objCodec.Capabilities, path),
                ModelInspectionReport.Create("obj", path, objCodec.Capabilities, new[]
                {
                    new ModelInspectionIssue(ModelIssueSeverity.Warning, "missing_normals", "文件未包含法线")
                }));
            objCodec.InspectHandler = path => ModelInspectionReport.Create("obj", path, objCodec.Capabilities, new[]
            {
                new ModelInspectionIssue(ModelIssueSeverity.Warning, "missing_normals", "文件未包含法线")
            });
            empty.Register(objCodec);
            Check(empty.Count == 1 && empty.Codecs.Count == 1 && ReferenceEquals(empty.Codecs[0], objCodec),
                "S1: 合法注册后 Count/Codecs 应反映已注册编解码器");
            Check(empty.TryGetByFormatId("obj", out IModelCodec byId1) && ReferenceEquals(byId1, objCodec) &&
                  empty.TryGetByFormatId("OBJ", out IModelCodec byId2) && ReferenceEquals(byId2, objCodec) &&
                  empty.TryGetByFormatId(".obj", out IModelCodec byId3) && ReferenceEquals(byId3, objCodec),
                "S1: 按格式 ID 查找应大小写不敏感并兼容带点写法");
            Check(empty.TryGetByExtension(".obj", out IModelCodec byExt1) && ReferenceEquals(byExt1, objCodec) &&
                  empty.TryGetByExtension("OBJ", out IModelCodec byExt2) && ReferenceEquals(byExt2, objCodec) &&
                  empty.TryGetByExtension(" .Obj ", out IModelCodec byExt3) && ReferenceEquals(byExt3, objCodec),
                "S1: 按扩展名查找应大小写不敏感并兼容不带点/前后空格写法");

            Check(Throws<InvalidOperationException>(() =>
                    empty.Register(new StubModelCodec("OBJ", new[] { ".obj_dup" }, ModelCapabilities.Recognize))),
                "S1: 重复 FormatId 注册应抛出 InvalidOperationException");
            Check(empty.Count == 1 && empty.TryGetByFormatId("obj", out IModelCodec stillObj) && ReferenceEquals(stillObj, objCodec) &&
                  !empty.TryGetByExtension(".obj_dup", out _),
                "S1: 重复 FormatId 注册失败后原映射不变且不残留新扩展名");
            Check(Throws<InvalidOperationException>(() =>
                    empty.Register(new StubModelCodec("other", new[] { ".obj" }, ModelCapabilities.Recognize))),
                "S1: 扩展名与其他编解码器冲突时应抛出 InvalidOperationException");
            Check(empty.Count == 1 && !empty.TryGetByFormatId("other", out _),
                "S1: 扩展名冲突失败后注册表应保持原状");
            Check(Throws<InvalidOperationException>(() =>
                    empty.Register(new StubModelCodec("multi", new[] { ".xyz", ".obj" }, ModelCapabilities.Recognize))),
                "S1: 多扩展名注册中部分冲突应整体失败");
            Check(empty.Count == 1 && !empty.TryGetByFormatId("multi", out _) && !empty.TryGetByExtension(".xyz", out _),
                "S1: 多扩展名注册失败后不得留下部分扩展名映射");

            // 读取/检测成功：编解码器结果原样返回，能力声明与文档保持一致
            ModelReadResult objRead = empty.Read(@"C:\models\A.OBJ");
            Check(objRead.Success && objRead.Document != null && objRead.Document.SourceFormat == "obj" &&
                  objRead.Document.Capabilities == objCodec.Capabilities &&
                  objRead.Report != null && objRead.Report.WarningCount == 1 && objCodec.ReadCalls == 1,
                "S1: 已注册编解码器的读取结果应原样返回并保留文档能力声明与报告");
            ModelInspectionReport objInspect = empty.Inspect(@"C:\models\A.OBJ");
            Check(objInspect.InspectionSupported && objInspect.ErrorCode == ModelErrorCode.None &&
                  objInspect.WarningCount == 1 && objInspect.Capabilities == objCodec.Capabilities && objCodec.InspectCalls == 1,
                "S1: 已注册编解码器的检测报告应原样返回");

            // 只读格式（无 Write 能力）：写入在注册表层被拒绝，不调用编解码器 Write
            ModelWriteResult readonlyWrite = empty.Write(document, @"C:\out\a.obj");
            Check(!readonlyWrite.Success && readonlyWrite.ErrorCode == ModelErrorCode.UnsupportedCapability &&
                  objCodec.WriteCalls == 0,
                "S1: 未声明 Write 能力的编解码器写入应返回 UnsupportedCapability 且不调用其 Write");
            ModelWriteResult unknownExtWrite = empty.Write(document, @"C:\out\a.xyz");
            Check(!unknownExtWrite.Success && unknownExtWrite.ErrorCode == ModelErrorCode.UnsupportedFormat,
                "S1: 写入未注册扩展名应返回 UnsupportedFormat");

            // ---------- 能力差异：仅识别格式（Recognize-only） ----------
            var recognizeOnly = new StubModelCodec("fbx", new[] { ".fbx" }, ModelCapabilities.Recognize);
            empty.Register(recognizeOnly);
            Check(empty.TryGetByExtension(".fbx", out IModelCodec fbxFound) && ReferenceEquals(fbxFound, recognizeOnly) &&
                  !recognizeOnly.CanRead(".fbx") && !recognizeOnly.CanWrite(".fbx"),
                "S1: 仅声明 Recognize 的格式仍可按扩展名查到，但 CanRead/CanWrite 应为 false");
            ModelReadResult fbxRead = empty.Read(@"C:\models\a.fbx");
            Check(!fbxRead.Success && fbxRead.ErrorCode == ModelErrorCode.UnsupportedCapability && recognizeOnly.ReadCalls == 0,
                "S1: 仅识别格式读取应返回 UnsupportedCapability 且不调用 Read");
            ModelInspectionReport fbxInspect = empty.Inspect(@"C:\models\a.fbx");
            Check(!fbxInspect.InspectionSupported && fbxInspect.ErrorCode == ModelErrorCode.UnsupportedCapability &&
                  fbxInspect.Issues.Count == 1 && fbxInspect.Issues[0].Code == "inspection_not_supported" &&
                  recognizeOnly.InspectCalls == 0,
                "S1: 未声明 Inspect 能力的格式检测应返回不支持报告且不调用 Inspect");
            ModelWriteResult fbxWrite = empty.Write(document, @"C:\out\a.fbx");
            Check(!fbxWrite.Success && fbxWrite.ErrorCode == ModelErrorCode.UnsupportedCapability && recognizeOnly.WriteCalls == 0,
                "S1: 仅识别格式写入应返回 UnsupportedCapability 且不调用 Write");

            // ---------- 能力差异：可读可检测但不可写（无 Inspect 的另一格式） ----------
            var readNoInspect = new StubModelCodec("glb", new[] { ".glb" }, ModelCapabilities.Recognize | ModelCapabilities.Read | ModelCapabilities.Mesh);
            readNoInspect.ReadHandler = path => ModelReadResult.Succeeded(new ModelDocument("glb", readNoInspect.Capabilities, path));
            empty.Register(readNoInspect);
            ModelInspectionReport glbInspect = empty.Inspect(@"C:\models\a.glb");
            Check(!glbInspect.InspectionSupported && glbInspect.ErrorCode == ModelErrorCode.UnsupportedCapability &&
                  readNoInspect.InspectCalls == 0,
                "S1: 可读但未声明 Inspect 能力的格式，检测应返回 UnsupportedCapability 且不调用 Inspect");
            ModelReadResult glbRead = empty.Read(@"C:\models\a.glb");
            Check(glbRead.Success && readNoInspect.ReadCalls == 1 && glbRead.Report == null,
                "S1: 可读格式即使不生成检测报告也应能成功读取");

            // ---------- 能力差异：可写格式与选项透传 ----------
            var writeOnly = new StubModelCodec("dae", new[] { ".dae" }, ModelCapabilities.Recognize | ModelCapabilities.Write);
            writeOnly.WriteHandler = (doc, outPath, options) =>
            {
                writeOnly.LastWriteOptions = options;
                return ModelWriteResult.Succeeded(outPath, "written");
            };
            empty.Register(writeOnly);
            ModelReadResult daeRead = empty.Read(@"C:\models\a.dae");
            Check(!daeRead.Success && daeRead.ErrorCode == ModelErrorCode.UnsupportedCapability && writeOnly.ReadCalls == 0,
                "S1: 只声明 Write 能力的格式读取应返回 UnsupportedCapability 且不调用 Read");
            ModelWriteResult daeWrite = empty.Write(document, @"C:\out\a.dae");
            Check(daeWrite.Success && daeWrite.OutputPath == @"C:\out\a.dae" && writeOnly.WriteCalls == 1 &&
                  writeOnly.LastWriteOptions != null && !writeOnly.LastWriteOptions.AllowOverwrite,
                "S1: 可写格式应成功写入并收到非空默认选项（AllowOverwrite=false）");
            var overwriteOptions = new ModelWriteOptions { AllowOverwrite = true };
            ModelWriteResult daeOverwrite = empty.Write(document, @"C:\out\b.dae", overwriteOptions);
            Check(daeOverwrite.Success && ReferenceEquals(writeOnly.LastWriteOptions, overwriteOptions) &&
                  writeOnly.LastWriteOptions.AllowOverwrite,
                "S1: 自定义写入选项应原样透传给编解码器");
            Check(empty.Count == 4, "S1: 当前注册表应包含 4 个测试编解码器");

            // ---------- 能力声明与 CanRead 不一致：注册表应拒绝 ----------
            var inconsistentCodec = new StubModelCodec("stl", new[] { ".stl" }, ModelCapabilities.Read)
            {
                CanReadOverride = false
            };
            inconsistentCodec.ReadHandler = _ => throw new InvalidOperationException("should not be called");
            empty.Register(inconsistentCodec);
            ModelReadResult inconsistentRead = empty.Read("a.stl");
            Check(!inconsistentRead.Success && inconsistentRead.ErrorCode == ModelErrorCode.UnsupportedCapability &&
                  inconsistentCodec.ReadCalls == 0,
                "S1: 声明了 Read 能力但 CanRead 返回 false 时读取应返回 UnsupportedCapability 且不调用 Read");

            // ---------- 结果透传与异常兜底 ----------
            objCodec.ReadHandler = _ => ModelReadResult.Failed(ModelErrorCode.InvalidFormat, "缺少顶点");
            ModelReadResult passthroughFail = empty.Read("a.obj");
            Check(!passthroughFail.Success && passthroughFail.ErrorCode == ModelErrorCode.InvalidFormat &&
                  passthroughFail.Message == "缺少顶点" && objCodec.ReadCalls == 2,
                "S1: 编解码器返回的 Failed 结果应由注册表原样透传");

            objCodec.ReadHandler = _ => throw new InvalidOperationException("selftest read boom");
            ModelReadResult thrownRead = empty.Read("a.obj");
            Check(!thrownRead.Success && thrownRead.ErrorCode == ModelErrorCode.UnexpectedError &&
                  thrownRead.Message.Contains("InvalidOperationException") && thrownRead.Message.Contains("selftest read boom"),
                "S1: 编解码器 Read 抛出异常时注册表应兜底为 UnexpectedError 而不是向外抛出");
            objCodec.ReadHandler = _ => null;
            ModelReadResult nullRead = empty.Read("a.obj");
            Check(!nullRead.Success && nullRead.ErrorCode == ModelErrorCode.UnexpectedError &&
                  nullRead.Message.Contains("未返回读取结果"),
                "S1: 编解码器 Read 返回 null 时注册表应兜底为 UnexpectedError");

            objCodec.InspectHandler = _ => throw new InvalidOperationException("selftest inspect boom");
            ModelInspectionReport thrownInspect = empty.Inspect("a.obj");
            Check(!thrownInspect.InspectionSupported && thrownInspect.ErrorCode == ModelErrorCode.UnexpectedError &&
                  thrownInspect.HasErrors && thrownInspect.Summary.Contains("selftest inspect boom"),
                "S1: 编解码器 Inspect 抛出异常时注册表应返回 UnexpectedError 的不支持报告");
            objCodec.InspectHandler = _ => null;
            ModelInspectionReport nullInspect = empty.Inspect("a.obj");
            Check(!nullInspect.InspectionSupported && nullInspect.ErrorCode == ModelErrorCode.UnexpectedError &&
                  nullInspect.Summary.Contains("未返回检测报告"),
                "S1: 编解码器 Inspect 返回 null 时注册表应返回 UnexpectedError 的不支持报告");

            writeOnly.WriteHandler = (doc, outPath, options) => throw new InvalidOperationException("selftest write boom");
            ModelWriteResult thrownWrite = empty.Write(document, @"C:\out\c.dae");
            Check(!thrownWrite.Success && thrownWrite.ErrorCode == ModelErrorCode.UnexpectedError &&
                  thrownWrite.Message.Contains("InvalidOperationException") && thrownWrite.Message.Contains("selftest write boom"),
                "S1: 编解码器 Write 抛出异常时注册表应兜底为 UnexpectedError");
            writeOnly.WriteHandler = (doc, outPath, options) => null;
            ModelWriteResult nullWrite = empty.Write(document, @"C:\out\c.dae");
            Check(!nullWrite.Success && nullWrite.ErrorCode == ModelErrorCode.UnexpectedError &&
                  nullWrite.Message.Contains("未返回写入结果"),
                "S1: 编解码器 Write 返回 null 时注册表应兜底为 UnexpectedError");
            writeOnly.WriteHandler = (doc, outPath, options) => ModelWriteResult.Failed(ModelErrorCode.OutputFileExists, "输出已存在");
            ModelWriteResult passthroughWrite = empty.Write(document, @"C:\out\c.dae");
            Check(!passthroughWrite.Success && passthroughWrite.ErrorCode == ModelErrorCode.OutputFileExists &&
                  passthroughWrite.Message == "输出已存在",
                "S1: 编解码器返回的写入 Failed 结果应由注册表原样透传");
        }

        // ------------------------------------------------------------------ 第四阶段 S2 第一步：OBJ 只读解析原型
        private static void TestObjModelCodec()
        {
            var codec = new ObjModelCodec();
            Check(codec.FormatId == "obj" && codec.Extensions.Count == 1 && codec.Extensions[0] == ".obj",
                "S2: ObjModelCodec 的 FormatId 应为 obj 且声明扩展名 .obj");
            Check(codec.Capabilities.Has(ModelCapabilities.Recognize) &&
                  codec.Capabilities.Has(ModelCapabilities.Read) &&
                  codec.Capabilities.Has(ModelCapabilities.Inspect) &&
                  codec.Capabilities.Has(ModelCapabilities.Mesh) &&
                  codec.Capabilities.Has(ModelCapabilities.Normals) &&
                  codec.Capabilities.Has(ModelCapabilities.TexCoords) &&
                  codec.Capabilities.Has(ModelCapabilities.Materials) &&
                  codec.Capabilities.Has(ModelCapabilities.Hierarchy),
                "S2: OBJ 原型应声明 Recognize/Read/Inspect 与网格/法线/UV/材质/层级能力");
            Check(codec.Capabilities.Has(ModelCapabilities.Write) &&
                  !codec.Capabilities.Has(ModelCapabilities.Textures) &&
                  !codec.Capabilities.Has(ModelCapabilities.Skins) &&
                  !codec.Capabilities.Has(ModelCapabilities.Animations),
                "S2: OBJ 编解码器应声明 Write，但不得声明 Textures/Skins/Animations（不支持的导出内容）");
            Check(codec.CanRead(".obj") && codec.CanRead("OBJ") && codec.CanRead(" .Obj ") &&
                  !codec.CanRead(".fbx") && !codec.CanRead("") && !codec.CanRead(null) &&
                  codec.CanWrite(".obj") && codec.CanWrite("OBJ") && codec.CanWrite("obj") &&
                  !codec.CanWrite(".fbx") && !codec.CanWrite("") && !codec.CanWrite(null),
                "S2: CanRead/CanWrite 应只接受 .obj（大小写/空白兼容）");

            var registry = new ModelCodecRegistry();
            registry.Register(codec);
            Check(registry.Count == 1 &&
                  registry.TryGetByFormatId("obj", out IModelCodec foundById) && ReferenceEquals(foundById, codec) &&
                  registry.TryGetByExtension(".OBJ", out IModelCodec foundByExt) && ReferenceEquals(foundByExt, codec),
                "S2: ObjModelCodec 应可注册到 ModelCodecRegistry 并按格式/扩展名查到");

            // ---------- 基础解析：v/vt/vn/f 四种角点形式、o/g、mtllib/usemtl ----------
            string basicPath = ObjFixture("obj_basic.obj");
            ModelReadResult basic = registry.Read(basicPath);
            Check(basic.Success && basic.Document != null && basic.Document.SourceFormat == "obj" &&
                  basic.Document.SourcePath == Path.GetFullPath(basicPath) &&
                  basic.Document.Capabilities == codec.Capabilities,
                "S2: 基础 OBJ 应通过注册表读取成功并保留规范化路径与能力声明");
            ModelDocument basicDoc = basic.Document;
            Check(basicDoc != null && basicDoc.Meshes.Count == 1 && basicDoc.Meshes[0].Name == "obj_basic" &&
                  basicDoc.Meshes[0].Positions.Count == 4 && basicDoc.Meshes[0].TexCoords.Count == 4 &&
                  basicDoc.Meshes[0].Normals.Count == 1 && basicDoc.Meshes[0].Faces.Count == 4,
                "S2: 基础 OBJ 应解析出 1 个网格（4 顶点/4 UV/1 法线/4 面）");
            Check(basicDoc != null && basicDoc.Meshes[0].Positions[2].X == 1f && basicDoc.Meshes[0].Positions[2].Y == 1f &&
                  basicDoc.Meshes[0].TexCoords[3].X == 0f && basicDoc.Meshes[0].TexCoords[3].Y == 1f &&
                  basicDoc.Meshes[0].Normals[0].Z == 1f,
                "S2: 顶点/纹理坐标/法线数值应按源文件解析");
            ModelFace basicFace0 = basicDoc != null ? basicDoc.Meshes[0].Faces[0] : null;
            ModelFace basicFace1 = basicDoc != null ? basicDoc.Meshes[0].Faces[1] : null;
            ModelFace basicFace2 = basicDoc != null ? basicDoc.Meshes[0].Faces[2] : null;
            ModelFace basicFace3 = basicDoc != null ? basicDoc.Meshes[0].Faces[3] : null;
            Check(basicFace0 != null && SequenceEqual(basicFace0.PositionIndices, 0, 1, 2, 3) &&
                  SequenceEqual(basicFace0.TexCoordIndices, 0, 1, 2, 3) &&
                  SequenceEqual(basicFace0.NormalIndices, 0, 0, 0, 0) &&
                  basicFace0.MaterialIndex == 0 && basicFace0.NodeIndex == 1,
                "S2: v/vt/vn 四边形面应解析为 4 角点、材质 mat_front、节点 Front");
            Check(basicFace1 != null && SequenceEqual(basicFace1.PositionIndices, 0, 1, 2) &&
                  basicFace1.TexCoordIndices.Length == 0 && SequenceEqual(basicFace1.NormalIndices, 0, 0, 0) &&
                  basicFace1.MaterialIndex == 1 && basicFace1.NodeIndex == 2,
                "S2: v//vn 形式面应无 UV 索引并保留法线与材质/节点归属");
            Check(basicFace2 != null && SequenceEqual(basicFace2.PositionIndices, 0, 1, 2) &&
                  basicFace2.TexCoordIndices.Length == 0 && basicFace2.NormalIndices.Length == 0 &&
                  basicFace2.MaterialIndex == 1 && basicFace2.NodeIndex == 2,
                "S2: 纯 v 形式面应无 UV/法线索引");
            Check(basicFace3 != null && SequenceEqual(basicFace3.PositionIndices, 0, 1, 3) &&
                  SequenceEqual(basicFace3.TexCoordIndices, 0, 1, 3) &&
                  basicFace3.MaterialIndex == 0 && basicFace3.NodeIndex == 3,
                "S2: 第二个对象的 v/vt/vn 面应归属 SecondObject 节点");
            Check(basicDoc != null && basicDoc.Hierarchy.Count == 4 &&
                  basicDoc.Hierarchy[0].Name == "Cube" && basicDoc.Hierarchy[0].ParentIndex == -1 && basicDoc.Hierarchy[0].MeshIndex == 0 &&
                  basicDoc.Hierarchy[1].Name == "Front" && basicDoc.Hierarchy[1].ParentIndex == 0 &&
                  basicDoc.Hierarchy[2].Name == "Side" && basicDoc.Hierarchy[2].ParentIndex == 0 &&
                  basicDoc.Hierarchy[3].Name == "SecondObject" && basicDoc.Hierarchy[3].ParentIndex == -1,
                "S2: o 应映射为根节点，g 应映射为当前对象的子节点");
            Check(basicDoc != null && basicDoc.Materials.Count == 2 &&
                  basicDoc.Materials[0].Name == "mat_front" && basicDoc.Materials[1].Name == "mat_side" &&
                  basicDoc.MaterialLibraryReferences.Count == 2 &&
                  basicDoc.MaterialLibraryReferences[0] == "materials.mtl" &&
                  basicDoc.MaterialLibraryReferences[1] == "extra_library.mtl",
                "S2: usemtl 应映射为材质列表，mtllib 应保留全部材质库引用");
            Check(basicDoc != null && basicDoc.Warnings.Count == 0 &&
                  basic.Report != null && basic.Report.InspectionSupported && basic.Report.ErrorCode == ModelErrorCode.None &&
                  basic.Report.ErrorCount == 0 && basic.Report.WarningCount == 0 && basic.Report.IsClean &&
                  basic.Report.InfoCount == 1 && ContainsIssueCode(basic.Report, "mtl_not_parsed"),
                "S2: 基础 OBJ 不应产生警告，检测报告应注明未解析 MTL 内容（Info 不影响 IsClean）");

            // ---------- 负索引 ----------
            ModelReadResult negative = codec.Read(ObjFixture("obj_negative_indices.obj"));
            Check(negative.Success && negative.Document != null && negative.Document.Meshes[0].Faces.Count == 2 &&
                  SequenceEqual(negative.Document.Meshes[0].Faces[0].PositionIndices, 0, 1, 2, 3) &&
                  SequenceEqual(negative.Document.Meshes[0].Faces[0].TexCoordIndices, 0, 1, 2, 3) &&
                  SequenceEqual(negative.Document.Meshes[0].Faces[0].NormalIndices, 0, 0, 0, 0) &&
                  SequenceEqual(negative.Document.Meshes[0].Faces[1].PositionIndices, 0, 2, 3) &&
                  negative.Document.Meshes[0].Faces[1].TexCoordIndices.Length == 0 &&
                  SequenceEqual(negative.Document.Meshes[0].Faces[1].NormalIndices, 0, 0, 0),
                "S2: 负索引（v/vt/vn 与 v//vn）应解析为正确的 0 基下标");
            Check(negative.Document != null && negative.Document.Hierarchy.Count == 1 && negative.Document.Hierarchy[0].Name == "Negative" &&
                  negative.Document.Warnings.Count == 0,
                "S2: 负索引样例的 o 节点与警告状态应正确");

            // ---------- 多边形：保留原始顶点数量与顺序 ----------
            ModelReadResult polygon = codec.Read(ObjFixture("obj_polygon.obj"));
            Check(polygon.Success && polygon.Document != null && polygon.Document.Meshes[0].Faces.Count == 2,
                "S2: 多边形样例应解析出 2 个面（不做三角化）");
            ModelFace polyFace0 = polygon.Document != null ? polygon.Document.Meshes[0].Faces[0] : null;
            ModelFace polyFace1 = polygon.Document != null ? polygon.Document.Meshes[0].Faces[1] : null;
            Check(polyFace0 != null && polyFace0.PositionIndices.Length == 5 &&
                  SequenceEqual(polyFace0.PositionIndices, 0, 1, 2, 3, 4) &&
                  polyFace0.TexCoordIndices.Length == 0 && polyFace0.NormalIndices.Length == 0,
                "S2: 五边形面应保留 5 个顶点及原始顺序，不得三角化");
            Check(polyFace1 != null && polyFace1.PositionIndices.Length == 6 &&
                  SequenceEqual(polyFace1.PositionIndices, 0, 1, 2, 3, 4, 5) &&
                  SequenceEqual(polyFace1.TexCoordIndices, 0, 1, 2, 3, 4, 5) &&
                  polyFace1.NormalIndices.Length == 6,
                "S2: 六边形 v/vt/vn 面应保留 6 个角点及原始顺序");

            // ---------- 缺失属性与混合角点 ----------
            ModelReadResult missing = codec.Read(ObjFixture("obj_missing_attributes.obj"));
            Check(missing.Success && missing.Document != null && missing.Document.Meshes[0].Faces.Count == 4,
                "S2: 缺失属性样例应解析出 4 个面");
            if (missing.Document != null && missing.Document.Meshes[0].Faces.Count == 4)
            {
                var faces = missing.Document.Meshes[0].Faces;
                Check(faces[0].TexCoordIndices.Length == 0 && faces[0].NormalIndices.Length == 0,
                    "S2: 纯 v 面应无 UV/法线索引");
                Check(SequenceEqual(faces[1].TexCoordIndices, 0, 1, 0) && faces[1].NormalIndices.Length == 0,
                    "S2: v/vt 面应只有 UV 索引");
                Check(faces[2].TexCoordIndices.Length == 0 && SequenceEqual(faces[2].NormalIndices, 0, 0, 0),
                    "S2: v//vn 面应只有法线索引");
                Check(SequenceEqual(faces[3].TexCoordIndices, 0, -1, 0) &&
                      SequenceEqual(faces[3].NormalIndices, -1, 0, -1),
                    "S2: 同一面混合角点形式时缺失的 UV/法线索引应记为 -1，不得丢角点");
                Check(faces[0].NodeIndex == -1 && faces[0].MaterialIndex == -1,
                    "S2: 未声明 o/g/usemtl 的面节点与材质索引应为 -1");
            }

            // ---------- UTF-8 中文路径与中文名称 ----------
            string chinesePath = ObjFixture("obj_中文路径.obj");
            ModelReadResult chinese = registry.Read(chinesePath);
            Check(chinese.Success && chinese.Document != null &&
                  chinese.Document.Hierarchy.Count == 2 &&
                  chinese.Document.Hierarchy[0].Name == "中文对象" &&
                  chinese.Document.Hierarchy[1].Name == "中文分组" &&
                  chinese.Document.Hierarchy[1].ParentIndex == 0 &&
                  chinese.Document.Materials.Count == 1 && chinese.Document.Materials[0].Name == "中文材质" &&
                  chinese.Document.Meshes[0].Faces.Count == 1 &&
                  chinese.Document.Meshes[0].Faces[0].NodeIndex == 1 &&
                  chinese.Document.Meshes[0].Faces[0].MaterialIndex == 0 &&
                  chinese.Document.Warnings.Count == 0,
                "S2: UTF-8 中文路径、对象/分组/材质名称应无损解析");

            // ---------- 未知指令：忽略但记录警告 ----------
            ModelReadResult unknown = codec.Read(ObjFixture("obj_unknown_directives.obj"));
            Check(unknown.Success && unknown.Document != null && unknown.Document.Meshes[0].Faces.Count == 1 &&
                  unknown.Document.Warnings.Count == 4,
                "S2: 未知指令不应阻止有效几何解析，且应按指令聚合为 4 条警告");
            Check(unknown.Document != null && ContainsAll(string.Join("\n", unknown.Document.Warnings),
                    "「vp」", "「custom_directive」", "第 7 行", "s 指令启用了平滑组", "首次出现在第 5 行", "l 指令（线元素）", "首次出现在第 8 行"),
                "S2(P2-05): 未知指令警告应包含指令名/出现次数/首次行号，s 与 l 按保真分类单独呈现");
            Check(unknown.Report != null && unknown.Report.InspectionSupported && unknown.Report.WarningCount == 4 &&
                  unknown.Report.ErrorCount == 0 && !unknown.Report.IsClean &&
                  CountIssuesWithCode(unknown.Report, "unsupported_directive") == 2 &&
                  CountIssuesWithCode(unknown.Report, "unsupported_smoothing") == 1 &&
                  CountIssuesWithCode(unknown.Report, "unsupported_line_element") == 1 &&
                  CountIssuesWithCode(unknown.Report, "normalized_smoothing_off") == 1 &&
                  unknown.Report.TotalIssueCount == 5,
                "S2(P2-05): 未知指令按保真分类：vp/custom 为 unsupported_directive、s 1 为 unsupported_smoothing、l 为 unsupported_line_element、s off 为安全规范化 Info");

            // ---------- 额外分量（不静默丢弃） ----------
            ModelReadResult extras = codec.Read(ObjFixture("obj_unsupported_extras.obj"));
            Check(extras.Success && extras.Document != null &&
                  extras.Document.Meshes[0].Positions.Count == 3 &&
                  extras.Document.Meshes[0].Positions[1].X == 1f && extras.Document.Meshes[0].Positions[1].Y == 0f &&
                  extras.Document.Meshes[0].TexCoords.Count == 3 &&
                  extras.Document.Meshes[0].TexCoords[0].X == 0.5f && extras.Document.Meshes[0].TexCoords[0].Y == 0f &&
                  extras.Document.Meshes[0].TexCoords[1].X == 0.5f && extras.Document.Meshes[0].TexCoords[1].Y == 0.5f &&
                  extras.Document.Meshes[0].Normals[0].Z == 1f,
                "S2: 额外分量样例应保留 x/y/z、u/v 与 vn，并按默认规则补齐 vt 的 v=0");
            Check(extras.Document != null && extras.Document.Warnings.Count == 4 &&
                  ContainsAll(string.Join("\n", extras.Document.Warnings),
                      "v 指令包含超过 4 个分量（例如顶点颜色", "vt 指令仅包含 1 个分量", "vt 指令包含超过 2 个分量", "vn 指令包含超过 3 个数值") &&
                  extras.Report != null && extras.Report.WarningCount == 4 &&
                  CountIssuesWithCode(extras.Report, "unsupported_vertex_color") == 1 &&
                  CountIssuesWithCode(extras.Report, "normalized_vertex_w") == 1 &&
                  CountIssuesWithCode(extras.Report, "partial_component") == 1 &&
                  CountIssuesWithCode(extras.Report, "unsupported_component") == 2,
                "S2(P2-05): w=1 归为安全规范化 Info，顶点颜色/多余分量归为无法无损保留警告，不能静默丢弃");

            // ---------- Inspect 正常与错误 ----------
            ModelInspectionReport basicInspect = registry.Inspect(basicPath);
            Check(basicInspect.InspectionSupported && basicInspect.ErrorCode == ModelErrorCode.None &&
                  basicInspect.ErrorCount == 0 && basicInspect.WarningCount == 0 && basicInspect.InfoCount == 1 &&
                  basicInspect.IsClean,
                "S2: 基础 OBJ 的只读检测报告应支持检测且干净");

            // ---------- 非法文件与错误数值 ----------
            ExpectObjReadFailure(codec, "obj_empty.obj", ModelErrorCode.InvalidData, "为空");
            ExpectObjReadFailure(codec, "obj_invalid_index_out_of_range.obj", ModelErrorCode.InvalidFormat, "第 4 行", "顶点索引", "越界");
            ExpectObjReadFailure(codec, "obj_invalid_index_zero.obj", ModelErrorCode.InvalidFormat, "第 4 行", "索引 0 无效");
            ExpectObjReadFailure(codec, "obj_invalid_negative_index.obj", ModelErrorCode.InvalidFormat, "第 3 行", "越界");
            ExpectObjReadFailure(codec, "obj_invalid_missing_uv_target.obj", ModelErrorCode.InvalidFormat, "第 4 行", "纹理坐标索引", "越界");
            ExpectObjReadFailure(codec, "obj_truncated_face.obj", ModelErrorCode.InvalidFormat, "第 8 行", "格式非法", "缺少法线索引");
            ExpectObjReadFailure(codec, "obj_invalid_missing_component.obj", ModelErrorCode.InvalidFormat, "第 1 行", "至少需要 3 个数值");
            ExpectObjReadFailure(codec, "obj_invalid_face_too_few.obj", ModelErrorCode.InvalidFormat, "第 3 行", "至少需要 3 个顶点");
            ExpectObjReadFailure(codec, "obj_invalid_nan.obj", ModelErrorCode.InvalidFormat, "无效数值");
            ExpectObjReadFailure(codec, "obj_invalid_infinity.obj", ModelErrorCode.InvalidFormat, "无效数值");
            ExpectObjReadFailure(codec, "obj_invalid_number_format.obj", ModelErrorCode.InvalidFormat, "无效数值");

            ModelInspectionReport invalidInspect = codec.Inspect(ObjFixture("obj_invalid_index_out_of_range.obj"));
            Check(!invalidInspect.InspectionSupported && invalidInspect.ErrorCode == ModelErrorCode.InvalidFormat &&
                  invalidInspect.HasErrors && !invalidInspect.IsClean && invalidInspect.Summary.Contains("越界"),
                "S2: 非法索引文件的检测报告应标记检测失败并给出具体错误");
            ModelInspectionReport missingInspect = codec.Inspect(ObjFixture("obj_not_exist.obj"));
            Check(!missingInspect.InspectionSupported && missingInspect.ErrorCode == ModelErrorCode.FileNotFound &&
                  missingInspect.HasErrors && missingInspect.Summary.Contains("不存在"),
                "S2: 不存在文件的检测报告应返回 FileNotFound");
            ModelInspectionReport blankInspect = codec.Inspect(" ");
            Check(!blankInspect.InspectionSupported && blankInspect.ErrorCode == ModelErrorCode.InvalidPath,
                "S2: 空白路径的检测报告应返回 InvalidPath");
            ModelReadResult blankRead = codec.Read(" ");
            Check(!blankRead.Success && blankRead.ErrorCode == ModelErrorCode.InvalidPath,
                "S2: 空白路径读取应返回 InvalidPath");
            ModelReadResult missingRead = codec.Read(ObjFixture("obj_not_exist.obj"));
            Check(!missingRead.Success && missingRead.ErrorCode == ModelErrorCode.FileNotFound,
                "S2: 不存在文件读取应返回 FileNotFound");
            string objDir = Path.Combine(_dir, "obj");
            ModelReadResult dirRead = codec.Read(objDir);
            Check(!dirRead.Success && dirRead.ErrorCode == ModelErrorCode.InvalidPath,
                "S2: 目录路径读取应返回 InvalidPath");

            // ---------- NodeIndex / MaterialLibraryReferences 增量字段校验 ----------
            Check(Throws<ArgumentOutOfRangeException>(() =>
                {
                    var f = new ModelFace(new[] { 0, 1, 2 });
                    f.NodeIndex = -2;
                }),
                "S2: ModelFace.NodeIndex 小于 -1 应抛出 ArgumentOutOfRangeException");

            // ---------- 资源上限与编码错误（临时文件） ----------
            string tempDir = Path.Combine(Path.GetTempPath(), "asset-repair-obj-s2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // 超长行
                string longLinePath = Path.Combine(tempDir, "long_line.obj");
                File.WriteAllText(longLinePath, "v 0 0 0\nv " + new string('1', ObjModelCodec.MaxLineLength + 16) + "\n", new UTF8Encoding(false));
                ModelReadResult longLine = codec.Read(longLinePath);
                Check(!longLine.Success && longLine.ErrorCode == ModelErrorCode.LimitExceeded &&
                      longLine.Message.Contains("第 2 行") && longLine.Message.Contains("行长度超过解析上限"),
                    "S2: 超过单行长度上限应返回 LimitExceeded 并指出行号，不能无限分配内存");

                // 单面顶点数超限
                string hugeFacePath = Path.Combine(tempDir, "huge_face.obj");
                var faceLine = new StringBuilder("f");
                for (int i = 0; i <= ObjModelCodec.MaxVerticesPerFace; i++)
                {
                    faceLine.Append(" 1");
                }

                File.WriteAllText(hugeFacePath, faceLine.ToString() + "\n", new UTF8Encoding(false));
                ModelReadResult hugeFace = codec.Read(hugeFacePath);
                Check(!hugeFace.Success && hugeFace.ErrorCode == ModelErrorCode.LimitExceeded &&
                      hugeFace.Message.Contains("单面顶点数") && hugeFace.Message.Contains("超过解析上限"),
                    "S2: 单面顶点数超过上限应返回 LimitExceeded（在索引解析前即阻止）");

                // 文件大小超限（仅 SetLength，不实际写入 64MB 数据）
                string hugeFile = Path.Combine(tempDir, "huge_file.obj");
                using (var fs = new FileStream(hugeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.SetLength(ObjModelCodec.MaxFileSizeBytes + 1);
                }

                ModelReadResult hugeRead = codec.Read(hugeFile);
                Check(!hugeRead.Success && hugeRead.ErrorCode == ModelErrorCode.LimitExceeded &&
                      hugeRead.Message.Contains("文件过大") && hugeRead.Report != null &&
                      hugeRead.Report.ErrorCode == ModelErrorCode.LimitExceeded,
                    "S2: 超过文件大小上限应直接返回 LimitExceeded，不读取文件内容");

                // 顶点数超限（生成 MaxVertexCount + 1 行）
                string tooManyVertices = Path.Combine(tempDir, "too_many_vertices.obj");
                using (var writer = new StreamWriter(tooManyVertices, false, new UTF8Encoding(false)))
                {
                    for (int i = 0; i <= ObjModelCodec.MaxVertexCount; i++)
                    {
                        writer.Write("v 0 0 0\n");
                    }
                }

                ModelReadResult vertexLimit = codec.Read(tooManyVertices);
                Check(!vertexLimit.Success && vertexLimit.ErrorCode == ModelErrorCode.LimitExceeded &&
                      vertexLimit.Message.Contains("顶点数量超过解析上限"),
                    "S2: 顶点数量超过上限应返回 LimitExceeded");

                // 无效 UTF-8
                string badUtf8 = Path.Combine(tempDir, "bad_utf8.obj");
                File.WriteAllBytes(badUtf8, new byte[] { 0x76, 0x20, 0xFF, 0xFE, 0x0A });
                ModelReadResult badEncoding = codec.Read(badUtf8);
                Check(!badEncoding.Success && badEncoding.ErrorCode == ModelErrorCode.InvalidFormat &&
                      badEncoding.Message.Contains("UTF-8"),
                    "S2: 无效 UTF-8 字节序列应返回 InvalidFormat 并说明编码错误");

                // 被独占占用
                string lockedPath = Path.Combine(tempDir, "locked.obj");
                File.WriteAllText(lockedPath, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n", new UTF8Encoding(false));
                using (var hold = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    ModelReadResult locked = codec.Read(lockedPath);
                    Check(!locked.Success && locked.ErrorCode == ModelErrorCode.Unreadable,
                        "S2: 被独占占用的 OBJ 应返回 Unreadable");
                }
            }
            finally
            {
                try
                {
                    Directory.Delete(tempDir, true);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[ReaderSelfTest] S2 临时目录清理失败：" + ex.Message);
                }
            }
        }

        // ------------------------------------------------------------------ 第四阶段 S2 第二步：OBJ 写入与读写往返
        private static void TestObjModelCodecWrite()
        {
            var codec = new ObjModelCodec();
            string tempRoot = Path.Combine(Path.GetTempPath(), "asset-repair-obj-s2-write-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                // ---------- 真实夹具往返：导出 -> 重新读取，比较语义（不比较文本逐字节） ----------
                string basicDir = Path.Combine(tempRoot, "rt-basic");
                Directory.CreateDirectory(basicDir);
                string basicOutPath = Path.Combine(basicDir, "obj_basic_out.obj");
                ModelReadResult basicSrc = codec.Read(ObjFixture("obj_basic.obj"));
                ModelWriteResult basicWrite = codec.Write(basicSrc.Document, basicOutPath, ModelWriteOptions.Default);
                Check(basicSrc.Success && basicWrite.Success && basicWrite.ErrorCode == ModelErrorCode.None &&
                      basicWrite.OutputPath == Path.GetFullPath(basicOutPath) &&
                      File.Exists(basicOutPath) && basicWrite.Message.Contains("已导出 OBJ"),
                    $"S2-W: 基础 OBJ 应导出成功并返回实际输出路径，实际：{basicWrite.ErrorCode} / {basicWrite.Message}");
                ModelReadResult basicBack = basicWrite.Success ? codec.Read(basicOutPath) : null;
                Check(basicBack != null && basicBack.Success && SameObjSemantics(basicSrc.Document, basicBack.Document),
                    "S2-W: 基础 OBJ 导出后重新读取的几何/层级/材质语义应与原文档一致（含多个对象、分组、多个材质）");
                Check(basicWrite.Success && basicWrite.Message.Contains("原 mtllib 引用（2 个）未原样写回"),
                    "S2-W: 导出成功信息应说明原 mtllib 引用未原样写回");
                string basicOutText = basicWrite.Success ? File.ReadAllText(basicOutPath, Encoding.UTF8) : string.Empty;
                Check(basicOutText.Contains("mtllib obj_basic_out.mtl") &&
                      !basicOutText.Contains("materials.mtl") && !basicOutText.Contains("extra_library.mtl"),
                    "S2-W: 导出 OBJ 应引用本次生成的配套 MTL，不得无条件写回不存在的原 mtllib 引用");
                string basicMtlPath = Path.Combine(basicDir, "obj_basic_out.mtl");
                string basicMtlText = File.Exists(basicMtlPath) ? File.ReadAllText(basicMtlPath, Encoding.UTF8) : string.Empty;
                Check(basicMtlText.Contains("newmtl mat_front") && basicMtlText.Contains("newmtl mat_side") &&
                      basicMtlText.Contains("Kd "),
                    "S2-W: 文档含材质时应生成配套 MTL（仅 newmtl 与 Kd）");
                Check(NoTempFiles(basicDir), "S2-W: 基础 OBJ 导出后不应残留临时文件");

                string[] roundtripFixtures = { "obj_negative_indices.obj", "obj_polygon.obj", "obj_missing_attributes.obj" };
                foreach (string fixtureName in roundtripFixtures)
                {
                    string outDir = Path.Combine(tempRoot, "rt-" + fixtureName.Replace(".obj", string.Empty));
                    Directory.CreateDirectory(outDir);
                    string outPath = Path.Combine(outDir, fixtureName.Replace(".obj", "_out.obj"));
                    ModelReadResult src = codec.Read(ObjFixture(fixtureName));
                    ModelWriteResult wrote = codec.Write(src.Document, outPath, ModelWriteOptions.Default);
                    ModelReadResult back = wrote.Success ? codec.Read(outPath) : null;
                    Check(src.Success && wrote.Success && back != null && back.Success &&
                          SameObjSemantics(src.Document, back.Document) && NoTempFiles(outDir),
                        $"S2-W: {fixtureName} 导出后重新读取的语义应与原文档一致，实际：{wrote.ErrorCode} / {wrote.Message}");
                }

                // 负索引源文件写出时应统一为正索引（解析阶段已转为 0 基下标）
                string negativeOut = Path.Combine(tempRoot, "rt-obj_negative_indices", "obj_negative_indices_out.obj");
                bool negativeFaceLine = false;
                if (File.Exists(negativeOut))
                {
                    foreach (string line in File.ReadAllText(negativeOut, Encoding.UTF8).Split('\n'))
                    {
                        if (line.StartsWith("f ", StringComparison.Ordinal) && line.IndexOf('-') >= 0)
                        {
                            negativeFaceLine = true;
                        }
                    }
                }

                Check(File.Exists(negativeOut) && !negativeFaceLine,
                    "S2-W: 负索引解析为 0 基下标后，写出的面索引应统一为正索引且无索引错乱");

                // 多边形写出后仍保留原始角点数量与顺序
                string polygonOut = Path.Combine(tempRoot, "rt-obj_polygon", "obj_polygon_out.obj");
                ModelReadResult polygonBack = File.Exists(polygonOut) ? codec.Read(polygonOut) : null;
                Check(polygonBack != null && polygonBack.Success &&
                      polygonBack.Document.Meshes[0].Faces.Count == 2 &&
                      polygonBack.Document.Meshes[0].Faces[0].PositionIndices.Length == 5 &&
                      polygonBack.Document.Meshes[0].Faces[1].PositionIndices.Length == 6 &&
                      SequenceEqual(polygonBack.Document.Meshes[0].Faces[0].PositionIndices, 0, 1, 2, 3, 4),
                    "S2-W: 多边形写出后重新读取仍应保留 5/6 角点及原始顺序，不得被三角化");

                // ---------- 中文输出目录与中文文件名 ----------
                string chineseDir = Path.Combine(tempRoot, "中文 输出 目录");
                Directory.CreateDirectory(chineseDir);
                ModelReadResult chineseSrc = codec.Read(ObjFixture("obj_中文路径.obj"));
                string chineseOut = Path.Combine(chineseDir, "导出模型.obj");
                ModelWriteResult chineseWrite = codec.Write(chineseSrc.Document, chineseOut, ModelWriteOptions.Default);
                ModelReadResult chineseBack = chineseWrite.Success ? codec.Read(chineseOut) : null;
                Check(chineseWrite.Success && chineseBack != null && chineseBack.Success &&
                      SameObjSemantics(chineseSrc.Document, chineseBack.Document) &&
                      File.Exists(Path.Combine(chineseDir, "导出模型.mtl")) && NoTempFiles(chineseDir),
                    $"S2-W: 中文输出目录与中文文件名应可导出并保持名称，实际：{chineseWrite.ErrorCode} / {chineseWrite.Message}");

                // ---------- 自建文档：浮点精度、材质顺序（含未引用材质）、Kd 写出 ----------
                string constructedDir = Path.Combine(tempRoot, "constructed");
                Directory.CreateDirectory(constructedDir);
                var constructed = new ModelDocument("obj", codec.Capabilities);
                var cMesh = new ModelMesh { Name = "constructed" };
                cMesh.Positions.Add(new ModelVector3(1.2345678f, -2.3456788f, 3.456789f));
                cMesh.Positions.Add(new ModelVector3(0f, 0.1f, 0f));
                cMesh.Positions.Add(new ModelVector3(1000000f, 0.000001234567f, 42f));
                cMesh.TexCoords.Add(new ModelVector2(0.123456789f, 0.987654321f));
                cMesh.Normals.Add(new ModelVector3(0.33333334f, -0.6666667f, 0.5f));
                cMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 0, 0 }, new[] { 0, 0, 0 }, 2));
                constructed.Meshes.Add(cMesh);
                constructed.Materials.Add(new ModelMaterial { Name = "A" });
                constructed.Materials.Add(new ModelMaterial { Name = "B" }); // 未被任何面引用
                constructed.Materials.Add(new ModelMaterial { Name = "C", DiffuseColor = new ModelVector3(0.25f, 0.5f, 0.75f) });

                string cPath = Path.Combine(constructedDir, "constructed.obj");
                ModelWriteResult cWrite = codec.Write(constructed, cPath, ModelWriteOptions.Default);
                string cText = cWrite.Success ? File.ReadAllText(cPath, Encoding.UTF8) : string.Empty;
                int idxA = cText.IndexOf("usemtl A", StringComparison.Ordinal);
                int idxB = cText.IndexOf("usemtl B", StringComparison.Ordinal);
                int idxC = cText.IndexOf("usemtl C", StringComparison.Ordinal);
                Check(cWrite.Success && idxA >= 0 && idxB > idxA && idxC > idxB,
                    "S2-W: 应保留材质原始列表顺序（含未被面引用的材质），避免重新读取后材质顺序改变");
                ModelReadResult cBack = cWrite.Success ? codec.Read(cPath) : null;
                Check(cBack != null && cBack.Success && SameObjSemantics(constructed, cBack.Document) &&
                      cBack.Document.Meshes[0].Positions[0].X == 1.2345678f &&
                      cBack.Document.Meshes[0].Positions[2].Y == 0.000001234567f &&
                      cBack.Document.Meshes[0].TexCoords[0].Y == 0.987654321f &&
                      cBack.Document.Meshes[0].Normals[0].Y == -0.6666667f &&
                      cBack.Document.Materials[0].Name == "A" && cBack.Document.Materials[1].Name == "B" &&
                      cBack.Document.Materials[2].Name == "C" && cBack.Document.Meshes[0].Faces[0].MaterialIndex == 2,
                    "S2-W: 自建文档导出后应精确往返浮点数值、材质顺序与面材质引用");
                string cMtlPath = Path.Combine(constructedDir, "constructed.mtl");
                string cMtlText = File.Exists(cMtlPath) ? File.ReadAllText(cMtlPath, Encoding.UTF8) : string.Empty;
                Check(cMtlText.Contains("newmtl A") && cMtlText.Contains("newmtl B") && cMtlText.Contains("newmtl C") &&
                      cMtlText.Contains("Kd 0.25 0.5 0.75"),
                    "S2-W: 配套 MTL 应按材质顺序写出 newmtl 与 Kd");

                // ---------- 纹理引用：写入器不导出纹理，必须硬拒绝且不产生任何文件（P2-06 行为收紧） ----------
                string texDir = Path.Combine(tempRoot, "texture");
                Directory.CreateDirectory(texDir);
                var texDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh texMesh);
                texMesh.Faces.Clear();
                texMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, 0));
                texDoc.Materials.Add(new ModelMaterial { Name = "wood", DiffuseTextureIndex = 0 });
                texDoc.Textures.Add(new ModelTexture { Name = "diffuse", Path = "textures/wood.png" });
                string texOut = Path.Combine(texDir, "wood.obj");
                ModelWriteResult texWrite = codec.Write(texDoc, texOut, ModelWriteOptions.Default);
                Check(!texWrite.Success && texWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      texWrite.Message.Contains("纹理") && texWrite.Message.Contains("拒绝导出") &&
                      !File.Exists(texOut) && !File.Exists(Path.Combine(texDir, "wood.mtl")) &&
                      Directory.GetFiles(texDir).Length == 0,
                    "S2-W: 含纹理引用的文档必须被写入器硬拒绝（InvalidData），不生成 OBJ/MTL/临时文件，不静默丢失纹理");

                // 仅纹理列表非空（材质未引用）也必须拒绝；仅 DiffuseTextureIndex>=0（纹理列表为空）同样拒绝。
                var texListOnlyDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh texListMesh);
                texListMesh.Faces.Clear();
                texListMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, 0));
                texListOnlyDoc.Materials.Add(new ModelMaterial { Name = "wood", DiffuseTextureIndex = -1 });
                texListOnlyDoc.Textures.Add(new ModelTexture { Name = "unused_tex", Path = "textures/unused.png" });
                string texListOut = Path.Combine(texDir, "listonly.obj");
                ModelWriteResult texListWrite = codec.Write(texListOnlyDoc, texListOut, ModelWriteOptions.Default);
                Check(!texListWrite.Success && texListWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      texListWrite.Message.Contains("纹理") && !File.Exists(texListOut) &&
                      Directory.GetFiles(texDir).Length == 0,
                    "S2-W: 仅含纹理列表（无材质引用）的文档也必须被写入器拒绝，不生成任何文件");

                var texIndexOnlyDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh texIndexMesh);
                texIndexMesh.Faces.Clear();
                texIndexMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, 0));
                texIndexOnlyDoc.Materials.Add(new ModelMaterial { Name = "wood", DiffuseTextureIndex = 0 });
                string texIndexOut = Path.Combine(texDir, "indexonly.obj");
                ModelWriteResult texIndexWrite = codec.Write(texIndexOnlyDoc, texIndexOut, ModelWriteOptions.Default);
                Check(!texIndexWrite.Success && texIndexWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      texIndexWrite.Message.Contains("纹理") && !File.Exists(texIndexOut) &&
                      Directory.GetFiles(texDir).Length == 0,
                    "S2-W: 材质 DiffuseTextureIndex>=0（即使纹理列表为空）也必须被写入器拒绝，不生成任何文件");

                // ---------- 仅 mtllib 引用、无材质：不得写 mtllib，也不生成 MTL ----------
                string refsDir = Path.Combine(tempRoot, "refs");
                Directory.CreateDirectory(refsDir);
                var refsDoc = NewSimpleObjDocument(codec.Capabilities, out _);
                refsDoc.MaterialLibraryReferences.Add("old.mtl");
                refsDoc.MaterialLibraryReferences.Add("other.mtl");
                string refsOut = Path.Combine(refsDir, "norefs.obj");
                ModelWriteResult refsWrite = codec.Write(refsDoc, refsOut, ModelWriteOptions.Default);
                string refsText = refsWrite.Success ? File.ReadAllText(refsOut, Encoding.UTF8) : string.Empty;
                Check(refsWrite.Success && !refsText.Contains("mtllib") && !refsText.Contains("old.mtl") &&
                      refsWrite.Message.Contains("未写出 mtllib") &&
                      !File.Exists(Path.Combine(refsDir, "norefs.mtl")) && Directory.GetFiles(refsDir).Length == 1,
                    "S2-W: 文档无材质时不应写出 mtllib，避免引用不存在的材质库文件，并说明原引用未写回");

                // ---------- 异常输入与校验失败：明确错误码，不留下输出文件 ----------
                string errDir = Path.Combine(tempRoot, "errors");
                Directory.CreateDirectory(errDir);
                string errOut = Path.Combine(errDir, "invalid.obj");

                ModelWriteResult nullDocWrite = codec.Write(null, errOut, null);
                Check(!nullDocWrite.Success && nullDocWrite.ErrorCode == ModelErrorCode.InvalidData && !File.Exists(errOut),
                    "S2-W: null 文档应返回 InvalidData 且不创建文件");

                ModelWriteResult nullOptionsWrite = codec.Write(NewSimpleObjDocument(codec.Capabilities, out _), Path.Combine(errDir, "null_options.obj"), null);
                Check(nullOptionsWrite.Success && File.Exists(Path.Combine(errDir, "null_options.obj")),
                    "S2-W: options 为 null 时应按默认选项正常导出");

                var emptyDoc = new ModelDocument("obj", codec.Capabilities);
                ModelWriteResult emptyDocWrite = codec.Write(emptyDoc, errOut, ModelWriteOptions.Default);
                Check(!emptyDocWrite.Success && emptyDocWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      emptyDocWrite.Message.Contains("空") && !File.Exists(errOut),
                    "S2-W: 空文档（无网格）应返回 InvalidData 并拒绝导出");

                var emptyMeshDoc = new ModelDocument("obj", codec.Capabilities);
                emptyMeshDoc.Meshes.Add(new ModelMesh());
                ModelWriteResult emptyMeshWrite = codec.Write(emptyMeshDoc, errOut, ModelWriteOptions.Default);
                Check(!emptyMeshWrite.Success && emptyMeshWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      emptyMeshWrite.Message.Contains("没有顶点或面") && !File.Exists(errOut),
                    "S2-W: 空网格（无顶点/面无数据）应返回 InvalidData");

                var multiMeshDoc = NewSimpleObjDocument(codec.Capabilities, out _);
                multiMeshDoc.Meshes.Add(new ModelMesh());
                ModelWriteResult multiMeshWrite = codec.Write(multiMeshDoc, errOut, ModelWriteOptions.Default);
                Check(!multiMeshWrite.Success && multiMeshWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      multiMeshWrite.Message.Contains("单网格") && !File.Exists(errOut),
                    "S2-W: 多网格文档无法无损写出，应返回 InvalidData 并说明原因");

                var nanDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh nanMesh);
                nanMesh.Positions[0] = new ModelVector3(float.NaN, 0f, 0f);
                ModelWriteResult nanWrite = codec.Write(nanDoc, errOut, ModelWriteOptions.Default);
                Check(!nanWrite.Success && nanWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      nanWrite.Message.Contains("NaN") && !File.Exists(errOut),
                    "S2-W: 顶点含 NaN 应返回 InvalidData，不得写出无效 OBJ");

                var infDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh infMesh);
                infMesh.Normals.Add(new ModelVector3(float.PositiveInfinity, 0f, 0f));
                ModelWriteResult infWrite = codec.Write(infDoc, errOut, ModelWriteOptions.Default);
                Check(!infWrite.Success && infWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      infWrite.Message.Contains("Infinity") && !File.Exists(errOut),
                    "S2-W: 法线含 Infinity 应返回 InvalidData");

                var badIndexDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh badIndexMesh);
                badIndexMesh.Faces.Clear();
                badIndexMesh.Faces.Add(new ModelFace(new[] { 0, 1, 5 }));
                ModelWriteResult badIndexWrite = codec.Write(badIndexDoc, errOut, ModelWriteOptions.Default);
                Check(!badIndexWrite.Success && badIndexWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      badIndexWrite.Message.Contains("超出顶点列表范围") && !File.Exists(errOut),
                    "S2-W: 面顶点索引越界应返回 InvalidData");

                var dupMatDoc = NewSimpleObjDocument(codec.Capabilities, out _);
                dupMatDoc.Materials.Add(new ModelMaterial { Name = "dup" });
                dupMatDoc.Materials.Add(new ModelMaterial { Name = "dup" });
                ModelWriteResult dupMatWrite = codec.Write(dupMatDoc, errOut, ModelWriteOptions.Default);
                Check(!dupMatWrite.Success && dupMatWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      dupMatWrite.Message.Contains("重复") && !File.Exists(errOut),
                    "S2-W: 重复材质名（OBJ 按名称引用）应返回 InvalidData");

                var hashMatDoc = NewSimpleObjDocument(codec.Capabilities, out _);
                hashMatDoc.Materials.Add(new ModelMaterial { Name = "bad#name" });
                ModelWriteResult hashMatWrite = codec.Write(hashMatDoc, errOut, ModelWriteOptions.Default);
                Check(!hashMatWrite.Success && hashMatWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      hashMatWrite.Message.Contains("注释") && !File.Exists(errOut),
                    "S2-W: 含 '#' 的名称会被解析为注释，应返回 InvalidData");

                var badNodeNameDoc = NewSimpleObjDocument(codec.Capabilities, out _);
                badNodeNameDoc.Hierarchy.Add(new ModelNode { Name = "line1\nline2", ParentIndex = -1, MeshIndex = 0 });
                ModelWriteResult badNodeNameWrite = codec.Write(badNodeNameDoc, errOut, ModelWriteOptions.Default);
                Check(!badNodeNameWrite.Success && badNodeNameWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      badNodeNameWrite.Message.Contains("换行") && !File.Exists(errOut),
                    "S2-W: 节点名称含换行符应返回 InvalidData");

                var backtrackDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh backtrackMesh);
                backtrackDoc.Hierarchy.Add(new ModelNode { Name = "A", ParentIndex = -1, MeshIndex = 0 });
                backtrackDoc.Hierarchy.Add(new ModelNode { Name = "B", ParentIndex = -1, MeshIndex = 0 });
                backtrackMesh.Faces.Clear();
                backtrackMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }) { NodeIndex = 0 });
                backtrackMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }) { NodeIndex = 1 });
                backtrackMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }) { NodeIndex = 0 });
                ModelWriteResult backtrackWrite = codec.Write(backtrackDoc, errOut, ModelWriteOptions.Default);
                Check(!backtrackWrite.Success && backtrackWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      backtrackWrite.Message.Contains("回退") && !File.Exists(errOut),
                    "S2-W: 面节点归属回退到旧节点（OBJ o/g 无法无损表达）应返回 InvalidData");

                var matBacktrackDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh matBacktrackMesh);
                matBacktrackDoc.Materials.Add(new ModelMaterial { Name = "m" });
                matBacktrackMesh.Faces.Clear();
                matBacktrackMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, 0));
                matBacktrackMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, -1));
                ModelWriteResult matBacktrackWrite = codec.Write(matBacktrackDoc, errOut, ModelWriteOptions.Default);
                Check(!matBacktrackWrite.Success && matBacktrackWrite.ErrorCode == ModelErrorCode.InvalidData &&
                      matBacktrackWrite.Message.Contains("无材质面") && !File.Exists(errOut),
                    "S2-W: 已使用材质后又出现无材质面（OBJ 无恢复无材质状态指令）应返回 InvalidData");

                // ---------- 输出路径与源文件保护 ----------
                var pathDoc = NewSimpleObjDocument(codec.Capabilities, out _);
                ModelWriteResult emptyPathWrite = codec.Write(pathDoc, "  ", ModelWriteOptions.Default);
                Check(!emptyPathWrite.Success && emptyPathWrite.ErrorCode == ModelErrorCode.InvalidOutputPath,
                    "S2-W: 空白输出路径应返回 InvalidOutputPath");

                ModelWriteResult nonObjWrite = codec.Write(pathDoc, Path.Combine(tempRoot, "bad.fbx"), ModelWriteOptions.Default);
                Check(!nonObjWrite.Success && nonObjWrite.ErrorCode == ModelErrorCode.UnsupportedFormat && !File.Exists(Path.Combine(tempRoot, "bad.fbx")),
                    "S2-W: 非 .obj 输出路径应返回 UnsupportedFormat 且不创建文件");

                ModelWriteResult dirTargetWrite = codec.Write(pathDoc, errDir, ModelWriteOptions.Default);
                Check(!dirTargetWrite.Success && dirTargetWrite.ErrorCode == ModelErrorCode.InvalidOutputPath &&
                      dirTargetWrite.Message.Contains("目录"),
                    "S2-W: 输出路径指向目录应返回 InvalidOutputPath");

                ModelWriteResult missingDirWrite = codec.Write(pathDoc, Path.Combine(tempRoot, "no-such-dir", "a.obj"), ModelWriteOptions.Default);
                Check(!missingDirWrite.Success && missingDirWrite.ErrorCode == ModelErrorCode.InvalidOutputPath &&
                      missingDirWrite.Message.Contains("不存在"),
                    "S2-W: 输出目录不存在应返回 InvalidOutputPath");

                string spaceDir = Path.Combine(tempRoot, "space");
                Directory.CreateDirectory(spaceDir);
                var spaceDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh spaceMesh);
                spaceDoc.Materials.Add(new ModelMaterial { Name = "m" });
                spaceMesh.Faces.Clear();
                spaceMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, 0));
                ModelWriteResult spaceWrite = codec.Write(spaceDoc, Path.Combine(spaceDir, "has space.obj"), ModelWriteOptions.Default);
                Check(!spaceWrite.Success && spaceWrite.ErrorCode == ModelErrorCode.InvalidOutputPath &&
                      spaceWrite.Message.Contains("mtllib") && Directory.GetFiles(spaceDir).Length == 0,
                    "S2-W: 含空白字符的输出文件名在有材质时会产生无法重新解析的 mtllib，应明确拒绝");

                string protectDir = Path.Combine(tempRoot, "source with space");
                Directory.CreateDirectory(protectDir);
                string protectSource = Path.Combine(protectDir, "model.obj");
                File.WriteAllText(protectSource, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n", new UTF8Encoding(false));
                var protectDoc = NewSimpleObjDocument(codec.Capabilities, out _);
                protectDoc.SourcePath = protectSource;

                ModelWriteResult sameFileWrite = codec.Write(protectDoc, protectSource, new ModelWriteOptions { AllowOverwrite = true });
                Check(!sameFileWrite.Success && sameFileWrite.ErrorCode == ModelErrorCode.InvalidOutputPath &&
                      sameFileWrite.Message.Contains("相同") &&
                      File.ReadAllText(protectSource, Encoding.UTF8).Contains("f 1 2 3"),
                    "S2-W: 输出路径与源文件相同必须拒绝（即使 AllowOverwrite=true），源文件不得被修改");

                ModelWriteResult sameDirWrite = codec.Write(protectDoc, Path.Combine(protectDir, "other.obj"), ModelWriteOptions.Default);
                Check(!sameDirWrite.Success && sameDirWrite.ErrorCode == ModelErrorCode.InvalidOutputPath &&
                      sameDirWrite.Message.Contains("源目录") && !File.Exists(Path.Combine(protectDir, "other.obj")),
                    "S2-W: 输出到源文件所在目录必须拒绝，不得在原素材目录产生新文件");

                string protectSubDir = Path.Combine(protectDir, "sub");
                Directory.CreateDirectory(protectSubDir);
                ModelWriteResult subDirWrite = codec.Write(protectDoc, Path.Combine(protectSubDir, "out.obj"), ModelWriteOptions.Default);
                Check(!subDirWrite.Success && subDirWrite.ErrorCode == ModelErrorCode.InvalidOutputPath &&
                      subDirWrite.Message.Contains("源目录") && Directory.GetFiles(protectSubDir).Length == 0,
                    "S2-W: 输出到源文件子目录必须拒绝");

                ModelWriteResult fixtureSameWrite = codec.Write(basicSrc.Document, ObjFixture("obj_basic.obj"), new ModelWriteOptions { AllowOverwrite = true });
                Check(basicSrc.Success && !fixtureSameWrite.Success && fixtureSameWrite.ErrorCode == ModelErrorCode.InvalidOutputPath,
                    "S2-W: 解析自测试夹具的文档写回源文件路径必须被拒绝");

                // ---------- 已有文件覆盖策略 ----------
                string owDir = Path.Combine(tempRoot, "overwrite");
                Directory.CreateDirectory(owDir);
                string owPath = Path.Combine(owDir, "a.obj");
                ModelWriteResult owFirst = codec.Write(NewSimpleObjDocument(codec.Capabilities, out _), owPath, ModelWriteOptions.Default);
                string owFirstText = owFirst.Success ? File.ReadAllText(owPath, Encoding.UTF8) : string.Empty;
                ModelWriteResult owSecond = codec.Write(NewSimpleObjDocument(codec.Capabilities, out _), owPath, ModelWriteOptions.Default);
                Check(owFirst.Success && !owSecond.Success && owSecond.ErrorCode == ModelErrorCode.OutputFileExists &&
                      File.ReadAllText(owPath, Encoding.UTF8) == owFirstText,
                    "S2-W: 默认不允许覆盖已存在输出文件（OutputFileExists），已有文件内容保持不变");

                var owDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh owMesh);
                owMesh.Positions.Add(new ModelVector3(9f, 9f, 9f));
                ModelWriteResult owOverwrite = codec.Write(owDoc, owPath, new ModelWriteOptions { AllowOverwrite = true });
                ModelReadResult owBack = owOverwrite.Success ? codec.Read(owPath) : null;
                Check(owOverwrite.Success && owBack != null && owBack.Success &&
                      owBack.Document.Meshes[0].Positions.Count == 4 && NoTempFiles(owDir),
                    "S2-W: AllowOverwrite=true 时应成功覆盖并写入新内容，且不残留临时/备份文件");

                string mtlBlockDir = Path.Combine(tempRoot, "mtl-block");
                Directory.CreateDirectory(mtlBlockDir);
                string mtlBlockBase = Path.Combine(mtlBlockDir, "blocked");
                File.WriteAllText(mtlBlockBase + ".mtl", "existing mtl", new UTF8Encoding(false));
                var mtlBlockDoc = NewSimpleObjDocument(codec.Capabilities, out ModelMesh mtlBlockMesh);
                mtlBlockDoc.Materials.Add(new ModelMaterial { Name = "m" });
                mtlBlockMesh.Faces.Clear();
                mtlBlockMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, 0));
                ModelWriteResult mtlBlockWrite = codec.Write(mtlBlockDoc, mtlBlockBase + ".obj", ModelWriteOptions.Default);
                Check(!mtlBlockWrite.Success && mtlBlockWrite.ErrorCode == ModelErrorCode.OutputFileExists &&
                      !File.Exists(mtlBlockBase + ".obj") &&
                      File.ReadAllText(mtlBlockBase + ".mtl", Encoding.UTF8) == "existing mtl",
                    "S2-W: 配套 MTL 已存在且未允许覆盖时应拒绝导出，不产生 OBJ 也不改动已有 MTL");

                // ---------- 提交阶段 IO 失败（真实文件占用）：回滚且不留半成品 ----------
                string lockDir = Path.Combine(tempRoot, "locked");
                Directory.CreateDirectory(lockDir);
                string lockPath = Path.Combine(lockDir, "locked.obj");
                File.WriteAllText(lockPath, "ORIGINAL", new UTF8Encoding(false));
                ModelWriteResult lockWrite;
                using (var hold = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    lockWrite = codec.Write(NewSimpleObjDocument(codec.Capabilities, out _), lockPath, new ModelWriteOptions { AllowOverwrite = true });
                }

                Check(!lockWrite.Success && lockWrite.ErrorCode == ModelErrorCode.IoError &&
                      File.ReadAllText(lockPath, Encoding.UTF8) == "ORIGINAL" &&
                      Directory.GetFiles(lockDir).Length == 1 && NoTempFiles(lockDir),
                    "S2-W: 输出文件被占用导致提交失败时应返回 IoError、保留原文件，且不残留临时/备份文件");

                // ---------- 通过 ModelCodecRegistry 分派写入 ----------
                var registry = new ModelCodecRegistry();
                registry.Register(codec);
                string regDir = Path.Combine(tempRoot, "registry");
                Directory.CreateDirectory(regDir);
                string regOut = Path.Combine(regDir, "via_registry.obj");
                ModelWriteResult regWrite = registry.Write(basicSrc.Document, regOut, ModelWriteOptions.Default);
                Check(regWrite.Success && File.Exists(regOut) && File.Exists(Path.Combine(regDir, "via_registry.mtl")) &&
                      NoTempFiles(regDir),
                    $"S2-W: 通过 ModelCodecRegistry.Write 应分派到 ObjModelCodec 并成功导出，实际：{regWrite.ErrorCode} / {regWrite.Message}");

                // 错误用例输出路径始终未被创建
                Check(!File.Exists(errOut), "S2-W: 所有校验失败用例都不得在输出路径留下文件");
            }
            finally
            {
                try
                {
                    Directory.Delete(tempRoot, true);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[ReaderSelfTest] S2 写入临时目录清理失败：" + ex.Message);
                }
            }
        }

        private static ModelDocument NewSimpleObjDocument(ModelCapabilities capabilities, out ModelMesh mesh)
        {
            var document = new ModelDocument("obj", capabilities);
            mesh = new ModelMesh { Name = "simple" };
            mesh.Positions.Add(new ModelVector3(0f, 0f, 0f));
            mesh.Positions.Add(new ModelVector3(1f, 0f, 0f));
            mesh.Positions.Add(new ModelVector3(0f, 1f, 0f));
            mesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }));
            document.Meshes.Add(mesh);
            return document;
        }

        private static bool NoTempFiles(string directory)
        {
            foreach (string file in Directory.GetFiles(directory))
            {
                string name = Path.GetFileName(file);
                if (name.IndexOf(".tmp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf(".bak-", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// OBJ 语义对比：几何数值（精确相等）、面索引与顺序、节点/材质名称与顺序、面归属与材质引用。
        /// 不比较：网格名称（输出后由输出文件名决定）、材质 Kd（读取器不解析 MTL）、纹理引用、mtllib 引用与警告。
        /// </summary>
        private static bool SameObjSemantics(ModelDocument expected, ModelDocument actual)
        {
            if (expected == null || actual == null)
            {
                return false;
            }

            if (expected.Meshes.Count != actual.Meshes.Count ||
                expected.Hierarchy.Count != actual.Hierarchy.Count ||
                expected.Materials.Count != actual.Materials.Count)
            {
                return false;
            }

            for (int i = 0; i < expected.Hierarchy.Count; i++)
            {
                ModelNode a = expected.Hierarchy[i];
                ModelNode b = actual.Hierarchy[i];
                if (a == null || b == null || a.Name != b.Name || a.ParentIndex != b.ParentIndex || a.MeshIndex != b.MeshIndex)
                {
                    return false;
                }
            }

            for (int i = 0; i < expected.Materials.Count; i++)
            {
                ModelMaterial a = expected.Materials[i];
                ModelMaterial b = actual.Materials[i];
                if (a == null || b == null || a.Name != b.Name)
                {
                    return false;
                }

                if (b.DiffuseTextureIndex != -1)
                {
                    return false;
                }
            }

            for (int mi = 0; mi < expected.Meshes.Count; mi++)
            {
                ModelMesh a = expected.Meshes[mi];
                ModelMesh b = actual.Meshes[mi];
                if (a == null || b == null ||
                    a.Positions.Count != b.Positions.Count ||
                    a.TexCoords.Count != b.TexCoords.Count ||
                    a.Normals.Count != b.Normals.Count ||
                    a.Faces.Count != b.Faces.Count)
                {
                    return false;
                }

                for (int i = 0; i < a.Positions.Count; i++)
                {
                    ModelVector3 p = a.Positions[i];
                    ModelVector3 q = b.Positions[i];
                    if (p.X != q.X || p.Y != q.Y || p.Z != q.Z)
                    {
                        return false;
                    }
                }

                for (int i = 0; i < a.TexCoords.Count; i++)
                {
                    ModelVector2 p = a.TexCoords[i];
                    ModelVector2 q = b.TexCoords[i];
                    if (p.X != q.X || p.Y != q.Y)
                    {
                        return false;
                    }
                }

                for (int i = 0; i < a.Normals.Count; i++)
                {
                    ModelVector3 p = a.Normals[i];
                    ModelVector3 q = b.Normals[i];
                    if (p.X != q.X || p.Y != q.Y || p.Z != q.Z)
                    {
                        return false;
                    }
                }

                for (int fi = 0; fi < a.Faces.Count; fi++)
                {
                    ModelFace fa = a.Faces[fi];
                    ModelFace fb = b.Faces[fi];
                    if (fa == null || fb == null ||
                        fa.MaterialIndex != fb.MaterialIndex || fa.NodeIndex != fb.NodeIndex ||
                        !SequenceEqual(fa.PositionIndices, fb.PositionIndices) ||
                        !SequenceEqual(fa.TexCoordIndices, fb.TexCoordIndices) ||
                        !SequenceEqual(fa.NormalIndices, fb.NormalIndices))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        // ------------------------------------------------------------------ 第四阶段 S2 第三步：OBJ 只读语义检测
        private static void TestObjSemanticInspect()
        {
            var codec = new ObjModelCodec();
            var registry = new ModelCodecRegistry();
            registry.Register(codec);

            // ---------- 干净完整模型：0 错误 0 警告，仅 mtl_not_parsed Info ----------
            string cleanPath = ObjInspectFixture("inspect_clean.obj");
            ModelInspectionReport clean = registry.Inspect(cleanPath);
            Check(clean.InspectionSupported && clean.ErrorCode == ModelErrorCode.None &&
                  clean.ErrorCount == 0 && clean.WarningCount == 0 && clean.InfoCount == 1 &&
                  clean.Issues.Count == 1 && clean.IsClean && ContainsIssueCode(clean, "mtl_not_parsed"),
                "S2-I: 干净完整 OBJ 的 Inspect 应为 0 错误 0 警告、仅 1 条 mtl_not_parsed Info 且 IsClean");
            ModelReadResult cleanRead = codec.Read(cleanPath);
            Check(cleanRead.Success && cleanRead.Report != null && cleanRead.Report.Issues.Count == 1 &&
                  cleanRead.Report.WarningCount == 0 && cleanRead.Report.IsClean,
                "S2-I: Read 的解析阶段报告应保持原有契约（仅解析警告/Info），不混入语义检测问题");

            // ---------- 缺失法线/纹理坐标：模型级 Warning，不是 Error ----------
            string missingPath = ObjInspectFixture("inspect_missing_attributes.obj");
            ModelInspectionReport missing = codec.Inspect(missingPath);
            Check(missing.InspectionSupported && missing.ErrorCount == 0 && missing.WarningCount == 2 &&
                  missing.InfoCount == 0 && !missing.IsClean &&
                  HasIssue(missing, "missing_normals", ModelIssueSeverity.Warning, "网格 #0") &&
                  HasIssue(missing, "missing_texcoords", ModelIssueSeverity.Warning, "网格 #0") &&
                  missing.Summary.Contains("警告 2"),
                "S2-I: 整体缺少 vn/vt 应各报 1 条 Warning（缺失属性不得视为 Error 或未解析）");
            ModelReadResult missingRead = codec.Read(missingPath);
            Check(missingRead.Success && missingRead.Report != null && missingRead.Report.WarningCount == 0,
                "S2-I: 缺失属性由 Inspect 语义检测报告，Read 解析报告保持 0 警告");

            // ---------- 退化面：重复顶点索引 + 共线零面积 ----------
            ModelInspectionReport degenerate = codec.Inspect(ObjInspectFixture("inspect_degenerate_faces.obj"));
            Check(degenerate.InspectionSupported && degenerate.ErrorCount == 0 && degenerate.WarningCount == 2 &&
                  CountIssuesWithCode(degenerate, "degenerate_face") == 1 &&
                  CountIssuesWithCode(degenerate, "zero_area_face") == 1 &&
                  HasIssue(degenerate, "degenerate_face", ModelIssueSeverity.Warning, "面 #0") &&
                  HasIssue(degenerate, "zero_area_face", ModelIssueSeverity.Warning, "面 #1"),
                "S2-I: 重复索引面应报 degenerate_face（面 #0），共线零面积面应报 zero_area_face（面 #1）");

            // ---------- 重复顶点坐标 ----------
            ModelInspectionReport dupVertex = codec.Inspect(ObjInspectFixture("inspect_duplicate_vertex.obj"));
            Check(dupVertex.InspectionSupported && dupVertex.ErrorCount == 0 && dupVertex.WarningCount == 1 &&
                  HasIssue(dupVertex, "duplicate_vertex", ModelIssueSeverity.Warning, "顶点 #3") &&
                  IssueMessageContains(dupVertex, "duplicate_vertex", "顶点 #0"),
                "S2-I: 重复顶点坐标应报 1 条 duplicate_vertex Warning 并指向首次出现的顶点 #0（0 基下标）");

            // ---------- 零长度法线 ----------
            ModelInspectionReport zeroNormal = codec.Inspect(ObjInspectFixture("inspect_zero_normal.obj"));
            Check(zeroNormal.InspectionSupported && zeroNormal.ErrorCount == 0 && zeroNormal.WarningCount == 1 &&
                  HasIssue(zeroNormal, "zero_normal", ModelIssueSeverity.Warning, "法线 #0"),
                "S2-I: 零长度法线应报 zero_normal Warning");

            // ---------- 异常有限浮点（超大坐标） ----------
            ModelInspectionReport extreme = codec.Inspect(ObjInspectFixture("inspect_extreme_coordinate.obj"));
            Check(extreme.InspectionSupported && extreme.ErrorCount == 0 && extreme.WarningCount == 1 &&
                  HasIssue(extreme, "extreme_coordinate", ModelIssueSeverity.Warning, "顶点 #0") &&
                  IssueMessageContains(extreme, "extreme_coordinate", "1e15"),
                "S2-I: 坐标绝对值超过 1e15 的有限顶点应报 extreme_coordinate Warning");

            // ---------- 未使用顶点/UV/法线/材质 ----------
            ModelInspectionReport unused = codec.Inspect(ObjInspectFixture("inspect_unused_data.obj"));
            Check(unused.InspectionSupported && unused.ErrorCount == 0 && unused.WarningCount == 0 &&
                  unused.InfoCount == 5 && unused.IsClean &&
                  HasIssue(unused, "unused_vertex", ModelIssueSeverity.Info, "顶点 #3") &&
                  HasIssue(unused, "unused_texcoord", ModelIssueSeverity.Info, "纹理坐标 #3") &&
                  HasIssue(unused, "unused_normal", ModelIssueSeverity.Info, "法线 #1") &&
                  HasIssue(unused, "unused_material", ModelIssueSeverity.Info, "材质 #0「unused_mat」") &&
                  ContainsIssueCode(unused, "mtl_not_parsed"),
                "S2-I: 未使用顶点/UV/法线/材质应各报 1 条 Info；仅有 Info 时 IsClean 仍为 true");

            // ---------- 材质一致性 ----------
            ModelInspectionReport noMtllib = codec.Inspect(ObjInspectFixture("inspect_material_no_mtllib.obj"));
            Check(noMtllib.InspectionSupported && noMtllib.ErrorCount == 0 && noMtllib.WarningCount == 0 &&
                  noMtllib.InfoCount == 1 && noMtllib.IsClean &&
                  HasIssue(noMtllib, "materials_without_mtllib", ModelIssueSeverity.Info, "材质 #0「mat_a」"),
                "S2-I: 使用 usemtl 但未声明 mtllib 应报 materials_without_mtllib Info");

            ModelInspectionReport faceMix = codec.Inspect(ObjInspectFixture("inspect_material_face_mix.obj"));
            Check(faceMix.InspectionSupported && faceMix.ErrorCount == 0 && faceMix.WarningCount == 0 &&
                  faceMix.InfoCount == 2 && faceMix.IsClean &&
                  CountIssuesWithCode(faceMix, "face_without_material") == 1 &&
                  HasIssue(faceMix, "face_without_material", ModelIssueSeverity.Info, "面 #0") &&
                  ContainsIssueCode(faceMix, "mtl_not_parsed") &&
                  !ContainsIssueCode(faceMix, "unused_material"),
                "S2-I: usemtl 之前的面应报 face_without_material Info，且已用材质不应误报 unused_material");

            ModelInspectionReport mtllibUnused = codec.Inspect(ObjInspectFixture("inspect_mtllib_unused.obj"));
            Check(mtllibUnused.InspectionSupported && mtllibUnused.ErrorCount == 0 && mtllibUnused.WarningCount == 0 &&
                  mtllibUnused.InfoCount == 2 && mtllibUnused.IsClean &&
                  HasIssue(mtllibUnused, "mtllib_without_materials", ModelIssueSeverity.Info, "材质库引用「unused_lib.mtl」") &&
                  ContainsIssueCode(mtllibUnused, "mtl_not_parsed"),
                "S2-I: 声明 mtllib 但未使用任何材质应报 mtllib_without_materials Info");

            // ---------- 对象/分组一致性 ----------
            ModelInspectionReport nodes = codec.Inspect(ObjInspectFixture("inspect_nodes.obj"));
            Check(nodes.InspectionSupported && nodes.ErrorCount == 0 && nodes.WarningCount == 0 &&
                  nodes.InfoCount == 2 && nodes.IsClean &&
                  CountIssuesWithCode(nodes, "empty_node") == 1 &&
                  HasIssue(nodes, "empty_node", ModelIssueSeverity.Info, "节点 #2「Empty」") &&
                  CountIssuesWithCode(nodes, "duplicate_node_name") == 1 &&
                  HasIssue(nodes, "duplicate_node_name", ModelIssueSeverity.Info, "节点 #4「Dup」"),
                "S2-I: 空节点（含子节点判定）与同级重名节点应各报 1 条 Info，父对象不因分组持有面而误报");

            ModelInspectionReport orphanNode = codec.Inspect(ObjInspectFixture("inspect_face_without_node.obj"));
            Check(orphanNode.InspectionSupported && orphanNode.ErrorCount == 0 && orphanNode.WarningCount == 0 &&
                  orphanNode.InfoCount == 1 && orphanNode.IsClean &&
                  HasIssue(orphanNode, "face_without_node", ModelIssueSeverity.Info, "面 #0"),
                "S2-I: 已声明对象/分组后仍存在未归属节点的面应报 face_without_node Info");

            // ---------- 无面数据 ----------
            ModelInspectionReport noFaces = codec.Inspect(ObjInspectFixture("inspect_no_faces.obj"));
            Check(noFaces.InspectionSupported && noFaces.ErrorCount == 0 && noFaces.WarningCount == 1 &&
                  noFaces.InfoCount == 0 &&
                  HasIssue(noFaces, "no_faces", ModelIssueSeverity.Warning, "网格 #0") &&
                  !ContainsIssueCode(noFaces, "unused_vertex") &&
                  !ContainsIssueCode(noFaces, "missing_normals"),
                "S2-I: 只有顶点没有面应报 no_faces Warning，且不重复刷 unused/missing 问题");

            // ---------- 非法索引 / 异常浮点 / 畸形文件：致命解析错误带具体问题代码与行号 ----------
            ModelInspectionReport badIndex = codec.Inspect(ObjFixture("obj_invalid_index_out_of_range.obj"));
            Check(!badIndex.InspectionSupported && badIndex.ErrorCode == ModelErrorCode.InvalidFormat &&
                  badIndex.ErrorCount == 1 && HasIssue(badIndex, "invalid_index", ModelIssueSeverity.Error, "line 4") &&
                  IssueMessageContains(badIndex, "invalid_index", "越界"),
                "S2-I: 越界顶点索引的 Inspect 应返回 Error(invalid_index) 并定位 line 4");

            ModelInspectionReport zeroIndex = codec.Inspect(ObjFixture("obj_invalid_index_zero.obj"));
            Check(HasIssue(zeroIndex, "invalid_index", ModelIssueSeverity.Error, "line 4") &&
                  IssueMessageContains(zeroIndex, "invalid_index", "索引 0 无效"),
                "S2-I: 索引 0 应返回 Error(invalid_index) 并定位 line 4");

            ModelInspectionReport negativeIndex = codec.Inspect(ObjFixture("obj_invalid_negative_index.obj"));
            Check(HasIssue(negativeIndex, "invalid_index", ModelIssueSeverity.Error, "line 3") &&
                  IssueMessageContains(negativeIndex, "invalid_index", "越界"),
                "S2-I: 负索引越界应返回 Error(invalid_index) 并定位 line 3");

            ModelInspectionReport missingUvTarget = codec.Inspect(ObjFixture("obj_invalid_missing_uv_target.obj"));
            Check(HasIssue(missingUvTarget, "invalid_index", ModelIssueSeverity.Error, "line 4") &&
                  IssueMessageContains(missingUvTarget, "invalid_index", "纹理坐标索引"),
                "S2-I: 引用未定义的纹理坐标应返回 Error(invalid_index) 并指出纹理坐标索引");

            ModelInspectionReport badNan = codec.Inspect(ObjFixture("obj_invalid_nan.obj"));
            Check(HasIssue(badNan, "invalid_float", ModelIssueSeverity.Error, "line 1") &&
                  IssueMessageContains(badNan, "invalid_float", "NaN"),
                "S2-I: NaN 顶点应返回 Error(invalid_float) 并定位 line 1");

            ModelInspectionReport badInf = codec.Inspect(ObjFixture("obj_invalid_infinity.obj"));
            Check(HasIssue(badInf, "invalid_float", ModelIssueSeverity.Error, "line 1") &&
                  IssueMessageContains(badInf, "invalid_float", "Infinity"),
                "S2-I: 溢出为 Infinity 的数值应返回 Error(invalid_float)");

            ModelInspectionReport badNumber = codec.Inspect(ObjFixture("obj_invalid_number_format.obj"));
            Check(HasIssue(badNumber, "invalid_float", ModelIssueSeverity.Error, "line 1"),
                "S2-I: 非数字文本应返回 Error(invalid_float)");

            ModelInspectionReport truncated = codec.Inspect(ObjFixture("obj_truncated_face.obj"));
            Check(HasIssue(truncated, "invalid_face", ModelIssueSeverity.Error, "line 8") &&
                  IssueMessageContains(truncated, "invalid_face", "格式非法"),
                "S2-I: 截断的面角点应返回 Error(invalid_face) 并定位 line 8");

            ModelInspectionReport tooFew = codec.Inspect(ObjFixture("obj_invalid_face_too_few.obj"));
            Check(HasIssue(tooFew, "invalid_format", ModelIssueSeverity.Error, "line 3") &&
                  IssueMessageContains(tooFew, "invalid_format", "至少需要 3 个顶点"),
                "S2-I: 少于 3 个角点的面应返回 Error(invalid_format) 并定位 line 3");

            ModelInspectionReport missingComponent = codec.Inspect(ObjFixture("obj_invalid_missing_component.obj"));
            Check(HasIssue(missingComponent, "invalid_format", ModelIssueSeverity.Error, "line 1") &&
                  IssueMessageContains(missingComponent, "invalid_format", "至少需要 3 个数值"),
                "S2-I: 缺少分量的 v 指令应返回 Error(invalid_format) 并定位 line 1");

            ModelInspectionReport emptyFile = codec.Inspect(ObjFixture("obj_empty.obj"));
            Check(!emptyFile.InspectionSupported && emptyFile.ErrorCode == ModelErrorCode.InvalidData &&
                  HasIssue(emptyFile, "empty_file", ModelIssueSeverity.Error, ""),
                "S2-I: 空文件（0 字节）的 Inspect 应返回 Error(empty_file)");

            ModelInspectionReport missingFile = codec.Inspect(ObjFixture("obj_not_exist.obj"));
            Check(!missingFile.InspectionSupported && missingFile.ErrorCode == ModelErrorCode.FileNotFound &&
                  HasIssue(missingFile, "file_not_found", ModelIssueSeverity.Error, ""),
                "S2-I: 不存在文件的 Inspect 应返回 Error(file_not_found)");

            ModelInspectionReport blankPath = codec.Inspect(" ");
            Check(!blankPath.InspectionSupported && blankPath.ErrorCode == ModelErrorCode.InvalidPath &&
                  HasIssue(blankPath, "invalid_path", ModelIssueSeverity.Error, ""),
                "S2-I: 空白路径的 Inspect 应返回 Error(invalid_path)");

            // ---------- 报告条数上限：同类问题超过 100 时合并为 issue_limit_reached ----------
            string tempDir = Path.Combine(Path.GetTempPath(), "asset-repair-obj-inspect-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string capPath = Path.Combine(tempDir, "many_unused.obj");
                var builder = new StringBuilder();
                builder.AppendLine("v 0 0 0");
                builder.AppendLine("v 1 0 0");
                builder.AppendLine("v 0 1 0");
                for (int i = 0; i < 105; i++)
                {
                    builder.Append("v ").Append(10 + i).Append(" 2 3\n");
                }

                builder.AppendLine("vt 0 0");
                builder.AppendLine("vn 0 0 1");
                builder.AppendLine("f 1/1/1 2/1/1 3/1/1");
                File.WriteAllText(capPath, builder.ToString(), new UTF8Encoding(false));

                ModelInspectionReport capped = codec.Inspect(capPath);
                int unusedCount = CountIssuesWithCode(capped, "unused_vertex");
                int overflowCount = CountIssuesWithCode(capped, "issue_limit_reached");
                Check(capped.InspectionSupported && capped.ErrorCount == 0 && capped.WarningCount == 0 &&
                      unusedCount == 100 && overflowCount == 1 &&
                      HasIssue(capped, "issue_limit_reached", ModelIssueSeverity.Info, "顶点 #103") &&
                      IssueMessageContains(capped, "issue_limit_reached", "共 105 个") &&
                      IssueMessageContains(capped, "issue_limit_reached", "另有 5 个"),
                    $"S2-I: 同类问题超过 100 条时应限制为 100 条并追加 issue_limit_reached（实际 unused={unusedCount}, overflow={overflowCount}）");
            }
            finally
            {
                try
                {
                    Directory.Delete(tempDir, true);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[ReaderSelfTest] S2 检测临时目录清理失败：" + ex.Message);
                }
            }
        }

        private static void TestModelInspectionService()
        {
            var registry = new ModelCodecRegistry();
            registry.Register(new ObjModelCodec());
            var recheck = new AssetFileRecheckService();
            var logging = new LoggingService();
            string tempDir = Path.Combine(Path.GetTempPath(), "asset-repair-s2-ui-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string cleanPath = CopyFixture("inspect_clean.obj", tempDir, "clean.obj");
                string warnPath = CopyFixture("inspect_missing_attributes.obj", tempDir, "warn.obj");
                string infoPath = CopyFixture("inspect_unused_data.obj", tempDir, "info.obj");
                string errorPath = CopyFixture("obj_invalid_index_out_of_range.obj", tempDir, "error.obj");
                string mixedPath = Path.Combine(tempDir, "mixed.obj");
                File.WriteAllText(mixedPath,
                    "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\no Empty\n",
                    new UTF8Encoding(false));
                string missingPath = CopyFixture("inspect_clean.obj", tempDir, "missing.obj");
                string modifiedPath = CopyFixture("inspect_clean.obj", tempDir, "modified.obj");
                string lockedPath = CopyFixture("inspect_clean.obj", tempDir, "locked.obj");
                string stalePath = CopyFixture("inspect_clean.obj", tempDir, "stale.obj");
                string countPath = CopyFixture("inspect_clean.obj", tempDir, "count.obj");
                string snapshotPath = CopyFixture("inspect_clean.obj", tempDir, "snapshot.obj");

                using (var importService = new AssetImportService(
                           logging,
                           new StubFilePicker(_ => FilePickResult.Cancelled()),
                           AssetInfoReaderRegistry.CreateDefault()))
                {
                    var gate = new AssetTaskGate(logging, recheck);
                    var store = new ModelInspectionReportStore();
                    var service = new ModelInspectionService(logging, gate, recheck, registry, store);

                    AssetItem cleanItem = ImportModelForInspection(importService, cleanPath);
                    AssetItem warnItem = ImportModelForInspection(importService, warnPath);
                    AssetItem infoItem = ImportModelForInspection(importService, infoPath);
                    AssetItem errorItem = ImportModelForInspection(importService, errorPath);
                    AssetItem mixedItem = ImportModelForInspection(importService, mixedPath);
                    AssetItem missingItem = ImportModelForInspection(importService, missingPath);
                    AssetItem modifiedItem = ImportModelForInspection(importService, modifiedPath);
                    AssetItem lockedItem = ImportModelForInspection(importService, lockedPath);
                    AssetItem staleItem = ImportModelForInspection(importService, stalePath);
                    AssetItem countItem = ImportModelForInspection(importService, countPath);
                    AssetItem snapshotItem = ImportModelForInspection(importService, snapshotPath);
                    AssetItem fbxItem = ImportModelForInspection(importService, Fixture("model_sample.fbx"));

                    // ---------- 检测操作：正常 OBJ ----------
                    int logStart = logging.Entries.Count;
                    ModelInspectionEntry cleanEntry = service.Inspect(cleanItem);
                    Check(cleanEntry != null && cleanEntry.State == ModelInspectionState.Clean &&
                          cleanEntry.Report != null && cleanEntry.Report.InspectionSupported &&
                          cleanEntry.Report.ErrorCode == ModelErrorCode.None &&
                          cleanEntry.Report.ErrorCount == 0 && cleanEntry.Report.WarningCount == 0 &&
                          cleanEntry.Report.InfoCount == 1 &&
                          cleanEntry.AssetId == cleanItem.Id &&
                          cleanEntry.Snapshot != null && ReferenceEquals(cleanEntry.Snapshot, cleanItem.FileSnapshot),
                        "S2-UI: 正常 OBJ 检测应通过（0 Error/0 Warning/1 Info），并绑定素材 ID 与检测时文件快照");
                    Check(ReferenceEquals(store.Get(cleanItem.Id), cleanEntry) && store.Count == 1,
                        "S2-UI: 检测记录应按 AssetItem.Id 写入报告存储");
                    Check(HasLog(logging, logStart, LogResult.Success, "检测通过") &&
                          HasLog(logging, logStart, LogResult.Success, "clean.obj"),
                        "S2-UI: 检测通过应写入成功日志（含文件名与“检测通过”）");

                    // ---------- 检测操作：Warning OBJ ----------
                    logStart = logging.Entries.Count;
                    ModelInspectionEntry warnEntry = service.Inspect(warnItem);
                    Check(warnEntry != null && warnEntry.State == ModelInspectionState.HasWarnings &&
                          warnEntry.Report != null && warnEntry.Report.ErrorCount == 0 &&
                          warnEntry.Report.WarningCount == 2 && warnEntry.Report.InfoCount == 0 &&
                          HasIssue(warnEntry.Report, "missing_normals", ModelIssueSeverity.Warning, "网格 #0"),
                        "S2-UI: 缺少 vn/vt 的 OBJ 应判定存在警告（0 Error / 2 Warning）");
                    Check(HasLog(logging, logStart, LogResult.Warning, "存在警告"),
                        "S2-UI: 存在警告应写入提示级别日志");

                    // ---------- 检测操作：只有 Info 的 OBJ ----------
                    ModelInspectionEntry infoEntry = service.Inspect(infoItem);
                    Check(infoEntry != null && infoEntry.State == ModelInspectionState.Clean &&
                          infoEntry.Report != null && infoEntry.Report.ErrorCount == 0 &&
                          infoEntry.Report.WarningCount == 0 && infoEntry.Report.InfoCount == 5 &&
                          infoEntry.Report.IsClean,
                        "S2-UI: 仅有 Info 的 OBJ 应判定检测通过（Info 不影响通过）");

                    // ---------- 检测操作：存在 Error 的 OBJ ----------
                    int moduleCountBefore = importService.GetCount(ModuleType.Model3D);
                    logStart = logging.Entries.Count;
                    ModelInspectionEntry errorEntry = service.Inspect(errorItem);
                    Check(errorEntry != null && errorEntry.State == ModelInspectionState.ModelErrors &&
                          errorEntry.Report != null && errorEntry.Report.ErrorCount == 1 &&
                          errorEntry.Report.WarningCount == 0 &&
                          HasIssue(errorEntry.Report, "invalid_index", ModelIssueSeverity.Error, "line 4"),
                        "S2-UI: 非法索引 OBJ 应判定模型存在错误并保留具体问题代码与行号");
                    Check(HasLog(logging, logStart, LogResult.Error, "发现模型错误"),
                        "S2-UI: 模型存在错误应写入失败级别日志");
                    Check(importService.GetCount(ModuleType.Model3D) == moduleCountBefore &&
                          importService.ContainsPath(ModuleType.Model3D, errorItem.FullPath) &&
                          importService.GetCount(ModuleType.Model3D) > 0,
                        "S2-UI: 检测发现模型错误不得破坏已有素材列表记录");

                    // ---------- 检测操作：Warning + Info 混合 ----------
                    ModelInspectionEntry mixedEntry = service.Inspect(mixedItem);
                    Check(mixedEntry != null && mixedEntry.State == ModelInspectionState.HasWarnings &&
                          mixedEntry.Report != null && mixedEntry.Report.ErrorCount == 0 &&
                          mixedEntry.Report.WarningCount == 2 && mixedEntry.Report.InfoCount >= 1,
                        "S2-UI: 同时存在 Warning 与 Info 时应判定存在警告且两类计数均正确");

                    // ---------- 检测操作：非 OBJ 格式 ----------
                    logStart = logging.Entries.Count;
                    ModelInspectionEntry fbxEntry = service.Inspect(fbxItem);
                    Check(fbxEntry != null && fbxEntry.State == ModelInspectionState.UnsupportedFormat &&
                          fbxEntry.Report == null && fbxEntry.AssetId == fbxItem.Id &&
                          fbxEntry.Message.Contains("暂不支持") && fbxEntry.Message.Contains("OBJ"),
                        "S2-UI: 非 OBJ 格式应明确提示暂不支持语义检测，且不生成模型问题报告");
                    Check(HasLog(logging, logStart, LogResult.Warning, "未执行") &&
                          HasLog(logging, logStart, LogResult.Warning, "暂不支持"),
                        "S2-UI: 非 OBJ 格式检测应写入“未执行/暂不支持”日志且不作为模型错误");

                    // ---------- 检测操作：未选择素材 ----------
                    int storeCountBefore = store.Count;
                    logStart = logging.Entries.Count;
                    ModelInspectionEntry noneEntry = service.Inspect(null);
                    Check(noneEntry == null && store.Count == storeCountBefore &&
                          HasLog(logging, logStart, LogResult.Warning, "未选择素材"),
                        "S2-UI: 未选择素材时检测不应执行、不改变报告存储并写入阻止日志");

                    // ---------- 检测操作：文件不存在 ----------
                    ModelInspectionEntry missingBefore = service.Inspect(missingItem);
                    Check(missingBefore != null && missingBefore.State == ModelInspectionState.Clean,
                        "S2-UI: 文件删除前检测应通过（用于验证删除后旧报告被替换）");
                    File.Delete(missingPath);
                    logStart = logging.Entries.Count;
                    ModelInspectionEntry missingAfter = service.Inspect(missingItem);
                    Check(missingAfter != null && !ReferenceEquals(missingBefore, missingAfter) &&
                          missingAfter.State == ModelInspectionState.FileCheckFailed &&
                          missingAfter.Report == null && missingAfter.AssetId == missingItem.Id &&
                          missingAfter.Message.Contains("不存在") &&
                          ReferenceEquals(store.Get(missingItem.Id), missingAfter),
                        "S2-UI: 文件不存在时检测应归为文件状态复检失败，并替换旧报告不保留旧结果");
                    Check(HasLog(logging, logStart, LogResult.Error, "已阻止") &&
                          HasLog(logging, logStart, LogResult.Error, "missing.obj"),
                        "S2-UI: 文件不存在时门禁应写入阻止日志");
                    var presenter = new ModelInspectionPresenter();
                    presenter.SetSelection(store.Get(missingItem.Id), missingItem.FileName);
                    Check(presenter.State == ModelInspectionState.FileCheckFailed && !presenter.HasReport &&
                          presenter.ErrorCount == 0 && presenter.TotalIssueCount == 0 && !presenter.HasIssues &&
                          presenter.ConclusionText != "检测通过" && presenter.EmptyStateText.Contains("不存在"),
                        "S2-UI: 复检失败时界面不得显示旧问题或“检测通过”，应显示失败原因");

                    // ---------- 检测操作：文件被修改 ----------
                    ModelInspectionEntry modifiedBefore = service.Inspect(modifiedItem);
                    Check(modifiedBefore != null && modifiedBefore.State == ModelInspectionState.Clean,
                        "S2-UI: 文件修改前检测应通过");
                    File.AppendAllText(modifiedPath, "v 9 9 9\n", new UTF8Encoding(false));
                    logStart = logging.Entries.Count;
                    ModelInspectionEntry modifiedAfter = service.Inspect(modifiedItem);
                    Check(modifiedAfter != null && modifiedAfter.State == ModelInspectionState.FileCheckFailed &&
                          modifiedAfter.Report == null && modifiedAfter.Message.Contains("已变化") &&
                          ReferenceEquals(store.Get(modifiedItem.Id), modifiedAfter),
                        "S2-UI: 文件被修改后检测应复检失败并替换旧报告");
                    Check(HasLog(logging, logStart, LogResult.Error, "已阻止"),
                        "S2-UI: 文件被修改后检测应被门禁阻止并写日志");

                    // ---------- 检测操作：文件不可读取 ----------
                    logStart = logging.Entries.Count;
                    ModelInspectionEntry lockedEntry;
                    using (var hold = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        lockedEntry = service.Inspect(lockedItem);
                    }

                    Check(lockedEntry != null && lockedEntry.State == ModelInspectionState.FileCheckFailed &&
                          lockedEntry.Report == null && lockedEntry.Message.Contains("无法读取"),
                        "S2-UI: 文件被占用不可读时检测应归为文件状态复检失败并保留原因");
                    Check(HasLog(logging, logStart, LogResult.Error, "已阻止"),
                        "S2-UI: 文件不可读时门禁应写入阻止日志");

                    // ---------- 检测操作：检测器执行异常 ----------
                    var throwingCodec = new StubModelCodec(
                        "obj",
                        new[] { ".obj" },
                        ModelCapabilities.Recognize | ModelCapabilities.Inspect);
                    throwingCodec.InspectHandler = _ => throw new InvalidOperationException("boom-inspect");
                    var throwingRegistry = new ModelCodecRegistry();
                    throwingRegistry.Register(throwingCodec);
                    var throwLogging = new LoggingService();
                    var throwGate = new AssetTaskGate(throwLogging, recheck);
                    var throwStore = new ModelInspectionReportStore();
                    var throwService = new ModelInspectionService(throwLogging, throwGate, recheck, throwingRegistry, throwStore);
                    ModelInspectionEntry throwEntry = throwService.Inspect(cleanItem);
                    Check(throwEntry != null && throwEntry.State == ModelInspectionState.InspectionFailed &&
                          throwEntry.Report == null && throwEntry.Message.Contains("检测器执行异常") &&
                          throwEntry.Message.Contains("boom-inspect") &&
                          ReferenceEquals(throwStore.Get(cleanItem.Id), throwEntry) &&
                          HasLog(throwLogging, 0, LogResult.Error, "检测器执行异常"),
                        "S2-UI: 检测器抛出异常时应归为检测器执行异常，不得伪装成模型错误");
                    presenter.SetSelection(throwEntry, cleanItem.FileName);
                    Check(presenter.State == ModelInspectionState.InspectionFailed && !presenter.HasReport &&
                          presenter.ErrorCount == 0 && !presenter.HasIssues &&
                          presenter.ConclusionText != "检测通过" && presenter.ConclusionText != "检测失败（模型存在错误）",
                        "S2-UI: 检测器执行异常在界面中不得显示为检测通过或模型错误");

                    // ---------- 检测操作：重复检测覆盖旧记录 ----------
                    DateTime firstTime = new DateTime(2026, 12, 30, 10, 0, 0);
                    DateTime secondTime = new DateTime(2026, 12, 30, 10, 5, 0);
                    ModelInspectionEntry firstRun = service.Inspect(cleanItem, firstTime);
                    int countAfterFirst = store.Count;
                    ModelInspectionEntry secondRun = service.Inspect(cleanItem, secondTime);
                    Check(!ReferenceEquals(firstRun, secondRun) &&
                          !ReferenceEquals(firstRun.Report, secondRun.Report) &&
                          secondRun.State == ModelInspectionState.Clean &&
                          secondRun.InspectedAt == secondTime && firstRun.InspectedAt == firstTime &&
                          ReferenceEquals(store.Get(cleanItem.Id), secondRun) && store.Count == countAfterFirst,
                        "S2-UI: 同一素材重复检测应使用新报告替换旧记录且存储数量不变");

                    // ---------- 切换模型：仅做文件状态复检，不重复执行完整检测 ----------
                    var countingCodec = new StubModelCodec(
                        "obj",
                        new[] { ".obj" },
                        ModelCapabilities.Recognize | ModelCapabilities.Read | ModelCapabilities.Inspect);
                    var realCodec = new ObjModelCodec();
                    int inspectCalls = 0;
                    countingCodec.InspectHandler = path =>
                    {
                        inspectCalls++;
                        return realCodec.Inspect(path);
                    };
                    var countingRegistry = new ModelCodecRegistry();
                    countingRegistry.Register(countingCodec);
                    var countingLogging = new LoggingService();
                    var countingRecheck = new AssetFileRecheckService();
                    var countingGate = new AssetTaskGate(countingLogging, countingRecheck);
                    var countingStore = new ModelInspectionReportStore();
                    var countingService = new ModelInspectionService(countingLogging, countingGate, countingRecheck, countingRegistry, countingStore);

                    ModelInspectionEntry countRun = countingService.Inspect(countItem);
                    Check(countRun != null && countRun.State == ModelInspectionState.Clean && inspectCalls == 1,
                        "S2-UI: 计数用编解码器首次检测应执行一次 Inspect");
                    ModelInspectionEntry revalidated = countingService.RevalidateSelection(countItem);
                    ModelInspectionEntry revalidatedAgain = countingService.RevalidateSelection(countItem);
                    Check(ReferenceEquals(revalidated, countRun) && ReferenceEquals(revalidatedAgain, countRun) &&
                          inspectCalls == 1 && countRun.State == ModelInspectionState.Clean,
                        "S2-UI: 选中已有报告的模型只做文件状态复检，不重复执行完整 OBJ 检测");
                    var switchPresenter = new ModelInspectionPresenter();
                    switchPresenter.SetSelection(countingStore.Get(countItem.Id), countItem.FileName);
                    Check(inspectCalls == 1 && switchPresenter.State == ModelInspectionState.Clean,
                        "S2-UI: 切换展示已有报告不触发重新检测");

                    // ---------- 文件变化后旧报告失效（只复检，不重新检测） ----------
                    ModelInspectionEntry staleBefore = countingService.Inspect(staleItem);
                    int callsAfterStaleInspect = inspectCalls;
                    Check(staleBefore != null && staleBefore.State == ModelInspectionState.Clean,
                        "S2-UI: 失效测试文件检测前应通过");
                    string cleanText = File.ReadAllText(stalePath, Encoding.UTF8);
                    string mutatedText = cleanText.Replace("v 0 0 0", "v 0 0 1");
                    Check(mutatedText.Length == cleanText.Length && mutatedText != cleanText,
                        "S2-UI: 失效测试应生成同大小但内容不同的 OBJ 文件");
                    File.WriteAllText(stalePath, mutatedText, new UTF8Encoding(false));
                    ModelInspectionEntry staleEntry = countingService.RevalidateSelection(staleItem);
                    Check(staleEntry != null && staleEntry.State == ModelInspectionState.Stale &&
                          staleEntry.Report == null && ReferenceEquals(staleEntry.Snapshot, staleBefore.Snapshot) &&
                          staleEntry.AssetId == staleItem.Id && staleEntry.InspectedAt == staleBefore.InspectedAt &&
                          staleEntry.Message.Contains("已失效") &&
                          inspectCalls == callsAfterStaleInspect &&
                          ReferenceEquals(countingStore.Get(staleItem.Id), staleEntry),
                        "S2-UI: 文件状态变化后旧报告应失效（Stale、移除旧报告、保留绑定与检测时间），且不重复执行完整检测");
                    switchPresenter.SetSelection(staleEntry, staleItem.FileName);
                    Check(switchPresenter.State == ModelInspectionState.Stale && !switchPresenter.HasReport &&
                          switchPresenter.ErrorCount == 0 && switchPresenter.WarningCount == 0 &&
                          switchPresenter.InfoCount == 0 && !switchPresenter.HasIssues &&
                          switchPresenter.ConclusionText == "报告已失效" &&
                          switchPresenter.EmptyStateText.Contains("已失效") &&
                          switchPresenter.DetailMessageText.Contains("请选择"),
                        "S2-UI: 旧报告失效后界面不得继续显示为有效报告或检测通过");
                    ModelInspectionEntry staleReinspect = countingService.Inspect(staleItem);
                    Check(staleReinspect != null && staleReinspect.State == ModelInspectionState.FileCheckFailed &&
                          staleReinspect.Report == null && staleReinspect.Message.Contains("已变化") &&
                          inspectCalls == callsAfterStaleInspect &&
                          ReferenceEquals(countingStore.Get(staleItem.Id), staleReinspect),
                        "S2-UI: 文件已变化后旧报告失效，用户再次检测仍应被门禁阻止（不执行检测）并用复检失败记录替换失效记录");
                    importService.Remove(ModuleType.Model3D, staleItem.Id);
                    AssetItem staleReimported = ImportModelForInspection(importService, stalePath);
                    ModelInspectionEntry staleReimportRun = countingService.Inspect(staleReimported);
                    Check(staleReimported.Id != staleItem.Id && staleReimportRun != null &&
                          staleReimportRun.State == ModelInspectionState.Clean &&
                          staleReimportRun.AssetId == staleReimported.Id &&
                          inspectCalls == callsAfterStaleInspect + 1 &&
                          ReferenceEquals(countingStore.Get(staleReimported.Id), staleReimportRun) &&
                          countingStore.Contains(staleItem.Id) && countingStore.Count == 3,
                        "S2-UI: 文件变化后重新导入生成新快照与素材 ID，主动检测应执行完整检测并生成新报告");

                    // ---------- 报告绑定：同一 ID 但文件快照不同 / 同名不同 ID ----------
                    ModelInspectionEntry snapshotRun = service.Inspect(snapshotItem);
                    AssetFileSnapshot originalSnapshot = snapshotItem.FileSnapshot;
                    Check(snapshotRun != null && snapshotRun.State == ModelInspectionState.Clean &&
                          ReferenceEquals(snapshotRun.Snapshot, originalSnapshot),
                        "S2-UI: 报告应保存检测时的文件快照对象引用");
                    var clonedSnapshot = new AssetFileSnapshot(
                        originalSnapshot.FullPath,
                        originalSnapshot.FileName,
                        originalSnapshot.Extension,
                        originalSnapshot.FileSize,
                        originalSnapshot.LastWriteTimeUtc,
                        originalSnapshot.ContentSha256);
                    var sameIdDifferentSnapshotItem = new AssetItem(
                        ModuleType.Model3D,
                        snapshotItem.FileName,
                        snapshotItem.FullPath,
                        snapshotItem.Extension,
                        snapshotItem.FileSize,
                        snapshotItem.Status,
                        snapshotItem.Info,
                        snapshotItem.ImportedAt,
                        snapshotItem.Id,
                        null,
                        clonedSnapshot);
                    ModelInspectionEntry snapshotInvalid = service.RevalidateSelection(sameIdDifferentSnapshotItem);
                    Check(snapshotInvalid != null && snapshotInvalid.State == ModelInspectionState.Stale &&
                          snapshotInvalid.Report == null && snapshotInvalid.Message.Contains("快照") &&
                          ReferenceEquals(store.Get(snapshotItem.Id), snapshotInvalid),
                        "S2-UI: 同一素材 ID 但文件快照对象不一致时旧报告应失效（不能只按 ID/路径判断有效性）");
                    Check(store.Get("another-asset-id") == null && service.RevalidateSelection(null) == null,
                        "S2-UI: 同名/同路径但不同素材 ID 不应命中已有检测记录");
                    ModelInspectionEntry snapshotRecovered = service.Inspect(snapshotItem);
                    Check(snapshotRecovered != null && snapshotRecovered.State == ModelInspectionState.Clean &&
                          ReferenceEquals(store.Get(snapshotItem.Id), snapshotRecovered),
                        "S2-UI: 快照不一致导致失效后重新检测应使用新报告替换");

                    // ---------- 切换不同模型展示 ----------
                    presenter.SetSelection(store.Get(cleanItem.Id), cleanItem.FileName);
                    bool cleanShown = presenter.ModelName == "clean.obj" && presenter.State == ModelInspectionState.Clean &&
                                      presenter.ErrorCount == 0 && presenter.WarningCount == 0 &&
                                      presenter.InfoCount == 1 && presenter.FilteredIssueCount == 1 &&
                                      presenter.ConclusionText == "检测通过";
                    presenter.SetSelection(store.Get(warnItem.Id), warnItem.FileName);
                    bool warnShown = presenter.ModelName == "warn.obj" && presenter.State == ModelInspectionState.HasWarnings &&
                                     presenter.ErrorCount == 0 && presenter.WarningCount == 2 &&
                                     presenter.InfoCount == 0 && presenter.FilteredIssueCount == 2 &&
                                     presenter.ConclusionText == "存在警告";
                    presenter.SetSelection(store.Get(errorItem.Id), errorItem.FileName);
                    bool errorShown = presenter.ModelName == "error.obj" && presenter.State == ModelInspectionState.ModelErrors &&
                                      presenter.ErrorCount == 1 && presenter.TotalIssueCount == 1 &&
                                      presenter.ConclusionText == "检测失败（模型存在错误）";
                    Check(cleanShown && warnShown && errorShown,
                        "S2-UI: 切换不同模型应按各自 AssetItem.Id 展示对应报告、计数与结论，不串数据");
                    presenter.SetSelection(null, "uninspected.obj");
                    Check(presenter.HasSelection && !presenter.HasEntry && presenter.State == null &&
                          presenter.StatusText == "尚未检测" && presenter.ConclusionText == "尚未检测" &&
                          presenter.ErrorCount == 0 && presenter.WarningCount == 0 && presenter.InfoCount == 0 &&
                          presenter.TotalIssueCount == 0 && !presenter.HasIssues &&
                          presenter.EmptyStateText.Contains("尚未检测"),
                        "S2-UI: 未检测模型应显示“尚未检测”而非检测通过");
                    presenter.SetNoSelection();
                    Check(!presenter.HasSelection && presenter.ModelName == "未选择模型" &&
                          presenter.StatusText == "尚未检测" && presenter.ConclusionText == "尚未检测" &&
                          presenter.TotalIssueCount == 0 && !presenter.HasIssues &&
                          presenter.EmptyStateText.Contains("选择"),
                        "S2-UI: 没有选中模型时应显示合理空状态且不残留上一个模型的数据");

                    // ---------- 生命周期：删除当前模型 ----------
                    int storeBeforeDelete = store.Count;
                    AssetItem removed = importService.Remove(ModuleType.Model3D, warnItem.Id);
                    int prunedAfterDelete = service.Prune(importService.GetItems(ModuleType.Model3D));
                    Check(removed != null && prunedAfterDelete == 1 &&
                          !store.Contains(warnItem.Id) && store.Get(warnItem.Id) == null &&
                          store.Count == storeBeforeDelete - 1 && store.Contains(cleanItem.Id),
                        "S2-UI: 删除当前模型后应清理其检测记录并保留其他素材的记录");
                    presenter.SetNoSelection();
                    Check(!presenter.HasSelection && presenter.ConclusionText == "尚未检测" &&
                          presenter.ModelName == "未选择模型" && !presenter.HasIssues &&
                          presenter.TotalIssueCount == 0,
                        "S2-UI: 删除当前模型后不能继续展示已删除素材的报告");

                    // ---------- 生命周期：清空模型列表 ----------
                    int clearedCount = importService.Clear(ModuleType.Model3D);
                    int prunedAfterClear = service.Prune(importService.GetItems(ModuleType.Model3D));
                    Check(clearedCount > 0 && importService.GetCount(ModuleType.Model3D) == 0 &&
                          store.Count == 0 && prunedAfterClear > 0,
                        "S2-UI: 清空模型列表后所有检测记录应被清理");

                    // ---------- 生命周期：重新导入相同路径 ----------
                    AssetItem reimported = ImportModelForInspection(importService, cleanPath);
                    Check(reimported != null && reimported.Id != cleanItem.Id &&
                          !store.Contains(reimported.Id) && service.RevalidateSelection(reimported) == null,
                        "S2-UI: 同一路径重新导入生成新素材 ID，旧记录不命中，新素材应为尚未检测");
                    presenter.SetSelection(null, reimported.FileName);
                    Check(presenter.HasSelection && presenter.StatusText == "尚未检测" &&
                          presenter.ConclusionText == "尚未检测" && presenter.ErrorCount == 0 &&
                          presenter.TotalIssueCount == 0 && !presenter.HasIssues,
                        "S2-UI: 重新导入的模型在检测前应显示尚未检测（不继承旧报告）");
                    ModelInspectionEntry reimportEntry = service.Inspect(reimported);
                    Check(reimportEntry != null && reimportEntry.State == ModelInspectionState.Clean &&
                          reimportEntry.AssetId == reimported.Id &&
                          ReferenceEquals(store.Get(reimported.Id), reimportEntry) &&
                          store.Count == 1,
                        "S2-UI: 重新导入后主动检测应针对新素材 ID 生成新报告");
                }
            }
            finally
            {
                try
                {
                    Directory.Delete(tempDir, true);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[ReaderSelfTest] S2-UI 临时目录清理失败：" + ex.Message);
                }
            }
        }

        private static void TestModelInspectionPresenter()
        {
            var capabilities = ModelCapabilities.Recognize | ModelCapabilities.Read | ModelCapabilities.Inspect;
            DateTime inspectedAt = new DateTime(2026, 12, 30, 11, 0, 0);

            ModelInspectionEntry warningEntry = NewPresenterEntry(
                "warn-entry",
                "warn.obj",
                ModelInspectionState.HasWarnings,
                ModelInspectionReport.Create(
                    "obj",
                    @"C:\test\warn.obj",
                    capabilities,
                    new[]
                    {
                        new ModelInspectionIssue(ModelIssueSeverity.Warning, "missing_normals", "警告 A 的完整说明", "网格 #0"),
                        new ModelInspectionIssue(ModelIssueSeverity.Warning, "missing_texcoords", "警告 B 的完整说明", "网格 #0"),
                        new ModelInspectionIssue(ModelIssueSeverity.Info, "unused_vertex", "提示 A 的完整说明", "顶点 #3"),
                        new ModelInspectionIssue(ModelIssueSeverity.Info, "unused_material", "提示 B 的完整说明", "材质 #0「mat」")
                    },
                    "警告模型汇总"),
                inspectedAt);

            ModelInspectionIssue[] sixIssues =
            {
                new ModelInspectionIssue(ModelIssueSeverity.Error, "err_a", "错误 A 的完整说明", "line 1"),
                new ModelInspectionIssue(ModelIssueSeverity.Error, "err_b", "错误 B 的完整说明", "面 #3"),
                new ModelInspectionIssue(ModelIssueSeverity.Warning, "warn_a", "警告 A 的完整说明", "网格 #0"),
                new ModelInspectionIssue(ModelIssueSeverity.Warning, "warn_b", "警告 B 的完整说明", "顶点 #2"),
                new ModelInspectionIssue(ModelIssueSeverity.Info, "info_a", "提示 A 的完整说明", ""),
                new ModelInspectionIssue(ModelIssueSeverity.Info, "info_b", "提示 B 的完整说明", "节点 #1「Root」")
            };
            ModelInspectionEntry errorEntry = NewPresenterEntry(
                "error-entry",
                "error.obj",
                ModelInspectionState.ModelErrors,
                ModelInspectionReport.Create("obj", @"C:\test\error.obj", capabilities, sixIssues, "混合问题汇总"),
                inspectedAt);

            ModelInspectionEntry infoOnlyEntry = NewPresenterEntry(
                "info-only",
                "info_only.obj",
                ModelInspectionState.Clean,
                ModelInspectionReport.Create(
                    "obj",
                    @"C:\test\info_only.obj",
                    capabilities,
                    new[]
                    {
                        new ModelInspectionIssue(ModelIssueSeverity.Info, "unused_vertex", "提示 A 的完整说明", "顶点 #3"),
                        new ModelInspectionIssue(ModelIssueSeverity.Info, "unused_material", "提示 B 的完整说明", "材质 #0「mat」")
                    },
                    "仅提示汇总"),
                inspectedAt);

            ModelInspectionEntry emptyReportEntry = NewPresenterEntry(
                "empty-clean",
                "empty_clean.obj",
                ModelInspectionState.Clean,
                ModelInspectionReport.Create("obj", @"C:\test\empty_clean.obj", capabilities, null, "无问题汇总"),
                inspectedAt);

            var presenter = new ModelInspectionPresenter();
            presenter.SetNoSelection();
            Check(!presenter.HasSelection && presenter.ModelName == "未选择模型" &&
                  presenter.StatusText == "尚未检测" && presenter.ConclusionText == "尚未检测" &&
                  presenter.ErrorCount == 0 && presenter.WarningCount == 0 && presenter.InfoCount == 0 &&
                  presenter.TotalIssueCount == 0 && presenter.FilteredIssueCount == 0 && !presenter.HasIssues &&
                  presenter.EmptyStateText.Contains("选择") && presenter.FilterCountText.Contains("0 条") &&
                  presenter.DetailSeverityText == "—" && presenter.DetailCodeText == "—" &&
                  presenter.DetailLocationText == "—" && presenter.DetailMessageText.Contains("请选择"),
                "S2-UI: Presenter 未选择模型时应显示空状态、0 计数且详情区为占位提示");

            // ---------- 计数与三类筛选 ----------
            presenter.SetSelection(errorEntry, errorEntry.FileName);
            string modelErrorConclusion = presenter.ConclusionText;
            Check(presenter.HasReport && presenter.ErrorCount == 2 && presenter.WarningCount == 2 &&
                  presenter.InfoCount == 2 && presenter.TotalIssueCount == 6 &&
                  presenter.Filter == ModelIssueFilter.All && presenter.FilteredIssueCount == 6 &&
                  presenter.HasIssues && presenter.EmptyStateText == "" &&
                  presenter.StatusText == "检测失败：模型存在错误" &&
                  presenter.ConclusionText == "检测失败（模型存在错误）",
                "S2-UI: Presenter 应正确映射 Error/Warning/Info 计数与模型错误结论");

            presenter.SetFilter(ModelIssueFilter.Error);
            bool errorFilterOk = presenter.FilteredIssueCount == 2 &&
                                 presenter.FilterCountText.Contains("Error") &&
                                 presenter.FilterCountText.Contains("2 条") &&
                                 presenter.FilterCountText.Contains("共 6 条") &&
                                 presenter.ErrorCount == 2 && presenter.WarningCount == 2 && presenter.InfoCount == 2;
            for (int i = 0; i < presenter.FilteredIssues.Count; i++)
            {
                errorFilterOk &= presenter.FilteredIssues[i].Severity == ModelIssueSeverity.Error;
            }

            Check(errorFilterOk, "S2-UI: 筛选 Error 时只显示 Error 问题且数量文本同步更新（总数计数保持不变）");

            presenter.SetFilter(ModelIssueFilter.Warning);
            bool warningFilterOk = presenter.FilteredIssueCount == 2 && presenter.FilterCountText.Contains("Warning");
            for (int i = 0; i < presenter.FilteredIssues.Count; i++)
            {
                warningFilterOk &= presenter.FilteredIssues[i].Severity == ModelIssueSeverity.Warning;
            }

            Check(warningFilterOk, "S2-UI: 筛选 Warning 时只显示 Warning 问题且数量正确");

            presenter.SetFilter(ModelIssueFilter.Info);
            bool infoFilterOk = presenter.FilteredIssueCount == 2 && presenter.FilterCountText.Contains("Info");
            for (int i = 0; i < presenter.FilteredIssues.Count; i++)
            {
                infoFilterOk &= presenter.FilteredIssues[i].Severity == ModelIssueSeverity.Info;
            }

            Check(infoFilterOk, "S2-UI: 筛选 Info 时只显示 Info 问题且数量正确");

            presenter.SetFilter(ModelIssueFilter.All);
            Check(presenter.FilteredIssueCount == 6 && presenter.FilterCountText.Contains("全部") &&
                  presenter.FilterCountText.Contains("6 条"),
                "S2-UI: 筛选“全部”应恢复显示全部问题并更新数量文本");

            // ---------- 选中问题与详情、切换筛选同步清理隐藏的选中项 ----------
            Check(presenter.SelectIssue(0), "S2-UI: 选中筛选后第一条问题应成功");
            Check(presenter.HasSelectedIssue && presenter.SelectedFilteredIndex == 0 &&
                  presenter.SelectedIssue != null && presenter.SelectedIssue.Code == "err_a" &&
                  presenter.DetailSeverityText == "Error" && presenter.DetailSeverityLabel == "错误" &&
                  presenter.DetailCodeText == "err_a" && presenter.DetailLocationText == "line 1" &&
                  presenter.DetailMessageText == "错误 A 的完整说明",
                "S2-UI: 选中问题后详情区应显示等级、代码、位置与完整描述");

            presenter.SetFilter(ModelIssueFilter.Info);
            Check(!presenter.HasSelectedIssue && presenter.SelectedFilteredIndex == -1 &&
                  presenter.SelectedIssue == null && presenter.DetailCodeText == "—" &&
                  presenter.DetailMessageText.Contains("请选择") &&
                  !presenter.DetailMessageText.Contains("错误 A"),
                "S2-UI: 切换筛选隐藏当前选中问题时，应清除选中并让详情区不再显示被隐藏的问题");

            presenter.SetFilter(ModelIssueFilter.All);
            Check(!presenter.HasSelectedIssue && presenter.DetailMessageText.Contains("请选择"),
                "S2-UI: 切回“全部”不应复活已被筛选清除的选中项");

            presenter.SetFilter(ModelIssueFilter.Info);
            Check(presenter.SelectIssue(1) && presenter.SelectedIssue != null &&
                  presenter.SelectedIssue.Code == "info_b" && presenter.SelectedFilteredIndex == 1 &&
                  presenter.DetailLocationText == "节点 #1「Root」" &&
                  presenter.DetailMessageText == "提示 B 的完整说明",
                "S2-UI: 选中 Info 问题应展示其位置与描述");
            presenter.SetFilter(ModelIssueFilter.All);
            Check(presenter.HasSelectedIssue && presenter.SelectedIssue.Code == "info_b" &&
                  presenter.SelectedFilteredIndex == 5 &&
                  presenter.DetailCodeText == "info_b" && presenter.DetailMessageText == "提示 B 的完整说明",
                "S2-UI: 切换筛选后若原选中问题仍可见，应保留选中并更新其下标与详情");
            presenter.SetFilter(ModelIssueFilter.Warning);
            Check(!presenter.HasSelectedIssue && presenter.DetailMessageText.Contains("请选择") &&
                  !presenter.DetailMessageText.Contains("提示 B"),
                "S2-UI: 选中项再次被筛选隐藏时应立即从详情区移除");
            presenter.SetFilter(ModelIssueFilter.Info);
            presenter.SetFilter(ModelIssueFilter.All);

            presenter.SetFilter(ModelIssueFilter.Error);
            Check(presenter.SelectIssue(1) && presenter.SelectedIssue.Code == "err_b" &&
                  presenter.DetailLocationText == "面 #3" && presenter.DetailMessageText == "错误 B 的完整说明" &&
                  presenter.DetailSeverityLabel == "错误",
                "S2-UI: 选中列表下标应映射到当前筛选结果中的对应问题");
            presenter.SetFilter(ModelIssueFilter.All);
            Check(presenter.SelectIssue(-1) && !presenter.HasSelectedIssue &&
                  presenter.DetailMessageText.Contains("请选择"),
                "S2-UI: SelectIssue(-1) 应清除当前选中问题");
            Check(!presenter.SelectIssue(99) && !presenter.HasSelectedIssue,
                "S2-UI: 选中越界下标应返回 false 且不改变选中状态");
            Check(!presenter.SelectIssue(0) || presenter.SelectedIssue.Code == "err_a",
                "S2-UI: 重新选中有效下标应恢复详情显示");

            // ---------- 仅 Info 不影响通过 / 空报告 / 空状态 ----------
            presenter.SetSelection(infoOnlyEntry, infoOnlyEntry.FileName);
            Check(presenter.State == ModelInspectionState.Clean && presenter.ErrorCount == 0 &&
                  presenter.WarningCount == 0 && presenter.InfoCount == 2 &&
                  presenter.ConclusionText == "检测通过" && presenter.FilteredIssueCount == 2 &&
                  presenter.HasIssues && presenter.EmptyStateText == "",
                "S2-UI: 仅含 Info 的报告应判定检测通过且问题列表仍可展示 Info");
            presenter.SetFilter(ModelIssueFilter.Error);
            Check(presenter.FilteredIssueCount == 0 && !presenter.HasIssues &&
                  presenter.EmptyStateText == "当前筛选条件下没有 Error 问题。" &&
                  presenter.FilterCountText.Contains("Error") && presenter.FilterCountText.Contains("0 条") &&
                  presenter.ConclusionText == "检测通过" && presenter.InfoCount == 2,
                "S2-UI: 筛选后无问题时应显示明确空状态，同时保留检测结论与总计数");

            presenter.SetFilter(ModelIssueFilter.All);
            presenter.SetSelection(emptyReportEntry, emptyReportEntry.FileName);
            Check(presenter.State == ModelInspectionState.Clean && presenter.TotalIssueCount == 0 &&
                  presenter.FilteredIssueCount == 0 && !presenter.HasIssues &&
                  presenter.EmptyStateText == "未发现任何问题。" &&
                  presenter.FilterCountText.Contains("0 条") && presenter.ConclusionText == "检测通过",
                "S2-UI: 报告为空且检测通过时应显示“未发现任何问题”空状态");

            presenter.SetSelection(warningEntry, warningEntry.FileName);
            Check(presenter.State == ModelInspectionState.HasWarnings && presenter.ErrorCount == 0 &&
                  presenter.WarningCount == 2 && presenter.InfoCount == 2 &&
                  presenter.ConclusionText == "存在警告" && presenter.TotalIssueCount == 4,
                "S2-UI: 无 Error 仅有 Warning 的报告应判定存在警告");

            // ---------- 四种未完成/失效状态：明确区分且绝不显示为通过 ----------
            ModelInspectionEntry unsupportedEntry = NewPresenterEntry(
                "unsupported", "model.fbx", ModelInspectionState.UnsupportedFormat, null, "当前版本暂不支持 FBX（.fbx）格式的语义检测，目前仅支持 OBJ 模型。", inspectedAt);
            ModelInspectionEntry fileFailedEntry = NewPresenterEntry(
                "file-failed", "changed.obj", ModelInspectionState.FileCheckFailed, null, "文件大小已变化：导入时为 100 字节，当前为 120 字节。", inspectedAt);
            ModelInspectionEntry inspectionFailedEntry = NewPresenterEntry(
                "inspect-failed", "boom.obj", ModelInspectionState.InspectionFailed, null, "检测器执行异常：InvalidOperationException: boom", inspectedAt);
            ModelInspectionEntry staleEntry = warningEntry.AsStale("文件状态已发生变化，原检测报告已失效：内容指纹不一致。");

            Check(unsupportedEntry.Report == null && fileFailedEntry.Report == null &&
                  inspectionFailedEntry.Report == null && staleEntry.Report == null &&
                  staleEntry.State == ModelInspectionState.Stale && staleEntry.AssetId == warningEntry.AssetId &&
                  staleEntry.Snapshot == warningEntry.Snapshot,
                "S2-UI: 未执行/失败/失效记录不得携带报告，失效记录保留素材绑定");

            presenter.SetSelection(unsupportedEntry, unsupportedEntry.FileName);
            string unsupportedConclusion = presenter.ConclusionText;
            bool unsupportedShown = presenter.HasSelection && !presenter.HasReport &&
                                    presenter.ErrorCount == 0 && presenter.WarningCount == 0 &&
                                    presenter.InfoCount == 0 && presenter.TotalIssueCount == 0 &&
                                    !presenter.HasIssues && presenter.EmptyStateText == unsupportedEntry.Message &&
                                    presenter.StatusText == "未执行：格式暂不支持" &&
                                    unsupportedConclusion != "检测通过" &&
                                    unsupportedConclusion.Contains("格式暂不支持") &&
                                    presenter.DetailMessageText.Contains("请选择");
            presenter.SetSelection(fileFailedEntry, fileFailedEntry.FileName);
            string fileFailedConclusion = presenter.ConclusionText;
            bool fileFailedShown = !presenter.HasReport && presenter.ErrorCount == 0 &&
                                   !presenter.HasIssues && presenter.EmptyStateText == fileFailedEntry.Message &&
                                   presenter.StatusText == "未执行：文件状态复检失败" &&
                                   fileFailedConclusion != "检测通过" &&
                                   fileFailedConclusion.Contains("文件状态复检失败");
            presenter.SetSelection(inspectionFailedEntry, inspectionFailedEntry.FileName);
            string inspectionFailedConclusion = presenter.ConclusionText;
            bool inspectionFailedShown = !presenter.HasReport && presenter.ErrorCount == 0 &&
                                         !presenter.HasIssues && presenter.EmptyStateText == inspectionFailedEntry.Message &&
                                         presenter.StatusText == "检测失败：检测器执行异常" &&
                                         inspectionFailedConclusion != "检测通过" &&
                                         inspectionFailedConclusion.Contains("检测器执行异常") &&
                                         !inspectionFailedConclusion.Contains("模型存在错误");
            presenter.SetSelection(staleEntry, staleEntry.FileName);
            string staleConclusion = presenter.ConclusionText;
            bool staleShown = !presenter.HasReport && presenter.ErrorCount == 0 &&
                              presenter.WarningCount == 0 && presenter.InfoCount == 0 &&
                              !presenter.HasIssues && presenter.EmptyStateText.Contains("已失效") &&
                              presenter.StatusText == "报告已失效" && staleConclusion == "报告已失效" &&
                              staleConclusion != "检测通过" && staleConclusion != "存在警告";
            Check(unsupportedShown, "S2-UI: 格式暂不支持应显示独立状态与原因、0 计数、无问题列表且不算通过");
            Check(fileFailedShown, "S2-UI: 文件状态复检失败应显示独立状态与原因、0 计数且不算通过");
            Check(inspectionFailedShown, "S2-UI: 检测器执行异常应显示独立状态、0 计数且不伪装成模型错误或通过");
            Check(staleShown, "S2-UI: 已失效报告应清除旧问题与旧结论、0 计数且不算通过");

            var conclusions = new HashSet<string>
            {
                "检测失败（模型存在错误）",
                "未执行检测（文件状态复检失败）",
                "未执行检测（格式暂不支持）",
                "检测失败（检测器执行异常）"
            };
            Check(conclusions.Count == 4 && conclusions.Contains(modelErrorConclusion) &&
                  conclusions.Contains(fileFailedConclusion) && conclusions.Contains(unsupportedConclusion) &&
                  conclusions.Contains(inspectionFailedConclusion) &&
                  new HashSet<string> { fileFailedConclusion, unsupportedConclusion, inspectionFailedConclusion, modelErrorConclusion }.Count == 4,
                "S2-UI: 模型错误、复检失败、格式暂不支持、检测器异常四种结论必须互不相同");

            // ---------- 未检测模型 ----------
            presenter.SetFilter(ModelIssueFilter.Warning);
            presenter.SetSelection(null, "pending.obj");
            Check(presenter.HasSelection && presenter.ModelName == "pending.obj" && !presenter.HasEntry &&
                  presenter.State == null && presenter.StatusText == "尚未检测" &&
                  presenter.ConclusionText == "尚未检测" &&
                  presenter.ErrorCount == 0 && presenter.WarningCount == 0 && presenter.InfoCount == 0 &&
                  presenter.TotalIssueCount == 0 && !presenter.HasIssues &&
                  presenter.EmptyStateText.Contains("尚未检测") &&
                  presenter.Filter == ModelIssueFilter.Warning &&
                  presenter.FilterCountText.Contains("Warning") && presenter.FilterCountText.Contains("0 条"),
                "S2-UI: 未检测模型应显示尚未检测空状态并保留当前筛选条件");

            // 切换模型后筛选条件保持，但旧选中问题已被清除
            presenter.SetFilter(ModelIssueFilter.All);
            presenter.SetSelection(errorEntry, errorEntry.FileName);
            presenter.SelectIssue(0);
            presenter.SetSelection(warningEntry, warningEntry.FileName);
            Check(!presenter.HasSelectedIssue && presenter.DetailMessageText.Contains("请选择") &&
                  presenter.WarningCount == 2 && presenter.ErrorCount == 0 &&
                  presenter.FilteredIssueCount == 4,
                "S2-UI: 切换模型后应清除上一个模型选中的问题，不残留到新模型详情区");

            presenter.SetNoSelection();
            Check(!presenter.HasSelection && presenter.ModelName == "未选择模型" &&
                  presenter.ConclusionText == "尚未检测" && !presenter.HasIssues &&
                  presenter.EmptyStateText.Contains("选择"),
                "S2-UI: 清空选择后 Presenter 应回到未选择空状态");
        }

        private static string CopyFixture(string fixtureName, string tempDir, string targetName)
        {
            string target = Path.Combine(tempDir, targetName);
            File.Copy(fixtureName.StartsWith("obj_", StringComparison.Ordinal)
                    ? ObjFixture(fixtureName)
                    : ObjInspectFixture(fixtureName),
                target);
            return target;
        }

        private static AssetItem ImportModelForInspection(AssetImportService service, string path)
        {
            AssetImportResult result = service.ImportPath(ModuleType.Model3D, path);
            Check(result != null && result.Success && result.Item != null,
                "S2-UI: 测试准备导入模型应成功：" + Path.GetFileName(path));
            return result != null ? result.Item : null;
        }

        private static ModelInspectionEntry NewPresenterEntry(
            string assetId,
            string fileName,
            ModelInspectionState state,
            ModelInspectionReport report,
            string message,
            DateTime inspectedAt)
        {
            var snapshot = new AssetFileSnapshot(
                @"C:\test\" + fileName,
                fileName,
                Path.GetExtension(fileName),
                100,
                new DateTime(2026, 12, 30, 9, 0, 0, DateTimeKind.Utc));
            var item = new AssetItem(
                ModuleType.Model3D,
                fileName,
                snapshot.FullPath,
                snapshot.Extension,
                snapshot.FileSize,
                AssetImportStatus.Ready,
                new ModelAssetInfo("OBJ"),
                inspectedAt,
                assetId,
                null,
                snapshot);
            return report != null
                ? ModelInspectionEntry.FromReport(item, state, report, inspectedAt)
                : ModelInspectionEntry.Failure(item, state, message, inspectedAt);
        }

        private static ModelInspectionEntry NewPresenterEntry(
            string assetId,
            string fileName,
            ModelInspectionState state,
            ModelInspectionReport report,
            DateTime inspectedAt)
        {
            return NewPresenterEntry(assetId, fileName, state, report, string.Empty, inspectedAt);
        }

        // ------------------------------------------------------------------ 第四阶段 S3 第二步：OBJ 自动修复规则内核

        private static void TestObjRepairRules()
        {
            var codec = new ObjModelCodec();
            var vertexRule = new UnusedVertexRepairRule();
            var texCoordRule = new UnusedTexCoordRepairRule();
            var normalRule = new UnusedNormalRepairRule();

            // ---------- 规则元数据 ----------
            Check(vertexRule.RuleId == UnusedVertexRepairRule.RuleIdValue &&
                  vertexRule.RuleId == "remove_unused_vertices" &&
                  vertexRule.DisplayName.Contains("顶点") &&
                  vertexRule.TargetIssueCodes.Count == 1 && vertexRule.TargetIssueCodes[0] == "unused_vertex",
                "S3-R: 未使用顶点规则应声明稳定 RuleId、中文名称与目标问题代码 unused_vertex");
            Check(texCoordRule.RuleId == UnusedTexCoordRepairRule.RuleIdValue &&
                  texCoordRule.RuleId == "remove_unused_texcoords" &&
                  texCoordRule.DisplayName.Contains("UV") &&
                  texCoordRule.TargetIssueCodes.Count == 1 && texCoordRule.TargetIssueCodes[0] == "unused_texcoord",
                "S3-R: 未使用 UV 规则应声明稳定 RuleId、中文名称与目标问题代码 unused_texcoord");
            Check(normalRule.RuleId == UnusedNormalRepairRule.RuleIdValue &&
                  normalRule.RuleId == "remove_unused_normals" &&
                  normalRule.DisplayName.Contains("法线") &&
                  normalRule.TargetIssueCodes.Count == 1 && normalRule.TargetIssueCodes[0] == "unused_normal",
                "S3-R: 未使用法线规则应声明稳定 RuleId、中文名称与目标问题代码 unused_normal");

            // ---------- 独立规则：未使用顶点（开头/中间/末尾） ----------
            ModelDocument vertexDoc = ReadRepairFixture(codec, "repair_unused_vertex.obj");
            string vertexSourceSnapshot = BuildRepairDocumentSnapshot(vertexDoc);
            ModelRepairRuleResult vertexResult = ApplyRepairRule(vertexRule, vertexDoc);
            ModelMesh vm = vertexResult.Document != null ? vertexResult.Document.Meshes[0] : null;
            Check(vertexResult.Success && vertexResult.RuleId == "remove_unused_vertices" &&
                  vertexResult.RemovedCount == 3 && vm != null &&
                  vm.Positions.Count == 3 &&
                  vm.Positions[0].X == 0f && vm.Positions[0].Y == 0f && vm.Positions[0].Z == 0f &&
                  vm.Positions[1].X == 1f && vm.Positions[1].Y == 0f && vm.Positions[1].Z == 0f &&
                  vm.Positions[2].X == 0f && vm.Positions[2].Y == 1f && vm.Positions[2].Z == 0f &&
                  SequenceEqual(vm.Faces[0].PositionIndices, 0, 1, 2) &&
                  SequenceEqual(vm.Faces[0].TexCoordIndices, 0, 1, 2) &&
                  SequenceEqual(vm.Faces[0].NormalIndices, 0, 0, 0) &&
                  vm.Faces[0].MaterialIndex == 0 && vm.Faces[0].NodeIndex == 0 &&
                  vm.Name == vertexDoc.Meshes[0].Name &&
                  vertexResult.Document.Hierarchy.Count == 1 && vertexResult.Document.Hierarchy[0].Name == "MeshA" &&
                  vertexResult.Document.Materials.Count == 1 && vertexResult.Document.Materials[0].Name == "mat_a",
                "S3-R: 未使用顶点规则应删除开头/中间/末尾 3 个顶点并按原顺序重映射，保持坐标/UV/法线/材质/节点/网格名不变");
            Check(BuildRepairDocumentSnapshot(vertexDoc) == vertexSourceSnapshot,
                "S3-R: 未使用顶点规则不得修改源文档（完整快照逐项一致）");
            CheckRepairResultIsolated(vertexDoc, vertexResult.Document, "未使用顶点规则");
            ModelRepairRuleResult vertexAgain = ApplyRepairRule(vertexRule, vertexResult.Document);
            Check(vertexAgain.Success && vertexAgain.RemovedCount == 0 &&
                  BuildRepairDocumentSnapshot(vertexAgain.Document) == BuildRepairDocumentSnapshot(vertexResult.Document),
                "S3-R: 已无未使用顶点时再次执行应返回 0 删除且结果语义等价");

            // ---------- 未使用 UV（开头/中间/末尾） ----------
            ModelDocument texDoc = ReadRepairFixture(codec, "repair_unused_texcoord.obj");
            string texSourceSnapshot = BuildRepairDocumentSnapshot(texDoc);
            ModelRepairRuleResult texResult = ApplyRepairRule(texCoordRule, texDoc);
            ModelMesh tm = texResult.Document != null ? texResult.Document.Meshes[0] : null;
            Check(texResult.Success && texResult.RuleId == "remove_unused_texcoords" &&
                  texResult.RemovedCount == 3 && tm != null &&
                  tm.TexCoords.Count == 3 &&
                  tm.TexCoords[0].X == 0f && tm.TexCoords[0].Y == 0f &&
                  tm.TexCoords[1].X == 1f && tm.TexCoords[1].Y == 0f &&
                  tm.TexCoords[2].X == 0f && tm.TexCoords[2].Y == 1f &&
                  SequenceEqual(tm.Faces[0].TexCoordIndices, 0, 1, 2) &&
                  tm.Positions.Count == 3 && SequenceEqual(tm.Faces[0].PositionIndices, 0, 1, 2) &&
                  tm.Normals.Count == 1 && SequenceEqual(tm.Faces[0].NormalIndices, 0, 0, 0) &&
                  tm.Faces[0].MaterialIndex == 0,
                "S3-R: 未使用 UV 规则应删除开头/中间/末尾 3 个 UV 并正确重映射，保持顶点/法线/材质引用不变");
            Check(BuildRepairDocumentSnapshot(texDoc) == texSourceSnapshot,
                "S3-R: 未使用 UV 规则不得修改源文档（完整快照逐项一致）");
            CheckRepairResultIsolated(texDoc, texResult.Document, "未使用 UV 规则");

            // ---------- 未使用法线（开头/中间/末尾） ----------
            ModelDocument normalDoc = ReadRepairFixture(codec, "repair_unused_normal.obj");
            string normalSourceSnapshot = BuildRepairDocumentSnapshot(normalDoc);
            ModelRepairRuleResult normalResult = ApplyRepairRule(normalRule, normalDoc);
            ModelMesh nm = normalResult.Document != null ? normalResult.Document.Meshes[0] : null;
            Check(normalResult.Success && normalResult.RuleId == "remove_unused_normals" &&
                  normalResult.RemovedCount == 3 && nm != null &&
                  nm.Normals.Count == 2 &&
                  nm.Normals[0].X == 0f && nm.Normals[0].Y == 0f && nm.Normals[0].Z == 1f &&
                  nm.Normals[1].X == 0f && nm.Normals[1].Y == 1f && nm.Normals[1].Z == 0f &&
                  SequenceEqual(nm.Faces[0].NormalIndices, 0, 1, 0) &&
                  nm.Positions.Count == 3 && nm.TexCoords.Count == 3 &&
                  SequenceEqual(nm.Faces[0].TexCoordIndices, 0, 1, 2) &&
                  nm.Faces[0].MaterialIndex == 0,
                "S3-R: 未使用法线规则应删除开头/中间/末尾 3 个法线并正确重映射，保持顶点/UV/材质引用不变");
            Check(BuildRepairDocumentSnapshot(normalDoc) == normalSourceSnapshot,
                "S3-R: 未使用法线规则不得修改源文档（完整快照逐项一致）");
            CheckRepairResultIsolated(normalDoc, normalResult.Document, "未使用法线规则");

            // ---------- 三种规则同时执行：多边形/混合面属性/多节点/多材质 ----------
            ModelDocument allDoc = ReadRepairFixture(codec, "repair_all_three_polygons.obj");
            string allSourceSnapshot = BuildRepairDocumentSnapshot(allDoc);
            ModelRepairRuleResult allVertex = ApplyRepairRule(vertexRule, allDoc);
            Check(allVertex.Success && allVertex.RemovedCount == 2 &&
                  allVertex.Document.Meshes[0].Positions.Count == 6 &&
                  allVertex.Document.Meshes[0].Faces.Count == 6 &&
                  allVertex.Document.Meshes[0].TexCoords.Count == 6 &&
                  allVertex.Document.Meshes[0].Normals.Count == 3 &&
                  BuildRepairDocumentSnapshot(allDoc) == allSourceSnapshot,
                "S3-R: 组合修复第一步（顶点）应删除 2 个顶点且不改动 UV/法线与面数量");
            ModelRepairRuleResult allTex = ApplyRepairRule(texCoordRule, allVertex.Document);
            Check(allTex.Success && allTex.RemovedCount == 3 &&
                  allTex.Document.Meshes[0].TexCoords.Count == 3 &&
                  allTex.Document.Meshes[0].Normals.Count == 3,
                "S3-R: 组合修复第二步（UV）应删除 3 个 UV");
            ModelRepairRuleResult allNormal = ApplyRepairRule(normalRule, allTex.Document);
            Check(allNormal.Success && allNormal.RemovedCount == 1 &&
                  allNormal.Document.Meshes[0].Normals.Count == 2,
                "S3-R: 组合修复第三步（法线）应删除 1 个法线");
            ModelDocument finalDoc = allNormal.Document;
            ModelMesh fm = finalDoc.Meshes[0];
            bool finalGeometryOk = fm.Positions.Count == 6 &&
                                   fm.Positions[0].X == 0f && fm.Positions[0].Y == 0f &&
                                   fm.Positions[1].X == 1f && fm.Positions[1].Y == 0f &&
                                   fm.Positions[2].X == 0f && fm.Positions[2].Y == 1f &&
                                   fm.Positions[3].X == 1f && fm.Positions[3].Y == 1f &&
                                   fm.Positions[4].X == 2f && fm.Positions[4].Y == 0f &&
                                   fm.Positions[5].X == 2f && fm.Positions[5].Y == 1f &&
                                   fm.TexCoords.Count == 3 &&
                                   fm.TexCoords[0].X == 0f && fm.TexCoords[0].Y == 0f &&
                                   fm.TexCoords[1].X == 1f && fm.TexCoords[1].Y == 0f &&
                                   fm.TexCoords[2].X == 1f && fm.TexCoords[2].Y == 1f &&
                                   fm.Normals.Count == 2 &&
                                   fm.Normals[0].X == 0f && fm.Normals[0].Y == 0f && fm.Normals[0].Z == 1f &&
                                   fm.Normals[1].X == 7f && fm.Normals[1].Y == 7f && fm.Normals[1].Z == 7f;
            Check(finalGeometryOk,
                "S3-R: 组合修复后剩余顶点/UV/法线的数值与相对顺序应与原始被引用项完全一致");
            bool finalFacesOk = fm.Faces.Count == 6 &&
                                fm.Faces[0].PositionIndices.Length == 3 &&
                                fm.Faces[1].PositionIndices.Length == 4 &&
                                fm.Faces[2].PositionIndices.Length == 5 &&
                                fm.Faces[3].PositionIndices.Length == 3 &&
                                fm.Faces[4].PositionIndices.Length == 3 &&
                                fm.Faces[5].PositionIndices.Length == 3 &&
                                SequenceEqual(fm.Faces[0].PositionIndices, 0, 1, 2) &&
                                SequenceEqual(fm.Faces[1].PositionIndices, 0, 1, 3, 2) &&
                                SequenceEqual(fm.Faces[2].PositionIndices, 0, 1, 4, 5, 2) &&
                                SequenceEqual(fm.Faces[3].PositionIndices, 0, 1, 2) &&
                                SequenceEqual(fm.Faces[4].PositionIndices, 0, 1, 2) &&
                                SequenceEqual(fm.Faces[5].PositionIndices, 0, 1, 2);
            Check(finalFacesOk,
                "S3-R: 组合修复应保持三角形/四边形/五边形的面顺序、角点数量与顶点索引映射正确（不三角化）");
            bool finalAttributesOk =
                SequenceEqual(fm.Faces[0].TexCoordIndices, 0, 1, 2) &&
                SequenceEqual(fm.Faces[1].TexCoordIndices, 0, 1, 2, 2) &&
                SequenceEqual(fm.Faces[2].TexCoordIndices, 0, 1, 1, 1, 2) &&
                fm.Faces[3].TexCoordIndices.Length == 0 &&
                fm.Faces[4].TexCoordIndices.Length == 0 &&
                SequenceEqual(fm.Faces[5].TexCoordIndices, 0, 1, 2) &&
                SequenceEqual(fm.Faces[0].NormalIndices, 0, 0, 0) &&
                SequenceEqual(fm.Faces[1].NormalIndices, 0, 0, 0, 0) &&
                SequenceEqual(fm.Faces[2].NormalIndices, 0, 1, 1, 1, 1) &&
                fm.Faces[3].NormalIndices.Length == 0 &&
                SequenceEqual(fm.Faces[4].NormalIndices, 0, 0, 0) &&
                fm.Faces[5].NormalIndices.Length == 0;
            Check(finalAttributesOk,
                "S3-R: 混合面属性（纯 v、v/vt、v//vn、v/vt/vn）在组合修复后应保持各自缺失语义与重映射后的索引");
            bool finalRefsOk =
                fm.Faces[0].MaterialIndex == 0 && fm.Faces[1].MaterialIndex == 0 &&
                fm.Faces[2].MaterialIndex == 1 && fm.Faces[3].MaterialIndex == 1 &&
                fm.Faces[4].MaterialIndex == 1 && fm.Faces[5].MaterialIndex == 1 &&
                fm.Faces[0].NodeIndex == 1 && fm.Faces[1].NodeIndex == 1 &&
                fm.Faces[2].NodeIndex == 1 && fm.Faces[3].NodeIndex == 1 &&
                fm.Faces[4].NodeIndex == 1 && fm.Faces[5].NodeIndex == 1 &&
                finalDoc.Hierarchy.Count == 2 &&
                finalDoc.Hierarchy[0].Name == "RootA" && finalDoc.Hierarchy[0].ParentIndex == -1 &&
                finalDoc.Hierarchy[1].Name == "Group1" && finalDoc.Hierarchy[1].ParentIndex == 0 &&
                finalDoc.Materials.Count == 2 &&
                finalDoc.Materials[0].Name == "mat_a" && finalDoc.Materials[1].Name == "mat_b";
            Check(finalRefsOk,
                "S3-R: 组合修复应保持材质顺序/面材质索引与节点层级/面节点归属不变");
            Check(BuildRepairDocumentSnapshot(allDoc) == allSourceSnapshot,
                "S3-R: 三种规则组合执行后源文档仍必须完全未变");

            // 重复执行组合规则：应全部 0 删除且语义等价
            ModelRepairRuleResult repeatV = ApplyRepairRule(vertexRule, finalDoc);
            ModelRepairRuleResult repeatT = ApplyRepairRule(texCoordRule, repeatV.Document);
            ModelRepairRuleResult repeatN = ApplyRepairRule(normalRule, repeatT.Document);
            Check(repeatV.Success && repeatV.RemovedCount == 0 &&
                  repeatT.Success && repeatT.RemovedCount == 0 &&
                  repeatN.Success && repeatN.RemovedCount == 0 &&
                  BuildRepairDocumentSnapshot(repeatN.Document) == BuildRepairDocumentSnapshot(finalDoc),
                "S3-R: 已修复文档重复执行全部规则应为 0 删除且语义不变（幂等）");

            // 不同执行顺序：法线→UV→顶点、UV→法线→顶点
            ModelDocument orderDoc1 = ReadRepairFixture(codec, "repair_all_three_polygons.obj");
            ModelRepairRuleResult o1a = ApplyRepairRule(normalRule, orderDoc1);
            ModelRepairRuleResult o1b = ApplyRepairRule(texCoordRule, o1a.Document);
            ModelRepairRuleResult o1c = ApplyRepairRule(vertexRule, o1b.Document);
            Check(o1a.RemovedCount == 1 && o1b.RemovedCount == 3 && o1c.RemovedCount == 2 &&
                  BuildRepairDocumentSnapshot(o1c.Document) == BuildRepairDocumentSnapshot(finalDoc),
                "S3-R: 规则执行顺序 法线→UV→顶点 应与默认顺序得到相同最终模型语义");
            ModelDocument orderDoc2 = ReadRepairFixture(codec, "repair_all_three_polygons.obj");
            ModelRepairRuleResult o2a = ApplyRepairRule(texCoordRule, orderDoc2);
            ModelRepairRuleResult o2b = ApplyRepairRule(normalRule, o2a.Document);
            ModelRepairRuleResult o2c = ApplyRepairRule(vertexRule, o2b.Document);
            Check(o2a.RemovedCount == 3 && o2b.RemovedCount == 1 && o2c.RemovedCount == 2 &&
                  BuildRepairDocumentSnapshot(o2c.Document) == BuildRepairDocumentSnapshot(finalDoc) &&
                  BuildRepairDocumentSnapshot(orderDoc2) == allSourceSnapshot,
                "S3-R: 规则执行顺序 UV→法线→顶点 应与默认顺序得到相同最终模型语义，且源文档不变");

            // ---------- 某条规则删除数量为 0，不影响其他规则 ----------
            ModelDocument mixedDoc = ReadRepairFixture(codec, "repair_mixed_missing_optional.obj");
            string mixedSourceSnapshot = BuildRepairDocumentSnapshot(mixedDoc);
            ModelRepairRuleResult mixV = ApplyRepairRule(vertexRule, mixedDoc);
            ModelRepairRuleResult mixT = ApplyRepairRule(texCoordRule, mixV.Document);
            ModelRepairRuleResult mixN = ApplyRepairRule(normalRule, mixT.Document);
            Check(mixV.Success && mixV.RemovedCount == 0 &&
                  mixT.Success && mixT.RemovedCount == 1 &&
                  mixN.Success && mixN.RemovedCount == 2,
                "S3-R: 顶点规则删除数量为 0 时，UV 与法线规则仍应分别正确删除 1 个与 2 个未使用项");
            ModelDocument directTexDoc = ReadRepairFixture(codec, "repair_mixed_missing_optional.obj");
            ModelRepairRuleResult directT = ApplyRepairRule(texCoordRule, directTexDoc);
            ModelRepairRuleResult directN = ApplyRepairRule(normalRule, directT.Document);
            Check(BuildRepairDocumentSnapshot(mixN.Document) == BuildRepairDocumentSnapshot(directN.Document),
                "S3-R: 删除数量为 0 的规则不应影响其他规则的最终修复结果");
            ModelMesh mixMesh = mixN.Document.Meshes[0];
            Check(mixMesh.Positions.Count == 4 && mixMesh.TexCoords.Count == 4 && mixMesh.Normals.Count == 1 &&
                  SequenceEqual(mixMesh.Faces[0].TexCoordIndices, 0, 1, 2) &&
                  SequenceEqual(mixMesh.Faces[0].NormalIndices, 0, -1, 0) &&
                  SequenceEqual(mixMesh.Faces[1].TexCoordIndices, 0, 1, 2, 3) &&
                  mixMesh.Faces[1].NormalIndices.Length == 0,
                "S3-R: 部分角点缺失 UV/法线的 -1 标记应保留，空数组保持为空，未使用项删除后索引映射正确");
            Check(BuildRepairDocumentSnapshot(mixedDoc) == mixedSourceSnapshot,
                "S3-R: 混合缺失属性夹具在修复后源文档应完全未变");

            // 无删除规则先执行不影响顶点修复结果
            ModelDocument orderVertexDoc = ReadRepairFixture(codec, "repair_unused_vertex.obj");
            ModelRepairRuleResult zv0 = ApplyRepairRule(texCoordRule, orderVertexDoc);
            ModelRepairRuleResult zv1 = ApplyRepairRule(normalRule, zv0.Document);
            ModelRepairRuleResult zv2 = ApplyRepairRule(vertexRule, zv1.Document);
            Check(zv0.RemovedCount == 0 && zv1.RemovedCount == 0 && zv2.RemovedCount == 3 &&
                  BuildRepairDocumentSnapshot(zv2.Document) == BuildRepairDocumentSnapshot(vertexResult.Document),
                "S3-R: 先执行 0 删除的 UV/法线规则后再修复顶点，结果应与单独修复顶点一致");

            // ---------- 负索引解析后的内部数据 ----------
            ModelDocument negDoc = ReadRepairFixture(codec, "repair_negative_indices.obj");
            string negSnapshot = BuildRepairDocumentSnapshot(negDoc);
            ModelRepairRuleResult negV = ApplyRepairRule(vertexRule, negDoc);
            ModelRepairRuleResult negT = ApplyRepairRule(texCoordRule, negV.Document);
            ModelRepairRuleResult negN = ApplyRepairRule(normalRule, negT.Document);
            ModelMesh negMesh = negN.Document.Meshes[0];
            Check(negV.RemovedCount == 1 && negT.RemovedCount == 1 && negN.RemovedCount == 1 &&
                  negMesh.Positions.Count == 3 && negMesh.TexCoords.Count == 3 && negMesh.Normals.Count == 1 &&
                  SequenceEqual(negMesh.Faces[0].PositionIndices, 0, 1, 2) &&
                  SequenceEqual(negMesh.Faces[0].TexCoordIndices, 0, 1, 2) &&
                  SequenceEqual(negMesh.Faces[0].NormalIndices, 0, 0, 0) &&
                  BuildRepairDocumentSnapshot(negDoc) == negSnapshot,
                "S3-R: 负索引解析为 0 基下标后，三条规则应正确重映射且源文档不变");

            // ---------- 全部 UV 未使用 / 全部法线未使用 ----------
            ModelDocument allUvDoc = ReadRepairFixture(codec, "repair_all_texcoords_unused.obj");
            string allUvSnapshot = BuildRepairDocumentSnapshot(allUvDoc);
            ModelRepairRuleResult allUvResult = ApplyRepairRule(texCoordRule, allUvDoc);
            ModelMesh allUvMesh = allUvResult.Document.Meshes[0];
            Check(allUvResult.Success && allUvResult.RemovedCount == 2 &&
                  allUvMesh.TexCoords.Count == 0 &&
                  allUvMesh.Faces[0].TexCoordIndices.Length == 0 &&
                  allUvMesh.Positions.Count == 3 && allUvMesh.Normals.Count == 1 &&
                  SequenceEqual(allUvMesh.Faces[0].NormalIndices, 0, 0, 0) &&
                  SequenceEqual(allUvMesh.Faces[0].PositionIndices, 0, 1, 2) &&
                  BuildRepairDocumentSnapshot(allUvDoc) == allUvSnapshot,
                "S3-R: 全部 UV 未使用时 UV 规则应删除全部 UV 并将面 UV 数组规范化为空数组，保留无 UV 语义且不生成 UV");
            Check(ApplyRepairRule(vertexRule, allUvDoc).RemovedCount == 0 &&
                  ApplyRepairRule(normalRule, allUvDoc).RemovedCount == 0,
                "S3-R: 全部 UV 未使用夹具中顶点与法线规则应无删除项");

            ModelDocument allNormalDoc = ReadRepairFixture(codec, "repair_all_normals_unused.obj");
            string allNormalSnapshot = BuildRepairDocumentSnapshot(allNormalDoc);
            ModelRepairRuleResult allNormalResult = ApplyRepairRule(normalRule, allNormalDoc);
            ModelMesh allNormalMesh = allNormalResult.Document.Meshes[0];
            Check(allNormalResult.Success && allNormalResult.RemovedCount == 2 &&
                  allNormalMesh.Normals.Count == 0 &&
                  allNormalMesh.Faces[0].NormalIndices.Length == 0 &&
                  allNormalMesh.Positions.Count == 3 && allNormalMesh.TexCoords.Count == 3 &&
                  SequenceEqual(allNormalMesh.Faces[0].TexCoordIndices, 0, 1, 2) &&
                  BuildRepairDocumentSnapshot(allNormalDoc) == allNormalSnapshot,
                "S3-R: 全部法线未使用时法线规则应删除全部法线并将面法线数组规范化为空数组，保留无法线语义且不生成法线");

            // ---------- 无可删除数据 / 无面模型 / 空网格 ----------
            ModelDocument noUnusedDoc = ReadRepairFixture(codec, "repair_no_unused.obj");
            string noUnusedSnapshot = BuildRepairDocumentSnapshot(noUnusedDoc);
            ModelRepairRuleResult nuV = ApplyRepairRule(vertexRule, noUnusedDoc);
            ModelRepairRuleResult nuT = ApplyRepairRule(texCoordRule, noUnusedDoc);
            ModelRepairRuleResult nuN = ApplyRepairRule(normalRule, noUnusedDoc);
            Check(nuV.Success && nuT.Success && nuN.Success &&
                  nuV.RemovedCount == 0 && nuT.RemovedCount == 0 && nuN.RemovedCount == 0 &&
                  BuildRepairDocumentSnapshot(noUnusedDoc) == noUnusedSnapshot,
                "S3-R: 全部数据均被引用时三条规则应成功且删除数量均为 0，源文档不变");
            CheckRepairResultIsolated(noUnusedDoc, nuV.Document, "0 删除的未使用顶点规则");
            CheckRepairResultIsolated(noUnusedDoc, nuT.Document, "0 删除的未使用 UV 规则");
            CheckRepairResultIsolated(noUnusedDoc, nuN.Document, "0 删除的未使用法线规则");

            ModelDocument noFaceDoc = ReadRepairFixture(codec, "repair_no_faces.obj");
            string noFaceSnapshot = BuildRepairDocumentSnapshot(noFaceDoc);
            ModelRepairRuleResult nfV = ApplyRepairRule(vertexRule, noFaceDoc);
            ModelRepairRuleResult nfT = ApplyRepairRule(texCoordRule, noFaceDoc);
            ModelRepairRuleResult nfN = ApplyRepairRule(normalRule, noFaceDoc);
            Check(nfV.Success && nfV.RemovedCount == 0 && nfT.Success && nfT.RemovedCount == 0 &&
                  nfN.Success && nfN.RemovedCount == 0 &&
                  nfV.Document.Meshes[0].Positions.Count == 3 &&
                  nfT.Document.Meshes[0].TexCoords.Count == 1 &&
                  nfN.Document.Meshes[0].Normals.Count == 1 &&
                  BuildRepairDocumentSnapshot(noFaceDoc) == noFaceSnapshot,
                "S3-R: 无面模型不应被规则删除任何顶点/UV/法线（与检测器只报 no_faces 一致）");

            ModelDocument commentDoc = ReadRepairFixture(codec, "repair_comment_only.obj");
            ModelRepairRuleResult commentV = ApplyRepairRule(vertexRule, commentDoc);
            ModelRepairRuleResult commentT = ApplyRepairRule(texCoordRule, commentDoc);
            ModelRepairRuleResult commentN = ApplyRepairRule(normalRule, commentDoc);
            Check(commentV.Success && commentT.Success && commentN.Success &&
                  commentV.RemovedCount == 0 && commentT.RemovedCount == 0 && commentN.RemovedCount == 0 &&
                  commentV.Document.Meshes.Count == 1 && commentV.Document.Meshes[0].Positions.Count == 0 &&
                  commentV.Document.Meshes[0].Faces.Count == 0,
                "S3-R: 空网格（无几何数据）执行规则应成功且 0 删除，不产生异常");

            // ---------- 材质与节点引用保持不变 ----------
            ModelDocument matDoc = ReadRepairFixture(codec, "repair_materials_unused.obj");
            string matSnapshot = BuildRepairDocumentSnapshot(matDoc);
            ModelRepairRuleResult matResult = ApplyRepairRule(vertexRule, matDoc);
            Check(matResult.Success && matResult.RemovedCount == 1 &&
                  matResult.Document.Materials.Count == 2 &&
                  matResult.Document.Materials[0].Name == "unused_mat" &&
                  matResult.Document.Materials[1].Name == "used_mat" &&
                  matResult.Document.Meshes[0].Faces[0].MaterialIndex == 1 &&
                  BuildRepairDocumentSnapshot(matDoc) == matSnapshot,
                "S3-R: 修复未使用顶点应保持材质列表顺序/名称与面的材质引用不变（不删除未使用材质）");
            CheckRepairResultIsolated(matDoc, matResult.Document, "含材质文档的未使用顶点规则");

            ModelDocument resetDoc = ReadRepairFixture(codec, "repair_material_reset.obj");
            string resetSnapshot = BuildRepairDocumentSnapshot(resetDoc);
            ModelRepairRuleResult resetResult = ApplyRepairRule(vertexRule, resetDoc);
            Check(resetResult.Success && resetResult.RemovedCount == 1 &&
                  resetResult.Document.Meshes[0].Faces.Count == 2 &&
                  resetResult.Document.Meshes[0].Faces[0].MaterialIndex == 0 &&
                  resetResult.Document.Meshes[0].Faces[1].MaterialIndex == -1 &&
                  SequenceEqual(resetResult.Document.Meshes[0].Faces[0].PositionIndices, 0, 1, 2) &&
                  SequenceEqual(resetResult.Document.Meshes[0].Faces[1].PositionIndices, 0, 1, 2) &&
                  BuildRepairDocumentSnapshot(resetDoc) == resetSnapshot,
                "S3-R: 材质面之后无材质面的文档，规则仍应保留各面材质索引并正确重映射顶点");

            // ---------- 精确数量：超过检测报告 100 条上限 ----------
            string largePath = RepairFixture("repair_large_unused.obj");
            ModelInspectionReport largeReport = codec.Inspect(largePath);
            Check(largeReport.InspectionSupported &&
                  CountIssuesWithCode(largeReport, "unused_vertex") == 100 &&
                  CountIssuesWithCode(largeReport, "unused_texcoord") == 100 &&
                  CountIssuesWithCode(largeReport, "unused_normal") == 100 &&
                  ContainsIssueCode(largeReport, "issue_limit_reached"),
                "S3-R: 检测报告对每类未使用数据最多列出 100 条并合并 issue_limit_reached（规则精确数量不能依赖报告条数）");
            ModelDocument largeDoc = ReadRepairFixture(codec, "repair_large_unused.obj");
            string largeSnapshot = BuildRepairDocumentSnapshot(largeDoc);
            ModelRepairRuleResult largeV = ApplyRepairRule(vertexRule, largeDoc);
            ModelRepairRuleResult largeT = ApplyRepairRule(texCoordRule, largeV.Document);
            ModelRepairRuleResult largeN = ApplyRepairRule(normalRule, largeT.Document);
            ModelMesh largeMesh = largeN.Document.Meshes[0];
            Check(largeV.Success && largeV.RemovedCount == 105 &&
                  largeT.Success && largeT.RemovedCount == 105 &&
                  largeN.Success && largeN.RemovedCount == 105 &&
                  largeMesh.Positions.Count == 3 && largeMesh.TexCoords.Count == 3 &&
                  largeMesh.Normals.Count == 1 &&
                  SequenceEqual(largeMesh.Faces[0].PositionIndices, 0, 1, 2) &&
                  SequenceEqual(largeMesh.Faces[0].TexCoordIndices, 0, 1, 2) &&
                  SequenceEqual(largeMesh.Faces[0].NormalIndices, 0, 0, 0) &&
                  BuildRepairDocumentSnapshot(largeDoc) == largeSnapshot,
                "S3-R: 规则实际删除数量应基于文档精确计算（各 105 个），不受检测报告 100 条上限影响");
        }

        private static void TestObjRepairRuleEdgeCases()
        {
            var vertexRule = new UnusedVertexRepairRule();
            var texCoordRule = new UnusedTexCoordRepairRule();
            var normalRule = new UnusedNormalRepairRule();

            // ---------- 富文档：多网格/多节点/多材质/纹理/材质库/警告 + 深拷贝隔离 ----------
            ModelDocument richDoc = NewRichRepairDocument();
            string richSnapshot = BuildRepairDocumentSnapshot(richDoc);
            ModelRepairRuleResult richV = ApplyRepairRule(vertexRule, richDoc);
            Check(richV.Success && richV.RemovedCount == 1 &&
                  richV.Document.Meshes.Count == 2 &&
                  richV.Document.Meshes[0].Positions.Count == 3 &&
                  richV.Document.Meshes[1].Positions.Count == 3 &&
                  BuildRepairDocumentSnapshot(richDoc) == richSnapshot,
                "S3-R: 多网格文档未使用顶点规则应只删除含未使用顶点网格的 1 个顶点，其他网格不变且源文档不变");
            CheckRepairResultIsolated(richDoc, richV.Document, "多网格富文档的未使用顶点规则");

            ModelRepairRuleResult richT = ApplyRepairRule(texCoordRule, richDoc);
            Check(richT.Success && richT.RemovedCount == 3 &&
                  richT.Document.Meshes[0].TexCoords.Count == 3 &&
                  richT.Document.Meshes[1].TexCoords.Count == 1 &&
                  BuildRepairDocumentSnapshot(richDoc) == richSnapshot,
                "S3-R: 多网格文档未使用 UV 规则应跨网格分别重映射（共删除 3 个：网格1 2 个 + 网格2 1 个）");
            CheckRepairResultIsolated(richDoc, richT.Document, "多网格富文档的未使用 UV 规则");

            ModelRepairRuleResult richN = ApplyRepairRule(normalRule, richDoc);
            Check(richN.Success && richN.RemovedCount == 2 &&
                  richN.Document.Meshes[0].Normals.Count == 2 &&
                  richN.Document.Meshes[1].Normals.Count == 1 &&
                  BuildRepairDocumentSnapshot(richDoc) == richSnapshot,
                "S3-R: 多网格文档未使用法线规则应只删除含未使用法线的网格中的 2 个法线");
            CheckRepairResultIsolated(richDoc, richN.Document, "多网格富文档的未使用法线规则");

            ModelRepairRuleResult richC1 = ApplyRepairRule(vertexRule, richDoc);
            ModelRepairRuleResult richC2 = ApplyRepairRule(texCoordRule, richC1.Document);
            ModelRepairRuleResult richC3 = ApplyRepairRule(normalRule, richC2.Document);
            ModelMesh rcMesh1 = richC3.Document.Meshes[0];
            ModelMesh rcMesh2 = richC3.Document.Meshes[1];
            bool richValuesPreserved =
                richC3.Document.SourceFormat == "obj" &&
                richC3.Document.Capabilities == richDoc.Capabilities &&
                richC3.Document.SourcePath == richDoc.SourcePath &&
                richC3.Document.Hierarchy.Count == 3 &&
                richC3.Document.Hierarchy[0].Name == "Root" && richC3.Document.Hierarchy[0].ParentIndex == -1 && richC3.Document.Hierarchy[0].MeshIndex == 0 &&
                richC3.Document.Hierarchy[1].Name == "Group" && richC3.Document.Hierarchy[1].ParentIndex == 0 && richC3.Document.Hierarchy[1].MeshIndex == 0 &&
                richC3.Document.Hierarchy[2].Name == "Second" && richC3.Document.Hierarchy[2].ParentIndex == -1 && richC3.Document.Hierarchy[2].MeshIndex == 1 &&
                richC3.Document.Materials.Count == 2 &&
                richC3.Document.Materials[0].Name == "unused_mat" &&
                richC3.Document.Materials[0].DiffuseColor.X == 0.1f && richC3.Document.Materials[0].DiffuseColor.Y == 0.2f && richC3.Document.Materials[0].DiffuseColor.Z == 0.3f &&
                richC3.Document.Materials[0].DiffuseTextureIndex == 1 &&
                richC3.Document.Materials[1].Name == "used_mat" &&
                richC3.Document.Materials[1].DiffuseColor.X == 0.4f && richC3.Document.Materials[1].DiffuseColor.Y == 0.5f && richC3.Document.Materials[1].DiffuseColor.Z == 0.6f &&
                richC3.Document.Materials[1].DiffuseTextureIndex == 0 &&
                richC3.Document.Textures.Count == 2 &&
                richC3.Document.Textures[0].Name == "tex0" && richC3.Document.Textures[0].Path == "textures/tex0.png" && !richC3.Document.Textures[0].IsEmbedded &&
                richC3.Document.Textures[1].Name == "tex1" && richC3.Document.Textures[1].Path == "textures/tex1.png" && richC3.Document.Textures[1].IsEmbedded &&
                richC3.Document.MaterialLibraryReferences.Count == 1 && richC3.Document.MaterialLibraryReferences[0] == "original.mtl" &&
                richC3.Document.Warnings.Count == 1 && richC3.Document.Warnings[0] == "parse warning";
            Check(richValuesPreserved,
                "S3-R: 修复应完整保留能力声明、源路径、节点层级、材质颜色/纹理引用、纹理列表、mtllib 与警告等未修改字段");
            Check(rcMesh1.Positions.Count == 3 && rcMesh1.TexCoords.Count == 3 && rcMesh1.Normals.Count == 2 &&
                  SequenceEqual(rcMesh1.Faces[0].PositionIndices, 0, 1, 2) &&
                  SequenceEqual(rcMesh1.Faces[0].TexCoordIndices, -1, 0, 1) &&
                  SequenceEqual(rcMesh1.Faces[0].NormalIndices, 0, -1, 1) &&
                  rcMesh1.Faces[0].MaterialIndex == 1 && rcMesh1.Faces[0].NodeIndex == 1 &&
                  SequenceEqual(rcMesh1.Faces[1].PositionIndices, 1, 2, 0) &&
                  SequenceEqual(rcMesh1.Faces[1].TexCoordIndices, 0, 1, 2) &&
                  SequenceEqual(rcMesh1.Faces[1].NormalIndices, 0, 1, 0) &&
                  rcMesh1.Faces[1].MaterialIndex == 0 && rcMesh1.Faces[1].NodeIndex == 0,
                "S3-R: 网格 1 混合缺失角点 -1 与共享索引在组合修复后应精确保留/重映射");
            Check(rcMesh2.Positions.Count == 3 && rcMesh2.TexCoords.Count == 1 && rcMesh2.Normals.Count == 1 &&
                  SequenceEqual(rcMesh2.Faces[0].PositionIndices, 0, 1, 2) &&
                  SequenceEqual(rcMesh2.Faces[0].TexCoordIndices, 0, 0, 0) &&
                  SequenceEqual(rcMesh2.Faces[0].NormalIndices, 0, 0, 0) &&
                  rcMesh2.Faces[0].MaterialIndex == 1 && rcMesh2.Faces[0].NodeIndex == 2,
                "S3-R: 网格 2 的本地索引应独立重映射且不串用网格 1 的索引");
            Check(BuildRepairDocumentSnapshot(richDoc) == richSnapshot,
                "S3-R: 多网格富文档执行全部规则后源文档应完全未变");
            CheckRepairResultIsolated(richDoc, richC3.Document, "多网格富文档组合规则");

            // 直接修改返回文档内部集合/数组/对象，验证源文档仍完全不变
            string richBeforeMutation = BuildRepairDocumentSnapshot(richDoc);
            richC3.Document.Hierarchy[0].Name = "MUTATED_NODE";
            richC3.Document.Materials[0].Name = "MUTATED_MAT";
            richC3.Document.Textures[0].Name = "MUTATED_TEX";
            richC3.Document.MaterialLibraryReferences[0] = "MUTATED_MTL";
            richC3.Document.Warnings[0] = "MUTATED_WARNING";
            richC3.Document.Meshes[0].Positions.Clear();
            richC3.Document.Meshes[0].TexCoords.Clear();
            richC3.Document.Meshes[0].Normals.Clear();
            richC3.Document.Meshes[0].Faces[0].PositionIndices[0] = 99;
            richC3.Document.Meshes[0].Faces[0].TexCoordIndices[0] = 99;
            richC3.Document.Meshes[0].Faces[0].NormalIndices[0] = 99;
            richC3.Document.Meshes[0].Faces.Clear();
            Check(BuildRepairDocumentSnapshot(richDoc) == richBeforeMutation,
                "S3-R: 修改返回文档的集合/节点/材质/纹理/面数组后源文档仍应完全不变（无共享可变引用）");

            // ---------- 空文档 / 空上下文 / 空模型文档 ----------
            var allRules = new IModelRepairRule[] { vertexRule, texCoordRule, normalRule };
            for (int i = 0; i < allRules.Length; i++)
            {
                IModelRepairRule rule = allRules[i];
                ModelRepairRuleResult nullContext = rule.Apply(null);
                ModelRepairRuleResult nullDocument = rule.Apply(new ModelRepairContext(null));
                ModelRepairRuleResult emptyDocument = rule.Apply(new ModelRepairContext(new ModelDocument("obj", ModelCapabilities.Mesh)));
                Check(!nullContext.Success && nullContext.Document == null && nullContext.RemovedCount == 0 &&
                      nullContext.RuleId == rule.RuleId && nullContext.Message.Contains("上下文"),
                    $"S3-R: {rule.RuleId} 上下文为 null 应明确失败且不返回文档");
                Check(!nullDocument.Success && nullDocument.Document == null && nullDocument.RemovedCount == 0 &&
                      nullDocument.RuleId == rule.RuleId && nullDocument.Message.Contains("模型文档为空"),
                    $"S3-R: {rule.RuleId} 文档为 null 应明确失败且不返回文档");
                Check(!emptyDocument.Success && emptyDocument.Document == null && emptyDocument.RemovedCount == 0 &&
                      emptyDocument.RuleId == rule.RuleId && emptyDocument.Message.Contains("没有网格"),
                    $"S3-R: {rule.RuleId} 空文档（无网格）应明确失败且不返回部分修复文档");
            }

            // ---------- 非法索引 / 越界索引 / 非法引用：必须明确失败、不部分修复、不改源文档 ----------
            ModelDocument badPosOutOfRange = NewMinimalRepairDocument();
            badPosOutOfRange.Meshes[0].Faces[0].PositionIndices[0] = 7;
            string badPosSnapshot = BuildRepairDocumentSnapshot(badPosOutOfRange);
            ModelRepairRuleResult badPosResult = ApplyRepairRule(vertexRule, badPosOutOfRange);
            Check(!badPosResult.Success && badPosResult.Document == null && badPosResult.RemovedCount == 0 &&
                  badPosResult.RuleId == vertexRule.RuleId &&
                  badPosResult.Message.Contains("顶点索引") && badPosResult.Message.Contains("越界") &&
                  BuildRepairDocumentSnapshot(badPosOutOfRange) == badPosSnapshot,
                "S3-R: 面顶点索引越界时顶点规则应明确失败、不返回文档且源文档不变");
            ModelRepairRuleResult crossRuleOnBadDoc = ApplyRepairRule(texCoordRule, badPosOutOfRange);
            Check(!crossRuleOnBadDoc.Success && crossRuleOnBadDoc.Document == null &&
                  crossRuleOnBadDoc.Message.Contains("顶点索引"),
                "S3-R: 文档存在非法顶点索引时其他规则也应整篇校验失败，不做部分修复");

            ModelDocument badPosNegative = NewMinimalRepairDocument();
            badPosNegative.Meshes[0].Faces[0].PositionIndices[1] = -1;
            string badPosNegativeSnapshot = BuildRepairDocumentSnapshot(badPosNegative);
            ModelRepairRuleResult badPosNegativeResult = ApplyRepairRule(vertexRule, badPosNegative);
            Check(!badPosNegativeResult.Success && badPosNegativeResult.Document == null &&
                  badPosNegativeResult.Message.Contains("顶点索引") && badPosNegativeResult.Message.Contains("非法") &&
                  BuildRepairDocumentSnapshot(badPosNegative) == badPosNegativeSnapshot,
                "S3-R: 面顶点索引为负数时顶点规则应明确失败（非法索引），不改源文档");

            ModelDocument badTexOutOfRange = NewMinimalRepairDocument();
            badTexOutOfRange.Meshes[0].Faces[0].TexCoordIndices[0] = 9;
            string badTexSnapshot = BuildRepairDocumentSnapshot(badTexOutOfRange);
            ModelRepairRuleResult badTexResult = ApplyRepairRule(texCoordRule, badTexOutOfRange);
            Check(!badTexResult.Success && badTexResult.Document == null && badTexResult.RemovedCount == 0 &&
                  badTexResult.Message.Contains("纹理坐标索引") && badTexResult.Message.Contains("越界") &&
                  BuildRepairDocumentSnapshot(badTexOutOfRange) == badTexSnapshot,
                "S3-R: 纹理坐标索引越界时 UV 规则应明确失败，不返回部分修复文档");

            ModelDocument badTexNegative = NewMinimalRepairDocument();
            badTexNegative.Meshes[0].Faces[0].TexCoordIndices[1] = -2;
            ModelRepairRuleResult badTexNegativeResult = ApplyRepairRule(texCoordRule, badTexNegative);
            Check(!badTexNegativeResult.Success && badTexNegativeResult.Document == null &&
                  badTexNegativeResult.Message.Contains("纹理坐标索引") && badTexNegativeResult.Message.Contains("越界或非法"),
                "S3-R: 纹理坐标索引小于 -1（非法缺失标记）时 UV 规则应明确失败");

            ModelDocument badNormalOutOfRange = NewMinimalRepairDocument();
            badNormalOutOfRange.Meshes[0].Faces[0].NormalIndices[0] = 6;
            string badNormalSnapshot = BuildRepairDocumentSnapshot(badNormalOutOfRange);
            ModelRepairRuleResult badNormalResult = ApplyRepairRule(normalRule, badNormalOutOfRange);
            Check(!badNormalResult.Success && badNormalResult.Document == null && badNormalResult.RemovedCount == 0 &&
                  badNormalResult.Message.Contains("法线索引") && badNormalResult.Message.Contains("越界") &&
                  BuildRepairDocumentSnapshot(badNormalOutOfRange) == badNormalSnapshot,
                "S3-R: 法线索引越界时法线规则应明确失败，不返回部分修复文档");

            ModelDocument badNormalNegative = NewMinimalRepairDocument();
            badNormalNegative.Meshes[0].Faces[0].NormalIndices[1] = -3;
            ModelRepairRuleResult badNormalNegativeResult = ApplyRepairRule(normalRule, badNormalNegative);
            Check(!badNormalNegativeResult.Success && badNormalNegativeResult.Document == null &&
                  badNormalNegativeResult.Message.Contains("法线索引"),
                "S3-R: 法线索引小于 -1（非法缺失标记）时法线规则应明确失败");

            ModelDocument badMaterialDoc = NewMinimalRepairDocument();
            badMaterialDoc.Meshes[0].Faces[0] = new ModelFace(
                badMaterialDoc.Meshes[0].Faces[0].PositionIndices,
                badMaterialDoc.Meshes[0].Faces[0].TexCoordIndices,
                badMaterialDoc.Meshes[0].Faces[0].NormalIndices,
                5);
            string badMaterialSnapshot = BuildRepairDocumentSnapshot(badMaterialDoc);
            ModelRepairRuleResult badMaterialResult = ApplyRepairRule(vertexRule, badMaterialDoc);
            Check(!badMaterialResult.Success && badMaterialResult.Document == null &&
                  badMaterialResult.Message.Contains("材质索引") &&
                  BuildRepairDocumentSnapshot(badMaterialDoc) == badMaterialSnapshot,
                "S3-R: 面材质索引超出范围时规则应明确失败且不改源文档");

            ModelDocument badNodeDoc = NewMinimalRepairDocument();
            badNodeDoc.Meshes[0].Faces[0].NodeIndex = 3;
            ModelRepairRuleResult badNodeResult = ApplyRepairRule(vertexRule, badNodeDoc);
            Check(!badNodeResult.Success && badNodeResult.Document == null &&
                  badNodeResult.Message.Contains("节点索引"),
                "S3-R: 面节点索引超出范围时规则应明确失败");

            ModelDocument badNullFaceDoc = NewMinimalRepairDocument();
            badNullFaceDoc.Meshes[0].Faces.Add(null);
            ModelRepairRuleResult badNullFaceResult = ApplyRepairRule(vertexRule, badNullFaceDoc);
            Check(!badNullFaceResult.Success && badNullFaceResult.Document == null &&
                  badNullFaceResult.Message.Contains("为 null"),
                "S3-R: 面列表中包含 null 时规则应明确失败而不抛出异常");

            ModelDocument badHierarchyDoc = NewMinimalRepairDocument();
            badHierarchyDoc.Hierarchy.Add(new ModelNode { Name = "Bad", ParentIndex = 5, MeshIndex = 0 });
            ModelRepairRuleResult badHierarchyResult = ApplyRepairRule(vertexRule, badHierarchyDoc);
            Check(!badHierarchyResult.Success && badHierarchyResult.Document == null &&
                  badHierarchyResult.Message.Contains("父节点索引"),
                "S3-R: 层级父节点索引非法时规则应明确失败");

            // 合法最小程序化文档：三条规则应均成功且 0 删除（所有数据都被引用）
            ModelDocument minimalDoc = NewMinimalRepairDocument();
            string minimalSnapshot = BuildRepairDocumentSnapshot(minimalDoc);
            ModelRepairRuleResult minV = ApplyRepairRule(vertexRule, minimalDoc);
            ModelRepairRuleResult minT = ApplyRepairRule(texCoordRule, minimalDoc);
            ModelRepairRuleResult minN = ApplyRepairRule(normalRule, minimalDoc);
            Check(minV.Success && minT.Success && minN.Success &&
                  minV.RemovedCount == 0 && minT.RemovedCount == 0 && minN.RemovedCount == 0 &&
                  BuildRepairDocumentSnapshot(minimalDoc) == minimalSnapshot,
                "S3-R: 合法程序化文档（含 -1 缺失角点）三条规则应成功且 0 删除，源文档不变");

            // ---------- 程序化精确混合映射：-1 与空数组混合 ----------
            ModelDocument mixedProgrammatic = NewMinimalRepairDocument();
            mixedProgrammatic.Meshes[0].TexCoords.Clear();
            mixedProgrammatic.Meshes[0].TexCoords.Add(new ModelVector2(9f, 9f));   // #0 未使用
            mixedProgrammatic.Meshes[0].TexCoords.Add(new ModelVector2(0f, 0f));   // #1 使用
            mixedProgrammatic.Meshes[0].TexCoords.Add(new ModelVector2(8f, 8f));   // #2 未使用
            mixedProgrammatic.Meshes[0].TexCoords.Add(new ModelVector2(1f, 0f));   // #3 使用
            mixedProgrammatic.Meshes[0].TexCoords.Add(new ModelVector2(7f, 7f));   // #4 未使用
            mixedProgrammatic.Meshes[0].Normals.Clear();
            mixedProgrammatic.Meshes[0].Normals.Add(new ModelVector3(0f, 0f, 0f)); // #0 使用（保留原值 0 向量，不修改数值）
            mixedProgrammatic.Meshes[0].Normals.Add(new ModelVector3(6f, 6f, 6f)); // #1 未使用
            mixedProgrammatic.Meshes[0].Normals.Add(new ModelVector3(0f, 1f, 0f)); // #2 使用
            mixedProgrammatic.Meshes[0].Normals.Add(new ModelVector3(5f, 5f, 5f)); // #3 未使用
            mixedProgrammatic.Meshes[0].Faces.Clear();
            mixedProgrammatic.Meshes[0].Faces.Add(new ModelFace(new[] { 0, 1, 2 }, new[] { -1, 1, 3 }, new[] { 2, -1, 0 }, 0));
            mixedProgrammatic.Meshes[0].Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, new[] { -1, -1, -1 }, 0));
            string mixedProgrammaticSnapshot = BuildRepairDocumentSnapshot(mixedProgrammatic);
            ModelRepairRuleResult mpT = ApplyRepairRule(texCoordRule, mixedProgrammatic);
            ModelRepairRuleResult mpN = ApplyRepairRule(normalRule, mixedProgrammatic);
            Check(mpT.Success && mpT.RemovedCount == 3 &&
                  mpT.Document.Meshes[0].TexCoords.Count == 2 &&
                  mpT.Document.Meshes[0].TexCoords[0].X == 0f && mpT.Document.Meshes[0].TexCoords[0].Y == 0f &&
                  mpT.Document.Meshes[0].TexCoords[1].X == 1f && mpT.Document.Meshes[0].TexCoords[1].Y == 0f &&
                  SequenceEqual(mpT.Document.Meshes[0].Faces[0].TexCoordIndices, -1, 0, 1) &&
                  mpT.Document.Meshes[0].Faces[1].TexCoordIndices.Length == 0 &&
                  BuildRepairDocumentSnapshot(mixedProgrammatic) == mixedProgrammaticSnapshot,
                "S3-R: UV 规则应删除 3 个未引用 UV，保留 -1 缺失标记与空数组，并正确重映射有效索引");
            Check(mpN.Success && mpN.RemovedCount == 2 &&
                  mpN.Document.Meshes[0].Normals.Count == 2 &&
                  mpN.Document.Meshes[0].Normals[0].X == 0f && mpN.Document.Meshes[0].Normals[0].Y == 0f && mpN.Document.Meshes[0].Normals[0].Z == 0f &&
                  mpN.Document.Meshes[0].Normals[1].Y == 1f &&
                  SequenceEqual(mpN.Document.Meshes[0].Faces[0].NormalIndices, 1, -1, 0) &&
                  SequenceEqual(mpN.Document.Meshes[0].Faces[1].NormalIndices, -1, -1, -1) &&
                  BuildRepairDocumentSnapshot(mixedProgrammatic) == mixedProgrammaticSnapshot,
                "S3-R: 法线规则应删除 2 个未引用法线，保留 -1 缺失标记，并正确重映射有效索引（不修改法线数值）");
        }

        private static ModelRepairRuleResult ApplyRepairRule(IModelRepairRule rule, ModelDocument document)
        {
            return rule.Apply(new ModelRepairContext(document));
        }

        private static ModelDocument ReadRepairFixture(ObjModelCodec codec, string fileName)
        {
            ModelReadResult read = codec.Read(RepairFixture(fileName));
            Check(read.Success && read.Document != null, "S3-R: 修复夹具应成功读取：" + fileName);
            return read.Document;
        }

        private static string RepairFixture(string fileName)
        {
            return Path.Combine(_dir, "repair", fileName);
        }

        private static ModelDocument NewMinimalRepairDocument()
        {
            ModelCapabilities capabilities =
                ModelCapabilities.Recognize | ModelCapabilities.Read | ModelCapabilities.Inspect |
                ModelCapabilities.Mesh | ModelCapabilities.Normals | ModelCapabilities.TexCoords |
                ModelCapabilities.Materials;
            var doc = new ModelDocument("obj", capabilities, @"C:\source\minimal.obj");
            doc.Materials.Add(new ModelMaterial { Name = "m" });
            var mesh = new ModelMesh { Name = "minimal" };
            mesh.Positions.Add(new ModelVector3(0f, 0f, 0f));
            mesh.Positions.Add(new ModelVector3(1f, 0f, 0f));
            mesh.Positions.Add(new ModelVector3(0f, 1f, 0f));
            mesh.TexCoords.Add(new ModelVector2(0f, 0f));
            mesh.TexCoords.Add(new ModelVector2(1f, 0f));
            mesh.Normals.Add(new ModelVector3(0f, 0f, 1f));
            mesh.Normals.Add(new ModelVector3(0f, 1f, 0f));
            mesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1, -1 }, new[] { 1, -1, 0 }, 0));
            doc.Meshes.Add(mesh);
            return doc;
        }

        private static ModelDocument NewRichRepairDocument()
        {
            ModelCapabilities capabilities =
                ModelCapabilities.Recognize | ModelCapabilities.Read | ModelCapabilities.Inspect |
                ModelCapabilities.Write | ModelCapabilities.Mesh | ModelCapabilities.Normals |
                ModelCapabilities.TexCoords | ModelCapabilities.Materials | ModelCapabilities.Textures |
                ModelCapabilities.Hierarchy | ModelCapabilities.Skins | ModelCapabilities.Animations;
            var doc = new ModelDocument("obj", capabilities, @"C:\source\rich.obj");
            doc.Hierarchy.Add(new ModelNode { Name = "Root", ParentIndex = -1, MeshIndex = 0 });
            doc.Hierarchy.Add(new ModelNode { Name = "Group", ParentIndex = 0, MeshIndex = 0 });
            doc.Hierarchy.Add(new ModelNode { Name = "Second", ParentIndex = -1, MeshIndex = 1 });
            doc.Materials.Add(new ModelMaterial
            {
                Name = "unused_mat",
                DiffuseColor = new ModelVector3(0.1f, 0.2f, 0.3f),
                DiffuseTextureIndex = 1
            });
            doc.Materials.Add(new ModelMaterial
            {
                Name = "used_mat",
                DiffuseColor = new ModelVector3(0.4f, 0.5f, 0.6f),
                DiffuseTextureIndex = 0
            });
            doc.Textures.Add(new ModelTexture { Name = "tex0", Path = "textures/tex0.png", IsEmbedded = false });
            doc.Textures.Add(new ModelTexture { Name = "tex1", Path = "textures/tex1.png", IsEmbedded = true });
            doc.MaterialLibraryReferences.Add("original.mtl");
            doc.Warnings.Add("parse warning");

            var mesh1 = new ModelMesh { Name = "mesh1" };
            mesh1.Positions.Add(new ModelVector3(0f, 0f, 0f));
            mesh1.Positions.Add(new ModelVector3(1f, 0f, 0f));
            mesh1.Positions.Add(new ModelVector3(0f, 1f, 0f));
            mesh1.Positions.Add(new ModelVector3(9f, 9f, 9f));
            mesh1.TexCoords.Add(new ModelVector2(9f, 9f));
            mesh1.TexCoords.Add(new ModelVector2(0f, 0f));
            mesh1.TexCoords.Add(new ModelVector2(1f, 0f));
            mesh1.TexCoords.Add(new ModelVector2(0f, 1f));
            mesh1.TexCoords.Add(new ModelVector2(8f, 8f));
            mesh1.Normals.Add(new ModelVector3(0f, 0f, 1f));
            mesh1.Normals.Add(new ModelVector3(7f, 7f, 7f));
            mesh1.Normals.Add(new ModelVector3(0f, 1f, 0f));
            mesh1.Normals.Add(new ModelVector3(6f, 6f, 6f));
            mesh1.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, new[] { -1, 1, 2 }, new[] { 0, -1, 2 }, 1) { NodeIndex = 1 });
            mesh1.Faces.Add(new ModelFace(new[] { 1, 2, 0 }, new[] { 1, 2, 3 }, new[] { 0, 2, 0 }, 0) { NodeIndex = 0 });
            doc.Meshes.Add(mesh1);

            var mesh2 = new ModelMesh { Name = "mesh2" };
            mesh2.Positions.Add(new ModelVector3(0f, 0f, 0f));
            mesh2.Positions.Add(new ModelVector3(2f, 0f, 0f));
            mesh2.Positions.Add(new ModelVector3(0f, 2f, 0f));
            mesh2.TexCoords.Add(new ModelVector2(0f, 0f));
            mesh2.TexCoords.Add(new ModelVector2(0.5f, 0.5f));
            mesh2.Normals.Add(new ModelVector3(0f, 0f, 1f));
            mesh2.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, new[] { 1, 1, 1 }, new[] { 0, 0, 0 }, 1) { NodeIndex = 2 });
            doc.Meshes.Add(mesh2);
            return doc;
        }

        private static void CheckRepairResultIsolated(ModelDocument source, ModelDocument result, string label)
        {
            bool isolated = source != null && result != null && !ReferenceEquals(source, result) &&
                            !ReferenceEquals(source.Meshes, result.Meshes) &&
                            !ReferenceEquals(source.Hierarchy, result.Hierarchy) &&
                            !ReferenceEquals(source.Materials, result.Materials) &&
                            !ReferenceEquals(source.Textures, result.Textures) &&
                            !ReferenceEquals(source.MaterialLibraryReferences, result.MaterialLibraryReferences) &&
                            !ReferenceEquals(source.Warnings, result.Warnings) &&
                            source.Meshes.Count == result.Meshes.Count &&
                            source.Hierarchy.Count == result.Hierarchy.Count &&
                            source.Materials.Count == result.Materials.Count &&
                            source.Textures.Count == result.Textures.Count;

            if (isolated)
            {
                for (int i = 0; i < source.Hierarchy.Count; i++)
                {
                    if (source.Hierarchy[i] != null && result.Hierarchy[i] != null &&
                        ReferenceEquals(source.Hierarchy[i], result.Hierarchy[i]))
                    {
                        isolated = false;
                    }
                }

                for (int i = 0; i < source.Materials.Count; i++)
                {
                    if (source.Materials[i] != null && result.Materials[i] != null &&
                        ReferenceEquals(source.Materials[i], result.Materials[i]))
                    {
                        isolated = false;
                    }
                }

                for (int i = 0; i < source.Textures.Count; i++)
                {
                    if (source.Textures[i] != null && result.Textures[i] != null &&
                        ReferenceEquals(source.Textures[i], result.Textures[i]))
                    {
                        isolated = false;
                    }
                }

                for (int mi = 0; mi < source.Meshes.Count && isolated; mi++)
                {
                    ModelMesh a = source.Meshes[mi];
                    ModelMesh b = result.Meshes[mi];
                    if (a == null || b == null || ReferenceEquals(a, b) ||
                        ReferenceEquals(a.Positions, b.Positions) ||
                        ReferenceEquals(a.TexCoords, b.TexCoords) ||
                        ReferenceEquals(a.Normals, b.Normals) ||
                        ReferenceEquals(a.Faces, b.Faces) ||
                        a.Faces.Count != b.Faces.Count)
                    {
                        isolated = false;
                        break;
                    }

                    for (int fi = 0; fi < a.Faces.Count; fi++)
                    {
                        ModelFace fa = a.Faces[fi];
                        ModelFace fb = b.Faces[fi];
                        if (fa == null || fb == null || ReferenceEquals(fa, fb) ||
                            ReferenceEquals(fa.PositionIndices, fb.PositionIndices) ||
                            ArraysShareMutableStorage(fa.TexCoordIndices, fb.TexCoordIndices) ||
                            ArraysShareMutableStorage(fa.NormalIndices, fb.NormalIndices))
                        {
                            isolated = false;
                            break;
                        }
                    }
                }
            }

            Check(isolated, $"S3-R: {label}返回的新文档应与源文档不共享任何可变集合/对象/数组引用");
        }

        private static bool ArraysShareMutableStorage(int[] a, int[] b)
        {
            if (ReferenceEquals(a, b))
            {
                // 空数组是不可变单例（Array.Empty），不视为共享可变集合。
                return a != null && a.Length > 0;
            }

            return false;
        }

        private static string BuildRepairDocumentSnapshot(ModelDocument doc)
        {
            if (doc == null)
            {
                return "<null>";
            }

            var sb = new StringBuilder();
            sb.Append("format=").Append(doc.SourceFormat)
                .Append("|caps=").Append((int)doc.Capabilities)
                .Append("|source=").Append(doc.SourcePath).Append('\n');

            sb.Append("hierarchy=").Append(doc.Hierarchy.Count).Append('\n');
            for (int i = 0; i < doc.Hierarchy.Count; i++)
            {
                ModelNode node = doc.Hierarchy[i];
                sb.Append("  node ").Append(i).Append('=');
                if (node == null)
                {
                    sb.Append("<null>");
                }
                else
                {
                    sb.Append(node.Name ?? "<null>").Append('|').Append(node.ParentIndex).Append('|').Append(node.MeshIndex);
                }

                sb.Append('\n');
            }

            sb.Append("materials=").Append(doc.Materials.Count).Append('\n');
            for (int i = 0; i < doc.Materials.Count; i++)
            {
                ModelMaterial material = doc.Materials[i];
                sb.Append("  material ").Append(i).Append('=');
                if (material == null)
                {
                    sb.Append("<null>");
                }
                else
                {
                    sb.Append(material.Name ?? "<null>").Append('|')
                        .Append(FormatRepairFloat(material.DiffuseColor.X)).Append(',')
                        .Append(FormatRepairFloat(material.DiffuseColor.Y)).Append(',')
                        .Append(FormatRepairFloat(material.DiffuseColor.Z)).Append('|')
                        .Append(material.DiffuseTextureIndex);
                }

                sb.Append('\n');
            }

            sb.Append("textures=").Append(doc.Textures.Count).Append('\n');
            for (int i = 0; i < doc.Textures.Count; i++)
            {
                ModelTexture texture = doc.Textures[i];
                sb.Append("  texture ").Append(i).Append('=');
                if (texture == null)
                {
                    sb.Append("<null>");
                }
                else
                {
                    sb.Append(texture.Name ?? "<null>").Append('|').Append(texture.Path ?? "<null>").Append('|').Append(texture.IsEmbedded);
                }

                sb.Append('\n');
            }

            sb.Append("mtllibs=").Append(doc.MaterialLibraryReferences.Count).Append('\n');
            for (int i = 0; i < doc.MaterialLibraryReferences.Count; i++)
            {
                sb.Append("  mtllib ").Append(i).Append('=').Append(doc.MaterialLibraryReferences[i] ?? "<null>").Append('\n');
            }

            sb.Append("warnings=").Append(doc.Warnings.Count).Append('\n');
            for (int i = 0; i < doc.Warnings.Count; i++)
            {
                sb.Append("  warning ").Append(i).Append('=').Append(doc.Warnings[i] ?? "<null>").Append('\n');
            }

            sb.Append("meshes=").Append(doc.Meshes.Count).Append('\n');
            for (int mi = 0; mi < doc.Meshes.Count; mi++)
            {
                ModelMesh mesh = doc.Meshes[mi];
                sb.Append("  mesh ").Append(mi).Append('=');
                if (mesh == null)
                {
                    sb.Append("<null>\n");
                    continue;
                }

                sb.Append(mesh.Name ?? "<null>")
                    .Append("|v=").Append(mesh.Positions.Count)
                    .Append("|vt=").Append(mesh.TexCoords.Count)
                    .Append("|vn=").Append(mesh.Normals.Count)
                    .Append("|f=").Append(mesh.Faces.Count).Append('\n');

                for (int i = 0; i < mesh.Positions.Count; i++)
                {
                    ModelVector3 p = mesh.Positions[i];
                    sb.Append("    v ").Append(i).Append('=').Append(FormatRepairFloat(p.X)).Append(',')
                        .Append(FormatRepairFloat(p.Y)).Append(',').Append(FormatRepairFloat(p.Z)).Append('\n');
                }

                for (int i = 0; i < mesh.TexCoords.Count; i++)
                {
                    ModelVector2 t = mesh.TexCoords[i];
                    sb.Append("    vt ").Append(i).Append('=').Append(FormatRepairFloat(t.X)).Append(',')
                        .Append(FormatRepairFloat(t.Y)).Append('\n');
                }

                for (int i = 0; i < mesh.Normals.Count; i++)
                {
                    ModelVector3 n = mesh.Normals[i];
                    sb.Append("    vn ").Append(i).Append('=').Append(FormatRepairFloat(n.X)).Append(',')
                        .Append(FormatRepairFloat(n.Y)).Append(',').Append(FormatRepairFloat(n.Z)).Append('\n');
                }

                for (int fi = 0; fi < mesh.Faces.Count; fi++)
                {
                    ModelFace face = mesh.Faces[fi];
                    sb.Append("    face ").Append(fi).Append('=');
                    if (face == null)
                    {
                        sb.Append("<null>");
                    }
                    else
                    {
                        sb.Append("p[").Append(string.Join(",", face.PositionIndices)).Append("]|vt[")
                            .Append(string.Join(",", face.TexCoordIndices)).Append("]|vn[")
                            .Append(string.Join(",", face.NormalIndices)).Append("]|mat=")
                            .Append(face.MaterialIndex).Append("|node=").Append(face.NodeIndex);
                    }

                    sb.Append('\n');
                }
            }

            return sb.ToString();
        }

        private static string FormatRepairFloat(float value)
        {
            return value.ToString("G9", CultureInfo.InvariantCulture);
        }

        private static void TestModelRepairRuleRegistry()
        {
            ModelRepairRuleRegistry defaultRegistry = ModelRepairRuleRegistry.CreateDefault();
            bool foundObj = defaultRegistry.TryGetRules("obj", out IReadOnlyList<IModelRepairRule> objRules);
            Check(defaultRegistry.FormatCount == 1 && foundObj &&
                  defaultRegistry.TryGetRules("OBJ", out _) && defaultRegistry.TryGetRules(".obj", out _) &&
                  !defaultRegistry.TryGetRules("fbx", out _) && !defaultRegistry.TryGetRules("", out _),
                "S3-S: 默认规则注册表应仅注册 obj 格式（格式 ID 忽略大小写/允许带点，未知或空格式返回 false）");
            Check(foundObj && objRules != null && objRules.Count == 3 &&
                  objRules[0].RuleId == UnusedVertexRepairRule.RuleIdValue &&
                  objRules[1].RuleId == UnusedTexCoordRepairRule.RuleIdValue &&
                  objRules[2].RuleId == UnusedNormalRepairRule.RuleIdValue,
                "S3-S: 默认 OBJ 修复规则顺序应固定为 顶点→UV→法线");

            var custom = new ModelRepairRuleRegistry();
            custom.Register("custom", new IModelRepairRule[] { new StubModelRepairRule("r1", "规则1", new[] { "code1" }) });
            Check(custom.FormatCount == 1 &&
                  Throws<InvalidOperationException>(() => custom.Register("CUSTOM", new IModelRepairRule[] { new StubModelRepairRule("r2", "规则2", new[] { "code2" }) })) &&
                  custom.FormatCount == 1 && custom.TryGetRules("custom", out IReadOnlyList<IModelRepairRule> customRules) && customRules.Count == 1,
                "S3-S: 重复注册同一格式应抛出 InvalidOperationException 且不破坏已有注册");
            Check(Throws<ArgumentException>(() => custom.Register("", new IModelRepairRule[] { new StubModelRepairRule("r2", "规则2", new[] { "code2" }) })) &&
                  Throws<ArgumentException>(() => custom.Register("bad format", new IModelRepairRule[] { new StubModelRepairRule("r2", "规则2", new[] { "code2" }) })),
                "S3-S: 空或非法格式 ID 注册应抛出 ArgumentException");
            Check(Throws<ArgumentNullException>(() => custom.Register("f2", null)) &&
                  Throws<ArgumentException>(() => custom.Register("f2", new IModelRepairRule[0])) &&
                  Throws<ArgumentException>(() => custom.Register("f2", new IModelRepairRule[] { null })),
                "S3-S: null/空规则列表或列表包含 null 规则应被拒绝");
            Check(Throws<ArgumentException>(() => custom.Register("f2", new IModelRepairRule[] { new StubModelRepairRule(" ", "空ID", new[] { "c" }) })) &&
                  Throws<ArgumentException>(() => custom.Register("f2", new IModelRepairRule[] { new StubModelRepairRule("dup", "A", new[] { "c" }), new StubModelRepairRule("DUP", "B", new[] { "c" }) })) &&
                  Throws<ArgumentException>(() => custom.Register("f2", new IModelRepairRule[] { new StubModelRepairRule("r", "无代码", new string[0]) })) &&
                  Throws<ArgumentException>(() => custom.Register("f2", new IModelRepairRule[] { new StubModelRepairRule("r", "空代码", new[] { " " }) })) &&
                  !custom.TryGetRules("f2", out _),
                "S3-S: 规则 ID 为空/重复、目标问题代码为空时注册失败且不留下半注册格式");
        }

        private static void TestModelRepairService()
        {
            DateTime fixedTime = new DateTime(2026, 12, 30, 13, 0, 0);

            // ================= 真实写入器：完整成功闭环（all_three 夹具） =================
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_all_three_polygons.obj");
                string sourceMtlPath = Path.Combine(env.SourceDir, "repair_all.mtl");
                // P2-05 行为收紧：源 MTL 材质集合必须与 OBJ 使用的材质一致且仅含 newmtl/Kd，否则会在预览阶段阻断保真。
                File.WriteAllText(sourceMtlPath, "newmtl mat_a\nKd 0.8 0.8 0.8\nnewmtl mat_b\nKd 0.8 0.8 0.8\n", new UTF8Encoding(false));
                AssetItem item = env.Import(sourcePath);
                string sourceHash = ComputeRepairTestSha256(sourcePath);
                string sourceMtlHash = ComputeRepairTestSha256(sourceMtlPath);
                string outputPath = env.OutputPath("repaired.obj");
                int logStart = env.Logging.Entries.Count;

                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(preview.CanExecute && preview.Status == ModelRepairStatus.Ready && preview.BlockingReason == string.Empty &&
                      preview.AssetId == item.Id && preview.FileName == item.FileName && preview.SourcePath == item.FullPath &&
                      preview.OutputPath == Path.GetFullPath(outputPath) &&
                      ReferenceEquals(preview.Snapshot, item.FileSnapshot) && preview.HasChanges &&
                      preview.BeforeReport != null && preview.BeforeErrorCount == 0 && preview.BeforeWarningCount == 0 &&
                      preview.PlannedRules.Count == 3 &&
                      preview.PlannedRules[0].RuleId == "remove_unused_vertices" && preview.PlannedRules[0].RemovedCount == 2 &&
                      preview.PlannedRules[1].RuleId == "remove_unused_texcoords" && preview.PlannedRules[1].RemovedCount == 3 &&
                      preview.PlannedRules[2].RuleId == "remove_unused_normals" && preview.PlannedRules[2].RemovedCount == 1 &&
                      preview.TotalRemovedCount == 6 && preview.Warnings.Count > 0 &&
                      ContainsIssueCode(preview.BeforeReport, "unused_vertex") &&
                      ContainsIssueCode(preview.BeforeReport, "unused_texcoord") &&
                      ContainsIssueCode(preview.BeforeReport, "unused_normal"),
                    "S3-S: 预览应绑定素材 ID/快照，并准确给出源/输出路径、修复前报告、三条规则与精确删除数量（2/3/1）");
                Check(!File.Exists(outputPath) && !File.Exists(Path.ChangeExtension(outputPath, ".mtl")) &&
                      env.Logging.Entries.Count == logStart &&
                      ComputeRepairTestSha256(sourcePath) == sourceHash &&
                      ComputeRepairTestSha256(sourceMtlPath) == sourceMtlHash,
                    "S3-S: 预览不得写出任何文件、不得写操作日志、不得修改源文件或源 MTL");

                ModelRepairResult result = env.Service.Execute(item, outputPath, null, fixedTime);
                Check(result.Success && result.Status == ModelRepairStatus.Success && result.Verified &&
                      result.FailureReason == string.Empty && result.RepairedAt == fixedTime &&
                      result.AssetId == item.Id && result.FileName == item.FileName && result.SourcePath == item.FullPath &&
                      ReferenceEquals(result.Snapshot, item.FileSnapshot) && result.OutputPath == Path.GetFullPath(outputPath) &&
                      result.Rules.Count == 3 && result.TotalRemovedCount == 6 &&
                      result.BeforeReport != null && result.AfterReport != null &&
                      result.BeforeErrorCount == 0 && result.AfterErrorCount == 0 && result.AfterWarningCount == 0 &&
                      result.BeforeInfoCount == 7 && result.AfterInfoCount == 1 &&
                      result.SourceHashVerified && result.SourceUnchanged &&
                      !result.CleanupAttempted && result.CleanupSucceeded && result.Summary.Contains("修复成功"),
                    "S3-S: 执行修复应写入新文件并通过重新读取/检测/数据一致性校验，结果记录完整");
                string mtlOutputPath = Path.ChangeExtension(outputPath, ".mtl");
                Check(File.Exists(outputPath) && File.Exists(mtlOutputPath) &&
                      result.MaterialLibraryOutputPath == mtlOutputPath &&
                      File.ReadAllText(mtlOutputPath).Contains("newmtl mat_a") &&
                      File.ReadAllText(mtlOutputPath).Contains("newmtl mat_b"),
                    "S3-S: 修复成功应生成输出 OBJ 与配套 MTL（保留材质名称）");
                Check(ComputeRepairTestSha256(sourcePath) == sourceHash &&
                      ComputeRepairTestSha256(sourceMtlPath) == sourceMtlHash,
                    "S3-S: 修复成功后源 OBJ 与源 MTL 的 SHA-256 必须完全不变");
                Check(HasLog(env.Logging, logStart, LogResult.Success, "修复模型") &&
                      HasLog(env.Logging, logStart, LogResult.Success, "repaired.obj") &&
                      HasLog(env.Logging, logStart, LogResult.Success, "删除未使用顶点 2 个") &&
                      HasLog(env.Logging, logStart, LogResult.Success, "源文件未修改"),
                    "S3-S: 修复成功日志应包含输出路径、各规则删除数量与源文件未修改结论");

                ModelReadResult outRead = new ObjModelCodec().Read(outputPath);
                ModelInspectionReport outReport = new ObjModelCodec().Inspect(outputPath);
                Check(outRead.Success && outRead.Document != null && outRead.Document.Meshes.Count == 1 &&
                      outRead.Document.Meshes[0].Positions.Count == 6 &&
                      outRead.Document.Meshes[0].TexCoords.Count == 3 &&
                      outRead.Document.Meshes[0].Normals.Count == 2 &&
                      outRead.Document.Meshes[0].Faces.Count == 6 &&
                      !ContainsIssueCode(outReport, "unused_vertex") &&
                      !ContainsIssueCode(outReport, "unused_texcoord") &&
                      !ContainsIssueCode(outReport, "unused_normal") &&
                      outReport.ErrorCount == 0 && outReport.WarningCount == 0,
                    "S3-S: 输出文件重新读取/检测应得到预期数据规模，目标未使用问题全部消除且无错误/警告");
                string[] outputFiles = Directory.GetFiles(env.OutputDir);
                bool noTempOrBackup = outputFiles.Length == 2;
                for (int i = 0; i < outputFiles.Length; i++)
                {
                    string fileName = Path.GetFileName(outputFiles[i]);
                    if (fileName.Contains(".tmp") || fileName.Contains(".bak-"))
                    {
                        noTempOrBackup = false;
                    }
                }

                Check(noTempOrBackup, "S3-S: 输出目录应只保留最终 OBJ 与 MTL，不残留临时/备份文件");

                // 同源重复执行到另一独立输出目录：确定性输出
                string outBDir = Path.Combine(env.OutputDir, "outB");
                Directory.CreateDirectory(outBDir);
                string outputB = Path.Combine(outBDir, "repaired.obj");
                ModelRepairResult resultB = env.Service.Execute(item, outputB);
                Check(resultB.Success && resultB.Verified &&
                      ComputeRepairTestSha256(outputPath) == ComputeRepairTestSha256(outputB) &&
                      ComputeRepairTestSha256(mtlOutputPath) == ComputeRepairTestSha256(Path.ChangeExtension(outputB, ".mtl")) &&
                      ComputeRepairTestSha256(sourcePath) == sourceHash &&
                      ComputeRepairTestSha256(sourceMtlPath) == sourceMtlHash,
                    "S3-S: 同一源文件重复执行相同修复到独立路径应得到一致的确定性输出，源文件始终不变");

                // 已修复文件重新导入：无变化，不生成新文件
                AssetItem repairedItem = env.Import(outputPath);
                string againDir = Path.Combine(env.Root, "again_out");
                Directory.CreateDirectory(againDir);
                string againOutput = Path.Combine(againDir, "again.obj");
                ModelRepairPreview againPreview = env.Service.BuildPreview(repairedItem, againOutput);
                Check(!againPreview.CanExecute && againPreview.Status == ModelRepairStatus.NoChanges &&
                      againPreview.BlockingReason.Contains("未发现可自动修复") && !againPreview.HasChanges &&
                      againPreview.PlannedRules.Count == 0 && againPreview.TotalRemovedCount == 0 &&
                      againPreview.BeforeReport != null &&
                      !ContainsIssueCode(againPreview.BeforeReport, "unused_vertex"),
                    "S3-S: 对已无未使用数据的模型预览应明确提示无可修复问题且不可执行");
                int logBeforeAgain = env.Logging.Entries.Count;
                ModelRepairResult againResult = env.Service.Execute(repairedItem, againOutput);
                Check(!againResult.Success && againResult.Status == ModelRepairStatus.NoChanges &&
                      !againResult.Verified && againResult.FailureReason.Contains("未发现可自动修复") &&
                      !File.Exists(againOutput) &&
                      HasLog(env.Logging, logBeforeAgain, LogResult.Warning, "未发现可自动修复"),
                    "S3-S: 没有可修复问题时执行应返回 NoChanges、不生成文件并写提示日志");
            }

            // ================= 选择单条规则：未选择规则的问题不得误判为失败 =================
            using (var env = new RepairTestEnv())
            {
                AssetItem item = env.Import(env.CopySourceFixture("repair_all_three_polygons.obj", "subset.obj"));
                string sourceHash = ComputeRepairTestSha256(item.FullPath);
                string outputPath = env.OutputPath("vertex_only.obj");
                ModelRepairPreview subsetPreview = env.Service.BuildPreview(item, outputPath, new[] { "remove_unused_vertices" });
                Check(subsetPreview.CanExecute && subsetPreview.PlannedRules.Count == 1 &&
                      subsetPreview.PlannedRules[0].RuleId == "remove_unused_vertices" &&
                      subsetPreview.PlannedRules[0].RemovedCount == 2 && subsetPreview.TotalRemovedCount == 2,
                    "S3-S: 仅选择顶点规则时预览应只统计所选规则（删除 2 个）");
                ModelRepairResult subsetResult = env.Service.Execute(item, outputPath, new[] { "remove_unused_vertices" });
                Check(subsetResult.Success && subsetResult.Verified && subsetResult.Rules.Count == 1 &&
                      subsetResult.TotalRemovedCount == 2 &&
                      !ContainsIssueCode(subsetResult.AfterReport, "unused_vertex") &&
                      CountIssuesWithCode(subsetResult.AfterReport, "unused_texcoord") == 3 &&
                      CountIssuesWithCode(subsetResult.AfterReport, "unused_normal") == 1 &&
                      ComputeRepairTestSha256(item.FullPath) == sourceHash,
                    "S3-S: 仅修复顶点时未选择的 UV/法线未使用问题应保留且不得被误判为修复失败（Verified=true）");

                string badOutput = env.OutputPath("bad_rule.obj");
                ModelRepairPreview unknownPreview = env.Service.BuildPreview(item, badOutput, new[] { "not_a_rule" });
                Check(!unknownPreview.CanExecute && unknownPreview.Status == ModelRepairStatus.InvalidRequest &&
                      unknownPreview.BlockingReason.Contains("未知的修复规则"),
                    "S3-S: 选择未知修复规则时预览应明确拒绝");
                ModelRepairResult unknownResult = env.Service.Execute(item, badOutput, new[] { "not_a_rule" });
                Check(!unknownResult.Success && unknownResult.Status == ModelRepairStatus.InvalidRequest &&
                      !File.Exists(badOutput) && unknownResult.FailureReason.Contains("未知的修复规则"),
                    "S3-S: 未知修复规则执行应失败且不生成文件");
                ModelRepairPreview emptyRulePreview = env.Service.BuildPreview(item, badOutput, new string[0]);
                Check(!emptyRulePreview.CanExecute && emptyRulePreview.Status == ModelRepairStatus.InvalidRequest &&
                      emptyRulePreview.BlockingReason.Contains("未选择任何修复规则"),
                    "S3-S: 空规则列表应被拒绝（不允许隐式执行全部规则）");
            }

            // ================= 未选择素材 / 非 OBJ 格式 =================
            using (var env = new RepairTestEnv())
            {
                string outputPath = env.OutputPath("none.obj");
                int logStart = env.Logging.Entries.Count;
                ModelRepairPreview nullPreview = env.Service.BuildPreview(null, outputPath);
                Check(!nullPreview.CanExecute && nullPreview.Status == ModelRepairStatus.InvalidRequest &&
                      nullPreview.BlockingReason.Contains("未选择素材") && env.Logging.Entries.Count == logStart,
                    "S3-S: 未选择素材预览应明确失败且不写日志/文件");
                ModelRepairResult nullResult = env.Service.Execute(null, outputPath);
                Check(!nullResult.Success && nullResult.Status == ModelRepairStatus.InvalidRequest &&
                      nullResult.FailureReason.Contains("未选择素材") && !File.Exists(outputPath) &&
                      HasLog(env.Logging, logStart, LogResult.Warning, "未选择素材"),
                    "S3-S: 未选择素材执行应失败、写阻止日志且不生成文件");

                AssetItem fbxItem = env.Import(Fixture("model_sample.fbx"));
                string fbxOutput = env.OutputPath("fbx.obj");
                int fbxLogStart = env.Logging.Entries.Count;
                ModelRepairPreview fbxPreview = env.Service.BuildPreview(fbxItem, fbxOutput);
                Check(!fbxPreview.CanExecute && fbxPreview.Status == ModelRepairStatus.UnsupportedFormat &&
                      fbxPreview.BlockingReason.Contains("暂不支持") && fbxPreview.BlockingReason.Contains("OBJ"),
                    "S3-S: 非 OBJ 格式预览应明确提示暂不支持自动修复");
                ModelRepairResult fbxResult = env.Service.Execute(fbxItem, fbxOutput);
                Check(!fbxResult.Success && fbxResult.Status == ModelRepairStatus.UnsupportedFormat &&
                      !File.Exists(fbxOutput) && HasLog(env.Logging, fbxLogStart, LogResult.Warning, "未执行"),
                    "S3-S: 非 OBJ 格式执行应返回 UnsupportedFormat、不生成文件并写提示日志");
            }

            // ================= 文件缺失 / 被修改 / 只读 =================
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "missing.obj");
                AssetItem missingItem = env.Import(sourcePath);
                File.Delete(sourcePath);
                string outputPath = env.OutputPath("missing_out.obj");
                int logStart = env.Logging.Entries.Count;
                ModelRepairPreview missingPreview = env.Service.BuildPreview(missingItem, outputPath);
                Check(!missingPreview.CanExecute && missingPreview.Status == ModelRepairStatus.FileCheckFailed &&
                      missingPreview.BlockingReason.Contains("不存在") && !File.Exists(outputPath),
                    "S3-S: 源文件不存在时预览应归为文件状态复检失败");
                ModelRepairResult missingResult = env.Service.Execute(missingItem, outputPath);
                Check(!missingResult.Success && missingResult.Status == ModelRepairStatus.FileCheckFailed &&
                      !File.Exists(outputPath) && HasLog(env.Logging, logStart, LogResult.Error, "已阻止"),
                    "S3-S: 源文件不存在时执行应被门禁阻止、不生成文件并写日志");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "modified.obj");
                AssetItem modifiedItem = env.Import(sourcePath);
                File.AppendAllText(sourcePath, "v 8 8 8\n", new UTF8Encoding(false));
                string outputPath = env.OutputPath("modified_out.obj");
                ModelRepairPreview modifiedPreview = env.Service.BuildPreview(modifiedItem, outputPath);
                ModelRepairResult modifiedResult = env.Service.Execute(modifiedItem, outputPath);
                Check(!modifiedPreview.CanExecute && modifiedPreview.Status == ModelRepairStatus.FileCheckFailed &&
                      modifiedPreview.BlockingReason.Contains("已变化") &&
                      !modifiedResult.Success && modifiedResult.Status == ModelRepairStatus.FileCheckFailed &&
                      !File.Exists(outputPath),
                    "S3-S: 源文件被修改后预览与执行都应复检失败、不生成文件");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "readonly.obj");
                AssetItem item = env.Import(sourcePath);
                File.SetAttributes(sourcePath, File.GetAttributes(sourcePath) | FileAttributes.ReadOnly);
                try
                {
                    string sourceHash = ComputeRepairTestSha256(sourcePath);
                    string outputPath = env.OutputPath("readonly_out.obj");
                    ModelRepairResult result = env.Service.Execute(item, outputPath);
                    Check(result.Success && result.Verified && File.Exists(outputPath) &&
                          ComputeRepairTestSha256(sourcePath) == sourceHash &&
                          (File.GetAttributes(sourcePath) & FileAttributes.ReadOnly) == FileAttributes.ReadOnly,
                        "S3-S: 源文件只读时仍可只读解析并输出到独立目录，源文件内容与只读属性保持");
                }
                finally
                {
                    File.SetAttributes(sourcePath, FileAttributes.Normal);
                }
            }

            // ================= 输出路径安全与不覆盖 =================
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_all_three_polygons.obj", "paths.obj");
                AssetItem item = env.Import(sourcePath);
                string sourceHash = ComputeRepairTestSha256(sourcePath);

                ModelRepairPreview samePreview = env.Service.BuildPreview(item, sourcePath);
                Check(!samePreview.CanExecute && samePreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      samePreview.BlockingReason.Contains("不能与源文件相同"),
                    "S3-S: 输出路径与源文件相同应被预览拒绝");
                ModelRepairResult sameResult = env.Service.Execute(item, sourcePath);
                Check(!sameResult.Success && sameResult.Status == ModelRepairStatus.OutputPathInvalid &&
                      ComputeRepairTestSha256(sourcePath) == sourceHash,
                    "S3-S: 输出路径与源文件相同时执行应失败且源文件不变");

                ModelRepairPreview sameDirPreview = env.Service.BuildPreview(item, Path.Combine(env.SourceDir, "out.obj"));
                Check(!sameDirPreview.CanExecute && sameDirPreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      sameDirPreview.BlockingReason.Contains("源素材所在目录"),
                    "S3-S: 输出到源文件所在目录应被拒绝");
                string subDir = Path.Combine(env.SourceDir, "sub");
                Directory.CreateDirectory(subDir);
                ModelRepairPreview subDirPreview = env.Service.BuildPreview(item, Path.Combine(subDir, "out.obj"));
                Check(!subDirPreview.CanExecute && subDirPreview.BlockingReason.Contains("源素材所在目录"),
                    "S3-S: 输出到源目录子目录应被拒绝");

                ModelRepairPreview extPreview = env.Service.BuildPreview(item, env.OutputPath("out.fbx"));
                Check(!extPreview.CanExecute && extPreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      extPreview.BlockingReason.Contains(".obj"),
                    "S3-S: 输出扩展名非 .obj 应被拒绝");
                ModelRepairPreview missingDirPreview = env.Service.BuildPreview(item, Path.Combine(env.OutputDir, "no_dir", "out.obj"));
                Check(!missingDirPreview.CanExecute && missingDirPreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      missingDirPreview.BlockingReason.Contains("输出目录不存在"),
                    "S3-S: 输出目录不存在应被拒绝");
                ModelRepairPreview emptyPreview = env.Service.BuildPreview(item, "   ");
                Check(!emptyPreview.CanExecute && emptyPreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      emptyPreview.BlockingReason.Contains("输出路径为空"),
                    "S3-S: 空白输出路径应被拒绝");
                string dirAsOutput = env.OutputPath("dir.obj");
                Directory.CreateDirectory(dirAsOutput);
                ModelRepairPreview dirPreview = env.Service.BuildPreview(item, dirAsOutput);
                Check(!dirPreview.CanExecute && dirPreview.Status == ModelRepairStatus.OutputPathInvalid,
                    "S3-S: 输出路径是已存在目录时应被拒绝");

                string existingOut = env.OutputPath("exists.obj");
                File.WriteAllText(existingOut, "EXISTING_OBJ", new UTF8Encoding(false));
                ModelRepairPreview existsPreview = env.Service.BuildPreview(item, existingOut);
                Check(!existsPreview.CanExecute && existsPreview.Status == ModelRepairStatus.OutputFileExists &&
                      existsPreview.BlockingReason.Contains("已存在"),
                    "S3-S: 已存在输出 OBJ 时预览应明确拒绝覆盖");
                ModelRepairResult existsResult = env.Service.Execute(item, existingOut);
                Check(!existsResult.Success && existsResult.Status == ModelRepairStatus.OutputFileExists &&
                      File.ReadAllText(existingOut) == "EXISTING_OBJ" &&
                      !File.Exists(Path.ChangeExtension(existingOut, ".mtl")),
                    "S3-S: 已存在输出 OBJ 时执行不得覆盖原文件也不得生成 MTL");

                string existingMtlOut = env.OutputPath("exists_mtl.obj");
                string existingMtl = Path.ChangeExtension(existingMtlOut, ".mtl");
                File.WriteAllText(existingMtl, "EXISTING_MTL", new UTF8Encoding(false));
                ModelRepairPreview existsMtlPreview = env.Service.BuildPreview(item, existingMtlOut);
                Check(!existsMtlPreview.CanExecute && existsMtlPreview.Status == ModelRepairStatus.OutputFileExists &&
                      existsMtlPreview.BlockingReason.Contains("配套材质库"),
                    "S3-S: 配套 MTL 已存在时预览应明确拒绝");
                ModelRepairResult existsMtlResult = env.Service.Execute(item, existingMtlOut);
                Check(!existsMtlResult.Success && existsMtlResult.Status == ModelRepairStatus.OutputFileExists &&
                      File.ReadAllText(existingMtl) == "EXISTING_MTL" && !File.Exists(existingMtlOut),
                    "S3-S: 配套 MTL 已存在时执行不得覆盖且不得生成 OBJ");

                ModelRepairPreview spacePreview = env.Service.BuildPreview(item, env.OutputPath("has space.obj"));
                Check(!spacePreview.CanExecute && spacePreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      spacePreview.BlockingReason.Contains("空白字符"),
                    "S3-S: 含材质模型输出文件名含空白应被拒绝");
                ModelRepairPreview hashPreview = env.Service.BuildPreview(item, env.OutputPath("has#name.obj"));
                Check(!hashPreview.CanExecute && hashPreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      hashPreview.BlockingReason.Contains("#"),
                    "S3-S: 含材质模型输出文件名含 '#' 应被拒绝");
                Check(ComputeRepairTestSha256(sourcePath) == sourceHash,
                    "S3-S: 各类非法输出路径检查后源文件保持不变");
            }

            // 无材质模型允许含空白输出名，且不生成 MTL
            using (var env = new RepairTestEnv())
            {
                string sourcePath = Path.Combine(env.SourceDir, "no_material.obj");
                File.WriteAllText(
                    sourcePath,
                    "v 0 0 0\nv 1 0 0\nv 0 1 0\nv 8 8 8\nvt 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1\nf 1/1/1 2/2/1 3/3/1\n",
                    new UTF8Encoding(false));
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("no material space.obj");
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(preview.CanExecute && preview.PlannedRules.Count == 1 &&
                      preview.PlannedRules[0].RuleId == "remove_unused_vertices" &&
                      preview.PlannedRules[0].RemovedCount == 1 &&
                      !preview.Warnings.AnyContains("配套 MTL"),
                    "S3-S: 无材质模型输出文件名含空白应允许预览（不生成 MTL）");
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(result.Success && result.Verified && result.MaterialLibraryOutputPath == string.Empty &&
                      File.Exists(outputPath) && !File.Exists(Path.ChangeExtension(outputPath, ".mtl")) &&
                      result.AfterErrorCount == 0 && result.AfterWarningCount == 0 && result.AfterInfoCount == 0,
                    "S3-S: 无材质模型修复成功只生成 OBJ（不写 mtllib/MTL），重新检测无问题");
            }

            // ================= 报告规范化与预期新增警告 =================
            using (var env = new RepairTestEnv())
            {
                AssetItem item = env.Import(env.CopySourceFixture("repair_unused_vertex.obj", "norm_mat.obj"));
                string outputPath = env.OutputPath("norm_mat_out.obj");
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(preview.CanExecute && ContainsIssueCode(preview.BeforeReport, "materials_without_mtllib") &&
                      preview.Warnings.AnyContains("mtllib"),
                    "S3-S: 含材质但无 mtllib 的源模型预览应提示写入器会重新生成 mtllib/MTL 的预期规范化");
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(result.Success && result.Verified &&
                      ContainsIssueCode(result.AfterReport, "mtl_not_parsed") &&
                      !ContainsIssueCode(result.AfterReport, "materials_without_mtllib") &&
                      result.AfterErrorCount == 0 && result.AfterWarningCount == 0 &&
                      File.Exists(Path.ChangeExtension(outputPath, ".mtl")),
                    "S3-S: 写入器生成 mtllib/MTL 导致 materials_without_mtllib→mtl_not_parsed 的预期提示变化不应判失败");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = Path.Combine(env.SourceDir, "mtllib_only.obj");
                File.WriteAllText(
                    sourcePath,
                    "mtllib unused.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nv 8 8 8\nf 1 2 3\n",
                    new UTF8Encoding(false));
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("mtllib_only_out.obj");
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(preview.CanExecute && ContainsIssueCode(preview.BeforeReport, "mtllib_without_materials") &&
                      preview.Warnings.AnyContains("mtllib"),
                    "S3-S: 无材质但声明 mtllib 的源模型预览应提示原 mtllib 不会写出");
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(result.Success && result.Verified &&
                      !ContainsIssueCode(result.AfterReport, "mtllib_without_materials") &&
                      !ContainsIssueCode(result.AfterReport, "mtl_not_parsed") &&
                      result.AfterErrorCount == 0 && result.AfterWarningCount == 2 && result.AfterInfoCount == 0 &&
                      !File.Exists(Path.ChangeExtension(outputPath, ".mtl")),
                    "S3-S: 无材质文档不写 mtllib、mtllib_without_materials 消失不应判失败（原有缺失属性警告保留）");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_all_texcoords_unused.obj", "all_uv.obj");
                AssetItem item = env.Import(sourcePath);
                string sourceHash = ComputeRepairTestSha256(sourcePath);
                string outputPath = env.OutputPath("all_uv_out.obj");
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(preview.CanExecute && preview.Warnings.AnyContains("missing_texcoords"),
                    "S3-S: 全部 UV 未使用模型预览应提示删除后可能新增 missing_texcoords 警告");
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(result.Success && result.Verified &&
                      ContainsIssueCode(result.AfterReport, "missing_texcoords") &&
                      result.AfterErrorCount == 0 && result.AfterWarningCount == 1 &&
                      result.AfterInfoCount == 1,
                    "S3-S: 删除全部未使用 UV 后出现的 missing_texcoords 属于预期变化，不应判为修复失败");
                Check(ComputeRepairTestSha256(sourcePath) == sourceHash,
                    "S3-S: 全部 UV 未使用夹具修复后源文件不变");
            }

            using (var env = new RepairTestEnv())
            {
                AssetItem item = env.Import(env.CopySourceFixture("repair_all_normals_unused.obj", "all_normals.obj"));
                string outputPath = env.OutputPath("all_normals_out.obj");
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(preview.CanExecute && preview.Warnings.AnyContains("missing_normals"),
                    "S3-S: 全部法线未使用模型预览应提示删除后可能新增 missing_normals 警告");
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(result.Success && result.Verified &&
                      ContainsIssueCode(result.AfterReport, "missing_normals") &&
                      result.AfterErrorCount == 0 && result.AfterWarningCount == 1,
                    "S3-S: 删除全部未使用法线后出现的 missing_normals 属于预期变化，不应判为修复失败");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_materials_unused.obj", "mat_unused.obj");
                string sourceMtlPath = Path.Combine(env.SourceDir, "repair_materials.mtl");
                File.WriteAllText(sourceMtlPath, "newmtl unused_mat\nKd 0.1 0.2 0.3\nnewmtl used_mat\nKd 0.4 0.5 0.6\n", new UTF8Encoding(false));
                AssetItem item = env.Import(sourcePath);
                string sourceMtlHash = ComputeRepairTestSha256(sourceMtlPath);
                string outputPath = env.OutputPath("mat_unused_out.obj");
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(result.Success && result.Verified &&
                      ContainsIssueCode(result.AfterReport, "unused_material") &&
                      result.AfterErrorCount == 0 && result.AfterWarningCount == 0 &&
                      ComputeRepairTestSha256(sourceMtlPath) == sourceMtlHash &&
                      File.ReadAllText(Path.ChangeExtension(outputPath, ".mtl")).Contains("newmtl unused_mat") &&
                      File.ReadAllText(Path.ChangeExtension(outputPath, ".mtl")).Contains("newmtl used_mat"),
                    "S3-S: 修复不得删除未使用材质、不得修改源 MTL，输出 MTL 应保留原材质顺序与名称");
            }

            // ================= 写入器不兼容文档（真实夹具 + 多网格） =================
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_material_reset.obj", "reset.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("reset_out.obj");
                string sourceHash = ComputeRepairTestSha256(sourcePath);
                int logStart = env.Logging.Entries.Count;
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(!preview.CanExecute && preview.Status == ModelRepairStatus.WriterIncompatible &&
                      preview.BlockingReason.Contains("写入器") && preview.BlockingReason.Contains("无材质") &&
                      preview.TotalRemovedCount == 1,
                    "S3-S: 写入器不支持无损写出的文档（材质面后无材质面）应在预览中明确阻断并标记 WriterIncompatible");
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.WriterIncompatible &&
                      !File.Exists(outputPath) && ComputeRepairTestSha256(sourcePath) == sourceHash &&
                      HasLog(env.Logging, logStart, LogResult.Error, "未执行"),
                    "S3-S: 写入器不兼容文档执行应失败、不生成文件、源文件不变并写日志");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "multi.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("multi_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument multiDoc = NewStubMultiMeshDocument();
                stub.ReadHandler = path => ModelReadResult.Succeeded(multiDoc);
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) => throw new InvalidOperationException("多网格文档不应进入写入器");
                ConfigureStubCodec(env, stub);
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(!preview.CanExecute && preview.Status == ModelRepairStatus.WriterIncompatible &&
                      preview.BlockingReason.Contains("单网格") && preview.TotalRemovedCount == 1,
                    "S3-S: 多网格文档应被写入器兼容性预检阻断（WriterIncompatible），不进入写入");
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.WriterIncompatible &&
                      !File.Exists(outputPath) && stub.WriteCalls == 0,
                    "S3-S: 多网格文档执行应失败、不调用写入器且不生成文件");
            }

            // ================= 写入失败 / 修复后校验失败 / 回滚清理（可控编解码器） =================
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "writefail.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("writefail_out.obj");
                string sourceHash = ComputeRepairTestSha256(sourcePath);
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                stub.ReadHandler = path => ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) => ModelWriteResult.Failed(ModelErrorCode.IoError, "模拟写入失败");
                ConfigureStubCodec(env, stub);
                int logStart = env.Logging.Entries.Count;
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.WriteFailed && !result.Verified &&
                      result.FailureReason.Contains("写入输出文件失败") && result.FailureReason.Contains("模拟写入失败") &&
                      result.AfterReport == null && result.SourceHashVerified && result.SourceUnchanged &&
                      !result.CleanupAttempted && result.CleanupSucceeded &&
                      !File.Exists(outputPath) && ComputeRepairTestSha256(sourcePath) == sourceHash &&
                      HasLog(env.Logging, logStart, LogResult.Error, "写入输出文件失败"),
                    "S3-S: 写入器返回失败时应记录 WriteFailed、保留源文件、不留下输出文件并写失败日志");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "rereadfail.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("rereadfail_out.obj");
                string sourceHash = ComputeRepairTestSha256(sourcePath);
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Failed(ModelErrorCode.InvalidFormat, "模拟重新读取失败")
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OUTPUT", new UTF8Encoding(false));
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                int logStart = env.Logging.Entries.Count;
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                      result.FailureReason.Contains("修复后重新读取失败") && result.FailureReason.Contains("模拟重新读取失败") &&
                      result.Verified == false && result.AfterReport == null &&
                      result.CleanupAttempted && result.CleanupSucceeded && !File.Exists(outputPath) &&
                      result.SourceHashVerified && result.SourceUnchanged &&
                      ComputeRepairTestSha256(sourcePath) == sourceHash &&
                      HasLog(env.Logging, logStart, LogResult.Error, "已清理本次生成的输出文件"),
                    "S3-S: 写入成功后重新读取失败应判 VerificationFailed、清理本次输出、源文件不变并写日志");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "targetremain.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("targetremain_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                ModelDocument expectedDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Succeeded(expectedDoc)
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? NewStubReport(path, "unused_vertex")
                    : NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OUTPUT", new UTF8Encoding(false));
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                      result.FailureReason.Contains("目标问题未消除") && result.FailureReason.Contains("unused_vertex") &&
                      result.AfterReport != null && ContainsIssueCode(result.AfterReport, "unused_vertex") &&
                      result.CleanupAttempted && result.CleanupSucceeded && !File.Exists(outputPath) && !result.Verified,
                    "S3-S: 修复后目标问题仍未消除应判 VerificationFailed 并清理输出文件");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "newerror.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("newerror_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                ModelDocument expectedDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Succeeded(expectedDoc)
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelInspectionReport.Create(
                        "obj",
                        path,
                        StubRepairCapabilities(),
                        new[] { new ModelInspectionIssue(ModelIssueSeverity.Error, "invalid_material_reference", "模拟修复后新 Error", "面 #0") },
                        "模拟修复后检测")
                    : NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OUTPUT", new UTF8Encoding(false));
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                      result.FailureReason.Contains("Error") && result.AfterReport != null &&
                      result.AfterErrorCount == 1 && result.CleanupAttempted && result.CleanupSucceeded &&
                      !File.Exists(outputPath) && !result.Verified,
                    "S3-S: 修复后出现新的 Error 应判修复失败、记录 AfterReport 并清理输出文件");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "datamismatch.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("datamismatch_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                ModelDocument expectedDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                ModelDocument mismatchDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                mismatchDoc.Meshes[0].Positions[0] = new ModelVector3(99f, 99f, 99f);
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Succeeded(mismatchDoc)
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelInspectionReport.Create("obj", path, StubRepairCapabilities(), null, "模拟修复后检测")
                    : NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OUTPUT", new UTF8Encoding(false));
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                      result.FailureReason.Contains("数据一致性校验失败") && result.FailureReason.Contains("坐标不一致") &&
                      result.CleanupAttempted && result.CleanupSucceeded && !File.Exists(outputPath) && !result.Verified,
                    "S3-S: 修复后重新读取的数据与预期不一致应判 VerificationFailed 并清理输出文件");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "sourcechanged.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("sourcechanged_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                ModelDocument expectedDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Succeeded(expectedDoc)
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelInspectionReport.Create("obj", path, StubRepairCapabilities(), null, "模拟修复后检测")
                    : NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OUTPUT", new UTF8Encoding(false));
                    File.AppendAllText(sourcePath, "v 7 7 7\n", new UTF8Encoding(false));
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.SourceModified &&
                      result.FailureReason.Contains("源文件发生变化") &&
                      result.SourceHashVerified && !result.SourceUnchanged &&
                      result.CleanupAttempted && result.CleanupSucceeded && !File.Exists(outputPath) && !result.Verified,
                    "S3-S: 写入期间源文件发生变化必须判定 SourceModified、拒绝成功并清理输出文件");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "cleanupmtl.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("cleanupmtl_out.obj");
                string mtlPath = Path.ChangeExtension(outputPath, ".mtl");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(true);
                ModelDocument expectedDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Succeeded(expectedDoc)
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? NewStubReport(path, "unused_vertex")
                    : NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OBJ", new UTF8Encoding(false));
                    File.WriteAllText(Path.ChangeExtension(outPath, ".mtl"), "STUB_MTL", new UTF8Encoding(false));
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                      result.MaterialLibraryOutputPath == mtlPath &&
                      result.CleanupAttempted && result.CleanupSucceeded &&
                      !File.Exists(outputPath) && !File.Exists(mtlPath),
                    "S3-S: 含材质修复校验失败时应同时清理本次生成的 OBJ 与配套 MTL");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "cleanupfail.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("cleanupfail_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                FileStream heldLock = null;
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Failed(ModelErrorCode.InvalidFormat, "模拟校验失败")
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "LOCKED_OUTPUT", new UTF8Encoding(false));
                    heldLock = new FileStream(outPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                ModelRepairResult result;
                try
                {
                    result = env.Service.Execute(item, outputPath);
                }
                finally
                {
                    if (heldLock != null)
                    {
                        heldLock.Dispose();
                    }
                }

                bool fileLeftBeforeCleanup = File.Exists(outputPath);
                if (fileLeftBeforeCleanup)
                {
                    File.Delete(outputPath);
                }

                Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                      result.CleanupAttempted && !result.CleanupSucceeded &&
                      result.FailureReason.Contains("清理输出文件失败") && fileLeftBeforeCleanup,
                    "S3-S: 校验失败且输出文件被占用无法清理时应明确记录清理失败与残留文件");
            }
        }

        // ================================================================== 第四阶段 S3 审查整改第一批：文件完整性与事务安全

        private sealed class FakeObjFileSystem : IObjFileSystem
        {
            public readonly Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            public Func<string, string, Exception> MoveHook;
            public Func<string, Exception> DeleteHook;
            public Action<string, string> AfterMove;

            public void AddFile(string path, string text)
            {
                Files[path] = Encoding.UTF8.GetBytes(text ?? string.Empty);
            }

            public string GetText(string path)
            {
                return Files.TryGetValue(path, out byte[] bytes) ? Encoding.UTF8.GetString(bytes) : null;
            }

            public bool FileExists(string path)
            {
                return Files.ContainsKey(path);
            }

            public long GetFileLength(string path)
            {
                return Files[path].Length;
            }

            public string ComputeSha256(string path)
            {
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(Files[path]);
                    var builder = new StringBuilder(hash.Length * 2);
                    for (int i = 0; i < hash.Length; i++)
                    {
                        builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                    }

                    return builder.ToString();
                }
            }

            public void MoveFile(string sourcePath, string destinationPath)
            {
                Exception hookError = MoveHook != null ? MoveHook(sourcePath, destinationPath) : null;
                if (hookError != null)
                {
                    throw hookError;
                }

                if (!Files.ContainsKey(sourcePath))
                {
                    throw new FileNotFoundException("源文件不存在", sourcePath);
                }

                if (Files.ContainsKey(destinationPath))
                {
                    throw new IOException("目标文件已存在：" + destinationPath);
                }

                Files[destinationPath] = Files[sourcePath];
                Files.Remove(sourcePath);
                AfterMove?.Invoke(sourcePath, destinationPath);
            }

            public void DeleteFile(string path)
            {
                Exception hookError = DeleteHook != null ? DeleteHook(path) : null;
                if (hookError != null)
                {
                    throw hookError;
                }

                if (!Files.ContainsKey(path))
                {
                    throw new FileNotFoundException("文件不存在", path);
                }

                Files.Remove(path);
            }
        }

        private sealed class TamperWriteObjCodec : IModelCodec
        {
            private readonly ObjModelCodec _inner = new ObjModelCodec();

            public Action<string> AfterWrite { get; set; }
            public Action<string> BeforeWrite { get; set; }
            public int WriteCalls { get; private set; }

            public string FormatId => _inner.FormatId;
            public IReadOnlyList<string> Extensions => _inner.Extensions;
            public ModelCapabilities Capabilities => _inner.Capabilities;

            public bool CanRead(string extension) => _inner.CanRead(extension);
            public bool CanWrite(string extension) => _inner.CanWrite(extension);
            public ModelReadResult Read(string fullPath) => _inner.Read(fullPath);
            public ModelInspectionReport Inspect(string fullPath) => _inner.Inspect(fullPath);

            public ModelWriteResult Write(ModelDocument document, string outputPath, ModelWriteOptions options)
            {
                WriteCalls++;
                BeforeWrite?.Invoke(outputPath);
                ModelWriteResult result = _inner.Write(document, outputPath, options);
                if (result != null && result.Success)
                {
                    AfterWrite?.Invoke(outputPath);
                }

                return result;
            }
        }

        private static string WriteUtf8(string path, string text)
        {
            File.WriteAllText(path, text, new UTF8Encoding(false));
            return path;
        }

        private static string NewMaterialSourceFixture(RepairTestEnv env, string name, string mtlName, string mtlContent)
        {
            string sourcePath = env.CopySourceFixture("repair_all_three_polygons.obj", name);
            string mtlPath = Path.Combine(env.SourceDir, mtlName);
            File.WriteAllText(mtlPath, mtlContent, new UTF8Encoding(false));
            return sourcePath;
        }

        private static void ConfigureTamperCodec(RepairTestEnv env, TamperWriteObjCodec codec)
        {
            env.CodecRegistry = new ModelCodecRegistry();
            env.CodecRegistry.Register(codec);
            env.Service = new ModelRepairService(env.Logging, env.Gate, env.Recheck, env.CodecRegistry, env.RuleRegistry);
        }

        private static bool PathListContains(IReadOnlyList<string> paths, string expected)
        {
            if (paths == null || expected == null)
            {
                return false;
            }

            for (int i = 0; i < paths.Count; i++)
            {
                if (string.Equals(paths[i], expected, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryCreateJunction(string linkPath, string targetPath)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(
                    "cmd.exe",
                    "/c mklink /J \"" + linkPath + "\" \"" + targetPath + "\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var process = System.Diagnostics.Process.Start(psi))
                {
                    if (process == null)
                    {
                        return false;
                    }

                    process.WaitForExit(15000);
                    return process.ExitCode == 0 && Directory.Exists(linkPath);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void TryDeleteJunction(string linkPath)
        {
            try
            {
                if (Directory.Exists(linkPath))
                {
                    Directory.Delete(linkPath, false);
                }
            }
            catch (Exception)
            {
                // 清理失败不影响断言。
            }
        }

        private static void TestObjMtlReader()
        {
            // 正常解析：顺序、名称（含中文）、Kd 精确往返、CRLF、可选 BOM。
            string crlfText = "\uFEFF# 注释\nnewmtl mat_a\nKd 0.25 0.5 0.75\n\nnewmtl 材质B\r\nKd 1 0 0\r\n# 尾注释\n";
            ObjMtlReadResult ok = ObjMtlReader.ParseText(crlfText, "mem.mtl");
            Check(ok.Success && ok.Document != null && ok.Document.Materials.Count == 2 &&
                  ok.Document.Materials[0].Name == "mat_a" &&
                  ok.Document.Materials[0].DiffuseColor.X == 0.25f && ok.Document.Materials[0].DiffuseColor.Y == 0.5f &&
                  ok.Document.Materials[0].DiffuseColor.Z == 0.75f &&
                  ok.Document.Materials[1].Name == "材质B" &&
                  ok.Document.Materials[1].DiffuseColor.X == 1f && ok.Document.Materials[1].DiffuseColor.Y == 0f &&
                  ok.Document.Materials[1].DiffuseColor.Z == 0f,
                "S3-B1-MTL: 最小 MTL 读取器应严格解析 newmtl/Kd，保留顺序、中文名称与精确浮点数值");

            string[] rejected =
            {
                "newmtl a\nKd 1 0 0\nmap_Kd wood.png\n",
                "newmtl a\nKd 1 0 0\nKs 0 0 0\n",
                "newmtl a\nKd 1 0 0\nillum 2\n",
                "newmtl a\nKd 1 0 0\nNs 10\n",
                "newmtl a\nKd 1 0 0\nunknown 1\n",
                "newmtl a\nKd 1 0 0 # 行内注释\n",
                "newmtl a\nKd 1 0 0\nnewmtl a\nKd 0 1 0\n",
                "newmtl a\nKd 1 0 0\nKd 0 1 0\n",
                "Kd 1 0 0\nnewmtl a\n",
                "newmtl a\nnewmtl b\nKd 1 0 0\n",
                "newmtl a\n",
                "newmtl a\nKd 1 0\n",
                "newmtl a\nKd 1 0 0 0\n",
                "newmtl a\nKd NaN 0 0\n",
                "newmtl a\nKd Infinity 0 0\n",
                "newmtl a\nKd 1,5 0 0\n",
                "newmtl a\nKd 1 2 3\nnewmtl a b\n",
                "newmtl a b\nKd 1 0 0\n",
                "newmtl\nKd 1 0 0\n",
                "",
                "# 只有注释\n\n",
                "Kd 1 0 0\n"
            };
            for (int i = 0; i < rejected.Length; i++)
            {
                ObjMtlReadResult bad = ObjMtlReader.ParseText(rejected[i], "mem.mtl");
                Check(!bad.Success && bad.Document == null && !string.IsNullOrEmpty(bad.Message),
                    "S3-B1-MTL: 非法/不支持 MTL 输入应被严格拒绝（用例 #" + i + "：" + rejected[i].Replace("\n", "\\n") + "）");
            }

            using (var env = new RepairTestEnv())
            {
                string dir = Path.Combine(env.Root, "mtl-read");
                Directory.CreateDirectory(dir);
                ObjMtlReadResult missing = ObjMtlReader.Read(Path.Combine(dir, "none.mtl"));
                ObjMtlReadResult isDir = ObjMtlReader.Read(dir);
                string emptyPath = Path.Combine(dir, "empty.mtl");
                File.WriteAllBytes(emptyPath, Array.Empty<byte>());
                ObjMtlReadResult empty = ObjMtlReader.Read(emptyPath);
                string badUtf8Path = Path.Combine(dir, "badutf8.mtl");
                File.WriteAllBytes(badUtf8Path, new byte[] { (byte)'n', (byte)'e', (byte)'w', (byte)'m', (byte)'t', (byte)'l', (byte)' ', 0xC3, 0x28, (byte)'\n' });
                ObjMtlReadResult badUtf8 = ObjMtlReader.Read(badUtf8Path);
                string hugePath = Path.Combine(dir, "huge.mtl");
                File.WriteAllBytes(hugePath, new byte[ObjMtlReader.MaxFileSizeBytes + 16]);
                ObjMtlReadResult huge = ObjMtlReader.Read(hugePath);
                string validPath = WriteUtf8(Path.Combine(dir, "ok.mtl"), "newmtl only\nKd 0.1 0.2 0.3\n");
                ObjMtlReadResult valid = ObjMtlReader.Read(validPath);

                Check(!missing.Success && missing.ErrorCode == "mtl_not_found" && !isDir.Success &&
                      !empty.Success && empty.ErrorCode == "mtl_empty" &&
                      !badUtf8.Success && badUtf8.ErrorCode == "mtl_invalid_encoding" &&
                      !huge.Success && huge.ErrorCode == "mtl_limit_exceeded" &&
                      valid.Success && valid.Document.Materials.Count == 1 && valid.Document.Materials[0].Name == "only",
                    "S3-B1-MTL: 文件级校验应区分缺失/目录/空文件/非法 UTF-8/超限并能读取真实 MTL 文件");
            }
        }

        private static void TestObjWriteTransaction()
        {
            const string t1 = @"C:\out\.a.obj.tmpobj";
            const string t2 = @"C:\out\.a.mtl.tmpmtl";
            const string f1 = @"C:\out\a.obj";
            const string f2 = @"C:\out\a.mtl";

            // 1) 正常提交
            {
                var fs = new FakeObjFileSystem();
                fs.AddFile(t1, "OBJ");
                fs.AddFile(t2, "MTL");
                var tx = new ObjFileCommitTransaction(fs);
                ObjCommitOutcome outcome = tx.Commit(new[] { new ObjCommitTarget(t2, f2), new ObjCommitTarget(t1, f1) }, false, new[] { t1, t2 });
                Check(outcome.Success && outcome.ErrorCode == ModelErrorCode.None && !outcome.RollbackAttempted &&
                      outcome.RollbackSucceeded && outcome.OriginalFilesRestored && outcome.ResidualPaths.Count == 0 &&
                      fs.GetText(f1) == "OBJ" && fs.GetText(f2) == "MTL" && !fs.FileExists(t1) && !fs.FileExists(t2),
                    "S3-B1-TX: 正常提交应移动临时文件到最终路径并清理临时文件、无残留");
            }

            // 2) 目标已存在且不允许覆盖：不改动任何文件、清理临时文件
            {
                var fs = new FakeObjFileSystem();
                fs.AddFile(t1, "NEW_OBJ");
                fs.AddFile(f2, "EXISTING_MTL");
                var tx = new ObjFileCommitTransaction(fs);
                ObjCommitOutcome outcome = tx.Commit(new[] { new ObjCommitTarget(t2, f2), new ObjCommitTarget(t1, f1) }, false, new[] { t1 });
                Check(!outcome.Success && outcome.ErrorCode == ModelErrorCode.OutputFileExists &&
                      !outcome.RollbackAttempted && outcome.RollbackSucceeded && outcome.ResidualPaths.Count == 0 &&
                      fs.GetText(f2) == "EXISTING_MTL" && !fs.FileExists(f1) && !fs.FileExists(t1),
                    "S3-B1-TX: 已存在目标且不允许覆盖应返回 OutputFileExists，不覆盖原文件并清理临时文件");
            }

            // 3) 第二个文件提交失败 → 回滚已提交的第一个文件，无残留
            {
                var fs = new FakeObjFileSystem();
                fs.AddFile(t1, "OBJ");
                fs.AddFile(t2, "MTL");
                fs.MoveHook = (src, dst) => dst == f1 ? new IOException("模拟 OBJ 提交失败") : null;
                var tx = new ObjFileCommitTransaction(fs);
                ObjCommitOutcome outcome = tx.Commit(new[] { new ObjCommitTarget(t2, f2), new ObjCommitTarget(t1, f1) }, false, new[] { t1, t2 });
                Check(!outcome.Success && outcome.ErrorCode == ModelErrorCode.IoError &&
                      outcome.RollbackAttempted && outcome.RollbackSucceeded && outcome.OriginalFilesRestored &&
                      outcome.ResidualPaths.Count == 0 && outcome.Message.Contains("模拟 OBJ 提交失败") &&
                      !fs.FileExists(f1) && !fs.FileExists(f2) && !fs.FileExists(t1) && !fs.FileExists(t2) &&
                      outcome.TransactionDetail.Contains("") == true,
                    "S3-B1-TX: MTL 提交成功但 OBJ 提交失败时必须回滚删除 MTL 并清理临时文件、不留下半成品");
            }

            // 4) 回滚删除前校验身份：已提交文件被外部替换 → 不删除，记录残留并报告回滚失败
            {
                var fs = new FakeObjFileSystem();
                fs.AddFile(t1, "OBJ");
                fs.AddFile(t2, "MTL");
                fs.MoveHook = (src, dst) => dst == f1 ? new IOException("模拟 OBJ 提交失败") : null;
                fs.AfterMove = (src, dst) =>
                {
                    if (dst == f2)
                    {
                        fs.AddFile(f2, "EXTERNAL_REPLACEMENT");
                    }
                };
                var tx = new ObjFileCommitTransaction(fs);
                ObjCommitOutcome outcome = tx.Commit(new[] { new ObjCommitTarget(t2, f2), new ObjCommitTarget(t1, f1) }, false, new[] { t1, t2 });
                Check(!outcome.Success && outcome.RollbackAttempted && !outcome.RollbackSucceeded &&
                      outcome.ResidualPaths.Count == 1 && outcome.ResidualPaths[0] == f2 &&
                      fs.GetText(f2) == "EXTERNAL_REPLACEMENT" &&
                      outcome.TransactionDetail.Contains("外部修改或替换") && outcome.TransactionDetail.Contains("未删除"),
                    "S3-B1-TX: 回滚删除前必须校验文件身份，被外部替换的文件不得删除并记录为残留、报告回滚失败");
            }

            // 5) 回滚删除失败（IO 异常）→ 结构化为残留并报告失败
            {
                var fs = new FakeObjFileSystem();
                fs.AddFile(t1, "OBJ");
                fs.AddFile(t2, "MTL");
                fs.MoveHook = (src, dst) => dst == f1 ? new IOException("模拟 OBJ 提交失败") : null;
                fs.DeleteHook = path => path == f2 ? new IOException("模拟删除被占用") : null;
                var tx = new ObjFileCommitTransaction(fs);
                ObjCommitOutcome outcome = tx.Commit(new[] { new ObjCommitTarget(t2, f2), new ObjCommitTarget(t1, f1) }, false, new[] { t1, t2 });
                Check(!outcome.Success && outcome.RollbackAttempted && !outcome.RollbackSucceeded &&
                      PathListContains(outcome.ResidualPaths, f2) && fs.FileExists(f2) &&
                      outcome.TransactionDetail.Contains("模拟删除被占用"),
                    "S3-B1-TX: 回滚删除失败不得静默，必须记录残留路径与失败原因");
            }

            // 6) 覆盖模式：备份→提交失败→删除已提交并恢复备份（原文件内容恢复）
            {
                var fs = new FakeObjFileSystem();
                fs.AddFile(t1, "NEW_OBJ");
                fs.AddFile(t2, "NEW_MTL");
                fs.AddFile(f1, "OLD_OBJ");
                fs.AddFile(f2, "OLD_MTL");
                fs.MoveHook = (src, dst) =>
                {
                    if (dst == f1 && src == t1)
                    {
                        return new IOException("模拟 OBJ 提交失败");
                    }

                    return null;
                };
                var tx = new ObjFileCommitTransaction(fs);
                ObjCommitOutcome outcome = tx.Commit(new[] { new ObjCommitTarget(t2, f2), new ObjCommitTarget(t1, f1) }, true, new[] { t1, t2 });
                Check(!outcome.Success && outcome.RollbackAttempted && outcome.RollbackSucceeded &&
                      outcome.OriginalFilesRestored && outcome.ResidualPaths.Count == 0 &&
                      fs.GetText(f1) == "OLD_OBJ" && fs.GetText(f2) == "OLD_MTL" &&
                      !fs.FileExists(t1) && !fs.FileExists(t2) && fs.Files.Count == 2,
                    "S3-B1-TX: 覆盖模式失败回滚应删除已提交文件并恢复原文件（备份），不残留临时/备份文件");
            }

            // 7) 覆盖模式：备份恢复失败 → 报告原文件未恢复并保留备份路径
            {
                var fs = new FakeObjFileSystem();
                fs.AddFile(t1, "NEW_OBJ");
                fs.AddFile(t2, "NEW_MTL");
                fs.AddFile(f1, "OLD_OBJ");
                fs.AddFile(f2, "OLD_MTL");
                fs.MoveHook = (src, dst) =>
                {
                    if (dst == f1 && !src.StartsWith(f1 + ".bak-", StringComparison.OrdinalIgnoreCase))
                    {
                        return new IOException("模拟 OBJ 提交失败");
                    }

                    if (dst == f1 && src.StartsWith(f1 + ".bak-", StringComparison.OrdinalIgnoreCase))
                    {
                        return new IOException("模拟备份恢复失败");
                    }

                    return null;
                };
                var tx = new ObjFileCommitTransaction(fs);
                ObjCommitOutcome outcome = tx.Commit(new[] { new ObjCommitTarget(t2, f2), new ObjCommitTarget(t1, f1) }, true, new[] { t1, t2 });
                bool hasBackupResidual = false;
                for (int i = 0; i < outcome.ResidualPaths.Count; i++)
                {
                    if (outcome.ResidualPaths[i].StartsWith(f1 + ".bak-", StringComparison.OrdinalIgnoreCase))
                    {
                        hasBackupResidual = true;
                    }
                }

                Check(!outcome.Success && outcome.RollbackAttempted && !outcome.RollbackSucceeded &&
                      !outcome.OriginalFilesRestored && hasBackupResidual &&
                      outcome.TransactionDetail.Contains("模拟备份恢复失败") &&
                      fs.GetText(f2) == "OLD_MTL",
                    "S3-B1-TX: 备份恢复失败必须报告原文件未恢复并记录备份残留路径，其他原文件仍应恢复");
            }

            // 8) 覆盖模式成功：删除备份；备份删除失败 → 成功但记录残留
            {
                var fs = new FakeObjFileSystem();
                fs.AddFile(t1, "NEW_OBJ");
                fs.AddFile(t2, "NEW_MTL");
                fs.AddFile(f1, "OLD_OBJ");
                fs.AddFile(f2, "OLD_MTL");
                var tx = new ObjFileCommitTransaction(fs);
                ObjCommitOutcome ok = tx.Commit(new[] { new ObjCommitTarget(t2, f2), new ObjCommitTarget(t1, f1) }, true, new[] { t1, t2 });
                Check(ok.Success && ok.ResidualPaths.Count == 0 && fs.GetText(f1) == "NEW_OBJ" &&
                      fs.GetText(f2) == "NEW_MTL" && fs.Files.Count == 2,
                    "S3-B1-TX: 覆盖模式提交成功应保留新文件并删除备份文件");

                var fs2 = new FakeObjFileSystem();
                fs2.AddFile(t1, "NEW_OBJ");
                fs2.AddFile(t2, "NEW_MTL");
                fs2.AddFile(f1, "OLD_OBJ");
                fs2.AddFile(f2, "OLD_MTL");
                fs2.DeleteHook = path => path.StartsWith(f1 + ".bak-", StringComparison.OrdinalIgnoreCase)
                    ? new IOException("模拟备份删除失败")
                    : null;
                var tx2 = new ObjFileCommitTransaction(fs2);
                ObjCommitOutcome ok2 = tx2.Commit(new[] { new ObjCommitTarget(t2, f2), new ObjCommitTarget(t1, f1) }, true, new[] { t1, t2 });
                bool backupResidual = false;
                for (int i = 0; i < ok2.ResidualPaths.Count; i++)
                {
                    if (ok2.ResidualPaths[i].StartsWith(f1 + ".bak-", StringComparison.OrdinalIgnoreCase))
                    {
                        backupResidual = true;
                    }
                }

                Check(ok2.Success && backupResidual && ok2.TransactionDetail.Contains("删除备份文件失败"),
                    "S3-B1-TX: 提交成功但备份删除失败时应保留成功状态并如实记录备份残留与原因");
            }

            // 9) 清理本次创建的临时文件：删除失败记入残留
            {
                var fs = new FakeObjFileSystem();
                fs.AddFile(t1, "A");
                fs.AddFile(t2, "B");
                fs.DeleteHook = path => path == t2 ? new IOException("模拟临时文件被占用") : null;
                var tx = new ObjFileCommitTransaction(fs);
                ObjCleanupReport report = tx.CleanupCreatedFiles(new[] { t1, t2 });
                Check(!report.AllDeleted && report.ResidualPaths.Count == 1 && report.ResidualPaths[0] == t2 &&
                      !fs.FileExists(t1) && fs.FileExists(t2) && report.Detail.Contains("模拟临时文件被占用"),
                    "S3-B1-TX: 清理临时文件失败必须记录残留路径与原因，不静默吞掉");
            }

            // 10) 提交失败后临时文件清理失败 → 回滚标记失败并记录残留
            {
                var fs = new FakeObjFileSystem();
                fs.AddFile(t1, "OBJ");
                fs.AddFile(t2, "MTL");
                fs.MoveHook = (src, dst) => dst == f1 ? new IOException("模拟 OBJ 提交失败") : null;
                fs.DeleteHook = path => path == t1 ? new IOException("模拟临时文件清理失败") : null;
                var tx = new ObjFileCommitTransaction(fs);
                ObjCommitOutcome outcome = tx.Commit(new[] { new ObjCommitTarget(t2, f2), new ObjCommitTarget(t1, f1) }, false, new[] { t1, t2 });
                Check(!outcome.Success && outcome.RollbackAttempted && !outcome.RollbackSucceeded &&
                      outcome.ResidualPaths.Count == 1 && outcome.ResidualPaths[0] == t1 &&
                      fs.FileExists(t1) && !fs.FileExists(t2) &&
                      outcome.TransactionDetail.Contains("模拟临时文件清理失败"),
                    "S3-B1-TX: 提交失败且临时文件清理失败时必须记录残留并报告回滚未完全成功");
            }
        }

        private static void TestS3Batch1ServiceMtlVerification()
        {
            const string sourceMtlContent = "newmtl mat_a\nKd 0.8 0.8 0.8\nnewmtl mat_b\nKd 0.2 0.3 0.4\n";

            // 0) 基线：未篡改时成功，MTL 校验通过，源文件与源 MTL 不变
            using (var env = new RepairTestEnv())
            {
                string sourcePath = NewMaterialSourceFixture(env, "mtl_base.obj", "repair_all.mtl", sourceMtlContent);
                string sourceMtl = Path.Combine(env.SourceDir, "repair_all.mtl");
                AssetItem item = env.Import(sourcePath);
                string objHash = ComputeRepairTestSha256(sourcePath);
                string mtlHash = ComputeRepairTestSha256(sourceMtl);
                var codec = new TamperWriteObjCodec();
                ConfigureTamperCodec(env, codec);
                string outputPath = env.OutputPath("mtl_base_out.obj");

                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(result.Success && result.Verified && result.ResidualPaths.Count == 0 &&
                      result.TransactionDetail == string.Empty && result.Summary.Contains("配套材质库") &&
                      result.Summary.Contains("已校验通过") &&
                      File.Exists(outputPath) && File.Exists(Path.ChangeExtension(outputPath, ".mtl")) &&
                      ComputeRepairTestSha256(sourcePath) == objHash &&
                      ComputeRepairTestSha256(sourceMtl) == mtlHash,
                    "S3-B1-MTL: 正常修复应同时校验输出 OBJ 与配套 MTL 并保持源 OBJ/源 MTL 不变");
            }

            // 1..6) 输出 OBJ/MTL 各类篡改 → 必须 VerificationFailed 且清理本次输出
            var tamperCases = new (string Name, string ExpectReason, Action<string, string> Tamper, bool ExpectObjDeleted, bool ExpectMtlDeleted)[]
            {
                ("mtl_deleted", "配套 MTL 文件不存在", (outPath, _) => File.Delete(Path.ChangeExtension(outPath, ".mtl")), true, true),
                ("mtl_wrong_name", "名称不一致", (outPath, _) => WriteUtf8(Path.ChangeExtension(outPath, ".mtl"), "newmtl wrong_a\nKd 0.8 0.8 0.8\nnewmtl wrong_b\nKd 0.8 0.8 0.8\n"), true, true),
                ("mtl_unsupported_directive", "map_Kd", (outPath, _) =>
                {
                    string mtl = Path.ChangeExtension(outPath, ".mtl");
                    File.AppendAllText(mtl, "map_Kd wood.png\n", new UTF8Encoding(false));
                }, true, true),
                ("mtl_kd_tampered", "Kd 数值不一致", (outPath, _) =>
                {
                    string mtl = Path.ChangeExtension(outPath, ".mtl");
                    string[] lines = File.ReadAllLines(mtl, Encoding.UTF8);
                    for (int li = 0; li < lines.Length; li++)
                    {
                        if (lines[li].StartsWith("Kd ", StringComparison.Ordinal))
                        {
                            string[] parts = lines[li].Split(' ');
                            parts[3] = "0.9";
                            lines[li] = string.Join(" ", parts);
                            break;
                        }
                    }

                    File.WriteAllLines(mtl, lines, new UTF8Encoding(false));
                }, true, true),
                ("obj_mtllib_other", "mtllib 引用", (outPath, _) =>
                {
                    string text = File.ReadAllText(outPath, Encoding.UTF8);
                    string expectedRef = "mtllib " + Path.GetFileNameWithoutExtension(outPath) + ".mtl";
                    File.WriteAllText(outPath, text.Replace(expectedRef, "mtllib other.mtl"), new UTF8Encoding(false));
                }, true, true),
                ("obj_extra_usemtl", "材质数量", (outPath, _) =>
                {
                    File.AppendAllText(outPath, "usemtl ghost\n", new UTF8Encoding(false));
                }, true, true)
            };

            for (int i = 0; i < tamperCases.Length; i++)
            {
                var tc = tamperCases[i];
                using (var env = new RepairTestEnv())
                {
                    string sourcePath = NewMaterialSourceFixture(env, tc.Name + ".obj", "repair_all.mtl", sourceMtlContent);
                    string sourceMtl = Path.Combine(env.SourceDir, "repair_all.mtl");
                    AssetItem item = env.Import(sourcePath);
                    string objHash = ComputeRepairTestSha256(sourcePath);
                    string mtlHash = ComputeRepairTestSha256(sourceMtl);
                    var codec = new TamperWriteObjCodec();
                    codec.AfterWrite = outPath => tc.Tamper(outPath, sourcePath);
                    ConfigureTamperCodec(env, codec);
                    string outputPath = env.OutputPath(tc.Name + "_out.obj");
                    string mtlPath = Path.ChangeExtension(outputPath, ".mtl");
                    int logStart = env.Logging.Entries.Count;

                    ModelRepairResult result = env.Service.Execute(item, outputPath);
                    Check(!result.Success && !result.Verified && result.Status == ModelRepairStatus.VerificationFailed &&
                          result.FailureReason.Contains(tc.ExpectReason) &&
                          result.CleanupAttempted && result.CleanupSucceeded &&
                          ComputeRepairTestSha256(sourcePath) == objHash &&
                          ComputeRepairTestSha256(sourceMtl) == mtlHash &&
                          HasLog(env.Logging, logStart, LogResult.Error, "失败") &&
                          (tc.ExpectObjDeleted ? !File.Exists(outputPath) : true) &&
                          (tc.ExpectMtlDeleted ? !File.Exists(mtlPath) : true),
                        "S3-B1-MTL: 输出文件篡改场景「" + tc.Name + "」必须判 VerificationFailed、清理本次输出、保持源文件不变");
                }
            }

            // 7) 写入期间源 MTL 被修改 → SourceModified（源 MTL 纳入同一组基线校验）
            using (var env = new RepairTestEnv())
            {
                string sourcePath = NewMaterialSourceFixture(env, "srcmtl_changed.obj", "repair_all.mtl", sourceMtlContent);
                string sourceMtl = Path.Combine(env.SourceDir, "repair_all.mtl");
                AssetItem item = env.Import(sourcePath);
                string objHash = ComputeRepairTestSha256(sourcePath);
                var codec = new TamperWriteObjCodec();
                codec.AfterWrite = _ => File.AppendAllText(sourceMtl, "Kd 1 1 1\n", new UTF8Encoding(false));
                ConfigureTamperCodec(env, codec);
                string outputPath = env.OutputPath("srcmtl_changed_out.obj");
                string mtlPath = Path.ChangeExtension(outputPath, ".mtl");

                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.SourceModified &&
                      !result.SourceUnchanged && result.FailureReason.Contains("源文件发生变化") &&
                      result.FailureReason.Contains("repair_all.mtl") &&
                      result.CleanupAttempted && result.CleanupSucceeded &&
                      !File.Exists(outputPath) && !File.Exists(mtlPath) &&
                      ComputeRepairTestSha256(sourcePath) == objHash,
                    "S3-B1-MTL: 写入期间源 MTL 被修改必须判 SourceModified、拒绝成功并清理本次输出，源 OBJ 不变");
            }
        }

        private static void TestS3Batch1SnapshotAndSourceProtection()
        {
            // 1) Read 与 Inspect 基于同一份临时快照（同一路径、不等于源文件路径、不在源目录），调用后快照已清理
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "snap_read.obj");
                AssetItem item = env.Import(sourcePath);
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                string readPath = null;
                string inspectPath = null;
                stub.ReadHandler = path =>
                {
                    readPath = path;
                    return ModelReadResult.Succeeded(sourceDoc);
                };
                stub.InspectHandler = path =>
                {
                    inspectPath = path;
                    return NewStubReport(path, "unused_vertex");
                };
                ConfigureStubCodec(env, stub);
                string outputPath = env.OutputPath("snap_read_out.obj");

                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                bool snapshotGone = readPath != null && !File.Exists(readPath) &&
                                    !Directory.Exists(Path.GetDirectoryName(readPath));
                Check(preview.CanExecute && readPath != null && inspectPath != null &&
                      string.Equals(readPath, inspectPath, StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(Path.GetFullPath(readPath), Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase) &&
                      !PathRealPathHelper.IsSameOrInsideDirectory(Path.GetDirectoryName(readPath), env.SourceDir) &&
                      snapshotGone &&
                      preview.BeforeReport != null && preview.BeforeReport.FilePath == item.FullPath,
                    "S3-B1-SNAP: Read/Inspect 必须基于同一份临时快照（不在源目录），报告路径映射回源文件，预览结束后清理快照");
            }

            // 2) 读取期间源文件被修改（快照后活源文件变化）→ 预览阻止为 FileCheckFailed 并清理快照
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "snap_during_read.obj");
                AssetItem item = env.Import(sourcePath);
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                string readPath = null;
                stub.ReadHandler = path =>
                {
                    readPath = path;
                    File.AppendAllText(sourcePath, "v 6 6 6\n", new UTF8Encoding(false));
                    return ModelReadResult.Succeeded(sourceDoc);
                };
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                ConfigureStubCodec(env, stub);

                ModelRepairPreview preview = env.Service.BuildPreview(item, env.OutputPath("snap_during_out.obj"));
                Check(!preview.CanExecute && preview.Status == ModelRepairStatus.FileCheckFailed &&
                      preview.BlockingReason.Contains("源文件发生变化") &&
                      readPath != null && !File.Exists(readPath) &&
                      !Directory.Exists(Path.GetDirectoryName(readPath)),
                    "S3-B1-SNAP: 快照建立后源文件被修改时预览必须阻止为 FileCheckFailed，并清理临时快照");
            }

            // 3) 源文件被独占占用无法复制快照 → FileCheckFailed（不崩溃、不读取任意内容）
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "snap_locked.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("snap_locked_out.obj");
                using (var hold = new FileStream(sourcePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    ModelSourceSnapshot lockedSnapshot = ModelSourceSnapshot.TryCreateObj(sourcePath, out string lockedError);
                    Check(lockedSnapshot == null && !string.IsNullOrEmpty(lockedError) && lockedError.Contains("快照"),
                        "S3-B1-SNAP: 源文件被独占占用时快照复制应明确失败并说明原因");
                    ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                    Check(!preview.CanExecute && preview.Status == ModelRepairStatus.FileCheckFailed &&
                          !string.IsNullOrEmpty(preview.BlockingReason) && !File.Exists(outputPath),
                        "S3-B1-SNAP: 源文件被独占占用时预览应如实失败（FileCheckFailed），不写任何文件");
                }
            }

            // 4) 源 MTL 超过快照大小上限 → FileCheckFailed
            using (var env = new RepairTestEnv())
            {
                string sourcePath = Path.Combine(env.SourceDir, "big_mtl.obj");
                WriteUtf8(sourcePath, "mtllib big.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nv 8 8 8\nf 1 2 3\n");
                string bigMtl = Path.Combine(env.SourceDir, "big.mtl");
                File.WriteAllBytes(bigMtl, new byte[ModelSourceSnapshot.MaxMtlSizeBytes + 16]);
                AssetItem item = env.Import(sourcePath);
                ModelRepairPreview preview = env.Service.BuildPreview(item, env.OutputPath("big_mtl_out.obj"));
                Check(!preview.CanExecute && preview.Status == ModelRepairStatus.FileCheckFailed &&
                      preview.BlockingReason.Contains("快照大小上限") && preview.BlockingReason.Contains("big.mtl"),
                    "S3-B1-SNAP: 源 MTL 超过快照大小上限必须明确失败，不进行无界复制");
            }

            // 5) 源 OBJ 引用过多 MTL（超过快照数量上限）→ FileCheckFailed
            using (var env = new RepairTestEnv())
            {
                var sb = new StringBuilder();
                for (int i = 0; i < ModelSourceSnapshot.MaxMtlFileCount + 1; i++)
                {
                    string mtlName = "m" + i + ".mtl";
                    WriteUtf8(Path.Combine(env.SourceDir, mtlName), "newmtl m" + i + "\nKd 0.5 0.5 0.5\n");
                    sb.Append("mtllib ").Append(mtlName).Append('\n');
                }

                sb.Append("v 0 0 0\nv 1 0 0\nv 0 1 0\nv 8 8 8\nf 1 2 3\n");
                string sourcePath = Path.Combine(env.SourceDir, "many_mtl.obj");
                WriteUtf8(sourcePath, sb.ToString());
                AssetItem item = env.Import(sourcePath);
                ModelRepairPreview preview = env.Service.BuildPreview(item, env.OutputPath("many_mtl_out.obj"));
                Check(!preview.CanExecute && preview.Status == ModelRepairStatus.FileCheckFailed &&
                      preview.BlockingReason.Contains("数量超过快照上限"),
                    "S3-B1-SNAP: 源 MTL 数量超过快照上限必须明确失败");
            }

            // 6) 预览生成后源文件被修改 → 执行时重新复检/建立快照失败，不生成输出
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "preview_then_change.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("preview_then_change_out.obj");
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(preview.CanExecute, "S3-B1-SNAP: 修改前预览应可执行");
                File.AppendAllText(sourcePath, "\n# changed after preview\n", new UTF8Encoding(false));
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.FileCheckFailed &&
                      !File.Exists(outputPath),
                    "S3-B1-SNAP: 预览后、执行前源文件被修改时执行必须失败（不写输出）");
            }

            // 7) 快照清理失败（文件被占用）→ 预览警告中如实报告残留路径
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "snap_cleanup_fail.obj");
                AssetItem item = env.Import(sourcePath);
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                string snapshotPath = null;
                FileStream hold = null;
                stub.ReadHandler = path =>
                {
                    snapshotPath = path;
                    hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    return ModelReadResult.Succeeded(sourceDoc);
                };
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                ConfigureStubCodec(env, stub);
                try
                {
                    ModelRepairPreview preview = env.Service.BuildPreview(item, env.OutputPath("snap_cleanup_out.obj"));
                    string note = null;
                    for (int i = 0; i < preview.Warnings.Count; i++)
                    {
                        if (preview.Warnings[i].Contains("临时读取快照清理失败"))
                        {
                            note = preview.Warnings[i];
                        }
                    }

                    Check(preview.CanExecute && note != null && snapshotPath != null && note.Contains(snapshotPath),
                        "S3-B1-SNAP: 快照清理失败时必须在预览警告中如实报告残留路径，不静默忽略");
                }
                finally
                {
                    if (hold != null)
                    {
                        hold.Dispose();
                    }

                    if (snapshotPath != null)
                    {
                        try
                        {
                            if (File.Exists(snapshotPath))
                            {
                                File.Delete(snapshotPath);
                            }

                            string dir = Path.GetDirectoryName(snapshotPath);
                            if (Directory.Exists(dir))
                            {
                                Directory.Delete(dir, true);
                            }
                        }
                        catch (Exception)
                        {
                            // 测试收尾清理失败不影响断言。
                        }
                    }
                }
            }

            // 8) 执行成功但快照清理失败 → 成功结果如实记录快照残留路径
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "snap_exec_residual.obj");
                AssetItem item = env.Import(sourcePath);
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                ModelDocument expectedDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                string snapshotPath = null;
                FileStream hold = null;
                string outputPath = env.OutputPath("snap_exec_residual_out.obj");
                stub.ReadHandler = path =>
                {
                    if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
                    {
                        return ModelReadResult.Succeeded(expectedDoc);
                    }

                    snapshotPath = path;
                    return ModelReadResult.Succeeded(sourceDoc);
                };
                stub.InspectHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelInspectionReport.Create("obj", path, StubRepairCapabilities(), null, "模拟修复后检测")
                    : NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OUT", new UTF8Encoding(false));
                    hold = new FileStream(snapshotPath, FileMode.Open, FileAccess.Read, FileShare.None);
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                try
                {
                    ModelRepairResult result = env.Service.Execute(item, outputPath);
                    Check(result.Success && result.Verified && snapshotPath != null &&
                          PathListContains(result.ResidualPaths, snapshotPath) &&
                          result.Summary.Contains("临时读取快照清理失败"),
                        "S3-B1-SNAP: 执行成功但快照清理失败时结果必须如实记录残留路径与说明");
                }
                finally
                {
                    if (hold != null)
                    {
                        hold.Dispose();
                    }

                    if (snapshotPath != null)
                    {
                        try
                        {
                            if (File.Exists(snapshotPath))
                            {
                                File.Delete(snapshotPath);
                            }

                            string dir = Path.GetDirectoryName(snapshotPath);
                            if (Directory.Exists(dir))
                            {
                                Directory.Delete(dir, true);
                            }
                        }
                        catch (Exception)
                        {
                            // 测试收尾清理失败不影响断言。
                        }
                    }
                }
            }
        }

        private static void TestS3Batch1TextureRejectionAndPathSafety()
        {
            // 1) 服务层对纹理引用硬阻断（源文档/修复后文档）
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "tex_reject.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("tex_reject_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                sourceDoc.Textures.Add(new ModelTexture { Name = "diffuse", Path = "textures/wood.png" });
                stub.ReadHandler = path => ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) => throw new InvalidOperationException("含纹理文档不应进入写入器");
                ConfigureStubCodec(env, stub);

                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(!preview.CanExecute && preview.Status == ModelRepairStatus.WriterIncompatible &&
                      preview.BlockingReason.Contains("纹理") && preview.BlockingReason.Contains("阻止"),
                    "S3-B1-TEX: 源文档含纹理列表时服务层预览必须硬阻断（WriterIncompatible），不能仅依赖警告");
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.WriterIncompatible &&
                      stub.WriteCalls == 0 && !File.Exists(outputPath),
                    "S3-B1-TEX: 含纹理文档执行必须被阻止且不调用写入器、不生成文件");
            }

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "tex_idx_reject.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("tex_idx_reject_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(true);
                sourceDoc.Materials[0].DiffuseTextureIndex = 0;
                stub.ReadHandler = path => ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) => throw new InvalidOperationException("含纹理引用文档不应进入写入器");
                ConfigureStubCodec(env, stub);

                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(!preview.CanExecute && preview.Status == ModelRepairStatus.WriterIncompatible &&
                      preview.BlockingReason.Contains("DiffuseTextureIndex") && preview.BlockingReason.Contains("纹理"),
                    "S3-B1-TEX: 材质 DiffuseTextureIndex>=0（即使纹理列表为空）必须被服务层硬阻断");
            }

            // 2) 路径保护：非法文件名、目录联接绕过、真实路径比较
            Check(!PathRealPathHelper.ValidateFileName("a<b.obj", out _) &&
                  !PathRealPathHelper.ValidateFileName("CON.obj", out _) &&
                  !PathRealPathHelper.ValidateFileName("com1.txt", out _) &&
                  !PathRealPathHelper.ValidateFileName("trail .", out _) &&
                  !PathRealPathHelper.ValidateFileName(" ", out _) &&
                  PathRealPathHelper.ValidateFileName("normal.obj", out _) &&
                  PathRealPathHelper.ValidateFileName("材质_01.obj", out _),
                "S3-B1-PATH: 文件名校验应拒绝非法字符/保留设备名/结尾点空格并允许正常与中文文件名");

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "path_safety.obj");
                AssetItem item = env.Import(sourcePath);

                ModelRepairPreview conPreview = env.Service.BuildPreview(item, env.OutputPath("CON.obj"));
                Check(!conPreview.CanExecute && conPreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      conPreview.BlockingReason.Contains("保留设备名"),
                    "S3-B1-PATH: 输出文件名为 Windows 保留设备名应在预览阶段被拒绝");

                string siblingDir = Path.Combine(env.Root, "output_sibling");
                Directory.CreateDirectory(siblingDir);
                string innerDir = Path.Combine(env.OutputDir, "inner");
                Directory.CreateDirectory(innerDir);
                Check(!PathRealPathHelper.IsSameOrInsideDirectory(siblingDir, env.OutputDir) &&
                      PathRealPathHelper.IsSameOrInsideDirectory(innerDir, env.OutputDir) &&
                      PathRealPathHelper.IsSameOrInsideDirectory(env.OutputDir, env.OutputDir),
                    "S3-B1-PATH: 目录包含判断不得把相似前缀目录误判为子目录，真实子目录与自身应为真");
                Check(PathRealPathHelper.AreSamePath(Path.Combine(env.SourceDir, "."), env.SourceDir) &&
                      !PathRealPathHelper.AreSamePath(sourcePath, env.OutputDir),
                    "S3-B1-PATH: 真实路径同一性判断应规范化相对片段");

                // 目录联接（junction）：词法路径不同但真实路径位于源目录内 → 必须拒绝
                string linkPath = Path.Combine(env.Root, "link_to_source");
                bool created = TryCreateJunction(linkPath, env.SourceDir);
                try
                {
                    Check(created, "S3-B1-PATH: 目录联接创建应成功（用于验证链接绕过保护）");
                    if (created)
                    {
                        string viaLink = Path.Combine(linkPath, "via_link_out.obj");
                        ModelRepairPreview linkPreview = env.Service.BuildPreview(item, viaLink);
                        Check(!linkPreview.CanExecute && linkPreview.Status == ModelRepairStatus.OutputPathInvalid &&
                              linkPreview.BlockingReason.Contains("源素材所在目录") &&
                              !File.Exists(Path.Combine(env.SourceDir, "via_link_out.obj")),
                            "S3-B1-PATH: 通过目录联接指向源目录的输出路径必须被真实路径校验拒绝");

                        // 写入器自身的源目录保护同样基于真实路径
                        var doc = new ModelDocument("obj", new ObjModelCodec().Capabilities, sourcePath);
                        var mesh = new ModelMesh { Name = "m" };
                        mesh.Positions.Add(new ModelVector3(0f, 0f, 0f));
                        mesh.Positions.Add(new ModelVector3(1f, 0f, 0f));
                        mesh.Positions.Add(new ModelVector3(0f, 1f, 0f));
                        mesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }));
                        doc.Meshes.Add(mesh);
                        ModelWriteResult writeViaLink = new ObjModelCodec().Write(doc, viaLink, ModelWriteOptions.Default);
                        Check(!writeViaLink.Success && writeViaLink.ErrorCode == ModelErrorCode.InvalidOutputPath &&
                              writeViaLink.Message.Contains("源素材所在目录") && !File.Exists(viaLink),
                            "S3-B1-PATH: 写入器自身的源目录保护也必须按真实路径拒绝目录联接绕过");
                    }
                }
                finally
                {
                    TryDeleteJunction(linkPath);
                }
            }
        }

        private static void TestS3Batch1CleanupIdentity()
        {
            // 1) 校验失败后清理时输出文件已被外部替换 → 不删除该文件，记录残留并报告清理失败
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "cleanup_replace.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("cleanup_replace_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                stub.ReadHandler = path =>
                {
                    if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
                    {
                        WriteUtf8(outputPath, "EXTERNAL_REPLACEMENT");
                        return ModelReadResult.Failed(ModelErrorCode.InvalidFormat, "模拟读取失败");
                    }

                    return ModelReadResult.Succeeded(sourceDoc);
                };
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    WriteUtf8(outPath, "INITIAL_OUTPUT");
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                try
                {
                    ModelRepairResult result = env.Service.Execute(item, outputPath);
                    Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                          result.CleanupAttempted && !result.CleanupSucceeded &&
                          PathListContains(result.ResidualPaths, outputPath) &&
                          result.FailureReason.Contains("已被外部修改或替换") &&
                          result.FailureReason.Contains("清理输出文件失败") &&
                          File.Exists(outputPath) && File.ReadAllText(outputPath) == "EXTERNAL_REPLACEMENT",
                        "S3-B1-CLEANUP: 失败清理前必须校验输出文件身份，被外部替换的文件不得删除并如实报告残留");
                }
                finally
                {
                    try
                    {
                        if (File.Exists(outputPath))
                        {
                            File.Delete(outputPath);
                        }
                    }
                    catch (Exception)
                    {
                        // 忽略测试收尾清理异常。
                    }
                }
            }

            // 2) 写入事务结构化失败结果映射到修复结果与日志
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "tx_fail.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("tx_fail_out.obj");
                string residualPath = outputPath + ".part";
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                stub.ReadHandler = path => ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) => ModelWriteResult.Failed(
                    ModelErrorCode.IoError,
                    "模拟提交失败",
                    rollbackAttempted: true,
                    rollbackSucceeded: false,
                    originalFilesRestored: false,
                    residualPaths: new[] { residualPath },
                    transactionDetail: "模拟备份恢复失败");
                ConfigureStubCodec(env, stub);
                int logStart = env.Logging.Entries.Count;

                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.WriteFailed &&
                      result.WriteRollbackAttempted && !result.WriteRollbackSucceeded &&
                      !result.OriginalFilesRestored &&
                      result.CleanupAttempted && !result.CleanupSucceeded &&
                      PathListContains(result.ResidualPaths, residualPath) &&
                      result.FailureReason.Contains("回滚失败") && result.FailureReason.Contains(residualPath) &&
                      result.FailureReason.Contains("原有文件未能恢复") &&
                      result.FailureReason.Contains("模拟备份恢复失败") &&
                      HasLog(env.Logging, logStart, LogResult.Error, residualPath),
                    "S3-B1-TX: 写入事务回滚失败/备份恢复失败必须结构化返回（回滚状态、残留路径、原文件未恢复）并写日志");
            }

            // 3) 写入事务回滚成功 → 结构化报告已回滚且无残留
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "tx_rollback_ok.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("tx_rollback_ok_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                stub.ReadHandler = path => ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) => ModelWriteResult.Failed(
                    ModelErrorCode.IoError,
                    "模拟提交失败",
                    rollbackAttempted: true,
                    rollbackSucceeded: true,
                    originalFilesRestored: true,
                    residualPaths: null,
                    transactionDetail: string.Empty);
                ConfigureStubCodec(env, stub);

                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.WriteFailed &&
                      result.WriteRollbackAttempted && result.WriteRollbackSucceeded &&
                      result.OriginalFilesRestored && result.ResidualPaths.Count == 0 &&
                      result.CleanupAttempted && result.CleanupSucceeded &&
                      result.FailureReason.Contains("已回滚本次写入"),
                    "S3-B1-TX: 写入事务回滚成功应结构化报告已回滚、无残留且清理成功");
            }

            // 4) ModelWriteResult 默认/诊断工厂字段
            ModelWriteResult plainFail = ModelWriteResult.Failed(ModelErrorCode.IoError, "x");
            ModelWriteResult diagFail = ModelWriteResult.Failed(
                ModelErrorCode.IoError, "x", true, false, false, new[] { @"C:\r\a.tmp" }, "detail");
            ModelWriteResult diagOk = ModelWriteResult.SucceededWithDiagnostics(@"C:\o\a.obj", "ok", new[] { @"C:\o\a.bak-1" }, "detail");
            Check(!plainFail.RollbackAttempted && plainFail.RollbackSucceeded && plainFail.OriginalFilesRestored &&
                  plainFail.ResidualPaths.Count == 0 && plainFail.TransactionDetail == string.Empty &&
                  diagFail.RollbackAttempted && !diagFail.RollbackSucceeded && !diagFail.OriginalFilesRestored &&
                  diagFail.HasResidualFiles && diagFail.ResidualPaths[0] == @"C:\r\a.tmp" &&
                  diagFail.TransactionDetail == "detail" &&
                  diagOk.Success && diagOk.HasResidualFiles && diagOk.ResidualPaths[0] == @"C:\o\a.bak-1",
                "S3-B1-TX: ModelWriteResult 默认值与诊断工厂应正确保留回滚/残留/详情字段");
        }

        private static void TestS3Batch1ResultPresentation()
        {
            var presenter = new ModelRepairPresenter();
            string nothing = presenter.ResultCleanupText;
            Check(nothing == "—", "S3-B1-UI: 无结果时清理说明为空占位");

            string rollbackDone = ModelRepairPresenter.FormatCleanupText(false, true, true, @"C://o//a.obj", @"C://o//a.mtl", null, true, true);
            string rollbackFailed = ModelRepairPresenter.FormatCleanupText(
                false, true, false, @"C://o//a.obj", @"C://o//a.mtl", new[] { @"C://o//a.obj.tmp", @"C://o//a.mtl.bak-1" }, true, false);
            string residualCleanup = ModelRepairPresenter.FormatCleanupText(
                false, true, false, @"C://o//a.obj", @"C://o//a.mtl", new[] { @"C://o//a.obj" }, false, true);
            string successResidual = ModelRepairPresenter.FormatCleanupText(
                true, false, true, @"C://o//a.obj", @"C://o//a.mtl", new[] { @"C://o//a.mtl.bak-1" }, false, true);
            string explicitResidual = ModelRepairPresenter.FormatCleanupText(
                false, false, true, @"C://o//a.obj", "", new[] { @"C://tmp//snapshot-1" }, false, true);

            Check(rollbackDone.Contains("已回滚本次写入") && rollbackDone.Contains("未留下半成品"),
                "S3-B1-UI: 写入回滚成功文案明确提示已回滚且无半成品");
            Check(rollbackFailed.Contains("写入回滚失败") && rollbackFailed.Contains(@"C://o//a.obj.tmp") &&
                  rollbackFailed.Contains(@"C://o//a.mtl.bak-1") && rollbackFailed.Contains("手动检查"),
                "S3-B1-UI: 写入回滚失败文案列出结构化残留路径并提示手动检查");
            Check(residualCleanup.Contains("清理失败") && residualCleanup.Contains(@"C://o//a.obj"),
                "S3-B1-UI: 校验失败清理失败文案使用结构化残留路径");
            Check(successResidual.Contains("输出文件已保留") && successResidual.Contains("可能残留") &&
                  successResidual.Contains(@"C://o//a.mtl.bak-1"),
                "S3-B1-UI: 成功但存在临时/备份残留时仍提示残留路径");
            Check(explicitResidual.Contains(@"C://tmp//snapshot-1") && explicitResidual.Contains("可能残留"),
                "S3-B1-UI: 未执行输出清理但存在其他残留（如临时快照）时如实提示");

            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "present_rollback.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("present_rollback_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                stub.ReadHandler = path => ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) => ModelWriteResult.Failed(
                    ModelErrorCode.IoError,
                    "模拟提交失败",
                    rollbackAttempted: true,
                    rollbackSucceeded: true,
                    originalFilesRestored: true,
                    residualPaths: null,
                    transactionDetail: string.Empty);
                ConfigureStubCodec(env, stub);
                ModelRepairResult rollbackOkResult = env.Service.Execute(item, outputPath);

                var presenter2 = new ModelRepairPresenter();
                presenter2.SetSelection(item);
                presenter2.SetResult(rollbackOkResult);
                Check(rollbackOkResult != null && !rollbackOkResult.Success &&
                      presenter2.ResultCleanupText.Contains("已回滚本次写入"),
                    "S3-B1-UI: 结果驱动的清理文案应展示写入回滚成功状态");
            }
        }

        // ================================================================== 第四阶段 S3 审查整改第二批：OBJ 数据保真与完整校验

        private static string FidelityFixture(string name)
        {
            return Path.Combine(_dir, "fidelity", name);
        }

        private static ModelDocument CloneForCompareTest(ModelDocument source)
        {
            ModelRepairRuleResult result = ApplyRepairRule(new UnusedVertexRepairRule(), source);
            return result.Document;
        }

        private static ModelDocument NewCompareRichDocument()
        {
            var doc = new ModelDocument("obj", StubRepairCapabilities(), @"C:\stub\rich.obj");
            var mesh = new ModelMesh { Name = "rich" };
            mesh.Positions.Add(new ModelVector3(0f, 0f, 0f));
            mesh.Positions.Add(new ModelVector3(1f, 0f, 0f));
            mesh.Positions.Add(new ModelVector3(0f, 1f, 0f));
            mesh.TexCoords.Add(new ModelVector2(0f, 0f));
            mesh.TexCoords.Add(new ModelVector2(1f, 0f));
            mesh.TexCoords.Add(new ModelVector2(0f, 1f));
            mesh.Normals.Add(new ModelVector3(0f, 0f, 1f));
            doc.Meshes.Add(mesh);
            doc.Hierarchy.Add(new ModelNode { Name = "Root", ParentIndex = -1, MeshIndex = 0 });
            doc.Hierarchy.Add(new ModelNode { Name = "Child", ParentIndex = 0, MeshIndex = 0 });
            doc.Materials.Add(new ModelMaterial { Name = "mat_a", DiffuseColor = new ModelVector3(0.2f, 0.3f, 0.4f), DiffuseTextureIndex = 0 });
            doc.Materials.Add(new ModelMaterial { Name = "mat_b", DiffuseColor = new ModelVector3(0.8f, 0.8f, 0.8f), DiffuseTextureIndex = -1 });
            doc.Textures.Add(new ModelTexture { Name = "diffuse", Path = "textures/a.png", IsEmbedded = false });
            var face = new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1, 2 }, new[] { 0, 0, 0 }, 0) { NodeIndex = 1 };
            mesh.Faces.Add(face);
            return doc;
        }

        private static ModelInspectionReport NewFidelityReport(string path, string code, string message, ModelIssueSeverity severity)
        {
            return ModelInspectionReport.Create(
                "obj",
                path,
                StubRepairCapabilities(),
                new[] { new ModelInspectionIssue(severity, code, message, "line 1") },
                "模拟检测报告");
        }

        private static void TestS3Batch2ObjFidelity()
        {
            // ---------- 1) 阻断类夹具：预览与执行都必须 FidelityLoss，且不产生任何文件 ----------
            var blockedCases = new (string Fixture, string Name, string ExpectCode, string ExpectText)[]
            {
                ("fid_vertex_color.obj", "vertex_color", "unsupported_vertex_color", "v 指令包含超过 4 个分量"),
                ("fid_w_nonunit.obj", "w_nonunit", "unsupported_vertex_w", "第 4 个分量 w 不为 1"),
                ("fid_vt_extra.obj", "vt_extra", "unsupported_component", "vt 指令包含超过 2 个分量"),
                ("fid_vn_extra.obj", "vn_extra", "unsupported_component", "vn 指令包含超过 3 个数值"),
                ("fid_s_one.obj", "s_one", "unsupported_smoothing", "s 指令启用了平滑组"),
                ("fid_line.obj", "line", "unsupported_line_element", "l 指令（线元素）"),
                ("fid_point.obj", "point", "unsupported_point_element", "p 指令（点元素）"),
                ("fid_unknown.obj", "unknown", "unsupported_directive", "custom_thing"),
                ("fid_multi_group.obj", "multi_group", "multiple_group_names", "g 指令一行包含多个组名"),
                ("fid_root_group.obj", "root_group", "root_group_promoted_to_object", "g 指令出现在任何 o 对象之前")
            };

            for (int i = 0; i < blockedCases.Length; i++)
            {
                var tc = blockedCases[i];
                using (var env = new RepairTestEnv())
                {
                    string sourcePath = FidelityFixture(tc.Fixture);
                    string sourceHash = ComputeRepairTestSha256(sourcePath);
                    AssetItem item = env.Import(sourcePath);
                    string outputPath = env.OutputPath("fid_block_" + tc.Name + ".obj");

                    ModelInspectionReport report = new ObjModelCodec().Inspect(sourcePath);
                    Check(report != null && report.InspectionSupported && CountIssuesWithCode(report, tc.ExpectCode) >= 1,
                        "S3-B2-FID: 夹具「" + tc.Fixture + "」应被解析器标记为保真阻断代码 " + tc.ExpectCode);

                    ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                    Check(!preview.CanExecute && preview.Status == ModelRepairStatus.FidelityLoss &&
                          preview.BlockingReason.Contains("无法无损保留") &&
                          preview.BlockingReason.Contains(tc.ExpectCode) &&
                          preview.BlockingReason.Contains(tc.ExpectText) &&
                          !File.Exists(outputPath) && !File.Exists(Path.ChangeExtension(outputPath, ".mtl")),
                        "S3-B2-FID: 预览必须在写入前阻断无法保真的输入「" + tc.Name + "」，显示具体代码与原因");

                    int logStart = env.Logging.Entries.Count;
                    ModelRepairResult result = env.Service.Execute(item, outputPath);
                    Check(!result.Success && result.Status == ModelRepairStatus.FidelityLoss &&
                          result.BlockingReasonContains(tc.ExpectCode) &&
                          !File.Exists(outputPath) && !File.Exists(Path.ChangeExtension(outputPath, ".mtl")) &&
                          ComputeRepairTestSha256(sourcePath) == sourceHash &&
                          HasLog(env.Logging, logStart, LogResult.Error, "未执行"),
                        "S3-B2-FID: 执行层必须同样阻断无法保真输入「" + tc.Name + "」，不生成文件、源文件不变并写日志");
                }
            }

            // 根级 g 专项：真实夹具确认导出语义会由 g 变 o（因此必须阻断）
            {
                using (var env = new RepairTestEnv())
                {
                    string sourcePath = FidelityFixture("fid_root_group.obj");
                    ModelReadResult read = new ObjModelCodec().Read(sourcePath);
                    Check(read.Success && read.Document != null && read.Document.Hierarchy.Count == 1 &&
                          read.Document.Hierarchy[0].ParentIndex == -1 && read.Document.Hierarchy[0].Name == "Grid" &&
                          read.Document.Meshes[0].Faces[0].NodeIndex == 0,
                        "S3-B2-FID: 根级 g 在内部模型中被映射为根节点（ParentIndex=-1）");
                    AssetItem item = env.Import(sourcePath);
                    ModelRepairPreview preview = env.Service.BuildPreview(item, env.OutputPath("root_g_out.obj"));
                    Check(!preview.CanExecute && preview.Status == ModelRepairStatus.FidelityLoss &&
                          preview.BlockingReason.Contains("root_group_promoted_to_object") &&
                          preview.BlockingReason.Contains("变为 o 指令"),
                        "S3-B2-FID: 根级 g 因写出时会被替换为 o 指令而必须明确阻断（不扩展 ModelDocument）");
                }
            }

            // ---------- 2) 允许的安全规范化夹具：预览可执行、执行成功、输出语义一致、源文件不变 ----------
            var allowedCases = new (string Fixture, string Name, string ExpectCode, string ExpectNoteText, string ExpectRuleNote)[]
            {
                ("fid_w_unit.obj", "w_unit", "normalized_vertex_w", "normalized_vertex_w", "第 4 个分量 w 为 1"),
                ("fid_vt_single.obj", "vt_single", "partial_component", "partial_component", "vt 指令仅包含 1 个分量"),
                ("fid_s_off.obj", "s_off", "normalized_smoothing_off", "normalized_smoothing_off", "s off / s 0"),
                ("fid_s_zero.obj", "s_zero", "normalized_smoothing_off", "normalized_smoothing_off", "s off / s 0"),
                ("fid_safe_normalize.obj", "safe_normalize", "normalized_vertex_w", "normalized_vertex_w", "w 为 1"),
                ("fid_empty_group.obj", "empty_group", "empty_directive_argument", "empty_directive_argument", "g 指令缺少组名")
            };

            for (int i = 0; i < allowedCases.Length; i++)
            {
                var tc = allowedCases[i];
                using (var env = new RepairTestEnv())
                {
                    string sourcePath = FidelityFixture(tc.Fixture);
                    string sourceHash = ComputeRepairTestSha256(sourcePath);
                    AssetItem item = env.Import(sourcePath);
                    string outputPath = env.OutputPath("fid_allow_" + tc.Name + ".obj");

                    ModelInspectionReport report = new ObjModelCodec().Inspect(sourcePath);
                    Check(report != null && report.InspectionSupported && CountIssuesWithCode(report, tc.ExpectCode) >= 1 &&
                          CountIssuesWithCode(report, "unsupported_vertex_w") == 0 &&
                          CountIssuesWithCode(report, "unsupported_smoothing") == 0,
                        "S3-B2-FID: 安全规范化夹具「" + tc.Fixture + "」应记录对应规范化标记且不产生需阻断代码");

                    ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                    Check(preview.CanExecute && preview.Status == ModelRepairStatus.Ready &&
                          preview.TotalRemovedCount == 1 &&
                          preview.Warnings.AnyContains("规范化") &&
                          preview.Warnings.AnyContains(tc.ExpectNoteText) &&
                          preview.Warnings.AnyContains(tc.ExpectRuleNote),
                        "S3-B2-FID: 安全规范化夹具「" + tc.Name + "」预览应可执行并在提示中明确列出规范化项");

                    ModelRepairResult result = env.Service.Execute(item, outputPath);
                    ModelReadResult outRead = File.Exists(outputPath) ? new ObjModelCodec().Read(outputPath) : null;
                    ModelInspectionReport outReport = File.Exists(outputPath) ? new ObjModelCodec().Inspect(outputPath) : null;
                    Check(result.Success && result.Verified && outRead != null && outRead.Success &&
                          outReport != null && outReport.ErrorCount == 0 &&
                          outReport.GetTotalIssueCount("unused_vertex") == 0 &&
                          ComputeRepairTestSha256(sourcePath) == sourceHash,
                        "S3-B2-FID: 安全规范化夹具「" + tc.Name + "」执行应成功、目标问题消除、源文件不变");
                }
            }

            // 安全规范化数值细节：w=1 / 单分量 vt / 负索引综合
            {
                using (var env = new RepairTestEnv())
                {
                    string sourcePath = FidelityFixture("fid_safe_normalize.obj");
                    AssetItem item = env.Import(sourcePath);
                    string outputPath = env.OutputPath("safe_norm_out.obj");
                    ModelRepairResult result = env.Service.Execute(item, outputPath);
                    ModelReadResult outRead = result.Success ? new ObjModelCodec().Read(outputPath) : null;
                    ModelDocument doc = outRead != null && outRead.Success ? outRead.Document : null;
                    Check(result.Success && doc != null && doc.Meshes.Count == 1 &&
                          doc.Meshes[0].Positions.Count == 3 &&
                          doc.Meshes[0].Positions[0].X == 0f && doc.Meshes[0].Positions[1].X == 1f &&
                          doc.Meshes[0].Positions[2].Y == 1f &&
                          doc.Meshes[0].TexCoords.Count == 3 &&
                          doc.Meshes[0].TexCoords[0].X == 0.5f && doc.Meshes[0].TexCoords[0].Y == 0f &&
                          doc.Meshes[0].Faces.Count == 1 &&
                          SequenceEqual(doc.Meshes[0].Faces[0].PositionIndices, 0, 1, 2) &&
                          SequenceEqual(doc.Meshes[0].Faces[0].TexCoordIndices, 0, 1, 2) &&
                          doc.Hierarchy.Count == 1 && doc.Hierarchy[0].Name == "Safe",
                        "S3-B2-FID: 注释/空行/负索引/单位 w/单分量 vt/s off 安全规范化后几何、UV 与索引语义保持一致");
                }
            }
        }

        private static bool BlockingReasonContains(this ModelRepairResult result, string part)
        {
            return result != null && !string.IsNullOrEmpty(result.FailureReason) && result.FailureReason.Contains(part);
        }

        private static void TestS3Batch2SourceMtlFidelity()
        {
            const string validMtl = "newmtl mat_a\nKd 0.8 0.8 0.8\nnewmtl mat_b\nKd 0.8 0.8 0.8\n";

            // 1) 源 MTL 包含不支持的指令/属性 → 预览与执行均 FidelityLoss
            string[] unsupportedDirectives =
            {
                "map_Kd wood.png",
                "Ks 0.1 0.1 0.1",
                "Ka 0.1 0.1 0.1",
                "Ns 10",
                "d 0.5",
                "illum 2"
            };
            for (int i = 0; i < unsupportedDirectives.Length; i++)
            {
                string extra = unsupportedDirectives[i];
                using (var env = new RepairTestEnv())
                {
                    string sourcePath = env.CopySourceFixture("repair_all_three_polygons.obj", "mtl_loss_" + i + ".obj");
                    string mtlPath = Path.Combine(env.SourceDir, "repair_all.mtl");
                    File.WriteAllText(mtlPath, validMtl + extra + "\n", new UTF8Encoding(false));
                    string sourceHash = ComputeRepairTestSha256(sourcePath);
                    string mtlHash = ComputeRepairTestSha256(mtlPath);
                    AssetItem item = env.Import(sourcePath);
                    string outputPath = env.OutputPath("mtl_loss_out_" + i + ".obj");

                    ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                    Check(!preview.CanExecute && preview.Status == ModelRepairStatus.FidelityLoss &&
                          preview.BlockingReason.Contains("源材质库") &&
                          preview.BlockingReason.Contains("无法无损保留") &&
                          !File.Exists(outputPath),
                        "S3-B2-MTL: 源 MTL 含不支持指令「" + extra + "」时预览必须阻断为 FidelityLoss 并说明原因");
                    ModelRepairResult result = env.Service.Execute(item, outputPath);
                    Check(!result.Success && result.Status == ModelRepairStatus.FidelityLoss &&
                          !File.Exists(outputPath) && !File.Exists(Path.ChangeExtension(outputPath, ".mtl")) &&
                          ComputeRepairTestSha256(sourcePath) == sourceHash &&
                          ComputeRepairTestSha256(mtlPath) == mtlHash,
                        "S3-B2-MTL: 源 MTL 含不支持指令「" + extra + "」时执行必须阻断，不生成文件且源文件/源 MTL 不变");
                }
            }

            // 2) 源 MTL 存在 OBJ 未引用的额外材质 → 阻断
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_all_three_polygons.obj", "mtl_extra.obj");
                string mtlPath = Path.Combine(env.SourceDir, "repair_all.mtl");
                File.WriteAllText(mtlPath, validMtl + "newmtl extra_mat\nKd 1 0 0\n", new UTF8Encoding(false));
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("mtl_extra_out.obj");
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!preview.CanExecute && preview.Status == ModelRepairStatus.FidelityLoss &&
                      preview.BlockingReason.Contains("额外材质") && preview.BlockingReason.Contains("extra_mat") &&
                      !result.Success && result.Status == ModelRepairStatus.FidelityLoss && !File.Exists(outputPath),
                    "S3-B2-MTL: 源 MTL 含 OBJ 未引用的额外材质必须阻断（不能因输出 MTL 只含 newmtl/Kd 就认为源 MTL 无损）");
            }

            // 3) OBJ 使用材质在源 MTL 中缺少定义 → 阻断
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_all_three_polygons.obj", "mtl_missing_def.obj");
                string mtlPath = Path.Combine(env.SourceDir, "repair_all.mtl");
                File.WriteAllText(mtlPath, "newmtl mat_a\nKd 0.8 0.8 0.8\n", new UTF8Encoding(false));
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("mtl_missing_def_out.obj");
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(!preview.CanExecute && preview.Status == ModelRepairStatus.FidelityLoss &&
                      preview.BlockingReason.Contains("缺少 newmtl/Kd") && preview.BlockingReason.Contains("mat_b"),
                    "S3-B2-MTL: OBJ 使用材质在源 MTL 中缺少定义时必须阻断（无法确认原始 Kd）");
            }

            // 4) 多个 MTL 对同一材质定义冲突 Kd → 阻断
            using (var env = new RepairTestEnv())
            {
                string sourcePath = Path.Combine(env.SourceDir, "conflict_mtl.obj");
                File.WriteAllText(
                    sourcePath,
                    "mtllib a.mtl\nmtllib b.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nv 9 9 9\nusemtl mat_a\nf 1 2 3\n",
                    new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(env.SourceDir, "a.mtl"), "newmtl mat_a\nKd 0.1 0.2 0.3\n", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(env.SourceDir, "b.mtl"), "newmtl mat_a\nKd 0.4 0.5 0.6\n", new UTF8Encoding(false));
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("conflict_mtl_out.obj");
                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(!preview.CanExecute && preview.Status == ModelRepairStatus.FidelityLoss &&
                      preview.BlockingReason.Contains("不同的 Kd") && preview.BlockingReason.Contains("mat_a"),
                    "S3-B2-MTL: 多个源材质库对同一材质定义不同 Kd 时必须阻断");
            }

            // 5) 源 MTL 仅 newmtl/Kd 且与 OBJ 材质匹配 → 允许修复并保留源 Kd 数值与源 MTL 不变
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_all_three_polygons.obj", "mtl_preserve.obj");
                string mtlPath = Path.Combine(env.SourceDir, "repair_all.mtl");
                // 故意将 MTL 中材质定义顺序写得与 OBJ 引用顺序相反，验证按名称匹配合并
                File.WriteAllText(
                    mtlPath,
                    "newmtl mat_b\nKd 0.44 0.55 0.66\nnewmtl mat_a\nKd 0.11 0.22 0.33\n",
                    new UTF8Encoding(false));
                string objHash = ComputeRepairTestSha256(sourcePath);
                string mtlHash = ComputeRepairTestSha256(mtlPath);
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("mtl_preserve_out.obj");
                string outMtl = Path.ChangeExtension(outputPath, ".mtl");

                ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath);
                Check(preview.CanExecute && preview.Warnings.AnyContains("Kd") && preview.Warnings.AnyContains("已校验源材质库"),
                    "S3-B2-MTL: 仅含 newmtl/Kd 的源 MTL 应被接受并在预览提示中说明保留材质名称与 Kd");

                ModelRepairResult result = env.Service.Execute(item, outputPath);
                ObjMtlReadResult outMtlRead = File.Exists(outMtl) ? ObjMtlReader.Read(outMtl) : null;
                bool kdPreserved = outMtlRead != null && outMtlRead.Success && outMtlRead.Document.Materials.Count == 2 &&
                                   outMtlRead.Document.Materials[0].Name == "mat_a" &&
                                   outMtlRead.Document.Materials[0].DiffuseColor.X == 0.11f &&
                                   outMtlRead.Document.Materials[0].DiffuseColor.Y == 0.22f &&
                                   outMtlRead.Document.Materials[0].DiffuseColor.Z == 0.33f &&
                                   outMtlRead.Document.Materials[1].Name == "mat_b" &&
                                   outMtlRead.Document.Materials[1].DiffuseColor.X == 0.44f &&
                                   outMtlRead.Document.Materials[1].DiffuseColor.Y == 0.55f &&
                                   outMtlRead.Document.Materials[1].DiffuseColor.Z == 0.66f;
                Check(result.Success && result.Verified && kdPreserved &&
                      ComputeRepairTestSha256(sourcePath) == objHash &&
                      ComputeRepairTestSha256(mtlPath) == mtlHash,
                    "S3-B2-MTL: 源 MTL 仅含 newmtl/Kd 时修复成功且输出 MTL 精确保留源 Kd（按名称匹配），源 OBJ/源 MTL 不变");
            }
        }

        private static void TestS3Batch2DocumentCompare()
        {
            ModelDocument baseDoc = NewCompareRichDocument();
            ModelDocument same = CloneForCompareTest(baseDoc);
            string error;
            Check(ModelRepairService.CompareDocumentsForVerification(baseDoc, same, out error),
                "S3-B2-CMP: 完全一致的文档比较应通过");

            // 网格数量
            ModelDocument meshCount = CloneForCompareTest(baseDoc);
            meshCount.Meshes.Add(new ModelMesh { Name = "extra" });
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, meshCount, out error) &&
                  error.Contains("网格数量不一致"),
                "S3-B2-CMP: 网格数量不一致必须检出");

            // 顶点 / UV / 法线
            ModelDocument pos = CloneForCompareTest(baseDoc);
            pos.Meshes[0].Positions[1] = new ModelVector3(1.5f, 0f, 0f);
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, pos, out error) && error.Contains("坐标不一致"),
                "S3-B2-CMP: 顶点坐标不一致必须检出");
            ModelDocument uv = CloneForCompareTest(baseDoc);
            uv.Meshes[0].TexCoords[1] = new ModelVector2(1f, 0.5f);
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, uv, out error) && error.Contains("纹理坐标 #1 数值不一致"),
                "S3-B2-CMP: UV 数值不一致必须检出");
            ModelDocument normal = CloneForCompareTest(baseDoc);
            normal.Meshes[0].Normals[0] = new ModelVector3(0f, 1f, 0f);
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, normal, out error) && error.Contains("法线 #0 数值不一致"),
                "S3-B2-CMP: 法线数值不一致必须检出");

            // 面索引 / 属性 / MaterialIndex / NodeIndex
            ModelDocument facePos = CloneForCompareTest(baseDoc);
            facePos.Meshes[0].Faces[0] = new ModelFace(new[] { 0, 2, 1 }, new[] { 0, 1, 2 }, new[] { 0, 0, 0 }, 0) { NodeIndex = 1 };
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, facePos, out error) && error.Contains("顶点索引不一致"),
                "S3-B2-CMP: 面顶点索引不一致必须检出");
            ModelDocument faceUv = CloneForCompareTest(baseDoc);
            faceUv.Meshes[0].Faces[0] = new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1, 1 }, new[] { 0, 0, 0 }, 0) { NodeIndex = 1 };
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, faceUv, out error) && error.Contains("纹理坐标索引不一致"),
                "S3-B2-CMP: 面 UV 索引不一致必须检出");
            ModelDocument faceNormal = CloneForCompareTest(baseDoc);
            faceNormal.Meshes[0].Faces[0] = new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1, 2 }, new int[] { 0, -1, 0 }, 0) { NodeIndex = 1 };
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, faceNormal, out error) && error.Contains("法线索引不一致"),
                "S3-B2-CMP: 面法线索引（含 -1 缺失标记）不一致必须检出");
            ModelDocument faceMat = CloneForCompareTest(baseDoc);
            faceMat.Meshes[0].Faces[0] = new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1, 2 }, new[] { 0, 0, 0 }, 1) { NodeIndex = 1 };
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, faceMat, out error) && error.Contains("材质索引不一致"),
                "S3-B2-CMP: 面 MaterialIndex 不一致必须检出");
            ModelDocument faceNode = CloneForCompareTest(baseDoc);
            faceNode.Meshes[0].Faces[0] = new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1, 2 }, new[] { 0, 0, 0 }, 0) { NodeIndex = 0 };
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, faceNode, out error) && error.Contains("节点索引不一致"),
                "S3-B2-CMP: 面 NodeIndex 不一致必须检出");

            // 节点层级 / 名称 / MeshIndex
            ModelDocument nodeName = CloneForCompareTest(baseDoc);
            nodeName.Hierarchy[1].Name = "Other";
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, nodeName, out error) && error.Contains("名称或父子关系不一致"),
                "S3-B2-CMP: 节点名称不一致必须检出");
            ModelDocument nodeParent = CloneForCompareTest(baseDoc);
            nodeParent.Hierarchy[1].ParentIndex = -1;
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, nodeParent, out error) && error.Contains("名称或父子关系不一致"),
                "S3-B2-CMP: 节点父子关系不一致必须检出");
            ModelDocument nodeMesh = CloneForCompareTest(baseDoc);
            nodeMesh.Hierarchy[0].MeshIndex = 1;
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, nodeMesh, out error) && error.Contains("关联网格索引不一致"),
                "S3-B2-CMP: Node.MeshIndex 不一致必须检出");

            // 材质名称 / DiffuseColor / DiffuseTextureIndex
            ModelDocument matName = CloneForCompareTest(baseDoc);
            matName.Materials[0].Name = "renamed";
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, matName, out error) && error.Contains("材质 #0 名称不一致"),
                "S3-B2-CMP: 材质名称不一致必须检出");
            ModelDocument matColor = CloneForCompareTest(baseDoc);
            matColor.Materials[0].DiffuseColor = new ModelVector3(0.9f, 0.3f, 0.4f);
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, matColor, out error) && error.Contains("漫反射颜色不一致"),
                "S3-B2-CMP: 材质 DiffuseColor 不一致必须检出");
            ModelDocument matTexIndex = CloneForCompareTest(baseDoc);
            matTexIndex.Materials[0].DiffuseTextureIndex = -1;
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, matTexIndex, out error) && error.Contains("纹理引用索引不一致"),
                "S3-B2-CMP: 材质 DiffuseTextureIndex 不一致必须检出");

            // 纹理数量 / 明细
            ModelDocument texCount = CloneForCompareTest(baseDoc);
            texCount.Textures.Add(new ModelTexture { Name = "extra", Path = "textures/b.png", IsEmbedded = false });
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, texCount, out error) && error.Contains("纹理数量不一致"),
                "S3-B2-CMP: 纹理数量不一致必须检出");
            ModelDocument texPath = CloneForCompareTest(baseDoc);
            texPath.Textures[0].Path = "textures/other.png";
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, texPath, out error) && error.Contains("明细不一致") && error.Contains("textures/other.png"),
                "S3-B2-CMP: 纹理路径明细不一致必须检出");
            ModelDocument texName = CloneForCompareTest(baseDoc);
            texName.Textures[0].Name = "renamed_tex";
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, texName, out error) && error.Contains("明细不一致") && error.Contains("renamed_tex"),
                "S3-B2-CMP: 纹理名称明细不一致必须检出");
            ModelDocument texEmbedded = CloneForCompareTest(baseDoc);
            texEmbedded.Textures[0].IsEmbedded = true;
            Check(!ModelRepairService.CompareDocumentsForVerification(baseDoc, texEmbedded, out error) && error.Contains("明细不一致") && error.Contains("嵌入"),
                "S3-B2-CMP: 纹理嵌入标记不一致必须检出");

            // 服务层接线：重读文档节点 MeshIndex 不一致 → VerificationFailed 并清理输出
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "cmp_node_service.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("cmp_node_service_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                sourceDoc.Hierarchy.Add(new ModelNode { Name = "Root", ParentIndex = -1, MeshIndex = 0 });
                sourceDoc.Meshes[0].Faces[0].NodeIndex = 0;
                ModelDocument expectedDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                ModelDocument mismatchDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                mismatchDoc.Hierarchy[0].MeshIndex = 1;
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Succeeded(mismatchDoc)
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelInspectionReport.Create("obj", path, StubRepairCapabilities(), null, "模拟修复后检测")
                    : NewStubReport(path, "unused_vertex");
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OUT", new UTF8Encoding(false));
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                      result.FailureReason.Contains("关联网格索引不一致") &&
                      result.CleanupAttempted && result.CleanupSucceeded &&
                      !File.Exists(outputPath),
                    "S3-B2-CMP: 服务层完整数据比较应检出节点 MeshIndex 变化并清理本次输出");
            }
        }

        private static void TestS3Batch2ReportTotalsAndWhitelist()
        {
            // 1) 报告真实计数 API 与截断字段
            var displayed = new List<ModelInspectionIssue>();
            for (int i = 0; i < 100; i++)
            {
                displayed.Add(new ModelInspectionIssue(ModelIssueSeverity.Info, "duplicate_vertex", "重复顶点 #" + i, "顶点 #" + i));
            }

            displayed.Add(new ModelInspectionIssue(ModelIssueSeverity.Info, "issue_limit_reached", "duplicate_vertex 共 150 个", ""));
            var totals = new Dictionary<string, int>(StringComparer.Ordinal) { { "duplicate_vertex", 150 } };
            ModelInspectionReport truncated = ModelInspectionReport.CreateWithTotals(
                "obj", "mem.obj", StubRepairCapabilities(), displayed, "汇总", totals);
            Check(truncated.TotalIssueCount == 150 && truncated.ListedIssueCount == 101 &&
                  truncated.TruncatedIssueCount == 50 &&
                  truncated.GetTotalIssueCount("duplicate_vertex") == 150 &&
                  truncated.GetTotalIssueCount("no_such_code") == 0 &&
                  truncated.ActualCodeCounts["duplicate_vertex"] == 150,
                "S3-B2-RPT: 报告必须明确区分实际问题总数(150)、展示条数(101 含截断提示)与截断条数(50)");

            ModelInspectionReport legacy = ModelInspectionReport.Create(
                "obj", "mem.obj", StubRepairCapabilities(),
                new[] { new ModelInspectionIssue(ModelIssueSeverity.Info, "x1", "信息", "") });
            Check(legacy.TotalIssueCount == 1 && legacy.ListedIssueCount == 1 &&
                  legacy.TruncatedIssueCount == 0 && legacy.GetTotalIssueCount("x1") == 1,
                "S3-B2-RPT: 普通报告的真实总数应与展示条数一致且无截断");

            bool invalidTotalsRejected = Throws<ArgumentException>(() =>
                ModelInspectionReport.CreateWithTotals(
                    "obj", "mem.obj", StubRepairCapabilities(), displayed, "汇总",
                    new Dictionary<string, int>(StringComparer.Ordinal) { { "duplicate_vertex", 50 } }));
            Check(invalidTotalsRejected,
                "S3-B2-RPT: 实际问题总数小于展示条数时应拒绝构造报告，避免伪造计数");

            // 2) 真实检测器的大批量夹具：展示 100 条，但真实总数为 105
            ModelInspectionReport large = new ObjModelCodec().Inspect(RepairFixture("repair_large_unused.obj"));
            Check(large != null && large.InspectionSupported &&
                  CountIssuesWithCode(large, "unused_vertex") == 100 &&
                  large.GetTotalIssueCount("unused_vertex") == 105 &&
                  large.GetTotalIssueCount("unused_texcoord") == 105 &&
                  large.GetTotalIssueCount("unused_normal") == 105 &&
                  large.TruncatedIssueCount >= 15 &&
                  IssueMessageContains(large, "issue_limit_reached", "共 105 个"),
                "S3-B2-RPT: 真实检测器对大批量夹具展示 100 条但记录真实总数 105 与截断数量");

            // 3) 目标代码被截断隐藏：展示 0 条但真实总数 5 → 必须判目标问题未消除
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "rpt_hidden_target.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("rpt_hidden_target_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                ModelDocument expectedDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                ModelInspectionReport before = NewStubReport("before", "unused_vertex");
                ModelInspectionReport after = ModelInspectionReport.CreateWithTotals(
                    "obj", outputPath, StubRepairCapabilities(), null, "模拟截断报告",
                    new Dictionary<string, int>(StringComparer.Ordinal) { { "unused_vertex", 5 } });
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Succeeded(expectedDoc)
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? after
                    : before;
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OUT", new UTF8Encoding(false));
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                      result.FailureReason.Contains("目标问题未消除") &&
                      result.FailureReason.Contains("unused_vertex") &&
                      result.FailureReason.Contains("5 个") &&
                      result.FailureReason.Contains("真实总数") &&
                      result.CleanupSucceeded && !File.Exists(outputPath),
                    "S3-B2-RPT: 目标问题被展示截断隐藏（展示 0 条但真实总数 5）时必须判目标未消除，不得误判成功");
            }

            // 4) 同代码真实总数增加但展示条数相同（100 vs 100）→ 必须检出增加
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "rpt_hidden_increase.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("rpt_hidden_increase_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                ModelDocument expectedDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                var beforeIssues = new List<ModelInspectionIssue>();
                var afterIssues = new List<ModelInspectionIssue>();
                for (int i = 0; i < 100; i++)
                {
                    beforeIssues.Add(new ModelInspectionIssue(ModelIssueSeverity.Warning, "duplicate_vertex", "重复顶点 #" + i, "顶点 #" + i));
                    afterIssues.Add(new ModelInspectionIssue(ModelIssueSeverity.Warning, "duplicate_vertex", "重复顶点 #" + i, "顶点 #" + i));
                }

                beforeIssues.Add(new ModelInspectionIssue(ModelIssueSeverity.Warning, "issue_limit_reached", "共 150 个", ""));
                afterIssues.Add(new ModelInspectionIssue(ModelIssueSeverity.Warning, "issue_limit_reached", "共 160 个", ""));
                beforeIssues.Add(new ModelInspectionIssue(ModelIssueSeverity.Info, "unused_vertex", "未使用顶点 #3", "顶点 #3"));
                ModelInspectionReport before = ModelInspectionReport.CreateWithTotals(
                    "obj", "before", StubRepairCapabilities(), beforeIssues, "模拟修复前截断报告",
                    new Dictionary<string, int>(StringComparer.Ordinal) { { "duplicate_vertex", 150 }, { "unused_vertex", 1 } });
                ModelInspectionReport after = ModelInspectionReport.CreateWithTotals(
                    "obj", outputPath, StubRepairCapabilities(), afterIssues, "模拟修复后截断报告",
                    new Dictionary<string, int>(StringComparer.Ordinal) { { "duplicate_vertex", 160 } });
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Succeeded(expectedDoc)
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? after
                    : before;
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OUT", new UTF8Encoding(false));
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                      result.FailureReason.Contains("新增或增加的问题代码") &&
                      result.FailureReason.Contains("duplicate_vertex") &&
                      result.FailureReason.Contains("150") && result.FailureReason.Contains("160") &&
                      result.FailureReason.Contains("真实总数"),
                    "S3-B2-RPT: 展示条数相同（100 vs 100）但真实总数 150→160 增加时必须检出失败");
            }

            // 5) 白名单收紧：materials_without_mtllib 新增不再被无条件放行
            using (var env = new RepairTestEnv())
            {
                string sourcePath = env.CopySourceFixture("repair_unused_vertex.obj", "rpt_whitelist.obj");
                AssetItem item = env.Import(sourcePath);
                string outputPath = env.OutputPath("rpt_whitelist_out.obj");
                StubModelCodec stub = new StubModelCodec("obj", new[] { ".obj" }, StubRepairCapabilities());
                ModelDocument sourceDoc = NewStubRepairDocument(false);
                ModelDocument expectedDoc = ApplyRepairRule(new UnusedVertexRepairRule(), sourceDoc).Document;
                ModelInspectionReport before = ModelInspectionReport.Create("obj", "before", StubRepairCapabilities(), null, "干净报告");
                ModelInspectionReport after = ModelInspectionReport.Create(
                    "obj", outputPath, StubRepairCapabilities(),
                    new[] { new ModelInspectionIssue(ModelIssueSeverity.Info, "materials_without_mtllib", "含材质但未声明 mtllib", "") },
                    "模拟修复后新增提示");
                stub.ReadHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? ModelReadResult.Succeeded(expectedDoc)
                    : ModelReadResult.Succeeded(sourceDoc);
                stub.InspectHandler = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)
                    ? after
                    : before;
                stub.WriteHandler = (doc, outPath, options) =>
                {
                    File.WriteAllText(outPath, "STUB_OUT", new UTF8Encoding(false));
                    return ModelWriteResult.Succeeded(outPath, "模拟写入成功");
                };
                ConfigureStubCodec(env, stub);
                ModelRepairResult result = env.Service.Execute(item, outputPath);
                Check(!result.Success && result.Status == ModelRepairStatus.VerificationFailed &&
                      result.FailureReason.Contains("新增或增加的问题代码") &&
                      result.FailureReason.Contains("materials_without_mtllib") &&
                      result.CleanupSucceeded && !File.Exists(outputPath),
                    "S3-B2-RPT: 报告比较白名单已收紧，mtllib 规范化提示新增也不再被无条件放行");
            }

            // 6) Presenter 状态名称包含保真阻断
            Check(ModelRepairPresenter.StatusDisplayName(ModelRepairStatus.FidelityLoss).Contains("无法无损保留"),
                "S3-B2-RPT: 界面状态名称应明确区分“存在无法无损保留的数据”");
        }

        // ================================================================== 第四阶段 S3 审查整改第三批：重复选中幂等与测试去反射

        private static AssetItem CloneAssetItemWithNewSnapshot(AssetItem original)
        {
            AssetFileSnapshot old = original.FileSnapshot;
            var newSnapshot = new AssetFileSnapshot(
                original.FullPath,
                original.FileName,
                original.Extension,
                original.FileSize,
                old != null && old.HasLastWriteTime ? old.LastWriteTimeUtc.AddSeconds(1) : new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                old != null ? old.ContentSha256 : null);
            return new AssetItem(
                original.ModuleType,
                original.FileName,
                original.FullPath,
                original.Extension,
                original.FileSize,
                original.Status,
                original.Info,
                original.ImportedAt,
                original.Id,
                original.ErrorMessage,
                newSnapshot);
        }

        private static void TestS3Batch3RepeatedSelection()
        {
            // ---------- Presenter 幂等：同 Id + 同快照引用保留；同 Id 新快照重置 ----------
            using (var env = new RepairTestEnv())
            {
                string source = env.CopySourceFixture("repair_unused_vertex.obj", "p3_presenter.obj");
                AssetItem item = env.Import(source);
                CheckPresenterIdempotency(env, item);
            }

            // ---------- Flow 全流程状态转换 ----------
            using (var env = new RepairTestEnv())
            {
                string source = env.CopySourceFixture("repair_unused_vertex.obj", "flow3_repeat.obj");
                string otherSource = env.CopySourceFixture("repair_unused_normal.obj", "flow3_other.obj");
                AssetItem item = env.Import(source);
                AssetItem otherItem = env.Import(otherSource);
                var picker = new StubFileSavePicker();
                var flow = new ModelRepairFlow(env.Service, picker);
                ModelRepairPresenter p = flow.Presenter;
                string outputPath = env.OutputPath("flow3_repeat_out.obj");

                flow.SelectAsset(item);
                picker.Handler = _ => FilePickResult.Success(new[] { outputPath });
                Check(flow.ChooseOutputPath() == SavePathPickOutcome.Chosen, "S3-B3-F: 选择输出路径成功");
                ModelRepairPreview preview1 = flow.BuildPreview();
                Check(preview1 != null && preview1.CanExecute && p.HasPreview && p.CanExecute &&
                      p.OutputPath == outputPath,
                    "S3-B3-F: 首次预览就绪");

                // A1. 预览就绪后重复点击同一素材：不清除输出路径/预览/规则
                flow.SelectAsset(item);
                Check(p.HasPreview && p.CanExecute && p.Phase == ModelRepairPhase.PreviewReady &&
                      p.OutputPath == outputPath && p.SelectedRuleCount == 3,
                    "S3-B3-F: 预览就绪后重复选中同一素材应保留输出路径与有效预览");

                // A2. 修改规则后重复点击：保留修改后的规则选择与失效状态
                Check(flow.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, false) &&
                      p.Phase == ModelRepairPhase.PreviewInvalidated && p.SelectedRuleCount == 2,
                    "S3-B3-F: 取消规则后预览失效");
                flow.SelectAsset(item);
                Check(p.Phase == ModelRepairPhase.PreviewInvalidated &&
                      p.SelectedRuleCount == 2 &&
                      !p.IsRuleSelected(UnusedNormalRepairRule.RuleIdValue) &&
                      p.IsRuleSelected(UnusedVertexRepairRule.RuleIdValue) &&
                      p.IsRuleSelected(UnusedTexCoordRepairRule.RuleIdValue) &&
                      p.OutputPath == outputPath &&
                      !p.HasPreview && !p.CanExecute,
                    "S3-B3-F: 修改规则后重复选中同一素材应保留规则勾选、输出路径与失效状态");

                // 恢复规则、重新预览并执行成功
                Check(flow.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, true), "S3-B3-F: 恢复规则勾选");
                ModelRepairPreview preview2 = flow.BuildPreview();
                Check(preview2 != null && preview2.CanExecute && p.CanExecute,
                    "S3-B3-F: 恢复规则后可重新生成有效预览");
                Check(flow.BeginExecute(), "S3-B3-F: 可进入执行中状态");
                flow.SelectAsset(item);
                Check(flow.HasPendingExecution,
                    "S3-B3-F: 执行排队期间重复选中同一素材不得取消本次执行");
                ModelRepairResult successResult = flow.CompleteExecute();
                Check(successResult != null && successResult.Success &&
                      p.Phase == ModelRepairPhase.Succeeded && p.HasResult &&
                      ReferenceEquals(p.Result, successResult),
                    "S3-B3-F: 重复选中后执行仍按原任务成功完成");

                // A3. 执行成功后重复点击：保留已展示结果、输出路径与规则
                flow.SelectAsset(item);
                Check(p.Phase == ModelRepairPhase.Succeeded &&
                      p.HasResult && ReferenceEquals(p.Result, successResult) &&
                      p.OutputPath == outputPath && p.SelectedRuleCount == 3 &&
                      !p.CanExecute,
                    "S3-B3-F: 执行成功后重复选中同一素材应保留执行结果、输出路径与规则");

                // A4. 执行失败后重复点击：保留失败结果与输出路径
                flow.SelectAsset(otherItem);
                string otherOut = env.OutputPath("flow3_other_out.obj");
                picker.Handler = _ => FilePickResult.Success(new[] { otherOut });
                flow.ChooseOutputPath();
                ModelRepairPreview otherPreview = flow.BuildPreview();
                Check(otherPreview != null && otherPreview.CanExecute, "S3-B3-F: 切换素材后可生成预览");
                File.WriteAllText(otherOut, "EXISTING_CONTENT", new UTF8Encoding(false));
                Check(flow.BeginExecute(), "S3-B3-F: 冲突输出场景进入执行中状态");
                ModelRepairResult failedResult = flow.CompleteExecute();
                Check(failedResult != null && !failedResult.Success &&
                      p.Phase == ModelRepairPhase.Failed && p.HasResult &&
                      ReferenceEquals(p.Result, failedResult),
                    "S3-B3-F: 冲突输出场景执行失败并展示失败结果");
                flow.SelectAsset(otherItem);
                Check(p.Phase == ModelRepairPhase.Failed && p.HasResult &&
                      ReferenceEquals(p.Result, failedResult) &&
                      p.OutputPath == otherOut && p.SelectedRuleCount == 3,
                    "S3-B3-F: 执行失败后重复选中同一素材应保留失败结果与输出路径");

                // B1. 切换到不同素材：清理旧预览/结果/输出路径，规则恢复默认
                flow.SelectAsset(item);
                picker.Handler = _ => FilePickResult.Success(new[] { outputPath + ".diff.obj" });
                flow.ChooseOutputPath();
                flow.BuildPreview();
                flow.SelectAsset(otherItem);
                Check(!p.HasResult && !p.HasPreview && !p.CanExecute &&
                      p.OutputPath.Length == 0 && p.Phase == ModelRepairPhase.Idle &&
                      p.SelectedRuleCount == 3 &&
                      string.Equals(p.AssetId, otherItem.Id, StringComparison.Ordinal),
                    "S3-B3-F: 切换到不同素材必须清理旧预览/结果/输出路径并恢复默认规则");

                // B2. 同一 ID 但 FileSnapshot 引用变化：视为素材状态变化，旧预览/结果清除
                string snapOut = env.OutputPath("flow3_snap_out.obj");
                flow.SelectAsset(item);
                picker.Handler = _ => FilePickResult.Success(new[] { snapOut });
                flow.ChooseOutputPath();
                ModelRepairPreview snapPreview = flow.BuildPreview();
                flow.SetRuleSelected(UnusedTexCoordRepairRule.RuleIdValue, false);
                flow.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, false);
                Check(snapPreview != null && snapPreview.CanExecute && p.OutputPath == snapOut &&
                      p.SelectedRuleCount == 1,
                    "S3-B3-F: 新快照场景前准备（有效状态与自定义规则）");
                AssetItem sameIdNewSnapshot = CloneAssetItemWithNewSnapshot(item);
                flow.SelectAsset(sameIdNewSnapshot);
                Check(!p.HasPreview && !p.HasResult && !p.CanExecute &&
                      p.OutputPath.Length == 0 && p.Phase == ModelRepairPhase.Idle &&
                      p.SelectedRuleCount == 3 &&
                      p.IsRuleSelected(UnusedTexCoordRepairRule.RuleIdValue) &&
                      p.IsRuleSelected(UnusedNormalRepairRule.RuleIdValue) &&
                      string.Equals(p.AssetId, item.Id, StringComparison.Ordinal),
                    "S3-B3-F: 同一 ID 但 FileSnapshot 引用变化必须视为状态变化：清除旧预览/结果/路径并恢复默认规则");
                p.SetPreview(snapPreview, AllObjRepairRuleIds);
                Check(!p.HasPreview && !p.CanExecute &&
                      p.Phase == ModelRepairPhase.PreviewInvalidated &&
                      p.StatusText == "预览生成失败",
                    "S3-B3-F: 新快照后尝试绑定旧预览必须被拒绝（ID+快照双重绑定）");

                // B5. 清空选中：所有状态清理
                flow.SelectAsset(item);
                picker.Handler = _ => FilePickResult.Success(new[] { env.OutputPath("flow3_clear_out.obj") });
                flow.ChooseOutputPath();
                flow.BuildPreview();
                flow.SelectAsset(null);
                Check(p.Phase == ModelRepairPhase.NoSelection && !p.HasSelection &&
                      !p.HasPreview && !p.HasResult && p.OutputPath.Length == 0 &&
                      p.SelectedRuleCount == 3,
                    "S3-B3-F: 清空选中（清空列表/删除当前）清理全部修复状态");
            }
        }

        private static void CheckPresenterIdempotency(RepairTestEnv env, AssetItem item)
        {
            var presenter = new ModelRepairPresenter();
            presenter.SetSelection(item);
            string outputPath = env.OutputPath("p3_presenter_out.obj");
            ModelRepairPreview preview = env.Service.BuildPreview(item, outputPath, AllObjRepairRuleIds);
            presenter.SetOutputPath(outputPath);
            presenter.SetPreview(preview, AllObjRepairRuleIds);
            Check(presenter.CanExecute && presenter.HasPreview && presenter.OutputPath == outputPath,
                "S3-B3-P: Presenter 准备有效预览");

            // 同素材（相同 Id 与 FileSnapshot 引用）重复 SetSelection 不得重置任何状态
            presenter.SetSelection(item);
            Check(presenter.HasPreview && presenter.CanExecute && presenter.OutputPath == outputPath &&
                  presenter.Phase == ModelRepairPhase.PreviewReady && presenter.SelectedRuleCount == 3,
                "S3-B3-P: 同 Id 同快照重复 SetSelection 保留输出路径、有效预览与规则选择");

            presenter.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, false);
            string invalidatedHint = presenter.HintText;
            presenter.SetSelection(item);
            Check(presenter.Phase == ModelRepairPhase.PreviewInvalidated &&
                  presenter.OutputPath == outputPath &&
                  presenter.SelectedRuleCount == 2 &&
                  !presenter.IsRuleSelected(UnusedNormalRepairRule.RuleIdValue) &&
                  presenter.HintText == invalidatedHint,
                "S3-B3-P: 修改规则后重复 SetSelection 保留规则选择、输出路径与失效提示");

            // 同 Id 新快照引用 → 必须重置
            AssetItem newSnapshotItem = CloneAssetItemWithNewSnapshot(item);
            presenter.SetSelection(newSnapshotItem);
            Check(presenter.Phase == ModelRepairPhase.Idle && !presenter.HasPreview &&
                  presenter.OutputPath.Length == 0 && presenter.SelectedRuleCount == 3 &&
                  presenter.IsRuleSelected(UnusedNormalRepairRule.RuleIdValue),
                "S3-B3-P: 同 Id 但 FileSnapshot 引用变化必须重置输出路径/预览/规则为默认状态");

            // 不同素材（不同 Id）→ 重置
            string otherSource = env.CopySourceFixture("repair_unused_texcoord.obj", "p3_presenter_other.obj");
            AssetItem other = env.Import(otherSource);
            presenter.SetOutputPath(outputPath);
            presenter.SetPreview(preview, AllObjRepairRuleIds);
            presenter.SetRuleSelected(UnusedVertexRepairRule.RuleIdValue, false);
            presenter.SetSelection(other);
            Check(presenter.Phase == ModelRepairPhase.Idle && !presenter.HasPreview &&
                  presenter.OutputPath.Length == 0 && presenter.SelectedRuleCount == 3 &&
                  string.Equals(presenter.AssetId, other.Id, StringComparison.Ordinal),
                "S3-B3-P: 切换不同素材重置输出路径/预览/规则并绑定新素材 ID");

            presenter.SetSelection(null);
            Check(presenter.Phase == ModelRepairPhase.NoSelection && !presenter.HasSelection &&
                  presenter.SelectedRuleCount == 3,
                "S3-B3-P: SetSelection(null) 清理选中状态");
        }

        private static void TestS3Batch3RepeatedSelectionController()
        {
            VisualTreeAsset template = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>("Assets/UI/UXML/Modules/ModelPage.uxml");
            Check(template != null, "S3-B3-C: 模型页 UXML 模板可加载");
            if (template == null)
            {
                return;
            }

            using (var env = new RepairTestEnv())
            {
                var inspection = new ModelInspectionService(env.Logging, env.Gate, env.Recheck, env.CodecRegistry);
                var savePicker = new StubFileSavePicker();
                ModelPageController controller = null;
                try
                {
                    controller = new ModelPageController(
                        template,
                        env.Logging,
                        env.ImportService,
                        env.Gate,
                        inspection,
                        env.Service,
                        savePicker,
                        env.Recheck);
                    controller.Initialize();
                    VisualElement root = controller.Root;
                    Button choose = root.Q<Button>("btn-repair-choose-output");
                    Button previewButton = root.Q<Button>("btn-repair-preview");
                    Button executeButton = root.Q<Button>("btn-repair-execute");
                    Toggle vertexToggle = root.Q<Toggle>("repair-rule-vertices");
                    Toggle normalToggle = root.Q<Toggle>("repair-rule-normals");
                    Label statusLabel = root.Q<Label>("repair-status");
                    Label outputLabel = root.Q<Label>("repair-output-path");
                    Label totalLabel = root.Q<Label>("repair-preview-total");

                    string source = env.CopySourceFixture("repair_unused_vertex.obj", "ctrl3_repeat.obj");
                    AssetItem item = env.Import(source);
                    Check(controller.TrySelectAsset(item.Id), "S3-B3-C: 按 ID 选中导入的素材成功");
                    string outputPath = env.OutputPath("ctrl3_repeat_out.obj");
                    savePicker.Handler = _ => FilePickResult.Success(new[] { outputPath });
                    Check(controller.SimulateRepairButtonForTesting("choose") && outputLabel.text.Contains("ctrl3_repeat_out.obj") &&
                          savePicker.CallCount == 1,
                        "S3-B3-C: 点击选择路径后显示输出路径");
                    Check(controller.SimulateRepairButtonForTesting("preview") &&
                          statusLabel.text == "预览就绪：可执行修复" &&
                          executeButton.enabledSelf && totalLabel.text.Contains("3"),
                        "S3-B3-C: 点击生成预览后进入可执行状态");

                    // 预览完成后重复点击同一素材 → 保持可执行
                    string readyTotal = totalLabel.text;
                    Check(controller.TrySelectAsset(item.Id) &&
                          statusLabel.text == "预览就绪：可执行修复" &&
                          executeButton.enabledSelf &&
                          totalLabel.text == readyTotal &&
                          outputLabel.text.Contains("ctrl3_repeat_out.obj"),
                        "S3-B3-C: 预览完成后重复点击同一素材保持有效预览/输出路径/执行按钮可用");

                    // 修改规则后重复点击 → 保持修改后的规则与失效状态
                    Check(controller.SimulateRepairRuleToggleForTesting(UnusedNormalRepairRule.RuleIdValue, false),
                        "S3-B3-C: 切换规则状态应使规则变化");
                    Check(statusLabel.text == "预览已失效" && !executeButton.enabledSelf && !normalToggle.value,
                        "S3-B3-C: 取消规则后旧预览失效且执行不可用");
                    controller.TrySelectAsset(item.Id);
                    Check(statusLabel.text == "预览已失效" && !executeButton.enabledSelf &&
                          !normalToggle.value && vertexToggle.value &&
                          outputLabel.text.Contains("ctrl3_repeat_out.obj"),
                        "S3-B3-C: 修改规则后重复点击同一素材保留规则勾选、失效状态与输出路径");

                    // 恢复规则并重新预览，再验证重复点击仍保持预览
                    Check(controller.SimulateRepairRuleToggleForTesting(UnusedNormalRepairRule.RuleIdValue, true) &&
                          normalToggle.value,
                        "S3-B3-C: 重新勾选规则恢复");
                    Check(controller.SimulateRepairButtonForTesting("preview") &&
                          statusLabel.text == "预览就绪：可执行修复" &&
                          executeButton.enabledSelf,
                        "S3-B3-C: 恢复规则后重新生成预览成功");
                    controller.TrySelectAsset(item.Id);
                    Check(statusLabel.text == "预览就绪：可执行修复" && executeButton.enabledSelf,
                        "S3-B3-C: 再次重复点击同一素材仍保持有效预览");

                    // 源文件被外部修改后重复点击：仍执行文件复检并使旧预览失效
                    File.AppendAllText(source, "v 7 7 7\n", new UTF8Encoding(false));
                    controller.TrySelectAsset(item.Id);
                    Check(statusLabel.text == "预览已失效" && !executeButton.enabledSelf &&
                          !File.Exists(outputPath),
                        "S3-B3-C: 重复点击时源文件被外部修改，文件复检仍生效并使旧预览失效");
                    controller.SimulateRepairButtonForTesting("execute");
                    Check(!File.Exists(outputPath),
                        "S3-B3-C: 旧预览失效后点击执行不会生成输出文件（不得跳过文件安全检查）");

                    // 切换到其他素材再切回：不得保留旧素材状态/输出路径
                    string otherSource = env.CopySourceFixture("repair_unused_normal.obj", "ctrl3_other.obj");
                    AssetItem otherItem = env.Import(otherSource);
                    Check(controller.TrySelectAsset(otherItem.Id) &&
                          statusLabel.text == "尚未生成预览" &&
                          outputLabel.text == "尚未选择输出路径" &&
                          !executeButton.enabledSelf,
                        "S3-B3-C: 切换到其他素材清理旧素材输出路径/预览/失效提示");

                    // 删除当前素材 & 清空列表：状态清理（使用未被修改的新素材）
                    string deleteSource = env.CopySourceFixture("repair_unused_vertex.obj", "ctrl3_delete.obj");
                    AssetItem deleteItem = env.Import(deleteSource);
                    Check(controller.TrySelectAsset(deleteItem.Id), "S3-B3-C: 选中新素材用于删除场景成功");
                    savePicker.Handler = _ => FilePickResult.Success(new[] { env.OutputPath("ctrl3_del_out.obj") });
                    controller.SimulateRepairButtonForTesting("choose");
                    controller.SimulateRepairButtonForTesting("preview");
                    Check(statusLabel.text == "预览就绪：可执行修复", "S3-B3-C: 删除前预览就绪");
                    env.ImportService.Remove(ModuleType.Model3D, deleteItem.Id);
                    Check(statusLabel.text == "未选择模型" &&
                          outputLabel.text == "尚未选择输出路径" &&
                          root.Q<Label>("repair-result-status").text == "尚未执行修复" &&
                          !executeButton.enabledSelf,
                        "S3-B3-C: 删除当前素材后清理关联修复状态且不可继续执行旧预览");

                    Check(controller.TrySelectAsset(otherItem.Id), "S3-B3-C: 删除后选择另一素材成功");
                    savePicker.Handler = _ => FilePickResult.Success(new[] { env.OutputPath("ctrl3_clear_out.obj") });
                    controller.SimulateRepairButtonForTesting("choose");
                    controller.SimulateRepairButtonForTesting("preview");
                    env.ImportService.Clear(ModuleType.Model3D);
                    Check(statusLabel.text == "未选择模型" &&
                          outputLabel.text == "尚未选择输出路径" &&
                          root.Q<Label>("repair-result-status").text == "尚未执行修复" &&
                          !executeButton.enabledSelf &&
                          !normalToggle.enabledSelf,
                        "S3-B3-C: 清空列表后清理全部选中/预览/输出路径/规则操作状态");

                    // 同一路径重新导入：按新素材身份处理，不保留旧预览/路径
                    AssetImportResult reimported = env.ImportService.ImportPath(ModuleType.Model3D, source);
                    Check(reimported != null && reimported.Success && reimported.Item != null &&
                          controller.TrySelectAsset(reimported.Item.Id) &&
                          statusLabel.text == "尚未生成预览" &&
                          outputLabel.text == "尚未选择输出路径" &&
                          !executeButton.enabledSelf &&
                          totalLabel.text == "—",
                        "S3-B3-C: 同一路径重新导入按新素材身份处理，无旧预览/输出路径残留");
                }
                finally
                {
                    if (controller != null)
                    {
                        controller.Dispose();
                    }
                }
            }
        }

        // ------------------------------------------------------------------ 第四阶段 S3 整改第四批：解析诊断与几何索引防御

        private static string WriteBatch4Text(string dir, string name, string content)
        {
            string path = Path.Combine(dir, name);
            File.WriteAllText(path, content, new UTF8Encoding(false));
            return path;
        }

        private static string WriteBatch4Bytes(string dir, string name, byte[] content)
        {
            string path = Path.Combine(dir, name);
            File.WriteAllBytes(path, content);
            return path;
        }

        private static byte[] ConcatBatch4Bytes(params byte[][] parts)
        {
            int total = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                total += parts[i].Length;
            }

            byte[] result = new byte[total];
            int offset = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                Buffer.BlockCopy(parts[i], 0, result, offset, parts[i].Length);
                offset += parts[i].Length;
            }

            return result;
        }

        private static string BuildBatch4EmptyGroupObj(int warningCount, string suffix = null)
        {
            var builder = new StringBuilder();
            builder.Append("v 0 0 0\nv 1 0 0\nv 0 1 0\nvt 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1\nf 1/1/1 2/2/1 3/3/1\n");
            for (int i = 0; i < warningCount; i++)
            {
                builder.Append("g\n");
            }

            if (suffix != null)
            {
                builder.Append(suffix);
            }

            return builder.ToString();
        }

        private static void TestS3Batch4ParserDiagnostics()
        {
            var codec = new ObjModelCodec();
            string tempDir = Path.Combine(Path.GetTempPath(), "asset-repair-batch4-diag-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // ---------- 无警告（归档夹具） ----------
                ModelReadResult normal = codec.Read(ObjFixture("obj_polygon.obj"));
                Check(normal.Success && normal.Report != null && normal.Report.WarningCount == 0 &&
                      normal.Report.ActualWarningCount == 0 && normal.Report.DisplayedWarningCount == 0 &&
                      normal.Report.TruncatedWarningCount == 0 && normal.Report.TruncatedIssueCount == 0 &&
                      normal.Document.Warnings.Count == 0,
                    "S3-B4-DIAG: 正常 OBJ 应无警告，实际/展示/截断警告计数均为 0");

                // ---------- 少量警告 ----------
                string smallPath = WriteBatch4Text(tempDir, "small_warnings.obj", BuildBatch4EmptyGroupObj(2));
                ModelReadResult small = codec.Read(smallPath);
                Check(small.Success && small.Report != null && small.Report.WarningCount == 2 &&
                      small.Report.ActualWarningCount == 2 && small.Report.DisplayedWarningCount == 2 &&
                      small.Report.TruncatedWarningCount == 0 && small.Report.TruncatedIssueCount == 0 &&
                      small.Report.GetTotalIssueCount("empty_directive_argument") == 2 &&
                      CountIssuesWithCode(small.Report, "issue_limit_reached") == 0 &&
                      small.Document.Warnings.Count == 2,
                    "S3-B4-DIAG: 少量解析警告应全部展示且实际/展示计数一致、无截断标记");

                // ---------- 刚好达到上限 ----------
                string limitPath = WriteBatch4Text(tempDir, "at_limit.obj", BuildBatch4EmptyGroupObj(ObjModelCodec.MaxParseWarnings));
                ModelReadResult atLimit = codec.Read(limitPath);
                Check(atLimit.Success && atLimit.Report != null &&
                      atLimit.Report.WarningCount == ObjModelCodec.MaxParseWarnings &&
                      atLimit.Report.ActualWarningCount == ObjModelCodec.MaxParseWarnings &&
                      atLimit.Report.DisplayedWarningCount == ObjModelCodec.MaxParseWarnings &&
                      atLimit.Report.TruncatedWarningCount == 0 && atLimit.Report.TruncatedIssueCount == 0 &&
                      atLimit.Report.ListedIssueCount == ObjModelCodec.MaxParseWarnings &&
                      atLimit.Report.TotalIssueCount == ObjModelCodec.MaxParseWarnings &&
                      CountIssuesWithCode(atLimit.Report, "issue_limit_reached") == 0 &&
                      atLimit.Document.Warnings.Count == ObjModelCodec.MaxParseWarnings,
                    "S3-B4-DIAG: 警告数刚好达到上限时应全部展示且不产生截断提示");

                // ---------- 超过上限：实际 150、展示 100、截断 50 ----------
                string overPath = WriteBatch4Text(tempDir, "over_limit.obj", BuildBatch4EmptyGroupObj(ObjModelCodec.MaxParseWarnings + 50));
                ModelReadResult over = codec.Read(overPath);
                Check(over.Success && over.Report != null &&
                      over.Report.WarningCount == ObjModelCodec.MaxParseWarnings + 1 &&
                      over.Report.ActualWarningCount == 150 && over.Report.DisplayedWarningCount == 100 &&
                      over.Report.TruncatedWarningCount == 50 && over.Report.TruncatedIssueCount == 50 &&
                      over.Report.ListedIssueCount == 101 && over.Report.TotalIssueCount == 150 &&
                      over.Report.GetTotalIssueCount("empty_directive_argument") == 150 &&
                      CountIssuesWithCode(over.Report, "issue_limit_reached") == 1 &&
                      HasIssue(over.Report, "issue_limit_reached", ModelIssueSeverity.Warning, "line 109") &&
                      IssueMessageContains(over.Report, "issue_limit_reached", "共 150 个") &&
                      IssueMessageContains(over.Report, "issue_limit_reached", "另有 50 个") &&
                      over.Report.Summary.Contains("150（列出 100，截断 50）") &&
                      over.Document.Warnings.Count == ObjModelCodec.MaxParseWarnings &&
                      ContainsIssueCode(over.Report, "empty_directive_argument"),
                    "S3-B4-DIAG: 超过上限时应区分实际 150/展示 100/截断 50，列出截断提示并限制文档警告列表长度");

                ModelInspectionReport overInspect = codec.Inspect(overPath);
                Check(overInspect != null && overInspect.InspectionSupported && overInspect.ErrorCount == 0 &&
                      overInspect.WarningCount == ObjModelCodec.MaxParseWarnings + 1 &&
                      overInspect.ActualWarningCount == 150 && overInspect.DisplayedWarningCount == 100 &&
                      overInspect.TruncatedWarningCount == 50 && overInspect.TotalIssueCount == 150 &&
                      overInspect.TruncatedIssueCount == 50 &&
                      CountIssuesWithCode(overInspect, "issue_limit_reached") == 1 &&
                      overInspect.GetTotalIssueCount("empty_directive_argument") == 150,
                    "S3-B4-DIAG: Inspect 合并解析阶段警告后仍须保留实际 150/展示 100/截断 50 与截断提示");

                // ---------- 101 条（刚超上限 1 条）定位首个未展示位置 ----------
                string justOverPath = WriteBatch4Text(tempDir, "just_over.obj", BuildBatch4EmptyGroupObj(ObjModelCodec.MaxParseWarnings + 1));
                ModelReadResult justOver = codec.Read(justOverPath);
                Check(justOver.Success && justOver.Report != null &&
                      justOver.Report.ActualWarningCount == 101 && justOver.Report.DisplayedWarningCount == 100 &&
                      justOver.Report.TruncatedWarningCount == 1 && justOver.Report.TruncatedIssueCount == 1 &&
                      HasIssue(justOver.Report, "issue_limit_reached", ModelIssueSeverity.Warning, "line 109") &&
                      IssueMessageContains(justOver.Report, "issue_limit_reached", "另有 1 个"),
                    "S3-B4-DIAG: 刚超过上限 1 条时截断数为 1 并指向首个未展示警告位置");

                // ---------- 大量重复警告：内存/时间有界 ----------
                int manyWarnings = 50000;
                string manyPath = WriteBatch4Text(tempDir, "many_warnings.obj", BuildBatch4EmptyGroupObj(manyWarnings));
                DateTime manyStart = DateTime.UtcNow;
                ModelReadResult many = codec.Read(manyPath);
                double manyMs = (DateTime.UtcNow - manyStart).TotalMilliseconds;
                Check(many.Success && many.Report != null &&
                      many.Report.ActualWarningCount == manyWarnings &&
                      many.Report.DisplayedWarningCount == ObjModelCodec.MaxParseWarnings &&
                      many.Report.TruncatedWarningCount == manyWarnings - ObjModelCodec.MaxParseWarnings &&
                      many.Document.Warnings.Count == ObjModelCodec.MaxParseWarnings &&
                      many.Report.ListedIssueCount == ObjModelCodec.MaxParseWarnings + 1 &&
                      manyMs < 10000d,
                    $"S3-B4-DIAG: 大量重复警告应仅保留上限内警告对象，实际/截断计数准确且耗时可控（{manyMs:F0} ms）");

                // ---------- 大量重复未知指令：按指令聚合仍为 1 条警告 ----------
                var repeated = new StringBuilder();
                repeated.Append("v 0 0 0\nv 1 0 0\nv 0 1 0\nvt 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1\nf 1/1/1 2/2/1 3/3/1\n");
                for (int i = 0; i < 5000; i++)
                {
                    repeated.Append("same_unknown 1\n");
                }

                string repeatedPath = WriteBatch4Text(tempDir, "repeated_unknown.obj", repeated.ToString());
                ModelReadResult repeatedRead = codec.Read(repeatedPath);
                Check(repeatedRead.Success && repeatedRead.Report != null &&
                      repeatedRead.Report.ActualWarningCount == 1 && repeatedRead.Report.DisplayedWarningCount == 1 &&
                      repeatedRead.Report.TruncatedWarningCount == 0 &&
                      HasIssue(repeatedRead.Report, "unsupported_directive", ModelIssueSeverity.Warning, "line 9") &&
                      IssueMessageContains(repeatedRead.Report, "unsupported_directive", "共 5000 行"),
                    "S3-B4-DIAG: 大量重复未知指令按指令聚合为 1 条警告并保留出现次数与首次行号");

                // ---------- 警告上限不掩盖真正的解析失败 ----------
                var masked = new StringBuilder();
                for (int i = 0; i < 150; i++)
                {
                    masked.Append("g\n");
                }

                masked.Append("v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 99\n");
                string maskedPath = WriteBatch4Text(tempDir, "warnings_then_invalid_index.obj", masked.ToString());
                ModelReadResult maskedRead = codec.Read(maskedPath);
                Check(!maskedRead.Success && maskedRead.ErrorCode == ModelErrorCode.InvalidFormat &&
                      maskedRead.Report != null && maskedRead.Report.InspectionSupported == false &&
                      maskedRead.Report.Issues.Count == 1 &&
                      maskedRead.Report.Issues[0].Code == "invalid_index" &&
                      maskedRead.Report.Issues[0].Location == "line 154",
                    "S3-B4-DIAG: 超过警告上限后遇到非法索引仍必须返回明确解析失败（invalid_index 与行号）");

                // ---------- UTF-8 非法字节：文件中间，带行号与字节偏移 ----------
                string midPrefix = "v 0 0 0\nv 1 0 0\n";
                int midOffset = Encoding.UTF8.GetByteCount(midPrefix);
                string midPath = WriteBatch4Bytes(
                    tempDir,
                    "invalid_utf8_mid.obj",
                    ConcatBatch4Bytes(
                        Encoding.UTF8.GetBytes(midPrefix),
                        new byte[] { 0xFF },
                        Encoding.UTF8.GetBytes("\nv 0 1 0\nf 1 2 3\n")));
                ModelReadResult midRead = codec.Read(midPath);
                Check(!midRead.Success && midRead.ErrorCode == ModelErrorCode.InvalidFormat &&
                      midRead.Report != null && midRead.Report.ErrorCode == ModelErrorCode.InvalidFormat &&
                      midRead.Report.Issues.Count == 1 &&
                      midRead.Report.Issues[0].Severity == ModelIssueSeverity.Error &&
                      midRead.Report.Issues[0].Code == "invalid_encoding" &&
                      midRead.Report.Issues[0].Location == $"line 3, byte {midOffset}" &&
                      midRead.Message.Contains("第 3 行") && midRead.Message.Contains("0 基字节偏移 " + midOffset),
                    $"S3-B4-DIAG: 文件中间非法 UTF-8 应报告准确行号与 0 基字节偏移（line 3, byte {midOffset}）");

                // ---------- 文件末尾非法字节：行号与偏移 ----------
                string eofPrefix = "v 0 0 0\nv 1 0 0\nv 0 1 0";
                int eofOffset = Encoding.UTF8.GetByteCount(eofPrefix);
                string eofPath = WriteBatch4Bytes(
                    tempDir,
                    "invalid_utf8_eof.obj",
                    ConcatBatch4Bytes(Encoding.UTF8.GetBytes(eofPrefix), new byte[] { 0x80 }));
                ModelReadResult eofRead = codec.Read(eofPath);
                Check(!eofRead.Success && eofRead.ErrorCode == ModelErrorCode.InvalidFormat &&
                      eofRead.Report != null && eofRead.Report.Issues.Count == 1 &&
                      eofRead.Report.Issues[0].Code == "invalid_encoding" &&
                      eofRead.Report.Issues[0].Location == $"line 3, byte {eofOffset}" &&
                      eofRead.Message.Contains("第 3 行") && eofRead.Message.Contains("0 基字节偏移 " + eofOffset),
                    $"S3-B4-DIAG: 文件末尾孤立续字节应报告准确行号与字节偏移（line 3, byte {eofOffset}）");

                // ---------- 文件末尾不完整多字节序列 ----------
                string truncPrefix = "v 0 0 0\nv 1 0 0\nv 0 1 0\n";
                int truncOffset = Encoding.UTF8.GetByteCount(truncPrefix);
                string truncPath = WriteBatch4Bytes(
                    tempDir,
                    "invalid_utf8_truncated.obj",
                    ConcatBatch4Bytes(Encoding.UTF8.GetBytes(truncPrefix), new byte[] { 0xE4, 0xB8 }));
                ModelReadResult truncRead = codec.Read(truncPath);
                Check(!truncRead.Success && truncRead.ErrorCode == ModelErrorCode.InvalidFormat &&
                      truncRead.Report != null && truncRead.Report.Issues[0].Code == "invalid_encoding" &&
                      truncRead.Report.Issues[0].Location == $"line 4, byte {truncOffset}" &&
                      truncRead.Message.Contains("不完整"),
                    $"S3-B4-DIAG: 文件末尾不完整 UTF-8 多字节序列应报告不完整及起始行号/偏移（line 4, byte {truncOffset}）");

                // ---------- 过长编码（overlong）与 UTF-16 BOM 非法 ----------
                string overlongPrefix = "v 0 0 0\n";
                int overlongOffset = Encoding.UTF8.GetByteCount(overlongPrefix);
                string overlongPath = WriteBatch4Bytes(
                    tempDir,
                    "invalid_utf8_overlong.obj",
                    ConcatBatch4Bytes(Encoding.UTF8.GetBytes(overlongPrefix), new byte[] { 0xC0, 0xAF }));
                ModelReadResult overlongRead = codec.Read(overlongPath);
                Check(!overlongRead.Success && overlongRead.ErrorCode == ModelErrorCode.InvalidFormat &&
                      overlongRead.Report.Issues[0].Code == "invalid_encoding" &&
                      overlongRead.Report.Issues[0].Location == $"line 2, byte {overlongOffset}" &&
                      overlongRead.Message.Contains("过长编码"),
                    "S3-B4-DIAG: overlong UTF-8 序列应被拒绝并定位到序列起始字节");

                // ---------- BOM + CRLF / LF 均合法 ----------
                string bomText = "o 中文\r\nv 0 0 0\r\nv 1 0 0\r\nv 0 1 0\r\nf 1 2 3\r\n";
                string bomPath = WriteBatch4Bytes(
                    tempDir,
                    "bom_crlf.obj",
                    ConcatBatch4Bytes(new byte[] { 0xEF, 0xBB, 0xBF }, Encoding.UTF8.GetBytes(bomText)));
                ModelReadResult bomRead = codec.Read(bomPath);
                Check(bomRead.Success && bomRead.Document != null &&
                      bomRead.Document.Meshes.Count == 1 && bomRead.Document.Meshes[0].Positions.Count == 3 &&
                      bomRead.Document.Hierarchy.Count == 1 && bomRead.Document.Hierarchy[0].Name == "中文" &&
                      bomRead.Report.ActualWarningCount == 0,
                    "S3-B4-DIAG: UTF-8 BOM 与 CRLF 换行应正常解析且中文对象名无损");

                string lfPath = WriteBatch4Bytes(
                    tempDir,
                    "lf.obj",
                    Encoding.UTF8.GetBytes("v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n"));
                ModelReadResult lfRead = codec.Read(lfPath);
                Check(lfRead.Success && lfRead.Document != null && lfRead.Document.Meshes[0].Faces.Count == 1 &&
                      lfRead.Report.ActualWarningCount == 0,
                    "S3-B4-DIAG: LF 换行 OBJ 应正常解析");

                // ---------- 大量警告之后出现非法编码：编码失败不能被警告上限掩盖 ----------
                var invalidAfterWarnings = new StringBuilder();
                for (int i = 0; i < 200; i++)
                {
                    invalidAfterWarnings.Append("g\n");
                }

                string warningPrefixText = invalidAfterWarnings.ToString();
                int invalidAfterOffset = Encoding.UTF8.GetByteCount(warningPrefixText);
                string invalidAfterPath = WriteBatch4Bytes(
                    tempDir,
                    "warnings_then_invalid_utf8.obj",
                    ConcatBatch4Bytes(Encoding.UTF8.GetBytes(warningPrefixText), new byte[] { 0xFF }));
                ModelReadResult invalidAfterRead = codec.Read(invalidAfterPath);
                Check(!invalidAfterRead.Success && invalidAfterRead.ErrorCode == ModelErrorCode.InvalidFormat &&
                      invalidAfterRead.Report != null &&
                      invalidAfterRead.Report.Issues[0].Code == "invalid_encoding" &&
                      invalidAfterRead.Report.Issues[0].Location == $"line 201, byte {invalidAfterOffset}",
                    "S3-B4-DIAG: 即使前面存在大量警告，非法 UTF-8 仍应返回 InvalidFormat（不被警告上限掩盖）");
            }
            finally
            {
                try
                {
                    Directory.Delete(tempDir, true);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[ReaderSelfTest] S3-B4 诊断临时目录清理失败：" + ex.Message);
                }
            }
        }

        private static ModelDocument NewBatch4GeometryDocument()
        {
            var codec = new ObjModelCodec();
            return new ModelDocument("obj", codec.Capabilities, "memory://batch4.obj");
        }

        private static ModelMesh NewBatch4TriangleMesh(bool includeAttributes)
        {
            var mesh = new ModelMesh { Name = "tri" };
            mesh.Positions.Add(new ModelVector3(0f, 0f, 0f));
            mesh.Positions.Add(new ModelVector3(1f, 0f, 0f));
            mesh.Positions.Add(new ModelVector3(0f, 1f, 0f));
            if (includeAttributes)
            {
                mesh.TexCoords.Add(new ModelVector2(0f, 0f));
                mesh.TexCoords.Add(new ModelVector2(1f, 0f));
                mesh.TexCoords.Add(new ModelVector2(0f, 1f));
                mesh.Normals.Add(new ModelVector3(0f, 0f, 1f));
                mesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1, 2 }, new[] { 0, 0, 0 }, -1));
            }
            else
            {
                mesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, -1));
            }

            return mesh;
        }

        private static ModelInspectionReport InspectBatch4Document(ModelDocument document)
        {
            var codec = new ObjModelCodec();
            ModelInspectionReport parseReport = ModelInspectionReport.Create(
                "obj", "memory://batch4.obj", codec.Capabilities, null, "模拟解析阶段报告");
            return ObjSemanticInspector.BuildReport(document, parseReport);
        }

        private static void TestS3Batch4GeometryIndexDefense()
        {
            // ---------- 正常三角形：合法数据检测结果保持 ----------
            ModelDocument cleanDoc = NewBatch4GeometryDocument();
            ModelMesh cleanMesh = NewBatch4TriangleMesh(true);
            cleanDoc.Meshes.Add(cleanMesh);
            Check(ObjSemanticInspector.ClassifyArea(cleanMesh.Positions, new[] { 0, 1, 2 }) ==
                  ObjSemanticInspector.GeometryAreaClassification.NonZeroArea,
                "S3-B4-GEO: 合法三角形面积判定应为非零面积");
            ModelInspectionReport cleanReport = InspectBatch4Document(cleanDoc);
            Check(cleanReport.InspectionSupported && cleanReport.ErrorCount == 0 && cleanReport.WarningCount == 0 &&
                  cleanReport.InfoCount == 0 && cleanReport.IsClean &&
                  CountIssuesWithCode(cleanReport, "zero_area_face") == 0 &&
                  CountIssuesWithCode(cleanReport, "invalid_face_index") == 0,
                "S3-B4-GEO: 正常三角形不应报非法索引或零面积");

            // ---------- 负索引 ----------
            ModelDocument negativeDoc = NewBatch4GeometryDocument();
            ModelMesh negativeMesh = NewBatch4TriangleMesh(false);
            negativeMesh.Faces[0].PositionIndices[0] = -1;
            negativeDoc.Meshes.Add(negativeMesh);
            Check(ObjSemanticInspector.ClassifyArea(negativeMesh.Positions, negativeMesh.Faces[0].PositionIndices) ==
                  ObjSemanticInspector.GeometryAreaClassification.InvalidData,
                "S3-B4-GEO: 负索引面积分类应返回 InvalidData 而非零面积");
            ModelInspectionReport negativeReport = InspectBatch4Document(negativeDoc);
            Check(negativeReport.ErrorCount == 1 && negativeReport.HasErrors &&
                  HasIssue(negativeReport, "invalid_face_index", ModelIssueSeverity.Error, "面 #0") &&
                  CountIssuesWithCode(negativeReport, "zero_area_face") == 0 &&
                  IssueMessageContains(negativeReport, "invalid_face_index", "角点 #0") &&
                  IssueMessageContains(negativeReport, "invalid_face_index", "-1"),
                "S3-B4-GEO: 负顶点索引应报 Error invalid_face_index，不得误报零面积或抛出越界异常");

            // ---------- 超出数组范围 ----------
            ModelDocument outOfRangeDoc = NewBatch4GeometryDocument();
            ModelMesh outOfRangeMesh = NewBatch4TriangleMesh(false);
            outOfRangeMesh.Faces[0].PositionIndices[1] = 99;
            outOfRangeDoc.Meshes.Add(outOfRangeMesh);
            Check(ObjSemanticInspector.ClassifyArea(outOfRangeMesh.Positions, outOfRangeMesh.Faces[0].PositionIndices) ==
                  ObjSemanticInspector.GeometryAreaClassification.InvalidData,
                "S3-B4-GEO: 越界索引面积分类应返回 InvalidData");
            ModelInspectionReport outOfRangeReport = InspectBatch4Document(outOfRangeDoc);
            Check(outOfRangeReport.ErrorCount == 1 &&
                  HasIssue(outOfRangeReport, "invalid_face_index", ModelIssueSeverity.Error, "面 #0") &&
                  CountIssuesWithCode(outOfRangeReport, "zero_area_face") == 0 &&
                  IssueMessageContains(outOfRangeReport, "invalid_face_index", "99") &&
                  IssueMessageContains(outOfRangeReport, "invalid_face_index", "0..2"),
                "S3-B4-GEO: 越界顶点索引应报 Error invalid_face_index 并标明有效范围，不得误报零面积");

            // ---------- 顶点数组为空 ----------
            ModelDocument emptyPositionsDoc = NewBatch4GeometryDocument();
            var emptyPositionsMesh = new ModelMesh { Name = "empty_positions" };
            emptyPositionsMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, -1));
            emptyPositionsDoc.Meshes.Add(emptyPositionsMesh);
            Check(ObjSemanticInspector.ClassifyArea(emptyPositionsMesh.Positions, new[] { 0, 1, 2 }) ==
                  ObjSemanticInspector.GeometryAreaClassification.InvalidData,
                "S3-B4-GEO: 空顶点数组面积分类应返回 InvalidData");
            ModelInspectionReport emptyPositionsReport = InspectBatch4Document(emptyPositionsDoc);
            Check(emptyPositionsReport.ErrorCount == 1 &&
                  HasIssue(emptyPositionsReport, "invalid_face_index", ModelIssueSeverity.Error, "面 #0") &&
                  CountIssuesWithCode(emptyPositionsReport, "zero_area_face") == 0 &&
                  IssueMessageContains(emptyPositionsReport, "invalid_face_index", "顶点数组为空"),
                "S3-B4-GEO: 顶点数组为空时引用它的面应报 invalid_face_index Error，不应越界或误报零面积");

            // ---------- 面角点数量不足 3 / 空数组防御 ----------
            Check(Throws<ArgumentException>(() => new ModelFace(new[] { 0, 1 })),
                "S3-B4-GEO: ModelFace 构造契约应拒绝少于 3 个角点的面");
            Check(ObjSemanticInspector.ClassifyArea(cleanMesh.Positions, new[] { 0, 1 }) ==
                  ObjSemanticInspector.GeometryAreaClassification.InvalidData,
                "S3-B4-GEO: 角点数组不足 3 个时面积分类应返回 InvalidData");
            Check(ObjSemanticInspector.ClassifyArea(cleanMesh.Positions, null) ==
                  ObjSemanticInspector.GeometryAreaClassification.InvalidData &&
                  ObjSemanticInspector.ClassifyArea(null, new[] { 0, 1, 2 }) ==
                  ObjSemanticInspector.GeometryAreaClassification.InvalidData,
                "S3-B4-GEO: 空角点数组/null 角点/null 顶点数组应安全返回 InvalidData");

            // ---------- 重复顶点索引：保持既有 degenerate_face 语义，不调用面积分类 ----------
            ModelDocument duplicateIndexDoc = NewBatch4GeometryDocument();
            ModelMesh duplicateIndexMesh = NewBatch4TriangleMesh(true);
            duplicateIndexMesh.Faces.Clear();
            duplicateIndexMesh.Faces.Add(new ModelFace(new[] { 0, 1, 1 }, new[] { 0, 1, 1 }, new[] { 0, 0, 0 }, -1));
            duplicateIndexDoc.Meshes.Add(duplicateIndexMesh);
            ModelInspectionReport duplicateIndexReport = InspectBatch4Document(duplicateIndexDoc);
            Check(duplicateIndexReport.ErrorCount == 0 &&
                  HasIssue(duplicateIndexReport, "degenerate_face", ModelIssueSeverity.Warning, "面 #0") &&
                  CountIssuesWithCode(duplicateIndexReport, "zero_area_face") == 0 &&
                  CountIssuesWithCode(duplicateIndexReport, "invalid_face_index") == 0,
                "S3-B4-GEO: 重复顶点索引仍应仅报 degenerate_face，不误报零面积或非法索引");

            // ---------- 多网格 + 非法数据混合正常数据 ----------
            ModelDocument mixedDoc = NewBatch4GeometryDocument();
            ModelMesh validMesh = NewBatch4TriangleMesh(true);
            validMesh.Name = "valid_mesh";
            mixedDoc.Meshes.Add(validMesh);

            var zeroAreaMesh = new ModelMesh { Name = "zero_area_mesh" };
            zeroAreaMesh.Positions.Add(new ModelVector3(0f, 0f, 0f));
            zeroAreaMesh.Positions.Add(new ModelVector3(1f, 0f, 0f));
            zeroAreaMesh.Positions.Add(new ModelVector3(2f, 0f, 0f));
            zeroAreaMesh.TexCoords.Add(new ModelVector2(0f, 0f));
            zeroAreaMesh.TexCoords.Add(new ModelVector2(1f, 0f));
            zeroAreaMesh.TexCoords.Add(new ModelVector2(0f, 1f));
            zeroAreaMesh.Normals.Add(new ModelVector3(0f, 0f, 1f));
            zeroAreaMesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, new[] { 0, 1, 2 }, new[] { 0, 0, 0 }, -1));
            mixedDoc.Meshes.Add(zeroAreaMesh);

            ModelMesh invalidMesh = NewBatch4TriangleMesh(true);
            invalidMesh.Name = "invalid_mesh";
            invalidMesh.Faces[0].PositionIndices[2] = 77;
            mixedDoc.Meshes.Add(invalidMesh);

            ModelInspectionReport mixedReport = InspectBatch4Document(mixedDoc);
            Check(mixedReport.ErrorCount == 1 && mixedReport.WarningCount == 1 &&
                  CountIssuesWithCode(mixedReport, "zero_area_face") == 1 &&
                  CountIssuesWithCode(mixedReport, "invalid_face_index") == 1 &&
                  HasIssue(mixedReport, "zero_area_face", ModelIssueSeverity.Warning, "面 #0") &&
                  HasIssue(mixedReport, "invalid_face_index", ModelIssueSeverity.Error, "面 #0") &&
                  IssueMessageContains(mixedReport, "invalid_face_index", "77") &&
                  CountIssuesWithCode(mixedReport, "degenerate_face") == 0,
                "S3-B4-GEO: 多网格混合数据中合法网格不受影响，零面积网格报 Warning，非法索引网格单独报 Error，互不误判");
        }

        private static string ComputeRepairTestSha256(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                var builder = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }

        private static ModelCapabilities StubRepairCapabilities()
        {
            return ModelCapabilities.Recognize | ModelCapabilities.Read | ModelCapabilities.Inspect |
                   ModelCapabilities.Write | ModelCapabilities.Mesh | ModelCapabilities.Normals |
                   ModelCapabilities.TexCoords | ModelCapabilities.Materials | ModelCapabilities.Hierarchy;
        }

        private static ModelDocument NewStubRepairDocument(bool withMaterial)
        {
            var doc = new ModelDocument("obj", StubRepairCapabilities(), @"C:\stub\stub_source.obj");
            var mesh = new ModelMesh { Name = "stub" };
            mesh.Positions.Add(new ModelVector3(0f, 0f, 0f));
            mesh.Positions.Add(new ModelVector3(1f, 0f, 0f));
            mesh.Positions.Add(new ModelVector3(0f, 1f, 0f));
            mesh.Positions.Add(new ModelVector3(9f, 9f, 9f));
            mesh.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, withMaterial ? 0 : -1));
            doc.Meshes.Add(mesh);
            if (withMaterial)
            {
                doc.Materials.Add(new ModelMaterial { Name = "mat_stub" });
            }

            return doc;
        }

        private static ModelDocument NewStubMultiMeshDocument()
        {
            var doc = new ModelDocument("obj", StubRepairCapabilities(), @"C:\stub\multi.obj");
            var mesh1 = new ModelMesh { Name = "mesh1" };
            mesh1.Positions.Add(new ModelVector3(0f, 0f, 0f));
            mesh1.Positions.Add(new ModelVector3(1f, 0f, 0f));
            mesh1.Positions.Add(new ModelVector3(0f, 1f, 0f));
            mesh1.Positions.Add(new ModelVector3(9f, 9f, 9f));
            mesh1.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, -1));
            doc.Meshes.Add(mesh1);
            var mesh2 = new ModelMesh { Name = "mesh2" };
            mesh2.Positions.Add(new ModelVector3(0f, 0f, 0f));
            mesh2.Positions.Add(new ModelVector3(1f, 0f, 0f));
            mesh2.Positions.Add(new ModelVector3(0f, 1f, 0f));
            mesh2.Faces.Add(new ModelFace(new[] { 0, 1, 2 }, null, null, -1));
            doc.Meshes.Add(mesh2);
            return doc;
        }

        private static ModelInspectionReport NewStubReport(string path, string code)
        {
            return ModelInspectionReport.Create(
                "obj",
                path,
                StubRepairCapabilities(),
                new[] { new ModelInspectionIssue(ModelIssueSeverity.Info, code, "模拟检测问题 " + code, "顶点 #3") },
                "模拟检测报告");
        }

        private static void ConfigureStubCodec(RepairTestEnv env, StubModelCodec stubCodec)
        {
            env.CodecRegistry = new ModelCodecRegistry();
            env.CodecRegistry.Register(stubCodec);
            env.Service = new ModelRepairService(env.Logging, env.Gate, env.Recheck, env.CodecRegistry, env.RuleRegistry);
        }

        private sealed class StubModelRepairRule : IModelRepairRule
        {
            private readonly IReadOnlyList<string> _codes;

            public StubModelRepairRule(string ruleId, string displayName, string[] targetCodes)
            {
                RuleId = ruleId;
                DisplayName = displayName;
                _codes = Array.AsReadOnly(targetCodes ?? Array.Empty<string>());
            }

            public string RuleId { get; }
            public string DisplayName { get; }
            public IReadOnlyList<string> TargetIssueCodes => _codes;
            public Func<ModelRepairContext, ModelRepairRuleResult> Handler { get; set; }

            public ModelRepairRuleResult Apply(ModelRepairContext context)
            {
                if (Handler == null)
                {
                    throw new InvalidOperationException("stub repair rule 未配置 Handler");
                }

                return Handler(context);
            }
        }

        private sealed class RepairTestEnv : IDisposable
        {
            public RepairTestEnv()
            {
                Root = Path.Combine(Path.GetTempPath(), "asset-repair-s3-" + Guid.NewGuid().ToString("N"));
                SourceDir = Path.Combine(Root, "source");
                OutputDir = Path.Combine(Root, "output");
                Directory.CreateDirectory(SourceDir);
                Directory.CreateDirectory(OutputDir);

                Logging = new LoggingService();
                ImportService = new AssetImportService(
                    Logging,
                    new StubFilePicker(_ => FilePickResult.Cancelled()),
                    AssetInfoReaderRegistry.CreateDefault());
                Recheck = new AssetFileRecheckService();
                Gate = new AssetTaskGate(Logging, Recheck);
                CodecRegistry = new ModelCodecRegistry();
                CodecRegistry.Register(new ObjModelCodec());
                RuleRegistry = ModelRepairRuleRegistry.CreateDefault();
                Service = new ModelRepairService(Logging, Gate, Recheck, CodecRegistry, RuleRegistry);
            }

            public string Root { get; }
            public string SourceDir { get; }
            public string OutputDir { get; }
            public LoggingService Logging { get; }
            public AssetImportService ImportService { get; }
            public AssetFileRecheckService Recheck { get; }
            public AssetTaskGate Gate { get; }
            public ModelCodecRegistry CodecRegistry { get; set; }
            public ModelRepairRuleRegistry RuleRegistry { get; }
            public ModelRepairService Service { get; set; }

            public string CopySourceFixture(string fixtureName, string targetName = null)
            {
                string target = Path.Combine(SourceDir, targetName ?? fixtureName);
                File.Copy(RepairFixture(fixtureName), target);
                return target;
            }

            public AssetItem Import(string path)
            {
                AssetImportResult result = ImportService.ImportPath(ModuleType.Model3D, path);
                Check(result != null && result.Success && result.Item != null,
                    "S3-S: 修复服务测试准备导入应成功：" + Path.GetFileName(path));
                return result != null ? result.Item : null;
            }

            public string OutputPath(string fileName)
            {
                return Path.Combine(OutputDir, fileName);
            }

            public void Dispose()
            {
                ImportService.Dispose();
                try
                {
                    Directory.Delete(Root, true);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[ReaderSelfTest] S3-S 临时目录清理失败：" + ex.Message);
                }
            }
        }

        private static bool AnyContains(this IReadOnlyList<string> list, string part)
        {
            if (list == null || string.IsNullOrEmpty(part))
            {
                return false;
            }

            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] != null && list[i].Contains(part))
                {
                    return true;
                }
            }

            return false;
        }

        // ================================================================== 第四阶段 S3 第四步：自动修复 UI 状态与流程

        private sealed class StubFileSavePicker : IFileSavePicker
        {
            public StubFileSavePicker(Func<FileSaveRequest, FilePickResult> handler = null)
            {
                Handler = handler;
            }

            public Func<FileSaveRequest, FilePickResult> Handler { get; set; }
            public FileSaveRequest LastRequest { get; private set; }
            public int CallCount { get; private set; }

            public FilePickResult PickSaveFile(FileSaveRequest request)
            {
                CallCount++;
                LastRequest = request;
                return Handler != null ? Handler(request) : FilePickResult.Cancelled();
            }
        }

        private static readonly string[] AllObjRepairRuleIds =
        {
            UnusedVertexRepairRule.RuleIdValue,
            UnusedTexCoordRepairRule.RuleIdValue,
            UnusedNormalRepairRule.RuleIdValue
        };

        private static void TestModelRepairPresenter()
        {
            var presenter = new ModelRepairPresenter();
            Check(presenter.Phase == ModelRepairPhase.NoSelection && presenter.StatusText == "未选择模型" &&
                  presenter.StatusTone == ModelRepairTone.Muted && presenter.ModelName == "未选择模型" &&
                  !presenter.HasSelection && !presenter.CanChooseOutput && !presenter.CanBuildPreview && !presenter.CanExecute &&
                  presenter.OutputErrorText == "—" && presenter.HintText.Contains("OBJ"),
                "S3-UI-P: 未选择模型时提示明确且所有修复操作不可用");
            Check(presenter.SelectedRuleIds.Count == 3 && presenter.IsRuleSelected(AllObjRepairRuleIds[0]) &&
                  presenter.IsRuleSelected(AllObjRepairRuleIds[1]) && presenter.IsRuleSelected(AllObjRepairRuleIds[2]) &&
                  presenter.SelectedRuleIds[0] == AllObjRepairRuleIds[0] &&
                  presenter.SelectedRuleIds[1] == AllObjRepairRuleIds[1] &&
                  presenter.SelectedRuleIds[2] == AllObjRepairRuleIds[2],
                "S3-UI-P: 默认三项修复规则全选且顺序固定为顶点→UV→法线");

            using (var env = new RepairTestEnv())
            {
                AssetItem fbx = env.Import(Path.Combine(_dir, "model_sample.fbx"));
                presenter.SetSelection(fbx);
                Check(presenter.Phase == ModelRepairPhase.Unsupported && presenter.StatusText == "暂不支持" &&
                      presenter.StatusTone == ModelRepairTone.Warn && !presenter.CanChooseOutput &&
                      !presenter.CanBuildPreview && !presenter.CanExecute && presenter.HintText.Contains("仅支持 OBJ"),
                    "S3-UI-P: 选中非 OBJ 素材提示仅支持 OBJ 且不能选择输出/预览/执行");

                string source = env.CopySourceFixture("repair_unused_vertex.obj", "presenter_vertex.obj");
                AssetItem item = env.Import(source);
                string outputPath = env.OutputPath("presenter_out.obj");

                presenter.SetSelection(item);
                Check(presenter.Phase == ModelRepairPhase.Idle && presenter.StatusText == "尚未生成预览" &&
                      presenter.ModelName == "presenter_vertex.obj" && presenter.CanChooseOutput &&
                      !presenter.CanBuildPreview && !presenter.CanExecute && presenter.HintText.Contains("选择输出路径"),
                    "S3-UI-P: 选中 OBJ 未选输出路径时处于待预览状态");

                ModelRepairPreview readyPreview = env.Service.BuildPreview(item, outputPath, AllObjRepairRuleIds);
                Check(readyPreview != null && readyPreview.CanExecute && readyPreview.TotalRemovedCount == 3,
                    "S3-UI-P: 准备可执行预览成功（真实夹具预计删除 3 个顶点）");

                int logBefore = env.Logging.Entries.Count;
                presenter.SetOutputPath(outputPath);
                presenter.SetPreview(readyPreview, AllObjRepairRuleIds);
                Check(presenter.Phase == ModelRepairPhase.PreviewReady && presenter.StatusText == "预览就绪：可执行修复" &&
                      presenter.StatusTone == ModelRepairTone.Ok && presenter.HasPreview && presenter.CanExecute &&
                      presenter.PreviewSourceText == "presenter_vertex.obj" &&
                      presenter.PreviewOutputText == readyPreview.OutputPath &&
                      presenter.PreviewBeforeText.Contains("检测通过") &&
                      presenter.PreviewBeforeText.Contains("Error 0 / Warning 0 / Info ") &&
                      presenter.PreviewRulesText.Contains("删除未使用顶点：预计删除 3 个") &&
                      presenter.PreviewRulesText.Contains("删除未使用 UV：预计删除 0 个") &&
                      presenter.PreviewRulesText.Contains("删除未使用法线：预计删除 0 个") &&
                      presenter.PreviewTotalText == "预计共删除 3 项" &&
                      presenter.PreviewVerdictText.Contains("允许执行") &&
                      !string.IsNullOrEmpty(presenter.PreviewWarningsText) && presenter.PreviewWarningsText != "—",
                    "S3-UI-P: 预览成功展示源文件/输出路径/修复前结论/各规则预计删除/总数/判定/提示");
                Check(env.Logging.Entries.Count == logBefore && !File.Exists(outputPath),
                    "S3-UI-P: 绑定预览与生成预览不写文件、不产生操作日志");

                Check(presenter.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, false) &&
                      !presenter.IsRuleSelected(UnusedNormalRepairRule.RuleIdValue) && presenter.SelectedRuleCount == 2 &&
                      presenter.Phase == ModelRepairPhase.PreviewInvalidated && presenter.StatusText == "预览已失效" &&
                      !presenter.HasPreview && !presenter.CanExecute &&
                      presenter.PreviewVerdictText.Contains("预览已失效") &&
                      presenter.HintText.Contains("旧预览已失效"),
                    "S3-UI-P: 取消规则后旧预览立即失效且不可执行");
                Check(!presenter.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, false) &&
                      !presenter.SetRuleSelected("no_such_rule", false),
                    "S3-UI-P: 重复设置相同规则状态或未知规则返回 false 且不改变状态");
                Check(presenter.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, true) &&
                      presenter.IsRuleSelected(UnusedNormalRepairRule.RuleIdValue) && presenter.SelectedRuleCount == 3,
                    "S3-UI-P: 重新勾选规则恢复三项选择");

                presenter.SetOutputPath(outputPath);
                presenter.SetPreview(readyPreview, AllObjRepairRuleIds);
                Check(presenter.CanExecute, "S3-UI-P: 恢复有效预览后可执行");
                string otherOutput = env.OutputPath("presenter_other.obj");
                Check(presenter.SetOutputPath(otherOutput) && presenter.OutputPath == otherOutput &&
                      presenter.Phase == ModelRepairPhase.PreviewInvalidated && !presenter.CanExecute &&
                      presenter.PreviewVerdictText.Contains("输出路径已变化"),
                    "S3-UI-P: 输出路径变化后旧预览失效");
                Check(!presenter.SetOutputPath(otherOutput), "S3-UI-P: 相同输出路径不重复触发失效");

                presenter.SetOutputError("保存对话框失败：拒绝访问");
                Check(presenter.OutputErrorText.Contains("拒绝访问") && presenter.HintText.Contains("输出路径选择失败"),
                    "S3-UI-P: 保存对话框错误可展示并给出提示");
                presenter.SetOutputPath(outputPath);
                Check(presenter.OutputErrorText == "—", "S3-UI-P: 重新成功选择路径后清除输出错误");

                string source2 = env.CopySourceFixture("repair_no_unused.obj", "presenter_no_unused.obj");
                AssetItem item2 = env.Import(source2);
                var presenter2 = new ModelRepairPresenter();
                presenter2.SetSelection(item2);
                presenter2.SetOutputPath(env.OutputPath("presenter_no_unused_out.obj"));
                presenter2.SetPreview(readyPreview, AllObjRepairRuleIds);
                Check(!presenter2.HasPreview && !presenter2.CanExecute &&
                      presenter2.Phase == ModelRepairPhase.PreviewInvalidated &&
                      presenter2.StatusText == "预览生成失败" && presenter2.PreviewVerdictText.Contains("不匹配"),
                    "S3-UI-P: 预览与当前素材 ID/快照不匹配时拒绝绑定并明确失效");

                ModelRepairPreview noChangePreview = env.Service.BuildPreview(item2, presenter2.OutputPath, AllObjRepairRuleIds);
                presenter2.SetPreview(noChangePreview, AllObjRepairRuleIds);
                Check(noChangePreview != null && noChangePreview.Status == ModelRepairStatus.NoChanges &&
                      presenter2.Phase == ModelRepairPhase.PreviewNoChanges && presenter2.StatusText == "无需修复" &&
                      presenter2.StatusTone == ModelRepairTone.Info && !presenter2.CanExecute &&
                      !presenter2.BeginExecuting() && presenter2.PreviewTotalText == "预计共删除 0 项" &&
                      presenter2.PreviewVerdictText.Contains("无需修复") && presenter2.HintText.Contains("未发现可自动修复"),
                    "S3-UI-P: 无修改内容时明确显示无需修复，绝不显示为修复成功且不可执行");

                presenter2.SetRuleSelected(UnusedVertexRepairRule.RuleIdValue, false);
                presenter2.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, false);
                Check(presenter2.SelectedRuleCount == 1, "S3-UI-P: 规则可独立取消到仅剩 1 条");
                presenter2.SetSelection(item);
                Check(presenter2.SelectedRuleCount == 3 && presenter2.IsRuleSelected(UnusedVertexRepairRule.RuleIdValue) &&
                      presenter2.IsRuleSelected(UnusedTexCoordRepairRule.RuleIdValue) &&
                      presenter2.IsRuleSelected(UnusedNormalRepairRule.RuleIdValue),
                    "S3-UI-P: 切换选中素材后规则恢复默认三项全选，避免旧规则选择沿用到新素材");
                presenter2.SetSelection(item2);
                presenter2.SetPreview(noChangePreview, AllObjRepairRuleIds);

                string txtOut = env.OutputPath("presenter_out.txt");
                ModelRepairPreview blockedPreview = env.Service.BuildPreview(item, txtOut, AllObjRepairRuleIds);
                presenter.SetOutputPath(txtOut);
                presenter.SetPreview(blockedPreview, AllObjRepairRuleIds);
                Check(blockedPreview != null && blockedPreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      presenter.Phase == ModelRepairPhase.PreviewBlocked && presenter.StatusText == "无法执行修复" &&
                      presenter.StatusTone == ModelRepairTone.Error && !presenter.CanExecute &&
                      presenter.PreviewVerdictText.Contains("不可执行") && presenter.PreviewVerdictText.Contains(".obj") &&
                      presenter.PreviewRulesText.Contains("未估算") && presenter.PreviewTotalText.Contains("未计算"),
                    "S3-UI-P: 输出路径非法时预览阻断并明确标注未计算删除数量");

                presenter.SetPreviewError("读取模型失败：bad");
                Check(presenter.Phase == ModelRepairPhase.PreviewInvalidated && presenter.StatusText == "预览生成失败" &&
                      presenter.HintText.Contains("读取模型失败") && !presenter.CanExecute && !presenter.HasPreview,
                    "S3-UI-P: 预览生成失败显示具体原因且不可执行");
                presenter.SetPreview(null, null);
                Check(presenter.StatusText == "预览生成失败" && !presenter.CanExecute,
                    "S3-UI-P: 预览返回空时按失败处理，不伪装可执行");

                presenter.SetOutputPath(outputPath);
                presenter.SetPreview(readyPreview, AllObjRepairRuleIds);
                Check(presenter.CanExecute && presenter.BeginExecuting(),
                    "S3-UI-P: 有效预览下可进入正在修复状态");
                Check(presenter.IsExecuting && presenter.Phase == ModelRepairPhase.Executing &&
                      presenter.StatusText == "正在修复…" && !presenter.CanChooseOutput &&
                      !presenter.CanBuildPreview && !presenter.CanExecute && !presenter.BeginExecuting(),
                    "S3-UI-P: 执行期间显示正在修复且禁止重复触发/选择/预览");
                presenter.SetExecutionException("模拟异常：boom", outputPath);
                Check(presenter.Phase == ModelRepairPhase.Failed && presenter.StatusText == "修复失败" &&
                      presenter.StatusTone == ModelRepairTone.Error &&
                      presenter.ResultStatusText == "修复失败：执行异常" &&
                      presenter.ResultFailureText.Contains("boom") &&
                      presenter.ResultVerifiedText.StartsWith("未执行修复后验证") &&
                      presenter.ResultCleanupText.Contains("手动检查输出路径") &&
                      presenter.ResultCleanupText.Contains(outputPath) && !presenter.IsExecuting,
                    "S3-UI-P: 执行异常如实显示失败与需手动检查的输出路径，不伪装成功");

                presenter.SetNoSelection();
                Check(presenter.Phase == ModelRepairPhase.NoSelection && !presenter.HasSelection &&
                      !presenter.HasOutputPath && !presenter.HasPreview && !presenter.HasResult &&
                      presenter.OutputErrorText == "—" && presenter.StatusText == "未选择模型",
                    "S3-UI-P: 清空选中后路径/预览/结果全部复位");
            }

            string cleanupSuccess = ModelRepairPresenter.FormatCleanupText(true, false, true, @"C:\o\a.obj", @"C:\o\a.mtl");
            string cleanupSuccessNoMtl = ModelRepairPresenter.FormatCleanupText(true, false, true, @"C:\o\a.obj", "");
            string cleanupDone = ModelRepairPresenter.FormatCleanupText(false, true, true, @"C:\o\a.obj", @"C:\o\a.mtl");
            string cleanupResidual = ModelRepairPresenter.FormatCleanupText(false, true, false, @"C:\o\a.obj", @"C:\o\a.mtl");
            string cleanupSameMtl = ModelRepairPresenter.FormatCleanupText(false, true, false, @"C:\o\a.obj", @"C:\o\a.obj");
            string cleanupNotNeeded = ModelRepairPresenter.FormatCleanupText(false, false, true, @"C:\o\a.obj", "");
            Check(cleanupSuccess.Contains("输出文件已保留") && cleanupSuccess.Contains(@"C:\o\a.mtl") &&
                  cleanupSuccessNoMtl.Contains("输出文件已保留") && !cleanupSuccessNoMtl.Contains(".mtl"),
                "S3-UI-P: 成功清理文案显示保留输出及配套 MTL");
            Check(cleanupDone.Contains("已清理本次生成的输出文件"),
                "S3-UI-P: 失败后清理成功明确提示无半成品");
            Check(cleanupResidual.Contains("清理失败") && cleanupResidual.Contains(@"C:\o\a.obj") &&
                  cleanupResidual.Contains(@"C:\o\a.mtl") && cleanupResidual.Contains("手动检查"),
                "S3-UI-P: 清理失败列出输出 OBJ 与配套 MTL 残留路径");
            Check(cleanupSameMtl.Split(new[] { @"C:\o\a.obj" }, StringSplitOptions.None).Length == 2 &&
                  cleanupNotNeeded.Contains("未生成本次输出文件"),
                "S3-UI-P: 残留路径去重且未写入时说明无需清理");
            Check(ModelRepairPresenter.FormatExceptionCleanupText(@"C:\o\a.obj").Contains(@"C:\o\a.obj") &&
                  ModelRepairPresenter.FormatExceptionCleanupText("").Contains("手动检查输出位置"),
                "S3-UI-P: 执行异常清理文案提示手动检查且不虚构清理结果");

            var reportCapabilities = ModelCapabilities.Read | ModelCapabilities.Inspect;
            Check(ModelRepairPresenter.FormatReportConclusion(null).Contains("未获取到检测报告") &&
                  ModelRepairPresenter.FormatReportConclusion(ModelInspectionReport.Create(
                      "obj", "x", reportCapabilities,
                      new[] { new ModelInspectionIssue(ModelIssueSeverity.Error, "e1", "m", "") }, "s")).Contains("模型存在错误") &&
                  ModelRepairPresenter.FormatReportConclusion(ModelInspectionReport.Create(
                      "obj", "x", reportCapabilities,
                      new[] { new ModelInspectionIssue(ModelIssueSeverity.Warning, "w1", "m", "") }, "s")).Contains("存在警告") &&
                  ModelRepairPresenter.FormatReportConclusion(ModelInspectionReport.Create(
                      "obj", "x", reportCapabilities,
                      new[] { new ModelInspectionIssue(ModelIssueSeverity.Info, "i1", "m", "") }, "s")).Contains("检测通过"),
                "S3-UI-P: 修复前检测结论文案与检测卡片口径一致（Info 不影响通过）");
            Check(ModelRepairPresenter.StatusDisplayName(ModelRepairStatus.VerificationFailed).Contains("校验失败") &&
                  ModelRepairPresenter.StatusDisplayName(ModelRepairStatus.OutputFileExists).Contains("已存在") &&
                  ModelRepairPresenter.StatusDisplayName(ModelRepairStatus.WriterIncompatible).Contains("不兼容") &&
                  ModelRepairPresenter.StatusDisplayName(ModelRepairStatus.SourceModified).Contains("源文件") &&
                  ModelRepairPresenter.StatusDisplayName(ModelRepairStatus.NoChanges).Contains("无需修复"),
                "S3-UI-P: 失败与无需修复状态中文名称明确区分");
        }

        private static void TestModelRepairFlow()
        {
            using (var env = new RepairTestEnv())
            {
                var picker = new StubFileSavePicker(_ => FilePickResult.Cancelled());
                var flow = new ModelRepairFlow(env.Service, picker);
                ModelRepairPresenter p = flow.Presenter;

                // ---------- 未选择素材 ----------
                Check(flow.ChooseOutputPath() == SavePathPickOutcome.NotAvailable && picker.CallCount == 0 &&
                      flow.BuildPreview() == null && !flow.BeginExecute() && flow.CompleteExecute() == null &&
                      p.Phase == ModelRepairPhase.NoSelection,
                    "S3-UI-F: 未选中素材时选择路径/预览/执行均不可用且不弹对话框");
                flow.SelectAsset(null);
                Check(p.Phase == ModelRepairPhase.NoSelection && !p.HasSelection,
                    "S3-UI-F: 空选中保持空状态");

                // ---------- 非 OBJ ----------
                AssetItem fbx = env.Import(Path.Combine(_dir, "model_sample.fbx"));
                flow.SelectAsset(fbx);
                Check(flow.ChooseOutputPath() == SavePathPickOutcome.NotAvailable && picker.CallCount == 0 &&
                      flow.BuildPreview() == null && !flow.BeginExecute() && p.Phase == ModelRepairPhase.Unsupported,
                    "S3-UI-F: 非 OBJ 素材不可选择输出/预览/执行");

                // ---------- 正常 OBJ：对话框取消 ----------
                string source = env.CopySourceFixture("repair_unused_vertex.obj", "flow_vertex.obj");
                AssetItem item = env.Import(source);
                flow.SelectAsset(item);
                string outputPath = env.OutputPath("flow_vertex_repaired.obj");
                picker.Handler = _ => FilePickResult.Cancelled();
                int logBaseline = env.Logging.Entries.Count;
                SavePathPickOutcome cancelled = flow.ChooseOutputPath();
                Check(cancelled == SavePathPickOutcome.Cancelled && picker.CallCount == 1 &&
                      picker.LastRequest != null &&
                      picker.LastRequest.SuggestedFileName == "flow_vertex_repaired.obj" &&
                      picker.LastRequest.DefaultExtension == "obj" &&
                      picker.LastRequest.Title.Length > 0 &&
                      picker.LastRequest.Filters.Count == 1 &&
                      picker.LastRequest.Filters[0].Patterns.AnyContains("*.obj") &&
                      picker.LastRequest.InitialDirectory == env.Root &&
                      !p.HasOutputPath && p.Phase == ModelRepairPhase.Idle &&
                      !File.Exists(outputPath) && env.Logging.Entries.Count == logBaseline,
                    "S3-UI-F: 保存对话框取消不改变路径/不执行/不写日志；默认文件名 _repaired.obj、过滤 *.obj、初始目录避开源目录");

                picker.Handler = _ => FilePickResult.Failed("保存对话框拒绝访问", unchecked((int)0x80070005));
                Check(flow.ChooseOutputPath() == SavePathPickOutcome.Failed &&
                      p.OutputErrorText.Contains("拒绝访问") && !p.HasOutputPath &&
                      p.HintText.Contains("输出路径选择失败"),
                    "S3-UI-F: 保存对话框失败给出明确提示且不设置输出路径");
                picker.Handler = _ => throw new InvalidOperationException("dialog boom");
                Check(flow.ChooseOutputPath() == SavePathPickOutcome.Failed &&
                      p.OutputErrorText.Contains("dialog boom") && !p.HasOutputPath,
                    "S3-UI-F: 保存对话框异常被捕获并提示，不崩溃不执行");
                picker.Handler = _ => FilePickResult.Unavailable("平台不支持保存对话框");
                Check(flow.ChooseOutputPath() == SavePathPickOutcome.Failed &&
                      p.OutputErrorText.Contains("平台不支持"),
                    "S3-UI-F: 保存对话框不可用提示明确");

                picker.Handler = _ => FilePickResult.Success(new[] { outputPath });
                Check(flow.ChooseOutputPath() == SavePathPickOutcome.Chosen && p.OutputPath == outputPath &&
                      p.OutputErrorText == "—" && p.CanBuildPreview && p.Phase == ModelRepairPhase.Idle,
                    "S3-UI-F: 成功选择输出路径后可生成预览");

                // ---------- 规则独立选择 ----------
                flow.SetRuleSelected(UnusedVertexRepairRule.RuleIdValue, false);
                flow.SetRuleSelected(UnusedTexCoordRepairRule.RuleIdValue, false);
                flow.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, false);
                Check(p.SelectedRuleCount == 0 && !p.CanBuildPreview && flow.BuildPreview() == null &&
                      p.HintText.Contains("至少选择一项"),
                    "S3-UI-F: 取消全部规则时不可预览并提示至少选择一项");
                flow.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, true);
                Check(p.SelectedRuleIds.Count == 1 && p.SelectedRuleIds[0] == UnusedNormalRepairRule.RuleIdValue &&
                      p.CanBuildPreview,
                    "S3-UI-F: 仅勾选法线规则时只使用该规则");
                ModelRepairPreview normalOnly = flow.BuildPreview();
                Check(normalOnly != null && normalOnly.Status == ModelRepairStatus.NoChanges &&
                      p.Phase == ModelRepairPhase.PreviewNoChanges &&
                      p.PreviewRulesText.Contains("删除未使用法线：预计删除 0 个") &&
                      !p.PreviewRulesText.Contains("删除未使用顶点") &&
                      p.PreviewTotalText == "预计共删除 0 项" && !p.CanExecute,
                    "S3-UI-F: 仅选法线规则对未使用顶点模型显示无需修复且不可执行");
                Check(!File.Exists(outputPath) && env.Logging.Entries.Count == logBaseline,
                    "S3-UI-F: 无修改内容预览不写文件、不写日志");

                // ---------- 预览成功与失效 ----------
                flow.SetRuleSelected(UnusedVertexRepairRule.RuleIdValue, true);
                flow.SetRuleSelected(UnusedTexCoordRepairRule.RuleIdValue, true);
                ModelRepairPreview ready = flow.BuildPreview();
                Check(ready != null && ready.Status == ModelRepairStatus.Ready && p.CanExecute &&
                      p.Phase == ModelRepairPhase.PreviewReady &&
                      p.PreviewSourceText == "flow_vertex.obj" && p.PreviewOutputText == ready.OutputPath &&
                      p.PreviewRulesText.Contains("删除未使用顶点：预计删除 3 个") &&
                      p.PreviewBeforeText.Contains("检测通过") && p.PreviewTotalText.Contains("3"),
                    "S3-UI-F: 三项规则对顶点夹具生成可执行预览");
                Check(!File.Exists(outputPath) && env.Logging.Entries.Count == logBaseline,
                    "S3-UI-F: 预览成功但未写入输出文件且未产生操作日志");

                flow.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, false);
                Check(!p.HasPreview && !p.CanExecute && p.Phase == ModelRepairPhase.PreviewInvalidated &&
                      !flow.BeginExecute() && flow.CompleteExecute() == null && !File.Exists(outputPath),
                    "S3-UI-F: 规则取消后旧预览失效且无法执行");
                flow.SetRuleSelected(UnusedNormalRepairRule.RuleIdValue, true);
                flow.BuildPreview();

                string outputPath2 = env.OutputPath("flow_vertex_repaired2.obj");
                picker.Handler = _ => FilePickResult.Success(new[] { outputPath2 });
                Check(flow.ChooseOutputPath() == SavePathPickOutcome.Chosen &&
                      !p.HasPreview && !p.CanExecute && p.Phase == ModelRepairPhase.PreviewInvalidated,
                    "S3-UI-F: 更换输出路径后旧预览失效");

                // ---------- 输出路径非法 ----------
                string txtPath = env.OutputPath("flow_out.txt");
                picker.Handler = _ => FilePickResult.Success(new[] { txtPath });
                flow.ChooseOutputPath();
                ModelRepairPreview badPathPreview = flow.BuildPreview();
                Check(badPathPreview != null && badPathPreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      p.Phase == ModelRepairPhase.PreviewBlocked && p.StatusTone == ModelRepairTone.Error &&
                      p.PreviewVerdictText.Contains("不可执行") && !p.CanExecute && !flow.BeginExecute() &&
                      p.HintText.Contains(".obj") && !File.Exists(txtPath),
                    "S3-UI-F: 输出扩展名非法时预览阻断、提示原因且不可执行");

                string sameDirPath = Path.Combine(env.SourceDir, "flow_in_source.obj");
                picker.Handler = _ => FilePickResult.Success(new[] { sameDirPath });
                flow.ChooseOutputPath();
                ModelRepairPreview srcDirPreview = flow.BuildPreview();
                Check(srcDirPreview != null && srcDirPreview.Status == ModelRepairStatus.OutputPathInvalid &&
                      !p.CanExecute && p.PreviewVerdictText.Contains("源素材所在目录") &&
                      !File.Exists(sameDirPath),
                    "S3-UI-F: 输出位于源目录时被拒绝且不生成文件");

                File.WriteAllText(outputPath2, "existing");
                picker.Handler = _ => FilePickResult.Success(new[] { outputPath2 });
                flow.ChooseOutputPath();
                ModelRepairPreview existsPreview = flow.BuildPreview();
                Check(existsPreview != null && existsPreview.Status == ModelRepairStatus.OutputFileExists &&
                      !p.CanExecute && p.PreviewVerdictText.Contains("已存在") &&
                      File.ReadAllText(outputPath2) == "existing",
                    "S3-UI-F: 输出文件已存在时不会覆盖且预览阻断");
                File.Delete(outputPath2);

                // ---------- 无需修复 / 预览失败 ----------
                string noSource = env.CopySourceFixture("repair_no_unused.obj", "flow_no_unused.obj");
                AssetItem noItem = env.Import(noSource);
                flow.SelectAsset(noItem);
                string noOut = env.OutputPath("flow_no_unused_out.obj");
                picker.Handler = _ => FilePickResult.Success(new[] { noOut });
                flow.ChooseOutputPath();
                ModelRepairPreview noPreview = flow.BuildPreview();
                Check(noPreview != null && noPreview.Status == ModelRepairStatus.NoChanges &&
                      p.Phase == ModelRepairPhase.PreviewNoChanges && p.StatusText == "无需修复" &&
                      !p.CanExecute && !flow.BeginExecute() && !File.Exists(noOut),
                    "S3-UI-F: 没有可修复问题时不显示修复成功、不可执行且不生成文件");

                string badSource = Path.Combine(env.SourceDir, "flow_broken.obj");
                File.WriteAllText(badSource, "v 0 0 0\nf 1 2 99\n", new UTF8Encoding(false));
                AssetItem badItem = env.Import(badSource);
                flow.SelectAsset(badItem);
                string badOut = env.OutputPath("flow_broken_out.obj");
                picker.Handler = _ => FilePickResult.Success(new[] { badOut });
                flow.ChooseOutputPath();
                ModelRepairPreview brokenPreview = flow.BuildPreview();
                Check(brokenPreview != null && brokenPreview.Status == ModelRepairStatus.ReadFailed &&
                      p.Phase == ModelRepairPhase.PreviewBlocked && p.StatusText == "无法执行修复" &&
                      p.PreviewVerdictText.Contains("不可执行") && p.HintText.Length > 0 &&
                      !p.CanExecute && !File.Exists(badOut),
                    "S3-UI-F: 模型解析失败时预览阻断并显示具体原因，不生成文件");

                string modSource = env.CopySourceFixture("repair_no_unused.obj", "flow_modified.obj");
                AssetItem modItem = env.Import(modSource);
                flow.SelectAsset(modItem);
                string modOut = env.OutputPath("flow_modified_out.obj");
                picker.Handler = _ => FilePickResult.Success(new[] { modOut });
                flow.ChooseOutputPath();
                File.AppendAllText(modSource, "\n# modified\n");
                ModelRepairPreview modPreview = flow.BuildPreview();
                Check(modPreview != null && modPreview.Status == ModelRepairStatus.FileCheckFailed &&
                      p.Phase == ModelRepairPhase.PreviewBlocked && !p.CanExecute &&
                      p.PreviewVerdictText.Contains("不可执行") && !File.Exists(modOut),
                    "S3-UI-F: 源文件被修改后预览复检失败且不可执行");
                File.Delete(modSource);
                ModelRepairPreview missingPreview = flow.BuildPreview();
                Check(missingPreview != null && missingPreview.Status == ModelRepairStatus.FileCheckFailed &&
                      !p.CanExecute && !File.Exists(modOut),
                    "S3-UI-F: 源文件不存在时预览阻断");

                // ---------- 执行成功（含源 MTL 保护） ----------
                string mtlFixture = env.CopySourceFixture("repair_unused_texcoord.obj", "flow_texcoord.obj");
                string mtlPath = Path.Combine(env.SourceDir, "repair_texcoord.mtl");
                File.WriteAllText(mtlPath, "newmtl mat_a\nKd 0.8 0.8 0.8\n", new UTF8Encoding(false));
                string sourceSha = ComputeRepairTestSha256(mtlFixture);
                string mtlSha = ComputeRepairTestSha256(mtlPath);
                AssetItem mtlItem = env.Import(mtlFixture);
                flow.SelectAsset(mtlItem);
                string mtlOut = env.OutputPath("flow_texcoord_repaired.obj");
                picker.Handler = _ => FilePickResult.Success(new[] { mtlOut });
                flow.ChooseOutputPath();
                ModelRepairPreview mtlPreview = flow.BuildPreview();
                Check(mtlPreview != null && mtlPreview.Status == ModelRepairStatus.Ready && p.CanExecute &&
                      p.PreviewWarningsText.Contains("MTL"),
                    "S3-UI-F: 含材质与 mtllib 的模型预览成功并提示写入器 MTL 规范化风险");

                int logsBeforeExecute = env.Logging.Entries.Count;
                Check(flow.BeginExecute() && p.IsExecuting && !flow.BeginExecute() && !p.CanExecute,
                    "S3-UI-F: 执行开始后进入正在修复状态并拒绝重复点击");
                Check(flow.ChooseOutputPath() == SavePathPickOutcome.NotAvailable && flow.BuildPreview() == null,
                    "S3-UI-F: 正在执行时禁止选择路径与生成预览");
                ModelRepairResult result = flow.CompleteExecute();
                string expectedMtlOut = Path.Combine(env.OutputDir, "flow_texcoord_repaired.mtl");
                Check(result != null && result.Success && result.Verified &&
                      p.Phase == ModelRepairPhase.Succeeded && p.StatusText == "修复成功" &&
                      p.StatusTone == ModelRepairTone.Ok &&
                      p.ResultStatusText.StartsWith("修复成功") &&
                      p.ResultOutputText.Contains(mtlOut) && p.ResultOutputText.Contains(".mtl") &&
                      p.ResultRulesText.Contains("删除未使用纹理坐标") &&
                      p.ResultRulesText.Contains("实际删除 3 个") && p.ResultRulesText.Contains("共删除 3 项") &&
                      p.ResultReportsText.Contains("修复前") && p.ResultReportsText.Contains("→") &&
                      p.ResultVerifiedText.StartsWith("是") && p.ResultFailureText == "—" &&
                      p.ResultCleanupText.Contains("已保留") && !p.IsExecuting && !p.HasPreview &&
                      !p.CanExecute && !flow.BeginExecute() && env.Logging.Entries.Count > logsBeforeExecute,
                    "S3-UI-F: 修复成功展示输出路径/实际删除/前后检测对比/重新验证通过/输出保留，并写入操作日志");
                Check(File.Exists(mtlOut) && File.Exists(expectedMtlOut),
                    "S3-UI-F: 修复成功生成输出 OBJ 与配套 MTL");
                Check(ComputeRepairTestSha256(mtlFixture) == sourceSha && ComputeRepairTestSha256(mtlPath) == mtlSha,
                    "S3-UI-F: 修复成功前后源 OBJ 与源 MTL SHA-256 完全不变");
                ModelReadResult reRead = env.CodecRegistry.Read(mtlOut);
                ModelInspectionReport reReport = env.CodecRegistry.Inspect(mtlOut);
                Check(reRead != null && reRead.Success && reRead.Document != null &&
                      reReport != null && reReport.InspectionSupported && reReport.ErrorCount == 0 &&
                      !HasIssue(reReport, "unused_texcoord", ModelIssueSeverity.Info, null),
                    "S3-UI-F: 输出 OBJ 可重新读取且检测通过（无未使用 UV 提示）");
                Check(flow.CompleteExecute() == null,
                    "S3-UI-F: 无排队任务时重复完成执行返回 null 且不改变结果");

                // ---------- 执行失败（冲突输出）与清理说明 ----------
                string failSource = env.CopySourceFixture("repair_unused_vertex.obj", "flow_fail.obj");
                string failSourceSha = ComputeRepairTestSha256(failSource);
                AssetItem failItem = env.Import(failSource);
                flow.SelectAsset(failItem);
                string failOut = env.OutputPath("flow_fail_repaired.obj");
                picker.Handler = _ => FilePickResult.Success(new[] { failOut });
                flow.ChooseOutputPath();
                ModelRepairPreview failPreview = flow.BuildPreview();
                Check(failPreview != null && failPreview.CanExecute,
                    "S3-UI-F: 准备执行失败场景预览成功");
                File.WriteAllText(failOut, "preexisting-content");
                Check(flow.BeginExecute(), "S3-UI-F: 执行失败场景可进入正在修复状态");
                ModelRepairResult failedResult = flow.CompleteExecute();
                Check(failedResult != null && !failedResult.Success &&
                      p.Phase == ModelRepairPhase.Failed && p.StatusText == "修复失败" &&
                      p.StatusTone == ModelRepairTone.Error &&
                      p.ResultStatusText.StartsWith("修复失败：") && p.ResultStatusText.Contains("输出文件已存在") &&
                      p.ResultFailureText.Contains("已存在") &&
                      p.ResultCleanupText.Contains("未生成本次输出文件") &&
                      p.ResultVerifiedText.StartsWith("未执行修复后验证") &&
                      !p.StatusText.Contains("成功") && !p.CanExecute &&
                      File.ReadAllText(failOut) == "preexisting-content" &&
                      ComputeRepairTestSha256(failSource) == failSourceSha,
                    "S3-UI-F: 执行期输出被占用时显示失败与具体原因、不覆盖已有文件、不伪装成功");
                File.Delete(failOut);

                // ---------- 执行排队期间切换素材 / 放弃任务 ----------
                picker.Handler = _ => FilePickResult.Success(new[] { failOut });
                flow.SelectAsset(failItem);
                flow.ChooseOutputPath();
                flow.BuildPreview();
                Check(flow.BeginExecute(), "S3-UI-F: 排队执行准备成功（切换素材场景）");
                string otherSource = env.CopySourceFixture("repair_no_unused.obj", "flow_other.obj");
                AssetItem otherItem = env.Import(otherSource);
                flow.SelectAsset(otherItem);
                Check(!flow.HasPendingExecution && !p.IsExecuting && p.Phase == ModelRepairPhase.Idle &&
                      p.AssetId == otherItem.Id && p.OutputPath.Length == 0 && !File.Exists(failOut),
                    "S3-UI-F: 排队执行期间切换素材立即取消任务并重置输出路径/预览/结果");
                Check(flow.CompleteExecute() == null && !File.Exists(failOut),
                    "S3-UI-F: 被取消的排队任务不会写入任何文件");

                flow.SelectAsset(failItem);
                flow.ChooseOutputPath();
                flow.BuildPreview();
                Check(flow.BeginExecute(), "S3-UI-F: 排队执行准备成功（放弃任务场景）");
                flow.AbortPendingExecution("页面已销毁");
                Check(!flow.HasPendingExecution && !p.IsExecuting &&
                      p.Phase == ModelRepairPhase.PreviewInvalidated &&
                      p.HintText.Contains("页面已销毁") && !p.CanExecute &&
                      !File.Exists(failOut) && flow.CompleteExecute() == null,
                    "S3-UI-F: 放弃排队任务后恢复非执行状态且不写文件");

                // ---------- 预览绑定素材 ID 与快照 ----------
                flow.SelectAsset(otherItem);
                string otherOut = env.OutputPath("flow_other_out.obj");
                picker.Handler = _ => FilePickResult.Success(new[] { otherOut });
                flow.ChooseOutputPath();
                ModelRepairPreview crossPreview = env.Service.BuildPreview(failItem, failOut, AllObjRepairRuleIds);
                p.SetPreview(crossPreview, AllObjRepairRuleIds);
                Check(!p.HasPreview && !p.CanExecute && p.Phase == ModelRepairPhase.PreviewInvalidated &&
                      p.StatusText == "预览生成失败",
                    "S3-UI-F: 直接把其它素材的预览绑定到当前素材会被拒绝（ID+快照绑定）");

                // ---------- 切换素材 / 清空列表 ----------
                flow.SelectAsset(item);
                picker.Handler = _ => FilePickResult.Success(new[] { outputPath });
                flow.ChooseOutputPath();
                flow.BuildPreview();
                Check(p.CanExecute, "S3-UI-F: 切换素材前预览有效");
                flow.SelectAsset(otherItem);
                Check(!p.HasPreview && !p.CanExecute && p.OutputPath.Length == 0 &&
                      p.Phase == ModelRepairPhase.Idle && !p.HasResult,
                    "S3-UI-F: 切换素材后旧预览/输出路径/结果立即失效");
                flow.SelectAsset(null);
                Check(p.Phase == ModelRepairPhase.NoSelection && !p.HasSelection && !p.HasResult &&
                      p.OutputPath.Length == 0 && !p.HasPreview,
                    "S3-UI-F: 清空列表（取消选中）后清理全部状态");

                // ---------- 切回模块只读复检 ----------
                flow.SelectAsset(item);
                picker.Handler = _ => FilePickResult.Success(new[] { outputPath });
                flow.ChooseOutputPath();
                flow.BuildPreview();
                Check(p.CanExecute, "S3-UI-F: 模块切换前预览有效");
                flow.OnSourceFileRecheck(true, null);
                Check(p.HasPreview && p.CanExecute && p.Phase == ModelRepairPhase.PreviewReady,
                    "S3-UI-F: 切回模块复检通过时保留原预览（不重复生成）");
                flow.OnSourceFileRecheck(false, "文件大小已变化");
                Check(!p.HasPreview && !p.CanExecute && p.Phase == ModelRepairPhase.PreviewInvalidated &&
                      p.HintText.Contains("文件大小已变化") &&
                      !File.Exists(outputPath),
                    "S3-UI-F: 切回模块复检失败时旧预览失效并说明原因");

                // ---------- 预览参数（取消后保持原路径/预览） ----------
                picker.Handler = _ => FilePickResult.Success(new[] { outputPath });
                flow.ChooseOutputPath();
                flow.BuildPreview();
                Check(p.CanExecute, "S3-UI-F: 取消对话框场景前预览有效");
                picker.Handler = _ => FilePickResult.Cancelled();
                int callBefore = picker.CallCount;
                SavePathPickOutcome cancelAfterPreview = flow.ChooseOutputPath();
                Check(cancelAfterPreview == SavePathPickOutcome.Cancelled && picker.CallCount == callBefore + 1 &&
                      p.HasPreview && p.CanExecute && p.OutputPath == outputPath &&
                      p.Phase == ModelRepairPhase.PreviewReady && !File.Exists(outputPath),
                    "S3-UI-F: 已有有效预览时打开对话框后取消保持原预览与路径且不执行修复");
            }
        }

        private static void TestModelPageRepairUiWiring()
        {
            VisualTreeAsset template = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>("Assets/UI/UXML/Modules/ModelPage.uxml");
            Check(template != null, "S3-UI-C: 模型页 UXML 模板可加载");
            if (template == null)
            {
                return;
            }

            var logging = new LoggingService();
            using (var importService = new AssetImportService(
                       logging,
                       new StubFilePicker(_ => FilePickResult.Cancelled()),
                       AssetInfoReaderRegistry.CreateDefault()))
            {
                var recheck = new AssetFileRecheckService();
                var gate = new AssetTaskGate(logging, recheck);
                var codecs = new ModelCodecRegistry();
                codecs.Register(new ObjModelCodec());
                var inspection = new ModelInspectionService(logging, gate, recheck, codecs);
                var repair = new ModelRepairService(logging, gate, recheck, codecs, ModelRepairRuleRegistry.CreateDefault());
                var savePicker = new StubFileSavePicker(_ => FilePickResult.Cancelled());
                ModelPageController controller = null;
                try
                {
                    controller = new ModelPageController(
                        template,
                        logging,
                        importService,
                        gate,
                        inspection,
                        repair,
                        savePicker,
                        recheck);
                    controller.Initialize();
                    VisualElement root = controller.Root;
                    Button choose = root.Q<Button>("btn-repair-choose-output");
                    Button preview = root.Q<Button>("btn-repair-preview");
                    Button execute = root.Q<Button>("btn-repair-execute");
                    Toggle vertexToggle = root.Q<Toggle>("repair-rule-vertices");
                    Toggle uvToggle = root.Q<Toggle>("repair-rule-texcoords");
                    Toggle normalToggle = root.Q<Toggle>("repair-rule-normals");
                    Check(choose != null && preview != null && execute != null &&
                          vertexToggle != null && uvToggle != null && normalToggle != null,
                        "S3-UI-C: 模型页修复卡片控件（规则复选框/选择路径/预览/执行）全部存在");
                    Check(!choose.enabledSelf && !preview.enabledSelf && !execute.enabledSelf &&
                          !vertexToggle.enabledSelf && !uvToggle.enabledSelf && !normalToggle.enabledSelf,
                        "S3-UI-C: 未选择模型时所有修复操作与规则控件均禁用");
                    Check(vertexToggle.value && uvToggle.value && normalToggle.value,
                        "S3-UI-C: 三项规则复选框默认全部勾选");
                    Check(root.Q<Label>("repair-status").text == "未选择模型" &&
                          root.Q<Label>("repair-result-status").text == "尚未执行修复" &&
                          root.Q<Label>("repair-output-path").text == "尚未选择输出路径" &&
                          root.Q<Label>("repair-preview-total").text == "—" &&
                          root.Q<Label>("repair-hint").text.Contains("OBJ"),
                        "S3-UI-C: 修复卡片初始文案为空状态且提示明确");

                    // P3-08：不再通过反射读取 Clickable 私有字段，改用受控自测入口 + 公开生命周期状态验证绑定生命周期。
                    Check(controller.IsRepairUiBound, "S3-UI-C: Initialize 后修复交互事件处于已绑定状态");
                    AssetImportResult imported = importService.ImportPath(ModuleType.Model3D, RepairFixture("repair_unused_vertex.obj"));
                    Check(imported != null && imported.Success && imported.Item != null &&
                          controller.TrySelectAsset(imported.Item.Id),
                        "S3-UI-C: 导入素材并选中后进入可操作状态");
                    Check(choose.enabledSelf && vertexToggle.enabledSelf && uvToggle.enabledSelf && normalToggle.enabledSelf,
                        "S3-UI-C: 选中 OBJ 后选择路径与规则控件可用");

                    string wireOut = Path.Combine(Path.GetTempPath(), "asset-repair-wire-" + Guid.NewGuid().ToString("N") + ".obj");
                    savePicker.Handler = _ => FilePickResult.Success(new[] { wireOut });
                    Check(controller.SimulateRepairButtonForTesting("choose") && savePicker.CallCount == 1 &&
                          root.Q<Label>("repair-output-path").text.Contains(Path.GetFileName(wireOut)),
                        "S3-UI-C: 初始化后触发选择路径操作应执行交互并更新输出路径显示");
                    Check(!controller.SimulateRepairButtonForTesting("unknown") && savePicker.CallCount == 1,
                        "S3-UI-C: 未知操作名不执行任何逻辑");
                    Check(controller.TrySelectAsset(imported.Item.Id),
                        "S3-UI-C: 重新选中同一素材应保持幂等");

                    controller.Initialize();
                    Check(controller.IsRepairUiBound &&
                          controller.SimulateRepairButtonForTesting("choose") && savePicker.CallCount == 2,
                        "S3-UI-C: 重复 Initialize 不重复绑定，一次操作只触发一次交互");

                    int callsBeforeDispose = savePicker.CallCount;
                    controller.Dispose();
                    controller.Dispose();
                    Check(!controller.IsRepairUiBound &&
                          !controller.SimulateRepairButtonForTesting("choose") &&
                          !controller.SimulateRepairButtonForTesting("preview") &&
                          !controller.SimulateRepairButtonForTesting("execute") &&
                          !controller.SimulateRepairRuleToggleForTesting(UnusedVertexRepairRule.RuleIdValue, false) &&
                          !controller.TrySelectAsset(imported.Item.Id) &&
                          savePicker.CallCount == callsBeforeDispose &&
                          root.Q<Label>("repair-status").text != "预览就绪：可执行修复",
                        "S3-UI-C: Dispose 后重复 Dispose 安全，修复交互不再可触发（按钮/规则/选中均拒绝）");
                    controller = null;
                }
                finally
                {
                    if (controller != null)
                    {
                        controller.Dispose();
                    }

                    importService.Clear(ModuleType.Model3D);
                }
            }
        }

        private static bool HasIssue(ModelInspectionReport report, string code, ModelIssueSeverity severity, string location)
        {
            if (report == null)
            {
                return false;
            }

            for (int i = 0; i < report.Issues.Count; i++)
            {
                ModelInspectionIssue issue = report.Issues[i];
                if (issue.Code == code && issue.Severity == severity &&
                    (location == null || issue.Location == location))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IssueMessageContains(ModelInspectionReport report, string code, string part)
        {
            if (report == null)
            {
                return false;
            }

            for (int i = 0; i < report.Issues.Count; i++)
            {
                ModelInspectionIssue issue = report.Issues[i];
                if (issue.Code == code && issue.Message.Contains(part))
                {
                    return true;
                }
            }

            return false;
        }

        private static string ObjInspectFixture(string fileName)
        {
            return Path.Combine(_dir, "obj-inspect", fileName);
        }

        private static void ExpectObjReadFailure(ObjModelCodec codec, string fixtureName, ModelErrorCode expectedCode, params string[] messageParts)
        {
            ModelReadResult result = codec.Read(ObjFixture(fixtureName));
            Check(!result.Success && result.Document == null && result.ErrorCode == expectedCode &&
                  ContainsAll(result.Message, messageParts),
                $"S2: {fixtureName} 应失败（{expectedCode}）并包含预期说明：{string.Join("/", messageParts)}，实际：{result.ErrorCode} / {result.Message}");
            Check(result.Report != null && !result.Report.InspectionSupported &&
                  result.Report.ErrorCode == expectedCode && result.Report.HasErrors && !result.Report.IsClean,
                $"S2: {fixtureName} 失败时应附带不可当作通过的检测报告");
        }

        private static bool ContainsAll(string text, params string[] parts)
        {
            if (text == null)
            {
                return false;
            }

            for (int i = 0; i < parts.Length; i++)
            {
                if (!text.Contains(parts[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool ContainsIssueCode(ModelInspectionReport report, string code)
        {
            if (report == null)
            {
                return false;
            }

            for (int i = 0; i < report.Issues.Count; i++)
            {
                if (report.Issues[i].Code == code)
                {
                    return true;
                }
            }

            return false;
        }

        private static int CountIssuesWithCode(ModelInspectionReport report, string code)
        {
            if (report == null)
            {
                return 0;
            }

            int count = 0;
            for (int i = 0; i < report.Issues.Count; i++)
            {
                if (report.Issues[i].Code == code)
                {
                    count++;
                }
            }

            return count;
        }

        private static bool SequenceEqual(int[] values, params int[] expected)
        {
            if (values == null || expected == null || values.Length != expected.Length)
            {
                return false;
            }

            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] != expected[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static string ObjFixture(string fileName)
        {
            return Path.Combine(_dir, "obj", fileName);
        }

        private static bool Throws<TException>(Action action) where TException : Exception
        {
            try
            {
                action();
                return false;
            }
            catch (TException)
            {
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private sealed class StubModelCodec : IModelCodec
        {
            public StubModelCodec(string formatId, string[] extensions, ModelCapabilities capabilities)
            {
                FormatId = formatId;
                Extensions = extensions;
                Capabilities = capabilities;
            }

            public string FormatId { get; }
            public IReadOnlyList<string> Extensions { get; }
            public ModelCapabilities Capabilities { get; }
            public bool? CanReadOverride { get; set; }
            public bool? CanWriteOverride { get; set; }
            public Func<string, ModelReadResult> ReadHandler { get; set; }
            public Func<string, ModelInspectionReport> InspectHandler { get; set; }
            public Func<ModelDocument, string, ModelWriteOptions, ModelWriteResult> WriteHandler { get; set; }
            public int ReadCalls { get; private set; }
            public int InspectCalls { get; private set; }
            public int WriteCalls { get; private set; }
            public ModelWriteOptions LastWriteOptions { get; set; }

            public bool CanRead(string extension)
            {
                if (CanReadOverride.HasValue)
                {
                    return CanReadOverride.Value;
                }

                return Capabilities.Has(ModelCapabilities.Read) && ContainsExtension(extension);
            }

            public bool CanWrite(string extension)
            {
                if (CanWriteOverride.HasValue)
                {
                    return CanWriteOverride.Value;
                }

                return Capabilities.Has(ModelCapabilities.Write) && ContainsExtension(extension);
            }

            public ModelReadResult Read(string fullPath)
            {
                ReadCalls++;
                if (ReadHandler == null)
                {
                    throw new InvalidOperationException("stub Read 未配置");
                }

                return ReadHandler(fullPath);
            }

            public ModelInspectionReport Inspect(string fullPath)
            {
                InspectCalls++;
                if (InspectHandler == null)
                {
                    throw new InvalidOperationException("stub Inspect 未配置");
                }

                return InspectHandler(fullPath);
            }

            public ModelWriteResult Write(ModelDocument document, string outputPath, ModelWriteOptions options)
            {
                WriteCalls++;
                if (WriteHandler == null)
                {
                    throw new InvalidOperationException("stub Write 未配置");
                }

                return WriteHandler(document, outputPath, options);
            }

            private bool ContainsExtension(string extension)
            {
                if (Extensions == null || Extensions.Count == 0 || string.IsNullOrWhiteSpace(extension))
                {
                    return false;
                }

                string normalized = extension.Trim().ToLowerInvariant();
                if (!normalized.StartsWith(".", StringComparison.Ordinal))
                {
                    normalized = "." + normalized;
                }

                for (int i = 0; i < Extensions.Count; i++)
                {
                    string declared = Extensions[i];
                    if (string.IsNullOrWhiteSpace(declared))
                    {
                        continue;
                    }

                    string declaredNormalized = declared.Trim().ToLowerInvariant();
                    if (!declaredNormalized.StartsWith(".", StringComparison.Ordinal))
                    {
                        declaredNormalized = "." + declaredNormalized;
                    }

                    if (string.Equals(declaredNormalized, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        private sealed class DeletingModelReader : IAssetInfoReader
        {
            public AssetInfoReadResult Read(ModuleType moduleType, string fullPath, AssetFormatInfo format)
            {
                try
                {
                    if (File.Exists(fullPath))
                    {
                        File.Delete(fullPath);
                    }
                }
                catch (Exception)
                {
                    // 该读取器仅用于制造“读取成功后文件立刻消失”的竞态场景。
                }

                return AssetInfoReadResult.Ready(new ModelAssetInfo(format.DisplayName));
            }
        }

        private sealed class ThrowingRecheckService : IFileRecheckService
        {
            public FileRecheckResult Recheck(AssetFileSnapshot expected)
            {
                throw new InvalidOperationException("selftest recheck failure");
            }

            public FileRecheckResult Recheck(string currentPath, AssetFileSnapshot expected)
            {
                throw new InvalidOperationException("selftest recheck failure");
            }
        }

        private sealed class NullRecheckService : IFileRecheckService
        {
            public FileRecheckResult Recheck(AssetFileSnapshot expected)
            {
                return null;
            }

            public FileRecheckResult Recheck(string currentPath, AssetFileSnapshot expected)
            {
                return null;
            }
        }

        private sealed class ThrowingReader : IAssetInfoReader
        {
            public AssetInfoReadResult Read(ModuleType moduleType, string fullPath, AssetFormatInfo format)
            {
                throw new InvalidOperationException("selftest reader failure");
            }
        }

        private sealed class StubFilePicker : IFilePicker
        {
            private readonly Func<FilePickerRequest, FilePickResult> _handler;

            public StubFilePicker(Func<FilePickerRequest, FilePickResult> handler)
            {
                _handler = handler;
            }

            public FilePickResult PickFiles(FilePickerRequest request)
            {
                return _handler(request);
            }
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
