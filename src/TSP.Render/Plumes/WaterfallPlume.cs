using System.Runtime.InteropServices;
using Brutal.Numerics;

namespace TSP.Render;

/// <summary>Which point of an engine's flight envelope a template was authored for.</summary>
public enum WaterfallStage
{
    /// <summary>Sea-level / first-stage plume (dense air, strong shock structure).</summary>
    Lower = 0,

    /// <summary>Vacuum / upper-stage plume (unconfined expansion).</summary>
    Upper = 1,
}

/// <summary>The controllers Waterfall templates drive their curves with.</summary>
public enum WaterfallController
{
    /// <summary>Normalised atmospheric density <c>pow(clamp(pressureAtm, 0, 1), 0.5128)</c>.</summary>
    AtmosphereDepth = 0,

    /// <summary>Engine throttle, 0..1.</summary>
    Throttle = 1,

    /// <summary>
    ///     Waterfall's per-instance Perlin noise controller. Evaluated at 0.5 (the middle of its range) so the
    ///     renderer stays deterministic; the per-instance jitter of the mod is not reproduced.
    /// </summary>
    Random = 2,
}

/// <summary>How a modifier combines its curve value into the property it targets.</summary>
public enum WaterfallCombine
{
    Replace = 0,
    Add = 1,
    Multiply = 2,
    Subtract = 3,
}

/// <summary>Float material properties of Waterfall's "Additive (Dynamic)" shader.</summary>
public enum WaterfallFloatProperty
{
    ExpandOffset = 0,
    ExpandLinear = 1,
    ExpandSquare = 2,
    ExpandBounded = 3,
    Falloff = 4,
    FalloffStart = 5,
    TintFalloff = 6,
    Brightness = 7,
    Fresnel = 8,
    FresnelInvert = 9,
    Noise = 10,
    FadeIn = 11,
    FadeOut = 12,
    Symmetry = 13,
    SymmetryStrength = 14,
    SpeedX = 15,
    SpeedY = 16,
    TileX = 17,
    TileY = 18,
    Seed = 19,
    ClipBrightness = 20,
}

/// <summary>Colour material properties of the dynamic shader.</summary>
public enum WaterfallColorProperty
{
    StartTint = 0,
    EndTint = 1,
}

/// <summary>Which of Waterfall's four modifier families a <see cref="WaterfallModifier" /> is.</summary>
public enum WaterfallModifierKind
{
    Float = 0,
    Color = 1,
    Scale = 2,
    Position = 3,
}

