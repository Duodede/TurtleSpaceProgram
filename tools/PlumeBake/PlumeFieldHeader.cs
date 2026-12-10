namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     The 32-byte file header of a <c>.plumefield</c> asset (docs/0007-plume-field-format.md §2.1).
///     Repeating magic, version, dimensions and the reference extents that the reader validates against.
/// </summary>
internal struct PlumeFieldHeader
{
    /// <summary>Fixed ASCII magic, <c>PTFL</c>.</summary>
    public const string Magic = "PTFL";

    /// <summary>Format version this tool writes.</summary>
    public const ushort CurrentVersion = 1;

    /// <summary>On-disk size of the header, bytes.</summary>
    public const int Size = 32;

    /// <summary>Format version that was read or written.</summary>
    public ushort Version;

    /// <summary>Number of ambient-pressure slices, 1..32.</summary>
    public ushort LayerCount;

    /// <summary>Axial texels per layer.</summary>
    public ushort Width;

    /// <summary>Radial texels per layer.</summary>
    public ushort Height;

    /// <summary>Largest axial window over all layers, metres.  Validation only.</summary>
    public float AxialExtentRef;

    /// <summary>Largest radial window over all layers, metres.  Validation only.</summary>
    public float RadialExtentRef;
}
