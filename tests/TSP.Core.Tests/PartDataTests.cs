using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TSP.Core.Data;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Rendering;
using TSP.Core.Vessels;
using Xunit;

namespace TSP.Core.Tests;

public class PartDataTests
{
    [Fact]
    public void 零件目录从cfg加载且顺序由sortOrder决定()
    {
        IReadOnlyList<PartDefinition> parts = PartCatalog.All();
        Assert.True(parts.Count >= 4);
        Assert.Equal("tsp-engine-3m", parts[0].Id);
        Assert.Equal("tsp-tank-3m", parts[1].Id);
        Assert.Equal("tsp-control-3m", parts[2].Id);
        Assert.Equal("tsp-nose-3m", parts[3].Id);
    }

    [Fact]
    public void 测试发动机比冲来自cfg且为1630秒()
    {
        PartDefinition engine = PartCatalog.Require("tsp-engine-3m");

        EngineModule? engineModule = null;
        foreach (PartModule module in engine.Modules)
            if (module is EngineModule typed) engineModule = typed;

        Assert.NotNull(engineModule);
        Assert.Equal(60_000.0, engineModule!.Thrust, 9);
        Assert.Equal(1630.0, engineModule.Isp, 9);
        Assert.Equal(1630.0 * EngineModule.StandardGravity, engineModule.ExhaustVelocity, 6);

        // 功能是模块化的：热防护也各自是 MODULE 块；当前发动机不配矢量摆动模块
        Assert.DoesNotContain(engine.Modules, m => m is GimbalModule);
        Assert.Contains(engine.Modules, m => m is ThermalModule);
        Assert.Equal(300.0, engine.DryMass, 9);
        Assert.Equal(2.4, engine.Length, 9);
        Assert.True(engine.Diameter > engine.TopDiameter);
    }

    [Fact]
    public void 其他零件的模块与热参数也来自cfg()
    {
        PartDefinition tank = PartCatalog.Require("tsp-tank-3m");
        PartDefinition control = PartCatalog.Require("tsp-control-3m");
        PartDefinition nose = PartCatalog.Require("tsp-nose-3m");

        Assert.Contains(tank.Modules, m => m is TankModule { Capacity: 1500.0 });
        Assert.Contains(control.Modules, m => m is CommandModule);
        Assert.Contains(control.Modules, m => m is ReactionWheelModule);
        // 当前没有 RCS 喷口零件：控制模块不挂 rcs 模块，开关 RCS 不改变姿控力矩。
        Assert.DoesNotContain(control.Modules, m => m is RcsModule);

        ThermalModule? noseThermal = null;
        foreach (PartModule module in nose.Modules)
            if (module is ThermalModule typed) noseThermal = typed;
        Assert.NotNull(noseThermal);
        Assert.True(noseThermal!.Thermal.IsAblative);
        Assert.Equal(18.0, noseThermal.Thermal.AblatorMassKg, 9);
        Assert.Equal(noseThermal.Thermal, nose.Thermal);
    }

    [Fact]
    public void 新增的电池动量轮与三种分离器来自cfg且排在原四件之后()
    {
        IReadOnlyList<PartDefinition> parts = PartCatalog.All();
        Assert.Equal(
            new[]
            {
                "tsp-engine-3m", "tsp-tank-3m", "tsp-control-3m", "tsp-nose-3m",
                "tsp-battery-3m", "tsp-reactionwheel-3m", "tsp-separator-3m",
                "tsp-hot-separator-3m", "tsp-side-separator-3m",
            },
            new List<string>(parts.Select(p => p.Id)));

        PartDefinition battery = PartCatalog.Require("tsp-battery-3m");
        Assert.Contains(battery.Modules, m => m is BatteryModule { Capacity: 3600.0 });
        Assert.Equal(3.0, battery.Diameter, 9);
        Assert.Equal(1.2, battery.Length, 9);

        PartDefinition wheel = PartCatalog.Require("tsp-reactionwheel-3m");
        Assert.Contains(wheel.Modules, m => m is ReactionWheelModule { Torque: 30000.0 });
        Assert.Equal(1.2, wheel.Length, 9);

        Assert.Equal(0.5, PartCatalog.Require("tsp-separator-3m").Length, 9);
        Assert.Equal(0.8, PartCatalog.Require("tsp-hot-separator-3m").Length, 9);

        PartDefinition side = PartCatalog.Require("tsp-side-separator-3m");
        Assert.Equal(0.6, side.Diameter, 9);
        Assert.Equal(0.9, side.Length, 9);
    }

    [Fact]
    public void ConfigNode解析支持注释嵌套与带引号的值()
    {
        const string text = """
            // 顶部注释
            PART
            {
                name = test-part   // 行尾注释
                displayName = "Test Part With Spaces"
                # 井号注释
                MODULE
                {
                    name = tank
                    capacity = 123.5
                }
            }
            """;

        ConfigNode part = ConfigNode.ParseSingle(text);
        Assert.Equal("PART", part.Name);
        Assert.Equal("test-part", part.GetString("name"));
        Assert.Equal("Test Part With Spaces", part.GetString("displayName"));
        ConfigNode module = part.RequireChild("MODULE", "test");
        Assert.Equal("tank", module.GetString("name"));
        Assert.Equal(123.5, module.GetDouble("capacity"), 9);

        // 往返序列化保持结构
        ConfigNode reparsed = ConfigNode.ParseSingle(part.ToText());
        Assert.Equal("test-part", reparsed.GetString("name"));
        Assert.Equal("tank", reparsed.RequireChild("MODULE", "reparse").GetString("name"));
    }

