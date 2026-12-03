using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using Xunit;

namespace TSP.Core.Tests;

public class OrbitTests
{
    private const double EarthMu = 3.986004418e14;
    private const double EarthRadius = 6_371_000.0;

    // ---------- 参考实现：定步长 RK4，仅用于交叉验证 ----------

    private static Double3 Acceleration(Double3 r, double mu)
    {
        double d = r.Length;
        return r * (-mu / (d * d * d));
    }

    private static OrbitState IntegrateRk4(OrbitState start, double mu, double dt, int steps)
    {
        Double3 r = start.Position;
        Double3 v = start.Velocity;

        for (int i = 0; i < steps; i++)
        {
            Double3 k1r = v;
            Double3 k1v = Acceleration(r, mu);

            Double3 k2r = v + k1v * (dt * 0.5);
            Double3 k2v = Acceleration(r + k1r * (dt * 0.5), mu);

            Double3 k3r = v + k2v * (dt * 0.5);
            Double3 k3v = Acceleration(r + k2r * (dt * 0.5), mu);

            Double3 k4r = v + k3v * dt;
            Double3 k4v = Acceleration(r + k3r * dt, mu);

            r += (k1r + k2r * 2.0 + k3r * 2.0 + k4r) * (dt / 6.0);
            v += (k1v + k2v * 2.0 + k3v * 2.0 + k4v) * (dt / 6.0);
        }

        return new OrbitState(r, v);
    }

    // ---------- 测试 ----------

    [Fact]
    public void 圆轨道传播一个周期后闭合()
    {
        var orbit = new Orbit(
            new OrbitalElements(
                semiMajorAxis: EarthRadius + 600_000.0,
                eccentricity: 0.0,
                inclination: 0.0,
                ascendingNode: 0.0,
                argumentOfPeriapsis: 0.0,
                meanAnomalyAtEpoch: 0.0),
            EarthMu);

        OrbitState start = orbit.StateAt(0.0);
        OrbitState afterOnePeriod = orbit.StateAt(orbit.Period);

        double error = start.Position.DistanceTo(afterOnePeriod.Position);
        Assert.True(error < 1e-3, $"一圈后位置误差 {error:G6} m");
    }

    [Fact]
    public void 圆轨道传播三十天与数值积分一致()
    {
        var orbit = new Orbit(
            new OrbitalElements(EarthRadius + 600_000.0, 0.0, 0.0, 0.0, 0.0, 0.0),
            EarthMu);

        const int days = 30;
        const double dt = 5.0; // 秒
        double duration = days * 86_400.0;
        int steps = (int)(duration / dt);

        OrbitState analytic = orbit.StateAt(duration);
        OrbitState numeric = IntegrateRk4(orbit.StateAt(0.0), EarthMu, dt, steps);

        double error = analytic.Position.DistanceTo(numeric.Position);
        Assert.True(error < 50.0, $"{days} 天后解析与 RK4 位置差 {error:G6} m");
    }

    [Fact]
    public void 椭圆轨道传播十个周期后回到起点()
    {
        // 这一条验证的是"解析传播无累积漂移"：十个周期后必须精确回到出发位置。
        // 它比"和数值积分对比"更严格，因为不依赖参考解的精度。
        var orbit = new Orbit(
            new OrbitalElements(12_000_000.0, 0.7, 0.5, 1.1, 0.4, 0.2),
            EarthMu);

        OrbitState start = orbit.StateAt(0.0);
        OrbitState after = orbit.StateAt(orbit.Period * 10.0);

        double error = start.Position.DistanceTo(after.Position);
        Assert.True(error < 1e-3, $"十个周期后回到起点误差 {error:G6} m");
    }

    [Fact]
    public void 椭圆轨道一个周期内与数值积分一致()
    {
        // 参考解只跑一个周期：RK4 在高偏心率轨道上跑十个周期自身会累积公里级误差，
        // 那样的对比测的是 RK4 而不是我们的解析实现。
        var orbit = new Orbit(
            new OrbitalElements(12_000_000.0, 0.7, 0.5, 1.1, 0.4, 0.2),
            EarthMu);

        const double dt = 1.0;
        int steps = (int)(orbit.Period / dt);
        double duration = steps * dt;

        OrbitState analytic = orbit.StateAt(duration);
        OrbitState numeric = IntegrateRk4(orbit.StateAt(0.0), EarthMu, dt, steps);

        double error = analytic.Position.DistanceTo(numeric.Position);
        Assert.True(error < 10.0, $"一个周期后位置差 {error:G6} m");
    }

