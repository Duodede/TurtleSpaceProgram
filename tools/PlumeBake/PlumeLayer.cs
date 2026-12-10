namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     One baked ambient-pressure slice: the header that describes it, the texels in file order and the
///     statistics gathered while sampling.
/// </summary>
internal sealed class PlumeLayer
{
    public PlumeLayer(PlumeLayerModel? model, PlumeLayerHeader header, float[] texels, PlumeLayerStatistics statistics)
    {
        Model = model;
        Header = header;
        Texels = texels;
        Statistics = statistics;
    }

    /// <summary>
    ///     Model the slice was sampled from; the preview and the report read the derived shape from it.
    ///     Null for a slice that was read back from disk, where only the header and the texels exist.
    /// </summary>
    public PlumeLayerModel? Model { get; }

    /// <summary>On-disk slice header.</summary>
    public PlumeLayerHeader Header { get; }

    /// <summary>Flat texel array: four floats per texel, rows of width texels, height rows.</summary>
    public float[] Texels { get; }

    /// <summary>Summary statistics of the slice.</summary>
    public PlumeLayerStatistics Statistics { get; }
}
