using System;
using TSP.Core.Orbital;

namespace TSP.Core.World;

/// <summary>
/// 虚构星系 Tolar 的演示数据。
///
/// 名字取自龟的主题：Tolar（星）、Tulth（龟鳖目，母星）、Tunar（陆龟属，卫星）。
/// 数值借用地球—月球—太阳的真实量级，方便用手算结果校验；
/// 等玩法成型后再换成完全虚构的参数。
/// </summary>
public static class TolarSystem
{
    /// <summary>恒星 Tolar 的引力参数。</summary>
    public const double TolarMu = 1.32712440018e20;

    /// <summary>母星 Tulth。</summary>
    public const double TulthMu = 3.986004418e14;

    /// <summary>卫星 Tunar。</summary>
    public const double TunarMu = 4.9028e12;

    public const double Days = 86_400.0;

    public static StarSystem Create()
    {
        const double tolarRadius = 6.957e8;
        const double tulthRadius = 6.371e6;
        const double tunarRadius = 1.7374e6;

        var tolar = new CelestialBody(
            id: "tolar",
            displayName: "Tolar",
            radius: tolarRadius,
            gravitationalParameter: TolarMu,
            sphereOfInfluence: double.PositiveInfinity,
            rotationPeriod: 27.0 * Days);

        double tulthSemiMajor = 1.496e11;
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
            rotationPeriod: 1.0 * Days);

        double tunarSemiMajor = 3.844e8;
        double tunarSoi = CelestialBody.ComputeSphereOfInfluence(tunarSemiMajor, TunarMu, TulthMu);

        var tunar = new CelestialBody(
            id: "tunar",
            displayName: "Tunar",
            radius: tunarRadius,
            gravitationalParameter: TunarMu,
            sphereOfInfluence: tunarSoi,
            parent: tulth,
            orbitAroundParent: new Orbit(
                new OrbitalElements(
                    semiMajorAxis: tunarSemiMajor,
                    eccentricity: 0.0549,
                    inclination: 0.0895,
                    ascendingNode: 0.0,
                    argumentOfPeriapsis: 0.0,
                    meanAnomalyAtEpoch: 0.0),
                TulthMu,
                epoch: 0.0),
            rotationPeriod: 27.32 * Days);

        return new StarSystem(tolar).Add(tulth).Add(tunar);
    }

    /// <summary>
    /// 天体的推荐默认视角距离：约 8 倍半径。
    /// 太小会穿进球里，太大会让球缩成一个点。
    /// </summary>
    public static double DefaultViewDistance(CelestialBody body) => body.Radius * 8.0;
}
