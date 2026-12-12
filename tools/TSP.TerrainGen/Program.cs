using System;
using System.IO;
using TSP.Core.Numerics;
using TSP.Core.Terrain;

// ─────────────────────────────────────────────────────────────
// TSP TerrainGen：地表素材生成与目检
//
// 仓库里不放 PNG（见 .gitignore），所以地形素材是"按种子现生成"的。
// 本程序做两件事：
//   1. 生成 height.png / color.png，写到 data/terrain/<body>/；
//   2. 可选地渲染几张**纯 CPU 的球面预览**——把等距圆柱贴图投到一个真球上。
//
// 第 2 件事是重点：等距圆柱图本身会骗人（两极被拉伸、海岸线在图上看着正常、
// 贴到球上却变形）。而 GPU 截图又受窗口、驱动、时序影响。
// 用 CPU 直接反投影，得到的画面跟"理论上的正确结果"一一对应，
// 出问题时能立刻分清是数据错还是渲染错。
//
// 用法：
//   dotnet run --project tools/TSP.TerrainGen -- --out data/terrain/tulth
//   dotnet run --project tools/TSP.TerrainGen -- --out data/terrain/tunar \
//       --radius 400000 --seed 777 --preview logs/shots/tunar
// ─────────────────────────────────────────────────────────────

string bodyId = "tulth";
string output = "data/terrain/tulth";
string? previewDirectory = null;
string? detailDirectory = null;
double radius = 6_371_000.0;
int seed = 20261208;
int width = 2048;
int height = 1024;
double seaLevel = 0.42;
double maxElevation = 18_000.0;
double seaDepth = 9_000.0;
int previewSize = 640;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out": output = args[++i]; break;
        case "--id": bodyId = args[++i]; break;
        case "--radius": radius = double.Parse(args[++i]); break;
        case "--seed": seed = int.Parse(args[++i]); break;
        case "--width": width = int.Parse(args[++i]); break;
        case "--height": height = int.Parse(args[++i]); break;
        case "--sea": seaLevel = double.Parse(args[++i]); break;
        case "--max-elevation": maxElevation = double.Parse(args[++i]); break;
        case "--sea-depth": seaDepth = double.Parse(args[++i]); break;
        case "--preview": previewDirectory = args[++i]; break;
        case "--preview-size": previewSize = int.Parse(args[++i]); break;
        case "--detail": detailDirectory = args[++i]; break;
        default:
            Console.Error.WriteLine($"未知参数：{args[i]}");
            return 1;
    }
}

var settings = new TerrainSettings(bodyId, radius, seed, width, height, seaLevel, maxElevation, seaDepth);

// 只生成细节贴图时提前返回：这些图与天体无关，一次生成四张就够。
if (detailDirectory is not null)
{
    GenerateDetailTextures(detailDirectory);
    return 0;
}

Console.WriteLine($"生成地表 {bodyId}: {width}×{height}  半径 {radius / 1000.0:N0} km  种子 {seed}");

var clock = System.Diagnostics.Stopwatch.StartNew();
TerrainSurface surface = TerrainAssets.Create(settings);
clock.Stop();

Console.WriteLine($"  生成耗时 {clock.ElapsedMilliseconds} ms");

Directory.CreateDirectory(output);
surface.HeightMap.Save(Path.Combine(output, TerrainAssets.HeightFileName));
surface.ColorMap!.Save(Path.Combine(output, TerrainAssets.ColorFileName));
Console.WriteLine($"  已写入 {Path.Combine(output, TerrainAssets.HeightFileName)}");
Console.WriteLine($"  已写入 {Path.Combine(output, TerrainAssets.ColorFileName)}");

// ── 数据体检：海陆占比、高度分布 ──
int seaPixels = 0;
int landPixels = 0;
double minRaw = 1.0;
double maxRaw = 0.0;

