using System.Runtime.InteropServices;
using Brutal.Numerics;

namespace TSP.Render;

/// <summary>
///     Propellant families. The visible colour comes from the gas temperature (Planckian radiation); the fuel
///     also decides the combustion temperature, the exhaust gas constant, the soot load (which absorbs light)
///     and the strength of non-continuum band emission (OH/H2O, CH/C2, NO2).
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
///     to ambient pressure decides whether the plume pinches (over-expanded) or blooms (under-expanded), where
///     the Mach disk stands and how many shock cells survive.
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

    /// <summary>Specific gas constant of the exhaust, J/(kg K).</summary>
    public float GasConstant;

    /// <summary>Typical gas-generator engine: about 7 MPa, area ratio 15, gamma 1.2.</summary>
    public static NozzleParameters Default(FuelType fuel)
    {
        var (chamber, temperature, gamma, gasConstant) = fuel switch
        {
            FuelType.Kerosene => (7.0e6f, 2900.0f, 1.20f, 346.4f),
            FuelType.Methalox => (9.0e6f, 3200.0f, 1.20f, 377.9f),
            FuelType.Hydrolox => (6.0e6f, 3400.0f, 1.26f, 692.9f),
            FuelType.Hypergolic => (2.5e6f, 2600.0f, 1.24f, 346.4f),
            FuelType.Solid => (5.0e6f, 2800.0f, 1.18f, 307.9f),
            _ => (7.0e6f, 2900.0f, 1.20f, 346.4f),
        };

        return new NozzleParameters
        {
            ChamberPressure = chamber,
            AreaRatio = 15.0f,
            Gamma = gamma,
            ExitRadius = 0.28f,
            ChamberTemperature = temperature,
            GasConstant = gasConstant,
        };
    }
}

/// <summary>
///     Derived plume state, computed on the CPU once per engine per frame. Every field has a physical meaning:
///     the exit Mach number solves the area-ratio relation, the exit pressure comes from isentropic expansion,
///     the expansion angle comes from the Prandtl-Meyer function (under-expanded) or an oblique shock
///     (over-expanded), the shock-cell spacing comes from the Mach angle, and the Mach disk stand-off comes from
///     the pressure ratio. Ambient pressure therefore drives the whole shape instead of a separate "expansion"
///     knob.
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

    /// <summary>Exit velocity, m/s.</summary>
    public float ExitVelocity;

    /// <summary>Exit density, kg/m3.</summary>
    public float ExitDensity;

    /// <summary>Mass flow, kg/s (from p0 At / c*).</summary>
    public float MassFlow;

    /// <summary>Gas turning angle at the lip, radians. Positive expands outwards, negative contracts.</summary>
    public float ExpansionAngle;

    /// <summary>Tangent of <see cref="ExpansionAngle" />, clamped to a drawable cone.</summary>
    public float ExpansionTangent;

    /// <summary>Shock-cell spacing in metres (Mach-angle crossing of the exit radius).</summary>
    public float CellLength;

    /// <summary>Number of shock cells inside the visible plume.</summary>
    public float CellCount;

    /// <summary>Strength of the shock train, 0 when the ambient pressure is too low to reflect the waves.</summary>
    public float ShockStrength;

    /// <summary>Distance from the exit to the Mach disk, metres; 0 when there is no disk.</summary>
    public float MachDiskPosition;

    /// <summary>Mach disk radius, metres.</summary>
    public float MachDiskRadius;

    /// <summary>Mach disk contrast, 0..1. Fades out when the jet is near matched or in vacuum.</summary>
    public float MachDiskStrength;

    /// <summary>Length of the supersonic core, metres.</summary>
    public float CoreLength;

    /// <summary>Visible plume length, metres.</summary>
    public float PlumeLength;

    /// <summary>Asymptotic tangent of the visible envelope (turbulent mixing + residual expansion).</summary>
    public float MixingTangent;

    /// <summary>Jet boundary radius at the nozzle exit.</summary>
    public float BoundaryRadius;
}

/// <summary>Runtime state of one engine: geometry + how hard it is running + the air it burns in.</summary>
public struct PlumeInstance
{
    /// <summary>Nozzle exit plane centre, render space.</summary>
    public float3 Position;

    /// <summary>Exhaust direction, pointing away from the nozzle.</summary>
    public float3 Direction;

    /// <summary>0..1. Authored throttle: the value the engine settles at once it has started.</summary>
    public float Throttle;

    /// <summary>
    ///     Wall-clock second at which this engine's valves open, in the program's own time base; negative means
    ///     "already running", which is the authoring default and what every scene without a start sequence uses.
    ///     The program evaluates <see cref="EngineIgnition" /> against it once per frame.
    /// </summary>
    public float IgnitionTime;

    /// <summary>Light-up state, written by the program each frame from <see cref="EngineIgnition" />.</summary>
    public EngineIgnitionState Ignition;

    /// <summary>Authoring scale for the plume in vacuum, metres. The actual extent is derived from the mixing
    /// length (which shrinks with ambient pressure) and clamped to 0.30x .. 1.25x this value.</summary>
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
            IgnitionTime = -1.0f,
            Ignition = EngineIgnitionState.Running,
            Length = length,
            ExitRadius = exitRadius,
            Fuel = fuel,
            Nozzle = nozzle,
            AtmosphericPressure = 0.35f,
            Distortion = 0.7f,
            EmissionScale = 1.0f,
        };
    }

    /// <summary>
    ///     Throttle after the light-up transient: what the plume is actually running at right now. Scene code that
    ///     wants to know whether an engine is lit must use this rather than <see cref="Throttle" />, because the
    ///     authored value stays at its settled setting throughout the start sequence.
    /// </summary>
    public float EffectiveThrottle => Math.Clamp(Throttle * Ignition.Throttle, 0.0f, 1.0f);
}

