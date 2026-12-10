namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Summary of one baked slice, gathered in the same pass that writes the texels.  The report prints it
///     and the preview uses it to normalise the false-colour ramps, so a slice with a wide temperature range
///     and a slice with a narrow one are both readable.
/// </summary>
internal readonly struct PlumeLayerStatistics
{
    private PlumeLayerStatistics(
        double minimumDensityRatio,
        double maximumDensityRatio,
        double minimumTemperature,
        double peakTemperature,
        double peakTemperatureX,
        double peakTemperatureR,
        double maximumMach,
        double peakDensityX)
    {
        MinimumDensityRatio = minimumDensityRatio;
        MaximumDensityRatio = maximumDensityRatio;
        MinimumTemperature = minimumTemperature;
        PeakTemperature = peakTemperature;
        PeakTemperatureX = peakTemperatureX;
        PeakTemperatureR = peakTemperatureR;
        MaximumMach = maximumMach;
        PeakDensityX = peakDensityX;
    }

    /// <summary>Lowest density ratio in the slice.</summary>
    public double MinimumDensityRatio { get; }

    /// <summary>Highest density ratio in the slice.</summary>
    public double MaximumDensityRatio { get; }

    /// <summary>Lowest static temperature, kelvin.</summary>
    public double MinimumTemperature { get; }

    /// <summary>Highest static temperature, kelvin.</summary>
    public double PeakTemperature { get; }

    /// <summary>Axial station of the peak temperature, metres.</summary>
    public double PeakTemperatureX { get; }

    /// <summary>Radial station of the peak temperature, metres.</summary>
    public double PeakTemperatureR { get; }

    /// <summary>Highest Mach number in the slice.</summary>
    public double MaximumMach { get; }

    /// <summary>Axial station of the highest density ratio, metres.</summary>
    public double PeakDensityX { get; }

    /// <summary>
    ///     Scans a baked layer.  <paramref name="texels" /> is the flat float array in file order: four
    ///     floats per texel, rows of <paramref name="width" /> texels, <paramref name="height" /> rows.
    /// </summary>
    public static PlumeLayerStatistics Gather(float[] texels, int width, int height, double lengthScale, double radiusScale)
    {
        double minimumDensity = double.MaxValue;
        double maximumDensity = double.MinValue;
        double minimumTemperature = double.MaxValue;
        double peakTemperature = double.MinValue;
        double peakTemperatureX = 0.0;
        double peakTemperatureR = 0.0;
        double maximumMach = double.MinValue;
        double peakDensityX = 0.0;

        for (int y = 0; y < height; y++)
        {
            double r = ((y + 0.5) / height) * radiusScale;
            for (int x = 0; x < width; x++)
            {
                int index = ((y * width) + x) * PlumeFieldWriter.TexelAxes;
                double density = texels[index + PlumeFieldWriter.DensityChannel];
                double temperature = texels[index + PlumeFieldWriter.TemperatureChannel];
                double mach = texels[index + PlumeFieldWriter.MachChannel];

                minimumDensity = Math.Min(minimumDensity, density);
                minimumTemperature = Math.Min(minimumTemperature, temperature);
                maximumMach = Math.Max(maximumMach, mach);

                if (density > maximumDensity)
                {
                    maximumDensity = density;
                    peakDensityX = ((x + 0.5) / width) * lengthScale;
                }

                if (temperature > peakTemperature)
                {
                    peakTemperature = temperature;
                    peakTemperatureX = ((x + 0.5) / width) * lengthScale;
                    peakTemperatureR = r;
                }
            }
        }

        return new PlumeLayerStatistics(
            minimumDensity,
            maximumDensity,
            minimumTemperature,
            peakTemperature,
            peakTemperatureX,
            peakTemperatureR,
            maximumMach,
            peakDensityX);
    }
}
