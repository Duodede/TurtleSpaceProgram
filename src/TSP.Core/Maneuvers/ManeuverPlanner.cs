using System;
using TSP.Core.Orbital;

namespace TSP.Core.Maneuvers;

/// <summary>
/// 常用的"一键机动"规划。
///
/// 这些不是自动驾驶，只是把玩家每次都要手算的东西算好、变成一个可预览的节点。
/// KSP 玩家实际上也是这么做的：飞到近点、打开节点、把 Δv 拖到圆化速度。
/// </summary>
public static class ManeuverPlanner
{
    /// <summary>
    /// 在下一个近点做圆化（KSP 里最常见的"捕获点火"）。
    ///
    /// 如果飞船相对该天体是双曲线（刚进入 SOI 时必然如此），这一步就是把它
    /// 从"飞过去"变成"留下来"。Δv 为负表示逆行减速。
    /// 返回 null 表示没有可用的近点（双曲线已经过近点）。
    /// </summary>
    public static ManeuverNode? CircularizeAtPeriapsis(Orbit orbit, double fromTime)
    {
        double time = fromTime + orbit.TimeToPeriapsis(fromTime);
        if (!double.IsFinite(time)) return null;

        OrbitState state = orbit.StateAt(time);

        double radius = state.Position.Length;
        if (radius <= 0.0) return null;

        double circularSpeed = Math.Sqrt(orbit.GravitationalParameter / radius);
        double deltaV = circularSpeed - state.Velocity.Length;

        // 已经在圆轨道上，不需要做什么
        if (Math.Abs(deltaV) < 1e-6) return null;

        return new ManeuverNode(time, deltaV);
    }

    /// <summary>
    /// 在当前轨道上建立一个纯顺行节点，指定抬高远点到某个半径。
    /// 用于"手动调轨道"的场合，比让玩家自己试 Δv 快得多。
    /// </summary>
    public static ManeuverNode? RaiseApoapsisTo(Orbit orbit, double fromTime, double targetApoapsis)
    {
        if (!orbit.Elements.IsElliptic) return null;
        if (targetApoapsis <= orbit.PeriapsisRadius) return null;

        double mu = orbit.GravitationalParameter;
        double r1 = orbit.PeriapsisRadius;
        double aTarget = (r1 + targetApoapsis) * 0.5;

        double periapsisSpeed = Math.Sqrt(mu * (2.0 / r1 - 1.0 / orbit.Elements.SemiMajorAxis));
        double targetSpeed = Math.Sqrt(mu * (2.0 / r1 - 1.0 / aTarget));

        double time = fromTime + orbit.TimeToPeriapsis(fromTime);
        return new ManeuverNode(time, targetSpeed - periapsisSpeed);
    }

    /// <summary>把速度降到"刚好被捕获"（远点落在 SOI 内）所需的近点减速量。</summary>
    public static double CaptureDeltaVAtPeriapsis(Orbit orbit, double fromTime, double soiRadius)
    {
        double time = fromTime + orbit.TimeToPeriapsis(fromTime);
        OrbitState state = orbit.StateAt(time);
        double radius = state.Position.Length;

        // 目标远点取 SOI 的 80%，留一点余量，避免贴着边界反复进出
        double apoapsisTarget = Math.Max(radius * 1.01, soiRadius * 0.8);

        double mu = orbit.GravitationalParameter;
        double aTarget = (radius + apoapsisTarget) * 0.5;
        double targetSpeed = Math.Sqrt(mu * (2.0 / radius - 1.0 / aTarget));

        return targetSpeed - state.Velocity.Length;
    }
}
