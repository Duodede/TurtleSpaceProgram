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

Check("cube primitive has outward normals and in-range indices", () =>
{
    var cube = MeshPrimitives.Cube(2.0f);
    if (cube.Vertices.Length != 24 || cube.Indices.Length != 36)
        return $"unexpected layout: {cube.Vertices.Length} vertices, {cube.Indices.Length} indices";

    foreach (var v in cube.Vertices)
    {
        var length = Math.Sqrt((v.Normal.X * v.Normal.X) + (v.Normal.Y * v.Normal.Y) + (v.Normal.Z * v.Normal.Z));
        if (Math.Abs(length - 1.0f) > 1e-4f)
            return $"normal is not unit length ({length})";

        // Every cube vertex sits on the surface, so its extent along the normal is half the size.
        var extent = (v.Position.X * v.Normal.X) + (v.Position.Y * v.Normal.Y) + (v.Position.Z * v.Normal.Z);
        if (Math.Abs(extent - 1.0f) > 1e-4f)
            return $"vertex is {extent} along its normal, expected 1";
    }

    return InvalidIndices(cube, 24) ?? WindingProblem(cube);
});

Check("sphere and plane primitives are well formed", () =>
{
    var sphere = MeshPrimitives.Sphere(0.5f, 32, 16);
    if (sphere.Vertices.Length != 33 * 17 || sphere.Indices.Length != 32 * 16 * 6)
        return $"sphere layout: {sphere.Vertices.Length} vertices, {sphere.Indices.Length} indices";

    var sphereProblem = InvalidIndices(sphere, sphere.Vertices.Length) ?? WindingProblem(sphere);
    if (sphereProblem is not null)
        return sphereProblem;

    foreach (var v in sphere.Vertices)
    {
        var radius = Math.Sqrt((v.Position.X * v.Position.X) + (v.Position.Y * v.Position.Y) + (v.Position.Z * v.Position.Z));
        if (Math.Abs(radius - 0.5f) > 1e-4f)
            return $"sphere vertex at radius {radius}, expected 0.5";

        // Normals must point outwards, or every reflection and lighting term comes out inverted.
        var outward = (v.Position.X * v.Normal.X) + (v.Position.Y * v.Normal.Y) + (v.Position.Z * v.Normal.Z);
        if (outward <= 0)
            return $"sphere normal points inwards (dot = {outward})";
    }

    var plane = MeshPrimitives.Plane(10.0f, 4);
    if (plane.Vertices.Length != 25 || plane.Indices.Length != 4 * 4 * 6)
        return $"plane layout: {plane.Vertices.Length} vertices, {plane.Indices.Length} indices";

    foreach (var v in plane.Vertices)
    {
        if (v.Normal.Y != 1.0f)
            return "plane normal is not (0, 1, 0)";
    }

    return InvalidIndices(plane, plane.Vertices.Length) ?? WindingProblem(plane);
});

Check("camera projects its target to the centre of the screen", () =>
{
    var camera = Camera.LookAt(new float3(0, 0, 5), new float3(0, 0, 0), 1.0f);
    var viewProjection = camera.ViewProjection(16.0f / 9.0f);

    // Row-vector convention: clip = world * viewProjection.
    var clip = new float4(0, 0, 0, 1) * viewProjection;
    if (Math.Abs(clip.X) > 1e-4f || Math.Abs(clip.Y) > 1e-4f)
        return $"centre of view projected to ({clip.X}, {clip.Y})";

    // Vulkan clip space has Y down, so a point above the target must project to negative Y.
    var above = new float4(0, 1, 0, 1) * viewProjection;
    if (above.Y >= 0)
        return $"a point above the target projected to y = {above.Y}, expected negative";

    return null;
});

Check("glTF fixture imports its meshes, nodes and texture", () =>
{
    var path = Path.Combine(FindRepositoryRoot(), "assets", "models", "test_cube.gltf");
    if (!File.Exists(path))
        return $"missing fixture: {path}";

    var content = GltfImporter.Load(path);

    if (content.Meshes.Length != 1)
        return $"expected 1 mesh, got {content.Meshes.Length}";

    var mesh = content.Meshes[0];
    if (mesh.Vertices.Length != 24 || mesh.Indices.Length != 36)
        return $"unexpected mesh size: {mesh.Vertices.Length} vertices, {mesh.Indices.Length} indices";

    if (content.Objects.Length != 2)
        return $"expected 2 placed nodes, got {content.Objects.Length}";

    if (content.Textures.Length != 2 || content.Textures[0].Width != 256)
        return $"unexpected textures: {content.Textures.Length}";

    // Two samplers in the fixture: the checker repeats, the normal map clamps.
    if (content.Textures[0].Sampler.WrapU != TextureWrap.Repeat)
        return $"checker wrap was not imported (got {content.Textures[0].Sampler.WrapU})";

    if (content.Textures[1].Sampler.WrapU != TextureWrap.ClampToEdge)
        return $"normal map wrap was not imported (got {content.Textures[1].Sampler.WrapU})";

    // The second node carries a rotation and a 0.7 scale, so its model matrix must not be a pure translation.
    var second = content.Objects[1];
    if (Math.Abs(second.Model.X.X - 1.0f) < 1e-3f && Math.Abs(second.Model.Z.Z - 1.0f) < 1e-3f)
        return "node rotation/scale was not applied";

    return content.Objects[0].Material.BaseColorTexture >= 0
        ? null
        : "material lost its base colour texture reference";
});

Check("scene picks the first directional light as the shadow caster", () =>
{
    var scene = new Scene
    {
        Meshes = [],
        Objects = [],
        Lights =
        [
            Light.Point(new float3(0, 2, 0), new float3(1, 0, 0), 5, 6),
            Light.Sun(new float3(-0.3f, -1, -0.2f), new float3(1, 1, 1), 3),
            Light.Point(new float3(1, 2, 1), new float3(0, 1, 0), 5, 6),
        ],
    };

    if (scene.ShadowCaster is not { Type: LightType.Directional } caster)
        return "no directional light was selected as the shadow caster";

    var length = Math.Sqrt(
        (caster.Direction.X * caster.Direction.X)
            + (caster.Direction.Y * caster.Direction.Y)
            + (caster.Direction.Z * caster.Direction.Z)
    );

    if (Math.Abs(length - 1.0f) > 1e-3f)
        return $"sun direction was not normalised (length = {length})";

    var pointOnly = new Scene { Meshes = [], Objects = [], Lights = [Light.Point(default, default, 1, 1)] };
    return pointOnly.ShadowCaster is null ? null : "a point light was picked as the shadow caster";
});

