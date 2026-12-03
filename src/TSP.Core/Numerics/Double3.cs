using System;
using System.Globalization;

namespace TSP.Core.Numerics;

/// <summary>
/// 双精度三维向量，用于天体与轨道尺度。
///
/// 精度规则（全项目适用）：
///   1. 位置、速度、引力参数一律用 double；
///   2. 姿态、力矩、质量、部件偏移用 float；
///   3. 任何"大数相减"必须在本类型内完成后，再显式转 float 交给渲染层。
///      在 float 里做大数减法是 z-fighting 与轨道漂移的第一来源。
/// </summary>
public readonly struct Double3 : IEquatable<Double3>
{
    public readonly double X;
    public readonly double Y;
    public readonly double Z;

    public Double3(double x, double y, double z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    public static readonly Double3 Zero = new(0.0, 0.0, 0.0);
    public static readonly Double3 UnitX = new(1.0, 0.0, 0.0);
    public static readonly Double3 UnitY = new(0.0, 1.0, 0.0);
    public static readonly Double3 UnitZ = new(0.0, 0.0, 1.0);

    public double LengthSquared => X * X + Y * Y + Z * Z;

    public double Length => Math.Sqrt(LengthSquared);

    /// <summary>
    /// 归一化。零向量返回零向量而不是抛异常——轨道代码里"零向量"是合法输入
    /// （例如未初始化、相对速度为零的对接目标），抛异常会让调用方到处写 if。
    /// </summary>
    public Double3 Normalized
    {
        get
        {
            double len = Length;
            return len > 1e-300 ? this / len : Zero;
        }
    }

    public static double Dot(Double3 a, Double3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static Double3 Cross(Double3 a, Double3 b) => new(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);

    /// <summary>线性插值。t 不做裁剪，越界由调用方负责。</summary>
    public static Double3 Lerp(Double3 a, Double3 b, double t) => a + (b - a) * t;

    public double DistanceTo(Double3 other) => (this - other).Length;

    public static Double3 operator +(Double3 a, Double3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Double3 operator -(Double3 a, Double3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Double3 operator -(Double3 a) => new(-a.X, -a.Y, -a.Z);
    public static Double3 operator *(Double3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static Double3 operator *(double s, Double3 a) => new(a.X * s, a.Y * s, a.Z * s);
    public static Double3 operator /(Double3 a, double s) => new(a.X / s, a.Y / s, a.Z / s);

    public static bool operator ==(Double3 a, Double3 b) => a.X == b.X && a.Y == b.Y && a.Z == b.Z;
    public static bool operator !=(Double3 a, Double3 b) => !(a == b);

    /// <summary>容差比较，用于测试与去重判断。生产代码里不要用它做物理判定。</summary>
    public bool NearlyEquals(Double3 other, double tolerance) => (this - other).LengthSquared <= tolerance * tolerance;

    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);

    public bool Equals(Double3 other) => this == other;

    public override bool Equals(object? obj) => obj is Double3 other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(X, Y, Z);

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"({X:G9}, {Y:G9}, {Z:G9})");
}
