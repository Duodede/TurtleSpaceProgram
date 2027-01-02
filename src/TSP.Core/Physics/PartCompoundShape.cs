using System;
using System.Collections.Generic;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities.Memory;
using TSP.Core.Numerics;
using TSP.Core.Parts;

namespace TSP.Core.Physics;

/// <summary>
/// 把一艘装配体做成 Bepu 的**逐零件复合碰撞体**：每个零件一个形状（圆柱 / 扁圆柱 / 截锥凸包），
/// 相对湿质心定位。地面接触（<see cref="BepuContactWorld" />）与船-船碰撞
/// （<see cref="VesselCollisionWorld" />）共用这一份几何，保证"看到的每个部件都有自己的碰撞箱"。
/// </summary>
internal static class PartCompoundShape
{
    /// <summary>级间段空心罩的碰撞环分成多少块切向盒子。</summary>
    private const int InterstageSegments = 12;

    private static System.Numerics.Quaternion ToBepuQuaternion(in Quat orientation)
    {
        Quat q = orientation.LengthSquared > 1e-12 ? orientation.Normalized : Quat.Identity;
        return new System.Numerics.Quaternion((float)q.X, (float)q.Y, (float)q.Z, (float)q.W);
    }

    public static TypedIndex Build(
        BufferPool pool,
        Shapes shapes,
        VesselAssembly assembly,
        double propellantMass,
        Double3 centerOfMass)
        => BuildCore(pool, shapes, assembly, propellantMass, centerOfMass, interstageSegments: InterstageSegments, hullSegments: 12, interstageSolid: false);

    /// <summary>
    /// 按距离 LOD 构建动态刚体碰撞形状（docs/physics/0002 §2.5）：
    ///   LOD0 = 逐零件复合凸体（与 <see cref="Build" /> 相同）；
    ///   LOD1 = 简化复合体（凸包采样 12→6 边、级间段空心环改实体圆柱）；
    ///   LOD2 = 每根柱（同轴堆叠的一组零件）一个外接圆柱，整船最多几根。
    /// 形状都相对湿质心定位，切换时不改变刚体姿态/质心。
    /// </summary>
    public static TypedIndex BuildLod(
        BufferPool pool,
        Shapes shapes,
        VesselAssembly assembly,
        double propellantMass,
        Double3 centerOfMass,
        int lod)
    {
        if (lod <= 0)
            return Build(pool, shapes, assembly, propellantMass, centerOfMass);
        if (lod == 1)
            return BuildCore(pool, shapes, assembly, propellantMass, centerOfMass, interstageSegments: 6, hullSegments: 6, interstageSolid: true);
        return BuildColumnCylinders(pool, shapes, assembly, centerOfMass);
    }

    private static TypedIndex BuildColumnCylinders(
        BufferPool pool,
        Shapes shapes,
        VesselAssembly assembly,
        Double3 centerOfMass)
    {
        const double columnTolerance = 0.05;
        var columns = new List<(double X, double Z, double MinY, double MaxY, double MaxRadius, double Weight)>();

        foreach (PartInstance instance in assembly.Parts)
        {
            PartDefinition part = instance.Definition;
            double bottom = instance.BaseOffset;
            double top = instance.BaseOffset + part.Length;
            double radius = Math.Max(part.Diameter, part.TopDiameter) * 0.5;
            double weight = Math.Max(part.DryMass, 1.0);

            int found = -1;
            for (int i = 0; i < columns.Count; i++)
            {
                double dx = instance.OffsetX - columns[i].X;
                double dz = instance.OffsetZ - columns[i].Z;
                if (dx * dx + dz * dz <= columnTolerance * columnTolerance)
                {
                    found = i;
                    break;
                }
            }

            if (found < 0)
            {
                columns.Add((instance.OffsetX, instance.OffsetZ, bottom, top, radius, weight));
            }
            else
            {
                (double X, double Z, double MinY, double MaxY, double MaxRadius, double Weight) c = columns[found];
                c.MinY = Math.Min(c.MinY, bottom);
                c.MaxY = Math.Max(c.MaxY, top);
                c.MaxRadius = Math.Max(c.MaxRadius, radius);
                c.Weight += weight;
                columns[found] = c;
            }
        }

        var builder = new CompoundBuilder(pool, shapes, Math.Max(columns.Count, 1));
        try
        {
            foreach ((double x, double z, double minY, double maxY, double maxRadius, double weight) in columns)
            {
                double height = Math.Max(maxY - minY, 0.05);
                double centerY = (minY + maxY) * 0.5;
                var cylinder = new Cylinder((float)Math.Max(maxRadius, 0.05), (float)height);
                var pose = new RigidPose(
                    new Vector3((float)(x - centerOfMass.X), (float)(centerY - centerOfMass.Y), (float)(z - centerOfMass.Z)),
                    System.Numerics.Quaternion.Identity);
                builder.Add(cylinder, pose, (float)weight);
            }

            builder.BuildDynamicCompound(out Buffer<CompoundChild> children, out _, out _);
            return shapes.Add(new Compound(children));
        }
        finally
        {
            builder.Dispose();
        }
    }

