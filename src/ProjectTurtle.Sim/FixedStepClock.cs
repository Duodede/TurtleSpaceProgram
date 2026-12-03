namespace ProjectTurtle.Sim;

/// <summary>
///     Turns wall-clock time into whole simulation steps. Rendering stays on the display's variable frame rate,
///     the simulation always advances in fixed increments, so results do not depend on frame pacing.
/// </summary>
public sealed class FixedStepClock
{
    /// <summary>Upper bound per frame; prevents a long stall from snowballing into thousands of steps.</summary>
    public const int MaxStepsPerAdvance = 8;

    private double _accumulator;
    private double _lastTime;

    public FixedStepClock(double stepSeconds)
    {
        if (stepSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(stepSeconds), stepSeconds, "Step must be positive");

        StepSeconds = stepSeconds;
    }

    public double StepSeconds { get; }

    public long StepCount { get; private set; }

    /// <summary>Fraction of a step not yet simulated, for render interpolation.</summary>
    public double Alpha => _accumulator / StepSeconds;

    /// <summary>Seconds of simulation that were requested but not run because of the step cap.</summary>
    public double DroppedSeconds { get; private set; }

    /// <summary>Returns how many steps to run for the elapsed wall-clock time.</summary>
    public int Advance(double nowSeconds)
    {
        if (nowSeconds < _lastTime)
            _lastTime = nowSeconds;

        _accumulator += nowSeconds - _lastTime;
        _lastTime = nowSeconds;

        var steps = 0;
        while (_accumulator >= StepSeconds && steps < MaxStepsPerAdvance)
        {
            _accumulator -= StepSeconds;
            steps++;
        }

        if (steps == MaxStepsPerAdvance && _accumulator >= StepSeconds)
        {
            var dropped = _accumulator - StepSeconds;
            _accumulator = StepSeconds;
            DroppedSeconds += dropped;
        }

        StepCount += steps;
        return steps;
    }
}
