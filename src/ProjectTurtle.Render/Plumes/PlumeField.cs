using System.Buffers.Binary;
using System.IO;

namespace ProjectTurtle.Render;

/// <summary>
///     Metadata of one baked ambient-pressure slice. Everything here is read from the asset, so the renderer never
///     has to re-derive the nozzle state: the file is the authority on what the field actually contains.
/// </summary>
public readonly struct PlumeFieldLayer
{
    public readonly float AmbientPressure;
    public readonly float AmbientDensity;
    public readonly float ExitPressure;
    public readonly float ExitRadius;
    public readonly float ExitVelocity;
    public readonly float ExitTemperature;
    public readonly float LengthScale;
    public readonly float RadiusScale;
    public readonly float MachDiskPosition;
    public readonly float MachDiskRadius;
    public readonly float Gamma;

    public PlumeFieldLayer(ReadOnlySpan<float> values)
    {
        AmbientPressure = values[0];
        AmbientDensity = values[1];
        ExitPressure = values[2];
        ExitRadius = values[3];
        ExitVelocity = values[4];
        ExitTemperature = values[5];
        LengthScale = values[6];
        RadiusScale = values[7];
        MachDiskPosition = values[8];
        MachDiskRadius = values[9];
        Gamma = values[10];
    }
}

/// <summary>
///     A baked axisymmetric plume field; the format is documented in <c>docs/0007-plume-field-format.md</c>.
///     <para>
///         Layers are flattened into one tall 2D texture instead of being uploaded as a 2D array. Two reasons: the
///         ordinary 2D upload path is reused as is, and the per-layer blend is done by hand anyway (array textures
///         cannot filter across layers), so the flattening costs nothing. Sampling must clamp the row coordinate
///         inside the layer band, or bilinear filtering bleeds between neighbouring layers.
///     </para>
/// </summary>
public sealed class PlumeField
{
    /// <summary>"PTFL" little endian.</summary>
    private const int Magic = 0x4C465450;

    private const int Version = 1;
    private const int FileHeaderBytes = 32;
    private const int LayerHeaderBytes = 48;
    private const int TexelFloats = 4;

    private readonly PlumeFieldLayer[] _layers;
    private readonly float[] _texels;

    private PlumeField(PlumeFieldLayer[] layers, int width, int height, float[] texels)
    {
        _layers = layers;
        _texels = texels;
        Width = width;
        Height = height;
    }

    /// <summary>Samples along the axis.</summary>
    public int Width { get; }

    /// <summary>Samples across the radius, per layer.</summary>
    public int Height { get; }

    /// <summary>Number of ambient-pressure slices.</summary>
    public int LayerCount => _layers.Length;

    /// <summary>Rows of the flattened texture: every layer stacked vertically.</summary>
    public int TextureHeight => Height * LayerCount;

    /// <summary>Layer metadata, sorted by descending ambient pressure.</summary>
    public ReadOnlySpan<PlumeFieldLayer> Layers => _layers;

    /// <summary>Flattened RGBA texel data, ready for a half-float upload.</summary>
    public float[] Texels => _texels;

