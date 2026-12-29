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
/// 多发动机 / 侧贴载具的飞行后果：
/// 推力必须按各发动机安装点产生绕湿质心的力矩（侧挂助推器推力线不过质心就会转），
/// 惯量要能区分绕 X / 绕 Z（侧贴助推器）并带非对角项，几何/热/气动不能假设零件按高度排好。
/// </summary>
public sealed class MultiEngineDynamicsTests
{
    private const double ParkingRadius = 6_571_000.0;

    private static CraftPart Part(string id, int parent, PartAttachKind attach, double x, double y, double z) =>
        new(id, parent, attach, x, y, z);

    /// <summary>控制舱 + 主贮箱 + 主发动机，再在 ±X 侧贴一个贮箱和一个发动机。</summary>
    private static VesselAssembly SideBySide(bool bothSides)
    {
        var layout = new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackBottom, 0.0, -3.6, 0.0),
            Part("tsp-engine-3m", 1, PartAttachKind.StackBottom, 0.0, -7.8, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.Surface, 3.02, -3.6, 0.0),
            Part("tsp-engine-3m", 3, PartAttachKind.StackBottom, 3.02, -7.8, 0.0),
        };

        if (bothSides)
        {
            layout.Add(Part("tsp-tank-3m", 1, PartAttachKind.Surface, -3.02, -3.6, 0.0));
            layout.Add(Part("tsp-engine-3m", 5, PartAttachKind.StackBottom, -3.02, -7.8, 0.0));
        }

        return VesselAssembly.FromLayout("side-test", layout);
    }

    private static (StarSystem System, Vessel Vessel) Flight(VesselAssembly assembly)
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(
            new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        var vessel = new Vessel("side", "Side test", tulth, orbit, assembly, 1_500.0);
        vessel.AttitudePhysicsEnabled = true;
        vessel.AlignThrustAxis(orbit.StateAt(0.0).Velocity.Normalized);
        return (system, vessel);
    }

    private static void Run(StarSystem system, Vessel vessel, double seconds, double dt = 0.1)
    {
        double clock = 0.0;
        int steps = (int)Math.Round(seconds / dt);
        for (int i = 0; i < steps; i++)
        {
            clock += dt;
            vessel.SyncTo(system, clock);
        }
    }

    [Fact]
    public void EngineMounts_ShouldCarryPartOffsetsAndNozzlePositions()
    {
        VesselAssembly assembly = SideBySide(bothSides: false);

        Assert.Equal(2, assembly.Engines.Count);

        EngineMount main = assembly.Engines[0];
        EngineMount side = assembly.Engines[1];

        Assert.Equal(60_000.0, main.Thrust, 6);
        Assert.False(main.HasGimbal);
        Assert.Equal(0.0, main.GimbalRange, 9);
        Assert.Equal(EngineModule.DefaultNozzleExitRadius, main.NozzleExitRadius, 6);
        Assert.Equal(main.Position.Y - (main.PartLength * 0.5), main.NozzlePosition.Y, 6);

        Assert.Equal(3.02, side.Position.X, 6);
        Assert.Equal(side.Position.X, side.NozzlePosition.X, 6);
        Assert.Equal(side.Position.Y - (side.PartLength * 0.5), side.NozzlePosition.Y, 6);
    }

    [Fact]
    public void OffAxisEngine_ShouldProduceTorqueAboutWetCentreOfMass()
    {
        // 只有 +X 侧助推器：推力线不过质心 → 绕 Z（偏航）力矩。
        VesselAssembly assembly = SideBySide(bothSides: false);
        (StarSystem system, Vessel vessel) = Flight(assembly);

        vessel.Control.Throttle = 1.0;
        Run(system, vessel, 1.5);

        Assert.True(vessel.IsBurning);
        Assert.True(vessel.Attitude.AngularVelocity.Z > 0.05,
            $"偏置发动机应产生 +Z 角速度，实际 {vessel.Attitude.AngularVelocity}");
        Assert.True(vessel.LastAttitudeTorque > 1_000.0,
            $"偏置推力力矩应进入 LastAttitudeTorque，实际 {vessel.LastAttitudeTorque:F0} N·m");
    }

    [Fact]
    public void SymmetricSideBoosters_ShouldCancelTorque()
    {
        VesselAssembly assembly = SideBySide(bothSides: true);
        (StarSystem system, Vessel vessel) = Flight(assembly);

        vessel.Control.Throttle = 1.0;
        Run(system, vessel, 1.5);

        Assert.True(vessel.IsBurning);
        Assert.True(vessel.Attitude.AngularVelocity.Length < 1e-4,
            $"对称双助推器不应产生净力矩，实际 ω={vessel.Attitude.AngularVelocity}");
    }

    [Fact]
    public void SideBooster_ShouldMakeYawAndPitchInertiaDiffer()
    {
        VesselAssembly symmetric = VesselAssembly.Default();
        VesselAssembly offset = SideBySide(bothSides: false);

        InertiaTensor baseInertia = symmetric.MomentOfInertia(symmetric.PropellantCapacity);
        InertiaTensor sideInertia = offset.MomentOfInertia(offset.PropellantCapacity);

        // 侧贴在 +X 让绕 Z（偏航）惯量增加得比绕 X（俯仰）多。
        Assert.True(sideInertia.ZZ > sideInertia.XX * 1.1,
            $"侧贴助推器后 Izz({sideInertia.ZZ:F0}) 应明显大于 Ixx({sideInertia.XX:F0})");
        Assert.True(baseInertia.IsPositive && sideInertia.IsPositive);
        Assert.True(sideInertia.Determinant > 0.0);
    }

    [Fact]
    public void TreeOrder_ShouldNotChangeAerodynamics()
    {
        // Stack 构造（发动机在最前）与 VAB 树顺序（根控制舱在前、向下堆叠）物理上是同一枚火箭，
        // 气动系数/力矩必须一致；旧实现按零件数组顺序算台阶与波阻，换顺序结果就变。
        VesselAssembly stacked = VesselAssembly.Default();
        VesselAssembly treeOrder = VesselAssembly.FromLayout("tree", new[]
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackBottom, 0.0, -3.6, 0.0),
            Part("tsp-engine-3m", 1, PartAttachKind.StackBottom, 0.0, -7.8, 0.0),
            Part("tsp-nose-3m", 0, PartAttachKind.StackTop, 0.0, 2.4, 0.0),
        });

        ForceAccumulator a = EvaluateDrag(stacked, 100.0);
        ForceAccumulator b = EvaluateDrag(treeOrder, 100.0);

        Assert.Equal(a.Force.Y, b.Force.Y, 3);
        Assert.Equal(a.Torque.Length, b.Torque.Length, 6);
    }

    [Fact]
    public void TreeOrder_ShouldPickTopAndBottomPartsForThermalFront()
    {
        VesselAssembly treeOrder = VesselAssembly.FromLayout("tree", new[]
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackBottom, 0.0, -3.6, 0.0),
            Part("tsp-engine-3m", 1, PartAttachKind.StackBottom, 0.0, -7.8, 0.0),
            Part("tsp-nose-3m", 0, PartAttachKind.StackTop, 0.0, 2.4, 0.0),
        });

        VehicleGeometry geometry = VehicleGeometry.FromAssembly(treeOrder, 0.0);
        Assert.Equal("tsp-nose-3m", treeOrder.Parts[geometry.TopPartIndex].Definition.Id);
        Assert.Equal("tsp-engine-3m", treeOrder.Parts[geometry.BottomPartIndex].Definition.Id);
    }

    [Fact]
    public void StructureOnlyCraft_ShouldLaunchWithoutExhaustVelocity()
    {
        // VAB 里只放了控制舱 + 贮箱 + 头锥（没装发动机）：推力 0、ve 0 也必须能进飞行，
        // 不能因为构造函数的 exhaustVelocity 校验把发射打成异常。
        VesselAssembly assembly = VesselAssembly.FromLayout("no-engine", new[]
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackBottom, 0.0, -3.6, 0.0),
            Part("tsp-nose-3m", 0, PartAttachKind.StackTop, 0.0, 2.4, 0.0),
        });

        (_, Vessel vessel) = Flight(assembly);

        Assert.Equal(0.0, vessel.Thrust, 9);
        Assert.Equal(0.0, vessel.ExhaustVelocity, 9);
        Assert.Equal(0.0, vessel.EffectiveThrottle, 9);
        Assert.False(vessel.IsBurning);
    }


    private static VesselAssembly CustomNinePart()
    {
        var layout = new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackBottom, 0.0, -3.6, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackTop, 0.0, 3.6, 0.0),
            Part("tsp-engine-3m", 1, PartAttachKind.StackBottom, 0.0, -7.8, 0.0),
            Part("tsp-nose-3m", 2, PartAttachKind.StackTop, 0.0, 8.4, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.Surface, -1.262458, -3.694533, 2.743465),
            Part("tsp-engine-3m", 5, PartAttachKind.StackBottom, -1.262458, -7.894533, 2.743465),
            Part("tsp-tank-3m", 2, PartAttachKind.Surface, 1.200058, 4.039958, -2.771328),
            Part("tsp-engine-3m", 7, PartAttachKind.StackBottom, 1.200058, -0.160042, -2.771328),
        };
        return VesselAssembly.FromLayout("custom9", layout);
    }

    [Fact]
    public void CustomAsymmetricCraft_SasTrackDirection_Converges()
    {
        VesselAssembly assembly = CustomNinePart();
        (StarSystem system, Vessel vessel) = Flight(assembly);
        vessel = new Vessel("c9", "custom9", vessel.Body, vessel.Orbit, assembly, 6_000.0);
        vessel.AttitudePhysicsEnabled = true;

        Double3 target = new Double3(0.3, 0.8, -0.5).Normalized;
        Double3 start = new Double3(0.7, 0.1, 0.4).Normalized;
        vessel.Sas = SasMode.TrackDirection;
        vessel.SasTargetDirection = target;
        vessel.AlignThrustAxis(start);

        double maxRate = 0.0;
        for (int i = 0; i < 60 * 40; i++)
        {
            vessel.StepAttitude(1.0 / 60.0);
            maxRate = Math.Max(maxRate, vessel.Attitude.AngularVelocity.Length);
        }

        double error = Math.Atan2(
            Double3.Cross(vessel.Attitude.ThrustAxisWorld, target).Length,
            Double3.Dot(vessel.Attitude.ThrustAxisWorld, target));

        InertiaTensor inertia = vessel.Inertia;
        Assert.True(error < 0.02, $"SAS 未收敛，误差 {error * 180.0 / Math.PI:F1}° omega={vessel.Attitude.AngularVelocity} mom={vessel.ReactionWheels.Momentum} tq={vessel.LastAttitudeTorque:F0} I={inertia}");
        Assert.True(vessel.Attitude.AngularVelocity.Length < 0.02,
            $"SAS 收敛后角速度 {vessel.Attitude.AngularVelocity.Length:F3} rad/s");
    }

    [Fact]
    public void CustomAsymmetricCraft_SasHold_RestoresOrientation()
    {
        VesselAssembly assembly = CustomNinePart();
        (StarSystem system, Vessel vessel) = Flight(assembly);
        Vessel held = new Vessel("c9", "custom9", vessel.Body, vessel.Orbit, assembly, 6_000.0);
        held.AttitudePhysicsEnabled = true;
        held.AlignThrustAxis(new Double3(0.3, 0.8, -0.5).Normalized);
        held.EngageHold();
        Quat target = held.Attitude.Orientation;

        // 人为把姿态拧偏 25° 并给一点角速度，SAS Hold 必须把它拉回来并刹住。
        Quat perturbed = Quat.FromAxisAngle(new Double3(0.4, 0.0, 0.9).Normalized, 25.0 * Math.PI / 180.0) * target;
        held.SetStateForTest(held.PositionAt(0.0), Double3.Zero, perturbed, new Double3(0.0, 0.05, 0.0));

        for (int i = 0; i < 60 * 40; i++)
            held.StepAttitude(1.0 / 60.0);

        double error = 2.0 * Math.Acos(Math.Clamp(Math.Abs(Double3.Dot(
            held.Attitude.Orientation.Rotate(Double3.UnitY),
            target.Rotate(Double3.UnitY))), 0.0, 1.0));
        Assert.True(error < 0.01, $"SAS Hold 未回到目标方向，误差 {error * 180.0 / Math.PI:F2}°");
        Assert.True(held.Attitude.AngularVelocity.Length < 0.01,
            $"SAS Hold 恢复后角速度 {held.Attitude.AngularVelocity.Length:F3} rad/s");
    }

    [Fact]
    public void SideBySideColumns_ShouldIncreaseReferenceAreaAndDrag()
    {
        VesselAssembly single = VesselAssembly.Default();
        VesselAssembly side = SideBySide(bothSides: false);

        VehicleGeometry singleGeometry = VehicleGeometry.FromAssembly(single, single.PropellantCapacity);
        VehicleGeometry sideGeometry = VehicleGeometry.FromAssembly(side, side.PropellantCapacity);

        Assert.Single(singleGeometry.Columns);
        Assert.Equal(2, sideGeometry.Columns.Count);
        Assert.True(sideGeometry.ReferenceArea > singleGeometry.ReferenceArea * 1.8,
            $"并排助推器应把参考面积翻倍：single={singleGeometry.ReferenceArea:F1} side={sideGeometry.ReferenceArea:F1}");

        double singleDrag = Math.Abs(EvaluateDrag(single, 100.0).Force.Y);
        double sideDrag = Math.Abs(EvaluateDrag(side, 100.0).Force.Y);
        Assert.True(sideDrag > singleDrag * 1.4,
            $"并排助推器阻力应明显大于单筒：single={singleDrag:F0}N side={sideDrag:F0}N");
    }

    /// <summary>用户当前的 11 件三柱布局（核心箭体 + 左右侧挂助推器，各带自己的头锥）。</summary>
    private static VesselAssembly CustomElevenPart()
    {
        var layout = new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackBottom, 0.0, -3.6, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackTop, 0.0, 3.6, 0.0),
            Part("tsp-nose-3m", 2, PartAttachKind.StackTop, 0.0, 8.4, 0.0),
            Part("tsp-engine-3m", 1, PartAttachKind.StackBottom, 0.0, -7.8, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.Surface, 3.019659, -3.657791, -0.045407),
            Part("tsp-engine-3m", 5, PartAttachKind.StackBottom, 3.019659, -7.857791, -0.045407),
            Part("tsp-tank-3m", 1, PartAttachKind.Surface, -3.019841, -3.683887, 0.030945),
            Part("tsp-engine-3m", 7, PartAttachKind.StackBottom, -3.019841, -7.883887, 0.030945),
            Part("tsp-nose-3m", 7, PartAttachKind.StackTop, -3.019841, 1.116113, 0.030945),
            Part("tsp-nose-3m", 5, PartAttachKind.StackTop, 3.019659, 1.142209, -0.045407),
        };
        return VesselAssembly.FromLayout("custom11", layout);
    }

    [Fact]
    public void ThreeColumnCraft_WithNoses_IsStaticallyStableNearMach1()
    {
        VesselAssembly assembly = CustomElevenPart();
        VehicleGeometry geometry = VehicleGeometry.FromAssembly(assembly, assembly.PropellantCapacity);

        Assert.Equal(3, geometry.Columns.Count);
        // 线性法向力按柱横截面积分配后，压心应在湿质心之后（尾部一侧）。
        Assert.True(geometry.CenterOfPressureOffset < -0.05,
            $"三柱带助推头锥的压心应低于质心，实际 offset={geometry.CenterOfPressureOffset:F3} m");

        // Mach 0.99 小攻角：法向力抵抗侧滑，力矩应把船头拉回来（静稳定）。
        double speed = 336.0;
        double alpha = 2.0 * Math.PI / 180.0;
        Double3 relativeVelocity = new(speed * Math.Sin(alpha), speed * Math.Cos(alpha), 0.0);
        const double rho = 0.66;
        double q = 0.5 * rho * speed * speed;
        var air = new AirData(true, 6000.0, rho, 47_000.0, 340.0, q, speed / 340.0,
            Double3.Zero, relativeVelocity);
        MassProperties mass = MassProperties.FromAssembly(assembly, assembly.PropellantCapacity);
        var context = new AeroContext(air, mass, geometry, Quat.Identity, 0.0, PhysicsConstants.FixedDt,
            Double3.Zero, 0.0);
        var forces = new ForceAccumulator();
        ShapeAerodynamics.Instance.Accumulate(context, ref forces);

        Assert.True(forces.Force.X < 0.0, "侧滑的 +X 速度应被法向力抵抗");
        Assert.True(forces.Torque.Z < 0.0,
            $"静稳定载具在正攻角下应产生低头恢复力矩，实际 τz={forces.Torque.Z:F0} N·m");
    }

    /// <summary>五发动机径向捆绑的 18 件布局（推力中心偏离湿质心约 2 cm ≈ 5.8 kN·m）。</summary>
    private static VesselAssembly CustomFiveEngineCraft()
    {
        var layout = new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackBottom, 0.0, -3.6, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackTop, 0.0, 3.6, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.StackBottom, 0.0, -9.6, 0.0),
            Part("tsp-nose-3m", 2, PartAttachKind.StackTop, 0.0, 8.4, 0.0),
            Part("tsp-engine-3m", 3, PartAttachKind.StackBottom, 0.0, -13.8, 0.0),
            Part("tsp-tank-3m", 3, PartAttachKind.Surface, 3.018816, -9.593672, 0.084553),
            Part("tsp-engine-3m", 6, PartAttachKind.StackBottom, 3.018816, -13.793672, 0.084553),
            Part("tsp-tank-3m", 3, PartAttachKind.Surface, -0.220357, -9.545479, 3.01195),
            Part("tsp-engine-3m", 8, PartAttachKind.StackBottom, -0.220357, -13.745479, 3.01195),
            Part("tsp-tank-3m", 3, PartAttachKind.Surface, -2.992852, -9.557141, -0.404024),
            Part("tsp-engine-3m", 10, PartAttachKind.StackBottom, -2.992852, -13.757141, -0.404024),
            Part("tsp-tank-3m", 3, PartAttachKind.Surface, 0.124366, -9.666696, -3.017438),
            Part("tsp-engine-3m", 12, PartAttachKind.StackBottom, 0.124366, -13.866696, -3.017438),
            Part("tsp-nose-3m", 1, PartAttachKind.Surface, 2.996504, -5.192619, 0.375985),
            Part("tsp-nose-3m", 10, PartAttachKind.StackTop, -2.992852, -4.757141, -0.404024),
            Part("tsp-nose-3m", 12, PartAttachKind.StackTop, 0.124366, -4.866696, -3.017438),
            Part("tsp-nose-3m", 8, PartAttachKind.StackTop, -0.220357, -4.745479, 3.01195),
        };
        return VesselAssembly.FromLayout("custom18", layout);
    }

    [Fact]
    public void SasHold_WithOffCenterThrust_StaysControlledPastOldWheelBudget()
    {
        VesselAssembly assembly = CustomFiveEngineCraft();
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(
            new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);
        var vessel = new Vessel("c18", "custom18", tulth, orbit, assembly, assembly.PropellantCapacity);
        vessel.AttitudePhysicsEnabled = true;
        vessel.AlignThrustAxis(orbit.StateAt(0.0).Velocity.Normalized);
        vessel.EngageHold();
        Quat target = vessel.Attitude.Orientation;
        vessel.Control.Throttle = 1.0;

        double clock = 0.0;
        for (int i = 0; i < 400; i++)
        {
            clock += 0.1;
            vessel.SyncTo(system, clock);
        }

        Assert.True(vessel.IsManualThrusting, "40 s 后仍应在手动点火");
        Assert.True(vessel.ReactionWheels.Momentum.Length > 80_000.0,
            "持续偏心推力应让轮子累计吸收大量角动量（旧模型会在这里饱和并失控）");
        Double3 w = vessel.Attitude.AngularVelocity;
        Assert.True(Math.Abs(w.Y) < 5e-4, $"SAS Hold 不应出现持续滚转：ωy={w.Y:E3}");
        Assert.True(w.Length < 5e-3, $"SAS Hold 下角速度应被压住，实际 {w}");
        double error = 2.0 * Math.Acos(Math.Clamp(Math.Abs(Double3.Dot(
            vessel.Attitude.Orientation.Rotate(Double3.UnitY),
            target.Rotate(Double3.UnitY))), 0.0, 1.0));
        Assert.True(error < 0.01, $"SAS Hold 姿态漂移 {error * 180.0 / Math.PI:F2}°");
    }

    private static ForceAccumulator EvaluateDrag(VesselAssembly assembly, double speed)
    {
        VehicleGeometry geometry = VehicleGeometry.FromAssembly(assembly, assembly.PropellantCapacity);
        MassProperties mass = MassProperties.FromAssembly(assembly, assembly.PropellantCapacity);
        double rho = 1.225;
        double q = 0.5 * rho * speed * speed;
        var air = new AirData(true, 0.0, rho, 101_325.0, 340.0, q, speed / 340.0,
            Double3.Zero, new Double3(0.0, speed, 0.0));
        var context = new AeroContext(
            air, mass, geometry, Quat.Identity, 0.0, PhysicsConstants.FixedDt, Double3.Zero, 0.0);
        var forces = new ForceAccumulator();
        ShapeAerodynamics.Instance.Accumulate(context, ref forces);
        return forces;
    }
}
