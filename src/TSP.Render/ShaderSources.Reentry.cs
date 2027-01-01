using Brutal.Numerics;

namespace TSP.Render;

/// <summary>
///     Reentry &amp; aerodynamic effect shaders, rebuilt on the KSP <c>Firefly</c> mod's principles
///     (reference source: <c>reference/Firefly</c>, GPL-3.0 — read for the technique only, no code copied):
///     <list type="bullet">
///         <item>
///             <b>Airstream occlusion</b> — an orthographic depth map is rendered looking down the relative
///             flow direction (<c>AirstreamVertex/Fragment</c>). Everything that emits plasma tests this map:
///             only surfaces visible to the oncoming airstream (the windward shell) glow / emit streaks.
///         </item>
///         <item>
///             <b>Mesh passes</b> — the vessel's own meshes (<see cref="SceneObject.PlasmaGroup" />) are drawn in
///             three Firefly passes: <c>PlasmaMesh</c> (windward glow envelope + forward-displaced bow-shock
///             bowl), <c>PlasmaStreak</c> (a real geometry shader porting Firefly's <c>MainPass</c>: extruded
///             streak ribbons + the wrap layer), all additive and depth-tested against the reversed-Z scene.
///         </item>
///         <item>
///             <b>Signals</b> — <c>modeParams.y</c> is the smoothed Firefly <c>_EntryStrength</c>,
///             <c>modeParams.z</c> the <c>_FxState</c> (low-speed white mist → reentry plasma), and the colour
///             ramp follows Firefly's white → heat → hot → blue-violet tiers.
///         </item>
///     </list>
///     The analytic ray-marched volume the earlier implementation used is gone: all effect geometry is the
///     hull itself (or ribbons extruded from it), so it follows every part silhouette and rotation automatically.
/// </summary>
internal static partial class ShaderSources
{
    /// <summary>Size of each airstream occlusion map layer (one layer per plasma instance).</summary>
    public const int AirstreamMapSize = 512;

    private const string AirstreamPushBlock = """
        layout(push_constant) uniform Push
        {
            mat4 model;
            vec4 originExtent;   // xyz: bound centre, w: orthographic half-extent (m)
            vec4 windReach;      // xyz: unit wind, w: flow-axis half-depth reach (m)
        } pc;
        """;

    private const string AirstreamCommon = """
        // Firefly's airstream camera, computed analytically: orthographic projection looking down the flow
        // direction (units: metres in the wind-perpendicular plane, depth = position along the flow).
        vec3 AirstreamBasis(vec3 wind, out vec3 e1, out vec3 e2)
        {
            vec3 helper = abs(wind.y) < 0.98 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
            e1 = normalize(cross(wind, helper));
            e2 = cross(wind, e1);
            return wind;
        }
        """;

    private const string AirstreamVertexBody = """
        layout(location = 0) in vec3 position;
        layout(location = 1) in vec3 normal;
        layout(location = 2) in vec2 uv;
        layout(location = 3) in vec4 tangent;
        layout(location = 4) in vec3 color;
        layout(location = 5) in vec3 localPosition;

        layout(location = 0) out float vFlowDepth;

        void main()
        {
            vec3 world = (pc.model * vec4(position, 1.0)).xyz;
            vec3 wind = normalize(pc.windReach.xyz);
            vec3 e1;
            vec3 e2;
            AirstreamBasis(wind, e1, e2);
            vec3 rel = world - pc.originExtent.xyz;
            float extent = max(pc.originExtent.w, 1.0e-3);
            vec2 planeUv = vec2(dot(rel, e1), dot(rel, e2)) / extent;
            float s = dot(rel, wind);
            float reach = max(pc.windReach.w, 1.0e-3);
            float depth01 = clamp((s + reach) / (2.0 * reach), 0.0, 1.0);
            // Firefly puts its ortho camera at vessel centre + velocity * distance — i.e. on the DOWNSTREAM
            // (+wind, in front of the nose) side looking back. The nearest surface for that camera is the one
            // with the LARGEST s (the windward nose), so the map must be stored front-near: invert the
            // normalised flow coordinate so LessOrEqual keeps the front-most surface.
            vFlowDepth = 1.0 - depth01;
            gl_Position = vec4(planeUv, (1.0 - depth01) * 2.0 - 1.0, 1.0);
        }
        """;

