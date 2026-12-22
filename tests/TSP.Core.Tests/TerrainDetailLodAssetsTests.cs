using System;
using System.IO;
using TSP.Core.Terrain;
using Xunit;

namespace TSP.Core.Tests;

public sealed class TerrainDetailLodAssetsTests
{
    [Fact]
    public void Build_ShouldCreateThreeLevelsWithIncreasingAreaAndSaneTexels()
    {
        TerrainDetailPbrSet source = TerrainDetailPbrAssets.Load(FindDetailDirectory());
        TerrainDetailLodSet lod = TerrainDetailLodAssets.Build(source);

        Assert.Equal(TerrainDetailLodAssets.LevelCount, lod.Levels.Length);
        Assert.Equal(1, lod.Levels[0].TileScale);
        Assert.Equal(TerrainDetailLodAssets.LargeTileScale, lod.Levels[1].TileScale);
        Assert.Equal(TerrainDetailLodAssets.FarTileScale, lod.Levels[2].TileScale);
        Assert.Equal(TerrainDetailPbrAssets.TextureSize, lod.Levels[0].TextureSize);
        Assert.Equal(TerrainDetailLodAssets.LargeTextureSize, lod.Levels[1].TextureSize);
        Assert.Equal(TerrainDetailLodAssets.FarTextureSize, lod.Levels[2].TextureSize);

        for (int level = 0; level < lod.Levels.Length; level++)
        {
            TerrainDetailLevel maps = lod.Levels[level];
            Assert.Equal(TerrainDetailPbrAssets.LayerCount, maps.Albedo.Length);
            Assert.Equal(TerrainDetailPbrAssets.LayerCount, maps.NormalRoughness.Length);

            for (int layer = 0; layer < TerrainDetailPbrAssets.LayerCount; layer++)
            {
                PngImage albedo = maps.Albedo[layer];
                PngImage normal = maps.NormalRoughness[layer];
                Assert.Equal(maps.TextureSize, albedo.Width);
                Assert.Equal(maps.TextureSize, albedo.Height);
                Assert.Equal(maps.TextureSize, normal.Width);
                Assert.Equal(maps.TextureSize, normal.Height);

                long albedoEnergy = 0;
                float normalLengthSum = 0.0f;
                int samples = 0;
                for (int i = 0; i < 2048; i++)
                {
                    int texel = (i * 259) % (maps.TextureSize * maps.TextureSize);
                    int offset = texel * 4;
                    Assert.Equal(255, albedo.Rgba[offset + 3]);
                    albedoEnergy += albedo.Rgba[offset] + albedo.Rgba[offset + 1] + albedo.Rgba[offset + 2];

                    float nx = (normal.Rgba[offset] * (2.0f / 255.0f)) - 1.0f;
                    float ny = (normal.Rgba[offset + 1] * (2.0f / 255.0f)) - 1.0f;
                    float nz = (normal.Rgba[offset + 2] * (2.0f / 255.0f)) - 1.0f;
                    normalLengthSum += MathF.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
                    Assert.True(normal.Rgba[offset + 2] >= 120, "generated detail normal points into the surface");
                    samples++;
                }

                Assert.True(albedoEnergy > 0, "generated albedo is empty");
                Assert.InRange(normalLengthSum / samples, 0.90f, 1.02f);
            }
        }
    }

    [Fact]
    public void Build_ShouldKeepSourceMeanAndTileSeamsSmooth()
    {
        TerrainDetailPbrSet source = TerrainDetailPbrAssets.Load(FindDetailDirectory());
        TerrainDetailLodSet lod = TerrainDetailLodAssets.Build(source);

        for (int level = 1; level < lod.Levels.Length; level++)
        {
            TerrainDetailLevel maps = lod.Levels[level];
            for (int layer = 0; layer < TerrainDetailPbrAssets.LayerCount; layer++)
            {
                float sourceMean = LinearMean(source.Albedo[layer], out _, out _)[0];
                float generatedMean = LinearMean(maps.Albedo[layer], out _, out _)[0];
                Assert.InRange(generatedMean, sourceMean * 0.97f, sourceMean * 1.03f);

                AssertSeamSmooth(maps.Albedo[layer], $"{level}/{layer} albedo");
                AssertSeamSmooth(maps.NormalRoughness[layer], $"{level}/{layer} normal");
            }
        }
    }

