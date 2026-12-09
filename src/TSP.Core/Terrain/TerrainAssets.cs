using System;
using System.Globalization;
using System.IO;
using TSP.Core.Numerics;

namespace TSP.Core.Terrain;

/// <summary>生成一颗星球地表所需的参数。</summary>
public sealed record TerrainSettings(
    string BodyId,
    double Radius,
    int Seed,
    int Width = 4096,
    int Height = 2048,
    double SeaLevel = 0.50,
    // 起伏是**游戏尺度**，不是真实比例：Tulth 半径约 2914 km，真实比例的山
    // 从 100 km 高空看只有零点几度，整颗星球像一块平板。12 km 的起伏
    // 才能让低轨视角读得出山脉，又不至于到处是尖刺。
    double MaxElevation = 15_000.0,
    double SeaDepth = 6_000.0);

/// <summary>
/// 地表素材的加载与生成。
///
/// 仓库里不放 PNG（`.gitignore` 忽略 `*.png`，二进制大文件进 git 历史就删不掉），
/// 所以这里按固定种子**现生成**一张高度图与一张彩色贴图，写到
/// <c>data/terrain/&lt;body&gt;/height.png</c> 与 <c>color.png</c>。
///
/// 这样做的两个好处：
///   · 换真实素材不需要改任何代码——把同名图片覆盖掉，重启即生效；
///   · 素材缺失时不会黑屏或崩溃，而是得到一颗确定性的、可复现的星球。
/// </summary>
public static class TerrainAssets
{
    public const string HeightFileName = "height.png";
    public const string ColorFileName = "color.png";

    /// <summary>
    /// 素材指纹。存在同一目录下，加载前比对一次。
    ///
    /// 为什么需要它：高度图是灰度、本身不带尺度。星球半径从 6371 km 改到 2914 km 后，
    /// 旧图仍然"能读"，但配色里的雪线、海深全按旧尺度生成，画面会变成一颗灰白球。
    /// 指纹不一致就重生成，素材永远和当前参数配套。
    /// </summary>
    public const string MetaFileName = "terrain.meta";

    /// <summary>
    /// 生成算法版本。改了高度场/配色逻辑就 +1，否则旧素材会继续被复用
    /// （只比对半径与尺寸时踩过：调色板提亮了，画面还是旧的暗色）。
    /// </summary>
    public const int GeneratorVersion = 4;

    private static string DescribeSettings(TerrainSettings settings) =>
        string.Create(CultureInfo.InvariantCulture,
            $"version={GeneratorVersion}\n" +
            $"radius={settings.Radius:R}\n" +
            $"sea={settings.SeaLevel:R}\n" +
            $"max={settings.MaxElevation:R}\n" +
            $"depth={settings.SeaDepth:R}\n" +
            $"seed={settings.Seed}\n" +
            $"size={settings.Width}x{settings.Height}\n");

    /// <summary>
    /// 从目录加载地表；缺文件或参数不匹配就生成并写盘。
    /// <paramref name="created"/> 指出这一次是不是新生成的（用于日志）。
    /// </summary>
    public static TerrainSurface LoadOrCreate(string directory, TerrainSettings settings, out bool created)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(settings);

        string heightPath = Path.Combine(directory, HeightFileName);
        string colorPath = Path.Combine(directory, ColorFileName);
        string metaPath = Path.Combine(directory, MetaFileName);

        string expected = DescribeSettings(settings);

        if (File.Exists(heightPath) && File.Exists(colorPath) && File.Exists(metaPath) &&
            File.ReadAllText(metaPath) == expected)
        {
            PngImage height = PngImage.Load(heightPath);
            PngImage color = PngImage.Load(colorPath);
            created = false;

            return new TerrainSurface(settings.Radius, height, color, settings.SeaLevel, settings.MaxElevation, settings.SeaDepth);
        }

        TerrainSurface surface = Create(settings);

        Directory.CreateDirectory(directory);
        surface.HeightMap.Save(heightPath);
        surface.ColorMap?.Save(colorPath);
        File.WriteAllText(metaPath, expected);

