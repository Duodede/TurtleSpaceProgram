using System;

namespace ProjectTurtle.Render;

/// <summary>
///     What one engine is doing between "valves open" and "rated thrust", as the renderer and the flight model
///     both need to read it.
/// </summary>
public readonly struct EngineIgnitionState
{
    /// <summary>Propellant flow as a fraction of rated, 0..1. Drives mass flow and thrust.</summary>
    public readonly float Throttle;

    /// <summary>Chamber pressure relative to rated, 0..1.25. Drives the exit state and therefore the shape.</summary>
    public readonly float ChamberScale;

    /// <summary>
    ///     Emission gain, 0..1.5. Zero while the propellant is still cold (nothing burns yet), one at steady state,
    ///     above one during the ignition flash.
    /// </summary>
    public readonly float Combustion;

    /// <summary>
    ///     How far the starting shock has travelled down the plume, 0..1. The visible length grows with it, because
    ///     a jet that has just lit has not filled its own plume yet.
    /// </summary>
    public readonly float ShockPhase;

    public EngineIgnitionState(float throttle, float chamberScale, float combustion, float shockPhase)
    {
        Throttle = throttle;
        ChamberScale = chamberScale;
        Combustion = combustion;
        ShockPhase = shockPhase;
    }

    /// <summary>An engine that has been running long enough to be at its rated state.</summary>
    public static EngineIgnitionState Running => new(1.0f, 1.0f, 1.0f, 1.0f);
}

/// <summary>
///     The light-up transient of one rocket engine.
///     <para>
///         A pump-fed engine does not jump to full thrust. The valves open, propellant fills the lines and the
///         chamber, the igniter fires, and the chamber pressure rises to its rated value with a decaying
///         overshoot. The sequence is short - a few tenths of a second for a small engine - and it is exactly the
///         thing a viewer reads as "that engine started". Rendering the steady plume from frame zero, which is
///         what the plume used to do, throws that away.
///     </para>
///     <para>
///         Everything here is a pure function of the seconds since the valves opened: no state, no allocation, no
///         wall clock. That is what lets the smoke test step it at a fixed interval and check the shape of the
///         transient, and what lets a screenshot be taken at an exact instant.
///     </para>
///     <para>
///         The times are authored to look like a real start sequence, not measured from one: a 60 ms valve lead,
///         light-up at 60 ms, rated thrust at 250 ms, an 18 Hz chamber ring that decays in about 150 ms, and a
///         starting shock that sweeps the plume over 120 ms. Do not quote them as engine specifications.
///     </para>
///     <para>
///         The clock is the caller's. The program feeds wall-clock seconds since light-up, so the transient plays
///         at real speed; nothing in here ever scales time to make a solve cheaper.
///     </para>
/// </summary>
public static class EngineIgnition
{
    /// <summary>Valve lead: propellant fills the line before the igniter fires, seconds.</summary>
    public const float FillSeconds = 0.06f;

    /// <summary>Time from opening the valves to rated thrust, seconds.</summary>
    public const float RatedSeconds = 0.25f;

    /// <summary>How long combustion takes to reach full strength after the igniter fires, seconds.</summary>
    public const float CombustionRiseSeconds = 0.02f;

    /// <summary>Peak chamber pressure overshoot, as a fraction of rated.</summary>
    public const float Overshoot = 0.15f;

    /// <summary>Chamber pressure ring frequency after the transient, hertz.</summary>
    public const float RingFrequency = 18.0f;

    /// <summary>Ring amplitude as a fraction of rated chamber pressure.</summary>
    public const float RingAmplitude = 0.06f;

    /// <summary>Extra emission at the moment of ignition, as a fraction of the steady value.</summary>
    public const float FlashStrength = 0.9f;

    /// <summary>
    ///     Time the starting shock takes to sweep the whole plume, seconds. The transient is short on purpose: a
    ///     viewer has to see the flame reach its established length inside a second, and the display uses this same
    ///     number as the length ramp, so it is a budget rather than a suggestion.
    /// </summary>
    public const float StartupShockSeconds = 0.12f;

