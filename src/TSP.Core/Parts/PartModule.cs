using System;
using System.Collections.Generic;

namespace TSP.Core.Parts;

/// <summary>
/// 装配体的累加器。每个模块往这里加自己的贡献。
///
/// 这是"功能模块化"的关键：零件本身只是质量 + 几何，
/// 真正决定它能干什么的是挂在它上面的模块。所以
/// 「贮箱」「发动机」不是零件类型，而是模块类型——
/// 一个零件可以同时是结构件和贮箱（KSP 里就是这样）。
/// </summary>
public struct AssemblyStats
{
    /// <summary>干质量（kg），含结构、模块、内部设备。</summary>
    public double DryMass;

    /// <summary>可装推进剂的总质量（kg）。</summary>
    public double PropellantCapacity;

    /// <summary>真空总推力（N）。</summary>
    public double Thrust;

    /// <summary>总质量流量（kg/s）。推力 / 排气速度。</summary>
    public double MassFlow;

    /// <summary>姿控力矩合计（N·m）。反作用轮与 RCS 都算进来，供面板显示"这船转得动吗"。</summary>
    public double Torque;

    /// <summary>反作用轮力矩（N·m，每轴）。</summary>
    public double ReactionWheelTorque;

    /// <summary>反作用轮可储存的角动量（N·m·s）。到顶之后就没有力矩了，必须用 RCS 卸载。</summary>
    public double ReactionWheelMomentum;

    /// <summary>RCS 力矩（N·m，每轴）。</summary>
    public double RcsTorque;

    /// <summary>RCS 满力矩时的推进剂消耗（kg/s）。</summary>
    public double RcsMassFlow;

    /// <summary>电池可储存的电量（EC）。电力系统尚未实现，目前只做汇总/诊断。</summary>
    public double ElectricChargeCapacity;

    /// <summary>发动机矢量最大摆角（rad，单侧）。</summary>
    public double GimbalRange;

    /// <summary>发动机矢量最大偏转角速度（rad/s）。</summary>
    public double GimbalSlewRate;

    /// <summary>发动机矢量二阶响应的自然频率（rad/s）。</summary>
    public double GimbalResponse;
}

/// <summary>
/// 零件功能模块的基类。对应 KSP 的 <c>PartModule</c>。
///
/// 设计上的两条约束：
///   1. 模块只描述"这个零件能做什么"，不描述"它长什么样"——几何在 <see cref="PartDefinition"/> 里。
///   2. 模块之间不互相引用。发动机不知道贮箱存在，它只声明自己需要多少流量；
///      由装配体统一汇总。否则模块会变成一张互相纠缠的网，加新模块就要改老模块。
///
/// 加一个新功能（太阳能板、电池、降落伞）就是加一个子类 + 在 <see cref="Accumulate"/> 里
/// 把贡献写进统计，别的代码一行都不用改。
/// </summary>
public abstract class PartModule
{
    /// <summary>模块在面板与存档里用的名字。</summary>
    public abstract string Name { get; }

    /// <summary>把本模块对整船的贡献写进统计。</summary>
    public virtual void Accumulate(ref AssemblyStats stats) { }

    public override string ToString() => Name;
}

/// <summary>
/// 液体发动机。性能由推力与比冲两个数决定，其余（流量、Δv）都是推出来的。
/// </summary>
public sealed class EngineModule : PartModule
{
    public static readonly double StandardGravity = 9.80665;

    /// <summary>未在 cfg 里写羽流参数时的默认值（与 tsp-engine-3m 的模型喷口一致）。</summary>
    public const double DefaultNozzleExitRadius = 1.2;
    public const double DefaultNozzleAreaRatio = 9.0;
    public const double DefaultPlumeLength = 8.0;

