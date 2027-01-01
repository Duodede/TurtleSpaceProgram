namespace TSP.Render;

/// <summary>
///     The aurora pass: a full-screen fragment pass drawn at reduced resolution into a single-sample RGBA16F
///     target and then added onto the working HDR target by <see cref="AuroraCompositeFragment" />. Every
///     <c>Scene.AuroraVolumes</c> entry is a sphere-centred emitting shell (reference radius + camera altitude +
///     bottom/top altitude above it). Each pixel intersects the shell, then marches the optically thin emission
///     field: a tilted geomagnetic oval (three latitude arcs with meander + folds), vertical rays thresholded from
///     periodic value noise with footprint anti-aliasing, a ragged curtain top, an altitude colour ramp
///     (green → blue-violet → pink/red), storm-driven widening/higher top/extra arcs, and a day-side wash-out.
///     Composite runs before the ocean/cloud passes for a camera under the cloud deck (clouds attenuate the
///     aurora through their premultiplied alpha) and after the cloud pass for an orbital camera.
///     See docs/aurora/0001-aurora-system-plan.md §5.
/// </summary>
internal static partial class ShaderSources
{
    private const string AuroraFragmentHead = """
        layout(location = 0) in vec2 vNdc;
        layout(location = 0) out vec4 outColor;

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif

        struct AuroraVolumeGpu
        {
            vec4 centerRadius;       // xyz: camera -> planet centre (unit), w: reference radius R (m)
            vec4 upAltitude;         // xyz: planet centre -> camera (unit), w: camera altitude a0 above R (m)
            vec4 magNorthBottom;     // xyz: body-fixed magnetic north, w: shell bottom altitude (m)
            vec4 magEastTop;         // xyz: body-fixed magnetic east, w: shell top altitude (m)
            vec4 magFwdPhase;        // xyz: body-fixed magnetic forward, w: slow animation phase (noise cell units)
            vec4 ovalSeed;           // x: oval latitude, y: oval half width, z: fold strength, w: seed
            vec4 colorLowActivity;   // rgb: low colour, w: activity (0..1)
            vec4 colorMidBrightness; // rgb: mid colour, w: HDR brightness
            vec4 colorHighDaylight;  // rgb: high colour, w: daylight fade (0..1)
            vec4 arcs;               // x: arc2 fade, y: arc3 fade, z: width variance, w: top spread
            vec4 rays;               // x: ray scale, y: ray threshold, z: ray gain, w: ray taper
            vec4 flow;               // x: fast animation phase, y: height variance, z: bottom softness, w: body rotation
        };

        layout(set = 0, binding = 23, std430) readonly buffer AuroraVolumeStore
        {
            AuroraVolumeGpu volumes[2];
        } auroraStore;

        layout(push_constant) uniform AuroraPush
        {
            vec4 params; // x: volume index, y: 1 / aurora target resolution scale (pixel angle)
        } cp;
        """;

