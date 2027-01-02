using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Terrain;

namespace TSP.Core.World;

/// <summary>
/// 航天中心（TSP Space Center）在世界里的场地布局：位置、朝向与各模块的摆位，全是纯数据。
///
/// 位置在 Tulth 体固连系里固定：<see cref="AnchorDirection"/> 就是 <c>scripts\play.cmd</c> 默认地面开局
/// 所在的沙漠台地（海拔 36.47 m、半径十几公里内完全平坦）。原点 = 默认出生点 = 0 号综合设施发射台的
/// 发射台中心（火箭默认站在发射台台面上）；+X 场地东向、+Y 场地北向、+Z 天顶（整套布局在视图层再绕天顶转
/// <see cref="SiteFrameYawRadians"/>，使场地 +Y 正对默认机位视线）。
///
/// 总平面：
///   - **火箭区（北侧，四排东西向）**：每套综合设施沿 +X 展开：前庭（西）→ VAB（中）→ 转运道 + 转运平台 →
///     发射台（东，即 <b>发射台在 VAB 东边</b>）。四排前庭中心 Y = 0 / 900 / 1800 / 2700，整套模块偏航 −90°
///     （本地 +Y 转到场地 +X），所以四座发射台在 X≈0、Y=0/900/1800/2700 自南向北排成一列，工位统一朝东。
///   - **中间带（Y ≈ −950 … −830）**：共用通讯站（comm）、任务控制中心（command，玻璃大堂/主立面朝北正对
///     发射台区）、宇航员训练中心（training）。
///   - **飞机区（南侧）**：两条 3200 m × 60 m 大型平行跑道（runway，沿 X 东西向，中心 Y = −1462 / −2450），
///     每条跑道北侧带平行滑行道、4 条联络道、两座并排停机坪，各自服务 2 座水平总装厂房；
///     4 座水平总装厂房（hab，南侧滑门正对停机坪/跑道）放在 X = ±700、Y = 跑道中心 + 382 m。
///   - **正交路网（roads）**：全部横平竖直——东西主干道（Y=−990）、西侧纵干道（X=−1560）+ 四条前庭直支路、
///     三条共用设施直车道、第一排厂房北门直支路、第二排厂房北侧勤务道（Y=−1990）+ 支路、绕两条跑道的矩形环路。
///
/// 视图层（<c>RenderExtract.AddSpaceCenter</c>）每帧按 <see cref="Modules"/> 把 glTF 模块摆到体固连位置上，
/// 并在相机靠近场地时接管太阳阴影；<c>Program</c> 在默认地面开局时把火箭直接放到本场地的发射台中心并抬高
/// <see cref="DefaultSpawnLiftMeters"/>（台面 10 m + 洞口罩栅 0.08 m）落在发射台栅格上。Blender 建模脚本
/// <c>tools/blender/space_center.py</c> 的布局常量必须与本表保持一致。
/// </summary>
public static class SpaceCenterSite
{
    /// <summary>场地所在天体。</summary>
    public const string BodyId = "tulth";

    /// <summary>默认地面起点在高度图上的位置（Tulth 体固连 uv，与 Program.FindSunlitLandingSpot 在 t = 0 的结果一致）。</summary>
    public const double AnchorU = 0.72210884;
    public const double AnchorV = 0.5;

    /// <summary>
    /// 默认地面起点（= 0 号发射台中心）的体固连单位方向（uv 反算，lat 0° / lon 79.9592°）。
    /// 与 <c>TolarSystem.Create()</c> 在 t = 0 的 "指向太阳" 方向求出并锁定一致。
    /// </summary>
    public static readonly Double3 AnchorDirection = new(0.1743496636009747, 0.0, 0.9846838044784869);

    /// <summary>
    /// 场地布局在视图层再绕天顶转的偏航角（弧度：把场地 (右, 前) 相对当地 (东, 北) 转 0.65 rad，= 默认 flightYaw），
    /// 让 "场地 +Y" 沿着 <c>play.cmd</c> 默认地面机位的视线方向。
    /// </summary>
    public const double SiteFrameYawRadians = 0.65;

