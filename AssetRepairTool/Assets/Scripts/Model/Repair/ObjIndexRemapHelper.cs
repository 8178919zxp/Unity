using System;
using System.Collections.Generic;

namespace AssetRepairTool.Model
{
    /// <summary>OBJ 未使用数据修复作用的属性类别。</summary>
    internal enum ObjRepairAttribute
    {
        Position,
        TexCoord,
        Normal
    }

    /// <summary>
    /// OBJ 未使用数据修复的公共辅助类（纯内存、无磁盘读写）：
    /// - 完整校验输入文档的数据模型契约（索引范围、长度、材质/节点引用等），非法输入明确失败；
    /// - 深拷贝整个 ModelDocument（含所有可变集合、节点、材质、纹理与面数组），不共享任何可变对象；
    /// - 计算属性使用情况、生成旧索引到新索引映射并按原始顺序重映射面索引。
    /// </summary>
    internal static class ObjIndexRemapHelper
    {
        private sealed class MeshRemapPlan
        {
            public int[] Map;
            public int OldCount;
            public int NewCount;
            public int RemovedCount;
        }

        public static ModelRepairRuleResult ApplyAttributeRemap(
            string ruleId,
            string attributeLabel,
            ModelRepairContext context,
            ObjRepairAttribute attribute)
        {
            if (context == null)
            {
                return ModelRepairRuleResult.Failed(ruleId, "修复上下文为空，无法执行修复。");
            }

            ModelDocument source = context.Document;
            if (source == null)
            {
                return ModelRepairRuleResult.Failed(ruleId, "模型文档为空，无法执行修复。");
            }

            if (source.Meshes.Count == 0)
            {
                return ModelRepairRuleResult.Failed(ruleId, "模型文档为空：没有网格数据，无法执行修复。");
            }

            string validationError = ValidateDocument(source);
            if (validationError != null)
            {
                return ModelRepairRuleResult.Failed(ruleId, "模型文档不符合数据模型契约，已拒绝修复：" + validationError);
            }

            // 先在所有网格上统计使用情况并生成映射；任何非法情况已在 ValidateDocument 中拒绝。
            var plans = new List<MeshRemapPlan>(source.Meshes.Count);
            int totalRemoved = 0;
            for (int mi = 0; mi < source.Meshes.Count; mi++)
            {
                ModelMesh mesh = source.Meshes[mi];
                var plan = new MeshRemapPlan();
                if (mesh.Faces.Count == 0)
                {
                    // 无面模型：检测器仅报告 no_faces，不报告 unused_*；规则不做任何删除，保留原始数据。
                    plan.Map = Array.Empty<int>();
                    plan.OldCount = 0;
                    plan.NewCount = 0;
                    plan.RemovedCount = 0;
                    plans.Add(plan);
                    continue;
                }

                bool[] used = BuildUsage(mesh, attribute);
                plan.Map = BuildIndexMap(used, out int removedCount);
                plan.OldCount = used.Length;
                plan.RemovedCount = removedCount;
                plan.NewCount = used.Length - removedCount;
                totalRemoved += removedCount;
                plans.Add(plan);
            }

            // 无论是否删除数据都返回完整深拷贝，保证返回值与输入不共享可变集合/对象。
            ModelDocument result = DeepCloneDocument(source);
            if (totalRemoved == 0)
            {
                return ModelRepairRuleResult.Succeeded(
                    ruleId,
                    result,
                    0,
                    $"未发现未使用{attributeLabel}，无需删除。");
            }

            for (int mi = 0; mi < result.Meshes.Count; mi++)
            {
                MeshRemapPlan plan = plans[mi];
                if (plan.RemovedCount == 0)
                {
                    continue;
                }

                RemapMesh(result.Meshes[mi], attribute, plan);
            }

            return ModelRepairRuleResult.Succeeded(
                ruleId,
                result,
                totalRemoved,
                $"已删除未使用{attributeLabel} {totalRemoved} 个。");
        }

        /// <summary>深拷贝文档：所有集合、节点、材质、纹理与面数组均重新创建，不共享任何可变引用。</summary>
        public static ModelDocument DeepCloneDocument(ModelDocument source)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            var clone = new ModelDocument(source.SourceFormat, source.Capabilities, source.SourcePath);

