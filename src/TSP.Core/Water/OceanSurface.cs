using System;
using TSP.Core.Numerics;
using TSP.Core.Terrain;
using TSP.Core.World;

namespace TSP.Core.Water;

/// <summary>Sea-surface state at one horizontal position (wave height and normal in world axes).</summary>
public readonly struct SeaState
{
    /// <summary>True when this position is over open water (terrain is below sea level).</summary>
    public readonly bool HasWater;

    /// <summary>Sea-surface radius from the planet centre at this direction (mean radius + wave height).</summary>
    public readonly double SurfaceRadius;

    /// <summary>Water-surface unit normal in world axes (radial tilted by the local wave slope).</summary>
    public readonly Double3 Normal;

    /// <summary>Wave amplitude factor from the local water depth (1 in deep water, 0 at the waterline).</summary>
    public readonly double Shoal;

    /// <summary>Chart coordinate (metres: R·longitude) used by the shared wave spectrum.</summary>
    public readonly double ChartX;

    /// <summary>Chart coordinate (metres: R·latitude).</summary>
    public readonly double ChartZ;

    public SeaState(bool hasWater, double surfaceRadius, Double3 normal, double shoal, double chartX, double chartZ)
    {
        HasWater = hasWater;
        SurfaceRadius = surfaceRadius;
        Normal = normal;
        Shoal = shoal;
        ChartX = chartX;
        ChartZ = chartZ;
    }
}

/// <summary>
///     CPU evaluation of the same Gerstner + noise wave field the ocean shader draws. The buoyancy model
///     samples it once per fixed physics tick at the vessel centre and treats the sea locally as the plane
///     through that point (height + normal), so floating and rocking follow the rendered waves without
///     evaluating dozens of wave probes per tick.
/// </summary>
public static class OceanSurface
{
    /// <summary>Sea-water density used by buoyancy (kg/m³).</summary>
    public const double WaterDensity = 1025.0;

    /// <summary>Default wave parameters; must match RenderExtract.AddWaterSurface's WaterSurface values.</summary>
    public const double DefaultWavelength = 85.0;
    public const double DefaultSteepness = 0.48;
    public const double DefaultSpeed = 1.0;
    public const double DefaultWindX = 0.82;
    public const double DefaultWindY = 0.57;

    /// <summary>Wave spectrum height at an absolute chart coordinate (no shoal scaling).</summary>
    public static double WaveHeight(double qx, double qz, double time, double steepness)
    {
        OceanWaveSpectrum.Evaluate(
            qx, qz, time, steepness,
            DefaultWavelength, DefaultSpeed, DefaultWindX, DefaultWindY,
            out _, out _, out double height);
        return height;
    }

    /// <summary>
    ///     Samples the sea surface at a vessel position. <paramref name="worldDirection" /> is the unit
    ///     planet-centred direction in world (inertial) axes. The wave chart is evaluated on the body-fixed
    ///     direction (the render frame is body-fixed: RenderExtract subtracts the body rotation before
    ///     forming the chart anchor), and the resulting normal is rotated back into world axes.
    /// </summary>
    public static SeaState Sample(
        TerrainSurface? terrain,
        CelestialBody body,
        Double3 worldDirection,
        double time,
        double wavelength = DefaultWavelength,
        double steepness = DefaultSteepness,
        double speed = DefaultSpeed,
        double windX = DefaultWindX,
        double windY = DefaultWindY)
    {
        Double3 worldRadial = worldDirection.Normalized;
        if (terrain is null || !terrain.HasSea)
            return new SeaState(false, double.MaxValue, worldRadial, 0.0, 0.0, 0.0);

        Double3 bodyRadial = body.DirectionToBody(worldRadial, time).Normalized;

        // Terrain depth under this direction: land (raw >= sea level) has no water to float on.
        double raw = terrain.RawHeightAt(bodyRadial);
        double metresPerRaw = terrain.SeaDepth / terrain.SeaLevel;
        double depth = (terrain.SeaLevel - raw) * metresPerRaw;
        bool hasWater = depth > 0.0;
        double shoal = hasWater ? SmoothStep(0.5, 14.0, depth) : 0.0;

        double latitude = Math.Asin(Math.Clamp(bodyRadial.Y, -1.0, 1.0));
        double longitude = Math.Atan2(bodyRadial.Z, bodyRadial.X);
        double radius = terrain.MeanRadius;
        double qx = radius * longitude;
        double qz = radius * latitude;

        double waveSteepness = hasWater ? steepness * shoal : 0.0;
        OceanWaveSpectrum.Evaluate(
            qx, qz, time, waveSteepness, wavelength, speed, windX, windY,
            out _, out _, out double h0);

        // Wave slope by finite differences on the same chart metric the shader uses (x stretched by cos(lat)).
        const double eps = 0.5;
        double cosLat = Math.Max(Math.Sqrt(Math.Max(1.0 - (bodyRadial.Y * bodyRadial.Y), 0.0)), 0.05);
        OceanWaveSpectrum.Evaluate(
            qx + (eps / cosLat), qz, time, waveSteepness, wavelength, speed, windX, windY,
            out _, out _, out double hx);
        OceanWaveSpectrum.Evaluate(
            qx, qz + eps, time, waveSteepness, wavelength, speed, windX, windY,
            out _, out _, out double hz);

        double slopeEast = (hx - h0) / eps;
        double slopeNorth = (hz - h0) / eps;
        double slopeLength = Math.Sqrt((slopeEast * slopeEast) + (slopeNorth * slopeNorth));
        if (slopeLength > 1.0)
        {
            slopeEast /= slopeLength;
            slopeNorth /= slopeLength;
        }

        Double3 reference = Math.Abs(bodyRadial.Y) > 0.99 ? Double3.UnitX : Double3.UnitY;
        Double3 east = Double3.Cross(bodyRadial, reference).Normalized;
        Double3 north = Double3.Cross(east, bodyRadial).Normalized;
        Double3 bodyNormal = (bodyRadial - (east * slopeEast) - (north * slopeNorth)).Normalized;
        Double3 normal = body.DirectionToWorld(bodyNormal, time).Normalized;

        return new SeaState(hasWater, radius + h0, normal, shoal, qx, qz);
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - (2.0 * t));
    }
}
