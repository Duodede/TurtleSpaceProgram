using System;
using TSP.Core.Numerics;
using TSP.Core.Terrain;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 天体风格化的契约。
///
/// 三颗天体共用同一套网格/LOD/碰撞代码，只有高度场与调色不同。
/// 这里锁的是"风格确实分开了"——最怕的是复制粘贴之后，
/// 卫星上长出草地、恒星上出现海平面这种一眼假的错误。
/// </summary>
public sealed class TerrainStyleTests
{
    [Fact]
    public void Presets_ShouldMatchKnownBodies()
    {
        TerrainSettings tulth = TerrainPresets.For("tulth", 2_914_000.0);
        TerrainSettings tunar = TerrainPresets.For("tunar", 794_700.0);
        TerrainSettings tolar = TerrainPresets.For("tolar", 318_227_000.0);

        Assert.Equal(TerrainStyle.Terrestrial, tulth.Style);
        Assert.True(tulth.SeaLevel > 0.0, "类地行星必须有海平面");

        Assert.Equal(TerrainStyle.Moon, tunar.Style);
        Assert.Equal(0.0, tunar.SeaLevel);
        Assert.True(tunar.MaxElevation > 0.0 && tunar.MaxElevation < tulth.MaxElevation,
            $"卫星起伏 {tunar.MaxElevation} 应小于行星 {tulth.MaxElevation}");

        Assert.Equal(TerrainStyle.Star, tolar.Style);
        Assert.Equal(0.0, tolar.MaxElevation);
    }

    [Theory]
    [InlineData(TerrainStyle.Moon)]
    [InlineData(TerrainStyle.Star)]
    public void NonTerrestrial_ShouldNotUseGreenOrSeaBlue(TerrainStyle style)
    {
        TerrainSettings settings = Small(style, seed: 4242);
        TerrainSurface surface = TerrainAssets.Create(settings);

        // 均匀撒点：卫星不该出现"绿 > 红"（植被），恒星不该出现"蓝 > 红"（海）。
        for (int i = 0; i < 400; i++)
        {
            double z = -1.0 + 2.0 * i / 399.0;
            double radius = Math.Sqrt(Math.Max(0.0, 1.0 - z * z));
            double angle = i * 2.399963;

            var direction = new Double3(Math.Cos(angle) * radius, z, Math.Sin(angle) * radius);
            Float3 color = surface.ColorAt(direction);

            if (style == TerrainStyle.Moon)
            {
                Assert.True(color.Y <= color.X + 0.06f,
                    $"卫星颜色偏绿：({color.X:F2},{color.Y:F2},{color.Z:F2})");
            }
            else
            {
                Assert.True(color.Z <= color.X + 0.02f,
                    $"恒星颜色偏蓝：({color.X:F2},{color.Y:F2},{color.Z:F2})");
            }
        }
    }

    [Fact]
    public void Moon_ShouldHaveRelief_ButNoSea()
    {
        TerrainSurface surface = TerrainAssets.Create(Small(TerrainStyle.Moon, seed: 999));

        double min = 1.0;
        double max = 0.0;

        for (int i = 0; i < 500; i++)
        {
            double u = (i % 25 + 0.5) / 25.0;
            double v = (i / 25 + 0.5) / 20.0;
            double raw = surface.RawHeightAt(TerrainSurface.FromUv(u, v));

            min = Math.Min(min, raw);
            max = Math.Max(max, raw);
        }

        Assert.True(max - min > 0.15, $"卫星高度起伏只有 {max - min:F2}，地形会像一颗光滑球");
        Assert.False(surface.HasSea, "卫星不应有海");
    }

    [Fact]
    public void Star_RadiusMustBeConstant()
    {
        TerrainSurface surface = TerrainAssets.Create(Small(TerrainStyle.Star, seed: 777));

        for (int i = 0; i < 200; i++)
        {
            double z = -1.0 + 2.0 * i / 199.0;
            double r = Math.Sqrt(Math.Max(0.0, 1.0 - z * z));
            var direction = new Double3(r, z, 0.0);

            Assert.Equal(surface.MeanRadius, surface.RadiusAt(direction), 3);
        }
    }

    [Fact]
    public void Create_ShouldBeDeterministic_ForEveryStyle()
    {
        foreach (TerrainStyle style in Enum.GetValues<TerrainStyle>())
        {
            TerrainSurface a = TerrainAssets.Create(Small(style, seed: 1234));
            TerrainSurface b = TerrainAssets.Create(Small(style, seed: 1234));

            for (int i = 0; i < 64; i++)
            {
                double u = (i + 0.5) / 64.0;
                var direction = TerrainSurface.FromUv(u, (i % 8 + 0.5) / 8.0);

                Assert.Equal(a.RawHeightAt(direction), b.RawHeightAt(direction), 6);
                Assert.Equal(a.ColorAt(direction), b.ColorAt(direction));
            }
        }
    }

    private static TerrainSettings Small(TerrainStyle style, int seed)
    {
        TerrainSettings basis = TerrainPresets.For(
            style switch
            {
                TerrainStyle.Moon => "tunar",
                TerrainStyle.Star => "tolar",
                _ => "tulth",
            },
            1_000_000.0);

        return basis with { Width = 128, Height = 64, Seed = seed };
    }
}
