using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// OBJ 只读语义检测器（S2 第三步）。
    /// 在成功解析出的 ModelDocument 上执行只读检查：不修改文档与源文件，不实现修复。
    /// 解析阶段的语法/指令警告由 ObjModelCodec 提供，本类在其后追加几何、属性、材质与层级一致性问题。
    /// 位置说明：解析器未保存每个 v/vt/vn/f 的源行号，语义问题使用文档下标/名称作为位置；
    /// 语法/索引/浮点等致命解析错误仍由解析器报告并带源行号（line N）。
    /// 报告条数上限：同一问题代码最多逐条列出 MaxIssuesPerCode 条，超出部分合并为一条 issue_limit_reached。
    /// </summary>
    internal static class ObjSemanticInspector
    {
        internal const int MaxIssuesPerCode = 100;
        internal const double ExtremeCoordinateThreshold = 1e15;

        public static ModelInspectionReport BuildReport(ModelDocument document, ModelInspectionReport parseReport)
        {
            if (document == null)
            {
                throw new ArgumentNullException(nameof(document));
            }

            if (parseReport == null)
            {
                throw new ArgumentNullException(nameof(parseReport));
            }

            var collector = new IssueCollector(parseReport);

            InspectDocument(document, collector);

            List<ModelInspectionIssue> issues = collector.Build();
            Dictionary<string, int> actualCounts = collector.BuildActualCounts();
            string summary = BuildSummary(document, issues);
            return ModelInspectionReport.CreateWithTotals(
                parseReport.FormatId,
                parseReport.FilePath,
                parseReport.Capabilities,
                issues,
                summary,
                actualCounts,
                collector.ActualWarningCount);
        }

        // ------------------------------------------------------------------ 检测主流程

        private static void InspectDocument(ModelDocument document, IssueCollector collector)
        {
            var usedMaterials = new bool[document.Materials.Count];

            for (int mi = 0; mi < document.Meshes.Count; mi++)
            {
                ModelMesh mesh = document.Meshes[mi];
                if (mesh == null)
                {
                    continue;
                }

                InspectMesh(document, mesh, mi, usedMaterials, collector);
            }

            InspectMaterials(document, usedMaterials, collector);
            InspectHierarchy(document, collector);
        }

        private static void InspectMesh(
            ModelDocument document,
            ModelMesh mesh,
            int meshIndex,
            bool[] usedMaterials,
            IssueCollector collector)
        {
            int positionCount = mesh.Positions.Count;
            int texCoordCount = mesh.TexCoords.Count;
            int normalCount = mesh.Normals.Count;
            int faceCount = mesh.Faces.Count;

            if (positionCount == 0 && texCoordCount == 0 && normalCount == 0 && faceCount == 0)
            {
                // 解析阶段已为“无顶点且无面”添加 empty_geometry 警告，这里不重复报告。
                return;
            }

            string meshLocation = "网格 #" + meshIndex.ToString(CultureInfo.InvariantCulture);
            if (faceCount == 0)
            {
                collector.Add(
                    ModelIssueSeverity.Warning,
                    "no_faces",
                    "网格包含顶点/属性数据，但没有任何面数据。",
                    meshLocation);
                return;
            }

            // 缺失法线/纹理坐标：只做模型级判断（OBJ 允许整体省略，不视为错误）。
            if (normalCount == 0)
            {
                collector.Add(
                    ModelIssueSeverity.Warning,
                    "missing_normals",
                    $"模型包含 {faceCount} 个面但没有法线数据（vn）；OBJ 允许省略，可能影响光照与着色。",
                    meshLocation);
            }

            if (texCoordCount == 0)
            {
                collector.Add(
                    ModelIssueSeverity.Warning,
                    "missing_texcoords",
                    $"模型包含 {faceCount} 个面但没有纹理坐标（vt）；OBJ 允许省略，贴图可能无法正确映射。",
                    meshLocation);
            }

            // 顶点：异常坐标与重复坐标（按精确浮点坐标比较，-0 与 0 视为相同）。
            var seenPositions = new Dictionary<PositionKey, int>(positionCount);
            for (int i = 0; i < positionCount; i++)
            {
                ModelVector3 p = mesh.Positions[i];
                if (IsExtremeCoordinate(p))
                {
                    collector.Add(
                        ModelIssueSeverity.Warning,
                        "extreme_coordinate",
                        $"顶点 #{i} 的坐标绝对值超过 1e15（{FormatVector(p)}），可能为异常浮点数据。",
                        "顶点 #" + i.ToString(CultureInfo.InvariantCulture));
                }

                var key = new PositionKey(p.X, p.Y, p.Z);
                if (seenPositions.TryGetValue(key, out int firstIndex))
                {
                    collector.Add(
                        ModelIssueSeverity.Warning,
                        "duplicate_vertex",
                        $"顶点 #{i} 与顶点 #{firstIndex} 坐标完全相同（{FormatVector(p)}）。",
                        "顶点 #" + i.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    seenPositions[key] = i;
                }
            }

            // 零法线（方向无效）。
            for (int i = 0; i < normalCount; i++)
            {
                ModelVector3 n = mesh.Normals[i];
                if (n.X == 0f && n.Y == 0f && n.Z == 0f)
                {
                    collector.Add(
                        ModelIssueSeverity.Warning,
                        "zero_normal",
                        $"法线 #{i} 为零向量，无法提供有效方向。",
                        "法线 #" + i.ToString(CultureInfo.InvariantCulture));
                }
            }

            var usedPositions = new bool[positionCount];
            var usedTexCoords = new bool[texCoordCount];
            var usedNormals = new bool[normalCount];
            var distinctPositions = new HashSet<int>();
            int faceWithoutMaterial = 0;
            int firstFaceWithoutMaterial = -1;
            int faceWithoutNode = 0;
            int firstFaceWithoutNode = -1;

            for (int fi = 0; fi < faceCount; fi++)
            {
                ModelFace face = mesh.Faces[fi];
                string faceLocation = "面 #" + fi.ToString(CultureInfo.InvariantCulture);
                if (face == null)
                {
                    collector.Add(
                        ModelIssueSeverity.Warning,
                        "degenerate_face",
                        $"面 #{fi} 为空对象，无法检测几何。",
                        faceLocation);
                    continue;
                }

                int[] positions = face.PositionIndices;
                bool repeatedIndex = false;
                bool hasInvalidPositionIndex = false;
                int firstInvalidCorner = -1;
                int firstInvalidValue = 0;
                distinctPositions.Clear();
                if (positions != null)
                {
                    for (int j = 0; j < positions.Length; j++)
                    {
                        int index = positions[j];
                        if (index < 0 || index >= positionCount)
                        {
                            if (!hasInvalidPositionIndex)
                            {
                                hasInvalidPositionIndex = true;
                                firstInvalidCorner = j;
                                firstInvalidValue = index;
                            }
                        }
                        else
                        {
                            usedPositions[index] = true;
                        }

                        if (!distinctPositions.Add(index))
                        {
                            repeatedIndex = true;
                        }
                    }
                }

                if (positions == null)
                {
                    collector.Add(
                        ModelIssueSeverity.Error,
                        "invalid_face_index",
                        $"面 #{fi} 缺少顶点索引数组，无法判定几何形状。",
                        faceLocation);
                }
                else if (hasInvalidPositionIndex)
                {
                    // 非法索引属于数据错误，必须与正常的“共线/零面积”几何结果区分，不能调用面积判定或误报为零面积。
                    string range = positionCount == 0
                        ? "顶点数组为空"
                        : $"有效范围 0..{positionCount - 1}";
                    collector.Add(
                        ModelIssueSeverity.Error,
                        "invalid_face_index",
                        $"面 #{fi} 的角点 #{firstInvalidCorner} 顶点索引为 {firstInvalidValue}，超出顶点数组范围（{range}）。",
                        faceLocation);
                }
                else if (positions.Length < 3)
                {
                    collector.Add(
                        ModelIssueSeverity.Warning,
                        "degenerate_face",
                        $"面 #{fi} 的角点数少于 3，属于退化面。",
                        faceLocation);
                }
                else if (repeatedIndex)
                {
                    collector.Add(
                        ModelIssueSeverity.Warning,
                        "degenerate_face",
                        $"面 #{fi} 的角点中存在重复顶点索引（{positions.Length} 个角点仅 {distinctPositions.Count} 个不同顶点），属于退化面。",
                        faceLocation);
                }
                else if (ClassifyArea(mesh.Positions, positions) == GeometryAreaClassification.ZeroArea)
                {
                    collector.Add(
                        ModelIssueSeverity.Warning,
                        "zero_area_face",
                        $"面 #{fi} 的顶点共线或位置重合，几何面积为零。",
                        faceLocation);
                }

                int[] texCoords = face.TexCoordIndices;
                if (texCoords != null && texCoords.Length != 0)
                {
                    for (int j = 0; j < texCoords.Length; j++)
                    {
                        int index = texCoords[j];
                        if (index >= 0 && index < texCoordCount)
                        {
                            usedTexCoords[index] = true;
                        }
                    }
                }

                int[] normals = face.NormalIndices;
                if (normals != null && normals.Length != 0)
                {
                    for (int j = 0; j < normals.Length; j++)
                    {
                        int index = normals[j];
                        if (index >= 0 && index < normalCount)
                        {
                            usedNormals[index] = true;
                        }
                    }
                }

                // 材质引用：解析器已保证范围合法；这里对非法引用做防御性 Error 检测。
                int materialIndex = face.MaterialIndex;
                if (materialIndex < -1 || materialIndex >= document.Materials.Count)
                {
                    collector.Add(
                        ModelIssueSeverity.Error,
                        "invalid_material_reference",
                        $"面 #{fi} 的材质索引 {materialIndex} 超出材质列表范围（共 {document.Materials.Count} 个）。",
                        faceLocation);
                }
                else if (materialIndex >= 0)
                {
                    usedMaterials[materialIndex] = true;
                }
                else if (document.Materials.Count > 0)
                {
                    faceWithoutMaterial++;
                    if (firstFaceWithoutMaterial < 0)
                    {
                        firstFaceWithoutMaterial = fi;
                    }
                }

                // 节点归属：同样做防御性范围检查。
                int nodeIndex = face.NodeIndex;
                if (nodeIndex < -1 || nodeIndex >= document.Hierarchy.Count)
                {
                    collector.Add(
                        ModelIssueSeverity.Error,
                        "invalid_node_reference",
                        $"面 #{fi} 的节点索引 {nodeIndex} 超出层级节点范围（共 {document.Hierarchy.Count} 个）。",
                        faceLocation);
                }
                else if (nodeIndex == -1 && document.Hierarchy.Count > 0)
                {
                    faceWithoutNode++;
                    if (firstFaceWithoutNode < 0)
                    {
                        firstFaceWithoutNode = fi;
                    }
                }
            }

            // 未使用数据（Info：不影响几何正确性，但可在修复/优化阶段考虑清理）。
            for (int i = 0; i < positionCount; i++)
            {
                if (!usedPositions[i])
                {
                    collector.Add(
                        ModelIssueSeverity.Info,
                        "unused_vertex",
                        $"顶点 #{i} 未被任何面引用。",
                        "顶点 #" + i.ToString(CultureInfo.InvariantCulture));
                }
            }

            for (int i = 0; i < texCoordCount; i++)
            {
                if (!usedTexCoords[i])
                {
                    collector.Add(
                        ModelIssueSeverity.Info,
                        "unused_texcoord",
                        $"纹理坐标 #{i} 未被任何面引用。",
                        "纹理坐标 #" + i.ToString(CultureInfo.InvariantCulture));
                }
            }

            for (int i = 0; i < normalCount; i++)
            {
                if (!usedNormals[i])
                {
                    collector.Add(
                        ModelIssueSeverity.Info,
                        "unused_normal",
                        $"法线 #{i} 未被任何面引用。",
                        "法线 #" + i.ToString(CultureInfo.InvariantCulture));
                }
            }

            if (faceWithoutMaterial > 0)
            {
                collector.Add(
                    ModelIssueSeverity.Info,
                    "face_without_material",
                    $"{faceWithoutMaterial} 个面未指定材质（位于 usemtl 之前或空 usemtl 之后），首个为面 #{firstFaceWithoutMaterial}。",
                    "面 #" + firstFaceWithoutMaterial.ToString(CultureInfo.InvariantCulture));
            }

            if (faceWithoutNode > 0)
            {
                collector.Add(
                    ModelIssueSeverity.Info,
                    "face_without_node",
                    $"{faceWithoutNode} 个面未归属任何对象/分组节点，首个为面 #{firstFaceWithoutNode}。",
                    "面 #" + firstFaceWithoutNode.ToString(CultureInfo.InvariantCulture));
            }
        }

        private static void InspectMaterials(ModelDocument document, bool[] usedMaterials, IssueCollector collector)
        {
            for (int i = 0; i < document.Materials.Count; i++)
            {
                if (!usedMaterials[i])
                {
                    string name = document.Materials[i]?.Name ?? string.Empty;
                    collector.Add(
                        ModelIssueSeverity.Info,
                        "unused_material",
                        $"材质「{name}」已声明但未被任何面引用。",
                        $"材质 #{i}「{name}」");
                }
            }

            if (document.Materials.Count > 0 && document.MaterialLibraryReferences.Count == 0)
            {
                string firstName = document.Materials[0]?.Name ?? string.Empty;
                collector.Add(
                    ModelIssueSeverity.Info,
                    "materials_without_mtllib",
                    $"已使用 usemtl 声明 {document.Materials.Count} 个材质，但未声明 mtllib 材质库引用；无法在文件中确认材质定义来源。",
                    $"材质 #0「{firstName}」");
            }

            if (document.MaterialLibraryReferences.Count > 0 && document.Materials.Count == 0)
            {
                collector.Add(
                    ModelIssueSeverity.Info,
                    "mtllib_without_materials",
                    $"已声明 {document.MaterialLibraryReferences.Count} 个 mtllib 材质库引用（首个：{document.MaterialLibraryReferences[0]}），但未使用任何 usemtl 材质。",
                    $"材质库引用「{document.MaterialLibraryReferences[0]}」");
            }
        }

        private static void InspectHierarchy(ModelDocument document, IssueCollector collector)
        {
            int count = document.Hierarchy.Count;
            if (count == 0)
            {
                return;
            }

            var hasFace = new bool[count];
            for (int mi = 0; mi < document.Meshes.Count; mi++)
            {
                ModelMesh mesh = document.Meshes[mi];
                if (mesh == null)
                {
                    continue;
                }

                for (int fi = 0; fi < mesh.Faces.Count; fi++)
                {
                    ModelFace face = mesh.Faces[fi];
                    if (face == null)
                    {
                        continue;
                    }

                    int nodeIndex = face.NodeIndex;
                    if (nodeIndex >= 0 && nodeIndex < count)
                    {
                        hasFace[nodeIndex] = true;
                    }
                }
            }

            // 将“有面”沿父链传播到祖先节点（避免把仅含分组的对象误报为空节点）。
            for (int i = 0; i < count; i++)
            {
                if (!hasFace[i])
                {
                    continue;
                }

                int current = i;
                int guard = 0;
                while (current >= 0 && current < count && guard <= count)
                {
                    hasFace[current] = true;
                    ModelNode currentNode = document.Hierarchy[current];
                    if (currentNode == null)
                    {
                        break;
                    }

                    current = currentNode.ParentIndex;
                    guard++;
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (!hasFace[i])
                {
                    string name = document.Hierarchy[i]?.Name ?? string.Empty;
                    collector.Add(
                        ModelIssueSeverity.Info,
                        "empty_node",
                        $"层级节点「{name}」及其子节点均没有归属面。",
                        $"节点 #{i}「{name}」");
                }
            }

            // 同级节点重名（Info：OBJ 并不要求名称唯一，但会造成对象/分组引用歧义）。
            var seenNames = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                ModelNode node = document.Hierarchy[i];
                if (node == null || string.IsNullOrEmpty(node.Name))
                {
                    continue;
                }

                string key = node.ParentIndex.ToString(CultureInfo.InvariantCulture) + "\u0001" + node.Name;
                if (seenNames.TryGetValue(key, out int firstIndex))
                {
                    collector.Add(
                        ModelIssueSeverity.Info,
                        "duplicate_node_name",
                        $"同级节点名称「{node.Name}」重复（首次出现于节点 #{firstIndex}）。",
                        $"节点 #{i}「{node.Name}」");
                }
                else
                {
                    seenNames[key] = i;
                }
            }
        }

        // ------------------------------------------------------------------ 几何辅助

        private static bool IsExtremeCoordinate(ModelVector3 value)
        {
            return Math.Abs((double)value.X) > ExtremeCoordinateThreshold ||
                   Math.Abs((double)value.Y) > ExtremeCoordinateThreshold ||
                   Math.Abs((double)value.Z) > ExtremeCoordinateThreshold;
        }

        internal enum GeometryAreaClassification
        {
            NonZeroArea = 0,
            ZeroArea = 1,
            InvalidData = 2
        }

        /// <summary>
        /// 带索引防御的面面积分类：先校验顶点数组、角点数组与全部索引范围（负数/越界/空数组/少于 3 个角点均视为非法数据），
        /// 校验通过后再用 Newell 法求多边形面积向量（相对最大边长平方判定零面积）。
        /// 合法数据的面积判定公式与阈值与既有实现完全一致。
        /// </summary>
        internal static GeometryAreaClassification ClassifyArea(List<ModelVector3> positions, int[] indices)
        {
            if (positions == null || indices == null || indices.Length < 3)
            {
                return GeometryAreaClassification.InvalidData;
            }

            int positionCount = positions.Count;
            if (positionCount == 0)
            {
                return GeometryAreaClassification.InvalidData;
            }

            for (int j = 0; j < indices.Length; j++)
            {
                if (indices[j] < 0 || indices[j] >= positionCount)
                {
                    return GeometryAreaClassification.InvalidData;
                }
            }

            double nx = 0d;
            double ny = 0d;
            double nz = 0d;
            double maxEdgeSq = 0d;
            int count = indices.Length;
            for (int j = 0; j < count; j++)
            {
                ModelVector3 a = positions[indices[j]];
                ModelVector3 b = positions[indices[(j + 1) % count]];
                double ax = a.X, ay = a.Y, az = a.Z;
                double bx = b.X, by = b.Y, bz = b.Z;
                nx += (ay - by) * (az + bz);
                ny += (az - bz) * (ax + bx);
                nz += (ax - bx) * (ay + by);
                double dx = ax - bx;
                double dy = ay - by;
                double dz = az - bz;
                double edgeSq = dx * dx + dy * dy + dz * dz;
                if (edgeSq > maxEdgeSq)
                {
                    maxEdgeSq = edgeSq;
                }
            }

            if (maxEdgeSq <= 0d)
            {
                return GeometryAreaClassification.ZeroArea;
            }

            double normalLength = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            return normalLength <= 1e-10 * maxEdgeSq
                ? GeometryAreaClassification.ZeroArea
                : GeometryAreaClassification.NonZeroArea;
        }

        private static string FormatVector(ModelVector3 value)
        {
            return value.X.ToString("G9", CultureInfo.InvariantCulture) + ", " +
                   value.Y.ToString("G9", CultureInfo.InvariantCulture) + ", " +
                   value.Z.ToString("G9", CultureInfo.InvariantCulture);
        }

        private static string BuildSummary(ModelDocument document, List<ModelInspectionIssue> issues)
        {
            int errors = 0;
            int warnings = 0;
            int infos = 0;
            for (int i = 0; i < issues.Count; i++)
            {
                switch (issues[i].Severity)
                {
                    case ModelIssueSeverity.Error:
                        errors++;
                        break;
                    case ModelIssueSeverity.Warning:
                        warnings++;
                        break;
                    default:
                        infos++;
                        break;
                }
            }

            int positions = 0;
            int texCoords = 0;
            int normals = 0;
            int faces = 0;
            for (int mi = 0; mi < document.Meshes.Count; mi++)
            {
                ModelMesh mesh = document.Meshes[mi];
                if (mesh == null)
                {
                    continue;
                }

                positions += mesh.Positions.Count;
                texCoords += mesh.TexCoords.Count;
                normals += mesh.Normals.Count;
                faces += mesh.Faces.Count;
            }

            var builder = new StringBuilder();
            builder.Append("OBJ 只读检测完成：错误 ").Append(errors)
                .Append("，警告 ").Append(warnings)
                .Append("，提示 ").Append(infos)
                .Append("；顶点 ").Append(positions)
                .Append("，纹理坐标 ").Append(texCoords)
                .Append("，法线 ").Append(normals)
                .Append("，面 ").Append(faces)
                .Append("，层级节点 ").Append(document.Hierarchy.Count)
                .Append("，材质 ").Append(document.Materials.Count)
                .Append("。");
            return builder.ToString();
        }

        private readonly struct PositionKey : IEquatable<PositionKey>
        {
            private readonly float _x;
            private readonly float _y;
            private readonly float _z;

            public PositionKey(float x, float y, float z)
            {
                _x = x == 0f ? 0f : x;
                _y = y == 0f ? 0f : y;
                _z = z == 0f ? 0f : z;
            }

            public bool Equals(PositionKey other)
            {
                return _x == other._x && _y == other._y && _z == other._z;
            }

            public override bool Equals(object obj)
            {
                return obj is PositionKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = _x.GetHashCode();
                    hash = (hash * 397) ^ _y.GetHashCode();
                    hash = (hash * 397) ^ _z.GetHashCode();
                    return hash;
                }
            }
        }

        // ------------------------------------------------------------------ 问题收集（按代码限额）

        private sealed class IssueCollector
        {
            private readonly List<ModelInspectionIssue> _existing = new List<ModelInspectionIssue>();
            private readonly List<ModelInspectionIssue> _issues = new List<ModelInspectionIssue>();
            private readonly Dictionary<string, int> _actualCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            private readonly Dictionary<string, int> _semanticCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            private readonly Dictionary<string, OverflowEntry> _overflow = new Dictionary<string, OverflowEntry>(StringComparer.Ordinal);
            private readonly List<string> _overflowOrder = new List<string>();

            private sealed class OverflowEntry
            {
                public ModelIssueSeverity Severity;
                public string FirstOmittedLocation;
            }

            public IssueCollector(ModelInspectionReport parseReport)
            {
                if (parseReport != null)
                {
                    for (int i = 0; i < parseReport.Issues.Count; i++)
                    {
                        ModelInspectionIssue issue = parseReport.Issues[i];
                        if (issue == null)
                        {
                            continue;
                        }

                        _existing.Add(issue);
                    }

                    // 继承解析阶段的真实问题总数（含被解析警告上限截断、未逐条列出的警告），
                    // 避免 Inspect 报告丢失解析阶段截断计数或把截断提示当成真实问题。
                    foreach (KeyValuePair<string, int> pair in parseReport.ActualCodeCounts)
                    {
                        if (!string.IsNullOrEmpty(pair.Key) &&
                            !string.Equals(pair.Key, "issue_limit_reached", StringComparison.Ordinal) &&
                            pair.Value > 0)
                        {
                            _actualCounts[pair.Key] = pair.Value;
                        }
                    }

                    _actualWarningCount = parseReport.ActualWarningCount;
                }
            }

            private int _actualWarningCount;
            public int ActualWarningCount => _actualWarningCount;

            /// <summary>各问题代码的实际总数（包含被展示上限截断的条目；不含 issue_limit_reached 提示）。</summary>
            public Dictionary<string, int> BuildActualCounts()
            {
                return new Dictionary<string, int>(_actualCounts, StringComparer.Ordinal);
            }

            public void Add(ModelIssueSeverity severity, string code, string message, string location)
            {
                _actualCounts.TryGetValue(code, out int actualCount);
                actualCount++;
                _actualCounts[code] = actualCount;
                if (severity == ModelIssueSeverity.Warning)
                {
                    _actualWarningCount++;
                }

                _semanticCounts.TryGetValue(code, out int semanticCount);
                semanticCount++;
                _semanticCounts[code] = semanticCount;
                if (semanticCount <= MaxIssuesPerCode)
                {
                    _issues.Add(new ModelInspectionIssue(severity, code, message, location ?? string.Empty));
                    return;
                }

                if (!_overflow.ContainsKey(code))
                {
                    _overflow[code] = new OverflowEntry
                    {
                        Severity = severity,
                        FirstOmittedLocation = location ?? string.Empty
                    };
                    _overflowOrder.Add(code);
                }
            }

            public List<ModelInspectionIssue> Build()
            {
                var result = new List<ModelInspectionIssue>(_existing.Count + _issues.Count + _overflowOrder.Count);
                result.AddRange(_existing);
                result.AddRange(_issues);
                for (int i = 0; i < _overflowOrder.Count; i++)
                {
                    string code = _overflowOrder[i];
                    OverflowEntry entry = _overflow[code];
                    int total = _actualCounts[code];
                    int omitted = _semanticCounts[code] - MaxIssuesPerCode;
                    string message =
                        $"「{code}」类问题共 {total} 个，报告仅列出前 {MaxIssuesPerCode} 个，另有 {omitted} 个未逐条列出" +
                        $"（首个未列出位置：{entry.FirstOmittedLocation}）。";
                    result.Add(new ModelInspectionIssue(
                        entry.Severity,
                        "issue_limit_reached",
                        message,
                        entry.FirstOmittedLocation));
                }

                return result;
            }
        }
    }
}