        created = true;
        return surface;
    }

    /// <summary>
    /// 高度图灰度 → 海拔（m）。**几何与配色必须共用这一个函数**。
    ///
    /// 曾经分成两处实现：几何用了幂次压缩、配色还是线性——同一个灰度
    /// 几何说"8 km 岩石"、配色说"11.5 km 雪"，于是雪线出现在半山腰，
    /// 画面上是大片对不上地形的雪。
    /// </summary>
    internal static double ElevationFromRaw(double rawHeight, double seaLevel, double maxElevation, double seaDepth, bool hasSea)
    {
        if (!hasSea || rawHeight >= seaLevel)
        {
            double span = hasSea ? 1.0 - seaLevel : 1.0;
            double normalized = hasSea ? (rawHeight - seaLevel) / span : rawHeight;
            normalized = Math.Clamp(normalized, 0.0, 1.0);

            // 幂次压缩：高度图灰度近似均匀，线性映射会让一半陆地落在雪线以上。
            // 真实地形的高度分布是强偏斜的（地球陆地平均海拔 840 m，最高 8848 m）。
            return Math.Pow(normalized, 1.8) * maxElevation;
        }

        // 海平面以下不压缩——海沟本来就应该是陡的。
        double underwater = (seaLevel - rawHeight) / seaLevel;
        return -Math.Clamp(underwater, 0.0, 1.0) * seaDepth;
    }

    /// <summary>在内存里生成地表，不碰磁盘。</summary>
    public static TerrainSurface Create(TerrainSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        int width = Math.Max(8, settings.Width);
        int height = Math.Max(4, settings.Height);

        var heightPixels = new byte[width * height * 4];
        var colorPixels = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            float v = (y + 0.5f) / height;

            for (int x = 0; x < width; x++)
            {
                float u = (x + 0.5f) / width;

                Double3 direction = TerrainSurface.FromUv(u, v);

                double raw = SampleHeightField(direction, settings.Seed);
                byte gray = (byte)Math.Clamp(Math.Round(raw * 255.0), 0, 255);

                int o = (y * width + x) * 4;
                heightPixels[o] = gray;
                heightPixels[o + 1] = gray;
                heightPixels[o + 2] = gray;
                heightPixels[o + 3] = 255;

                (byte r, byte g, byte b) = SampleSurfaceColor(direction, raw, settings);
                colorPixels[o] = r;
                colorPixels[o + 1] = g;
                colorPixels[o + 2] = b;
                colorPixels[o + 3] = 255;
            }
        }

        var heightMap = new PngImage(width, height, heightPixels);
        var colorMap = new PngImage(width, height, colorPixels);

        return new TerrainSurface(settings.Radius, heightMap, colorMap, settings.SeaLevel, settings.MaxElevation, settings.SeaDepth);
    }

    /// <summary>
    /// 高度场：低频"大陆"决定海陆，高频**山脊**决定山脉。
    ///
    /// 山脉用 ridged noise 而不是普通 FBM：对噪声取绝对值再取反，
    /// 山脊线落在 |noise| ≈ 0 的位置，于是得到连续的山脉走向。
    /// 普通 FBM 叠出来的只是一团团的斑，看起来像云，不像地。
    ///
    /// 山脊必须乘 landMask 只在陆地上长：不加这个，海面以下也会出现山脊，
    /// 海平面一切就变成一堆碎岛；深海区还会出现"海底山脉"透过水下颜色的亮斑。
    /// </summary>
    private static double SampleHeightField(Double3 direction, int seed)
    {
        // 大陆：低频、大尺度。四层足够；层数再多，海岸线会碎成一圈圈环礁，
        // 整颗星球看起来像群岛而不是大陆。
        double continent = SphericalNoise.Fbm(direction * 1.15, octaves: 4, lacunarity: 2.03, gain: 0.5, seed);

        // 基准高度。0.58 的幅度让海陆大约各占一半，又不会把大陆顶到雪线以上。
        double baseHeight = 0.5 + continent * 0.58;

        // 山脉：两个尺度的 ridged 噪声叠加。
        //   · 6.0  → 约 480 km 的山系走向；
        //   · 38.0 → 约 77 km 的山脊细节（在 2048 贴图上约 9 像素，不会被采样抹平）。
        // 只用一个低频的话，山体会被插值成一面缓坡，低轨看上去仍然是平板。
        double ridgeLarge = SphericalNoise.Ridged(direction * 6.0, octaves: 4, lacunarity: 2.15, gain: 0.5, seed + 101);
        double ridgeFine = SphericalNoise.Ridged(direction * 38.0, octaves: 3, lacunarity: 2.1, gain: 0.5, seed + 111);
        // 24 km 尺度的山脊：这是"从 100 km 高空能看清"的那一层。
        // 只靠 77 km 以上的尺度，地形在低轨看起来仍是一片缓坡。
        double ridgeMicro = SphericalNoise.Ridged(direction * 120.0, octaves: 2, lacunarity: 2.0, gain: 0.5, seed + 121);
        double ridge = ridgeLarge * 0.50 + ridgeFine * 0.30 + ridgeMicro * 0.20;

        // inland 掩码让山从海岸线往里长，而不是贴着海岸起脊——那会变成一圈尖刺。
        double inland = SmoothStep(0.52, 0.70, baseHeight);
        double mountains = ridge * inland * 0.40;

        // 细节只扰动海岸与低地，幅度必须小；大了会把大陆啃出碎洞。
        double detail = SphericalNoise.Fbm(direction * 26.0, octaves: 3, lacunarity: 2.07, gain: 0.5, seed + 202) * 0.012;

        return Math.Clamp(baseHeight + mountains + detail, 0.0, 1.0);
    }

    /// <summary>按高度、纬度、细节噪声决定像素颜色，模仿卫星影像的分带。</summary>
    private static (byte R, byte G, byte B) SampleSurfaceColor(Double3 direction, double raw, TerrainSettings settings)
    {
        double seaLevel = Math.Max(settings.SeaLevel, 1e-6);
        double signedLatitude = Math.Asin(Math.Clamp(direction.Y, -1.0, 1.0)) * 180.0 / Math.PI;
        double latitude = Math.Abs(signedLatitude);

        // 颜色扰动：让色块边缘不整齐，否则分带看起来像图纸上的等高线填色。
        double speckle = SphericalNoise.Fbm(direction * 47.0, octaves: 3, lacunarity: 2.0, gain: 0.5, settings.Seed + 303);

        // 大尺度湿度：决定同一纬度上是草原还是沙漠。
        double moisture = SphericalNoise.Fbm(direction * 7.0, octaves: 3, lacunarity: 2.1, gain: 0.5, settings.Seed + 404);

        if (raw < seaLevel)
        {
            // 海：浅海偏青，深海偏深蓝。用 smoothstep 而不是线性，
            // 大陆架（浅水）才会形成一条清楚的亮边。
            double depth = Math.Clamp((seaLevel - raw) / seaLevel, 0.0, 1.0);
            var shallow = new Double3(0.12, 0.42, 0.64);
            var deep = new Double3(0.03, 0.10, 0.24);
            Double3 water = Lerp3(shallow, deep, SmoothStep(0.05, 0.72, depth));

            // 极地海冰：只在 |y| > 0.93 之后出现，否则温带海洋也会被涂白。
            double seaIce = SmoothStep(0.93, 0.985, Math.Abs(direction.Y));
            water = Lerp3(water, new Double3(0.84, 0.89, 0.94), seaIce * 0.9);

            return Pack(Jitter(water, speckle * 0.012));
        }

        // 陆地：按**绝对高度**分带。高度必须用与几何完全相同的映射函数——
        // 两处各写一份的话，雪线会和真实地形对不上（踩过：几何 8 km、配色 11.5 km）。
        double elevation = ElevationFromRaw(raw, settings.SeaLevel, settings.MaxElevation, settings.SeaDepth, settings.SeaLevel > 0);
        double t = elevation + speckle * 180.0;

        // 副热带沙漠带（约 15°–35°），叠加湿度噪声决定哪里真的干旱。
        // 没有这一带，整颗星球会是一条均匀的绿带，很像"程序生成"。
        double desertBelt = Math.Exp(-Math.Pow((latitude - 24.0) / 13.0, 2.0));
        double aridity = 0.5 + moisture * 0.5;
        double desert = SmoothStep(0.45, 0.75, desertBelt * (0.55 + 0.45 * aridity));

        // 颜色在 UNORM 交换链上是"直接显示值"（不做 sRGB 转换）。
        // 旧调色板是照 sRGB 直觉写的，实际渲染出来整体偏暗；这里统一提亮一档。
        var beach = new Double3(0.82, 0.77, 0.60);
        var grass = new Double3(0.36, 0.56, 0.24);
        var forest = new Double3(0.26, 0.46, 0.20);
        var taiga = new Double3(0.28, 0.40, 0.25);
        var sand = new Double3(0.84, 0.75, 0.53);
        var rock = new Double3(0.54, 0.50, 0.44);
        var snow = new Double3(0.95, 0.96, 0.98);

        Double3 color = beach;
        color = Lerp3(color, grass, SmoothStep(30.0, 220.0, t));
        color = Lerp3(color, forest, SmoothStep(250.0, 1600.0 + 900.0 * aridity, t));
        color = Lerp3(color, sand, desert * SmoothStep(50.0, 500.0, t));
        color = Lerp3(color, taiga, SmoothStep(45.0, 64.0, latitude));
        color = Lerp3(color, rock, SmoothStep(3500.0, 5500.0, t));

        // 雪线随纬度下降：赤道约 9 km，极地约 5 km。只让高山戴雪，
        // 不再像旧版那样半个星球都在雪线以上。
        double snowLine = 9000.0 - 4000.0 * SmoothStep(35.0, 75.0, latitude);
        color = Lerp3(color, snow, SmoothStep(snowLine - 260.0, snowLine + 260.0, t));

        // 极地冰盖：阈值收到 0.93，温带不会被误涂白。
        double polarSnow = SmoothStep(0.93, 0.985, Math.Abs(direction.Y));
        color = Lerp3(color, snow, polarSnow * 0.95);

        return Pack(Jitter(color, speckle * 0.02));
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        if (edge1 <= edge0) return x >= edge1 ? 1.0 : 0.0;

        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    private static Double3 Lerp3(Double3 a, Double3 b, double t) => a + (b - a) * t;

    /// <summary>给三个分量加同一个偏移。色块边缘的碎斑就靠它，否则分带像等高线填色。</summary>
    private static Double3 Jitter(Double3 color, double amount) =>
        new(color.X + amount, color.Y + amount, color.Z + amount);

    private static (byte R, byte G, byte B) Pack(Double3 color) => (
        (byte)Math.Clamp(Math.Round(color.X * 255.0), 0, 255),
        (byte)Math.Clamp(Math.Round(color.Y * 255.0), 0, 255),
        (byte)Math.Clamp(Math.Round(color.Z * 255.0), 0, 255));
}

