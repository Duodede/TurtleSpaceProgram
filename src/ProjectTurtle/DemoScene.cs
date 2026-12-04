using Brutal.Numerics;
using ProjectTurtle.Render;

namespace ProjectTurtle.App;

/// <summary>
///     Temporary content used to exercise the renderer until the game has real scenes: a ground plane, a few
///     primitives with different materials, and an orbiting camera. Delete once assets and scene loading exist.
/// </summary>
internal static class DemoScene
{
    public static Scene Create(string[] texturePaths)
    {
        var meshes = new[]
        {
            MeshPrimitives.Cube(1.0f),
            MeshPrimitives.Sphere(0.5f, 48, 24),
            MeshPrimitives.Plane(14.0f, 1),
        };

        var objects = new[]
        {
            // Ground.
            new SceneObject
            {
                MeshIndex = 2,
                Model = float4x4.CreateTranslation(0, -0.5f, 0),
                Material = Material.Dielectric(new float3(1.0f, 1.0f, 1.0f), 0.85f, texturePaths.Length > 0 ? 0 : -1),
            },
            // Rough dielectric box.
            new SceneObject
            {
                MeshIndex = 0,
                Model = float4x4.CreateTranslation(-2.0f, 0.0f, 0) * float4x4.CreateScale(1.2f),
                Material = Material.Dielectric(new float3(0.9f, 0.55f, 0.45f), 0.6f, texturePaths.Length > 0 ? 0 : -1),
            },
            // Polished metal sphere.
            new SceneObject
            {
                MeshIndex = 1,
                Model = float4x4.CreateTranslation(0.0f, 0.0f, 0),
                Material = Material.Metal(new float3(0.95f, 0.85f, 0.55f), 0.16f),
            },
            // Tall box, casts a long shadow across the plane.
            new SceneObject
            {
                MeshIndex = 0,
                Model = float4x4.CreateTranslation(2.2f, 0.6f, -0.4f) * float4x4.CreateScale(0.7f, 2.2f, 0.7f),
                Material = Material.Dielectric(new float3(0.35f, 0.55f, 0.85f), 0.45f),
            },
            // Glowing marker, shows the emissive path.
            new SceneObject
            {
                MeshIndex = 1,
                Model = float4x4.CreateTranslation(0.0f, 0.45f, -2.6f) * float4x4.CreateScale(0.35f),
                Material = Material.Glow(new float3(1.0f, 0.45f, 0.15f), 2.5f),
            },
        };

        var scene = new Scene
        {
            Meshes = meshes,
            Objects = objects,
            Camera = Camera.LookAt(new float3(0, 3.2f, 7.0f), new float3(0, 0.2f, 0)),
            LightDirection = float3.Normalize(new float3(-0.35f, -0.75f, -0.55f)),
            LightColor = new float3(1.0f, 0.95f, 0.88f),
            LightIntensity = 4.5f,
            ShadowRadius = 9.0f,
        };

        Update(scene, 0);
        return scene;
    }

    /// <summary>Slowly orbits the camera so the lighting and the shadow stay readable.</summary>
    public static void Update(Scene scene, float timeSeconds)
    {
        var angle = timeSeconds * 0.25f;
        var position = new float3(MathF.Sin(angle) * 7.0f, 3.2f, MathF.Cos(angle) * 7.0f);

        var camera = scene.Camera;
        camera.Position = position;
        camera.Target = new float3(0, 0.2f, 0);
        scene.Camera = camera;
    }
}