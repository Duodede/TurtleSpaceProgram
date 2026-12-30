using System;
using System.Globalization;
using System.IO;
using TSP.Core.Numerics;

namespace TSP.Core.Terrain;

/// <summary>
///     The texture set a planet body samples on its sphere: an equirectangular albedo map (sRGB), a tangent-space
///     normal map and a glTF-packed metallic-roughness map (R ambient occlusion, G roughness, B metallic).
/// </summary>
public sealed class TerrainTextureSet
{
    public TerrainTextureSet(PngImage albedo, PngImage normal, PngImage surface)
    {
        ArgumentNullException.ThrowIfNull(albedo);
        ArgumentNullException.ThrowIfNull(normal);
        ArgumentNullException.ThrowIfNull(surface);

        if (albedo.Width != normal.Width || albedo.Height != normal.Height ||
            albedo.Width != surface.Width || albedo.Height != surface.Height)
        {
            throw new ArgumentException("Texture set maps must share the same dimensions.");
        }

        Albedo = albedo;
        Normal = normal;
        Surface = surface;
    }

    /// <summary>Equirectangular sRGB albedo: u wraps in longitude, v runs north (0) to south (1).</summary>
    public PngImage Albedo { get; }

    /// <summary>Equirectangular tangent-space normal map (+X east, +Y south along +v, +Z out).</summary>
    public PngImage Normal { get; }

    /// <summary>glTF packing: R occlusion, G roughness, B metallic.</summary>
    public PngImage Surface { get; }
}

/// <summary>
///     Builds and caches the planet sphere's texture set from the already generated terrain height and colour maps.
///     <para>
///         The maps are authoring-free and deterministic: every channel is sampled from the spherical terrain
///         functions and stored on disk only so the next start does not pay for the rebuild. The UV layout is the
///         same equirectangular convention as <see cref="TerrainSurface" />, so the wrap seam and the poles match
///         the height field the terrain patches sample.
///     </para>
/// </summary>
public static class TerrainTextureAssets
{
    public const string AlbedoFileName = "planet-albedo.png";
    public const string NormalFileName = "planet-normal.png";
    public const string SurfaceFileName = "planet-surface.png";
    public const string MetaFileName = "planet.meta";

    /// <summary>
    ///     Bump when the channel derivation changes so old cached maps are rebuilt.
    ///     v24: ocean water is gone from the terrain maps — underwater texels are grey rock seabed with
    ///     slope-derived normals; the surface map's B (metallic) channel carries the ocean mask.
    ///     v25: the ocean mask moves from B (metallic) to R (occlusion, unused by PBR) and metallic is always
    ///     0 — bilinear sampling along the coast leaked metallic onto land; the grey seabed tint no longer
    ///     blends onto land texels, so beaches stay sand instead of reading as dark grey rock.
    /// </summary>
    public const int GeneratorVersion = 25;

    /// <summary>Normal relief exaggeration applied to the height-derived slope.</summary>
    public const double NormalStrength = 7.5;

    /// <summary>
    ///     Largest generated map edge. Tulth uses the full 8192×4096 budget (2:1 oversampling of the 4096-wide
    ///     height field), bringing the equator texel down to ~2.2 km. The CPU rows are independent and generated
    ///     in parallel; the output stays deterministic.
    /// </summary>
    public const int MaxWidth = 8192;

    /// <summary>
    ///     Low-quality cache width: 4096×2048 is still 2× oversampling for a 1080p window, but costs a quarter
    ///     of the PNG decode, CPU mip chain and VRAM of the full 8K set. Cached in separate <c>-4096</c> files so
    ///     switching quality never regenerates the other set.
    /// </summary>
    public const int LowMaxWidth = 4096;

    private static string Suffix(int maxWidth) => maxWidth >= MaxWidth ? string.Empty : $"-{maxWidth}";

    private static string Describe(TerrainSettings settings, TerrainSurface surface, int width, int height) =>
        string.Create(CultureInfo.InvariantCulture,
            $"version={GeneratorVersion}\n" +
            $"style={settings.Style}\n" +
            $"seed={settings.Seed}\n" +
            $"radius={settings.Radius:R}\n" +
            $"sea={settings.SeaLevel:R}\n" +
            $"max={settings.MaxElevation:R}\n" +
            $"depth={settings.SeaDepth:R}\n" +
            $"height={surface.HeightMap.Width}x{surface.HeightMap.Height}\n" +
            $"color={(surface.ColorMap is { } map ? $"{map.Width}x{map.Height}" : "none")}\n" +
            $"size={width}x{height}\n");