    private const string AirstreamFragmentBody = """
        #version 450

        layout(location = 0) in float vFlowDepth;
        layout(location = 0) out float outDepth;

        void main()
        {
            outDepth = vFlowDepth;
        }
        """;

    /// <summary>
    ///     Shared push block for all Firefly-style plasma draws (192 bytes ≤ 212 layout range):
    ///     model, vessel origin/extent, mode + signals, wind/speed, shape, time/seed and the palette.
    /// </summary>
    private const string PlasmaMeshPushBlock = """
        layout(push_constant) uniform Push
        {
            mat4 model;          // 64
            vec4 originExtent;   // xyz: vessel centre, w: airstream ortho half-extent (m)
            vec4 modeParams;     // x: mode (0 glow, 2 bow shock), y: entry strength, z: fx state, w: shock temperature K
            vec4 flowParams;     // xyz: unit wind, w: speed (m/s)
            vec4 shapeParams;    // x: hull radius, y: hull half length, z: Mach, w: angle of attack (deg)
            vec4 timeSeed;       // x: time (s), y: seed, z/w reserved
            vec4 colorGlow;      // rgb: glow colour (HDR)
            vec4 colorHot;       // rgb: hot colour (HDR)
            vec4 colorBlue;      // rgb: high-speed blue-violet colour (HDR)
            vec4 airstreamParams; // x: reach (m), y: airstream map layer, z: valid, w reserved
        } pc;
        """;

    private const string SaturateHelper = """
        float saturate(float value)
        {
            return clamp(value, 0.0, 1.0);
        }
        """;

    private const string PlasmaMeshNoise = """
        float Hash11(float n)
        {
            return fract(sin((n * 127.1) + 311.7) * 43758.5453);
        }

        float Hash21(vec2 p)
        {
            return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453);
        }

        float ValueNoise(vec2 p)
        {
            vec2 i = floor(p);
            vec2 f = fract(p);
            f = f * f * (3.0 - (2.0 * f));
            float a = Hash21(i);
            float b = Hash21(i + vec2(1.0, 0.0));
            float c = Hash21(i + vec2(0.0, 1.0));
            float d = Hash21(i + vec2(1.0, 1.0));
            return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
        }
        """;

    private const string AirstreamSample = """
        layout(set = 0, binding = 17) uniform sampler2DArray airstreamMap;

        // Firefly's Shadow() lookup on one vessel's airstream map layer: fraction of the taps whose recorded
        // front-surface flow depth is at or behind the query point. 1 = visible to the oncoming airstream,
        // 0 = hidden behind the hull. Points outside the orthographic frame count as OCCLUDED (0): the CPU
        // sizes the frame from the whole hull bounding box every frame, so a hull point outside means the lookup
        // point is a plasma shell vertex floating well outside the craft.
        float AirstreamVisibility(
            vec3 world,
            vec3 wind,
            vec3 center,
            float extent,
            float reach,
            float layer,
            float valid
        )
        {
            if (valid < 0.5)
                return 1.0;

            vec3 e1;
            vec3 e2;
            AirstreamBasis(wind, e1, e2);
            vec3 rel = world - center;
            float safeExtent = max(extent, 1.0e-3);
            vec2 planeUv = vec2(dot(rel, e1), dot(rel, e2)) / safeExtent;
            if (abs(planeUv.x) > 1.0 || abs(planeUv.y) > 1.0)
                return 0.0;

            float safeReach = max(reach, 1.0e-3);
            float s = dot(rel, wind);
            float depth01 = 1.0 - ((s + safeReach) / (2.0 * safeReach));
            // Two texel bias (map size 512, adaptive frame in metres): robust silhouette membership regardless
            // of vessel size, instead of a fixed fraction of a fixed depth range.
            float bias = 2.0 / 512.0;
            vec2 uv = (planeUv * 0.5) + 0.5;
            float visible = 0.0;
            for (int y = 0; y < 2; y++)
            {
                for (int x = 0; x < 2; x++)
                {
                    vec2 offset = (vec2(float(x), float(y)) - 0.5) * (1.0 / 512.0);
                    float recorded = textureLod(airstreamMap, vec3(uv + offset, layer), 0.0).r;
                    visible += (recorded + bias >= depth01) ? 1.0 : 0.0;
                }
            }
            return visible * 0.25;
        }
        """;

// ─────────────────────────── Firefly GlowPass (windward skin, alpha-blended) ───────────────────────────

