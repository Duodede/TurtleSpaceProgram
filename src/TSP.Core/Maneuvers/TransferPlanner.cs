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

    /// <summary>
    /// 计划中的**到达近点半径**（相对目标天体中心，m）。
    ///
    /// 为什么规划器要指定它而不是直接对着天体中心打：
    /// 对着中心打的转移，本质上是"规划一次撞击"。真实航行不会这么做——
    /// 目标是掠过时留下一个可用的近点。而且对中心打的脱靶量一旦变小，
    /// 近点就会掉到地表以下，捕获点火无处可做。
    ///
    /// 改用"瞄准点"之后，脱靶量 = 瞄准点的偏离，近点则由撞击参数唯一确定：
    /// 偏 1,000 km 只让近点变 400 km，而不是让飞船撞上或者飞出去。
    /// </summary>
    public readonly double TargetPeriapsis;

    /// <summary>瞄准点偏离目标天体中心的距离（撞击参数 b，m）。</summary>
    public readonly double AimOffset;

    /// <summary>
    /// 转移远点要对准的位置（相对 Tulth 一类公共父天体的惯性系，m）。
    ///
    /// 它偏离目标天体中心一个 <see cref="AimOffset"/>，方向在轨道面内、
    /// 与到达时的相对速度垂直。飞船的转移远点就落在这里，然后"擦着"掠过目标。
    /// 界面画瞄准标记、测试判断远点对不对，都用这个向量，不要再去推几何。
    /// </summary>
    public readonly Double3 AimPoint;

    public TransferPlan(
        double departureTime,
        double arrivalTime,
        double deltaV1,
        double deltaV2,
        double missDistance,
        Orbit transferOrbit,
        double targetSphereOfInfluence,
        double planeMismatch = 0.0,
        double targetPeriapsis = 0.0,
        double aimOffset = 0.0,
        Double3 aimPoint = default)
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
        TargetPeriapsis = targetPeriapsis;
        AimOffset = aimOffset;
        AimPoint = aimPoint;
    }

    /// <summary>面外偏差是否已经大到需要先做倾角调整。</summary>
    public bool NeedsPlaneChange => PlaneMismatch > 0.01;   // 约 0.6°

    /// <summary>到达点是否落在目标 SOI 内（就能被捕获）。</summary>
    public bool IsIntercept => MissDistance < TargetSphereOfInfluence;

    public double TotalDeltaV => Math.Abs(DeltaV1) + Math.Abs(DeltaV2);

    public override string ToString() =>
        $"Transfer Δv={DeltaV1:F0}+{DeltaV2:F0} t={TransferTime / 86400.0:F2}d " +
        $"miss={MissDistance / 1000.0:F0}km periapsis={TargetPeriapsis / 1000.0:F0}km";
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
    private const int RadiusIterations = 5;

    /// <summary>默认的到达近点高度（距目标天体地表，m）。</summary>
    public const double DefaultArrivalAltitude = 1_000_000.0;

    /// <summary>
    /// 规划一次转移。返回 null 表示不可行（参考系不匹配、飞船不在椭圆轨道等）。
    /// </summary>
    /// <param name="vesselOrbit">飞船轨道，相对 <paramref name="body"/>。</param>
    /// <param name="body">飞船当前的中心天体。</param>
    /// <param name="target">目标天体，必须是 <paramref name="body"/> 的子天体。</param>
    /// <param name="fromTime">最早的出发时刻。</param>
    /// <param name="targetPeriapsis">
    /// 期望的到达近点半径（相对目标天体**中心**）。null 取
    /// <see cref="DefaultArrivalAltitude"/>。
    /// </param>
    /// <param name="burn">
    /// 发动机点火能力。给了就按有限推力做补偿（推荐）；不给则退化成纯脉冲解。
    /// </param>
    public static TransferPlan? Plan(
        Orbit vesselOrbit,
        CelestialBody body,
        CelestialBody target,
        double fromTime,
        double? targetPeriapsis = null,
        BurnProfile? burn = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(target);

        if (!ReferenceEquals(target.Parent, body)) return null;
        if (target.OrbitAroundParent is not { } targetOrbit) return null;
        if (!vesselOrbit.Elements.IsElliptic) return null;

        double mu = body.GravitationalParameter;
        double periapsis = targetPeriapsis ?? target.Radius + DefaultArrivalAltitude;

        // 近点不能在地表以下，也不能比 SOI 还大。
        periapsis = Math.Clamp(periapsis, target.Radius * 1.02, target.SphereOfInfluence * 0.9);

        // 扫描窗口：1.15 个飞船周期。飞船绕一圈 90 分钟，相对相位也在这一圈内转满，
        // 所以窗口一定落在这个区间里。
        double span = vesselOrbit.Period * 1.15;
        double step = span / PhaseSamples;

        TransferPlan? best = null;

        for (int i = 0; i <= PhaseSamples; i++)
            Consider(vesselOrbit, targetOrbit, target, mu, fromTime + i * step, periapsis, burn, ref best);

        if (best is null) return null;

        // 在最优解附近细化，把"最小脱靶"从分钟级压到秒级
        double center = best.Value.DepartureTime;
        double fineStep = 2.0 * step / RefineSamples;
        for (int i = 0; i <= RefineSamples; i++)
            Consider(vesselOrbit, targetOrbit, target, mu, center - step + i * fineStep, periapsis, burn, ref best);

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
            planeMismatch,
            final.TargetPeriapsis,
            final.AimOffset,
            final.AimPoint);
    }

    /// <summary>
    /// 要让掠过时的近点为 <paramref name="periapsisRadius"/>，撞击参数该取多大。
    ///
    /// 双曲线关系 b = r_p · sqrt(1 + 2μ/(r_p·v∞²))。b 大于这个值就飞过去，小于就撞上。
    /// </summary>
    public static double ImpactParameter(double periapsisRadius, double vInfinity, double mu)
    {
        if (vInfinity <= 1e-9 || periapsisRadius <= 0.0) return 0.0;

        double ratio = 2.0 * mu / (periapsisRadius * vInfinity * vInfinity);
        return periapsisRadius * Math.Sqrt(1.0 + ratio);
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
        double targetPeriapsis,
        BurnProfile? burn,
        ref TransferPlan? best)
    {
        TransferPlan? candidate =
            Evaluate(vesselOrbit, targetOrbit, target, mu, departure, targetPeriapsis, burn);
        if (candidate is not { } plan) return;
        if (best is null || plan.MissDistance < best.Value.MissDistance) best = plan;
    }

    private static TransferPlan? Evaluate(
        Orbit vesselOrbit,
        Orbit targetOrbit,
        CelestialBody target,
        double mu,
        double departure,
        double targetPeriapsis,
        BurnProfile? burn)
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
        double dvIdeal = 0.0;

        // 瞄准点 = 目标位置 + 侧向偏置。侧向偏置让飞船"擦着过去"而不是撞上去，
        // 偏多少由撞击参数决定，而撞击参数要靠到达时的相对速度算，
        // 所以第一轮先打中心，拿到相对速度后再把偏置加进来。
        Double3 lateral = default;
        double aimOffset = 0.0;
        bool haveAim = false;

        for (int iteration = 0; iteration < RadiusIterations; iteration++)
        {
            OrbitState targetAt = targetOrbit.StateAt(iteration == 0 ? departure : arrivalGuess);

            Double3 aim = targetAt.Position;
            if (haveAim && aimOffset > 0.0) aim += lateral * aimOffset;

            double r2 = aim.Length;
            if (r2 <= r1) return null;

            double aTransfer = (r1 + r2) * 0.5;
            double vTransferAtR1 = Math.Sqrt(mu * (2.0 / r1 - 1.0 / aTransfer));
            dvIdeal = vTransferAtR1 - state.Velocity.Length;
            if (dvIdeal <= 1e-6) return null;

            Double3 direction = state.Velocity.Normalized;

            try
            {
                transfer = Orbit.FromStateVectors(
                    state.Position,
                    state.Velocity + direction * dvIdeal,
                    mu,
                    departure);
            }
            catch (Exception)
            {
                return null;
            }

            arrival = departure + TimeToApoapsis(transfer, departure);
            arrivalGuess = arrival;

            // 用本轮到达状态估计"擦过多近"：相对速度决定撞击参数，
            // 侧向方向取轨道面内与相对速度垂直的那一支。
            OrbitState atArrivalGuess = transfer.StateAt(arrival);
            Double3 relativeVelocity =
                atArrivalGuess.Velocity - targetOrbit.StateAt(arrival).Velocity;

            double vInfinity = relativeVelocity.Length;
            if (vInfinity > 1e-6)
            {
                Double3 normal = Double3.Cross(atArrivalGuess.Position, atArrivalGuess.Velocity).Normalized;
                Double3 perpendicular = Double3.Cross(normal, relativeVelocity);

                if (perpendicular.LengthSquared > 1e-18)
                {
                    lateral = perpendicular.Normalized;
                    aimOffset = ImpactParameter(targetPeriapsis, vInfinity, target.GravitationalParameter);
                    haveAim = true;
                }
            }
        }

        OrbitState atArrival = transfer.StateAt(arrival);
        OrbitState targetAtArrival2 = targetOrbit.StateAt(arrival);

        // 脱靶量对着**瞄准点**算，不是对着天体中心：对着中心算的话，
        // 一个完美的转移反而会显示"脱靶 0 km"，而那意味着撞毁。
        Double3 finalAim = targetAtArrival2.Position;
        if (haveAim && aimOffset > 0.0) finalAim += lateral * aimOffset;

        double miss = atArrival.Position.DistanceTo(finalAim);

        double vArrival = atArrival.Velocity.Length;
        double rArrival = atArrival.Position.Length;
        double dv2 = Math.Sqrt(mu / rArrival) - vArrival;

        // 有限推力补偿：实际要烧的 Δv 比脉冲解多一点，多出来的部分正好被
        // "点火期间速度方向在转"吃掉，于是**实到的轨道**与脉冲解重合。
        double orbitalRate = Math.Sqrt(mu / (r1 * r1 * r1));
        double dv1 = burn is { } profile ? profile.Compensate(dvIdeal, orbitalRate) : dvIdeal;

        return new TransferPlan(
            departure,
            arrival,
            dv1,
            dv2,
            miss,
            transfer,
            target.SphereOfInfluence,
            0.0,
            targetPeriapsis,
            aimOffset,
            finalAim);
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