/// <summary>
/// 球面 3D 梯度噪声。
///
/// 用 3D 而不是 2D：地表是球面，2D 噪声贴上去会在 ±180° 经线处出现接缝，
/// 而且两极会被无限拉伸。3D 噪声在球面上天然连续——这是唯一不用做环绕处理的选择。
///
/// 哈希必须是**整数**哈希。早先试过 <c>fract(p.x*p.y*p.z*K)</c> 这类浮点哈希，
/// 高频段（p ≈ 1e3）时乘积到 1e13，float32 的小数位只剩 2^21，
/// 噪声直接退化成量化台阶——表现为地表一片规则的方格。
/// </summary>
public static class SphericalNoise
{
    /// <summary>分形叠加。返回值域约 ±0.9。</summary>
    public static double Fbm(Double3 point, int octaves, double lacunarity, double gain, int seed)
    {
        if (octaves <= 0) throw new ArgumentOutOfRangeException(nameof(octaves));

        double sum = 0.0;
        double amplitude = 1.0;
        double frequency = 1.0;
        double norm = 0.0;

        for (int i = 0; i < octaves; i++)
        {
            sum += Gradient(point * frequency, seed + i * 7919) * amplitude;
            norm += amplitude;

            amplitude *= gain;
            frequency *= lacunarity;
        }

        return norm > 0.0 ? sum / norm : 0.0;
    }

