namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Samples the analytic axisymmetric plume field at one point of the (axial, radial) plane.
///     <para>
///         The field is assembled from four pieces, each anchored on gas dynamics rather than on a hand
///         authored profile:
///     </para>
///     <list type="number">
///         <item>
///             An axial shock-cell wave: inside one cell the pressure falls from the value left by the last
///             reflection to ambient (an isentropic expansion) and then jumps back up (the next shock).  The
///             ramp is eased rather than sinusoidal, so a cell reads as a short bright node followed by a
///             long dark expansion.
///         </item>
///         <item>
///             A per-cell anchor state on the downstream side of each shock.  The anchors are chained: the
///             gas arriving at a shock is the previous anchor expanded to the cell minimum, and the shock
///             adds its normal / oblique jump on top.  That chaining is what makes the train heat up
///             instead of cooling at every reflection, and it is why the temperature step is always
///             positive across a shock.
///         </item>
///         <item>
///             The Mach disk, a normal shock standing at 0.67 d_e sqrt(Pi), with the full normal-shock
///             temperature and density jumps and a short subsonic hot pocket behind it.
///         </item>
///         <item>
///             An envelope that follows the Prandtl-Meyer turn at the lip and relaxes to the turbulent
///             mixing angle, plus entrainment of ambient gas that pulls the far field to the ambient state.
///         </item>
///     </list>
///     <para>
///         Consistency note: the format stores density, temperature and Mach number but no pressure.  The
///         density obeys mass conservation inside the envelope (it decays as the envelope grows) while the
///         temperature follows the isentropic / shock state, so the static pressure implied by rho R T is
///         the cell pressure up to that dilution.  That is deliberate: the consumer uses density for
///         opacity and temperature for emission, and reads no pressure.
///     </para>
/// </summary>
internal sealed class PlumeFieldSampler
{
    /// <summary>Exponent of the cell ramp: above one the pressure drops fast just after a shock and then
    /// tails off slowly, which is what makes a cell read as a short bright node instead of a sine lobe.</summary>
    private const double RampExponent = 2.0;

    /// <summary>Radial sharpness of the shock-bearing core.</summary>
    private const double CoreFalloff = 1.15;

    /// <summary>How fast the subsonic pocket behind the disk bleeds out, in cells.</summary>
    private const double PocketDecay = 0.9;

    /// <summary>Exponent of the mass-conservation decay of the density inside the envelope.</summary>
    private const double DilutionExponent = 1.2;

    /// <summary>Cell amplitudes below this are numerically dead, so the chain stops here.</summary>
    private const double AmplitudeFloor = 1.0e-6;

    private readonly PlumeLayerModel _model;
    private readonly NozzleState _nozzle;
    private readonly double _isentropicTemperatureExponent;
    private readonly double _isentropicDensityExponent;

    // Anchor state per cell, index 0 = the lip half cell, index n+1 = cell n.  Built once per slice.
    private readonly double[] _anchorPressure;
    private readonly double[] _anchorTemperature;
    private readonly double[] _anchorDensity;

    public PlumeFieldSampler(PlumeLayerModel model)
    {
        _model = model;
        _nozzle = model.Nozzle;
        _isentropicTemperatureExponent = (_nozzle.Gamma - 1.0) / _nozzle.Gamma;
        _isentropicDensityExponent = 1.0 / _nozzle.Gamma;

        int cells = (int)Math.Ceiling(3.0 * Math.Log(1.0 / AmplitudeFloor)) + 2;
        _anchorPressure = new double[cells + 2];
        _anchorTemperature = new double[cells + 2];
        _anchorDensity = new double[cells + 2];
        BuildAnchors();
    }

