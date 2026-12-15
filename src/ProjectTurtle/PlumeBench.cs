using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Brutal.GlfwApi;
using ProjectTurtle.Render;
using ProjectTurtle.Sim;

namespace ProjectTurtle.App;

/// <summary>
///     Turns the plume test bench from a screenshot subject into a place you can stand in: number keys start and
///     stop individual engines, the left/right arrows sweep the bench's ambient pressure, which is the one
///     quantity that decides the shape - over-expanded jets pinch into a shock train, under-expanded ones balloon -
///     and P swaps the renderer between the layered Waterfall cones and the runtime solver.
///     <para>
///         Every value it writes lives in <see cref="Scene.Plumes" />, the same struct the solver and the volume
///         shader read, so nothing here needs the renderer to know the bench exists. Per-frame work is a handful of
///         key reads and struct writes: no allocation, no strings (the status line is only built on demand for the
///         title bar, at the display's own 2 Hz).
///     </para>
/// </summary>
internal sealed class PlumeBench
{
    /// <summary>
    ///     Starting ambient pressure, atmospheres. The bench starts at sea level: that is the reference every other
    ///     pressure is judged against, and it is the condition the arrows sweep away from.
    /// </summary>
    public const float DefaultPressureAtm = 1.0f;

    /// <summary>Lowest pressure the arrows reach, atmospheres. Zero is true vacuum, not a thin-air stand-in.</summary>
    public const float MinPressureAtm = 0.0f;

    /// <summary>Highest pressure the arrows reach, atmospheres: sea level.</summary>
    public const float MaxPressureAtm = 1.0f;

    /// <summary>
    ///     Pressure at which the logarithmic ramp meets the vacuum endpoint, atmospheres (~1 Pa). The plume model
    ///     already floors the ambient at a pascal, so below this every value is the same physical state; the ramp
    ///     snaps to exactly zero there, which is what lets the arrows and <c>--bench-pressure 0</c> reach vacuum
    ///     instead of stopping one displayed-zero above it.
    /// </summary>
    private const float VacuumPressureAtm = 1.0e-5f;

    /// <summary>
    ///     How fast holding an arrow sweeps, in decades (factors of ten) per second. 0.8 crosses the bench's five
    ///     decades of pressure in about six seconds, which is slow enough to stop on a shape and fast enough not to
    ///     feel like a chore.
    /// </summary>
    private const float DecadesPerSecond = 0.8f;

    /// <summary>Instant response to a single key press, decades, so a tap still moves the needle on a short frame.</summary>
    private const float TapDecades = 0.07f;

    /// <summary>
    ///     Time for a switched-off engine to fall to zero throttle, seconds. Long enough to read as a valve closing;
    ///     short enough that pressing a key has an obvious cause and effect.
    /// </summary>
    private const float SpoolDownSeconds = 0.45f;

    /// <summary>Engine toggle keys, in bench order. Five engines, five keys.</summary>
    private static readonly GlfwKey[] EngineKeys =
    [
        GlfwKey.Number1,
        GlfwKey.Number2,
        GlfwKey.Number3,
        GlfwKey.Number4,
        GlfwKey.Number5,
    ];

    private static readonly float LogMinPressure = MathF.Log(VacuumPressureAtm);
    private static readonly float LogMaxPressure = MathF.Log(MaxPressureAtm);
    private static readonly float Ln10 = MathF.Log(10.0f);

    private readonly Scene _scene;
    private readonly int _engines;
    private readonly bool[] _keyWasDown;
    private readonly bool[] _on;
    private readonly StringBuilder _status = new(192);

    /// <summary>
    ///     False when the bench is running with the start transient disabled (<c>--no-plume-ignition</c>); toggling an
    ///     engine on then has to set the running state itself instead of re-opening the ignition clock.
    /// </summary>
    private readonly bool _ignitionEnabled;

    private bool _leftWasDown;
    private bool _rightWasDown;
    private bool _styleKeyWasDown;

    /// <summary>Natural logarithm of the current pressure, the form the ramp integrates in so it is geometric.</summary>
    private float _logPressure;

    /// <summary>
    ///     Scripted sweeps, in order. Each one moves the ambient pressure from wherever the previous one left it to
    ///     its target over a fixed number of seconds; this is what makes a pressure transient reproducible without
    ///     a person holding a key.
    /// </summary>
    private readonly List<(float TargetAtm, float Seconds)> _sweeps = new();

    private int _sweepIndex = -1;
    private float _sweepFrom;
    private float _sweepTo;
    private float _sweepSeconds;
    private float _sweepElapsed;
    private bool _sweepActive;

