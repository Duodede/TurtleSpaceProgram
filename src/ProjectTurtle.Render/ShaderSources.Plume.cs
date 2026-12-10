namespace ProjectTurtle.Render;

/// <summary>
///     Rocket plume shader sources: the camera-facing volumetric march and its heat-haze sibling. Split out of
///     <c>ShaderSources.cs</c> so the plume can be rewritten without touching the rest of the shader text.
/// </summary>
internal static partial class ShaderSources
{
    // ---------------------------------------------------------------------------------------------------
    // Rocket plume (volumetric)
    //
    // The plume is a ray-marched volume, not a surface: the proxy is a camera-facing quad around the plume
    // bounds, and the fragment shader integrates emission and absorption along the view ray through the jet.
    // The shape comes from the nozzle physics (exit Mach from the area ratio, exit pressure from isentropic
    // expansion, shock-cell spacing from the pressure ratio), which is what makes it pinch at sea level,
    // bloom in vacuum and grow shock diamonds only while the jet is under-expanded.
    // ---------------------------------------------------------------------------------------------------

    private const string PlumeNoiseGlsl = """
        float PlumeHash(vec3 p)
        {
            return fract(sin(dot(p, vec3(127.1, 311.7, 74.7))) * 43758.5453123);
        }

        float PlumeValueNoise(vec3 p)
        {
            vec3 cell = floor(p);
            vec3 local = fract(p);
            local = local * local * (3.0 - (2.0 * local));

            float n000 = PlumeHash(cell);
            float n100 = PlumeHash(cell + vec3(1.0, 0.0, 0.0));
            float n010 = PlumeHash(cell + vec3(0.0, 1.0, 0.0));
            float n110 = PlumeHash(cell + vec3(1.0, 1.0, 0.0));
            float n001 = PlumeHash(cell + vec3(0.0, 0.0, 1.0));
            float n101 = PlumeHash(cell + vec3(1.0, 0.0, 1.0));
            float n011 = PlumeHash(cell + vec3(0.0, 1.0, 1.0));
            float n111 = PlumeHash(cell + vec3(1.0, 1.0, 1.0));

            float x00 = mix(n000, n100, local.x);
            float x10 = mix(n010, n110, local.x);
            float x01 = mix(n001, n101, local.x);
            float x11 = mix(n011, n111, local.x);

            return mix(mix(x00, x10, local.y), mix(x01, x11, local.y), local.z);
        }

        float PlumeNoise(vec3 p)
        {
            return (0.55 * PlumeValueNoise(p)) + (0.3 * PlumeValueNoise(p * 2.1)) + (0.15 * PlumeValueNoise(p * 4.3));
        }
        """;

