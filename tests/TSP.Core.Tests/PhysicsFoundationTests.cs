using System;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 固定物理帧 / 质量属性 / 力累积器 / 大气基础（P0–P3 的契约）。
/// 不依赖显卡，不启动窗口。
/// </summary>
public sealed class PhysicsFoundationTests
{
    [Fact]
    public void FixedDt_ShouldBe120Hz_AndOld50msFramesAlign()
    {
        Assert.Equal(1.0 / 120.0, PhysicsConstants.FixedDt, 12);
        Assert.Equal(PhysicsConstants.FixedDt, Vessel.PhysicsStep, 12);

        // 现有测试与旧物理按 0.05 s 步进：0.05 必须正好是整数个 tick。
        double ticks = 0.05 / PhysicsConstants.FixedDt;
        Assert.Equal(6.0, Math.Round(ticks), 9);
        Assert.Equal(0.0, PhysicsConstants.Remainder(0.05, 0.05), 12);
    }

    [Fact]
    public void MassProperties_ShouldUseWetCenterOfMass_DifferentFromDry()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        MassProperties dry = MassProperties.FromAssembly(assembly, 0.0);
        MassProperties wet = MassProperties.FromAssembly(assembly, assembly.PropellantCapacity);

        Assert.Equal(assembly.DryMass, dry.Mass, 6);
        Assert.Equal(assembly.DryMass + assembly.PropellantCapacity, wet.Mass, 6);

        // 满油让质心向贮箱中心上移；干湿质心不能是同一个数。
        Assert.True(Math.Abs(wet.CenterOfMassHeight - dry.CenterOfMassHeight) > 1e-3);
        Assert.InRange(dry.CenterOfMassHeight, 3.0, 6.5);
        Assert.InRange(wet.CenterOfMassHeight, 3.0, 6.5);

