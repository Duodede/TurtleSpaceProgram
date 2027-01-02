using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Physics;
using TSP.Core.Vessels;

namespace TSP.Core.Parts;

/// <summary>
/// 一次分离的结果：留在原船的一半（包含分离环本体）与从分离环脱出的一半
/// （分离环上方 / 外侧挂载的子树）。所有位置都是旧装配体局部坐标下的结果，
/// 两半各自的新装配体已按自己的最低点重新归零（<see cref="VesselAssembly" /> 的约定）。
/// </summary>
public sealed class SeparationResult
{
    internal SeparationResult(
        VesselAssembly remaining,
        VesselAssembly detached,
        double remainingPropellantMass,
        double detachedPropellantMass,
        Double3 separationAxisLocal,
        double ejectionImpulse,
        Double3 remainingCenterOfMassOldLocal,
        Double3 detachedCenterOfMassOldLocal,
        int[] remainingOldIndices,
        int[] detachedOldIndices)
    {
        Remaining = remaining;
        Detached = detached;
        RemainingPropellantMass = remainingPropellantMass;
        DetachedPropellantMass = detachedPropellantMass;
        SeparationAxisLocal = separationAxisLocal;
        EjectionImpulse = ejectionImpulse;
        RemainingCenterOfMassOldLocal = remainingCenterOfMassOldLocal;
        DetachedCenterOfMassOldLocal = detachedCenterOfMassOldLocal;
        RemainingOldIndices = remainingOldIndices;
        DetachedOldIndices = detachedOldIndices;
    }

    /// <summary>留在原船的一半（包含分离环本体，以及分离环下方/内侧的部件）。</summary>
    public VesselAssembly Remaining { get; }

    /// <summary>脱出的一半（分离环上方 / 外侧的部件子树）。</summary>
    public VesselAssembly Detached { get; }

    public double RemainingPropellantMass { get; }

    public double DetachedPropellantMass { get; }

    /// <summary>分离方向（船体局部坐标单位向量）：<see cref="Detached" /> 相对 <see cref="Remaining" /> 的运动方向。</summary>
    public Double3 SeparationAxisLocal { get; }

    /// <summary>分离冲量（N·s）：<see cref="EjectionForce" /> × <see cref="VesselSeparation.PushDuration" />。</summary>
    public double EjectionImpulse { get; }

    /// <summary>两半的湿质量（kg）。</summary>
    public double RemainingMass => Remaining.DryMass + RemainingPropellantMass;

    public double DetachedMass => Detached.DryMass + DetachedPropellantMass;

    /// <summary>分离后两半沿 <see cref="SeparationAxisLocal" /> 的相对速度（m/s）。</summary>
    public double RelativeSpeed
    {
        get
        {
            double invRemaining = RemainingMass > 0.0 ? 1.0 / RemainingMass : 0.0;
            double invDetached = DetachedMass > 0.0 ? 1.0 / DetachedMass : 0.0;
            return EjectionImpulse * (invRemaining + invDetached);
        }
    }

    /// <summary>两半的湿质心在旧装配体局部坐标里的位置（分离瞬间几何位置对齐用）。</summary>
    public Double3 RemainingCenterOfMassOldLocal { get; }

    public Double3 DetachedCenterOfMassOldLocal { get; }

    /// <summary>新装配体部件下标 → 旧装配体部件下标（用于继承分级状态）。</summary>
    public int[] RemainingOldIndices { get; }

    public int[] DetachedOldIndices { get; }

    /// <summary>
    /// 分离后优先控制哪一半：优先控制带控制模块（<see cref="VesselAssembly.IsCommandable" />）的那一半；
    /// 两边都有或都没有时留在原船（<see cref="Remaining" />）。
    /// </summary>
    public bool PreferDetachedForControl => !Remaining.IsCommandable && Detached.IsCommandable;
}