    /// <summary>
    ///     Samples one point.  <paramref name="x" /> is the distance from the exit plane and
    ///     <paramref name="r" /> the distance from the axis, both in metres.
    /// </summary>
    public void Sample(double x, double r, out double densityRatio, out double temperature, out double mach)
    {
        double envelope = _model.EnvelopeRadius(x);
        if (r >= envelope)
        {
            // Outside the jet boundary there is no plume gas at all. The field used to store the ambient state
            // here, which left a hard step exactly at the envelope: the density inside faded to zero while the
            // texel just outside jumped to the ambient ratio (1.36 for methalox at 10 kPa) with the temperature
            // dropping to 250 K. Every render of that boundary was therefore a straight cut across the plume.
            //
            // Keeping it zero is also what the runtime wants now: emission is density times an emission function
            // of temperature, so gas that is not part of the jet contributes nothing either way.
            densityRatio = 0.0;
            temperature = PlumeLayerModel.AmbientTemperature;
            mach = 0.0;
            return;
        }

        CellPhase phase = _model.CellState(x);
        double amplitude = Math.Exp(-Math.Max(phase.Cell, 0) / 3.0);

        // --- Axial pressure wave -----------------------------------------------------------------------
        // One cell runs from the state left behind by the last shock (fraction 0) to the fully expanded
        // state at ambient pressure (fraction 1).  In near vacuum nothing reflects the waves, so the same
        // span relaxes monotonically instead.
        double pressureStart = _model.AmbientPressure + ((_nozzle.ExitPressure - _model.AmbientPressure) * amplitude);
        double pressureEnd = _model.AmbientPressure;
        double relaxation = Math.Exp(-x / Math.Max(4.0 * _nozzle.ExitRadius, 0.35 * _model.CellLength));
        double wave = NozzleFlow.Mix(relaxation, CellWave(phase.Fraction), _model.ShockWeight);
        double pressureAxial = pressureEnd + ((pressureStart - pressureEnd) * wave);

        // --- Radial structure --------------------------------------------------------------------------
        // The shock train is an on-axis phenomenon: the barrel shocks converge towards the centreline and die
        // out towards the boundary, where the jet is in pressure balance with the ambient gas.  Right at the
        // exit plane the nozzle still sets a uniform state, so the radial profile is faded in.
        double radialWeight = Math.Exp(-CoreFalloff * Sq(r / _model.CoreRadius(x)));
        double taper = NozzleFlow.SmoothStep(0.0, 0.30 * _model.CellLength, x);
        double radialCell = NozzleFlow.Mix(1.0, radialWeight, taper);

        double pocket = PressurePocket(x, r);
        radialCell *= 1.0 - pocket;

        double pressureLocal = pressureEnd + ((pressureAxial - pressureEnd) * radialCell);

        // --- Per-cell anchor state ---------------------------------------------------------------------
        int anchor = Math.Clamp(phase.Cell + 1, 0, _anchorPressure.Length - 1);
        double anchorPressure = _anchorPressure[anchor];
        double anchorTemperature = _anchorTemperature[anchor];
        double anchorDensity = _anchorDensity[anchor];

        double ratio = Math.Max(pressureLocal, 1.0e-9) / Math.Max(anchorPressure, 1.0e-9);
        double localTemperature = anchorTemperature * Math.Pow(ratio, _isentropicTemperatureExponent);
        double localDensity = anchorDensity * Math.Pow(ratio, _isentropicDensityExponent);
        double localMach = MachFromPressure(pressureLocal);

        // --- Subsonic pocket behind the Mach disk ------------------------------------------------------
        if (pocket > 0.0)
        {
            double upstreamMach = MachFromPressure(_model.AmbientPressure);
            double upstreamTemperature = IsentropicTemperature(_model.AmbientPressure);
            double upstreamDensity = _model.AmbientPressure / (_nozzle.GasConstant * Math.Max(upstreamTemperature, 1.0));

            double shockTemperature = upstreamTemperature
                * NozzleFlow.NormalShockTemperatureRatio(upstreamMach, _nozzle.Gamma);
            double shockDensity = upstreamDensity
                * NozzleFlow.NormalShockDensityRatio(upstreamMach, _nozzle.Gamma);
            double downstreamMach = NozzleFlow.NormalShockDownstreamMach(upstreamMach, _nozzle.Gamma)
                * Math.Exp(-(x - _model.MachDiskPosition) / (2.5 * _model.CellLength));

            localTemperature = NozzleFlow.Mix(localTemperature, shockTemperature, pocket);
            localDensity = NozzleFlow.Mix(localDensity, shockDensity, pocket);
            localMach = NozzleFlow.Mix(localMach, downstreamMach, pocket);
        }

        // --- Mass conservation and entrainment ---------------------------------------------------------
        // The same mass flux now fills a wider annulus, so the density inside the envelope falls as the
        // envelope grows.  Turbulent mixing then pulls both channels towards the ambient state, which is what
        // ends the plume instead of letting it glow forever.
        double dilution = Math.Pow(_nozzle.ExitRadius / Math.Max(_model.CoreRadius(x), 1.0e-9), DilutionExponent);
        double jetDensityRatio = (localDensity / _nozzle.ExitDensity) * dilution;

        // Entrainment has to start at the core edge, not at a fixed fraction of the envelope.  Mixing from
        // r/envelope > 0.30 while the core reaches 0.62 of the envelope cooled the inside of the core to
        // ambient, which hollowed the plume out into a bright axis, a cold gap and a hot outer ring: seen from
        // the side that reads as a flame broken in the middle.
        double coreRatio = Math.Clamp(_model.CoreRadius(x) / Math.Max(envelope, 1.0e-9), 0.0, 0.95);
        double eta = r / Math.Max(envelope, 1.0e-9);

        double outerEntrainment = NozzleFlow.SmoothStep(0.30, 1.0, eta);
        double axialEntrainment = 1.0 - Math.Exp(-3.0 * Math.Max(x - _model.CoreEnd, 0.0) / _model.MixingLength);
        double entrainment = Math.Clamp(Math.Max(outerEntrainment, axialEntrainment), 0.0, 1.0);

        // The density channel carries the gas that belongs to the plume, not the surrounding air.
        //
        // Writing the ambient ratio there (as the format originally specified) turned the heated mixing layer
        // into the brightest part of the image: at sea level the ambient is twelve times the jet density, so the
        // outer ring out-ran the core by that factor and the plume read as a hollow shell split into bright
        // rails. Fading to zero outside is also what the shader wants: emission goes as density times an
        // emission function of temperature, and gas that is not part of the jet should not contribute at all.
        //
        // A small floor keeps the far field from ending in a hard step.
        densityRatio = Math.Max(jetDensityRatio * (1.0 - entrainment), 0.0);
        temperature = NozzleFlow.Mix(localTemperature, PlumeLayerModel.AmbientTemperature, entrainment);
        mach = NozzleFlow.Mix(localMach, 0.0, entrainment);

        // --- Shear-layer afterburning -----------------------------------------------------------------
        // A fuel-rich plume burns again where it meets ambient oxygen, and that reaction is what gives a
        // sea-level plume its wide orange envelope.  The isentropic model on its own only describes the cool
        // core, which is why the flame used to read as a thin neon tube; entrainment alone cools everything
        // towards ambient, so nothing was radiating outside the axis.
        //
        // The ring peaks where the shear layer sits (the core edge) and is scaled by how much oxygen the
        // environment supplies, so it vanishes in vacuum, where there is nothing to burn.
        // The burning layer starts at the core edge and dies out outwards.  A Gaussian ring centred beyond the
        // core (an earlier version) left a cold gap between the isentropic core and the ring, and the plume then
        // rendered as a thin bright line plus a detached shell, which reads as a flame severed in two.
        double shearLayer = 1.0 - NozzleFlow.SmoothStep(coreRatio, coreRatio + 0.40, eta);
        double oxygen = Math.Clamp(_model.AmbientDensityRatio / 12.0, 0.0, 1.0);
        double unburnt = Math.Exp(-Math.Max(x - _model.CoreEnd, 0.0) / Math.Max(_model.MixingLength, 1.0e-9));
        double burn = 0.72 * _nozzle.ChamberTemperature * shearLayer * oxygen * unburnt;
        if (burn > temperature)
            temperature = Math.Min(burn, _nozzle.ChamberTemperature);

        if (!double.IsFinite(densityRatio) || !double.IsFinite(temperature) || !double.IsFinite(mach))
        {
            throw new InvalidOperationException(
                $"non-finite sample at x={x:G6} m, r={r:G6} m (rho={densityRatio:G6}, T={temperature:G6}, M={mach:G6})");
        }
    }