    private const string PlasmaMeshVertexBody = """
        layout(location = 0) in vec3 position;
        layout(location = 1) in vec3 normal;
        layout(location = 2) in vec2 uv;
        layout(location = 3) in vec4 tangent;
        layout(location = 4) in vec3 color;
        layout(location = 5) in vec3 localPosition;

        layout(location = 0) out vec3 vWorld;
        layout(location = 1) out vec3 vNormal;
        layout(location = 2) out float vVisibility;
        layout(location = 3) out float vWeight;

        void main()
        {
            float entry = saturate(pc.modeParams.y);
            vec3 wind = normalize(pc.flowParams.xyz);
            float radius = max(pc.shapeParams.x, 0.05);

            vec3 world = (pc.model * vec4(position, 1.0)).xyz;
            vec3 n = normalize(mat3(pc.model) * normal);
            float localWeight = clamp(color.r, 0.0, 1.0);

            // Visibility is evaluated at the ORIGINAL surface point (Firefly Shadow()).
            float visibility = AirstreamVisibility(
                world,
                wind,
                pc.originExtent.xyz,
                pc.originExtent.w,
                pc.airstreamParams.x,
                pc.airstreamParams.y,
                pc.airstreamParams.z
            );

            // Metric envelope lift: grows with the real hull radius (never a fixed fraction of one part) and
            // uses the per-part proxy vertex weight so thin parts get a thinner wrap than wide booster bodies.
            float lift;
            if (pc.modeParams.x > 4.5)
            {
                float thickness = clamp((radius * 0.14) + 0.06, 0.10, 0.85) * (0.42 + (0.58 * localWeight));
                lift = thickness * (0.45 + (0.55 * entry)) * (0.70 + (0.50 * saturate(pc.modeParams.z)));
            }
            else
            {
                lift = clamp((radius * 0.10) + 0.05, 0.08, 0.80) * (0.25 + (0.55 * entry));
            }

            world += n * lift;
            vWorld = world;
            vNormal = n;
            vVisibility = visibility;
            vWeight = localWeight;
            gl_Position = frame.viewProj * vec4(world, 1.0);
        }
        """;

    private const string PlasmaMeshFragmentBody = """
        layout(location = 0) in vec3 vWorld;
        layout(location = 1) in vec3 vNormal;
        layout(location = 2) in float vVisibility;
        layout(location = 3) in float vWeight;

        layout(location = 0) out vec4 outColor;

        void main()
        {
            float entry = saturate(pc.modeParams.y);
            float fxState = saturate(pc.modeParams.z);
            float heatK = pc.modeParams.w;                 // this part's skin temperature (K)
            vec3 wind = normalize(pc.flowParams.xyz);
            vec3 n = normalize(vNormal);
            float shadow = vVisibility;                    // airstream occlusion (windward-visible = 1)

            // Mode 5: shape-conforming plasma sheath over the per-part proxy (additive). A Fresnel-weighted
            // flow-noise shell inflated along the local part normals, so each part and side booster gets its own
            // wrap and the layer reads as one plasma envelope around the real silhouette.
            if (pc.modeParams.x > 4.5)
            {
                if (entry < 0.01 || shadow < 0.01)
                    discard;

                float entrySpeed = clamp((entry * 2800.0 / 4000.0) - (0.08 * fxState), 0.0, 1.0);
                vec3 viewDir = normalize(frame.cameraPosition.xyz - vWorld);
                float fres = pow(1.0 - saturate(abs(dot(n, viewDir))), 1.7);
                float facing = smoothstep(-0.25, 0.65, dot(n, wind));

                vec3 e1;
                vec3 e2;
                AirstreamBasis(wind, e1, e2);
                vec3 rel = vWorld - pc.originExtent.xyz;
                float angle01 = fract((atan(dot(rel, e2), dot(rel, e1)) / 6.2831853) + 0.5);
                float flowS = dot(rel, wind);
                float scroll = pc.timeSeed.x * (1.2 + (3.6 * entrySpeed));
                float noiseA = ValueNoise(vec2((angle01 * 9.0) + (pc.timeSeed.y * 3.0), (flowS * 0.30) + scroll));
                float noiseB = ValueNoise(vec2((angle01 * 4.0) - (pc.timeSeed.y * 1.3), (flowS * 0.12) + (scroll * 0.45)));
                float nval = saturate((0.62 * noiseA) + (0.38 * noiseB));

                float plasmaMix = smoothstep(0.18, 0.55, entrySpeed);
                float intensity = entry * saturate(0.35 + (0.65 * fxState)) * shadow;
                intensity *= mix(0.20, 1.0, fres) * (0.35 + (0.65 * facing)) * (0.55 + (0.65 * nval));

                vec3 warm = mix(pc.colorGlow.rgb * 1.6, pc.colorHot.rgb, saturate(entrySpeed));
                vec3 col = mix(warm, pc.colorBlue.rgb * 1.35, plasmaMix * 0.65);
                outColor = vec4(col * intensity * 0.55, 1.0);
                return;
            }

            if (heatK < 650.0 || fxState < 0.02)
                discard;

            // Temperature-driven heating colour: off below ~650 K → deep red → orange → bright yellow-white
            // at the hottest end. The emission is ADDITIVE over the PBR hull, so the rocket's own texture
            // stays visible and the heating is layered on top of it (not an opaque repaint).
            float t = saturate((heatK - 650.0) / 850.0);   // 650 K .. 1500 K
            vec3 ramp = mix(vec3(0.55, 0.06, 0.02), vec3(1.55, 0.45, 0.10), smoothstep(0.0, 0.55, t));
            ramp = mix(ramp, vec3(2.35, 1.75, 0.60), smoothstep(0.55, 1.0, t));
            float emission = t * t;

            // Windward-weighted skin heat (Firefly GlowPass's velDot made directional): red-hot where the
            // skin meets the flow, fading across the flank, nearly dark on the lee side.
            float facing = dot(n, wind);
            float windward = smoothstep(-0.05, 0.45, facing);
            float glow = emission * shadow * mix(0.05, 1.0, windward) * fxState;
            if (glow < 0.0015)
                discard;

            // Additive (One/One) premultiplied colour; alpha channel is unused by the additive pipeline.
            outColor = vec4(ramp * glow, 1.0);
        }
        """;
    
