using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 姿态动力学的物理校验。
///
/// 这一批测试的共同思路：**每个断言都能用纸笔算出来**。
/// 姿态代码最容易出的问题不是崩溃，而是"看起来在转、其实能量不守恒"，
/// 那种错误只能靠解析解对照发现。
/// </summary>
public class AttitudeTests
{
    private const double ParkingRadius = 6_571_000.0;

    private static Vessel CreateVessel(double propellantMass = 1_500.0)
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        var orbit = new Orbit(
            new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        return new Vessel("t", "T", tulth, orbit, VesselAssembly.Default(), propellantMass);
    }

    /// <summary>两个方向之间的夹角（rad）。</summary>
    private static double AngleBetween(Double3 a, Double3 b) =>
        Math.Atan2(Double3.Cross(a, b).Length, Double3.Dot(a, b));

    [Fact]
    public void 常力矩下角加速度符合欧拉方程()
    {
        var inertia = new InertiaTensor(transverse: 20_000.0, axial: 5_000.0);
        AttitudeState attitude = AttitudeState.Identity;

        const double torque = 1_000.0;
        const double dt = 0.001;

        for (int i = 0; i < 1_000; i++)
            attitude.Integrate(new Double3(torque, 0.0, 0.0), inertia, dt);

        double expected = torque / inertia.Transverse * 1.0;
        Assert.Equal(expected, attitude.AngularVelocity.X, 9);
        Assert.Equal(0.0, attitude.AngularVelocity.Y, 12);
        Assert.Equal(0.0, attitude.AngularVelocity.Z, 12);
    }

    [Fact]
    public void 无外力矩时转角等于角速度乘时间()
    {
        // 绕主轴匀速旋转：陀螺项为零，转角应当严格等于 ω·t
        var inertia = new InertiaTensor(transverse: 20_000.0, axial: 5_000.0);
        var attitude = new AttitudeState
        {
            Orientation = Quat.Identity,
            AngularVelocity = new Double3(0.3, 0.0, 0.0),
        };

        Double3 before = attitude.ThrustAxisWorld;

        const double dt = 0.002;
        for (int i = 0; i < 1_000; i++)
            attitude.Integrate(Double3.Zero, inertia, dt);   // 2 秒

        double angle = AngleBetween(before, attitude.ThrustAxisWorld);
        Assert.Equal(0.6, angle, 6);   // 0.3 rad/s × 2 s
    }

    [Fact]
    public void 四元数在长时间积分后仍是单位长度()
    {
        var inertia = new InertiaTensor(transverse: 12_000.0, axial: 3_000.0);
        AttitudeState attitude = AttitudeState.Identity;

        for (int i = 0; i < 200_000; i++)
        {
            // 各轴都动起来，让陀螺项参与
            var torque = new Double3(
                500.0 * Math.Sin(i * 0.001),
                300.0 * Math.Cos(i * 0.0007),
                400.0 * Math.Sin(i * 0.0013));

            attitude.Integrate(torque, inertia, 0.002);
        }

        Assert.Equal(1.0, attitude.Orientation.LengthSquared, 10);
    }

    [Fact]
    public void 陀螺项会改变角速度方向且保持能量()
    {
        // 绕非主轴旋转：ω 与 I·ω 不平行，ω×(I·ω) ≠ 0 → 角速度方向会漂
        var inertia = new InertiaTensor(transverse: 20_000.0, axial: 5_000.0);
        var attitude = new AttitudeState
        {
            Orientation = Quat.Identity,
            AngularVelocity = new Double3(1.0, 0.2, 0.0),
        };

        double energyBefore = attitude.RotationalKineticEnergy(inertia);

        const double dt = 0.001;
        for (int i = 0; i < 1_000; i++)
            attitude.Integrate(Double3.Zero, inertia, dt);

        // ω = (1, 0.2, 0) 时 ω×(Iω) = (0, 0, −3000)，
        // 所以角速度会往 z 方向长，而 ωy 精确不变（αy = 0）。
        // 这个"哪一轴变、哪一轴不变"正是陀螺项的指纹。
        Assert.True(Math.Abs(attitude.AngularVelocity.Z) > 0.1,
            $"陀螺项没有生效：ωz = {attitude.AngularVelocity.Z:F6}");
        Assert.Equal(0.2, attitude.AngularVelocity.Y, 9);

        // 无力矩时转动动能必须守恒（半隐式积分会有一点点耗散，给 1e-3 相对容差）
        double energyAfter = attitude.RotationalKineticEnergy(inertia);
        Assert.True(Math.Abs(energyAfter - energyBefore) / energyBefore < 1e-3,
            $"能量不守恒：{energyBefore:F3} → {energyAfter:F3}");
    }

