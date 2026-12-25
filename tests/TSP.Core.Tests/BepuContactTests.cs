using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.World;

namespace TSP.Core.Tests;

/// <summary>
/// Bepu 接手地面接触后的行为契约。
///
/// 沿用 <see cref="SurfaceContactTests"/> 的三条手感底线（不沉、不漂、能起飞），
/// 但物理由 Bepu 推进，用来判断"替换值不值"。
/// </summary>
public sealed class BepuContactTests
{
    [Fact]
    public void BepuSolver_ShouldRestAboveTerrain_WithoutSinking()
    {
        (StarSystem system, CelestialBody tulth) = World();
        TerrainSurface surface = FlatSurface(tulth.Radius);
        Vessel vessel = NewVessel(tulth);

        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        using var solver = new BepuContactWorld(surface, HullWidth(vessel), -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        vessel.SyncTo(system, 2.0);

        Assert.True(vessel.IsOnSurface, "Bepu 求解后仍应判定在地面上");
        // 盒底与真实船底对齐后，落地净空应当贴着 0（允许接触弹簧的几厘米沉降）。
        Assert.InRange(vessel.SurfaceAltitude, -0.2, 0.4);
    }

    [Fact]
    public void BepuSolver_ShouldNotDrift_WhenResting()
    {
        (StarSystem system, CelestialBody tulth) = World();
        TerrainSurface surface = FlatSurface(tulth.Radius);
        Vessel vessel = NewVessel(tulth);

        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        using var solver = new BepuContactWorld(surface, HullWidth(vessel), -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        vessel.SyncTo(system, 10.0);

        Double3 position = vessel.PositionAt(10.0);

        // 水平漂移：理想球面上应该几乎为零。
        double radial = position.Length;
        double horizontal = Math.Sqrt(Math.Max(0.0, position.LengthSquared - radial * radial));

        Assert.True(horizontal < 0.5, $"静置 10 秒后水平漂移 {horizontal:F3} m");
        Assert.True(vessel.StateAt(10.0).Velocity.Length < 0.1,
            $"静置后速度应该接近 0，实际 {vessel.StateAt(10.0).Velocity.Length:F4} m/s");
    }

    [Fact]
    public void BepuSolver_ShouldLiftOff_WhenThrottleOpens()
    {
        (StarSystem system, CelestialBody tulth) = World();
        TerrainSurface surface = FlatSurface(tulth.Radius);
        Vessel vessel = NewVessel(tulth);

        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        using var solver = new BepuContactWorld(surface, HullWidth(vessel), -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        vessel.Control.Throttle = 1.0;

        vessel.SyncTo(system, 1.5);

        double startRadius = surface.RadiusAt(Double3.UnitY) + vessel.Assembly!.CenterOfMassHeight;
        double radius = vessel.PositionAt(1.5).Length;

        // 关键：离地后必须真的退出地面模式，否则轨道不更新、地图不画线。
        Assert.False(vessel.IsOnSurface, "离地后 IsOnSurface 应当为 false");

        Assert.True(radius > startRadius + 0.5,
            $"满油门 1.5 秒后应该离地，实际只高出 {radius - startRadius:F3} m；" +
            $"求解器推力 {vessel.LastSolverThrust:F1} N，烧了吗={vessel.IsBurning}，姿态={vessel.Attitude.ThrustAxisWorld}");
    }

    [Fact]
    public void BepuSolver_ShouldAcceptPilotTorque_WhileOnGround()
    {
        // 地面模式以前直接 `if (_onSurface) return 0`，姿态控制完全失效。
        // 接到 Bepu 之后，SAS/手动的力矩必须以角冲量注入刚体。
        (StarSystem system, CelestialBody tulth) = World();
        TerrainSurface surface = FlatSurface(tulth.Radius);
        Vessel vessel = NewVessel(tulth);

        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        using var solver = new BepuContactWorld(surface, HullWidth(vessel), -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        // 姿态物理默认是关的（Viewer 会显式打开），测试里必须自己开。
        vessel.AttitudePhysicsEnabled = true;
        vessel.Control.Pitch = 1.0;

        double maxAngular = 0.0;
        double maxTorque = 0.0;
        Double3 angularAtPeak = Double3.Zero;

        for (int i = 0; i < 20; i++)
        {
            vessel.SyncTo(system, (i + 1) * 0.05);
            double angularSpeed = vessel.Attitude.AngularVelocity.Length;
            if (angularSpeed > maxAngular)
            {
                maxAngular = angularSpeed;
                angularAtPeak = vessel.Attitude.AngularVelocity;
            }

            maxTorque = Math.Max(maxTorque, vessel.LastAttitudeTorque);
        }

        Assert.True(maxTorque > 1.0, $"地面手动输入应当算出控制力矩，实际 {maxTorque:F2} N·m");
        Assert.True(maxAngular > 1e-4, $"应当真的被转动，实际最大角速度 {maxAngular:E2} rad/s");

        // Pitch 应当绕**体 X 轴**。力矩用错坐标系时，转的是别的轴——
        // 表现就是"按 W/S 船在滚转"。
        // 取角速度峰值时刻判方向：加了头锥后整船惯量/质心上移，接触摩擦在 1 s 末
        // 已把残余角速度压到 ~1e-4 量级，末帧的方向噪声大，不能代表力矩轴。
        Double3 angular = angularAtPeak;

        Assert.True(Math.Abs(angular.X) > Math.Abs(angular.Y) * 3.0,
            $"Pitch 应当主要绕体 X 转，峰值角速度 (x={angular.X:E3}, y={angular.Y:E3}, z={angular.Z:E3}) " +
            $"maxAngular={maxAngular:E2} maxTorque={maxTorque:F1}");
    }

    /// <summary>
    /// 静置锁：贴地静止后刚体位姿必须被原样保持（不只是把速度清零），任何残余的接触/气动微力
    /// 都不能再让它缓慢滑动或左右摇摆；给油门时锁必须立刻释放，否则无法起飞。
    /// </summary>
    [Fact]
    public void BepuSolver_RestLock_ShouldHoldPoseUntilThrust()
    {
        (StarSystem system, CelestialBody tulth) = World();
        TerrainSurface surface = FlatSurface(tulth.Radius);
        Vessel vessel = NewVessel(tulth);

        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        using var solver = new BepuContactWorld(surface, HullWidth(vessel), -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitY, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        vessel.SyncTo(system, 2.0);
        Assert.True(solver.RestLocked, "贴地静置 2 秒后应已进入静置锁");

        Double3 lockedPosition = solver.Position;
        Quat lockedOrientation = solver.Orientation;

        // 10 秒没有任何操作：位姿必须逐位不变（旧的"清零速度"做法在缓坡上会 ratchet 滑动）。
        vessel.SyncTo(system, 12.0);
        Assert.True(solver.RestLocked, "无指令时静置锁不应自己解开");
        Assert.True((solver.Position - lockedPosition).Length < 1e-9,
            $"静置锁期间位置发生了漂移：{(solver.Position - lockedPosition).Length:E3} m");
        Assert.True((solver.Orientation.Rotate(Double3.UnitY) - lockedOrientation.Rotate(Double3.UnitY)).Length < 1e-9,
            "静置锁期间姿态发生了变化");

        // 开油门必须释放锁并正常离地。
        vessel.Control.Throttle = 1.0;
        vessel.SyncTo(system, 13.5);
        Assert.False(solver.RestLocked, "给油门后静置锁必须释放");
        Assert.False(vessel.IsOnSurface, "解锁后满油门应当离地");
    }

    /// <summary>
    /// 渲染位置必须与地形处在同一自转相位：StateAt 按当前速度外推到展示时刻，而不是晚一个 tick 的插值。
    /// 旧实现下，赤道附近静止的船在地固系里会整体落后地表 Ω×r·dt（约 2~4 m），
    /// 相当于火箭不在自己的落脚点上。
    /// </summary>
    [Fact]
    public void RenderedPosition_ShouldShareTerrainRotationPhase()
    {
        (StarSystem system, CelestialBody tulth) = World();
        TerrainSurface surface = FlatSurface(tulth.Radius);
        Vessel vessel = NewVessel(tulth);

        vessel.PlaceOnSurface(surface, Double3.UnitX, time: 0.0);

        using var solver = new BepuContactWorld(surface, HullWidth(vessel), -vessel.LowestContactOffset);
        solver.Rebuild(Double3.UnitX, vessel.TotalMass, vessel.PositionAt(0.0), vessel.Attitude.Orientation);
        vessel.ContactSolver = solver;

        vessel.SyncTo(system, 2.0);

        // 静止点选在赤道：Ω×R 最大（Tulth 约 212 m/s），晚一个 tick 就是米级错位。
        Double3 baseline = tulth.WorldToBody(vessel.StateAt(2.0).Position, 2.0);
        double[] phases = [0.0, 0.25 * Vessel.PhysicsStep, 0.5 * Vessel.PhysicsStep, 0.75 * Vessel.PhysicsStep];
        foreach (double lead in phases)
        {
            double time = 2.0 + lead;
            Double3 displayed = tulth.WorldToBody(vessel.StateAt(time).Position, time);
            double horizontal = (displayed - baseline).Length;
            Assert.True(horizontal < 5e-3,
                $"展示位置在帧相位 {lead / Vessel.PhysicsStep:F2} tick 处偏离静置位置 {horizontal:F3} m（展示时刻与地形相位不一致）");
        }
    }

    // ─────────────────────────────────────────────────────────

    private static double HullWidth(Vessel vessel) => 2.4;

    private static double HullHeight(Vessel vessel)
    {
        // 盒子必须贴合真实接触点：质心到底部的距离才是半高。
        // 用 CenterOfMassHeight 当半高会把船垫高一大截（实测 1.7 m）。
        // 盒子以质心为中心，所以半高必须等于"质心到船底"的距离。
        // 用 (highest - lowest) 会让盒底悬空一大截。
        double lowest = vessel.LowestContactOffset;

        return Math.Max(1.0, -lowest * 2.0);
    }

    private static (StarSystem System, CelestialBody Tulth) World()
    {
        StarSystem system = TolarSystem.Create();
        return (system, system.Require("tulth"));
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
