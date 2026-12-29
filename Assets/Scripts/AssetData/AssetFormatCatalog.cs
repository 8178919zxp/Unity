using System;
using System.Collections.Generic;
using AssetRepairTool.Core;
using AssetRepairTool.Platform;

namespace AssetRepairTool.AssetData
{
    /// <summary>
    /// 各模块支持的素材格式目录，集中维护扩展名、格式显示名、文件选择过滤器文案。
    /// 本阶段只声明“格式识别范围”，是否解析文件内容由后续信息读取器负责。
    /// </summary>
    public static class AssetFormatCatalog
    {
        private static readonly Dictionary<ModuleType, AssetFormatInfo[]> Formats =
            new Dictionary<ModuleType, AssetFormatInfo[]>
            {
                {
                    ModuleType.Model3D, new[]
                    {
                        new AssetFormatInfo(".fbx", "FBX"),
                        new AssetFormatInfo(".obj", "OBJ"),
                        new AssetFormatInfo(".glb", "GLB"),
                        new AssetFormatInfo(".dae", "DAE")
                    }
                },
                {
                    ModuleType.Audio, new[]
                    {
                        new AssetFormatInfo(".wav", "WAV"),
                        new AssetFormatInfo(".mp3", "MP3"),
                        new AssetFormatInfo(".ogg", "OGG"),
                        new AssetFormatInfo(".flac", "FLAC")
                    }
                },
                {
                    ModuleType.Image, new[]
                    {
                        new AssetFormatInfo(".png", "PNG"),
                        new AssetFormatInfo(".jpg", "JPG"),
                        new AssetFormatInfo(".jpeg", "JPG"),
                        new AssetFormatInfo(".bmp", "BMP")
                    }
                },
                {
                    ModuleType.Skybox, new[]
                    {
                        new AssetFormatInfo(".png", "PNG"),
                        new AssetFormatInfo(".jpg", "JPG"),
                        new AssetFormatInfo(".jpeg", "JPG"),
                        new AssetFormatInfo(".bmp", "BMP")
                    }
                }
            };

        private static readonly Dictionary<ModuleType, Dictionary<string, AssetFormatInfo>> Lookup = BuildLookup();

        private static readonly Dictionary<ModuleType, string> ModuleDisplayNames =
            new Dictionary<ModuleType, string>
            {
                { ModuleType.Model3D, "3D 模型" },
                { ModuleType.Audio, "音频处理" },
                { ModuleType.Image, "图片处理" },
                { ModuleType.Skybox, "天空盒处理" }
            };

        private static readonly Dictionary<ModuleType, string> PickerTitles =
            new Dictionary<ModuleType, string>
            {
                { ModuleType.Model3D, "选择 3D 模型文件" },
                { ModuleType.Audio, "选择音频文件" },
                { ModuleType.Image, "选择图片文件" },
                { ModuleType.Skybox, "选择天空盒文件" }
            };

        private static readonly Dictionary<ModuleType, string> ItemLabels =
            new Dictionary<ModuleType, string>
            {
                { ModuleType.Model3D, "模型文件" },
                { ModuleType.Audio, "音频文件" },
                { ModuleType.Image, "图片文件" },
                { ModuleType.Skybox, "天空盒文件" }
            };

        private static Dictionary<ModuleType, Dictionary<string, AssetFormatInfo>> BuildLookup()
        {
            var result = new Dictionary<ModuleType, Dictionary<string, AssetFormatInfo>>();
            foreach (var pair in Formats)
            {
                var map = new Dictionary<string, AssetFormatInfo>(StringComparer.OrdinalIgnoreCase);
                foreach (AssetFormatInfo info in pair.Value)
                {
                    map[info.Extension] = info;
                }

                result[pair.Key] = map;
            }

            return result;
        }

        /// <summary>规范化扩展名："PNG" / ".PNG" → ".png"。</summary>
        public static string NormalizeExtension(string extension)
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                return string.Empty;
            }

            string normalized = extension.Trim().ToLowerInvariant();
            if (!normalized.StartsWith(".", StringComparison.Ordinal))
            {
                normalized = "." + normalized;
            }

