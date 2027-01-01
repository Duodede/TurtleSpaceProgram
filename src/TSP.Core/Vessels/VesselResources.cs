using System;
using System.Collections.Generic;
using TSP.Core.Parts;

namespace TSP.Core.Vessels;

/// <summary>某部件上一种资源的存量与容量（供部件信息面板画进度条）。</summary>
public readonly record struct PartResourceState(ResourceType Type, double Amount, double Capacity);

/// <summary>
/// 飞船的资源状态：每个部件、每种资源的存量。
///
/// 贮箱按 <see cref="TankModule" /> 声明推进剂容量（液氢 + 液氧，质量比 1:6），电池/控制舱按
/// <see cref="BatteryModule" /> 声明电能容量。推进剂总质量与旧的 <see cref="Vessel.PropellantMass" /> 标量
/// 保持一一对应（<see cref="TotalAmount" /> 只统计推进剂；电能不计入船的质量）。
///
/// **分离器隔离**：以带 <see cref="DecouplerModule" /> 的部件为界把零件树切成若干资源段
/// （<see cref="SegmentOf" />）；分离环本身不属于任何段，禁止资源穿过它流动。
/// 发动机只能抽取自己所在资源段的推进剂（见 <see cref="ConsumeInSegment" />）。
/// </summary>
public sealed class VesselResources
{
    private readonly double[,] _capacity;
    private readonly double[,] _amount;
    private readonly double[] _totalCapacity;
    private readonly double[] _totalAmount;
    private readonly int[] _segment;
    private readonly int _partCount;
    private readonly int _segmentCount;

    public VesselResources(VesselAssembly assembly, double initialPropellantMass)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        _partCount = assembly.Parts.Count;
        int resourceCount = ResourceCatalog.Count;
        _capacity = new double[_partCount, resourceCount];
        _amount = new double[_partCount, resourceCount];
        _totalCapacity = new double[resourceCount];
        _totalAmount = new double[resourceCount];

        for (int i = 0; i < _partCount; i++)
        {
            foreach (PartModule module in assembly.Parts[i].Definition.Modules)
            {
                if (module is TankModule tank)
                {
                    foreach (ResourceAmount entry in tank.Propellant)
                    {
                        int r = (int)entry.Type;
                        _capacity[i, r] += entry.Mass;
                        _totalCapacity[r] += entry.Mass;
                    }
                }
                else if (module is BatteryModule battery)
                {
                    int r = (int)ResourceType.ElectricCharge;
                    _capacity[i, r] += battery.Capacity;
                    _totalCapacity[r] += battery.Capacity;
                }
            }
        }

        // 初始加注：推进剂按总加注量 / 总推进剂容量均匀填充各箱（保持 1:6）；电能加满。
        double propellantCapacity = 0.0;
        for (int r = 0; r < resourceCount; r++)
        {
            if (ResourceCatalog.IsPropellant((ResourceType)r))
                propellantCapacity += _totalCapacity[r];
        }

        double fillFraction = propellantCapacity > 0.0
            ? Math.Clamp(initialPropellantMass, 0.0, propellantCapacity) / propellantCapacity
            : 0.0;

        for (int i = 0; i < _partCount; i++)
        {
            IReadOnlyList<ResourceAmount>? loads = assembly.Parts[i].ResourceLoads;
            for (int r = 0; r < resourceCount; r++)
            {
                var type = (ResourceType)r;
                double amount;
                if (loads is not null)
                {
                    // VAB 指定了该部件装多少：按清单取值（未列出的资源视为 0）。
                    amount = 0.0;
                    foreach (ResourceAmount load in loads)
                    {
                        if (load.Type != type) continue;
                        amount = Math.Clamp(load.Mass, 0.0, _capacity[i, r]);
                        break;
                    }
                }
                else if (ResourceCatalog.IsPropellant(type))
                {
                    amount = _capacity[i, r] * fillFraction;
                }
                else
                {
                    amount = _capacity[i, r];
                }

                _amount[i, r] = amount;
                _totalAmount[r] += amount;
            }
        }