    public EngineModule(
        double thrust,
        double isp,
        double nozzleExitRadius = DefaultNozzleExitRadius,
        double nozzleAreaRatio = DefaultNozzleAreaRatio,
        double plumeLength = DefaultPlumeLength)
    {
        if (thrust <= 0.0) throw new ArgumentOutOfRangeException(nameof(thrust));
        if (isp <= 0.0) throw new ArgumentOutOfRangeException(nameof(isp));
        if (nozzleExitRadius <= 0.0) throw new ArgumentOutOfRangeException(nameof(nozzleExitRadius));
        if (nozzleAreaRatio <= 0.0) throw new ArgumentOutOfRangeException(nameof(nozzleAreaRatio));
        if (plumeLength <= 0.0) throw new ArgumentOutOfRangeException(nameof(plumeLength));

        Thrust = thrust;
        Isp = isp;
        NozzleExitRadius = nozzleExitRadius;
        NozzleAreaRatio = nozzleAreaRatio;
        PlumeLength = plumeLength;
    }

    public override string Name => "engine";

    /// <summary>真空推力（N）。</summary>
    public double Thrust { get; }

    /// <summary>真空比冲（s）。</summary>
    public double Isp { get; }

    /// <summary>喷口出口半径（m，渲染羽流与喷口内壁发光用）。</summary>
    public double NozzleExitRadius { get; }

    /// <summary>喷管面积比（出口/喉部，羽流激波间距用）。</summary>
    public double NozzleAreaRatio { get; }

    /// <summary>真空设计羽流长度（m，渲染用；实际长度随环境气压缩短）。</summary>
    public double PlumeLength { get; }

    /// <summary>有效排气速度 ve = Isp · g₀（m/s）。</summary>
    public double ExhaustVelocity => Isp * StandardGravity;

    /// <summary>质量流量 ṁ = T / ve（kg/s）。</summary>
    public double MassFlow => Thrust / ExhaustVelocity;

    public override void Accumulate(ref AssemblyStats stats)
    {
        stats.Thrust += Thrust;
        stats.MassFlow += MassFlow;
    }
}

/// <summary>贮箱：声明各资源的容量（kg），不关心装的是什么。</summary>
public sealed class TankModule : PartModule
{
    private readonly ResourceAmount[] _propellant;

    /// <summary>只给总容量（kg）时按液氢液氧混合比 1:6 拆分各资源容量（兼容旧调用）。</summary>
    public TankModule(double capacity)
        : this(capacity, DefaultHydrolox(capacity))
    {
    }

    /// <summary>按资源声明容量：<paramref name="propellant" /> 各资源容量之和必须等于 <paramref name="capacity" />。</summary>
    public TankModule(double capacity, IReadOnlyList<ResourceAmount> propellant)
    {
        if (capacity < 0.0) throw new ArgumentOutOfRangeException(nameof(capacity));
        ArgumentNullException.ThrowIfNull(propellant);

        double sum = 0.0;
        foreach (ResourceAmount entry in propellant)
        {
            if (entry.Mass < 0.0) throw new ArgumentOutOfRangeException(nameof(propellant));
            sum += entry.Mass;
        }

        if (Math.Abs(sum - capacity) > Math.Max(1e-6, capacity * 1e-6))
        {
            throw new ArgumentException(
                $"贮箱各资源容量之和 {sum:F3} kg 与总容量 {capacity:F3} kg 不一致。",
                nameof(propellant));
        }

        Capacity = capacity;
        _propellant = new ResourceAmount[propellant.Count];
        for (int i = 0; i < propellant.Count; i++)
            _propellant[i] = propellant[i];
    }

    public override string Name => "tank";

    /// <summary>可装推进剂总质量（所有资源容量之和，kg）。</summary>
    public double Capacity { get; }

    /// <summary>各资源容量（液氢 / 液氧，kg）。</summary>
    public IReadOnlyList<ResourceAmount> Propellant => _propellant;

    private static ResourceAmount[] DefaultHydrolox(double capacity) =>
    [
        new ResourceAmount(ResourceType.LiquidHydrogen, capacity * ResourceCatalog.HydroloxFuelFraction),
        new ResourceAmount(ResourceType.LiquidOxygen, capacity * ResourceCatalog.HydroloxOxidizerFraction),
    ];

    public override void Accumulate(ref AssemblyStats stats) => stats.PropellantCapacity += Capacity;
}

/// <summary>姿控：反作用轮 / RCS。现阶段只提供扭矩数值，姿态动力学尚未实现。</summary>
public sealed class ControlModule : PartModule
{
    public ControlModule(double torque)
    {
        if (torque < 0.0) throw new ArgumentOutOfRangeException(nameof(torque));
        Torque = torque;
    }

