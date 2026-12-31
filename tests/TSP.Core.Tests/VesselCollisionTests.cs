using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 船-船碰撞改用 Bepu 的**逐零件复合碰撞体**（与地面接触同一套 PartCompoundShape）后的测试：
/// 基础对撞、侧挂助推器侧撞、以及"只有零件碰撞箱、没有整船包络"的反例。
/// </summary>
public class VesselCollisionTests
{
    private static CraftPart Part(string id, int parent, PartAttachKind attach, double x, double y, double z) =>
        new(id, parent, attach, x, y, z);

    /// <summary>控制舱 + 主贮箱 + 发动机 + 四个径向侧挂贮箱（±X / ±Z），模拟复杂自制载具。</summary>
    private static VesselAssembly ComplexSideAssembly(string name)
    {
        var layout = new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackBottom, 0.0, -3.6, 0.0),
            Part("tsp-engine-3m", 1, PartAttachKind.StackBottom, 0.0, -7.8, 0.0),
            Part("tsp-nose-3m", 0, PartAttachKind.StackTop, 0.0, 2.4, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.Surface, 3.02, -3.6, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.Surface, -3.02, -3.6, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.Surface, 0.0, -3.6, 3.02),
            Part("tsp-tank-3m", 1, PartAttachKind.Surface, 0.0, -3.6, -3.02),
        };
        return VesselAssembly.FromLayout(name, layout);
    }

    private static (Vessel A, Vessel B, OrbitState State, CelestialBody Body) CreatePair(VesselAssembly assemblyA, VesselAssembly assemblyB)
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(new OrbitalElements(tulth.Radius + 200_000.0, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter);
        OrbitState state = orbit.StateAt(0.0);

        Vessel a = new("col-a", "Collision A", tulth, orbit, assemblyA, assemblyA.PropellantCapacity);
        a.AttitudePhysicsEnabled = true;
        a.AlignThrustAxis(state.Velocity.Normalized);

        Vessel b = new("col-b", "Collision B", tulth, orbit, assemblyB, assemblyB.PropellantCapacity);
        b.AttitudePhysicsEnabled = true;
        b.AlignThrustAxis(state.Velocity.Normalized);

        return (a, b, state, tulth);
    }

    private static void Place(Vessel vessel, Vessel target, OrbitState state, Double3 positionOffset, Double3 velocityDelta)
    {
        vessel.SetOrbitStateForTest(target.Body, 0.0, state.Position + positionOffset, state.Velocity + velocityDelta);
        vessel.AlignThrustAxis(state.Velocity.Normalized);
    }

    [Fact]
    public void HeadOn_DefaultShips_PerPartContactsStopApproach()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        (Vessel a, Vessel b, OrbitState state, CelestialBody body) = CreatePair(assembly, assembly);

        double length = assembly.Length;
        double axialDistance = length + 8.0;
        Double3 prograde = state.Velocity.Normalized;
        Place(b, a, state, -prograde * axialDistance, prograde * 6.0);

        Double3 origin = (a.PositionAt(0.0) + b.PositionAt(0.0)) * 0.5;
        using var world = new VesselCollisionWorld(body, origin, 0.0);
        Assert.True(world.AddVessel(a, 0.0));
        Assert.True(world.AddVessel(b, 0.0));

        double initialRelativeSpeed = (b.VelocityAt(0.0) - a.VelocityAt(0.0)).Length;
        world.AdvanceTo(3.0);

        Assert.True(world.ContactFrames > 0, "两船轴向接近到 8 m 间隙后应发生接触");
        double centerDistance = (a.PositionAt(world.Time) - b.PositionAt(world.Time)).Length;
        Assert.True(centerDistance > length - 0.5,
            $"逐零件碰撞不应让两船穿透到芯级内部：centerDistance={centerDistance:F2} length={length:F2}");
        double finalRelativeSpeed = (b.VelocityAt(world.Time) - a.VelocityAt(world.Time)).Length;
        Assert.True(finalRelativeSpeed < initialRelativeSpeed * 0.5,
            $"碰撞后相对速度应显著降低：{initialRelativeSpeed:F2} → {finalRelativeSpeed:F2} m/s");

        // 船状态仍由碰撞世界托管，离开后能重新拟合解析轨道。
        Assert.True(a.CollisionPhysicsActive && b.CollisionPhysicsActive);
        world.ReleaseVessels(world.Time);
        Assert.False(a.CollisionPhysicsActive);
        Assert.False(b.CollisionPhysicsActive);
        Assert.True(a.HasValidOrbit && b.HasValidOrbit);
    }

    [Fact]
    public void SideMountedBoosters_CollideAsPartsWhileCoresStayClear()
    {
        VesselAssembly assembly = ComplexSideAssembly("complex-side");
        (Vessel a, Vessel b, OrbitState state, CelestialBody body) = CreatePair(assembly, assembly);

        // 两船同向；侧向（船体 +X）错开 11.06 m：外伸侧挂贮箱先碰，芯级（直径 3 m）之间还有 8 m 间隙。
        Quat orientation = a.Attitude.Orientation;
        Double3 lateral = orientation.Rotate(Double3.UnitX);
        const double lateralOffset = 11.06;
        Place(b, a, state, lateral * lateralOffset, -lateral * 3.0);

        Double3 origin = (a.PositionAt(0.0) + b.PositionAt(0.0)) * 0.5;
        using var world = new VesselCollisionWorld(body, origin, 0.0);
        Assert.True(world.AddVessel(a, 0.0));
        Assert.True(world.AddVessel(b, 0.0));

        double initialRelativeSpeed = (b.VelocityAt(0.0) - a.VelocityAt(0.0)).Length;
        world.AdvanceTo(2.0);

        Assert.True(world.ContactFrames > 0, "侧挂助推器应发生接触");
        double centerDistance = (a.PositionAt(world.Time) - b.PositionAt(world.Time)).Length;
        // 芯级本身体积只有 ~3 m 直径：若按整船包络会停在更远；按侧挂碰撞箱会在 ~9 m 处停下。
        Assert.True(centerDistance > 8.0,
            $"侧挂碰撞不应压进芯级：centerDistance={centerDistance:F2} m（期望 ~9 m）");
        Assert.True(centerDistance < 10.2,
            $"侧挂贮箱应在 ~9 m 处接触并停住：centerDistance={centerDistance:F2} m");

        double finalRelativeSpeed = (b.VelocityAt(world.Time) - a.VelocityAt(world.Time)).Length;
        Assert.True(finalRelativeSpeed < initialRelativeSpeed * 0.5,
            $"横向碰撞后相对速度应显著降低：{initialRelativeSpeed:F2} → {finalRelativeSpeed:F2} m/s");
    }

    [Fact]
    public void SideMountedPart_DoesNotActAsWholeVesselEnvelope()
    {
        // A 有四个侧挂贮箱（最大外伸半径 ~4.5 m（加 B 半径约 6 m 包络））；B 只有一个半径 1.5 m 的小贮箱。
        // 把 B 放在 A 头锥尖旁边：横向 3.3 m 时真实零件之间有明显间隙（头锥尖半径 ~0.1 m），
        // 但整船包络（半径 4.5 m 的胶囊/球）会误报碰撞。
        VesselAssembly assemblyA = ComplexSideAssembly("side-a");
        VesselAssembly assemblyB = VesselAssembly.Stack("battery-b", PartCatalog.Require("tsp-battery-3m"));
        (Vessel a, Vessel b, OrbitState state, CelestialBody body) = CreatePair(assemblyA, assemblyB);

        Double3 axis = a.Attitude.Orientation.Rotate(Double3.UnitY);
        Double3 lateral = a.Attitude.Orientation.Rotate(Double3.UnitX);
        double top = 0.0;
        foreach (PartInstance instance in assemblyA.Parts)
            top = Math.Max(top, instance.BaseOffset + instance.Definition.Length);
        double noseTopFromCom = top - a.CenterOfMassLocal.Y;

        Place(b, a, state, axis * noseTopFromCom + lateral * 3.3, Double3.Zero);

        Double3 origin = (a.PositionAt(0.0) + b.PositionAt(0.0)) * 0.5;
        using var world = new VesselCollisionWorld(body, origin, 0.0);
        Assert.True(world.AddVessel(a, 0.0));
        Assert.True(world.AddVessel(b, 0.0));
        world.AdvanceTo(0.25);

        Assert.Equal(0, world.ContactFrames);
        Assert.Equal(0, world.LastContactCount);
    }

    [Fact]
    public void CollisionWorld_ManualIgnition_BurnsPropellantAndPushesBody()
    {
        VesselAssembly assembly = VesselAssembly.Default();

        // 基线：同样放进碰撞域、同样步长，但不给油门。
        (Vessel off, Vessel _, OrbitState state, CelestialBody body) = CreatePair(assembly, assembly);
        off.AttitudePhysicsEnabled = true;
        Double3 axis = off.Attitude.ThrustAxisWorld;
        Double3 v0Off = off.VelocityAt(0.0);
        using (var worldOff = new VesselCollisionWorld(body, off.PositionAt(0.0), 0.0))
        {
            Assert.True(worldOff.AddVessel(off, 0.0));
            worldOff.AdvanceTo(1.0);
        }

        Double3 baselineDelta = off.VelocityAt(1.0) - v0Off;

        // 给油门：进入碰撞域后必须能手动点火、烧推进剂、并且刚体真的获得推力。
        (Vessel on, Vessel _, OrbitState state2, CelestialBody body2) = CreatePair(assembly, assembly);
        on.AttitudePhysicsEnabled = true;
        double propellantBefore = on.PropellantMass;
        on.Control.Throttle = 1.0;
        Double3 v0On = on.VelocityAt(0.0);
        using (var worldOn = new VesselCollisionWorld(body2, on.PositionAt(0.0), 0.0))
        {
            Assert.True(worldOn.AddVessel(on, 0.0));
            worldOn.AdvanceTo(1.0);
            Assert.True(on.CollisionPhysicsActive);
        }

        Assert.Equal(BurnPhase.Burning, on.BurnPhase);
        Assert.True(on.IsManualThrusting, "碰撞域内压油门应开始手动点火");
        Assert.True(on.LastSolverThrust > 50_000.0, $"碰撞域内应施加推力：{on.LastSolverThrust:F0} N");
        double burned = propellantBefore - on.PropellantMass;
        Assert.InRange(burned, 3.0, 4.5);

        Double3 thrustDelta = (on.VelocityAt(1.0) - v0On) - baselineDelta;
        double alongThrust = Double3.Dot(thrustDelta, axis);
        Assert.True(alongThrust > 10.0,
            $"推力应沿船体推进方向加速（扣除重力基线）：Δv={alongThrust:F2} m/s  vector={thrustDelta}");
    }

    [Fact]
    public void CollisionWorld_AttitudeInput_ProducesControlTorque()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        (Vessel a, Vessel _, OrbitState _, CelestialBody body) = CreatePair(assembly, assembly);
        a.AttitudePhysicsEnabled = true;
        a.Control.Pitch = 1.0;

        using var world = new VesselCollisionWorld(body, a.PositionAt(0.0), 0.0);
        Assert.True(world.AddVessel(a, 0.0));
        world.AdvanceTo(0.4);

        Assert.True(a.LastAttitudeTorque > 1_000.0, $"应产生姿控力矩：{a.LastAttitudeTorque:F0} N·m");
        Assert.True(a.Attitude.AngularVelocity.Length > 0.02,
            $"碰撞域内姿态输入应让刚体转动：ω={a.Attitude.AngularVelocity}");
    }

    /// <summary>控制舱 + 主贮箱 + 单侧（+X）侧挂贮箱：绕船体轴自转会改变外伸方向，用来测"纯姿态变化扫到对方"。</summary>
    private static VesselAssembly SingleSideAssembly(string name)
    {
        var layout = new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackBottom, 0.0, -3.6, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.Surface, 3.02, -3.6, 0.0),
        };
        return VesselAssembly.FromLayout(name, layout);
    }

    [Fact]
    public void RotationOnlySpin_ShouldBeDetectedAsApproachingParts()
    {
        VesselAssembly assembly = SingleSideAssembly("single-side");
        (Vessel a, Vessel b, OrbitState state, _) = CreatePair(assembly, assembly);
        Double3 lateral = a.Attitude.Orientation.Rotate(Double3.UnitX);
        Quat orientationB = a.Attitude.Orientation * Quat.FromAxisAngle(Double3.UnitY, 150.0 * Math.PI / 180.0);
        Double3 positionB = state.Position + lateral * 8.9;

        // 两船线速度完全相同（没有任何平动接近）；B 初始绕体轴偏 150°。
        b.SetStateForTest(positionB, state.Velocity, orientationB, Double3.Zero);
        Assert.False(
            VesselCollisionProximity.HasApproachingParts(
                a, b, 0.0, VesselCollisionProximity.ActivateMargin, out _, out double approachStatic),
            "无平动也无自转时不应判为接近");
        Assert.True(approachStatic <= VesselCollisionProximity.ApproachSpeedThreshold);

        // 只给 B 绕船体 +Y 的自转：位置与线速度仍无任何相对运动，但侧挂贮箱正扫向 A。
        b.SetStateForTest(positionB, state.Velocity, orientationB, new Double3(0.0, 0.5, 0.0));
        Assert.True(
            VesselCollisionProximity.HasApproachingParts(
                a, b, 0.0, VesselCollisionProximity.ActivateMargin, out double gap, out double approachSpin),
            $"纯姿态变化扫向对方应触发宽相：gap={gap:F2} approach={approachSpin:F3}");
        Assert.True(approachSpin > 0.1, $"自转扫掠的接近速度应明显大于阈值：{approachSpin:F3}");
        Assert.True(gap <= VesselCollisionProximity.ActivateMargin);
    }

    [Fact]
    public void PureRotationSweep_ProducesContactAndImpulse()
    {
        // A 是对称芯级；B 带单侧（+X）侧挂贮箱，与 A 同一轨道位置、相对线速度为零，
        // 只绕船体 +Y 自转：侧挂贮箱绕湿质心扫向 A 的芯级（最近处过盈约 0.14 m）。
        VesselAssembly assemblyA = VesselAssembly.Default();
        VesselAssembly assemblyB = SingleSideAssembly("single-side");
        (Vessel a, Vessel b, OrbitState state, CelestialBody body) = CreatePair(assemblyA, assemblyB);
        Double3 lateral = a.Attitude.Orientation.Rotate(Double3.UnitX);
        Quat orientationB = a.Attitude.Orientation * Quat.FromAxisAngle(Double3.UnitY, 150.0 * Math.PI / 180.0);
        const double spinRate = 0.5;
        var initialSpin = new Double3(0.0, spinRate, 0.0);
        b.SetStateForTest(state.Position + lateral * 4.5, state.Velocity, orientationB, initialSpin);

        Double3 origin = (a.PositionAt(0.0) + b.PositionAt(0.0)) * 0.5;
        using var world = new VesselCollisionWorld(body, origin, 0.0);
        Assert.True(world.AddVessel(a, 0.0));
        Assert.True(world.AddVessel(b, 0.0));
        Assert.Equal(0.0, (b.VelocityAt(0.0) - a.VelocityAt(0.0)).Length, 9);

        // B 自转约 15°（~0.5 s）后侧挂贮箱扫到 A，求解器必须产生接触与冲量。
        world.AdvanceTo(2.0);

        Assert.True(world.ContactFrames > 0,
            $"自转扫到的侧挂贮箱应产生接触：steps={world.StepCalls} gap={VesselCollisionProximity.PartGap(a, b, world.Time):F2} wB={b.Attitude.AngularVelocity} posA={a.PositionAt(world.Time)} posB={b.PositionAt(world.Time)} orientA={a.Attitude.Orientation} orientB={b.Attitude.Orientation}");
        Assert.True((b.Attitude.AngularVelocity - initialSpin).Length > 0.02,
            $"碰撞应改变 B 的角速度：初始 {initialSpin} 现在 {b.Attitude.AngularVelocity}");
        Assert.True(a.Attitude.AngularVelocity.Length > 1e-4,
            $"偏心扫碰应让 A 获得角速度：{a.Attitude.AngularVelocity}");
        double relativeSpeedAfter = (b.VelocityAt(world.Time) - a.VelocityAt(world.Time)).Length;
        Assert.True(relativeSpeedAfter > 1e-3,
            $"碰撞应给两船相对速度：{relativeSpeedAfter:E3}");
    }

    [Fact]
    public void IgnorePair_SuppressesContactsBetweenJustSeparatedHalves()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        (Vessel a, Vessel b, OrbitState state, CelestialBody body) = CreatePair(assembly, assembly);

        // 故意完全重叠（等价于分离瞬间两半的碰撞体还嵌在一起）：默认必然产生接触。
        Place(b, a, state, Double3.Zero, Double3.Zero);
        using (var world = new VesselCollisionWorld(body, a.PositionAt(0.0), 0.0))
        {
            Assert.True(world.AddVessel(a, 0.0));
            Assert.True(world.AddVessel(b, 0.0));
            world.IgnorePair(a, b);
            world.AdvanceTo(0.5);
            Assert.Equal(0L, world.ContactFrames);
            Assert.Equal(0, world.LastContactCount);
            world.ReleaseVessels(world.Time);
        }

        // 不设免疫时同样重叠必须判定出接触（证明上面的 0 接触来自 IgnorePair 而不是包围球没碰到）。
        using (var world = new VesselCollisionWorld(body, a.PositionAt(0.0), 0.0))
        {
            Assert.True(world.AddVessel(a, 0.0));
            Assert.True(world.AddVessel(b, 0.0));
            world.AdvanceTo(0.5);
            Assert.True(world.ContactFrames > 0, "重叠的两船不设免疫时应产生接触");
        }
    }
}