        _segment = BuildSegments(assembly, out _segmentCount);
    }

    /// <summary>
    /// 按分离环切分资源段：零件树里父/子都不含分离环才连通；分离环本身不属于任何段（-1）。
    /// 分离环上方与下方（或侧挂助推器与芯级）因此落在不同段，资源不能跨段抽取。
    /// </summary>
    private static int[] BuildSegments(VesselAssembly assembly, out int segmentCount)
    {
        IReadOnlyList<PartInstance> parts = assembly.Parts;
        int count = parts.Count;
        var isDecoupler = new bool[count];
        for (int i = 0; i < count; i++)
            isDecoupler[i] = StageRules.HasDecoupler(parts[i].Definition);

        var parent = new int[count];
        for (int i = 0; i < count; i++)
            parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        void Union(int a, int b)
        {
            int ra = Find(a);
            int rb = Find(b);
            if (ra != rb)
                parent[rb] = ra;
        }

        for (int i = 0; i < count; i++)
        {
            if (isDecoupler[i]) continue;
            int p = parts[i].ParentIndex;
            if (p >= 0 && p < count && !isDecoupler[p])
                Union(i, p);
        }

        var segment = new int[count];
        var rootToSegment = new Dictionary<int, int>();
        segmentCount = 0;
        for (int i = 0; i < count; i++)
        {
            if (isDecoupler[i])
            {
                segment[i] = -1;
                continue;
            }

            int root = Find(i);
            if (!rootToSegment.TryGetValue(root, out int id))
            {
                id = segmentCount++;
                rootToSegment[root] = id;
            }

            segment[i] = id;
        }

        return segment;
    }

    /// <summary>资源段数量（分离环把船切成几块互相独立的资源区）。</summary>
    public int SegmentCount => _segmentCount;

    /// <summary>部件所属资源段；分离环等隔断部件返回 -1。</summary>
    public int SegmentOf(int partIndex) =>
        partIndex >= 0 && partIndex < _segment.Length ? _segment[partIndex] : -1;

    /// <summary>推进剂总容量（kg，不含电能）。</summary>
    public double TotalCapacity
    {
        get
        {
            double sum = 0.0;
            for (int r = 0; r < _totalCapacity.Length; r++)
                if (ResourceCatalog.IsPropellant((ResourceType)r))
                    sum += _totalCapacity[r];
            return sum;
        }
    }

    /// <summary>推进剂总存量（kg；所有推进剂资源之和，不含电能）。</summary>
    public double TotalAmount
    {
        get
        {
            double sum = 0.0;
            for (int r = 0; r < _totalAmount.Length; r++)
                if (ResourceCatalog.IsPropellant((ResourceType)r))
                    sum += _totalAmount[r];
            return sum;
        }
    }

    public double TotalCapacityOf(ResourceType type) => _totalCapacity[(int)type];

    public double TotalAmountOf(ResourceType type) => _totalAmount[(int)type];

    public double CapacityOf(int partIndex, ResourceType type) => _capacity[partIndex, (int)type];

    public double AmountOf(int partIndex, ResourceType type) => _amount[partIndex, (int)type];

    /// <summary>某部件上所有容量 &gt; 0 的资源（按资源目录顺序），用于进度条显示。</summary>
    public IReadOnlyList<PartResourceState> GetPartResources(int partIndex)
    {
        if (partIndex < 0 || partIndex >= _partCount)
            return Array.Empty<PartResourceState>();

        var result = new List<PartResourceState>(ResourceCatalog.Count);
        for (int r = 0; r < ResourceCatalog.Count; r++)
        {
            if (_capacity[partIndex, r] <= 0.0) continue;
            result.Add(new PartResourceState(
                (ResourceType)r,
                _amount[partIndex, r],
                _capacity[partIndex, r]));
        }

        return result;
    }

    /// <summary>某部件当前推进剂存量（kg，液氢 + 液氧）。</summary>
    public double PropellantAmountOf(int partIndex)
    {
        if (partIndex < 0 || partIndex >= _partCount)
            return 0.0;

        double sum = 0.0;
        for (int r = 0; r < ResourceCatalog.Count; r++)
            if (ResourceCatalog.IsPropellant((ResourceType)r))
                sum += _amount[partIndex, r];
        return sum;
    }

    /// <summary>某个资源段里当前可用的推进剂总质量（kg）。</summary>
    public double TotalAmountInSegment(int segment)
    {
        if (segment < 0)
            return 0.0;

        double sum = 0.0;
        for (int i = 0; i < _partCount; i++)
        {
            if (_segment[i] != segment) continue;
            for (int r = 0; r < ResourceCatalog.Count; r++)
                if (ResourceCatalog.IsPropellant((ResourceType)r))
                    sum += _amount[i, r];
        }

        return sum;
    }

    /// <summary>
    /// 某个资源段里按混合比能真正烧掉的推进剂总质量（kg）：受最紧缺的组分限制。
    /// 例：液氢烧光只剩液氧时为 0（发动机必须停机）；各组分按 1:6 平衡时等于 <see cref="TotalAmountInSegment" />。
    /// </summary>
    public double UsablePropellantInSegment(int segment)
    {
        if (segment < 0)
            return 0.0;

        double usable = double.PositiveInfinity;
        bool any = false;
        for (int r = 0; r < ResourceCatalog.Count; r++)
        {
            double share = ResourceCatalog.PropellantMassFraction((ResourceType)r);
            if (share <= 0.0) continue;
            any = true;
            double amount = 0.0;
            for (int i = 0; i < _partCount; i++)
                if (_segment[i] == segment)
                    amount += _amount[i, r];
            usable = Math.Min(usable, amount / share);
        }

        return any && !double.IsPositiveInfinity(usable) ? usable : 0.0;
    }

    /// <summary>
    /// 按混合比消耗全船 <paramref name="requestedMass" /> kg 推进剂（各资源同时按比例扣除，
    /// 每个资源内部按各贮箱当前存量比例分摊）。返回实际消耗的总质量；任一资源不足时按最紧缺者等比缩小。
    /// </summary>
    public double Consume(double requestedMass) => ConsumeCore(requestedMass, segment: -1);

    /// <summary>
    /// 只从指定资源段消耗推进剂（发动机只能吃自己段里的贮箱，不穿过分离器）。
    /// </summary>
    public double ConsumeInSegment(int segment, double requestedMass)
    {
        if (segment < 0) return 0.0;
        return ConsumeCore(requestedMass, segment);
    }

    private double ConsumeCore(double requestedMass, int segment)
    {
        if (requestedMass <= 0.0)
            return 0.0;

        const double ResidualCleanupKg = 1e-6;
        var available = new double[ResourceCatalog.Count];
        double total = 0.0;
        for (int r = 0; r < ResourceCatalog.Count; r++)
        {
            if (!ResourceCatalog.IsPropellant((ResourceType)r)) continue;
            double amount = 0.0;
            if (segment < 0)
            {
                amount = _totalAmount[r];
            }
            else
            {
                for (int i = 0; i < _partCount; i++)
                    if (_segment[i] == segment)
                        amount += _amount[i, r];
            }

            available[r] = amount;
            total += amount;
        }

        if (total <= 0.0)
            return 0.0;

        // 最后剩不到 1 毫克（浮点余量 / 配比舍入）时直接清账，避免"烧不干净还卡在 Burning"的残渣。
        if (total <= ResidualCleanupKg)
        {
            DrainScope(segment);
            return total;
        }

        double burn = Math.Min(requestedMass, total);

        // 按混合比检查各资源够不够：最紧缺的那种决定这次实际能烧多少。
        double maxBurn = double.PositiveInfinity;
        for (int r = 0; r < ResourceCatalog.Count; r++)
        {
            double share = ResourceCatalog.PropellantMassFraction((ResourceType)r);
            if (share <= 0.0) continue;
            maxBurn = Math.Min(maxBurn, available[r] / share);
        }

        if (!double.IsPositiveInfinity(maxBurn))
            burn = Math.Min(burn, maxBurn);
        if (burn <= 0.0)
            return 0.0;

        double consumed = 0.0;
        for (int r = 0; r < ResourceCatalog.Count; r++)
        {
            double share = ResourceCatalog.PropellantMassFraction((ResourceType)r);
            if (share <= 0.0) continue;

            double resourceAvailable = available[r];
            if (resourceAvailable <= 0.0) continue;

            double need = Math.Min(burn * share, resourceAvailable);
            double factor = need / resourceAvailable;
            double removed = 0.0;
            for (int i = 0; i < _partCount; i++)
            {
                if (segment >= 0 && _segment[i] != segment) continue;
                double take = _amount[i, r] * factor;
                if (take <= 0.0) continue;
                _amount[i, r] = Math.Max(0.0, _amount[i, r] - take);
                removed += take;
            }

            _totalAmount[r] = Math.Max(0.0, _totalAmount[r] - removed);
            consumed += removed;
        }

        double remaining = 0.0;
        for (int r = 0; r < ResourceCatalog.Count; r++)
        {
            if (ResourceCatalog.IsPropellant((ResourceType)r))
                remaining += segment < 0 ? _totalAmount[r] : SegmentAmount(segment, r);
        }

        if (remaining <= ResidualCleanupKg)
        {
            consumed += DrainScope(segment);
        }

        return consumed;
    }

    /// <summary>
    /// 消耗电能（EC）：从各带电池的部件按当前存量比例扣除，返回实际扣掉的 EC。
    /// 电能不计入 <see cref="TotalAmount" /> / <see cref="Vessel.PropellantMass" />。
    /// </summary>
    public double ConsumeElectricCharge(double requested)
    {
        if (requested <= 0.0)
            return 0.0;

        int r = (int)ResourceType.ElectricCharge;
        double available = _totalAmount[r];
        double take = Math.Min(requested, available);
        if (take <= 0.0)
            return 0.0;

        double factor = available > 0.0 ? take / available : 0.0;
        double removed = 0.0;
        for (int i = 0; i < _partCount; i++)
        {
            double amount = _amount[i, r];
            if (amount <= 0.0) continue;
            double delta = amount * factor;
            _amount[i, r] = Math.Max(0.0, amount - delta);
            removed += delta;
        }

        _totalAmount[r] = Math.Max(0.0, available - removed);
        return removed;
    }

    private double SegmentAmount(int segment, int resourceIndex)
    {
        double sum = 0.0;
        for (int i = 0; i < _partCount; i++)
            if (_segment[i] == segment)
                sum += _amount[i, resourceIndex];
        return sum;
    }

    /// <summary>把指定范围（全船或某资源段）的推进剂清零，返回清掉的量。</summary>
    private double DrainScope(int segment)
    {
        double removed = 0.0;
        for (int r = 0; r < ResourceCatalog.Count; r++)
        {
            if (!ResourceCatalog.IsPropellant((ResourceType)r)) continue;
            for (int i = 0; i < _partCount; i++)
            {
                if (segment >= 0 && _segment[i] != segment) continue;
                removed += _amount[i, r];
                _amount[i, r] = 0.0;
            }
        }

        for (int r = 0; r < ResourceCatalog.Count; r++)
        {
            if (!ResourceCatalog.IsPropellant((ResourceType)r)) continue;
            double remaining = 0.0;
            for (int i = 0; i < _partCount; i++)
                remaining += _amount[i, r];
            _totalAmount[r] = remaining;
        }

        return removed;
    }
}
