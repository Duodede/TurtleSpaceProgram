using System;

namespace ProjectTurtle.Render;

/// <summary>
///     Rocket plume shader sources: the camera-facing volumetric march, its heat-haze sibling and the shared field
///     sampling. The volume is a baked axisymmetric field (see <see cref="PlumeField" />), integrated along the
///     view ray with an eight point Gauss-Legendre rule instead of a dense march.
/// </summary>
internal static partial class ShaderSources
{
    /// <summary>Push block shared by the plume stages. Layout must match <c>PlumeConstants</c>.</summary>
    private const string PlumePushBlock = """
        layout(push_constant) uniform PlumePush
        {
            vec4 apexLength;        // xyz = exit plane centre, w = visible length
            vec4 axisExitRadius;    // xyz = exhaust direction, w = nozzle exit radius
            vec4 fieldLayers;       // x = layer index, y = blend to the next layer, z = rows per layer, w = layer count
            vec4 fieldScales;       // x/y = axial/radial extent of layer A, z/w = the same for layer B
            vec4 colorParams;       // rgb = band emission colour, w = emission gain
            vec4 thermal;           // x = exit temperature, y = chamber temperature, z = throttle, w = radiant scale
            vec4 stateParams;       // x = time, y = distortion, z = soft distance, w = march radius
            vec4 terrainParams;     // x = impact distance, y = wall jet radius, z = wall jet strength, w = ground height
        } pp;
        """;

    /// <summary>Blackbody chromaticity table plus the Stefan-Boltzmann radiance curve.</summary>
    private const string PlumeSpectrumGlsl = """
        // Chromaticity of a black body: the CPU bakes a Planck spectrum against the CIE matching functions and
        // stores the result normalised to unit luminance, so this lookup carries hue only.
        vec3 PlumeChromaticity(float kelvin)
        {
            float u = clamp((kelvin - 500.0) / 7500.0, 0.0, 1.0);
            return texture(plumeSpectrum, vec2(((u * 255.0) + 0.5) / 256.0, 0.5)).rgb;
        }

        // Display radiance of a gas sample. The physical T^4 law spans a factor of twenty inside one plume, which
        // a fixed exposure cannot show, so the exponent is softened: exit temperature reads as roughly unity and a
        // shock-heated knot blows out white, which is what the eye expects. The smoothstep gate is what makes the
        // ambient gas in the field disappear (the baked slices carry the surrounding air as well).
        float PlumeIntensity(float kelvin)
        {
            float normalized = max(kelvin, 300.0) / 1300.0;
            return pow(normalized, 1.30) * smoothstep(650.0, 950.0, kelvin);
        }

        vec3 PlumeRadiance(float kelvin)
        {
            vec3 continuum = PlumeChromaticity(kelvin) * PlumeIntensity(kelvin);
            float excitation = smoothstep(600.0, 1300.0, kelvin);
            return mix(continuum, pp.colorParams.xyz * PlumeIntensity(kelvin), clamp(0.15 * excitation, 0.0, 0.85));
        }

        // The baked field carries static temperature. Soot and band radiators sit between the static and the
        // stagnation state: the gas keeps moving at Mach 3 while the particles that radiate have partly
        // decelerated. Blending part of the way towards the stagnation temperature is what turns a 1280 K exit
        // into the 2000 K - orange the eye expects from a kerosene plume. The coefficient corresponds to about a
        // quarter of the full stagnation rise for gamma 1.2.
        float PlumeDisplayTemperature(float staticTemperature, float mach)
        {
            return staticTemperature * (1.0 + (0.06 * mach * mach));
        }
        """;

