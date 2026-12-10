using System.Globalization;

namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Turns one baked slice into a false-colour PNG for human acceptance.
///     <para>
///         The image has four panels: the full sampled window on top (density in logarithmic grayscale on the
///         left, static temperature through a black-red-yellow-white ramp on the right) and the same two
///         channels zoomed onto the shock-cell region below.  Every panel is mirrored about the axis, so the
///         image reads as a full plume silhouette instead of its upper half.  The zoom matters because the
///         cell train only occupies the first few diameters of a plume that is twenty diameters long.
///     </para>
/// </summary>
internal static class PlumePreview
{
    /// <summary>Black separator between panels, pixels.</summary>
    private const int Gap = 4;

    /// <summary>Exponent that lifts the mid tones of the temperature ramp.</summary>
    private const double TemperatureGamma = 0.65;

    /// <summary>How many shock cells the zoom panel covers, and how much margin around the envelope.</summary>
    private const double ZoomCells = 2.0;
    private const double ZoomMargin = 1.05;

    /// <summary>Writes the preview for one slice and returns the path it was written to.</summary>
    public static string Write(string directory, string fuelName, PlumeLayer layer, int width, int height)
    {
        PlumeLayerStatistics statistics = layer.Statistics;
        PlumeLayerHeader header = layer.Header;

        // Density spans several decades, so the grayscale is logarithmic across the slice's own range.
        double densityLow = Math.Max(statistics.MinimumDensityRatio, 1.0e-6);
        double densityHigh = Math.Max(statistics.MaximumDensityRatio, densityLow * 1.5);
        double densityLogLow = Math.Log10(densityLow);
        double densityLogSpan = Math.Max(Math.Log10(densityHigh) - densityLogLow, 1.0e-6);

        // Temperature is mapped logarithmically from ambient up to the peak: the shock-heated nodes are
        // several times hotter than the plume behind them and a linear ramp would hide everything else.
        double temperatureLow = PlumeLayerModel.AmbientTemperature;
        double temperaturePeak = Math.Max(statistics.PeakTemperature, temperatureLow * 1.1);
        double temperatureLogSpan = Math.Log10(temperaturePeak / temperatureLow);

        (double axial, double radial) zoom = ZoomWindow(layer, header);

        int panelWidth = width;
        int panelHeight = height * 2;
        int imageWidth = (2 * panelWidth) + Gap;
        int imageHeight = (2 * panelHeight) + Gap;
        var rgba = new byte[imageWidth * imageHeight * 4];

        DrawPanel(layer, width, height, header.LengthScale, header.RadiusScale, false, densityLogLow, densityLogSpan, temperatureLogSpan, rgba, imageWidth, 0, 0, panelWidth, panelHeight);
        DrawPanel(layer, width, height, header.LengthScale, header.RadiusScale, true, densityLogLow, densityLogSpan, temperatureLogSpan, rgba, imageWidth, panelWidth + Gap, 0, panelWidth, panelHeight);
        DrawPanel(layer, width, height, zoom.axial, zoom.radial, false, densityLogLow, densityLogSpan, temperatureLogSpan, rgba, imageWidth, 0, panelHeight + Gap, panelWidth, panelHeight);
        DrawPanel(layer, width, height, zoom.axial, zoom.radial, true, densityLogLow, densityLogSpan, temperatureLogSpan, rgba, imageWidth, panelWidth + Gap, panelHeight + Gap, panelWidth, panelHeight);

        string name = $"{fuelName}-pa{FormatPressure(header.AmbientPressure)}.png";
        string path = Path.Combine(directory, name);
        PngWriter.Write(path, imageWidth, imageHeight, rgba);
        return path;
    }

    /// <summary>
    ///     The axial and radial extent of the zoom panels: a few shock cells past the outlet, and just wide
    ///     enough to hold the envelope there.
    /// </summary>
    private static (double Axial, double Radial) ZoomWindow(PlumeLayer layer, PlumeLayerHeader header)
    {
        if (layer.Model is not { } model)
        {
            return (0.35 * header.LengthScale, 0.35 * header.RadiusScale);
        }

        double axial = Math.Min(header.LengthScale, model.StationPosition + (ZoomCells * model.CellLength));
        axial = Math.Max(axial, 2.0 * model.Nozzle.ExitRadius);
        double radial = Math.Max(model.EnvelopeRadius(axial) * ZoomMargin, 1.35 * model.Nozzle.ExitRadius);
        return (axial, Math.Min(radial, header.RadiusScale));
    }

