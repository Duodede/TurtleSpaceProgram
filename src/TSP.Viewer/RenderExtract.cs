using System;
using System.Collections.Generic;
using Brutal.Numerics;
using TSP.Render;
using TSP.Core.Editor;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Rendering;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.Water;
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
internal sealed partial class RenderExtract
{
    /// <summary>Hard cap on terrain patches per frame; matches the LOD selector's own leaf budget.</summary>
    public const int MaxTerrainPatches = 2048;

    /// <summary>Celestial bodies in the Tolar system, plus headroom for a moon added later.</summary>
    private const int MaxBodies = 8;

    /// <summary>Draw objects per modelled part assumed by the initial capacity (models may have more).</summary>
    private const int MaxSubmeshesPerPart = 4;

    /// <summary>
    ///     Initial per-frame object capacity. The object list grows on demand (see <see cref="EnsureObjectCapacity" />):
    ///     a VAB craft can have arbitrarily many parts, and a fixed budget used to throw mid-launch.
    /// </summary>
    private const int InitialPartSlots = 16;

    private const int MaxObjects = MaxBodies + (InitialPartSlots * MaxSubmeshesPerPart) + MaxTerrainPatches;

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

    private SceneObject[] _objects = new SceneObject[MaxObjects];

    private readonly Light[] _lights = new Light[1];

    // ── VAB（装配车间）专用资源 ─────────────────────────────────────────────
    // 车间是 96×72×135 m 的室内空间：有 data/models/vab-interior 模型时画带贴图的建模场景
    // （地面划线/墙板/看台/龙门吊/旗帜等），模型缺失时退回无贴图 6 面白盒。
    // 灯光用室内点光而非太阳，这样不触发太阳级联阴影，也不会因为天花板把整个房间投进阴影而全黑。
    // 6 盏室内点光（高空主灯 [0]、中层两侧 [1][2]、低位补光 [3][4][5]）+ 2 个保留的零强度槽（[6]/[7]）：
    // 图标预览已改 Unlit 材质，不再用相机随身补光灯。
    private readonly Light[] _vabLights = new Light[8];
    private readonly Material _vabRoomMaterial;
    private readonly Material _vabIconBackdropMaterial;
    private readonly Material _vabIconFallbackMaterial;
    private readonly int _vabRoomMesh;

    /// <summary>竖栏图标背后的暗色底板（单位方片，放相机前方垫在图标模型后面，避免透出房间）。</summary>
    private readonly int _vabIconBackdropMesh;

    /// <summary>VAB 竖栏零件按 Id 缓存的 glTF 子网格（与飞行器装配体分开，可自由摆放任意部件）。</summary>
    private readonly Dictionary<string, PartVisual> _vabPartVisuals = new(StringComparer.Ordinal);

    /// <summary>
    ///     竖栏/信息框图标专用的一套材质副本：同一套模型网格与贴图，材质置 Unlit（固定棚灯、不随镜头/房间灯变化）。
    /// </summary>
    private readonly Dictionary<string, PartVisual> _vabIconVisuals = new(StringComparer.Ordinal);

    /// <summary>无 glTF 模型（或 --no-models）时 VAB 零件的程序化圆柱网格句柄。</summary>
    private readonly Dictionary<string, int> _vabPartMeshes = new(StringComparer.Ordinal);

    /// <summary>VAB 预览用自动级间段罩（空心圆柱）的网格缓存，按 厘米 尺寸分档。</summary>
    private readonly Dictionary<(int Outer, int Inner, int Length), int> _vabInterstageMeshes = new();

    /// <summary>
    ///     VAB 室内场景模型（data/models/vab-interior/vab-interior.gltf，由 tools/blender/vab_interior.py 导出）：
    ///     地面/墙板/看台/楼梯/龙门吊/旗帜等按材质分的绘制对象。为空（模型缺失或 --no-models）时 AddVabRoom
    ///     退回无贴图 6 面白盒房间。
    /// </summary>
    private readonly List<PartSubmesh> _vabInterior = new();

    private const float VabExposure = 0.36f;
    private const float VabAmbient = 0.17f;

    private readonly LineOverlay _lines = new();

    private readonly Material _bodyMaterial;

    private readonly Material _partMaterial;

    /// <summary>飞行视图右键选中的部件高亮材质（亮黄自发光；覆盖原材质与贴图，保证一眼可见）。</summary>
    private readonly Material _highlightMaterial;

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

    // 每个载具（按 Vessel.Id）各持一份上传好的零件网格、LOD 状态与羽流状态。
    // 多船同场时同时存在多份；尺寸随各自部件数增长，不设固定上限。
    private readonly Dictionary<string, VesselVisual> _vessels = new(StringComparer.Ordinal);
    /// <summary>Sea-level sphere radius and ocean-mask texture index per body that has a sea (from RegisterBodies).</summary>
    private readonly Dictionary<string, WaterBody> _waterBodies = new(StringComparer.Ordinal);
    /// <summary>Water surfaces queued this frame (written into Scene.WaterSurfaces by AddWaterSurface).</summary>
    private int _waterSurfaceCount;

    /// <summary>Per-body cloud configuration (from RegisterBodies); bodies without a profile are absent.</summary>
    private readonly Dictionary<string, CloudBody> _cloudBodies = new(StringComparer.Ordinal);
    /// <summary>Cloud decks queued this frame (written into Scene.CloudVolumes by AddCloudVolume).</summary>
    private int _cloudVolumeCount;

    /// <summary>Per-body aurora configuration (from RegisterBodies); bodies without a profile are absent.</summary>
    private readonly Dictionary<string, AuroraBody> _auroraBodies = new(StringComparer.Ordinal);
    /// <summary>Aurora shells queued this frame (written into Scene.AuroraVolumes by AddAuroraVolume).</summary>
    private int _auroraVolumeCount;
    private readonly bool _lowQuality;

    // Shape-adaptive reentry proxy: one low-poly truncated-cone shell per part (12 radial segments, ring + caps),
    // placed at the part's real stack offset. Side boosters / parallel columns therefore stay separate islands
    // that follow the real silhouette instead of one lathe around the main axis.
    private const int ProxySegments = 12;

    /// <summary>Renderer handle of the emissive inner-nozzle cone drawn while the engine burns.</summary>
    private int _engineGlowHandle = -1;

    // Hull surface extent (stack-local points) captured from the per-part proxy rings; used per frame to size
    // the airstream orthographic map from the craft's real bounding shape under the current wind direction.
    private const int MaxHullSamples = 4096;

    /// <summary>Per-frame additive particle buffer: two nozzle-exit glow sprites plus the ablation embers.</summary>
    private readonly ParticleInstance[] _particles;

    /// <summary>CPU ember pool for ablation fragments (swept aft, radiatively cooled, blackbody coloured).</summary>
    private readonly ReentryParticlePool _reentryParticles;

    // ── Splashdown spray and water-surface foam disturbances ──
    private const int SplashParticleCapacity = 320;
    private const int MaxFoamRings = 6;

    private struct SplashParticle
    {
        public Double3 Position;
        public Double3 Velocity;
        public Double3 Gravity;
        public float Age;
        public float Life;
        public float Size;
    }

    private struct FoamRing
    {
        public Double3 Center;
        public double Radius;
        public double Growth;
        public double Strength;
        public double Age;
        public double Life;
        public double Width;
        public float Seed;
    }

    private readonly List<SplashParticle> _splashParticles = new();
    private readonly List<FoamRing> _foamRings = new();
    private uint _splashRandom = 0x9E3779B9u;

    /// <summary>Embers spawned per kilogram of ablated heat-shield mass.</summary>
    private const float EmbersPerKgAblated = 16000f;

    /// <summary>Minimum ember shedding rate from the hottest part once it is visibly hot (per second).</summary>
    private const float MinHotSheddingRate = 480f;

    /// <summary>Maximum ember spawns processed in one frame; keeps a big ablation burst from stalling the frame.</summary>
    private const int MaxEmberSpawnsPerFrame = 96;

    private float _reentrySpawnCredit;
    private uint _reentryRandom = 0x51F15EEDu;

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
        _lowQuality = lowQuality;

        int emberCapacity = lowQuality ? ReentryParticlePool.LowCapacity : ReentryParticlePool.HighCapacity;
        _reentryParticles = new ReentryParticlePool(emberCapacity);
        _particles = new ParticleInstance[emberCapacity + 2 + SplashParticleCapacity];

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

        // 高亮材质：亮黄自发光 + 不透明（AlphaMode = Opaque 显式写明）。之前只走 Dielectric 工厂，
        // 若材质结构体缺省 AlphaMode 非 Opaque 会被当成透明混合/不写深度，移动时旧像素残留成"透明黄重影"。
        Material highlightMaterial = Material.Dielectric(new float3(1.0f, 0.78f, 0.22f), 0.35f);
        highlightMaterial.Emissive = new float3(0.85f, 0.50f, 0.08f);
        highlightMaterial.DoubleSided = true;
        highlightMaterial.AlphaMode = AlphaMode.Opaque;
        _highlightMaterial = highlightMaterial;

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

        Material vabRoomMaterial = Material.Dielectric(new float3(0.58f, 0.60f, 0.63f), 0.92f);
        vabRoomMaterial.DoubleSided = true;
        _vabRoomMaterial = vabRoomMaterial;

        // 竖栏/信息框预览用自发光（Unlit）材质：固定的相机空间棚灯，不受房间灯与镜头视角影响。
        Material backdrop = Material.Dielectric(new float3(0.028f, 0.034f, 0.048f), 1.0f);
        backdrop.Unlit = true;
        backdrop.DoubleSided = true;
        _vabIconBackdropMaterial = backdrop;
        Material iconFallback = Material.Dielectric(new float3(0.70f, 0.74f, 0.80f), 1.0f);
        iconFallback.Unlit = true;
        iconFallback.DoubleSided = true;
        _vabIconFallbackMaterial = iconFallback;
        _vabRoomMesh = _renderer.AddMesh(BuildVabRoomMesh());
        _vabIconBackdropMesh = _renderer.AddMesh(BuildVabIconBackdropMesh());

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
    public void RegisterBodies(
        StarSystem system,
        IReadOnlyDictionary<string, TerrainSurface> surfaces,
        IReadOnlyDictionary<string, int>? cloudWeatherTextures = null)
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

            // A body with a sea also gets a water surface at sea level (elevation zero on the terrain map):
            // the same radius the terrain shell is built around, plus the ocean mask channel of its texture set.
            if (surface.HasSea)
            {
                int maskTexture = -1;
                int heightTexture = -1;
                if (_bodyTextures is not null && _bodyTextures.TryGetValue(body.Id, out BodyTextureIndices indices))
                {
                    maskTexture = indices.Surface;
                    heightTexture = indices.Height;
                }
                float metresPerRaw = surface.SeaLevel > 1e-6 ? (float)(surface.SeaDepth / surface.SeaLevel) : 0f;
                _waterBodies[body.Id] = new WaterBody(
                    (float)surface.MeanRadius,
                    maskTexture,
                    heightTexture,
                    (float)surface.SeaLevel,
                    metresPerRaw);
            }

            // Volumetric cloud deck for bodies whose CloudProfile is enabled and whose weather map made it into
            // the texture table. Airless / unconfigured bodies (CloudProfile.None) never register and never submit.
            if (body.Clouds.Enabled &&
                cloudWeatherTextures is not null &&
                cloudWeatherTextures.TryGetValue(body.Id, out int weatherSlot))
            {
                _cloudBodies[body.Id] = new CloudBody((float)surface.MeanRadius, weatherSlot, body.Clouds);
            }

            // Aurora shell for bodies whose AuroraProfile is enabled (airless / unconfigured bodies never register).
            if (body.Aurora.Enabled)
            {
                _auroraBodies[body.Id] = new AuroraBody((float)surface.MeanRadius, body.Aurora, body.Clouds);
            }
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
    ///     Uploads a vessel's part geometry once, keyed by <paramref name="vesselId" /> so several
    ///     vessels can share the scene. Parts with a loaded glTF model (keyed by
    ///     <see cref="PartDefinition.Id" />) draw the model's sub-meshes and materials; the rest keep the
    ///     procedural cylinder authored around the stack origin (bottom, +Y up).
    /// </summary>
    public void RegisterVessel(
        string vesselId,
        VesselAssembly assembly,
        IReadOnlyDictionary<string, PartModel>? partModels = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vesselId);
        ArgumentNullException.ThrowIfNull(assembly);

        CoreMesh[] parts = assembly.BuildMeshes(segments: 28);

        // 部件数与每个模型的子网格数都不设硬上限：按实际载具算需要的绘制对象容量并扩容。
        // 每帧一个零件只画一个 LOD 层级，容量按各层级里最多的绘制对象数算。
        int neededObjects = MaxBodies + MaxTerrainPatches + 16;
        for (int i = 0; i < parts.Length; i++)
        {
            PartInstance instance = assembly.Parts[i];
            neededObjects += partModels is not null
                             && partModels.TryGetValue(instance.Definition.Id, out PartModel? model)
                             && model.Levels.Length > 0
                ? MaxObjectsPerLevel(model)
                : 1;
        }

        EnsureObjectCapacity(neededObjects);

        // 同 Id 重注册（从 VAB LAUNCH 替换当前控制的载具）：先回收旧网格，避免每次发射漏一批句柄。
        if (_vessels.TryGetValue(vesselId, out VesselVisual? existing))
        {
            ReleaseVesselMeshes(existing);
            _vessels.Remove(vesselId);
        }