Check("point shadow faces and sampling agree on the layer and uv", () =>
{
    // The depth pass rasterises with matrices from PointShadow.BuildMatrices, while the PBR shader picks a
    // layer and uv with its own copy of the same table. If the projection flips Y (as the camera's does),
    // every lookup lands on the mirror image inside the face and shadows break, so pin the agreement here.
    var lightPosition = new float3(1.5f, 2.5f, -0.75f);
    const float Near = 0.05f;
    const float Range = 7.0f;

    var matrices = new float4x4[PointShadow.FaceCount];
    PointShadow.BuildMatrices(lightPosition, Near, Range, matrices);

    // Directions that hit every face and stay away from the face edges, where the major axis is a tie.
    ReadOnlySpan<float3> directions =
    [
        new(1, 0.3f, 0.2f), new(1, -0.4f, -0.3f), new(-1, 0.2f, 0.5f),
        new(0.2f, 1, 0.3f), new(0.3f, -1, -0.4f),
        new(0.3f, 0.2f, 1), new(-0.4f, 0.3f, -1),
        new(0.9f, -0.2f, 0.25f),
    ];

    foreach (var direction in directions)
    {
        var point = lightPosition + (float3.Normalize(direction) * 3.0f);
        PointShadow.FaceUv(point - lightPosition, out var layer, out var uv);

        // Row-vector convention on the CPU side, matching the shader's M * v.
        var clip = new float4(point, 1) * matrices[layer];
        if (clip.W <= 0)
            return $"a point in front of the light projected to w = {clip.W}";

        var ndc = new float2(clip.X / clip.W, clip.Y / clip.W);
        var rendered = (ndc * 0.5f) + new float2(0.5f, 0.5f);
        var error = MathF.Max(MathF.Abs(rendered.X - uv.X), MathF.Abs(rendered.Y - uv.Y));

        if (error > 1e-3f)
            return $"layer {layer}: the pass renders uv ({rendered.X:F3}, {rendered.Y:F3}) but sampling asks for ({uv.X:F3}, {uv.Y:F3})";

        // The six 90-degree pyramids tile the sphere, so the chosen layer must be the only one whose
        // frustum contains the point; a mismatch would sample an empty layer.
        for (var face = 0; face < PointShadow.FaceCount; face++)
        {
            var candidate = new float4(point, 1) * matrices[face];
            var inside = candidate.W > 0
                && MathF.Abs(candidate.X / candidate.W) <= 1.0f
                && MathF.Abs(candidate.Y / candidate.W) <= 1.0f
                && candidate.Z / candidate.W >= 0.0f
                && candidate.Z / candidate.W <= 1.0f;

            if (inside != (face == layer))
                return $"layer {layer} was picked but point is {(inside ? "inside" : "outside")} face {face}";
        }
    }

    return null;
});

Check("particles expire and their slots are reused", () =>
{
    var particles = new ParticleSystem(128, 7);
    var emitter = new ParticleEmitter
    {
        Position = new double3(0, 10, 0),
        Direction = new double3(0, 1, 0),
        Spread = 0.35,
        SpeedMin = 2,
        SpeedMax = 6,
        LifetimeMin = 0.4,
        LifetimeMax = 0.8,
        SizeMin = 0.05f,
        SizeMax = 0.1f,
        Color = new float3(1.0f, 0.6f, 0.2f),
        Rate = 200,
    };

    particles.Emit(emitter, 0.5);
    if (particles.AliveCount == 0)
        return "no particles were emitted";

    // Two seconds is well past the 0.8 s maximum lifetime, so every slot must have been retired.
    const double Dt = 1.0 / 120.0;
    for (var i = 0; i < 240; i++)
        particles.Step(Dt);

    if (particles.AliveCount != 0)
        return $"{particles.AliveCount} particles outlived their lifetime";

    particles.Emit(emitter, 0.5);
    return particles.AliveCount > 0 ? null : "freed slots were not recycled by the next emit";
});

Check("identical seeds produce identical particle samples", () =>
{
    var first = new ParticleSystem(64, 0xC0FFEEu);
    var second = new ParticleSystem(64, 0xC0FFEEu);
    var emitter = new ParticleEmitter
    {
        Position = new double3(12.5, -3.25, 8.0),
        Direction = new double3(-0.2, 1, 0.4),
        Spread = 1.1,
        SpeedMin = 3,
        SpeedMax = 17,
        LifetimeMin = 0.5,
        LifetimeMax = 1.4,
        SizeMin = 0.02f,
        SizeMax = 0.3f,
        Color = new float3(3.0f, 1.2f, 0.4f),
        Rate = 120,
    };

    var samplesA = new ParticleSample[64];
    var samplesB = new ParticleSample[64];

    for (var i = 0; i < 120; i++)
    {
        first.Emit(emitter, 1.0 / 60.0);
        second.Emit(emitter, 1.0 / 60.0);
        first.Step(1.0 / 60.0);
        second.Step(1.0 / 60.0);
    }

    var countA = first.CopySamples(samplesA);
    var countB = second.CopySamples(samplesB);

    if (countA != countB)
        return $"{countA} samples from the first system but {countB} from the second";

    if (countA == 0)
        return "no live particles to compare";

    for (var i = 0; i < countA; i++)
    {
        var a = samplesA[i];
        var b = samplesB[i];

        if (a.Position.X != b.Position.X || a.Position.Y != b.Position.Y || a.Position.Z != b.Position.Z)
            return $"sample {i} position drifted between identical seeds";

        if (a.Color.X != b.Color.X || a.Color.Y != b.Color.Y || a.Color.Z != b.Color.Z)
            return $"sample {i} colour drifted between identical seeds";

        if (a.Size != b.Size || a.Alpha != b.Alpha)
            return $"sample {i} size/alpha drifted between identical seeds";
    }

    return null;
});

Check("capacity caps the live count and samples stay finite", () =>
{
    const int Capacity = 64;
    var particles = new ParticleSystem(Capacity, 42);
    var emitter = new ParticleEmitter
    {
        // Far from the origin: the samples must keep double precision and stay finite.
        Position = new double3(1e6, 2e6, 3e6),
        Direction = new double3(0.2, 1, -0.3),
        Spread = Math.PI,
        SpeedMin = 1,
        SpeedMax = 100,
        LifetimeMin = 2,
        LifetimeMax = 4,
        SizeMin = 0.01f,
        SizeMax = 0.2f,
        Color = new float3(2.0f, 1.0f, 0.5f),
        Rate = 100_000,
    };

    var buffer = new ParticleSample[Capacity];

    for (var i = 0; i < 200; i++)
    {
        particles.Emit(emitter, 0.01);
        particles.Step(0.01);

        if (particles.AliveCount > Capacity)
            return $"alive count {particles.AliveCount} exceeded capacity after {i + 1} emits";
    }

    var count = particles.CopySamples(buffer);
    if (count != particles.AliveCount)
        return $"copied {count} samples for {particles.AliveCount} live particles";

    for (var i = 0; i < count; i++)
    {
        var sample = buffer[i];

        if (!double.IsFinite(sample.Position.X) || !double.IsFinite(sample.Position.Y) || !double.IsFinite(sample.Position.Z))
            return $"sample {i} has a non-finite position";

        if (!float.IsFinite(sample.Size) || sample.Size <= 0)
            return $"sample {i} has size {sample.Size}";

        if (!(sample.Alpha >= 0.0f) || sample.Alpha > 1.0f)
            return $"sample {i} has alpha {sample.Alpha} outside [0, 1]";
    }

    return null;
});

