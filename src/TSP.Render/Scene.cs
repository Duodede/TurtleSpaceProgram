using Brutal.Numerics;

namespace TSP.Render;

/// <summary>One drawable: a mesh, a material and a transform.</summary>
public struct SceneObject
{
    public float4x4 Model;

    public Material Material;

    /// <summary>Handle returned by <see cref="VulkanRenderer.AddMesh" />, not an array index.</summary>
    public int MeshIndex;

    /// <summary>
    ///     Model-space texture origin split into float hi/lo parts (terrain patch anchor divided by model scale).
    ///     The fragment shader adds the anchor-relative local vertex offset in double-single precision so
    ///     spherical/detail texture coordinates never round at planetary magnitudes. Leave zero when vertex
    ///     positions are already model-origin-relative (e.g. the unit body sphere).
    /// </summary>
    public float3 DetailOriginHi;

    /// <summary>Low residual of <see cref="DetailOriginHi" /> (exact anchor minus hi part).</summary>
    public float3 DetailOriginLo;

    /// <summary>
    ///     Reentry skin temperature in kelvin (0 = cold). The PBR shader turns it into blackbody emission with a
    ///     windward/leeward gradient driven by <see cref="Scene.ReentryWind" />; below ~600 K nothing is drawn.
    /// </summary>
    public float SurfaceTemperatureK;

    /// <summary>
    ///     Which <see cref="Scene.Plasmas" /> entry wraps this object's mesh (0 = none, n = index n-1). The
    ///     renderer draws the Firefly-style airstream depth map and the glow / trail / wrap passes
    ///     directly on the tagged object meshes instead of a separate analytic volume.
    /// </summary>
    public int PlasmaGroup;

    /// <summary>
    ///     Marks the coarse procedural stand-in of a hull part, used only by the geometry-shader streak pass.
    ///     The geometry shader costs per triangle and the glTF part meshes carry ~20k triangles each; Firefly's
    ///     parts are a few hundred triangles, so the streak pass runs on these low-poly proxies instead (the
    ///     airstream map, glow and bow-shock shell keep the real meshes).
    /// </summary>
    public bool PlasmaProxy;

    /// <summary>
    ///     Visible verification layer this draw belongs to. Zero means "untagged" and is treated as
    ///     <see cref="VerificationLayer.Vessel" /> so external scenes built before layer verification keep drawing.
    /// </summary>
    public VerificationLayer Layer;
}

/// <summary>
///     What fills the background behind the geometry. Atmosphere draws the star field and the sun disc in the sky
///     pass and then lets the composite add single-scattered atmosphere along each pixel's view ray (sky blue by
///     day, sunset glow at the terminator, limb halo from orbit); Space is the same star field with no air in front
///     of it; None clears to <see cref="Scene.Background" /> so a flat 2D view (a map screen) can own the frame.
/// </summary>
public enum SkyMode
{
    Atmosphere = 0,

    Space = 1,

    None = 2,
}

/// <summary>
///     One screen-space line segment: already projected, with the depth-buffer value the caller wants it tested
///     against. Star layers, orbit lines and HUD markers all reduce to this, which keeps the renderer free of any
///     knowledge about orbits or cameras.
/// </summary>
public struct SceneLine
{
    /// <summary>Normalised device coordinates, x and y in -1..1, y pointing down (Vulkan clip space).</summary>
    public float2 Position;

    /// <summary>Depth to test against the scene depth buffer, 0 = nearest, 1 = farthest. Vulkan clip-space z.</summary>
    public float Depth;

    /// <summary>Linear RGB; values above 1 bloom.</summary>
    public float3 Color;
}

/// <summary>
///     Which plume renderer draws <see cref="Scene.Plumes" />: the layered Waterfall-style cone shading (default,
///     no compute) or the runtime 3D solver that fills a volume texture per engine.
/// </summary>
public enum PlumeStyle
{
    /// <summary>Layered additive cones driven by authored density curves; no compute, no solver volume.</summary>
    Waterfall = 0,

    /// <summary>Runtime compressor solve into a per-engine 3D volume, integrated by the volume shader.</summary>
    Solver = 1,
}

/// <summary>How a light distributes its energy.</summary>
public enum LightType
{
    /// <summary>Infinitely distant, single direction: the sun. Only the first directional light casts shadows.</summary>
    Directional = 0,

    /// <summary>Falls off with distance; no shadow casting yet.</summary>
    Point = 1,
}

/// <summary>
///     One additive billboard particle, already in camera-relative render space. The field layout matches the
///     <c>Particle</c> block in the particle shader byte for byte (two vec4s, 32 bytes).
/// </summary>
public struct ParticleInstance
{
    public float3 Position;

    /// <summary>Diameter in metres.</summary>
    public float Size;

    /// <summary>Linear colour; values above 1 are what makes embers glow once tone mapped.</summary>
    public float3 Color;

