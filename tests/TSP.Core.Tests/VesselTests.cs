using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

public class VesselTests
{
    private const double EarthMu = 3.986004418e14;
    private const double ParkingRadius = 6_571_000.0;

    private static Vessel CreateVessel() => CreateVessel(TolarSystem.Create().Require("tulth"));

    private static Vessel CreateVessel(CelestialBody body) => new(
        id: "tulsat-1",
        displayName: "Tulsat-1",
        body: body,
        orbit: new Orbit(new OrbitalElements(ParkingRadius, 0.001, 0.5, 0.0, 0.0, 0.0), body.GravitationalParameter),
        dryMass: 2_000.0,
        propellantMass: 1_500.0,
        thrust: 60_000.0,
        exhaustVelocity: 3_200.0);

    [Fact]
    public void 剩余DeltaV符合齐奥尔科夫斯基公式()
    {
        Vessel vessel = CreateVessel();

        double expected = 3_200.0 * Math.Log(3_500.0 / 2_000.0);
        Assert.Equal(expected, vessel.DeltaVRemaining, 6);
        Assert.InRange(vessel.DeltaVRemaining, 1_700.0, 1_850.0);
    }

    [Fact]
    public void 质量与流量自洽()
    {
        Vessel vessel = CreateVessel();

        Assert.Equal(3_500.0, vessel.TotalMass, 6);
        Assert.Equal(60_000.0 / 3_200.0, vessel.MassFlowRate, 9);
        Assert.Equal(1_500.0 / (60_000.0 / 3_200.0), vessel.BurnTimeRemaining, 6);
    }

    [Fact]
    public void 顺行加速后速度恰好增加指定量()
    {
        Vessel vessel = CreateVessel();
        Double3 before = vessel.VelocityAt(0.0);
        double speedBefore = before.Length;

        vessel.DeltaVAlongPrograde(0.0, 100.0);

        Double3 after = vessel.VelocityAt(0.0);
        Assert.Equal(speedBefore + 100.0, after.Length, 6);
    }

    [Fact]
    public void 加速后轨道变大且近点抬升()
    {
        Vessel vessel = CreateVessel();
        double aBefore = vessel.Orbit.Elements.SemiMajorAxis;
        double rpBefore = vessel.Orbit.PeriapsisRadius;

        // t=0 处于近点，此处顺行加速：该点仍是新轨道的近点，远点抬高
        vessel.DeltaVAlongPrograde(0.0, 100.0);

        double aAfter = vessel.Orbit.Elements.SemiMajorAxis;
        Assert.True(aAfter > aBefore, $"半长轴应增大：{aBefore:G6} → {aAfter:G6}");
        Assert.InRange(vessel.Orbit.PeriapsisRadius, rpBefore - 1.0, rpBefore + 1.0);
        Assert.True(vessel.Orbit.ApoapsisRadius > aBefore, "远点应被抬高");
    }

    [Fact]
    public void 推进剂按齐奥尔科夫斯基扣除()
    {
        Vessel vessel = CreateVessel();
        const double dv = 250.0;

        vessel.DeltaVAlongPrograde(0.0, dv);

        double expectedMass = 3_500.0 * Math.Exp(-dv / 3_200.0);
        Assert.Equal(expectedMass, vessel.TotalMass, 3);
        Assert.Equal(3_500.0 - expectedMass, 1_500.0 - vessel.PropellantMass, 3);
    }

    [Fact]
    public void 推进剂不足时拒绝机动且不改变轨道()
    {
        Vessel vessel = CreateVessel();
        Orbit before = vessel.Orbit;
        double propBefore = vessel.PropellantMass;

        Assert.Throws<InvalidOperationException>(() => vessel.DeltaVAlongPrograde(0.0, 100_000.0));

        Assert.Equal(before.Elements.SemiMajorAxis, vessel.Orbit.Elements.SemiMajorAxis, 6);
        Assert.Equal(propBefore, vessel.PropellantMass, 9);
    }

    [Fact]
    public void 连续机动的剩余DeltaV单调下降()
    {
        Vessel vessel = CreateVessel();
        double previous = vessel.DeltaVRemaining;

        for (int i = 0; i < 5; i++)
        {
            vessel.DeltaVAlongPrograde(0.0, 50.0);
            Assert.True(vessel.DeltaVRemaining < previous,
                $"第 {i + 1} 次机动后 Δv 未下降：{previous:F2} → {vessel.DeltaVRemaining:F2}");
            previous = vessel.DeltaVRemaining;
        }
    }

