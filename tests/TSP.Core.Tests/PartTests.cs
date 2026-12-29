using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Rendering;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

public class PartTests
{
    [Fact]
    public void 标准装配体的参数与手工值一致()
    {
        VesselAssembly assembly = VesselAssembly.Default();

        // 发动机 300 + 贮箱 1200 + 控制模块 500 + 头锥 80
        Assert.Equal(2_080.0, assembly.DryMass, 6);
        Assert.Equal(1_500.0, assembly.PropellantCapacity, 6);
        Assert.Equal(60_000.0, assembly.Thrust, 6);

        // ve = Isp · g0 = 1630 × 9.80665（测试发动机数据在 data/parts/engine.cfg）
        Assert.Equal(1630.0 * 9.80665, assembly.ExhaustVelocity, 3);

        // 2.4 + 6.0 + 1.2 + 3.6
        Assert.Equal(13.2, assembly.Length, 6);
    }

    [Fact]
    public void 发动机是底面朝外的倒锥()
    {
        PartDefinition engine = PartCatalog.Engine;

        // 喷管是喇叭口：大端（喷管出口）朝外，小端接贮箱。
        // 写成上大下小就变成了头锥——那是整流罩的形状。
        Assert.True(engine.Diameter > engine.TopDiameter,
            $"发动机应是倒锥：底面 {engine.Diameter} 应大于顶面 {engine.TopDiameter}");
    }

    [Fact]
    public void 零件从下往上依次相接()
    {
        VesselAssembly assembly = VesselAssembly.Default();

        Assert.Equal(4, assembly.Parts.Count);

        Assert.Equal(0.0, assembly.Parts[0].BaseOffset, 9);
        Assert.Equal(2.4, assembly.Parts[1].BaseOffset, 6);
        Assert.Equal(8.4, assembly.Parts[2].BaseOffset, 6);
        Assert.Equal(9.6, assembly.Parts[3].BaseOffset, 6);

        // 质心应落在整船的中间偏下（发动机最轻，贮箱最重且居中）
        Assert.InRange(assembly.CenterOfMassHeight, 3.0, 6.5);
    }

    [Fact]
    public void 质心按干质量加权()
    {
        VesselAssembly assembly = VesselAssembly.Default();

        double moment = 0.0;
        foreach (PartInstance part in assembly.Parts)
            moment += part.Definition.DryMass * part.CenterOffset;

        Assert.Equal(moment / assembly.DryMass, assembly.CenterOfMassHeight, 6);
    }

    [Fact]
    public void 模块汇总出推力与流量()
    {
        VesselAssembly assembly = VesselAssembly.Default();

        // ṁ = T / ve = 60000 / (1630 × 9.80665)
        double expectedFlow = 60_000.0 / (1630.0 * 9.80665);
        Assert.Equal(expectedFlow, assembly.MassFlow, 9);

        // 再反算一次，确认没有把 ve 弄错
        Assert.Equal(60_000.0, assembly.MassFlow * assembly.ExhaustVelocity, 6);
    }

    [Fact]
    public void 控制模块同时提供指令与姿控()
    {
        VesselAssembly assembly = VesselAssembly.Default();

        Assert.True(assembly.IsCommandable);
        // Torque 是"姿控力矩合计"：反作用轮 40000（无 RCS，发动机不摆动）
        Assert.Equal(40_000.0, assembly.ReactionWheelTorque, 6);
        Assert.Equal(0.0, assembly.RcsTorque, 6);
        Assert.Equal(40_000.0, assembly.Torque, 6);
    }

