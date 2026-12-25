using System;

namespace TSP.Core.Physics;

/// <summary>
/// 全局物理常量。所有物理推进必须使用同一个固定步长；
/// 渲染帧时间只决定“推进到哪个目标时刻”，不决定积分步长。
/// </summary>
public static class PhysicsConstants
{
    /// <summary>固定物理步长（s）。与 AGENTS.md §8 的约定一致：1/120 s。</summary>
    public const double FixedDt = 1.0 / 120.0;

    /// <summary>单次 SyncTo 参与物理时最多追赶的 tick 数，防止卡顿后螺旋追帧。</summary>
    public const int MaxCatchUpTicks = 400_000;

    /// <summary>单帧建议最多追赶的 tick 数（Viewer 可用来丢弃多余模拟时间）。</summary>
    public const int MaxTicksPerFrame = 48;

    /// <summary>把目标时间向后对齐到最近的 tick 边界（不超过目标）。</summary>
    public static double FloorTick(double time) => Math.Floor((time + 1e-12) / FixedDt) * FixedDt;

    /// <summary>从 tick 时刻到目标时刻的余量（0..FixedDt）。</summary>
    public static double Remainder(double target, double completedTickTime)
    {
        double remainder = target - completedTickTime;
        if (!double.IsFinite(remainder) || remainder <= 0.0) return 0.0;
        return Math.Min(remainder, FixedDt);
    }

    /// <summary>
    /// 固定步插值所需的 alpha（上一 tick → 当前 tick）。
    /// 物理当前状态时刻为 completedTickTime，目标时刻在 [completedTickTime, completedTickTime + FixedDt) 内；
    /// 渲染插值落后不超过一个 tick，避免外推。
    /// </summary>
    public static double InterpolationAlpha(double target, double completedTickTime)
    {
        double remainder = Remainder(target, completedTickTime);
        return Math.Clamp(1.0 - (remainder / FixedDt), 0.0, 1.0);
    }
}

/// <summary>
/// 固定 tick 的步进余量辅助。物理类持有“已完成的 tick 时刻”，
/// 调用方只给出目标时刻，不直接给 dt。
/// </summary>
public readonly struct FixedTickClock
{
    public readonly double TickTime;

    public FixedTickClock(double tickTime)
    {
        TickTime = tickTime;
    }

    /// <summary>下一个 tick 是否落在 target 之内（含容差）。</summary>
    public bool HasNext(double target) => TickTime + PhysicsConstants.FixedDt <= target + 1e-12;

    public double Next() => TickTime + PhysicsConstants.FixedDt;

    public double Remainder(double target) => PhysicsConstants.Remainder(target, TickTime);

    public double Alpha(double target) => PhysicsConstants.InterpolationAlpha(target, TickTime);
}
