using System;
using System.Collections.Generic;
using TSP.Core.Parts;
using TSP.Core.Vessels;

namespace TSP.Core.Physics;

/// <summary>
/// 刚体的质量属性：湿质量、湿质心高度、体坐标系惯量。
///
/// 这是唯一的权威来源：姿态积分、Bepu 刚体、落点放置、接触采样和空气动力学几何
/// 都必须读同一份数据。过去干质心（<see cref="VesselAssembly.CenterOfMassHeight"/>）
/// 与含推进剂的湿质心混用，默认装配相差约 0.21 m。
/// </summary>
public readonly struct MassProperties
{
    /// <summary>总质量（干重 + 当前推进剂，kg）。</summary>
    public readonly double Mass;

    /// <summary>湿质心距装配体原点（最底部）的高度（m）。</summary>
    public readonly double CenterOfMassHeight;

    /// <summary>绕当前湿质心的体轴惯量（X/Z 横向，Y 轴向）。</summary>
    public readonly InertiaTensor Inertia;

    public MassProperties(double mass, double centerOfMassHeight, InertiaTensor inertia)
    {
        Mass = mass;
        CenterOfMassHeight = centerOfMassHeight;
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

        double moment = 0.0;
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

            moment += partMass * instance.CenterOffset;
        }

        double centerOfMass = moment / mass;
        InertiaTensor inertia = InertiaTensor.FromAssembly(assembly, propellantMass);
        return new MassProperties(mass, centerOfMass, inertia);
    }

    public override string ToString() =>
        $"m={Mass:F1}kg com={CenterOfMassHeight:F3}m {Inertia}";
}
