using Brutal.Numerics;

namespace TSP.Render;

/// <summary>How a material's alpha is interpreted, matching glTF's alphaMode.</summary>
public enum AlphaMode
{
    /// <summary>Alpha is ignored; the material is an opaque caster written in the opaque pass.</summary>
    Opaque = 0,

    /// <summary>Fragments below <see cref="Material.AlphaCutoff" /> are discarded; depth is still written.</summary>
    Mask = 1,

    /// <summary>Alpha-blended, depth-tested but not depth-written, sorted back to front.</summary>
    Blend = 2,
}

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

    /// <summary>
    ///     First slot in the renderer's texture table of the four terrain detail layers, in the order
    ///     grass, rock, sand, snow — the four slots must be consecutive. -1 means the material has no
    ///     terrain detail. The renderer samples them triplanar in the object's local metres (independent of
    ///     the camera) and multiplies the albedo, so a few metres of ground show grain instead of flat
    ///     vertex colour. Terrain patches own it; body spheres and ship parts do not.
    /// </summary>
    public int DetailTextureBase;

    /// <summary>Opaque, masked or blended; see <see cref="AlphaMode" />.</summary>
    public AlphaMode AlphaMode;

    /// <summary>Coverage threshold used by <see cref="AlphaMode.Mask" />.</summary>
    public float AlphaCutoff;

    /// <summary>
    ///     When true and the scene has planar reflections enabled, the surface samples the mirrored view for its
    ///     specular term instead of the procedural environment. Meant for large flat surfaces like a floor.
    /// </summary>
    public bool PlanarReflection;

    /// <summary>
    ///     When true and the scene has a reflection probe enabled, the surface samples the six-face probe capture
    ///     for its specular term, so curved metal reflects the local scene instead of only the procedural sky.
    /// </summary>
    public bool ReflectionProbe;

    /// <summary>
    ///     When true and the scene enables screen-space reflections, the surface takes its specular from a
    ///     ray-marched screen-space pass. Best for smooth surfaces whose reflections stay on screen.
    /// </summary>
    public bool ScreenSpaceReflection;

    /// <summary>
    ///     Draws both faces (the opaque pipeline otherwise culls back faces). Procedural game meshes are wound
    ///     inconsistently on purpose — cylinder caps, landing legs, thin panels — so culling them punches holes.
    /// </summary>
    public bool DoubleSided;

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
        AlphaMode = AlphaMode.Opaque,
        AlphaCutoff = 0.5f,
        DetailTextureBase = -1,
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
        AlphaMode = AlphaMode.Opaque,
        AlphaCutoff = 0.5f,
        DetailTextureBase = -1,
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
        AlphaMode = AlphaMode.Opaque,
        AlphaCutoff = 0.5f,
        DetailTextureBase = -1,
    };

    /// <summary>
    ///     Alpha-blended surface. <paramref name="alpha" /> multiplies the base colour's alpha; the renderer
    ///     draws it after the opaque pass, back to front, without writing depth.
    /// </summary>
    public static Material Glass(float3 color, float alpha = 0.35f, float roughness = 0.08f) => new()
    {
        BaseColor = new float4(color, alpha),
        Emissive = default,
        Metallic = 0,
        Roughness = roughness,
        BaseColorTexture = -1,
        MetallicRoughnessTexture = -1,
        NormalTexture = -1,
        NormalScale = 1,
        AlphaMode = AlphaMode.Blend,
        AlphaCutoff = 0.5f,
        DetailTextureBase = -1,
    };
}