    // ─────────────────── Firefly MainPass port: geometry-shader streak ribbons + wrap layer ───────────────────

    private const string PlasmaStreakVertexBody = """
        layout(location = 0) in vec3 position;
        layout(location = 1) in vec3 normal;
        layout(location = 2) in vec2 uv;
        layout(location = 3) in vec4 tangent;
        layout(location = 4) in vec3 color;
        layout(location = 5) in vec3 localPosition;

        layout(location = 0) out vec3 vWorld;
        layout(location = 1) out vec3 vNormal;
        layout(location = 2) out float vVisibility;
        layout(location = 3) out vec3 vLocal;
        layout(location = 4) out float vWeight;

        void main()
        {
            vec3 world = (pc.model * vec4(position, 1.0)).xyz;
            vec3 n = normalize(mat3(pc.model) * normal);
            vec3 wind = normalize(pc.flowParams.xyz);

            // Firefly evaluates Shadow() at the base vertex in its geometry shader; do it here and hand the
            // visibility to the geometry stage so every extruded ribbon vertex inherits it.
            vVisibility = AirstreamVisibility(
                world,
                wind,
                pc.originExtent.xyz,
                pc.originExtent.w,
                pc.airstreamParams.x,
                pc.airstreamParams.y,
                pc.airstreamParams.z
            );
            vWorld = world;
            vNormal = n;
            vLocal = position;
            vWeight = clamp(color.r, 0.0, 1.0);
        }
        """;