    public override string Name => "control";

    /// <summary>姿控力矩（N·m）。</summary>
    public double Torque { get; }

    public override void Accumulate(ref AssemblyStats stats) => stats.Torque += Torque;
}

/// <summary>指令舱：有人/无人。今后决定能不能执行 EVA、能不能被遥控。</summary>
public sealed class CommandModule : PartModule
{
    public CommandModule(bool crewed)
    {
        Crewed = crewed;
    }

    public override string Name => "command";

    public bool Crewed { get; }

    // 目前不贡献任何统计量——它标记的是"这艘船是飞船，不是一块砖"。
    public override void Accumulate(ref AssemblyStats stats) { }
}

/// <summary>
/// 反作用轮。靠动量交换产生力矩，**不消耗推进剂**。
///
/// 早期模型让轮子按动量预算饱和；当前零件目录没有 RCS/矢量卸载手段，
/// 轮子是唯一姿控执行器（见 <see cref="TSP.Core.Vessels.ReactionWheelState" />），
/// 所以现在只限制力矩、不再随累计动量衰减；<see cref="MaxMomentum" /> 仅作存档/诊断兼容字段。
/// </summary>
public sealed class ReactionWheelModule : PartModule
{
    public ReactionWheelModule(double torque, double maxMomentum = 4_000.0, double powerDraw = 400.0)
    {
        if (torque < 0.0) throw new ArgumentOutOfRangeException(nameof(torque));
        if (maxMomentum <= 0.0) throw new ArgumentOutOfRangeException(nameof(maxMomentum));

        Torque = torque;
        MaxMomentum = maxMomentum;
        PowerDraw = powerDraw;
    }

    public override string Name => "reaction-wheel";

    /// <summary>每轴最大力矩（N·m）。</summary>
    public double Torque { get; }

    /// <summary>名义角动量容量（N·m·s）；当前不用于饱和限制，仅兼容 cfg/诊断。</summary>
    public double MaxMomentum { get; }

    /// <summary>满力矩时的电功率（W）。电力系统做好之前只做记录。</summary>
    public double PowerDraw { get; }

    public override void Accumulate(ref AssemblyStats stats)
    {
        stats.ReactionWheelTorque += Torque;
        stats.ReactionWheelMomentum += MaxMomentum;
        stats.Torque += Torque;
    }
}

/// <summary>
/// 电池组：声明可储存的电量。电力系统（发电/耗电/电量消耗）还没实现，这里只把容量汇总进统计，
/// 和 <see cref="ReactionWheelModule.PowerDraw" /> 一样先做记录，等电力系统落地再接。
/// </summary>
public sealed class BatteryModule : PartModule
{
    public BatteryModule(double capacity)
    {
        if (capacity < 0.0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
    }

    public override string Name => "battery";

    /// <summary>可储存的电量（EC）。</summary>
    public double Capacity { get; }

    public override void Accumulate(ref AssemblyStats stats) => stats.ElectricChargeCapacity += Capacity;
}

/// <summary>
/// 分离环 / 分离器（堆叠分离环、热分离环、侧分离器）。现阶段只声明"这是分级动作"，
/// 供分级系统把它排进某一级、按空格触发（实际分离物理在分离环功能里实现）。
/// </summary>
public sealed class DecouplerModule : PartModule
{
    public DecouplerModule(double ejectionForce = 0.0)
    {
        if (ejectionForce < 0.0) throw new ArgumentOutOfRangeException(nameof(ejectionForce));
        EjectionForce = ejectionForce;
    }

    public override string Name => "decoupler";

    /// <summary>分离弹射力（N；分离环功能实现时使用，分级阶段只记录）。</summary>
    public double EjectionForce { get; }

    public override void Accumulate(ref AssemblyStats stats) { }
}

/// <summary>
/// 发动机矢量（万向节）。参数取物理量：最大摆角、最大偏转角速度、响应带宽。
///
/// 特意不学 KSP 的 <c>gimbalResponseSpeed</c>——那是个和物理步长耦合的插值比例，
/// 官方论坛里连作者都说调不出手感。KSA 用的是速率上限 + 二阶响应，这里照它。
/// </summary>
public sealed class GimbalModule : PartModule
{
    private const double DegreesToRadians = Math.PI / 180.0;