    /// <summary>
    ///     Planckian colour, the same fit as <c>RocketPlume.Blackbody</c> on the CPU. Keeping both in sync matters:
    ///     the CPU side drives the demo and the smoke test, the GPU side drives the per-sample temperature.
    /// </summary>
    private const string PlumeBlackbodyGlsl = """
        float PlumeToLinear(float channel)
        {
            return channel <= 0.04045 ? (channel / 12.92) : pow((channel + 0.055) / 1.055, 2.4);
        }

        vec3 PlumeBlackbody(float kelvin)
        {
            float t = clamp(kelvin, 1000.0, 40000.0) / 100.0;
            float red;
            float green;
            float blue;

            if (t <= 66.0)
            {
                red = 255.0;
                green = (99.4708025861 * log(t)) - 161.1195681661;
            }
            else
            {
                red = 329.698727446 * pow(t - 60.0, -0.1332047592);
                green = 288.1221695283 * pow(t - 60.0, -0.0755148492);
            }

            if (t >= 66.0)
                blue = 255.0;
            else if (t <= 19.0)
                blue = 0.0;
            else
                blue = (138.5177312231 * log(t - 10.0)) - 305.0447927307;

            return vec3(
                PlumeToLinear(clamp(red, 0.0, 255.0) / 255.0),
                PlumeToLinear(clamp(green, 0.0, 255.0) / 255.0),
                PlumeToLinear(clamp(blue, 0.0, 255.0) / 255.0)
            );
        }

        // Stefan-Boltzmann relative radiance, the same curve as RocketPlume.Intensity on the CPU.
        float PlumeIntensity(float kelvin)
        {
            float ratio = clamp(kelvin, 800.0, 6000.0) / 1600.0;
            float r2 = ratio * ratio;
            return min(r2 * r2, 40.0);
        }
        """;
    /// <summary>Push block shared by every plume stage. Layout must match <c>PlumeConstants</c>.</summary>
    private const string PlumePushBlock = """
        layout(push_constant) uniform PlumePush
        {
            vec4 apexLength;        // xyz = exit plane centre, w = visible length
            vec4 axisExitRadius;    // xyz = exhaust direction, w = nozzle exit radius
            vec4 geometry;          // x = tan(lip angle), y = cell length, z = first shock station, w = Mach disk radius
            vec4 thermal;           // x = exit temperature, y = chamber temperature, z = cell count, w = Mach disk strength
            vec4 gasParams;         // x = gamma, y = pe/pa, z = shock strength, w = soot
            vec4 emissionParams;    // x = density scale, y = intensity, z = absorption, w = throttle
            vec4 bandParams;        // rgb = band emission colour, w = band fraction
            vec4 stateParams;       // x = time, y = mixing tangent, z = distortion, w = soft distance
        } pp;
        """;

    private const string PlumeVolumeVertexBody = """
        layout(location = 0) out vec3 vWorldPosition;

        // Radius of the sphere that contains the whole marching volume. The same function is used by the
        // fragment bounds test, so the proxy quad can never clip the field.
        float PlumeBoundsRadius()
        {
            float jetLength = max(pp.apexLength.w, 0.01);
            float exitRadius = max(pp.axisExitRadius.w, 0.001);
            float lobe = max(max(pp.geometry.x, pp.stateParams.y), 0.12);
            float maxRadius = exitRadius + (jetLength * (lobe + 0.10)) + pp.geometry.w;
            return (0.5 * jetLength) + maxRadius;
        }

        void main()
        {
            vec3 apex = pp.apexLength.xyz;
            float jetLength = pp.apexLength.w;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float bound = PlumeBoundsRadius();

            // Bounding sphere of the jet volume; the quad is built in the camera's screen plane so it always
            // covers the marcher's working set without any per-plume draw state.
            vec3 center = apex + (axis * (jetLength * 0.5));

            vec3 right = frame.cameraRight.xyz;
            vec3 up = frame.cameraUp.xyz;

            // Two triangles from the vertex index (0..5): (-1,-1) (1,-1) (1,1) / (-1,-1) (1,1) (-1,1).
            vec2 corner;
            if (gl_VertexIndex == 0) corner = vec2(-1.0, -1.0);
            else if (gl_VertexIndex == 1) corner = vec2(1.0, -1.0);
            else if (gl_VertexIndex == 2) corner = vec2(1.0, 1.0);
            else if (gl_VertexIndex == 3) corner = vec2(-1.0, -1.0);
            else if (gl_VertexIndex == 4) corner = vec2(1.0, 1.0);
            else corner = vec2(-1.0, 1.0);

            vec3 world = center + (right * (corner.x * bound)) + (up * (corner.y * bound));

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

    /// <summary>Shared ray bounds + density field for the plume volume.</summary>
    private const string PlumeVolumeFieldGlsl = """
        // Radius of the sphere that contains the marching volume. Keep in sync with the vertex shader.
        float PlumeBoundsRadius()
        {
            float jetLength = max(pp.apexLength.w, 0.01);
            float exitRadius = max(pp.axisExitRadius.w, 0.001);
            float lobe = max(max(pp.geometry.x, pp.stateParams.y), 0.12);
            float maxRadius = exitRadius + (jetLength * (lobe + 0.10)) + pp.geometry.w;
            return (0.5 * jetLength) + maxRadius;
        }

