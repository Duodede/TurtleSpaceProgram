using System;
using System.Collections.Generic;
using TSP.Core.Maneuvers;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Terrain;
using TSP.Core.World;

using TSP.Core.Vessels;
using MassProps = TSP.Core.Physics.MassProperties;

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
public sealed partial class Vessel
{
    /// <summary>物理积分步长（s）：固定 1/120，与 PhysicsConstants.FixedDt 同源。</summary>
    public const double PhysicsStep = PhysicsConstants.FixedDt;

    /// <summary>一次 SyncTo 里最多走多少物理步，防止时间跳跃时卡死。</summary>
    public const int MaxStepsPerSync = 400_000;

    /// <summary>进入 LocalFlight 的大气密度阈值（kg/m³，USSA76 下 Tulth 约 67 km）。</summary>
    public const double AtmosphereSimulationDensity = 1.0e-4;

    /// <summary>离开 LocalFlight 的迟滞阈值（kg/m³，USSA76 下 Tulth 约 89 km；大气顶界 90 km）。</summary>
    public const double AtmosphereExitDensity = 1.0e-6;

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

    /// <summary>剩余推进剂质量（kg；所有推进剂资源之和）。</summary>
    public double PropellantMass { get; private set; }

    /// <summary>
    /// 各部件、各推进剂资源（液氢 / 液氧）的容量与存量；旧构造（无装配体）的测试船为 null。
    /// <see cref="PropellantMass" /> 始终等于 <see cref="VesselResources.TotalAmount" />。
    /// </summary>
    public VesselResources? Resources { get; }

    /// <summary>
    /// 按混合比实际还能烧掉的推进剂质量（kg）：各资源段分别受最紧缺组分限制后求和。
    /// 满箱时等于 <see cref="PropellantMass" />；某组分被手动抽走/烧光后只剩另一种时降为 0
    /// （剩下的单组分推进剂是死重，不产生 Δv，也点不着发动机）。
    /// </summary>
    public double UsablePropellantMass
    {
        get
        {
            if (Resources is null) return PropellantMass;
            double total = 0.0;
            for (int segment = 0; segment < Resources.SegmentCount; segment++)
                total += Resources.UsablePropellantInSegment(segment);
            return total;
        }
    }

    /// <summary>按混合比扣推进剂并同步各贮箱的资源存量（全船范围；RCS / 瞬时脉冲用）。</summary>
    private void ConsumePropellant(double requestedMass)
    {
        if (requestedMass <= 0.0 || PropellantMass <= 0.0)
            return;

        double requested = Math.Min(requestedMass, PropellantMass);
        if (Resources is not null)
        {
            Resources.Consume(requested);
            // 以资源账本为唯一真值，避免逐次减法把浮点残差留在标量里（残渣会让引擎卡在 Burning）。
            PropellantMass = Resources.TotalAmount;
        }
        else
        {
            PropellantMass = Math.Max(0.0, PropellantMass - requested);
        }
    }

    /// <summary>
    /// 发动机燃烧扣推进剂：按激活发动机的推力权重，只从各自所在资源段（分离环隔开的区域）抽取，
    /// 推进剂不会穿过分离器。没有装配体/发动机时退回全船消耗。
    /// </summary>
    private void ConsumeEnginePropellant(double requestedMass)
    {
        if (requestedMass <= 0.0 || PropellantMass <= 0.0)
            return;

        VesselAssembly? assembly = Assembly;
        if (Resources is null || assembly is null || assembly.Engines.Count == 0)
        {
            ConsumePropellant(requestedMass);
            return;
        }

        double totalWeight = 0.0;
        foreach (EngineMount engine in assembly.Engines)
        {
            if (!IsEngineActive(engine.PartIndex) || !IsEngineFed(engine.PartIndex))
                continue;
            totalWeight += engine.Thrust;
        }

        if (totalWeight <= 0.0)
            return;

        double requested = Math.Min(requestedMass, PropellantMass);
        for (int segment = 0; segment < Resources.SegmentCount; segment++)
        {
            double weight = 0.0;
            foreach (EngineMount engine in assembly.Engines)
            {
                if (!IsEngineActive(engine.PartIndex) || !IsEngineFed(engine.PartIndex))
                    continue;
                if (Resources.SegmentOf(engine.PartIndex) == segment)
                    weight += engine.Thrust;
            }

            if (weight <= 0.0) continue;
            double share = requested * (weight / totalWeight);
            Resources.ConsumeInSegment(segment, share);
        }

        PropellantMass = Resources.TotalAmount;
    }

    /// <summary>反作用轮每瓦秒折算成多少 EC（极小量，仅用于"动作时轻微耗电"；不改姿控能力）。</summary>
    public const double ReactionWheelEcPerWattSecond = 1e-4;

    private void DrainReactionWheelElectricCharge(Double3 wheelTorque, double dt)
    {
        if (Resources is null || Assembly is null || dt <= 0.0 || wheelTorque.LengthSquared <= 1e-18)
            return;

        double wheelMax = Assembly.ReactionWheelTorque;
        if (wheelMax <= 0.0)
            return;

        double load = Math.Clamp(wheelTorque.Length / (wheelMax * Math.Sqrt(3.0)), 0.0, 1.0);
        double power = 0.0;
        foreach (PartModule module in Assembly.Modules)
            if (module is ReactionWheelModule wheel)
                power += wheel.PowerDraw;

        if (power <= 0.0)
            return;

        Resources.ConsumeElectricCharge(power * load * ReactionWheelEcPerWattSecond * dt);
    }

    /// <summary>某部件上的发动机所在资源段是否还有推进剂（分离器两侧互相隔离）。</summary>
    public bool IsEngineFed(int partIndex)
    {
        if (Resources is null) return true;
        int segment = Resources.SegmentOf(partIndex);
        if (segment < 0) return false;
        // 必须按混合比还凑得齐所有推进剂组分：只剩液氧（液氢烧光）时发动机已经失料，
        // 不能继续给推力、也不能再去动剩下的氧化剂。
        return Resources.UsablePropellantInSegment(segment) > 1e-9;
    }

    private readonly double _ratedThrust;
    private readonly double _ratedExhaustVelocity;

    /// <summary>
    /// 当前可用（已激活级）发动机的真空推力合计（N）。
    /// 没有分级（旧构造测试船 / 默认旧行为）时等于额定总推力；
    /// 有分级且还没触发发动机所在级时为 0 —— 所以"没按空格"时压油门不会点着发动机。
    /// </summary>
    public double Thrust
    {
        get
        {
            if (Staging is null || Assembly is null || Assembly.Engines.Count == 0)
                return _ratedThrust;

            double thrust = 0.0;
            foreach (EngineMount engine in Assembly.Engines)
                if (Staging.IsEngineActive(engine.PartIndex) && IsEngineFed(engine.PartIndex))
                    thrust += engine.Thrust;
            return thrust;
        }
    }

    /// <summary>当前可用发动机的等效排气速度（m/s）；没有可用发动机时返回额定值。</summary>
    public double ExhaustVelocity
    {
        get
        {
            if (Staging is null || Assembly is null || Assembly.Engines.Count == 0)
                return _ratedExhaustVelocity;

            double thrust = 0.0;
            double flow = 0.0;
            foreach (EngineMount engine in Assembly.Engines)
            {
                if (!Staging.IsEngineActive(engine.PartIndex) || !IsEngineFed(engine.PartIndex)) continue;
                thrust += engine.Thrust;
                if (engine.ExhaustVelocity > 0.0)
                    flow += engine.Thrust / engine.ExhaustVelocity;
            }

            return thrust > 0.0 && flow > 0.0 ? thrust / flow : _ratedExhaustVelocity;
        }
    }

    /// <summary>额定总推力（全部发动机，不含分级门控）；VAB/规划器显示用。</summary>
    public double RatedThrust => _ratedThrust;

    /// <summary>分级状态；null = 未启用分级（旧构造的测试船，所有发动机默认可用）。</summary>
    public VesselStaging? Staging { get; }

    /// <summary>某部件上的发动机当前是否已激活（未启用分级时恒为 true）。</summary>
    public bool IsEngineActive(int partIndex) => Staging is null || Staging.IsEngineActive(partIndex);

    /// <summary>某部件上的分离环是否已触发（未启用分级时恒为 false）。</summary>
    public bool IsDecouplerFired(int partIndex) => Staging is not null && Staging.IsDecouplerFired(partIndex);

    /// <summary>是否还有可触发的分级。</summary>
    public bool HasNextStage => Staging is { HasNextStage: true };

    /// <summary>
    /// 触发下一分级（空格键）：激活该级发动机、触发该级分离环，返回本级动作列表。
    /// 没有分级或已无下一级时返回空列表。
    /// </summary>
    public IReadOnlyList<StageAction> ActivateNextStage()
    {
        if (Staging is null) return Array.Empty<StageAction>();
        return Staging.ActivateNextStage();
    }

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

    /// <summary>物理状态对应的时刻（点火与地面接触期间有效）。</summary>
    private double _clock;
    private Double3 _position;
    private Double3 _velocity;
    private ManeuverNode _activeBurn;

    // ── 地面接触 ────────────────────────────────────────────
    //
    // 轨道滑行仍然用解析轨道求值（快、准、可预测）；只有“碰到地面”之后
    // 才切到这里的数值积分。两者不能同时跑：地面上若还按轨道公式算，
    // 下一步就会把船从地里“穿”过去。
    private bool _onSurface;

    /// <summary>
    /// 物理状态暂时无法用开普勒轨道表示（例如从地面垂直起飞，角动量≈0）。
    /// 此时 <c>_position/_velocity</c> 才是真值，必须继续数值积分，不能掉回旧轨道。
    /// </summary>
    private bool _stateAuthoritative;

    private TerrainSurface? _surface;
    private CelestialBody? _surfaceBody;
    private Double3[] _contactPoints = Array.Empty<Double3>();
    private double _contactPointsPropellant;
    private int _airborneSteps;
    private double _surfaceAltitude = double.PositiveInfinity;
    private int _surfaceContactCount;

    /// <summary>本步算出的控制力矩（体坐标），交给 Bepu 求解器施加。</summary>
    private Double3 _solverControlTorque;

    /// <summary>
    /// 恢复系数：撞地时保留下来的法向速度比例。
    ///
    /// Bepu v2 没有恢复系数，弹性靠 <see cref="BepuContactWorld.ApplyBounce"/> 手动施加。
    /// 0.30 ≈ 撞 10 m/s 弹回 3 m/s（约 0.5 m 高）：肉眼看得见"弹了一下"，
    /// 又不至于像橡皮球一样跳个不停。真实着陆器基本不弹（起落架吸能），
    /// 这里保留一点弹性是为了让接触"有手感"，不是模拟碰碰球。
    /// </summary>
    private const double BounceRestitution = 0.30;

    /// <summary>本次接触是否已经弹过（避免静置时被反复弹起）。</summary>
    private bool _bounceArmed;

    /// <summary>
    /// 姿态被外部（放置 / 瞬移 / 测试）直接改过，需要在下一步同步给接触求解器。
    ///
    /// 为什么需要这个标记：地面模式下姿态由求解器独占演化，
    /// 若每步都把 Vessel 的姿态写回求解器，求解器刚转过的角度会被旧值覆盖
    /// （表现是"按转向键船不动"或"落地被摆正"）。
    /// 但外部改姿态时又必须同步一次，否则两边姿态分叉、接触力矩算在错误的朝向上。
    /// </summary>
    private bool _attitudeDirty;

    /// <summary>
    /// 接触刚度与阻尼按“每公斤”给：k = m·60 N/m，c = m·7 N·s/m。
    /// 8 个底环点合计刚度 ≈ 480·m，静置下沉约 1 cm；单点支撑时约 7 cm。
    /// 50 Hz 积分下 ω·dt ≈ 1，仍在稳定区。
    /// </summary>
    private const double ContactSpringPerMass = 60.0;
    private const double ContactDampingPerMass = 3.5;
    private const double ContactFrictionPerMass = 4.0;

    /// <summary>
    /// 阻尼从 0 渐入到满值的穿透深度（m）。
    /// 接触瞬间若直接给满阻尼，法向速度会被一步“刹反”，船就弹起来；
    /// 按穿透深度渐入，先由弹簧接住，再逐步加阻尼。
    /// </summary>
    private const double ContactDampingRamp = 0.04;

    /// <summary>库仑摩擦系数。0.8 对应大部分岩石/土壤，能站住约 38° 的坡。</summary>
    private const double ContactFrictionCoefficient = 0.8;

    /// <summary>允许的穿透量（m）。小于它的穿透只做位置修正，不再加弹簧力。</summary>
    private const double ContactSlop = 0.005;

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

    // ── 固定 tick / 物理域 / 气动基础 ─────────────────────────
    private OrbitState _previousState = new(Double3.Zero, Double3.Zero);
    private AttitudeState _previousAttitude = AttitudeState.Identity;
    private bool _hasPreviousState;

    /// <summary>本 tick 的力/力矩累积器；所有力源只写它，积分器统一消费。</summary>
    private ForceAccumulator _forces = new();
    private VehicleGeometry? _vehicleGeometry;
    private VesselAssembly? _vehicleGeometryAssembly;
    private MassProps _massPropertiesCache;
    private double _massPropertiesPropellant = double.NaN;
    private AirData _airData;
    private PartThermal[]? _thermalProps;
    private VesselAssembly? _thermalPropsAssembly;
    private ReentryThermalState? _thermalState;
    private double _thermalClock;
    private bool _hasThermalClock;
    private double _lastSolverMass = -1.0;
    private double _lastSolverPropellant = -1.0;
    private bool _localFlightMode;
    private int _restTicks;

    /// <summary>最近一次采样的空气状态（Heads-up / 气动模型用）。</summary>
    public AirData AirData => _airData;

    /// <summary>再入热状态：每零件皮肤温度、剩余烧蚀剂、激波温度与激波/凝结强度。</summary>
    public ReentryThermalState Thermal
    {
        get
        {
            EnsureThermalState();
            return _thermalState!;
        }
    }

    /// <summary>整船最高皮肤温度（K）。</summary>
    public double MaxSkinTemperatureK => Thermal.MaxTemperatureK;

    /// <summary>重置再入热状态（放置到地面或测试重摆状态时调用）。</summary>
    public void ResetThermal()
    {
        _thermalProps = null;
        _thermalPropsAssembly = null;
        _thermalState = null;
        _hasThermalClock = false;
    }

