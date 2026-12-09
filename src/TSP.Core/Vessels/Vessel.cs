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

    /// <summary>当前这次点火是不是玩家手动油门点起来的（区别于机动节点）。</summary>
    public bool IsManualThrusting => BurnPhase == BurnPhase.Burning && _manualBurn;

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

    /// <summary>
    /// 点火方向（惯性系），在点火瞬间冻结。
    ///
    /// 只在 <see cref="BurnTracksOrbitalFrame"/> 关掉时使用（对照实验与回归测试）。
    /// 默认走"顺行跟随"：冻结方向会让一次 3131 m/s 的点火在 182 秒里斜推 12.4°，
    /// 平均余弦损失 0.195% —— 实测远点少 22,886 km。跟随顺行只剩一半损失，
    /// 剩下一半由规划器的 <see cref="BurnProfile"/> 补偿掉。
    /// </summary>
    private Double3 _burnDirection;
    private bool _burnJustCompleted;

    /// <summary>
    /// 当前这次点火是**手动油门**驱动的，还是机动节点驱动的。
    ///
    /// 两者的区别只有三处：油门缩放推力、没有"烧完指定 Δv"这个终点、
    /// 推力方向永远沿船体轴（手动飞行时"指向哪就飞向哪"）。
    /// 共用同一套 RK4 与质量流，所以手动点火不会变成另一套物理。
    /// </summary>
    private bool _manualBurn;

    public double TotalMass => DryMass + PropellantMass;

    /// <summary>
    /// 当前的发动机点火能力，交给规划器用。
    ///
    /// 规划器拿到它才能把"点火要烧一百多秒、期间速度方向在转"这件事算进去。
    /// 不给的话规划器只能按脉冲算，近抛物线转移上会偏出上万公里。
    /// </summary>
    public BurnProfile BurnProfile => new(Thrust, ExhaustVelocity, TotalMass);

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
    // 姿态与手动控制
    // ─────────────────────────────────────────────────────────

    /// <summary>姿态状态（朝向 + 体坐标系角速度）。</summary>
    public AttitudeState Attitude { get; private set; } = AttitudeState.Identity;

    /// <summary>手动控制输入。可以由键盘、手柄或自动驾驶写入。</summary>
    public ControlInput Control = ControlInput.Neutral;

    /// <summary>SAS 模式。默认 Manual —— 不接管输入。</summary>
    public SasMode Sas { get; set; } = SasMode.Manual;

    /// <summary>TrackDirection 模式下要跟踪的世界方向（单位向量）。</summary>
    public Double3 SasTargetDirection { get; set; }

    /// <summary>
    /// 是否让姿态参与飞行。关着的时候推力直接沿节点方向（旧行为），
    /// 开起来之后推力沿船体轴——没对准，Δv 就会打偏。
    /// 默认关闭，等渲染层接上手动控制再打开。
    /// </summary>
    public bool AttitudePhysicsEnabled { get; set; }

    /// <summary>
    /// 点火过程中，推力方向是否跟着轨道随动系一起转（"保持顺行"）。
    ///
    /// 开：整个点火期间推力始终对齐当前速度方向（节点里的 normal / radial
    /// 分量按比例保持），把有限推力的余弦损失压到零——真实运载器的做法。
    /// 关：惯性保持（方向在点火开始那一刻冻结），会吃到 sinc(nT/2) 的损失。
    ///
    /// 默认开。关掉只用于对照实验与回归测试。
    /// </summary>
    public bool BurnTracksOrbitalFrame { get; set; } = true;

    /// <summary>发动机矢量当前状态。</summary>
    public GimbalState Gimbal { get; private set; } = GimbalState.Rest;

    /// <summary>反作用轮当前状态（含已积累的角动量）。</summary>
    public ReactionWheelState ReactionWheels { get; private set; }

    /// <summary>上一步施加在船体上的合力矩大小（N·m），调试与面板用。</summary>
    public double LastAttitudeTorque { get; private set; }

    /// <summary>当前装载下的转动惯量。</summary>
    public InertiaTensor Inertia => Assembly?.MomentOfInertia(PropellantMass) ?? InertiaTensor.Zero;

    private Double3 _holdDirection;

    /// <summary>把当前指向记为保持目标（对应 KSP 的 SAS 稳定模式）。</summary>
    public void EngageHold()
    {
        _holdDirection = Attitude.ThrustAxisWorld;
        Sas = SasMode.Hold;
    }

    /// <summary>
    /// 推进姿态一步。返回施加的合力矩大小。
    ///
    /// 力矩来源按真实优先级分配：
    ///   1. 反作用轮 —— 不烧推进剂，但会饱和；
    ///   2. RCS —— 烧推进剂，力矩恒定；
    ///   3. 发动机矢量 —— 不在"需求"里，它是推力的副产品：推力偏了就有力矩。
    ///
    /// 这个顺序不是随意的：真实航天器优先用轮子（省燃料），
    /// 轮子饱和或需要大力矩时才开 RCS。玩家能感知到"轮子转满了，开始烧气了"。
    /// </summary>
    public double StepAttitude(double dt)
    {
        if (!AttitudePhysicsEnabled || dt <= 0.0) return 0.0;

        // 点火期间姿态由物理步内部推进（见 StepPhysics），这里直接退出。
        //
        // 为什么必须分开：推力方向由姿态决定，姿态就**属于**轨迹。
        // 如果姿态按真实帧时间积分、轨迹按游戏时间积分，同一发节点在
        // warp 1x 和 warp 100x 下会烧出不同的轨道 —— 时间是加速的，
        // 物理却不能跟着变，这违反"物理要诚实"。
        // 所以点火期间两者共用一个时钟（PhysicsStep），外面再推一次就是双倍。
        if (IsBurning) return 0.0;

        return IntegrateAttitude(dt);
    }

    private double IntegrateAttitude(double dt)
    {
        InertiaTensor inertia = Inertia;
        if (!inertia.IsPositive) return 0.0;

        Control.Clamp();

        double wheelMax = Assembly?.ReactionWheelTorque ?? 0.0;
        double wheelCapacity = Assembly?.ReactionWheelMomentum ?? 0.0;
        double rcsMax = Control.RcsEnabled ? Assembly?.RcsTorque ?? 0.0 : 0.0;
        double gimbalRange = Assembly?.GimbalRange ?? 0.0;

        var wheelAvailable = new Double3(
            ReactionWheels.AvailableTorque(wheelMax, wheelCapacity, 0),
            ReactionWheels.AvailableTorque(wheelMax, wheelCapacity, 1),
            ReactionWheels.AvailableTorque(wheelMax, wheelCapacity, 2));

        var rcsAvailable = new Double3(rcsMax, rcsMax, rcsMax);

        // ── 力矩需求 ──
        Double3 demand;

        // SAS 开着也必须能手动掰 —— 这是 KSP 一直以来的行为，也是唯一合理的行为：
        // 辅助系统不该抢操纵权。
        //
        // 优先级是"按下即接管，松手交还"：
        //   · 有输入 → 手动力矩，SAS 完全不参与；
        //   · 没输入 → SAS 按当前模式（保持 / 跟目标）把船掰回去。
        // 注意这里判的是 Control.IsNeutral（只看三轴），不看油门：
        // 一边推油门一边保持姿态是最常见的操作。
        bool pilotInput = !Control.IsNeutral;

        if (Sas == SasMode.Manual || pilotInput)
        {
            demand = AttitudeController.ManualTorque(Control, wheelAvailable + rcsAvailable);
        }
        else
        {
            Double3 target = Sas == SasMode.Hold ? _holdDirection : SasTargetDirection;
            demand = AttitudeController.TorqueToAlign(Attitude, inertia, target);
        }

        // ── 反作用轮 ──
        //
        // 注意：ReactionWheels / Gimbal / Attitude 都是 struct。
        // 直接写 `ReactionWheels.Spin(...)` 会作用在**属性返回的副本**上，
        // 改动随后被丢弃——力矩算得对，姿态却纹丝不动。
        // 所以一律"取出来 → 改副本 → 写回去"。
        Double3 wheelTorque = AttitudeController.ClampPerAxis(demand, wheelAvailable);

        ReactionWheelState wheels = ReactionWheels;
        wheels.Spin(wheelTorque, dt);
        ReactionWheels = wheels;

        // ── RCS：补足轮子给不出的部分 ──
        Double3 rcsTorque = AttitudeController.ClampPerAxis(demand - wheelTorque, rcsAvailable);

        if (rcsTorque.LengthSquared > 1e-12 && Assembly is { RcsMassFlow: > 0.0 } withRcs)
        {
            double load = rcsTorque.Length / (withRcs.RcsTorque * Math.Sqrt(3.0));
            double propellantUsed = withRcs.RcsMassFlow * Math.Clamp(load, 0.0, 1.0) * dt;
            PropellantMass = Math.Max(0.0, PropellantMass - propellantUsed);
        }

        // ── 发动机矢量 ──
        // 反解：τ_x = −d·F·δz，τ_z = +d·F·δx  ⇒  δx = τ_z/(dF)，δz = −τ_x/(dF)
        Double3 gimbalTorque = Double3.Zero;

        if (IsBurning && Thrust > 0.0 && gimbalRange > 0.0 && Assembly is { GimbalArm: > 0.0 } withEngine)
        {
            double armTorque = Thrust * withEngine.GimbalArm;   // 每弧度偏转产生的力矩（N·m/rad）
            var targetDeflection = new Double3(
                (demand - wheelTorque - rcsTorque).Z / armTorque,
                0.0,
                -(demand - wheelTorque - rcsTorque).X / armTorque);

            GimbalState gimbal = Gimbal;
            gimbal.Step(targetDeflection, gimbalRange, withEngine.GimbalResponse, withEngine.GimbalSlewRate, dt);
            Gimbal = gimbal;

            // 矢量偏转后的推力对船体产生的力矩：r × F
            Double3 thrustBody = Gimbal.ThrustDirection * Thrust;
            var engineOffset = new Double3(0.0, -withEngine.GimbalArm, 0.0);
            gimbalTorque = Double3.Cross(engineOffset, thrustBody);
        }
        else if (gimbalRange > 0.0)
        {
            GimbalState gimbal = Gimbal;
            gimbal.Step(Double3.Zero, gimbalRange, Assembly?.GimbalResponse ?? 12.0, Assembly?.GimbalSlewRate ?? 1.0, dt);
            Gimbal = gimbal;
        }

        Double3 totalTorque = wheelTorque + rcsTorque + gimbalTorque;

        AttitudeState attitude = Attitude;
        attitude.Integrate(totalTorque, inertia, dt);
        Attitude = attitude;

        LastAttitudeTorque = totalTorque.Length;
        return LastAttitudeTorque;
    }

    // ─────────────────────────────────────────────────────────
    // 状态查询
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 某时刻相对当前天体的状态。
    /// 点火期间只能取"当前"（物理积分没有解析解），所以返回最近一步的结果。
    /// </summary>
    public OrbitState StateAt(double time) => IsBurning
        // 点火中解析轨道不可信（位置被 RK4 积分推着走），用物理状态。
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
        // 手动油门点火时改节点是合法的：发动机是玩家开的，跟节点无关。
        // 只有"正在按节点烧"的时候才拒绝——那时换节点等于中途改主意，
        // 当前这一发的 Δv 会算不清。
        if (IsBurning && !_manualBurn)
            throw new InvalidOperationException("点火中不能改节点，先中止。");

        Node = node;

        if (_manualBurn)
        {
            // 手动点火进行中：只换节点，别把发动机状态一起清了。
            return;
        }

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
        _manualBurn = false;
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
                // 开启姿态物理后，没对准就不能点火——这是真实的：
                // 推力沿船体轴，船横着烧只会把 Δv 打偏。
                // 阈值 1.5°：这里不能用"cos 值损失可忽略"来判断。
                // 3131 m/s 的点火如果偏 7°，横向分量就有 380 m/s，
                // 四天后在 3.76e8 m 处就是 2 万多公里的脱靶——正好把 SOI 吃穿。
                // 姿态 PD 的稳态误差在 0.2° 量级，1.5° 不会卡住。
                if (!AttitudePhysicsEnabled || BurnAlignmentError() < 1.5 * Math.PI / 180.0)
                {
                    BeginBurn(pending, startAt);
                    AdvanceBurn(time);
                }
            }
        }

        // 节点烧完之后、或者干脆没有节点时，玩家压着油门就该点火。
        // 放在节点分支**之后**：有节点且对不准的时候不该偷偷烧起来，
        // 但节点刚烧完、油门还没松时，发动机应当继续工作（KSP 也是这样）。
        if (!IsBurning)
            TryBeginManualThrust(time);

        if (IsBurning && _manualBurn)
            AdvanceBurn(time);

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
            // 轨道线这一帧画旧值。物理状态仍在 _position / _velocity 里，不受影响。
        }
    }

    private void BeginBurn(ManeuverNode node, double startTime)
    {
        OrbitState state = Orbit.StateAt(startTime);

        _position = state.Position;
        _velocity = state.Velocity;
        _clock = startTime;

        _activeBurn = node;

        // 顺序很重要：DirectionFor 在"未点火"分支里用 Orbit.StateAt(node.Time)，
        // 所以必须在把 BurnPhase 改成 Burning 之前算出来。
        _burnDirection = DirectionFor(node);

        BurnTotalDeltaV = node.DeltaV;
        BurnRemainingDeltaV = node.DeltaV;
        BurnElapsedTime = 0.0;
        BurnPhase = BurnPhase.Burning;
        Node = node;
        _manualBurn = false;

        RefitOrbit();
    }

    /// <summary>
    /// 玩家压着油门、又没有节点要执行 → 直接点火。
    ///
    /// 这条路以前根本不存在：推力**只**由机动节点驱动，于是压 Shift 只是让
    /// 面板上的数字从 0% 涨到 100%，发动机一声不响。手动飞行（试车、着陆、
    /// 修轨道）全靠它，缺了它整艘船只能按脚本走。
    ///
    /// 手动点火没有"烧完指定 Δv"这个终点：发动机开着就一直烧，
    /// 直到松开油门或推进剂见底。
    /// </summary>
    private void TryBeginManualThrust(double time)
    {
        if (Control.Throttle <= 1e-6) return;
        if (Thrust <= 0.0 || PropellantMass <= 1e-9) return;
        if (!double.IsFinite(time)) return;

        OrbitState state;
        try
        {
            state = Orbit.StateAt(time);
        }
        catch (Exception)
        {
            return;
        }

        _manualBurn = true;
        _activeBurn = default;

        _position = state.Position;
        _velocity = state.Velocity;
        _clock = time;

        // 面板上"剩余 Δv"对手动点火来说就是"这箱油还能烧出多少"。
        BurnTotalDeltaV = DeltaVRemaining;
        BurnRemainingDeltaV = DeltaVRemaining;
        BurnElapsedTime = 0.0;
        BurnPhase = BurnPhase.Burning;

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

        // 手动点火按油门缩放；节点点火永远满推力（节点的 Δv 就是按满推力算的）。
        double throttle = _manualBurn ? Math.Clamp(Control.Throttle, 0.0, 1.0) : 1.0;

        if (throttle <= 1e-9)
        {
            // 松油门 = 关机。手动点火没有"烧完指定 Δv"的终点，松手就是终点。
            FinishBurn();
            return;
        }

        massFlow *= throttle;

        // 本步能烧掉的 Δv
        double dvCapacity = ExhaustVelocity * Math.Log(mass / Math.Max(mass - massFlow * dt, 1e-12));

        // 剩余 Δv 不足一步的容量 → 缩短步长，正好烧完。
        // 不缩的话最后一步会超烧，远点会比计划高出一截，玩家会以为是"节点算错了"。
        // 手动点火不适用：它没有目标 Δv，烧到没油为止。
        if (!_manualBurn && BurnRemainingDeltaV < dvCapacity)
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

        // 点火期间姿态与轨迹共用一个时钟（见 StepAttitude 的说明）。
        // 目标方向必须按**当前**状态重算：跟顺行意味着目标自己在转。
        if (AttitudePhysicsEnabled)
        {
            if (!_manualBurn && Sas == SasMode.TrackDirection && Node is { IsEmpty: false } aimNode)
                SasTargetDirection = DirectionFor(aimNode);

            IntegrateAttitude(dt);
        }

        Double3 direction = ThrustDirection();
        double mu = Body.GravitationalParameter;

        // 本步的平均推力加速度：必须由**本步消耗的 Δv** 反推，而不是 Thrust / mass。
        //
        // 本步的平均推力加速度：由**本步消耗的 Δv** 反推，而不是 Thrust / mass。
        //
        // 两者一阶等价（差 6e-4 m/s，实测可以忽略），选前者是为了让
        // "积分出来的速度增量"与"火箭方程记的账"是同一个数：
        // 下面 BurnRemainingDeltaV 减的就是 dvCapacity，加速度也用它算，
        // 于是记账与动力学不可能悄悄走偏。复盘时少一类"到底是哪边算错了"的问题。
        double thrustAcceleration = dvCapacity / dt;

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

        // 手动点火结束后**不要**清节点：玩家一边压油门一边看着节点，
        // 松油门就把节点弄丢了，那是最气人的一类 bug。
        // 只有节点驱动的点火才在结束时消费掉自己。
        if (!_manualBurn)
        {
            Node = null;
            _burnJustCompleted = true;
        }

        _manualBurn = false;
        RefitOrbit();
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

    /// <summary>
    /// 某个节点要求的推力方向（惯性系）。不含姿态误差——用来判断"对准了没有"。
    ///
    /// 注意这里用节点自己的 Δv 归一化，而不是 <see cref="BurnTotalDeltaV"/>：
    /// 后者只在点火开始后才有值，否则"对准检查"会退化成"当前速度方向"，
    /// 于是点火前永远显示 0° 误差，等真烧起来才发现偏了 116°。
    /// </summary>
    private Double3 DirectionFor(in ManeuverNode node)
    {
        double total = node.DeltaV;
        if (total <= 0.0)
            return Orbit.StateAt(_clock).Velocity.Normalized;

        OrbitState state;

        if (IsBurning)
        {
            // 点火中：默认让推力方向跟着**轨道随动系**一起转，也就是"保持顺行"。
            //
            // 为什么不是惯性保持：182 秒的点火里速度方向自己会转过 12.4°，
            // 惯性保持意味着全程有一半时间在斜着推，平均余弦损失
            // sinc(6.2°) = 0.998 —— 看似只有 0.2%，但近抛物线转移极敏感：
            // 实测远点从 376,024 km 掉到 353,090 km，差 23,000 km，
            // 到达时刻提前 10.2 小时（开普勒一算就对上：a 缩 6% → t 缩 8.9%）。
            // 真实运载器也正是靠"保持顺行 / 重力转弯"把这部分损失压到零的。
            if (!BurnTracksOrbitalFrame) return _burnDirection;

            state = new OrbitState(_position, _velocity);
        }
        else
        {
            // 未点火时用**节点时刻**的状态：滑行阶段 _clock 停在历元上，
            // 直接拿它算出来的方向是"很久以前的顺行方向"，偏得离谱。
            state = Orbit.StateAt(node.Time);
        }

        OrbitBasis basis;
        try
        {
            basis = OrbitBasis.FromState(state.Position, state.Velocity);
        }
        catch (ArgumentException)
        {
            return state.Velocity.Normalized;
        }

        // 用归一化的分量合成方向：这样方向只由节点比例决定，
        // 不会因为剩余 Δv 变小而在中途改变指向。
        Double3 direction = basis.Compose(
            node.Prograde / total,
            node.Normal / total,
            node.Radial / total);

        double length = direction.Length;
        return length > 1e-9 ? direction * (1.0 / length) : basis.Prograde;
    }

    /// <summary>
    /// 实际推力方向（惯性系）。姿态物理开启后，它由**船体轴 + 万向节偏转**决定，
    /// 不再等同于节点方向——没对准，Δv 就打偏。这正是手动飞行与自动驾驶的区别。
    /// </summary>
    private Double3 ThrustDirection()
    {
        // 手动点火的推力**永远**沿船体轴，与 AttitudePhysicsEnabled 无关：
        // "手动飞行 = 指向哪就飞向哪"是这个模式唯一的含义。
        // 节点点火才按开关决定（关掉时直接用节点方向，方便测试与旧行为）。
        if (_manualBurn || AttitudePhysicsEnabled)
            return Attitude.ToWorld(Gimbal.ThrustDirection);

        if (BurnPhase != BurnPhase.Burning) return Orbit.StateAt(_clock).Velocity.Normalized;

        return DirectionFor(_activeBurn);
    }

    /// <summary>
    /// 待执行节点要求的推力方向（惯性系，当前时刻）。
    ///
    /// 渲染层/自动驾驶要"对准节点"时必须用这个，而不是
    /// <see cref="ManeuverNode.DeltaVVector"/>：后者是相对轨道历元的向量，
    /// 飞船沿轨道走一段之后，同一个节点在新位置上的方向已经变了。
    /// 用错的话会对着一个过期方向转，转完一检查还差 110°。
    /// </summary>
    public Double3 PendingBurnDirection() =>
        Node is { IsEmpty: false } node
            ? DirectionFor(node)
            : Orbit.StateAt(_clock).Velocity.Normalized;

    /// <summary>当前船体推力轴与节点要求方向的夹角（rad）。</summary>
    public double BurnAlignmentError()
    {
        if (Node is not { IsEmpty: false } node)
            return 0.0;

        Double3 required = DirectionFor(node);
        Double3 actual = Attitude.ThrustAxisWorld;

        if (required.LengthSquared < 1e-12 || actual.LengthSquared < 1e-12) return 0.0;

        return Math.Atan2(Double3.Cross(required, actual).Length, Double3.Dot(required, actual));
    }

    /// <summary>把船体推力轴摆到指定方向（初始化与自动驾驶用）。</summary>
    public void AlignThrustAxis(Double3 worldDirection) =>
        Attitude = AttitudeState.PointingAlong(worldDirection);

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
