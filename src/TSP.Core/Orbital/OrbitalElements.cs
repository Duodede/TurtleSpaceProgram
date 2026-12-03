using System;

namespace TSP.Core.Orbital;

/// <summary>
/// 经典轨道六根数（不含中心天体引力参数与历元，纯几何）。
///
/// 单位：长度 m，角度 rad。
/// 当前只支持椭圆轨道（0 ≤ e &lt; 1）。双曲线 / 抛物线轨道会在求解处显式抛
/// NotSupportedException，而不是静默给出错误结果——静默错误是航天模拟最难查的 bug。
/// </summary>
public readonly struct OrbitalElements
{
    /// <summary>半长轴 a（m）。e ≥ 1 时无意义。</summary>
    public readonly double SemiMajorAxis;

    /// <summary>偏心率 e。</summary>
    public readonly double Eccentricity;

    /// <summary>倾角 i（rad），[0, π]。</summary>
    public readonly double Inclination;

    /// <summary>升交点赤经 Ω（rad）。</summary>
    public readonly double AscendingNode;

    /// <summary>近点幅角 ω（rad）。</summary>
    public readonly double ArgumentOfPeriapsis;

    /// <summary>历元平近点角 M₀（rad）。</summary>
    public readonly double MeanAnomalyAtEpoch;

    public OrbitalElements(
        double semiMajorAxis,
        double eccentricity,
        double inclination,
        double ascendingNode,
        double argumentOfPeriapsis,
        double meanAnomalyAtEpoch)
    {
        SemiMajorAxis = semiMajorAxis;
        Eccentricity = eccentricity;
        Inclination = inclination;
        AscendingNode = ascendingNode;
        ArgumentOfPeriapsis = argumentOfPeriapsis;
        MeanAnomalyAtEpoch = meanAnomalyAtEpoch;
    }

    /// <summary>半通径 p = a(1 − e²)。</summary>
    public double SemiLatusRectum => SemiMajorAxis * (1.0 - Eccentricity * Eccentricity);

    /// <summary>近点半径。</summary>
    public double PeriapsisRadius => SemiMajorAxis * (1.0 - Eccentricity);

    /// <summary>远点半径。</summary>
    public double ApoapsisRadius => SemiMajorAxis * (1.0 + Eccentricity);

    public bool IsElliptic => Eccentricity >= 0.0 && Eccentricity < 1.0;

    public override string ToString() =>
        $"a={SemiMajorAxis:G9}m e={Eccentricity:G6} i={Inclination * 180.0 / Math.PI:F3}° " +
        $"Ω={AscendingNode * 180.0 / Math.PI:F3}° ω={ArgumentOfPeriapsis * 180.0 / Math.PI:F3}° " +
        $"M0={MeanAnomalyAtEpoch * 180.0 / Math.PI:F3}°";
}