/// <summary>
/// 分离环触发时的装配体拆分（纯逻辑，headless 可测）。
///
/// 规则（对齐 KSP 的堆叠分离环）：
///   · 以分离环为界，**上方**的部件（中心高于分离环的相邻部件所在的整棵子树）脱出，
///     分离环本体和下方部件留在原船；
///   · 侧分离器（径向挂点，没有"上方"邻居）则切掉挂在分离环上的子部件（外侧助推器）；
///   · 两半的推进剂按各自贮箱容量比例分配；
///   · 分离冲量 = ejectionForce × <see cref="PushDuration" />，按动量守恒分给两半，
///     相对速度沿"从剩余半质心指向脱出半质心"的方向。
/// </summary>
public static class VesselSeparation
{
    /// <summary>分离弹簧推离的作用时间（s）：分离冲量 = 弹射力 × 该时长。</summary>
    public const double PushDuration = 0.25;

    /// <summary>
    /// 在 <paramref name="decouplerPartIndex" /> 处拆分装配体；没有可脱出的部件（或该部件不是分离环）时返回 null。
    /// </summary>
    /// <param name="resources">
    /// 可选：旧船的资源账本。给了就按**实际各部件存量**分配两半的推进剂（分离器两侧资源本就隔离，
    /// 上段烧剩多少就带走多少）；不给时按两半贮箱容量比例分配（旧行为，测试用）。
    /// </param>
    public static SeparationResult? Split(VesselAssembly assembly, double propellantMass, int decouplerPartIndex,
        VesselResources? resources = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        IReadOnlyList<PartInstance> parts = assembly.Parts;
        int count = parts.Count;
        if (decouplerPartIndex < 0 || decouplerPartIndex >= count)
            return null;

        PartInstance decoupler = parts[decouplerPartIndex];
        if (!StageRules.HasDecoupler(decoupler.Definition))
            return null;

        // 树的父子邻接表（父下标可以出现在任意位置，这里不假设顺序）。
        var children = new List<int>[count];
        for (int i = 0; i < count; i++)
            children[i] = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int parent = parts[i].ParentIndex;
            if (parent >= 0 && parent < count)
                children[parent].Add(i);
        }

        var neighbors = new List<int>(1 + children[decouplerPartIndex].Count);
        if (decoupler.ParentIndex >= 0 && decoupler.ParentIndex < count)
            neighbors.Add(decoupler.ParentIndex);
        neighbors.AddRange(children[decouplerPartIndex]);

        // 径向/侧向分离器（侧贴在箭体侧面，或 cfg 声明 stackNodes=false 无堆叠节点）：它挂在芯级侧面，
        // 外侧助推器是它的子部件。**永远只切它的子部件**——不能按 Y 高度找"上方邻居"：
        // 芯级/助推器中心经常比侧分离器高，旧启发式会把父件（芯级）甚至助推器一起当成上方邻居，
        // 导致切错边、助推器被卷进下半而看起来"无法分离"。
        bool radial = decoupler.Attach == PartAttachKind.Surface || !decoupler.Definition.HasStackNodes;

        // 1) 堆叠分离环：优先切"分离环上方"的边（父在上/子在上两种摆法都成立）。
        //    级间段罩虽然几何上也在分离环上方，但它归属分离环（跟着分离环留在原船），不参与切边。
        var cutNeighbors = new List<int>();
        if (!radial)
        {
            foreach (int neighbor in neighbors)
            {
                if (parts[neighbor].Definition.Shape == PartShape.Interstage) continue;
                if (parts[neighbor].Position.Y > decoupler.Position.Y + 1e-6)
                    cutNeighbors.Add(neighbor);
            }
        }

        // 2) 径向分离器，或没有上方邻居的堆叠环：切掉挂在分离环上的子部件（外侧挂载的助推器子树）。
        if (radial || cutNeighbors.Count == 0)
        {
            foreach (int child in children[decouplerPartIndex])
                if (parts[child].Definition.Shape != PartShape.Interstage)
                    cutNeighbors.Add(child);
        }

        if (cutNeighbors.Count == 0)
            return null;

        // 脱出集合 = 从被切边另一侧出发、不经过分离环能走到的所有部件。
        var detachedMask = new bool[count];
        var stack = new Stack<int>();
        foreach (int neighbor in cutNeighbors)
            stack.Push(neighbor);
        while (stack.Count > 0)
        {
            int current = stack.Pop();
            if (current == decouplerPartIndex || detachedMask[current])
                continue;
            detachedMask[current] = true;

            int parent = parts[current].ParentIndex;
            if (parent >= 0 && parent < count && parent != decouplerPartIndex && !detachedMask[parent])
                stack.Push(parent);
            foreach (int child in children[current])
            {
                if (child != decouplerPartIndex && !detachedMask[child])
                    stack.Push(child);
            }
        }

