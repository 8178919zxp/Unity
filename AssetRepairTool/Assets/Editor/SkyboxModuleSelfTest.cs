using System;
using System.Collections.Generic;
using System.IO;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;
using AssetRepairTool.Images;
using AssetRepairTool.Logging;
using AssetRepairTool.Recheck;
using AssetRepairTool.Services;
using AssetRepairTool.Skybox;
using UnityEngine;

namespace AssetRepairTool.EditorTools
{
    /// <summary>
    /// 天空盒模块代表性自测：正常六面 / 缺面 / 命名与格式一致性 / 尺寸一致性 /
    /// 结构损坏 / 标准化另存前后 / 原始文件保护 / 异常处理。夹具在临时目录生成，不污染仓库。
    /// </summary>
    public static partial class ReaderSelfTest
    {
        public static void TestSkyboxModule()
        {
            string root = Path.Combine(Path.GetTempPath(), "art-skybox-test-" + Guid.NewGuid().ToString("N"));
            string src = Path.Combine(root, "src");
            string outDir = Path.Combine(root, "out");
            try
            {
                Directory.CreateDirectory(src);
                Directory.CreateDirectory(outDir);
                byte[] png = File.ReadAllBytes(Path.Combine(_dir, "img_png_640x360.png"));
                byte[] garbage = System.Text.Encoding.ASCII.GetBytes("TRAILING-GARBAGE-1234567890");
                string[] names = { "sky_px.png", "sky_nx.png", "sky_py.png", "sky_ny.png", "sky_pz.png", "sky_nz.png" };

                // ---------- 1. 面识别与正常六面 ----------
                Check(SkyboxInspector.FaceKeyFor("sky_px.png") == "px" &&
                      SkyboxInspector.FaceKeyFor("cube_+x.png") == "px" &&
                      SkyboxInspector.FaceKeyFor("sky_right.png") == "px" &&
                      SkyboxInspector.FaceKeyFor("sky_top.png") == "py" &&
                      SkyboxInspector.FaceKeyFor("sky_back.png") == "nz" &&
                      SkyboxInspector.FaceKeyFor("sky_center.png") == "",
                      "SKY 常见六面命名约定识别正确");
                List<AssetItem> normal = SkyMakeSet(src, png, names);
                SkyboxReport ok = SkyboxInspector.Inspect(normal);
                Check(ok.IsReady && ok.ErrorCount == 0 && ok.Faces.Count == 6,
                    "SKY 正常六面检查通过且六面齐全");
                Check(ok.CountOf("skybox_not_square") == 1,
                    "SKY 非正方形贴图给出警告但不阻止另存");
                Check(SkyboxInspector.Inspect(null).CountOf("skybox_no_files") == 1,
                    "SKY 空列表返回明确错误且不抛异常");

                // ---------- 2. 数量 / 命名 / 重复面 ----------
                SkyboxReport missing = SkyboxInspector.Inspect(SkyMakeSet(Path.Combine(root, "m"), png,
                    new[] { "sky_px.png", "sky_nx.png", "sky_py.png", "sky_ny.png", "sky_pz.png" }));
                Check(missing.CountOf("skybox_face_count") == 1 && missing.CountOf("skybox_missing_face") == 1,
                    "SKY 缺面应报告数量错误与具体缺失面");
                SkyboxReport unknown = SkyboxInspector.Inspect(SkyMakeSet(Path.Combine(root, "u"), png,
                    new[] { "sky_center.png", "sky_nx.png", "sky_py.png", "sky_ny.png", "sky_pz.png", "sky_nz.png" }));
                Check(unknown.CountOf("skybox_unknown_face") == 1 && unknown.CountOf("skybox_missing_face") == 1,
                    "SKY 无法识别的面名只检测、不猜测归属");
                SkyboxReport duplicate = SkyboxInspector.Inspect(SkyMakeSet(Path.Combine(root, "d"), png,
                    new[] { "sky_px.png", "sky_right.png", "sky_py.png", "sky_ny.png", "sky_pz.png", "sky_nz.png" }));
                Check(duplicate.CountOf("skybox_duplicate_face") == 1,
                    "SKY 同一面出现多个文件应阻止另存");

                // ---------- 3. 格式 / 尺寸 / 结构一致性 ----------
                string mixedDir = Path.Combine(root, "mix");
                var mixedNames = (string[])names.Clone();
                mixedNames[0] = "sky_px.bmp";
                List<AssetItem> mixedItems = SkyMakeSet(mixedDir, png, mixedNames);
                Check(SkyboxInspector.Inspect(mixedItems).CountOf("skybox_mixed_formats") == 1,
                    "SKY 六面格式不一致应被检出");

                string sizeDir = Path.Combine(root, "size");
                List<AssetItem> sizeItems = SkyMakeSet(sizeDir, png, names);
                byte[] resized = (byte[])png.Clone();
                resized[19] = (byte)(resized[19] + 1); // IHDR 宽度字段（大端）改 1 像素
                File.WriteAllBytes(Path.Combine(sizeDir, "sky_nz.png"), resized);
                SkyboxReport sizeReport = SkyboxInspector.Inspect(SkyItemsOf(sizeDir, names));
                Check(sizeReport.CountOf("skybox_size_mismatch") == 1,
                    "SKY 六面尺寸不一致应被检出");

                string brokenDir = Path.Combine(root, "broken");
                List<AssetItem> brokenItems = SkyMakeSet(brokenDir, png, names);
                File.WriteAllBytes(Path.Combine(brokenDir, "sky_py.png"), ImgTake(png, 40));
                SkyboxReport broken = SkyboxInspector.Inspect(SkyItemsOf(brokenDir, names));
                Check(broken.CountOf("skybox_face_structure_error") == 1,
                    "SKY 某一面结构损坏应复用图片解析器检出");

                // ---------- 4. 服务：预览、执行、源保护 ----------
                var logging = new LoggingService();
                var recheck = new AssetFileRecheckService();
                var gate = new AssetTaskGate(logging, recheck);
                var service = new SkyboxRepairService(logging, gate, recheck, ImageRepairRuleRegistry.CreateDefault());
                Check(service.Inspect(normal).IsReady, "SKY 检测服务正常六面就绪");

                Check(service.BuildPreview(normal, string.Empty).Status == SkyboxRepairStatus.OutputPathInvalid,
                    "SKY 未选择输出目录时应阻止预览");
                Check(service.BuildPreview(normal, src).Status == SkyboxRepairStatus.OutputPathInvalid,
                    "SKY 输出目录与源目录相同时应阻止");
                Check(service.BuildPreview(SkyItemsOf(Path.Combine(root, "m"),
                    new[] { "sky_px.png", "sky_nx.png", "sky_py.png", "sky_ny.png", "sky_pz.png" }), outDir)
                    .Status == SkyboxRepairStatus.UnrepairableIssues,
                    "SKY 六面不完整时禁止另存");

                // 一面带无效尾部：标准化另存时应用图片模块的安全尾部清理规则。
                string tailDir = Path.Combine(root, "tail");
                List<AssetItem> tailItems = SkyMakeSet(tailDir, png, names);
                string tailFace = Path.Combine(tailDir, "sky_nz.png");
                File.WriteAllBytes(tailFace, ImgConcat(png, garbage));
                tailItems = SkyItemsOf(tailDir, names);
                string beforeTailHash = ImageRepairService.ComputeSha256(tailFace);
                SkyboxRepairPreview preview = service.BuildPreview(tailItems, outDir);
                Check(preview.CanExecute && preview.OutputFiles.Count == 6 && preview.PlannedRules.Count == 1,
                    "SKY 有效预览就绪并计划 1 条安全结构规则");
                Check(preview.PlannedRules.Count == 1 && preview.PlannedRules[0].Contains("清理 PNG 尾部数据"),
                    "SKY 复用图片模块的 PNG 尾部清理规则");
                Check(ImageRepairService.ComputeSha256(tailFace) == beforeTailHash,
                    "SKY 预览阶段不得修改任何源贴图");

                SkyboxRepairResult result = service.Execute(tailItems, outDir);
                Check(result.Success && result.SourceUnchanged && result.OutputReinspectionPassed &&
                      result.OutputPayloadEquivalent && result.OutputFiles.Count == 6,
                    "SKY 标准化另存成功并通过写后重新检测/载荷等价/源保护");
                Check(ImageRepairService.ComputeSha256(tailFace) == beforeTailHash,
                    "SKY 执行后源贴图 SHA-256 不变");
                for (int i = 0; i < SkyboxInspector.FaceKeys.Length; i++)
                {
                    string target = Path.Combine(outDir, SkyboxInspector.FaceKeys[i] + ".png");
                    Check(File.Exists(target) && ImageStructureParser.Parse(File.ReadAllBytes(target), "png").Report.ErrorCount == 0,
                        "SKY 输出面 " + SkyboxInspector.FaceKeys[i] + " 结构检测通过");
                }
                Check(new FileInfo(Path.Combine(outDir, "nz.png")).Length == png.Length,
                    "SKY 输出面尾部垃圾已被清理且未重新编码图像内容");
                Check(service.Execute(tailItems, outDir).Status == SkyboxRepairStatus.OutputFileExists,
                    "SKY 输出已存在时必须阻止且不得覆盖");
                Check(ImageRepairService.ComputeSha256(Path.Combine(outDir, "nz.png")) == ImageRepairService.ComputeSha256(png),
                    "SKY 拒绝覆盖后原有输出保持完好");

                // ---------- 5. 异常处理 ----------
                string goneDir = Path.Combine(root, "gone");
                List<AssetItem> goneItems = SkyMakeSet(goneDir, png, names);
                File.Delete(Path.Combine(goneDir, "sky_px.png"));
                Check(service.BuildPreview(goneItems, outDir).Status == SkyboxRepairStatus.FileCheckFailed,
                    "SKY 导入后源贴图消失应返回复检失败");
                string hugeDir = Path.Combine(root, "huge");
                List<AssetItem> hugeItems = SkyMakeSet(hugeDir, png, names);
                string huge = Path.Combine(hugeDir, "sky_nz.png");
                using (var fs = new FileStream(huge, FileMode.Create, FileAccess.Write))
                    fs.SetLength(SkyboxInspector.MaxFaceBytes + 1);
                Check(service.BuildPreview(SkyItemsOf(hugeDir, names), outDir).Status == SkyboxRepairStatus.LimitExceeded,
                    "SKY 单面超过 64 MB 上限应安全返回");
            }
            catch (Exception ex)
            {
                Check(false, "SKY 测试执行异常：" + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch (Exception ex) { Debug.LogWarning("[ReaderSelfTest] 天空盒模块临时目录清理失败：" + ex.Message); }
            }
        }

        private static List<AssetItem> SkyMakeSet(string dir, byte[] png, string[] names)
        {
            Directory.CreateDirectory(dir);
            for (int i = 0; i < names.Length; i++) Write(dir, names[i], png);
            return SkyItemsOf(dir, names);
        }

        private static List<AssetItem> SkyItemsOf(string dir, string[] names)
        {
            var items = new List<AssetItem>();
            for (int i = 0; i < names.Length; i++) items.Add(SkyItem(Path.Combine(dir, names[i])));
            return items;
        }

        private static AssetItem SkyItem(string path)
        {
            AssetFileSnapshots.TryCapture(path, true, out AssetFileSnapshot snapshot, out _);
            long size = File.Exists(path) ? new FileInfo(path).Length : 0;
            string format = (Path.GetExtension(path) ?? string.Empty).TrimStart('.').ToUpperInvariant();
            return new AssetItem(ModuleType.Skybox, Path.GetFileName(path), Path.GetFullPath(path),
                Path.GetExtension(path), size, AssetImportStatus.Ready,
                new SkyboxAssetInfo(string.IsNullOrEmpty(format) ? "未知" : format),
                null, null, null, snapshot);
        }
    }
}