/// <summary>
///     Per-plume push constants: exactly 8 float4, matching the shader's push block. The field itself is the solved
///     volume; these constants carry where to march, how to address that volume and the scaling that turns its
///     texel values into radiance.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PlumeConstants
{
    public float3 Apex;
    public float Length;

    public float3 Axis;
    public float ExitRadius;

    /// <summary>Lateral half width (m), axial clustering, lateral clustering, exit density.</summary>
    public float4 FieldDomain;

    /// <summary>
    ///     Shock cell length as a fraction of the box, shock strength (0..1), startup length fraction (0..1),
    ///     1 / ambient density. The first two drive the display diamonds (see PlumeShockCells), the third the
    ///     starting-shock gate that lets the flame extend instead of popping to full length on the first lit frame.
    /// </summary>
    public float4 FieldWindow;

    /// <summary>Linear colour of the non-continuum emission bands (OH/H2O, CH/C2, NO2).</summary>
    public float3 BandColor;

    /// <summary>
    ///     Emission gain: display calibration times the engine's relative mass flow, i.e. everything between the
    ///     shader's per-sample radiance and the frame's exposure.
    /// </summary>
    public float Emission;

    public float ExitTemperature;
    public float ChamberTemperature;
    public float Throttle;

    /// <summary>
    ///     Mass absorption coefficient, m2/kg, used only for the transmittance term. Per propellant, because soot
    ///     is what makes an exhaust optically thick.
    /// </summary>
    public float RadiantScale;

    public float Time;
    public float Distortion;
    public float SoftDistance;

    /// <summary>
    ///     Radius of the volume the shader actually marches through, metres. This is the physical envelope, not the
    ///     field's sampling window: the window is deliberately generous, and clipping the ray to it would spread
    ///     the fixed number of quadrature nodes over metres of empty gas.
    /// </summary>
    public float MarchRadius;

    /// <summary>Distance from the exit plane to the terrain along the axis, metres; 0 when there is no surface.</summary>
    public float ImpactDistance;

    /// <summary>Radius of the wall jet footprint, metres.</summary>
    public float WallJetRadius;

    /// <summary>Wall jet emission gain, 0 disables the layer.</summary>
    public float WallJetStrength;

    /// <summary>Height of the terrain plane in render space, metres.</summary>
    public float GroundHeight;

    /// <summary>
    ///     Spreading tangent of the box the solved field was built in. The pressure morph keeps the field's own gas
    ///     and stretches it onto the current pressure's envelope, so both tangents travel to the shader.
    /// </summary>
    public float FieldSpread;

    /// <summary>Spreading tangent the current ambient pressure calls for.</summary>
    public float TargetSpread;

    /// <summary>Axial stretch applied to the downstream half of the field, 1 when the two pressures agree.</summary>
    public float AxialStretch;

    /// <summary>Axial position where the stretch starts, metres from the exit plane.</summary>
    public float AxialAnchor;

    /// <summary>Ambient pressure the display gates (bands, afterburn, Mach disk) should believe, pascals.</summary>
    public float TargetAmbientPressure;

    /// <summary>Spare, keeps the push block a whole number of vec4s.</summary>
    public float MorphSpare0;

    public float MorphSpare1;

    public float MorphSpare2;
}

/// <summary>
///     What the renderer knows about the surface under a plume. Filled by the scene (an explicit ground plane),
///     not by the plume physics: the solver has no idea what is below the engine.
/// </summary>
public readonly struct PlumeTerrainInfo
{
    /// <summary>Distance from the nozzle exit to the surface along the exhaust axis, metres.</summary>
    public readonly float ImpactDistance;

    /// <summary>Height of the surface in render space, metres.</summary>
    public readonly float GroundHeight;

    /// <summary>Radial extent of the wall jet footprint, metres.</summary>
    public readonly float WallJetRadius;

    /// <summary>Wall jet emission gain, 0 when there is nothing to hit or the jet is too far away.</summary>
    public readonly float WallJetStrength;

    public PlumeTerrainInfo(float impactDistance, float groundHeight, float wallJetRadius, float wallJetStrength)
    {
        ImpactDistance = impactDistance;
        GroundHeight = groundHeight;
        WallJetRadius = wallJetRadius;
        WallJetStrength = wallJetStrength;
    }

    /// <summary>True when the plume actually reaches the surface.</summary>
    public bool HasImpact => ImpactDistance > 0.0f && WallJetStrength > 0.0f;
}

/// <summary>
///     Gas optics and the plume physics that the renderer feeds to the volume shader.
/// </summary>
public static class RocketPlume
{
    /// <summary>Sea-level ambient pressure, pascals.</summary>
    public const float SeaLevelPressure = 101_325.0f;

    /// <summary>Universal gas constant, J/(kmol K).</summary>
    private const float UniversalGasConstant = 8314.462618f;

    /// <summary>Air gas constant used only to estimate the ambient density for the mixing length.</summary>
    private const float AirGasConstant = 287.05f;

    /// <summary>Ambient temperature used for the same estimate, kelvin.</summary>
    private const float AmbientTemperature = 250.0f;

    /// <summary>Lowest ambient pressure the model resolves; keeps vacuum from producing infinities.</summary>
    private const float VacuumPressure = 1.0f;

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

