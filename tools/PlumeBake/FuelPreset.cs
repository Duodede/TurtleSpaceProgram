namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Chamber and exhaust-gas numbers of one propellant family.  These are the only inputs the plume
///     model needs besides the ambient pressure: the exit Mach number follows from the area ratio, and
///     everything else (pressure, temperature, density, velocity) follows isentropically from the chamber
///     state, which is why the three presets produce genuinely different plumes instead of the same shape
///     with a different tint.
/// </summary>
internal readonly struct FuelPreset
{
    public FuelPreset(string name, double chamberPressure, double chamberTemperature, double gamma, double gasConstant)
    {
        Name = name;
        ChamberPressure = chamberPressure;
        ChamberTemperature = chamberTemperature;
        Gamma = gamma;
        GasConstant = gasConstant;
    }

    /// <summary>Stable identifier used on the command line and in the output file names.</summary>
    public string Name { get; }

    /// <summary>Stagnation (chamber) pressure, pascals.</summary>
    public double ChamberPressure { get; }

    /// <summary>Stagnation (chamber) temperature, kelvin.</summary>
    public double ChamberTemperature { get; }

    /// <summary>Ratio of specific heats of the exhaust.</summary>
    public double Gamma { get; }

    /// <summary>Specific gas constant of the exhaust, J/(kg K).</summary>
    public double GasConstant { get; }

    /// <summary>Kerosene / LOX, gas-generator class engine: 7 MPa, 2900 K, gamma 1.2, R 346.4.</summary>
    public static readonly FuelPreset Kerosene = new("kerosene", 7.0e6, 2900.0, 1.20, 346.4);

    /// <summary>Methane / LOX: hotter and lighter exhaust, so the same nozzle gives a longer plume.</summary>
    public static readonly FuelPreset Methalox = new("methalox", 9.0e6, 3200.0, 1.20, 377.9);

    /// <summary>Hydrogen / LOX: lightest exhaust, highest gas constant, coldest exit of the three.</summary>
    public static readonly FuelPreset Hydrolox = new("hydrolox", 6.0e6, 3400.0, 1.26, 692.9);

    /// <summary>Every preset the tool can bake, in report order.</summary>
    public static readonly FuelPreset[] All = [Kerosene, Methalox, Hydrolox];

    /// <summary>Resolves a preset by its command-line name.  Names are case-insensitive.</summary>
    public static bool TryFind(string name, out FuelPreset preset)
    {
        foreach (FuelPreset candidate in All)
        {
            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                preset = candidate;
                return true;
            }
        }

        preset = default;
        return false;
    }
}
