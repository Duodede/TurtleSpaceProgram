namespace TSP.Render;

/// <summary>
///     The two numbers that turn a height above a planet's surface into "how much air is this": the ambient
///     pressure the plume reacts to, and the amount of blue sky the pixel pass draws in front of the stars.
///     <para>
///         Both are exponentials, but they are deliberately not the same exponential. The pressure follows the
///         atmosphere's real density scale height (about 8 km), because that is what decides whether a jet is
///         over- or under-expanded. The visible sky is the light scattered by the <em>whole column overhead</em>,
///         so it survives much higher: an observer at 20 km still has a blue zenith, and the last blue is only
///         gone near 80-100 km. Using the 8 km density curve for the sky would black it out at 30 km, which reads
///         as "space starts at the Karman line" rather than as a climb.
///     </para>
///     <para>
///         Pure functions over a height in metres so the numbers can be asserted without a GPU, and so the viewer
///         and any future atmosphere model share one definition.
///     </para>
/// </summary>
public static class SkyModel
{
    /// <summary>Density scale height of the breathable atmosphere, metres. Matches the plume's pressure model.</summary>
    public const double DensityScaleHeight = 8_000.0;

    /// <summary>
    ///     Height at which the visible blue sky has fallen to 1/e, metres. It is shaped like a Gaussian rather than an
    ///     exponential because the sky is not the light of the air you are standing in, it is the light of the whole
    ///     column around you: the blue stays convincing to about 30 km and then goes quickly.
    /// </summary>
    public const double AirFadeHeight = 40_000.0;

    /// <summary>
    ///     Ambient pressure as a fraction of sea level, 1 at the surface and effectively 0 above 100 km. This is
    ///     the value <see cref="PlumeInstance.AtmosphericPressure" /> expects.
    /// </summary>
    public static float PressureAtAltitude(double altitudeMetres)
    {
        if (!double.IsFinite(altitudeMetres))
            return 0.0f;

        return (float)Math.Exp(-Math.Max(altitudeMetres, 0.0) / DensityScaleHeight);
    }

    /// <summary>
    ///     Fraction of the sky that is atmosphere rather than space, 1 at the surface and 0 at the edge of space:
    ///     0.94 at 10 km, 0.78 at 20 km, 0.57 at 30 km, 0.37 at 40 km, 0.10 at 60 km, 0.02 at 80 km. That is the
    ///     curve that keeps the zenith blue through the climb and then hands the background over to the stars.
    /// </summary>
    public static float AirFactor(double altitudeMetres)
    {
        if (!double.IsFinite(altitudeMetres))
            return 0.0f;

        var height = Math.Max(altitudeMetres, 0.0) / AirFadeHeight;
        return (float)Math.Exp(-(height * height));
    }
}
