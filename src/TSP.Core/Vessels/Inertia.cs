using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Parts;

namespace TSP.Core.Vessels;

/// <summary>
/// 转动惯量张量（体坐标系，完整 3×3 对称矩阵）。
///
/// 单链轴对称船的非对角项为 0、X/Z 两个横向惯量相等，旧的"横轴一个值 + 纵轴一个值"
/// 近似完全够用；但 VAB 允许侧贴助推器后，绕 X 与绕 Z 的惯量会明显不同，
/// 偏置还会产生非对角项（Ixy / Ixz / Iyz）。这里按每个零件（实心圆柱）用平行轴定理
/// 直接累加完整张量，再求逆矩阵得到 I⁻¹。
///
/// 坐标约定（与导航球/姿态一致）：X = 右，Y = 前（推力轴 / 船头），Z = 背；右手系 X×Y=Z。
/// 所以绕 X = 俯仰（Pitch），绕 Y = 滚转（Roll），绕 Z = 偏航（Yaw）。
/// </summary>
public readonly struct InertiaTensor
{
    // 体轴系下的对称张量分量：矩阵 [[XX, XY, XZ], [XY, YY, YZ], [XZ, YZ, ZZ]]。
    public readonly double XX;
    public readonly double YY;
    public readonly double ZZ;
    public readonly double XY;
    public readonly double XZ;
    public readonly double YZ;

    /// <summary>兼容旧构造：横轴对称（X = Z = transverse）、纵轴 axial、无非对角项。</summary>
    public InertiaTensor(double transverse, double axial)
        : this(transverse, axial, transverse, 0.0, 0.0, 0.0)
    {
    }

    /// <summary>完整张量构造。</summary>
    public InertiaTensor(double xx, double yy, double zz, double xy, double xz, double yz)
    {
        if (xx < 0.0 || yy < 0.0 || zz < 0.0)
            throw new ArgumentOutOfRangeException(nameof(xx), "惯量对角项不能为负。");

        XX = xx;
        YY = yy;
        ZZ = zz;
        XY = xy;
        XZ = xz;
        YZ = yz;
    }

    public static readonly InertiaTensor Zero = new(0.0, 0.0);

    /// <summary>横轴惯量的旧口径（X/Z 平均），供显示与旧代码使用；物理积分请用完整张量。</summary>
    public double Transverse => (XX + ZZ) * 0.5;

    /// <summary>纵轴（滚转轴）惯量。</summary>
    public double Axial => YY;

    /// <summary>三轴对角惯量（X, Y, Z）。</summary>
    public Double3 AxisMoments => new(XX, YY, ZZ);

    public bool IsPositive
    {
        get
        {
            if (!double.IsFinite(XX) || !double.IsFinite(YY) || !double.IsFinite(ZZ) ||
                !double.IsFinite(XY) || !double.IsFinite(XZ) || !double.IsFinite(YZ))
                return false;

            // 对称正定判据：三个顺序主子式 > 0。
            if (XX <= 0.0) return false;
            double minor2 = (XX * YY) - (XY * XY);
            if (minor2 <= 0.0) return false;
            return Determinant > 0.0;
        }
    }

    public double Determinant =>
        (XX * ((YY * ZZ) - (YZ * YZ)))
        - (XY * ((XY * ZZ) - (YZ * XZ)))
        + (XZ * ((XY * YZ) - (YY * XZ)));

    /// <summary>I·ω。</summary>
    public Double3 Apply(Double3 angularVelocity)
    {
        double x = angularVelocity.X;
        double y = angularVelocity.Y;
        double z = angularVelocity.Z;
        return new Double3(
            (XX * x) + (XY * y) + (XZ * z),
            (XY * x) + (YY * y) + (YZ * z),
            (XZ * x) + (YZ * y) + (ZZ * z));
    }

    /// <summary>I⁻¹·τ。</summary>
    public Double3 InverseApply(Double3 torque)
    {
        if (!InverseMatrix(out double xx, out double xy, out double xz,
                out double yy, out double yz, out double zz))
            return Double3.Zero;

        double x = torque.X;
        double y = torque.Y;
        double z = torque.Z;
        return new Double3(
            (xx * x) + (xy * y) + (xz * z),
            (xy * x) + (yy * y) + (yz * z),
            (xz * x) + (yz * y) + (zz * z));
    }

    /// <summary>对称逆矩阵的六个独立分量（XX, XY, XZ, YY, YZ, ZZ）；退化时返回 false。</summary>
    public bool InverseMatrix(
        out double xx, out double xy, out double xz,
        out double yy, out double yz, out double zz)
    {
        xx = xy = xz = yy = yz = zz = 0.0;
        double det = Determinant;
        if (!double.IsFinite(det) || Math.Abs(det) <= 1e-18)
            return false;

        double inv = 1.0 / det;
        xx = ((YY * ZZ) - (YZ * YZ)) * inv;
        yy = ((XX * ZZ) - (XZ * XZ)) * inv;
        zz = ((XX * YY) - (XY * XY)) * inv;
        xy = ((XZ * YZ) - (XY * ZZ)) * inv;
        xz = ((XY * YZ) - (XZ * YY)) * inv;
        yz = ((XY * XZ) - (XX * YZ)) * inv;
        return true;
    }

    /// <summary>绕指定体轴的转动惯量（用于"给某个轴分配多少力矩"的估算）。</summary>
    public double About(int axis) => axis switch
    {
        0 => XX,
        1 => YY,
        2 => ZZ,
        _ => Transverse,
    };

    /// <summary>
    /// 由装配体与当前推进剂装载量算惯量。
    ///
    /// 每个零件按实心圆柱处理：
    ///   绕自身纵轴    I = ½ m r²
    ///   绕自身横轴    I = m(3r² + L²)/12
    /// 再用平行轴定理把每个零件搬到全船湿质心（三维偏移，含侧贴 X/Z）并累加完整 3×3 张量。
    ///
    /// 推进剂按各贮箱容量比例分摊到对应零件上——它装在箱子里，
    /// 所以质心与惯量会随加注量变化（满油和空箱转起来完全两样）。
    /// </summary>
    public static InertiaTensor FromAssembly(VesselAssembly assembly, double propellantMass)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        if (propellantMass < 0.0) throw new ArgumentOutOfRangeException(nameof(propellantMass));
        if (assembly.Parts.Count == 0) return Zero;

        double capacity = Math.Max(assembly.PropellantCapacity, 0.0);
        double clampedPropellant = capacity > 0.0 ? Math.Min(propellantMass, capacity) : 0.0;

        // 第一遍：算含推进剂的总质量与三维质心（侧贴部件会让质心偏离中轴）。
        double totalMass = 0.0;
        double momentX = 0.0;
        double momentY = 0.0;
        double momentZ = 0.0;
        IReadOnlyList<PartInstance> parts = assembly.Parts;

        for (int i = 0; i < parts.Count; i++)
        {
            PartInstance instance = parts[i];
            double mass = PartMass(instance, clampedPropellant, capacity);
            totalMass += mass;
            momentX += mass * instance.OffsetX;
            momentY += mass * instance.CenterOffset;
            momentZ += mass * instance.OffsetZ;
        }

        if (totalMass <= 0.0) return Zero;

        double centerX = momentX / totalMass;
        double centerY = momentY / totalMass;
        double centerZ = momentZ / totalMass;

        // 第二遍：每件绕自身质心的惯量 + 平行轴项，按完整张量累加。
        double ixx = 0.0, iyy = 0.0, izz = 0.0;
        double ixy = 0.0, ixz = 0.0, iyz = 0.0;

        for (int i = 0; i < parts.Count; i++)
        {
            PartInstance instance = parts[i];
            double mass = PartMass(instance, clampedPropellant, capacity);
            if (mass <= 0.0) continue;

            double radius = Math.Max(instance.Definition.Diameter * 0.5, 1e-6);
            double length = Math.Max(instance.Definition.Length, 1e-6);
            double ownAxial = 0.5 * mass * radius * radius;
            double ownTransverse = mass * ((3.0 * radius * radius) + (length * length)) / 12.0;

            double dx = instance.OffsetX - centerX;
            double dy = instance.CenterOffset - centerY;
            double dz = instance.OffsetZ - centerZ;

            // 自身惯量张量按部件姿态旋转：I = It·1 + (Ia − It)·a aᵀ（a = 姿态后的局部 +Y）。
            Quat orientation = instance.EffectiveOrientation;
            Double3 axis = orientation.Rotate(Double3.UnitY);
            double axialDelta = ownAxial - ownTransverse;
            double ownXX = ownTransverse + (axialDelta * axis.X * axis.X);
            double ownYY = ownTransverse + (axialDelta * axis.Y * axis.Y);
            double ownZZ = ownTransverse + (axialDelta * axis.Z * axis.Z);
            double ownXY = axialDelta * axis.X * axis.Y;
            double ownXZ = axialDelta * axis.X * axis.Z;
            double ownYZ = axialDelta * axis.Y * axis.Z;

            ixx += ownXX + (mass * ((dy * dy) + (dz * dz)));
            iyy += ownYY + (mass * ((dx * dx) + (dz * dz)));
            izz += ownZZ + (mass * ((dx * dx) + (dy * dy)));

            ixy += ownXY - (mass * dx * dy);
            ixz += ownXZ - (mass * dx * dz);
            iyz += ownYZ - (mass * dy * dz);
        }

        return new InertiaTensor(ixx, iyy, izz, ixy, ixz, iyz);
    }

    /// <summary>零件质量 = 干重 + 该零件上贮箱分到的推进剂。</summary>
    private static double PartMass(PartInstance instance, double propellantMass, double totalCapacity)
    {
        double mass = instance.Definition.DryMass;

        if (totalCapacity > 0.0 && propellantMass > 0.0)
        {
            double share = 0.0;
            IReadOnlyList<PartModule> modules = instance.Definition.Modules;
            for (int i = 0; i < modules.Count; i++)
                if (modules[i] is TankModule tank) share += tank.Capacity;

            mass += propellantMass * (share / totalCapacity);
        }

        return mass;
    }

    public override string ToString() =>
        $"I(xx={XX:F0}, yy={YY:F0}, zz={ZZ:F0}, xy={XY:F0}, xz={XZ:F0}, yz={YZ:F0}) kg·m²";
}
