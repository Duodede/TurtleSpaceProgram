using System;
using System.Threading.Tasks;

namespace TSP.Render;

/// <summary>
///     Deterministic 3D noise volumes sampled by the cloud pass (shape: 64³ RGBA8, detail: 32³ RGBA8).
///     Generated on the CPU at startup with periodic value / Worley noise, so every volume tiles seamlessly
///     and the mip chain (box filtered, levels down to 1³) is authored here instead of relying on GPU blits.
///     Layout: shape R = perlin-worley base (normalised to full 0..1 range), G/B/A = billowy Worley fBm at
///     increasing periods; detail R/G/H = billowy Worley / wispy value fBm for erosion.
/// </summary>
internal static class CloudNoiseVolume
{
    public const int ShapeSize = 64;
    public const int DetailSize = 32;

    /// <summary>Returns the mip levels of the shape volume, level 0 (64³) first.</summary>
    public static byte[][] GenerateShapeMips() => EqualiseRedMips(BuildMips(GenerateShape(), ShapeSize));

    /// <summary>Returns the mip levels of the detail volume, level 0 (32³) first.</summary>
    public static byte[][] GenerateDetailMips() => EqualiseRedMips(BuildMips(GenerateDetail(), DetailSize));

    public static byte[] GenerateShape()
    {
        const int size = ShapeSize;
        int count = size * size * size;
        var rgba = new byte[count * 4];
        var baseField = new float[count];

        Parallel.For(0, size, z =>
        {
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float fx = (x + 0.5f) / size;
                float fy = (y + 0.5f) / size;
                float fz = (z + 0.5f) / size;

                // Broad, smooth shape field on the 32 km tile: domain-warped value-noise fBm. The old field used
                // base periods 2 and 3 (16 km / 11 km cells), i.e. only two or three lattice cells across the
                // tile: that is almost a sum of cosines, so from altitude the deck read as regular waves /
                // columns of identical puffs and the 32 km tile repeated visibly. The base periods are now
                // 3 and 5 (10.7 km and 6.4 km cells) with extra octaves (down to ~2.7 km) and a smooth periodic
                // warp of the sampling coordinates, so big connected sheets, medium lumps and fine accents mix
                // without any single axis-aligned wave period. The quintic-interpolated lattice stays smooth
                // everywhere; coverage still owns the connected/deck vs scattered-cumulus distinction.
                float warpX = PeriodicValue(fx * 2f, fy * 2f, fz * 2f, 2, 191) - 0.5f;
                float warpY = PeriodicValue(fx * 2f + 0.37f, fy * 2f, fz * 2f + 0.11f, 2, 257) - 0.5f;
                float warpZ = PeriodicValue(fx * 2f, fy * 2f + 0.5f, fz * 2f + 0.71f, 2, 313) - 0.5f;
                // Second, higher-frequency warp: bends the remaining straight iso-lines of the broad field.
                float warp2X = PeriodicGradient(fx * 3f + 0.21f, fy * 3f + 0.13f, fz * 3f + 0.57f, 3, 401);
                float warp2Y = PeriodicGradient(fx * 3f + 0.63f, fy * 3f + 0.47f, fz * 3f + 0.09f, 3, 419);
                float warp2Z = PeriodicGradient(fx * 3f + 0.33f, fy * 3f + 0.79f, fz * 3f + 0.25f, 3, 431);
                float wx = fx + (warpX * 0.18f) + (warp2X * 0.075f);
                float wy = fy + (warpY * 0.14f) + (warp2Y * 0.075f);
                float wz = fz + (warpZ * 0.18f) + (warp2Z * 0.075f);
                float broad = FbmPeriodic(wx, wy, wz, 4, 3, 0.5f, 11);
                float lumps = FbmPeriodic(wx + 0.23f, wy + 0.61f, wz + 0.47f, 7, 2, 0.5f, 23);
                // A light rounded Worley-billow layer keeps the thresholded sheets organic instead of
                // following the gradient-noise lattice; kept low so it does not dominate into uniform puffs.
                float billows = WorleyBillow(wx + 0.37f, wy + 0.19f, wz + 0.73f, 4, 2, 0.5f, 41);
                int i = ((z * size) + y) * size + x;
                baseField[i] = (broad * 0.46f) + (lumps * 0.38f) + (billows * 0.16f);

                float g = WorleyBillow(fx, fy, fz, 4, 3, 0.5f, 41);
                float b = WorleyBillow(fx, fy, fz, 8, 2, 0.5f, 67);
                float a = WorleyBillow(fx, fy, fz, 16, 2, 0.5f, 89);

                int o = i * 4;
                rgba[o + 1] = ToByte(g);
                rgba[o + 2] = ToByte(b);
                rgba[o + 3] = ToByte(a);
            }
        });

