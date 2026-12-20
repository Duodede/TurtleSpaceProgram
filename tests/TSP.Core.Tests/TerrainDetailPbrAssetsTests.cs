using System;
using System.IO;
using TSP.Core.Terrain;
using Xunit;

namespace TSP.Core.Tests;

public sealed class TerrainDetailPbrAssetsTests
{
    [Fact]
    public void Load_ShouldProvideFourOpaqueAlbedoAndNormalRoughnessLayers()
    {
        string directory = FindDetailDirectory();
        TerrainDetailPbrSet set = TerrainDetailPbrAssets.Load(directory);

        Assert.Equal(TerrainDetailPbrAssets.LayerCount, set.Albedo.Length);
        Assert.Equal(TerrainDetailPbrAssets.LayerCount, set.NormalRoughness.Length);

        for (int layer = 0; layer < TerrainDetailPbrAssets.LayerCount; layer++)
        {
            PngImage albedo = set.Albedo[layer];
            PngImage normal = set.NormalRoughness[layer];
            Assert.Equal(TerrainDetailPbrAssets.TextureSize, albedo.Width);
            Assert.Equal(TerrainDetailPbrAssets.TextureSize, albedo.Height);
            Assert.Equal(albedo.Width, normal.Width);
            Assert.Equal(albedo.Height, normal.Height);

            // Real albedo maps must have variation, and the normal layer carries roughness in alpha.
            long albedoEnergy = 0;
            int roughMin = 255;
            int roughMax = 0;
            for (int i = 0; i < 4096; i++)
            {
                int offset = (i * 257) % (albedo.Width * albedo.Height) * 4;
                Assert.Equal(255, albedo.Rgba[offset + 3]);
                Assert.True(normal.Rgba[offset + 2] >= 127, "detail normal points below the tangent plane");
                albedoEnergy += albedo.Rgba[offset] + albedo.Rgba[offset + 1] + albedo.Rgba[offset + 2];
                int rough = normal.Rgba[offset + 3];
                roughMin = Math.Min(roughMin, rough);
                roughMax = Math.Max(roughMax, rough);
            }

            Assert.True(albedoEnergy > 0, "albedo layer is empty");
            Assert.True(roughMax - roughMin > 8, "alpha channel should carry varying roughness");
        }
    }

    [Fact]
    public void Load_ShouldThrowWhenTheRealTexturesAreMissing()
    {
        string missing = Path.Combine(Path.GetTempPath(), "tsp-detail-missing-" + Guid.NewGuid().ToString("N"));
        Assert.Throws<FileNotFoundException>(() => TerrainDetailPbrAssets.Load(missing));
    }

    private static string FindDetailDirectory()
    {
        DirectoryInfo? cursor = new(AppContext.BaseDirectory);
        while (cursor is not null)
        {
            string candidate = Path.Combine(cursor.FullName, "data", "terrain", "detail");
            if (File.Exists(Path.Combine(candidate, "grass-albedo.png")))
                return candidate;
            cursor = cursor.Parent;
        }

        throw new DirectoryNotFoundException("Could not find data/terrain/detail above the test binary.");
    }
}
