namespace TSP.Render;

/// <summary>
///     Mesh-based near-viewocean pass: a camera-following polar grid on the sea sphere whose vertices are
///     displaced by a sum of Gerstner waves + noise (real 3D swell shape, not a flat sphere with normal-mapped
///     ripples). The fragment shader reuses the same waves for analytic normals, trims the coast with the
///     static terrain height map, and shades absorption / refraction / sky reflection / glint / fresh foam.
/// </summary>
internal static partial class ShaderSources
{
    // Wave spectrum constants are injected from OceanWaveField so the CPU base-phase calculation and the
    // shader always use the exact same wavelengths / fan angles / weights.
    private static readonly string OceanWaveShared = BuildOceanWaveShared();

    private static string BuildOceanWaveShared()
    {
        static string Fmt(float[] values)
        {
            var builder = new System.Text.StringBuilder();
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0)
                    builder.Append(", ");
                builder.Append(values[i].ToString("0.0####", System.Globalization.CultureInfo.InvariantCulture));
            }
            return builder.ToString();
        }

        int count = OceanWaveField.WaveCount;
        return $$"""
        // {{count}} Gerstner waves with incommensurate wavelengths, evaluated in coordinates local to the
        // camera's sea anchor. The large absolute phase term k·(dir·anchor) arrives precomputed on the CPU
        // (wp.wavePhase0/1, double precision) and the shader only adds k·(dir·localOffset), so:
        //   · the wave field is fixed in the body-fixed world frame and never follows the camera;
        //   · coordinates stay small (no 0.25 m float32 quantisation at planet-radius magnitudes, which used
        //     to break normals along mesh triangle edges into straight bright slivers).
        // The slow non-periodic noise fields (warp / wave-group envelope / bend) may use the slightly coarser
        // absolute coordinate (qAnchor + qLocal) — their cells are tens to hundreds of metres.
        // `sampleSpacing` > 0 fades waves / chop noise the sampler cannot resolve: the polar-grid vertex
        // spacing in the vertex path (avoids faceted/aliased grid bumps) and the pixel footprint in the
        // fragment path (avoids moiré from sub-pixel wave normals at distance).
        float OceanHash(float n)
        {
            return fract(sin(n * 127.1 + 311.7) * 43758.5453);
        }

        // Smooth world-anchored "noise": four plane waves with incommensurate directions and wavelengths,
        // propagated from phases precomputed on the CPU at the chart anchor (wp.waveNoisePhase) plus the local
        // chart offset. Each of the two low-frequency waves and two high-frequency waves is a C-infinity sine,
        // with no lattice cells: value-noise hashing created flat cell borders that showed up as a grid of
        // per-triangle shading patches (cells ~40 m) and as moiré in the shoreline foam.
        vec4 OceanNoiseTheta(vec2 qLocal, float time)
        {
            const float noiseKX[4] = float[4]({{Fmt(OceanWaveField.NoiseKX)}});
            const float noiseKZ[4] = float[4]({{Fmt(OceanWaveField.NoiseKZ)}});
            const float noiseDrift[4] = float[4]({{Fmt(OceanWaveField.NoiseDrift)}});
            return vec4(
                (qLocal.x * noiseKX[0]) + (qLocal.y * noiseKZ[0]) + wp.waveNoisePhase.x + (time * noiseDrift[0]),
                (qLocal.x * noiseKX[1]) + (qLocal.y * noiseKZ[1]) + wp.waveNoisePhase.y + (time * noiseDrift[1]),
                (qLocal.x * noiseKX[2]) + (qLocal.y * noiseKZ[2]) + wp.waveNoisePhase.z + (time * noiseDrift[2]),
                (qLocal.x * noiseKX[3]) + (qLocal.y * noiseKZ[3]) + wp.waveNoisePhase.w + (time * noiseDrift[3])
            );
        }

        vec3 OceanWaveDisp(vec2 qLocal, vec2 qAnchor, float time, float steepness, float sampleSpacing)
        {
            vec2 wind = wp.windMask.xy;
            if (dot(wind, wind) < 1.0e-4)
                wind = vec2(1.0, 0.0);
            wind = normalize(wind);
            float wavelength = max(wp.wave.x, 4.0);
            float speed = max(wp.wave.z, 0.05);
            vec2 q = qAnchor + qLocal;

            // Two-scale smooth warp: two low-frequency plane waves bend/merge crests (each vector component from
            // an independent wave), two high-frequency waves roughen the crest outlines.
            vec4 th = OceanNoiseTheta(qLocal, time);
            // The ~35 m fine warp and the ~33 m chop ripple have to fade with the sampler spacing as well;
            // fading only the wave amplitudes left their phase modulation aliasing the normals at grazing angles.
            float fineFade = sampleSpacing > 0.0 ? smoothstep(2.0, 4.0, 35.0 / sampleSpacing) : 1.0;
            vec2 warp = vec2(sin(th.x), sin(th.y)) * 17.0;
            vec2 fine = vec2(sin(th.z), sin(th.w)) * 1.25 * fineFade;
            vec2 warpOffset = warp + fine;
            vec2 qLocalW = qLocal + warpOffset;
            vec2 qwAbs = q + warpOffset;

            // Drifting wave-group envelope: loud/quiet patches of sea (0.55 .. 1.40), built from coupled
            // low-frequency waves so the pattern never repeats on a lattice.
            // Integer phase multipliers only: the CPU wraps each phase to [0, 2π), and sin(m*θ + n*φ) is invariant
            // under 2π wraps only when m and n are integers. Non-integer factors made the envelope jump every
            // time the camera drifted across a wrap boundary (visible as the waves suddenly "resetting").
            float group = 0.5 + (0.30 * sin((2.0 * th.x) + th.y + 2.1)) + (0.20 * sin(th.y - (2.0 * th.x) + 5.3));
            group = clamp(group, 0.0, 1.0);
            float steep = steepness * (0.55 + (0.85 * group));

            const float fanAngles[{{count}}] = float[{{count}}]({{Fmt(OceanWaveField.FanAngles)}});
            const float waveScale[{{count}}] = float[{{count}}]({{Fmt(OceanWaveField.WaveScales)}});
            const float waveWeight[{{count}}] = float[{{count}}]({{Fmt(OceanWaveField.WaveWeights)}});
            const float phaseOffset[{{count}}] = float[{{count}}]({{Fmt(OceanWaveField.PhaseOffsets)}});
            float basePhases[{{count}}] = float[{{count}}](
                wp.wavePhase0.x, wp.wavePhase0.y, wp.wavePhase0.z, wp.wavePhase0.w,
                wp.wavePhase1.x, wp.wavePhase1.y, wp.wavePhase1.z, wp.wavePhase1.w
            );
            vec3 sum = vec3(0.0);
            for (int i = 0; i < {{count}}; i++)
            {
                float fi = float(i);
                float h1 = OceanHash(fi * 1.37 + 2.1);
                float h2 = OceanHash(fi * 3.71 + 7.3);
                float fan = fanAngles[i];
                float c = cos(fan);
                float s = sin(fan);
                vec2 dir = normalize(vec2((wind.x * c) - (wind.y * s), (wind.x * s) + (wind.y * c)));
                float lambda = max(wavelength * waveScale[i], 2.5);
                float k = 6.2831853 / lambda;
                float omega = sqrt(9.81 * k) * speed * (0.80 + (0.40 * h2));
                // Smooth phase wobble (~190 m features): breaks identical crest repetitions.
                float bend = 0.5 + (0.5 * sin((3.0 * th.x) + th.y + (fi * 1.9)));
                float n1 = sin((qwAbs.x * (0.013 + (0.008 * h1))) + (qwAbs.y * (0.010 + (0.006 * h2))) + (time * (0.11 + (0.09 * h1))) + (fi * 1.3));
                float n2 = cos((qwAbs.y * (0.019 + (0.007 * h2))) - (qwAbs.x * (0.011 + (0.006 * h1))) - (time * (0.09 + (0.06 * h2))) + (fi * 0.7));
                float phase = basePhases[i] + (dot(dir, qLocalW) * k) - (time * omega)
                    + ((bend - 0.5) * 1.6) + (n1 * n2 * 0.35) + phaseOffset[i];
                float resolved = sampleSpacing > 0.0 ? smoothstep(3.0, 6.0, lambda / sampleSpacing) : 1.0;
                float amp = steep * waveWeight[i] * 0.75 / max(k, 0.0005) * resolved;
                float chop = clamp(steep * waveWeight[i] * 8.0, 0.0, 1.25) * resolved;
                sum.xy += dir * (chop * amp * cos(phase));
                sum.z += amp * sin(phase);
            }
            float chopFade = fineFade;
            float chopNoise = sin((qwAbs.x * 0.19) + (qwAbs.y * 0.15) + (time * 0.9))
                * cos((qwAbs.y * 0.23) - (qwAbs.x * 0.13) - (time * 0.7));
            sum.z += chopNoise * 0.12 * steep * 0.75 * 4.0 * chopFade;
            return sum;
        }
        """;
    }

    private const string OceanMeshVertexBody = """
        layout(location = 0) in float aT;     // ring 0..1 (log radial)
        layout(location = 1) in float aAngle; // angle (rad)
        layout(set = 0, binding = 2) uniform sampler2D materialTextures[128];
        layout(location = 0) out vec3 vWorld;
        layout(location = 1) out vec3 vRadial;
        layout(location = 2) out vec2 vCoord;
        layout(location = 3) out float vShoal;
        layout(location = 4) out float vWaveFade;

        vec2 OceanEquirectUv(vec3 direction)
        {
            return vec2(
                atan(direction.z, direction.x) * 0.15915494 + 0.5,
                0.5 - (asin(clamp(direction.y, -1.0, 1.0)) * 0.31830989)
            );
        }

        void main()
        {
            vec3 cam = frame.cameraPosition.xyz;
            vec3 center = wp.centerRadius.xyz + wp.centerRadiusLo.xyz;
            vec3 up = normalize(cam - center);
            float R = wp.centerRadius.w;
            float distEye = max(length(cam - center), R + 0.05);
            float horizon = R * acos(clamp(R / distEye, 0.0, 1.0));
            float sMax = max(horizon * 1.2, 4000.0);
            float t = clamp(aT, 0.0, 1.0);
            float s = exp(log(0.75) + (t * (log(sMax) - log(0.75))));
            float ang = aAngle;

            // Local body-fixed frame at the anchor: east = increasing longitude (+R·lon), north = increasing
            // latitude (+R·lat) — must match the chart convention RenderExtract uses for the CPU base phase.
            vec3 reference = abs(up.y) > 0.99 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0);
            vec3 east = normalize(cross(up, reference));
            vec3 north = cross(east, up);
            vec3 tangent = (cos(ang) * east) + (sin(ang) * north);
            vec2 planar = vec2(s * cos(ang), s * sin(ang));

            // Wave damping near the shore: sample the static height map along the un-displaced direction.
            float shoal = 1.0;
            if (wp.terrainParams.w > 0.5)
            {
                int heightIndex = int(wp.terrainParams.z + 0.5);
                float sr0 = s / R;
                vec3 pdir0 = (cos(sr0) * up) + (sin(sr0) * tangent);
                float raw = textureLod(materialTextures[heightIndex], OceanEquirectUv(pdir0), 0.0).r;
                float depth = max((wp.terrainParams.x - raw) * wp.terrainParams.y, 0.0);
                shoal = smoothstep(0.5, 14.0, depth);
            }

            // Wave coordinates live on the body's equirectangular chart (metres: R·longitude, R·latitude),
            // anchored at the sea point below the eye: the anchor's absolute chart coordinates (groundHi.xy +
            // groundLo.xy) only feed the slow noise fields; each vertex adds its small local offset expressed
            // in chart metric (east offset / cos(latitude), north offset). The large absolute phase is
            // precomputed on the CPU, so the wave field stays fixed in the body frame as the camera moves,
            // while all shader-side coordinates stay small and precise.
            vec3 offset3 = (((cos(s / R) - 1.0) * R) * up) + ((sin(s / R) * R) * tangent);
            float cosLat = max(sqrt(max(1.0 - (up.y * up.y), 0.0)), 0.05);
            vec2 qLocal = vec2(dot(offset3, east) / cosLat, dot(offset3, north));
            vec2 qAnchor = wp.groundHi.xy + wp.groundLo.xy;
            // Waves only live in the near field, and "near" scales with how high the camera is: at ground
            // level the band is 0.6-1.7 km, but from orbit that band is far below the view and the visible sea
            // became a perfectly smooth mirror (the oily, viscous look). Scale the radius with the camera
            // height above the sea so high viewpoints keep a readable wave field out to a few km.
            float camHeight = max(length(cam - center) - R, 1.0);
            float waveNear = max(600.0, camHeight * 1.5);
            float waveFar = max(1700.0, camHeight * 4.0);
            float distFromCam = length(planar);
            float waveFade = 1.0 - smoothstep(waveNear, waveFar, distFromCam);
            // Local vertex spacing of the polar grid (ring 200 / segment 320, log radial 0.75 m -> sMax):
            // waves the grid cannot resolve at 3-6 vertices per wavelength are faded out of the geometry so
            // they can neither facet nor alias into a regular mesh-shaped pattern.
            float radialSpacing = s * (log(sMax / 0.75) / 200.0);
            float tangentialSpacing = 6.2831853 * s / 320.0;
            float vertexSpacing = max(radialSpacing, tangentialSpacing);
            vec3 disp = OceanWaveDisp(qLocal, qAnchor, wp.wave.w, wp.wave.y * shoal * waveFade, vertexSpacing);
            // Convert the chart-space horizontal chop back to physical tangent metres (x is stretched by 1/cosLat).
            vec2 qd = planar + vec2(disp.x * cosLat, disp.y);
            float sd = max(length(qd), 1.0e-3);
            vec3 tangentD = normalize(((qd.x / sd) * east) + ((qd.y / sd) * north));
            float sr = sd / R;
            vec3 pdir = (cos(sr) * up) + (sin(sr) * tangentD);

            // Camera-relative sea point: anchor is the sea-level point radially below the eye (small float3
            // computed in double on the CPU), plus the great-circle offset on the sphere + radial displacement.
            vec3 world = wp.anchor.xyz
                + (((cos(sr) - 1.0) * R) * up)
                + ((sin(sr) * R) * tangentD)
                + (pdir * disp.z);

            vWorld = world;
            vRadial = pdir;
            vCoord = qLocal;
            vShoal = shoal;
            vWaveFade = waveFade;
            gl_Position = frame.viewProj * vec4(world, 1.0);
        }
        """;

    private const string OceanMeshFragmentHead = """
        layout(location = 0) in vec3 vWorld;
        layout(location = 1) in vec3 vRadial;
        layout(location = 2) in vec2 vCoord;
        layout(location = 3) in float vShoal;
        layout(location = 4) in float vWaveFade;
        layout(location = 0) out vec4 outColor;

        layout(set = 0, binding = 2) uniform sampler2D materialTextures[128];
        layout(set = 0, binding = 8) uniform sampler2D sceneColor;
        struct OceanDisturbance
        {
            vec4 centerRadius; // xyz: camera-relative centre on the sea surface, w: radius
            vec4 params;       // x: strength, y: band width, z: fill (0 ring, 1 wake disc), w: unused
        };
        layout(set = 0, binding = 18, std430) readonly buffer OceanDisturbances
        {
            OceanDisturbance disturbances[12];
        };

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif

        layout(push_constant) uniform OceanPush
        {
            vec4 centerRadius;
            vec4 centerRadiusLo; // xyz: residual of the sphere centre, w: opaque body-sphere radius (m, 0 = none)
            vec4 wave;
            vec4 windMask;
            vec4 deepColor;
            vec4 absorption;
            vec4 terrainParams;
            vec4 anchor;
            vec4 groundHi;
            vec4 groundLo;
            vec4 wavePhase0;
            vec4 wavePhase1;
            vec4 waveNoisePhase;
        } wp;
        """;

    private const string OceanMeshFragmentBody = """
        float OceanSceneDepth()
        {
        #if MSAA_DEPTH
            ivec2 pixel = ivec2(gl_FragCoord.xy);
            return max(
                max(texelFetch(sceneDepth, pixel, 0).r, texelFetch(sceneDepth, pixel, 1).r),
                max(texelFetch(sceneDepth, pixel, 2).r, texelFetch(sceneDepth, pixel, 3).r)
            );
        #else
            return texelFetch(sceneDepth, ivec2(gl_FragCoord.xy), 0).r;
        #endif
        }

        float OceanSceneDepthAt(vec2 uv)
        {
        #if MSAA_DEPTH
            ivec2 resolution = ivec2(textureSize(sceneDepth));
            ivec2 pixel = clamp(ivec2(uv * vec2(resolution)), ivec2(0), resolution - 1);
            return max(
                max(texelFetch(sceneDepth, pixel, 0).r, texelFetch(sceneDepth, pixel, 1).r),
                max(texelFetch(sceneDepth, pixel, 2).r, texelFetch(sceneDepth, pixel, 3).r)
            );
        #else
            ivec2 resolution = ivec2(textureSize(sceneDepth, 0));
            ivec2 pixel = clamp(ivec2(uv * vec2(resolution)), ivec2(0), resolution - 1);
            return texelFetch(sceneDepth, pixel, 0).r;
        #endif
        }

        float OceanSceneDistance(vec2 ndc, float rawDepth)
        {
            if (rawDepth <= 0.0)
                return 1.0e30;
            vec4 world = frame.invViewProj * vec4(ndc, rawDepth, 1.0);
            vec3 worldPosition = world.xyz / world.w;
            return length(worldPosition - frame.cameraPosition.xyz);
        }

        float OceanEclipse(vec3 point, vec3 toSun)
        {
            float radius = frame.eclipseSphere.w;
            if (radius <= 0.0)
                return 1.0;
            vec3 oc = frame.eclipseSphere.xyz - point;
            float tca = dot(oc, toSun);
            if (tca <= 0.0)
                return 1.0;
            float offset = sqrt(max(dot(oc, oc) - (tca * tca), 0.0));
            float penumbra = clamp(frame.postParams.w * tca, 1.0, radius * 0.5);
            return smoothstep(radius - penumbra, radius + penumbra, offset);
        }

        vec2 OceanEquirectUv(vec3 direction)
        {
            return vec2(
                atan(direction.z, direction.x) * 0.15915494 + 0.5,
                0.5 - (asin(clamp(direction.y, -1.0, 1.0)) * 0.31830989)
            );
        }

        // Manual bilinear height-map sample on the given mip level: exact texelFetch values with float weights
        // (hardware bilinear on an 8-bit texture only resolves sub-texel weights to ~8 bits, which staircases the
        // coastline). Level-of-detail picks a prefiltered mip at distance so far coastlines don't alias/flicker.
        float OceanHeightRaw(vec3 direction, float pixelWorld, float radius, out int heightIndex)
        {
            heightIndex = int(wp.terrainParams.z + 0.5);
            ivec2 baseSize = textureSize(materialTextures[heightIndex], 0);
            float texelWorld = 6.2831853 * radius / max(float(baseSize.x), 1.0);
            int lod = int(clamp(floor(log2(max(pixelWorld / texelWorld, 1.0e-4))), 0.0, 7.0));
            ivec2 hSize = max(textureSize(materialTextures[heightIndex], lod), ivec2(1));
            vec2 hUv = OceanEquirectUv(direction);
            vec2 hTexel = (hUv * vec2(hSize)) - 0.5;
            ivec2 hBase = ivec2(floor(hTexel));
            vec2 hFrac = fract(hTexel);
            int hx0 = ((hBase.x % hSize.x) + hSize.x) % hSize.x;
            int hx1 = (hx0 + 1) % hSize.x;
            int hy0 = clamp(hBase.y, 0, hSize.y - 1);
            int hy1 = clamp(hBase.y + 1, 0, hSize.y - 1);
            float h00 = texelFetch(materialTextures[heightIndex], ivec2(hx0, hy0), lod).r;
            float h10 = texelFetch(materialTextures[heightIndex], ivec2(hx1, hy0), lod).r;
            float h01 = texelFetch(materialTextures[heightIndex], ivec2(hx0, hy1), lod).r;
            float h11 = texelFetch(materialTextures[heightIndex], ivec2(hx1, hy1), lod).r;
            return mix(mix(h00, h10, hFrac.x), mix(h01, h11, hFrac.x), hFrac.y);
        }

        void main()
        {
            vec3 cam = frame.cameraPosition.xyz;
            vec3 center = wp.centerRadius.xyz + wp.centerRadiusLo.xyz;
            vec3 up = normalize(cam - center);
            float radius = wp.centerRadius.w;
            float distEye = max(length(cam - center), radius + 0.05);
            vec3 hit = vWorld;
            vec3 radial = normalize(vRadial);
            float tHit = max(length(hit - cam), 1.0);
            vec3 viewDir = (hit - cam) / tHit;

            // Only the hemisphere above the planet limb is visible (the polar grid extends past the horizon).
            if (dot(radial, up) < (radius / distEye))
                discard;

            float tanHalfFov = frame.cameraForward.w;
            float pixelAngle = 2.0 * tanHalfFov * frame.postParams.z / (1.0 + (tanHalfFov * tanHalfFov));
            float pixelWorld = max(tHit, 1.0) * pixelAngle;
            float cosView = max(dot(-viewDir, radial), 0.05);
            float rawDepth = OceanSceneDepth();

            // Static height-map coastline trim and sea-floor depth.
            float waterDepth;
            float shoreCoverage = 1.0;
            float depthPerPixel = 1.0e-4;
            if (wp.terrainParams.w > 0.5 && wp.terrainParams.z >= 0.0)
            {
                int heightIndex;
                float raw = OceanHeightRaw(radial, pixelWorld, radius, heightIndex);
                float rawSlope = max(fwidth(raw), 1.0e-7);
                float edgeCoverage = clamp(((wp.terrainParams.x - raw) / rawSlope) + 0.5, 0.0, 1.0);
                waterDepth = min(max((wp.terrainParams.x - raw) * wp.terrainParams.y, 0.0), 1.0e4);
                depthPerPixel = max(fwidth(waterDepth), 1.0e-4);
                // Soft waterline: besides the 1-px height-field AA, the water coverage feathers in over the first
                // decimetres of depth (at least ~2 px) so the shore reads as glassy shallows over wet seabed
                // instead of a hard alpha cut between land and sea.
                float feather = max(0.22, depthPerPixel * 2.0);
                shoreCoverage = edgeCoverage * smoothstep(0.0, feather, waterDepth);
                if (shoreCoverage <= 0.001)
                    discard;
            }
            else
            {
                waterDepth = 60.0;
            }

            // Foreground opaque occlusion (vessel, ...): only objects clearly metres nearer than the sea discard,
            // so the waterline itself stays governed by the static height field. Reconstruct the scene distance
            // straight from the reversed-Z depth (0 = sky): seen from orbit a planet surface stores ~1e-7 in the
            // depth buffer, so an epsilon such as `rawDepth > 1e-6` treated every surface as sky and let the sea
            // paint over the ship whenever it flew above the ocean.
            vec2 fragmentNdc = ((gl_FragCoord.xy * frame.postParams.yz) * 2.0) - 1.0;
            float sceneDist = OceanSceneDistance(fragmentNdc, rawDepth);
            // Generous margin: the shallow shelf sits only centimetres-metres below the sea surface along the
            // view ray, and a tight 1.5-2 m margin made the depth test fail in dotted patches there — discarded
            // water pixels showed the seabed through as diagonal dotted rows across the whole shallows. The
            // margin still catches foreground vessels / headlands (tens of metres nearer), which is all this
            // test is for; the coastline itself is trimmed by the static height map above.
            float occludeMargin = max(4.0, tHit * 0.01);
            if (sceneDist < tHit - occludeMargin)
                discard;

            // Local tangent frame around the radial: east = increasing longitude, north = increasing latitude
            // (same convention as the vertex shader and the CPU wave chart).
            vec3 reference = abs(radial.y) > 0.99 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0);
            vec3 east = normalize(cross(radial, reference));
            vec3 north = cross(east, radial);

            // Wave normal from the same Gerstner+noise displacement used for the vertices (finite differences
            // over the analytic height field; the geometry gives the 3D shape, this only lights it). Both the
            // local coordinate and the anchor are unambiguous in the body-fixed frame; the pixel footprint
            // (stretched by 1/cosView at grazing angles) fades wavelets finer than a few pixels so distant
            // normals and glints do not alias into moiré.
            float steep = wp.wave.y * vShoal * vWaveFade;
            vec2 qAnchor = wp.groundHi.xy + wp.groundLo.xy;
            // At grazing angles one screen pixel covers pixelWorld/cosView metres of water; cosView is the sine
            // of the viewing depression (often 1-3 degrees), so clamping it as high as 0.08 badly underestimated
            // the footprint and left 15-40 m waves whose horizon-reflected glints aliased into dotted rows.
            float pixelFootprint = pixelWorld / max(cosView, 0.02);
            float normalSpacing = pixelFootprint;
            float eps = max(0.5, pixelFootprint * 0.5);
            float h0 = OceanWaveDisp(vCoord, qAnchor, wp.wave.w, steep, normalSpacing).z;
            // Finite differences are in chart coordinates: x is stretched by 1/cos(latitude) relative to
            // physical east metres, so step x by eps/cosLat to measure the slope per physical metre.
            float cosLat = max(sqrt(max(1.0 - (radial.y * radial.y), 0.0)), 0.05);
            float hx = OceanWaveDisp(vCoord + vec2(eps / cosLat, 0.0), qAnchor, wp.wave.w, steep, normalSpacing).z;
            float hz = OceanWaveDisp(vCoord + vec2(0.0, eps), qAnchor, wp.wave.w, steep, normalSpacing).z;
            vec2 slope = vec2((hx - h0) / eps, (hz - h0) / eps);
            float slopeLength = length(slope);
            if (slopeLength > 1.0)
            {
                slope *= 1.0 / slopeLength;
                slopeLength = 1.0;
            }
            vec3 normal = normalize(radial - (east * slope.x) - (north * slope.y));

            vec3 sunDir = frame.lightCount.x > 0.5
                ? normalize(-frame.lights[0].directionAndRange.xyz)
                : vec3(0.0, 1.0, 0.0);
            vec3 sunRadiance = frame.lightCount.x > 0.5
                ? frame.lights[0].colorAndIntensity.rgb * frame.lights[0].colorAndIntensity.a
                : vec3(1.0, 0.97, 0.92) * 3.0;

            float shadow = OceanEclipse(hit, sunDir);
            float sunUp = dot(radial, sunDir);
            vec3 sunLit = sunRadiance * (shadow * smoothstep(-0.04, 0.08, sunUp));
            float nDotL = max(sunUp, 0.0);
            vec3 scatterLight = (sunLit * nDotL) + (frame.ambient.rgb * 2.0);

            // Water refraction is disabled: no screen-space offset or depth-validated refracted lookup. The
            // water column only attenuates the straight-through background (absorption) and adds body scatter.
            float rayDown = max(-dot(viewDir, radial), 0.25);
            float path = min(waterDepth / rayDown, 80.0);
            vec3 transmittance = exp(-wp.absorption.rgb * path);
            vec3 bodyScatter = wp.deepColor.rgb * scatterLight;
            vec3 bodyColor = bodyScatter;

            vec2 screenUv = (gl_FragCoord.xy * frame.postParams.yz);
            vec3 seabed = textureLod(sceneColor, screenUv, 0.0).rgb;
            bodyColor = (seabed * transmittance) + (bodyScatter * (1.0 - transmittance));

            float nDotV = clamp(dot(normal, -viewDir), 0.0, 1.0);
            // Physical Schlick Fresnel (F0 = 0.02). No depth-based scaling: shallow water already shows the
            // seabed through transmittance, and scaling Fresnel down over the shelf turned the coastal band
            // into flat pale sand seen through glass.
            float fresnel = 0.02 + (0.98 * pow(1.0 - nDotV, 5.0));
            vec3 reflectDir = reflect(viewDir, normal);
            // Only lift reflected rays that dip just below the horizon, and by <1 degree — enough to keep the
            // near-tangent atmosphere integral stable without flattening all grazing reflections onto the same
            // bright horizon band (the old 0.08 lift = 4.6 degrees gave the sea a sticky, uniform mirror look).
            float upComponent = dot(reflectDir, radial);
            if (upComponent < 0.014)
                reflectDir = normalize(reflectDir + (radial * (0.014 - upComponent)));
            vec3 reflectionTransmittance;
            vec3 skyReflection = SkyAtmosphereScattering(
                reflectDir,
                sunDir,
                sunRadiance,
                radial,
                frame.atmosphereParams.x,
                0.0,
                frame.atmosphereParams.z,
                -1.0,
                reflectionTransmittance
            );
            skyReflection += frame.ambient.rgb * 0.5;

            // Sun glint: Cook-Torrance GGX with its own Schlick Fresnel and a bounded highlight. The old term
            // divided by max(nDotV, 0.05) with a 300x D cap, so at grazing angles it scaled the sun by up to
            // ~1500x and blew the whole near-horizon sea out to white.
            float roughness = mix(0.08, 0.24, clamp(slopeLength * 1.6, 0.0, 1.0));
            roughness = mix(roughness, 0.38, smoothstep(1.0, 6.0, pixelFootprint));
            float alpha = roughness * roughness;
            float alpha2 = alpha * alpha;
            vec3 halfVector = normalize(sunDir - viewDir);
            float nDotH = max(dot(normal, halfVector), 0.0);
            float vDotH = max(dot(-viewDir, halfVector), 0.0);
            float nDotLSpec = max(dot(normal, sunDir), 0.0);
            float ggxDenominator = ((nDotH * nDotH) * (alpha2 - 1.0)) + 1.0;
            float distribution = alpha2 / (3.14159265 * ggxDenominator * ggxDenominator);
            float smithK = alpha * 0.5;
            float geometry = (nDotLSpec / ((nDotLSpec * (1.0 - smithK)) + smithK))
                * (max(nDotV, 1.0e-4) / ((max(nDotV, 1.0e-4) * (1.0 - smithK)) + smithK));
            float specularFresnel = 0.02 + (0.98 * pow(1.0 - vDotH, 5.0));
            float specularDenominator = max(4.0 * nDotLSpec * nDotV, 1.0e-3);
            vec3 specular = sunLit * ((distribution * geometry * specularFresnel) / specularDenominator);
            float specularCap = max(max(sunLit.r, max(sunLit.g, sunLit.b)) * 2.5, 0.001);
            specular = min(specular, vec3(specularCap));

            vec3 color = (bodyColor * (1.0 - fresnel)) + (skyReflection * fresnel) + specular;

            // Shoreline foam: one narrow ~0.5 m strip along the waterline that fades smoothly to transparent
            // over its width (static height-field depth gradient -> no camera-dependent flicker). No noise
            // pattern, lapping stripes or crest whitecaps: those all compressed into dotted moiré rows at
            // grazing angles. At distance the strip widens to ~1.5 px and dims proportionally so it stays
            // anti-aliased instead of sparkling.
            if (wp.deepColor.w > 0.001)
            {
                float shorePixel = pixelWorld / max(cosView, 0.04);
                float shoreDistance = depthPerPixel > 1.0e-6 ? waterDepth * shorePixel / depthPerPixel : 1.0e4;
                float stripWidth = max(0.5, shorePixel * 1.5);
                float foam = 1.0 - smoothstep(0.0, stripWidth, shoreDistance);
                foam *= 0.5 / stripWidth;
                foam = clamp(foam * wp.deepColor.w * 1.8, 0.0, 1.0);
                color = mix(color, vec3(0.90, 0.93, 0.96) * (sunLit + frame.ambient.rgb), foam);
            }

            // Splash rings and hull wake (soft white foam). Smooth radial profiles with a width floor in pixels:
            // no high-frequency noise, so it cannot alias into moire/stripes at grazing angles.
            for (int di = 0; di < 12; di++)
            {
                vec4 dr = disturbances[di].centerRadius;
                vec4 dp = disturbances[di].params;
                if (dp.x <= 0.001)
                    continue;
                vec3 rel = vWorld - dr.xyz;
                vec3 tangent = rel - (radial * dot(rel, radial));
                float dist = length(tangent);
                float angle = atan(dot(tangent, north), dot(tangent, east));
                float seed = dp.w;
                // Irregular blob outline: a few angular harmonics make each foam patch a different ragged shape
                // instead of a perfect disc. Purely low frequency in angle, so it cannot alias into stripes.
                float lobes = 0.72
                    + (0.16 * sin((3.0 * angle) + (seed * 6.283)))
                    + (0.10 * sin((5.0 * angle) - (seed * 4.0) + 1.3))
                    + (0.07 * sin((8.0 * angle) + (seed * 9.0) + 2.6));
                float patchRadius = dr.w * max(lobes, 0.35);
                float width = max(dp.y, pixelWorld * 1.5);
                float strength = dp.x * (dp.y / width);
                float mask = 1.0 - smoothstep(patchRadius - width, patchRadius + width, dist);
                float foamMask = clamp(mask * strength, 0.0, 1.0);
                color = mix(color, vec3(0.90, 0.93, 0.96) * (sunLit + (frame.ambient.rgb * 0.6)), foamMask);
            }

            vec3 atmosphereTransmittance;
            vec3 atmosphereInscatter = SkyAtmosphereScattering(
                viewDir,
                sunDir,
                sunRadiance,
                SkyUpVector(frame.skyParams.yzw),
                frame.atmosphereParams.x,
                frame.atmosphereParams.y,
                frame.atmosphereParams.z,
                tHit,
                atmosphereTransmittance
            );
            vec3 finalColor = (color * atmosphereTransmittance) + atmosphereInscatter;
            outColor = vec4(finalColor * shoreCoverage, shoreCoverage);
        }
        """;

    /// <summary>Vertex shader of the mesh ocean pass (Gerstner + noise displaced polar grid).</summary>
    public static string OceanMeshVertex()
    {
        string body = OceanMeshVertexBody.Replace("void main()", OceanWaveShared + "\n        void main()");
        return string.Join(
            Environment.NewLine + Environment.NewLine,
            SkyPrelude,
            OceanPushDecl,
            FrameBlock,
            body
        );
    }

    /// <summary>Fragment shader of the mesh ocean pass.</summary>
    public static string OceanMeshFragment(bool multisampledDepth, bool lowQuality)
    {
        string defines = multisampledDepth ? "\n#define MSAA_DEPTH 1\n" : "\n#define MSAA_DEPTH 0\n";
        defines += lowQuality ? "#define SKY_VIEW_STEPS 8" : "#define SKY_VIEW_STEPS 24";
        string prelude = SkyPrelude.Replace("#version 450", "#version 450" + defines);
        return string.Join(
            Environment.NewLine + Environment.NewLine,
            prelude,
            OceanMeshFragmentHead,
            FrameBlock,
            OceanWaveShared,
            OceanMeshFragmentBody
        );
    }

    private const string OceanPushDecl = """
        layout(push_constant) uniform OceanPush
        {
            vec4 centerRadius;
            vec4 centerRadiusLo; // xyz: residual of the sphere centre, w: opaque body-sphere radius (m, 0 = none)
            vec4 wave;
            vec4 windMask;
            vec4 deepColor;
            vec4 absorption;
            vec4 terrainParams;
            vec4 anchor;
            vec4 groundHi;
            vec4 groundLo;
            vec4 wavePhase0;
            vec4 wavePhase1;
            vec4 waveNoisePhase;
        } wp;
        """;
}
