using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     Metallic-roughness material, the glTF 2.0 parameterisation: base colour, metallic, roughness, emissive.
///     No textures yet; the fields map one-to-one onto the push constants the PBR shader reads.
/// </summary>
public struct Material
{
    public float4 BaseColor;

    public float3 Emissive;

    public float Metallic;

    public float Roughness;

    public static Material Dielectric(float3 color, float roughness = 0.8f) => new()
    {
        BaseColor = new float4(color, 1),
        Emissive = default,
        Metallic = 0,
        Roughness = roughness,
    };

    public static Material Metal(float3 color, float roughness = 0.25f) => new()
    {
        BaseColor = new float4(color, 1),
        Emissive = default,
        Metallic = 1,
        Roughness = roughness,
    };

    public static Material Glow(float3 color, float strength) => new()
    {
        BaseColor = new float4(color, 1),
        Emissive = color * strength,
        Metallic = 0,
        Roughness = 1,
    };
}
