using System.Runtime.InteropServices;
using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     Propellant families. The visible colour is driven by the blackbody temperature; the fuel controls the
///     temperature range, the soot load (which dims and reddens the core) and a small tint on top.
/// </summary>
public enum FuelType
{
    /// <summary>Kerosene / LOX: sooty, orange-yellow core, the classic Saturn-V look.</summary>
    Kerosene = 0,

    /// <summary>Methane / LOX: hot, comparatively clean, pale blue-violet.</summary>
    Methalox = 1,

    /// <summary>Hydrogen / LOX: the hottest and cleanest, almost white with a blue cast.</summary>
    Hydrolox = 2,

    /// <summary>NTO / MMH: lower temperature, orange-pink, very distinctive.</summary>
    Hypergolic = 3,

    /// <summary>Solid propellant (APCP): bright yellow with heavy smoke-producing soot.</summary>
    Solid = 4,
}

/// <summary>
///     One engine plume. Everything is a knob: the nozzle geometry, the exhaust temperature range, the fuel,
///     the ambient pressure the plume expands into, and the strength of the shock diamonds and turbulence.
/// </summary>
public struct PlumeInstance
{
    /// <summary>Nozzle exit position in render space (camera relative).</summary>
    public float3 Position;

    /// <summary>Exhaust direction, pointing away from the nozzle. Normalized when drawn.</summary>
    public float3 Direction;

    /// <summary>0..1. Scales density and length; 0 hides the plume.</summary>
    public float Throttle;

    /// <summary>Plume length at sea level, in metres. A thin atmosphere stretches it further.</summary>
    public float Length;

    /// <summary>Nozzle exit radius in metres.</summary>
    public float ExitRadius;

    /// <summary>Exhaust temperature at the nozzle exit, kelvin.</summary>
    public float ExitTemperature;

    /// <summary>Plume temperature at the tip, kelvin. Lower means the tail cools to deep orange.</summary>
    public float TipTemperature;

    /// <summary>Propellant family (soot load and tint).</summary>
    public FuelType Fuel;

    /// <summary>0 = vacuum, 1 = sea level. Vacuum plumes bloom outward and grow Mach diamonds.</summary>
    public float AtmosphericPressure;

    /// <summary>How pronounced the shock diamonds are, 0..2. Only visible at low ambient pressure.</summary>
    public float MachStrength;

    /// <summary>How much the flow ripples sideways, 0..1.</summary>
    public float NoiseStrength;

    /// <summary>Heat-haze strength for the screen-space distortion, 0..1.</summary>
    public float Distortion;

    /// <summary>Builds a plume with fuel-appropriate defaults; callers are expected to tweak from there.</summary>
    public static PlumeInstance Create(
        FuelType fuel,
        float3 position,
        float3 direction,
        float length = 4.0f,
        float exitRadius = 0.28f,
        float throttle = 1.0f
    )
    {
        var temperature = RocketPlume.NominalTemperature(fuel);

        return new PlumeInstance
        {
            Position = position,
            Direction = direction,
            Throttle = throttle,
            Length = length,
            ExitRadius = exitRadius,
            ExitTemperature = temperature,
            TipTemperature = temperature * 0.45f,
            Fuel = fuel,
            AtmosphericPressure = 0.35f,
            MachStrength = 1.2f,
            NoiseStrength = 0.55f,
            Distortion = 0.6f,
        };
    }
}

/// <summary>Per-plume push constants. Exactly 8 float4, matching the shader's push block.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct PlumeConstants
{
    public float3 Origin;
    public float Length;

    public float3 Axis;
    public float ExitRadius;

    public float3 Right;
    public float TipTemperature;

    public float3 Up;
    public float ExitTemperature;

    /// <summary>Multiplies the blackbody colour: the propellant tint, so different fuels read differently.</summary>
    public float3 FuelTint;
    public float Throttle;

    public float AtmosphericPressure;
    public float Time;
    public float MachStrength;
    public float NoiseStrength;

    public float Soot;
    public float SoftDistance;
    public float Intensity;
    public float Diamonds;

    public float Distortion;
    public float Padding0;
    public float Padding1;
    public float Padding2;
}

