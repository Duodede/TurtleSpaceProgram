using System.Runtime.InteropServices;
using Brutal.Numerics;

namespace TSP.Render;

/// <summary>
///     A one-dimensional parameter curve keyed on the normalised atmospheric density that drives the Waterfall-style
///     plume. The keys are sorted by density and values in between are linearly interpolated; before the first and
///     after the last key the curve is clamped. Evaluation is a pure function and allocates nothing, which is what
///     lets the per-frame push-constant builder call it dozens of times without touching the GC.
/// </summary>
public readonly struct WaterfallCurve
{
    /// <summary>One control point: the density at which a parameter takes <see cref="Value" />.</summary>
    public readonly struct Key
    {
        /// <summary>Normalised atmospheric density, 0 = vacuum, 1 = sea level.</summary>
        public readonly float Density;

        /// <summary>Parameter value at <see cref="Density" />.</summary>
        public readonly float Value;

        public Key(float density, float value)
        {
            Density = density;
            Value = value;
        }
    }

    // Null for a constant curve; the keys are shared with the template that owns them and never mutated.
    private readonly Key[]? _keys;
    private readonly float _constant;

    /// <summary>
    ///     Builds a curve from keys sorted by density (ascending). The array is stored as given rather than copied:
    ///     curves live in the static templates, which are built once and never mutated afterwards.
    /// </summary>
    public WaterfallCurve(params Key[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        if (keys.Length == 0)
        {
            _keys = [];
            _constant = 0.0f;
            return;
        }

        for (var i = 1; i < keys.Length; i++)
        {
            if (keys[i].Density < keys[i - 1].Density)
                throw new ArgumentException("WaterfallCurve keys must be sorted by density.", nameof(keys));
        }

        _keys = keys;
        _constant = keys[0].Value;
    }

    private WaterfallCurve(float value)
    {
        _keys = null;
        _constant = value;
    }

    /// <summary>A curve that returns the same value for every density.</summary>
    public static WaterfallCurve Constant(float value) => new(value);

    /// <summary>Number of keyframes; zero for a constant curve.</summary>
    public int KeyCount => _keys?.Length ?? 0;

    /// <summary>Value of the curve at <paramref name="density" />, linear between keys and clamped at the ends.</summary>
    public float Evaluate(float density)
    {
        var keys = _keys;
        if (keys is null || keys.Length == 0)
            return _constant;

        if (density <= keys[0].Density)
            return keys[0].Value;

        var last = keys.Length - 1;
        if (density >= keys[last].Density)
            return keys[last].Value;

        for (var i = 1; i <= last; i++)
        {
            var upper = keys[i];
            if (density > upper.Density)
                continue;

            var lower = keys[i - 1];
            var width = upper.Density - lower.Density;
            var t = width > 1.0e-6f ? (density - lower.Density) / width : 1.0f;
            return lower.Value + ((upper.Value - lower.Value) * t);
        }

        return keys[last].Value;
    }
}

/// <summary>
///     A colour pair that itself depends on the atmospheric density: <see cref="Start" /> is the colour in vacuum
///     (d = 0) and <see cref="End" /> the colour at sea level (d = 1). Each layer owns two of these - one for the
///     tint at the exit plane and one for the tail - so both the axial gradient and the density response come from
///     one struct.
/// </summary>
public readonly struct WaterfallTint
{
    /// <summary>Linear RGB in vacuum (d = 0).</summary>
    public readonly float3 Start;

    /// <summary>Linear RGB at sea level (d = 1).</summary>
    public readonly float3 End;

    public WaterfallTint(float3 start, float3 end)
    {
        Start = start;
        End = end;
    }

    /// <summary>Linear RGB at <paramref name="density" />.</summary>
    public float3 Evaluate(float density)
    {
        var t = Math.Clamp(density, 0.0f, 1.0f);
        return Start + ((End - Start) * t);
    }

    /// <summary>A tint that does not respond to the ambient pressure.</summary>
    public static WaterfallTint Constant(float3 color) => new(color, color);
}

/// <summary>
///     One cone of the plume. A layer is a complete parameter set for the additive shader: the expansion profile,
///     the opacity/tint/noise/fade terms, its size relative to the nozzle, its response to the shape-driven shock
///     train, and the scrolling noise motion. Every scalar is a <see cref="WaterfallCurve" /> keyed on the normalised
///     atmospheric density, so changing the ambient pressure moves the vertices on the next frame with no simulation
///     state in between.
/// </summary>
public sealed class WaterfallLayer
{
    /// <summary>Debug name: "core", "sheath", "shock" or "glow".</summary>
    public string Name = string.Empty;

    /// <summary>Constant radial bulge, in nozzle-exit radii.</summary>
    public WaterfallCurve ExpandOffset;

    /// <summary>Linear radial expansion along the cone, in nozzle-exit radii.</summary>
    public WaterfallCurve ExpandLinear;

    /// <summary>Quadratic radial expansion along the cone, in nozzle-exit radii.</summary>
    public WaterfallCurve ExpandSquare;

    /// <summary>Saturating expansion that acts near the exit plane, in nozzle-exit radii.</summary>
    public WaterfallCurve ExpandBounded;

    /// <summary>Opacity gradient exponent along the cone.</summary>
    public WaterfallCurve Falloff;

    /// <summary>Where the opacity gradient starts, as a fraction of the cone.</summary>
    public WaterfallCurve FalloffStart;

    /// <summary>Exponent of the start-to-end tint blend.</summary>
    public WaterfallCurve TintFalloff;

    /// <summary>Emission gain of the layer.</summary>
    public WaterfallCurve Brightness;

    /// <summary>Fresnel exponent (rim glow).</summary>
    public WaterfallCurve Fresnel;

    /// <summary>Inverted Fresnel exponent (bright centre).</summary>
    public WaterfallCurve FresnelInvert;

    /// <summary>Noise contrast, 0 = flat grey, 1 = the texture as authored.</summary>
    public WaterfallCurve Noise;

    /// <summary>Reserved for a Fresnel term keyed on the noise; the current shader does not read it.</summary>
    public WaterfallCurve NoiseFresnel;

    /// <summary>Axial fade-in length, as a fraction of the cone.</summary>
    public WaterfallCurve FadeIn;

    /// <summary>Tail fade-out length, as a fraction of the cone.</summary>
    public WaterfallCurve FadeOut;

    /// <summary>Circumferential rib count.</summary>
    public WaterfallCurve Symmetry;

    /// <summary>Circumferential rib strength, 0 = smooth tube.</summary>
    public WaterfallCurve SymmetryStrength;

    /// <summary>Nozzle-exit radius multiplier (Waterfall's x/z scaleOffset).</summary>
    public WaterfallCurve RadiusScale;

    /// <summary>Visible length multiplier (Waterfall's y scaleOffset).</summary>
    public WaterfallCurve LengthScale;

    /// <summary>Circumferential noise scroll speed, tiles per second.</summary>
    public WaterfallCurve SpeedU;

    /// <summary>Axial noise scroll speed, tiles per second.</summary>
    public WaterfallCurve SpeedV;

    /// <summary>Noise tiling across the circumference.</summary>
    public WaterfallCurve TileU;

    /// <summary>Noise tiling along the cone.</summary>
    public WaterfallCurve TileV;

    /// <summary>Tint at the exit plane, already density dependent.</summary>
    public WaterfallTint StartTint;

    /// <summary>Tint at the tail, already density dependent.</summary>
    public WaterfallTint EndTint;

    /// <summary>Radiance clamp handed to the shader.</summary>
    public WaterfallCurve ClipBrightness;

    /// <summary>
    ///     Scale applied to the physical boundary-wave amplitude (<see cref="PlumeOutline.Amplitude" />) for this
    ///     layer. One for the core, less for the wider/softer layers and zero for the nozzle glow, so the silhouette
    ///     ripples while the throat stays round.
    /// </summary>
    public float ShockResponse;

    /// <summary>
    ///     Shock layer marker. The physical outline now supplies the wave; this entry is retained so the template
    ///     shape and layer count stay stable, and <see cref="WaterfallPlume.BuildDraws" /> never emits it.
    /// </summary>
    public bool IsShock;
}

/// <summary>
///     The parameter sets: five layers per propellant family (core, sheath, haze, shock, glow), and the density
///     mapping every curve is keyed on. The shock entry is a placeholder kept for layer-count and
///     <see cref="WaterfallLayer.IsShock" /> compatibility; the boundary wave now comes from
///     <see cref="PlumeOutline" />. The other four are drawn. The initial values follow Waterfall's kerolox template
///     where that template has a meaningful number (expansion at the top and bottom of the density range, falloff at
///     sea level and in vacuum, noise gain) but the units are converted to this project: expansion is a multiple of
///     the nozzle exit radius, so 0 at sea level and 1.2-2.5 in vacuum, rather than Waterfall's model-space offsets.
/// </summary>
public static class WaterfallTemplates
{
    /// <summary>
    ///     Waterfall's <c>Settings.AtmosphereDensityExponent</c>: the density axis is
    ///     <c>pow(clamp(pressureAtm, 0, 1), 0.5128)</c>. Sub-linear, so the first part of the climb out of the
    ///     atmosphere already changes the plume noticeably.
    /// </summary>
    public const float AtmosphereExponent = 0.5128f;

    /// <summary>Layers in every template: core, sheath, haze, shock, glow.</summary>
    public const int LayerCount = 5;

    /// <summary>
    ///     Legacy count of shock cells per template. The shape-driven path no longer emits one cone per cell (the
    ///     cell count now comes from <see cref="WaterfallPlume.ShockCells" />); the constant is kept so existing
    ///     callers and tests still compile.
    /// </summary>
    public const int ShockCellCount = 4;

    // Built once. The arrays are shared by every plume of that fuel: callers must not mutate them, but they are
    // also exactly what keeps BuildDraws allocation free on the frame path.
    private static readonly WaterfallLayer[] KeroseneLayers = Build(FuelType.Kerosene);
    private static readonly WaterfallLayer[] MethaloxLayers = Build(FuelType.Methalox);
    private static readonly WaterfallLayer[] HydroloxLayers = Build(FuelType.Hydrolox);
    private static readonly WaterfallLayer[] HypergolicLayers = Build(FuelType.Hypergolic);
    private static readonly WaterfallLayer[] SolidLayers = Build(FuelType.Solid);

    /// <summary>
    ///     The five layers for a propellant. The returned array is cached and shared, so treat it as read-only;
    ///     this is what lets <see cref="WaterfallPlume.BuildDraws" /> stay allocation free.
    /// </summary>
    public static WaterfallLayer[] For(FuelType fuel) =>
        fuel switch
        {
            FuelType.Kerosene => KeroseneLayers,
            FuelType.Methalox => MethaloxLayers,
            FuelType.Hydrolox => HydroloxLayers,
            FuelType.Hypergolic => HypergolicLayers,
            FuelType.Solid => SolidLayers,
            _ => KeroseneLayers,
        };

    /// <summary>
    ///     Normalised atmospheric density used as the curve axis: 0 in vacuum, 1 at one atmosphere. Pressures above
    ///     one atmosphere are clamped, because NozzleParameters only knows the 0..1 ambient range.
    /// </summary>
    public static float AtmosphereDensity(float pressureAtm)
    {
        var pressure = Math.Clamp(pressureAtm, 0.0f, 1.0f);
        return MathF.Pow(pressure, AtmosphereExponent);
    }

    /// <summary>Per-fuel multipliers on top of the shared layer shapes, so the families read differently.</summary>
    private readonly struct FuelProfile
    {
        public readonly float Expansion;
        public readonly float Length;
        public readonly float Brightness;
        public readonly float Noise;
        public readonly float BandBoost;
        public readonly float KelvinShift;

        public FuelProfile(float expansion, float length, float brightness, float noise, float bandBoost, float kelvinShift)
        {
            Expansion = expansion;
            Length = length;
            Brightness = brightness;
            Noise = noise;
            BandBoost = bandBoost;
            KelvinShift = kelvinShift;
        }
    }

    private static WaterfallLayer[] Build(FuelType fuel)
    {
        var profile = Profile(fuel);
        return
        [
            Core(fuel, profile),
            Sheath(fuel, profile),
            Haze(fuel, profile),
            Shock(),
            Glow(fuel, profile),
        ];
    }

    private static FuelProfile Profile(FuelType fuel) =>
        fuel switch
        {
            // Kerosene is the reference: sooty, orange, moderate expansion, heavy afterburning at sea level.
            FuelType.Kerosene => new FuelProfile(1.00f, 1.00f, 1.00f, 1.00f, 1.00f, 0.0f),
            // Methane burns hotter and cleaner: slightly wider and longer, band colour a little stronger.
            FuelType.Methalox => new FuelProfile(1.15f, 1.06f, 1.05f, 1.00f, 1.00f, 250.0f),
            // Hydrogen has no soot: the fattest vacuum plume and the most band-dominated colour.
            FuelType.Hydrolox => new FuelProfile(1.35f, 1.15f, 0.92f, 0.95f, 1.00f, 450.0f),
            // Hypergolics run cooler: a tighter, pinker plume.
            FuelType.Hypergolic => new FuelProfile(0.92f, 0.95f, 0.98f, 1.05f, 1.00f, -350.0f),
            // Solids are smoky and bright: short, wide, noisy, and the continuum dominates the colour.
            FuelType.Solid => new FuelProfile(0.80f, 0.88f, 1.25f, 1.20f, 0.80f, -150.0f),
            _ => new FuelProfile(1.00f, 1.00f, 1.00f, 1.00f, 1.00f, 0.0f),
        };

    /// <summary>
    ///     The bright, short inner cone. In the layered look this is the only layer allowed to go near white-hot: it
    ///     is deliberately short (about forty percent of the visible length at sea level), narrow, and clipped low, so
    ///     the saturated area stays a small knot around the axis instead of a full-width white slab.
    /// </summary>
    private static WaterfallLayer Core(FuelType fuel, in FuelProfile p) =>
        new()
        {
            Name = "core",
            IsShock = false,
            ShockResponse = 1.00f,
            ExpandOffset = WaterfallCurve.Constant(0.0f),
            ExpandLinear = Curve((0.0f, 0.30f * p.Expansion), (0.5f, 0.12f * p.Expansion), (1.0f, 0.02f)),
            ExpandSquare = WaterfallCurve.Constant(0.02f),
            ExpandBounded = WaterfallCurve.Constant(0.05f),
            Falloff = Curve((0.0f, 0.80f), (0.5f, 1.05f), (1.0f, 1.30f)),
            FalloffStart = WaterfallCurve.Constant(0.0f),
            TintFalloff = WaterfallCurve.Constant(0.85f),
            Brightness = Curve(
                (0.0f, 0.68f * p.Brightness),
                (0.5f, 0.82f * p.Brightness),
                (1.0f, 0.90f * p.Brightness)
            ),
            Fresnel = Curve((0.0f, 0.55f), (0.5f, 0.85f), (1.0f, 1.15f)),
            FresnelInvert = WaterfallCurve.Constant(0.0f),
            Noise = Curve((0.0f, 0.45f * p.Noise), (1.0f, 0.65f * p.Noise)),
            NoiseFresnel = WaterfallCurve.Constant(0.0f),
            FadeIn = Curve((0.0f, 0.025f), (1.0f, 0.05f)),
            // The tail fade is the last `fadeOut` of the cone and it cuts towards the silhouette, not across the
            // whole tube. A long span (0.78 at sea level used to be the value) starts eating the flame at a fifth
            // of its length, which is what made the plume look like a stub; these values keep the body solid to
            // the last third and let the silhouette close over the tail.
            FadeOut = Curve((0.0f, 0.62f), (1.0f, 0.50f)),
            Symmetry = WaterfallCurve.Constant(0.0f),
            SymmetryStrength = WaterfallCurve.Constant(0.0f),
            RadiusScale = Curve((0.0f, 0.90f), (1.0f, 1.02f)),
            // Layer lengths are a fixed fraction of the physical mixing length now (the base is shape.PlumeLength,
            // floored at the authored length so the sea-level cone is not shortened below the old one, and scaled
            // by the display gain in BuildDraws). Core 0.55, sheath 1.35, haze 1.60, glow 0.10.
            LengthScale = WaterfallCurve.Constant(0.55f),
            SpeedU = WaterfallCurve.Constant(0.0f),
            SpeedV = Curve((0.0f, 30.0f), (1.0f, 46.0f)),
            TileU = Curve((0.0f, 2.5f), (1.0f, 3.0f)),
            TileV = Curve((0.0f, 1.6f), (1.0f, 2.2f)),
            // The sea-level tint is pushed down to ~2200 K so the dense-air core reads orange instead of a generic
            // pink-white; the vacuum tint keeps the radical bands, which is what makes hydrolox blue up there.
            StartTint = Tint(fuel, p, 3600.0f, 4200.0f, 1.00f, 0.10f),
            EndTint = Tint(fuel, p, 2200.0f, 1600.0f, 1.00f, 0.14f),
            ClipBrightness = WaterfallCurve.Constant(1.9f),
        };

    /// <summary>
    ///     The long, dim outer sheath. In vacuum its linear expansion is around two exit radii, so the tail opens
    ///     into a cone; at sea level the same term shrinks and the ambient gas confines it to a tighter jet. It is
    ///     the warm orange envelope around the white core at sea level, so its brightness no longer collapses to
    ///     almost nothing at d = 1.
    /// </summary>
    private static WaterfallLayer Sheath(FuelType fuel, in FuelProfile p) =>
        new()
        {
            Name = "sheath",
            IsShock = false,
            ShockResponse = 0.80f,
            ExpandOffset = WaterfallCurve.Constant(0.0f),
            ExpandLinear = Curve(
                (0.0f, 2.10f * p.Expansion),
                (0.3f, 1.35f * p.Expansion),
                (0.6f, 0.55f * p.Expansion),
                (0.8f, 0.08f * p.Expansion),
                (1.0f, 0.0f)
            ),
            ExpandSquare = Curve((0.0f, 0.55f * p.Expansion), (0.5f, 0.20f * p.Expansion), (1.0f, 0.16f)),
            ExpandBounded = Curve((0.0f, 0.50f * p.Expansion), (0.6f, 0.34f * p.Expansion), (1.0f, 0.40f)),
            Falloff = Curve((0.0f, 0.90f), (0.5f, 1.00f), (1.0f, 1.10f)),
            FalloffStart = Curve((0.0f, 0.04f), (1.0f, 0.02f)),
            TintFalloff = Curve((0.0f, 1.45f), (1.0f, 0.95f)),
            // Same density response as Waterfall's redVacEffect, but with a warm floor at sea level: the orange
            // envelope is what the eye needs around the saturated core, so it stays visible instead of fading out
            // completely at d = 1.
            Brightness = Curve(
                (0.0f, 0.38f * p.Brightness),
                (0.5f, 0.32f * p.Brightness),
                (0.8f, 0.27f * p.Brightness),
                (1.0f, 0.26f * p.Brightness)
            ),
            Fresnel = Curve((0.0f, 1.50f), (0.5f, 1.05f), (1.0f, 0.85f)),
            FresnelInvert = Curve((0.0f, 0.35f), (1.0f, 0.10f)),
            Noise = Curve((0.0f, 0.75f * p.Noise), (1.0f, 0.95f * p.Noise)),
            NoiseFresnel = WaterfallCurve.Constant(0.0f),
            FadeIn = Curve((0.0f, 0.045f), (1.0f, 0.020f)),
            // Keep the mid/tail bright enough for the explicit shock stations (the old 0.80 tail fade started at
            // 20% of the cone and killed the third station); the silhouette still closes along the last third. The
            // vacuum end keeps a slightly shorter fade so the huge unconfined cone does not turn into a floodlight.
            FadeOut = Curve((0.0f, 0.80f), (0.30f, 0.38f), (0.54f, 0.34f), (1.0f, 0.32f)),
            Symmetry = WaterfallCurve.Constant(0.0f),
            SymmetryStrength = WaterfallCurve.Constant(0.0f),
            RadiusScale = Curve((0.0f, 1.32f), (1.0f, 1.49f)),
            LengthScale = WaterfallCurve.Constant(1.35f),
            SpeedU = Curve((0.0f, 0.18f), (1.0f, 0.24f)),
            SpeedV = Curve((0.0f, 26.0f), (1.0f, 22.0f)),
            TileU = Curve((0.0f, 2.6f), (1.0f, 3.6f)),
            TileV = Curve((0.0f, 1.2f), (1.0f, 1.9f)),
            StartTint = Tint(fuel, p, 3000.0f, 1750.0f, 0.90f, 0.10f),
            EndTint = Tint(fuel, p, 2000.0f, 1250.0f, 0.85f, 0.12f),
            ClipBrightness = WaterfallCurve.Constant(1.5f),
        };

    /// <summary>
    ///     The outer haze: the widest, dimmest, noisiest layer, with almost no readable edge. It exists so the cone
    ///     dissolves into a soft halo instead of ending on a silhouette; its radial fade is intentionally gentle and
    ///     its brightness is an order of magnitude below the core. In vacuum it is dimmer still, which is what keeps
    ///     the blue cone from reading as a flat cut-out.
    /// </summary>
    private static WaterfallLayer Haze(FuelType fuel, in FuelProfile p) =>
        new()
        {
            Name = "haze",
            IsShock = false,
            ShockResponse = 0.50f,
            ExpandOffset = WaterfallCurve.Constant(0.0f),
            ExpandLinear = Curve(
                (0.0f, 2.80f * p.Expansion),
                (0.3f, 1.90f * p.Expansion),
                (0.6f, 0.90f * p.Expansion),
                (0.8f, 0.20f * p.Expansion),
                (1.0f, 0.04f)
            ),
            ExpandSquare = Curve((0.0f, 0.70f * p.Expansion), (0.5f, 0.30f * p.Expansion), (1.0f, 0.14f)),
            ExpandBounded = Curve((0.0f, 0.55f * p.Expansion), (0.6f, 0.36f * p.Expansion), (1.0f, 0.40f)),
            Falloff = Curve((0.0f, 0.80f), (0.5f, 0.95f), (1.0f, 1.15f)),
            FalloffStart = WaterfallCurve.Constant(0.02f),
            TintFalloff = Curve((0.0f, 1.70f), (1.0f, 1.25f)),
            Brightness = Curve((0.0f, 0.09f * p.Brightness), (0.5f, 0.095f * p.Brightness), (1.0f, 0.09f * p.Brightness)),
            Fresnel = Curve((0.0f, 0.55f), (0.5f, 0.50f), (1.0f, 0.45f)),
            FresnelInvert = Curve((0.0f, 0.90f), (1.0f, 0.60f)),
            Noise = Curve((0.0f, 1.00f * p.Noise), (1.0f, 1.00f * p.Noise)),
            NoiseFresnel = WaterfallCurve.Constant(0.0f),
            FadeIn = Curve((0.0f, 0.08f), (1.0f, 0.05f)),
            FadeOut = Curve((0.0f, 0.92f), (0.30f, 0.42f), (0.54f, 0.38f), (1.0f, 0.36f)),
            Symmetry = WaterfallCurve.Constant(0.0f),
            SymmetryStrength = WaterfallCurve.Constant(0.0f),
            RadiusScale = Curve((0.0f, 1.42f), (1.0f, 1.68f)),
            LengthScale = WaterfallCurve.Constant(1.60f),
            SpeedU = Curve((0.0f, 0.35f), (1.0f, 0.45f)),
            SpeedV = Curve((0.0f, 18.0f), (1.0f, 14.0f)),
            TileU = Curve((0.0f, 1.6f), (1.0f, 2.2f)),
            TileV = Curve((0.0f, 0.9f), (1.0f, 1.3f)),
            StartTint = Tint(fuel, p, 2600.0f, 1600.0f, 0.55f, 0.06f),
            EndTint = Tint(fuel, p, 1700.0f, 1100.0f, 0.55f, 0.08f),
            ClipBrightness = WaterfallCurve.Constant(1.0f),
        };

    /// <summary>
    ///     Placeholder template layer. The shock train is now the physical boundary wave computed by
    ///     <see cref="PlumeOutline" /> and applied to the four drawn layers, so this entry carries no parameters the
    ///     renderer reads; it is kept only to preserve the five-layer template shape and <see cref="WaterfallLayer.IsShock" />.
    /// </summary>
    private static WaterfallLayer Shock() =>
        new()
        {
            Name = "shock",
            IsShock = true,
            ShockResponse = 0.00f,
            ExpandOffset = WaterfallCurve.Constant(0.0f),
            ExpandLinear = WaterfallCurve.Constant(0.0f),
            ExpandSquare = WaterfallCurve.Constant(0.0f),
            ExpandBounded = WaterfallCurve.Constant(0.0f),
            Falloff = WaterfallCurve.Constant(1.0f),
            FalloffStart = WaterfallCurve.Constant(0.0f),
            TintFalloff = WaterfallCurve.Constant(1.0f),
            Brightness = WaterfallCurve.Constant(0.0f),
            Fresnel = WaterfallCurve.Constant(1.0f),
            FresnelInvert = WaterfallCurve.Constant(0.0f),
            Noise = WaterfallCurve.Constant(0.0f),
            NoiseFresnel = WaterfallCurve.Constant(0.0f),
            FadeIn = WaterfallCurve.Constant(0.0f),
            FadeOut = WaterfallCurve.Constant(1.0f),
            Symmetry = WaterfallCurve.Constant(0.0f),
            SymmetryStrength = WaterfallCurve.Constant(0.0f),
            RadiusScale = WaterfallCurve.Constant(1.0f),
            LengthScale = WaterfallCurve.Constant(1.0f),
            SpeedU = WaterfallCurve.Constant(0.0f),
            SpeedV = WaterfallCurve.Constant(0.0f),
            TileU = WaterfallCurve.Constant(1.0f),
            TileV = WaterfallCurve.Constant(1.0f),
            StartTint = WaterfallTint.Constant(new float3(1.0f)),
            EndTint = WaterfallTint.Constant(new float3(1.0f)),
            ClipBrightness = WaterfallCurve.Constant(1.0f),
        };

    /// <summary>The very short bright collar at the nozzle, which fills the gap the core leaves at the exit plane.</summary>
    private static WaterfallLayer Glow(FuelType fuel, in FuelProfile p) =>
        new()
        {
            Name = "glow",
            IsShock = false,
            ShockResponse = 0.00f,
            ExpandOffset = WaterfallCurve.Constant(0.0f),
            ExpandLinear = Curve((0.0f, 0.22f), (1.0f, 0.06f)),
            ExpandSquare = WaterfallCurve.Constant(0.0f),
            ExpandBounded = Curve((0.0f, 0.06f), (1.0f, 0.02f)),
            Falloff = Curve((0.0f, 0.7f), (1.0f, 1.0f)),
            FalloffStart = WaterfallCurve.Constant(0.0f),
            TintFalloff = WaterfallCurve.Constant(0.80f),
            Brightness = Curve((0.0f, 0.42f * p.Brightness), (1.0f, 0.70f * p.Brightness)),
            Fresnel = Curve((0.0f, 0.40f), (1.0f, 1.10f)),
            FresnelInvert = Curve((0.0f, 0.35f), (1.0f, 0.0f)),
            Noise = Curve((0.0f, 0.20f * p.Noise), (1.0f, 0.40f * p.Noise)),
            NoiseFresnel = WaterfallCurve.Constant(0.0f),
            FadeIn = WaterfallCurve.Constant(0.0f),
            FadeOut = Curve((0.0f, 0.90f), (1.0f, 0.65f)),
            Symmetry = WaterfallCurve.Constant(0.0f),
            SymmetryStrength = WaterfallCurve.Constant(0.0f),
            RadiusScale = Curve((0.0f, 0.78f), (1.0f, 0.64f)),
            LengthScale = WaterfallCurve.Constant(0.10f),
            SpeedU = WaterfallCurve.Constant(0.50f),
            SpeedV = WaterfallCurve.Constant(60.0f),
            TileU = WaterfallCurve.Constant(2.0f),
            TileV = WaterfallCurve.Constant(1.2f),
            StartTint = Tint(fuel, p, 4200.0f, 2500.0f, 1.00f, 0.10f),
            EndTint = Tint(fuel, p, 2800.0f, 1600.0f, 0.90f, 0.12f),
            ClipBrightness = WaterfallCurve.Constant(1.6f),
        };

    /// <summary>
    ///     Linear RGB for one axial end of a layer, derived entirely from the existing colour model:
    ///     <see cref="RocketPlume.Blackbody" /> is the soot continuum at the given temperature and
    ///     <see cref="RocketPlume.BandColor" /> / <see cref="RocketPlume.Bands" /> carry the radical bands (which are
    ///     what make hydrolox blue and hypergolics pink). The band share comes straight out of the fuel's band
    ///     fraction, so no new hues are invented here.
    /// </summary>
    private static float3 PlumeColor(FuelType fuel, float kelvin, float bandBoost)
    {
        var continuum = RocketPlume.Blackbody(kelvin);
        continuum *= 1.0f / MathF.Max(Luminance(continuum), 1.0e-4f);

        var band = RocketPlume.BandColor(fuel);
        band *= 1.0f / MathF.Max(Luminance(band), 1.0e-4f);

        // Bands() is BandColor premultiplied by the band fraction, so its luminance is exactly that fraction.
        var share = Math.Clamp(Luminance(RocketPlume.Bands(fuel)) * bandBoost, 0.0f, 1.0f);
        return (continuum * (1.0f - share)) + (band * share);
    }

    private static WaterfallTint Tint(
        FuelType fuel,
        in FuelProfile p,
        float vacuumKelvin,
        float seaKelvin,
        float vacuumBandBoost,
        float seaBandBoost
    ) =>
        new(
            PlumeColor(fuel, vacuumKelvin + p.KelvinShift, vacuumBandBoost * p.BandBoost),
            PlumeColor(fuel, seaKelvin + p.KelvinShift, seaBandBoost * p.BandBoost)
        );

    private static float Luminance(float3 color) =>
        (0.2126f * color.X) + (0.7152f * color.Y) + (0.0722f * color.Z);

    private static WaterfallCurve Curve(params (float Density, float Value)[] keys)
    {
        var converted = new WaterfallCurve.Key[keys.Length];
        for (var i = 0; i < keys.Length; i++)
            converted[i] = new WaterfallCurve.Key(keys[i].Density, keys[i].Value);

        return new WaterfallCurve(converted);
    }
}

/// <summary>
///     Per-layer push constants: thirteen <c>vec4</c>s (208 bytes) and byte-for-byte identical to the
///     <c>WaterfallPush</c> block in <c>ShaderSources.WaterfallPlume.cs</c>. This is larger than the 128 bytes
///     Vulkan guarantees, so the renderer must check <c>maxPushConstantsSize</c> and refuse to start instead of
///     silently truncating the constants.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct WaterfallPlumeConstants
{
    /// <summary>Bytes uploaded per draw; must match sizeof(WaterfallPlumeConstants) and the GLSL block.</summary>
    public const int SizeOf = 208;

    /// <summary>Exit plane centre in render space, w = visible length in metres.</summary>
    public float4 Head;

    /// <summary>Exhaust axis (unit), w = nozzle-exit radius in metres.</summary>
    public float4 Dir;

    /// <summary>Camera position in render space, w = time in seconds.</summary>
    public float4 Cam;

    /// <summary>expandOffset, expandLinear, expandSquare, expandBounded.</summary>
    public float4 Shape;

    /// <summary>falloff, falloffStart, tintFalloff, brightness.</summary>
    public float4 Optics;

    /// <summary>fresnel, fresnelInvert, noise, max drawn radius (metres, for the end-on radial coordinate).</summary>
    public float4 Fresnel;

    /// <summary>fadeIn, fadeOut, symmetry, symmetryStrength.</summary>
    public float4 Fade;

    /// <summary>speedU, speedV, tileU, tileV.</summary>
    public float4 Motion;

    /// <summary>Linear RGB tint at the exit plane, w = radiance clamp.</summary>
    public float4 Tint0;

    /// <summary>Linear RGB tint at the tail, w = noise seed.</summary>
    public float4 Tint1;

    /// <summary>Signed wave amplitude (dimensionless), cell length (m), spreading rate, decay length (m).</summary>
    public float4 Outline;

    /// <summary>Downstream positions of the four explicit shock stations, metres from the exit plane.</summary>
    public float4 ShockPositions;

    /// <summary>Strength of each shock station (0..1); zero outside the supersonic core and in vacuum.</summary>
    public float4 ShockStrengths;
}

/// <summary>
///     Packs one frame's plume layers into push constants. The CPU side is deliberately dumb: it evaluates the
///     template curves at the current ambient density and writes the thirteen vectors; all shaping, shading and
///     fading happen in the shader. No allocation, no state, no scene graph.
/// </summary>
public static class WaterfallPlume
{
    /// <summary>
    ///     Display gain on the physical mixing length. The analytic mixing length is the length at which the
    ///     exhaust has mixed out, which is shorter than the visible flame a player reads as "the engine is
    ///     burning"; the authored <see cref="PlumeInstance.Length" /> is the vacuum reference, so it is the floor
    ///     and this gain stretches both ends together. 1.60 (was 1.20) is what makes the sea-level plume of the
    ///     stock engine clearly longer than its bell instead of a stub, and the vacuum plume correspondingly
    ///     longer. The physical mixing length still varies with pressure, so the vacuum plume stays the longest.
    /// </summary>
    public const float DisplayLengthGain = 1.60f;

    /// <summary>
    ///     Extra visible-length gain for an engine burning in air. Sea-level plumes read too stubby against the
    ///     bell, so the in-atmosphere flame is doubled (1 atm → 2.0); the gain fades linearly to 1.0 in vacuum,
    ///     where the mixing-length envelope already gives the longest plume.
    /// </summary>
    public static float AtmosphereLengthGain(float pressureAtm) =>
        1.0f + Math.Clamp(pressureAtm, 0.0f, 1.0f);

    /// <summary>
    ///     Visible display length (metres) before per-layer LengthScale: max(analytic mixing length, authored
    ///     vacuum reference) × <see cref="DisplayLengthGain" /> × <see cref="AtmosphereLengthGain" />.
    /// </summary>
    public static float DisplayLength(in PlumeInstance plume, in PlumeShape shape) =>
        MathF.Max(shape.PlumeLength, MathF.Max(plume.Length, 0.05f))
        * DisplayLengthGain
        * AtmosphereLengthGain(plume.AtmosphericPressure);

    /// <summary>
    ///     Maximum draws one engine can emit: the four drawn layers (core, sheath, haze, glow). The shock train is a
    ///     deformation of those cones now, so it costs no extra draw; the template's shock entry is not drawn.
    /// </summary>
    public const int MaxDrawsPerPlume = WaterfallTemplates.LayerCount - 1;

    /// <summary>
    ///     Fills <paramref name="destination" /> with one constant block per drawn layer and returns how many were
    ///     written. The shape comes from the physical <see cref="PlumeOutline" /> (one per engine per frame) and the
    ///     per-layer response; the camera position is written as given because the scene already works in render
    ///     space. The template's shock entry is never emitted.
    ///     <para>
    ///         <paramref name="softDistance" /> is not packed: the 208-byte block has no spare slot, and the shader
    ///         uses its own fixed soft-intersection width (see <c>ShaderSources.WaterfallPlume.cs</c>).
    ///     </para>
    ///     <para>
    ///         Zero allocation: the templates are static and the only arrays touched are caller-owned.
    ///     </para>
    /// </summary>
    public static int BuildDraws(
        in PlumeInstance plume,
        in PlumeShape shape,
        float time,
        float softDistance,
        float3 cameraPosition,
        Span<WaterfallPlumeConstants> destination
    )
    {
        if (destination.Length == 0)
            return 0;

        var layers = WaterfallTemplates.For(plume.Fuel);
        var density = WaterfallTemplates.AtmosphereDensity(plume.AtmosphericPressure);

        var axis = plume.Direction;
        if (axis.LengthSquared() < 1.0e-12f)
            axis = new float3(0.0f, 1.0f, 0.0f);
        else
            axis = float3.Normalize(axis);

        // Throttle and the light-up transient scale the emission, exactly like the solver path's Emission term:
        // an engine that is shutting down must fade out instead of drawing a full plume until it is cut off.
        var emission = Math.Clamp(plume.EffectiveThrottle, 0.0f, 1.0f)
            * MathF.Max(plume.Ignition.Combustion, 0.0f)
            * MathF.Max(plume.EmissionScale, 0.0f);

        var exitRadius = MathF.Max(plume.ExitRadius, 1.0e-3f);
        var displayLength = DisplayLength(plume, shape);

        // One physical boundary wave and one set of shock stations per engine per frame. Every drawn layer gets the
        // same wavelength, spreading rate, decay and station positions - so the layers stay in phase in physical
        // space - and scales only the amplitude by its ShockResponse, which keeps the wide, soft layers from
        // deforming as hard as the core. The station cut-off is the drawn sheath length (1.35 of the display base):
        // the analytic CoreLength is shorter than the visible gas at sea level and would drop every station past the
        // first, while these stations are inside the gas the camera actually sees.
        var stationReach = displayLength * 1.35f;
        var outline = PlumeOutline.Compute(plume, shape, stationReach);

        var count = 0;
        for (var layerIndex = 0; layerIndex < layers.Length && count < destination.Length; layerIndex++)
        {
            var layer = layers[layerIndex];
            if (layer.IsShock)
                continue;

            var layerBrightness = layer.Brightness.Evaluate(density) * emission;
            if (layerBrightness <= 1.0e-5f)
                continue;

            var layerLength = displayLength * layer.LengthScale.Evaluate(density);
            var layerOutline = outline.Scaled(layer.ShockResponse);

            destination[count++] = Pack(
                layer,
                density,
                plume.Position,
                axis,
                layerLength,
                exitRadius,
                time,
                cameraPosition,
                layerBrightness,
                layerOutline
            );
        }

        _ = softDistance;
        return count;
    }

    private static WaterfallPlumeConstants Pack(
        WaterfallLayer layer,
        float density,
        float3 apex,
        float3 axis,
        float layerLength,
        float exitRadius,
        float time,
        float3 cameraPosition,
        float brightness,
        in PlumeOutline outline
    )
    {
        var radiusScale = layer.RadiusScale.Evaluate(density);

        return new WaterfallPlumeConstants
        {
            Head = new float4(apex, layerLength),
            Dir = new float4(axis, exitRadius * radiusScale),
            Cam = new float4(cameraPosition, time),
            Shape = new float4(
                layer.ExpandOffset.Evaluate(density),
                layer.ExpandLinear.Evaluate(density),
                layer.ExpandSquare.Evaluate(density),
                layer.ExpandBounded.Evaluate(density)
            ),
            Optics = new float4(
                layer.Falloff.Evaluate(density),
                layer.FalloffStart.Evaluate(density),
                layer.TintFalloff.Evaluate(density),
                brightness
            ),
            Fresnel = new float4(
                layer.Fresnel.Evaluate(density),
                layer.FresnelInvert.Evaluate(density),
                layer.Noise.Evaluate(density),
                MaxDrawnRadius(density, radiusScale, layerLength, exitRadius, outline)
            ),
            Fade = new float4(
                layer.FadeIn.Evaluate(density),
                layer.FadeOut.Evaluate(density),
                layer.Symmetry.Evaluate(density),
                layer.SymmetryStrength.Evaluate(density)
            ),
            Motion = new float4(
                layer.SpeedU.Evaluate(density),
                layer.SpeedV.Evaluate(density),
                layer.TileU.Evaluate(density),
                layer.TileV.Evaluate(density)
            ),
            Tint0 = new float4(layer.StartTint.Evaluate(density), layer.ClipBrightness.Evaluate(density)),
            Tint1 = new float4(layer.EndTint.Evaluate(density), 0.0f),
            Outline = new float4(
                outline.Amplitude,
                outline.CellLength,
                outline.Growth,
                outline.DecayLength
            ),
            ShockPositions = outline.ShockPositions,
            ShockStrengths = outline.ShockStrengths,
        };
    }

    /// <summary>
    ///     Largest radius the drawn cone actually reaches, in metres: the scaled exit radius times the maximum
    ///     envelope over the rings of the mesh (mean downstream growth plus the decaying boundary wave) with the
    ///     turbulent widening's upper bound folded in. The fragment stage normalises the projected radial
    ///     coordinate by it when the eye sits on the axis, so the outer silhouette fades out there exactly as it
    ///     does from the side; reading the cone's true extent instead of guessing it from the tail station keeps
    ///     an interior wave crest from leaving a hard rim.
    /// </summary>
    private static float MaxDrawnRadius(
        float density,
        float radiusScale,
        float layerLength,
        float exitRadius,
        in PlumeOutline outline
    )
    {
        _ = density;

        var amplitude = MathF.Abs(outline.Amplitude);
        var cellLength = MathF.Max(outline.CellLength, 1.0e-4f);
        var decayLength = MathF.Max(outline.DecayLength, 1.0e-4f);
        var waveNumber = (2.0f * MathF.PI) / cellLength;
        var rampWidth = MathF.Max(cellLength * 0.08f, 1.0e-4f);

        // The mesh draws 48 rings; sampling every ring finds the same maximum the vertex stage produces.
        const int Rings = 48;
        var maximum = 1.0f;
        for (var ring = 0; ring <= Rings; ring++)
        {
            var x = (ring / (float)Rings) * layerLength;
            var envelope = 1.0f + (outline.Growth * (x / exitRadius));
            if (amplitude > 0.0f)
            {
                // Mirrors the shader's boundary wave: R/R_e = 1 + g*x/R_e + |A|*G(2*pi*x/lambda)*exp(-x/L_d)*ramp.
                envelope += amplitude
                    * PlumeOutline.NegativeGerstner(waveNumber * x, PlumeWaveSharpness)
                    * MathF.Exp(-x / decayLength)
                    * RocketPlume.SmoothStep(0.0f, rampWidth, x);
            }

            if (envelope > maximum)
                maximum = envelope;
        }

        // The vertex stage multiplies by a turbulent lump of at most ±(0.5 * (0.02 + 0.06 * noise)) = ±4%.
        maximum *= 1.04f;
        return exitRadius * radiusScale * MathF.Max(maximum, 0.05f);
    }

    /// <summary>Gerstner sharpness shared by the shader's boundary wave and <see cref="PlumeOutline" />.</summary>
    private const float PlumeWaveSharpness = 0.35f;
}
