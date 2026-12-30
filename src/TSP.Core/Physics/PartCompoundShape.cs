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
    public static TypedIndex Build(
        BufferPool pool,
        Shapes shapes,
        VesselAssembly assembly,
        double propellantMass,
        Double3 centerOfMass)
    {
        double totalCapacity = Math.Max(assembly.PropellantCapacity, 0.0);
        double prop = totalCapacity > 0.0 ? Math.Clamp(propellantMass, 0.0, totalCapacity) : 0.0;

        var builder = new CompoundBuilder(pool, shapes, assembly.Parts.Count);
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

                var pose = new RigidPose(
                    new Vector3(offsetX, centerY, offsetZ),
                    Quaternion.Identity);

                if (part.Shape is PartShape.Cylinder or PartShape.FlatCylinder)
                {
                    float radius = MathF.Max(bottomRadius, topRadius);
                    var cylinder = new Cylinder(radius, length);
                    builder.Add(cylinder, pose, weight);
                }
                else
                {
                    // 截锥 / 卵形头锥：用两圈采样点的凸包，保留真实锥度。
                    const int segments = 12;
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
                    var hullPose = new RigidPose(
                        new Vector3(offsetX + hullCenter.X, centerY + hullCenter.Y, offsetZ + hullCenter.Z),
                        Quaternion.Identity);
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
