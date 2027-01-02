using System.IO;

namespace TSP.Core.Terrain;

/// <summary>
///     The four authored terrain detail materials: tileable linear albedo and a OpenGL-convention tangent normal map
///     whose alpha channel carries roughness. Layer order matches <see cref="TerrainDetailKind" />.
/// </summary>
public sealed class TerrainDetailPbrSet
{
    public TerrainDetailPbrSet(PngImage[] albedo, PngImage[] normalRoughness)
    {
        ArgumentNullException.ThrowIfNull(albedo);
        ArgumentNullException.ThrowIfNull(normalRoughness);

        if (albedo.Length != TerrainDetailPbrAssets.LayerCount ||
            normalRoughness.Length != TerrainDetailPbrAssets.LayerCount)
            throw new ArgumentException("The detail PBR set needs one albedo and one normal map per layer.");

        Albedo = albedo;
        NormalRoughness = normalRoughness;
    }

    public PngImage[] Albedo { get; }

    public PngImage[] NormalRoughness { get; }
}

/// <summary>
///     Loads the PBR detail textures stored under <c>data/terrain/detail</c>: grass, rock, sand and
///     snow. Each layer has a 1024² sRGB albedo and a 1024² tangent normal map (RGB normal, alpha roughness).
///     Provenance and processing are recorded in <c>data/terrain/detail/CREDITS.md</c> (currently Doubao
///     image_gen maps periodised by <c>_scratch/make_doubao_details.py</c>; Poly Haven CC0 before that).
/// </summary>
public static class TerrainDetailPbrAssets
{
    public const int TextureSize = 1024;
    public const int LayerCount = 4;

    /// <summary>Material names in <see cref="TerrainDetailKind" /> order: grass, rock, sand, snow.</summary>
    public static readonly string[] MaterialNames = ["grass", "rock", "sand", "snow"];

    public static string AlbedoPath(string directory, int layer) =>
        Path.Combine(directory, $"{MaterialNames[layer]}-albedo.png");

    public static string NormalPath(string directory, int layer) =>
        Path.Combine(directory, $"{MaterialNames[layer]}-normal.png");

    /// <summary>
    ///     Loads all eight maps. A missing, wrong-sized or undecodable file throws with its path: a missing real
    ///     texture must not silently fall back to an old procedural placeholder.
    /// </summary>
    public static TerrainDetailPbrSet Load(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);

        var albedo = new PngImage[LayerCount];
        var normal = new PngImage[LayerCount];

        for (int layer = 0; layer < LayerCount; layer++)
        {
            albedo[layer] = LoadLayer(AlbedoPath(directory, layer));
            normal[layer] = LoadLayer(NormalPath(directory, layer));
        }

        return new TerrainDetailPbrSet(albedo, normal);
    }

    private static PngImage LoadLayer(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"Terrain detail texture is missing: {path}. Restore the CC0 maps listed in data/terrain/detail/CREDITS.md.",
                path);

        PngImage image = PngImage.Load(path);
        if (image.Width != TextureSize || image.Height != TextureSize)
            throw new InvalidOperationException(
                $"{path} is {image.Width}×{image.Height}; terrain detail maps must be {TextureSize}×{TextureSize}.");

        return image;
    }
}
