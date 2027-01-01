using System.Collections.Generic;
using System.Linq;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 飞行视图部件右键菜单的 Core 部分：射线拾取单件（轴向圆柱）与模块信息描述。
/// </summary>
public class PartInspectTests
{
    [Fact]
    public void 侧面射线命中指定高度的贮箱()
    {
        VesselAssembly assembly = VesselAssembly.Stack("pick", PartCatalog.Engine, PartCatalog.Tank, PartCatalog.Control);
        PartInstance tank = assembly.Parts[1];

        int picked = PartPicker.Pick(
            assembly,
            new Double3(10.0, tank.CenterOffset, 0.0),
            new Double3(-1.0, 0.0, 0.0),
            out double distance);

        Assert.Equal(1, picked);
        Assert.True(distance > 8.0 && distance < 9.0, $"距离应停在贮箱外壁（半径 1.5）：{distance:F3}");
    }

    [Fact]
    public void 从下方沿轴线命中发动机且从上方命中顶部零件()
    {
        VesselAssembly assembly = VesselAssembly.Stack("pick", PartCatalog.Engine, PartCatalog.Tank, PartCatalog.Control);

        int fromBottom = PartPicker.Pick(assembly, new Double3(0.0, -5.0, 0.0), new Double3(0.0, 1.0, 0.0), out _);
        Assert.Equal(0, fromBottom);

        int fromTop = PartPicker.Pick(assembly, new Double3(0.0, 100.0, 0.0), new Double3(0.0, -1.0, 0.0), out _);
        Assert.Equal(assembly.Parts.Count - 1, fromTop);
    }

    [Fact]
    public void 射线未命中任何零件返回负一()
    {
        VesselAssembly assembly = VesselAssembly.Stack("pick", PartCatalog.Engine, PartCatalog.Tank, PartCatalog.Control);
        int picked = PartPicker.Pick(assembly, new Double3(10.0, 5.0, 0.0), new Double3(1.0, 0.0, 0.0), out double distance);
        Assert.Equal(-1, picked);
        Assert.True(double.IsPositiveInfinity(distance));
    }

