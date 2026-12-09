using System;
using TSP.Core.Numerics;

namespace TSP.Core.Terrain;

/// <summary>
/// 立方球参数化：把球面切成 6 个正方形面，每个面用 (u, v) ∈ [-1, 1]² 表示。
///
/// 为什么不用经纬度网格（等距圆柱）做几何：
///   · 两极处经线全部汇成一点，那里的三角形退化成一个尖，法线算不出来，
///     极点附近会出现一圈放射状尖刺；
///   · 经度方向一格在赤道是 312 km、在纬度 80° 只有 54 km，网格畸变 6 倍。
/// 立方球没有这个问题：6 个面的最大畸变只有约 1.3 倍，任何地方都能均匀细分。
///
/// (u, v) → 方向的映射带 <b>正切拉伸</b>：先把 u 做 tan(u·π/4)，
/// 再与面基线性组合。这一步让"参数空间的均匀网格"对应到"球面上接近等距的网格"。
/// 不加的话，面中心密、面角疏，同一个面的三角形大小能差一倍多。
/// </summary>
public static class CubeSphere
{
    public const int FaceCount = 6;

    /// <summary>
    /// 6 个面的基向量。
    ///
    /// ⚠️ 这套基必须互相自洽：相邻面在共享边上的采样点要**逐点重合**，
    /// 否则面与面之间会出现一条发丝裂缝（远处看不见，贴地飞行时非常刺眼）。
    /// 自洽性不靠手推——<c>CubeSphereTests</c> 用数值遍历所有面与边来做断言。
    ///
    /// 约定：面 i 的点 = normalize(axis + right·tan(u·π/4) + up·tan(v·π/4))。
    /// </summary>
    private static readonly Double3[] Axes =
    {
        new(1, 0, 0),   // +X
        new(-1, 0, 0),  // −X
        new(0, 1, 0),   // +Y
        new(0, -1, 0),  // −Y
        new(0, 0, 1),   // +Z
        new(0, 0, -1),  // −Z
    };

    private static readonly Double3[] Rights =
    {
        new(0, 0, -1),  // +X：u 增大朝 −Z
        new(0, 0, 1),   // −X：u 增大朝 +Z
        new(1, 0, 0),   // +Y：u 增大朝 +X
        new(1, 0, 0),   // −Y
        new(1, 0, 0),   // +Z
        new(-1, 0, 0),  // −Z
    };

    private static readonly Double3[] Ups =
    {
        new(0, 1, 0),   // +X：v 增大朝 +Y
        new(0, 1, 0),   // −X
        new(0, 0, 1),   // +Y：极点面，v 增大朝 +Z
        new(0, 0, -1),  // −Y
        new(0, 1, 0),   // +Z
        new(0, 1, 0),   // −Z
    };

    public static (Double3 Axis, Double3 Right, Double3 Up) Basis(int face)
    {
        if ((uint)face >= FaceCount) throw new ArgumentOutOfRangeException(nameof(face));

        return (Axes[face], Rights[face], Ups[face]);
    }

    /// <summary>参数坐标 → 单位方向。</summary>
    public static Double3 ToDirection(int face, double u, double v)
    {
        (Double3 axis, Double3 right, Double3 up) = Basis(face);

        return (axis + right * Warp(u) + up * Warp(v)).Normalized;
    }

    /// <summary>方向 → (面, u, v)。选"该方向投影最大的那个轴"所在的面。</summary>
    public static void FromDirection(Double3 direction, out int face, out double u, out double v)
    {
        Double3 d = direction.Normalized;

        double ax = Math.Abs(d.X);
        double ay = Math.Abs(d.Y);
        double az = Math.Abs(d.Z);

        if (ax >= ay && ax >= az)
        {
            face = d.X >= 0 ? 0 : 1;
        }
        else if (ay >= az)
        {
            face = d.Y >= 0 ? 2 : 3;
        }
        else
        {
            face = d.Z >= 0 ? 4 : 5;
        }

        (Double3 axis, Double3 right, Double3 up) = Basis(face);

        // 先把方向投影到面上（除以沿轴分量），再反解 tan 拉伸。
        double inv = 1.0 / Double3.Dot(d, axis);
        double pu = Double3.Dot(d, right) * inv;
        double pv = Double3.Dot(d, up) * inv;

        u = Unwarp(pu);
        v = Unwarp(pv);
    }

    /// <summary>正切拉伸。[-1,1] → [-1,1]，端点不变，所以边上的采样点仍落在 ±1。</summary>
    public static double Warp(double x) => Math.Tan(x * Math.PI * 0.25);

    /// <summary>正切拉伸的逆：atan(x) / (π/4)。</summary>
    public static double Unwarp(double x) => Math.Atan(x) * 4.0 / Math.PI;
}
