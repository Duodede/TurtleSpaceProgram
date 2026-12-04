using System;

namespace TSP.Core.Numerics;

/// <summary>
/// 单精度三维向量。
///
/// 存在的理由：顶点、法线、颜色送 GPU 时必须是 float32。
/// Core 里的轨道计算一律用 <see cref="Double3"/>，但几何生成本质上是渲染数据，
/// 用 double 只会把顶点缓冲翻倍且没有任何精度收益。
/// </summary>
public readonly struct Float3 : IEquatable<Float3>
{
    public readonly float X;
    public readonly float Y;
    public readonly float Z;

    public Float3(float x, float y, float z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    public static readonly Float3 Zero = new(0f, 0f, 0f);
    public static readonly Float3 UnitX = new(1f, 0f, 0f);
    public static readonly Float3 UnitY = new(0f, 1f, 0f);
    public static readonly Float3 UnitZ = new(0f, 0f, 1f);

    public float LengthSquared => X * X + Y * Y + Z * Z;

    public float Length => MathF.Sqrt(LengthSquared);

    /// <summary>归一化。零向量返回零，不抛异常——几何代码里常出现退化三角形。</summary>
    public Float3 Normalized
    {
        get
        {
            float length = Length;
            return length > 1e-12f ? new Float3(X / length, Y / length, Z / length) : Zero;
        }
    }

    public static Float3 operator +(Float3 a, Float3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static Float3 operator -(Float3 a, Float3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static Float3 operator -(Float3 a) => new(-a.X, -a.Y, -a.Z);

    public static Float3 operator *(Float3 a, float s) => new(a.X * s, a.Y * s, a.Z * s);

    public static Float3 operator *(float s, Float3 a) => a * s;

    public static Float3 operator /(Float3 a, float s) => new(a.X / s, a.Y / s, a.Z / s);

    public static float Dot(Float3 a, Float3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static Float3 Cross(Float3 a, Float3 b) => new(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);

    public static Float3 Lerp(Float3 a, Float3 b, float t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);

    /// <summary>double 向量转 float。用于把世界坐标搬到相机相对坐标之后。</summary>
    public static explicit operator Float3(Double3 v) => new((float)v.X, (float)v.Y, (float)v.Z);

    public bool Equals(Float3 other) => X.Equals(other.X) && Y.Equals(other.Y) && Z.Equals(other.Z);

    public override bool Equals(object? obj) => obj is Float3 other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(X, Y, Z);

    public override string ToString() => $"({X:G6}, {Y:G6}, {Z:G6})";
}
