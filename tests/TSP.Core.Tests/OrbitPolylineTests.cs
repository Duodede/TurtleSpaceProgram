using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using Xunit;

namespace TSP.Core.Tests;

public class OrbitPolylineTests
{
    private const double EarthMu = 3.986004418e14;

    [Fact]
    public void 椭圆折线首尾重合()
    {
        var orbit = new Orbit(new OrbitalElements(10_000_000.0, 0.4, 0.6, 1.0, 2.0, 0.3), EarthMu);
        OrbitPolyline line = OrbitPolyline.FromOrbit(orbit, 256);

        Assert.Equal(257, line.Points.Length);
        Assert.True(line.IsClosed);
        Assert.True(line.Points[0].NearlyEquals(line.Points[^1], 1e-6),
            $"首尾相差 {line.Points[0].DistanceTo(line.Points[^1]):G6} m");
    }

    [Fact]
    public void 椭圆折线所有点都在近点与远点之间()
    {
        const double e = 0.5;
        var orbit = new Orbit(new OrbitalElements(10_000_000.0, e, 0.8, 0.0, 0.0, 0.0), EarthMu);
        OrbitPolyline line = OrbitPolyline.FromOrbit(orbit, 512);

        double rp = orbit.PeriapsisRadius;
        double ra = orbit.ApoapsisRadius;

        foreach (Double3 p in line.Points)
        {
            double r = p.Length;
            Assert.InRange(r, rp * (1 - 1e-9), ra * (1 + 1e-9));
        }
    }

    [Fact]
    public void 椭圆折线相邻点间距不会突变()
    {
        // 按 E 均匀采样的意义就在这里：近点附近不应该出现比远点大一个数量级的跳跃。
        var orbit = new Orbit(new OrbitalElements(10_000_000.0, 0.8, 0.3, 1.0, 0.5, 0.0), EarthMu);
        OrbitPolyline line = OrbitPolyline.FromOrbit(orbit, 720);

        double minGap = double.MaxValue;
        double maxGap = 0.0;
        for (int i = 1; i < line.Points.Length; i++)
        {
            double gap = line.Points[i].DistanceTo(line.Points[i - 1]);
            minGap = Math.Min(minGap, gap);
            maxGap = Math.Max(maxGap, gap);
        }

        // 理论上两端差距不超过约 3 倍（(1+e)/(1−e) = 9 的平方根），放宽到 10 倍
        Assert.True(maxGap / minGap < 10.0, $"最大间距 {maxGap:G0} / 最小间距 {minGap:G0} = {maxGap / minGap:F2}");
    }

    [Fact]
    public void 双曲折线开放且半径向外单调增长()
    {
        var orbit = new Orbit(new OrbitalElements(-10_000_000.0, 1.5, 0.0, 0.0, 0.0, 0.0), EarthMu);
        OrbitPolyline line = OrbitPolyline.FromOrbit(orbit, 400, hyperbolicCutoff: 20.0);

        Assert.False(line.IsClosed);
        Assert.Equal(401, line.Points.Length);

        // 从近点向两侧飞出：先减后增，最小值应在中间
        int mid = line.Points.Length / 2;
        double midRadius = line.Points[mid].Length;

        for (int i = 1; i <= mid; i++)
            Assert.True(line.Points[i].Length <= line.Points[i - 1].Length + 1e-6, $"第 {i} 段半径未递减");

        for (int i = mid + 1; i < line.Points.Length; i++)
            Assert.True(line.Points[i].Length >= line.Points[i - 1].Length - 1e-6, $"第 {i} 段半径未递增");

        double rp = orbit.PeriapsisRadius;
        Assert.True(Math.Abs(midRadius - rp) < 1e-3, $"中点半径 {midRadius:G9}，近点 {rp:G9}");
    }

    [Fact]
    public void 双曲折线终点半径符合截断倍数()
    {
        const double cutoff = 20.0;
        var orbit = new Orbit(new OrbitalElements(-10_000_000.0, 1.5, 0.0, 0.0, 0.0, 0.0), EarthMu);
        OrbitPolyline line = OrbitPolyline.FromOrbit(orbit, 400, cutoff);

        double expected = orbit.PeriapsisRadius * cutoff;
        Assert.Equal(expected, line.Points[^1].Length, 0);
        Assert.Equal(expected, line.Points[0].Length, 0);
    }

    [Fact]
    public void 双曲线折线可按最大半径精确截断()
    {
        const double soi = 50_000_000.0;
        var orbit = new Orbit(new OrbitalElements(-10_000_000.0, 1.5, 0.0, 0.0, 0.0, 0.0), EarthMu);
        OrbitPolyline line = OrbitPolyline.FromOrbit(orbit, 400, hyperbolicCutoff: 20.0, maxRadius: soi);

        Assert.False(line.IsClosed);
        Assert.Equal(401, line.Points.Length);

        foreach (Double3 point in line.Points)
            Assert.True(point.Length <= soi * (1 + 1e-9), $"折线点半径 {point.Length:G9} 超出上限 {soi:G9}");

        Assert.Equal(soi, line.Points[0].Length, 0);
        Assert.Equal(soi, line.Points[^1].Length, 0);
    }

    [Fact]
    public void 椭圆折线按最大半径只保留SOI内弧段()
    {
        const double soi = 10_000_000.0;
        var orbit = new Orbit(new OrbitalElements(10_000_000.0, 0.5, 0.2, 0.0, 0.0, 0.0), EarthMu);
        OrbitPolyline line = OrbitPolyline.FromOrbit(orbit, 300, hyperbolicCutoff: 20.0, maxRadius: soi);

        Assert.False(line.IsClosed);
        Assert.Equal(301, line.Points.Length);

        foreach (Double3 point in line.Points)
            Assert.True(point.Length <= soi * (1 + 1e-9), $"弧段点半径 {point.Length:G9} 超出 {soi:G9}");

        Assert.Equal(soi, line.Points[0].Length, 0);
        Assert.Equal(soi, line.Points[^1].Length, 0);
        Assert.True(line.Points[150].Length < soi, "弧段中部应落在 SOI 内");
    }

    [Fact]
    public void 退化参数被拒绝()
    {
        var orbit = new Orbit(new OrbitalElements(10_000_000.0, 0.1, 0.0, 0.0, 0.0, 0.0), EarthMu);
        Assert.Throws<ArgumentOutOfRangeException>(() => OrbitPolyline.FromOrbit(orbit, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => OrbitPolyline.FromOrbit(orbit, 64, 0.5));
    }
}
