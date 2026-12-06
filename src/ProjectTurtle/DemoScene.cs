using Brutal.Numerics;
using ProjectTurtle.Render;
using ProjectTurtle.Sim;

namespace ProjectTurtle.App;

/// <summary>
///     Temporary content used to exercise the renderer until the game has real scenes: a ground plane, a few
///     primitives with different materials, an ember emitter and an orbiting camera. Delete once assets and
///     scene loading exist.
/// </summary>
internal sealed class DemoScene
{
    private readonly Scene _scene;
    private readonly ParticleSystem _particles;
    private readonly ParticleEmitter _emitter;

    private DemoScene(Scene scene, ParticleSystem particles, in ParticleEmitter emitter)
    {
        _scene = scene;
        _particles = particles;
        _emitter = emitter;
    }

    public Scene Scene => _scene;

    /// <summary>Live embers, stepped on the fixed simulation clock and extracted by the frame loop.</summary>
    public ParticleSystem Particles => _particles;

    public static DemoScene Create(GltfContent content)
    {
        // Mesh order below is: glTF meshes, then the sphere, then the plane.
        var sphereIndex = content.Meshes.Length;
        var groundIndex = content.Meshes.Length + 1;
        var meshes = new List<MeshData>(content.Meshes)
        {
            MeshPrimitives.Sphere(0.5f, 48, 24),
            MeshPrimitives.Plane(14.0f, 1),
        };

        var objects = new List<SceneObject>(content.Objects);
        objects.AddRange(new[]
        {
            // Polished metal sphere: the clearest read on the image based lighting.
            new SceneObject
            {
                MeshIndex = sphereIndex,
                Model = float4x4.CreateTranslation(0.0f, 0.0f, 1.1f),
                Material = Material.Metal(new float3(0.95f, 0.93f, 0.88f), 0.18f),
            },
            // Emissive marker, so the emissive path stays exercised. The embers rise out of it.
            new SceneObject
            {
                MeshIndex = sphereIndex,
                Model = float4x4.CreateTranslation(2.0f, 0.05f, -0.7f) * float4x4.CreateScale(0.35f),
                Material = Material.Glow(new float3(1.0f, 0.45f, 0.15f), 2.5f),
            },
            // Ground.
            new SceneObject
            {
                MeshIndex = groundIndex,
                Model = float4x4.CreateTranslation(0, -0.5f, 0),
                Material = GroundMaterial(content.Textures.Length),
            },
        });

        var scene = new Scene
        {
            Meshes = meshes.ToArray(),
            Objects = objects.ToArray(),
            Camera = Camera.LookAt(new float3(0, 3.2f, 7.0f), new float3(0, 0.2f, 0)),
            Lights =
            [
                // The sun: the only shadow caster.
                Light.Sun(new float3(-0.35f, -0.75f, -0.55f), new float3(1.0f, 0.95f, 0.88f), 3.2f),

                // Three point lights so the multi-light path is visible: warm, cyan, magenta.
                Light.Point(new float3(-1.9f, 1.6f, 1.4f), new float3(1.0f, 0.45f, 0.15f), 14.0f, 7.0f),
                Light.Point(new float3(2.2f, 1.2f, 1.0f), new float3(0.15f, 0.6f, 1.0f), 12.0f, 6.5f),
                Light.Point(new float3(0.2f, 1.2f, -2.2f), new float3(0.9f, 0.25f, 0.9f), 10.0f, 6.0f),
            ],
            ShadowRadius = 9.0f,
            Exposure = 0.62f,
            // The first point light casts the six-face shadow; the demo turns it on so the feature shows.
            PointShadowEnabled = true,
        };

        // Embers: a slow fountain out of the emissive marker. Gravity plus drag gives them an arc, and the
        // HDR colours (above 1) are what the tone mapper turns into a hot core.
        var emitter = new ParticleEmitter
        {
            Position = new double3(2.0, 0.3, -0.7),
            Direction = new double3(0.05, 1, 0.05),
            Spread = 0.38,
            SpeedMin = 0.5,
            SpeedMax = 1.5,
            LifetimeMin = 0.9,
            LifetimeMax = 1.6,
            SizeMin = 0.05f,
            SizeMax = 0.13f,
            Color = new float3(3.2f, 1.05f, 0.22f),
            Rate = 260.0,
        };

        var particles = new ParticleSystem(1024, 0x7A17u)
        {
            Gravity = new double3(0, -0.55, 0),
            Drag = 1.6,
        };

        var demo = new DemoScene(scene, particles, emitter);
        demo.Update(0);
        return demo;
    }

    private static Material GroundMaterial(int textureCount)
    {
        var material = Material.Dielectric(
            new float3(0.9f, 0.9f, 0.9f),
            0.85f,
            textureCount > 0 ? 0 : -1
        );

        return material;
    }

    /// <summary>Emits and advances the embers by one fixed simulation step.</summary>
    public void StepParticles(double dt)
    {
        _particles.Emit(_emitter, dt);
        _particles.Step(dt);
    }

    /// <summary>Slowly orbits the camera so the lighting and the shadow stay readable.</summary>
    public void Update(float timeSeconds)
    {
        var angle = timeSeconds * 0.25f;
        var position = new float3(MathF.Sin(angle) * 7.0f, 3.2f, MathF.Cos(angle) * 7.0f);

        var camera = _scene.Camera;
        camera.Position = position;
        camera.Target = new float3(0, 0.2f, 0);
        _scene.Camera = camera;
    }
}
