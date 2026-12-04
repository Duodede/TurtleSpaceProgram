using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     Metallic-roughness material, the glTF 2.0 parameterisation: base colour, metallic, roughness, emissive,
///     with optional texture indices into the renderer's texture table (-1 means "no map").
/// </summary>
public struct Material
{
    public float4 BaseColor;

    public float3 Emissive;

    public float Metallic;

    public float Roughness;

    /// <summary>Index into the renderer texture table, or -1. Multiplies <see cref="BaseColor" />.</summary>
    public int BaseColorTexture;

    /// <summary>Index into the renderer texture table, or -1. Green is roughness, blue is metallic.</summary>
    public int MetallicRoughnessTexture;

    /// <summary>Index into the renderer texture table, or -1. Tangent-space normal map.</summary>
    public int NormalTexture;

    /// <summary>Scales the tangent-space normal's xy before it is applied.</summary>
    public float NormalScale;

    public static Material Dielectric(float3 color, float roughness = 0.8f, int baseColorTexture = -1) => new()
    {
        BaseColor = new float4(color, 1),
        Emissive = default,
        Metallic = 0,
        Roughness = roughness,
        BaseColorTexture = baseColorTexture,
        MetallicRoughnessTexture = -1,
        NormalTexture = -1,
        NormalScale = 1,
    };

    public static Material Metal(float3 color, float roughness = 0.25f, int baseColorTexture = -1) => new()
    {
        BaseColor = new float4(color, 1),
        Emissive = default,
        Metallic = 1,
        Roughness = roughness,
        BaseColorTexture = baseColorTexture,
        MetallicRoughnessTexture = -1,
        NormalTexture = -1,
        NormalScale = 1,
    };

    public static Material Glow(float3 color, float strength) => new()
    {
        BaseColor = new float4(color, 1),
        Emissive = color * strength,
        Metallic = 0,
        Roughness = 1,
        BaseColorTexture = -1,
        MetallicRoughnessTexture = -1,
        NormalTexture = -1,
        NormalScale = 1,
    };
}
