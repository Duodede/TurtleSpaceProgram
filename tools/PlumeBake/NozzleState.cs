namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Nozzle exit state derived from the chamber conditions: the exit Mach number solves the isentropic
///     area-ratio relation, and everything else follows from that one number.  This is the anchor of the
///     whole field — the axial profile starts here, and the ambient slices only change the pressure ratio
///     computed from <see cref="ExitPressure" />.
/// </summary>
internal readonly struct NozzleState
{
    private NozzleState(FuelPreset preset, double areaRatio, double exitRadius)
    {
        Preset = preset;
        AreaRatio = areaRatio;
        ExitRadius = exitRadius;
        ExitDiameter = 2.0 * exitRadius;
        Gamma = preset.Gamma;
        GasConstant = preset.GasConstant;
        ChamberPressure = preset.ChamberPressure;
        ChamberTemperature = preset.ChamberTemperature;

        ExitMach = NozzleFlow.SupersonicMachForAreaRatio(areaRatio, Gamma);
        StagnationTemperatureRatio = NozzleFlow.StagnationTemperatureRatio(ExitMach, Gamma);
        StagnationPressureRatio = NozzleFlow.StagnationPressureRatio(ExitMach, Gamma);

        ExitPressure = ChamberPressure / StagnationPressureRatio;
        ExitTemperature = ChamberTemperature / StagnationTemperatureRatio;
        ExitDensity = ExitPressure / (GasConstant * ExitTemperature);
        ExitSoundSpeed = Math.Sqrt(Gamma * GasConstant * ExitTemperature);
        ExitVelocity = ExitMach * ExitSoundSpeed;

        // Characteristic velocity c* = p0 At / mdot, so the mass flow falls straight out of the chamber
        // state without a hard-coded 1600 m/s reference.
        double characteristicVelocity = Math.Sqrt(GasConstant * ChamberTemperature / Gamma)
            * Math.Pow(2.0 / (Gamma + 1.0), 0.5 - (Gamma / (Gamma - 1.0)));
        double exitArea = Math.PI * exitRadius * exitRadius;
        MassFlow = ChamberPressure * (exitArea / areaRatio) / Math.Max(characteristicVelocity, 1.0);
    }

    /// <summary>Propellant numbers the state was derived from.</summary>
    public FuelPreset Preset { get; }

    /// <summary>Nozzle area ratio Ae/At.</summary>
    public double AreaRatio { get; }

    /// <summary>Nozzle exit radius, metres.</summary>
    public double ExitRadius { get; }

    /// <summary>Nozzle exit diameter, metres.</summary>
    public double ExitDiameter { get; }

    /// <summary>Ratio of specific heats.</summary>
    public double Gamma { get; }

    /// <summary>Specific gas constant, J/(kg K).</summary>
    public double GasConstant { get; }

    /// <summary>Chamber stagnation pressure, pascals.</summary>
    public double ChamberPressure { get; }

    /// <summary>Chamber stagnation temperature, kelvin.</summary>
    public double ChamberTemperature { get; }

    /// <summary>Exit Mach number (supersonic branch).</summary>
    public double ExitMach { get; }

    /// <summary>Stagnation temperature ratio T0/Te.</summary>
    public double StagnationTemperatureRatio { get; }

    /// <summary>Stagnation pressure ratio p0/pe.</summary>
    public double StagnationPressureRatio { get; }

    /// <summary>Exit static pressure, pascals.</summary>
    public double ExitPressure { get; }

    /// <summary>Exit static temperature, kelvin.</summary>
    public double ExitTemperature { get; }

    /// <summary>Exit density, kg/m3.</summary>
    public double ExitDensity { get; }

    /// <summary>Exit speed of sound, m/s.</summary>
    public double ExitSoundSpeed { get; }

    /// <summary>Exit velocity, m/s.</summary>
    public double ExitVelocity { get; }

    /// <summary>Mass flow, kg/s.</summary>
    public double MassFlow { get; }

    /// <summary>Solves the exit state from a preset plus the geometric inputs.</summary>
    public static NozzleState Compute(FuelPreset preset, double areaRatio, double exitRadius)
    {
        if (!(areaRatio > 1.0))
        {
            throw new InvalidOperationException($"area ratio must be greater than 1, got {areaRatio}");
        }

        if (!(exitRadius > 0.0))
        {
            throw new InvalidOperationException($"exit radius must be positive, got {exitRadius}");
        }

        return new NozzleState(preset, areaRatio, exitRadius);
    }
}
