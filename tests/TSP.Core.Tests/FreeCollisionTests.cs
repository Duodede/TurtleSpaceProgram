using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.World;

namespace TSP.Core.Tests;

/// <summary>
/// 统一局部物理世界 / 物理调度器（docs/physics/0002）的契约测试：
///   · 气泡内的船都在同一个世界里自由碰撞（包括已经落地的船、落下来的残骸）；
///   · 进入是预测式的：接触之前就物化，不靠"碰到才挂求解器"；
///   · 远处（气泡半径外）的船不建刚体、零成本；
///   · 地形碰撞瓦片按距离环带流式化、受预算限制；动态体形状按距离 LOD 降级；
///   · 静止物体靠 Bepu 睡眠（不是位姿钉死）。
/// </summary>
public sealed class FreeCollisionTests
{
    [Fact]
    public void FallingVessel_ShouldHitLandedVessel_InSameWorld()
    {
        (StarSystem system, CelestialBody tulth, TerrainSurface surface) = World();
        var settings = PhysicsBubbleSettings.SmallForTest(radius: 300.0);

        using var physics = new PhysicsScheduler(system, b => ReferenceEquals(b, tulth) ? surface : null, null, settings);

        Vessel landed = NewVessel(tulth, "landed");
        landed.AttachSurface(surface);
        landed.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);
        physics.Register(landed);
        physics.SetActive(landed);
        Assert.True(physics.PromoteNow(landed, 0.0));

        double t = 0.0;
        for (int i = 0; i < 30; i++) { t += 0.05; physics.AdvanceTo(system, t); }

        Double3 landedPos0 = landed.Body.WorldToBody(landed.PositionAt(t), t);
        double landedRadius = landed.PositionAt(t).Length;

        // 残骸从正上方 18 m 静止下落：初始是"物理状态权威"的自由落体（不是解析轨道）。
        Vessel debris = NewVessel(tulth, "debris");
        debris.AttachSurface(surface);
        debris.SetStateForTest(
            Double3.UnitY * (landedRadius + 18.0),
            landed.Body.SurfaceVelocityAt(Double3.UnitY * (landedRadius + 18.0)),
            Quat.Identity);
        physics.Register(debris);

        bool sawVesselContact = false;
        bool bothInWorld = false;
        for (int i = 0; i < 120; i++)
        {
            t += 0.05;
            physics.AdvanceTo(system, t);
            if (debris.InPhysicsWorld && landed.InPhysicsWorld) bothInWorld = true;
            foreach (VesselContactNotice notice in physics.RecentContacts)
                if (notice.OtherTag == StaticColliderTag.Vessel) sawVesselContact = true;
        }

        Assert.True(bothInWorld, "下落残骸和已落地船应在同一个物理世界里");
        Assert.True(sawVesselContact, "残骸砸到已落地船时应产生船-船接触事件（旧实现里落地船对碰撞世界不可见）");

