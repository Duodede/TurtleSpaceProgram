using System;
using System.Globalization;

namespace TSP.Core.Numerics;

/// <summary>
/// 单位四元数，表示三维旋转。全 double 精度。
///
/// 约定：
///   - 乘法 q1 * q2 表示"先施加 q2，再施加 q1"（与矩阵乘法一致）；
///   - Rotate(v) 把 v 从 q 的局部坐标系变换到父坐标系；
///   - 轨道坐标变换（PQW → ECI）统一用本类型，不用欧拉角，避免万向锁与累积误差。
/// </summary>
public readonly struct Quat : IEquatable<Quat>
{
    public readonly double X;
    public readonly double Y;
    public readonly double Z;
    public readonly double W;

    public Quat(double x, double y, double z, double w)
    {
        X = x;
        Y = y;
        Z = z;
        W = w;
    }

    public static readonly Quat Identity = new(0.0, 0.0, 0.0, 1.0);

    /// <summary>绕单位轴 axis 旋转 angle 弧度。零轴返回 Identity。</summary>
    public static Quat FromAxisAngle(Double3 axis, double angle)
    {
        Double3 n = axis.Normalized;
        if (n.LengthSquared < 1e-24) return Identity;

        double half = angle * 0.5;
        double s = Math.Sin(half);
        return new Quat(n.X * s, n.Y * s, n.Z * s, Math.Cos(half));
    }

    /// <summary>
    /// 构造把 from 方向旋到 to 方向的最短旋转。用于"恒星方向对齐""行星轴对齐"这类场景。
    /// 两向量相反时退化为绕任意垂直轴的 180° 旋转。
    /// </summary>
    public static Quat FromToRotation(Double3 from, Double3 to)
    {
        Double3 a = from.Normalized;
        Double3 b = to.Normalized;
        if (a.LengthSquared < 1e-24 || b.LengthSquared < 1e-24) return Identity;

        double d = Double3.Dot(a, b);

        if (d > 1.0 - 1e-12) return Identity;

        if (d < -1.0 + 1e-12)
        {
            // 反向：取任意与 a 垂直的轴
            Double3 axis = Double3.Cross(a, Double3.UnitX);
            if (axis.LengthSquared < 1e-12) axis = Double3.Cross(a, Double3.UnitY);
            return FromAxisAngle(axis, Math.PI);
        }

        Double3 c = Double3.Cross(a, b);
        double w = 1.0 + d;
        return new Quat(c.X, c.Y, c.Z, w).Normalized;
    }

    public double LengthSquared => X * X + Y * Y + Z * Z + W * W;

    public Quat Normalized
    {
        get
        {
            double len = Math.Sqrt(LengthSquared);
            return len > 1e-300 ? new Quat(X / len, Y / len, Z / len, W / len) : Identity;
        }
    }

    public Quat Conjugate => new(-X, -Y, -Z, W);

    /// <summary>旋转向量。q 未归一化时结果会被缩放，调用方需保证归一化。</summary>
    public Double3 Rotate(Double3 v)
    {
        // v' = v + 2w(q_v × v) + 2 q_v × (q_v × v)
        var qv = new Double3(X, Y, Z);
        Double3 t = Double3.Cross(qv, v) * 2.0;
        return v + t * W + Double3.Cross(qv, t);
    }

    public static Quat operator *(Quat a, Quat b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    public static Double3 operator *(Quat q, Double3 v) => q.Rotate(v);

    public static bool operator ==(Quat a, Quat b) => a.X == b.X && a.Y == b.Y && a.Z == b.Z && a.W == b.W;
    public static bool operator !=(Quat a, Quat b) => !(a == b);

    public bool Equals(Quat other) => this == other;

    public override bool Equals(object? obj) => obj is Quat other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(X, Y, Z, W);

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"({X:G9}, {Y:G9}, {Z:G9}, {W:G9})");
}
