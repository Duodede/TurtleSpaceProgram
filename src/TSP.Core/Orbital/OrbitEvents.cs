using System;
using TSP.Core.Numerics;

namespace TSP.Core.Orbital;

/// <summary>轨道上的关键点：近点、远点、升交点、降交点。</summary>
public enum OrbitEventKind
{
    Periapsis,
    Apoapsis,
    AscendingNode,
    DescendingNode,
}

/// <summary>一个轨道事件：种类、发生时刻、相对中心天体的位置与半径。</summary>
public readonly record struct OrbitEvent(OrbitEventKind Kind, double Time, Double3 Position, double Radius);

/// <summary>
/// 由轨道根数直接求拱点与交点位置/时刻。标记与信息面板共用这一套定义：
/// 近点 ν = 0、远点 ν = π；升交点 ν = −ω、降交点 ν = π − ω（参考平面是 XZ，法线 +Y）。
/// 椭圆给出 fromTime 之后（含）最近一次发生时刻；双曲线只有一次，可能早于 fromTime。
/// 远点对双曲线不存在；赤道轨道（i = 0）没有定义良好的升/降交点。
/// </summary>
public static class OrbitEvents
{
    private const double NodeInclinationEpsilon = 1e-6;

    public static bool TryGet(Orbit orbit, OrbitEventKind kind, double notBefore, out OrbitEvent result)
    {
        result = default;

        OrbitalElements elements = orbit.Elements;
        double e = elements.Eccentricity;
        double trueAnomaly;

        switch (kind)
        {
            case OrbitEventKind.Periapsis:
                trueAnomaly = 0.0;
                break;
            case OrbitEventKind.Apoapsis:
                if (!elements.IsElliptic) return false;
                trueAnomaly = Math.PI;
                break;
            case OrbitEventKind.AscendingNode:
            case OrbitEventKind.DescendingNode:
                if (Math.Abs(Math.Sin(elements.Inclination)) < NodeInclinationEpsilon) return false;
                trueAnomaly = kind == OrbitEventKind.AscendingNode
                    ? -elements.ArgumentOfPeriapsis
                    : Math.PI - elements.ArgumentOfPeriapsis;
                break;
            default:
                return false;
        }

        Double3 position = orbit.PositionAtTrueAnomaly(trueAnomaly);
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(position.Z))
            return false;

        double radius = position.Length;
        if (!(radius > 0.0) || !double.IsFinite(radius)) return false;

        double meanAnomaly;
        if (elements.IsElliptic)
        {
            double eccentricAnomaly = KeplerSolver.EccentricFromTrueAnomaly(trueAnomaly, e);
            meanAnomaly = eccentricAnomaly - e * Math.Sin(eccentricAnomaly);
        }
        else
        {
            double hyperbolicAnomaly = KeplerSolver.HyperbolicFromTrueAnomaly(trueAnomaly, e);
            meanAnomaly = e * Math.Sinh(hyperbolicAnomaly) - hyperbolicAnomaly;
        }

        double meanMotion = orbit.MeanMotion;
        double time = orbit.Epoch + (meanAnomaly - elements.MeanAnomalyAtEpoch) / meanMotion;

        if (elements.IsElliptic)
        {
            double period = orbit.Period;
            if (time < notBefore)
                time += Math.Ceiling((notBefore - time) / period) * period;
        }

        if (!double.IsFinite(time))
            return false;

        result = new OrbitEvent(kind, time, position, radius);
        return true;
    }
}