    private const string PlasmaStreakGeometryBody = """
        layout(triangles) in;
        layout(triangle_strip, max_vertices = 54) out;

        layout(location = 0) in vec3 vWorld[];
        layout(location = 1) in vec3 vNormal[];
        layout(location = 2) in float vVisibility[];
        layout(location = 3) in vec3 vLocal[];
        layout(location = 4) in float vWeight[];

        layout(location = 0) out vec3 gWorld;
        layout(location = 1) out vec4 gColor;
        layout(location = 2) out vec3 gMeta;   // x: layer (0 trail, 1 wrap), y: trail coordinate 0..1, z: visibility

        void EmitStreak(
            vec3 world,
            float layer,
            float trailCoordinate,
            vec3 color,
            float alpha,
            float visibility
        )
        {
            gWorld = world;
            gColor = vec4(color, alpha);
            gMeta = vec3(layer, trailCoordinate, visibility);
            gl_Position = frame.viewProj * vec4(world, 1.0);
            EmitVertex();
        }

        void main()
        {
            float entry = saturate(pc.modeParams.y);
            if (entry < 0.01)
                return;

            float fxState = saturate(pc.modeParams.z);
            vec3 wind = normalize(pc.flowParams.xyz);
            float radius = max(pc.shapeParams.x, 0.05);
            float halfLen = max(pc.shapeParams.y, 0.05);
            float aoaDeg = pc.shapeParams.w;
            float seed = pc.timeSeed.y;

            // Firefly `_EntryStrength / 4000 - 0.08 * _FxState` (strength_base 2800 → max ~0.62).
            float entrySpeed = clamp((entry * 2800.0 / 4000.0) - (0.08 * fxState), 0.0, 1.0);
            // Firefly `baseLengthMultiplier = 1 + (vesselBoundRadius / 2 - 1) * 0.3` — the BOUND radius (half the
            // bbox diagonal), not the hull radius; for the 13.2 m × 3 m stack that is ~1.70.
            float boundRadius = sqrt((halfLen * halfLen) + (radius * radius));
            float lengthMultiplier = 1.0 + ((boundRadius * 0.5) - 1.0) * 0.3;
            float baseLength = entry * 2800.0 * 0.0013;
            float maxBaseLength = 5.2;
            float maxEffectLength = maxBaseLength * 6.0 * lengthMultiplier;

            float velDots[3];
            for (int i = 0; i < 3; i++)
                velDots[i] = dot(-vNormal[i], wind);

            float noiseV[3];
            for (int i = 0; i < 3; i++)
                noiseV[i] = Hash11(dot(vLocal[i], vec3(3.17, 5.31, 7.73)) + (seed * 17.0) + 3.0);

            float effectLen[3];
            float midLen[3];
            for (int i = 0; i < 3; i++)
            {
                float n = noiseV[i];
                // Firefly MainPass: effectLength = (baseLength + noise * baseLength * 5) * lengthMultiplier with
                // noise = hash² → 1×..6× baseLength (~6..37 m here), NO short cap. Clamping to a few metres cut
                // every ring's ribbon short and the wake read as ring-by-ring "bamboo" segments.
                effectLen[i] = min((baseLength + ((n * n) * baseLength * 5.0)) * lengthMultiplier, maxEffectLength);
                midLen[i] = effectLen[i] * 0.2;
            }

            float aoa = pow(saturate(aoaDeg / 20.0), 4.0);
            float speedTerm = saturate((entrySpeed / 0.25) - 1.0);
            float interpolation = saturate(speedTerm + fxState);

            for (int i = 0; i < 3; i++)
            {
                // Firefly MainPass gate: rim / lee vertices (`dot(-normal, velocity) > -0.1`) that the airstream can
                // SEE (`Shadow() > 0.9`). With the airstream map stored front-near (camera on the downstream side,
                // like Firefly's), this is the windward-visible rim ring of the hull — the ring where compressed
                // air spills around the body — not the engine end.
                if (velDots[i] <= -0.1 || vVisibility[i] <= 0.9)
                    continue;

                // Mesh-density normalisation: KSP parts carry a few hundred triangles, ours ~20k each. Thin the
                // emitting rim deterministically (hash of the local position + seed) so the ribbon count per
                // frame matches what Firefly gets from a coarse part, then use Firefly-sized per-ribbon alpha.
                // The streak pass runs on the coarse procedural stack proxies (PlasmaProxy, ~28 segments like a KSP part),
                // so only a light hash thinning is needed to spread ribbons between rings.
                float gate = Hash11(dot(vLocal[i], vec3(2.31, 7.13, 5.97)) + (seed * 3.7) + 0.61);
                if (gate > 1.01)
                    continue;

                int j = (i + 1) % 3;
                int k = (j + 1) % 3;

                vec3 pI = vWorld[i];
                vec3 nI = normalize(vNormal[i]);

                float edgeLength = 0.5 * (distance(pI, vWorld[j]) + distance(pI, vWorld[k]));
                float edgeMul = clamp(edgeLength / 0.05, 0.1, 40.0);
                float sideEdgeMul = 1.0 - saturate(edgeLength - 0.1);

                if (vVisibility[k] > vVisibility[j] || velDots[k] > velDots[j])
                    j = k;

                vec3 pJ = vWorld[j];
                vec3 nJ = normalize(vNormal[j]);

                // Firefly renders the FX from a slightly inflated envelope, so the ribbons start proud of the hull
                // instead of z-fighting it. Metric lift: scales with the true hull radius and the per-part proxy
                // weight, so big / side-boosted craft get an envelope that clears the real surface everywhere.
                float envelopeLift = clamp((radius * 0.10) + 0.05, 0.08, 0.75)
                    * (0.50 + (0.50 * 0.5 * (vWeight[i] + vWeight[j])));
                pI += nI * envelopeLift;
                pJ += nJ * envelopeLift;

                // Firefly sizeVector = normalize(cross(velocityOS, normalOS)) — tangent around the hull.
                vec3 sizeVector = normalize(cross(wind, nI) + vec3(1.0e-6, 0.0, 0.0));
                vec3 side = sizeVector * (0.6 * sideEdgeMul * 0.3);
                vec3 middleSide = sizeVector * (0.6 * sideEdgeMul * 1.4 * clamp(entrySpeed, 0.2, 1.0));
                vec3 endSide = sizeVector * (0.6 * sideEdgeMul * 2.5 * clamp(entrySpeed, 0.2, 1.0));

                float vertNoise = noiseV[i];
                float streakRand = Hash11(dot(vLocal[i], vec3(5.9, 1.3, 7.1)) + (seed * 5.0) + 11.0);

                // Ionisation colour blend: continuous in entry energy (EntryStrength is Core's smoothed
                // dynamic-pressure signal, so this follows the atmospheric pressure / speed gradient, not a
                // threshold). Warm red at first contact → violet as the air thickens → back to warm red as
                // the craft slows. Replaces the old hard `streakRand > 0.70 && entrySpeed > 0.35` switch,
                // which snapped the whole wake to purple (and back to red) in a single frame.
                float plasmaMix = smoothstep(0.18, 0.55, entrySpeed);
                float streakW = smoothstep(0.68, 0.98, streakRand);
                float blueW = saturate(plasmaMix * (0.40 + (0.60 * streakW)));

                vec3 warmBase = mix(pc.colorGlow.rgb * 2.0, pc.colorHot.rgb, vertNoise * 0.3);
                vec3 warmMid = mix(warmBase, pc.colorGlow.rgb * 0.8, 0.5);
                vec3 warmEnd = pc.colorHot.rgb * 0.6;
                vec3 baseCol = mix(warmBase, pc.colorBlue.rgb * 1.6, blueW);
                vec3 midCol = mix(warmMid, pc.colorBlue.rgb * 1.5, blueW);
                vec3 endCol = mix(warmEnd, pc.colorBlue.rgb * 1.3, blueW);
                baseCol = mix(vec3(1.2), baseCol, interpolation);
                midCol = mix(vec3(1.2), midCol, interpolation);
                endCol = mix(vec3(1.2), endCol, interpolation);

                // Firefly per-ribbon opacity (MainPass): saturate(entrySpeed / 0.025) * (0.004 + vertNoise * 0.004),
                // scaled by the angle-of-attack term, a fresnel softening and the edge-length multiplier.
                float alpha = saturate(entrySpeed / 0.025) * (0.004 + (vertNoise * 0.004));
                alpha *= saturate(aoa + speedTerm + 0.5);
                float fres = pow(1.0 - saturate(dot(nI, normalize(frame.cameraPosition.xyz - pI))), 2.0);
                alpha *= saturate(fres + 0.5 + (vertNoise * 0.3)) * edgeMul;

                // Firefly streak ribbons (vertNoise1 > ~0.7): longer + brighter, ramped smoothly in with the
                // ionisation state instead of the old binary isStreak jump (×2 length / ×2 alpha at once).
                float streakBoost = 1.0 + (plasmaMix * streakW);
                effectLen[i] *= streakBoost;
                alpha *= streakBoost;

                float normalMultiplier = 0.8 * pow(lengthMultiplier, 1.0)
                    + mix(2.0 * lengthMultiplier * fxState, 0.0, saturate((entrySpeed - 0.2) * 4.0));
                float middleNormalMultiplier = 0.23 + mix(0.1 * fxState, 0.0, saturate((entrySpeed - 0.2) * 4.0));

                // Layer 0 — extruded plasma streaks (Firefly MainPass).
                vec3 b0 = pI - side;
                vec3 b1 = pJ + side;
                vec3 m0 = pI - middleSide - (wind * midLen[i]) + (nI * normalMultiplier * entrySpeed * middleNormalMultiplier);
                vec3 m1 = pJ + middleSide - (wind * midLen[j]) + (nJ * normalMultiplier * entrySpeed * middleNormalMultiplier);
                vec3 t0 = pI - endSide - (wind * effectLen[i]) + (nI * normalMultiplier * entrySpeed);
                vec3 t1 = pJ + endSide - (wind * effectLen[j]) + (nJ * normalMultiplier * entrySpeed);

                // Firefly MainPass samples the airstream map at the segment's mid point (occlusion soft-fades the ribbon
                // from the silhouette edge instead of a hard clip: a hard discard chopped the wake into ring-by-ring
                // segments as the ship moved/tumbled).
                vec3 midCheck = mix(b0, m0, mix(0.5, 0.1, saturate(entrySpeed - 0.5)));
                float midVis = smoothstep(0.10, 0.85, AirstreamVisibility(
                    midCheck,
                    wind,
                    pc.originExtent.xyz,
                    pc.originExtent.w,
                    pc.airstreamParams.x,
                    pc.airstreamParams.y,
                    pc.airstreamParams.z
                ));
                float trailAlpha = alpha * mix(0.15, 1.0, midVis);

                EmitStreak(b0, 0.0, 0.0, baseCol, trailAlpha, vVisibility[i]);
                EmitStreak(b1, 0.0, 0.0, baseCol, trailAlpha, vVisibility[j]);
                // Mid-point opacity is HALF the base so the ribbon fades smoothly over its whole length; keeping
                // it equal to the base left the fade to the last 20% of the ribbon, which read as chopped,
                // ring-by-ring "bamboo" segments where neighbouring ribbons (different random lengths) ended.
                EmitStreak(m0, 0.0, 0.5, midCol, trailAlpha * 0.5, vVisibility[i]);
                EmitStreak(m1, 0.0, 0.5, midCol, trailAlpha * 0.5, vVisibility[j]);
                EmitStreak(t0, 0.0, 1.0, endCol, 0.0, vVisibility[i]);
                EmitStreak(t1, 0.0, 1.0, endCol, 0.0, vVisibility[j]);
                EndPrimitive();
            }
        }
        """;

