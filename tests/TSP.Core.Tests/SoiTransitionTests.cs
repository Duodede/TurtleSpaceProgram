using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

public class SoiTransitionTests
{
    private const double EarthMu = 3.986004418e14;
    private const double EarthRadius = 6_371_000.0;

    /// <summary>一条低轨圆轨道，远点远小于 SOI。</summary>
    private static Orbit LowOrbit() => new(
        new OrbitalElements(EarthRadius + 300_000.0, 0.001, 0.3, 0.5, 0.0, 0.0),
        EarthMu);

    /// <summary>一条远点远超 SOI 的高椭圆轨道（相当于地月转移注入）。</summary>
    private static Orbit EscapingOrbit() => new(
        new OrbitalElements(1.0e9, 0.5, 0.2, 0.0, 0.0, 0.0),
        EarthMu);

    [Fact]
    public void 低轨被判定为完全在SOI内()
    {
        Assert.True(SoiTransition.IsContained(LowOrbit(), 9.24e8));
    }

    [Fact]
    public void 高椭圆轨道被判定为会离开SOI()
    {
        Assert.False(SoiTransition.IsContained(EscapingOrbit(), 9.24e8));
    }

    [Fact]
    public void 双曲线轨道的离开时刻处半径等于SOI()
    {
        var escape = new Orbit(
            new OrbitalElements(-12_000_000.0, 1.6, 0.1, 0.0, 0.0, 0.0),
            EarthMu);

        const double soi = 9.24e8;
        double? exit = SoiTransition.TimeToExit(escape, soi, 0.0);

        Assert.NotNull(exit);
        double radius = escape.StateAt(exit!.Value).Radius;
        Assert.InRange(radius, soi * 0.999, soi * 1.001);
    }

    [Fact]
    public void 高椭圆轨道的离开时刻处半径等于SOI()
    {
        const double soi = 9.24e8;
        Orbit orbit = EscapingOrbit();
        double? exit = SoiTransition.TimeToExit(orbit, soi, 0.0);

        Assert.NotNull(exit);
        double radius = orbit.StateAt(exit!.Value).Radius;
        Assert.InRange(radius, soi * 0.999, soi * 1.001);
    }

    [Fact]
    public void 从SOI边界入界点开始仍求得到未来的离开时刻()
    {
        const double soi = 9.24e8;
        var hyperbola = new Orbit(
            new OrbitalElements(-12_000_000.0, 1.6, 0.1, 0.0, 0.0, 0.0),
            EarthMu);

        double exit = SoiTransition.TimeToExit(hyperbola, soi, 0.0)!.Value;
        double enter = -exit;   // 双曲线关于近点时刻对称，r(−t) = r(t)
        Assert.Equal(soi, hyperbola.StateAt(enter).Radius, 0);

        double? nextExit = SoiTransition.TimeToExit(hyperbola, soi, enter);
        Assert.NotNull(nextExit);
        Assert.InRange(nextExit!.Value, exit * 0.999999, exit * 1.000001);
    }

    [Fact]
    public void 椭圆从入界点开始求到下个出界点()
    {
        const double soi = 9.24e8;
        Orbit orbit = EscapingOrbit();
        double period = orbit.Period;
        double exitFromPeri = SoiTransition.TimeToExit(orbit, soi, 0.0)!.Value;
        double enter = period - exitFromPeri;

        Assert.Equal(soi, orbit.StateAt(enter).Radius, 0);

        double expected = period + exitFromPeri;
        double? nextExit = SoiTransition.TimeToExit(orbit, soi, enter);
        Assert.NotNull(nextExit);
        Assert.InRange(nextExit!.Value, expected * 0.999999, expected * 1.000001);
    }

    [Fact]
    public void 永远出不去的轨道返回null()
    {
        Assert.Null(SoiTransition.TimeToExit(LowOrbit(), 9.24e8, 0.0));
    }

    [Fact]
    public void 切换参考系后世界坐标连续()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        // 构造一条相对 Tulth、远点超出其 SOI 的轨道
        var orbit = new Orbit(
            new OrbitalElements(2.0e8, 0.85, 0.3, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        const double switchTime = 100_000.0;

        OrbitState local = orbit.StateAt(switchTime);
        Double3 worldBefore = tulth.AbsolutePositionAt(switchTime) + local.Position;
        Double3 velocityBefore = tulth.AbsoluteVelocityAt(switchTime) + local.Velocity;

        Orbit inParentFrame = SoiTransition.ToParentFrame(orbit, tulth, switchTime);
        OrbitState relativeToParent = inParentFrame.StateAt(switchTime);
        Double3 worldAfter = tulth.Parent!.AbsolutePositionAt(switchTime) + relativeToParent.Position;
        Double3 velocityAfter = tulth.Parent!.AbsoluteVelocityAt(switchTime) + relativeToParent.Velocity;

        Assert.True(worldBefore.NearlyEquals(worldAfter, 1.0),
            $"位置不连续：{worldBefore} vs {worldAfter}");
        Assert.True(velocityBefore.NearlyEquals(velocityAfter, 1e-6),
            $"速度不连续：{velocityBefore} vs {velocityAfter}");
    }

    [Fact]
    public void 进出子天体参考系可往返()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tunar = system.Require("tunar");
        CelestialBody tulth = tunar.Parent!;

        const double switchTime = 50_000.0;

        // 一条绕 Tulth 的轨道。参数必须与 Tunar 自身轨道不同，
        // 否则两者会重合，切换到子天体参考系时相对位置恰好为零。
        var aroundParent = new Orbit(
            new OrbitalElements(4.0e8, 0.06, 0.1, 0.3, 0.2, 1.0),
            tulth.GravitationalParameter);

        Orbit aroundChild = SoiTransition.ToChildFrame(aroundParent, tunar, switchTime);
        Orbit backToParent = SoiTransition.ToParentFrame(aroundChild, tunar, switchTime);

        OrbitState before = aroundParent.StateAt(switchTime);
        OrbitState after = backToParent.StateAt(switchTime);

        Assert.True(before.Position.NearlyEquals(after.Position, 1.0),
            $"往返后位置偏差 {before.Position.DistanceTo(after.Position):G6} m");
        Assert.True(before.Velocity.NearlyEquals(after.Velocity, 1e-6));
    }

    [Fact]
    public void 系数无效时显式报错()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SoiTransition.IsContained(LowOrbit(), 0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SoiTransition.TimeToExit(LowOrbit(), -1.0, 0.0));

        StarSystem system = TolarSystem.Create();
        CelestialBody root = system.Root;

        Assert.Throws<ArgumentException>(() =>
            SoiTransition.ToParentFrame(LowOrbit(), root, 0.0));
    }
}