    private const string AuroraFragmentBody = """
        const float AURORA_TWO_PI = 6.2831853;
        // Exponential stretch of the step distribution along the marched shell segment. 1.7 keeps the last step
        // only ~5x the first: sharper stretches (2.2 -> 9x) left the upper curtain sampled by a few huge jittered
        // steps and the per-pixel white-noise jitter showed up as speckle on the purple/pink tips.
        const float AURORA_STEP_SPREAD = 1.7;
        const float AURORA_TOP_SOFTNESS = 0.25;
        // Rays above this fraction get the extra high-frequency octave (high tier only).
        const float AURORA_DETAIL_START = 0.45;
        // Upper-curtain brightness boost (density is multiplied by 1 + boost * e).
        const float AURORA_HIGH_ALT_BOOST = 0.25;
        // Fraction of the ribbon half width that stays at full weight before the soft edge starts.
        const float AURORA_EDGE_CORE = 0.25;

        float saturate(float value)
        {
            return clamp(value, 0.0, 1.0);
        }

        // Reversed-Z scene depth at <ndc>: nearest covered sample is the largest value; 0 is the far plane.
        // The aurora target is rendered at reduced resolution, so the pixel is derived from the NDC through the
        // scene depth's own resolution instead of gl_FragCoord.
        float AuroraSceneDepth(vec2 ndc)
        {
            vec2 uv = clamp((ndc * 0.5) + 0.5, vec2(0.0), vec2(1.0));
        #if MSAA_DEPTH
            ivec2 fullSize = textureSize(sceneDepth);
        #else
            ivec2 fullSize = textureSize(sceneDepth, 0);
        #endif
            ivec2 pixel = clamp(ivec2(uv * vec2(fullSize)), ivec2(0), fullSize - 1);
        #if MSAA_DEPTH
            return max(
                max(texelFetch(sceneDepth, pixel, 0).r, texelFetch(sceneDepth, pixel, 1).r),
                max(texelFetch(sceneDepth, pixel, 2).r, texelFetch(sceneDepth, pixel, 3).r)
            );
        #else
            return texelFetch(sceneDepth, pixel, 0).r;
        #endif
        }

        // Distance from the eye along the pixel ray to the opaque scene at <ndc>; 1e30 when the ray is sky.
        float AuroraSceneDistance(vec2 ndc, float rawDepth)
        {
            if (rawDepth <= 0.0)
                return 1.0e30;
            vec4 world = frame.invViewProj * vec4(ndc, rawDepth, 1.0);
            vec3 worldPosition = world.xyz / world.w;
            return length(worldPosition - frame.cameraPosition.xyz);
        }

        // Render-frame direction -> body-fixed frame, identical to CloudToBody: RotY(-rotation) * v.
        vec3 AuroraToBody(vec3 v, float rotation)
        {
            float c = cos(rotation);
            float s = sin(rotation);
            return vec3((c * v.x) - (s * v.z), v.y, (s * v.x) + (c * v.z));
        }

        // ── Gradient (Perlin) noise, no textures, zero new texture slots ────────────────────────────────────
        // Value noise has flat plateaus on its lattice corners: once thresholded, the curtain pattern came out as
        // rectangular blocks with straight edges, and the circle-embedded longitude field showed the square
        // lattice directly. Gradient noise interpolates linear ramps, so a threshold cuts smooth wiggly contours.
        // AuroraCellHash / AURORA_GRADS / AuroraNoise3 are mirrored in Program.cs (AuroraBandOffsetCpu places the
        // --aurora-view ground camera under the real ribbon); keep the two implementations identical.
        const vec3 AURORA_GRADS[12] = vec3[12](
            vec3(1.0, 1.0, 0.0), vec3(-1.0, 1.0, 0.0), vec3(1.0, -1.0, 0.0), vec3(-1.0, -1.0, 0.0),
            vec3(1.0, 0.0, 1.0), vec3(-1.0, 0.0, 1.0), vec3(1.0, 0.0, -1.0), vec3(-1.0, 0.0, -1.0),
            vec3(0.0, 1.0, 1.0), vec3(0.0, -1.0, 1.0), vec3(0.0, 1.0, -1.0), vec3(0.0, -1.0, -1.0)
        );

        uint AuroraCellHash(ivec3 c)
        {
            uint h = (uint(c.x) * 73856093u) ^ (uint(c.y) * 19349663u) ^ (uint(c.z) * 83492791u);
            h ^= h >> 13;
            h *= 1597334677u;
            h ^= h >> 15;
            return h;
        }

        float AuroraPerlin(vec3 x)
        {
            vec3 i = floor(x);
            vec3 f = fract(x);
            vec3 u = f * f * f * (f * ((f * 6.0) - 15.0) + 10.0);
            ivec3 c = ivec3(i);
            float n000 = dot(AURORA_GRADS[AuroraCellHash(c) % 12u], f);
            float n100 = dot(AURORA_GRADS[AuroraCellHash(c + ivec3(1, 0, 0)) % 12u], f - vec3(1.0, 0.0, 0.0));
            float n010 = dot(AURORA_GRADS[AuroraCellHash(c + ivec3(0, 1, 0)) % 12u], f - vec3(0.0, 1.0, 0.0));
            float n110 = dot(AURORA_GRADS[AuroraCellHash(c + ivec3(1, 1, 0)) % 12u], f - vec3(1.0, 1.0, 0.0));
            float n001 = dot(AURORA_GRADS[AuroraCellHash(c + ivec3(0, 0, 1)) % 12u], f - vec3(0.0, 0.0, 1.0));
            float n101 = dot(AURORA_GRADS[AuroraCellHash(c + ivec3(1, 0, 1)) % 12u], f - vec3(1.0, 0.0, 1.0));
            float n011 = dot(AURORA_GRADS[AuroraCellHash(c + ivec3(0, 1, 1)) % 12u], f - vec3(0.0, 1.0, 1.0));
            float n111 = dot(AURORA_GRADS[AuroraCellHash(c + ivec3(1, 1, 1)) % 12u], f - vec3(1.0, 1.0, 1.0));
            return mix(
                mix(mix(n000, n100, u.x), mix(n010, n110, u.x), u.y),
                mix(mix(n001, n101, u.x), mix(n011, n111, u.x), u.y),
                u.z
            );
        }

        // 0.5-centred noise (typical range ~0.3..0.7); callers subtract 0.5 for a signed offset.
        float AuroraNoise3(vec3 x)
        {
            return (AuroraPerlin(x) * 0.5) + 0.5;
        }

        // 2-D slice of the same field: no seam is needed around the oval because longitude is embedded in the
        // unit circle (cos/sin), and the time phase is continuous (never wrapped).
        float AuroraNoise2(vec2 x)
        {
            return AuroraNoise3(vec3(x, 0.0));
        }

        float AuroraCircle(float lon, float freq, vec2 offset)
        {
            return AuroraNoise2((vec2(cos(lon), sin(lon)) * freq) + offset);
        }

        float AuroraCircleFbm(float lon, float freq, vec2 offset, int octaves)
        {
            float sum = 0.0;
            float amp = 0.5;
            float total = 0.0;
            for (int i = 0; i < octaves; i++)
            {
                sum += amp * AuroraCircle(lon, freq, offset);
                total += amp;
                freq *= 2.03;
                offset += vec2(17.3, 5.1);
                amp *= 0.5;
            }
            return sum / max(total, 1.0e-4);
        }

        // Ray / curtain noise: longitude embedded into the unit circle (frequency = cells around the oval) and the
        // normalised altitude as the third axis, so structures stretch vertically into rays. <warp> rotates the
        // longitude (domain warp) and <shear> adds a height-dependent tilt so the rays lean instead of standing
        // as parallel straight bars.
        float AuroraCurtainNoise(float lon, float e, float warp, float freq, vec2 offset, float zScale, float shear)
        {
            float a = lon + warp + (e * shear);
            vec3 q = (vec3(cos(a), sin(a), 0.0) * freq) + vec3(offset.x, offset.y, e * zScale);
            return AuroraNoise3(q);
        }

        vec3 AuroraColor(AuroraVolumeGpu vol, float e, float colorShift, float tip)
        {
            // Green lower curtain -> blue-violet mid band -> pink/red upper tips. The transition altitudes wander
            // along the ribbon (colorShift) and the pink only takes over where a ray is tall (tip), so the three
            // bands do not read as three parallel rainbow stripes.
            float lo = smoothstep(0.20 + (0.10 * colorShift), 0.42 + (0.14 * colorShift), e);
            float hi = smoothstep(0.50 + (0.14 * colorShift), 0.74 + (0.14 * colorShift), e) * (0.55 + (0.45 * tip));
            vec3 c = mix(vol.colorLowActivity.rgb, vol.colorMidBrightness.rgb, lo);
            return mix(c, vol.colorHighDaylight.rgb, hi);
        }

        void main()
        {
            outColor = vec4(0.0);

            int volumeIndex = int(cp.params.x + 0.5);
            if (volumeIndex < 0 || volumeIndex >= 2)
                return;
            AuroraVolumeGpu vol = auroraStore.volumes[volumeIndex];

            float R = vol.centerRadius.w;
            float a0 = vol.upAltitude.w;
            float bottom = vol.magNorthBottom.w;
            float top = vol.magEastTop.w;
            if (top <= bottom || R <= 1.0)
                return;
            float brightness = vol.colorMidBrightness.w;
            if (brightness <= 0.0)
                return;
            float thickness = top - bottom;
            float bodyRot = vol.flow.w;

            vec3 centerDir = vol.centerRadius.xyz;
            vec3 planetUp = vol.upAltitude.xyz;
            if (dot(planetUp, planetUp) < 0.25)
                planetUp = -centerDir;
            else
                planetUp = normalize(planetUp);

            vec3 sunDir = frame.lightCount.x > 0.5
                ? normalize(-frame.lights[0].directionAndRange.xyz)
                : normalize(planetUp);
            vec3 sunRadiance = frame.lightCount.x > 0.5
                ? frame.lights[0].colorAndIntensity.rgb * frame.lights[0].colorAndIntensity.a
                : vec3(1.0, 0.97, 0.92) * 3.0;
            float densityScale = clamp(frame.atmosphereParams.z, 0.0, 1.0);

            float tanHalfFov = frame.cameraForward.w;
            float aspect = frame.cameraRight.w;
            vec3 viewDir = normalize(
                frame.cameraForward.xyz
                + (frame.cameraRight.xyz * (vNdc.x * tanHalfFov * aspect))
                + (frame.cameraUp.xyz * (-vNdc.y * tanHalfFov))
            );

            // Angular size of one aurora-pass pixel: full-res pixel angle is 2 tan / H; the target is rendered
            // at 1 / cp.params.y scale, so fold that factor in and convert the tangent offset to an angle.
            float pixelAngle = (2.0 * cp.params.y) * tanHalfFov * frame.postParams.z
                / (1.0 + (tanHalfFov * tanHalfFov));

            vec3 q0 = centerDir * (R + a0); // camera -> planet centre
            float u = dot(viewDir, centerDir);
            float d = R + a0;
            float bRay = d * u;

            // Empty-sky cull before touching the depth buffer: from above the shell any ray that misses the
            // outer sphere has nothing to march. (Camera inside the shell never culls here.)
            if (a0 >= top)
            {
                float cOuterCull = (a0 - top) * ((2.0 * R) + a0 + top);
                float discCull = (bRay * bRay) - cOuterCull;
                if (discCull <= 0.0 || (bRay + sqrt(discCull)) <= 0.0)
                    return;
            }

            float rawDepth = AuroraSceneDepth(vNdc);
            float sceneDist = AuroraSceneDistance(vNdc, rawDepth);

            // Shell intersection [bottom, top] with the factored form c(h) = (a0 - h)(2R + a0 + h).
            float cOuter = (a0 - top) * ((2.0 * R) + a0 + top);
            float discOuter = (bRay * bRay) - cOuter;
            if (discOuter <= 0.0)
                return;
            float sqrtOuter = sqrt(discOuter);
            float tExit = bRay + sqrtOuter;
            float tEntry = max(bRay - sqrtOuter, 0.0);
            if (tExit <= 0.0)
                return;

            float cInner = (a0 - bottom) * ((2.0 * R) + a0 + bottom);
            float discInner = (bRay * bRay) - cInner;
            if (discInner > 0.0)
            {
                float sqrtInner = sqrt(discInner);
                float t0i = bRay - sqrtInner;
                float t1i = bRay + sqrtInner;
                if (t1i > 0.0)
                {
                    if (a0 < bottom)
                        tEntry = max(tEntry, t1i);
                    else
                        tExit = min(tExit, max(t0i, 0.0));
                }
            }

            // Foreground occlusion with the same generous relative margin as the cloud pass: sceneDist carries
            // kilometre-scale float32 unprojection noise at planetary distances, so only geometry dramatically
            // in front of the shell (ship, nearby terrain) may cut the whole column.
            if (sceneDist < tEntry - max(2000.0, tEntry * 0.02))
                return;
            float tEnd = tExit;
            if (sceneDist < tExit - max(2000.0, tExit * 0.02))
                tEnd = max(sceneDist, tEntry);
            if (tEnd <= tEntry + 1.0)
                return;

            float ovalLat = vol.ovalSeed.x;
            float ovalHalfWidth = vol.ovalSeed.y;
            float foldStrength = vol.ovalSeed.z;
            float seed = vol.ovalSeed.w;
            float activity = vol.colorLowActivity.w;
            float daylightFade = vol.colorHighDaylight.w;
            float arc2Fade = vol.arcs.x;
            float arc3Fade = vol.arcs.y;
            float widthVar = vol.arcs.z;
            float topSpread = vol.arcs.w;
            float rayScale = vol.rays.x;
            float rayThreshold = vol.rays.y;
            float rayGain = vol.rays.z;
            float rayTaper = vol.rays.w;
            float phase = vol.magFwdPhase.w;
            float fastPhase = vol.flow.x;
            float heightVar = vol.flow.y;
            float bottomSoft = max(vol.flow.z, 0.01);

            vec3 magNorth = vol.magNorthBottom.xyz;
            vec3 magEast = vol.magEastTop.xyz;
            vec3 magFwd = vol.magFwdPhase.xyz;

            // Wide pre-gate: max possible half width plus meander / fold drift (main + two independent arcs).
            float preGate = (ovalHalfWidth * (1.0 + widthVar) * (1.0 + topSpread)) + (1.9 * foldStrength) + 0.20;

            // Restrict the march to the piece(s) of [tEntry, tEnd] where the ray's magnetic latitude can reach
            // the oval band. Near the limb a ray can spend thousands of kilometres inside the shell while crossing
            // the narrow band in only a few hundred kilometres; marching the whole chord with ~48 steps stepped
            // over the band and broke the curtains into blocky segments. Scan the band condition at 17 points
            // (cheap: one dot and one length per point, no noise) and keep the first..last hit with a margin.
            float bandSinLo;
            float bandSinHi;
            {
                float centerRad = ovalLat * 1.5707963;
                float halfRad = preGate * 1.5707963;
                float thetaLo = max(centerRad - halfRad, 0.0);
                float thetaHi = min(centerRad + halfRad, 1.5707963);
                bandSinLo = sin(thetaLo);
                bandSinHi = sin(thetaHi);
            }
            float scanSpan = tEnd - tEntry;
            float scanStep = scanSpan / 16.0;
            float scanT0 = 1.0e30;
            float scanT1 = -1.0e30;
            for (int k = 0; k <= 16; k++)
            {
                float tk = tEntry + (scanSpan * (float(k) / 16.0));
                vec3 qk = (viewDir * tk) - q0;
                vec3 dk = AuroraToBody(qk / max(length(qk), 1.0), bodyRot);
                float sk = abs(dot(dk, magNorth));
                if (sk >= bandSinLo && sk <= bandSinHi)
                {
                    scanT0 = min(scanT0, tk);
                    scanT1 = max(scanT1, tk);
                }
            }
            if (scanT1 < scanT0)
                return;
            float tMarchStart = max(tEntry, scanT0 - scanStep);
            float tMarchEnd = min(tEnd, scanT1 + scanStep);
            if (tMarchEnd <= tMarchStart + 1.0)
                return;

            // Interleaved-gradient jitter inside each step: deterministic midpoint sampling leaves staircase
            // banding (the emission threshold turns step-size error into horizontal stripes over the curtain);
            // the low-discrepancy jitter decorrelates the quadrature error per pixel so the half-res bilinear
            // upscale averages it into fine grain instead of visible stripes or salt-and-pepper.
            float jitter = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));

            float path = tMarchEnd - tMarchStart;
            float spanExp = exp(AURORA_STEP_SPREAD) - 1.0;
            float stepRatio = exp(AURORA_STEP_SPREAD / float(AURORA_MAX_STEPS));
            float stepScale = path / spanExp;
            float eStep = 1.0;
            float t = tMarchStart;
            vec3 L = vec3(0.0);
            float kShell = 1.5 / thickness;
            float actMul = 0.45 + (0.55 * activity);
            float invHalfPi = 0.63661977;

            for (int i = 0; i < AURORA_MAX_STEPS && t < tMarchEnd; i++)
            {
                float dt = min(stepScale * eStep * (stepRatio - 1.0), tMarchEnd - t);
                eStep *= stepRatio;
                float ts = t + (dt * jitter);

                // Stable altitude: |P - C|² = d² - 2 bRay t + t²; altitude = (|P - C|² - R²) / (|P - C| + R).
                float num = (a0 * ((2.0 * R) + a0)) - (2.0 * bRay * ts) + (ts * ts);
                float den = sqrt(max(num + (R * R), 0.0)) + R;
                float altitude = num / max(den, 1.0);
                float h01 = (altitude - bottom) / thickness;
                if (h01 <= 0.0 || h01 >= 1.0)
                {
                    t += dt;
                    continue;
                }

                vec3 pRender = viewDir * ts;
                vec3 dirRender = normalize(pRender - q0);
                vec3 dirBody = AuroraToBody(dirRender, bodyRot);

                // Cheap part of the field: magnetic latitude only.
                float sinLat = clamp(dot(dirBody, magNorth), -1.0, 1.0);
                float latNorm = asin(sinLat) * invHalfPi;
                float latAbs = abs(latNorm);
                float south = latNorm < 0.0 ? 1.0 : 0.0;

                // Distance outside the nearest active arc's possible band (normalised latitude). Outside it the
                // sample is empty; jump ahead by an approximate meridional arc distance.
                float gate = 1.0e9;
                gate = min(gate, abs(latAbs - ovalLat) - preGate);
                if (arc2Fade > 0.001)
                    gate = min(gate, abs(latAbs - (ovalLat - 0.055)) - (preGate * 0.82));
                if (arc3Fade > 0.001)
                    gate = min(gate, abs(latAbs - (ovalLat + 0.050)) - (preGate * 0.72));
                if (gate > 0.0)
                {
                    float skip = gate * 1.5707963 * R * 0.5;
                    t += dt + skip;
                    continue;
                }

                float lon = atan(dot(dirBody, magFwd), dot(dirBody, magEast));
                float sSeed = seed + (south * 41.7);

                // ── Ribbon geometry: slow domain warp + multi-octave meander + multi-octave fold ───────────
                // Every octave is gradient noise (smooth ramps, wiggly threshold contours) instead of lattice-value
                // noise, and the fold goes through three scales (5.2 / 12.7 / 27.0 cells per planet radius) so the
                // curtain bends, kinks and splits instead of forming a uniform ring band.
                float warpSlow = AuroraCircle(
                    lon, 1.9, vec2((sSeed * 2.7) + (phase * 0.18), (sSeed * 11.3) - (phase * 0.14))
                ) - 0.5;
                float lonW = lon + (warpSlow * 0.55);

                float meanderA = AuroraCircleFbm(
                    lon, 2.2, vec2((phase * 0.30) + (sSeed * 13.1), (sSeed * 7.7) - (phase * 0.24)), AURORA_MEANDER_OCT
                ) - 0.5;
                float shiftMain = meanderA * (0.95 * foldStrength);

                float fold1 = AuroraNoise3((dirBody * 5.2) + vec3(
                    (phase * 0.20) + (sSeed * 5.1), sSeed * 3.7, (phase * 0.16) - (sSeed * 2.9)
                )) - 0.5;
                float foldExtra = 0.0;
            #if !AURORA_LOW
                foldExtra += 0.62 * (AuroraNoise3((dirBody * 12.7) + vec3(
                    sSeed * 1.9, (phase * 0.20) + (sSeed * 8.1), sSeed * 6.3
                )) - 0.5);
                foldExtra += 0.34 * (AuroraNoise3((dirBody * 27.0) + vec3(
                    (phase * 0.12) + (sSeed * 4.4), sSeed * 9.2, phase * 0.10
                )) - 0.5);
            #endif
                float foldMain = ((fold1 * 0.95) + foldExtra) * foldStrength;
                float ribbonMain = ovalLat + shiftMain + foldMain;

                // Width / brightness / breakup vary along the oval at several scales.
                float wNoise = AuroraCircle(
                    lonW, 4.6, vec2((sSeed * 3.3) + (phase * 0.20), (sSeed * 19.1) - (phase * 0.20))
                );
                float wBroad = AuroraCircleFbm(
                    lonW, 3.1, vec2((sSeed * 8.8) + (phase * 0.12), (sSeed * 5.5) - (phase * 0.14)), AURORA_MEANDER_OCT
                );
                float widthFluc = mix(0.55, 1.45, smoothstep(0.30, 0.70, wBroad)) * (0.72 + (0.56 * wNoise));
                float clump = AuroraCircleFbm(
                    lonW, 4.1, vec2((sSeed * 14.7) + (phase * 0.16), (sSeed * 6.9) - (phase * 0.15)), AURORA_MEANDER_OCT
                );
                float flare = 0.55 + (1.25 * smoothstep(0.25, 0.75, clump));

                float footprint = max(dt, ts * pixelAngle);
                float fpLat = footprint / (1.5707963 * R);
                float wBase = max(ovalHalfWidth * (1.0 + (widthVar * ((wNoise * 2.0) - 1.0))), 0.006);
                float wScale = (1.0 + (topSpread * h01 * h01)) * (wBase / ovalHalfWidth) * widthFluc;
                // Torn edge: the half width wobbles with a faster circle noise, so the latitudinal boundary is
                // frayed instead of a clean smoothstep parallel to the oval.
                float edgeN = AuroraCircle(
                    lonW, 8.5, vec2((sSeed * 11.5) + (phase * 0.30), (sSeed * 2.4) - (phase * 0.26))
                );
                float edgeTear = mix(0.68, 1.14, edgeN);
                float wMain = max(ovalHalfWidth * wScale * edgeTear, fpLat * 1.5);
                // Breakup: the ribbon dissolves into separate arcs where the clump noise dips (dark gaps).
                float gapMain = smoothstep(0.36, 0.43, clump);

                float bandGate = 0.0;
                bandGate += (1.0 - smoothstep(wMain * AURORA_EDGE_CORE, wMain, abs(latAbs - ribbonMain))) * gapMain;
                if (arc2Fade > 0.001)
                {
                    // Second arc: own centre drift, width, torn edge and gaps — a separate broken arc, not a
                    // scaled parallel copy of the main ribbon.
                    float lonW2 = lonW + 0.09;
                    float off2 = (AuroraCircle(
                        lonW2, 3.8, vec2((sSeed * 17.2) + (phase * 0.19), (sSeed * 6.6) - (phase * 0.24))
                    ) - 0.5) * 0.16;
                    float shift2 = (AuroraCircleFbm(
                        lon, 2.6, vec2((phase * 0.36) + (sSeed * 23.4), (sSeed * 4.2) - (phase * 0.28)), AURORA_MEANDER_OCT
                    ) - 0.5) * (0.85 * foldStrength);
                    float foldA2 = AuroraNoise3((dirBody * 7.3) + vec3(
                        sSeed * 10.7, (phase * 0.31) + (sSeed * 2.2), sSeed * 3.1
                    )) - 0.5;
                    float center2 = ovalLat - 0.050 + shift2 + (foldA2 * foldStrength * 1.25) + off2;
                    float width2N = AuroraCircle(
                        lonW2, 5.6, vec2((sSeed * 19.3) + (phase * 0.27), (sSeed * 8.1) - (phase * 0.22))
                    );
                    float edge2 = mix(0.62, 1.18, AuroraCircle(
                        lonW2, 9.7, vec2((sSeed * 7.7) + (phase * 0.34), (sSeed * 16.2) - (phase * 0.29))
                    ));
                    float w2 = max(wMain * (0.48 + (0.62 * width2N)), fpLat * 1.5);
                    float clump2 = AuroraCircleFbm(
                        lonW2, 5.9, vec2((sSeed * 18.8) + (phase * 0.25), (sSeed * 9.4) - (phase * 0.20)), AURORA_MEANDER_OCT
                    );
                    float gap2 = smoothstep(0.40, 0.48, clump2);
                    float band2 = 1.0 - smoothstep(w2 * edge2 * AURORA_EDGE_CORE, w2 * edge2, abs(latAbs - center2));
                    bandGate += arc2Fade * 0.75 * band2 * gap2;
                }
                if (arc3Fade > 0.001)
                {
                    float lonW3 = lonW - 0.11;
                    float off3 = (AuroraCircle(
                        lonW3, 4.4, vec2((sSeed * 29.1) + (phase * 0.24), (sSeed * 12.7) - (phase * 0.21))
                    ) - 0.5) * 0.14;
                    float shift3 = (AuroraCircleFbm(
                        lon, 2.9, vec2((phase * 0.33) + (sSeed * 31.6), (sSeed * 15.9) - (phase * 0.26)), AURORA_MEANDER_OCT
                    ) - 0.5) * (0.85 * foldStrength);
                    float foldA3 = AuroraNoise3((dirBody * 8.4) + vec3(
                        sSeed * 21.3, (phase * 0.37) + (sSeed * 1.4), sSeed * 14.6
                    )) - 0.5;
                    float center3 = ovalLat + 0.046 + shift3 + (foldA3 * foldStrength * 1.2) + off3;
                    float width3N = AuroraCircle(
                        lonW3, 6.2, vec2((sSeed * 23.9) + (phase * 0.28), (sSeed * 17.4) - (phase * 0.23))
                    );
                    float edge3 = mix(0.60, 1.20, AuroraCircle(
                        lonW3, 10.6, vec2((sSeed * 13.5) + (phase * 0.36), (sSeed * 4.8) - (phase * 0.31))
                    ));
                    float w3 = max(wMain * (0.40 + (0.55 * width3N)), fpLat * 1.5);
                    float clump3 = AuroraCircleFbm(
                        lonW3, 6.7, vec2((sSeed * 24.2) + (phase * 0.29), (sSeed * 3.6) - (phase * 0.24)), AURORA_MEANDER_OCT
                    );
                    float gap3 = smoothstep(0.44, 0.52, clump3);
                    float band3 = 1.0 - smoothstep(w3 * edge3 * AURORA_EDGE_CORE, w3 * edge3, abs(latAbs - center3));
                    bandGate += arc3Fade * 0.60 * band3 * gap3;
                }
                bandGate = saturate(bandGate);
                if (bandGate <= 0.001)
                {
                    t += dt;
                    continue;
                }

                // Ragged, picketed top: slow ceiling fbm * medium spikes * per-ray-column height, so tall thin
                // rays poke above their neighbours instead of the curtain ending on a smooth cap.
                float ceilN = AuroraCircleFbm(
                    lonW, 3.3, vec2((sSeed * 9.1) + (phase * 0.25), (sSeed * 1.3) + (phase * 0.18)), AURORA_MEANDER_OCT
                );
                float ceilSpike = AuroraCircle(
                    lonW, 11.0, vec2((sSeed * 6.2) + (phase * 0.30), (sSeed * 15.4) - (phase * 0.24))
                );
                float colN = AuroraCircle(
                    lonW, rayScale * 9.0, vec2((sSeed * 27.2) + (phase * 0.60), (sSeed * 3.8) - (phase * 0.50))
                );
                float localTop = mix(1.0 - heightVar, 1.0, ceilN)
                    * mix(0.86, 1.12, ceilSpike)
                    * mix(0.70, 1.16, smoothstep(0.28, 0.72, colN));
                float e = h01 / max(localTop, 0.1);
                if (e < 1.0)
                {
                    float vEnv = smoothstep(0.0, bottomSoft, e) * (1.0 - smoothstep(1.0 - AURORA_TOP_SOFTNESS, 1.0, e));

                    // Vertical rays: high frequency around the oval, slow in altitude; base blobs below; both
                    // fade towards their mean (0.5) once the pixel footprint exceeds their cell -> soft far glow
                    // instead of sparkle / moire at distance. A slow tilt field shears the rays with altitude so
                    // they lean and fan instead of standing as parallel vertical bars.
                    float cosLat = sqrt(max(1.0 - (sinLat * sinLat), 0.0));
                    float fpAng = footprint / max(R * max(cosLat, 0.15), 1.0);
                    float baseFreq = rayScale * 20.0;
                    float rayFreq = rayScale * 34.0;
                    float cellMain = 1.0 / rayFreq;
                    float fadeMain = saturate(((cellMain / max(fpAng, 1.0e-6)) - 1.0) * 0.5);
                    float fadeBase = saturate(((1.0 / baseFreq) / max(fpAng, 1.0e-6) - 1.0) * 0.5);

                    // Subtle lean only: rotating longitude by e * shear at rayFreq ~150 must stay a few degrees,
                    // otherwise a ray sweeps ~100 noise cells across the curtain height and aliases into a
                    // diagonal hatch under the stepper.
                    float shear = (AuroraCircleFbm(
                        lon, 2.4, vec2((sSeed * 5.9) + (phase * 0.15), (sSeed * 12.2) - (phase * 0.13)), AURORA_MEANDER_OCT
                    ) - 0.5) * 0.08;
                    float rayWarp = (AuroraCircle(
                        lonW, 6.0, vec2((sSeed * 3.9) + (phase * 0.28), (sSeed * 1.7) - (phase * 0.24))
                    ) - 0.5) * 0.06;
                    float warpRay = (warpSlow * 0.55) + rayWarp;

                    float basePat = AuroraCurtainNoise(
                        lon, e, warpRay, baseFreq,
                        vec2((sSeed * 9.7) + (phase * 0.9), (sSeed * 4.3) - (phase * 0.6)), 0.45, shear * 0.6
                    );
                    basePat = mix(0.5, basePat, fadeBase);

                    float rayPat = AuroraCurtainNoise(
                        lon, e, warpRay, rayFreq,
                        vec2((sSeed * 21.3) + (phase * 1.4) + (fastPhase * 0.9), (sSeed * 12.1) - (phase * 1.1) + (fastPhase * 0.35)),
                        0.16, shear
                    );
                    rayPat = mix(0.5, rayPat, fadeMain);

                #if AURORA_DETAIL
                    if (e > AURORA_DETAIL_START)
                    {
                        float cellDet = cellMain / 2.1;
                        float fadeDet = saturate(((cellDet / max(fpAng, 1.0e-6)) - 1.0) * 0.5);
                        if (fadeDet > 0.001)
                        {
                            float det = AuroraCurtainNoise(
                                lon, e, warpRay, rayFreq * 2.1,
                                vec2((sSeed * 31.7) + (phase * 2.3) + (fastPhase * 1.6), (sSeed * 7.9) - (phase * 1.9)),
                                0.35, shear * 1.3
                            );
                            rayPat += (det - 0.5) * 0.46 * fadeDet;
                        }
                    }
                #endif

                    float pattern = mix(basePat, rayPat, smoothstep(0.08, 0.40, e));
                    // Gradient noise has a narrower distribution than value noise: stretch around 0.5 so the
                    // threshold still leaves bright ray cores and dark lanes/holes between them.
                    pattern = saturate(0.5 + ((pattern - 0.5) * 2.3));
                    float thr = rayThreshold + (rayTaper * 0.16 * e);
                    float density = saturate(((pattern * bandGate * flare) - thr) * rayGain);
                    density *= vEnv * (1.0 + (AURORA_HIGH_ALT_BOOST * e)) * mix(1.0, 0.78, smoothstep(0.5, 1.0, e));

                    if (density > 1.0e-4)
                    {
                        // Aurora is a night-side emission: it is washed out by sunlight on the day side.
                        float dayFade = 1.0 - (daylightFade * smoothstep(-0.75, 0.10, dot(dirRender, sunDir)));
                        float colorN = AuroraCircle(
                            lonW, 5.3, vec2((sSeed * 23.7) + (phase * 0.21), (sSeed * 10.4) - (phase * 0.25))
                        );
                        float colorShift = (colorN - 0.5) * 2.0;
                        float tip = smoothstep(0.35, 0.80, colN);
                        vec3 col = AuroraColor(vol, e, colorShift, tip);
                        L += col * (density * dt * kShell * dayFade * actMul);
                    }
                }

                t += dt;
                if ((L.r + L.g + L.b) > 4.0)
                    break;
            }

            if ((L.r + L.g + L.b) <= 1.0e-6)
                return;

        #if AURORA_SKY_TRANSMITTANCE
            // Attenuate the emission by the air column in front of the shell entry (aerial perspective / limb).
            vec3 airT;
            SkyAtmosphereScattering(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tEntry, airT);
            L *= airT;
        #endif

            outColor = vec4(L * brightness, 0.0);
        }
        """;

