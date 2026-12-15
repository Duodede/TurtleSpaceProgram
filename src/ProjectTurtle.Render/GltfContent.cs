namespace ProjectTurtle.Render;

/// <summary>Everything a glTF file contributes to a frame: meshes, placed objects and their textures.</summary>
public sealed class GltfContent(MeshData[] meshes, SceneObject[] objects, TextureSource[] textures)
{
    public MeshData[] Meshes { get; } = meshes;

    public SceneObject[] Objects { get; } = objects;

    public TextureSource[] Textures { get; } = textures;

    public static GltfContent Empty { get; } = new([], [], []);
}
