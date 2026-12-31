using System;

namespace TSP.Core.Water;

/// <summary>
///     Canonical wave spectrum shared by the GPU ocean shader and the CPU buoyancy query.
///     This file is compiled into BOTH TSP.Core and TSP.Render (linked source, no project reference),
///     so the wavelengths / weights / noise plane waves the vessel floats on are exactly the ones drawn.
///     Internal visibility: each assembly gets its own copy and they never collide in TSP.Viewer.
/// </summary>
internal static class OceanWaveSpectrum
{
    public const int WaveCount = 8;
    public const int NoiseWaveCount = 4;

    // Defaults matching RenderExtract.AddWaterSurface.
    public const double DefaultWavelength = 85.0;
    public const double DefaultSteepness = 0.48;
    public const double DefaultSpeed = 1.0;
    public const double DefaultWindX = 0.82;
    public const double DefaultWindY = 0.57;

    public static readonly double[] FanAngles = [0.05, 0.30, -0.50, 0.70, -0.92, 1.16, -1.42, 1.75];
    public static readonly double[] WaveScales = [1.000, 0.743, 0.531, 0.409, 0.286, 0.217, 0.149, 0.111];
    public static readonly double[] WaveWeights = [0.30, 0.23, 0.17, 0.12, 0.08, 0.05, 0.03, 0.02];
    public static readonly double[] PhaseOffsets = [0.0, 2.31, 5.07, 1.19, 3.83, 0.58, 4.61, 2.77];
    public static readonly double[] NoiseKX = [0.0125, -0.0071, 0.143, -0.083];
    public static readonly double[] NoiseKZ = [0.0068, 0.0148, 0.071, 0.161];
    public static readonly double[] NoiseDrift = [0.55, -0.42, 1.10, -0.85];

    // Precomputed per-wave hash values (GLSL: fract(sin(n*127.1+311.7)*43758.5453)).
    private static readonly double[] Hash1 = BuildHash(1.37, 2.1);
    private static readonly double[] Hash2 = BuildHash(3.71, 7.3);

    private static double[] BuildHash(double step, double offset)
    {
        var values = new double[WaveCount];
        for (int i = 0; i < WaveCount; i++)
        {
            float n = ((float)i * (float)step) + (float)offset;
            values[i] = FloatHash(n);
        }
        return values;
    }

    private static double FloatHash(float n)
    {
        float v = MathF.Sin((n * 127.1f) + 311.7f) * 43758.5453f;
        return v - MathF.Floor(v);
    }

    /// <summary>
    ///     Evaluates the wave field at absolute chart coordinates (metres: R·longitude, R·latitude),
    ///     matching the GLSL <c>OceanWaveDisp(qLocal, qAnchor, time, steepness, 0)</c> at q = anchor + qLocal.
    /// </summary>
    public static void Evaluate(
        double qx,
        double qz,
        double time,
        double steepness,
        double wavelength,
        double speed,
        double windX,
        double windY,
        out double dispX,
        out double dispZ,
        out double height)
    {
        double windLength = Math.Sqrt((windX * windX) + (windY * windY));
        if (windLength < 0.01)
        {
            windX = 1.0;
            windY = 0.0;
            windLength = 1.0;
        }
        windX /= windLength;
        windY /= windLength;

        wavelength = Math.Max(wavelength, 4.0);
        speed = Math.Max(speed, 0.05);

        double th0 = (qx * NoiseKX[0]) + (qz * NoiseKZ[0]) + (time * NoiseDrift[0]);
        double th1 = (qx * NoiseKX[1]) + (qz * NoiseKZ[1]) + (time * NoiseDrift[1]);
        double th2 = (qx * NoiseKX[2]) + (qz * NoiseKZ[2]) + (time * NoiseDrift[2]);
        double th3 = (qx * NoiseKX[3]) + (qz * NoiseKZ[3]) + (time * NoiseDrift[3]);

        double warpX = Math.Sin(th0) * 17.0;
        double warpZ = Math.Sin(th1) * 17.0;
        double fineX = Math.Sin(th2) * 1.25;
        double fineZ = Math.Sin(th3) * 1.25;
        double qwx = qx + warpX + fineX;
        double qwz = qz + warpZ + fineZ;

        double group = 0.5 + (0.30 * Math.Sin((2.0 * th0) + th1 + 2.1))
                            + (0.20 * Math.Sin(th1 - (2.0 * th0) + 5.3));
        group = Math.Clamp(group, 0.0, 1.0);
        double steep = steepness * (0.55 + (0.85 * group));

        double sumX = 0.0;
        double sumZ = 0.0;
        double sumH = 0.0;

        for (int i = 0; i < WaveCount; i++)
        {
            double fi = i;
            double h1 = Hash1[i];
            double h2 = Hash2[i];
            double fan = FanAngles[i];
            double c = Math.Cos(fan);
            double s = Math.Sin(fan);
            double dx = (windX * c) - (windY * s);
            double dz = (windX * s) + (windY * c);
            double dl = Math.Sqrt((dx * dx) + (dz * dz));
            dx /= dl;
            dz /= dl;

            double lambda = Math.Max(wavelength * WaveScales[i], 2.5);
            double k = (2.0 * Math.PI) / lambda;
            double omega = Math.Sqrt(9.81 * k) * speed * (0.80 + (0.40 * h2));
            double bend = 0.5 + (0.5 * Math.Sin((3.0 * th0) + th1 + (fi * 1.9)));
            double n1 = Math.Sin((qwx * (0.013 + (0.008 * h1))) + (qwz * (0.010 + (0.006 * h2)))
                                 + (time * (0.11 + (0.09 * h1))) + (fi * 1.3));
            double n2 = Math.Cos((qwz * (0.019 + (0.007 * h2))) - (qwx * (0.011 + (0.006 * h1)))
                                 - (time * (0.09 + (0.06 * h2))) + (fi * 0.7));
            double phase = ((dx * qwx) + (dz * qwz)) * k
                           - (time * omega)
                           + ((bend - 0.5) * 1.6)
                           + (n1 * n2 * 0.35)
                           + PhaseOffsets[i];
            double amp = steep * WaveWeights[i] * 0.75 / Math.Max(k, 0.0005);
            double chop = Math.Clamp(steep * WaveWeights[i] * 8.0, 0.0, 1.25);
            double cp = Math.Cos(phase);
            sumX += dx * (chop * amp * cp);
            sumZ += dz * (chop * amp * cp);
            sumH += amp * Math.Sin(phase);
        }

        double chopNoise = Math.Sin((qwx * 0.19) + (qwz * 0.15) + (time * 0.9))
                           * Math.Cos((qwz * 0.23) - (qwx * 0.13) - (time * 0.7));
        sumH += chopNoise * 0.12 * steep * 0.75 * 4.0;

        dispX = sumX;
        dispZ = sumZ;
        height = sumH;
    }
}
