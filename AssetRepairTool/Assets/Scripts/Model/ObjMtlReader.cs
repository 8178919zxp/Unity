using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;

namespace AssetRepairTool.Model
{
    /// <summary>最小 MTL 材质条目：仅名称与 Kd 漫反射颜色（当前 OBJ 写入器仅写出这两项）。</summary>
    public sealed class ObjMtlMaterial
    {
        public string Name { get; set; } = string.Empty;

        public ModelVector3 DiffuseColor { get; set; } = new ModelVector3(0.8f, 0.8f, 0.8f);
    }

    /// <summary>最小 MTL 文档：仅包含 newmtl 与 Kd 解析结果，按文件顺序保留。</summary>
    public sealed class ObjMtlDocument
    {
        public string SourcePath { get; set; } = string.Empty;

        public List<ObjMtlMaterial> Materials { get; } = new List<ObjMtlMaterial>();
    }

    /// <summary>最小 MTL 读取结果；失败时 Document 为 null 并给出原因与错误代码。</summary>
    public sealed class ObjMtlReadResult
    {
        private ObjMtlReadResult(bool success, ObjMtlDocument document, string errorCode, string message)
        {
            Success = success;
            Document = document;
            ErrorCode = errorCode ?? string.Empty;
            Message = message ?? string.Empty;
        }

        public bool Success { get; }

        public ObjMtlDocument Document { get; }

        public string ErrorCode { get; }

        public string Message { get; }

        public static ObjMtlReadResult Succeeded(ObjMtlDocument document)
        {
            return new ObjMtlReadResult(true, document, string.Empty, string.Empty);
        }

        public static ObjMtlReadResult Failed(string errorCode, string message)
        {
            return new ObjMtlReadResult(false, null, errorCode, message);
        }
    }

    /// <summary>
    /// 最小 MTL 读取器（严格子集）：仅支持引用式 MTL 中的
    ///   - 空行与整行 '#' 注释；
    ///   - <c>newmtl &lt;名称&gt;</c>：名称唯一、非空、不含空白/换行/'#'（可包含中文等 UTF-8 字符）；
    ///   - <c>Kd r g b</c>：3 个有限单精度浮点（InvariantCulture），每个材质必须且只能出现一次。
    /// 其余所有指令（Ka/Ks/Ke/Ns/Ni/d/Tr/illum/map_*/bump/disp/decal/refl/PBR 扩展、未知指令）、
    /// 行内注释、续行、重复材质名、重复 Kd、缺少 Kd、非法 UTF-8、NaN/Infinity 均明确报错。
    /// 仅用于只读校验，不写任何文件。
    /// </summary>
    public static class ObjMtlReader
    {
        /// <summary>单个 MTL 文件大小上限：4 MB。</summary>
        public const long MaxFileSizeBytes = 4L * 1024 * 1024;

        /// <summary>单行最大字符数上限：65536。</summary>
        public const int MaxLineLength = 64 * 1024;

        /// <summary>最大行数：200000。</summary>
        public const int MaxLineCount = 200_000;

        /// <summary>最大材质数：10000。</summary>
        public const int MaxMaterialCount = 10_000;

        private static readonly char[] WhitespaceChars = { ' ', '\t' };

        /// <summary>读取并严格校验 MTL 文件。不修改文件，不抛出异常。</summary>
        public static ObjMtlReadResult Read(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return ObjMtlReadResult.Failed("mtl_invalid_path", "MTL 文件路径为空。");
            }

            string resolvedPath;
            try
            {
                resolvedPath = Path.GetFullPath(fullPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is SecurityException)
            {
                return ObjMtlReadResult.Failed("mtl_invalid_path", $"MTL 文件路径非法：{fullPath}（{ex.Message}）");
            }

            if (Directory.Exists(resolvedPath))
            {
                return ObjMtlReadResult.Failed("mtl_unreadable", $"MTL 路径是目录：{resolvedPath}");
            }

            if (!File.Exists(resolvedPath))
            {
                return ObjMtlReadResult.Failed("mtl_not_found", $"MTL 文件不存在：{resolvedPath}");
            }

            long length;
            try
            {
                length = new FileInfo(resolvedPath).Length;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return ObjMtlReadResult.Failed("mtl_unreadable", $"无法读取 MTL 文件信息：{ex.Message}");
            }

            if (length <= 0)
            {
                return ObjMtlReadResult.Failed("mtl_empty", $"MTL 文件为空（0 字节）：{resolvedPath}");
            }

            if (length > MaxFileSizeBytes)
            {
                return ObjMtlReadResult.Failed(
                    "mtl_limit_exceeded",
                    $"MTL 文件过大：{length} 字节，超过解析上限 {MaxFileSizeBytes} 字节：{resolvedPath}");
            }

            string text;
            try
            {
                byte[] bytes = File.ReadAllBytes(resolvedPath);
                text = new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                return ObjMtlReadResult.Failed("mtl_invalid_encoding", $"MTL 文件包含无效的 UTF-8 字节序列：{ex.Message}");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return ObjMtlReadResult.Failed("mtl_unreadable", $"无法读取 MTL 文件：{ex.Message}");
            }
            catch (Exception ex)
            {
                return ObjMtlReadResult.Failed("mtl_unreadable", $"读取 MTL 文件时发生异常：{ex.GetType().Name}: {ex.Message}");
            }

            return ParseText(text, resolvedPath);
        }

        /// <summary>解析 MTL 文本（供读取与单元测试复用），执行与文件读取相同的严格规则。</summary>
        public static ObjMtlReadResult ParseText(string text, string sourcePath = "")
        {
            if (text == null)
            {
                return ObjMtlReadResult.Failed("mtl_empty", "MTL 内容为空。");
            }

            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text.Substring(1);
            }

