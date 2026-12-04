using System;
using TSP.Core.Maneuvers;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Vessels;
using TSP.Core.World;
using Xunit;
using Xunit.Abstractions;

namespace TSP.Core.Tests;

/// <summary>
/// 手动飞行：油门点火、以及 SAS 开着时的操纵权。
///
/// 这两条都是"上手就发现"的问题，但根源完全不同：
///   · 油门不动 —— 推力只由机动节点驱动，`Control.Throttle` 全篇只有界面在读；
///   · SAS 抢操纵权 —— 只要 Sas != Manual 就完全走 PD，玩家推杆被无声吞掉。
/// 两个都不会崩、不会报错，只会让人觉得"这游戏不能开"。
/// </summary>
public class ManualThrustTests
{
    private readonly ITestOutputHelper _output;

    public ManualThrustTests(ITestOutputHelper output) => _output = output;

    private const double ParkingRadius = 6_571_000.0;

    private static (StarSystem System, Vessel Vessel) Flight()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        var orbit = new Orbit(
            new OrbitalElements(ParkingRadius, 0.0, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        var vessel = new Vessel("m", "M", tulth, orbit, VesselAssembly.Default(), 1_500.0);
        vessel.AttitudePhysicsEnabled = true;

        return (system, vessel);
    }

    /// <summary>把船头摆到当前顺行方向，然后推进若干秒。</summary>
    private static void Run(StarSystem system, Vessel vessel, ref double clock, double seconds, double dt = 0.1)
    {
        int steps = (int)Math.Round(seconds / dt);
        for (int i = 0; i < steps; i++)
        {
            clock += dt;
            vessel.SyncTo(system, clock);
        }
    }

    [Fact]
    public void 手动油门真的会点火并改变轨道()
    {
        (StarSystem system, Vessel vessel) = Flight();

        // 船头对准顺行：手动飞行的推力沿船体轴，所以"指向哪"必须先摆对。
        vessel.AlignThrustAxis(vessel.Orbit.StateAt(0.0).Velocity.Normalized);

        double clock = 0.0;
        double propellantBefore = vessel.PropellantMass;
        double apoBefore = vessel.Orbit.ApoapsisRadius;

        vessel.Control.Throttle = 1.0;
        Run(system, vessel, ref clock, 20.0);

        _output.WriteLine($"20 s 满油门：推进剂 {propellantBefore:F1} → {vessel.PropellantMass:F1} kg，" +
                          $"远点 {apoBefore / 1000.0:F0} → {vessel.Orbit.ApoapsisRadius / 1000.0:F0} km");

        Assert.True(vessel.IsManualThrusting, "压着油门却没有点火");
        Assert.True(vessel.PropellantMass < propellantBefore - 0.5,
            $"推进剂没消耗：{propellantBefore:F3} → {vessel.PropellantMass:F3}");
        Assert.True(vessel.Orbit.ApoapsisRadius > apoBefore * 1.05,
            $"顺行点火没有抬高远点：{apoBefore / 1000.0:F0} → {vessel.Orbit.ApoapsisRadius / 1000.0:F0} km");
    }

    [Fact]
    public void 松油门就关机且节点不会被吞掉()
    {
        (StarSystem system, Vessel vessel) = Flight();
        vessel.AlignThrustAxis(vessel.Orbit.StateAt(0.0).Velocity.Normalized);

        // 一边压油门一边放个节点：松油门不该把节点一起清掉。
        vessel.SetManeuverNode(new ManeuverNode(3_000.0, 100.0));

        double clock = 0.0;
        vessel.Control.Throttle = 1.0;
        Run(system, vessel, ref clock, 5.0);
        Assert.True(vessel.IsManualThrusting);

        vessel.Control.Throttle = 0.0;
        Run(system, vessel, ref clock, 1.0);

        Assert.False(vessel.IsBurning, "松开油门后发动机还在烧");
        Assert.NotNull(vessel.Node);
        Assert.Equal(100.0, vessel.Node!.Value.Prograde, 6);
    }

    [Fact]
    public void 手动点火的推力方向跟着船头走()
    {
        // 把船头摆成逆行再烧：远点**不动**、近点掉下来。
        // 圆轨道上逆行点火就是这么个形状——当前点变成远点，另一头被压下去。
        // 这条测的是"推力来自姿态，不是来自顺行默认值"：
        // 如果 ThrustDirection 走错分支，两次点火都会朝同一个方向加速。
        (StarSystem system, Vessel vessel) = Flight();

        OrbitState start = vessel.Orbit.StateAt(0.0);
        vessel.AlignThrustAxis(start.Velocity.Normalized * -1.0);

        double clock = 0.0;
        double radius = start.Position.Length;

        vessel.Control.Throttle = 1.0;
        Run(system, vessel, ref clock, 20.0);

        _output.WriteLine($"逆行星头点火 20 s：远点 {vessel.Orbit.ApoapsisRadius / 1000.0:F0} km，" +
                          $"近点 {vessel.Orbit.PeriapsisRadius / 1000.0:F0} km（原 {radius / 1000.0:F0}）");

        Assert.True(vessel.Orbit.PeriapsisRadius < radius * 0.95,
            $"逆行点火没有压低近点：{vessel.Orbit.PeriapsisRadius / 1000.0:F0} km");
        Assert.True(Math.Abs(vessel.Orbit.ApoapsisRadius - radius) / radius < 0.01,
            $"逆行点火不该抬高远点：{vessel.Orbit.ApoapsisRadius / 1000.0:F0} km");
    }

    [Fact]
    public void 推进剂烧完会自动关机()
    {
        (StarSystem system, Vessel vessel) = Flight();
        vessel.AlignThrustAxis(vessel.Orbit.StateAt(0.0).Velocity.Normalized);

        double clock = 0.0;
        vessel.Control.Throttle = 1.0;

        // 1,500 kg 推进剂 / 0.0612 kg/s ≈ 24,500 秒，多给一倍余量
        Run(system, vessel, ref clock, 50_000.0, dt: 1.0);

        _output.WriteLine($"烧到底：推进剂 {vessel.PropellantMass:F3} kg，burn={vessel.BurnPhase}");
        Assert.Equal(0.0, vessel.PropellantMass, 6);
        Assert.False(vessel.IsBurning, "没油了还在烧");
    }
}
