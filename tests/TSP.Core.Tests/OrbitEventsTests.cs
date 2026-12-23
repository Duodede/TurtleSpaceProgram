using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using Xunit;

namespace TSP.Core.Tests;

public class OrbitEventsTests
{
    private const double EarthMu = 3.986004418e14;

    [Fact]
    public void 椭圆拱点位置与半径正确()
    {
        var orbit = new Orbit(new OrbitalElements(10_000_000.0, 0.4, 0.5, 0.7, 0.3, 0.0), EarthMu);

        Assert.True(OrbitEvents.TryGet(orbit, OrbitEventKind.Periapsis, 0.0, out OrbitEvent periapsis));
        Assert.True(OrbitEvents.TryGet(orbit, OrbitEventKind.Apoapsis, 0.0, out OrbitEvent apoapsis));

        Assert.Equal(orbit.PeriapsisRadius, periapsis.Radius, 6);
        Assert.Equal(orbit.ApoapsisRadius, apoapsis.Radius, 6);
        Assert.Equal(orbit.PeriapsisRadius, periapsis.Position.Length, 6);
        Assert.Equal(orbit.ApoapsisRadius, apoapsis.Position.Length, 6);
        Assert.InRange(periapsis.Time, 0.0, orbit.Period);
        Assert.InRange(apoapsis.Time, 0.0, orbit.Period);
    }

    [Fact]
    public void 升交点降交点落在参考平面上且高度一致()
    {
        // 非零倾角、非圆轨道：AN/DN 是参考平面上的两个交点，半径不同。
        var orbit = new Orbit(new OrbitalElements(10_000_000.0, 0.4, 0.5, 0.7, 0.3, 0.0), EarthMu);

        Assert.True(OrbitEvents.TryGet(orbit, OrbitEventKind.AscendingNode, 0.0, out OrbitEvent ascending));
        Assert.True(OrbitEvents.TryGet(orbit, OrbitEventKind.DescendingNode, 0.0, out OrbitEvent descending));

        // 参考平面是 XZ（法线 +Y）：交点位置的世界 Y 坐标必须为 0。
        Assert.InRange(Math.Abs(ascending.Position.Y), 0.0, 1e-6);
        Assert.InRange(Math.Abs(descending.Position.Y), 0.0, 1e-6);
        Assert.InRange(ascending.Radius, orbit.PeriapsisRadius, orbit.ApoapsisRadius);
        Assert.InRange(descending.Radius, orbit.PeriapsisRadius, orbit.ApoapsisRadius);
    }

    [Fact]
    public void 升交点向上穿越参考平面而降交点向下()
    {
        var orbit = new Orbit(new OrbitalElements(10_000_000.0, 0.4, 0.5, 0.7, 0.3, 0.0), EarthMu);

        Assert.True(OrbitEvents.TryGet(orbit, OrbitEventKind.AscendingNode, 0.0, out OrbitEvent asc));
        Assert.True(OrbitEvents.TryGet(orbit, OrbitEventKind.DescendingNode, 0.0, out OrbitEvent desc));

        OrbitState ascState = orbit.StateAt(asc.Time);
        OrbitState descState = orbit.StateAt(desc.Time);

        Assert.True(ascState.Velocity.Y > 0.0, $"升交点速度 Y={ascState.Velocity.Y:G6} 应向上");
        Assert.True(descState.Velocity.Y < 0.0, $"降交点速度 Y={descState.Velocity.Y:G6} 应向下");
        Assert.True(ascState.Position.NearlyEquals(asc.Position, 1.0));
        Assert.True(descState.Position.NearlyEquals(desc.Position, 1.0));
    }

    [Fact]
    public void 赤道轨道没有升交点降交点()
    {
        var orbit = new Orbit(new OrbitalElements(10_000_000.0, 0.2, 0.0, 0.0, 0.0, 0.0), EarthMu);

        Assert.False(OrbitEvents.TryGet(orbit, OrbitEventKind.AscendingNode, 0.0, out _));
        Assert.False(OrbitEvents.TryGet(orbit, OrbitEventKind.DescendingNode, 0.0, out _));
        Assert.True(OrbitEvents.TryGet(orbit, OrbitEventKind.Periapsis, 0.0, out _));
    }

    [Fact]
    public void 双曲线只有近点没有远点()
    {
        var orbit = new Orbit(new OrbitalElements(-10_000_000.0, 1.5, 0.3, 0.0, 0.0, 0.0), EarthMu);

        Assert.True(OrbitEvents.TryGet(orbit, OrbitEventKind.Periapsis, 0.0, out OrbitEvent periapsis));
        Assert.Equal(orbit.PeriapsisRadius, periapsis.Radius, 6);
        Assert.False(OrbitEvents.TryGet(orbit, OrbitEventKind.Apoapsis, 0.0, out _));
    }

    [Fact]
    public void 椭圆事件时间按周期滚动到notBefore之后()
    {
        var orbit = new Orbit(new OrbitalElements(10_000_000.0, 0.4, 0.5, 0.7, 0.3, 0.0), EarthMu);
        Assert.True(OrbitEvents.TryGet(orbit, OrbitEventKind.Periapsis, 0.0, out OrbitEvent first));

        double later = first.Time + orbit.Period * 2.5;
        Assert.True(OrbitEvents.TryGet(orbit, OrbitEventKind.Periapsis, later, out OrbitEvent next));
        Assert.True(next.Time >= later);
        Assert.True(next.Time - later < orbit.Period);
        Assert.Equal(first.Radius, next.Radius, 6);
        Assert.True(first.Position.NearlyEquals(next.Position, 1e-6));
    }
}
