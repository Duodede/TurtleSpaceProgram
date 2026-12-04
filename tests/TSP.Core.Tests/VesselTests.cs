using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Vessels;
using Xunit;

namespace TSP.Core.Tests;

public class VesselTests
{
    private const double EarthMu = 3.986004418e14;
    private const double ParkingRadius = 6_571_000.0;

    private static Vessel CreateVessel() => new(
        id: "turtle-1",
        displayName: "Turtle-1",
        orbit: new Orbit(new OrbitalElements(ParkingRadius, 0.001, 0.5, 0.0, 0.0, 0.0), EarthMu),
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
}