    /// <summary>
    ///     Hue of the non-continuum emission, normalised to unit luminance. These are the band systems that
    ///     dominate a clean plume: OH(A-X, 306 nm) and H2O for hydrolox (blue-violet), CH(A-X, 431 nm) and
    ///     C2 Swan(516 nm) for hydrocarbons (blue-green), NO2/MMH for hypergolics (pink-orange), and the
    ///     Al2O3/Na continuum of a solid motor (yellow-white). <see cref="BandFraction" /> says how much of the
    ///     visible light comes from these bands rather than from soot; <see cref="Bands" /> folds the two
    ///     together, so the shader can recover the fraction from the colour's luminance without another slot.
    /// </summary>
    public static float3 BandColor(FuelType fuel) =>
        fuel switch
        {
            FuelType.Kerosene => new float3(0.35f, 1.15f, 0.45f),   // C2 Swan(516) + CH(431), green-blue
            FuelType.Methalox => new float3(0.35f, 0.62f, 1.65f),   // CH/C2/OH, blue-violet
            FuelType.Hydrolox => new float3(0.30f, 0.52f, 1.80f),   // OH(306) + H2O, blue
            FuelType.Hypergolic => new float3(1.78f, 0.75f, 0.93f), // NO2/MMH, pink-orange
            FuelType.Solid => new float3(1.27f, 0.99f, 0.38f),      // Al2O3 + Na D, yellow
            _ => new float3(1.0f),
        };

    /// <summary>
    ///     Fraction of the visible emission that comes from radical bands rather than the soot continuum. A
    ///     kerolox plume is soot-dominated (orange with green diamonds), a methalox one is mostly bands (blue),
    ///     and a hydrolox one has no soot at all, which is why it is nearly colourless in daylight and blue in
    ///     vacuum. The shader reads the fraction back out of <see cref="Bands" />.
    /// </summary>
    public static float BandFraction(FuelType fuel) =>
        fuel switch
        {
            FuelType.Kerosene => 0.16f,
            FuelType.Methalox => 0.85f,
            FuelType.Hydrolox => 0.96f,
            FuelType.Hypergolic => 0.55f,
            FuelType.Solid => 0.08f,
            _ => 0.30f,
        };

    /// <summary>Band colour premultiplied by its fraction, i.e. unit luminance times the band share.</summary>
    public static float3 Bands(FuelType fuel)
    {
        var hue = BandColor(fuel);
        var luminance = (0.2126f * hue.X) + (0.7152f * hue.Y) + (0.0722f * hue.Z);
        return hue * (BandFraction(fuel) / MathF.Max(luminance, 1.0e-4f));
    }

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
    ///     Mach number that isentropically expands from the chamber pressure to <paramref name="pressureRatio" />
    ///     (p0 / p). Used to find how far the jet would have to expand to match the ambient pressure.
    /// </summary>
    public static float MachFromPressureRatio(float pressureRatio, float gamma)
    {
        var exponent = (gamma - 1.0f) / gamma;
        var inner = MathF.Pow(MathF.Max(pressureRatio, 1.0f), exponent) - 1.0f;
        return MathF.Sqrt(MathF.Max((2.0f / (gamma - 1.0f)) * inner, 0.0f));
    }

    /// <summary>Prandtl-Meyer angle in radians (the turn available from Mach 1 to <paramref name="mach" />).</summary>
    public static float PrandtlMeyer(float mach, float gamma)
    {
        var m2 = MathF.Max(mach * mach, 1.000001f);
        var s = MathF.Sqrt((gamma + 1.0f) / (gamma - 1.0f));
        var a = MathF.Sqrt(((gamma - 1.0f) / (gamma + 1.0f)) * (m2 - 1.0f));
        return (s * MathF.Atan(a)) - MathF.Atan(MathF.Sqrt(m2 - 1.0f));
    }

    /// <summary>Normal-shock pressure ratio p2/p1 for an upstream Mach number.</summary>
    public static float NormalShockPressureRatio(float mach, float gamma)
    {
        var m2 = MathF.Max(mach * mach, 1.0f);
        return 1.0f + ((2.0f * gamma / (gamma + 1.0f)) * (m2 - 1.0f));
    }

    /// <summary>Normal-shock temperature ratio T2/T1 for an upstream Mach number.</summary>
    public static float NormalShockTemperatureRatio(float mach, float gamma)
    {
        var m2 = MathF.Max(mach * mach, 1.0f);
        var pressure = NormalShockPressureRatio(mach, gamma);
        var density = ((gamma + 1.0f) * m2) / (2.0f + ((gamma - 1.0f) * m2));
        return pressure / MathF.Max(density, 1.0e-4f);
    }

    /// <summary>
    ///     Flow deflection of the weak oblique shock that raises the static pressure by
    ///     <paramref name="pressureRatio" />. Returns 0 when no attached shock can provide that pressure.
    /// </summary>
    public static float ObliqueShockDeflection(float mach, float pressureRatio, float gamma)
    {
        var m2 = MathF.Max(mach * mach, 1.000001f);

        // p2/p1 = 1 + 2g/(g+1) (M^2 sin^2 b - 1)  ->  solve for the shock angle b.
        var sin2 = (((pressureRatio - 1.0f) * (gamma + 1.0f)) / (2.0f * gamma * m2)) + (1.0f / m2);
        if (sin2 >= 1.0f)
            return 0.0f; // a normal shock is the only solution: no flow deflection.

        var beta = MathF.Asin(MathF.Sqrt(MathF.Max(sin2, 0.0f)));
        var sinBeta = MathF.Sin(beta);
        var cosBeta = MathF.Cos(beta);
        var cos2Beta = (cosBeta * cosBeta) - (sinBeta * sinBeta);

        var numerator = 2.0f * (cosBeta / MathF.Max(sinBeta, 1.0e-4f)) * ((m2 * sinBeta * sinBeta) - 1.0f);
        var denominator = (m2 * (gamma + cos2Beta)) + 2.0f;
        return MathF.Atan(MathF.Max(numerator / denominator, 0.0f));
    }