    [Fact]
    public void 树状装配体保留父子关系与侧贴偏移()
    {
        // 发动机在根，贮箱侧贴在 +X 3.02 m 处（同一高度）
        CraftPart[] layout =
        [
            new("tsp-engine-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            new("tsp-tank-3m", 0, PartAttachKind.Surface, 3.02, 0.0, 0.0),
        ];

        VesselAssembly assembly = VesselAssembly.FromLayout("Side-1", layout);

        Assert.Equal(2, assembly.Parts.Count);
        Assert.Equal(-1, assembly.Parts[0].ParentIndex);
        Assert.Equal(PartAttachKind.Root, assembly.Parts[0].Attach);
        Assert.Equal(0, assembly.Parts[1].ParentIndex);
        Assert.Equal(PartAttachKind.Surface, assembly.Parts[1].Attach);
        Assert.Equal(3.02, assembly.Parts[1].OffsetX, 9);
        Assert.Equal(0.0, assembly.Parts[1].OffsetZ, 9);

        // 原点取整船最低点（贮箱底面）：两件中心都在 y = 3.0
        Assert.Equal(3.0, assembly.Parts[0].CenterOffset, 9);
        Assert.Equal(3.0, assembly.Parts[1].CenterOffset, 9);
        Assert.Equal(6.0, assembly.Length, 9);

        // 干质心被侧贴的贮箱拉向 +X（1200×3.02 / 1500）
        Assert.Equal(1200.0 * 3.02 / 1500.0, assembly.CenterOfMassPosition.X, 6);
        Assert.Equal(3.0, assembly.CenterOfMassHeight, 9);

        MassProperties wet = MassProperties.FromAssembly(assembly, assembly.PropellantCapacity);
        Assert.True(wet.CenterOfMassLocal.X > 2.0);
        Assert.True(wet.Inertia.Axial > 0.0);
        Assert.True(wet.Inertia.Transverse > 0.0);

        // 落地接触点与网格都包含横向偏移（接触点相对湿质心，所以减去质心 X 偏移）
        Double3[] contacts = LandingGear.Build(assembly, 0.0);
        double maxX = double.NegativeInfinity;
        foreach (Double3 point in contacts) maxX = Math.Max(maxX, point.X);
        double expectedContactMaxX = 3.02 - assembly.CenterOfMassPosition.X + 1.5;
        Assert.Equal(expectedContactMaxX, maxX, 6);

        MeshData[] meshes = assembly.BuildMeshes(segments: 8);
        Assert.Equal(2, meshes.Length);
        double meshMaxX = double.NegativeInfinity;
        foreach (MeshData mesh in meshes)
            foreach (MeshVertex vertex in mesh.Vertices)
                meshMaxX = Math.Max(meshMaxX, vertex.Position.X);
        Assert.True(meshMaxX > 4.0, $"侧贴贮箱网格应出现在 +X 侧，实际 maxX={meshMaxX:F2}");
    }

    [Fact]
    public void 堆叠装配体仍是标准链且统计量一致()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        Assert.Equal(4, assembly.Parts.Count);
        Assert.Equal(-1, assembly.Parts[0].ParentIndex);
        for (int i = 1; i < assembly.Parts.Count; i++)
        {
            Assert.Equal(i - 1, assembly.Parts[i].ParentIndex);
            Assert.Equal(PartAttachKind.StackTop, assembly.Parts[i].Attach);
        }

        Assert.Equal(13.2, assembly.Length, 6);
        Assert.Equal(60_000.0, assembly.Thrust, 6);
        Assert.Equal(1630.0 * 9.80665, assembly.ExhaustVelocity, 3);
    }

    [Fact]
    public void craft文件可保存读取并生成同构装配体()
    {
        var layout = new List<CraftPart>
        {
            new("tsp-engine-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            new("tsp-tank-3m", 0, PartAttachKind.StackTop, 0.0, 4.2, 0.0),
            new("tsp-control-3m", 1, PartAttachKind.StackTop, 0.0, 7.8, 0.0),
            new("tsp-nose-3m", 2, PartAttachKind.Surface, 3.02, 7.8, 0.0),
        };

        string path = Path.Combine(Path.GetTempPath(), $"tsp-craft-test-{Guid.NewGuid():N}.craft");
        try
        {
            VesselCraftFile.Save(path, "Tulsat-Test", layout);
            (string name, List<CraftPart> loaded) = VesselCraftFile.Load(path);
            Assert.Equal("Tulsat-Test", name);
            Assert.Equal(layout.Count, loaded.Count);
            for (int i = 0; i < layout.Count; i++)
                Assert.Equal(layout[i], loaded[i]);

            VesselAssembly assembly = VesselCraftFile.LoadAssembly(path);
            Assert.Equal(4, assembly.Parts.Count);
            Assert.Equal(3.02, assembly.Parts[3].OffsetX, 9);
            Assert.Equal(PartAttachKind.Surface, assembly.Parts[3].Attach);
            Assert.Equal(2, assembly.Parts[3].ParentIndex);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