    public static TerrainTextureSet LoadOrCreate(
        string directory,
        TerrainSettings settings,
        TerrainSurface surface,
        out bool created) =>
        LoadOrCreate(directory, settings, surface, MaxWidth, out created);

    public static TerrainTextureSet LoadOrCreate(
        string directory,
        TerrainSettings settings,
        TerrainSurface surface,
        int maxWidth,
        out bool created)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(surface);

        int width = MapWidth(surface, maxWidth);
        int height = Math.Max(4, width / 2);

        string suffix = Suffix(maxWidth);
        string albedoPath = Path.Combine(directory, $"planet-albedo{suffix}.png");
        string normalPath = Path.Combine(directory, $"planet-normal{suffix}.png");
        string surfacePath = Path.Combine(directory, $"planet-surface{suffix}.png");
        string metaPath = Path.Combine(directory, $"planet{suffix}.meta");
        string expected = Describe(settings, surface, width, height);

        if (File.Exists(albedoPath) && File.Exists(normalPath) && File.Exists(surfacePath) &&
            File.Exists(metaPath) && File.ReadAllText(metaPath) == expected)
        {
            created = false;
            return new TerrainTextureSet(
                PngImage.Load(albedoPath),
                PngImage.Load(normalPath),
                PngImage.Load(surfacePath));
        }

        TerrainTextureSet set = Create(settings, surface, width, height);

        Directory.CreateDirectory(directory);
        set.Albedo.Save(albedoPath);
        set.Normal.Save(normalPath);
        set.Surface.Save(surfacePath);
        File.WriteAllText(metaPath, expected);

