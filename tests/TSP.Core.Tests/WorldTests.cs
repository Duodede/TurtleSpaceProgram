using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

public class WorldTests
{
    private const double EarthMu = 3.986004418e14;
    private const double MoonSemiMajor = 3.844e8;
    private const double MoonMu = 4.9028e12;

    [Fact]
    public void 拉普拉斯影响球与已知值一致()
    {
        // 真实地球影响球约 9.24e8 m，月球约 6.6e7 m
        double earthSoi = CelestialBody.ComputeSphereOfInfluence(1.496e11, EarthMu, 1.32712440018e20);
        double moonSoi = CelestialBody.ComputeSphereOfInfluence(MoonSemiMajor, MoonMu, EarthMu);

        Assert.InRange(earthSoi, 9.0e8, 9.5e8);
        Assert.InRange(moonSoi, 6.4e7, 6.8e7);
    }

    [Fact]
    public void 绝对位置等于父链累加()
    {
        StarSystem system = TolarSystem.Create();
        const double t = 12_345.0;

        CelestialBody tulth = system.Require("tulth");
        CelestialBody tunar = system.Require("tunar");

        Double3 expected = tulth.RelativePositionAt(t) + tunar.RelativePositionAt(t);
        Double3 actual = tunar.AbsolutePositionAt(t);

        Assert.True(expected.NearlyEquals(actual, 1e-6),
            $"期望 {expected}，实际 {actual}");
    }

    [Fact]
    public void 卫星在母星影响球内时由母星主导()
    {
        StarSystem system = TolarSystem.Create();
        const double t = 0.0;
        CelestialBody tulth = system.Require("tulth");

        // 取母星表面上方 1000 km 的一点
        Double3 point = tulth.AbsolutePositionAt(t) + new Double3(tulth.Radius + 1e6, 0, 0);

        Assert.Same(tulth, system.DominantBodyAt(point, t));
    }

    [Fact]
    public void 卫星附近由卫星主导()
    {
        StarSystem system = TolarSystem.Create();
        const double t = 500_000.0;
        CelestialBody tunar = system.Require("tunar");

        Double3 point = tunar.AbsolutePositionAt(t) + new Double3(tunar.Radius * 2.0, 0, 0);

        Assert.Same(tunar, system.DominantBodyAt(point, t));
    }

    [Fact]
    public void 远离所有天体时回到恒星()
    {
        StarSystem system = TolarSystem.Create();
        const double t = 0.0;

        // 垂直于行星轨道面，跑到远处
        Double3 point = new Double3(0, 5.0e11, 0);

        Assert.Same(system.Root, system.DominantBodyAt(point, t));
    }

    [Fact]
    public void 重复Id与缺失父天体被拒绝()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        var duplicate = new CelestialBody(
            "tulth", "Duplicate", 1e6, 1e10, 1e8,
            parent: system.Root,
            orbitAroundParent: new Orbit(new OrbitalElements(1e9, 0.0, 0.0, 0.0, 0.0, 0.0), TolarSystem.TolarMu));

        Assert.Throws<ArgumentException>(() => system.Add(duplicate));

        var orphanParent = new CelestialBody(
            "ghost", "Ghost", 1e6, 1e10, 1e8,
            parent: system.Root,
            orbitAroundParent: new Orbit(new OrbitalElements(1e9, 0.0, 0.0, 0.0, 0.0, 0.0), TolarSystem.TolarMu));

        var orphan = new CelestialBody(
            "orphan", "Orphan", 1e6, 1e10, 1e8,
            parent: orphanParent,
            orbitAroundParent: new Orbit(new OrbitalElements(1e8, 0.0, 0.0, 0.0, 0.0, 0.0), 1e10));

        Assert.Throws<ArgumentException>(() => system.Add(orphan));
    }

    [Fact]
    public void 根天体不能带轨道()
    {
        var orbit = new Orbit(new OrbitalElements(1e11, 0.0, 0.0, 0.0, 0.0, 0.0), TolarSystem.TolarMu);
        Assert.Throws<ArgumentException>(() =>
            new CelestialBody("x", "X", 1e6, 1e14, 1e8, parent: null, orbitAroundParent: orbit));
    }

    [Fact]
    public void 非根天体必须有轨道()
    {
        var root = new CelestialBody("root", "Root", 1e9, 1e20, double.PositiveInfinity);
        Assert.Throws<ArgumentException>(() =>
            new CelestialBody("x", "X", 1e6, 1e14, 1e8, parent: root, orbitAroundParent: null));
    }

    [Fact]
    public void 母星低轨环绕速度正好是三千五百米每秒()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        double radius = tulth.Radius + TolarSystem.LowOrbitAltitude;
        double speed = Math.Sqrt(tulth.GravitationalParameter / radius);

        // 这是整套尺度的“手感基准”：世界可以缩小，但低轨速度必须是 3500 m/s。
        Assert.InRange(speed, TolarSystem.LowOrbitSpeed - 1.0, TolarSystem.LowOrbitSpeed + 1.0);
    }

    [Fact]
    public void 缩放后公转周期保持不变()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        CelestialBody tunar = system.Require("tunar");

        // 长度 ×k、μ ×k³ ⇒ 周期与真实值相同。这是“整体等比缩小”的自检：
        // 如果有人只改了半径没改 μ，这里会立刻炸。
        Assert.InRange(tulth.OrbitAroundParent!.Value.Period / 86_400.0, 364.0, 366.0);
        Assert.InRange(tunar.OrbitAroundParent!.Value.Period / 86_400.0, 27.0, 27.7);
    }

    [Fact]
    public void 演示星系的层级结构正确()
    {
        StarSystem system = TolarSystem.Create();
        Assert.Equal(3, system.All.Count);
        Assert.Null(system.Root.Parent);
        Assert.Same(system.Root, system.Require("tulth").Parent);
        Assert.Same(system.Require("tulth"), system.Require("tunar").Parent);
    }
}
