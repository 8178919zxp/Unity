using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AssetRepairTool.AssetData;
using AssetRepairTool.Images;
using AssetRepairTool.Import;

namespace AssetRepairTool.Skybox
{
    public enum SkyboxIssueSeverity { Warning = 1, Error = 2 }

    public sealed class SkyboxIssue
    {
        public SkyboxIssue(SkyboxIssueSeverity severity, string code, string message, string location)
        {
            Severity = severity;
            Code = code ?? string.Empty;
            Message = message ?? string.Empty;
            Location = location ?? string.Empty;
        }
        public SkyboxIssueSeverity Severity { get; }
        public string Code { get; }
        public string Message { get; }
        public string Location { get; }
        public string SeverityText => Severity == SkyboxIssueSeverity.Error ? "Error" : "Warning";
    }

    /// <summary>一个已识别的立方体面：只记录只读检查结果，不持有文件字节。</summary>
    public sealed class SkyboxFace
    {
        public string Key { get; set; }
        public string Label { get; set; }
        public AssetItem Item { get; set; }
        public string FormatId { get; set; }
        public string Extension { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool SizeKnown { get; set; }
        public ImageInspectionReport StructureReport { get; set; }
        public string OutputFileName { get; set; }
    }

    public sealed class SkyboxReport
    {
        public SkyboxReport(IReadOnlyList<SkyboxIssue> issues, IReadOnlyList<SkyboxFace> faces)
        {
            Issues = issues ?? Array.Empty<SkyboxIssue>();
            Faces = faces ?? Array.Empty<SkyboxFace>();
            int e = 0, w = 0;
            for (int i = 0; i < Issues.Count; i++)
            {
                if (Issues[i].Severity == SkyboxIssueSeverity.Error) e++;
                else w++;
            }
            ErrorCount = e;
            WarningCount = w;
            Summary = e > 0 ? $"发现 {e} 个错误、{w} 个警告；六面集合尚不可用于标准化另存。"
                : w > 0 ? $"六面检查通过，存在 {w} 个警告。" : "六面检查通过，未发现问题。";
        }
        public IReadOnlyList<SkyboxIssue> Issues { get; }
        public IReadOnlyList<SkyboxFace> Faces { get; }
        public int ErrorCount { get; }
        public int WarningCount { get; }
        public string Summary { get; }
        public bool IsReady => ErrorCount == 0 && Faces.Count == 6;
        public int CountOf(string code)
        {
            int count = 0;
            for (int i = 0; i < Issues.Count; i++) if (Issues[i].Code == code) count++;
            return count;
        }
    }

    /// <summary>
    /// 六面天空盒只读检查：面命名识别、数量 / 格式 / 尺寸一致性、以及复用图片模块解析器的结构检测。
    /// 不解码像素、不重编码、不修改任何文件；尺寸由现有 ImageHeaderReader 只读读取。
    /// </summary>
    public static class SkyboxInspector
    {
        public const long MaxFaceBytes = 64L * 1024 * 1024;
        public const int ExpectedFaceCount = 6;

        public static readonly string[] FaceKeys = { "px", "nx", "py", "ny", "pz", "nz" };
        private static readonly string[] FaceLabels = { "+X 右", "-X 左", "+Y 上", "-Y 下", "+Z 前", "-Z 后" };

        // 常见天空盒六面命名约定；按分隔符切分后做整词匹配，避免子串误判。
        private static readonly string[][] FaceTokens =
        {
            new[] { "px", "posx", "positivex", "right", "r" },
            new[] { "nx", "negx", "negativex", "left", "l" },
            new[] { "py", "posy", "positivey", "top", "up", "u" },
            new[] { "ny", "negy", "negativey", "bottom", "down", "d" },
            new[] { "pz", "posz", "positivez", "front", "f" },
            new[] { "nz", "negz", "negativez", "back", "b" }
        };

        public static string LabelOf(string key)
        {
            for (int i = 0; i < FaceKeys.Length; i++) if (FaceKeys[i] == key) return FaceLabels[i];
            return key;
        }