for (int y = 0; y < height; y++)
{
    for (int x = 0; x < width; x++)
    {
        double u = (x + 0.5) / width;
        double v = (y + 0.5) / height;
        double raw = surface.RawHeightAt(TerrainSurface.FromUv(u, v));

        if (raw < seaLevel) seaPixels++;
        else landPixels++;

        minRaw = Math.Min(minRaw, raw);
        maxRaw = Math.Max(maxRaw, raw);
    }
}

int total = seaPixels + landPixels;
Console.WriteLine($"  海洋 {seaPixels * 100.0 / total:F1}%  陆地 {landPixels * 100.0 / total:F1}%");
Console.WriteLine($"  高度图灰度范围 {minRaw:F3} .. {maxRaw:F3}（海平面 {seaLevel:F3}）");
Console.WriteLine($"  实际地形高度 {surface.ElevationFromHeight(minRaw):N0} .. {surface.ElevationFromHeight(maxRaw):N0} m");

// ── 球面预览 ──
if (previewDirectory is not null)
{
    Directory.CreateDirectory(previewDirectory);

    // 赤道视角：相机在 +Z 方向看过去，屏幕 +X 右、+Y 上。
    RenderSphere(surface, Path.Combine(previewDirectory, "preview-limb.png"),
        toward: Double3.UnitZ, up: Double3.UnitY, size: previewSize, mode: PreviewMode.Natural);

    // 纯颜色（不打光）：用来判断海岸线与分带对不对，光照会把色差吃掉。
    RenderSphere(surface, Path.Combine(previewDirectory, "preview-flat.png"),
        toward: Double3.UnitZ, up: Double3.UnitY, size: previewSize, mode: PreviewMode.AlbedoOnly);

    // 高度图灰度：直接看高度场本身的形状。
    RenderSphere(surface, Path.Combine(previewDirectory, "preview-height.png"),
        toward: Double3.UnitZ, up: Double3.UnitY, size: previewSize, mode: PreviewMode.HeightOnly);

    // 极地视角：等距圆柱最容易被拉伸坏的地方。
    RenderSphere(surface, Path.Combine(previewDirectory, "preview-pole.png"),
        toward: Double3.UnitY, up: new Double3(0.0, 0.0, -1.0), size: previewSize, mode: PreviewMode.Natural);

    Console.WriteLine($"  预览已写入 {previewDirectory}（limb / flat / height / pole）");
}

return 0;

// ─────────────────────────────────────────────────────────────
// 球面预览：正交投影，逐像素反投影到球面
//
// 这是"没有 GPU 也能看结果"的手段。它和渲染器的取色来源完全相同
// （同一个 TerrainSurface），所以两者不一致时，问题必然在渲染侧。
// ─────────────────────────────────────────────────────────────