    private const string PlasmaStreakFragmentBody = """
        layout(location = 0) in vec3 gWorld;
        layout(location = 1) in vec4 gColor;
        layout(location = 2) in vec3 gMeta;

        layout(location = 0) out vec4 outColor;

        void main()
        {
            float layer = gMeta.x;
            float trailPos = 1.0 - gMeta.y;      // Firefly: 1 - IN.trailPos (1 at base, 0 at tip)
            float visibility = gMeta.z;

            float entry = saturate(pc.modeParams.y);
            float fxState = saturate(pc.modeParams.z);
            float entrySpeed = clamp((entry * 2800.0 / 4000.0) - (0.08 * fxState), 0.0, 1.0);
            vec3 wind = normalize(pc.flowParams.xyz);
            float time = pc.timeSeed.x;
            float seed = pc.timeSeed.y;

            // Airstream angular coordinates: angle around the flow axis wraps seamlessly, flow coordinate scrolls.
            vec3 e1;
            vec3 e2;
            AirstreamBasis(wind, e1, e2);
            vec3 rel = gWorld - pc.originExtent.xyz;
            float angle01 = fract((atan(dot(rel, e2), dot(rel, e1)) / 6.2831853) + 0.5);
            float flowS = dot(rel, wind);

            float trailPosScalar0 = trailPos * trailPos;
            float trailPosScalar = mix(trailPosScalar0, 0.2, layer);
            float speedScalar = saturate(entrySpeed * 2.5);
            float scroll = time * (1.5 + (4.5 * entrySpeed));

            // Firefly samples its noise tile in the airstream uv; procedural noise here keeps the 48 texture
            // slots untouched. Higher angular frequency + slow flow frequency = streaks stretched along the flow.
            // Flow coordinate grows toward the nose (+wind). Adding the scroll keeps the pattern fixed in the fluid
            // frame: at a fixed screen point the noise phase drifts toward SMALLER flowS, i.e. the texture streams
            // aft (backward, towards the tail) as it must — subtracting would make the wake crawl forward.
            float noiseA = ValueNoise(vec2(angle01 * 14.0 + seed * 3.0 + layer * 2.0, (flowS * 0.35) + scroll));
            float noiseB = ValueNoise(vec2(angle01 * 5.0 - seed * 1.3, (flowS * 0.14) + (scroll * 0.45)));
            float n = max(0.0, (0.6 * noiseA) + (0.4 * noiseB)) * speedScalar * trailPosScalar;

            // Firefly MainPass fragment: alpha0 = saturate(c.a + noise * 0.05); alpha1 = saturate(c.a - noise * c.a * 7)
            float alpha0 = saturate(gColor.a + (n * 0.05));
            float alpha1 = saturate(gColor.a - (n * gColor.a * 7.0));
            float scalar0 = 0.10 + ((1.0 - trailPosScalar) * 0.05);
            float scalar1 = mix(1.0, 0.30, trailPosScalar0);
            float alpha = mix(alpha0, alpha1, layer) * mix(scalar0, scalar1, layer) * visibility;
            if (alpha < 0.0006)
                discard;

            // Boost the bright streak ribbons and fade the wrap layer a little so both read on the HDR target.
            vec3 col = gColor.rgb;
            float gain = mix(1.5, 1.5, layer);
            outColor = vec4(col * alpha * gain, 1.0);
        }
        """;