    public float Alpha;
}

/// <summary>
///     One craft wrapped in reentry plasma, rebuilt on the KSP Firefly mod's principles: the renderer renders an
///     orthographic airstream depth map of the tagged meshes (looking down the flow direction), then draws
///     windward surface glow, flow-extruded streaks, a forward-displaced bow-shock bowl and a wrap layer on those
///     same meshes. Firefly signals: <see cref="EntryStrength" /> (master intensity, dynamic-pressure driven,
///     smoothed), <see cref="FxState" /> (0 = low-speed white mist, 1 = reentry plasma), angle of attack, speed.
/// </summary>
public struct PlasmaInstance
{
    /// <summary>Vessel bounding-box centre in render space (includes lateral part offsets).</summary>
    public float3 Position;

    /// <summary>Unit direction the craft moves relative to the air, render space.</summary>
    public float3 Wind;

    /// <summary>
    ///     Unit ship-axis direction (tail -> nose) in render space. The plasma streaks are laid out around this
    ///     axis and the bow-shock bowl is displaced along <see cref="Wind" />.
    /// </summary>
    public float3 ShipAxis;

    /// <summary>True hull radius (m): max distance of any part from the ship axis, side boosters included.</summary>
    public float ShipRadius;

    /// <summary>Hull half length (m): half the axial span of the assembly bounding box.</summary>
    public float ShipHalfLength;

    /// <summary>
    ///     Airstream orthographic half-extent (m) for this frame's wind: the bounding box corners projected on the
    ///     plane perpendicular to <see cref="Wind" />, so wide / offset / broadside craft stay inside the map.
    /// </summary>
    public float AirstreamExtent;

    /// <summary>Flow-axis half-depth (m) around <see cref="Position" /> for this frame's wind.</summary>
    public float AirstreamReach;

    /// <summary>Firefly <c>_EntryStrength</c>: master 0..1 intensity, dynamic-pressure driven and smoothed.</summary>
    public float EntryStrength;

    /// <summary>Firefly <c>_FxState</c>: 0 = low-speed white mist, 1 = reentry plasma (enables the wrap layer).</summary>
    public float FxState;

    /// <summary>Post-shock temperature (K), drives the blackbody/line-emission tint.</summary>
    public float ShockTemperatureK;

    /// <summary>Free-stream Mach number, sets the bow-shock standoff.</summary>
    public float Mach;

    /// <summary>Relative airflow speed (m/s); sets the white→hot colour tier like Firefly's entrySpeed.</summary>
    public float Speed;

    /// <summary>Firefly <c>_AngleOfAttack</c> in degrees (0 aligned, 90 broadside); boosts trail opacity.</summary>
    public float AngleOfAttackDeg;

    /// <summary>Per-vessel noise seed so two craft on screen do not share the same turbulence.</summary>
    public float Seed;
}

/// <summary>
///     One sea surface: a planet's ocean drawn as a sphere at sea level (<see cref="Radius" /> = the body's mean
///     radius, where terrain elevation is zero). The renderer intersects each view ray with the sphere, trims it
///     where the opaque scene is nearer (depth) or by the terrain ocean mask (far / map view), and shades waves,
///     sky reflection, sun glint, refraction and depth-graded absorption. The renderer only knows a sphere with
///     water parameters; it does not know what a planet is.
/// </summary>
public struct WaterSurface
{
    /// <summary>Sphere centre in render space (float32 high part; see <see cref="CenterLo" />).</summary>
    public float3 Center;

    /// <summary>
    ///     Residual of the sphere centre after narrowing the double world-to-render offset to <see cref="Center" />.
    ///     The centre sits planet radii (~2.9e6 m) from the eye where one float32 ULP is 0.25 m; the high part
    ///     alone loses the camera's height above sea level (a beach is centimetres above it). The ocean shader
    ///     recombines Center + CenterLo in double-single precision before solving the ray/sphere intersection.
    /// </summary>
    public float3 CenterLo;

    /// <summary>Sea-level radius (m).</summary>
    public float Radius;

    /// <summary>
    ///     Radius (m) of the opaque body sphere the viewer draws in the far / map view (the body mesh radius with
    ///     its seam inflation, see <c>RenderExtract</c>), or 0 when no such sphere exists. The ocean pass has no
    ///     depth attachment, so it reconstructs the scene depth and compares it against this sphere: a pixel
    ///     clearly nearer than the sphere along the ray is a foreground object (an orbiting vessel over the sea,
    ///     a moon, ...) and must cut the water away. Without it the full-screen sea paints over a ship in orbit.
    /// </summary>
    public float OccluderRadius;

    /// <summary>Wavelength of the dominant wave (m). Smaller octaves follow at ~1/2 the wavelength.</summary>
    public float WaveScale;

    /// <summary>Wave steepness (slope amplitude of the dominant wave, 0 = glassy calm).</summary>
    public float WaveAmplitude;