    /// <summary>
    ///     Builds the aurora pass fragment shader: depth-sampler variant for MSAA and a reduced budget for the
    ///     low quality tier (step count, meander octaves, detail octave, sky transmittance, third arc).
    /// </summary>
    public static string AuroraFragment(bool multisampledDepth, bool lowQuality)
    {
        string defines = multisampledDepth ? "\n#define MSAA_DEPTH 1" : "\n#define MSAA_DEPTH 0";
        defines += lowQuality
            ? "\n#define AURORA_LOW 1\n"
              + "#define AURORA_MAX_STEPS 24\n"
              + "#define AURORA_MEANDER_OCT 1\n"
              + "#define AURORA_DETAIL 0\n"
              + "#define AURORA_SKY_TRANSMITTANCE 0\n"
              + "#define SKY_VIEW_STEPS 4"
            : "\n#define AURORA_LOW 0\n"
              + "#define AURORA_MAX_STEPS 64\n"
              + "#define AURORA_MEANDER_OCT 2\n"
              + "#define AURORA_DETAIL 1\n"
              + "#define AURORA_SKY_TRANSMITTANCE 1\n"
              + "#define SKY_VIEW_STEPS 8";
        string prelude = SkyPrelude.Replace("#version 450", "#version 450" + defines);
        return string.Join(
            Environment.NewLine + Environment.NewLine,
            prelude,
            AuroraFragmentHead,
            FrameBlock,
            AuroraFragmentBody
        );
    }