    public PlumeBench(Scene scene, float pressureAtm, bool ignitionEnabled = true)
    {
        _scene = scene;
        _engines = Math.Min(scene.PlumeCount, Math.Min(Scene.MaxPlumes, EngineKeys.Length));
        _on = new bool[_engines];
        _keyWasDown = new bool[_engines];
        _ignitionEnabled = ignitionEnabled;

        for (var i = 0; i < _engines; i++)
            _on[i] = true;

        _logPressure = MathF.Log(
            MathF.Max(Math.Clamp(pressureAtm, MinPressureAtm, MaxPressureAtm), VacuumPressureAtm)
        );
        PressureAtm = PressureFromLog(_logPressure);
    }

    /// <summary>
    ///     Maps the logarithmic ramp position to the pressure the plumes actually receive. The bottom of the ramp
    ///     snaps to zero: the model floors the ambient at a pascal, so keeping the ramp above that would leave the
    ///     last decade as a thin-air case that merely displays as "0".
    /// </summary>
    private static float PressureFromLog(float logPressure) =>
        logPressure <= LogMinPressure + 1.0e-5f ? 0.0f : MathF.Exp(logPressure);

    /// <summary>Ambient pressure the bench is at, atmospheres. The scene's plumes carry this value.</summary>
    public float PressureAtm { get; private set; }

    /// <summary>
    ///     Queues scripted pressure sweeps, in order: each moves the ambient pressure to its target over the given
    ///     number of seconds. Called once at start-up, before the first frame; the bench's own keys still work and
    ///     simply move the same value.
    /// </summary>
    public void SetSweeps(IReadOnlyList<(float TargetAtm, float Seconds)> sweeps)
    {
        for (var i = 0; i < sweeps.Count; i++)
            _sweeps.Add(sweeps[i]);

        BeginNextSweep();
    }

    private void BeginNextSweep()
    {
        _sweepIndex++;
        if (_sweepIndex >= _sweeps.Count)
        {
            _sweepActive = false;
            return;
        }

        var (targetAtm, seconds) = _sweeps[_sweepIndex];
        var clamped = Math.Clamp(targetAtm, MinPressureAtm, MaxPressureAtm);

        _sweepFrom = _logPressure;
        _sweepTo = clamped <= 0.0f ? LogMinPressure : MathF.Log(clamped);
        _sweepSeconds = MathF.Max(seconds, 1.0e-4f);
        _sweepElapsed = 0.0f;
        _sweepActive = true;
    }

    public void Update(GlfwWindow window, double nowSeconds, float deltaSeconds)
    {
        // Discrete keys are edge triggered: holding a number must not toggle an engine every frame.
        for (var i = 0; i < _engines; i++)
        {
            var down = Glfw.PInvoke.GetKey(window, (int)EngineKeys[i]) == (int)GlfwKeyAction.Press;
            if (down && !_keyWasDown[i])
                SetEngine(i, !_on[i], nowSeconds);

            _keyWasDown[i] = down;
        }

        var left = Glfw.PInvoke.GetKey(window, (int)GlfwKey.Left) == (int)GlfwKeyAction.Press;
        var right = Glfw.PInvoke.GetKey(window, (int)GlfwKey.Right) == (int)GlfwKeyAction.Press;
        var direction = (right ? 1 : 0) - (left ? 1 : 0);

        // P switches which renderer owns the plumes; it is edge triggered like the number keys, and it lives in its
        // own flag because the number-key array is sized to the engine count, not to the keyboard. Only the scene's
        // style field changes: pressure, throttle and the ignition clock stay exactly where the player left them, so
        // the key is a pure A/B between the two renderers.
        var styleDown = Glfw.PInvoke.GetKey(window, (int)GlfwKey.P) == (int)GlfwKeyAction.Press;
        if (styleDown && !_styleKeyWasDown)
            _scene.Plume = _scene.Plume == PlumeStyle.Waterfall ? PlumeStyle.Solver : PlumeStyle.Waterfall;

        _styleKeyWasDown = styleDown;

        if (direction != 0)
        {
            var decades = (DecadesPerSecond * deltaSeconds) + (_leftWasDown || _rightWasDown ? 0.0f : TapDecades);
            _logPressure = Math.Clamp(
                _logPressure + (direction * decades * Ln10),
                LogMinPressure,
                LogMaxPressure
            );
            ApplyPressure();
        }

        _leftWasDown = left;
        _rightWasDown = right;

        // Scripted sweeps run after the keys so a recorded run is exactly the pressure curve the arguments describe.
        if (_sweepActive)
        {
            _sweepElapsed += deltaSeconds;
            var progress = Math.Clamp(_sweepElapsed / _sweepSeconds, 0.0f, 1.0f);
            _logPressure = _sweepFrom + ((_sweepTo - _sweepFrom) * progress);
            ApplyPressure();

            if (progress >= 1.0f)
            {
                _sweepActive = false;
                BeginNextSweep();
            }
        }

        // Spool-down. A running engine is left alone: its throttle is the authored one and its ignition state is the
        // program's, which is what keeps the start transient intact.
        for (var i = 0; i < _engines; i++)
        {
            if (_on[i])
                continue;

            var plume = _scene.Plumes[i];
            if (plume.Throttle <= 0.0f)
                continue;

            plume.Throttle = MathF.Max(plume.Throttle - (deltaSeconds / SpoolDownSeconds), 0.0f);
            _scene.Plumes[i] = plume;
        }
    }