    /// <summary>Time scale of the wave motion (1 = real deep-water dispersion).</summary>
    public float WaveSpeed;

    /// <summary>Wind direction in the local tangent plane (east, north components).</summary>
    public float2 WindDirection;

    /// <summary>Water body scatter colour (linear RGB): the colour deep water converges to.</summary>
    public float3 DeepColor;

    /// <summary>Per-metre absorption coefficients (RGB): red is absorbed first (shallow shelves read turquoise).</summary>
    public float3 Absorption;

    /// <summary>Texture-table index of the planet surface map whose R channel is the ocean mask (-1 = none).</summary>
    public int MaskTexture;

    /// <summary>Texture-table index of the terrain raw height map (R = raw height 0..1) used for the coastline test (-1 = none).</summary>
    public int HeightTexture;

    /// <summary>Raw height value of sea level on <see cref="HeightTexture" /> (0..1).</summary>
    public float SeaLevel;

    /// <summary>Metres of depth per unit of raw height below sea level (linear seabed profile: SeaDepth / SeaLevel).</summary>
    public float MetresPerRaw;

    /// <summary>Sea-level point radially below the eye, camera-relative in the render frame (small float3; origin of the near ocean mesh).</summary>
    public float3 Anchor;

    /// <summary>
    ///     Body-fixed wave-chart anchor (metres: R·longitude, R·latitude of the sea point below the eye) split into
    ///     float high part and residual (lo). x/y carry the chart x/y; the shader uses them only for slow noise
    ///     fields (wave phases come from the CPU base phases, see <see cref="OceanWaveField" />).
    /// </summary>
    public float3 GroundHi;
    public float3 GroundLo;

    /// <summary>0 = near view (mesh ocean with Gerstner vertex displacement), 1 = far / map view (full-screen analytic sphere).</summary>
    public float UseMask;

    /// <summary>Shoreline foam strength (0 disables).</summary>
    public float FoamStrength;

    /// <summary>
    ///     Rotation (rad, around +Y) taking render-frame directions into the body-fixed frame:
    ///     <c>bodyDir = RotY(-BodyRotation) * renderDir</c> (same convention as <see cref="CloudVolume.BodyRotation" />).
    ///     The raw height map and ocean mask are body-fixed; the map view renders with frameRotation = 0 while the
    ///     planet spins, so the coastline trim must rotate the radial before sampling — otherwise it opens holes
    ///     on the ocean sphere and lets the grey rocky seabed of the background body sphere show through.
    /// </summary>
    public float BodyRotation;
}

/// <summary>
///     One water-surface disturbance (splash ring / hull wake) drawn as soft white foam by the mesh ocean
///     fragment shader. <see cref="Center" /> is camera-relative render space on the sea surface; the shader
///     measures the tangent distance from each water pixel to it.
/// </summary>
public struct WaterDisturbance
{
    public float3 Center;

    /// <summary>Ring radius (m). For the wake this is the hull waterline radius.</summary>
    public float Radius;

    /// <summary>Foam opacity multiplier (0 = empty slot).</summary>
    public float Strength;

    /// <summary>Half-width of the foam band (m): a ring uses a narrow band, a wake a soft disc edge.</summary>
    public float Width;

    /// <summary>0 = ring (foam band around <see cref="Radius" />), 1 = filled soft foam patch.</summary>
    public float Fill;

    /// <summary>Random phase (0..1) selecting the angular outline of a foam patch.</summary>
    public float Seed;
}

/// <summary>A single light. Field packing matches the shader's <c>LightData</c> block.</summary>
public struct Light
{
    public LightType Type;

    public float3 Position;

    public float3 Direction;

    public float3 Color;

    public float Intensity;

    /// <summary>Distance at which a point light's contribution reaches zero.</summary>
    public float Range;

    public static Light Sun(float3 direction, float3 color, float intensity) => new()
    {
        Type = LightType.Directional,
        Direction = float3.Normalize(direction),
        Color = color,
        Intensity = intensity,
        Range = 1,
    };

    public static Light Point(float3 position, float3 color, float intensity, float range) => new()
    {
        Type = LightType.Point,
        Position = position,
        Color = color,
        Intensity = intensity,
        Range = range,
    };
}

/// <summary>
///     One planet's volumetric cloud deck for this frame, camera-relative render space. The renderer knows only
///     a sphere-centred shell (reference radius + camera altitude), the weather-map slot and scalar look / march
///     parameters; "planet" stays in the extractor. See docs/clouds/0001-volumetric-cloud-plan.md §5.1.
/// </summary>
public struct CloudVolume
{
    /// <summary>Unit vector from the camera towards the planet centre (render space).</summary>
    public float3 CenterDir;

    /// <summary>Unit vector from the planet centre towards the camera (== -CenterDir).</summary>
    public float3 PlanetUp;

