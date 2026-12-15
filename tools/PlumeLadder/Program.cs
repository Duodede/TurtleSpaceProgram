using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Brutal.Numerics;
using ProjectTurtle.Render;

namespace ProjectTurtle.Tools.PlumeLadder;

/// <summary>
///     Generates the baked plume ladder: for every bench engine and every reference density, runs the game's solver
///     for a fixed number of steps, reads the field back and packs the five fields into one
///     <c>assets/plumes/*.plumeladder</c> file.
///     <para>
///         This is the development-time half of the pressure response. At runtime the game loads the file, samples
///         the two neighbouring reference densities and blends them; no solver runs and no frame is spent warming the
///         ladder up. Re-run this tool whenever the nozzle, the solver or the reference set changes - the engine key
///         in the file makes a stale ladder unusable instead of silently wrong.
///     </para>
///     <para>
///         The tool drives the already-built game executable rather than creating a Vulkan device of its own: the
///         solver lives inside the renderer, and <c>--plume-test --plume-focus n</c> is an exact, reproducible way to
///         ask for one engine's field.
///     </para>
/// </summary>
internal static class Program
{
    /// <summary>Format version; bump when the record layout changes.</summary>
    private const int FormatVersion = 1;

    /// <summary>Waterfall's density exponent, the axis the ladder is parameterised on.</summary>
    private const float DensityExponent = 0.5128f;

    /// <summary>Solver steps per frame the game is asked for; the warmup needs a fixed step count, not a wall time.</summary>
    private const int StepsPerFrame = 24;

    private static readonly float[] DefaultRungs = PlumeLadderKey.DefaultRungs;

    private static readonly string[] FuelTags = ["kerolox", "solid", "methalox", "hydrolox", "impingement"];

