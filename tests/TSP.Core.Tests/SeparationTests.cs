using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 分离环触发时的装配体拆分：从分离环上方（或外侧挂载侧）脱出一半、
/// 推进剂按容量分配、分级状态继承、控制权优先给有控制模块的一半。
/// </summary>
public class SeparationTests
{
    private const double ParkingRadius = 6_571_000.0;

    private static CraftPart Part(string id, int parent, PartAttachKind attach, double x, double y, double z, int stage = -1) =>
        new(id, parent, attach, x, y, z, stage);

    /// <summary>
    /// 两级串联：0 控制舱（根，在上）、1 分离环（挂控制舱下方）、2 下贮箱、3 下发动机、
    /// 4 上贮箱（挂控制舱上方）、5 上发动机。
    /// </summary>
    private static List<CraftPart> TwoStageLayout()
    {
        return new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-separator-3m", 0, PartAttachKind.StackBottom, 0.0, -0.85, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.StackBottom, 0.0, -4.2, 0.0),
            Part("tsp-engine-3m", 2, PartAttachKind.StackBottom, 0.0, -8.4, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackTop, 0.0, 4.2, 0.0),
            Part("tsp-engine-3m", 4, PartAttachKind.StackTop, 0.0, 8.4, 0.0),
        };
    }

    /// <summary>芯级 + 侧挂助推器：3 侧分离器挂在芯级贮箱侧面，4/5 助推器挂在侧分离器上。</summary>
    private static List<CraftPart> RadialBoosterLayout()
    {
        return new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackBottom, 0.0, -3.6, 0.0),
            Part("tsp-engine-3m", 1, PartAttachKind.StackBottom, 0.0, -7.8, 0.0),
            Part("tsp-side-separator-3m", 1, PartAttachKind.Surface, 3.02, -3.6, 0.0),
            Part("tsp-tank-3m", 3, PartAttachKind.StackBottom, 3.02, -3.6, 0.0),
            Part("tsp-engine-3m", 4, PartAttachKind.StackBottom, 3.02, -7.8, 0.0),
        };
    }

    [Fact]
    public void SplitAtStackSeparator_DetachesUpperSubtree_AndPrefersCommandHalf()
    {
        VesselAssembly assembly = VesselAssembly.FromLayout("two-stage", TwoStageLayout());
        SeparationResult? split = VesselSeparation.Split(assembly, propellantMass: 3000.0, decouplerPartIndex: 1);

        Assert.NotNull(split);
        // 脱出的是分离环上方那一半：控制舱 + 上贮箱 + 上发动机；留在原船的是分离环 + 下贮箱 + 下发动机。
        Assert.Equal(3, split!.Detached.Parts.Count);
        Assert.Equal(3, split.Remaining.Parts.Count);
        Assert.True(split.Detached.IsCommandable);
        Assert.False(split.Remaining.IsCommandable);
        Assert.True(split.PreferDetachedForControl);

        // 脱出半的部件就是旧下标 {0,4,5}（控制舱、上贮箱、上发动机）。
        Assert.Equal(new[] { 0, 4, 5 }, split.DetachedOldIndices);
        Assert.Equal(new[] { 1, 2, 3 }, split.RemainingOldIndices);

        // 推进剂按贮箱容量比例分配：两边各 1500 kg 容量，满载 3000 → 各 1500。
        Assert.Equal(1500.0, split.RemainingPropellantMass, 6);
        Assert.Equal(1500.0, split.DetachedPropellantMass, 6);

        // 分离方向沿船体 +Y（上方向），并给两半正的相对速度。
        Assert.True(split.SeparationAxisLocal.Y > 0.999, $"axis={split.SeparationAxisLocal}");
        Assert.True(split.RelativeSpeed > 0.5, $"relative speed={split.RelativeSpeed:F3}");
        Assert.True(split.DetachedCenterOfMassOldLocal.Y > split.RemainingCenterOfMassOldLocal.Y);
    }

    [Fact]
    public void Split_PropellantDistributedByTankCapacity()
    {
        VesselAssembly assembly = VesselAssembly.FromLayout("two-stage", TwoStageLayout());
        // 半箱：1500 kg → 两半各 750 kg。
        SeparationResult? half = VesselSeparation.Split(assembly, 1500.0, 1);
        Assert.NotNull(half);
        Assert.Equal(750.0, half!.RemainingPropellantMass, 6);
        Assert.Equal(750.0, half.DetachedPropellantMass, 6);

        // 一侧没有贮箱（只有控制舱 + 发动机）时推进剂全部留给有贮箱的一侧。
        var noTankLayout = new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-separator-3m", 0, PartAttachKind.StackBottom, 0.0, -0.85, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.StackBottom, 0.0, -4.2, 0.0),
            Part("tsp-engine-3m", 2, PartAttachKind.StackBottom, 0.0, -8.4, 0.0),
            Part("tsp-engine-3m", 0, PartAttachKind.StackTop, 0.0, 2.4, 0.0),
        };
        VesselAssembly noTank = VesselAssembly.FromLayout("no-tank-upper", noTankLayout);
        SeparationResult? edge = VesselSeparation.Split(noTank, 900.0, 1);
        Assert.NotNull(edge);
        Assert.Equal(0.0, edge!.DetachedPropellantMass, 6);
        Assert.Equal(900.0, edge.RemainingPropellantMass, 6);
    }

    [Fact]
    public void SplitAtSideSeparator_DetachesRadialBooster_OutwardAxis()
    {
        VesselAssembly assembly = VesselAssembly.FromLayout("radial", RadialBoosterLayout());
        SeparationResult? split = VesselSeparation.Split(assembly, assembly.PropellantCapacity, decouplerPartIndex: 3);

        Assert.NotNull(split);
        Assert.Equal(2, split!.Detached.Parts.Count); // 助推器贮箱 + 发动机
        Assert.Equal(4, split.Remaining.Parts.Count); // 芯级 3 件 + 侧分离器本体
        Assert.False(split.Detached.IsCommandable);
        Assert.True(split.Remaining.IsCommandable);
        Assert.False(split.PreferDetachedForControl);

        // 侧分离器没有"上方"邻居：脱出方向沿径向朝外（+X）。
        Assert.True(split.SeparationAxisLocal.X > 0.9, $"axis={split.SeparationAxisLocal}");
        Assert.True(split.RelativeSpeed > 0.3, $"relative speed={split.RelativeSpeed:F3}");

        // 脱出半的局部原点归零到它自己的最低点，但横向仍保留径向偏移。
        Assert.Equal(3.02, split.Detached.CenterOfMassPosition.X, 6);
    }

    [Fact]
    public void Split_DecouplerWithChildAbove_CutsChildEdge()
    {
        // 分离环挂在下方贮箱顶部（父在下），上面那一级是分离环的子部件。
        var layout = new List<CraftPart>
        {
            Part("tsp-tank-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-engine-3m", 0, PartAttachKind.StackBottom, 0.0, -4.2, 0.0),
            Part("tsp-separator-3m", 0, PartAttachKind.StackTop, 0.0, 3.25, 0.0),
            Part("tsp-tank-3m", 2, PartAttachKind.StackTop, 0.0, 6.5, 0.0),
            Part("tsp-control-3m", 3, PartAttachKind.StackTop, 0.0, 10.1, 0.0),
        };
        VesselAssembly assembly = VesselAssembly.FromLayout("lower-root", layout);
        SeparationResult? split = VesselSeparation.Split(assembly, 1000.0, decouplerPartIndex: 2);

        Assert.NotNull(split);
        Assert.Equal(new[] { 3, 4 }, split!.DetachedOldIndices);
        Assert.Equal(new[] { 0, 1, 2 }, split.RemainingOldIndices);
        Assert.True(split.Detached.IsCommandable);
        Assert.True(split.SeparationAxisLocal.Y > 0.999);
        // 分离环留在下方贮箱一侧（含分离环本体），上方贮箱 + 控制舱脱出。
        Assert.True(split.Remaining.Parts[2].Definition.Id == "tsp-separator-3m");
    }

    [Fact]
    public void Split_NothingAboveDecoupler_ReturnsNull()
    {
        // 分离环在火箭最顶端（上面没有部件）：触发不应拆出空船。
        var layout = new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackTop, 0.0, 3.6, 0.0),
            Part("tsp-separator-3m", 1, PartAttachKind.StackTop, 0.0, 6.85, 0.0),
        };
        VesselAssembly assembly = VesselAssembly.FromLayout("top-decoupler", layout);

        Assert.Null(VesselSeparation.Split(assembly, 1000.0, 2));
        // 非分离环部件也不能拆。
        Assert.Null(VesselSeparation.Split(assembly, 1000.0, 1));
        Assert.Null(VesselSeparation.Split(assembly, 1000.0, -1));
    }

    [Fact]
    public void Split_StagingStateInherited_ActiveEnginesStayActive_FiredStagesDropped()
    {
        VesselAssembly assembly = VesselAssembly.FromLayout("two-stage", TwoStageLayout());
        var vessel = new Vessel("s2", "Staged", TolarSystem.Create().Require("tulth"),
            new Orbit(new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0),
                TolarSystem.Create().Require("tulth").GravitationalParameter),
            assembly, assembly.PropellantCapacity, VesselStaging.FromAssembly(assembly));

        // 第一级：下发动机点火；第二级：分离环触发 + 上发动机点火。
        vessel.ActivateNextStage();
        vessel.ActivateNextStage();
        Assert.True(vessel.IsEngineActive(3));
        Assert.True(vessel.IsEngineActive(5));
        Assert.True(vessel.IsDecouplerFired(1));

        SeparationResult split = VesselSeparation.Split(assembly, vessel.PropellantMass, 1)!;

        VesselStaging remainingStaging = BuildStaging(split.Remaining, split.RemainingOldIndices, vessel);
        VesselStaging detachedStaging = BuildStaging(split.Detached, split.DetachedOldIndices, vessel);

        // 已经生效的动作不占未来级：两半都没有下一级可触发。
        Assert.False(remainingStaging.HasNextStage);
        Assert.False(detachedStaging.HasNextStage);
        Assert.Equal(0, remainingStaging.StageCount);
        Assert.Equal(0, detachedStaging.StageCount);

        var remainingVessel = new Vessel("rem", "Lower", vessel.Body, vessel.Orbit, split.Remaining,
            split.RemainingPropellantMass, remainingStaging);
        var detachedVessel = new Vessel("det", "Upper", vessel.Body, vessel.Orbit, split.Detached,
            split.DetachedPropellantMass, detachedStaging);

        // 两半各自保留已点火的发动机推力（各 1 台 60 kN），没点火的分离环不会重复触发。
        Assert.Equal(60_000.0, remainingVessel.Thrust, 3);
        Assert.Equal(60_000.0, detachedVessel.Thrust, 3);
        Assert.Empty(remainingVessel.ActivateNextStage());
        Assert.Empty(detachedVessel.ActivateNextStage());
    }

    private static VesselStaging BuildStaging(VesselAssembly half, int[] oldIndices, Vessel source)
    {
        var engines = new bool[half.Parts.Count];
        var decouplers = new bool[half.Parts.Count];
        for (int i = 0; i < half.Parts.Count; i++)
        {
            engines[i] = source.IsEngineActive(oldIndices[i]);
            decouplers[i] = source.IsDecouplerFired(oldIndices[i]);
        }

        return VesselStaging.FromAssembly(half, engines, decouplers);
    }

    [Fact]
    public void SplitHalves_InheritState_MassWeightedPositionPreserved_RelativeSpeedMatches()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        VesselAssembly assembly = VesselAssembly.FromLayout("two-stage", TwoStageLayout());
        var orbit = new Orbit(new OrbitalElements(ParkingRadius, 0.0, 0.3, 0.2, 0.0, 0.4), tulth.GravitationalParameter);
        var vessel = new Vessel("s2", "Staged", tulth, orbit, assembly, assembly.PropellantCapacity,
            VesselStaging.FromAssembly(assembly));
        vessel.AttitudePhysicsEnabled = true;
        vessel.AlignThrustAxis(orbit.StateAt(0.0).Velocity.Normalized);
        double time = 10.0;
        vessel.SyncTo(system, time);

        vessel.ActivateNextStage();
        vessel.ActivateNextStage();
        OrbitState oldState = vessel.StateAt(time);
        Quat orientation = vessel.Attitude.Orientation;
        Double3 oldCenterOfMass = vessel.CenterOfMassLocal;

        SeparationResult split = VesselSeparation.Split(assembly, vessel.PropellantMass, 1)!;
        Double3 axisWorld = orientation.Rotate(split.SeparationAxisLocal);
        Double3 velocityRemaining = oldState.Velocity - axisWorld * (split.EjectionImpulse / split.RemainingMass);
        Double3 velocityDetached = oldState.Velocity + axisWorld * (split.EjectionImpulse / split.DetachedMass);
        Double3 positionRemaining = oldState.Position + orientation.Rotate(split.RemainingCenterOfMassOldLocal - oldCenterOfMass);
        Double3 positionDetached = oldState.Position + orientation.Rotate(split.DetachedCenterOfMassOldLocal - oldCenterOfMass);

        var remaining = new Vessel("rem", "Lower", tulth, vessel.Orbit, split.Remaining,
            split.RemainingPropellantMass, BuildStaging(split.Remaining, split.RemainingOldIndices, vessel));
        var detached = new Vessel("det", "Upper", tulth, vessel.Orbit, split.Detached,
            split.DetachedPropellantMass, BuildStaging(split.Detached, split.DetachedOldIndices, vessel));
        remaining.SetFlightState(time, positionRemaining, velocityRemaining, orientation, Double3.Zero);
        detached.SetFlightState(time, positionDetached, velocityDetached, orientation, Double3.Zero);

        // 两半都能拟合出解析轨道，分离瞬间相对速度 = 冲量 × (1/m1 + 1/m2)。
        Assert.True(remaining.HasValidOrbit);
        Assert.True(detached.HasValidOrbit);
        double relativeSpeed = (detached.VelocityAt(time) - remaining.VelocityAt(time)).Length;
        Assert.Equal(split.RelativeSpeed, relativeSpeed, 6);

        // 质量加权质心位置守恒（分离瞬间几何位置不变，只是分成了两半）。
        double totalMass = remaining.TotalMass + detached.TotalMass;
        Double3 combined = (remaining.PositionAt(time) * remaining.TotalMass
            + detached.PositionAt(time) * detached.TotalMass) * (1.0 / totalMass);
        Assert.Equal(0.0, (combined - oldState.Position).Length, 6);

        // 两半的分离速度方向沿轴：脱出半相对剩余半沿 +轴运动。
        Double3 relativeVelocity = detached.VelocityAt(time) - remaining.VelocityAt(time);
        Assert.True(Double3.Dot(relativeVelocity.Normalized, axisWorld) > 0.999);
    }
}
