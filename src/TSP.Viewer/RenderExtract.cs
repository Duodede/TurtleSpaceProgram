using System;
using System.Collections.Generic;
using Brutal.Numerics;
using TSP.Render;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Rendering;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.World;
using CoreMesh = TSP.Core.Rendering.MeshData;
using CoreVertex = TSP.Core.Rendering.MeshVertex;
using RenderMesh = TSP.Render.MeshData;
using RenderVertex = TSP.Render.MeshVertex;

namespace TSP.Viewer;

/// <summary>
///     The single place where the simulation's world space becomes the renderer's scene.
///     <para>
///         World positions are absolute metres in <see cref="Double3" />; the renderer works in camera-relative
///         <see cref="float3" /> because a float cannot hold a planet radius and a 3 m tank at the same time.
///         Every conversion in the viewer goes through <see cref="CameraRelative.ToLocal" /> here, which is what
///         makes the floating-origin scheme auditable: if a double is narrowed to a float anywhere else, it is a
///         bug in this file's absence.
///     </para>
///     <para>
///         The class also owns the CPU-side map from game state to renderer handles: one mesh per celestial body,
///         one per ship part, and one per visible terrain patch (added when a patch key first appears, updated
///         when its LOD changes, removed when nothing has drawn it for a while).
///     </para>
/// </summary>
internal sealed class RenderExtract
{
    /// <summary>Hard cap on terrain patches per frame; matches the LOD selector's own leaf budget.</summary>
    public const int MaxTerrainPatches = 2048;

    /// <summary>Celestial bodies in the Tolar system, plus headroom for a moon added later.</summary>
    private const int MaxBodies = 8;

    /// <summary>Ship parts in the stack-assembled vessel.</summary>
    private const int MaxParts = 8;

    /// <summary>Draw objects per modelled part (one per material primitive in the glTF file).</summary>
    private const int MaxSubmeshesPerPart = 4;

    private const int MaxObjects = MaxBodies + (MaxParts * MaxSubmeshesPerPart) + MaxTerrainPatches;

    /// <summary>
    ///     Frames a patch handle survives without being drawn. The patch cache uses the same 120-frame stale
    ///     window, so the GPU side and the CPU side forget a patch at about the same time.
    /// </summary>
    private const int StalePatchFrames = 120;

    /// <summary>Body sphere resolution: 192×384 keeps every segment below a pixel at orbit distances.</summary>
    private const int BodyRings = 192;

    private const int BodySegments = 384;

    /// <summary>Radial inflation of a body sphere so neighbouring triangles overlap in depth and leave no seam.</summary>
    private const double BodyInflation = 1.002;

    // ── Look, tuned once ─────────────────────────────────────────────────────────────────────────────────────
    //
    // Viewer-side authoring values, not per-frame animation. The old renderer was a hand-rolled Lambert plus gamma
    // pipeline; this one shades linear HDR and tone maps with ACES, so the numbers that read the same are
    // different values, not the same ones.
    private const float SceneExposure = 0.35f;

    private const float SunIntensity = 3.0f;

    private const float SceneAmbient = 0.02f;

    private const float ShadowRadius = 12.0f;

    /// <summary>
    ///     Half-extent of the farthest sun-shadow cascade, in metres. Radii grow geometrically from
    ///     <see cref="ShadowRadius" /> to 1 km across the four cascades (~12 / 52 / 229 / 1000 m): the near one
    ///     keeps the ship's self-shadowing and contact shadow crisp at ~1.2 cm/texel, while the outer ones carry
    ///     terrain self-shadowing and the ship's long ground shadow out to 1 km.
    /// </summary>
    private const float ShadowRadiusFar = 1000.0f;

    /// <summary>
    ///     Shadows are on; every cascade is centred on the vessel's midpoint in <see cref="AddVessel" /> and
    ///     hands over to the next coarser cascade inside a blend band, so no single step changes the look.
    /// </summary>
    private const float ShadowStrength = 1.0f;

    private const float VesselPlumeLength = 8.0f;

    /// <summary>
    ///     Nozzle exit radius and area ratio of the modelled engine (tools/blender/build_parts.py,
    ///     tsp-engine-3m: exit 1.2 m over a 0.4 m throat -> 9.0). The plume solver derives exit Mach,
    ///     exit pressure and the shock-cell spacing from these, so shrinking the bell in Blender must be
    ///     mirrored here or the flame would belong to a different nozzle.
    /// </summary>
    private const float VesselPlumeExitRadius = 1.2f;

    private const float VesselNozzleAreaRatio = 9.0f;

    private static readonly float3 SunColor = new(1.0f, 0.97f, 0.92f);

    private readonly VulkanRenderer _renderer;

    /// <summary>
    ///     Render-frame rotation around +Y (radians). The flight view renders near a rotating planet in that planet's
    ///     body-fixed frame so a stationary camera/vessel/terrain pair has constant float matrices and does not
    ///     shimmer as the planet spins. Zero means plain world axes (map view).
    /// </summary>
    private double _frameRotation;

    // Fully qualified: the class exposes a Scene property, and the member name must not shadow the type name.
    private readonly TSP.Render.Scene _scene;

    private readonly SceneObject[] _objects = new SceneObject[MaxObjects];

    private readonly Light[] _lights = new Light[1];

    private readonly LineOverlay _lines = new();

    private readonly Material _bodyMaterial;

    private readonly Material _partMaterial;

    private readonly Material _terrainMaterial;

    /// <summary>Base material for the nozzle-interior glow; Emissive is overwritten with the throttle each frame.</summary>
    private readonly Material _engineGlowBaseMaterial;

    /// <summary>Texture table indices per body id, for bodies whose sphere uses an authored/cached texture set.</summary>
    private readonly IReadOnlyDictionary<string, BodyTextureIndices>? _bodyTextures;

    /// <summary>Per-body material created in <see cref="RegisterBodies" />; bodies without a texture set fall back.</summary>
    private readonly Dictionary<string, Material> _bodyMaterials = new(StringComparer.Ordinal);

    /// <summary>Per-body terrain material; textured bodies sample the planet texture set on the patch mesh too.</summary>
    private readonly Dictionary<string, Material> _terrainMaterials = new(StringComparer.Ordinal);

    /// <summary>Mesh handle and model scale per body id, resolved once at start-up.</summary>
    private readonly Dictionary<string, BodyMesh> _bodyMeshes = new(StringComparer.Ordinal);

    private readonly int[] _partMeshes = new int[MaxParts];

    /// <summary>glTF-backed sub-meshes per part, or null when the part falls back to the procedural cylinder.</summary>
    private readonly PartVisual?[] _partVisuals = new PartVisual?[MaxParts];

    /// <summary>
    ///     Coarse revolved proxy of the whole stack (stations × 28 segments, ~1k triangles) — the input of the
    ///     geometry-shader streak pass. Built from the hull samples so its radius follows the real stack.
    /// </summary>
    private int _plasmaProxyHandle = -1;
    private const int ProxyStations = 24;
    private const int ProxySegments = 32;

    /// <summary>Stack offset (metres along +Y) per part, used to place glTF sub-meshes in the vessel frame.</summary>
    private readonly float[] _partBaseOffsets = new float[MaxParts];

    /// <summary>Total stack length along +Y, doubles as the vessel's shadow-frustum half-extent centre.</summary>
    private float _vesselLength;

    private int _partMeshCount;

    /// <summary>Renderer handle of the emissive inner-nozzle cone drawn while the engine burns.</summary>
    private int _engineGlowHandle = -1;

    // Hull surface samples (stack-local points, collected once at start-up from the procedural stack meshes).
    // They are what the low-poly streak proxy's radius profile is measured from, so the proxy follows the hull.
    private const int MaxHullSamples = 4096;

    private float3[] _hullSamples = [];
    private float _hullRadius = 1f;

    /// <summary>Per-frame additive particle buffer: two nozzle-exit glow sprites plus the ablation embers.</summary>
    private readonly ParticleInstance[] _particles;

    /// <summary>CPU ember pool for ablation fragments (swept aft, radiatively cooled, blackbody coloured).</summary>
    private readonly ReentryParticlePool _reentryParticles;

