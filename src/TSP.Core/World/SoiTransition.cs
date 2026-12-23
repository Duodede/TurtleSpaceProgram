using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;

namespace TSP.Core.World;

/// <summary>
/// SOI 边界上的轨道切换 —— patched conics 的核心一步。
///
/// 一个飞行器永远"只受一个天体主导"。当它跨过 SOI 边界时，
/// 参考系要从当前中心天体换成父天体（离开）或子天体（进入），
/// 位置和速度在世界坐标下必须连续，否则玩家会看到飞船瞬移。
/// 本类只做"几何与坐标"这一层，不涉及事件调度。
/// </summary>
public static class SoiTransition
{
    /// <summary>轨道是否完全落在给定 SOI 内（椭圆且远点小于 SOI）。</summary>
    public static bool IsContained(Orbit orbit, double soiRadius)
    {
        if (soiRadius <= 0.0) throw new ArgumentOutOfRangeException(nameof(soiRadius));

        // 双曲线必然逃逸，不算"contained"
        if (!orbit.Elements.IsElliptic) return false;
        return orbit.ApoapsisRadius < soiRadius;
    }

    /// <summary>
    /// 求从 fromTime 起第一次越过 SOI 边界的时刻。
    /// 返回 null 表示这条轨道永远不会离开（完全在内）。
    /// </summary>
    public static double? TimeToExit(Orbit orbit, double soiRadius, double fromTime)
    {
        if (soiRadius <= 0.0) throw new ArgumentOutOfRangeException(nameof(soiRadius));
        if (double.IsPositiveInfinity(soiRadius)) return null;

        OrbitState start = orbit.StateAt(fromTime);
        double tolerance = soiRadius * 1e-9;

        if (start.Radius > soiRadius + tolerance)
            return fromTime;   // 已经在外面了

        if (start.Radius >= soiRadius - tolerance &&
            Double3.Dot(start.Position, start.Velocity) >= 0.0)
        {
            // 恰好贴在边界上朝外走：此刻就是离开 SOI。
            // 朝内走（从 SOI 入界点切进新天体）时不能返回 fromTime——
            // 那会让刚进入 SOI 的轨迹下一段立刻又算出"离开"，预测链原地自环。
            return fromTime;
        }

        return orbit.Elements.IsElliptic
            ? EllipticTimeToExit(orbit, soiRadius, fromTime)
            : HyperbolicTimeToExit(orbit, soiRadius, fromTime);
    }

    private static double? EllipticTimeToExit(Orbit orbit, double soiRadius, double fromTime)
    {
        // 远点都没到 SOI，就不可能出去
        if (orbit.ApoapsisRadius < soiRadius) return null;

        OrbitalElements elements = orbit.Elements;
        double e = elements.Eccentricity;
        double a = elements.SemiMajorAxis;

        if (Math.Abs(e) < 1e-14)
        {
            // 圆轨道半径恒定；起点还在内侧就永远出不去。
            return null;
        }

        // r = a(1 − e cos E) = R ⇒ cos E = (1 − R/a) / e。
        // 解析求解出界偏近点角，再换回平近点角；二分/采样版本在近抛物线上还会漏检。
        double cosE = (1.0 - (soiRadius / a)) / e;
        if (cosE < -1.0) return null;      // SOI 比整个轨道还大
        double eccentricAtExit = Math.Acos(Math.Clamp(cosE, -1.0, 1.0));
        double meanAtExit = eccentricAtExit - e * Math.Sin(eccentricAtExit);

        const double TwoPi = Math.PI * 2.0;
        double meanNow = (elements.MeanAnomalyAtEpoch + (orbit.MeanMotion * (fromTime - orbit.Epoch))) % TwoPi;
        if (meanNow < 0.0) meanNow += TwoPi;

        // 轨道内部对应 M ∈ (2π − M_exit, 2π) ∪ [0, M_exit)；下一个出界点在 M_exit。
        double delta = meanAtExit - meanNow;
        if (delta <= 0.0) delta += TwoPi;

        return fromTime + (delta / orbit.MeanMotion);
    }

    private static double? HyperbolicTimeToExit(Orbit orbit, double soiRadius, double fromTime)
    {
        double e = orbit.Elements.Eccentricity;
        double a = orbit.Elements.SemiMajorAxis;   // < 0

        // r = a(1 − e·cosh H) = R  ⇒  cosh H = (1 − R/a) / e
        double coshH = (1.0 - soiRadius / a) / e;
        if (coshH < 1.0) return fromTime;          // 近点之外就已经超出 SOI

        double h = Math.Acosh(coshH);
        double meanAtExit = e * Math.Sinh(h) - h;

        // 当前的双曲平近点角（可为负，表示尚未过近点）
        double meanNow = orbit.Elements.MeanAnomalyAtEpoch + orbit.MeanMotion * (fromTime - orbit.Epoch);
        if (meanAtExit <= meanNow) return fromTime;

        return fromTime + (meanAtExit - meanNow) / orbit.MeanMotion;
    }

    /// <summary>
    /// 把"绕 body 的轨道"切换到"绕 body.Parent 的轨道"，在 switchTime 时刻。
    /// 世界坐标下的位置与速度保持连续。
    /// </summary>
    public static Orbit ToParentFrame(Orbit orbit, CelestialBody body, double switchTime)
    {
        ArgumentNullException.ThrowIfNull(body);

        if (body.Parent is not { } parent)
            throw new ArgumentException($"天体 {body.Id} 是根天体，没有父参考系。", nameof(body));

        OrbitState local = orbit.StateAt(switchTime);

        Double3 worldPosition = body.AbsolutePositionAt(switchTime) + local.Position;
        Double3 worldVelocity = body.AbsoluteVelocityAt(switchTime) + local.Velocity;

        Double3 parentPosition = parent.AbsolutePositionAt(switchTime);
        Double3 parentVelocity = parent.AbsoluteVelocityAt(switchTime);

        return Orbit.FromStateVectors(
            worldPosition - parentPosition,
            worldVelocity - parentVelocity,
            parent.GravitationalParameter,
            switchTime);
    }

    /// <summary>
    /// 把"绕 child.Parent 的轨道"切换到"绕 child 的轨道"，在 switchTime 时刻。
    /// 用于进入一个新的 SOI。
    /// </summary>
    public static Orbit ToChildFrame(Orbit orbit, CelestialBody child, double switchTime)
    {
        ArgumentNullException.ThrowIfNull(child);

        if (child.Parent is not { } parent)
            throw new ArgumentException($"天体 {child.Id} 是根天体，没有父参考系。", nameof(child));

        OrbitState local = orbit.StateAt(switchTime);   // 相对 parent

        Double3 worldPosition = parent.AbsolutePositionAt(switchTime) + local.Position;
        Double3 worldVelocity = parent.AbsoluteVelocityAt(switchTime) + local.Velocity;

        Double3 childPosition = child.AbsolutePositionAt(switchTime);
        Double3 childVelocity = child.AbsoluteVelocityAt(switchTime);

        return Orbit.FromStateVectors(
            worldPosition - childPosition,
            worldVelocity - childVelocity,
            child.GravitationalParameter,
            switchTime);
    }

    /// <summary>
    /// 给定飞行器在根坐标系下的绝对状态，判断它当前属于哪个天体（按 SOI 最小者）。
    /// </summary>
    public static CelestialBody DominantBody(StarSystem system, Double3 worldPosition, double time) =>
        system.DominantBodyAt(worldPosition, time);
}
