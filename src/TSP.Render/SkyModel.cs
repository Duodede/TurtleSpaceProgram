namespace TSP.Render;

/// <summary>
///     The atmosphere constants shared by the simulation-facing curves and the sky shader. The sky is no longer a
///     hand-tuned gradient blended with a separate altitude curve: it is single-scattered from the same USSA76
///     density profile the plume and pressure curves use, so climbing out of the atmosphere thins the blue
///     continuously with the air column instead of switching to space at a line.
///     <para>
///         Pure functions over a height in metres so the numbers can be asserted without a GPU, and so the viewer
///         and the shaders share one definition. Mirrors <c>TSP.Core.Physics.AtmosphereModel.EarthLike</c>:
///         sea-level 101325 Pa / 288.15 K / 1.225 kg/m³, US Standard Atmosphere 1976 layers to 86 km, then a
///         smooth fade to exactly zero at 90 km.
///     </para>
/// </summary>
public static class SkyModel
{
    /// <summary>Nominal reference scale height, metres (kept for compatibility; the real profile is layered).</summary>
    public const double DensityScaleHeight = 8_000.0;

    /// <summary>Top of the atmosphere above the surface, metres. Air density and pressure are zero at/above it.</summary>
    public const double AtmosphereHeight = 90_000.0;

    /// <summary>Planet radius used for the canonical sky bake and as the scene default, metres (Earth-like).</summary>
    public const double DefaultPlanetRadius = 6_371_000.0;

    /// <summary>
    ///     Largest allowed depth-buffer distance error when the composite integrates air against scene depth.
    ///     At 2% the quantisation of a sloped terrain surface survived as contour lines in the in-scattered light;
    ///     0.1% keeps distant terrain on the analytic planet sphere while near geometry still gets aerial
    ///     perspective from the real depth.
    /// </summary>
    public const float DepthTrustFraction = 0.001f;

    private const double StandardGravity = 9.80665;
    private const double StandardGasConstant = 287.05287;
    private const double StandardEarthRadius = 6_356_766.0;
    private const double StandardSeaLevelPressure = 101_325.0;
    private const double StandardSeaLevelTemperature = 288.15;
    private const double StandardFadeStart = 86_000.0;

    private readonly struct Layer
    {
        public readonly double BaseGeopotential;
        public readonly double BaseTemperature;
        public readonly double LapseRate;
        public readonly double BasePressure;
        public readonly double BaseDensity;

        public Layer(double baseGeopotential, double baseTemperature, double lapseRate,
            double basePressure, double baseDensity)
        {
            BaseGeopotential = baseGeopotential;
            BaseTemperature = baseTemperature;
            LapseRate = lapseRate;
            BasePressure = basePressure;
            BaseDensity = baseDensity;
        }
    }

    private static readonly double SurfaceDensity =
        StandardSeaLevelPressure / (StandardGasConstant * StandardSeaLevelTemperature);

    private static readonly Layer[] Layers = BuildLayers();

    private static Layer[] BuildLayers()
    {
        (double H, double T, double L)[] definition =
        [
            (0.0, 288.15, -0.0065),
            (11_000.0, 216.65, 0.0),
            (20_000.0, 216.65, 0.001),
            (32_000.0, 228.65, 0.0028),
            (47_000.0, 270.65, 0.0),
            (51_000.0, 270.65, -0.0028),
            (71_000.0, 214.65, -0.002),
            (84_852.0, 186.946, 0.0),
        ];

        var layers = new Layer[definition.Length];
        double pressure = StandardSeaLevelPressure;
        double temperature = StandardSeaLevelTemperature;
        double density = SurfaceDensity;

        for (int i = 0; i < definition.Length; i++)
        {
            double height = definition[i].H;
            if (i == 0)
            {
                layers[i] = new Layer(height, temperature, definition[i].L, pressure, density);
                continue;
            }

            double previousHeight = definition[i - 1].H;
            double previousLapse = definition[i - 1].L;
            double delta = height - previousHeight;

            double layerTemperature;
            double layerPressure;
            if (Math.Abs(previousLapse) < 1e-12)
            {
                layerTemperature = temperature;
                layerPressure = pressure * Math.Exp(-StandardGravity * delta / (StandardGasConstant * layerTemperature));
            }
            else
            {
                layerTemperature = temperature + (previousLapse * delta);
                layerPressure = pressure * Math.Pow(
                    layerTemperature / temperature,
                    -StandardGravity / (previousLapse * StandardGasConstant));
            }

            double layerDensity = layerPressure / (StandardGasConstant * layerTemperature);
            layers[i] = new Layer(height, layerTemperature, definition[i].L, layerPressure, layerDensity);
            pressure = layerPressure;
            temperature = layerTemperature;
            density = layerDensity;
        }

        return layers;
    }

