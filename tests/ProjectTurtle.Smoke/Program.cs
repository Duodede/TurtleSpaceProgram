// Headless smoke checks. Exit code 0 means every check passed; anything else is a failure with a reason.
using Brutal.Numerics;
using ProjectTurtle.Render;
using ProjectTurtle.Sim;

var failures = 0;

Check("orbit stays finite and near its initial radius", () =>
{
    var world = new SimWorld(8);
    const double Radius = 6_771_000.0;
    var speed = Math.Sqrt(SimWorld.Mu / Radius);
    var id = world.Spawn(new double3(Radius, 0, 0), new double3(0, speed, 0));

    const double Dt = 1.0 / 120.0;
    for (var i = 0; i < 1000; i++)
        world.Step(Dt);

    var p = world.PositionOf(id);
    var r = Math.Sqrt((p.X * p.X) + (p.Y * p.Y) + (p.Z * p.Z));

    if (!double.IsFinite(r))
        return $"radius is not finite ({r})";

    var drift = Math.Abs(r - Radius) / Radius;
    return drift > 0.01 ? $"radius drifted {drift:P2} after 1000 steps" : null;
});

Check("a full orbit period keeps the satellite on the orbit", () =>
{
    var world = new SimWorld(8);
    const double Radius = 6_771_000.0;
    var speed = Math.Sqrt(SimWorld.Mu / Radius);
    var id = world.Spawn(new double3(Radius, 0, 0), new double3(0, speed, 0));

    var period = 2 * Math.PI * Math.Sqrt(Radius * Radius * Radius / SimWorld.Mu);
    const double Dt = 1.0 / 120.0;
    var steps = (int)Math.Round(period / Dt);
    for (var i = 0; i < steps; i++)
        world.Step(Dt);

    var p = world.PositionOf(id);
    var r = Math.Sqrt((p.X * p.X) + (p.Y * p.Y) + (p.Z * p.Z));
    var drift = Math.Abs(r - Radius) / Radius;
    return drift > 0.05 ? $"radius drifted {drift:P2} over one period" : null;
});

Check("despawn invalidates the handle and the recycled slot gets a new generation", () =>
{
    var world = new SimWorld(4);
    var id = world.Spawn(default, default);
    if (!world.IsAlive(id))
        return "fresh entity is not alive";

    world.Despawn(id);
    if (world.IsAlive(id))
        return "entity is still alive after despawn";

    var reused = world.Spawn(default, default);
    if (reused.Index != id.Index)
        return $"slot was not recycled (index {reused.Index} vs {id.Index})";

    if (reused.Generation == id.Generation)
        return "generation did not advance on slot reuse";

    return world.IsAlive(id) ? "old handle revived with the recycled slot" : null;
});

Check("fixed step clock never runs more than its cap per advance", () =>
{
    var clock = new FixedStepClock(1.0 / 120.0);
    var steps = clock.Advance(10.0);
    return steps > FixedStepClock.MaxStepsPerAdvance ? $"ran {steps} steps in one advance" : null;
});

Check("camera-relative extraction translates before narrowing to float", () =>
{
    var focus = new double3(1e9, 2e9, 3e9);
    var world = new double3(1e9 + 10, 2e9 - 20, 3e9 + 30);
    var local = CameraRelative.ToLocal(world, focus);

    if (local.X != 10f || local.Y != -20f || local.Z != 30f)
        return $"unexpected local position {local.X}, {local.Y}, {local.Z}";

    return null;
});

Console.WriteLine(failures == 0 ? "SMOKE PASS" : $"SMOKE FAIL ({failures})");
return failures == 0 ? 0 : 1;

void Check(string name, Func<string?> body)
{
    try
    {
        var problem = body();
        if (problem is null)
        {
            Console.WriteLine($"  ok    {name}");
            return;
        }

        failures++;
        Console.WriteLine($"  FAIL  {name}: {problem}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"  FAIL  {name}: threw {ex.GetType().Name}: {ex.Message}");
    }
}