        /// <summary>把文件名归一化为 "_token_token_" 形式，+x/-x 等缩写映射为 px/nx。</summary>
        private static string Normalize(string stem)
        {
            string s = (stem ?? string.Empty).ToLowerInvariant();
            s = s.Replace("+x", "px").Replace("-x", "nx")
                 .Replace("+y", "py").Replace("-y", "ny")
                 .Replace("+z", "pz").Replace("-z", "nz");
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('_');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool alnum = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
                sb.Append(alnum ? c : '_');
            }
            sb.Append('_');
            return sb.ToString();
        }

        /// <summary>按常见约定返回面标识；无法识别时返回空串。</summary>
        public static string FaceKeyFor(string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName ?? string.Empty);
            string normalized = Normalize(stem);
            for (int i = 0; i < FaceKeys.Length; i++)
            {
                for (int t = 0; t < FaceTokens[i].Length; t++)
                {
                    if (normalized.Contains("_" + FaceTokens[i][t] + "_")) return FaceKeys[i];
                }
            }
            return string.Empty;
        }

        public static SkyboxReport Inspect(IReadOnlyList<AssetItem> items)
        {
            var issues = new List<SkyboxIssue>();
            var faces = new List<SkyboxFace>();
            if (items == null || items.Count == 0)
            {
                issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_no_files",
                    "尚未导入天空盒贴图，请先导入六面图片文件。", "文件列表"));
                return new SkyboxReport(issues, faces);
            }

            var matched = new Dictionary<string, List<AssetItem>>(StringComparer.Ordinal);
            for (int i = 0; i < FaceKeys.Length; i++) matched[FaceKeys[i]] = new List<AssetItem>();
            var unknown = new List<string>();
            for (int i = 0; i < items.Count; i++)
            {
                AssetItem item = items[i];
                if (item == null) continue;
                string key = FaceKeyFor(item.FileName);
                if (string.IsNullOrEmpty(key)) unknown.Add(item.FileName);
                else matched[key].Add(item);
            }

            if (items.Count != ExpectedFaceCount)
                issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_face_count",
                    $"六面天空盒需要 {ExpectedFaceCount} 个贴图文件，当前导入 {items.Count} 个。", "文件列表"));
            if (unknown.Count > 0)
                issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_unknown_face",
                    "以下文件名无法识别所属面（支持 px/nx/py/ny/pz/nz、right/left/top/bottom/front/back 等常见命名）："
                    + string.Join("、", unknown), "文件列表"));

            var missing = new List<string>();
            var duplicated = new List<string>();
            for (int i = 0; i < FaceKeys.Length; i++)
            {
                string key = FaceKeys[i];
                if (matched[key].Count == 0) missing.Add(LabelOf(key) + "(" + key + ")");
                else if (matched[key].Count > 1) duplicated.Add(LabelOf(key) + "(" + key + ")");
            }
            if (missing.Count > 0)
                issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_missing_face",
                    "缺少以下面：" + string.Join("、", missing), "文件列表"));
            if (duplicated.Count > 0)
                issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_duplicate_face",
                    "以下面出现多个文件，无法确定使用哪一个：" + string.Join("、", duplicated), "文件列表"));

            // 逐面只读检查：格式、尺寸、图片结构。
            for (int i = 0; i < FaceKeys.Length; i++)
            {
                string key = FaceKeys[i];
                if (matched[key].Count == 0) continue;
                AssetItem item = matched[key][0];
                var face = new SkyboxFace
                {
                    Key = key,
                    Label = LabelOf(key),
                    Item = item,
                    Extension = (item.Extension ?? string.Empty).ToLowerInvariant(),
                    FormatId = ImageStructureParser.FormatIdForExtension(item.Extension)
                };
                faces.Add(face);
                string location = face.Label + " · " + item.FileName;

                if (string.IsNullOrEmpty(face.FormatId))
                {
                    issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_unsupported_format",
                        $"不支持的贴图格式 {face.Extension}；仅支持 .png / .jpg / .jpeg / .bmp。", location));
                    continue;
                }
                face.OutputFileName = key + face.Extension;

                long length;
                try { length = new FileInfo(item.FullPath).Length; }
                catch (Exception ex)
                {
                    issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_face_unreadable",
                        $"无法读取文件：{ex.GetType().Name}: {ex.Message}", location));
                    continue;
                }
                if (length <= 0 || length > MaxFaceBytes)
                {
                    issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_face_size_limit",
                        length <= 0 ? "文件为空（0 字节）。" : $"文件超过单面 64 MB 上限（{length} 字节）。", location));
                    continue;
                }

                ImageHeaderResult header = ImageHeaderReader.Read(item.FullPath, item.Extension);
                if (!header.Success)
                {
                    issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_header_unreadable",
                        $"无法读取图片尺寸：{header.ErrorMessage}", location));
                }
                else
                {
                    face.Width = header.Width;
                    face.Height = header.Height;
                    face.SizeKnown = true;
                }

                byte[] bytes;
                try { bytes = File.ReadAllBytes(item.FullPath); }
                catch (Exception ex)
                {
                    issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_face_unreadable",
                        $"无法读取文件内容：{ex.GetType().Name}: {ex.Message}", location));
                    continue;
                }
                ImageInspectionReport report = ImageStructureParser.Parse(bytes, face.FormatId).Report;
                face.StructureReport = report;
                if (report.ErrorCount > 0)
                    issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_face_structure_error",
                        $"图片结构检测发现 {report.ErrorCount} 个错误：{report.Summary} 此类问题不自动恢复丢失内容。", location));
                else if (report.WarningCount > 0)
                {
                    bool fixable = false;
                    for (int j = 0; j < report.Issues.Count; j++)
                        if (report.Issues[j].Disposition == ImageRepairDisposition.AutoRepairable) fixable = true;
                    issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Warning, "skybox_face_structure_warning",
                        $"图片结构检测发现 {report.WarningCount} 个警告：{report.Summary}"
                        + (fixable ? " 其中安全的结构问题可在标准化另存时一并处理。" : " 该类问题只检测，不自动修复。"), location));
                }
            }

            // 一致性检查：同一格式、同一尺寸、建议正方形。
            var formats = new HashSet<string>(StringComparer.Ordinal);
            int refWidth = -1, refHeight = -1;
            bool sizeMismatch = false;
            for (int i = 0; i < faces.Count; i++)
            {
                SkyboxFace face = faces[i];
                if (!string.IsNullOrEmpty(face.FormatId)) formats.Add(face.FormatId);
                if (!face.SizeKnown) continue;
                if (refWidth < 0) { refWidth = face.Width; refHeight = face.Height; }
                else if (face.Width != refWidth || face.Height != refHeight) sizeMismatch = true;
            }
            if (formats.Count > 1)
                issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_mixed_formats",
                    "六面贴图格式不一致（" + string.Join("、", formats) + "）；标准立方体贴图要求六面格式相同。", "六面一致性"));
            if (sizeMismatch)
                issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Error, "skybox_size_mismatch",
                    "六面贴图尺寸不一致；检测到至少两种不同的宽高组合。", "六面一致性"));
            if (refWidth > 0 && refHeight > 0 && refWidth != refHeight)
                issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Warning, "skybox_not_square",
                    $"六面尺寸为 {refWidth}×{refHeight}，非正方形；Unity 立方体贴图通常要求正方形贴图。", "六面一致性"));
            if (refWidth > 0 && refHeight > 0 && (refWidth < 16 || refHeight < 16))
                issues.Add(new SkyboxIssue(SkyboxIssueSeverity.Warning, "skybox_low_resolution",
                    $"贴图分辨率较低（{refWidth}×{refHeight}），仅提示不自动放大。", "六面一致性"));

            return new SkyboxReport(issues, faces);
        }
    }
}