    /// <summary>
    ///     Builds the anchor state of every cell by chaining: the gas that reaches a shock is the previous
    ///     anchor expanded isentropically to the cell minimum, and the shock adds its jump on top.  The jump
    ///     is faded with the same exp(-cells/3) decay as the pressure wave, so a decaying train produces
    ///     weaker hot spots instead of a constant-temperature column.
    /// </summary>
    private void BuildAnchors()
    {
        _anchorPressure[0] = _nozzle.ExitPressure;
        _anchorTemperature[0] = _nozzle.ExitTemperature;
        _anchorDensity[0] = _nozzle.ExitDensity;

        bool underExpanded = _nozzle.ExitPressure >= _model.AmbientPressure;
        double ambient = Math.Max(_model.AmbientPressure, 1.0e-9);

        for (int index = 1; index < _anchorPressure.Length; index++)
        {
            int cell = index - 1;
            double amplitude = Math.Exp(-cell / 3.0);
            double pressureStart = ambient + ((_nozzle.ExitPressure - ambient) * amplitude);
            double pressureDown = underExpanded ? pressureStart : ambient;
            double pressureUp = underExpanded ? ambient : pressureStart;

            // The arriving gas sits at the upstream pressure on the previous anchor's isentrope.
            double expansion = Math.Max(pressureUp, 1.0e-9) / Math.Max(_anchorPressure[index - 1], 1.0e-9);
            double arrivalTemperature = _anchorTemperature[index - 1] * Math.Pow(expansion, _isentropicTemperatureExponent);
            double arrivalDensity = _anchorDensity[index - 1] * Math.Pow(expansion, _isentropicDensityExponent);

            double jumpRatio = Math.Max(pressureDown, pressureUp) / Math.Max(Math.Min(pressureDown, pressureUp), 1.0e-9);
            double upstreamMach = MachFromPressure(pressureUp);

            // The Mach disk is a normal shock and gets the whole upstream Mach number; the waves reflected
            // inside the cell train are oblique, so only the normal component of that Mach number is felt.
            bool isMachDisk = _model.HasMachDisk && cell == 0;
            double normalMach = isMachDisk
                ? upstreamMach
                : Math.Min(upstreamMach, NozzleFlow.ObliqueShockNormalMach(jumpRatio, _nozzle.Gamma));

            double strength = amplitude * _model.ShockWeight;
            double temperatureJump = 1.0
                + ((NozzleFlow.NormalShockTemperatureRatio(normalMach, _nozzle.Gamma) - 1.0) * strength);
            double densityJump = 1.0
                + ((NozzleFlow.NormalShockDensityRatio(normalMach, _nozzle.Gamma) - 1.0) * strength);

            double anchorTemperature = arrivalTemperature * temperatureJump;
            double anchorDensity = arrivalDensity * densityJump;

            // An adiabatic shock cannot heat the gas above the chamber stagnation temperature: a normal shock
            // asymptotes to it as the upstream Mach number grows.  Without this clamp the chained ideal-gas
            // train keeps piling entropy into the cells and runs past 7000 K, which is far outside the range
            // where a calorically perfect gas means anything.
            anchorTemperature = Math.Min(anchorTemperature, _nozzle.ChamberTemperature);

            // In near vacuum the cell train does not exist, so the anchor relaxes back to the exit state;
            // otherwise the sampling grid would still stamp a sawtooth into the field.
            _anchorPressure[index] = NozzleFlow.Mix(_nozzle.ExitPressure, pressureDown, _model.ShockWeight);
            _anchorTemperature[index] = NozzleFlow.Mix(_nozzle.ExitTemperature, anchorTemperature, _model.ShockWeight);
            _anchorDensity[index] = NozzleFlow.Mix(_nozzle.ExitDensity, anchorDensity, _model.ShockWeight);
        }
    }

