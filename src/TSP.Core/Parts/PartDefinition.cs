using System;
using System.Collections.Generic;
using TSP.Core.Numerics;

namespace TSP.Core.Parts;

/// <summary>零件的几何外形。形状只影响渲染，不影响物理。</summary>
public enum PartShape
{
    /// <summary>圆柱（上下同径）。</summary>
    Cylinder,

    /// <summary>截头锥（上径 ≠ 下径），发动机喷管用它。</summary>
    Cone,

    /// <summary>头锥 / 整流罩（切线卵形，底大顶尖），装在最顶端。</summary>
    Ogive,

    /// <summary>扁圆柱，控制模块 / 电池这类短粗件用它。</summary>
    FlatCylinder,

    /// <summary>内部空心的薄壁圆柱（级间段罩）：外径 = <see cref="PartDefinition.Diameter" />，内径 = <see cref="PartDefinition.InnerDiameter" />。</summary>
    Interstage,
}

/// <summary>
/// 零件定义：质量、几何、模块。不可变，可共享。
///
/// 几何长度沿 +Y。装配体把零件从下往上叠，所以 <see cref="Length"/>
/// 直接决定堆叠高度，不需要额外偏移。
/// </summary>
public sealed class PartDefinition
{
    private readonly List<PartModule> _modules = new();

    public PartDefinition(
        string id,
        string displayName,
        PartShape shape,
        double dryMass,
        double diameter,
        double length,
        double topDiameter = 0.0,
        PartThermal? thermal = null,
        double innerDiameter = 0.0,
        string description = "",
        bool hasStackNodes = true)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("零件必须有 Id。", nameof(id));
        if (dryMass < 0.0) throw new ArgumentOutOfRangeException(nameof(dryMass));
        if (diameter <= 0.0) throw new ArgumentOutOfRangeException(nameof(diameter));
        if (length <= 0.0) throw new ArgumentOutOfRangeException(nameof(length));
        if (innerDiameter < 0.0 || innerDiameter >= diameter)
            throw new ArgumentOutOfRangeException(nameof(innerDiameter));

        Id = id;
        DisplayName = displayName;
        Shape = shape;
        DryMass = dryMass;
        Diameter = diameter;
        Length = length;
        TopDiameter = topDiameter > 0.0 ? topDiameter : diameter;
        InnerDiameter = innerDiameter;
        Thermal = thermal ?? PartThermal.Default;
        Description = description ?? string.Empty;
        HasStackNodes = hasStackNodes;
    }

    public string Id { get; }

    public string DisplayName { get; }

    public PartShape Shape { get; }

    /// <summary>干质量（kg）。</summary>
    public double DryMass { get; }

    /// <summary>底部直径（m）。</summary>
    public double Diameter { get; }

    /// <summary>顶部直径（m）。圆锥件与底部不同。</summary>
    public double TopDiameter { get; }

    /// <summary>空心件（<see cref="PartShape.Interstage" />）的内径（m）；非空心件为 0。</summary>
    public double InnerDiameter { get; }

    /// <summary>沿轴向长度（m）。</summary>
    public double Length { get; }

    /// <summary>再入热模型使用的气动热/热防护参数（默认普通金属件）。</summary>
    public PartThermal Thermal { get; }

    /// <summary>零件简介（cfg 的 <c>description</c>，纯英文 ASCII；VAB 零件信息框显示）。</summary>
    public string Description { get; }

    /// <summary>是否有顶/底堆叠连接节点（cfg 的 <c>stackNodes = false</c> 表示无节点，如侧向分离器，只能侧贴）。</summary>
    public bool HasStackNodes { get; }

    public IReadOnlyList<PartModule> Modules => _modules;

    /// <summary>挂载一个功能模块，返回自身以便链式书写。</summary>
    public PartDefinition With(PartModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        _modules.Add(module);
        return this;
    }

    /// <summary>渲染用颜色。现阶段按模块类型给个区分色，等有贴图再替换。</summary>
    public Float3 Color => Shape switch
    {
        PartShape.Cone => new Float3(0.92f, 0.52f, 0.24f),        // 发动机：橙铜
        PartShape.Ogive => new Float3(0.87f, 0.88f, 0.88f),       // 头锥：陶瓷白
        PartShape.FlatCylinder => new Float3(0.72f, 0.78f, 0.86f), // 控制模块：冷灰
        PartShape.Interstage => new Float3(0.34f, 0.36f, 0.40f),  // 级间段罩：深灰金属
        _ => new Float3(0.86f, 0.87f, 0.89f),                      // 贮箱：浅灰白
    };

    public override string ToString() =>
        $"{Id} m={DryMass:F0}kg ⌀{Diameter:F1}m×{Length:F1}m";
}