/// <summary>
///     One Waterfall effect modifier: a curve (or three curves for vectors) evaluated from a controller and
///     combined into a material float / colour or the model transform's scale / position. The order of modifiers
///     inside an effect is the order of the cfg file, because <see cref="WaterfallCombine.Replace" /> overwrites
///     whatever ran before it (the templates rely on this: e.g. a <c>falloff</c> Replace after a <c>falloffatmo</c>
///     Replace supersedes it).
/// </summary>
public readonly struct WaterfallModifier
{
    public readonly WaterfallModifierKind Kind;
    public readonly WaterfallController Controller;
    public readonly WaterfallCombine Combine;
    public readonly WaterfallFloatProperty FloatProperty;
    public readonly WaterfallColorProperty ColorProperty;

    /// <summary>Float curve; for vector/colour modifiers the X / R curve.</summary>
    public readonly WaterfallCurve X;

    /// <summary>Y / G curve of vector/colour modifiers.</summary>
    public readonly WaterfallCurve Y;

    /// <summary>Z / B curve of vector/colour modifiers.</summary>
    public readonly WaterfallCurve Z;

    private WaterfallModifier(
        WaterfallModifierKind kind,
        WaterfallController controller,
        WaterfallCombine combine,
        WaterfallFloatProperty floatProperty,
        WaterfallColorProperty colorProperty,
        WaterfallCurve x,
        WaterfallCurve y,
        WaterfallCurve z
    )
    {
        Kind = kind;
        Controller = controller;
        Combine = combine;
        FloatProperty = floatProperty;
        ColorProperty = colorProperty;
        X = x;
        Y = y;
        Z = z;
    }

    /// <summary>A FLOATMODIFIER.</summary>
    public static WaterfallModifier Float(
        WaterfallController controller,
        WaterfallCombine combine,
        WaterfallFloatProperty property,
        string curve
    ) => new(WaterfallModifierKind.Float, controller, combine, property, default, WaterfallCurve.Parse(curve), default, default);

    /// <summary>A COLORMODIFIER (r/g/b curves; the cfg alpha curve is unused by the additive shader).</summary>
    public static WaterfallModifier Color(
        WaterfallController controller,
        WaterfallCombine combine,
        WaterfallColorProperty property,
        string rCurve,
        string gCurve,
        string bCurve
    ) => new(
        WaterfallModifierKind.Color,
        controller,
        combine,
        default,
        property,
        WaterfallCurve.Parse(rCurve),
        WaterfallCurve.Parse(gCurve),
        WaterfallCurve.Parse(bCurve)
    );

    /// <summary>A SCALEMODIFIER on the mesh transform (x, y, z curves).</summary>
    public static WaterfallModifier Scale(
        WaterfallController controller,
        WaterfallCombine combine,
        string xCurve,
        string yCurve,
        string zCurve
    ) => new(
        WaterfallModifierKind.Scale,
        controller,
        combine,
        default,
        default,
        WaterfallCurve.Parse(xCurve),
        WaterfallCurve.Parse(yCurve),
        WaterfallCurve.Parse(zCurve)
    );

    /// <summary>A POSITIONMODIFIER on the mesh transform (template x, y, z where +z is downstream).</summary>
    public static WaterfallModifier Position(
        WaterfallController controller,
        WaterfallCombine combine,
        string xCurve,
        string yCurve,
        string zCurve
    ) => new(
        WaterfallModifierKind.Position,
        controller,
        combine,
        default,
        default,
        WaterfallCurve.Parse(xCurve),
        WaterfallCurve.Parse(yCurve),
        WaterfallCurve.Parse(zCurve)
    );
}

/// <summary>
///     One `fx-cylinder` + "Additive (Dynamic)" EFFECT of a Waterfall template: the model transform offsets, the
///     base material values, and the modifier stack. Values are exactly what the template cfg authored (with the
///     shader's own property defaults filled in for anything the cfg omitted).
/// </summary>
public sealed class WaterfallEffectDef
{
    public string Name = string.Empty;

    /// <summary>MODEL scaleOffset (template metres per mesh unit): x/z radial, y axial length.</summary>
    public float3 Scale = new(1.0f, 1.0f, 1.0f);

    /// <summary>MODEL positionOffset in template space: +x right, +y up, +z downstream (exhaust direction).</summary>
    public float3 Position;

    /// <summary>_StartTint (linear RGB at the nozzle end of the tint gradient).</summary>
    public float3 StartTint = new(1.0f);

    /// <summary>_EndTint (linear RGB at the tail end of the tint gradient).</summary>
    public float3 EndTint = new(1.0f);

    public float ExpandOffset;
    public float ExpandLinear;
    public float ExpandSquare;
    public float ExpandBounded;
    public float Falloff;
    public float FalloffStart;
    public float TintFalloff;
    public float Brightness = 1.0f;
    public float Fresnel;
    public float FresnelInvert;
    public float Noise;
    public float FadeIn;
    public float FadeOut;
    public float Symmetry;
    public float SymmetryStrength = 1.0f;
    public float SpeedX;
    public float SpeedY = 1.0f;
    public float TileX = 1.0f;
    public float TileY = 1.0f;
    public float ClipBrightness = 50.0f;

    /// <summary>Per-effect noise scroll offset (Waterfall's randomizeSeed, made deterministic at extraction).</summary>
    public float Seed = 1.0f;

    /// <summary>
    ///     Which of Waterfall's four tile noise textures this effect referenced (fx-noise-1..4 -> 0..3). The
    ///     shader remaps one octave of the shared PlumeNoise atlas onto that texture's measured mean / contrast.
    /// </summary>
    public int NoiseVariant;

