using System;
using System.Collections.Generic;

namespace TSP.Core.Parts;

/// <summary>分级动作类型（对应 KSP 的 stage 图标种类）。</summary>
public enum StageActionKind
{
    /// <summary>发动机启动：点火时把这一级里的发动机标为可用。</summary>
    Engine,

    /// <summary>分离环启动：点火时触发这一级里的分离器（实际分离物理在分离环功能里实现）。</summary>
    Decoupler,
}

/// <summary>一个分级动作：某个部件的发动机启动或分离环启动。</summary>
public readonly record struct StageAction(int PartIndex, StageActionKind Kind, string PartId, string DisplayName);

/// <summary>一级（按激活顺序编号：0 = 第一次按空格触发）。</summary>
public sealed class StageGroup
{
    internal StageGroup(int index)
    {
        Index = index;
    }

    /// <summary>激活顺序下标（0 起，0 最早触发）。</summary>
    public int Index { get; }

    public List<StageAction> Actions { get; } = new();
}

/// <summary>分级自动推导用的部件引用。</summary>
public readonly record struct StagePartRef(PartDefinition Definition, int ParentIndex, int ExplicitStage);

/// <summary>
/// 分级规则（KSP 风格的默认分法）：
///   · 有发动机/分离环模块的部件才是分级动作部件；
///   · 默认级号 = 全船分离环总数 − 该部件到根路径上的祖先分离环数
///     （堆叠火箭从下到上依次点火：底部发动机最先，分离环与它上面那一级一起触发）；
///   · 显式指定 stage ≥ 0 时以指定值为准，最终按数值升序规范化成 0..k-1。
/// </summary>
public static class StageRules
{
    public static bool HasEngine(PartDefinition definition)
    {
        foreach (PartModule module in definition.Modules)
            if (module is EngineModule) return true;
        return false;
    }

    public static bool HasDecoupler(PartDefinition definition)
    {
        foreach (PartModule module in definition.Modules)
            if (module is DecouplerModule) return true;
        return false;
    }

    public static bool IsStageable(PartDefinition definition) => HasEngine(definition) || HasDecoupler(definition);

    /// <summary>
    /// 返回每个部件所在级号：分级动作部件为 0..k-1（0 = 最先触发），非动作部件为 -1。
    /// <paramref name="parts" /> 的父下标必须已按树顺序给出（父在子之前）。
    /// </summary>
    public static int[] DeriveStages(IReadOnlyList<StagePartRef> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        int count = parts.Count;

        int decouplerTotal = 0;
        for (int i = 0; i < count; i++)
            if (HasDecoupler(parts[i].Definition)) decouplerTotal++;

        var raw = new int[count];
        var distinct = new List<int>();
        for (int i = 0; i < count; i++)
        {
            StagePartRef entry = parts[i];
            if (!IsStageable(entry.Definition))
            {
                raw[i] = -1;
                continue;
            }

            int stage;
            if (entry.ExplicitStage >= 0)
            {
                stage = entry.ExplicitStage;
            }
            else
            {
                int ancestors = 0;
                int walker = entry.ParentIndex;
                int guard = 0;
                while (walker >= 0 && walker < count && guard++ < count)
                {
                    if (HasDecoupler(parts[walker].Definition)) ancestors++;
                    walker = parts[walker].ParentIndex;
                }

                stage = Math.Max(0, decouplerTotal - ancestors);
            }

            raw[i] = stage;
            if (!distinct.Contains(stage)) distinct.Add(stage);
        }

        distinct.Sort();
        var normalized = new int[count];
        for (int i = 0; i < count; i++)
        {
            if (raw[i] < 0)
            {
                normalized[i] = -1;
                continue;
            }

            normalized[i] = distinct.IndexOf(raw[i]);
        }

        return normalized;
    }
}

/// <summary>
/// 运行时分级状态：从 <see cref="VesselAssembly" /> 的每个部件级号建立级组，
/// 按空格逐级激活：点亮该级发动机（<see cref="IsEngineActive" />）、触发该级分离环
/// （<see cref="IsDecouplerFired" />）。实际"发动机没到这一级就不产生推力"的判定在
/// <see cref="TSP.Core.Vessels.Vessel" /> 的推力/质量流量与发动机力矩里统一做。
/// </summary>
public sealed class VesselStaging
{
    private readonly bool[] _engineActive;
    private readonly bool[] _decouplerFired;
    private readonly List<StageGroup> _stages = new();
    private int _nextStage;

