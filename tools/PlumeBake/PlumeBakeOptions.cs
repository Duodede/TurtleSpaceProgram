using System.Globalization;

namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Command-line options of the plume baker.  Every option has a default, so running the tool with no
///     arguments bakes the kerosene preset; explicit numbers override the preset they belong to, which is
///     what makes <c>--all-presets</c> with a shared <c>--grid</c> or <c>--ambient</c> work.
/// </summary>
internal sealed class PlumeBakeOptions
{
    /// <summary>Default ambient slices: sea level down to the near-vacuum backbone every engine flies through.</summary>
    public const string DefaultAmbient = "101325,30000,10000,3000,1000,300,100,1";

    /// <summary>Directory that receives the baked assets when <c>--out</c> is not given.</summary>
    public const string DefaultOutputDirectory = "assets/textures/plumes";

    /// <summary>Directory that receives the preview PNGs when <c>--preview-dir</c> is not given.</summary>
    public const string DefaultPreviewDirectory = "_scratch/plumebake";

    private const double DefaultAreaRatio = 15.0;
    private const double DefaultExitRadius = 0.28;
    private const int DefaultWidth = 256;
    private const int DefaultHeight = 128;

    private PlumeBakeOptions()
    {
    }

    /// <summary>Propellant preset selected with <c>--fuel</c>.</summary>
    public FuelPreset Preset { get; private set; } = FuelPreset.Kerosene;

    /// <summary>Chamber pressure override, pascals.</summary>
    public double? ChamberPressure { get; private set; }

    /// <summary>Chamber temperature override, kelvin.</summary>
    public double? ChamberTemperature { get; private set; }

    /// <summary>Ratio-of-specific-heats override.</summary>
    public double? Gamma { get; private set; }

    /// <summary>Specific-gas-constant override, J/(kg K).</summary>
    public double? GasConstant { get; private set; }

    /// <summary>Nozzle area ratio Ae/At.</summary>
    public double AreaRatio { get; private set; } = DefaultAreaRatio;

    /// <summary>Nozzle exit radius, metres.</summary>
    public double ExitRadius { get; private set; } = DefaultExitRadius;

    /// <summary>Ambient pressures to bake, pascals.</summary>
    public double[] AmbientPressures { get; private set; } = ParseAmbient(DefaultAmbient);

    /// <summary>Axial texels per slice.</summary>
    public int Width { get; private set; } = DefaultWidth;

    /// <summary>Radial texels per slice.</summary>
    public int Height { get; private set; } = DefaultHeight;

    /// <summary>Output file or directory given with <c>--out</c>; null means the default asset directory.</summary>
    public string? Output { get; private set; }

    /// <summary>Preview directory given with <c>--preview-dir</c>.</summary>
    public string PreviewDirectory { get; private set; } = DefaultPreviewDirectory;

    /// <summary>File to verify instead of baking.</summary>
    public string? VerifyPath { get; private set; }

    /// <summary>Bake all three presets instead of just the selected one.</summary>
    public bool AllPresets { get; private set; }

    /// <summary>True when <c>--help</c> was requested.</summary>
    public bool HelpRequested { get; private set; }

    /// <summary>The preset with the explicit overrides applied.</summary>
    public FuelPreset EffectivePreset => new(
        Preset.Name,
        ChamberPressure ?? Preset.ChamberPressure,
        ChamberTemperature ?? Preset.ChamberTemperature,
        Gamma ?? Preset.Gamma,
        GasConstant ?? Preset.GasConstant);

    /// <summary>Usage text.</summary>
    public static string Usage =>
        """
        PlumeBake - bakes axisymmetric rocket plume fields into .plumefield assets.

        Usage:
          dotnet run --project tools/PlumeBake -- [options]
          dotnet run --project tools/PlumeBake -- --verify <path>

        Options (defaults are the kerosene preset; every one is optional):
          --fuel <name>                 kerosene (also: methalox, hydrolox)
          --chamber-pressure <Pa>       from the preset (kerosene: 7.0e6)
          --chamber-temperature <K>     from the preset (kerosene: 2900)
          --gamma <ratio>               from the preset (kerosene: 1.2)
          --gas-constant <J/kgK>        from the preset (kerosene: 346.4)
          --area-ratio <Ae/At>          15           nozzle area ratio
          --exit-radius <m>             0.28         nozzle exit radius
          --ambient <Pa,Pa,...>         101325,30000,10000,3000,1000,300,100,1
          --grid <WxH>                  256x128      axial x radial texels per slice
          --out <path>                  assets/textures/plumes/<fuel>.plumefield
          --preview-dir <dir>           _scratch/plumebake
          --all-presets                 bake kerosene, methalox and hydrolox in one run
          --verify <path>               read a field back, check the format invariants, print statistics
          --help                        print this text

        Output: one .plumefield file plus one false-colour PNG per ambient slice.
        """;

