using System;
using System.Collections.Generic;
using Brutal.Numerics;
using TSP.Render;
using TSP.Core.Numerics;
using TSP.Core.Parts;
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

    private const int MaxObjects = MaxBodies + MaxParts + MaxTerrainPatches;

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
    ///     Sun shadows are off on purpose. The renderer's sun shadow is a single 2048² box centred on the camera
    ///     and sized for metre-scale scenes; at planet scale it could only self-shadow the small patch under the
    ///     eye, which reads as an acne blot rather than a shadow. Turning the term off keeps the light without
    ///     the artefact; the pass still runs because a directional light always owns the shadow map.
    /// </summary>
    private const float ShadowStrength = 0.0f;

    private const float VesselPlumeLength = 8.0f;

    private const float VesselPlumeExitRadius = 1.5f;

    private static readonly float3 SunColor = new(1.0f, 0.97f, 0.92f);

    private readonly VulkanRenderer _renderer;

    // Fully qualified: the class exposes a Scene property, and the member name must not shadow the type name.
    private readonly TSP.Render.Scene _scene;

    private readonly SceneObject[] _objects = new SceneObject[MaxObjects];

    private readonly Light[] _lights = new Light[1];

    private readonly LineOverlay _lines = new();

    private readonly Material _bodyMaterial;

    private readonly Material _partMaterial;

    private readonly Material _terrainMaterial;

    /// <summary>Mesh handle and model scale per body id, resolved once at start-up.</summary>
    private readonly Dictionary<string, BodyMesh> _bodyMeshes = new(StringComparer.Ordinal);

    private readonly int[] _partMeshes = new int[MaxParts];

    private int _partMeshCount;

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

    public RenderExtract(VulkanRenderer renderer, int patchResolution, int terrainDetailTextureBase)
    {
        ArgumentNullException.ThrowIfNull(renderer);

        _renderer = renderer;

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
        // Four greyscale detail layers (grass/rock/sand/snow) live in the renderer's texture table,
        // loaded by the viewer at start-up and sampled triplanar in the scene shader. Only terrain
        // patches carry it: body spheres and ship parts keep flat vertex colour / their authored look.
        terrainMaterial.DetailTextureBase = terrainDetailTextureBase;
        _terrainMaterial = terrainMaterial;

        // Every terrain patch shares one index table (the topology depends only on the resolution) and one vertex
        // scratch array; both are preallocated because a re-upload is a per-frame operation.
        int[] indices = TerrainPatchMesh.BuildIndices(patchResolution);
        _patchIndices = new uint[indices.Length];

        for (int i = 0; i < indices.Length; i++)
            _patchIndices[i] = (uint)indices[i];

        _patchVertices = new RenderVertex[TerrainPatchMesh.VertexCount(patchResolution)];
        _patchMesh = new RenderMesh("terrain-patch", _patchVertices, _patchIndices);

        // One scene object for the whole run: the ownership arrays never change size, only the counts do.
        _scene = new TSP.Render.Scene
        {
            Objects = _objects,
            Lines = _lines.Lines,
            Lights = _lights,
            Exposure = SceneExposure,
            Ambient = new float3(SceneAmbient, SceneAmbient * 1.1f, SceneAmbient * 1.6f),
            BloomIntensity = 0.25f,
            ShadowRadius = ShadowRadius,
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

            CoreMesh sphere = ProceduralMesh.Sphere(
                1f,
                BodyRings,
                BodySegments,
                direction => surface.ColorAt(direction)
            );

            int handle = _renderer.AddMesh(ToRenderMesh($"body:{body.Id}", sphere));

            // The sphere is a unit mesh; the radius (and the seam-covering inflation) lives in the model matrix.
            _bodyMeshes[body.Id] = new BodyMesh(handle, (float)(body.Radius * BodyInflation));
        }
    }

    /// <summary>Uploads the vessel's part meshes once. They are authored around the stack origin (bottom, +Y up).</summary>
    public void RegisterVessel(VesselAssembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        CoreMesh[] parts = assembly.BuildMeshes(segments: 28);

        if (parts.Length > MaxParts)
            throw new InvalidOperationException(
                $"The vessel has {parts.Length} parts but the extract budget is {MaxParts}"
            );

        for (int i = 0; i < parts.Length; i++)
            _partMeshes[i] = _renderer.AddMesh(ToRenderMesh($"part:{i}", parts[i]));

        _partMeshCount = parts.Length;
    }

    /// <summary>
    ///     Starts a frame: camera, view mode and the per-frame counts. Called before anything is emitted, because
    ///     the line overlay resets here and every later call appends to it.
    /// </summary>
    public void BeginFrame(in ViewerCamera camera, double fovY, double near, double far, bool flightView)
    {
        _objectCount = 0;
        _lines.Reset();

        _scene.Camera = new Camera
        {
            Position = default,
            Target = ToFloat(camera.Forward),
            Up = ToFloat(camera.Up),
            FieldOfView = (float)fovY,
            Near = (float)near,
            Far = (float)far,
        };

        // The map view is a chart drawn over the old flat clear colour (SkyMode.None clears to Background). The
        // flight view draws the real sky in both of its states: the atmosphere pass is the same star field with
        // an amount of blue air in front of it, and SetSkyFromAltitude decides how much air that is. Clearing
        // both to Scene.Background keeps the flat view's colour the only one that comes from Background.
        _scene.Sky = flightView ? SkyMode.Atmosphere : SkyMode.None;
        _scene.SkyAir = 1.0f;
        _scene.Background = flightView ? float3.Zero : LineOverlay.ToLinear(ClearColor);

        _scene.ObjectCount = 0;
        _scene.LineCount = 0;
        _scene.PlumeCount = 0;
    }

    /// <summary>
    ///     Points the single directional light at the star. <paramref name="directionToStar" /> is the unit vector
    ///     from the vessel towards the star; <see cref="Light.Direction" /> is the direction the light travels, so
    ///     it is negated here.
    /// </summary>
    public void SetSun(Double3 directionToStar)
    {
        var travel = new float3((float)-directionToStar.X, (float)-directionToStar.Y, (float)-directionToStar.Z);

        _lights[0] = Light.Sun(travel, SunColor, SunIntensity);
    }

    /// <summary>Queues one celestial body sphere. Both views draw every body; the terrain shell is added separately.</summary>
    public void AddBody(string bodyId, Double3 worldCenter, Double3 eye)
    {
        if (!_bodyMeshes.TryGetValue(bodyId, out BodyMesh mesh) || _objectCount >= _objects.Length)
            return;

        AddObject(mesh.Handle, _bodyMaterial, ModelMatrix(ToLocal(worldCenter, eye), mesh.Scale, float3.UnitY, float3.UnitZ));
    }

    /// <summary>
    ///     Queues the whole vessel. <paramref name="shipAxis" /> is the body +Y (thrust axis) and
    ///     <paramref name="rollAxis" /> the body +Z, both in world space.
    /// </summary>
    public void AddVessel(Double3 baseWorld, Double3 eye, Double3 shipAxis, Double3 rollAxis)
    {
        float4x4 model = ModelMatrix(ToLocal(baseWorld, eye), 1.0f, ToFloat(shipAxis), ToFloat(rollAxis));

        for (int i = 0; i < _partMeshCount; i++)
        {
            if (_partMeshes[i] < 0 || _objectCount >= _objects.Length)
                continue;

            AddObject(_partMeshes[i], _partMaterial, model);
        }
    }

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
        bool rebuild)
    {
        ArgumentNullException.ThrowIfNull(surface);

        if (_objectCount >= _objects.Length)
            return;

        // Patches live in radius-ratio space (about 1.0) and are scaled back by the model matrix: absolute metres
        // in a float vertex would quantise to half a metre and tear neighbouring patches apart.
        float scale = (float)surface.MeanRadius;
        var id = new PatchId(bodyId, TerrainPatchCache.KeyOf(leaf));

        int handle;

        if (_patches.TryGetValue(id, out PatchSlot slot))
        {
            handle = slot.Handle;

            if (rebuild)
            {
                ConvertTerrainVertices(vertices, scale);
                _renderer.UpdateMesh(handle, _patchMesh);
            }
        }
        else
        {
            ConvertTerrainVertices(vertices, scale);
            handle = _renderer.AddMesh(_patchMesh);
        }

        _patches[id] = new PatchSlot(handle, _frame);

        AddObject(handle, _terrainMaterial, ModelMatrix(ToLocal(planetCenter, eye), scale, float3.UnitY, float3.UnitZ));
    }

    /// <summary>
    ///     Maps the vessel's engine onto the renderer's plume instance: nozzle at the bottom of the stack, exhaust
    ///     along the current thrust direction, throttle only while the engine is actually burning.
    /// </summary>
    /// <remarks>
    ///     TODO: the propellant family is hard-coded (the part model carries no fuel type), and the light-up
    ///     transient is bypassed by reporting a running engine. Both need a data source in the simulation layer.
    ///     The ambient pressure comes from <see cref="SkyModel.PressureAtAltitude" />, the density exponential on an
    ///     8 km scale height; the sky's own thinning is a slower 40 km curve, deliberately (see <see cref="SkyModel" />).
    /// </remarks>
    public void SetVesselPlume(
        Vessel vessel,
        VesselAssembly assembly,
        Double3 vesselWorld,
        Double3 shipAxis,
        Double3 eye,
        float plumeTime)
    {
        ArgumentNullException.ThrowIfNull(vessel);
        ArgumentNullException.ThrowIfNull(assembly);

        _scene.PlumeTime = plumeTime;

        // The assembly is authored with its origin at the bottom of the stack, so the nozzle plane sits one
        // centre-of-mass height below the vessel's own origin.
        Double3 nozzleWorld = vesselWorld - shipAxis * assembly.CenterOfMassHeight;

        // The drawn hull uses shipAxis, so the flame has to leave the nozzle along the same axis; using the
        // attitude solver's thrust direction here made the plume leave sideways from an upright-looking ship.
        Double3 direction = -shipAxis;

        float throttle = vessel.BurnPhase == BurnPhase.Burning
            ? (float)Math.Clamp(vessel.Control.Throttle, 0.0, 1.0)
            : 0.0f;

        PlumeInstance plume = PlumeInstance.Create(
            FuelType.Hydrolox,
            ToLocal(nozzleWorld, eye),
            ToFloat(direction.Normalized),
            VesselPlumeLength,
            VesselPlumeExitRadius,
            throttle
        );

        // A negative ignition time means "already running": the viewer owns no ignition clock for this engine yet.
        plume.IgnitionTime = -1.0f;
        plume.Ignition = EngineIgnitionState.Running;
        // The rocket physics wants the ambient pressure, which is the density exponential rather than the sky's
        // slower fade: a jet stops seeing an atmosphere long before the last blue leaves the zenith.
        plume.AtmosphericPressure = SkyModel.PressureAtAltitude(vessel.SurfaceAltitude);
        plume.EmissionScale = 2.0f;

        _scene.Plumes[0] = plume;
        _scene.PlumeCount = 1;
    }

    /// <summary>
    ///     Picks how much atmosphere is in front of the stars for the current altitude: a sea-level sky is solid
    ///     blue, and the climb to orbit thins it until the star field is the whole background. The IBL is baked
    ///     from the full atmosphere either way; this only decides what the sky pass draws.
    /// </summary>
    public void SetSkyFromAltitude(double surfaceAltitude) =>
        _scene.SkyAir = SkyModel.AirFactor(surfaceAltitude);

    /// <summary>
    ///     Points the sky's horizon at this world position's vertical. The world is planet-centred, so this is the
    ///     direction from the planet's centre to the camera; without it the sky cannot know which way is up.
    /// </summary>
    public void SetSkyUp(Double3 worldUp) => _scene.SkyUp = ToFloat(worldUp.Normalized);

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

    /// <summary>World position to camera-relative render space.</summary>
    private static float3 ToLocal(in Double3 world, in Double3 eye) =>
        CameraRelative.ToLocal(
            new double3(world.X, world.Y, world.Z),
            new double3(eye.X, eye.Y, eye.Z)
        );

    /// <summary>Narrows a world-space direction. Directions carry no origin, so they need no translation.</summary>
    private static float3 ToFloat(in Double3 value) => new((float)value.X, (float)value.Y, (float)value.Z);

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

    private void AddObject(int meshHandle, Material material, float4x4 model)
    {
        _objects[_objectCount++] = new SceneObject
        {
            Model = model,
            Material = material,
            MeshIndex = meshHandle,
        };
    }

    /// <summary>
    ///     Converts a Core mesh (position/normal/colour, int indices) into the renderer's layout: UV 0, default
    ///     tangent, colour copied — the vertex colour is what tints every body and part.
    /// </summary>
    private static RenderMesh ToRenderMesh(string name, CoreMesh source)
    {
        var vertices = new RenderVertex[source.Vertices.Length];

        for (int i = 0; i < vertices.Length; i++)
        {
            CoreVertex v = source.Vertices[i];

            vertices[i] = new RenderVertex(
                new float3(v.Position.X, v.Position.Y, v.Position.Z),
                new float3(v.Normal.X, v.Normal.Y, v.Normal.Z),
                default,
                RenderVertex.DefaultTangent,
                new float3(v.Color.X, v.Color.Y, v.Color.Z)
            );
        }

        var indices = new uint[source.Indices.Length];

        for (int i = 0; i < indices.Length; i++)
            indices[i] = (uint)source.Indices[i];

        return new RenderMesh(name, vertices, indices);
    }

    /// <summary>Writes one patch into the shared upload arrays, scaled into radius-ratio vertex space.</summary>
    private void ConvertTerrainVertices(ReadOnlySpan<CoreVertex> source, float scale)
    {
        if (source.Length < _patchVertices.Length)
            throw new ArgumentException(
                $"Terrain patch has {source.Length} vertices but the upload buffer holds {_patchVertices.Length}",
                nameof(source)
            );

        float inverse = 1.0f / scale;

        for (int i = 0; i < _patchVertices.Length; i++)
        {
            CoreVertex v = source[i];

            _patchVertices[i] = new RenderVertex(
                new float3(v.Position.X * inverse, v.Position.Y * inverse, v.Position.Z * inverse),
                new float3(v.Normal.X, v.Normal.Y, v.Normal.Z),
                default,
                RenderVertex.DefaultTangent,
                new float3(v.Color.X, v.Color.Y, v.Color.Z)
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
    private readonly struct PatchSlot(int handle, int lastFrame)
    {
        public readonly int Handle = handle;

        public readonly int LastFrame = lastFrame;
    }
}
