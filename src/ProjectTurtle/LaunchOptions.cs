using PlumeStyleChoice = ProjectTurtle.Render.PlumeStyle;

namespace ProjectTurtle.App;

/// <summary>Command-line switches for the executable. Anything unknown is rejected loudly.</summary>
internal sealed class LaunchOptions
{
    /// <summary>Simulate without opening a window; used by CI and by anything running on a build agent.</summary>
    public bool Headless { get; private init; }

    /// <summary>Render the orbital floating-origin demo instead of the asset showcase.</summary>
    public bool Orbit { get; private init; }

    /// <summary>Freeze the demo camera so two runs produce comparable frames.</summary>
    public bool StaticCamera { get; private init; }

    /// <summary>Turn on the point light's shadow in the asset showcase.</summary>
    public bool PointShadow { get; private init; }

    /// <summary>Paint the point light's shadow term instead of the shaded image; implies --point-shadow.</summary>
    public bool PointShadowDebug { get; private init; }

    /// <summary>Skip the demo's ember particles, for an A/B of what the particle pass costs.</summary>
    public bool NoParticles { get; private init; }

    /// <summary>Adds no bloom back in the composite pass, for an A/B of the highlight chain.</summary>
    public bool NoBloom { get; private init; }

    /// <summary>Overrides the scene exposure for tuning; null keeps what the scene authored.</summary>
    public float? Exposure { get; private init; }

    /// <summary>Overrides the bloom intensity for tuning; null keeps what the scene authored.</summary>
    public float? Bloom { get; private init; }

    /// <summary>Turns the soft-particle depth fade off, for an A/B of the particle pass.</summary>
    public bool NoSoftParticles { get; private init; }

    /// <summary>Skips the planar reflection pass, for an A/B of the mirror.</summary>
    public bool NoReflection { get; private init; }

    /// <summary>Skips the reflection probe capture, for an A/B of the local reflections.</summary>
    public bool NoProbe { get; private init; }

    /// <summary>Opens the dedicated plume test bench instead of the asset showcase.</summary>
    public bool PlumeTest { get; private init; }

    /// <summary>Overrides the solver's per-frame step count, for profiling a fixed cost per frame.</summary>
    public int? PlumeSolverSteps { get; private init; }

    /// <summary>
    ///     Which renderer draws the plumes: the layered Waterfall cones (<c>waterfall</c>) or the volume solver
    ///     (<c>solver</c>). Null leaves whatever the scene authored, which is Waterfall, so the switch only has to
    ///     exist to A/B the two paths.
    /// </summary>
    public PlumeStyleChoice? PlumeStyle { get; private init; }

    /// <summary>
    ///     Bake mode: instead of the runtime ladder, solve one field at the live pressure and expose it to
    ///     <c>--plume-dump</c>. The ladder generator drives this so every rung is a pure solve, never a blended one.
    /// </summary>
    public bool PlumeBake { get; private init; }

    /// <summary>Prints each solver box once per boundary-condition change, for 'why is it shaped like that'.</summary>
    public bool PlumeSimDebug { get; private init; }

    /// <summary>
    ///     Debug (S0 calibration): local pseudo-time steps run once on a freshly seeded field, so the pressure servo's
    ///     steady shape can be compared with the field the physical march converges to.
    /// </summary>
    public int PlumeLocalSettle { get; private init; }

    /// <summary>
    ///     Debug (S0 calibration): grow/shrink remap round trips run once on a freshly seeded field, without stepping,
    ///     to measure the trilinear transport's interpolation loss on its own.
    /// </summary>
    public int PlumeRemapTest { get; private init; }

    /// <summary>
    ///     Debug (S0 calibration): relative box change each remap round trip uses. 1.0 is the identity control.
    /// </summary>
    public float PlumeRemapScale { get; private init; } = 1.01f;

    /// <summary>Debug (S0 calibration): local CFL the pseudo-time settle uses.</summary>
    public float PlumeLocalCfl { get; private init; } = 0.70f;