    /// <summary>Embers spawned per kilogram of ablated heat-shield mass.</summary>
    private const float EmbersPerKgAblated = 16000f;

    /// <summary>Minimum ember shedding rate from the hottest part once it is visibly hot (per second).</summary>
    private const float MinHotSheddingRate = 480f;

    /// <summary>Maximum ember spawns processed in one frame; keeps a big ablation burst from stalling the frame.</summary>
    private const int MaxEmberSpawnsPerFrame = 96;

    private float _reentrySpawnCredit;
    private uint _reentryRandom = 0x51F15EEDu;

    /// <summary>Wall-clock time (plumeTime seconds) the current burn started, or negative when idle.</summary>
    private float _burnStartTime = -1.0f;

    private bool _wasBurning;

    /// <summary>
    ///     Terrain patch handles keyed by body and patch key. The body has to be in the key: the same
    ///     (face, depth, u, v) is a different mountain on a different planet.
    /// </summary>
    private readonly Dictionary<PatchId, PatchSlot> _patches = new();

    /// <summary>Keys retired this frame. Reused so eviction allocates nothing.</summary>
    private readonly List<PatchId> _retire = new();

    private readonly RenderVertex[] _patchVertices;

    private readonly uint[] _patchIndices;

    /// <summary>One mesh object reused for every terrain upload; the renderer copies the arrays on upload.</summary>
    private readonly RenderMesh _patchMesh;

    private int _objectCount;

    private int _frame;

    public RenderExtract(
        VulkanRenderer renderer,
        int patchResolution,
        IReadOnlyDictionary<string, BodyTextureIndices>? bodyTextures = null,
        bool lowQuality = false)
    {
        ArgumentNullException.ThrowIfNull(renderer);

        _renderer = renderer;
        _bodyTextures = bodyTextures;

        int emberCapacity = lowQuality ? ReentryParticlePool.LowCapacity : ReentryParticlePool.HighCapacity;
        _reentryParticles = new ReentryParticlePool(emberCapacity);
        _particles = new ParticleInstance[emberCapacity + 2];

        // Planet-scale geometry must be single-sided: the flight view's depth range spans
        // ship metres to a planet many thousands of km away, so a front-facing triangle and
        // the back of the same sphere/terrain can quantise to the same depth. With both sides
        // drawn, whichever triangle happens to come later wins those pixels, which reads as
        // whole-planet texture flicker (distant) and rim flicker (near). Culling the back
        // faces leaves exactly one layer per pixel. Core winding is CCW seen from outside.
        Material bodyMaterial = Material.Dielectric(new float3(1, 1, 1), 0.92f);
        bodyMaterial.DoubleSided = false;
        _bodyMaterial = bodyMaterial;

        Material partMaterial = Material.Dielectric(new float3(1, 1, 1), 0.55f);
        partMaterial.DoubleSided = true;
        _partMaterial = partMaterial;

        Material terrainMaterial = Material.Dielectric(new float3(1, 1, 1), 0.96f);
        terrainMaterial.DoubleSided = false;
        _terrainMaterial = terrainMaterial;

        // Every terrain patch shares one index table (the topology depends only on the resolution) and one vertex
        // scratch array; both are preallocated because a re-upload is a per-frame operation.
        int[] indices = TerrainPatchMesh.BuildIndices(patchResolution);
        _patchIndices = new uint[indices.Length];

        for (int i = 0; i < indices.Length; i++)
            _patchIndices[i] = (uint)indices[i];

        _patchVertices = new RenderVertex[TerrainPatchMesh.VertexCount(patchResolution)];
        _patchMesh = new RenderMesh("terrain-patch", _patchVertices, _patchIndices);

        Material glowMaterial = Material.Dielectric(new float3(0.02f, 0.02f, 0.02f), 1.0f);
        glowMaterial.DoubleSided = true;
        _engineGlowBaseMaterial = glowMaterial;

        // One scene object for the whole run: the ownership arrays never change size, only the counts do.
        _scene = new TSP.Render.Scene
        {
            Objects = _objects,
            Lines = _lines.Lines,
            Lights = _lights,
            Particles = _particles,
            Exposure = SceneExposure,
            Ambient = new float3(SceneAmbient, SceneAmbient * 1.1f, SceneAmbient * 1.6f),
            BloomIntensity = 0.25f,
            ShadowRadius = ShadowRadius,
            ShadowRadiusFar = ShadowRadiusFar,
            ShadowStrength = ShadowStrength,
            Plume = PlumeStyle.Waterfall,
        };
    }

    /// <summary>The reused scene handed to <c>renderer.DrawFrame</c> every frame.</summary>
    public Scene Scene => _scene;

    /// <summary>Line emission for orbit charts, the star layer and HUD markers.</summary>
    public LineOverlay Lines => _lines;

    /// <summary>
    ///     Uploads one unit sphere per celestial body, tinted by its surface colour map. Called once: the body
    ///     meshes are static, only their transforms change per frame.
    /// </summary>
    public void RegisterBodies(StarSystem system, IReadOnlyDictionary<string, TerrainSurface> surfaces)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(surfaces);