Check("steady-state particle updates allocate no memory", () =>
{
    var particles = new ParticleSystem(256, 99);
    var emitter = new ParticleEmitter
    {
        Position = new double3(0, 5, 0),
        Direction = new double3(0, -1, 0),
        Spread = 0.6,
        SpeedMin = 2,
        SpeedMax = 9,
        LifetimeMin = 0.3,
        LifetimeMax = 0.9,
        SizeMin = 0.02f,
        SizeMax = 0.15f,
        Color = new float3(1.0f, 0.45f, 0.1f),
        Rate = 500,
    };

    var buffer = new ParticleSample[256];

    // Warm up the JIT and reach a steady state before taking the measurement.
    for (var i = 0; i < 400; i++)
    {
        particles.Emit(emitter, 1.0 / 60.0);
        particles.Step(1.0 / 60.0);
        particles.CopySamples(buffer);
    }

    var before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < 1000; i++)
    {
        particles.Emit(emitter, 1.0 / 60.0);
        particles.Step(1.0 / 60.0);
        particles.CopySamples(buffer);
    }

    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Console.WriteLine($"        particles: {allocated} bytes allocated over 1000 emit/step/copy iterations");

    return allocated > 0 ? $"steady state allocated {allocated} bytes" : null;
});

Check("transparent draws sort back to front and keep indices in step", () =>
{
    Span<int> indices = [0, 1, 2, 3, 4];
    Span<float> distances = [2.0f, 9.0f, 5.0f, 9.0f, 0.5f];

    TransparentOrder.SortBackToFront(indices, distances, 5);

    // Farthest first; equal distances keep scene order, so index 1 stays ahead of 3.
    ReadOnlySpan<int> expected = [1, 3, 2, 0, 4];
    ReadOnlySpan<float> expectedDistances = [9.0f, 9.0f, 5.0f, 2.0f, 0.5f];

    for (var i = 0; i < expected.Length; i++)
    {
        if (indices[i] != expected[i])
            return $"slot {i} holds object {indices[i]}, expected {expected[i]}";

        if (MathF.Abs(distances[i] - expectedDistances[i]) > 1e-3f)
            return $"slot {i} has distance {distances[i]}, expected {expectedDistances[i]}";
    }

    // A count past the end must be rejected instead of walking off the span.
    try
    {
        TransparentOrder.SortBackToFront(indices, distances, 6);
        return "an over-long count was accepted";
    }
    catch (ArgumentOutOfRangeException)
    {
        return null;
    }
});

Check("BRDF LUT carries energy and a grazing response", () =>
{
    // Only the LUT is CPU generated now: the sky, irradiance and prefiltered chain are GPU bakes.
    var lut = IblMaps.CreateBrdfLut();

    var meanRed = AverageByteRed(lut);

    // Texel x=0 is nDotV ~ 0.008 and row y=11 is roughness ~ 0.18: the grazing corner of the LUT.
    var grazing = BrdfTexel(lut, 0, 11);

    Console.WriteLine($"        ibl lut: mean red={meanRed:F1}, grazing scale={grazing.X:F3} bias={grazing.Y:F3}");

    if (meanRed < 20)
        return $"BRDF LUT looks empty (mean red {meanRed:F1})";

    // Regression guard for the black rim on metals: the LUT is integrated with the image based Smith
    // visibility (k = roughness^2 / 2). With the analytic-light k the bias here was ~0.02, so grazing metal
    // edges reflected almost nothing of the environment and read as a dark outline.
    if (grazing.Y < 0.2)
        return $"BRDF LUT collapses at grazing (bias {grazing.Y:F3})";

    return null;
});


Check("blackbody colour follows Wien's law", () =>
{
    var cool = RocketPlume.Blackbody(1800.0f);
    var warm = RocketPlume.Blackbody(3200.0f);
    var hot = RocketPlume.Blackbody(9000.0f);

    // Below ~2000 K red dominates; by ~9000 K blue has taken over. This is what makes a kerosene plume
    // orange and a hydrolox plume blue-white without any hand-authored colour ramps.
    if (cool.X <= cool.Z)
        return $"1800 K should be red dominant, got ({cool.X:F2}, {cool.Y:F2}, {cool.Z:F2})";

    if (hot.Z <= hot.X)
        return $"9000 K should be blue dominant, got ({hot.X:F2}, {hot.Y:F2}, {hot.Z:F2})";

    if (warm.X < 0.5f || warm.Z > warm.X)
        return $"3200 K should be a warm white, got ({warm.X:F2}, {warm.Y:F2}, {warm.Z:F2})";

    return null;
});

Check("blackbody radiance rises with temperature", () =>
{
    if (RocketPlume.Intensity(3000.0f) <= RocketPlume.Intensity(1500.0f))
        return "Stefan-Boltzmann scaling must be monotonic";

    if (RocketPlume.Intensity(1_000_000.0f) > 40.5f)
        return "intensity clamp is not applied";

    return null;
});

Check("plume bands carry the propellant composition", () =>
{
    // Bands() is premultiplied by BandFraction and normalised to unit luminance, which is how the shader
    // recovers the band share from the colour it is given. If that invariant breaks, every propellant silently
    // becomes soot-dominated and the whole colour change disappears.
    static float Luminance(float3 value) => (0.2126f * value.X) + (0.7152f * value.Y) + (0.0722f * value.Z);

    foreach (var fuel in new[] { FuelType.Kerosene, FuelType.Methalox, FuelType.Hydrolox, FuelType.Solid })
    {
        var share = Luminance(RocketPlume.Bands(fuel));
        var expected = RocketPlume.BandFraction(fuel);
        if (MathF.Abs(share - expected) > 0.02f)
            return $"{fuel}: band share decodes to {share:F3}, expected {expected:F3}";
    }

    var hydro = RocketPlume.Bands(FuelType.Hydrolox);
    if (!(hydro.Z > hydro.X * 2.0f))
        return $"hydrolox bands should be blue-dominant, got ({hydro.X:F2}, {hydro.Y:F2}, {hydro.Z:F2})";

    var kerosene = RocketPlume.Bands(FuelType.Kerosene);
    if (!(Luminance(kerosene) < Luminance(hydro) * 0.3f))
        return "kerosene should be soot-dominated with only a small band share";

    var methalox = RocketPlume.Bands(FuelType.Methalox);
    if (!(methalox.Z > methalox.X))
        return $"methalox bands should lean blue-violet, got ({methalox.X:F2}, {methalox.Y:F2}, {methalox.Z:F2})";

    return null;
});

Check("nozzle area ratio solves to a supersonic exit Mach", () =>
{
    var gamma = 1.2f;
    var m5 = RocketPlume.ExitMach(5.0f, gamma);
    var m15 = RocketPlume.ExitMach(15.0f, gamma);
    var m40 = RocketPlume.ExitMach(40.0f, gamma);

    if (m5 < 2.0f || m5 > 3.4f)
        return $"area ratio 5 solved to M={m5:F2}";

    if (!(m5 < m15 && m15 < m40))
        return $"exit Mach must grow with area ratio ({m5:F2}, {m15:F2}, {m40:F2})";

    // Round trip: the area ratio of the solved Mach number must match the input.
    var exponent = (gamma + 1.0f) / (2.0f * (gamma - 1.0f));
    var back = RocketPlume.AreaRatio(m15, gamma, exponent);
    return MathF.Abs(back - 15.0f) > 0.05f ? $"area ratio round trip gave {back:F2}, expected 15" : null;
});

