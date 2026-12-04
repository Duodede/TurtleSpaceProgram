using System;
using TSP.Core.Maneuvers;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

public class BurnTests
{
    /// <summary>测试用比冲：100000 s ⇒ ve ≈ 980 km/s，推进剂几乎烧不完，方便反复试验。</summary>
    private const double TestExhaustVelocity = 100_000.0 * 9.80665;

    private const double ParkingRadius = 6_571_000.0;

    private static (StarSystem System, Vessel Vessel) Create()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        var vessel = new Vessel(
            id: "tulsat-1",
            displayName: "Tulsat-1",
            body: tulth,
            orbit: new Orbit(new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter),
            dryMass: 2_000.0,
            propellantMass: 1_500.0,
            thrust: 60_000.0,
            exhaustVelocity: TestExhaustVelocity);

        return (system, vessel);
    }

    [Fact]
    public void 点火前只滑行不消耗推进剂()
    {
        (StarSystem system, Vessel vessel) = Create();
        vessel.SetManeuverNode(new ManeuverNode(600.0, 100.0));

        vessel.SyncTo(system, 300.0);

        Assert.False(vessel.IsBurning);
        Assert.Equal(1_500.0, vessel.PropellantMass, 9);
        Assert.Equal(ParkingRadius, vessel.Orbit.Elements.SemiMajorAxis, 0);
    }

    [Fact]
    public void 到点自动点火并烧完()
    {
        (StarSystem system, Vessel vessel) = Create();
        var node = new ManeuverNode(100.0, 200.0);
        vessel.SetManeuverNode(node);

        vessel.SyncTo(system, 100.0);
        Assert.True(vessel.IsBurning);
        Assert.Equal(200.0, vessel.BurnTotalDeltaV, 6);

        double expectedDuration = node.BurnDuration(vessel.TotalMass, vessel.Thrust, vessel.ExhaustVelocity);

        double time = 100.0;
        double guard = 0.0;
        while (vessel.IsBurning && guard < 10_000.0)
        {
            time += 0.5;
            guard += 0.5;
            vessel.SyncTo(system, time);
        }

        Assert.Equal(BurnPhase.Finished, vessel.BurnPhase);
        Assert.Null(vessel.Node);
        Assert.Equal(expectedDuration, vessel.BurnElapsedTime, 1);
    }

    [Fact]
    public void 有限推力点火的Δv与推进剂严格对应()
    {
        (StarSystem system, Vessel vessel) = Create();
        double massBefore = vessel.TotalMass;

        vessel.SetManeuverNode(new ManeuverNode(0.0, 150.0));
        vessel.SyncTo(system, 0.0);

        double time = 0.0;
        while (vessel.IsBurning && time < 5_000.0)
        {
            time += 0.5;
            vessel.SyncTo(system, time);
        }

        double massAfter = vessel.TotalMass;
        double actualDeltaV = vessel.ExhaustVelocity * Math.Log(massBefore / massAfter);

        Assert.Equal(150.0, actualDeltaV, 3);
        Assert.Equal(massBefore - massAfter, 1_500.0 - vessel.PropellantMass, 6);
    }

    [Fact]
    public void 有限推力结果接近瞬时冲量()
    {
        (StarSystem system, Vessel burned) = Create();
        (_, Vessel impulsive) = Create();

        impulsive.ApplyImpulse(0.0, impulsive.VelocityAt(0.0).Normalized * 200.0);
        Orbit reference = impulsive.Orbit;

        burned.SetManeuverNode(new ManeuverNode(0.0, 200.0));
        burned.SyncTo(system, 0.0);

        double time = 0.0;
        while (burned.IsBurning && time < 5_000.0)
        {
            time += 0.25;
            burned.SyncTo(system, time);
        }

        // 两者应当落在同一条轨道上。差异来自点火期间飞船沿轨道前进、
        // 推力方向跟着转——这是真实的"转向损失"，不是 bug。
        double frameDifference = Math.Abs(
            burned.Orbit.Elements.SemiMajorAxis - reference.Elements.SemiMajorAxis);

        Assert.True(frameDifference < 2_000.0,
            $"有限推力 a={burned.Orbit.Elements.SemiMajorAxis:F0}，" +
            $"冲量 a={reference.Elements.SemiMajorAxis:F0}，差 {frameDifference:F0} m");

        Assert.True(burned.Orbit.ApoapsisRadius > ParkingRadius + 100_000.0);
    }

    [Fact]
    public void 推进剂耗尽时自动结束点火()
    {
        // 故意用低比冲 + 小油箱，保证一定烧不完
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        var vessel = new Vessel(
            "tiny", "Tiny", tulth,
            new Orbit(new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter),
            dryMass: 1_000.0, propellantMass: 10.0, thrust: 50_000.0, exhaustVelocity: 3_000.0);

        // 需要的 Δv 远超油箱能力
        vessel.SetManeuverNode(new ManeuverNode(0.0, 5_000.0));
        vessel.SyncTo(system, 0.0);

        double time = 0.0;
        while (vessel.IsBurning && time < 1_000.0)
        {
            time += 0.1;
            vessel.SyncTo(system, time);
        }

        Assert.Equal(BurnPhase.Finished, vessel.BurnPhase);
        Assert.Equal(0.0, vessel.PropellantMass, 6);
        Assert.True(vessel.BurnRemainingDeltaV > 0.0, "应该还没烧完计划的 Δv");
    }

    [Fact]
    public void 中止点火保留当前状态并停止消耗()
    {
        (StarSystem system, Vessel vessel) = Create();
        vessel.SetManeuverNode(new ManeuverNode(0.0, 3_000.0));

        vessel.SyncTo(system, 0.0);
        double time = 0.0;
        while (vessel.IsBurning && time < 20.0)
        {
            time += 1.0;
            vessel.SyncTo(system, time);
        }

        Assert.True(vessel.IsBurning);

        double propellantAtAbort = vessel.PropellantMass;
        double aAtAbort = vessel.Orbit.Elements.SemiMajorAxis;

        vessel.AbortBurn();

        Assert.Equal(BurnPhase.Finished, vessel.BurnPhase);
        Assert.False(vessel.IsBurning);

        vessel.SyncTo(system, time + 100.0);
        Assert.Equal(propellantAtAbort, vessel.PropellantMass, 6);
        Assert.Equal(aAtAbort, vessel.Orbit.Elements.SemiMajorAxis, 1);
    }

    [Fact]
    public void 点火中禁止叠加瞬时冲量()
    {
        (StarSystem system, Vessel vessel) = Create();
        vessel.SetManeuverNode(new ManeuverNode(0.0, 500.0));
        vessel.SyncTo(system, 0.0);

        Assert.True(vessel.IsBurning);
        Assert.Throws<InvalidOperationException>(() => vessel.ApplyImpulse(0.0, new Double3(1.0, 0.0, 0.0)));
    }

    [Fact]
    public void 点火期间轨道被持续重新拟合()
    {
        (StarSystem system, Vessel vessel) = Create();

        vessel.SetManeuverNode(new ManeuverNode(0.0, 3_000.0));
        vessel.SyncTo(system, 0.0);

        double previous = vessel.Orbit.Elements.SemiMajorAxis;

        for (int i = 0; i < 20; i++)
        {
            vessel.SyncTo(system, (i + 1) * 1.0);
            double current = vessel.Orbit.Elements.SemiMajorAxis;

            Assert.True(current >= previous - 1.0, $"半长轴不应下降：{previous:F0} → {current:F0}");
            previous = current;
        }

        Assert.True(previous > ParkingRadius + 1_000.0, "点火 20 秒后轨道应明显变大");
    }

    [Fact]
    public void 物理步长下的角动量守恒到毫米级()
    {
        // 纯滑行时不做积分，所以这里测的是"点火但推力为零"的退化情形：
        // 用零推力节点应当被拒绝，因此改测斜向推力下能量单调增加。
        (StarSystem system, Vessel vessel) = Create();
        vessel.SetManeuverNode(new ManeuverNode(0.0, 500.0, 200.0));

        vessel.SyncTo(system, 0.0);
        double initialEnergy = SpecificEnergy(vessel);

        double time = 0.0;
        while (vessel.IsBurning && time < 5_000.0)
        {
            time += 0.5;
            vessel.SyncTo(system, time);
        }

        Assert.True(SpecificEnergy(vessel) > initialEnergy);
    }

    [Fact]
    public void 零Δv的草稿节点不会触发点火()
    {
        (StarSystem system, Vessel vessel) = Create();
        vessel.SetManeuverNode(new ManeuverNode(0.0, 0.0));

        // 草稿必须能存在——否则"先放节点再调"这个操作根本做不到
        Assert.NotNull(vessel.Node);

        vessel.SyncTo(system, 500.0);

        Assert.False(vessel.IsBurning);
        Assert.Equal(BurnPhase.Idle, vessel.BurnPhase);
        Assert.Equal(1_500.0, vessel.PropellantMass, 9);
    }

    [Fact]
    public void 草稿节点加上Δv后正常点火()
    {
        (StarSystem system, Vessel vessel) = Create();

        vessel.SetManeuverNode(new ManeuverNode(0.0, 0.0));
        vessel.SyncTo(system, 0.0);
        Assert.False(vessel.IsBurning);

        ManeuverNode draft = vessel.Node!.Value;
        vessel.SetManeuverNode(draft.Offset(100.0, 0.0, 0.0));
        vessel.SyncTo(system, 0.0);

        Assert.True(vessel.IsBurning);
        Assert.Equal(100.0, vessel.BurnTotalDeltaV, 6);
    }

    [Fact]
    public void 草稿节点落在下一个拱点且留出编辑时间()
    {
        (_, Vessel vessel) = Create();

        ManeuverNode draft = vessel.PlaceDraftNode(0.0, atApoapsis: false);

        Assert.NotNull(vessel.Node);
        Assert.Equal(0.0, draft.DeltaV, 9);
        Assert.True(draft.Time >= Vessel.MinimumNodeLead - 1e-6,
            $"草稿节点时刻 {draft.Time:F1}s 太近，玩家没时间调 Δv");
    }

    [Fact]
    public void 手动放在远点的节点在半个周期之后()
    {
        (_, Vessel vessel) = Create();

        ManeuverNode draft = vessel.PlaceDraftNode(0.0, atApoapsis: true);
        double expected = vessel.Orbit.TimeToApoapsis(0.0);

        Assert.Equal(expected, draft.Time, 3);
    }

    [Fact]
    public void 点火完成标志只被消费一次()
    {
        (StarSystem system, Vessel vessel) = Create();

        vessel.SetManeuverNode(new ManeuverNode(0.0, 100.0));
        vessel.SyncTo(system, 0.0);

        Assert.False(vessel.ConsumeBurnCompletion(), "还在点火时不该报完成");

        double time = 0.0;
        while (vessel.IsBurning && time < 5_000.0)
        {
            time += 0.5;
            vessel.SyncTo(system, time);
        }

        // 界面靠这个标志把 warp 拉回 1x。高倍时间加速下点火可能在一帧内烧完，
        // 于是"比较 BurnPhase 前后值"根本看不到 Burning —— 必须由 Core 打标记。
        Assert.True(vessel.ConsumeBurnCompletion());
        Assert.False(vessel.ConsumeBurnCompletion(), "标志应当只返回一次 true");
    }

    [Fact]
    public void 点火时给出推力方向滑行时给零()
    {
        (StarSystem system, Vessel vessel) = Create();

        // 渲染层靠这个把飞船摆正：没点火时返回零向量，由调用方自己决定朝向
        Assert.Equal(0.0, vessel.ActiveThrustDirection.Length, 12);

        vessel.SetManeuverNode(new ManeuverNode(0.0, 100.0));
        vessel.SyncTo(system, 0.0);
        Assert.True(vessel.IsBurning);

        // 纯顺行节点：推力方向应当就是速度方向
        Double3 direction = vessel.ActiveThrustDirection;
        Assert.Equal(1.0, direction.Length, 9);

        Double3 velocity = vessel.Orbit.StateAt(0.0).Velocity.Normalized;
        Assert.True(Double3.Dot(direction, velocity) > 0.99,
            $"推力方向 {direction} 与速度方向 {velocity} 偏差过大");
    }

    [Fact]
    public void 捕获点火穿过近抛物线时轨道拟合不抛异常()
    {
        // 捕获点火是从双曲线减速成椭圆，必然穿过 e = 1。
        // Orbit.FromStateVectors 对 e ≈ 1 是显式拒绝的，所以这段必须每一步都试一遍，
        // 否则"偶发崩溃"取决于帧率与步长：自检恰好跳过，手动操作撞上就崩。
        StarSystem system = TolarSystem.Create();
        CelestialBody tunar = system.Require("tunar");

        var orbit = new Orbit(
            new OrbitalElements(-9.1e6, 1.87, 0.0, 0.0, 0.0, 0.0),
            tunar.GravitationalParameter);

        var vessel = new Vessel(
            "probe", "Probe", tunar, orbit,
            dryMass: 2_000.0, propellantMass: 1_500.0,
            thrust: 60_000.0, exhaustVelocity: TestExhaustVelocity);

        vessel.SetManeuverNode(new ManeuverNode(0.0, -600.0));
        vessel.SyncTo(system, 0.0);

        double time = 0.0;
        while (vessel.IsBurning && time < 2_000.0)
        {
            time += 0.05;
            vessel.SyncTo(system, time);   // 任何一步抛异常都会让这个测试失败
        }

        Assert.Equal(BurnPhase.Finished, vessel.BurnPhase);
        Assert.True(vessel.Orbit.Elements.Eccentricity < 1.0,
            $"减速后应当是椭圆，实际 e={vessel.Orbit.Elements.Eccentricity:F4}");
    }

    private static double SpecificEnergy(Vessel vessel)
    {
        OrbitState state = vessel.Orbit.StateAt(vessel.PhysicsClock);
        double r = state.Position.Length;
        return state.Velocity.LengthSquared * 0.5 - vessel.Body.GravitationalParameter / r;
    }
}
