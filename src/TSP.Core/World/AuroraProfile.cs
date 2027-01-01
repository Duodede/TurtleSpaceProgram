using System;
using TSP.Core.Numerics;

namespace TSP.Core.World;

/// <summary>
///     Per-body aurora configuration. Attached to a <see cref="CelestialBody" /> next to its atmosphere and
///     cloud profile (<see cref="AuroraProfile.None" /> disables aurora for that body — no aurora volume is
///     submitted and the renderer does no work at all). The values describe an auroral oval around a tilted
///     geomagnetic axis, the altitude range of the emitting shell above the reference sphere (the terrain mean
///     radius, i.e. sea level), the altitude colour ramp and a deterministic storm schedule; the renderer only
///     ever sees the per-frame <c>Scene.AuroraVolume</c> derived from it, never this class.
///     See docs/aurora/0001-aurora-system-plan.md §4.
/// </summary>
public sealed class AuroraProfile
{
    /// <summary>Airless / unconfigured bodies: never submit an aurora volume.</summary>
    public static readonly AuroraProfile None = new() { Enabled = false };

    /// <summary>False for <see cref="None" />; the extractor skips disabled profiles.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Deterministic seed for the storm schedule and the shader noise offsets.</summary>
    public int Seed { get; init; } = 1;

    /// <summary>Tilt of the geomagnetic north pole from the spin axis (+Y), degrees. Must stay below 30°.</summary>
    public double MagneticTiltDeg { get; init; } = 9.5;

    /// <summary>Body-fixed longitude (around +Y, degrees) of the geomagnetic north pole tilt direction.</summary>
    public double MagneticLongitudeDeg { get; init; } = 72.0;

    /// <summary>Centre of the main oval in normalised magnetic latitude (latitude / 90°; 0.72 ≈ 65°).</summary>
    public double OvalLatitude { get; init; } = 0.72;

    /// <summary>Half width of the main oval in normalised magnetic latitude (0.030 ≈ 2.7°; storm widens it).</summary>
    public double OvalHalfWidth { get; init; } = 0.030;

    /// <summary>How far the oval centre moves towards the equator during a full storm (normalised latitude).</summary>
    public double StormEquatorwardShift { get; init; } = 0.09;

    /// <summary>Fractional widening of the oval half width during a full storm (0.45 = +45%).</summary>
    public double StormWiden { get; init; } = 0.45;

    /// <summary>Amplitude of the curtain folds in normalised latitude.</summary>
    public double FoldStrength { get; init; } = 0.22;

    /// <summary>Bottom of the emitting shell above the reference sphere (m). Must stay above the 90 km atmosphere top.</summary>
    public double BottomAltitude { get; init; } = 100_000.0;

    /// <summary>Top of the emitting shell in quiet conditions (m).</summary>
    public double TopAltitude { get; init; } = 340_000.0;

    /// <summary>Top of the emitting shell at a full storm (m).</summary>
    public double StormTopAltitude { get; init; } = 460_000.0;

    /// <summary>Low-altitude colour (linear): atomic oxygen green 557.7 nm.</summary>
    public Float3 ColorLow { get; init; } = new(0.18f, 1.00f, 0.42f);

    /// <summary>Mid-altitude colour (linear): ionised nitrogen blue-violet 427.8 nm.</summary>
    public Float3 ColorMid { get; init; } = new(0.32f, 0.28f, 0.95f);

    /// <summary>High-altitude colour (linear): atomic oxygen red 630.0 nm (pink/red tops).</summary>
    public Float3 ColorHigh { get; init; } = new(1.00f, 0.28f, 0.38f);

    /// <summary>HDR emission gain of the aurora pass (multiplies the accumulated emission).</summary>
    /// <summary>HDR emission gain of the aurora pass (multiplies the accumulated emission); 1.5 = natural look.</summary>
    public double Brightness { get; init; } = 1.5;

    /// <summary>
    ///     0..1 daytime wash-out: 0 leaves the aurora untouched, 1 removes it on the day side completely. The
    ///     shader keeps a tiny (1 − DaylightFade) remainder so the terminator transition stays continuous.
    /// </summary>
    public double DaylightFade { get; init; } = 0.95;

    /// <summary>Relative variation of the oval half width along the oval (0..3).</summary>
    public double WidthVariance { get; init; } = 1.0;

    /// <summary>How much the curtain widens towards its top (multiplies the half width by 1 + TopSpread·h01²).</summary>
    public double TopSpread { get; init; } = 1.1;

    /// <summary>Raggedness of the curtain top: local top height varies between (1 − HeightVariance) and 1.</summary>
    public double HeightVariance { get; init; } = 0.72;

    /// <summary>Softness of the bottom edge as a fraction of the local curtain height (0.02..0.3).</summary>
    public double BottomSoftness { get; init; } = 0.14;

    /// <summary>Horizontal frequency of the vertical ray striations (higher = finer rays).</summary>
    public double RayScale { get; init; } = 4.5;

    /// <summary>Threshold of the ray pattern (0 = everything glows, 0.6 = only the brightest rays).</summary>
    public double RayThreshold { get; init; } = 0.40;

    /// <summary>Contrast of the ray pattern once above threshold (higher = crisper rays).</summary>
    public double RayGain { get; init; } = 4.6;

    /// <summary>How much the rays narrow / taper towards the top (0..1).</summary>
    public double RayTaper { get; init; } = 0.45;

