using Brutal.Numerics;

namespace TSP.Render.Animation;

/// <summary>A skinned mesh primitive: mesh data + material + which skin drives it + its per-vertex weights.</summary>
public sealed class SkinnedPrimitive
{
    public required string Name { get; init; }

    /// <summary>Index into the containing <see cref="GltfContent.Meshes" />.</summary>
    public required int MeshIndex { get; init; }

    /// <summary>Index into <see cref="RiggedAsset.Skins" />.</summary>
    public required int SkinIndex { get; init; }

    public required Material Material { get; init; }

    public required SkinnedWeights Weights { get; init; }
}

/// <summary>A non-skinned mesh primitive attached to a node; the node's animated transform moves it as a prop.</summary>
public readonly record struct StaticPrimitiveBinding(int MeshIndex, int NodeIndex, Material Material);

/// <summary>
///     Everything a rigged glTF contributes beyond plain static geometry: the node hierarchy (rest pose + names),
///     skins, parsed animation clips and the primitives separated into skinned and node-driven static ones.
///     Skinned primitives are deliberately kept out of <see cref="GltfContent.Objects" /> so callers cannot draw the
///     undeformed bind pose by accident.
/// </summary>
public sealed class RiggedAsset
{
    private readonly Dictionary<string, int> _clipByName = new(StringComparer.Ordinal);

    public RiggedAsset(
        NodeHierarchy hierarchy,
        AnimationClip[] clips,
        SkinData[] skins,
        SkinnedPrimitive[] skinnedPrimitives,
        StaticPrimitiveBinding[] staticPrimitives
    )
    {
        ArgumentNullException.ThrowIfNull(hierarchy);
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(skins);
        ArgumentNullException.ThrowIfNull(skinnedPrimitives);
        ArgumentNullException.ThrowIfNull(staticPrimitives);

        Hierarchy = hierarchy;
        Clips = clips;
        Skins = skins;
        SkinnedPrimitives = skinnedPrimitives;
        StaticPrimitives = staticPrimitives;

        for (int i = 0; i < clips.Length; i++)
            _clipByName.TryAdd(clips[i].Name, i);
    }

    public NodeHierarchy Hierarchy { get; }

    public AnimationClip[] Clips { get; }

    public SkinData[] Skins { get; }

    public SkinnedPrimitive[] SkinnedPrimitives { get; }

    public StaticPrimitiveBinding[] StaticPrimitives { get; }

    public int FindClip(string name) => _clipByName.TryGetValue(name, out int index) ? index : -1;

    public bool HasSkin => Skins.Length > 0 && SkinnedPrimitives.Length > 0;
}