    [Fact]
    public void Build_ShouldBeDeterministic()
    {
        TerrainDetailPbrSet source = TerrainDetailPbrAssets.Load(FindDetailDirectory());
        TerrainDetailLodSet first = TerrainDetailLodAssets.Build(source);
        TerrainDetailLodSet second = TerrainDetailLodAssets.Build(source);

        for (int level = 1; level < first.Levels.Length; level++)
        {
            for (int layer = 0; layer < TerrainDetailPbrAssets.LayerCount; layer++)
            {
                Assert.Equal(first.Levels[level].Albedo[layer].Rgba, second.Levels[level].Albedo[layer].Rgba);
                Assert.Equal(
                    first.Levels[level].NormalRoughness[layer].Rgba,
                    second.Levels[level].NormalRoughness[layer].Rgba);
            }
        }
    }

    [Fact]
    public void Build_WithExplicitSizes_ShouldResizeLargeLevelsAndKeepSeamsSmooth()
    {
        TerrainDetailPbrSet source = TerrainDetailPbrAssets.Load(FindDetailDirectory());
        TerrainDetailLodSet lod = TerrainDetailLodAssets.Build(
            source,
            TerrainDetailLodAssets.LowTextureSize,
            TerrainDetailLodAssets.LowTextureSize);

        Assert.Equal(TerrainDetailPbrAssets.TextureSize, lod.Levels[0].TextureSize);
        for (int level = 1; level < lod.Levels.Length; level++)
        {
            Assert.Equal(TerrainDetailLodAssets.LowTextureSize, lod.Levels[level].TextureSize);
            for (int layer = 0; layer < TerrainDetailPbrAssets.LayerCount; layer++)
            {
                Assert.Equal(TerrainDetailLodAssets.LowTextureSize, lod.Levels[level].Albedo[layer].Width);
                Assert.Equal(TerrainDetailLodAssets.LowTextureSize, lod.Levels[level].Albedo[layer].Height);
                Assert.Equal(TerrainDetailLodAssets.LowTextureSize, lod.Levels[level].NormalRoughness[layer].Width);
                AssertSeamSmooth(lod.Levels[level].Albedo[layer], $"{level}/{layer} albedo");
                AssertSeamSmooth(lod.Levels[level].NormalRoughness[layer], $"{level}/{layer} normal");
            }
        }
    }

    private static void AssertSeamSmooth(PngImage image, string label)
    {
        int size = image.Width;
        byte[] rgba = image.Rgba;

        long seam = 0;
        long interior = 0;
        int seamCount = 0;
        int interiorCount = 0;
        for (int y = 0; y < size; y++)
        {
            int left = (y * size) * 4;
            int right = (((y * size) + size) - 1) * 4;
            int innerA = (((y * size) + (size / 3)) * 4);
            int innerB = (((y * size) + (size / 3) + 1) * 4);
            for (int c = 0; c < 3; c++)
            {
                seam += Math.Abs(rgba[left + c] - rgba[right + c]);
                interior += Math.Abs(rgba[innerA + c] - rgba[innerB + c]);
                seamCount++;
                interiorCount++;
            }
        }

        double seamMean = (double)seam / seamCount;
        double interiorMean = (double)interior / interiorCount;
        Assert.True(
            seamMean <= (interiorMean * 3.0) + 4.0,
            $"{label}: wrap seam difference {seamMean:F2} is too large against interior {interiorMean:F2}");
    }

    private static float[] LinearMean(PngImage image, out float g, out float b)
    {
        double r = 0.0;
        double gg = 0.0;
        double bb = 0.0;
        byte[] rgba = image.Rgba;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            r += SrgbToLinear(rgba[i]);
            gg += SrgbToLinear(rgba[i + 1]);
            bb += SrgbToLinear(rgba[i + 2]);
        }

        double count = (double)image.Width * image.Height;
        g = (float)(gg / count);
        b = (float)(bb / count);
        return [(float)(r / count), g, b];
    }

    private static float SrgbToLinear(byte value)
    {
        float v = value / 255.0f;
        return v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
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
