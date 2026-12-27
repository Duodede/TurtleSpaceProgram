using System;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Physics;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 外形气动模型（FAR 风格轴对称体）的契约：
/// 阻力随马赫数与外形变化、攻角产生法向力与压心力矩、旋转产生气动阻尼、点火降低底部阻力。
/// </summary>
public sealed class AerodynamicsTests
{
    private const double SoundSpeed = 340.0;

    private static AirData ForwardAir(Double3 relativeVelocity, double rho)
    {
        double speed = relativeVelocity.Length;
        double q = 0.5 * rho * speed * speed;
        return new AirData(true, 0.0, rho, 101_325.0, SoundSpeed, q, speed / SoundSpeed,
            Double3.Zero, relativeVelocity);
    }

    private static ForceAccumulator Evaluate(
        VesselAssembly assembly,
        Double3 relativeVelocity,
        double rho = 1.225,
        double thrustFraction = 0.0,
        Double3? angularVelocityBody = null)
    {
        VehicleGeometry geometry = VehicleGeometry.FromAssembly(assembly, assembly.PropellantCapacity);
        MassProperties mass = MassProperties.FromAssembly(assembly, assembly.PropellantCapacity);
        var context = new AeroContext(
            ForwardAir(relativeVelocity, rho),
            mass,
            geometry,
            Quat.Identity,
            0.0,
            PhysicsConstants.FixedDt,
            angularVelocityBody ?? Double3.Zero,
            thrustFraction);
        var forces = new ForceAccumulator();
        ShapeAerodynamics.Instance.Accumulate(context, ref forces);
        return forces;
    }

    private static double AxialDragCoefficient(
        VesselAssembly assembly, double speed, double rho = 1.225, double thrustFraction = 0.0)
    {
        ForceAccumulator result = Evaluate(assembly, new Double3(0.0, speed, 0.0), rho, thrustFraction);
        VehicleGeometry geometry = VehicleGeometry.FromAssembly(assembly, assembly.PropellantCapacity);
        double q = 0.5 * rho * speed * speed;
        return Math.Abs(result.Force.Y) / (q * geometry.ReferenceArea);
    }

    [Fact]
    public void ShapeAerodynamics_ZeroAirOrZeroSpeed_HasNoForce()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        VehicleGeometry geometry = VehicleGeometry.FromAssembly(assembly, assembly.PropellantCapacity);
        MassProperties mass = MassProperties.FromAssembly(assembly, assembly.PropellantCapacity);

        var forces = new ForceAccumulator();
        ShapeAerodynamics.Instance.Accumulate(
            new AeroContext(
                new AirData(true, 0.0, 1.225, 101_325.0, SoundSpeed, 0.0, 0.0, Double3.Zero, Double3.Zero),
                mass,
                geometry,
                Quat.Identity,
                0.0,
                PhysicsConstants.FixedDt,
                Double3.Zero,
                0.0),
            ref forces);
        Assert.Equal(0.0, forces.Force.Length, 12);
        Assert.Equal(0.0, forces.Torque.Length, 12);

