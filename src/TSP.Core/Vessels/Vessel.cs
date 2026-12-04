using System;
using TSP.Core.Maneuvers;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.World;

namespace TSP.Core.Vessels;

/// <summary>飞船的燃烧阶段。</summary>
public enum BurnPhase
{
    /// <summary>没有计划，也没有在烧。</summary>
    Idle,

    /// <summary>正在点火。</summary>
    Burning,

    /// <summary>本次点火已结束（Δv 烧完或推进剂耗尽）。</summary>
    Finished,
}

/// <summary>
/// 一艘飞船。
///
/// 现阶段的定位仍是**数据占位符**：只有轨道、干质量、推进剂、推力、比冲，
/// 没有零件、没有装配、没有模型。职责是把
/// "轨道 → 节点 → 有限推力点火 → 跨 SOI → 抵达另一个天体" 这条链路跑通。
///
/// 两种推进方式并存：
///   · <b>瞬时冲量</b>（<see cref="ApplyImpulse"/>）—— 节点面板用它算预测轨道，
///     快、可解析、不受推力限制。KSP 的节点也是这么算的。
///   · <b>有限推力</b>（<see cref="SetManeuverNode"/> + <see cref="SyncTo"/>）——
///     真实飞行。沿节点方向持续点火，RK4 积分，质量随推进剂消耗下降。
///
/// 为什么必须做有限推力：瞬时冲量会让"变轨"变成一次瞬移，玩家看不到过程，
/// 推进剂也不会真的减少（一次性扣掉了），既不像 KSP，也没法调推力/燃烧时间。
/// 有限推力下，远点是一点点抬起来的，中途能随时中断——这才是变轨的手感。
///
/// 为什么不用 Jolt：轨道尺度的引力积分需要 double 精度和可控步长，
/// 通用物理引擎的 float 与自适应步长在这里只会添乱。二体 + 推力是个
/// 4 阶 RK4 就能做到米级精度的问题，自己写更短、更准、更好测。
/// </summary>
public sealed class Vessel
{
    /// <summary>物理积分步长（s）。50 Hz 对 200 km 轨道足够，RK4 误差在厘米级。</summary>
    public const double PhysicsStep = 0.05;

    /// <summary>一次 SyncTo 里最多走多少物理步，防止时间跳跃时卡死。</summary>
    public const int MaxStepsPerSync = 400_000;

    public string Id { get; }

    public string DisplayName { get; }

    /// <summary>
    /// 当前引力主导天体。飞船的轨道永远是"相对 <see cref="Body"/>"的，
    /// 跨过 SOI 时这个属性会变，轨道会在同一时刻被重新拟合到新参考系。
    /// </summary>
    public CelestialBody Body { get; private set; }

    /// <summary>
    /// 当前轨道（相对 <see cref="Body"/>）。
    /// 滑行时这是精确的解析轨道；点火期间它是最近一次物理步拟合出的密切轨道。
    /// </summary>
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

    // ── 燃烧状态 ────────────────────────────────────────────

    /// <summary>当前的机动节点（计划中或执行中）。</summary>
    public ManeuverNode? Node { get; private set; }

    public BurnPhase BurnPhase { get; private set; } = BurnPhase.Idle;

    /// <summary>本次点火的计划总 Δv（m/s）。</summary>
    public double BurnTotalDeltaV { get; private set; }

    /// <summary>本次点火剩余的 Δv（m/s）。</summary>
    public double BurnRemainingDeltaV { get; private set; }

    /// <summary>本次点火已经烧了多久（s）。</summary>
    public double BurnElapsedTime { get; private set; }

    /// <summary>点火完成度 0~1。</summary>
    public double BurnProgress =>
        BurnTotalDeltaV > 0.0 ? 1.0 - Math.Clamp(BurnRemainingDeltaV / BurnTotalDeltaV, 0.0, 1.0) : 0.0;

    public bool IsBurning => BurnPhase == BurnPhase.Burning;

    /// <summary>物理状态对应的时刻（点火期间才有效）。</summary>
    private double _clock;
    private Double3 _position;
    private Double3 _velocity;
    private ManeuverNode _activeBurn;
    private bool _burnJustCompleted;

    public double TotalMass => DryMass + PropellantMass;

