namespace TSP.Render;

/// <summary>
///     Mesh-based near-viewocean pass: a camera-following polar grid on the sea sphere whose vertices are
///     displaced by a sum of Gerstner waves + noise (real 3D swell shape, not a flat sphere with normal-mapped
///     ripples). The fragment shader reuses the same waves for analytic normals, trims the coast with the
///     static terrain height map, and shades absorption / refraction / sky reflection / glint / fresh foam.
/// </summary>
internal static partial class ShaderSources
{
    private const string OceanWaveShared = """
        // Sum of six Gerstner waves with an irregular spectrum: pseudo-random (hash) fan angles around the wind,
        // varied wavelengths / speeds / amplitudes / phase offsets per wave (no uniform fan or geometric ratio
        // => no lattice/grid-like crossing), a domain warp on the sample position and noise-warped phases, plus
        // a noise chop. Returns (dx, dz, h) in metres in the local tangent plane (x east, y north).
        float OceanHash(float n)
        {
            return fract(sin(n * 127.1 + 311.7) * 43758.5453);
        }

        vec3 OceanWaveDisp(vec2 q, float time, float steepness)
        {
            vec2 wind = wp.windMask.xy;
            if (dot(wind, wind) < 1.0e-4)
                wind = vec2(1.0, 0.0);
            wind = normalize(wind);
            float wavelength = max(wp.wave.x, 4.0);
            float speed = max(wp.wave.z, 0.05);

            // Low-frequency domain warp (breaks up any regular wave train so crests bend and merge irregularly).
            float wt = time * 0.05;
            vec2 warp = vec2(
                sin((q.y * 0.0113) + (q.x * 0.0061) + wt + 0.7) + (0.5 * sin((q.x * 0.021) - (q.y * 0.013) + (time * 0.031))),
                cos((q.x * 0.0097) - (q.y * 0.0073) - wt + 1.9) + (0.5 * cos((q.y * 0.019) + (q.x * 0.012) + (time * 0.023)))
            );
            vec2 qw = q + (warp * 14.0);

            const float fanAngles[6] = float[6](0.10, 0.78, -1.02, 1.72, -1.95, 2.62);
            const float waveScale[6] = float[6](1.00, 0.69, 0.47, 0.34, 0.245, 0.165);
            const float waveWeight[6] = float[6](0.30, 0.24, 0.18, 0.13, 0.09, 0.06);
            const float phaseOffset[6] = float[6](0.0, 2.31, 5.07, 1.19, 3.83, 0.58);
            vec3 sum = vec3(0.0);
            for (int i = 0; i < 6; i++)
            {
                float fi = float(i);
                float h1 = OceanHash(fi * 1.37 + 2.1);
                float h2 = OceanHash(fi * 3.71 + 7.3);
                float fan = fanAngles[i] + ((h1 - 0.5) * 0.42);
                float c = cos(fan);
                float s = sin(fan);
                vec2 dir = normalize(vec2((wind.x * c) - (wind.y * s), (wind.x * s) + (wind.y * c)));
                float k = 6.2831853 / max(wavelength * waveScale[i], 2.5);
                float omega = sqrt(9.81 * k) * speed * (0.80 + (0.40 * h2));
                float n1 = sin((qw.x * (0.013 + (0.008 * h1))) + (qw.y * (0.010 + (0.006 * h2))) + (time * (0.11 + (0.09 * h1))) + (fi * 1.3));
                float n2 = cos((qw.y * (0.019 + (0.007 * h2))) - (qw.x * (0.011 + (0.006 * h1))) - (time * (0.09 + (0.06 * h2))) + (fi * 0.7));
                float phase = (dot(dir, qw) * k) - (time * omega) + (n1 * n2 * 1.9) + phaseOffset[i];
                float amp = steepness * waveWeight[i] * 0.55 / max(k, 0.0005);
                float chop = clamp(steepness * waveWeight[i] * 6.0, 0.0, 0.85);
                sum.xy += dir * (chop * amp * cos(phase));
                sum.z += amp * sin(phase);
            }
            float chopNoise = sin((qw.x * 0.19) + (qw.y * 0.15) + (time * 0.9))
                * cos((qw.y * 0.23) - (qw.x * 0.13) - (time * 0.7));
            sum.z += chopNoise * 0.18 * steepness * 0.55 * 4.0;
            return sum;
        }
        """;

