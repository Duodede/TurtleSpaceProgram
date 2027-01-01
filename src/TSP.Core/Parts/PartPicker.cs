using System;
using TSP.Core.Numerics;

namespace TSP.Core.Parts;

/// <summary>
/// 飞行视图右键拾取单个部件：射线在**船体局部坐标**（装配体原点 = 船底中心，+Y 沿船轴）里
/// 与每个零件的轴向圆柱求交，取最近命中。
///
/// 画面上的零件都是竖直圆柱/圆锥（侧贴也不歪），用外接圆柱做拾取和视觉轮廓足够贴合；
/// 级间段罩按外径实心圆柱处理（点在罩子那圈上就命中它）。
/// </summary>
public static class PartPicker
{
    /// <summary>
    /// 返回 <paramref name="assembly" /> 中第一个被射线击中的零件下标（最近命中），没命中返回 -1。
    /// <paramref name="directionLocal" /> 不必归一化，内部会归一化，<paramref name="distance" /> 为世界距离（m）。
    /// </summary>
    public static int Pick(VesselAssembly assembly, Double3 originLocal, Double3 directionLocal, out double distance)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        distance = double.PositiveInfinity;

        double lengthSquared = directionLocal.LengthSquared;
        if (lengthSquared < 1e-24)
            return -1;

        Double3 direction = directionLocal / Math.Sqrt(lengthSquared);
        int bestPart = -1;
        double bestT = double.PositiveInfinity;

        for (int i = 0; i < assembly.Parts.Count; i++)
        {
            if (!TryIntersect(assembly.Parts[i], originLocal, direction, out double t))
                continue;
            if (t < bestT)
            {
                bestT = t;
                bestPart = i;
            }
        }

        if (bestPart >= 0)
            distance = bestT;
        return bestPart;
    }

    /// <summary>单件轴向圆柱（含上下端盖）的射线求交。</summary>
    public static bool TryIntersect(PartInstance part, Double3 origin, Double3 direction, out double t)
    {
        PartDefinition definition = part.Definition;
        double radius = Math.Max(definition.Diameter, definition.TopDiameter) * 0.5;
        double halfLength = definition.Length * 0.5;

        double px = origin.X - part.Position.X;
        double py = origin.Y - part.Position.Y;
        double pz = origin.Z - part.Position.Z;
        double dx = direction.X;
        double dy = direction.Y;
        double dz = direction.Z;

        double best = double.PositiveInfinity;

        // 侧面：xz 平面上的圆，取落在圆柱高度范围内的最小正根。
        double a = (dx * dx) + (dz * dz);
        if (a > 1e-18)
        {
            double b = (px * dx) + (pz * dz);
            double c = (px * px) + (pz * pz) - (radius * radius);
            double discriminant = (b * b) - (a * c);
            if (discriminant >= 0.0)
            {
                double root = Math.Sqrt(discriminant);
                double t1 = (-b - root) / a;
                double t2 = (-b + root) / a;
                if (t1 >= 0.0 && Math.Abs(py + (dy * t1)) <= halfLength + 1e-9)
                    best = Math.Min(best, t1);
                if (t2 >= 0.0 && Math.Abs(py + (dy * t2)) <= halfLength + 1e-9)
                    best = Math.Min(best, t2);
            }
        }

        // 上下端盖：平面 y = ±halfLength，落点必须在圆内。
        if (Math.Abs(dy) > 1e-12)
        {
            for (int cap = 0; cap < 2; cap++)
            {
                double planeY = cap == 0 ? halfLength : -halfLength;
                double tc = (planeY - py) / dy;
                if (tc < 0.0 || tc >= best)
                    continue;

                double x = px + (dx * tc);
                double z = pz + (dz * tc);
                if ((x * x) + (z * z) <= (radius * radius) + 1e-9)
                    best = tc;
            }
        }

        t = best;
        return !double.IsPositiveInfinity(best);
    }
}
