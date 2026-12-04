using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.World;

namespace TSP.Core.Maneuvers;

/// <summary>
/// 一次转移方案。由 <see cref="TransferPlanner"/> 算出，不改变任何状态。
/// </summary>
public readonly struct TransferPlan
{
    /// <summary>出发点火时刻（s）。</summary>
    public readonly double DepartureTime;

    /// <summary>到达时刻（s）。</summary>
    public readonly double ArrivalTime;

    /// <summary>出发点火 Δv（m/s，沿顺行）。</summary>
    public readonly double DeltaV1;

    /// <summary>到达圆化 Δv（m/s，符号表示加减速，负 = 需要减速）。</summary>
    public readonly double DeltaV2;

    /// <summary>滑行时长（s）。</summary>
    public readonly double TransferTime;

    /// <summary>到达点与目标天体的距离（m）。小于目标 SOI 半径就算能进。</summary>
    public readonly double MissDistance;

    /// <summary>出发后的转移轨道（相对公共父天体）。</summary>
    public readonly Orbit TransferOrbit;

    /// <summary>目标天体在到达时刻的 SOI 半径（m），用于判断能否被捕获。</summary>
    public readonly double TargetSphereOfInfluence;

    /// <summary>
    /// 飞船轨道面与目标轨道面的夹角（rad）。
    ///
    /// 规划器只做**面内**转移。如果两边不共面，单纯的面内霍曼会在到达时
    /// 偏出目标所在的平面 —— Tunar 倾角 5.1°，在 3.76e8 m 处就是 33,000 km，
    /// 差不多正好把 SOI 吃掉一半。真实任务里"发射进入目标轨道面"就是这个原因。
    /// </summary>
    public readonly double PlaneMismatch;

    public TransferPlan(
        double departureTime,
        double arrivalTime,
        double deltaV1,
        double deltaV2,
        double missDistance,
        Orbit transferOrbit,
        double targetSphereOfInfluence,
        double planeMismatch = 0.0)
    {
        DepartureTime = departureTime;
        ArrivalTime = arrivalTime;
        DeltaV1 = deltaV1;
        DeltaV2 = deltaV2;
        TransferTime = arrivalTime - departureTime;
        MissDistance = missDistance;
        TransferOrbit = transferOrbit;
        TargetSphereOfInfluence = targetSphereOfInfluence;
        PlaneMismatch = planeMismatch;
    }

    /// <summary>面外偏差是否已经大到需要先做倾角调整。</summary>
    public bool NeedsPlaneChange => PlaneMismatch > 0.01;   // 约 0.6°

    /// <summary>到达点是否落在目标 SOI 内（就能被捕获）。</summary>
    public bool IsIntercept => MissDistance < TargetSphereOfInfluence;

    public double TotalDeltaV => Math.Abs(DeltaV1) + Math.Abs(DeltaV2);

    public override string ToString() =>
        $"Transfer Δv={DeltaV1:F0}+{DeltaV2:F0} t={TransferTime / 86400.0:F2}d miss={MissDistance / 1000.0:F0}km";
}

/// <summary>
/// 霍曼转移规划器。
///
/// 约束：飞船与目标绕**同一个天体**运行（这里是 Tunar 绕 Tulth，飞船也在 Tulth 周围）。
/// 这正是 KSP 里"从低轨去卫星"的情形，也是本项目最常用的一次机动。
///
/// 算法分两步：
///   1. 出发时刻搜索 —— 转移窗口由相位决定，飞船绕一圈只要 90 分钟，
///      所以窗口每 90 分钟就有一次。扫描约 1.15 个飞船周期即可覆盖全部相位。
///   2. 每次候选都要解"要打到哪"—— 目标的轨道有偏心率（Tunar e = 0.055），
///      到达时它未必在平均半径上，所以用迭代把远点对准**到达时刻**的目标半径。
///
/// 不做的事：不打 Lambert 靶（那是"任意两点间"的问题，比霍曼贵一个数量级）。
/// 霍曼对圆轨道最优，对略偏心的目标也够用 —— 玩家要的是"能到"，不是"最省"。
/// </summary>
public static class TransferPlanner
{
    private const int PhaseSamples = 900;
    private const int RefineSamples = 220;
    private const int RadiusIterations = 4;

    /// <summary>
    /// 规划一次转移。返回 null 表示不可行（参考系不匹配、飞船不在椭圆轨道等）。
    /// </summary>
    /// <param name="vesselOrbit">飞船轨道，相对 <paramref name="body"/>。</param>
    /// <param name="body">飞船当前的中心天体。</param>
    /// <param name="target">目标天体，必须是 <paramref name="body"/> 的子天体。</param>
    /// <param name="fromTime">最早的出发时刻。</param>
    public static TransferPlan? Plan(Orbit vesselOrbit, CelestialBody body, CelestialBody target, double fromTime)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(target);

        if (!ReferenceEquals(target.Parent, body)) return null;
        if (target.OrbitAroundParent is not { } targetOrbit) return null;
        if (!vesselOrbit.Elements.IsElliptic) return null;

        double mu = body.GravitationalParameter;

        // 扫描窗口：1.15 个飞船周期。飞船绕一圈 90 分钟，相对相位也在这一圈内转满，
        // 所以窗口一定落在这个区间里。
        double span = vesselOrbit.Period * 1.15;
        double step = span / PhaseSamples;

        TransferPlan? best = null;

        for (int i = 0; i <= PhaseSamples; i++)
            Consider(vesselOrbit, targetOrbit, target, mu, fromTime + i * step, ref best);