    /// <summary>Mach number reached by isentropic expansion from the chamber to <paramref name="pressure" />.</summary>
    private double MachFromPressure(double pressure) =>
        NozzleFlow.MachFromStagnationPressureRatio(_nozzle.ChamberPressure / Math.Max(pressure, 1.0e-9), _nozzle.Gamma);

    /// <summary>Static temperature on the chamber isentrope at <paramref name="pressure" />.</summary>
    private double IsentropicTemperature(double pressure)
    {
        double ratio = Math.Max(pressure, 1.0e-9) / _nozzle.ChamberPressure;
        return _nozzle.ChamberTemperature * Math.Pow(ratio, _isentropicTemperatureExponent);
    }

    /// <summary>
    ///     Weight of the subsonic pocket behind the Mach disk: one just downstream of the disk on the axis,
    ///     zero upstream of it, fading radially outside the disk and over about a cell downstream.  Past that
    ///     the reflected cell train takes over again, which is what keeps the diamonds visible.
    /// </summary>
    private double PressurePocket(double x, double r)
    {
        if (!_model.HasMachDisk)
        {
            return 0.0;
        }

        // A normal shock is thinner than any grid we can afford, so the texture would carry a one-texel step:
        // the disk then renders as a hard-edged disc that looks like the plume is severed. Spread the onset over
        // a couple of texels of the axial axis instead; the physical jump is preserved, only its resolution is
        // honest about the grid.
        double shockThickness = Math.Max(0.02 * _model.CellLength, _model.MachDiskPosition * 0.015);
        if (x < _model.MachDiskPosition - shockThickness)
        {
            return 0.0;
        }

        double onset = NozzleFlow.SmoothStep(
            _model.MachDiskPosition - shockThickness,
            _model.MachDiskPosition + shockThickness,
            x
        );
        double radius = _model.BubbleRadius(x);
        double radialMask = 1.0 - NozzleFlow.SmoothStep(0.85 * radius, 1.20 * radius, r);
        double axial = Math.Exp(-(x - _model.MachDiskPosition) / (PocketDecay * _model.CellLength));
        return Math.Clamp(radialMask * axial * onset, 0.0, 1.0);
    }

    /// <summary>
    ///     Pressure profile inside one cell, 1 right after the shock and 0 at the cell minimum.  The fast
    ///     initial drop and the long tail are deliberate: the gas expands quickly behind the reflected shock
    ///     and then drifts at near ambient pressure until the next reflection arrives.
    /// </summary>
    private static double CellWave(double fraction) => Math.Pow(Math.Clamp(1.0 - fraction, 0.0, 1.0), RampExponent);

    private static double Sq(double value) => value * value;
}