            for (int i = 0; i < source.Hierarchy.Count; i++)
            {
                ModelNode node = source.Hierarchy[i];
                clone.Hierarchy.Add(node == null
                    ? null
                    : new ModelNode
                    {
                        Name = node.Name,
                        ParentIndex = node.ParentIndex,
                        MeshIndex = node.MeshIndex
                    });
            }

            for (int i = 0; i < source.Meshes.Count; i++)
            {
                clone.Meshes.Add(CloneMesh(source.Meshes[i]));
            }

            for (int i = 0; i < source.Materials.Count; i++)
            {
                ModelMaterial material = source.Materials[i];
                clone.Materials.Add(material == null
                    ? null
                    : new ModelMaterial
                    {
                        Name = material.Name,
                        DiffuseColor = material.DiffuseColor,
                        DiffuseTextureIndex = material.DiffuseTextureIndex
                    });
            }

            for (int i = 0; i < source.Textures.Count; i++)
            {
                ModelTexture texture = source.Textures[i];
                clone.Textures.Add(texture == null
                    ? null
                    : new ModelTexture
                    {
                        Name = texture.Name,
                        Path = texture.Path,
                        IsEmbedded = texture.IsEmbedded
                    });
            }

            clone.MaterialLibraryReferences.AddRange(source.MaterialLibraryReferences);
            clone.Warnings.AddRange(source.Warnings);
            return clone;
        }

        private static ModelMesh CloneMesh(ModelMesh source)
        {
            var clone = new ModelMesh { Name = source.Name };
            clone.Positions.AddRange(source.Positions);
            clone.TexCoords.AddRange(source.TexCoords);
            clone.Normals.AddRange(source.Normals);
            for (int i = 0; i < source.Faces.Count; i++)
            {
                clone.Faces.Add(CloneFace(source.Faces[i]));
            }

            return clone;
        }

        private static ModelFace CloneFace(ModelFace face)
        {
            return new ModelFace(
                face.PositionIndices,
                ToConstructorArray(face.TexCoordIndices),
                ToConstructorArray(face.NormalIndices),
                face.MaterialIndex)
            {
                NodeIndex = face.NodeIndex
            };
        }

        private static int[] ToConstructorArray(int[] indices)
        {
            return indices == null || indices.Length == 0 ? null : indices;
        }

        private static bool[] BuildUsage(ModelMesh mesh, ObjRepairAttribute attribute)
        {
            switch (attribute)
            {
                case ObjRepairAttribute.Position:
                {
                    var used = new bool[mesh.Positions.Count];
                    for (int fi = 0; fi < mesh.Faces.Count; fi++)
                    {
                        int[] indices = mesh.Faces[fi].PositionIndices;
                        for (int j = 0; j < indices.Length; j++)
                        {
                            used[indices[j]] = true;
                        }
                    }

                    return used;
                }

                case ObjRepairAttribute.TexCoord:
                {
                    var used = new bool[mesh.TexCoords.Count];
                    for (int fi = 0; fi < mesh.Faces.Count; fi++)
                    {
                        int[] indices = mesh.Faces[fi].TexCoordIndices;
                        for (int j = 0; j < indices.Length; j++)
                        {
                            if (indices[j] >= 0)
                            {
                                used[indices[j]] = true;
                            }
                        }
                    }

                    return used;
                }

                default:
                {
                    var used = new bool[mesh.Normals.Count];
                    for (int fi = 0; fi < mesh.Faces.Count; fi++)
                    {
                        int[] indices = mesh.Faces[fi].NormalIndices;
                        for (int j = 0; j < indices.Length; j++)
                        {
                            if (indices[j] >= 0)
                            {
                                used[indices[j]] = true;
                            }
                        }
                    }

                    return used;
                }
            }
        }

        private static int[] BuildIndexMap(bool[] used, out int removedCount)
        {
            var map = new int[used.Length];
            int next = 0;
            int removed = 0;
            for (int i = 0; i < used.Length; i++)
            {
                if (used[i])
                {
                    map[i] = next++;
                }
                else
                {
                    map[i] = -1;
                    removed++;
                }
            }

            removedCount = removed;
            return map;
        }