    private PartThermal[] EnsureThermalState()
    {
        IReadOnlyList<PartInstance> parts = Assembly?.Parts ?? Array.Empty<PartInstance>();
        if (_thermalProps is null || !ReferenceEquals(_thermalPropsAssembly, Assembly))
        {
            var props = new PartThermal[parts.Count];
            for (int i = 0; i < parts.Count; i++)
                props[i] = parts[i].Definition.Thermal;

            _thermalProps = props;
            _thermalPropsAssembly = Assembly;

            double ambient = AmbientTemperatureK();
            var state = new ReentryThermalState(props.Length, ambient);
            ReentryThermalModel.Reset(state, props, ambient);
            _thermalState = state;
        }

        return _thermalProps!;
    }

    private double AmbientTemperatureK()
    {
        double altitude = _airData.Altitude;
        if (!Body.Atmosphere.HasAtmosphere) return 250.0;
        double top = Math.Max(Body.Atmosphere.TopAltitude - 1.0, 0.0);
        return Math.Max(3.0, Body.Atmosphere.TemperatureAtAltitude(Math.Clamp(altitude, -500.0, top)));
    }

    /// <summary>用本 tick 的 <see cref="_airData" /> 推进再入热模型（固定 tick，步长上限 0.25 s）。</summary>
    private void AdvanceThermal(double dt)
    {
        if (dt <= 0.0 || Assembly is null) return;
        PartThermal[] props = EnsureThermalState();
        if (props.Length == 0) return;

        double ambient = AmbientTemperatureK();
        while (dt > 1.0e-9)
        {
            double step = Math.Min(dt, ReentryThermalModel.MaxStepDt);
            ReentryThermalModel.Step(_thermalState!, _airData, Attitude.Orientation, VehicleGeometry, props, ambient, step);
            dt -= step;
        }
    }

    /// <summary>解析轨道上没有物理 tick：离域期间只按模拟时间做被动辐射冷却。</summary>
    private void CoolThermalCoast(double dt)
    {
        if (dt <= 0.0 || Assembly is null || _thermalState is null) return;
        PartThermal[] props = EnsureThermalState();
        if (props.Length == 0) return;

        double ambient = AmbientTemperatureK();
        AirData vacuum = AirData.Vacuum(_airData.Altitude, Double3.Zero, Double3.Zero);
        while (dt > 1.0e-9)
        {
            double step = Math.Min(dt, ReentryThermalModel.MaxStepDt);
            ReentryThermalModel.Step(_thermalState!, vacuum, Attitude.Orientation, VehicleGeometry, props, ambient, step);
            dt -= step;
        }
    }

    /// <summary>气动力模型。默认真空零力；后续空气动力学只需注入实现。</summary>
    public IAerodynamicModel Aerodynamics { get; set; } = NoAerodynamics.Instance;

    /// <summary>当前油门比例（0..1），供气动底部阻力做喷流遮蔽修正。</summary>
    private double AerodynamicThrottleFraction
    {
        get
        {
            if (!IsBurning || Thrust <= 0.0 || PropellantMass <= 1e-12) return 0.0;
            return _manualBurn ? Math.Clamp(Control.Throttle, 0.0, 1.0) : 1.0;
        }
    }

    /// <summary>
    /// 采样当前大气并按船体姿态求一次气动力/力矩（世界系力、船体系力矩）。
    /// 空气密度低于局部模拟阈值时直接返回 false（零力）。
    /// </summary>
    private bool EvaluateAerodynamics(double dt, out Double3 forceWorld, out Double3 torqueBody)
    {
        forceWorld = Double3.Zero;
        torqueBody = Double3.Zero;

        double referenceRadius = HasTerrainForCurrentBody ? _surface!.MeanRadius : Body.Radius;
        _airData = AirData.Sample(Body, _position, _velocity, referenceRadius);
        if (!_airData.Valid || _airData.Density <= AtmosphereSimulationDensity)
            return false;

        _forces.Clear();
        var context = new AeroContext(
            _airData,
            MassProperties,
            VehicleGeometry,
            Attitude.Orientation,
            _clock,
            dt,
            Attitude.AngularVelocity,
            AerodynamicThrottleFraction);
        Aerodynamics.Accumulate(context, ref _forces);

        forceWorld = _forces.Force;
        torqueBody = Attitude.ToBody(_forces.Torque);
        return true;
    }

    /// <summary>当前模拟域。</summary>
    public PhysicsRegime Regime => (_onSurface || _inWater || ContactSolver is not null)
        ? PhysicsRegime.LocalContact
        : (IsBurning || _stateAuthoritative || _localFlightMode)
            ? PhysicsRegime.LocalFlight
            : PhysicsRegime.OnRails;

    /// <summary>当前质量属性（湿质心 + 惯量）：姿态、接触、渲染与气动的唯一来源。</summary>
    public MassProps MassProperties
    {
        get
        {
            if (Assembly is not { } assembly)
                return new MassProps(TotalMass, 0.0, InertiaTensor.Zero);

            double propellant = PropellantMass;
            if (propellant != _massPropertiesPropellant)
            {
                _massPropertiesCache = MassProps.FromAssembly(assembly, propellant);
                _massPropertiesPropellant = propellant;
            }

            return _massPropertiesCache;
        }
    }

    /// <summary>湿质心距船底高度（m，Y 分量）。</summary>
    public double CenterOfMassHeight => MassProperties.CenterOfMassHeight;

    /// <summary>湿质心在船体局部坐标里的完整位置（含侧贴导致的 X/Z 偏移）。</summary>
    public Double3 CenterOfMassLocal => MassProperties.CenterOfMassLocal;

    /// <summary>
    /// 装配体外形几何摘要（迎风/侧面积、压心、参考面积），按装配体引用缓存。
    /// 形状与推进剂装载无关；随油耗变化的质心请读 <see cref="MassProperties" />。
    /// </summary>
    public VehicleGeometry VehicleGeometry
    {
        get
        {
            if (_vehicleGeometry is null || !ReferenceEquals(_vehicleGeometryAssembly, Assembly))
            {
                _vehicleGeometry = VehicleGeometry.FromAssembly(Assembly, PropellantMass);
                _vehicleGeometryAssembly = Assembly;
            }

            return _vehicleGeometry;
        }
    }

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

    /// <summary>当前可用发动机的质量流量（kg/s）。</summary>
    public double MassFlowRate
    {
        get
        {
            if (Staging is null || Assembly is null || Assembly.Engines.Count == 0)
                return _ratedThrust > 0.0 ? _ratedThrust / _ratedExhaustVelocity : 0.0;

            double flow = 0.0;
            foreach (EngineMount engine in Assembly.Engines)
                if (Staging.IsEngineActive(engine.PartIndex) && IsEngineFed(engine.PartIndex)
                    && engine.ExhaustVelocity > 0.0)
                    flow += engine.Thrust / engine.ExhaustVelocity;
            return flow;
        }
    }

    /// <summary>当前推重比产生的加速度（m/s²）。</summary>
    public double ThrustAcceleration => TotalMass > 0.0 ? Thrust / TotalMass : 0.0;

    /// <summary>
    /// 当前实际作用在发动机上的油门比例（0..1）：手动点火跟 <see cref="ControlInput.Throttle" />，
    /// 机动节点点火恒为 1，未点火为 0。渲染羽流与物理共用这一口径。
    /// </summary>
    public double EffectiveThrottle => ActiveThrottle;

    /// <summary>剩余 Δv（m/s），齐奥尔科夫斯基公式；按混合比可用推进剂计算（烧不掉的单组分余料不算）。</summary>
    public double DeltaVRemaining
    {
        get
        {
            double usable = UsablePropellantMass;
            if (usable <= 1e-9 || DryMass <= 0.0) return 0.0;
            double finalMass = Math.Max(DryMass, TotalMass - usable);
            return ExhaustVelocity * Math.Log(TotalMass / finalMass);
        }
    }

