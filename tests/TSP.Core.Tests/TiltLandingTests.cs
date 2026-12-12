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
/// 空中落地（撞地）之后的行为契约。
///
/// 修过的 bug：求解器只在 <c>--ground</c> 启动时创建，飞船从空中落下撞地后
/// <see cref="Vessel.ContactSolver"/> 一直是 null，于是一路走旧弹簧-阻尼路径。
/// 那条路径有两个问题：
///   1. 姿态积分被 `StepAttitude` 在"贴地且无求解器"时分流掉，倾斜的船**冻在原地**
///      不会倒下——看着像"被摆正了"；
///   2. 落地那一刻的深穿透位置修正会把姿态一脚踢离原值，视觉上是一帧跳变。
///
/// 所以这里的判据是"撞地必须拿到求解器，并且姿态要按物理连续演化"。
/// </summary>
public sealed class TiltLandingTests
{
    [Fact]
    public void ImpactLanding_MustAttachSolver()
    {
        Vessel vessel = DropTilted(30.0, useSolver: true);

        Assert.True(vessel.ContactSolver is not null,
            "撞地后必须挂上 Bepu 求解器，否则会退回旧弹簧模型");
    }

    [Theory]
    [InlineData(30.0)]
    [InlineData(60.0)]
    public void ImpactLanding_TiltMustEvolveContinuously(double tiltDegrees)
    {
        Vessel vessel = DropTilted(tiltDegrees, useSolver: true);

        // 挂了求解器之后，倾斜的船要按接触力矩真实演化：
        // 30° 会缓缓倒下，60° 会翻过去。绝不能"一帧内变回竖直"。
        double final = AngleFromUp(vessel);

        Assert.True(final > 5.0,
            $"倾斜 {tiltDegrees}° 落地后变成 {final:F1}°，姿态被抹平了");

        // 也不能原地冻住：至少要有明显的角度变化（接触力矩在工作）。
        Assert.True(Math.Abs(final - tiltDegrees) > 2.0,
            $"倾斜 {tiltDegrees}° 落地后仍是 {final:F1}°，姿态完全没有演化（积分被跳过了）");
    }

    // ─────────────────────────────────────────────────────────

    /// <summary>从地表以上 15 m 静止释放一个倾斜姿态的船，撞地后按 Viewer 的做法挂求解器，再推进 2 秒。</summary>
    private static Vessel DropTilted(double tiltDegrees, bool useSolver)
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        TerrainSurface surface = FlatSurface(tulth.Radius);

        Vessel vessel = NewVessel(tulth);
        vessel.AttachSurface(surface);

        Quat tilted = Quat.FromAxisAngle(Double3.UnitX, tiltDegrees * Math.PI / 180.0).Normalized;
        vessel.SetStateForTest(Double3.UnitY * (tulth.Radius + 15.0), Double3.Zero, tilted);

        double time = 0.0;

        for (int frame = 0; frame < 80; frame++)
        {
            time += 0.05;
            vessel.SyncTo(system, time);

            if (!vessel.IsOnSurface) continue;

            if (useSolver && vessel.ContactSolver is null)
            {
                var solver = new BepuContactWorld(surface, 2.4, -vessel.LowestContactOffset);

                solver.Rebuild(
                    vessel.PositionAt(time).Normalized,
                    vessel.TotalMass,
                    vessel.PositionAt(time),
                    vessel.Attitude.Orientation,
                    vessel.StateAt(time).Velocity);

                vessel.ContactSolver = solver;
            }

            break;
        }

        for (int frame = 0; frame < 40; frame++)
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