        int detachedCount = 0;
        for (int i = 0; i < count; i++)
            if (detachedMask[i]) detachedCount++;
        if (detachedCount == 0 || detachedCount == count)
            return null;

        var remainingMask = new bool[count];
        for (int i = 0; i < count; i++)
            remainingMask[i] = !detachedMask[i];

        double remainingMinBottom = MinBottomY(assembly, remainingMask);
        double detachedMinBottom = MinBottomY(assembly, detachedMask);
        VesselAssembly remaining = BuildHalf(assembly, remainingMask, out int[] remainingOldIndices);
        VesselAssembly detached = BuildHalf(assembly, detachedMask, out int[] detachedOldIndices);
        // 级间段罩跟着分离环走：哪一半含分离环，就把该分离环的罩子原样保留到哪一半。
        remainingOldIndices = AppendPreservedInterstages(assembly, remainingMask, remaining, remainingOldIndices, remainingMinBottom);
        detachedOldIndices = AppendPreservedInterstages(assembly, detachedMask, detached, detachedOldIndices, detachedMinBottom);

        // 推进剂分配：有资源账本时按各部件实际存量（分离器两侧资源已隔离，各带各的油）；
        // 否则按两半贮箱容量比例分配（旧行为）。
        double remainingCapacity = remaining.PropellantCapacity;
        double detachedCapacity = detached.PropellantCapacity;
        double remainingPropellant;
        double detachedPropellant;
        if (resources is not null)
        {
            double remainingSum = 0.0;
            double detachedSum = 0.0;
            for (int i = 0; i < count; i++)
            {
                if (i == decouplerPartIndex) continue;
                double amount = resources.PropellantAmountOf(i);
                if (detachedMask[i]) detachedSum += amount;
                else remainingSum += amount;
            }

            remainingPropellant = Math.Clamp(remainingSum, 0.0, remainingCapacity);
            detachedPropellant = Math.Clamp(detachedSum, 0.0, detachedCapacity);
        }
        else
        {
            double totalCapacity = remainingCapacity + detachedCapacity;
            remainingPropellant = totalCapacity > 0.0
                ? Math.Clamp(propellantMass * remainingCapacity / totalCapacity, 0.0, remainingCapacity)
                : 0.0;
            detachedPropellant = Math.Clamp(propellantMass - remainingPropellant, 0.0, detachedCapacity);
        }

        // 分离方向：从剩余半湿质心指向脱出半湿质心（旧装配体局部坐标）。
        Double3 remainingComOld = MassProperties.FromAssembly(remaining, remainingPropellant).CenterOfMassLocal
            + new Double3(0.0, remainingMinBottom, 0.0);
        Double3 detachedComOld = MassProperties.FromAssembly(detached, detachedPropellant).CenterOfMassLocal
            + new Double3(0.0, detachedMinBottom, 0.0);
        Double3 axis = detachedComOld - remainingComOld;
        axis = axis.LengthSquared > 1e-12 ? axis.Normalized : new Double3(0.0, 1.0, 0.0);

        double ejectionForce = 0.0;
        foreach (PartModule module in decoupler.Definition.Modules)
        {
            if (module is DecouplerModule decouplerModule)
            {
                ejectionForce = decouplerModule.EjectionForce;
                break;
            }
        }

