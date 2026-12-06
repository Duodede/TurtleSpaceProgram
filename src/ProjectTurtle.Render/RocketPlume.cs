using System.Runtime.InteropServices;
using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     Propellant families. The visible colour comes from the gas temperature (Planckian radiation); the fuel
///     also decides the combustion temperature, the soot load (which absorbs light and reddens the core) and
///     how bright the afterburning shear layer is.
/// </summary>
public enum FuelType
{
    /// <summary>Kerosene / LOX: sooty, orange-yellow core, bright afterburning.</summary>
    Kerosene = 0,

    /// <summary>Methane / LOX: hot, comparatively clean, pale blue-violet.</summary>
    Methalox = 1,

    /// <summary>Hydrogen / LOX: hottest and cleanest, almost white with a blue cast.</summary>
    Hydrolox = 2,

    /// <summary>NTO / MMH: lower temperature, orange-pink.</summary>
    Hypergolic = 3,

    /// <summary>Solid propellant (APCP): bright yellow with heavy smoke.</summary>
    Solid = 4,
}

/// <summary>
///     Nozzle and chamber numbers. These are what actually decide the plume shape: the exit Mach number comes
///     from the area ratio, the exit pressure from the chamber pressure and Mach, and the ratio of exit pressure
///     to ambient pressure decides whether the plume pinches (over-expanded) or blooms (under-expanded) and how
///     many shock cells it has.
/// </summary>
public struct NozzleParameters
{
    /// <summary>Chamber pressure in pascals.</summary>
    public float ChamberPressure;

    /// <summary>Nozzle area ratio Ae / At (exit area over throat area).</summary>
    public float AreaRatio;

    /// <summary>Ratio of specific heats of the exhaust.</summary>
    public float Gamma;

    /// <summary>Nozzle exit radius in metres.</summary>
    public float ExitRadius;

    /// <summary>Stagnation (chamber) temperature in kelvin.</summary>
    public float ChamberTemperature;

    /// <summary>Typical gas-generator engine: about 7 MPa, area ratio 15, gamma 1.2.</summary>
    public static NozzleParameters Default(FuelType fuel)
    {
        var (chamber, temperature, gamma) = fuel switch
        {
            FuelType.Kerosene => (7.0e6f, 2900.0f, 1.20f),
            FuelType.Methalox => (9.0e6f, 3200.0f, 1.20f),
            FuelType.Hydrolox => (6.0e6f, 3400.0f, 1.26f),
            FuelType.Hypergolic => (2.5e6f, 2600.0f, 1.24f),
            FuelType.Solid => (5.0e6f, 2800.0f, 1.18f),
            _ => (7.0e6f, 2900.0f, 1.20f),
        };

        return new NozzleParameters
        {
            ChamberPressure = chamber,
            AreaRatio = 15.0f,
            Gamma = gamma,
            ExitRadius = 0.28f,
            ChamberTemperature = temperature,
        };
    }
}

/// <summary>
///     Derived plume geometry, computed on the CPU once per engine per frame. Everything here has a physical
///     meaning: the exit Mach number solves the area-ratio relation, the exit pressure comes from isentropic
///     expansion, and the shock-cell length and plume half-angle follow from the pressure ratio.
/// </summary>
public struct PlumeShape
{
    /// <summary>Exit Mach number from the nozzle area ratio.</summary>
    public float ExitMach;

    /// <summary>Nozzle exit pressure in pascals.</summary>
    public float ExitPressure;

    /// <summary>Exit pressure divided by ambient pressure. &gt;1 under-expanded, &lt;1 over-expanded.</summary>
    public float PressureRatio;

    /// <summary>Static temperature at the nozzle exit, kelvin.</summary>
    public float ExitTemperature;

    /// <summary>Half-angle of the plume boundary, tangent.</summary>
    public float HalfAngleTangent;

    /// <summary>Shock-cell spacing in metres.</summary>
    public float CellLength;