    [Fact]
    public void 用装配体创建的飞船与旧构造行为一致()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(
            new OrbitalElements(6_571_000.0, 0.0, 0.0895, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        var fromParts = new Vessel("a", "A", tulth, orbit, VesselAssembly.Default(), propellantMass: 1_500.0);
        var fromNumbers = new Vessel(
            "b", "B", tulth, orbit,
            dryMass: 2_080.0, propellantMass: 1_500.0,
            thrust: 60_000.0, exhaustVelocity: 1630.0 * 9.80665);

        Assert.Equal(fromNumbers.TotalMass, fromParts.TotalMass, 6);
        Assert.Equal(fromNumbers.DeltaVRemaining, fromParts.DeltaVRemaining, 3);
        Assert.Equal(fromNumbers.MassFlowRate, fromParts.MassFlowRate, 9);
    }

    [Fact]
    public void 加注超过贮箱容量会被拒绝()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(
            new OrbitalElements(6_571_000.0, 0.0, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        Assert.Throws<ArgumentException>(() =>
            new Vessel("x", "X", tulth, orbit, VesselAssembly.Default(), propellantMass: 5_000.0));
    }

    [Fact]
    public void 没有发动机的装配体推重比为零()
    {
        VesselAssembly bare = VesselAssembly.Stack("bare", PartCatalog.Tank, PartCatalog.Control);

        Assert.Equal(0.0, bare.Thrust, 6);
        Assert.False(bare.HasEngine);
        Assert.True(bare.IsCommandable);
    }

    // ── 几何 ──

    [Fact]
    public void 圆柱网格的顶点与三角形数正确()
    {
        const int segments = 16;
        MeshData mesh = ProceduralMesh.Cylinder(1.5f, 1.5f, 6f, segments, Float3.UnitX);

        // 侧面 (segments+1)*2 + 两个端盖各 (segments+1)+1
        int expectedVertices = (segments + 1) * 2 + ((segments + 1) + 1) * 2;
        Assert.Equal(expectedVertices, mesh.Vertices.Length);

        // 侧面 segments*2 个三角形，端盖各 segments 个
        Assert.Equal(segments * 2 + segments * 2, mesh.TriangleCount);
    }

    [Fact]
    public void 网格法线都是单位长度()
    {
        MeshData[] meshes =
        [
            ProceduralMesh.Cylinder(1.5f, 1.5f, 6f, 12, Float3.UnitX),
            ProceduralMesh.Cylinder(0.6f, 1.5f, 2.4f, 12, Float3.UnitX),
            ProceduralMesh.Sphere(1000f, 12, 24, Float3.UnitX),
        ];

        foreach (MeshData mesh in meshes)
        {
            foreach (MeshVertex vertex in mesh.Vertices)
            {
                float length = vertex.Normal.Length;
                Assert.InRange(length, 0.999f, 1.001f);
            }
        }
    }

    [Fact]
    public void 圆锥侧面法线沿母线倾斜()
    {
        // 上径 0（尖锥）：母线向内收，法线的 Y 分量必须为正（朝上）
        MeshData cone = ProceduralMesh.Cylinder(1.0f, 0.0f, 4.0f, 8, Float3.UnitX, caps: false);

        foreach (MeshVertex vertex in cone.Vertices)
        {
            Assert.True(vertex.Normal.Y > 0.05f,
                $"尖锥侧面法线应朝上，实际 {vertex.Normal.Y:F3}");
        }
    }

    [Fact]
    public void 球体顶点落在半径上且包围盒对齐()
    {
        const float radius = 6371f;
        MeshData sphere = ProceduralMesh.Sphere(radius, 16, 32, Float3.UnitX);

        float maxRadius = 0f;
        float maxY = float.MinValue;

        foreach (MeshVertex vertex in sphere.Vertices)
        {
            maxRadius = MathF.Max(maxRadius, vertex.Position.Length);
            maxY = MathF.Max(maxY, vertex.Position.Y);
        }

        Assert.Equal(radius, maxRadius, 1);
        Assert.Equal(radius, maxY, 1);
    }

    [Fact]
    public void 装配体网格覆盖整船长度()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        MeshData[] meshes = assembly.BuildMeshes(segments: 8);

        Assert.Equal(assembly.Parts.Count, meshes.Length);

        float minY = float.MaxValue;
        float maxY = float.MinValue;

        foreach (MeshData mesh in meshes)
        {
            foreach (MeshVertex vertex in mesh.Vertices)
            {
                minY = MathF.Min(minY, vertex.Position.Y);
                maxY = MathF.Max(maxY, vertex.Position.Y);
            }
        }

        Assert.Equal(0f, minY, 3);
        Assert.Equal((float)assembly.Length, maxY, 3);
    }
}
