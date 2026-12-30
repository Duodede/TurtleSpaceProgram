using System;
using System.IO;
using TSP.Core.Numerics;
using TSP.Core.Terrain;
using Xunit;

namespace TSP.Core.Tests;

public sealed class TerrainTextureAssetsTests
{
    private static TerrainSettings SmallSettings() => new(
        "test",
        Radius: 1_000_000.0,
        Seed: 1234,
        Width: 128,
        Height: 64,
        SeaLevel: 0.5,
        MaxElevation: 2_000.0,
        SeaDepth: 800.0,
        Style: TerrainStyle.Terrestrial);

    [Fact]
    public void CreateProducesGreySeabedRockNormalsAndAnOceanMask()
    {
        TerrainSettings settings = SmallSettings();
        TerrainSurface surface = TerrainAssets.Create(settings);
        TerrainTextureSet set = TerrainTextureAssets.Create(settings, surface);

        Assert.Equal(256, set.Albedo.Width);
        Assert.Equal(128, set.Albedo.Height);
        Assert.Equal(set.Albedo.Width, set.Normal.Width);
        Assert.Equal(set.Albedo.Height, set.Surface.Height);

        int waterTexels = 0;
        int landTexels = 0;
        int deepSeabedTexels = 0;

        for (int i = 0; i < set.Albedo.Width * set.Albedo.Height; i++)
        {
            int o = i * 4;
            Assert.Equal(255, set.Albedo.Rgba[o + 3]);
            Assert.Equal(255, set.Normal.Rgba[o + 3]);
            Assert.Equal(255, set.Surface.Rgba[o + 3]);

            // Normal map must stay in the upper hemisphere; a negative z would flip lighting.
            Assert.True(set.Normal.Rgba[o + 2] >= 127);

            float u = ((i % set.Albedo.Width) + 0.5f) / set.Albedo.Width;
            float v = ((i / set.Albedo.Width) + 0.5f) / set.Albedo.Height;
            // Undo the sphere's half-turn: the texture runs from +X while TerrainSurface centres there.
            double directionU = u + 0.5;
            if (directionU >= 1.0) directionU -= 1.0;
            float raw = surface.HeightMap.SampleGray((float)directionU, v);

            // The surface map's R channel carries the ocean mask: 255 on water, 0 on land / sea ice.
            // B (metallic) must stay 0 everywhere: the PBR shader multiplies metallic by it, and bilinear
            // sampling along the coast would otherwise leak metallic onto beaches.
            if (raw < surface.SeaLevel - 0.01f)
            {
                waterTexels++;
                Assert.Equal(255, set.Surface.Rgba[o]);
                // Seabed is real rock terrain: not the old flat glossy "water" surface.
                Assert.True(set.Surface.Rgba[o + 1] > 120, $"seabed roughness byte {set.Surface.Rgba[o + 1]}");
            }
            else if (raw > surface.SeaLevel + 0.01f)
            {
                landTexels++;
                Assert.Equal(0, set.Surface.Rgba[o]);
                Assert.True(set.Surface.Rgba[o + 1] > 70);
            }

            // Away from the shoreline blend band the seabed albedo is neutral grey rock (no blue water tint).
            if (raw < surface.SeaLevel - 0.06f && v > 0.2f && v < 0.8f)
            {
                deepSeabedTexels++;
                int r = set.Albedo.Rgba[o];
                int g = set.Albedo.Rgba[o + 1];
                int b = set.Albedo.Rgba[o + 2];
                Assert.True(Math.Abs(r - g) <= 24, $"seabed tinted: r={r} g={g} b={b}");
                Assert.True(Math.Abs(g - b) <= 24, $"seabed tinted: r={r} g={g} b={b}");
            }

            Assert.Equal(0, set.Surface.Rgba[o + 2]);
        }

        Assert.True(waterTexels > 0 && landTexels > 0, "the test terrain should contain both sea and land");
        Assert.True(deepSeabedTexels > 0, "the test terrain should contain deep seabed texels");
    }

    [Fact]
    public void PolarIceCapIsLandAboveSeaLevelAndMaskedOutOfTheOcean()
    {
        TerrainSettings settings = SmallSettings();
        TerrainSurface surface = TerrainAssets.Create(settings);

        // Near the poles the ice cap is lifted above sea level: it is land (collision, mask, snow palette).
        Double3[] polarDirections =
        [
            new Double3(0.10, 0.99, -0.05).Normalized,
            new Double3(-0.08, -0.99, 0.10).Normalized,
        ];

        foreach (Double3 direction in polarDirections)
        {
            double raw = surface.RawHeightAt(direction);
            Assert.True(raw > surface.SeaLevel, $"polar ice should be above sea level: raw={raw:F4} sea={surface.SeaLevel}");
            Assert.True(surface.ElevationFromHeight(raw) > 0.0, "polar ice elevation should be positive");
        }

        TerrainTextureSet set = TerrainTextureAssets.Create(settings, surface);
        int polarTexels = 0;
        for (int y = 0; y < set.Surface.Height; y++)
        {
            float v = (y + 0.5f) / set.Surface.Height;
            if (Math.Abs(0.5 - v) * 2.0 < 0.90) continue; // |lat| < ~81°: outside the cap
            for (int x = 0; x < set.Surface.Width; x++)
            {
                int o = ((y * set.Surface.Width) + x) * 4;
                polarTexels++;
                Assert.Equal(0, set.Surface.Rgba[o]);
                Assert.Equal(0, set.Surface.Rgba[o + 2]);
                // Snow-white ice, not grey seabed.
                Assert.True(set.Albedo.Rgba[o] > 150 && set.Albedo.Rgba[o + 1] > 150 && set.Albedo.Rgba[o + 2] > 150,
                    $"ice cap texel should be snow white: {set.Albedo.Rgba[o]},{set.Albedo.Rgba[o + 1]},{set.Albedo.Rgba[o + 2]}");
            }
        }

        Assert.True(polarTexels > 0);
    }