        if (best is null) return null;

        // 在最优解附近细化，把"最小脱靶"从分钟级压到秒级
        double center = best.Value.DepartureTime;
        double fineStep = 2.0 * step / RefineSamples;
        for (int i = 0; i <= RefineSamples; i++)
            Consider(vesselOrbit, targetOrbit, target, mu, center - step + i * fineStep, ref best);

        if (best is null) return null;

        // 把面差补进去：Evaluate 在面内计算，不知道两个轨道面是不是同一个。
        double planeMismatch = PlaneAngle(vesselOrbit, targetOrbit, best.Value.DepartureTime);
        TransferPlan final = best.Value;
        return new TransferPlan(
            final.DepartureTime,
            final.ArrivalTime,
            final.DeltaV1,
            final.DeltaV2,
            final.MissDistance,
            final.TransferOrbit,
            final.TargetSphereOfInfluence,
            planeMismatch);
    }

    /// <summary>两条轨道的轨道面夹角（rad）。</summary>
    public static double PlaneAngle(Orbit a, Orbit b, double time)
    {
        OrbitState sa = a.StateAt(time);
        OrbitState sb = b.StateAt(time);

        Double3 ha = Double3.Cross(sa.Position, sa.Velocity).Normalized;
        Double3 hb = Double3.Cross(sb.Position, sb.Velocity).Normalized;

        double cosine = Math.Clamp(Double3.Dot(ha, hb), -1.0, 1.0);
        return Math.Acos(cosine);
    }

    private static void Consider(
        Orbit vesselOrbit,
        Orbit targetOrbit,
        CelestialBody target,
        double mu,
        double departure,
        ref TransferPlan? best)
    {
        TransferPlan? candidate = Evaluate(vesselOrbit, targetOrbit, target, mu, departure);
        if (candidate is not { } plan) return;
        if (best is null || plan.MissDistance < best.Value.MissDistance) best = plan;
    }

    private static TransferPlan? Evaluate(
        Orbit vesselOrbit,
        Orbit targetOrbit,
        CelestialBody target,
        double mu,
        double departure)
    {
        if (!double.IsFinite(departure)) return null;

        OrbitState state;
        try
        {
            state = vesselOrbit.StateAt(departure);
        }
        catch (Exception)
        {
            return null;
        }

        double r1 = state.Position.Length;
        if (r1 <= 0.0) return null;

        // 目标在到达时刻的半径：先猜"到达 = 出发 + 半周期"，再迭代修正。
        // Tunar 的 e = 0.055，半径在 3.63e8 ~ 4.06e8 之间，猜错会有 ±5% 的系统偏差，
        // 直接导致远点差几万公里 —— 那不是"打不准"，是"打错地方"。
        double arrivalGuess = departure;
        Orbit transfer = default;
        double arrival = departure;
        double dv1 = 0.0;

        for (int iteration = 0; iteration < RadiusIterations; iteration++)
        {
            double r2 = targetOrbit.StateAt(iteration == 0 ? departure : arrivalGuess).Position.Length;
            if (r2 <= r1) return null;

            double aTransfer = (r1 + r2) * 0.5;
            double vTransferAtR1 = Math.Sqrt(mu * (2.0 / r1 - 1.0 / aTransfer));
            dv1 = vTransferAtR1 - state.Velocity.Length;
            if (dv1 <= 1e-6) return null;

            Double3 direction = state.Velocity.Normalized;

            try
            {
                transfer = Orbit.FromStateVectors(
                    state.Position,
                    state.Velocity + direction * dv1,
                    mu,
                    departure);
            }
            catch (Exception)
            {
                return null;
            }

            arrival = departure + TimeToApoapsis(transfer, departure);
            arrivalGuess = arrival;
        }

        OrbitState atArrival = transfer.StateAt(arrival);
        OrbitState targetAtArrival = targetOrbit.StateAt(arrival);

        double miss = atArrival.Position.DistanceTo(targetAtArrival.Position);

        double vArrival = atArrival.Velocity.Length;
        double rArrival = atArrival.Position.Length;
        double dv2 = Math.Sqrt(mu / rArrival) - vArrival;

        return new TransferPlan(
            departure,
            arrival,
            dv1,
            dv2,
            miss,
            transfer,
            target.SphereOfInfluence);
    }

    /// <summary>从 time 时刻起，到转移轨道远点的时间（沿运动方向）。</summary>
    public static double TimeToApoapsis(Orbit orbit, double time) => orbit.TimeToApoapsis(time);

    /// <summary>
    /// 把转移方案转换成一个可直接执行的机动节点（沿顺行施加 Δv1）。
    /// </summary>
    public static ManeuverNode ToManeuverNode(this TransferPlan plan, Orbit vesselOrbit)
    {
        OrbitState state = vesselOrbit.StateAt(plan.DepartureTime);
        OrbitBasis basis = OrbitBasis.FromState(state.Position, state.Velocity);

        // 把世界方向的 Δv 投影回轨道基，得到三个分量。
        // 霍曼转移的理想方向是纯顺行，但飞船轨道若有偏心率，
        // 实际速度方向会与切向有夹角，投影能自动吃掉这个夹角。
        Double3 deltaV = state.Velocity.Normalized * plan.DeltaV1;

        return new ManeuverNode(
            plan.DepartureTime,
            Double3.Dot(deltaV, basis.Prograde),
            Double3.Dot(deltaV, basis.Normal),
            Double3.Dot(deltaV, basis.Radial));
    }
}