    /// <summary>火箭区一套综合设施的摆位：前庭中心（场地局部坐标，m）+ 偏航角（度）。</summary>
    public readonly record struct ComplexPlacement(double X, double Y, double YawDegrees);

    /// <summary>火箭区四排综合设施在场地 Y 向的排距（m）：900 m，发射台外沿 ±201 m，排间净距约 500 m。</summary>
    public const double ComplexRowSpacing = 900.0;

    /// <summary>
    /// 四套火箭区综合设施（前庭中心 X / Y / 偏航角°）。全部 −90°：本地 +Y 指向场地 +X（东），
    /// 于是每套都是前庭（西）→ VAB → 转运道 → 发射台（东）。0 号综合设施的发射台中心正好在场地原点，
    /// 即默认出生点；四套按 <see cref="ComplexRowSpacing"/>（900 m）在 Y 向等距排成一列，排间净距约 500 m。
    /// 发射台中心 = (−1380 + 1380, Y) = (0, Y)。
    /// </summary>
    public static readonly IReadOnlyList<ComplexPlacement> Complexes =
    [
        new(-1380.0, 0.0, -90.0),
        new(-1380.0, ComplexRowSpacing, -90.0),
        new(-1380.0, ComplexRowSpacing * 2.0, -90.0),
        new(-1380.0, ComplexRowSpacing * 3.0, -90.0),
    ];

    public static int ComplexCount => Complexes.Count;

    // ── 火箭区模块相对前庭中心的本地偏移（m；本地 +X 右、+Y 朝发射台）；整套按 −90° 旋转到场地 ──
    public const double VabOffsetY = 136.5;          // VAB 中心
    public const double CrawlerwayOffsetY = 182.5;   // 转运道南端（VAB 北墙）
    public const double CrawlerwayLength = 817.5;    // 到发射台长缓坡坡脚（pad 本地 y = −380）
    public const double CrawlerOffsetY = 446.5;      // 转运平台停在转运道上
    public const double PadOffsetY = 1380.0;         // 发射台台心（= 0 号综合设施时正好落在场地 X = 0）

    public static readonly IReadOnlyList<(string Module, double X, double Y)> ComplexModules =
    [
        ("forecourt", 0.0, 0.0),
        ("vab", 0.0, VabOffsetY),
        ("crawlerway", 0.0, CrawlerwayOffsetY),
        ("crawler", 0.0, CrawlerOffsetY),
        ("pad", 0.0, PadOffsetY),
    ];

    // ── 飞机区：2 条大型跑道（3200 × 60 m，沿 X 东西向），每条跑道北侧停 2 座水平总装厂房 ──
    public const double RunwayLength = 3200.0;
    public const double RunwayWidth = 60.0;
    public const double Runway1Y = -1462.0;
    public const double Runway2Y = -2450.0;
    public const double HangarX = 700.0;
    public const double HangarOffsetFromRunwayY = 382.0;   // HAB 南墙在跑道中心 + 344（停机坪北缘）

    public static readonly IReadOnlyList<(string Module, double X, double Y)> AircraftModules =
    [
        ("hab", -HangarX, Runway1Y + HangarOffsetFromRunwayY),
        ("hab", HangarX, Runway1Y + HangarOffsetFromRunwayY),
        ("hab", -HangarX, Runway2Y + HangarOffsetFromRunwayY),
        ("hab", HangarX, Runway2Y + HangarOffsetFromRunwayY),
        ("runway", 0.0, Runway1Y),
        ("runway", 0.0, Runway2Y),
    ];

    // ── 共用设施（场地局部坐标）：中间带，任务控制中心在发射台列正南、入口/主立面朝北 ──
    public const double CommX = -800.0, CommY = -890.0;
    public const double CommandX = 250.0, CommandY = -900.0;
    public const double TrainingX = 1450.0, TrainingY = -900.0;

    // ── 道路网格（与 space_center.py 的 build_roads 对应） ──
    public const double BoulevardY = -990.0;
    public const double WestSpineX = -1560.0;
    public const double PerimeterX = 1720.0;
    public const double PerimeterSouthY = -2700.0;
    public const double Row2ServiceY = -1990.0;

