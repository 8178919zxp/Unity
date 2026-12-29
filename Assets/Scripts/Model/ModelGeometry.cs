using System;
using System.Collections.Generic;

namespace AssetRepairTool.Model
{
    /// <summary>二维浮点向量（纹理坐标等），不依赖 UnityEngine，便于领域层独立测试。</summary>
    public readonly struct ModelVector2
    {
        public ModelVector2(float x, float y)
        {
            X = x;
            Y = y;
        }

        public float X { get; }
        public float Y { get; }

        public override string ToString()
        {
            return $"({X}, {Y})";
        }
    }

    /// <summary>三维浮点向量（顶点位置、法线等）。</summary>
    public readonly struct ModelVector3
    {
        public ModelVector3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public float X { get; }
        public float Y { get; }
        public float Z { get; }

        public override string ToString()
        {
            return $"({X}, {Y}, {Z})";
        }
    }

    /// <summary>
    /// 模型面：支持任意多边形（顶点数 ≥ 3）。
    /// 索引为解析后的 0 基下标；TexCoordIndices / NormalIndices 为空表示该面没有对应属性，
    /// 非空时长度必须与 PositionIndices 一致，单个元素 -1 表示该顶点缺少对应属性。
    /// </summary>
    public sealed class ModelFace
    {
        public ModelFace(
            int[] positionIndices,
            int[] texCoordIndices = null,
            int[] normalIndices = null,
            int materialIndex = -1)
        {
            if (positionIndices == null)
            {
                throw new ArgumentNullException(nameof(positionIndices));
            }

            if (positionIndices.Length < 3)
            {
                throw new ArgumentException("模型面至少需要 3 个顶点索引。", nameof(positionIndices));
            }

            for (int i = 0; i < positionIndices.Length; i++)
            {
                if (positionIndices[i] < 0)
                {
                    throw new ArgumentException("顶点索引不能为负数（负索引应在解析阶段解析为 0 基下标）。", nameof(positionIndices));
                }
            }

            if (materialIndex < -1)
            {
                throw new ArgumentOutOfRangeException(nameof(materialIndex), "材质索引不能小于 -1。");
            }

            PositionIndices = (int[])positionIndices.Clone();
            TexCoordIndices = NormalizeOptionalIndices(texCoordIndices, positionIndices.Length, nameof(texCoordIndices));
            NormalIndices = NormalizeOptionalIndices(normalIndices, positionIndices.Length, nameof(normalIndices));
            MaterialIndex = materialIndex;
        }

        /// <summary>顶点下标（指向所属 ModelMesh.Positions），每个元素 ≥ 0。</summary>
        public int[] PositionIndices { get; }

        /// <summary>纹理坐标下标（指向所属 ModelMesh.TexCoords）；空数组表示无纹理坐标，-1 表示该顶点缺失。</summary>
        public int[] TexCoordIndices { get; }

        /// <summary>法线下标（指向所属 ModelMesh.Normals）；空数组表示无法线，-1 表示该顶点缺失。</summary>
        public int[] NormalIndices { get; }

        /// <summary>材质下标（指向 ModelDocument.Materials）；-1 表示未指定材质。</summary>
        public int MaterialIndex { get; }

        private int _nodeIndex = -1;

        /// <summary>
        /// 所属层级节点下标（指向 ModelDocument.Hierarchy）；-1 表示未归属任何 o/g 节点。
        /// 用于在不拆分全局顶点数组的前提下，按面保留 OBJ 等格式的对象/分组归属信息。
        /// </summary>
        public int NodeIndex
        {
            get => _nodeIndex;
            set
            {
                if (value < -1)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), "节点索引不能小于 -1。");
                }

                _nodeIndex = value;
            }
        }

        private static int[] NormalizeOptionalIndices(int[] indices, int expectedLength, string paramName)
        {
            if (indices == null || indices.Length == 0)
            {
                return Array.Empty<int>();
            }

            if (indices.Length != expectedLength)
            {
                throw new ArgumentException($"索引数量必须与顶点数一致（{expectedLength}）。", paramName);
            }

            for (int i = 0; i < indices.Length; i++)
            {
                if (indices[i] < -1)
                {
                    throw new ArgumentException("属性索引不能小于 -1。", paramName);
                }
            }

            return (int[])indices.Clone();
        }
    }

    /// <summary>
    /// 一个网格：顶点位置、可选纹理坐标/法线列表与面列表。
    /// 本阶段只定义数据结构，不包含解析、三角化或导出实现。
    /// </summary>
    public sealed class ModelMesh
    {
        public string Name { get; set; } = string.Empty;

        public List<ModelVector3> Positions { get; } = new List<ModelVector3>();

        public List<ModelVector2> TexCoords { get; } = new List<ModelVector2>();

        public List<ModelVector3> Normals { get; } = new List<ModelVector3>();

        public List<ModelFace> Faces { get; } = new List<ModelFace>();
    }
}