    /// <summary>Number of visible shock cells along the plume.</summary>
    public float CellCount;

    /// <summary>Brightness boost at the compression nodes, 0 for a smooth over-expanded jet.</summary>
    public float MachBoost;

    /// <summary>Radius ripple along the barrel shock, 0 for a fully mixed jet.</summary>
    public float BarrelAmplitude;

    /// <summary>Jet boundary radius at the nozzle exit (the exit radius, after any wall thickness).</summary>
    public float BoundaryRadius;
}

/// <summary>Runtime state of one engine: geometry + how hard it is running + the air it burns in.</summary>
public struct PlumeInstance
{
    /// <summary>Nozzle exit plane centre, render space.</summary>
    public float3 Position;

    /// <summary>Exhaust direction, pointing away from the nozzle.</summary>
    public float3 Direction;

    /// <summary>0..1. Scales density and temperature; 0 hides the plume.</summary>
    public float Throttle;

    /// <summary>Nominal plume length at sea level, metres. A thin atmosphere stretches it further.</summary>
    public float Length;

    /// <summary>Nozzle exit radius in metres.</summary>
    public float ExitRadius;

    /// <summary>Propellant family.</summary>
    public FuelType Fuel;

    /// <summary>Nozzle and chamber numbers; defaults come from the fuel.</summary>
    public NozzleParameters Nozzle;

    /// <summary>0 = vacuum, 1 = sea level (101.325 kPa).</summary>
    public float AtmosphericPressure;

    /// <summary>Heat-haze strength for the screen-space distortion, 0..1.</summary>
    public float Distortion;

    /// <summary>
    ///     Multiplier on the radiance. The volume integration is physically scaled, but tone mapping still needs
    ///     an artistic gain per engine, so this is the knob for "this flame reads too hot / too dim".
    /// </summary>
    public float EmissionScale;

    /// <summary>Builds an engine with fuel-appropriate defaults.</summary>
    public static PlumeInstance Create(
        FuelType fuel,
        float3 position,
        float3 direction,
        float length = 4.0f,
        float exitRadius = 0.28f,
        float throttle = 1.0f
    )
    {
        var nozzle = NozzleParameters.Default(fuel);
        nozzle.ExitRadius = exitRadius;

        return new PlumeInstance
        {
            Position = position,
            Direction = direction,
            Throttle = throttle,
            Length = length,
            ExitRadius = exitRadius,
            Fuel = fuel,
            Nozzle = nozzle,
            AtmosphericPressure = 0.35f,
            Distortion = 0.7f,
            EmissionScale = 1.0f,
        };
    }
}

/// <summary>Per-plume push constants: exactly 8 float4, matching the shader's push block.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct PlumeConstants
{
    public float3 Apex;
    public float Length;

    public float3 Axis;
    public float ExitRadius;

    public float HalfAngleTangent;
    public float BarrelAmplitude;
    public float CellPhase;
    public float TipFade;

    public float CoreTemperature;
    public float TipTemperature;
    public float MachBoost;
    public float CellCount;

    public float3 FuelTint;
    public float Soot;

    public float CoreDensity;
    public float SheathDensity;
    public float Intensity;
    public float Absorption;

    public float Throttle;
    public float AtmosphericPressure;
    public float Time;
    public float Jitter;

    public float Distortion;
    public float SoftDistance;
    /// <summary>Temperature of the afterburning / shock-heated region, kelvin.</summary>
    public float PeakTemperature;
    public float EmissionGain;
}

/// <summary>
///     Gas optics and the plume physics that the renderer feeds to the volume shader.
/// </summary>
public static class RocketPlume
{
    /// <summary>Sea-level ambient pressure, pascals.</summary>
    public const float SeaLevelPressure = 101_325.0f;

    /// <summary>Nominal chamber temperature for a fuel family, kelvin.</summary>
    public static float NominalTemperature(FuelType fuel) => NozzleParameters.Default(fuel).ChamberTemperature;