    /// <summary>Modifier stack in cfg order (empty when the template adds none).</summary>
    public WaterfallModifier[] Modifiers = [];
}

/// <summary>One extracted Waterfall template: its name, fuel/stage pairing, source URL and effects.</summary>
public sealed class WaterfallTemplateDef
{
    public WaterfallTemplateDef(
        string name,
        FuelType fuel,
        WaterfallStage stage,
        float referenceScale,
        string sourceUrl,
        WaterfallEffectDef[] effects
    )
    {
        Name = name;
        Fuel = fuel;
        Stage = stage;
        ReferenceScale = referenceScale;
        SourceUrl = sourceUrl;
        Effects = effects;
    }

    /// <summary>Waterfall templateName, e.g. <c>waterfall-kerolox-lower-1</c>.</summary>
    public string Name { get; }

    /// <summary>Propellant family this template was selected for.</summary>
    public FuelType Fuel { get; }

    /// <summary>Lower / upper stage pairing.</summary>
    public WaterfallStage Stage { get; }

    /// <summary>
    ///     Radius of the template's main plume cylinder in template units (from its own scaleOffset, e.g. 0.21 for
    ///     kerolox-lower-1's `plume`, 0.75 for hydrolox-lower-4's MainPlumeDyn). The runtime maps
    ///     <c>exitRadius / ReferenceScale</c> template units to one metre, so the main cylinder starts at the
    ///     engine's nozzle exit radius - the relation ROEngines' per-engine <c>scale</c> values encode.
    /// </summary>
    public float ReferenceScale { get; }

    /// <summary>GitHub permalink to the cfg this data was extracted from.</summary>
    public string SourceUrl { get; }

    /// <summary>Effects in cfg order (all fx-cylinder + Additive (Dynamic)).</summary>
    public WaterfallEffectDef[] Effects { get; }
}

/// <summary>The result of evaluating one effect's modifier stack at the current density and throttle.</summary>
public struct WaterfallEffectState
{
    public float3 Scale;
    public float3 Position;
    public float3 StartTint;
    public float3 EndTint;
    public float ExpandOffset;
    public float ExpandLinear;
    public float ExpandSquare;
    public float ExpandBounded;
    public float Falloff;
    public float FalloffStart;
    public float TintFalloff;
    public float Brightness;
    public float Fresnel;
    public float FresnelInvert;
    public float Noise;
    public float FadeIn;
    public float FadeOut;
    public float Symmetry;
    public float SymmetryStrength;
    public float SpeedX;
    public float SpeedY;
    public float TileX;
    public float TileY;
    public float ClipBrightness;
    public float Seed;
    public float NoiseVariant;
}

/// <summary>
///     The Waterfall template registry: the extracted templates, the density axis and the fuel/stage selection.
///     This replaces the previous hand-authored per-fuel layer tables: every parameter now comes from the
///     Waterfall / RO template cfg files (see <see cref="WaterfallTemplateData" /> and
///     `tools/WaterfallTemplates/extract_templates.py`).
/// </summary>
public static class WaterfallTemplates
{
    /// <summary>
    ///     Waterfall's <c>Settings.AtmosphereDensityExponent</c>: the density axis is
    ///     <c>pow(clamp(pressureAtm, 0, 1), 0.5128)</c>. Sub-linear, so the first part of the climb out of the
    ///     atmosphere already changes the plume noticeably.
    /// </summary>
    public const float AtmosphereExponent = 0.5128f;

    /// <summary>Waterfall's <c>Settings.MinimumEffectIntensity</c>: layers dimmer than this are not drawn.</summary>
    public const float MinimumBrightness = 0.005f;

    /// <summary>
    ///     Nozzle area ratio at or above which the vacuum (upper-stage) template is chosen. ROEngines assigns
    ///     lower/upper templates per engine (RD-180 36.4 uses a lower template, RL10 84+ an upper one); TSP's
    ///     engine is generic and only carries its nozzle numbers, so the expansion ratio is the stand-in for that
    ///     role table. 25 sits between the sea-level engines' 9-16 and the vacuum engines' 25-100+.
    /// </summary>
    public const float UpperStageAreaRatio = 25.0f;

