namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Ideal-gas relations for a calorically perfect gas: the isentropic area-ratio relation, the
///     Prandtl-Meyer function, and the normal / oblique shock jumps.  All angles are radians, pressures
///     pascals, temperatures kelvin.
/// </summary>
internal static class NozzleFlow
{
    /// <summary>
    ///     Supersonic Ae/At for a given Mach number.  Same expression as the runtime plume model so the
    ///     baked field and the analytic renderer describe the same nozzle.
    /// </summary>
    public static double AreaRatioFor(double mach, double gamma)
    {
        double machSquared = mach * mach;
        double stagnationTerm = 1.0 + (0.5 * (gamma - 1.0) * machSquared);
        double exponent = (gamma + 1.0) / (2.0 * (gamma - 1.0));
        return Math.Pow((2.0 / (gamma + 1.0)) * stagnationTerm, exponent) / mach;
    }

    /// <summary>
    ///     Exit Mach number on the supersonic branch of the area-ratio relation.  Bisection is used rather
    ///     than Newton because the relation is flat for large area ratios, where a derivative-based step
    ///     overshoots; 60 halvings leave the result well below float precision.
    /// </summary>
    public static double SupersonicMachForAreaRatio(double areaRatio, double gamma)
    {
        double target = Math.Max(areaRatio, 1.0);
        double low = 1.0 + 1.0e-9;
        double high = 60.0;

        for (int i = 0; i < 80; i++)
        {
            double mid = 0.5 * (low + high);
            if (AreaRatioFor(mid, gamma) < target)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        return 0.5 * (low + high);
    }

    /// <summary>Prandtl-Meyer angle: how far the flow has turned from sonic to <paramref name="mach" />.</summary>
    public static double PrandtlMeyer(double mach, double gamma)
    {
        double machSquared = Math.Max(mach * mach, 1.000001);
        double factor = Math.Sqrt((gamma + 1.0) / (gamma - 1.0));
        double root = Math.Sqrt(((gamma - 1.0) / (gamma + 1.0)) * (machSquared - 1.0));
        return (factor * Math.Atan(root)) - Math.Atan(Math.Sqrt(machSquared - 1.0));
    }

    /// <summary>Stagnation-to-static pressure ratio p0/p for a Mach number.</summary>
    public static double StagnationPressureRatio(double mach, double gamma)
    {
        double term = 1.0 + (0.5 * (gamma - 1.0) * mach * mach);
        return Math.Pow(term, gamma / (gamma - 1.0));
    }

    /// <summary>Stagnation-to-static temperature ratio T0/T for a Mach number.</summary>
    public static double StagnationTemperatureRatio(double mach, double gamma) =>
        1.0 + (0.5 * (gamma - 1.0) * mach * mach);

    /// <summary>Mach number reached by isentropic expansion from the reservoir to pressure <paramref name="pressureRatio" /> (p0/p).</summary>
    public static double MachFromStagnationPressureRatio(double pressureRatio, double gamma)
    {
        double inner = Math.Pow(Math.Max(pressureRatio, 1.0), (gamma - 1.0) / gamma) - 1.0;
        return Math.Sqrt(Math.Max((2.0 / (gamma - 1.0)) * inner, 0.0));
    }

    /// <summary>Normal-shock static pressure ratio p2/p1 for an upstream normal Mach number.</summary>
    public static double NormalShockPressureRatio(double upstreamMach, double gamma)
    {
        double machSquared = Math.Max(upstreamMach * upstreamMach, 1.0);
        return 1.0 + ((2.0 * gamma / (gamma + 1.0)) * (machSquared - 1.0));
    }

    /// <summary>Normal-shock density ratio rho2/rho1 (the inverse of the static temperature ratio times the pressure ratio).</summary>
    public static double NormalShockDensityRatio(double upstreamMach, double gamma)
    {
        double machSquared = Math.Max(upstreamMach * upstreamMach, 1.0);
        return ((gamma + 1.0) * machSquared) / (2.0 + ((gamma - 1.0) * machSquared));
    }

    /// <summary>Normal-shock static temperature ratio T2/T1.</summary>
    public static double NormalShockTemperatureRatio(double upstreamMach, double gamma)
    {
        double pressure = NormalShockPressureRatio(upstreamMach, gamma);
        double density = NormalShockDensityRatio(upstreamMach, gamma);
        return pressure / Math.Max(density, 1.0e-6);
    }

    /// <summary>
    ///     Downstream Mach number of a normal shock.  Always subsonic, which is what makes the region
    ///     behind a Mach disk a slow hot pocket instead of another expansion.
    /// </summary>
    public static double NormalShockDownstreamMach(double upstreamMach, double gamma)
    {
        double machSquared = Math.Max(upstreamMach * upstreamMach, 1.0);
        double numerator = 1.0 + (((gamma - 1.0) * 0.5) * machSquared);
        double denominator = (gamma * machSquared) - ((gamma - 1.0) * 0.5);
        return Math.Sqrt(Math.Max(numerator / Math.Max(denominator, 1.0e-6), 0.0));
    }

    /// <summary>
    ///     Normal component of the upstream Mach number of a weak oblique shock whose static pressure ratio
    ///     is <paramref name="pressureRatio" />.  Limiting the jump to the normal component is what keeps the
    ///     reflected oblique shocks in the cell train much gentler than the normal Mach disk.
    /// </summary>
    public static double ObliqueShockNormalMach(double pressureRatio, double gamma) =>
        Math.Sqrt(Math.Max((((pressureRatio - 1.0) * (gamma + 1.0)) / (2.0 * gamma)) + 1.0, 1.0));

    /// <summary>
    ///     Flow deflection of the weak oblique shock that raises the static pressure by
    ///     <paramref name="pressureRatio" />.  Returns 0 when only a normal shock can supply that jump,
    ///     i.e. when the shock would detach.
    /// </summary>
    public static double ObliqueShockDeflection(double upstreamMach, double pressureRatio, double gamma)
    {
        double machSquared = Math.Max(upstreamMach * upstreamMach, 1.000001);
        double sinSquared = (((pressureRatio - 1.0) * (gamma + 1.0)) / (2.0 * gamma * machSquared)) + (1.0 / machSquared);
        if (sinSquared >= 1.0)
        {
            return 0.0;
        }

        double beta = Math.Asin(Math.Sqrt(Math.Max(sinSquared, 0.0)));
        double sinBeta = Math.Sin(beta);
        double cosBeta = Math.Cos(beta);
        double cosDoubleBeta = (cosBeta * cosBeta) - (sinBeta * sinBeta);

        double numerator = 2.0 * (cosBeta / Math.Max(sinBeta, 1.0e-6)) * ((machSquared * sinBeta * sinBeta) - 1.0);
        double denominator = (machSquared * (gamma + cosDoubleBeta)) + 2.0;
        return Math.Atan(Math.Max(numerator / denominator, 0.0));
    }

    /// <summary>Hermite smoothstep over [edge0, edge1], clamped outside the interval.</summary>
    public static double SmoothStep(double edge0, double edge1, double x)
    {
        double t = Math.Clamp((x - edge0) / Math.Max(edge1 - edge0, 1.0e-9), 0.0, 1.0);
        return t * t * (3.0 - (2.0 * t));
    }

    /// <summary>Linear interpolation that clamps the weight, used everywhere instead of a bare Lerp.</summary>
    public static double Mix(double a, double b, double weight) => a + ((b - a) * Math.Clamp(weight, 0.0, 1.0));
}
