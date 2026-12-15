using Brutal.Numerics;
using ProjectTurtle.Render;
using ProjectTurtle.Sim;

namespace ProjectTurtle.App;

/// <summary>
///     Dedicated plume test bench: a place to stand in. Four engines in a row fire away from the camera with
///     different propellants, plus one engine firing straight down into the floor for the terrain interaction.
///     Nothing else is in the scene, so the plume is the subject: blackbody colour, pressure-dependent expansion,
///     Mach diamonds, turbulence and heat haze.
///     <para>
///         All five engines share one ambient pressure, because a bench is a room and a room has one atmosphere.
///         <see cref="PlumeBench" /> is what moves that pressure: sweeping it is the whole point of the bench, since
///         the ratio of nozzle exit pressure to ambient pressure is what decides whether a plume pinches into a
///         shock train at sea level or balloons into a vacuum shell.
///     </para>
/// </summary>
internal static class PlumeTestScene
{
    /// <summary>Number of engines on the bench: four in the row plus the down-firing one.</summary>
    public const int EngineCount = 5;

    /// <summary>
    ///     Delay between one engine's start and the next, seconds. Short enough that all five are lit by half a
    ///     second, long enough that a single run reads as a sequence rather than a simultaneous pop.
    /// </summary>
    private const float StaggerSeconds = 0.06f;

    private static readonly FuelType[] Fuels =
    [
        FuelType.Kerosene,
        FuelType.Solid,
        FuelType.Methalox,
        FuelType.Hydrolox,
    ];

