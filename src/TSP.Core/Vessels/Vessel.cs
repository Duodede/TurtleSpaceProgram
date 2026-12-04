using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;

namespace TSP.Core.Vessels;

/// <summary>
/// 一艘飞船。
///
/// 现阶段的定位是**数据占位符**：只有轨道、干质量、推进剂、推力、比冲，
/// 没有零件、没有装配、没有模型。它的职责是把"轨道 → 飞船 → 机动"这条链路跑通，
/// 等 VAB 和零件系统落地后，再把它换成由零件累加出质量/推力/惯量的真实飞船。
///
/// 机动按"瞬时冲量"处理（KSP 的机动节点也是这么算的）：
/// 推力作用时间相对轨道周期很短，忽略点火期间的引力损失。
/// </summary>
public sealed class Vessel
{
    public string Id { get; }

    public string DisplayName { get; }

    /// <summary>当前轨道，相对 <see cref="Orbit.GravitationalParameter"/> 对应的中心天体。</summary>
    public Orbit Orbit { get; private set; }

    /// <summary>干质量（kg）。</summary>
    public double DryMass { get; }

    /// <summary>剩余推进剂质量（kg）。</summary>
    public double PropellantMass { get; private set; }

    /// <summary>真空推力（N）。</summary>
    public double Thrust { get; }

    /// <summary>有效排气速度 ve = Isp · g₀（m/s）。</summary>
    public double ExhaustVelocity { get; }

    public double TotalMass => DryMass + PropellantMass;

    /// <summary>质量流量（kg/s）。</summary>
    public double MassFlowRate => Thrust > 0.0 ? Thrust / ExhaustVelocity : 0.0;

    /// <summary>剩余 Δv（m/s），齐奥尔科夫斯基公式。</summary>
    public double DeltaVRemaining =>
        PropellantMass > 0.0 && DryMass > 0.0
            ? ExhaustVelocity * Math.Log(TotalMass / DryMass)
            : 0.0;

    /// <summary>把剩余推进剂烧完需要的时间（s）。</summary>
    public double BurnTimeRemaining => MassFlowRate > 0.0 ? PropellantMass / MassFlowRate : 0.0;

    public Vessel(
        string id,
        string displayName,
        Orbit orbit,
        double dryMass,
        double propellantMass,
        double thrust,
        double exhaustVelocity)
    {
        if (dryMass <= 0.0) throw new ArgumentOutOfRangeException(nameof(dryMass));
        if (propellantMass < 0.0) throw new ArgumentOutOfRangeException(nameof(propellantMass));
        if (thrust < 0.0) throw new ArgumentOutOfRangeException(nameof(thrust));
        if (exhaustVelocity <= 0.0) throw new ArgumentOutOfRangeException(nameof(exhaustVelocity));

        Id = id;
        DisplayName = displayName;
        Orbit = orbit;
        DryMass = dryMass;
        PropellantMass = propellantMass;
        Thrust = thrust;
        ExhaustVelocity = exhaustVelocity;
    }

    public Double3 PositionAt(double time) => Orbit.StateAt(time).Position;

    public Double3 VelocityAt(double time) => Orbit.StateAt(time).Velocity;

    /// <summary>
    /// 返回一次瞬时机动后的新轨道，不改变本对象。用于"预览机动结果"。
    /// </summary>
    public Orbit PredictImpulse(double time, Double3 deltaV)
    {
        OrbitState state = Orbit.StateAt(time);
        return Orbit.FromStateVectors(
            state.Position,
            state.Velocity + deltaV,
            Orbit.GravitationalParameter,
            time);
    }

    /// <summary>
    /// 执行一次瞬时机动：在 time 时刻把速度改变 deltaV（中心天体惯性系），
    /// 按齐奥尔科夫斯基公式扣除推进剂。
    /// </summary>
    /// <exception cref="InvalidOperationException">推进剂不足以完成该机动。</exception>
    public void ApplyImpulse(double time, Double3 deltaV)
    {
        double dv = deltaV.Length;
        if (dv <= 0.0) return;

        if (dv > DeltaVRemaining + 1e-9)
        {
            throw new InvalidOperationException(
                $"推进剂不足：需要 {dv:F1} m/s，剩余 {DeltaVRemaining:F1} m/s。");
        }

        // m0 = m1 · e^(Δv/ve)  ⇒  Δm = m0 · (1 − e^(−Δv/ve))
        double massAfter = TotalMass * Math.Exp(-dv / ExhaustVelocity);
        double burned = TotalMass - massAfter;

        Orbit = PredictImpulse(time, deltaV);
        PropellantMass = Math.Max(0.0, PropellantMass - burned);
    }

    /// <summary>把速度沿当前速度方向改变的便利方法（顺行加速 / 逆行减速）。</summary>
    public double DeltaVAlongPrograde(double time, double magnitude)
    {
        Double3 prograde = Orbit.StateAt(time).Velocity.Normalized;
        ApplyImpulse(time, prograde * magnitude);
        return magnitude;
    }

    public override string ToString() =>
        $"{Id} m={TotalMass:F0}kg Δv={DeltaVRemaining:F0}m/s";
}