    /// <summary>Starts or stops one engine, the action the number keys trigger.</summary>
    private void SetEngine(int index, bool on, double nowSeconds)
    {
        if ((uint)index >= (uint)_engines)
            return;

        _on[index] = on;

        var plume = _scene.Plumes[index];

        if (on)
        {
            plume.Throttle = 1.0f;
            if (_ignitionEnabled)
            {
                // Re-open the ignition clock: the engine lights with the same valve lead, flash and chamber ring as
                // it does at scene start, which is what makes a re-light read as a start rather than a fade-in.
                plume.IgnitionTime = (float)nowSeconds;
                plume.Ignition = EngineIgnition.Evaluate(0.0);
            }
            else
            {
                plume.IgnitionTime = -1.0f;
                plume.Ignition = EngineIgnitionState.Running;
            }
        }
        else
        {
            // EngineIgnition models a start, not a shutdown, and the program stops updating an engine whose ignition
            // time is negative. Freeze it at "running" and close the throttle numerically instead, so the flame
            // shortens and fades across SpoolDownSeconds rather than disappearing between two frames. Doing this
            // even for an engine that is still lighting keeps the clock from finishing a start nobody asked for.
            plume.IgnitionTime = -1.0f;
            plume.Ignition = EngineIgnitionState.Running;
        }

        _scene.Plumes[index] = plume;
    }

    /// <summary>One line for the window title: pressure, plume renderer, then every engine's key and state.</summary>
    public string StatusLine()
    {
        _status.Clear();

        // Vacuum is exactly 0, not "0.000". The last decades of the ramp need more digits than a sea-level reading,
        // otherwise the HUD would report every thin-atmosphere step as zero.
        var pressure = PressureAtm <= 0.0f
            ? "0"
            : PressureAtm.ToString(PressureAtm < 0.01f ? "0.#####" : "0.###", CultureInfo.InvariantCulture);

        _status.Append("p ")
            .Append(pressure)
            .Append(" atm / ")
            .Append((PressureAtm * RocketPlume.SeaLevelPressure / 1000.0f).ToString("F1", CultureInfo.InvariantCulture))
            .Append(" kPa")
            .Append(_scene.Plume == PlumeStyle.Waterfall ? " [waterfall]" : " [solver]");

        for (var i = 0; i < _engines; i++)
        {
            _status.Append("  ").Append(i + 1).Append(Label(i));
            _status.Append(_on[i] ? " ON" : " OFF");
        }

        return _status.ToString();
    }

    /// <summary>
    ///     Short tag for the status line. Read back from the engine itself rather than from a fixed table, so
    ///     <c>--plume-focus</c> (which leaves a single, possibly different engine in the scene) still shows the right
    ///     propellant.
    /// </summary>
    private string Label(int index)
    {
        // The down-firing engine burns the same kerosene as engine 1; tag it by its role so the two are readable.
        if (_engines == PlumeTestScene.EngineCount && index == _engines - 1)
            return "IMP";

        return _scene.Plumes[index].Fuel switch
        {
            FuelType.Kerosene => "KER",
            FuelType.Solid => "SOL",
            FuelType.Methalox => "MET",
            FuelType.Hydrolox => "HYD",
            FuelType.Hypergolic => "HYG",
            _ => "ENG",
        };
    }

    private void ApplyPressure()
    {
        PressureAtm = PressureFromLog(_logPressure);

        // The solver rebuilds each engine's box and boundary conditions from this field every frame, so writing it
        // is all that is needed for the shape (and the Mach disk, and the shock spacing) to follow the arrows.
        for (var i = 0; i < _engines; i++)
        {
            var plume = _scene.Plumes[i];
            plume.AtmosphericPressure = PressureAtm;
            _scene.Plumes[i] = plume;
        }
    }
}
