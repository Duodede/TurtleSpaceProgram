namespace TSP.Render;

/// <summary>
///     Shock / plasma / condensation shell shader sources (reentry effects). Same pattern as the particle
///     shader: a camera-facing quad, push constants with the vessel's wind-aligned envelope, and an analytic
///     field integrated along the view ray with soft occlusion against the scene depth.
/// </summary>
internal static partial class ShaderSources
{
    private const string PlasmaPushBlock = """
        layout(push_constant) uniform Push
        {
            vec4 originExtent;   // xyz: vessel centre in render space, w: bounding half-extent (m)
            vec4 windMach;       // xyz: unit wind (craft velocity relative to air), w: Mach number
            vec4 shape;          // x: hull radius, y: hull half length, z: plasma strength, w: reserved (0)
            vec4 params;         // x: shock temperature K, y: time (s), z: seed, w: march step count
            vec4 shipAxis;       // xyz: unit tail->nose axis (render space), w: profile segment count
            vec4 segments[8];    // x: y0, y: y1 (ship frame from midpoint), z: r0, w: r1
        } pc;
        """;

    private const string PlasmaVertexBody = """
        layout(location = 0) out vec3 vWorld;

        void main()
        {
            vec2 corners[6] = vec2[6](
                vec2(-1.0, -1.0), vec2(1.0, -1.0), vec2(-1.0, 1.0),
                vec2(-1.0, 1.0), vec2(1.0, -1.0), vec2(1.0, 1.0)
            );
            vec2 corner = corners[gl_VertexIndex];
            vec3 origin = pc.originExtent.xyz;
            float extent = pc.originExtent.w;
            // Camera-facing quad around the vessel; the ray/box test in the fragment shader discards the
            // empty margins, so the quad only costs a cheap miss outside the envelope.
            vec3 world = origin + ((frame.cameraRight.xyz * corner.x) + (frame.cameraUp.xyz * corner.y)) * extent;
            vWorld = world;
            gl_Position = frame.viewProj * vec4(world, 1.0);
        }
        """;

    private const string PlasmaFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorld;
        layout(location = 0) out vec4 outColor;

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif
        """;

    private const string PlasmaFragmentBody = """
        // Temporary switch: 0 hides the detached bow-shock shell while keeping the sheath and wake.
        const float BowShockVisibility = 0.0;

        vec2 SceneResolution()
        {
        #if MSAA_DEPTH
            return vec2(textureSize(sceneDepth));
        #else
            return vec2(textureSize(sceneDepth, 0));
        #endif
        }

        // Distance along the view ray to the nearest opaque surface (same reconstruction as the particles).
        float SceneDistance()
        {
            ivec2 pixel = ivec2(gl_FragCoord.xy);
            float rawDepth = texelFetch(sceneDepth, pixel, 0).r;
            vec2 resolution = SceneResolution();
            vec2 ndc = ((gl_FragCoord.xy / resolution) * 2.0) - 1.0;
            vec4 scenePoint = frame.invViewProj * vec4(ndc, rawDepth, 1.0);
            vec3 sceneWorld = scenePoint.xyz / scenePoint.w;
            return length(sceneWorld - frame.cameraPosition.xyz);
        }

        float Hash31(vec3 p)
        {
            p = fract(p * 0.1031);
            p += dot(p, p.yzx + 33.33);
            return fract((p.x + p.y) * p.z);
        }

        float Noise3(vec3 p)
        {
            vec3 i = floor(p);
            vec3 f = fract(p);
            f = f * f * (3.0 - 2.0 * f);
            float n000 = Hash31(i);
            float n100 = Hash31(i + vec3(1.0, 0.0, 0.0));
            float n010 = Hash31(i + vec3(0.0, 1.0, 0.0));
            float n110 = Hash31(i + vec3(1.0, 1.0, 0.0));
            float n001 = Hash31(i + vec3(0.0, 0.0, 1.0));
            float n101 = Hash31(i + vec3(1.0, 0.0, 1.0));
            float n011 = Hash31(i + vec3(0.0, 1.0, 1.0));
            float n111 = Hash31(i + vec3(1.0, 1.0, 1.0));
            return mix(
                mix(mix(n000, n100, f.x), mix(n010, n110, f.x), f.y),
                mix(mix(n001, n101, f.x), mix(n011, n111, f.x), f.y),
                f.z
            );
        }

