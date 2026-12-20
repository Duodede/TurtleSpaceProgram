using System;
using System.Globalization;
using System.IO;

namespace TSP.Core.Terrain;

/// <summary>细节贴图的种类。数组顺序就是纹理数组的层号，不要随意调换。</summary>
public enum TerrainDetailKind
{
    Grass = 0,
    Rock = 1,
    Sand = 2,
    Snow = 3,
}

/// <summary>
/// 近地面细节贴图（草 / 岩 / 沙 / 雪）的生成与加载。
///
/// 为什么是灰度而不是彩色：地表配色由顶点色与高度分带决定，贴图只负责
/// "近距离那种颗粒感"。灰度可以乘到任意底色上，不与调色板打架；
/// 彩色贴图铺到另一种底色上会立刻显脏。
///
/// 为什么必须可平铺：贴图会在几米到几十米尺度上重复几万次，只要有接缝，
/// 近地面就是一张规则网格。所以所有噪声都按**整数周期**取哈希，
/// 频率逐层翻倍（8→16→32→64→128），每一层在 1.0 处正好接上自己。
///
/// 为什么放在 Core、还带指纹：仓库里已经有了这四张图（开发早期，
/// 占位素材也一并入库），但素材是被复制到别的机器上的——没有指纹时，
/// 改了生成算法旧图仍会被复用，画面停在旧版本。高度图早就用
/// <see cref="TerrainAssets.MetaFileName"/> 解决了这个问题，这里沿用同一套做法。
/// </summary>
public static class TerrainDetailAssets
{
    /// <summary>四张图的文件名，与 <see cref="TerrainDetailKind"/> 的顺序一一对应。</summary>
    public static readonly string[] FileNames =
    [
        "detail-grass.png",
        "detail-rock.png",
        "detail-sand.png",
        "detail-snow.png",
    ];

    /// <summary>贴图边长。512 在 4 km 淡入距离下已经看不出重复。</summary>
    public const int TextureSize = 512;

    /// <summary>层数，也是纹理数组的 arrayLayer 数。</summary>
    public const int LayerCount = 4;

    /// <summary>
    /// 生成算法版本。改了噪声/频率/调色就 +1，否则别的机器会继续用旧图
    /// （高度图踩过：只比对尺寸时，调色板提亮了画面还是旧的暗色）。
    /// </summary>
    public const int GeneratorVersion = 1;

    /// <summary>指纹文件名。与贴图放在同一目录。</summary>
    public const string MetaFileName = "detail.meta";

    private static string DescribeSettings() =>
        string.Create(CultureInfo.InvariantCulture,
            $"version={GeneratorVersion}\n" +
            $"size={TextureSize}\n" +
            $"layers={LayerCount}\n");