        var visual = new VesselVisual(vesselId, parts.Length)
        {
            PartVisuals = new PartLodVisual?[parts.Length],
            PartOffsetArray = new float3[parts.Length],
            PartLocalMatrices = new float4x4[parts.Length],
            PartLodLevels = new int[parts.Length],
        };

        if (_engineGlowHandle < 0)
            _engineGlowHandle = _renderer.AddMesh(BuildEngineGlowMesh());

        for (int i = 0; i < parts.Length; i++)
        {
            PartInstance instance = assembly.Parts[i];
            visual.PartMeshes[i] = -1;
            // 飞行渲染与 VAB 一致：带姿态的部件按自己的基础点 + 姿态旋转摆放（glTF 走 PartLocalMatrices，
            // 无模型的程序化网格已在 VesselAssembly.BuildMeshes 里旋转过）。
            Quat partOrientation = instance.EffectiveOrientation;
            Double3 partAxis = partOrientation.Rotate(Double3.UnitY);
            Double3 partBasePoint = instance.Position - (partAxis * (instance.Definition.Length * 0.5));
            var partBase = new float3((float)partBasePoint.X, (float)partBasePoint.Y, (float)partBasePoint.Z);
            visual.PartOffsetArray[i] = partBase;
            Double3 partForward = partOrientation.Rotate(Double3.UnitZ);
            visual.PartLocalMatrices[i] = ModelMatrix(partBase, 1f,
                new float3((float)partAxis.X, (float)partAxis.Y, (float)partAxis.Z),
                new float3((float)partForward.X, (float)partForward.Y, (float)partForward.Z));
            visual.PartVisuals[i] = null;
            visual.PartLodLevels[i] = -1;

            if (partModels is not null
                && partModels.TryGetValue(instance.Definition.Id, out PartModel? model)
                && model.Levels.Length > 0)
            {
                // 每级 LOD 的子网格各上传一次并长期持有；AddVessel 按相机距离选一级来画。
                var levels = new PartSubmesh[model.Levels.Length][];
                for (int level = 0; level < levels.Length; level++)
                {
                    GltfContent content = model.Levels[level];
                    var submeshes = new PartSubmesh[content.Objects.Length];
                    for (int j = 0; j < submeshes.Length; j++)
                    {
                        SceneObject item = content.Objects[j];
                        RenderMesh mesh = content.Meshes[item.MeshIndex];
                        submeshes[j] = new PartSubmesh(_renderer.AddMesh(mesh), item.Material, item.Model);
                    }

                    levels[level] = submeshes;
                }

                visual.PartVisuals[i] = new PartLodVisual(levels, model.Center);
                continue;
            }

            visual.PartMeshes[i] = _renderer.AddMesh(ToRenderMesh($"part:{vesselId}:{i}", parts[i]));
        }

        visual.Length = (float)assembly.Length;
        visual.PartMeshCount = parts.Length;

