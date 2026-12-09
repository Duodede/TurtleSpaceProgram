using System;
using System.IO;
using TSP.Core.Numerics;
using TSP.Core.Terrain;

namespace TSP.Core.Tests;

/// <summary>
/// 地形数据层的契约测试。
///
/// 这些测试全部脱离 GPU：PNG 解码、坐标映射、高度映射、法线、
/// 都是纯数值，所以能在任何机器上跑。渲染那边"画错了"通常表现为
/// 一片黑或一片色块，到了 GPU 上几乎无法定位，只能在这里拦住。
/// </summary>
public sealed class TerrainTests
{
    // ─────────────────────────────────────────────────────────
    // PNG 编解码
    // ─────────────────────────────────────────────────────────

    [Fact]
    public void Png_RoundTrip_ShouldPreserveEveryPixel()
    {
        const int width = 7;
        const int height = 5;

        var random = new Random(20261208);
        var pixels = new byte[width * height * 4];
        random.NextBytes(pixels);

        // alpha 也随机：往返必须连 alpha 一起保住，否则调色板展开会悄悄丢数据。
        var image = new PngImage(width, height, pixels);

        string path = Path.Combine(Path.GetTempPath(), $"tsp-png-{Guid.NewGuid():N}.png");

        try
        {
            image.Save(path);
            PngImage loaded = PngImage.Load(path);

            Assert.Equal(width, loaded.Width);
            Assert.Equal(height, loaded.Height);
            Assert.Equal(pixels, loaded.Rgba);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Png_RejectsNonPngData()
    {
        byte[] garbage = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };

        Assert.Throws<InvalidDataException>(() => PngImage.Load(garbage));
    }

    [Fact]
    public void Png_DetectsCorruptedChunk()
    {
        var image = new PngImage(2, 2, new byte[2 * 2 * 4]);
        string path = Path.Combine(Path.GetTempPath(), $"tsp-png-bad-{Guid.NewGuid():N}.png");

        try
        {
            image.Save(path);
            byte[] bytes = File.ReadAllBytes(path);

            // 砸掉 IHDR 数据里的一个字节：CRC 必须能发现，并给出"文件损坏"而不是解压报错。
            bytes[20] ^= 0xFF;
            File.WriteAllBytes(path, bytes);

            var exception = Assert.Throws<InvalidDataException>(() => PngImage.Load(path));
            Assert.Contains("CRC", exception.Message);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    // ─────────────────────────────────────────────────────────
    // 坐标映射
    // ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0.0, 0.0, 1.0)]
    [InlineData(90.0, 0.0, 0.0)]
    [InlineData(-90.0, 0.0, -1.0)]
    [InlineData(45.0, 37.0, 12.0)]
    [InlineData(-12.0, 170.0, -55.0)]
    public void Uv_RoundTrip_ShouldRecoverDirection(double latitudeDeg, double longitudeDeg, double padding)
    {
        // padding 参数没用，只是让 InlineData 的元组长度一致，方便加用例。
        _ = padding;

        double latitude = latitudeDeg * Math.PI / 180.0;
        double longitude = longitudeDeg * Math.PI / 180.0;

        var direction = new Double3(
            Math.Cos(latitude) * Math.Cos(longitude),
            Math.Sin(latitude),
            Math.Cos(latitude) * Math.Sin(longitude));

        TerrainSurface.ToUv(direction, out float u, out float v);
        Double3 recovered = TerrainSurface.FromUv(u, v);

        Assert.Equal(direction.X, recovered.X, 6);
        Assert.Equal(direction.Y, recovered.Y, 6);
        Assert.Equal(direction.Z, recovered.Z, 6);
    }

    [Fact]
    public void Uv_ShouldPutNorthPoleAtTopOfImage()
    {
        TerrainSurface.ToUv(Double3.UnitY, out float u, out float v);

        Assert.Equal(0.5, u, 6);
        Assert.Equal(0.0, v, 6);
    }

    // ─────────────────────────────────────────────────────────
    // 高度映射
    // ─────────────────────────────────────────────────────────

    [Fact]
    public void Elevation_ShouldBeZeroAtSeaLevel()
    {
        TerrainSurface surface = MakeConstantSurface(gray: 107, seaLevel: 0.42, maxElevation: 9000.0, seaDepth: 6000.0);

        Assert.Equal(0.0, surface.ElevationFromHeight(0.42), 6);
    }

    [Fact]
    public void Elevation_ShouldReachMaximumAtWhite()
    {
        TerrainSurface surface = MakeConstantSurface(gray: 0, seaLevel: 0.42, maxElevation: 9000.0, seaDepth: 6000.0);

        Assert.Equal(9000.0, surface.ElevationFromHeight(1.0), 3);
    }

    [Fact]
    public void Elevation_ShouldReachNegativeDepthAtBlack()
    {
        TerrainSurface surface = MakeConstantSurface(gray: 0, seaLevel: 0.42, maxElevation: 9000.0, seaDepth: 6000.0);

        Assert.Equal(-6000.0, surface.ElevationFromHeight(0.0), 3);
    }

    [Fact]
    public void Elevation_WithoutSea_ShouldBeMonotonic()
    {
        TerrainSurface surface = MakeConstantSurface(gray: 0, seaLevel: 0.0, maxElevation: 1000.0, seaDepth: 0.0);

        // 映射是幂次曲线（0.5 → 0.5^1.8 ≈ 0.287），不是线性——
        // 端点必须精确，中间必须严格递增。
        Assert.Equal(0.0, surface.ElevationFromHeight(0.0), 6);
        Assert.Equal(287.174589, surface.ElevationFromHeight(0.5), 5);
        Assert.Equal(1000.0, surface.ElevationFromHeight(1.0), 6);

        double previous = -1.0;
        for (int i = 0; i <= 20; i++)
        {
            double elevation = surface.ElevationFromHeight(i / 20.0);
            Assert.True(elevation >= previous, $"高度映射在 {i / 20.0:F2} 处不单调");
            previous = elevation;
        }
    }

    // ─────────────────────────────────────────────────────────
    // 法线
    // ─────────────────────────────────────────────────────────

    [Fact]
    public void Normal_OnFlatTerrain_ShouldEqualRadialDirection()
    {
        // 全图同一个灰度 = 完全平坦，法线必须严格等于该点的径向方向。
        // 这条是所有"地形看起来像被压扁/翻折"问题的第一判据。
        TerrainSurface surface = MakeConstantSurface(gray: 140, seaLevel: 0.0, maxElevation: 8000.0, seaDepth: 0.0);

        foreach (Double3 direction in new[] { Double3.UnitX, Double3.UnitY, Double3.UnitZ, new Double3(1, 2, 3).Normalized })
        {
            Double3 normal = surface.NormalAt(direction);
            double alignment = Double3.Dot(normal, direction.Normalized);

            Assert.Equal(1.0, alignment, 5);
            Assert.Equal(1.0, normal.Length, 6);
        }
    }

    [Fact]
    public void Normal_OnSlope_ShouldTiltAwayFromUphill()
    {
        // 造一道"悬崖"：经度 0（u = 0.5）两侧灰度从 0 跳到满。
        //
        // 为什么用阶跃而不是线性斜坡：整颗星球一周只有 128 个像素时，
        // 线性斜坡的坡度只有 0.0016（法线偏 0.09°），根本测不出来。
        // 阶跃能在**一个像素**里给出 10000 m 的落差，坡度约 0.2——这才是真实山脊的量级。
        const int width = 128;
        const int height = 64;
        var pixels = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte gray = (byte)(x < width / 2 ? 0 : 255);
                int o = (y * width + x) * 4;

                pixels[o] = gray;
                pixels[o + 1] = gray;
                pixels[o + 2] = gray;
                pixels[o + 3] = 255;
            }
        }

        var surface = new TerrainSurface(
            meanRadius: 1_000_000.0,
            heightMap: new PngImage(width, height, pixels),
            seaLevel: 0.0,
            maxElevation: 10_000.0,
            seaDepth: 0.0);

        // u = 0.5 正落在阶跃上（经度 0 = +X 方向）。
        // 理论坡度：一像素角宽 2π/128 × 0.75 ≈ 0.037 rad，弧长 36.8 km，
        // 落差 10 km → 坡度约 0.27，法线与径向夹角约 12°，余弦约 0.99。
        // 这里只要证明"确实偏了且偏得合理"，不锁定具体数值（阈值会随实现微调）。
        Double3 normal = surface.NormalAt(Double3.UnitX);
        double alignment = Double3.Dot(normal, Double3.UnitX);

        Assert.True(alignment < 0.995, $"阶跃地形上法线应明显偏离径向，实际余弦 {alignment:F6}");
        Assert.True(alignment > 0.5, $"法线偏得离谱，可能方向算错，实际余弦 {alignment:F6}");
        Assert.Equal(1.0, normal.Length, 6);
    }

    // ─────────────────────────────────────────────────────────
    // 生成器
    // ─────────────────────────────────────────────────────────

    [Fact]
    public void Generator_ShouldBeDeterministicForSameSeed()
    {
        var settings = new TerrainSettings("tulth", 6_371_000.0, Seed: 424242, Width: 64, Height: 32);

        TerrainSurface first = TerrainAssets.Create(settings);
        TerrainSurface second = TerrainAssets.Create(settings);

        Assert.Equal(first.HeightMap.Rgba, second.HeightMap.Rgba);
        Assert.Equal(first.ColorMap!.Rgba, second.ColorMap!.Rgba);
    }

    [Fact]
    public void Generator_DifferentSeeds_ShouldProduceDifferentTerrain()
    {
        TerrainSurface first = TerrainAssets.Create(new TerrainSettings("a", 6_371_000.0, Seed: 1, Width: 64, Height: 32));
        TerrainSurface second = TerrainAssets.Create(new TerrainSettings("a", 6_371_000.0, Seed: 2, Width: 64, Height: 32));

        Assert.NotEqual(first.HeightMap.Rgba, second.HeightMap.Rgba);
    }

    [Fact]
    public void Generator_ShouldProduceBothLandAndSea()
    {
        TerrainSurface surface = TerrainAssets.Create(
            new TerrainSettings("tulth", 6_371_000.0, Seed: 7, Width: 256, Height: 128, SeaLevel: 0.42));

        int land = 0;
        int sea = 0;

        for (int y = 0; y < surface.HeightMap.Height; y++)
        {
            for (int x = 0; x < surface.HeightMap.Width; x++)
            {
                double u = (x + 0.5) / surface.HeightMap.Width;
                double v = (y + 0.5) / surface.HeightMap.Height;

                if (surface.RawHeightAt(TerrainSurface.FromUv(u, v)) < surface.SeaLevel) sea++;
                else land++;
            }
        }

        // 两个都要有，而且都不能是"几乎为零"——那说明海平面参数和噪声值域对不上，
        // 会得到一颗要么全是海、要么全是陆地的星球。
        int total = land + sea;
        Assert.True(land > total * 0.15, $"陆地占比过低：{land}/{total}");
        Assert.True(sea > total * 0.05, $"海洋占比过低：{sea}/{total}");
    }

    [Fact]
    public void LoadOrCreate_ShouldWriteFilesThenReuseThem()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"tsp-terrain-{Guid.NewGuid():N}");
        var settings = new TerrainSettings("test", 1_000_000.0, Seed: 99, Width: 32, Height: 16);

