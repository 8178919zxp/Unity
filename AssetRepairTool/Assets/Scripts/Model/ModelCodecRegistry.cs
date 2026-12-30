using System;
using System.Collections.Generic;
using System.IO;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型编解码器注册表：按格式 ID 与扩展名查找编解码器，并在调用时校验能力声明、捕获编解码器异常。
    /// 注册规则：
    /// - 每个 FormatId 只能注册一次，重复注册抛出 InvalidOperationException（不静默覆盖）；
    /// - 每个扩展名只能归属一个编解码器，冲突时抛出 InvalidOperationException；
    /// - 注册校验全部通过后才写入内部索引，失败时注册表保持原状。
    /// 本类不实现任何格式解析；具体编解码器由后续步骤（S2 起）注册。
    /// </summary>
    public sealed class ModelCodecRegistry
    {
        private readonly Dictionary<string, IModelCodec> _byFormatId =
            new Dictionary<string, IModelCodec>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, IModelCodec> _byExtension =
            new Dictionary<string, IModelCodec>(StringComparer.OrdinalIgnoreCase);

        private readonly List<IModelCodec> _codecs = new List<IModelCodec>();
        private readonly IReadOnlyList<IModelCodec> _readOnlyCodecs;

        public ModelCodecRegistry()
        {
            _readOnlyCodecs = _codecs.AsReadOnly();
        }

        /// <summary>已注册的编解码器数量。</summary>
        public int Count => _codecs.Count;

        /// <summary>已注册编解码器的只读列表（按注册顺序）。</summary>
        public IReadOnlyList<IModelCodec> Codecs => _readOnlyCodecs;

        /// <summary>
        /// 注册一个模型编解码器。校验失败会抛出异常且不改变注册表：
        /// ArgumentNullException（codec 为 null）、ArgumentException（FormatId/扩展名非法或未声明能力）、
        /// InvalidOperationException（FormatId 或扩展名已被占用）。
        /// </summary>
        public void Register(IModelCodec codec)
        {
            if (codec == null)
            {
                throw new ArgumentNullException(nameof(codec));
            }

            string formatId = NormalizeFormatId(codec.FormatId);
            if (formatId.Length == 0)
            {
                throw new ArgumentException("模型编解码器的 FormatId 不能为空，且只能包含字母、数字、下划线或连字符。", nameof(codec));
            }

            if (_byFormatId.ContainsKey(formatId))
            {
                throw new InvalidOperationException($"格式 ID「{formatId}」已注册模型编解码器，不能重复注册。");
            }

            if (codec.Capabilities == ModelCapabilities.None)
            {
                throw new ArgumentException($"格式「{formatId}」的编解码器必须至少声明一项能力（Capabilities 不能为 None）。", nameof(codec));
            }

            IReadOnlyList<string> rawExtensions = codec.Extensions;
            if (rawExtensions == null || rawExtensions.Count == 0)
            {
                throw new ArgumentException($"格式「{formatId}」的编解码器必须至少声明一个扩展名。", nameof(codec));
            }

            // 先完整校验所有扩展名，确认无冲突后再一次性写入索引，保证注册失败不会留下半注册状态。
            var normalizedExtensions = new List<string>();
            for (int i = 0; i < rawExtensions.Count; i++)
            {
                string raw = rawExtensions[i];
                string extension = NormalizeExtension(raw);
                if (extension.Length == 0)
                {
                    throw new ArgumentException($"格式「{formatId}」的编解码器声明了非法扩展名：{raw ?? "(null)"}。", nameof(codec));
                }

                if (normalizedExtensions.Contains(extension))
                {
                    throw new ArgumentException($"格式「{formatId}」的编解码器重复声明扩展名「{extension}」。", nameof(codec));
                }

                if (_byExtension.TryGetValue(extension, out IModelCodec existing))
                {
                    throw new InvalidOperationException(
                        $"扩展名「{extension}」已由格式「{existing.FormatId}」的编解码器注册，不能再分配给格式「{formatId}」。");
                }

                normalizedExtensions.Add(extension);
            }

            _byFormatId[formatId] = codec;
            _codecs.Add(codec);
            for (int i = 0; i < normalizedExtensions.Count; i++)
            {
                _byExtension[normalizedExtensions[i]] = codec;
            }
        }

        /// <summary>按格式 ID 查找（大小写不敏感，兼容带点写法如 ".obj"）。</summary>
        public bool TryGetByFormatId(string formatId, out IModelCodec codec)
        {
            string normalized = NormalizeFormatId(formatId);
            if (normalized.Length == 0)
            {
                codec = null;
                return false;
            }

            return _byFormatId.TryGetValue(normalized, out codec);
        }

        /// <summary>按扩展名查找（大小写不敏感，兼容不带点写法如 "obj"）。</summary>
        public bool TryGetByExtension(string extension, out IModelCodec codec)
        {
            string normalized = NormalizeExtension(extension);
            if (normalized.Length == 0)
            {
                codec = null;
                return false;
            }

            return _byExtension.TryGetValue(normalized, out codec);
        }

        /// <summary>
        /// 按输入文件扩展名分派读取。未注册格式返回 UnsupportedFormat；
        /// 未声明 Read 能力返回 UnsupportedCapability；编解码器抛异常/返回 null 由本方法兜底为 UnexpectedError。
        /// </summary>
        public ModelReadResult Read(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return ModelReadResult.Failed(ModelErrorCode.InvalidPath, "模型文件路径为空。");
            }

            if (!TryGetExtension(fullPath, out string extension))
            {
                return ModelReadResult.Failed(ModelErrorCode.InvalidPath, $"无法从路径解析出有效的文件扩展名：{fullPath}");
            }

            if (!_byExtension.TryGetValue(extension, out IModelCodec codec))
            {
                return ModelReadResult.Failed(ModelErrorCode.UnsupportedFormat, $"未注册支持格式「{extension}」的模型编解码器。");
            }

            if (!codec.Capabilities.Has(ModelCapabilities.Read) || !codec.CanRead(extension))
            {
                return ModelReadResult.Failed(
                    ModelErrorCode.UnsupportedCapability,
                    $"格式「{codec.FormatId}」的编解码器未声明读取能力或不支持扩展名「{extension}」。");
            }

            try
            {
                ModelReadResult result = codec.Read(fullPath);
                if (result == null)
                {
                    return ModelReadResult.Failed(
                        ModelErrorCode.UnexpectedError,
                        $"格式「{codec.FormatId}」的编解码器未返回读取结果。");
                }

                return result;
            }
            catch (Exception ex)
            {
                return ModelReadResult.Failed(
                    ModelErrorCode.UnexpectedError,
                    $"读取模型时发生异常：{ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// 按输入文件扩展名分派只读检测。未注册/未声明 Inspect 能力/异常时返回
        /// InspectionSupported=false 且带 Error 问题的报告，不能当作检测通过。
        /// </summary>
        public ModelInspectionReport Inspect(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return ModelInspectionReport.Unsupported(
                    string.Empty,
                    fullPath ?? string.Empty,
                    ModelCapabilities.None,
                    "模型文件路径为空。",
                    ModelErrorCode.InvalidPath);
            }

            if (!TryGetExtension(fullPath, out string extension))
            {
                return ModelInspectionReport.Unsupported(
                    string.Empty,
                    fullPath,
                    ModelCapabilities.None,
                    $"无法从路径解析出有效的文件扩展名：{fullPath}",
                    ModelErrorCode.InvalidPath);
            }

            if (!_byExtension.TryGetValue(extension, out IModelCodec codec))
            {
                return ModelInspectionReport.Unsupported(
                    extension.TrimStart('.'),
                    fullPath,
                    ModelCapabilities.None,
                    $"未注册支持格式「{extension}」的模型编解码器，无法检测。",
                    ModelErrorCode.UnsupportedFormat);
            }

            if (!codec.Capabilities.Has(ModelCapabilities.Inspect))
            {
                return ModelInspectionReport.Unsupported(
                    codec.FormatId,
                    fullPath,
                    codec.Capabilities,
                    $"格式「{codec.FormatId}」的编解码器未声明只读检测（Inspect）能力。",
                    ModelErrorCode.UnsupportedCapability);
            }

            try
            {
                ModelInspectionReport report = codec.Inspect(fullPath);
                if (report == null)
                {
                    return ModelInspectionReport.Unsupported(
                        codec.FormatId,
                        fullPath,
                        codec.Capabilities,
                        $"格式「{codec.FormatId}」的编解码器未返回检测报告。",
                        ModelErrorCode.UnexpectedError);
                }

                return report;
            }
            catch (Exception ex)
            {
                return ModelInspectionReport.Unsupported(
                    codec.FormatId,
                    fullPath,
                    codec.Capabilities,
                    $"检测模型时发生异常：{ex.GetType().Name}: {ex.Message}",
                    ModelErrorCode.UnexpectedError);
            }
        }

        /// <summary>
        /// 按输出文件扩展名分派写入。文档为空返回 InvalidData；输出路径非法返回 InvalidPath；
        /// 未注册格式返回 UnsupportedFormat；只读格式返回 UnsupportedCapability；
        /// 编解码器异常/返回 null 兜底为 UnexpectedError。
        /// </summary>
        public ModelWriteResult Write(ModelDocument document, string outputPath, ModelWriteOptions options = null)
        {
            if (document == null)
            {
                return ModelWriteResult.Failed(ModelErrorCode.InvalidData, "待导出的模型文档为空。");
            }

            if (string.IsNullOrWhiteSpace(outputPath))
            {
                return ModelWriteResult.Failed(ModelErrorCode.InvalidPath, "模型输出路径为空。");
            }

            if (!TryGetExtension(outputPath, out string extension))
            {
                return ModelWriteResult.Failed(ModelErrorCode.InvalidPath, $"无法从输出路径解析出有效的文件扩展名：{outputPath}");
            }

            if (!_byExtension.TryGetValue(extension, out IModelCodec codec))
            {
                return ModelWriteResult.Failed(ModelErrorCode.UnsupportedFormat, $"未注册支持导出为「{extension}」格式的模型编解码器。");
            }

            if (!codec.Capabilities.Has(ModelCapabilities.Write) || !codec.CanWrite(extension))
            {
                return ModelWriteResult.Failed(
                    ModelErrorCode.UnsupportedCapability,
                    $"格式「{codec.FormatId}」的编解码器未声明写入能力或不支持扩展名「{extension}」，不能导出该格式。");
            }

            ModelWriteOptions effectiveOptions = options ?? ModelWriteOptions.Default;
            try
            {
                ModelWriteResult result = codec.Write(document, outputPath, effectiveOptions);
                if (result == null)
                {
                    return ModelWriteResult.Failed(
                        ModelErrorCode.UnexpectedError,
                        $"格式「{codec.FormatId}」的编解码器未返回写入结果。");
                }

                return result;
            }
            catch (Exception ex)
            {
                return ModelWriteResult.Failed(
                    ModelErrorCode.UnexpectedError,
                    $"写入模型时发生异常：{ex.GetType().Name}: {ex.Message}");
            }
        }

        private static bool TryGetExtension(string path, out string extension)
        {
            extension = string.Empty;
            try
            {
                extension = NormalizeExtension(Path.GetExtension(path));
                return extension.Length > 0;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }

        private static string NormalizeFormatId(string formatId)
        {
            if (string.IsNullOrWhiteSpace(formatId))
            {
                return string.Empty;
            }

            string normalized = formatId.Trim().ToLowerInvariant();
            if (normalized.StartsWith(".", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(1);
            }

            if (normalized.Length == 0)
            {
                return string.Empty;
            }

            for (int i = 0; i < normalized.Length; i++)
            {
                char c = normalized[i];
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '-')
                {
                    return string.Empty;
                }
            }

            return normalized;
        }

        private static string NormalizeExtension(string extension)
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

            return normalized.Length > 1 ? normalized : string.Empty;
        }
    }
}