    /// <summary>
    ///     Distance up to which the depth buffer's reconstructed surface distance is trusted for the atmosphere
    ///     integral. The scene depth buffer is reversed-Z (see Camera.ProjectionReversed), so its own precision is
    ///     far better than this; the cap is about keeping the far terrain on the analytic planet occluder so haze
    ///     never depends on the depth of a sloped surface. Past it the shader clips the ray analytically instead.
    /// </summary>
    public static float DepthTrustDistance(float cameraNear) =>
        MathF.Max(cameraNear, 1.0e-4f) * (DepthTrustFraction * 16777216.0f);

    /// <summary>
    ///     Normalised air density as a fraction of sea level: 1 at the surface, dropping through the USSA76
    ///     layers and strictly 0 at 90 km and above. The plume's ambient pressure uses
    ///     <see cref="PressureAtAltitude" />; the sky's scattering column integrates this density profile.
    /// </summary>
    public static float DensityRatio(double altitudeMetres)
    {
        if (!double.IsFinite(altitudeMetres) || altitudeMetres >= AtmosphereHeight)
            return 0.0f;

        double z = System.Math.Max(altitudeMetres, 0.0);
        (_, _, double density) = Evaluate(z);
        return (float)((density * TopFade(z)) / SurfaceDensity);
    }

    /// <summary>
    ///     Ambient pressure as a fraction of sea level (1 atm): 1 at the surface, strictly 0 at 90 km and above.
    ///     This is the value <see cref="PlumeInstance.AtmosphericPressure" /> expects; unlike the isothermal
    ///     approximation it differs from <see cref="DensityRatio" /> because temperature varies with altitude.
    /// </summary>
    public static float PressureAtAltitude(double altitudeMetres)
    {
        if (!double.IsFinite(altitudeMetres) || altitudeMetres >= AtmosphereHeight)
            return 0.0f;

        double z = System.Math.Max(altitudeMetres, 0.0);
        (_, double pressure, _) = Evaluate(z);
        return (float)((pressure * TopFade(z)) / StandardSeaLevelPressure);
    }

    private static (double Temperature, double Pressure, double Density) Evaluate(double geometricAltitude)
    {
        double geopotential = StandardEarthRadius * geometricAltitude / (StandardEarthRadius + geometricAltitude);
        int index = 0;
        for (int i = Layers.Length - 1; i >= 0; i--)
        {
            if (geopotential >= Layers[i].BaseGeopotential)
            {
                index = i;
                break;
            }
        }

        Layer layer = Layers[index];
        double delta = geopotential - layer.BaseGeopotential;
        double temperature;
        double pressure;

        if (Math.Abs(layer.LapseRate) < 1e-12)
        {
            temperature = layer.BaseTemperature;
            pressure = layer.BasePressure *
                       System.Math.Exp(-StandardGravity * delta / (StandardGasConstant * temperature));
        }
        else
        {
            temperature = layer.BaseTemperature + (layer.LapseRate * delta);
            pressure = layer.BasePressure *
                       System.Math.Pow(temperature / layer.BaseTemperature,
                           -StandardGravity / (layer.LapseRate * StandardGasConstant));
        }

        return (temperature, pressure, pressure / (StandardGasConstant * temperature));
    }

    private static double TopFade(double geometricAltitude)
    {
        if (geometricAltitude <= StandardFadeStart) return 1.0;
        double t = System.Math.Clamp((geometricAltitude - StandardFadeStart) / (AtmosphereHeight - StandardFadeStart), 0.0, 1.0);
        return 1.0 - (t * t * (3.0 - (2.0 * t)));
    }
}