        float Fbm2(vec3 p)
        {
            return (0.65 * Noise3(p)) + (0.35 * Noise3((p * 2.03) + vec3(11.3, 7.1, 3.7)));
        }

        // Axisymmetric hull radius at ship axial station y (from the vessel midpoint). 0 outside the body.
        float BodyRadiusAt(float y)
        {
            int count = int(pc.shipAxis.w + 0.5);
            float best = 0.0;
            for (int i = 0; i < 8; i++)
            {
                if (i >= count)
                    break;
                vec4 seg = pc.segments[i];
                if (y >= seg.x && y <= seg.y)
                {
                    float span = max(seg.y - seg.x, 1.0e-4);
                    float t = clamp((y - seg.x) / span, 0.0, 1.0);
                    best = max(best, mix(seg.z, seg.w, t));
                }
            }
            return best;
        }

        // Plasma colour at an absolute local emission temperature: blackbody chromaticity mixed with an
        // air line-emission tint. Shared by the sheath and the trail so both match at the junction.
        vec3 PlasmaColorAt(float localTemperature)
        {
            vec3 blackbody = BlackbodyChromaticity(localTemperature);
            vec3 lineTint = mix(
                vec3(1.0, 0.34, 0.08),
                vec3(0.38, 0.15, 1.0),
                smoothstep(3200.0, 8800.0, localTemperature)
            );
            // Hot windward plasma leans more into the violet line tint; cool leeward stays red-orange.
            float tintMix = mix(0.62, 0.85, smoothstep(3200.0, 8200.0, localTemperature));
            return mix(blackbody, lineTint, tintMix);
        }

        // Plasma colour for a local hotness 0..1 (0 = cool ~30% shock temperature ember orange,
        // 1 = full post-shock blue-violet/white).
        vec3 PlasmaTint(float shockTemperature, float hotness)
        {
            float localTemperature = mix(
                max(shockTemperature * 0.30, 1900.0),
                shockTemperature,
                pow(clamp(hotness, 0.0, 1.0), 0.85)
            );
            return PlasmaColorAt(localTemperature);
        }