    [Fact]
    public void 反作用轮饱和后不再提供力矩()
    {
        var wheel = new ReactionWheelState();
        const double maxTorque = 100.0;
        const double maxMomentum = 200.0;

        // 力矩随饱和线性衰减，所以是**指数逼近**而不是线性攒满：
        // dh/dt = maxTorque·(1 − h/hmax)，时间常数 hmax/maxTorque = 2 s。
        // 跑 50 秒（25 个时间常数）才能说"真的满了"。
        const double dt = 0.01;
        for (int i = 0; i < 5_000; i++)
        {
            double available = wheel.AvailableTorque(maxTorque, maxMomentum, 1);
            wheel.Spin(new Double3(0.0, available, 0.0), dt);
        }

        Assert.True(wheel.Momentum.Length <= maxMomentum + 1e-6,
            $"轮子角动量超过上限：{wheel.Momentum.Length:F3}");

        Assert.True(wheel.Momentum.Length > maxMomentum * 0.99,
            $"轮子没有攒到接近饱和：{wheel.Momentum.Length:F3}");

        Assert.True(wheel.AvailableTorque(maxTorque, maxMomentum, 1) < maxTorque * 0.01,
            "饱和之后仍然能输出接近满力矩");
    }

    [Fact]
    public void 反作用轮与船体的角动量之和守恒()
    {
        // 绕纵轴（主轴）操作，陀螺项为零，可以直接把两者相加
        var inertia = new InertiaTensor(transverse: 20_000.0, axial: 5_000.0);
        var wheel = new ReactionWheelState();
        AttitudeState attitude = AttitudeState.Identity;

        var torque = new Double3(0.0, 200.0, 0.0);

        double before = wheel.Momentum.Y + inertia.Apply(attitude.AngularVelocity).Y;

        const double dt = 0.001;
        for (int i = 0; i < 500; i++)
        {
            wheel.Spin(torque, dt);
            attitude.Integrate(torque, inertia, dt);
        }

        double after = wheel.Momentum.Y + inertia.Apply(attitude.AngularVelocity).Y;
        Assert.Equal(before, after, 6);

        // 轮子靠反向加速把船体推着转：给船体 +τ，轮子自己攒 −τ
        Assert.True(wheel.Momentum.Y < 0.0, $"轮子角动量应为负，实际 {wheel.Momentum.Y:F3}");
        Assert.True(attitude.AngularVelocity.Y > 0.0);
    }

    [Fact]
    public void 万向节有偏转角速度上限()
    {
        var gimbal = GimbalState.Rest;

        // 目标远超行程，响应带宽开到很大：唯一限制应当是最快偏转角速度
        gimbal.Step(
            new Double3(1.0, 0.0, 0.0),
            range: 0.1,
            response: 500.0,
            slewRate: 1.0,   // rad/s
            dt: 0.01);

        Assert.True(gimbal.Deflection.Length <= 0.01 + 1e-9,
            $"一步转过 {gimbal.Deflection.Length:F4} rad，超过 1 rad/s × 0.01 s");
    }

    [Fact]
    public void 万向节偏转产生的力矩方向正确()
    {
        // δx > 0（喷口向 +X 偏），发动机在质心下方 → 力矩应当绕 +Z
        var gimbal = new GimbalState { Deflection = new Double3(0.05, 0.0, 0.0) };
        Double3 thrust = gimbal.ThrustDirection * 60_000.0;
        var engineOffset = new Double3(0.0, -1.5, 0.0);

        Double3 torque = Double3.Cross(engineOffset, thrust);

        Assert.True(torque.Z > 0.0, $"τz 应为正，实际 {torque.Z:F3}");
        Assert.Equal(0.0, torque.X, 6);
    }

    [Fact]
    public void 手动满舵时合力矩不超过可用总额()
    {
        Vessel vessel = CreateVessel();
        vessel.AttitudePhysicsEnabled = true;
        vessel.Control.Pitch = 1.0;
        vessel.Control.Roll = 1.0;
        vessel.Control.Yaw = 1.0;

        double torque = vessel.StepAttitude(0.01);

        double authority = vessel.Assembly!.ReactionWheelTorque;
        double limit = authority * Math.Sqrt(3.0) + 1e-6;

        Assert.True(torque <= limit, $"合力矩 {torque:F1} 超过上限 {limit:F1}");
        Assert.True(torque > 0.0, "满舵竟然没有力矩");
    }

