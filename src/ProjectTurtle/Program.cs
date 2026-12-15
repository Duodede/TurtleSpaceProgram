// Entry point: owns the window and the frame loop. Simulation lives in ProjectTurtle.Sim,
// coordinates become render coordinates only through ProjectTurtle.Render.CameraRelative.
using System.Diagnostics;
using Brutal.GlfwApi;
using Brutal.Numerics;
using ProjectTurtle.App;
using ProjectTurtle.Render;
using ProjectTurtle.Sim;

var options = LaunchOptions.Parse(args);

if (options.Headless)
{
    RunHeadless(options);
    return;
}

if (!Glfw.Init())
    throw new InvalidOperationException("GLFW initialization failed");

try
{
    RunWindowed(options);
}
finally
{
    Glfw.Terminate();
}

// The turtle starts in a 400 km circular orbit: r = 6 771 km, v = sqrt(mu / r).
static EntityId CreateWorld(out SimWorld world)
{
    const double Radius = 6_771_000.0;

    world = new SimWorld(64);
    var speed = Math.Sqrt(SimWorld.Mu / Radius);
    return world.Spawn(new double3(Radius, 0, 0), new double3(0, speed, 0));
}

// Fixed steps, no window, no GPU: the shape every automated check runs in.
static void RunHeadless(LaunchOptions options)
{
    var turtle = CreateWorld(out var world);
    var timer = Stopwatch.StartNew();
    var allocatedAtStart = GC.GetAllocatedBytesForCurrentThread();

    var targetSteps = options.MaxFrames ?? 1000;
    for (var i = 0; i < targetSteps; i++)
        world.Step(options.FixedStepSeconds);

    var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedAtStart;
    var position = world.PositionOf(turtle);
    var radius = Math.Sqrt((position.X * position.X) + (position.Y * position.Y) + (position.Z * position.Z));

    Console.WriteLine($"headless: steps={targetSteps} simSeconds={targetSteps * options.FixedStepSeconds:F3} wall={timer.Elapsed.TotalMilliseconds:F1}ms alloc={allocated}B");
    Console.WriteLine($"orbit radius={radius:F1}m (started at 6771000m)");
}