        // Stretch the base field to the full 0..1 range for storage; every mip level is then rank-normalised
        // (histogram-equalised) by EqualiseRedMips, so both the full resolution and the coarse far view levels
        // keep a uniform distribution.
        float min = float.MaxValue;
        float max = float.MinValue;
        for (int i = 0; i < count; i++)
        {
            float v = baseField[i];
            if (v < min) min = v;
            if (v > max) max = v;
        }

        float inverseRange = 1f / MathF.Max(max - min, 1e-6f);
        for (int i = 0; i < count; i++)
        {
            float v = (baseField[i] - min) * inverseRange;
            rgba[i * 4] = ToByte(v);
        }

        return rgba;
    }

    public static byte[] GenerateDetail()
    {
        const int size = DetailSize;
        int count = size * size * size;
        var rgba = new byte[count * 4];

        Parallel.For(0, size, z =>
        {
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float fx = (x + 0.5f) / size;
                float fy = (y + 0.5f) / size;
                float fz = (z + 0.5f) / size;

                float billowLow = WorleyBillow(fx, fy, fz, 4, 2, 0.5f, 31);
                float billowHigh = WorleyBillow(fx, fy, fz, 8, 2, 0.5f, 59);
                float wispy = FbmPeriodic(fx, fy, fz, 4, 3, 0.5f, 83);
                float mixed = Math.Clamp((billowLow * 0.5f) + (wispy * 0.5f), 0f, 1f);

                int o = (((z * size) + y) * size + x) * 4;
                rgba[o + 0] = ToByte(billowLow);
                rgba[o + 1] = ToByte(billowHigh);
                rgba[o + 2] = ToByte(wispy);
                rgba[o + 3] = ToByte(mixed);
            }
        });

        return rgba;
    }

    /// <summary>Box-filters a cubic RGBA8 volume down to 1³ (returns every level, level 0 included).</summary>
    public static byte[][] BuildMips(byte[] level0, int size)
    {
        var levels = new System.Collections.Generic.List<byte[]> { level0 };
        var source = level0;
        int sourceSize = size;

        while (sourceSize > 1)
        {
            int nextSize = sourceSize / 2;
            var next = new byte[nextSize * nextSize * nextSize * 4];
            for (int z = 0; z < nextSize; z++)
            for (int y = 0; y < nextSize; y++)
            for (int x = 0; x < nextSize; x++)
            {
                int dst = (((z * nextSize) + y) * nextSize + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    int sum = 0;
                    for (int dz = 0; dz < 2; dz++)
                    for (int dy = 0; dy < 2; dy++)
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int sx = (x * 2) + dx;
                        int sy = (y * 2) + dy;
                        int sz = (z * 2) + dz;
                        sum += source[(((sz * sourceSize) + sy) * sourceSize + sx) * 4 + c];
                    }

                    next[dst + c] = (byte)(sum / 8);
                }
            }

            levels.Add(next);
            source = next;
            sourceSize = nextSize;
        }

        return levels.ToArray();
    }

    /// <summary>
    ///     Rank-normalises (histogram-equalises) the red channel of every mip level to a uniform 0..1
    ///     distribution, leaving the other channels untouched. The cloud shader turns weather coverage into the
    ///     threshold <c>shape &gt; 1 - coverage</c>, so a uniform field makes coverage read directly as the
    ///     covered area fraction (~0.3 scattered cumulus, ~0.6 a broken field with holes, ~0.9 a solid sheet).
    ///     A plain box-filtered mip chain averages towards the field mean and loses contrast, which collapsed
    ///     distant thresholded decks into sparse dots; re-equalising each level keeps the same coverage
    ///     semantics at every mip the far / map view samples.
    /// </summary>
    private static byte[][] EqualiseRedMips(byte[][] levels)
    {
        foreach (byte[] level in levels)
        {
            int voxels = level.Length / 4;
            if (voxels <= 1)
                continue;

            var histogram = new int[256];
            for (int i = 0; i < voxels; i++)
                histogram[level[i * 4]]++;

            var remap = new byte[256];
            int running = 0;
            for (int v = 0; v < 256; v++)
            {
                int h = histogram[v];
                if (h == 0)
                    continue;
                float equalised = (running + (0.5f * h)) / voxels;
                remap[v] = (byte)Math.Clamp((int)MathF.Round(equalised * 255f), 0, 255);
                running += h;
            }

            for (int i = 0; i < voxels; i++)
                level[i * 4] = remap[level[i * 4]];
        }

        return levels;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Periodic noise: coordinates are voxel fractions [0,1) scaled by the integer lattice period, so every
    // octave wraps at the cube boundary and the 3D texture tiles with no seam.
    // ─────────────────────────────────────────────────────────────────────────────

    private static byte ToByte(float value) => (byte)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f);

    private static int Mod(int a, int m)
    {
        int r = a % m;
        return r < 0 ? r + m : r;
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

    private static float PeriodicValue(float x, float y, float z, int period, int seed)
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

        int x0 = Mod(ix, period);
        int x1 = Mod(ix + 1, period);
        int y0 = Mod(iy, period);
        int y1 = Mod(iy + 1, period);
        int z0 = Mod(iz, period);
        int z1 = Mod(iz + 1, period);

        float c000 = Hash01(x0, y0, z0, seed);
        float c100 = Hash01(x1, y0, z0, seed);
        float c010 = Hash01(x0, y1, z0, seed);
        float c110 = Hash01(x1, y1, z0, seed);
        float c001 = Hash01(x0, y0, z1, seed);
        float c101 = Hash01(x1, y0, z1, seed);
        float c011 = Hash01(x0, y1, z1, seed);
        float c111 = Hash01(x1, y1, z1, seed);

        float a = c000 + ((c100 - c000) * ux);
        float b = c010 + ((c110 - c010) * ux);
        float c = c001 + ((c101 - c001) * ux);
        float d = c011 + ((c111 - c011) * ux);
        float e = a + ((b - a) * uy);
        float f = c + ((d - c) * uy);
        return e + ((f - e) * uz);
    }

    // Improved-Perlin 12-direction gradient dot product.
    private static float Grad3(int hash, float x, float y, float z)
    {
        int h = hash & 15;
        float u = h < 8 ? x : y;
        float v = h < 4 ? y : ((h == 12 || h == 14) ? x : z);
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }

    /// <summary>
    ///     Periodic gradient (Perlin) noise on the integer lattice of period <c>period</c>, result roughly in
    ///     [-1, 1]. Replaces the old lattice-corner value noise: value noise has zero gradient at every corner,
    ///     so thresholding its fBm produced box-shaped cells aligned with the cubic lattice (clouds looked
    ///     arranged on a grid); gradient noise gives rounded, isotropic blobs instead.
    /// </summary>
    private static float PeriodicGradient(float x, float y, float z, int period, int seed)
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

        int x0 = Mod(ix, period);
        int x1 = Mod(ix + 1, period);
        int y0 = Mod(iy, period);
        int y1 = Mod(iy + 1, period);
        int z0 = Mod(iz, period);
        int z1 = Mod(iz + 1, period);

        float n000 = Grad3((int)Hash(x0, y0, z0, seed), fx, fy, fz);
        float n100 = Grad3((int)Hash(x1, y0, z0, seed), fx - 1f, fy, fz);
        float n010 = Grad3((int)Hash(x0, y1, z0, seed), fx, fy - 1f, fz);
        float n110 = Grad3((int)Hash(x1, y1, z0, seed), fx - 1f, fy - 1f, fz);
        float n001 = Grad3((int)Hash(x0, y0, z1, seed), fx, fy, fz - 1f);
        float n101 = Grad3((int)Hash(x1, y0, z1, seed), fx - 1f, fy, fz - 1f);
        float n011 = Grad3((int)Hash(x0, y1, z1, seed), fx, fy - 1f, fz - 1f);
        float n111 = Grad3((int)Hash(x1, y1, z1, seed), fx - 1f, fy - 1f, fz - 1f);

        float a = n000 + ((n100 - n000) * ux);
        float b = n010 + ((n110 - n010) * ux);
        float c = n001 + ((n101 - n001) * ux);
        float d = n011 + ((n111 - n011) * ux);
        float e = a + ((b - a) * uy);
        float f = c + ((d - c) * uy);
        return e + ((f - e) * uz);
    }

    private static float FbmPeriodic(float fx, float fy, float fz, int basePeriod, int octaves, float gain, int seed)
    {
        float sum = 0f;
        float amplitude = 0.5f;
        float total = 0f;
        int period = basePeriod;
        for (int o = 0; o < octaves; o++)
        {
            float x = fx * period;
            float y = fy * period;
            float z = fz * period;
            // Skew each octave's cubic lattice with a different unimodular integer transform. Shifting a
            // primary coordinate by +period turns into an integer lattice shift after the transform, which
            // PeriodicGradient wraps modulo period, so the field stays exactly tile-periodic while the cell
            // lattice of every octave points in a different (non-axis-aligned) direction — no shared grid
            // planes for the octaves to reinforce.
            switch (o & 3)
            {
                case 1:
                {
                    float t = x + y;
                    y += z;
                    z = (z - x) + t;
                    x = t;
                    break;
                }
                case 2:
                {
                    float t = x - (2f * z);
                    y += t;
                    z += y + x;
                    x = t + z;
                    break;
                }
                case 3:
                {
                    float t = x + z;
                    y = (y + (2f * t)) - z;
                    z += x - y;
                    x = t + y;
                    break;
                }
            }

            float n = 0.5f + (0.5f * Math.Clamp(PeriodicGradient(x, y, z, period, seed + (o * 131)) * 1.15f, -1f, 1f));
            sum += amplitude * n;
            total += amplitude;
            amplitude *= gain;
            period *= 2;
        }

        return sum / MathF.Max(total, 1e-6f);
    }

    private static float PeriodicWorley(float x, float y, float z, int period, int seed)
    {
        int cx = (int)MathF.Floor(x);
        int cy = (int)MathF.Floor(y);
        int cz = (int)MathF.Floor(z);
        float minDistanceSquared = 10f;

        for (int dz = -1; dz <= 1; dz++)
        for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
        {
            int gx = cx + dx;
            int gy = cy + dy;
            int gz = cz + dz;
            int wx = Mod(gx, period);
            int wy = Mod(gy, period);
            int wz = Mod(gz, period);
            float px = gx + Hash01(wx, wy, wz, seed);
            float py = gy + Hash01(wx, wy, wz, seed + 1013);
            float pz = gz + Hash01(wx, wy, wz, seed + 2027);
            float ddx = px - x;
            float ddy = py - y;
            float ddz = pz - z;
            float d2 = (ddx * ddx) + (ddy * ddy) + (ddz * ddz);
            if (d2 < minDistanceSquared)
                minDistanceSquared = d2;
        }

        return MathF.Sqrt(minDistanceSquared);
    }

    private static float WorleyBillow(float fx, float fy, float fz, int basePeriod, int octaves, float gain, int seed)
    {
        float sum = 0f;
        float amplitude = 0.5f;
        float total = 0f;
        int period = basePeriod;
        for (int o = 0; o < octaves; o++)
        {
            float distance = PeriodicWorley(fx * period, fy * period, fz * period, period, seed + (o * 197));
            // Smoothstep the clamped distance so each billow is a rounded mound with a flat skirt instead of a
            // cone with a cusp at the Worley point (the cusp is what made every cell read as a sharp puff).
            float billow = 1f - Math.Clamp(distance / 0.85f, 0f, 1f);
            billow = billow * billow * (3f - (2f * billow));
            sum += amplitude * billow;
            total += amplitude;
            amplitude *= gain;
            period *= 2;
        }

        return sum / MathF.Max(total, 1e-6f);
    }
}
