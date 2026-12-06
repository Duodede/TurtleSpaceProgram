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
    private readonly ParticleSystem _dust;
    private readonly ParticleEmitter _emitter;
    private readonly ParticleEmitter _dustEmitter;

    private DemoScene(
        Scene scene,
        ParticleSystem particles,
        ParticleSystem dust,
        in ParticleEmitter emitter,
        in ParticleEmitter dustEmitter,
        TextureSource[] extraTextures
    )
    {
        _scene = scene;
        _particles = particles;
        _dust = dust;
        _emitter = emitter;
        _dustEmitter = dustEmitter;
        ExtraTextures = extraTextures;
    }

    public Scene Scene => _scene;

    /// <summary>Procedurally generated textures the demo adds on top of the imported ones.</summary>
    public TextureSource[] ExtraTextures { get; }

    /// <summary>Live embers, stepped on the fixed simulation clock and extracted by the frame loop.</summary>
    public ParticleSystem Particles => _particles;

    /// <summary>Slow ground dust: it clips into the floor, which is where the soft-particle fade shows.</summary>
    public ParticleSystem Dust => _dust;

    public static DemoScene Create(GltfContent content)
    {
        // Mesh order below is: glTF meshes, then the sphere, then the large ground plane, then the cutout panel.
        var sphereIndex = content.Meshes.Length;
        var groundIndex = content.Meshes.Length + 1;
        var cutoutIndex = content.Meshes.Length + 2;
        var meshes = new List<MeshData>(content.Meshes)
        {
            MeshPrimitives.Sphere(0.5f, 48, 24),
            MeshPrimitives.Plane(14.0f, 1),
            MeshPrimitives.Plane(2.4f, 1),
        };

        // A procedural cut-out texture, so the masked pass and the masked shadow caster have something real
        // to discard: a grid of opaque discs on a transparent sheet.
        var cutoutTexture = CreateCutoutTexture();
        var cutoutTextureIndex = content.Textures.Length;

        var objects = new List<SceneObject>(content.Objects);
        objects.AddRange(new[]
        {
            // Polished metal sphere: the clearest read on the image based lighting. The reflection probe makes
            // it mirror the cubes and floor standing next to it instead of only the procedural sky.
            new SceneObject
            {
                MeshIndex = sphereIndex,
                Model = float4x4.CreateTranslation(0.0f, 0.0f, 1.1f),
                Material = ProbeMetal(new float3(0.95f, 0.93f, 0.88f), 0.18f),
            },
            // Emissive marker, so the emissive path stays exercised. The embers rise out of it.
            new SceneObject
            {
                MeshIndex = sphereIndex,
                Model = float4x4.CreateTranslation(2.0f, 0.22f, -0.7f) * float4x4.CreateScale(0.35f),
                Material = Material.Glow(new float3(1.0f, 0.45f, 0.15f), 2.5f),
            },
            // Ground.
            new SceneObject
            {
                MeshIndex = groundIndex,
                Model = float4x4.CreateTranslation(0, -0.5f, 0),
                Material = GroundMaterial(content.Textures.Length),
            },
            // Glass cube around the metal sphere: blend mode, sorted after the opaque pass, so the sphere and
            // the floor behind it show through with a blue tint.
            new SceneObject
            {
                MeshIndex = 0,
                Model = float4x4.CreateTranslation(0.0f, 0.1f, 1.1f) * float4x4.CreateScale(0.75f),
                Material = Material.Glass(new float3(0.55f, 0.82f, 1.0f), 0.4f, 0.05f),
            },
            // Alpha-masked panel: the disc pattern is cut out in the colour pass and (thanks to the masked
            // shadow pipeline) in the sun's shadow map too.
            new SceneObject
            {
                MeshIndex = cutoutIndex,
                // Stand the panel up and turn it towards the scene: a mirror that faces the camera squarely
                // reflects the camera, which is exactly what screen-space reflections cannot see.
                Model = float4x4.CreateRotationX(MathF.PI * 0.5f)
                    * float4x4.CreateRotationY(0.95f)
                    * float4x4.CreateTranslation(-2.5f, 0.7f, 0.2f),
                Material = MaskedPanel(cutoutTextureIndex),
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
            // The ground mirrors the scene across its own plane (it sits at y = -0.5).
            PlanarReflectionEnabled = true,
            PlanarReflectionHeight = -0.5f,
            PlanarReflectionStrength = 0.85f,
            // The probe sits inside the metal sphere (back faces cull, so the sphere does not capture itself);
            // from there the sphere sees the floor and cubes around it.
            ReflectionProbeEnabled = true,
            ReflectionProbePosition = new float3(0, 0, 1.1f),
            ReflectionProbeRange = 40.0f,
            ReflectionProbeStrength = 0.9f,
            // The masked metal panel opts into screen-space reflections.
            ScreenSpaceReflectionEnabled = true,
            ScreenSpaceReflectionStrength = 0.75f,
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

        // Ground dust: wide, slow, dim billboards that sink into the floor so the soft fade is visible.
        var dustEmitter = new ParticleEmitter
        {
            Position = new double3(-1.9, 0.55, -0.5),
            Direction = new double3(0.2, 0.15, 0.1),
            Spread = 0.8,
            SpeedMin = 0.08,
            SpeedMax = 0.4,
            LifetimeMin = 2.2,
            LifetimeMax = 3.6,
            SizeMin = 0.18f,
            SizeMax = 0.42f,
            Color = new float3(0.5f, 0.43f, 0.33f),
            Rate = 24.0,
        };

        var dust = new ParticleSystem(256, 0x51D5u)
        {
            Gravity = new double3(0, 0.015, 0),
            Drag = 0.4,
        };

        var demo = new DemoScene(scene, particles, dust, emitter, dustEmitter, [cutoutTexture]);
        demo.Update(0);
        return demo;
    }

    private static Material MaskedPanel(int textureIndex)
    {
        var material = Material.Metal(new float3(0.9f, 0.92f, 0.96f), 0.22f, textureIndex);
        material.AlphaMode = AlphaMode.Mask;
        material.AlphaCutoff = 0.5f;
        // The discs are smooth metal: screen-space reflections are what makes them mirror the scene.
        material.ScreenSpaceReflection = true;
        return material;
    }

    /// <summary>64x64 alpha cut-out: a grid of opaque discs on a transparent sheet.</summary>
    private static TextureSource CreateCutoutTexture()
    {
        const int size = 64;
        const int cell = 16;
        const int radiusSquared = 36;

        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var dx = (x % cell) - (cell / 2);
            var dy = (y % cell) - (cell / 2);
            var inside = ((dx * dx) + (dy * dy)) <= radiusSquared;

            var offset = ((y * size) + x) * 4;
            pixels[offset + 0] = 210;
            pixels[offset + 1] = 214;
            pixels[offset + 2] = 222;
            pixels[offset + 3] = inside ? (byte)255 : (byte)0;
        }

        return new TextureSource("cutout", size, size, pixels, TextureSampler.Clamped);
    }

    private static Material ProbeMetal(float3 color, float roughness)
    {
        var material = Material.Metal(color, roughness);
        material.ReflectionProbe = true;
        return material;
    }

    private static Material GroundMaterial(int textureCount)
    {
        var material = Material.Dielectric(
            new float3(0.9f, 0.9f, 0.9f),
            0.22f,
            textureCount > 0 ? 0 : -1
        );

        // The floor is the mirror surface: it samples the half-resolution reflection pass for its specular.
        material.PlanarReflection = true;
        return material;
    }

    /// <summary>Emits and advances the embers by one fixed simulation step.</summary>
    public void StepParticles(double dt)
    {
        _particles.Emit(_emitter, dt);
        _particles.Step(dt);

        _dust.Emit(_dustEmitter, dt);
        _dust.Step(dt);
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