    /// <summary>
    ///     Builds the bench. <paramref name="ambientPressure" /> is in atmospheres (1 = sea level) and is what the
    ///     arrow keys sweep at run time; every engine reads it from its own <c>PlumeInstance</c> field.
    /// </summary>
    public static Scene Create(float ambientPressure, int? focus = null)
    {
        const int groundMesh = 0;
        const int bodyMesh = 1;

        var meshes = new[]
        {
            MeshPrimitives.Plane(80.0f, 1),
            MeshPrimitives.Cube(1.0f),
        };

        var objects = new List<SceneObject>
        {
            new()
            {
                MeshIndex = groundMesh,
                Model = float4x4.CreateTranslation(0, 0, 0),
                Material = BenchGround(),
            },
        };

        // Engine row: bodies along X, nozzles at -Z, so all four plumes run parallel away from the camera.
        // The row is high enough that even the vacuum plume (which balloons to several metres) clears the
        // floor; the dedicated pylon below is the one that deliberately fires into it.
        var benchStart = -13.2f;
        const float spacing = 2.4f;
        const float rowHeight = 4.2f;

        for (var i = 0; i < Fuels.Length; i++)
        {
            var x = benchStart + (i * spacing);

            objects.Add(
                new SceneObject
                {
                    MeshIndex = bodyMesh,
                    Model = float4x4.CreateScale(1.1f, 1.0f, 2.0f) * float4x4.CreateTranslation(x, rowHeight, 0),
                    Material = BenchMetal(),
                }
            );

            objects.Add(
                new SceneObject
                {
                    MeshIndex = bodyMesh,
                    Model = float4x4.CreateScale(0.85f, 0.85f, 0.7f) * float4x4.CreateTranslation(x, rowHeight, -1.45f),
                    Material = BenchMetal(),
                }
            );
        }

        // Fifth engine on a pylon, firing straight down into the floor.
        objects.Add(
            new SceneObject
            {
                MeshIndex = bodyMesh,
                Model = float4x4.CreateScale(0.7f, 2.4f, 0.7f) * float4x4.CreateTranslation(-2.6f, 3.0f, 3.4f),
                Material = BenchMetal(),
            }
        );
        objects.Add(
            new SceneObject
            {
                MeshIndex = bodyMesh,
                Model = float4x4.CreateScale(0.65f, 0.55f, 0.65f) * float4x4.CreateTranslation(-2.6f, 1.85f, 3.4f),
                Material = BenchMetal(),
            }
        );

        var scene = new Scene
        {
            Meshes = meshes,
            Objects = objects.ToArray(),
            // Three-quarter view from above and in front of the nozzle row: the flames run away across the frame
            // instead of pointing at the camera, and the camera sits about a third closer than the first framing so
            // the shock train is legible without a zoom.
            Camera = Camera.LookAt(new float3(4.5f, 7.0f, 3.0f), new float3(-9.5f, 3.8f, -4.5f), 1.0f),
            Lights =
            [
                Light.Sun(new float3(-0.35f, -0.72f, -0.6f), new float3(1.0f, 0.96f, 0.9f), 2.4f),
                Light.Point(new float3(-9.0f, 5.0f, 6.0f), new float3(0.45f, 0.55f, 1.0f), 30.0f, 12.0f),
                Light.Point(new float3(-2.0f, 3.5f, 4.0f), new float3(1.0f, 0.62f, 0.35f), 24.0f, 10.0f),
            ],
            ShadowRadius = 18.0f,
            Exposure = 0.8f,
            PointShadowEnabled = false,
            // The bench floor is a real plane at y = 0; tell the plume so the impingement case can compute a
            // distance and light up the wall jet.
            GroundPlaneEnabled = true,
            GroundPlaneHeight = 0.0f,
            // The chrome bench reflects the plumes through the probe: a free check that the new emissive
            // geometry coexists with the reflection paths.
            ReflectionProbeEnabled = true,
            ReflectionProbePosition = new float3(-9.6f, 2.4f, -3.0f),
            ReflectionProbeRange = 30.0f,
            ReflectionProbeStrength = 0.8f,
        };

        for (var i = 0; i < Fuels.Length; i++)
        {
            var plume = PlumeInstance.Create(
                Fuels[i],
                new float3(benchStart + (i * spacing), rowHeight, -1.85f),
                new float3(0, 0, -1),
                5.0f,
                0.26f
            );
            // One atmosphere for the whole bench. The bench controller sweeps this value per frame; the solver
            // reads it back out of the instance when it rebuilds the box, so the shape follows the arrow keys.
            plume.AtmosphericPressure = ambientPressure;
            // The physical radiance already falls off with ambient density; this only keeps the whole bench
            // inside a comparable display range.
            plume.EmissionScale = 0.9f;

            plume.Distortion = 0.8f;

            // Staggered start, so one run shows the whole sequence: valves, light-up, thrust build-up, steady state.
            // The times are in the program's clock, not in engine time.
            plume.IgnitionTime = i * StaggerSeconds;
            plume.Ignition = EngineIgnition.Evaluate(0.0);

            scene.Plumes[i] = plume;
        }

        // Ground impingement: a short, dense plume that has to stop at the floor.
        var impingement = PlumeInstance.Create(
            FuelType.Kerosene,
            new float3(-2.6f, 1.6f, 3.4f),
            new float3(0, -1, 0),
            2.2f,
            0.24f
        );
        impingement.AtmosphericPressure = ambientPressure;

        impingement.Distortion = 0.9f;
        impingement.EmissionScale = 0.9f;
        impingement.IgnitionTime = Fuels.Length * StaggerSeconds;
        impingement.Ignition = EngineIgnition.Evaluate(0.0);
        scene.Plumes[Fuels.Length] = impingement;

        scene.PlumeCount = Fuels.Length + 1;

        // --plume-focus N: frame one engine from close beside it so a single flame can be judged on its own. The
        // camera looks perpendicular to the axis (a jet seen end-on is a circle) and sits close enough that the
        // flame fills roughly 55% of the frame height.
        if (focus is { } focusIndex && focusIndex >= 0 && focusIndex < scene.PlumeCount)
        {
            var plume = scene.Plumes[focusIndex];
            var axis = float3.Normalize(plume.Direction);
            var exitRadius = MathF.Max(plume.ExitRadius, 0.02f);

            // Frame by the plume's own physical size now. The drawn layers use shape.PlumeLength (floored at the
            // authored length and lifted by the display gain), and the vacuum plume widens enormously because its
            // spreading rate g goes to 1. Fit both the visible length and the diameter: a 55-70% vertical fill for
            // the wide vacuum cone, and ~60% of the frame along the axis for the sea-level jet.
            var established = plume;
            established.Ignition = EngineIgnitionState.Running;
            var shape = RocketPlume.ComputeShape(established);
            var displayLength = MathF.Max(shape.PlumeLength, plume.Length) * 1.10f;
            var visibleLength = displayLength * 1.35f;
            var outline = PlumeOutline.Compute(established, shape, visibleLength);
            var envelopeRadius = exitRadius
                + (outline.Growth * visibleLength)
                + (MathF.Abs(outline.Amplitude) * exitRadius);
            // The visible shell is much narrower than the geometric envelope because the fragment fades towards the
            // silhouette, so frame a little over half of the envelope radius plus the visible length. This keeps the
            // wide vacuum cone at roughly 65% of the frame height instead of zooming so far out that it becomes a
            // speck, while the sea-level jet stays at ~60% along the axis.
            var framedExtent = MathF.Max(visibleLength * 0.60f, 0.55f * envelopeRadius);
            var target = plume.Position + (axis * (visibleLength * 0.42f));

            // A plume that points straight up or down is parallel to the fallback up vector, which makes the
            // cross product below degenerate (and Normalize of a zero vector divides by zero). Pick a
            // horizontal reference instead: the framing stays a side view for every axis.
            var reference = MathF.Abs(axis.Y) > 0.9f ? new float3(0, 0, 1) : new float3(0, 1, 0);
            var side = float3.Normalize(float3.Cross(reference, axis));
            var distance = MathF.Max(framedExtent / 0.710f, 16.0f * exitRadius);

            // A focused engine starts at zero so the whole transient can be captured by stepping one clock.
            plume.IgnitionTime = 0.0f;
            plume.Ignition = EngineIgnition.Evaluate(0.0);

            scene.Camera = Camera.LookAt(
                target + (side * distance) + new float3(0, distance * 0.20f, 0),
                target,
                1.0f
            );
            scene.Plumes[0] = plume;
            scene.PlumeCount = 1;
        }

        return scene;
    }

    private static Material BenchMetal()
    {
        var material = Material.Metal(new float3(0.55f, 0.57f, 0.62f), 0.32f);
        material.ReflectionProbe = true;
        return material;
    }

    private static Material BenchGround()
    {
        return Material.Metal(new float3(0.22f, 0.23f, 0.26f), 0.42f);
    }
}