    /// <summary>Every extracted template (10: five fuel families x lower/upper).</summary>
    public static ReadOnlySpan<WaterfallTemplateDef> AllTemplates => WaterfallTemplateData.Templates;

    /// <summary>
    ///     Normalised atmospheric density used as the curve axis: 0 in vacuum, 1 at one atmosphere. Pressures above
    ///     one atmosphere are clamped, because the templates' keyframes only cover 0..1.
    /// </summary>
    public static float AtmosphereDensity(float pressureAtm)
    {
        var pressure = Math.Clamp(pressureAtm, 0.0f, 1.0f);
        return MathF.Pow(pressure, AtmosphereExponent);
    }

    /// <summary>The lower or upper template of a propellant family. Throws when the table is incomplete.</summary>
    public static WaterfallTemplateDef For(FuelType fuel, WaterfallStage stage)
    {
        var templates = WaterfallTemplateData.Templates;
        for (var i = 0; i < templates.Length; i++)
        {
            if (templates[i].Fuel == fuel && templates[i].Stage == stage)
                return templates[i];
        }

        throw new InvalidOperationException($"No Waterfall template is registered for {fuel}/{stage}");
    }

    /// <summary>Which stage pairing an engine maps to: nozzle area ratio >= 25 is treated as a vacuum engine.</summary>
    public static WaterfallStage StageFor(in PlumeInstance plume) =>
        plume.Nozzle.AreaRatio >= UpperStageAreaRatio ? WaterfallStage.Upper : WaterfallStage.Lower;

    /// <summary>The template a plume draws with: the fuel's template for the engine's stage pairing.</summary>
    public static WaterfallTemplateDef Select(in PlumeInstance plume) => For(plume.Fuel, StageFor(plume));
}

/// <summary>
///     Per-effect push constants: twelve <c>vec4</c>s (192 bytes) and byte-for-byte identical to the
///     <c>WaterfallPush</c> block in <c>ShaderSources.WaterfallPlume.cs</c>. This is larger than the 128 bytes
///     Vulkan guarantees, so the renderer must check <c>maxPushConstantsSize</c> and refuse to start instead of
///     silently truncating the constants.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct WaterfallPlumeConstants
{
    /// <summary>Bytes uploaded per draw; must match sizeof(WaterfallPlumeConstants) and the GLSL block.</summary>
    public const int SizeOf = 192;

    /// <summary>Nozzle-plane centre in render space, w = axial length in metres.</summary>
    public float4 Head;

    /// <summary>Exhaust axis (unit), w = radial scale x in metres (metres per mesh-local unit, x radius).</summary>
    public float4 Dir;

    /// <summary>x = radial scale z in metres (metres per mesh-local unit, z radius), y = noise seed, z = scroll time (seconds / 20, Unity's _Time.x), w = 0.</summary>
    public float4 Scale;

    /// <summary>Template-space model offset in metres: x right, y up, z downstream along the exhaust, w = 0.</summary>
    public float4 Offset;

    /// <summary>Camera position in render space, w = 0.</summary>
    public float4 Cam;

    /// <summary>_StartTint linear RGB, w = _ClipBrightness.</summary>
    public float4 Tint0;

    /// <summary>_EndTint linear RGB, w = 0.</summary>
    public float4 Tint1;

    /// <summary>_ExpandOffset, _ExpandLinear, _ExpandSquare, _ExpandBounded.</summary>
    public float4 Shape;

    /// <summary>_Falloff, _FalloffStart, _TintFalloff, _Brightness.</summary>
    public float4 Optics;

    /// <summary>_Fresnel, _FresnelInvert, _Noise, noise texture variant index (0..3, fx-noise-1..4).</summary>
    public float4 Fresnel;

    /// <summary>_FadeIn, _FadeOut, _Symmetry, _SymmetryStrength.</summary>
    public float4 Fade;

    /// <summary>_SpeedX, _SpeedY, _TileX, _TileY.</summary>
    public float4 Motion;
}