    /// <summary>Hermite smoothstep over [edge0, edge1].</summary>
    public static float SmoothStep(float edge0, float edge1, float x)
    {
        var t = Math.Clamp((x - edge0) / MathF.Max(edge1 - edge0, 1.0e-6f), 0.0f, 1.0f);
        return t * t * (3.0f - (2.0f * t));
    }

    /// <summary>
    ///     Derives the complete visible plume state from the nozzle and the ambient pressure. This is the single
    ///     source of truth for the shape, the shock train, the Mach disk and the mixing envelope: the renderer
    ///     and the smoke test both consume it.
    /// </summary>
    public static PlumeShape ComputeShape(in PlumeInstance plume)
    {
        var nozzle = plume.Nozzle;
        var gamma = Math.Clamp(nozzle.Gamma, 1.05f, 1.7f);
        var gasConstant = nozzle.GasConstant > 1.0f
            ? nozzle.GasConstant
            : UniversalGasConstant / 24.0f;

        var areaRatio = MathF.Max(nozzle.AreaRatio, 1.0f);
        var throttle = plume.EffectiveThrottle;
        var chamberScale = Math.Clamp(plume.Ignition.ChamberScale, 0.0f, 1.25f);
        var exitRadius = MathF.Max(nozzle.ExitRadius, 1.0e-3f);
        var chamberTemperature = MathF.Max(nozzle.ChamberTemperature, 300.0f);

        // Throttling a pump-fed engine lowers the chamber pressure (and therefore the exit pressure) first; the
        // chamber temperature stays close to its design value. During the start the chamber pressure is still
        // climbing on top of the flow ramp, which is what makes the plume pinch and then bloom as it lights.
        var chamberPressure = MathF.Max(
            nozzle.ChamberPressure * MathF.Max(throttle, 0.02f) * MathF.Max(chamberScale, 0.02f),
            1.0f
        );

        var exitMach = ExitMach(areaRatio, gamma);
        var machTerm = 1.0f + (((gamma - 1.0f) * 0.5f) * exitMach * exitMach);
        var exitPressure = chamberPressure * MathF.Pow(machTerm, -gamma / (gamma - 1.0f));
        var exitTemperature = chamberTemperature / machTerm;
        var exitSoundSpeed = MathF.Sqrt(gamma * gasConstant * exitTemperature);
        var exitVelocity = exitMach * exitSoundSpeed;
        var exitDensity = exitPressure / (gasConstant * exitTemperature);

        var exitArea = MathF.PI * exitRadius * exitRadius;
        var throatArea = exitArea / areaRatio;

        // Characteristic velocity c* = p0 At / mdot. Derived from the gas state instead of a hard-coded 1600 m/s,
        // so hydrogen-rich exhaust (higher R) gets the larger c* it physically has.
        var cStar = MathF.Sqrt((gasConstant * chamberTemperature) / gamma)
            * MathF.Pow(2.0f / (gamma + 1.0f), 0.5f - (gamma / (gamma - 1.0f)));
        var massFlow = chamberPressure * throatArea / MathF.Max(cStar, 1.0f);

        var ambient = MathF.Max(plume.AtmosphericPressure, 0.0f) * SeaLevelPressure;
        ambient = MathF.Max(ambient, VacuumPressure);

        var pressureRatio = exitPressure / ambient;

        // --- Expansion / compression at the lip -------------------------------------------------------------
        // Under-expanded: the jet turns through the Prandtl-Meyer angle left between the exit Mach and the Mach
        // at which the flow would reach ambient pressure. Over-expanded: an oblique shock turns the flow into
        // itself. Both branches are governed by the same pressure ratio.
        float expansionAngle;
        if (pressureRatio >= 1.0f)
        {
            var targetMach = MachFromPressureRatio(chamberPressure / ambient, gamma);
            expansionAngle = PrandtlMeyer(MathF.Min(targetMach, 25.0f), gamma) - PrandtlMeyer(exitMach, gamma);
            expansionAngle = Math.Clamp(expansionAngle, 0.0f, 1.45f);
        }
        else
        {
            expansionAngle = -ObliqueShockDeflection(exitMach, ambient / exitPressure, gamma);
            expansionAngle = Math.Clamp(expansionAngle, -1.20f, 0.0f);
        }

        var expansionTangent = Math.Clamp(MathF.Tan(expansionAngle), -1.2f, 1.6f);

        // --- Shock train ------------------------------------------------------------------------------------
        // A pressure wave leaving the lip crosses the jet at the Mach angle, reflects off the axis and returns:
        // one cell is d_e * sqrt(M^2 - 1). The pressure-ratio correction captures the observed lengthening as
        // the jet becomes more underexpanded; it is deliberately weak (the spacing is set by M_e).
        var exitDiameter = 2.0f * exitRadius;
        var machAngleFactor = MathF.Sqrt(MathF.Max((exitMach * exitMach) - 1.0f, 0.0f));
        var mismatch = MathF.Abs(MathF.Log(MathF.Max(pressureRatio, 1.0e-3f)));
        var cellLength = MathF.Max(exitDiameter * machAngleFactor, 0.55f * exitDiameter);
        cellLength *= Math.Clamp(1.0f + (0.08f * mismatch), 0.75f, 2.50f);

        // Shock waves need something to reflect from. Below a few hundred pascals the ambient gas is too thin
        // to support a shock train: the jet becomes a free expansion with no barrel shocks and no Mach disk.
        var confinement = SmoothStep(5.0f, 200.0f, ambient);
        var shockStrength = Math.Clamp(MathF.Abs(pressureRatio - 1.0f) * confinement, 0.0f, 3.0f);

        // --- Visible length ---------------------------------------------------------------------------------
        // The luminous plume ends where turbulent mixing has slowed and cooled the gas. The mixing length scales
        // with the density ratio and the exit diameter; the authored Length is the vacuum reference extent.
        var ambientDensity = ambient / (AirGasConstant * AmbientTemperature);
        var densityRatio = exitDensity / MathF.Max(ambientDensity, 1.0e-8f);
        var mixingLength = exitDiameter * (14.0f + (1.5f * MathF.Min(exitMach, 8.0f)))
            * MathF.Sqrt(Math.Clamp(densityRatio, 1.0e-4f, 1.0e4f));

        var referenceLength = MathF.Max(plume.Length, 0.2f);
        var plumeLength = Math.Clamp(mixingLength, 0.30f * referenceLength, 1.25f * referenceLength);

        // A jet that has just lit has not filled its own plume yet: the starting shock runs down the box and the
        // visible gas grows with it. Without this the flame pops to full length on the first lit frame. The solver
        // push block carries the same fraction (see BuildSolvedConstants), so the analytic and solved paths extend
        // a plume on the same clock.
        plumeLength *= EngineIgnition.LengthFraction(plume.Ignition.ShockPhase);

        // --- Mach disk --------------------------------------------------------------------------------------
        // A normal shock can only stand in the jet once the expanded gas is cold/slow enough for the shock to
        // match ambient pressure; that is where the classic 0.67 d sqrt(pe/pa) stand-off comes from. It fades
        // in above pe/pa ~ 2 and disappears in vacuum because there is no back pressure to shock against.
        var machDiskStrength = SmoothStep(2.0f, 4.0f, pressureRatio) * confinement;

        // The first shock station is always defined: it is the Mach disk when one exists, and the first
        // expansion minimum of the cell train when it does not. The shader uses it to anchor the cell phase.
        // Even the no-disk anchor has to stay inside the visible plume: in vacuum the cell length exceeds the
        // envelope, and a station beyond the flame only produced dead draws.
        var machDiskPosition = MathF.Min(0.55f * cellLength, 0.75f * plumeLength);
        var machDiskRadius = 0.0f;

        if (machDiskStrength > 0.005f)
        {
            machDiskPosition = 0.67f * exitDiameter * MathF.Sqrt(MathF.Max(pressureRatio, 1.0f));

            // In a thin atmosphere the shock cell is longer than the visible plume; clamping with an unordered
            // pair throws ("min > max") and used to kill the frame at ~32 km. The visible envelope is the hard
            // limit, so the floor is pulled down to the ceiling instead of trusting the cell length.
            var machDiskCeiling = 0.75f * plumeLength;
            var machDiskFloor = MathF.Min(0.55f * cellLength, machDiskCeiling);
            machDiskPosition = Math.Clamp(machDiskPosition, machDiskFloor, machDiskCeiling);
            machDiskRadius = exitRadius
                * Math.Clamp(0.55f + (0.14f * MathF.Log(MathF.Max(pressureRatio, 1.0f))), 0.35f, 1.50f);
        }

        // The supersonic core survives for a few cells when there is no Mach disk, and ends at the disk when
        // there is one; everything past it is a subsonic, turbulent plume.
        var coreLength = MathF.Min(
            plumeLength,
            MathF.Max(machDiskPosition + (0.5f * cellLength), 3.5f * cellLength)
        );
        var cellCount = Math.Clamp(coreLength / MathF.Max(cellLength, 1.0e-3f), 0.5f, 12.0f);

        // --- Envelope ---------------------------------------------------------------------------------------
        // The visible edge follows the free expansion near the lip and relaxes to the turbulent spreading angle
        // farther out. In a thin atmosphere the free-expansion angle survives much farther, so the plume keeps
        // ballooning; at sea level the ambient gas confines it to a narrow mixing cone.
        var ambientFraction = Math.Clamp(ambient / MathF.Max(exitPressure, 1.0f), 0.0f, 1.0f);
        var freeTangent = MathF.Max(expansionTangent, 0.0f);
        var mixingTangent = MathF.Max(0.12f, freeTangent * (1.0f - ambientFraction));
        mixingTangent = MathF.Min(mixingTangent, 0.60f);

        return new PlumeShape
        {
            ExitMach = exitMach,
            ExitPressure = exitPressure,
            PressureRatio = pressureRatio,
            ExitTemperature = exitTemperature,
            ExitVelocity = exitVelocity,
            ExitDensity = exitDensity,
            MassFlow = massFlow,
            ExpansionAngle = expansionAngle,
            ExpansionTangent = expansionTangent,
            CellLength = cellLength,
            CellCount = cellCount,
            ShockStrength = shockStrength,
            MachDiskPosition = machDiskPosition,
            MachDiskRadius = machDiskRadius,
            MachDiskStrength = machDiskStrength,
            CoreLength = coreLength,
            PlumeLength = plumeLength,
            MixingTangent = mixingTangent,
            BoundaryRadius = exitRadius,
        };
    }