        private static void RemapMesh(ModelMesh mesh, ObjRepairAttribute attribute, MeshRemapPlan plan)
        {
            switch (attribute)
            {
                case ObjRepairAttribute.Position:
                {
                    var kept = new List<ModelVector3>(plan.NewCount);
                    for (int i = 0; i < mesh.Positions.Count; i++)
                    {
                        if (plan.Map[i] >= 0)
                        {
                            kept.Add(mesh.Positions[i]);
                        }
                    }

                    mesh.Positions.Clear();
                    mesh.Positions.AddRange(kept);
                    break;
                }

                case ObjRepairAttribute.TexCoord:
                {
                    var kept = new List<ModelVector2>(plan.NewCount);
                    for (int i = 0; i < mesh.TexCoords.Count; i++)
                    {
                        if (plan.Map[i] >= 0)
                        {
                            kept.Add(mesh.TexCoords[i]);
                        }
                    }

                    mesh.TexCoords.Clear();
                    mesh.TexCoords.AddRange(kept);
                    break;
                }

                default:
                {
                    var kept = new List<ModelVector3>(plan.NewCount);
                    for (int i = 0; i < mesh.Normals.Count; i++)
                    {
                        if (plan.Map[i] >= 0)
                        {
                            kept.Add(mesh.Normals[i]);
                        }
                    }

                    mesh.Normals.Clear();
                    mesh.Normals.AddRange(kept);
                    break;
                }
            }

            // 重建面：保留面顺序、角点数量/顺序、材质与节点索引；被修复属性的索引按映射重写。
            var remappedFaces = new List<ModelFace>(mesh.Faces.Count);
            for (int fi = 0; fi < mesh.Faces.Count; fi++)
            {
                ModelFace face = mesh.Faces[fi];
                int[] positions = face.PositionIndices;
                int[] texCoords = face.TexCoordIndices;
                int[] normals = face.NormalIndices;

                switch (attribute)
                {
                    case ObjRepairAttribute.Position:
                        positions = RemapRequiredIndices(positions, plan.Map);
                        break;
                    case ObjRepairAttribute.TexCoord:
                        texCoords = RemapOptionalIndices(texCoords, plan.Map, plan.NewCount);
                        break;
                    default:
                        normals = RemapOptionalIndices(normals, plan.Map, plan.NewCount);
                        break;
                }

                var remapped = new ModelFace(
                    positions,
                    ToConstructorArray(texCoords),
                    ToConstructorArray(normals),
                    face.MaterialIndex)
                {
                    NodeIndex = face.NodeIndex
                };
                remappedFaces.Add(remapped);
            }

            mesh.Faces.Clear();
            mesh.Faces.AddRange(remappedFaces);
        }

        private static int[] RemapRequiredIndices(int[] indices, int[] map)
        {
            var result = new int[indices.Length];
            for (int i = 0; i < indices.Length; i++)
            {
                result[i] = map[indices[i]];
            }

            return result;
        }

        private static int[] RemapOptionalIndices(int[] indices, int[] map, int newCount)
        {
            if (indices == null || indices.Length == 0)
            {
                return Array.Empty<int>();
            }

            // 所有该属性数据均被删除：规范化为空数组，保留“无该属性”语义。
            if (newCount == 0)
            {
                return Array.Empty<int>();
            }

            var result = new int[indices.Length];
            for (int i = 0; i < indices.Length; i++)
            {
                int oldIndex = indices[i];
                result[i] = oldIndex < 0 ? -1 : map[oldIndex];
            }

            return result;
        }

