using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using TSP.Core.Data;

namespace TSP.Core.Parts;

/// <summary>
/// 零件目录：从 <c>data/parts/*.cfg</c> 读取所有 <see cref="PartDefinition" />。
///
/// 部件完全数据驱动（KSP 风格）：几何与质量是 PART 顶层的键，每个功能是一个 MODULE 块
/// （engine / gimbal / tank / command / battery / reaction-wheel / rcs / thermal）。加一种新零件不用改代码，
/// 加一个新功能模块则实现 <see cref="PartModule" /> 并在 <see cref="ParseModule" /> 里登记名字。
/// </summary>
public static class PartCatalog
{
    /// <summary>统一环直径（m）。1.25 / 2.5 / 3.75 是 KSP 的常用档，我们用 3 m。</summary>
    public const double StandardDiameter = 3.0;

    private static readonly object Gate = new();
    private static List<PartDefinition>? _parts;
    private static Dictionary<string, PartDefinition>? _byId;
    private static string? _loadedDirectory;

    /// <summary>目录里全部零件的顺序（按 cfg 的 sortOrder 再按文件名）。</summary>
    public static IReadOnlyList<PartDefinition> All()
    {
        EnsureLoaded();
        return _parts!;
    }

    /// <summary>按 Id 取零件，供数据文件、craft 存档与 VAB 引用。</summary>
    public static PartDefinition? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        EnsureLoaded();
        return _byId!.TryGetValue(id, out PartDefinition? part) ? part : null;
    }

    public static PartDefinition Require(string id) =>
        Find(id) ?? throw new KeyNotFoundException($"零件目录里没有 Id='{id}'（来自 {PartsDirectory}）。");

    // 常用零件的快捷入口（目录里按名称查；不存在时抛异常，让启动期就报出来）。
    public static PartDefinition Engine => Require("tsp-engine-3m");
    public static PartDefinition Tank => Require("tsp-tank-3m");
    public static PartDefinition Control => Require("tsp-control-3m");
    public static PartDefinition Nose => Require("tsp-nose-3m");

    /// <summary>仓库里 <c>data</c> 目录的位置（可被 <c>TSP_DATA_DIR</c> 覆盖）。</summary>
    public static string DataDirectory => ResolveDataDirectory();

    public static string PartsDirectory => Path.Combine(DataDirectory, "parts");

    /// <summary>
    /// 定位 <c>data</c>：环境变量 <c>TSP_DATA_DIR</c> 优先，其次从当前目录 / 程序目录向上找
    /// 含 <c>data/parts</c> 的祖先目录（测试与工具从 bin 下运行也能找到仓库数据）。
    /// </summary>
    public static string ResolveDataDirectory()
    {
        string? overrideDir = Environment.GetEnvironmentVariable("TSP_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return overrideDir;

        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            string? directory = start;
            for (int depth = 0; depth < 10 && !string.IsNullOrEmpty(directory); depth++)
            {
                string candidate = Path.Combine(directory, "data");
                if (Directory.Exists(Path.Combine(candidate, "parts")))
                    return candidate;

                string? parent = Path.GetDirectoryName(directory);
                if (parent == directory) break;
                directory = parent;
            }
        }

        return Path.Combine(Environment.CurrentDirectory, "data");
    }

    /// <summary>强制重新读取 cfg（测试里换目录/改文件后用）。</summary>
    public static void Reload()
    {
        lock (Gate)
        {
            _parts = null;
            _byId = null;
            _loadedDirectory = null;
        }

        EnsureLoaded();
    }

    /// <summary>从指定目录加载全部 *.cfg（文件名任意，按 cfg 的 sortOrder 排序）。</summary>
    public static void LoadFromDirectory(string directory)
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"部件配置目录不存在: '{directory}'（应有 data/parts/*.cfg）。");

        var loaded = new List<(int SortOrder, string File, PartDefinition Part)>();

        foreach (string path in Directory.GetFiles(directory, "*.cfg"))
        {
            ConfigNode document = ConfigNode.LoadFile(path);
            foreach (ConfigNode partNode in document.ChildrenNamed("PART"))
            {
                PartDefinition part = ParsePart(partNode, path);
                loaded.Add((partNode.GetInt("sortOrder", 100), Path.GetFileName(path), part));
            }
        }

        if (loaded.Count == 0)
            throw new InvalidDataException($"部件配置目录 '{directory}' 里没有任何 PART 定义。");

        loaded.Sort((a, b) =>
        {
            int order = a.SortOrder.CompareTo(b.SortOrder);
            return order != 0 ? order : string.CompareOrdinal(a.File, b.File);
        });

        var parts = new List<PartDefinition>(loaded.Count);
        var byId = new Dictionary<string, PartDefinition>(StringComparer.Ordinal);
        foreach ((_, string file, PartDefinition part) in loaded)
        {
            if (!byId.TryAdd(part.Id, part))
                throw new InvalidDataException($"部件 Id 重复: '{part.Id}'（{file}）。");

            parts.Add(part);
        }

        lock (Gate)
        {
            _parts = parts;
            _byId = byId;
            _loadedDirectory = directory;
        }
    }

    private static void EnsureLoaded()
    {
        string directory = PartsDirectory;
        lock (Gate)
        {
            if (_parts is not null && string.Equals(_loadedDirectory, directory, StringComparison.Ordinal))
                return;
        }

        LoadFromDirectory(directory);
    }

    private static PartDefinition ParsePart(ConfigNode node, string file)
    {
        string context = $"{Path.GetFileName(file)} 的 PART";

        string id = RequireString(node, "name", context);
        string displayName = node.GetString("displayName", id);
        PartShape shape = ParseShape(RequireString(node, "shape", context), context);

        double dryMass = RequireDouble(node, "dryMass", context);
        double diameter = RequireDouble(node, "diameter", context);
        double length = RequireDouble(node, "length", context);
        double topDiameter = node.GetDouble("topDiameter", diameter);

        var modules = new List<PartModule>();
        PartThermal? thermal = null;

        foreach (ConfigNode moduleNode in node.ChildrenNamed("MODULE"))
        {
            PartModule module = ParseModule(moduleNode, context);
            modules.Add(module);
            if (module is ThermalModule thermalModule)
                thermal = thermalModule.Thermal;
        }

        string description = node.GetString("description", string.Empty);
        bool hasStackNodes = node.GetBool("stackNodes", true);
        var definition = new PartDefinition(id, displayName, shape, dryMass, diameter, length, topDiameter, thermal,
            description: description, hasStackNodes: hasStackNodes);
        foreach (PartModule module in modules)
            definition.With(module);

        return definition;
    }

    private static PartModule ParseModule(ConfigNode node, string context)
    {
        string name = RequireString(node, "name", context + " 的 MODULE").Trim().ToLowerInvariant();
        string moduleContext = $"{context} 的 MODULE '{name}'";

        switch (name)
        {
            case "engine":
                return new EngineModule(
                    RequireDouble(node, "thrust", moduleContext),
                    RequireDouble(node, "isp", moduleContext),
                    node.GetDouble("nozzleExitRadius", EngineModule.DefaultNozzleExitRadius),
                    node.GetDouble("nozzleAreaRatio", EngineModule.DefaultNozzleAreaRatio),
                    node.GetDouble("plumeLength", EngineModule.DefaultPlumeLength));

            case "decoupler":
                return new DecouplerModule(node.GetDouble("ejectionForce", 0.0));

            case "gimbal":
                return new GimbalModule(
                    RequireDouble(node, "rangeDegrees", moduleContext),
                    node.GetDouble("slewRateDegreesPerSecond", 20.0),
                    node.GetDouble("response", 12.0));

            case "tank":
            {
                double capacity = RequireDouble(node, "capacity", moduleContext);

                // 可选：按资源声明容量（cfg 里写 liquidHydrogen = ... / liquidOxygen = ...）。
                // 不写时按液氢液氧 1:6 拆总容量，兼容旧 cfg 与测试里 new TankModule(capacity) 的用法。
                var entries = new List<ResourceAmount>();
                foreach (KeyValuePair<string, string> pair in node.Values)
                {
                    if (!ResourceCatalog.TryParseConfigKey(pair.Key, out ResourceType type))
                        continue;
                    if (!double.TryParse(pair.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double mass) ||
                        mass < 0.0)
                    {
                        throw new InvalidDataException(
                            $"{moduleContext} 的资源 {pair.Key}='{pair.Value}' 不是有效的非负质量（kg）。");
                    }

                    entries.Add(new ResourceAmount(type, mass));
                }

                return entries.Count > 0
                    ? new TankModule(capacity, entries)
                    : new TankModule(capacity);
            }

            case "command":
                return new CommandModule(node.GetBool("crewed", true));

            case "battery":
                return new BatteryModule(RequireDouble(node, "capacity", moduleContext));

            case "reaction-wheel":
                return new ReactionWheelModule(
                    RequireDouble(node, "torque", moduleContext),
                    node.GetDouble("maxMomentum", 4_000.0),
                    node.GetDouble("powerDraw", 400.0));

            case "rcs":
                return new RcsModule(
                    RequireDouble(node, "torquePerAxis", moduleContext),
                    node.GetDouble("exhaustVelocity", 2_900.0),
                    node.GetDouble("armLength", 2.0));

            case "thermal":
                PartThermal fallback = PartThermal.Default;
                return new ThermalModule(new PartThermal
                {
                    Absorptivity = node.GetDouble("absorptivity", fallback.Absorptivity),
                    Emissivity = node.GetDouble("emissivity", fallback.Emissivity),
                    HeatCapacityJPerK = node.GetDouble("heatCapacityJPerK", fallback.HeatCapacityJPerK),
                    MaxSkinTemperatureK = node.GetDouble("maxSkinTemperatureK", fallback.MaxSkinTemperatureK),
                    AblatorMassKg = node.GetDouble("ablatorMassKg", fallback.AblatorMassKg),
                    AblationOnsetK = node.GetDouble("ablationOnsetK", fallback.AblationOnsetK),
                    AblationEnthalpyJPerKg = node.GetDouble("ablationEnthalpyJPerKg", fallback.AblationEnthalpyJPerKg),
                    ReferenceRadiusM = node.GetDouble("referenceRadiusM", fallback.ReferenceRadiusM),
                    ShieldedExposure = node.GetDouble("shieldedExposure", fallback.ShieldedExposure),
                    LateralExposure = node.GetDouble("lateralExposure", fallback.LateralExposure),
                    HeatedAreaFraction = node.GetDouble("heatedAreaFraction", fallback.HeatedAreaFraction),
                });

            default:
                throw new InvalidDataException($"{context}: 未知的 MODULE 类型 '{name}'。");
        }
    }

    private static PartShape ParseShape(string text, string context)
    {
        if (Enum.TryParse(text, ignoreCase: true, out PartShape shape))
            return shape;
        throw new InvalidDataException($"{context}: 未知的 shape '{text}'（可选 Cylinder/Cone/Ogive/FlatCylinder）。");
    }

    private static string RequireString(ConfigNode node, string key, string context)
    {
        string? value = node.GetString(key);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"{context} 缺少字段 '{key}'。");
        return value;
    }

    private static double RequireDouble(ConfigNode node, string key, string context)
    {
        double value = node.GetDouble(key);
        if (double.IsNaN(value) || double.IsInfinity(value))
            throw new InvalidDataException(
                $"{context} 缺少数值字段 '{key}'（或不是合法数字：'{node.GetString(key)}'）。");
        return value;
    }
}
