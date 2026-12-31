using System;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Orbital;
using TSP.Core.Water;

namespace TSP.Core.Vessels;

/// <summary>Splashdown event data handed to the effects layer.</summary>
public readonly struct WaterEntryInfo
{
    /// <summary>Approximate splash point on the water surface (relative to the planet centre).</summary>
    public readonly Double3 Position;

    /// <summary>Water-surface normal at the entry point.</summary>
    public readonly Double3 Normal;

    /// <summary>Vessel velocity at entry (relative to the planet centre).</summary>
    public readonly Double3 Velocity;

    /// <summary>Downward impact speed along the water normal (m/s).</summary>
    public readonly double ImpactSpeed;

    /// <summary>Hull radius (m): scales the splash ring size and particle spread.</summary>
    public readonly double HullRadius;

    /// <summary>Simulation time of the entry.</summary>
    public readonly double Time;

    public WaterEntryInfo(Double3 position, Double3 normal, Double3 velocity, double impactSpeed, double hullRadius, double time)
    {
        Position = position;
        Normal = normal;
        Velocity = velocity;
        ImpactSpeed = impactSpeed;
        HullRadius = hullRadius;
        Time = time;
    }
}

public sealed partial class Vessel
{
    // Buoyancy / water contact tuning. Damping is per-second on the displaced mass, so the response scales
    // with how much of the hull is actually in the water.
    private const double WaterLinearDrag = 1.05;
    private const double WaterQuadraticDrag = 0.22;
    private const double WaterAngularDamping = 0.85;

    private bool _inWater;
    private int _waterAirborneSteps;
    private BuoyancyProbe[] _buoyancyProbes = [];
    private double _buoyancyProbesPropellant = double.NaN;
    private double _buoyancyHullLength = 4.0;
    private double _buoyancyRadius = 1.0;
    private double _waterMaxDepth = double.NegativeInfinity;
    private WaterEntryInfo _pendingWaterEntry;
    private bool _hasPendingWaterEntry;

    /// <summary>True while the hull is touching / floating on a sea surface.</summary>
    public bool IsInWater => _inWater;

    /// <summary>How deep the deepest hull point is below the water plane (negative = above the water).</summary>
    public double WaterSignedDepth => _waterMaxDepth;

    /// <summary>Clearance of the lowest hull point above the water surface (m, positive = dry).</summary>
    public double WaterClearance => double.IsNegativeInfinity(_waterMaxDepth) || double.IsPositiveInfinity(_waterMaxDepth)
        ? double.PositiveInfinity
        : -_waterMaxDepth;

    /// <summary>Submerged fraction of the hull's vertical extent (0..1) for HUD/effects.</summary>
    public double WaterImmersion => double.IsFinite(_buoyancyHullLength) && _buoyancyHullLength > 0.0
        ? Math.Clamp(_waterMaxDepth / _buoyancyHullLength, 0.0, 1.0)
        : 0.0;

    /// <summary>
    ///     Offset added to the physics clock when sampling the wave field, so buoyancy follows the same
    ///     wall-clock animation time the renderer shows for the ocean (wall time = simulation time + offset).
    /// </summary>
    public double WaterTimeOffset { get; set; }

    /// <summary>Hull radius (m) around the wet centre of mass, for splash rings / wake foam.</summary>
    public double WaterHullRadius
    {
        get
        {
            EnsureBuoyancyProbes();
            return _buoyancyRadius;
        }
    }

    /// <summary>Consumes the most recent splashdown event, if any.</summary>
    public bool ConsumeWaterEntry(out WaterEntryInfo info)
    {
        if (!_hasPendingWaterEntry)
        {
            info = default;
            return false;
        }

        info = _pendingWaterEntry;
        _hasPendingWaterEntry = false;
        return true;
    }

    private void ClearWaterState()
    {
        _inWater = false;
        _waterAirborneSteps = 0;
        _waterMaxDepth = double.NegativeInfinity;
        _hasPendingWaterEntry = false;
    }

    private void EnsureBuoyancyProbes()
    {
        double propellant = PropellantMass;
        if (_buoyancyProbes.Length > 0 && Math.Abs(propellant - _buoyancyProbesPropellant) < 1.0)
            return;

        _buoyancyProbes = HullBuoyancy.Build(Assembly, propellant, TotalMass);
        _buoyancyProbesPropellant = propellant;
        _buoyancyHullLength = Math.Max(Assembly?.Length ?? 3.0, 1.0);

        // Splash ring / wake radius must follow the real hull envelope (engine bell ~1.5 m), not the
        // buoyancy probe ring (which sits at 0.55 of the part radius inside the hull).
        double maxRadius = 0.0;
        if (Assembly is { } assembly)
        {
            for (int i = 0; i < assembly.Parts.Count; i++)
            {
                PartInstance part = assembly.Parts[i];
                double r = Math.Sqrt((part.OffsetX * part.OffsetX) + (part.OffsetZ * part.OffsetZ))
                           + (Math.Max(part.Definition.Diameter, part.Definition.TopDiameter) * 0.5);
                if (r > maxRadius) maxRadius = r;
            }
        }
        if (maxRadius <= 0.0)
        {
            for (int i = 0; i < _buoyancyProbes.Length; i++)
            {
                Double3 p = _buoyancyProbes[i].LocalPosition;
                double r = Math.Sqrt((p.X * p.X) + (p.Z * p.Z));
                if (r > maxRadius) maxRadius = r;
            }
        }
        _buoyancyRadius = Math.Max(maxRadius, 0.4);
    }