        void main()
        {
            float plasmaStrength = pc.shape.z;
            if (plasmaStrength < 0.002)
            {
                outColor = vec4(0.0);
                return;
            }

            float sceneDistance = SceneDistance();
            vec3 rayOrigin = frame.cameraPosition.xyz;
            vec3 rayDir = normalize(vWorld - rayOrigin);

            vec3 wind = normalize(pc.windMach.xyz);
            vec3 helper = abs(wind.y) < 0.98 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
            vec3 e1 = normalize(cross(wind, helper));
            vec3 e2 = cross(wind, e1);

            vec3 relOrigin = rayOrigin - pc.originExtent.xyz;
            float roS = dot(relOrigin, wind);
            vec2 roR = vec2(dot(relOrigin, e1), dot(relOrigin, e2));
            float rdS = dot(rayDir, wind);
            vec2 rdR = vec2(dot(rayDir, e1), dot(rayDir, e2));

            float radius = max(pc.shape.x, 0.1);
            float halfLen = max(pc.shape.y, 0.1);
            float mach = max(pc.windMach.w, 1.05);
            float shockTemperature = max(pc.params.x, 800.0);
            float time = pc.params.y;
            float seed = pc.params.z;
            int steps = int(clamp(pc.params.w, 4.0, 48.0));

            // Shorter but much fatter dispersing wake (no thin-long beam): the leeward plasma balloons
                    // outward, thins and cools to ember red then fades to colourless within this length.
            float trailLength = (halfLen * 2.0) + (radius * 2.4);
            float sMin = -halfLen - radius - trailLength;
            float sMax = halfLen + (radius * 2.2);

            vec3 shipAxis = length(pc.shipAxis.xyz) > 0.5 ? normalize(pc.shipAxis.xyz) : wind;
            int segmentCount = int(pc.shipAxis.w + 0.5);
            float axisDot = dot(shipAxis, wind);
            float sinAlpha = sqrt(max(1.0 - (axisDot * axisDot), 0.0));
            float bowStandoff = clamp(
                radius * (0.26 + (0.20 / max(mach - 1.0, 0.35))),
                radius * 0.12,
                radius * 0.95
            );

            // At angle of attack the hull tips otherwise reach halfLen*sinAlpha away from the wind axis.
            // The bounding cylinder must enclose that lateral excursion plus the sheath and detached shock
            // margin; using a fixed 2.3R radius around the wind axis cut the plasma off in a hard straight
            // line at the nose when the craft was tilted.
            float maxRadius = (halfLen * sinAlpha) + (radius * 5.6) + bowStandoff;

            // Ray vs wind-aligned cylinder (along wind) intersected with the s slab and the opaque scene.
            float tNear = 0.0;
            float tFar = sceneDistance;

            if (abs(rdS) < 1.0e-6)
            {
                if (roS < sMin || roS > sMax)
                {
                    outColor = vec4(0.0);
                    return;
                }
            }
            else
            {
                float a = (sMin - roS) / rdS;
                float b = (sMax - roS) / rdS;
                if (a > b)
                {
                    float tmp = a;
                    a = b;
                    b = tmp;
                }
                tNear = max(tNear, a);
                tFar = min(tFar, b);
            }

            float qa = dot(rdR, rdR);
            float qb = dot(roR, rdR);
            float qc = dot(roR, roR) - (maxRadius * maxRadius);
            if (qa > 1.0e-9)
            {
                float disc = (qb * qb) - (qa * qc);
                if (disc < 0.0)
                {
                    outColor = vec4(0.0);
                    return;
                }
                float root = sqrt(disc);
                tNear = max(tNear, (-qb - root) / qa);
                tFar = min(tFar, (-qb + root) / qa);
            }
            else if (qc > 0.0)
            {
                outColor = vec4(0.0);
                return;
            }

            if (tFar <= tNear)
            {
                outColor = vec4(0.0);
                return;
            }

            float dt = (tFar - tNear) / float(steps);
            float normalizer = 1.0 / (radius * 2.0 + halfLen);

            // Support extents of the hull along the wind: the hot windward region sits at hullSMax, the lee at
            // hullSMin. For any pitch/yaw/roll this follows the actual windward side (broadside included).
            float hullSMin = 1.0e9;
            float hullSMax = -1.0e9;
            if (segmentCount > 0)
            {
                for (int i = 0; i < 8; i++)
                {
                    if (i >= segmentCount)
                        break;
                    vec4 seg = pc.segments[i];
                    hullSMax = max(hullSMax, max((seg.x * axisDot) + (seg.z * sinAlpha), (seg.y * axisDot) + (seg.w * sinAlpha)));
                    hullSMin = min(hullSMin, min((seg.x * axisDot) - (seg.z * sinAlpha), (seg.y * axisDot) - (seg.w * sinAlpha)));
                }
            }
            else
            {
                hullSMin = -halfLen;
                hullSMax = halfLen;
            }
            float windSpan = max(hullSMax - hullSMin, 0.25 * radius);

            // Projected ship axis in the wind-perpendicular plane: the hull silhouette that the trail
            // continues behind is a union of disks of the local body radius placed along this axis.
            vec2 axis2 = vec2(dot(shipAxis, e1), dot(shipAxis, e2));

            // Plasma temperature and thickness follow the windward side: hottest/thickest where the hull faces
            // the flow (s near hullSMax, surface normal towards the wind), thinner and cooler downstream.
            vec3 sumPlasma = vec3(0.0);

            for (int step = 0; step < 48; step++)
            {
                if (step >= steps)
                    break;

                float t = tNear + ((float(step) + 0.5) * dt);
                float s = roS + (rdS * t);
                vec2 rr = roR + (rdR * t);
                float r = length(rr);

                if (plasmaStrength > 0.002)
                {
                    // Sample in the ship frame (ship axis = tail -> nose).
                    vec3 localVector = (wind * s) + (e1 * rr.x) + (e2 * rr.y);
                    float shipY = dot(localVector, shipAxis);
                    vec3 axisVec = localVector - (shipAxis * shipY);
                    float rho = length(axisVec);
                    vec3 nRadial = rho > 1.0e-4 ? axisVec / rho : -shipAxis;

                    // Nearest point on the axisymmetric hull profile (meridional plane: y, rho). This makes the
                    // plasma a distance field around the real silhouette: rounded shock layer ahead of the
                    // nose, hugging flanks, shoulders and engine bell, and following whichever side is windward.
                    float bestD2 = 1.0e9;
                    float nearY = 0.0;
                    float nearR = radius;
                    float nearNy = 1.0;
                    float nearNr = 0.0;
                    if (segmentCount > 0)
                    {
                        for (int i = 0; i < 8; i++)
                        {
                            if (i >= segmentCount)
                                break;
                            vec4 seg = pc.segments[i];
                            vec2 a = vec2(seg.x, seg.z);
                            vec2 b = vec2(seg.y, seg.w);
                            vec2 ab = b - a;
                            float ab2 = max(dot(ab, ab), 1.0e-6);
                            float u = clamp(dot(vec2(shipY, rho) - a, ab) / ab2, 0.0, 1.0);
                            vec2 q = a + (ab * u);
                            vec2 off = vec2(shipY, rho) - q;
                            float d2 = dot(off, off);
                            if (d2 < bestD2)
                            {
                                bestD2 = d2;
                                nearY = q.x;
                                nearR = q.y;
                                float dl = sqrt(d2) + 1.0e-5;
                                nearNy = off.x / dl;
                                nearNr = off.y / dl;
                            }
                        }
                    }
                    else
                    {
                        float clampY = clamp(shipY, -halfLen, halfLen);
                        vec2 off = vec2(shipY - clampY, rho - radius);
                        bestD2 = dot(off, off);
                        nearY = clampY;
                        float dl = sqrt(bestD2) + 1.0e-5;
                        nearNy = off.x / dl;
                        nearNr = off.y / dl;
                    }

                    float distanceToHull = sqrt(bestD2);
                    vec3 hullNormal = normalize((shipAxis * nearNy) + (nRadial * nearNr) + (shipAxis * 1.0e-5));
                    float facing = clamp(dot(hullNormal, wind), 0.0, 1.0);

                    float progress = clamp((s - hullSMin) / windSpan, 0.0, 1.0);
                    float hot = smoothstep(0.04, 0.96, progress);
                    float heat = hot * (0.70 + 0.30 * facing);

                    float bodyRadius = BodyRadiusAt(shipY);
                    float insideR = max(bodyRadius, 0.10 * radius);
                    float insideMask = bodyRadius > 0.02
                        ? smoothstep(bodyRadius - (0.12 * insideR), bodyRadius + (0.02 * insideR), rho)
                        : 1.0;

                    float localRadius = max(nearR, 0.12 * radius);
                    // The windward plasma is compressed by the flow: thinner, brighter and with a crisper
                    // outer edge (super-Gaussian), while the leeward side stays thick and diffuse so it can
                    // dissolve into the wake.
                    float sigma = localRadius * mix(0.36, 0.15, heat);
                    float sheath = insideMask
                        * exp(-pow(distanceToHull / max(sigma, 1.0e-4), mix(2.0, 3.2, heat)));
                    float haloSigma = sigma * mix(2.1, 1.45, heat);
                    float sheathHalo = insideMask
                        * exp(-pow(distanceToHull / max(haloSigma, 1.0e-4), 2.0));

                    // Detached shock layer: a shell offset outward from the windward surface by the local
                    // standoff (full bow standoff where the hull faces the flow, collapsing into the sheath
                    // toward the lee). It wraps the ogive nose, cylinder flank or engine bell as the craft turns.
                    float shockOffset = bowStandoff * pow(heat, 1.25);
                    float shockWidth = max(radius * 0.11, shockOffset * 0.55);
                    float shockDelta = distanceToHull - shockOffset;
                    float detached = insideMask * pow(heat, 2.0)
                        * exp(-(shockDelta * shockDelta) / (shockWidth * shockWidth));

                    // Meteor-like plasma trail: the wake cross-section is the hull's own projected silhouette
                    // (a tapered capsule swept from the nose to the tail in the wind-perpendicular plane),
                    // continuing behind the leeward tangent plane. At zero AoA this is the full 2R base
                    // circle; tilted, it spans the whole projected body length instead of only the nozzle.
                    // Wake head = exact local leeward exit of the hull along the wind line through this
                    // transverse point, computed in hull-local coordinates from the live shipAxis. It has
                    // no temporal smoothing and no wind-perpendicular blend, so it is locked to the
                    // rocket's current attitude (the plane turns with the hull while it rotates).
                    float cA = axisDot;
                    float sinSqA = max(1.0 - (cA * cA), 0.0);
                    float qA = dot(rr, axis2);
                    float r2A = dot(rr, rr);
                    float localExit = (axisDot * nearY) - (nearR * sinAlpha);
                    if (segmentCount > 0)
                    {
                        if (abs(cA) > 0.04)
                        {
                            float yMinIn = 1.0e9;
                            float yMaxIn = -1.0e9;
                            for (int i = 0; i < 8; i++)
                            {
                                if (i >= segmentCount)
                                    break;
                                vec4 seg = pc.segments[i];
                                float y0 = seg.x;
                                float y1 = seg.y;
                                float k = (seg.w - seg.z) / max(y1 - y0, 1.0e-4);
                                float d = seg.z - (k * y0);
                                float c2 = cA * cA;
                                float A2 = sinSqA - (c2 * k * k);
                                float B2 = (-2.0 * qA) - (2.0 * c2 * k * d);
                                float C2 = (qA * qA) + (c2 * r2A) - (c2 * d * d);
                                if (abs(A2) > 1.0e-6)
                                {
                                    float disc = (B2 * B2) - (4.0 * A2 * C2);
                                    if (A2 > 0.0)
                                    {
                                        if (disc >= 0.0)
                                        {
                                            float sq = sqrt(disc);
                                            float ra = (-B2 - sq) / (2.0 * A2);
                                            float rb = (-B2 + sq) / (2.0 * A2);
                                            float lo = max(y0, ra);
                                            float hi = min(y1, rb);
                                            if (lo <= hi)
                                            {
                                                yMinIn = min(yMinIn, lo);
                                                yMaxIn = max(yMaxIn, hi);
                                            }
                                        }
                                    }
                                    else if (disc <= 0.0)
                                    {
                                        yMinIn = min(yMinIn, y0);
                                        yMaxIn = max(yMaxIn, y1);
                                    }
                                    else
                                    {
                                        float sq = sqrt(disc);
                                        float ra = (-B2 - sq) / (2.0 * A2);
                                        float rb = (-B2 + sq) / (2.0 * A2);
                                        float rlo = min(ra, rb);
                                        float rhi = max(ra, rb);
                                        float leftHi = min(y1, rlo);
                                        if (y0 <= leftHi)
                                        {
                                            yMinIn = min(yMinIn, y0);
                                            yMaxIn = max(yMaxIn, leftHi);
                                        }
                                        float rightLo = max(y0, rhi);
                                        if (rightLo <= y1)
                                        {
                                            yMinIn = min(yMinIn, rightLo);
                                            yMaxIn = max(yMaxIn, y1);
                                        }
                                    }
                                }
                                else if (abs(B2) > 1.0e-6)
                                {
                                    float yr = -C2 / B2;
                                    if (B2 > 0.0)
                                    {
                                        float hi = min(y1, yr);
                                        if (y0 <= hi)
                                        {
                                            yMinIn = min(yMinIn, y0);
                                            yMaxIn = max(yMaxIn, hi);
                                        }
                                    }
                                    else
                                    {
                                        float lo = max(y0, yr);
                                        if (lo <= y1)
                                        {
                                            yMinIn = min(yMinIn, lo);
                                            yMaxIn = max(yMaxIn, y1);
                                        }
                                    }
                                }
                                else if (C2 <= 0.0)
                                {
                                    yMinIn = min(yMinIn, y0);
                                    yMaxIn = max(yMaxIn, y1);
                                }
                            }
                            if (yMinIn <= yMaxIn)
                            {
                                float yExit = cA > 0.0 ? yMinIn : yMaxIn;
                                localExit = (yExit - qA) / cA;
                            }
                        }
                        else
                        {
                            // Broadside limit: the wind line crosses the hull perpendicular to the ship
                            // axis; the lee exit is the rear half of the local cross-section circle.
                            float ySt = clamp(qA / max(sinSqA, 1.0e-3), -halfLen, halfLen);
                            float perp2 = max(r2A - ((qA * qA) / max(sinSqA, 1.0e-3)), 0.0);
                            float Rst = BodyRadiusAt(ySt);
                            if (Rst > 0.01)
                                localExit = (cA * ySt) - (sqrt(max((Rst * Rst) - perp2, 0.0)) * sqrt(sinSqA));
                        }
                    }
                    float trailBehind = localExit - s;
                    float trailT = clamp(trailBehind / trailLength, 0.0, 1.0);
                    // No wake ahead of the local leeward exit (b=0): the dispersed plasma only exists downstream,
                    // starting from the sheath itself so it can never protrude past the plasma envelope.
                    float trailStart = smoothstep(0.0, radius * 0.65, trailBehind);
                    float trailEnd = 1.0 - smoothstep(trailLength * 0.55, trailLength, trailBehind);
                    float silhouette = 1.0e9;
                    if (segmentCount > 0)
                    {
                        // Smooth union (smin) rounds the concave corners between parts so the wake
                        // cross-section has no abrupt right/sharp-angle notch where it leaves the hull.
                        float smoothK = radius * 0.34;
                        for (int i = 0; i < 8; i++)
                        {
                            if (i >= segmentCount)
                                break;
                            vec4 seg = pc.segments[i];
                            vec2 a = axis2 * seg.x;
                            vec2 b = axis2 * seg.y;
                            vec2 ab = b - a;
                            float ab2 = max(dot(ab, ab), 1.0e-6);
                            float u = clamp(dot(rr - a, ab) / ab2, 0.0, 1.0);
                            float rad = mix(seg.z, seg.w, u);
                            float sd = length(rr - (a + (ab * u))) - rad;
                            if (i == 0)
                            {
                                silhouette = sd;
                            }
                            else
                            {
                                float h = clamp(0.5 + (0.5 * (silhouette - sd) / smoothK), 0.0, 1.0);
                                silhouette = mix(sd, silhouette, h) - (smoothK * h * (1.0 - h));
                            }
                        }
                    }
                    else
                    {
                        silhouette = length(rr) - radius;
                    }
                    // Dispersed leeward plasma: as it leaves the hull it balloons outward (radius grows), gets
                    // thinner (density per unit volume drops) and cools (red then colourless). A soft Gaussian
                    // cloud has no hard edge/corner where it meets the hull and never reads as a thin beam.
                    float wakeSoft = radius * (0.32 + (0.95 * trailT) + (0.65 * trailT * trailT));
                    float wakeCore = radius * (0.08 + (0.30 * trailT));
                    float wakeSigned = max(silhouette - wakeCore, 0.0);
                    float trailProfile = exp(-(wakeSigned * wakeSigned) / max(wakeSoft * wakeSoft, 0.04));
                    float trailFade = exp(-trailT * 2.1) * trailStart * trailEnd
                        / (1.0 + (1.8 * trailT) + (1.6 * trailT * trailT));
                    float trailNoise = Fbm2(vec3(
                        (trailBehind * 0.42) - (time * 3.4),
                        rr.x * 0.55 + (seed * 13.0),
                        rr.y * 0.55
                    ));
                    float trailLane = 0.62 + (0.55 * Fbm2(vec3(
                        rr.x * 1.25 + (seed * 7.0),
                        rr.y * 1.25,
                        (trailBehind * 0.22) - (time * 1.8)
                    )));
                    // Broadsides sweep a 13 m silhouette across the ray and read much brighter than an aligned
                    // 3 m circle; normalize by the projected length so both attitudes show a clear wake.
                    float trailSizeFactor = 1.0 / (1.0 + (0.55 * halfLen * sinAlpha / max(radius, 0.1)));
                    float trailDensity = trailProfile * trailFade * trailSizeFactor
                        * (0.45 + (0.85 * trailNoise)) * trailLane;

                    // Travelling noise + a faint brightness pulse so the sheath breathes like the live plume
                    // instead of reading as a frozen gel around the hull.
                    float sheathNoise = Fbm2(vec3(
                        (s * 0.72) - (time * 3.2),
                        rr.x * 1.05,
                        rr.y * 1.05 + (seed * 17.0)
                    ));
                    float sheathPulse = 0.88 + (0.12 * sin(
                        (time * 9.0) + (s * 1.9) + (rr.x * 2.3) + (seed * 23.0)
                    ));

                    float sheathHot = heat * mix(0.52, 1.0, exp(-distanceToHull / (sigma * 1.5)));
                    vec3 sheathColor = PlasmaTint(shockTemperature, sheathHot);
                    vec3 shockColor = PlasmaTint(shockTemperature, heat);
                    // Leeward plasma starts as a cooler red-orange (never the white-violet windward colour), then
                    // cools toward deep ember red while the density fades it to colourless downstream.
                    float leeTemperature = max(shockTemperature * 0.17, 1400.0);
                    float wakeCool = exp(-trailT * 1.8);
                    float trailLocalTemperature = mix(max(leeTemperature * 0.50, 800.0), leeTemperature, wakeCool);
                    vec3 trailColor = PlasmaColorAt(trailLocalTemperature);

                    float haloWeight = mix(0.46, 0.18, heat);
                    float sheathPart = (sheath * mix(1.15, 1.90, heat)
                        + (haloWeight * sheathHalo * mix(1.0, 0.55, heat)))
                        * mix(0.58, 1.08, heat)
                        * (0.62 + (0.72 * sheathNoise)) * sheathPulse;
                    // Temporarily hidden detached bow-shock shell: set BowShockVisibility to 1.0 to restore.
                    float shockPart = detached * 2.2 * (0.62 + 0.68 * sheathNoise) * BowShockVisibility;
                    // No separate downstream trail: plasma only wraps and disperses around the hull; this
                    // removes the leftover tail when the craft flies nose-first or engine-first.
                    sumPlasma += ((sheathColor * sheathPart * mix(0.65, 1.0, sheathHot))
                        + (shockColor * shockPart * mix(0.20, 1.0, heat)))
                        * (plasmaStrength * dt * normalizer);
                }

            }

            vec3 color = sumPlasma * 8.0;
            if (any(isnan(color)) || any(isinf(color)))
            {
                outColor = vec4(0.0);
                return;
            }
            outColor = vec4(color, 1.0);
        }
        """;

    public static readonly string PlasmaVertex = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        FrameBlock,
        PlasmaPushBlock,
        PlasmaVertexBody
    );

    /// <summary>Fragment stage of the shock / plasma shell; the depth sampler type follows MSAA.</summary>
    public static string PlasmaFragment(bool multisampledDepth)
    {
        var head = PlasmaFragmentHead.Replace(
            "#version 450",
            multisampledDepth ? "#version 450\n#define MSAA_DEPTH 1" : "#version 450\n#define MSAA_DEPTH 0"
        );

        return string.Join(
            Environment.NewLine + Environment.NewLine,
            head,
            FrameBlock,
            PlasmaPushBlock,
            PlumeSpectrum.GlslBlackbody(),
            PlasmaFragmentBody
        );
    }
}
