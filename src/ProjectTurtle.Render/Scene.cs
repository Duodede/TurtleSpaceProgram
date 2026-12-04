using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>One drawable: a mesh, a material and a transform.</summary>
public struct SceneObject
{
    public float4x4 Model;

    public Material Material;

    /// <summary>Index into <see cref="Scene.Meshes" />.</summary>
    public int MeshIndex;
}

/// <summary>
///     Everything the renderer needs for a frame. Flat arrays on purpose: no scene graph, per AGENTS.md.
/// </summary>
public sealed class Scene
{
    public required MeshData[] Meshes { get; init; }

    public required SceneObject[] Objects { get; init; }

    public Camera Camera { get; set; }

    /// <summary>Direction the sunlight travels, normalised.</summary>
    public float3 LightDirection { get; set; } = float3.Normalize(new float3(-0.4f, -0.8f, -0.45f));

    public float3 LightColor { get; set; } = new(1.0f, 0.96f, 0.9f);

    public float LightIntensity { get; set; } = 4.0f;

    public float3 Ambient { get; set; } = new(0.05f, 0.06f, 0.08f);

    /// <summary>Half-extent of the orthographic shadow frustum, in metres.</summary>
    public float ShadowRadius { get; set; } = 12.0f;

    /// <summary>How much of the shadow term to apply; 0 disables occlusion visually.</summary>
    public float ShadowStrength { get; set; } = 1.0f;
}
