using System;
using TSP.Core.Terrain;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
///     Landform coverage contract for terrestrial worlds: the height field must contain distinct plains, hills,
///     mountains and desert dune seas instead of one uniform noise field. A small planet radius keeps the
///     26–40 km dune wavelengths resolved by a 512×256 test map, so dunes are measurable in the height samples.
/// </summary>
public sealed class TerrainLandformTests
{
    [Fact]
    public void Terrestrial_ShouldHavePlainsHillsMountainsAndDuneSeas()
    {
        var settings = new TerrainSettings(
            "tulth",
            Radius: 300_000.0,
            Seed: 20261208,
            Width: 512,
            Height: 256,
            SeaLevel: 0.5,
            MaxElevation: 15_000.0,
            SeaDepth: 6_000.0,
            Style: TerrainStyle.Terrestrial);

        TerrainSurface surface = TerrainAssets.Create(settings);

        int width = surface.HeightMap.Width;
        int height = surface.HeightMap.Height;
        byte[] heightPixels = surface.HeightMap.Rgba;
        byte[] colorPixels = surface.ColorMap!.Rgba;
        double sea = surface.SeaLevel;

        var raw = new double[width * height];
        for (int i = 0; i < raw.Length; i++)
            raw[i] = heightPixels[i * 4] / 255.0;

        int land = 0;
        int water = 0;
        int green = 0;
        int sand = 0;
        int snow = 0;
        int plains = 0;
        int hills = 0;
        int rough = 0;
        int desertSand = 0;
        int duneSand = 0;

        for (int y = 1; y < height - 1; y++)
        {
            for (int x = 1; x < width - 1; x++)
            {
                int index = (y * width) + x;
                double heightHere = raw[index];
                if (heightHere < sea)
                {
                    water++;
                    continue;
                }

                land++;
                int offset = index * 4;
                byte r = colorPixels[offset];
                byte g = colorPixels[offset + 1];
                byte b = colorPixels[offset + 2];

                bool greenPixel = g > r + 4 && g > b + 8;
                bool sandPixel = r > b + 18 && r > g + 4;
                bool snowPixel = r > 210 && g > 210 && b > 210;
                if (greenPixel) green++;
                if (sandPixel) sand++;
                if (snowPixel) snow++;

                double high = Math.Max(
                    Math.Max(raw[((y - 1) * width) + x], raw[((y + 1) * width) + x]),
                    Math.Max(raw[(y * width) + x - 1], raw[(y * width) + x + 1]));
                double low = Math.Min(
                    Math.Min(raw[((y - 1) * width) + x], raw[((y + 1) * width) + x]),
                    Math.Min(raw[(y * width) + x - 1], raw[(y * width) + x + 1]));
                double localRange = high - low;

                if (localRange < 0.004) plains++;
                else if (localRange < 0.03) hills++;
                else rough++;

                double latitude = Math.Abs((0.5 - ((y + 0.5) / height)) * 180.0);
                if (sandPixel && latitude > 12.0 && latitude < 40.0)
                {
                    desertSand++;
                    if (localRange > 0.02) duneSand++;
                }
            }
        }

        Assert.True(water > land / 20, $"water fraction too small: {water}/{width * height}");
        Assert.True(land > (width * height) * 0.15, "land fraction too small");
        Assert.True(green > land * 0.30, $"vegetated land too small: {green}/{land}");
        Assert.True(sand > land * 0.05, $"desert sand too small: {sand}/{land}");
        Assert.True(snow > land * 0.03, $"snow/mountain coverage too small: {snow}/{land}");

        Assert.True(plains > land * 0.05, $"too few low-relief plains: {plains}/{land}");
        Assert.True(hills > land * 0.20, $"too few rolling hills: {hills}/{land}");
        Assert.True(rough > land * 0.05, $"too few steep mountain pixels: {rough}/{land}");

        Assert.True(desertSand > 500, $"subtropical desert sand too small: {desertSand}");
        Assert.True(
            duneSand > desertSand * 0.20,
            $"dune relief too rare inside desert sand: {duneSand}/{desertSand}");
    }
}
