using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using Xunit;

namespace TSP.Core.Tests;

public class HyperbolicOrbitTests
{
    private const double EarthMu = 3.986004418e14;

    // 一条典型的地球逃逸轨道：|a| = 10 000 km，e = 1.5
    private static Orbit EscapeOrbit() => new(
        new OrbitalElements(
            semiMajorAxis: -10_000_000.0,
            eccentricity: 1.5,
            inclination: 0.0,
            ascendingNode: 0.0,
            argumentOfPeriapsis: 0.0,
            meanAnomalyAtEpoch: 0.0),
        EarthMu);

    [Fact]
    public void 双曲近点角求解在全范围收敛()
    {
        foreach (double e in new[] { 1.01, 1.2, 1.5, 3.0, 10.0 })
        {
            foreach (double m in new[] { -50.0, -3.0, -0.5, 0.0, 0.5, 3.0, 50.0 })
            {
                double h = KeplerSolver.SolveHyperbolicAnomaly(m, e);
                double residual = e * Math.Sinh(h) - h - m;

                Assert.True(double.IsFinite(h), $"e={e} M={m} 解出非有限值");
                Assert.True(Math.Abs(residual) < 1e-8 * Math.Max(1.0, Math.Abs(m)),
                    $"e={e} M={m} 残差 {residual:G6}");
            }
        }
    }

    [Fact]
    public void 双曲近点速度与解析公式一致()
    {
        const double e = 1.5;
        const double a = -10_000_000.0;
        double rp = a * (1.0 - e);                       // 5 000 km
        double expectedSpeed = Math.Sqrt(EarthMu * (e + 1.0) / (Math.Abs(a) * (e - 1.0)));

        OrbitState periapsis = EscapeOrbit().StateAt(0.0);

        Assert.True(Math.Abs(periapsis.Radius - rp) < 1.0,
            $"近点半径 {periapsis.Radius:G9}，期望 {rp:G9}");
        Assert.True(Math.Abs(periapsis.Speed - expectedSpeed) < 0.01,
            $"近点速度 {periapsis.Speed:G9}，期望 {expectedSpeed:G9}");

        // 双曲轨道近点速度必须大于同半径的逃逸速度
        double escape = Math.Sqrt(2.0 * EarthMu / rp);
        Assert.True(periapsis.Speed > escape);
    }

    [Fact]
    public void 双曲线传播与数值积分一致()
    {
        Orbit orbit = EscapeOrbit();
        OrbitState start = orbit.StateAt(0.0);

        const double dt = 0.25;
        const int steps = 4000;              // 1000 秒
        double duration = dt * steps;

        OrbitState analytic = orbit.StateAt(duration);
        OrbitState numeric = IntegrateRk4(start, dt, steps);

        double error = analytic.Position.DistanceTo(numeric.Position);
        Assert.True(error < 10.0, $"双曲线传播 1000 s 后位置差 {error:G6} m");
    }

    [Fact]
    public void 近点之前与近点之后对称()
    {
        Orbit orbit = EscapeOrbit();
        OrbitState before = orbit.StateAt(-300.0);
        OrbitState after = orbit.StateAt(300.0);

        Assert.Equal(before.Radius, after.Radius, 6);
        Assert.Equal(before.Speed, after.Speed, 6);

        // 轨道平面为 XZ（法线 +Y），对称意味着 Y 分量相同、Z 分量符号相反
        Assert.Equal(before.Position.Y, after.Position.Y, 6);
        Assert.Equal(-before.Position.Z, after.Position.Z, 3);
    }

    [Fact]
    public void 双曲线状态与根数往返一致()
    {
        Orbit orbit = EscapeOrbit();
        OrbitState state = orbit.StateAt(4321.0);

        Orbit rebuilt = Orbit.FromStateVectors(state.Position, state.Velocity, EarthMu, 4321.0);

        Assert.Equal(orbit.Elements.SemiMajorAxis, rebuilt.Elements.SemiMajorAxis, 3);
        Assert.Equal(orbit.Elements.Eccentricity, rebuilt.Elements.Eccentricity, 8);

        OrbitState again = rebuilt.StateAt(4321.0);
        Assert.True(state.Position.NearlyEquals(again.Position, 1e-3));
        Assert.True(state.Velocity.NearlyEquals(again.Velocity, 1e-6));
    }

    [Fact]
    public void 双曲线没有周期()
    {
        Orbit orbit = EscapeOrbit();
        Assert.Throws<InvalidOperationException>(() => _ = orbit.Period);
        Assert.True(double.IsNaN(orbit.ApoapsisRadius));
    }

    [Fact]
    public void 双曲线的比机械能为正()
    {
        Orbit orbit = EscapeOrbit();
        Assert.True(orbit.StateAt(0.0).SpecificEnergy(EarthMu) > 0.0);
    }

    [Fact]
    public void 构造双曲线时半长轴必须为负()
    {
        var wrong = new OrbitalElements(10_000_000.0, 1.5, 0.0, 0.0, 0.0, 0.0);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Orbit(wrong, EarthMu));
    }

    // ── 参考 RK4 ──

    private static Double3 Acceleration(Double3 r)
    {
        double d = r.Length;
        return r * (-EarthMu / (d * d * d));
    }

    private static OrbitState IntegrateRk4(OrbitState start, double dt, int steps)
    {
        Double3 r = start.Position;
        Double3 v = start.Velocity;

        for (int i = 0; i < steps; i++)
        {
            Double3 k1r = v;
            Double3 k1v = Acceleration(r);

            Double3 k2r = v + k1v * (dt * 0.5);
            Double3 k2v = Acceleration(r + k1r * (dt * 0.5));

            Double3 k3r = v + k2v * (dt * 0.5);
            Double3 k3v = Acceleration(r + k2r * (dt * 0.5));

            Double3 k4r = v + k3v * dt;
            Double3 k4v = Acceleration(r + k3r * dt);

            r += (k1r + k2r * 2.0 + k3r * 2.0 + k4r) * (dt / 6.0);
            v += (k1v + k2v * 2.0 + k3v * 2.0 + k4v) * (dt / 6.0);
        }

        return new OrbitState(r, v);
    }
}
