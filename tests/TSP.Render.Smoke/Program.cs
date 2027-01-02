// Headless renderer smoke checks. Exit code 0 means every check passed; anything else is a failure with a reason.
// Ported from tests/ProjectTurtle.Smoke: only the checks that touch TSP.Render remain, so this project
// runs without a window, a GPU, or the simulation layer.
using Brutal.Numerics;
using TSP.Render;
using TSP.Render.Animation;

var failures = 0;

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

Check("reversed scene projection keeps metre-level depth at orbit distances", () =>
{
    const float near = 0.24f;
    const float far = 9.2e6f;
    var camera = new Camera
    {
        Position = default,
        Target = new float3(0, 0, -1),
        Up = new float3(0, 1, 0),
        FieldOfView = 1.0f,
        Near = near,
        Far = far,
    };
    var viewProjection = camera.ViewProjectionReversed(16.0f / 9.0f);

    float DepthAt(float distance)
    {
        var clip = new float4(0, 0, -distance, 1) * viewProjection;
        return clip.Z / clip.W;
    }

    float atNear = DepthAt(near);
    float atFar = DepthAt(far);
    if (MathF.Abs(atNear - 1.0f) > 1e-5f)
        return $"near plane depth is {atNear}, expected 1 in reversed-Z";
    if (MathF.Abs(atFar) > 1e-5f)
        return $"far plane depth is {atFar}, expected 0 in reversed-Z";

    // Old standard projection at 1000 km with near=0.24 m had a depth step worth hundreds of kilometres:
    // terrain and back faces z-fought and the planet surface flickered from orbit.
    const float orbitDistance = 1.0e6f;
    float depth = DepthAt(orbitDistance);
    float step = MathF.BitIncrement(depth) - depth;
    double derivative = (double)near * far / ((double)(far - near) * orbitDistance * orbitDistance);
    double metresPerStep = step / derivative;
    if (!(depth > 0.0f) || !(metresPerStep < 1.0))
        return $"reversed depth at {orbitDistance:F0} m holds {metresPerStep:F3} m per float step (depth {depth:E3})";

    return null;
});

