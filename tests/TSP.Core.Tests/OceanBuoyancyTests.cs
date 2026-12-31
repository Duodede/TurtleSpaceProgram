using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.Water;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>CPU wave query + splashdown buoyancy (no GPU): the sea query matches the shared spectrum and a
/// dropped default rocket enters the water, floats near the surface and keeps radiating splashdown once.</summary>
public sealed class OceanBuoyancyTests
{
    [Fact]
    public void SeaQuery_DeepOcean_HasWaterAndUnitNormal_AndLandHasNone()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        TerrainSurface ocean = FlatSurface(tulth.Radius, rawFill: 0, seaLevel: 0.5);
        TerrainSurface land = FlatSurface(tulth.Radius, rawFill: 255, seaLevel: 0.5);

        SeaState sea = OceanSurface.Sample(ocean, tulth, Double3.UnitX, 3.0);
        Assert.True(sea.HasWater);
        Assert.InRange(sea.Shoal, 0.99, 1.0);
        Assert.InRange(sea.SurfaceRadius - tulth.Radius, -4.0, 4.0);
        Assert.InRange(sea.Normal.Length, 0.999, 1.001);

        SeaState dry = OceanSurface.Sample(land, tulth, Double3.UnitX, 3.0);
        Assert.False(dry.HasWater);
    }

    [Fact]
    public void DroppedRocket_SplashesOnce_FloatsAndStaysNearTheSurface()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        TerrainSurface ocean = FlatSurface(tulth.Radius, rawFill: 0, seaLevel: 0.5);
        VesselAssembly assembly = VesselAssembly.Default();
        var vessel = new Vessel(
            "probe", "Probe", tulth,
            new Orbit(new OrbitalElements(tulth.Radius + 100.0, 0.0, 0.0, 0.0, 0.0, 0.0), tulth.GravitationalParameter),
            assembly, assembly.PropellantCapacity)
        {
            AttitudePhysicsEnabled = true,
        };
        vessel.AttachSurface(ocean);

        Double3 startPos = Double3.UnitX * (tulth.Radius + 20.0);
        Double3 startVel = tulth.SurfaceVelocityAt(startPos);
        vessel.SetStateForTest(startPos, startVel, Quat.FromToRotation(Double3.UnitY, Double3.UnitX));

        BepuContactWorld? solver = null;
        double time = 0.0;
        int entries = 0;
        double maxImmersion = 0.0;
        for (int frame = 0; frame < 60 * 10; frame++)
        {
            time += 1.0 / 60.0;
            vessel.SyncTo(system, time);
            if (vessel.ConsumeWaterEntry(out WaterEntryInfo entry) && entry.ImpactSpeed > 1.0)
                entries++;
            if (solver is null && vessel.IsInWater)
            {
                solver = new BepuContactWorld(ocean, assembly, vessel.PropellantMass);
                Double3 pos = vessel.PositionAt(time);
                Double3 bodyPos = vessel.Body.WorldToBody(pos, time);
                Double3 bodyVel = vessel.Body.WorldToBody(
                    vessel.StateAt(time).Velocity - vessel.Body.SurfaceVelocityAt(pos), time);
                Quat bodyOrient = vessel.Body.WorldOrientationToBody(vessel.Attitude.Orientation, time);
                solver.Rebuild(vessel.Body.DirectionToBody(pos.Normalized, time), vessel.MassProperties,
                    bodyPos, bodyOrient, bodyVel);
                vessel.ContactSolver = solver;
            }

            if (solver is not null)
            {
                maxImmersion = Math.Max(maxImmersion, vessel.WaterImmersion);
                if (time > 8.0 && vessel.IsOnSurface == false)
                {
                    Assert.True(vessel.IsInWater, $"t={time:F2}: rocket left the water while floating");
                    Assert.InRange(vessel.PositionAt(time).Length - tulth.Radius, -6.0, 6.0);
                }
            }
        }

        Assert.NotNull(solver);
        Assert.Equal(1, entries);
        Assert.True(maxImmersion > 0.15, $"max immersion {maxImmersion:F2} too small");
        Assert.True(vessel.IsInWater);
    }

    private static TerrainSurface FlatSurface(double radius, int rawFill, double seaLevel)
    {
        const int size = 16;
        var pixels = new byte[size * size * 4];
        for (int i = 0; i < size * size; i++)
        {
            pixels[i * 4 + 0] = (byte)rawFill;
            pixels[i * 4 + 1] = (byte)rawFill;
            pixels[i * 4 + 2] = (byte)rawFill;
            pixels[i * 4 + 3] = 255;
        }
        return new TerrainSurface(radius, new PngImage(size, size, pixels),
            seaLevel: seaLevel, maxElevation: 4000.0, seaDepth: 6000.0);
    }
}