    /// <summary>Reference sphere radius R (the terrain mean radius / sea level, m).</summary>
    public float Radius;

    /// <summary>Camera height above R: |eye - centre| - R (computed in double, m).</summary>
    public float Altitude;

    /// <summary>Radius of the viewer's opaque body sphere (body.Radius * 1.002) for the analytic far / map trim; 0 = none.</summary>
    public float OccluderRadius;

    /// <summary>Rotation (rad, around +Y) taking render-frame directions into the body-fixed frame: bodyDir = RotY(-BodyRotation) * renderDir.</summary>
    public float BodyRotation;

    /// <summary>Cloud deck bottom above R (m).</summary>
    public float BottomAltitude;

    /// <summary>Cloud deck top above R (m).</summary>
    public float TopAltitude;

    /// <summary>Slot in the renderer's texture table holding the equirectangular weather map; -1 = skip.</summary>
    public int WeatherTexture;

    /// <summary>Coverage gain applied to the weather map's R channel (0 disables).</summary>
    public float Coverage;

    /// <summary>Detail-erosion depth, 0..1.</summary>
    public float Erosion;

    /// <summary>Anvil / tower height-coverage bias, 0..1.</summary>
    public float AnvilBias;

    /// <summary>Weather-map uv offset: u wrapped into [0, 1), v = 0.</summary>
    public float2 WeatherOffset;

    /// <summary>Shape-noise translation offset in tile units (wind drift), already wrapped into [0, 1).</summary>
    public float3 ShapeOffset;

    /// <summary>Detail-noise translation offset in tile units, already wrapped into [0, 1).</summary>
    public float3 DetailOffset;

    /// <summary>Shape-noise radial scroll phase in tile units [0, 1) (0 freezes the shape).</summary>
    public float ShapeEvolution;

    /// <summary>Detail-noise radial scroll phase in tile units [0, 1).</summary>
    public float DetailEvolution;

    /// <summary>Cloud albedo tint (linear).</summary>
    public float3 Albedo;

    /// <summary>Sky / shadow ambient tint.</summary>
    public float3 AmbientTint;

    /// <summary>Extinction scale (1/m).</summary>
    public float Density;

    /// <summary>Shape-noise tile period (m).</summary>
    public float ShapeTiling;

    /// <summary>Detail-noise tile period (m).</summary>
    public float DetailTiling;

    /// <summary>Henyey-Greenstein forward lobe.</summary>
    public float ForwardScatter;

    /// <summary>Henyey-Greenstein back lobe.</summary>
    public float BackScatter;

    /// <summary>Weight of the multiple-scattering approximation term.</summary>
    public float MultiScatter;

    /// <summary>Unused (kept for the 192-byte GPU layout): the march covers the whole shell segment, no distance cap.</summary>
    public float MaxMarchDistance;

    /// <summary>Reference altitude (m above R) of the volumetric &lt;-&gt; analytic cross-dissolve band; see <see cref="Fade" />.</summary>
    public float FarAltitude;

    /// <summary>Informational only (extractor's analytic hint); the shader blends both representations by <see cref="Fade" />.</summary>
    public int Mode;

    /// <summary>
    ///     0..1 weight of the analytic weather-map deck in the cross-dissolve; the volumetric march gets
    ///     (1 - Fade). 0 in the atmosphere, 1 in the map view, per-pixel blended in between so the orbital to
    ///     atmospheric transition is continuous.
    /// </summary>
    public float Fade;
}

/// <summary>
///     One planet's aurora shell for this frame, camera-relative render space. The renderer knows only a
///     sphere-centred shell (reference radius + camera altitude), the body-fixed geomagnetic basis, the oval and
///     emission look parameters and the storm / animation state computed by the extractor; "planet" stays in the
///     extractor. See docs/aurora/0001-aurora-system-plan.md §5.1.
/// </summary>
public struct AuroraVolume
{
    /// <summary>Unit vector from the camera towards the planet centre (render space).</summary>
    public float3 CenterDir;

    /// <summary>Unit vector from the planet centre towards the camera (== -CenterDir).</summary>
    public float3 PlanetUp;

    /// <summary>Reference sphere radius R (the terrain mean radius, m).</summary>
    public float Radius;

    /// <summary>Camera height above R: |eye - centre| - R (computed in double, m).</summary>
    public float Altitude;

    /// <summary>Body-fixed geomagnetic basis (unit vectors, from AuroraGeometry.MagneticBasisBody); the shader rotates each sample direction into the body frame with BodyRotation before projecting onto it.</summary>
    public float3 MagNorth;
    public float3 MagEast;
    public float3 MagForward;

    /// <summary>Rotation (rad, around +Y) taking render-frame directions into the body-fixed frame: bodyDir = RotY(-BodyRotation) * renderDir.</summary>
    public float BodyRotation;