/// <summary>
///     Turns a plume into Waterfall's per-effect draw list. Mirrors the mod's runtime loop: pick the template,
///     evaluate every effect's modifier stack at (atmosphere density, throttle), skip anything dimmer than
///     <see cref="WaterfallTemplates.MinimumBrightness" />, and pack the surviving effects into push constants.
///     No allocation, no state, no scene graph.
/// </summary>
public static class WaterfallPlume
{
    /// <summary>Largest effect count of any extracted template (hydrolox-lower-4 / UDMH-NTO-lower-1: 15).</summary>
    public const int MaxDrawsPerPlume = 15;

    /// <summary>
    ///     Evaluates one effect's modifier stack. Pure and allocation free: the same function the per-frame
    ///     builder calls, exposed so the smoke tests can assert against the extracted curves directly.
    /// </summary>
    public static void Evaluate(in WaterfallEffectDef effect, float density, float throttle, out WaterfallEffectState state)
    {
        state = new WaterfallEffectState
        {
            Scale = effect.Scale,
            Position = effect.Position,
            StartTint = effect.StartTint,
            EndTint = effect.EndTint,
            ExpandOffset = effect.ExpandOffset,
            ExpandLinear = effect.ExpandLinear,
            ExpandSquare = effect.ExpandSquare,
            ExpandBounded = effect.ExpandBounded,
            Falloff = effect.Falloff,
            FalloffStart = effect.FalloffStart,
            TintFalloff = effect.TintFalloff,
            Brightness = effect.Brightness,
            Fresnel = effect.Fresnel,
            FresnelInvert = effect.FresnelInvert,
            Noise = effect.Noise,
            FadeIn = effect.FadeIn,
            FadeOut = effect.FadeOut,
            Symmetry = effect.Symmetry,
            SymmetryStrength = effect.SymmetryStrength,
            SpeedX = effect.SpeedX,
            SpeedY = effect.SpeedY,
            TileX = effect.TileX,
            TileY = effect.TileY,
            ClipBrightness = effect.ClipBrightness,
            Seed = effect.Seed,
            NoiseVariant = effect.NoiseVariant,
        };

        var modifiers = effect.Modifiers;
        for (var i = 0; i < modifiers.Length; i++)
        {
            ref readonly var modifier = ref modifiers[i];
            var input = ControllerValue(modifier.Controller, density, throttle);
            switch (modifier.Kind)
            {
                case WaterfallModifierKind.Float:
                {
                    var value = modifier.X.Evaluate(input);
                    var current = ReadFloat(in state, modifier.FloatProperty);
                    WriteFloat(ref state, modifier.FloatProperty, Combine(current, value, modifier.Combine));
                    break;
                }
                case WaterfallModifierKind.Color:
                {
                    var value = new float3(
                        modifier.X.Evaluate(input),
                        modifier.Y.Evaluate(input),
                        modifier.Z.Evaluate(input)
                    );
                    if (modifier.ColorProperty == WaterfallColorProperty.StartTint)
                        state.StartTint = Combine(state.StartTint, value, modifier.Combine);
                    else
                        state.EndTint = Combine(state.EndTint, value, modifier.Combine);
                    break;
                }
                case WaterfallModifierKind.Scale:
                {
                    var value = new float3(
                        modifier.X.Evaluate(input),
                        modifier.Y.Evaluate(input),
                        modifier.Z.Evaluate(input)
                    );
                    state.Scale = Combine(state.Scale, value, modifier.Combine);
                    break;
                }
                case WaterfallModifierKind.Position:
                {
                    var value = new float3(
                        modifier.X.Evaluate(input),
                        modifier.Y.Evaluate(input),
                        modifier.Z.Evaluate(input)
                    );
                    state.Position = Combine(state.Position, value, modifier.Combine);
                    break;
                }
            }
        }
    }

