using System.Globalization;
using System.Security.Cryptography;

namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Bakes one or three presets: builds the slice models, samples every texel, checks that a second bake
///     reproduces the same bytes, writes the asset and the previews, and prints the report table.
/// </summary>
internal static class BakeRunner
{
    /// <summary>Bakes what the options ask for and returns a process exit code.</summary>
    public static int Run(PlumeBakeOptions options)
    {
        IReadOnlyList<FuelPreset> presets = options.AllPresets ? FuelPreset.All : [options.Preset];
        string previewDirectory = RepositoryRoot.Resolve(options.PreviewDirectory);
        Directory.CreateDirectory(previewDirectory);

        foreach (FuelPreset preset in presets)
        {
            BakePreset(options, preset, previewDirectory);
        }

        return 0;
    }

    private static void BakePreset(PlumeBakeOptions options, FuelPreset preset, string previewDirectory)
    {
        FuelPreset effective = new(
            preset.Name,
            options.ChamberPressure ?? preset.ChamberPressure,
            options.ChamberTemperature ?? preset.ChamberTemperature,
            options.Gamma ?? preset.Gamma,
            options.GasConstant ?? preset.GasConstant);

        NozzleState nozzle = NozzleState.Compute(effective, options.AreaRatio, options.ExitRadius);
        double[] ambient = SortAmbientDescending(options.AmbientPressures);

        var models = new PlumeLayerModel[ambient.Length];
        for (int i = 0; i < ambient.Length; i++)
        {
            models[i] = PlumeLayerModel.Create(nozzle, ambient[i]);
        }

        // Bake twice from scratch and compare the bytes: this is the determinism guarantee the format's §4.5
        // invariant asks for, and it is cheap enough to run on every bake.
        List<PlumeLayer> layers = BakeLayers(models, options.Width, options.Height);
        byte[] first = Serialize(layers, options.Width, options.Height);

        List<PlumeLayer> repeat = BakeLayers(models, options.Width, options.Height);
        byte[] second = Serialize(repeat, options.Width, options.Height);
        bool deterministic = first.AsSpan().SequenceEqual(second.AsSpan());

        string outputPath = ResolveOutputPath(options, effective.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
        File.WriteAllBytes(outputPath, first);

        var previewPaths = new List<string>(layers.Count);
        foreach (PlumeLayer layer in layers)
        {
            previewPaths.Add(PlumePreview.Write(previewDirectory, effective.Name, layer, options.Width, options.Height));
        }

        PrintPreset(nozzle, options, layers, outputPath, first, deterministic, previewPaths);
    }

    private static List<PlumeLayer> BakeLayers(PlumeLayerModel[] models, int width, int height)
    {
        var layers = new List<PlumeLayer>(models.Length);
        foreach (PlumeLayerModel model in models)
        {
            layers.Add(BakeLayer(model, width, height));
        }

        return layers;
    }

    private static PlumeLayer BakeLayer(PlumeLayerModel model, int width, int height)
    {
        var texels = new float[width * height * PlumeFieldWriter.TexelAxes];
        var sampler = new PlumeFieldSampler(model);

        for (int y = 0; y < height; y++)
        {
            // Row 0 is the axis and the axial station 0 is the nozzle exit plane, exactly as the format
            // prescribes for the sampling mapping.
            double radius = ((y + 0.5) / height) * model.RadiusScale;
            for (int x = 0; x < width; x++)
            {
                double axial = ((x + 0.5) / width) * model.LengthScale;
                sampler.Sample(axial, radius, out double densityRatio, out double temperature, out double mach);

                int index = ((y * width) + x) * PlumeFieldWriter.TexelAxes;
                texels[index + PlumeFieldWriter.DensityChannel] = (float)densityRatio;
                texels[index + PlumeFieldWriter.TemperatureChannel] = (float)temperature;
                texels[index + PlumeFieldWriter.MachChannel] = (float)mach;
                texels[index + PlumeFieldWriter.ReservedChannel] = 0.0f;
            }
        }

        var header = new PlumeLayerHeader
        {
            AmbientPressure = (float)model.AmbientPressure,
            AmbientDensity = (float)model.AmbientDensity,
            ExitPressure = (float)model.Nozzle.ExitPressure,
            ExitRadius = (float)model.Nozzle.ExitRadius,
            ExitVelocity = (float)model.Nozzle.ExitVelocity,
            ExitTemperature = (float)model.Nozzle.ExitTemperature,
            LengthScale = (float)model.LengthScale,
            RadiusScale = (float)model.RadiusScale,
            MachDiskPosition = (float)model.MachDiskPosition,
            MachDiskRadius = (float)model.MachDiskRadius,
            Gamma = (float)model.Nozzle.Gamma,
        };

        PlumeLayerStatistics statistics = PlumeLayerStatistics.Gather(texels, width, height, model.LengthScale, model.RadiusScale);
        return new PlumeLayer(model, header, texels, statistics);
    }

    private static byte[] Serialize(List<PlumeLayer> layers, int width, int height)
    {
        float axialExtent = 0.0f;
        float radialExtent = 0.0f;
        foreach (PlumeLayer layer in layers)
        {
            axialExtent = Math.Max(axialExtent, layer.Header.LengthScale);
            radialExtent = Math.Max(radialExtent, layer.Header.RadiusScale);
        }

        return PlumeFieldWriter.Serialize(layers, width, height, axialExtent, radialExtent);
    }

    private static double[] SortAmbientDescending(double[] pressures)
    {
        var sorted = (double[])pressures.Clone();
        Array.Sort(sorted);
        Array.Reverse(sorted);

        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i] == sorted[i - 1])
            {
                throw new InvalidOperationException(
                    $"ambient pressure {sorted[i]:0.###} Pa appears more than once; the format requires strictly descending slices");
            }
        }

        return sorted;
    }

    private static string ResolveOutputPath(PlumeBakeOptions options, string fuelName)
    {
        if (options.Output is { } output)
        {
            string full = RepositoryRoot.Resolve(output);
            if (!options.AllPresets)
            {
                return full;
            }

            // With --all-presets the asset name has to carry the fuel, so --out names the directory.
            string directory = Path.HasExtension(full) ? Path.GetDirectoryName(full) ?? full : full;
            return Path.Combine(directory, fuelName + ".plumefield");
        }

        return Path.Combine(RepositoryRoot.Find(), PlumeBakeOptions.DefaultOutputDirectory, fuelName + ".plumefield");
    }

    private static void PrintPreset(
        NozzleState nozzle,
        PlumeBakeOptions options,
        List<PlumeLayer> layers,
        string outputPath,
        byte[] bytes,
        bool deterministic,
        List<string> previewPaths)
    {
        var report = Console.Out;
        report.WriteLine();
        report.WriteLine($"plumebake  {nozzle.Preset.Name}");
        report.WriteLine(
            $"  chamber  {nozzle.ChamberPressure:0.###e+0} Pa / {nozzle.ChamberTemperature:0.#} K, "
            + $"gamma {nozzle.Gamma:0.###}, R {nozzle.GasConstant:0.#} J/(kg K), area ratio {nozzle.AreaRatio:0.###}, "
            + $"exit radius {nozzle.ExitRadius:0.###} m");
        report.WriteLine(
            $"  exit     M {nozzle.ExitMach:0.###}, p {nozzle.ExitPressure:0.###e+0} Pa, T {nozzle.ExitTemperature:0.#} K, "
            + $"rho {nozzle.ExitDensity:0.#####} kg/m3, u {nozzle.ExitVelocity:0.#} m/s, mdot {nozzle.MassFlow:0.##} kg/s");
        report.WriteLine($"  grid     {options.Width}x{options.Height} axial x radial, {layers.Count} slices");

        report.WriteLine();
        report.WriteLine(
            "    #  ambient Pa      Pi  regime  cells   disk m    peak T K   peak T m   visible m   window m   radius m");
        for (int i = 0; i < layers.Count; i++)
        {
            PlumeLayerModel model = layers[i].Model!;
            PlumeLayerStatistics statistics = layers[i].Statistics;
            string regime = model.PressureRatio > 1.0 ? "under" : model.PressureRatio < 1.0 ? "over" : "match";

            report.WriteLine(
                $"  {i,3}  {model.AmbientPressure,10:0.###}  {model.PressureRatio,7:0.###}  {regime,-5}  {model.CellCount,5}  "
                + $"{(model.HasMachDisk ? model.MachDiskPosition.ToString("0.###", CultureInfo.InvariantCulture) : "-"),7}  "
                + $"{statistics.PeakTemperature,9:0.#}  {statistics.PeakTemperatureX,9:0.###}  {model.VisibleLength,10:0.###}  "
                + $"{model.LengthScale,10:0.###}  {model.RadiusScale,9:0.####}");
        }

        report.WriteLine();
        report.WriteLine($"  asset    {outputPath}  {bytes.Length} B ({bytes.Length / (1024.0 * 1024.0):0.##} MiB)");
        report.WriteLine($"  sha256   {Convert.ToHexStringLower(SHA256.HashData(bytes))}");
        report.WriteLine(
            deterministic
                ? "  determinism  OK, two independent bakes produced identical bytes"
                : "  determinism  FAILED, two independent bakes differ");
        report.WriteLine($"  previews {previewPaths.Count} PNG under {Path.GetDirectoryName(previewPaths[0])}");

        if (!deterministic)
        {
            throw new InvalidOperationException($"{nozzle.Preset.Name}: two bakes with identical inputs differ, determinism broken");
        }
    }
}
