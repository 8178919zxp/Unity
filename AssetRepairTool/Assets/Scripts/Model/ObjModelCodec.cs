using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// OBJ 编解码器（S2）。当前实现只读解析与另存导出，不实现自动修复或 UI 接入：
    /// - Read：解析 v / vt / vn / f / o / g / mtllib / usemtl，支持正负索引与
    ///   v、v/vt、v//vn、v/vt/vn 四种面角点形式；多边形保留原始顶点数量与顺序，不三角化；
    /// - Write：另存为新文件（禁止覆盖源文件/写入源目录），输出 OBJ 与配套最简 MTL（仅 newmtl/Kd）；
    ///   正负索引在读取阶段已解析为 0 基下标，写出时统一输出正索引，不会产生索引错乱；
    /// - Inspect：在解析成功后追加只读语义检测（缺失法线/UV、退化面、重复顶点、零法线、超大坐标、未使用数据、材质/节点一致性等，见 ObjSemanticInspector）；
    /// - 未知指令忽略但按指令聚合记录警告，不静默丢弃；额外分量当前数据模型不保存时记录警告；
    /// - 资源上限（文件大小、行长度、顶点/面/节点/材质数量）超限时明确失败，不崩溃。
    /// 映射说明：所有 v/vt/vn 按源文件顺序保存在单个 ModelMesh 中（保持原始索引），
    /// o/g 映射为 ModelDocument.Hierarchy 节点，面通过 ModelFace.NodeIndex 归属当前节点；
    /// mtllib 映射为 ModelDocument.MaterialLibraryReferences（读取不解析 MTL 内容）；
    /// usemtl 映射为 ModelDocument.Materials 并以 ModelFace.MaterialIndex 引用。
    /// 导出时原 mtllib 引用不原样复制，统一由本次生成的配套 MTL 提供；纹理不解析、不复制（不声明 Textures 能力）。
    /// </summary>
    public sealed class ObjModelCodec : IModelCodec
    {
        public const string FormatIdValue = "obj";

        /// <summary>OBJ 文件大小上限：64 MB。</summary>
        public const long MaxFileSizeBytes = 64L * 1024 * 1024;

        /// <summary>单行最大字符数上限：1,048,576。</summary>
        public const int MaxLineLength = 1024 * 1024;

        public const int MaxVertexCount = 2_000_000;
        public const int MaxTexCoordCount = 2_000_000;
        public const int MaxNormalCount = 2_000_000;
        public const int MaxFaceCount = 2_000_000;
        public const int MaxVerticesPerFace = 65_536;
        public const int MaxNodeCount = 100_000;
        public const int MaxMaterialCount = 100_000;
        public const int MaxMaterialLibraryReferences = 10_000;

        /// <summary>解析阶段逐条展示的警告上限；超出后只累计实际计数与截断数，不再创建警告对象。</summary>
        public const int MaxParseWarnings = 100;

        /// <summary>未知指令按种类聚合的最大跟踪种类；超过后合并为 1 条警告，避免特制文件无限占用内存。</summary>
        private const int MaxTrackedUnknownDirectiveKinds = 1024;

        private static readonly char[] WhitespaceChars = { ' ', '\t' };
        private static readonly string[] ObjExtensions = { ".obj" };

        private static readonly ModelCapabilities ObjCapabilities =
            ModelCapabilities.Recognize |
            ModelCapabilities.Read |
            ModelCapabilities.Inspect |
            ModelCapabilities.Write |
            ModelCapabilities.Mesh |
            ModelCapabilities.Normals |
            ModelCapabilities.TexCoords |
            ModelCapabilities.Materials |
            ModelCapabilities.Hierarchy;

        public string FormatId => FormatIdValue;

        public IReadOnlyList<string> Extensions => ObjExtensions;

        public ModelCapabilities Capabilities => ObjCapabilities;

        public bool CanRead(string extension)
        {
            return ObjCapabilities.Has(ModelCapabilities.Read) && IsObjExtension(extension);
        }

        /// <summary>支持将 .obj 文档另存为新文件（不覆盖源文件、不写入源目录）。</summary>
        public bool CanWrite(string extension)
        {
            return ObjCapabilities.Has(ModelCapabilities.Write) && IsObjExtension(extension);
        }

        public ModelReadResult Read(string fullPath)
        {
            return Parse(fullPath).ReadResult;
        }

        public ModelInspectionReport Inspect(string fullPath)
        {
            ParseOutcome outcome = Parse(fullPath);
            if (outcome.Document == null || outcome.Report == null)
            {
                return outcome.Report ?? ModelInspectionReport.Unsupported(
                    FormatIdValue,
                    fullPath ?? string.Empty,
                    ObjCapabilities,
                    string.IsNullOrEmpty(outcome.ErrorMessage) ? "OBJ 检测失败。" : outcome.ErrorMessage,
                    outcome.ErrorCode == ModelErrorCode.None ? ModelErrorCode.UnexpectedError : outcome.ErrorCode,
                    "inspection_error");
            }

            // 解析成功后再执行只读语义检测（不修改文档与源文件）；Read 的报告保持解析阶段语义。
            return ObjSemanticInspector.BuildReport(outcome.Document, outcome.Report);
        }

        /// <summary>
        /// 将统一文档另存为 OBJ（文档含材质时同时生成配套 .mtl）。
        /// 不实现自动修复；不覆盖源文件/不写入源目录；默认不覆盖已存在的输出文件。
        /// </summary>
        public ModelWriteResult Write(ModelDocument document, string outputPath, ModelWriteOptions options)
        {
            return ObjWriter.Export(document, outputPath, options);
        }

        // ------------------------------------------------------------------ 解析入口与文件级检查

        private static ParseOutcome Parse(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return CreateFailure(ModelErrorCode.InvalidPath, "OBJ 文件路径为空。", string.Empty, "invalid_path");
            }

            string resolvedPath;
            try
            {
                resolvedPath = Path.GetFullPath(fullPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is SecurityException)
            {
                return CreateFailure(ModelErrorCode.InvalidPath, $"OBJ 文件路径非法：{fullPath}（{ex.Message}）", fullPath, "invalid_path");
            }

            if (Directory.Exists(resolvedPath))
            {
                return CreateFailure(ModelErrorCode.InvalidPath, $"路径是目录而不是 OBJ 文件：{resolvedPath}", resolvedPath, "invalid_path");
            }

            if (!File.Exists(resolvedPath))
            {
                return CreateFailure(ModelErrorCode.FileNotFound, $"OBJ 文件不存在：{resolvedPath}", resolvedPath, "file_not_found");
            }

            long fileSize;
            try
            {
                var fileInfo = new FileInfo(resolvedPath);
                if (!fileInfo.Exists)
                {
                    return CreateFailure(ModelErrorCode.FileNotFound, $"OBJ 文件不存在：{resolvedPath}", resolvedPath, "file_not_found");
                }

                fileSize = fileInfo.Length;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return CreateFailure(ModelErrorCode.Unreadable, $"无法读取 OBJ 文件信息：{ex.Message}", resolvedPath, "unreadable");
            }
            catch (Exception ex)
            {
                return CreateFailure(
                    ModelErrorCode.UnexpectedError,
                    $"读取 OBJ 文件信息时发生异常：{ex.GetType().Name}: {ex.Message}",
                    resolvedPath,
                    "inspection_error");
            }

            if (fileSize <= 0)
            {
                return CreateFailure(ModelErrorCode.InvalidData, $"OBJ 文件为空（0 字节）：{resolvedPath}", resolvedPath, "empty_file");
            }

            if (fileSize > MaxFileSizeBytes)
            {
                return CreateFailure(
                    ModelErrorCode.LimitExceeded,
                    $"OBJ 文件过大：{fileSize} 字节，超过解析上限 {MaxFileSizeBytes} 字节。",
                    resolvedPath,
                    "limit_exceeded");
            }

            var parser = new ObjParser(resolvedPath);
            try
            {
                // 严格 UTF-8 预校验：流式扫描字节以定位首个非法字节的 0 基偏移与行号（1 基，按 '\n' 计数）。
                // 不加载整个文件到内存；校验通过后再进入正式解析。
                Utf8ValidationResult validation = ValidateUtf8File(resolvedPath);
                if (!validation.IsValid)
                {
                    return parser.CreateFailure(
                        ModelErrorCode.InvalidFormat,
                        $"OBJ 文件包含无效的 UTF-8 字节序列：{validation.Reason}（第 {validation.Line} 行，0 基字节偏移 {validation.InvalidOffset}）。",
                        "invalid_encoding",
                        $"line {validation.Line}, byte {validation.InvalidOffset}");
                }

                using (var stream = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false, bufferSize: 8192))
                {
                    return parser.Parse(reader);
                }
            }
            catch (DecoderFallbackException ex)
            {
                // 仅当文件在预校验之后被并发修改等极端情况下才会到达；无法可靠定位行号时明确标记未知，不伪造行号。
                return parser.CreateFailure(
                    ModelErrorCode.InvalidFormat,
                    $"OBJ 文件包含无效的 UTF-8 字节序列（无法可靠定位行号/字节位置，位置未知）：{ex.Message}",
                    "invalid_encoding",
                    "unknown");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return parser.CreateFailure(ModelErrorCode.Unreadable, $"无法读取 OBJ 文件：{ex.Message}", "unreadable");
            }
            catch (Exception ex)
            {
                return parser.CreateFailure(
                    ModelErrorCode.UnexpectedError,
                    $"解析 OBJ 文件时发生异常：{ex.GetType().Name}: {ex.Message}",
                    "inspection_error");
            }
        }

        private static ParseOutcome CreateFailure(
            ModelErrorCode errorCode,
            string message,
            string pathForReport,
            string issueCode = null,
            string location = "")
        {
            ModelInspectionReport report = ModelInspectionReport.Unsupported(
                FormatIdValue,
                pathForReport,
                ObjCapabilities,
                message,
                errorCode,
                issueCode,
                location);
            return new ParseOutcome
            {
                Document = null,
                Report = report,
                ErrorCode = errorCode,
                ErrorMessage = message
            };
        }

        private static bool IsObjExtension(string extension)
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                return false;
            }

            string normalized = extension.Trim().ToLowerInvariant();
            if (!normalized.StartsWith(".", StringComparison.Ordinal))
            {
                normalized = "." + normalized;
            }

            return string.Equals(normalized, ".obj", StringComparison.Ordinal);
        }

        private sealed class ParseOutcome
        {
            public ModelDocument Document;
            public ModelInspectionReport Report;
            public ModelErrorCode ErrorCode;
            public string ErrorMessage;

            public ModelReadResult ReadResult
            {
                get
                {
                    if (ErrorCode == ModelErrorCode.None && Document != null)
                    {
                        return ModelReadResult.Succeeded(Document, Report);
                    }

                    return ModelReadResult.Failed(ErrorCode, ErrorMessage, Report);
                }
            }
        }

        private sealed class LineError
        {
            public LineError(ModelErrorCode code, string message, string issueCode, string location)
            {
                Code = code;
                Message = message;
                IssueCode = issueCode;
                Location = location;
            }

            public ModelErrorCode Code { get; }
            public string Message { get; }
            public string IssueCode { get; }
            public string Location { get; }
        }

        private sealed class UnknownDirectiveInfo
        {
            public string Keyword;
            public int Count;
            public long FirstLine;
        }

        // ------------------------------------------------------------------ 有限行读取器（防止超长行无限分配）

        private sealed class LimitedLineReader
        {
            private readonly TextReader _reader;
            private readonly char[] _buffer = new char[8192];
            private int _pos;
            private int _len;

            public LimitedLineReader(TextReader reader)
            {
                _reader = reader;
            }

            public long LineNumber { get; private set; }

            /// <summary>读取一行到 sb；超过 maxLineLength 时不继续累积字符，仅消费到行尾并置 tooLong=true。</summary>
            public bool ReadLine(int maxLineLength, StringBuilder sb, out bool tooLong)
            {
                sb.Clear();
                tooLong = false;
                bool any = false;

                while (true)
                {
                    if (_pos >= _len)
                    {
                        _len = _reader.Read(_buffer, 0, _buffer.Length);
                        _pos = 0;
                        if (_len <= 0)
                        {
                            if (!any)
                            {
                                return false;
                            }

                            break;
                        }
                    }

                    char c = _buffer[_pos++];
                    any = true;
                    if (c == '\n')
                    {
                        break;
                    }

                    if (c == '\r')
                    {
                        continue;
                    }

                    if (tooLong)
                    {
                        continue;
                    }

                    if (sb.Length >= maxLineLength)
                    {
                        tooLong = true;
                        sb.Clear();
                        continue;
                    }

                    sb.Append(c);
                }

                LineNumber++;
                return true;
            }
        }

        // ------------------------------------------------------------------ 解析状态与逐行处理

        private struct Utf8ValidationResult
        {
            public bool IsValid;
            public long InvalidOffset;
            public long Line;
            public string Reason;
        }

        /// <summary>
        /// 流式严格 UTF-8 校验（不分配整文件缓冲）：拒绝孤立续字节、过长编码、UTF-16 代理区、超出 U+10FFFF、
        /// 以及文件末尾不完整的多字节序列；行号按 '\n' 计数（1 基），偏移为 0 基字节偏移。
        /// </summary>
        private static Utf8ValidationResult ValidateUtf8File(string path)
        {
            byte[] buffer = new byte[65536];
            long offset = 0;
            long line = 1;
            int need = 0;
            int continuationIndex = 0;
            byte lead = 0;
            long sequenceOffset = 0;
            long sequenceLine = 1;

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (int i = 0; i < read; i++)
                    {
                        byte b = buffer[i];
                        if (need == 0)
                        {
                            if (b <= 0x7F)
                            {
                                if (b == 0x0A)
                                {
                                    line++;
                                }
                            }
                            else if (b >= 0xC2 && b <= 0xDF)
                            {
                                need = 1;
                                continuationIndex = 0;
                                lead = b;
                                sequenceOffset = offset;
                                sequenceLine = line;
                            }
                            else if (b == 0xE0 || b == 0xED || (b >= 0xE1 && b <= 0xEC) || (b >= 0xEE && b <= 0xEF))
                            {
                                need = 2;
                                continuationIndex = 0;
                                lead = b;
                                sequenceOffset = offset;
                                sequenceLine = line;
                            }
                            else if (b == 0xF0 || b == 0xF4 || (b >= 0xF1 && b <= 0xF3))
                            {
                                need = 3;
                                continuationIndex = 0;
                                lead = b;
                                sequenceOffset = offset;
                                sequenceLine = line;
                            }
                            else if (b == 0xC0 || b == 0xC1)
                            {
                                return new Utf8ValidationResult
                                {
                                    IsValid = false,
                                    InvalidOffset = offset,
                                    Line = line,
                                    Reason = $"字节 0x{b:X2} 是过长编码（overlong）的非法起始字节"
                                };
                            }
                            else
                            {
                                return new Utf8ValidationResult
                                {
                                    IsValid = false,
                                    InvalidOffset = offset,
                                    Line = line,
                                    Reason = $"字节 0x{b:X2} 不是合法的 UTF-8 字符起始字节"
                                };
                            }
                        }
                        else
                        {
                            int min = 0x80;
                            int max = 0xBF;
                            if (continuationIndex == 0)
                            {
                                if (lead == 0xE0)
                                {
                                    min = 0xA0;
                                }
                                else if (lead == 0xED)
                                {
                                    max = 0x9F;
                                }
                                else if (lead == 0xF0)
                                {
                                    min = 0x90;
                                }
                                else if (lead == 0xF4)
                                {
                                    max = 0x8F;
                                }
                            }

                            if (b < min || b > max)
                            {
                                return new Utf8ValidationResult
                                {
                                    IsValid = false,
                                    InvalidOffset = sequenceOffset,
                                    Line = sequenceLine,
                                    Reason = $"字节序列起始处的后续字节 0x{b:X2} 非法（可能为过长编码、代理区或超范围码点）"
                                };
                            }

                            continuationIndex++;
                            need--;
                        }

                        offset++;
                    }
                }
            }

            if (need != 0)
            {
                return new Utf8ValidationResult
                {
                    IsValid = false,
                    InvalidOffset = sequenceOffset,
                    Line = sequenceLine,
                    Reason = "文件末尾存在不完整的 UTF-8 多字节序列"
                };
            }

            return new Utf8ValidationResult { IsValid = true, InvalidOffset = -1, Line = 0, Reason = string.Empty };
        }

        private sealed class ObjParser
        {
            private readonly string _resolvedPath;
            private readonly List<ModelVector3> _positions = new List<ModelVector3>();
            private readonly List<ModelVector2> _texCoords = new List<ModelVector2>();
            private readonly List<ModelVector3> _normals = new List<ModelVector3>();
            private readonly List<ModelFace> _faces = new List<ModelFace>();
            private readonly List<ModelNode> _hierarchy = new List<ModelNode>();
            private readonly List<ModelMaterial> _materials = new List<ModelMaterial>();
            private readonly Dictionary<string, int> _materialByName = new Dictionary<string, int>(StringComparer.Ordinal);
            private readonly List<string> _materialLibraries = new List<string>();
            private readonly List<string> _warnings = new List<string>();
            private readonly List<ModelInspectionIssue> _warningIssues = new List<ModelInspectionIssue>();
            private readonly List<ModelInspectionIssue> _infoIssues = new List<ModelInspectionIssue>();
            private readonly Dictionary<string, int> _actualIssueCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            private int _actualWarningCount;
            private string _firstOmittedWarningLocation = string.Empty;
            private int _unknownOverflowLineCount;
            private readonly Dictionary<string, UnknownDirectiveInfo> _unknownByKey =
                new Dictionary<string, UnknownDirectiveInfo>(StringComparer.OrdinalIgnoreCase);
            private readonly List<UnknownDirectiveInfo> _unknownOrder = new List<UnknownDirectiveInfo>();

            private int _positionWNonUnitCount;
            private long _positionWNonUnitFirstLine;
            private int _positionWUnitCount;
            private long _positionWUnitFirstLine;
            private int _positionColorOrExtraCount;
            private long _positionColorOrExtraFirstLine;
            private int _texCoordShortCount;
            private long _texCoordShortFirstLine;
            private int _texCoordExtraCount;
            private long _texCoordExtraFirstLine;
            private int _normalExtraCount;
            private long _normalExtraFirstLine;
            private int _smoothingOffCount;
            private long _smoothingOffFirstLine;
            private int _smoothingUnsupportedCount;
            private long _smoothingUnsupportedFirstLine;
            private int _lineElementCount;
            private long _lineElementFirstLine;
            private int _pointElementCount;
            private long _pointElementFirstLine;
            private int _rootGroupCount;
            private long _rootGroupFirstLine;
            private int _multiGroupNameCount;
            private long _multiGroupNameFirstLine;
            private bool _warningsMaterialized;

            private int _currentObjectIndex = -1;
            private int _currentGroupIndex = -1;
            private int _currentNodeIndex = -1;
            private int _currentMaterialIndex = -1;

            public ObjParser(string resolvedPath)
            {
                _resolvedPath = resolvedPath;
            }

            public ParseOutcome Parse(TextReader reader)
            {
                var lineReader = new LimitedLineReader(reader);
                var lineBuilder = new StringBuilder(256);

                while (lineReader.ReadLine(MaxLineLength, lineBuilder, out bool tooLong))
                {
                    if (tooLong)
                    {
                        return CreateFailure(
                            ModelErrorCode.LimitExceeded,
                            $"第 {lineReader.LineNumber} 行长度超过解析上限（{MaxLineLength} 字符）。");
                    }

                    string line = lineBuilder.ToString();
                    if (lineReader.LineNumber == 1 && line.Length > 0 && line[0] == '\uFEFF')
                    {
                        line = line.Substring(1);
                    }

                    LineError error = ProcessLine(line, lineReader.LineNumber);
                    if (error != null)
                    {
                        return CreateFailure(error.Code, error.Message, error.IssueCode, error.Location);
                    }
                }

                return BuildSuccess();
            }

            public ParseOutcome CreateFailure(ModelErrorCode errorCode, string message, string issueCode = null, string location = "")
            {
                ModelInspectionReport report = ModelInspectionReport.Unsupported(
                    FormatIdValue,
                    _resolvedPath,
                    ObjCapabilities,
                    message,
                    errorCode,
                    issueCode,
                    location);
                return new ParseOutcome
                {
                    Document = null,
                    Report = report,
                    ErrorCode = errorCode,
                    ErrorMessage = message
                };
            }

            private ParseOutcome BuildSuccess()
            {
                MaterializeWarnings();

                if (_positions.Count == 0 && _faces.Count == 0)
                {
                    AddWarning("empty_geometry", "OBJ 文件不包含任何顶点或面数据。", string.Empty);
                }

                var document = new ModelDocument(FormatIdValue, ObjCapabilities, _resolvedPath);

                var mesh = new ModelMesh { Name = Path.GetFileNameWithoutExtension(_resolvedPath) };
                mesh.Positions.AddRange(_positions);
                mesh.TexCoords.AddRange(_texCoords);
                mesh.Normals.AddRange(_normals);
                mesh.Faces.AddRange(_faces);
                document.Meshes.Add(mesh);

                document.Hierarchy.AddRange(_hierarchy);
                document.Materials.AddRange(_materials);
                document.MaterialLibraryReferences.AddRange(_materialLibraries);
                document.Warnings.AddRange(_warnings);

                int truncatedWarnings = _actualWarningCount - _warningIssues.Count;
                if (truncatedWarnings < 0)
                {
                    truncatedWarnings = 0;
                }

                var issues = new List<ModelInspectionIssue>(_warningIssues.Count + _infoIssues.Count + 2);
                issues.AddRange(_warningIssues);
                if (truncatedWarnings > 0)
                {
                    string omittedLocation = string.IsNullOrEmpty(_firstOmittedWarningLocation)
                        ? "unknown"
                        : _firstOmittedWarningLocation;
                    issues.Add(new ModelInspectionIssue(
                        ModelIssueSeverity.Warning,
                        "issue_limit_reached",
                        $"解析阶段警告共 {_actualWarningCount} 个，报告仅列出前 {_warningIssues.Count} 个，另有 {truncatedWarnings} 个未逐条列出（首个未展示位置：{omittedLocation}）。",
                        omittedLocation));
                }

                issues.AddRange(_infoIssues);
                if (_materialLibraries.Count > 0)
                {
                    issues.Add(new ModelInspectionIssue(
                        ModelIssueSeverity.Info,
                        "mtl_not_parsed",
                        $"引用 {_materialLibraries.Count} 个材质库文件（首个：{_materialLibraries[0]}），当前只读原型仅记录引用，未解析 MTL 内容。"));
                    RecordActualIssue("mtl_not_parsed");
                }

                string warningSummary = truncatedWarnings > 0
                    ? $"{_actualWarningCount}（列出 {_warningIssues.Count}，截断 {truncatedWarnings}）"
                    : _actualWarningCount.ToString(CultureInfo.InvariantCulture);
                string summary =
                    $"OBJ 只读解析完成：顶点 {_positions.Count}，纹理坐标 {_texCoords.Count}，法线 {_normals.Count}，" +
                    $"面 {_faces.Count}，层级节点 {_hierarchy.Count}，材质 {_materials.Count}，" +
                    $"材质库引用 {_materialLibraries.Count}，警告 {warningSummary}。";
                var actualCounts = new Dictionary<string, int>(_actualIssueCounts, StringComparer.Ordinal);
                ModelInspectionReport report = ModelInspectionReport.CreateWithTotals(
                    FormatIdValue,
                    _resolvedPath,
                    ObjCapabilities,
                    issues,
                    summary,
                    actualCounts,
                    _actualWarningCount);

                return new ParseOutcome
                {
                    Document = document,
                    Report = report,
                    ErrorCode = ModelErrorCode.None,
                    ErrorMessage = string.Empty
                };
            }

            private LineError ProcessLine(string rawLine, long lineNumber)
            {
                // 注释从第一个 '#' 到行尾（OBJ 常见约定：'#' 之后为注释）。
                int hashIndex = rawLine.IndexOf('#');
                string line = hashIndex >= 0 ? rawLine.Substring(0, hashIndex) : rawLine;
                line = line.Trim();
                if (line.Length == 0)
                {
                    return null;
                }

                string keyword;
                string remainder;
                SplitDirective(line, out keyword, out remainder);

                switch (keyword.ToLowerInvariant())
                {
                    case "v":
                        return ParseVertex(remainder, lineNumber);
                    case "vt":
                        return ParseTexCoord(remainder, lineNumber);
                    case "vn":
                        return ParseNormal(remainder, lineNumber);
                    case "f":
                        return ParseFace(remainder, lineNumber);
                    case "o":
                        return ParseObject(remainder, lineNumber);
                    case "g":
                        return ParseGroup(remainder, lineNumber);
                    case "mtllib":
                        return ParseMaterialLibrary(remainder, lineNumber);
                    case "usemtl":
                        return ParseUseMaterial(remainder, lineNumber);
                    case "s":
                        return ParseSmoothing(remainder, lineNumber);
                    case "l":
                        return ParseLineElement(remainder, lineNumber);
                    case "p":
                        return ParsePointElement(remainder, lineNumber);
                    default:
                        RecordUnknownDirective(keyword, lineNumber);
                        return null;
                }
            }

            private LineError ParseVertex(string remainder, long lineNumber)
            {
                string[] tokens = SplitTokens(remainder);
                if (tokens.Length < 3)
                {
                    return Syntax(lineNumber, $"v 指令至少需要 3 个数值（x y z），实际只有 {tokens.Length} 个。");
                }

                if (!TryParseFloat(tokens[0], out float x) ||
                    !TryParseFloat(tokens[1], out float y) ||
                    !TryParseFloat(tokens[2], out float z))
                {
                    return Syntax(lineNumber, "v 指令包含无效数值（不允许 NaN、Infinity 或非数字）。", "invalid_float");
                }

                if (tokens.Length > 3)
                {
                    if (tokens.Length == 4)
                    {
                        // 第 4 个分量按齐次坐标 w 解释：仅 w == 1 与 (x,y,z) 等价（安全规范化）；
                        // 其余值（非单位 w，或无法解析为有限数值）与顶点颜色（≥5 个分量）均无法无损保留。
                        if (TryParseFloat(tokens[3], out float w) && w == 1f)
                        {
                            if (_positionWUnitCount == 0)
                            {
                                _positionWUnitFirstLine = lineNumber;
                            }

                            _positionWUnitCount++;
                        }
                        else
                        {
                            if (_positionWNonUnitCount == 0)
                            {
                                _positionWNonUnitFirstLine = lineNumber;
                            }

                            _positionWNonUnitCount++;
                        }
                    }
                    else
                    {
                        if (_positionColorOrExtraCount == 0)
                        {
                            _positionColorOrExtraFirstLine = lineNumber;
                        }

                        _positionColorOrExtraCount++;
                    }
                }

                if (_positions.Count >= MaxVertexCount)
                {
                    return Limit(lineNumber, $"顶点数量超过解析上限 {MaxVertexCount}。");
                }

                _positions.Add(new ModelVector3(x, y, z));
                return null;
            }

            private LineError ParseTexCoord(string remainder, long lineNumber)
            {
                string[] tokens = SplitTokens(remainder);
                if (tokens.Length < 1)
                {
                    return Syntax(lineNumber, "vt 指令至少需要 1 个数值（u）。");
                }

                if (!TryParseFloat(tokens[0], out float u))
                {
                    return Syntax(lineNumber, "vt 指令包含无效数值（不允许 NaN、Infinity 或非数字）。", "invalid_float");
                }

                float v = 0f;
                if (tokens.Length == 1)
                {
                    if (_texCoordShortCount == 0)
                    {
                        _texCoordShortFirstLine = lineNumber;
                    }

                    _texCoordShortCount++;
                }
                else if (!TryParseFloat(tokens[1], out v))
                {
                    return Syntax(lineNumber, "vt 指令包含无效数值（不允许 NaN、Infinity 或非数字）。", "invalid_float");
                }

                if (tokens.Length > 2)
                {
                    if (_texCoordExtraCount == 0)
                    {
                        _texCoordExtraFirstLine = lineNumber;
                    }

                    _texCoordExtraCount++;
                }

                if (_texCoords.Count >= MaxTexCoordCount)
                {
                    return Limit(lineNumber, $"纹理坐标数量超过解析上限 {MaxTexCoordCount}。");
                }

                _texCoords.Add(new ModelVector2(u, v));
                return null;
            }

            private LineError ParseNormal(string remainder, long lineNumber)
            {
                string[] tokens = SplitTokens(remainder);
                if (tokens.Length < 3)
                {
                    return Syntax(lineNumber, $"vn 指令需要 3 个数值（i j k），实际只有 {tokens.Length} 个。");
                }

                if (!TryParseFloat(tokens[0], out float x) ||
                    !TryParseFloat(tokens[1], out float y) ||
                    !TryParseFloat(tokens[2], out float z))
                {
                    return Syntax(lineNumber, "vn 指令包含无效数值（不允许 NaN、Infinity 或非数字）。", "invalid_float");
                }

                if (tokens.Length > 3)
                {
                    if (_normalExtraCount == 0)
                    {
                        _normalExtraFirstLine = lineNumber;
                    }

                    _normalExtraCount++;
                }

                if (_normals.Count >= MaxNormalCount)
                {
                    return Limit(lineNumber, $"法线数量超过解析上限 {MaxNormalCount}。");
                }

                _normals.Add(new ModelVector3(x, y, z));
                return null;
            }

            private LineError ParseFace(string remainder, long lineNumber)
            {
                string[] tokens = SplitTokens(remainder);
                if (tokens.Length < 3)
                {
                    return Syntax(lineNumber, $"f 指令至少需要 3 个顶点，实际只有 {tokens.Length} 个。");
                }

                if (tokens.Length > MaxVerticesPerFace)
                {
                    return Limit(lineNumber, $"单面顶点数 {tokens.Length} 超过解析上限 {MaxVerticesPerFace}。");
                }

                if (_faces.Count >= MaxFaceCount)
                {
                    return Limit(lineNumber, $"面数量超过解析上限 {MaxFaceCount}。");
                }

                int count = tokens.Length;
                var positionIndices = new int[count];
                var texCoordIndices = new int[count];
                var normalIndices = new int[count];
                bool anyTexCoord = false;
                bool anyNormal = false;

                for (int i = 0; i < count; i++)
                {
                    string token = tokens[i];
                    string error;
                    if (!TryParseCorner(token, out int rawPosition, out int? rawTexCoord, out int? rawNormal, out error))
                    {
                        string cornerCode = error != null && error.Contains("不是有效整数") ? "invalid_index" : "invalid_face";
                        return Syntax(lineNumber, error, cornerCode);
                    }

                    if (!TryResolveIndex(rawPosition, _positions.Count, "顶点", lineNumber, out int positionIndex, out error))
                    {
                        return Syntax(lineNumber, error, "invalid_index");
                    }

                    positionIndices[i] = positionIndex;

                    if (rawTexCoord.HasValue)
                    {
                        if (!TryResolveIndex(rawTexCoord.Value, _texCoords.Count, "纹理坐标", lineNumber, out int texCoordIndex, out error))
                        {
                            return Syntax(lineNumber, error, "invalid_index");
                        }

                        texCoordIndices[i] = texCoordIndex;
                        anyTexCoord = true;
                    }
                    else
                    {
                        texCoordIndices[i] = -1;
                    }

                    if (rawNormal.HasValue)
                    {
                        if (!TryResolveIndex(rawNormal.Value, _normals.Count, "法线", lineNumber, out int normalIndex, out error))
                        {
                            return Syntax(lineNumber, error, "invalid_index");
                        }

                        normalIndices[i] = normalIndex;
                        anyNormal = true;
                    }
                    else
                    {
                        normalIndices[i] = -1;
                    }
                }

                var face = new ModelFace(
                    positionIndices,
                    anyTexCoord ? texCoordIndices : null,
                    anyNormal ? normalIndices : null,
                    _currentMaterialIndex)
                {
                    NodeIndex = _currentNodeIndex
                };
                _faces.Add(face);
                return null;
            }

            private LineError ParseObject(string remainder, long lineNumber)
            {
                string name = remainder.Trim();
                if (name.Length == 0)
                {
                    RecordEmptyDirectiveWarning(lineNumber, "o 指令缺少对象名，已创建空名称对象节点。");
                }

                if (_hierarchy.Count >= MaxNodeCount)
                {
                    return Limit(lineNumber, $"层级节点数量超过解析上限 {MaxNodeCount}。");
                }

                var node = new ModelNode { Name = name, ParentIndex = -1, MeshIndex = 0 };
                _hierarchy.Add(node);
                int nodeIndex = _hierarchy.Count - 1;
                _currentObjectIndex = nodeIndex;
                _currentGroupIndex = -1;
                _currentNodeIndex = nodeIndex;
                return null;
            }

            private LineError ParseGroup(string remainder, long lineNumber)
            {
                string name = remainder.Trim();
                if (name.Length == 0)
                {
                    RecordEmptyDirectiveWarning(lineNumber, "g 指令缺少组名，后续面归属当前对象节点（或根）。");
                    _currentGroupIndex = -1;
                    _currentNodeIndex = _currentObjectIndex;
                    return null;
                }

                string[] groupTokens = SplitTokens(name);
                if (groupTokens.Length > 1)
                {
                    if (_multiGroupNameCount == 0)
                    {
                        _multiGroupNameFirstLine = lineNumber;
                    }

                    _multiGroupNameCount++;
                }

                if (_currentObjectIndex < 0)
                {
                    // 根级 g（尚无前置 o）：内部模型会把它当作根节点（ParentIndex=-1），
                    // 重新写出时只能写成 o，原始“根级分组”语义无法无损保留。
                    if (_rootGroupCount == 0)
                    {
                        _rootGroupFirstLine = lineNumber;
                    }

                    _rootGroupCount++;
                }

                if (_hierarchy.Count >= MaxNodeCount)
                {
                    return Limit(lineNumber, $"层级节点数量超过解析上限 {MaxNodeCount}。");
                }

                var node = new ModelNode { Name = name, ParentIndex = _currentObjectIndex, MeshIndex = 0 };
                _hierarchy.Add(node);
                _currentGroupIndex = _hierarchy.Count - 1;
                _currentNodeIndex = _currentGroupIndex;
                return null;
            }

            private LineError ParseMaterialLibrary(string remainder, long lineNumber)
            {
                string trimmed = remainder.Trim();
                if (trimmed.Length == 0)
                {
                    RecordEmptyDirectiveWarning(lineNumber, "mtllib 指令缺少材质库文件名，已忽略。");
                    return null;
                }

                string[] tokens = SplitTokens(trimmed);
                for (int i = 0; i < tokens.Length; i++)
                {
                    if (_materialLibraries.Count >= MaxMaterialLibraryReferences)
                    {
                        return Limit(lineNumber, $"材质库引用数量超过解析上限 {MaxMaterialLibraryReferences}。");
                    }

                    _materialLibraries.Add(tokens[i]);
                }

                return null;
            }

            private LineError ParseUseMaterial(string remainder, long lineNumber)
            {
                string name = remainder.Trim();
                if (name.Length == 0)
                {
                    RecordEmptyDirectiveWarning(lineNumber, "usemtl 指令缺少材质名称，后续面不关联材质。");
                    _currentMaterialIndex = -1;
                    return null;
                }

                if (_materialByName.TryGetValue(name, out int existingIndex))
                {
                    _currentMaterialIndex = existingIndex;
                    return null;
                }

                if (_materials.Count >= MaxMaterialCount)
                {
                    return Limit(lineNumber, $"材质数量超过解析上限 {MaxMaterialCount}。");
                }

                _materials.Add(new ModelMaterial { Name = name });
                int materialIndex = _materials.Count - 1;
                _materialByName[name] = materialIndex;
                _currentMaterialIndex = materialIndex;
                return null;
            }

            private void RecordUnknownDirective(string keyword, long lineNumber)
            {
                string key = keyword.ToLowerInvariant();
                if (_unknownByKey.TryGetValue(key, out UnknownDirectiveInfo info))
                {
                    info.Count++;
                    return;
                }

                if (_unknownOrder.Count >= MaxTrackedUnknownDirectiveKinds)
                {
                    // 超过跟踪种类上限：不再创建新的分类对象，也不对未跟踪种类做精确去重，
                    // 统一计入溢出桶（合并为 1 条警告），保证内存有界。
                    _unknownOverflowLineCount++;
                    return;
                }

                info = new UnknownDirectiveInfo { Keyword = keyword, Count = 1, FirstLine = lineNumber };
                _unknownByKey[key] = info;
                _unknownOrder.Add(info);
            }

            private void RecordActualIssue(string code)
            {
                _actualIssueCounts.TryGetValue(code, out int current);
                _actualIssueCounts[code] = current + 1;
            }

            private void AddWarning(string code, string message, string location)
            {
                if (_warningIssues.Count >= MaxParseWarnings)
                {
                    RecordOmittedWarning(code, location);
                    return;
                }

                RecordActualIssue(code);
                _actualWarningCount++;
                _warnings.Add(message);
                _warningIssues.Add(new ModelInspectionIssue(ModelIssueSeverity.Warning, code, message, location));
            }

            private void AddWarningLazy(string code, string location, Func<string> messageFactory)
            {
                if (_warningIssues.Count >= MaxParseWarnings)
                {
                    RecordOmittedWarning(code, location);
                    return;
                }

                AddWarning(code, messageFactory(), location);
            }

            private void RecordOmittedWarning(string code, string location)
            {
                RecordActualIssue(code);
                _actualWarningCount++;
                if (string.IsNullOrEmpty(_firstOmittedWarningLocation) && !string.IsNullOrEmpty(location))
                {
                    _firstOmittedWarningLocation = location;
                }
            }

            private void RecordEmptyDirectiveWarning(long lineNumber, string detail)
            {
                string location = "line " + lineNumber.ToString(CultureInfo.InvariantCulture);
                if (_warningIssues.Count >= MaxParseWarnings)
                {
                    RecordOmittedWarning("empty_directive_argument", location);
                    return;
                }

                AddWarning(
                    "empty_directive_argument",
                    $"第 {lineNumber} 行：{detail}",
                    location);
            }

            private void AddInfo(string code, string message, string location)
            {
                RecordActualIssue(code);
                _infoIssues.Add(new ModelInspectionIssue(ModelIssueSeverity.Info, code, message, location));
            }

            private LineError ParseSmoothing(string remainder, long lineNumber)
            {
                string trimmed = remainder.Trim();
                bool isOff = false;
                if (trimmed.Length > 0)
                {
                    if (string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase))
                    {
                        isOff = true;
                    }
                    else if (TryParseFloat(trimmed, out float value) && value == 0f)
                    {
                        isOff = true;
                    }
                }

                if (isOff)
                {
                    // s off / s 0 等价于“关闭平滑组”，缺失的平滑信息在输出中省略即语义等价（安全规范化）。
                    if (_smoothingOffCount == 0)
                    {
                        _smoothingOffFirstLine = lineNumber;
                    }

                    _smoothingOffCount++;
                }
                else
                {
                    // s 1 / s <数值> / s on / 缺少参数：启用平滑组，当前数据模型未保存，无法无损保留。
                    if (_smoothingUnsupportedCount == 0)
                    {
                        _smoothingUnsupportedFirstLine = lineNumber;
                    }

                    _smoothingUnsupportedCount++;
                }

                return null;
            }

            private LineError ParseLineElement(string remainder, long lineNumber)
            {
                // l（线元素）当前数据模型不建模，写出时会丢失，标记为无法无损保留。
                if (_lineElementCount == 0)
                {
                    _lineElementFirstLine = lineNumber;
                }

                _lineElementCount++;
                return null;
            }

            private LineError ParsePointElement(string remainder, long lineNumber)
            {
                // p（点元素）当前数据模型不建模，写出时会丢失，标记为无法无损保留。
                if (_pointElementCount == 0)
                {
                    _pointElementFirstLine = lineNumber;
                }

                _pointElementCount++;
                return null;
            }

            private void MaterializeWarnings()
            {
                if (_warningsMaterialized)
                {
                    return;
                }

                _warningsMaterialized = true;

                for (int i = 0; i < _unknownOrder.Count; i++)
                {
                    UnknownDirectiveInfo info = _unknownOrder[i];
                    UnknownDirectiveInfo captured = info;
                    AddWarningLazy(
                        "unsupported_directive",
                        $"line {captured.FirstLine}",
                        () => $"未识别的 OBJ 指令「{captured.Keyword}」已忽略，共 {captured.Count} 行（首次出现在第 {captured.FirstLine} 行）。");
                }

                if (_unknownOverflowLineCount > 0)
                {
                    AddWarningLazy(
                        "unsupported_directive",
                        "unknown",
                        () => $"其他未识别 OBJ 指令共 {_unknownOverflowLineCount} 行，超过分类跟踪上限 {MaxTrackedUnknownDirectiveKinds} 类，已合并为 1 条警告。");
                }

                if (_smoothingUnsupportedCount > 0)
                {
                    AddWarning(
                        "unsupported_smoothing",
                        $"s 指令启用了平滑组（或参数无法识别），当前数据模型未保存平滑组信息，无法无损保留（共 {_smoothingUnsupportedCount} 行，首次出现在第 {_smoothingUnsupportedFirstLine} 行）。",
                        $"line {_smoothingUnsupportedFirstLine}");
                }

                if (_smoothingOffCount > 0)
                {
                    AddInfo(
                        "normalized_smoothing_off",
                        $"s off / s 0（关闭平滑组）已按默认无平滑规范化省略（共 {_smoothingOffCount} 行，首次出现在第 {_smoothingOffFirstLine} 行）。",
                        $"line {_smoothingOffFirstLine}");
                }

                if (_lineElementCount > 0)
                {
                    AddWarning(
                        "unsupported_line_element",
                        $"l 指令（线元素）当前数据模型未保存，写出时会丢失，无法无损保留（共 {_lineElementCount} 行，首次出现在第 {_lineElementFirstLine} 行）。",
                        $"line {_lineElementFirstLine}");
                }

                if (_pointElementCount > 0)
                {
                    AddWarning(
                        "unsupported_point_element",
                        $"p 指令（点元素）当前数据模型未保存，写出时会丢失，无法无损保留（共 {_pointElementCount} 行，首次出现在第 {_pointElementFirstLine} 行）。",
                        $"line {_pointElementFirstLine}");
                }

                if (_rootGroupCount > 0)
                {
                    AddWarning(
                        "root_group_promoted_to_object",
                        $"g 指令出现在任何 o 对象之前（根级分组），内部模型会将其作为根节点并在写出时变为 o 指令，原始语义无法无损保留（共 {_rootGroupCount} 行，首次出现在第 {_rootGroupFirstLine} 行）。",
                        $"line {_rootGroupFirstLine}");
                }

                if (_multiGroupNameCount > 0)
                {
                    AddWarning(
                        "multiple_group_names",
                        $"g 指令一行包含多个组名（例如 g A B），当前数据模型仅按单个名称保存，无法无损保留多重归属语义（共 {_multiGroupNameCount} 行，首次出现在第 {_multiGroupNameFirstLine} 行）。",
                        $"line {_multiGroupNameFirstLine}");
                }

                if (_positionWNonUnitCount > 0)
                {
                    AddWarning(
                        "unsupported_vertex_w",
                        $"v 指令第 4 个分量 w 不为 1（或无法解析为有限数值），当前 ModelVector3 未保存该分量，无法无损保留（共 {_positionWNonUnitCount} 行，首次出现在第 {_positionWNonUnitFirstLine} 行）。",
                        $"line {_positionWNonUnitFirstLine}");
                }

                if (_positionWUnitCount > 0)
                {
                    AddInfo(
                        "normalized_vertex_w",
                        $"v 指令第 4 个分量 w 为 1（齐次等价），已规范化为 x y z 写出（共 {_positionWUnitCount} 行，首次出现在第 {_positionWUnitFirstLine} 行）。",
                        $"line {_positionWUnitFirstLine}");
                }

                if (_positionColorOrExtraCount > 0)
                {
                    AddWarning(
                        "unsupported_vertex_color",
                        $"v 指令包含超过 4 个分量（例如顶点颜色 r g b / r g b a），当前 ModelVector3 未保存这些分量，无法无损保留（共 {_positionColorOrExtraCount} 行，首次出现在第 {_positionColorOrExtraFirstLine} 行）。",
                        $"line {_positionColorOrExtraFirstLine}");
                }

                if (_texCoordShortCount > 0)
                {
                    AddWarning(
                        "partial_component",
                        $"vt 指令仅包含 1 个分量，v 分量按 OBJ 约定缺省值 0 处理（共 {_texCoordShortCount} 行，首次出现在第 {_texCoordShortFirstLine} 行）。",
                        $"line {_texCoordShortFirstLine}");
                }

                if (_texCoordExtraCount > 0)
                {
                    AddWarning(
                        "unsupported_component",
                        $"vt 指令包含超过 2 个分量（例如 w 分量），当前 ModelVector2 未保存这些分量，无法无损保留（共 {_texCoordExtraCount} 行，首次出现在第 {_texCoordExtraFirstLine} 行）。",
                        $"line {_texCoordExtraFirstLine}");
                }

                if (_normalExtraCount > 0)
                {
                    AddWarning(
                        "unsupported_component",
                        $"vn 指令包含超过 3 个数值，已忽略多余分量且无法无损保留（共 {_normalExtraCount} 行，首次出现在第 {_normalExtraFirstLine} 行）。",
                        $"line {_normalExtraFirstLine}");
                }
            }

            private static LineError Syntax(long lineNumber, string detail, string issueCode = "invalid_format")
            {
                return new LineError(ModelErrorCode.InvalidFormat, $"第 {lineNumber} 行：{detail}", issueCode, $"line {lineNumber}");
            }

            private static LineError Limit(long lineNumber, string detail)
            {
                return new LineError(ModelErrorCode.LimitExceeded, $"第 {lineNumber} 行：{detail}", "limit_exceeded", $"line {lineNumber}");
            }
        }

        // ------------------------------------------------------------------ OBJ 导出（另存新文件 + 配套 MTL）

        private static class ObjWriter
        {
            public static ModelWriteResult Export(ModelDocument document, string outputPath, ModelWriteOptions options)
            {
                if (document == null)
                {
                    return ModelWriteResult.Failed(ModelErrorCode.InvalidData, "待导出的模型文档为空。");
                }

                ModelWriteOptions effectiveOptions = options ?? ModelWriteOptions.Default;

                if (string.IsNullOrWhiteSpace(outputPath))
                {
                    return ModelWriteResult.Failed(ModelErrorCode.InvalidOutputPath, "OBJ 输出路径为空。");
                }

                string fullOutputPath;
                try
                {
                    fullOutputPath = Path.GetFullPath(outputPath);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is SecurityException)
                {
                    return ModelWriteResult.Failed(ModelErrorCode.InvalidOutputPath, $"OBJ 输出路径非法：{outputPath}（{ex.Message}）");
                }

                if (Directory.Exists(fullOutputPath))
                {
                    return ModelWriteResult.Failed(ModelErrorCode.InvalidOutputPath, $"OBJ 输出路径是目录：{fullOutputPath}");
                }

                if (!string.Equals(Path.GetExtension(fullOutputPath), ".obj", StringComparison.OrdinalIgnoreCase))
                {
                    return ModelWriteResult.Failed(ModelErrorCode.UnsupportedFormat, $"OBJ 导出路径必须以 .obj 结尾：{outputPath}");
                }

                string outputDir = Path.GetDirectoryName(fullOutputPath);
                if (string.IsNullOrEmpty(outputDir) || !Directory.Exists(outputDir))
                {
                    return ModelWriteResult.Failed(ModelErrorCode.InvalidOutputPath, $"OBJ 输出目录不存在：{outputDir}");
                }

                string outputNameError;
                if (!PathRealPathHelper.ValidateFileName(Path.GetFileName(fullOutputPath), out outputNameError))
                {
                    return ModelWriteResult.Failed(ModelErrorCode.InvalidOutputPath, $"OBJ 输出文件名非法：{outputNameError}");
                }

                string sourceGuardError = CheckSourceProtection(document, fullOutputPath, outputDir);
                if (sourceGuardError != null)
                {
                    return ModelWriteResult.Failed(ModelErrorCode.InvalidOutputPath, sourceGuardError);
                }

                string validationError = ValidateDocument(document);
                if (validationError != null)
                {
                    return ModelWriteResult.Failed(ModelErrorCode.InvalidData, validationError);
                }

                bool needMtl = document.Materials.Count > 0;
                string mtlFileName = Path.GetFileNameWithoutExtension(fullOutputPath) + ".mtl";
                string mtlFullPath = Path.Combine(outputDir, mtlFileName);

                // mtllib 以空白分隔、'#' 起始注释；输出文件名含这些字符时生成的 mtllib 引用无法被可靠重新解析。
                if (needMtl && ContainsUnsafeMtlNameChar(mtlFileName))
                {
                    return ModelWriteResult.Failed(
                        ModelErrorCode.InvalidOutputPath,
                        $"输出文件名包含空白字符或 '#'，无法安全生成可重新解析的 mtllib 引用：{mtlFileName}，请修改输出文件名。");
                }

                if (needMtl && Directory.Exists(mtlFullPath))
                {
                    return ModelWriteResult.Failed(ModelErrorCode.InvalidOutputPath, $"配套材质库路径是目录：{mtlFullPath}");
                }

                if (File.Exists(fullOutputPath) && !effectiveOptions.AllowOverwrite)
                {
                    return ModelWriteResult.Failed(ModelErrorCode.OutputFileExists, $"输出文件已存在且未允许覆盖：{fullOutputPath}");
                }

                if (needMtl && File.Exists(mtlFullPath) && !effectiveOptions.AllowOverwrite)
                {
                    return ModelWriteResult.Failed(ModelErrorCode.OutputFileExists, $"配套材质库文件已存在且未允许覆盖：{mtlFullPath}");
                }

                string token = Guid.NewGuid().ToString("N");
                string tempObj = Path.Combine(outputDir, "." + Path.GetFileName(fullOutputPath) + "." + token + ".tmpobj");
                string tempMtl = needMtl ? Path.Combine(outputDir, "." + mtlFileName + "." + token + ".tmpmtl") : null;
                var cleanupTempPaths = new List<string> { tempObj };
                if (tempMtl != null)
                {
                    cleanupTempPaths.Add(tempMtl);
                }

                var transaction = new ObjFileCommitTransaction();
                string writeError;
                if (!WriteObjTextFile(tempObj, document, needMtl, mtlFileName, out writeError))
                {
                    return FailedWithTempCleanup(transaction, cleanupTempPaths, ModelErrorCode.IoError, writeError);
                }

                if (needMtl && !WriteMtlTextFile(tempMtl, document, out writeError))
                {
                    return FailedWithTempCleanup(transaction, cleanupTempPaths, ModelErrorCode.IoError, writeError);
                }

                var targets = new List<ObjCommitTarget>();
                if (needMtl)
                {
                    targets.Add(new ObjCommitTarget(tempMtl, mtlFullPath));
                }

                targets.Add(new ObjCommitTarget(tempObj, fullOutputPath));

                ObjCommitOutcome outcome = transaction.Commit(targets, effectiveOptions.AllowOverwrite, cleanupTempPaths);
                if (!outcome.Success)
                {
                    return ModelWriteResult.Failed(
                        outcome.ErrorCode,
                        outcome.Message,
                        outcome.RollbackAttempted,
                        outcome.RollbackSucceeded,
                        outcome.OriginalFilesRestored,
                        outcome.ResidualPaths,
                        outcome.TransactionDetail);
                }

                string message = BuildSuccessMessage(document, fullOutputPath, needMtl, mtlFileName);
                if (outcome.ResidualPaths.Count > 0 || !string.IsNullOrEmpty(outcome.TransactionDetail))
                {
                    return ModelWriteResult.SucceededWithDiagnostics(
                        fullOutputPath,
                        message,
                        outcome.ResidualPaths,
                        outcome.TransactionDetail);
                }

                return ModelWriteResult.Succeeded(fullOutputPath, message);
            }

            private static ModelWriteResult FailedWithTempCleanup(
                ObjFileCommitTransaction transaction,
                IReadOnlyList<string> cleanupTempPaths,
                ModelErrorCode errorCode,
                string message)
            {
                ObjCleanupReport cleanup = transaction.CleanupCreatedFiles(cleanupTempPaths);
                return ModelWriteResult.Failed(
                    errorCode,
                    message,
                    rollbackAttempted: false,
                    rollbackSucceeded: cleanup.AllDeleted,
                    originalFilesRestored: true,
                    residualPaths: cleanup.ResidualPaths,
                    transactionDetail: cleanup.Detail);
            }

            // -------------------------- 路径与文档校验

            private static string CheckSourceProtection(ModelDocument document, string fullOutputPath, string outputDir)
            {
                if (string.IsNullOrWhiteSpace(document.SourcePath))
                {
                    return null;
                }

                string fullSource;
                try
                {
                    fullSource = Path.GetFullPath(document.SourcePath);
                }
                catch (Exception)
                {
                    return null;
                }

                // 按系统真实路径比较，防止通过符号链接、目录联接或 8.3 短名绕过源文件/源目录保护。
                if (PathRealPathHelper.AreSamePath(fullOutputPath, fullSource))
                {
                    return $"输出路径不能与源素材文件相同（禁止覆盖原始素材）：{fullOutputPath}";
                }

                string sourceDir;
                try
                {
                    sourceDir = Path.GetDirectoryName(fullSource);
                }
                catch (Exception)
                {
                    sourceDir = null;
                }

                if (!string.IsNullOrEmpty(sourceDir))
                {
                    if (PathRealPathHelper.IsSameOrInsideDirectory(outputDir, sourceDir))
                    {
                        return $"输出目录不能与源素材所在目录相同或位于其子目录中：{outputDir}（源目录：{sourceDir}），请另选独立输出目录。";
                    }
                }

                return null;
            }

            private static bool ContainsUnsafeMtlNameChar(string fileName)
            {
                for (int i = 0; i < fileName.Length; i++)
                {
                    char c = fileName[i];
                    if (c == '#' || char.IsWhiteSpace(c))
                    {
                        return true;
                    }
                }

                return false;
            }

            private static string ValidateDocument(ModelDocument document)
            {
                if (document.Meshes.Count == 0)
                {
                    return "模型文档为空：没有网格数据，拒绝导出空 OBJ。";
                }

                if (document.Meshes.Count > 1)
                {
                    return $"当前 OBJ 导出仅支持单网格文档（实际有 {document.Meshes.Count} 个网格），无法在不丢失信息的情况下写出。";
                }

                ModelMesh mesh = document.Meshes[0];
                if (mesh == null)
                {
                    return "模型文档的网格为 null。";
                }

                if (mesh.Positions.Count == 0 && mesh.Faces.Count == 0)
                {
                    return "模型文档为空：网格中没有顶点或面数据，拒绝导出空 OBJ。";
                }

                for (int i = 0; i < mesh.Positions.Count; i++)
                {
                    if (!IsFinite(mesh.Positions[i]))
                    {
                        return $"网格顶点 #{i} 包含 NaN 或 Infinity，无法写出有效 OBJ。";
                    }
                }

                for (int i = 0; i < mesh.TexCoords.Count; i++)
                {
                    ModelVector2 value = mesh.TexCoords[i];
                    if (float.IsNaN(value.X) || float.IsInfinity(value.X) || float.IsNaN(value.Y) || float.IsInfinity(value.Y))
                    {
                        return $"网格纹理坐标 #{i} 包含 NaN 或 Infinity，无法写出有效 OBJ。";
                    }
                }

                for (int i = 0; i < mesh.Normals.Count; i++)
                {
                    if (!IsFinite(mesh.Normals[i]))
                    {
                        return $"网格法线 #{i} 包含 NaN 或 Infinity，无法写出有效 OBJ。";
                    }
                }

                // 层级节点：根节点写 o，子节点（分组）写 g；仅支持对象→分组两层，且节点必须按声明顺序排列。
                int currentRootIndex = -1;
                for (int i = 0; i < document.Hierarchy.Count; i++)
                {
                    ModelNode node = document.Hierarchy[i];
                    if (node == null)
                    {
                        return $"层级节点 #{i} 为 null。";
                    }

                    bool isRoot = node.ParentIndex == -1;
                    string nameError = ValidateNameForLine(node.Name, isRoot ? "对象名称" : "分组名称", isRoot);
                    if (nameError != null)
                    {
                        return $"层级节点 #{i}：{nameError}";
                    }

                    if (isRoot)
                    {
                        currentRootIndex = i;
                    }
                    else
                    {
                        if (node.ParentIndex < 0 || node.ParentIndex >= i)
                        {
                            return $"层级节点 #{i} 的父节点下标 {node.ParentIndex} 非法（必须指向之前声明的对象节点）。";
                        }

                        ModelNode parent = document.Hierarchy[node.ParentIndex];
                        if (parent == null)
                        {
                            return $"层级节点 #{i} 的父节点为 null。";
                        }

                        if (parent.ParentIndex != -1)
                        {
                            return $"层级节点 #{i} 的父节点不是根对象节点（当前 OBJ 导出不支持嵌套分组）。";
                        }

                        if (node.ParentIndex != currentRootIndex)
                        {
                            return $"层级节点 #{i}（{node.Name}）无法按 OBJ 的 o/g 顺序写出：分组节点必须紧跟在所属对象节点之后。";
                        }
                    }
                }

                // 纹理引用：当前写入器不导出纹理与贴图，无法无损写出，必须硬拒绝（不能静默丢失）。
                if (document.Textures.Count > 0)
                {
                    return $"模型包含 {document.Textures.Count} 个纹理引用（当前 OBJ 写入器不导出纹理与贴图，无法无损写出），已拒绝导出。";
                }

                // 材质列表：名称唯一且非空；任何纹理引用都必须拒绝。
                var materialNames = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < document.Materials.Count; i++)
                {
                    ModelMaterial material = document.Materials[i];
                    if (material == null)
                    {
                        return $"材质 #{i} 为 null。";
                    }

                    string nameError = ValidateNameForLine(material.Name, "材质名称", allowEmpty: false);
                    if (nameError != null)
                    {
                        return $"材质 #{i}：{nameError}";
                    }

                    if (!materialNames.Add(material.Name))
                    {
                        return $"材质名称重复：「{material.Name}」；OBJ 材质按名称引用，无法无损写出重复名称。";
                    }

                    if (!IsFinite(material.DiffuseColor))
                    {
                        return $"材质 #{i}（{material.Name}）的漫反射颜色包含 NaN 或 Infinity。";
                    }

                    int textureIndex = material.DiffuseTextureIndex;
                    if (textureIndex < -1 || textureIndex >= document.Textures.Count)
                    {
                        return $"材质 #{i}（{material.Name}）的 DiffuseTextureIndex={textureIndex} 超出纹理列表范围（{document.Textures.Count}）。";
                    }

                    if (textureIndex >= 0)
                    {
                        return $"材质 #{i}（{material.Name}）引用了纹理（DiffuseTextureIndex={textureIndex}；当前 OBJ 写入器不导出纹理与贴图，无法无损写出），已拒绝导出。";
                    }
                }

                // 面：索引范围、数组长度、节点与材质顺序（必须能按 OBJ 的 o/g/usemtl 顺序无损写出）。
                int lastNodeIndex = -1;
                bool hasNodeFace = false;
                bool hasMaterialFace = false;
                for (int fi = 0; fi < mesh.Faces.Count; fi++)
                {
                    ModelFace face = mesh.Faces[fi];
                    if (face == null)
                    {
                        return $"面 #{fi} 为 null。";
                    }

                    int[] positions = face.PositionIndices;
                    if (positions == null || positions.Length < 3)
                    {
                        return $"面 #{fi} 顶点数少于 3。";
                    }

                    for (int j = 0; j < positions.Length; j++)
                    {
                        if (positions[j] < 0 || positions[j] >= mesh.Positions.Count)
                        {
                            return $"面 #{fi} 的顶点索引 {positions[j]} 超出顶点列表范围（共 {mesh.Positions.Count} 个）。";
                        }
                    }

                    int[] texCoords = face.TexCoordIndices;
                    if (texCoords != null && texCoords.Length != 0)
                    {
                        if (texCoords.Length != positions.Length)
                        {
                            return $"面 #{fi} 的纹理坐标索引数量（{texCoords.Length}）与顶点数（{positions.Length}）不一致。";
                        }

                        for (int j = 0; j < texCoords.Length; j++)
                        {
                            if (texCoords[j] < -1 || texCoords[j] >= mesh.TexCoords.Count)
                            {
                                return $"面 #{fi} 的纹理坐标索引 {texCoords[j]} 超出纹理坐标列表范围（共 {mesh.TexCoords.Count} 个）。";
                            }
                        }
                    }

                    int[] normals = face.NormalIndices;
                    if (normals != null && normals.Length != 0)
                    {
                        if (normals.Length != positions.Length)
                        {
                            return $"面 #{fi} 的法线索引数量（{normals.Length}）与顶点数（{positions.Length}）不一致。";
                        }

                        for (int j = 0; j < normals.Length; j++)
                        {
                            if (normals[j] < -1 || normals[j] >= mesh.Normals.Count)
                            {
                                return $"面 #{fi} 的法线索引 {normals[j]} 超出法线列表范围（共 {mesh.Normals.Count} 个）。";
                            }
                        }
                    }

                    int materialIndex = face.MaterialIndex;
                    if (materialIndex < -1 || materialIndex >= document.Materials.Count)
                    {
                        return $"面 #{fi} 的材质索引 {materialIndex} 超出材质列表范围（共 {document.Materials.Count} 个）。";
                    }

                    int nodeIndex = face.NodeIndex;
                    if (nodeIndex < -1 || nodeIndex >= document.Hierarchy.Count)
                    {
                        return $"面 #{fi} 的节点索引 {nodeIndex} 超出层级节点范围（共 {document.Hierarchy.Count} 个）。";
                    }

                    if (nodeIndex == -1)
                    {
                        if (hasNodeFace)
                        {
                            return $"面 #{fi} 无法按原顺序写出：未归属节点（NodeIndex=-1）的面出现在节点面之后。";
                        }
                    }
                    else if (hasNodeFace && nodeIndex < lastNodeIndex)
                    {
                        return $"面 #{fi} 无法按原顺序写出：节点索引从 {lastNodeIndex} 回退到 {nodeIndex}（OBJ 的 o/g 无法在不新建节点的情况下重入旧节点）。";
                    }
                    else if (!hasNodeFace || nodeIndex != lastNodeIndex)
                    {
                        hasNodeFace = true;
                        lastNodeIndex = nodeIndex;
                    }

                    if (materialIndex == -1)
                    {
                        if (hasMaterialFace)
                        {
                            return $"面 #{fi} 无法写出：在已使用材质后出现无材质面（OBJ 没有恢复“无材质”状态的标准指令）。";
                        }
                    }
                    else
                    {
                        hasMaterialFace = true;
                    }
                }

                return null;
            }

            private static string ValidateNameForLine(string name, string label, bool allowEmpty)
            {
                if (name == null)
                {
                    return $"{label}不能为 null。";
                }

                if (name.Length == 0 && !allowEmpty)
                {
                    return $"{label}不能为空。";
                }

                if (name.IndexOf('\n') >= 0 || name.IndexOf('\r') >= 0)
                {
                    return $"{label}不能包含换行符。";
                }

                if (name.IndexOf('#') >= 0)
                {
                    return $"{label}不能包含 '#'（会被解析为注释）。";
                }

                if (name != name.Trim())
                {
                    return $"{label}不能包含首尾空白：\"{name}\"。";
                }

                return null;
            }

            private static bool IsFinite(ModelVector3 value)
            {
                return !float.IsNaN(value.X) && !float.IsInfinity(value.X) &&
                       !float.IsNaN(value.Y) && !float.IsInfinity(value.Y) &&
                       !float.IsNaN(value.Z) && !float.IsInfinity(value.Z);
            }

            // -------------------------- 内容写出

            private static bool WriteObjTextFile(
                string tempPath,
                ModelDocument document,
                bool includeMtl,
                string mtlFileName,
                out string error)
            {
                error = null;
                try
                {
                    using (var writer = new StreamWriter(tempPath, false, new UTF8Encoding(false), 16384))
                    {
                        writer.NewLine = "\n";
                        writer.WriteLine("# Exported by Asset Repair Tool (OBJ writer)");

                        if (includeMtl)
                        {
                            writer.Write("mtllib ");
                            writer.WriteLine(mtlFileName);
                        }

                        ModelMesh mesh = document.Meshes[0];
                        for (int i = 0; i < mesh.Positions.Count; i++)
                        {
                            ModelVector3 p = mesh.Positions[i];
                            writer.Write("v ");
                            writer.Write(FormatFloat(p.X));
                            writer.Write(' ');
                            writer.Write(FormatFloat(p.Y));
                            writer.Write(' ');
                            writer.WriteLine(FormatFloat(p.Z));
                        }

                        for (int i = 0; i < mesh.TexCoords.Count; i++)
                        {
                            ModelVector2 t = mesh.TexCoords[i];
                            writer.Write("vt ");
                            writer.Write(FormatFloat(t.X));
                            writer.Write(' ');
                            writer.WriteLine(FormatFloat(t.Y));
                        }

                        for (int i = 0; i < mesh.Normals.Count; i++)
                        {
                            ModelVector3 n = mesh.Normals[i];
                            writer.Write("vn ");
                            writer.Write(FormatFloat(n.X));
                            writer.Write(' ');
                            writer.Write(FormatFloat(n.Y));
                            writer.Write(' ');
                            writer.WriteLine(FormatFloat(n.Z));
                        }

                        var declaredMaterials = new bool[document.Materials.Count];
                        int currentMaterial = -1;
                        int faceIndex = 0;

                        // 未归属任何 o/g 节点的面必须写在所有节点声明之前（校验阶段已保证此顺序）。
                        while (faceIndex < mesh.Faces.Count && mesh.Faces[faceIndex].NodeIndex == -1)
                        {
                            WriteFace(writer, document, mesh, mesh.Faces[faceIndex], declaredMaterials, ref currentMaterial);
                            faceIndex++;
                        }

                        // 节点按层级顺序写出：根节点写 o，分组节点写 g；随后写出归属该节点的面（保持面顺序）。
                        for (int nodeIndex = 0; nodeIndex < document.Hierarchy.Count; nodeIndex++)
                        {
                            WriteNodeDirective(writer, document.Hierarchy[nodeIndex]);
                            while (faceIndex < mesh.Faces.Count && mesh.Faces[faceIndex].NodeIndex == nodeIndex)
                            {
                                WriteFace(writer, document, mesh, mesh.Faces[faceIndex], declaredMaterials, ref currentMaterial);
                                faceIndex++;
                            }
                        }

                        if (faceIndex != mesh.Faces.Count)
                        {
                            error = "内部错误：面顺序校验与写出进度不一致，已中止导出。";
                            return false;
                        }

                        // 未被任何面引用的材质：在末尾按原列表顺序以 usemtl 保留名称（不产生面），避免静默丢弃。
                        for (int m = 0; m < document.Materials.Count; m++)
                        {
                            if (!declaredMaterials[m])
                            {
                                writer.Write("usemtl ");
                                writer.WriteLine(document.Materials[m].Name);
                                declaredMaterials[m] = true;
                            }
                        }
                    }

                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException || ex is NotSupportedException)
                {
                    error = $"写入 OBJ 文件失败：{ex.Message}";
                    return false;
                }
                catch (Exception ex)
                {
                    error = $"写入 OBJ 文件时发生异常：{ex.GetType().Name}: {ex.Message}";
                    return false;
                }
            }

            private static void WriteNodeDirective(StreamWriter writer, ModelNode node)
            {
                writer.Write(node.ParentIndex == -1 ? "o" : "g");
                if (!string.IsNullOrEmpty(node.Name))
                {
                    writer.Write(' ');
                    writer.Write(node.Name);
                }

                writer.WriteLine();
            }

            private static void WriteFace(
                StreamWriter writer,
                ModelDocument document,
                ModelMesh mesh,
                ModelFace face,
                bool[] declaredMaterials,
                ref int currentMaterial)
            {
                int materialIndex = face.MaterialIndex;
                if (materialIndex >= 0)
                {
                    // 先按材质原始顺序声明尚未写出的低下标材质（含暂时未被面引用的材质），
                    // 使重新读取后的材质列表顺序与原文档一致，再声明当前面使用的材质。
                    for (int m = 0; m < materialIndex; m++)
                    {
                        if (!declaredMaterials[m])
                        {
                            writer.Write("usemtl ");
                            writer.WriteLine(document.Materials[m].Name);
                            declaredMaterials[m] = true;
                            currentMaterial = m;
                        }
                    }

                    if (!declaredMaterials[materialIndex] || currentMaterial != materialIndex)
                    {
                        writer.Write("usemtl ");
                        writer.WriteLine(document.Materials[materialIndex].Name);
                        declaredMaterials[materialIndex] = true;
                        currentMaterial = materialIndex;
                    }
                }

                int[] texCoords = face.TexCoordIndices;
                int[] normals = face.NormalIndices;
                var builder = new StringBuilder();
                builder.Append('f');
                for (int j = 0; j < face.PositionIndices.Length; j++)
                {
                    int p = face.PositionIndices[j];
                    int t = texCoords.Length == 0 ? -1 : texCoords[j];
                    int n = normals.Length == 0 ? -1 : normals[j];
                    builder.Append(' ');
                    builder.Append((p + 1).ToString(CultureInfo.InvariantCulture));
                    if (t >= 0 && n >= 0)
                    {
                        builder.Append('/').Append((t + 1).ToString(CultureInfo.InvariantCulture))
                            .Append('/').Append((n + 1).ToString(CultureInfo.InvariantCulture));
                    }
                    else if (t >= 0)
                    {
                        builder.Append('/').Append((t + 1).ToString(CultureInfo.InvariantCulture));
                    }
                    else if (n >= 0)
                    {
                        builder.Append("//").Append((n + 1).ToString(CultureInfo.InvariantCulture));
                    }
                }

                writer.WriteLine(builder.ToString());
            }

            private static bool WriteMtlTextFile(string tempPath, ModelDocument document, out string error)
            {
                error = null;
                try
                {
                    using (var writer = new StreamWriter(tempPath, false, new UTF8Encoding(false), 8192))
                    {
                        writer.NewLine = "\n";
                        writer.WriteLine("# Generated by Asset Repair Tool (minimal MTL: newmtl + Kd only; textures are not exported)");
                        for (int i = 0; i < document.Materials.Count; i++)
                        {
                            ModelMaterial material = document.Materials[i];
                            writer.Write("newmtl ");
                            writer.WriteLine(material.Name);
                            writer.Write("Kd ");
                            writer.Write(FormatFloat(material.DiffuseColor.X));
                            writer.Write(' ');
                            writer.Write(FormatFloat(material.DiffuseColor.Y));
                            writer.Write(' ');
                            writer.WriteLine(FormatFloat(material.DiffuseColor.Z));
                        }
                    }

                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException || ex is NotSupportedException)
                {
                    error = $"写入配套 MTL 文件失败：{ex.Message}";
                    return false;
                }
                catch (Exception ex)
                {
                    error = $"写入配套 MTL 文件时发生异常：{ex.GetType().Name}: {ex.Message}";
                    return false;
                }
            }

            private static string FormatFloat(float value)
            {
                // G9 对 IEEE 754 单精度可保证往返解析后比特级一致（InvariantCulture 避免区域小数点差异）。
                return value.ToString("G9", CultureInfo.InvariantCulture);
            }

            // -------------------------- 提交事务见 ObjWriteTransaction（失败回滚、身份校验清理与结构化诊断）

            private static string BuildSuccessMessage(ModelDocument document, string fullOutputPath, bool needMtl, string mtlFileName)
            {
                ModelMesh mesh = document.Meshes[0];
                var builder = new StringBuilder();
                builder.Append("已导出 OBJ：").Append(fullOutputPath)
                    .Append("（顶点 ").Append(mesh.Positions.Count)
                    .Append("，纹理坐标 ").Append(mesh.TexCoords.Count)
                    .Append("，法线 ").Append(mesh.Normals.Count)
                    .Append("，面 ").Append(mesh.Faces.Count)
                    .Append("，材质 ").Append(document.Materials.Count).Append("）。");

                if (needMtl)
                {
                    builder.Append(" 已生成配套材质库 ").Append(mtlFileName)
                        .Append("（仅 newmtl/Kd，未解析或复制原 MTL 内容）。");
                }
                else
                {
                    builder.Append(" 文档无材质，未生成 MTL，也未写出 mtllib。");
                }

                if (document.MaterialLibraryReferences.Count > 0)
                {
                    builder.Append(" 原 mtllib 引用（").Append(document.MaterialLibraryReferences.Count).Append(" 个）未原样写回：");
                    if (needMtl)
                    {
                        builder.Append("已由本次生成的配套 MTL 替代，未复制原材质库文件。");
                    }
                    else
                    {
                        builder.Append("文档无材质，未写出 mtllib，避免引用不存在的材质库文件。");
                    }
                }

                return builder.ToString();
            }
        }

        // ------------------------------------------------------------------ 通用解析辅助

        private static void SplitDirective(string line, out string keyword, out string remainder)
        {
            int i = 0;
            while (i < line.Length && char.IsWhiteSpace(line[i]))
            {
                i++;
            }

            int start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i]))
            {
                i++;
            }

            keyword = line.Substring(start, i - start);
            remainder = i < line.Length ? line.Substring(i).Trim() : string.Empty;
        }

        private static string[] SplitTokens(string text)
        {
            return text.Split(WhitespaceChars, StringSplitOptions.RemoveEmptyEntries);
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

        /// <summary>
        /// 解析单个面角点。仅接受 v、v/vt、v//vn、v/vt/vn 四种形式。
        /// vtPart 为空字符串表示缺省（仅允许 v//vn 形式）；无斜杠或只有 v 时对应 out 参数为 null。
        /// </summary>
        private static bool TryParseCorner(
            string token,
            out int rawPosition,
            out int? rawTexCoord,
            out int? rawNormal,
            out string error)
        {
            rawPosition = 0;
            rawTexCoord = null;
            rawNormal = null;
            error = null;

            if (string.IsNullOrEmpty(token))
            {
                error = "面索引为空。";
                return false;
            }

            int firstSlash = token.IndexOf('/');
            string positionPart;
            string texCoordPart = null;
            string normalPart = null;

            if (firstSlash < 0)
            {
                positionPart = token;
            }
            else
            {
                int secondSlash = token.IndexOf('/', firstSlash + 1);
                if (secondSlash < 0)
                {
                    positionPart = token.Substring(0, firstSlash);
                    string vt = token.Substring(firstSlash + 1);
                    if (vt.Length == 0)
                    {
                        error = $"面索引「{token}」格式非法：斜杠后缺少纹理坐标索引。";
                        return false;
                    }

                    texCoordPart = vt;
                }
                else
                {
                    if (token.IndexOf('/', secondSlash + 1) >= 0)
                    {
                        error = $"面索引「{token}」格式非法：斜杠数量过多。";
                        return false;
                    }

                    positionPart = token.Substring(0, firstSlash);
                    string vt = token.Substring(firstSlash + 1, secondSlash - firstSlash - 1);
                    string vn = token.Substring(secondSlash + 1);
                    if (vn.Length == 0)
                    {
                        error = $"面索引「{token}」格式非法：末尾斜杠后缺少法线索引。";
                        return false;
                    }

                    if (vt.Length > 0)
                    {
                        texCoordPart = vt;
                    }

                    normalPart = vn;
                }
            }

            if (positionPart.Length == 0)
            {
                error = $"面索引「{token}」格式非法：缺少顶点索引。";
                return false;
            }

            if (!int.TryParse(positionPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out rawPosition))
            {
                error = $"面索引「{token}」中的顶点索引不是有效整数。";
                return false;
            }

            if (texCoordPart != null)
            {
                if (!int.TryParse(texCoordPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedTexCoord))
                {
                    error = $"面索引「{token}」中的纹理坐标索引不是有效整数。";
                    return false;
                }

                rawTexCoord = parsedTexCoord;
            }

            if (normalPart != null)
            {
                if (!int.TryParse(normalPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedNormal))
                {
                    error = $"面索引「{token}」中的法线索引不是有效整数。";
                    return false;
                }

                rawNormal = parsedNormal;
            }

            return true;
        }

        private static bool TryResolveIndex(
            int rawIndex,
            int currentCount,
            string label,
            long lineNumber,
            out int resolvedIndex,
            out string error)
        {
            resolvedIndex = -1;
            error = null;

            if (rawIndex == 0)
            {
                error = $"{label}索引 0 无效（OBJ 索引从 1 开始）。";
                return false;
            }

            long resolved = rawIndex > 0 ? (long)rawIndex - 1L : (long)currentCount + rawIndex;
            if (resolved < 0 || resolved >= currentCount)
            {
                error = $"{label}索引 {rawIndex} 越界（当前已定义 {currentCount} 个）。";
                return false;
            }

            resolvedIndex = (int)resolved;
            return true;
        }
    }
}