    /// <summary>Reference engine for the radiance normalisation: 0.28 m exit, area ratio 15, 7 MPa.</summary>
    private static readonly float ReferenceMassFlow = ComputeReferenceMassFlow();

    private static float ComputeReferenceMassFlow()
    {
        var nozzle = NozzleParameters.Default(FuelType.Kerosene);
        var gamma = nozzle.Gamma;
        var exitMach = ExitMach(nozzle.AreaRatio, gamma);
        var machTerm = 1.0f + (((gamma - 1.0f) * 0.5f) * exitMach * exitMach);
        var exitTemperature = nozzle.ChamberTemperature / machTerm;
        var cStar = MathF.Sqrt((nozzle.GasConstant * nozzle.ChamberTemperature) / gamma)
            * MathF.Pow(2.0f / (gamma + 1.0f), 0.5f - (gamma / (gamma - 1.0f)));
        var exitArea = MathF.PI * nozzle.ExitRadius * nozzle.ExitRadius;
        var throatArea = exitArea / nozzle.AreaRatio;
        return nozzle.ChamberPressure * throatArea / cStar;
    }

    /// <summary>
    ///     Mass absorption coefficient of the exhaust, m2/kg. Soot dominates the visible optical depth; a clean
    ///     hydrogen plume barely absorbs anything, which is why a hydrolox core stays readable behind its own
    ///     sheath while a kerosene plume hides what is behind it. This only feeds the transmittance term - what a
    ///     sample emits is set by <see cref="PlumeConstants.Emission" /> and the local temperature.
    /// </summary>
    public static float Absorption(FuelType fuel) =>
        fuel switch
        {
            FuelType.Kerosene => 5.0f,
            FuelType.Methalox => 3.0f,
            FuelType.Hydrolox => 1.2f,
            FuelType.Hypergolic => 3.6f,
            FuelType.Solid => 7.0f,
            _ => 4.0f,
        };

