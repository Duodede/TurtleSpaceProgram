using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 天体自转的契约：
///   · 三颗星的自转周期/方向合理（Tulth 一天、Tunar 潮汐锁定、Tolar 慢转）；
///   · 表面随转速度 = Ω×r，且绕 +Y 自西向东（赤道 +X 处朝 −Z / 东）；
///   · 相对地面速度 = 惯性速度 − Ω×r（贴地静止时为 0，低轨上比轨道速度小约 ω·r）。
/// </summary>
public sealed class RotationTests
{
    [Fact]
    public void 三颗天体都有合理的自转周期()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tolar = system.Require("tolar");
        CelestialBody tulth = system.Require("tulth");
        CelestialBody tunar = system.Require("tunar");

        // Tulth：一个太阳日 86400 s，自西向东（正角速度）。
        Assert.True(tulth.RotationRate > 0.0);
        Assert.Equal(86_400.0, tulth.RotationPeriod, 6);

        // Tolar：类太阳恒星慢转（20~30 天）。
        Assert.InRange(tolar.RotationPeriod / 86_400.0, 20.0, 30.0);

        // Tunar：潮汐锁定 —— 自转角速度与公转角速度一致。
        double orbitRate = Math.PI * 2.0 / tunar.OrbitAroundParent!.Value.Period;
        Assert.InRange(Math.Abs(tunar.RotationRate - orbitRate), 0.0, 1e-12);
    }

    [Fact]
    public void 赤道表面随转速度向东且等于欧米伽乘半径()
    {
        CelestialBody tulth = TolarSystem.Create().Require("tulth");
        Double3 equator = new(tulth.Radius, 0.0, 0.0);

        Double3 velocity = tulth.SurfaceVelocityAt(equator);
        double expected = Math.Abs(tulth.RotationRate) * tulth.Radius;

        Assert.Equal(expected, velocity.Length, 6);
        Assert.True(velocity.Z < 0.0, "赤道 +X 处的地表速度应朝 −Z（东向）");
        Assert.Equal(0.0, Double3.Dot(velocity, equator), 6);

        Double3 east = LocalFrame.EastAt(equator);
        Assert.True(Double3.Dot(velocity.Normalized, east) > 1.0 - 1e-9);
    }

    [Fact]
    public void 体固连系旋转与世界回到自身一致()
    {
        CelestialBody tulth = TolarSystem.Create().Require("tulth");
        double time = 12_345.0;

        Double3 world = new(1.0, 0.2, -0.5);
        Double3 body = tulth.WorldToBody(world, time);
        Double3 back = tulth.BodyToWorld(body, time);

        Assert.True(back.NearlyEquals(world, 1e-12),
            $"体固连旋转再转回来偏了 {(back - world).Length:E3}");

        // 转角 = ω·t：0.5 天后应正好转 π；+X 转到 −X。
        Double3 halfDay = tulth.BodyToWorld(Double3.UnitX, 43_200.0);
        Assert.True(halfDay.NearlyEquals(-Double3.UnitX, 1e-9),
            $"半天旋转后 +X 应该到 −X，实际 {halfDay}");
    }

    [Fact]
    public void 贴地静止时相对地面速度为零但惯性速度带随转()
    {
        CelestialBody tulth = TolarSystem.Create().Require("tulth");
        Vessel vessel = new(
            id: "lander", displayName: "Lander", body: tulth,
            orbit: new Orbit(
                new OrbitalElements(tulth.Radius + TolarSystem.LowOrbitAltitude, 0.0, 0.0, 0.0, 0.0, 0.0),
                tulth.GravitationalParameter),
            assembly: VesselAssembly.Default(),
            propellantMass: VesselAssembly.Default().PropellantCapacity);

        // 放在赤道（+X）地表；无地形时按天体平均半径放置。
        vessel.PlaceOnSurface(Double3.UnitX, time: 0.0);

        Double3 inertial = vessel.VelocityAt(0.0);
        double expected = Math.Abs(tulth.RotationRate) * (tulth.Radius + 0.05);

        Assert.InRange(inertial.Length, expected * 0.99, expected * 1.01);
        Assert.True(vessel.GroundVelocityAt(0.0).Length < 1e-3,
            $"贴地静止的相对地面速度应为 0，实际 {vessel.GroundVelocityAt(0.0).Length:F4} m/s");
    }

    [Fact]
    public void 在轨相对地面速度等于惯性速度减去随转项()
    {
        CelestialBody tulth = TolarSystem.Create().Require("tulth");
        Vessel vessel = new(
            id: "orbiter", displayName: "Orbiter", body: tulth,
            orbit: new Orbit(
                new OrbitalElements(tulth.Radius + TolarSystem.LowOrbitAltitude, 0.0, 0.0, 0.0, 0.0, 0.0),
                tulth.GravitationalParameter),
            assembly: VesselAssembly.Default(),
            propellantMass: VesselAssembly.Default().PropellantCapacity);

        const double time = 600.0;
        OrbitState state = vessel.StateAt(time);
        Double3 expected = state.Velocity - tulth.SurfaceVelocityAt(state.Position);
        Double3 ground = vessel.GroundVelocityAt(time);

        Assert.True(ground.NearlyEquals(expected, 1e-9));
        // 200 km 赤道顺行轨道：随转项约 500 m/s 量级，两个口径必须明显不同。
        double delta = Math.Abs(vessel.VelocityAt(time).Length - ground.Length);
        Assert.True(delta > 100.0, $"轨道/地面速度差只有 {delta:F1} m/s");
    }
}
