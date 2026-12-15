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
/// 物理模式的开关必须是"有没有求解器"，不是"是否贴着地面"。
///
/// 修过的 bug：撞地弹起的瞬间接触消失，<c>IsOnSurface</c> 立刻变 false，
/// 而当时的实现用这个标志决定是否推进求解器 —— 求解器随即停摆，
/// 船在空中翻滚的那一段**不再受任何力矩**，姿态冻在离地那一帧，
/// 等再次接触才突然继续转。地面对箭体的力矩不该因为"暂时离地"就消失。
///
/// 现在只要求解器还挂着，弹起、翻滚、二次落地都在同一套物理里连续演化；
/// 真正飞远（净空 > 30 m）由 Viewer 释放求解器、交回解析轨道。
/// </summary>
public sealed class GroundPhysicsModeTests
{
    [Fact]
    public void AirborneWhileSolverAttached_MustKeepStepping()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        TerrainSurface surface = FlatSurface(tulth.Radius);

        Vessel vessel = NewVessel(tulth);
        vessel.AttitudePhysicsEnabled = true;
        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        var solver = new BepuContactWorld(surface, 2.4, -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        // 抬到"船底离地 1.5 m"的高度：位置是**质心**，而船底在质心下方
        // LowestContactOffset（负值），所以要先把这个偏移补回去。
        Quat tilted = Quat.FromAxisAngle(Double3.UnitX, 40.0 * Math.PI / 180.0).Normalized;
        vessel.SetStateForTest(
            Double3.UnitY * (tulth.Radius + 1.5 - vessel.LowestContactOffset),
            Double3.UnitX * 2.0,
            tilted,
            angularVelocity: new Double3(0.0, 0.0, 1.0));

        Assert.False(vessel.IsOnSurface);

        long before = solver.StepCalls;
        double angleBefore = AngleFromUp(vessel);

        double time = 0.0;

        for (int frame = 0; frame < 10; frame++)
        {
            time += 0.05;
            vessel.SyncTo(system, time);
        }

        Assert.True(solver.StepCalls > before,
            $"挂着求解器的空中阶段必须继续推进物理，StepCalls 没有增长（{before} → {solver.StepCalls}）");

        // 有角速度就必须真的转起来——姿态不能因为"不在表面"被冻住。
        double angleAfter = AngleFromUp(vessel);

        Assert.True(Math.Abs(angleAfter - angleBefore) > 3.0,
            $"空中挂着求解器时姿态几乎没变（{angleBefore:F1}° → {angleAfter:F1}°），旋转被吞掉了");
    }

    [Fact]
    public void ReleasedSolver_ShouldHandBackToOrbit()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        TerrainSurface surface = FlatSurface(tulth.Radius);

        Vessel vessel = NewVessel(tulth);
        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        var solver = new BepuContactWorld(surface, 2.4, -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        // 释放求解器（Viewer 在净空 > 30 m 时这么做）。
        vessel.ContactSolver = null;

        long before = solver.StepCalls;

        double time = 0.0;

        for (int frame = 0; frame < 10; frame++)
        {
            time += 0.05;
            vessel.SyncTo(system, time);
        }

        Assert.Equal(before, solver.StepCalls);
    }

    /// <summary>
    /// 渲染层的"在地面上"必须是 <c>IsOnGround</c>（IsOnSurface 或求解器挂着），
    /// 不能直接读 <c>IsOnSurface</c>：
    /// 撞地弹起/求解器接管时 <c>IsOnSurface</c> 为 false，但船仍在物理气泡里，
    /// 解析轨道已经失效（停在落地前那条轨道上，穿地表）。
    /// 只判 IsOnSurface 的表现是：横躺在地面静止的船，地图视图里又出现一条
    /// 属于它的轨道线。
    /// </summary>
    [Fact]
    public void IsOnGround_ShouldBeTrue_WhileSolverAttached_EvenIfAirborne()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        TerrainSurface surface = FlatSurface(tulth.Radius);

        Vessel vessel = NewVessel(tulth);
        vessel.AttitudePhysicsEnabled = true;
        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        // 刚放到地面上：两个判据都该为 true。
        Assert.True(vessel.IsOnSurface);
        Assert.True(vessel.IsOnGround);

        var solver = new BepuContactWorld(surface, 2.4, -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        // 抬离地面 1.5 m：IsOnSurface 变 false（不再贴着地），但求解器仍挂着。
        Quat tilted = Quat.FromAxisAngle(Double3.UnitX, 40.0 * Math.PI / 180.0).Normalized;
        vessel.SetStateForTest(
            Double3.UnitY * (tulth.Radius + 1.5 - vessel.LowestContactOffset),
            Double3.UnitX * 2.0,
            tilted,
            angularVelocity: new Double3(0.0, 0.0, 1.0));

        Assert.False(vessel.IsOnSurface);
        Assert.True(vessel.IsOnGround, "求解器还挂着时，渲染层不能把解析轨道线画出来");

        // 求解器释放后才交回解析轨道：这时才允许画轨道线。
        vessel.ContactSolver = null;
        Assert.False(vessel.IsOnGround);
    }

    // ─────────────────────────────────────────────────────────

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
