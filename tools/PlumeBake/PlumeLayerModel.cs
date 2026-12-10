namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Position inside the shock-cell train at one axial station.
/// </summary>
internal readonly struct CellPhase
{
    public CellPhase(int cell, double fraction, double phase)
    {
        Cell = cell;
        Fraction = fraction;
        Phase = phase;
    }

    /// <summary>Cell index; -1 is the half cell between the nozzle lip and the first shock station.</summary>
    public int Cell { get; }

    /// <summary>Position inside the current cell, 0 right after a shock and 1 just before the next one.</summary>
    public double Fraction { get; }

    /// <summary>Continuous phase: 0 at the exit plane, 0.5 at the first shock station, one unit per cell.</summary>
    public double Phase { get; }
}

/// <summary>
///     Everything one ambient-pressure slice needs: the pressure ratio, the shock-cell spacing and decay,
///     the Mach disk stand-off, the visible envelope angles and the sampling window.
///     <para>
///         The model is analytic and quasi-one-dimensional.  Pressure, temperature and Mach number on the
///         axis come from the isentropic expansion of the chamber state through the cell train, the shocks
///         contribute their normal/oblique jumps, the envelope follows the Prandtl-Meyer turn near the lip
///         and relaxes to the turbulent mixing angle, and entrainment of ambient gas closes the field.
///     </para>
/// </summary>
internal sealed class PlumeLayerModel
{
    /// <summary>Ambient gas constant of air, used only to turn ambient pressure into a density.</summary>
    public const double AirGasConstant = 287.05;

    /// <summary>
    ///     Ambient static temperature.  A full atmosphere model is out of scope for a plume texture: the
    ///     ambient temperature only sets the background of the temperature channel, and 250 K matches the
    ///     reference the runtime plume model already uses.
    /// </summary>
    public const double AmbientTemperature = 250.0;

    /// <summary>Lowest ambient pressure the model resolves, so the vacuum slice stays finite.</summary>
    public const double MinimumAmbientPressure = 1.0;

    /// <summary>Shock cells need something to reflect from; below a few hundred pascals there is no train.</summary>
    private const double ConfinementOnset = 5.0;

    /// <summary>Ambient pressure at which the shock train reaches full strength.</summary>
    private const double ConfinementFull = 200.0;

    /// <summary>Cell amplitude below which the train no longer shows: exp(-cells/3) reaches this at nine cells.</summary>
    private const double VisibleAmplitudeLimit = 0.05;