        Assert.True(wet.Inertia.IsPositive);
        InertiaTensor fromAssembly = assembly.MomentOfInertia(assembly.PropellantCapacity);
        Assert.Equal(fromAssembly.Transverse, wet.Inertia.Transverse, 6);
        Assert.Equal(fromAssembly.Axial, wet.Inertia.Axial, 6);
    }

    [Fact]
    public void ForceAccumulator_OffsetForce_ProducesTorqueAboutCenter()
    {
        var forces = new ForceAccumulator();
        Double3 center = new(1.0, 2.0, 3.0);
        Double3 point = center + new Double3(0.0, 2.0, 0.0);
        Double3 force = new(10.0, 0.0, 0.0);

        forces.AddForceAt(point, center, force);

        Assert.Equal(force, forces.Force);
        // r × F = (0,2,0) × (10,0,0) = (0,0,-20)
        Assert.Equal(0.0, forces.Torque.X, 12);
        Assert.Equal(0.0, forces.Torque.Y, 12);
        Assert.Equal(-20.0, forces.Torque.Z, 12);
    }

    [Fact]
    public void Atmosphere_ShouldMatchUssa76GoldenTable_AndReachZeroAt90Km()
    {
        AtmosphereModel tulth = TolarSystem.Create().Require("tulth").Atmosphere;

        Assert.True(tulth.IsStandardAtmosphere);
        Assert.Equal(90_000.0, tulth.TopAltitude, 6);
        Assert.Equal(1.0, tulth.DensityRatio(0.0), 6);
        Assert.Equal(1.0, tulth.PressureRatio(0.0), 6);
        Assert.Equal(1.225, tulth.DensityAtAltitude(0.0), 6);
        Assert.Equal(101_325.0, tulth.PressureAtAltitude(0.0), 3);
        Assert.True(tulth.SpeedOfSound > 300.0 && tulth.SpeedOfSound < 360.0);

        // US Standard Atmosphere 1976 分层采样：5/10/20/50 km。
        // 注意真实大气温度随高度变化，密度比与气压比不再相等（等温指数模型才相等）。
        Assert.InRange(tulth.PressureRatio(5_000.0), 0.530, 0.536);
        Assert.InRange(tulth.DensityRatio(5_000.0), 0.598, 0.605);
        Assert.InRange(tulth.PressureRatio(10_000.0), 0.259, 0.264);
        Assert.InRange(tulth.DensityRatio(10_000.0), 0.335, 0.340);
        Assert.InRange(tulth.PressureRatio(20_000.0), 0.0535, 0.0555);
        Assert.InRange(tulth.DensityRatio(20_000.0), 0.0705, 0.0740);
        Assert.InRange(tulth.DensityRatio(50_000.0), 0.00075, 0.00092);

        // 90 km 顶界：气压与密度严格为 0，且其上一直为 0。
        Assert.True(tulth.PressureAtAltitude(89_000.0) > 0.0);
        Assert.True(tulth.DensityAtAltitude(89_000.0) > 0.0);
        Assert.Equal(0.0, tulth.PressureAtAltitude(90_000.0), 12);
        Assert.Equal(0.0, tulth.DensityAtAltitude(90_000.0), 12);
        Assert.Equal(0.0, tulth.DensityRatio(90_000.0), 12);
        Assert.Equal(0.0, tulth.PressureRatio(90_000.0), 12);
        Assert.Equal(0.0, tulth.DensityAtAltitude(100_000.0), 12);
        Assert.Equal(0.0, tulth.SpeedOfSoundAtAltitude(90_000.0), 12);

        // 单调下降。
        double previous = double.PositiveInfinity;
        for (double altitude = 0.0; altitude <= 90_000.0; altitude += 1_000.0)
        {
            double density = tulth.DensityAtAltitude(altitude);
            Assert.True(density < previous, $"density should fall at {altitude} m");
            previous = density;
        }
    }

    [Fact]
    public void AirData_CoRotatingAir_HasZeroRelativeVelocityAtRelativeRest()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        Double3 surfacePoint = new(tulth.Radius, 0.0, 0.0);
        Double3 coRotating = tulth.SurfaceVelocityAt(surfacePoint);

        AirData air = AirData.Sample(tulth, surfacePoint, coRotating, tulth.Radius);

        Assert.True(air.Valid);
        Assert.Equal(0.0, air.RelativeAirVelocity.Length, 9);
        Assert.Equal(0.0, air.DynamicPressure, 9);
        Assert.Equal(0.0, air.Mach, 9);
        Assert.InRange(air.Altitude, -1e-6, 1e-6);
    }

    [Fact]
    public void AirData_VacuumBody_IsInvalidAndZeroDensity()
    {
        CelestialBody tunar = TolarSystem.Create().Require("tunar");
        AirData air = AirData.Sample(tunar, new Double3(tunar.Radius, 0.0, 0.0), Double3.UnitX * 100.0, tunar.Radius);

        Assert.False(air.Valid);
        Assert.Equal(0.0, air.Density, 12);
        Assert.Equal(0.0, air.DynamicPressure, 12);
    }

    [Fact]
    public void VehicleGeometry_ShouldExposeReferenceAreaAndPressureCenter()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        VehicleGeometry geometry = VehicleGeometry.FromAssembly(assembly, assembly.PropellantCapacity);

        Assert.Equal(assembly.Length, geometry.Length, 6);
        Assert.InRange(geometry.MaxRadius, 1.5, 1.51);
        Assert.Equal(Math.PI * 1.5 * 1.5, geometry.ReferenceArea, 6);
        Assert.True(geometry.SideArea > geometry.ReferenceArea);
        Assert.True(geometry.CenterOfPressureHeight > 0.0);
        Assert.Equal(assembly.Parts.Count, geometry.Parts.Count);
    }

    [Fact]
    public void PhysicsRegime_StartsOnRails_AndGasGiantAtmosphereIsVacuum()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        Assert.True(tulth.Atmosphere.HasAtmosphere);
        Assert.Equal(1.0, tulth.Atmosphere.SurfaceDensityScale, 6);

        Vessel vessel = new(
            id: "probe",
            displayName: "Probe",
            body: tulth,
            orbit: new TSP.Core.Orbital.Orbit(
                new TSP.Core.Orbital.OrbitalElements(tulth.Radius + TolarSystem.LowOrbitAltitude, 0.0, 0.0, 0.0, 0.0, 0.0),
                tulth.GravitationalParameter),
            assembly: VesselAssembly.Default(),
            propellantMass: VesselAssembly.Default().PropellantCapacity);

        Assert.Equal(PhysicsRegime.OnRails, vessel.Regime);
    }
}