    /// <summary>
    /// 脊状分形（Musgrave 的 ridged multifractal），值域约 0..1。
    ///
    /// 与 <see cref="Fbm"/> 的唯一区别：每层先取 <c>1−|n|</c> 再平方，然后把
    /// **这一层的结果当作下一层的权重**。权重让高频细节集中在前一层已经很高的地方，
    /// 于是脊线在不同尺度上互相咬合，得到连续的山脉走向 —— 而不是一片鼓包。
    ///
    /// 这也是"地形像不像地表"最关键的一步：普通的 FBM 叠出来永远像云层。
    /// </summary>
    public static double Ridged(Double3 point, int octaves, double lacunarity, double gain, int seed)
    {
        if (octaves <= 0) throw new ArgumentOutOfRangeException(nameof(octaves));

        double sum = 0.0;
        double amplitude = 1.0;
        double frequency = 1.0;
        double norm = 0.0;
        double weight = 1.0;

        for (int i = 0; i < octaves; i++)
        {
            double signal = 1.0 - Math.Abs(Gradient(point * frequency, seed + i * 7919));

            // 平方让脊线变尖；乘 weight 让下一层只在本层的高处长大。
            signal = signal * signal * weight;

            // 权重限幅到 1，否则高频层会指数放大，出现孤立尖刺。
            weight = Math.Clamp(signal * 2.2, 0.0, 1.0);

            sum += signal * amplitude;
            norm += amplitude;

            amplitude *= gain;
            frequency *= lacunarity;
        }

        return norm > 0.0 ? Math.Clamp(sum / norm, 0.0, 1.0) : 0.0;
    }

