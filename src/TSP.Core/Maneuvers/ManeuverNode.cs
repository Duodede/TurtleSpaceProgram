using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;

namespace TSP.Core.Maneuvers;

/// <summary>
/// 一个机动节点：在某个时刻，沿轨道局部基做一次 Δv。
///
/// 三个分量与 KSP 的面板一一对应：
///   Prograde  顺行（正 = 加速，抬高远点）
///   Normal    法向（正 = 轨道面向 +h 侧倾斜）
///   Radial    径向（正 = 远离中心天体）
///
/// 节点本身只是"计划"，不改变任何状态。执行时可以走两条路：
///   · 瞬时冲量 —— <see cref="Vessel.ApplyImpulse"/>，用于快速预览与测试；
///   · 有限推力 —— <see cref="Vessel.SetManeuverNode"/>，真实燃烧，有重力损失。
///
/// 为什么两个都要：KSP 的节点面板用冲量算（快、可预测），
/// 真实飞行用有限推力（有偏差、需要玩家修正）。这也是我们想要的"手感"。
/// </summary>
public readonly struct ManeuverNode
{
    /// <summary>点火时刻（s）。</summary>
    public readonly double Time;

    /// <summary>顺行分量（m/s）。</summary>
    public readonly double Prograde;

    /// <summary>法向分量（m/s）。</summary>
    public readonly double Normal;

    /// <summary>径向分量（m/s）。</summary>
    public readonly double Radial;

    public ManeuverNode(double time, double prograde, double normal = 0.0, double radial = 0.0)
    {
        if (!double.IsFinite(time)) throw new ArgumentOutOfRangeException(nameof(time));
        if (!double.IsFinite(prograde)) throw new ArgumentOutOfRangeException(nameof(prograde));
        if (!double.IsFinite(normal)) throw new ArgumentOutOfRangeException(nameof(normal));
        if (!double.IsFinite(radial)) throw new ArgumentOutOfRangeException(nameof(radial));

        Time = time;
        Prograde = prograde;
        Normal = normal;
        Radial = radial;
    }

    /// <summary>总 Δv（m/s）。</summary>
    public double DeltaV => Math.Sqrt(Prograde * Prograde + Normal * Normal + Radial * Radial);

    public bool IsEmpty => DeltaV <= 1e-9;

    /// <summary>节点时刻的世界坐标 Δv 向量（相对中心天体的惯性系）。</summary>
    public Double3 DeltaVVector(Orbit orbit)
    {
        OrbitBasis basis = OrbitBasis.FromOrbit(orbit, Time);
        return basis.Compose(Prograde, Normal, Radial);
    }

    /// <summary>执行这个节点之后的轨道（按瞬时冲量算）。</summary>
    public Orbit PredictResult(Orbit orbit)
    {
        OrbitState state = orbit.StateAt(Time);
        Double3 deltaV = DeltaVVector(orbit);

        return Orbit.FromStateVectors(
            state.Position,
            state.Velocity + deltaV,
            orbit.GravitationalParameter,
            Time);
    }

    /// <summary>
    /// 燃烧时长（s）。由齐奥尔科夫斯基公式反解：
    ///   Δv = ve·ln(m₀/m₁)，m₁ = m₀ − ṁ·t，ṁ = T/ve
    /// ⇒ t = (m₀·ve/T)·(1 − e^(−Δv/ve))
    ///
    /// 注意不能简单用 t = m·Δv/T —— 那只在 Δv ≪ ve 时才近似成立。
    /// 我们为了测试把比冲调到 100000 s，ve ≈ 980 km/s，两种算法差别不大；
    /// 但正常比冲（ve = 3 km/s）时误差会有几个百分点，够让节点算不准。
    /// </summary>
    public double BurnDuration(double totalMass, double thrust, double exhaustVelocity)
    {
        if (thrust <= 0.0 || exhaustVelocity <= 0.0) return double.PositiveInfinity;
        double dv = DeltaV;
        if (dv <= 0.0) return 0.0;
        return totalMass * exhaustVelocity / thrust * (1.0 - Math.Exp(-dv / exhaustVelocity));
    }

    /// <summary>完成这个节点需要烧掉的推进剂（kg）。</summary>
    public double PropellantFor(double totalMass, double exhaustVelocity)
    {
        double dv = DeltaV;
        if (dv <= 0.0) return 0.0;
        return totalMass * (1.0 - Math.Exp(-dv / exhaustVelocity));
    }

    public ManeuverNode WithPrograde(double value) => new(Time, value, Normal, Radial);

    public ManeuverNode WithNormal(double value) => new(Time, Prograde, value, Radial);

    public ManeuverNode WithRadial(double value) => new(Time, Prograde, Normal, value);

    public ManeuverNode ShiftedTo(double time) => new(time, Prograde, Normal, Radial);

    public ManeuverNode Offset(double prograde, double normal, double radial) =>
        new(Time, Prograde + prograde, Normal + normal, Radial + radial);

    public override string ToString() =>
        $"Node t={Time:F1} Δv=({Prograde:F1}, {Normal:F1}, {Radial:F1}) |{DeltaV:F1}|";
}
