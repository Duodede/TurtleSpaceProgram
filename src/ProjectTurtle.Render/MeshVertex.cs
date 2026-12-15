using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     Interleaved vertex layout shared by every mesh. Field order defines the shader attribute locations:
///     position = 0, normal = 1, uv = 2, tangent = 3 (w carries the bitangent sign), color = 4.
///     Changing this order breaks every shader in the project.
/// </summary>
public struct MeshVertex(float3 position, float3 normal, float2 uv, float4 tangent)
{
    public float3 Position = position;

    public float3 Normal = normal;

    public float2 Uv = uv;

    public float4 Tangent = tangent;

    /// <summary>
    ///     Per-vertex tint, multiplied into the material base colour. White leaves the material untouched; scenes
    ///     with procedurally shaded geometry (terrain, planets) bake their albedo here instead of allocating a
    ///     material per triangle.
    /// </summary>
    public float3 Color = new(1, 1, 1);

    public MeshVertex(float3 position, float3 normal, float2 uv, float4 tangent, float3 color)
        : this(position, normal, uv, tangent)
    {
        Color = color;
    }

    /// <summary>A vertex on a surface with no meaningful tangent frame.</summary>
    public static float4 DefaultTangent => new(1, 0, 0, 1);
}