    /// <summary>Soot load: dims and reddens the core, and absorbs light behind it.</summary>
    public static float Soot(FuelType fuel) =>
        fuel switch
        {
            FuelType.Kerosene => 0.55f,
            FuelType.Methalox => 0.18f,
            FuelType.Hydrolox => 0.0f,
            FuelType.Hypergolic => 0.30f,
            FuelType.Solid => 0.80f,
            _ => 0.30f,
        };

    /// <summary>Extra tint on top of the blackbody colour, so fuels differ beyond their temperature.</summary>
    public static float3 FuelTint(FuelType fuel) =>
        fuel switch
        {
            FuelType.Kerosene => new float3(1.0f, 0.80f, 0.55f),
            FuelType.Methalox => new float3(0.84f, 0.92f, 1.0f),
            FuelType.Hydrolox => new float3(0.70f, 0.85f, 1.0f),
            FuelType.Hypergolic => new float3(1.0f, 0.64f, 0.60f),
            FuelType.Solid => new float3(1.0f, 0.86f, 0.42f),
            _ => new float3(1.0f),
        };

    /// <summary>
    ///     Solves the isentropic area-ratio relation for the exit Mach number (bisection: the relation is
    ///     monotonic in M for a supersonic nozzle).
    /// </summary>
    public static float ExitMach(float areaRatio, float gamma)
    {
        var exponent = (gamma + 1.0f) / (2.0f * (gamma - 1.0f));
        var target = MathF.Max(areaRatio, 1.0f);

        var low = 1.0001f;
        var high = 30.0f;

        for (var i = 0; i < 40; i++)
        {
            var mid = 0.5f * (low + high);
            var ratio = AreaRatio(mid, gamma, exponent);

            if (ratio < target)
                low = mid;
            else
                high = mid;
        }

        return 0.5f * (low + high);
    }

    /// <summary>Ae/At for a given Mach number and gamma (both subsonic and supersonic branches).</summary>
    public static float AreaRatio(float mach, float gamma, float exponent)
    {
        var term = 1.0f + ((gamma - 1.0f) * 0.5f * mach * mach);
        return (1.0f / mach) * MathF.Pow((2.0f / (gamma + 1.0f)) * term, exponent);
    }

    /// <summary>
    ///     Derives the visible plume geometry from the nozzle and the ambient pressure. This is the piece that
    ///     makes the plume pinch at sea level, bloom in vacuum and show shock diamonds only when the flow is
    ///     under-expanded.
    /// </summary>
    public static PlumeShape ComputeShape(in PlumeInstance plume)
    {
        var nozzle = plume.Nozzle;
        var gamma = Math.Clamp(nozzle.Gamma, 1.05f, 1.7f);
        var areaRatio = MathF.Max(nozzle.AreaRatio, 1.0f);

        var exitMach = ExitMach(areaRatio, gamma);
        var machTerm = 1.0f + ((gamma - 1.0f) * 0.5f * exitMach * exitMach);
        var pressureRatioIsentropic = MathF.Pow(machTerm, -gamma / (gamma - 1.0f));

        var exitPressure = nozzle.ChamberPressure * pressureRatioIsentropic;
        var exitTemperature = nozzle.ChamberTemperature / machTerm;

        var ambient = MathF.Max(plume.AtmosphericPressure, 0.0f) * SeaLevelPressure;
        ambient = MathF.Max(ambient, 1.0f);

        var ratio = exitPressure / ambient;
        var throttle = Math.Clamp(plume.Throttle, 0.0f, 1.0f);

        // Under-expanded flow turns outwards at the nozzle lip; over-expanded flow is squeezed inwards.
        var expansion = MathF.Sqrt(MathF.Max(ratio, 0.02f));
        var halfAngle = 0.16f + (0.055f * MathF.Min(expansion, 6.0f));
        if (ratio < 1.0f)
            halfAngle *= 0.45f;

        // Shock-cell spacing scales with the exit diameter and the pressure ratio. This is the well known
        // correlation for the first cell length; later cells are shorter, so the shader fades them.
        var exitDiameter = 2.0f * MathF.Max(nozzle.ExitRadius, 1.0e-3f);
        var cellLength = exitDiameter * (0.55f + (0.35f * MathF.Sqrt(MathF.Min(expansion, 25.0f))));

        var length = MathF.Max(plume.Length, 0.2f);
        var cellCount = Math.Clamp(length / MathF.Max(cellLength, 1.0e-3f), 1.0f, 14.0f);

        // Diamonds only exist while the jet is under-expanded; once the pressure matches, the flow is smooth.
        var machBoost = ratio > 1.05f ? Math.Clamp(1.1f * MathF.Log(ratio + 1.0f), 0.0f, 2.6f) : 0.0f;
        var barrel = ratio > 1.05f ? Math.Clamp(0.35f * MathF.Log(ratio + 1.0f), 0.0f, 1.0f) : 0.12f;

        return new PlumeShape
        {
            ExitMach = exitMach,
            ExitPressure = exitPressure,
            PressureRatio = ratio,
            ExitTemperature = exitTemperature * MathF.Max(throttle, 0.25f),
            HalfAngleTangent = halfAngle * MathF.Pow(throttle, 0.35f),
            CellLength = cellLength,
            CellCount = cellCount,
            MachBoost = machBoost,
            BarrelAmplitude = barrel,
            BoundaryRadius = nozzle.ExitRadius,
        };
    }