    private PlumeLayerModel(NozzleState nozzle, double ambientPressure)
    {
        Nozzle = nozzle;
        AmbientPressure = Math.Max(ambientPressure, MinimumAmbientPressure);
        AmbientDensity = AmbientPressure / (AirGasConstant * AmbientTemperature);
        AmbientDensityRatio = AmbientDensity / nozzle.ExitDensity;
        PressureRatio = nozzle.ExitPressure / AmbientPressure;

        double gamma = nozzle.Gamma;
        double exitMach = nozzle.ExitMach;

        // --- Turn at the lip -----------------------------------------------------------------------
        // Under-expanded: the flow turns outwards through the Prandtl-Meyer angle left between the exit
        // Mach and the Mach at which the jet would reach ambient pressure.  Over-expanded: an oblique
        // shock turns it back towards the axis, and the deflection is negative.
        FreeTurn = PressureRatio >= 1.0
            ? ComputeExpansionTurn(nozzle, PressureRatio)
            : -NozzleFlow.ObliqueShockDeflection(exitMach, 1.0 / PressureRatio, gamma);

        FreeTangent = Math.Tan(FreeTurn);

        // --- Shock-cell spacing --------------------------------------------------------------------
        // One cell is the distance for a wave leaving the lip at the Mach angle to reach the axis and be
        // reflected back: d_e sqrt(M^2 - 1).  The pressure mismatch stretches it slightly; the correction
        // is deliberately weak because the spacing is set by the exit Mach number.
        double mismatch = Math.Abs(Math.Log(Math.Max(PressureRatio, 1.0e-6)));
        CellLength = Math.Max(
            nozzle.ExitDiameter * Math.Sqrt(Math.Max((exitMach * exitMach) - 1.0, 0.0)),
            0.55 * nozzle.ExitDiameter);
        CellLength *= Math.Clamp(1.0 + (0.08 * mismatch), 0.75, 2.50);

        // --- Shock train strength -------------------------------------------------------------------
        // Two conditions have to hold at once.  The ambient gas must be thick enough to reflect the waves
        // (a few hundred pascals), and the jet must be badly mismatched against it: a matched jet has no
        // cells at all, and the cell train grows with |ln(pe/pa)|.  Scaling on ambient pressure alone, as an
        // earlier version did, drew a full train on a sea-level kerosene jet that is within a factor of two
        // of matched, which is exactly what makes a plume look like a decorative sine wave.
        double pressureMismatch = Math.Abs(Math.Log(Math.Max(PressureRatio, 1.0e-6)));
        ShockWeight = NozzleFlow.SmoothStep(ConfinementOnset, ConfinementFull, AmbientPressure)
            * NozzleFlow.SmoothStep(0.35, 1.20, pressureMismatch);

        // --- Mixing angle --------------------------------------------------------------------------
        // Far from the lip the visible edge is set by turbulent spreading of a round jet, i.e. only a few
        // degrees, not by the pressure ratio: the free expansion is a near-field effect and is integrated
        // separately below as the (FreeTangent - MixingTangent) L_c balloon term.  In a thin atmosphere the
        // entrained gas is scarce, so the wake stays slightly wider.
        double ambientFraction = Math.Clamp(AmbientPressure / Math.Max(nozzle.ExitPressure, 1.0), 0.0, 1.0);
        MixingTangent = 0.11 + (0.03 * (1.0 - ambientFraction));

        // --- Mach disk -----------------------------------------------------------------------------
        // Only a jet that is at least about twice the ambient pressure supports a normal shock standing
        // off its exit, and only when the ambient gas is thick enough to shock against.  In vacuum the
        // stand-off formula would run away and there is nothing to stand on anyway.
        bool pressureSupportsDisk = PressureRatio > 2.0 && AmbientPressure > ConfinementFull;
        if (pressureSupportsDisk)
        {
            MachDiskPosition = 0.67 * nozzle.ExitDiameter * Math.Sqrt(PressureRatio);
            MachDiskRadius = nozzle.ExitRadius
                * Math.Clamp(0.55 + (0.14 * Math.Log(PressureRatio)), 0.35, 1.50);
            MachDiskStrength = NozzleFlow.SmoothStep(2.0, 4.0, PressureRatio) * ShockWeight;
        }

        // The first shock station is the Mach disk when one exists, otherwise the half-cell expansion
        // minimum.  Anchoring the train there is what makes the first diamond sit where the disk is
        // instead of half a cell away from it.
        StationPosition = Math.Max(MachDiskPosition > 0.0 ? MachDiskPosition : 0.5 * CellLength, 1.0e-4);
        HasMachDisk = MachDiskPosition > 0.0;

        // --- Visible extent ------------------------------------------------------------------------
        // The supersonic core survives a few cells past the first station (the shock train needs those cells
        // to decay to a few percent), and only then does entrainment take over.  Past the core the plume is a
        // turbulent wake whose length scales with sqrt(rho_e / rho_a).
        CoreEnd = (HasMachDisk ? MachDiskPosition : StationPosition) + (2.5 * CellLength);
        double densityRatio = Math.Clamp(nozzle.ExitDensity / Math.Max(AmbientDensity, 1.0e-12), 0.05, 200.0);
        MixingLength = nozzle.ExitDiameter * (9.0 + (1.3 * Math.Min(exitMach, 8.0))) * Math.Sqrt(densityRatio);
        VisibleLength = Math.Max(CoreEnd + MixingLength, 4.0 * nozzle.ExitDiameter);

        // The train only exists inside the supersonic core.  Extending the cell count over the whole visible
        // length put bright knots in the mixed-out wake, where there is nothing left to shock against.
        double cellSpan = Math.Max(CoreEnd - StationPosition, 0.0);
        CellCount = ShockWeight < 0.05
            ? 0
            : Math.Min(
                (int)Math.Floor(cellSpan / CellLength),
                (int)Math.Ceiling(3.0 * Math.Log(1.0 / VisibleAmplitudeLimit)));

        // --- Sampling window -----------------------------------------------------------------------
        // One window per layer: the vacuum slice covers a hundred metres, the sea-level slice only a few,
        // so a fixed window would either clip the plume or waste almost all of the axial texels.
        LengthScale = VisibleLength;
        RadiusScale = Math.Max(EnvelopeRadius(LengthScale) * 1.12, 1.6 * nozzle.ExitRadius);
    }