Check("pressure ratio drives the plume shape", () =>
{
    var seaLevel = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, -1, 0));
    seaLevel.AtmosphericPressure = 1.0f;

    var altitude = seaLevel;
    altitude.AtmosphericPressure = 0.03f;

    var vacuum = seaLevel;
    vacuum.AtmosphericPressure = 0.0f;

    var seaShape = RocketPlume.ComputeShape(seaLevel);
    var altitudeShape = RocketPlume.ComputeShape(altitude);
    var vacuumShape = RocketPlume.ComputeShape(vacuum);

    if (!(altitudeShape.PressureRatio > seaShape.PressureRatio))
        return "a thinner atmosphere should raise the exit-to-ambient pressure ratio";

    if (!(vacuumShape.PressureRatio > altitudeShape.PressureRatio))
        return "vacuum should be the highest pressure ratio";

    // Sea level is over-expanded for this nozzle (pe < pa): the lip turns the flow inwards. Both the thin
    // atmosphere and vacuum are under-expanded, and the free expansion angle grows with the pressure ratio.
    if (seaShape.ExpansionAngle >= 0.0f)
        return $"an over-expanded jet should neck in (angle {seaShape.ExpansionAngle:F3})";

    if (!(altitudeShape.ExpansionAngle > 0.0f))
        return $"an under-expanded jet should turn outwards (angle {altitudeShape.ExpansionAngle:F3})";

    if (!(vacuumShape.ExpansionTangent > altitudeShape.ExpansionTangent))
        return "the vacuum plume should expand at a wider angle";

    if (!(altitudeShape.PlumeLength > seaShape.PlumeLength))
        return "the plume should lengthen as the ambient pressure falls";

    if (vacuumShape.PlumeLength < altitudeShape.PlumeLength)
        return "vacuum must not shorten the plume relative to a thin atmosphere";

    if (!(vacuumShape.MixingTangent > altitudeShape.MixingTangent))
        return "the vacuum envelope should keep expanding after the thin-atmosphere one has mixed out";

    if (!(altitudeShape.MixingTangent > seaShape.MixingTangent))
        return "the thin-atmosphere envelope should spread faster than the sea-level one";

    // The Mach disk exists only when there is enough back pressure to stand a normal shock, which rules out
    // vacuum. At 3 kPa the pressure ratio is high enough for a strong, well-formed disk.
    if (seaShape.MachDiskStrength > 0.01f)
        return $"a near-matched sea-level jet should not show a Mach disk (strength {seaShape.MachDiskStrength:F2})";

    if (altitudeShape.MachDiskStrength < 0.2f || altitudeShape.MachDiskPosition <= 0.0f)
        return $"a high-altitude jet should show a Mach disk (strength {altitudeShape.MachDiskStrength:F2})";

    if (vacuumShape.MachDiskStrength > 0.01f)
        return "a free expansion in vacuum cannot hold a Mach disk";

    if (altitudeShape.CellLength <= 0.0f || altitudeShape.CellCount < 1.0f)
        return "shock cells need a positive length and count";

    return null;
});

Check("nozzle thermodynamics drive exit speed and mass flow", () =>
{
    var plume = PlumeInstance.Create(FuelType.Hydrolox, new float3(0, 0, 0), new float3(0, -1, 0));
    var shape = RocketPlume.ComputeShape(plume);

    // Hydrolox has a much larger gas constant than kerosene, so c* (and the exit velocity) is higher.
    if (shape.ExitVelocity < 1500.0f)
        return $"hydrolox exit velocity should be supersonic and fast, got {shape.ExitVelocity:F0} m/s";

    if (shape.MassFlow <= 0.0f)
        return "mass flow must be positive";

    if (!(shape.ExitTemperature > 500.0f && shape.ExitTemperature < plume.Nozzle.ChamberTemperature))
        return "the exit static temperature must sit between ambient and chamber temperature";

    // Normal shock relations are the other half of the thermal model.
    var pressure = RocketPlume.NormalShockPressureRatio(3.0f, 1.2f);
    var temperature = RocketPlume.NormalShockTemperatureRatio(3.0f, 1.2f);
    if (pressure < 5.0f || pressure > 15.0f)
        return $"normal shock pressure ratio for M=3 is wrong ({pressure:F2})";

    if (!(temperature > 1.5f && temperature < 3.5f))
        return $"normal shock temperature ratio for M=3 is wrong ({temperature:F2})";

    return null;
});

Check("plume push block fits the guaranteed push constant budget", () =>
{
    // Vulkan only guarantees 128 bytes, and eight float4 keep the volume shader's parameters in one block.
    var size = System.Runtime.InteropServices.Marshal.SizeOf<PlumeConstants>();
    return size != 128 ? $"plume push block is {size} bytes, expected 128" : null;
});

Check("terrain impact follows the nozzle, the height and the direction", () =>
{
    var plume = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 4, 0), new float3(0, -1, 0));

    var close = RocketPlume.ComputeTerrain(plume, 0.0f, true);
    if (!close.HasImpact)
        return "a downward plume above the ground must register an impact";

    if (MathF.Abs(close.ImpactDistance - 4.0f) > 1.0e-3f)
        return $"impact distance should be 4 m, got {close.ImpactDistance:F3}";

    var high = plume;
    high.Position = new float3(0, 400, 0);
    var far = RocketPlume.ComputeTerrain(high, 0.0f, true);
    if (far.WallJetStrength >= close.WallJetStrength)
        return "the wall jet must fade as the surface gets further away";

    // A plume pointing up cannot impinge, and neither can one without a ground plane.
    var up = plume;
    up.Direction = new float3(0, 1, 0);
    if (RocketPlume.ComputeTerrain(up, 0.0f, true).HasImpact)
        return "an upward plume cannot hit the ground";

    if (RocketPlume.ComputeTerrain(plume, 0.0f, false).HasImpact)
        return "no ground plane means no impact";

    return null;
});

Check("plume tube mesh carries the axial parameter", () =>
{
    var mesh = MeshPrimitives.Plume(8, 12);

    if (mesh.Vertices.Length != 9 * 13)
        return $"unexpected vertex count {mesh.Vertices.Length}";

    if (mesh.Indices.Length != 8 * 12 * 6)
        return $"unexpected index count {mesh.Indices.Length}";

    // The shader rebuilds the surface from uv.x, so it has to run the full 0..1 range.
    var maxU = 0.0f;
    var minU = 1.0f;
    foreach (var vertex in mesh.Vertices)
    {
        maxU = MathF.Max(maxU, vertex.Uv.X);
        minU = MathF.Min(minU, vertex.Uv.X);
    }

    if (minU > 1e-4f || MathF.Abs(maxU - 1.0f) > 1e-4f)
        return $"axial parameter runs {minU:F3}..{maxU:F3}, expected 0..1";

    return null;
});

// --- Runtime plume solver: the CPU half of the contract with the compute shaders ---------------

