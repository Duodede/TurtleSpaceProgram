using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 锁定坐标约定：世界是 Y-up，参考平面（赤道面 / 黄道面）是 XZ 平面，法线 +Y。
///
/// 这几条测试存在的意义：航天教材默认 Z-up，一旦有人在 Orbit 里"顺手"改回 Z 轴，
/// 画面上轨道就会竖起来，而这种错误不会让任何数值测试失败。
/// </summary>
public class OrbitPlaneConventionTests
{
    private const double EarthMu = 3.986004418e14;

    [Fact]
    public void 零倾角轨道全部落在水平面内()
    {
        var orbit = new Orbit(
            new OrbitalElements(8_000_000.0, 0.35, 0.0, 0.0, 0.7, 0.0),
            EarthMu);

        for (int i = 0; i <= 48; i++)
        {
            OrbitState state = orbit.StateAt(orbit.Period * i / 48.0);
            Assert.True(Math.Abs(state.Position.Y) < 1.0,
                $"第 {i} 点 Y = {state.Position.Y:G6} m，应接近 0（在 XZ 平面内）");
            Assert.True(Math.Abs(state.Velocity.Y) < 1e-6,
                $"第 {i} 点 Vy = {state.Velocity.Y:G6} m/s，应接近 0");
        }
    }

    [Fact]
    public void 零倾角轨道的法线沿Y轴()
    {
        var orbit = new Orbit(
            new OrbitalElements(8_000_000.0, 0.2, 0.0, 0.0, 0.0, 0.0),
            EarthMu);

        OrbitState state = orbit.StateAt(0.0);
        Double3 h = state.SpecificAngularMomentum.Normalized;

        Assert.True(Math.Abs(Math.Abs(h.Y) - 1.0) < 1e-9, $"法线 = {h}，应沿 ±Y");
    }

    [Fact]
    public void 九十度倾角轨道的法线落在水平面内()
    {
        var orbit = new Orbit(
            new OrbitalElements(8_000_000.0, 0.1, Math.PI / 2.0, 0.0, 0.0, 0.0),
            EarthMu);

        OrbitState state = orbit.StateAt(0.0);
        Double3 h = state.SpecificAngularMomentum.Normalized;

        Assert.True(Math.Abs(h.Y) < 1e-9, $"法线 = {h}，Y 分量应为 0");
        Assert.True(Math.Abs(Math.Abs(h.Z) - 1.0) < 1e-9, $"i=90°、Ω=0 时法线应沿 ±Z，实际 {h}");
    }

    [Fact]
    public void 升交点赤经沿X轴为0()
    {
        // Ω = 0 表示升交点落在 +X 方向；此时节点向量应与 +X 平行。
        var orbit = new Orbit(
            new OrbitalElements(8_000_000.0, 0.2, 0.5, 0.0, 0.0, 0.0),
            EarthMu);

        OrbitState state = orbit.StateAt(0.0);
        Double3 h = state.SpecificAngularMomentum;
        Double3 node = Double3.Cross(Double3.UnitY, h).Normalized;

        Assert.True(node.X > 0.999, $"节点向量 = {node}，应指向 +X（节点线由 +X 出发）");
    }

    [Fact]
    public void 零倾角且零升交点时近点在X轴正方向()
    {
        var orbit = new Orbit(
            new OrbitalElements(8_000_000.0, 0.4, 0.0, 0.0, 0.0, 0.0),
            EarthMu);

        OrbitState periapsis = orbit.StateAt(0.0);
        Assert.True(periapsis.Position.X > 0.0, $"近点位置 = {periapsis.Position}");
        Assert.True(Math.Abs(periapsis.Position.Z) < 1.0, $"近点应落在 +X 轴上，实际 {periapsis.Position}");
    }
}
