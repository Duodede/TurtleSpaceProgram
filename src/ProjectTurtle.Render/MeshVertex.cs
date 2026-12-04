using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     Interleaved vertex layout shared by every mesh. Field order defines the shader attribute locations:
///     position = 0, normal = 1, uv = 2. Changing this order breaks every shader in the project.
/// </summary>
public struct MeshVertex(float3 position, float3 normal, float2 uv)
{
    public float3 Position = position;

    public float3 Normal = normal;

    public float2 Uv = uv;
}
