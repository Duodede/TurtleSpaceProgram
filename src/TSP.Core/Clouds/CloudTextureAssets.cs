using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using TSP.Core.Terrain;
using TSP.Core.World;

namespace TSP.Core.Clouds;

/// <summary>Equirectangular cloud weather map: R coverage, G cloud type, B top bias, A high cirrus (reserved).</summary>
public sealed class CloudWeatherTexture
{
    public CloudWeatherTexture(int width, int height, byte[] rgba)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        ArgumentNullException.ThrowIfNull(rgba);
        if (rgba.Length != width * height * 4)
            throw new ArgumentException($"weather 像素长度应为 {width * height * 4}，实际 {rgba.Length}。", nameof(rgba));

        Width = width;
        Height = height;
        Rgba = rgba;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Linear (non-sRGB) RGBA8 texels, row-major, v = 0 at the north pole.</summary>
    public byte[] Rgba { get; }
}

/// <summary>
///     Builds and caches the cloud weather map per body from its <see cref="CloudProfile" />: a deterministic,
///     authoring-free equirectangular texture sampled from spherical climate bands and 3D direction-space noise,
///     so the longitude seam and the poles have no discontinuity. Same caching contract as TerrainTextureAssets.
/// </summary>
public static class CloudTextureAssets
{
    public const string FileName = "weather.png";
    public const string MetaFileName = "weather.meta";

    /// <summary>Bump when the channel derivation changes so cached maps are rebuilt.</summary>
    public const int GeneratorVersion = 4;

    /// <summary>Default weather-map width (height = width / 2).</summary>
    public const int MaxWidth = 2048;

    /// <summary>Low quality cache width (separate file, never overwrites the full map).</summary>
    public const int LowWidth = 1024;

    private static string Suffix(int width) => width >= MaxWidth ? string.Empty : $"-{width}";