            return normalized;
        }

        /// <summary>获取模块支持的全部格式。</summary>
        public static IReadOnlyList<AssetFormatInfo> GetFormats(ModuleType moduleType)
        {
            if (!Formats.TryGetValue(moduleType, out AssetFormatInfo[] list))
            {
                throw new ArgumentOutOfRangeException(nameof(moduleType), $"未知模块类型：{moduleType}");
            }

            return list;
        }

        /// <summary>按扩展名查找格式（大小写不敏感，可传 "png" 或 ".PNG"）。</summary>
        public static bool TryGetFormat(ModuleType moduleType, string extension, out AssetFormatInfo format)
        {
            format = null;
            if (Lookup.TryGetValue(moduleType, out Dictionary<string, AssetFormatInfo> map))
            {
                string normalized = NormalizeExtension(extension);
                if (normalized.Length > 0 && map.TryGetValue(normalized, out format))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>按文件路径的扩展名查找格式。</summary>
        public static bool TryGetFormatByPath(ModuleType moduleType, string filePath, out AssetFormatInfo format)
        {
            format = null;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return false;
            }

            string extension;
            try
            {
                extension = System.IO.Path.GetExtension(filePath);
            }
            catch (ArgumentException)
            {
                return false;
            }

            return TryGetFormat(moduleType, extension, out format);
        }

        /// <summary>模块简称，例如 "3D 模型"，用于界面和日志类型列。</summary>
        public static string GetModuleDisplayName(ModuleType moduleType)
        {
            return ModuleDisplayNames.TryGetValue(moduleType, out string name) ? name : moduleType.ToString();
        }

        /// <summary>导入按钮 / 对话框使用的对象名称，例如 "模型文件"。</summary>
        public static string GetItemLabel(ModuleType moduleType)
        {
            return ItemLabels.TryGetValue(moduleType, out string label) ? label : "素材文件";
        }

        /// <summary>文件选择对话框标题。</summary>
        public static string GetPickerTitle(ModuleType moduleType)
        {
            return PickerTitles.TryGetValue(moduleType, out string title) ? title : "选择文件";
        }

        /// <summary>支持扩展名的展示文本，例如 ".fbx / .obj / .glb / .dae"。</summary>
        public static string GetSupportedExtensionsText(ModuleType moduleType)
        {
            var parts = new List<string>();
            foreach (AssetFormatInfo info in GetFormats(moduleType))
            {
                parts.Add(info.Extension);
            }

            return string.Join(" / ", parts);
        }

        /// <summary>支持格式显示名的展示文本，例如 "FBX / OBJ / GLB / DAE"。</summary>
        public static string GetSupportedFormatNamesText(ModuleType moduleType)
        {
            var parts = new List<string>();
            foreach (AssetFormatInfo info in GetFormats(moduleType))
            {
                parts.Add(info.DisplayName);
            }

            return string.Join(" / ", parts);
        }

        /// <summary>
        /// 构建文件对话框过滤器：首选当前模块支持格式，第二项“所有文件 (*.*)”
        /// 允许用户选择不支持的文件，从而得到明确的错误提示。
        /// </summary>
        public static List<FileFilter> BuildFileFilters(ModuleType moduleType, bool includeAllFiles = true)
        {
            IReadOnlyList<AssetFormatInfo> formats = GetFormats(moduleType);
            var patterns = new string[formats.Count];
            var descriptionParts = new List<string>(formats.Count);
            for (int i = 0; i < formats.Count; i++)
            {
                patterns[i] = formats[i].Pattern;
                descriptionParts.Add(formats[i].Pattern);
            }

            string description = $"{GetModuleDisplayName(moduleType)}文件 ({string.Join(";", descriptionParts)})";
            var filters = new List<FileFilter>
            {
                new FileFilter(description, patterns)
            };

            if (includeAllFiles)
            {
                filters.Add(new FileFilter("所有文件 (*.*)", "*.*"));
            }

            return filters;
        }
    }
}
