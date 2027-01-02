using TSP.Render.Animation;

namespace TSP.Render;

/// <summary>Everything a glTF file contributes to a frame: meshes, placed objects and their textures.</summary>
public sealed class GltfContent(MeshData[] meshes, SceneObject[] objects, TextureSource[] textures, RiggedAsset? rig = null)
{
    public MeshData[] Meshes { get; } = meshes;

    public SceneObject[] Objects { get; } = objects;

    public TextureSource[] Textures { get; } = textures;

    /// <summary>
    ///     Present when the file carries nodes/skins/animations (character or other rigged asset). Skinned primitives
    ///     live in <see cref="RiggedAsset.SkinnedPrimitives" /> instead of <see cref="Objects" />; node-driven static
    ///     primitives live in <see cref="RiggedAsset.StaticPrimitives" />.
    /// </summary>
    public RiggedAsset? Rig { get; } = rig;

    public static GltfContent Empty { get; } = new([], [], []);
}
