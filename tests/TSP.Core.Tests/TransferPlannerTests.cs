using System;
using TSP.Core.Maneuvers;
using TSP.Core.Orbital;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

public class TransferPlannerTests
{
    private const double ParkingRadius = 6_571_000.0;   // 200 km 高度

    private static (StarSystem System, CelestialBody Tulth, CelestialBody Tunar) World()
    {
        StarSystem system = TolarSystem.Create();
        return (system, system.Require("tulth"), system.Require("tunar"));
    }

    private static Orbit ParkingOrbit(CelestialBody body) =>
        new(new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0), body.GravitationalParameter);

    [Fact]
    public void 低轨到卫星的霍曼转移Δv与解析值一致()
    {
        (_, CelestialBody tulth, CelestialBody tunar) = World();
        Orbit orbit = ParkingOrbit(tulth);

        TransferPlan? plan = TransferPlanner.Plan(orbit, tulth, tunar, 0.0);
        Assert.NotNull(plan);

        TransferPlan value = plan!.Value;

        // 解析值：r1 = 6.571e6，r2 = 3.844e8，μ = 3.986e14
        //   Δv1 = 3.13 km/s，Δv2 = 0.83 km/s，转移 ≈ 5 天
        Assert.InRange(value.DeltaV1, 2_900.0, 3_400.0);
        Assert.InRange(Math.Abs(value.DeltaV2), 700.0, 950.0);
        Assert.InRange(value.TransferTime / 86_400.0, 4.0, 6.0);

        Assert.True(value.DepartureTime >= 0.0);
        Assert.True(value.ArrivalTime > value.DepartureTime);
    }

    [Fact]
    public void 转移轨道远点落在目标轨道半径附近()
    {
        (_, CelestialBody tulth, CelestialBody tunar) = World();
        Orbit orbit = ParkingOrbit(tulth);

        TransferPlan plan = TransferPlanner.Plan(orbit, tulth, tunar, 0.0)!.Value;

        double targetRadius = tunar.OrbitAroundParent!.Value
            .StateAt(plan.ArrivalTime).Position.Length;

        double apoapsis = plan.TransferOrbit.ApoapsisRadius;
        double relative = Math.Abs(apoapsis - targetRadius) / targetRadius;

        Assert.True(relative < 0.01,
            $"远点 {apoapsis:E5}，目标半径 {targetRadius:E5}，相对差 {relative:E3}");
    }

    [Fact]
    public void 到达点落在目标SOI内()
    {
        (_, CelestialBody tulth, CelestialBody tunar) = World();
        Orbit orbit = ParkingOrbit(tulth);

        TransferPlan plan = TransferPlanner.Plan(orbit, tulth, tunar, 0.0)!.Value;

        Assert.True(plan.IsIntercept,
            $"脱靶 {plan.MissDistance / 1000.0:F0} km，SOI {plan.TargetSphereOfInfluence / 1000.0:F0} km");
    }

    [Fact]
    public void 出发时刻一定在查询时刻之后()
    {
        (_, CelestialBody tulth, CelestialBody tunar) = World();
        Orbit orbit = ParkingOrbit(tulth);

        const double queryTime = 123_456.0;
        TransferPlan plan = TransferPlanner.Plan(orbit, tulth, tunar, queryTime)!.Value;

        Assert.True(plan.DepartureTime >= queryTime - 1e-6,
            $"出发 {plan.DepartureTime:F1} 早于查询 {queryTime:F1}");

        // 飞船周期约 88 分钟，窗口应当很快出现
        Assert.True(plan.DepartureTime - queryTime < orbit.Period * 1.2,
            $"窗口等待 {plan.DepartureTime - queryTime:F0} s");
    }

    [Fact]
    public void 节点转换后Δv落在顺行方向()
    {
        (_, CelestialBody tulth, CelestialBody tunar) = World();
        Orbit orbit = ParkingOrbit(tulth);

        TransferPlan plan = TransferPlanner.Plan(orbit, tulth, tunar, 0.0)!.Value;
        ManeuverNode node = plan.ToManeuverNode(orbit);

        Assert.Equal(plan.DepartureTime, node.Time, 6);
        Assert.True(node.Prograde > 0.0, "霍曼转移必须顺行加速");
        Assert.True(Math.Abs(node.Normal) < 1e-3, $"法向不应有分量：{node.Normal:E3}");
        Assert.True(Math.Abs(node.Radial) < 1e-3, $"径向不应有分量：{node.Radial:E3}");
        Assert.Equal(plan.DeltaV1, node.Prograde, 3);
    }

    [Fact]
    public void 参考系不匹配时返回空()
    {
        (StarSystem system, CelestialBody tulth, _) = World();
        Orbit orbit = ParkingOrbit(tulth);

        // Tunar 绕的是 Tulth，不是 Tolar，所以从"绕 Tolar 的轨道"出发无效
        TransferPlan? plan = TransferPlanner.Plan(orbit, system.Root, system.Require("tunar"), 0.0);
        Assert.Null(plan);
    }

    [Fact]
    public void 双曲线轨道不参与转移规划()
    {
        (_, CelestialBody tulth, CelestialBody tunar) = World();

        var hyperbolic = new Orbit(
            new OrbitalElements(-20_000_000.0, 1.5, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        Assert.Null(TransferPlanner.Plan(hyperbolic, tulth, tunar, 0.0));
    }
}