        // Conservative ray/cylinder clip around the marching volume. A sphere wastes most of the samples on
        // empty space for a long plume; the cylinder keeps the step size small enough to resolve the Mach disk
        // and the shock cells. The vertex proxy still uses the larger bounding sphere.
        bool PlumeRayBounds(vec3 origin, vec3 direction, out float enter, out float leave)
        {
            vec3 apex = pp.apexLength.xyz;
            float jetLength = max(pp.apexLength.w, 0.01);
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float exitRadius = pp.axisExitRadius.w;
            float lobe = max(max(pp.geometry.x, pp.stateParams.y), 0.08);
            float radius = exitRadius + (jetLength * lobe) + max(pp.geometry.w, 0.05) + 0.15;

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

        float PlumeMachFromPressureRatio(float pressureRatio, float gamma)
        {
            float inner = pow(max(pressureRatio, 1.0), (gamma - 1.0) / gamma) - 1.0;
            return sqrt(max((2.0 / (gamma - 1.0)) * inner, 0.0));
        }

        float PlumeShockPressureRatio(float mach, float gamma)
        {
            float m2 = max(mach * mach, 1.0);
            return 1.0 + ((2.0 * gamma / (gamma + 1.0)) * (m2 - 1.0));
        }

        float PlumeShockTemperatureRatio(float mach, float gamma)
        {
            float m2 = max(mach * mach, 1.0);
            float pressure = PlumeShockPressureRatio(mach, gamma);
            float density = ((gamma + 1.0) * m2) / (2.0 + ((gamma - 1.0) * m2));
            return pressure / max(density, 1.0e-4);
        }

        float PlumeShockDensityRatio(float mach, float gamma)
        {
            float m2 = max(mach * mach, 1.0);
            return ((gamma + 1.0) * m2) / (2.0 + ((gamma - 1.0) * m2));
        }

        // Static pressure divided by ambient at axial distance x. The phase is anchored at the first shock
        // station (the Mach disk when one exists): half a cell of expansion from the lip, then full cells whose
        // strength decays as turbulent mixing takes over.
        float PlumePressureOverAmbient(float x, out float phase)
        {
            float jetLength = max(pp.apexLength.w, 1.0e-3);
            float station = clamp(pp.geometry.z, 1.0e-4, jetLength * 0.95);
            float cellLength = max(pp.geometry.y, 1.0e-3);
            float ratio = max(pp.gasParams.y, 1.0e-3);
            float amplitude = ratio - 1.0;

            phase = (x < station)
                ? 0.5 * (x / station)
                : 0.5 + ((x - station) / cellLength);

            float wave = cos(6.28318530718 * phase);
            float decay = 1.0;
            if (x > station)
            {
                float cells = (x - station) / cellLength;
                decay = exp(-max(cells, 0.0) / 3.0);
                float coreEnd = station + (max(pp.thermal.z, 0.5) * cellLength);
                decay *= 1.0 - smoothstep(coreEnd, coreEnd + (1.5 * cellLength), x);
            }

            // In a very thin atmosphere the shock train disappears and the jet simply expands, so the pressure
            // relaxes monotonically instead of oscillating. ShockStrength is the shared switch for that.
            float shockWeight = clamp(pp.gasParams.z, 0.0, 1.0);
            float freeScale = max(4.0 * pp.axisExitRadius.w, 0.12 * jetLength);
            float freeDecay = exp(-x / freeScale);
            float profile = mix(freeDecay, wave * decay, shockWeight);

            return max(1.0 + (amplitude * profile), 0.008);
        }

        // Centerline temperature from the pressure field. Density is handled separately from the expansion
        // envelope (mass conservation), because the isentropic density at a shock-cell minimum drops by orders
        // of magnitude and would tear the plume into disconnected bubbles.
        void PlumeCoreState(float x, out float mach, out float temperature)
        {
            float gamma = max(pp.gasParams.x, 1.05);
            float phase;
            float pressureRatio = PlumePressureOverAmbient(x, phase);

            float chamberTemperature = max(pp.thermal.y, 300.0);
            float exitTemperature = max(pp.thermal.x, 200.0);
            float p0OverPe = pow(chamberTemperature / exitTemperature, gamma / (gamma - 1.0));
            float p0OverAmbient = p0OverPe * max(pp.gasParams.y, 1.0e-3);
            float pOverP0 = pressureRatio / max(p0OverAmbient, 1.0e-6);

            mach = PlumeMachFromPressureRatio(1.0 / max(pOverP0, 1.0e-9), gamma);
            mach = clamp(mach, 0.05, 12.0);
            temperature = chamberTemperature / (1.0 + (0.5 * (gamma - 1.0) * mach * mach));
        }

        float PlumeEnvelopeRadius(float x, float coreRadius)
        {
            float cellLength = max(pp.geometry.y, 1.0e-3);
            float blend = 1.0 - exp(-x / cellLength);
            float angle = mix(pp.geometry.x, pp.stateParams.y, blend);
            float envelope = pp.axisExitRadius.w + (angle * x);
            envelope = max(envelope, 0.28 * pp.axisExitRadius.w);
            return max(envelope, coreRadius);
        }

        // Emissivity and radiating temperature at one point of the jet. The shape, the shock train, the Mach
        // disk and the temperature all come from the same pressure field: there is no separate authored flame
        // profile to keep in sync.
        float PlumeSample(vec3 position, out float temperature)
        {
            temperature = 0.0;

            vec3 apex = pp.apexLength.xyz;
            float jetLength = max(pp.apexLength.w, 1.0e-3);
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float exitRadius = max(pp.axisExitRadius.w, 1.0e-3);

            vec3 relative = position - apex;
            float x = dot(relative, axis);
            if (x <= 0.0 || x >= jetLength)
                return 0.0;

            float u = x / jetLength;
            float radius = length(relative - (axis * x));

            float mach;
            float coreTemperature;
            PlumeCoreState(x, mach, coreTemperature);

            float cellLength = max(pp.geometry.y, 1.0e-3);
            float station = max(pp.geometry.z, 1.0e-4);
            float phase = (x < station) ? 0.5 * (x / station) : 0.5 + ((x - station) / cellLength);
            float shockWeight = clamp(pp.gasParams.z, 0.0, 1.0);

            // The density follows the expansion envelope (mass conservation), not the instantaneous isentropic
            // pressure. This keeps the jet continuous through the expansion half of each shock cell instead of
            // tearing it into a row of disconnected bubbles.
            float envelope = PlumeEnvelopeRadius(x, 0.0);

            float pressureExcess = max(pp.gasParams.y - 1.0, 0.0);
            float barrelLimit = exitRadius * min(1.15 + (0.55 * sqrt(pressureExcess)), 5.0);
            float coreRadius = clamp(envelope * 0.55, 0.90 * exitRadius, barrelLimit);
            coreRadius *= 1.0 + (0.07 * cos(6.28318530718 * phase) * shockWeight);

            // Turbulence is sampled in jet-local Cartesian coordinates and scrolled downstream. This avoids the
            // axisymmetric bands that a (u, radius) parameterisation produces, so the filaments look torn rather
            // than like stacked rings.
            vec3 tangentA = normalize(cross(axis, abs(axis.y) > 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)));
            vec3 tangentB = cross(axis, tangentA);
            vec2 lateral = vec2(dot(relative, tangentA), dot(relative, tangentB));
            float time = pp.stateParams.x;
            float scroll = time * (2.0 + (3.0 * pp.emissionParams.w));

            vec3 q = vec3(lateral.x / exitRadius, lateral.y / exitRadius, (x / exitRadius) - scroll);
            float turbulence = (0.55 * PlumeNoise(q * 0.8))
                + (0.30 * PlumeNoise((q * 2.1) + vec3(3.1, -1.7, 0.0)))
                + (0.15 * PlumeNoise((q * 4.3) + vec3(-2.3, 5.1, 0.0)));
            float filaments = PlumeNoise((q * 3.2) + vec3(7.0, 1.0, -scroll * 0.6));
            filaments = (0.70 * filaments) + (0.30 * PlumeNoise((q * 7.0) + vec3(-5.0, 2.0, -scroll * 1.4)));
            filaments = smoothstep(0.18, 0.82, filaments);
            turbulence = clamp(((turbulence - 0.5) * 1.7) + 0.5, 0.0, 1.0);

            envelope *= 1.0 + (0.02 * (turbulence - 0.5) * smoothstep(0.02, 0.35, u));

            float normalized = radius / max(envelope, 1.0e-4);
            if (normalized >= 1.02)
                return 0.0;

            // A broad, soft edge: a hard radial cut shows the ray-march steps as slabs. The visible edge sits
            // well inside the geometric envelope because the outermost gas is too rarefied to emit.
            float edge = 1.0 - smoothstep(0.45, 1.0, normalized);

            float coreEdge = max(coreRadius, 0.25 * exitRadius);
            float coreSharpness = 1.8;
            float coreRadiusRatio = radius / coreEdge;
            float core = exp(-coreSharpness * coreRadiusRatio * coreRadiusRatio);
            float shearWidth = max(0.22 * coreEdge, 0.06 * exitRadius);
            float shearOffset = (radius - coreEdge) / shearWidth;
            float shear = exp(-shearOffset * shearOffset);
            float halo = pow(max(1.0 - normalized, 0.0), 2.0);

            // Shock train: the pressure maxima downstream of the first station are the Mach diamonds. The
            // station itself is the Mach disk, handled separately below.
            float nodeOffset = (phase - floor(phase + 0.5)) / 0.055;
            float node = exp(-nodeOffset * nodeOffset);
            node *= smoothstep(0.80, 1.05, phase);
            node *= exp(-max(phase - 1.0, 0.0) * 0.55);
            float nodeRadius = radius / max(0.30 * coreRadius, 0.18 * exitRadius);
            node *= exp(-2.5 * nodeRadius * nodeRadius);

            float diskWidth = max(0.012 * jetLength, 0.12 * exitRadius);
            float diskOffset = (x - station) / diskWidth;
            float disk = exp(-diskOffset * diskOffset);
            float diskRadius = max(pp.geometry.w, 0.2 * exitRadius);
            float diskMask = 1.0 - smoothstep(0.78 * diskRadius, 1.05 * diskRadius, radius);
            float machDisk = disk * diskMask * pp.thermal.w;

            // 1) Flame column. The core is dense and hot; the shock diamonds and the Mach disk add emission.
            float coreWeight = core * (0.35 + (1.15 * filaments));
            coreWeight *= 1.0 + (machDisk * 1.5);

            // 2) Shear layer: afterburning with ambient oxygen, strongest at the visible boundary.
            float shearWeight = shear * (0.35 + (0.80 * turbulence) + (0.50 * filaments));

            // 3) Halo: the rarefied, wide part of the plume.
            float haloWeight = halo * (0.015 + (0.07 * filaments)) * edge;

            float axial = 1.0 - smoothstep(0.72, 1.0, u);

            // Mass conservation in the expanding envelope. The isentropic pressure minimum of a shock cell
            // would give a density collapse and tear the plume into disconnected bubbles; this mean profile
            // stays continuous, and the shocks modulate it by their compression ratio.
            float expansionArea = max(envelope / exitRadius, 1.0);
            float meanDensity = pow(expansionArea, -1.6);
            float compression = PlumeShockDensityRatio(mach, max(pp.gasParams.x, 1.05));
            float shockCompression = 1.0
                + (node * shockWeight * 0.80 * (compression - 1.0))
                + (machDisk * (compression - 1.0));

            float density = (coreWeight + shearWeight + haloWeight)
                * meanDensity * shockCompression * axial * edge * pp.emissionParams.x;

            // A freely expanding plume rarefies as it grows: without this the broad vacuum cone integrates to
            // the same brightness along its whole length and reads as a solid balloon.
            float expansionBroadening = clamp((pp.gasParams.y - 1.0) / 20.0, 0.0, 1.0);
            density *= mix(1.0, exp(-0.5 * u), expansionBroadening);

            // The normal shock is much hotter than the isentropic core: use the exact normal-shock temperature
            // ratio at the local upstream Mach number. The oblique shocks at the diamonds heat the gas less.
            float shockTemperature = coreTemperature * PlumeShockTemperatureRatio(mach, max(pp.gasParams.x, 1.05));
            float heated = mix(coreTemperature, shockTemperature, clamp(node * 0.55, 0.0, 0.85));
            heated = mix(heated, shockTemperature * 1.05, clamp(machDisk, 0.0, 0.95));

            // Afterburning: residual fuel burns with ambient oxygen. This is why the sea-level plume is much
            // brighter than the vacuum plume and why the peak sits in the shear layer, not on the axis. The
            // small floor represents self-oxidising propellants (APCP, hypergolics) and the residual fuel that
            // keeps a thin-atmosphere plume radiating instead of collapsing to a cold red haze.
            float oxygen = clamp((1.0 / (1.0 + (0.15 * pp.gasParams.y))) + 0.22, 0.28, 0.95);
            float afterburn = pp.thermal.y * (0.45 + (0.45 * oxygen)) * (0.35 + (0.65 * shear));
            heated = mix(heated, max(heated, afterburn), clamp(shear * 0.85, 0.0, 0.95));

            // Radiating gas does not equilibrate all the way down to the isentropic static temperature: the
            // bright part of a rocket plume is still burning / shock-heated. A floor tied to the chamber
            // temperature represents that non-equilibrium emission without a per-fuel colour ramp.
            heated = max(heated, pp.thermal.y * 0.45);

            // Turbulent mixing creates hot and cool pockets; this is what gives the flame its colour breakup
            // instead of a single flat orange volume.
            temperature = clamp(heated * (0.90 + (0.20 * turbulence)), 600.0, 6000.0);
            return density;
        }
        """;


    private const string PlumeVolumeShared = """
        vec2 PlumeResolution()
        {
        #if MSAA_DEPTH
            return vec2(textureSize(sceneDepth));
        #else
            return vec2(textureSize(sceneDepth, 0));
        #endif
        }

