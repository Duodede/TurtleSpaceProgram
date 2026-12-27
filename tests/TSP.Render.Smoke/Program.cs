// Headless renderer smoke checks. Exit code 0 means every check passed; anything else is a failure with a reason.
// Ported from tests/ProjectTurtle.Smoke: only the checks that touch TSP.Render remain, so this project
// runs without a window, a GPU, or the simulation layer.
using Brutal.Numerics;
using TSP.Render;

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

Check("sun shadow cascades split geometrically and collapse to the near cascade", () =>
{
    Span<float> radii = stackalloc float[Scene.MaxShadowCascades];
    var count = ShadowCascades.ComputeRadii(12.0f, 1000.0f, Scene.MaxShadowCascades, radii);
    if (count != Scene.MaxShadowCascades)
        return $"expected {Scene.MaxShadowCascades} cascades, got {count}";

    if (MathF.Abs(radii[0] - 12.0f) > 1e-4f || MathF.Abs(radii[count - 1] - 1000.0f) > 1e-2f)
        return $"endpoints drifted: {radii[0]} .. {radii[count - 1]}";

    var ratio = radii[1] / radii[0];
    for (var i = 1; i < count; i++)
    {
        if (radii[i] <= radii[i - 1])
            return $"cascade {i} radius {radii[i]} is not larger than {radii[i - 1]}";

        var step = radii[i] / radii[i - 1];
        if (MathF.Abs(step - ratio) > 1e-3f * ratio)
            return $"cascade ratio {step} at {i} differs from {ratio}";
    }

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

Check("the in-atmosphere plume doubles its display length at sea level", () =>
{
    var plume = PlumeInstance.Create(FuelType.Kerosene, new float3(0, 0, 0), new float3(0, 0, -1));
    var gainVacuum = WaterfallPlume.AtmosphereLengthGain(0.0f);
    var gainSea = WaterfallPlume.AtmosphereLengthGain(1.0f);
    if (MathF.Abs(gainVacuum - 1.0f) > 1e-6f || MathF.Abs(gainSea - 2.0f) > 1e-6f)
        return $"atmosphere length gain is {gainSea} at sea level and {gainVacuum} in vacuum, expected 2 / 1";

    plume.AtmosphericPressure = 1.0f;
    var seaShape = RocketPlume.ComputeShape(plume);
    var baseSea = MathF.Max(seaShape.PlumeLength, plume.Length) * WaterfallPlume.DisplayLengthGain;
    if (MathF.Abs(WaterfallPlume.DisplayLength(plume, seaShape) - (2.0f * baseSea)) > 1e-4f)
        return $"sea-level display length is {WaterfallPlume.DisplayLength(plume, seaShape):F3}, expected twice {baseSea:F3}";

    plume.AtmosphericPressure = 0.0f;
    var vacuumShape = RocketPlume.ComputeShape(plume);
    var baseVacuum = MathF.Max(vacuumShape.PlumeLength, plume.Length) * WaterfallPlume.DisplayLengthGain;
    if (MathF.Abs(WaterfallPlume.DisplayLength(plume, vacuumShape) - baseVacuum) > 1e-4f)
        return $"vacuum display length changed to {WaterfallPlume.DisplayLength(plume, vacuumShape):F3}, expected {baseVacuum:F3}";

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

// ---- Waterfall-style layered plume (the default renderer) ------------------------------------------------
// The whole path is CPU-authorable and headless: density curve, templates, push constants and the shared cone.
// These checks stay parameter-only; the drawn result is covered by the screenshot acceptance in docs/0013.

Check("Waterfall curves clamp at the ends and interpolate between keys", () =>
{
    var empty = new WaterfallCurve();
    if (empty.KeyCount != 0 || empty.Evaluate(0.7f) != 0.0f)
        return "an empty curve is not the safe zero constant";

    var constant = WaterfallCurve.Constant(2.5f);
    if (constant.KeyCount != 0 || constant.Evaluate(0.0f) != 2.5f || constant.Evaluate(1.0f) != 2.5f)
        return "a constant curve does not return its value at both ends";

    var single = new WaterfallCurve(new WaterfallCurve.Key(0.5f, 3.0f));
    if (single.Evaluate(-1.0f) != 3.0f || single.Evaluate(2.0f) != 3.0f)
        return "a single-key curve is not clamped at both ends";

    var curve = new WaterfallCurve(
        new WaterfallCurve.Key(0.0f, 1.0f),
        new WaterfallCurve.Key(0.5f, 2.0f),
        new WaterfallCurve.Key(1.0f, 4.0f)
    );

    if (curve.Evaluate(-0.5f) != 1.0f || curve.Evaluate(1.5f) != 4.0f)
        return "the curve is not clamped outside its key range";

    var first = curve.Evaluate(0.25f);
    if (MathF.Abs(first - 1.5f) > 1e-5f)
        return $"the first segment interpolates to {first:F4}, expected 1.5";

    var second = curve.Evaluate(0.75f);
    if (MathF.Abs(second - 3.0f) > 1e-5f)
        return $"the second segment interpolates to {second:F4}, expected 3.0";

    // Landing on a key must return that key, not the next segment's start.
    if (curve.Evaluate(0.5f) != 2.0f)
        return "evaluating at a keyframe does not return the key value";

    return null;
});

Check("a Waterfall curve rejects keys that are not sorted by density", () =>
{
    try
    {
        _ = new WaterfallCurve(
            new WaterfallCurve.Key(0.6f, 1.0f),
            new WaterfallCurve.Key(0.2f, 2.0f)
        );
    }
    catch (ArgumentException)
    {
        return null;
    }

    return "out-of-order keys were accepted; the template would then interpolate backwards";
});

Check("the Waterfall density axis is clamp(p, 0, 1) ^ 0.5128", () =>
{
    if (WaterfallTemplates.AtmosphereDensity(0.0f) != 0.0f)
        return "p = 0 does not map to d = 0";

    if (MathF.Abs(WaterfallTemplates.AtmosphereDensity(1.0f) - 1.0f) > 1e-6f)
        return "p = 1 does not map to d = 1";

    var expectedQuarter = MathF.Pow(0.25f, WaterfallTemplates.AtmosphereExponent);
    var quarter = WaterfallTemplates.AtmosphereDensity(0.25f);
    if (MathF.Abs(quarter - expectedQuarter) > 1e-6f)
        return $"p = 0.25 maps to {quarter:F6}, expected {expectedQuarter:F6}";

    if (WaterfallTemplates.AtmosphereDensity(3.0f) > 1.0f)
        return "pressures above one atmosphere are not clamped";

    if (WaterfallTemplates.AtmosphereDensity(-1.0f) < 0.0f)
        return "negative pressures are not clamped to zero";

    var previous = -1.0f;
    for (var step = 0; step <= 20; step++)
    {
        var density = WaterfallTemplates.AtmosphereDensity(step / 20.0f);
        if (!float.IsFinite(density) || density < previous)
            return $"the density axis is not monotonic at p = {step / 20.0f:F2}";

        previous = density;
    }

    // Sub-linear by design: a tenth of an atmosphere already moves the plume visibly off its vacuum look.
    if (WaterfallTemplates.AtmosphereDensity(0.1f) <= 0.2f)
        return "the density axis is not sub-linear: 0.1 atm should already be well above d = 0.2";

    return null;
});

Check("every Waterfall template has five named layers with finite curves", () =>
{
    string[] order = ["core", "sheath", "haze", "shock", "glow"];
    FuelType[] fuels =
    [
        FuelType.Kerosene,
        FuelType.Methalox,
        FuelType.Hydrolox,
        FuelType.Hypergolic,
        FuelType.Solid,
    ];

    foreach (var fuel in fuels)
    {
        var layers = WaterfallTemplates.For(fuel);
        if (layers.Length != WaterfallTemplates.LayerCount || layers.Length != order.Length)
            return $"{fuel} has {layers.Length} layers, expected {WaterfallTemplates.LayerCount}";

        for (var i = 0; i < layers.Length; i++)
        {
            if (layers[i].Name != order[i])
                return $"{fuel} layer {i} is '{layers[i].Name}', expected '{order[i]}'";

            if (LayerCurveProblem(layers[i]) is { } problem)
                return $"{fuel}: {problem}";
        }
    }

    return null;
});

Check("the shock layer is a placeholder and only four layers are drawn", () =>
{
    FuelType[] fuels =
    [
        FuelType.Kerosene,
        FuelType.Methalox,
        FuelType.Hydrolox,
        FuelType.Hypergolic,
        FuelType.Solid,
    ];

    foreach (var fuel in fuels)
    {
        var layers = WaterfallTemplates.For(fuel);
        var core = layers[0].Brightness.Evaluate(1.0f);
        var sheath = layers[1].Brightness.Evaluate(1.0f);
        if (!(core > sheath))
            return $"{fuel}: core brightness {core:F3} is not above sheath brightness {sheath:F3} at d = 1";

        var shocks = 0;
        for (var i = 0; i < layers.Length; i++)
        {
            if (!layers[i].IsShock)
                continue;

            shocks++;
            if (i != 3)
                return $"{fuel}: '{layers[i].Name}' is marked as a shock layer but is at index {i}, expected 3";
        }

        if (shocks != 1)
            return $"{fuel} has {shocks} shock layers, expected exactly one";

        // The shock entry is a placeholder now: it is never drawn, and its zero response is why the glow collar
        // stays round while the core ripples.
        if (layers[3].ShockResponse != 0.0f)
            return $"{fuel}: the shock placeholder has ShockResponse {layers[3].ShockResponse:F2}, expected 0";

        if (layers[0].ShockResponse != 1.0f
            || layers[1].ShockResponse != 0.8f
            || layers[2].ShockResponse != 0.5f
            || layers[4].ShockResponse != 0.0f)
            return $"{fuel}: ShockResponse is not core 1.0 / sheath 0.8 / haze 0.5 / glow 0";
    }

    // All four drawn layers share one boundary wave, so the peak draw count is the layer count minus the placeholder.
    // Differs() keeps the const comparison out of an `if (false)` the compiler would flag as unreachable.
    if (Differs(WaterfallPlume.MaxDrawsPerPlume, 4))
        return $"MaxDrawsPerPlume is {WaterfallPlume.MaxDrawsPerPlume}, expected the four drawn layers";

    return null;
});

Check("the Waterfall push block is thirteen tightly packed vec4s", () =>
{
    var size = System.Runtime.CompilerServices.Unsafe.SizeOf<WaterfallPlumeConstants>();
    if (size != 208)
        return $"WaterfallPlumeConstants is {size} bytes, expected 208";

    if (Differs(WaterfallPlumeConstants.SizeOf, 208))
        return $"WaterfallPlumeConstants.SizeOf is {WaterfallPlumeConstants.SizeOf}, expected 208";

    var cam = (int)System.Runtime.InteropServices.Marshal.OffsetOf<WaterfallPlumeConstants>(
        nameof(WaterfallPlumeConstants.Cam)
    );
    if (cam != 32)
        return $"Cam starts at byte {cam}, expected 32 (two vec4s of head/dir)";

    var tint1 = (int)System.Runtime.InteropServices.Marshal.OffsetOf<WaterfallPlumeConstants>(
        nameof(WaterfallPlumeConstants.Tint1)
    );
    if (tint1 != 144)
        return $"Tint1 starts at byte {tint1}, expected 144 (the tenth vec4)";

    var outline = (int)System.Runtime.InteropServices.Marshal.OffsetOf<WaterfallPlumeConstants>(
        nameof(WaterfallPlumeConstants.Outline)
    );
    if (outline != 160)
        return $"Outline starts at byte {outline}, expected 160 (the eleventh vec4)";

    var positions = (int)System.Runtime.InteropServices.Marshal.OffsetOf<WaterfallPlumeConstants>(
        nameof(WaterfallPlumeConstants.ShockPositions)
    );
    if (positions != 176)
        return $"ShockPositions starts at byte {positions}, expected 176 (the twelfth vec4)";

    var strengths = (int)System.Runtime.InteropServices.Marshal.OffsetOf<WaterfallPlumeConstants>(
        nameof(WaterfallPlumeConstants.ShockStrengths)
    );
    if (strengths != 192)
        return $"ShockStrengths starts at byte {strengths}, expected 192 (the thirteenth vec4)";

    return null;
});

Check("BuildDraws packs the physical outline and shock stations into the four layers", () =>
{
    var plume = PlumeInstance.Create(
        FuelType.Kerosene,
        new float3(2, 3, 4),
        new float3(0, 0, -1),
        length: 5.0f
    );
    var destination = new WaterfallPlumeConstants[WaterfallPlume.MaxDrawsPerPlume];
    var layers = WaterfallTemplates.For(plume.Fuel);

    // Draw order is the template order with the shock placeholder skipped: core, sheath, haze, glow.
    int[] drawnLayer = [0, 1, 2, 4];

    foreach (var pressure in new[] { 1.0f, 0.5f, 0.3f, 0.0f })
    {
        plume.AtmosphericPressure = pressure;
        var shape = RocketPlume.ComputeShape(plume);
        var density = WaterfallTemplates.AtmosphereDensity(pressure);
        var displayLength = WaterfallPlume.DisplayLength(plume, shape);
        var reach = displayLength * 1.35f;
        var outline = PlumeOutline.Compute(plume, shape, reach);
        var draws = WaterfallPlume.BuildDraws(plume, shape, 0.0f, 0.05f, new float3(10, 20, 30), destination);

        if (draws != 4)
            return $"p = {pressure} atm emits {draws} draws, expected the four drawn layers";

        for (var i = 0; i < draws; i++)
        {
            var constants = destination[i];
            var layer = layers[drawnLayer[i]];

            // No apex offset: every draw is the full cone at the nozzle, deformed by the boundary wave in the shader.
            var offsetX = constants.Head.X - plume.Position.X;
            var offsetY = constants.Head.Y - plume.Position.Y;
            var offsetZ = constants.Head.Z - plume.Position.Z;
            if (MathF.Abs(offsetX) > 1e-6f || MathF.Abs(offsetY) > 1e-6f || MathF.Abs(offsetZ) > 1e-6f)
                return $"p = {pressure} atm draw {i} ({layer.Name}) is offset from the nozzle";

            // The display length is max(analytic, authored) * 1.20, then the layer's own LengthScale. It has to be
            // clearly longer than the authored 5 m at sea level; the old bullet asserted the raw 5 m length.
            var expectedLength = displayLength * layer.LengthScale.Evaluate(density);
            if (MathF.Abs(constants.Head.W - expectedLength) > 1e-4f)
                return $"p = {pressure} atm draw {i} ({layer.Name}) has length {constants.Head.W:F3}, "
                    + $"expected {expectedLength:F3}";

            if (pressure >= 1.0f && layer.Name == "sheath" && !(constants.Head.W > 7.0f))
                return $"the sea-level sheath is only {constants.Head.W:F3} m long, expected > 7 m";

            // The end-on radial coordinate normalises by the widest ring the mesh draws: the spare Fresnel slot
            // must carry that extent, and it can never be smaller than the exit ring the cone starts from.
            if (!(constants.Fresnel.W >= constants.Dir.W) || !float.IsFinite(constants.Fresnel.W))
                return $"p = {pressure} atm draw {i} ({layer.Name}) has end-on extent {constants.Fresnel.W:F3}, "
                    + $"expected at least the exit radius {constants.Dir.W:F3}";

            // Outline.x is the signed physical amplitude scaled by the layer's share (core 1, sheath 0.8, haze 0.5,
            // glow 0), so the silhouette ripples without every layer moving by the same amount.
            var expectedAmp = outline.Amplitude * layer.ShockResponse;
            if (MathF.Abs(constants.Outline.X - expectedAmp) > 1e-6f)
                return $"p = {pressure} atm draw {i} ({layer.Name}) packs A = {constants.Outline.X:F5}, "
                    + $"expected {expectedAmp:F5} (physical A {outline.Amplitude:F5} × {layer.ShockResponse:F2})";

            // λ, g and L_d are one physical wave per engine: every layer has to carry the same values, not its own.
            if (MathF.Abs(constants.Outline.Y - outline.CellLength) > 1e-5f
                || MathF.Abs(constants.Outline.Z - outline.Growth) > 1e-6f
                || MathF.Abs(constants.Outline.W - outline.DecayLength) > 1e-4f)
                return $"p = {pressure} atm draw {i} ({layer.Name}) does not carry the engine's λ/g/L_d";

            if (!(constants.Outline.Y > 0.0f) || !(constants.Outline.Z > 0.0f) || !(constants.Outline.W > 0.0f))
                return $"p = {pressure} atm draw {i} ({layer.Name}) has a non-positive outline parameter";

            // The four stations are solved once per engine; all layers share the same positions and amplitudes.
            var p0 = constants.ShockPositions;
            var s0 = constants.ShockStrengths;
            if (MathF.Abs(p0.X - outline.ShockPositions.X) > 1e-6f
                || MathF.Abs(p0.Y - outline.ShockPositions.Y) > 1e-6f
                || MathF.Abs(p0.Z - outline.ShockPositions.Z) > 1e-6f
                || MathF.Abs(p0.W - outline.ShockPositions.W) > 1e-6f)
                return $"p = {pressure} atm draw {i} ({layer.Name}) does not carry the solved station positions";

            if (MathF.Abs(s0.X - outline.ShockStrengths.X) > 1e-6f
                || MathF.Abs(s0.Y - outline.ShockStrengths.Y) > 1e-6f
                || MathF.Abs(s0.Z - outline.ShockStrengths.Z) > 1e-6f
                || MathF.Abs(s0.W - outline.ShockStrengths.W) > 1e-6f)
                return $"p = {pressure} atm draw {i} ({layer.Name}) does not carry the solved station strengths";
        }

        // The exit width must be a local maximum at sea level: the core is slightly wider than the exit radius
        // (RadiusScale 1.02), so the base does not read thinner than the first shock station downstream. Vacuum is the
        // opposite: the whole cone is thinner than the exit plane (RadiusScale 0.90).
        if (pressure >= 1.0f && !(destination[0].Dir.W >= plume.ExitRadius - 1.0e-6f))
            return $"sea-level core radius is {destination[0].Dir.W:F4}, expected ≥ exit radius {plume.ExitRadius:F4}";

        if (pressure <= 0.0f && !(destination[0].Dir.W < plume.ExitRadius))
            return $"vacuum core radius is {destination[0].Dir.W:F4}, expected < exit radius {plume.ExitRadius:F4}";

        for (var i = 1; i < draws; i++)
        {
            var first = destination[0];
            var other = destination[i];
            if (other.Outline.Y != first.Outline.Y
                || other.Outline.Z != first.Outline.Z
                || other.Outline.W != first.Outline.W)
                return $"p = {pressure} atm layer {i} changed λ/g/L_d; the wave must be shared in physical space";

            if (other.ShockPositions.X != first.ShockPositions.X
                || other.ShockPositions.Y != first.ShockPositions.Y
                || other.ShockPositions.Z != first.ShockPositions.Z
                || other.ShockPositions.W != first.ShockPositions.W
                || other.ShockStrengths.X != first.ShockStrengths.X
                || other.ShockStrengths.Y != first.ShockStrengths.Y
                || other.ShockStrengths.Z != first.ShockStrengths.Z
                || other.ShockStrengths.W != first.ShockStrengths.W)
                return $"p = {pressure} atm layer {i} changed the shock stations; they must be shared";
        }
    }

    return null;
});

Check("PlumeOutline solves shock stations and a monotonic vacuum plume", () =>
{
    var plume = PlumeInstance.Create(
        FuelType.Kerosene,
        new float3(0, 0, 0),
        new float3(0, 0, -1),
        length: 5.0f
    );

    // Sea level (over-expanded), near matched, the 0.3 atm reference point, high altitude (under-expanded), vacuum.
    float[] pressures = [1.0f, 0.5f, 0.3f, 0.1f, 0.0f];
    var amplitudes = new float[pressures.Length];
    var cellLengths = new float[pressures.Length];
    var growths = new float[pressures.Length];
    var confinements = new float[pressures.Length];

    for (var i = 0; i < pressures.Length; i++)
    {
        plume.AtmosphericPressure = pressures[i];
        var shape = RocketPlume.ComputeShape(plume);
        var displayLength = WaterfallPlume.DisplayLength(plume, shape);
        var reach = displayLength * 1.35f;
        var outline = PlumeOutline.Compute(plume, shape, reach);

        if (!(outline.CellLength > 0.0f))
            return $"p = {pressures[i]} atm gives λ = {outline.CellLength}";

        if (!float.IsFinite(outline.Amplitude) || MathF.Abs(outline.Amplitude) > 0.45f)
            return $"p = {pressures[i]} atm gives |A| = {MathF.Abs(outline.Amplitude):F4}, expected ≤ 0.45";

        // The mean envelope growth has three phases: over-expanded/matched jets barely spread (0.02), under-expansion
        // adds up to 0.18 per unit of (pr - 1), and the unconfined vacuum cone goes to 1.0.
        if (!(outline.Growth > 0.0f) || outline.Growth > 1.0f)
            return $"p = {pressures[i]} atm gives g = {outline.Growth:F4}, expected (0, 1]";

        if (MathF.Abs(outline.DecayLength - (2.5f * outline.CellLength)) > 1e-4f)
            return $"p = {pressures[i]} atm gives L_d = {outline.DecayLength:F4}, expected 2.5λ";

        if (MathF.Abs(outline.ExpansionAngle - shape.ExpansionAngle) > 1e-6f)
            return $"p = {pressures[i]} atm does not carry the lip angle into the outline";

        if (!float.IsFinite(outline.MachDiskPosition) || outline.MachDiskPosition < 0.0f)
            return $"p = {pressures[i]} atm gives a bad Mach-disk stand-off";

        // The first station is the solved Mach disk when there is one, otherwise the 0.55-cell expansion minimum.
        var first = shape.MachDiskStrength > 0.005f ? shape.MachDiskPosition : 0.55f * outline.CellLength;
        var positions = new[] { outline.ShockPositions.X, outline.ShockPositions.Y, outline.ShockPositions.Z, outline.ShockPositions.W };
        if (MathF.Abs(positions[0] - first) > 1e-3f)
            return $"p = {pressures[i]} atm puts station 1 at {positions[0]:F4} m, expected {first:F4} m";

        for (var station = 1; station < positions.Length; station++)
        {
            if (MathF.Abs((positions[station] - positions[station - 1]) - outline.CellLength) > 1e-3f)
                return $"p = {pressures[i]} atm station {station + 1} is not one cell behind station {station}";
        }

        // The station gate also fades with under-expansion: strongly ballooning plumes have no standing train.
        var shockFade = 1.0f - RocketPlume.SmoothStep(1.0f, 2.0f, shape.PressureRatio);
        var strength = Math.Clamp(shape.ShockStrength, 0.0f, 1.0f) * outline.Confinement * shockFade;
        var strengths = new[] { outline.ShockStrengths.X, outline.ShockStrengths.Y, outline.ShockStrengths.Z, outline.ShockStrengths.W };
        for (var station = 0; station < strengths.Length; station++)
        {
            var expected = positions[station] > reach ? 0.0f : strength;
            if (MathF.Abs(strengths[station] - expected) > 1e-5f)
                return $"p = {pressures[i]} atm station {station + 1} strength is {strengths[station]:F4}, "
                    + $"expected {expected:F4} (reach {reach:F3} m)";
        }

        amplitudes[i] = outline.Amplitude;
        cellLengths[i] = outline.CellLength;
        growths[i] = outline.Growth;
        confinements[i] = outline.Confinement;
    }

    // Over-expanded: the first cell pinches in. Under-expanded: the first cell balloons out.
    if (!(amplitudes[0] < 0.0f))
        return $"sea level is over-expanded but A = {amplitudes[0]:F4}, expected negative";

    if (!(amplitudes[3] > 0.0f))
        return $"0.1 atm is under-expanded but A = {amplitudes[3]:F4}, expected positive";

    // Near pressure match the boundary wave is almost gone; 0.3 atm is the reference look.
    if (MathF.Abs(amplitudes[2]) > 0.05f)
        return $"0.3 atm should be close to matched but |A| = {MathF.Abs(amplitudes[2]):F4}";

    // Vacuum: no confinement, no boundary wave, no standing stations, and the widest monotonic opening.
    if (confinements[4] > 1.0e-6f)
        return $"vacuum confinement is {confinements[4]:F4}, expected 0";

    if (MathF.Abs(amplitudes[4]) > 1.0e-6f)
        return $"vacuum A = {amplitudes[4]:F4}, expected 0";

    // Growth phases: sea level is a tight over-expanded jet (g≈0.02), 0.1 atm has real under-expansion (g>0.2),
    // vacuum is the free-expansion limit (g=1).
    if (!(growths[0] < 0.05f))
        return $"sea-level g = {growths[0]:F3}, expected the tight over-expanded ~0.02";

    if (!(growths[3] > 0.6f))
        return $"0.1 atm g = {growths[3]:F3}, expected under-expansion above 0.6";

    if (MathF.Abs(growths[4] - 1.0f) > 1e-6f)
        return $"vacuum g = {growths[4]:F4}, expected exactly 1.0";

    // g is a monotone cubic in ambient pressure (no pressure-ratio branch): walking the bench toward vacuum never
    // steps, so the sweep must be non-decreasing as p falls.
    float[] growthPressures = [1.0f, 0.9f, 0.7f, 0.5f, 0.3f, 0.2f, 0.1f, 0.05f, 0.0f];
    var previousGrowth = -1.0f;
    foreach (var pressure in growthPressures)
    {
        plume.AtmosphericPressure = pressure;
        var shape = RocketPlume.ComputeShape(plume);
        var display = WaterfallPlume.DisplayLength(plume, shape);
        var outline = PlumeOutline.Compute(plume, shape, display * 1.35f);
        if (outline.Growth < previousGrowth - 1.0e-6f)
            return $"g fell from {previousGrowth:F4} to {outline.Growth:F4} at p = {pressure}";

        previousGrowth = outline.Growth;
    }

    if (MathF.Abs(confinements[0] - 1.0f) > 1e-6f)
        return $"sea level confinement is {confinements[0]:F4}, expected 1";

    // Confinement must grow monotonically with ambient pressure: first thin air, then a few hundred pascals.
    float[] confinementPressures = [0.0f, 1.0e-6f, 1.0e-5f, 1.0e-4f, 1.0e-3f, 0.01f, 0.1f, 1.0f];
    var previousConfinement = -1.0f;
    foreach (var pressure in confinementPressures)
    {
        plume.AtmosphericPressure = pressure;
        var outline = PlumeOutline.Compute(plume, RocketPlume.ComputeShape(plume));
        if (outline.Confinement < previousConfinement)
            return $"confinement fell from {previousConfinement:F4} to {outline.Confinement:F4} at p = {pressure}";

        previousConfinement = outline.Confinement;
    }

    // Explicit stations fade continuously through pr = 1..2: 1 atm and 0.3 atm still show knots, 0.2 atm (pr≈2.5)
    // is already essentially gone, and 0.1 / 0.05 / vacuum have none.
    float[] stationPressures = [1.0f, 0.3f, 0.2f, 0.1f, 0.05f, 0.0f];
    var stationStrength = new float[stationPressures.Length];
    for (var i = 0; i < stationPressures.Length; i++)
    {
        plume.AtmosphericPressure = stationPressures[i];
        var shape = RocketPlume.ComputeShape(plume);
        var display = WaterfallPlume.DisplayLength(plume, shape);
        var outline = PlumeOutline.Compute(plume, shape, display * 1.35f);
        stationStrength[i] = outline.ShockStrengths.X;
    }

    if (!(stationStrength[0] > 0.2f))
        return $"sea level should still show knots (S1 = {stationStrength[0]:F4})";

    if (!(stationStrength[1] > 0.0f))
        return $"0.3 atm should still keep weak knots (S1 = {stationStrength[1]:F4})";

    if (!(stationStrength[2] < 0.1f * stationStrength[0]))
        return $"0.2 atm should have faded well below sea level ({stationStrength[2]:F4} vs {stationStrength[0]:F4})";

    for (var i = 3; i < stationStrength.Length; i++)
    {
        if (stationStrength[i] > 1.0e-4f)
            return $"p = {stationPressures[i]} atm still has station strength {stationStrength[i]:F4}";
    }

    // Stations past the drawn gas are cut to zero: with a cut-off just behind the first station only it survives.
    plume.AtmosphericPressure = 1.0f;
    var gateShape = RocketPlume.ComputeShape(plume);
    var fullStations = PlumeOutline.Compute(plume, gateShape, 100.0f);
    var gatedStations = PlumeOutline.Compute(plume, gateShape, fullStations.ShockPositions.X + 1.0e-3f);
    if (!(gatedStations.ShockStrengths.X > 0.0f))
        return "the first station is dropped by a cut-off just behind it";

    if (gatedStations.ShockStrengths.Y != 0.0f
        || gatedStations.ShockStrengths.Z != 0.0f
        || gatedStations.ShockStrengths.W != 0.0f)
        return "stations past visibleLength were not cut to zero";

    // Vacuum radius must not pinch anywhere: sample the drawn boundary wave over the visible length.
    plume.AtmosphericPressure = 0.0f;
    var vacuumShape = RocketPlume.ComputeShape(plume);
    var vacuumDisplay = WaterfallPlume.DisplayLength(plume, vacuumShape);
    var vacuumReach = vacuumDisplay * 1.35f;
    var vacuum = PlumeOutline.Compute(plume, vacuumShape, vacuumReach);
    var allStrengths = new[]
    {
        vacuum.ShockStrengths.X, vacuum.ShockStrengths.Y, vacuum.ShockStrengths.Z, vacuum.ShockStrengths.W,
    };
    for (var station = 0; station < allStrengths.Length; station++)
    {
        if (allStrengths[station] != 0.0f)
            return $"vacuum station {station + 1} has strength {allStrengths[station]:F4}, expected 0";
    }

    var previousRadius = -1.0f;
    for (var sample = 0; sample <= 32; sample++)
    {
        var x = vacuumReach * (sample / 32.0f);
        var radius = 1.0f
            + (vacuum.Growth * (x / plume.ExitRadius))
            + (vacuum.Amplitude
                * MathF.Sin(2.0f * MathF.PI * x / vacuum.CellLength)
                * MathF.Exp(-x / vacuum.DecayLength));

        if (radius < previousRadius - 1.0e-4f)
            return $"the vacuum profile pinches at x = {x:F3} m ({previousRadius:F4} -> {radius:F4})";

        previousRadius = radius;
    }

    if (!(cellLengths[4] > cellLengths[0]))
        return $"vacuum λ = {cellLengths[4]:F3} m is not longer than sea level λ = {cellLengths[0]:F3} m";

    return null;
});

Check("the negative Gerstner profile has a round crest and a sharp trough", () =>
{
    const float q = 0.35f;
    const float Pi = MathF.PI;

    // The outlet must sit on the crest; half a cell downstream must be the trough; the profile is 2*pi periodic.
    if (MathF.Abs(PlumeOutline.NegativeGerstner(0.0f, q) - 1.0f) > 1e-4f)
        return $"phase 0 gives {PlumeOutline.NegativeGerstner(0.0f, q):F5}, expected the +1 crest";

    if (MathF.Abs(PlumeOutline.NegativeGerstner(Pi, q) - (-1.0f)) > 1e-4f)
        return $"phase pi gives {PlumeOutline.NegativeGerstner(Pi, q):F5}, expected the -1 trough";

    if (MathF.Abs(PlumeOutline.NegativeGerstner(2.0f * Pi, q) - 1.0f) > 1e-4f)
        return $"phase 2*pi does not wrap back to the crest";

    // Independent solve of p = theta + q*sin(theta): the helper's four Newton steps must land on the same root.
    float[] phases = [0.3f, 1.1f, 2.4f, 4.2f, 5.5f];
    foreach (var phase in phases)
    {
        var theta = phase;
        for (var iteration = 0; iteration < 12; iteration++)
        {
            var f = theta + (q * MathF.Sin(theta)) - phase;
            theta -= f / (1.0f + (q * MathF.Cos(theta)));
        }

        var residual = MathF.Abs(theta + (q * MathF.Sin(theta)) - phase);
        if (residual >= 1.0e-4f)
            return $"reference solve leaves a residual of {residual:E2} at phase {phase}";

        var expected = MathF.Cos(theta);
        var actual = PlumeOutline.NegativeGerstner(phase, q);
        if (MathF.Abs(actual - expected) > 1e-4f)
            return $"phase {phase}: profile {actual:F5} does not match cos(theta) {expected:F5}";

        if (MathF.Abs(PlumeOutline.NegativeGerstner(phase + (2.0f * Pi), q) - actual) > 1e-4f)
            return $"phase {phase}: the profile is not 2*pi periodic";
    }

    // Sharpness is clamped to [0, 0.95]: negative q behaves like 0, huge q like 0.95.
    if (MathF.Abs(PlumeOutline.NegativeGerstner(1.0f, -3.0f) - PlumeOutline.NegativeGerstner(1.0f, 0.0f)) > 1e-5f)
        return "a negative Gerstner sharpness is not clamped to 0";

    if (MathF.Abs(PlumeOutline.NegativeGerstner(1.0f, 10.0f) - PlumeOutline.NegativeGerstner(1.0f, 0.95f)) > 1e-5f)
        return "a Gerstner sharpness above 0.95 is not clamped";

    // Curvature: second derivative by central difference at the crest and trough. In phase space
    // |G''(pi)/G''(0)| = ((1+q)/(1-q))^2 ~= 4.31, i.e. the trough is much sharper than the crest.
    const float Step = 1.0e-3f;
    var crest = (PlumeOutline.NegativeGerstner(Step, q) - 2.0f + PlumeOutline.NegativeGerstner(-Step, q))
        / (Step * Step);
    var trough = (PlumeOutline.NegativeGerstner(Pi + Step, q)
        - (2.0f * PlumeOutline.NegativeGerstner(Pi, q))
        + PlumeOutline.NegativeGerstner(Pi - Step, q)) / (Step * Step);

    var ratio = MathF.Abs(trough / crest);
    if (crest >= 0.0f || trough <= 0.0f)
        return $"curvature signs are wrong (crest {crest:F3}, trough {trough:F3})";

    if (ratio < 3.5f || ratio > 5.0f)
        return $"|trough/crest| curvature is {ratio:F3}, expected 3.5..5.0 (analytic 4.31)";

    return null;
});

Check("the sea-level boundary wave is damped without touching lower pressures", () =>
{
    // Hydrolox at 1 atm is the fuel where the undamped wave used to sit at |A|≈0.42; the sea-level damping has to
    // bring it to ~0.23 without changing 0.3 atm / 0.1 atm / vacuum.
    var plume = PlumeInstance.Create(
        FuelType.Hydrolox,
        new float3(0, 0, 0),
        new float3(0, 0, -1),
        length: 5.0f,
        exitRadius: 0.26f
    );

    float UndampedAmplitude(in PlumeShape shape, float confinement)
    {
        var tangent = MathF.Tan(shape.ExpansionAngle);
        var lipMixing = 0.08f + (0.10f * MathF.Min(MathF.Abs(tangent), 1.0f));
        var amplitude = (tangent - lipMixing) * shape.CellLength / (2.0f * MathF.PI * plume.ExitRadius);
        return Math.Clamp(amplitude, -0.45f, 0.45f) * confinement;
    }

    plume.AtmosphericPressure = 1.0f;
    var seaShape = RocketPlume.ComputeShape(plume);
    var seaDisplay = WaterfallPlume.DisplayLength(plume, seaShape);
    var sea = PlumeOutline.Compute(plume, seaShape, seaDisplay * 1.35f);
    var seaUndamped = UndampedAmplitude(seaShape, sea.Confinement);

    if (!(sea.Amplitude < 0.0f))
        return $"sea level is over-expanded but A = {sea.Amplitude:F4}, expected negative";

    if (MathF.Abs(sea.Amplitude) < 0.20f || MathF.Abs(sea.Amplitude) > 0.26f)
        return $"sea-level |A| = {MathF.Abs(sea.Amplitude):F4}, expected the damped 0.20..0.26";

    // Damping is 55% at 1 atm (1 - 0.45 * smoothstep(0.55,1,p)).
    if (MathF.Abs(sea.Amplitude - (seaUndamped * 0.55f)) > 1.0e-4f)
        return $"sea-level A = {sea.Amplitude:F4}, expected 55% of undamped {seaUndamped:F4}";

    // 0.3 atm is below the damping window and must match the undamped formula.
    plume.AtmosphericPressure = 0.3f;
    var midShape = RocketPlume.ComputeShape(plume);
    var midDisplay = WaterfallPlume.DisplayLength(plume, midShape);
    var mid = PlumeOutline.Compute(plume, midShape, midDisplay * 1.35f);
    var midUndamped = UndampedAmplitude(midShape, mid.Confinement);
    if (MathF.Abs(mid.Amplitude - midUndamped) > 0.06f)
        return $"0.3 atm A = {mid.Amplitude:F4}, expected the undamped {midUndamped:F4} within 0.06";

    // The low-pressure end is untouched: under-expanded A stays positive, vacuum has no wave.
    plume.AtmosphericPressure = 0.1f;
    var highShape = RocketPlume.ComputeShape(plume);
    var highDisplay = WaterfallPlume.DisplayLength(plume, highShape);
    var high = PlumeOutline.Compute(plume, highShape, highDisplay * 1.35f);
    if (!(high.Amplitude > 0.0f))
        return $"0.1 atm is under-expanded but A = {high.Amplitude:F4}, expected positive";

    plume.AtmosphericPressure = 0.0f;
    var vacuumShape = RocketPlume.ComputeShape(plume);
    var vacuum = PlumeOutline.Compute(plume, vacuumShape, 100.0f);
    if (MathF.Abs(vacuum.Amplitude) > 1.0e-6f)
        return $"vacuum A = {vacuum.Amplitude:F5}, expected 0";

    return null;
});

Check("packed Waterfall draws stay on the exhaust axis with valid tints", () =>
{
    var plume = PlumeInstance.Create(
        FuelType.Hydrolox,
        new float3(-1, 2, 3),
        float3.Normalize(new float3(0.3f, 0.8f, -0.5f))
    );
    plume.AtmosphericPressure = 0.3f;
    var shape = new PlumeShape { CellLength = 1.0f };
    var destination = new WaterfallPlumeConstants[WaterfallPlume.MaxDrawsPerPlume];
    var camera = new float3(7, -8, 9);

    var count = WaterfallPlume.BuildDraws(plume, shape, 1.25f, 0.05f, camera, destination);
    if (count is < 1 or > WaterfallPlume.MaxDrawsPerPlume)
        return $"the builder returned {count} draws, expected 1..{WaterfallPlume.MaxDrawsPerPlume}";

    var axis = float3.Normalize(plume.Direction);

    for (var i = 0; i < count; i++)
    {
        var constants = destination[i];

        if (!(constants.Head.W > 0.0f))
            return $"draw {i} has a non-positive cone length";

        if (!(constants.Dir.W > 0.0f))
            return $"draw {i} has a non-positive exit radius";

        if (MathF.Abs(constants.Cam.W - 1.25f) > 1e-6f)
            return $"draw {i} carries time {constants.Cam.W}, expected 1.25";

        if (MathF.Abs(constants.Cam.X - camera.X) > 1e-6f
            || MathF.Abs(constants.Cam.Y - camera.Y) > 1e-6f
            || MathF.Abs(constants.Cam.Z - camera.Z) > 1e-6f)
            return $"draw {i} does not carry the camera position";

        var directionLength = MathF.Sqrt(
            (constants.Dir.X * constants.Dir.X)
            + (constants.Dir.Y * constants.Dir.Y)
            + (constants.Dir.Z * constants.Dir.Z)
        );
        if (MathF.Abs(directionLength - 1.0f) > 1e-4f)
            return $"draw {i} has a non-unit exhaust axis ({directionLength:F5})";

        var relative = new float3(
            constants.Head.X - plume.Position.X,
            constants.Head.Y - plume.Position.Y,
            constants.Head.Z - plume.Position.Z
        );
        var along = (relative.X * axis.X) + (relative.Y * axis.Y) + (relative.Z * axis.Z);
        var perpendicular = relative - (axis * along);
        var offAxis = MathF.Sqrt(
            (perpendicular.X * perpendicular.X)
            + (perpendicular.Y * perpendicular.Y)
            + (perpendicular.Z * perpendicular.Z)
        );
        if (offAxis > 1e-4f)
            return $"draw {i} puts its apex {offAxis:F5} m off the exhaust axis";

        if (ConstantTintProblem(constants.Tint0, $"draw {i} start") is { } startProblem)
            return startProblem;

        if (ConstantTintProblem(constants.Tint1, $"draw {i} end") is { } endProblem)
            return endProblem;
    }

    return null;
});

Check("the Waterfall unit cone matches its seam-shared topology formulas", () =>
{
    const int segments = 32;
    const int rings = 12;
    var mesh = WaterfallMesh.Create(segments, rings);

    if (mesh.Name != WaterfallMesh.MeshName)
        return $"the mesh is named '{mesh.Name}', expected '{WaterfallMesh.MeshName}'";

    // The seam is shared rather than duplicated, so a ring stores `segments` vertices, not `segments + 1`.
    var expectedVertices = (rings + 1) * segments;
    if (mesh.Vertices.Length != expectedVertices)
        return $"the mesh has {mesh.Vertices.Length} vertices, expected {expectedVertices}";

    var expectedIndices = rings * segments * 6;
    if (mesh.Indices.Length != expectedIndices)
        return $"the mesh has {mesh.Indices.Length} indices, expected {expectedIndices}";

    if (InvalidIndices(mesh, mesh.Vertices.Length) is { } indexProblem)
        return indexProblem;

    if (mesh.Vertices[0].Position.Y != 0.0f || mesh.Vertices[^1].Position.Y != 1.0f)
        return "the cone does not span y = 0 at the exit plane to y = 1 at the tail";

    for (var i = 0; i < mesh.Vertices.Length; i++)
    {
        var vertex = mesh.Vertices[i];

        if (vertex.Uv.X < 0.0f || vertex.Uv.X > 1.0f || vertex.Uv.Y < 0.0f || vertex.Uv.Y > 1.0f)
            return $"vertex {i} has uv ({vertex.Uv.X:F4}, {vertex.Uv.Y:F4}) outside [0, 1]";

        if (MathF.Abs(vertex.Uv.Y - vertex.Position.Y) > 1e-5f)
            return $"vertex {i} uv.y {vertex.Uv.Y:F4} does not match its axial position {vertex.Position.Y:F4}";

        var normalLength = MathF.Sqrt(
            (vertex.Normal.X * vertex.Normal.X)
            + (vertex.Normal.Y * vertex.Normal.Y)
            + (vertex.Normal.Z * vertex.Normal.Z)
        );
        if (MathF.Abs(normalLength - 1.0f) > 1e-4f)
            return $"vertex {i} has a non-unit normal ({normalLength:F5})";

        if (MathF.Abs(vertex.Normal.Y) > 1e-5f)
            return $"vertex {i} has a Y component in its normal; the cone is a body of revolution";

        var radial = new float3(vertex.Position.X, 0.0f, vertex.Position.Z);
        var radius = MathF.Sqrt((radial.X * radial.X) + (radial.Z * radial.Z));
        if (MathF.Abs(radius - 1.0f) > 1e-4f)
            return $"vertex {i} sits at radius {radius:F5}, expected the unit cone";

        var outward = (vertex.Normal.X * radial.X) + (vertex.Normal.Z * radial.Z);
        if (outward < 0.99f)
            return $"vertex {i} normal points inwards (dot with the radial = {outward:F4})";
    }

    return null;
});

Check("the Waterfall unit cone winds with its outward normals", () =>
{
    // Reuses the project-wide winding check: the triangle's edge cross must agree with the vertex normals. For the
    // open cone the cross-section makes the face normals point radially outward, so a flipped generator shows here.
    return WindingProblem(WaterfallMesh.Create(32, 12));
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
    if (size != 192 || size > 212)
        return $"plasma mesh push block is {size} bytes, expected 192 (<= 212 layout range)";

    var airstreamType = typeof(VulkanRenderer).GetNestedType("AirstreamConstants", System.Reflection.BindingFlags.NonPublic);
    if (airstreamType is null || System.Runtime.InteropServices.Marshal.SizeOf(System.Activator.CreateInstance(airstreamType)!) != 64)
        return "VulkanRenderer.AirstreamConstants must be a 64-byte model-only push block";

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

    if (!vs.Contains("binding = 17") || !vs.Contains("AirstreamVisibility") || !vs.Contains("airstreamRange")
        || !airstreamVs.Contains("plasmaData[4]") || !airstreamVs.Contains("airstreamOriginExtent"))
        return "plasma vertex shader must sample the airstream depth map at the base vertex";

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

GltfImporterChecks.Run(Check);

Console.WriteLine(failures == 0 ? "SMOKE PASS" : $"SMOKE FAIL ({failures})");
return failures == 0 ? 0 : 1;

/// <summary>
///     Evaluates every scalar curve of one Waterfall layer at the five densities the smoke suite samples, then the two
///     density-dependent tints. The shader reads all of them without a guard, so a NaN or a negative tint anywhere is
///     a black frame rather than a local glitch.
/// </summary>
static string? LayerCurveProblem(WaterfallLayer layer)
{
    ReadOnlySpan<float> densities = [0.0f, 0.25f, 0.5f, 0.75f, 1.0f];
    (string Name, WaterfallCurve Curve)[] curves =
    [
        ("expandOffset", layer.ExpandOffset),
        ("expandLinear", layer.ExpandLinear),
        ("expandSquare", layer.ExpandSquare),
        ("expandBounded", layer.ExpandBounded),
        ("falloff", layer.Falloff),
        ("falloffStart", layer.FalloffStart),
        ("tintFalloff", layer.TintFalloff),
        ("brightness", layer.Brightness),
        ("fresnel", layer.Fresnel),
        ("fresnelInvert", layer.FresnelInvert),
        ("noise", layer.Noise),
        ("noiseFresnel", layer.NoiseFresnel),
        ("fadeIn", layer.FadeIn),
        ("fadeOut", layer.FadeOut),
        ("symmetry", layer.Symmetry),
        ("symmetryStrength", layer.SymmetryStrength),
        ("radiusScale", layer.RadiusScale),
        ("lengthScale", layer.LengthScale),
        ("speedU", layer.SpeedU),
        ("speedV", layer.SpeedV),
        ("tileU", layer.TileU),
        ("tileV", layer.TileV),
        ("clipBrightness", layer.ClipBrightness),
    ];

    foreach (var (name, curve) in curves)
    {
        foreach (var density in densities)
        {
            if (!float.IsFinite(curve.Evaluate(density)))
                return $"{layer.Name}.{name} is not finite at d = {density:F2}";
        }
    }

    foreach (var density in densities)
    {
        if (TintProblem(layer.StartTint.Evaluate(density), $"{layer.Name}.startTint at d = {density:F2}") is { } startProblem)
            return startProblem;

        if (TintProblem(layer.EndTint.Evaluate(density), $"{layer.Name}.endTint at d = {density:F2}") is { } endProblem)
            return endProblem;
    }

    return null;
}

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

/// <summary>
///     Same check for a packed tint vec4. The w channel is the radiance clamp on Tint0 and a non-negative cell count
///     or noise seed on Tint1, so it only has to be finite and non-negative.
/// </summary>
static string? ConstantTintProblem(float4 tint, string label) =>
    TintProblem(new float3(tint.X, tint.Y, tint.Z), label) is { } problem
        ? problem
        : tint.W < 0.0f || !float.IsFinite(tint.W)
            ? $"{label} w channel ({tint.W:F3}) is negative or not finite"
            : null;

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