        foreach (CelestialBody body in system.All)
        {
            if (!surfaces.TryGetValue(body.Id, out TerrainSurface? maybeSurface))
                continue;

            // Local non-nullable copy: the colour map is sampled from a lambda, where the null-flow state of a
            // captured out-variable is not tracked.
            TerrainSurface surface = maybeSurface;

            CoreMesh sphere;
            if (_bodyTextures is not null &&
                _bodyTextures.TryGetValue(body.Id, out BodyTextureIndices textures))
            {
                // The albedo map is sRGB-decoded by the sampler while the scene's sun/exposure were tuned against
                // the old linear vertex colours; lift the diffuse albedo factor so the planet sits at the same
                // exposure without re-authoring the shared scene lighting.
                Material textured = CreateTexturedMaterial(textures);
                _bodyMaterials[body.Id] = textured;

                // Terrain patches around the same planet use the same seamless projection: this is the surface
                // the flight view actually shows when the body is close enough for the terrain shell to cover it.
                _terrainMaterials[body.Id] = textured;

                sphere = ProceduralMesh.Sphere(
                    1f,
                    BodyRings,
                    BodySegments,
                    _ => new Float3(1f, 1f, 1f)
                );
            }
            else
            {
                sphere = ProceduralMesh.Sphere(
                    1f,
                    BodyRings,
                    BodySegments,
                    direction => surface.ColorAt(direction)
                );
            }

            int handle = _renderer.AddMesh(ToRenderMesh($"body:{body.Id}", sphere, sphericalUv: true));

            // The sphere is a unit mesh; the radius (and the seam-covering inflation) lives in the model matrix.
            _bodyMeshes[body.Id] = new BodyMesh(handle, (float)(body.Radius * BodyInflation));
        }
    }

    /// <summary>
    ///     Builds the material for a body with a planet texture set. The spherical mapping flag makes the fragment
    ///     shader derive the equirectangular uv and gradients from the per-pixel surface direction around the model
    ///     origin, so the body sphere and its terrain patches share one seamless projection.
    /// </summary>
    private static Material CreateTexturedMaterial(BodyTextureIndices textures)
    {
        Material material = Material.Dielectric(new float3(2.4f, 2.4f, 2.4f), 1.0f, textures.Albedo);
        material.Metallic = 0.0f;
        material.Roughness = 1.0f;
        material.SphericalMapping = true;
        // Planet-scale geometry is single-sided: back faces would only fight the front in the
        // far depth range (Core winding is CCW seen from outside).
        material.DoubleSided = false;
        material.MetallicRoughnessTexture = textures.Surface;
        material.NormalTexture = textures.Normal;
        material.DetailTexture = textures.DetailAlbedo;
        material.DetailNormalTexture = textures.DetailNormal;
        material.DetailTextureLevel1 = textures.DetailAlbedoLevel1;
        material.DetailNormalTextureLevel1 = textures.DetailNormalLevel1;
        material.DetailTextureLevel2 = textures.DetailAlbedoLevel2;
        material.DetailNormalTextureLevel2 = textures.DetailNormalLevel2;
        // Unit-sphere local coordinates: the level-0 repeat period is MeanRadius / DetailScale (~19.4 m on
        // the 2914 km world, ~1.9 cm per texel of the 1024² near maps). Levels 1/2 cover 4×4 and 16×16 near
        // tiles with dedicated 512² maps; the shader cross-fades levels by screen footprint and breaks tiling.
        material.DetailScale = 150_000.0f;
        material.DetailStrength = 0.75f;
        material.DetailNormalStrength = 0.9f;
        material.NormalScale = 1.35f;
        return material;
    }

    /// <summary>
    ///     Uploads the vessel's part geometry once. Parts with a loaded glTF model (keyed by
    ///     <see cref="PartDefinition.Id" />) draw the model's sub-meshes and materials; the rest keep the
    ///     procedural cylinder authored around the stack origin (bottom, +Y up).
    /// </summary>
    public void RegisterVessel(
        VesselAssembly assembly,
        IReadOnlyDictionary<string, GltfContent>? partModels = null
    )
    {
        ArgumentNullException.ThrowIfNull(assembly);

        CoreMesh[] parts = assembly.BuildMeshes(segments: 28);

        if (parts.Length > MaxParts)
            throw new InvalidOperationException(
                $"The vessel has {parts.Length} parts but the extract budget is {MaxParts}"
            );

        if (_engineGlowHandle < 0)
            _engineGlowHandle = _renderer.AddMesh(BuildEngineGlowMesh());

        for (int i = 0; i < parts.Length; i++)
        {
            PartInstance instance = assembly.Parts[i];
            _partBaseOffsets[i] = (float)instance.BaseOffset;
            _partVisuals[i] = null;

            if (partModels is not null
                && partModels.TryGetValue(instance.Definition.Id, out GltfContent? model)
                && model.Objects.Length > 0)
            {
                if (model.Objects.Length > MaxSubmeshesPerPart)
                    throw new InvalidOperationException(
                        $"Model for part '{instance.Definition.Id}' has {model.Objects.Length} draw objects, " +
                        $"budget is {MaxSubmeshesPerPart}"
                    );

                var submeshes = new PartSubmesh[model.Objects.Length];
                for (int j = 0; j < submeshes.Length; j++)
                {
                    SceneObject item = model.Objects[j];
                    RenderMesh mesh = model.Meshes[item.MeshIndex];
                    submeshes[j] = new PartSubmesh(_renderer.AddMesh(mesh), item.Material, item.Model);
                }

                _partVisuals[i] = new PartVisual(submeshes);
                _partMeshes[i] = -1;
                continue;
            }

            _partMeshes[i] = _renderer.AddMesh(ToRenderMesh($"part:{i}", parts[i]));
        }

        _vesselLength = (float)assembly.Length;
        _partMeshCount = parts.Length;

        // Sampled hull points → radius profile → low-poly stack proxy for the geometry-shader streak pass.
        CollectHullSamples(parts);
        _plasmaProxyHandle = _renderer.AddMesh(BuildPlasmaProxyMesh());
    }

    /// <summary>
    ///     Builds the low-poly stack proxy used by the geometry-shader streak pass: a lathe of
    ///     <see cref="ProxyStations" /> rings × <see cref="ProxySegments" /> segments whose radius at each
    ///     station is the hull's max radius there (from the sampled hull points). It mirrors a KSP part's
    ///     triangle budget instead of the ~80k triangles of the glTF stack.
    /// </summary>
    private RenderMesh BuildPlasmaProxyMesh()
    {
        var vertices = new RenderVertex[ProxyStations * ProxySegments];
        var indices = new uint[(ProxyStations - 1) * ProxySegments * 6];
        float yMin = float.PositiveInfinity;
        float yMax = float.NegativeInfinity;
        foreach (float3 p in _hullSamples)
        {
            if (p.Y < yMin) yMin = p.Y;
            if (p.Y > yMax) yMax = p.Y;
        }

        if (!float.IsFinite(yMin) || yMax - yMin < 0.1f)
        {
            yMin = 0f;
            yMax = _vesselLength;
        }

        // Max radius per station (window = one station spacing); smooth between neighbours.
        var radius = new float[ProxyStations];
        float spacing = (yMax - yMin) / (ProxyStations - 1);
        for (int s = 0; s < ProxyStations; s++)
        {
            float y = yMin + (s * spacing);
            float best = 0.02f;
            foreach (float3 p in _hullSamples)
            {
                if (MathF.Abs(p.Y - y) > spacing * 0.75f)
                    continue;
                float r = MathF.Sqrt((p.X * p.X) + (p.Z * p.Z));
                if (r > best) best = r;
            }

            radius[s] = best;
        }

        // Rings are packed toward the nose (t = s/(N-1), y = yMin + span·(1 − (1−t)^1.8)): the windward shoulder
        // and nose are where the airstream sees the silhouette and the streaks are born, so that is where the
        // proxy needs resolution.
        for (int pass = 0; pass < 2; pass++)
            for (int s = 1; s < ProxyStations - 1; s++)
                radius[s] = (radius[s - 1] + (2f * radius[s]) + radius[s + 1]) * 0.25f;

        for (int s = 0; s < ProxyStations; s++)
        {
            float t = (float)s / (ProxyStations - 1);
            float y = yMin + ((yMax - yMin) * (1f - MathF.Pow(1f - t, 1.8f)));
            float r = radius[s];
            for (int k = 0; k < ProxySegments; k++)
            {
                float theta = (float)k / ProxySegments * MathF.Tau;
                float ct = MathF.Cos(theta);
                float st = MathF.Sin(theta);
                vertices[(s * ProxySegments) + k] = new RenderVertex(
                    new float3(r * ct, y, r * st),
                    new float3(ct, 0f, st),
                    new float2((float)k / ProxySegments, (float)s / (ProxyStations - 1)),
                    RenderVertex.DefaultTangent
                );
            }
        }

        int w = 0;
        for (int s = 0; s < ProxyStations - 1; s++)
        {
            for (int k = 0; k < ProxySegments; k++)
            {
                uint a = (uint)((s * ProxySegments) + k);
                uint b = (uint)((s * ProxySegments) + ((k + 1) % ProxySegments));
                uint c = a + ProxySegments;
                uint d = b + ProxySegments;
                indices[w++] = a;
                indices[w++] = c;
                indices[w++] = b;
                indices[w++] = b;
                indices[w++] = c;
                indices[w++] = d;
            }
        }

        return new RenderMesh("plasma:proxy", vertices, indices);
    }

    /// <summary>Decimates the procedural stack meshes into a few thousand hull surface samples (stack-local).</summary>
    private void CollectHullSamples(CoreMesh[] parts)
    {
        var samples = new List<float3>(MaxHullSamples);
        float maxRadiusSq = 0.01f;

        for (int i = 0; i < parts.Length && samples.Count < MaxHullSamples; i++)
        {
            CoreVertex[] vertices = parts[i].Vertices;
            int stride = Math.Max(1, vertices.Length / 600);
            for (int k = 0; k < vertices.Length && samples.Count < MaxHullSamples; k += stride)
            {
                float3 p = new(vertices[k].Position.X, vertices[k].Position.Y, vertices[k].Position.Z);
                samples.Add(p);
                float r2 = (p.X * p.X) + (p.Z * p.Z);
                if (r2 > maxRadiusSq)
                    maxRadiusSq = r2;
            }
        }

        _hullSamples = samples.ToArray();
        _hullRadius = MathF.Max(MathF.Sqrt(maxRadiusSq), 0.1f);
    }

    /// <summary>
    ///     Starts a frame: camera, view mode and the per-frame counts. Called before anything is emitted, because
    ///     the line overlay resets here and every later call appends to it.
    /// </summary>
    public void BeginFrame(in ViewerCamera camera, double fovY, double near, double far, bool flightView, double frameRotation = 0.0)
    {
        _objectCount = 0;
        _lines.Reset();
        _frameRotation = frameRotation;

        _scene.Camera = new Camera
        {
            Position = default,
            Target = ToLocalDir(camera.Forward),
            Up = ToLocalDir(camera.Up),
            FieldOfView = (float)fovY,
            Near = (float)near,
            Far = (float)far,
        };

        // The map view is a chart drawn over the old flat clear colour (SkyMode.None clears to Background). The
        // flight view draws the real sky in both of its states: the sky pass draws the star field and the sun
        // disc, and the composite adds single-scattered atmosphere over every pixel along its view ray, thinned by
        // the camera's actual altitude and the body's surface density. SetSkyFromAltitude feeds those values.
        _scene.Sky = flightView ? SkyMode.Atmosphere : SkyMode.None;
        _scene.SkyAltitude = 0.0f;
        _scene.SkyDensityScale = 0.0f;
        _scene.Background = flightView ? float3.Zero : LineOverlay.ToLinear(ClearColor);
        _scene.EclipseSphere = default;
        _scene.ShadowCenter = default;
        // The outer cascades only run around the vessel (flight view); BeginFrame runs before AddVessel, which
        // re-enables them below (far radius 0 leaves the single near cascade).
        _scene.ShadowRadiusFar = 0.0f;

        _scene.ObjectCount = 0;
        _scene.LineCount = 0;
        _scene.PlumeCount = 0;
        _scene.ParticleCount = 0;
        _scene.PlasmaCount = 0;
    }

    /// <summary>
    ///     Points the single directional light at the star. <paramref name="directionToStar" /> is the unit vector
    ///     from the vessel towards the star; <see cref="Light.Direction" /> is the direction the light travels, so
    ///     it is negated here.
    /// </summary>
    public void SetSun(Double3 directionToStar, double sunAngularRadius)
    {
        var travel = ToLocalDir(new Double3(-directionToStar.X, -directionToStar.Y, -directionToStar.Z));

        _lights[0] = Light.Sun(travel, SunColor, SunIntensity);
        // Apparent radius of the star's disc, not a fixed blob size: the sky shader draws the disc at this angle.
        _scene.SkySunAngularRadius = double.IsFinite(sunAngularRadius) && sunAngularRadius > 0.0
            ? (float)Math.Min(sunAngularRadius, 0.5)
            : _scene.SkySunAngularRadius;
    }

    /// <summary>Queues one celestial body sphere. Both views draw every body; the terrain shell is added separately.</summary>
    public void AddBody(string bodyId, Double3 worldCenter, Double3 eye, double rotationAngle = 0.0)
    {
        if (!_bodyMeshes.TryGetValue(bodyId, out BodyMesh mesh) || _objectCount >= _objects.Length)
            return;

        Material material = _bodyMaterials.TryGetValue(bodyId, out Material textured)
            ? textured
            : _bodyMaterial;

        AddObject(mesh.Handle, material, SpunModelMatrix(ToLocal(worldCenter, eye), mesh.Scale, rotationAngle - _frameRotation));
    }

    /// <summary>
    ///     Queues the whole vessel. <paramref name="shipAxis" /> is the body +Y (thrust axis) and
    ///     <paramref name="rollAxis" /> the body +Z, both in world space.
    /// </summary>
    public void AddVessel(Double3 baseWorld, Double3 eye, Double3 shipAxis, Double3 rollAxis,
        ReadOnlySpan<double> partTemperatures = default)
    {
        float4x4 model = ModelMatrix(ToLocal(baseWorld, eye), 1.0f, ToLocalDir(shipAxis), ToLocalDir(rollAxis));

        // Shadow cascades follow the rocket, not the eye: baseWorld is the stack bottom and the ship's midpoint
        // sits half its length up the thrust axis. Everything in the vessel is opaque and casts.
        Double3 shadowWorld = baseWorld + (shipAxis * (_vesselLength * 0.5));
        _scene.ShadowCenter = ToLocal(shadowWorld, eye);
        _scene.ShadowRadiusFar = ShadowRadiusFar;

        for (int i = 0; i < _partMeshCount; i++)
        {
            if (_partVisuals[i] is { } visual)
            {
                float4x4 placement = float4x4.CreateTranslation(0f, _partBaseOffsets[i], 0f) * model;
                float partHeat = i < partTemperatures.Length ? (float)partTemperatures[i] : 0f;
                foreach (PartSubmesh submesh in visual.Submeshes)
                {
                    if (_objectCount >= _objects.Length)
                        return;

                    AddObject(submesh.Handle, submesh.Material, submesh.Transform * placement, surfaceTemperatureK: partHeat,
                        plasmaGroup: 1);
                }
            }
            else if (_partMeshes[i] >= 0 && _objectCount < _objects.Length)
            {
                AddObject(_partMeshes[i], _partMaterial, model,
                    surfaceTemperatureK: i < partTemperatures.Length ? (float)partTemperatures[i] : 0f,
                    plasmaGroup: 1);
            }

            }

        // Coarse stack proxy for the geometry-shader streak pass (see SceneObject.PlasmaProxy).
        if (_plasmaProxyHandle >= 0 && _objectCount < _objects.Length)
            AddObject(_plasmaProxyHandle, _partMaterial, model, plasmaGroup: 1, plasmaProxy: true);
    }

    /// <summary>
    ///     Publishes the direction the craft moves relative to the air (world space) as the shared render-space
    ///     reentry wind. Drives the windward/lee gradient and the shell orientation.
    /// </summary>
    public void SetReentryWind(Double3 worldRelativeAirVelocity)
    {
        double speed = worldRelativeAirVelocity.Length;
        _scene.ReentryWind = speed > 1.0e-3 ? ToLocalDir(worldRelativeAirVelocity / speed) : default;
    }

    /// <summary>
    ///     Publishes the vessel's Firefly-style reentry plasma for this frame. None is emitted while the smoothed
    ///     entry strength is negligible, so the passes (airstream depth map + glow + streak/wrap/fins) cost
    ///     nothing in vacuum or at rest. The effect is drawn on the vessel's own meshes (tagged PlasmaGroup = 1 in
    ///     <see cref="AddVessel" />), not on an analytic volume.
    /// </summary>
    public void SetReentryPlasma(Vessel vessel, Double3 baseWorld, Double3 shipAxis, Double3 eye)
    {
        _scene.PlasmaCount = 0;

        ReentryThermalState thermal = vessel.Thermal;
        if (thermal.EntryStrength < 0.004)
            return;

        AirData air = vessel.AirData;
        double speed = air.RelativeAirVelocity.Length;
        if (!air.Valid || speed < 1.0)
            return;

        Double3 center = baseWorld + (shipAxis * (_vesselLength * 0.5));
        VehicleGeometry geometry = vessel.VehicleGeometry;
        float3 centerLocal = ToLocal(center, eye);
        float3 windRender = ToLocalDir(air.RelativeAirVelocity / speed);

        _scene.Plasmas[0] = new PlasmaInstance
        {
            Position = centerLocal,
            Wind = windRender,
            ShipAxis = ToLocalDir(shipAxis.Normalized),
            ShipRadius = MathF.Max((float)geometry.MaxRadius, 0.1f),
            ShipHalfLength = MathF.Max(_vesselLength * 0.5f, 0.1f),
            EntryStrength = (float)thermal.EntryStrength,
            FxState = (float)thermal.FxState,
            ShockTemperatureK = (float)thermal.ShockTemperatureK,
            Mach = (float)air.Mach,
            Speed = (float)speed,
            AngleOfAttackDeg = (float)thermal.AngleOfAttackDeg,
            Seed = 0.37f,
        };
        _scene.PlasmaCount = 1;
    }

    /// <summary>One glTF-backed part: the sub-mesh handles, materials and node transforms uploaded once.</summary>
    private sealed class PartVisual(PartSubmesh[] submeshes)
    {
        public PartSubmesh[] Submeshes { get; } = submeshes;
    }

    private readonly record struct PartSubmesh(int Handle, Material Material, float4x4 Transform);

    /// <summary>
    ///     Queues one visible terrain patch and keeps the renderer's mesh for it up to date.
    ///     <paramref name="rebuild" /> is the patch cache verdict: false means the cached vertices are unchanged, so
    ///     the handle already holds the right geometry and only the draw entry has to be appended.
    /// </summary>
    public void AddTerrainPatch(
        string bodyId,
        in TerrainQuad leaf,
        TerrainSurface surface,
        Double3 planetCenter,
        Double3 eye,
        ReadOnlySpan<CoreVertex> vertices,
        bool rebuild,
        double rotationAngle = 0.0)
    {
        ArgumentNullException.ThrowIfNull(surface);

        if (_objectCount >= _objects.Length)
            return;

        // Patches live in radius-ratio space (about 1.0) and are scaled back by the model matrix: absolute metres
        // in a float vertex would quantise to half a metre and tear neighbouring patches apart.
        float scale = (float)surface.MeanRadius;
        var id = new PatchId(bodyId, TerrainPatchCache.KeyOf(leaf));
        bool textured = _terrainMaterials.ContainsKey(bodyId);

        int handle;
        Double3 anchor;

        if (_patches.TryGetValue(id, out PatchSlot slot))
        {
            handle = slot.Handle;
            anchor = slot.Anchor;

            if (rebuild)
            {
                anchor = TerrainAnchor(vertices);
                ConvertTerrainVertices(vertices, anchor, scale, textured);
                _renderer.UpdateMesh(handle, _patchMesh);
            }
        }
        else
        {
            anchor = TerrainAnchor(vertices);
            ConvertTerrainVertices(vertices, anchor, scale, textured);
            handle = _renderer.AddMesh(_patchMesh);
        }

        _patches[id] = new PatchSlot(handle, anchor, _frame);

        Material material = textured ? _terrainMaterials[bodyId] : _terrainMaterial;

        // 关键：顶点以 patch 锚点为原点（局部小量），模型矩阵的平移也是"相机→锚点"的小量，
        // 且整体在**渲染帧**（飞行视图 = 当前地形天体的体固连系）里算：相机/船在地面上不动时，
        // 每一帧的 double 结果完全相同，float 模型矩阵不再随自转每帧重新舍入 → 贴图不再微抖。
        double modelRotation = rotationAngle - _frameRotation;
        Double3 rotatedAnchor = RotateY(anchor, modelRotation);
        double3 centerLocal = CameraRelative.ToLocalDouble(
            new double3(planetCenter.X, planetCenter.Y, planetCenter.Z),
            new double3(eye.X, eye.Y, eye.Z),
            _frameRotation);
        var translation = new float3(
            (float)(centerLocal.X + rotatedAnchor.X),
            (float)(centerLocal.Y + rotatedAnchor.Y),
            (float)(centerLocal.Z + rotatedAnchor.Z));

        // Texture coordinates need the planet-centred model-space position, which is anchor/scale + local offset.
        // Passing anchor/scale split into hi/lo floats lets the fragment shader recombine it with the small
        // anchor-relative vertex position (attribute 0) in double-single precision instead of interpolating
        // float32 unit directions (~0.17-0.35 m quantization on the ground).
        double rx = anchor.X / scale;
        double ry = anchor.Y / scale;
        double rz = anchor.Z / scale;
        float hx = (float)rx, hy = (float)ry, hz = (float)rz;
        var originHi = new float3(hx, hy, hz);
        var originLo = new float3((float)(rx - hx), (float)(ry - hy), (float)(rz - hz));
        AddObject(handle, material, SpunModelMatrix(translation, scale, modelRotation), originHi, originLo);
    }

    private static Double3 TerrainAnchor(ReadOnlySpan<CoreVertex> vertices)
    {
        if (vertices.Length == 0) return Double3.Zero;
        CoreVertex v = vertices[0];
        return new Double3(v.Position.X, v.Position.Y, v.Position.Z);
    }

    private static Double3 RotateY(in Double3 v, double angle)
    {
        double c = Math.Cos(angle);
        double s = Math.Sin(angle);
        return new Double3(c * v.X + s * v.Z, v.Y, -s * v.X + c * v.Z);
    }

    /// <summary>
    /// 天体（球面/地形壳）的模型矩阵：单位球/体固连坐标绕 +Y 自转 angle 后平移到视点相对位置。
    /// <c>ModelMatrix</c> 的 forward 参数决定绕 up 的滚转；把 UnitZ 绕 +Y 转 angle 即得到
    /// 转过的 +X/+Z 基（+Y 不变），模型矩阵因此整体绕 +Y 旋转 angle，球面贴图与地形一起转。
    /// </summary>
    private static float4x4 SpunModelMatrix(float3 translation, float scale, double rotationAngle)
    {
        float c = (float)Math.Cos(rotationAngle);
        float s = (float)Math.Sin(rotationAngle);
        // 与 CelestialBody.RotationAngleAt 同一约定：+X 朝 −Z（东向）转（Ry 公式：x'=cx+sz, z'=−sx+cz）。
        var forward = new float3(s, 0f, c);
        return ModelMatrix(translation, scale, float3.UnitY, forward);
    }

    /// <summary>
    ///     Maps the vessel's engine onto the renderer's plume instance: nozzle at the bottom of the stack, exhaust
    ///     along the current thrust direction, throttle only while the engine is actually burning.
    /// </summary>
    /// <remarks>
    ///     TODO: the propellant family is hard-coded (the part model carries no fuel type); that needs a data
    ///     source in the simulation layer. The light-up transient is driven here from wall-clock seconds since
    ///     the burn starts (EngineIgnition.Evaluate): emission, plume length, the nozzle-interior glow and the
    ///     exit billboards all follow its throttle/combustion/shock phase.
    ///     The ambient pressure comes from <see cref="SkyModel.PressureAtAltitude" /> at
    ///     <paramref name="radialAltitude" /> — the height over the body's reference sphere, the same datum the
    ///     atmosphere scattering uses. It is deliberately not the clearance above the terrain under the vessel:
    ///     that jumps by the terrain relief every time the ship flies over a mountain or an ocean.
    ///     <paramref name="atmosphereDensityScale" /> is the same surface atmosphere multiplier the sky pass
    ///     receives: 1 for a breathable world like Tulth, 0 for an airless body like Tunar. In vacuum the
    ///     ambient pressure is zero at every altitude, so the plume opens monotonically and never forms the
    ///     atmosphere-driven shock cells.
    /// </remarks>
    public void SetVesselPlume(
        Vessel vessel,
        VesselAssembly assembly,
        Double3 vesselWorld,
        Double3 shipAxis,
        Double3 eye,
        float plumeTime,
        double radialAltitude,
        float atmosphereDensityScale)
    {
        ArgumentNullException.ThrowIfNull(vessel);
        ArgumentNullException.ThrowIfNull(assembly);

        _scene.PlumeTime = plumeTime;

        // The assembly is authored with its origin at the bottom of the stack, so the nozzle plane sits one
        // centre-of-mass height below the vessel's own origin.
        Double3 nozzleWorld = vesselWorld - shipAxis * vessel.CenterOfMassHeight;

        // The drawn hull uses shipAxis, so the flame has to leave the nozzle along the same axis; using the
        // attitude solver's thrust direction here made the plume leave sideways from an upright-looking ship.
        Double3 direction = -shipAxis;

        float throttle = vessel.BurnPhase == BurnPhase.Burning
            ? (float)Math.Clamp(vessel.Control.Throttle, 0.0, 1.0)
            : 0.0f;

        PlumeInstance plume = PlumeInstance.Create(
            FuelType.Hydrolox,
            ToLocal(nozzleWorld, eye),
            ToLocalDir(direction.Normalized),
            VesselPlumeLength,
            VesselPlumeExitRadius,
            throttle
        );

        plume.Nozzle.AreaRatio = VesselNozzleAreaRatio;

        // A negative ignition time means "already running"; the light-up transient is driven from the wall clock
        // from the moment a burn starts, so the in-game engine lights with the same 0.25 s ramp and ignition flash
        // the smoke tests verify instead of popping straight to the steady plume.
        bool burning = throttle > 1.0e-4f;
        if (burning)
        {
            if (!_wasBurning || _burnStartTime < 0.0f)
                _burnStartTime = plumeTime;

            plume.IgnitionTime = -1.0f;
            plume.Ignition = EngineIgnition.Evaluate(plumeTime - _burnStartTime);
        }
        else
        {
            _burnStartTime = -1.0f;
            plume.IgnitionTime = -1.0f;
            plume.Ignition = new EngineIgnitionState(0.0f, 0.0f, 0.0f, 0.0f);
        }

        _wasBurning = burning;

        // The rocket physics wants the ambient pressure, which is the density exponential above the reference
        // sphere rather than the clearance over the local terrain below the ship. Scale by the body's surface
        // atmosphere: an airless body (Tunar) has zero ambient pressure at every altitude, so its plume cannot
        // pick up the sea-level contraction/expansion curve just because the altitude happens to be low.
        float atmosphereDensity = Math.Clamp(atmosphereDensityScale, 0.0f, 1.0f);
        plume.AtmosphericPressure = SkyModel.PressureAtAltitude(radialAltitude) * atmosphereDensity;
        plume.EmissionScale = 2.0f;

        // Engine light-up: while burning, the inside of the bell glows (emissive cone inside the real nozzle
        // geometry) and additive billboards at the exit fill the plume's hollow core when the camera is on the
        // exhaust axis from either end. Without this the end-on view sees straight through the tube shell into
        // a dark nozzle and reads as "no flame at all".
        float lit = Math.Clamp(throttle, 0.0f, 1.0f) * MathF.Max(plume.Ignition.Combustion, 0.0f);
        if (lit > 1.0e-4f)
        {
            float3 axis = ToLocalDir(shipAxis);
            float3 downstream = ToLocalDir(direction.Normalized);
            float3 exitCenter = ToLocal(nozzleWorld, eye);

            if (_engineGlowHandle >= 0 && _objectCount < _objects.Length)
            {
                Material glow = _engineGlowBaseMaterial;
                glow.Emissive = EngineGlowColor * (EngineGlowIntensity * lit);
                float3 forward = MathF.Abs(axis.Y) > 0.9f ? float3.UnitX : float3.UnitY;
                AddObject(_engineGlowHandle, glow, ModelMatrix(exitCenter, 1.0f, axis, forward));
            }

            // Two camera-facing additive sprites: a hot core covering the exit disc and a wider soft halo. The
            // Waterfall cone shells are hollow, so on the exhaust axis the bright core projects as a thin ring
            // hidden behind the bell; these fill that axis with light from both ends (the first calibrated
            // brightness that read best in-game).
            _particles[0] = new ParticleInstance
            {
                Position = exitCenter + downstream * 0.18f,
                Size = VesselPlumeExitRadius * 2.7f,
                Color = new float3(1.15f, 1.55f, 2.30f) * (2.4f * lit),
                Alpha = Math.Clamp(lit, 0.0f, 1.0f) * 0.85f,
            };
            _particles[1] = new ParticleInstance
            {
                Position = exitCenter + downstream * 0.55f,
                Size = VesselPlumeExitRadius * 5.6f,
                Color = new float3(0.42f, 0.68f, 1.35f) * (1.5f * lit),
                Alpha = Math.Clamp(lit, 0.0f, 1.0f) * 0.42f,
            };
            _scene.ParticleCount = 2;
        }

        _scene.Plumes[0] = plume;
        _scene.PlumeCount = 1;
    }

    /// <summary>
    ///     Steps the ablation ember pool and appends its sprites to the scene particle buffer. Spawning is driven
    ///     by the hottest ablating part's mass-loss rate (16k embers/kg), with a floor of 480 embers/s shed by
    ///     the hottest part once it exceeds ~900 K so the trail is still populated at the 2 km/s regime before
    ///     sustained ablation begins. The pool itself lives in TSP.Render (pure maths) and is covered by the
    ///     headless smoke runner.
    /// </summary>
    public void StepReentryParticles(
        Vessel vessel,
        Double3 baseWorld,
        Double3 shipAxis,
        Double3 rollAxis,
        Double3 eye,
        float dt)
    {
        dt = Math.Clamp(dt, 0f, 0.05f);
        AirData air = vessel.AirData;
        ReentryThermalState thermal = vessel.Thermal;

        double speed = air.RelativeAirVelocity.Length;
        float slipSpeed = (float)Math.Clamp(speed * 0.045, 18.0, 170.0);
        _reentryParticles.Update(dt, slipSpeed, (float)thermal.AmbientTemperatureK);

        if (!air.Valid || speed < 1.0)
            return;

        // Highest ablative mass loss drives the dense ember stream; if ablation has not kicked in yet,
        // the hottest heated part still sheds a floor of incandescent embers (visible from ~2 km/s up).
        double ablationRate = 0.0;
        int hotPart = -1;
        int hottestPart = -1;
        double hottestTemperature = 0.0;
        for (int i = 0; i < thermal.PartCount; i++)
        {
            if (thermal.AblationRateKgPerS[i] > ablationRate)
            {
                ablationRate = thermal.AblationRateKgPerS[i];
                hotPart = i;
            }

            if (thermal.TemperatureK[i] > hottestTemperature)
            {
                hottestTemperature = thermal.TemperatureK[i];
                hottestPart = i;
            }
        }

        VehicleGeometry geometry = vessel.VehicleGeometry;
        Double3 axis = shipAxis.Normalized;
        double midHeight = geometry.Length * 0.5;
        Double3 centerWorld = baseWorld + (axis * midHeight);

        int spawnPart = hotPart >= 0 ? hotPart : hottestPart;
        // Firefly particle threshold: the hot-surface ember floor fades in with the smoothed entry strength
        // (the same master signal that drives the plasma passes) instead of turning on abruptly.
        double entryGate = ReentryThermalModel.SmoothStep(0.08, 0.50, thermal.EntryStrength);
        double hotSheddingRate = MinHotSheddingRate
            * ReentryThermalModel.SmoothStep(700.0, 1200.0, hottestTemperature) * entryGate;
        double spawnRate = Math.Max(ablationRate * EmbersPerKgAblated, hotSheddingRate);

        if (spawnPart >= 0 && spawnRate > 1.0e-3 && spawnPart < geometry.Parts.Count && !shipAxis.Equals(default))
        {
            _reentrySpawnCredit += (float)(spawnRate * dt);
            int spawnCount = Math.Min((int)_reentrySpawnCredit, MaxEmberSpawnsPerFrame);
            _reentrySpawnCredit -= spawnCount;
            if (spawnCount > 0)
            {
                Double3 right = rollAxis - (axis * Double3.Dot(rollAxis, axis));
                if (right.LengthSquared < 1.0e-9)
                {
                    Double3 hint = Math.Abs(axis.Y) < 0.9 ? new Double3(0.0, 1.0, 0.0) : new Double3(1.0, 0.0, 0.0);
                    right = Double3.Cross(axis, hint);
                }

                right = right.Normalized;
                Double3 forward = Double3.Cross(axis, right).Normalized;

                Double3 wind = air.RelativeAirVelocity / speed;
                Double3 e1 = Double3.Cross(wind, Math.Abs(wind.Y) < 0.95 ? new Double3(0.0, 1.0, 0.0) : new Double3(1.0, 0.0, 0.0)).Normalized;
                Double3 e2 = Double3.Cross(wind, e1).Normalized;

                PartGeometry part = geometry.Parts[spawnPart];
                float partTemperature = (float)thermal.TemperatureK[spawnPart];

                for (int spawn = 0; spawn < spawnCount && _reentryParticles.Count < _reentryParticles.Capacity; spawn++)
                {
                    float t = 0.06f + (0.66f * NextReentryRandom());
                    float phi = NextReentryRandom() * MathF.Tau;
                    double radius = ShapeAerodynamics.RadiusAt(part, t);
                    Double3 radial = (right * Math.Cos(phi)) + (forward * Math.Sin(phi));
                    double axial = part.BottomHeight + (part.Length * t);
                    Double3 offset = (axis * (axial - midHeight)) + (radial * radius);

                    double alongOffset = Double3.Dot(offset, wind);
                    Double3 lateralOffset = offset - (wind * alongOffset);
                    double alongLateral1 = Double3.Dot(lateralOffset, e1);
                    double alongLateral2 = Double3.Dot(lateralOffset, e2);

                    Double3 outward = ((radial * 0.85) + (axis * (t > 0.45f ? 0.35 : -0.12))).Normalized;
                    float outSpeed = 6f + (NextReentryRandom() * 12f);
                    double outwardAlong = Double3.Dot(outward, wind);
                    Double3 outwardLateral = outward - (wind * outwardAlong);

                    _reentryParticles.Emit(new ReentryParticleSpawn
                    {
                        Along = (float)alongOffset + ((NextReentryRandom() - 0.5f) * 0.25f),
                        LateralX = (float)alongLateral1 + ((NextReentryRandom() - 0.5f) * 0.25f),
                        LateralY = (float)alongLateral2 + ((NextReentryRandom() - 0.5f) * 0.25f),
                        AlongVelocity = ((float)outwardAlong * outSpeed) + ((NextReentryRandom() - 0.5f) * 8f),
                        LateralVelocityX = ((float)Double3.Dot(outwardLateral, e1) * outSpeed) + ((NextReentryRandom() - 0.5f) * 7f),
                        LateralVelocityY = ((float)Double3.Dot(outwardLateral, e2) * outSpeed) + ((NextReentryRandom() - 0.5f) * 7f),
                        TemperatureK = partTemperature * (0.86f + (0.28f * NextReentryRandom())),
                        Size = 0.06f + (0.13f * NextReentryRandom() * NextReentryRandom()),
                        Lifetime = 0.85f + (1.15f * NextReentryRandom()),
                    });
                }
            }
        }

        if (_reentryParticles.Count == 0)
            return;

        int baseCount = Math.Clamp(_scene.ParticleCount, 0, _particles.Length);
        if (baseCount >= _particles.Length)
            return;

        Double3 windRenderWorld = air.RelativeAirVelocity / speed;
        Double3 e1World = Double3.Cross(windRenderWorld, Math.Abs(windRenderWorld.Y) < 0.95 ? new Double3(0.0, 1.0, 0.0) : new Double3(1.0, 0.0, 0.0)).Normalized;
        Double3 e2World = Double3.Cross(windRenderWorld, e1World).Normalized;

        int appended = _reentryParticles.WriteTo(
            _particles.AsSpan(baseCount),
            ToLocal(centerWorld, eye),
            ToLocalDir(windRenderWorld),
            ToLocalDir(e1World),
            ToLocalDir(e2World));
        _scene.ParticleCount = baseCount + appended;
    }

    private float NextReentryRandom()
    {
        uint x = _reentryRandom;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _reentryRandom = x;
        return (x & 0x00FFFFFFu) / 16777216.0f;
    }

    /// <summary>Emission colour of the hot nozzle interior (linear HDR, hydrolox blue-white).</summary>
    private static readonly float3 EngineGlowColor = new(1.35f, 1.75f, 2.35f);

    private const float EngineGlowIntensity = 2.4f;

    /// <summary>
    ///     Radius of the modelled bell's outer wall at height <paramref name="height" /> above the exit plane
    ///     (same profile as tools/blender/build_parts.py::engine_bell_radius, in metres).
    /// </summary>
    private static float EngineBellRadius(float height)
    {
        float t = Math.Clamp((1.56f - height) / 1.50f, 0.0f, 1.0f);
        return 0.40f + (VesselPlumeExitRadius - 0.40f) * MathF.Pow(t, 0.65f);
    }

    /// <summary>
    ///     Open cone that sits 25 mm inside the modelled nozzle's inner wall (inner wall = outer radius - 35 mm).
    ///     Drawn with an emissive material only while burning, so the dark metal interior lights up without
    ///     touching the glTF asset or the Core part model.
    /// </summary>
    private static RenderMesh BuildEngineGlowMesh()
    {
        const int Segments = 40;
        const int Rings = 12;
        const float Bottom = 0.10f;
        const float Top = 1.49f;
        const float Inset = 0.060f;

        var vertices = new RenderVertex[((Rings + 1) * Segments) + 1];
        for (int r = 0; r <= Rings; r++)
        {
            float y = Bottom + ((Top - Bottom) * r / Rings);
            float radius = EngineBellRadius(y) - Inset;
            for (int s = 0; s < Segments; s++)
            {
                float angle = MathF.Tau * s / Segments;
                float cos = MathF.Cos(angle);
                float sin = MathF.Sin(angle);
                vertices[(r * Segments) + s] = new RenderVertex(
                    new float3(cos * radius, y, sin * radius),
                    new float3(-cos, 0.0f, -sin),
                    default,
                    RenderVertex.DefaultTangent,
                    new float3(1, 1, 1)
                );
            }
        }

        int capCenter = vertices.Length - 1;
        vertices[capCenter] = new RenderVertex(
            new float3(0.0f, Top, 0.0f),
            new float3(0, -1, 0),
            default,
            RenderVertex.DefaultTangent,
            new float3(1, 1, 1)
        );

        var indices = new List<uint>(Rings * Segments * 6 + Segments * 3);
        for (int r = 0; r < Rings; r++)
        {
            for (int s = 0; s < Segments; s++)
            {
                uint a = (uint)((r * Segments) + s);
                uint b = (uint)((r * Segments) + ((s + 1) % Segments));
                uint c = (uint)(((r + 1) * Segments) + s);
                uint d = (uint)(((r + 1) * Segments) + ((s + 1) % Segments));
                indices.Add(a); indices.Add(b); indices.Add(d);
                indices.Add(a); indices.Add(d); indices.Add(c);
            }
        }

        uint lastRing = (uint)(Rings * Segments);
        for (int s = 0; s < Segments; s++)
        {
            indices.Add(lastRing + (uint)s);
            indices.Add(lastRing + (uint)((s + 1) % Segments));
            indices.Add((uint)capCenter);
        }

        return new RenderMesh("engine-inner-glow", vertices, indices.ToArray());
    }

    /// <summary>
    ///     Feeds the atmospheric scattering pass the camera's height above the reference sphere and that sphere's
    ///     radius. The sky is integrated from the exponential density column every frame, so there is no discrete
    ///     mode switch: the blue thins and the stars show through the remaining air all the way out.
    ///     <paramref name="altitude" /> must be measured from the same reference sphere the atmosphere is
    ///     integrated around — not from the terrain below, whose relief would modulate the density exponentially.
    /// </summary>
    public void SetSkyFromAltitude(double altitude, double planetRadius, float atmosphereDensityScale)
    {
        _scene.SkyAltitude = double.IsFinite(altitude) ? (float)Math.Max(altitude, 0.0) : 0.0f;
        _scene.SkyPlanetRadius = double.IsFinite(planetRadius)
            ? (float)Math.Max(planetRadius, 1.0)
            : (float)SkyModel.DefaultPlanetRadius;
        _scene.SkyDensityScale = Math.Clamp(atmosphereDensityScale, 0.0f, 1.0f);
    }

    /// <summary>
    ///     Points the sky's horizon at this world position's vertical. The world is planet-centred, so this is the
    ///     direction from the planet's centre to the camera; without it the sky cannot know which way is up.
    /// </summary>
    public void SetSkyUp(Double3 worldUp) => _scene.SkyUp = ToLocalDir(worldUp.Normalized);

    /// <summary>
    ///     Publishes the planet sphere the sun can be occluded by, in render space (relative to the same eye the
    ///     bodies and terrain are drawn relative to). The PBR shader fades direct sunlight and daylight sky
    ///     inside this sphere's umbra; without it a vessel above the night side stays sunlit because the
    ///     directional light does not know the planet is in the way. Radius &lt;= 0 disables the occluder.
    /// </summary>
    public void SetEclipseOccluder(Double3 worldCenter, double radius, Double3 eye)
    {
        float r = double.IsFinite(radius) && radius > 0.0 ? (float)radius : 0.0f;
        _scene.EclipseSphere = new float4(ToLocal(worldCenter, eye), r);
    }

    /// <summary>Publishes the counts, retires patch handles nobody drew, and advances the frame stamp.</summary>
    public void EndFrame()
    {
        _scene.ObjectCount = _objectCount;
        _scene.LineCount = _lines.Count;

        RetireUnusedPatches();
        _frame++;
    }

    /// <summary>
    ///     Clear colour of the map view, display-referred like every other colour the viewer authored. Must stay in
    ///     step with <c>Program.BackgroundColor</c>, which the orbit lines fade towards.
    /// </summary>
    private static float3 ClearColor => new(0.015f, 0.02f, 0.045f);

    /// <summary>World position to camera-relative render space (rotated into the body-fixed render frame).</summary>
    private float3 ToLocal(in Double3 world, in Double3 eye) =>
        CameraRelative.ToLocal(
            new double3(world.X, world.Y, world.Z),
            new double3(eye.X, eye.Y, eye.Z),
            _frameRotation
        );

    /// <summary>Narrows a world-space direction after rotating it into the render frame.</summary>
    private float3 ToLocalDir(in Double3 value) =>
        CameraRelative.DirectionToLocal(
            new double3(value.X, value.Y, value.Z),
            _frameRotation
        );

    /// <summary>
    ///     Builds the entity-to-camera-relative transform: scale first, then rotate the local +Y onto
    ///     <paramref name="up" /> and the local +Z onto <paramref name="forward" />, then translate. Column-vector
    ///     convention, matching the renderer's <c>model * position</c> in the PBR vertex shader.
    /// </summary>
    private static float4x4 ModelMatrix(float3 translation, float scale, float3 up, float3 forward)
    {
        float3 y = float3.NormalizeOrZero(up);
        if (y.LengthSquared() < 1e-12f)
            y = float3.UnitY;

        // forward only decides the roll; orthogonalise it against up.
        float3 z = forward - y * float3.Dot(forward, y);
        if (z.LengthSquared() < 1e-8f)
        {
            float3 reference = MathF.Abs(y.Y) > 0.9f ? float3.UnitX : float3.UnitY;
            z = reference - y * float3.Dot(reference, y);
        }

        z = float3.Normalize(z);
        float3 x = float3.Cross(y, z);

        return new float4x4(
            x.X * scale, x.Y * scale, x.Z * scale, 0f,
            y.X * scale, y.Y * scale, y.Z * scale, 0f,
            z.X * scale, z.Y * scale, z.Z * scale, 0f,
            translation.X, translation.Y, translation.Z, 1f
        );
    }

    private void AddObject(
        int meshHandle,
        Material material,
        float4x4 model,
        float3 detailOriginHi = default,
        float3 detailOriginLo = default,
        float surfaceTemperatureK = 0f,
        int plasmaGroup = 0,
        bool plasmaProxy = false)
    {
        _objects[_objectCount++] = new SceneObject
        {
            Model = model,
            Material = material,
            MeshIndex = meshHandle,
            DetailOriginHi = detailOriginHi,
            DetailOriginLo = detailOriginLo,
            SurfaceTemperatureK = surfaceTemperatureK,
            PlasmaGroup = plasmaGroup,
            PlasmaProxy = plasmaProxy,
        };
    }

    /// <summary>
    ///     Converts a Core mesh (position/normal/colour, int indices) into the renderer's layout: UV 0, default
    ///     tangent, colour copied — the vertex colour is what tints every body and part.
    /// </summary>
    private static RenderMesh ToRenderMesh(string name, CoreMesh source, bool sphericalUv = false)
    {
        var vertices = new RenderVertex[source.Vertices.Length];

        for (int i = 0; i < vertices.Length; i++)
        {
            CoreVertex v = source.Vertices[i];

            float2 uv = default;
            float4 tangent = RenderVertex.DefaultTangent;

            if (sphericalUv)
            {
                // Asset/vertex arrays are in ring-major order, (rings + 1) columns per ring, matching
                // ProceduralMesh.Sphere. Its s parameter runs longitude from +X through +Z; v runs north to south.
                int columns = BodySegments + 1;
                int ring = i / columns;
                int segment = i % columns;

                float u = (float)segment / BodySegments;
                float vv = 1.0f - (float)ring / BodyRings;
                uv = new float2(u, vv);

                double longitude = Math.Tau * u;
                tangent = new float4(
                    (float)-Math.Sin(longitude),
                    0f,
                    (float)Math.Cos(longitude),
                    1f
                );
            }

            vertices[i] = new RenderVertex(
                new float3(v.Position.X, v.Position.Y, v.Position.Z),
                new float3(v.Normal.X, v.Normal.Y, v.Normal.Z),
                uv,
                tangent,
                new float3(v.Color.X, v.Color.Y, v.Color.Z)
            );
        }

        var indices = new uint[source.Indices.Length];

        for (int i = 0; i < indices.Length; i++)
            indices[i] = (uint)source.Indices[i];

        return new RenderMesh(name, vertices, indices);
    }

    /// <summary>Writes one patch into the shared upload arrays, scaled into radius-ratio vertex space.</summary>
    private void ConvertTerrainVertices(ReadOnlySpan<CoreVertex> source, in Double3 anchor, float scale, bool textured)
    {
        if (source.Length < _patchVertices.Length)
            throw new ArgumentException(
                $"Terrain patch has {source.Length} vertices but the upload buffer holds {_patchVertices.Length}",
                nameof(source)
            );

        double inverse = 1.0 / scale;

        for (int i = 0; i < _patchVertices.Length; i++)
        {
            CoreVertex v = source[i];

            // Textured planets take their colour from the texture set; white tint keeps the vertex stream neutral.
            float3 tint = textured
                ? new float3(1.0f, 1.0f, 1.0f)
                : new float3(v.Color.X, v.Color.Y, v.Color.Z);

            // 顶点位置在 double 里减去锚点，只保留 patch 内部的相对精度（避免半径比空间相消）。
            // 球面映射（宏观经纬 + 细节三平面）需要的是**以行星中心为原点**的方向，
            // 所以另外把未减锚点的半径比坐标塞进 LocalPosition（shader 的位置 5）。
            _patchVertices[i] = new RenderVertex(
                new float3(
                    (float)(((double)v.Position.X - anchor.X) * inverse),
                    (float)(((double)v.Position.Y - anchor.Y) * inverse),
                    (float)(((double)v.Position.Z - anchor.Z) * inverse)),
                new float3(v.Normal.X, v.Normal.Y, v.Normal.Z),
                default,
                RenderVertex.DefaultTangent,
                tint,
                new float3(
                    (float)(v.Position.X * inverse),
                    (float)(v.Position.Y * inverse),
                    (float)(v.Position.Z * inverse))
            );
        }
    }

    /// <summary>Frees the handles of patches that no frame inside the stale window has drawn.</summary>
    private void RetireUnusedPatches()
    {
        if (_patches.Count == 0)
            return;

        _retire.Clear();

        foreach ((PatchId id, PatchSlot slot) in _patches)
        {
            if (_frame - slot.LastFrame > StalePatchFrames)
                _retire.Add(id);
        }

        for (int i = 0; i < _retire.Count; i++)
        {
            if (!_patches.Remove(_retire[i], out PatchSlot slot))
                continue;

            // Safe to drop mid-frame: the renderer frees the buffers at the next frame boundary.
            _renderer.RemoveMesh(slot.Handle);
        }
    }

    private readonly struct BodyMesh(int handle, float scale)
    {
        public readonly int Handle = handle;

        public readonly float Scale = scale;
    }

    /// <summary>Patch identity: the body id has to be part of it, the cache key alone is ambiguous across bodies.</summary>
    private readonly record struct PatchId(string Body, TerrainPatchCache.Key Key);

    /// <summary>A renderer mesh handle plus the frame it was last drawn on.</summary>
    private readonly struct PatchSlot(int handle, Double3 anchor, int lastFrame)
    {
        public readonly int Handle = handle;

        public readonly Double3 Anchor = anchor;

        public readonly int LastFrame = lastFrame;
    }
}

/// <summary>
///     Base slots in the renderer's fixed texture table for one body's maps and the three multi-level detail
///     sets (each base is followed by four biome layers: grass / rock / sand / snow).
/// </summary>
internal readonly record struct BodyTextureIndices(
    int Albedo,
    int Normal,
    int Surface,
    int DetailAlbedo,
    int DetailNormal,
    int DetailAlbedoLevel1,
    int DetailNormalLevel1,
    int DetailAlbedoLevel2,
    int DetailNormalLevel2);
