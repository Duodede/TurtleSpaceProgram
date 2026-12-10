using System.IO;

namespace ProjectTurtle.Render;

/// <summary>
///     Every propellant's baked field in one texture. All fields share the same grid and the same number of
///     ambient-pressure slices, and the layers are concatenated as <c>fuel * LayersPerField + slice</c>, so the
///     shader only ever needs one layer index and one 2D texture binding.
///     <para>
///         A propellant without a baked file aliases the closest one that exists (hypergolic falls back to
///         methalox, solid to kerosene) rather than failing: the plume still has to render while the asset set is
///         being filled in. The fallback is logged by the caller, not here.
///     </para>
/// </summary>
public sealed class PlumeFieldSet
{
    private const int FuelCount = 5;

    private readonly PlumeField?[] _fields;
    private readonly int[] _sourceFuel;
    private readonly float[] _texels;

    private PlumeFieldSet(PlumeField?[] fields, int[] sourceFuel, float[] texels, int width, int height, int layers)
    {
        _fields = fields;
        _sourceFuel = sourceFuel;
        _texels = texels;
        Width = width;
        Height = height;
        LayersPerField = layers;
    }

    public int Width { get; }

    public int Height { get; }

    public int LayersPerField { get; }

    /// <summary>Total layers in the flattened texture.</summary>
    public int LayerCount => LayersPerField * FuelCount;

    /// <summary>Rows of the flattened texture: every layer of every propellant stacked vertically.</summary>
    public int TextureHeight => Height * LayerCount;

    /// <summary>Flattened RGBA texel data, ready for a half-float upload.</summary>
    public float[] Texels => _texels;

    /// <summary>File name used for each propellant, in <see cref="FuelType" /> order.</summary>
    private static readonly string[] FileNames =
    [
        "kerosene.plumefield",
        "methalox.plumefield",
        "hydrolox.plumefield",
        "hypergolic.plumefield",
        "solid.plumefield",
    ];

    /// <summary>Fallback order per propellant: the first file that exists wins.</summary>
    private static readonly int[][] Fallbacks =
    [
        [0],
        [1, 0],
        [2, 1, 0],
        [3, 1, 0],
        [4, 0],
    ];

    /// <summary>Loads every field found in <paramref name="directory" /> and concatenates them.</summary>
    public static PlumeFieldSet Load(string directory)
    {
        var loaded = new PlumeField?[FuelCount];
        for (var fuel = 0; fuel < FuelCount; fuel++)
        {
            var path = Path.Combine(directory, FileNames[fuel]);
            if (File.Exists(path))
                loaded[fuel] = PlumeField.Load(path);
        }

        // The first propellant with a field defines the grid everything else has to match.
        var reference = Array.Find(loaded, field => field is not null);
        if (reference is null)
            throw new InvalidOperationException(
                $"no plume field found in {directory}; run `dotnet run --project tools/PlumeBake` to bake them"
            );

        var width = reference.Width;
        var height = reference.Height;
        var layers = reference.LayerCount;

        var fields = new PlumeField?[FuelCount];
        var sourceFuel = new int[FuelCount];
        for (var fuel = 0; fuel < FuelCount; fuel++)
        {
            var index = -1;
            foreach (var candidate in Fallbacks[fuel])
            {
                if (loaded[candidate] is null)
                    continue;

                index = candidate;
                break;
            }

            if (index < 0)
                index = Array.IndexOf(loaded, reference);

            var field = loaded[index]!;
            if (field.Width != width || field.Height != height || field.LayerCount != layers)
                throw new InvalidDataException(
                    $"{FileNames[index]} has grid {field.Width}x{field.Height}x{field.LayerCount}, expected {width}x{height}x{layers}"
                );

            fields[fuel] = field;
            sourceFuel[fuel] = index;
        }

        var texels = new float[width * height * layers * FuelCount * 4];
        var stride = width * height * layers * 4;
        for (var fuel = 0; fuel < FuelCount; fuel++)
            Array.Copy(fields[fuel]!.Texels, 0, texels, fuel * stride, stride);

        return new PlumeFieldSet(fields, sourceFuel, texels, width, height, layers);
    }

    /// <summary>Propellant whose field is actually used for <paramref name="fuel" /> (fallbacks differ).</summary>
    public int SourceFuel(FuelType fuel) => _sourceFuel[(int)fuel];

    /// <summary>Picks the two layers that bracket <paramref name="ambientPressure" /> for one propellant.</summary>
    public void SelectLayer(FuelType fuel, float ambientPressure, out int layerA, out int layerB, out float blend)
    {
        var index = (int)fuel;
        var field = _fields[index]!;
        field.SelectLayer(ambientPressure, out var a, out var b, out blend);
        layerA = (index * LayersPerField) + a;
        layerB = (index * LayersPerField) + b;
    }

    /// <summary>Metadata of an absolute layer index (as returned by <see cref="SelectLayer" />).</summary>
    public PlumeFieldLayer LayerByIndex(FuelType fuel, int absoluteLayer)
    {
        var index = (int)fuel;
        var local = Math.Clamp(absoluteLayer - (index * LayersPerField), 0, LayersPerField - 1);
        return _fields[index]!.Layers[local];
    }
}