    private const string OceanMeshVertexBody = """
        layout(location = 0) in float aT;     // ring 0..1 (log radial)
        layout(location = 1) in float aAngle; // angle (rad)
        layout(set = 0, binding = 2) uniform sampler2D materialTextures[96];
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

            vec3 reference = abs(up.y) > 0.99 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0);
            vec3 east = normalize(cross(reference, up));
            vec3 north = cross(up, east);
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

            // World-anchored wave coordinates: project the vertex's body-fixed planet-centred position onto
            // the local east/north axes. Using local planar coords (relative to the camera) made the waves
            // move with the camera; the absolute position keeps the wave field fixed in the world.
            vec3 absPos = wp.groundHi.xyz + wp.groundLo.xyz
                + (((cos(s / R) - 1.0) * R) * up)
                + ((sin(s / R) * R) * tangent);
            vec2 qWorld = vec2(dot(absPos, east), dot(absPos, north));
            // Only waves near the player are rendered: fades out between 2.5 km and 7 km from the camera.
            vec2 planarWorld = planar;
            float distFromCam = length(planarWorld);
            float waveFade = 1.0 - smoothstep(2500.0, 7000.0, distFromCam);
            vec3 disp = OceanWaveDisp(qWorld, wp.wave.w, wp.wave.y * shoal * waveFade);
            disp *= waveFade;
            vec2 qd = planar + disp.xy;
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
            vCoord = qWorld;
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

        layout(set = 0, binding = 2) uniform sampler2D materialTextures[96];
        layout(set = 0, binding = 8) uniform sampler2D sceneColor;

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif

        layout(push_constant) uniform OceanPush
        {
            vec4 centerRadius;
            vec4 centerRadiusLo;
            vec4 wave;
            vec4 windMask;
            vec4 deepColor;
            vec4 absorption;
            vec4 terrainParams;
            vec4 anchor;
            vec4 groundHi;
            vec4 groundLo;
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
            float rawDepth = OceanSceneDepth();

            // Static height-map coastline trim and sea-floor depth.
            float waterDepth;
            float shoreCoverage = 1.0;
            if (wp.terrainParams.w > 0.5 && wp.terrainParams.z >= 0.0)
            {
                int heightIndex;
                float raw = OceanHeightRaw(radial, pixelWorld, radius, heightIndex);
                float rawSlope = max(fwidth(raw), 1.0e-7);
                shoreCoverage = clamp(((wp.terrainParams.x - raw) / rawSlope) + 0.5, 0.0, 1.0);
                waterDepth = min(max((wp.terrainParams.x - raw) * wp.terrainParams.y, 0.0), 1.0e4);
                if (shoreCoverage <= 0.001)
                    discard;
            }
            else
            {
                waterDepth = 60.0;
            }

            // Foreground opaque occlusion (vessel, ...): only objects clearly metres nearer than the sea discard,
            // so the waterline itself stays governed by the static height field.
            vec4 waterClip = frame.viewProj * vec4(hit, 1.0);
            float waterRaw = waterClip.z / waterClip.w;
            float sceneDist = rawDepth > 1.0e-6 ? tHit * (waterRaw / rawDepth) : 1.0e30;
            float occludeMargin = max(1.5, tHit * 0.003);
            if (sceneDist < tHit - occludeMargin)
                discard;

            // Local tangent frame around the radial.
            vec3 reference = abs(radial.y) > 0.99 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0);
            vec3 east = normalize(cross(reference, radial));
            vec3 north = cross(radial, east);

            // Wave normal from the same Gerstner+noise displacement used for the vertices (finite differences
            // over the analytic height field; the geometry gives the 3D shape, this only lights it).
            float steep = wp.wave.y * vShoal * vWaveFade;
            float eps = max(0.5, pixelWorld * 0.75);
            float h0 = OceanWaveDisp(vCoord, wp.wave.w, steep).z;
            float hx = OceanWaveDisp(vCoord + vec2(eps, 0.0), wp.wave.w, steep).z;
            float hz = OceanWaveDisp(vCoord + vec2(0.0, eps), wp.wave.w, steep).z;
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

            vec3 bodyScatter = wp.deepColor.rgb * scatterLight;
            vec3 bodyColor = bodyScatter;
            float path = waterDepth;
            vec3 transmittance = exp(-wp.absorption.rgb * path);

            vec2 screenUv = (gl_FragCoord.xy * frame.postParams.yz);
            vec2 refractionUv = screenUv;
            if (wp.absorption.w > 0.001)
            {
                vec3 refracted = refract(viewDir, normal, 0.7502);
                if (dot(refracted, refracted) < 0.5)
                    refracted = viewDir;
                vec3 target = hit + (refracted * max(path, 0.0));
                vec4 clip = frame.viewProj * vec4(target, 1.0);
                if (clip.w > 1.0e-4)
                {
                    vec2 candidate = clamp(((clip.xy / clip.w) * 0.5) + 0.5, vec2(0.002), vec2(0.998));
                    float sampleRaw = OceanSceneDepthAt(candidate);
                    float sampleDistance = OceanSceneDistance((candidate * 2.0) - 1.0, sampleRaw);
                    if (sampleDistance > tHit + 0.01)
                        refractionUv = candidate;
                }
            }
            vec3 seabed = textureLod(sceneColor, refractionUv, 0.0).rgb;
            bodyColor = (seabed * transmittance) + (bodyScatter * (1.0 - transmittance));

            float nDotV = max(dot(normal, -viewDir), 0.0);
            float fresnel = 0.02 + (0.98 * pow(1.0 - min(nDotV, 1.0), 5.0));
            fresnel *= mix(0.35, 1.0, clamp(waterDepth / 8.0, 0.0, 1.0));
            vec3 reflectDir = reflect(viewDir, normal);
            float upComponent = dot(reflectDir, radial);
            if (upComponent < 0.01)
                reflectDir = normalize(reflectDir + (radial * (0.012 - upComponent)));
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
            skyReflection += frame.ambient.rgb * 2.0;

            float specularRoughness = mix(0.06, 0.22, clamp(slopeLength * 2.0, 0.0, 1.0));
            float a2 = specularRoughness * specularRoughness;
            vec3 halfVector = normalize(sunDir - viewDir);
            float nDotH = max(dot(normal, halfVector), 0.0);
            float ggxDenominator = ((nDotH * nDotH) * (a2 - 1.0)) + 1.0;
            float ggx = a2 / (3.14159265 * ggxDenominator * ggxDenominator);
            vec3 specular = sunLit * (min(ggx, 400.0) * fresnel * 0.25 / max(nDotV, 0.02));

            vec3 color = mix(bodyColor, skyReflection, fresnel) + specular;

            // Shoreline foam: static 0.5 m horizontal strip along the waterline (from the static height-field
            // depth and its screen-space gradient), so it never flickers.
            if (wp.deepColor.w > 0.001)
            {
                float depthPerPixel = fwidth(waterDepth);
                float shoreDistance = depthPerPixel > 1.0e-6 ? waterDepth / (depthPerPixel / max(pixelWorld, 1.0e-4)) : 1.0e4;
                float foam = 1.0 - smoothstep(0.05, 0.5, shoreDistance);
                foam = clamp(foam * wp.deepColor.w * 2.2, 0.0, 1.0);
                color = mix(color, vec3(0.90, 0.93, 0.96) * (sunLit + frame.ambient.rgb), foam);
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
            vec4 centerRadiusLo;
            vec4 wave;
            vec4 windMask;
            vec4 deepColor;
            vec4 absorption;
            vec4 terrainParams;
            vec4 anchor;
            vec4 groundHi;
            vec4 groundLo;
        } wp;
        """;
}
