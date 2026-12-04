using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.World;

namespace TSP.Core.Vessels;

/// <summary>
/// 一艘飞船。
///
/// 现阶段的定位是**数据占位符**：只有轨道、干质量、推进剂、推力、比冲，
/// 没有零件、没有装配、没有模型。它的职责是把"轨道 → 飞船 → 机动 → 跨 SOI"这条链路跑通，
/// 等 VAB 和零件系统落地后，再把它换成由零件累加出质量/推力/惯量的真实飞船。
///
/// 机动按"瞬时冲量"处理（KSP 的机动节点也是这么算的）：
/// 推力作用时间相对轨道周期很短，忽略点火期间的引力损失。
/// </summary>
public sealed class Vessel
{
    public string Id { get; }

    public string DisplayName { get; }

    /// <summary>
    /// 当前引力主导天体。飞船的轨道永远是"相对 <see cref="Body"/>"的，
    /// 跨过 SOI 时这个属性会变，轨道会在同一时刻被重新拟合到新参考系。
    /// </summary>
    public CelestialBody Body { get; private set; }

    /// <summary>当前轨道，相对 <see cref="Body"/>。</summary>
    public Orbit Orbit { get; private set; }

    /// <summary>干质量（kg）。</summary>
    public double DryMass { get; }

    /// <summary>剩余推进剂质量（kg）。</summary>
    public double PropellantMass { get; private set; }

    /// <summary>真空推力（N）。</summary>
    public double Thrust { get; }

    /// <summary>有效排气速度 ve = Isp · g₀（m/s）。</summary>
    public double ExhaustVelocity { get; }

    /// <summary>发生过多少次 SOI 切换。用于测试与调试。</summary>
    public int SoiChangeCount { get; private set; }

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
        CelestialBody body,
        Orbit orbit,
        double dryMass,
        double propellantMass,
        double thrust,
        double exhaustVelocity)
    {
        ArgumentNullException.ThrowIfNull(body);

        if (dryMass <= 0.0) throw new ArgumentOutOfRangeException(nameof(dryMass));
        if (propellantMass < 0.0) throw new ArgumentOutOfRangeException(nameof(propellantMass));
        if (thrust < 0.0) throw new ArgumentOutOfRangeException(nameof(thrust));
        if (exhaustVelocity <= 0.0) throw new ArgumentOutOfRangeException(nameof(exhaustVelocity));

        if (Math.Abs(orbit.GravitationalParameter - body.GravitationalParameter) >
            Math.Abs(body.GravitationalParameter) * 1e-9)
        {
            throw new ArgumentException(
                $"轨道的引力参数 {orbit.GravitationalParameter:G6} 与天体 {body.Id} 的 {body.GravitationalParameter:G6} 不一致。",
                nameof(orbit));
        }

        Id = id;
        DisplayName = displayName;
        Body = body;
        Orbit = orbit;
        DryMass = dryMass;
        PropellantMass = propellantMass;
        Thrust = thrust;
        ExhaustVelocity = exhaustVelocity;
    }

    /// <summary>相对当前天体的位置。</summary>
    public Double3 PositionAt(double time) => Orbit.StateAt(time).Position;

    /// <summary>相对当前天体的速度。</summary>
    public Double3 VelocityAt(double time) => Orbit.StateAt(time).Velocity;

    /// <summary>相对根天体（恒星）的绝对位置。</summary>
    public Double3 WorldPositionAt(double time) => Body.AbsolutePositionAt(time) + PositionAt(time);

    /// <summary>相对根天体的绝对速度。</summary>
    public Double3 WorldVelocityAt(double time) => Body.AbsoluteVelocityAt(time) + VelocityAt(time);

    // ─────────────────────────────────────────────────────────
    // 机动
    // ─────────────────────────────────────────────────────────

    /// <summary>返回一次瞬时机动后的新轨道，不改变本对象。用于"预览机动结果"。</summary>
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
    /// 执行一次瞬时机动：在 time 时刻把速度改变 deltaV（当前天体惯性系），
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

    /// <summary>沿当前速度方向加减速（magnitude 为负表示逆行减速）。</summary>
    public double DeltaVAlongPrograde(double time, double magnitude)
    {
        Double3 prograde = Orbit.StateAt(time).Velocity.Normalized;
        ApplyImpulse(time, prograde * magnitude);
        return magnitude;
    }

    // ─────────────────────────────────────────────────────────
    // SOI 切换
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 检查飞船是否已跨过 SOI 边界，必要时重算参考系。
    /// 返回 true 表示发生了切换。
    ///
    /// 调用时机：每帧时间推进之后。判断依据是"当前位置属于哪个天体"，
    /// 而不是"预测何时穿越"——时间加速下前者更稳，不会因为步长跨过边界而漏判。
    /// </summary>
    public bool UpdateSoi(StarSystem system, double time)
    {
        ArgumentNullException.ThrowIfNull(system);

        Double3 worldPosition = WorldPositionAt(time);
        CelestialBody dominant = system.DominantBodyAt(worldPosition, time);

        if (ReferenceEquals(dominant, Body)) return false;

        if (IsAncestorOf(dominant, Body))
        {
            // 离开：逐级向上切到父天体，直到抵达目标
            while (!ReferenceEquals(Body, dominant))
            {
                if (Body.Parent is not { } parent) break;
                Orbit = SoiTransition.ToParentFrame(Orbit, Body, time);
                Body = parent;
            }

            SoiChangeCount++;
            return true;
        }

        if (IsDescendantOf(dominant, Body))
        {
            // 进入：逐级向下切到子天体
            while (!ReferenceEquals(Body, dominant))
            {
                CelestialBody next = FindChildTowards(Body, dominant);
                Orbit = SoiTransition.ToChildFrame(Orbit, next, time);
                Body = next;
            }

            SoiChangeCount++;
            return true;
        }

        // 既不是祖先也不是后代，说明天体树和位置不自洽，保持原状更安全
        return false;
    }

    private static bool IsAncestorOf(CelestialBody candidate, CelestialBody node)
    {
        for (CelestialBody? parent = node.Parent; parent is not null; parent = parent.Parent)
            if (ReferenceEquals(parent, candidate)) return true;
        return false;
    }

    private static bool IsDescendantOf(CelestialBody candidate, CelestialBody node)
    {
        for (CelestialBody? parent = candidate.Parent; parent is not null; parent = parent.Parent)
            if (ReferenceEquals(parent, node)) return true;
        return false;
    }

    /// <summary>在 from 的直接子天体里，找出通往 target 的那一个。</summary>
    private static CelestialBody FindChildTowards(CelestialBody from, CelestialBody target)
    {
        CelestialBody node = target;
        while (node.Parent is { } parent && !ReferenceEquals(parent, from))
            node = parent;
        return node;
    }

    public override string ToString() =>
        $"{Id} @{Body.Id} m={TotalMass:F0}kg Δv={DeltaVRemaining:F0}m/s";
}
