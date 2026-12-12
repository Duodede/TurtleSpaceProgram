using TSP.Core.Numerics;
using TSP.Core.Physics;
using TSP.Core.Terrain;
using TSP.Core.World;

namespace TSP.Core.Tests;

/// <summary>
/// 纯数值验证：不经过 <c>Vessel</c>，只看 BepuContactWorld 自己能不能站住、能不能飞。
///
/// 第一条不过说明地形网格/绕序有问题；第二条不过说明推力没进到刚体。
/// 这两条都过了，再把 Vessel 接上去，出错范围就只剩桥接层。
/// </summary>
public sealed class BepuWorldFlightTests
{
    [Fact]
    public void World_ShouldRest_WithoutThrust()
    {
        (TerrainSurface surface, double gravity) = Setup();

        using var world = new BepuContactWorld(surface, hullWidth: 2.4, hullHalfHeight: 2.0);
        world.SetGravity(new Double3(0.0, -gravity, 0.0));
        world.Rebuild(Double3.UnitY, 3500.0, Double3.UnitY * (surface.RadiusAt(Double3.UnitY) + 0.05 + 2.0));

        double groundRadius = surface.RadiusAt(Double3.UnitY);

        for (int i = 0; i < 60; i++)
            world.Step(0.05);

        // 盒底高度 = 中心半径 − 半高。静置时应贴着地表（初始 0.05 m 净空）。
        double bottom = world.Position.Length - world.HullHalfHeight;

        Assert.InRange(bottom, groundRadius - 0.05, groundRadius + 0.3);
        Assert.True(world.Velocity.Length < 0.1, $"静置后速度应该接近 0，实际 {world.Velocity.Length:F3} m/s");
    }

    [Fact]
    public void World_ShouldLiftOff_WhenThrustBeatsWeight()
    {
        (TerrainSurface surface, double gravity) = Setup();

        using var world = new BepuContactWorld(surface, hullWidth: 2.4, hullHalfHeight: 2.0);
        world.SetGravity(new Double3(0.0, -gravity, 0.0));
        world.Rebuild(Double3.UnitY, 3500.0, Double3.UnitY * (surface.RadiusAt(Double3.UnitY) + 0.05 + 2.0));

        double startRadius = world.Position.Length;

        // 60 kN 对 3.5 t：净加速度 ≈ 17.1 − 4.5 = 12.6 m/s²。1.5 秒应升 ~14 m。
        world.SetThrust(new Double3(0.0, 60000.0, 0.0));

        for (int i = 0; i < 30; i++)
            world.Step(0.05);

        double climbed = world.Position.Length - startRadius;

        Assert.True(climbed > 2.0,
            $"满推力 1.5 秒应该明显离地，实际只升了 {climbed:F2} m（速度 {world.Velocity.Length:F2} m/s）");
    }

    [Fact]
    public void World_ShouldSettle_AfterDropFromTenMeters()
    {
        // 落地冲击：从 10 m 自由落体，不能弹起来，也不能穿进地里。
        // 这条是"物理比自研弹簧好"的直接证据——旧模型的弹簧会回弹。
        (TerrainSurface surface, double gravity) = Setup();

        using var world = new BepuContactWorld(surface, hullWidth: 2.4, hullHalfHeight: 2.0);
        world.SetGravity(new Double3(0.0, -gravity, 0.0));
        world.Rebuild(Double3.UnitY, 3500.0, Double3.UnitY * (surface.RadiusAt(Double3.UnitY) + 10.0 + 2.0));

        double groundRadius = surface.RadiusAt(Double3.UnitY);

        for (int i = 0; i < 120; i++)
            world.Step(0.05);

        double bottom = world.Position.Length - world.HullHalfHeight;

        Assert.InRange(bottom, groundRadius - 0.1, groundRadius + 0.3);
        Assert.True(world.Velocity.Length < 0.5, $"落地后应当停住，实际速度 {world.Velocity.Length:F2} m/s");
    }

    [Fact]
    public void Ground_ShouldApplyTorque_ToTiltedVessel()
    {
        // 倾斜 12° 放下：盒子只有一条边先着地，接触冲量必然对质心产生力矩。
        // 如果刚体的 InverseInertiaTensor 是 0（只平移），这里姿态一点都不会变。
        (TerrainSurface surface, double gravity) = Setup();

        using var world = new BepuContactWorld(surface, hullWidth: 2.4, hullHalfHeight: 2.0);
        world.SetGravity(new Double3(0.0, -gravity, 0.0));

        Quat tilted = Quat.FromAxisAngle(Double3.UnitX, 12.0 * Math.PI / 180.0);
        world.Rebuild(Double3.UnitY, 3500.0, Double3.UnitY * (surface.RadiusAt(Double3.UnitY) + 0.05 + 2.0), tilted);

        double startTilt = TiltFromUp(world.Orientation);
        double maxAngular = 0.0;

        for (int i = 0; i < 120; i++)
        {
            world.Step(0.05);
            maxAngular = Math.Max(maxAngular, world.AngularVelocityBody.Length);
        }

        double endTilt = TiltFromUp(world.Orientation);

        Assert.True(maxAngular > 0.02,
            $"地面应当产生力矩，实际最大角速度只有 {maxAngular:E2} rad/s");

        Assert.True(Math.Abs(endTilt - startTilt) > 0.02,
            $"姿态应当被接触改变，初始 {startTilt * 180 / Math.PI:F1}° → 结束 {endTilt * 180 / Math.PI:F1}°");
    }

    [Fact]
    public void World_ShouldSlide_WhenInclineExceedsFrictionAngle()
    {
        // 摩擦系数 0.9 对应静止角 atan(0.9) ≈ 42°。给 50° 的等效坡度，
        // 船必须往下滑——这条同时验证切向摩檫力与法向支撑都在起作用。
        (TerrainSurface surface, double gravity) = Setup();

        using var world = new BepuContactWorld(surface, hullWidth: 2.4, hullHalfHeight: 2.0);

        double radians = 50.0 * Math.PI / 180.0;
        world.SetGravity(new Double3(Math.Sin(radians) * gravity, -Math.Cos(radians) * gravity, 0.0));

        world.Rebuild(Double3.UnitY, 3500.0, Double3.UnitY * (surface.RadiusAt(Double3.UnitY) + 0.05 + 2.0));

        Double3 start = world.Position;

        for (int i = 0; i < 120; i++)
            world.Step(0.05);

        double slid = (world.Position - start).Length;

        Assert.True(slid > 1.0, $"50° 坡上 6 秒应当下滑，实际只移动 {slid:F2} m");
    }

    private static double TiltFromUp(Quat orientation)
    {
        Double3 up = orientation.Rotate(Double3.UnitY);

        return Math.Acos(Math.Clamp(up.Y, -1.0, 1.0));
    }

    private static (TerrainSurface Surface, double Gravity) Setup()
    {
        CelestialBody tulth = TolarSystem.Create().Require("tulth");

        const int size = 16;
        var pixels = new byte[size * size * 4];

        for (int i = 0; i < size * size; i++)
            pixels[i * 4 + 3] = 255;

        var surface = new TerrainSurface(
            meanRadius: tulth.Radius,
            heightMap: new PngImage(size, size, pixels),
            seaLevel: 0.0,
            maxElevation: 0.0,
            seaDepth: 0.0);

        double gravity = tulth.GravitationalParameter / (tulth.Radius * tulth.Radius);

        return (surface, gravity);
    }
}
