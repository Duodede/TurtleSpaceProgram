using System;
using System.Runtime.InteropServices;
using Brutal.Numerics;
using ProjectTurtle.Sim;

namespace ProjectTurtle.Render;

/// <summary>
///     Push constants of the plume solver stages: eight <c>vec4</c>, i.e. 128 bytes, matching the shader's
///     <c>SimPush</c> block one for one. 128 bytes is the size Vulkan guarantees every implementation provides,
///     so this is the ceiling; anything more would need a uniform buffer instead.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PlumeSimConstants
{
    /// <summary>x = axial extent (m), y = lateral half width (m), z = axial clustering, w = lateral clustering.</summary>
    public float4 Domain;

    /// <summary>x, y = lateral resolution, z = axial resolution, w = read base in floats.</summary>
    public float4 Grid;

    /// <summary>
    ///     x = write base in floats, y = physical time step (s), z = physical steps taken so far, w = local CFL for a
    ///     pseudo-time step (0 keeps the global physical step).
    /// </summary>
    public float4 Live;

    /// <summary>x = exit density, y = exit velocity, z = exit pressure, w = exit temperature.</summary>
    public float4 Inflow;

    /// <summary>x = ambient density, y = ambient pressure, z = ambient temperature, w = ratio of specific heats.</summary>
    public float4 Ambient;

    /// <summary>x = exit radius (m), y = gas constant of the exhaust, z = density floor, w = lip expansion tangent.</summary>
    public float4 Geometry;

    /// <summary>
    ///     The physical envelope every cell is projected back into after each step: x = highest static temperature
    ///     (a hair above the chamber stagnation value), y = highest pressure, z = lowest temperature, w = lowest
    ///     pressure. Without it one locally bad cell is enough to seed a pressure that the next step doubles again.
    /// </summary>
    public float4 Limits;

    /// <summary>
    ///     Remap stage only: the previous domain (length, half width, axial clustering, lateral clustering). The
    ///     current domain travels in <see cref="Domain" />, so this is the only spare vec4 the remap needs.
    /// </summary>
    public float4 Extra;
}