    /// <summary>Bottom of the emitting shell above R (m).</summary>
    public float BottomAltitude;

    /// <summary>Top of the emitting shell above R (m; already raised by the storm).</summary>
    public float TopAltitude;

    /// <summary>Slow noise phase in tile units [0, 1).</summary>
    public float AnimPhase;

    /// <summary>Fast noise phase in tile units [0, 1).</summary>
    public float FastPhase;

    /// <summary>Main oval centre in normalised magnetic latitude (already shifted equatorward by the storm).</summary>
    public float OvalLatitude;

    /// <summary>Main oval half width in normalised magnetic latitude (already widened by the storm).</summary>
    public float OvalHalfWidth;

    /// <summary>Curtain fold amplitude in normalised latitude.</summary>
    public float FoldStrength;

    /// <summary>Noise / meander seed offset.</summary>
    public float Seed;

    /// <summary>Storm intensity 0..1 (overridden by --aurora-activity in the viewer when given).</summary>
    public float Activity;

    /// <summary>HDR emission gain.</summary>
    public float Brightness;

    /// <summary>0..1 daytime wash-out.</summary>
    public float DaylightFade;

    /// <summary>Colours along the altitude ramp (linear): low = green, mid = blue-violet, high = pink/red.</summary>
    public float3 ColorLow;
    public float3 ColorMid;
    public float3 ColorHigh;

    /// <summary>0..1 weights of the optional second / third arcs.</summary>
    public float Arc2Fade;
    public float Arc3Fade;

    public float WidthVariance;
    public float TopSpread;
    public float HeightVariance;
    public float BottomSoftness;
    public float EdgeSharpness;
    public float HighAltitudeBoost;
    public float RayScale;
    public float RayThreshold;
    public float RayGain;
    public float RayTaper;

    /// <summary>0 = composite before the ocean/cloud passes (camera below the cloud deck: aurora behind clouds); 1 = composite after clouds (camera above: aurora in front of clouds).</summary>
    public int Layer;
}

/// <summary>
///     Everything the renderer needs for a frame. Flat arrays on purpose: no scene graph, per AGENTS.md.
/// </summary>
public sealed class Scene
{
    /// <summary>Matches the fixed-size light array in the frame uniform block and the shader.</summary>
    public const int MaxLights = 8;

    /// <summary>Upper bound on sun-shadow cascades; each cascade is one layer of the 2048² shadow array.</summary>
    public const int MaxShadowCascades = 4;

    /// <summary>
    ///     Draw list for the frame. Parsed per frame, so the host may swap in a larger array when a craft
    ///     outgrows the initial capacity (see <c>RenderExtract.EnsureObjectCapacity</c>).
    /// </summary>
    public required SceneObject[] Objects { get; set; }

    /// <summary>
    ///     How many entries of <see cref="Objects" /> are live. Negative means "all of them", which suits scenes
    ///     built around a fixed draw list; frame-driven scenes reuse one oversized array and set this instead of
    ///     allocating a fresh one every frame.
    /// </summary>
    public int ObjectCount { get; set; } = -1;

    /// <summary>Number of valid <see cref="Objects" /> entries, clamped to the array.</summary>
    public int EffectiveObjectCount => ObjectCount < 0 ? Objects.Length : Math.Min(ObjectCount, Objects.Length);

    /// <summary>
    ///     Visible layers this frame is allowed to contribute. Defaults to every layer, so ordinary callers render the
    ///     unchanged full composite; the viewer resets it in BeginFrame and verification captures set one selection.
    /// </summary>
    public VerificationLayer VerificationMask { get; set; } = VerificationLayer.All;

    /// <summary>What fills the background; see <see cref="SkyMode" />.</summary>
    public SkyMode Sky { get; set; } = SkyMode.Atmosphere;

    /// <summary>Clear colour used by <see cref="SkyMode.None" />, linear RGB. Ignored by the other modes.</summary>
    public float3 Background { get; set; } = new(0.015f, 0.02f, 0.045f);

    /// <summary>
    ///     Height of the camera above the planet's mean surface, metres. Drives the atmospheric density along the
    ///     view ray: at 0 the column is sea level, and as the camera climbs the scattering thins continuously with
    ///     <see cref="SkyModel.DensityRatio" /> instead of switching modes at an altitude threshold. Used whenever
    ///     <see cref="SkyDensityScale" /> &gt; 0, in every background mode (the map view keeps
    ///     <see cref="SkyMode.None" /> for its chart background but still integrates the planet's atmosphere).
    /// </summary>
    public float SkyAltitude { get; set; }

    /// <summary>Mean radius of the planet the sky belongs to, metres. Used for the atmosphere shell intersection.</summary>
    public float SkyPlanetRadius { get; set; } = (float)SkyModel.DefaultPlanetRadius;