    [Fact]
    public void 侧贴零件按横向偏移命中最近的侧挂件()
    {
        var layout = new List<CraftPart>
        {
            new("tsp-tank-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            new("tsp-tank-3m", 0, PartAttachKind.Surface, 3.02, 0.0, 0.0),
        };
        VesselAssembly assembly = VesselAssembly.FromLayout("side-pick", layout);
        Assert.Equal(2, assembly.Parts.Count);

        int picked = PartPicker.Pick(assembly, new Double3(20.0, 0.0, 0.0), new Double3(-1.0, 0.0, 0.0), out _);
        Assert.Equal(1, picked);
    }

    [Fact]
    public void 模块信息含发动机贮箱与热控参数()
    {
        VesselAssembly assembly = VesselAssembly.Stack("info", PartCatalog.Engine, PartCatalog.Tank, PartCatalog.Control);

        PartInspection engine = PartInspector.Inspect(assembly, 0);
        Assert.Equal("tsp-engine-3m", engine.PartId);
        PartModuleDescription engineModule = Assert.Single(engine.Modules, m => m.Title == PartInspector.EngineTitle);
        Assert.Contains(engineModule.Fields, f => f.Label == "Thrust" && f.Value.Contains("60.0"));
        Assert.Contains(engineModule.Fields, f => f.Label == "Isp" && f.Value.Contains("1630"));
        Assert.Contains(engine.Modules, m => m.Title == PartInspector.ThermalTitle);

        PartInspection tank = PartInspector.Inspect(assembly, 1);
        PartModuleDescription tankModule = Assert.Single(tank.Modules, m => m.Title == PartInspector.TankTitle);
        Assert.Contains(tankModule.Fields, f => f.Label == "Capacity" && f.Value.Contains("1500"));

        PartInspection control = PartInspector.Inspect(assembly, 2);
        Assert.Contains(control.Modules, m => m.Title == PartInspector.CommandTitle);
        PartModuleDescription wheel = Assert.Single(control.Modules, m => m.Title == PartInspector.ReactionWheelTitle);
        Assert.Contains(wheel.Fields, f => f.Label == "Torque" && f.Value.Contains("40000"));
    }

    [Fact]
    public void 贮箱配置按液氢液氧一比六拆分容量()
    {
        TankModule tank = Assert.Single(PartCatalog.Tank.Modules.OfType<TankModule>());
        Assert.Equal(1500.0, tank.Capacity, 6);
        Assert.Equal(2, tank.Propellant.Count);
        Assert.Equal(1500.0 / 7.0, tank.Propellant[0].Mass, 5);
        Assert.Equal(9000.0 / 7.0, tank.Propellant[1].Mass, 5);
        Assert.Equal(ResourceType.LiquidHydrogen, tank.Propellant[0].Type);
        Assert.Equal(ResourceType.LiquidOxygen, tank.Propellant[1].Type);
    }

    [Fact]
    public void 资源按混合比和各贮箱存量比例消耗且部分加注保持比例()
    {
        VesselAssembly assembly = VesselAssembly.Stack("res", PartCatalog.Tank, PartCatalog.Tank);
        var full = new VesselResources(assembly, 3000.0);
        Assert.Equal(3000.0, full.TotalAmount, 6);
        Assert.Equal(3000.0 / 7.0, full.TotalAmountOf(ResourceType.LiquidHydrogen), 5);
        Assert.Equal(18000.0 / 7.0, full.TotalAmountOf(ResourceType.LiquidOxygen), 5);

        double consumed = full.Consume(300.0);
        Assert.Equal(300.0, consumed, 6);
        Assert.Equal(2700.0, full.TotalAmount, 6);

        // 两个贮箱同比例扣减，液氢:液氧仍为 1:6。
        double lh2Part0 = full.AmountOf(0, ResourceType.LiquidHydrogen);
        double lh2Part1 = full.AmountOf(1, ResourceType.LiquidHydrogen);
        Assert.Equal(lh2Part0, lh2Part1, 6);
        Assert.Equal(1.0 / 7.0, full.TotalAmountOf(ResourceType.LiquidHydrogen) / full.TotalAmount, 6);
        Assert.Equal(full.CapacityOf(0, ResourceType.LiquidOxygen) * 0.9,
            full.AmountOf(0, ResourceType.LiquidOxygen), 5);

        var half = new VesselResources(assembly, 1500.0);
        Assert.Equal(1500.0 / 7.0, half.TotalAmountOf(ResourceType.LiquidHydrogen), 2);
        Assert.Equal(9000.0 / 7.0, half.TotalAmountOf(ResourceType.LiquidOxygen), 2);
    }

    [Fact]
    public void 脉冲点火扣推进剂同步资源存量()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(new OrbitalElements(6_571_000.0, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter);
        VesselAssembly assembly = VesselAssembly.Default();
        var vessel = new Vessel("res-vessel", "Resource Test", tulth, orbit, assembly, assembly.PropellantCapacity);
        Assert.NotNull(vessel.Resources);

        double before = vessel.PropellantMass;
        Double3 prograde = orbit.StateAt(0.0).Velocity.Normalized;
        vessel.ApplyImpulse(0.0, prograde * 100.0);

        Assert.True(vessel.PropellantMass < before - 1.0);
        Assert.Equal(vessel.PropellantMass, vessel.Resources!.TotalAmount, 5);
        Assert.Equal(1.0 / 7.0,
            vessel.Resources.TotalAmountOf(ResourceType.LiquidHydrogen) / vessel.PropellantMass, 5);

        PartInspection tankInfo = PartInspector.Inspect(assembly, 1, vessel);
        Assert.Equal(2, tankInfo.Resources.Count);
        Assert.Equal(ResourceType.LiquidHydrogen, tankInfo.Resources[0].Type);
        Assert.Equal(ResourceType.LiquidOxygen, tankInfo.Resources[1].Type);
        Assert.Equal(vessel.PropellantMass, tankInfo.Resources[0].Amount + tankInfo.Resources[1].Amount, 4);
        Assert.True(tankInfo.Resources[0].Amount < tankInfo.Resources[0].Capacity);
    }

    [Fact]
    public void 运行态在传了飞船时给出激活与触发标记()
    {
        VesselAssembly assembly = VesselAssembly.FromLayout("runtime", new List<CraftPart>
        {
            new("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            new("tsp-separator-3m", 0, PartAttachKind.StackBottom, 0.0, -0.85, 0.0),
            new("tsp-tank-3m", 1, PartAttachKind.StackBottom, 0.0, -4.2, 0.0),
            new("tsp-engine-3m", 2, PartAttachKind.StackBottom, 0.0, -8.4, 0.0),
        });
        int engineIndex = assembly.Parts
            .Select((part, index) => (part, index))
            .First(pair => pair.part.Definition.Modules.Any(m => m is EngineModule))
            .index;
        int decouplerIndex = assembly.Parts
            .Select((part, index) => (part, index))
            .First(pair => pair.part.Definition.Modules.Any(m => m is DecouplerModule))
            .index;

        PartInspection before = PartInspector.Inspect(assembly, engineIndex);
        Assert.DoesNotContain(before.Modules.Single(m => m.Title == PartInspector.EngineTitle).Fields,
            f => f.Label == "Active");

        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(new OrbitalElements(6_571_000.0, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter);
        var vessel = new Vessel("runtime-test", "Runtime", tulth, orbit, assembly, assembly.PropellantCapacity,
            VesselStaging.FromAssembly(assembly));
        PartInspection engineInactive = PartInspector.Inspect(assembly, engineIndex, vessel);
        Assert.Contains(engineInactive.Modules.Single(m => m.Title == PartInspector.EngineTitle).Fields,
            f => f.Label == "Active" && f.Value == "no");

        for (int guard = 0; guard < 8 && !vessel.IsEngineActive(engineIndex) && vessel.HasNextStage; guard++)
            vessel.ActivateNextStage();

        PartInspection engineActive = PartInspector.Inspect(assembly, engineIndex, vessel);
        Assert.Contains(engineActive.Modules.Single(m => m.Title == PartInspector.EngineTitle).Fields,
            f => f.Label == "Active" && f.Value == "yes");
        PartInspection decoupler = PartInspector.Inspect(assembly, decouplerIndex, vessel);
        Assert.Contains(decoupler.Modules.Single(m => m.Title == PartInspector.DecouplerTitle).Fields,
            f => f.Label == "Fired");
    }

    private static VesselAssembly TwoStageIsolationAssembly()
    {
        var layout = new List<CraftPart>
        {
            new("tsp-control-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            new("tsp-separator-3m", 0, PartAttachKind.StackBottom, 0.0, -0.85, 0.0),
            new("tsp-tank-3m", 1, PartAttachKind.StackBottom, 0.0, -4.2, 0.0),
            new("tsp-engine-3m", 2, PartAttachKind.StackBottom, 0.0, -8.4, 0.0),
            new("tsp-tank-3m", 0, PartAttachKind.StackTop, 0.0, 4.2, 0.0),
            new("tsp-engine-3m", 4, PartAttachKind.StackTop, 0.0, 8.4, 0.0),
        };
        return VesselAssembly.FromLayout("isolation", layout);
    }

    [Fact]
    public void 分离器把上下两部分切成独立资源段且抽取不跨段()
    {
        VesselAssembly assembly = TwoStageIsolationAssembly();
        var resources = new VesselResources(assembly, assembly.PropellantCapacity);

        int decoupler = 1;
        int lowerTank = 2;
        int lowerEngine = 3;
        int upperTank = 4;
        int upperEngine = 5;

        Assert.Equal(-1, resources.SegmentOf(decoupler));
        Assert.Equal(resources.SegmentOf(lowerTank), resources.SegmentOf(lowerEngine));
        Assert.Equal(resources.SegmentOf(upperTank), resources.SegmentOf(upperEngine));
        Assert.NotEqual(resources.SegmentOf(lowerTank), resources.SegmentOf(upperTank));
        Assert.True(resources.SegmentCount >= 2);

        int upperSegment = resources.SegmentOf(upperTank);
        int lowerSegment = resources.SegmentOf(lowerTank);
        Assert.Equal(1500.0, resources.TotalAmountInSegment(upperSegment), 3);
        Assert.Equal(1500.0, resources.TotalAmountInSegment(lowerSegment), 3);

        double consumed = resources.ConsumeInSegment(upperSegment, 1495.0);
        Assert.Equal(1495.0, consumed, 3);
        Assert.Equal(5.0, resources.TotalAmountInSegment(upperSegment), 3);
        Assert.Equal(1500.0, resources.TotalAmountInSegment(lowerSegment), 3);
        Assert.Equal(1505.0, resources.TotalAmount, 3);

        // 上段烧光后下段不受影响。
        double rest = resources.ConsumeInSegment(upperSegment, 100.0);
        Assert.Equal(5.0, rest, 3);
        Assert.Equal(0.0, resources.TotalAmountInSegment(upperSegment), 6);
        Assert.Equal(1500.0, resources.TotalAmountInSegment(lowerSegment), 3);
    }

    [Fact]
    public void 上段没油时上发动机不产生推力下发动机照常()
    {
        VesselAssembly assembly = TwoStageIsolationAssembly();
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(new OrbitalElements(6_571_000.0, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter);
        var vessel = new Vessel("isolation", "Isolation", tulth, orbit, assembly, assembly.PropellantCapacity,
            VesselStaging.FromAssembly(assembly));

        vessel.ActivateNextStage(); // 下发动机
        vessel.ActivateNextStage(); // 分离环 + 上发动机（两侧都激活）
        int lowerEngine = 3;
        int upperEngine = 5;
        Assert.True(vessel.IsEngineActive(lowerEngine));
        Assert.True(vessel.IsEngineActive(upperEngine));
        Assert.Equal(120_000.0, vessel.Thrust, 3);

        int upperSegment = vessel.Resources!.SegmentOf(upperEngine);
        vessel.Resources.ConsumeInSegment(upperSegment, 1499.0);
        Assert.True(vessel.IsEngineFed(upperEngine));
        Assert.Equal(120_000.0, vessel.Thrust, 3);

        vessel.Resources.ConsumeInSegment(upperSegment, 10.0);
        Assert.False(vessel.IsEngineFed(upperEngine));
        Assert.True(vessel.IsEngineFed(lowerEngine));
        Assert.Equal(60_000.0, vessel.Thrust, 3);
        Assert.Equal(60_000.0 / (1630.0 * 9.80665), vessel.MassFlowRate, 4);
    }

    [Fact]
    public void 电能是控制模块与电池的资源且不计入推进剂()
    {
        VesselAssembly assembly = VesselAssembly.Stack("ec",
            PartCatalog.Control, PartCatalog.Require("tsp-battery-3m"));
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(new OrbitalElements(6_571_000.0, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter);
        var vessel = new Vessel("ec", "EC Test", tulth, orbit, assembly, 0.0);

        Assert.Equal(0.0, vessel.PropellantMass, 6);
        Assert.NotNull(vessel.Resources);
        Assert.Equal(0.0, vessel.Resources!.TotalAmount, 6);
        Assert.Equal(4100.0, vessel.Resources.TotalCapacityOf(ResourceType.ElectricCharge), 3);
        Assert.Equal(4100.0, vessel.Resources.TotalAmountOf(ResourceType.ElectricCharge), 3);

        PartInspection control = PartInspector.Inspect(assembly, 0, vessel);
        PartResourceState controlEc = Assert.Single(control.Resources, r => r.Type == ResourceType.ElectricCharge);
        Assert.Equal(500.0, controlEc.Capacity, 3);
        Assert.Equal(500.0, controlEc.Amount, 3);
        Assert.Contains(control.Modules, m => m.Title == PartInspector.BatteryTitle);

        PartInspection battery = PartInspector.Inspect(assembly, 1, vessel);
        PartResourceState batteryEc = Assert.Single(battery.Resources, r => r.Type == ResourceType.ElectricCharge);
        Assert.Equal(3600.0, batteryEc.Capacity, 3);
        Assert.Equal(3600.0, batteryEc.Amount, 3);
    }

    [Fact]
    public void 分离时两半带走各自资源段的实际推进剂()
    {
        VesselAssembly assembly = TwoStageIsolationAssembly();
        var resources = new VesselResources(assembly, assembly.PropellantCapacity);
        int upperTank = 4;
        int upperSegment = resources.SegmentOf(upperTank);
        resources.ConsumeInSegment(upperSegment, 1500.0);

        SeparationResult? split = VesselSeparation.Split(assembly, resources.TotalAmount, decouplerPartIndex: 1, resources);
        Assert.NotNull(split);
        Assert.Equal(0.0, split!.DetachedPropellantMass, 5);
        Assert.Equal(1500.0, split.RemainingPropellantMass, 5);
    }

    [Fact]
    public void 动量轮动作时极少量扣电且不动不耗()
    {
        VesselAssembly assembly = VesselAssembly.Stack("wheel", PartCatalog.Control);
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(new OrbitalElements(6_571_000.0, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter);
        var vessel = new Vessel("wheel", "Wheel Test", tulth, orbit, assembly, 0.0);
        vessel.AttitudePhysicsEnabled = true;

        double before = vessel.Resources!.TotalAmountOf(ResourceType.ElectricCharge);
        Assert.Equal(500.0, before, 3);

        vessel.Control.Pitch = 1.0;
        for (int i = 0; i < 200; i++)
            vessel.StepAttitude(0.01);

        double after = vessel.Resources.TotalAmountOf(ResourceType.ElectricCharge);
        double used = before - after;
        Assert.True(used > 0.0, "姿控动作时动量轮应扣电");
        Assert.True(used < 1.0, $"只应极少量扣电，实际扣了 {used:F3} EC（2 s 满杆）");

        // 没有操纵输入 / 没在输出力矩时不耗电。
        vessel.Control.Pitch = 0.0;
        vessel.Sas = SasMode.Manual;
        double idleBefore = vessel.Resources.TotalAmountOf(ResourceType.ElectricCharge);
        for (int i = 0; i < 100; i++)
            vessel.StepAttitude(0.01);
        double idleAfter = vessel.Resources.TotalAmountOf(ResourceType.ElectricCharge);
        Assert.Equal(idleBefore, idleAfter, 9);
    }
}