    /// <summary>
    ///     Fills <paramref name="destination" /> with one constant block per drawn effect and returns how many
    ///     were written. The camera position is written as given because the scene already works in render space.
    ///     Zero allocation: the templates are static and the only array touched is the caller-owned destination.
    /// </summary>
    public static int BuildDraws(
        in PlumeInstance plume,
        float time,
        float3 cameraPosition,
        Span<WaterfallPlumeConstants> destination
    )
    {
        if (destination.Length == 0)
            return 0;

        var template = WaterfallTemplates.Select(plume);
        var density = WaterfallTemplates.AtmosphereDensity(plume.AtmosphericPressure);

        // Throttle controller input: the same effective throttle the solver path uses, with the combustion state
        // folded in so the light-up transient and shutdown fade follow the ignition curve without extra state.
        var throttle = Math.Clamp(
            plume.EffectiveThrottle * MathF.Max(plume.Ignition.Combustion, 0.0f),
            0.0f,
            1.0f
        );

        var axis = plume.Direction;
        if (axis.LengthSquared() < 1.0e-12f)
            axis = new float3(0.0f, 1.0f, 0.0f);
        else
            axis = float3.Normalize(axis);

        var exitRadius = MathF.Max(plume.ExitRadius, 1.0e-4f);

        // The fx-cylinder mesh has radius 1 and length 1 in template units. Scaling so the template's main plume
        // cylinder (ReferenceScale units) starts at the nozzle exit radius reproduces the proportion ROEngines
        // dials in with its per-engine `scale` (e.g. RD-107 1.285 x 0.21 = 0.27 m exit radius).
        var unit = exitRadius / MathF.Max(template.ReferenceScale, 1.0e-4f);

        var effects = template.Effects;
        // The template brightness values are Waterfall's (authored for KSP's HDR camera); EmissionScale is the
        // existing per-plume master gain (the viewer passes 2.0), applied to the evaluated brightness before the
        // 0.005 draw threshold so dim layers stay culled.
        var emissionScale = Math.Clamp(plume.EmissionScale, 0.0f, 64.0f);
        var count = 0;
        for (var i = 0; i < effects.Length && count < destination.Length; i++)
        {
            var effect = effects[i];
            Evaluate(effect, density, throttle, out var state);
            state.Brightness *= emissionScale;
            if (state.Brightness < WaterfallTemplates.MinimumBrightness)
                continue;

            destination[count++] = Pack(in plume, in state, axis, exitRadius, unit, time, cameraPosition);
        }

        return count;
    }

    private static WaterfallPlumeConstants Pack(
        in PlumeInstance plume,
        in WaterfallEffectState state,
        float3 axis,
        float exitRadius,
        float unit,
        float time,
        float3 cameraPosition
    ) => new()
    {
        Head = new float4(plume.Position, state.Scale.Y * unit),
        Dir = new float4(axis, state.Scale.X * unit),
        // Unity's _Time.x is seconds / 20 and the Waterfall shaders scroll with that component; keeping the same
        // time base makes the authored SpeedX/SpeedY values (tens of tiles per unit) behave as in the mod.
        Scale = new float4(state.Scale.Z * unit, state.Seed, time * 0.05f, 0.0f),
        Offset = new float4(state.Position * unit, 0.0f),
        Cam = new float4(cameraPosition, 0.0f),
        Tint0 = new float4(state.StartTint, state.ClipBrightness),
        Tint1 = new float4(state.EndTint, 0.0f),
        Shape = new float4(state.ExpandOffset, state.ExpandLinear, state.ExpandSquare, state.ExpandBounded),
        Optics = new float4(state.Falloff, state.FalloffStart, state.TintFalloff, state.Brightness),
        Fresnel = new float4(state.Fresnel, state.FresnelInvert, state.Noise, state.NoiseVariant),
        Fade = new float4(state.FadeIn, state.FadeOut, state.Symmetry, state.SymmetryStrength),
        Motion = new float4(state.SpeedX, state.SpeedY, state.TileX, state.TileY),
    };

    private static float ControllerValue(WaterfallController controller, float density, float throttle) =>
        controller switch
        {
            WaterfallController.AtmosphereDepth => density,
            WaterfallController.Throttle => throttle,
            _ => 0.5f,
        };