        return new SeparationResult(
            remaining,
            detached,
            remainingPropellant,
            detachedPropellant,
            axis,
            ejectionForce * PushDuration,
            remainingComOld,
            detachedComOld,
            remainingOldIndices,
            detachedOldIndices);
    }

    private static double MinBottomY(VesselAssembly source, bool[] mask)
    {
        double minBottom = double.PositiveInfinity;
        IReadOnlyList<PartInstance> parts = source.Parts;
        for (int i = 0; i < parts.Count; i++)
        {
            if (!mask[i] || parts[i].Definition.Shape == PartShape.Interstage) continue;
            minBottom = Math.Min(minBottom, parts[i].Position.Y - (parts[i].Definition.Length * 0.5));
        }

        return double.IsFinite(minBottom) ? minBottom : 0.0;
    }

    /// <summary>
    /// 取子集生成新装配体：保持树关系（切边后的根变成 Root），位置 X/Z 不变，
    /// Y 保留旧局部坐标由 <see cref="VesselAssembly.FromLayout" /> 统一减去最低点重新归零；
    /// 分级级号沿用旧级号（由 <see cref="VesselAssembly.FromLayout" /> 在子集内重新规范化）。
    /// </summary>
    private static VesselAssembly BuildHalf(VesselAssembly source, bool[] take, out int[] newToOld)
    {
        IReadOnlyList<PartInstance> parts = source.Parts;
        int count = parts.Count;

        // 按树顺序（父先于子）排列选中部件，保证 FromLayout 拿到的父下标总在子之前。
        var children = new List<int>[count];
        for (int i = 0; i < count; i++)
            children[i] = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int parent = parts[i].ParentIndex;
            if (parent >= 0 && parent < count)
                children[parent].Add(i);
        }

        var ordered = new List<int>();
        var stack = new Stack<int>();
        for (int i = count - 1; i >= 0; i--)
        {
            int parent = parts[i].ParentIndex;
            if (take[i] && parts[i].Definition.Shape != PartShape.Interstage
                && (parent < 0 || parent >= count || !take[parent]))
                stack.Push(i);
        }

        while (stack.Count > 0)
        {
            int current = stack.Pop();
            if (!take[current] || parts[current].Definition.Shape == PartShape.Interstage) continue;
            ordered.Add(current);
            for (int c = children[current].Count - 1; c >= 0; c--)
            {
                int child = children[current][c];
                if (take[child] && parts[child].Definition.Shape != PartShape.Interstage) stack.Push(child);
            }
        }

        var oldToNew = new int[count];
        Array.Fill(oldToNew, -1);
        for (int i = 0; i < ordered.Count; i++)
            oldToNew[ordered[i]] = i;

        var layout = new List<CraftPart>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            PartInstance instance = parts[ordered[i]];
            int parent = instance.ParentIndex;
            int newParent = parent >= 0 && parent < count && take[parent] ? oldToNew[parent] : -1;
            PartAttachKind attach = newParent < 0 ? PartAttachKind.Root : instance.Attach;
            layout.Add(new CraftPart(
                instance.Definition.Id,
                newParent,
                attach,
                instance.OffsetX,
                instance.Position.Y,
                instance.OffsetZ,
                instance.Stage,
                null,
                instance.EffectiveOrientation));
        }

        newToOld = ordered.ToArray();
        // 不在这里重新推导级间段：由 AppendPreservedInterstages 按"罩子跟分离环走"的归属原样搬过去。
        return VesselAssembly.FromLayoutCore(source.Name, layout, generateInterstages: false);
    }

    /// <summary>把旧装配体里落在这一半的级间段罩（其父部件 = 分离环）原样搬进新半，位置按新原点平移。</summary>
    private static int[] AppendPreservedInterstages(
        VesselAssembly source,
        bool[] mask,
        VesselAssembly target,
        int[] newToOld,
        double minBottom)
    {
        IReadOnlyList<PartInstance> parts = source.Parts;
        var oldToNew = new int[parts.Count];
        Array.Fill(oldToNew, -1);
        for (int i = 0; i < newToOld.Length; i++)
            oldToNew[newToOld[i]] = i;

        var result = new List<int>(newToOld);
        for (int i = 0; i < parts.Count; i++)
        {
            if (!mask[i] || parts[i].Definition.Shape != PartShape.Interstage) continue;

            PartInstance old = parts[i];
            int newParent = old.ParentIndex >= 0 && old.ParentIndex < parts.Count
                ? oldToNew[old.ParentIndex]
                : -1;
            target.AppendGeneratedPart(new PartInstance(
                old.Definition,
                newParent,
                PartAttachKind.StackTop,
                new Double3(old.OffsetX, old.Position.Y - minBottom, old.OffsetZ),
                stage: -1,
                resourceLoads: null,
                orientation: old.EffectiveOrientation));
            result.Add(i);
        }

        return result.ToArray();
    }
}
