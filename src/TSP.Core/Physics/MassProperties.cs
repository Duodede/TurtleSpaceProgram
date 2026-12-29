using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Vessels;

namespace TSP.Core.Physics;

/// <summary>
/// 刚体的质量属性：湿质量、湿质心位置、体坐标系惯量。
///
/// 这是唯一的权威来源：姿态积分、Bepu 刚体、落点放置、接触采样和空气动力学几何
/// 都必须读同一份数据。质心用船体局部坐标的完整三维位置（侧贴部件会把质心拉离中轴）；
/// <see cref="CenterOfMassHeight" /> 保留为 Y 分量，供轴对称的旧物理模型使用。
/// </summary>
public readonly struct MassProperties
{
    /// <summary>总质量（干重 + 当前推进剂，kg）。</summary>
    public readonly double Mass;

    /// <summary>湿质心距装配体原点的高度（m，Y 分量）。</summary>
    public readonly double CenterOfMassHeight;

    /// <summary>湿质心在船体局部坐标里的位置（x 右、y 上、z 背，原点 = 整船最低点轴线处）。</summary>
    public readonly Double3 CenterOfMassLocal;

    /// <summary>绕当前湿质心的体轴惯量（X/Z 横向取平均，Y 轴向）。</summary>
    public readonly InertiaTensor Inertia;

    public MassProperties(double mass, double centerOfMassHeight, InertiaTensor inertia)
        : this(mass, new Double3(0.0, centerOfMassHeight, 0.0), inertia)
    {
    }

    public MassProperties(double mass, Double3 centerOfMassLocal, InertiaTensor inertia)
    {
        Mass = mass;
        CenterOfMassLocal = centerOfMassLocal;
        CenterOfMassHeight = centerOfMassLocal.Y;
        Inertia = inertia;
    }

    public bool IsValid => Mass > 0.0 && double.IsFinite(Mass);

    /// <summary>由装配体与当前推进剂装载量计算质量属性。</summary>
    public static MassProperties FromAssembly(VesselAssembly assembly, double propellantMass)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        double dry = Math.Max(assembly.DryMass, 0.0);
        double capacity = Math.Max(assembly.PropellantCapacity, 0.0);
        double prop = propellantMass <= 0.0 ? 0.0 : (capacity > 0.0 ? Math.Min(propellantMass, capacity) : 0.0);

        double mass = dry + prop;
        if (mass <= 0.0)
            return new MassProperties(0.0, 0.0, InertiaTensor.Zero);

        double momentX = 0.0;
        double momentY = 0.0;
        double momentZ = 0.0;
        double totalCapacity = Math.Max(assembly.PropellantCapacity, 0.0);

        IReadOnlyList<PartInstance> parts = assembly.Parts;
        for (int i = 0; i < parts.Count; i++)
        {
            PartInstance instance = parts[i];
            double partMass = instance.Definition.DryMass;
            if (totalCapacity > 0.0 && prop > 0.0)
            {
                double share = 0.0;
                IReadOnlyList<PartModule> modules = instance.Definition.Modules;
                for (int m = 0; m < modules.Count; m++)
                    if (modules[m] is TankModule tank) share += tank.Capacity;

                partMass += prop * (share / totalCapacity);
            }

            momentX += partMass * instance.OffsetX;
            momentY += partMass * instance.CenterOffset;
            momentZ += partMass * instance.OffsetZ;
        }

        var centerOfMass = new Double3(momentX / mass, momentY / mass, momentZ / mass);
        InertiaTensor inertia = InertiaTensor.FromAssembly(assembly, propellantMass);
        return new MassProperties(mass, centerOfMass, inertia);
    }

    public override string ToString() =>
        $"m={Mass:F1}kg com=({CenterOfMassLocal.X:F3},{CenterOfMassLocal.Y:F3},{CenterOfMassLocal.Z:F3}) {Inertia}";
}
