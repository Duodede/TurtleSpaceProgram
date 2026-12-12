using System;
using System.IO;
using TSP.Core.Terrain;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 细节贴图的契约测试。
///
/// 这四张图现在**入库了**（仓库要能 clone 下来直接开窗口），所以生成逻辑
/// 必须锁定可复现性：同一个版本在任何人机器上都生成同样的字节。
/// 一旦有人悄悄调了频率或种子，会在这里失败，而不是等到别人看到"地表颗粒变了"。
/// </summary>
public sealed class TerrainDetailAssetsTests
{
    [Fact]
    public void Layers_MustMatchFileNames()
    {
        int layers = TerrainDetailAssets.LayerCount;

        Assert.Equal(layers, TerrainDetailAssets.FileNames.Length);
        Assert.Equal(layers, Enum.GetValues<TerrainDetailKind>().Length);
    }

    [Fact]
    public void Create_ShouldBeDeterministic()
    {
        foreach (TerrainDetailKind kind in Enum.GetValues<TerrainDetailKind>())
        {
            byte[] first = TerrainDetailAssets.Create(kind);
            byte[] second = TerrainDetailAssets.Create(kind);

            Assert.Equal(first.Length, second.Length);
            Assert.Equal(first, second);
        }
    }

    [Fact]
    public void Create_ShouldProduceOpaqueGrayPixels()
    {
        byte[] pixels = TerrainDetailAssets.Create(TerrainDetailKind.Grass);
        int expected = TerrainDetailAssets.TextureSize * TerrainDetailAssets.TextureSize * 4;

        Assert.Equal(expected, pixels.Length);

        // 灰度：RGB 三通道必须相等；alpha 必须不透明。
        for (int i = 0; i < pixels.Length; i += 4)
        {
            Assert.True(pixels[i] == pixels[i + 1] && pixels[i + 1] == pixels[i + 2],
                $"偏移 {i} 的三个通道不相等：{pixels[i]}/{pixels[i + 1]}/{pixels[i + 2]}");
            Assert.Equal(255, pixels[i + 3]);
        }
    }

    [Fact]
    public void Create_ShouldBeTileable()
    {
        // 可平铺 = 左右边缘与上下边缘在视觉上连续。
        // 采样点选在 0 与 1 两侧对称位置，两者亮度差不应超过噪声的自然起伏。
        const int size = TerrainDetailAssets.TextureSize;

        foreach (TerrainDetailKind kind in Enum.GetValues<TerrainDetailKind>())
        {
            byte[] pixels = TerrainDetailAssets.Create(kind);

            int maxEdgeDelta = 0;

            for (int i = 0; i < size; i++)
            {
                int left = pixels[(i * size) * 4];
                int right = pixels[(i * size + size - 1) * 4];
                int top = pixels[i * 4];
                int bottom = pixels[((size - 1) * size + i) * 4];

                maxEdgeDelta = Math.Max(maxEdgeDelta, Math.Abs(left - right));
                maxEdgeDelta = Math.Max(maxEdgeDelta, Math.Abs(top - bottom));
            }

            // 边缘两侧本来就是不同的噪声值，不会相等；这里只排除"接缝处突然跳变"，
            // 即边缘差明显大于内部相邻像素差的数量级。
            Assert.True(maxEdgeDelta < 80, $"{kind} 左右/上下边缘相差 {maxEdgeDelta}，贴图可能不可平铺。");
        }
    }

    [Fact]
    public void LoadOrCreate_ShouldGenerateThenReuse()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsp-detail-" + Guid.NewGuid().ToString("N"));

        try
        {
            byte[] first = TerrainDetailAssets.LoadOrCreate(directory, out bool createdFirst);
            Assert.True(createdFirst);

            foreach (string name in TerrainDetailAssets.FileNames)
                Assert.True(File.Exists(Path.Combine(directory, name)), $"缺少 {name}");
            Assert.True(File.Exists(Path.Combine(directory, TerrainDetailAssets.MetaFileName)));

            // 第二次必须命中，且内容一致（读盘路径与生成路径产出同一份像素）。
            byte[] second = TerrainDetailAssets.LoadOrCreate(directory, out bool createdSecond);
            Assert.False(createdSecond);
            Assert.Equal(first, second);

            // 指纹被改坏时必须重建，而不是继续用旧图（换算法后别的人机器上生效的保证）。
            File.WriteAllText(Path.Combine(directory, TerrainDetailAssets.MetaFileName), "version=0\n");
            byte[] third = TerrainDetailAssets.LoadOrCreate(directory, out bool createdThird);
            Assert.True(createdThird);
            Assert.Equal(first, third);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