    /// <summary>Parses the command line.  Returns false with a message when an option is malformed.</summary>
    public static bool TryParse(string[] args, out PlumeBakeOptions options, out string error)
    {
        options = new PlumeBakeOptions();
        error = string.Empty;

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < args.Length; i++)
        {
            string argument = args[i];
            if (argument is "--help" or "-h")
            {
                flags.Add("help");
                continue;
            }

            if (argument == "--all-presets")
            {
                flags.Add("all-presets");
                continue;
            }

            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                error = $"unexpected argument '{argument}'";
                return false;
            }

            if (i + 1 >= args.Length)
            {
                error = $"option '{argument}' needs a value";
                return false;
            }

            string key = argument[2..];
            if (!values.TryAdd(key, args[++i]))
            {
                error = $"option '{argument}' given more than once";
                return false;
            }
        }

        options.HelpRequested = flags.Contains("help");
        options.AllPresets = flags.Contains("all-presets");

        try
        {
            if (values.TryGetValue("fuel", out string? fuel))
            {
                if (!FuelPreset.TryFind(fuel, out FuelPreset preset))
                {
                    error = $"unknown fuel '{fuel}', expected one of kerosene, methalox, hydrolox";
                    return false;
                }

                options.Preset = preset;
            }

            options.ChamberPressure = OptionalNumber(values, "chamber-pressure", 1.0);
            options.ChamberTemperature = OptionalNumber(values, "chamber-temperature", 1.0);
            options.Gamma = OptionalNumber(values, "gamma", 1.0);
            options.GasConstant = OptionalNumber(values, "gas-constant", 1.0);
            options.AreaRatio = OptionalNumber(values, "area-ratio", 1.0) ?? DefaultAreaRatio;
            options.ExitRadius = OptionalNumber(values, "exit-radius", 0.0) ?? DefaultExitRadius;

            if (values.TryGetValue("ambient", out string? ambient))
            {
                options.AmbientPressures = ParseAmbient(ambient);
            }

            if (values.TryGetValue("grid", out string? grid))
            {
                if (!TryParseGrid(grid, out int width, out int height))
                {
                    error = $"grid '{grid}' is not of the form <width>x<height>, e.g. 256x128";
                    return false;
                }

                options.Width = width;
                options.Height = height;
            }

            if (values.TryGetValue("out", out string? output))
            {
                options.Output = output;
            }

            if (values.TryGetValue("preview-dir", out string? preview))
            {
                options.PreviewDirectory = preview;
            }

            if (values.TryGetValue("verify", out string? verify))
            {
                options.VerifyPath = verify;
            }

            foreach (string key in values.Keys)
            {
                if (key is not ("fuel" or "chamber-pressure" or "chamber-temperature" or "gamma" or "gas-constant"
                    or "area-ratio" or "exit-radius" or "ambient" or "grid" or "out" or "preview-dir" or "verify"))
                {
                    error = $"unknown option '--{key}'";
                    return false;
                }
            }
        }
        catch (FormatException exception)
        {
            error = exception.Message;
            return false;
        }

        return true;
    }

    private static double? OptionalNumber(Dictionary<string, string> values, string key, double minimum)
    {
        if (!values.TryGetValue(key, out string? text))
        {
            return null;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
        {
            throw new FormatException($"option '--{key}' value '{text}' is not a number");
        }

        if (!double.IsFinite(value) || value < minimum)
        {
            throw new FormatException($"option '--{key}' value {value} must be a finite number of at least {minimum}");
        }

        return value;
    }

    private static double[] ParseAmbient(string text)
    {
        string[] parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            throw new FormatException("ambient pressure list is empty");
        }

        var pressures = new double[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                throw new FormatException($"ambient pressure '{parts[i]}' is not a number");
            }

            if (!double.IsFinite(value) || value <= 0.0)
            {
                throw new FormatException($"ambient pressure {value} must be positive");
            }

            pressures[i] = value;
        }

        return pressures;
    }

    private static bool TryParseGrid(string text, out int width, out int height)
    {
        width = 0;
        height = 0;

        int separator = text.IndexOf('x', StringComparison.OrdinalIgnoreCase);
        if (separator <= 0 || separator >= text.Length - 1)
        {
            return false;
        }

        return int.TryParse(text.AsSpan(0, separator), NumberStyles.Integer, CultureInfo.InvariantCulture, out width)
            && int.TryParse(text.AsSpan(separator + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out height)
            && width >= 2
            && height >= 2;
    }
}
