using System;
using TSP.Core.Maneuvers;
using TSP.Core.Orbital;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

public class TransferPlannerTests
{
    private static (StarSystem System, CelestialBody Tulth, CelestialBody Tunar) World()
    {
        StarSystem system = TolarSystem.Create();
        return (system, system.Require("tulth"), system.Require("tunar"));
    }

    // 低轨 = 当前天体半径 + 200 km。不能写死 6571 km：星球缩小后那不是低轨，
    // 而是 3600 km 高的中轨，算出来的 Δv 和“低轨转移”这个测试名对不上。
    private static Orbit ParkingOrbit(CelestialBody body) =>
        new(
            new OrbitalElements(
                body.Radius + TolarSystem.LowOrbitAltitude,
                0.0, 0.0, 0.0, 0.0, 0.0),
            body.GravitationalParameter);

    [Fact]
    public void 低轨到卫星的霍曼转移Δv与解析值一致()
    {
        (_, CelestialBody tulth, CelestialBody tunar) = World();
        Orbit orbit = ParkingOrbit(tulth);

        TransferPlan? plan = TransferPlanner.Plan(orbit, tulth, tunar, 0.0);
        Assert.NotNull(plan);

        TransferPlan value = plan!.Value;

        // 解析值（新尺度）：r1 ≈ 3.114e6，r2 ≈ 1.758e8，μ ≈ 3.815e13
        //   Δv1 ≈ 1.41 km/s，Δv2 ≈ 0.38 km/s，转移仍约 5 天（长度缩放后周期不变）
        Assert.InRange(value.DeltaV1, 1_300.0, 1_500.0);
        Assert.InRange(Math.Abs(value.DeltaV2), 330.0, 430.0);
        Assert.InRange(value.TransferTime / 86_400.0, 4.0, 6.0);

        Assert.True(value.DepartureTime >= 0.0);
        Assert.True(value.ArrivalTime > value.DepartureTime);
    }

    [Fact]
    public void 转移轨道远点落在瞄准点半径上()
    {
        (_, CelestialBody tulth, CelestialBody tunar) = World();
        Orbit orbit = ParkingOrbit(tulth);

        TransferPlan plan = TransferPlanner.Plan(orbit, tulth, tunar, 0.0)!.Value;

        double targetRadius = tunar.OrbitAroundParent!.Value
            .StateAt(plan.ArrivalTime).Position.Length;

        double aimRadius = plan.AimPoint.Length;
        double apoapsis = plan.TransferOrbit.ApoapsisRadius;

        Assert.True(Math.Abs(apoapsis - aimRadius) / aimRadius < 0.01,
            $"远点 {apoapsis:E5}，瞄准点半径 {aimRadius:E5}");

        // 瞄准点必须比天体中心**偏开一个撞击参数**：这才是"擦过去"而不是"撞上去"。
        // 只对着中心打的转移，脱靶量一旦变小，到达近点就掉到地表以下，捕获点火无处可做。
        double offset = Math.Abs(aimRadius - targetRadius);
        Assert.True(Math.Abs(offset - plan.AimOffset) < 0.01 * targetRadius,
            $"瞄准点偏离 {offset / 1000.0:F0}km，应为撞击参数 {plan.AimOffset / 1000.0:F0}km");

        Assert.True(plan.AimOffset > 0.0);
        Assert.True(plan.TargetPeriapsis > tunar.Radius,
            "目标近点必须在地表以上");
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
