using System;

namespace TSP.Render;

/// <summary>
///     The Gerstner wave spectrum shared by the ocean shaders and the CPU. The shader evaluates the waves in
///     coordinates local to the camera's sea anchor; the large absolute phase term k·(dir·anchor) is computed
///     here in double precision once per frame (see <see cref="ComputeBasePhases" />) so that waves stay fixed in
///     the body-fixed world frame no matter where the camera moves, while the shader only ever handles small
///     local coordinates (float32 at planet-radius magnitudes would quantise to ~0.25 m and make the wave field
///     jump both with the camera and from one triangle to the next).
/// </summary>
public static class OceanWaveField
{
    // Constants live in TSP.Core/Water/OceanWaveSpectrum.cs (linked source) so the Core buoyancy query and
    // the GPU shader share one spectrum definition.
    public const int WaveCount = TSP.Core.Water.OceanWaveSpectrum.WaveCount;

    /// <summary>Fan angle (rad) of each wave around the wind direction. Fixed values (no hash jitter) so the CPU base phase matches the shader.</summary>
    public static readonly float[] FanAngles = ToFloat(TSP.Core.Water.OceanWaveSpectrum.FanAngles);

    /// <summary>Wavelength multiplier of each wave relative to the dominant wavelength (incommensurate values).</summary>
    public static readonly float[] WaveScales = ToFloat(TSP.Core.Water.OceanWaveSpectrum.WaveScales);

    /// <summary>Amplitude / slope weight of each wave (sums to 1).</summary>
    public static readonly float[] WaveWeights = ToFloat(TSP.Core.Water.OceanWaveSpectrum.WaveWeights);

    /// <summary>Constant phase offset of each wave (rad).</summary>
    public static readonly float[] PhaseOffsets = ToFloat(TSP.Core.Water.OceanWaveSpectrum.PhaseOffsets);

    /// <summary>Number of anchored smooth noise plane waves (2 low-frequency warp/group + 2 high-frequency fine warp).</summary>
    public const int NoiseWaveCount = TSP.Core.Water.OceanWaveSpectrum.NoiseWaveCount;

    /// <summary>Wavevectors (1/m) of the smooth anchored noise plane waves.</summary>
    public static readonly float[] NoiseKX = ToFloat(TSP.Core.Water.OceanWaveSpectrum.NoiseKX);

    public static readonly float[] NoiseKZ = ToFloat(TSP.Core.Water.OceanWaveSpectrum.NoiseKZ);

    /// <summary>Phase drift rate (rad/s) of each noise plane wave.</summary>
    public static readonly float[] NoiseDrift = ToFloat(TSP.Core.Water.OceanWaveSpectrum.NoiseDrift);

    private static float[] ToFloat(double[] values)
    {
        var result = new float[values.Length];
        for (int i = 0; i < values.Length; i++)
            result[i] = (float)values[i];
        return result;
    }

    /// <summary>Computes the anchored phase offsets k·anchor (wrapped to [0, 2π)) of the smooth noise plane waves.</summary>
    public static void ComputeNoisePhases(double anchorX, double anchorZ, Span<float> destination)
    {
        if (destination.Length < NoiseWaveCount)
            throw new ArgumentException($"destination needs {NoiseWaveCount} entries", nameof(destination));

        for (int i = 0; i < NoiseWaveCount; i++)
        {
            double phase = (NoiseKX[i] * anchorX) + (NoiseKZ[i] * anchorZ);
            phase -= 2.0 * Math.PI * Math.Floor(phase / (2.0 * Math.PI));
            destination[i] = (float)phase;
        }
    }

    /// <summary>
    ///     Computes the absolute phase term <c>k · (dir · anchor)</c> (wrapped to [0, 2π)) for every wave in double
    ///     precision. <paramref name="anchorX" /> / <paramref name="anchorZ" /> are the body-fixed wave coordinates
    ///     of the sea point below the eye; the shader adds <c>k · (dir · localOffset)</c> on top.
    /// </summary>
    public static void ComputeBasePhases(
        double anchorX,
        double anchorZ,
        float wavelength,
        float windX,
        float windY,
        Span<float> destination
    )
    {
        if (destination.Length < WaveCount)
            throw new ArgumentException($"destination needs {WaveCount} entries", nameof(destination));

        double wx = windX;
        double wy = windY;
        double windLength = Math.Sqrt((wx * wx) + (wy * wy));
        if (windLength < 1.0e-2)
        {
            wx = 1.0;
            wy = 0.0;
            windLength = 1.0;
        }
        wx /= windLength;
        wy /= windLength;

        double baseWavelength = Math.Max(wavelength, 4.0);
        for (int i = 0; i < WaveCount; i++)
        {
            double fan = FanAngles[i];
            double c = Math.Cos(fan);
            double s = Math.Sin(fan);
            double dx = (wx * c) - (wy * s);
            double dz = (wx * s) + (wy * c);
            double length = Math.Sqrt((dx * dx) + (dz * dz));
            dx /= length;
            dz /= length;
            double lambda = Math.Max(baseWavelength * WaveScales[i], 2.5);
            double k = 2.0 * Math.PI / lambda;
            double phase = k * ((dx * anchorX) + (dz * anchorZ));
            phase -= 2.0 * Math.PI * Math.Floor(phase / (2.0 * Math.PI));
            destination[i] = (float)phase;
        }
    }
}