        try
        {
            TerrainSurface first = TerrainAssets.LoadOrCreate(directory, settings, out bool createdFirst);
            Assert.True(createdFirst);
            Assert.True(File.Exists(Path.Combine(directory, TerrainAssets.HeightFileName)));
            Assert.True(File.Exists(Path.Combine(directory, TerrainAssets.ColorFileName)));

            TerrainSurface second = TerrainAssets.LoadOrCreate(directory, settings, out bool createdSecond);
            Assert.False(createdSecond);

            // 重新加载出来的像素必须与生成时逐字节一致，否则"生成一次、之后读盘"
            // 会让地形在两台机器上长得不一样。
            Assert.Equal(first.HeightMap.Rgba, second.HeightMap.Rgba);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static TerrainSurface MakeConstantSurface(byte gray, double seaLevel, double maxElevation, double seaDepth)
    {
        const int size = 8;
        var pixels = new byte[size * size * 4];

        for (int i = 0; i < size * size; i++)
        {
            pixels[i * 4] = gray;
            pixels[i * 4 + 1] = gray;
            pixels[i * 4 + 2] = gray;
            pixels[i * 4 + 3] = 255;
        }

        return new TerrainSurface(1_000_000.0, new PngImage(size, size, pixels), null, seaLevel, maxElevation, seaDepth);
    }
}