    [Fact]
    public void 预测机动不改变飞船状态()
    {
        Vessel vessel = CreateVessel();
        Orbit before = vessel.Orbit;

        Orbit predicted = vessel.PredictImpulse(0.0, new Double3(0.0, 0.0, 100.0));

        Assert.Equal(before.Elements.SemiMajorAxis, vessel.Orbit.Elements.SemiMajorAxis, 6);
        Assert.NotEqual(before.Elements.Inclination, predicted.Elements.Inclination);
    }

    // ── SOI 切换 ──────────────────────────────────────────────

    [Fact]
    public void 低轨飞船长时间运行不切换SOI()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        Vessel vessel = CreateVessel(tulth);

        for (int i = 0; i < 200; i++)
            vessel.UpdateSoi(system, i * 600.0);

        Assert.Same(tulth, vessel.Body);
        Assert.Equal(0, vessel.SoiChangeCount);
    }

    [Fact]
    public void 高轨飞船越过SOI后归属父天体()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        // 远点 1.5e9 m，远超 Tulth 的 SOI（约 9.24e8 m）
        var orbit = new Orbit(
            new OrbitalElements(1.0e9, 0.5, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        var vessel = new Vessel(
            "probe", "Probe", tulth, orbit,
            dryMass: 500.0, propellantMass: 100.0, thrust: 10_000.0, exhaustVelocity: 3_000.0);

        double? exit = SoiTransition.TimeToExit(orbit, tulth.SphereOfInfluence, 0.0);
        Assert.NotNull(exit);

        double end = exit!.Value * 1.1;
        const int steps = 400;
        for (int i = 1; i <= steps; i++)
            vessel.UpdateSoi(system, end * i / steps);

        Assert.Same(system.Root, vessel.Body);
        Assert.True(vessel.SoiChangeCount >= 1, "应当至少发生一次 SOI 切换");
    }

    [Fact]
    public void 切换SOI的瞬间世界坐标连续()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        var orbit = new Orbit(
            new OrbitalElements(1.0e9, 0.5, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        var vessel = new Vessel(
            "probe", "Probe", tulth, orbit,
            dryMass: 500.0, propellantMass: 100.0, thrust: 10_000.0, exhaustVelocity: 3_000.0);

        double? exit = SoiTransition.TimeToExit(orbit, tulth.SphereOfInfluence, 0.0);
        Assert.NotNull(exit);

        // 取一个刚越过边界的时刻。注意必须在**同一时刻**比较切换前后，
        // 否则会把"飞船 10 秒飞了 300 km"误判成坐标跳变。
        double t = exit!.Value * 1.001;

        Double3 positionBefore = vessel.WorldPositionAt(t);
        Double3 velocityBefore = vessel.WorldVelocityAt(t);

        Assert.True(vessel.UpdateSoi(system, t), "应当发生 SOI 切换");
        Assert.Same(system.Root, vessel.Body);

        Double3 positionAfter = vessel.WorldPositionAt(t);
        Double3 velocityAfter = vessel.WorldVelocityAt(t);

        Assert.True(positionBefore.NearlyEquals(positionAfter, 1.0),
            $"位置不连续：跳变 {positionBefore.DistanceTo(positionAfter):G6} m");
        Assert.True(velocityBefore.NearlyEquals(velocityAfter, 1e-6),
            $"速度不连续：跳变 {velocityBefore.DistanceTo(velocityAfter):G6} m/s");
    }

    [Fact]
    public void 飞船轨道引力参数必须与所属天体一致()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        CelestialBody tolar = system.Root;

        var orbitAroundTolar = new Orbit(
            new OrbitalElements(2.0e11, 0.1, 0.0, 0.0, 0.0, 0.0),
            tolar.GravitationalParameter);

        Assert.Throws<ArgumentException>(() => new Vessel(
            "bad", "Bad", tulth, orbitAroundTolar,
            dryMass: 500.0, propellantMass: 100.0, thrust: 10_000.0, exhaustVelocity: 3_000.0));
    }

    [Fact]
    public void 滑行段高度跟随解析轨道而不是停在旧物理位置()
    {
        Vessel vessel = CreateVessel();
        double mu = vessel.Body.GravitationalParameter;
        double a = vessel.Orbit.Elements.SemiMajorAxis;
        double halfPeriod = Math.PI * Math.Sqrt(a * a * a / mu);

        // 半个周期后到远点，半径比历元位置抬升 2ae ≈ 13 km。
        double altitude = vessel.SurfaceAltitudeAt(halfPeriod);
        double radial = vessel.PositionAt(halfPeriod).Length - vessel.Body.Radius;

        Assert.InRange(Math.Abs(altitude - radial), 0.0, 20.0);
        Assert.True(Math.Abs(altitude - vessel.SurfaceAltitude) > 1_000.0,
            $"滑行段高度应随轨道变化，实际 {altitude:F1} m，旧缓存 {vessel.SurfaceAltitude:F1} m");
    }
}
