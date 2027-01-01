using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Physics;

namespace TSP.Core.Vessels;

/// <summary>
/// 着陆接触几何：把船体近似成一串圆环，取环上的点作为接触采样点。
///
/// 为什么不用“船底一个点”：火箭不是方块，倾覆时先着地的是侧壁。
/// 只测最底下一个点，船一旦歪了就会整截穿进地形；而给每个零件加三圈
/// （底、中、顶）采样点，既覆盖底部支撑，也能在倒下时被侧壁托住。
///
/// 这些点只参与碰撞，不参与渲染——渲染仍然用零件网格。
/// 两者都从同一个 <see cref="VesselAssembly"/> 生成，所以尺寸不会分家。
/// </summary>
public static class LandingGear
{
    /// <summary>每个圆环的采样点数。8 点足够让静置时的支撑多边形稳定。</summary>
    private const int RingPoints = 8;

    /// <summary>一个零件沿轴向取几圈。底/中/顶三圈能覆盖圆锥与圆柱的轮廓。</summary>
    private const int RingsPerPart = 3;

    /// <summary>
    /// 生成船体局部坐标（原点 = 质心）下的接触点。
    ///
    /// 局部坐标约定与姿态系统一致：+Y 是推力轴（向上），X 右、Z 前。
    /// 返回值里的 Y 已经减去质心高度，所以可以直接乘姿态旋转后加到世界位置上。
    /// </summary>
    public static Double3[] Build(VesselAssembly? assembly, double propellantMass = 0.0)
    {
        if (assembly is null || assembly.Parts.Count == 0)
        {
            // 测试用的“无装配体”飞船没有尺寸信息，退化成一个质点接触。
            return new[] { Double3.Zero };
        }

        var points = new List<Double3>(assembly.Parts.Count * RingsPerPart * RingPoints);
        // 接触点相对**当前湿质心**（含推进剂）的完整三维位置，与 MassProperties / Bepu / 姿态共用同一个原点。
        MassProperties wet = MassProperties.FromAssembly(assembly, propellantMass);
        double centerOfMass = wet.CenterOfMassHeight;
        double centerOfMassX = wet.CenterOfMassLocal.X;
        double centerOfMassZ = wet.CenterOfMassLocal.Z;

        for (int i = 0; i < assembly.Parts.Count; i++)
        {
            PartInstance instance = assembly.Parts[i];
            PartDefinition part = instance.Definition;
            Quat orientation = instance.EffectiveOrientation;
            Double3 axis = orientation.Rotate(Double3.UnitY);
            Double3 u = orientation.Rotate(Double3.UnitX);
            Double3 v = orientation.Rotate(Double3.UnitZ);

            for (int ring = 0; ring < RingsPerPart; ring++)
            {
                double t = RingsPerPart == 1 ? 0.0 : (double)ring / (RingsPerPart - 1);

                // 零件可能是倒锥（发动机），半径沿轴向线性变化。
                double radius = part.Diameter * 0.5 +
                                (part.TopDiameter * 0.5 - part.Diameter * 0.5) * t;
                if (radius <= 1e-6) continue;

                // 环心沿部件自身轴线取站；圆环在垂直于轴线的平面（u/v）里，倾斜部件也能正确贴地。
                Double3 ringCenter = instance.Position + (axis * ((t - 0.5) * part.Length));
                for (int k = 0; k < RingPoints; k++)
                {
                    double angle = System.Math.Tau * k / RingPoints;
                    Double3 point = ringCenter
                                    + (u * (System.Math.Cos(angle) * radius))
                                    + (v * (System.Math.Sin(angle) * radius));
                    points.Add(new Double3(
                        point.X - centerOfMassX,
                        point.Y - centerOfMass,
                        point.Z - centerOfMassZ));
                }
            }
        }

        return points.ToArray();
    }
}
