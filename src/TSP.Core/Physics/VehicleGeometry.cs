using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Parts;

namespace TSP.Core.Physics;

/// <summary>单个零件的物理/气动几何摘要。</summary>
public readonly struct PartGeometry
{
    /// <summary>零件中心距装配体原点的高度（m）。</summary>
    public readonly double CenterHeight;

    public readonly double BottomHeight;
    public readonly double Length;
    public readonly double BottomDiameter;
    public readonly double TopDiameter;
    public readonly double DryMass;

    /// <summary>轴向（沿船体 +Y）迎风投影面积（m²）。</summary>
    public readonly double AxialArea;

    /// <summary>侧向投影面积（m²）。</summary>
    public readonly double SideArea;

    public readonly PartShape Shape;

    public PartGeometry(double centerHeight, double bottomHeight, double length,
        double bottomDiameter, double topDiameter, double dryMass,
        double axialArea, double sideArea, PartShape shape)
    {
        CenterHeight = centerHeight;
        BottomHeight = bottomHeight;
        Length = length;
        BottomDiameter = bottomDiameter;
        TopDiameter = topDiameter;
        DryMass = dryMass;
        AxialArea = axialArea;
        SideArea = sideArea;
        Shape = shape;
    }
}

/// <summary>
/// 整船的物理几何：供碰撞体构造与未来的气动力模型使用。
/// 只依赖装配体与当前推进剂，不接触渲染层。
/// </summary>
public sealed class VehicleGeometry
{
    private VehicleGeometry(double length, double maxRadius, double referenceArea,
        double sideArea, double centerOfPressureHeight, double centerOfMassHeight,
        PartGeometry[] parts)
    {
        Length = length;
        MaxRadius = maxRadius;
        ReferenceArea = referenceArea;
        SideArea = sideArea;
        CenterOfPressureHeight = centerOfPressureHeight;
        CenterOfMassHeight = centerOfMassHeight;
        Parts = parts;
    }

    public double Length { get; }
    public double MaxRadius { get; }

    /// <summary>轴向参考面积（最大横截面积，m²）。</summary>
    public double ReferenceArea { get; }

    /// <summary>侧向投影面积总和（m²）。</summary>
    public double SideArea { get; }

    /// <summary>压心高度（自装配体原点起算，m）。第一版按侧面积加权零件中心。</summary>
    public double CenterOfPressureHeight { get; }

    /// <summary>压心相对湿质心的纵向偏移（m，正 = 质心之上/靠船头）。</summary>
    public double CenterOfPressureOffset => CenterOfPressureHeight - CenterOfMassHeight;

    public double CenterOfMassHeight { get; }

    public IReadOnlyList<PartGeometry> Parts { get; }

    /// <summary>外接半径（m），用于 CCD/步长估计与粗碰撞体。</summary>
    public double BoundingRadius => Parts.Count == 0 ? 0.0 : Math.Sqrt(MaxRadius * MaxRadius + Length * Length * 0.25);

    public static VehicleGeometry FromAssembly(VesselAssembly? assembly, double propellantMass = 0.0)
    {
        if (assembly is null || assembly.Parts.Count == 0)
            return new VehicleGeometry(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, Array.Empty<PartGeometry>());

        double totalCapacity = Math.Max(assembly.PropellantCapacity, 0.0);
        double prop = totalCapacity > 0.0 ? Math.Clamp(propellantMass, 0.0, totalCapacity) : 0.0;
        var parts = new List<PartGeometry>(assembly.Parts.Count);

        double maxRadius = 0.0;
        double maxArea = 0.0;
        double sideAreaTotal = 0.0;
        double cpMoment = 0.0;
        double length = 0.0;

        IReadOnlyList<PartInstance> assemblyParts = assembly.Parts;
        for (int i = 0; i < assemblyParts.Count; i++)
        {
            PartInstance instance = assemblyParts[i];
            PartDefinition d = instance.Definition;
            double bottomR = d.Diameter * 0.5;
            double topR = d.TopDiameter * 0.5;
            double rMax = Math.Max(bottomR, topR);
            double radiusNow = Math.Max(bottomR, topR);

            double axialArea = Math.PI * radiusNow * radiusNow;
            // 侧向投影：直径沿长度积分；圆柱为 D·L，截锥用平均直径。
            double sideArea = (d.Diameter + d.TopDiameter) * 0.5 * d.Length;

            parts.Add(new PartGeometry(
                centerHeight: instance.CenterOffset,
                bottomHeight: instance.BaseOffset,
                length: d.Length,
                bottomDiameter: d.Diameter,
                topDiameter: d.TopDiameter,
                dryMass: d.DryMass,
                axialArea: axialArea,
                sideArea: sideArea,
                shape: d.Shape));

            maxRadius = Math.Max(maxRadius, rMax);
            maxArea = Math.Max(maxArea, axialArea);
            sideAreaTotal += sideArea;
            cpMoment += sideArea * instance.CenterOffset;
            length = Math.Max(length, instance.BaseOffset + d.Length);
        }

        double cpHeight = sideAreaTotal > 0.0 ? cpMoment / sideAreaTotal : length * 0.5;
        double comHeight = MassProperties.FromAssembly(assembly, prop).CenterOfMassHeight;

        return new VehicleGeometry(length, maxRadius, maxArea, sideAreaTotal, cpHeight, comHeight, parts.ToArray());
    }
}
