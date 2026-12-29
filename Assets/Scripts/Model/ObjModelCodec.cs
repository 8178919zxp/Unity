using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// OBJ 只读解析原型（S2 第一步）。仅实现 Read / Inspect，不实现写入与修复：
    /// - 支持 v / vt / vn / f / o / g / mtllib / usemtl；
    /// - 支持正索引、负索引与 v、v/vt、v//vn、v/vt/vn 四种面角点形式；
    /// - 多边形面保留原始顶点数量与顺序，不做三角化；
    /// - 未知指令忽略但按指令聚合记录警告，不静默丢弃；
    /// - 对越界索引、NaN/Infinity、格式错误、超长行、超大文件与资源上限返回明确错误，不崩溃。
    /// 映射说明：所有 v/vt/vn 按源文件顺序保存在单个 ModelMesh 中（保持原始索引），
    /// o/g 映射为 ModelDocument.Hierarchy 节点，面通过 ModelFace.NodeIndex 归属当前节点；
    /// mtllib 映射为 ModelDocument.MaterialLibraryReferences（不解析 MTL 内容）；
    /// usemtl 映射为 ModelDocument.Materials 并以 ModelFace.MaterialIndex 引用。
    /// 当前原型不声明 Write / Textures / Skins / Animations 能力。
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

        private static readonly char[] WhitespaceChars = { ' ', '\t' };
        private static readonly string[] ObjExtensions = { ".obj" };

        private static readonly ModelCapabilities ObjCapabilities =
            ModelCapabilities.Recognize |
            ModelCapabilities.Read |
            ModelCapabilities.Inspect |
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

        /// <summary>本原型不实现写入，始终返回 false。</summary>
        public bool CanWrite(string extension)
        {
            return false;
        }

        public ModelReadResult Read(string fullPath)
        {
            return Parse(fullPath).ReadResult;
        }

        public ModelInspectionReport Inspect(string fullPath)
        {
            return Parse(fullPath).Report;
        }

        /// <summary>本原型不实现 OBJ 写入与修复，统一返回 UnsupportedCapability。</summary>
        public ModelWriteResult Write(ModelDocument document, string outputPath, ModelWriteOptions options)
        {
            return ModelWriteResult.Failed(
                ModelErrorCode.UnsupportedCapability,
                "OBJ 写入与修复尚未实现：当前版本仅提供只读解析原型。");
        }

        // ------------------------------------------------------------------ 解析入口与文件级检查

        private static ParseOutcome Parse(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return CreateFailure(ModelErrorCode.InvalidPath, "OBJ 文件路径为空。", string.Empty);
            }

            string resolvedPath;
            try
            {
                resolvedPath = Path.GetFullPath(fullPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is SecurityException)
            {
                return CreateFailure(ModelErrorCode.InvalidPath, $"OBJ 文件路径非法：{fullPath}（{ex.Message}）", fullPath);
            }

            if (Directory.Exists(resolvedPath))
            {
                return CreateFailure(ModelErrorCode.InvalidPath, $"路径是目录而不是 OBJ 文件：{resolvedPath}", resolvedPath);
            }

            if (!File.Exists(resolvedPath))
            {
                return CreateFailure(ModelErrorCode.FileNotFound, $"OBJ 文件不存在：{resolvedPath}", resolvedPath);
            }

            long fileSize;
            try
            {
                var fileInfo = new FileInfo(resolvedPath);
                if (!fileInfo.Exists)
                {
                    return CreateFailure(ModelErrorCode.FileNotFound, $"OBJ 文件不存在：{resolvedPath}", resolvedPath);
                }

                fileSize = fileInfo.Length;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return CreateFailure(ModelErrorCode.Unreadable, $"无法读取 OBJ 文件信息：{ex.Message}", resolvedPath);
            }
            catch (Exception ex)
            {
                return CreateFailure(
                    ModelErrorCode.UnexpectedError,
                    $"读取 OBJ 文件信息时发生异常：{ex.GetType().Name}: {ex.Message}",
                    resolvedPath);
            }

            if (fileSize <= 0)
            {
                return CreateFailure(ModelErrorCode.InvalidData, $"OBJ 文件为空（0 字节）：{resolvedPath}", resolvedPath);
            }

            if (fileSize > MaxFileSizeBytes)
            {
                return CreateFailure(
                    ModelErrorCode.LimitExceeded,
                    $"OBJ 文件过大：{fileSize} 字节，超过解析上限 {MaxFileSizeBytes} 字节。",
                    resolvedPath);
            }

            var parser = new ObjParser(resolvedPath);
            try
            {
                using (var stream = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false, bufferSize: 8192))
                {
                    return parser.Parse(reader);
                }
            }
            catch (DecoderFallbackException ex)
            {
                return parser.CreateFailure(ModelErrorCode.InvalidFormat, $"OBJ 文件包含无效的 UTF-8 字节序列：{ex.Message}");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return parser.CreateFailure(ModelErrorCode.Unreadable, $"无法读取 OBJ 文件：{ex.Message}");
            }
            catch (Exception ex)
            {
                return parser.CreateFailure(
                    ModelErrorCode.UnexpectedError,
                    $"解析 OBJ 文件时发生异常：{ex.GetType().Name}: {ex.Message}");
            }
        }

        private static ParseOutcome CreateFailure(ModelErrorCode errorCode, string message, string pathForReport)
        {
            ModelInspectionReport report = ModelInspectionReport.Unsupported(
                FormatIdValue,
                pathForReport,
                ObjCapabilities,
                message,
                errorCode);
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
            public LineError(ModelErrorCode code, string message)
            {
                Code = code;
                Message = message;
            }

            public ModelErrorCode Code { get; }
            public string Message { get; }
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
            private readonly Dictionary<string, UnknownDirectiveInfo> _unknownByKey =
                new Dictionary<string, UnknownDirectiveInfo>(StringComparer.OrdinalIgnoreCase);
            private readonly List<UnknownDirectiveInfo> _unknownOrder = new List<UnknownDirectiveInfo>();

            private int _positionExtraCount;
            private long _positionExtraFirstLine;
            private int _texCoordShortCount;
            private long _texCoordShortFirstLine;
            private int _texCoordExtraCount;
            private long _texCoordExtraFirstLine;
            private int _normalExtraCount;
            private long _normalExtraFirstLine;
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
                        return CreateFailure(error.Code, error.Message);
                    }
                }

                return BuildSuccess();
            }

            public ParseOutcome CreateFailure(ModelErrorCode errorCode, string message)
            {
                ModelInspectionReport report = ModelInspectionReport.Unsupported(
                    FormatIdValue,
                    _resolvedPath,
                    ObjCapabilities,
                    message,
                    errorCode);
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

                var issues = new List<ModelInspectionIssue>(_warningIssues);
                if (_materialLibraries.Count > 0)
                {
                    issues.Add(new ModelInspectionIssue(
                        ModelIssueSeverity.Info,
                        "mtl_not_parsed",
                        $"引用 {_materialLibraries.Count} 个材质库文件（首个：{_materialLibraries[0]}），当前只读原型仅记录引用，未解析 MTL 内容。"));
                }

                string summary =
                    $"OBJ 只读解析完成：顶点 {_positions.Count}，纹理坐标 {_texCoords.Count}，法线 {_normals.Count}，" +
                    $"面 {_faces.Count}，层级节点 {_hierarchy.Count}，材质 {_materials.Count}，" +
                    $"材质库引用 {_materialLibraries.Count}，警告 {_warningIssues.Count}。";
                ModelInspectionReport report = ModelInspectionReport.Create(
                    FormatIdValue,
                    _resolvedPath,
                    ObjCapabilities,
                    issues,
                    summary);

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
                    return Syntax(lineNumber, "v 指令包含无效数值（不允许 NaN、Infinity 或非数字）。");
                }

                if (tokens.Length > 3)
                {
                    if (_positionExtraCount == 0)
                    {
                        _positionExtraFirstLine = lineNumber;
                    }

                    _positionExtraCount++;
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
                    return Syntax(lineNumber, "vt 指令包含无效数值（不允许 NaN、Infinity 或非数字）。");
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
                    return Syntax(lineNumber, "vt 指令包含无效数值（不允许 NaN、Infinity 或非数字）。");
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
                    return Syntax(lineNumber, "vn 指令包含无效数值（不允许 NaN、Infinity 或非数字）。");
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
                        return Syntax(lineNumber, error);
                    }

                    if (!TryResolveIndex(rawPosition, _positions.Count, "顶点", lineNumber, out int positionIndex, out error))
                    {
                        return Syntax(lineNumber, error);
                    }

                    positionIndices[i] = positionIndex;

                    if (rawTexCoord.HasValue)
                    {
                        if (!TryResolveIndex(rawTexCoord.Value, _texCoords.Count, "纹理坐标", lineNumber, out int texCoordIndex, out error))
                        {
                            return Syntax(lineNumber, error);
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
                            return Syntax(lineNumber, error);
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
                    AddWarning(
                        "empty_directive_argument",
                        $"第 {lineNumber} 行：o 指令缺少对象名，已创建空名称对象节点。",
                        $"line {lineNumber}");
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
                    AddWarning(
                        "empty_directive_argument",
                        $"第 {lineNumber} 行：g 指令缺少组名，后续面归属当前对象节点（或根）。",
                        $"line {lineNumber}");
                    _currentGroupIndex = -1;
                    _currentNodeIndex = _currentObjectIndex;
                    return null;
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
                    AddWarning(
                        "empty_directive_argument",
                        $"第 {lineNumber} 行：mtllib 指令缺少材质库文件名，已忽略。",
                        $"line {lineNumber}");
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
                    AddWarning(
                        "empty_directive_argument",
                        $"第 {lineNumber} 行：usemtl 指令缺少材质名称，后续面不关联材质。",
                        $"line {lineNumber}");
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
                if (!_unknownByKey.TryGetValue(key, out UnknownDirectiveInfo info))
                {
                    info = new UnknownDirectiveInfo { Keyword = keyword, Count = 0, FirstLine = lineNumber };
                    _unknownByKey[key] = info;
                    _unknownOrder.Add(info);
                }

                info.Count++;
            }

            private void AddWarning(string code, string message, string location)
            {
                _warnings.Add(message);
                _warningIssues.Add(new ModelInspectionIssue(ModelIssueSeverity.Warning, code, message, location));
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
                    AddWarning(
                        "unsupported_directive",
                        $"未识别的 OBJ 指令「{info.Keyword}」已忽略，共 {info.Count} 行（首次出现在第 {info.FirstLine} 行）。",
                        $"line {info.FirstLine}");
                }

                if (_positionExtraCount > 0)
                {
                    AddWarning(
                        "unsupported_component",
                        $"v 指令包含超过 3 个分量（例如齐次坐标 w 或顶点颜色），当前 ModelVector3 未保存这些分量，已忽略（共 {_positionExtraCount} 行，首次出现在第 {_positionExtraFirstLine} 行）。",
                        $"line {_positionExtraFirstLine}");
                }

                if (_texCoordShortCount > 0)
                {
                    AddWarning(
                        "partial_component",
                        $"vt 指令仅包含 1 个分量，v 分量按 0 处理（共 {_texCoordShortCount} 行，首次出现在第 {_texCoordShortFirstLine} 行）。",
                        $"line {_texCoordShortFirstLine}");
                }

                if (_texCoordExtraCount > 0)
                {
                    AddWarning(
                        "unsupported_component",
                        $"vt 指令包含超过 2 个分量（例如 w 分量），当前 ModelVector2 未保存这些分量，已忽略（共 {_texCoordExtraCount} 行，首次出现在第 {_texCoordExtraFirstLine} 行）。",
                        $"line {_texCoordExtraFirstLine}");
                }

                if (_normalExtraCount > 0)
                {
                    AddWarning(
                        "unsupported_component",
                        $"vn 指令包含超过 3 个数值，已忽略多余分量（共 {_normalExtraCount} 行，首次出现在第 {_normalExtraFirstLine} 行）。",
                        $"line {_normalExtraFirstLine}");
                }
            }

            private static LineError Syntax(long lineNumber, string detail)
            {
                return new LineError(ModelErrorCode.InvalidFormat, $"第 {lineNumber} 行：{detail}");
            }

            private static LineError Limit(long lineNumber, string detail)
            {
                return new LineError(ModelErrorCode.LimitExceeded, $"第 {lineNumber} 行：{detail}");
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
