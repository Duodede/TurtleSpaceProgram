using System;
using TSP.Core.Numerics;

namespace TSP.Core.Rendering;

/// <summary>一个顶点：位置、法线、颜色。紧凑布局，与 GPU 顶点输入一一对应。</summary>
public readonly struct MeshVertex
{
    public readonly Float3 Position;
    public readonly Float3 Normal;
    public readonly Float3 Color;

    public MeshVertex(Float3 position, Float3 normal, Float3 color)
    {
        Position = position;
        Normal = normal;
        Color = color;
    }

    /// <summary>步长（字节）。修改字段必须同步改这里，否则顶点输入会错位。</summary>
    public const int SizeInBytes = 9 * sizeof(float);
}

/// <summary>
/// 三角网格。索引用 32 位——球体网格的顶点数轻易超过 65535。
///
/// 这是纯数据，不含任何渲染 API。所以它能在 Core 里被单元测试：
/// 顶点数对不对、法线是不是单位长度、包围盒大小对不对。真到了 GPU 那边
/// 这些错误只会表现为"画出来是黑的"或者"少了一半"，很难定位。
/// </summary>
public sealed class MeshData
{
    public MeshVertex[] Vertices { get; }

    public int[] Indices { get; }

    public MeshData(MeshVertex[] vertices, int[] indices)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);

        if (indices.Length % 3 != 0)
            throw new ArgumentException("索引数量必须是 3 的倍数。", nameof(indices));

        Vertices = vertices;
        Indices = indices;
    }

    public int TriangleCount => Indices.Length / 3;
}