Check("plume solver separates the ping-pong halves", () =>
{
    var domain = MakeSolverDomain();
    if (domain.StateFloats != domain.CellCount * PlumeSimDomain.StateChannels)
        return $"state floats {domain.StateFloats} does not match {domain.CellCount} cells";

    // Reading half A while writing half B is only safe if the two ranges do not overlap.
    if (domain.StateFloats < domain.CellCount * 6)
        return "second half starts inside the first one";

    return null;
});

Check("plume solver pack carries the grid, the bounds and the bases", () =>
{
    var domain = MakeSolverDomain();
    var constants = domain.Constants(0, domain.StateFloats, 0.45f, 7);

    if (constants.Grid.X != domain.GridX || constants.Grid.Y != domain.GridY || constants.Grid.Z != domain.GridZ)
        return "grid size is not packed";

    if (constants.Grid.W != 0 || constants.Live.X != domain.StateFloats)
        return "read/write bases are swapped or scaled";

    if (constants.Domain.X != domain.Length || constants.Domain.Y != domain.HalfWidth)
        return "domain extents are not packed";

    if (constants.Inflow.X != domain.InflowDensity || constants.Ambient.Y != domain.AmbientPressure)
        return "inflow or ambient state is not packed";

    if (!(constants.Geometry.Z > 0.0f))
        return "density floor must stay positive";

    return null;
});

Check("plume solver time step is stable and shrinks with the grid", () =>
{
    // The step is global now, so it has to satisfy the CFL bound of the *worst* cell in the box: half a cell of
    // travel per step for the fastest wave the box can hold. Halving the cells has to roughly halve the step.
    var coarse = MakeSolverDomain(axial: 64);
    var fine = MakeSolverDomain(axial: 128);
    var step = fine.TimeStep;
    var fastest = MathF.Sqrt(fine.Gamma * fine.GasConstant * fine.MaxTemperature)
        + MathF.Sqrt(2.0f * fine.Gamma / (fine.Gamma - 1.0f) * fine.GasConstant * fine.MaxTemperature);

    if (!(step > 0.0f) || !(step < 1.0e-3f))
        return $"time step {step:G3} s is not in the nanoseconds range a 128^3 box needs";

    var crossing = fine.LateralWidth(fine.GridX / 2) / fastest;
    if (step > crossing * 2.0f)
        return $"time step {step:G3} s travels further than a cell of the jet ({crossing:G3} s across)";

    if (!(fine.TimeStep < coarse.TimeStep))
        return $"the finer grid did not shrink the step ({coarse.TimeStep:G3} -> {fine.TimeStep:G3})";

    return null;
});

Check("plume solver key follows the boundary conditions", () =>
{
    var reference = MakeSolverDomain();
    var denser = MakeSolverDomain(ambientDensity: reference.AmbientDensity * 1.5f);
    var same = MakeSolverDomain();

    if (denser.Key == reference.Key)
        return "ambient pressure change did not change the key";

    if (same.Key != reference.Key)
        return "identical boxes produced different keys";

    return null;
});

// The solver lives or dies on its box: an under-expanded plume used to be handed a hundred-metre box sized from the
// baked envelope, which left the exit plane barely a cell across and the solve filled the grid with noise.
Check("plume solver box resolves the nozzle at every ambient pressure", () =>
{
    var nozzle = NozzleParameters.Default(FuelType.Kerosene);
    nozzle.ExitRadius = 0.26f;

    foreach (var pressure in new[] { 1.0f, 0.35f, 0.1f, 0.01f, 0.0f })
    {
        var plume = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, 0, -1));
        plume.Nozzle = nozzle;
        plume.AtmosphericPressure = pressure;

        var terrain = RocketPlume.ComputeTerrain(plume, 0.0f, false);
        var domain = PlumeSimDomain.Create(plume, terrain);

        var firstLateral = domain.LateralWidth(domain.GridX / 2);
        var firstAxial = domain.AxialWidth(0);

        if (firstLateral > (nozzle.ExitRadius / 6.0f))
            return $"at {pressure:F2} atm the first lateral cell is {firstLateral:F4} m, "
                + $"{nozzle.ExitRadius / MathF.Max(firstLateral, 1.0e-6f):F1} cells per exit radius";

        if (firstAxial > (2.0f * nozzle.ExitRadius))
            return $"at {pressure:F2} atm the first axial cell is {firstAxial:F4} m, wider than the nozzle";

        if (domain.Length < PlumeSimDomain.MinLengthInDiameters * 2.0f * nozzle.ExitRadius * 0.999f)
            return $"at {pressure:F2} atm the box is only {domain.Length / (2.0f * nozzle.ExitRadius):F1} diameters long";
    }

    return null;
});

// The bench's arrow keys sweep ambient pressure from 1 atm down to hard vacuum (PlumeBench.Min/MaxPressureAtm).
// Neither end may produce a non-finite shape, a degenerate solver box or a plume that shrinks as the air thins:
// sea level is over-expanded and the mixing length is short, vacuum is a free expansion with no back pressure.
Check("the bench pressure sweep stays physical at both ends", () =>
{
    var pressures = new[] { 1.0f, 0.1f, 0.0f };
    var lengths = new float[pressures.Length];

    for (var i = 0; i < pressures.Length; i++)
    {
        var plume = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 4.2f, 0), new float3(0, 0, -1));
        plume.AtmosphericPressure = pressures[i];
        plume.Ignition = EngineIgnitionState.Running;

        var shape = RocketPlume.ComputeShape(plume);
        if (!float.IsFinite(shape.PlumeLength) || shape.PlumeLength <= 0.0f)
            return $"at {pressures[i]:E1} atm the plume length is {shape.PlumeLength}";

        if (!float.IsFinite(shape.ExpansionTangent) || !float.IsFinite(shape.ShockStrength) ||
            !float.IsFinite(shape.MachDiskPosition))
            return $"at {pressures[i]:E1} atm the shape carries a non-finite term";

        var terrain = RocketPlume.ComputeTerrain(plume, 0.0f, false);
        var domain = PlumeSimDomain.Create(plume, terrain);
        if (!float.IsFinite(domain.TimeStep) || domain.TimeStep <= 0.0f)
            return $"at {pressures[i]:E1} atm the solver step is {domain.TimeStep}";

        if (domain.Length <= 0.0f || domain.HalfWidth <= 0.0f)
            return $"at {pressures[i]:E1} atm the solver box is degenerate ({domain.Length} x {domain.HalfWidth})";

        var minimum = PlumeSimDomain.MinLengthInDiameters * 2.0f * plume.ExitRadius * 0.999f;
        if (domain.Length < minimum)
            return $"at {pressures[i]:E1} atm the box is {domain.Length / (2.0f * plume.ExitRadius):F1} diameters long";

        lengths[i] = shape.PlumeLength;
    }

    // Thinning the air must never shorten the visible plume - that monotonicity is the whole reason the arrows are
    // worth pressing. Both the dense end and vacuum may sit on the mixing-length clamp, so a tie is allowed.
    if (lengths[2] < lengths[1] || lengths[1] < lengths[0])
        return $"plume length falls as the air thins ({lengths[0]:F3} / {lengths[1]:F3} / {lengths[2]:F3} m)";

    return null;
});