    [Fact]
    public void 偏心率与半长轴在往返转换后保持()
    {
        var cases = new[]
        {
            new OrbitalElements(7_000_000.0, 0.0, 0.0, 0.0, 0.0, 0.0),
            new OrbitalElements(7_000_000.0, 0.0, 0.3, 0.5, 0.0, 0.0),
            new OrbitalElements(7_000_000.0, 0.35, 0.0, 0.0, 1.2, 0.0),
            new OrbitalElements(12_000_000.0, 0.7, 1.0, 2.0, 0.3, 1.5),
            new OrbitalElements(9_000_000.0, 0.9, 2.2, 5.5, 4.0, 3.0),
        };

        foreach (var elements in cases)
        {
            var orbit = new Orbit(elements, EarthMu);
            OrbitState state = orbit.StateAt(1234.5);

            var rebuilt = Orbit.FromStateVectors(state.Position, state.Velocity, EarthMu, 1234.5);

            Assert.Equal(elements.SemiMajorAxis, rebuilt.Elements.SemiMajorAxis, 6);
            Assert.Equal(elements.Eccentricity, rebuilt.Elements.Eccentricity, 8);

            // 角度在退化情形下不唯一，用状态向量本身做等价判断
            OrbitState again = rebuilt.StateAt(1234.5);
            Assert.True(state.Position.NearlyEquals(again.Position, 1e-3),
                $"位置往返失败：{elements}");
            Assert.True(state.Velocity.NearlyEquals(again.Velocity, 1e-6),
                $"速度往返失败：{elements}");
        }
    }

    [Fact]
    public void 圆赤道轨道往返不产生NaN()
    {
        var orbit = new Orbit(
            new OrbitalElements(7_000_000.0, 0.0, 0.0, 0.0, 0.0, 0.0),
            EarthMu);

        OrbitState state = orbit.StateAt(0.0);
        var rebuilt = Orbit.FromStateVectors(state.Position, state.Velocity, EarthMu);

        Assert.True(double.IsFinite(rebuilt.Elements.SemiMajorAxis));
        Assert.True(double.IsFinite(rebuilt.Elements.Eccentricity));
        Assert.True(double.IsFinite(rebuilt.Elements.Inclination));
        Assert.True(double.IsFinite(rebuilt.Elements.AscendingNode));
        Assert.True(double.IsFinite(rebuilt.Elements.ArgumentOfPeriapsis));
        Assert.True(double.IsFinite(rebuilt.Elements.MeanAnomalyAtEpoch));
    }

    [Fact]
    public void 传播保持比机械能与角动量()
    {
        var orbit = new Orbit(
            new OrbitalElements(10_000_000.0, 0.4, 0.8, 1.5, 2.2, 0.9),
            EarthMu);

        OrbitState s0 = orbit.StateAt(0.0);
        OrbitState s1 = orbit.StateAt(orbit.Period * 3.7);

        Assert.Equal(s0.SpecificEnergy(EarthMu), s1.SpecificEnergy(EarthMu), 3);
        Assert.Equal(s0.SpecificAngularMomentum.Length, s1.SpecificAngularMomentum.Length, 3);
    }

    [Fact]
    public void 重新设历元不改变任意时刻的状态()
    {
        var orbit = new Orbit(
            new OrbitalElements(8_000_000.0, 0.25, 0.6, 1.0, 2.0, 0.5),
            EarthMu,
            epoch: 0.0);

        const double t = 9876.5;
        Orbit rebased = orbit.RebasedTo(t);

        Assert.True(orbit.StateAt(t).Position.NearlyEquals(rebased.StateAt(t).Position, 1e-6));
        Assert.True(orbit.StateAt(t + 500).Position.NearlyEquals(rebased.StateAt(t + 500).Position, 1e-6));
    }

    [Fact]
    public void 抛物线轨道被显式拒绝()
    {
        var parabolic = new OrbitalElements(double.PositiveInfinity, 1.0, 0.0, 0.0, 0.0, 0.0);
        Assert.Throws<NotSupportedException>(() => new Orbit(parabolic, EarthMu));
    }
}