    /// <summary>质量流量（kg/s）。</summary>
    public double MassFlowRate => Thrust > 0.0 ? Thrust / ExhaustVelocity : 0.0;

    /// <summary>当前推重比产生的加速度（m/s²）。</summary>
    public double ThrustAcceleration => TotalMass > 0.0 ? Thrust / TotalMass : 0.0;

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
        : this(id, displayName, body, orbit, dryMass, propellantMass, thrust, exhaustVelocity, assembly: null)
    {
    }

    /// <summary>
    /// 由零件装配体创建飞船。干重、推力、排气速度全部从零件模块汇总，
    /// 不再由调用方手填——这是"零件阶段"的意义：换发动机就是换一个零件。
    /// </summary>
    public Vessel(
        string id,
        string displayName,
        CelestialBody body,
        Orbit orbit,
        VesselAssembly assembly,
        double propellantMass)
        : this(
            id,
            displayName,
            body,
            orbit,
            assembly.DryMass,
            propellantMass,
            assembly.Thrust,
            assembly.ExhaustVelocity,
            assembly)
    {
    }

    private Vessel(
        string id,
        string displayName,
        CelestialBody body,
        Orbit orbit,
        double dryMass,
        double propellantMass,
        double thrust,
        double exhaustVelocity,
        VesselAssembly? assembly)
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

        if (assembly is not null && propellantMass > assembly.PropellantCapacity + 1e-6)
        {
            throw new ArgumentException(
                $"加注 {propellantMass:F0} kg 超过贮箱容量 {assembly.PropellantCapacity:F0} kg。",
                nameof(propellantMass));
        }

        Id = id;
        DisplayName = displayName;
        Body = body;
        Orbit = orbit;
        DryMass = dryMass;
        PropellantMass = propellantMass;
        Thrust = thrust;
        ExhaustVelocity = exhaustVelocity;
        Assembly = assembly;