    /// <summary>Visible length at the instant of ignition, as a fraction of the established length.</summary>
    public const float InitialLengthFraction = 0.45f;

    /// <summary>
    ///     Visible length as a fraction of the established length, given how far the starting shock has travelled.
    ///     The solver path and the analytic shape both use this, so the two cannot disagree about how fast a flame
    ///     extends; <c>FillSeconds + StartupShockSeconds</c> is the time it takes to reach one, which is asserted
    ///     against the one second the design allows.
    /// </summary>
    public static float LengthFraction(float shockPhase)
    {
        var phase = Math.Clamp(shockPhase, 0.0f, 1.0f);
        return InitialLengthFraction + ((1.0f - InitialLengthFraction) * phase);
    }

    /// <summary>When the overshoot peaks after the valves open, seconds.</summary>
    private const float OvershootPeakSeconds = 0.10f;

    /// <summary>Decay constant of the overshoot envelope, seconds.</summary>
    private const float OvershootDecaySeconds = 0.09f;

    /// <summary>Decay constant of the chamber ring, seconds.</summary>
    private const float RingDecaySeconds = 0.09f;

    /// <summary>Decay constant of the ignition flash, seconds.</summary>
    private const float FlashDecaySeconds = 0.05f;

    /// <summary>
    ///     The whole transient at <paramref name="secondsSinceLightUp" /> seconds after the valves opened.
    ///     Negative input is before the start command and returns the cold, dark state.
    /// </summary>
    public static EngineIgnitionState Evaluate(double secondsSinceLightUp)
    {
        if (!(secondsSinceLightUp > 0.0))
            return new EngineIgnitionState(0.0f, 0.0f, 0.0f, 0.0f);

        var t = (float)secondsSinceLightUp;

        // Flow: the valves open at t = 0, so propellant is already moving during the igniter lead; rated flow
        // arrives at RatedSeconds. Monotone by construction, which the smoke test asserts: thrust must never step
        // backwards during the start.
        var throttle = SmoothStep(0.0f, RatedSeconds, t);

        // Light-up: combustion appears over a short rise after the igniter fires, and the flame flashes brighter
        // than steady state for a few tens of milliseconds as the first full propellant slug burns.
        var lit = SmoothStep(FillSeconds, FillSeconds + CombustionRiseSeconds, t);
        var sinceIgnition = MathF.Max(t - FillSeconds, 0.0f);
        var flash = lit * FlashStrength * MathF.Exp(-sinceIgnition / FlashDecaySeconds);
        var combustion = lit * (1.0f + flash);

        // Chamber pressure: rises with the flow, overshoots once shortly after light-up, and rings down to rated.
        var basePressure = SmoothStep(0.0f, RatedSeconds, t);
        var overshoot = Overshoot
            * SmoothStep(FillSeconds, OvershootPeakSeconds, t)
            * MathF.Exp(-MathF.Max(t - OvershootPeakSeconds, 0.0f) / OvershootDecaySeconds);
        var ringWindow = MathF.Max(t - RatedSeconds, 0.0f);
        var ring = 0.0f;
        if (t > RatedSeconds)
        {
            ring = RingAmplitude
                * MathF.Exp(-ringWindow / RingDecaySeconds)
                * MathF.Cos(2.0f * MathF.PI * RingFrequency * ringWindow);
        }

        var chamber = Math.Clamp(basePressure * (1.0f + overshoot + ring), 0.0f, 1.25f);

        // The starting shock: one front that runs from the nozzle to the plume tip. Before light-up it has not
        // left, and after StartupShockSeconds it is gone.
        var shock = Math.Clamp((t - FillSeconds) / StartupShockSeconds, 0.0f, 1.0f);

        return new EngineIgnitionState(throttle, chamber, combustion, shock);
    }

    /// <summary>Hermite smoothstep over [edge0, edge1]; the same curve the renderer's GLSL uses.</summary>
    private static float SmoothStep(float edge0, float edge1, float x)
    {
        var span = MathF.Max(edge1 - edge0, 1.0e-6f);
        var t = Math.Clamp((x - edge0) / span, 0.0f, 1.0f);
        return t * t * (3.0f - (2.0f * t));
    }
}