    /// <summary>Slow animation phase speed of the meander / fold noise (tile units per second).</summary>
    public double AnimSpeed { get; init; } = 0.16;

    /// <summary>Fast animation phase speed of the ray flicker (tile units per second).</summary>
    public double FastAnimSpeed { get; init; } = 0.28;

    /// <summary>Mean quiet interval before a storm (seconds). The storm cycle length is 1.6 × this value.</summary>
    public double QuietMeanSeconds { get; init; } = 420.0;

    /// <summary>
    ///     Activity floor returned between storms (0..1, must stay below <see cref="PeakMin" />). The storm envelope
    ///     is <c>max(ActivityFloor, storm(t))</c>, so even at the quietest instant the base glow, the storm-shifted
    ///     oval and the second arc (threshold below the floor) stay on screen — for development the aurora is always
    ///     visible; lower this value later to get real dark gaps.
    /// </summary>
    public double ActivityFloor { get; init; } = 0.15;

    /// <summary>Minimum storm peak intensity (0..1).</summary>
    public double PeakMin { get; init; } = 0.65;

    /// <summary>Maximum storm peak intensity (0..1).</summary>
    public double PeakMax { get; init; } = 1.0;

    /// <summary>Storm ramp-up duration range (seconds).</summary>
    public double RampUpMin { get; init; } = 4.0;
    public double RampUpMax { get; init; } = 12.0;

    /// <summary>Storm peak hold duration range (seconds).</summary>
    public double PeakHoldMin { get; init; } = 25.0;
    public double PeakHoldMax { get; init; } = 45.0;

    /// <summary>Storm ramp-down duration range (seconds).</summary>
    public double RampDownMin { get; init; } = 8.0;
    public double RampDownMax { get; init; } = 20.0;

    /// <summary>Activity threshold at which the second arc fades in (see AuroraActivity.ArcFade).</summary>
    public double Arc2Threshold { get; init; } = 0.35;

    /// <summary>Activity threshold at which the third arc fades in.</summary>
    public double Arc3Threshold { get; init; } = 0.60;

    /// <summary>
    ///     Default profile for the home planet Tulth: a tilted geomagnetic axis, a 65° main oval over a
    ///     100–340 km shell (storm top 460 km), all three colour bands visible, and natural storm rhythm since
    ///     2027-01-01 (quiet mean 420 s → ~11-minute cycle, 25–45 s peaks; floor 0.15 keeps a faint single-arc
    ///     base glow so the sky never goes completely dark, while the second/third arcs only open in storms).
    ///     For reproducible screenshots use `--aurora-view …, --aurora-activity 0.85`.
    /// </summary>
    public static AuroraProfile TulthLike() => new()
    {
        Seed = 7,
    };

    /// <summary>Throws when the altitudes, geomagnetic tilt, oval or storm schedule are unusable.</summary>
    public void Validate()
    {
        if (!Enabled)
            return;

        if (BottomAltitude < 95_000.0)
            throw new InvalidOperationException(
                $"AuroraProfile bottom ({BottomAltitude} m) must stay above the 90 km atmosphere top (>= 95 km).");
        if (TopAltitude <= BottomAltitude)
            throw new InvalidOperationException(
                $"AuroraProfile needs BottomAltitude < TopAltitude (got {BottomAltitude} .. {TopAltitude}).");
        if (StormTopAltitude < TopAltitude)
            throw new InvalidOperationException(
                $"AuroraProfile StormTopAltitude ({StormTopAltitude} m) must be >= TopAltitude ({TopAltitude} m).");
        if (MagneticTiltDeg < 0.0 || MagneticTiltDeg >= 30.0)
            throw new InvalidOperationException($"AuroraProfile MagneticTiltDeg {MagneticTiltDeg} is out of range [0, 30).");
        if (OvalLatitude <= 0.3 || OvalLatitude >= 0.95)
            throw new InvalidOperationException($"AuroraProfile OvalLatitude {OvalLatitude} is out of range (0.3, 0.95).");
        if (OvalHalfWidth <= 0.005 || OvalHalfWidth >= 0.3)
            throw new InvalidOperationException($"AuroraProfile OvalHalfWidth {OvalHalfWidth} is out of range (0.005, 0.3).");
        if (Brightness < 0.0 || DaylightFade < 0.0 || DaylightFade > 1.0)
            throw new InvalidOperationException($"AuroraProfile Brightness / DaylightFade out of range.");
        if (QuietMeanSeconds <= 0.0 || PeakMin < 0.0 || PeakMax > 1.0 || PeakMin > PeakMax)
            throw new InvalidOperationException($"AuroraProfile storm schedule is invalid (quiet {QuietMeanSeconds}, peak {PeakMin}..{PeakMax}).");
        if (ActivityFloor < 0.0 || ActivityFloor > 1.0 || ActivityFloor >= PeakMin)
            throw new InvalidOperationException($"AuroraProfile ActivityFloor {ActivityFloor} must be in [0, PeakMin).");
        if (RampUpMin < 0.0 || RampUpMax < RampUpMin || PeakHoldMin < 0.0 || PeakHoldMax < PeakHoldMin
            || RampDownMin < 0.0 || RampDownMax < RampDownMin)
            throw new InvalidOperationException("AuroraProfile storm phase durations are invalid (Min must be >= 0 and <= Max).");
    }
}