/// <summary>
///     One engine's solver box, in the jet's own frame: <c>z</c> runs from the exit plane along the axis, the
///     lateral axes are symmetric about it.
///     <para>
///         The box is sized in nozzle exit <em>diameters</em>, not in the baked field's sampling window. That size is
///         what the two length scales in a rocket plume actually scale with: the shock cells are
///         <c>d sqrt(M_e^2 - 1)</c> long, the Mach disk stands at <c>0.67 d sqrt(p_e/p_a)</c>, and the mixing region
///         grows from the exit diameter. Deriving the box from the baked envelope instead made a vacuum plume a
///         hundred metres long, and a hundred-metre box at a fixed cell count cannot resolve a half-metre nozzle at
///         all - which is exactly where the under-expanded cases used to fall apart.
///     </para>
///     <para>
///         The grid is quadratically clustered towards the exit plane and the axis, so the near field (where the
///         expansion fan, the barrel shock and the Mach disk live) is resolved and the far field (a diffuse, cold
///         wake) is not paid for. The clustering fractions are derived from the geometry rather than authored, so
///         every ambient pressure gets the same cells across the nozzle radius.
///     </para>
/// </summary>
public readonly struct PlumeSimDomain
{
    /// <summary>Lateral cells per side (the box is square in the two lateral axes).</summary>
    public const int DefaultGridLateral = 96;

    /// <summary>Cells along the axis.</summary>
    public const int DefaultGridAxial = 112;

    /// <summary>
    ///     Fraction of the spacing that survives next to the axis. A quadratic stretch grows the cell width
    ///     linearly, so the ratio between neighbours is <c>1 + 4(1-a)/(n a)</c>: at 0.34 with 128 cells that is a
    ///     smooth 6% per cell. Much smaller values buy near-axis resolution at the price of a sudden jump between
    ///     neighbours, which the local time step cannot absorb.
    /// </summary>
    public const float LateralClustering = 0.34f;

    /// <summary>Ambient temperature the box is filled with, kelvin.</summary>
    public const float AmbientTemperature = 250.0f;

    /// <summary>Lowest ambient pressure the model resolves; keeps vacuum from producing infinities.</summary>
    private const float VacuumPressure = 0.5f;

    /// <summary>
    ///     Relative change in box length or half width at which the field in a slot is no longer a valid initial
    ///     condition and has to be re-seeded, 0..1. The vacuum box is 34 exit diameters against the sea-level 22,
    ///     so a pressure sweep crosses this several times; small changes relax without a reset.
    /// </summary>
    public const float ReseedGeometryFraction = 0.10f;

    /// <summary>
    ///     Ambient-pressure change, in decades, that by itself invalidates the field. At low pressure the box
    ///     saturates at 34 diameters while the density keeps falling, so length alone stops triggering exactly
    ///     where the vacuum plume differs most from the sea-level one.
    /// </summary>
    public const float ReseedAmbientDecades = 0.60f;

    /// <summary>Shortest and longest box, in exit diameters.</summary>
    public const float MinLengthInDiameters = 16.0f;

    public const float MaxLengthInDiameters = 34.0f;

    /// <summary>
    ///     Narrowest spreading angle the box is widened for. It used to be 0.18 on the reasoning that a turbulent jet
    ///     spreads at roughly 0.2; that is the *far-field* cone of an incompressible jet. A sea-level rocket plume is
    ///     a supersonic column for several diameters first, and sizing its seed at 0.18 from the lip fanned the gas
    ///     out immediately - which is exactly what "the plume spreads too early" looks like. At sea level the analytic
    ///     envelope is 0.12, so let the box follow it and keep the width margin for the mixing layer itself.
    /// </summary>
    public const float MinSpreadTangent = 0.10f;

    /// <summary>Axial cells per side of the exit plane the clustering is tuned for.</summary>
    private const float AxialCellsPerRadius = 4.0f;

    public PlumeSimDomain(
        int gridX,
        int gridY,
        int gridZ,
        float length,
        float halfWidth,
        float exitRadius,
        float gamma,
        float gasConstant,
        float inflowDensity,
        float inflowPressure,
        float inflowVelocity,
        float inflowTemperature,
        float ambientDensity,
        float ambientPressure,
        float expansionTangent
    )
    {
        GridX = gridX;
        GridY = gridY;
        GridZ = gridZ;
        Length = length;
        HalfWidth = halfWidth;
        ExitRadius = exitRadius;
        Gamma = gamma;
        GasConstant = gasConstant;
        InflowDensity = inflowDensity;
        InflowPressure = inflowPressure;
        InflowVelocity = inflowVelocity;
        InflowTemperature = inflowTemperature;
        AmbientDensity = ambientDensity;
        AmbientPressure = ambientPressure;
        ExpansionTangent = expansionTangent;

        AxialClustering = AxialClusterFraction(length, exitRadius, gridZ);
        DensityFloor = MathF.Max(ambientDensity * 0.02f, 1.0e-9f);
    }

    public int GridX { get; }

    public int GridY { get; }

    public int GridZ { get; }

    /// <summary>Axial extent of the box, metres: the exit plane sits at zero and the tail at <see cref="Length" />.</summary>
    public float Length { get; }

    /// <summary>Lateral half extent, metres.</summary>
    public float HalfWidth { get; }

    public float ExitRadius { get; }

    public float Gamma { get; }

    public float GasConstant { get; }

    public float InflowDensity { get; }

    public float InflowPressure { get; }

    public float InflowVelocity { get; }

    public float InflowTemperature { get; }

    public float AmbientDensity { get; }

    public float AmbientPressure { get; }

    /// <summary>Tangent of the Prandtl-Meyer turn at the lip; the seed field opens at this angle.</summary>
    public float ExpansionTangent { get; }

    /// <summary>Quadratic clustering fraction along the axis.</summary>
    public float AxialClustering { get; }

    /// <summary>Lowest density the solver allows anywhere, kg/m3.</summary>
    public float DensityFloor { get; }

    /// <summary>Cells in one half of the ping-pong state buffer.</summary>
    public int CellCount => GridX * GridY * GridZ;

    /// <summary>Floats per cell in the state buffer: rho, three momentum components, energy, fuel mass.</summary>
    public const int StateChannels = 6;

    /// <summary>
    ///     Floats in one half of the state buffer. The shader indexes the buffer in floats, so the read and write
    ///     bases the solver stages receive are float offsets, not cell offsets.
    /// </summary>
    public int StateFloats => CellCount * StateChannels;

    /// <summary>
    ///     Courant number the solver runs at. MUSCL + HLLC with the Einfeldt wave speeds stays stable well past 0.5;
    ///     every state is projected back into the physical envelope after each step, so pushing it costs accuracy
    ///     (the shock train gets a little softer) rather than blowing the field up. Higher is faster in simulated
    ///     seconds, which is the thing in short supply at 3 km/s.
    /// </summary>
    public const float Cfl = 0.70f;

    /// <summary>
    ///     One physical time step that is stable everywhere in the box, seconds.
    ///     <para>
    ///         This is a <em>real</em> time step, not a local one. A local step relaxes every cell towards the steady
    ///         jet on its own clock and then stops: the field becomes a still photograph with an animated noise
    ///         pattern over it. Marching one global <c>dt</c> instead means the field keeps advancing in simulated
    ///         seconds, so the jet streams, sheds and wobbles the way the equations say it does.
    ///     </para>
    ///     <para>
    ///         The bound uses the worst case anywhere in the box rather than a reduction over the grid: every state
    ///         is projected into the physical envelope after each step (see the step shader), so no cell can travel
    ///         faster than the stagnation speed of sound plus the speed the stagnation enthalpy allows. Sizing it
    ///         from the smallest cell and that speed costs some efficiency in the coarse far field and buys a
    ///         guarantee that the step is stable for the whole box.
    ///     </para>
    /// </summary>
    public float TimeStep
    {
        get
        {
            var stagnation = MaxTemperature;
            var sound = MathF.Sqrt(Gamma * GasConstant * stagnation);
            var speed = MathF.Sqrt(2.0f * Gamma / MathF.Max(Gamma - 1.0f, 1.0e-3f) * GasConstant * stagnation);
            var wave = sound + speed;

            var lateral = HalfWidth * LateralClustering * 2.0f / GridX;
            var axial = Length * AxialClustering / GridZ;
            var rate = (2.0f * wave / MathF.Max(lateral, 1.0e-6f)) + (wave / MathF.Max(axial, 1.0e-6f));
            return Math.Clamp(Cfl / MathF.Max(rate, 1.0e-9f), 1.0e-9f, 1.0e-2f);
        }
    }

    /// <summary>
    ///     How long the jet takes to cross its own box at the exit velocity, in simulated seconds. This is what the
    ///     warm-up fade is measured against, because the field is now a march in time rather than a relaxation with a
    ///     convergence budget.
    /// </summary>
    public float CrossingTime => Length / MathF.Max(InflowVelocity, 1.0f);

    /// <summary>Highest static temperature anywhere in the field, kelvin: the chamber stagnation value plus slack.</summary>
    public float MaxTemperature
    {
        get
        {
            var mach = InflowVelocity / MathF.Max(MathF.Sqrt(Gamma * GasConstant * InflowTemperature), 1.0e-3f);
            var stagnation = InflowTemperature * (1.0f + (((Gamma - 1.0f) * 0.5f) * mach * mach));
            return MathF.Max(stagnation * 1.15f, AmbientTemperature * 2.0f);
        }
    }

    /// <summary>Highest static pressure anywhere in the field, pascals.</summary>
    public float MaxPressure
    {
        get
        {
            var mach = InflowVelocity / MathF.Max(MathF.Sqrt(Gamma * GasConstant * InflowTemperature), 1.0e-3f);
            var stagnation = InflowPressure
                * MathF.Pow(1.0f + (((Gamma - 1.0f) * 0.5f) * mach * mach), Gamma / (Gamma - 1.0f));
            return MathF.Max(stagnation * 1.2f, InflowPressure * 1.5f);
        }
    }

    /// <summary>Lowest static temperature anywhere in the field, kelvin.</summary>
    public float MinTemperature => MathF.Max(AmbientTemperature * 0.35f, 40.0f);

    /// <summary>Lowest static pressure anywhere in the field, pascals.</summary>
    public float MinPressure => MathF.Max(AmbientPressure * 0.20f, 1.0e-2f);

    /// <summary>
    ///     Clustering fraction that puts the first axial cell at <c>exitRadius / AxialCellsPerRadius</c>, clamped to
    ///     a range that keeps the stretch well behaved. The inverse of the mapping the shader uses:
    ///     <c>h0 = length (a/n + (1-a)/n^2)</c>.
    /// </summary>
    public static float AxialClusterFraction(float length, float exitRadius, int gridZ)
    {
        var n = Math.Max(gridZ, 4);
        var target = exitRadius / AxialCellsPerRadius;
        var unit = length / n;
        var fraction = ((target / unit) - (1.0f / n)) / (1.0f - (1.0f / n));
        return Math.Clamp(fraction, 0.12f, 0.95f);
    }

    /// <summary>Quadratic stretch of one normalized coordinate; the shader's <c>SimStretch</c>.</summary>
    public static float Stretched(float eta, float a) => (a * eta) + ((1.0f - a) * eta * eta);

    /// <summary>Inverse of <see cref="Stretched" />; the display shader's <c>PlumeUnstretch</c>.</summary>
    public static float Unstretched(float s, float a)
    {
        var b = 1.0f - a;
        return (-a + MathF.Sqrt(MathF.Max((a * a) + (4.0f * b * Math.Clamp(s, 0.0f, 1.0f)), 0.0f)))
            / (2.0f * MathF.Max(b, 1.0e-4f));
    }

    /// <summary>Axial coordinate of a normalized position, i.e. the inverse of the shader's <c>SimAxialCoord</c>.</summary>
    public float UnstretchedAxial(float s) => Unstretched(s, AxialClustering);

    /// <summary>Width of axial cell <paramref name="k" />, metres; the shader's <c>SimAxialWidth</c>.</summary>
    public float AxialWidth(int k)
    {
        var n = GridZ;
        return Length * MathF.Abs(
            Stretched((k + 1.0f) / n, AxialClustering) - Stretched(k / (float)n, AxialClustering)
        );
    }

    /// <summary>Symmetric lateral mapping, <c>w</c> in [-1, 1]; the shader's <c>SimLateralMap</c>.</summary>
    public float LateralMap(float w)
    {
        var magnitude = MathF.Abs(w);
        var mapped = (LateralClustering * magnitude) + ((1.0f - LateralClustering) * magnitude * magnitude);
        return MathF.CopySign(mapped, w);
    }

    /// <summary>Width of lateral cell <paramref name="k" />, metres; the shader's <c>SimLateralWidth</c>.</summary>
    public float LateralWidth(int k)
    {
        var w0 = ((k * 2.0f) / GridX) - 1.0f;
        var w1 = (((k + 1) * 2.0f) / GridX) - 1.0f;
        return HalfWidth * MathF.Abs(LateralMap(w1) - LateralMap(w0));
    }

    /// <summary>
    ///     Builds the box for one engine. <paramref name="fields" /> is no longer used for sizing: the box is derived
    ///     from the nozzle and the ambient pressure alone, so the solved field means the same thing at every
    ///     altitude instead of inheriting a baked sampling window.
    /// </summary>
    public static PlumeSimDomain Create(
        in PlumeInstance plume,
        in PlumeTerrainInfo terrain,
        int gridLateral = DefaultGridLateral,
        int gridAxial = DefaultGridAxial
    )
    {
        // Size the box and its inlet from the engine's settled state, never from the start transient. The chamber
        // pressure of a just-lit engine is a few percent of rated, and a box seeded from that state is a box the
        // real jet then has to refill - at the solver's slow-motion march, which took seconds. The transient is
        // authored (EngineIgnition) and shown by the emission and the length gate, not by shrinking the engine.
        var settled = plume;
        settled.Ignition = EngineIgnitionState.Running;
        var shape = RocketPlume.ComputeShape(settled);
        var exitRadius = MathF.Max(plume.ExitRadius, 0.01f);
        var exitDiameter = 2.0f * exitRadius;
        var gasConstant = MathF.Max(plume.Nozzle.GasConstant, 1.0f);

        var ambient = MathF.Max(plume.AtmosphericPressure, 0.0f) * RocketPlume.SeaLevelPressure;
        ambient = MathF.Max(ambient, VacuumPressure);

        // The impinging case raises the effective back pressure exactly like the baked path does, so the solved
        // field shortens and widens with the same cue.
        if (terrain.ImpactDistance > 0.0f)
        {
            var ratio = exitRadius / MathF.Max(terrain.ImpactDistance, exitRadius);
            ambient *= Math.Clamp(1.0f + (3.0f * MathF.Pow(ratio, 1.6f)), 1.0f, 4.0f);
        }

        // Under-expanded jets are longer (the gas has more expanding to do before it has mixed out), and the
        // pressure ratio is the only knob the physics needs: below a matched jet the box stops shrinking.
        var pressureRatio = MathF.Max(shape.ExitPressure / ambient, 0.05f);

        // The sea-level case used to sit exactly on the 16-diameter floor, and the axial sponge starts at 0.86 of
        // the box: the visible flame was cut at about 13.5 diameters while it was still 1 700 K and 0.25 rho_e, so
        // the box, not the mixing, decided the length. Give the dense-atmosphere end 22 diameters - enough for the
        // sponge to sit behind the tail - and leave the thin-atmosphere cases on the existing formula, which already
        // gives them 24 to 34 diameters and which their own mixing fills.
        var diameters = Math.Clamp(
            12.0f + (5.5f * MathF.Sqrt(pressureRatio)),
            MinLengthInDiameters,
            MaxLengthInDiameters
        );

        if (pressureRatio < 2.0f)
            diameters = MathF.Max(diameters, 22.0f);
        var length = diameters * exitDiameter;

        if (terrain.ImpactDistance > 0.0f && terrain.ImpactDistance + (2.0f * exitRadius) < length)
            length = terrain.ImpactDistance + (2.0f * exitRadius);

        // The box is only as wide as the jet actually gets: the lip expansion plus the turbulent spreading angle.
        // Padding it out to a fixed fraction of the length (the first attempt used a third) spends the whole cell
        // budget on cold gas that never glows, and the near field - where the expansion fan, the barrel shock and
        // the Mach disk live - pays for it with a jet a handful of cells wide.
        //
        // The spreading angle is capped rather than followed. A near-vacuum jet reports a Prandtl-Meyer turn of more
        // than sixty degrees, and sizing the box from it made the vacuum case a twenty-metre box around a five-metre
        // plume: the solve then fills that volume with supersonic exhaust, and the render integrates all of it into
        // a uniform glowing cloud. The cap is a *display* decision with a physical reading - past about fourteen
        // degrees of half-angle the gas has spread so thin that it stops contributing - and the emissive radius the
        // renderer clips to uses the same number.
        var spread = Math.Clamp(shape.MixingTangent, MinSpreadTangent, 0.25f);
        var narrowest = 3.5f * exitRadius;
        var widest = MathF.Max(0.30f * length, narrowest);
        var halfWidth = Math.Clamp(exitRadius + (length * spread), narrowest, widest);

        // Ambient state: the reservoir is air at AmbientTemperature by construction, and it has to be built with the
        // gas constant the solver actually uses, or the ambient sound speed is off by the ratio of the two.
        var ambientDensity = ambient / (gasConstant * AmbientTemperature);

        return new PlumeSimDomain(
            gridLateral,
            gridLateral,
            gridAxial,
            length,
            halfWidth,
            exitRadius,
            Math.Clamp(plume.Nozzle.Gamma, 1.05f, 1.7f),
            gasConstant,
            MathF.Max(shape.ExitDensity, 1.0e-6f),
            MathF.Max(shape.ExitPressure, VacuumPressure),
            MathF.Max(shape.ExitVelocity, 1.0f),
            MathF.Max(shape.ExitTemperature, 100.0f),
            ambientDensity,
            ambient,
            // Seed cone. It used to be the physical lip turn, which in vacuum is nearly radial: the seed then filled
            // the whole box with jet gas before the first step, and thousands of iterations later most of it is
            // still there. Seeding the *display* envelope instead is both cheaper to converge and honest about what
            // the field will contain.
            Math.Clamp(spread, 0.10f, 0.45f)
        );
    }

    /// <summary>
    ///     Packs the constants one solver dispatch needs. <paramref name="localCfl" /> is zero for the physical time
    ///     march; a positive value switches the step to a per-cell pseudo-time bound (used only to track a moving
    ///     ambient pressure).
    /// </summary>
    public PlumeSimConstants Constants(
        int readBase,
        int writeBase,
        float timeStep,
        int iterations,
        float localCfl = 0.0f
    ) =>
        new()
        {
            Domain = new float4(Length, HalfWidth, AxialClustering, LateralClustering),
            Grid = new float4(GridX, GridY, GridZ, readBase),
            Live = new float4(writeBase, timeStep, iterations, localCfl),
            Inflow = new float4(InflowDensity, InflowVelocity, InflowPressure, InflowTemperature),
            Ambient = new float4(AmbientDensity, AmbientPressure, AmbientTemperature, Gamma),
            Geometry = new float4(ExitRadius, GasConstant, DensityFloor, ExpansionTangent),
            Limits = new float4(MaxTemperature, MaxPressure, MinTemperature, MinPressure),
            Extra = default,
        };

    /// <summary>
    ///     Everything that changes the solved field. Two engines with the same key can share one solve; a change in
    ///     the key means the boundary conditions moved and the box has to relax again (it is never cleared: a
    ///     throttle sweep should look continuous).
    /// </summary>
    public ulong Key
    {
        get
        {
            var hash = 14695981039346656037UL;
            hash = Mix(hash, BitConverter.SingleToInt32Bits(Length));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(HalfWidth));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(ExitRadius));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(Gamma));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(GasConstant));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(InflowDensity));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(InflowPressure));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(InflowVelocity));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(InflowTemperature));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(AmbientDensity));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(AmbientPressure));
            hash = Mix(hash, BitConverter.SingleToInt32Bits(ExpansionTangent));
            return hash;
        }
    }

    private static ulong Mix(ulong hash, int value)
    {
        hash ^= (uint)value;
        return hash * 1099511628211UL;
    }
}