    /// <summary>把剩余推进剂烧完需要的时间（s）。</summary>
    public double BurnTimeRemaining => MassFlowRate > 0.0 ? UsablePropellantMass / MassFlowRate : 0.0;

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
        double propellantMass,
        VesselStaging? staging = null)
        : this(
            id,
            displayName,
            body,
            orbit,
            assembly.DryMass,
            propellantMass,
            assembly.Thrust,
            assembly.ExhaustVelocity,
            assembly,
            staging)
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
        VesselAssembly? assembly,
        VesselStaging? staging = null)
    {
        ArgumentNullException.ThrowIfNull(body);

        if (dryMass <= 0.0) throw new ArgumentOutOfRangeException(nameof(dryMass));
        if (propellantMass < 0.0) throw new ArgumentOutOfRangeException(nameof(propellantMass));
        if (thrust < 0.0) throw new ArgumentOutOfRangeException(nameof(thrust));
        // 没有发动机的 craft（VAB 里只搭了结构件）推力为 0、排气速度也为 0，必须允许发射；
        // 只有"有推力却没有有效排气速度"才是物理上矛盾的数据。
        if (thrust > 0.0 && exhaustVelocity <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(exhaustVelocity));
        if (exhaustVelocity < 0.0)
            throw new ArgumentOutOfRangeException(nameof(exhaustVelocity));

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
        Resources = assembly is not null ? new VesselResources(assembly, propellantMass) : null;
        // 有配件级资源装填时以资源账本为准（VAB 里把某个贮箱设成少装/空箱，整船推进剂随之减少）。
        PropellantMass = Resources is not null ? Resources.TotalAmount : propellantMass;
        _ratedThrust = thrust;
        _ratedExhaustVelocity = exhaustVelocity;
        Staging = staging;
        Assembly = assembly;
        RebuildContactPoints();

        _clock = orbit.Epoch;
        _syncTime = orbit.Epoch;
        _position = orbit.StateAt(_clock).Position;
        _velocity = orbit.StateAt(_clock).Velocity;
    }

    /// <summary>零件装配体。用旧构造函数创建的测试舰船没有这个字段。</summary>
    public VesselAssembly? Assembly { get; }

    // ─────────────────────────────────────────────────────────
    // 地面状态（供渲染层与测试读取）
    // ─────────────────────────────────────────────────────────

    /// <summary>是否处于地面接触模式（物理由接触求解器推进，而不是解析轨道）。</summary>
    public bool IsOnSurface => _onSurface;

    /// <summary>
    /// 是否"在地面上"（解析轨道不成立、渲染不该画轨道线）。
    ///
    /// 判据必须是 <see cref="IsOnSurface"/> **或** <see cref="ContactSolver"/> 挂着，
    /// 不能只看前者：撞地弹起后 / 求解器接管时 `_onSurface` 会是 false，
    /// 但船仍在物理气泡里，解析轨道已失效（它停在落地前那条轨道上，会穿过地表）。
    /// 视图层（锁 1×、不画轨道）与物理层必须共用这一个源头——
    /// 各处自己写 `IsOnSurface || ContactSolver is not null` 早晚漏一处，
    /// 横躺在地面静止时地图视图又冒出航天器轨道线就是这么来的。
    /// </summary>
    public bool IsOnGround => _onSurface || _inWater || ContactSolver is not null;

    /// <summary>船体最低接触点相对地表的净空（m）。负值表示已穿透。</summary>
    public double SurfaceAltitude
    {
        get
        {
            // 离地后缓存的净空是“离开那一瞬”的旧值；面板/测试要的是当前值。
            if (!_onSurface)
            {
                ProbeSurface(_position, Attitude, out double clearance, out _);
                return clearance;
            }

            return _surfaceAltitude;
        }
    }

    /// <summary>
    ///     给定时刻相对当前天体地表的最低接触点净空（m）。
    ///     <para>
    ///         滑行阶段解析轨道是权威，<see cref="_position" /> 只在点火/接触时更新；
    ///         直接读 <see cref="SurfaceAltitude" /> 会停在最后一次点火结束时的旧高度，
    ///         高轨道读数因此不是当前值。HUD 与需要跟随时间的地方用这个重载。
    ///     </para>
    /// </summary>
    public double SurfaceAltitudeAt(double time)
    {
        OrbitState state = StateAt(time);
        ProbeSurface(state.Position, Attitude, out double clearance, out _, time);
        return clearance;
    }

    /// <summary>本步真正压在地形上的接触点数。</summary>
    public int SurfaceContactCount => _surfaceContactCount;

    /// <summary>
    /// 当前状态能否用开普勒根数表示。垂直起飞/垂直下落时角动量≈0，
    /// 根数无定义，面板应显示“suborbital”而不是上一条旧轨道。
    /// </summary>
    public bool HasValidOrbit => !_stateAuthoritative;

    /// <summary>当前附着的地形。没有地形时按天体平均半径做球面碰撞。</summary>
    public TerrainSurface? Surface => _surface;

    /// <summary>挂载的地形是否属于当前天体。切了 SOI 之后不能继续用母星高度场。</summary>
    public bool HasTerrainForCurrentBody =>
        _surface is not null && ReferenceEquals(Body, _surfaceBody);

    /// <summary>
    /// 把地形挂到船上。Viewer 在启动时只给母星挂真实地形；
    /// 其他天体没有高度场，碰撞退化成“平均半径球面”。
    /// </summary>
    public void AttachSurface(TerrainSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        _surface = surface;
        _surfaceBody = Body;
        RebuildContactPoints();
    }

    /// <summary>
    /// 把飞船直接放到地表上（静止、船体轴对齐当地地表法线）。
    ///
    /// 这是“放置”而不是“降落”：不检查速度、不扣推进剂，用于编辑器/调试
    /// 以及新游戏开局。真正的降落走 <see cref="SyncTo"/> 的碰撞检测。
    /// </summary>
    public void PlaceOnSurface(TerrainSurface surface, Double3 upDirection, double time)
    {
        ArgumentNullException.ThrowIfNull(surface);

        PlaceOnSurfaceCore(surface, upDirection, time);
    }

    /// <summary>
    /// 没有真实地形时，按天体平均半径的球面放置。
    /// 卫星/恒星只有渲染球体，没有高度场，用这个重载才不会拿母星地形去套。
    /// </summary>
    public void PlaceOnSurface(Double3 upDirection, double time)
    {
        _surface = null;
        _surfaceBody = null;
        PlaceOnSurfaceCore(null, upDirection, time);
    }

    private void PlaceOnSurfaceCore(TerrainSurface? surface, Double3 upDirection, double time)
    {
        Double3 up = upDirection.Normalized;
        if (up.LengthSquared < 0.5)
            throw new ArgumentException("放置方向不能是零向量。", nameof(upDirection));

        if (surface is not null)
            AttachSurface(surface);

        // 船体轴对齐**当地地表法线**，不是径向：坡地上径向会让船底一侧
        // 埋进山里，看起来像半个发动机插在土里。
        //
        // 姿态与 KSP 发射台一致：前部（+Y）朝上（地表法线）、右部（+X）朝当地东向、
        // 背（+Z = X×Y）朝当地南向。滚转参考传的是"体 +X 要对准的世界方向"（见 PointingAlong），
        // 所以传东向。这样自西向东发射时按 D（朝右偏航）就是把船头往东压。
        // 地形在体固连系里（随天体自转）：把世界方向换算到体固连方向再采样，
        // 采样得到的法线再转回世界。非地形天体（球面）本来就没有自转纹理细节，法线就是径向。
        Double3 surfaceNormal;
        double radiusHere;
        if (surface is not null)
        {
            Double3 bodyUp = Body.DirectionToBody(up, time);
            surfaceNormal = Body.DirectionToWorld(surface.NormalAt(bodyUp), time);
            radiusHere = surface.RadiusAt(bodyUp);
        }
        else
        {
            surfaceNormal = up;
            radiusHere = Body.Radius;
        }

        Attitude = AttitudeState.PointingAlong(surfaceNormal, LocalFrame.EastAt(up));

        // 船体原点在质心，底环在质心下方湿质心高度。
        // 初始留 5 cm 净空，让接触求解器自己压实，不靠“硬塞进地面”获得支撑。
        // 侧贴部件会让质心偏离中轴，所以用完整三维质心（姿态旋转后叠加）而不仅是高度。
        RebuildContactPoints();
        Double3 centerOfMassLocal = MassProperties.CenterOfMassLocal;
        _position = (up * (radiusHere + 0.05)) + Attitude.Orientation.Rotate(centerOfMassLocal);
        // 放在自转天体表面 = 随地面一起转：惯性速度是 Ω×r，相对地面速度为 0。
        // 姿态的惯性角速度也带随转分量（体固连系里相对角速度为 0）。
        _velocity = Body.SurfaceVelocityAt(_position);
        Attitude = new AttitudeState
        {
            Orientation = Attitude.Orientation,
            AngularVelocity = Attitude.Orientation.Conjugate.Rotate(Body.AngularVelocity),
        };
        _clock = time;
        _syncTime = time;

        _onSurface = true;
        _stateAuthoritative = false;
        _airborneSteps = 0;
        _surfaceAltitude = 0.05;
        _surfaceContactCount = 0;
        _localFlightMode = false;
        ResetThermal();
        ResetInterpolation(_position, _velocity);

        // 地面模式不接受机动节点：节点是轨道上的东西，落地后继续执行只会
        // 在起飞瞬间把船拽向一个过期方向。
        Node = null;
        BurnPhase = BurnPhase.Idle;
        _manualBurn = false;
        BurnTotalDeltaV = 0.0;
        BurnRemainingDeltaV = 0.0;
        BurnElapsedTime = 0.0;

        RebuildContactPoints();
    }

    /// <summary>
    /// 把已经贴地放置好的飞船沿当地法线抬高 <paramref name="height" /> 米（例如放到发射台台面上）。
    /// 只改位置与插值状态，不改变贴地标记、姿态和接触求解器的挂载；调用方随后重建接触求解器即可。
    /// </summary>
    public void RaiseOnSurface(Double3 upDirection, double height)
    {
        if (!_onSurface || height <= 0.0)
            return;
        Double3 up = upDirection.Normalized;
        _position += up * height;
        _surfaceAltitude = 0.05 + height;
        ResetInterpolation(_position, _velocity);
    }

    // ─────────────────────────────────────────────────────────
    // 姿态与手动控制
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 姿态状态（朝向 + 体坐标系角速度）。
    ///
    /// 写入时会置 <see cref="_attitudeDirty"/>：地面模式下姿态由接触求解器独占演化，
    /// 只有"外部改了姿态"的那一步才需要同步给求解器，其余步骤以求解器为准。
    /// </summary>
    public AttitudeState Attitude
    {
        get => _attitude;
        private set
        {
            _attitude = value;
            _attitudeDirty = true;
        }
    }

    private AttitudeState _attitude = AttitudeState.Identity;

    /// <summary>
    /// 本船所属的局部物理世界（<see cref="LocalPhysicsWorld" />）。不为 null 时地面/碰撞物理交给世界推进；
    /// 注意：单刚体数值模式（单元测试直接 new BepuContactWorld）里世界并不认识这艘船，
    /// 走旧的逐船兼容路径；多船模式由 <c>LocalPhysicsWorld.AddVessel</c> 把本船登记为成员。
    /// </summary>
    public LocalPhysicsWorld? ContactSolver { get; set; }

    /// <summary>本船是否已是某个多船物理世界的登记成员。</summary>
    public bool InPhysicsWorld => ContactSolver is { } world && world.Contains(this);

    /// <summary>手动控制输入。可以由键盘、手柄或自动驾驶写入。</summary>
    public ControlInput Control = ControlInput.Neutral;

    /// <summary>
    /// SAS 模式。默认 Manual —— 不接管输入。
    ///
    /// 写成属性而不是自动属性：切入 <see cref="SasMode.Hold"/> 的瞬间要把**进入时的完整姿态**
    /// 记成保持目标（不管是从 Manual 按 T，还是 V 循环到 Hold）。
    /// </summary>
    public SasMode Sas
    {
        get => _sas;
        set
        {
            if (value == SasMode.Hold && _sas != SasMode.Hold)
            {
                _holdOrientation = Attitude.Orientation;
                _holdDirection = Attitude.ThrustAxisWorld;
                _holdPiloted = false;
            }
            else if (value != SasMode.Hold)
            {
                _holdPiloted = false;
            }

            _sas = value;
        }
    }

    private SasMode _sas = SasMode.Manual;

    /// <summary>
    /// SAS 六个方向模式（Prograde/Normal/Radial 等）使用的速度参考系，默认
    /// <see cref="SasReferenceFrame.Orbit" />（相对天体中心惯性）。Viewer 让它跟随 HUD 的
    /// 速度口径（SURFACE/ORBIT/TARGET），SAS 指向才和屏幕上的速度读数/导航球标记是同一个参考系。
    /// <see cref="SasMode.TrackDirection" />（机动节点）与 Target/AntiTarget 始终用各自的世界方向，不受影响。
    /// </summary>
    public SasReferenceFrame SasFrame { get; set; } = SasReferenceFrame.Orbit;

    /// <summary>
    /// <see cref="SasReferenceFrame.Target" /> 参考系下六个方向模式使用的相对目标速度（惯性世界轴系矢量）。
    /// Vessel 自己不持有目标：由 Viewer 每帧按 HUD 的 TARGET 口径写入
    /// <c>（本船绝对世界速度 − 目标绝对世界速度）</c>。
    /// </summary>
    public Double3 SasTargetRelativeVelocity { get; set; }

    /// <summary>
    /// <see cref="SasMode.TrackDirection" /> 跟随的世界方向，以及 <see cref="SasMode.Target" /> /
    /// <see cref="SasMode.AntiTarget" /> 指向的目标方向（单位向量，Viewer 每帧写入）。
    /// </summary>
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
    private Quat _holdOrientation = Quat.Identity;

    /// <summary>
    /// Hold 模式里玩家正按着姿态键：此时按住键旋转不算"偏离目标"，
    /// 松手的那一步才把目标记到松手位置（KSP 的稳定性辅助手感）。
    /// </summary>
    private bool _holdPiloted;

    /// <summary>最近一次 SyncTo 传入的游戏时间。方向类 SAS 模式要按"此刻"的位置/速度重算目标。</summary>
    private double _syncTime;

    /// <summary>
    /// 把当前完整姿态记为保持目标（对应 KSP 的 SAS 稳定模式）。
    /// 按 T 开 SAS / 在数列里循环回 Hold 都走这里（属性 setter 也会捕获一次）。
    /// </summary>
    public void EngageHold()
    {
        _holdOrientation = Attitude.Orientation;
        _holdDirection = Attitude.ThrustAxisWorld;
        _holdPiloted = false;
        _sas = SasMode.Hold;
    }

    /// <summary>速度小于它时"顺行/逆行"没有意义，方向类 SAS 按保持处理（与导航球的静止判据一致）。</summary>
    private const double SasMinSpeed = 0.05;

    /// <summary>
    /// 按当前 SAS 模式解析这一刻要指向的世界方向（Prograde/Normal/Radial 六个轴的稳定模式）。
    /// 速度或角动量不足时退回当前船头指向，避免朝着随机方向猛转。
    ///
    /// 径向是**轨道径向**（`OrbitBasis.Radial = Prograde × Normal`，与导航球标记同一定义），
    /// 不是地面上下（位置径向）：圆轨道两者重合，椭圆轨道上轨道径向垂直于速度，
    /// 而位置径向与速度有夹角；地面上下本身已经由导航球蓝/橙半球显示，不再重复做标记。
    /// </summary>
    private Double3 ResolveSasTargetDirection()
    {
        if (Sas is SasMode.Target or SasMode.AntiTarget)
        {
            // 目标方向由 Viewer 每帧写入（从本船指向目标）；没有目标/目标重合时退回当前船头。
            if (SasTargetDirection.LengthSquared < 1e-12)
                return Attitude.ThrustAxisWorld;
            Double3 aim = SasTargetDirection.Normalized;
            return Sas == SasMode.Target ? aim : -aim;
        }

        switch (Sas)
        {
            case SasMode.TrackDirection:
                return SasTargetDirection;
            case SasMode.Prograde:
            case SasMode.Retrograde:
            case SasMode.Normal:
            case SasMode.AntiNormal:
            case SasMode.RadialOut:
            case SasMode.RadialIn:
                break;
            default:
                return _holdDirection;
        }

        OrbitState now = StateAt(_syncTime);
        Double3 fallback = Attitude.ThrustAxisWorld;

        // 六个方向模式的速度矢量跟随 SAS 参考系：ORBIT = 相对天体中心惯性速度；
        // SURFACE = 相对自转表面（v − Ω×r，与 HUD SURFACE 读数、导航球标记同一口径）；
        // TARGET = 相对目标的绝对速度差（Viewer 写入 SasTargetRelativeVelocity，与 HUD TARGET 同一口径）。
        // 法向 / 轨道径向都从这一个速度推出，避免出现"顺行用目标速度、法向用轨道速度"的混搭。
        Double3 referenceVelocity = SasFrame switch
        {
            SasReferenceFrame.Surface => now.Velocity - Body.SurfaceVelocityAt(now.Position),
            SasReferenceFrame.Target => SasTargetRelativeVelocity,
            _ => now.Velocity,
        };

        double speed = referenceVelocity.Length;
        if (speed <= SasMinSpeed)
            return fallback;

        Double3 prograde = referenceVelocity / speed;
        if (Sas is SasMode.Prograde or SasMode.Retrograde)
            return Sas == SasMode.Prograde ? prograde : -prograde;

        Double3 positionUp = now.Position.LengthSquared > 1e-12
            ? now.Position.Normalized
            : Double3.UnitY;
        Double3 orbitNormal = Double3.Cross(positionUp, prograde);
        double sinInclination = orbitNormal.Length;

        // 纯径向运动（垂直起飞/下落）时 r×v≈0，轨道平面没有定义，法向与轨道径向都没有意义。
        if (sinInclination < 1e-4)
            return fallback;

        Double3 normal = orbitNormal / sinInclination;
        if (Sas is SasMode.Normal or SasMode.AntiNormal)
            return Sas == SasMode.Normal ? normal : -normal;

        // 轨道径向 = Prograde × Normal（向外；圆轨道上与位置径向重合）。
        Double3 orbitalRadial = Double3.Cross(prograde, normal);
        return Sas == SasMode.RadialOut ? orbitalRadial : -orbitalRadial;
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

        // 物理模式（挂着接触求解器等）：姿态由求解器与接触一起解算，
        // 这里只负责把输入变成力矩注入刚体。
        //
        // 判据是"有没有求解器"而不是"是否贴地"：撞地弹起的瞬间 _onSurface 会变 false，
        // 若此时就停止注入力矩，空中的船会完全失去姿控与接触力矩，姿态冻住。
        // 船-船碰撞域里的船同理：位置/姿态由 VesselCollisionWorld 的刚体演化，
        // 这里只产出控制力矩（由碰撞求解器每 tick 施加角冲量）。
        if (ContactSolver is not null || CollisionPhysicsActive)
            return IntegrateAttitude(dt);

        // 没有求解器但贴着地：姿态由自研的接触力矩支配（见 StepSurfacePhysics），
        // 这里再积分一次会让 RCS 绕过地面把船"凭空"拧转，等于拧进地里。
        if (_onSurface) return 0.0;

        // 点火期间姿态由物理步内部推进（见 StepPhysics），这里直接退出。
        //
        // 为什么必须分开：推力方向由姿态决定，姿态就**属于**轨迹。
        // 如果姿态按真实帧时间积分、轨迹按游戏时间积分，同一发节点在
        // warp 1x 和 warp 100x 下会烧出不同的轨道 —— 时间是加速的，
        // 物理却不能跟着变，这违反"物理要诚实"。
        // 所以点火期间两者共用一个时钟（PhysicsStep），外面再推一次就是双倍。
        if (IsBurning) return 0.0;

        // 自由飞行：把气动力矩（含压心稳定项与气动阻尼）和姿控力矩一起积分。
        EvaluateAerodynamics(dt, out _, out Double3 aeroTorqueBody);
        return IntegrateAttitude(dt, aeroTorqueBody);
    }

    private double IntegrateAttitude(double dt, Double3 aeroTorqueBody = default)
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
        bool pilotInput = !Control.IsNeutral;

        // 稳定模式（Hold）：按住方向键时玩家在操纵旋转，不跟 SAS 抢；
        // **松手的那一刻**把保持目标记到"松手时的姿态"，之后 PD 把它刹住并锁在那里。
        // 旧行为是松手后飞回进入 SAS 时的旧方向——那样按着键在稳定模式里只能"探头"再弹回去。
        if (Sas == SasMode.Hold)
        {
            if (pilotInput)
            {
                _holdOrientation = Attitude.Orientation;
                _holdDirection = Attitude.ThrustAxisWorld;
                _holdPiloted = true;
            }
            else if (_holdPiloted)
            {
                _holdOrientation = Attitude.Orientation;
                _holdDirection = Attitude.ThrustAxisWorld;
                _holdPiloted = false;
            }
        }
        else
        {
            _holdPiloted = false;
        }

        // 姿态控制器需要的执行器能力：RCS 开着时用 RCS 力矩作为"保证能刹住"的减速度
        // （轮子动量预算很小，大机动中途会饱和）；RCS 关着时用轮子的一半力矩 + 一半动量上限。
        AttitudeAuthority authority = AttitudeAuthority.From(
            wheelAvailable,
            rcsAvailable,
            wheelMax,
            wheelCapacity,
            inertia,
            Control.RcsEnabled);

        // SAS 辅助不该抢走玩家的手动操纵：手动模式与任何有输入的时刻都走手动。
        // 方向模式（Prograde 等）松手后会继续跟踪该方向；Hold 松手停在松手处（见上）。
        if (Sas == SasMode.Manual || pilotInput)
        {
            demand = AttitudeController.ManualTorque(Control, wheelAvailable + rcsAvailable);
        }
        else if (Sas == SasMode.Hold)
        {
            // 稳定模式锁完整姿态（含滚转）：松开后角速度刹到零、停在松手处。
            demand = AttitudeController.TorqueToHoldOrientation(Attitude, inertia, _holdOrientation, authority);
        }
        else
        {
            // TrackDirection / Prograde / Retrograde / Normal / AntiNormal / RadialOut / RadialIn：
            // 目标每步重算，因此会跟着轨道/速度方向变化。
            demand = AttitudeController.TorqueToAlign(
                Attitude, inertia, ResolveSasTargetDirection(), authority);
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

        // 反作用轮动作时极少量耗电：按力矩占比 × 模块满功率功耗 × 极小换算系数扣 EC
        // （满力矩 400 W ≈ 0.04 EC/s；只在轮子真的出力时扣，不动就不耗）。
        DrainReactionWheelElectricCharge(wheelTorque, dt);

        // ── RCS：补足轮子给不出的部分 ──
        Double3 rcsTorque = AttitudeController.ClampPerAxis(demand - wheelTorque, rcsAvailable);

        if (rcsTorque.LengthSquared > 1e-12 && Assembly is { RcsMassFlow: > 0.0 } withRcs)
        {
            double load = rcsTorque.Length / (withRcs.RcsTorque * Math.Sqrt(3.0));
            double propellantUsed = withRcs.RcsMassFlow * Math.Clamp(load, 0.0, 1.0) * dt;
            ConsumePropellant(propellantUsed);
            RefreshMassDependentState();
        }

        // ── 发动机推力与矢量 ──
        // 每台发动机的推力作用在自己的安装点：r × F 产生绕**湿质心**的力矩。
        // 这同时覆盖两种情况：侧挂助推器推力线不穿过质心（静推力力矩），
        // 以及万向节偏转改变推力方向（控制力矩）。无装配体的旧测试船退化为单台中心发动机。
        double throttle = ActiveThrottle;
        Double3 residual = demand - wheelTorque - rcsTorque;
        Double3 engineTorque = Double3.Zero;

        if (gimbalRange > 0.0)
        {
            // 多台带矢量发动机共用同一偏转指令；有效力臂按当前推力加权（轴向，相对湿质心）。
            double armTorque = 0.0;
            if (Assembly is { } withEngines)
            {
                Double3 com = MassProperties.CenterOfMassLocal;
                foreach (EngineMount engine in withEngines.Engines)
                {
                    if (!engine.HasGimbal) continue;
                    if (Staging is not null && !Staging.IsEngineActive(engine.PartIndex)) continue;
                    if (!IsEngineFed(engine.PartIndex)) continue;
                    armTorque += engine.Thrust * (com.Y - engine.Position.Y);
                }

                armTorque *= throttle;
            }

            GimbalState gimbal = Gimbal;
            double gimbalResponse = Assembly?.GimbalResponse ?? 12.0;
            double gimbalSlew = Assembly?.GimbalSlewRate ?? 1.0;
            if (IsBurning && throttle > 0.0 && Math.Abs(armTorque) > 1e-6)
            {
                var targetDeflection = new Double3(
                    residual.Z / armTorque,
                    0.0,
                    -residual.X / armTorque);
                gimbal.Step(targetDeflection, gimbalRange, gimbalResponse, gimbalSlew, dt);
            }
            else
            {
                gimbal.Step(Double3.Zero, gimbalRange, gimbalResponse, gimbalSlew, dt);
            }

            Gimbal = gimbal;
        }

        if (throttle > 0.0)
            AccumulateEngineThrust(throttle, out _, out engineTorque);

        Double3 totalTorque = wheelTorque + rcsTorque + engineTorque + aeroTorqueBody;
        LastAttitudeTorque = totalTorque.Length;

        // 有求解器时不在这里积分姿态：力矩交给刚体的角冲量，和接触一起解算。
        // 两边都积分一次 = 姿态被拧两遍，转速会翻倍。
        //
        // 条件同样用"有没有求解器"：弹起后在空中的那一段仍属于物理模式，
        // 力矩必须继续注入，否则空中姿态完全不受控。
        // 船-船碰撞域也一样：刚体由 VesselCollisionWorld 推进，这里只保存控制力矩。
        if (ContactSolver is not null || CollisionPhysicsActive)
        {
            _solverControlTorque = totalTorque;
            return LastAttitudeTorque;
        }

        AttitudeState attitude = Attitude;
        attitude.Integrate(totalTorque, inertia, dt);
        Attitude = attitude;

        return LastAttitudeTorque;
    }

    // ─────────────────────────────────────────────────────────
    // 状态查询
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 某时刻相对当前天体的状态。
    /// 点火期间只能取"当前"（物理积分没有解析解），所以返回最近一步的结果。
    /// </summary>
    public OrbitState StateAt(double time)
    {
        if (IsBurning || _onSurface || _stateAuthoritative || ContactSolver is not null || _localFlightMode)
        {
            var current = new OrbitState(_position, _velocity);

            // 物理状态在固定 tick 边界 _clock；展示时刻 target 落在 [_clock, _clock + FixedDt)。
            // 用当前速度外推到 target（最多一个 tick），不再取晚一个 tick 的插值：
            // 行星自转时（Tulth 赤道 ~212 m/s）晚一个 tick 的位置会整体落后地表 Ω×r·dt
            // （约 1.8 m 的水平错位），火箭看起来不在自己的落脚点/接触阴影上，并随帧相位放大成横向晃动。
            // 外推的弧长误差是 O((ω·dt)²·R) ≈ 1e-6 m。旧写法（alpha = remainder/dt 在 prev→current 间插值）
            // 展示时刻恒为 target - FixedDt，正是这个固定错位的来源。
            double lead = Math.Clamp(time - _clock, 0.0, PhysicsStep);
            if (lead <= 1e-9) return current;

            return new OrbitState(
                current.Position + current.Velocity * lead,
                current.Velocity);
        }

        return Orbit.StateAt(time);
    }

    /// <summary>
    /// 渲染用：把姿态从物理 tick 边界外推到展示时刻（与 <see cref="StateAt"/> 同一口径，
    /// 最多一个固定 tick）。体坐标角速度 ω 作用在右侧：Q(t) = Q(clock) ⊗ exp(ω·lead)。
    /// </summary>
    public AttitudeState PresentationAttitudeAt(double time)
    {
        AttitudeState attitude = Attitude;
        if (!_hasPreviousState || !(IsBurning || _onSurface || _stateAuthoritative || ContactSolver is not null || _localFlightMode))
            return attitude;

        double lead = Math.Clamp(time - _clock, 0.0, PhysicsStep);
        if (lead <= 1e-9) return attitude;

        Quat delta = Quat.FromRotationVector(attitude.AngularVelocity * lead);
        return new AttitudeState
        {
            Orientation = (attitude.Orientation * delta).Normalized,
            AngularVelocity = attitude.AngularVelocity,
        };
    }

    /// <summary>相对当前天体的位置。</summary>
    public Double3 PositionAt(double time) => StateAt(time).Position;

    /// <summary>相对当前天体的速度。</summary>
    public Double3 VelocityAt(double time) => StateAt(time).Velocity;

    /// <summary>
    /// 相对地面的速度（惯性系轴下表示）：<c>v − Ω×r</c>，Ω 为当前天体自转角速度（绕 +Y）。
    /// 不自转天体上等于 <see cref="VelocityAt" />；贴地静止时为零。
    /// </summary>
    public Double3 GroundVelocityAt(double time)
    {
        OrbitState state = StateAt(time);
        return state.Velocity - Body.SurfaceVelocityAt(state.Position);
    }

    /// <summary>相对根天体（恒星）的绝对位置。</summary>
    public Double3 WorldPositionAt(double time) => Body.AbsolutePositionAt(time) + PositionAt(time);

    /// <summary>相对根天体的绝对速度。</summary>
    public Double3 WorldVelocityAt(double time) => Body.AbsoluteVelocityAt(time) + VelocityAt(time);

    /// <summary>点火期间物理状态的时刻。测试用。</summary>
    public double PhysicsClock => _clock;

    // ─────────────────────────────────────────────────────────
    // 接触求解器桥接（internal：只给 BepuContactWorld 用）
    // ─────────────────────────────────────────────────────────

    internal Double3 SolverPosition => _position;

    internal Double3 SolverVelocity => _velocity;

    internal AttitudeState SolverAttitude => Attitude;

    /// <summary>
    /// 直接把船摆到某个空中状态（位置 + 姿态 + 角速度 + 线速度），用于测试
    /// "倾斜／翻滚落地"这类只能靠人为构造初值才复现的场景。不进地面模式、不改轨道。
    /// </summary>
    public void SetStateForTest(Double3 position, Double3 velocity, Quat orientation, Double3? angularVelocity = null)
    {
        _position = position;
        _velocity = velocity;
        Attitude = new AttitudeState
        {
            Orientation = orientation.Normalized,
            AngularVelocity = angularVelocity ?? Double3.Zero,
        };
        _onSurface = false;
        _inWater = false;
        _localFlightMode = false;
        _stateAuthoritative = true;
        ResetThermal();
    }

    /// <summary>
    /// 测试/调试用：把船直接放到某天体的一条新轨道上（同一坐标系，不消耗推进剂）。
    /// 用于"两艘船接近/碰撞"这类需要先摆好相对位置的场景。
    /// </summary>
    public void SetOrbitStateForTest(CelestialBody body, double time, Double3 position, Double3 velocity)
    {
        ArgumentNullException.ThrowIfNull(body);

        Body = body;
        Orbit = Orbit.FromStateVectors(position, velocity, body.GravitationalParameter, time);
        _position = position;
        _velocity = velocity;
        _clock = time;
        _stateAuthoritative = false;
        _localFlightMode = false;
        _onSurface = false;
        _inWater = false;
        _airborneSteps = 0;
        _hasPreviousState = false;
        _surface = null;
        _surfaceBody = null;
        Node = null;
        _activeBurn = default;
        _manualBurn = false;
        BurnPhase = BurnPhase.Idle;
        ResetThermal();
    }

    /// <summary>
    /// 把船摆到给定惯性状态（相对当前天体）：<paramref name="centerOfMassPosition" /> 是湿质心位置，
    /// 姿态 / 体坐标角速度 / 线速度一并设置，并按状态拟合解析轨道（无法拟合时退化为物理状态权威）。
    /// 分离环把一艘船拆成两半时，新航天器用它继承分离瞬间的位置、速度与姿态。
    /// </summary>
    public void SetFlightState(
        double time,
        Double3 centerOfMassPosition,
        Double3 velocity,
        Quat orientation,
        Double3 angularVelocityBody)
    {
        _position = centerOfMassPosition;
        _velocity = velocity;
        _clock = time;
        _syncTime = time;
        Attitude = new AttitudeState
        {
            Orientation = orientation.Normalized,
            AngularVelocity = angularVelocityBody,
        };
        _onSurface = false;
        _localFlightMode = false;
        CollisionPhysicsActive = false;
        _airborneSteps = 0;
        _hasPreviousState = false;
        Node = null;
        _activeBurn = default;
        _manualBurn = false;
        BurnPhase = BurnPhase.Idle;
        BurnTotalDeltaV = 0.0;
        BurnRemainingDeltaV = 0.0;
        BurnElapsedTime = 0.0;
        ResetThermal();
        ProbeSurface(_position, Attitude, out double clearance, out int contacts);
        _surfaceAltitude = clearance;
        _surfaceContactCount = contacts;
        _stateAuthoritative = true;
        RefitOrbit();
    }

    /// <summary>
    /// 是否由船-船碰撞世界（<see cref="TSP.Core.Physics.VesselCollisionWorld" />）托管物理状态。
    /// 为 true 时 <see cref="SyncTo" /> 直接返回，位置/速度/姿态由碰撞世界的逐零件刚体求解器每 tick 写回；
    /// 离开碰撞域时 <see cref="ExitCollisionPhysics" /> 按当前状态重新拟合解析轨道。
    /// </summary>
    public bool CollisionPhysicsActive { get; private set; }

    /// <summary>进入碰撞物理域（只应由 VesselCollisionWorld 在捕获本船时调用）。</summary>
    public void EnterCollisionPhysics()
    {
        CollisionPhysicsActive = true;
        _localFlightMode = false;
        _onSurface = false;
        _inWater = false;
        _stateAuthoritative = true;
        _hasPreviousState = false;
    }

    /// <summary>碰撞求解器每一步写回刚体状态（位置/速度相对当前天体中心，姿态四元数、体坐标角速度）。</summary>
    public void SetCollisionPhysicsState(
        double time,
        Double3 position,
        Double3 velocity,
        Quat orientation,
        Double3 angularVelocityBody)
    {
        _position = position;
        _velocity = velocity;
        _clock = time;
        Attitude = new AttitudeState
        {
            Orientation = orientation.Normalized,
            AngularVelocity = angularVelocityBody,
        };
        _stateAuthoritative = true;
        _syncTime = time;
    }

    /// <summary>离开碰撞物理域：以当前物理状态重新拟合解析轨道，之后交回常规 SyncTo。</summary>
    public void ExitCollisionPhysics(double time)
    {
        if (!CollisionPhysicsActive)
            return;

        OrbitState state = StateAt(time);
        _position = state.Position;
        _velocity = state.Velocity;
        _clock = time;
        _stateAuthoritative = false;
        CollisionPhysicsActive = false;
        _hasPreviousState = false;
        _localFlightMode = false;
        _onSurface = false;
        _inWater = false;
        RefitOrbit();
    }

    /// <summary>
    /// 调度器在把本船物化进 <see cref="LocalPhysicsWorld" /> 之前调用：把权威状态对齐到 <paramref name="time" />，
    /// 清掉"局部气动域/水面"标记（接触/浮力此后由世界每 tick 解算）。
    /// </summary>
    internal void EnterPhysicsWorld(double time)
    {
        OrbitState state = StateAt(time);
        _position = state.Position;
        _velocity = state.Velocity;
        _clock = time;
        _syncTime = time;
        _localFlightMode = false;
        _inWater = false;
        _stateAuthoritative = true;
        _hasPreviousState = false;
        ResetInterpolation(_position, _velocity);
    }

    /// <summary>离开物理世界、交回解析轨道（<see cref="RefitOrbit" /> 失败时保持物理状态权威）。</summary>
    internal void ExitPhysicsWorldToOrbit(double time)
    {
        OrbitState state = StateAt(time);
        _position = state.Position;
        _velocity = state.Velocity;
        _clock = time;
        _syncTime = time;
        _onSurface = false;
        _inWater = false;
        _localFlightMode = false;
        _stateAuthoritative = true;
        _hasPreviousState = false;
        RefitOrbit();
    }

    /// <summary>
    /// 冻结在当前位置（气泡外的静止落地物体）：不建刚体、零成本；保留位置/速度，标成贴地，
    /// StateAt 之后只返回这个冻结位姿，直到被附近的物理世界重新物化。
    /// </summary>
    internal void FreezeAtCurrentState(double time)
    {
        OrbitState state = StateAt(time);
        _position = state.Position;
        _velocity = state.Velocity;
        _clock = time;
        _syncTime = time;
        _onSurface = true;
        _inWater = false;
        _localFlightMode = false;
        _stateAuthoritative = true;
        _hasPreviousState = false;
        ResetInterpolation(_position, _velocity);
    }

    /// <summary>测试用：把船重新标成"在地面上"，不改变位置与姿态。</summary>
    public void ReenterSurfaceForTest()
    {
        _onSurface = true;
        _airborneSteps = 0;
    }

    internal double SolverMass => TotalMass;

    /// <summary>最近一次 <see cref="PrepareWorldStep" /> 是否出现了足以唤醒睡眠刚体的外部作用（推力/气动/浮力/姿控）。</summary>
    internal bool WorldStepNeedsWake { get; private set; }

    internal InertiaTensor SolverInertia => Inertia;

    /// <summary>最低接触点相对质心的纵向偏移（负值）。给求解器选碰撞盒高度用。</summary>
    /// <summary>本步控制力矩（体坐标，N·m），供求解器施加角冲量。</summary>
    internal Double3 SolverControlTorque => _solverControlTorque;

    /// <summary>
    /// 船-船碰撞求解器（<see cref="TSP.Core.Physics.VesselCollisionWorld" />）每 tick 调用：
    /// 启动手动点火、消耗推进剂并刷新质量/惯量、按当前输入算出姿控力矩与推力。
    /// 位置/速度/姿态由碰撞域的刚体推进；这里只做与地面求解器同口径的簿记与力计算，
    /// 不自行积分（否则又会和刚体求解器各积一次）。
    /// 返回：世界坐标推力（N）与世界坐标控制力矩（N·m），调用方以冲量形式施加到刚体。
    /// </summary>
    internal void StepCollisionPhysics(double dt, out Double3 thrustWorld, out Double3 torqueWorld)
    {
        thrustWorld = Double3.Zero;
        torqueWorld = Double3.Zero;
        if (dt <= 0.0 || !double.IsFinite(dt))
        {
            _solverControlTorque = Double3.Zero;
            return;
        }

        // 碰撞域里也必须能压油门点火（原先 SyncTo 在域内直接返回，手动点火整段被跳过，
        // 表现为两船靠近后怎么按油门都没反应）。
        if (!IsBurning)
            TryBeginManualThrust(_clock);

        if (IsBurning)
        {
            double throttle = _manualBurn ? Math.Clamp(Control.Throttle, 0.0, 1.0) : 1.0;

            if (Thrust <= 0.0 || PropellantMass <= 1e-12 || throttle <= 1e-9)
            {
                FinishBurn();
            }
            else
            {
                // 推力按扣推进剂之前的状态取（与地面求解器同一顺序）。
                thrustWorld = SolverThrustForce;

                double massBefore = TotalMass;
                double burned = MassFlowRate * throttle * dt;
                double dvThisTick = ExhaustVelocity * Math.Log(massBefore / Math.Max(massBefore - burned, 1e-9));

                if (!_manualBurn)
                {
                    if (BurnRemainingDeltaV <= 1e-9)
                    {
                        FinishBurn();
                    }
                    else if (BurnRemainingDeltaV < dvThisTick)
                    {
                        burned = massBefore * (1.0 - Math.Exp(-BurnRemainingDeltaV / ExhaustVelocity));
                        dvThisTick = BurnRemainingDeltaV;
                    }
                }

                ConsumeEnginePropellant(burned);
                BurnRemainingDeltaV = Math.Max(0.0, BurnRemainingDeltaV - dvThisTick);
                BurnElapsedTime += dt;

                if (BurnRemainingDeltaV <= 1e-9 || PropellantMass <= 0.0)
                    FinishBurn();
            }
        }

        RefreshMassDependentState();

        // 姿控力矩：SAS / 手动 / 反作用轮（含点火时发动机安装点偏心产生的力矩）。
        // StepAttitude 在 CollisionPhysicsActive 下不自行积分，只把合力矩存进 _solverControlTorque。
        if (AttitudePhysicsEnabled)
            StepAttitude(dt);
        else
            _solverControlTorque = Double3.Zero;

        torqueWorld = Attitude.ToWorld(_solverControlTorque);
    }

    /// <summary>
    /// 调试/测试用：给已落地的飞船一个**相对地面**的速度（随天体自转的 Ω×r 会自动叠加上）。
    /// 用来复现"贴地滑行/横向加速"这类场景——正常玩法里速度由接触解算产生，不需要手动设。
    /// </summary>
    public void SetSurfaceVelocity(Double3 velocity) =>
        _velocity = Body.SurfaceVelocityAt(_position) + velocity;

    /// <summary>调试用：最近一次交给求解器的推力大小（N）。</summary>
    public double LastSolverThrust { get; private set; }

    /// <summary>船-船碰撞求解器每 tick 记录实际施加的推力大小（诊断/HUD 用）。</summary>
    internal void RecordSolverThrust(double magnitude) => LastSolverThrust = magnitude;

    public double LowestContactOffset
    {
        get
        {
            double lowest = 0.0;

            foreach (Double3 point in _contactPoints)
                lowest = Math.Min(lowest, point.Y);

            return lowest;
        }
    }

    /// <summary>最高接触点相对质心的纵向偏移（正值）。</summary>
    public double HighestContactOffset
    {
        get
        {
            double highest = 0.0;

            foreach (Double3 point in _contactPoints)
                highest = Math.Max(highest, point.Y);

            return highest;
        }
    }

    /// <summary>本步实际作用在发动机上的油门比例（0 = 没点火）。</summary>
    private double ActiveThrottle => AerodynamicThrottleFraction;

    /// <summary>
    /// 把所有发动机的推力按各自的安装点累加成船体系合力与绕湿质心的合力矩。
    /// 带矢量喷管的发动机跟随 <see cref="Gimbal" /> 偏转，固定发动机始终沿 +Y。
    /// 没有装配体（旧构造测试船）时退化为单台位于质心的发动机、无力矩。
    /// </summary>
    private void AccumulateEngineThrust(double throttle, out Double3 bodyForce, out Double3 bodyTorque)
    {
        bodyForce = Double3.Zero;
        bodyTorque = Double3.Zero;

        if (!IsBurning || throttle <= 0.0 || Thrust <= 0.0)
            return;

        VesselAssembly? assembly = Assembly;
        if (assembly is null || assembly.Engines.Count == 0)
        {
            bodyForce = Gimbal.ThrustDirection * (Thrust * throttle);
            return;
        }

        Double3 centerOfMass = MassProperties.CenterOfMassLocal;
        Double3 gimbalDirection = Gimbal.ThrustDirection;

        foreach (EngineMount engine in assembly.Engines)
        {
            // 分级门控 + 资源段门控：还没激活或所在段没推进剂的发动机不产生推力/力矩。
            if (Staging is not null && !Staging.IsEngineActive(engine.PartIndex))
                continue;
            if (!IsEngineFed(engine.PartIndex))
                continue;

            // 固定发动机沿自己的安装轴推（倾斜安装时不再硬编码船体 +Y）。
            Double3 direction = engine.HasGimbal ? gimbalDirection : engine.ThrustAxis;
            Double3 force = direction * (engine.Thrust * throttle);
            Double3 arm = engine.Position - centerOfMass;
            bodyForce += force;
            bodyTorque += Double3.Cross(arm, force);
        }
    }

    /// <summary>
    /// 当前推力合力的世界方向（单位向量）。多发动机且偏转不同时按矢量合成，
    /// 取代旧的"单一船体轴"方向；单台发动机时与 <see cref="ThrustDirection" /> 一致。
    /// </summary>
    private Double3 ThrustForceDirectionWorld(double throttle)
    {
        if (!IsBurning || throttle <= 0.0 || Thrust <= 0.0)
            return ThrustDirection();

        AccumulateEngineThrust(throttle, out Double3 bodyForce, out _);
        double lengthSquared = bodyForce.LengthSquared;
        if (lengthSquared < 1e-18)
            return ThrustDirection();

        return Attitude.ToWorld(bodyForce * (1.0 / Math.Sqrt(lengthSquared)));
    }

    /// <summary>当前推力向量（世界坐标，N）。没在点火就是零。</summary>
    internal Double3 SolverThrustForce
    {
        get
        {
            if (!IsBurning || Thrust <= 0.0) return Double3.Zero;

            double throttle = _manualBurn ? Math.Clamp(Control.Throttle, 0.0, 1.0) : 1.0;
            if (throttle <= 0.0) return Double3.Zero;

            // 旧的无姿态节点模式：推力直接沿节点方向，不走发动机安装几何。
            if (!_manualBurn && !AttitudePhysicsEnabled)
                return ThrustDirection() * (Thrust * throttle);

            AccumulateEngineThrust(throttle, out Double3 bodyForce, out _);
            return Attitude.ToWorld(bodyForce);
        }
    }

    /// <summary>求解器推进一步后回写状态，并重新探测净空与接触点。</summary>
    internal void ApplySolverState(Double3 position, Double3 velocity, AttitudeState attitude)
    {
        _position = position;
        _velocity = velocity;

        // 这个姿态**来自求解器**，不是外部改动，不能标脏：
        // 否则下一步会把同一个值再写回求解器，等于把刚算出的姿态覆盖成上一帧的。
        _attitude = attitude;

        ProbeSurface(position, attitude, out double clearance, out int contacts);

        _surfaceAltitude = clearance;
        _surfaceContactCount = contacts;

        // ── 起飞脱离 ──
        // 判据：连续 6 步无接触 + 净空 > 0.4 m + 径向速度 > 0.4 m/s。
        // 接触判据给一个 20 cm 的容差（Bepu 接触允许几厘米压缩）。
        if (clearance <= 0.20)
        {
            // 贴着/压着地面：落地标记保持（多船世界里从空中被预测接管进来的船落地后也从这里置真）。
            _onSurface = true;
            _airborneSteps = 0;
        }
        else
        {
            _airborneSteps++;

            double radialSpeed = Double3.Dot(velocity, position.Normalized);

            if (_airborneSteps >= 6 && clearance > 0.40 && radialSpeed > 0.40)
            {
                _onSurface = false;
                _airborneSteps = 0;

                // 先标记"物理状态权威"，再拟合；拟合成功会把它翻回 false。
                _stateAuthoritative = true;
                RefitOrbit();
            }
        }
    }

    /// <summary>
    /// 多船世界每 tick 调用：若外部（放置/瞬移/测试）改过姿态，取出要同步给刚体的体固连系姿态与
    /// 相对角速度（船体系）。返回 true 表示刚体应覆盖姿态/角速度。
    /// </summary>
    internal bool TryConsumeAttitudeSync(out Quat orientationBody, out Double3 angularVelocityLocalBody)
    {
        if (!_attitudeDirty)
        {
            orientationBody = Quat.Identity;
            angularVelocityLocalBody = Double3.Zero;
            return false;
        }

        _attitudeDirty = false;
        orientationBody = Body.WorldOrientationToBody(Attitude.Orientation, _clock);
        angularVelocityLocalBody = Attitude.AngularVelocity - Attitude.ToBody(Body.AngularVelocity);
        return true;
    }

    /// <summary>
    /// 多船世界每 tick 的前半段：推进剂结算、姿控力矩、气动、热、浮力，并把它们与逐 body 的
    /// 引力/科里奥利/离心一起合成体固连系下的净力与净力矩（交给刚体做冲量）。
    /// 输出单位必须是**力 (N)** / 力矩 (N·m)：世界用 ApplyImpulse(force·dt)，引力的加速度项要先乘质量。
    /// 与旧单船 Bepu 分支（<see cref="StepSurfacePhysics" />）是同一套公式，只是状态从世界传入。
    /// </summary>
    internal void PrepareWorldStep(double dt, in BodyFrameKinematics kin, out Double3 forceBody, out Double3 torqueBody)
    {
        forceBody = Double3.Zero;
        torqueBody = Double3.Zero;
        double clockAtStart = _clock;
        Double3 spinOmega = Body.AngularVelocity;

        if (!IsBurning)
            TryBeginManualThrust(clockAtStart);

        Double3 solverThrust = SolverThrustForce;
        LastSolverThrust = solverThrust.Length;

        if (IsBurning && Thrust > 0.0 && PropellantMass > 1e-12)
        {
            double throttle = _manualBurn ? Math.Clamp(Control.Throttle, 0.0, 1.0) : 1.0;
            if (throttle > 1e-9)
            {
                double massBefore = TotalMass;
                double burned = Math.Min(MassFlowRate * throttle * dt, PropellantMass);
                double massAfterStep = Math.Max(massBefore - burned, 1e-9);
                double dvThisTick = ExhaustVelocity * Math.Log(massBefore / massAfterStep);

                if (!_manualBurn && BurnRemainingDeltaV < dvThisTick)
                {
                    burned = massBefore * (1.0 - Math.Exp(-Math.Max(BurnRemainingDeltaV, 0.0) / ExhaustVelocity));
                    dvThisTick = Math.Max(BurnRemainingDeltaV, 0.0);
                }

                ConsumeEnginePropellant(burned);
                BurnRemainingDeltaV = Math.Max(0.0, BurnRemainingDeltaV - dvThisTick);
                BurnElapsedTime += dt;

                if (BurnRemainingDeltaV <= 1e-9 || PropellantMass <= 0.0)
                    FinishBurn();
            }
        }

        RefreshMassDependentState();

        if (AttitudePhysicsEnabled)
            IntegrateAttitude(dt);
        else
            _solverControlTorque = Double3.Zero;

        EvaluateAerodynamics(dt, out Double3 solverAeroForce, out Double3 solverAeroTorque);
        AdvanceThermal(dt);
        EvaluateBuoyancy(_position, _velocity, Attitude, _clock, out Double3 buoyancyForce, out Double3 buoyancyTorque);

        Double3 totalForceWorld = solverThrust + solverAeroForce + buoyancyForce;
        Double3 totalTorqueWorld = Attitude.ToWorld(_solverControlTorque + solverAeroTorque) + buoyancyTorque;

        // 逐 body 位置的等效重力（体固连旋转系）：引力 + 科里奥利 + 离心。
        Double3 positionBody = kin.PositionBody;
        double r2 = positionBody.LengthSquared;
        Double3 gravityBody = r2 > 1e-6
            ? positionBody * (-Body.GravitationalParameter / (r2 * Math.Sqrt(r2)))
            : Double3.Zero;
        Double3 velocityRel = kin.VelocityBody;
        Double3 coriolis = Double3.Cross(spinOmega, velocityRel) * -2.0;
        Double3 centrifugal = Double3.Cross(spinOmega, Double3.Cross(spinOmega, positionBody)) * -1.0;

        // 引力/科里奥利/离心算出来的是**加速度**（m/s²），而求解器的 ApplyImpulse 要的是冲量（N·s）：
        // 必须先乘质量换成力再与推力/气动/浮力（本来就是 N）相加。漏乘会把气泡里的等效重力压到 1/m
        // （3.5 t 火箭只剩 g/3580），自由下坠时与气动阻力平衡出的沉降速度只有零点几 m/s，
        // 看起来就是"空气像糖浆一样粘"（2027-01-02 修）。
        double bodyMass = Math.Max(TotalMass, 1e-9);
        forceBody = ((gravityBody + coriolis + centrifugal) * bodyMass)
                    + Body.WorldToBody(totalForceWorld, clockAtStart);
        torqueBody = Body.WorldToBody(totalTorqueWorld, clockAtStart);

        // 供 LocalPhysicsWorld 判断是否要唤醒已睡眠的刚体：重力恒有、不能算唤醒条件；
        // 只有推力/气动/浮力/姿控力矩这些外部作用显著超过噪声（> 1e-3 m/s² 等效力）才算。
        double wakeForceThreshold = bodyMass * 1e-3;
        double wakeForceSq = wakeForceThreshold * wakeForceThreshold;
        WorldStepNeedsWake = solverThrust.LengthSquared > wakeForceSq
                             || solverAeroForce.LengthSquared > wakeForceSq
                             || buoyancyForce.LengthSquared > wakeForceSq
                             || _solverControlTorque.LengthSquared > 1e-6
                             || solverAeroTorque.LengthSquared > 1e-6;
    }

    /// <summary>
    /// 多船世界每 tick 的后半段：把体固连系下的刚体状态换算回惯性系并写回 Vessel。
    /// </summary>
    internal void ApplyWorldStepResult(double newClock, in BodyFrameKinematics kin)
    {
        Double3 newPosition = Body.BodyToWorld(kin.PositionBody, newClock);
        Double3 newVelocity = Body.BodyToWorld(kin.VelocityBody, newClock) + Body.SurfaceVelocityAt(newPosition);
        Quat newOrientation = Body.BodyOrientationToWorld(kin.OrientationBody, newClock);
        var attitude = new AttitudeState
        {
            Orientation = newOrientation,
            AngularVelocity = kin.AngularVelocityBodyRel + newOrientation.Conjugate.Rotate(Body.AngularVelocity),
        };

        _clock = newClock;
        _syncTime = newClock;
        ApplySolverState(newPosition, newVelocity, attitude);
    }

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

        // 方向类 SAS（Prograde/Normal/Radial…）与导航球都用"此刻"的轨道状态。
        _syncTime = time;

        // 船-船碰撞求解器托管期间：位置/速度/姿态由 VesselCollisionWorld 推进，这里不覆盖轨道。
        if (CollisionPhysicsActive)
            return;

        // 解析轨道（OnRails）不跑物理 tick：离域期间的热量按模拟时间差做被动辐射冷却，
        // 免得上次再入的余热在轨道上一直冻着；进入局部模拟域后由 tick 接管，时钟重新起算。
        if (_localFlightMode || _onSurface || _inWater || ContactSolver is not null)
        {
            _hasThermalClock = false;
        }
        else if (_thermalState is not null)
        {
            if (!_hasThermalClock)
            {
                _thermalClock = time;
                _hasThermalClock = true;
            }

            double coastDt = Math.Clamp(time - _thermalClock, 0.0, 600.0);
            _thermalClock = time;
            if (coastDt > 1.0e-6)
                CoolThermalCoast(coastDt);
        }

        // 物理模式：不走解析轨道、不切 SOI，接触求解器是唯一的时间推进者。
        //
        // 判据是"有没有求解器"而不是"是否贴着地面"，但两者都要覆盖：
        //   · 有求解器：弹起、翻滚、二次落地都在同一套物理里连续演化。
        //     用 _onSurface 当开关会留下致命空档——弹起瞬间接触消失、标志变 false，
        //     求解器随即停摆，船在空中翻滚时不再受任何力矩，姿态冻在离地那一帧。
        //   · 没有求解器（--no-bepu）：仍然按老的"贴地"判据走自研弹簧-阻尼路径。
        if (ContactSolver is not null || _onSurface || _inWater)
        {
            if (!IsBurning)
                TryBeginManualThrust(time);

            AdvanceSurface(time);

            // 没有求解器时：起飞离地后本帧剩余时间若还在点火，交回点火积分
            // （有求解器时物理模式会继续用求解器推进，不需要这一手）。
            if (ContactSolver is null && !_onSurface && !_inWater && IsBurning)
                AdvanceBurn(time);

            return;
        }

        // 大气内的局部模拟域（LocalFlight）：固定 tick 推进，重力/推力/未来气动力统一走力累积器。
        if (_localFlightMode)
        {
            if (!IsBurning)
                TryBeginManualThrust(time);

            if (IsBurning)
                AdvanceBurn(time);
            else
                AdvanceFreeFlight(time);

            if (_inWater)
            {
                AdvanceSurface(time);
                return;
            }

            if (!_onSurface)
            {
                UpdateSoi(system, time);
                TryExitLocalFlight(time);
            }

            return;
        }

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

        // 垂直起飞后角动量≈0，开普勒根数无定义；在能拟合出轨道之前，
        // 必须继续用物理状态做二体积分，否则 StateAt 会把船瞬移回旧轨道。
        if (!IsBurning && _stateAuthoritative)
        {
            AdvanceFreeFlight(time);

            if (!_onSurface)
                UpdateSoi(system, time);

            return;
        }

        // 进入大气：把解析轨道状态交接给固定 tick 的 LocalFlight（气动力的作用窗口）。
        if (TryEnterAtmosphere(time))
        {
            AdvanceFreeFlight(time);
            return;
        }

        // 落水：解析轨道一步跨过海面时，先交给浮力物理（浅滩沉底后 Bepu 仍会接触海床）。
        if (TryEnterWater(time))
        {
            AdvanceSurface(time);
            return;
        }

        // 高速再入/撞地：解析轨道一步跨过地表时，把状态交接到接触求解器。
        // 先接管再切 SOI——贴着地面时空域归属由当前天体决定，不应在地表上跳帧。
        if (TryEnterSurface(time))
        {
            AdvanceSurface(time);
            return;
        }

        UpdateSoi(system, time);
    }

    /// <summary>解析轨道是否进入有空气的局部模拟域（按密度阈值，带迟滞在离域时判）。</summary>
    private bool TryEnterAtmosphere(double time)
    {
        if (!Body.Atmosphere.HasAtmosphere)
            return false;

        OrbitState state = StateAt(time);
        double referenceRadius = HasTerrainForCurrentBody ? _surface!.MeanRadius : Body.Radius;
        double altitude = state.Position.Length - referenceRadius;
        double density = Body.Atmosphere.DensityAtAltitude(altitude);
        if (density <= AtmosphereSimulationDensity)
            return false;

        _position = state.Position;
        _velocity = state.Velocity;
        _clock = time;
        _localFlightMode = true;
        _stateAuthoritative = true;
        _onSurface = false;
        ResetInterpolation(_position, _velocity);
        _airData = AirData.Sample(Body, _position, _velocity, referenceRadius);
        return true;
    }

    private void TryExitLocalFlight(double time)
    {
        if (!_localFlightMode || _onSurface || ContactSolver is not null)
            return;

        double referenceRadius = HasTerrainForCurrentBody ? _surface!.MeanRadius : Body.Radius;
        double altitude = _position.Length - referenceRadius;
        double density = Body.Atmosphere.DensityAtAltitude(altitude);
        if (density > AtmosphereExitDensity)
            return;

        _localFlightMode = false;
        _stateAuthoritative = true;
        _hasThermalClock = false;
        RefitOrbit();
    }

    /// <summary>
    /// 解析轨道是否已经穿进地表。命中则把位置/速度交给地面模式。
    /// 没有真实地形时按天体平均半径的球面处理，保证任何天体都能“砸上去”。
    /// </summary>
    private bool TryEnterSurface(double time)
    {
        OrbitState state = StateAt(time);

        double hullLength = Assembly?.Length ?? 0.0;
        double roughGround = (_surface?.MeanRadius ?? Body.Radius) +
                             (_surface?.MaxElevation ?? 0.0) + hullLength + 10.0;

        // 远轨道直接跳过：不做无意义的 40 次地形采样。
        if (state.Position.Length > roughGround)
            return false;

        ProbeSurface(state.Position, Attitude, out double clearance, out _, time);
        if (clearance > 0.0)
            return false;

        _position = state.Position;
        _velocity = state.Velocity;
        _clock = time;
        _onSurface = true;
        _airborneSteps = 0;
        _localFlightMode = false;

        // 节点驱动的点火撞地就中止：节点属于轨道，落在新天体/地面上后
        // 继续执行只会把船按一个过期方向推着走。手动油门保留，允许原地起飞。
        if (IsBurning && !_manualBurn)
            FinishBurn();

        Node = null;

        // 深穿透时先把船体抬回地表附近，避免第一个弹簧步算出几十万牛的冲击力。
        // 只抬位置、不改切向速度；径向速度吸收掉 85%，相当于一次非弹性撞地。
        if (clearance < -0.25)
        {
            Double3 up = _position.Normalized;
            _position += up * (-clearance - 0.05);
            double radialSpeed = Double3.Dot(_velocity, up);
            if (radialSpeed < 0.0)
                _velocity -= up * radialSpeed * 0.85;
        }

        ProbeSurface(_position, Attitude, out double clampedClearance, out int clampedContacts, time);
        _surfaceAltitude = clampedClearance;
        _surfaceContactCount = clampedContacts;
        return true;
    }

    /// <summary>
    /// 由当前物理状态拟合密切轨道。
    ///
    /// 拟合可能失败：近抛物线（e ≈ 1）时 <see cref="Orbit.FromStateVectors"/> 会显式拒绝。
    /// 而**捕获点火必然穿过 e = 1**（双曲线减速成椭圆），所以这条路径真的会被走到，
    /// 只是一个取决于帧率与步长的概率问题——手动操作时撞上就崩，自检时恰好跳过。
    ///
    /// 失败时不能保留上一条轨道：那会让 <see cref="StateAt"/> 把船瞬移回旧位置。
    /// 改为把 <c>_position / _velocity</c> 标成权威状态，继续数值积分，
    /// 等能拟合出合法轨道再切回解析传播。
    /// </summary>
    private void RefitOrbit()
    {
        // 地面上的速度可能为零，拟合出来是退化轨道；等真正离地时再拟合。
        if (_onSurface) return;

        try
        {
            Orbit = Orbit.FromStateVectors(_position, _velocity, Body.GravitationalParameter, _clock);
            _stateAuthoritative = false;
        }
        catch (Exception exception) when (exception is NotSupportedException or ArgumentException)
        {
            // 垂直起飞时角动量≈0，开普勒根数根本没有定义。此时不能保留旧轨道：
            // StateAt 会把船瞬移回旧轨道。改成“物理状态为准”，继续数值积分，
            // 等横向速度累积到能拟合出轨道再切回解析传播。
            _stateAuthoritative = true;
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
            // 地面/退化轨道时，轨道公式已经不代表当前状态，必须用物理状态。
            state = _onSurface || _stateAuthoritative
                ? new OrbitState(_position, _velocity)
                : Orbit.StateAt(time);
        }
        catch (Exception)
        {
            return;
        }

        _manualBurn = true;
        _activeBurn = default;

        if (!_onSurface && !_stateAuthoritative)
        {
            _position = state.Position;
            _velocity = state.Velocity;
            _clock = time;
        }

        // 面板上"剩余 Δv"对手动点火来说就是"这箱油还能烧出多少"。
        BurnTotalDeltaV = DeltaVRemaining;
        BurnRemainingDeltaV = DeltaVRemaining;
        BurnElapsedTime = 0.0;
        BurnPhase = BurnPhase.Burning;

        RefitOrbit();
    }

    private void AdvanceBurn(double target)
    {
        int guard = 0;
        while (_clock + PhysicsStep <= target + 1e-12 && BurnPhase == BurnPhase.Burning && guard++ < MaxStepsPerSync)
        {
            SnapshotTick();
            StepPhysics(PhysicsStep);
        }

        // 点火结束后不再需要每步拟合，但当前这一步必须拟合一次，
        // 否则 Orbit 的历元还停在更早的时刻，画出的轨道会错位。
        RefitOrbit();
    }

    private void SnapshotTick()
    {
        _previousState = new OrbitState(_position, _velocity);
        _previousAttitude = _attitude;
        _hasPreviousState = true;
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
        double burned = massFlow * dt;

        // 固定 tick 下不缩短步长：节点剩余 Δv 不足一个 tick 时，
        // 按剩余 Δv 反解本 tick 应烧掉的质量（等价于本 tick 部分油门），
        // 动力学与记账仍用同一个 Δv，步长永远是 FixedDt。
        if (!_manualBurn && BurnRemainingDeltaV < dvCapacity)
        {
            if (BurnRemainingDeltaV <= 1e-9)
            {
                FinishBurn();
                return;
            }

            burned = mass * (1.0 - Math.Exp(-BurnRemainingDeltaV / ExhaustVelocity));
            if (burned <= 0.0 || burned >= mass)
            {
                FinishBurn();
                return;
            }

            dvCapacity = BurnRemainingDeltaV;
        }

        // 气动力/力矩：每个 tick 采样一次，力矩与本 tick 的姿控一起积分，力进 RK4。
        EvaluateAerodynamics(dt, out Double3 aeroForceWorld, out Double3 aeroTorqueBody);
        AdvanceThermal(dt);

        // 点火期间姿态与轨迹共用一个时钟（见 StepAttitude 的说明）。
        // 目标方向必须按**当前**状态重算：跟顺行意味着目标自己在转。
        if (AttitudePhysicsEnabled)
        {
            if (!_manualBurn && Sas == SasMode.TrackDirection && Node is { IsEmpty: false } aimNode)
                SasTargetDirection = DirectionFor(aimNode);

            IntegrateAttitude(dt, aeroTorqueBody);
        }

        Double3 direction = (!_manualBurn && !AttitudePhysicsEnabled)
            ? ThrustDirection()
            : ThrustForceDirectionWorld(throttle);
        double mu = Body.GravitationalParameter;
        Double3 aeroAcceleration = aeroForceWorld / mass;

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
            Gravity(position, mu) + direction * thrustAcceleration + aeroAcceleration;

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

        ConsumeEnginePropellant(burned);
        RefreshMassDependentState();

        double usedDv = dvCapacity;
        BurnRemainingDeltaV -= usedDv;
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

    // ─────────────────────────────────────────────────────────
    // 地面接触求解
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 从当前物理时钟推进到 <paramref name="target"/>。地面模式专用。
    ///
    /// 步长固定 <see cref="PhysicsStep"/>，与点火积分同一个时钟：
    /// 否则同一艘船在“落地”和“点火”两种模式下会用不同步长，
    /// 接触刚度一变就表现为抖动或下陷。
    /// </summary>
    private void AdvanceSurface(double target)
    {
        // 多船物理世界的成员：整世界统一固定 tick 推进（世界会把本船 _clock 写到 tick 边界）。
        if (ContactSolver is { } world && world.Contains(this))
        {
            world.AdvanceTo(target);
            return;
        }

        int guard = 0;

        // 循环条件是"求解器还在，或者还贴着地"：
        // 弹起瞬间 _onSurface 会变 false，但船仍在物理气泡内，必须继续由求解器推进，
        // 否则空中翻滚的那一段没有力矩，姿态会冻住（见 SyncTo 的注释）。
        // 没有求解器时退回老判据，保证 --no-bepu 路径不受影响。
        while ((ContactSolver is not null || _onSurface || _inWater) && _clock + PhysicsStep <= target + 1e-9)
        {
            // 时间加速下 target 可能跳很远；地面模式在 Viewer 里已被压到 1x，
            // 这里再兜一道，防止异常输入把主循环卡死。
            if (++guard > 20_000) break;

            SnapshotTick();
            StepSurfacePhysics(PhysicsStep);
        }
    }

    /// <summary>
    /// 退化轨道（角动量≈0）下的自由飞行：只受重力，RK4 积分。
    /// 垂直起飞、垂直下落都会走到这里；一旦横向速度足够，RefitOrbit 会
    /// 自动切回解析轨道。
    /// </summary>
    private void AdvanceFreeFlight(double target)
    {
        int guard = 0;

        while (!_onSurface && !_inWater && _clock + PhysicsStep <= target + 1e-9)
        {
            if (++guard > 20_000) break;

            SnapshotTick();
            StepBallistic(PhysicsStep);

            if (TryEnterWater(_clock))
                return;

            if (TryEnterSurface(_clock))
                return;
        }

        // 大气内的自由落体/再入：进入 LocalFlight 域，用固定 tick 推进（未来气动力的落点）。
        if (_onSurface || _clock + PhysicsStep <= target + 1e-9)
        {
            RefitOrbit();
            return;
        }

        RefitOrbit();
    }

    /// <summary>
    /// 从当前状态做纯二体外推，返回相对天体中心的轨迹点。
    ///
    /// 用在**没有有效轨道**的时候：垂直起飞/下落时角动量≈0，开普勒根数无定义，
    /// 但我们仍然要有一条能看出"船往哪飞"的线，而不是地图上一片空白。
    /// 积分器和 <see cref="StepBallistic"/> 完全一致，所以预览不会和实际分叉。
    /// 地面模式下返回空——贴着地面没有弹道可言。
    /// </summary>
    public Double3[] PredictBallistic(double seconds, int segments)
    {
        if (_onSurface || seconds <= 0.0 || segments < 2)
            return [];

        int count = segments;
        var points = new Double3[count];

        OrbitState state = _stateAuthoritative
            ? new OrbitState(_position, _velocity)
            : Orbit.StateAt(_clock);

        double mu = Body.GravitationalParameter;
        double dt = seconds / (count - 1);

        Double3 r = state.Position;
        Double3 v = state.Velocity;

        for (int i = 0; i < count; i++)
        {
            points[i] = r;

            double half = dt * 0.5;
            Double3 a1 = Gravity(r, mu);
            Double3 v1 = v;
            Double3 a2 = Gravity(r + v1 * half, mu);
            Double3 v2 = v + a1 * half;
            Double3 a3 = Gravity(r + v2 * half, mu);
            Double3 v3 = v + a2 * half;
            Double3 a4 = Gravity(r + v3 * dt, mu);
            Double3 v4 = v + a3 * dt;

            r += (v1 + (v2 + v3) * 2.0 + v4) * (dt / 6.0);
            v += (a1 + (a2 + a3) * 2.0 + a4) * (dt / 6.0);

            // 冲出 SOI 之后就不再是"本地弹道"，继续画会飞出画面。
            if (r.Length > Body.SphereOfInfluence)
            {
                for (int rest = i + 1; rest < count; rest++)
                    points[rest] = r;

                break;
            }
        }

        return points;
    }

    private void StepBallistic(double dt)
    {
        if (dt <= 0.0) return;

        double mu = Body.GravitationalParameter;
        Double3 r = _position;
        Double3 v = _velocity;
        double half = dt * 0.5;

        // 每个 tick 采样大气并求气动力（默认模型为真空零力）；再入热模型共用这次大气采样。
        EvaluateAerodynamics(dt, out Double3 aeroForceWorld, out _);
        AdvanceThermal(dt);
        double mass = Math.Max(TotalMass, 1e-9);
        Double3 aeroAcceleration = aeroForceWorld / mass;

        Double3 Accel(Double3 position) => Gravity(position, mu) + aeroAcceleration;

        Double3 a1 = Accel(r);
        Double3 v1 = v;

        Double3 a2 = Accel(r + v1 * half);
        Double3 v2 = v + a1 * half;

        Double3 a3 = Accel(r + v2 * half);
        Double3 v3 = v + a2 * half;

        Double3 a4 = Accel(r + v3 * dt);
        Double3 v4 = v + a3 * dt;

        _position = r + (v1 + (v2 + v3) * 2.0 + v4) * (dt / 6.0);
        _velocity = v + (a1 + (a2 + a3) * 2.0 + a4) * (dt / 6.0);
        _clock += dt;
    }

    /// <summary>
    /// 一个地面物理步：重力 + 推力 + 接触力/力矩，半隐式欧拉。
    ///
    /// 接触模型是“每点独立弹簧-阻尼”：
    ///   F_n = k·穿透深度 − c·法向速度（只阻尼压向地面，不拉回）
    ///   F_t = −min(μ·F_n, c_t·|v_t|)·v̂_t
    ///
    /// 为什么不用纯冲量求解：着陆腿本来就是弹簧，弹簧模型能直接给出
    /// “压下去一点、弹一下、停住”的手感；纯冲量则会瞬间停住，像撞墙。
    /// 参考 Tungsten Moon 的四支腿独立阻尼弹簧与 LanderSim 的 no-slip 接触。
    /// </summary>
    private void StepSurfacePhysics(double dt)
    {
        if (dt <= 0.0) return;

        // 有 Bepu 求解器时，地面物理整段交给它：重力、接触、姿态演化都在那边。
        // 这里直接返回，避免同一帧两套积分把位置推两次。
        //
        // ⚠️ 求解器内部跑在**随天体自转的体固连系**（地形网格在那里固定不动）。
        // 进出这段时把 Vessel 的惯性态（_position/_velocity/Attitude，均为相对天体中心的惯性系）
        // 与体固连系互换；否则落地后船会被"脚下 465 m/s 的地面"拖着跑。
        if (ContactSolver is not null)
        {
            double clockAtStart = _clock;
            Double3 spinOmega = Body.AngularVelocity;
            Double3 positionBody = Body.WorldToBody(_position, clockAtStart);

            // 本 tick 的推力必须按**扣推进剂之前**的点火状态取值：
            // 若先 FinishBurn 再取 SolverThrustForce，最后一个 tick 的推力会变成 0。
            Double3 solverThrust = SolverThrustForce;
            LastSolverThrust = solverThrust.Length;

            // 接触域里点火也要扣推进剂、更新质量/惯量/剩余 Δv，否则质量账与动力学脱节。
            if (IsBurning && Thrust > 0.0 && PropellantMass > 1e-12)
            {
                double throttle = _manualBurn ? Math.Clamp(Control.Throttle, 0.0, 1.0) : 1.0;
                if (throttle > 1e-9)
                {
                    double massBefore = TotalMass;
                    double burned = Math.Min(MassFlowRate * throttle * dt, PropellantMass);
                    double massAfterStep = Math.Max(massBefore - burned, 1e-9);
                    double dvThisTick = ExhaustVelocity * Math.Log(massBefore / massAfterStep);

                    if (!_manualBurn && BurnRemainingDeltaV < dvThisTick)
                    {
                        burned = massBefore * (1.0 - Math.Exp(-Math.Max(BurnRemainingDeltaV, 0.0) / ExhaustVelocity));
                        dvThisTick = Math.Max(BurnRemainingDeltaV, 0.0);
                    }

                    ConsumeEnginePropellant(burned);
                    BurnRemainingDeltaV = Math.Max(0.0, BurnRemainingDeltaV - dvThisTick);
                    BurnElapsedTime += dt;

                    if (BurnRemainingDeltaV <= 1e-9 || PropellantMass <= 0.0)
                        FinishBurn();
                }
            }

            RefreshMassDependentState();

            // 每物理步重算一次控制力矩：SAS 的目标随姿态变化，不能只按帧算。
            if (AttitudePhysicsEnabled)
                IntegrateAttitude(dt);

            // 接触域里的气动力/力矩：直接叠加到求解器的推力与角冲量通道。
            // 空气随天体自转，所以必须以惯性速度采样（EvaluateAerodynamics 内部处理）。
            EvaluateAerodynamics(dt, out Double3 solverAeroForce, out Double3 solverAeroTorque);
            AdvanceThermal(dt);
            EvaluateBuoyancy(_position, _velocity, Attitude, _clock, out Double3 buoyancyForce, out Double3 buoyancyTorque);
            Double3 totalForceWorld = solverThrust + solverAeroForce + buoyancyForce;
            Double3 totalTorqueWorld = Attitude.ToWorld(_solverControlTorque + solverAeroTorque) + buoyancyTorque;

            // ── 撞地反弹 ──
            // 必须在 Step **之前**给：Bepu 的接触只把法向速度消到 0，一旦解算完，
            // 速度里已经没有"往下钻"的分量，再反弹就无从下手。
            // 判据用**相对地面**的径向速度（自转表面的径向分量本身就是 0，但统一口径）。
            Double3 surfaceRelative = _velocity - Body.SurfaceVelocityAt(_position);
            double radialSpeedNow = Double3.Dot(surfaceRelative, _position.Normalized);
            double predictedClearance = _surfaceAltitude + radialSpeedNow * dt;

            if (!_bounceArmed && _surfaceAltitude > 0.0 && predictedClearance <= 0.0 && radialSpeedNow < -1.0)
            {
                ContactSolver.ApplyBounce(BounceRestitution);
                _bounceArmed = true;
            }
            else if (_surfaceAltitude > 3.0)
            {
                _bounceArmed = false;
            }

            // 旋转系里的等效重力 = 引力 + 科里奥利 + 离心（都在体固连系下）。
            Double3 velocityRel = ContactSolver.Velocity;
            Double3 gravityBody = Body.WorldToBody(Gravity(_position, Body.GravitationalParameter), clockAtStart);
            Double3 coriolis = Double3.Cross(spinOmega, velocityRel) * -2.0;
            Double3 centrifugal = Double3.Cross(spinOmega, Double3.Cross(spinOmega, positionBody)) * -1.0;
            ContactSolver.SetGravity(gravityBody + coriolis + centrifugal);
            ContactSolver.SetThrust(Body.WorldToBody(totalForceWorld, clockAtStart));
            // _solverControlTorque 是**体坐标**（反作用轮/RCS 都按体轴算），
            // 而 Bepu 的 ApplyAngularImpulse 要它所在的世界坐标（这里 = 体固连系）。
            ContactSolver.SetControlTorque(Body.WorldToBody(totalTorqueWorld, clockAtStart));

            // 姿态**由求解器独占**：IntegrateAttitude 只负责把输入变成 _solverControlTorque，
            // 真正的角速度与姿态演化在接触求解里完成（这样才能和接触力矩互相拉扯）。
            if (_attitudeDirty)
            {
                ContactSolver.AlignOrientation(Body.WorldOrientationToBody(Attitude.Orientation, clockAtStart));
                // 相对旋转系的角速度（船体系）= 惯性角速度 − 天体自转在船体系的分量
                ContactSolver.AlignAngularVelocity(Attitude.AngularVelocity - Attitude.ToBody(Body.AngularVelocity));
                _attitudeDirty = false;
            }

            ContactSolver.StepFixed();

            // 体固连系 → 惯性系：位置/速度/姿态都加上这一 dt 的随转量。
            double newClock = clockAtStart + dt;
            Double3 newPosition = Body.BodyToWorld(ContactSolver.Position, newClock);
            Double3 newVelocity = Body.BodyToWorld(ContactSolver.Velocity, newClock)
                                  + Body.SurfaceVelocityAt(newPosition);
            Quat newOrientation = Body.BodyOrientationToWorld(ContactSolver.Orientation, newClock);
            var attitude = new AttitudeState
            {
                Orientation = newOrientation,
                // 惯性角速度（船体系）= 相对旋转系角速度 + 天体自转在本体系的分量
                AngularVelocity = ContactSolver.AngularVelocityBody
                                  + newOrientation.Conjugate.Rotate(Body.AngularVelocity),
            };

            // 时钟必须先走：ApplySolverState 里的 ProbeSurface 用 _clock 决定地形自转相位。
            _clock = newClock;
            ApplySolverState(newPosition, newVelocity, attitude);
            UpdateRestStabilize(dt);
            return;
        }

        double mass = TotalMass;
        if (mass <= 0.0) return;

        InertiaTensor inertia = Inertia;
        Double3 acceleration = Gravity(_position, Body.GravitationalParameter);
        Double3 force = acceleration * mass;
        Double3 torqueWorld = Double3.Zero;

        // 气动力/力矩（旧弹簧-接触路径；Bepu 路径在上面的分支单独处理）。
        EvaluateAerodynamics(dt, out Double3 aeroForceWorld, out Double3 aeroTorqueBody);
        AdvanceThermal(dt);
        force += aeroForceWorld;
        torqueWorld += Attitude.ToWorld(aeroTorqueBody);

        // ── 浮力（仅 --no-bepu 旧积分路径；Bepu 路径在上面直接注入求解器）──
        EvaluateBuoyancy(_position, _velocity, Attitude, _clock, out Double3 waterForce, out Double3 waterTorque);
        force += waterForce;
        torqueWorld += waterTorque;

        // ── 推力 ──
        if (IsBurning)
        {
            double throttle = _manualBurn ? Math.Clamp(Control.Throttle, 0.0, 1.0) : 1.0;

            if (Thrust <= 0.0 || PropellantMass <= 1e-12 || throttle <= 1e-9)
            {
                FinishBurn();
            }
            else
            {
                // 固定 tick：不缩短步长；节点剩余 Δv 不足时按剩余量反解本 tick 烧掉的质量。
                double massFlow = MassFlowRate * throttle;
                double burned = massFlow * dt;
                double dvCapacity = ExhaustVelocity * Math.Log(mass / Math.Max(mass - burned, 1e-9));

                if (!_manualBurn)
                {
                    if (BurnRemainingDeltaV <= 1e-9)
                    {
                        FinishBurn();
                    }
                    else if (BurnRemainingDeltaV < dvCapacity)
                    {
                        burned = mass * (1.0 - Math.Exp(-BurnRemainingDeltaV / ExhaustVelocity));
                        dvCapacity = BurnRemainingDeltaV;
                    }
                }

                if (IsBurning && dt > 0.0)
                {
                    Double3 thrustDirection = (!_manualBurn && !AttitudePhysicsEnabled)
                        ? ThrustDirection()
                        : ThrustForceDirectionWorld(throttle);
                    force += thrustDirection * (dvCapacity / dt * mass);

                    // 偏置发动机/矢量喷管的力矩进接触力矩积分（旧弹簧接触路径）。
                    AccumulateEngineThrust(throttle, out _, out Double3 engineTorqueBody);
                    torqueWorld += Attitude.ToWorld(engineTorqueBody);

                    ConsumeEnginePropellant(burned);
                    BurnRemainingDeltaV -= dvCapacity;
                    BurnElapsedTime += dt;

                    if (BurnRemainingDeltaV <= 1e-9 || PropellantMass <= 0.0)
                        FinishBurn();
                }
            }
        }

        // ── 接触力 ──
        Double3 omegaWorld = Attitude.ToWorld(Attitude.AngularVelocity);
        int contactCount = 0;
        double minClearance = double.PositiveInfinity;

        foreach (Double3 localPoint in _contactPoints)
        {
            Double3 rWorld = Attitude.ToWorld(localPoint);
            Double3 worldPoint = _position + rWorld;

            if (worldPoint.LengthSquared < 1e-9) continue;

            Double3 direction = worldPoint.Normalized;
            double groundRadius = SurfaceRadiusAt(direction, _clock);
            double clearance = worldPoint.Length - groundRadius;

            if (clearance < minClearance) minClearance = clearance;
            if (clearance > 0.0) continue;

            Double3 normal = SurfaceNormalAt(direction, _clock);
            Double3 pointVelocity = _velocity + Double3.Cross(omegaWorld, rWorld);
            // 接触点的**相对地面**速度：地面随天体自转，速度是 Ω × r_world。
            // 用惯性速度直接算摩擦会把静止的船当成以 465 m/s 滑行（赤道）。
            Double3 groundSurfaceVelocity = Body.SurfaceVelocityAt(worldPoint);
            Double3 relativeVelocity = pointVelocity - groundSurfaceVelocity;
            double normalSpeed = Double3.Dot(relativeVelocity, normal);

            // 弹簧只负责“顶出去”，阻尼只负责“别弹飞”。
            // 分离时 normalSpeed > 0，阻尼项不再拉船，否则船会被黏在地上。
            double penetration = -clearance;
            double dampingBlend = Math.Clamp(penetration / ContactDampingRamp, 0.0, 1.0);
            double normalForce = mass * ContactSpringPerMass * penetration
                                 - mass * ContactDampingPerMass * dampingBlend * Math.Min(normalSpeed, 0.0);

            if (normalForce <= 0.0) continue;

            Double3 tangentVelocity = relativeVelocity - normal * normalSpeed;
            double tangentSpeed = tangentVelocity.Length;
            Double3 friction = Double3.Zero;

            if (tangentSpeed > 1e-6)
            {
                double limit = ContactFrictionCoefficient * normalForce;
                double viscous = mass * ContactFrictionPerMass * tangentSpeed;
                friction = -tangentVelocity * (Math.Min(limit, viscous) / tangentSpeed);
            }

            Double3 contactForce = normal * normalForce + friction;
            force += contactForce;
            torqueWorld += Double3.Cross(rWorld, contactForce);
            contactCount++;
        }

        // ── 积分 ──
        _velocity += force * (dt / mass);
        _position += _velocity * dt;
        RefreshMassDependentState();

        if ((contactCount > 0 || _inWater) && inertia.IsPositive)
        {
            // 接触/浮力力矩是父系（当前天体惯性系）的，转入体坐标系再积分。
            Double3 torqueBody = Attitude.ToBody(torqueWorld);
            Attitude.Integrate(torqueBody, inertia, dt);
        }

        _clock += dt;

        // ── 位置修正 ──
        // 弹簧积分总会留下一点穿透；这里只做“推回地表”的几何修正，
        // 不额外注入速度，否则静置的船会持续轻微抖动。
        ProbeSurface(_position, Attitude, out double postClearance, out int postContacts);

        // 深穿透才做几何推回；1 cm 以内的压入交给弹簧平衡。
        // 每帧都按比例往上推会让静置的船持续获得势能，表现为自己往上漂。
        if (postClearance < -0.05)
        {
            Double3 up = _position.Normalized;
            _position += up * (-postClearance - 0.02) * 0.5;

            ProbeSurface(_position, Attitude, out postClearance, out postContacts);
        }

        // 径向“贴地不弹”：接触中仍向下运动的部分直接去掉。
        // 这不是省掉阻尼，而是消除单步离散带来的反弹；切向摩擦仍然单独计算。
        if (postContacts > 0)
        {
            Double3 up = _position.Normalized;
            double radialSpeed = Double3.Dot(_velocity, up);
            if (radialSpeed < 0.0)
                _velocity -= up * radialSpeed;
        }

        _surfaceAltitude = postClearance;
        _surfaceContactCount = postContacts;

        // ── 起飞脱离 ──
        // 必须连续几帧都没有接触才脱离：单帧“弹起”马上切回解析轨道，
        // 下一步又落回来，会在接触/轨道之间来回抖。
        if (postContacts == 0)
        {
            _airborneSteps++;

            Double3 up = _position.Normalized;
            double radialSpeed = Double3.Dot(_velocity, up);

            if (_airborneSteps >= 6 && postClearance > 0.40 && radialSpeed > 0.40)
            {
                _onSurface = false;
                _airborneSteps = 0;
                RefitOrbit();
            }
        }
        else
        {
            _airborneSteps = 0;
        }
    }

    /// <summary>
    /// 贴地静止判定：连续若干个 tick 相对地面线速度与相对角速度都足够小、
    /// 且没有推力/姿控力矩时，清零 Bepu 刚体的残余速度（**不进入睡眠**，
    /// 刚体始终活跃，避免睡眠导致的状态空窗/唤醒跳变）。
    /// 防止接触软约束在静止时的残余微动被渲染成持续抖动。
    /// </summary>
    private void UpdateRestStabilize(double dt)
    {
        if (ContactSolver is null) return;

        bool commanding = IsBurning || _solverControlTorque.LengthSquared > 1e-10
                          || Math.Abs(Control.Throttle) > 1e-6;
        if (commanding)
        {
            _restTicks = 0;
            return;
        }

        Double3 relativeVelocity = _velocity - Body.SurfaceVelocityAt(_position);
        Double3 relativeAngular = Attitude.AngularVelocity - Attitude.ToBody(Body.AngularVelocity);

        // 接触判据用求解器自己的接触流形计数，不要用 ProbeSurface 的净空/接触点：
        // 倾斜/侧躺落地时真实碰撞体（喷管外壳、贮箱侧面）与 LandingGear 的采样环点不重合，
        // 地形采样净空可以是 0.4 m 量级（> 0.15 阈值），于是贴地静止的船永远不进睡眠，
        // Bepu 软接触的残余横向抖动被相机放大成"地面左右抖"。LastContactCount > 0 才是真接触。
        bool touching = ContactSolver.LastContactCount > 0;
        bool still = relativeVelocity.Length < 0.15
                     && relativeAngular.Length < 0.15
                     && touching;

        _restTicks = still ? _restTicks + 1 : 0;
        if (_restTicks >= 24)
        {
            ContactSolver.SettleResidualMotion();
            _restTicks = 0;
        }
    }

    /// <summary>船体所有接触点相对地表的最小净空与接触点数。地形按 <paramref name="time" /> 的自转相位采样。</summary>
    private void ProbeSurface(
        Double3 position,
        in AttitudeState attitude,
        out double minClearance,
        out int contactCount,
        double? time = null)
    {
        double sampleTime = time ?? _clock;
        minClearance = double.PositiveInfinity;
        contactCount = 0;

        foreach (Double3 localPoint in _contactPoints)
        {
            Double3 worldPoint = position + attitude.ToWorld(localPoint);
            if (worldPoint.LengthSquared < 1e-9) continue;

            Double3 direction = worldPoint.Normalized;
            double clearance = worldPoint.Length - SurfaceRadiusAt(direction, sampleTime);

            if (clearance < minClearance) minClearance = clearance;
            if (clearance <= 0.0) contactCount++;
        }

        if (!double.IsFinite(minClearance))
            minClearance = double.PositiveInfinity;
    }

    /// <summary>
    /// 某**世界方向**的地表半径。世界方向先转进天体固连系（地形随天体自转），
    /// 只有“当前天体 == 挂地形时的天体”才用真实高度场，否则用天体平均半径。
    /// </summary>
    private double SurfaceRadiusAt(Double3 worldDirection, double time) =>
        _surface is not null && ReferenceEquals(Body, _surfaceBody)
            ? _surface.RadiusAt(Body.DirectionToBody(worldDirection, time))
            : Body.Radius;

    private Double3 SurfaceNormalAt(Double3 worldDirection, double time) =>
        _surface is not null && ReferenceEquals(Body, _surfaceBody)
            ? Body.DirectionToWorld(_surface.NormalAt(Body.DirectionToBody(worldDirection, time)), time)
            : worldDirection.Normalized;

    private void RebuildContactPoints()
    {
        _contactPoints = LandingGear.Build(Assembly, PropellantMass);
        _contactPointsPropellant = PropellantMass;
    }

    private void ResetInterpolation(Double3 position, Double3 velocity)
    {
        _previousState = new OrbitState(position, velocity);
        _hasPreviousState = true;
    }

    /// <summary>推进剂消耗后更新接触点（相对湿质心）并把新惯量热更新给 Bepu。</summary>
    private void RefreshMassDependentState(bool forceContactPoints = false)
    {
        if (forceContactPoints || Math.Abs(PropellantMass - _contactPointsPropellant) > 1.0)
            RebuildContactPoints();

        if (ContactSolver is not null && !InPhysicsWorld &&
            (Math.Abs(TotalMass - _lastSolverMass) > 1e-6 || Math.Abs(PropellantMass - _lastSolverPropellant) > 1e-6))
        {
            ContactSolver.UpdateMassProperties(TotalMass, Inertia);
            _lastSolverMass = TotalMass;
            _lastSolverPropellant = PropellantMass;
        }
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
    /// <summary>
    /// 把船头（体 +Y）对准世界方向，并把背部（体 +Z）对齐当地天顶（径向）——即轨道上的
    /// "水平飞行"：导航球地平线水平、蓝色朝天顶。
    ///
    /// 方向与径向几乎平行（竖直上下）时改用发射台约定：右（体 +X）朝当地东向、背朝南。
    /// 只对准推力轴、不控制滚转会让初始姿态的滚转任意，导航球地平线是竖的（不是仪表坏了）。
    /// </summary>
    public void AlignThrustAxis(Double3 worldDirection)
    {
        Double3 direction = worldDirection.Normalized;
        if (direction.LengthSquared < 0.5)
            return;

        Double3 radial = _position.LengthSquared > 1e-12 ? _position.Normalized : Double3.UnitY;

        // PointingAlong 的第二个参数是"体 +X 要对准的世界方向"。
        // 想让体 +Z（背）→ dorsal，需要 X = Y × Z = direction × dorsal。
        Double3 dorsal = radial - direction * Double3.Dot(radial, direction);
        Double3 rollReference = dorsal.LengthSquared > 1e-8
            ? Double3.Cross(direction, dorsal.Normalized)
            : LocalFrame.EastAt(radial);

        Attitude = AttitudeState.PointingAlong(direction, rollReference);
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
        ConsumePropellant(burned);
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

        // 贴地时不能切参考系：接触求解器是相对当前天体做的，
        // 中途换帧会把地形/高度场的参考一起换掉。
        if (_onSurface || _stateAuthoritative) return false;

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