        var vacuum = new AeroContext(
            AirData.Vacuum(0.0, Double3.Zero, new Double3(0.0, 100.0, 0.0)),
            mass,
            geometry,
            Quat.Identity,
            0.0,
            PhysicsConstants.FixedDt,
            Double3.Zero,
            0.0);
        forces.Clear();
        ShapeAerodynamics.Instance.Accumulate(vacuum, ref forces);
        Assert.Equal(0.0, forces.Force.Length, 12);
    }

    [Fact]
    public void ShapeAerodynamics_AxialFlow_DragOpposesMotion_AndRisesThroughSupersonic()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        ForceAccumulator subsonic = Evaluate(assembly, new Double3(0.0, 100.0, 0.0));
        ForceAccumulator supersonic = Evaluate(assembly, new Double3(0.0, 400.0, 0.0));

        Assert.True(subsonic.Force.Y < -1_000.0);
        Assert.True(supersonic.Force.Y < -100_000.0);
        Assert.Equal(0.0, subsonic.Force.X, 9);
        Assert.Equal(0.0, subsonic.Force.Z, 9);
        // 轴对称体在零攻角下没有绕质心的俯仰/偏航力矩。
        Assert.Equal(0.0, subsonic.Torque.Length, 6);

        double cdSubsonic = AxialDragCoefficient(assembly, 100.0);
        double cdSupersonic = AxialDragCoefficient(assembly, 400.0);
        Assert.InRange(cdSubsonic, 0.15, 0.45);
        Assert.True(cdSupersonic > cdSubsonic * 1.5, $"supersonic Cd {cdSupersonic} should exceed subsonic {cdSubsonic}");
    }

    [Fact]
    public void ShapeAerodynamics_NoseShape_ReducesSubsonicAxialDrag()
    {
        VesselAssembly fullRocket = VesselAssembly.Default();
        VesselAssembly tankOnly = VesselAssembly.Stack("tank", PartCatalog.Tank);

        double rocketCd = AxialDragCoefficient(fullRocket, 100.0);
        double bluntCd = AxialDragCoefficient(tankOnly, 100.0);

        Assert.True(bluntCd > rocketCd * 2.0, $"blunt tank Cd {bluntCd} should be much higher than rocket {rocketCd}");
    }

    [Fact]
    public void ShapeAerodynamics_ThrustReducesBaseDrag()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        double coastCd = AxialDragCoefficient(assembly, 100.0, 1.225, 0.0);
        double poweredCd = AxialDragCoefficient(assembly, 100.0, 1.225, 1.0);

        Assert.True(poweredCd < coastCd);
        Assert.True(poweredCd > 0.05);
    }

    [Fact]
    public void ShapeAerodynamics_AngleOfAttack_ProducesLiftAndDestabilizingTorque()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        double alpha = 5.0 * Math.PI / 180.0;
        Double3 velocity = new(100.0 * Math.Sin(alpha), 100.0 * Math.Cos(alpha), 0.0);
        ForceAccumulator result = Evaluate(assembly, velocity);

        // 侧滑的 +X 速度被法向力抵抗。
        Assert.True(result.Force.X < -1_000.0);
        Assert.True(result.Force.Y < -1_000.0);
        // 压心在湿质心之上 → 力矩把船头推离来流（静不稳定，符合无尾翼圆柱箭体）。
        Assert.True(result.Torque.Z > 0.0);

        double alpha15 = 15.0 * Math.PI / 180.0;
        ForceAccumulator larger = Evaluate(
            assembly,
            new Double3(100.0 * Math.Sin(alpha15), 100.0 * Math.Cos(alpha15), 0.0));
        Assert.True(Math.Abs(larger.Force.X) > Math.Abs(result.Force.X) * 2.0);
        Assert.True(larger.Torque.Z > result.Torque.Z * 2.0);
    }

    [Fact]
    public void ShapeAerodynamics_NinetyDegreeCrossflow_MatchesSideAreaDrag()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        VehicleGeometry geometry = VehicleGeometry.FromAssembly(assembly, assembly.PropellantCapacity);

        ForceAccumulator result = Evaluate(assembly, new Double3(100.0, 0.0, 0.0));
        double q = 0.5 * 1.225 * 100.0 * 100.0;
        double expected = q * ShapeAerodynamics.Instance.CrossflowDragCoefficient * geometry.SideArea;

        Assert.InRange(result.Force.X, -expected * 1.05, -expected * 0.95);
        Assert.InRange(Math.Abs(result.Force.Y), 0.0, expected * 0.02);
    }

    [Fact]
    public void ShapeAerodynamics_AngularVelocity_ProducesPitchAndRollDamping()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        Double3 forward = new(0.0, 200.0, 0.0);

        ForceAccumulator pitch = Evaluate(assembly, forward, angularVelocityBody: new Double3(0.0, 0.0, 0.2));
        Assert.True(pitch.Torque.Z < 0.0);

        ForceAccumulator yaw = Evaluate(assembly, forward, angularVelocityBody: new Double3(0.2, 0.0, 0.0));
        Assert.True(yaw.Torque.X < 0.0);
        Assert.Equal(Math.Abs(pitch.Torque.Z), Math.Abs(yaw.Torque.X), 3);

        ForceAccumulator roll = Evaluate(assembly, forward, angularVelocityBody: new Double3(0.0, 0.5, 0.0));
        Assert.True(roll.Torque.Y < 0.0);
    }

    [Fact]
    public void ShapeAerodynamics_IsSymmetricUnderYaw()
    {
        VesselAssembly assembly = VesselAssembly.Default();
        double alpha = 8.0 * Math.PI / 180.0;
        double lateral = 120.0 * Math.Sin(alpha);
        double axial = 120.0 * Math.Cos(alpha);

        ForceAccumulator pitchUp = Evaluate(assembly, new Double3(lateral, axial, 0.0));
        ForceAccumulator yaw = Evaluate(assembly, new Double3(0.0, axial, lateral));

        Assert.Equal(Math.Abs(pitchUp.Force.X), Math.Abs(yaw.Force.Z), 3);
        Assert.Equal(pitchUp.Force.Y, yaw.Force.Y, 3);
        Assert.Equal(Math.Abs(pitchUp.Torque.Z), Math.Abs(yaw.Torque.X), 3);
    }

    [Fact]
    public void ShapeAerodynamics_PoweredPointedRocket_CanPassTransonicAtLowAltitude()
    {
        // 低空 ~5 km、Ma 1.2、发动机工作中：尖头细长箭体的阻力必须低于 60 kN 推力，
        // 否则再入/上升段永远卡在跨声速；底部阻力不能把被发动机喷管遮住的贮箱底环重复计入。
        VesselAssembly assembly = VesselAssembly.Default();
        VehicleGeometry geometry = VehicleGeometry.FromAssembly(assembly, assembly.PropellantCapacity);
        MassProperties mass = MassProperties.FromAssembly(assembly, assembly.PropellantCapacity);
        const double alt = 5_000.0;
        const double sound = 340.0;
        const double mach = 1.2;
        double speed = mach * sound;
        double rho = 1.225 * Math.Exp(-alt / 8500.0);
        double p = 101_325.0 * Math.Exp(-alt / 8500.0);
        double q = 0.5 * rho * speed * speed;
        var air = new AirData(true, alt, rho, p, sound, q, mach, Double3.Zero, new Double3(0.0, speed, 0.0));
        var forces = new ForceAccumulator();
        ShapeAerodynamics.Instance.Accumulate(
            new AeroContext(air, mass, geometry, Quat.Identity, 0.0, PhysicsConstants.FixedDt, Double3.Zero, 1.0),
            ref forces);

        double drag = Math.Abs(forces.Force.Y);
        double cd = drag / (q * geometry.ReferenceArea);
        Assert.True(drag < 60_000.0, $"5 km Ma1.2 powered drag {drag / 1000.0:F1} kN should stay below 60 kN thrust");
        Assert.InRange(cd, 0.08, 0.15);
    }
}
