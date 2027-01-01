using System;
using System.Collections.Generic;

namespace TSP.Core.Parts;

/// <summary>
/// 游戏内资源类型。贮箱装的是液氢 + 液氧（质量比 1:6），发动机按同样比例消耗两者。
/// 今后加单组元推进剂 / 电 / 烧蚀剂等，在这里加一种并补 <see cref="ResourceCatalog" /> 的定义即可。
/// </summary>
public enum ResourceType
{
    LiquidHydrogen = 0,
    LiquidOxygen = 1,
    ElectricCharge = 2,
}

/// <summary>一种资源的容量或存量（kg）。</summary>
public readonly record struct ResourceAmount(ResourceType Type, double Mass);

/// <summary>资源定义：存档/配置键、显示缩写与全称。</summary>
public sealed class ResourceDefinition
{
    public ResourceDefinition(ResourceType type, string id, string symbol, string displayName, string configKey)
    {
        Type = type;
        Id = id;
        Symbol = symbol;
        DisplayName = displayName;
        ConfigKey = configKey;
    }

    public ResourceType Type { get; }

    /// <summary>存档/日志用的稳定 id（小写）。</summary>
    public string Id { get; }

    /// <summary>菜单进度条上的短标签（LH2 / LOX）。</summary>
    public string Symbol { get; }

    public string DisplayName { get; }

    /// <summary>部件 cfg 里声明该资源容量用的键（如 <c>liquidHydrogen = 214.2857</c>）。</summary>
    public string ConfigKey { get; }
}

/// <summary>
/// 资源目录与液氢/液氧混合比。<see cref="ResourceCatalog.HydroloxOxidizerToFuel" /> = 6.0 表示
/// 每 1 kg 液氢配 6 kg 液氧（总质量中液氢占 1/7、液氧占 6/7）。
/// </summary>
public static class ResourceCatalog
{
    /// <summary>液氢液氧的质量混合比（氧化剂 / 燃料）。</summary>
    public const double HydroloxOxidizerToFuel = 6.0;

    public const double HydroloxFuelFraction = 1.0 / (1.0 + HydroloxOxidizerToFuel);
    public const double HydroloxOxidizerFraction = HydroloxOxidizerToFuel / (1.0 + HydroloxOxidizerToFuel);

    public static readonly ResourceDefinition LiquidHydrogen =
        new(ResourceType.LiquidHydrogen, "lh2", "LH2", "Liquid Hydrogen", "liquidHydrogen");

    public static readonly ResourceDefinition LiquidOxygen =
        new(ResourceType.LiquidOxygen, "lox", "LOX", "Liquid Oxygen", "liquidOxygen");

    public static readonly ResourceDefinition ElectricCharge =
        new(ResourceType.ElectricCharge, "ec", "EC", "Electric Charge", "electricCharge");

    /// <summary>全部资源（下标与 <see cref="ResourceType" /> 数值一致）。</summary>
    public static readonly IReadOnlyList<ResourceDefinition> All = new[]
    {
        LiquidHydrogen,
        LiquidOxygen,
        ElectricCharge,
    };

    public static int Count => All.Count;

    public static ResourceDefinition Get(ResourceType type) => All[(int)type];

    /// <summary>该资源在推进剂总质量里的占比（液氢 1/7、液氧 6/7；其它资源暂为 0）。</summary>
    public static double PropellantMassFraction(ResourceType type) => type switch
    {
        ResourceType.LiquidHydrogen => HydroloxFuelFraction,
        ResourceType.LiquidOxygen => HydroloxOxidizerFraction,
        _ => 0.0,
    };

    /// <summary>是否推进剂资源（按混合比消耗、计入 PropellantMass）；电等非推进剂资源为 false。</summary>
    public static bool IsPropellant(ResourceType type) => PropellantMassFraction(type) > 0.0;

    /// <summary>某零件定义自带的资源容量（贮箱的液氢/液氧 + 电池/控制舱的电能；容量为 0 的资源不列出）。</summary>
    public static IReadOnlyList<ResourceAmount> CapacitiesOf(PartDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var totals = new double[Count];
        foreach (PartModule module in definition.Modules)
        {
            if (module is TankModule tank)
            {
                foreach (ResourceAmount entry in tank.Propellant)
                    totals[(int)entry.Type] += entry.Mass;
            }
            else if (module is BatteryModule battery)
            {
                totals[(int)ResourceType.ElectricCharge] += battery.Capacity;
            }
        }

        var result = new List<ResourceAmount>(Count);
        for (int r = 0; r < Count; r++)
            if (totals[r] > 0.0)
                result.Add(new ResourceAmount((ResourceType)r, totals[r]));
        return result;
    }

    public static bool TryParseConfigKey(string key, out ResourceType type)
    {
        foreach (ResourceDefinition definition in All)
        {
            if (string.Equals(definition.ConfigKey, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(definition.Id, key, StringComparison.OrdinalIgnoreCase))
            {
                type = definition.Type;
                return true;
            }
        }

        type = default;
        return false;
    }
}
