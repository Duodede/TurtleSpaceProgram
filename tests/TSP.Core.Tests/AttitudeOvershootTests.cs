using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 姿态控制器的超调回归。
///
/// 当前反作用轮 40000 N·m / 80000 N·m·s（没有 RCS 零件、发动机不摆动），
/// 无 RCS 分支按轮子半力矩制动、角速度限在 50% 动量预算内。旧版直接 PD 的
/// 期望角加速度被限幅后，90° 机动会冲过目标十几度再荡回来；这里钉住：
///   · 目标过零后不再明显回头（过冲 < 0.02 rad）；
///   · 能在合理时间内收敛到死区附近；
///   · 180° 正好反向时不能卡死（旧的叉积误差轴为零向量，完全不出力矩）。
///
/// RCS 开关现在不改变任何力矩（当前载具没有 RCS 喷口），两种设置走同一条轮子路径。
/// </summary>
public class AttitudeOvershootTests
{
    private static Vessel CreateVessel(bool rcs)
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        var orbit = new Orbit(
            new OrbitalElements(6_571_000.0, 0.0, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        var vessel = new Vessel("att", "attitude probe", tulth, orbit, VesselAssembly.Default(), 1_500.0);
        vessel.AttitudePhysicsEnabled = true;
        vessel.Control.RcsEnabled = rcs;
        return vessel;
    }

    private static (double FirstPassTime, double MaxAfterPass, double FinalError, double FinalRate) Simulate(
        Vessel vessel,
        Double3 target,
        double dt,
        double seconds)
    {
        const double passThreshold = 0.01; // rad（约 0.57°）
        bool passed = false;
        double firstPass = -1.0;
        double maxAfterPass = 0.0;

        int steps = (int)Math.Round(seconds / dt);
        for (int i = 0; i < steps; i++)
        {
            vessel.StepAttitude(dt);
            double error = Angle(vessel.Attitude.ThrustAxisWorld, target);

            if (!passed && error <= passThreshold)
            {
                passed = true;
                firstPass = (i + 1) * dt;
            }
            else if (passed)
            {
                maxAfterPass = Math.Max(maxAfterPass, error);
            }
        }

        return (firstPass, maxAfterPass,
            Angle(vessel.Attitude.ThrustAxisWorld, target),
            vessel.Attitude.AngularVelocity.Length);
    }

    private static double Angle(Double3 a, Double3 b) =>
        Math.Atan2(Double3.Cross(a, b).Length, Double3.Dot(a, b));

    [Theory]
    [InlineData(30.0)]
    [InlineData(90.0)]
    [InlineData(150.0)]
    [InlineData(180.0)]
    public void 带RCS大角度机动不超调并收敛(double angleDegrees)
    {
        Vessel vessel = CreateVessel(rcs: true);
        Double3 target = new Double3(0.3, 0.8, -0.5).Normalized;
        Double3 perpendicular = (Double3.Cross(target, Double3.UnitZ) + (Double3.UnitX * 0.1)).Normalized;
        double angle = angleDegrees * Math.PI / 180.0;

        vessel.Sas = SasMode.TrackDirection;
        vessel.SasTargetDirection = target;
        vessel.AlignThrustAxis((target * Math.Cos(angle) + perpendicular * Math.Sin(angle)).Normalized);

        (double firstPass, double maxAfterPass, double finalError, double finalRate) =
            Simulate(vessel, target, dt: 1.0 / 60.0, seconds: 30.0);

        Assert.True(firstPass > 0.0, $"{angleDegrees}° 机动 30 s 内没有进入目标 0.57° 范围");
        Assert.True(maxAfterPass < 0.02,
            $"{angleDegrees}° 机动超调 {maxAfterPass * 180.0 / Math.PI:F2}°（阈值 1.15°）");
        Assert.True(finalError < 0.01,
            $"{angleDegrees}° 机动最终误差 {finalError * 180.0 / Math.PI:F2}°");
        Assert.True(finalRate < 0.01,
            $"{angleDegrees}° 机动最终角速度 {finalRate:F4} rad/s 没有刹住");
    }

    [Theory]
    [InlineData(90.0)]
    [InlineData(180.0)]
    public void 无RCS靠轮子也能不超调地完成机动(double angleDegrees)
    {
        Vessel vessel = CreateVessel(rcs: false);
        Double3 target = new Double3(0.3, 0.8, -0.5).Normalized;
        Double3 perpendicular = (Double3.Cross(target, Double3.UnitZ) + (Double3.UnitX * 0.1)).Normalized;
        double angle = angleDegrees * Math.PI / 180.0;

        vessel.Sas = SasMode.TrackDirection;
        vessel.SasTargetDirection = target;
        vessel.AlignThrustAxis((target * Math.Cos(angle) + perpendicular * Math.Sin(angle)).Normalized);

        (double firstPass, double maxAfterPass, double finalError, double finalRate) =
            Simulate(vessel, target, dt: 1.0 / 60.0, seconds: 70.0);

        Assert.True(firstPass > 0.0, $"无 RCS 的 {angleDegrees}° 机动 70 s 内没有到位");
        Assert.True(maxAfterPass < 0.02,
            $"无 RCS 的 {angleDegrees}° 机动超调 {maxAfterPass * 180.0 / Math.PI:F2}°");
        Assert.True(finalError < 0.01,
            $"无 RCS 的 {angleDegrees}° 机动最终误差 {finalError * 180.0 / Math.PI:F2}°");
        Assert.True(finalRate < 0.01,
            $"无 RCS 的 {angleDegrees}° 机动最终角速度 {finalRate:F4} rad/s 没有刹住");
    }
}
