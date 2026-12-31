using System;
using System.Collections.Generic;
using TSP.Core.Editor;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 级间段罩：给"正下方紧贴分离环的发动机"自动套一个内部空心的圆柱，
/// 罩住发动机并衔接上级；分离时跟着分离环留在原船一半；参与空心环碰撞。
/// </summary>
public class InterstageTests
{
    private static CraftPart Part(string id, int parent, PartAttachKind attach, double x, double y, double z) =>
        new(id, parent, attach, x, y, z);

    /// <summary>
    /// 与 saves/tulsat-1.craft 同构：根贮箱 → 下面发动机 → 下面分离环 → 下贮箱 → 下发动机。
    /// 发动机（索引 1）正下方紧贴分离环（索引 2）；上面级是根贮箱（索引 0）。
    /// </summary>
    private static List<CraftPart> EngineAboveDecouplerLayout()
    {
        return new List<CraftPart>
        {
            Part("tsp-tank-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-engine-3m", 0, PartAttachKind.StackBottom, 0.0, -4.2, 0.0),
            Part("tsp-separator-3m", 1, PartAttachKind.StackBottom, 0.0, -5.65, 0.0),
            Part("tsp-tank-3m", 2, PartAttachKind.StackBottom, 0.0, -8.9, 0.0),
            Part("tsp-engine-3m", 3, PartAttachKind.StackBottom, 0.0, -13.1, 0.0),
        };
    }

    [Fact]
    public void EngineDirectlyAboveDecoupler_GetsHollowShroudAroundEngine()
    {
        VesselAssembly assembly = VesselAssembly.FromLayout("engine-above-decoupler", EngineAboveDecouplerLayout());

        Assert.Equal(6, assembly.Parts.Count);
        PartInstance shroud = assembly.Parts[^1];
        PartInstance engine = assembly.Parts[1];
        PartInstance separator = assembly.Parts[2];

        Assert.Equal(PartShape.Interstage, shroud.Definition.Shape);
        Assert.Equal(-1, shroud.Stage);
        Assert.Equal(2, shroud.ParentIndex); // 罩子归属分离环
        Assert.Equal(0.0, shroud.Definition.DryMass);
        Assert.Equal(engine.OffsetX, shroud.OffsetX, 6);
        Assert.Equal(engine.OffsetZ, shroud.OffsetZ, 6);

        // 轴向刚好罩住发动机：从发动机底面（=分离环顶面）到发动机顶面（=上级底面）。
        Assert.Equal(engine.BaseOffset, shroud.BaseOffset, 6);
        Assert.Equal(engine.Definition.Length, shroud.Definition.Length, 6);
        Assert.Equal(engine.BaseOffset + engine.Definition.Length, shroud.BaseOffset + shroud.Definition.Length, 6);

        // 内外径：外径与 3 m 上级/分离环齐平（半径 1.50，不凸出）；内径按喷口半径 1.2 + 2 cm = 1.22。
        Assert.Equal(1.50, shroud.Definition.Diameter * 0.5, 6);
        Assert.Equal(1.22, shroud.Definition.InnerDiameter * 0.5, 6);
        Assert.True(shroud.Definition.Diameter > shroud.Definition.InnerDiameter);
        Assert.True(shroud.BaseOffset + shroud.Definition.Length
            <= separator.CenterOffset + (separator.Definition.Length * 0.5) + engine.Definition.Length + 1e-6);
    }

    [Fact]
    public void EngineWithoutDecouplerDirectlyBelow_GetsNoShroud()
    {
        // 分离环挂在控制舱下面（不紧贴发动机）：不生成级间段。
        VesselAssembly assembly = VesselAssembly.FromLayout("two-stage", new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            Part("tsp-separator-3m", 0, PartAttachKind.StackBottom, 0.0, -0.85, 0.0),
            Part("tsp-tank-3m", 1, PartAttachKind.StackBottom, 0.0, -4.2, 0.0),
            Part("tsp-engine-3m", 2, PartAttachKind.StackBottom, 0.0, -8.4, 0.0),
            Part("tsp-tank-3m", 0, PartAttachKind.StackTop, 0.0, 4.2, 0.0),
            Part("tsp-engine-3m", 4, PartAttachKind.StackTop, 0.0, 8.4, 0.0),
        });

