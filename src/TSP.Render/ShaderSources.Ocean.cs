namespace TSP.Render;

/// <summary>
///     The ocean pass: a full-screen analytic water surface drawn right after the atmosphere pass and before
///     the additive particle / plume passes.
///     <para>
///         Each sea surface in <c>Scene.WaterSurfaces</c> is a sphere at sea level. Every pixel intersects its view
///         ray with the sphere analytically (no ocean mesh, no LOD), trims the water where the opaque scene is
///         nearer — by the depth buffer in the near view, or by the terrain ocean mask (the surface map's B
///         channel) in the far / map view where the inflated body sphere covers the sea — and then shades:
///         multi-octave analytic wave normals (faded by pixel footprint), Fresnel sky reflection through the
///         shared <c>SkyAtmosphereScattering</c>, GGX sun glint, screen-space refraction of the resolved opaque
///         colour, Beer-Lambert absorption plus body scatter, and finally the same aerial-perspective term the
///         atmosphere pass would have applied to a surface at that distance.
///     </para>
///     <para>
///         The pass writes the working HDR target (load, premultiplied-alpha blend) so the analytic sphere
///         silhouette and the waterline get a one-pixel soft edge; pixels without water leave the atmosphere
///         pass's result untouched.
///     </para>
/// </summary>
internal static partial class ShaderSources
{
    private const string OceanFragmentHead = """
        layout(location = 0) in vec2 vNdc;
        layout(location = 0) out vec4 outColor;

        layout(set = 0, binding = 2) uniform sampler2D materialTextures[128];
        layout(set = 0, binding = 8) uniform sampler2D sceneColor;

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif

        // Push block of the ocean pass; matches VulkanRenderer.OceanConstants byte for byte.
        layout(push_constant) uniform OceanPush
        {
            vec4 centerRadius;  // xyz: sea-level sphere centre (float32 high part), w: radius (m)
            vec4 centerRadiusLo; // xyz: residual of the sphere centre (double-single low part), w: opaque body-sphere radius (m, 0 = none)
            vec4 wave;          // x: dominant wavelength (m), y: steepness, z: speed scale, w: time (s)
            vec4 windMask;      // xy: wind direction (east, north), z: 1 = mask trim, w: mask texture index
            vec4 deepColor;     // rgb: water body scatter colour, w: foam strength
            vec4 absorption;    // rgb: per-metre absorption, w: refraction strength
            vec4 terrainParams; // x: sea level raw (0..1), y: metres per raw below sea level, z: height texture index, w: 1 when valid
            vec4 anchor;        // xyz: sea-level point below the eye (near mesh origin), w: body rotation (rad, render -> body frame)
            vec4 groundHi;
            vec4 groundLo;
        } wp;
        """;