    /// <summary>
    ///     Composite stage: adds the reduced-resolution aurora emission buffer onto the working HDR target
    ///     (additive blend ONE / ONE, LoadOp.Load; bilinear fetch, depth-blind).
    /// </summary>
    public static readonly string AuroraCompositeFragment = """
        #version 450

        layout(location = 0) in vec2 vNdc;
        layout(location = 0) out vec4 outColor;

        layout(set = 0, binding = 24) uniform sampler2D auroraMap;

        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;
            // 5-tap tent over the reduced-resolution emission buffer: the march integrates the sharp emission
            // threshold with jittered steps, so single texels carry quadrature dither; one-texel neighbour taps
            // average that out while keeping the curtain edges softer rather than harder.
            vec2 texel = 1.0 / vec2(textureSize(auroraMap, 0));
            vec3 color = textureLod(auroraMap, uv, 0.0).rgb * 0.40;
            color += textureLod(auroraMap, uv + vec2(texel.x, 0.0), 0.0).rgb * 0.15;
            color += textureLod(auroraMap, uv - vec2(texel.x, 0.0), 0.0).rgb * 0.15;
            color += textureLod(auroraMap, uv + vec2(0.0, texel.y), 0.0).rgb * 0.15;
            color += textureLod(auroraMap, uv - vec2(0.0, texel.y), 0.0).rgb * 0.15;
            outColor = vec4(color, 0.0);
        }
        """;
}
