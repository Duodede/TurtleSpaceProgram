using System;
using TSP.Core.Orbital;
using Xunit;

namespace TSP.Core.Tests;

public class KeplerSolverTests
{
    [Theory]
    [InlineData(0.0)]
    [InlineData(0.1)]
    [InlineData(0.5)]
    [InlineData(0.9)]
    [InlineData(0.99)]
    public void 开普勒方程在全平近点角范围内收敛(double e)
    {
        for (int deg = 0; deg < 360; deg += 5)
        {
            double m = deg * Math.PI / 180.0;
            double ek = KeplerSolver.SolveEccentricAnomaly(m, e);
            double residual = ek - e * Math.Sin(ek) - m;

            Assert.True(Math.Abs(residual) < 1e-10,
                $"e={e} M={deg}° 残差 {residual:G6} 过大");
        }
    }

    [Fact]
    public void 大偏心率近地点附近不产生NaN或超调()
    {
        const double e = 0.995;

        // 靠近近地点的一小段，是牛顿法最容易发散的区间
        for (double m = 1e-6; m < 1e-2; m *= 3.3)
        {
            double ek = KeplerSolver.SolveEccentricAnomaly(m, e);
            double residual = ek - e * Math.Sin(ek) - m;

            Assert.True(double.IsFinite(ek));
            Assert.True(Math.Abs(residual) < 1e-9, $"M={m:G6} 残差 {residual:G6}");
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.3)]
    [InlineData(0.8)]
    public void 真近点角与偏近点角互转一致(double e)
    {
        for (int deg = 0; deg < 360; deg += 7)
        {
            double nu = deg * Math.PI / 180.0;
            double ek = KeplerSolver.EccentricFromTrueAnomaly(nu, e);
            double back = KeplerSolver.TrueAnomalyFromEccentric(ek, e);

            double diff = Math.Abs(KeplerSolver.NormalizeAngle(back - nu));
            if (diff > Math.PI) diff = 2 * Math.PI - diff;

            Assert.True(diff < 1e-10, $"e={e} ν={deg}° 往返差 {diff:G6}");
        }
    }

    [Fact]
    public void 非椭圆偏心率被显式拒绝()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => KeplerSolver.SolveEccentricAnomaly(1.0, 1.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => KeplerSolver.SolveEccentricAnomaly(1.0, -0.1));
    }

    [Fact]
    public void 真近点角越过渐近线时不产生NaN()
    {
        // Atanh 在 |x| >= 1 时返回 NaN。真近点角一旦因数值误差略微越过
        // 渐近线 acos(-1/e)，factor·tan(ν/2) 就会超过 1，
        // 于是整条轨道的平近点角变 NaN，之后每次 StateAt 都是 NaN。
        // 这是"偶发崩溃"的一个真实来源。
        const double e = 1.87;
        double asymptotic = Math.Acos(-1.0 / e);

        foreach (double factor in new[] { 0.99, 1.0, 1.001, 1.05, 1.5 })
        {
            double h = KeplerSolver.HyperbolicFromTrueAnomaly(asymptotic * factor, e);
            Assert.True(double.IsFinite(h), $"ν = {asymptotic * factor:F4} 时返回了 {h}");
        }
    }

    [Fact]
    public void 双曲平近点角极大时仍给出有限解()
    {
        double h = KeplerSolver.SolveHyperbolicAnomaly(1.0e40, 1.87);
        Assert.True(double.IsFinite(h), $"返回了 {h}");
    }

    [Fact]
    public void 角度规范化到0到2π()
    {
        double[] inputs = { -7.0, -0.1, 0.0, 1.0, 6.5, 100.0 };
        foreach (double a in inputs)
        {
            double n = KeplerSolver.NormalizeAngle(a);
            Assert.InRange(n, 0.0, Math.PI * 2);
        }
    }
}