    /// <summary>单层 3D 梯度噪声（改进 Perlin），值域约 ±0.9。</summary>
    public static double Gradient(Double3 point, int seed)
    {
        int xi = (int)Math.Floor(point.X);
        int yi = (int)Math.Floor(point.Y);
        int zi = (int)Math.Floor(point.Z);

        double fx = point.X - xi;
        double fy = point.Y - yi;
        double fz = point.Z - zi;

        // 五次缓动：一阶与二阶导在格点处都连续，纹理上没有格子棱。
        double u = Fade(fx);
        double v = Fade(fy);
        double w = Fade(fz);

        double n000 = DotGradient(Hash(xi, yi, zi, seed), fx, fy, fz);
        double n100 = DotGradient(Hash(xi + 1, yi, zi, seed), fx - 1.0, fy, fz);
        double n010 = DotGradient(Hash(xi, yi + 1, zi, seed), fx, fy - 1.0, fz);
        double n110 = DotGradient(Hash(xi + 1, yi + 1, zi, seed), fx - 1.0, fy - 1.0, fz);
        double n001 = DotGradient(Hash(xi, yi, zi + 1, seed), fx, fy, fz - 1.0);
        double n101 = DotGradient(Hash(xi + 1, yi, zi + 1, seed), fx - 1.0, fy, fz - 1.0);
        double n011 = DotGradient(Hash(xi, yi + 1, zi + 1, seed), fx, fy - 1.0, fz - 1.0);
        double n111 = DotGradient(Hash(xi + 1, yi + 1, zi + 1, seed), fx - 1.0, fy - 1.0, fz - 1.0);

        double x00 = Lerp(n000, n100, u);
        double x10 = Lerp(n010, n110, u);
        double x01 = Lerp(n001, n101, u);
        double x11 = Lerp(n011, n111, u);

        double y0 = Lerp(x00, x10, v);
        double y1 = Lerp(x01, x11, v);

        return Lerp(y0, y1, w);
    }

    private static double Fade(double t) => t * t * t * (t * (t * 6.0 - 15.0) + 10.0);

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    /// <summary>
    /// 整数哈希。乘法用互质的奇常数，再做两轮 xorshift 混合。
    /// <paramref name="seed"/> 参与每一轮，所以不同倍频之间是独立的。
    /// </summary>
    private static uint Hash(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)seed * 0x9E3779B1u;

            h ^= (uint)x * 0x8DA6B343u;
            h ^= (uint)y * 0xD8163841u;
            h ^= (uint)z * 0xCB1AB31Fu;

            h ^= h >> 15;
            h *= 0x2C1B3C6Du;
            h ^= h >> 12;
            h *= 0x297A2D39u;
            h ^= h >> 15;

            return h;
        }
    }

    /// <summary>经典 Perlin 的 12 方向梯度族，按 hash 低 4 位选。</summary>
    private static double DotGradient(uint hash, double x, double y, double z)
    {
        int h = (int)(hash & 15);
        double u = h < 8 ? x : y;

        double v = h switch
        {
            < 4 => y,
            12 or 14 => x,
            _ => z,
        };

        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }
}
