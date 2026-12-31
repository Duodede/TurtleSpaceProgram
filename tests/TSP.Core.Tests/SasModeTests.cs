using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// SAS 六个方向稳定模式：Prograde / Retrograde / Normal / AntiNormal / RadialOut / RadialIn。
///
/// 判据是"船头（体 +Y）最终指向该模式定义的方向"：
///   顺行 = v̂，逆行 = −v̂，法向 = (r×v)̂，反法向 = −(r×v)̂，
///   径向外 = r̂，径向内 = −r̂。
/// 符号写错一个就会变成"选顺行却朝逆行转"，但不崩不报错，所以每个都单独钉住。
/// </summary>
public class SasModeTests
{
    private const double ParkingRadius = 6_571_000.0;

    private static Vessel CreateVessel()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        var orbit = new Orbit(
            new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        return new Vessel("sas", "SAS probe", tulth, orbit, VesselAssembly.Default(), 1_500.0);
    }

    private static Vessel CreateInclinedVessel()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        var orbit = new Orbit(
            new OrbitalElements(ParkingRadius, 0.0, 0.5, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        return new Vessel("sas", "SAS probe", tulth, orbit, VesselAssembly.Default(), 1_500.0);
    }

    private static double AngleBetween(Double3 a, Double3 b) =>
        Math.Atan2(Double3.Cross(a, b).Length, Double3.Dot(a, b));

    private static (Double3 Prograde, Double3 Normal, Double3 Radial) BasisAt(Vessel vessel, double time)
    {
        OrbitState state = vessel.Orbit.StateAt(time);
        // Radial 是 OrbitBasis 的轨道径向（Prograde × Normal），不是位置方向。
        OrbitBasis basis = OrbitBasis.FromState(state.Position, state.Velocity);
        return (basis.Prograde, basis.Normal, basis.Radial);
    }

    [Theory]
    [InlineData(SasMode.Prograde)]
    [InlineData(SasMode.Retrograde)]
    [InlineData(SasMode.Normal)]
    [InlineData(SasMode.AntiNormal)]
    [InlineData(SasMode.RadialOut)]
    [InlineData(SasMode.RadialIn)]
    public void 六个方向模式都会把船头转到目标方向(SasMode mode)
    {
        Vessel vessel = CreateVessel();
        vessel.AttitudePhysicsEnabled = true;

        // 初始朝一个和六个目标都不同的方向，避免"本来就在目标上"假通过。
        vessel.AlignThrustAxis(new Double3(0.25, 0.35, 0.90).Normalized);

        (Double3 prograde, Double3 normal, Double3 radial) = BasisAt(vessel, 0.0);
        Double3 expected = mode switch
        {
            SasMode.Prograde => prograde,
            SasMode.Retrograde => -prograde,
            SasMode.Normal => normal,
            SasMode.AntiNormal => -normal,
            SasMode.RadialOut => radial,
            SasMode.RadialIn => -radial,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };

        Assert.True(AngleBetween(vessel.Attitude.ThrustAxisWorld, expected) > 0.3,
            $"初始姿态离 {mode} 目标太近，测试无意义");

        vessel.Sas = mode;

        for (int i = 0; i < 2_000; i++)
            vessel.StepAttitude(0.01);

        double error = AngleBetween(vessel.Attitude.ThrustAxisWorld, expected);

        Assert.True(error < 0.03,
            $"{mode} 没有对准目标方向：误差 {error * 180.0 / Math.PI:F2}° " +
            $"(实际 {vessel.Attitude.ThrustAxisWorld}，目标 {expected})");
        Assert.True(vessel.Attitude.AngularVelocity.Length < 0.03,
            $"{mode} 对准后角速度没有刹住：{vessel.Attitude.AngularVelocity.Length:F4} rad/s");
        Assert.Equal(mode, vessel.Sas);
    }

    [Fact]
    public void 方向模式按当前时刻重算目标_轨道前进后会跟到新的顺行()
    {
        Vessel vessel = CreateVessel();
        vessel.AttitudePhysicsEnabled = true;

        OrbitState atStart = vessel.Orbit.StateAt(0.0);
        vessel.AlignThrustAxis(atStart.Velocity.Normalized);
        vessel.Sas = SasMode.Prograde;

        // 先在 t=0 锁定顺行
        for (int i = 0; i < 600; i++)
            vessel.StepAttitude(0.01);

        // 把 SyncTo 推到 900 秒后（该处顺行方向已转过十几度），目标必须跟着轨道走。
        const double later = 900.0;
        vessel.SyncTo(TolarSystem.Create(), later);

        Double3 newPrograde = vessel.Orbit.StateAt(later).Velocity.Normalized;
        Double3 oldPrograde = atStart.Velocity.Normalized;

        Assert.True(AngleBetween(newPrograde, oldPrograde) > 0.05,
            "测试轨道在 900 秒后顺行方向应有明显变化");

        for (int i = 0; i < 2_000; i++)
            vessel.StepAttitude(0.01);

        double error = AngleBetween(vessel.Attitude.ThrustAxisWorld, newPrograde);
        double toOld = AngleBetween(vessel.Attitude.ThrustAxisWorld, oldPrograde);

        Assert.True(error < 0.03,
            $"Prograde 模式没有跟踪新时刻的顺行方向：误差 {error * 180.0 / Math.PI:F2}°");
        Assert.True(toOld > 0.03,
            "Prograde 仍指向旧时刻的顺行方向（目标没有按当前时刻重算）");
    }

    [Fact]
    public void 径向模式按轨道径向而不是地面上下()
    {
        // 椭圆轨道上位置径向与轨道径向（垂直于速度）夹角 = 飞行路径角，明显不同。
        // 若误用位置径向（地面上下），椭圆轨道选 RadialOut 会指向蓝半球中心而不是轨道径向。
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        var orbit = new Orbit(
            new OrbitalElements(
                semiMajorAxis: ParkingRadius,
                eccentricity: 0.4,
                inclination: 0.0,
                ascendingNode: 0.0,
                argumentOfPeriapsis: 0.0,
                meanAnomalyAtEpoch: 1.0),
            tulth.GravitationalParameter);

        OrbitState state = orbit.StateAt(0.0);
        OrbitBasis basis = OrbitBasis.FromState(state.Position, state.Velocity);
        Double3 groundUp = state.Position.Normalized;

        double separation = AngleBetween(basis.Radial, groundUp);
        Assert.True(separation > 0.05,
            $"测试轨道上轨道径向与地面上下只差 {separation * 180.0 / Math.PI:F2}°，无法区分两种定义");

        var vessel = new Vessel("ecc", "Ecc probe", tulth, orbit, VesselAssembly.Default(), 1_500.0);
        vessel.AttitudePhysicsEnabled = true;
        vessel.AlignThrustAxis(groundUp);
        vessel.Sas = SasMode.RadialOut;

        for (int i = 0; i < 2_000; i++)
            vessel.StepAttitude(0.01);

        double toOrbital = AngleBetween(vessel.Attitude.ThrustAxisWorld, basis.Radial);
        double toGround = AngleBetween(vessel.Attitude.ThrustAxisWorld, groundUp);

        Assert.True(toOrbital < 0.03,
            $"RadialOut 没有对准轨道径向：误差 {toOrbital * 180.0 / Math.PI:F2}°");
        Assert.True(toGround > separation * 0.5,
            $"RadialOut 指向了地面上下而不是轨道径向：离轨道径向 {toOrbital * 180.0 / Math.PI:F2}°，离地面向上 {toGround * 180.0 / Math.PI:F2}°");
    }

    [Fact]
    public void 速度为零时顺行模式退回保持而不乱转()
    {
        Vessel vessel = CreateVessel();
        vessel.AttitudePhysicsEnabled = true;

        // 静止 + 物理状态权威：速度为零，Prograde/Retrograde/Normal 都没有定义。
        vessel.SetStateForTest(
            new Double3(ParkingRadius, 0.0, 0.0),
            Double3.Zero,
            Quat.Identity);

        vessel.Sas = SasMode.Prograde;

        for (int i = 0; i < 100; i++)
            vessel.StepAttitude(0.01);

        Assert.True(vessel.Attitude.AngularVelocity.Length < 1e-9,
            $"没有速度时顺行模式不该产生力矩：ω={vessel.Attitude.AngularVelocity.Length:E3}");
    }

    [Fact]
    public void SAS表面参考系按相对地面速度定向并与轨道口径区分()
    {
        // 用 30° 倾角轨道：赤道顺行圆轨的速度与地面随转速度同向，只剩大小差（方向 0°），
        // 测不出"指向对不对"；倾斜轨道才有明显方向差。
        Vessel vessel = CreateInclinedVessel();
        vessel.AttitudePhysicsEnabled = true;
        CelestialBody tulth = vessel.Body;

        OrbitState at = vessel.Orbit.StateAt(0.0);
        Double3 orbitVelocity = at.Velocity;
        Double3 surfaceVelocity = orbitVelocity - tulth.SurfaceVelocityAt(at.Position);
        Double3 orbitPrograde = orbitVelocity.Normalized;
        Double3 surfacePrograde = surfaceVelocity.Normalized;

        // 200 km 赤道低轨：≈3500 m/s 相对自转地面 ≈530 m/s，方向差约 8°，必须能分辨出来。
        Assert.True(AngleBetween(orbitPrograde, surfacePrograde) > 0.03,
            $"轨道顺行与地面顺行太接近（{AngleBetween(orbitPrograde, surfacePrograde) * 180.0 / Math.PI:F1}°），测试无意义");

        vessel.AlignThrustAxis(new Double3(0.2, 0.9, 0.3).Normalized);
        vessel.Sas = SasMode.Prograde;
        vessel.SasFrame = SasReferenceFrame.Surface;

        for (int i = 0; i < 2_000; i++)
            vessel.StepAttitude(0.01);

        double toSurface = AngleBetween(vessel.Attitude.ThrustAxisWorld, surfacePrograde);
        double toOrbit = AngleBetween(vessel.Attitude.ThrustAxisWorld, orbitPrograde);

        Assert.True(toSurface < 0.03,
            $"SURFACE 参考系下 Prograde 没有指向相对地面顺行：误差 {toSurface * 180.0 / Math.PI:F2}°");
        Assert.True(toOrbit > 0.03,
            $"SURFACE 参考系下 Prograde 仍指向轨道顺行（差 {toOrbit * 180.0 / Math.PI:F2}°），参考系没有生效");
    }

    [Fact]
    public void SAS切回轨道参考系后指向轨道顺行()
    {
        Vessel vessel = CreateInclinedVessel();
        vessel.AttitudePhysicsEnabled = true;

        OrbitState at = vessel.Orbit.StateAt(0.0);
        Double3 orbitPrograde = at.Velocity.Normalized;
        Double3 surfacePrograde = (at.Velocity - vessel.Body.SurfaceVelocityAt(at.Position)).Normalized;

        vessel.AlignThrustAxis(new Double3(0.2, 0.9, 0.3).Normalized);
        vessel.Sas = SasMode.Prograde;
        vessel.SasFrame = SasReferenceFrame.Orbit;

        for (int i = 0; i < 2_000; i++)
            vessel.StepAttitude(0.01);

        double toOrbit = AngleBetween(vessel.Attitude.ThrustAxisWorld, orbitPrograde);
        double toSurface = AngleBetween(vessel.Attitude.ThrustAxisWorld, surfacePrograde);

        Assert.True(toOrbit < 0.03,
            $"ORBIT 参考系下 Prograde 没有指向轨道顺行：误差 {toOrbit * 180.0 / Math.PI:F2}°");
        Assert.True(toSurface > 0.03,
            $"ORBIT 参考系下 Prograde 却指向地面顺行（差 {toSurface * 180.0 / Math.PI:F2}°）");
    }

    [Theory]
    [InlineData(SasMode.Target)]
    [InlineData(SasMode.AntiTarget)]
    public void 目标模式把船头转向目标方向及其反向(SasMode mode)
    {
        Vessel vessel = CreateVessel();
        vessel.AttitudePhysicsEnabled = true;
        vessel.AlignThrustAxis(new Double3(0.25, 0.35, 0.90).Normalized);

        Double3 toTarget = new Double3(0.60, -0.30, 0.74).Normalized;
        Double3 expected = mode == SasMode.Target ? toTarget : -toTarget;
        Assert.True(AngleBetween(vessel.Attitude.ThrustAxisWorld, expected) > 0.3,
            "初始姿态离目标方向太近，测试无意义");

        vessel.SasTargetDirection = toTarget;
        vessel.Sas = mode;

        for (int i = 0; i < 2_000; i++)
            vessel.StepAttitude(0.01);

        double error = AngleBetween(vessel.Attitude.ThrustAxisWorld, expected);
        Assert.True(error < 0.03,
            $"{mode} 没有对准目标方向：误差 {error * 180.0 / Math.PI:F2}°");
        Assert.True(vessel.Attitude.AngularVelocity.Length < 0.03,
            $"{mode} 对准后角速度没有刹住：{vessel.Attitude.AngularVelocity.Length:F4} rad/s");
    }

    [Fact]
    public void SAS目标参考系按相对目标速度定向()
    {
        Vessel vessel = CreateInclinedVessel();
        vessel.AttitudePhysicsEnabled = true;
        OrbitState at = vessel.Orbit.StateAt(0.0);
        Double3 orbitPrograde = at.Velocity.Normalized;
        Double3 surfacePrograde = (at.Velocity - vessel.Body.SurfaceVelocityAt(at.Position)).Normalized;

        // 选一个与轨道顺行/地面顺行都明显不同的相对目标速度方向（模拟追近另一艘船）。
        Double3 relativeDirection = new Double3(0.30, 0.20, 0.93).Normalized;
        Assert.True(AngleBetween(relativeDirection, orbitPrograde) > 0.2,
            "测试方向与轨道顺行太接近，无法区分参考系");
        Assert.True(AngleBetween(relativeDirection, surfacePrograde) > 0.2,
            "测试方向与地面顺行太接近，无法区分参考系");

        vessel.SasTargetRelativeVelocity = relativeDirection * 650.0;
        vessel.SasFrame = SasReferenceFrame.Target;
        vessel.Sas = SasMode.Prograde;
        vessel.AlignThrustAxis(new Double3(0.2, 0.9, 0.3).Normalized);

        for (int i = 0; i < 2_000; i++)
            vessel.StepAttitude(0.01);

        double toTarget = AngleBetween(vessel.Attitude.ThrustAxisWorld, relativeDirection);
        double toOrbit = AngleBetween(vessel.Attitude.ThrustAxisWorld, orbitPrograde);
        Assert.True(toTarget < 0.03,
            $"TARGET 参考系下 Prograde 没有指向相对目标速度：误差 {toTarget * 180.0 / Math.PI:F2}°");
        Assert.True(toOrbit > 0.03,
            $"TARGET 参考系下 Prograde 仍指向轨道顺行（差 {toOrbit * 180.0 / Math.PI:F2}°），参考系没有生效");

        // 法向也必须从同一个相对目标速度推出（位置径向 × 相对目标速度）。
        OrbitBasis basis = OrbitBasis.FromState(at.Position, relativeDirection);
        Double3 expectedNormal = basis.Normal;
        vessel.Sas = SasMode.Normal;
        for (int i = 0; i < 2_000; i++)
            vessel.StepAttitude(0.01);

        double normalError = AngleBetween(vessel.Attitude.ThrustAxisWorld, expectedNormal);
        Assert.True(normalError < 0.03,
            $"TARGET 参考系下 Normal 没有从相对目标速度推出：误差 {normalError * 180.0 / Math.PI:F2}°");
    }
}