    /// <summary>Nozzle state this layer was built from.</summary>
    public NozzleState Nozzle { get; }

    /// <summary>Ambient pressure of this slice, pascals.</summary>
    public double AmbientPressure { get; }

    /// <summary>Ambient density of this slice, kg/m3.</summary>
    public double AmbientDensity { get; }

    /// <summary>rho_a / rho_e, the density ratio the far field converges to.</summary>
    public double AmbientDensityRatio { get; }

    /// <summary>Pi = p_exit / p_ambient.  Above one the jet is under-expanded.</summary>
    public double PressureRatio { get; }

    /// <summary>Flow turn at the lip in radians; negative when the jet is over-expanded and pinches.</summary>
    public double FreeTurn { get; }

    /// <summary>Tangent of <see cref="FreeTurn" />, i.e. the near-field envelope slope.</summary>
    public double FreeTangent { get; }

    /// <summary>Asymptotic tangent of the visible envelope (turbulent mixing).</summary>
    public double MixingTangent { get; }

    /// <summary>Shock-cell spacing, metres.</summary>
    public double CellLength { get; }

    /// <summary>Strength of the shock train, 0 in near vacuum.</summary>
    public double ShockWeight { get; }

    /// <summary>Axial station of the first shock, metres from the exit plane.</summary>
    public double StationPosition { get; }

    /// <summary>True when this slice has a Mach disk.</summary>
    public bool HasMachDisk { get; }

    /// <summary>Mach disk stand-off, metres; 0 when there is none.</summary>
    public double MachDiskPosition { get; }

    /// <summary>Mach disk radius, metres; 0 when there is none.</summary>
    public double MachDiskRadius { get; }

    /// <summary>Mach disk contrast, 0..1.</summary>
    public double MachDiskStrength { get; }

    /// <summary>End of the supersonic core, metres.</summary>
    public double CoreEnd { get; }

    /// <summary>Length over which entrained ambient gas takes over the plume, metres.</summary>
    public double MixingLength { get; }

    /// <summary>Length at which the plume is fully mixed, metres.</summary>
    public double VisibleLength { get; }

    /// <summary>Number of complete shock cells inside the visible length.</summary>
    public int CellCount { get; }

    /// <summary>Axial sampling window, metres.</summary>
    public double LengthScale { get; }

    /// <summary>Radial sampling window, metres.</summary>
    public double RadiusScale { get; }

    /// <summary>Builds the slice description for one ambient pressure.</summary>
    public static PlumeLayerModel Create(NozzleState nozzle, double ambientPressure) =>
        new(nozzle, ambientPressure);

    /// <summary>
    ///     Position inside the shock-cell train at axial station <paramref name="x" />.  The half cell
    ///     between the lip and the first station is stretched or compressed to end exactly on the station,
    ///     which keeps the first diamond on the Mach disk for any pressure ratio.
    /// </summary>
    public CellPhase CellState(double x)
    {
        if (x <= StationPosition)
        {
            double lipFraction = Math.Clamp(x / StationPosition, 0.0, 1.0);
            return new CellPhase(-1, lipFraction, 0.5 * lipFraction);
        }

        double streamwise = (x - StationPosition) / CellLength;
        int cell = (int)Math.Floor(streamwise);
        double fraction = streamwise - cell;
        return new CellPhase(cell, fraction, 0.5 + (cell + fraction));
    }

