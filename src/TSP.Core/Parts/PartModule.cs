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

    /// <summary>姿控力矩（N·m）。现阶段只用于显示，姿态动力学还没做。</summary>
    public double Torque;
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

    public EngineModule(double thrust, double isp)
    {
        if (thrust <= 0.0) throw new ArgumentOutOfRangeException(nameof(thrust));
        if (isp <= 0.0) throw new ArgumentOutOfRangeException(nameof(isp));

        Thrust = thrust;
        Isp = isp;
    }

    public override string Name => "engine";

    /// <summary>真空推力（N）。</summary>
    public double Thrust { get; }

    /// <summary>真空比冲（s）。</summary>
    public double Isp { get; }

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

/// <summary>贮箱：只声明容量，不关心装的是什么。</summary>
public sealed class TankModule : PartModule
{
    public TankModule(double capacity)
    {
        if (capacity < 0.0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
    }

    public override string Name => "tank";

    /// <summary>可装推进剂质量（kg）。</summary>
    public double Capacity { get; }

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
