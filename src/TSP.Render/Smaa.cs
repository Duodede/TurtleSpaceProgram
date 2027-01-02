using System.Reflection;

namespace TSP.Render;

/// <summary>
///     SMAA 1x lookup tables and tuning constants.
///     <para>
///         The area (160x560, RG8) and search (64x16, R8) tables are the precomputed tables from Jorge
///         Jimenez's SMAA reference implementation (MIT, see <c>reference/SMAA/LICENSE</c>). They are embedded as
///         raw binaries by the project file and read once when the renderer is constructed. The binary layout is
///         tightly packed rows (no row padding), which is what <c>VkImage</c> upload expects for R8G8_UNORM / R8_UNORM.
///     </para>
/// </summary>
internal static class Smaa
{
    public const int AreaWidth = 160;
    public const int AreaHeight = 560;
    public const int AreaBytesPerPixel = 2;
    public const int AreaByteLength = AreaWidth * AreaHeight * AreaBytesPerPixel;

    public const int SearchWidth = 64;
    public const int SearchHeight = 16;
    public const int SearchByteLength = SearchWidth * SearchHeight;

    // Preset "High" of the reference implementation, tuned for this renderer: threshold 0.05 (reference 0.1)
    // combined with colour edge detection in the edge pass. The GLSL in ShaderSources.Smaa.cs repeats these
    // numbers as #defines; the smoke test locks the two together.
    public const float Threshold = 0.05f;
    public const int MaxSearchSteps = 16;
    public const int MaxSearchStepsDiag = 8;
    public const int CornerRounding = 25;

    private const string AreaResourceName = "TSP.Render.AntiAliasing.SmaaAreaTex.bin";
    private const string SearchResourceName = "TSP.Render.AntiAliasing.SmaaSearchTex.bin";

    private static readonly byte[] AreaPixels = Load(AreaResourceName, AreaByteLength);
    private static readonly byte[] SearchPixels = Load(SearchResourceName, SearchByteLength);

    /// <summary>Area table bytes (RG8, 160x560). Cached for the process lifetime; do not mutate.</summary>
    public static byte[] AreaTexels => AreaPixels;

    /// <summary>Search table bytes (R8, 64x16). Cached for the process lifetime; do not mutate.</summary>
    public static byte[] SearchTexels => SearchPixels;

    private static byte[] Load(string resourceName, int expectedBytes)
    {
        var assembly = typeof(Smaa).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"SMAA lookup table '{resourceName}' is missing from TSP.Render (check the EmbeddedResource entries)"
            );

        var bytes = new byte[expectedBytes];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new InvalidOperationException($"SMAA lookup table '{resourceName}' is larger than {expectedBytes} bytes");

        return bytes;
    }
}