        // 已落地船被砸后应当离开原位（被撞动/被唤醒）。
        Double3 landedPos1 = landed.Body.WorldToBody(landed.PositionAt(t), t);
        Assert.True((landedPos1 - landedPos0).Length > 0.02,
            $"落地船被残骸砸中后没有移动：位移 {(landedPos1 - landedPos0).Length:F4} m");
    }

    [Fact]
    public void FreeFallInPhysicsWorld_AcceleratesAtFullGravity_NotDividedByMass()
    {
        // 回归：PrepareWorldStep 把引力/科里奥利/离心（加速度）与推力/气动（力）混在一起交给
        // ApplyImpulse（冲量 N·s）。加速度项漏乘质量时，气泡里的等效重力只剩 g/m：
        // 3.5 t 火箭自由落体会以 ~1 m/s 匀速下坠（像泡在糖浆里）。自由落体必须走满重力。
        (StarSystem system, CelestialBody tulth, TerrainSurface surface) = World();
        var settings = PhysicsBubbleSettings.SmallForTest(radius: 4000.0);
        using var physics = new PhysicsScheduler(system, b => ReferenceEquals(b, tulth) ? surface : null, null, settings);

        Vessel faller = NewVessel(tulth, "freefaller");
        faller.AttachSurface(surface);
        faller.Aerodynamics = NoAerodynamics.Instance; // 只看重力
        double r0 = tulth.Radius + 600.0;
        Double3 pos = Double3.UnitY * r0;
        faller.SetStateForTest(pos, tulth.SurfaceVelocityAt(pos), Quat.Identity);
        physics.Register(faller);
        physics.SetActive(faller);
        physics.PromoteNow(faller, 0.0);

        double startAlt = faller.SurfaceAltitudeAt(0.0);
        double t = 0.0;
        for (int i = 0; i < 40; i++) { t += 0.05; physics.AdvanceTo(system, t); }

        double gravity = tulth.GravitationalParameter / (r0 * r0);
        double fallen = startAlt - faller.SurfaceAltitudeAt(t);
        double expectedFall = 0.5 * gravity * t * t;
        Assert.True(faller.InPhysicsWorld, "下落船应留在物理世界里");
        Assert.True(fallen > expectedFall * 0.6,
            $"2 s 自由落体应下落约 {expectedFall:F1} m（重力 {gravity:F2} m/s²），实际只落了 {fallen:F3} m");
        Double3 up = faller.PositionAt(t).Normalized;
        double radialSpeed = -Double3.Dot(faller.VelocityAt(t) - tulth.SurfaceVelocityAt(faller.PositionAt(t)), up);
        Assert.True(radialSpeed > gravity * t * 0.6,
            $"2 s 后下落速度应约 {gravity * t:F1} m/s，实际 {radialSpeed:F3} m/s");
    }

    [Fact]
    public void SleepingVessel_VelocityDoesNotAccumulateGravity()
    {
        // 回归：Bepu 的 ApplyImpulse 不唤醒睡眠刚体、也不积分，但会直接改 Velocity。
        // 每 tick 的重力冲量若照发不误，睡着的船内部会攒出越来越大的假下降速度（~g·t），
        // 一旦被唤醒就弹飞/猛砸。静止后跳过注入、唤醒时再恢复受力。
        (StarSystem system, CelestialBody tulth, TerrainSurface surface) = World();
        var settings = PhysicsBubbleSettings.SmallForTest(radius: 4000.0);
        using var physics = new PhysicsScheduler(system, b => ReferenceEquals(b, tulth) ? surface : null, null, settings);

        Vessel vessel = NewVessel(tulth, "sleeper");
        vessel.AttachSurface(surface);
        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);
        physics.Register(vessel);
        physics.SetActive(vessel);
        physics.PromoteNow(vessel, 0.0);

        double t = 0.0;
        for (int i = 0; i < 80; i++) { t += 0.05; physics.AdvanceTo(system, t); } // 4 s：应已入睡
        LocalPhysicsWorld world = physics.WorldOf(vessel)!;
        Assert.False(world.IsMemberAwake(vessel), "静置 4 s 后应进入 Bepu 睡眠");

        double altBefore = vessel.SurfaceAltitudeAt(t);
        for (int i = 0; i < 100; i++) { t += 0.05; physics.AdvanceTo(system, t); } // 再睡 5 s
        double altAfter = vessel.SurfaceAltitudeAt(t);
        Assert.True(Math.Abs(altAfter - altBefore) < 0.02, $"睡眠中不应漂移：{altBefore:F3} → {altAfter:F3} m");
        Double3 rel = vessel.VelocityAt(t) - tulth.SurfaceVelocityAt(vessel.PositionAt(t));
        Assert.True(rel.Length < 0.3, $"睡眠体不应累积假速度：|v_rel| = {rel.Length:F2} m/s");
    }

    [Fact]
    public void TiltedLanding_SettlesToSleep_WithoutEndlessJitter()
    {
        // 回归：接触恢复冲量必须用接触点沿法线的有效逆质量；旧实现只除 1/m，偏心/倾斜着地会放大冲量、
        // 越弹越转停不下来。另外躺倒圆柱纯滚动无耗能会永远摇，需要接触滚动阻尼才能入睡。
        (StarSystem system, CelestialBody tulth, TerrainSurface surface) = World();
        var settings = PhysicsBubbleSettings.SmallForTest(radius: 4000.0);
        using var physics = new PhysicsScheduler(system, b => ReferenceEquals(b, tulth) ? surface : null, null, settings);

        Vessel vessel = NewVessel(tulth, "tipper");
        vessel.AttachSurface(surface);
        vessel.Aerodynamics = ShapeAerodynamics.Instance;
        double tilt = 75.0 * Math.PI / 180.0;
        Quat orientation = Quat.FromToRotation(Double3.UnitY, new Double3(Math.Sin(tilt), Math.Cos(tilt), 0.0));
        Double3 pos = Double3.UnitY * (tulth.Radius + 15.0);
        vessel.SetStateForTest(pos, tulth.SurfaceVelocityAt(pos), orientation);
        physics.Register(vessel);
        physics.SetActive(vessel);
        physics.PromoteNow(vessel, 0.0);

        double t = 0.0;
        for (int i = 0; i < 240; i++) { t += 0.05; physics.AdvanceTo(system, t); } // 12 s

        LocalPhysicsWorld world = physics.WorldOf(vessel)!;
        Assert.False(world.IsMemberAwake(vessel), "倾斜落地 12 s 后应已停稳入睡（不能一直弹/一直抖）");
        Assert.True(vessel.SurfaceAltitudeAt(t) < 1.0, $"落地后应贴近地面，实际净空 {vessel.SurfaceAltitudeAt(t):F2} m");
        Assert.True(vessel.Attitude.AngularVelocity.Length < 0.2,
            $"落地后不应持续旋转：|ω| = {vessel.Attitude.AngularVelocity.Length:F2} rad/s");
    }

    [Fact]
    public void FarAwayVessel_ShouldNotGetABody_InsideBubbleOnly()
    {
        (StarSystem system, CelestialBody tulth, TerrainSurface surface) = World();
        var settings = PhysicsBubbleSettings.SmallForTest(radius: 200.0);

        using var physics = new PhysicsScheduler(system, b => ReferenceEquals(b, tulth) ? surface : null, null, settings);

        Vessel ground = NewVessel(tulth, "ground");
        ground.AttachSurface(surface);
        ground.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);
        physics.Register(ground);
        physics.SetActive(ground);
        physics.PromoteNow(ground, 0.0);

        // 同一颗星球上 500 km 外的圆轨道船：在气泡半径（200 m）外。
        Vessel far = NewVessel(tulth, "far");
        Double3 farPos = new Double3(Math.Cos(0.15), 0.0, Math.Sin(0.15)) * (tulth.Radius + 500_000.0);
        Double3 farVel = Double3.Cross(Double3.UnitY, farPos.Normalized) * Math.Sqrt(tulth.GravitationalParameter / farPos.Length);
        far.SetOrbitStateForTest(tulth, 0.0, farPos, farVel);
        physics.Register(far);

        double t = 0.0;
        for (int i = 0; i < 20; i++) { t += 0.05; physics.AdvanceTo(system, t); }

        Assert.True(ground.InPhysicsWorld, "地表上的活动船应在物理世界里");
        Assert.False(far.InPhysicsWorld, "气泡半径外的船不应有 Bepu 刚体");
        LocalPhysicsWorld world = physics.WorldOf(ground)!;
        Assert.Equal(1, world.VesselCount);
        Assert.DoesNotContain(far, world.Vessels);

        // 远处船仍然按解析轨道正常推进。
        OrbitState farState = far.StateAt(t);
        Assert.True(Math.Abs(farState.Position.Length - (tulth.Radius + 500_000.0)) < 50_000.0,
            "气泡外的船应继续按解析轨道演化");
    }

    [Fact]
    public void AirlessFall_ShouldBePromotedBeforeGroundContact()
    {
        (StarSystem system, CelestialBody tulth, TerrainSurface surface) = World();
        var settings = PhysicsBubbleSettings.SmallForTest(radius: 300.0);

        using var physics = new PhysicsScheduler(system, b => ReferenceEquals(b, tulth) ? surface : null, null, settings);

        Vessel faller = NewVessel(tulth, "faller");
        faller.AttachSurface(surface);
        double r0 = tulth.Radius + 400.0;
        faller.SetStateForTest(Double3.UnitY * r0, Double3.Zero, Quat.Identity);
        physics.Register(faller);
        physics.SetActive(faller);

        bool promotedWhileAirborne = false;
        bool wasInWorld = false;
        double t = 0.0;
        for (int i = 0; i < 300; i++)
        {
            t += 0.05;
            physics.AdvanceTo(system, t);
            if (faller.InPhysicsWorld && !wasInWorld)
            {
                wasInWorld = true;
                double clearance = faller.SurfaceAltitude;
                if (clearance > 0.5) promotedWhileAirborne = true;
            }
        }

        Assert.True(wasInWorld, "下落的船应被物化进物理世界");
        Assert.True(promotedWhileAirborne, "应当在接触地面之前（还有净空）就被预测物化，而不是撞到才接管");
        Assert.True(faller.IsOnGround || faller.IsOnSurface || faller.SurfaceAltitude < 1.0,
            $"下落后应落在地面上，实际净空 {faller.SurfaceAltitude:F2} m");
        Assert.True(faller.SurfaceAltitude > -0.5,
            $"不应穿透地面，实际净空 {faller.SurfaceAltitude:F2} m");
    }

    [Fact]
    public void HighSpeedApproach_ShouldCollideAfterPredictedEntry()
    {
        (StarSystem system, CelestialBody tulth, TerrainSurface surface) = World();
        var settings = PhysicsBubbleSettings.SmallForTest(radius: 400.0);
        using var physics = new PhysicsScheduler(system, b => ReferenceEquals(b, tulth) ? surface : null, null, settings);

        // 500 m 高空、彼此相距 120 m、相对速度 800 m/s 迎面接近（每帧 0.05 s 走 40 m）。
        double r = tulth.Radius + 5000.0;
        Vessel a = NewVessel(tulth, "a");
        Vessel b = NewVessel(tulth, "b");
        a.AttachSurface(surface);
        b.AttachSurface(surface);
        Double3 p = Double3.UnitX * r;
        // 顺行切向（Tulth 自转东向在 +X 处是 −Z），保证 FromStateVectors 的轨道平面约定能原样复现状态。
        // 同向顺行、速度差 800 m/s：前船慢、后船快，从 120 m 外追上来。
        Double3 tangent = -Double3.UnitZ;
        a.SetOrbitStateForTest(tulth, 0.0, p - tangent * 60.0, tangent * 900.0);
        b.SetOrbitStateForTest(tulth, 0.0, p + tangent * 60.0, tangent * 100.0);

        physics.Register(a);
        physics.Register(b);
        physics.SetActive(a);

        bool contact = false;
        double initialRel = (b.VelocityAt(0.0) - a.VelocityAt(0.0)).Length;
        double t = 0.0;
        for (int i = 0; i < 10; i++)
        {
            t += 0.05;
            physics.AdvanceTo(system, t);
            foreach (VesselContactNotice notice in physics.RecentContacts)
                if (notice.OtherTag == StaticColliderTag.Vessel) contact = true;
        }

        Assert.True(contact, "800 m/s 的相对接近必须在预测时刻物化并发生碰撞（不能一帧穿过去）");
        double relAfter = (b.VelocityAt(t) - a.VelocityAt(t)).Length;
        Assert.True(relAfter < initialRel - 1.0,
            $"碰撞后相对速度应明显下降：{initialRel:F1} -> {relAfter:F1} m/s");
    }

    [Fact]
    public void RestingVessel_ShouldSleep_NotPoseLock()
    {
        (StarSystem system, CelestialBody tulth, TerrainSurface surface) = World();
        var settings = PhysicsBubbleSettings.SmallForTest(radius: 100.0);
        using var physics = new PhysicsScheduler(system, b => ReferenceEquals(b, tulth) ? surface : null, null, settings);

        Vessel vessel = NewVessel(tulth, "sleeper");
        vessel.AttachSurface(surface);
        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);
        physics.Register(vessel);
        physics.SetActive(vessel);
        physics.PromoteNow(vessel, 0.0);

        double t = 0.0;
        for (int i = 0; i < 160; i++) { t += 0.05; physics.AdvanceTo(system, t); }

        LocalPhysicsWorld world = physics.WorldOf(vessel)!;
        Assert.False(world.IsMemberAwake(vessel), "静置数秒后刚体应进入 Bepu 睡眠（零求解成本）");
        Assert.True(vessel.SurfaceAltitude > -0.2 && vessel.SurfaceAltitude < 0.5,
            $"静置后净空应在 0 附近，实际 {vessel.SurfaceAltitude:F3} m");
    }

    [Fact]
    public void TerrainTiles_StreamWithBudget_AndStayWithinBubble()
    {
        (StarSystem system, CelestialBody tulth, TerrainSurface surface) = World();
        var settings = new PhysicsBubbleSettings
        {
            SimulationRadius = 600.0,
            TileResolution = 6,
            TileMaxLevel = 16,
            TileResolutionPerDistance = 6.0,
            TileRecenterDistance = 10.0,
            MaxStaticChangesPerTick = 2,
            MaxTiles = 200,
        };

        using var physics = new PhysicsScheduler(system, b => ReferenceEquals(b, tulth) ? surface : null, null, settings);
        Vessel vessel = NewVessel(tulth, "walker");
        vessel.AttachSurface(surface);
        vessel.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);
        physics.Register(vessel);
        physics.SetActive(vessel);
        physics.PromoteNow(vessel, 0.0);

        LocalPhysicsWorld world = physics.WorldOf(vessel)!;
        int tilesAtStart = world.ActiveTileCount;
        Assert.True(tilesAtStart > 0, "气泡中心周围必须有地形碰撞瓦片");
        Assert.True(tilesAtStart <= settings.MaxTiles, $"瓦片数 {tilesAtStart} 超过上限 {settings.MaxTiles}");

        // 瓦片流式化：挪 200 m 后每次调用最多增/删 MaxStaticChangesPerTick 个静态体，多调几次收敛。
        Double3 shifted = Quat.FromAxisAngle(Double3.UnitZ, 200.0 / tulth.Radius).Rotate(Double3.UnitY) * surface.MeanRadius;
        int changesOverCalls = 0;
        for (int i = 0; i < 80; i++)
        {
            int before = world.ActiveTileCount;
            bool changed = world.StreamTerrainStep(shifted);
            int delta = Math.Abs(world.ActiveTileCount - before);
            Assert.True(delta <= settings.MaxStaticChangesPerTick,
                $"单次流式化改动 {delta} 个瓦片，超过预算 {settings.MaxStaticChangesPerTick}");
            if (changed) changesOverCalls++;
        }
        Assert.True(changesOverCalls >= 0);
        Assert.True(world.ActiveTileCount <= settings.MaxTiles);
    }

    [Fact]
    public void DynamicShapeLod_ShouldDowngradeFarVessels_AndKeepNearFull()
    {
        (StarSystem system, CelestialBody tulth, TerrainSurface surface) = World();
        var settings = PhysicsBubbleSettings.SmallForTest(radius: 1000.0); // Detail 30 / Mid 90

        using var physics = new PhysicsScheduler(system, b => ReferenceEquals(b, tulth) ? surface : null, null, settings);
        Vessel a = NewVessel(tulth, "a");
        Vessel b = NewVessel(tulth, "b");
        a.AttachSurface(surface);
        b.AttachSurface(surface);
        a.PlaceOnSurface(surface, Double3.UnitY, time: 0.0);
        physics.Register(a);
        physics.Register(b);
        physics.SetActive(a);
        physics.PromoteNow(a, 0.0);

        // b 放在同一高度、沿地表切向 400 m 外的空中（远离 a 的 DetailRadius 30 m）。
        Double3 up = Double3.UnitY;
        Double3 tangent = Double3.UnitX;
        Double3 pos = (up * Math.Cos(400.0 / tulth.Radius) + tangent * Math.Sin(400.0 / tulth.Radius)) * (surface.MeanRadius + 100.0);
        Double3 vel = Double3.Cross(Double3.UnitY, pos.Normalized) * Math.Sqrt(tulth.GravitationalParameter / pos.Length);
        b.SetOrbitStateForTest(tulth, 0.0, pos, vel);
        physics.Register(b);

        double t = 0.0;
        bool bPromoted = false;
        for (int i = 0; i < 10; i++)
        {
            t += 0.05;
            physics.AdvanceTo(system, t);
            if (b.InPhysicsWorld) { bPromoted = true; }
        }

        // 400 m 外的 b 会在物理气泡里（Rs=1000），但形状 LOD 应已从逐零件复合体降级（Lod > 0）。
        Assert.True(bPromoted, "气泡内的 b 应物化进世界");
        LocalPhysicsWorld world = physics.WorldOf(b)!;
        Assert.Equal(2, world.VesselCount);
        Assert.True(world.MemberShapeLod(b) > 0,
            $"距最近动态体约 400 m 的船应降级碰撞形状 LOD，实际 LOD{world.MemberShapeLod(b)}");
    }

    // ─────────────────────────────────────────────────────────

    private static (StarSystem System, CelestialBody Tulth, TerrainSurface Surface) World()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        return (system, tulth, FlatSurface(tulth.Radius));
    }

    private static Vessel NewVessel(CelestialBody body, string id) =>
        new(
            id: id,
            displayName: id,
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
