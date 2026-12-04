using System;
using TSP.Core.Maneuvers;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;
using Xunit.Abstractions;

namespace TSP.Core.Tests;

/// <summary>
/// 有限推力点火到底会偏离脉冲解多少 —— 只看数字，不做断言。
///
/// 存在的理由：转移精度出问题时，"远点少了 23,000 km"这种结论无法反推原因。
/// 这里把三个变量拆开单独看：
///   1. 惯性保持 vs 顺行跟随（制导方式）
///   2. 姿态参与与否（推力是否沿船体轴）
/// 然后把"要多少 Δv 才能补回来"直接解出来，作为规划器修正量的实测依据。
/// </summary>
public class BurnLossDiagnostics
{
    private readonly ITestOutputHelper _output;

    public BurnLossDiagnostics(ITestOutputHelper output) => _output = output;

    private const double ParkingRadius = 6_571_000.0;
    private const double TestExhaustVelocity = 100_000.0 * 9.80665;
    private const double TunarInclination = 0.0895;

    private static Vessel MakeVessel(StarSystem system, CelestialBody tulth)
    {
        var orbit = new Orbit(
            new OrbitalElements(ParkingRadius, 0.0, TunarInclination, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        return new Vessel(
            "probe", "Probe", tulth, orbit,
            dryMass: 2_000.0, propellantMass: 1_500.0,
            thrust: 60_000.0, exhaustVelocity: TestExhaustVelocity);
    }

    /// <summary>按给定 Δv 与制导方式真的烧一次，返回点火后的轨道。</summary>
    private static (Orbit Orbit, Vessel Vessel) Burn(
        StarSystem system,
        CelestialBody tulth,
        TransferPlan plan,
        double deltaV,
        bool trackOrbitalFrame,
        double chunk = 5.0,
        bool attitude = false)
    {
        Vessel vessel = MakeVessel(system, tulth);
        vessel.BurnTracksOrbitalFrame = trackOrbitalFrame;
        vessel.AttitudePhysicsEnabled = attitude;

        ManeuverNode node = plan.ToManeuverNode(vessel.Orbit);
        node = new ManeuverNode(node.Time, deltaV, node.Normal, node.Radial);
        vessel.SetManeuverNode(node);

        if (attitude)
        {
            vessel.AlignThrustAxis(vessel.PendingBurnDirection());
            vessel.Sas = SasMode.TrackDirection;
            vessel.SasTargetDirection = vessel.PendingBurnDirection();
        }

        double clock = plan.DepartureTime - 600.0;
        vessel.SyncTo(system, clock);

        // 注意：不能写成 while (IsBurning) —— 第一次推进时还没点火，
        // IsBurning 是 false，循环体一次都不执行，于是"没烧"和"烧完了"看起来一样。
        for (int i = 0; i < 20_000 && vessel.BurnPhase != BurnPhase.Finished; i++)
        {
            clock += chunk;
            vessel.SyncTo(system, clock);
        }

        return (vessel.Orbit, vessel);
    }

    [Fact]
    public void 有限推力点火的远点偏差分解()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        CelestialBody tunar = system.Require("tunar");

        Vessel probe = MakeVessel(system, tulth);
        TransferPlan plan = TransferPlanner.Plan(probe.Orbit, tulth, tunar, 0.0)!.Value;

        double plannedApo = plan.TransferOrbit.ApoapsisRadius;

        // 点火时长：质量流恒定，用齐奥尔科夫斯基反解。
        double massFlow = 60_000.0 / TestExhaustVelocity;
        double burnDuration = 3_500.0 / massFlow * (1.0 - Math.Exp(-plan.DeltaV1 / TestExhaustVelocity));

        _output.WriteLine($"脉冲解：Δv={plan.DeltaV1:F2}  远点 {plannedApo / 1000.0:F0} km  " +
                          $"点火时长 {burnDuration:F0}s");

        // 顺行方向的平均余弦损失：整段点火里速度方向转过 nT 那么大的角。
        double n = Math.Sqrt(tulth.GravitationalParameter / Math.Pow(ParkingRadius, 3));
        double sweep = n * burnDuration;
        double eta = Math.Sin(sweep * 0.5) / (sweep * 0.5);
        _output.WriteLine($"速度方向在点火中转过 {sweep * 180.0 / Math.PI:F2}°，" +
                          $"理论平均余弦损失 {1.0 - eta:P3}（≈{plan.DeltaV1 * (1.0 - eta):F2} m/s）");

        Orbit frozen = Burn(system, tulth, plan, plan.DeltaV1, trackOrbitalFrame: false).Orbit;
        Orbit tracked = Burn(system, tulth, plan, plan.DeltaV1, trackOrbitalFrame: true).Orbit;

        _output.WriteLine($"惯性保持：远点 {frozen.ApoapsisRadius / 1000.0:F0} km  " +
                          $"偏差 {(frozen.ApoapsisRadius - plannedApo) / 1000.0:+0;-0} km");
        _output.WriteLine($"顺行跟随：远点 {tracked.ApoapsisRadius / 1000.0:F0} km  " +
                          $"偏差 {(tracked.ApoapsisRadius - plannedApo) / 1000.0:+0;-0} km");

        // 二分出差多少 Δv 才能把顺行跟随的结果补到脉冲解 —— 这就是规划器需要的修正量。
        double low = plan.DeltaV1;
        double high = plan.DeltaV1 * 1.01;
        for (int i = 0; i < 24; i++)
        {
            double mid = (low + high) * 0.5;
            if (Burn(system, tulth, plan, mid, trackOrbitalFrame: true).Orbit.ApoapsisRadius < plannedApo)
                low = mid;
            else
                high = mid;
        }

        double correction = (low + high) * 0.5 - plan.DeltaV1;
        _output.WriteLine($"补回脉冲解所需修正：Δv +{correction:F3} m/s（{(correction / plan.DeltaV1):P3}）");

        // 修正后再验一次：残差应当只剩二阶项
        Orbit fixedOrbit = Burn(system, tulth, plan, plan.DeltaV1 + correction, trackOrbitalFrame: true).Orbit;
        _output.WriteLine($"修正后远点：{fixedOrbit.ApoapsisRadius / 1000.0:F0} km  " +
                          $"残差 {(fixedOrbit.ApoapsisRadius - plannedApo) / 1000.0:+0;-0} km");

        // ── 钉住结论 ──
        // 1. 顺行跟随必须比惯性保持更省：这是它存在的全部理由。
        Assert.True(tracked.ApoapsisRadius > frozen.ApoapsisRadius,
            $"顺行跟随 {tracked.ApoapsisRadius:E5} 应当高于惯性保持 {frozen.ApoapsisRadius:E5}");

        // 2. 按实测修正量补过之后，必须真的回到脉冲解（0.5% 以内）。
        Assert.True(
            Math.Abs(fixedOrbit.ApoapsisRadius - plannedApo) / plannedApo < 0.005,
            $"修正后仍差 {(fixedOrbit.ApoapsisRadius - plannedApo) / 1000.0:F0} km");

        // 3. 规划器自带的补偿（BurnProfile）不能比实测修正差太多 —— 差太多就说明
        //    那个半经验的 sinc 模型漂了，该重新标定。
        TransferPlan compensated = TransferPlanner
            .Plan(probe.Orbit, tulth, tunar, 0.0, burn: probe.BurnProfile)!.Value;

        double relativeGap = Math.Abs(compensated.DeltaV1 - (plan.DeltaV1 + correction)) / plan.DeltaV1;
        _output.WriteLine($"规划器补偿 Δv={compensated.DeltaV1:F3}（实测需要 {plan.DeltaV1 + correction:F3}）");

        Assert.True(relativeGap < 0.001,
            $"规划器补偿与实测相差 {relativeGap:P2}");
    }

    [Fact]
    public void 同一发点火的结果与推进步长无关()
    {
        // 这条盯的是"姿态跟轨迹共用一个时钟"那个修复。
        //
        // 曾经姿态按真实帧时间积分、轨迹按游戏时间积分，于是同一发节点在
        // 一帧推进 0.5 秒和一帧推进 20 秒时会烧出不同轨道——时间加速居然能
        // 改变物理结果。修好之后两者必须一致。
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        CelestialBody tunar = system.Require("tunar");

        Vessel probe = MakeVessel(system, tulth);
        TransferPlan plan = TransferPlanner.Plan(
            probe.Orbit, tulth, tunar, 0.0, burn: probe.BurnProfile)!.Value;

        (Orbit fine, Vessel _) = Burn(system, tulth, plan, plan.DeltaV1,
            trackOrbitalFrame: true, chunk: 0.5, attitude: true);
        (Orbit coarse, Vessel _) = Burn(system, tulth, plan, plan.DeltaV1,
            trackOrbitalFrame: true, chunk: 20.0, attitude: true);

        double relative = Math.Abs(fine.ApoapsisRadius - coarse.ApoapsisRadius) / fine.ApoapsisRadius;
        _output.WriteLine($"细步 {fine.ApoapsisRadius / 1000.0:F1} km / " +
                          $"粗步 {coarse.ApoapsisRadius / 1000.0:F1} km  相对差 {relative:E2}");

        Assert.True(relative < 1e-4, $"推进步长改变了轨道：相对差 {relative:E2}");
    }
}
