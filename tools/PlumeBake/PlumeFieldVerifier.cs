using System.Security.Cryptography;

namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Implements <c>--verify</c>: reads a <c>.plumefield</c> file back, checks every invariant listed in
///     docs/0007-plume-field-format.md §4, prints the statistics a human needs to judge the slice, and
///     returns a process exit code.
/// </summary>
internal static class PlumeFieldVerifier
{
    /// <summary>Runs the verification and returns 0 when every invariant holds.</summary>
    public static int Run(string path)
    {
        var report = Console.Out;
        report.WriteLine($"verify  {Path.GetFullPath(path)}");

        PlumeFieldFile file;
        try
        {
            file = PlumeFieldReader.Read(path);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            report.WriteLine($"  [FAIL] §4.1 structure: {exception.Message}");
            return 1;
        }

        byte[] bytes = File.ReadAllBytes(path);
        string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));

        PlumeFieldHeader header = file.Header;
        report.WriteLine($"  size {file.ByteLength} B, sha256 {digest}");
        report.WriteLine(
            $"  header: v{header.Version}, layers {header.LayerCount}, grid {header.Width}x{header.Height}, "
            + $"extents {header.AxialExtentRef:0.###} m / {header.RadialExtentRef:0.###} m");

        bool ok = true;

        // §4.1 is guaranteed by the reader: it rejects a bad magic/version and any length mismatch.
        report.WriteLine("  [ OK ] §4.1 magic/version/dimensions self-consistent, layerCount matches the file length");

        // §4.2
        bool positive = true;
        foreach (PlumeLayer layer in file.Layers)
        {
            PlumeLayerHeader slice = layer.Header;
            if (!(slice.LengthScale > 0.0f) || !(slice.RadiusScale > 0.0f) || !(slice.ExitRadius > 0.0f))
            {
                positive = false;
                report.WriteLine(
                    $"  [FAIL] §4.2 layer pa={slice.AmbientPressure:0.###}: "
                    + $"lengthScale {slice.LengthScale}, radiusScale {slice.RadiusScale}, exitRadius {slice.ExitRadius}");
            }
        }

        ok &= Report(report, positive, "§4.2 every layer has lengthScale > 0, radiusScale > 0, exitRadius > 0");

        // §4.3
        bool descending = true;
        for (int i = 1; i < file.Layers.Count; i++)
        {
            if (!(file.Layers[i].Header.AmbientPressure < file.Layers[i - 1].Header.AmbientPressure))
            {
                descending = false;
                report.WriteLine(
                    $"  [FAIL] §4.3 layer {i}: ambient pressure {file.Layers[i].Header.AmbientPressure} "
                    + $"is not strictly below layer {i - 1} ({file.Layers[i - 1].Header.AmbientPressure})");
            }
        }

        ok &= Report(report, descending, "§4.3 ambientPressure strictly descending");

        // §4.4
        bool sane = true;
        for (int i = 0; i < file.Layers.Count && sane; i++)
        {
            float[] texels = file.Layers[i].Texels;
            for (int t = 0; t < texels.Length; t += PlumeFieldWriter.TexelAxes)
            {
                float density = texels[t + PlumeFieldWriter.DensityChannel];
                float temperature = texels[t + PlumeFieldWriter.TemperatureChannel];
                float mach = texels[t + PlumeFieldWriter.MachChannel];
                if (!float.IsFinite(density) || !float.IsFinite(temperature) || !float.IsFinite(mach)
                    || density < 0.0f || temperature < 0.0f)
                {
                    sane = false;
                    report.WriteLine(
                        $"  [FAIL] §4.4 layer {i} texel {t / PlumeFieldWriter.TexelAxes}: "
                        + $"rho {density}, T {temperature}, M {mach}");
                    break;
                }
            }
        }

        ok &= Report(report, sane, "§4.4 all texels finite, densityRatio >= 0, temperatureK >= 0");

        // §4.5: a single file cannot prove that two bakes agree, but re-serialising what was just parsed
        // must reproduce the same bytes.  The bake path additionally bakes every slice twice and compares.
        byte[] roundTrip = PlumeFieldWriter.Serialize(
            file.Layers,
            header.Width,
            header.Height,
            header.AxialExtentRef,
            header.RadialExtentRef);

        bool stable = roundTrip.AsSpan().SequenceEqual(bytes);
        ok &= Report(
            report,
            stable,
            "§4.5 write/read/write round-trip is byte-identical (the double bake itself is checked by the bake run)");

        PrintLayers(report, file);
        report.WriteLine(ok ? "verify  OK" : "verify  FAILED");
        return ok ? 0 : 1;
    }

    private static bool Report(TextWriter report, bool passed, string message)
    {
        report.WriteLine($"  [{(passed ? " OK " : "FAIL")}] {message}");
        return passed;
    }

    private static void PrintLayers(TextWriter report, PlumeFieldFile file)
    {
        report.WriteLine();
        report.WriteLine("  layer   ambient Pa     Pi     length m   radius m     disk m    peak T K   peak rho   max M");
        for (int i = 0; i < file.Layers.Count; i++)
        {
            PlumeLayerHeader slice = file.Layers[i].Header;
            PlumeLayerStatistics statistics = file.Layers[i].Statistics;
            double pressureRatio = slice.ExitPressure / Math.Max(slice.AmbientPressure, 1.0e-9);

            report.WriteLine(
                $"  {i,5}  {slice.AmbientPressure,10:0.###}  {pressureRatio,6:0.###}  {slice.LengthScale,9:0.###}  "
                + $"{slice.RadiusScale,9:0.####}  {slice.MachDiskPosition,8:0.###}  {statistics.PeakTemperature,9:0.#}  "
                + $"{statistics.MaximumDensityRatio,9:0.####}  {statistics.MaximumMach,6:0.##}");
        }
    }
}
