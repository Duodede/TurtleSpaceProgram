using System;
using TSP.Core.Numerics;

namespace TSP.Core.Orbital;

/// <summary>
/// 轨道局部坐标系：顺行 / 法向 / 径向三根单位向量。
///
/// 这是机动节点的语言。玩家说"顺行 300 m/s"，指的是沿 <see cref="Prograde"/>；
/// 说"法向 50 m/s"，指的是沿 <see cref="Normal"/>。有了这组基，
/// 抽象的 Δv 三元组才能落到世界坐标里变成真正的推力方向。
///
/// 定义与 KSP 一致：
///   Prograde = v̂
///   Normal   = ĥ = (r × v)̂
///   Radial   = Prograde × Normal   （向外，远离中心天体）
///
/// 注意 Radial 的叉乘顺序：Cross(Normal, Prograde) 得到的是**向内**，
/// 这个符号错了会让"径向加速"变成"径向减速"，而且不会报错。
/// </summary>
public readonly struct OrbitBasis
{
    /// <summary>沿速度方向（顺行）。</summary>
    public readonly Double3 Prograde;

    /// <summary>沿轨道角动量方向（法向）。</summary>
    public readonly Double3 Normal;

    /// <summary>垂直速度、指向外侧（径向）。</summary>
    public readonly Double3 Radial;

    private OrbitBasis(Double3 prograde, Double3 normal, Double3 radial)
    {
        Prograde = prograde;
        Normal = normal;
        Radial = radial;
    }

    public static OrbitBasis FromState(Double3 position, Double3 velocity)
    {
        double speed = velocity.Length;
        if (speed < 1e-12)
            throw new ArgumentException("速度为零，无法建立轨道基。", nameof(velocity));

        Double3 prograde = velocity * (1.0 / speed);

        Double3 h = Double3.Cross(position, velocity);
        double hMag = h.Length;
        if (hMag < 1e-12)
            throw new ArgumentException("角动量为零（纯径向运动），无法建立轨道基。", nameof(velocity));

        Double3 normal = h * (1.0 / hMag);
        Double3 radial = Double3.Cross(prograde, normal);

        return new OrbitBasis(prograde, normal, radial);
    }

    public static OrbitBasis FromOrbit(Orbit orbit, double time)
    {
        OrbitState state = orbit.StateAt(time);
        return FromState(state.Position, state.Velocity);
    }

    /// <summary>把三个分量合成为世界坐标下的向量。</summary>
    public Double3 Compose(double prograde, double normal, double radial) =>
        Prograde * prograde + Normal * normal + Radial * radial;

    public override string ToString() =>
        $"pro={Prograde} nrm={Normal} rad={Radial}";
}