        _clock = orbit.Epoch;
        _position = orbit.StateAt(_clock).Position;
        _velocity = orbit.StateAt(_clock).Velocity;
    }

    /// <summary>零件装配体。用旧构造函数创建的测试舰船没有这个字段。</summary>
    public VesselAssembly? Assembly { get; }

    // ─────────────────────────────────────────────────────────
    // 状态查询
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 某时刻相对当前天体的状态。
    /// 点火期间只能取"当前"（物理积分没有解析解），所以返回最近一步的结果。
    /// </summary>
    public OrbitState StateAt(double time) => IsBurning
        ? new OrbitState(_position, _velocity)
        : Orbit.StateAt(time);

    /// <summary>相对当前天体的位置。</summary>
    public Double3 PositionAt(double time) => StateAt(time).Position;

    /// <summary>相对当前天体的速度。</summary>
    public Double3 VelocityAt(double time) => StateAt(time).Velocity;

    /// <summary>相对根天体（恒星）的绝对位置。</summary>
    public Double3 WorldPositionAt(double time) => Body.AbsolutePositionAt(time) + PositionAt(time);

    /// <summary>相对根天体的绝对速度。</summary>
    public Double3 WorldVelocityAt(double time) => Body.AbsoluteVelocityAt(time) + VelocityAt(time);

    /// <summary>点火期间物理状态的时刻。测试用。</summary>
    public double PhysicsClock => _clock;

    // ─────────────────────────────────────────────────────────
    // 机动节点
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 设置一个机动节点。到时刻后 <see cref="SyncTo"/> 会自动开始点火。
    ///
    /// 允许 Δv = 0 的节点：那是玩家刚放下、还没调好的**草稿**。
    /// 零 Δv 的节点不会触发点火（见 <see cref="SyncTo"/>），但会保留在
    /// <see cref="Node"/> 上，供玩家用 ± 按钮慢慢加。这是 KSP 的行为：
    /// 先放节点、再拖箭头，而不是"必须先想好数值才能放"。
    /// 传入 null 才是真正的取消。
    /// </summary>
    public void SetManeuverNode(ManeuverNode? node)
    {
        if (IsBurning)
            throw new InvalidOperationException("点火中不能改节点，先中止。");

        Node = node;
        BurnPhase = BurnPhase.Idle;
        BurnTotalDeltaV = 0.0;
        BurnRemainingDeltaV = 0.0;
        BurnElapsedTime = 0.0;
    }

    /// <summary>
    /// 在当前轨道上放一个零 Δv 的草稿节点。
    /// <paramref name="atApoapsis"/> 为 true 时落在下一个远点，否则落在下一个近点。
    /// 返回放好的节点，供界面显示。
    /// </summary>
    public ManeuverNode PlaceDraftNode(double time, bool atApoapsis)
    {
        double offset = atApoapsis ? Orbit.TimeToApoapsis(time) : Orbit.TimeToPeriapsis(time);
        if (!double.IsFinite(offset)) offset = Orbit.Elements.IsElliptic ? Orbit.Period * 0.5 : 600.0;

        // 圆轨道上"现在"就是近点，算出来 offset ≈ 0。直接放在当下的话，
        // 玩家刚加一点 Δv 就会立刻点火，连看清楚的机会都没有。
        // 给一分钟的最小提前量，保证有时间调。
        if (offset < MinimumNodeLead) offset = MinimumNodeLead;

        var draft = new ManeuverNode(time + offset, 0.0);
        SetManeuverNode(draft);
        return draft;
    }

    /// <summary>草稿节点距离当下的最小提前量（s）。</summary>
    public const double MinimumNodeLead = 60.0;

    public void ClearManeuverNode() => SetManeuverNode(null);

    /// <summary>立即中止点火，保留当前状态（轨道会按当前状态重新拟合）。</summary>
    public void AbortBurn()
    {
        if (!IsBurning) return;

        BurnPhase = BurnPhase.Finished;
        Node = null;
        RefitOrbit();
    }

    /// <summary>
    /// 把飞船推进到 time 时刻。
    /// 这是唯一的时间入口：滑行时按解析轨道求值，点火时按 RK4 数值积分，
    /// 两者结束时都会检查 SOI。
    /// </summary>
    public void SyncTo(StarSystem system, double time)
    {
        ArgumentNullException.ThrowIfNull(system);

        if (IsBurning)
        {
            AdvanceBurn(time);
        }
        else if (Node is { DeltaV: > 0.0 } pending)
        {
            // 点火要比节点时刻**提前半个燃烧时长**开始。
            //
            // 这不是手感问题，是几何问题：200 km 轨道上 182 秒的点火，
            // 飞船会沿轨道走过 12° 的弧。如果从节点时刻才开始烧，
            // 等效点火点被推后 6°，远点方向跟着偏 6°——
            // 在 3.76e8 m 处就是 39,000 km 的误差，比 SOI 半径还大。
            // 让燃烧的中点落在节点上，误差就退化成二阶的"转向损失"。
            //
            // Δv = 0 的节点不点火：那是玩家刚放下、还没调好的草稿，
            // 提前触发会让"新建节点"这个动作直接把飞船点着。
            double lead = pending.BurnDuration(TotalMass, Thrust, ExhaustVelocity) * 0.5;
            double startAt = Math.Max(0.0, pending.Time - lead);

            if (time >= startAt - 1e-9)
            {
                BeginBurn(pending, startAt);
                AdvanceBurn(time);
            }
        }

        UpdateSoi(system, time);
    }

    /// <summary>
    /// 由当前物理状态拟合密切轨道。
    ///
    /// 拟合可能失败：近抛物线（e ≈ 1）时 <see cref="Orbit.FromStateVectors"/> 会显式拒绝。
    /// 而**捕获点火必然穿过 e = 1**（双曲线减速成椭圆），所以这条路径真的会被走到，
    /// 只是一个取决于帧率与步长的概率问题——手动操作时撞上就崩，自检时恰好跳过。
    ///
    /// 失败时保留上一条轨道：轨道线只用于显示，真正的物理状态在
    /// <c>_position / _velocity</c> 里，不受影响。
    /// </summary>
    private void RefitOrbit()
    {
        try
        {
            Orbit = Orbit.FromStateVectors(_position, _velocity, Body.GravitationalParameter, _clock);
        }
        catch (Exception exception) when (exception is NotSupportedException or ArgumentException)
        {
            // 轨道线这一帧画旧值
        }
    }

    private void BeginBurn(ManeuverNode node, double startTime)
    {
        OrbitState state = Orbit.StateAt(startTime);

        _position = state.Position;
        _velocity = state.Velocity;
        _clock = startTime;

        _activeBurn = node;
        BurnTotalDeltaV = node.DeltaV;
        BurnRemainingDeltaV = node.DeltaV;
        BurnElapsedTime = 0.0;
        BurnPhase = BurnPhase.Burning;
        Node = node;

        RefitOrbit();
    }

    private void AdvanceBurn(double target)
    {
        if (target > _clock)
        {
            int guard = 0;
            while (_clock < target - 1e-12 && BurnPhase == BurnPhase.Burning && guard++ < MaxStepsPerSync)
            {
                double step = Math.Min(PhysicsStep, target - _clock);
                StepPhysics(step);
            }
        }

        // 点火结束后不再需要每步拟合，但当前这一步必须拟合一次，
        // 否则 Orbit 的历元还停在更早的时刻，画出的轨道会错位。
        RefitOrbit();
    }

    /// <summary>单个物理步：RK4 积分引力 + 推力。</summary>
    private void StepPhysics(double dt)
    {
        double mass = TotalMass;
        double massFlow = MassFlowRate;

        if (mass <= DryMass + 1e-12 || massFlow <= 0.0 || Thrust <= 0.0)
        {
            FinishBurn();
            return;
        }

        // 本步能烧掉的 Δv
        double dvCapacity = ExhaustVelocity * Math.Log(mass / Math.Max(mass - massFlow * dt, 1e-12));

        // 剩余 Δv 不足一步的容量 → 缩短步长，正好烧完。
        // 不缩的话最后一步会超烧，远点会比计划高出一截，玩家会以为是"节点算错了"。
        if (BurnRemainingDeltaV < dvCapacity)
        {
            double needed = RemainingBurnTime(BurnRemainingDeltaV);
            if (needed <= 1e-9)
            {
                FinishBurn();
                return;
            }

            dt = Math.Min(dt, needed);
            dvCapacity = BurnRemainingDeltaV;
        }

        Double3 direction = ThrustDirection();
        double mu = Body.GravitationalParameter;
        double thrustAcceleration = Thrust / mass;

        Double3 r = _position;
        Double3 v = _velocity;
        double half = dt * 0.5;

        Double3 Accel(Double3 position, Double3 velocity) =>
            Gravity(position, mu) + direction * thrustAcceleration;

        Double3 a1 = Accel(r, v);
        Double3 v1 = v;

        Double3 a2 = Accel(r + v1 * half, v + a1 * half);
        Double3 v2 = v + a1 * half;

        Double3 a3 = Accel(r + v2 * half, v + a2 * half);
        Double3 v3 = v + a2 * half;

        Double3 a4 = Accel(r + v3 * dt, v + a3 * dt);
        Double3 v4 = v + a3 * dt;

        _position = r + (v1 + (v2 + v3) * 2.0 + v4) * (dt / 6.0);
        _velocity = v + (a1 + (a2 + a3) * 2.0 + a4) * (dt / 6.0);

        _clock += dt;

        double burned = massFlow * dt;
        PropellantMass = Math.Max(0.0, PropellantMass - burned);

        BurnRemainingDeltaV -= dvCapacity;
        BurnElapsedTime += dt;

        if (BurnRemainingDeltaV <= 1e-9 || PropellantMass <= 0.0)
            FinishBurn();
    }

    private void FinishBurn()
    {
        BurnRemainingDeltaV = Math.Max(0.0, BurnRemainingDeltaV);
        BurnPhase = BurnPhase.Finished;
        Node = null;
        RefitOrbit();
        _burnJustCompleted = true;
    }

    /// <summary>
    /// "本次点火刚刚结束"的一次性标志。
    ///
    /// 为什么要这个而不是让调用方比较 <see cref="BurnPhase"/> 的前后值：
    /// 时间加速很高时，一次 182 秒的点火可能在**一帧之内**烧完，
    /// 于是 Burning 状态永远不会出现在帧边界上，前后比较永远看不到它。
    /// 由 Core 在结束的那一刻打标记，调用方取一次就清掉，才是可靠的。
    /// </summary>
    public bool ConsumeBurnCompletion()
    {
        if (!_burnJustCompleted) return false;
        _burnJustCompleted = false;
        return true;
    }

    /// <summary>
    /// 当前推力方向（单位向量，相对当前天体的惯性系）。
    ///
    /// 渲染层靠它把飞船"摆正"——点火时飞船的 +Y 必须对齐推力方向，
    /// 否则画面上会出现"船竖着、却在朝前加速"这种不可能的姿态。
    /// 没点火时返回空向量，由调用方自己决定朝向（通常用速度方向）。
    /// </summary>
    public Double3 ActiveThrustDirection => BurnPhase == BurnPhase.Burning
        ? ThrustDirection()
        : default;

    /// <summary>当前推力方向（单位向量，相对当前天体的惯性系）。</summary>
    private Double3 ThrustDirection()
    {
        double total = BurnTotalDeltaV;
        if (total <= 0.0) return _velocity.Normalized;

        OrbitBasis basis;
        try
        {
            basis = OrbitBasis.FromState(_position, _velocity);
        }
        catch (ArgumentException)
        {
            return _velocity.Normalized;
        }

        // 用归一化的分量合成方向：这样方向只由节点比例决定，
        // 不会因为剩余 Δv 变小而在中途改变指向。
        Double3 direction = basis.Compose(
            _activeBurn.Prograde / total,
            _activeBurn.Normal / total,
            _activeBurn.Radial / total);

        double length = direction.Length;
        return length > 1e-9 ? direction * (1.0 / length) : basis.Prograde;
    }

    /// <summary>烧掉 dv 需要多少时间（s）。</summary>
    private double RemainingBurnTime(double dv)
    {
        double mass = TotalMass;
        if (Thrust <= 0.0 || ExhaustVelocity <= 0.0) return double.PositiveInfinity;
        return mass * ExhaustVelocity / Thrust * (1.0 - Math.Exp(-dv / ExhaustVelocity));
    }

    private static Double3 Gravity(Double3 position, double mu)
    {
        double r2 = position.LengthSquared;
        double r = Math.Sqrt(r2);
        if (r < 1e-6) return default;
        return position * (-mu / (r2 * r));
    }

    // ─────────────────────────────────────────────────────────
    // 瞬时冲量（节点预览 / 测试用）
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
    /// 按齐奥尔科夫斯基公式扣除推进剂。点火期间禁止调用。
    /// </summary>
    /// <exception cref="InvalidOperationException">推进剂不足，或正在点火。</exception>
    public void ApplyImpulse(double time, Double3 deltaV)
    {
        if (IsBurning)
            throw new InvalidOperationException("点火期间不能叠加瞬时冲量。");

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

        // 点火期间不切参考系：物理状态是相对当前天体积分出来的，
        // 中途换帧需要同时搬位置和速度，容易在这里引入不连续。
        // 200 秒的点火几乎不可能跨 SOI，等烧完再切。
        if (IsBurning) return false;

        // 先在临时变量里把整条切换链算完，成功了才提交。
        // 半途失败却留下"Body 已换、Orbit 没换"的状态比不切换糟糕得多。
        Orbit switched = Orbit;
        CelestialBody newBody = Body;

        try
        {
            if (IsAncestorOf(dominant, Body))
            {
                // 离开：逐级向上切到父天体，直到抵达目标
                while (!ReferenceEquals(newBody, dominant))
                {
                    if (newBody.Parent is not { } parent) break;
                    switched = SoiTransition.ToParentFrame(switched, newBody, time);
                    newBody = parent;
                }
            }
            else if (IsDescendantOf(dominant, Body))
            {
                // 进入：逐级向下切到子天体
                while (!ReferenceEquals(newBody, dominant))
                {
                    CelestialBody next = FindChildTowards(newBody, dominant);
                    switched = SoiTransition.ToChildFrame(switched, next, time);
                    newBody = next;
                }
            }
            else
            {
                // 既不是祖先也不是后代，说明天体树和位置不自洽，保持原状更安全
                return false;
            }
        }
        catch (Exception exception) when (exception is NotSupportedException or ArgumentException)
        {
            // 切换时刻恰好落在近抛物线上，轨道拟合被拒绝。这一帧不切，
            // 下一帧位置变了多半就落在正常区间了。
            return false;
        }

        Orbit = switched;
        Body = newBody;
        SoiChangeCount++;
        return true;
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
        $"{Id} @{Body.Id} m={TotalMass:F0}kg Δv={DeltaVRemaining:F0}m/s {BurnPhase}";
}