    private const string OceanFragmentBody = """
        // Double-single (hi, lo) arithmetic for the ray/sphere solve. The sea sphere centre sits planet radii
        // (~2.9e6 m) from the eye in render space, where one float32 ULP is 0.25 m: a plain float
        // dot(oc, oc) - R^2 cancels two 8.5e12 numbers and loses the eye's height over the sea (a beach is
        // centimetres to metres above it), so the depth-buffer waterline test turns into moire rings on flat
        // coastal ground that shimmer as the camera moves. hi+lo keeps ~48 bits: tHit is good to millimetres.
        vec2 dsTwoSum(float a, float b)
        {
            float s = a + b;
            float bb = s - a;
            float err = (a - (s - bb)) + (b - bb);
            return vec2(s, err);
        }

        vec2 dsTwoProd(float a, float b)
        {
            float p = a * b;
            float e = fma(a, b, -p);
            return vec2(p, e);
        }

        vec2 dsAdd(vec2 a, vec2 b)
        {
            vec2 s = dsTwoSum(a.x, b.x);
            float t = s.y + (a.y + b.y);
            return dsTwoSum(s.x, t);
        }

        vec2 dsMul(vec2 a, vec2 b)
        {
            vec2 p = dsTwoProd(a.x, b.x);
            float e = ((a.x * b.y) + (a.y * b.x)) + p.y;
            return dsTwoSum(p.x, e);
        }

        vec2 dsSqrt(vec2 a)
        {
            float x = sqrt(max(a.x, 0.0));
            vec2 xx = dsTwoProd(x, x);
            vec2 r = dsAdd(a, vec2(-xx.x, -xx.y));
            float c = (r.x + r.y) / max(2.0 * x, 1.0e-30);
            return dsTwoSum(x, c);
        }

        // Reversed-Z scene depth: the nearest covered sample is the largest value; 0 is the far plane.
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

        // Distance from the eye along the pixel ray to the opaque scene at <uv>; 1e30 when the ray is sky.
        float OceanSceneDistance(vec2 ndc, float rawDepth)
        {
            if (rawDepth <= 0.0)
                return 1.0e30;
            vec4 world = frame.invViewProj * vec4(ndc, rawDepth, 1.0);
            vec3 worldPosition = world.xyz / world.w;
            return length(worldPosition - frame.cameraPosition.xyz);
        }

        // Planet umbra, identical to the PBR pass's PlanetEclipse: a spherical occluder in frame.eclipseSphere,
        // penumbra keyed on the sun's angular radius. The ocean shader does not include the PBR prefix, so the
        // function is defined here against the same frame constants.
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

        // Multi-octave analytic wave slope (dH/dEast, dH/dNorth) in the local tangent plane at the hit point.
        // Each octave's slope contribution is steepness * w_i (w_i sums to 1), fanned around the wind by a
        // golden-angle sequence and stepped in wavenumber by a non-harmonic ratio, so the sum breaks up into
        // irregular chops instead of a visible lattice of regular ripples; a slow cosine warp bends the crests.
        // Octaves fade out once their wavelength falls below a couple of pixel footprints (no sparkle aliasing).
        vec2 OceanWaveSlope(vec2 p, float time, vec2 wind, float wavelength, float steepness, float footprint)
        {
            vec2 slope = vec2(0.0);
            float k = 6.2831853 / max(wavelength, 1.0);
            float speed = max(wp.wave.z, 0.05);
            float weight = 0.38;
            for (int i = 0; i < OCEAN_WAVE_OCTAVES; i++)
            {
                float fi = float(i);
                float fan = sin((fi + 1.0) * 2.399963) * 1.05;
                float c = cos(fan);
                float s = sin(fan);
                vec2 dir = normalize(vec2((wind.x * c) - (wind.y * s), (wind.x * s) + (wind.y * c)));
                float omega = sqrt(9.81 * k) * speed;
                vec2 side = vec2(-dir.y, dir.x);
                float warp = (0.55 * sin((dot(p, dir) * k * 0.21) + (fi * 1.7) + (time * 0.31)))
                    + (0.35 * sin((dot(p, side) * k * 0.37) - (time * 0.23) + (fi * 2.3)));
                float phase = (dot(dir, p) * k) + (time * omega) + warp;
                float cyclesPerPixel = footprint * k * 0.15915494;
                float fade = 1.0 - smoothstep(0.25, 0.65, cyclesPerPixel);
                slope += dir * (steepness * weight * cos(phase) * fade);
                k *= 1.56;
                weight *= 0.62;
            }
            return slope;
        }

        void main()
        {
            float tanHalfFov = frame.cameraForward.w;
            float aspect = frame.cameraRight.w;
            vec3 viewDir = normalize(
                frame.cameraForward.xyz
                + (frame.cameraRight.xyz * (vNdc.x * tanHalfFov * aspect))
                + (frame.cameraUp.xyz * (-vNdc.y * tanHalfFov))
            );

            vec3 cam = frame.cameraPosition.xyz;
            vec3 center = wp.centerRadius.xyz;
            vec3 centerLo = wp.centerRadiusLo.xyz;
            float radius = wp.centerRadius.w;
            float occluderRadius = wp.centerRadiusLo.w;

            // oc = cam - center in double-single; b = dot(oc, viewDir); c = |oc|^2 - R^2; disc = b^2 - c.
            vec2 ocX = dsAdd(dsTwoSum(cam.x, -center.x), vec2(-centerLo.x, 0.0));
            vec2 ocY = dsAdd(dsTwoSum(cam.y, -center.y), vec2(-centerLo.y, 0.0));
            vec2 ocZ = dsAdd(dsTwoSum(cam.z, -center.z), vec2(-centerLo.z, 0.0));
            vec2 b = dsAdd(
                dsAdd(dsMul(ocX, vec2(viewDir.x, 0.0)), dsMul(ocY, vec2(viewDir.y, 0.0))),
                dsMul(ocZ, vec2(viewDir.z, 0.0))
            );
            vec2 ocLen2 = dsAdd(dsAdd(dsMul(ocX, ocX), dsMul(ocY, ocY)), dsMul(ocZ, ocZ));
            vec2 radius2 = dsMul(vec2(radius, 0.0), vec2(radius, 0.0));
            vec2 c = dsAdd(ocLen2, vec2(-radius2.x, -radius2.y));
            vec2 disc = dsAdd(dsMul(b, b), vec2(-c.x, -c.y));
            if ((disc.x + disc.y) <= 0.0)
                discard;
            vec2 sqrtDisc = dsSqrt(disc);
            vec2 tHitDs = dsAdd(vec2(-b.x, -b.y), vec2(-sqrtDisc.x, -sqrtDisc.y));
            float tHit = tHitDs.x + tHitDs.y;
            if (tHit <= 0.0)
                discard; // eye inside the sea sphere: underwater shading is not part of this pass

            float pixelAngle = 2.0 * tanHalfFov * frame.postParams.z / (1.0 + (tanHalfFov * tanHalfFov));
            float pixelWorld = max(tHit, 1.0) * pixelAngle;

            // One-pixel analytic anti-aliasing on the sphere silhouette: closest^2 = R^2 - disc, miss = R - closest.
            vec2 closest2 = dsAdd(radius2, vec2(-disc.x, -disc.y));
            vec2 closest = closest2.x > 0.0 ? dsSqrt(closest2) : vec2(0.0);
            vec2 missDs = dsAdd(vec2(radius, 0.0), vec2(-closest.x, -closest.y));
            float coverage = clamp(((missDs.x + missDs.y) / max(pixelWorld, 1.0e-3)) + 0.5, 0.0, 1.0);

            vec3 hit = cam + (viewDir * tHit);
            vec3 radial = normalize(hit - center);

            // Height map / ocean mask are body-fixed maps: rotate the radial into the body-fixed frame
            // (RotY(-BodyRotation), same convention as the cloud shader). Geometry, lighting and waves stay in
            // the render frame. The map view renders with frameRotation = 0 while the planet spins, so an
            // unrotated radial samples the wrong longitude and the coastline trim opens holes onto the sea floor.
            float bodyRotCos = cos(wp.anchor.w);
            float bodyRotSin = sin(wp.anchor.w);
            vec3 bodyRadial = vec3(
                (bodyRotCos * radial.x) - (bodyRotSin * radial.z),
                radial.y,
                (bodyRotSin * radial.x) + (bodyRotCos * radial.z)
            );

            float rawDepth = OceanSceneDepth();

            bool useMask = wp.windMask.z > 0.5;
            float waterDepth;
            float shoreCoverage = 1.0;

            // Preferred coastline test: sample the terrain raw height map (R = raw 0..1, same equirect uv as
            // TerrainSurface.ToUv) — the exact bilinear height field the terrain mesh is built from. Land is
            // raw >= seaLevel; the shallow depth below the sea surface is the linear seabed profile
            // (seaLevel - raw) * MetresPerRaw. This is a static planet-space field: no depth-buffer compare,
            // so neither the waterline nor the foam/shallow bands can shimmer when the camera moves, and the
            // same trim works in the far / map view (no inflated-sphere depth problem there either).
            bool useHeight = wp.terrainParams.w > 0.5;
            int heightIndex = int(wp.terrainParams.z + 0.5);
            if (useHeight && heightIndex >= 0)
            {
                vec2 hUv = vec2(
                    atan(bodyRadial.z, bodyRadial.x) * 0.15915494 + 0.5,
                    0.5 - (asin(clamp(bodyRadial.y, -1.0, 1.0)) * 0.31830989)
                );
                // Manual bilinear from texelFetch: GPU hardware bilinear on an 8-bit texture only resolves
                // sub-texel weights to ~8 bits, so on this 4.5 km height texel the raw value steps by ~1.5e-5
                // and the sea-level contour becomes a 15–20 m staircase. Exact texelFetch + float weights give
                // a continuous raw field (sub-millimetre contour) that matches the terrain mesh's CPU bilinear.
                ivec2 hSize = textureSize(materialTextures[heightIndex], 0);
                vec2 hTexel = (hUv * vec2(hSize)) - 0.5;
                ivec2 hBase = ivec2(floor(hTexel));
                vec2 hFrac = fract(hTexel);
                int hx0 = ((hBase.x % hSize.x) + hSize.x) % hSize.x;
                int hx1 = (hx0 + 1) % hSize.x;
                int hy0 = clamp(hBase.y, 0, hSize.y - 1);
                int hy1 = clamp(hBase.y + 1, 0, hSize.y - 1);
                float h00 = texelFetch(materialTextures[heightIndex], ivec2(hx0, hy0), 0).r;
                float h10 = texelFetch(materialTextures[heightIndex], ivec2(hx1, hy0), 0).r;
                float h01 = texelFetch(materialTextures[heightIndex], ivec2(hx0, hy1), 0).r;
                float h11 = texelFetch(materialTextures[heightIndex], ivec2(hx1, hy1), 0).r;
                float raw = mix(mix(h00, h10, hFrac.x), mix(h01, h11, hFrac.x), hFrac.y);
                // ~1 px anti-aliased shoreline: the raw height slope across one pixel comes from fwidth of a
                // static field (constant under camera motion), so the edge is a smooth curve that never flickers.
                float rawSlope = max(fwidth(raw), 1.0e-7);
                shoreCoverage = clamp(((wp.terrainParams.x - raw) / rawSlope) + 0.5, 0.0, 1.0);
                waterDepth = min(max((wp.terrainParams.x - raw) * wp.terrainParams.y, 0.0), 1.0e4);
                if (shoreCoverage <= 0.001)
                    discard;
                coverage *= shoreCoverage;
            }
            else if (useMask)
            {
                // Fallback far / map trim: the terrain ocean mask (surface map R channel, 255 = water).
                int maskIndex = int(wp.windMask.w + 0.5);
                if (maskIndex < 0)
                    discard;
                vec2 maskUv = vec2(
                    atan(bodyRadial.z, bodyRadial.x) * 0.15915494 + 0.5,
                    0.5 - (asin(clamp(bodyRadial.y, -1.0, 1.0)) * 0.31830989)
                );
                float maskWidth = max(float(textureSize(materialTextures[maskIndex], 0).x), 1.0);
                float texelWorld = 6.2831853 * radius / maskWidth;
                float maskLod = max(log2(max(pixelWorld / texelWorld, 1.0e-4)), 0.0);
                float shoreMask = textureLod(materialTextures[maskIndex], maskUv, maskLod).r;
                coverage *= smoothstep(0.35, 0.65, shoreMask);
                waterDepth = 1500.0;
            }
            else
            {
                // Fallback near trim for bodies without a height texture: plain depth-buffer occlusion, just
                // what a depth-tested ocean mesh gets from the hardware; with a distance-capped bias.
                // Reconstruct the scene distance from the reversed-Z depth (0 = sky); no fixed depth epsilon:
                // a planet seen from orbit stores ~1e-7 in the depth buffer.
                float sceneDistance = OceanSceneDistance(vNdc, rawDepth);
                waterDepth = sceneDistance - tHit;
                float depthBias = clamp(tHit * 0.0008, 0.8, 1.6);
                if (waterDepth < depthBias)
                    discard;
                waterDepth = min(waterDepth, 1.0e4);
            }

            if (coverage <= 0.001)
                discard;

            // Occlusion by foreground opaque objects (vessel, another body, ...): the pass writes colour only (no
            // depth attachment), so anything the scene pass drew in front of the water must hide the sea by hand.
            // Near view compares against the sea hit itself with a tight margin (metre-scale distances, both
            // the depth reconstruction and the terrain depth are accurate there). Far / map view MUST use a wide
            // RELATIVE margin against the sea hit and never compare against the inflated body sphere's analytic
            // hit: OceanSceneDistance goes through the float32 invViewProj, whose translation is the camera
            // position (~3e7 in map view) — the reconstruction carries kilometre-scale per-pixel bias there, and
            // the drawn body sphere (R * 1.002, 5.8 km above sea level) legitimately hits before the sea sphere.
            // The old `sceneDist < tOcc - 4.4 km` test flipped with that bias and dropped whole open-ocean
            // patches in the far map view (only showing them again once the camera came close). With a 2 %
            // margin the planet never hides its own sea, while a ship tens of metres from the camera still does.
            if (rawDepth > 0.0)
            {
                float sceneDistance = OceanSceneDistance(vNdc, rawDepth);
                float occludeMargin = useMask ? max(2000.0, tHit * 0.02) : max(1.5, tHit * 0.003);
                if (sceneDistance < tHit - occludeMargin)
                    discard;
            }

            // Local tangent frame (east, north) around the planet radial.
            vec3 reference = abs(radial.y) > 0.99 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0);
            vec3 east = normalize(cross(reference, radial));
            vec3 north = cross(radial, east);

            vec2 wind = wp.windMask.xy;
            if (dot(wind, wind) < 1.0e-4)
                wind = vec2(1.0, 0.0);
            wind = normalize(wind);

            float cosView = max(dot(-viewDir, radial), 0.05);
            float footprint = tHit * pixelAngle / cosView;
            // Calm the waves as the water shoals (only meaningful where the sea floor depth is known).
            // 0.5–14 m：近岸浅水明显压平，远处的波浪在掠射角下才不会压成一条条横纹盖掉浅滩。
            float shoal = useMask ? 1.0 : smoothstep(0.5, 14.0, waterDepth);
            vec2 p = vec2(dot(hit, east), dot(hit, north));
            vec2 slope = OceanWaveSlope(p, wp.wave.w, wind, wp.wave.x, wp.wave.y * shoal, footprint);
            float slopeLength = length(slope);
            if (slopeLength > 0.75)
            {
                slope *= 0.75 / slopeLength;
                slopeLength = 0.75;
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

            // Body colour: absorption clears the water column to the body scatter colour (deep water is the
            // scatter colour alone; shallow shelves still transmit the refracted sea floor).
            vec3 bodyScatter = wp.deepColor.rgb * scatterLight;
            vec3 bodyColor = bodyScatter;
            if (!useMask)
            {
                float path = waterDepth;
                vec3 transmittance = exp(-wp.absorption.rgb * path);

                vec2 screenUv = (vNdc * 0.5) + 0.5;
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
                        // Reject a refracted lookup that lands on something nearer than the sea surface
                        // (a ship hull in front, a headland, a wave crest of someone else): sample straight.
                        float sampleRaw = OceanSceneDepthAt(candidate);
                        float sampleDistance = OceanSceneDistance((candidate * 2.0) - 1.0, sampleRaw);
                        if (sampleDistance > tHit + 0.01)
                            refractionUv = candidate;
                    }
                }

                vec3 seabed = textureLod(sceneColor, refractionUv, 0.0).rgb;
                bodyColor = (seabed * transmittance) + (bodyScatter * (1.0 - transmittance));
            }

            // Fresnel reflection of the sky along the reflected ray, integrated with the same atmosphere model
            // as the sky and the atmosphere pass. The reflected direction starts at the water point.
            float nDotV = max(dot(normal, -viewDir), 0.0);
            float fresnel = 0.02 + (0.98 * pow(1.0 - min(nDotV, 1.0), 5.0));
            // 浅水削弱镜面反射：贴地看海岸是很小的掠射角，纯 Fresnel 会把整片浅滩反射成天空色、
            // 看不出水的颜色。水深 < 8 m 时把反射压到 35%–100%，浅滩就能透出青绿与海床；
            // 深水（> 8 m）完全保持物理 Fresnel。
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

            // Sun glint: GGX lobe whose roughness widens with the local wave steepness.
            float specularRoughness = mix(0.06, 0.22, clamp(slopeLength * 2.0, 0.0, 1.0));
            float a2 = specularRoughness * specularRoughness;
            vec3 halfVector = normalize(sunDir - viewDir);
            float nDotH = max(dot(normal, halfVector), 0.0);
            float ggxDenominator = ((nDotH * nDotH) * (a2 - 1.0)) + 1.0;
            float ggx = a2 / (3.14159265 * ggxDenominator * ggxDenominator);
            vec3 specular = sunLit * (min(ggx, 400.0) * fresnel * 0.25 / max(nDotV, 0.02));

            vec3 color = mix(bodyColor, skyReflection, fresnel) + specular;

            // Shoreline foam: a band where the water runs shallow (depth-buffer waterDepth), broken up by the wave slope.
            if (!useMask && wp.deepColor.w > 0.001)
            {
                // 水深 0.3–3 m 由白到无（岸线处是纯白一条，往 3 m 深处渐隐），远处同样有。
                float foam = smoothstep(3.0, 0.3, waterDepth) * (0.70 + (0.30 * clamp(slopeLength * 2.5, 0.0, 1.0)));
                foam = clamp(foam * max(wp.deepColor.w * 2.2, 0.0), 0.0, 1.0);
                color = mix(color, vec3(0.90, 0.93, 0.96) * (sunLit + frame.ambient.rgb), foam);
            }

            // Aerial perspective along the eye -> water point path, identical in form to the atmosphere pass.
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

            // Premultiplied coverage onto the working HDR target (premultiplied alpha blend).
            outColor = vec4(finalColor * coverage, coverage);
        }
        """;

    /// <summary>
    ///     Builds the ocean pass fragment shader: depth-sampler variant for the scene's MSAA setting and a
    ///     reduced wave octave / atmosphere step budget for the low quality tier.
    /// </summary>
    public static string OceanFragment(bool multisampledDepth, bool lowQuality)
    {
        string defines = multisampledDepth ? "\n#define MSAA_DEPTH 1" : "\n#define MSAA_DEPTH 0";
        defines += lowQuality
            ? "\n#define OCEAN_WAVE_OCTAVES 3\n#define SKY_VIEW_STEPS 8"
            : "\n#define OCEAN_WAVE_OCTAVES 6\n#define SKY_VIEW_STEPS 24";
        string prelude = SkyPrelude.Replace("#version 450", "#version 450" + defines);
        return string.Join(
            Environment.NewLine + Environment.NewLine,
            prelude,
            OceanFragmentHead,
            FrameBlock,
            OceanFragmentBody
        );
    }
}
