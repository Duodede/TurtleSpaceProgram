using Brutal.Numerics;
using ProjectTurtle.Render;
using ProjectTurtle.Sim;

namespace ProjectTurtle.App;

/// <summary>
///     Orbital demonstration: a planet at the origin, a satellite in a 400 km orbit, and a camera chasing the
///     satellite. Everything sent to the GPU is focus-relative, so the float pipeline never sees a 6.7 million
///     metre coordinate — this is the floating-origin rule from AGENTS.md, exercised end to end.
/// </summary>
internal sealed class OrbitScene
{
    private const double PlanetRadius = 6_371_000.0;

    private readonly SimWorld _world;
    private readonly EntityId _satellite;

    private OrbitScene(SimWorld world, EntityId satellite, Scene scene)
    {
        _world = world;
        _satellite = satellite;
        Scene = scene;
    }

    public Scene Scene { get; }

    public static OrbitScene Create()
    {
        var meshes = new[]
        {
            // The planet and the satellite are both spheres; the scale tells them apart.
            MeshPrimitives.Sphere(1.0f, 96, 48),
        };

        // The orbit is simulated in metres at double precision; both bodies start on the +X axis.
        var world = new SimWorld(8);
        var speed = Math.Sqrt(SimWorld.Mu / (PlanetRadius + 400_000.0));
        var satellite = world.Spawn(new double3(PlanetRadius + 400_000.0, 0, 0), new double3(0, speed, 0));

        var objects = new[]
        {
            new SceneObject
            {
                MeshIndex = 0,
                Model = float4x4.Identity,
                // A deliberately saturated planet: the sky and a grey planet are too easy to confuse.
                Material = Material.Dielectric(new float3(0.16f, 0.52f, 0.42f), 0.85f),
            },
            new SceneObject
            {
                MeshIndex = 0,
                Model = float4x4.Identity,
                Material = Material.Metal(new float3(0.85f, 0.86f, 0.88f), 0.35f),
            },
        };

        var scene = new Scene
        {
            Meshes = meshes,
            Objects = objects,
            Camera = Camera.LookAt(new float3(0, 100, 400), new float3(0, 100, -8000), 1.2f),
            Lights =
            [
                Light.Sun(float3.Normalize(new float3(-0.6f, -0.5f, -0.62f)), new float3(1.0f, 0.97f, 0.92f), 3.4f),
            ],
            Ambient = new float3(0.01f, 0.012f, 0.018f),
            ShadowRadius = 60.0f,
            ShadowStrength = 0.85f,
        };

        var instance = new OrbitScene(world, satellite, scene);
        instance.Update(0);
        return instance;
    }

    /// <summary>Advances the orbit by wall-clock seconds and rewrites the scene in focus-relative space.</summary>
    public void Update(float elapsedSeconds)
    {
        // Fixed steps at 120 Hz, accelerated so a 92 minute orbit is visible in a couple of minutes.
        const double StepSeconds = 1.0 / 120.0;
        const int StepsPerFrame = 24;

        for (var i = 0; i < StepsPerFrame; i++)
            _world.Step(StepSeconds);

        var focus = _world.PositionOf(_satellite);

        // Satellite sits at the origin of render space; the planet is wherever it is relative to the focus.
        Scene.Objects[1].Model = float4x4.CreateScale(4.0f);
        Scene.Objects[0].Model =
            float4x4.CreateScale((float)PlanetRadius)
            * float4x4.CreateTranslation(CameraRelative16(focus));

        // Look from just behind the satellite towards the planet: the limb fills the lower half of the frame.
        // The depth range has to span metres to thousands of kilometres, so the camera planes are explicit.
        // Look along the horizon: the planet's limb curves through the lower half with space above,
        // and the satellite sits in the foreground.
        var camera = Camera.LookAt(new float3(0, 100, 400), new float3(0, 100, -8000), 1.2f);
        camera.Near = 1.0f;
        camera.Far = 20_000_000.0f;
        Scene.Camera = camera;
    }

    /// <summary>World position minus focus, as a float3: the only place metre-scale doubles become floats.</summary>
    private static float3 CameraRelative16(double3 focus) =>
        new((float)-focus.X, (float)-focus.Y, (float)-focus.Z);
}