// The display side inverts the same quadratic stretch the solver uses. If the two disagree the field is sampled at
// the wrong place, which looks like a plume that is the wrong size rather than a plume that is broken.
Check("plume solver grid mapping round trips", () =>
{
    var domain = MakeSolverDomain();

    foreach (var eta in new[] { 0.0f, 0.001f, 0.13f, 0.5f, 0.87f, 1.0f })
    {
        var back = domain.UnstretchedAxial(PlumeSimDomain.Stretched(eta, domain.AxialClustering));
        if (MathF.Abs(back - eta) > 2.0e-3f)
            return $"axial stretch does not invert ({eta:F4} -> {back:F4})";
    }

    // The lateral mapping is symmetric about the axis, so the cell next to the axis has to be the narrow one and the
    // cell at the outer wall the wide one. Reading the width of cell 0 is the outer wall, not the axis.
    var axisLateral = domain.LateralWidth(domain.GridX / 2);
    var wallLateral = domain.LateralWidth(0);
    if (!(axisLateral > 0.0f) || !(wallLateral > axisLateral))
        return $"lateral cells do not grow outwards ({axisLateral:F5} on the axis -> {wallLateral:F5} at the wall)";

    if (domain.AxialWidth(0) > domain.AxialWidth(domain.GridZ - 1))
        return "axial cells shrink downstream; the clustering should open the other way";

    return null;
});

Check("plume solver reservoir is the temperature it advertises", () =>
{
    var domain = MakeSolverDomain();
    var temperature = domain.AmbientPressure / (domain.AmbientDensity * domain.GasConstant);

    // The shader derives the ambient temperature from the pressure and the density; building the density with air's
    // gas constant while the solver used the exhaust one put the reservoir 25% cold and skewed every ambient sound
    // speed with it.
    if (MathF.Abs(temperature - PlumeSimDomain.AmbientTemperature) > 2.0f)
        return $"reservoir sits at {temperature:F0} K, expected {PlumeSimDomain.AmbientTemperature:F0} K";

    return null;
});

Check("plume solver envelope bounds the inflow state", () =>
{
    var domain = MakeSolverDomain();
    var constants = domain.Constants(0, domain.StateFloats, 0.4f, 0);

    if (!(constants.Limits.X > domain.InflowTemperature))
        return "the highest allowed static temperature is below the exit temperature";

    if (!(constants.Limits.Y > domain.InflowPressure))
        return "the highest allowed pressure is below the exit pressure";

    if (!(constants.Limits.W < domain.AmbientPressure))
        return "the lowest allowed pressure is above the reservoir pressure";

    if (!(constants.Limits.Z > 0.0f) || !(constants.Limits.Z < PlumeSimDomain.AmbientTemperature))
        return $"the lowest allowed temperature {constants.Limits.Z:F0} K is not below the reservoir";

    return null;
});

Check("engine start sequence reaches rated thrust in a quarter second", () =>
{
    // The complaint behind this check is that the plume used to take seconds to establish. The transient is now an
    // authored timeline, so the assertion is on the shape of that timeline, not on a solve.
    var cold = EngineIgnition.Evaluate(0.0);
    if (cold.Throttle > 1e-4f || cold.Combustion > 1e-4f)
        return $"a cold engine must be dark, got throttle {cold.Throttle:F3} combustion {cold.Combustion:F3}";

    var rated = EngineIgnition.Evaluate(EngineIgnition.RatedSeconds);
    if (rated.Throttle < 0.98f)
        return $"throttle at rated time is {rated.Throttle:F3}, expected >= 0.98";

    // Thrust must never step backwards during the start.
    var previous = 0.0f;
    for (var step = 0; step <= 60; step++)
    {
        var state = EngineIgnition.Evaluate(step * 0.005);
        if (state.Throttle + 1e-4f < previous)
            return $"throttle fell from {previous:F3} to {state.Throttle:F3} at {step * 0.005:F3} s";

        previous = state.Throttle;
    }

    return null;
});

Check("engine start sequence lights after the valve lead, not with it", () =>
{
    // Propellant has to reach the chamber before anything burns: the fill lead is visible in the flow, but the
    // combustion channel stays at zero until the igniter fires.
    var filling = EngineIgnition.Evaluate(0.5f * EngineIgnition.FillSeconds);
    if (filling.Throttle <= 0.0f)
        return "propellant must be flowing during the valve lead";

    if (filling.Combustion > 1e-4f)
        return $"nothing can burn before the igniter fires, got {filling.Combustion:F3}";

    var lit = EngineIgnition.Evaluate(EngineIgnition.FillSeconds + (2.0f * EngineIgnition.CombustionRiseSeconds));
    if (lit.Combustion < 0.95f)
        return $"combustion is {lit.Combustion:F3} two rise times after ignition";

    if (lit.Combustion <= 1.0f)
        return "the ignition flash has to be brighter than steady state";

    return null;
});

Check("chamber pressure overshoots and then rings down to rated", () =>
{
    var peak = 0.0f;
    for (var step = 0; step <= 200; step++)
        peak = MathF.Max(peak, EngineIgnition.Evaluate(step * 0.002).ChamberScale);

    if (peak < 1.05f || peak > 1.25f)
        return $"chamber pressure peaks at {peak:F3}, expected a visible overshoot below the clamp";

    var settled = EngineIgnition.Evaluate(2.0);
    if (MathF.Abs(settled.ChamberScale - 1.0f) > 0.01f)
        return $"chamber pressure settles at {settled.ChamberScale:F3}, expected 1.0";

    if (MathF.Abs(settled.Throttle - 1.0f) > 0.01f || MathF.Abs(settled.Combustion - 1.0f) > 0.01f)
        return $"a running engine is not at its rated state ({settled.Throttle:F3}, {settled.ChamberScale:F3}, {settled.Combustion:F3})";

    return null;
});

Check("start sequence is deterministic and finite", () =>
{
    for (var step = 0; step <= 400; step++)
    {
        var seconds = step * 0.0025;
        var a = EngineIgnition.Evaluate(seconds);
        var b = EngineIgnition.Evaluate(seconds);

        if (a.Throttle != b.Throttle || a.Combustion != b.Combustion || a.ChamberScale != b.ChamberScale)
            return $"the transient is not a pure function of time at {seconds:F3} s";

        if (!float.IsFinite(a.Throttle) || !float.IsFinite(a.ChamberScale) || !float.IsFinite(a.Combustion))
            return $"non-finite state at {seconds:F3} s";

        if (a.Throttle < 0.0f || a.Throttle > 1.0f || a.Combustion < 0.0f || a.ChamberScale < 0.0f)
            return $"out-of-range state at {seconds:F3} s";
    }

    return null;
});