        /// <summary>校验整个文档是否符合数据模型契约；返回 null 表示合法，否则返回具体错误说明。</summary>
        private static string ValidateDocument(ModelDocument document)
        {
            for (int i = 0; i < document.Hierarchy.Count; i++)
            {
                ModelNode node = document.Hierarchy[i];
                if (node == null)
                {
                    return $"层级节点 #{i} 为 null。";
                }

                if (node.ParentIndex < -1 || node.ParentIndex >= document.Hierarchy.Count)
                {
                    return $"层级节点 #{i} 的父节点索引 {node.ParentIndex} 超出范围（共 {document.Hierarchy.Count} 个节点）。";
                }

                if (node.MeshIndex < -1 || node.MeshIndex >= document.Meshes.Count)
                {
                    return $"层级节点 #{i} 的网格索引 {node.MeshIndex} 超出范围（共 {document.Meshes.Count} 个网格）。";
                }
            }

            for (int i = 0; i < document.Textures.Count; i++)
            {
                if (document.Textures[i] == null)
                {
                    return $"纹理 #{i} 为 null。";
                }
            }

            for (int i = 0; i < document.Materials.Count; i++)
            {
                ModelMaterial material = document.Materials[i];
                if (material == null)
                {
                    return $"材质 #{i} 为 null。";
                }

                if (material.DiffuseTextureIndex < -1 || material.DiffuseTextureIndex >= document.Textures.Count)
                {
                    return $"材质 #{i} 的纹理索引 {material.DiffuseTextureIndex} 超出范围（共 {document.Textures.Count} 个纹理）。";
                }
            }

            for (int mi = 0; mi < document.Meshes.Count; mi++)
            {
                ModelMesh mesh = document.Meshes[mi];
                if (mesh == null)
                {
                    return $"网格 #{mi} 为 null。";
                }

                int positionCount = mesh.Positions.Count;
                int texCoordCount = mesh.TexCoords.Count;
                int normalCount = mesh.Normals.Count;

                for (int fi = 0; fi < mesh.Faces.Count; fi++)
                {
                    ModelFace face = mesh.Faces[fi];
                    if (face == null)
                    {
                        return $"网格 #{mi} 面 #{fi} 为 null。";
                    }

                    int[] positions = face.PositionIndices;
                    if (positions == null || positions.Length < 3)
                    {
                        return $"网格 #{mi} 面 #{fi} 的顶点索引数量少于 3。";
                    }

                    for (int j = 0; j < positions.Length; j++)
                    {
                        int index = positions[j];
                        if (index < 0 || index >= positionCount)
                        {
                            return $"网格 #{mi} 面 #{fi} 的顶点索引 {index} 越界或非法（共 {positionCount} 个顶点）。";
                        }
                    }

                    int[] texCoords = face.TexCoordIndices;
                    if (texCoords != null && texCoords.Length != 0)
                    {
                        if (texCoords.Length != positions.Length)
                        {
                            return $"网格 #{mi} 面 #{fi} 的纹理坐标索引数量（{texCoords.Length}）与顶点数（{positions.Length}）不一致。";
                        }

                        for (int j = 0; j < texCoords.Length; j++)
                        {
                            int index = texCoords[j];
                            if (index < -1 || index >= texCoordCount)
                            {
                                return $"网格 #{mi} 面 #{fi} 的纹理坐标索引 {index} 越界或非法（共 {texCoordCount} 个纹理坐标）。";
                            }
                        }
                    }

                    int[] normals = face.NormalIndices;
                    if (normals != null && normals.Length != 0)
                    {
                        if (normals.Length != positions.Length)
                        {
                            return $"网格 #{mi} 面 #{fi} 的法线索引数量（{normals.Length}）与顶点数（{positions.Length}）不一致。";
                        }

                        for (int j = 0; j < normals.Length; j++)
                        {
                            int index = normals[j];
                            if (index < -1 || index >= normalCount)
                            {
                                return $"网格 #{mi} 面 #{fi} 的法线索引 {index} 越界或非法（共 {normalCount} 个法线）。";
                            }
                        }
                    }

                    int materialIndex = face.MaterialIndex;
                    if (materialIndex < -1 || materialIndex >= document.Materials.Count)
                    {
                        return $"网格 #{mi} 面 #{fi} 的材质索引 {materialIndex} 超出范围（共 {document.Materials.Count} 个材质）。";
                    }

                    int nodeIndex = face.NodeIndex;
                    if (nodeIndex < -1 || nodeIndex >= document.Hierarchy.Count)
                    {
                        return $"网格 #{mi} 面 #{fi} 的节点索引 {nodeIndex} 超出范围（共 {document.Hierarchy.Count} 个节点）。";
                    }
                }
            }

            return null;
        }
    }
}
