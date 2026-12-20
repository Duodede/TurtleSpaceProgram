using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 行星参考系与姿态约定：自西向东的公转 / 发射台朝向 / 手动控制三轴符号。
///
/// 背景：导航球做出来之后，总师发现了一串“之前埋下的方向问题”——
///   1. 入轨、卫星公转、行星公转都要自西向东（自转轴约定为世界 +Y，暂不做自转）；
///   2. 发射台初始姿态要和 KSP 一致：前部朝上、右部朝东、背部朝南；
///   3. 手动控制的三轴符号要对：ControlInput 的 Pitch+/Yaw+/Roll+ 是体轴右手方向；
///      Viewer 键位 S（抬头）/D（右偏航）/E（从尾部看顺时针滚转）与之一致，
///      W = 低头（−Pitch，朝腹部 −Z 转）。
/// 这些约定一旦写反，症状全是“导航球看着别扭/按键反了”，但都不会报错——
/// 所以用测试逐条钉住。
/// </summary>
public sealed class ProgradeFrameTests
{
    [Fact]
    public void 行星与卫星的公转都是自西向东()
    {
        StarSystem system = TolarSystem.Create();
        int checkedOrbits = 0;

        foreach (CelestialBody body in system.All)
        {
            if (body.OrbitAroundParent is not { } orbit)
                continue;

            for (int day = 0; day <= 5; day++)
            {
                OrbitState state = orbit.StateAt(day * TolarSystem.Days);
                Double3 angularMomentum = Double3.Cross(state.Position, state.Velocity);

                Assert.True(angularMomentum.Y > 0.0,
                    $"{body.Id} 在 t={day}d 的角动量 Y 分量 {angularMomentum.Y:E3} 应 > 0（顺行）");
                Assert.True(angularMomentum.Y > 0.9 * angularMomentum.Length,
                    $"{body.Id} 的轨道应接近赤道顺行：h.Y/|h|={angularMomentum.Y / angularMomentum.Length:F3}");
            }

            checkedOrbits++;
        }

        Assert.Equal(2, checkedOrbits);
    }

    [Fact]
    public void 顺行低轨的速度就是当地东向()
    {
        CelestialBody home = TolarSystem.Create().Require("tulth");
        var orbit = new Orbit(
            new OrbitalElements(
                semiMajorAxis: home.Radius + TolarSystem.LowOrbitAltitude,
                eccentricity: 0.0,
                inclination: 0.0895,
                ascendingNode: 0.0,
                argumentOfPeriapsis: 0.0,
                meanAnomalyAtEpoch: Math.PI),
            home.GravitationalParameter);

        for (int i = 0; i < 12; i++)
        {
            OrbitState state = orbit.StateAt(i * 600.0);
            Double3 east = LocalFrame.EastAt(state.Position);
            double alongEast = Double3.Dot(state.Velocity.Normalized, east);

            Assert.True(alongEast > 0.9,
                $"第 {i} 个采样点速度的东向分量只有 {alongEast:F3}（顺行低轨应沿当地东向）");
        }
    }

    [Fact]
    public void 发射台姿态_前朝上_右朝东_背朝南()
    {
        CelestialBody home = TolarSystem.Create().Require("tulth");
        Vessel vessel = NewVessel(home);

        // 任意非极地地点：带南北分量，东西向才不是世界某个坐标轴。
        Double3 up = new Double3(0.35, 0.82, -0.45).Normalized;
        vessel.PlaceOnSurface(up, time: 0.0);

        Double3 forward = vessel.Attitude.ThrustAxisWorld;       // 体 +Y = 前部
        Double3 right = vessel.Attitude.ToWorld(Double3.UnitX);  // 体 +X = 右部
        Double3 dorsal = vessel.Attitude.ToWorld(Double3.UnitZ); // 体 +Z = 背

        Double3 east = LocalFrame.EastAt(up);
        Double3 south = -LocalFrame.NorthAt(up);

        Assert.True(Double3.Dot(forward, up) > 0.999999, "前部应朝上（地表法线）");
        Assert.True(Double3.Dot(right, east) > 0.999999,
            $"右部应朝东：dot={Double3.Dot(right, east):F6}");
        Assert.True(Double3.Dot(dorsal, south) > 0.999999,
            $"背部应朝南：dot={Double3.Dot(dorsal, south):F6}");
    }

