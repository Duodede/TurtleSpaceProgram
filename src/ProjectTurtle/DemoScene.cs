using Brutal.Numerics;
using ProjectTurtle.Render;

namespace ProjectTurtle.App;

/// <summary>
///     Temporary content used to exercise the renderer until the game has real scenes: a ground plane, a few
///     primitives with different materials, and an orbiting camera. Delete once assets and scene loading exist.
/// </summary>
internal static class DemoScene
{
    public static Scene Create(GltfContent content)
    {
        var groundIndex = content.Meshes.Length;
        var meshes = new List<MeshData>(content.Meshes) { MeshPrimitives.Plane(14.0f, 1) };

        var objects = new List<SceneObject>(content.Objects);
        objects.AddRange(new[]
        {
            // Ground.
            new SceneObject
            {
                MeshIndex = groundIndex,
                Model = float4x4.CreateTranslation(0, -0.5f, 0),
                Material = Material.Dielectric(new float3(0.9f, 0.9f, 0.9f), 0.85f, content.Textures.Length > 0 ? 0 : -1),
            },
        });

        var scene = new Scene
        {
            Meshes = meshes.ToArray(),
            Objects = objects.ToArray(),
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