    [Fact]
    public void ShorelineCoverage_ShouldBeContinuousInsteadOfBinary()
    {
        // The blurred mask crosses 0.5 at the sub-texel shoreline; the old hard threshold jumped from 0 to 1
        // between adjacent texels. The sharpened blend must pass through 0.5 and stay bounded and monotone.
        Assert.Equal(0.0f, TerrainTextureAssets.ShorelineLandFraction(0.30f));
        Assert.Equal(1.0f, TerrainTextureAssets.ShorelineLandFraction(0.70f));
        Assert.Equal(0.5f, TerrainTextureAssets.ShorelineLandFraction(0.5f), 5);

        float previous = 0.0f;
        for (int i = 0; i <= 100; i++)
        {
            float blurred = i / 100.0f;
            float coverage = TerrainTextureAssets.ShorelineLandFraction(blurred);
            Assert.InRange(coverage, 0.0f, 1.0f);
            Assert.True(coverage >= previous, "shoreline coverage should not fall while crossing from sea to land");
            previous = coverage;
        }
    }

    [Fact]
    public void CachedMapsRoundTripAndFingerprintChangesRebuild()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsp-texture-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            TerrainSettings settings = SmallSettings();
            TerrainSurface surface = TerrainAssets.Create(settings);

            TerrainTextureSet first = TerrainTextureAssets.LoadOrCreate(directory, settings, surface, out bool created);
            Assert.True(created);

            TerrainTextureSet second = TerrainTextureAssets.LoadOrCreate(directory, settings, surface, out bool createdAgain);
            Assert.False(createdAgain);
            Assert.Equal(first.Albedo.Rgba, second.Albedo.Rgba);
            Assert.Equal(first.Normal.Rgba, second.Normal.Rgba);
            Assert.Equal(first.Surface.Rgba, second.Surface.Rgba);

            TerrainSettings changed = settings with { Seed = settings.Seed + 1 };
            TerrainTextureAssets.LoadOrCreate(directory, changed, surface, out bool rebuilt);
            Assert.True(rebuilt);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CappedWidthMapsUseSeparateCacheFilesAndMatchRequestedSize()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsp-texture-low-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            TerrainSettings settings = SmallSettings();
            TerrainSurface surface = TerrainAssets.Create(settings);
            const int capped = 128;

            TerrainTextureSet low = TerrainTextureAssets.LoadOrCreate(directory, settings, surface, capped, out bool created);
            Assert.True(created);
            Assert.Equal(capped, low.Albedo.Width);
            Assert.Equal(capped / 2, low.Albedo.Height);
            Assert.Equal(capped, low.Normal.Width);
            Assert.Equal(capped, low.Surface.Width);
            Assert.True(File.Exists(Path.Combine(directory, "planet-albedo-128.png")));

            TerrainTextureSet lowAgain = TerrainTextureAssets.LoadOrCreate(
                directory, settings, surface, capped, out bool createdAgain);
            Assert.False(createdAgain);
            Assert.Equal(low.Albedo.Rgba, lowAgain.Albedo.Rgba);
            Assert.Equal(low.Normal.Rgba, lowAgain.Normal.Rgba);
            Assert.Equal(low.Surface.Rgba, lowAgain.Surface.Rgba);

            // The full-size set is a separate cache, so the two qualities never overwrite each other.
            TerrainTextureSet full = TerrainTextureAssets.LoadOrCreate(directory, settings, surface, out bool fullCreated);
            Assert.True(fullCreated);
            Assert.Equal(256, full.Albedo.Width);
            Assert.True(File.Exists(Path.Combine(directory, "planet-albedo.png")));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DetailAtlasPacksOneLayerPerChannel()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsp-detail-atlas-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] atlas = TerrainDetailAssets.LoadOrCreateAtlas(directory, out bool created);
            Assert.True(created);
            Assert.Equal(TerrainDetailAssets.TextureSize * TerrainDetailAssets.TextureSize * 4, atlas.Length);

            byte[] layers = TerrainDetailAssets.LoadOrCreate(directory, out bool loadedAgain);
            Assert.False(loadedAgain);
            int texels = TerrainDetailAssets.TextureSize * TerrainDetailAssets.TextureSize;
            for (int i = 0; i < texels; i++)
            {
                Assert.Equal(layers[i * 4], atlas[i * 4]);
                Assert.Equal(layers[(texels + i) * 4], atlas[i * 4 + 1]);
                Assert.Equal(layers[(2 * texels + i) * 4], atlas[i * 4 + 2]);
                Assert.Equal(layers[(3 * texels + i) * 4], atlas[i * 4 + 3]);
            }
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