static void RunWindowed(LaunchOptions options)
{
    // Vulkan owns the window's pixels; the window is resizable and the renderer rebuilds the swapchain.
    Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);

    using var window = Glfw.CreateWindow(new GlfwWindow.CreateInfo
    {
        Title = "ProjectTurtle",
        Size = new int2(1280, 720),
        Monitor = GlfwMonitor.Null,
        Share = null,
    });

    window.OnKey += (handle, key, _, _, _) =>
    {
        if (key == GlfwKey.Escape)
            handle.ShouldClose = true;
    };

    // Two scenes share the renderer: the asset showcase and the orbital floating-origin demo.
    Scene scene;
    TextureSource[] textures;
    OrbitScene? orbit = null;
    DemoScene? demo = null;
    PlumeBench? bench = null;

    if (options.PlumeTest)
    {
        // The bench's ambient pressure is a run-time value, not a scene constant: --bench-pressure pins it for a
        // screenshot, otherwise the arrow keys own it from the starting value.
        var benchPressure = Math.Clamp(
            options.BenchPressure ?? PlumeBench.DefaultPressureAtm,
            PlumeBench.MinPressureAtm,
            PlumeBench.MaxPressureAtm
        );

        scene = PlumeTestScene.Create(benchPressure, options.PlumeFocus);
        textures = [];
        bench = new PlumeBench(scene, benchPressure, !options.NoPlumeIgnition);
        bench.SetSweeps(options.BenchSweeps);
    }
    else if (options.Orbit)
    {
        orbit = OrbitScene.Create();
        scene = orbit.Scene;
        textures = [];
    }
    else
    {
        var content = GltfImporter.Load(AssetPaths.Resolve(Path.Combine("models", "test_cube.gltf")));
        demo = DemoScene.Create(content);
        scene = demo.Scene;
        textures = [.. content.Textures, .. demo.ExtraTextures];
    }

    // Which plume renderer draws the scene: the CLI switch wins, otherwise the scene's own authored choice, which is
    // Waterfall. The renderer reads this field every frame, so the bench's P key and this assignment write the same
    // state and switching renderers needs no restart.
    scene.Plume = options.PlumeStyle ?? PlumeStyle.Waterfall;

    // The showcase scene decides for itself; the switch is how other scenes opt in without an editor.
    if (options.PointShadow || options.PointShadowDebug)
        scene.PointShadowEnabled = true;

    if (options.PointShadowDebug)
        scene.PointShadowDebug = true;

    if (options.NoBloom)
        scene.BloomIntensity = 0;

    if (options.Exposure is { } exposure)
        scene.Exposure = exposure;

    if (options.Bloom is { } bloom)
        scene.BloomIntensity = bloom;

    if (options.NoSoftParticles)
        scene.ParticleSoftDistance = 0;

    // --no-plume-ignition is meant to be the "already at rated" A/B for the start sequence. The scene authors every
    // engine at t = 0 of its own start, so without settling them here the flag only stopped the clock and left the
    // bench dark - the opposite of the A/B it promises.
    if (options.NoPlumeIgnition)
    {
        for (var i = 0; i < scene.PlumeCount && i < Scene.MaxPlumes; i++)
        {
            var plume = scene.Plumes[i];
            plume.IgnitionTime = -1.0f;
            plume.Ignition = EngineIgnitionState.Running;
            scene.Plumes[i] = plume;
        }
    }

    // Tuning knobs for the plume: one gain on every engine's radiance, and a switch for the heat haze, so the two
    // halves of the plume look can be judged apart.
    if (options.PlumeEmission is { } plumeEmission)
    {
        for (var i = 0; i < scene.PlumeCount && i < Scene.MaxPlumes; i++)
            scene.Plumes[i].EmissionScale *= plumeEmission;
    }

    if (options.NoPlumeHaze)
    {
        for (var i = 0; i < scene.PlumeCount && i < Scene.MaxPlumes; i++)
            scene.Plumes[i].Distortion = 0.0f;
    }

    if (options.NoReflection)
        scene.PlanarReflectionEnabled = false;

    if (options.NoProbe)
        scene.ReflectionProbeEnabled = false;

    // The asset showcase is flown by hand; the orbital demo drives its own camera. Other scenes seed the fly
    // camera from their own framing, so a custom bench keeps the composition it defines.
    FlyCamera? flyCamera = null;
    if (orbit is null)
    {
        var forward = float3.Normalize(scene.Camera.Target - scene.Camera.Position);

        // The bench takes the pointer for free look. A timed run (--frames, --screenshot) is not interactive and
        // must not steal the cursor from the desktop, so capture is reserved for a run that ends when the user does.
        flyCamera = new FlyCamera(
            scene.Camera.Position,
            MathF.Atan2(forward.X, forward.Z),
            MathF.Asin(Math.Clamp(forward.Y, -1.0f, 1.0f)),
            capturePointer: bench is not null && options.MaxFrames is null
        );
    }

    var keyLight = scene.ShadowCaster ?? Light.Sun(new float3(0, -1, 0), new float3(1, 1, 1), 1);
    var solverPlume = scene.Plume == PlumeStyle.Solver;

    // Everything below the plume style switch (ladder prewarm, bake mode, the solver calibration knobs) belongs to
    // the solver path. Under the Waterfall renderer those switches have nothing to act on, so they are reported once
    // and dropped instead of quietly doing nothing (or failing) later.
    if (!solverPlume)
        WarnSolverOnlySwitches(options);

    using var renderer = new VulkanRenderer(window, scene.Meshes, textures, keyLight.Direction);

    // The ladder directory is a path, not a load: leaving it configured costs nothing and is what lets the bench's P
    // key switch to the solver later in the same run without a restart.
    renderer.PlumeLadderDirectory = AssetPaths.Resolve("plumes");

    // The solver's start-up cost is decompressing and uploading every engine's baked ladder; the Waterfall path owns
    // no volume and no compute at all, so it skips the prewarm entirely rather than paying for assets it never reads.
    if (solverPlume)
    {
        renderer.PlumeBakeMode = options.PlumeBake;
        if (!options.PlumeBake)
            renderer.PrewarmPlumeLadders(scene);

        renderer.PlumeSolverStepsOverride = options.PlumeSolverSteps;
        renderer.PlumeSimDebug = options.PlumeSimDebug;
        renderer.PlumeLocalSettleSteps = options.PlumeLocalSettle;
        renderer.PlumeRemapTestCount = options.PlumeRemapTest;
        renderer.PlumeRemapTestScale = options.PlumeRemapScale;
        renderer.PlumeLocalCfl = options.PlumeLocalCfl;
    }

    Console.WriteLine($"vulkan: {renderer.Summary}");
    Console.WriteLine(
        $"plume style: {PlumeStyleName(scene.Plume)}{(options.PlumeStyle is null ? " (scene default)" : " (--plume-style)")}"
    );

    if (flyCamera is not null)
    {
        if (bench is null)
        {
            Console.WriteLine("controls: WASD move, Space/Ctrl up-down, right mouse look, Shift fast, R reset, Esc quit");
        }
        else
        {
            Console.WriteLine("controls: WASD move, Space/Ctrl up-down, mouse look (M releases), Shift fast, R reset, Esc quit");
            Console.WriteLine("          1-5 toggle engines, left/right arrows sweep ambient pressure, P switches plume style");
        }
    }

    var turtle = CreateWorld(out var world);
    var clock = new FixedStepClock(options.FixedStepSeconds);
    var renderPositions = new float3[world.Capacity];

    // Preallocated particle scratch: the fixed-step loop sends samples here, the extract below converts them.
    var particlesEnabled = demo is not null && !options.NoParticles;
    var particleCapacity = particlesEnabled ? demo!.Particles.Capacity + demo.Dust.Capacity : 1;
    var particleSamples = new ParticleSample[particleCapacity];
    var renderParticles = new ParticleInstance[particleCapacity];

    var timer = Stopwatch.StartNew();
    var allocatedAtStart = GC.GetAllocatedBytesForCurrentThread();

    long frames = 0;
    var lastFrameTime = 0.0;
    var titleTimer = 0.0;

    while (!window.ShouldClose)
    {
        Glfw.PollEvents();

        // The swapchain is rebuilt whenever the framebuffer size changes; zero-sized frames (minimised) are ignored.
        var framebuffer = window.FramebufferSize;
        if (renderer.SwapchainOutOfDate || framebuffer.X != renderer.Width || framebuffer.Y != renderer.Height)
            renderer.Resize(framebuffer.X, framebuffer.Y);

        var now = timer.Elapsed.TotalSeconds;
        var deltaSeconds = (float)Math.Min(now - lastFrameTime, 0.1);
        lastFrameTime = now;

        // The plume solver marches simulated time, so it needs to know how much wall time this frame covers: that is
        // what keeps the flow advancing at the same rate at 30 fps and at 144 fps.
        renderer.FrameDeltaSeconds = deltaSeconds;

        // Bench input writes straight into the scene the solver is about to read: pressure, engine on/off, and the
        // numbers the title bar shows. It runs before the physics so a key press is visible in the same frame.
        bench?.Update(window, now, deltaSeconds);

        var steps = clock.Advance(timer.Elapsed.TotalSeconds);
        for (var i = 0; i < steps; i++)
        {
            world.Step(clock.StepSeconds);

            // Emitters run on the fixed clock as well, so the ember pattern is reproducible.
            if (particlesEnabled)
                demo!.StepParticles(clock.StepSeconds);
        }

        // The only world-space to render-space conversion in the program.
        var positions = world.Positions;
        var focus = world.Focus;
        for (var slot = 0; slot < positions.Length; slot++)
        {
            if (!world.IsAliveAt(slot))
                continue;

            renderPositions[slot] = CameraRelative.ToLocal(positions[slot], focus);
        }

        // Particle extraction: same focus as the rigid bodies, so both live in one coordinate frame.
        // The showcase scene is authored directly in render space (it is temporary content and has no world
        // anchor), so its particles are extracted against the origin instead of the orbital focus.
        if (particlesEnabled)
        {
            var particleFocus = orbit is null ? default(double3) : focus;
            var sampleCount = demo!.Particles.CopySamples(particleSamples);
            sampleCount += demo.Dust.CopySamples(particleSamples.AsSpan(sampleCount));

            for (var i = 0; i < sampleCount; i++)
            {
                var sample = particleSamples[i];
                renderParticles[i] = new ParticleInstance
                {
                    Position = CameraRelative.ToLocal(sample.Position, particleFocus),
                    Size = sample.Size,
                    Color = sample.Color,
                    Alpha = sample.Alpha,
                };
            }

            scene.Particles = renderParticles;
            scene.ParticleCount = sampleCount;
        }

        if (orbit is not null)
        {
            orbit.Update((float)now);
        }
        else if (flyCamera is not null)
        {
            flyCamera.Update(window, deltaSeconds);
            scene.Camera = flyCamera.Camera;
        }

        // The static camera is only for the showcase scene: the orbital and plume benches frame themselves.
        if (options.StaticCamera && orbit is null && !options.PlumeTest)
            scene.Camera = Camera.LookAt(new float3(0, 3.2f, 7), new float3(0, 0.2f, 0), 1.0f);

        // Two clocks, deliberately separate. The ignition clock is the start sequence: `--plume-ignition` freezes it
        // at an exact instant so a screenshot lands on the same moment of the transient every run. The animation
        // clock is the visible flow: it keeps running in an established engine, and `--plume-anim-time` is the only
        // way to pin it. Pinning both together (which is what the old single option did) produced screenshots of a
        // flame that was, correctly, completely still.
        ApplyPlumeIgnition(scene, now, options.PlumeIgnition, options.NoPlumeIgnition);

        // Plume animation is driven by its own clock, so freezing the transient never freezes the boil.
        scene.PlumeTime = options.PlumeAnimTime ?? (float)now;

        renderer.DrawFrame(scene);

        // Verification aid: read the exact presented pixels back once, near the end of the run.
        var captureFrame = options.MaxFrames is { } limit ? Math.Max(0, limit - 1) : 120;

        if (frames == captureFrame && options.ScreenshotPath is { } screenshotPath)
        {
            renderer.SaveLastFrame(screenshotPath);
            Console.WriteLine($"screenshot: {screenshotPath}");
        }

        if (solverPlume && scene.Plume == PlumeStyle.Solver && frames == captureFrame &&
            options.PlumeDumpPath is { } dumpPath)
        {
            renderer.DumpPlumeField(dumpPath);
            Console.WriteLine($"plume dump: {dumpPath}");
        }

        // Frame pacing in the title bar: cheap and always visible while flying around. On the bench the same line
        // carries the state the user is changing, because there is no text renderer and this is the only HUD there is.
        titleTimer += deltaSeconds;
        if (titleTimer >= 0.5)
        {
            var frameRate = frames == 0 ? 0 : 1.0 / Math.Max(deltaSeconds, 1e-6);
            Glfw.PInvoke.SetWindowTitle(
                window,
                bench is null
                    ? $"ProjectTurtle - {frameRate:F0} fps"
                    : $"Plume bench - {frameRate:F0} fps - {bench.StatusLine()}"
            );
            titleTimer = 0;
        }

        frames++;
        if (options.MaxFrames is { } max && frames >= max)
            window.ShouldClose = true;

        Thread.Sleep(1);
    }

    var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedAtStart;
    var turtleLocal = renderPositions[turtle.Index];

    Console.WriteLine($"window: frames={frames} simSteps={clock.StepCount} simSeconds={clock.StepCount * clock.StepSeconds:F3} wall={timer.Elapsed.TotalSeconds:F2}s alloc={allocated}B dropped={clock.DroppedSeconds:F3}s");
    Console.WriteLine($"turtle in render space (camera-relative, float): {turtleLocal.X:F1}, {turtleLocal.Y:F1}, {turtleLocal.Z:F1}");
}