    [Fact]
    public void RCS开关不改变姿控力矩也不消耗推进剂()
    {
        // 当前载具没有 RCS 喷口：RcsEnabled 开/关只应是一个空开关，不能改变力矩或烧推进剂。
        Vessel on = CreateVessel();
        Vessel off = CreateVessel();
        on.AttitudePhysicsEnabled = true;
        off.AttitudePhysicsEnabled = true;
        on.Control.Pitch = 1.0;
        off.Control.Pitch = 1.0;
        on.Control.RcsEnabled = true;
        off.Control.RcsEnabled = false;
        double before = on.PropellantMass;

        double torqueOn = 0.0;
        double torqueOff = 0.0;
        for (int i = 0; i < 20; i++)
        {
            torqueOn = on.StepAttitude(0.01);
            torqueOff = off.StepAttitude(0.01);
        }

        Assert.Equal(0.0, on.Assembly!.RcsTorque, 9);
        Assert.Equal(torqueOn, torqueOff, 6);
        Assert.Equal(on.Attitude.AngularVelocity.X, off.Attitude.AngularVelocity.X, 6);
        Assert.Equal(before, on.PropellantMass, 9);
    }

    [Fact]
    public void 满油时比空箱更难转()
    {
        VesselAssembly assembly = VesselAssembly.Default();

        InertiaTensor full = assembly.MomentOfInertia(1_500.0);
        InertiaTensor empty = assembly.MomentOfInertia(0.0);

        Assert.True(full.Transverse > empty.Transverse,
            $"满油横轴惯量 {full.Transverse:F0} 应大于空箱 {empty.Transverse:F0}");

        Assert.True(full.Axial > empty.Axial);
        Assert.True(full.Transverse > full.Axial,
            "细长体的横轴惯量应当大于纵轴");
    }

    [Fact]
    public void 姿态可以构造为对准指定方向()
    {
        var target = new Double3(0.0, 0.0, 1.0);   // 指向 +Z
        AttitudeState attitude = AttitudeState.PointingAlong(target);

        double angle = AngleBetween(attitude.ThrustAxisWorld, target);
        Assert.True(angle < 1e-9, $"对准误差 {angle:E3} rad");
    }

    [Fact]
    public void 手动操纵真的会改变角速度()
    {
        // 回归测试：Attitude / ReactionWheels / Gimbal 都是 struct，
        // 如果 StepAttitude 里直接调用属性上的方法，改动会作用在副本上然后被丢掉——
        // 力矩读数一切正常，姿态却纹丝不动。这个 bug 只有"跑一遍看状态变没变"能抓到。
        Vessel vessel = CreateVessel();
        vessel.AttitudePhysicsEnabled = true;
        vessel.Control.Pitch = 1.0;

        for (int i = 0; i < 100; i++)
            vessel.StepAttitude(0.01);

        Assert.True(vessel.Attitude.AngularVelocity.X > 1e-3,
            $"角速度没有变化：{vessel.Attitude.AngularVelocity.X:E3}");

        Assert.True(vessel.ReactionWheels.Momentum.Length > 1.0,
            "反作用轮的角动量没有积累");
    }

    [Fact]
    public void 无SAS时按住才发力_松开不制动()
    {
        // Manual（SAS 关）：按住方向键才产生力矩；松开后力矩为 0，角速度按惯性保持——
        // 不是"松手自动刹停"（那是 SAS 稳定模式的行为）。
        Vessel vessel = CreateVessel();
        vessel.AttitudePhysicsEnabled = true;
        vessel.AlignThrustAxis(Double3.UnitY);
        Assert.Equal(SasMode.Manual, vessel.Sas);

        vessel.Control.Pitch = 1.0;
        for (int i = 0; i < 20; i++)
            vessel.StepAttitude(0.01);

        Assert.True(vessel.LastAttitudeTorque > 1.0,
            $"按住 Pitch 没有出力矩：{vessel.LastAttitudeTorque:F2} N·m");
        Assert.True(vessel.Attitude.AngularVelocity.X > 1e-3,
            $"按住 Pitch 角速度没有起来：ωx={vessel.Attitude.AngularVelocity.X:E3}");

        vessel.Control.Pitch = 0.0;
        double torqueAfterRelease = vessel.StepAttitude(0.01);
        double omegaAfterRelease = vessel.Attitude.AngularVelocity.X;
        Double3 directionAfterRelease = vessel.Attitude.ThrustAxisWorld;

        Assert.True(torqueAfterRelease < 1e-6,
            $"松开后仍施加力矩：{torqueAfterRelease:F3} N·m");

        for (int i = 0; i < 100; i++)
            vessel.StepAttitude(0.01);

        Assert.Equal(omegaAfterRelease, vessel.Attitude.AngularVelocity.X, 6);
        Assert.True(AngleBetween(directionAfterRelease, vessel.Attitude.ThrustAxisWorld) > 0.05,
            "松开后没有力矩，船应靠惯性继续匀速转");
    }

