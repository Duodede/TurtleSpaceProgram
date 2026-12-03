using System;
using TSP.Core.Numerics;
using Xunit;

namespace TSP.Core.Tests;

public class NumericsTests
{
    private const double Tol = 1e-12;

    private static void AssertNear(double expected, double actual, double tol = Tol) =>
        Assert.True(Math.Abs(expected - actual) <= tol,
            $"期望 {expected:G17}，实际 {actual:G17}，差 {Math.Abs(expected - actual):G6}");

    [Fact]
    public void Double3_基本运算()
    {
        var a = new Double3(1, 2, 3);
        var b = new Double3(4, 5, 6);

        Assert.Equal(new Double3(5, 7, 9), a + b);
        Assert.Equal(new Double3(-3, -3, -3), a - b);
        Assert.Equal(new Double3(2, 4, 6), a * 2.0);
        Assert.Equal(new Double3(0.5, 1, 1.5), a / 2.0);
    }

    [Fact]
    public void Double3_点乘与叉乘()
    {
        var x = Double3.UnitX;
        var y = Double3.UnitY;

        Assert.Equal(0.0, Double3.Dot(x, y));
        Assert.Equal(Double3.UnitZ, Double3.Cross(x, y));
        // 叉乘反交换
        Assert.Equal(-Double3.UnitZ, Double3.Cross(y, x));
    }

    [Fact]
    public void Double3_叉乘结果与两向量正交()
    {
        var a = new Double3(3, -1, 2);
        var b = new Double3(-2, 5, 1);
        var c = Double3.Cross(a, b);

        AssertNear(0.0, Double3.Dot(c, a), 1e-12);
        AssertNear(0.0, Double3.Dot(c, b), 1e-12);
    }

    [Fact]
    public void Double3_归一化零向量返回零()
    {
        Assert.Equal(Double3.Zero, Double3.Zero.Normalized);
    }

    [Fact]
    public void Double3_归一化后长度为1()
    {
        var v = new Double3(1e9, -2.5e8, 3.7e7);
        AssertNear(1.0, v.Normalized.Length, 1e-12);
    }

    [Fact]
    public void Quat_单位元不改变向量()
    {
        var v = new Double3(1, 2, 3);
        Assert.Equal(v, Quat.Identity.Rotate(v));
    }

    [Fact]
    public void Quat_绕Z轴90度把X转到Y()
    {
        var q = Quat.FromAxisAngle(Double3.UnitZ, Math.PI / 2);
        var r = q.Rotate(Double3.UnitX);

        AssertNear(0.0, r.X, 1e-15);
        AssertNear(1.0, r.Y, 1e-15);
        AssertNear(0.0, r.Z, 1e-15);
    }

    [Fact]
    public void Quat_两次90度等于一次180度()
    {
        var q90 = Quat.FromAxisAngle(Double3.UnitZ, Math.PI / 2);
        var q180 = Quat.FromAxisAngle(Double3.UnitZ, Math.PI);

        var byTwo = (q90 * q90).Rotate(Double3.UnitX);
        var byOne = q180.Rotate(Double3.UnitX);

        Assert.True(byTwo.NearlyEquals(byOne, 1e-14));
    }

    [Fact]
    public void Quat_旋转保持长度()
    {
        var q = Quat.FromAxisAngle(new Double3(1, 2, 3), 1.234);
        var v = new Double3(4, -5, 6);

        AssertNear(v.Length, q.Rotate(v).Length, 1e-12);
    }

    [Fact]
    public void Quat_FromToRotation_把源方向转到目标方向()
    {
        var from = new Double3(1, 0, 0);
        var to = new Double3(0, 1, 1).Normalized;

        var q = Quat.FromToRotation(from, to);
        Assert.True(q.Rotate(from).NearlyEquals(to, 1e-14));
    }
}