    /// <summary>Vertex stage of the airstream occlusion pass (orthographic view down the flow direction).</summary>
    public static readonly string AirstreamVertex = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        FrameBlock,
        AirstreamPushBlock,
        AirstreamCommon,
        AirstreamVertexBody
    );

    /// <summary>Fragment stage of the airstream occlusion pass: writes normalised flow depth to an R32F target.</summary>
    public static readonly string AirstreamFragment = AirstreamFragmentBody;

    /// <summary>Vertex stage of the Firefly glow + bow-shock bowl mesh passes.</summary>
    public static readonly string PlasmaMeshVertex = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        FrameBlock,
        PlasmaMeshPushBlock,
        AirstreamCommon,
        AirstreamSample,
        SaturateHelper,
        PlasmaMeshNoise,
        PlasmaMeshVertexBody
    );

    /// <summary>Fragment stage of the Firefly glow + bow-shock bowl mesh passes.</summary>
    public static readonly string PlasmaMeshFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        FrameBlock,
        PlasmaMeshPushBlock,
        AirstreamCommon,
        SaturateHelper,
        PlasmaMeshNoise,
        PlasmaMeshFragmentBody
    );

    /// <summary>Vertex stage of the Firefly MainPass port (visibility at the base vertex, feeds the geometry stage).</summary>
    public static readonly string PlasmaStreakVertex = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        FrameBlock,
        PlasmaMeshPushBlock,
        AirstreamCommon,
        AirstreamSample,
        SaturateHelper,
        PlasmaMeshNoise,
        PlasmaStreakVertexBody
    );

    /// <summary>
    ///     Geometry stage: Firefly's <c>MainPass</c> ribbon extrusion — rim / lee triangle vertices grow streaks
    ///     along the flow (with random bright streaks) and a second wrap layer streaming off the hull.
    /// </summary>
    public static readonly string PlasmaStreakGeometry = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        FrameBlock,
        PlasmaMeshPushBlock,
        AirstreamCommon,
        AirstreamSample,
        SaturateHelper,
        PlasmaMeshNoise,
        PlasmaStreakGeometryBody
    );

    /// <summary>Fragment stage of the Firefly streak + wrap layer pass (airstream-angle noise, layer scaling).</summary>
    public static readonly string PlasmaStreakFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        PlasmaMeshPushBlock,
        AirstreamCommon,
        SaturateHelper,
        PlasmaMeshNoise,
        PlasmaStreakFragmentBody
    );
}

/// <summary>
///     HDR colours for the Firefly-style plasma passes. Values are the KSP Firefly <c>Default.cfg</c> tiers
///     (glow, glow_hot, trail primary/tertiary, wrap layer, shockwave) converted to linear RGB and scaled for
///     the HDR target so ACES lands them in the same orange → violet range.
/// </summary>
internal static class ReentryPalette
{
    /// <summary>Warm orange-red glow — Firefly glow (191,80,50)×1.4, sRGB→linear.</summary>
    public static readonly float4 Glow = new(0.73f, 0.12f, 0.05f, 1f);

    /// <summary>Hotter orange glow — Firefly glow_hot (191,90,65)×2.5, sRGB→linear.</summary>
    public static readonly float4 Hot = new(1.30f, 0.25f, 0.13f, 1f);

    /// <summary>High-speed blue-violet tier — Firefly trail_tertiary / shockwave (74,80,191)×2.2, sRGB→linear.</summary>
    public static readonly float4 Blue = new(0.15f, 0.18f, 1.14f, 1f);
}