    /// <summary>
    ///     Surface atmosphere density multiplier: 1 for a breathable planet like Tulth, 0 for an airless body
    ///     (Tunar) or a scene that wants space. Scales the density column, not an alpha blend, so the sky fades
    ///     with pressure and the star field shows through the remaining air rather than replacing it. Independent
    ///     of <see cref="Sky" />: 0 turns the atmosphere pass (and the ocean / cloud aerial perspective) off.
    /// </summary>
    public float SkyDensityScale { get; set; } = 1.0f;

    /// <summary>
    ///     World-space "up" of the sky: the local vertical at the camera, i.e. the direction away from the planet's
    ///     centre. The world is planet-centred and double-precision, so +Y is *not* up anywhere except the poles; a
    ///     sky that assumed it would draw its horizon in the wrong place and turn the whole background into the
    ///     ground half of the gradient. Defaults to +Y for scenes whose world is already Y-up.
    /// </summary>
    public float3 SkyUp { get; set; } = new(0.0f, 1.0f, 0.0f);

    /// <summary>
    ///     Apparent angular radius of the star's disc seen from the scene, radians (half-angle). Tolar from Tulth
    ///     is about 0.00465 rad (~0.27°, the same as the Sun from Earth). Drives the sun disc drawn by the sky pass
    ///     and the reflection probe; the default is that solar value so scenes that never set it stay plausible.
    /// </summary>
    public float SkySunAngularRadius { get; set; } = 0.00465f;

    /// <summary>
    ///     Planet occluder for the sun: xyz is the sphere centre in render space (the same space as
    ///     <see cref="SceneObject.Model" /> translation and the shader's vWorldPosition), w its radius in metres.
    ///     Radius &lt;= 0 disables it. The PBR shader uses it to put a vessel/object behind the planet into the
    ///     planet's umbra: both the directional sun light and the daylight sky environment fade there. This is
    ///     what keeps a ship above the night side dark instead of being lit through the planet.
    /// </summary>
    public float4 EclipseSphere { get; set; }

    /// <summary>Screen-space lines drawn on top of the scene, depth-tested against it. See <see cref="SceneLine" />.</summary>
    public SceneLine[] Lines { get; set; } = [];

    /// <summary>Number of valid <see cref="Lines" /> entries.</summary>
    public int LineCount { get; set; }

    public Camera Camera { get; set; }

    /// <summary>Lights to shade with; only the first <see cref="MaxLights" /> are uploaded.</summary>
    public Light[] Lights { get; set; } = [];

    public float3 Ambient { get; set; } = new(0.05f, 0.06f, 0.08f);

    /// <summary>Scene exposure applied before tone mapping; 1 is neutral.</summary>
    public float Exposure { get; set; } = 0.7f;

    /// <summary>
    ///     How much of the blurred HDR highlight chain is added back before tone mapping. 0 disables the effect
    ///     visually; the chain still runs, which costs very little at half resolution.
    /// </summary>
    public float BloomIntensity { get; set; } = 0.35f;

    /// <summary>Luminance (after exposure) above which HDR pixels start contributing to bloom.</summary>
    public float BloomThreshold { get; set; } = 1.0f;

    /// <summary>Width of the soft knee below the threshold, in luminance units.</summary>
    public float BloomKnee { get; set; } = 0.5f;

    /// <summary>
    ///     Post-processing anti-aliasing applied to the tone-mapped image (after the composite pass, before the
    ///     UI overlay). Defaults to SMAA 1x; set <see cref="AntiAliasingMode.Off" /> for the raw path.
    /// </summary>
    public AntiAliasingMode AntiAliasing { get; set; } = AntiAliasingMode.Smaa1x;

    /// <summary>
    ///     Enables the first point light's shadow. Off by default because it costs a six-face depth pass;
    ///     scenes that want it (the asset showcase) turn it on.
    /// </summary>
    public bool PointShadowEnabled { get; set; }

    /// <summary>
    ///     Replaces the shaded image with the first point light's shadow term: white is lit, black is occluded
    ///     and grey is outside the light's range. Needs <see cref="PointShadowEnabled" />.
    /// </summary>
    public bool PointShadowDebug { get; set; }

    /// <summary>Half-extent of the nearest orthographic sun-shadow cascade, in metres.</summary>
    public float ShadowRadius { get; set; } = 12.0f;

    /// <summary>
    ///     Half-extent of the farthest sun-shadow cascade (terrain / kilometric surroundings), in metres.
    ///     Radii grow geometrically from <see cref="ShadowRadius" /> to this value across
    ///     <see cref="ShadowCascadeCount" /> cascades; a value at or below <see cref="ShadowRadius" /> (the 0
    ///     default) leaves only the near cascade. All cascades share <see cref="ShadowCenter" /> and the same
    ///     2048² map layout; the near cascade keeps the ship crisp and the far one carries terrain self-shadowing.
    /// </summary>
    public float ShadowRadiusFar { get; set; }