    /// <summary>
    ///     Relative mass flow of one engine, normalised to the reference engine. This is the engine's display
    ///     emission gain: a bigger or hotter engine is brighter because it moves more gas, not because a hand-tuned
    ///     number says so. The local temperature law still decides the colour and the falloff inside the plume.
    /// </summary>
    public static float RadiantScale(in PlumeInstance plume)
    {
        var shape = ComputeShape(plume);
        return (shape.MassFlow / ReferenceMassFlow) * plume.EffectiveThrottle;
    }

    /// <summary>
    ///     Depth of the per-pixel lightness boil, as a fraction of the pixel's radiance. A real plume never holds a
    ///     pixel value still: unresolved eddies change the optical depth fast enough to read as shimmer, and a
    ///     perfectly stable render reads as a painted cone. The modulation is a scalar, so it changes how deep a
    ///     pixel is without touching its hue. Keep it small - this is a boil, not a strobe.
    /// </summary>
    public const float FlickerDepth = 0.22f;

    /// <summary>
    ///     How fast the coherent part of the boil streams down the jet, in noise-texture units per second. The
    ///     pattern is looked up in the plume's own frame, so this is what makes the shimmer travel with the gas
    ///     instead of sitting on the screen.
    /// </summary>
    public const float FlickerScrollRate = 16.0f;

    /// <summary>
    ///     How often the per-pixel part of the boil re-rolls, hertz. It is stepped, not scrolled: a fixed-rate
    ///     re-roll is what reads as random, and anything much slower reads as a pattern moving across the flame.
    /// </summary>
    public const float FlickerStepRate = 23.0f;

    /// <summary>
    ///     Relative weight of the coherent octaves against the per-pixel grain. The coherent part carries the fluid
    ///     look; the grain adds the sub-pixel randomness that a volume integral cannot resolve.
    /// </summary>
    public const float FlickerCoherentWeight = 0.78f;

    /// <summary>
    ///     How fast the sub-grid eddies stream downstream, in noise tiles per second. This is the visible flow rate,
    ///     not the gas velocity (a real plume crosses itself in about a third of a millisecond, which no frame rate
    ///     can show); it is uniform along the jet, because a rate taken from the local Mach number would shear the
    ///     noise phase across every shock.
    /// </summary>
    public const float EddyScrollRate = 9.0f;

    /// <summary>
    ///     Amplitude of the shear-layer displacement, as a fraction of the local envelope radius. It applies only in
    ///     a band around the visible boundary and is zero on the axis, so the flame edge folds while the body of the
    ///     jet stays put. A value near or above one would move the whole plume, which is the failure this constant
    ///     exists to prevent.
    /// </summary>
    public const float EddyDisplacement = 0.34f;

    /// <summary>
    ///     Strength of the eddy contrast on emission and absorption, as a multiplier around one. Zero would give the
    ///     smooth cone the effect exists to break up; values above one invert the emission of the gaps.
    /// </summary>
    public const float EddyContrast = 0.60f;

    /// <summary>
    ///     How far the flame edge moves in and out, in units of the smoke-fade parameter (the same units as the
    ///     0.72 radial fade start). It is the only geometric motion of the silhouette, and it is applied at the
    ///     boundary only.
    /// </summary>
    public const float EdgeNibble = 0.34f;

    /// <summary>
    ///     Peak temperature of the afterburning shear layer. The exhaust leaves the nozzle cold (about 1 300 K);
    ///     the bright part of the plume is residual fuel burning with ambient oxygen, so the peak falls as the
    ///     ambient density (and therefore the oxygen supply) falls.
    /// </summary>
    public static float AfterburnTemperature(in PlumeInstance plume, in PlumeShape shape)
    {
        var oxygen = Math.Clamp(1.0f / (1.0f + (0.35f * shape.PressureRatio)), 0.02f, 0.95f);
        var fuel = plume.Fuel switch
        {
            FuelType.Kerosene => 0.74f,
            FuelType.Methalox => 0.66f,
            FuelType.Hydrolox => 0.82f,
            FuelType.Hypergolic => 0.60f,
            FuelType.Solid => 0.70f,
            _ => 0.68f,
        };

        var peak = plume.Nozzle.ChamberTemperature * (0.50f + (0.35f * fuel * oxygen));
        return Math.Clamp(peak, 1200.0f, 3600.0f);
    }