    /// <summary>Multiplies every engine's radiance gain, for tuning the display range.</summary>
    public float? PlumeEmission { get; private init; }

    /// <summary>Turns the plume heat haze off, so the glow can be judged on its own.</summary>
    public bool NoPlumeHaze { get; private init; }

    /// <summary>Writes the solved volume to a raw RGBA16F file after the last frame, for offline inspection.</summary>
    public string? PlumeDumpPath { get; private init; }

    /// <summary>Frames a single engine of the plume bench (index into the bench's engine list).</summary>
    public int? PlumeFocus { get; private init; }

    /// <summary>
    ///     Ambient pressure for the plume bench, atmospheres (1 = sea level). Pins the value for a reproducible
    ///     screenshot; left null the bench starts at its authored pressure and the arrow keys sweep it live.
    /// </summary>
    public float? BenchPressure { get; private init; }

    /// <summary>
    ///     Scripted ambient-pressure sweeps for the bench, in order. Each entry is (target atmospheres, seconds); the
    ///     bench starts at <see cref="BenchPressure" /> and runs them one after another, which makes a pressure
    ///     transient reproducible with no keyboard input.
    /// </summary>
    public (float TargetAtm, float Seconds)[] BenchSweeps { get; private init; } = [];

    /// <summary>
    ///     Freezes every engine's light-up transient at this many seconds after its own ignition, so a screenshot
    ///     lands on an exact instant of the start sequence instead of wherever the wall clock happened to be. It
    ///     does not touch the visible-flow clock: an established flame keeps boiling under this freeze, which is
    ///     the point of <see cref="PlumeAnimTime" />.
    /// </summary>
    public float? PlumeIgnition { get; private init; }

    /// <summary>
    ///     Pins the visible-flow clock, seconds. The turbulence and the flame-edge motion are a function of this
    ///     clock alone, so pinning it makes two screenshots comparable. Leaving it null keeps the flame animating
    ///     on the wall clock, which is the default and what an interactive run sees.
    /// </summary>
    public float? PlumeAnimTime { get; private init; }

    /// <summary>
    ///     Runs the plume bench with every engine already lit, i.e. the pre-0009 behaviour. Kept as the A/B for
    ///     the start sequence itself.
    /// </summary>
    public bool NoPlumeIgnition { get; private init; }

    /// <summary>Writes the last rendered frame to this PNG path; null disables the readback.</summary>
    public string? ScreenshotPath { get; private init; }

    /// <summary>Close automatically after this many frames. Null runs until the user closes the window.</summary>
    public int? MaxFrames { get; private init; }

    /// <summary>Fixed simulation step. 1/120 s by default, see AGENTS.md section 5.</summary>
    public double FixedStepSeconds { get; private init; } = 1.0 / 120.0;