    /// <summary>
    ///     Number of sun-shadow cascades, clamped to 1..<see cref="MaxShadowCascades" />. Each cascade is one
    ///     layer of the shadow array; toward its border it cross-fades into the next (coarser) cascade over a
    ///     blend band, so neighbouring resolutions hand over gradually instead of stepping.
    /// </summary>
    public int ShadowCascadeCount { get; set; } = MaxShadowCascades;

    /// <summary>
    ///     Centre of the orthographic shadow cascades in render space. Zero is the camera eye; a viewer that
    ///     wants shadows around a focused vessel places it on the vessel instead (the nearest cascade is only
    ///     24 m across, so at the default orbit distance eye-centred boxes miss the ship entirely).
    /// </summary>
    public float3 ShadowCenter { get; set; }

    /// <summary>
    ///     Additive billboard particles for this frame. <see cref="ParticleCount" /> says how many of the array
    ///     entries are live, so the app can reuse one preallocated array instead of rebuilding it every frame.
    /// </summary>
    public ParticleInstance[] Particles { get; set; } = [];

    /// <summary>Number of valid entries in <see cref="Particles" />; the renderer clamps it to its own capacity.</summary>
    public int ParticleCount { get; set; }

    /// <summary>
    ///     Depth range, in metres, over which a particle fades out as it approaches scene geometry. 0 disables
    ///     the soft fade (particles then end on a hard intersection line).
    /// </summary>
    public float ParticleSoftDistance { get; set; } = 0.35f;

    /// <summary>
    ///     Height of an implicit ground plane in render space, used by the plume terrain interaction. Scenes that
    ///     have real terrain geometry leave <see cref="GroundPlaneEnabled" /> on as well: the plane is the cheap
    ///     analytic fallback the plume can query without reading the depth buffer.
    /// </summary>
    public float GroundPlaneHeight { get; set; }

    /// <summary>Whether the implicit ground plane exists for the plume terrain interaction.</summary>
    public bool GroundPlaneEnabled { get; set; }

    /// <summary>
    ///     Renders the scene once more from a camera mirrored across <see cref="PlanarReflectionHeight" />, so
    ///     surfaces with <see cref="Material.PlanarReflection" /> reflect the actual scene instead of only the
    ///     procedural sky. Costs one half-resolution opaque pass.
    /// </summary>
    public bool PlanarReflectionEnabled { get; set; }

    /// <summary>World-space height of the mirror plane, in metres. The plane is horizontal (normal +Y).</summary>
    public float PlanarReflectionHeight { get; set; } = -0.5f;

    /// <summary>How strongly the planar reflection replaces the environment term, 0..1.</summary>
    public float PlanarReflectionStrength { get; set; } = 0.85f;

    /// <summary>
    ///     Captures the scene once per frame into a six-face probe at <see cref="ReflectionProbePosition" />, so
    ///     surfaces with <see cref="Material.ReflectionProbe" /> reflect the local scene. Costs six small draws.
    /// </summary>
    public bool ReflectionProbeEnabled { get; set; }

    /// <summary>World position of the probe. Put it where reflective objects are, not at the origin by rote.</summary>
    public float3 ReflectionProbePosition { get; set; }

    /// <summary>Far plane of the probe faces; anything beyond it is not captured.</summary>
    public float ReflectionProbeRange { get; set; } = 60.0f;

    /// <summary>How strongly the probe replaces the environment term on flagged surfaces, 0..1.</summary>
    public float ReflectionProbeStrength { get; set; } = 0.9f;

    /// <summary>
    ///     Enables the screen-space reflection pass: a half-resolution-independent ray march over the resolved
    ///     colour and depth buffers, applied to surfaces whose material opts in.
    /// </summary>
    public bool ScreenSpaceReflectionEnabled { get; set; }

    /// <summary>How strongly the screen-space reflection replaces the shaded colour, 0..1.</summary>
    public float ScreenSpaceReflectionStrength { get; set; } = 0.65f;

    /// <summary>Maximum number of engines drawn per frame.</summary>
    public const int MaxPlumes = 50;

    /// <summary>
    ///     Rocket plumes: emission (blackbody colour, pressure-dependent shape, Mach diamonds, turbulence) plus a
    ///     screen-space heat distortion. <see cref="PlumeCount" /> entries are drawn.
    /// </summary>
    public PlumeInstance[] Plumes { get; set; } = new PlumeInstance[MaxPlumes];

    /// <summary>How many entries of <see cref="Plumes" /> are live.</summary>
    public int PlumeCount { get; set; }

    /// <summary>Maximum number of water surfaces (sea-level spheres) drawn per frame.</summary>
    public const int MaxWaterSurfaces = 2;

