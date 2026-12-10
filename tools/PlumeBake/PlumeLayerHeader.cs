namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     The 48-byte per-slice header (docs/0007-plume-field-format.md §2.2).  It carries everything a sampler
///     needs to map a physical point into texel space and to know what the slice represents, including the
///     geometric quantities that are expensive to re-derive at runtime (cell length is not stored, but the
///     Mach disk stand-off is).
/// </summary>
internal struct PlumeLayerHeader
{
    /// <summary>On-disk size of one slice header, bytes.</summary>
    public const int Size = 48;

    /// <summary>Ambient pressure of this slice, pascals.  Slices are stored in descending order.</summary>
    public float AmbientPressure;

    /// <summary>Ambient density of this slice, kg/m3.</summary>
    public float AmbientDensity;

    /// <summary>Nozzle exit static pressure, pascals.</summary>
    public float ExitPressure;

    /// <summary>Nozzle exit radius, metres.</summary>
    public float ExitRadius;

    /// <summary>Nozzle exit velocity, m/s.</summary>
    public float ExitVelocity;

    /// <summary>Nozzle exit static temperature, kelvin.</summary>
    public float ExitTemperature;

    /// <summary>Axial sampling window, metres.</summary>
    public float LengthScale;

    /// <summary>Radial sampling window, metres.</summary>
    public float RadiusScale;

    /// <summary>Mach disk stand-off from the exit plane, metres; 0 when the slice has no disk.</summary>
    public float MachDiskPosition;

    /// <summary>Mach disk radius, metres; 0 when the slice has no disk.</summary>
    public float MachDiskRadius;

    /// <summary>Ratio of specific heats of the exhaust.</summary>
    public float Gamma;
}
