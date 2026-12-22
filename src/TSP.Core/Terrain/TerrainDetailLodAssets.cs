using System;
using System.Threading.Tasks;

namespace TSP.Core.Terrain;

/// <summary>
///     One level of the terrain detail texture hierarchy. <see cref="TileScale" /> says how many level-0 detail
///     tiles fit on one side of this level's tile (1 = the 1024² near maps, 16 = the ~310 m large-area level,
///     64 = the ~1.24 km far level). Larger levels are continuous procedural large-area PBR maps matched to the
///     biome's measured colour/roughness/normal statistics, not mosaics of pasted small photographs.
/// </summary>
public sealed class TerrainDetailLevel
{
    public TerrainDetailLevel(int tileScale, int textureSize, PngImage[] albedo, PngImage[] normalRoughness)
    {
        ArgumentNullException.ThrowIfNull(albedo);
        ArgumentNullException.ThrowIfNull(normalRoughness);

        if (tileScale <= 0) throw new ArgumentOutOfRangeException(nameof(tileScale));
        if (textureSize <= 0) throw new ArgumentOutOfRangeException(nameof(textureSize));
        if (albedo.Length != TerrainDetailPbrAssets.LayerCount ||
            normalRoughness.Length != TerrainDetailPbrAssets.LayerCount)
            throw new ArgumentException("A detail level needs one albedo and one normal/roughness map per layer.");

        for (int layer = 0; layer < TerrainDetailPbrAssets.LayerCount; layer++)
        {
            if (albedo[layer] is null || normalRoughness[layer] is null)
                throw new ArgumentException("A detail level contains a null map.");
            if (albedo[layer].Width != textureSize || albedo[layer].Height != textureSize ||
                normalRoughness[layer].Width != textureSize || normalRoughness[layer].Height != textureSize)
                throw new ArgumentException($"Detail level maps must be {textureSize}×{textureSize}.");
        }

        TileScale = tileScale;
        TextureSize = textureSize;
        Albedo = albedo;
        NormalRoughness = normalRoughness;
    }

    /// <summary>Number of level-0 tiles covered by one side of this level's repeating tile.</summary>
    public int TileScale { get; }

    /// <summary>Edge length of every map in this level, pixels.</summary>
    public int TextureSize { get; }

    /// <summary>sRGB-encoded albedo maps, <see cref="TerrainDetailPbrAssets.LayerCount" /> layers.</summary>
    public PngImage[] Albedo { get; }

    /// <summary>OpenGL-convention tangent normals (RGB) with roughness in alpha.</summary>
    public PngImage[] NormalRoughness { get; }
}

/// <summary>
///     The multi-level terrain detail pyramid: level 0 is the authored 1024² near detail set; levels 1 and 2 are
///     single continuous, procedural large-area PBR maps matched to each biome's measured statistics. A distant
///     pixel samples one coherent large-area texture per level instead of many repeated/overlaid small tiles.
/// </summary>
public sealed class TerrainDetailLodSet
{
    public TerrainDetailLodSet(TerrainDetailLevel[] levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        if (levels.Length != TerrainDetailLodAssets.LevelCount)
            throw new ArgumentException($"A detail set needs {TerrainDetailLodAssets.LevelCount} levels.");

        Levels = levels;
    }

    public TerrainDetailLevel[] Levels { get; }
}

/// <summary>
///     Builds the larger-area levels of the terrain detail pyramid from the four CC0 detail materials.
///     <para>
///         Level 0: period = one detail tile (~19.4 m on Tulth), 1024², authored source (real photo PBR, anti-tiled).
///         Level 1: period = 16×16 near tiles (~310 m), 512², single continuous procedural large-area map.
///         Level 2: period = 64×64 near tiles (~1.24 km), 512², single continuous procedural large-area map.
///     </para>
///     <para>
///         The larger levels are band-limited periodic gradient-noise fBm fields (integer octaves 2/4/8/16/32,
///         domain-warped by a lower-frequency periodic field) whose output is matched to each source biome's
///         measured mean/std linear albedo, normal xy RMS and roughness distribution. They are tileable,
///         deterministic and continuous: no pasted cells, rotations or blended small crops.
///     </para>
/// </summary>
public static class TerrainDetailLodAssets
{
    public const int LevelCount = 3;

