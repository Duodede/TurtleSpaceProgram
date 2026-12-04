using System;
using TSP.Core.Maneuvers;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.World;
using Xunit;
using Xunit.Abstractions;

namespace TSP.Core.Tests;

public class TransferDiagnostics
{
    private readonly ITestOutputHelper _output;

    public TransferDiagnostics(ITestOutputHelper output) => _output = output;

    [Fact]
    public void 打印转移几何()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        CelestialBody tunar = system.Require("tunar");

        var orbit = new Orbit(
            new OrbitalElements(6_571_000.0, 0.0, 0.0, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        TransferPlan plan = TransferPlanner.Plan(orbit, tulth, tunar, 0.0)!.Value;

        OrbitState dep = orbit.StateAt(plan.DepartureTime);
        Orbit t = plan.TransferOrbit;

        _output.WriteLine($"departure = {plan.DepartureTime:F1} s");
        _output.WriteLine($"r1 = {dep.Position.Length:E6}");
        _output.WriteLine($"|v| = {dep.Velocity.Length:F3}  |v|*r = {dep.Velocity.Length * dep.Position.Length:F1}");
        _output.WriteLine($"radial·v = {Double3.Dot(dep.Position.Normalized, dep.Velocity):E3}");

        _output.WriteLine($"transfer a = {t.Elements.SemiMajorAxis:E6}  e = {t.Elements.Eccentricity:F6}");
        _output.WriteLine($"transfer i = {t.Elements.Inclination:F6}  ω = {t.Elements.ArgumentOfPeriapsis:F6}");
        _output.WriteLine($"transfer M0 = {t.Elements.MeanAnomalyAtEpoch:E4}");
        _output.WriteLine($"transfer periapsis = {t.PeriapsisRadius:E6}  apoapsis = {t.ApoapsisRadius:E6}");
        _output.WriteLine($"period/2 = {t.Period * 0.5:F1}");

        double timeToApo = TransferPlanner.TimeToApoapsis(t, plan.DepartureTime);
        _output.WriteLine($"TimeToApoapsis = {timeToApo:F1}");

        OrbitState arr = t.StateAt(plan.ArrivalTime);
        _output.WriteLine($"arrival r = {arr.Position.Length:E6}");
        _output.WriteLine($"arrival |v| = {arr.Velocity.Length:F1}");

        OrbitState target = tunar.OrbitAroundParent!.Value.StateAt(plan.ArrivalTime);
        _output.WriteLine($"target  r = {target.Position.Length:E6}");
        _output.WriteLine($"target  |v| = {target.Velocity.Length:F1}");
        _output.WriteLine($"miss = {plan.MissDistance / 1000.0:F0} km");

        // 角度差
        double a1 = Math.Atan2(arr.Position.Z, arr.Position.X);
        double a2 = Math.Atan2(target.Position.Z, target.Position.X);
        double da = a2 - a1;
        while (da > Math.PI) da -= 2 * Math.PI;
        while (da < -Math.PI) da += 2 * Math.PI;
        _output.WriteLine($"角度差 = {da * 180.0 / Math.PI:F3} deg");

        _output.WriteLine($"Δv1 = {plan.DeltaV1:F2}  Δv2 = {plan.DeltaV2:F2}");
        _output.WriteLine($"面差 = {plan.PlaneMismatch * 180.0 / Math.PI:F3} deg");

        // ── 与 Tunar 共面的情形 ──
        var coplanar = new Orbit(
            new OrbitalElements(6_571_000.0, 0.0, 0.0895, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        TransferPlan cp = TransferPlanner.Plan(coplanar, tulth, tunar, 0.0)!.Value;
        _output.WriteLine($"[共面] Δv1={cp.DeltaV1:F1} Δv2={cp.DeltaV2:F1} " +
                          $"转移 {cp.TransferTime / 86400.0:F3}d 脱靶 {cp.MissDistance / 1000.0:F0}km " +
                          $"面差 {cp.PlaneMismatch * 180.0 / Math.PI:F3}deg " +
                          $"SOI {cp.TargetSphereOfInfluence / 1000.0:F0}km");
    }
}
