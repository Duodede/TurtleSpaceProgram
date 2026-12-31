using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TSP.Core.Editor;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// KSP 风格分级：默认级号按零件树推导、按空格逐级激活（发动机启动 / 分离环启动）、
/// 未激活发动机不产生推力、VAB 可调级、存档保留级号。
/// </summary>
public class StagingTests
{
    private const double ParkingRadius = 6_571_000.0;

    private static CraftPart Part(string id, int parent, PartAttachKind attach, double x, double y, double z, int stage = -1) =>
        new(id, parent, attach, x, y, z, stage);

    /// <summary>
    /// 两级串联：上面级（控制舱 + 贮箱 + 发动机）在上，分离环在下，下面级（贮箱 + 发动机）在下。
    /// 索引：0 控制舱、1 分离环、2 下贮箱、3 下发动机、4 上贮箱、5 上发动机。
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

    /// <summary>芯级 + 侧挂助推器（单个侧分离器 + 侧挂贮箱 + 侧挂发动机）。</summary>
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
    public void AutoStaging_TwoStageStack_EngineBelowFirst_DecouplerWithUpperEngine()
    {
        VesselAssembly assembly = VesselAssembly.FromLayout("two-stage", TwoStageLayout());

        // 下发动机最先（stage 0）；分离环和上发动机一起在下一级（stage 1）。
        Assert.Equal(0, assembly.Parts[3].Stage);
        Assert.Equal(1, assembly.Parts[1].Stage);
        Assert.Equal(1, assembly.Parts[5].Stage);
        Assert.Equal(-1, assembly.Parts[0].Stage);

        VesselStaging staging = VesselStaging.FromAssembly(assembly);
        Assert.Equal(2, staging.StageCount);

        Assert.Single(staging.Stages[0].Actions);
        Assert.Equal(StageActionKind.Engine, staging.Stages[0].Actions[0].Kind);
        Assert.Equal(3, staging.Stages[0].Actions[0].PartIndex);

        Assert.Equal(2, staging.Stages[1].Actions.Count);
        Assert.Contains(staging.Stages[1].Actions, a => a.Kind == StageActionKind.Decoupler && a.PartIndex == 1);
        Assert.Contains(staging.Stages[1].Actions, a => a.Kind == StageActionKind.Engine && a.PartIndex == 5);
    }

    [Fact]
    public void AutoStaging_RadialBooster_BoosterIgnitesFirst_DecouplerAndCoreSecond()
    {
        VesselAssembly assembly = VesselAssembly.FromLayout("radial", RadialBoosterLayout());
        VesselStaging staging = VesselStaging.FromAssembly(assembly);

        Assert.Equal(2, staging.StageCount);
        Assert.Single(staging.Stages[0].Actions);
        Assert.Equal(5, staging.Stages[0].Actions[0].PartIndex); // 助推器发动机
        Assert.Equal(StageActionKind.Engine, staging.Stages[0].Actions[0].Kind);

        Assert.Equal(2, staging.Stages[1].Actions.Count);
        Assert.Contains(staging.Stages[1].Actions, a => a.PartIndex == 2 && a.Kind == StageActionKind.Engine); // 芯级发动机
        Assert.Contains(staging.Stages[1].Actions, a => a.PartIndex == 3 && a.Kind == StageActionKind.Decoupler); // 侧分离器
    }

