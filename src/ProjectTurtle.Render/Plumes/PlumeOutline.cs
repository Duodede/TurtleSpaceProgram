using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     The boundary-wave and shock-station parameters of one exhaust plume, computed from the nozzle state and the
///     ambient pressure.
///     <para>
///         This is the physical layer the Waterfall shape is fed from: it does not know anything about layers,
///         materials or the renderer. A jet leaves the nozzle at the lip angle <c>beta</c> and then behaves as a
///         standing wave on its boundary - the plume's radius follows
///         <c>R(x)/R_e = 1 + g * x/R_e + A * sin(2*pi*x/lambda) * exp(-x/L_d)</c>,
///         where <c>x</c> is metres downstream of the exit plane, <c>lambda</c> the shock-cell length, <c>g</c> the
///         turbulent mixing-layer spreading rate, <c>A</c> the signed boundary-wave amplitude and <c>L_d</c> the
///         shock-train decay length.
///     </para>
///     <para>
///         The amplitude follows from the boundary condition at the lip: the slope of the mean boundary has to
///         match the flow deflection angle. With <c>beta</c> positive for an under-expanded (Prandtl-Meyer) jet and
///         negative for an over-expanded one (oblique shock), <c>A = (tan(beta) - g) * lambda / (2*pi*R_e)</c>.
///         Over-expansion therefore gives a negative amplitude, so the first cell pinches in before the plume
///         balloons; vacuum clamps the amplitude at the positive limit, where the cell length is longest.
///     </para>
///     <para>
///         The four explicit <see cref="ShockPositions" />/<see cref="ShockStrengths" /> entries are the Mach-disk
///         and shock-reflection stations: the CPU solves where the wave cells are and how strong each one is, and
///         the shader only draws a soft knot there. They are gated by <see cref="Confinement" />, so a rarefied
///         atmosphere has no standing shocks and the plume opens monotonically.
///     </para>
/// </summary>
public readonly struct PlumeOutline
{
    /// <summary>Number of explicit shock stations carried in the push constant block.</summary>
    public const int ShockStationCount = 4;

    /// <summary>Shock-cell length, metres (<c>lambda</c>); the wavelength of the boundary wave.</summary>
    public readonly float CellLength;

    /// <summary>
    ///     Signed amplitude of the boundary wave, in units of the exit radius. Negative for an over-expanded jet
    ///     (the first cell pinches first), positive for an under-expanded one. Clamped to +/-0.45 so the profile
    ///     cannot cross the axis, then gated by <see cref="Confinement" /> so vacuum has no wave at all.
    /// </summary>
    public readonly float Amplitude;

    /// <summary>
    ///     Mean downstream growth of the envelope, in exit radii per metre of downstream distance (<c>g</c>). It is
    ///     pressure-banded: about 0.02 for over-expanded/matched jets (the downstream body must not keep widening),
    ///     grows with under-expansion, and reaches 1.0 in the unconfined vacuum. The boundary-slope condition uses
    ///     the turbulent lip rate separately, which keeps the wave sign physical.
    /// </summary>
    public readonly float Growth;

    /// <summary>Decay length of the shock train, metres (<c>L_d = 2.5 * lambda</c>).</summary>
    public readonly float DecayLength;

    /// <summary>Stand-off of the first Mach disk from the exit plane, metres (0 when there is no disk).</summary>
    public readonly float MachDiskPosition;

    /// <summary>Signed flow deflection at the lip, radians; positive under-expanded, negative over-expanded.</summary>
    public readonly float ExpansionAngle;

    /// <summary>Downstream positions of the four shock stations, metres from the exit plane.</summary>
    public readonly float4 ShockPositions;

    /// <summary>Strength of each shock station, 0..1; zero when it falls outside the drawn gas or in vacuum.</summary>
    public readonly float4 ShockStrengths;

    /// <summary>
    ///     Ambient-gas gating of the shock train, 0 in vacuum and 1 at a few hundred pascals and above. The
    ///     boundary wave amplitude and the station strengths are multiplied by it; vacuum therefore has no
    ///     oscillation and no standing shocks.
    /// </summary>
    public readonly float Confinement;

    public PlumeOutline(
        float cellLength,
        float amplitude,
        float growth,
        float decayLength,
        float machDiskPosition,
        float expansionAngle,
        float4 shockPositions,
        float4 shockStrengths,
        float confinement
    )
    {
        CellLength = cellLength;
        Amplitude = amplitude;
        Growth = growth;
        DecayLength = decayLength;
        MachDiskPosition = machDiskPosition;
        ExpansionAngle = expansionAngle;
        ShockPositions = shockPositions;
        ShockStrengths = shockStrengths;
        Confinement = confinement;
    }

    /// <summary>
    ///     The same outline with the wave amplitude scaled. The renderer uses this to give each drawn layer a
    ///     different share of the same physical wave (the wide, dim layers move less than the core), while the
    ///     wavelength, spreading rate, decay and shock stations stay common so the layers stay in phase in
    ///     physical space.
    /// </summary>
    public PlumeOutline Scaled(float amplitudeScale) =>
        new(
            CellLength,
            Amplitude * amplitudeScale,
            Growth,
            DecayLength,
            MachDiskPosition,
            ExpansionAngle,
            ShockPositions,
            ShockStrengths,
            Confinement
        );

    /// <summary>
    ///     Derives the outline from the nozzle and the ambient pressure. Pure function over the already-solved
    ///     <see cref="PlumeShape" />: it evaluates the boundary-slope condition and the shock stations once per
    ///     engine per frame and allocates nothing.
    ///     <para>
    ///         <paramref name="visibleLength" /> is the drawn length the stations have to fit in. When it is zero the
    ///         analytic <see cref="PlumeShape.CoreLength" /> is used. The renderer passes the drawn sheath length
    ///         because the analytic core for this nozzle is shorter than the visible gas at sea level; stations in the
    ///         drawn gas are kept rather than silently dropped.
    ///     </para>
    /// </summary>
    public static PlumeOutline Compute(in PlumeInstance plume, in PlumeShape shape, float visibleLength = 0.0f)
    {
        var exitRadius = MathF.Max(plume.ExitRadius, 1.0e-3f);
        var cellLength = MathF.Max(shape.CellLength, 1.0e-3f);
        var expansionAngle = shape.ExpansionAngle;
        var tangent = MathF.Tan(expansionAngle);

        // Shock waves need ambient gas to stand in. Below a few pascals the atmosphere is too thin to reflect the
        // wave at all, so both the boundary oscillation and the explicit stations fade with this gate.
        var ambientPressure = MathF.Max(plume.AtmosphericPressure, 0.0f) * RocketPlume.SeaLevelPressure;
        var confinement = RocketPlume.SmoothStep(5.0f, 200.0f, ambientPressure);

        // Mean downstream growth: monotone cubic in ambient pressure, 0.02 at sea level, ~0.36 at 0.3 atm and
        // 1.0 in vacuum. There is no pressure-ratio branch, so sweeping the bench has no slope step. This is the
        // envelope's linear term only; the boundary-slope condition below uses the turbulent lip rate, which keeps
        // the wave sign physical (negative at sea level, positive for the under-expanded cases).
        var pressureAtm = Math.Clamp(plume.AtmosphericPressure, 0.0f, 1.0f);
        var growth = 0.02f + (0.98f * MathF.Pow(1.0f - pressureAtm, 3.0f));
        growth = Math.Clamp(growth, 0.02f, 1.00f);
        var lipMixing = 0.08f + (0.10f * MathF.Min(MathF.Abs(tangent), 1.0f));

        // Slope match at the lip: the mean boundary leaves at tan(beta), the sinusoidal wave supplies the difference
        // between that and the turbulent lip spreading. The clamp keeps the profile positive even at the first
        // trough, and the confinement gate removes the wave completely in vacuum (no pinch, monotonic opening).
        var amplitude = (tangent - lipMixing) * cellLength / (2.0f * MathF.PI * exitRadius);
        amplitude = Math.Clamp(amplitude, -0.45f, 0.45f) * confinement;

        // High-pressure damping: the sea-level over-expansion was sitting close to the clamp and read as a wave
        // that was too deep. Above 0.55 atm the wave is damped to 55% at 1 atm; 0.3 atm, 0.1 atm and vacuum are
        // untouched. Applied after the clamp/confinement so it can only shrink the already valid amplitude.
        var seaDamping = 1.0f - (0.45f * RocketPlume.SmoothStep(0.55f, 1.0f, pressureAtm));
        amplitude *= seaDamping;

        // First station: the solved Mach disk when there is one, otherwise the first expansion minimum of the cell
        // train (0.55 cell). The rest follow one cell apart. Only stations still inside the supersonic core count;
        // the downstream ones are cut to zero so the shader draws no knot in the mixed-out gas.
        var firstStation = shape.MachDiskStrength > 0.005f
            ? shape.MachDiskPosition
            : 0.55f * cellLength;
        // Shock stations fade with the under-expansion: a strongly ballooning plume has no standing shock train to
        // draw, so S goes to zero between pr = 1.0 and 2.0 (0.3 atm pr ~1.2 keeps its knots, 0.2 atm pr ~1.8 is
        // clearly weak, 0.1 atm pr ~3.6 and above have none). The larger 1.5-3.0 window from the task left 0.2 atm
        // at 88% strength because its pr is only ~1.8; the narrower window is what makes the 0.3 -> 0.1 fade read.
        var shockDensity = 1.0f - RocketPlume.SmoothStep(1.0f, 2.0f, shape.PressureRatio);
        var stationStrength = Math.Clamp(shape.ShockStrength, 0.0f, 1.0f) * confinement * shockDensity;
        var coreLength = visibleLength > 0.0f ? visibleLength : MathF.Max(shape.CoreLength, 0.0f);

        var positions = new float4(firstStation, firstStation + cellLength,
            firstStation + (2.0f * cellLength), firstStation + (3.0f * cellLength));
        var strengths = new float4(
            Station(stationStrength, 0, positions.X, coreLength),
            Station(stationStrength, 1, positions.Y, coreLength),
            Station(stationStrength, 2, positions.Z, coreLength),
            Station(stationStrength, 3, positions.W, coreLength)
        );

        return new PlumeOutline(
            cellLength,
            amplitude,
            growth,
            2.5f * cellLength,
            MathF.Max(shape.MachDiskPosition, 0.0f),
            expansionAngle,
            positions,
            strengths,
            confinement
        );
    }

    /// <summary>
    ///     Negative Gerstner profile: returns <c>cos(theta)</c> where <c>theta</c> solves
    ///     <c>phase = theta + sharpness * sin(theta)</c> with four Newton iterations. At theta = 0 the crest is
    ///     stretched by <c>dp/dtheta = 1 + q</c>, so the outlet sits on a round, wide crest; at theta = pi the trough
    ///     is compressed by <c>1 - q</c>, so half a cell downstream is sharp. A positive Gerstner profile
    ///     (<c>phase = theta - q*sin(theta)</c>) has the opposite asymmetry (sharp crest, round trough); this helper
    ///     is the negative branch used by the plume.
    /// </summary>
    public static float NegativeGerstner(float phase, float sharpness)
    {
        const float tau = 6.28318530718f;
        phase %= tau;
        if (phase < 0.0f)
            phase += tau;

        var q = Math.Clamp(sharpness, 0.0f, 0.95f);
        var theta = phase;
        for (var i = 0; i < 4; i++)
        {
            var f = theta + (q * MathF.Sin(theta)) - phase;
            var derivative = 1.0f + (q * MathF.Cos(theta));
            theta -= f / MathF.Max(derivative, 1.0e-4f);
        }

        return MathF.Cos(theta);
    }

    /// <summary>
    ///     Decay of the station accent per cell. The solver's Mach-disk contrast uses 0.45, but the drawn knots are
    ///     dimmer than the solver's bright nodes; 0.30 keeps the third station at sea level visible without making
    ///     the first four read as a row of equal beads.
    /// </summary>
    private const float StationDecay = 0.0f;

    /// <summary>Strength of one station: the decaying shock-train accent, zero past the drawn gas.</summary>
    private static float Station(float strength, int index, float position, float coreLength)
    {
        if (position > coreLength)
            return 0.0f;

        return strength * MathF.Exp(-StationDecay * index);
    }
}







