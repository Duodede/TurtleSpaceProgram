using Brutal.Numerics;

namespace TSP.Render;

/// <summary>
///     Interleaved vertex layout shared by every mesh. Field order defines the shader attribute locations:
///     position = 0, normal = 1, uv = 2, tangent = 3 (w carries the bitangent sign), color = 4,
///     localPosition = 5 (model-space position used by planet-centred mappings before any floating-origin
///     offset; equals <see cref="Position" /> unless a mesh stores vertices relative to a patch anchor).
///     Changing this order breaks every shader in the project.
/// </summary>
public struct MeshVertex
{
    public float3 Position;

    public float3 Normal;

    public float2 Uv;

    public float4 Tangent;

    /// <summary>
    ///     Per-vertex tint, multiplied into the material base colour. White leaves the material untouched; scenes
    ///     with procedurally shaded geometry (terrain, planets) bake their albedo here instead of allocating a
    ///     material per triangle.
    /// </summary>
    public float3 Color;

    /// <summary>
    ///     Planet-centred (or arbitrary model-space) position the spherical mapping should read. Terrain patches
    ///     keep <see cref="Position" /> relative to a per-patch anchor for float precision, so the shader cannot
    ///     take the direction from <see cref="Position" />.
    /// </summary>
    public float3 LocalPosition;

    public MeshVertex(float3 position, float3 normal, float2 uv, float4 tangent)
        : this(position, normal, uv, tangent, new float3(1f, 1f, 1f), position)
    {
    }

    public MeshVertex(float3 position, float3 normal, float2 uv, float4 tangent, float3 color)
        : this(position, normal, uv, tangent, color, position)
    {
    }

    public MeshVertex(
        float3 position,
        float3 normal,
        float2 uv,
        float4 tangent,
        float3 color,
        float3 localPosition)
    {
        Position = position;
        Normal = normal;
        Uv = uv;
        Tangent = tangent;
        Color = color;
        LocalPosition = localPosition;
    }

    /// <summary>A vertex on a surface with no meaningful tangent frame.</summary>
    public static float4 DefaultTangent => new(1, 0, 0, 1);
}
