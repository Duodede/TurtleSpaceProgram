using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 地面模式下姿态的权威归属。
///
/// 修过的 bug：<see cref="Vessel.StepSurfacePhysics"/> 的 Bepu 分支里，
/// <c>IntegrateAttitude</c> 刚把姿态转过一个角度，紧接着求解器用**自己内部的旧姿态**
/// 走完一步，再由 <c>ApplySolverState</c> 写回 Vessel —— 刚转的角度当场被覆盖。
/// 表现就是"落地后一按转向键，船一帧内被摆正回原来的朝向"。
///
/// 修法：每步先把 Vessel 的姿态同步进求解器（<c>AlignOrientation</c>），
/// 姿态的权威始终在 Vessel，求解器只负责接触与平移。
/// </summary>
public sealed class GroundAttitudeAuthorityTests
{
    [Theory]
    [InlineData(20.0)]
    [InlineData(45.0)]
    public void TiltedOnGround_MustNotSnapUpright(double tiltDegrees)
    {
        Vessel vessel = TiltOnGround(tiltDegrees, out _);

        double after = AngleFromUp(vessel);

        // 核心判据：不能回到竖直。允许接触力矩让它缓慢倒下（角度变大），
        // 但不能被抹平到接近 0°。
        Assert.True(after > tiltDegrees * 0.8,
            $"掰歪 {tiltDegrees}° 后地面推进 1 秒，姿态变成了 {after:F1}°——被摆正了");
    }

    [Fact]
    public void LargeTiltOnGround_ShouldTipOver()
    {
        // 重心越过支撑边缘就必须倒下去——这是分支上最早验证过的手感，
        // 不能被"姿态同步"这类改动悄悄抹掉（曾经就被抹成"一帧摆正"）。
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        TerrainSurface surface = FlatSurface(tulth.Radius);

        Vessel vessel = NewVessel(tulth);
        vessel.AttitudePhysicsEnabled = true;
        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        var solver = new BepuContactWorld(surface, 2.4, -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        // 掰到 60°：重心已经越过盒底支撑边缘，应当继续倒。
        Quat tilt = Quat.FromAxisAngle(Double3.UnitX, 60.0 * Math.PI / 180.0).Normalized;
        vessel.SetStateForTest(vessel.PositionAt(0.0), Double3.Zero, tilt * vessel.Attitude.Orientation);
        vessel.ReenterSurfaceForTest();

        double time = 0.0;

        for (int frame = 0; frame < 60; frame++)
        {
            time += 0.05;
            vessel.SyncTo(system, time);
        }

        double final = AngleFromUp(vessel);

        Assert.True(final > 85.0,
            $"60° 倾斜在地面上推进 3 秒后只到 {final:F1}°，没有翻倒——姿态演化可能被冻住了");
    }

    [Fact]
    public void PitchInput_OnGround_MustProduceControlTorque()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        TerrainSurface surface = FlatSurface(tulth.Radius);

        Vessel vessel = NewVessel(tulth);

        // 姿态物理默认关闭（Viewer 默认开启，只有 --no-attitude 才关）。
        vessel.AttitudePhysicsEnabled = true;

        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        var solver = new BepuContactWorld(surface, 2.4, -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        double torque = 0.0;

        vessel.Control.Pitch = 1.0;

        double time = 0.0;

        for (int frame = 0; frame < 10; frame++)
        {
            time += 0.05;
            torque = Math.Max(torque, vessel.StepAttitude(0.05));
            vessel.SyncTo(system, time);
        }

        vessel.Control.Pitch = 0.0;

        // 只要力矩真的算出来并交给求解器即可。
        //
        // 为什么不断言"一定转了多少度"：船底四个角同时压在地面上，
        // 摩擦矩远大于反作用轮力矩，真实的火箭贴地时也转不动。
        // 这里要锁的是"控制链路没断"——曾经每步同步姿态把它彻底吞掉，
        // 表现为按什么键都不动。
        Assert.True(torque > 1.0, $"按 Pitch 应当算出控制力矩，实际 {torque:F2} N·m");
    }

    // ─────────────────────────────────────────────────────────

    private static Vessel TiltOnGround(double tiltDegrees, out TerrainSurface surface)
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        surface = FlatSurface(tulth.Radius);

        Vessel vessel = NewVessel(tulth);
        vessel.AttitudePhysicsEnabled = true;
        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        var solver = new BepuContactWorld(surface, 2.4, -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        if (tiltDegrees > 0.0)
        {
            Quat tilt = Quat.FromAxisAngle(Double3.UnitX, tiltDegrees * Math.PI / 180.0).Normalized;
            vessel.SetStateForTest(vessel.PositionAt(0.0), Double3.Zero, tilt * vessel.Attitude.Orientation);
            vessel.ReenterSurfaceForTest();
        }

        double time = 0.0;

        for (int frame = 0; frame < 20; frame++)
        {
            time += 0.05;
            vessel.SyncTo(system, time);
        }

        return vessel;
    }

    private static double AngleFromUp(Vessel vessel) =>
        Math.Acos(Math.Clamp(Double3.Dot(vessel.Attitude.ThrustAxisWorld, Double3.UnitY), -1.0, 1.0)) * 180.0 / Math.PI;

    private static Vessel NewVessel(CelestialBody body) =>
        new(
            id: "lander",
            displayName: "Lander",
            body: body,
            orbit: new Orbit(
                new OrbitalElements(body.Radius + TolarSystem.LowOrbitAltitude, 0.0, 0.0, 0.0, 0.0, 0.0),
                body.GravitationalParameter),
            assembly: VesselAssembly.Default(),
            propellantMass: VesselAssembly.Default().PropellantCapacity);

    private static TerrainSurface FlatSurface(double radius)
    {
        const int size = 16;
        var pixels = new byte[size * size * 4];

        for (int i = 0; i < size * size; i++)
            pixels[i * 4 + 3] = 255;

        return new TerrainSurface(
            meanRadius: radius,
            heightMap: new PngImage(size, size, pixels),
            seaLevel: 0.0,
            maxElevation: 0.0,
            seaDepth: 0.0);
    }
}