    private VesselStaging(int partCount)
    {
        _engineActive = new bool[partCount];
        _decouplerFired = new bool[partCount];
    }

    /// <summary>
    /// 按装配体的部件级号（<see cref="PartInstance.Stage" />）建立运行时分级。
    /// <paramref name="engineActive" /> / <paramref name="decouplerFired" /> 以**新装配体**的部件下标给出
    /// 已经生效的动作（分离后两半各自继承旧船的发动机点火/分离环触发状态）：
    /// 已激活的发动机不会再占一个未来级，已触发的分离环也不会重复出现在下一级里。
    /// </summary>
    public static VesselStaging FromAssembly(
        VesselAssembly assembly,
        IReadOnlyList<bool>? engineActive = null,
        IReadOnlyList<bool>? decouplerFired = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var staging = new VesselStaging(assembly.Parts.Count);

        for (int i = 0; i < assembly.Parts.Count; i++)
        {
            if (engineActive is not null && i < engineActive.Count && engineActive[i])
                staging._engineActive[i] = true;
            if (decouplerFired is not null && i < decouplerFired.Count && decouplerFired[i])
                staging._decouplerFired[i] = true;
        }

        // 只把"还没生效的动作"收集进未来级；级号升序规范化成 0..k-1（0 = 下一次按空格触发）。
        var pendingStages = new List<int>();
        for (int i = 0; i < assembly.Parts.Count; i++)
        {
            PartInstance instance = assembly.Parts[i];
            if (instance.Stage < 0) continue;
            bool pendingEngine = StageRules.HasEngine(instance.Definition) && !staging._engineActive[i];
            bool pendingDecoupler = StageRules.HasDecoupler(instance.Definition) && !staging._decouplerFired[i];
            if ((pendingEngine || pendingDecoupler) && !pendingStages.Contains(instance.Stage))
                pendingStages.Add(instance.Stage);
        }

        pendingStages.Sort();
        for (int i = 0; i < pendingStages.Count; i++)
            staging._stages.Add(new StageGroup(i));

        for (int i = 0; i < assembly.Parts.Count; i++)
        {
            PartInstance instance = assembly.Parts[i];
            if (instance.Stage < 0) continue;
            int groupIndex = pendingStages.IndexOf(instance.Stage);
            if (groupIndex < 0) continue;

            StageGroup group = staging._stages[groupIndex];
            if (StageRules.HasEngine(instance.Definition) && !staging._engineActive[i])
                group.Actions.Add(new StageAction(i, StageActionKind.Engine, instance.Definition.Id, instance.Definition.DisplayName));
            if (StageRules.HasDecoupler(instance.Definition) && !staging._decouplerFired[i])
                group.Actions.Add(new StageAction(i, StageActionKind.Decoupler, instance.Definition.Id, instance.Definition.DisplayName));
        }

        return staging;
    }

    /// <summary>级组（按激活顺序：Index 0 = 第一次按空格触发）。</summary>
    public IReadOnlyList<StageGroup> Stages => _stages;

    public int StageCount => _stages.Count;

    /// <summary>下一级的激活下标（0 起）；等于 <see cref="StageCount" /> 表示已无可激活级。</summary>
    public int NextStageIndex => _nextStage;

    public bool HasNextStage => _nextStage < _stages.Count;

    public StageGroup? NextStage => _nextStage < _stages.Count ? _stages[_nextStage] : null;

    public bool IsEngineActive(int partIndex) =>
        partIndex >= 0 && partIndex < _engineActive.Length && _engineActive[partIndex];

    public bool IsDecouplerFired(int partIndex) =>
        partIndex >= 0 && partIndex < _decouplerFired.Length && _decouplerFired[partIndex];

    /// <summary>触发下一级：激活该级发动机、触发该级分离环；返回本级动作（没有下一级时返回空）。</summary>
    public IReadOnlyList<StageAction> ActivateNextStage()
    {
        if (_nextStage >= _stages.Count)
            return Array.Empty<StageAction>();

        StageGroup group = _stages[_nextStage];
        foreach (StageAction action in group.Actions)
        {
            if (action.Kind == StageActionKind.Engine)
                _engineActive[action.PartIndex] = true;
            else
                _decouplerFired[action.PartIndex] = true;
        }

        _nextStage++;
        return group.Actions;
    }
}
