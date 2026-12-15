using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>CPU-side mesh: interleaved vertices plus 32-bit indices.</summary>
public sealed class MeshData(string name, MeshVertex[] vertices, uint[] indices)
{
    public string Name { get; } = name;

    public MeshVertex[] Vertices { get; } = vertices;

    public uint[] Indices { get; } = indices;
}
