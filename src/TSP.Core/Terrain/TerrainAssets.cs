using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using TSP.Core.Numerics;

namespace TSP.Core.Terrain;

/// <summary>地表风格。决定高度场与调色，不影响网格/LOD/碰撞的代码路径。</summary>
public enum TerrainStyle
{
    /// <summary>类地：海陆分带、山脉、雪线。</summary>
    Terrestrial,

    /// <summary>无海卫星：月海与高地、陨石坑，灰色调。</summary>
    Moon,

    /// <summary>恒星：光球米粒组织与暗斑，几乎无起伏。</summary>
    Star,
}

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
    double SeaDepth = 6_000.0,
    TerrainStyle Style = TerrainStyle.Terrestrial);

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
    /// v11：海冰当成陆地（极地冰盖在高度场上抬到海平面以上）+ 海底改为中性灰岩石配色。
    /// </summary>
    public const int GeneratorVersion = 11;

    private static string DescribeSettings(TerrainSettings settings) =>
        string.Create(CultureInfo.InvariantCulture,
            $"version={GeneratorVersion}\n" +
            $"style={settings.Style}\n" +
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

        if (settings.Style == TerrainStyle.Terrestrial)
        {
            Parallel.For(0, height, y =>
            {
                float v = (y + 0.5f) / height;
                for (int x = 0; x < width; x++)
                {
                    float u = (x + 0.5f) / width;
                    Double3 direction = TerrainSurface.FromUv(u, v);

                    TerrestrialFields fields = EvaluateTerrestrial(direction, settings);
                    double raw = fields.Raw;
                    byte gray = (byte)Math.Clamp(Math.Round(raw * 255.0), 0, 255);

                    int o = (y * width + x) * 4;
                    heightPixels[o] = gray;
                    heightPixels[o + 1] = gray;
                    heightPixels[o + 2] = gray;
                    heightPixels[o + 3] = 255;

                    (byte r, byte g, byte b) = SampleTerrestrialColor(direction, settings, in fields);
                    colorPixels[o] = r;
                    colorPixels[o + 1] = g;
                    colorPixels[o + 2] = b;
                    colorPixels[o + 3] = 255;
                }
            });
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                float v = (y + 0.5f) / height;
                for (int x = 0; x < width; x++)
                {
                    float u = (x + 0.5f) / width;
                    Double3 direction = TerrainSurface.FromUv(u, v);

                    double raw = SampleHeightField(direction, settings);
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
        }

        var heightMap = new PngImage(width, height, heightPixels);
        var colorMap = new PngImage(width, height, colorPixels);

        return new TerrainSurface(settings.Radius, heightMap, colorMap, settings.SeaLevel, settings.MaxElevation, settings.SeaDepth);
    }

    /// <summary>按风格选高度场。三颗天体共用同一套 0..1 灰度约定，下游（半径/配色）不感知风格。</summary>
    private static double SampleHeightField(Double3 direction, TerrainSettings settings) =>
        settings.Style switch
        {
            TerrainStyle.Moon => MoonHeight(direction, settings.Seed),
            TerrainStyle.Star => StarHeight(direction, settings.Seed),
            _ => EvaluateTerrestrial(direction, settings).Raw,
        };

    /// <summary>
    /// 卫星高度场：月海（低、平）与高地（高、坑洼）。
    ///
    /// 不做"山脉"——卫星上没有流水与板块，地形是被撞击出来的。
    /// 所以用 ridged 噪声的**负值**做坑：ridged 在脊线处最大，
    /// 取反后坑缘成一圈亮边、坑底压暗，视觉上就是环形山。
    /// </summary>
    private static double MoonHeight(Double3 direction, int seed)
    {
        // 月海：大尺度低地，约占三分之一面积。
        double basin = SphericalNoise.Fbm(direction * 1.3, octaves: 4, lacunarity: 2.03, gain: 0.5, seed);
        double baseHeight = 0.52 + basin * 0.42;

        // 环形山：两个尺度。大的形成明显坑缘，小的铺满高地。
        double craterLarge = SphericalNoise.Ridged(direction * 9.0, octaves: 4, lacunarity: 2.1, gain: 0.5, seed + 11);
        double craterFine = SphericalNoise.Ridged(direction * 30.0, octaves: 3, lacunarity: 2.1, gain: 0.5, seed + 23);

        // 月海里坑少：用 baseHeight 做掩码，低地几乎不长坑。
        double craterMask = SmoothStep(0.42, 0.62, baseHeight);
        double relief = (craterLarge * 0.62 + craterFine * 0.38) * craterMask;

        double detail = SphericalNoise.Fbm(direction * 55.0, octaves: 3, lacunarity: 2.0, gain: 0.5, seed + 37) * 0.010;

        return Math.Clamp(baseHeight + relief * 0.20 - 0.10 + detail, 0.0, 1.0);
    }

    /// <summary>
    /// 恒星高度场：几乎没有几何起伏，只有大尺度对流。
    ///
    /// 起伏必须接近 0：恒星没有固体表面，`MaxElevation = 0` 时半径恒定。
    /// 这里返回的灰度只用来做颜色分层的索引（亮斑/暗斑），不参与半径。
    /// </summary>
    private static double StarHeight(Double3 direction, int seed)
    {
        double granulation = SphericalNoise.Fbm(direction * 14.0, octaves: 4, lacunarity: 2.1, gain: 0.5, seed);
        double cells = SphericalNoise.Ridged(direction * 42.0, octaves: 3, lacunarity: 2.2, gain: 0.5, seed + 7);

        return Math.Clamp(0.55 + granulation * 0.22 + cells * 0.12, 0.0, 1.0);
    }

    private static readonly Double3 DuneWindAxis = new Double3(0.88, 0.12, 0.46).Normalized;
    private static readonly Double3 DuneWindAxisB = new Double3(0.42, -0.16, -0.89).Normalized;

    /// <summary>主风向与次风向之间约 45° 的中间走向（新月形沙丘群）。</summary>
    private static readonly Double3 DuneAxisC = (DuneWindAxis + DuneWindAxisB).Normalized;

    /// <summary>主风向长波沙垄的波长（米）。</summary>
    private const double DuneLinearWavelength = 40_000.0;

    /// <summary>次风向长波沙垄的波长（米）。</summary>
    private const double DuneSecondWavelength = 33_000.0;

    /// <summary>新月形沙丘链的较短波长（米）。</summary>
    private const double DunePatchWavelength = 26_000.0;

    /// <summary>沙丘剖面：迎风坡缓、背风坡陡（二次谐波让波峰前倾），除 1.34 后值域约 ±1。</summary>
    private static double DuneProfile(double phase, double skew) =>
        (Math.Sin(phase) + (0.34 * Math.Sin((2.0 * phase) + skew))) / 1.34;

    /// <summary>
    /// 极地冰盖（海冰）掩码，0..1。阈值与配色共用一个函数：|y| 从 0.93 到 0.985 渐入，
    /// 加一点低频扰动让冰缘不是一条纬线。
    /// </summary>
    private static double PolarIceMask(Double3 direction, int seed)
    {
        double edge = SphericalNoise.Fbm(direction * 12.0, octaves: 2, lacunarity: 2.0, gain: 0.5, seed + 707);
        return SmoothStep(0.93, 0.985, Math.Abs(direction.Y) + (edge * 0.025));
    }

    private readonly struct TerrestrialFields
    {
        public readonly double Raw;
        public readonly double Desert;
        public readonly double Aridity;
        public readonly double AbsLatitudeDeg;
        public readonly double MountainMask;
        public readonly double HillMask;
        public readonly double DuneCoverage;
        public readonly double DuneWave;

        public TerrestrialFields(
            double raw,
            double desert,
            double aridity,
            double absLatitudeDeg,
            double mountainMask,
            double hillMask,
            double duneCoverage,
            double duneWave)
        {
            Raw = raw;
            Desert = desert;
            Aridity = aridity;
            AbsLatitudeDeg = absLatitudeDeg;
            MountainMask = mountainMask;
            HillMask = hillMask;
            DuneCoverage = duneCoverage;
            DuneWave = duneWave;
        }
    }

    /// <summary>
    /// 类地行星的完整地形场：大陆/海岸由低频大陆噪声决定，其上分出平原、丘陵、山脉和沙漠沙丘。
    ///
    /// · 平原：地形省噪声低处，只有很弱的起伏；
    /// · 丘陵：中等省噪声区的圆丘（约 90 km 尺度），高度变化数百米但不到雪线；
    /// · 山脉：高省噪声区的 ridged 山系（大/中/小三个尺度），是唯一能顶到雪线以上的地形；
    /// · 沙丘：副热带干旱区（与配色共用 moisture/desert 公式）的低地沙海，按低频分区噪声划成不规则
    ///   沙丘场：两套走向相差约 93° 的长波沙垄、中间走向（约 45°）且被掩码切碎的新月形沙丘链、无方向性
    ///   的星状/杂乱沙丘。每块内部走向固定（局部平行是真实沙海的形态），块与块走向不同、边界交叉过渡，
    ///   加上中等相位扭曲与中尺度振幅起伏，全图不再是一条走向的平行线。
    /// 所有场都是方向的纯函数且整数种子确定，逐像素独立，C# 端可并行按行生成。
    /// </summary>
    private static TerrestrialFields EvaluateTerrestrial(Double3 direction, TerrainSettings settings)
    {
        int seed = settings.Seed;

        // 大陆与海陆分布（保持原有海陆占比与海岸形态）。
        double continent = SphericalNoise.Fbm(direction * 1.15, octaves: 4, lacunarity: 2.03, gain: 0.5, seed);
        double baseHeight = 0.5 + continent * 0.58;

        // 大尺度地形省：relief 决定山脉带，rolling 决定丘陵/平原分布。
        double relief = SphericalNoise.Fbm(direction * 2.15, octaves: 3, lacunarity: 2.05, gain: 0.5, seed + 511);
        double rolling = SphericalNoise.Fbm(direction * 3.70, octaves: 3, lacunarity: 2.05, gain: 0.5, seed + 513);

        // 与配色共用的气候场：副热带干旱带 + 大尺度湿度噪声。
        double latitudeAbs = Math.Abs(Math.Asin(Math.Clamp(direction.Y, -1.0, 1.0))) * 180.0 / Math.PI;
        double moisture = SphericalNoise.Fbm(direction * 7.0, octaves: 3, lacunarity: 2.1, gain: 0.5, seed + 404);
        double desertBelt = Math.Exp(-Math.Pow((latitudeAbs - 24.0) / 13.0, 2.0));
        double aridity = 0.5 + (moisture * 0.5);
        double desert = SmoothStep(0.45, 0.75, desertBelt * (0.55 + (0.45 * aridity)));

        double inland = SmoothStep(0.52, 0.68, baseHeight);
        double mountainMask = Math.Clamp(inland * SmoothStep(0.02, 0.38, relief), 0.0, 1.0);
        double hillMask = Math.Clamp(
            inland * (1.0 - mountainMask) * SmoothStep(-0.28, 0.22, rolling + (0.15 * relief)),
            0.0,
            1.0);

        // 山脉：三个尺度的 ridged 噪声只在山系带里长。
        double ridgeLarge = SphericalNoise.Ridged(direction * 6.0, octaves: 4, lacunarity: 2.15, gain: 0.5, seed + 101);
        double ridgeFine = SphericalNoise.Ridged(direction * 38.0, octaves: 3, lacunarity: 2.1, gain: 0.5, seed + 111);
        double ridgeMicro = SphericalNoise.Ridged(direction * 120.0, octaves: 2, lacunarity: 2.0, gain: 0.5, seed + 121);
        double ridge = (ridgeLarge * 0.48) + (ridgeFine * 0.32) + (ridgeMicro * 0.20);
        double mountains = ridge * mountainMask * 0.44;

        // 丘陵：圆润的 FBM 起伏（不要 ridged，否则和山脉分不开），幅度足以读出丘陵但不上雪线。
        double hillShape = SphericalNoise.Fbm(direction * 42.0, octaves: 4, lacunarity: 2.05, gain: 0.5, seed + 523);
        double hills = hillShape * hillMask * 0.075;

        // 细粒起伏只轻微扰动；平原最低，丘陵/山地稍多。
        double detail = SphericalNoise.Fbm(direction * 46.0, octaves: 3, lacunarity: 2.0, gain: 0.5, seed + 202)
            * (0.003 + (0.005 * hillMask) + (0.005 * mountainMask));

        double preDune = Math.Clamp(baseHeight + mountains + hills + detail, 0.0, 1.0);

        // 沙丘：干旱 + 低地 + 非山 + 成片沙海掩码。只在离海面有安全余量的低地展开，避免沙丘把岸线挖进海里。
        double dunePatch = SphericalNoise.Fbm(direction * 8.5, octaves: 3, lacunarity: 2.08, gain: 0.5, seed + 601);
        double lowland = SmoothStep(0.53, 0.555, preDune) * (1.0 - SmoothStep(0.64, 0.72, preDune));
        double duneSwath = 0.25 + (0.75 * SmoothStep(-0.35, 0.05, dunePatch));
        double duneCoverage = Math.Clamp(
            desert * lowland * (1.0 - mountainMask) * (1.0 - (0.35 * hillMask)) * duneSwath,
            0.0,
            1.0);

        double duneWave = 0.0;
        if (duneCoverage > 0.0)
        {
            double radius = Math.Max(settings.Radius, 100_000.0);
            double kA = (Math.PI * 2.0 * radius) / DuneLinearWavelength;
            double kB = (Math.PI * 2.0 * radius) / DuneSecondWavelength;
            double kC = (Math.PI * 2.0 * radius) / DunePatchWavelength;

            // 沙海由几种走向明显不同的沙丘场拼成：低频分区噪声把沙漠划成不规则块，每块是一种形态。
            // 走向离散（而非随噪声连续旋转）：固定风向的局部平行垄脊才是真实沙海的观感，
            // 全局不再是一条走向的平行线；块边界处两套波列短暂交叉过渡，形成自然的杂乱带。
            double t = 0.5 + (0.5 * Math.Clamp(
                SphericalNoise.Fbm(direction * 2.45, octaves: 2, lacunarity: 2.05, gain: 0.5, seed + 631) * 1.6,
                -1.0,
                1.0));
            const double Band = 0.025;
            double wLinearA = 1.0 - SmoothStep(0.30 - Band, 0.30 + Band, t);
            double wPatch = SmoothStep(0.30 - Band, 0.30 + Band, t) * (1.0 - SmoothStep(0.55 - Band, 0.55 + Band, t));
            double wLinearB = SmoothStep(0.55 - Band, 0.55 + Band, t) * (1.0 - SmoothStep(0.78 - Band, 0.78 + Band, t));
            double wStar = SmoothStep(0.78 - Band, 0.78 + Band, t);

            // 中尺度振幅起伏：有的地方沙垄高、有的地方近乎平坦，垄脊不再处处等幅连续。
            double ampNoise = SphericalNoise.Fbm(direction * 8.5, octaves: 2, lacunarity: 2.1, gain: 0.5, seed + 661);
            double duneAmp = 0.12 + (0.88 * SmoothStep(-0.34, 0.20, ampNoise));

            double wave = 0.0;
            if (wLinearA > 0.001)
            {
                // 长波弯曲沙垄（主风向）：中等相位扭曲让垄脊弯曲、布满分叉，但不至于绕成同心环。
                double warp = (SphericalNoise.Fbm(direction * 5.8, octaves: 3, lacunarity: 2.05, gain: 0.5, seed + 641) * 9.5)
                    + (SphericalNoise.Fbm(direction * 15.0, octaves: 2, lacunarity: 2.1, gain: 0.5, seed + 643) * 2.8)
                    + (SphericalNoise.Fbm(direction * 34.0, octaves: 2, lacunarity: 2.05, gain: 0.5, seed + 667) * 0.55);
                double phase = (Double3.Dot(direction, DuneWindAxis) * kA) + warp;
                double skew = 0.55 + (SphericalNoise.Fbm(direction * 5.0, octaves: 2, lacunarity: 2.0, gain: 0.5, seed + 645) * 0.45);
                double lineGate = 0.76 + (0.24 * SmoothStep(
                    -0.22,
                    0.18,
                    SphericalNoise.Fbm(direction * 17.0, octaves: 2, lacunarity: 2.1, gain: 0.5, seed + 669)));
                wave += wLinearA * DuneProfile(phase, skew) * lineGate;
            }

            if (wPatch > 0.001)
            {
                // 新月形沙丘群：中间走向（A/B 之间约 45°），较短波长 + 掩码切成断续的弧形沙丘链。
                double warp = (SphericalNoise.Fbm(direction * 8.0, octaves: 2, lacunarity: 2.1, gain: 0.5, seed + 647) * 4.2)
                    + (SphericalNoise.Fbm(direction * 21.0, octaves: 2, lacunarity: 2.05, gain: 0.5, seed + 649) * 1.6);
                double phase = (Double3.Dot(direction, DuneAxisC) * kC) + warp;
                double patchGate = SmoothStep(
                    -0.08,
                    0.20,
                    SphericalNoise.Fbm(direction * 19.0, octaves: 2, lacunarity: 2.1, gain: 0.5, seed + 651));
                wave += wPatch * DuneProfile(phase, 0.8) * patchGate;
            }

            if (wLinearB > 0.001)
            {
                // 第二套长波沙垄：风向与主风向近于垂直（约 93°），波长略短。
                double warp = (SphericalNoise.Fbm(direction * 6.5, octaves: 3, lacunarity: 2.05, gain: 0.5, seed + 653) * 8.0)
                    + (SphericalNoise.Fbm(direction * 16.0, octaves: 2, lacunarity: 2.1, gain: 0.5, seed + 655) * 2.4);
                double phase = (Double3.Dot(direction, DuneWindAxisB) * kB) + warp;
                double skew = 0.65 + (SphericalNoise.Fbm(direction * 4.6, octaves: 2, lacunarity: 2.0, gain: 0.5, seed + 657) * 0.4);
                double patchGate = 0.72 + (0.28 * SmoothStep(
                    -0.25,
                    0.15,
                    SphericalNoise.Fbm(direction * 13.0, octaves: 2, lacunarity: 2.1, gain: 0.5, seed + 659)));
                wave += wLinearB * DuneProfile(phase, skew) * patchGate;
            }

            if (wStar > 0.001)
            {
                // 星状/杂乱沙丘：两个尺度的 ridged 沙山，完全没有统一走向。
                double lumpLarge = SphericalNoise.Ridged(direction * 13.0, octaves: 2, lacunarity: 2.05, gain: 0.5, seed + 663);
                double lumpFine = SphericalNoise.Ridged(direction * 46.0, octaves: 2, lacunarity: 2.15, gain: 0.5, seed + 665);
                double mound = (lumpLarge * 0.45) + (lumpFine * 0.55);
                wave += wStar * Math.Clamp((mound - 0.46) * 2.6, -1.0, 1.0);
            }

            duneWave = Math.Clamp(wave * duneAmp, -1.0, 1.0);
        }

        double raw = Math.Clamp(preDune + (duneWave * 0.030 * duneCoverage), 0.0, 1.0);

        // 海冰当成陆地：极地冰盖处把高度抬到海平面以上（带一点几米到几十米量级的雪架起伏）。
        // 高度场、配色、碰撞、远距海陆掩码都从这一个 raw 派生，所以冰盖自动是"陆地"：
        // 海面不会画在冰上，船可以落在冰上，远距掩码按 raw >= SeaLevel 判定也是陆地。
        // raw 到海拔有 pow(1.8) 压缩，0.02 左右的余量对应几十米；这里留 0.018..0.032 的雪架。
        if (settings.SeaLevel > 1.0e-6)
        {
            double ice = PolarIceMask(direction, seed);
            if (ice > 0.0)
            {
                double shelfNoise = SphericalNoise.Fbm(direction * 26.0, octaves: 2, lacunarity: 2.05, gain: 0.5, seed + 709);
                double shelf = settings.SeaLevel + 0.018 + (0.007 * (shelfNoise + 1.0));
                double lifted = Math.Max(raw, shelf);
                raw = raw + ((lifted - raw) * ice);
            }
        }

        return new TerrestrialFields(
            raw,
            desert,
            aridity,
            latitudeAbs,
            mountainMask,
            hillMask,
            duneCoverage,
            duneWave);
    }

    /// <summary>按高度、纬度、细节噪声决定像素颜色，模仿卫星影像的分带。</summary>
    private static (byte R, byte G, byte B) SampleSurfaceColor(Double3 direction, double raw, TerrainSettings settings)
    {
        if (settings.Style == TerrainStyle.Moon) return MoonColor(direction, raw, settings);
        if (settings.Style == TerrainStyle.Star) return StarColor(direction, raw, settings);

        TerrestrialFields fields = EvaluateTerrestrial(direction, settings);
        return SampleTerrestrialColor(direction, settings, in fields);
    }

    private static (byte R, byte G, byte B) SampleTerrestrialColor(
        Double3 direction,
        TerrainSettings settings,
        in TerrestrialFields fields)
    {
        double raw = fields.Raw;
        double seaLevel = Math.Max(settings.SeaLevel, 1e-6);
        double speckle = SphericalNoise.Fbm(direction * 47.0, octaves: 3, lacunarity: 2.0, gain: 0.5, settings.Seed + 303);

        if (raw < seaLevel)
        {
            // 海底：中性灰岩石，按水深从浅灰砂砾（浅水陆架）渐变到暗玄武岩（深海盆）。
            // 海水颜色不画在这里——海面由渲染层的独立海面球负责，地表贴图只描述海底本身。
            double depth = Math.Clamp((seaLevel - raw) / seaLevel, 0.0, 1.0);
            var shallow = new Double3(0.40, 0.39, 0.37);
            var mid = new Double3(0.27, 0.26, 0.25);
            var deep = new Double3(0.14, 0.14, 0.15);
            Double3 seabed = Lerp3(Lerp3(shallow, mid, SmoothStep(0.03, 0.45, depth)), deep, SmoothStep(0.35, 0.95, depth));
            return Pack(Jitter(seabed, speckle * 0.02));
        }

        double elevation = ElevationFromRaw(raw, settings.SeaLevel, settings.MaxElevation, settings.SeaDepth, settings.SeaLevel > 0);
        double t = elevation + (speckle * 180.0);
        double desert = fields.Desert;
        double aridity = fields.Aridity;
        double latitude = fields.AbsLatitudeDeg;

        var beach = new Double3(0.82, 0.77, 0.60);
        var grass = new Double3(0.36, 0.56, 0.24);
        var forest = new Double3(0.26, 0.46, 0.20);
        var steppe = new Double3(0.50, 0.54, 0.28);
        var taiga = new Double3(0.28, 0.40, 0.25);
        var sandBase = new Double3(0.84, 0.75, 0.53);
        var sandTrough = new Double3(0.78, 0.68, 0.48);
        var sandCrest = new Double3(0.90, 0.81, 0.60);
        var gravel = new Double3(0.63, 0.56, 0.45);
        var rock = new Double3(0.54, 0.50, 0.44);
        var snow = new Double3(0.95, 0.96, 0.98);

        Double3 color = beach;
        color = Lerp3(color, grass, SmoothStep(30.0, 220.0, t));
        double plain = Math.Clamp(1.0 - fields.HillMask - fields.MountainMask, 0.0, 1.0);
        color = Lerp3(color, steppe, plain * (0.32 + (0.18 * aridity)) * (1.0 - desert));
        color = Lerp3(color, forest, SmoothStep(250.0, 1600.0 + (900.0 * aridity), t));
        color = Lerp3(color, forest, fields.HillMask * 0.28 * (1.0 - desert) * SmoothStep(80.0, 700.0, t));

        // 沙漠：沙海（沙丘）与砾漠分开。沙丘带用波峰/波谷的细小色差把沙垄读出来；
        // 该色差只是反照率纹理变化 ±5%，真实阴影仍由法线贴图和地形光照给出。
        double duneCrest = Math.Clamp(0.5 + (0.5 * fields.DuneWave), 0.0, 1.0);
        Double3 duneTone = Lerp3(sandTrough, sandCrest, duneCrest);
        Double3 desertTone = Lerp3(sandBase, gravel, (1.0 - fields.DuneCoverage) * 0.55);
        desertTone = Lerp3(desertTone, duneTone, fields.DuneCoverage);
        color = Lerp3(color, desertTone, desert * SmoothStep(30.0, 220.0, t));

        color = Lerp3(color, taiga, SmoothStep(45.0, 64.0, latitude));
        color = Lerp3(color, rock, SmoothStep(3500.0, 5500.0, t));

        // 雪线随纬度下降：赤道约 9 km，极地约 5 km。
        double snowLine = 9000.0 - (4000.0 * SmoothStep(35.0, 75.0, latitude));
        color = Lerp3(color, snow, SmoothStep(snowLine - 260.0, snowLine + 260.0, t));

        // 极地冰盖：与高度场同一掩码（冰盖已抬到海平面以上，归为陆地雪面）。
        double polarSnow = PolarIceMask(direction, settings.Seed);
        color = Lerp3(color, snow, polarSnow * 0.95);

        return Pack(Jitter(color, speckle * 0.02));
    }

    /// <summary>
    /// 卫星配色：暗月海到亮高地，坑缘提亮。
    ///
    /// 不能复用类地的分带——那会按"海拔"配出绿草与沙滩，
    /// 一颗没有大气、没有水的卫星长出草地，比没贴图更出戏。
    /// 坑缘用与高度场**同一参数**的 ridged 噪声，亮边才会落在真实坑沿上。
    /// </summary>
    private static (byte R, byte G, byte B) MoonColor(Double3 direction, double raw, TerrainSettings settings)
    {
        var mare = new Double3(0.19, 0.19, 0.21);      // 月海：暗灰
        var highland = new Double3(0.60, 0.58, 0.54);  // 高地：亮灰褐

        Double3 color = Lerp3(mare, highland, SmoothStep(0.42, 0.68, raw));

        // 坑缘：与 MoonHeight 的 craterFine 同种子、同频率。
        double rim = SphericalNoise.Ridged(direction * 30.0, octaves: 3, lacunarity: 2.1, gain: 0.5, settings.Seed + 23);
        color = Lerp3(color, new Double3(0.74, 0.73, 0.70), Math.Clamp(rim, 0.0, 1.0) * 0.28);

        // 极地略亮（反照率高），不做冰盖——卫星上没有冰。
        double polar = SmoothStep(0.90, 0.99, Math.Abs(direction.Y));
        color = Lerp3(color, new Double3(0.70, 0.70, 0.72), polar * 0.45);

        double speckle = SphericalNoise.Fbm(direction * 47.0, octaves: 3, lacunarity: 2.0, gain: 0.5, settings.Seed + 303);

        return Pack(Jitter(color, speckle * 0.015));
    }

    /// <summary>
    /// 恒星配色：米粒组织 + 黑子。
    ///
    /// 颜色直接写成 UNORM 显示值（交换链不做 sRGB 转换），所以 1.0 已经是纯白，
    /// 不能再按线性光强去乘——那会把整颗恒星的暖色洗掉。
    /// </summary>
    private static (byte R, byte G, byte B) StarColor(Double3 direction, double raw, TerrainSettings settings)
    {
        double granulation = SphericalNoise.Fbm(direction * 40.0, octaves: 3, lacunarity: 2.2, gain: 0.5, settings.Seed + 5);
        double spots = SphericalNoise.Fbm(direction * 3.0, octaves: 3, lacunarity: 2.0, gain: 0.5, settings.Seed + 9);

        var warm = new Double3(1.00, 0.62, 0.22);   // 光球底色
        var hot = new Double3(1.00, 0.88, 0.58);    // 米粒亮部
        var spot = new Double3(0.52, 0.18, 0.05);   // 黑子

        Double3 color = Lerp3(warm, hot, Math.Clamp(0.45 + granulation * 0.85, 0.0, 1.0));

        // 黑子要稀疏：SmoothStep 的起点高于噪声的常见取值，只在少数区域出现。
        color = Lerp3(color, spot, SmoothStep(0.30, 0.50, spots) * 0.85);

        return Pack(Jitter(color, granulation * 0.02));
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

/// <summary>
/// 三颗天体的地表参数。
///
/// 为什么集中在这里而不是散在 Viewer 里：地图视图、近地面地形、碰撞三处
/// 必须用**同一份**参数，否则渲染出的山和碰撞用的山不是同一座
/// （这类偏差极难查：船看着在坡上，实际悬空）。
/// </summary>
public static class TerrainPresets
{
    /// <summary>按天体 Id 取预设。未知天体按类地处理。</summary>
    public static TerrainSettings For(string bodyId, double radius) => bodyId switch
    {
        // 卫星：无海、起伏小、分辨率减半（同样的像素在更小的球上更密）。
        "tunar" => new TerrainSettings(
            bodyId, radius, Seed: 20261209,
            Width: 2048, Height: 1024,
            SeaLevel: 0.0, MaxElevation: 5_000.0, SeaDepth: 0.0,
            Style: TerrainStyle.Moon),

        // 恒星：没有固体表面，起伏取 0；保留色彩纹理（米粒组织/黑子）。
        "tolar" => new TerrainSettings(
            bodyId, radius, Seed: 20261207,
            Width: 2048, Height: 1024,
            SeaLevel: 0.0, MaxElevation: 0.0, SeaDepth: 0.0,
            Style: TerrainStyle.Star),

        _ => new TerrainSettings(bodyId, radius, Seed: 20261208),
    };
}