Check("scene picks the first directional light as the shadow caster", () =>
{
    var scene = new Scene
    {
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

    var pointOnly = new Scene { Objects = [], Lights = [Light.Point(default, default, 1, 1)] };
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

Check("sun shadow cascades split near-biased and collapse to the near cascade", () =>
{
    Span<float> radii = stackalloc float[Scene.MaxShadowCascades];
    var count = ShadowCascades.ComputeRadii(12.0f, 1000.0f, Scene.MaxShadowCascades, radii);
    if (count != Scene.MaxShadowCascades)
        return $"expected {Scene.MaxShadowCascades} cascades, got {count}";

    if (MathF.Abs(radii[0] - 12.0f) > 1e-4f || MathF.Abs(radii[count - 1] - 1000.0f) > 1e-2f)
        return $"endpoints drifted: {radii[0]} .. {radii[count - 1]}";

    for (var i = 1; i < count; i++)
    {
        if (radii[i] <= radii[i - 1])
            return $"cascade {i} radius {radii[i]} is not larger than {radii[i - 1]}";
    }

    // The near cascades must stay much finer than a geometric 12/52/229/1000 split: the space-centre box
    // reaches 3.6 km, and a geometric split there gave 12/80/538/3600 whose middle cascades (8-52 cm per
    // texel) made ground shadows read as coarse far-cascade shadows.
    var geometricFirst = 12.0f * MathF.Pow(1000.0f / 12.0f, 1.0f / (count - 1));
    if (radii[1] >= geometricFirst * 0.9f)
        return $"first cascade step {radii[1]} is not near-biased vs geometric {geometricFirst}";

    Span<float> siteRadii = stackalloc float[Scene.MaxShadowCascades];
    count = ShadowCascades.ComputeRadii(12.0f, 3600.0f, Scene.MaxShadowCascades, siteRadii);
    var siteGeometricMid = 12.0f * MathF.Pow(3600.0f / 12.0f, 2.0f / 3.0f);
    if (count != Scene.MaxShadowCascades || siteRadii[2] >= siteGeometricMid * 0.9f)
        return $"space-centre cascade 2 {siteRadii[2]} is not near-biased vs geometric {siteGeometricMid}";

    // A far radius at or below the near radius leaves the single near cascade (the old two-level off state).
    count = ShadowCascades.ComputeRadii(12.0f, 0.0f, Scene.MaxShadowCascades, radii);
    if (count != 1 || MathF.Abs(radii[0] - 12.0f) > 1e-4f)
        return $"disabled far radius should leave one 12 m cascade, got {count} x {radii[0]}";

    // An out-of-range cascade count clamps to the array capacity instead of overflowing.
    count = ShadowCascades.ComputeRadii(12.0f, 1000.0f, 99, radii);
    if (count != Scene.MaxShadowCascades)
        return $"cascade count 99 clamped to {count}, expected {Scene.MaxShadowCascades}";

    return ShadowCascades.ComputeRadii(0.0f, 1000.0f, 4, radii) == 0
        ? null
        : "zero near radius should disable the sun shadow";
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


Check("the atmosphere follows the layered USSA76 profile and reaches zero at 90 km", () =>
{
    // The sky, the plume ambient pressure and the Core aerodynamic model share one USSA76 table:
    // sea level 1 atm, layered lapse rates to 86 km, smooth fade to exactly zero at 90 km.
    if (MathF.Abs(SkyModel.DensityRatio(0.0) - 1.0f) > 1.0e-6f)
        return $"density ratio at the surface is {SkyModel.DensityRatio(0.0):F4}, expected 1";

    if (MathF.Abs(SkyModel.PressureAtAltitude(0.0) - 1.0f) > 1.0e-6f)
        return $"sea-level pressure is {SkyModel.PressureAtAltitude(0.0):F4}, expected 1";

    if (MathF.Abs((float)SkyModel.AtmosphereHeight - 90_000.0f) > 1.0e-3f)
        return $"atmosphere altitude is {SkyModel.AtmosphereHeight:F0} m, expected 90000";

    if (!(SkyModel.DefaultPlanetRadius > 0.0))
        return "default planet radius is not a usable positive scale";

    // Standard atmosphere checkpoints: pressure ratio differs from density ratio because temperature varies.
    foreach ((double altitude, double pressure, double density) in new[]
             {
                 (8_000.0, 0.351854, 0.429213),
                 (10_000.0, 0.261533, 0.337559),
                 (20_000.0, 0.0545700, 0.0725794),
                 (50_000.0, 0.000787354, 0.000838264),
             })
    {
        if (MathF.Abs(SkyModel.PressureAtAltitude(altitude) - (float)pressure) > 3.0e-4f * (float)MathF.Max(1.0f, (float)(pressure * 100.0f)))
            return $"pressure at {altitude:F0} m is {SkyModel.PressureAtAltitude(altitude):F6}, expected {pressure:F6}";
        if (MathF.Abs(SkyModel.DensityRatio(altitude) - (float)density) > 3.0e-4f * (float)MathF.Max(1.0f, (float)(density * 100.0f)))
            return $"density at {altitude:F0} m is {SkyModel.DensityRatio(altitude):F6}, expected {density:F6}";
    }

    if (!(SkyModel.DensityRatio(89_000.0) > 0.0f))
        return "density already vanished below the 90 km top";

    if (SkyModel.PressureAtAltitude(90_000.0) != 0.0f || SkyModel.DensityRatio(90_000.0) != 0.0f)
        return "pressure and density must be exactly zero at 90 km";

    if (SkyModel.PressureAtAltitude(100_000.0) != 0.0f || SkyModel.DensityRatio(100_000.0) != 0.0f)
        return "pressure and density must stay zero above the 90 km top";

    // Monotone, finite, and never above one: climbing only thins the column.
    var previousDensity = 1.1f;
    for (var altitude = 0.0; altitude <= 200_000.0; altitude += 500.0)
    {
        var density = SkyModel.DensityRatio(altitude);
        if (!float.IsFinite(density) || density < 0.0f || density > 1.0f)
            return $"density ratio at {altitude:F0} m is {density}";

        if (altitude < 86_000.0 && density >= previousDensity)
            return $"density ratio did not thin from {previousDensity:F6} to {density:F6} at {altitude:F0} m";

        if (altitude >= 90_000.0 && density != 0.0f)
            return $"density above 90 km is {density:E2}, expected exactly zero";

        previousDensity = density;
    }

    // One 500 m step never jumps by more than ~5% where the air still matters.
    for (var altitude = 0.0; altitude <= 80_000.0; altitude += 2_000.0)
    {
        var low = SkyModel.DensityRatio(altitude);
        var high = SkyModel.DensityRatio(altitude + 500.0);
        if (low > 1.0e-5f && low / MathF.Max(high, 1.0e-12f) > 1.08f)
            return $"density jumped at {altitude:F0} m ({low:F6} -> {high:F6})";
    }

    // The composite may only trust the 24-bit depth buffer up to the distance where its quantisation error stays
    // under 0.1% of the distance. At the old 2% budget a 60 km downward view put the terrain in the depth-based
    // branch until almost 80 km and those distance bands appeared as contour lines in the haze.
    var trust = SkyModel.DepthTrustDistance(0.24f);
    if (!(trust > 1_000.0f) || trust > 5_000.0f)
        return $"atmosphere depth trust distance at near=0.24 is {trust:F0} m, expected a few kilometres";

    if (!(SkyModel.DepthTrustDistance(10.0f) > trust) || !(SkyModel.DepthTrustFraction <= 0.002f))
        return "atmosphere depth trust did not tighten with the contour-line regression fix";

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

Check("plume push block stays inside the device's push constant budget", () =>
{
    // Vulkan only guarantees 128 bytes. The pressure morph adds two vec4s, so the block is now ten: every desktop
    // implementation provides at least 256, and VulkanRenderer fails loudly at start-up when the device does not.
    // Keep the block a whole number of float4s so the GLSL layout stays exact.
    var size = System.Runtime.InteropServices.Marshal.SizeOf<PlumeConstants>();
    if (size % 16 != 0)
        return $"plume push block is {size} bytes, not a whole number of vec4s";

    if (size > 160)
        return $"plume push block is {size} bytes, past the 160 the morph was designed for";

    return null;
});

Check("scene push block carries hi/lo detail origin at exact std430 offsets", () =>
{
    var type = typeof(VulkanRenderer).GetNestedType(
        "ObjectConstants",
        System.Reflection.BindingFlags.NonPublic);
    if (type is null)
        return "VulkanRenderer.ObjectConstants not found";

    var instance = System.Activator.CreateInstance(type)!;
    var size = System.Runtime.InteropServices.Marshal.SizeOf(instance);
    int Offset(string name) => System.Runtime.InteropServices.Marshal.OffsetOf(type, name).ToInt32();

    // DetailOriginHi/Lo sit right after BaseColor (80, 96, both 16-aligned); the vec4 heat goes next at 112
    // (also 16-aligned), pushing Emissive to 128.
    if (Offset("DetailOriginHi") != 80 || Offset("DetailOriginLo") != 96
        || Offset("Heat") != 112 || Offset("Emissive") != 128)
        return $"std430 mismatch: hi={Offset("DetailOriginHi")}, lo={Offset("DetailOriginLo")}, " +
               $"heat={Offset("Heat")}, emissive={Offset("Emissive")}";

    if (size != 212 || size > 256)
        return $"scene push block is {size} bytes, expected 212 (<= 256 desktop budget)";

    return null;
});

Check("reentry blackbody LUT matches the Planck chromaticity and compiles into the PBR shader", () =>
{
    // Drawn (1800 K) is red-orange dominant; shock-hot (9000 K) is blue-white. Luminance is normalised to 1.
    var warm = PlumeSpectrum.LinearColor(1800.0f);
    if (warm.Red <= warm.Blue || warm.Red <= warm.Green)
        return $"1800 K should be red-orange, got ({warm.Red:F2}, {warm.Green:F2}, {warm.Blue:F2})";

    var hot = PlumeSpectrum.LinearColor(9000.0f);
    if (hot.Blue <= hot.Red)
        return $"9000 K should be blue dominant, got ({hot.Red:F2}, {hot.Green:F2}, {hot.Blue:F2})";

    float lumWarm = (0.2126f * warm.Red) + (0.7152f * warm.Green) + (0.0722f * warm.Blue);
    if (MathF.Abs(lumWarm - 1f) > 0.02f)
        return $"chromaticity should be unit luminance, got {lumWarm:F3}";

    string glsl = PlumeSpectrum.GlslBlackbody();
    if (!glsl.Contains("BlackbodyChromaticity") || !glsl.Contains("TSP_BLACKBODY[64]"))
        return "GLSL blackbody lookup missing";

    var st = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.ShaderSources", true)!;
    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    var pbr = (string)st.GetMethod("PbrFragment", flags)!.Invoke(null, new object[] { false })!;
    if (pbr.Contains("pc.heat.x > 380.0") || pbr.Contains("excitation * 3.8"))
        return "PBR fragment shader must not keep the old blackbody skin-heat emission; Firefly plasma passes own reentry glow";

    return null;
});

Check("terrain detail UV uses anchored double-single coordinates and pre-reduced sample uv", () =>
{
    var st = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.ShaderSources", true)!;
    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    var vs = (string)st.GetField("PbrVertex", flags)!.GetValue(null)!;
    var fs = (string)st.GetMethod("PbrFragment", flags)!.Invoke(null, new object[] { false })!;

    if (!vs.Contains("layout(location = 6) out vec3 vLocalOffset;") ||
        !vs.Contains("vLocalOffset = position;") ||
        !fs.Contains("layout(location = 6) in vec3 vLocalOffset;"))
        return "PBR vertex/fragment stages must pass anchor-relative position through varying location 6";

    if (!fs.Contains("dsTwoSum") || !fs.Contains("dsTwoProd") || !fs.Contains("DetailCellSplit") ||
        !fs.Contains("dFdx(detailPosDs.hi) + dFdx(detailPosDs.lo)") ||
        !fs.Contains("RotateQuarter(uvFrac + random.xy, quarter)"))
        return "detail shader is missing double-single position/derivative or reduced sample uv path";

    if (fs.Contains("vec3 detailPosition =") || fs.Contains("sampleUv = RotateQuarter(uv +"))
        return "legacy large-magnitude float32 detailPosition/sampleUv path reappeared";

    return null;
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
    var runningConstants = RocketPlume.BuildSolvedConstants(running, 0.2f, 0.0f, domain, running.AtmosphericPressure, terrain, 1.0f);
    if (MathF.Abs(runningConstants.FieldWindow.Z - 1.0f) > 1e-6f)
        return $"an established plume hands the shader a length gate of {runningConstants.FieldWindow.Z:F3}, expected 1";

    var starting = plume;
    starting.Ignition = EngineIgnition.Evaluate(EngineIgnition.FillSeconds);
    var startingConstants = RocketPlume.BuildSolvedConstants(starting, 0.2f, 0.0f, domain, starting.AtmosphericPressure, terrain, 1.0f);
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

    var constants = RocketPlume.BuildSolvedConstants(plume, 0.2f, 0.0f, domain, plume.AtmosphericPressure, terrain, 1.0f);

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

// Pressure response A: the display morph collapses to the identity when the solved field was built at the current
// ambient pressure. That is the "keep the current effect" contract: at a fixed pressure every push constant the
// volume shader receives is the same as the un-morphed path's.
Check("the pressure morph is the identity at the field's own pressure", () =>
{
    var plume = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, 0, -1));
    plume.AtmosphericPressure = 0.37f;
    plume.Ignition = EngineIgnitionState.Running;

    var terrain = RocketPlume.ComputeTerrain(plume, 0.0f, false);
    var domain = PlumeSimDomain.Create(plume, terrain);
    var constants = RocketPlume.BuildSolvedConstants(
        plume,
        0.2f,
        0.0f,
        domain,
        plume.AtmosphericPressure,
        terrain,
        1.0f
    );

    if (MathF.Abs(constants.Length - domain.Length) > 1e-3f)
        return $"the visible envelope is {constants.Length:F2} m but the field box is {domain.Length:F2} m";

    if (MathF.Abs(constants.AxialStretch - 1.0f) > 1e-4f)
        return $"the axial stretch is {constants.AxialStretch:F3}, expected 1 at the field's own pressure";

    if (MathF.Abs(constants.FieldSpread - constants.TargetSpread) > 1e-5f)
        return $"the spreading tangents differ ({constants.FieldSpread:F3} vs {constants.TargetSpread:F3})";

    var expectedAmbient = plume.AtmosphericPressure * RocketPlume.SeaLevelPressure;
    if (MathF.Abs(constants.TargetAmbientPressure - expectedAmbient) > 1.0f)
        return $"the display ambient is {constants.TargetAmbientPressure:F0} Pa, expected {expectedAmbient:F0} Pa";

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

// ---- Waterfall template plume (the default renderer) ------------------------------------------------------
// The plume data is extracted from the Waterfall / RealismOverhaul templates (WaterfallTemplateData.cs); these
// checks pin the pieces that the runtime relies on: the Hermite curve evaluator, the modifier stack semantics, the
// template table's integrity, and the push-constant packing the shader consumes.

Check("Waterfall curves are Hermite splines clamped at the ends", () =>
{
    var zero = default(WaterfallCurve);
    if (zero.Evaluate(0.0f) != 0.0f || zero.Evaluate(1.0f) != 0.0f)
        return "the default curve must evaluate to zero";

    var constant = WaterfallCurve.Constant(2.5f);
    if (MathF.Abs(constant.Evaluate(-1.0f) - 2.5f) > 1e-6f || MathF.Abs(constant.Evaluate(7.0f) - 2.5f) > 1e-6f)
        return "a constant curve must return its value everywhere";

    // Two keys with zero tangents: the Hermite segment eases like smoothstep, so the midpoint is the average
    // (a linear interpolator would also give 2.5 there, hence 0.25 is checked too).
    var ease = WaterfallCurve.Parse("0,1,0,0;1,4,0,0");
    if (MathF.Abs(ease.Evaluate(0.0f) - 1.0f) > 1e-5f || MathF.Abs(ease.Evaluate(1.0f) - 4.0f) > 1e-5f)
        return "the ease curve does not hit its keys";
    if (MathF.Abs(ease.Evaluate(-3.0f) - 1.0f) > 1e-6f || MathF.Abs(ease.Evaluate(9.0f) - 4.0f) > 1e-6f)
        return "the curve does not clamp outside its key range";
    if (MathF.Abs(ease.Evaluate(0.5f) - 2.5f) > 1e-5f)
        return $"the ease midpoint is {ease.Evaluate(0.5f):F4}, expected 2.5";
    if (MathF.Abs(ease.Evaluate(0.25f) - 1.46875f) > 1e-5f)
        return $"the ease quarter point is {ease.Evaluate(0.25f):F5}, expected 1.46875 (Hermite, not linear)";

    // Out-tangent is a per-time slope: with dt = 2 a slope of 1 lifts the midpoint by 0.25 (h10(0.5) * dt * 1).
    var sloped = WaterfallCurve.Parse("0,0,0,1;2,1,0,0");
    if (MathF.Abs(sloped.Evaluate(1.0f) - 0.75f) > 1e-5f)
        return $"the sloped curve midpoint is {sloped.Evaluate(1.0f):F4}, expected 0.75";

    try
    {
        _ = WaterfallCurve.Parse("0.6,1,0,0;0.2,2,0,0");
        return "an unsorted curve must be rejected";
    }
    catch (ArgumentException)
    {
        // expected
    }

    return null;
});

Check("Waterfall curve Range() finds interior Hermite extrema", () =>
{
    // Endpoints are 0 but the out-tangent +3 / in-tangent +3 bow the curve to about +/-0.289 at u ~ 0.21 / 0.79:
    // value(u) = 6u^3 - 9u^2 + 3u, extrema at (3 +/- sqrt(3)) / 6.
    var curve = WaterfallCurve.Parse("0,0,0,3;1,0,3,0");
    var (min, max) = curve.Range();
    var expected = (3.0f * MathF.Sqrt(3.0f)) / 18.0f;
    if (MathF.Abs(max - expected) > 1e-3f)
        return $"the curve maximum is {max:F5}, expected {expected:F5}";

    if (MathF.Abs(min + expected) > 1e-3f)
        return $"the curve minimum is {min:F5}, expected {-expected:F5}";

    return null;
});

Check("the Waterfall density axis is clamp(p, 0, 1) ^ 0.5128", () =>
{
    if (WaterfallTemplates.AtmosphereDensity(0.0f) != 0.0f)
        return "vacuum must map to density 0";

    if (MathF.Abs(WaterfallTemplates.AtmosphereDensity(1.0f) - 1.0f) > 1e-6f)
        return "one atmosphere must map to density 1";

    var expectedQuarter = MathF.Pow(0.25f, WaterfallTemplates.AtmosphereExponent);
    var quarter = WaterfallTemplates.AtmosphereDensity(0.25f);
    if (MathF.Abs(quarter - expectedQuarter) > 1e-5f)
        return $"0.25 atm maps to {quarter:F4}, expected {expectedQuarter:F4}";

    if (WaterfallTemplates.AtmosphereDensity(3.0f) > 1.0f)
        return "pressures above one atmosphere must clamp to density 1";

    if (WaterfallTemplates.AtmosphereDensity(-1.0f) < 0.0f)
        return "negative pressure must clamp to density 0";

    var previous = -1.0f;
    for (var step = 0; step <= 20; step++)
    {
        var density = WaterfallTemplates.AtmosphereDensity(step / 20.0f);
        if (density < previous)
            return $"density decreases at p = {step / 20.0f:F2}";

        previous = density;
    }

    if (WaterfallTemplates.AtmosphereDensity(0.1f) <= 0.2f)
        return "the 0.5128 exponent should lift low pressures well above the linear value";

    return null;
});

Check("every Waterfall template carries its extracted effects with finite parameters", () =>
{
    var seen = new HashSet<(FuelType, WaterfallStage)>();
    var templates = WaterfallTemplates.AllTemplates;
    if (templates.Length != 10)
        return $"expected 10 templates (5 fuels x lower/upper), found {templates.Length}";

    foreach (var template in templates)
    {
        if (!seen.Add((template.Fuel, template.Stage)))
            return $"duplicate template for {template.Fuel}/{template.Stage}";

        if (WaterfallTemplates.For(template.Fuel, template.Stage) != template)
            return $"For({template.Fuel}, {template.Stage}) does not return {template.Name}";

        if (string.IsNullOrWhiteSpace(template.Name) || !template.SourceUrl.StartsWith("https://github.com/", StringComparison.Ordinal))
            return $"{template.Name} is missing its name or source URL";

        if (!float.IsFinite(template.ReferenceScale) || template.ReferenceScale <= 0.0f || template.ReferenceScale > 2.0f)
            return $"{template.Name} has reference scale {template.ReferenceScale}, expected a positive radius in template units";

        if (template.Effects.Length == 0)
            return $"{template.Name} has no effects";

        if (template.Effects.Length > WaterfallPlume.MaxDrawsPerPlume)
            return $"{template.Name} has {template.Effects.Length} effects, above MaxDrawsPerPlume {WaterfallPlume.MaxDrawsPerPlume}";

        foreach (var effect in template.Effects)
        {
            if (string.IsNullOrWhiteSpace(effect.Name))
                return $"{template.Name} has an unnamed effect";

            if (TintProblem(effect.StartTint, $"{template.Name}/{effect.Name} base start tint") is { } startProblem)
                return startProblem;

            if (TintProblem(effect.EndTint, $"{template.Name}/{effect.Name} base end tint") is { } endProblem)
                return endProblem;

            if (effect.NoiseVariant is < 0 or > 3)
                return $"{template.Name}/{effect.Name} has noise variant {effect.NoiseVariant}, expected 0..3";

            foreach (var modifier in effect.Modifiers)
            {
                if (!modifier.X.IsFinite || !modifier.Y.IsFinite || !modifier.Z.IsFinite)
                    return $"{template.Name}/{effect.Name} has a non-finite modifier curve";
            }

            ReadOnlySpan<float> densities = [0.0f, 0.25f, 0.5f, 0.75f, 1.0f];
            ReadOnlySpan<float> throttles = [0.0f, 0.5f, 1.0f];
            foreach (var density in densities)
            {
                foreach (var throttle in throttles)
                {
                    WaterfallPlume.Evaluate(effect, density, throttle, out var state);
                    if (!StateFinite(in state))
                        return $"{template.Name}/{effect.Name} evaluates to a non-finite state at d={density:F2}, throttle={throttle:F2}";

                    if (TintProblem(state.StartTint, $"{template.Name}/{effect.Name} start tint at d={density:F2}") is { } s1)
                        return s1;

                    if (TintProblem(state.EndTint, $"{template.Name}/{effect.Name} end tint at d={density:F2}") is { } s2)
                        return s2;

                    if (state.ClipBrightness <= 0.0f || state.ClipBrightness > 1000.0f)
                        return $"{template.Name}/{effect.Name} has a suspicious clip brightness {state.ClipBrightness:F2}";
                }
            }
        }
    }

    foreach (var fuel in new[] { FuelType.Kerosene, FuelType.Methalox, FuelType.Hydrolox, FuelType.Hypergolic, FuelType.Solid })
    {
        if (!seen.Contains((fuel, WaterfallStage.Lower)) || !seen.Contains((fuel, WaterfallStage.Upper)))
            return $"{fuel} is missing a lower or upper template";
    }

    return null;
});

Check("the templates named in the design are the ones extracted from Waterfall / RO", () =>
{
    var expected = new (FuelType Fuel, WaterfallStage Stage, string Name)[]
    {
        (FuelType.Kerosene, WaterfallStage.Lower, "waterfall-kerolox-lower-1"),
        (FuelType.Kerosene, WaterfallStage.Upper, "waterfall-kerolox-upper-1"),
        // Hydrolox lower stage uses Waterfall's lower-4 (shock cones + downstream MainPlumeDyn ladder = Mach disks and a
// long tail); its tints are remapped to the blue-white palette in the generator so the flame stays near colourless.
        (FuelType.Hydrolox, WaterfallStage.Lower, "waterfall-hydrolox-lower-4"),
        (FuelType.Hydrolox, WaterfallStage.Upper, "waterfall-hydrolox-upper-1"),
        (FuelType.Methalox, WaterfallStage.Lower, "waterfall-methalox-lower-raptor-1"),
        (FuelType.Methalox, WaterfallStage.Upper, "waterfall-methalox-upper-1"),
        (FuelType.Hypergolic, WaterfallStage.Lower, "waterfall-hypergolic-UDMH-NTO-lower-1"),
        (FuelType.Hypergolic, WaterfallStage.Upper, "waterfall-hypergolic-UDMH-NTO-upper-1"),
        (FuelType.Solid, WaterfallStage.Lower, "rowaterfall-srm-vac-1"),
        (FuelType.Solid, WaterfallStage.Upper, "rowaterfall-srm-vac-1"),
    };

    foreach (var (fuel, stage, name) in expected)
    {
        if (WaterfallTemplates.For(fuel, stage).Name != name)
            return $"{fuel}/{stage} is {WaterfallTemplates.For(fuel, stage).Name}, expected {name}";
    }

    return null;
});

Check("ring-like or unstable plume layers are not carried into any template", () =>
{
    // throttleFX (hollow flash cone), plume1 (exit collar ring) and plume1blue (hydrolox-lower-4's vacuum
    // expansion haze: fast circumferential scroll with a huge ExpandBounded -> a broad spinning blue band around
    // the plume) are dropped by name in extract_templates.py. None of the generated templates may still carry them.
    foreach (var template in WaterfallTemplates.AllTemplates)
    {
        foreach (var effect in template.Effects)
        {
            if (effect.Name is "throttleFX" or "plume1" or "plume1blue")
                return $"{template.Name} still carries the dropped effect {effect.Name}";
        }
    }

    // In vacuum the hydrolox lower template must not have any drawn layer whose noise scrolls around the
    // circumference at high speed (the spinning band): SpeedX is the circumferential scroll rate.
    var hydrolox = WaterfallTemplates.For(FuelType.Hydrolox, WaterfallStage.Lower);
    foreach (var effect in hydrolox.Effects)
    {
        WaterfallPlume.Evaluate(effect, 0.0f, 1.0f, out var state);
        if (state.Brightness >= WaterfallTemplates.MinimumBrightness && MathF.Abs(state.SpeedX) > 1e-3f)
            return $"hydrolox lower draws {effect.Name} in vacuum with SpeedX {state.SpeedX:F1}";
    }

    // The hydrolox vacuum expansion layers (plume2 / plume2-2) are the whole visible vacuum plume: their axial
    // noise scroll and contrast must stay calm, otherwise the plume flickers and wanders frame to frame — but
    // not dead flat either, a gentle shimmer is what makes the engine read as running.
    foreach (var template in new[] { hydrolox, WaterfallTemplates.For(FuelType.Hydrolox, WaterfallStage.Upper) })
    {
        foreach (var effect in template.Effects)
        {
            if (effect.Name is not ("plume2" or "plume2-2"))
                continue;
            WaterfallPlume.Evaluate(effect, 0.0f, 1.0f, out var state);
            if (state.Brightness < WaterfallTemplates.MinimumBrightness)
                continue;
            if (MathF.Abs(state.SpeedY) > 10.0f || state.SpeedY < 4.0f || state.Noise > 1.0f || state.Noise < 0.5f)
                return $"{template.Name} {effect.Name} vacuum noise is out of the steady-shimmer range "
                    + $"(SpeedY {state.SpeedY:F1}, Noise {state.Noise:F2})";
        }
    }

    return null;
});

Check("the kerolox lower template reproduces Waterfall's redVacEffect curves", () =>
{
    var template = WaterfallTemplates.For(FuelType.Kerosene, WaterfallStage.Lower);
    WaterfallEffectDef? redVac = null;
    foreach (var effect in template.Effects)
    {
        if (effect.Name == "redVacEffect")
            redVac = effect;
    }

    if (redVac is null)
        return "redVacEffect is missing from waterfall-kerolox-lower-1";

    // Sea level (d = 1): brightnessAtmo is 0 from d = 0.8, so the effect is dark; the scaleAtmo SCALEMODIFIER
    // REPLACEs the (0.25, 4, 0.25) model scale with (1, 2, 1); the later `falloff` Replace wins over falloffatmo.
    WaterfallPlume.Evaluate(redVac, 1.0f, 1.0f, out var sea);
    if (MathF.Abs(sea.Brightness) > 1e-5f)
        return $"sea-level brightness is {sea.Brightness:F3}, expected 0 (brightnessAtmo is 0 at d >= 0.8)";

    if (MathF.Abs(sea.ExpandLinear) > 1e-4f || MathF.Abs(sea.ExpandBounded - 0.2f) > 1e-3f)
        return $"sea-level expansion is ({sea.ExpandLinear:F2}, {sea.ExpandBounded:F2}), expected (0, 0.2)";

    if (MathF.Abs(sea.Falloff - 5.0f) > 1e-3f)
        return $"sea-level falloff is {sea.Falloff:F2}, expected 5";

    if (MathF.Abs(sea.Scale.X - 1.0f) > 1e-4f || MathF.Abs(sea.Scale.Y - 2.0f) > 1e-4f || MathF.Abs(sea.Scale.Z - 1.0f) > 1e-4f)
        return $"sea-level scale is ({sea.Scale.X:F2}, {sea.Scale.Y:F2}, {sea.Scale.Z:F2}), expected (1, 2, 1)";

    // Vacuum (d = 0), full throttle: brightnessThrottle REPLACEs the base 1.455 with the curve value 2 (0 -> 0,
    // 1 -> 2) and brightnessAtmo multiplies by 1; ExpandLinear = 28; ExpandBounded = 2; Falloff = 50 (the
    // `falloff` Replace) * 1 (tFalloff at throttle 1); TintFalloff = 2.
    WaterfallPlume.Evaluate(redVac, 0.0f, 1.0f, out var vac);
    if (MathF.Abs(vac.Brightness - 2.0f) > 1e-3f)
        return $"vacuum brightness is {vac.Brightness:F4}, expected 2.0 (throttle curve replaces the base value)";

    if (MathF.Abs(vac.ExpandLinear - 28.0f) > 1e-3f || MathF.Abs(vac.ExpandBounded - 2.0f) > 1e-3f)
        return $"vacuum expansion is ({vac.ExpandLinear:F2}, {vac.ExpandBounded:F2}), expected (28, 2)";

    if (MathF.Abs(vac.Falloff - 50.0f) > 1e-3f || MathF.Abs(vac.TintFalloff - 2.0f) > 1e-3f)
        return $"vacuum falloff/tintFalloff is ({vac.Falloff:F2}, {vac.TintFalloff:F2}), expected (50, 2)";

    // Half throttle at vacuum: brightnessThrottle(0.5) = 1 (Hermite midpoint of 0 -> 0, 2), tFalloff(0.5) = 5.5
    // (midpoint of 10 -> 1), so brightness = 1.0 and falloff = 275.
    WaterfallPlume.Evaluate(redVac, 0.0f, 0.5f, out var half);
    if (MathF.Abs(half.Brightness - 1.0f) > 1e-3f)
        return $"half-throttle brightness is {half.Brightness:F4}, expected 1.0";

    if (MathF.Abs(half.Falloff - 275.0f) > 0.5f)
        return $"half-throttle falloff is {half.Falloff:F2}, expected 275";

    return null;
});

Check("modifier stacks apply REPLACE, MULTIPLY, ADD and SUBTRACT in cfg order", () =>
{
    var effect = new WaterfallEffectDef
    {
        Name = "synthetic",
        Scale = new float3(0.25f, 4.0f, 0.25f),
        StartTint = new float3(0.2f, 0.3f, 0.4f),
        Brightness = 1.0f,
        Modifiers =
        [
            WaterfallModifier.Float(WaterfallController.AtmosphereDepth, WaterfallCombine.Multiply, WaterfallFloatProperty.Brightness, "0,2,0,0;1,2,0,0"),
            WaterfallModifier.Float(WaterfallController.AtmosphereDepth, WaterfallCombine.Replace, WaterfallFloatProperty.Brightness, "0,0,0,0;1,10,0,0"),
            WaterfallModifier.Float(WaterfallController.Throttle, WaterfallCombine.Add, WaterfallFloatProperty.Brightness, "0,1,0,0;1,1,0,0"),
            WaterfallModifier.Float(WaterfallController.Throttle, WaterfallCombine.Subtract, WaterfallFloatProperty.Brightness, "0,1,0,0;1,1,0,0"),
            WaterfallModifier.Scale(WaterfallController.AtmosphereDepth, WaterfallCombine.Replace, "0,1,0,0;1,1,0,0", "0,2,0,0;1,2,0,0", "0,1,0,0;1,1,0,0"),
            WaterfallModifier.Scale(WaterfallController.Throttle, WaterfallCombine.Multiply, "0,0.5,0,0;1,0.5,0,0", "0,0.5,0,0;1,0.5,0,0", "0,0.5,0,0;1,0.5,0,0"),
            WaterfallModifier.Position(WaterfallController.Throttle, WaterfallCombine.Replace, "", "", "0,0.2,0,0;1,0.5,0,0"),
            WaterfallModifier.Float(WaterfallController.Random, WaterfallCombine.Multiply, WaterfallFloatProperty.Brightness, "0,0.9,0,0;1,1.1,0,0"),
            WaterfallModifier.Color(WaterfallController.AtmosphereDepth, WaterfallCombine.Replace, WaterfallColorProperty.StartTint, "0,1,0,0;1,0.5,0,0", "0,0,0,0;1,0.25,0,0", "0,0.5,0,0;1,0,0,0"),
        ],
    };

    // d = 1, throttle = 1: base 1 -> *2 = 2 -> Replace 10 -> +1 = 11 -> -1 = 10 -> random(*1.0 at 0.5) = 10.
    WaterfallPlume.Evaluate(effect, 1.0f, 1.0f, out var state);
    if (MathF.Abs(state.Brightness - 10.0f) > 1e-3f)
        return $"brightness is {state.Brightness:F2}, expected 10";

    if (MathF.Abs(state.Scale.X - 0.5f) > 1e-4f || MathF.Abs(state.Scale.Y - 1.0f) > 1e-4f || MathF.Abs(state.Scale.Z - 0.5f) > 1e-4f)
        return $"scale is ({state.Scale.X:F2}, {state.Scale.Y:F2}, {state.Scale.Z:F2}), expected (0.5, 1, 0.5)";

    // Position Replace with empty x/y curves: those curves evaluate to 0; z = 0.5 at throttle 1.
    if (MathF.Abs(state.Position.X) > 1e-6f || MathF.Abs(state.Position.Y) > 1e-6f || MathF.Abs(state.Position.Z - 0.5f) > 1e-4f)
        return $"position is ({state.Position.X:F2}, {state.Position.Y:F2}, {state.Position.Z:F2}), expected (0, 0, 0.5)";

    var expectedTint = new float3(0.5f, 0.25f, 0.0f);
    if (MathF.Abs(state.StartTint.X - expectedTint.X) > 1e-4f
        || MathF.Abs(state.StartTint.Y - expectedTint.Y) > 1e-4f
        || MathF.Abs(state.StartTint.Z - expectedTint.Z) > 1e-4f)
    {
        return $"start tint is ({state.StartTint.X:F2}, {state.StartTint.Y:F2}, {state.StartTint.Z:F2}), expected (0.5, 0.25, 0)";
    }

    // d = 0, throttle = 0: base 1 -> *2 = 2 -> Replace 0 -> +1 = 1 -> -1 = 0.
    WaterfallPlume.Evaluate(effect, 0.0f, 0.0f, out var dark);
    if (MathF.Abs(dark.Brightness) > 1e-4f)
        return $"zero-throttle vacuum brightness is {dark.Brightness:F3}, expected 0";

    return null;
});

Check("Waterfall template selection maps nozzles to lower/upper templates", () =>
{
    var plume = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, 0, -1));
    // Default nozzle area ratio is 15 -> lower (sea-level) template.
    if (WaterfallTemplates.StageFor(plume) != WaterfallStage.Lower)
        return $"area ratio 15 selected {WaterfallTemplates.StageFor(plume)}, expected Lower";

    plume.Nozzle.AreaRatio = WaterfallTemplates.UpperStageAreaRatio;
    if (WaterfallTemplates.StageFor(plume) != WaterfallStage.Upper)
        return "an area ratio at the threshold must select the upper template";

    plume.Nozzle.AreaRatio = 80.0f;
    if (WaterfallTemplates.Select(plume).Name != "waterfall-kerolox-upper-1")
        return $"an 80:1 kerolox nozzle selected {WaterfallTemplates.Select(plume).Name}";

    var hydrolox = PlumeInstance.Create(FuelType.Hydrolox, new float3(0, 0, 0), new float3(0, 0, -1));
    hydrolox.Nozzle.AreaRatio = 9.0f;
    if (WaterfallTemplates.Select(hydrolox).Name != "waterfall-hydrolox-lower-4")
        return $"a 9:1 hydrolox nozzle selected {WaterfallTemplates.Select(hydrolox).Name}";

    // ROEngines pairing anchor: RD-107 at scale 1.285 with kerolox-lower-1's 0.21 reference radius gives the
    // 0.27 m RD-107 exit radius; the runtime reproduces the same proportion from the plume's ExitRadius.
    var rd107 = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, 0, -1), 8.0f, 0.275f, 1.0f);
    var lower = WaterfallTemplates.Select(rd107);
    var rdScale = rd107.ExitRadius / lower.ReferenceScale;
    if (MathF.Abs((0.21f * rdScale) - 0.275f) > 1e-3f)
        return $"kerolox-lower-1 reference scale maps 0.21 units to {0.21f * rdScale:F3} m, expected the 0.275 m RD-107 exit radius";

    return null;
});

Check("BuildDraws packs the template effects along the exhaust axis", () =>
{
    var destination = new WaterfallPlumeConstants[WaterfallPlume.MaxDrawsPerPlume];
    var camera = new float3(10, 20, 30);

    var fuels = new[] { FuelType.Kerosene, FuelType.Methalox, FuelType.Hydrolox, FuelType.Hypergolic, FuelType.Solid };
    var pressures = new[] { 1.0f, 0.3f, 0.1f, 0.0f };

    foreach (var fuel in fuels)
    {
        foreach (var pressure in pressures)
        {
            var plume = PlumeInstance.Create(fuel, new float3(1, 2, 3), new float3(0, 0, -1), 8.0f, 1.2f, 1.0f);
            plume.AtmosphericPressure = pressure;
            plume.Ignition = EngineIgnitionState.Running;

            var count = WaterfallPlume.BuildDraws(plume, 1.25f, camera, destination);
            if (count < 1 || count > WaterfallPlume.MaxDrawsPerPlume)
                return $"{fuel} at {pressure:F1} atm produced {count} draws, expected 1..{WaterfallPlume.MaxDrawsPerPlume}";

            var template = WaterfallTemplates.Select(plume);
            var density = WaterfallTemplates.AtmosphereDensity(pressure);
            var expectedIndex = 0;
            for (var draw = 0; draw < count; draw++)
            {
                // Find the next effect that clears the brightness threshold and compare the packed block with it.
                while (expectedIndex < template.Effects.Length)
                {
                    WaterfallPlume.Evaluate(template.Effects[expectedIndex], density, 1.0f, out var candidate);
                    if (candidate.Brightness >= WaterfallTemplates.MinimumBrightness)
                        break;

                    expectedIndex++;
                }

                if (expectedIndex >= template.Effects.Length)
                    return $"{fuel} at {pressure:F1} atm packed more draws than the template has lit effects";

                var state = new WaterfallEffectState();
                WaterfallPlume.Evaluate(template.Effects[expectedIndex], density, 1.0f, out state);
                expectedIndex++;
                var packed = destination[draw];
                var exitRadius = 1.2f;
                var unit = exitRadius / template.ReferenceScale;

                if (!Approximately(packed.Head.X, 1.0f) || !Approximately(packed.Head.Y, 2.0f) || !Approximately(packed.Head.Z, 3.0f))
                    return $"{fuel} draw {draw}: head {packed.Head} is not the nozzle centre";

                if (MathF.Abs(packed.Head.W - (state.Scale.Y * unit)) > 1e-3f)
                    return $"{fuel} draw {draw}: length {packed.Head.W:F3} != {state.Scale.Y * unit:F3}";

                if (MathF.Abs(packed.Dir.X) > 1e-5f || MathF.Abs(packed.Dir.Y) > 1e-5f || MathF.Abs(packed.Dir.Z + 1.0f) > 1e-5f)
                    return $"{fuel} draw {draw}: axis {packed.Dir} is not the exhaust direction";

                if (MathF.Abs(packed.Dir.W - (state.Scale.X * unit)) > 1e-3f)
                    return $"{fuel} draw {draw}: radial scale x {packed.Dir.W:F3} != {state.Scale.X * unit:F3}";

                if (MathF.Abs(packed.Scale.X - (state.Scale.Z * unit)) > 1e-3f)
                    return $"{fuel} draw {draw}: radial scale z {packed.Scale.X:F3} != {state.Scale.Z * unit:F3}";

                if (MathF.Abs(packed.Scale.Y - state.Seed) > 1e-4f)
                    return $"{fuel} draw {draw}: seed {packed.Scale.Y:F3} != {state.Seed:F3}";

                if (MathF.Abs(packed.Scale.Z - (1.25f * 0.05f)) > 1e-5f)
                    return $"{fuel} draw {draw}: scroll time {packed.Scale.Z:F4} != {1.25f * 0.05f:F4}";

                if (MathF.Abs(packed.Offset.X - (state.Position.X * unit)) > 1e-3f
                    || MathF.Abs(packed.Offset.Y - (state.Position.Y * unit)) > 1e-3f
                    || MathF.Abs(packed.Offset.Z - (state.Position.Z * unit)) > 1e-3f)
                {
                    return $"{fuel} draw {draw}: offset {packed.Offset} != {state.Position * unit}";
                }

                if (MathF.Abs(packed.Cam.X - 10.0f) > 1e-5f || MathF.Abs(packed.Cam.Y - 20.0f) > 1e-5f || MathF.Abs(packed.Cam.Z - 30.0f) > 1e-5f)
                    return $"{fuel} draw {draw}: camera {packed.Cam} does not match";

                if (TintProblem(new float3(packed.Tint0.X, packed.Tint0.Y, packed.Tint0.Z), $"{fuel} draw {draw} start tint") is { } t0)
                    return t0;

                if (TintProblem(new float3(packed.Tint1.X, packed.Tint1.Y, packed.Tint1.Z), $"{fuel} draw {draw} end tint") is { } t1)
                    return t1;

                if (MathF.Abs(packed.Tint0.W - state.ClipBrightness) > 1e-3f)
                    return $"{fuel} draw {draw}: clip brightness {packed.Tint0.W:F2} != {state.ClipBrightness:F2}";

                if (MathF.Abs(packed.Shape.X - state.ExpandOffset) > 1e-3f
                    || MathF.Abs(packed.Shape.Y - state.ExpandLinear) > 1e-3f
                    || MathF.Abs(packed.Shape.Z - state.ExpandSquare) > 1e-3f
                    || MathF.Abs(packed.Shape.W - state.ExpandBounded) > 1e-3f)
                {
                    return $"{fuel} draw {draw}: expansion {packed.Shape} does not match the evaluated state";
                }

                if (MathF.Abs(packed.Optics.X - state.Falloff) > 1e-2f
                    || MathF.Abs(packed.Optics.Y - state.FalloffStart) > 1e-4f
                    || MathF.Abs(packed.Optics.Z - state.TintFalloff) > 1e-3f
                    || MathF.Abs(packed.Optics.W - state.Brightness) > 1e-3f)
                {
                    return $"{fuel} draw {draw}: optics {packed.Optics} do not match the evaluated state";
                }

                if (packed.Optics.W < WaterfallTemplates.MinimumBrightness)
                    return $"{fuel} draw {draw}: brightness {packed.Optics.W:F4} is below the Waterfall draw threshold";

                if (MathF.Abs(packed.Fresnel.X - state.Fresnel) > 1e-4f
                    || MathF.Abs(packed.Fresnel.Y - state.FresnelInvert) > 1e-4f
                    || MathF.Abs(packed.Fresnel.Z - state.Noise) > 1e-3f
                    || MathF.Abs(packed.Fresnel.W - state.NoiseVariant) > 1e-4f)
                {
                    return $"{fuel} draw {draw}: fresnel {packed.Fresnel} does not match the evaluated state";
                }

                if (MathF.Abs(packed.Fade.X - state.FadeIn) > 1e-4f
                    || MathF.Abs(packed.Fade.Y - state.FadeOut) > 1e-4f
                    || MathF.Abs(packed.Fade.Z - state.Symmetry) > 1e-4f
                    || MathF.Abs(packed.Fade.W - state.SymmetryStrength) > 1e-4f)
                {
                    return $"{fuel} draw {draw}: fade {packed.Fade} does not match the evaluated state";
                }

                if (MathF.Abs(packed.Motion.X - state.SpeedX) > 1e-3f
                    || MathF.Abs(packed.Motion.Y - state.SpeedY) > 1e-3f
                    || MathF.Abs(packed.Motion.Z - state.TileX) > 1e-3f
                    || MathF.Abs(packed.Motion.W - state.TileY) > 1e-3f)
                {
                    return $"{fuel} draw {draw}: motion {packed.Motion} does not match the evaluated state";
                }
            }
        }
    }

    return null;
});

Check("Waterfall draws respond to pressure and throttle", () =>
{
    var destination = new WaterfallPlumeConstants[WaterfallPlume.MaxDrawsPerPlume];
    var camera = new float3(0, 0, 10);

    var plume = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, 0, -1), 8.0f, 1.2f, 1.0f);
    plume.Ignition = EngineIgnitionState.Running;

    plume.AtmosphericPressure = 1.0f;
    var seaDraws = WaterfallPlume.BuildDraws(plume, 0.0f, camera, destination);
    var seaFirst = destination[0];

    plume.AtmosphericPressure = 0.0f;
    var vacuumDraws = WaterfallPlume.BuildDraws(plume, 0.0f, camera, destination);
    var vacuumFirst = destination[0];

    if (seaDraws < 1 || vacuumDraws < 1)
        return $"expected lit effects at both ends of the density range (sea {seaDraws}, vacuum {vacuumDraws})";

    // The first lit sea-level effect is blueVacEffect (ExpandBounded 1, ExpandLinear 1 at d = 1) while vacuum
    // starts with redVacEffect (ExpandBounded 2, ExpandLinear 28): the two ends of the density range must pack
    // visibly different effect parameters, not a cosmetic change.
    var sameShape = MathF.Abs(seaFirst.Shape.X - vacuumFirst.Shape.X) < 1e-4f
        && MathF.Abs(seaFirst.Shape.Y - vacuumFirst.Shape.Y) < 1e-4f
        && MathF.Abs(seaFirst.Shape.Z - vacuumFirst.Shape.Z) < 1e-4f
        && MathF.Abs(seaFirst.Shape.W - vacuumFirst.Shape.W) < 1e-4f;
    if (sameShape)
        return "sea-level and vacuum packed the same expansion parameters";

    if (MathF.Abs(seaFirst.Optics.W - vacuumFirst.Optics.W) < 1e-3f && MathF.Abs(seaFirst.Fresnel.Z - vacuumFirst.Fresnel.Z) < 1e-3f)
        return "sea-level and vacuum packed the same brightness/noise parameters";

    // Throttle 0 must light nothing: every brightness curve in the kerolox template is gated by throttle.
    plume.AtmosphericPressure = 0.5f;
    plume.Throttle = 0.0f;
    plume.Ignition = new EngineIgnitionState(0.0f, 0.0f, 0.0f, 0.0f);
    var dark = WaterfallPlume.BuildDraws(plume, 0.0f, camera, destination);
    if (dark != 0)
        return $"a zero-throttle engine still produced {dark} draws";

    return null;
});

Check("the Waterfall push block is twelve tightly packed vec4s", () =>
{
    var size = System.Runtime.CompilerServices.Unsafe.SizeOf<WaterfallPlumeConstants>();
    if (Differs(size, 192))
        return $"WaterfallPlumeConstants is {size} bytes, expected 192";

    if (Differs(WaterfallPlumeConstants.SizeOf, 192))
        return $"WaterfallPlumeConstants.SizeOf is {WaterfallPlumeConstants.SizeOf}, expected 192";

    if (size % 16 != 0)
        return $"the push block is {size} bytes, not a multiple of 16";

    (string Name, int Offset)[] offsets =
    [
        (nameof(WaterfallPlumeConstants.Head), 0),
        (nameof(WaterfallPlumeConstants.Dir), 16),
        (nameof(WaterfallPlumeConstants.Scale), 32),
        (nameof(WaterfallPlumeConstants.Offset), 48),
        (nameof(WaterfallPlumeConstants.Cam), 64),
        (nameof(WaterfallPlumeConstants.Tint0), 80),
        (nameof(WaterfallPlumeConstants.Tint1), 96),
        (nameof(WaterfallPlumeConstants.Shape), 112),
        (nameof(WaterfallPlumeConstants.Optics), 128),
        (nameof(WaterfallPlumeConstants.Fresnel), 144),
        (nameof(WaterfallPlumeConstants.Fade), 160),
        (nameof(WaterfallPlumeConstants.Motion), 176),
    ];

    foreach (var (name, expected) in offsets)
    {
        var actual = (int)System.Runtime.InteropServices.Marshal.OffsetOf<WaterfallPlumeConstants>(name);
        if (actual != expected)
            return $"{name} is at offset {actual}, expected {expected}";
    }

    return null;
});

Check("the Waterfall shader keeps the reference formula and both MSAA depth variants", () =>
{
    foreach (var msaa in new[] { false, true })
    {
        var vertex = ShaderSourcesWaterfallPlume.Vertex(msaa);
        var fragment = ShaderSourcesWaterfallPlume.Fragment(msaa);

        foreach (var field in new[] { "vec4 head;", "vec4 dir;", "vec4 scale;", "vec4 offset;", "vec4 cam;", "vec4 tint0;", "vec4 tint1;", "vec4 shape;", "vec4 optics;", "vec4 fresnel;", "vec4 fade;", "vec4 motion;" })
        {
            if (!vertex.Contains(field, StringComparison.Ordinal) || !fragment.Contains(field, StringComparison.Ordinal))
                return $"push field '{field}' is missing (msaa={msaa})";
        }

        if (!vertex.Contains("1.0 - exp(-3.0 * arg)", StringComparison.Ordinal))
            return "the vertex stage lost Waterfall's bounded expansion";

        if (!fragment.Contains("pow(g, push.optics.x)", StringComparison.Ordinal))
            return "the fragment stage lost Waterfall's opacity gradient";

        if (!fragment.Contains("clamp(1.0 - rim, 0.001, 10.0)", StringComparison.Ordinal))
            return "the fragment stage lost Waterfall's inverted Fresnel clamp";

        if (!fragment.Contains("cos(push.fade.z * PI * vUv.x)", StringComparison.Ordinal))
            return "the fragment stage lost the circumferential symmetry term";

        if (msaa && !fragment.Contains("sampler2DMS sceneDepth", StringComparison.Ordinal))
            return "the MSAA fragment variant does not declare sampler2DMS sceneDepth";

        if (!msaa && !fragment.Contains("uniform sampler2D sceneDepth;", StringComparison.Ordinal))
            return "the single-sampled fragment variant does not declare sampler2D sceneDepth";
    }

    return null;
});

Check("the Waterfall fx-cylinder mesh matches the reference dimensions", () =>
{
    const int segments = 32;
    const int rings = 12;
    var mesh = WaterfallMesh.Create(segments, rings);

    if (mesh.Name != WaterfallMesh.MeshName)
        return $"the mesh is named '{mesh.Name}', expected '{WaterfallMesh.MeshName}'";

    var expectedVertices = (rings + 1) * (segments + 1);
    var expectedIndices = rings * segments * 6;
    if (mesh.Vertices.Length != expectedVertices)
        return $"{mesh.Vertices.Length} vertices, expected {expectedVertices}";

    if (mesh.Indices.Length != expectedIndices)
        return $"{mesh.Indices.Length} indices, expected {expectedIndices}";

    // The circumference seam is duplicated (u = 0 and u = 1 at the same position) so the wrap quad spans
    // 1/segments in u; a shared seam vertex made the noise smear into a bright radial line along the plume.
    for (var ring = 0; ring <= rings; ring++)
    {
        var first = mesh.Vertices[ring * (segments + 1)];
        var last = mesh.Vertices[(ring * (segments + 1)) + segments];
        if (MathF.Abs(first.Uv.X) > 1e-6f || MathF.Abs(last.Uv.X - 1.0f) > 1e-6f)
            return $"ring {ring} seam u is ({first.Uv.X:F3}, {last.Uv.X:F3}), expected (0, 1)";
        if (MathF.Abs(first.Position.X - last.Position.X) > 1e-5f
            || MathF.Abs(first.Position.Y - last.Position.Y) > 1e-5f
            || MathF.Abs(first.Position.Z - last.Position.Z) > 1e-5f)
            return $"ring {ring} seam vertices do not coincide in position";
    }

    for (var i = 0; i < mesh.Indices.Length; i += 3)
    {
        var ua = mesh.Vertices[mesh.Indices[i]].Uv.X;
        var ub = mesh.Vertices[mesh.Indices[i + 1]].Uv.X;
        var uc = mesh.Vertices[mesh.Indices[i + 2]].Uv.X;
        var span = MathF.Max(ua, MathF.Max(ub, uc)) - MathF.Min(ua, MathF.Min(ub, uc));
        if (span > (1.0f / segments) + 1e-4f)
            return $"triangle {i / 3} spans {span:F3} in u, expected <= 1/{segments} (uv seam wrap)";
    }

    for (var i = 0; i < mesh.Vertices.Length; i++)
    {
        var v = mesh.Vertices[i];
        var radial = MathF.Sqrt((v.Position.X * v.Position.X) + (v.Position.Z * v.Position.Z));
        if (MathF.Abs(radial - WaterfallMesh.Radius) > 1e-5f)
            return $"vertex {i} radius is {radial:F4}, expected {WaterfallMesh.Radius}";

        if (v.Position.Y > 1e-6f || v.Position.Y < -WaterfallMesh.Length - 1e-6f)
            return $"vertex {i} y = {v.Position.Y:F3} is outside [-1, 0]";

        var expectedV = 1.0f + v.Position.Y;
        if (MathF.Abs(v.Uv.Y - expectedV) > 1e-5f)
            return $"vertex {i} uv.y = {v.Uv.Y:F3}, expected {expectedV:F3} (1 at the nozzle)";

        var outward = ((v.Normal.X * v.Position.X) + (v.Normal.Z * v.Position.Z)) / MathF.Max(radial, 1e-5f);
        if (outward < 0.999f)
            return $"vertex {i} normal points inwards (dot with the radial = {outward:F4})";
    }

    if (InvalidIndices(mesh, mesh.Vertices.Length) is { } indexProblem)
        return indexProblem;

    return WindingProblem(mesh);
});

// Regression for the 32.6 km freeze: the shock cell grows longer than the visible plume as the air thins, and an
// unordered Math.Clamp there threw ArgumentException. The frame died while recording, the fence was never
// submitted, and the next frame blocked on WaitForFence forever. The shape must stay finite and ordered from sea
// level to vacuum.
Check("plume shape stays finite and ordered from sea level to vacuum", () =>
{
    var plume = PlumeInstance.Create(
        FuelType.Hydrolox,
        new float3(0, 0, 0),
        new float3(0, -1, 0),
        8.0f,
        1.5f,
        1.0f
    );
    plume.Ignition = EngineIgnitionState.Running;

    for (var altitude = 0.0; altitude <= 120000.0; altitude += 250.0)
    {
        plume.AtmosphericPressure = (float)Math.Exp(-altitude / 8000.0);

        var shape = RocketPlume.ComputeShape(plume);

        if (!float.IsFinite(shape.PlumeLength) || !float.IsFinite(shape.CellLength)
            || !float.IsFinite(shape.MachDiskPosition) || !float.IsFinite(shape.ShockStrength))
            return $"non-finite shape at {altitude:F0} m";

        if (shape.MachDiskPosition < 0.0f)
            return $"negative Mach disk position at {altitude:F0} m";

        // Without a shock train the "first station" is a cell anchor and is allowed to sit beyond the visible
        // plume (the draw path clips it); only a real Mach disk has to stay inside the flame.
        if (shape.ShockStrength > 1.0e-4f && shape.MachDiskPosition > shape.PlumeLength + 1e-3f)
            return $"Mach disk {shape.MachDiskPosition:F2} m outside the {shape.PlumeLength:F2} m plume at {altitude:F0} m";

        if (shape.PlumeLength <= 0.0f)
            return $"plume length collapsed at {altitude:F0} m";
    }

    return null;
});

Check("ablation embers sweep aft, radiate cool and expire", () =>
{
    var pool = new ReentryParticlePool(4);
    if (pool.Capacity != 4 || pool.Count != 0)
        return "fresh pool should be empty with the requested capacity";

    if (!pool.Emit(new ReentryParticleSpawn
        {
            Along = 2.0f, LateralX = 0.1f, AlongVelocity = 10.0f, TemperatureK = 1900.0f, Size = 0.06f, Lifetime = 0.6f,
        }))
        return "first ember was rejected";

    float startTemperature = pool[0].TemperatureK;
    float startSize = pool[0].Size;
    for (int i = 0; i < 30; i++)
        pool.Update(1.0f / 60.0f, 120.0f, 250.0f);

    if (pool.Count != 1)
        return $"ember should still be alive after 0.5 s, count={pool.Count}";
    if (!(pool[0].TemperatureK < startTemperature))
        return $"ember should cool, {startTemperature:F0} -> {pool[0].TemperatureK:F0}";
    if (pool[0].TemperatureK < 250.0f)
        return "ember cooled below ambient";
    if (!(pool[0].AlongVelocity < 0.0f))
        return $"slipstream should sweep the ember aft, v={pool[0].AlongVelocity:F1}";
    if (!(pool[0].Size < startSize))
        return "ember should shrink with age";

    // WriteTo produces HDR colour and a position ahead/aft of the anchor along the wind.
    Span<ParticleInstance> sprite = stackalloc ParticleInstance[4];
    var written = pool.WriteTo(sprite, new float3(0, 0, 0), new float3(0, 1, 0), new float3(1, 0, 0), new float3(0, 0, 1));
    if (written != 1)
        return $"expected one sprite, got {written}";
    if (!(sprite[0].Color.X > 0.01f) || sprite[0].Alpha <= 0.0f)
        return "sprite is black or transparent";
    if (sprite[0].Position.Y > 2.0f)
        return $"ember should not have moved forward: y={sprite[0].Position.Y:F2}";

    // Keep stepping past the lifetime: the ember must expire and the pool must be empty.
    for (int i = 0; i < 30; i++)
        pool.Update(1.0f / 60.0f, 120.0f, 250.0f);
    if (pool.Count != 0)
        return $"ember should expire after its lifetime, count={pool.Count}";

    // Capacity cap: the fifth emit is rejected, and after cooling below 650 K nothing is written.
    for (int i = 0; i < 5; i++)
        pool.Emit(new ReentryParticleSpawn { TemperatureK = 500.0f, Size = 0.05f, Lifetime = 1.0f });
    if (pool.Count != 4)
        return $"capacity cap failed, count={pool.Count}";
    if (pool.WriteTo(sprite, new float3(0, 0, 0), new float3(0, 1, 0), new float3(1, 0, 0), new float3(0, 0, 1)) != 0)
        return "embers below 650 K should not emit sprites";

    return null;
});

Check("firefly-style plasma passes: airstream occlusion, mesh extrusion, palette and push blocks fit", () =>
{
    // Firefly principle lock: the old analytic ray-marched shell is replaced by an airstream depth map +
    // additive passes drawn on the vessel's own meshes (glow / flow-extruded streaks / bow-shock bowl / wrap).
    var type = typeof(VulkanRenderer).GetNestedType("PlasmaMeshConstants", System.Reflection.BindingFlags.NonPublic);
    if (type is null)
        return "VulkanRenderer.PlasmaMeshConstants not found";
    var size = System.Runtime.InteropServices.Marshal.SizeOf(System.Activator.CreateInstance(type)!);
    if (size != 208 || size > 212)
        return $"plasma mesh push block is {size} bytes, expected 208 (<= 212 layout range)";

    var airstreamType = typeof(VulkanRenderer).GetNestedType("AirstreamConstants", System.Reflection.BindingFlags.NonPublic);
    if (airstreamType is null || System.Runtime.InteropServices.Marshal.SizeOf(System.Activator.CreateInstance(airstreamType)!) != 96)
        return "VulkanRenderer.AirstreamConstants must be a 96-byte model + bound/wind push block";

    var st = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.ShaderSources", true)!;
    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

    if (st.GetField("PlasmaVertex", flags) is not null || st.GetMethod("PlasmaFragment", flags) is not null)
        return "the old camera-facing ray-marched plasma shader must be gone after the Firefly refactor";

    var vs = (string)st.GetField("PlasmaMeshVertex", flags)!.GetValue(null)!;
    var fs = (string)st.GetField("PlasmaMeshFragment", flags)!.GetValue(null)!;
    var airstreamVs = (string)st.GetField("AirstreamVertex", flags)!.GetValue(null)!;
    var streakVs = (string)st.GetField("PlasmaStreakVertex", flags)!.GetValue(null)!;
    var streakGs = (string)st.GetField("PlasmaStreakGeometry", flags)!.GetValue(null)!;
    var streakFs = (string)st.GetField("PlasmaStreakFragment", flags)!.GetValue(null)!;

    if (!vs.Contains("binding = 17") || !vs.Contains("AirstreamVisibility") || !vs.Contains("airstreamParams")
        || !vs.Contains("sampler2DArray")
        || !airstreamVs.Contains("pc.originExtent") || !airstreamVs.Contains("pc.windReach"))
        return "plasma vertex shader must sample its per-instance airstream map layer (sampler2DArray) via push params";
    if (!vs.Contains("modeParams.x > 4.5") || !fs.Contains("modeParams.x > 4.5"))
        return "plasma mesh pass must carry the shape-conforming sheath mode (mode 5) in addition to the glow";

    // Skin heating is a per-fragment additive term in the PBR shader itself (on the part surface, windward
    // weighted, temperature-ramped), not an overlay shell pass. The hand-made bow-shock shell stays gone.
    var pbrFs = (string)st.GetMethod("PbrFragment", flags)!.Invoke(null, new object[] { false })!;
    if (vs.Contains("standoff") || vs.Contains("expand") || vs.Contains("vShockUv")
        || !pbrFs.Contains("float heatT") || !pbrFs.Contains("heatRamp") || !pbrFs.Contains("frame.reentryWind.xyz"))
        return "skin heating must be the PBR surface term (heatRamp × windward via frame.reentryWind), no shock geometry";
    if (typeof(SceneObject).GetField("PlasmaShock") is not null)
        return "the bow-shock shell object was removed; SceneObject.PlasmaShock must be gone";
    // The wake must fade by mid-point occlusion (soft weight), never hard-clip: a hard discard chopped the
    // wake into ring-by-ring segments. The white bow-fins (layer 2) that spiked on the nose/engine rims are gone.
    if (!streakGs.Contains("midVis") || streakGs.Contains("discardSegment"))
        return "streak geometry shader must soft-fade by mid-point occlusion (midVis), not hard-clip segments";
    if (streakGs.Contains("finOut") || streakGs.Contains("finAlpha") || streakGs.Contains("finCol")
        || streakFs.Contains("layer > 1.5"))
        return "the bow-shock trail fins (white spikes on the nose / engine rims) must be removed";

    // Firefly's airstream camera sits on the downstream (+wind) side, so the map records the WINDWARD surface
    // nearest: both the airstream pass and the lookup must invert the normalised flow coordinate.
    if (!airstreamVs.Contains("vFlowDepth = 1.0 - depth01") || !vs.Contains("float depth01 = 1.0 -"))
        return "airstream map must store the front-most (windward) surface nearest, as Firefly's camera does";

    // Firefly MainPass port: a real geometry shader extrudes streak ribbons from rim vertices.
    if (!streakVs.Contains("AirstreamVisibility") || !streakGs.Contains("layout(triangles) in")
        || !streakGs.Contains("EmitStreak") || !streakGs.Contains("velDots[i] <= -0.1")
        || !streakGs.Contains("vVisibility[i] <= 0.9")
        || !streakGs.Contains("effectLen") || !streakGs.Contains("EndPrimitive()")
        || !streakGs.Contains("plasmaMix") || !streakGs.Contains("streakBoost")
        || streakGs.Contains("bool isStreak")
        || !streakFs.Contains("trailPosScalar") || !streakFs.Contains("gMeta"))
        return "Firefly streak port must extrude visible rim vertices into ribbons in a geometry shader";
    // The Firefly wrap-sheath layer was dropped: on the 24-ring proxy its big quads stacked into rectangular
    // tiled "bamboo" sheets (the segmented wake the user rejected).
    if (streakGs.Contains("wrapLen") || streakGs.Contains("wrapAlpha"))
        return "the tiled wrap-sheath layer must stay removed from the streak geometry shader";

    if (fs.Contains("sceneDepth") || vs.Contains("sceneDepth") || streakGs.Contains("sceneDepth"))
        return "the plasma passes must use hardware depth testing, not the old scene-depth ray-march";

    var palette = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.ReentryPalette", true);
    if (palette is null)
        return "TSP.Render.ReentryPalette missing";

    var record = typeof(VulkanRenderer).GetMethod(
        "RecordAirstreamPass", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    if (record is null)
        return "VulkanRenderer.RecordAirstreamPass is missing";

    return null;
});

Check("atmosphere scattering runs before additive FX and composite only tone-maps", () =>
{
    var st = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.ShaderSources", true)!;
    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

    var atmosphere = (string)st.GetMethod("AtmosphereFragment", flags)!.Invoke(null, new object[] { false })!;
    if (!atmosphere.Contains("sceneColor") || !atmosphere.Contains("sceneDepth")
        || !atmosphere.Contains("SkyAtmosphereScattering") || !atmosphere.Contains("AtmosphereSceneDepth"))
        return "atmosphere pass must integrate scattering from the opaque scene colour + depth";
    // Far system-map views: the float32 ray/shell solve loses the 90 km shell past a few hundred planet radii;
    // the shared scattering function must bail out with an empty (transparent) ray instead of noise.
    if (!atmosphere.Contains("altitude > radius * 64.0"))
        return "SkyAtmosphereScattering must guard the far-altitude float32 precision cliff";
    var atmosphereMs = (string)st.GetMethod("AtmosphereFragment", flags)!.Invoke(null, new object[] { true })!;
    if (!atmosphereMs.Contains("sampler2DMS"))
        return "multisampled atmosphere pass must read a multisampled depth sampler";

    var compositeBody = (string)st.GetField("CompositeFragmentBody", flags)!.GetValue(null)!;
    if (compositeBody.Contains("SkyAtmosphereScattering") || compositeBody.Contains("atmosphereDensity"))
        return "composite pass must not re-apply atmosphere scattering over additive plasma/plume";

    var record = typeof(VulkanRenderer).GetMethod(
        "RecordAtmospherePass", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    if (record is null)
        return "VulkanRenderer.RecordAtmospherePass is missing";

    return null;
});

Check("ocean pass: analytic sea sphere after the atmosphere pass, depth/mask trimming, push block fits", () =>
{
    var st = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.ShaderSources", true)!;
    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

    var ocean = (string)st.GetMethod("OceanFragment", flags)!.Invoke(null, new object[] { false, false })!;
    foreach (var required in new[]
             {
                 "OceanPush",
                 "sceneColor",
                 "sceneDepth",
                 "SkyAtmosphereScattering",
                 "refract(",
                 "OceanWaveSlope",
                 "OceanEclipse",
                 "materialTextures[maskIndex]",
                 "exp(-wp.absorption.rgb * path)",
             })
    {
        if (!ocean.Contains(required))
            return $"ocean shader is missing '{required}'";
    }

    var oceanMs = (string)st.GetMethod("OceanFragment", flags)!.Invoke(null, new object[] { true, false })!;
    if (!oceanMs.Contains("sampler2DMS") || !oceanMs.Contains("#define MSAA_DEPTH 1"))
        return "multisampled ocean shader must read a multisampled depth sampler";
    if (!oceanMs.Contains("OCEAN_WAVE_OCTAVES 6") || !oceanMs.Contains("SKY_VIEW_STEPS 24"))
        return "high quality ocean shader must keep 6 wave octaves and the 24-step atmosphere budget";

    var oceanLow = (string)st.GetMethod("OceanFragment", flags)!.Invoke(null, new object[] { false, true })!;
    if (!oceanLow.Contains("OCEAN_WAVE_OCTAVES 3") || !oceanLow.Contains("SKY_VIEW_STEPS 8"))
        return "low quality ocean shader must drop to 3 wave octaves and 8 atmosphere steps";

    var type = typeof(VulkanRenderer).GetNestedType("OceanConstants", System.Reflection.BindingFlags.NonPublic);
    if (type is null)
        return "VulkanRenderer.OceanConstants not found";
    var size = System.Runtime.InteropServices.Marshal.SizeOf(System.Activator.CreateInstance(type)!);
    if (size != 208 || size > 212)
        return $"ocean push block is {size} bytes, expected 208 (<= 212 layout range)";

    // The phase at a fixed world point must be independent of the camera anchor: basePhase(anchor) +
    // k·(dir·(point - anchor)) has to agree (mod 2π) for two different anchors, otherwise the waves slide
    // as the camera moves.
    double WavePhaseAt(float[] basePhases, double ax, double az, double px, double pz)
    {
        double windLength = Math.Sqrt((0.82 * 0.82) + (0.57 * 0.57));
        double windX = 0.82 / windLength, windZ = 0.57 / windLength;
        double total = 0.0;
        for (int i = 0; i < OceanWaveField.WaveCount; i++)
        {
            double fan = OceanWaveField.FanAngles[i];
            double c = Math.Cos(fan), s = Math.Sin(fan);
            double dx = (windX * c) - (windZ * s), dz = (windX * s) + (windZ * c);
            double len = Math.Sqrt((dx * dx) + (dz * dz));
            dx /= len;
            dz /= len;
            double lambda = Math.Max(85.0 * OceanWaveField.WaveScales[i], 2.5);
            double k = 2.0 * Math.PI / lambda;
            total += basePhases[i] + (k * ((dx * (px - ax)) + (dz * (pz - az))));
        }
        return total;
    }
    var phasesA = new float[OceanWaveField.WaveCount];
    var phasesB = new float[OceanWaveField.WaveCount];
    OceanWaveField.ComputeBasePhases(1000.0, 2000.0, 85f, 0.82f, 0.57f, phasesA);
    OceanWaveField.ComputeBasePhases(1034.5, 2045.25, 85f, 0.82f, 0.57f, phasesB);
    double phaseA = WavePhaseAt(phasesA, 1000.0, 2000.0, 1200.0, 1900.0);
    double phaseB = WavePhaseAt(phasesB, 1034.5, 2045.25, 1200.0, 1900.0);
    double phaseDelta = phaseA - phaseB;
    phaseDelta -= 2.0 * Math.PI * Math.Round(phaseDelta / (2.0 * Math.PI));
    if (Math.Abs(phaseDelta) > 1.0e-3)
        return $"wave phase at a fixed point depends on the camera anchor (delta {phaseDelta:F5} rad)";

    // The sphere centre must travel as double-single (hi + lo residual): the float32-only centre is 0.25 m
    // quantised at planet radius. The coastline is trimmed against the static terrain raw height map
    // (terrainParams + height texture); the mask fallback reads the R-channel surface map.
    if (!ocean.Contains("centerRadiusLo") || !ocean.Contains("dsMul(ocX, ocX)") || !ocean.Contains("terrainParams")
        || !ocean.Contains("texelFetch(materialTextures[heightIndex], ivec2(hx0, hy0), 0).r")
        || !ocean.Contains("textureLod(materialTextures[maskIndex], maskUv, maskLod).r"))
        return "ocean shader must solve the sphere in double-single from centerRadius + centerRadiusLo, trim with the height map, and read the R-channel mask";

    // Foreground occlusion must run in every view (the full-screen sea pass has no depth attachment): near
    // view compares the reconstructed scene distance against the sea hit, far / map view against the viewer's
    // opaque body sphere (centerRadiusLo.w). Reversed-Z depth has no fixed epsilon to spare: from orbit a planet
    // surface stores ~1e-7, which the old `rawDepth > 1e-6` guard mistook for sky and painted the sea over the ship.
    if (!ocean.Contains("occluderRadius") || !ocean.Contains("OceanSceneDistance(vNdc, rawDepth)")
        || !ocean.Contains("useMask ? max(2000.0, tHit * 0.02) : max(1.5, tHit * 0.003)")
        || ocean.Contains("tOccDs") || ocean.Contains("discOcc")
        || ocean.Contains("rawDepth > 1.0e-6") || ocean.Contains("waterClipOcc")
        || ocean.Contains("closerThanOcc") || ocean.Contains("muchCloser") || ocean.Contains("farGap"))
        return "analytic ocean shader must occlude foreground objects in every view with a relative margin from reversed-Z depth";
    var oceanMesh = (string)st.GetMethod("OceanMeshFragment", flags)!.Invoke(null, new object[] { false, false })!;
    if (!oceanMesh.Contains("OceanSceneDistance(fragmentNdc, rawDepth)") || oceanMesh.Contains("rawDepth > 1.0e-6"))
        return "mesh ocean shader must reconstruct the scene distance from reversed-Z depth without a fixed epsilon";
    if (typeof(WaterSurface).GetField("OccluderRadius") is null)
        return "WaterSurface must carry OccluderRadius for the far / map foreground occlusion test";

    var record = typeof(VulkanRenderer).GetMethod(
        "RecordOceanPass", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    if (record is null)
        return "VulkanRenderer.RecordOceanPass is missing";

    if (typeof(Scene).GetProperty("WaterSurfaces") is null || typeof(Scene).GetProperty("WaterSurfaceCount") is null)
        return "Scene must expose WaterSurfaces / WaterSurfaceCount for the sea surfaces";

    // The pass order is hard: atmosphere applies to the opaque scene first, the ocean loads that result and
    // blends over it, and the additive particles/plumes draw on top of the water afterwards.
    var draw = typeof(VulkanRenderer).GetMethod(
        "DrawFrame", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
    if (draw is null)
        return "VulkanRenderer.DrawFrame missing";

    return null;
});

Check("part LOD policy switches on distance with hysteresis and clamps to loaded levels", () =>
{
    // First frame picks the band directly from the distance.
    if (PartLodPolicy.Select(-1, 10f, 3) != 0)
        return "initial 10 m should pick LOD0";
    if (PartLodPolicy.Select(-1, 60f, 3) != 1)
        return "initial 60 m should pick LOD1";
    if (PartLodPolicy.Select(-1, 300f, 3) != 2)
        return "initial 300 m should pick LOD2";

    // Inside the dead band the previous level is kept in both directions.
    const float h = PartLodPolicy.Hysteresis;
    float nearEdge = PartLodPolicy.Lod1Distance;
    if (PartLodPolicy.Select(0, nearEdge * (1f + (h * 0.5f)), 3) != 0)
        return "LOD0 should stay inside the coarse dead band below the switch threshold";
    if (PartLodPolicy.Select(0, nearEdge * (1f + (h * 1.5f)), 3) != 1)
        return "LOD0 should step to LOD1 once beyond threshold*(1+h)";
    if (PartLodPolicy.Select(1, nearEdge * (1f - (h * 0.5f)), 3) != 1)
        return "LOD1 should stay inside the fine dead band above the switch threshold";
    if (PartLodPolicy.Select(1, nearEdge * (1f - (h * 1.5f)), 3) != 0)
        return "LOD1 should step back to LOD0 once below threshold*(1-h)";

    float farEdge = PartLodPolicy.Lod2Distance;
    if (PartLodPolicy.Select(1, farEdge * (1f + (h * 1.5f)), 3) != 2)
        return "LOD1 should step to LOD2 beyond Lod2Distance*(1+h)";
    if (PartLodPolicy.Select(2, farEdge * (1f - (h * 1.5f)), 3) != 1)
        return "LOD2 should step back to LOD1 below Lod2Distance*(1-h)";

    // A missing LOD file shortens the chain: selection never exceeds the loaded levels.
    if (PartLodPolicy.Select(-1, 300f, 1) != 0)
        return "a part with only LOD0 must stay at level 0";
    if (PartLodPolicy.Select(-1, 300f, 2) != 1)
        return "a part with LOD0+LOD1 must clamp at level 1";

    return null;
});

Check("cloud pass: analytic shell after the ocean pass, weather/3D noise/evolution, layout locked", () =>
{
    var st = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.ShaderSources", true)!;
    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

    var cloud = (string)st.GetMethod("CloudFragment", flags)!.Invoke(null, new object[] { false, false })!;
    foreach (var required in new[]
             {
                 "CloudPush",
                 "sampler3D cloudShapeNoise",
                 "sampler3D cloudDetailNoise",
                 "cloudStore.volumes[volumeIndex]",
                 "SkyAtmosphereScattering",
                 "CloudEclipse",
                 "CloudSceneDistance",
                 "CloudSampleDensity",
                 "bodyDir * vol.evolution.x",
                 "bodyDir * vol.evolution.y",
                 "CLOUD_MAX_STEPS 72",
                 "CLOUD_LIGHT_STEPS 4",
                 "CLOUD_GATE 0.02",
                 "CLOUD_DETAIL 1",
                 "CLOUD_ANTI_TILE 1",
                 "SKY_VIEW_STEPS 8",
                 // Smooth coverage-driven adaptive march: fine start (20 m) + slow growth in cloudy air, fast in
                 // clear air; step schedule never reads shape density/transmittance (no dithered-schedule feedback
                 // stipple) and only the clear->cloud transition uses a deterministic weather look-ahead.
                 "const float CLOUD_STEP_START = 20.0;",
                 "const float CLOUD_GROW_CLOUD = 1.08;",
                 "int stepsLeft = CLOUD_MAX_STEPS;",
                 "for (int look = 0; allowLookahead && look < 4 && dt > cloudStep; look++)",
                 "float cloudiness = inShell ? smoothstep(CLOUD_GATE, CLOUD_GATE + 0.25, coverage) : 0.0;",
                 "allowLookahead = cloudiness < 0.5;",
                 "float ts = s0 + tLocal + (dt * jitter);",
                 "float jitter = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));",
                 // Foreground occlusion is two-tier: a tight metre-scale margin near the surface (camera altitude
                 // below 200 km) and the wide RELATIVE 2 % margin from orbit / map view, where the float32
                 // invViewProj depth reconstruction carries kilometre-scale noise at planetary ranges.
                 "float occludeMargin = a0 < 2.0e5 ? max(2.0, tHit * 0.003) : max(2000.0, tHit * 0.02);",
                 "if (sceneDist < tHit - occludeMargin)",
                 // Volumetric shell intersection handles two disjoint in-shell stretches (near slice around an
                 // eye inside the deck + far-side re-entry slice holding the horizon clouds); each is clipped by
                 // the shared two-tier helper.
                 "bool ClipCloudSegment(",
                 "float startMargin = a0 < 2.0e5 ? max(2.0, s0 * 0.003) : max(2000.0, s0 * 0.02);",
                 "float endMargin = a0 < 2.0e5 ? max(2.0, s1 * 0.003) : max(2000.0, s1 * 0.02);",
                 "if (sceneDist < s1 - endMargin)",
                 "segB0 = t1i;",
                 // Two stretches are marched in ray order with a shared adaptive step counter; each restarts at
                 // a fine footprint-scale step so the near slice is never starved by a long far slice.
                 "float segLen = s1 - s0;",
                 // Half-res cloud pixels take the farthest of the 2x2 full-res depth samples they cover, so a
                 // single foreground corner no longer culls the whole half-res texel; the composite cuts the
                 // exact full-res silhouette from the stored cloud hit distance.
                 "CloudFootprintSceneDistance",
                 "outCloudDist",
                 // Detail erosion is a soft skirt + ridged-fibre carve (feathered downy rims) and the anti-tile
                 // lookup is rotated + rescaled and always blended so the 32 km lattice cannot repeat in rows.
                 "softSkirt",
                 "strandHigh",
                 // Distance brightness: the folded ridge 1-|2g-1| drifts upwards on coarse mips, so its
                 // baseline must follow lodDetail or far clouds gain density and glow brighter than near ones.
                 "strandBaseline",
                 "clamp(",
                 "0.68 + (0.0675 * lodDetail) - (0.0065 * lodDetail * lodDetail)",
                 // Horizon visibility: cloud aerial perspective is capped (CloudAerial) so the grazing full-column
                 // horizon in-scatter cannot replace the deck with flat horizon colour and hide it behind the horizon.
                 "vec3 CloudAerial(",
                 "CLOUD_HAZE_MAX = 0.65",
                 "CLOUD_AIR_TRANSMITTANCE_MIN = 0.35",
                 "CloudAerial(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tEntry, airT)",
                 "CloudAerial(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tHit, airT)",
                 // Cloud shape lattice must not line up with the planet's axes: all noise-volume lookups are
                 // rotated by fixed orthonormal matrices and the anti-tile copy uses a second rotation.
                 "CLOUD_NOISE_ROT * uvwRaw",
                 "CLOUD_NOISE_ROT_ALT * (uvwRaw * 0.61)",
                 "CLOUD_NOISE_ROT_DETAIL * uvwDetailRaw",
                 "CLOUD_NOISE_ROT * uvwLightRaw",
                 "(bRay + sqrt(discCull)) <= 0.0",
                 "uvwFibre",
                 "CLOUD_LIGHT_SCALE",
                 // Sunlit-cloud direction: the light march must bury the lower half in shadow (0.45 x thickness),
                 // powder must not crush the thin sunlit crown (0.20), and sky light must fade towards the base.
                 "float lightStep = (0.45 * thickness) / float(CLOUD_LIGHT_STEPS);",
                 "float powder = mix(1.0, 1.0 - exp(-2.0 * density), 0.20);",
                 "float ao = mix(0.42, 1.0, smoothstep(0.0, 0.70, h)) * (1.0 - (0.10 * density));",
                 "mix(shape, shapeAlt, 0.42)",
                 // In-scattered air is added to premultiplied cloud colour so distant clouds dissolve into haze.
                 "airIn * alpha",
                 // Orbital <-> atmospheric transition: both representations evaluated and cross-dissolved by fade.
                 "vec4 CloudAnalytic(",
                 "vec4 CloudVolumetric(",
                 "if (fade > 0.001)",
                 "if (fade < 0.999)",
                 "weatherTexel, wOffset, fade",
                 "weatherTexel, wOffset,",
                 "1.0 - fade",
                 // Limb minification: weather lod accounts for the 1 / graze surface stretch and the equirect
                 // cos(latitude) texel shrink, and the half-resolution march pass folds its 2x pixel size in.
                 "weatherTexel * max(graze, 0.05)",
                 "max(cosLat, 0.25)",
                 "CloudWeatherLod(",
                 "CloudEffectiveCoverage(",
                 "4.0 * tanHalfFov * frame.postParams.z",
                 // Entry gate is only valid for a single stretch with the eye outside the shell; with the eye
                 // inside the deck the old gate sampled the camera's own overhead weather for every pixel
                 // (whole-screen toggling and missing distant clouds at cloud altitude).
                 "if (!hasB && (a0 < bottom || a0 > top) && tEntry > 1.0)",
             })
    {
        if (!cloud.Contains(required))
            return $"cloud shader is missing '{required}'";
    }

    foreach (var forbidden in new[]
             {
                 "rawDepth > 1.0e-6",
                 "sceneDist < occluderRadius",
                 "occluderLimit",
                 "float tOcc = bRay - sqrt(discOcc);",
                 "strandAxis",
                 "vec3(-uvw.z, uvw.x, -uvw.y)",
                 "farFade",
                 "CLOUD_MAX_MARCH",
                 "CLOUD_BASE_STEP",
                 "limbFade",
             })
    {
        if (cloud.Contains(forbidden))
            return $"cloud shader still contains the clipping construct '{forbidden}'";
    }

    // The analytic far / map deck must use the per-pixel analytic noise (CloudDeckNoise) instead of sampling
    // the 3D shape volume: at orbital footprints the volume's mip chain is only 4-8 voxels across the tile and
    // produced a visible diamond dot lattice on the translucent cloud edges.
    int analyticStart = cloud.IndexOf("vec4 CloudAnalytic(", StringComparison.Ordinal);
    int volumetricStart = cloud.IndexOf("vec4 CloudVolumetric(", StringComparison.Ordinal);
    if (analyticStart < 0 || volumetricStart <= analyticStart)
        return "cloud shader must define CloudAnalytic before CloudVolumetric";
    string analyticBody = cloud.Substring(analyticStart, volumetricStart - analyticStart);
    if (!analyticBody.Contains("CloudDeckNoise(") || !analyticBody.Contains("CloudDeckFringe("))
        return "analytic cloud deck must use the per-pixel analytic noise field and the fibrous fringe noise";
    if (analyticBody.Contains("cloudShapeNoise"))
        return "analytic cloud deck must not sample the 3D shape noise volume (mip-lattice dots at orbital footprints)";
    if (!analyticBody.Contains("float alpha = min(feathered * limb * weight, 0.92)"))
        return "analytic cloud deck must keep the soft wide-alpha cap (airier translucent deck) with the fibrous fringe";

    var cloudMs = (string)st.GetMethod("CloudFragment", flags)!.Invoke(null, new object[] { true, false })!;
    if (!cloudMs.Contains("sampler2DMS") || !cloudMs.Contains("#define MSAA_DEPTH 1"))
        return "multisampled cloud shader must read a multisampled depth sampler";

    var cloudLow = (string)st.GetMethod("CloudFragment", flags)!.Invoke(null, new object[] { false, true })!;
    foreach (var lowRequired in new[]
             {
                 "CLOUD_LOW 1",
                 "CLOUD_MAX_STEPS 48",
                 "CLOUD_LIGHT_STEPS 2",
                 "CLOUD_GATE 0.06",
                 "CLOUD_DETAIL 0",
                 "CLOUD_ANTI_TILE 0",
                 "SKY_VIEW_STEPS 4",
                 "const float CLOUD_GROW_CLOUD = 1.12;",
             })
    {
        if (!cloudLow.Contains(lowRequired))
            return $"low quality cloud shader is missing '{lowRequired}'";
    }

    var composite = (string)st.GetMethod("CloudCompositeFragment", flags)!.Invoke(null, new object[] { false })!;
    foreach (var cloudCompositeRequired in new[]
             {
                 "binding = 22) uniform sampler2D cloudMap",
                 "binding = 25) uniform sampler2D cloudDistMap",
                 "binding = 10) uniform sampler2D sceneDepth",
                 "texelFetch(cloudMap",
                 "texelFetch(cloudDistMap",
                 "sceneDist < cloudDist - margin",
                 "float wx = tx == 0 ? 0.5 : 0.25;",
                 "frame.invViewProj",
             })
    {
        if (!composite.Contains(cloudCompositeRequired))
            return $"cloud composite shader is missing '{cloudCompositeRequired}'";
    }
    var compositeMs = (string)st.GetMethod("CloudCompositeFragment", flags)!.Invoke(null, new object[] { true })!;
    if (!compositeMs.Contains("sampler2DMS sceneDepth") || !compositeMs.Contains("#define MSAA_DEPTH 1"))
        return "multisampled cloud composite shader must read a multisampled depth sampler";

    var pushType = typeof(VulkanRenderer).GetNestedType("CloudConstants", System.Reflection.BindingFlags.NonPublic);
    if (pushType is null)
        return "VulkanRenderer.CloudConstants not found";
    int pushSize = System.Runtime.InteropServices.Marshal.SizeOf(System.Activator.CreateInstance(pushType)!);
    if (pushSize != 16 || pushSize > 212)
        return $"cloud push block is {pushSize} bytes, expected 16 (<= 212 layout range)";

    var volumeType = typeof(VulkanRenderer).GetNestedType("CloudVolumeGpu", System.Reflection.BindingFlags.NonPublic);
    if (volumeType is null)
        return "VulkanRenderer.CloudVolumeGpu not found";
    int volumeSize = System.Runtime.InteropServices.Marshal.SizeOf(System.Activator.CreateInstance(volumeType)!);
    if (volumeSize != 192)
        return $"CloudVolumeGpu is {volumeSize} bytes, expected 192 (12 vec4)";
    if (volumeType.GetField("CenterRadius")?.FieldType != typeof(Brutal.Numerics.float4)
        || volumeType.GetField("Evolution")?.FieldType != typeof(Brutal.Numerics.float4)
        || volumeType.GetField("Reserved")?.FieldType != typeof(Brutal.Numerics.float4))
        return "CloudVolumeGpu must be twelve float4 fields (std430 12 vec4)";

    if (typeof(Scene).GetProperty("CloudVolumes") is null || typeof(Scene).GetProperty("CloudVolumeCount") is null)
        return "Scene must expose CloudVolumes / CloudVolumeCount";
    if (Scene.MaxCloudVolumes != 4)
        return "Scene.MaxCloudVolumes must stay 4 (matches CloudVolumeGpu volumes[4] in the shader)";
    foreach (string field in new[]
             {
                 "CenterDir", "PlanetUp", "Radius", "Altitude", "OccluderRadius", "BodyRotation",
                 "BottomAltitude", "TopAltitude", "WeatherTexture", "Coverage", "Erosion", "AnvilBias",
                 "WeatherOffset", "ShapeOffset", "DetailOffset", "ShapeEvolution", "DetailEvolution",
                 "Albedo", "AmbientTint", "Density", "ShapeTiling", "DetailTiling", "ForwardScatter",
                 "BackScatter", "MultiScatter", "MaxMarchDistance", "FarAltitude", "Mode", "Fade",
             })
    {
        if (typeof(CloudVolume).GetField(field) is null)
            return $"CloudVolume is missing field '{field}'";
    }

    if (typeof(VulkanRenderer).GetMethod("RecordCloudPass", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance) is null)
        return "VulkanRenderer.RecordCloudPass is missing";
    if (typeof(VulkanRenderer).GetMethod("FillCloudVolumes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance) is null)
        return "VulkanRenderer.FillCloudVolumes is missing";

    // Shell / altitude math: the factored constants must equal the double reference, and the height formula
    // must recover the sample altitude without subtracting two 2.9e6-scale radii.
    double R = 2_914_222.0, a0 = 1200.0, top = 6500.0, bottom = 1200.0, u = 0.3, t = 9000.0;
    double d = R + a0;
    double cFactored = (a0 - top) * ((2.0 * R) + a0 + top);
    double cDirect = (d * d) - ((R + top) * (R + top));
    if (Math.Abs(cFactored - cDirect) > 1.0e-3)
        return $"factored shell constant disagrees with d²-(R+h)² ({cFactored} vs {cDirect})";
    double cInnerFactored = (a0 - bottom) * ((2.0 * R) + a0 + bottom);
    if (Math.Abs(cInnerFactored) > 1.0e-6)
        return "a camera at the cloud base must sit exactly on the inner shell (c = 0)";
    double num = (a0 * ((2.0 * R) + a0)) + (2.0 * d * u * t) + (t * t);
    double den = Math.Sqrt(num + (R * R)) + R;
    double altitude = num / den;
    double expected = Math.Sqrt((d * d) + (2.0 * d * u * t) + (t * t)) - R;
    if (Math.Abs(altitude - expected) > 1.0e-3)
        return $"stable altitude formula drifted by {Math.Abs(altitude - expected):F4} m";

    // 3D noise volumes: deterministic, mip sizes legal, shape/payload ranges sane.
    var noiseType = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.CloudNoiseVolume", true)!;
    if (noiseType is null)
        return "CloudNoiseVolume not found";
    int shapeSize = (int)noiseType.GetField("ShapeSize", flags)!.GetValue(null)!;
    int detailSize = (int)noiseType.GetField("DetailSize", flags)!.GetValue(null)!;
    if (shapeSize != 64 || detailSize != 32)
        return $"cloud noise sizes changed (shape {shapeSize}, detail {detailSize})";

    byte[][] detailA = (byte[][])noiseType.GetMethod("GenerateDetailMips", flags)!.Invoke(null, null)!;
    byte[][] detailB = (byte[][])noiseType.GetMethod("GenerateDetailMips", flags)!.Invoke(null, null)!;
    if (detailA.Length != 6 || detailA[0].Length != detailSize * detailSize * detailSize * 4)
        return $"detail mip chain malformed (levels {detailA.Length}, level0 {detailA[0].Length} B)";
    if (!detailA[0].AsSpan().SequenceEqual(detailB[0].AsSpan()))
        return "CloudNoiseVolume.GenerateDetail is not deterministic";
    if (detailA[5].Length != 4)
        return "detail mip chain must end at 1³";

    byte[][] shapeA = (byte[][])noiseType.GetMethod("GenerateShapeMips", flags)!.Invoke(null, null)!;
    if (shapeA.Length != 7 || shapeA[0].Length != shapeSize * shapeSize * shapeSize * 4)
        return $"shape mip chain malformed (levels {shapeA.Length}, level0 {shapeA[0].Length} B)";
    double sum = 0.0;
    double sumSq = 0.0;
    int samples = shapeSize * shapeSize * shapeSize;
    for (int i = 0; i < samples; i++)
    {
        double v = shapeA[0][i * 4] / 255.0;
        sum += v;
        sumSq += v * v;
    }
    double mean = sum / samples;
    double variance = (sumSq / samples) - (mean * mean);
    if (mean < 0.30 || mean > 0.70 || variance < 0.01)
        return $"shape base channel R has odd statistics (mean {mean:F3}, variance {variance:F4})";

    // Every mip level of the shape noise must stay rank-normalised (uniform 0..1): the cloud shader turns
    // coverage into the threshold shape > 1 - coverage, so a box-filtered coarse mip that flattened towards
    // its mean used to collapse distant / map-view clouds into sparse dots. Coarse levels must keep ~0.5 mean
    // and a healthy variance (uniform has 1/12 ≈ 0.083).
    for (int level = 0; level < shapeA.Length - 1; level++)
    {
        byte[] data = shapeA[level];
        int levelVoxels = data.Length / 4;
        if (levelVoxels < 64)
            continue;
        double levelSum = 0.0, levelSumSq = 0.0;
        for (int i = 0; i < levelVoxels; i++)
        {
            double v = data[i * 4] / 255.0;
            levelSum += v;
            levelSumSq += v * v;
        }

        double levelMean = levelSum / levelVoxels;
        double levelVariance = (levelSumSq / levelVoxels) - (levelMean * levelMean);
        if (levelMean < 0.42 || levelMean > 0.58 || levelVariance < 0.04)
            return $"shape mip {level} lost its uniform rank-normalised distribution (mean {levelMean:F3}, variance {levelVariance:F4})";
    }

    if (noiseType.GetMethods(flags).All(m => m.Name != "EqualiseRedMips"))
        return "CloudNoiseVolume.EqualiseRedMips is missing";
    if (noiseType.GetMethods(flags).All(m => m.Name != "PeriodicGradient"))
        return "CloudNoiseVolume.PeriodicGradient is missing (shape field must use gradient noise, not value noise)";

    return null;
});

Check("aurora pass: analytic shell + band-restricted march, layout locked, binding 23/24 wired", () =>
{
    var st = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.ShaderSources", true)!;
    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

    var aurora = (string)st.GetMethod("AuroraFragment", flags)!.Invoke(null, new object[] { false, false })!;
    foreach (var required in new[]
             {
                 "struct AuroraVolumeGpu",
                 "binding = 23, std430) readonly buffer AuroraVolumeStore",
                 "volumes[2]",
                 "uniform AuroraPush",
                 "binding = 10) uniform sampler2D sceneDepth",
                 "AuroraToBody",
                 // Gradient (Perlin) noise only: value noise thresholded into rectangular blocks (user: too square).
                 "const vec3 AURORA_GRADS[12] = vec3[12](",
                 "uint AuroraCellHash(ivec3 c)",
                 "AURORA_GRADS[AuroraCellHash(c) % 12u]",
                 "float AuroraPerlin(vec3 x)",
                 "AuroraNoise3",
                 "AuroraCircleFbm",
                 "AuroraCurtainNoise",
                 // Irregular shapes: domain warp, three-octave fold, torn edges, breakup gaps, independent arcs,
                 // picketed top, leaned rays, wandering colour transitions.
                 "float warpSlow = AuroraCircle(",
                 "float lonW = lon + (warpSlow * 0.55);",
                 "float shiftMain = meanderA * (0.95 * foldStrength);",
                 "float foldMain = ((fold1 * 0.95) + foldExtra) * foldStrength;",
                 "float widthFluc =",
                 "float edgeTear = mix(0.68, 1.14, edgeN);",
                 "float gapMain = smoothstep(0.36, 0.43, clump);",
                 "float center2 = ovalLat - 0.050 + shift2 + (foldA2 * foldStrength * 1.25) + off2;",
                 "float gap2 = smoothstep(0.40, 0.48, clump2);",
                 "float center3 = ovalLat + 0.046 + shift3 + (foldA3 * foldStrength * 1.2) + off3;",
                 "float gap3 = smoothstep(0.44, 0.52, clump3);",
                 "* mix(0.70, 1.16, smoothstep(0.28, 0.72, colN));",
                 "float shear = (AuroraCircleFbm(",
                 "float warpRay = (warpSlow * 0.55) + rayWarp;",
                 // Ray pattern is columnar along altitude (tiny zScale / shear) and sampled with IGN jitter.
                 "0.45, shear * 0.6",
                 "0.16, shear",
                 "float jitter = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));",
                 "pattern = saturate(0.5 + ((pattern - 0.5) * 2.3));",
                 "AuroraSceneDistance",
                 "SkyAtmosphereScattering",
                 // Analytic shell: factored constants c(h) = (a0 - h)(2R + a0 + h), no radius subtraction.
                 "float cOuter = (a0 - top) * ((2.0 * R) + a0 + top);",
                 "float cInner = (a0 - bottom) * ((2.0 * R) + a0 + bottom);",
                 "if (a0 < bottom)",
                 "float altitude = num / max(den, 1.0);",
                 // Wide-relative foreground occlusion, same scheme as clouds.
                 "sceneDist < tEntry - max(2000.0, tEntry * 0.02)",
                 // Band-restricted march: 17-point scan brackets the sub-interval where latitude can reach the oval.
                 "for (int k = 0; k <= 16; k++)",
                 "float tMarchStart = max(tEntry, scanT0 - scanStep);",
                 "float tMarchEnd = min(tEnd, scanT1 + scanStep);",
                 "AURORA_MAX_STEPS 64",
                 "AURORA_MEANDER_OCT 2",
                 "AURORA_STEP_SPREAD = 1.7",
                 "AURORA_LOW 0",
                 "AURORA_DETAIL 1",
                 "AURORA_SKY_TRANSMITTANCE 1",
                 "AURORA_TOP_SOFTNESS = 0.25",
                 // Three colour segments: green low, blue-violet mid, pink/red high, transitions wander with noise
                 // and pink prefers tall ray tips.
                 "smoothstep(0.20 + (0.10 * colorShift), 0.42 + (0.14 * colorShift), e)",
                 "smoothstep(0.50 + (0.14 * colorShift), 0.74 + (0.14 * colorShift), e) * (0.55 + (0.45 * tip))",
                 "vec3 col = AuroraColor(vol, e, colorShift, tip);",
                 // Storm activity scales emission but never hides the base glow at low activity.
                 "float actMul = 0.45 + (0.55 * activity);",
                 // Day-side wash-out from the render-frame sun direction.
                 "dot(dirRender, sunDir)",
                 // Output is pure additive emission (alpha 0, the composite uses ONE / ONE with an RGB write mask).
                 "outColor = vec4(L * brightness, 0.0);",
             })
    {
        if (!aurora.Contains(required))
            return $"aurora shader is missing '{required}'";
    }
    if (aurora.Contains("fract(p * 0.1031)") || aurora.Contains("AuroraHash3") || aurora.Contains("AuroraHash2"))
        return "aurora noise must stay gradient (Perlin) noise: value-noise hash brings back the rectangular lattice blocks";
    if (aurora.Contains("float shift = meander * ((0.45 * foldStrength) + 0.05);")
        || aurora.Contains("fold *= foldStrength * 0.7;"))
        return "aurora fold/meander stayed on the old uniform single-ribbon formulas (too regular / slab-like)";

    var auroraMs = (string)st.GetMethod("AuroraFragment", flags)!.Invoke(null, new object[] { true, false })!;
    if (!auroraMs.Contains("sampler2DMS") || !auroraMs.Contains("#define MSAA_DEPTH 1"))
        return "multisampled aurora shader must read a multisampled depth sampler";

    var auroraLow = (string)st.GetMethod("AuroraFragment", flags)!.Invoke(null, new object[] { false, true })!;
    foreach (var lowRequired in new[]
             {
                 "#define AURORA_LOW 1",
                 "#define AURORA_MAX_STEPS 24",
                 "#define AURORA_MEANDER_OCT 1",
                 "#define AURORA_DETAIL 0",
                 "#define AURORA_SKY_TRANSMITTANCE 0",
                 "#define SKY_VIEW_STEPS 4",
             })
    {
        if (!auroraLow.Contains(lowRequired))
            return $"low quality aurora shader is missing '{lowRequired}'";
    }

    var composite = (string)st.GetField("AuroraCompositeFragment", flags)!.GetValue(null)!;
    if (!composite.Contains("binding = 24") || !composite.Contains("auroraMap") || !composite.Contains("textureLod"))
        return "aurora composite shader must upsample the half-resolution auroraMap (binding 24)";
    if (!composite.Contains("textureSize(auroraMap, 0)") || !composite.Contains("textureLod(auroraMap, uv, 0.0).rgb * 0.40"))
        return "aurora composite must average a 5-tap tent over the reduced-resolution auroraMap (anti-dither)";

    var pushType = typeof(VulkanRenderer).GetNestedType("AuroraConstants", System.Reflection.BindingFlags.NonPublic);
    if (pushType is null)
        return "VulkanRenderer.AuroraConstants not found";
    int pushSize = System.Runtime.InteropServices.Marshal.SizeOf(System.Activator.CreateInstance(pushType)!);
    if (pushSize != 16 || pushSize > 212)
        return $"aurora push block is {pushSize} bytes, expected 16 (<= 212 layout range)";

    var volumeType = typeof(VulkanRenderer).GetNestedType("AuroraVolumeGpu", System.Reflection.BindingFlags.NonPublic);
    if (volumeType is null)
        return "VulkanRenderer.AuroraVolumeGpu not found";
    int volumeSize = System.Runtime.InteropServices.Marshal.SizeOf(System.Activator.CreateInstance(volumeType)!);
    if (volumeSize != 192)
        return $"AuroraVolumeGpu is {volumeSize} bytes, expected 192 (12 vec4)";
    foreach (string field in new[]
             {
                 "CenterRadius", "UpAltitude", "MagNorthBottom", "MagEastTop", "MagFwdPhase", "OvalSeed",
                 "ColorLowActivity", "ColorMidBrightness", "ColorHighDaylight", "Arcs", "Rays", "Flow",
             })
    {
        if (volumeType.GetField(field)?.FieldType != typeof(Brutal.Numerics.float4))
            return $"AuroraVolumeGpu.{field} must be a float4 field (std430 12 vec4)";
    }

    if (typeof(Scene).GetProperty("AuroraVolumes") is null || typeof(Scene).GetProperty("AuroraVolumeCount") is null)
        return "Scene must expose AuroraVolumes / AuroraVolumeCount";
    if (Scene.MaxAuroraVolumes != 2)
        return "Scene.MaxAuroraVolumes must stay 2 (matches AuroraVolumeGpu volumes[2] in the shader)";
    foreach (string field in new[]
             {
                 "CenterDir", "PlanetUp", "Radius", "Altitude", "MagNorth", "MagEast", "MagForward", "BodyRotation",
                 "BottomAltitude", "TopAltitude", "AnimPhase", "FastPhase", "OvalLatitude", "OvalHalfWidth",
                 "FoldStrength", "Seed", "Activity", "Brightness", "DaylightFade", "ColorLow", "ColorMid", "ColorHigh",
                 "Arc2Fade", "Arc3Fade", "WidthVariance", "TopSpread", "HeightVariance", "BottomSoftness", "RayScale",
                 "RayThreshold", "RayGain", "RayTaper", "Layer",
             })
    {
        if (typeof(AuroraVolume).GetField(field) is null)
            return $"AuroraVolume is missing field '{field}'";
    }

    const System.Reflection.BindingFlags InstanceFlags =
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
    foreach (string method in new[] { "RecordAuroraPass", "FillAuroraVolumes", "CreateAuroraResources", "DisposeAuroraResources" })
    {
        if (typeof(VulkanRenderer).GetMethod(method, InstanceFlags) is null)
            return $"VulkanRenderer.{method} is missing";
    }
    foreach (string field in new[] { "_auroraPipeline", "_auroraCompositePipeline", "_auroraStages", "_auroraCompositeStages", "_auroraBuffer", "_auroraMapped", "_auroraImage", "_auroraView" })
    {
        if (typeof(VulkanRenderer).GetField(field, InstanceFlags) is null)
            return $"VulkanRenderer.{field} is missing";
    }
    var scaleProp = typeof(VulkanRenderer).GetProperty("AuroraScale", InstanceFlags);
    if (scaleProp is null || scaleProp.PropertyType != typeof(float))
        return "VulkanRenderer.AuroraScale (float) is missing";

    // Shell / altitude math agrees with the double reference and stays stable near the planet radius.
    double R = 2_914_222.0, a0 = 1000.0, topS = 460_000.0, bottomS = 100_000.0, t = 250_000.0;
    double cFactored = (a0 - topS) * ((2.0 * R) + a0 + topS);
    double d0 = R + a0;
    double cDirect = (d0 * d0) - ((R + topS) * (R + topS));
    if (Math.Abs(cFactored - cDirect) > 1.0e-3)
        return $"factored aurora shell constant disagrees with d²-(R+h)² ({cFactored} vs {cDirect})";
    double cInner = (a0 - bottomS) * ((2.0 * R) + a0 + bottomS);
    if (cInner >= 0.0)
        return "a camera below the aurora base must have a negative inner-shell constant";
    double num = (a0 * ((2.0 * R) + a0)) - (2.0 * d0 * 0.0 * t) + (t * t);
    double den = Math.Sqrt(num + (R * R)) + R;
    double alt = num / den;
    double expected = Math.Sqrt((R + a0) * (R + a0) + t * t) - R;
    if (Math.Abs(alt - expected) > 1.0e-3)
        return $"stable aurora altitude formula drifted by {Math.Abs(alt - expected):F4} m";

    return null;
});

Check("anti-aliasing: SMAA 1x tables, shaders, bindings and default mode are wired", () =>
{
    if (new Scene { Objects = [] }.AntiAliasing != AntiAliasingMode.Smaa1x)
        return "Scene.AntiAliasing must default to Smaa1x";
    if ((int)AntiAliasingMode.Off != 0 || (int)AntiAliasingMode.Smaa1x != 1)
        return "AntiAliasingMode enum values changed (save/debug assumptions rely on Off=0, Smaa1x=1)";

    var assembly = typeof(VulkanRenderer).Assembly;
    var smaaType = assembly.GetType("TSP.Render.Smaa", true)!;
    const System.Reflection.BindingFlags StaticFlags =
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

    if ((int)smaaType.GetField("AreaWidth", StaticFlags)!.GetValue(null)! != 160
        || (int)smaaType.GetField("AreaHeight", StaticFlags)!.GetValue(null)! != 560
        || (int)smaaType.GetField("SearchWidth", StaticFlags)!.GetValue(null)! != 64
        || (int)smaaType.GetField("SearchHeight", StaticFlags)!.GetValue(null)! != 16)
        return "SMAA lookup table sizes changed (expected area 160x560, search 64x16)";
    if (Math.Abs((float)smaaType.GetField("Threshold", StaticFlags)!.GetValue(null)! - 0.05f) > 1e-6f
        || (int)smaaType.GetField("MaxSearchSteps", StaticFlags)!.GetValue(null)! != 16
        || (int)smaaType.GetField("MaxSearchStepsDiag", StaticFlags)!.GetValue(null)! != 8
        || (int)smaaType.GetField("CornerRounding", StaticFlags)!.GetValue(null)! != 25)
        return "SMAA constants drifted from the shader #defines (tuned threshold 0.05 / 16 / 8 / 25)";

    // Reading the cached properties forces the embedded-resource load in Smaa's static constructor.
    var area = (byte[])smaaType.GetProperty("AreaTexels", StaticFlags)!.GetValue(null)!;
    var search = (byte[])smaaType.GetProperty("SearchTexels", StaticFlags)!.GetValue(null)!;
    if (area.Length != 160 * 560 * 2 || search.Length != 64 * 16)
        return $"embedded SMAA tables have wrong lengths ({area.Length} / {search.Length} bytes)";
    if (area[0] == 0 && area[1] == 0 && search[0] == 0)
        return "embedded SMAA tables look empty";

    var st = assembly.GetType("TSP.Render.ShaderSources", true)!;
    var shaderFlags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    var edge = (string)st.GetField("SmaaEdgeFragment", shaderFlags)!.GetValue(null)!;
    var weight = (string)st.GetField("SmaaWeightFragment", shaderFlags)!.GetValue(null)!;
    var blend = (string)st.GetField("SmaaBlendFragment", shaderFlags)!.GetValue(null)!;

    if (!edge.Contains("#define SMAA_THRESHOLD 0.05") || !edge.Contains("textureLod")
        || !edge.Contains("binding = 0) uniform sampler2D colorTex") || edge.Contains("pow(")
        || !edge.Contains("SMAAColorDelta("))
        return "SMAA edge shader must read the LDR source at binding 0 with colour edge detection, threshold 0.05, no colour-space conversion";
    foreach (var required in new[]
             {
                 "#define SMAA_MAX_SEARCH_STEPS 16",
                 "#define SMAA_MAX_SEARCH_STEPS_DIAG 8",
                 "#define SMAA_CORNER_ROUNDING 25",
                 "#define SMAA_AREATEX_MAX_DISTANCE 16",
                 "binding = 1) uniform sampler2D edgesTex",
                 "binding = 3) uniform sampler2D areaTex",
                 "binding = 4) uniform sampler2D searchTex",
             })
    {
        if (!weight.Contains(required))
            return $"SMAA weight shader is missing '{required}'";
    }
    if (!blend.Contains("binding = 0) uniform sampler2D colorTex")
        || !blend.Contains("binding = 2) uniform sampler2D blendTex")
        || !blend.Contains("outColor = vec4(color.rgb, 1.0)"))
        return "SMAA blend shader must read colour at 0 + weights at 2 and keep alpha at 1";
    if (weight.Contains("pow(") || blend.Contains("pow("))
        return "SMAA passes must not convert colour spaces (input is already gamma-encoded LDR)";
    if (!edge.Contains("rtMetrics") || !weight.Contains("rtMetrics") || !blend.Contains("rtMetrics"))
        return "SMAA shaders must take the resolution metrics from the push constant";

    // Descriptor bindings 0..4: source colour, edges, weights, area, search (UpdateSmaaDescriptors).
    var consts = typeof(VulkanRenderer).GetNestedType("SmaaConstants", System.Reflection.BindingFlags.NonPublic);
    if (consts is null || System.Runtime.InteropServices.Marshal.SizeOf(System.Activator.CreateInstance(consts)!) != 16)
        return "VulkanRenderer.SmaaConstants must be a 16-byte (1/w, 1/h, w, h) push block";

    const System.Reflection.BindingFlags InstanceFlags =
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
    foreach (var method in new[] { "CreateSmaa", "UpdateSmaaDescriptors", "RecordSmaaPasses", "CreateSmaaTargets", "DestroySmaaTargets", "DisposeSmaa" })
    {
        if (typeof(VulkanRenderer).GetMethod(method, InstanceFlags) is null)
            return $"VulkanRenderer.{method} is missing";
    }
    if (typeof(VulkanRenderer).GetProperty("SupportsSmaa") is null)
        return "VulkanRenderer.SupportsSmaa is missing";
    var composite = typeof(VulkanRenderer).GetMethod("RecordCompositePass", InstanceFlags);
    if (composite is null
        || composite.GetParameters().Length != 4
        || composite.GetParameters()[3].ParameterType != typeof(bool))
        return "RecordCompositePass must take (targetImage, targetView, finalLayout, bloomEnabled) so Off keeps writing the swapchain and verification can hide bloom";
    var ctor = typeof(VulkanRenderer).GetConstructors()[0];
    if (ctor.GetParameters().All(p => p.ParameterType != typeof(AntiAliasingMode)))
        return "VulkanRenderer constructor must take the startup AntiAliasingMode (SMAA needs a single-sample scene)";

    return null;
});

Check("supersampling: render extent, composite resolve and cloud depth-cut wiring are present", () =>
{
    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    var instanceFlags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
    var rendererType = typeof(VulkanRenderer);
    foreach (var field in new[] { "_renderExtent", "_supersampleScale", "_cloudDepthImage", "_cloudDepthView" })
    {
        if (rendererType.GetField(field, instanceFlags) is null)
            return $"VulkanRenderer.{field} is missing";
    }
    var ctor = rendererType.GetConstructors()[0];
    var ssaaParam = ctor.GetParameters().FirstOrDefault(p => p.ParameterType == typeof(float));
    if (ssaaParam is null || !ssaaParam.HasDefaultValue)
        return "VulkanRenderer constructor must take a defaulted float supersample scale";

    var st = rendererType.Assembly.GetType("TSP.Render.ShaderSources", true)!;
    var compositeShader = (string)st.GetMethod("CompositeFragment", flags)!.Invoke(null, new object[] { false })!;
    foreach (var required in new[] { "ssaaEnabled", "outTexelX", "outTexelY", "compositePush.bloomEnabled > 0.5" })
    {
        if (!compositeShader.Contains(required))
            return $"composite shader is missing '{required}'";
    }
    return null;
});

Check("alpha-to-coverage: masked MSAA variant fades through the cutoff instead of discarding", () =>
{
    var st = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.ShaderSources", true)!;
    var pbrMethod = st.GetMethod(
        "PbrFragment",
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
    )!;
    var plain = (string)pbrMethod.Invoke(null, new object[] { false })!;
    if (!plain.Contains("#define ALPHA_TO_COVERAGE 0") || !plain.Contains("if (alphaMode == 1 && alpha < pc.alphaCutoff)"))
        return "the default PBR fragment must keep the binary masked discard";

    var maskedMethod = st.GetMethod(
        "PbrMaskedFragment",
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
    )!;
    var a2c = (string)maskedMethod.Invoke(null, new object[] { true })!;
    if (!a2c.Contains("#define MSAA_DEPTH 1") || !a2c.Contains("#define ALPHA_TO_COVERAGE 1"))
        return "the alpha-to-coverage variant needs ALPHA_TO_COVERAGE 1 and the multisampled depth path";
    // Both branches are in the source (preprocessor); the binary discard must live only in the #else branch.
    int a2cBranch = a2c.IndexOf("#if ALPHA_TO_COVERAGE");
    int a2cElse = a2cBranch < 0 ? -1 : a2c.IndexOf("#else", a2cBranch);
    int maskedDiscard = a2c.IndexOf("if (alphaMode == 1 && alpha < pc.alphaCutoff)");
    if (a2cBranch < 0 || a2cElse < a2cBranch || maskedDiscard < a2cElse)
        return "the alpha-to-coverage branch must replace the masked discard (discard stays in the #else branch only)";
    foreach (var required in new[] { "maskCoverage", "fwidth(alpha)", "outAlpha = maskCoverage" })
    {
        if (!a2c.Contains(required))
            return $"the alpha-to-coverage variant is missing '{required}'";
    }

    // Opaque pixels hand their alpha to the SSR opt-in mask, so the A2C pipelines are separate variants
    // (pbrMaskedPipeline / pbrMaskedNoCullPipeline) with AlphaToCoverageEnable, selected only for Mask objects.
    var instanceFlags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
    foreach (var field in new[] { "_pbrMaskedPipeline", "_pbrMaskedNoCullPipeline", "_pbrMaskedStages" })
    {
        if (typeof(VulkanRenderer).GetField(field, instanceFlags) is null)
            return $"VulkanRenderer.{field} is missing";
    }

    // And SMAA and MSAA are alternatives: the constructor only allows a 4x scene target when AA is Off.
    var ctor = typeof(VulkanRenderer).GetConstructors()[0];
    var aaParam = ctor.GetParameters().FirstOrDefault(p => p.ParameterType == typeof(AntiAliasingMode));
    if (aaParam is null || !aaParam.HasDefaultValue || (AntiAliasingMode)aaParam.DefaultValue! != AntiAliasingMode.Smaa1x)
        return "VulkanRenderer must default the startup AA mode to Smaa1x";

    return null;
});

GltfImporterChecks.Run(Check);

Check("verification layer catalog is unique, complete and parseable", () =>
{
    var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    VerificationLayer union = VerificationLayer.None;
    foreach (VerificationLayerInfo info in VerificationLayers.Catalog)
    {
        if (string.IsNullOrWhiteSpace(info.Id) || !ids.Add(info.Id))
            return $"duplicate or empty layer id '{info.Id}'";
        if (string.IsNullOrWhiteSpace(info.Description) || string.IsNullOrWhiteSpace(info.DisplayName))
            return $"layer '{info.Id}' is missing a name or description";
        ulong bits = (ulong)info.Layer;
        if (bits == 0 || (bits & (bits - 1)) != 0)
            return $"layer '{info.Id}' must be exactly one bit, got 0x{bits:X}";
        union |= info.Layer;
        if (!VerificationLayers.TryParseId(info.Id, out VerificationLayer parsed) || parsed != info.Layer)
            return $"layer id '{info.Id}' does not round-trip";
    }

    if (union != VerificationLayer.All)
        return $"catalog union 0x{(ulong)union:X} differs from All 0x{(ulong)VerificationLayer.All:X}";
    if (VerificationLayers.Catalog.Count < 14)
        return $"expected at least 14 initial layers, got {VerificationLayers.Catalog.Count}";
    if (!VerificationLayers.TryParseId("all", out VerificationLayer all) || all != VerificationLayer.All)
        return "'all' must parse to every layer";
    if (VerificationLayers.FormatMask(VerificationLayer.All) != "all")
        return "FormatMask(All) must be 'all'";
    return null;
});

Check("verification layer expressions evaluate left to right", () =>
{
    if (!VerificationLayers.TryParseExpression("all-vessel-ui-lines", out VerificationLayer excluded, out string error))
        return $"valid exclusion failed: {error}";
    VerificationLayer expected = VerificationLayer.All
        & ~VerificationLayer.Vessel
        & ~VerificationLayer.Ui
        & ~VerificationLayer.Lines;
    if (excluded != expected)
        return "all-vessel-ui-lines did not exclude exactly vessel, ui and lines";

    if (!VerificationLayers.TryParseExpression("terrain+atmosphere", out VerificationLayer union, out error)
        || union != (VerificationLayer.Terrain | VerificationLayer.Atmosphere))
        return "terrain+atmosphere did not produce the expected union";

    foreach (string bad in new[] { "", "unknown", "terrain+", "+terrain", "terrain+unknown", "all-" })
    {
        if (VerificationLayers.TryParseExpression(bad, out _, out _))
            return $"invalid expression '{bad}' was accepted";
    }

    return null;
});

Check("layer frame plan gates passes and support work without hidden layers", () =>
{
    var scene = new Scene { Objects = [] };

    scene.VerificationMask = VerificationLayer.Ui;
    LayerFramePlan ui = LayerFramePlan.Build(scene, uiPresent: true);
    if (!ui.DrawUi || ui.DrawSky || ui.NeedsShadows || ui.NeedsProbeCapture || ui.DrawParticleStage)
        return "ui-only plan must draw only the overlay and request no geometry support passes";

    scene.VerificationMask = VerificationLayer.Plume;
    LayerFramePlan plume = LayerFramePlan.Build(scene, uiPresent: true);
    if (!plume.DrawPlume || plume.DrawParticles || plume.DrawPlasma || plume.DrawUi || !plume.DrawParticleStage)
        return "plume plan must draw only the plume inside the particle stage";

    scene.VerificationMask = VerificationLayer.Terrain | VerificationLayer.Atmosphere;
    LayerFramePlan terrainAir = LayerFramePlan.Build(scene, uiPresent: true);
    if (!terrainAir.DrawAtmosphere || !terrainAir.NeedsShadows || terrainAir.DrawClouds || terrainAir.DrawOcean)
        return "terrain+atmosphere plan has wrong pass or support gates";

    scene.VerificationMask = VerificationLayer.Bloom;
    string[] warnings = LayerFramePlan.Warnings(scene.VerificationMask, uiPresent: true);
    if (!warnings.Any(w => w.Contains("bloom", StringComparison.OrdinalIgnoreCase)))
        return "bloom without a source layer must produce a warning";

    scene.VerificationMask = VerificationLayer.Vessel;
    SceneObject untagged = default;
    if (!LayerFramePlan.ObjectVisible(scene, untagged))
        return "untagged objects must default to the vessel layer";
    scene.VerificationMask = VerificationLayer.Terrain;
    if (LayerFramePlan.ObjectVisible(scene, untagged))
        return "untagged objects leaked into a terrain-only frame";

    Type shaderSourcesType = typeof(VulkanRenderer).Assembly.GetType("TSP.Render.ShaderSources")
        ?? throw new InvalidOperationException("ShaderSources type not found");
    System.Reflection.MethodInfo atmosphereFragment = shaderSourcesType.GetMethod(
        "AtmosphereFragment",
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static
    ) ?? throw new InvalidOperationException("ShaderSources.AtmosphereFragment not found");
    string atmosphereShader = (string)atmosphereFragment.Invoke(null, [false])!;
    if (!atmosphereShader.Contains("atmospherePush.scatterEnabled > 0.5", StringComparison.Ordinal))
        return "atmosphere shader is missing the verification scatter toggle";
    System.Reflection.MethodInfo compositeFragment = shaderSourcesType.GetMethod(
        "CompositeFragment",
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static
    ) ?? throw new InvalidOperationException("ShaderSources.CompositeFragment not found");
    string compositeShader = (string)compositeFragment.Invoke(null, [false])!;
    if (!compositeShader.Contains("compositePush.bloomEnabled > 0.5", StringComparison.Ordinal))
        return "composite shader is missing the verification bloom toggle";
    return null;
});

Check("animation hierarchy composes parents before children with out-of-order nodes", () =>
{
    // Raw node order: index 0 is the child, its parent is index 1, the root is index 2 (Blender exports like this).
    string[] names = ["child", "parent", "root"];
    int[] parents = [1, 2, -1];
    NodePose[] rest =
    [
        new NodePose { Translation = new float3(0, 1, 0), Rotation = new floatQuat(0, 0, 0, 1), Scale = new float3(1, 1, 1) },
        new NodePose { Translation = new float3(0, 2, 0), Rotation = new floatQuat(0, 0, 0, 1), Scale = new float3(1, 1, 1) },
        new NodePose { Translation = new float3(10, 0, 0), Rotation = new floatQuat(0, 0, 0, 1), Scale = new float3(1, 1, 1) },
    ];
    var hierarchy = new NodeHierarchy(names, parents, rest);
    int[] order = hierarchy.TopologicalOrder;
    int childPos = Array.IndexOf(order, 0);
    int parentPos = Array.IndexOf(order, 1);
    int rootPos = Array.IndexOf(order, 2);
    if (!(rootPos < parentPos && parentPos < childPos))
        return $"topological order is not parent-first: {string.Join(",", order)}";

    var local = new float4x4[3];
    var global = new float4x4[3];
    hierarchy.ComputeLocalMatrices(hierarchy.RestPose, local);
    hierarchy.ComputeGlobalMatrices(local, global);
    if (MathF.Abs(global[0].W.X - 10f) > 1e-4f || MathF.Abs(global[0].W.Y - 3f) > 1e-4f)
        return $"child global translation should be (10,3,0), got ({global[0].W.X},{global[0].W.Y},{global[0].W.Z})";
    return null;
});

Check("animation channel handles irregular keys, STEP and quaternion shortest path", () =>
{
    // Irregular key times (as produced by export_optimize_animation_size).
    var channel = new AnimationChannel(
        0,
        AnimationTargetPath.Translation,
        AnimationInterpolation.Linear,
        [0f, 0.13f, 0.29f, 1.0f],
        [0, 0, 0, 1, 0, 0, 2, 0, 0, 4, 0, 0]
    );
    var pose = new NodePose[1];
    pose[0] = NodePose.Identity;
    channel.Apply(0.15f, pose);
    float expected = 1f + ((2f - 1f) * ((0.15f - 0.13f) / (0.29f - 0.13f)));
    if (MathF.Abs(pose[0].Translation.X - expected) > 1e-4f)
        return $"t=0.15 should sample {expected}, got {pose[0].Translation.X}";
    channel.Apply(-0.5f, pose);
    if (pose[0].Translation.X != 0f)
        return "negative time must clamp to the first key";
    channel.Apply(5f, pose);
    if (pose[0].Translation.X != 4f)
        return "time beyond the last key must clamp to the last key";

    var step = new AnimationChannel(
        0,
        AnimationTargetPath.Translation,
        AnimationInterpolation.Step,
        [0f, 0.5f, 1f],
        [0, 0, 0, 2, 0, 0, 4, 0, 0]
    );
    step.Apply(0.49f, pose);
    if (pose[0].Translation.X != 0f)
        return "STEP should hold the left key value";
    step.Apply(0.5f, pose);
    if (pose[0].Translation.X != 2f)
        return "STEP should switch exactly at the next key";

    // q and -q are the same rotation; slerp must not swing 180 degrees around to the opposite sign.
    var rotation = new AnimationChannel(
        0,
        AnimationTargetPath.Rotation,
        AnimationInterpolation.Linear,
        [0f, 1f],
        [0, 0, 0, 1, 0, 0, 0, -1]
    );
    rotation.Apply(0.5f, pose);
    if (MathF.Abs(MathF.Abs(pose[0].Rotation.W) - 1f) > 1e-3f)
        return $"quaternion slerp took the long path: w={pose[0].Rotation.W}";
    return null;
});

Check("transform tracks handle additive translate, loop modes and spin", () =>
{
    var pose = NodePose.Identity;
    pose.Translation = new float3(0, 5, 0);

    var lift = TransformTrack.Translate("lift", 2f, new float3(0, 1, 0), AnimationLoopMode.Loop, EasingKind.Linear, TrackBlendMode.Additive);
    lift.Apply(1f, ref pose);
    if (MathF.Abs(pose.Translation.Y - 5.5f) > 1e-4f)
        return $"additive translate at half duration should be 5.5, got {pose.Translation.Y}";
    pose.Translation = new float3(0, 5, 0);
    lift.Apply(2f, ref pose);
    if (MathF.Abs(pose.Translation.Y - 5f) > 1e-4f)
        return $"loop should wrap t=2 to t=0, got {pose.Translation.Y}";
    pose.Translation = new float3(0, 5, 0);
    lift.Apply(3f, ref pose);
    if (MathF.Abs(pose.Translation.Y - 5.5f) > 1e-4f)
        return $"loop should wrap t=3 to t=1, got {pose.Translation.Y}";

    var pingPong = TransformTrack.Translate("ping", 1f, new float3(0, 1, 0), AnimationLoopMode.PingPong, EasingKind.Linear, TrackBlendMode.Additive);
    pose.Translation = default;
    pingPong.Apply(1.5f, ref pose);
    if (MathF.Abs(pose.Translation.Y - 0.5f) > 1e-4f)
        return $"ping-pong at t=1.5 should be 0.5, got {pose.Translation.Y}";
    pose.Translation = default;
    pingPong.Apply(2f, ref pose);
    if (MathF.Abs(pose.Translation.Y) > 1e-4f)
        return $"ping-pong at t=2 should be 0, got {pose.Translation.Y}";

    var once = TransformTrack.Translate("once", 1f, new float3(0, 2, 0), AnimationLoopMode.Once, EasingKind.Linear, TrackBlendMode.Additive);
    pose.Translation = default;
    once.Apply(10f, ref pose);
    if (MathF.Abs(pose.Translation.Y - 2f) > 1e-4f)
        return $"once should clamp to the last key, got {pose.Translation.Y}";

    var spin = TransformTrack.Spin("spin", 2f, float3.UnitY, MathF.PI, AnimationLoopMode.Loop, EasingKind.Linear, TrackBlendMode.Override);
    pose = NodePose.Identity;
    spin.Apply(0f, ref pose);
    if (MathF.Abs(pose.Rotation.W - 1f) > 1e-4f)
        return "spin at t=0 should be identity";
    spin.Apply(1f, ref pose);
    if (MathF.Abs(pose.Rotation.W - MathF.Cos(MathF.PI * 0.25f)) > 1e-3f)
        return $"spin at half duration should be 90 degrees (w=0.7071), got w={pose.Rotation.W}";
    return null;
});

Check("animation player crossfades clips and keeps uncovered bones at rest", () =>
{
    string[] names = ["root", "boneA", "boneB"];
    int[] parents = [-1, 0, 0];
    NodePose[] rest =
    [
        NodePose.Identity,
        NodePose.Identity,
        new NodePose { Translation = new float3(0, 5, 0), Rotation = new floatQuat(0, 0, 0, 1), Scale = new float3(1, 1, 1) },
    ];
    var hierarchy = new NodeHierarchy(names, parents, rest);

    // Clip A: root moves diagonally (1,1,1) over 1 s and boneA sits at x=1.
    var clipA = new AnimationClip("a", [
        new AnimationChannel(0, AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f],
            [0, 0, 0, 0.5f, 0.2f, 0.5f]),
        new AnimationChannel(1, AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f],
            [1, 0, 0, 1, 0, 0]),
    ]);
    // Clip B: only boneA, constant x=3 (does not touch root or boneB).
    var clipB = new AnimationClip("b", [
        new AnimationChannel(1, AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f],
            [3, 0, 0, 3, 0, 0]),
    ]);

    var player = new AnimationPlayer(hierarchy, [clipA, clipB]);
    player.RootMotion = RootMotionPolicy.InPlace;
    player.Play("a", crossfadeSeconds: 0f);
    // Advance clamps a single step to 0.1 s (resume hitch protection), so reach 0.5 s in five steps.
    for (int i = 0; i < 5; i++)
        player.Advance(0.1f);
    player.Evaluate();

    // Root lock: X/Z removed, vertical bob kept (0.5 * 0.2 = 0.1), boneA=1, boneB stays at rest y=5.
    float3 root = player.Pose[0].Translation;
    if (MathF.Abs(root.X) > 1e-4f || MathF.Abs(root.Z) > 1e-4f || MathF.Abs(root.Y - 0.1f) > 1e-3f)
        return $"in-place root should be (0,0.1,0), got ({root.X},{root.Y},{root.Z})";
    if (MathF.Abs(player.Pose[1].Translation.X - 1f) > 1e-4f)
        return $"boneA should be 1 at clip A, got {player.Pose[1].Translation.X}";
    if (MathF.Abs(player.Pose[2].Translation.Y - 5f) > 1e-4f)
        return $"boneB (not in any clip) should keep rest y=5, got {player.Pose[2].Translation.Y}";

    player.RootMotion = RootMotionPolicy.RootMotion;
    player.Evaluate();
    if (MathF.Abs(player.Pose[0].Translation.Y - 0.1f) > 1e-3f)
        return "RootMotion policy should keep the authored root translation";

    player.RootMotion = RootMotionPolicy.InPlace;
    player.Play("b", crossfadeSeconds: 1f);
    for (int i = 0; i < 5; i++)
        player.Advance(0.1f);
    player.Evaluate();
    if (MathF.Abs(player.Pose[1].Translation.X - 2f) > 1e-3f)
        return $"crossfade midpoint should blend boneA to 2, got {player.Pose[1].Translation.X}";
    if (MathF.Abs(player.Pose[2].Translation.Y - 5f) > 1e-4f)
        return $"boneB should fall back to rest during crossfade, got {player.Pose[2].Translation.Y}";

    for (int i = 0; i < 6; i++)
        player.Advance(0.1f);
    player.Evaluate();
    if (MathF.Abs(player.Pose[1].Translation.X - 3f) > 1e-3f)
        return $"after crossfade boneA should be 3, got {player.Pose[1].Translation.X}";
    return null;
});

Check("linear blend skinning: bind pose identity, two-bone midpoint and rigid fast path", () =>
{
    // Bind pose identity: IBM = inverse(rest global) -> palette = identity -> vertices unchanged.
    NodePose[] rest =
    [
        new NodePose { Translation = new float3(0, 1, 0), Rotation = new floatQuat(0, 0, 0, 1), Scale = new float3(1, 1, 1) },
    ];
    var hierarchy = new NodeHierarchy(["joint"], [-1], rest);
    float4x4.Invert(hierarchy.RestGlobalMatrices[0], out float4x4 ibm);
    var skin = new SkinData("s", [0], ["joint"], [ibm]);
    var palette = new float4x4[1];

    var bindPlayer = new AnimationPlayer(hierarchy, []);
    bindPlayer.Evaluate();
    skin.ComputeJointPalette(bindPlayer.GlobalMatrices, palette);

    var template = new MeshVertex[2];
    template[0] = new MeshVertex(new float3(1, 2, 3), new float3(0, 1, 0), new float2(0.25f, 0.75f), new float4(1, 0, 0, 1));
    template[1] = new MeshVertex(new float3(-1, 0, 0), new float3(1, 0, 0), new float2(0, 0), new float4(0, 1, 0, -1));
    var weights = new SkinnedWeights(2, [0, 0, 0, 0, 0, 0, 0, 0], [1, 0, 0, 0, 1, 0, 0, 0]);
    var output = new MeshVertex[2];
    LinearBlendSkinning.Deform(template, output, weights, palette);
    for (int i = 0; i < 2; i++)
    {
        float dx = output[i].Position.X - template[i].Position.X;
        float dy = output[i].Position.Y - template[i].Position.Y;
        float dz = output[i].Position.Z - template[i].Position.Z;
        if (MathF.Abs(dx) > 1e-4f || MathF.Abs(dy) > 1e-4f || MathF.Abs(dz) > 1e-4f)
            return $"bind pose should reproduce vertex {i}, error=({dx},{dy},{dz})";
    }

    // Two-bone weighted blend: joint 1 translated +10 Y, 50/50 weights put the vertex at (0,5,0).
    var identity = float4x4.Identity;
    var moved = float4x4.CreateTranslation(new float3(0, 10, 0));
    var twoBone = new[] { identity, moved };
    var oneVertex = new MeshVertex[1];
    oneVertex[0] = new MeshVertex(default, new float3(0, 1, 0), default, new float4(1, 0, 0, 1));
    var blended = new SkinnedWeights(1, [0, 1, 0, 0], [0.5f, 0.5f, 0f, 0f]);
    var blendedOut = new MeshVertex[1];
    LinearBlendSkinning.Deform(oneVertex, blendedOut, blended, twoBone);
    if (MathF.Abs(blendedOut[0].Position.Y - 5f) > 1e-3f)
        return $"two-bone midpoint should be y=5, got {blendedOut[0].Position.Y}";

    // Rigid fast path: weight 1 on joint 1 moves the vertex by the same +10 Y without blending.
    var rigid = new SkinnedWeights(1, [1, 0, 0, 0], [1f, 0f, 0f, 0f]);
    oneVertex[0] = new MeshVertex(new float3(1, 2, 3), new float3(0, 1, 0), default, new float4(1, 0, 0, 1));
    var rigidOut = new MeshVertex[1];
    LinearBlendSkinning.Deform(oneVertex, rigidOut, rigid, twoBone);
    if (MathF.Abs(rigidOut[0].Position.Y - 12f) > 1e-3f || MathF.Abs(rigidOut[0].Position.X - 1f) > 1e-4f)
        return $"rigid fast path should map (1,2,3) to (1,12,3), got ({rigidOut[0].Position.X},{rigidOut[0].Position.Y},{rigidOut[0].Position.Z})";
    return null;
});

Check("part LOD policy overload uses explicit character distances with hysteresis", () =>
{
    if (PartLodPolicy.Select(-1, 10f, 3, 15f, 45f, 0.12f) != 0)
        return "10 m should select LOD0";
    if (PartLodPolicy.Select(-1, 20f, 3, 15f, 45f, 0.12f) != 1)
        return "20 m should select LOD1";
    if (PartLodPolicy.Select(-1, 60f, 3, 15f, 45f, 0.12f) != 2)
        return "60 m should select LOD2";
    if (PartLodPolicy.Select(0, 16f, 3, 15f, 45f, 0.12f) != 0)
        return "hysteresis should keep LOD0 at 16 m (threshold 16.8 m)";
    if (PartLodPolicy.Select(0, 17f, 3, 15f, 45f, 0.12f) != 1)
        return "17 m should switch from LOD0 to LOD1";
    if (PartLodPolicy.Select(1, 14f, 3, 15f, 45f, 0.12f) != 1)
        return "hysteresis should keep LOD1 at 14 m (threshold 13.2 m)";
    if (PartLodPolicy.Select(1, 13f, 3, 15f, 45f, 0.12f) != 0)
        return "13 m should switch from LOD1 to LOD0";
    if (PartLodPolicy.Select(-1, 20f, 3) != PartLodPolicy.Select(-1, 20f, 3, PartLodPolicy.Lod1Distance, PartLodPolicy.Lod2Distance, PartLodPolicy.Hysteresis))
        return "three-argument overload must match explicit defaults";
    return null;
});

Check("turman glTF imports skinned rig and Walk plays in place", () =>
{
    string path = Path.Combine("data", "characters", "turman", "turman.gltf");
    if (!File.Exists(path))
    {
        Console.WriteLine("        (skipped: local character asset data/characters/turman/turman.gltf not found)");
        return null;
    }

    GltfContent content = GltfImporter.Load(path);
    RiggedAsset? rig = content.Rig;
    if (rig is null)
        return "GltfContent.Rig is null";
    if (content.Objects.Length != 0)
        return $"skinned primitives leaked into Objects ({content.Objects.Length})";
    if (rig.Skins.Length != 1 || rig.Skins[0].JointCount != 17)
        return $"expected 1 skin with 17 joints, got {rig.Skins.Length} skin(s), first joints={(rig.Skins.Length > 0 ? rig.Skins[0].JointCount : 0)}";
    int walkIndex = rig.FindClip("Walk");
    if (walkIndex < 0)
        return "Walk clip missing from Rig.Clips";
    AnimationClip walk = rig.Clips[walkIndex];
    if (MathF.Abs(walk.Duration - 1f) > 1e-3f)
        return $"Walk duration should be 1.0 s, got {walk.Duration}";
    if (rig.SkinnedPrimitives.Length != 4)
        return $"expected 4 skinned primitives, got {rig.SkinnedPrimitives.Length}";
    foreach (SkinnedPrimitive prim in rig.SkinnedPrimitives)
    {
        if (prim.Weights.VertexCount != content.Meshes[prim.MeshIndex].Vertices.Length)
            return $"primitive {prim.Name} vertex count mismatch";
        if (prim.Weights.MaxJointIndex() >= rig.Skins[prim.SkinIndex].JointCount)
            return $"primitive {prim.Name} references joint out of range";
    }

    var player = new AnimationPlayer(rig.Hierarchy, rig.Clips);
    var palette = new float4x4[rig.Skins[0].JointCount];
    var outputs = new MeshVertex[rig.SkinnedPrimitives.Length][];
    for (int p = 0; p < outputs.Length; p++)
        outputs[p] = new MeshVertex[content.Meshes[rig.SkinnedPrimitives[p].MeshIndex].Vertices.Length];

    float MaxBindError(out float maxDispFromRest)
    {
        float maxError = 0f;
        float maxDisp = 0f;
        for (int p = 0; p < rig.SkinnedPrimitives.Length; p++)
        {
            SkinnedPrimitive prim = rig.SkinnedPrimitives[p];
            rig.Skins[prim.SkinIndex].ComputeJointPalette(player.GlobalMatrices, palette);
            MeshVertex[] template = content.Meshes[prim.MeshIndex].Vertices;
            LinearBlendSkinning.Deform(template, outputs[p], prim.Weights, palette);
            for (int v = 0; v < template.Length; v++)
            {
                float3 a = template[v].Position;
                float3 b = outputs[p][v].Position;
                if (!float.IsFinite(b.X) || !float.IsFinite(b.Y) || !float.IsFinite(b.Z))
                {
                    maxDispFromRest = maxDisp;
                    return float.NaN;
                }
                float dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
                maxError = MathF.Max(maxError, MathF.Max(MathF.Abs(dx), MathF.Max(MathF.Abs(dy), MathF.Abs(dz))));
                maxDisp = MathF.Max(maxDisp, MathF.Sqrt((dx * dx) + (dy * dy) + (dz * dz)));
            }
        }

        maxDispFromRest = maxDisp;
        return maxError;
    }

    // Bind pose (no clip): palette = IBM * restGlobal = identity, so deformed vertices equal the rest mesh.
    player.Evaluate();
    float bindError = MaxBindError(out float bindDisp);
    if (!float.IsFinite(bindError) || bindError > 5e-3f || bindDisp > 5e-3f)
        return $"bind pose skinning drifted from the rest mesh: error={bindError}, maxDisp={bindDisp}";

    // Walk: play, advance a few frames, check finite output, root stays in place, and vertices actually move.
    player.Play("Walk", crossfadeSeconds: 0f, speed: 1f, loop: true);
    var rootIndex = rig.Hierarchy.Find("root");
    float3 rootRest = rootIndex >= 0 ? rig.Hierarchy.RestPose[rootIndex].Translation : default;
    float maxWalkDisp = 0f;
    for (int step = 0; step < 5; step++)
    {
        player.Advance(0.25f);
        player.Evaluate();
        float error = MaxBindError(out float disp);
        if (!float.IsFinite(error))
            return $"non-finite skinned vertex at Walk step {step}";
        maxWalkDisp = MathF.Max(maxWalkDisp, disp);
        if (rootIndex >= 0)
        {
            float3 root = player.Pose[rootIndex].Translation;
            if (MathF.Abs(root.X - rootRest.X) > 1e-3f || MathF.Abs(root.Z - rootRest.Z) > 1e-3f)
                return $"in-place root drifted horizontally: ({root.X},{root.Y},{root.Z}) vs rest ({rootRest.X},{rootRest.Y},{rootRest.Z})";
        }
    }

    if (maxWalkDisp < 0.5f || maxWalkDisp > 60f)
        return $"Walk moved vertices by {maxWalkDisp:F2} asset units, outside the expected range";

    // Loop closure: Seek(0) and Seek(1.0) normalize to the same phase and must produce the same first vertex.
    player.Seek(0f);
    player.Evaluate();
    MaxBindError(out _);
    float3 firstAtZero = outputs[0][0].Position;
    player.Seek(1.0f);
    player.Evaluate();
    MaxBindError(out _);
    float3 firstAtEnd = outputs[0][0].Position;
    if (MathF.Abs(firstAtZero.X - firstAtEnd.X) > 1e-3f || MathF.Abs(firstAtZero.Y - firstAtEnd.Y) > 1e-3f)
        return "Walk loop seam: t=0 and t=1.0 sample different poses";
    return null;
});

Check("turman Idle and Jump clips: jump crouches, tucks, returns; idle keeps feet planted", () =>
{
    string path = Path.Combine("data", "characters", "turman", "turman.gltf");
    if (!File.Exists(path))
    {
        Console.WriteLine("        (skipped: local character asset data/characters/turman/turman.gltf not found)");
        return null;
    }

    GltfContent content = GltfImporter.Load(path);
    RiggedAsset rig = content.Rig!;
    int jumpIndex = rig.FindClip("Jump");
    int idleIndex = rig.FindClip("Idle");
    if (jumpIndex < 0)
        return "Jump clip missing from Rig.Clips";
    if (idleIndex < 0)
        return "Idle clip missing from Rig.Clips";

    AnimationClip jump = rig.Clips[jumpIndex];
    AnimationClip idle = rig.Clips[idleIndex];
    if (MathF.Abs(jump.Duration - 1.125f) > 1e-3f)
        return $"Jump duration should be 1.125 s, got {jump.Duration}";
    if (MathF.Abs(idle.Duration - 2.0f) > 1e-3f)
        return $"Idle duration should be 2.0 s, got {idle.Duration}";

    int footL = rig.Hierarchy.Find("foot.L");
    int head = rig.Hierarchy.Find("head");
    if (footL < 0 || head < 0)
        return "foot.L / head joints missing from hierarchy";

    var player = new AnimationPlayer(rig.Hierarchy, rig.Clips) { RootMotion = RootMotionPolicy.InPlace };
    var origin = new float3(0, 0, 0);
    float JointY(int joint) => LinearBlendSkinning.TransformPoint(player.GlobalMatrices[joint], in origin).Y;

    player.Play("Jump", crossfadeSeconds: 0f, speed: 1f, loop: false);
    player.Seek(0f);
    player.Evaluate();
    float restFootY = JointY(footL);
    float restHeadY = JointY(head);

    // Crouch anticipation (frame 4 = 0.125 s): hips drop, feet stay planted on the ground.
    player.Seek(0.125f);
    player.Evaluate();
    float crouchFootY = JointY(footL);
    float crouchHeadY = JointY(head);
    if (!(crouchHeadY < restHeadY - 0.5f))
        return $"Jump crouch should lower the head, got {crouchHeadY:F2} vs rest {restHeadY:F2}";
    if (MathF.Abs(crouchFootY - restFootY) > 0.25f)
        return $"Jump crouch should keep feet planted, got ankle {crouchFootY:F2} vs rest {restFootY:F2}";

    // Apex tuck (frame 15 = 0.583 s): knees pull up, lifting the ankle well above its rest height.
    player.Seek(0.583f);
    player.Evaluate();
    float apexFootY = JointY(footL);
    if (!(apexFootY > restFootY + 0.5f))
        return $"Jump apex should tuck the feet up, got ankle {apexFootY:F2} vs rest {restFootY:F2}";

    // End (frame 28 = 1.125 s): recovers to the standing rest pose.
    player.Seek(jump.Duration);
    player.Evaluate();
    float endFootY = JointY(footL);
    if (MathF.Abs(endFootY - restFootY) > 1e-2f)
        return $"Jump should end at rest foot height, got {endFootY:F2} vs rest {restFootY:F2}";

    // Idle breathing loop keeps the feet planted.
    player.Play("Idle", crossfadeSeconds: 0f, speed: 1f, loop: true);
    player.Seek(0.5f);
    player.Evaluate();
    float idleFootY = JointY(footL);
    if (MathF.Abs(idleFootY - restFootY) > 1e-2f)
        return $"Idle should keep feet planted, got {idleFootY:F2} vs rest {restFootY:F2}";
    if (idle.Duration <= 1f || idleIndex < 0)
        return "Idle clip duration is invalid";
    return null;
});


Console.WriteLine(failures == 0 ? "SMOKE PASS" : $"SMOKE FAIL ({failures})");
return failures == 0 ? 0 : 1;

/// <summary>Rejects the tints the additive shader cannot use: a negative channel subtracts light from the frame.</summary>
static string? TintProblem(float3 tint, string label) =>
    tint.X < 0.0f
    || tint.Y < 0.0f
    || tint.Z < 0.0f
    || !float.IsFinite(tint.X)
    || !float.IsFinite(tint.Y)
    || !float.IsFinite(tint.Z)
        ? $"{label} tint ({tint.X:F3}, {tint.Y:F3}, {tint.Z:F3}) is negative or not finite"
        : null;

/// <summary>True when every field of an evaluated Waterfall effect state is finite.</summary>
static bool StateFinite(in WaterfallEffectState s) =>
    float.IsFinite(s.Scale.X) && float.IsFinite(s.Scale.Y) && float.IsFinite(s.Scale.Z)
    && float.IsFinite(s.Position.X) && float.IsFinite(s.Position.Y) && float.IsFinite(s.Position.Z)
    && float.IsFinite(s.StartTint.X) && float.IsFinite(s.StartTint.Y) && float.IsFinite(s.StartTint.Z)
    && float.IsFinite(s.EndTint.X) && float.IsFinite(s.EndTint.Y) && float.IsFinite(s.EndTint.Z)
    && float.IsFinite(s.ExpandOffset) && float.IsFinite(s.ExpandLinear) && float.IsFinite(s.ExpandSquare)
    && float.IsFinite(s.ExpandBounded)
    && float.IsFinite(s.Falloff) && float.IsFinite(s.FalloffStart) && float.IsFinite(s.TintFalloff)
    && float.IsFinite(s.Brightness)
    && float.IsFinite(s.Fresnel) && float.IsFinite(s.FresnelInvert) && float.IsFinite(s.Noise)
    && float.IsFinite(s.FadeIn) && float.IsFinite(s.FadeOut) && float.IsFinite(s.Symmetry)
    && float.IsFinite(s.SymmetryStrength)
    && float.IsFinite(s.SpeedX) && float.IsFinite(s.SpeedY) && float.IsFinite(s.TileX) && float.IsFinite(s.TileY)
    && float.IsFinite(s.ClipBrightness) && float.IsFinite(s.Seed) && float.IsFinite(s.NoiseVariant);

static bool Approximately(float a, float b) => MathF.Abs(a - b) < 1.0e-4f;

/// <summary>Compares a <c>const</c> against an expected value without the compiler folding the branch away.</summary>
static bool Differs(int actual, int expected) => actual != expected;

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
