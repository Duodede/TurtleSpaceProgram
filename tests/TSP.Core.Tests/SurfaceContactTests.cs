using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.World;

namespace TSP.Core.Tests;

/// <summary>
/// 地面接触的契约测试。
///
/// 这些测试的关键不是“能不能编译”，而是三个手感底线：
///   1. 放上去不会沉进地里；
///   2. 松手后能自己停住，不会一直抖/漂；
///   3. 推油门能离地，离地后回到原来的解析轨道模式。
/// </summary>
public sealed class SurfaceContactTests
{
    [Fact]
    public void PlaceOnSurface_ShouldRestAboveTerrain()
    {
        (StarSystem system, CelestialBody tulth) = World();
        TerrainSurface surface = FlatSurface(tulth.Radius);
        Vessel vessel = NewVessel(tulth);

        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        Assert.True(vessel.IsOnSurface);
        Assert.True(vessel.SurfaceAltitude >= 0.0,
            $"放置后不应该穿地，实际净空 {vessel.SurfaceAltitude:F3} m");
    }

    [Fact]
    public void RestingVessel_ShouldNotSinkOrDrift()
    {
        (StarSystem system, CelestialBody tulth) = World();
        TerrainSurface surface = FlatSurface(tulth.Radius);
        Vessel vessel = NewVessel(tulth);

        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);

        double expectedRadius = surface.RadiusAt(Double3.UnitY) + vessel.Assembly!.CenterOfMassHeight;

        // 10 秒足够让弹簧从 5 cm 净空压到静平衡；再久一点检查有没有持续漂移。
        vessel.SyncTo(system, 10.0);

        Assert.True(vessel.IsOnSurface, "静置的船不应该自己脱离地面");

        double radius = vessel.PositionAt(10.0).Length;
        Assert.InRange(radius, expectedRadius - 0.10, expectedRadius + 0.10);

        Assert.InRange(vessel.SurfaceAltitude, -0.05, 0.10);
        Assert.True(vessel.StateAt(10.0).Velocity.Length < 0.05,
            $"静置后速度应该接近 0，实际 {vessel.StateAt(10.0).Velocity.Length:F4} m/s");
    }

    [Fact]
    public void LandedVessel_ShouldTakeOffWhenThrottleOpens()
    {
        (StarSystem system, CelestialBody tulth) = World();
        TerrainSurface surface = FlatSurface(tulth.Radius);
        Vessel vessel = NewVessel(tulth);

        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);
        vessel.Control.Throttle = 1.0;

        // 1 秒：推力 60 kN，总重约 15.7 kN，净加速度约 12.6 m/s²。
        // 扣掉 0.15 s 的起落架卸载时间，至少也应该离地几米。
        vessel.SyncTo(system, 1.0);

        Assert.False(vessel.IsOnSurface, "满油门 1 秒后应该已经离地");
        Assert.True(vessel.SurfaceAltitude > 1.0,
            $"离地高度应该大于 1 m，实际 {vessel.SurfaceAltitude:F2} m");
        Assert.True(vessel.StateAt(1.0).Velocity.Length > 1.0,
            "离地后应该有明显的上升速度");

        // 垂直起飞时角动量≈0，拟合不出开普勒轨道；这时必须以物理状态为准。
        // 若掉回旧轨道，位置会瞬移到 200 km 高空。
        double radius = vessel.PositionAt(1.0).Length;
        double surfaceRadius = surface.RadiusAt(Double3.UnitY) + vessel.Assembly!.CenterOfMassHeight;

        Assert.InRange(radius, surfaceRadius + 1.0, surfaceRadius + 100.0);
    }

    [Fact]
    public void BodyWithoutTerrain_ShouldUseSphereCollision()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tunar = system.Require("tunar");

        var lander = new Vessel(
            id: "tunar-lander",
            displayName: "Tunar Lander",
            body: tunar,
            orbit: new Orbit(
                new OrbitalElements(tunar.Radius + 10_000.0, 0.0, 0.0, 0.0, 0.0, 0.0),
                tunar.GravitationalParameter),
            assembly: VesselAssembly.Default(),
            propellantMass: 0.0);

        // 卫星没有高度场；放置/碰撞必须退回平均半径球面，
        // 不能拿母星的 TerrainSurface 去套。
        lander.PlaceOnSurface(Double3.UnitY, time: 0.0);
        lander.SyncTo(system, 5.0);

        Assert.True(lander.IsOnSurface);
        Assert.InRange(lander.SurfaceAltitude, -0.05, 0.10);

        double radius = lander.PositionAt(5.0).Length;
        double expected = tunar.Radius + lander.Assembly!.CenterOfMassHeight;
        Assert.InRange(radius, expected - 0.10, expected + 0.10);
    }

    [Fact]
    public void ImpactingOrbit_ShouldSwitchToSurfaceMode()
    {
        (StarSystem system, CelestialBody tulth) = World();
        TerrainSurface surface = FlatSurface(tulth.Radius);
        Vessel vessel = NewVessel(tulth);

        // 从 100 m 高度、近零横向速度自由落体：0.05 s 步长下几秒内必然撞地。
        // 不能用 e=0 的圆轨道——那是“贴着 100 m 绕圈”，永远不会撞地。
        Double3 dropPosition = Double3.UnitX * (tulth.Radius + 100.0);
        Double3 dropVelocity = Double3.UnitZ * 5.0;
        Orbit drop = Orbit.FromStateVectors(
            dropPosition, dropVelocity, tulth.GravitationalParameter, 0.0);

        var falling = new Vessel(
            id: "falling",
            displayName: "Falling",
            body: tulth,
            orbit: drop,
            assembly: VesselAssembly.Default(),
            propellantMass: 0.0);

        falling.AttachSurface(surface);
 
        // 按 20 Hz 逐帧推进，模拟真实主循环；一口气跳到 20 s 会跨过撞击瞬间，
        // 测不出“进入接触模式后能不能稳住”。
        // 注意天体在自转：赤道地面相对惯性系有约 465 m/s 的随转速度，落地后会先在摩擦下
        // 滑行一段（μ·g ≈ 7.8 m/s²，约 1 分钟）才被地面带成共转，所以这里要推到 100 s。
        for (double t = 0.05; t <= 100.0; t += 0.05)
            falling.SyncTo(system, t);

        Assert.True(falling.IsOnSurface, "自由落体应该被地形接住");
        Assert.InRange(falling.SurfaceAltitude, -0.10, 0.20);
        // 天体在自转：撞地后相对地面静止，但惯性系里带着随转速度 Ω×r（赤道约 465 m/s）。
        Assert.True(falling.GroundVelocityAt(100.0).Length < 0.20,
            $"撞地后应该相对地面停住，实际相对地面速度 {falling.GroundVelocityAt(100.0).Length:F2} m/s");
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

        // 全 0 灰度 + maxElevation 0 ⇒ 半径恒等于 meanRadius 的完美球面。
        // 先把“接触求解”单独验对，再去看真实地形。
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