            if (text.Length == 0)
            {
                return ObjMtlReadResult.Failed("mtl_empty", "MTL 内容为空（没有材质定义）。");
            }

            var document = new ObjMtlDocument { SourcePath = sourcePath ?? string.Empty };
            var names = new HashSet<string>(StringComparer.Ordinal);
            ObjMtlMaterial current = null;
            bool currentHasKd = false;
            int lineNumber = 0;
            int lineStart = 0;

            while (lineStart <= text.Length)
            {
                int lineEnd = text.IndexOf('\n', lineStart);
                string line;
                if (lineEnd < 0)
                {
                    line = text.Substring(lineStart);
                    lineStart = text.Length + 1;
                }
                else
                {
                    line = text.Substring(lineStart, lineEnd - lineStart);
                    lineStart = lineEnd + 1;
                }

                lineNumber++;
                if (lineNumber > MaxLineCount)
                {
                    return ObjMtlReadResult.Failed("mtl_limit_exceeded", $"MTL 行数超过上限（{MaxLineCount} 行）。");
                }

                if (line.Length > 0 && line[line.Length - 1] == '\r')
                {
                    line = line.Substring(0, line.Length - 1);
                }

                if (line.Length > MaxLineLength)
                {
                    return ObjMtlReadResult.Failed(
                        "mtl_limit_exceeded",
                        $"MTL 第 {lineNumber} 行长度超过上限（{MaxLineLength} 字符）。");
                }

                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#')
                {
                    if (lineStart > text.Length)
                    {
                        break;
                    }

                    continue;
                }

                if (trimmed.IndexOf('#') >= 0)
                {
                    return ObjMtlReadResult.Failed(
                        "mtl_invalid_format",
                        $"MTL 第 {lineNumber} 行包含 '#'：当前仅支持整行注释，不支持行内注释或名称中的 '#'。");
                }

                string[] tokens = trimmed.Split(WhitespaceChars, StringSplitOptions.RemoveEmptyEntries);
                string keyword = tokens[0];
                if (keyword == "newmtl")
                {
                    if (!currentHasKd && current != null)
                    {
                        return ObjMtlReadResult.Failed(
                            "mtl_invalid_format",
                            $"MTL 第 {lineNumber} 行：材质「{current.Name}」缺少 Kd 定义。");
                    }

                    if (tokens.Length != 2)
                    {
                        return ObjMtlReadResult.Failed(
                            "mtl_invalid_format",
                            $"MTL 第 {lineNumber} 行：newmtl 必须且只能跟一个材质名称。");
                    }

                    string name = tokens[1];
                    if (!names.Add(name))
                    {
                        return ObjMtlReadResult.Failed(
                            "mtl_invalid_format",
                            $"MTL 第 {lineNumber} 行：材质名称重复「{name}」。");
                    }

                    if (document.Materials.Count >= MaxMaterialCount)
                    {
                        return ObjMtlReadResult.Failed(
                            "mtl_limit_exceeded",
                            $"MTL 材质数量超过上限（{MaxMaterialCount}）。");
                    }

                    current = new ObjMtlMaterial { Name = name };
                    document.Materials.Add(current);
                    currentHasKd = false;
                }
                else if (keyword == "Kd")
                {
                    if (current == null)
                    {
                        return ObjMtlReadResult.Failed("mtl_invalid_format", $"MTL 第 {lineNumber} 行：Kd 出现在 newmtl 之前。");
                    }

                    if (currentHasKd)
                    {
                        return ObjMtlReadResult.Failed(
                            "mtl_invalid_format",
                            $"MTL 第 {lineNumber} 行：材质「{current.Name}」重复定义 Kd。");
                    }

                    if (tokens.Length != 4)
                    {
                        return ObjMtlReadResult.Failed(
                            "mtl_invalid_format",
                            $"MTL 第 {lineNumber} 行：Kd 需要 3 个数值。");
                    }

                    if (!TryParseFloat(tokens[1], out float r) ||
                        !TryParseFloat(tokens[2], out float g) ||
                        !TryParseFloat(tokens[3], out float b))
                    {
                        return ObjMtlReadResult.Failed(
                            "mtl_invalid_format",
                            $"MTL 第 {lineNumber} 行：Kd 包含非法数值（仅支持有限浮点数）。");
                    }

                    current.DiffuseColor = new ModelVector3(r, g, b);
                    currentHasKd = true;
                }
                else
                {
                    return ObjMtlReadResult.Failed(
                        "mtl_unsupported_directive",
                        $"MTL 第 {lineNumber} 行：不支持的指令「{keyword}」；当前仅支持 newmtl 与 Kd（不支持贴图/光照/透明度等材质属性）。");
                }

                if (lineStart > text.Length)
                {
                    break;
                }
            }

            if (current != null && !currentHasKd)
            {
                return ObjMtlReadResult.Failed(
                    "mtl_invalid_format",
                    $"MTL：材质「{current.Name}」缺少 Kd 定义。");
            }

            if (document.Materials.Count == 0)
            {
                return ObjMtlReadResult.Failed("mtl_invalid_format", "MTL 未定义任何材质（缺少 newmtl）。");
            }

            return ObjMtlReadResult.Succeeded(document);
        }

        private static bool TryParseFloat(string token, out float value)
        {
            if (!float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                value = 0f;
                return false;
            }

            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                value = 0f;
                return false;
            }

            return true;
        }
    }
}
