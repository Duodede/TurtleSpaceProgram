using System;
using TSP.Core.Maneuvers;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using Xunit;

namespace TSP.Core.Tests;

public class ManeuverNodeTests
{
    private const double EarthMu = 3.986004418e14;
    private const double ParkingRadius = 6_571_000.0;

    private static Orbit Circular(double radius = ParkingRadius) =>
        new(new OrbitalElements(radius, 0.0, 0.0, 0.0, 0.0, 0.0), EarthMu);

    [Fact]
    public void 轨道基的三根轴两两正交()
    {
        Orbit orbit = Circular();
        OrbitState state = orbit.StateAt(1234.0);

        OrbitBasis basis = OrbitBasis.FromState(state.Position, state.Velocity);

        Assert.Equal(1.0, basis.Prograde.Length, 9);
        Assert.Equal(1.0, basis.Normal.Length, 9);
        Assert.Equal(1.0, basis.Radial.Length, 9);

        Assert.Equal(0.0, Double3.Dot(basis.Prograde, basis.Normal), 9);
        Assert.Equal(0.0, Double3.Dot(basis.Prograde, basis.Radial), 9);
        Assert.Equal(0.0, Double3.Dot(basis.Normal, basis.Radial), 9);
    }

    [Fact]
    public void 径向分量指向外侧而不是内侧()
    {
        Orbit orbit = Circular();
        OrbitState state = orbit.StateAt(0.0);

        OrbitBasis basis = OrbitBasis.FromState(state.Position, state.Velocity);

        // 圆轨道上径向应当与位置向量同向。叉乘顺序写反就会得到反方向，
        // 而且不会有任何异常——只是"向上抬"变成"向下压"。
        Assert.True(Double3.Dot(basis.Radial, state.Position.Normalized) > 0.999,
            $"radial={basis.Radial} pos={state.Position.Normalized}");
    }

    [Fact]
    public void 顺行加速抬高远点()
    {
        Orbit orbit = Circular();
        var node = new ManeuverNode(0.0, prograde: 100.0);

        Assert.Equal(100.0, node.DeltaV, 9);

        Orbit predicted = node.PredictResult(orbit);

        Assert.True(predicted.ApoapsisRadius > orbit.ApoapsisRadius + 50_000.0,
            $"远点应抬高：{orbit.ApoapsisRadius:G6} → {predicted.ApoapsisRadius:G6}");
        Assert.Equal(orbit.PeriapsisRadius, predicted.PeriapsisRadius, 0);
    }

    [Fact]
    public void 逆行减速降低远点()
    {
        Orbit orbit = new(new OrbitalElements(7_000_000.0, 0.02, 0.0, 0.0, 0.0, 0.0), EarthMu);
        var node = new ManeuverNode(0.0, prograde: -100.0);

        Orbit predicted = node.PredictResult(orbit);
        Assert.True(predicted.ApoapsisRadius < orbit.ApoapsisRadius);
    }

    [Fact]
    public void 法向分量倾斜轨道面()
    {
        Orbit orbit = Circular();
        var node = new ManeuverNode(0.0, prograde: 0.0, normal: 100.0);

        Orbit predicted = node.PredictResult(orbit);

        double inclinationDeg = predicted.Elements.Inclination * 180.0 / Math.PI;
        Assert.True(inclinationDeg > 0.5, $"倾角应被抬起来：{inclinationDeg:F3} deg");

        // 纯法向机动不改变能量，因此半长轴应几乎不变
        double aRelative = Math.Abs(predicted.Elements.SemiMajorAxis - orbit.Elements.SemiMajorAxis) /
                           orbit.Elements.SemiMajorAxis;
        Assert.True(aRelative < 1e-3, $"半长轴相对变化 {aRelative:E3}");
    }

    [Fact]
    public void 三分量合成的模长等于总Δv()
    {
        var node = new ManeuverNode(0.0, 300.0, 400.0, 0.0);
        Assert.Equal(500.0, node.DeltaV, 9);

        var node3 = new ManeuverNode(0.0, 100.0, 100.0, 100.0);
        Assert.Equal(Math.Sqrt(30000.0), node3.DeltaV, 9);
    }

    [Fact]
    public void 燃烧时长与齐奥尔科夫斯基一致()
    {
        // Isp = 100000 s ⇒ ve = 980665 m/s
        const double ve = 100_000.0 * 9.80665;
        const double thrust = 60_000.0;
        const double mass = 3_500.0;
        const double dv = 3_000.0;

        var node = new ManeuverNode(0.0, dv);
        double duration = node.BurnDuration(mass, thrust, ve);

        // 数值反算：以恒定推力烧 duration 秒后的 Δv 应当等于 dv
        double massFlow = thrust / ve;
        double finalMass = mass - massFlow * duration;
        double recovered = ve * Math.Log(mass / finalMass);

        Assert.Equal(dv, recovered, 6);

        // 与"质量不变"的粗略估算 t ≈ m·Δv/T 的偏差应当很小但存在
        double naive = mass * dv / thrust;
        Assert.True(Math.Abs(duration - naive) < 10.0, $"精确 {duration:F3} s，粗略 {naive:F3} s");
    }

    [Fact]
    public void 所需推进剂与剩余Δv一致()
    {
        const double ve = 3_200.0;
        const double mass = 3_500.0;
        const double dv = 1_000.0;

        var node = new ManeuverNode(0.0, dv);
        double propellant = node.PropellantFor(mass, ve);

        double remainingMass = mass - propellant;
        double upper = ve * Math.Log(mass / remainingMass);

        Assert.Equal(dv, upper, 6);
    }

    [Fact]
    public void 节点面板的Δv向量与冲量结果一致()
    {
        Orbit orbit = new(new OrbitalElements(8_000_000.0, 0.1, 0.3, 0.2, 0.4, 0.1), EarthMu);

        var node = new ManeuverNode(500.0, 120.0, -40.0, 25.0);

        Double3 deltaV = node.DeltaVVector(orbit);
        Assert.Equal(node.DeltaV, deltaV.Length, 9);

        OrbitState state = orbit.StateAt(node.Time);
        Orbit fromVectors = Orbit.FromStateVectors(
            state.Position, state.Velocity + deltaV, EarthMu, node.Time);

        Orbit fromNode = node.PredictResult(orbit);

        Assert.Equal(fromVectors.Elements.SemiMajorAxis, fromNode.Elements.SemiMajorAxis, 3);
        Assert.Equal(fromVectors.Elements.Eccentricity, fromNode.Elements.Eccentricity, 9);
    }
}
