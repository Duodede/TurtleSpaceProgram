using System;

namespace TSP.Core.World;

/// <summary>
///     Deterministic, stateless storm schedule for aurora. Time is divided into fixed cycles of
///     <c>1.6 × QuietMeanSeconds</c>; an integer hash keyed on (seed, cycle index, salt) derives the storm
///     onset inside the cycle, its ramp-up / hold / ramp-down durations and its peak height. The returned
///     intensity is a continuous function of time in [0, 1] with zero slope at every phase boundary, so any
///     jump in time (warp, load, tests) produces no discontinuity and no state has to be kept.
///     See docs/aurora/0001-aurora-system-plan.md §4.3.
/// </summary>
public static class AuroraActivity
{
    private const int SaltOnset = 0;
    private const int SaltRampUpDuration = 1;
    private const int SaltHoldDuration = 2;
    private const int SaltRampDownDuration = 3;
    private const int SaltPeak = 4;

    /// <summary>
    ///     Storm intensity 0..1 at time <paramref name="seconds" /> for <paramref name="profile" />. The storm
    ///     envelope is clamped from below by <see cref="AuroraProfile.ActivityFloor" /> so the aurora never fully
    ///     disappears unless the floor is set to zero; a disabled profile always returns 0.
    /// </summary>
    public static double Evaluate(double seconds, AuroraProfile profile)
    {
        if (!profile.Enabled || !double.IsFinite(seconds))
            return 0.0;
        double floor = profile.ActivityFloor;
        double t = Math.Max(seconds, 0.0);
        double cycle = Math.Max(profile.QuietMeanSeconds * 1.6, 16.0);
        double cycleIndex = Math.Floor(t / cycle);
        double tau = t - (cycleIndex * cycle);
        long k = (long)cycleIndex;

        double onset = Hash01(profile.Seed, k, SaltOnset) * 0.55 * cycle;
        if (tau <= onset)
            return floor;

        double up = Lerp(profile.RampUpMin, profile.RampUpMax, Hash01(profile.Seed, k, SaltRampUpDuration));
        double hold = Lerp(profile.PeakHoldMin, profile.PeakHoldMax, Hash01(profile.Seed, k, SaltHoldDuration));
        double down = Lerp(profile.RampDownMin, profile.RampDownMax, Hash01(profile.Seed, k, SaltRampDownDuration));
        double peak = Lerp(profile.PeakMin, profile.PeakMax, Hash01(profile.Seed, k, SaltPeak));
        double u = tau - onset;

        if (u < up)
            return Math.Max(floor, peak * SmoothStep01(u / Math.Max(up, 1.0e-6)));
        u -= up;
        if (u < hold)
            return peak;
        u -= hold;
        if (u < down)
            return Math.Max(floor, peak * (1.0 - SmoothStep01(u / Math.Max(down, 1.0e-6))));
        return floor;
    }

    /// <summary>
    ///     0..1 fade-in weight for an optional arc that appears once the storm intensity passes
    ///     <paramref name="threshold" />. A threshold at or below zero means the arc is always visible.
    /// </summary>
    public static double ArcFade(double threshold, double activity)
    {
        if (threshold <= 0.0005)
            return 1.0;
        double u = Math.Clamp((activity - (threshold - 0.15)) / 0.15, 0.0, 1.0);
        return u * u * (3.0 - (2.0 * u));
    }

    private static double Lerp(double a, double b, double u) => a + ((b - a) * u);

    private static double SmoothStep01(double x)
    {
        double u = Math.Clamp(x, 0.0, 1.0);
        return u * u * (3.0 - (2.0 * u));
    }

    private static double Hash01(int seed, long index, int salt)
    {
        unchecked
        {
            ulong h = (ulong)(uint)seed * 0x9E3779B97F4A7C15UL;
            h ^= (ulong)index * 0xBF58476D1CE4E5B9UL;
            h ^= (ulong)(uint)salt * 0x94D049BB133111EBUL;
            h ^= h >> 30;
            h *= 0xBF58476D1CE4E5B9UL;
            h ^= h >> 27;
            h *= 0x94D049BB133111EBUL;
            h ^= h >> 31;
            return (h >> 11) * (1.0 / 9007199254740992.0);
        }
    }
}