static void RenderSphere(TerrainSurface surface, string path, Double3 toward, Double3 up, int size, PreviewMode mode)
{
    toward = toward.Normalized;
    Double3 right = Double3.Cross(up, toward).Normalized;
    Double3 cameraUp = Double3.Cross(toward, right).Normalized;

    // 光源：左上方偏前，与渲染器的定向光同向。
    Double3 light = (cameraUp * 0.45 + right * -0.55 + toward * 0.70).Normalized;

    var pixels = new byte[size * size * 4];

    for (int py = 0; py < size; py++)
    {
        for (int px = 0; px < size; px++)
        {
            float sx = (px + 0.5f) / size * 2f - 1f;
            float sy = 1f - (py + 0.5f) / size * 2f;

            int o = (py * size + px) * 4;
            double distanceSquared = sx * sx + sy * sy;

            if (distanceSquared > 1.0)
            {
                // 球外：星空底色。有几颗固定星点，方便判断朝向。
                byte star = (px * 7919 + py * 104729) % 997 == 0 ? (byte)190 : (byte)8;
                pixels[o] = star;
                pixels[o + 1] = star;
                pixels[o + 2] = star;
                pixels[o + 3] = 255;
                continue;
            }

            double z = Math.Sqrt(1.0 - distanceSquared);
            Double3 direction = (right * sx + cameraUp * sy + toward * z).Normalized;

            Float3 albedo = surface.ColorAt(direction);
            double elevation = surface.ElevationFromHeight(surface.RawHeightAt(direction));

            double r, g, b;

            switch (mode)
            {
                case PreviewMode.HeightOnly:
                {
                    double normalized = (elevation - (-surface.SeaDepth)) / (surface.MaxElevation + surface.SeaDepth);
                    normalized = Math.Clamp(normalized, 0.0, 1.0);
                    r = g = b = normalized;
                    break;
                }

                case PreviewMode.AlbedoOnly:
                {
                    r = albedo.X; g = albedo.Y; b = albedo.Z;
                    break;
                }

                default:
                {
                    Double3 normal = surface.NormalAt(direction);
                    double diffuse = Math.Max(Double3.Dot(normal, light), 0.0);

                    // 环境光 + 漫反射。环境光不能太低，否则背光面全黑看不出地形。
                    double shade = 0.18 + 0.85 * diffuse;

                    // 边缘压暗：正交投影下边缘的 cos 趋近 0，这一步让球看起来是球。
                    double rim = 1.0 - 0.35 * Math.Pow(1.0 - z, 3.0);

                    r = albedo.X * shade * rim;
                    g = albedo.Y * shade * rim;
                    b = albedo.Z * shade * rim;
                    break;
                }
            }

            pixels[o] = ToByte(r);
            pixels[o + 1] = ToByte(g);
            pixels[o + 2] = ToByte(b);
            pixels[o + 3] = 255;
        }
    }

    new PngImage(size, size, pixels).Save(path);
}

static byte ToByte(double value) => (byte)Math.Clamp(Math.Round(value * 255.0), 0, 255);

// ─────────────────────────────────────────────────────────────
// 细节贴图：近地面时替代"顶点色 + 程序噪声"的纹理层
//
// 为什么用灰度而不是彩色：地表的颜色分带（草/沙/岩/雪）由顶点色和高度决定，
// 贴图只负责"近距离时那种颗粒感"。灰度调制可以乘到任意底色上，
// 不会与调色板打架；换成彩色贴图后，同一张图铺在草地和雪地上都会显得脏。
//
// 为什么必须 tileable：贴图会在几米到几十米尺度上重复几万次。
// 只要有接缝，近地面就是一张规则网格。所有噪声都按**整数周期**取哈希，
// 频率逐层翻倍（8→16→32→64→128），每一层在 1.0 处都正好接上自己。
// ─────────────────────────────────────────────────────────────

static void GenerateDetailTextures(string directory)
{
    Directory.CreateDirectory(directory);

    const int size = 512;

    Write("detail-grass.png", DetailKind.Grass);
    Write("detail-rock.png", DetailKind.Rock);
    Write("detail-sand.png", DetailKind.Sand);
    Write("detail-snow.png", DetailKind.Snow);

    Console.WriteLine($"细节贴图已写入 {directory}（grass / rock / sand / snow，{size}×{size}）");

    void Write(string fileName, DetailKind kind)
    {
        string path = Path.Combine(directory, fileName);
        GenerateDetailTexture(path, kind, size);
        Console.WriteLine($"  {fileName}");
    }
}

static void GenerateDetailTexture(string path, DetailKind kind, int size)
{
    var pixels = new byte[size * size * 4];

    for (int y = 0; y < size; y++)
    {
        for (int x = 0; x < size; x++)
        {
            double u = (x + 0.5) / size;
            double v = (y + 0.5) / size;

            double value = kind switch
            {
                DetailKind.Grass => Grass(u, v),
                DetailKind.Rock => Rock(u, v),
                DetailKind.Sand => Sand(u, v),
                _ => Snow(u, v),
            };

            byte level = ToByte(value);
            int o = (y * size + x) * 4;

            pixels[o] = level;
            pixels[o + 1] = level;
            pixels[o + 2] = level;
            pixels[o + 3] = 255;
        }
    }

    new PngImage(size, size, pixels).Save(path);
}