    private static void DrawPanel(
        PlumeLayer layer,
        int width,
        int height,
        double axialExtent,
        double radialExtent,
        bool temperatureChannel,
        double densityLogLow,
        double densityLogSpan,
        double temperatureLogSpan,
        byte[] rgba,
        int imageWidth,
        int originColumn,
        int originRow,
        int panelWidth,
        int panelHeight)
    {
        double lengthScale = layer.Header.LengthScale;
        double radiusScale = layer.Header.RadiusScale;

        for (int panelRow = 0; panelRow < panelHeight; panelRow++)
        {
            // Mirror about the axis: row 0 of the field is the centreline, so it lands in the middle.
            int mirrored = panelRow < height ? height - 1 - panelRow : panelRow - height;
            double radiusMetres = ((mirrored + 0.5) / height) * radialExtent;
            int sourceRow = Math.Clamp((int)(radiusMetres / radiusScale * height), 0, height - 1);

            for (int panelColumn = 0; panelColumn < panelWidth; panelColumn++)
            {
                double axialMetres = ((panelColumn + 0.5) / panelWidth) * axialExtent;
                int sourceColumn = Math.Clamp((int)(axialMetres / lengthScale * width), 0, width - 1);
                int texel = ((sourceRow * width) + sourceColumn) * PlumeFieldWriter.TexelAxes;

                int offset = (((originRow + panelRow) * imageWidth) + originColumn + panelColumn) * 4;
                if (temperatureChannel)
                {
                    double temperature = layer.Texels[texel + PlumeFieldWriter.TemperatureChannel];
                    double weight = Math.Clamp(
                        Math.Log10(Math.Max(temperature, PlumeLayerModel.AmbientTemperature) / PlumeLayerModel.AmbientTemperature)
                        / Math.Max(temperatureLogSpan, 1.0e-6),
                        0.0,
                        1.0);
                    HeatRamp(Math.Pow(weight, TemperatureGamma), out byte red, out byte green, out byte blue);
                    rgba[offset] = red;
                    rgba[offset + 1] = green;
                    rgba[offset + 2] = blue;
                }
                else
                {
                    double density = layer.Texels[texel + PlumeFieldWriter.DensityChannel];
                    double weight = Math.Clamp(
                        (Math.Log10(Math.Max(density, 1.0e-6)) - densityLogLow) / densityLogSpan,
                        0.0,
                        1.0);
                    byte grey = (byte)Math.Round(255.0 * weight);
                    rgba[offset] = grey;
                    rgba[offset + 1] = grey;
                    rgba[offset + 2] = grey;
                }

                rgba[offset + 3] = 255;
            }
        }
    }

    /// <summary>Ambient pressure as it appears in the preview file name: 101325 stays 101325, 1 stays 1.</summary>
    private static string FormatPressure(float pressure) =>
        pressure.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Black to red to yellow to white ramp that reads as "how hot" at a glance.</summary>
    private static void HeatRamp(double weight, out byte red, out byte green, out byte blue)
    {
        ReadOnlySpan<byte> positions = [0, 22, 45, 68, 85, 100];
        ReadOnlySpan<byte> reds = [0, 90, 200, 255, 255, 255];
        ReadOnlySpan<byte> greens = [0, 0, 32, 140, 215, 255];
        ReadOnlySpan<byte> blues = [0, 8, 0, 20, 70, 235];

        double scaled = Math.Clamp(weight, 0.0, 1.0) * 100.0;
        int upper = 1;
        while (upper < positions.Length - 1 && positions[upper] < scaled)
        {
            upper++;
        }

        int lower = upper - 1;
        double span = Math.Max(positions[upper] - positions[lower], 1);
        double blend = (scaled - positions[lower]) / span;

        red = LerpByte(reds[lower], reds[upper], blend);
        green = LerpByte(greens[lower], greens[upper], blend);
        blue = LerpByte(blues[lower], blues[upper], blend);
    }

    private static byte LerpByte(byte from, byte to, double weight) =>
        (byte)Math.Round(from + ((to - from) * Math.Clamp(weight, 0.0, 1.0)));
}
