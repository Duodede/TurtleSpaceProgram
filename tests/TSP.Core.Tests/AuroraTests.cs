using System;
using TSP.Core.Numerics;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

public sealed class AuroraTests
{
    [Fact]
    public void TulthProfileIsWellFormedAndOtherBodiesHaveNoAurora()
    {
        AuroraProfile p = AuroraProfile.TulthLike();
        Assert.True(p.Enabled);
        Assert.True(p.BottomAltitude >= 95_000.0);
        Assert.True(p.TopAltitude > p.BottomAltitude);
        Assert.True(p.StormTopAltitude >= p.TopAltitude);
        Assert.InRange(p.MagneticTiltDeg, 0.0, 29.9);
        Assert.InRange(p.OvalLatitude, 0.31, 0.94);
        p.Validate();

        StarSystem system = TolarSystem.Create();
        Assert.True(system.Require("tulth").Aurora.Enabled);
        Assert.False(system.Require("tunar").Aurora.Enabled);
        Assert.False(system.Require("tolar").Aurora.Enabled);
    }

    [Fact]
    public void ValidateRejectsBrokenProfiles()
    {
        Assert.Throws<InvalidOperationException>(() => new AuroraProfile { BottomAltitude = 90_000.0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuroraProfile { TopAltitude = 90_000.0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuroraProfile { StormTopAltitude = 200_000.0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuroraProfile { MagneticTiltDeg = 45.0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuroraProfile { OvalLatitude = 0.96 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuroraProfile { OvalHalfWidth = 0.001 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuroraProfile { QuietMeanSeconds = 0.0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuroraProfile { PeakMin = 0.9, PeakMax = 0.2 }.Validate());
        // Disabled profile skips validation.
        AuroraProfile.None.Validate();
    }

    [Fact]
    public void MagneticBasisIsOrthonormalAndMapsPoles()
    {
        AuroraProfile p = AuroraProfile.TulthLike();
        (Double3 north, Double3 east, Double3 forward) = AuroraGeometry.MagneticBasisBody(p);

        Assert.InRange(north.Length, 0.999999, 1.000001);
        Assert.InRange(east.Length, 0.999999, 1.000001);
        Assert.InRange(forward.Length, 0.999999, 1.000001);
        Assert.InRange(Double3.Dot(north, east), -1e-12, 1e-12);
        Assert.InRange(Double3.Dot(north, forward), -1e-12, 1e-12);
        Assert.InRange(Double3.Dot(east, forward), -1e-12, 1e-12);
        Assert.Equal(Math.Cos(p.MagneticTiltDeg * Math.PI / 180.0), Double3.Dot(north, Double3.UnitY), 12);

        Assert.Equal(1.0, AuroraGeometry.MagneticLatitudeNorm(north, p), 12);
        Assert.Equal(-1.0, AuroraGeometry.MagneticLatitudeNorm(-north, p), 12);
        Assert.Equal(0.0, AuroraGeometry.MagneticLatitudeNorm(east, p), 12);
        Assert.Equal(0.0, AuroraGeometry.MagneticLatitudeNorm(forward, p), 12);
    }

    [Fact]
    public void StormScheduleIsDeterministicBoundedAndContinuous()
    {
        AuroraProfile p = AuroraProfile.TulthLike();
        const double dt = 0.05;
        double previous = AuroraActivity.Evaluate(0.0, p);
        double maxValue = 0.0;
        double maxDelta = 0.0;
        double sum = 0.0;
        int samples = 0;
        for (double t = 0.0; t < 1400.0; t += dt)
        {
            double a = AuroraActivity.Evaluate(t, p);
            Assert.InRange(a, 0.0, 1.0);
            Assert.Equal(a, AuroraActivity.Evaluate(t, p)); // deterministic
            maxDelta = Math.Max(maxDelta, Math.Abs(a - previous));
            maxValue = Math.Max(maxValue, a);
            sum += a;
            samples++;
            previous = a;
        }

        Assert.True(maxValue > 0.6, $"storms never reach peak (max {maxValue:F3})");
        Assert.True(maxValue <= p.PeakMax + 1e-9);
        Assert.True(maxDelta < 0.02, $"schedule jumps by {maxDelta:F4} in {dt}s");
        Assert.InRange(sum / samples, 0.15, 0.75); // floor keeps it always visible, storms still peak
        Assert.True(sum / samples >= p.ActivityFloor - 1e-9, "activity never drops below the configured floor");

        // Disabled profile stays quiet.
        Assert.Equal(0.0, AuroraActivity.Evaluate(500.0, AuroraProfile.None));
    }

    [Fact]
    public void StormEnvelopeHitsConfiguredPeakAndArcFadeOpensUp()
    {
        AuroraProfile p = new()
        {
            Seed = 3,
            QuietMeanSeconds = 100.0,
            PeakMin = 0.8,
            PeakMax = 0.8,
            RampUpMin = 5.0,
            RampUpMax = 5.0,
            PeakHoldMin = 10.0,
            PeakHoldMax = 10.0,
            RampDownMin = 5.0,
            RampDownMax = 5.0,
        };
        // Find the peak plateau inside the first cycle by scanning.
        double cycle = p.QuietMeanSeconds * 1.6;
        bool foundPeak = false;
        for (double t = 0.0; t < cycle; t += 0.25)
        {
            if (Math.Abs(AuroraActivity.Evaluate(t, p) - 0.8) < 1e-9)
            {
                foundPeak = true;
                break;
            }
        }
        Assert.True(foundPeak);

        Assert.Equal(1.0, AuroraActivity.ArcFade(0.0, 0.0));
        Assert.Equal(0.0, AuroraActivity.ArcFade(0.6, 0.2));
        Assert.Equal(1.0, AuroraActivity.ArcFade(0.6, 0.8));
        Assert.True(AuroraActivity.ArcFade(0.6, 0.5) > 0.0);
    }
}
