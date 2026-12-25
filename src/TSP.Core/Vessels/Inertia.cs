using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Parts;

namespace TSP.Core.Vessels;

/// <summary>
/// 转动惯量张量。体坐标系下取主轴对角形式：绕纵轴（Y，堆叠方向）一个值，
/// 绕横向两根轴（X / Z）另一个值——火箭近似轴对称，这个近似完全够用。
///
/// 为什么用对角形式而不是完整 3×3：单链堆叠的船体本身就是轴对称的，
/// 完整张量的非对角项算出来是 1e-12 量级；而完整张量需要做特征分解求逆，
/// 每步都要算一次。等真的做「并排助推器 + 机械臂」时再升级成完整矩阵。
///
/// 坐标约定（与导航球/姿态一致）：X = 右，Y = 前（推力轴 / 船头），Z = 背；右手系 X×Y=Z。
/// 所以绕 X = 俯仰（Pitch），绕 Y = 滚转（Roll），绕 Z = 偏航（Yaw）。
/// </summary>
public readonly struct InertiaTensor
{
    /// <summary>绕横向轴（X、Z）的转动惯量（kg·m²）。</summary>
    public readonly double Transverse;

    /// <summary>绕纵轴（Y）的转动惯量（kg·m²）。</summary>
    public readonly double Axial;

    public InertiaTensor(double transverse, double axial)
    {
        if (transverse < 0.0) throw new ArgumentOutOfRangeException(nameof(transverse));
        if (axial < 0.0) throw new ArgumentOutOfRangeException(nameof(axial));

        Transverse = transverse;
        Axial = axial;
    }

    public static readonly InertiaTensor Zero = new(0.0, 0.0);

    public bool IsPositive => Transverse > 0.0 && Axial > 0.0;

    /// <summary>I·ω。</summary>
    public Double3 Apply(Double3 angularVelocity) => new(
        angularVelocity.X * Transverse,
        angularVelocity.Y * Axial,
        angularVelocity.Z * Transverse);

    /// <summary>I⁻¹·τ。</summary>
    public Double3 InverseApply(Double3 torque) => new(
        torque.X / Transverse,
        torque.Y / Axial,
        torque.Z / Transverse);

    /// <summary>绕指定体轴的转动惯量（用于"给某个轴分配多少力矩"的估算）。</summary>
    public double About(int axis) => axis switch
    {
        1 => Axial,
        _ => Transverse,
    };

    /// <summary>
    /// 由装配体与当前推进剂装载量算惯量。
    ///
    /// 每个零件按实心圆柱处理：
    ///   绕自身纵轴    I = ½ m r²
    ///   绕自身横轴    I = m(3r² + L²)/12
    /// 再用平行轴定理把横轴惯量搬到全船质心：
    ///   I += m d²        （d 是零件中心到全船质心的轴向距离）
    ///
    /// 推进剂按各贮箱容量比例分摊到对应零件上——它装在箱子里，
    /// 所以质心会随加注量变化，这一点对姿态很重要（满油和空箱转起来完全两样）。
    /// </summary>
    public static InertiaTensor FromAssembly(VesselAssembly assembly, double propellantMass)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        if (propellantMass < 0.0) throw new ArgumentOutOfRangeException(nameof(propellantMass));
        if (assembly.Parts.Count == 0) return Zero;

        double capacity = Math.Max(assembly.PropellantCapacity, 0.0);
        double clampedPropellant = capacity > 0.0 ? Math.Min(propellantMass, capacity) : 0.0;

        // 第一遍：算含推进剂的总质量与质心高度
        double totalMass = 0.0;
        double moment = 0.0;
        IReadOnlyList<PartInstance> parts = assembly.Parts;

        for (int i = 0; i < parts.Count; i++)
        {
            PartInstance instance = parts[i];
            double mass = PartMass(instance, clampedPropellant, capacity);
            totalMass += mass;
            moment += mass * instance.CenterOffset;
        }

        if (totalMass <= 0.0) return Zero;

        double centerOfMass = moment / totalMass;

        // 第二遍：各零件的惯量
        double axial = 0.0;
        double transverse = 0.0;

        for (int i = 0; i < parts.Count; i++)
        {
            PartInstance instance = parts[i];
            double mass = PartMass(instance, clampedPropellant, capacity);
            if (mass <= 0.0) continue;

            double radius = Math.Max(instance.Definition.Diameter * 0.5, 1e-6);
            double length = Math.Max(instance.Definition.Length, 1e-6);

            axial += 0.5 * mass * radius * radius;
            transverse += mass * (3.0 * radius * radius + length * length) / 12.0;

            double offset = instance.CenterOffset - centerOfMass;
            transverse += mass * offset * offset;
        }

        return new InertiaTensor(transverse, axial);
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
        $"I(transverse={Transverse:F1}, axial={Axial:F1}) kg·m²";
}
