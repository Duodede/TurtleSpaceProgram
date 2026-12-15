using System;
using System.IO;
using TSP.Core.Numerics;
using TSP.Core.Terrain;
using TSP.Core.World;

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
int width = 4096;
int height = 2048;
double seaLevel = 0.50;
double maxElevation = 15_000.0;
double seaDepth = 6_000.0;
TerrainStyle style = TerrainStyle.Terrestrial;
int previewSize = 640;

bool hasRadius = false, hasSeed = false, hasWidth = false, hasHeight = false;
bool hasSea = false, hasMax = false, hasDepth = false, hasStyle = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out": output = args[++i]; break;
        case "--id": bodyId = args[++i]; break;
        case "--radius": radius = double.Parse(args[++i]); hasRadius = true; break;
        case "--seed": seed = int.Parse(args[++i]); hasSeed = true; break;
        case "--width": width = int.Parse(args[++i]); hasWidth = true; break;
        case "--height": height = int.Parse(args[++i]); hasHeight = true; break;
        case "--sea": seaLevel = double.Parse(args[++i]); hasSea = true; break;
        case "--max-elevation": maxElevation = double.Parse(args[++i]); hasMax = true; break;
        case "--sea-depth": seaDepth = double.Parse(args[++i]); hasDepth = true; break;
        case "--style":
            style = Enum.Parse<TerrainStyle>(args[++i], ignoreCase: true);
            hasStyle = true;
            break;
        case "--preview": previewDirectory = args[++i]; break;
        case "--preview-size": previewSize = int.Parse(args[++i]); break;
        case "--detail": detailDirectory = args[++i]; break;
        default:
            Console.Error.WriteLine($"未知参数：{args[i]}");
            return 1;
    }
}

// 默认参数从**运行时同一份预设**取（TerrainPresets）。
// 早先工具里另有一套默认值（2048×1024、海平面 0.42……），与 Viewer 用的
// 4096×2048、0.50 不一致：用它生成的素材一到运行时就被判"指纹不符"重算，
// 白等几秒还以为是缓存坏了。
// 半径优先从天体表取：手填错一个数量级，整颗星的地形尺度就全错，
// 而画面上只表现为"山变小了"，很难发现。
if (!hasRadius)
{
    CelestialBody? known = TolarSystem.Create().All.FirstOrDefault(body => body.Id == bodyId);
    if (known is not null) radius = known.Radius;
}

TerrainSettings basis = TerrainPresets.For(bodyId, radius);

if (!hasRadius) radius = basis.Radius;
if (!hasSeed) seed = basis.Seed;
if (!hasWidth) width = basis.Width;
if (!hasHeight) height = basis.Height;
if (!hasSea) seaLevel = basis.SeaLevel;
if (!hasMax) maxElevation = basis.MaxElevation;
if (!hasDepth) seaDepth = basis.SeaDepth;
if (!hasStyle) style = basis.Style;

TerrainSettings settings = new(bodyId, radius, seed, width, height, seaLevel, maxElevation, seaDepth, style);

// 后续体检代码沿用这些名字，回填实际生效值。
radius = settings.Radius;
seed = settings.Seed;
width = settings.Width;
height = settings.Height;
seaLevel = settings.SeaLevel;

// 只生成细节贴图时提前返回：这些图与天体无关，一次生成四张就够。
if (detailDirectory is not null)
{
    return GenerateDetailTextures(detailDirectory);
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
// 生成逻辑已经搬进 Core（TerrainDetailAssets）——Viewer 启动时发现缺图会现生成，
// 这里只是提供一个显式重生成的入口（改了算法想强制刷新时用）。
// ─────────────────────────────────────────────────────────────

static int GenerateDetailTextures(string directory)
{
    TerrainDetailAssets.LoadOrCreate(directory, out _);

    Console.WriteLine($"细节贴图已写入 {directory}（grass / rock / sand / snow，{TerrainDetailAssets.TextureSize}×{TerrainDetailAssets.TextureSize}）");

    foreach (string name in TerrainDetailAssets.FileNames)
        Console.WriteLine($"  {name}");

    return 0;
}

enum PreviewMode
{
    Natural,
    AlbedoOnly,
    HeightOnly,
}


