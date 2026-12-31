using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Physics;

namespace TSP.Core.Water;

/// <summary>One small buoyancy volume of the hull (local position relative to the wet centre of mass).</summary>
public readonly struct BuoyancyProbe
{
    public readonly Double3 LocalPosition;

    /// <summary>Displaced volume (m³) represented by this probe.</summary>
    public readonly double Volume;

    /// <summary>Vertical thickness (m) over which the probe transitions between dry and submerged.</summary>
    public readonly double Thickness;

    public BuoyancyProbe(Double3 localPosition, double volume, double thickness)
    {
        LocalPosition = localPosition;
        Volume = volume;
        Thickness = thickness;
    }
}

/// <summary>
///     Builds the hull's buoyancy probe set from the part assembly. Each part contributes its envelope
///     volume times a fill factor (rockets are mostly empty tanks, so the envelope overestimates displacement),
///     sampled at one or two axial layers of four radial probes. Four radial probes are what give a vertical
///     hull its roll righting torque: tilt it and one side submerges deeper than the other.
/// </summary>
public static class HullBuoyancy
{
    /// <summary>
    ///     Target fraction of the displacement volume that sits below the waterline at rest. The probe
    ///     volumes are scaled per vessel so the wet mass always balances at this submerged fraction, which
    ///     keeps every rocket floating at a readable draft (empty cans bob high, a fixed envelope fill factor
    ///     made a 3.5 t rocket look like a cork riding on 2 m of hull).
    /// </summary>
    public const double TargetSubmergedFraction = 0.55;

    /// <summary>Builds probes relative to the wet centre of mass (same origin as LandingGear contact points).</summary>
    public static BuoyancyProbe[] Build(VesselAssembly? assembly, double propellantMass, double totalMass)
    {
        if (assembly is null || assembly.Parts.Count == 0)
        {
            // Legacy ships without an assembly get one lumped, neutrally buoyant probe.
            double volume = totalMass > 0.0 ? totalMass / (OceanSurface.WaterDensity * 0.55) : 0.0;
            return volume > 0.0
                ? [new BuoyancyProbe(Double3.Zero, volume, 1.2)]
                : [];
        }

        MassProperties wet = MassProperties.FromAssembly(assembly, propellantMass);
        Double3 com = wet.CenterOfMassLocal;

        double geometryVolume = 0.0;
        for (int i = 0; i < assembly.Parts.Count; i++)
            geometryVolume += PartVolume(assembly.Parts[i].Definition);

        double desiredVolume = totalMass > 0.0 ? totalMass / (OceanSurface.WaterDensity * TargetSubmergedFraction) : 0.0;
        double scale = geometryVolume > 1.0e-6 && desiredVolume > 0.0 ? desiredVolume / geometryVolume : 0.0;
        if (scale <= 0.0)
            return [];

        var probes = new List<BuoyancyProbe>(assembly.Parts.Count * 8);

        for (int i = 0; i < assembly.Parts.Count; i++)
        {
            PartInstance instance = assembly.Parts[i];
            PartDefinition part = instance.Definition;
            double volume = PartVolume(part) * scale;
            if (volume <= 1.0e-4)
                continue;

            int layers = part.Length >= 2.6 && part.Diameter >= 0.8 ? 2 : 1;
            double partRadius = part.Diameter * 0.5;
            bool ring = partRadius >= 0.25;
            int pointsPerLayer = ring ? 4 : 1;
            int points = layers * pointsPerLayer;
            double probeVolume = volume / points;
            double slab = part.Length / layers;
            double thickness = Math.Max(0.15, Math.Min(slab, partRadius * 2.0));
            double ringRadius = partRadius * 0.55;

            for (int layer = 0; layer < layers; layer++)
            {
                double t = layers == 1 ? 0.5 : (layer == 0 ? 0.30 : 0.70);
                double y = instance.BaseOffset + (part.Length * t) - com.Y;
                double baseX = instance.OffsetX - com.X;
                double baseZ = instance.OffsetZ - com.Z;

                for (int p = 0; p < pointsPerLayer; p++)
                {
                    double angle = Math.Tau * p / pointsPerLayer;
                    double x = baseX + (ring ? Math.Cos(angle) * ringRadius : 0.0);
                    double z = baseZ + (ring ? Math.Sin(angle) * ringRadius : 0.0);
                    probes.Add(new BuoyancyProbe(new Double3(x, y, z), probeVolume, thickness));
                }
            }
        }

        return probes.ToArray();
    }

    private static double PartVolume(PartDefinition part)
    {
        double r0 = part.Diameter * 0.5;
        double r1 = part.TopDiameter * 0.5;
        double l = part.Length;
        return part.Shape switch
        {
            PartShape.Cone => Math.PI * l / 3.0 * ((r0 * r0) + (r0 * r1) + (r1 * r1)),
            PartShape.Ogive => 0.5 * Math.PI * r0 * r0 * l,
            _ => Math.PI * r0 * r0 * l,
        };
    }
}