        created = true;
        return set;
    }

    /// <summary>Builds the texture set in memory without touching the disk.</summary>
    public static TerrainTextureSet Create(TerrainSettings settings, TerrainSurface surface) =>
        Create(settings, surface, MaxWidth);

    /// <summary>Builds the texture set at a capped map width without touching the disk.</summary>
    public static TerrainTextureSet Create(TerrainSettings settings, TerrainSurface surface, int maxWidth)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(surface);

        int width = MapWidth(surface, maxWidth);
        int height = Math.Max(4, width / 2);
        return Create(settings, surface, width, height);
    }

    private static int MapWidth(TerrainSurface surface, int maxWidth) =>
        Math.Min(maxWidth, Math.Max(8, surface.HeightMap.Width * 2));

    private static TerrainTextureSet Create(TerrainSettings settings, TerrainSurface surface, int width, int height)
    {
        int count = width * height;
        var rawGrid = new float[count];

        Parallel.For(0, height, y =>
        {
            float v = (y + 0.5f) / height;
            for (int x = 0; x < width; x++)
            {
                float u = (x + 0.5f) / width;

                // The planet sphere mesh's u runs longitude from +X (u = 0) eastward, while TerrainSurface's
                // colour/height maps put +X at u = 0.5. Sampling the terrain half a turn over keeps the two
                // conventions in step without a seam at the mesh's duplicated longitude.
                float uTerrain = u + 0.5f;
                if (uTerrain >= 1.0f) uTerrain -= 1.0f;

                float raw = surface.HeightMap.SampleGray(uTerrain, v);
                int index = y * width + x;
                rawGrid[index] = raw;
            }
        });

        var albedoPixels = new byte[count * 4];
        var normalPixels = new byte[count * 4];
        var surfacePixels = new byte[count * 4];

        double seaLevel = surface.SeaLevel;
        bool hasSea = surface.HasSea;
        float[] coastalCoverage = BuildCoastalCoverage(rawGrid, width, height, hasSea, seaLevel);
        double radius = Math.Max(surface.MeanRadius, 1.0);
        double pixelHeight = Math.PI * radius / height;
        int seed = settings.Seed;

        Parallel.For(0, height, y =>
        {
            float v = (y + 0.5f) / height;
            double signedLatDeg = (0.5 - v) * 180.0;
            double absLatDeg = Math.Abs(signedLatDeg);
            double cosLat = Math.Max(Math.Cos(signedLatDeg * Math.PI / 180.0), 0.05);
            double pixelWidth = 2.0 * Math.PI * radius * cosLat / width;

            for (int x = 0; x < width; x++)
            {
                float u = (x + 0.5f) / width;
                float uTerrain = u + 0.5f;
                if (uTerrain >= 1.0f) uTerrain -= 1.0f;
                int index = y * width + x;

                float raw = rawGrid[index];
                float elevationMetres = (float)surface.ElevationFromHeight(raw);
                bool water = hasSea && raw < seaLevel;

                // A texel on the coast is a partial-coverage blend instead of a binary land/water choice.
                // coastalCoverage is the land mask blurred over a few texels; sharpening it back around 0.5
                // keeps a narrow anti-aliased edge but rounds away the 8-bit height field's stair-step contour.
                float landFraction = hasSea ? ShorelineLandFraction(coastalCoverage[index]) : 1.0f;
                float rawLeft = raw;
                float rawRight = raw;
                float rawUp = raw;
                float rawDown = raw;
                if (hasSea)
                {
                    rawLeft = rawGrid[y * width + WrapX(x - 1, width)];
                    rawRight = rawGrid[y * width + WrapX(x + 1, width)];
                    rawUp = rawGrid[ClampY(y - 1, height) * width + x];
                    rawDown = rawGrid[ClampY(y + 1, height) * width + x];
                }

                // Terrain slope is shared by the land palette and the height-derived normal map.
                float hL = (float)surface.ElevationFromHeight(rawGrid[y * width + WrapX(x - 1, width)]);
                float hR = (float)surface.ElevationFromHeight(rawGrid[y * width + WrapX(x + 1, width)]);
                float hUp = (float)surface.ElevationFromHeight(rawGrid[ClampY(y - 1, height) * width + x]);
                float hDown = (float)surface.ElevationFromHeight(rawGrid[ClampY(y + 1, height) * width + x]);
                float dhdx = (hR - hL) / (float)(2.0 * pixelWidth);
                float dhdy = (hDown - hUp) / (float)(2.0 * pixelHeight);
                float slope = MathF.Sqrt((dhdx * dhdx) + (dhdy * dhdy));

                // ── Albedo ───────────────────────────────────────────────────────────────────────────
                float r;
                float g;
                float b;

                // The colour map stores water blue on the underwater side of the shoreline. A water-side
                // texel that still carries part of the land colour must read the land palette from the
                // upslope neighbour, otherwise the blue suffix of the blend hides the anti-aliasing and the
                // coast stays a one-texel staircase.
                float colorU = uTerrain;
                float colorV = v;
                if (hasSea && water && landFraction > 0.0f)
                {
                    float uphillU = rawRight - rawLeft;
                    float uphillV = rawDown - rawUp;
                    float uphill = MathF.Sqrt((uphillU * uphillU) + (uphillV * uphillV));
                    if (uphill > 1.0e-8f)
                    {
                        colorU += (uphillU / uphill) / width;
                        colorV = Math.Clamp(colorV + ((uphillV / uphill) / height), 0.0f, 1.0f);
                        if (colorU >= 1.0f) colorU -= 1.0f;
                        if (colorU < 0.0f) colorU += 1.0f;
                    }
                }

                if (surface.ColorMap is { } colorMap)
                {
                    colorMap.SampleBilinear(colorU, colorV, out r, out g, out b);
                }
                else
                {
                    Float3 fallback = surface.ColorAt(TerrainSurface.FromUv(colorU, colorV));
                    r = fallback.X;
                    g = fallback.Y;
                    b = fallback.Z;
                }

                // Cheap periodic mottling breaks the flat biome bands into believable large and small scale
                // variation. Frequencies are integers in u so the longitude seam wraps exactly.
                float mottleLarge = PeriodicFbm(u, v, 12, 6, seed + 71, 3);
                float mottleMid = PeriodicFbm(u, v, 48, 24, seed + 83, 2);
                float grain = PeriodicFbm(u, v, 160, 80, seed + 97, 2);

                (float R, float G, float B) landColor = LandAlbedo(
                    r, g, b, elevationMetres, (float)absLatDeg, mottleLarge, mottleMid, grain, slope);
                (float R, float G, float B) seabedColor = SeabedAlbedo(
                    raw, seaLevel, mottleLarge, mottleMid, grain, u, v, seed);

                // Blend toward the grey seabed on the WATER side only: a land texel keeps its full land
                // colour (beach sand at the shore). Blending grey into land texels too made every beach read
                // as dark grey rock up to a few km inland (the blue blur σ ≈ 2 texels spreads ~4 km), which
                // looked like broken lighting on sunlit coasts. The last land texel + first water texel
                // still hand over smoothly through the texture's own bilinear filtering.
                float seabedMix = raw >= seaLevel ? 1.0f : landFraction;
                r = seabedColor.R + ((landColor.R - seabedColor.R) * seabedMix);
                g = seabedColor.G + ((landColor.G - seabedColor.G) * seabedMix);
                b = seabedColor.B + ((landColor.B - seabedColor.B) * seabedMix);

                // Subtle limb-to-limb variation keeps large regions from reading as one flat colour.
                float globalTone = 1.0f + 0.05f * (mottleLarge - 0.5f);
                int o = index * 4;
                albedoPixels[o] = ToByte(r * globalTone);
                albedoPixels[o + 1] = ToByte(g * globalTone);
                albedoPixels[o + 2] = ToByte(b * globalTone);
                albedoPixels[o + 3] = 255;

                // ── Normal map, roughness and ocean mask ────────────────────────────────────────────
                // The seabed is real terrain: it gets the same slope-derived normal and rock roughness as
                // land. Water is no longer "flat and glossy" in the terrain maps — the ocean is drawn by
                // the renderer as a separate sea-level sphere.
                {
                    // Fade slope to flat near the poles where the texel footprint degenerates.
                    float poleFade = SmoothStep(84.0f, 90.0f, (float)absLatDeg);
                    float strength = (float)NormalStrength * (1.0f - poleFade);
                    float nx = -dhdx * strength;
                    float ny = -dhdy * strength;
                    float inv = 1.0f / MathF.Sqrt(nx * nx + ny * ny + 1.0f);
                    nx *= inv;
                    ny *= inv;
                    float nz = inv;

                    normalPixels[o] = ToByte(nx * 0.5f + 0.5f);
                    normalPixels[o + 1] = ToByte(ny * 0.5f + 0.5f);
                    normalPixels[o + 2] = ToByte(nz * 0.5f + 0.5f);
                    normalPixels[o + 3] = 255;

                    float rock = SmoothStep(0.18f, 0.85f, slope);
                    float snow = water
                        ? 0.0f
                        : SmoothStep(0.58f, 0.82f, (landColor.R + landColor.G + landColor.B) / 3.0f + 0.10f);
                    float rough = 0.86f - 0.14f * rock - 0.30f * snow + 0.04f * (grain - 0.5f);
                    // R (occlusion, unused by the PBR shader) carries the ocean mask the renderer's far-view
                    // water pass reads: 255 = open water, 0 = land / sea ice. It must NOT live in B (metallic):
                    // bilinear sampling along the coast would leak >0 metallic onto land and turn beaches into
                    // dark grey mirrors, and the PBR shader multiplies metallic by packed.b.
                    surfacePixels[o] = water ? (byte)255 : (byte)0;
                    surfacePixels[o + 1] = ToByte(Math.Clamp(rough, 0.35f, 0.98f));
                    surfacePixels[o + 2] = 0; // metallic: always 0 (terrain is dielectric; the sea is a separate pass)
                    surfacePixels[o + 3] = 255;
                }
            }
        });

        return new TerrainTextureSet(
            new PngImage(width, height, albedoPixels),
            new PngImage(width, height, normalPixels),
            new PngImage(width, height, surfacePixels));
    }

    /// <summary>
    ///     Builds the coastline coverage mask. The raw mask is 0/1 at texel centres; two separable 5-tap binomial
    ///     passes give it a smooth sub-texel contour, so a magnified shoreline is a curve rather than the 8-bit
    ///     height field's staircase. X wraps and Y clamps like the height map itself.
    /// </summary>
    private static float[] BuildCoastalCoverage(
        float[] rawGrid,
        int width,
        int height,
        bool hasSea,
        double seaLevel)
    {
        int count = width * height;
        var source = new float[count];
        if (!hasSea)
        {
            Array.Fill(source, 1.0f);
            return source;
        }

        for (int i = 0; i < count; i++)
            source[i] = rawGrid[i] >= seaLevel ? 1.0f : 0.0f;

        var target = new float[count];
        int[] taps = [1, 4, 6, 4, 1];
        const float TapSum = 16.0f;

        for (int pass = 0; pass < 8; pass++)
        {
            if ((pass & 1) == 0)
            {
                // Horizontal pass: X wraps around the longitude seam.
                Parallel.For(0, height, y =>
                {
                    int row = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        float sum = 0.0f;
                        for (int k = -2; k <= 2; k++)
                            sum += source[row + WrapX(x + k, width)] * taps[k + 2];
                        target[row + x] = sum / TapSum;
                    }
                });
            }
            else
            {
                // Vertical pass: Y clamps at the poles.
                Parallel.For(0, height, y =>
                {
                    int row = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        float sum = 0.0f;
                        for (int k = -2; k <= 2; k++)
                            sum += source[(ClampY(y + k, height) * width) + x] * taps[k + 2];
                        target[row + x] = sum / TapSum;
                    }
                });
            }

            (source, target) = (target, source);
        }

        return source;
    }

    /// <summary>
    ///     Sharpens a softly blurred land-coverage field around 0.5 into a narrow anti-aliased coastline blend:
    ///     the isoline stays smooth (sub-texel contour), while full water/land is reached within a fraction of
    ///     a texel so the coast does not turn into a wide foggy band.
    /// </summary>
    public static float ShorelineLandFraction(float smoothedLandCoverage)
    {
        float centered = Math.Clamp(smoothedLandCoverage, 0.0f, 1.0f) - 0.5f;
        return Math.Clamp(0.5f + (centered * 4.0f), 0.0f, 1.0f);
    }

    /// <summary>
    ///     Seabed albedo: neutral grey rock graded by depth — pale silt/gravel on shallow shelves, mid-grey rock at
    ///     shelf break, dark basalt in the deep basins. No blue or turquoise here: the ocean colour comes from the
    ///     renderer's separate sea-level water surface, and the terrain map only describes the sea floor itself.
    /// </summary>
    private static (float R, float G, float B) SeabedAlbedo(
        float raw,
        double seaLevel,
        float mottleLarge,
        float mottleMid,
        float grain,
        float u,
        float v,
        int seed)
    {
        double depth = Math.Clamp((seaLevel - raw) / Math.Max(seaLevel, 1e-6), 0.0, 1.0);
        float d = (float)depth;
        var shallow = (0.42f, 0.41f, 0.39f);
        var mid = (0.29f, 0.28f, 0.27f);
        var deep = (0.15f, 0.15f, 0.16f);

        float t1 = SmoothStep(0.03f, 0.45f, d);
        float t2 = SmoothStep(0.35f, 0.95f, d);
        float r = Lerp3(Lerp3(shallow.Item1, mid.Item1, t1), deep.Item1, t2);
        float g = Lerp3(Lerp3(shallow.Item2, mid.Item2, t1), deep.Item2, t2);
        float b = Lerp3(Lerp3(shallow.Item3, mid.Item3, t1), deep.Item3, t2);

        // Rock/silt mottling: a single neutral brightness tone keeps the seabed reading as grey stone.
        float tone = 1.0f
            + (0.16f * (mottleLarge - 0.5f))
            + (0.10f * (mottleMid - 0.5f))
            + (0.06f * (grain - 0.5f));
        r *= tone;
        g *= tone;
        b *= tone;

        float speckle = (MottleFine(u, v, seed + 131) - 0.5f) * 0.018f;
        return (r + speckle, g + speckle, b + speckle);
    }

    /// <summary>Land albedo: graded biome palette, exposed rock on steep ground, soil grain and snow/ice.</summary>
    private static (float R, float G, float B) LandAlbedo(
        float r,
        float g,
        float b,
        float elevationMetres,
        float absLatDeg,
        float mottleLarge,
        float mottleMid,
        float grain,
        float slope)
    {
        // Gently grade the generated biome palette toward natural olive/earth tones so the
        // sRGB-decoded albedo under the sun does not read as neon green.
        float lum = (0.30f * r) + (0.59f * g) + (0.11f * b);
        const float Desaturate = 0.06f;
        r = (r + ((lum - r) * Desaturate)) * 1.04f;
        g = (g + ((lum - g) * Desaturate)) * 0.98f;
        b = (b + ((lum - b) * Desaturate)) * 0.94f;

        // Slope exposes rock; steep faces lose soil and vegetation colour.
        float rockMix = SmoothStep(0.18f, 0.85f, slope) * 0.55f;
        var rock = (0.40f, 0.36f, 0.31f);
        r = r + ((rock.Item1 - r) * rockMix);
        g = g + ((rock.Item2 - g) * rockMix);
        b = b + ((rock.Item3 - b) * rockMix);

        // Lush/warm climate mottling and fine soil grain.
        float warm = mottleLarge - 0.5f;
        float cool = mottleMid - 0.5f;
        r *= 1.0f + (0.18f * warm) + (0.10f * cool);
        g *= 1.0f + (0.10f * warm) + (0.12f * cool);
        b *= 1.0f - (0.05f * warm) + (0.06f * cool);
        float soil = (grain - 0.5f) * 0.07f;
        r += soil;
        g += soil;
        b += soil;

        // Snow/ice masks derived from the same elevation the geometry uses, with a noisy edge.
        double snowLine = 9000.0 - (4000.0 * SmoothStep(35.0, 75.0, absLatDeg));
        float snowNoise = (mottleMid - 0.5f) * 900.0f;
        float snow = SmoothStep((float)(snowLine - 320.0), (float)(snowLine + 320.0),
            elevationMetres + snowNoise);
        float polar = SmoothStep(0.91f, 0.975f,
            (absLatDeg / 90.0f) + ((mottleLarge - 0.5f) * 0.06f));
        float ice = Math.Clamp(Math.Max(snow, polar * 0.96f), 0.0f, 1.0f);
        var iceColor = (0.88f, 0.92f, 0.96f);
        r = r + ((iceColor.Item1 - r) * ice);
        g = g + ((iceColor.Item2 - g) * ice);
        b = b + ((iceColor.Item3 - b) * ice);

        return (r, g, b);
    }

    private static float MottleFine(float u, float v, int seed) =>
        PeriodicFbm(u, v, 220, 110, seed, 1);

    private static float PeriodicFbm(float u, float v, int periodX, int periodY, int seed, int octaves)
    {
        float sum = 0.0f;
        float amplitude = 1.0f;
        float norm = 0.0f;
        int px = periodX;
        int py = periodY;

        for (int i = 0; i < octaves; i++)
        {
            sum += PeriodicValue(u, v, px, py, seed + i * 131) * amplitude;
            norm += amplitude;
            amplitude *= 0.5f;
            px *= 2;
            py *= 2;
        }

        return norm > 0.0f ? sum / norm : 0.5f;
    }

    private static float PeriodicValue(float u, float v, int periodX, int periodY, int seed)
    {
        float fx = u * periodX;
        float fy = v * periodY;

        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        float tx = fx - x0;
        float ty = fy - y0;

        tx = tx * tx * (3.0f - 2.0f * tx);
        ty = ty * ty * (3.0f - 2.0f * ty);

        int xa = WrapX(x0, periodX);
        int xb = WrapX(x0 + 1, periodX);
        int ya = WrapX(y0, periodY);
        int yb = WrapX(y0 + 1, periodY);

        float n00 = Hash01(xa, ya, seed);
        float n10 = Hash01(xb, ya, seed);
        float n01 = Hash01(xa, yb, seed);
        float n11 = Hash01(xb, yb, seed);

        float a = n00 + (n10 - n00) * tx;
        float b = n01 + (n11 - n01) * tx;
        return a + (b - a) * ty;
    }

    private static float Hash01(int x, int y, int seed)
    {
        unchecked
        {
            uint h = (uint)seed * 0x9E3779B1u;
            h ^= (uint)x * 0x85EBCA6Bu;
            h ^= (uint)y * 0xC2B2AE35u;
            h ^= h >> 15;
            h *= 0x2C1B3C6Du;
            h ^= h >> 12;
            h *= 0x297A2D39u;
            h ^= h >> 15;
            return (h & 0x00FFFFFFu) / 16777216.0f;
        }
    }

    private static int WrapX(int x, int width)
    {
        int wrapped = x % width;
        return wrapped < 0 ? wrapped + width : wrapped;
    }

    private static int ClampY(int y, int height) => y < 0 ? 0 : (y >= height ? height - 1 : y);

    private static float Lerp3(float a, float b, float t) => a + ((b - a) * t);

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        if (edge1 <= edge0)
            return x >= edge1 ? 1.0f : 0.0f;

        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0f, 1.0f);
        return t * t * (3.0f - 2.0f * t);
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        if (edge1 <= edge0)
            return x >= edge1 ? 1.0 : 0.0;

        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    private static byte ToByte(float value) => (byte)Math.Clamp((int)MathF.Round(value * 255.0f), 0, 255);
}