    public static LaunchOptions Parse(string[] args)
    {
        var headless = false;
        var orbit = false;
        var staticCamera = false;
        var pointShadow = false;
        var pointShadowDebug = false;
        var noParticles = false;
        var noBloom = false;
        var noSoftParticles = false;
        var noReflection = false;
        var noProbe = false;
        var plumeTest = false;
        int? plumeSolverSteps = null;
        PlumeStyleChoice? plumeStyle = null;
        var plumeSimDebug = false;
        var plumeBake = false;
        var plumeLocalSettle = 0;
        var plumeRemapTest = 0;
        var plumeRemapScale = 1.01f;
        var plumeLocalCfl = 0.70f;
        float? plumeEmission = null;
        var noPlumeHaze = false;
        string? plumeDumpPath = null;
        int? plumeFocus = null;
        float? benchPressure = null;
        var benchSweeps = new List<(float TargetAtm, float Seconds)>();
        float? plumeIgnition = null;
        float? plumeAnimTime = null;
        var noPlumeIgnition = false;
        string? screenshotPath = null;
        float? exposure = null;
        float? bloom = null;
        int? maxFrames = null;
        var fixedStep = 1.0 / 120.0;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--headless":
                    headless = true;
                    break;

                case "--orbit":
                    orbit = true;
                    break;

                case "--static-camera":
                    staticCamera = true;
                    break;

                case "--point-shadow":
                    pointShadow = true;
                    break;

                case "--point-shadow-debug":
                    pointShadow = true;
                    pointShadowDebug = true;
                    break;

                case "--no-particles":
                    noParticles = true;
                    break;

                case "--no-bloom":
                    noBloom = true;
                    break;

                case "--no-soft-particles":
                    noSoftParticles = true;
                    break;

                case "--no-reflection":
                    noReflection = true;
                    break;

                case "--no-probe":
                    noProbe = true;
                    break;

                case "--plume-test":
                    plumeTest = true;
                    break;

                case "--plume-dump":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                        throw new ArgumentException("--plume-dump expects a file path", nameof(args));

                    plumeDumpPath = args[++i];
                    break;

                case "--plume-bake":
                    plumeBake = true;
                    break;

                case "--plume-style":
                    if (i + 1 >= args.Length)
                        throw new ArgumentException("--plume-style expects 'waterfall' or 'solver'", nameof(args));

                    var styleName = args[++i].ToLowerInvariant();
                    plumeStyle = styleName switch
                    {
                        "waterfall" => PlumeStyleChoice.Waterfall,
                        "solver" => PlumeStyleChoice.Solver,
                        _ => throw new ArgumentException(
                            $"--plume-style expects 'waterfall' or 'solver', got '{styleName}'",
                            nameof(args)
                        ),
                    };
                    break;

                case "--plume-sim-steps":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var simSteps) || simSteps < 0)
                        throw new ArgumentException("--plume-sim-steps expects a non-negative integer", nameof(args));

                    plumeSolverSteps = simSteps;
                    break;

                case "--plume-sim-debug":
                    plumeSimDebug = true;
                    break;

                case "--plume-local-settle":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var localSettle) || localSettle < 0)
                        throw new ArgumentException("--plume-local-settle expects a non-negative integer", nameof(args));

                    plumeLocalSettle = localSettle;
                    break;

                case "--plume-remap-test":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var remapTest) || remapTest < 0)
                        throw new ArgumentException("--plume-remap-test expects a non-negative integer", nameof(args));

                    plumeRemapTest = remapTest;
                    break;

                case "--plume-remap-scale":
                    if (i + 1 >= args.Length || !float.TryParse(args[++i], out var remapScale) ||
                        remapScale <= 0 || !float.IsFinite(remapScale))
                        throw new ArgumentException("--plume-remap-scale expects a positive finite number", nameof(args));

                    plumeRemapScale = remapScale;
                    break;

                case "--plume-local-cfl":
                    if (i + 1 >= args.Length || !float.TryParse(args[++i], out var localCfl) ||
                        localCfl <= 0 || localCfl > 2 || !float.IsFinite(localCfl))
                        throw new ArgumentException("--plume-local-cfl expects a number in (0, 2]", nameof(args));

                    plumeLocalCfl = localCfl;
                    break;

                case "--plume-emission":
                    if (i + 1 >= args.Length || !float.TryParse(args[++i], out var emissionValue) ||
                        emissionValue < 0 || !float.IsFinite(emissionValue))
                        throw new ArgumentException("--plume-emission expects a non-negative finite number", nameof(args));

                    plumeEmission = emissionValue;
                    break;

                case "--no-plume-haze":
                    noPlumeHaze = true;
                    break;

                case "--plume-focus":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var focusIndex))
                        throw new ArgumentException("--plume-focus expects an engine index", nameof(args));

                    plumeFocus = focusIndex;
                    break;

                case "--bench-pressure":
                    if (i + 1 >= args.Length || !float.TryParse(args[++i], out var pressureAtm) ||
                        pressureAtm < 0 || !float.IsFinite(pressureAtm))
                        throw new ArgumentException("--bench-pressure expects atmospheres in 0..1", nameof(args));

                    benchPressure = pressureAtm;
                    break;

                case "--bench-sweep":
                    if (i + 2 >= args.Length ||
                        !float.TryParse(args[i + 1], out var sweepTarget) || sweepTarget < 0 ||
                        !float.IsFinite(sweepTarget) ||
                        !float.TryParse(args[i + 2], out var sweepSeconds) || sweepSeconds <= 0 ||
                        !float.IsFinite(sweepSeconds))
                        throw new ArgumentException("--bench-sweep expects <target atm> <seconds>", nameof(args));

                    benchSweeps.Add((sweepTarget, sweepSeconds));
                    i += 2;
                    break;

                case "--plume-ignition":
                    if (i + 1 >= args.Length || !float.TryParse(args[++i], out var ignitionSecond) ||
                        ignitionSecond < 0 || !float.IsFinite(ignitionSecond))
                        throw new ArgumentException("--plume-ignition expects seconds >= 0", nameof(args));

                    plumeIgnition = ignitionSecond;
                    break;

                case "--no-plume-ignition":
                    noPlumeIgnition = true;
                    break;

                case "--plume-anim-time":
                    if (i + 1 >= args.Length || !float.TryParse(args[++i], out var animSecond) ||
                        animSecond < 0 || !float.IsFinite(animSecond))
                        throw new ArgumentException("--plume-anim-time expects seconds >= 0", nameof(args));

                    plumeAnimTime = animSecond;
                    break;

                case "--screenshot":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                        throw new ArgumentException("--screenshot expects a file path", nameof(args));

                    screenshotPath = args[++i];
                    break;

                case "--exposure":
                    if (i + 1 >= args.Length || !float.TryParse(args[++i], out var exposureValue) ||
                        exposureValue <= 0 || !float.IsFinite(exposureValue))
                        throw new ArgumentException("--exposure expects a positive finite number", nameof(args));

                    exposure = exposureValue;
                    break;

                case "--bloom":
                    if (i + 1 >= args.Length || !float.TryParse(args[++i], out var bloomValue) ||
                        bloomValue < 0 || !float.IsFinite(bloomValue))
                        throw new ArgumentException("--bloom expects a non-negative finite number", nameof(args));

                    bloom = bloomValue;
                    break;

                case "--frames":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var frames) || frames <= 0)
                        throw new ArgumentException("--frames expects a positive integer", nameof(args));

                    maxFrames = frames;
                    break;

                case "--step":
                    if (i + 1 >= args.Length || !double.TryParse(args[++i], out var step) || step <= 0 || step > 1)
                        throw new ArgumentException("--step expects seconds in (0, 1]", nameof(args));

                    fixedStep = step;
                    break;

                default:
                    throw new ArgumentException($"Unknown argument '{args[i]}'", nameof(args));
            }
        }

        return new LaunchOptions
        {
            Headless = headless,
            Orbit = orbit,
            StaticCamera = staticCamera,
            PointShadow = pointShadow,
            PointShadowDebug = pointShadowDebug,
            NoParticles = noParticles,
            NoBloom = noBloom,
            NoSoftParticles = noSoftParticles,
            NoReflection = noReflection,
            NoProbe = noProbe,
            PlumeTest = plumeTest,
            PlumeSolverSteps = plumeSolverSteps,
            PlumeStyle = plumeStyle,
            PlumeBake = plumeBake,
            PlumeSimDebug = plumeSimDebug,
            PlumeLocalSettle = plumeLocalSettle,
            PlumeRemapTest = plumeRemapTest,
            PlumeRemapScale = plumeRemapScale,
            PlumeLocalCfl = plumeLocalCfl,
            PlumeEmission = plumeEmission,
            NoPlumeHaze = noPlumeHaze,
            PlumeDumpPath = plumeDumpPath,
            PlumeFocus = plumeFocus,
            BenchPressure = benchPressure,
            BenchSweeps = [.. benchSweeps],
            PlumeIgnition = plumeIgnition,
            PlumeAnimTime = plumeAnimTime,
            NoPlumeIgnition = noPlumeIgnition,
            ScreenshotPath = screenshotPath,
            Exposure = exposure,
            Bloom = bloom,
            MaxFrames = maxFrames,
            FixedStepSeconds = fixedStep,
        };
    }
}