Check("the start transient drives the plume it is wired to", () =>
{
    var plume = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, -1, 0));

    // Authored as already running by default: every scene that has no start sequence must keep behaving.
    if (plume.IgnitionTime >= 0.0f)
        return "a scene-authored plume must not start dark by default";

    if (MathF.Abs(plume.EffectiveThrottle - plume.Throttle) > 1e-6f)
        return "an unstarted plume must run at its authored throttle";

    // A plume mid-start has to be dimmer and shorter than the same plume lit, or the transient is invisible.
    var lit = plume;
    lit.Ignition = EngineIgnition.Evaluate(2.0);
    var halfway = plume;
    halfway.Ignition = EngineIgnition.Evaluate(0.10);

    if (!(halfway.EffectiveThrottle < lit.EffectiveThrottle))
        return "the flow must still be climbing a tenth of a second after light-up";

    if (!(RocketPlume.ComputeShape(halfway).PlumeLength < RocketPlume.ComputeShape(lit).PlumeLength))
        return "the plume must grow while the starting shock travels down it";

    return null;
});

Check("the plume reaches its established length inside one second", () =>
{
    // The user-facing promise: a lit engine's flame is at its normal length well inside a second. The limit used
    // to be missed because the start ramp was only applied to the analytic shape, which the solved path ignores;
    // the push block now carries the same fraction and the shader gates the flame with it.
    var lit = EngineIgnition.Evaluate(1.0);
    if (lit.ShockPhase < 1.0f)
        return $"the starting shock is only {lit.ShockPhase:F3} down the plume a second after the valves open";

    if (MathF.Abs(EngineIgnition.LengthFraction(1.0f) - 1.0f) > 1e-6f)
        return "a fully swept shock must put the visible length at 100%";

    if (MathF.Abs(EngineIgnition.LengthFraction(0.0f) - EngineIgnition.InitialLengthFraction) > 1e-6f)
        return "an unlit plume must start at the authored fraction of its length";

    // Monotone by construction: the flame must never shrink while the shock is travelling.
    var previous = EngineIgnition.LengthFraction(0.0f);
    for (var step = 0; step <= 40; step++)
    {
        var fraction = EngineIgnition.LengthFraction(step / 40.0f);
        if (fraction + 1e-6f < previous)
            return $"the visible length fell from {previous:F3} to {fraction:F3} while the shock swept";

        if (fraction < EngineIgnition.InitialLengthFraction - 1e-6f || fraction > 1.0f + 1e-6f)
            return $"the visible length fraction left 0.45..1 at {fraction:F3}";

        previous = fraction;
    }

    var plume = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, 0, -1));
    var domain = MakeSolverDomain();
    var terrain = RocketPlume.ComputeTerrain(plume, 0.0f, false);

    // The push block is the only channel the solved path has, so assert on it rather than on the shape.
    var running = plume;
    running.Ignition = EngineIgnitionState.Running;
    var runningConstants = RocketPlume.BuildSolvedConstants(running, 0.2f, 0.0f, domain, terrain, 1.0f);
    if (MathF.Abs(runningConstants.FieldWindow.Z - 1.0f) > 1e-6f)
        return $"an established plume hands the shader a length gate of {runningConstants.FieldWindow.Z:F3}, expected 1";

    var starting = plume;
    starting.Ignition = EngineIgnition.Evaluate(EngineIgnition.FillSeconds);
    var startingConstants = RocketPlume.BuildSolvedConstants(starting, 0.2f, 0.0f, domain, terrain, 1.0f);
    if (MathF.Abs(startingConstants.FieldWindow.Z - EngineIgnition.InitialLengthFraction) > 1e-5f)
        return $"the first lit frame gates the flame at {startingConstants.FieldWindow.Z:F3}, expected 0.45";

    return null;
});

Check("the sea-level plume has room for its tail and a shock-cell phase", () =>
{
    // Sea level is where the old box drew the line: 16 diameters with the axial sponge at 0.86 of it cut the flame at
    // 13.5 diameters while it was still 1 700 K. The box has to hold the whole tail now.
    var plume = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, 0, -1));
    plume.AtmosphericPressure = 1.0f;
    var terrain = RocketPlume.ComputeTerrain(plume, 0.0f, false);
    var domain = PlumeSimDomain.Create(plume, terrain);
    var diameters = domain.Length / (2.0f * plume.ExitRadius);

    if (diameters < 21.5f)
        return $"the sea-level box is {diameters:F1} diameters, expected at least 22 so the sponge stays behind the tail";

    var constants = RocketPlume.BuildSolvedConstants(plume, 0.2f, 0.0f, domain, terrain, 1.0f);

    // fieldWindow.x is the cell length as a fraction of the box, fieldWindow.y the mismatch strength.
    if (constants.FieldWindow.X <= 0.02f || constants.FieldWindow.X >= 0.5f)
        return $"the shock-cell fraction is {constants.FieldWindow.X:F3}, outside a usable 0.02..0.5";

    if (constants.FieldWindow.Y < 0.5f)
        return $"a 2:1 over-expanded sea-level jet reports a shock strength of {constants.FieldWindow.Y:F2}, expected a strong train";

    // The first crossing has to land in the near field, where the diamonds are actually visible.
    var firstCrossing = constants.FieldWindow.X * 0.55f * domain.Length;
    if (firstCrossing < 0.3f || firstCrossing > 2.0f)
        return $"the first shock crossing is at {firstCrossing:F2} m, expected inside the first two metres";

    return null;
});

Check("a pressure sweep invalidates the solver field before it can distort", () =>
{
    // The renderer keeps a solved field across small boundary changes, but a 1 atm -> 0 sweep changes the box by
    // more than half and the ambient density by four decades. If the thresholds in PlumeSimDomain do not flag that
    // as a re-seed, the sea-level field is stretched into the vacuum box and the next sweep squeezes it back: that
    // is exactly the "thin, then more distorted every time" failure this check guards.
    var sea = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, 0, -1));
    sea.AtmosphericPressure = 1.0f;
    var vacuum = sea;
    vacuum.AtmosphericPressure = 0.0f;

    var seaDomain = PlumeSimDomain.Create(sea, default);
    var vacuumDomain = PlumeSimDomain.Create(vacuum, default);

    var lengthChange = MathF.Abs(vacuumDomain.Length - seaDomain.Length)
        / MathF.Max(MathF.Max(vacuumDomain.Length, seaDomain.Length), 1.0e-3f);
    var ambientDecades = MathF.Abs(
        MathF.Log(vacuumDomain.AmbientPressure / MathF.Max(seaDomain.AmbientPressure, 1.0e-9f))
    );

    if (lengthChange <= PlumeSimDomain.ReseedGeometryFraction
        && ambientDecades <= PlumeSimDomain.ReseedAmbientDecades)
        return $"a 1 -> 0 atm sweep is not flagged for a re-seed "
            + $"(length {lengthChange:P0}, ambient {ambientDecades:F2} decades)";

    return null;
});