    private static TypedIndex BuildCore(
        BufferPool pool,
        Shapes shapes,
        VesselAssembly assembly,
        double propellantMass,
        Double3 centerOfMass,
        int interstageSegments,
        int hullSegments,
        bool interstageSolid)
    {
        double totalCapacity = Math.Max(assembly.PropellantCapacity, 0.0);
        double prop = totalCapacity > 0.0 ? Math.Clamp(propellantMass, 0.0, totalCapacity) : 0.0;

        int initialCapacity = assembly.Parts.Count;
        foreach (PartInstance instance in assembly.Parts)
            if (instance.Definition.Shape == PartShape.Interstage)
                initialCapacity += interstageSolid ? 1 : interstageSegments;

        var builder = new CompoundBuilder(pool, shapes, initialCapacity);
        try
        {
            foreach (PartInstance instance in assembly.Parts)
            {
                PartDefinition part = instance.Definition;
                float bottomRadius = (float)(part.Diameter * 0.5);
                float topRadius = (float)(part.TopDiameter * 0.5);
                float length = (float)part.Length;
                // 刚体原点在**湿质心**：复合体里的每个零件都要减去完整三维质心（侧贴时 X/Z 非零），
                // 只减 Y 会让偏置载具的碰撞体相对画出来的模型横向错位。
                float offsetX = (float)(instance.OffsetX - centerOfMass.X);
                float centerY = (float)(instance.CenterOffset - centerOfMass.Y);
                float offsetZ = (float)(instance.OffsetZ - centerOfMass.Z);

                // 重量权重用零件当前湿质量：CompoundBuilder 的重心只用于校验/排序，
                // 实际刚体惯量由 BodyDescription 显式传入的 MassProperties 决定。
                float weight = (float)Math.Max(part.DryMass, 1.0);
                if (totalCapacity > 0.0 && prop > 0.0)
                {
                    double share = 0.0;
                    foreach (PartModule module in part.Modules)
                        if (module is TankModule tank) share += tank.Capacity;
                    weight += (float)(prop * (share / totalCapacity));
                }

                Quat orientation = instance.EffectiveOrientation;
                System.Numerics.Quaternion bepuRotation = ToBepuQuaternion(orientation);
                var pose = new RigidPose(
                    new Vector3(offsetX, centerY, offsetZ),
                    bepuRotation);

                if (part.Shape == PartShape.Interstage)
                {
                    // 空心薄壁圆柱：一圈切向薄盒子近似圆环，保持内部中空（发动机/别的船能从开口穿过去）。
                    float outerRadius = MathF.Max(bottomRadius, topRadius);
                    float innerRadius = (float)(part.InnerDiameter * 0.5);
                    if (interstageSolid || innerRadius <= 0.0f || innerRadius >= outerRadius)
                    {
                        var solid = new Cylinder(outerRadius, length);
                        builder.Add(solid, pose, weight);
                    }
                    else
                    {
                        int segments = Math.Max(3, interstageSegments);
                        float wallThickness = outerRadius - innerRadius;
                        float midRadius = (outerRadius + innerRadius) * 0.5f;
                        float tangentialWidth = 2f * midRadius * MathF.Sin(MathF.PI / segments) * 1.08f;
                        float segmentWeight = MathF.Max(weight / segments, 1f);
                        for (int s = 0; s < segments; s++)
                        {
                            float angle = MathF.Tau * (s + 0.5f) / segments;
                            float cx = MathF.Cos(angle) * midRadius;
                            float cz = MathF.Sin(angle) * midRadius;
                            var box = new Box(wallThickness, length, tangentialWidth);
                            // 圆环按零件姿态倾斜：局部偏移先旋转到船体系，盒子姿态 = 零件姿态 ⊗ 切向盒子朝向。
                            Double3 localOffset = orientation.Rotate(new Double3(cx, 0.0, cz));
                            Quat boxOrientation = orientation * Quat.FromAxisAngle(Double3.UnitY, -angle);
                            var boxPose = new RigidPose(
                                new Vector3(offsetX + (float)localOffset.X, centerY + (float)localOffset.Y,
                                    offsetZ + (float)localOffset.Z),
                                ToBepuQuaternion(boxOrientation));
                            builder.Add(box, boxPose, segmentWeight);
                        }
                    }
                }
                else if (part.Shape is PartShape.Cylinder or PartShape.FlatCylinder)
                {
                    float radius = MathF.Max(bottomRadius, topRadius);
                    var cylinder = new Cylinder(radius, length);
                    builder.Add(cylinder, pose, weight);
                }
                else
                {
                    // 截锥 / 卵形头锥：用两圈采样点的凸包，保留真实锥度。
                    int segments = Math.Max(3, hullSegments);
                    var points = new List<Vector3>(segments * 2);
                    float half = length * 0.5f;
                    for (int i = 0; i < segments; i++)
                    {
                        float angle = (float)(Math.Tau * i / segments);
                        float c = MathF.Cos(angle), s = MathF.Sin(angle);
                        points.Add(new Vector3(c * bottomRadius, -half, s * bottomRadius));
                        points.Add(new Vector3(c * topRadius, half, s * topRadius));
                    }

                    // ConvexHull 会把输入点集重新以 hullCenter 为局部原点：
                    // 必须把 hullCenter 加回 pose，否则碰撞体会比真实零件高/低几十厘米
                    // （截锥体积质心偏下，默认装配最低点会抬高约 0.37 m → 船整体陷进地面）。
                    var hull = new ConvexHull(points.ToArray(), pool, out Vector3 hullCenter);
                    // hullCenter 是零件局部坐标（零件中心为原点）：按姿态旋转后再加到船体系中心。
                    Double3 hullOffset = orientation.Rotate(new Double3(hullCenter.X, hullCenter.Y, hullCenter.Z));
                    var hullPose = new RigidPose(
                        new Vector3(offsetX + (float)hullOffset.X, centerY + (float)hullOffset.Y,
                            offsetZ + (float)hullOffset.Z),
                        bepuRotation);
                    builder.Add(hull, hullPose, weight);
                }
            }

            builder.BuildDynamicCompound(out Buffer<CompoundChild> children, out _, out _);
            var compound = new Compound(children);
            return shapes.Add(compound);
        }
        finally
        {
            builder.Dispose();
        }
    }

}
