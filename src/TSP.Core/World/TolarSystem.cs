using System;
using TSP.Core.Orbital;
using TSP.Core.Physics;

namespace TSP.Core.World;

/// <summary>
/// 虚构星系 Tolar 的演示数据。
///
/// 名字取自龟的主题：Tolar（星）、Tulth（龟鳖目，母星）、Tunar（陆龟属，卫星）。
///
/// <b>尺度是刻意缩小的，不是真实比例。</b>真实地球 200 km 低轨要 7.8 km/s，
/// 在这个游戏里飞起来像在打弹弓：一次变轨要几分钟、Δv 预算怎么都不够。
/// 把整套长度按 <see cref="Scale"/> 缩放、引力参数按 Scale³ 缩放后：
///   · 密度与表面重力趋势保持自洽（周期不变）；
///   · 200 km 低轨的环绕速度正好 3500 m/s——这是本项目的“手感基准”。
/// 缩放系数的解：v²(R₀k + h) = μ₀k³，取 v = 3500、h = 200 km 得 k ≈ 0.45742。
/// </summary>
public static class TolarSystem
{
    /// <summary>整套星系相对真实地球—月球—太阳的长度缩放系数。</summary>
    public const double Scale = 0.45742;

    /// <summary>母星低轨高度（m）。环绕速度基准就是在这个高度定义的。</summary>
    public const double LowOrbitAltitude = 200_000.0;

    /// <summary>低轨环绕速度基准（m/s）。改动 <see cref="Scale"/> 时必须让这条成立。</summary>
    public const double LowOrbitSpeed = 3_500.0;

    /// <summary>恒星 Tolar 的引力参数（按 Scale³ 缩放）。</summary>
    public static readonly double TolarMu = 1.32712440018e20 * Scale * Scale * Scale;

    /// <summary>母星 Tulth 的引力参数。由“200 km 低轨 = 3500 m/s”反解。</summary>
    public static readonly double TulthMu = 3.986004418e14 * Scale * Scale * Scale;

    /// <summary>卫星 Tunar 的引力参数（按 Scale³ 缩放）。</summary>
    public static readonly double TunarMu = 4.9028e12 * Scale * Scale * Scale;

    public const double Days = 86_400.0;

    public static StarSystem Create()
    {
        double tolarRadius = 6.957e8 * Scale;
        double tulthRadius = 6.371e6 * Scale;
        double tunarRadius = 1.7374e6 * Scale;

        // 自转：绕 +Y 自西向东（与公转、入轨同向）。
        //   Tolar：约 25.4 天（类太阳恒星赤道自转，慢到肉眼看不出转动）；
        //   Tulth：1 个太阳日（86400 s，赤道表面速度约 465 m/s，24 h 昼夜交替）；
        //   Tunar：潮汐锁定 —— 自转周期 = 绕 Tulth 的公转周期（永远同一面朝母星）。
        var tolar = new CelestialBody(
            id: "tolar",
            displayName: "Tolar",
            radius: tolarRadius,
            gravitationalParameter: TolarMu,
            sphereOfInfluence: double.PositiveInfinity,
            rotationPeriod: 25.4 * Days);

        double tulthSemiMajor = 1.496e11 * Scale;
        double tulthSoi = CelestialBody.ComputeSphereOfInfluence(tulthSemiMajor, TulthMu, TolarMu);

        var tulth = new CelestialBody(
            id: "tulth",
            displayName: "Tulth",
            radius: tulthRadius,
            gravitationalParameter: TulthMu,
            sphereOfInfluence: tulthSoi,
            parent: tolar,
            orbitAroundParent: new Orbit(
                new OrbitalElements(
                    semiMajorAxis: tulthSemiMajor,
                    eccentricity: 0.0167,
                    inclination: 0.0,
                    ascendingNode: 0.0,
                    argumentOfPeriapsis: 1.796,   // 近日点在 1 月初
                    meanAnomalyAtEpoch: 0.0),
                TolarMu,
                epoch: 0.0),
            rotationPeriod: 1.0 * Days,
            atmosphere: AtmosphereModel.EarthLike,
            clouds: CloudProfile.TulthLike(),
            aurora: AuroraProfile.TulthLike());

        double tunarSemiMajor = 3.844e8 * Scale;
        double tunarSoi = CelestialBody.ComputeSphereOfInfluence(tunarSemiMajor, TunarMu, TulthMu);

        Orbit tunarOrbit = new(
            new OrbitalElements(
                semiMajorAxis: tunarSemiMajor,
                eccentricity: 0.0549,
                inclination: 0.0895,
                ascendingNode: 0.0,
                argumentOfPeriapsis: 0.0,
                meanAnomalyAtEpoch: 0.0),
            TulthMu,
            epoch: 0.0);

        var tunar = new CelestialBody(
            id: "tunar",
            displayName: "Tunar",
            radius: tunarRadius,
            gravitationalParameter: TunarMu,
            sphereOfInfluence: tunarSoi,
            parent: tulth,
            orbitAroundParent: tunarOrbit,
            rotationPeriod: tunarOrbit.Period);

        return new StarSystem(tolar).Add(tulth).Add(tunar);
    }

    /// <summary>
    /// 天体的推荐默认视角距离：约 8 倍半径。
    /// 太小会穿进球里，太大会让球缩成一个点。
    /// </summary>
    public static double DefaultViewDistance(CelestialBody body) => body.Radius * 8.0;
}