    private static string Describe(CloudProfile profile, int width, int height) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"version={GeneratorVersion}\n" +
            $"style={profile.Weather}\n" +
            $"seed={profile.Seed}\n" +
            $"size={width}x{height}\n"
        );

    /// <summary>Builds the weather map at <paramref name="width" />×<paramref name="width" />/2 without touching disk.</summary>
    public static CloudWeatherTexture Create(CloudProfile profile, int width)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (width < 64 || width > 8192 || (width & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(width), $"weather width must be an even value in 64..8192 (got {width}).");

        int height = Math.Max(4, width / 2);
        var rgba = new byte[width * height * 4];
        int seed = profile.Seed;
        CloudWeatherStyle style = profile.Weather;

        Parallel.For(0, height, y =>
        {
            double v = (y + 0.5) / height;
            double lat = (0.5 - v) * Math.PI;
            double sinLat = Math.Sin(lat);
            double cosLat = Math.Cos(lat);
            for (int x = 0; x < width; x++)
            {
                double u = (x + 0.5) / width;
                double lon = (u - 0.5) * (Math.PI * 2.0);
                float dx = (float)(cosLat * Math.Cos(lon));
                float dy = (float)sinLat;
                float dz = (float)(cosLat * Math.Sin(lon));

                Sample(style, seed, dx, dy, dz, (float)Math.Abs(lat), out float coverage, out float type, out float topBias, out float cirrus);

                int o = ((y * width) + x) * 4;
                rgba[o + 0] = ToByte(coverage);
                rgba[o + 1] = ToByte(type);
                rgba[o + 2] = ToByte(topBias);
                rgba[o + 3] = ToByte(cirrus);
            }
        });

        return new CloudWeatherTexture(width, height, rgba);
    }

    /// <summary>
    ///     Loads the cached weather map when its fingerprint matches, otherwise generates, writes and returns it.
    /// </summary>
    public static CloudWeatherTexture LoadOrCreate(string directory, CloudProfile profile, int width, out bool created)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(profile);

        int height = Math.Max(4, width / 2);
        string suffix = Suffix(width);
        string imagePath = Path.Combine(directory, $"weather{suffix}.png");
        string metaPath = Path.Combine(directory, $"weather{suffix}.meta");
        string expected = Describe(profile, width, height);

        if (File.Exists(imagePath) && File.Exists(metaPath) && File.ReadAllText(metaPath) == expected)
        {
            PngImage image = PngImage.Load(imagePath);
            if (image.Width == width && image.Height == height)
            {
                created = false;
                return new CloudWeatherTexture(width, height, image.Rgba);
            }
        }

        CloudWeatherTexture texture = Create(profile, width);
        Directory.CreateDirectory(directory);
        new PngImage(width, height, texture.Rgba).Save(imagePath);
        File.WriteAllText(metaPath, expected);
        created = true;
        return texture;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Weather synthesis: every field is a function of the unit sphere direction (no
    // equirect uv noise), so the longitude seam and the poles are continuous by construction.
    // ─────────────────────────────────────────────────────────────────────────────

    private static void Sample(
        CloudWeatherStyle style,
        int seed,
        float dx,
        float dy,
        float dz,
        float absLat,
        out float coverage,
        out float type,
        out float topBias,
        out float cirrus)
    {
        if (style == CloudWeatherStyle.None)
        {
            coverage = 0f;
            type = 0.5f;
            topBias = 0.3f;
            cirrus = 0f;
            return;
        }

        if (style == CloudWeatherStyle.Uniform)
        {
            float uniformN = Fbm(dx * 2.6f + 5.1f, dy * 2.6f - 1.7f, dz * 2.6f + 3.3f, 4, 0.5f, seed + 17);
            float uniformN2 = Fbm(dx * 6.3f - 2.2f, dy * 6.3f + 4.6f, dz * 6.3f + 1.1f, 3, 0.5f, seed + 53);
            coverage = SmoothStep(0.30f, 0.78f, (uniformN * 0.8f) + (uniformN2 * 0.2f));
            type = 0.35f;
            topBias = 0.40f;
            cirrus = Clamp01(0.25f * SmoothStep(0.4f, 0.8f, uniformN2));
            return;
        }

        if (style == CloudWeatherStyle.Banded)
        {
            // Latitudinal bands warped by low-frequency noise, with longitudinal streaks.
            float bandWarp = Fbm(dx * 2.0f + 7.1f, dy * 2.0f - 3.4f, dz * 2.0f + 1.9f, 3, 0.5f, seed + 13) - 0.5f;
            float bands = 0.52f + (0.34f * MathF.Sin((dy * 9.5f) + (bandWarp * 5.0f)));
            float streak = Fbm(dx * 7.5f + 2.3f, dy * 2.1f - 8.2f, dz * 7.5f + 5.5f, 4, 0.55f, seed + 31);
            float eddy = 1.0f - MathF.Abs((2.0f * Fbm(dx * 3.6f - 4.1f, dy * 3.6f + 2.7f, dz * 3.6f - 6.3f, 4, 0.5f, seed + 59)) - 1.0f);
            coverage = SmoothStep(0.14f, 0.88f, Clamp01((bands * 0.72f) + ((streak - 0.5f) * 0.42f) + (SmoothStep(0.74f, 0.95f, eddy) * 0.30f)));
            type = Clamp01(0.40f + (0.25f * MathF.Abs(dy)) + ((streak - 0.5f) * 0.25f));
            topBias = Clamp01(0.35f + (0.35f * bands) + ((streak - 0.5f) * 0.25f));
            cirrus = Clamp01(0.20f + (0.35f * SmoothStep(0.45f, 0.85f, streak)));
            return;
        }

        // EarthLike: equatorial convergence, subtropical clear belt, mid-latitude storm track, polar stratus.
        // Bands bias the coverage probability rather than forcing it: the FBM term is large enough to break the
        // belts into individual systems and clear gaps (cosine of latitude = dy on the unit sphere).
        float itcz = MathF.Exp(-(absLat / 0.16f) * (absLat / 0.16f));
        float subtropics = MathF.Exp(-((absLat - 0.44f) / 0.14f) * ((absLat - 0.44f) / 0.14f));
        float midlat = MathF.Exp(-((absLat - 0.86f) / 0.22f) * ((absLat - 0.86f) / 0.22f));
        float polar = SmoothStep(1.15f, 1.45f, absLat);
        float band = 0.22f + (0.30f * itcz) + (0.22f * midlat) + (0.14f * polar) - (0.22f * subtropics);

        // Longitudinal wet/dry sectors: keep the climate belts from wrapping the planet as unbroken overcast rings.
        float sector = Fbm(dx * 1.7f - 4.3f, dy * 1.7f + 2.2f, dz * 1.7f + 6.5f, 3, 0.5f, seed + 7) - 0.5f;
        float warp = Fbm(dx * 2.2f + 3.1f, dy * 2.2f + 9.2f, dz * 2.2f - 5.4f, 4, 0.5f, seed + 11) - 0.5f;
        float n = Fbm(dx * 4.5f + (warp * 4.0f), dy * 4.5f, dz * 4.5f + (warp * 3.0f), 5, 0.5f, seed + 29);
        float n2 = Fbm(dx * 11.5f - 2.7f, dy * 11.5f + 5.1f, dz * 11.5f - 1.9f, 4, 0.5f, seed + 37);
        float ridged = 1.0f - MathF.Abs((2.0f * Fbm(dx * 6.5f + 1.7f, dy * 6.5f - 2.3f, dz * 6.5f + 4.9f, 4, 0.5f, seed + 47)) - 1.0f);
        float storms = SmoothStep(0.70f, 0.94f, ridged) * (0.35f + (0.65f * Clamp01(itcz + midlat)));

        // (n - 0.5) spans roughly +-0.35; the gain lets weather systems open clear gaps inside a wet belt.
        coverage = SmoothStep(
            0.32f,
            0.92f,
            Clamp01(band + (sector * 0.50f) + ((n - 0.5f) * 1.30f) + ((n2 - 0.5f) * 0.35f) + (storms * 0.30f))
        );

        float convective = Clamp01(itcz + (0.55f * midlat));
        float typeNoise = Fbm(dx * 7.0f - 6.1f, dy * 7.0f + 0.8f, dz * 7.0f - 3.2f, 3, 0.5f, seed + 71);
        type = Clamp01(0.46f - (0.42f * convective) + (0.36f * polar) + ((typeNoise - 0.5f) * 0.35f));

        topBias = Clamp01(0.28f + (0.60f * convective) + ((n - 0.5f) * 0.30f) + (storms * 0.15f));

        float cirrusNoise = Fbm(dx * 5.2f + 4.4f, dy * 5.2f + 1.1f, dz * 5.2f - 7.3f, 4, 0.55f, seed + 97);
        cirrus = Clamp01(0.15f + (0.55f * SmoothStep(0.35f, 0.8f, cirrusNoise) * (0.35f + (0.5f * midlat) + (0.25f * itcz))));
    }

    private static byte ToByte(float value) => (byte)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f);

    private static float Clamp01(float value) => Math.Clamp(value, 0f, 1f);

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - (2f * t));
    }

    private static uint Hash(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)seed + 0x9E3779B1u;
            h ^= (uint)x * 0x85EBCA77u;
            h = ((h << 13) | (h >> 19)) * 0x27D4EB2Fu;
            h ^= (uint)y * 0xC2B2AE3Du;
            h = ((h << 17) | (h >> 15)) * 0x165667B1u;
            h ^= (uint)z * 0x9E3779B9u;
            h ^= h >> 15;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            return h;
        }
    }

    private static float Hash01(int x, int y, int z, int seed) => (Hash(x, y, z, seed) & 0xFFFFFF) / 16777216f;

    private static float ValueNoise(float x, float y, float z, int seed)
    {
        int ix = (int)MathF.Floor(x);
        int iy = (int)MathF.Floor(y);
        int iz = (int)MathF.Floor(z);
        float fx = x - ix;
        float fy = y - iy;
        float fz = z - iz;
        float ux = fx * fx * fx * (fx * ((fx * 6f) - 15f) + 10f);
        float uy = fy * fy * fy * (fy * ((fy * 6f) - 15f) + 10f);
        float uz = fz * fz * fz * (fz * ((fz * 6f) - 15f) + 10f);

        float c000 = Hash01(ix, iy, iz, seed);
        float c100 = Hash01(ix + 1, iy, iz, seed);
        float c010 = Hash01(ix, iy + 1, iz, seed);
        float c110 = Hash01(ix + 1, iy + 1, iz, seed);
        float c001 = Hash01(ix, iy, iz + 1, seed);
        float c101 = Hash01(ix + 1, iy, iz + 1, seed);
        float c011 = Hash01(ix, iy + 1, iz + 1, seed);
        float c111 = Hash01(ix + 1, iy + 1, iz + 1, seed);

        float x00 = c000 + ((c100 - c000) * ux);
        float x10 = c010 + ((c110 - c010) * ux);
        float x01 = c001 + ((c101 - c001) * ux);
        float x11 = c011 + ((c111 - c011) * ux);
        float y0 = x00 + ((x10 - x00) * uy);
        float y1 = x01 + ((x11 - x01) * uy);
        return y0 + ((y1 - y0) * uz);
    }

    private static float Fbm(float x, float y, float z, int octaves, float gain, int seed)
    {
        float sum = 0f;
        float amplitude = 0.5f;
        float total = 0f;
        float frequency = 1f;
        for (int i = 0; i < octaves; i++)
        {
            sum += amplitude * ValueNoise(x * frequency, y * frequency, z * frequency, seed + (i * 131));
            total += amplitude;
            amplitude *= gain;
            frequency *= 2.03f;
        }

        return sum / MathF.Max(total, 1e-6f);
    }
}
