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

    /// <summary>
    ///     Renders the plume from the offline baked field instead of the runtime solver. The two paths are the A/B
    ///     baseline for every look decision, so both stay reachable from the command line.
    /// </summary>
    public bool PlumeBaked { get; private init; }

    /// <summary>Overrides the solver's per-frame step count, for profiling a fixed cost per frame.</summary>
    public int? PlumeSolverSteps { get; private init; }

    /// <summary>Prints each solver box once per boundary-condition change, for 'why is it shaped like that'.</summary>
    public bool PlumeSimDebug { get; private init; }

    /// <summary>Multiplies every engine's radiance gain, for tuning the display range.</summary>
    public float? PlumeEmission { get; private init; }

    /// <summary>Turns the plume heat haze off, so the glow can be judged on its own.</summary>
    public bool NoPlumeHaze { get; private init; }

    /// <summary>
    ///     Renders the plume from the runtime GPU solver instead of the baked field. Off by default while the
    ///     solved path is still being calibrated; the baked one stays the visual baseline.
    /// </summary>
    public bool PlumeSim { get; private init; }

    /// <summary>Writes the solved volume to a raw RGBA16F file after the last frame, for offline inspection.</summary>
    public string? PlumeDumpPath { get; private init; }

    /// <summary>Frames a single engine of the plume bench (index into the bench's engine list).</summary>
    public int? PlumeFocus { get; private init; }

    /// <summary>
    ///     Freezes every engine's light-up transient at this many seconds after its own ignition, so a screenshot
    ///     lands on an exact instant of the start sequence instead of wherever the wall clock happened to be. It
    ///     does not touch the visible-flow clock: an established flame keeps boiling under this freeze, which is
    ///     the point of <see cref="PlumeAnimTime" />.
    /// </summary>
    public float? PlumeIgnition { get; private init; }

    /// <summary>
    ///     Pins the visible-flow clock, seconds. The turbulence and the flame's meander are a function of this clock
    ///     alone, so pinning it makes two screenshots comparable. Leaving it null keeps the flame animating on the
    ///     wall clock, which is the default and what an interactive run sees.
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
        var plumeBaked = false;
        var plumeSim = false;
        int? plumeSolverSteps = null;
        var plumeSimDebug = false;
        float? plumeEmission = null;
        var noPlumeHaze = false;
        string? plumeDumpPath = null;
        int? plumeFocus = null;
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

                case "--plume-sim":
                    plumeSim = true;
                    break;

                case "--plume-baked":
                    plumeBaked = true;
                    break;

                case "--plume-sim-steps":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var simSteps) || simSteps < 0)
                        throw new ArgumentException("--plume-sim-steps expects a non-negative integer", nameof(args));

                    plumeSolverSteps = simSteps;
                    break;

                case "--plume-sim-debug":
                    plumeSimDebug = true;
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
            PlumeBaked = plumeBaked,
            PlumeSim = plumeSim,
            PlumeSolverSteps = plumeSolverSteps,
            PlumeSimDebug = plumeSimDebug,
            PlumeEmission = plumeEmission,
            NoPlumeHaze = noPlumeHaze,
            PlumeDumpPath = plumeDumpPath,
            PlumeFocus = plumeFocus,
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