    private static int Main(string[] args)
    {
        string? exePath = null;
        string? outputDirectory = null;
        var steps = 9600;
        int[] engines = [0, 1, 2, 3, 4];
        var rungs = DefaultRungs;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--exe":
                    exePath = args[++i];
                    break;
                case "--output":
                    outputDirectory = args[++i];
                    break;
                case "--steps":
                    steps = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--engines":
                    engines = ParseInts(args[++i]);
                    break;
                case "--rungs":
                    rungs = ParseFloats(args[++i]);
                    break;
                default:
                    Console.Error.WriteLine($"unknown argument '{args[i]}'");
                    return 2;
            }
        }

        var root = FindRepositoryRoot();
        var exe = exePath ?? Path.Combine(root, "src", "ProjectTurtle", "bin", "Debug", "net10.0", "ProjectTurtle.exe");
        if (!File.Exists(exe))
        {
            Console.Error.WriteLine($"game executable not found: {exe}");
            Console.Error.WriteLine("build the solution first, or pass --exe <path>");
            return 2;
        }

        var output = outputDirectory ?? Path.Combine(root, "assets", "plumes");
        var scratch = Path.Combine(root, "_scratch", "plume-ladder");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(scratch);

        var frames = Math.Max(1, (steps + StepsPerFrame - 1) / StepsPerFrame);
        var actualSteps = frames * StepsPerFrame;
        Console.WriteLine($"plume ladder: {engines.Length} engines x {rungs.Length} rungs, {actualSteps} steps each");

        foreach (var engine in engines)
        {
            var plume = BenchEngine(engine);
            var rungDomains = new PlumeSimDomain[rungs.Length];
            var dumps = new string[rungs.Length];

            for (var r = 0; r < rungs.Length; r++)
            {
                var pressure = PressureAtDensity(rungs[r]);
                var rungPlume = plume;
                rungPlume.AtmosphericPressure = pressure;
                rungDomains[r] = PlumeSimDomain.Create(rungPlume, default);

                var dump = Path.Combine(
                    scratch,
                    $"engine{engine}-d{rungs[r].ToString("0.000", CultureInfo.InvariantCulture)}.bin"
                );
                dumps[r] = dump;

                var message = $"engine {engine} ({FuelTags[engine]}) rung d={rungs[r]:0.00} p={pressure:0.0000} atm";
                Console.WriteLine($"{message} ...");
                RunGame(exe, engine, pressure, frames, dump);
            }

            var key = PlumeLadderKey.Compute(plume, PlumeSimDomain.DefaultGridLateral, PlumeSimDomain.DefaultGridAxial, rungs);
            var path = Path.Combine(output, $"bench-{engine}-{FuelTags[engine]}.plumeladder");
            Pack(path, key, engine, plume, actualSteps, rungs, rungDomains, dumps);
            Console.WriteLine($"wrote {path} ({new FileInfo(path).Length / (1024.0 * 1024.0):0.0} MB)");
        }

        Console.WriteLine("done");
        return 0;
    }

    /// <summary>Mirrors the bench scene's engine table: four row engines plus the down-firing impingement engine.</summary>
    private static PlumeInstance BenchEngine(int index)
    {
        var fuel = index switch
        {
            1 => FuelType.Solid,
            2 => FuelType.Methalox,
            3 => FuelType.Hydrolox,
            _ => FuelType.Kerosene,
        };
        var radius = index == 4 ? 0.24f : 0.26f;
        var direction = index == 4 ? new float3(0, -1, 0) : new float3(0, 0, -1);
        return PlumeInstance.Create(fuel, float3.Zero, direction, 5.0f, radius);
    }

    /// <summary>Normalized density -> ambient pressure in atmospheres (the inverse of the runtime's d = p^0.5128).</summary>
    private static float PressureAtDensity(float density) =>
        density <= 0.0f ? 0.0f : MathF.Pow(density, 1.0f / DensityExponent);

    private static void RunGame(string exe, int engine, float pressure, int frames, string dump)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            if (TryRunGame(exe, engine, pressure, frames, dump))
                return;

            Console.Error.WriteLine($"retry {attempt}/3: engine {engine} p={pressure} (window closed early?)");
            Thread.Sleep(500);
        }

        throw new InvalidOperationException($"ladder generation aborted: engine {engine} p={pressure}");
    }

    private static bool TryRunGame(string exe, int engine, float pressure, int frames, string dump)
    {
        if (File.Exists(dump))
            File.Delete(dump);

        var start = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        start.ArgumentList.Add("--plume-test");
        start.ArgumentList.Add("--plume-bake");
        start.ArgumentList.Add("--plume-focus");
        start.ArgumentList.Add(engine.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--bench-pressure");
        start.ArgumentList.Add(pressure.ToString("0.######", CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--no-plume-ignition");
        start.ArgumentList.Add("--plume-sim-steps");
        start.ArgumentList.Add(StepsPerFrame.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--frames");
        start.ArgumentList.Add(frames.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--plume-dump");
        start.ArgumentList.Add(dump);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("failed to start the game");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode == 0 && File.Exists(dump))
            return true;

        Console.Error.WriteLine($"game failed for engine {engine} p={pressure}: exit {process.ExitCode}");
        if (!string.IsNullOrWhiteSpace(error))
            Console.Error.WriteLine(error);
        if (!string.IsNullOrWhiteSpace(output))
            Console.Error.WriteLine(output);
        return false;
    }

    /// <summary>Packs the five raw dumps into one ladder file, deflating each volume.</summary>
    private static void Pack(
        string path,
        ulong key,
        int engine,
        in PlumeInstance plume,
        int steps,
        ReadOnlySpan<float> rungs,
        ReadOnlySpan<PlumeSimDomain> domains,
        IReadOnlyList<string> dumps
    )
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII);

        writer.Write(Encoding.ASCII.GetBytes("PTLADDER"));
        writer.Write(FormatVersion);
        writer.Write(key);
        writer.Write(engine);
        writer.Write((int)plume.Fuel);
        writer.Write(plume.ExitRadius);
        writer.Write(PlumeSimDomain.DefaultGridLateral);
        writer.Write(PlumeSimDomain.DefaultGridLateral);
        writer.Write(PlumeSimDomain.DefaultGridAxial);
        writer.Write(steps);
        writer.Write(rungs.Length);

        for (var r = 0; r < rungs.Length; r++)
        {
            var (gridX, gridY, gridZ, body) = ReadDump(dumps[r]);
            var compressed = Deflate(body);

            writer.Write(rungs[r]);
            writer.Write(domains[r].AmbientDensity);
            writer.Write(domains[r].Length);
            writer.Write(domains[r].HalfWidth);
            writer.Write(domains[r].AxialClustering);
            writer.Write(gridX);
            writer.Write(gridY);
            writer.Write(gridZ);
            writer.Write(body.Length);
            writer.Write(compressed.Length);
            writer.Write(compressed);
        }
    }

    private static (int GridX, int GridY, int GridZ, byte[] Body) ReadDump(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        var gridX = reader.ReadInt32();
        var gridY = reader.ReadInt32();
        var gridZ = reader.ReadInt32();
        _ = reader.ReadInt32();

        var expected = (long)gridX * gridY * gridZ * 8L;
        var body = reader.ReadBytes((int)expected);
        if (body.Length != expected)
            throw new InvalidDataException($"{path}: expected {expected} bytes, got {body.Length}");

        return (gridX, gridY, gridZ, body);
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var deflate = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(data);

        return output.ToArray();
    }

    private static int[] ParseInts(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => int.Parse(value, CultureInfo.InvariantCulture))
            .ToArray();

    private static float[] ParseFloats(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => float.Parse(value, CultureInfo.InvariantCulture))
            .ToArray();

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ProjectTurtle.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new DirectoryNotFoundException("ProjectTurtle.sln not found above " + AppContext.BaseDirectory);
    }
}