    /// <summary>
    ///     Samples the sea plane under the hull: one wave evaluation at the vessel's chart position gives
    ///     the surface height and normal; the plane through that point is used for every hull probe.
    /// </summary>
    private bool SampleWaterPlane(
        Double3 position,
        double time,
        out SeaState sea,
        out Double3 planePoint,
        out double maxDepth,
        out Double3 deepestLocal)
    {
        sea = default;
        planePoint = default;
        maxDepth = double.NegativeInfinity;
        deepestLocal = Double3.Zero;

        if (_surface is null || !HasTerrainForCurrentBody || !_surface.HasSea)
            return false;

        double radius = position.Length;
        if (radius < 1.0)
            return false;

        // Cheap reject: far above the sea (landing on high ground, or flying) there is no water to sample.
        if (radius - _surface.MeanRadius > 60.0)
            return false;

        EnsureBuoyancyProbes();
        Double3 radial = position / radius;
        sea = OceanSurface.Sample(_surface, Body, radial, time + WaterTimeOffset);
        if (!sea.HasWater)
            return false;

        planePoint = radial * sea.SurfaceRadius;
        Double3 normal = sea.Normal;

        for (int i = 0; i < _buoyancyProbes.Length; i++)
        {
            BuoyancyProbe probe = _buoyancyProbes[i];
            Double3 worldPoint = position + Attitude.ToWorld(probe.LocalPosition);
            double depth = Double3.Dot(planePoint - worldPoint, normal);
            if (depth > maxDepth)
            {
                maxDepth = depth;
                deepestLocal = probe.LocalPosition;
            }
        }

        if (!double.IsFinite(maxDepth))
            return false;

        return true;
    }

    /// <summary>
    ///     Evaluates buoyancy, hydrodynamic drag and their torques for the current pose; also maintains the
    ///     in-water state (entry event, exit detection) for both the Bepu and the legacy integrator paths.
    /// </summary>
    private void EvaluateBuoyancy(
        Double3 position,
        Double3 velocity,
        AttitudeState attitude,
        double time,
        out Double3 forceWorld,
        out Double3 torqueWorld)
    {
        forceWorld = Double3.Zero;
        torqueWorld = Double3.Zero;

        bool sampled = SampleWaterPlane(position, time, out SeaState sea, out Double3 planePoint, out double maxDepth, out Double3 deepestLocal);
        if (!sampled)
        {
            _waterMaxDepth = double.NegativeInfinity;
            if (_inWater)
                UpdateWaterExit(velocity, position);
            return;
        }

        _waterMaxDepth = maxDepth;

        if (!_inWater && maxDepth > 0.0)
        {
            _inWater = true;
            _waterAirborneSteps = 0;
            RaiseWaterEntry(position, velocity, attitude, sea, deepestLocal, time);
        }
        else if (_inWater && maxDepth < -1.2)
        {
            UpdateWaterExit(velocity, position);
        }
        else
        {
            _waterAirborneSteps = 0;
        }

        if (maxDepth <= 0.0)
            return;

        EnsureBuoyancyProbes();
        double radius = position.Length;
        double gravity = Body.GravitationalParameter / Math.Max(radius * radius, 1.0);
        Double3 omegaWorld = attitude.ToWorld(attitude.AngularVelocity);
        Double3 surfaceVelocity = Body.SurfaceVelocityAt(position);
        Double3 normal = sea.Normal;
        double densityG = OceanSurface.WaterDensity * gravity;
        double submergedVolume = 0.0;
        double totalVolume = 0.0;
        double immersedProbes = 0.0;

        for (int i = 0; i < _buoyancyProbes.Length; i++)
        {
            BuoyancyProbe probe = _buoyancyProbes[i];
            totalVolume += probe.Volume;
            Double3 rWorld = attitude.ToWorld(probe.LocalPosition);
            Double3 worldPoint = position + rWorld;
            double depth = Double3.Dot(planePoint - worldPoint, normal);
            double fraction = Math.Clamp((depth / probe.Thickness) + 0.5, 0.0, 1.0);
            if (fraction <= 0.0)
                continue;

            double volume = probe.Volume * fraction;
            submergedVolume += volume;
            immersedProbes += fraction;

            Double3 buoyancy = normal * (densityG * volume);
            forceWorld += buoyancy;
            torqueWorld += Double3.Cross(rWorld, buoyancy);

            Double3 pointVelocity = velocity + Double3.Cross(omegaWorld, rWorld) - surfaceVelocity;
            double speed = pointVelocity.Length;
            double coefficient = OceanSurface.WaterDensity * volume * (WaterLinearDrag + (WaterQuadraticDrag * speed));
            Double3 drag = -pointVelocity * coefficient;
            forceWorld += drag;
            torqueWorld += Double3.Cross(rWorld, drag);
        }

        if (immersedProbes > 0.0)
        {
            InertiaTensor inertia = Inertia;
            double inertiaScale = inertia.IsPositive
                ? ((inertia.XX + inertia.YY + inertia.ZZ) / 3.0)
                : TotalMass;
            double submergedFraction = totalVolume > 0.0 ? Math.Clamp(submergedVolume / totalVolume, 0.0, 1.0) : 0.0;
            torqueWorld -= omegaWorld * (inertiaScale * WaterAngularDamping * submergedFraction);
        }
    }