    /// <summary>Field sampling: one texel lookup in two adjacent ambient-pressure layers.</summary>
    private const string PlumeFieldGlsl = """
        // The layers are stacked vertically in one 2D texture. Clamping the row inside the band matters: without
        // it, bilinear filtering pulls texels from the neighbouring layer and the plume shimmers at every cut.
        vec4 PlumeFieldTexel(float layer, vec2 uv)
        {
            float totalRows = float(textureSize(plumeField, 0).y);
            float rows = max(pp.fieldLayers.z, 1.0);
            float row = clamp(uv.y * rows, 0.5, rows - 0.5);
            return texture(plumeField, vec2(uv.x, ((layer * rows) + row) / totalRows));
        }

        // The sampled window ends somewhere, and a hard cut there is a hard line across the plume. Fade the
        // contribution out over the last fourteen percent instead; only the density is faded, because scaling the
        // temperature would fake a cooling that is not in the field.
        float PlumeWindowFade(vec2 uv)
        {
            return (1.0 - smoothstep(0.86, 1.0, uv.x)) * (1.0 - smoothstep(0.86, 1.0, uv.y));
        }

        // Returns (density ratio, temperature kelvin, mach, unused) at a render-space point, or zero outside the
        // sampled window.
        vec4 PlumeFieldAt(vec3 position)
        {
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            vec3 relative = position - apex;
            float x = dot(relative, axis);
            if (x < 0.0)
                return vec4(0.0);

            float r = length(relative - (axis * x));

        #if 1
            // Each baked layer carries its own sampling window (a sea-level plume spans metres, a vacuum plume a
            // hundred), so the point is normalised per layer before the two values are blended. Sharing a single
            // normalisation stretched one layer into the other's window and tore the plume where they disagreed.
            float layerA = pp.fieldLayers.x;
            float layerB = min(layerA + 1.0, pp.fieldLayers.w - 1.0);

            vec4 a = vec4(0.0);
            if (x <= pp.fieldScales.x && r <= pp.fieldScales.y)
            {
                vec2 uv = vec2(x / max(pp.fieldScales.x, 1.0e-4), r / max(pp.fieldScales.y, 1.0e-4));
                a = PlumeFieldTexel(layerA, uv);
                a.x *= PlumeWindowFade(uv);
            }

            vec4 b = vec4(0.0);
            if (x <= pp.fieldScales.z && r <= pp.fieldScales.w)
            {
                vec2 uv = vec2(x / max(pp.fieldScales.z, 1.0e-4), r / max(pp.fieldScales.w, 1.0e-4));
                b = PlumeFieldTexel(layerB, uv);
                b.x *= PlumeWindowFade(uv);
            }

            return mix(a, b, pp.fieldLayers.y);
        #endif
        }
        """;

    /// <summary>Wall jet: the thin sheet of gas that spreads along the surface after impingement.</summary>
    private const string PlumeWallJetGlsl = """
        // Empirical wall jet profile. r is measured from the axis/surface intersection, y is the height above the
        // surface. The constants come from the standard impinging-jet picture (thickness growing with radius,
        // emission falling like a power law, a thickened ring where the film jumps) and are not a solved field.
        float PlumeWallJetDensity(vec3 position, out float temperature)
        {
            temperature = 0.0;
            if (pp.terrainParams.z <= 0.001 || pp.terrainParams.x <= 0.0)
                return 0.0;

            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float exitRadius = max(pp.axisExitRadius.w, 0.01);
            vec3 hit = apex + (axis * pp.terrainParams.x);

            float height = position.y - pp.terrainParams.w;
            if (height < -0.05)
                return 0.0;

            float radius = length(position.xz - hit.xz);
            float radiusScale = max(pp.terrainParams.y, exitRadius);

            float thickness = exitRadius * (0.10 + (0.02 * radius / exitRadius));
            float vertical = exp(-(height / max(thickness, 0.01)) * (height / max(thickness, 0.01)));
            if (vertical < 0.002)
                return 0.0;

            float radial = pow((radius / exitRadius) + 1.0, -1.3) * (1.0 - smoothstep(radiusScale, radiusScale * 1.35, radius));

            // Hydraulic jump: the supercritical film thickens where it relaxes, which reads as a bright ring.
            float jump = (radius - pp.terrainParams.y) / max(0.25 * pp.terrainParams.y, 0.01);
            radial *= 1.0 + (2.5 * exp(-jump * jump));

            // The gas cools as it spreads, so the ring and the centre glow hotter than the outskirts.
            float spread = clamp(radius / max(radiusScale, 0.01), 0.0, 1.0);
            temperature = mix(pp.thermal.x * 0.95, max(pp.thermal.x * 0.45, 900.0), spread);

            return pp.terrainParams.z * vertical * radial;
        }
        """;