    /// <summary>Level 1 tile covers 16×16 level-0 tiles (~310 m period on Tulth).</summary>
    public const int LargeTileScale = 16;

    /// <summary>Level 2 tile covers 64×64 level-0 tiles (~1.24 km period on Tulth).</summary>
    public const int FarTileScale = 64;

    public const int LargeTextureSize = 512;
    public const int FarTextureSize = 512;

    /// <summary>Low-quality size of the two procedural levels: 256² keeps the same periodic fields at 1/4 the build cost.</summary>
    public const int LowTextureSize = 256;

    private const int Octaves = 5;
    private const float AlbedoLargeContrast = 0.55f;
    private const float AlbedoFarContrast = 0.42f;
    private const float NormalLargeContrast = 0.32f;
    private const float NormalFarContrast = 0.22f;
    private const float RoughnessContrast = 0.4f;
    private const float WarpStrength = 0.12f;
    private const float WarpFrequency = 3.0f;

    private static readonly float[] SrgbToLinearTable = CreateSrgbToLinearTable();
    private static readonly Gradient2[] Gradients = CreateGradients();

    public static TerrainDetailLodSet Build(TerrainDetailPbrSet source) =>
        Build(source, LargeTextureSize, FarTextureSize);

    /// <summary>
    ///     Builds the pyramid with explicit large-area level sizes. Low quality passes <see cref="LowTextureSize" />:
    ///     the two procedural levels are only sampled at distance, so 256² is visually equivalent and 4× cheaper.
    /// </summary>
    public static TerrainDetailLodSet Build(TerrainDetailPbrSet source, int largeTextureSize, int farTextureSize)
    {
        ArgumentNullException.ThrowIfNull(source);

        for (int layer = 0; layer < TerrainDetailPbrAssets.LayerCount; layer++)
        {
            PngImage albedo = source.Albedo[layer];
            PngImage normal = source.NormalRoughness[layer];

            if (albedo.Width != TerrainDetailPbrAssets.TextureSize ||
                albedo.Height != TerrainDetailPbrAssets.TextureSize ||
                normal.Width != TerrainDetailPbrAssets.TextureSize ||
                normal.Height != TerrainDetailPbrAssets.TextureSize)
            {
                throw new InvalidOperationException(
                    $"Detail source layer {layer} must be {TerrainDetailPbrAssets.TextureSize}×" +
                    $"{TerrainDetailPbrAssets.TextureSize}; got {albedo.Width}×{albedo.Height} albedo, " +
                    $"{normal.Width}×{normal.Height} normal.");
            }
        }

        var levels = new TerrainDetailLevel[LevelCount];
        levels[0] = new TerrainDetailLevel(
            1,
            TerrainDetailPbrAssets.TextureSize,
            source.Albedo,
            source.NormalRoughness);

        levels[1] = BuildLargeLevel(
            source,
            LargeTileScale,
            largeTextureSize,
            seedLevel: 1,
            AlbedoLargeContrast,
            NormalLargeContrast);
        levels[2] = BuildLargeLevel(
            source,
            FarTileScale,
            farTextureSize,
            seedLevel: 2,
            AlbedoFarContrast,
            NormalFarContrast);
        return new TerrainDetailLodSet(levels);
    }

