using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using TSP.Core.Data;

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
    int Stage = -1);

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

            parts.Add(new CraftPart(
                partId,
                parent,
                attach,
                node.GetDouble("x", 0.0),
                node.GetDouble("y", 0.0),
                node.GetDouble("z", 0.0),
                node.GetInt("stage", -1)));
        }

        return (name, parts);
    }

    public static VesselAssembly LoadAssembly(string path)
    {
        (string name, List<CraftPart> parts) = Load(path);
        return VesselAssembly.FromLayout(name, parts);
    }
}