    // ── 发射台台面 / 默认出生抬高 ──
    /// <summary>发射台台面（混凝土甲板）高出周围地面的高度（m）。</summary>
    public const double PadDeckHeight = 10.0;

    /// <summary>火箭站位处钢栅格（盖住 10 × 10 m 方洞的框 + 栅条）顶面高出甲板的高度（m）。</summary>
    public const double PadGrateHeight = 0.08;

    /// <summary>默认出生时火箭底部相对地形表面的抬高（= 甲板 10 m + 栅格 0.08 m），使它正好站在发射台栅格上。</summary>
    public const double DefaultSpawnLiftMeters = PadDeckHeight + PadGrateHeight;

    /// <summary>模块 glTF 的固定加载顺序（与 data/models/space-center/&lt;module&gt;.gltf 对应）。</summary>
    public static readonly IReadOnlyList<string> ModuleNames =
    [
        "forecourt", "vab", "crawlerway", "crawler", "pad", "hab", "runway", "roads", "comm", "command", "training",
    ];

    /// <summary>场地最大外沿半径（m）：用于视距剔除与验证。</summary>
    public const double Radius = 4800.0;

    /// <summary>一个模块摆位：模块名 + 场地局部坐标（m）+ 绕天顶的偏航角（度，0 = 模块 +Y 与场地 +Y 一致）。</summary>
    public readonly record struct SiteModule(string Module, double X, double Y, double YawDegrees);

    /// <summary>全部模块摆位（火箭区 4 × 5 + 飞机区 6 + 共用 4）。</summary>
    public static IReadOnlyList<SiteModule> Modules { get; } = BuildModules();

    /// <summary>
    /// 场地原点（默认出生点 = 0 号发射台中心）的体固连位置（相对天体中心，m）：锚点方向 ×（平均半径 + 该点海拔）。
    /// 默认落点在一片等高台地上，所以整个场地的地面高度都等于这一个值。
    /// </summary>
    public static Double3 OriginBodyPosition(TerrainSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        double elevation = surface.ElevationFromHeight(surface.RawHeightAt(AnchorDirection));
        return AnchorDirection * (surface.MeanRadius + elevation);
    }

    /// <summary>把某套设施的局部坐标（相对前庭中心，+X 右 / +Y 前）换算成场地局部坐标（m）。</summary>
    public static (double X, double Y) ToSite(in ComplexPlacement complex, double localX, double localY)
    {
        double rad = complex.YawDegrees * Math.PI / 180.0;
        double c = Math.Cos(rad);
        double s = Math.Sin(rad);
        return (complex.X + (localX * c) - (localY * s), complex.Y + (localX * s) + (localY * c));
    }

    /// <summary>某套综合设施发射台中心的场地局部坐标（便于验证 / 生成镜头）。</summary>
    public static (double X, double Y) PadCentre(int complexIndex)
    {
        ComplexPlacement complex = Complexes[complexIndex];
        return ToSite(complex, 0.0, PadOffsetY);
    }

    private static SiteModule[] BuildModules()
    {
        var list = new List<SiteModule>((Complexes.Count * ComplexModules.Count) + AircraftModules.Count + 4);
        foreach (ComplexPlacement complex in Complexes)
        {
            foreach ((string module, double lx, double ly) in ComplexModules)
            {
                (double x, double y) = ToSite(complex, lx, ly);
                list.Add(new SiteModule(module, x, y, complex.YawDegrees));
            }
        }

        foreach ((string module, double x, double y) in AircraftModules)
            list.Add(new SiteModule(module, x, y, 0.0));

        list.Add(new SiteModule("comm", CommX, CommY, 0.0));
        list.Add(new SiteModule("command", CommandX, CommandY, 0.0));
        list.Add(new SiteModule("training", TrainingX, TrainingY, 0.0));
        list.Add(new SiteModule("roads", 0.0, 0.0, 0.0));
        return list.ToArray();
    }
}