    private static (StarSystem System, Vessel Vessel, VesselAssembly Assembly) StagedFlight()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter);
        VesselAssembly assembly = VesselAssembly.FromLayout("two-stage", TwoStageLayout());
        var vessel = new Vessel("s2", "Staged", tulth, orbit, assembly, assembly.PropellantCapacity,
            VesselStaging.FromAssembly(assembly));
        vessel.AttitudePhysicsEnabled = true;
        vessel.AlignThrustAxis(orbit.StateAt(0.0).Velocity.Normalized);
        return (system, vessel, assembly);
    }

    private static void Run(StarSystem system, Vessel vessel, ref double clock, double seconds, double dt = 0.1)
    {
        int steps = (int)Math.Round(seconds / dt);
        for (int i = 0; i < steps; i++)
        {
            clock += dt;
            vessel.SyncTo(system, clock);
        }
    }

    [Fact]
    public void StagedVessel_EnginesInactiveUntilStageFired_ThenCanBurn()
    {
        (StarSystem system, Vessel vessel, _) = StagedFlight();

        // 还没按空格：发动机未激活，推油门也不会点火/耗推进剂。
        Assert.True(vessel.HasNextStage);
        Assert.False(vessel.IsEngineActive(3));
        Assert.Equal(0.0, vessel.Thrust, 6);
        double propellantBefore = vessel.PropellantMass;
        vessel.Control.Throttle = 1.0;
        double clock = 0.0;
        Run(system, vessel, ref clock, 2.0);
        Assert.Equal(BurnPhase.Idle, vessel.BurnPhase);
        Assert.Equal(propellantBefore, vessel.PropellantMass, 9);

        // 按空格（第一级）：下发动机激活，开始点火烧推进剂。
        IReadOnlyList<StageAction> first = vessel.ActivateNextStage();
        Assert.Single(first);
        Assert.Equal(StageActionKind.Engine, first[0].Kind);
        Assert.Equal(3, first[0].PartIndex);
        Assert.True(vessel.IsEngineActive(3));
        Assert.False(vessel.IsEngineActive(5));
        Assert.False(vessel.IsDecouplerFired(1));
        Assert.Equal(60_000.0, vessel.Thrust, 3);

        Run(system, vessel, ref clock, 2.0);
        Assert.True(vessel.IsManualThrusting, "激活第一级发动机后压油门应开始点火");
        Assert.True(vessel.PropellantMass < propellantBefore - 0.5,
            $"第一级点火应消耗推进剂：{propellantBefore:F2} → {vessel.PropellantMass:F2}");

        // 第二级：分离环触发 + 上发动机激活。
        IReadOnlyList<StageAction> second = vessel.ActivateNextStage();
        Assert.Equal(2, second.Count);
        Assert.Contains(second, a => a.Kind == StageActionKind.Decoupler && a.PartIndex == 1);
        Assert.Contains(second, a => a.Kind == StageActionKind.Engine && a.PartIndex == 5);
        Assert.True(vessel.IsDecouplerFired(1));
        Assert.True(vessel.IsEngineActive(5));
        Assert.Equal(120_000.0, vessel.Thrust, 3);
        Assert.False(vessel.HasNextStage);
        Assert.Empty(vessel.ActivateNextStage());
    }

    [Fact]
    public void LegacyVesselWithoutStaging_EnginesActiveImmediately()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter);
        VesselAssembly assembly = VesselAssembly.FromLayout("two-stage", TwoStageLayout());
        var vessel = new Vessel("legacy", "Legacy", tulth, orbit, assembly, assembly.PropellantCapacity);

        Assert.Null(vessel.Staging);
        Assert.True(vessel.IsEngineActive(3));
        Assert.Equal(120_000.0, vessel.Thrust, 3);
        Assert.False(vessel.HasNextStage);
        Assert.Empty(vessel.ActivateNextStage());
    }

    [Fact]
    public void CraftFile_StageRoundTrip_AndLegacyAutoDerivation()
    {
        string path = Path.Combine(Path.GetTempPath(), $"tsp-stage-test-{Guid.NewGuid():N}.craft");
        try
        {
            // 显式改了分级：下发动机推到 stage 1，分离环提前到 stage 0。
            List<CraftPart> layout = TwoStageLayout();
            for (int i = 0; i < layout.Count; i++)
            {
                if (i is 1 or 3 or 5)
                    layout[i] = layout[i] with { Stage = i == 3 ? 1 : 0 };
            }

            VesselCraftFile.Save(path, "Staged", layout);
            (_, List<CraftPart> loaded) = VesselCraftFile.Load(path);
            Assert.Equal(0, loaded[1].Stage);
            Assert.Equal(1, loaded[3].Stage);
            Assert.Equal(0, loaded[5].Stage);
            Assert.Equal(-1, loaded[0].Stage);

            VesselAssembly assembly = VesselAssembly.FromLayout("loaded", loaded);
            VesselStaging staging = VesselStaging.FromAssembly(assembly);
            Assert.Equal(2, staging.StageCount);
            // stage 0：分离环 + 上发动机（由显式值决定，而不是默认推导）
            Assert.Contains(staging.Stages[0].Actions, a => a.Kind == StageActionKind.Decoupler && a.PartIndex == 1);
            Assert.Contains(staging.Stages[0].Actions, a => a.Kind == StageActionKind.Engine && a.PartIndex == 5);
            // stage 1：下发动机
            Assert.Single(staging.Stages[1].Actions);
            Assert.Equal(3, staging.Stages[1].Actions[0].PartIndex);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }

        // 旧存档（没有 stage 字段）：仍按树自动推导。
        string legacyPath = Path.Combine(Path.GetTempPath(), $"tsp-stage-legacy-{Guid.NewGuid():N}.craft");
        try
        {
            VesselCraftFile.Save(legacyPath, "Legacy", TwoStageLayout());
            VesselAssembly legacy = VesselCraftFile.LoadAssembly(legacyPath);
            Assert.Equal(0, legacy.Parts[3].Stage);
            Assert.Equal(1, legacy.Parts[1].Stage);
            Assert.Equal(1, legacy.Parts[5].Stage);
        }
        finally
        {
            if (File.Exists(legacyPath)) File.Delete(legacyPath);
        }
    }

    [Fact]
    public void VabCraft_StageGroups_AdjustBetweenStages_AndPersists()
    {
        VabCraft craft = VabCraft.FromLayout(TwoStageLayout());

        IReadOnlyList<VabStageGroup> groups = craft.GetStageGroups();
        Assert.Equal(2, groups.Count);
        Assert.Single(groups[0].Actions);
        Assert.Equal(3, groups[0].Actions[0].PartIndex);
        Assert.Equal(2, groups[1].Actions.Count);

        // 把上发动机（part 5，当前 stage 1）往下调到 stage 0：与下发动机同一级、分离环单独留 stage 1。
        Assert.True(craft.MovePartStage(5, -1));
        groups = craft.GetStageGroups();
        Assert.Equal(2, groups.Count);
        Assert.Equal(2, groups[0].Actions.Count);
        Assert.Contains(groups[0].Actions, a => a.PartIndex == 3 && a.Kind == StageActionKind.Engine);
        Assert.Contains(groups[0].Actions, a => a.PartIndex == 5 && a.Kind == StageActionKind.Engine);
        Assert.Single(groups[1].Actions);
        Assert.Equal(1, groups[1].Actions[0].PartIndex);
        Assert.Equal(StageActionKind.Decoupler, groups[1].Actions[0].Kind);

        // 再把它调回 stage 1（移走空级等行为）。
        Assert.True(craft.MovePartStage(3, 1));
        groups = craft.GetStageGroups();
        // 原本 stage0 里只剩发动机 5，移走发动机 3 到 stage1 后：stage0=[5], stage1=[1,3]
        Assert.Equal(2, groups.Count);
        Assert.Single(groups[0].Actions);
        Assert.Equal(5, groups[0].Actions[0].PartIndex);

        // 导出的 layout 带显式 stage，存盘/读盘保持。
        List<CraftPart> exported = craft.ExportLayout();
        Assert.Equal(0, exported[5].Stage);
        Assert.Equal(1, exported[1].Stage);
        Assert.Equal(1, exported[3].Stage);

        string path = Path.Combine(Path.GetTempPath(), $"tsp-stage-vab-{Guid.NewGuid():N}.craft");
        try
        {
            craft.SaveCraft(path, "VabStaged");
            var reloaded = new VabCraft();
            reloaded.LoadCraft(path);
            IReadOnlyList<VabStageGroup> groups2 = reloaded.GetStageGroups();
            Assert.Equal(2, groups2.Count);
            Assert.Single(groups2[0].Actions);
            Assert.Equal(5, groups2[0].Actions[0].PartIndex);
            Assert.Equal(2, groups2[1].Actions.Count);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