        float PlumeSceneDistance(vec2 fragmentCoord)
        {
            vec2 resolution = PlumeResolution();
            vec2 uv = fragmentCoord / resolution;
            ivec2 pixel = clamp(ivec2(fragmentCoord), ivec2(0), ivec2(resolution) - ivec2(1));
            float rawDepth = texelFetch(sceneDepth, pixel, 0).r;
            vec4 world = frame.invViewProj * vec4((uv * 2.0) - 1.0, rawDepth, 1.0);
            return length((world.xyz / world.w) - frame.cameraPosition.xyz);
        }
        """;

    private const string PlumeGlowFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorldPosition;

        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        layout(location = 0) out vec4 outColor;
        """;

    private const string PlumeGlowFragmentBody = """
        void main()
        {
            vec3 origin = frame.cameraPosition.xyz;
            vec3 direction = normalize(vWorldPosition - origin);

            float enter;
            float leave;
            if (!PlumeRayBounds(origin, direction, enter, leave))
                discard;

            // Terrain interaction: clip the volume at the first opaque surface, so the plume stops at the
            // ground instead of glowing through it.
            float sceneDistance = PlumeSceneDistance(gl_FragCoord.xy);
            leave = min(leave, sceneDistance + pp.stateParams.w);
            if (leave <= enter)
                discard;

            const int Steps = 96;
            float stepSize = (leave - enter) / float(Steps);

            // Interleaved gradient dither breaks up the stepping without any noise texture.
            float dither = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));

            vec3 emission = vec3(0.0);
            float transmittance = 1.0;
            float travel = enter + (stepSize * dither);
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float jetLength = max(pp.apexLength.w, 1.0e-3);

            for (int i = 0; i < Steps; i++)
            {
                vec3 position = origin + (direction * travel);
                float temperature;
                float density = PlumeSample(position, temperature);

                if (density > 0.0005)
                {
                    // Continuum (soot) plus non-continuum band emission. The band fraction is a property of the
                    // propellant and its excitation follows the local temperature: colour is not a fixed ramp.
                    float excitation = smoothstep(600.0, 1300.0, temperature);
                    vec3 radiance = mix(
                        PlumeBlackbody(temperature),
                        pp.bandParams.xyz,
                        clamp(pp.bandParams.w * excitation, 0.0, 0.85)
                    );

                    // Soot: the core runs rich, which dims the light near the nozzle and absorbs what is behind.
                    float along = clamp(dot(position - pp.apexLength.xyz, axis) / jetLength, 0.0, 1.0);
                    radiance *= mix(1.0, 0.55, pp.gasParams.w * (1.0 - along));
                    radiance *= PlumeIntensity(temperature) * pp.emissionParams.y;

                    emission += radiance * density * stepSize * transmittance;
                    transmittance *= exp(-density * pp.emissionParams.z * stepSize);
                }

                travel += stepSize;
            }

            // Display calibration: the integral is physically scaled, so the hottest core accumulates values
            // far above what the tone curve can show. A saturating transfer keeps the gradient inside the core
            // (and the shock knots visible) instead of clipping everything to flat white.
            emission = emission / (1.0 + (emission * 0.30));

            outColor = vec4(emission, 0.0);
        }
        """;

