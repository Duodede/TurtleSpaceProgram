namespace ProjectTurtle.Render;

/// <summary>
///     Spectral colour table for hot gas. Instead of the RGB fit the plume used to carry, a Planck spectrum is
///     integrated against the CIE 1931 colour matching functions, converted to linear sRGB and normalised to unit
///     luminance, so the table carries <em>hue</em> only and the radiance scale stays with the caller.
///     <para>
///         The matching functions use the multi-lobe Gaussian fit from Wyman, Sloan and Shirley (2013), which is
///         accurate to a couple of percent over the visible range and needs no data table. Emission is sampled in
///         32 bands from 380 to 780 nm.
///     </para>
/// </summary>
public static class PlumeSpectrum
{
    /// <summary>Entries in the table.</summary>
    public const int TableSize = 256;

    /// <summary>Lowest temperature the table covers, kelvin.</summary>
    public const float MinTemperature = 500.0f;

    /// <summary>Highest temperature the table covers, kelvin.</summary>
    public const float MaxTemperature = 8000.0f;

    private const int BandCount = 32;
    private const float MinWavelength = 380.0e-9f;
    private const float MaxWavelength = 780.0e-9f;

    // Planck's constant and the speed of light, only ever used as the product h*c.
    private const double PlanckConstant = 6.62607015e-34;
    private const double SpeedOfLight = 2.99792458e8;
    private const double BoltzmannConstant = 1.380649e-23;

    private static float[]? _cached;

    /// <summary>
    ///     Builds the table as RGBA texels (alpha unused) laid out for a 256x1 half-float upload. The result is
    ///     cached: the table only depends on physics, not on the scene.
    /// </summary>
    public static float[] LutTexels()
    {
        if (_cached is not null)
            return _cached;

        var texels = new float[TableSize * 4];
        for (var i = 0; i < TableSize; i++)
        {
            var temperature = TemperatureAt(i);
            var (red, green, blue) = LinearColor(temperature);
            var offset = i * 4;
            texels[offset] = red;
            texels[offset + 1] = green;
            texels[offset + 2] = blue;
            texels[offset + 3] = 1.0f;
        }

        _cached = texels;
        return texels;
    }

    /// <summary>Temperature of table entry <paramref name="index" />.</summary>
    public static float TemperatureAt(int index) =>
        MinTemperature + (MaxTemperature - MinTemperature) * (index / (float)(TableSize - 1));

    /// <summary>
    ///     Chromaticity of a black body at <paramref name="kelvin" />, normalised so its luminance is one. Negative
    ///     sRGB components (out of gamut) are clipped, which is what the shader sees as well.
    /// </summary>
    public static (float Red, float Green, float Blue) LinearColor(float kelvin)
    {
        var temperature = Math.Clamp(kelvin, MinTemperature, MaxTemperature);

        var x = 0.0;
        var y = 0.0;
        var z = 0.0;

        for (var band = 0; band < BandCount; band++)
        {
            var wavelength = MinWavelength
                + ((MaxWavelength - MinWavelength) * ((band + 0.5f) / BandCount));
            var radiance = PlanckRadiance(wavelength, temperature);

            x += radiance * MatchX(wavelength);
            y += radiance * MatchY(wavelength);
            z += radiance * MatchZ(wavelength);
        }

        var luminance = Math.Max(y, 1.0e-30);
        x /= luminance;
        y /= luminance;
        z /= luminance;

        // CIE XYZ to linear sRGB (D65).
        var red = (3.2404542 * x) - (1.5371385 * y) - (0.4985314 * z);
        var green = (-0.9692660 * x) + (1.8760108 * y) + (0.0415560 * z);
        var blue = (0.0556434 * x) - (0.2040259 * y) + (1.0572252 * z);

        return (
            (float)Math.Max(red, 0.0),
            (float)Math.Max(green, 0.0),
            (float)Math.Max(blue, 0.0)
        );
    }

    // Relative spectral radiance of a black body; absolute scale is irrelevant because the caller normalises.
    private static double PlanckRadiance(double wavelength, double kelvin)
    {
        var hc = PlanckConstant * SpeedOfLight;
        var exponent = hc / (wavelength * BoltzmannConstant * kelvin);
        var denominator = Math.Pow(wavelength, 5.0) * (Math.Exp(exponent) - 1.0);
        return denominator <= 0.0 ? 0.0 : 1.0 / denominator;
    }

    private static double MatchX(double wavelength)
    {
        var lambda = wavelength * 1.0e9;
        return (1.056 * Lobe(lambda, 599.8, 37.9, 31.0))
            + (0.362 * Lobe(lambda, 442.0, 16.0, 26.7))
            - (0.065 * Lobe(lambda, 501.1, 20.4, 26.2));
    }

    private static double MatchY(double wavelength)
    {
        var lambda = wavelength * 1.0e9;
        return (0.821 * Lobe(lambda, 568.8, 46.9, 40.5)) + (0.286 * Lobe(lambda, 530.9, 16.3, 31.1));
    }

    private static double MatchZ(double wavelength)
    {
        var lambda = wavelength * 1.0e9;
        return (1.217 * Lobe(lambda, 437.0, 11.8, 36.0)) + (0.681 * Lobe(lambda, 459.0, 26.0, 13.8));
    }

    private static double Lobe(double lambda, double center, double widthLeft, double widthRight)
    {
        var width = lambda < center ? widthLeft : widthRight;
        var d = (lambda - center) / width;
        return Math.Exp(-0.5 * d * d);
    }
}