    /// <summary>
    ///     Ocean / sea surfaces: each entry is a sphere at sea level on a planet. The renderer draws them in a
    ///     full-screen analytic pass right after the atmosphere pass, trimming the water against the drawn
    ///     terrain by depth (near view) or against the mask texture (far / map view).
    /// </summary>
    public WaterSurface[] WaterSurfaces { get; set; } = new WaterSurface[MaxWaterSurfaces];

    /// <summary>How many entries of <see cref="WaterSurfaces" /> are live.</summary>
    public int WaterSurfaceCount { get; set; }

    /// <summary>Seconds fed to the water wave animation (wall clock, like <see cref="PlumeTime" />).</summary>
    public float WaterTime { get; set; }

    /// <summary>Maximum number of per-frame water-surface disturbances (splash rings and hull wakes).</summary>
    public const int MaxWaterDisturbances = 12;

    /// <summary>Water foam disturbances for this frame, camera-relative render space.</summary>
    public WaterDisturbance[] WaterDisturbances { get; set; } = new WaterDisturbance[MaxWaterDisturbances];

    /// <summary>How many entries of <see cref="WaterDisturbances" /> are live.</summary>
    public int WaterDisturbanceCount { get; set; }

    /// <summary>Maximum number of volumetric cloud decks drawn per frame.</summary>
    public const int MaxCloudVolumes = 4;

    /// <summary>
    ///     Volumetric cloud decks (one per cloud-bearing body), drawn by a full-screen analytic shell pass right
    ///     after the ocean pass and before the additive particle / plume passes. Each entry is a sphere-centred
    ///     shell with its own weather-map slot and look parameters; the renderer never sees a planet concept.
    /// </summary>
    public CloudVolume[] CloudVolumes { get; set; } = new CloudVolume[MaxCloudVolumes];

    /// <summary>How many entries of <see cref="CloudVolumes" /> are live.</summary>
    public int CloudVolumeCount { get; set; }

    /// <summary>Maximum number of aurora shells drawn per frame.</summary>
    public const int MaxAuroraVolumes = 2;

    /// <summary>
    ///     Aurora shells (one per aurora-bearing body), drawn by a full-screen analytic shell pass that marches
    ///     an optically thin emissive field at reduced resolution and adds it onto the working HDR target. The
    ///     composite runs before the ocean/cloud passes when <see cref="AuroraVolume.Layer" /> is 0 (camera under
    ///     the cloud deck: clouds attenuate the aurora with their premultiplied alpha) and after the cloud pass
    ///     when it is 1 (camera in orbit: the aurora sits in front of the clouds).
    /// </summary>
    public AuroraVolume[] AuroraVolumes { get; set; } = new AuroraVolume[MaxAuroraVolumes];

    /// <summary>How many entries of <see cref="AuroraVolumes" /> are live.</summary>
    public int AuroraVolumeCount { get; set; }

    /// <summary>Maximum number of reentry plasma shells drawn per frame.</summary>
    public const int MaxPlasmas = 4;

    /// <summary>
    ///     Craft wrapped in reentry plasma; the renderer draws the Firefly-style airstream map and mesh passes
    ///     for every <see cref="SceneObject" /> whose <see cref="SceneObject.PlasmaGroup" /> matches (1-based).
    /// </summary>
    public PlasmaInstance[] Plasmas { get; set; } = new PlasmaInstance[MaxPlasmas];

    /// <summary>How many entries of <see cref="Plasmas" /> are live.</summary>
    public int PlasmaCount { get; set; }

    /// <summary>
    ///     Which renderer draws <see cref="Plumes" />. Defaults to the Waterfall-style layered cones: the solver is
    ///     kept as the comparison path (<c>--plume-solver</c>) and still owns the whole compute chain when selected.
    /// </summary>
    public PlumeStyle Plume { get; set; } = PlumeStyle.Waterfall;

    /// <summary>Seconds since the plume started; the frame loop feeds it so the turbulence scrolls.</summary>
    public float PlumeTime { get; set; }

    /// <summary>
    ///     Unit direction the craft moves relative to the air, in render space (zero = no wind). Shared by the
    ///     blackbody surface-heat gradient and the shock/plasma shell; the extractor fills it from the vessel's
    ///     relative air velocity.
    /// </summary>
    public float3 ReentryWind { get; set; }

    /// <summary>
    ///     Screen-space refraction strength for blended surfaces: how far the scene lookup is pushed by the
    ///     surface normal. 0 turns refraction off and leaves plain alpha blending.
    /// </summary>
    public float TransparentRefraction { get; set; } = 1.0f;

    /// <summary>How much of the shadow term to apply; 0 disables occlusion visually.</summary>
    public float ShadowStrength { get; set; } = 1.0f;

    /// <summary>The directional light that drives the shadow map, or null when the scene has none.</summary>
    public Light? ShadowCaster
    {
        get
        {
            foreach (var light in Lights)
                if (light.Type == LightType.Directional)
                    return light;

            return null;
        }
    }
}