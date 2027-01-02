using System;
using System.Collections.Generic;
using System.Text;

namespace TSP.Render;

/// <summary>
///     Visible contribution layers used by the AI verification tool. Support passes (shadows, probes, solver
///     volumes, …) are not layers: they are derived from the selected visible layers by <see cref="LayerFramePlan" />.
///     Values are stable bits; the string IDs live in <see cref="VerificationLayers.Catalog" />.
/// </summary>
[Flags]
public enum VerificationLayer : ulong
{
    None = 0,

    Sky = 1UL << 0,

    Terrain = 1UL << 1,

    Ocean = 1UL << 2,

    Clouds = 1UL << 3,

    Aurora = 1UL << 4,

    Vessel = 1UL << 5,

    Transparent = 1UL << 6,

    Plume = 1UL << 7,

    Plasma = 1UL << 8,

    Particles = 1UL << 9,

    Lines = 1UL << 10,

    Atmosphere = 1UL << 11,

    Bloom = 1UL << 12,

    Ui = 1UL << 13,

    All =
        Sky
        | Terrain
        | Ocean
        | Clouds
        | Aurora
        | Vessel
        | Transparent
        | Plume
        | Plasma
        | Particles
        | Lines
        | Atmosphere
        | Bloom
        | Ui,
}

/// <summary>One row of the authoritative layer catalog. <see cref="Id" /> is the CLI / manifest contract.</summary>
public sealed record VerificationLayerInfo(
    VerificationLayer Layer,
    string Id,
    string DisplayName,
    string Group,
    string Description,
    bool NeedsSource = false
);

/// <summary>
///     The single source of truth for verification layers. Docs teach <c>verify.cmd --list</c> instead of
///     duplicating this table, so adding a layer means adding one row here plus its pass gate and smoke test.
/// </summary>
public static class VerificationLayers
{
    public const string CatalogVersion = "1";

    public static readonly IReadOnlyList<VerificationLayerInfo> Catalog =
    [
        new(VerificationLayer.Sky, "sky", "天空", "世界", "天空 pass：星空、太阳盘与清屏底色；完整白天天空用 sky+atmosphere。"),
        new(VerificationLayer.Terrain, "terrain", "地形", "世界", "地形 patch 与远距天体球；海冰按陆地归这里。"),
        new(VerificationLayer.Ocean, "ocean", "海面", "世界", "独立的全屏解析海面 pass。"),
        new(VerificationLayer.Clouds, "clouds", "体积云", "世界", "体积云 pass（云上/云下分层随场景正常选择）。"),
        new(VerificationLayer.Aurora, "aurora", "极光", "世界", "极光 pass（云下层与云上层）。"),
        new(VerificationLayer.Vessel, "vessel", "船体与场景物体", "物体", "不透明/掩码场景几何：船体零件、VAB 房间与模型等非地形对象。"),
        new(VerificationLayer.Transparent, "transparent", "透明与折射", "物体", "透明材质与屏幕空间折射；没有不透明底时会浮在黑底上。"),
        new(VerificationLayer.Plume, "plume", "发动机尾焰", "特效", "发动机尾焰与喷口内发光（Waterfall 与求解器两条路径）。"),
        new(VerificationLayer.Plasma, "plasma", "再入等离子", "特效", "再入等离子：光晕、激波、拖尾与包覆；气流深度图是它的支撑 pass。"),
        new(VerificationLayer.Particles, "particles", "加色粒子", "特效", "普通加色粒子 billboard（水花、再入粒子等）。"),
        new(VerificationLayer.Lines, "lines", "屏幕空间线", "特效", "轨道线与地图/目标标记线；HUD 文字与图形属于 ui。"),
        new(VerificationLayer.Atmosphere, "atmosphere", "大气散射", "后期", "大气单次散射：天空散射与气透视；要作用在地形上用 terrain+atmosphere。"),
        new(VerificationLayer.Bloom, "bloom", "Bloom", "后期", "Bloom 光晕；没有高亮源时几乎全黑，要和 plume 等源层一起选。", NeedsSource: true),
        new(VerificationLayer.Ui, "ui", "界面", "界面", "ImGui overlay：HUD、面板、菜单与 VAB UI；只叠在黑底合成图上。"),
    ];

    private static readonly Dictionary<string, VerificationLayer> ById = BuildLookup();