    /// <summary>
    ///     Derives what the surface under a plume looks like from the engine state: the axial distance to a ground
    ///     plane, the footprint of the wall jet and how strongly it radiates.
    ///     <para>
    ///         The wall jet figures are empirical: the radial footprint takes the classic
    ///         <c>2 d_e sqrt(pe/pa)</c> scaling for the barrel the jet would have reached, and the strength decays
    ///         over roughly eight exit diameters because a plume that stops half a metre short of the ground only
    ///         grazes it. None of this is a solved flow field, so do not read physics into the constants.
    ///     </para>
    /// </summary>
    public static PlumeTerrainInfo ComputeTerrain(in PlumeInstance plume, float groundHeight, bool hasGround)
    {
        if (!hasGround)
            return default;

        var axis = float3.Normalize(plume.Direction);
        var exitRadius = MathF.Max(plume.ExitRadius, 0.02f);
        var apex = plume.Position;

        // Only a plume that actually points down at the surface can impinge on it.
        if (axis.Y > -0.15f || apex.Y <= groundHeight)
            return default;

        var height = (apex.Y - groundHeight) / -axis.Y;
        if (height <= 0.0f)
            return default;

        var shape = ComputeShape(plume);
        var pressureRatio = MathF.Max(shape.PressureRatio, 1.0f);

        var radius = exitRadius * Math.Clamp(2.0f * MathF.Sqrt(pressureRatio), 1.5f, 12.0f);
        var strength = Math.Clamp(MathF.Exp(-height / (8.0f * exitRadius)), 0.0f, 1.0f);

        return new PlumeTerrainInfo(height, groundHeight, radius, strength);
    }

    /// <summary>
    ///     Display calibration on the analytic shock-cell length. The solver's over-expanded cells come out about
    ///     28% shorter than the Mach-angle estimate: at sea level the solved exhaust-density peaks sit at 0.76, 2.19
    ///     and 3.43 m, while the analytic cell is 1.87 m. The crossing accents are placed on the observed train so
    ///     they land on the compressions instead of halfway between them.
    /// </summary>
    public const float ShockCellDisplayScale = 0.72f;

    /// <summary>
    ///     Mass absorption coefficient where the Mach-disk contrast starts to fall, m2/kg. A clean exhaust (hydrolox,
    ///     1.2) is below it; sooty kerosene (5.0) is above it. The shader reads the same numbers.
    /// </summary>
    public const float MachDiskSootLow = 1.0f;

    /// <summary>Mass absorption coefficient where the Mach-disk contrast has fully collapsed, m2/kg.</summary>
    public const float MachDiskSootHigh = 5.5f;

    /// <summary>Mach-disk contrast multiplier for a clean propellant (hydrolox).</summary>
    public const float MachDiskContrastClean = 1.60f;

    /// <summary>Mach-disk contrast multiplier for a soot-dominated propellant (kerosene, solid).</summary>
    public const float MachDiskContrastSoot = 0.30f;

    /// <summary>
    ///     Per-cell decay of the shock-crossing accent, in nepers per cell. The first Mach disk is the strongest;
    ///     each downstream crossing has given more of its compression to the mixing layer, so the chain fades
    ///     instead of reading as a row of equal beads.
    /// </summary>
    public const float MachDiskCellDecay = 0.45f;

    /// <summary>
    ///     How strongly the shock crossings stand out for a propellant. The crossing is a compression, so it is
    ///     brighter and whiter than the gas around it; whether it is visible is contrast against that gas. A clean
    ///     hydrolox plume is nearly transparent and shows bright knots, while a sooty kerosene column swallows them.
    ///     The shader mirrors this mapping from the absorption coefficient it already receives.
    /// </summary>
    public static float MachDiskContrast(FuelType fuel) => MachDiskContrast(Absorption(fuel));

    /// <summary>Mach-disk contrast for a mass absorption coefficient, m2/kg.</summary>
    public static float MachDiskContrast(float absorption)
    {
        var soot = SmoothStep(MachDiskSootLow, MachDiskSootHigh, absorption);
        return MachDiskContrastClean + ((MachDiskContrastSoot - MachDiskContrastClean) * soot);
    }