// Advances every plume that carries a light-up time. Engines authored as "already running" (negative time) keep the
// state their scene set, which is what every scene without a start sequence relies on.
static void ApplyPlumeIgnition(Scene scene, double now, float? frozenSeconds, bool disabled)
{
    if (disabled)
        return;

    var limit = Math.Min(scene.PlumeCount, Scene.MaxPlumes);
    for (var i = 0; i < limit; i++)
    {
        var plume = scene.Plumes[i];
        if (plume.IgnitionTime < 0.0f)
            continue;

        var elapsed = frozenSeconds ?? (float)(now - plume.IgnitionTime);
        plume.Ignition = EngineIgnition.Evaluate(elapsed);
        scene.Plumes[i] = plume;
    }
}

// The lowercase name the CLI and the start-up line use, so both spell the style the same way.
static string PlumeStyleName(PlumeStyle style) => style == PlumeStyle.Solver ? "solver" : "waterfall";

// Solver-only switches have nothing to act on once the Waterfall renderer owns the plumes (it runs no compute and
// reads no volume). Naming each ignored switch beats one generic warning; this is start-up only, never per frame.
static void WarnSolverOnlySwitches(LaunchOptions options)
{
    if (options.PlumeBake)
        Console.WriteLine("warning: --plume-bake is solver-only; ignored in waterfall plume mode");

    if (options.PlumeDumpPath is not null)
        Console.WriteLine("warning: --plume-dump is solver-only; ignored in waterfall plume mode");

    if (options.PlumeLocalSettle > 0)
        Console.WriteLine("warning: --plume-local-settle is solver-only; ignored in waterfall plume mode");

    if (options.PlumeRemapTest > 0)
        Console.WriteLine("warning: --plume-remap-test is solver-only; ignored in waterfall plume mode");

    if (options.PlumeSimDebug)
        Console.WriteLine("warning: --plume-sim-debug is solver-only; ignored in waterfall plume mode");

    if (options.PlumeSolverSteps is not null)
        Console.WriteLine("warning: --plume-sim-steps is solver-only; ignored in waterfall plume mode");
}