        Assert.Equal(6, assembly.Parts.Count);
        foreach (PartInstance part in assembly.Parts)
            Assert.NotEqual(PartShape.Interstage, part.Definition.Shape);
    }

    [Fact]
    public void Shroud_StaysWithDecouplerHalf_OnSplit()
    {
        VesselAssembly assembly = VesselAssembly.FromLayout("engine-above-decoupler", EngineAboveDecouplerLayout());
        PartInstance oldShroud = assembly.Parts[^1];
        double oldShroudBase = oldShroud.BaseOffset;

        SeparationResult split = VesselSeparation.Split(assembly, 1500.0, decouplerPartIndex: 2)!;

        // 脱出半 = 上方根贮箱 + 发动机（2 件），不含罩子。
        Assert.Equal(2, split.Detached.Parts.Count);
        Assert.DoesNotContain(split.Detached.Parts, p => p.Definition.Shape == PartShape.Interstage);

        // 留在原船的一半 = 分离环 + 下贮箱 + 下发动机 + 罩子；罩子仍挂在分离环下，位置不变。
        Assert.Equal(4, split.Remaining.Parts.Count);
        int shroudIndex = -1;
        for (int i = 0; i < split.Remaining.Parts.Count; i++)
            if (split.Remaining.Parts[i].Definition.Shape == PartShape.Interstage) shroudIndex = i;

        Assert.True(shroudIndex >= 0);
        PartInstance preserved = split.Remaining.Parts[shroudIndex];
        Assert.Equal(0, preserved.ParentIndex); // 新的分离环下标 = 0
        Assert.Equal(oldShroudBase, preserved.BaseOffset, 6);
        Assert.Equal(oldShroud.Definition.Length, preserved.Definition.Length, 6);
        Assert.Equal(oldShroud.Definition.Diameter, preserved.Definition.Diameter, 6);
        Assert.Equal(oldShroud.Definition.InnerDiameter, preserved.Definition.InnerDiameter, 6);
        Assert.Equal(5, split.RemainingOldIndices[shroudIndex]); // 映射回旧下标（分级继承用）
    }

    [Fact]
    public void VabCraft_ExposesSameInterstagePreview()
    {
        VabCraft craft = VabCraft.FromLayout(EngineAboveDecouplerLayout());
        IReadOnlyList<VabInterstagePlacement> shrouds = craft.GetInterstages();

        Assert.Single(shrouds);
        VabInterstagePlacement shroud = shrouds[0];
        Assert.Equal(1.50, shroud.OuterRadius, 6);
        Assert.Equal(1.22, shroud.InnerRadius, 6);
        Assert.Equal(2.4, shroud.Length, 6);

        // 空 VAB / 无"发动机紧贴分离环"的布局没有级间段。
        Assert.Empty(VabCraft.FromLayout(new List<CraftPart>
        {
            Part("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
        }).GetInterstages());
    }

    [Fact]
    public void ShroudRing_CollidesWithOtherVessel_AtOuterRadius()
    {
        VesselAssembly assemblyA = VesselAssembly.FromLayout("engine-above-decoupler", EngineAboveDecouplerLayout());
        var singleTank = new List<CraftPart>
        {
            Part("tsp-tank-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
        };
        VesselAssembly assemblyB = VesselAssembly.FromLayout("tank", singleTank);

        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(new OrbitalElements(tulth.Radius + 200_000.0, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter);
        OrbitState state = orbit.StateAt(0.0);

        var a = new Vessel("a", "Shroud", tulth, orbit, assemblyA, assemblyA.PropellantCapacity);
        a.AttitudePhysicsEnabled = true;
        a.AlignThrustAxis(state.Velocity.Normalized);
        var b = new Vessel("b", "Tank", tulth, orbit, assemblyB, assemblyB.PropellantCapacity);
        b.AttitudePhysicsEnabled = true;
        b.AlignThrustAxis(state.Velocity.Normalized);

        PartInstance shroud = assemblyA.Parts[^1];
        Quat orientation = a.Attitude.Orientation;
        Double3 lateral = orientation.Rotate(Double3.UnitX);
        Double3 axis = orientation.Rotate(Double3.UnitY);

        // 把 B（半径 1.5 m 的单贮箱）放到罩子侧壁正中高度：中心距 3.10 m（罩外半径 1.5 + 贮箱半径 1.5 + 0.10 间隙），
        // 以 2 m/s 横向靠拢。
        double shroudCenterY = shroud.BaseOffset + (shroud.Definition.Length * 0.5);
        Double3 shroudCenterLocal = new Double3(shroud.OffsetX, shroudCenterY, shroud.OffsetZ) - a.CenterOfMassLocal;
        Double3 aCenter = a.PositionAt(0.0);
        b.SetOrbitStateForTest(tulth, 0.0,
            aCenter + orientation.Rotate(shroudCenterLocal) + lateral * 3.10 - axis * 0.0,
            state.Velocity - lateral * 2.0);

        using var world = new VesselCollisionWorld(tulth, a.PositionAt(0.0), 0.0);
        Assert.True(world.AddVessel(a, 0.0));
        Assert.True(world.AddVessel(b, 0.0));

        world.AdvanceTo(0.8);
        Assert.True(world.ContactFrames > 0, "接近罩子外壁应发生碰撞");

        // 碰撞停在罩子外径处（1.5 + 1.5 = 3.0 m 左右），而不是穿透进罩内。
        Double3 delta = b.PositionAt(world.Time) - a.PositionAt(world.Time);
        double radial = Math.Abs(Double3.Dot(delta, lateral));
        Assert.True(radial > 2.95, $"贮箱不应穿过级间段罩壁：radial={radial:F3}m");
    }
}
