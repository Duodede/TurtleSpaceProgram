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

Check("IBL maps carry energy and a plausible BRDF integral", () =>
{
    var maps = IblMaps.Create(float3.Normalize(new float3(-0.35f, -0.75f, -0.55f)));

    var irradiance = AverageRgb(maps.Irradiance);
    var prefiltered = AverageRgb(maps.Prefiltered);
    var brdf = AverageRed(maps.BrdfLut);

    Console.WriteLine(
        $"        ibl: irradiance={irradiance:F1}, prefiltered={prefiltered:F1}, brdfRed={brdf:F1}"
    );

    var lowRow = BrdfRow(maps.BrdfLut, 0.12f);
    Console.WriteLine($"        ibl: brdf red row at roughness 0.12 = {lowRow:F1}");

    foreach (var probe in new[] { (0.5f, 0.12f), (0.5f, 0.5f), (0.9f, 0.5f), (0.9f, 0.05f) })
    {
        var px = (int)(probe.Item1 * (maps.BrdfLut.Width - 1));
        var py = (int)(probe.Item2 * (maps.BrdfLut.Height - 1));
        var offset = (((py * maps.BrdfLut.Width) + px) * 4);
        Console.WriteLine(
            $"        ibl lut(nDotV={probe.Item1}, r={probe.Item2}) = scale {maps.BrdfLut.Rgba[offset] / 255.0:F3}, bias {maps.BrdfLut.Rgba[offset + 1] / 255.0:F3}"
        );
    }

    if (irradiance < 20)
        return $"irradiance map is too dark (mean {irradiance:F1})";

    if (prefiltered < 20)
        return $"prefiltered map is too dark (mean {prefiltered:F1})";

    if (brdf < 20)
        return $"BRDF LUT looks empty (mean red {brdf:F1})";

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

static double AverageRgb(TextureSource texture)
{
    long total = 0;
    var count = 0;

    for (var i = 0; i + 3 < texture.Rgba.Length; i += 4)
    {
        total += texture.Rgba[i] + texture.Rgba[i + 1] + texture.Rgba[i + 2];
        count += 3;
    }

    return count == 0 ? 0 : (double)total / count;
}

static double AverageRed(TextureSource texture)
{
    long total = 0;
    var count = 0;

    for (var i = 0; i + 3 < texture.Rgba.Length; i += 4)
    {
        total += texture.Rgba[i];
        count++;
    }

    return count == 0 ? 0 : (double)total / count;
}

static double BrdfRow(TextureSource lut, float roughness)
{
    var y = (int)Math.Clamp(roughness * lut.Height, 0, lut.Height - 1);
    long total = 0;

    for (var x = 0; x < lut.Width; x++)
        total += lut.Rgba[(((y * lut.Width) + x) * 4)];

    return (double)total / lut.Width;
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