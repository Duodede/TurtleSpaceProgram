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

    /// <summary>零件几何中心在船体横向的偏移（米，相对整船最低点轴线；侧贴非零）。</summary>
    public readonly double OffsetX;
    public readonly double OffsetZ;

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

    /// <summary>零件是否带发动机模块（底部阻力的喷流遮蔽按发动机零件算）。</summary>
    public readonly bool HasEngine;

    public PartGeometry(double centerHeight, double bottomHeight, double length,
        double bottomDiameter, double topDiameter, double dryMass,
        double axialArea, double sideArea, PartShape shape,
        double offsetX = 0.0, double offsetZ = 0.0, bool hasEngine = false)
    {
        CenterHeight = centerHeight;
        OffsetX = offsetX;
        OffsetZ = offsetZ;
        BottomHeight = bottomHeight;
        Length = length;
        BottomDiameter = bottomDiameter;
        TopDiameter = topDiameter;
        DryMass = dryMass;
        AxialArea = axialArea;
        SideArea = sideArea;
        Shape = shape;
        HasEngine = hasEngine;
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
        PartGeometry[] parts, int[] axialOrder, int topPartIndex, int bottomPartIndex,
        int[][] columns)
    {
        Length = length;
        MaxRadius = maxRadius;
        ReferenceArea = referenceArea;
        SideArea = sideArea;
        CenterOfPressureHeight = centerOfPressureHeight;
        CenterOfMassHeight = centerOfMassHeight;
        Parts = parts;
        AxialOrder = axialOrder;
        TopPartIndex = topPartIndex;
        BottomPartIndex = bottomPartIndex;
        Columns = columns;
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

    /// <summary>
    /// 零件下标按中心高度从下到上的顺序。VAB 的部件树里零件顺序是放置顺序（根可能在任何位置），
    /// 轴向气动/热计算不能假设 <see cref="Parts" /> 已经按高度排好。
    /// </summary>
    public int[] AxialOrder { get; }

    /// <summary>最靠船头（最高顶点）的零件下标（原数组 <see cref="Parts" /> 中的下标）。</summary>
    public int TopPartIndex { get; }

    /// <summary>最靠船尾（最低底面）的零件下标。</summary>
    public int BottomPartIndex { get; }

    /// <summary>
    /// 轴向"柱"（同一 X/Z 轴线上堆叠的零件，从下到上）。VAB 树里侧贴助推器各自成柱：
    /// 轴向阻力/台阶/波阻按柱分别计算，才能反映自制载具实际有几根并排的筒体。
    /// </summary>
    public IReadOnlyList<int[]> Columns { get; }

    /// <summary>外接半径（m），用于 CCD/步长估计与粗碰撞体。</summary>
    public double BoundingRadius => Parts.Count == 0 ? 0.0 : Math.Sqrt(MaxRadius * MaxRadius + Length * Length * 0.25);

    public static VehicleGeometry FromAssembly(VesselAssembly? assembly, double propellantMass = 0.0)
    {
        if (assembly is null || assembly.Parts.Count == 0)
            return new VehicleGeometry(0.0, 0.0, 0.0, 0.0, 0.0, 0.0,
                Array.Empty<PartGeometry>(), Array.Empty<int>(), -1, -1, Array.Empty<int[]>());

        double totalCapacity = Math.Max(assembly.PropellantCapacity, 0.0);
        double prop = totalCapacity > 0.0 ? Math.Clamp(propellantMass, 0.0, totalCapacity) : 0.0;
        var parts = new List<PartGeometry>(assembly.Parts.Count);

        double maxRadius = 0.0;
        double sideAreaTotal = 0.0;
        double length = 0.0;
        int topPartIndex = 0;
        int bottomPartIndex = 0;
        double topExtent = double.NegativeInfinity;
        double bottomExtent = double.PositiveInfinity;

        IReadOnlyList<PartInstance> assemblyParts = assembly.Parts;
        for (int i = 0; i < assemblyParts.Count; i++)
        {
            PartInstance instance = assemblyParts[i];
            PartDefinition d = instance.Definition;
            // 级间段罩只是包在发动机外面的壳：不计入轴向气动/热几何（否则会和发动机在同一轴向区间重叠，
            // 破坏"柱"的堆叠假设）；它的碰撞与渲染各自按空心圆柱处理。
            if (d.Shape == PartShape.Interstage) continue;
            double bottomR = d.Diameter * 0.5;
            double topR = d.TopDiameter * 0.5;
            double rMax = Math.Max(bottomR, topR);
            double radiusNow = Math.Max(bottomR, topR);

            double axialArea = Math.PI * radiusNow * radiusNow;
            // 侧向投影：直径沿长度积分；圆柱为 D·L，截锥用平均直径。
            double sideArea = (d.Diameter + d.TopDiameter) * 0.5 * d.Length;
            bool hasEngine = false;
            foreach (PartModule module in d.Modules)
                if (module is EngineModule)
                {
                    hasEngine = true;
                    break;
                }

            parts.Add(new PartGeometry(
                centerHeight: instance.CenterOffset,
                bottomHeight: instance.BaseOffset,
                length: d.Length,
                bottomDiameter: d.Diameter,
                topDiameter: d.TopDiameter,
                dryMass: d.DryMass,
                axialArea: axialArea,
                sideArea: sideArea,
                shape: d.Shape,
                offsetX: instance.OffsetX,
                offsetZ: instance.OffsetZ,
                hasEngine: hasEngine));

            maxRadius = Math.Max(maxRadius, rMax);
            sideAreaTotal += sideArea;
            double top = instance.BaseOffset + d.Length;
            length = Math.Max(length, top);
            if (top > topExtent)
            {
                topExtent = top;
                topPartIndex = i;
            }

            if (instance.BaseOffset < bottomExtent)
            {
                bottomExtent = instance.BaseOffset;
                bottomPartIndex = i;
            }
        }

        var axialOrder = new int[parts.Count];
        for (int i = 0; i < axialOrder.Length; i++) axialOrder[i] = i;
        Array.Sort(axialOrder, (a, b) =>
        {
            int cmp = parts[a].CenterHeight.CompareTo(parts[b].CenterHeight);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        // 按水平位置把零件分"柱"：同轴堆叠的属于同一根，侧贴助推器各自成柱。
        const double columnTolerance = 0.05;
        var columnLists = new List<List<int>>();
        for (int i = 0; i < parts.Count; i++)
        {
            List<int>? found = null;
            foreach (List<int> column in columnLists)
            {
                int first = column[0];
                double dx = parts[i].OffsetX - parts[first].OffsetX;
                double dz = parts[i].OffsetZ - parts[first].OffsetZ;
                if ((dx * dx) + (dz * dz) <= columnTolerance * columnTolerance)
                {
                    found = column;
                    break;
                }
            }

            if (found is null)
            {
                found = new List<int>();
                columnLists.Add(found);
            }

            found.Add(i);
        }

        var columns = new List<int[]>(columnLists.Count);
        double referenceArea = 0.0;
        foreach (List<int> column in columnLists)
        {
            column.Sort((a, b) =>
            {
                int cmp = parts[a].CenterHeight.CompareTo(parts[b].CenterHeight);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
            columns.Add(column.ToArray());

            double columnRadius = 0.0;
            foreach (int index in column)
            {
                PartGeometry part = parts[index];
                columnRadius = Math.Max(columnRadius, Math.Max(part.BottomDiameter, part.TopDiameter) * 0.5);
            }

            referenceArea += Math.PI * columnRadius * columnRadius;
        }

        // 线性法向力的压心：先求每根柱按侧面积的压心，再按柱最大横截面积加权
        // （与 ShapeAerodynamics 的法向力分布同一口径；单柱时退化为侧面积形心）。
        double cpMoment = 0.0;
        foreach (int[] column in columns)
        {
            double columnSideArea = 0.0;
            double columnMoment = 0.0;
            for (int k = 0; k < column.Length; k++)
            {
                PartGeometry part = parts[column[k]];
                columnSideArea += part.SideArea;
                columnMoment += part.SideArea * part.CenterHeight;
            }

            double columnCp = columnSideArea > 1e-12
                ? columnMoment / columnSideArea
                : parts[column[0]].CenterHeight;
            double columnRadius = 0.0;
            for (int k = 0; k < column.Length; k++)
            {
                PartGeometry part = parts[column[k]];
                columnRadius = Math.Max(columnRadius, Math.Max(part.BottomDiameter, part.TopDiameter) * 0.5);
            }

            cpMoment += columnCp * Math.PI * columnRadius * columnRadius;
        }

        double cpHeight = referenceArea > 1e-12 ? cpMoment / referenceArea : length * 0.5;
        double comHeight = MassProperties.FromAssembly(assembly, prop).CenterOfMassHeight;

        return new VehicleGeometry(length, maxRadius, referenceArea, sideAreaTotal, cpHeight, comHeight,
            parts.ToArray(), axialOrder, topPartIndex, bottomPartIndex, columns.ToArray());
    }
}