    /// <summary>Turbulence: a tileable noise texture sampled in cylindrical coordinates around the jet axis.</summary>
    private const string PlumeTurbulenceGlsl = """
        // Two octaves from one tileable texture, scrolled along the axis. The azimuth is mirrored before lookup so
        // the atan seam does not show up as a crease down one side of the plume; the axial coordinate is scaled by
        // the field extent, so the pattern keeps its proportions from a 8 m sea-level plume to a 120 m one.
        float PlumeTurbulence(vec3 position, float along)
        {
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            vec3 relative = position - apex;

            vec3 tangent = normalize(cross(axis, abs(axis.y) > 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)));
            vec3 binormal = cross(axis, tangent);

            float angle = atan(dot(relative, binormal), dot(relative, tangent)) * 0.15915494309 + 0.5;
            float mirror = 1.0 - abs((2.0 * angle) - 1.0);
            float scroll = pp.stateParams.x * 0.22;

            float coarse = texture(plumeNoise, vec2(mirror * 2.0, (along * 1.2) - (scroll * 1.1))).r;
            float fine = texture(plumeNoise, vec2((mirror * 5.0) + 0.31, (along * 3.4) - (scroll * 2.3))).g;
            return mix(coarse, fine, 0.45);
        }
        """;

    private const string PlumeSharedGlsl = """
        vec2 PlumeResolution()
        {
        #if MSAA_DEPTH
            return vec2(textureSize(sceneDepth));
        #else
            return vec2(textureSize(sceneDepth, 0));
        #endif
        }

        // Distance to the first opaque surface along this pixel. With 4x MSAA the depth image has four samples per
        // pixel; taking only sample zero (as the previous implementation did) clipped the plume against a quarter
        // of the real surface and left a hard edge. The minimum is the nearest surface, which is what clipping wants.
        float PlumeSceneDistance(vec2 fragmentCoord)
        {
            vec2 resolution = PlumeResolution();
            ivec2 pixel = clamp(ivec2(fragmentCoord), ivec2(0), ivec2(resolution) - ivec2(1));

        #if MSAA_DEPTH
            float rawDepth = 1.0;
            for (int i = 0; i < 4; i++)
                rawDepth = min(rawDepth, texelFetch(sceneDepth, pixel, i).r);
        #else
            float rawDepth = texelFetch(sceneDepth, pixel, 0).r;
        #endif

            vec2 uv = (vec2(pixel) + 0.5) / resolution;
            vec4 world = frame.invViewProj * vec4((uv * 2.0) - 1.0, rawDepth, 1.0);
            return length((world.xyz / world.w) - frame.cameraPosition.xyz);
        }
        """;

    // Fixed-step stratified quadrature. A Gauss rule with eight nodes is only valid for a smooth integrand; the
    // baked field is not smooth (shock cells every few decimetres), and eight nodes turn into eight detached
    // blobs. Forty-eight stratified samples with a per-pixel dither cost two texture fetches each and resolve the
    // cells without any banding.
    private const string PlumeQuadratureGlsl = """
        const int PlumeSteps = 96;
        const int PlumeNearSteps = 48;
        const float PlumeNearSplit = 0.15;

        // Absorption coefficient per unit density ratio, in inverse metres. Chosen so a dense core (density ratio
        // around one, a few decimetres deep) goes optically thick and a thin envelope stays translucent.
        const float PlumeAbsorption = 2.5;

        // Ray/cylinder clip against the field volume. The bound has to be this tight: a sphere around a long thin
        // jet gives its samples metres of empty space to spend on, and the result flickers.
        bool PlumeRayCylinder(
            vec3 origin,
            vec3 direction,
            vec3 apex,
            vec3 axis,
            float jetLength,
            float radius,
            out float enter,
            out float leave
        )
        {
            vec3 q = origin - apex;
            float x0 = dot(q, axis);
            float dx = dot(direction, axis);
            vec3 qPerp = q - (axis * x0);
            vec3 dPerp = direction - (axis * dx);

            float a = dot(dPerp, dPerp);
            float b = 2.0 * dot(qPerp, dPerp);
            float c = dot(qPerp, qPerp) - (radius * radius);

            float t0 = 0.0;
            float t1 = 1.0e20;

            if (a > 1.0e-7)
            {
                float discriminant = (b * b) - (4.0 * a * c);
                if (discriminant <= 0.0)
                {
                    enter = 0.0;
                    leave = 0.0;
                    return false;
                }

                float root = sqrt(discriminant);
                t0 = max(t0, (-b - root) / (2.0 * a));
                t1 = min(t1, (-b + root) / (2.0 * a));
            }
            else if (c > 0.0)
            {
                enter = 0.0;
                leave = 0.0;
                return false;
            }

            if (abs(dx) > 1.0e-6)
            {
                float ta = (0.0 - x0) / dx;
                float tb = (jetLength - x0) / dx;
                t0 = max(t0, min(ta, tb));
                t1 = min(t1, max(ta, tb));
            }
            else if (x0 < 0.0 || x0 > jetLength)
            {
                enter = 0.0;
                leave = 0.0;
                return false;
            }

            enter = max(t0, 0.0);
            leave = t1;
            return leave > enter;
        }

        // Interleaved gradient noise: breaks the step pattern without a texture.
        float PlumeDither(vec2 fragment)
        {
            return fract(52.9829189 * fract(dot(fragment, vec2(0.06711056, 0.00583715))));
        }
        """;