// 草地：中频斑块 + 高频草簇。
// 不做"横向拉长"的条纹——那会变成全局拉丝（像木纹），
// 真实的草是无数簇细碎的叶片，方向随机。
static double Grass(double u, double v)
{
    double patch = Fbm2(u, v, baseFrequency: 8, octaves: 5, seed: 1101) - 0.5;
    double tufts = Fbm2(u, v, baseFrequency: 64, octaves: 3, seed: 2202) - 0.5;
    double stubble = Fbm2(u, v, baseFrequency: 128, octaves: 2, seed: 2203) - 0.5;

    return Math.Clamp(0.76 + patch * 0.50 + tufts * 0.34 + stubble * 0.14, 0.0, 1.0);
}

// 岩石：块面靠中低频，裂缝用"到 0.5 的距离"取脊线。
// 裂缝必须细（×14），否则会糊成一片云状斑块，看着像细胞而不是岩面。
static double Rock(double u, double v)
{
    double blocks = Fbm2(u, v, baseFrequency: 6, octaves: 5, seed: 3303);
    double vein = Math.Abs(Fbm2(u, v, baseFrequency: 12, octaves: 4, seed: 4404) - 0.5);
    double crack = 1.0 - Math.Clamp(vein * 14.0, 0.0, 1.0);
    double grain = Fbm2(u * 2.0, v * 2.0, baseFrequency: 64, octaves: 3, seed: 5505) - 0.5;

    return Math.Clamp(0.50 + (blocks - 0.5) * 0.80 - crack * 0.42 + grain * 0.14, 0.0, 1.0);
}

// 沙：高频细颗粒主导，对比很小——沙漠在低空看就是一片均匀的浅色。
static double Sand(double u, double v)
{
    double ripple = Fbm2(u * 2.0, v * 6.0, baseFrequency: 24, octaves: 3, seed: 6606) - 0.5;
    double grain = Fbm2(u, v, baseFrequency: 128, octaves: 2, seed: 7707) - 0.5;

    return Math.Clamp(0.86 + ripple * 0.22 + grain * 0.18, 0.0, 1.0);
}

// 雪：低频起伏加轻颗粒。对比要低，但不能是纯白——
// 纯白等于没有纹理，近地面会像一张没贴图的白纸。
static double Snow(double u, double v)
{
    double drift = Fbm2(u, v, baseFrequency: 6, octaves: 4, seed: 8808) - 0.5;
    double grain = Fbm2(u, v, baseFrequency: 96, octaves: 2, seed: 9909) - 0.5;

    return Math.Clamp(0.92 + drift * 0.16 + grain * 0.08, 0.0, 1.0);
}

/// <summary>多层周期值噪声，返回 0..1。每一层的周期都是整数且整除纹理尺寸。</summary>
static double Fbm2(double u, double v, int baseFrequency, int octaves, int seed)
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

static double PeriodicValueNoise(double x, double y, int period, int seed)
{
    int x0 = (int)Math.Floor(x);
    int y0 = (int)Math.Floor(y);

    double fx = x - x0;
    double fy = y - y0;

    // smoothstep 插值：线性插值会把网格线暴露成直角折痕。
    fx = fx * fx * (3.0 - 2.0 * fx);
    fy = fy * fy * (3.0 - 2.0 * fy);

    double n00 = Hash2(x0, y0, period, seed);
    double n10 = Hash2(x0 + 1, y0, period, seed);
    double n01 = Hash2(x0, y0 + 1, period, seed);
    double n11 = Hash2(x0 + 1, y0 + 1, period, seed);

    double top = n00 + (n10 - n00) * fx;
    double bottom = n01 + (n11 - n01) * fx;

    return top + (bottom - top) * fy;
}

/// <summary>整数哈希。先对周期取模，保证 u=1 与 u=0 采到同一个格点。</summary>
static double Hash2(int x, int y, int period, int seed)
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

enum PreviewMode
{
    Natural,
    AlbedoOnly,
    HeightOnly,
}


// 细节贴图的种类。放在文件末尾：顶级语句要求所有类型声明排在语句之后。
enum DetailKind
{
    Grass,
    Rock,
    Sand,
    Snow,
}
