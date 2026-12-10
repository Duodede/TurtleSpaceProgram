using System.Text;

namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Parses a <c>.plumefield</c> file.  Structural problems (magic, version, dimensions, size mismatch) are
///     rejected here so that everything downstream can assume a well-formed layout; the remaining invariants
///     of docs/0007-plume-field-format.md §4 are checked by <see cref="PlumeFieldVerifier" />.
/// </summary>
internal static class PlumeFieldReader
{
    /// <summary>Reads and validates the structure of a plume field file.</summary>
    public static PlumeFieldFile Read(string path)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"plume field not found: {path}");
        }

        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length < PlumeFieldHeader.Size)
        {
            throw new InvalidOperationException($"{path}: {bytes.Length} bytes is shorter than the {PlumeFieldHeader.Size}-byte header");
        }

        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);

        string magic = Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (magic != PlumeFieldHeader.Magic)
        {
            throw new InvalidOperationException($"{path}: bad magic '{magic}', expected '{PlumeFieldHeader.Magic}'");
        }

        var header = new PlumeFieldHeader
        {
            Version = reader.ReadUInt16(),
            LayerCount = reader.ReadUInt16(),
            Width = reader.ReadUInt16(),
            Height = reader.ReadUInt16(),
        };

        uint reserved = reader.ReadUInt32();
        header.AxialExtentRef = reader.ReadSingle();
        header.RadialExtentRef = reader.ReadSingle();
        float reservedFloat = reader.ReadSingle();
        uint reservedTail = reader.ReadUInt32();

        if (header.Version != PlumeFieldHeader.CurrentVersion)
        {
            throw new InvalidOperationException($"{path}: version {header.Version}, expected {PlumeFieldHeader.CurrentVersion}");
        }

        if (reserved != 0 || reservedFloat != 0.0f || reservedTail != 0)
        {
            throw new InvalidOperationException($"{path}: reserved header fields are not zero");
        }

        if (header.LayerCount is < 1 or > PlumeFieldWriter.MaximumLayers)
        {
            throw new InvalidOperationException($"{path}: layerCount {header.LayerCount} outside 1..{PlumeFieldWriter.MaximumLayers}");
        }

        if (header.Width < 2 || header.Height < 2)
        {
            throw new InvalidOperationException($"{path}: grid {header.Width}x{header.Height} smaller than 2x2");
        }

        long texelFloats = (long)header.LayerCount * header.Width * header.Height * PlumeFieldWriter.TexelAxes;
        long expectedLength = PlumeFieldHeader.Size
            + ((long)header.LayerCount * PlumeLayerHeader.Size)
            + (texelFloats * sizeof(float));

        if (bytes.Length != expectedLength)
        {
            throw new InvalidOperationException(
                $"{path}: {bytes.Length} bytes, header implies {expectedLength} (layerCount {header.LayerCount}, "
                + $"grid {header.Width}x{header.Height})");
        }

        var headers = new PlumeLayerHeader[header.LayerCount];
        for (int i = 0; i < header.LayerCount; i++)
        {
            headers[i] = new PlumeLayerHeader
            {
                AmbientPressure = reader.ReadSingle(),
                AmbientDensity = reader.ReadSingle(),
                ExitPressure = reader.ReadSingle(),
                ExitRadius = reader.ReadSingle(),
                ExitVelocity = reader.ReadSingle(),
                ExitTemperature = reader.ReadSingle(),
                LengthScale = reader.ReadSingle(),
                RadiusScale = reader.ReadSingle(),
                MachDiskPosition = reader.ReadSingle(),
                MachDiskRadius = reader.ReadSingle(),
                Gamma = reader.ReadSingle(),
            };

            float sliceReserved = reader.ReadSingle();
            if (sliceReserved != 0.0f)
            {
                throw new InvalidOperationException($"{path}: slice {i} reserved field is {sliceReserved}, expected 0");
            }
        }

        var layers = new List<PlumeLayer>(header.LayerCount);
        var texels = new float[header.Width * header.Height * PlumeFieldWriter.TexelAxes];
        for (int i = 0; i < header.LayerCount; i++)
        {
            for (int t = 0; t < texels.Length; t++)
            {
                texels[t] = reader.ReadSingle();
            }

            var statistics = PlumeLayerStatistics.Gather(
                texels,
                header.Width,
                header.Height,
                headers[i].LengthScale,
                headers[i].RadiusScale);

            layers.Add(new PlumeLayer(null, headers[i], (float[])texels.Clone(), statistics));
        }

        return new PlumeFieldFile(header, layers, bytes.Length);
    }
}