    /// <summary>Characteristic velocity used to turn chamber pressure and throat area into mass flow, m/s.</summary>
    private const float CharacteristicVelocity = 1600.0f;

    /// <summary>Reference engine for the radiance normalisation: 0.28 m exit, area ratio 15, 7 MPa.</summary>
    private const float ReferenceMassFlow =
        7.0e6f * (MathF.PI * 0.28f * 0.28f / 15.0f) / CharacteristicVelocity;

    /// <summary>
    ///     Relative radiance of one engine. Mass flow comes from the throat area and chamber pressure, and the
    ///     emission follows Stefan-Boltzmann on the afterburning peak temperature. Normalised so the reference
    ///     engine returns 1.0: relative brightness between engines is physical, the absolute level is one global
    ///     calibration constant in <see cref="BuildConstants" />.
    /// </summary>
    public static float RadiantScale(in PlumeInstance plume)
    {
        var exitArea = MathF.PI * plume.Nozzle.ExitRadius * plume.Nozzle.ExitRadius;
        var throatArea = exitArea / MathF.Max(plume.Nozzle.AreaRatio, 1.0f);
        var massFlow = plume.Nozzle.ChamberPressure * throatArea / CharacteristicVelocity;

        var peak = Math.Clamp(plume.Nozzle.ChamberTemperature * 0.78f, 1600.0f, 3200.0f);
        var thermal = MathF.Pow(peak / 2400.0f, 4.0f);

        return (massFlow / ReferenceMassFlow) * thermal * Math.Clamp(plume.Throttle, 0.0f, 1.0f);
    }
    /// <summary>Builds the push constants the volume shader needs from an engine instance.</summary>
    public static PlumeConstants BuildConstants(in PlumeInstance plume, float softDistance, float time)
    {
        var shape = ComputeShape(plume);
        var axis = float3.Normalize(plume.Direction);
        var throttle = Math.Clamp(plume.Throttle, 0.0f, 1.0f);
        var soot = Soot(plume.Fuel);

        // Density and emission scale with the mass flow (throttle) and are damped by soot self-absorption.
        var peak = Math.Clamp(plume.Nozzle.ChamberTemperature * 0.78f, 1600.0f, 3200.0f);
        var coreDensity = 5.5f * throttle;
        var sheathDensity = 0.8f * throttle;

        return new PlumeConstants
        {
            Apex = plume.Position,
            // An under-expanded jet keeps expanding into the low pressure air, so it reaches much further in
            // vacuum than at sea level, where the ambient air confines it.
            Length = MathF.Max(plume.Length, 0.2f)
                * (0.8f + (0.9f * (1.0f - Math.Clamp(plume.AtmosphericPressure, 0.0f, 1.0f)))),
            Axis = axis,
            ExitRadius = MathF.Max(plume.ExitRadius, 0.01f),
            HalfAngleTangent = shape.HalfAngleTangent,
            BarrelAmplitude = shape.BarrelAmplitude,
            // Over-expanded jets neck in briefly behind the lip; under-expanded ones never do.
            CellPhase = Math.Clamp((1.0f - shape.PressureRatio) * 0.4f, 0.0f, 0.55f),
            TipFade = 0.35f,
            CoreTemperature = shape.ExitTemperature,
            TipTemperature = MathF.Max(shape.ExitTemperature * 0.32f, 850.0f),
            MachBoost = shape.MachBoost,
            CellCount = shape.CellCount,
            FuelTint = FuelTint(plume.Fuel),
            Soot = soot,
            CoreDensity = coreDensity,
            SheathDensity = sheathDensity,
            // The plume radiates from the afterburning shear layer, not from the cold exit plane: kerosene and
            // solid propellant burn fuel-rich, so mixing with ambient oxygen reheats the exhaust well above its
            // nozzle-exit static temperature. That is why the bright part of a rocket plume sits downstream.
            PeakTemperature = peak,
            Intensity = Intensity(peak) * 0.030f * RadiantScale(plume) * MathF.Max(plume.EmissionScale, 0.0f),
            EmissionGain = 1.0f,
            Absorption = 0.06f + (soot * 0.25f),
            Throttle = throttle,
            AtmosphericPressure = Math.Clamp(plume.AtmosphericPressure, 0.0f, 1.0f),
            Time = time,
            Jitter = 0.0f,
            Distortion = Math.Clamp(plume.Distortion, 0.0f, 1.0f),
            SoftDistance = MathF.Max(softDistance, 0.05f),
        };
    }