        // Real assembly envelope (bounding box + true max radial extent incl. side offsets) and the per-part
        // low-poly plasma proxy built from the parts' own diameters / lengths / stack offsets.
        ComputeVesselEnvelope(assembly, visual);
        visual.PlasmaProxyHandle = _renderer.AddMesh(BuildPlasmaProxyMesh(vesselId, assembly, visual));
        _vessels[vesselId] = visual;
    }

    /// <summary>注销一艘载具并归还它的网格句柄。</summary>
    public void UnregisterVessel(string vesselId)
    {
        if (!_vessels.TryGetValue(vesselId, out VesselVisual? visual))
            return;

        ReleaseVesselMeshes(visual);
        _vessels.Remove(vesselId);
    }

    /// <summary>把一艘载具占用过的网格句柄还给渲染器（真实释放在下一帧边界等过 fence 之后）。</summary>
    private void ReleaseVesselMeshes(VesselVisual visual)
    {
        for (int i = 0; i < visual.PartMeshCount; i++)
        {
            if (visual.PartVisuals[i] is { } lodVisual)
            {
                foreach (PartSubmesh[] level in lodVisual.Levels)
                    foreach (PartSubmesh submesh in level)
                        _renderer.RemoveMesh(submesh.Handle);
                visual.PartVisuals[i] = null;
            }
            else if (visual.PartMeshes[i] >= 0)
            {
                _renderer.RemoveMesh(visual.PartMeshes[i]);
                visual.PartMeshes[i] = -1;
            }
        }

        if (visual.PlasmaProxyHandle >= 0)
        {
            _renderer.RemoveMesh(visual.PlasmaProxyHandle);
            visual.PlasmaProxyHandle = -1;
        }

        visual.PartMeshCount = 0;
    }

    private static int MaxObjectsPerLevel(PartModel model)
    {
        int max = 1;
        foreach (GltfContent content in model.Levels)
        {
            if (content.Objects.Length > max)
                max = content.Objects.Length;
        }

        return max;
    }

    /// <summary>
    ///     保证本帧绘制对象数组至少能放 <paramref name="needed" /> 项。数组在第一次溢出时扩容到需求量的 2 倍，
    ///     并把新数组重新挂到场景上——渲染器每帧按 <c>Scene.Objects</c> 读取，不需要重建场景。
    /// </summary>
    private void EnsureObjectCapacity(int needed)
    {
        if (needed <= _objects.Length)
            return;

        int capacity = Math.Max(needed, _objects.Length * 2);
        var grown = new SceneObject[capacity];
        Array.Copy(_objects, grown, _objectCount);
        _objects = grown;
        _scene.Objects = grown;
    }

    /// <summary>
    ///     Builds the shape-adaptive plasma proxy: one coarse truncated-cone shell per assembly part, placed at
    ///     its real stack offset (and lateral X/Z offset). Separate parts stay separate islands, so side boosters
    ///     and parallel columns keep their own silhouettes and the gaps between them are not bridged by a
    ///     rotation body. Vertex colour stores the part's radius normalised by the largest part radius, which
    ///     the plasma shaders use to scale envelope lift / sheath thickness with local hull size.
    /// </summary>
    private RenderMesh BuildPlasmaProxyMesh(string vesselId, VesselAssembly assembly, VesselVisual visual)
    {
        IReadOnlyList<PartInstance> parts = assembly.Parts;
        float maxPartRadius = 0.05f;
        for (var i = 0; i < parts.Count; i++)
        {
            PartDefinition d = parts[i].Definition;
            maxPartRadius = MathF.Max(maxPartRadius, (float)Math.Max(d.Diameter, d.TopDiameter) * 0.5f);
        }

        var vertices = new List<RenderVertex>(parts.Count * ((ProxySegments * 2) + ((ProxySegments + 1) * 2)));
        var indices = new List<uint>(parts.Count * ((ProxySegments * 6) + (ProxySegments * 6)));
        var points = new List<float3>(parts.Count * (ProxySegments * 2));

        for (var i = 0; i < parts.Count; i++)
        {
            PartInstance instance = parts[i];
            PartDefinition d = instance.Definition;
            float bottomRadius = MathF.Max((float)d.Diameter * 0.5f, 0.02f);
            float topRadius = MathF.Max((float)d.TopDiameter * 0.5f, 0.02f);
            float length = MathF.Max((float)d.Length, 0.05f);
            float ox = (float)instance.OffsetX;
            float oy = (float)instance.BaseOffset;
            float oz = (float)instance.OffsetZ;
            float weight = Math.Clamp(MathF.Max(bottomRadius, topRadius) / maxPartRadius, 0.15f, 1f);
            var color = new float3(weight, weight, weight);
            float slope = (bottomRadius - topRadius) / length;

            uint baseIndex = (uint)vertices.Count;
            // Side wall: bottom ring then top ring, one outward normal per angular segment.
            for (var k = 0; k < ProxySegments; k++)
            {
                float theta = (float)k / ProxySegments * MathF.Tau;
                float ct = MathF.Cos(theta);
                float st = MathF.Sin(theta);
                var normal = float3.Normalize(new float3(ct, slope, st));
                var uv = new float2((float)k / ProxySegments, 0f);
                var p = new float3(ox + (bottomRadius * ct), oy, oz + (bottomRadius * st));
                vertices.Add(new RenderVertex(p, normal, uv, RenderVertex.DefaultTangent, color));
                points.Add(p);
            }

            for (var k = 0; k < ProxySegments; k++)
            {
                float theta = (float)k / ProxySegments * MathF.Tau;
                float ct = MathF.Cos(theta);
                float st = MathF.Sin(theta);
                var normal = float3.Normalize(new float3(ct, slope, st));
                var uv = new float2((float)k / ProxySegments, 1f);
                var p = new float3(ox + (topRadius * ct), oy + length, oz + (topRadius * st));
                vertices.Add(new RenderVertex(p, normal, uv, RenderVertex.DefaultTangent, color));
                points.Add(p);
            }

            uint bottomBase = baseIndex;
            uint topBase = baseIndex + ProxySegments;
            for (var k = 0; k < ProxySegments; k++)
            {
                uint k1 = (uint)((k + 1) % ProxySegments);
                uint b0 = bottomBase + (uint)k;
                uint b1 = bottomBase + k1;
                uint t0 = topBase + (uint)k;
                uint t1 = topBase + k1;
                // Outward-facing side quads (viewed from outside, counter-clockwise).
                indices.Add(b0);
                indices.Add(b1);
                indices.Add(t0);
                indices.Add(b1);
                indices.Add(t1);
                indices.Add(t0);
            }

            // End caps: their rim vertices give the airstream pass a closed silhouette and a windward-facing cap.
            AddProxyCap(vertices, indices, points, new float3(ox, oy, oz), bottomRadius, -1f, color);
            AddProxyCap(vertices, indices, points, new float3(ox, oy + length, oz), topRadius, 1f, color);
        }

        visual.ProxyPoints = points.ToArray();
        return new RenderMesh($"plasma:proxy:{vesselId}", vertices.ToArray(), indices.ToArray());
    }

    private static void AddProxyCap(
        List<RenderVertex> vertices,
        List<uint> indices,
        List<float3> points,
        float3 center,
        float radius,
        float normalSign,
        float3 color)
    {
        var normal = new float3(0f, normalSign, 0f);
        uint centerIndex = (uint)vertices.Count;
        vertices.Add(new RenderVertex(center, normal, new float2(0.5f, 0.5f), RenderVertex.DefaultTangent, color));
        uint rimBase = (uint)vertices.Count;
        for (var k = 0; k < ProxySegments; k++)
        {
            float theta = (float)k / ProxySegments * MathF.Tau;
            float ct = MathF.Cos(theta);
            float st = MathF.Sin(theta);
            var p = new float3(center.X + (radius * ct), center.Y, center.Z + (radius * st));
            vertices.Add(new RenderVertex(p, normal, new float2((float)k / ProxySegments, 0.5f), RenderVertex.DefaultTangent, color));
            points.Add(p);
        }

        for (var k = 0; k < ProxySegments; k++)
        {
            uint a = rimBase + (uint)k;
            uint b = rimBase + (uint)((k + 1) % ProxySegments);
            if (normalSign < 0f)
            {
                indices.Add(centerIndex);
                indices.Add(b);
                indices.Add(a);
            }
            else
            {
                indices.Add(centerIndex);
                indices.Add(a);
                indices.Add(b);
            }
        }
    }

    /// <summary>
    ///     Measures the assembly's real local bounding box (lateral part offsets included) and the true maximum
    ///     distance of any part from the ship axis (part centre offset + its radius). These drive the plasma
    ///     envelope scale, streak length and airstream-map sizing instead of the single-part MaxRadius.
    /// </summary>
    private static void ComputeVesselEnvelope(VesselAssembly assembly, VesselVisual visual)
    {
        IReadOnlyList<PartInstance> parts = assembly.Parts;
        float minX = float.PositiveInfinity;
        float minY = float.PositiveInfinity;
        float minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity;
        float maxY = float.NegativeInfinity;
        float maxZ = float.NegativeInfinity;
        float maxRadius = 0.1f;

        for (var i = 0; i < parts.Count; i++)
        {
            PartInstance instance = parts[i];
            PartDefinition d = instance.Definition;
            float radius = MathF.Max((float)Math.Max(d.Diameter, d.TopDiameter) * 0.5f, 0.05f);
            float ox = (float)instance.OffsetX;
            float oy = (float)instance.BaseOffset;
            float oz = (float)instance.OffsetZ;
            float top = oy + (float)d.Length;
            minX = MathF.Min(minX, ox - radius);
            maxX = MathF.Max(maxX, ox + radius);
            minZ = MathF.Min(minZ, oz - radius);
            maxZ = MathF.Max(maxZ, oz + radius);
            minY = MathF.Min(minY, oy);
            maxY = MathF.Max(maxY, top);
            maxRadius = MathF.Max(maxRadius, MathF.Sqrt((ox * ox) + (oz * oz)) + radius);
        }

        if (!float.IsFinite(minX) || !float.IsFinite(maxX))
        {
            minX = minZ = 0f;
            maxX = maxZ = 0.5f;
            minY = 0f;
            maxY = MathF.Max(visual.Length, 0.5f);
        }

        visual.LocalMin = new float3(minX, minY, minZ);
        visual.LocalMax = new float3(maxX, maxY, maxZ);
        visual.HullRadius = maxRadius;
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
        _scene.VerificationMask = VerificationLayer.All;

        _scene.Camera = new Camera
        {
            Position = default,
            Target = ToLocalDir(camera.Forward),
            Up = ToLocalDir(camera.Up),
            FieldOfView = (float)fovY,
            Near = (float)near,
            Far = (float)far,
        };

        // The map view keeps the old flat chart clear colour (SkyMode.None) and draws its star field as lines,
        // but still feeds the planet's atmosphere (SetSkyFromAltitude / SetSkyUp / SetEclipseOccluder) so the
        // atmosphere pass gives the planet its haze and limb glow and the ocean / cloud passes get aerial
        // perspective. The flight view draws the procedural sky pass instead (star field + sun disc) with the
        // same parameters.
        _scene.Sky = flightView ? SkyMode.Atmosphere : SkyMode.None;
        _scene.SkyAltitude = 0.0f;
        _scene.SkyDensityScale = 0.0f;
        _scene.Background = flightView ? float3.Zero : LineOverlay.ToLinear(ClearColor);
        _scene.EclipseSphere = default;
        _scene.ShadowCenter = default;
        _spaceShadowActive = false;
        // The outer cascades only run around the vessel (flight view); BeginFrame runs before AddVessel, which
        // re-enables them below (far radius 0 leaves the single near cascade).
        _scene.ShadowRadiusFar = 0.0f;

        // Restore the flight scene's lighting/exposure after a VAB frame (BeginVabFrame overrides them).
        _scene.Lights = _lights;
        _scene.Exposure = SceneExposure;
        _scene.Ambient = new float3(SceneAmbient, SceneAmbient * 1.1f, SceneAmbient * 1.6f);
        _scene.ShadowStrength = ShadowStrength;
        _scene.PointShadowEnabled = false;
        _scene.PlanarReflectionEnabled = false;
        _scene.ReflectionProbeEnabled = false;
        _scene.ScreenSpaceReflectionEnabled = false;

        _scene.ObjectCount = 0;
        _scene.LineCount = 0;
        _scene.PlumeCount = 0;
        _scene.ParticleCount = 0;
        _scene.PlasmaCount = 0;
        foreach (VesselVisual vesselVisual in _vessels.Values)
            vesselVisual.PlasmaGroup = 0;
        _scene.WaterSurfaceCount = 0;
        _scene.WaterDisturbanceCount = 0;
        _scene.WaterTime = 0.0f;
        _waterSurfaceCount = 0;
        _scene.CloudVolumeCount = 0;
        _cloudVolumeCount = 0;
        _scene.AuroraVolumeCount = 0;
        _auroraVolumeCount = 0;
    }

    // ── VAB（载具装配车间） ─────────────────────────────────────────────────

    /// <summary>
    ///     注册 VAB 竖栏可放置的零件网格（与飞行器装配体的堆叠注册分开，可按任意顺序摆到场景里）。
    ///     有 glTF 模型就用模型子网格；缺失或 <c>--no-models</c> 时退回程序化圆柱。
    /// </summary>
    public void RegisterVabParts(
        IReadOnlyList<PartDefinition> parts,
        IReadOnlyDictionary<string, PartModel>? partModels = null)
    {
        ArgumentNullException.ThrowIfNull(parts);

        _vabPartVisuals.Clear();
        _vabIconVisuals.Clear();
        _vabPartMeshes.Clear();

        foreach (PartDefinition part in parts)
        {
            // VAB 里摆件/看图标始终用 LOD0（装配需要全细节）；距离 LOD 只用于飞行中的火箭。
            if (partModels is not null
                && partModels.TryGetValue(part.Id, out PartModel? partModel)
                && partModel.Lod0.Objects.Length > 0)
            {
                GltfContent model = partModel.Lod0;
                var submeshes = new PartSubmesh[model.Objects.Length];
                var iconSubmeshes = new PartSubmesh[model.Objects.Length];
                for (int j = 0; j < submeshes.Length; j++)
                {
                    SceneObject item = model.Objects[j];
                    RenderMesh mesh = model.Meshes[item.MeshIndex];
                    int handle = _renderer.AddMesh(mesh);

                    // 竖栏图标用 Unlit 预览材质（固定棚灯、不随镜头/房间灯变化）：同一套模型网格与贴图。
                    Material iconMaterial = item.Material;
                    iconMaterial.Unlit = true;
                    submeshes[j] = new PartSubmesh(handle, iconMaterial, item.Model);
                    iconSubmeshes[j] = new PartSubmesh(handle, iconMaterial, item.Model);
                }

                _vabPartVisuals[part.Id] = new PartVisual(submeshes);
                _vabIconVisuals[part.Id] = new PartVisual(iconSubmeshes);
                continue;
            }

            CoreMesh fallback = ProceduralMesh.Cylinder(
                (float)(part.Diameter * 0.5),
                (float)(part.TopDiameter * 0.5),
                (float)part.Length,
                28,
                part.Color);
            _vabPartMeshes[part.Id] = _renderer.AddMesh(ToRenderMesh($"vab:{part.Id}", fallback));
        }
    }

    /// <summary>
    ///     注册 VAB 室内场景模型（glTF 已按共享纹理表加载，材质里的贴图下标已是渲染器纹理表下标）。
    ///     每个材质对象上传为一个网格，原样保留模型里的 Y-up 顶点（房间原点 = 地面中心）。
    /// </summary>
    public void RegisterVabInterior(GltfContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        _vabInterior.Clear();
        foreach (SceneObject item in content.Objects)
        {
            RenderMesh mesh = content.Meshes[item.MeshIndex];
            int handle = _renderer.AddMesh(mesh);
            _vabInterior.Add(new PartSubmesh(handle, item.Material, item.Model));
        }

        Log.Info($"[vab] 室内场景模型：{_vabInterior.Count} 个材质绘制对象");
    }

    // ── 航天中心（室外场地：4 套综合设施 + 共用通讯站 / 指挥中心 / 路网） ─────────────────────────
    private readonly Dictionary<string, PartSubmesh[]> _spaceModules = new(StringComparer.Ordinal);
    private SpacePlacement[] _spacePlacements = [];

    // 航天中心在视距内时接管太阳阴影：级联中心放在相机附近（夹在场地范围里），远级联半径放大到
    // 3600 m，让 VAB / 发射塔 / 厂房都落在有阴影的级联里。AddSpaceCenter 先算好，AddVessel 结束时再应用
    // （AddVessel 会把阴影拉回火箭），保证最终以场地为准。
    private bool _spaceShadowActive;
    private float3 _spaceShadowCenter;
    private const float SpaceShadowFarRadius = 3600f;

    private void ApplySpaceShadowIfActive()
    {
        if (!_spaceShadowActive)
            return;
        _scene.ShadowCenter = _spaceShadowCenter;
        _scene.ShadowRadiusFar = SpaceShadowFarRadius;
    }

    private readonly record struct SpacePlacement(
        PartSubmesh[] Submeshes, Double3 OffsetBody, Double3 BasisX, Double3 BasisY, Double3 BasisZ);

    /// <summary>
    ///     注册航天中心模块（按模块名：forecourt / vab / crawlerway / crawler / pad / hab / runway /
    ///     roads / comm / command）。每个 glTF 对象上传为一个网格；摆位取
    ///     <see cref="TSP.Core.World.SpaceCenterSite.Modules" />（体固连系，原点 = 默认地面落点）。
    /// </summary>
    public void RegisterSpaceCenter(IReadOnlyDictionary<string, GltfContent> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        _spaceModules.Clear();

        int totalObjects = 0;
        foreach ((string name, GltfContent content) in modules)
        {
            var subs = new PartSubmesh[content.Objects.Length];
            for (int i = 0; i < subs.Length; i++)
            {
                SceneObject item = content.Objects[i];
                RenderMesh mesh = content.Meshes[item.MeshIndex];
                subs[i] = new PartSubmesh(_renderer.AddMesh(mesh), item.Material, item.Model);
            }

            _spaceModules[name] = subs;
            totalObjects += subs.Length;
        }

        // 预计算每个摆位在体固连系里的偏移与三轴。glTF 局部轴（Blender Z-up 导出为 Y-up）：
        // 局部 +X = 场地东向、+Y = 天顶、+Z = −北向；偏航角绕天顶旋转。
        Double3 up = TSP.Core.World.SpaceCenterSite.AnchorDirection;
        (Double3 rawEast, Double3 rawNorth) = TSP.Core.Terrain.TerrainSurface.TangentBasis(up);
        // 场地自身再绕天顶转一个固定偏航角（见 SpaceCenterSite.SiteFrameYawRadians）：布局的 +Y 轴沿默认视线方向。
        double frameYaw = TSP.Core.World.SpaceCenterSite.SiteFrameYawRadians;
        double fc = Math.Cos(frameYaw);
        double fs = Math.Sin(frameYaw);
        Double3 east = (rawEast * fc) - (rawNorth * fs);
        Double3 north = (rawEast * fs) + (rawNorth * fc);
        var list = new List<SpacePlacement>();
        foreach (TSP.Core.World.SpaceCenterSite.SiteModule module in TSP.Core.World.SpaceCenterSite.Modules)
        {
            if (!_spaceModules.TryGetValue(module.Module, out PartSubmesh[]? subs) || subs.Length == 0)
                continue;

            double rad = module.YawDegrees * Math.PI / 180.0;
            double c = Math.Cos(rad);
            double s = Math.Sin(rad);
            list.Add(new SpacePlacement(
                subs,
                (east * module.X) + (north * module.Y),
                (east * c) + (north * s),
                up,
                (east * s) - (north * c)));
        }

        _spacePlacements = list.ToArray();
        Log.Info($"[space-center] 航天中心模型：{_spaceModules.Count} 个模块、{totalObjects} 个材质绘制对象、" +
                 $"{_spacePlacements.Length} 个摆位");
    }

    /// <summary>
    ///     排队航天中心（Tulth 体固连固定位置：tr = t0，随行星一起自转）。只在飞行视图、地形天体是 Tulth、
    ///     且相机离场地中心 45 km 以内时调用；起源 = 默认地面落点（<see cref="TSP.Core.World.SpaceCenterSite.AnchorDirection" />）。
    /// </summary>
    public void AddSpaceCenter(Double3 planetCenter, Double3 eye, double siteRadius)
    {
        if (_spacePlacements.Length == 0)
            return;

        // 渲染帧 = 地形天体的体固连系：天体中心先转成相机相对，体固连偏移再直接相加（双精度先加后收窄）。
        double3 centerLocal = CameraRelative.ToLocalDouble(
            new double3(planetCenter.X, planetCenter.Y, planetCenter.Z),
            new double3(eye.X, eye.Y, eye.Z),
            _frameRotation);
        Double3 unit = TSP.Core.World.SpaceCenterSite.AnchorDirection;
        double ox = centerLocal.X + (unit.X * siteRadius);
        double oy = centerLocal.Y + (unit.Y * siteRadius);
        double oz = centerLocal.Z + (unit.Z * siteRadius);
        if ((ox * ox) + (oy * oy) + (oz * oz) > 45_000.0 * 45_000.0)
            return;

        // 阴影：只在相机确实在场地附近（水平 6 km 内）时接管。级联中心追随**视线在场地地面上的落点**
        // （视线与地面平面求交，最多离相机地面投影 1500 m，避免看向地平线时中心飞走；仰视/与地面平行时
        // 退回相机地面投影）——近处几级始终罩住画面中心正在看的火箭/建筑（最近级联 1.2 cm/texel 就在
        // 眼点/火箭脚下），3600 m 远级联覆盖全场。以前把中心夹在离场地原点 1100 m 的圆内：站在 2/3 号
        // 发射台、跑道、厂房或训练中心时，近三级都不在脚下，地面阴影只能落到最粗的 3600 m 级联
        // （3.5 m/texel），看起来就是"在地面却用了远处低细节的阴影"。
        {
            double frameYaw = TSP.Core.World.SpaceCenterSite.SiteFrameYawRadians;
            double fc = Math.Cos(frameYaw);
            double fs = Math.Sin(frameYaw);
            // 与 RegisterSpaceCenter 相同的场地三轴（场地 +X 东、+Y 北、+Z 天顶）。
            (Double3 rawEast, Double3 rawNorth) = TSP.Core.Terrain.TerrainSurface.TangentBasis(unit);
            Double3 eastAxis = (rawEast * fc) - (rawNorth * fs);
            Double3 northAxis = (rawEast * fs) + (rawNorth * fc);
            double camX = -((ox * eastAxis.X) + (oy * eastAxis.Y) + (oz * eastAxis.Z));
            double camY = -((ox * northAxis.X) + (oy * northAxis.Y) + (oz * northAxis.Z));
            if ((camX * camX) + (camY * camY) <= 6_000.0 * 6_000.0)
            {
                double focusX = camX;
                double focusY = camY;
                float3 view = _scene.Camera.Target;
                double viewUp = (view.X * unit.X) + (view.Y * unit.Y) + (view.Z * unit.Z);
                double anchorUp = (ox * unit.X) + (oy * unit.Y) + (oz * unit.Z); // (场地原点 − 眼点)·天顶
                if (viewUp < -0.02 && anchorUp < 0.0)
                {
                    double tHit = anchorUp / viewUp;
                    double hitX = view.X * tHit;
                    double hitY = view.Y * tHit;
                    double hitZ = view.Z * tHit;
                    focusX = ((hitX - ox) * eastAxis.X) + ((hitY - oy) * eastAxis.Y) + ((hitZ - oz) * eastAxis.Z);
                    focusY = ((hitX - ox) * northAxis.X) + ((hitY - oy) * northAxis.Y) + ((hitZ - oz) * northAxis.Z);
                }

                // 落点离脚下的距离封顶 1500 m：贴地斜看远方时近级联仍留在附近，不会跟着地平线跑掉。
                double dx = focusX - camX;
                double dy = focusY - camY;
                double focusOffset = Math.Sqrt((dx * dx) + (dy * dy));
                if (focusOffset > 1_500.0)
                {
                    double k = 1_500.0 / focusOffset;
                    focusX = camX + (dx * k);
                    focusY = camY + (dy * k);
                }

                _spaceShadowCenter = new float3(
                    (float)(ox + (eastAxis.X * focusX) + (northAxis.X * focusY) + (unit.X * 20.0)),
                    (float)(oy + (eastAxis.Y * focusX) + (northAxis.Y * focusY) + (unit.Y * 20.0)),
                    (float)(oz + (eastAxis.Z * focusX) + (northAxis.Z * focusY) + (unit.Z * 20.0)));
                _spaceShadowActive = true;
            }
            else
            {
                _spaceShadowActive = false;
            }
        }

        int needed = _objectCount;
        foreach (SpacePlacement placement in _spacePlacements)
            needed += placement.Submeshes.Length;
        EnsureObjectCapacity(needed);

        foreach (SpacePlacement placement in _spacePlacements)
        {
            var basis = new float4x4(
                (float)placement.BasisX.X, (float)placement.BasisX.Y, (float)placement.BasisX.Z, 0f,
                (float)placement.BasisY.X, (float)placement.BasisY.Y, (float)placement.BasisY.Z, 0f,
                (float)placement.BasisZ.X, (float)placement.BasisZ.Y, (float)placement.BasisZ.Z, 0f,
                (float)(ox + placement.OffsetBody.X), (float)(oy + placement.OffsetBody.Y),
                (float)(oz + placement.OffsetBody.Z), 1f);
            foreach (PartSubmesh sub in placement.Submeshes)
            {
                if (_objectCount >= _objects.Length)
                    return;
                AddObject(sub.Handle, sub.Material, sub.Transform * basis);
            }
        }

        ApplySpaceShadowIfActive();
    }

    /// <summary>VAB 帧开始：重置提取计数并切到室内场景（无天空、无太阳阴影、室内点光）。</summary>
    public void BeginVabFrame(in ViewerCamera camera, double fovY, double near, double far)
    {
        _objectCount = 0;
        _lines.Reset();
        _frameRotation = 0.0;
        _scene.VerificationMask = VerificationLayer.All;

        _scene.Camera = new Camera
        {
            Position = default,
            Target = ToLocalDir(camera.Forward),
            Up = ToLocalDir(camera.Up),
            FieldOfView = (float)fovY,
            Near = (float)near,
            Far = (float)far,
        };

        _scene.Sky = SkyMode.None;
        _scene.SkyAltitude = 0f;
        _scene.SkyDensityScale = 0f;
        _scene.Background = new float3(0.015f, 0.017f, 0.022f);
        _scene.EclipseSphere = default;
        _scene.ShadowCenter = default;
        _scene.ShadowRadiusFar = 0f;
        _scene.ShadowStrength = 0f;
        _spaceShadowActive = false;
        _scene.PointShadowEnabled = false;
        _scene.PlanarReflectionEnabled = false;
        _scene.ReflectionProbeEnabled = false;
        _scene.ScreenSpaceReflectionEnabled = false;

        // 没有方向光 = 不渲染太阳级联阴影、IBL 昼夜因子自动乘 0；室内亮度来自环境光 + 上面的室内点光。
        _scene.Lights = _vabLights;
        _scene.Exposure = VabExposure;
        _scene.Ambient = new float3(VabAmbient, VabAmbient, VabAmbient);

        _scene.ObjectCount = 0;
        _scene.LineCount = 0;
        _scene.PlumeCount = 0;
        _scene.ParticleCount = 0;
        _scene.PlasmaCount = 0;
        _scene.WaterSurfaceCount = 0;
        _scene.WaterTime = 0.0f;
        _waterSurfaceCount = 0;
        _scene.CloudVolumeCount = 0;
        _cloudVolumeCount = 0;
        _scene.AuroraVolumeCount = 0;
        _auroraVolumeCount = 0;
    }

    /// <summary>排队 VAB 房间（建模室内场景，或缺失时的 96×72×135 m 无贴图盒子）并设置室内点光；坐标相对相机。</summary>
    public void AddVabRoom(Double3 eye)
    {
        // 高空主灯（顶灯/龙门吊/上层看台）与中层两侧补光（墙面）。
        _vabLights[0] = Light.Point(ToLocal(new Double3(0.0, 104.0, 0.0), eye),
            new float3(1.0f, 0.95f, 0.88f), 16000f, 360f);
        _vabLights[1] = Light.Point(ToLocal(new Double3(-24.0, 48.0, 20.0), eye),
            new float3(0.88f, 0.93f, 1.0f), 5200f, 240f);
        _vabLights[2] = Light.Point(ToLocal(new Double3(24.0, 48.0, -20.0), eye),
            new float3(1.0f, 0.94f, 0.86f), 5200f, 240f);
        // 低位补光：让混凝土地面与划线、地面道具在默认镜头俯视时也有亮度（地面反照率低，靠高空灯照不亮）。
        _vabLights[3] = Light.Point(ToLocal(new Double3(0.0, 20.0, 0.0), eye),
            new float3(1.0f, 0.95f, 0.88f), 4200f, 150f);
        _vabLights[4] = Light.Point(ToLocal(new Double3(-32.0, 26.0, 12.0), eye),
            new float3(0.90f, 0.94f, 1.0f), 3200f, 140f);
        _vabLights[5] = Light.Point(ToLocal(new Double3(32.0, 26.0, -12.0), eye),
            new float3(1.0f, 0.94f, 0.86f), 3200f, 140f);
        // 保留槽 [6]/[7] 恒为零强度（图标已改 Unlit 材质，不再需要相机随身补光灯）。
        // 注意必须用 Point 类型的零强度灯：default(Light) 的 Type 是 Directional，会被渲染器当成
        // 太阳方向光去做级联阴影（零方向归一化直接除零）。
        _vabLights[6] = Light.Point(default, default, 0f, 1f);
        _vabLights[7] = Light.Point(default, default, 0f, 1f);

        float4x4 roomModel = ModelMatrix(ToLocal(Double3.Zero, eye), 1f, float3.UnitY, float3.UnitZ);

        // 有室内模型就画模型（墙、地、顶都带贴图）；模型缺失时退回旧的 6 面白盒房间。
        if (_vabInterior.Count > 0)
        {
            foreach (PartSubmesh part in _vabInterior)
            {
                if (_objectCount >= _objects.Length) return;
                AddObject(part.Handle, part.Material, part.Transform * roomModel);
            }

            return;
        }

        AddObject(_vabRoomMesh, _vabRoomMaterial, roomModel);
    }

    /// <summary>
    /// 排队一个 VAB 部件（<paramref name="baseWorld"/> 是部件局部底面中心；<paramref name="orientation"/> 为姿态，
    /// Identity 时部件轴 +Y 竖直向上，绕 X/Z 旋转后模型跟着倾斜）。
    /// </summary>
    public void AddVabPart(string partId, Double3 baseWorld, Double3 eye, bool highlighted = false,
        Quat orientation = default)
    {
        Quat rotation = orientation.LengthSquared > 1e-12 ? orientation.Normalized : Quat.Identity;
        float3 up = ToLocalDir(rotation.Rotate(Double3.UnitY));
        float3 forward = ToLocalDir(rotation.Rotate(Double3.UnitZ));
        if (up.Z * up.Z + up.X * up.X + up.Y * up.Y < 0.5f)
        {
            up = float3.UnitY;
            forward = float3.UnitZ;
        }

        float4x4 model = ModelMatrix(ToLocal(baseWorld, eye), 1f, up, forward);

        if (_vabPartVisuals.TryGetValue(partId, out PartVisual? visual))
        {
            foreach (PartSubmesh submesh in visual.Submeshes)
            {
                if (_objectCount >= _objects.Length) return;
                AddObject(submesh.Handle, highlighted ? _highlightMaterial : submesh.Material,
                    submesh.Transform * model);
            }

            return;
        }

        if (_vabPartMeshes.TryGetValue(partId, out int handle) && _objectCount < _objects.Length)
            AddObject(handle, highlighted ? _highlightMaterial : _partMaterial, model);
    }

    /// <summary>VAB 预览：画自动级间段罩（内部空心的薄壁圆柱，底面中心在 baseWorld）。</summary>
    public void AddVabInterstage(Double3 baseWorld, double outerRadius, double innerRadius, double length, Double3 eye)
    {
        var key = (
            (int)Math.Round(outerRadius * 100.0),
            (int)Math.Round(innerRadius * 100.0),
            (int)Math.Round(length * 100.0));
        if (key.Item1 <= 0 || key.Item2 <= 0 || key.Item2 >= key.Item1 || key.Item3 <= 0)
            return;

        if (!_vabInterstageMeshes.TryGetValue(key, out int handle))
        {
            CoreMesh mesh = ProceduralMesh.HollowCylinder(
                key.Item1 / 100f,
                key.Item2 / 100f,
                key.Item3 / 100f,
                28,
                new Float3(0.34f, 0.36f, 0.40f));
            handle = _renderer.AddMesh(ToRenderMesh($"vab:interstage:{key.Item1}:{key.Item2}:{key.Item3}", mesh));
            _vabInterstageMeshes[key] = handle;
        }

        if (_objectCount >= _objects.Length) return;
        float4x4 model = ModelMatrix(ToLocal(baseWorld, eye), 1f, float3.UnitY, float3.UnitZ);
        AddObject(handle, _partMaterial, model);
    }

    /// <summary>一个竖栏图标槽位（屏幕像素：图标框中心与宽高，y 向下）；由 <c>VabUi.ItemIconRect</c> 得来。</summary>
    public readonly record struct VabIconSlot(string PartId, float CenterX, float CenterY, float Width, float Height);

    /// <summary>
    ///     在 VAB 场景里画出左侧竖栏的零件图标：直接用零件的 3D 模型（与车间里放的是同一套网格/材质），
    ///     放到相机前方固定深度的相机空间位置，屏幕投影正好落在竖栏给图标留出的透明框里。
    ///     同时放一块暗色底板垫在模型后面，避免透明框里透出房间；图标材质是 Unlit，亮度不随镜头/房间灯变。
    /// </summary>
    public void AddVabSidebarIcons(
        in ViewerCamera camera,
        double fovY,
        int width,
        int height,
        ReadOnlySpan<VabIconSlot> slots)
    {
        if (slots.Length == 0 || width <= 0 || height <= 0) return;

        const float depth = 0.9f;
        const float backdropDepth = 1.06f;
        const float fill = 0.82f;

        float tanHalf = (float)Math.Tan(fovY * 0.5);
        float aspect = width / (float)height;
        float perPixelPerMeter = (2f * tanHalf) / height;

        for (int i = 0; i < slots.Length; i++)
        {
            VabIconSlot slot = slots[i];
            if (PartCatalog.Find(slot.PartId) is not { } part) continue;

            float ndcX = ((slot.CenterX / width) * 2f) - 1f;
            float ndcY = ((slot.CenterY / height) * 2f) - 1f;

            // ── 底板：比图标格略大 2 px，盖住房间边缘 ──
            float backX = ndcX * aspect * tanHalf * backdropDepth;
            float backY = -ndcY * tanHalf * backdropDepth;
            float backW = (slot.Width + 2f) * perPixelPerMeter * backdropDepth;
            float backH = (slot.Height + 2f) * perPixelPerMeter * backdropDepth;
            Double3 backCenterWorld = CameraSpaceToWorld(camera, backX, backY, backdropDepth);
            float4x4 backModel = float4x4.CreateScale(backW, backH, 1f) * ModelMatrix(
                ToLocal(backCenterWorld, camera.Eye), 1f,
                ToLocalDir(camera.Up), ToLocalDir(camera.Forward));
            if (_objectCount < _objects.Length)
                AddObject(_vabIconBackdropMesh, _vabIconBackdropMaterial, backModel);

            // ── 模型：按槽位大小自适应缩放，中心落在槽位中心 ──
            float xCam = ndcX * aspect * tanHalf * depth;
            float yCam = -ndcY * tanHalf * depth;

            float modelDiameter = (float)Math.Max(part.Diameter, part.TopDiameter);
            float boxHWorld = slot.Height * perPixelPerMeter * depth;
            float boxWWorld = slot.Width * perPixelPerMeter * depth;
            float scale = MathF.Min(
                boxHWorld * fill / (float)part.Length,
                boxWWorld * fill / modelDiameter);
            if (scale <= 1e-6f) continue;

            Double3 centerWorld = CameraSpaceToWorld(camera, xCam, yCam, depth);

            // 稍微俯视 + 绕模型竖轴侧转，露出一点立体感（正对着看圆柱就是个矩形）。
            const double tilt = 0.16;
            const double spin = 0.62;
            Double3 upWorld = ((camera.Up * Math.Cos(tilt)) + (camera.Forward * Math.Sin(tilt))).Normalized;
            Double3 forwardWorld = (camera.Forward * Math.Cos(spin)) + (camera.Right * Math.Sin(spin));

            Double3 baseWorld = centerWorld - (upWorld * (scale * part.Length * 0.5));
            float4x4 model = ModelMatrix(
                ToLocal(baseWorld, camera.Eye),
                scale,
                ToLocalDir(upWorld),
                ToLocalDir(forwardWorld));

            if (_vabIconVisuals.TryGetValue(part.Id, out PartVisual? visual))
            {
                foreach (PartSubmesh submesh in visual.Submeshes)
                {
                    if (_objectCount >= _objects.Length) return;
                    AddObject(submesh.Handle, submesh.Material, submesh.Transform * model);
                }
            }
            else if (_vabPartMeshes.TryGetValue(part.Id, out int handle) && _objectCount < _objects.Length)
            {
                AddObject(handle, _vabIconFallbackMaterial, model);
            }
        }
    }

    private static Double3 CameraSpaceToWorld(in ViewerCamera camera, double x, double y, double z) =>
        camera.Eye + (camera.Right * x) + (camera.Up * y) + (camera.Forward * z);

    /// <summary>竖栏图标背后的单位方片（局部 XY 平面，[-0.5,0.5]²），深色顶点色。</summary>
    private static RenderMesh BuildVabIconBackdropMesh()
    {
        float3 normal = new(0f, 0f, -1f);
        float3 color = new(0.012f, 0.016f, 0.024f);

        var vertices = new[]
        {
            new RenderVertex(new float3(-0.5f, -0.5f, 0f), normal, default, RenderVertex.DefaultTangent, color),
            new RenderVertex(new float3(0.5f, -0.5f, 0f), normal, default, RenderVertex.DefaultTangent, color),
            new RenderVertex(new float3(0.5f, 0.5f, 0f), normal, default, RenderVertex.DefaultTangent, color),
            new RenderVertex(new float3(-0.5f, 0.5f, 0f), normal, default, RenderVertex.DefaultTangent, color),
        };
        uint[] indices = [0, 1, 2, 0, 2, 3];
        return new RenderMesh("vab-icon-backdrop", vertices, indices);
    }

    /// <summary>
    ///     构建 VAB 房间网格：地面 / 四壁 / 天花板六个四边形，法线朝房间内部，顶点色区分面。
    ///     不依赖贴图；材质是纯白粗糙介质，颜色全部来自顶点色与灯光。
    /// </summary>
    private static RenderMesh BuildVabRoomMesh()
    {
        float halfWidth = (float)VabRoom.HalfWidth;
        float halfDepth = (float)VabRoom.HalfDepth;
        float height = (float)VabRoom.Height;

        var vertices = new List<RenderVertex>(24);
        var indices = new List<uint>(36);

        void AddQuad(float3 a, float3 b, float3 c, float3 d, float3 normal, float3 color)
        {
            uint baseIndex = (uint)vertices.Count;
            vertices.Add(new RenderVertex(a, normal, default, RenderVertex.DefaultTangent, color));
            vertices.Add(new RenderVertex(b, normal, default, RenderVertex.DefaultTangent, color));
            vertices.Add(new RenderVertex(c, normal, default, RenderVertex.DefaultTangent, color));
            vertices.Add(new RenderVertex(d, normal, default, RenderVertex.DefaultTangent, color));
            indices.Add(baseIndex);
            indices.Add(baseIndex + 1);
            indices.Add(baseIndex + 2);
            indices.Add(baseIndex);
            indices.Add(baseIndex + 2);
            indices.Add(baseIndex + 3);
        }

        float3 up = new(0f, 1f, 0f);
        float3 down = new(0f, -1f, 0f);
        float3 floorColor = new(0.36f, 0.39f, 0.44f);
        float3 wallColor = new(0.50f, 0.53f, 0.58f);
        float3 sideWallColor = new(0.43f, 0.46f, 0.51f);
        float3 ceilingColor = new(0.38f, 0.41f, 0.46f);

        // 地面 y=0（法线 +Y）
        AddQuad(
            new float3(-halfWidth, 0f, -halfDepth),
            new float3(-halfWidth, 0f, halfDepth),
            new float3(halfWidth, 0f, halfDepth),
            new float3(halfWidth, 0f, -halfDepth),
            up, floorColor);

        // 天花板 y=H（法线 −Y）
        AddQuad(
            new float3(-halfWidth, height, -halfDepth),
            new float3(halfWidth, height, -halfDepth),
            new float3(halfWidth, height, halfDepth),
            new float3(-halfWidth, height, halfDepth),
            down, ceilingColor);

        // 前后墙 z = ∓halfDepth（法线朝内）
        AddQuad(
            new float3(-halfWidth, 0f, -halfDepth),
            new float3(halfWidth, 0f, -halfDepth),
            new float3(halfWidth, height, -halfDepth),
            new float3(-halfWidth, height, -halfDepth),
            new float3(0f, 0f, 1f), wallColor);

        AddQuad(
            new float3(halfWidth, 0f, halfDepth),
            new float3(-halfWidth, 0f, halfDepth),
            new float3(-halfWidth, height, halfDepth),
            new float3(halfWidth, height, halfDepth),
            new float3(0f, 0f, -1f), wallColor);

        // 左右墙 x = ±halfWidth（法线朝内）
        AddQuad(
            new float3(-halfWidth, 0f, -halfDepth),
            new float3(-halfWidth, height, -halfDepth),
            new float3(-halfWidth, height, halfDepth),
            new float3(-halfWidth, 0f, halfDepth),
            new float3(1f, 0f, 0f), sideWallColor);

        AddQuad(
            new float3(halfWidth, 0f, -halfDepth),
            new float3(halfWidth, 0f, halfDepth),
            new float3(halfWidth, height, halfDepth),
            new float3(halfWidth, height, -halfDepth),
            new float3(-1f, 0f, 0f), sideWallColor);

        return new RenderMesh("vab-room", vertices.ToArray(), indices.ToArray());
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

        AddObject(mesh.Handle, material, SpunModelMatrix(ToLocal(worldCenter, eye), mesh.Scale, rotationAngle - _frameRotation), layer: VerificationLayer.Terrain);
    }

    /// <summary>
    ///     Queues the sea surface of one celestial body: a sphere at sea level (<see cref="WaterBody.Radius" />,
    ///     the terrain's mean radius). Bodies without a sea are ignored.
    ///     <paramref name="useMask" /> selects how the water is trimmed: the depth buffer (near flight view, where
    ///     the terrain shell draws the sea floor) or the terrain ocean mask (far / map view, where the inflated
    ///     body sphere hides the sea sphere from the depth test).
    /// </summary>
    public void AddWaterSurface(
        string bodyId, Double3 worldCenter, Double3 eye, double bodyRotation, bool useMask, float timeSeconds)
    {
        if (!_waterBodies.TryGetValue(bodyId, out WaterBody water))
            return;
        if (_waterSurfaceCount >= Scene.MaxWaterSurfaces || _waterSurfaceCount >= _scene.WaterSurfaces.Length)
            return;

        _scene.WaterTime = timeSeconds;
        // Split the eye→centre offset in double before narrowing: the centre is ~2.9e6 m away, so a plain
        // float3 would quantise the sea level to 0.25 m and wreck the near-view waterline test. Use the same
        // rotated camera-relative frame as every other render-space position (terrain / vessels).
        var centerRelative = CameraRelative.ToLocalDouble(
            new double3(worldCenter.X, worldCenter.Y, worldCenter.Z),
            new double3(eye.X, eye.Y, eye.Z),
            _frameRotation);
        var centerHi = new float3((float)centerRelative.X, (float)centerRelative.Y, (float)centerRelative.Z);
        var centerLo = new float3(
            (float)(centerRelative.X - (double)centerHi.X),
            (float)(centerRelative.Y - (double)centerHi.Y),
            (float)(centerRelative.Z - (double)centerHi.Z));
        Double3 radialWorld = (eye - worldCenter).Normalized;
        Double3 seaPoint = worldCenter + (radialWorld * water.Radius);
        double3 anchorRelative = CameraRelative.ToLocalDouble(
            new double3(seaPoint.X, seaPoint.Y, seaPoint.Z),
            new double3(eye.X, eye.Y, eye.Z),
            _frameRotation);
        // Body-fixed planet-centred position of the same sea point (double). The ocean wave field lives on the
        // body's equirectangular chart (metres: R·longitude, R·latitude): it has a fixed, camera-independent
        // frame, is locally isotropic at the equator and is smooth everywhere away from the poles/antimeridian.
        // Its anchor coordinates are split into float hi + lo so the shader's noise fields keep millimetre
        // continuity while the phases themselves are evaluated from CPU-computed base phases.
        double gx = anchorRelative.X - centerRelative.X;
        double gy = anchorRelative.Y - centerRelative.Y;
        double gz = anchorRelative.Z - centerRelative.Z;
        // The render frame may be rotated relative to the spinning body (map view renders with frameRotation = 0):
        // rotate the planet-centred offset into the body-fixed frame before taking longitude/latitude, otherwise
        // the wave chart (and the shader's body-fixed map lookups) slide against the geography as the planet turns.
        double bodyRot = bodyRotation - _frameRotation;
        double bodyRotCos = Math.Cos(bodyRot);
        double bodyRotSin = Math.Sin(bodyRot);
        double bx = (bodyRotCos * gx) - (bodyRotSin * gz);
        double bz = (bodyRotSin * gx) + (bodyRotCos * gz);
        double gLength = Math.Sqrt((bx * bx) + (gy * gy) + (bz * bz));
        double latitude = Math.Asin(Math.Clamp(gy / Math.Max(gLength, 1.0), -1.0, 1.0));
        double longitude = Math.Atan2(bz, bx);
        double qAnchorX = water.Radius * longitude;
        double qAnchorZ = water.Radius * latitude;
        float qaHiX = (float)qAnchorX, qaHiZ = (float)qAnchorZ;
        // Far / map view draws the inflated body sphere as the opaque background (AddBody), which sits above
        // sea level and hides the sea from the depth test. The analytic ocean pass needs that sphere's radius to
        // tell foreground objects (a vessel over the sea) apart from the planet in the scene depth buffer.
        float occluderRadius = _bodyMeshes.TryGetValue(bodyId, out BodyMesh bodySphere) ? bodySphere.Scale : 0f;
        _scene.WaterSurfaces[_waterSurfaceCount++] = new WaterSurface
        {
            Center = centerHi,
            CenterLo = centerLo,
            Anchor = new float3((float)anchorRelative.X, (float)anchorRelative.Y, (float)anchorRelative.Z),
            GroundHi = new float3(qaHiX, qaHiZ, 0f),
            GroundLo = new float3((float)(qAnchorX - qaHiX), (float)(qAnchorZ - qaHiZ), 0f),
            Radius = water.Radius,
            OccluderRadius = occluderRadius,
            // Deep-water dispersion: an ~85 m swell with a coherent dominant wave (moderate choppy sea, crests
            // ~2-3 m peak); the smaller wave octaves follow in the shader.
            WaveScale = 85.0f,
            WaveAmplitude = 0.48f,
            WaveSpeed = 1.0f,
            WindDirection = new float2(0.82f, 0.57f),
            // Water body scatter colour (linear): deep navy-teal, lit by the live sun in the shader.
            DeepColor = new float3(0.012f, 0.075f, 0.19f),
            // Per-metre absorption: red goes first (~30 m), then green (~110 m), blue lingers (~400 m), so
            // shallow shelves read turquoise over the grey sea floor and deep basins settle to navy.
            Absorption = new float3(0.34f, 0.06f, 0.025f),
            MaskTexture = water.MaskTexture,
            HeightTexture = water.HeightTexture,
            SeaLevel = water.SeaLevel,
            MetresPerRaw = water.MetresPerRaw,
            UseMask = useMask ? 1.0f : 0.0f,
            FoamStrength = 0.55f,
            BodyRotation = (float)bodyRot,
        };
    }

    private static float Fract01(double value) => (float)(value - Math.Floor(value));

    /// <summary>
    ///     Queues the volumetric cloud deck of one celestial body (bodies without an enabled CloudProfile or a
    ///     registered weather map are ignored silently). Wind drift and radial shape-evolution phases are computed
    ///     in double and wrapped to integer tile periods, so the wrap is visually seamless; the body-fixed frame
    ///     keeps the deck attached to the ground while the planet spins.
    /// </summary>
    public void AddCloudVolume(
        string bodyId,
        Double3 worldCenter,
        Double3 eye,
        double frameRotation,
        double bodyRotation,
        double now,
        bool flightView)
    {
        if (!_cloudBodies.TryGetValue(bodyId, out CloudBody cloud))
            return;
        if (_cloudVolumeCount >= Scene.MaxCloudVolumes || _cloudVolumeCount >= _scene.CloudVolumes.Length)
            return;

        Double3 toCenter = worldCenter - eye;
        double distance = toCenter.Length;
        float3 centerDir = ToLocalDir(toCenter.Normalized);
        float altitude = (float)Math.Max(distance - cloud.Radius, 0.0);
        float bodyRotationLocal = (float)(bodyRotation - frameRotation);

        double thickness = cloud.TopAltitude - cloud.BottomAltitude;
        // Cross-dissolve band: analytic deck weight = fade, volumetric march weight = 1 - fade. The band sits at
        // 0.55..1.35 x farAltitude (≈ 87..215 km on Tulth) — above the 86 km atmosphere top — so anywhere you can
        // still be inside the atmosphere with clouds below (including the 76 km reentry start) the volumetric
        // march owns the deck; the analytic weather-map deck only takes over from orbit / the map view, where its
        // low-frequency blobs (cells 30-300 km) read as soft deck rather than blurry smears.
        double farAltitude = Math.Max(160000.0, (_lowQuality ? 16.0 : 30.0) * thickness);
        float fade = (float)Math.Clamp((altitude - (0.55 * farAltitude)) / (0.80 * farAltitude), 0.0, 1.0);
        if (!flightView)
            fade = 1.0f;
        bool analytic = fade > 0.5f;

        double shapeInv = 1.0 / Math.Max(cloud.ShapeTiling, 1.0);
        double detailInv = 1.0 / Math.Max(cloud.DetailTiling, 1.0);
        double windX = cloud.WindEast;
        double windZ = cloud.WindNorth;

        float3 centerDirValue = centerDir;
        float occluderRadius = _bodyMeshes.TryGetValue(bodyId, out BodyMesh bodyMesh) ? bodyMesh.Scale : 0f;

        _scene.CloudVolumes[_cloudVolumeCount++] = new CloudVolume
        {
            CenterDir = centerDirValue,
            PlanetUp = new float3(-centerDirValue.X, -centerDirValue.Y, -centerDirValue.Z),
            Radius = cloud.Radius,
            Altitude = altitude,
            OccluderRadius = occluderRadius,
            BodyRotation = bodyRotationLocal,
            BottomAltitude = cloud.BottomAltitude,
            TopAltitude = cloud.TopAltitude,
            WeatherTexture = cloud.WeatherTexture,
            Coverage = cloud.Coverage,
            Erosion = cloud.Erosion,
            AnvilBias = cloud.AnvilBias,
            WeatherOffset = new float2(Fract01(-(windX * now) / (Math.PI * 2.0 * cloud.Radius)), 0f),
            ShapeOffset = new float3(Fract01(windX * now * shapeInv), 0f, Fract01(windZ * now * shapeInv)),
            DetailOffset = new float3(Fract01(windX * now * detailInv), 0f, Fract01(windZ * now * detailInv)),
            ShapeEvolution = cloud.EvolutionEnabled ? Fract01(cloud.EvolutionSpeed * now * shapeInv) : 0f,
            DetailEvolution = cloud.EvolutionEnabled ? Fract01(cloud.DetailEvolutionSpeed * now * detailInv) : 0f,
            Albedo = cloud.Albedo,
            AmbientTint = cloud.AmbientTint,
            Density = cloud.Density,
            ShapeTiling = cloud.ShapeTiling,
            DetailTiling = cloud.DetailTiling,
            ForwardScatter = cloud.ForwardScatter,
            BackScatter = cloud.BackScatter,
            MultiScatter = cloud.MultiScatter,
            MaxMarchDistance = 0f,
            FarAltitude = (float)farAltitude,
            Mode = analytic ? 1 : 0,
            Fade = fade,
        };
    }

    /// <summary>
    ///     Queues the aurora shell of one celestial body (bodies without an enabled AuroraProfile are ignored
    ///     silently). The geomagnetic basis is body-fixed; the shader rotates sample directions into the body frame
    ///     with BodyRotation. Storm intensity comes from the deterministic schedule unless overridden; the phase
    ///     values are absolute noise-cell phases computed in double from the wall clock (never wrapped, because
    ///     the shader noise is procedural and not tile-periodic). Layer selects where the composite runs:
    ///     0 when the camera is under the body's cloud top (aurora behind clouds), 1 otherwise.
    /// </summary>
    public void AddAuroraVolume(
        string bodyId,
        Double3 worldCenter,
        Double3 eye,
        double frameRotation,
        double bodyRotation,
        double now,
        bool flightView,
        double? activityOverride = null)
    {
        if (!_auroraBodies.TryGetValue(bodyId, out AuroraBody aurora))
            return;
        if (_auroraVolumeCount >= Scene.MaxAuroraVolumes || _auroraVolumeCount >= _scene.AuroraVolumes.Length)
            return;

        Double3 toCenter = worldCenter - eye;
        double distance = toCenter.Length;
        float3 centerDir = ToLocalDir(toCenter.Normalized);
        float altitude = (float)Math.Max(distance - aurora.Radius, 0.0);
        float bodyRotationLocal = (float)(bodyRotation - frameRotation);

        AuroraProfile profile = aurora.Profile;
        double activity = Math.Clamp(activityOverride ?? AuroraActivity.Evaluate(now, profile), 0.0, 1.0);
        float top = (float)(profile.TopAltitude + ((profile.StormTopAltitude - profile.TopAltitude) * activity));
        float ovalLatitude = (float)(profile.OvalLatitude - (profile.StormEquatorwardShift * activity));
        float ovalHalfWidth = (float)(profile.OvalHalfWidth * (1.0 + (profile.StormWiden * activity)));
        float arc2Fade = (float)AuroraActivity.ArcFade(profile.Arc2Threshold, activity);
        float arc3Fade = (float)AuroraActivity.ArcFade(profile.Arc3Threshold, activity);

        // Body-fixed geomagnetic basis (the shader rotates sample directions into the body frame first).
        (Double3 north, Double3 east, Double3 forward) = AuroraGeometry.MagneticBasisBody(profile);

        int layer = aurora.HasClouds && altitude < aurora.CloudTopAltitude ? 0 : 1;

        _scene.AuroraVolumes[_auroraVolumeCount++] = new AuroraVolume
        {
            CenterDir = centerDir,
            PlanetUp = new float3(-centerDir.X, -centerDir.Y, -centerDir.Z),
            Radius = aurora.Radius,
            Altitude = altitude,
            MagNorth = new float3((float)north.X, (float)north.Y, (float)north.Z),
            MagEast = new float3((float)east.X, (float)east.Y, (float)east.Z),
            MagForward = new float3((float)forward.X, (float)forward.Y, (float)forward.Z),
            BodyRotation = bodyRotationLocal,
            BottomAltitude = (float)profile.BottomAltitude,
            TopAltitude = top,
            AnimPhase = (float)(now * profile.AnimSpeed),
            FastPhase = (float)(now * profile.FastAnimSpeed),
            OvalLatitude = ovalLatitude,
            OvalHalfWidth = ovalHalfWidth,
            FoldStrength = (float)profile.FoldStrength,
            Seed = profile.Seed,
            Activity = (float)activity,
            Brightness = (float)profile.Brightness,
            DaylightFade = (float)profile.DaylightFade,
            ColorLow = new float3(profile.ColorLow.X, profile.ColorLow.Y, profile.ColorLow.Z),
            ColorMid = new float3(profile.ColorMid.X, profile.ColorMid.Y, profile.ColorMid.Z),
            ColorHigh = new float3(profile.ColorHigh.X, profile.ColorHigh.Y, profile.ColorHigh.Z),
            Arc2Fade = arc2Fade,
            Arc3Fade = arc3Fade,
            WidthVariance = (float)profile.WidthVariance,
            TopSpread = (float)profile.TopSpread,
            HeightVariance = (float)profile.HeightVariance,
            BottomSoftness = (float)profile.BottomSoftness,
            RayScale = (float)profile.RayScale,
            RayThreshold = (float)profile.RayThreshold,
            RayGain = (float)profile.RayGain,
            RayTaper = (float)profile.RayTaper,
            Layer = layer,
        };
    }

    /// <summary>最近一次 <see cref="AddVessel" />（primary 船）实际用高亮材质绘制的部件下标；-1 = 无。</summary>
    public int LastHighlightedPart { get; private set; } = -1;

    /// <summary>
    ///     Queues one vessel (keyed by <paramref name="vesselId" />). <paramref name="shipAxis" /> is the
    ///     body +Y (thrust axis) and <paramref name="rollAxis" /> the body +Z, both in world space.
    ///     Only the <paramref name="primary" /> (controlled) vessel drives the shadow cascades.
    ///     <paramref name="highlightedPart" /> is the part index drawn with the highlight material (-1 = none);
    ///     contains the vessel's own part index (assembly index), matching <see cref="TSP.Core.Parts.VesselAssembly.Parts" />.
    /// </summary>
    public void AddVessel(string vesselId, Double3 baseWorld, Double3 eye, Double3 shipAxis, Double3 rollAxis,
        ReadOnlySpan<double> partTemperatures = default, bool primary = true, int highlightedPart = -1)
    {
        if (!_vessels.TryGetValue(vesselId, out VesselVisual? vessel))
            return;

        float4x4 model = ModelMatrix(ToLocal(baseWorld, eye), 1.0f, ToLocalDir(shipAxis), ToLocalDir(rollAxis));

        // Shadow cascades follow the rocket, not the eye: baseWorld is the stack bottom and the ship's midpoint
        // sits half its length up the thrust axis. Everything in the vessel is opaque and casts.
        if (primary)
        {
            Double3 shadowWorld = baseWorld + (shipAxis * (vessel.Length * 0.5));
            _scene.ShadowCenter = ToLocal(shadowWorld, eye);
            _scene.ShadowRadiusFar = ShadowRadiusFar;
            LastHighlightedPart = highlightedPart;
        }

        int plasmaGroup = vessel.PlasmaGroup;
        for (int i = 0; i < vessel.PartMeshCount; i++)
        {
            if (vessel.PartVisuals[i] is { } lod)
            {
                float4x4 placement = vessel.PartLocalMatrices[i] * model;
                float partHeat = i < partTemperatures.Length ? (float)partTemperatures[i] : 0f;

                // 相机在渲染空间原点；零件中心跟着 placement 变换得到相机相对位置，按距离选 LOD 档位。
                float3 center = TransformPoint(placement, lod.Center);
                float distance = MathF.Sqrt((center.X * center.X) + (center.Y * center.Y) + (center.Z * center.Z));
                int previousLevel = vessel.PartLodLevels[i];
                int level = PartLodPolicy.Select(previousLevel, distance, lod.Levels.Length);
                vessel.PartLodLevels[i] = level;
                if (level != previousLevel)
                {
                    Log.Info(
                        $"[lod] {vesselId} part[{i}] {vessel.PartOffsetArray[i].Y:F1} m: " +
                        $"{(previousLevel < 0 ? "初始" : $"LOD{previousLevel}")} → LOD{level}（距离 {distance:F1} m）"
                    );
                }

                bool highlighted = i == highlightedPart;
                foreach (PartSubmesh submesh in lod.Levels[level])
                {
                    if (_objectCount >= _objects.Length)
                        return;

                    AddObject(submesh.Handle, highlighted ? _highlightMaterial : submesh.Material,
                        submesh.Transform * placement, surfaceTemperatureK: highlighted ? 0f : partHeat,
                        plasmaGroup: plasmaGroup);
                }
            }
            else if (vessel.PartMeshes[i] >= 0 && _objectCount < _objects.Length)
            {
                bool highlighted = i == highlightedPart;
                AddObject(vessel.PartMeshes[i], highlighted ? _highlightMaterial : _partMaterial, model,
                    surfaceTemperatureK: highlighted ? 0f : i < partTemperatures.Length ? (float)partTemperatures[i] : 0f,
                    plasmaGroup: plasmaGroup);
            }
        }

        // Coarse stack proxy for the geometry-shader streak pass (see SceneObject.PlasmaProxy).
        if (vessel.PlasmaProxyHandle >= 0 && _objectCount < _objects.Length)
            AddObject(vessel.PlasmaProxyHandle, _partMaterial, model, plasmaGroup: plasmaGroup, plasmaProxy: true);

        // 航天中心在视距内时以场地阴影为准（AddSpaceCenter 在本帧更早调用、已算好中心）。
        ApplySpaceShadowIfActive();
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
    ///     entry strength is negligible, so the passes (airstream depth map + glow + sheath/streaks) cost nothing
    ///     in vacuum or at rest. Assigns this vessel a 1-based plasma group so every vessel is drawn only against
    ///     its own airstream map layer (assigned before <see cref="AddVessel" /> in the frame).
    /// </summary>
    public void SetReentryPlasma(Vessel vessel, Double3 baseWorld, Double3 shipAxis, Double3 rollAxis, Double3 eye)
    {
        ReentryThermalState thermal = vessel.Thermal;
        if (thermal.EntryStrength < 0.004)
            return;

        AirData air = vessel.AirData;
        double speed = air.RelativeAirVelocity.Length;
        if (!air.Valid || speed < 1.0)
            return;

        if (_scene.PlasmaCount >= Scene.MaxPlasmas)
            return;
        if (!_vessels.TryGetValue(vessel.Id, out VesselVisual? vesselVisual))
            return;

        double rollLength = rollAxis.Length;
        if (rollLength < 1.0e-6)
            rollAxis = Math.Abs(shipAxis.Y) < 0.9 ? Double3.UnitZ : Double3.UnitX;
        float4x4 model = ModelMatrix(
            ToLocal(baseWorld, eye),
            1f,
            ToLocalDir(shipAxis),
            ToLocalDir(rollAxis)
        );
        float3 localCenter = (vesselVisual.LocalMin + vesselVisual.LocalMax) * 0.5f;
        float3 centerLocal = TransformPoint(model, localCenter);
        float3 windRender = ToLocalDir(air.RelativeAirVelocity / speed);

        // Project the real proxy hull points on the wind plane / axis (same basis as AirstreamBasis in the
        // shader): the orthographic map and depth range adapt to the craft's actual silhouette every frame.
        float3 helper = MathF.Abs(windRender.Y) < 0.98f ? float3.UnitY : float3.UnitX;
        float3 e1 = float3.Normalize(float3.Cross(windRender, helper));
        float3 e2 = float3.Cross(windRender, e1);
        float extent = 0.15f;
        float reach = 0.15f;
        float3[] points = vesselVisual.ProxyPoints;
        if (points.Length == 0)
        {
            extent = MathF.Max(vesselVisual.HullRadius, vesselVisual.Length * 0.5f) + 0.5f;
            reach = extent;
        }
        else
        {
            foreach (float3 p in points)
            {
                float3 wp = TransformPoint(model, p);
                float3 rel = wp - centerLocal;
                extent = MathF.Max(extent, MathF.Max(MathF.Abs(float3.Dot(rel, e1)), MathF.Abs(float3.Dot(rel, e2))));
                reach = MathF.Max(reach, MathF.Abs(float3.Dot(rel, windRender)));
            }

            extent = (extent * 1.12f) + 0.15f;
            reach = (reach * 1.06f) + 0.15f;
        }

        vesselVisual.PlasmaGroup = _scene.PlasmaCount + 1;
        _scene.Plasmas[_scene.PlasmaCount++] = new PlasmaInstance
        {
            Position = centerLocal,
            Wind = windRender,
            ShipAxis = ToLocalDir(shipAxis.Normalized),
            ShipRadius = MathF.Max(vesselVisual.HullRadius, 0.1f),
            ShipHalfLength = MathF.Max((vesselVisual.LocalMax.Y - vesselVisual.LocalMin.Y) * 0.5f, 0.1f),
            AirstreamExtent = extent,
            AirstreamReach = reach,
            EntryStrength = (float)thermal.EntryStrength,
            FxState = (float)thermal.FxState,
            ShockTemperatureK = (float)thermal.ShockTemperatureK,
            Mach = (float)air.Mach,
            Speed = (float)speed,
            AngleOfAttackDeg = (float)thermal.AngleOfAttackDeg,
            Seed = 0.37f,
        };
    }

    /// <summary>One glTF-backed VAB part/icon: the sub-mesh handles, materials and node transforms uploaded once.</summary>
    private sealed class PartVisual(PartSubmesh[] submeshes)
    {
        public PartSubmesh[] Submeshes { get; } = submeshes;
    }

    /// <summary>One vessel part's sub-meshes at every loaded LOD level (finest → coarsest) plus its local centre.</summary>
    private sealed class PartLodVisual(PartSubmesh[][] levels, float3 center)
    {
        public PartSubmesh[][] Levels { get; } = levels;

        public float3 Center { get; } = center;
    }

    /// <summary>一艘船的渲染侧状态：上传的零件网格/偏移、LOD 记忆、等离子 proxy 与发动机点火计时。</summary>
    private sealed class VesselVisual
    {
        public VesselVisual(string id, int partCount)
        {
            Id = id;
            PartMeshes = new int[partCount];
            PartVisuals = new PartLodVisual?[partCount];
            PartOffsetArray = new float3[partCount];
            PartLodLevels = new int[partCount];
        }

        public string Id { get; }
        public int[] PartMeshes { get; }
        public PartLodVisual?[] PartVisuals { get; set; }
        public float3[] PartOffsetArray { get; set; }
        public float4x4[] PartLocalMatrices { get; set; } = [];
        public int[] PartLodLevels { get; set; }
        public int PartMeshCount;
        public int PlasmaProxyHandle = -1;
        public int PlasmaGroup;
        public float Length;
        public float3 LocalMin;
        public float3 LocalMax;
        public float3[] ProxyPoints = [];
        public float HullRadius = 1f;

        /// <summary>Wall-clock time (plumeTime seconds) the current burn started, or negative when idle.</summary>
        public float BurnStartTime = -1.0f;
        public bool WasBurning;
    }

    private readonly record struct PartSubmesh(int Handle, Material Material, float4x4 Transform);

    /// <summary>Row-vector transform: <c>p * m</c> (matches the renderer's vertex transform).</summary>
    private static float3 TransformPoint(float4x4 m, float3 p) =>
        new(
            (p.X * m.X.X) + (p.Y * m.Y.X) + (p.Z * m.Z.X) + m.W.X,
            (p.X * m.X.Y) + (p.Y * m.Y.Y) + (p.Z * m.Z.Y) + m.W.Y,
            (p.X * m.X.Z) + (p.Y * m.Y.Z) + (p.Z * m.Z.Z) + m.W.Z
        );

    /// <summary>
    ///     Queues one visible terrain patch and keeps the renderer's mesh for it up to date.
    ///     <paramref name="rebuild" /> is the patch cache verdict: false means the cached vertices are unchanged, so
    ///     the handle already holds the right geometry and only the draw entry has to be appended.
    ///     <paramref name="anchor" /> is the patch anchor in planet-centred double metres (TerrainPatchMesh.AnchorFor);
    ///     <paramref name="vertices" /> carry positions relative to that anchor (metres, float32).
    /// </summary>
    /// <summary>该地形块当前是否已有网格句柄（缓存命中路径必须先有句柄，否则需要重建顶点）。</summary>
    public bool HasTerrainPatch(string bodyId, in TerrainQuad leaf) =>
        _patches.ContainsKey(new PatchId(bodyId, TerrainPatchCache.KeyOf(leaf)));

    public void AddTerrainPatch(
        string bodyId,
        in TerrainQuad leaf,
        TerrainSurface surface,
        Double3 planetCenter,
        Double3 eye,
        ReadOnlySpan<CoreVertex> vertices,
        bool rebuild,
        double rotationAngle,
        Double3 anchor)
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
        Double3 patchAnchor = anchor;

        if (_patches.TryGetValue(id, out PatchSlot slot))
        {
            handle = slot.Handle;

            if (rebuild)
            {
                ConvertTerrainVertices(vertices, anchor, scale, textured);
                _renderer.UpdateMesh(handle, _patchMesh);
            }
            else
            {
                // 缓存命中：调用方没重建顶点，也没算锚点（省掉每帧一次高度采样）；沿用槽里记录的值。
                patchAnchor = slot.Anchor;
            }
        }
        else
        {
            ConvertTerrainVertices(vertices, anchor, scale, textured);
            handle = _renderer.AddMesh(_patchMesh);
        }

        _patches[id] = new PatchSlot(handle, patchAnchor, _frame);

        Material material = textured ? _terrainMaterials[bodyId] : _terrainMaterial;

        // 关键：顶点以 patch 锚点为原点（局部小量），模型矩阵的平移也是"相机→锚点"的小量，
        // 且整体在**渲染帧**（飞行视图 = 当前地形天体的体固连系）里算：相机/船在地面上不动时，
        // 每一帧的 double 结果完全相同，float 模型矩阵不再随自转每帧重新舍入 → 贴图不再微抖。
        double modelRotation = rotationAngle - _frameRotation;
        Double3 rotatedAnchor = RotateY(patchAnchor, modelRotation);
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
        double rx = patchAnchor.X / scale;
        double ry = patchAnchor.Y / scale;
        double rz = patchAnchor.Z / scale;
        float hx = (float)rx, hy = (float)ry, hz = (float)rz;
        var originHi = new float3(hx, hy, hz);
        var originLo = new float3((float)(rx - hx), (float)(ry - hy), (float)(rz - hz));
        AddObject(handle, material, SpunModelMatrix(translation, scale, modelRotation), originHi, originLo, layer: VerificationLayer.Terrain);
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

        VesselVisual? vesselVisual = null;
        _vessels.TryGetValue(vessel.Id, out vesselVisual);
        if (vesselVisual is null)
            return;

        // 实际油门：手动点火看 Control.Throttle，节点点火恒为满推力（与 Vessel 物理同一口径）。
        float throttle = (float)Math.Clamp(vessel.EffectiveThrottle, 0.0, 1.0);

        // A negative ignition time means "already running"; the light-up transient is driven from the wall clock
        // from the moment a burn starts, so the in-game engine lights with the same 0.25 s ramp and ignition flash
        // the smoke tests verify instead of popping straight to the steady plume.
        bool burning = throttle > 1.0e-4f;
        if (burning)
        {
            if (!vesselVisual.WasBurning || vesselVisual.BurnStartTime < 0.0f)
                vesselVisual.BurnStartTime = plumeTime;
        }
        else
        {
            vesselVisual.BurnStartTime = -1.0f;
        }

        vesselVisual.WasBurning = burning;
        EngineIgnitionState ignition = burning
            ? EngineIgnition.Evaluate(plumeTime - vesselVisual.BurnStartTime)
            : new EngineIgnitionState(0.0f, 0.0f, 0.0f, 0.0f);

        // The rocket physics wants the ambient pressure, which is the density exponential above the reference
        // sphere rather than the clearance over the local terrain below the ship. Scale by the body's surface
        // atmosphere: an airless body (Tunar) has zero ambient pressure at every altitude, so its plume cannot
        // pick up the sea-level contraction/expansion curve just because the altitude happens to be low.
        float atmosphereDensity = Math.Clamp(atmosphereDensityScale, 0.0f, 1.0f);
        float ambientPressure = SkyModel.PressureAtAltitude(radialAltitude) * atmosphereDensity;

        // 船体原点（装配体底面中心 = 最低点轴线）从湿质心倒推；每个喷口再按自己的安装偏移放。
        Quat orientation = vessel.Attitude.Orientation;
        Double3 baseWorld = vesselWorld - orientation.Rotate(vessel.CenterOfMassLocal);

        float lit = Math.Clamp(throttle, 0.0f, 1.0f) * MathF.Max(ignition.Combustion, 0.0f);
        int plumeCount = _scene.PlumeCount;

        if (assembly.Engines.Count == 0)
        {
            // 没有发动机的装配体（调试/测试）：保留旧的单羽流占位，方向沿 -shipAxis。
            if (plumeCount < Scene.MaxPlumes)
            {
                PlumeInstance legacy = BuildPlume(
                    baseWorld, -shipAxis, throttle, VesselPlumeLength, VesselPlumeExitRadius,
                    VesselNozzleAreaRatio, ambientPressure, ignition, eye);
                _scene.Plumes[plumeCount++] = legacy;
            }

            AddEngineGlow(baseWorld, shipAxis, lit, 1.0f, eye);
        }
        else
        {
            foreach (EngineMount engine in assembly.Engines)
            {
                if (plumeCount >= Scene.MaxPlumes)
                    break;

                // 分级门控 + 资源段门控：还没激活或所在段没推进剂的发动机不喷羽流/不亮喷口内壁。
                if (!vessel.IsEngineActive(engine.PartIndex) || !vessel.IsEngineFed(engine.PartIndex))
                    continue;

                Double3 nozzleWorld = baseWorld + orientation.Rotate(engine.NozzlePosition);

                // 带矢量喷管的发动机按当前偏转方向喷（排气方向 = −推力方向），固定发动机沿自己的安装轴。
                Double3 thrustBody = engine.HasGimbal ? vessel.Gimbal.ThrustDirection : engine.ThrustAxis;
                Double3 thrustWorld = orientation.Rotate(thrustBody);
                Double3 exhaustWorld = -thrustWorld;

                _scene.Plumes[plumeCount++] = BuildPlume(
                    nozzleWorld, exhaustWorld, throttle,
                    (float)engine.PlumeLength, (float)engine.NozzleExitRadius,
                    (float)engine.NozzleAreaRatio, ambientPressure, ignition, eye);

                float glowScale = (float)(engine.NozzleExitRadius / VesselPlumeExitRadius);
                AddEngineGlow(nozzleWorld, thrustWorld, lit, glowScale, eye);
            }
        }

        _scene.PlumeCount = plumeCount;
    }

    private PlumeInstance BuildPlume(
        Double3 nozzleWorld,
        Double3 exhaustDirection,
        float throttle,
        float length,
        float exitRadius,
        float areaRatio,
        float ambientPressure,
        EngineIgnitionState ignition,
        Double3 eye)
    {
        PlumeInstance plume = PlumeInstance.Create(
            FuelType.Hydrolox,
            ToLocal(nozzleWorld, eye),
            ToLocalDir(exhaustDirection.Normalized),
            length,
            exitRadius,
            throttle
        );

        plume.Nozzle.AreaRatio = areaRatio;
        plume.IgnitionTime = -1.0f;
        plume.Ignition = ignition;
        plume.AtmosphericPressure = ambientPressure;
        // Master gain on the Waterfall template brightness. The templates' _Brightness values are authored for
        // KSP's HDR camera; at 1.0 our exposure (0.7) + ACES turns the sea-level plume into a barely visible haze
        // over bright terrain, so the viewer scales every template's evaluated brightness. Clamped to 0..64 by
        // WaterfallPlume.BuildDraws; 24 reads well at sea level and in vacuum.
        plume.EmissionScale = 24.0f;
        return plume;
    }

    /// <summary>
    ///     发动机点火时喷口内壁的发光锥：每台发动机在各自喷口处放一个（按喷口半径缩放）。
    /// </summary>
    private void AddEngineGlow(Double3 nozzleWorld, Double3 thrustAxisWorld, float lit, float scale, Double3 eye)
    {
        if (lit <= 1.0e-4f || _engineGlowHandle < 0 || _objectCount >= _objects.Length)
            return;

        float3 axis = ToLocalDir(thrustAxisWorld);
        float3 exitCenter = ToLocal(nozzleWorld, eye);
        Material glow = _engineGlowBaseMaterial;
        glow.Emissive = EngineGlowColor * (EngineGlowIntensity * lit);
        float3 forward = MathF.Abs(axis.Y) > 0.9f ? float3.UnitX : float3.UnitY;
        AddObject(_engineGlowHandle, glow, ModelMatrix(exitCenter, scale, axis, forward), layer: VerificationLayer.Plume);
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
                    Double3 partRadial = (right * Math.Cos(phi)) + (forward * Math.Sin(phi));
                    double axial = part.BottomHeight + (part.Length * t);
                    // 侧贴零件带 X/Z 偏移：粒子要从零件自己的位置喷出，而不是船体轴线。
                    Double3 offset = (axis * (axial - midHeight))
                                     + (forward * part.OffsetX) + (right * part.OffsetZ)
                                     + (partRadial * radius);

                    double alongOffset = Double3.Dot(offset, wind);
                    Double3 lateralOffset = offset - (wind * alongOffset);
                    double alongLateral1 = Double3.Dot(lateralOffset, e1);
                    double alongLateral2 = Double3.Dot(lateralOffset, e2);

                    Double3 outward = ((partRadial * 0.85) + (axis * (t > 0.45f ? 0.35 : -0.12))).Normalized;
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

    /// <summary>
    ///     Spawns the splashdown effects for a vessel hitting the sea: an expanding foam ring on the surface
    ///     plus a cone of white spray particles. <paramref name="positionWorld" /> is the vessel/entry point in
    ///     absolute world coordinates; <paramref name="gravity" /> is the local gravity magnitude.
    /// </summary>
    public void EmitWaterSplash(
        Double3 positionBody,
        Double3 normalBody,
        Double3 velocityBody,
        double impactSpeed,
        double hullRadius,
        double gravity)
    {
        if (impactSpeed < 0.8)
            return;

        double speedFactor = Math.Clamp((impactSpeed - 0.8) / 16.0, 0.12, 1.2);
        if (_foamRings.Count >= MaxFoamRings)
            _foamRings.RemoveAt(0);
        // A larger, ragged patch of white foam at the impact point; it fades out quickly once the vessel is
        // in the water (no lingering ring / wake foam).
        _foamRings.Add(new FoamRing
        {
            Center = positionBody,
            Radius = (hullRadius * (1.85 + (0.75 * speedFactor))) + 0.30,
            Growth = 0.55 + (speedFactor * 0.85),
            Strength = Math.Clamp(0.32 + (speedFactor * 0.30), 0.22, 0.62),
            Age = 0.0,
            Life = 0.45 + (speedFactor * 0.35),
            Width = (hullRadius * 0.42) + (speedFactor * 0.35),
            Seed = NextSplashRandom(),
        });

        Double3 up = normalBody.Normalized;
        Double3 reference = Math.Abs(up.Y) < 0.95 ? new Double3(0.0, 1.0, 0.0) : new Double3(1.0, 0.0, 0.0);
        Double3 e1 = Double3.Cross(up, reference).Normalized;
        Double3 e2 = Double3.Cross(up, e1).Normalized;
        Double3 horizontalVelocity = velocityBody - (up * Double3.Dot(velocityBody, up));
        double drift = Math.Min(horizontalVelocity.Length, 30.0) * 0.18;
        int count = (int)Math.Clamp(48.0 + (impactSpeed * 10.0), 48.0, 200.0);

        for (int i = 0; i < count && _splashParticles.Count < SplashParticleCapacity; i++)
        {
            float angle = MathF.Tau * NextSplashRandom();
            float radialRand = NextSplashRandom();
            double radialDir = 0.35 + (0.85 * radialRand);
            Double3 outward = (e1 * Math.Cos(angle)) + (e2 * Math.Sin(angle));
            double upSpeed = (3.0 + (impactSpeed * 0.68)) * (0.35 + (0.85 * NextSplashRandom()));
            double outSpeed = (1.8 + (impactSpeed * 0.42)) * radialDir;
            Double3 velocity = (up * upSpeed)
                               + (outward * outSpeed)
                               + (horizontalVelocity.Normalized * drift * NextSplashRandom());
            // Start the spray just outside the hull silhouette, otherwise the rocket hides every droplet.
            Double3 start = positionBody
                            + (outward * ((hullRadius * (0.85 + (0.55 * radialRand))) + 0.1))
                            + (up * 0.25);
            double life = 0.55 + (0.95 * NextSplashRandom());
            _splashParticles.Add(new SplashParticle
            {
                Position = start,
                Velocity = velocity,
                Gravity = -up * gravity,
                Age = 0.0f,
                Life = (float)life,
                Size = (float)(0.34 + (0.72 * NextSplashRandom())),
            });
        }
    }

    /// <summary>
    ///     Advances splash spray / foam rings and publishes this frame's water disturbances and splash particles
    ///     (plus the vessel's continuous hull wake while it floats).
    /// </summary>
    public void StepWaterEffects(
        float dt,
        Double3 eye,
        Double3 bodyCenterWorld)
    {
        dt = Math.Clamp(dt, 0.0f, 0.1f);

        for (int i = _splashParticles.Count - 1; i >= 0; i--)
        {
            SplashParticle p = _splashParticles[i];
            p.Age += dt;
            if (p.Age >= p.Life)
            {
                _splashParticles.RemoveAt(i);
                continue;
            }

            p.Velocity += p.Gravity * dt;
            p.Velocity *= Math.Exp(-0.55 * dt);
            p.Position += p.Velocity * dt;
            _splashParticles[i] = p;
        }

        for (int i = _foamRings.Count - 1; i >= 0; i--)
        {
            FoamRing ring = _foamRings[i];
            ring.Age += dt;
            if (ring.Age >= ring.Life)
            {
                _foamRings.RemoveAt(i);
                continue;
            }

            ring.Radius += ring.Growth * dt;
            ring.Growth *= Math.Exp(-0.45 * dt);
            _foamRings[i] = ring;
        }

        // Publish foam disturbances in render space.
        int disturbanceCount = 0;
        for (int i = 0; i < _foamRings.Count && disturbanceCount < Scene.MaxWaterDisturbances; i++)
        {
            FoamRing ring = _foamRings[i];
            double t = ring.Age / ring.Life;
            double fadeIn = Math.Min(1.0, ring.Age / 0.12);
            float strength = (float)(ring.Strength * fadeIn * Math.Pow(1.0 - t, 1.25));
            if (strength <= 0.002f)
                continue;
            _scene.WaterDisturbances[disturbanceCount++] = new WaterDisturbance
            {
                Center = BodyFixedToLocal(ring.Center, bodyCenterWorld, eye),
                Radius = (float)ring.Radius,
                Strength = strength,
                Width = (float)(ring.Width + (ring.Age * 0.10)),
                Fill = 1.0f,
                Seed = ring.Seed,
            };
        }

        _scene.WaterDisturbanceCount = disturbanceCount;

        // Append the spray to the additive particle buffer (after any embers already written this frame).
        int baseCount = Math.Clamp(_scene.ParticleCount, 0, _particles.Length);
        for (int i = 0; i < _splashParticles.Count && baseCount < _particles.Length; i++)
        {
            SplashParticle p = _splashParticles[i];
            float t = p.Age / p.Life;
            float alpha = MathF.Pow(1.0f - t, 1.15f) * 0.92f;
            _particles[baseCount++] = new ParticleInstance
            {
                Position = BodyFixedToLocal(p.Position, bodyCenterWorld, eye),
                Size = p.Size * (0.70f + (0.85f * t)),
                Color = new float3(0.84f, 0.92f, 0.98f),
                Alpha = alpha,
            };
        }

        _scene.ParticleCount = baseCount;
    }

    /// <summary>
    ///     Body-fixed planet-centred position → camera-relative render space for the current frame. Splash
    ///     particles and foam rings live in the planet's rotating frame so they stay put on the sea; converting
    ///     here (in double, before narrowing) keeps them attached to the water while the planet spins.
    /// </summary>
    private float3 BodyFixedToLocal(Double3 bodyRelative, Double3 bodyCenterWorld, Double3 eye)
    {
        double c = Math.Cos(_frameRotation);
        double s = Math.Sin(_frameRotation);
        double wx = bodyCenterWorld.X + (c * bodyRelative.X) + (s * bodyRelative.Z);
        double wy = bodyCenterWorld.Y + bodyRelative.Y;
        double wz = bodyCenterWorld.Z - (s * bodyRelative.X) + (c * bodyRelative.Z);
        return ToLocal(new Double3(wx, wy, wz), eye);
    }

    private float NextSplashRandom()
    {
        uint x = _splashRandom;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _splashRandom = x;
        return (x >> 8) * (1.0f / 16777216.0f);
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
        _scene.WaterSurfaceCount = _waterSurfaceCount;
        _scene.CloudVolumeCount = _cloudVolumeCount;
        _scene.AuroraVolumeCount = _auroraVolumeCount;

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
        bool plasmaProxy = false,
        VerificationLayer layer = VerificationLayer.Vessel)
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
            Layer = layer,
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

            // 顶点位置来自 Core 时已经是以锚点为原点的相对米（float32，毫米级精度；绝对米会量化到 0.25 m），
            // 这里只把它缩成半径比给模型矩阵 scale 乘回去。
            // 球面映射（宏观经纬 + 细节三平面）需要的是**以行星中心为原点**的方向：锚点（double）+ 相对量
            // 在 double 里相加后再缩成半径比塞进 LocalPosition（shader 的位置 5）。
            _patchVertices[i] = new RenderVertex(
                new float3(
                    (float)((double)v.Position.X * inverse),
                    (float)((double)v.Position.Y * inverse),
                    (float)((double)v.Position.Z * inverse)),
                new float3(v.Normal.X, v.Normal.Y, v.Normal.Z),
                default,
                RenderVertex.DefaultTangent,
                tint,
                new float3(
                    (float)((anchor.X + v.Position.X) * inverse),
                    (float)((anchor.Y + v.Position.Y) * inverse),
                    (float)((anchor.Z + v.Position.Z) * inverse))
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

    /// <summary>Sea-level radius and ocean mask / raw height map texture indices of a body that has a sea.</summary>
    private readonly struct WaterBody(float radius, int maskTexture, int heightTexture, float seaLevel, float metresPerRaw)
    {
        public readonly float Radius = radius;

        public readonly int MaskTexture = maskTexture;

        public readonly int HeightTexture = heightTexture;

        public readonly float SeaLevel = seaLevel;

        public readonly float MetresPerRaw = metresPerRaw;
    }

    /// <summary>Per-body cloud deck parameters copied out of the Core CloudProfile at registration time.</summary>
    private readonly struct CloudBody
    {
        public CloudBody(float radius, int weatherTexture, CloudProfile profile)
        {
            Radius = radius;
            WeatherTexture = weatherTexture;
            BottomAltitude = (float)profile.BottomAltitude;
            TopAltitude = (float)profile.TopAltitude;
            Coverage = (float)profile.Coverage;
            Erosion = (float)profile.Erosion;
            AnvilBias = (float)profile.AnvilBias;
            Density = (float)profile.Density;
            ShapeTiling = (float)profile.ShapeTiling;
            DetailTiling = (float)profile.DetailTiling;
            ForwardScatter = (float)profile.ForwardScatter;
            BackScatter = (float)profile.BackScatter;
            MultiScatter = (float)profile.MultiScatter;
            WindEast = profile.WindEast;
            WindNorth = profile.WindNorth;
            EvolutionSpeed = profile.EvolutionSpeed;
            DetailEvolutionSpeed = profile.DetailEvolutionSpeed;
            EvolutionEnabled = profile.EvolutionEnabled;
            Albedo = new float3(profile.Albedo.X, profile.Albedo.Y, profile.Albedo.Z);
            AmbientTint = new float3(profile.AmbientTint.X, profile.AmbientTint.Y, profile.AmbientTint.Z);
        }

        public readonly float Radius;
        public readonly int WeatherTexture;
        public readonly float BottomAltitude;
        public readonly float TopAltitude;
        public readonly float Coverage;
        public readonly float Erosion;
        public readonly float AnvilBias;
        public readonly float Density;
        public readonly float ShapeTiling;
        public readonly float DetailTiling;
        public readonly float ForwardScatter;
        public readonly float BackScatter;
        public readonly float MultiScatter;
        public readonly double WindEast;
        public readonly double WindNorth;
        public readonly double EvolutionSpeed;
        public readonly double DetailEvolutionSpeed;
        public readonly bool EvolutionEnabled;
        public readonly float3 Albedo;
        public readonly float3 AmbientTint;
    }

    /// <summary>Per-body aurora parameters copied out of the Core AuroraProfile at registration time.</summary>
    private readonly struct AuroraBody
    {
        public AuroraBody(float radius, AuroraProfile profile, CloudProfile clouds)
        {
            Radius = radius;
            Profile = profile;
            HasClouds = clouds.Enabled;
            CloudTopAltitude = clouds.Enabled ? (float)clouds.TopAltitude : 0f;
        }

        public readonly float Radius;
        public readonly AuroraProfile Profile;
        public readonly bool HasClouds;
        public readonly float CloudTopAltitude;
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
    int Height,
    int DetailAlbedo,
    int DetailNormal,
    int DetailAlbedoLevel1,
    int DetailNormalLevel1,
    int DetailAlbedoLevel2,
    int DetailNormalLevel2);