    private static TerrainDetailLevel BuildLargeLevel(
        TerrainDetailPbrSet source,
        int tileScale,
        int textureSize,
        int seedLevel,
        float albedoContrast,
        float normalContrast)
    {
        var albedo = new PngImage[TerrainDetailPbrAssets.LayerCount];
        var normal = new PngImage[TerrainDetailPbrAssets.LayerCount];

        for (int layer = 0; layer < TerrainDetailPbrAssets.LayerCount; layer++)
        {
            Stats stats = MeasureStats(source.Albedo[layer], source.NormalRoughness[layer]);
            BuildLayer(
                stats,
                textureSize,
                layer,
                seedLevel,
                albedoContrast,
                normalContrast,
                out albedo[layer],
                out normal[layer]);
        }

        return new TerrainDetailLevel(tileScale, textureSize, albedo, normal);
    }

    private static void BuildLayer(
        Stats stats,
        int size,
        int layer,
        int seedLevel,
        float albedoContrast,
        float normalContrast,
        out PngImage outputAlbedo,
        out PngImage outputNormal)
    {
        uint seed = ((uint)(layer + 1) * 0x9E3779B1u) ^ ((uint)(seedLevel + 3) * 0x85EBCA77u);

        // Two independent periodic fields: height drives normal relief and the main albedo value pattern,
        // hue drives subtle chroma shifts and roughness variation.
        var height = new float[size * size];
        var hue = new float[size * size];
        Parallel.For(0, size, y =>
        {
            float v = (y + 0.5f) / size;
            for (int x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size;
                float warpU = PeriodicNoise(u, v, 3, seed ^ 0xA511E9B3u) * WarpStrength;
                float warpV = PeriodicNoise(u, v, 3, seed ^ 0x63D83595u) * WarpStrength;
                height[(y * size) + x] = Fbm(u + warpU, v + warpV, seed);
                hue[(y * size) + x] = Fbm(u - warpV, v + warpU, seed ^ 0x7FEB352Du);
            }
        });

        NormalizeZeroMeanUnitVariance(height);
        NormalizeZeroMeanUnitVariance(hue);

        // Roughness kept simple: source mean with a gentle hue-field variation.
        var roughness = new float[size * size];
        for (int i = 0; i < roughness.Length; i++)
        {
            float rough = stats.RoughnessMean + (hue[i] * stats.RoughnessStd * RoughnessContrast);
            roughness[i] = Math.Clamp(rough, 0.04f, 1.0f);
        }

        // Normals from the periodic height gradient; scale to the measured source xy RMS.
        var gx = new float[size * size];
        var gy = new float[size * size];
        Parallel.For(0, size, y =>
        {
            int up = ((y + size - 1) % size) * size;
            int center = y * size;
            int down = ((y + 1) % size) * size;
            for (int x = 0; x < size; x++)
            {
                int left = (x + size - 1) % size;
                int right = (x + 1) % size;
                gx[center + x] = (height[center + right] - height[center + left]) * 0.5f;
                gy[center + x] = (height[down + x] - height[up + x]) * 0.5f;
            }
        });

        // Summed sequentially: parallel float/double accumulator writes would be a race and break determinism.
        double gradSquare = 0.0;
        for (int i = 0; i < gx.Length; i++)
            gradSquare += (gx[i] * gx[i]) + (gy[i] * gy[i]);

        float targetXyRms = stats.NormalXyRms * normalContrast;
        // gradSquare sums gx²+gy² over all pixels: this is already the RMS of sqrt(nx²+ny²), not per component.
        float rawXyRms = MathF.Sqrt((float)(gradSquare / gx.Length));
        float slope = targetXyRms / MathF.Max(rawXyRms, 1.0e-6f);

        var normalBytes = new byte[size * size * 4];
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                int index = (y * size) + x;
                float nx = -gx[index] * slope;
                float ny = -gy[index] * slope;
                float nz = 1.0f;
                NormalizeVector(ref nx, ref ny, ref nz);
                int pixel = index * 4;
                normalBytes[pixel] = EncodeUnit(nx);
                normalBytes[pixel + 1] = EncodeUnit(ny);
                normalBytes[pixel + 2] = EncodeUnit(nz);
                normalBytes[pixel + 3] = (byte)Math.Clamp((int)((roughness[index] * 255.0f) + 0.5f), 0, 255);
            }
        });

        // Albedo: source linear mean + correlated height/hue deviations scaled by the measured per-channel std.
        var linearAlbedo = new float[size * size * 3];
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                int index = (y * size) + x;
                float value = height[index];
                float chroma = hue[index];
                float r = stats.MeanR + (((value * 0.82f) + (chroma * 0.30f)) * stats.StdR * albedoContrast);
                float g = stats.MeanG + (((value * 0.86f) - (chroma * 0.08f)) * stats.StdG * albedoContrast);
                float b = stats.MeanB + (((value * 0.78f) + (chroma * 0.22f)) * stats.StdB * albedoContrast);
                int dst = index * 3;
                linearAlbedo[dst] = Math.Clamp(r, 0.0f, 1.0f);
                linearAlbedo[dst + 1] = Math.Clamp(g, 0.0f, 1.0f);
                linearAlbedo[dst + 2] = Math.Clamp(b, 0.0f, 1.0f);
            }
        });

        // Re-centre the final linear mean onto the source layer mean (clamping can shift it slightly).
        double sumR = 0.0, sumG = 0.0, sumB = 0.0;
        for (int i = 0; i < linearAlbedo.Length; i += 3)
        {
            sumR += linearAlbedo[i];
            sumG += linearAlbedo[i + 1];
            sumB += linearAlbedo[i + 2];
        }

        int pixels = size * size;
        float offsetR = stats.MeanR - (float)(sumR / pixels);
        float offsetG = stats.MeanG - (float)(sumG / pixels);
        float offsetB = stats.MeanB - (float)(sumB / pixels);

        var albedoBytes = new byte[pixels * 4];
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                int linearIndex = ((y * size) + x) * 3;
                int pixel = ((y * size) + x) * 4;
                albedoBytes[pixel] = LinearToSrgbByte(Math.Clamp(linearAlbedo[linearIndex] + offsetR, 0.0f, 1.0f));
                albedoBytes[pixel + 1] = LinearToSrgbByte(Math.Clamp(linearAlbedo[linearIndex + 1] + offsetG, 0.0f, 1.0f));
                albedoBytes[pixel + 2] = LinearToSrgbByte(Math.Clamp(linearAlbedo[linearIndex + 2] + offsetB, 0.0f, 1.0f));
                albedoBytes[pixel + 3] = 255;
            }
        });

        outputAlbedo = new PngImage(size, size, albedoBytes);
        outputNormal = new PngImage(size, size, normalBytes);
    }

    private readonly struct Stats
    {
        public Stats(
            float meanR, float meanG, float meanB,
            float stdR, float stdG, float stdB,
            float normalXyRms,
            float roughnessMean, float roughnessStd)
        {
            MeanR = meanR;
            MeanG = meanG;
            MeanB = meanB;
            StdR = stdR;
            StdG = stdG;
            StdB = stdB;
            NormalXyRms = normalXyRms;
            RoughnessMean = roughnessMean;
            RoughnessStd = roughnessStd;
        }

        public float MeanR { get; }
        public float MeanG { get; }
        public float MeanB { get; }
        public float StdR { get; }
        public float StdG { get; }
        public float StdB { get; }
        public float NormalXyRms { get; }
        public float RoughnessMean { get; }
        public float RoughnessStd { get; }
    }

    private static Stats MeasureStats(PngImage albedo, PngImage normal)
    {
        double sumR = 0.0, sumG = 0.0, sumB = 0.0;
        double sumR2 = 0.0, sumG2 = 0.0, sumB2 = 0.0;
        double normalXy2 = 0.0;
        double rough = 0.0, rough2 = 0.0;
        int count = albedo.Width * albedo.Height;
        byte[] a = albedo.Rgba;
        byte[] n = normal.Rgba;

        for (int i = 0; i < count * 4; i += 4)
        {
            double r = SrgbToLinearTable[a[i]];
            double g = SrgbToLinearTable[a[i + 1]];
            double b = SrgbToLinearTable[a[i + 2]];
            sumR += r; sumG += g; sumB += b;
            sumR2 += r * r; sumG2 += g * g; sumB2 += b * b;

            float nx = (n[i] * (2.0f / 255.0f)) - 1.0f;
            float ny = (n[i + 1] * (2.0f / 255.0f)) - 1.0f;
            float nz = (n[i + 2] * (2.0f / 255.0f)) - 1.0f;
            float lengthSquared = (nx * nx) + (ny * ny) + (nz * nz);
            if (lengthSquared > 1.0e-8f)
            {
                normalXy2 += ((nx * nx) + (ny * ny)) / lengthSquared;
            }

            double alpha = n[i + 3] / 255.0;
            rough += alpha;
            rough2 += alpha * alpha;
        }

        double meanR = sumR / count, meanG = sumG / count, meanB = sumB / count;
        double varR = Math.Max(0.0, (sumR2 / count) - (meanR * meanR));
        double varG = Math.Max(0.0, (sumG2 / count) - (meanG * meanG));
        double varB = Math.Max(0.0, (sumB2 / count) - (meanB * meanB));
        double roughMean = rough / count;
        double roughVar = Math.Max(0.0, (rough2 / count) - (roughMean * roughMean));

        return new Stats(
            (float)meanR, (float)meanG, (float)meanB,
            (float)Math.Sqrt(varR), (float)Math.Sqrt(varG), (float)Math.Sqrt(varB),
            (float)Math.Sqrt(normalXy2 / count),
            (float)roughMean, (float)Math.Sqrt(roughVar));
    }

    private static void NormalizeZeroMeanUnitVariance(float[] field)
    {
        double sum = 0.0, sumSq = 0.0;
        for (int i = 0; i < field.Length; i++)
        {
            double v = field[i];
            sum += v;
            sumSq += v * v;
        }

        double count = field.Length;
        double mean = sum / count;
        double variance = Math.Max(1.0e-12, (sumSq / count) - (mean * mean));
        double inverse = 1.0 / Math.Sqrt(variance);
        for (int i = 0; i < field.Length; i++)
            field[i] = (float)((field[i] - mean) * inverse);
    }

    private static float Fbm(float u, float v, uint seed)
    {
        float sum = 0.0f;
        float amplitude = 1.0f;
        float norm = 0.0f;
        int period = 4;
        for (int octave = 0; octave < Octaves; octave++)
        {
            uint octaveSeed = unchecked(seed + ((uint)octave * 0x9E3779B9u));
            sum += amplitude * PeriodicGradientNoise(u, v, period, octaveSeed);
            norm += amplitude;
            amplitude *= 0.5f;
            period *= 2;
        }

        return sum / norm;
    }

    private static float PeriodicNoise(float u, float v, int period, uint seed)
    {
        // Only used for the low-frequency domain warp; one periodic value-noise octave.
        float x = u * period;
        float y = v * period;
        int xi = (int)MathF.Floor(x);
        int yi = (int)MathF.Floor(y);
        float fx = x - xi;
        float fy = y - yi;
        float ux = fx * fx * fx * (fx * ((fx * 6.0f) - 15.0f) + 10.0f);
        float uy = fy * fy * fy * (fy * ((fy * 6.0f) - 15.0f) + 10.0f);
        int x0 = WrapIndex(xi, period);
        int x1 = WrapIndex(xi + 1, period);
        int y0 = WrapIndex(yi, period);
        int y1 = WrapIndex(yi + 1, period);
        float v00 = HashToSigned(x0, y0, seed);
        float v10 = HashToSigned(x1, y0, seed);
        float v01 = HashToSigned(x0, y1, seed);
        float v11 = HashToSigned(x1, y1, seed);
        float top = v00 + ((v10 - v00) * ux);
        float bottom = v01 + ((v11 - v01) * ux);
        return top + ((bottom - top) * uy);
    }

    private static float PeriodicGradientNoise(float u, float v, int period, uint seed)
    {
        float x = u * period;
        float y = v * period;
        int xi = (int)MathF.Floor(x);
        int yi = (int)MathF.Floor(y);
        float fx = x - xi;
        float fy = y - yi;
        int x0 = WrapIndex(xi, period);
        int x1 = WrapIndex(xi + 1, period);
        int y0 = WrapIndex(yi, period);
        int y1 = WrapIndex(yi + 1, period);

        float d00 = GradientDot(x0, y0, fx, fy, seed);
        float d10 = GradientDot(x1, y0, fx - 1.0f, fy, seed);
        float d01 = GradientDot(x0, y1, fx, fy - 1.0f, seed);
        float d11 = GradientDot(x1, y1, fx - 1.0f, fy - 1.0f, seed);

        float ux = fx * fx * fx * (fx * ((fx * 6.0f) - 15.0f) + 10.0f);
        float uy = fy * fy * fy * (fy * ((fy * 6.0f) - 15.0f) + 10.0f);
        float top = d00 + ((d10 - d00) * ux);
        float bottom = d01 + ((d11 - d01) * ux);
        return top + ((bottom - top) * uy);
    }

    private static float GradientDot(int x, int y, float dx, float dy, uint seed)
    {
        uint hash = Hash(x, y, seed);
        Gradient2 gradient = Gradients[(int)(hash & 15u)];
        return (gradient.X * dx) + (gradient.Y * dy);
    }

    private static uint Hash(int x, int y, uint seed)
    {
        uint h = unchecked(((uint)x * 374761393u) + ((uint)y * 668265263u) + (seed * 2246822519u));
        h = unchecked((h ^ (h >> 13)) * 1274126177u);
        h ^= h >> 16;
        h = unchecked(h * 2246822519u);
        h ^= h >> 13;
        return h;
    }

    private static float HashToSigned(int x, int y, uint seed) =>
        ((Hash(x, y, seed) & 0xFFFFu) * (2.0f / 65535.0f)) - 1.0f;

    private static int WrapIndex(int value, int period)
    {
        int result = value % period;
        return result < 0 ? result + period : result;
    }

    private static void NormalizeVector(ref float x, ref float y, ref float z)
    {
        float lengthSquared = (x * x) + (y * y) + (z * z);
        if (lengthSquared < 1.0e-12f)
        {
            x = 0.0f;
            y = 0.0f;
            z = 1.0f;
            return;
        }

        float inverse = 1.0f / MathF.Sqrt(lengthSquared);
        x *= inverse;
        y *= inverse;
        z *= inverse;
    }

    private static byte EncodeUnit(float value) =>
        (byte)Math.Clamp((int)(((value * 0.5f) + 0.5f) * 255.0f + 0.5f), 0, 255);

    private static byte LinearToSrgbByte(float value)
    {
        value = Math.Clamp(value, 0.0f, 1.0f);
        float encoded = value <= 0.0031308f
            ? value * 12.92f
            : (1.055f * MathF.Pow(value, 1.0f / 2.4f)) - 0.055f;
        return (byte)Math.Clamp((int)((encoded * 255.0f) + 0.5f), 0, 255);
    }

    private static float[] CreateSrgbToLinearTable()
    {
        var table = new float[256];
        for (int i = 0; i < table.Length; i++)
        {
            float v = i / 255.0f;
            table[i] = v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
        }

        return table;
    }

    private static Gradient2[] CreateGradients()
    {
        var gradients = new Gradient2[16];
        for (int i = 0; i < gradients.Length; i++)
        {
            float angle = (i + 0.5f) * (MathF.PI * 2.0f / 16.0f);
            gradients[i] = new Gradient2(MathF.Cos(angle), MathF.Sin(angle));
        }

        return gradients;
    }

    private readonly struct Gradient2
    {
        public Gradient2(float x, float y)
        {
            X = x;
            Y = y;
        }

        public float X { get; }
        public float Y { get; }
    }
}