    [Fact]
    public void 轨道对齐姿态_背朝天顶()
    {
        CelestialBody home = TolarSystem.Create().Require("tulth");
        Vessel vessel = NewVessel(home);

        OrbitState state = vessel.Orbit.StateAt(0.0);
        vessel.SetStateForTest(state.Position, state.Velocity, Quat.Identity);
        vessel.AlignThrustAxis(state.Velocity.Normalized);

        Double3 radial = state.Position.Normalized;

        Assert.True(Double3.Dot(vessel.Attitude.ThrustAxisWorld, state.Velocity.Normalized) > 0.999999,
            "船头应对准速度方向（顺行）");
        Assert.True(Double3.Dot(vessel.Attitude.ToWorld(Double3.UnitZ), radial) > 0.999999,
            "背部（体 +Z）应朝天顶：这样导航球地平线才水平、蓝色在上");
        Assert.True(Double3.Dot(vessel.Attitude.ToWorld(Double3.UnitX), -LocalFrame.NorthAt(radial)) > 0.999999,
            "向东飞时右部应朝南");
    }

    [Fact]
    public void 手动控制三轴符号符合KSP习惯()
    {
        var authority = new Double3(10.0, 20.0, 30.0);

        Double3 pitch = AttitudeController.ManualTorque(new ControlInput { Pitch = 1.0 }, authority);
        Double3 yaw = AttitudeController.ManualTorque(new ControlInput { Yaw = 1.0 }, authority);
        Double3 roll = AttitudeController.ManualTorque(new ControlInput { Roll = 1.0 }, authority);

        Assert.Equal(10.0, pitch.X, 9); // Pitch → 绕 X
        Assert.Equal(20.0, roll.Y, 9);  // Roll  → 绕 Y
        Assert.Equal(30.0, yaw.Z, 9);   // Yaw   → 绕 Z
        Assert.Equal(0.0, pitch.Y, 9);
        Assert.Equal(0.0, roll.X, 9);
        Assert.Equal(0.0, yaw.Y, 9);

        var inertia = new InertiaTensor(1.0, 1.0);

        // S（Pitch +）= 抬头：船头朝背部 +Z 转。（W = −Pitch 朝腹部，见下一个测试）
        AttitudeState pitchAttitude = AttitudeState.Identity;
        pitchAttitude.Integrate(new Double3(0.01, 0.0, 0.0), inertia, 0.1);
        Assert.True(pitchAttitude.ThrustAxisWorld.Z > 0.0,
            $"Pitch + 应把船头转向背部 +Z：实际 Z={pitchAttitude.ThrustAxisWorld.Z:F4}");

        // D（Yaw −）= 朝右转：船头朝 +X 转。
        AttitudeState yawAttitude = AttitudeState.Identity;
        yawAttitude.Integrate(new Double3(0.0, 0.0, -0.01), inertia, 0.1);
        Assert.True(yawAttitude.ThrustAxisWorld.X > 0.0,
            $"Yaw − 应把船头转向右 (+X)：实际 X={yawAttitude.ThrustAxisWorld.X:F4}");

        // E（Roll +）= 绕 +Y：从尾部朝前看是顺时针。
        AttitudeState rollAttitude = AttitudeState.Identity;
        rollAttitude.Integrate(new Double3(0.0, 0.01, 0.0), inertia, 0.1);
        Assert.True(rollAttitude.AngularVelocity.Y > 0.0,
            $"Roll + 应绕 +Y 转：实际 ωy={rollAttitude.AngularVelocity.Y:F4}");
    }