    /// <summary>
    ///     Planckian colour for a black body at <paramref name="kelvin" />, returned linear (not gamma encoded).
    ///     Tanner Helland's fit of the Planckian locus: white near 6500 K, orange below, blue above.
    /// </summary>
    public static float3 Blackbody(float kelvin)
    {
        var t = Math.Clamp(kelvin, 1000.0f, 40000.0f) / 100.0f;

        float red;
        float green;
        float blue;

        if (t <= 66.0f)
        {
            red = 255.0f;
            green = (99.4708025861f * MathF.Log(t)) - 161.1195681661f;
        }
        else
        {
            red = 329.698727446f * MathF.Pow(t - 60.0f, -0.1332047592f);
            green = 288.1221695283f * MathF.Pow(t - 60.0f, -0.0755148492f);
        }

        if (t >= 66.0f)
            blue = 255.0f;
        else if (t <= 19.0f)
            blue = 0.0f;
        else
            blue = (138.5177312231f * MathF.Log(t - 10.0f)) - 305.0447927307f;

        return new float3(
            ToLinear(red / 255.0f),
            ToLinear(green / 255.0f),
            ToLinear(blue / 255.0f)
        );
    }

    /// <summary>Stefan-Boltzmann relative radiance (T^4), clamped to keep it inside the HDR budget.</summary>
    public static float Intensity(float kelvin)
    {
        var ratio = Math.Clamp(kelvin, 800.0f, 6000.0f) / 1600.0f;
        return MathF.Min(ratio * ratio * ratio * ratio, 40.0f);
    }

    private static float ToLinear(float channel) =>
        channel <= 0.04045f ? channel / 12.92f : MathF.Pow((channel + 0.055f) / 1.055f, 2.4f);
}