Check("the Mach disk contrast follows the propellant and fades downstream", () =>
{
    // The crossing accent is a contrast effect: a clean hydrolox plume shows bright knots, a sooty kerosene one
    // swallows them in its continuum. This is the CPU half of the shader mapping (see PlumeMachDiskContrast); the
    // ordering is the requirement, not the absolute numbers.
    var hydrolox = RocketPlume.MachDiskContrast(FuelType.Hydrolox);
    var methalox = RocketPlume.MachDiskContrast(FuelType.Methalox);
    var kerosene = RocketPlume.MachDiskContrast(FuelType.Kerosene);

    if (!(hydrolox > methalox && methalox > kerosene))
        return $"Mach-disk contrast must rank hydrolox > methalox > kerosene "
            + $"({hydrolox:F2} / {methalox:F2} / {kerosene:F2})";

    if (kerosene <= 0.0f || hydrolox > 2.0f)
        return $"Mach-disk contrast leaves the usable range ({kerosene:F2} / {hydrolox:F2})";

    // Each downstream crossing has given up more compression to the mixing layer, so the fifth cell has to be
    // clearly dimmer than the first. The shader multiplies by exp(-decay * cell index).
    var first = MathF.Exp(-RocketPlume.MachDiskCellDecay * 0.55f);
    var fifth = MathF.Exp(-RocketPlume.MachDiskCellDecay * 4.55f);
    if (!(fifth < 0.5f * first))
        return $"the shock train does not decay downstream (first {first:F2}, fifth {fifth:F2})";

    return null;
});

Check("the plume boil is subtle, fast and a brightness-only modulation", () =>
{
    // The shader multiplies the integrated radiance by one scalar (PlumeBoil in ShaderSources.Plume), which is what
    // keeps the hue fixed: only the depth of the pixel changes. What is checkable here is the calibration, which
    // lives in RocketPlume so the shader cannot drift from it. It goes through a method so the compiler does not
    // fold the constants and report the returns as unreachable code.
    return BoilCalibrationProblem(
        RocketPlume.FlickerDepth,
        RocketPlume.FlickerScrollRate,
        RocketPlume.FlickerStepRate,
        RocketPlume.FlickerCoherentWeight
    );
});

Check("the plume's visible motion is shear-layer turbulence, not a whole-body meander", () =>
{
    // The failure this guards against is a displacement of the whole field lookup: the first implementation moved
    // the flame up to a full exit radius sideways at 2-4 Hz, which read as the plume swaying on its nozzle. The
    // replacement moves the lookup only across a band around the visible boundary, so its amplitude has to stay a
    // fraction of the local envelope radius, and the eddy terms have to be present at all (a zero contrast would
    // leave the smooth cone the effect exists to break up).
    return EddyCalibrationProblem(
        RocketPlume.EddyDisplacement,
        RocketPlume.EddyContrast,
        RocketPlume.EddyScrollRate,
        RocketPlume.EdgeNibble
    );
});

Console.WriteLine(failures == 0 ? "SMOKE PASS" : $"SMOKE FAIL ({failures})");
return failures == 0 ? 0 : 1;

static string? EddyCalibrationProblem(float displacement, float contrast, float scroll, float nibble)
{
    if (displacement <= 0.0f || displacement > 0.5f)
        return $"the shear displacement is {displacement:F2} x the local radius; above 0.5 it reads as the whole plume moving";

    if (contrast <= 0.0f || contrast > 1.0f)
        return $"the eddy contrast is {contrast:F2}; it is a multiplier around one, so it has to stay in 0..1";

    if (scroll <= 0.0f || scroll > 20.0f)
        return $"the eddy field scrolls at {scroll:F1} tiles/s, outside a rate the eye can follow";

    if (nibble <= 0.0f || nibble > 0.5f)
        return $"the edge nibble is {nibble:F2}; it shifts the radial fade start, so it has to stay below the 0.72 boundary";

    return null;
}

static string? BoilCalibrationProblem(float depth, float scroll, float step, float coherent)
{
    if (depth <= 0.0f || depth > 0.25f)
        return $"the boil depth is {depth:F3}; expected a subtle 0..0.25 (a saturated flame compresses it further)";

    if (scroll < 8.0f)
        return $"the coherent boil streams at {scroll:F1} Hz, which reads as a drift";

    if (step < 10.0f)
        return $"the per-pixel boil steps at {step:F1} Hz, which reads as slow";

    if (coherent <= 0.0f || coherent >= 1.0f)
        return $"the coherent weight is {coherent:F2}; it has to leave room for the grain";

    return null;
}

static PlumeSimDomain MakeSolverDomain(int axial = 96, float? ambientDensity = null) =>
    new(
        32,
        32,
        axial,
        8.0f,
        1.6f,
        0.28f,
        1.2f,
        346.4f,
        0.126f,
        51545.0f,
        2596.0f,
        1279.0f,
        // The reservoir has to be the temperature the domain advertises: p / (R T) with the gas constant the solver
        // actually uses. This used to be air's R at 250 K, which put the exhaust-gas reservoir 20% cold.
        ambientDensity ?? (101325.0f / (346.4f * PlumeSimDomain.AmbientTemperature)),
        101325.0f,
        0.35f
    );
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



static string? InvalidIndices(MeshData mesh, int vertexCount)
{
    foreach (var index in mesh.Indices)
    {
        if (index >= vertexCount)
            return $"index {index} is out of range for {vertexCount} vertices";
    }

    return null;
}

static string FindRepositoryRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "assets")))
        directory = directory.Parent;

    return directory?.FullName ?? throw new DirectoryNotFoundException("assets directory not found");
}

static double AverageByteRed(TextureSource texture)
{
    if (texture.Rgba is not { } bytes)
        return 0;

    long total = 0;
    var count = 0;

    for (var i = 0; i + 3 < bytes.Length; i += 4)
    {
        total += bytes[i];
        count++;
    }

    return count == 0 ? 0 : (double)total / count;
}


/// <summary>Reads one (scale, bias) texel of the 8-bit BRDF LUT.</summary>
static float2 BrdfTexel(TextureSource lut, int x, int y)
{
    var bytes = lut.Rgba ?? throw new InvalidOperationException("BRDF LUT must be an 8-bit data texture");
    var px = Math.Clamp(x, 0, lut.Width - 1);
    var py = Math.Clamp(y, 0, lut.Height - 1);
    var offset = (((py * lut.Width) + px) * 4);

    return new float2(bytes[offset] / 255.0f, bytes[offset + 1] / 255.0f);
}

// Triangles must be counter-clockwise seen from outside, matching the pipeline's front-face setting.
// An inverted primitive still renders, but through its back faces, so lighting and reflections flip.
static string? WindingProblem(MeshData mesh)
{
    for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
    {
        var a = mesh.Vertices[mesh.Indices[i]];
        var b = mesh.Vertices[mesh.Indices[i + 1]];
        var c = mesh.Vertices[mesh.Indices[i + 2]];

        var edge1 = b.Position - a.Position;
        var edge2 = c.Position - a.Position;
        var face = Brutal.Numerics.float3.Cross(edge1, edge2);

        // Sphere poles produce zero-area triangles; they carry no orientation.
        var area = Math.Sqrt((face.X * face.X) + (face.Y * face.Y) + (face.Z * face.Z));
        if (area < 1e-8f)
            continue;

        var reference = a.Normal + b.Normal + c.Normal;
        var agreement = (face.X * reference.X) + (face.Y * reference.Y) + (face.Z * reference.Z);

        if (agreement <= 0)
            return $"triangle {i / 3} faces the wrong way for '{mesh.Name}'";
    }

    return null;
}
