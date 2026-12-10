namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Read-back view of a <c>.plumefield</c> file: the file header plus every slice, in stored order.
/// </summary>
internal sealed class PlumeFieldFile
{
    public PlumeFieldFile(PlumeFieldHeader header, List<PlumeLayer> layers, long byteLength)
    {
        Header = header;
        Layers = layers;
        ByteLength = byteLength;
    }

    /// <summary>Parsed file header.</summary>
    public PlumeFieldHeader Header { get; }

    /// <summary>Parsed slices, in stored (descending ambient pressure) order.</summary>
    public List<PlumeLayer> Layers { get; }

    /// <summary>Size of the file on disk, bytes.</summary>
    public long ByteLength { get; }
}