/// <summary>
///     Colour and intensity of a hot gas. The visible colour comes from Planckian radiation (Wien's displacement:
///     hotter is bluer), the brightness follows Stefan-Boltzmann (T^4), and the fuel tint is applied on top.
/// </summary>
public static class RocketPlume
{
    /// <summary>Nominal nozzle exit temperature for a fuel family, kelvin.</summary>
    public static float NominalTemperature(FuelType fuel) =>
        fuel switch
        {
            FuelType.Kerosene => 2150.0f,
            FuelType.Methalox => 2350.0f,
            FuelType.Hydrolox => 3200.0f,
            FuelType.Hypergolic => 1850.0f,
            FuelType.Solid => 2000.0f,
            _ => 2200.0f,
        };

    /// <summary>Soot load: dims and reddens the core, and makes the plume opaque near the nozzle.</summary>
    public static float Soot(FuelType fuel) =>
        fuel switch
        {
            FuelType.Kerosene => 0.55f,
            FuelType.Methalox => 0.18f,
            FuelType.Hydrolox => 0.0f,
            FuelType.Hypergolic => 0.3f,
            FuelType.Solid => 0.75f,
            _ => 0.3f,
        };

    /// <summary>Extra tint on top of the blackbody colour, so fuels differ beyond just their temperature.</summary>
    public static float3 FuelTint(FuelType fuel) =>
        fuel switch
        {
            FuelType.Kerosene => new float3(1.0f, 0.82f, 0.58f),
            FuelType.Methalox => new float3(0.86f, 0.93f, 1.0f),
            FuelType.Hydrolox => new float3(0.7f, 0.85f, 1.0f),
            FuelType.Hypergolic => new float3(1.0f, 0.66f, 0.62f),
            FuelType.Solid => new float3(1.0f, 0.88f, 0.45f),
            _ => new float3(1.0f),
        };

    /// <summary>Shock-diamond count and spacing ballpark: hotter, higher-expansion flows show more nodes.</summary>
    public static float DiamondCount(FuelType fuel) =>
        fuel switch
        {
            FuelType.Hydrolox => 9.0f,
            FuelType.Methalox => 7.0f,
            FuelType.Kerosene => 6.0f,
            FuelType.Hypergolic => 5.0f,
            FuelType.Solid => 4.0f,
            _ => 6.0f,
        };

    /// <summary>
    ///     Planckian colour for a black body at <paramref name="kelvin" />, returned linear (not gamma encoded).
    ///     This is the Tanner Helland fit of the Planckian locus: it peaks at white near 6500 K, runs blue above
    ///     and orange-red below, which is what makes a kerosene plume orange and a hydrolox plume blue-white.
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

        // The fit is in display space; emission is used linearly, so undo the sRGB curve.
        return new float3(
            ToLinear(red / 255.0f),
            ToLinear(green / 255.0f),
            ToLinear(blue / 255.0f)
        );
    }

    /// <summary>
    ///     Stefan-Boltzmann relative radiance (T^4), scaled so a ~1600 K exhaust sits at 1.0 and a hydrolox
    ///     exhaust is several times brighter. Kept modest because the tone mapper already has plenty of range.
    /// </summary>
    public static float Intensity(float kelvin)
    {
        var ratio = Math.Clamp(kelvin, 800.0f, 6000.0f) / 1600.0f;
        return MathF.Min(ratio * ratio * ratio * ratio, 40.0f);
    }

    private static float ToLinear(float channel) =>
        channel <= 0.04045f ? channel / 12.92f : MathF.Pow((channel + 0.055f) / 1.055f, 2.4f);
}

