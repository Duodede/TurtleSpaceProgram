using System;
using TSP.Core.Numerics;

namespace TSP.Core.World;

/// <summary>
///     Body-fixed geomagnetic frame shared by the extractor and the renderer: the magnetic north pole is
///     tilted away from the spin axis (+Y) by <see cref="AuroraProfile.MagneticTiltDeg" /> towards
///     <see cref="AuroraProfile.MagneticLongitudeDeg" />. The shader maps a body-fixed unit direction to
///     magnetic latitude / longitude with these three orthonormal vectors:
///     <c>latNorm = asin(dot(dir, North)) / (π/2)</c>, <c>lon = atan2(dot(dir, Forward), dot(dir, East))</c>.
/// </summary>
public static class AuroraGeometry
{
    /// <summary>Orthonormal geomagnetic basis in the body-fixed frame (north, east, forward).</summary>
    public static (Double3 North, Double3 East, Double3 Forward) MagneticBasisBody(AuroraProfile profile)
    {
        double tilt = profile.MagneticTiltDeg * Math.PI / 180.0;
        double lon = profile.MagneticLongitudeDeg * Math.PI / 180.0;
        double sinTilt = Math.Sin(tilt);
        double cosTilt = Math.Cos(tilt);
        double sinLon = Math.Sin(lon);
        double cosLon = Math.Cos(lon);

        Double3 north = new(sinTilt * cosLon, cosTilt, sinTilt * sinLon);
        // East = normalize(+Y × north); the sin(tilt) length cancels.
        Double3 east = new(sinLon, 0.0, -cosLon);
        Double3 forward = Double3.Cross(north, east);
        return (north, east, forward);
    }

    /// <summary>Normalised magnetic latitude ∈ [-1, 1] of a body-fixed unit direction (latitude / 90°).</summary>
    public static double MagneticLatitudeNorm(in Double3 bodyDir, AuroraProfile profile)
    {
        (Double3 north, _, _) = MagneticBasisBody(profile);
        return Math.Asin(Math.Clamp(Double3.Dot(bodyDir, north), -1.0, 1.0)) / (Math.PI * 0.5);
    }
}
