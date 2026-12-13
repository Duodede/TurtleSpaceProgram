using System.Globalization;
using System.Text;
using Brutal.GlfwApi;
using ProjectTurtle.Render;
using ProjectTurtle.Sim;

namespace ProjectTurtle.App;

/// <summary>
///     Turns the plume test bench from a screenshot subject into a place you can stand in: number keys start and
///     stop individual engines, and the left/right arrows sweep the bench's ambient pressure, which is the one
///     quantity that decides the shape - over-expanded jets pinch into a shock train, under-expanded ones balloon.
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
    ///     Starting ambient pressure, atmospheres. 0.35 is the bench's authored default: about 35 kPa, where the jet is
    ///     still over-expanded at the lip, but the air is thin enough that the flame spreads instead of being hammered
    ///     flat against it.
    /// </summary>
    public const float DefaultPressureAtm = 0.35f;

    /// <summary>Lowest pressure the arrows reach, atmospheres: ~30 Pa, effectively vacuum.</summary>
    public const float MinPressureAtm = 3.0e-4f;

    /// <summary>Highest pressure the arrows reach, atmospheres: ~3 atm, denser than the bench was designed for.</summary>
    public const float MaxPressureAtm = 3.0f;

    /// <summary>
    ///     How fast holding an arrow sweeps, in decades (factors of ten) per second. 0.8 crosses the bench's four
    ///     decades of pressure in about five seconds, which is slow enough to stop on a shape and fast enough not to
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

    private static readonly float LogMinPressure = MathF.Log(MinPressureAtm);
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

    /// <summary>Natural logarithm of the current pressure, the form the ramp integrates in so it is geometric.</summary>
    private float _logPressure;

    public PlumeBench(Scene scene, float pressureAtm, bool ignitionEnabled = true)
    {
        _scene = scene;
        _engines = Math.Min(scene.PlumeCount, Math.Min(Scene.MaxPlumes, EngineKeys.Length));
        _on = new bool[_engines];
        _keyWasDown = new bool[_engines];
        _ignitionEnabled = ignitionEnabled;

        for (var i = 0; i < _engines; i++)
            _on[i] = true;

        _logPressure = MathF.Log(Math.Clamp(pressureAtm, MinPressureAtm, MaxPressureAtm));
        PressureAtm = MathF.Exp(_logPressure);
    }

    /// <summary>Ambient pressure the bench is at, atmospheres. The scene's plumes carry this value.</summary>
    public float PressureAtm { get; private set; }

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

    /// <summary>One line for the window title: pressure, then every engine's key and state.</summary>
    public string StatusLine()
    {
        _status.Clear();
        _status.Append("p ")
            .Append(PressureAtm.ToString("0.###", CultureInfo.InvariantCulture))
            .Append(" atm / ")
            .Append((PressureAtm * RocketPlume.SeaLevelPressure / 1000.0f).ToString("F1", CultureInfo.InvariantCulture))
            .Append(" kPa");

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
        PressureAtm = MathF.Exp(_logPressure);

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