    /// <summary>
    ///     Jet boundary radius at <paramref name="x" />: the integral of the slope that blends from the
    ///     free-expansion angle at the lip to the mixing angle downstream.
    ///     <para>
    ///         Monotone on purpose. A real envelope does not wriggle: the shock cells change the state on the
    ///         axis, while the visible edge is the shear layer, which only ever grows. An earlier version
    ///         multiplied this by a sine of the cell phase, and that put a wave into the silhouette that no
    ///         physical mechanism produces.
    ///     </para>
    /// </summary>
    public double EnvelopeRadius(double x)
    {
        // The boundary cannot follow the Prandtl-Meyer turn all the way to 90 degrees: in near vacuum the turn
        // asks for tan(theta) > 6, which would balloon the envelope to forty exit diameters.  The reported turn
        // stays the physical one; only the boundary slope used to integrate the envelope is capped.
        //
        // The inward side is capped much harder.  An over-expanded jet necks in, but not without limit: below
        // about a fifth of a radian the formula drove the envelope to a third of the exit radius, which shrank
        // the hot gas into a needle and left ambient air around it.  Seen from the side that reads as a flame
        // broken in the middle.
        double freeTangent = Math.Clamp(FreeTangent, -1.2, 1.2);
        double growth = (MixingTangent * x)
            + ((freeTangent - MixingTangent) * CellLength * (1.0 - Math.Exp(-x / CellLength)));
        double smooth = Nozzle.ExitRadius + growth;

        // The visible boundary of a jet never pinches below the nozzle: the barrel shock sits inside it.
        return Math.Max(smooth, 0.45 * Nozzle.ExitRadius);
    }

    /// <summary>
    ///     Radius of the shock-bearing core.  The shock train lives inside this radius and is damped radially,
    ///     which is what confines the diamonds to the axis instead of ringing the whole envelope.  It grows
    ///     with the plume but is capped at a few exit radii, because the barrel shocks converge back onto the
    ///     centreline instead of following the outer boundary.
    /// </summary>
    public double CoreRadius(double x) =>
        Math.Clamp(0.62 * EnvelopeRadius(x), Nozzle.ExitRadius, 2.6 * Nozzle.ExitRadius);

    /// <summary>
    ///     Radius of the subsonic pocket behind the Mach disk.  It widens slowly downstream as the
    ///     turbulent wake takes over.
    /// </summary>
    public double BubbleRadius(double x)
    {
        if (!HasMachDisk || x < MachDiskPosition)
        {
            return 0.0;
        }

        double growth = x - MachDiskPosition;
        return MachDiskRadius * (1.0 + (0.25 * growth / CellLength));
    }

    /// <summary>
    ///     Under-expanded turn: the Prandtl-Meyer angle between the exit Mach number and the Mach number
    ///     the same gas would reach if it expanded isentropically to ambient pressure.
    /// </summary>
    private static double ComputeExpansionTurn(NozzleState nozzle, double pressureRatio)
    {
        double targetMach = NozzleFlow.MachFromStagnationPressureRatio(nozzle.StagnationPressureRatio * pressureRatio, nozzle.Gamma);
        double turn = NozzleFlow.PrandtlMeyer(Math.Min(targetMach, 25.0), nozzle.Gamma)
            - NozzleFlow.PrandtlMeyer(nozzle.ExitMach, nozzle.Gamma);

        // A turn larger than 83 degrees cannot be represented by a monotone envelope: the boundary would
        // wrap back on itself.  Beyond that the plume is already fully ballooned in the visible window.
        return Math.Clamp(turn, 0.0, 1.45);
    }
}