    /// <summary>Proxy quad: a camera-facing square around the sphere that contains the whole contribution.</summary>
    private const string PlumeVolumeVertexBody = """
        layout(location = 0) out vec3 vWorldPosition;

        void main()
        {
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float jetLength = max(pp.apexLength.w, 0.05);
            float radius = max(max(pp.stateParams.w, pp.axisExitRadius.w), pp.terrainParams.y);

            vec3 centre = apex + (axis * (jetLength * 0.5));
            float bound = (jetLength * 0.5) + radius + 0.35;

            vec3 right = frame.cameraRight.xyz;
            vec3 up = frame.cameraUp.xyz;

            vec2 corner;
            if (gl_VertexIndex == 0) corner = vec2(-1.0, -1.0);
            else if (gl_VertexIndex == 1) corner = vec2(1.0, -1.0);
            else if (gl_VertexIndex == 2) corner = vec2(1.0, 1.0);
            else if (gl_VertexIndex == 3) corner = vec2(-1.0, -1.0);
            else if (gl_VertexIndex == 4) corner = vec2(1.0, 1.0);
            else corner = vec2(-1.0, 1.0);

            vec3 world = centre + (right * (corner.x * bound)) + (up * (corner.y * bound));
            vWorldPosition = world;
            gl_Position = frame.viewProj * vec4(world, 1.0);
        }
        """;

