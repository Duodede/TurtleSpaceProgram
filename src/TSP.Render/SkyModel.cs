namespace TSP.Render;

/// <summary>
///     The atmosphere constants shared by the simulation-facing curves and the sky shader. The sky is no longer a
///     hand-tuned gradient blended with a separate altitude curve: it is single-scattered from the same density
///     profile the plume and pressure curves use, so climbing out of the atmosphere thins the blue continuously
///     with the air column instead of switching to space at a line.
///     <para>
///         Pure functions over a height in metres so the numbers can be asserted without a GPU, and so the viewer
///         and the shaders share one definition.
///     </para>
/// </summary>
public static class SkyModel
{
    /// <summary>Density scale height of the breathable atmosphere, metres. Matches the plume's pressure model.</summary>
    public const double DensityScaleHeight = 8_000.0;

    /// <summary>Top of the visible atmosphere shell above the surface, metres (the Karman-line scale).</summary>
    public const double AtmosphereHeight = 100_000.0;

    /// <summary>Planet radius used for the canonical sky bake and as the scene default, metres (Earth-like).</summary>
    public const double DefaultPlanetRadius = 6_371_000.0;

    /// <summary>
    ///     Largest allowed depth-buffer distance error when the composite integrates air against scene depth.
    ///     At 2% the quantisation of a sloped terrain surface survived as contour lines in the in-scattered light;
    ///     0.1% keeps distant terrain on the analytic planet sphere while near geometry still gets aerial
    ///     perspective from the real depth.
    /// </summary>
    public const float DepthTrustFraction = 0.001f;

    /// <summary>
    ///     Distance up to which the depth buffer's reconstructed surface distance is trusted for the atmosphere
    ///     integral. The scene depth buffer is reversed-Z (see Camera.ProjectionReversed), so its own precision is
    ///     far better than this; the cap is about keeping the far terrain on the analytic planet occluder so haze
    ///     never depends on the depth of a sloped surface. Past it the shader clips the ray analytically instead.
    /// </summary>
    public static float DepthTrustDistance(float cameraNear) =>
        MathF.Max(cameraNear, 1.0e-4f) * (DepthTrustFraction * 16777216.0f);

    /// <summary>
    ///     Normalised air density (also the isothermal pressure ratio) as a fraction of sea level: 1 at the surface
    ///     and effectively 0 at 100 km. The plume's <see cref="PlumeInstance.AtmosphericPressure" /> and the sky's
    ///     scattering column both read this one profile; the visible sky is the integral of the density along the
    ///     view ray, so it thins with the same 8 km scale height as the pressure rather than a separate curve.
    /// </summary>
    public static float DensityRatio(double altitudeMetres)
    {
        if (!double.IsFinite(altitudeMetres))
            return 0.0f;

        return (float)System.Math.Exp(-System.Math.Max(altitudeMetres, 0.0) / DensityScaleHeight);
    }

    /// <summary>
    ///     Ambient pressure as a fraction of sea level, 1 at the surface and effectively 0 above 100 km. This is
    ///     the value <see cref="PlumeInstance.AtmosphericPressure" /> expects; it equals <see cref="DensityRatio" />.
    /// </summary>
    public static float PressureAtAltitude(double altitudeMetres) => DensityRatio(altitudeMetres);
}