    private void UpdateWaterExit(Double3 velocity, Double3 position)
    {
        double radialSpeed = Double3.Dot(velocity - Body.SurfaceVelocityAt(position), position.Normalized);
        if (radialSpeed <= 1.0)
        {
            _waterAirborneSteps = 0;
            return;
        }

        _waterAirborneSteps++;
        if (_waterAirborneSteps < 8)
            return;

        _inWater = false;
        _waterAirborneSteps = 0;
        _waterMaxDepth = double.NegativeInfinity;
        _stateAuthoritative = true;
        RefitOrbit();
    }

    private void RaiseWaterEntry(Double3 position, Double3 velocity, AttitudeState attitude, SeaState sea, Double3 deepestLocal, double time)
    {
        Double3 relativeVelocity = velocity - Body.SurfaceVelocityAt(position);
        double impact = Math.Max(0.0, -Double3.Dot(relativeVelocity, sea.Normal));
        if (impact <= 0.8)
            return;

        EnsureBuoyancyProbes();
        Double3 entryPoint = position + attitude.ToWorld(deepestLocal);
        _pendingWaterEntry = new WaterEntryInfo(entryPoint, sea.Normal, velocity, impact, _buoyancyRadius, time);
        _hasPendingWaterEntry = true;
    }

    /// <summary>
    ///     Called from SyncTo while the vessel is still on rails / in local flight: if its hull has reached
    ///     the sea surface, hand the state over to the water physics mode.
    /// </summary>
    private bool TryEnterWater(double time)
    {
        if (_inWater || _onSurface || ContactSolver is not null || CollisionPhysicsActive)
            return false;
        if (_surface is null || !HasTerrainForCurrentBody || !_surface.HasSea)
            return false;

        OrbitState state = StateAt(time);
        double roughLimit = _surface.MeanRadius + (_surface.SeaDepth > 0.0 ? 0.0 : 0.0) + 80.0;
        if (state.Position.Length > roughLimit)
            return false;

        EnsureBuoyancyProbes();
        Double3 radial = state.Position.Normalized;
        SeaState sea = OceanSurface.Sample(_surface, Body, radial, time + WaterTimeOffset);
        if (!sea.HasWater)
            return false;

        Double3 planePoint = radial * sea.SurfaceRadius;
        double maxDepth = double.NegativeInfinity;
        Double3 deepestLocal = Double3.Zero;
        AttitudeState attitude = Attitude;
        for (int i = 0; i < _buoyancyProbes.Length; i++)
        {
            BuoyancyProbe probe = _buoyancyProbes[i];
            Double3 worldPoint = state.Position + attitude.ToWorld(probe.LocalPosition);
            double depth = Double3.Dot(planePoint - worldPoint, sea.Normal);
            if (depth > maxDepth)
            {
                maxDepth = depth;
                deepestLocal = probe.LocalPosition;
            }
        }

        if (maxDepth <= 0.0)
            return false;

        _position = state.Position;
        _velocity = state.Velocity;
        _clock = time;
        _inWater = true;
        _onSurface = false;
        _localFlightMode = false;
        _stateAuthoritative = true;
        _waterAirborneSteps = 0;
        _waterMaxDepth = maxDepth;

        // A single huge time jump can drop the vessel far under the surface in one tick; lift it back to
        // roughly fully submerged so the first buoyancy ticks do not see an unbounded displaced volume.
        double deep = maxDepth - (_buoyancyHullLength * 0.9);
        if (deep > 0.0)
            _position += radial * deep;

        if (IsBurning && !_manualBurn)
            FinishBurn();
        Node = null;

        RaiseWaterEntry(_position, _velocity, attitude, sea, deepestLocal, time);
        return true;
    }
}