    /// <summary>
    ///     Push constants for the solved path. The geometry comes from the solver box (which is the same space the
    ///     compute field lives in), so the volume shader can address the three dimensional texture by position
    ///     alone. <paramref name="convergence" /> fades a freshly started solve in instead of popping.
    ///     <para>
    ///         <paramref name="fieldAtmosphericPressure" /> is the ambient pressure the solved field was built at.
    ///         The display keeps that field and morphs its gas onto the envelope the <em>current</em> pressure calls
    ///         for (see <see cref="PlumeConstants.FieldSpread" /> and the shaders' <c>PlumeVolumeCoord</c>), so a
    ///         pressure sweep moves the flame immediately instead of waiting for the march to re-establish it.
    ///     </para>
    /// </summary>
    public static PlumeConstants BuildSolvedConstants(
        in PlumeInstance plume,
        float softDistance,
        float time,
        in PlumeSimDomain domain,
        float fieldAtmosphericPressure,
        in PlumeTerrainInfo terrain,
        float convergence
    )
    {
        var axis = float3.Normalize(plume.Direction);
        var throttle = Math.Clamp(plume.Throttle, 0.0f, 1.0f);
        var exitRadius = MathF.Max(plume.ExitRadius, 0.01f);

        // The shock-cell phase the display draws is the settled-geometry one: during light-up the chamber pressure
        // ramps, and a cell length that moved with it would make the diamonds breathe for a quarter of a second.
        var settled = plume;
        settled.Ignition = EngineIgnitionState.Running;

        // The target envelope: the box the current ambient pressure would produce. The solver keeps its own box
        // (frozen at the field pressure), so this is the shape the display morphs the solved gas onto.
        var targetShape = ComputeShape(settled);
        var targetDomain = PlumeSimDomain.Create(settled, terrain);

        var fieldPlume = settled;
        fieldPlume.AtmosphericPressure = fieldAtmosphericPressure;
        var fieldShape = ComputeShape(fieldPlume);

        var targetLength = MathF.Max(targetDomain.Length, 0.05f);
        var fieldLength = MathF.Max(domain.Length, 0.05f);

        // The near field (barrel shock, first cells) is not stretched: the shock-cell spacing is set by the exit
        // Mach number, not by the ambient pressure. Only the downstream mixing tail follows the envelope, which is
        // why the anchor sits a quarter of the way down the box.
        var anchor = 0.25f * MathF.Min(targetLength, fieldLength);
        var axialStretch = (targetLength - anchor) / MathF.Max(fieldLength - anchor, 1.0e-3f);

        var targetAmbient = MathF.Max(
            MathF.Max(plume.AtmosphericPressure, 0.0f) * SeaLevelPressure,
            1.0f
        );

        return new PlumeConstants
        {
            Apex = plume.Position,
            Length = targetLength,
            Axis = axis,
            ExitRadius = exitRadius,
            FieldDomain = new float4(
                MathF.Max(domain.HalfWidth, 0.05f),
                domain.AxialClustering,
                PlumeSimDomain.LateralClustering,
                // Exit density, so the shader can tell dense core gas from the rarefied cloud a low-pressure solve
                // expands into. The lateral cell count used to live here and was never read.
                MathF.Max(domain.InflowDensity, 1.0e-9f)
            ),
            FieldWindow = new float4(
                // Shock cell length as a fraction of the visible envelope: the display draws the crossings on this
                // phase. Normalised by the target length so the accent follows the pressure, like the morph does.
                Math.Clamp(
                    (targetShape.CellLength * ShockCellDisplayScale) / MathF.Max(targetLength, 0.1f),
                    0.005f,
                    0.5f
                ),
                // How hard the pressure mismatch drives the cells, 0 for a matched jet.
                Math.Clamp(targetShape.ShockStrength / 0.6f, 0.0f, 1.0f),
                // Starting shock progress: the visible flame is gated to this fraction of the box and sweeps to one
                // in about a tenth of a second, so the establishment is a start sequence rather than a slow fill.
                EngineIgnition.LengthFraction(plume.Ignition.ShockPhase),
                // 1 / ambient density: the shader divides the solved density ratio by it to recover the exhaust mass
                // fraction, which is what decides whether a sample is part of the jet or a trace the solve smeared
                // across the box.
                1.0f / MathF.Max(domain.AmbientDensity, 1.0e-12f)
            ),
            BandColor = Bands(plume.Fuel),
            // The solved field already carries how much gas is on the ray, so this is a display gain, not a shape
            // knob. It used to be divided by the box length to keep a hundred-metre vacuum plume from blowing out;
            // the box is now sized in exit diameters (at most 34), so the spread across the whole ambient range is
            // less than two to one and the gain can stay a constant.
            // Emission gain for the solved field, folded together with the engine's relative mass flow: the volume
            // integrator adds j * exhaust mass * ds, which is a physical radiance, so the only free number left is
            // the display calibration against the reference engine.
            //
            // The thin-atmosphere factor is a calibration with a physical reading, not a fudge: a rarefied plume
            // radiates mostly through non-continuum bands and recombination, which this model carries as a band
            // colour scaled by exhaust mass and therefore under-represents per unit mass. It is monotone in ambient
            // pressure, does nothing at sea level, and is replaced by the spectral model in R4. It used to be 3.5x
            // at vacuum; with the radical-band emitter now carrying that part of the spectrum explicitly, the
            // remaining correction is much smaller.
            Emission = 8.0f * MathF.Max(plume.EmissionScale, 0.0f) * Math.Clamp(convergence, 0.0f, 1.0f)
                * MathF.Max(plume.Ignition.Combustion, 0.0f) * RadiantScale(plume)
                * (1.0f + (0.75f * Math.Clamp((0.05f - plume.AtmosphericPressure) / 0.05f, 0.0f, 1.0f))),
            // Absorption coefficient, m2/kg. The solved field stores absolute exhaust mass, so this is the real
            // quantity; it never scales the emission any more.
            RadiantScale = Absorption(plume.Fuel),
            ExitTemperature = domain.InflowTemperature,
            ChamberTemperature = MathF.Max(plume.Nozzle.ChamberTemperature, 300.0f),
            Throttle = throttle,
            Time = time,
            Distortion = Math.Clamp(plume.Distortion, 0.0f, 1.0f),
            SoftDistance = MathF.Max(softDistance, 0.05f),
            MarchRadius = EmissiveRadius(targetShape, targetDomain),
            ImpactDistance = terrain.HasImpact ? terrain.ImpactDistance : 0.0f,
            WallJetRadius = terrain.WallJetRadius,
            WallJetStrength = terrain.WallJetStrength,
            GroundHeight = terrain.GroundHeight,
            FieldSpread = Math.Clamp(fieldShape.MixingTangent, 0.03f, 0.8f),
            TargetSpread = Math.Clamp(targetShape.MixingTangent, 0.03f, 0.8f),
            AxialStretch = Math.Clamp(axialStretch, 0.20f, 5.0f),
            AxialAnchor = anchor,
            TargetAmbientPressure = targetAmbient,
        };
    }

    /// <summary>
    ///     Radius of the gas that actually glows, metres: the lip radius plus the mixing-layer spread over the
    ///     visible envelope, not the box width. Marching 96 samples across a box that is several times wider than
    ///     its own plume spends most of them on gas the exhaust gate throws away.
    /// </summary>
    private static float EmissiveRadius(in PlumeShape shape, in PlumeSimDomain domain)
    {
        var spread = Math.Clamp(shape.MixingTangent, 0.10f, 0.22f);
        var radius = domain.ExitRadius + (domain.Length * spread);

        // The lip can be a large fraction of the box in vacuum; order the bounds so a narrow domain cannot throw.
        var floor = MathF.Min(domain.ExitRadius * 1.5f, domain.HalfWidth);
        return Math.Clamp(radius * 1.35f, floor, domain.HalfWidth);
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
