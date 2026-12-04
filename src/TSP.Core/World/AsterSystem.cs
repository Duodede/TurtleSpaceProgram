using System;
using TSP.Core.Orbital;

namespace TSP.Core.World;

/// <summary>
/// 虚构星系 Aster 的演示数据。
///
/// 名字取自龟的主题：Aster（星）、Chelonia（龟鳖目，母星）、Testudo（陆龟属，卫星）。
/// 数值借用地球—月球—太阳的真实量级，方便用手算结果校验；
/// 等玩法成型后再换成完全虚构的参数。
/// </summary>
public static class AsterSystem
{
    /// <summary>恒星 Aster 的引力参数。</summary>
    public const double AsterMu = 1.32712440018e20;

    /// <summary>母星 Chelonia。</summary>
    public const double CheloniaMu = 3.986004418e14;

    /// <summary>卫星 Testudo。</summary>
    public const double TestudoMu = 4.9028e12;

    public const double Days = 86_400.0;

    public static StarSystem Create()
    {
        const double asterRadius = 6.957e8;
        const double cheloniaRadius = 6.371e6;
        const double testudoRadius = 1.7374e6;

        var aster = new CelestialBody(
            id: "aster",
            displayName: "Aster",
            radius: asterRadius,
            gravitationalParameter: AsterMu,
            sphereOfInfluence: double.PositiveInfinity,
            rotationPeriod: 27.0 * Days);

        double cheloniaSemiMajor = 1.496e11;
        double cheloniaSoi = CelestialBody.ComputeSphereOfInfluence(cheloniaSemiMajor, CheloniaMu, AsterMu);

        var chelonia = new CelestialBody(
            id: "chelonia",
            displayName: "Chelonia",
            radius: cheloniaRadius,
            gravitationalParameter: CheloniaMu,
            sphereOfInfluence: cheloniaSoi,
            parent: aster,
            orbitAroundParent: new Orbit(
                new OrbitalElements(
                    semiMajorAxis: cheloniaSemiMajor,
                    eccentricity: 0.0167,
                    inclination: 0.0,
                    ascendingNode: 0.0,
                    argumentOfPeriapsis: 1.796,   // 近日点在 1 月初
                    meanAnomalyAtEpoch: 0.0),
                AsterMu,
                epoch: 0.0),
            rotationPeriod: 1.0 * Days);

        double testudoSemiMajor = 3.844e8;
        double testudoSoi = CelestialBody.ComputeSphereOfInfluence(testudoSemiMajor, TestudoMu, CheloniaMu);

        var testudo = new CelestialBody(
            id: "testudo",
            displayName: "Testudo",
            radius: testudoRadius,
            gravitationalParameter: TestudoMu,
            sphereOfInfluence: testudoSoi,
            parent: chelonia,
            orbitAroundParent: new Orbit(
                new OrbitalElements(
                    semiMajorAxis: testudoSemiMajor,
                    eccentricity: 0.0549,
                    inclination: 0.0895,
                    ascendingNode: 0.0,
                    argumentOfPeriapsis: 0.0,
                    meanAnomalyAtEpoch: 0.0),
                CheloniaMu,
                epoch: 0.0),
            rotationPeriod: 27.32 * Days);

        return new StarSystem(aster).Add(chelonia).Add(testudo);
    }

    /// <summary>
    /// 天体的推荐默认视角距离：约 8 倍半径。
    /// 太小会穿进球里，太大会让球缩成一个点。
    /// </summary>
    public static double DefaultViewDistance(CelestialBody body) => body.Radius * 8.0;
}