    public static readonly string PlumeVolumeVertex = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        FrameBlock,
        PlumePushBlock,
        PlumeVolumeVertexBody
    );

    private const string PlumeGlowFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorldPosition;

        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        layout(set = 0, binding = 15) uniform sampler2D plumeField;
        layout(set = 0, binding = 16) uniform sampler2D plumeSpectrum;
        layout(set = 0, binding = 17) uniform sampler2D plumeNoise;
        layout(location = 0) out vec4 outColor;
        """;

    private const string PlumeGlowFragmentBody = """
        void main()
        {
            vec3 origin = frame.cameraPosition.xyz;
            vec3 direction = normalize(vWorldPosition - origin);

            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float jetLength = max(pp.apexLength.w, 0.05);
            float exitRadius = max(pp.axisExitRadius.w, 0.01);

            float sceneDistance = PlumeSceneDistance(gl_FragCoord.xy);
            float soft = max(pp.stateParams.z, 0.02);

            vec3 emission = vec3(0.0);

            // --- Free jet ------------------------------------------------------------------------------------
            // Clip the ray to the cylinder the visible gas occupies, so the eight nodes all land inside it. Using
            // the field's sampling window here instead is a trap: it is metres wider than the plume, and eight
            // nodes spread over that chord alias into bands instead of a flame.
            float radiusBound = max(pp.stateParams.w, exitRadius) + 0.02;
            float enter;
            float leave;
            if (PlumeRayCylinder(origin, direction, apex, axis, jetLength, radiusBound, enter, leave))
            {
                leave = min(leave, sceneDistance + soft);
                if (leave > enter)
                {
                    float span = leave - enter;
                    float dither = PlumeDither(gl_FragCoord.xy);
                    float transmittance = 1.0;

                    // Half the samples cover the near field, the rest the tail. A vacuum plume is a hundred
                    // metres long while everything that matters (the exit, the barrel shock, the first cells)
                    // happens in the first couple of them, so distributing the samples purely by span left a hard
                    // notch at the nozzle: some pixels never landed a sample in the bright part at all.
                    for (int i = 0; i < PlumeSteps; i++)
                    {
                        float t;
                        float stepSize;
                        if (i < PlumeNearSteps)
                        {
                            t = ((float(i) + dither) / float(PlumeNearSteps)) * PlumeNearSplit;
                            stepSize = span * PlumeNearSplit / float(PlumeNearSteps);
                        }
                        else
                        {
                            float tail = (float(i - PlumeNearSteps) + dither) / float(PlumeSteps - PlumeNearSteps);
                            t = PlumeNearSplit + (tail * (1.0 - PlumeNearSplit));
                            stepSize = span * (1.0 - PlumeNearSplit) / float(PlumeSteps - PlumeNearSteps);
                        }

                        vec3 position = origin + (direction * (enter + (span * t)));
                        vec4 field = PlumeFieldAt(position);
                        if (field.x > 0.0005)
                        {
                            float along = clamp(
                                dot(position - apex, axis) / max(max(pp.fieldScales.x, pp.fieldScales.z), 1.0e-4),
                                0.0,
                                1.0
                            );

                            // Only the far end is tapered. There is deliberately no entrance taper: a plume really
                            // does start abruptly at the exit plane, and scaling a fade to the sampled window
                            // darkened the first metres of a long vacuum plume into an obvious gap.
                            float taper = 1.0 - smoothstep(0.90, 1.0, along);

                            // Turbulence paints brightness only, inside the hot gas. Modulating the density
                            // instead (an earlier version) let the noise chew on the silhouette, which reads as a
                            // decorative scalloped outline rather than a flame. The absorption keeps using the
                            // clean field, so the visible boundary stays where the physics puts it.
                            float develop = smoothstep(0.03, 0.35, along);
                            float texture = 1.0;
                            if (develop > 0.0)
                            {
                                float turbulence = PlumeTurbulence(position, along);
                                float interior = smoothstep(1000.0, 1800.0, PlumeDisplayTemperature(field.y, field.z));
                                texture = mix(1.0, 0.45 + (1.15 * turbulence), develop * interior);
                            }

                            float hot = smoothstep(650.0, 950.0, field.y);
                            float sigma = field.x * PlumeAbsorption * hot;
                            float absorbed = 1.0 - exp(-sigma * stepSize);
                            float display = PlumeDisplayTemperature(field.y, field.z);
                            emission += PlumeRadiance(display) * taper * absorbed * texture * transmittance;
                            transmittance *= 1.0 - absorbed;
                        }
                    }
                }
            }

            // --- Wall jet ------------------------------------------------------------------------------------
            // A separate, short integral: the sheet is a few centimetres thick, so sampling it with the plume's
            // quadrature would alias it into stripes. Clip the ray to a slab around the surface instead.
            if (pp.terrainParams.z > 0.001 && pp.terrainParams.x > 0.0)
            {
                float ground = pp.terrainParams.w;
                float slab = exitRadius * 1.5;
                float tA = (-1.0e9);
                float tB = (1.0e9);

                if (abs(direction.y) > 1.0e-5)
                {
                    float t0 = ((ground - slab) - origin.y) / direction.y;
                    float t1 = ((ground + slab) - origin.y) / direction.y;
                    tA = min(t0, t1);
                    tB = max(t0, t1);
                }
                else if (abs(origin.y - ground) > slab)
                {
                    tA = 1.0;
                    tB = 0.0;
                }

                tA = max(tA, 0.0);
                tB = min(tB, sceneDistance + soft);

                if (tB > tA)
                {
                    const int Steps = 16;
                    float span = tB - tA;
                    float stepLength = span / float(Steps);

                    for (int i = 0; i < Steps; i++)
                    {
                        vec3 position = origin + (direction * (tA + (stepLength * (float(i) + 0.5))));
                        float temperature;
                        float density = PlumeWallJetDensity(position, temperature);
                        if (density > 0.0005)
                        {
                            // Same emission/absorption pairing as the free jet, so the sheet saturates instead of
                            // adding up without bound where it is thickest.
                            float absorbed = 1.0 - exp(-density * PlumeAbsorption * 0.35 * stepLength);
                            emission += PlumeRadiance(temperature) * absorbed;
                        }
                    }
                }
            }

            // No length normalisation any more. It was added to stop long vacuum plumes saturating the screen, but
            // it did that by scaling the gain down with the sampled window, and once the field began carrying the
            // jet density instead of the ambient one, that made a hundred-metre vacuum plume vanish. The density
            // channel now falls off by itself as the jet expands, which is where the dimming belongs.
            emission *= pp.colorParams.w * pp.thermal.w * (0.35 + (0.65 * pp.thermal.z));

            // Keep a gradient inside the hottest core instead of clipping everything to flat white.
            emission = emission / (1.0 + (emission * 0.18));

            outColor = vec4(emission, 0.0);
        }
        """;

    /// <summary>Plume glow: the baked field integrated along the view ray, drawn additively.</summary>
    public static string PlumeGlowFragment(bool multisampledDepth)
    {
        var head = PlumeGlowFragmentHead.Replace(
            "#version 450",
            multisampledDepth ? "#version 450\n#define MSAA_DEPTH 1" : "#version 450\n#define MSAA_DEPTH 0"
        );

        if (multisampledDepth)
            head = head.Replace("uniform sampler2D sceneDepth;", "uniform sampler2DMS sceneDepth;");

        return string.Join(
            Environment.NewLine + Environment.NewLine,
            head,
            FrameBlock,
            PlumePushBlock,
            PlumeSpectrumGlsl,
            PlumeFieldGlsl,
            PlumeTurbulenceGlsl,
            PlumeWallJetGlsl,
            PlumeSharedGlsl,
            PlumeQuadratureGlsl,
            PlumeGlowFragmentBody
        );
    }

    private const string PlumeDistortionFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorldPosition;

        layout(set = 0, binding = 8) uniform sampler2D sceneColor;
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        layout(set = 0, binding = 15) uniform sampler2D plumeField;
        layout(set = 0, binding = 16) uniform sampler2D plumeSpectrum;
        layout(location = 0) out vec4 outColor;
        """;

    private const string PlumeDistortionFragmentBody = """
        float PlumeHash(vec2 p)
        {
            return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453123);
        }

        void main()
        {
            vec3 origin = frame.cameraPosition.xyz;
            vec3 direction = normalize(vWorldPosition - origin);
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);

            float jetLength = max(pp.apexLength.w, 0.05);
            float radiusBound = max(pp.stateParams.w, pp.axisExitRadius.w) + 0.02;

            float enter;
            float leave;
            if (!PlumeRayCylinder(origin, direction, apex, axis, jetLength, radiusBound, enter, leave))
                discard;

            float sceneDistance = PlumeSceneDistance(gl_FragCoord.xy);
            leave = min(leave, sceneDistance + max(pp.stateParams.z, 0.02));
            if (leave <= enter)
                discard;

            // Optical depth of the jet along this ray: the thicker the gas, the stronger the shimmer.
            const int HazeSteps = 32;
            float span = leave - enter;
            float stepLength = span / float(HazeSteps);
            float opticalDepth = 0.0;
            for (int i = 0; i < HazeSteps; i++)
            {
                vec3 position = origin + (direction * (enter + (stepLength * (float(i) + 0.5))));
                vec4 field = PlumeFieldAt(position);
                // Only hot gas shimmers: counting the ambient air in the baked field would make the whole proxy
                // quad billow and draw its rectangular edge on screen.
                opticalDepth += field.x * smoothstep(650.0, 950.0, field.y) * stepLength;
            }

            if (opticalDepth <= 0.002)
                discard;

            vec2 resolution = PlumeResolution();
            vec2 screenUv = gl_FragCoord.xy / resolution;
            float time = pp.stateParams.x;

            float noiseA = PlumeHash((screenUv * 9.0) + vec2(time * 0.8, 0.0)) - 0.5;
            float noiseB = PlumeHash((screenUv * 9.0) + vec2(31.0, time * 1.1)) - 0.5;

            vec2 offset = vec2(noiseA, noiseB) * opticalDepth * pp.stateParams.y * 0.004;
            offset = clamp(offset, vec2(-0.008), vec2(0.008));
            vec3 behind = textureLod(sceneColor, clamp(screenUv + offset, vec2(0.001), vec2(0.999)), 0.0).rgb;

            float alpha = 1.0 - exp(-opticalDepth * 0.6);
            outColor = vec4(behind, clamp(alpha, 0.0, 0.55));
        }
        """;

    /// <summary>Plume heat haze: volumetric shimmer of the resolved scene, drawn with the transparent layer.</summary>
    public static string PlumeDistortionFragment(bool multisampledDepth)
    {
        var head = PlumeDistortionFragmentHead.Replace(
            "#version 450",
            multisampledDepth ? "#version 450\n#define MSAA_DEPTH 1" : "#version 450\n#define MSAA_DEPTH 0"
        );

        if (multisampledDepth)
            head = head.Replace("uniform sampler2D sceneDepth;", "uniform sampler2DMS sceneDepth;");

        return string.Join(
            Environment.NewLine + Environment.NewLine,
            head,
            FrameBlock,
            PlumePushBlock,
            PlumeSpectrumGlsl,
            PlumeFieldGlsl,
            PlumeSharedGlsl,
            PlumeQuadratureGlsl,
            PlumeDistortionFragmentBody
        );
    }
}