    /// <summary>
    ///     Reads a <c>.plumefield</c> file. Every invariant the format promises is checked here, because a corrupt
    ///     field would otherwise show up as a silently black or NaN plume.
    /// </summary>
    public static PlumeField Load(string path)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"plume field not readable: {path}", exception);
        }

        if (bytes.Length < FileHeaderBytes)
            throw new InvalidDataException($"plume field {path} is truncated ({bytes.Length} bytes)");

        var span = bytes.AsSpan();
        var magic = BinaryPrimitives.ReadInt32LittleEndian(span);
        if (magic != Magic)
            throw new InvalidDataException($"plume field {path} has a bad magic (0x{magic:X8})");

        var version = BinaryPrimitives.ReadUInt16LittleEndian(span[4..]);
        if (version != Version)
            throw new InvalidDataException($"plume field {path} has unsupported version {version}");

        var layerCount = BinaryPrimitives.ReadUInt16LittleEndian(span[6..]);
        var width = BinaryPrimitives.ReadUInt16LittleEndian(span[8..]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(span[10..]);

        if (layerCount == 0 || width < 2 || height < 2)
            throw new InvalidDataException($"plume field {path} has a degenerate size {width}x{height}x{layerCount}");

        var bodyBytes = layerCount * LayerHeaderBytes + layerCount * width * height * TexelFloats * sizeof(float);
        if (bytes.Length < FileHeaderBytes + bodyBytes)
            throw new InvalidDataException(
                $"plume field {path} is truncated: {bytes.Length} bytes, expected {FileHeaderBytes + bodyBytes}"
            );

        var layers = new PlumeFieldLayer[layerCount];
        var headerValues = new float[12];
        for (var layer = 0; layer < layerCount; layer++)
        {
            var offset = FileHeaderBytes + layer * LayerHeaderBytes;
            for (var i = 0; i < headerValues.Length; i++)
                headerValues[i] = BinaryPrimitives.ReadSingleLittleEndian(span[(offset + i * sizeof(float))..]);

            layers[layer] = new PlumeFieldLayer(headerValues);

            if (layers[layer].LengthScale <= 0.0f || layers[layer].RadiusScale <= 0.0f)
                throw new InvalidDataException($"plume field {path} layer {layer} has a non-positive extent");

            if (layer > 0 && layers[layer].AmbientPressure > layers[layer - 1].AmbientPressure)
                throw new InvalidDataException($"plume field {path} layers are not sorted by ambient pressure");
        }

        var texelCount = layerCount * width * height * TexelFloats;
        var texels = new float[texelCount];
        var dataOffset = FileHeaderBytes + layerCount * LayerHeaderBytes;
        for (var i = 0; i < texelCount; i++)
        {
            var value = BinaryPrimitives.ReadSingleLittleEndian(span[(dataOffset + i * sizeof(float))..]);
            if (!float.IsFinite(value))
                throw new InvalidDataException($"plume field {path} has a non-finite texel at {i}");

            texels[i] = value;
        }

        return new PlumeField(layers, width, height, texels);
    }

    /// <summary>
    ///     Picks the two layers that bracket <paramref name="ambientPressure" /> and the blend between them. The
    ///     layers are spaced on a log scale, so the interpolation happens in log space too.
    /// </summary>
    public void SelectLayer(float ambientPressure, out int layerA, out int layerB, out float blend)
    {
        var pressure = MathF.Max(ambientPressure, 1.0f);
        var count = _layers.Length;

        if (count == 1 || pressure >= _layers[0].AmbientPressure)
        {
            layerA = 0;
            layerB = 0;
            blend = 0.0f;
            return;
        }

        if (pressure <= _layers[count - 1].AmbientPressure)
        {
            layerA = count - 1;
            layerB = count - 1;
            blend = 0.0f;
            return;
        }

        var index = 0;
        while (index < count - 2 && _layers[index + 1].AmbientPressure > pressure)
            index++;

        var high = MathF.Log(MathF.Max(_layers[index].AmbientPressure, 1.0f));
        var low = MathF.Log(MathF.Max(_layers[index + 1].AmbientPressure, 1.0f));
        var value = MathF.Log(pressure);
        var range = MathF.Max(high - low, 1.0e-6f);

        layerA = index;
        layerB = index + 1;
        blend = Math.Clamp((high - value) / range, 0.0f, 1.0f);
    }

    /// <summary>Density ratio, temperature and Mach number at one field coordinate (0..1 for both axes).</summary>
    public void SampleAt(int layer, float axial01, float radial01, out float density, out float temperature)
    {
        var x = Math.Clamp((int)(axial01 * Width), 0, Width - 1);
        var y = Math.Clamp((int)(radial01 * Height), 0, Height - 1);
        var index = ((layer * Height + y) * Width + x) * TexelFloats;

        density = _texels[index];
        temperature = _texels[index + 1];
    }
}