    private static float Combine(float current, float value, WaterfallCombine mode) =>
        mode switch
        {
            WaterfallCombine.Replace => value,
            WaterfallCombine.Add => current + value,
            WaterfallCombine.Multiply => current * value,
            WaterfallCombine.Subtract => current - value,
            _ => current,
        };

    private static float3 Combine(float3 current, float3 value, WaterfallCombine mode) =>
        mode switch
        {
            WaterfallCombine.Replace => value,
            WaterfallCombine.Add => current + value,
            WaterfallCombine.Multiply => current * value,
            WaterfallCombine.Subtract => current - value,
            _ => current,
        };

    private static float ReadFloat(in WaterfallEffectState s, WaterfallFloatProperty property) =>
        property switch
        {
            WaterfallFloatProperty.ExpandOffset => s.ExpandOffset,
            WaterfallFloatProperty.ExpandLinear => s.ExpandLinear,
            WaterfallFloatProperty.ExpandSquare => s.ExpandSquare,
            WaterfallFloatProperty.ExpandBounded => s.ExpandBounded,
            WaterfallFloatProperty.Falloff => s.Falloff,
            WaterfallFloatProperty.FalloffStart => s.FalloffStart,
            WaterfallFloatProperty.TintFalloff => s.TintFalloff,
            WaterfallFloatProperty.Brightness => s.Brightness,
            WaterfallFloatProperty.Fresnel => s.Fresnel,
            WaterfallFloatProperty.FresnelInvert => s.FresnelInvert,
            WaterfallFloatProperty.Noise => s.Noise,
            WaterfallFloatProperty.FadeIn => s.FadeIn,
            WaterfallFloatProperty.FadeOut => s.FadeOut,
            WaterfallFloatProperty.Symmetry => s.Symmetry,
            WaterfallFloatProperty.SymmetryStrength => s.SymmetryStrength,
            WaterfallFloatProperty.SpeedX => s.SpeedX,
            WaterfallFloatProperty.SpeedY => s.SpeedY,
            WaterfallFloatProperty.TileX => s.TileX,
            WaterfallFloatProperty.TileY => s.TileY,
            WaterfallFloatProperty.Seed => s.Seed,
            WaterfallFloatProperty.ClipBrightness => s.ClipBrightness,
            _ => 0.0f,
        };

    private static void WriteFloat(ref WaterfallEffectState s, WaterfallFloatProperty property, float value)
    {
        switch (property)
        {
            case WaterfallFloatProperty.ExpandOffset: s.ExpandOffset = value; break;
            case WaterfallFloatProperty.ExpandLinear: s.ExpandLinear = value; break;
            case WaterfallFloatProperty.ExpandSquare: s.ExpandSquare = value; break;
            case WaterfallFloatProperty.ExpandBounded: s.ExpandBounded = value; break;
            case WaterfallFloatProperty.Falloff: s.Falloff = value; break;
            case WaterfallFloatProperty.FalloffStart: s.FalloffStart = value; break;
            case WaterfallFloatProperty.TintFalloff: s.TintFalloff = value; break;
            case WaterfallFloatProperty.Brightness: s.Brightness = value; break;
            case WaterfallFloatProperty.Fresnel: s.Fresnel = value; break;
            case WaterfallFloatProperty.FresnelInvert: s.FresnelInvert = value; break;
            case WaterfallFloatProperty.Noise: s.Noise = value; break;
            case WaterfallFloatProperty.FadeIn: s.FadeIn = value; break;
            case WaterfallFloatProperty.FadeOut: s.FadeOut = value; break;
            case WaterfallFloatProperty.Symmetry: s.Symmetry = value; break;
            case WaterfallFloatProperty.SymmetryStrength: s.SymmetryStrength = value; break;
            case WaterfallFloatProperty.SpeedX: s.SpeedX = value; break;
            case WaterfallFloatProperty.SpeedY: s.SpeedY = value; break;
            case WaterfallFloatProperty.TileX: s.TileX = value; break;
            case WaterfallFloatProperty.TileY: s.TileY = value; break;
            case WaterfallFloatProperty.Seed: s.Seed = value; break;
            case WaterfallFloatProperty.ClipBrightness: s.ClipBrightness = value; break;
        }
    }
}