    /// <summary>Plume glow: volumetric emission integrated along the view ray, drawn additively.</summary>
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
            PlumeNoiseGlsl,
            PlumeBlackbodyGlsl,
            PlumeVolumeShared,
            PlumeVolumeFieldGlsl,
            PlumeGlowFragmentBody
        );
    }

    private const string PlumeDistortionFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorldPosition;

        layout(set = 0, binding = 8) uniform sampler2D sceneColor;
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;

        layout(location = 0) out vec4 outColor;
        """;

    private const string PlumeDistortionFragmentBody = """
        void main()
        {
            vec3 origin = frame.cameraPosition.xyz;
            vec3 direction = normalize(vWorldPosition - origin);

            float enter;
            float leave;
            if (!PlumeRayBounds(origin, direction, enter, leave))
                discard;

            float sceneDistance = PlumeSceneDistance(gl_FragCoord.xy);
            leave = min(leave, sceneDistance + pp.stateParams.w);
            if (leave <= enter)
                discard;

            const int Steps = 32;
            float stepSize = (leave - enter) / float(Steps);
            float travel = enter + (stepSize * 0.5);

            // Optical depth of the jet along this ray: the thicker the gas, the stronger the shimmer.
            float opticalDepth = 0.0;
            for (int i = 0; i < Steps; i++)
            {
                vec3 position = origin + (direction * travel);
                float temperature;
                opticalDepth += PlumeSample(position, temperature) * stepSize;
                travel += stepSize;
            }

            if (opticalDepth <= 0.001)
                discard;

            vec2 resolution = PlumeResolution();
            vec2 screenUv = gl_FragCoord.xy / resolution;
            float time = pp.stateParams.x;

            // Two scrolling noise fields bent radially around the plume axis give the rising heat pattern.
            float noiseA = PlumeNoise(vec3(screenUv * 9.0, time * 0.8)) - 0.5;
            float noiseB = PlumeNoise(vec3((screenUv * 9.0) + 31.0, (time * 1.1) + 7.0)) - 0.5;

            // Keep the offset small: the density integral can be large, and an unclamped offset smears the
            // bright Mach disk across tens of pixels as a ghost bar.
            vec2 offset = vec2(noiseA, noiseB) * opticalDepth * pp.stateParams.z * 0.004;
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
            PlumeNoiseGlsl,
            PlumeVolumeShared,
            PlumeVolumeFieldGlsl,
            PlumeDistortionFragmentBody
        );
    }
}