    public GimbalModule(
        double rangeDegrees,
        double slewRateDegreesPerSecond = 20.0,
        double response = 12.0)
    {
        if (rangeDegrees < 0.0) throw new ArgumentOutOfRangeException(nameof(rangeDegrees));

        Range = rangeDegrees * DegreesToRadians;
        SlewRate = slewRateDegreesPerSecond * DegreesToRadians;
        Response = response;
    }

    public override string Name => "gimbal";

    /// <summary>最大摆角（rad，单侧）。</summary>
    public double Range { get; }

    /// <summary>最大偏转角速度（rad/s）。</summary>
    public double SlewRate { get; }

    /// <summary>二阶响应自然频率（rad/s）。</summary>
    public double Response { get; }

    public override void Accumulate(ref AssemblyStats stats)
    {
        // 多个发动机时取最强的那个作为整船能力——单链堆叠很少出现多机，
        // 真要多机时这里应该改成"逐机独立偏转"，那时再拆。
        if (Range > stats.GimbalRange) stats.GimbalRange = Range;
        if (SlewRate > stats.GimbalSlewRate) stats.GimbalSlewRate = SlewRate;
        if (Response > stats.GimbalResponse) stats.GimbalResponse = Response;
    }
}

/// <summary>
/// RCS。这里的模型是"每轴力矩 + 推进剂消耗"，而不是逐个喷口求解。
///
/// 为什么先这么简化：逐喷口分配（给定三轴力矩求各阀门的开关与脉宽）
/// 是姿态 + 平移共用的一套分配问题，等做对接（需要平移）时一次性做对。
/// 现在只要保证两件事是真的：力矩有上限、烧的是推进剂。
/// </summary>
public sealed class RcsModule : PartModule
{
    public RcsModule(
        double torquePerAxis,
        double exhaustVelocity = 2_900.0,
        double armLength = 2.0)
    {
        if (torquePerAxis < 0.0) throw new ArgumentOutOfRangeException(nameof(torquePerAxis));
        if (exhaustVelocity <= 0.0) throw new ArgumentOutOfRangeException(nameof(exhaustVelocity));
        if (armLength <= 0.0) throw new ArgumentOutOfRangeException(nameof(armLength));

        Torque = torquePerAxis;
        ExhaustVelocity = exhaustVelocity;
        ArmLength = armLength;
    }

    public override string Name => "rcs";

    /// <summary>每轴力矩（N·m）。</summary>
    public double Torque { get; }

    /// <summary>单组元推进剂排气速度（m/s）。</summary>
    public double ExhaustVelocity { get; }

    /// <summary>喷口到质心的有效力臂（m）。</summary>
    public double ArmLength { get; }

    /// <summary>满力矩时的质量流量：ṁ = τ / (臂长 · ve)。</summary>
    public double MassFlow => Torque / (ArmLength * ExhaustVelocity);

    public override void Accumulate(ref AssemblyStats stats)
    {
        stats.RcsTorque += Torque;
        stats.RcsMassFlow += MassFlow;
        stats.Torque += Torque;
    }
}

/// <summary>
/// 气动热 / 热防护参数模块（对应 KSP 部件 cfg 里的热属性）。
/// 把 <see cref="PartThermal" /> 也做成模块，是为了让"每个功能一个 MODULE 块"这条约定没有例外：
/// 零件的几何与质量写在 PART 顶层，热参数、发动机、贮箱、姿控……全部由 MODULE 提供。
/// </summary>
public sealed class ThermalModule : PartModule
{
    public ThermalModule(PartThermal thermal)
    {
        Thermal = thermal;
    }

    public override string Name => "thermal";

    public PartThermal Thermal { get; }
}

/// <summary>模块的小工具。</summary>
public static class PartModules
{
    public static bool Has<T>(this IReadOnlyList<PartModule> modules) where T : PartModule
    {
        foreach (PartModule module in modules)
            if (module is T) return true;
        return false;
    }
}