    /// <summary>
    /// 读四张细节贴图并拼成纹理数组的连续像素块
    /// （layer 0 草 / 1 岩 / 2 沙 / 3 雪，每层 512×512×4 字节）。
    ///
    /// 缺文件或指纹不匹配就现生成并写盘：这是"新机器 clone 下来直接能跑"的保证，
    /// 生成器不再需要人手动先跑一遍。只有尺寸不符或解码失败才抛异常——
    /// 那两种情况是素材坏了，静默覆盖会掩盖真正的问题。
    /// </summary>
    public static byte[] LoadOrCreate(string directory, out bool created)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);

        string metaPath = Path.Combine(directory, MetaFileName);
        string expected = DescribeSettings();

        bool complete = File.Exists(metaPath) && File.ReadAllText(metaPath) == expected;

        for (int i = 0; i < LayerCount && complete; i++)
            if (!File.Exists(Path.Combine(directory, FileNames[i]))) complete = false;

        var pixels = new byte[TextureSize * TextureSize * 4 * LayerCount];

        if (complete)
        {
            for (int layer = 0; layer < LayerCount; layer++)
                ReadInto(directory, layer, pixels);

            created = false;
            return pixels;
        }

        Directory.CreateDirectory(directory);

        for (int layer = 0; layer < LayerCount; layer++)
        {
            byte[] layerPixels = Create((TerrainDetailKind)layer);
            new PngImage(TextureSize, TextureSize, layerPixels)
                .Save(Path.Combine(directory, FileNames[layer]));

            layerPixels.CopyTo(pixels, layer * TextureSize * TextureSize * 4);
        }

        File.WriteAllText(metaPath, expected);

        created = true;
        return pixels;
    }

    /// <summary>
    ///     Loads or creates the four detail layers and packs them into one linear RGBA atlas: R = grass, G = rock,
    ///     B = sand, A = snow. The PBR shader samples the single atlas with triplanar weights on spherical worlds,
    ///     so the ground keeps metre-scale grain even where the planet-wide albedo texel is kilometres across.
    /// </summary>
    public static byte[] LoadOrCreateAtlas(string directory, out bool created)
    {
        byte[] layers = LoadOrCreate(directory, out created);
        int size = TextureSize;
        int texels = size * size;
        var atlas = new byte[texels * 4];

        for (int i = 0; i < texels; i++)
        {
            int destination = i * 4;
            atlas[destination] = layers[i * 4];
            atlas[destination + 1] = layers[(texels + i) * 4];
            atlas[destination + 2] = layers[(2 * texels + i) * 4];
            atlas[destination + 3] = layers[(3 * texels + i) * 4];
        }

        return atlas;
    }

    private static void ReadInto(string directory, int layer, byte[] target)
    {
        string path = Path.Combine(directory, FileNames[layer]);
        PngImage image = PngImage.Load(path);

        if (image.Width != TextureSize || image.Height != TextureSize)
            throw new InvalidOperationException(
                $"{path} 尺寸是 {image.Width}×{image.Height}，期望 {TextureSize}×{TextureSize}。");

        image.Rgba.CopyTo(target, layer * TextureSize * TextureSize * 4);
    }

    /// <summary>在内存里生成一层贴图（RGBA8），不碰磁盘。</summary>
    public static byte[] Create(TerrainDetailKind kind)
    {
        var pixels = new byte[TextureSize * TextureSize * 4];

        for (int y = 0; y < TextureSize; y++)
        {
            for (int x = 0; x < TextureSize; x++)
            {
                double u = (x + 0.5) / TextureSize;
                double v = (y + 0.5) / TextureSize;

                double value = kind switch
                {
                    TerrainDetailKind.Grass => Grass(u, v),
                    TerrainDetailKind.Rock => Rock(u, v),
                    TerrainDetailKind.Sand => Sand(u, v),
                    _ => Snow(u, v),
                };

                byte level = ToByte(value);
                int o = (y * TextureSize + x) * 4;

                pixels[o] = level;
                pixels[o + 1] = level;
                pixels[o + 2] = level;
                pixels[o + 3] = 255;
            }
        }

        return pixels;
    }

    // 草地：中频斑块 + 高频草簇。
    // 不做"横向拉长"的条纹——那会变成全局拉丝（像木纹），
    // 真实的草是无数簇细碎的叶片，方向随机。
    private static double Grass(double u, double v)
    {
        double patch = Fbm(u, v, baseFrequency: 8, octaves: 5, seed: 1101) - 0.5;
        double tufts = Fbm(u, v, baseFrequency: 64, octaves: 3, seed: 2202) - 0.5;
        double stubble = Fbm(u, v, baseFrequency: 128, octaves: 2, seed: 2203) - 0.5;

        return Math.Clamp(0.76 + patch * 0.50 + tufts * 0.34 + stubble * 0.14, 0.0, 1.0);
    }

    // 岩石：块面靠中低频，裂缝用"到 0.5 的距离"取脊线。
    // 裂缝必须细（×14），否则会糊成一片云状斑块，看着像细胞而不是岩面。
    private static double Rock(double u, double v)
    {
        double blocks = Fbm(u, v, baseFrequency: 6, octaves: 5, seed: 3303);
        double vein = Math.Abs(Fbm(u, v, baseFrequency: 12, octaves: 4, seed: 4404) - 0.5);
        double crack = 1.0 - Math.Clamp(vein * 14.0, 0.0, 1.0);
        double grain = Fbm(u * 2.0, v * 2.0, baseFrequency: 64, octaves: 3, seed: 5505) - 0.5;

        return Math.Clamp(0.50 + (blocks - 0.5) * 0.80 - crack * 0.42 + grain * 0.14, 0.0, 1.0);
    }

    // 沙：高频细颗粒主导，对比很小——沙漠在低空看就是一片均匀的浅色。
    private static double Sand(double u, double v)
    {
        double ripple = Fbm(u * 2.0, v * 6.0, baseFrequency: 24, octaves: 3, seed: 6606) - 0.5;
        double grain = Fbm(u, v, baseFrequency: 128, octaves: 2, seed: 7707) - 0.5;

        return Math.Clamp(0.86 + ripple * 0.22 + grain * 0.18, 0.0, 1.0);
    }

    // 雪：低频起伏加轻颗粒。对比要低，但不能是纯白——
    // 纯白等于没有纹理，近地面会像一张没贴图的白纸。
    private static double Snow(double u, double v)
    {
        double drift = Fbm(u, v, baseFrequency: 6, octaves: 4, seed: 8808) - 0.5;
        double grain = Fbm(u, v, baseFrequency: 96, octaves: 2, seed: 9909) - 0.5;

        return Math.Clamp(0.92 + drift * 0.16 + grain * 0.08, 0.0, 1.0);
    }

    /// <summary>多层周期值噪声，返回 0..1。每一层的周期都是整数且整除纹理尺寸。</summary>
    private static double Fbm(double u, double v, int baseFrequency, int octaves, int seed)
    {
        double sum = 0.0;
        double amplitude = 1.0;
        double total = 0.0;
        int frequency = baseFrequency;

        for (int octave = 0; octave < octaves; octave++)
        {
            sum += amplitude * PeriodicValueNoise(u * frequency, v * frequency, frequency, seed + octave * 131);
            total += amplitude;
            amplitude *= 0.5;
            frequency *= 2;
        }

        return sum / total;
    }

    private static double PeriodicValueNoise(double x, double y, int period, int seed)
    {
        int x0 = (int)Math.Floor(x);
        int y0 = (int)Math.Floor(y);

        double fx = x - x0;
        double fy = y - y0;

        // smoothstep 插值：线性插值会把网格线暴露成直角折痕。
        fx = fx * fx * (3.0 - 2.0 * fx);
        fy = fy * fy * (3.0 - 2.0 * fy);

        double n00 = Hash(x0, y0, period, seed);
        double n10 = Hash(x0 + 1, y0, period, seed);
        double n01 = Hash(x0, y0 + 1, period, seed);
        double n11 = Hash(x0 + 1, y0 + 1, period, seed);

        double top = n00 + (n10 - n00) * fx;
        double bottom = n01 + (n11 - n01) * fx;

        return top + (bottom - top) * fy;
    }

    /// <summary>整数哈希。先对周期取模，保证 u=1 与 u=0 采到同一个格点。</summary>
    private static double Hash(int x, int y, int period, int seed)
    {
        int wrappedX = ((x % period) + period) % period;
        int wrappedY = ((y % period) + period) % period;

        unchecked
        {
            uint h = (uint)(wrappedX * 374761393 + wrappedY * 668265263 + seed * 1442695041);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;

            return (h & 0xFFFFFF) / (double)0xFFFFFF;
        }
    }

    private static byte ToByte(double value) => (byte)Math.Clamp(Math.Round(value * 255.0), 0, 255);
}