    [Fact]
    public void SAS稳定模式_松开按键停在松手位置并稳定()
    {
        // KSP 的 Stability Assist 手感：
        //   · 不按键 → 稳定不动；
        //   · 按住键 → 往该方向旋转（不被 SAS 抢走）；
        //   · 松开 → 在**松手时的姿态**刹住并保持，不是弹回进入 SAS 时的旧方向。
        Vessel vessel = CreateVessel();
        vessel.AttitudePhysicsEnabled = true;
        vessel.AlignThrustAxis(Double3.UnitY);
        vessel.EngageHold();

        Double3 held = vessel.Attitude.ThrustAxisWorld;

        // 没有输入时不该自己转
        for (int i = 0; i < 100; i++)
            vessel.StepAttitude(0.01);

        Assert.True(vessel.Attitude.AngularVelocity.Length < 1e-6,
            $"没有输入时 SAS 自己转起来了：ω={vessel.Attitude.AngularVelocity.Length:E3}");

        // 按住 Pitch：船要真的转起来
        vessel.Control.Pitch = 1.0;
        for (int i = 0; i < 50; i++)
            vessel.StepAttitude(0.01);

        double nudged = vessel.Attitude.AngularVelocity.X;
        double deflected = AngleBetween(held, vessel.Attitude.ThrustAxisWorld);

        Assert.True(nudged > 0.05,
            $"SAS 稳定模式按住 Pitch 无效：ωx={nudged:E3}");
        Assert.True(deflected > 0.02,
            $"姿态没有被掰动：偏了 {deflected * 180.0 / Math.PI:F3}°");

        // 松手：在松手位置刹住并保持
        Double3 releasedDirection = vessel.Attitude.ThrustAxisWorld;
        Quat releasedOrientation = vessel.Attitude.Orientation;
        vessel.Control.Pitch = 0.0;

        for (int i = 0; i < 600; i++)
            vessel.StepAttitude(0.01);

        double residual = AngleBetween(releasedDirection, vessel.Attitude.ThrustAxisWorld);
        double orientationResidual = AngleBetweenQuat(releasedOrientation, vessel.Attitude.Orientation);
        double driftFromOriginal = AngleBetween(held, vessel.Attitude.ThrustAxisWorld);

        Assert.True(residual < 0.02,
            $"松手后没有停在松手方向：残差 {residual * 180.0 / Math.PI:F2}°");
        Assert.True(orientationResidual < 0.02,
            $"松手后完整姿态没有锁住（滚转漂了）：残差 {orientationResidual * 180.0 / Math.PI:F2}°");
        Assert.True(vessel.Attitude.AngularVelocity.Length < 0.02,
            $"松手后角速度没有刹住：{vessel.Attitude.AngularVelocity.Length:F4} rad/s");
        Assert.True(driftFromOriginal > deflected * 0.5,
            "松手后弹回了进入 SAS 时的旧方向（应停在松手位置）");
    }

    [Fact]
    public void SAS稳定模式_锁定滚转且松开后停在松手角度()
    {
        Vessel vessel = CreateVessel();
        vessel.AttitudePhysicsEnabled = true;
        vessel.AlignThrustAxis(Double3.UnitY);
        vessel.EngageHold();
        Quat initialOrientation = vessel.Attitude.Orientation;

        vessel.Control.Roll = 1.0;
        for (int i = 0; i < 30; i++)
            vessel.StepAttitude(0.01);

        Quat releasedOrientation = vessel.Attitude.Orientation;
        Assert.True(AngleBetweenQuat(releasedOrientation, initialOrientation) > 0.01,
            "Roll 输入没有让船滚转");

        vessel.Control.Roll = 0.0;
        for (int i = 0; i < 600; i++)
            vessel.StepAttitude(0.01);

        double residual = AngleBetweenQuat(releasedOrientation, vessel.Attitude.Orientation);
        Assert.True(residual < 0.02,
            $"松开 Roll 后姿态没有停在松手角度：残差 {residual * 180.0 / Math.PI:F2}°");
        Assert.True(vessel.Attitude.AngularVelocity.Length < 0.02,
            $"松开 Roll 后滚转没有刹住：ω={vessel.Attitude.AngularVelocity.Length:F4}");
    }

    /// <summary>两个完整姿态之间的夹角（rad，含滚转）。</summary>
    private static double AngleBetweenQuat(Quat a, Quat b)
    {
        Quat d = (a.Conjugate * b).Normalized;
        return 2.0 * Math.Acos(Math.Clamp(Math.Abs(d.W), -1.0, 1.0));
    }

    [Fact]
    public void 姿态物理关闭时不影响原有飞行()
    {
        Vessel vessel = CreateVessel();
        Assert.False(vessel.AttitudePhysicsEnabled);

        // 关闭时 StepAttitude 是空操作，旧的点火/转移逻辑完全不受影响
        double torque = vessel.StepAttitude(0.01);
        Assert.Equal(0.0, torque);
        Assert.Equal(0.0, vessel.Attitude.AngularVelocity.Length);
    }
}
