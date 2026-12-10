using System.Text;

namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Serialises a baked plume field to the byte layout of docs/0007-plume-field-format.md.  The whole file
///     is produced in memory and only then written, so a validation failure never leaves a half-written
///     asset behind, and the caller can hash the exact bytes that end up on disk.
/// </summary>
internal static class PlumeFieldWriter
{
    /// <summary>Floats per texel in the body.</summary>
    public const int TexelAxes = 4;

    /// <summary>Index of the density-ratio channel inside a texel.</summary>
    public const int DensityChannel = 0;

    /// <summary>Index of the static-temperature channel inside a texel.</summary>
    public const int TemperatureChannel = 1;

    /// <summary>Index of the Mach-number channel inside a texel.</summary>
    public const int MachChannel = 2;

    /// <summary>Index of the reserved channel inside a texel.</summary>
    public const int ReservedChannel = 3;

    /// <summary>Bytes per texel: four float32.</summary>
    public const int TexelSize = TexelAxes * sizeof(float);

    /// <summary>Maximum number of slices the format allows.</summary>
    public const int MaximumLayers = 32;

    /// <summary>Serialises the layers into the exact bytes of a <c>.plumefield</c> file.</summary>
    public static byte[] Serialize(IReadOnlyList<PlumeLayer> layers, int width, int height, float axialExtentRef, float radialExtentRef)
    {
        Validate(layers, width, height);

        var header = new PlumeFieldHeader
        {
            Version = PlumeFieldHeader.CurrentVersion,
            LayerCount = (ushort)layers.Count,
            Width = (ushort)width,
            Height = (ushort)height,
            AxialExtentRef = axialExtentRef,
            RadialExtentRef = radialExtentRef,
        };

        int capacity = PlumeFieldHeader.Size
            + (layers.Count * PlumeLayerHeader.Size)
            + (layers.Count * width * height * TexelSize);

        using var stream = new MemoryStream(capacity);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        // --- File header (32 B) ---------------------------------------------------------------------
        writer.Write(Encoding.ASCII.GetBytes(PlumeFieldHeader.Magic));
        writer.Write(header.Version);
        writer.Write(header.LayerCount);
        writer.Write(header.Width);
        writer.Write(header.Height);
        writer.Write(0u); // reserved
        writer.Write(header.AxialExtentRef);
        writer.Write(header.RadialExtentRef);
        writer.Write(0.0f); // reserved
        writer.Write(0u); // reserved

        // --- Slice headers (48 B each) --------------------------------------------------------------
        foreach (PlumeLayer layer in layers)
        {
            PlumeLayerHeader slice = layer.Header;
            writer.Write(slice.AmbientPressure);
            writer.Write(slice.AmbientDensity);
            writer.Write(slice.ExitPressure);
            writer.Write(slice.ExitRadius);
            writer.Write(slice.ExitVelocity);
            writer.Write(slice.ExitTemperature);
            writer.Write(slice.LengthScale);
            writer.Write(slice.RadiusScale);
            writer.Write(slice.MachDiskPosition);
            writer.Write(slice.MachDiskRadius);
            writer.Write(slice.Gamma);
            writer.Write(0.0f); // reserved
        }

        // --- Body -----------------------------------------------------------------------------------
        foreach (PlumeLayer layer in layers)
        {
            float[] texels = layer.Texels;
            for (int i = 0; i < texels.Length; i++)
            {
                writer.Write(texels[i]);
            }
        }

        writer.Flush();
        if (stream.Length != capacity)
        {
            throw new InvalidOperationException($"plume field serialised to {stream.Length} bytes, expected {capacity}");
        }

        return stream.ToArray();
    }

    /// <summary>Serialises and writes the file, creating the directory when needed.</summary>
    public static void Write(string path, IReadOnlyList<PlumeLayer> layers, int width, int height, float axialExtentRef, float radialExtentRef)
    {
        byte[] bytes = Serialize(layers, width, height, axialExtentRef, radialExtentRef);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(path, bytes);
    }

    private static void Validate(IReadOnlyList<PlumeLayer> layers, int width, int height)
    {
        if (layers.Count is < 1 or > MaximumLayers)
        {
            throw new InvalidOperationException($"layer count {layers.Count} outside the 1..{MaximumLayers} the format allows");
        }

        if (width is < 2 or > ushort.MaxValue || height is < 2 or > ushort.MaxValue)
        {
            throw new InvalidOperationException($"grid {width}x{height} outside the 2..{ushort.MaxValue} the format allows");
        }

        float previousPressure = float.PositiveInfinity;
        for (int i = 0; i < layers.Count; i++)
        {
            PlumeLayerHeader slice = layers[i].Header;

            if (slice.LengthScale <= 0.0f || slice.RadiusScale <= 0.0f || slice.ExitRadius <= 0.0f)
            {
                throw new InvalidOperationException(
                    $"layer {i}: lengthScale/radiusScale/exitRadius must be positive "
                    + $"({slice.LengthScale}, {slice.RadiusScale}, {slice.ExitRadius})");
            }

            if (!(slice.AmbientPressure < previousPressure))
            {
                throw new InvalidOperationException(
                    $"layer {i}: ambient pressure {slice.AmbientPressure} is not below the previous slice ({previousPressure})");
            }

            previousPressure = slice.AmbientPressure;

            float[] texels = layers[i].Texels;
            if (texels.Length != width * height * TexelAxes)
            {
                throw new InvalidOperationException(
                    $"layer {i}: {texels.Length} floats, expected {width * height * TexelAxes}");
            }

            for (int t = 0; t < texels.Length; t += TexelAxes)
            {
                float density = texels[t + DensityChannel];
                float temperature = texels[t + TemperatureChannel];
                if (!float.IsFinite(density) || !float.IsFinite(temperature))
                {
                    throw new InvalidOperationException($"layer {i}: non-finite texel at index {t / TexelAxes} ({density}, {temperature})");
                }

                if (density < 0.0f || temperature < 0.0f)
                {
                    throw new InvalidOperationException(
                        $"layer {i}: negative texel at index {t / TexelAxes} (rho={density}, T={temperature})");
                }
            }
        }
    }
}