    private static Dictionary<string, VerificationLayer> BuildLookup()
    {
        var lookup = new Dictionary<string, VerificationLayer>(StringComparer.OrdinalIgnoreCase);
        foreach (VerificationLayerInfo info in Catalog)
            lookup[info.Id] = info.Layer;
        lookup["all"] = VerificationLayer.All;
        return lookup;
    }

    public static bool TryParseId(string? id, out VerificationLayer layer)
    {
        layer = VerificationLayer.None;
        return !string.IsNullOrWhiteSpace(id) && ById.TryGetValue(id.Trim(), out layer);
    }

    public static string FormatMask(VerificationLayer mask)
    {
        if (mask == VerificationLayer.All)
            return "all";
        if (mask == VerificationLayer.None)
            return "none";

        var builder = new StringBuilder();
        foreach (VerificationLayerInfo info in Catalog)
        {
            if ((mask & info.Layer) == 0)
                continue;
            if (builder.Length > 0)
                builder.Append('+');
            builder.Append(info.Id);
        }
        return builder.Length > 0 ? builder.ToString() : mask.ToString();
    }

    public static string[] Ids(VerificationLayer mask)
    {
        var ids = new List<string>();
        foreach (VerificationLayerInfo info in Catalog)
        {
            if ((mask & info.Layer) != 0)
                ids.Add(info.Id);
        }
        return ids.ToArray();
    }

    public static string DescribeCatalog()
    {
        var builder = new StringBuilder();
        builder.AppendLine($"TSP verification layers (catalog v{CatalogVersion})");
        builder.AppendLine("IDs: comma = separate shots, '+' = union in one shot, '-' = exclude; write 'all' explicitly for the full frame.");
        string? group = null;
        foreach (VerificationLayerInfo info in Catalog)
        {
            if (!string.Equals(group, info.Group, StringComparison.Ordinal))
            {
                group = info.Group;
                builder.AppendLine();
                builder.AppendLine($"[{group}]");
            }
            string suffix = info.NeedsSource ? " (needs a source layer)" : "";
            builder.AppendLine($"  {info.Id,-12} {info.DisplayName}{suffix} — {info.Description}");
        }
        return builder.ToString();
    }

    public static string DescribeCatalogJson()
    {
        var builder = new StringBuilder();
        builder.Append("{\"catalogVersion\":\"").Append(CatalogVersion).Append("\",\"layers\":[");
        for (int i = 0; i < Catalog.Count; i++)
        {
            VerificationLayerInfo info = Catalog[i];
            if (i > 0)
                builder.Append(',');
            builder.Append("{\"id\":\"").Append(Escape(info.Id))
                .Append("\",\"name\":\"").Append(Escape(info.DisplayName))
                .Append("\",\"group\":\"").Append(Escape(info.Group))
                .Append("\",\"description\":\"").Append(Escape(info.Description))
                .Append("\",\"needsSource\":").Append(info.NeedsSource ? "true" : "false")
                .Append('}');
        }
        builder.Append("]}");
        return builder.ToString();
    }

    /// <summary>
    ///     Parses expressions such as <c>terrain+atmosphere</c> or <c>all-vessel-ui-lines</c>. Operators are evaluated
    ///     left to right; a leading operator, trailing operator, empty term or unknown ID is an error.
    /// </summary>
    public static bool TryParseExpression(string? text, out VerificationLayer mask, out string error)
    {
        mask = VerificationLayer.None;
        error = "";

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "layer expression is empty";
            return false;
        }

        string expression = text.Trim();
        int position = 0;
        bool firstTerm = true;

        while (position < expression.Length)
        {
            char operation = '+';
            if (!firstTerm)
            {
                char op = expression[position];
                if (op != '+' && op != '-')
                {
                    error = $"expected '+' or '-' at column {position + 1} in '{text}'";
                    return false;
                }
                operation = op;
                position++;
            }

            int start = position;
            while (position < expression.Length && expression[position] != '+' && expression[position] != '-')
                position++;

            string term = expression[start..position].Trim();
            if (term.Length == 0)
            {
                error = $"missing layer name at column {start + 1} in '{text}'";
                return false;
            }

            if (!TryParseId(term, out VerificationLayer layer))
            {
                error = $"unknown layer '{term}' (valid: all, {string.Join(", ", Ids(VerificationLayer.All))})";
                return false;
            }

            mask = firstTerm ? layer : operation == '+' ? mask | layer : mask & ~layer;
            firstTerm = false;
        }

        if (firstTerm)
        {
            error = "layer expression is empty";
            return false;
        }

        return true;
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
