using Brutal.Numerics;
using ProjectTurtle.Render;

namespace ProjectTurtle.App;

/// <summary>
///     Dedicated plume test bench. Four engines in a row fire away from the camera with different propellants
///     and ambient pressures (sea level on the left, vacuum on the right), plus one engine firing straight down
///     into the floor for the terrain interaction. Nothing else is in the scene, so the plume is the subject:
///     blackbody colour, pressure-dependent expansion, Mach diamonds, turbulence and heat haze.
/// </summary>
internal static class PlumeTestScene
{
    /// <summary>Ambient pressure per engine, left to right: sea level to vacuum.</summary>
    private static readonly float[] Pressures = [1.0f, 0.1f, 0.01f, 0.0f];

    private static readonly FuelType[] Fuels =
    [
        FuelType.Kerosene,
        FuelType.Solid,
        FuelType.Methalox,
        FuelType.Hydrolox,
    ];

    public static Scene Create(int? focus = null)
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

        for (var i = 0; i < Pressures.Length; i++)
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
            // Three-quarter view from above: the row spreads across the screen and the plumes run away from it.
            Camera = Camera.LookAt(new float3(7.0f, 7.0f, 5.0f), new float3(-9.5f, 3.8f, -3.5f), 1.0f),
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

        for (var i = 0; i < Pressures.Length; i++)
        {
            var plume = PlumeInstance.Create(
                Fuels[i],
                new float3(benchStart + (i * spacing), rowHeight, -1.85f),
                new float3(0, 0, -1),
                5.0f,
                0.26f
            );
            plume.AtmosphericPressure = Pressures[i];
            // The physical radiance already falls off with ambient density; this only keeps the whole bench
            // inside a comparable display range.
            plume.EmissionScale = 0.9f;

            plume.Distortion = 0.8f;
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
        impingement.AtmosphericPressure = 0.9f;

        impingement.Distortion = 0.9f;
        impingement.EmissionScale = 0.9f;
        scene.Plumes[Pressures.Length] = impingement;

        scene.PlumeCount = Pressures.Length + 1;

        // --plume-focus N: frame one engine from a three-quarter side view so a single flame can be judged
        // without the others overlapping it.
        if (focus is { } focusIndex && focusIndex >= 0 && focusIndex < scene.PlumeCount)
        {
            var plume = scene.Plumes[focusIndex];
            var axis = float3.Normalize(plume.Direction);
            var physicalLength = RocketPlume.ComputeShape(plume).PlumeLength;

            // Perpendicular side view, framed from the physical jet length so the whole flame fits the frame.
            var target = plume.Position + (axis * (physicalLength * 0.45f));

            // A plume that points straight up or down is parallel to the fallback up vector, which makes the
            // cross product below degenerate (and Normalize of a zero vector divides by zero). Pick a
            // horizontal reference instead: the framing stays a side view for every axis.
            var reference = MathF.Abs(axis.Y) > 0.9f ? new float3(0, 0, 1) : new float3(0, 1, 0);
            var side = float3.Normalize(float3.Cross(reference, axis));
            var distance = MathF.Max(physicalLength, 0.5f) * 1.35f;

            scene.Camera = Camera.LookAt(
                target + (side * distance) + new float3(0, distance * 0.30f, 0),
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


