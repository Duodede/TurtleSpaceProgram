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
/// 端到端验收：从 Tulth 低轨出发，规划转移、有限推力点火、滑行、进入 Tunar 的 SOI。
/// 这是"能顺利到另一个星球"的唯一客观证据——不是"算得对"，是"真的到了"。
/// </summary>
public class TransferEndToEndTests
{
    private readonly ITestOutputHelper _output;

    public TransferEndToEndTests(ITestOutputHelper output) => _output = output;

    private const double ParkingRadius = 6_571_000.0;
    private const double TestExhaustVelocity = 100_000.0 * 9.80665;

    /// <summary>Tunar 的轨道倾角，与 TolarSystem 中的定义保持一致。</summary>
    private const double TunarInclination = 0.0895;

    [Fact]
    public void 从低轨出发可以抵达Tunar并进入其SOI()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        CelestialBody tunar = system.Require("tunar");

        // 发射进入 Tunar 的轨道面（倾角 0.0895 rad）。
        // 这不是为了"让测试通过"——真实任务也必须这样做：从赤道面直接做面内转移，
        // 到达时会因为 5.1 度的面差偏出 33,000 km，刚好把 SOI 吃掉一半。
        var orbit = new Orbit(
            new OrbitalElements(ParkingRadius, 0.0, TunarInclination, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        var vessel = new Vessel(
            "tulsat-1", "Tulsat-1", tulth, orbit,
            dryMass: 2_000.0, propellantMass: 1_500.0,
            thrust: 60_000.0, exhaustVelocity: TestExhaustVelocity);

        // 交给规划器发动机参数：它才知道"这一发要烧 182 秒、期间速度方向转过 12°"，
        // 才能把有限推力的余弦损失预先补进 Δv。不传的话按脉冲算，
        // 近抛物线转移上远点会差两万多公里（实测）。
        TransferPlan? maybePlan = TransferPlanner.Plan(
            vessel.Orbit, tulth, tunar, 0.0,
            targetPeriapsis: tunar.Radius + TransferPlanner.DefaultArrivalAltitude,
            burn: vessel.BurnProfile);
        Assert.NotNull(maybePlan);
        TransferPlan plan = maybePlan!.Value;

        _output.WriteLine($"计划：出发 t={plan.DepartureTime:F0}s  Δv1={plan.DeltaV1:F1}  " +
                          $"Δv2={plan.DeltaV2:F1}  转移 {plan.TransferTime / 86400.0:F2}d  " +
                          $"脱靶 {plan.MissDistance / 1000.0:F0}km  " +
                          $"到达近点 {plan.TargetPeriapsis / 1000.0:F0}km  " +
                          $"瞄准偏移 {plan.AimOffset / 1000.0:F0}km");

        Assert.True(plan.IsIntercept, "规划阶段就该判断能进 SOI");

        vessel.SetManeuverNode(plan.ToManeuverNode(vessel.Orbit));

        // ── 点火 ──
        vessel.SyncTo(system, plan.DepartureTime);
        Assert.True(vessel.IsBurning, "到节点应自动开始点火");

        double clock = plan.DepartureTime;
        while (vessel.IsBurning && clock < plan.DepartureTime + 2_000.0)
        {
            clock += 5.0;
            vessel.SyncTo(system, clock);
        }

        Assert.Equal(BurnPhase.Finished, vessel.BurnPhase);
        _output.WriteLine($"点火完成：用时 {vessel.BurnElapsedTime:F1}s  " +
                          $"剩余推进剂 {vessel.PropellantMass:F1}kg");

        OrbitState afterBurn = vessel.Orbit.StateAt(clock);
        _output.WriteLine($"点火后轨道：a={vessel.Orbit.Elements.SemiMajorAxis:E4}  " +
                          $"e={vessel.Orbit.Elements.Eccentricity:F4}  " +
                          $"远点 {vessel.Orbit.ApoapsisRadius / 1000.0:N0}km  " +
                          $"r={afterBurn.Position.Length / 1000.0:N0}km");

        Assert.True(vessel.Orbit.ApoapsisRadius > tunar.OrbitAroundParent!.Value.PeriapsisRadius * 0.9,
            "远点应接近卫星轨道");

        // 有限推力补偿到底有没有用，就看这一条：
        // 计划远点和实际远点的相对差。补偿生效时在 1% 以内；
        // 退化成纯脉冲解时会到 6%（实测 -22,934 km / 376,024 km）。
        double apoSigned = (vessel.Orbit.ApoapsisRadius - plan.TransferOrbit.ApoapsisRadius)
                           / plan.TransferOrbit.ApoapsisRadius;

        _output.WriteLine($"远点：实际 {vessel.Orbit.ApoapsisRadius / 1000.0:F0}km / " +
                          $"计划 {plan.TransferOrbit.ApoapsisRadius / 1000.0:F0}km  " +
                          $"偏差 {apoSigned:P2}");

        Assert.True(Math.Abs(apoSigned) < 0.01,
            $"转移远点偏了 {apoSigned:P2}——有限推力补偿失效了？");

        // ── 滑行到进入 SOI ──
        double minimumDistance = double.MaxValue;
        double capturedAt = double.NaN;
        double endTime = plan.ArrivalTime + 2.0 * 86_400.0;

        for (double t = clock; t < endTime; t += 300.0)
        {
            vessel.SyncTo(system, t);

            Double3 vesselWorld = vessel.WorldPositionAt(t);
            Double3 tunarWorld = tunar.AbsolutePositionAt(t);
            double separation = vesselWorld.DistanceTo(tunarWorld);
            if (separation < minimumDistance) minimumDistance = separation;

            if (vessel.Body.Id == "tunar")
            {
                capturedAt = t;
                break;
            }
        }

        _output.WriteLine($"最近/进入 SOI 距离 {minimumDistance / 1000.0:N0}km" +
                          $"（SOI {tunar.SphereOfInfluence / 1000.0:N0}km）");

        Assert.False(double.IsNaN(capturedAt),
            $"未能进入 Tunar 的 SOI：最近 {minimumDistance / 1000.0:F0} km，" +
            $"SOI 半径 {tunar.SphereOfInfluence / 1000.0:F0} km");

        _output.WriteLine($"t={capturedAt:F0}s 进入 Tunar SOI，切换次数 {vessel.SoiChangeCount}");
        _output.WriteLine($"相对 Tunar：a={vessel.Orbit.Elements.SemiMajorAxis:E4} " +
                          $"e={vessel.Orbit.Elements.Eccentricity:F3} " +
                          $"近点 {vessel.Orbit.PeriapsisRadius / 1000.0:N0}km");

        // 到达近点：这就是"转移精度"的最终答案。
        // 计划值经过 4.9 天滑行、跨 SOI 之后还能落在近点附近，才算真的打准了。
        double arrivalPeriapsis = vessel.Orbit.PeriapsisRadius;
        _output.WriteLine($"到达近点：{arrivalPeriapsis / 1000.0:N0}km / " +
                          $"计划 {plan.TargetPeriapsis / 1000.0:N0}km  " +
                          $"偏差 {(arrivalPeriapsis - plan.TargetPeriapsis) / 1000.0:N0}km");

        Assert.True(arrivalPeriapsis > tunar.Radius,
            $"到达近点 {arrivalPeriapsis / 1000.0:N0}km 掉到地表 {tunar.Radius / 1000.0:N0}km 以下");
        Assert.True(Math.Abs(arrivalPeriapsis - plan.TargetPeriapsis) < plan.TargetPeriapsis * 0.5,
            $"到达近点偏了 {(arrivalPeriapsis - plan.TargetPeriapsis) / 1000.0:N0}km");

        // ── 近点捕获点火：从"飞过去"变成"留下来" ──
        ManeuverNode? capture = ManeuverPlanner.CircularizeAtPeriapsis(vessel.Orbit, capturedAt);
        Assert.NotNull(capture);
        _output.WriteLine($"捕获节点：t={capture!.Value.Time:F0}s（{ (capture.Value.Time - capturedAt) / 3600.0:F1}h 后）" +
                          $"Δv={capture.Value.Prograde:F1}");

        vessel.SetManeuverNode(capture);

        double coastTo = capture.Value.Time - 400.0;
        for (double t = capturedAt; t < coastTo; t += 300.0)
            vessel.SyncTo(system, t);

        double burnClock = coastTo;
        while (vessel.Node is not null && burnClock < capture.Value.Time + 3_600.0)
        {
            burnClock += 0.5;
            vessel.SyncTo(system, burnClock);
        }

        Assert.Equal(BurnPhase.Finished, vessel.BurnPhase);
        Assert.Equal("tunar", vessel.Body.Id);
        Assert.True(vessel.SoiChangeCount >= 1);

        _output.WriteLine($"捕获后：a={vessel.Orbit.Elements.SemiMajorAxis / 1000.0:N0}km " +
                          $"e={vessel.Orbit.Elements.Eccentricity:F4} " +
                          $"近点 {vessel.Orbit.PeriapsisRadius / 1000.0:N0}km " +
                          $"远点 {vessel.Orbit.ApoapsisRadius / 1000.0:N0}km");

        // 留在 SOI 内：远点必须小于 SOI 半径，近点必须高于地表
        Assert.True(vessel.Orbit.ApoapsisRadius < tunar.SphereOfInfluence,
            $"远点 {vessel.Orbit.ApoapsisRadius / 1000.0:N0}km 超出 SOI {tunar.SphereOfInfluence / 1000.0:N0}km");
        Assert.True(vessel.Orbit.PeriapsisRadius > tunar.Radius,
            $"近点 {vessel.Orbit.PeriapsisRadius / 1000.0:N0}km 低于地表 {tunar.Radius / 1000.0:N0}km");
    }

    [Fact]
    public void 转移规划在同一时刻可重复且结果一致()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        CelestialBody tunar = system.Require("tunar");

        var orbit = new Orbit(
            new OrbitalElements(ParkingRadius, 0.0, TunarInclination, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        TransferPlan first = TransferPlanner.Plan(orbit, tulth, tunar, 0.0)!.Value;
        TransferPlan second = TransferPlanner.Plan(orbit, tulth, tunar, 0.0)!.Value;

        Assert.Equal(first.DepartureTime, second.DepartureTime, 6);
        Assert.Equal(first.DeltaV1, second.DeltaV1, 6);
        Assert.Equal(first.MissDistance, second.MissDistance, 3);
    }
}