    [Fact]
    public void 发射台按低头从竖直压到水平后是背朝上腹朝下()
    {
        // 总师反馈：发射台（船头朝天顶、背朝南）按 W 应该低头到水平，
        // 此时应像正常停放的飞机：腹部朝下、背部朝上（导航球蓝在上、橙在下）。
        // 若 W 错映射成 +Pitch（朝背部 +Z 转），会从竖直倒扣成背朝下/腹朝上（橙上蓝下）。
        // 这里锁物理结果：Pitch −1（W 低头）转约 90° 后 dorsal 指向天顶。
        CelestialBody home = TolarSystem.Create().Require("tulth");
        Vessel vessel = NewVessel(home);
        Double3 up = new Double3(0.35, 0.82, -0.45).Normalized;

        vessel.PlaceOnSurface(up, time: 0.0);
        vessel.AttitudePhysicsEnabled = true;

        Double3 radial = vessel.PositionAt(0.0).Normalized;
        Quat launchOrientation = vessel.Attitude.Orientation;

        Assert.True(Double3.Dot(vessel.Attitude.ThrustAxisWorld, radial) > 0.999999,
            "发射台初始应船头朝天顶");

        // 贴地且无接触求解器时姿态物理按设计停摆（避免凭空拧进地里）；
        // 这里把同一初始姿态抬到离地 100 m，让姿态积分独立运行来检验旋转方向。
        vessel.SetStateForTest(radial * (home.Radius + 100.0), Double3.Zero, launchOrientation);

        // Viewer 中 W 低头 → Control.Pitch = −1。
        vessel.Control.Pitch = -1.0;

        int steps = 0;
        while (steps++ < 4_000 && Double3.Dot(vessel.Attitude.ThrustAxisWorld, radial) > 0.02)
            vessel.StepAttitude(0.005);

        vessel.Control.Pitch = 0.0;

        Double3 nose = vessel.Attitude.ThrustAxisWorld;
        Double3 dorsal = vessel.Attitude.ToWorld(Double3.UnitZ);   // 体 +Z = 背部

        Assert.True(Double3.Dot(nose, radial) < 0.05,
            $"按低头没能把船头压到水平：nose·up={Double3.Dot(nose, radial):F3}（{steps} 步）");
        Assert.True(Double3.Dot(dorsal, radial) > 0.9,
            $"低头到水平后应背部朝上（导航球蓝在上）：dorsal·up={Double3.Dot(dorsal, radial):F3}");
    }

    [Fact]
    public void 东向与北向随位置变化且正交()
    {
        Double3 eastEquator = LocalFrame.EastAt(Double3.UnitX);
        Double3 northEquator = LocalFrame.NorthAt(Double3.UnitX);

        Assert.True(Double3.Dot(eastEquator, new Double3(0.0, 0.0, -1.0)) > 0.999999,
            "赤道 +X 处的东向应是 −Z（与 ω×r 同向）");
        Assert.True(Double3.Dot(northEquator, Double3.UnitY) > 0.999999, "赤道 +X 处的北向应是 +Y");

        // 极点退化：不产生 NaN，仍是单位切向。
        foreach (Double3 pole in new[] { Double3.UnitY, -Double3.UnitY })
        {
            Double3 poleEast = LocalFrame.EastAt(pole);
            Assert.InRange(poleEast.LengthSquared, 0.999, 1.001);
            Assert.True(Math.Abs(Double3.Dot(poleEast, pole)) < 1e-9, "极点东向必须与径向正交");
        }
    }

    private static Vessel NewVessel(CelestialBody body) =>
        new(
            id: "prograde-probe",
            displayName: "Prograde Probe",
            body: body,
            orbit: new Orbit(
                new OrbitalElements(body.Radius + TolarSystem.LowOrbitAltitude, 0.0, 0.0, 0.0, 0.0, 0.0),
                body.GravitationalParameter),
            assembly: VesselAssembly.Default(),
            propellantMass: VesselAssembly.Default().PropellantCapacity);
}
