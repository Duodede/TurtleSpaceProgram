using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using TSP.Core.Data;
using TSP.Core.Numerics;

namespace TSP.Core.Parts;

/// <summary>部件连接到父部件的方式（对应 KSP 的根 / 堆叠节点 / 表面附着）。</summary>
public enum PartAttachKind
{
    /// <summary>根部件（第一个放下的部件）。</summary>
    Root,

    /// <summary>叠在父部件顶部节点上（本部件底面接父部件顶面）。</summary>
    StackTop,

    /// <summary>挂在父部件底部节点下（本部件顶面接父部件底面）。</summary>
    StackBottom,

    /// <summary>侧贴在父部件侧壁上（X/Z 有径向偏移，保持竖直）。</summary>
    Surface,
}

/// <summary>
/// 一个部件在载具树里的布局项。<see cref="X" />/<see cref="Y" />/<see cref="Z" /> 是部件**几何中心**
/// 相对根部件中心的偏移（米，船体坐标：+X 右、+Y 推力轴向前/上、+Z 背）。
/// <see cref="Stage" /> 是分级级号（0 = 最先触发；-1 = 按树自动推导，旧存档缺省）。
/// </summary>
public readonly record struct CraftPart(
    string PartId,
    int Parent,
    PartAttachKind Attach,
    double X,
    double Y,
    double Z,
    int Stage = -1,
    IReadOnlyList<ResourceAmount>? Resources = null,
    Quat Rotation = default,
    int SymmetryGroup = 0,
    int SymmetryIndex = 0,
    int SymmetryCount = 1)
{
    /// <summary>部件姿态（单位四元数；零值按 Identity 处理）。</summary>
    public Quat EffectiveRotation => Rotation.LengthSquared > 1e-12 ? Rotation : Quat.Identity;

    /// <summary>是否带对称组信息（SymmetryCount &gt; 1 且组号非零）。</summary>
    public bool IsSymmetryMember => SymmetryCount > 1 && SymmetryGroup != 0;
}

/// <summary>
/// 载具 craft 存档（KSP 风格 cfg 文本）：<c>SHIP { name = ... PART { part = ... parent = ... attach = ... x y z } }</c>。
/// VAB 保存/读取与启动时加载都用这一套，不依赖任何 UI 或渲染。
/// </summary>
public static class VesselCraftFile
{
    public static void Save(string path, string name, IReadOnlyList<CraftPart> parts)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(parts);

        var ship = new ConfigNode("SHIP");
        ship.Set("name", name);
        ship.Set("partCount", parts.Count);

        foreach (CraftPart part in parts)
        {
            var node = new ConfigNode("PART");
            node.Set("part", part.PartId);
            node.Set("parent", part.Parent);
            node.Set("attach", part.Attach.ToString());
            node.Set("x", part.X.ToString("0.######", CultureInfo.InvariantCulture));
            node.Set("y", part.Y.ToString("0.######", CultureInfo.InvariantCulture));
            node.Set("z", part.Z.ToString("0.######", CultureInfo.InvariantCulture));
            if (part.Stage >= 0)
                node.Set("stage", part.Stage);
            if (part.Rotation.LengthSquared > 1e-12)
            {
                Quat rotation = part.Rotation;
                node.Set("rot", string.Create(CultureInfo.InvariantCulture,
                    $"{rotation.X:0.#######} {rotation.Y:0.#######} {rotation.Z:0.#######} {rotation.W:0.#######}"));
            }
            if (part.IsSymmetryMember)
            {
                node.Set("symGroup", part.SymmetryGroup);
                node.Set("symIndex", part.SymmetryIndex);
                node.Set("symCount", part.SymmetryCount);
            }
            if (part.Resources is { Count: > 0 } resources)
            {
                foreach (ResourceAmount amount in resources)
                {
                    string key = ResourceCatalog.Get(amount.Type).Id;
                    node.Set(key, amount.Mass.ToString("0.######", CultureInfo.InvariantCulture));
                }
            }

            ship.Add(node);
        }

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(path, ship.ToText());
    }

    public static (string Name, List<CraftPart> Parts) Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"craft 文件不存在: '{path}'", path);

        ConfigNode ship = ConfigNode.LoadSingleFile(path);
        if (!string.Equals(ship.Name, "SHIP", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"'{path}' 顶层块应为 SHIP，实际是 {ship.Name}。");

        string name = ship.GetString("name", "Untitled");
        var parts = new List<CraftPart>();
        foreach (ConfigNode node in ship.ChildrenNamed("PART"))
        {
            string partId = node.GetString("part") ?? throw new InvalidDataException($"'{path}' 的 PART 缺少 part 字段。");
            int parent = node.GetInt("parent", -1);
            string attachText = node.GetString("attach", "root");
            if (!Enum.TryParse(attachText, ignoreCase: true, out PartAttachKind attach))
                throw new InvalidDataException($"'{path}' 的 PART '{partId}' 有未知 attach='{attachText}'。");

            List<ResourceAmount>? resources = null;
            foreach (ResourceDefinition definition in ResourceCatalog.All)
            {
                string? text = node.GetString(definition.Id) ?? node.GetString(definition.ConfigKey);
                if (text is null) continue;
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double mass))
                    throw new InvalidDataException($"'{path}' 的 PART '{partId}' 资源 {definition.Id}='{text}' 不是有效数值。");
                resources ??= new List<ResourceAmount>();
                resources.Add(new ResourceAmount(definition.Type, Math.Max(0.0, mass)));
            }

            Quat rotation = default;
            string? rotationText = node.GetString("rot");
            if (!string.IsNullOrWhiteSpace(rotationText))
            {
                string[] parts4 = rotationText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts4.Length != 4
                    || !double.TryParse(parts4[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double rx)
                    || !double.TryParse(parts4[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double ry)
                    || !double.TryParse(parts4[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double rz)
                    || !double.TryParse(parts4[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double rw))
                {
                    throw new InvalidDataException($"'{path}' 的 PART '{partId}' rot='{rotationText}' 不是有效四元数。");
                }

                var parsed = new Quat(rx, ry, rz, rw).Normalized;
                // 单位姿态还原成 default（与未写 rot 键的 CraftPart 记录相等语义一致；EffectiveRotation 仍视为 Identity）。
                bool isIdentity = Math.Abs(parsed.W) > 1.0 - 1e-9
                    && Math.Abs(parsed.X) < 1e-9 && Math.Abs(parsed.Y) < 1e-9 && Math.Abs(parsed.Z) < 1e-9;
                rotation = isIdentity ? default : parsed;
            }

            int symGroup = node.GetInt("symGroup", 0);
            int symIndex = node.GetInt("symIndex", 0);
            int symCount = node.GetInt("symCount", 1);
            bool hasSymmetry = symCount > 1 && symGroup != 0;
            if (!hasSymmetry)
            {
                symGroup = 0;
                symIndex = 0;
                symCount = 1;
            }

            parts.Add(new CraftPart(
                partId,
                parent,
                attach,
                node.GetDouble("x", 0.0),
                node.GetDouble("y", 0.0),
                node.GetDouble("z", 0.0),
                node.GetInt("stage", -1),
                resources,
                rotation,
                symGroup,
                symIndex,
                symCount));
        }

        return (name, parts);
    }

    public static VesselAssembly LoadAssembly(string path)
    {
        (string name, List<CraftPart> parts) = Load(path);
        return VesselAssembly.FromLayout(name, parts);
    }
}
