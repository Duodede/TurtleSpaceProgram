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
/// 撞地弹跳的契约。
///
/// Bepu v2 的接触约束只把法向接近速度消到 0，**没有恢复系数**
/// （`PairMaterialProperties` 里没有 restitution；`SpringSettings` 只决定软硬）。
/// 所以弹性必须自己施加：<see cref="BepuContactWorld.ApplyBounce"/> 在
/// "这一步会穿过地面"的那一刻把径向速度反过来一次。
///
/// 这里锁两件事：
///   1. 撞地要真的弹一下（不是砸进泥里）；
///   2. 只弹一次——静置时不能一直被弹起来。
/// </summary>
public sealed class LandingBounceTests
{
    [Theory]
    [InlineData(10.0)]
    [InlineData(30.0)]
    public void Impact_ShouldBounceBack(double dropHeight)
    {
        (Vessel vessel, BepuContactWorld solver, double peak) = Drop(dropHeight);

        Assert.True(solver.BounceCalls >= 1, "撞地没有施加任何反弹");

        // 10 m 落下约 9.5 m/s，恢复系数 0.30 → 回弹 ~2.9 m/s → 约 0.4 m。
        // 阈值取 0.25 m：能明显看出"弹了一下"，又不会把着陆器变成橡皮球。
        Assert.True(peak > 0.25,
            $"从 {dropHeight} m 落下后只弹起 {peak:F2} m，撞地几乎没有弹性（bounce={solver.BounceCalls}）");
    }

    [Fact]
    public void Resting_ShouldBounceOnlyOnce()
    {
        (Vessel vessel, BepuContactWorld solver, double peak) = Drop(10.0, settleSeconds: 12.0);

        // 弹一次之后必须稳住：不能反复弹（那会表现为"停不下来"的抖动）。
        Assert.Equal(1, solver.BounceCalls);

        Assert.True(Math.Abs(vessel.SurfaceAltitude) < 0.3,
            $"静置后净空 {vessel.SurfaceAltitude:F2} m，没有停在地面上");
        Assert.True(vessel.StateAt(vessel.PhysicsClock).Velocity.Length < 0.5,
            $"静置后速度 {vessel.StateAt(vessel.PhysicsClock).Velocity.Length:F2} m/s，还在动");
    }

    // ─────────────────────────────────────────────────────────

    /// <summary>从 <paramref name="dropHeight"/> 高处自由落下，返回触地后的最大回弹净空。</summary>
    private static (Vessel Vessel, BepuContactWorld Solver, double Peak) Drop(
        double dropHeight, double settleSeconds = 6.0)
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        TerrainSurface surface = FlatSurface(tulth.Radius);

        Vessel vessel = NewVessel(tulth);
        vessel.AttitudePhysicsEnabled = true;
        vessel.AttachSurface(surface);

        vessel.SetStateForTest(
            Double3.UnitY * (tulth.Radius + dropHeight - vessel.LowestContactOffset),
            Double3.Zero,
            Quat.Identity);

        var solver = new BepuContactWorld(surface, 2.4, -vessel.LowestContactOffset);

        solver.Rebuild(
            Double3.UnitY,
            vessel.TotalMass,
            vessel.PositionAt(0.0),
            vessel.Attitude.Orientation,
            vessel.StateAt(0.0).Velocity);

        vessel.ContactSolver = solver;

        double peak = 0.0;
        bool touched = false;
        double time = 0.0;

        for (int frame = 0; frame < (int)(settleSeconds / 0.05); frame++)
        {
            time += 0.05;
            vessel.SyncTo(system, time);

            double altitude = vessel.SurfaceAltitude;

            // 触地判据用"速度已经反向"更可靠：净空的零点是几十厘米的量级，
            // 用一个小的正阈值会在快撞时整帧跳过。
            if (!touched && solver.BounceCalls > 0) touched = true;

            if (touched) peak = Math.Max(peak, altitude);
        }

        return (vessel, solver, peak);
    }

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
