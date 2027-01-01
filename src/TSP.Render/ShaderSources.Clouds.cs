namespace TSP.Render;

/// <summary>
///     The volumetric cloud pass: a full-screen fragment pass drawn right after the ocean pass and before the
///     additive particle / plume / plasma passes. Each <c>Scene.CloudVolumes</c> entry is a sphere-centred shell
///     (reference radius + camera altitude + bottom/top altitude above it); every pixel intersects the shell
///     analytically, then either raymarches the volume (weather map coverage gate, 3D Perlin-Worley shape +
///     detail erosion, short sun light march, multiple-scattering approximation) or — from orbit / the map view —
///     shades the deck analytically from the weather map. Premultiplied coverage is blended over the working
///     HDR target just like the sea pass; the march itself runs at half resolution into an RGBA16F buffer first
///     and is composited by <see cref="CloudCompositeFragment" />.
///     See docs/clouds/0001-volumetric-cloud-plan.md §5.
/// </summary>
internal static partial class ShaderSources
{
    private const string CloudFragmentHead = """
        layout(location = 0) in vec2 vNdc;
        layout(location = 0) out vec4 outColor;

        layout(set = 0, binding = 2) uniform sampler2D materialTextures[96];

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif

        // Deterministic 3D noise volumes generated at startup (CloudNoiseVolume): shape 64³, detail 32³.
        layout(set = 0, binding = 20) uniform sampler3D cloudShapeNoise;
        layout(set = 0, binding = 21) uniform sampler3D cloudDetailNoise;

        struct CloudVolumeGpu
        {
            vec4 centerRadius;      // xyz: camera -> planet centre (unit), w: reference radius R (m)
            vec4 upAltitude;        // xyz: planet centre -> camera (unit), w: camera altitude a0 above R (m)
            vec4 rotationOccluder;  // x: body rotation (rad), y: occluder radius (m), z: bottom alt, w: top alt
            vec4 weather;           // x: weather texture slot, y: coverage gain, z: erosion depth, w: anvil bias
            vec4 offsets;           // xyz: shape noise offset (tiles), w: weather uv offset u
            vec4 offsets2;          // xyz: detail noise offset (tiles), w: weather uv offset v
            vec4 albedo;            // rgb: cloud albedo tint, w: extinction scale (1/m)
            vec4 ambient;           // rgb: ambient tint, w: multiple-scattering weight
            vec4 tiling;            // x: shape tiling (m), y: detail tiling (m), z: forward g, w: back g
            vec4 march;             // x: unused (max march distance, kept for layout), y: far altitude, z: mode, w: fade
            vec4 evolution;         // x: shape radial scroll phase (tiles), y: detail radial scroll phase
            vec4 reserved;
        };

        layout(set = 0, binding = 19, std430) readonly buffer CloudVolumeStore
        {
            CloudVolumeGpu volumes[4];
        } cloudStore;

        layout(push_constant) uniform CloudPush
        {
            vec4 params; // x: volume index
        } cp;
        """;

    private const string CloudFragmentBody = """
        const float CLOUD_TWO_PI = 6.2831853;
        // Exponential stretch of the step distribution along the marched shell segment (see CloudVolumetric).
        const float CLOUD_STEP_SPREAD = 2.0;
        // Fixed non-axis-aligned rotations for the 3D noise-volume lookups (GLSL mat3 takes columns). The
        // noise volumes live on a cubic lattice; sampled directly in body-fixed x/y/z the thresholded cloud
        // shapes line up with the planet's coordinate planes and read as square cells / rows on a grid from
        // above (user report). Rotating the lookup space tilts the lattice off the world axes, and the
        // anti-tile copy uses a second independent rotation (the old signed axis permutation left every
        // lattice plane axis-aligned and reinforced the grid). Detail gets its own rotation as well.
        const mat3 CLOUD_NOISE_ROT = mat3(
            0.6981, 0.3002, -0.6500,
            -0.0941, 0.9385, 0.3323,
            0.7098, -0.1708, 0.6834
        );
        const mat3 CLOUD_NOISE_ROT_ALT = mat3(
            0.8551, -0.2128, -0.4728,
            0.5144, 0.2341, 0.8250,
            -0.0649, -0.9486, 0.3097
        );
        const mat3 CLOUD_NOISE_ROT_DETAIL = mat3(
            0.8215, 0.4813, -0.3056,
            -0.5266, 0.8460, -0.0832,
            0.2185, 0.2293, 0.9485
        );
        // Radiative response of the cloud deck. The phase function here is normalised around 1 (not 1/4π) and the
        // sun radiance is 3.0, so multiplying straight through gave peak scene luminances of 3-7: every sunlit
        // cloud clipped to flat white with a bloom halo and the shaded parts sat at ~0.85 from the ambient term
        // alone — the deck looked self-luminous ("像在发光"). 0.34 brings the sunlit top to ~1.0-1.2 scene
        // luminance (bright white after exposure/ACES, with the top/bottom shading still readable) while the
        // ambient fill is cut to ~0.35 so the shadowed underside reads as cool grey cloud, not a light source.
        const float CLOUD_LIGHT_SCALE = 0.34;

        float saturate(float value)
        {
            return clamp(value, 0.0, 1.0);
        }

        // Reversed-Z scene depth at <ndc>: the nearest covered sample is the largest value; 0 is the far plane.
        // The cloud pass renders at half resolution, so the pixel is derived from the NDC through the scene
        // depth's own resolution instead of gl_FragCoord (which would fetch the wrong quarter of the frame).
        float CloudSceneDepth(vec2 ndc)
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
        // Same reconstruction as the ocean pass: never judge sky with a fixed reversed-Z epsilon.
        float CloudSceneDistance(vec2 ndc, float rawDepth)
        {
            if (rawDepth <= 0.0)
                return 1.0e30;
            vec4 world = frame.invViewProj * vec4(ndc, rawDepth, 1.0);
            vec3 worldPosition = world.xyz / world.w;
            return length(worldPosition - frame.cameraPosition.xyz);
        }

        // Planet umbra, identical to the PBR pass's PlanetEclipse / OceanEclipse (reversed-Z pass has no PBR prefix).
        float CloudEclipse(vec3 point, vec3 toSun)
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

        // Render-frame direction -> body-fixed frame: RotY(-rotation) * v.
        vec3 CloudToBody(vec3 v, float rotation)
        {
            float c = cos(rotation);
            float s = sin(rotation);
            return vec3((c * v.x) - (s * v.z), v.y, (s * v.x) + (c * v.z));
        }

        // Body-fixed direction -> equirectangular weather uv, identical to TerrainSurface.ToUv (the +0.5 matters).
        vec2 CloudEquirect(vec3 dir)
        {
            return vec2(
                (atan(dir.z, dir.x) * 0.15915494) + 0.5,
                0.5 - (asin(clamp(dir.y, -1.0, 1.0)) * 0.31830989)
            );
        }

        // Explicit mip level for an equirectangular weather fetch at distance <tSample>. Two effects shrink the
        // projected texel footprint: the limb stretches the surface footprint by 1 / graze along the view ray, and
        // equirect texels shrink with cos(latitude). An isotropic mip chain then gets a one-level conservative
        // bias, because an anisotropic fetch stretched 1 / graze along one axis still samples along a single lod;
        // without these the grazing belt under-mips and breaks into thin vertical stripes.
        float CloudWeatherLod(float tSample, float graze, float cosLat, float pixelAngle, float weatherTexel)
        {
            return clamp(
                log2(max(tSample * pixelAngle, 1.0) / (weatherTexel * max(graze, 0.05) * max(cosLat, 0.25))) + 1.0,
                0.0,
                10.0
            );
        }

        // Henyey-Greenstein phase normalised so an isotropic lobe is 1 (multiplies sunRadiance directly).
        float CloudHg(float cosTheta, float g)
        {
            float g2 = g * g;
            float denom = max(1.0 + g2 - (2.0 * g * cosTheta), 1.0e-4);
            return (1.0 - g2) / pow(denom, 1.5);
        }

        // Dual-lobe Henyey-Greenstein phase. Both lobes are clamped (the forward peak of g = 0.75 is ~28x)
        // and weighted around an isotropic base, so looking towards the sun gives a silver lining without
        // blowing a whole sunlit deck to flat white after tone mapping.
        float CloudPhase(float cosTheta, float forwardG, float backG)
        {
            float forward = min(CloudHg(cosTheta, forwardG), 4.0);
            float back = min(CloudHg(cosTheta, backG), 2.0);
            return (0.46 + (0.45 * forward)) + (0.25 * back);
        }

        // Soft vertical profile: rounded base / top so the deck does not read as a stack of cotton balls cut
        // off by flat planes. The top fades over a thicker band than the base so a deck seen from above melts
        // into translucent wisps instead of ending in a solid wall.
        float CloudHeightProfile(float h, float type)
        {
            return smoothstep(0.0, 0.18, h) * smoothstep(1.0, 0.66, h) * mix(1.0, 0.62, type);
        }

        // Weather-map coverage -> cloud-area mapping. The shape volume is rank-normalised (uniform 0..1), so the
        // coverage value acts as the covered area fraction; c^2.5 keeps only the stronger weather systems cloudy
        // (sparse cumulus fields with open sky, connected sheets only over the near-1 coverage cores).
        float CloudEffectiveCoverage(float rawCoverage)
        {
            float c = saturate(rawCoverage);
            return c * c * sqrt(c);
        }

        // Deterministic 3-D value noise on the unit sphere (quintic interpolation, no texture). The analytic far
        // deck uses this instead of the 3D noise volume: at orbital footprints the volume's mip chain is only
        // 4–8 voxels across the 32 km tile, so sampling it near one voxel per pixel produced a visible diamond
        // dot lattice on the translucent cloud edges. Analytic noise evaluates exactly per pixel and fades its
        // octaves out before they alias.
        float CloudHash(vec3 p)
        {
            p = fract(p * 0.1031);
            p += dot(p, p.yzx + 33.33);
            return fract((p.x + p.y) * p.z);
        }

        float CloudValueNoise(vec3 x)
        {
            vec3 i = floor(x);
            vec3 f = fract(x);
            vec3 u = f * f * f * (f * ((f * 6.0) - 15.0) + 10.0);
            float c000 = CloudHash(i);
            float c100 = CloudHash(i + vec3(1.0, 0.0, 0.0));
            float c010 = CloudHash(i + vec3(0.0, 1.0, 0.0));
            float c110 = CloudHash(i + vec3(1.0, 1.0, 0.0));
            float c001 = CloudHash(i + vec3(0.0, 0.0, 1.0));
            float c101 = CloudHash(i + vec3(1.0, 0.0, 1.0));
            float c011 = CloudHash(i + vec3(0.0, 1.0, 1.0));
            float c111 = CloudHash(i + vec3(1.0, 1.0, 1.0));
            return mix(
                mix(mix(c000, c100, u.x), mix(c010, c110, u.x), u.y),
                mix(mix(c001, c101, u.x), mix(c011, c111, u.x), u.y),
                u.z
            );
        }

        // Smooth shape field for the far deck: four low-frequency sphere octaves (cell = R / f metres), each
        // faded out once a cell falls below ~2 pixels of the current footprint. Returns 0..1 around 0.5.
        float CloudDeckNoise(vec3 dir, vec3 evolveOffset, float footprint, float R)
        {
            float sum = 0.0;
            float total = 0.0;
            float w;
            w = 0.50 * smoothstep(2.0, 4.5, (R / 9.0) / max(footprint, 1.0));
            sum += w * CloudValueNoise((dir * 9.0) + evolveOffset + vec3(13.7, 7.3, 29.1));
            total += w;
            w = 0.26 * smoothstep(2.0, 4.5, (R / 21.0) / max(footprint, 1.0));
            sum += w * CloudValueNoise((dir * 21.0) + evolveOffset + vec3(31.4, 2.9, 11.3));
            total += w;
            w = 0.15 * smoothstep(2.0, 4.5, (R / 46.0) / max(footprint, 1.0));
            sum += w * CloudValueNoise((dir * 46.0) + evolveOffset + vec3(5.2, 41.7, 3.8));
            total += w;
            w = 0.09 * smoothstep(2.0, 4.5, (R / 98.0) / max(footprint, 1.0));
            sum += w * CloudValueNoise((dir * 98.0) + evolveOffset + vec3(23.6, 17.4, 47.2));
            total += w;
            float n = total > 1.0e-4 ? sum / total : 0.5;
            return saturate(((n - 0.5) * 1.9) + 0.5);
        }

        // High-frequency fibrous fringe for the translucent rim of the far deck: two anisotropic value-noise
        // octaves stretched along a local tangent axis (so variation along the strand is ~3.5x slower than
        // across it and the pattern reads as filaments, not blobs). Each octave fades out before its cell
        // drops under ~2 pixels of the current footprint. Returns 0..1 around 0.5.
        float CloudDeckFringe(vec3 dir, vec3 evolveOffset, float footprint, float R)
        {
            vec3 refA = abs(dir.y) > 0.85 ? vec3(1.0, 0.0, 0.0) : vec3(0.21, 1.0, 0.13);
            vec3 axisA = normalize(cross(dir, refA));
            vec3 dA = dir - (axisA * (0.78 * dot(dir, axisA)));
            vec3 refB = abs(dir.y) > 0.85 ? vec3(0.0, 0.0, 1.0) : vec3(-0.6, 0.25, 1.0);
            vec3 axisB = normalize(cross(dir, refB));
            vec3 dB = dir - (axisB * (0.74 * dot(dir, axisB)));
            float sum = 0.0;
            float total = 0.0;
            float w;
            w = 0.52 * smoothstep(1.2, 2.6, (R / 80.0) / max(footprint, 1.0));
            sum += w * CloudValueNoise((dA * 80.0) + (evolveOffset * 1.7) + vec3(9.1, 17.3, 3.7));
            total += w;
            w = 0.48 * smoothstep(1.2, 2.6, (R / 170.0) / max(footprint, 1.0));
            sum += w * CloudValueNoise((dB * 170.0) + (evolveOffset * 2.3) + vec3(27.4, 5.9, 41.2));
            total += w;
            return total > 1.0e-4 ? sum / total : 0.5;
        }

        // Density (0..1) of one sample. qBody is the body-fixed position relative to the planet centre (metres);
        // bodyDir = normalize(qBody); the radial scroll phases add time evolution along the local vertical.
        float CloudSampleDensity(
            CloudVolumeGpu vol,
            vec3 qBody,
            vec3 bodyDir,
            float h,
            vec4 weather,
            float coverage,
            float lodShape,
            float lodDetail
        )
        {
            vec3 uvwRaw = (qBody / vol.tiling.x) + vol.offsets.xyz + (bodyDir * vol.evolution.x);
            vec3 uvw = CLOUD_NOISE_ROT * uvwRaw;
            float shape = textureLod(cloudShapeNoise, uvw, lodShape).r;
        #if CLOUD_ANTI_TILE
            // Second, independently ROTATED AND rescaled (0.61x, so a ~52 km period) lookup always mixed into
            // the field: the two incommensurate lattices beat against each other and break the 32 km tile
            // repetition (regular rows/columns of identical puffs seen from altitude). Mixing two uniform
            // fields narrows the distribution, so the result is re-spread around 0.5 to keep the coverage-as-
            // threshold area semantics.
            vec3 uvwAlt = (CLOUD_NOISE_ROT_ALT * (uvwRaw * 0.61)) + vec3(0.17, 0.43, 0.71);
            float shapeAlt = textureLod(cloudShapeNoise, uvwAlt, lodShape).r;
            shape = saturate(0.5 + ((mix(shape, shapeAlt, 0.42) - 0.5) * 1.4));
        #endif
            float coverH = pow(max(coverage, 1.0e-3), mix(1.0, 0.55, vol.weather.w * weather.b * h));
        #if CLOUD_DETAIL
            // Downy / feathered rims: evaluate fibrous strand noise FIRST and add it to the shape field before
            // thresholding, so the coverage contour itself turns into feathery wisps wherever the cloud is near
            // its boundary (the perturbation only matters inside raw ∈ (0,1); the solid core, where raw
            // saturates at 1, is untouched). Detail volume channels in one fetch: R = rounded billows, B = wispy
            // fBm, G = higher-frequency billows whose ridged transform (1−|2g−1|) draws a thin fibre network.
            // The fibre lookup is ISOTROPIC (a second offset fetch): an earlier version stretched it ~3x along
            // the local horizontal axis, which turned every cloud rim into stacked horizontal bars looking up
            // at the sky (user report "一条一条的横线"). Isotropic ridged fibres give downy fluff without a
            // preferred screen axis.
            vec3 uvwDetailRaw = (qBody / vol.tiling.y) + vol.offsets2.xyz + (bodyDir * vol.evolution.y);
            vec3 uvwDetail = CLOUD_NOISE_ROT_DETAIL * uvwDetailRaw;
            vec3 uvwFibre = (uvwDetail * 0.83) + vec3(0.41, 0.27, 0.63);
            vec4 detail = textureLod(cloudDetailNoise, uvwDetail, lodDetail);
            vec4 fibres = textureLod(cloudDetailNoise, uvwFibre, lodDetail);
            float strandHigh = 1.0 - abs((2.0 * fibres.g) - 1.0);
            float strandLow = 1.0 - abs((2.0 * fibres.r) - 1.0);
            // The ridge transform 1-|2g-1| is folded at g=0.5, so box-filtered coarse mips drift upwards:
            // the mean strandHigh is 0.610 at the 100 m level but 0.671 / 0.719 / 0.716 / 0.714 at the next
            // four mips (probed from GenerateDetailMips). With a fixed 0.68 baseline the fibre term therefore
            // gains ~+0.05 shape at distance -> far clouds got denser / more opaque / brighter than near ones
            // (user report "远处的云层总是比近处的亮"). Raise the baseline with the sampled mip level so the
            // fibre field stays zero-mean at every lod (near look unchanged, far loses the extra density).
            float strandBaseline = clamp(
                0.68 + (0.0675 * lodDetail) - (0.0065 * lodDetail * lodDetail), 0.68, 0.79
            );
            float fibre = ((strandHigh - strandBaseline) * 0.95) + ((strandLow - 0.68) * 0.55) + ((detail.b - 0.5) * 0.90);
            shape = saturate(shape + (fibre * 0.50 * coverH));
        #endif
            float raw = saturate((shape - (1.0 - coverH)) / max(coverH, 1.0e-3));
            // Soft density ramp (zero slope at both ends): feathered cloud boundaries instead of crisp lumps.
            float base = raw * raw * (3.0 - 2.0 * raw) * CloudHeightProfile(h, weather.g);
            if (base <= 0.02)
                return 0.0;
        #if CLOUD_DETAIL
            // Keep the soft translucent skirt: thin the low-density fringe further with the rounded billows,
            // fading out inside the thick core.
            float rim = saturate(vol.weather.z * 1.55 * mix(0.30, 1.0, h) * (1.0 - smoothstep(0.08, 0.60, base)));
            float softSkirt = 1.0 - (rim * 0.60 * (1.0 - detail.r));
            return saturate(base * softSkirt);
        #else
            return base;
        #endif
        }

        // Ambient tint pulled towards neutral white: shaded cloud is lit by multiply-scattered daylight, which is
        // nearly white — a bluish grey tint made every non-sunlit part read as dirty grey.
        vec3 CloudAmbientTint(vec4 ambient)
        {
            return mix(ambient.rgb, vec3(1.0), 0.45);
        }

        // ── Analytic far / map representation: one sample of the deck's 3D density at mid-height ──
        // Returns premultiplied colour + alpha, already scaled by <weight> (= fade).
        vec4 CloudAnalytic(
            CloudVolumeGpu vol,
            int weatherIndex,
            vec3 viewDir,
            vec3 viewDirBody,
            vec3 sunDir,
            vec3 sunDirBody,
            vec3 planetUp,
            vec3 q0,
            vec3 centerDir,
            float bRay,
            float a0,
            float R,
            float bottom,
            float top,
            float bodyRot,
            float occluderRadius,
            float sceneDist,
            vec3 sunRadiance,
            float densityScale,
            float pixelAngle,
            float weatherTexel,
            vec2 wOffset,
            float weight
        )
        {
            float midAlt = 0.5 * (bottom + top);
            float cMid = (a0 - midAlt) * ((2.0 * R) + a0 + midAlt);
            float discMid = (bRay * bRay) - cMid;
            if (discMid <= 0.0)
                return vec4(0.0);
            float tHit = bRay - sqrt(discMid);
            if (tHit <= 0.0)
                return vec4(0.0);

            // Foreground occlusion in every view (the full-screen pass has no depth attachment): hide the deck
            // where the opaque scene is dramatically closer than the deck hit — a ship or camera-adjacent
            // geometry in front of the layer. Never compare sceneDist against the analytic hit within a tight
            // tolerance: sceneDist is rebuilt from the depth through the float32 invViewProj, whose condition
            // number is far/near (~1e7): at planetary distances (map view, high orbit) the reconstruction
            // carries kilometre-scale noise per pixel, and the rendered body sphere (R * 1.002) sits ABOVE the
            // deck mid-plane so near the limb it legitimately hits first. A tight comparison flipped per pixel
            // and shredded the analytic deck into vertical bars / horizontal dashes wherever alpha was partial.
            // A relative margin (2 %) is far above that noise and still hides anything really in front (a ship
            // at 30+ km altitude orbits ~60 m from the camera, while the deck sits tens of kilometres away).
            if (sceneDist < tHit - max(2000.0, tHit * 0.02))
                return vec4(0.0);

            vec3 pHitRender = viewDir * tHit; // camera-relative render position of the deck hit
            vec3 qBody = CloudToBody(pHitRender - q0, bodyRot); // planet centre -> deck mid point, body frame
            vec3 hitNormal = normalize(qBody);
            vec2 wuv = CloudEquirect(hitNormal) + wOffset;
            float graze = abs(dot(hitNormal, viewDirBody));
            float cosLat = sqrt(max(1.0 - (hitNormal.y * hitNormal.y), 0.0));
            // Weather lod accounts for the 1 / graze limb stretch, the cos(latitude) texel shrink and a bias.
            float lodWeather = CloudWeatherLod(tHit, graze, cosLat, pixelAngle, weatherTexel);
            vec4 weather = textureLod(materialTextures[weatherIndex], wuv, lodWeather);
            float coverage = CloudEffectiveCoverage(saturate(weather.r * vol.weather.y));
            if (coverage < CLOUD_GATE)
                return vec4(0.0);

            // Soft far deck: the weather coverage owns the large-scale systems; a smooth analytic noise field
            // (evaluated per pixel, no texture mip lattice) perturbs the local threshold, so outlines get
            // billowy edges and internal thick/thin structure with feathered semi-transparent fringes. Wide
            // smoothstep + a mild cap keep the deck airy instead of a solid wall.
            float footprint = max(tHit * pixelAngle, 1.0) / max(graze, 0.05);
            vec3 evolve = (vec3(cos(CLOUD_TWO_PI * vol.evolution.x), sin(CLOUD_TWO_PI * vol.evolution.x), 0.0) * 0.6)
                + (vec3(0.0, cos(CLOUD_TWO_PI * vol.evolution.y), sin(CLOUD_TWO_PI * vol.evolution.y)) * 0.25);
            float shape = CloudDeckNoise(hitNormal, evolve, footprint, R);
            float deckCoverage = coverage * mix(0.42, 1.45, shape);
            float limb = smoothstep(0.03, 0.30, graze);
            // Translucent fringe: perturb the wide smoothstep with the anisotropic fibrous noise, strongest in
            // the half-transparent band (band = 4·a·(1−a)) and zero in the solid core / clear sky, so the cloud
            // outline breaks up into downy strands instead of a smooth soap-bubble contour.
            float soft = smoothstep(0.18, 0.88, deckCoverage);
            float fringe = CloudDeckFringe(hitNormal, evolve, footprint, R);
            float feathered = saturate(soft + ((fringe - 0.5) * 1.15 * 4.0 * soft * (1.0 - soft)));
            float alpha = min(feathered * limb * weight, 0.92);
            if (alpha <= 0.0005)
                return vec4(0.0);

            float sunDot = dot(hitNormal, sunDirBody);
            float night = smoothstep(-0.06, 0.06, sunDot);
            float eclipse = CloudEclipse(pHitRender, sunDir);
            float daylight = night * eclipse;
            vec3 sunLit = sunRadiance * daylight * (0.35 + (0.60 * max(sunDot, 0.0))) * CLOUD_LIGHT_SCALE;
            // Daytime sky-light fill is strong and near-white (see CloudAmbientTint); at night it drops to a
            // faint silhouette term so the dark side of the planet does not glow with bright clouds.
            vec3 ambient = (CloudAmbientTint(vol.ambient) * (0.06 + (0.36 * daylight))) + frame.ambient.rgb;
            vec3 color = vol.albedo.rgb * (sunLit + ambient);

            vec3 airT;
            vec3 airIn = SkyAtmosphereScattering(
                viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tHit, airT
            );
            return vec4(((color * airT) + airIn) * alpha, alpha);
        }

        // ── Volumetric representation: shell intersection + ray march ──
        // Returns premultiplied colour + alpha, already scaled by <weight> (= 1 - fade).
        vec4 CloudVolumetric(
            CloudVolumeGpu vol,
            int weatherIndex,
            vec3 viewDir,
            vec3 sunDir,
            vec3 sunDirBody,
            vec3 planetUp,
            vec3 q0,
            float bRay,
            float a0,
            float R,
            float bottom,
            float top,
            float thickness,
            float bodyRot,
            float sceneDist,
            vec3 sunRadiance,
            float densityScale,
            float pixelAngle,
            float weatherTexel,
            vec2 wOffset,
            float weight
        )
        {
            vec3 viewDirBody = CloudToBody(viewDir, bodyRot);
            float cOuter = (a0 - top) * ((2.0 * R) + a0 + top);
            float discOuter = (bRay * bRay) - cOuter;
            if (discOuter <= 0.0)
                return vec4(0.0);
            float sqrtOuter = sqrt(discOuter);
            float tExit = bRay + sqrtOuter;
            float tEntry = max(bRay - sqrtOuter, 0.0);
            if (tExit <= 0.0)
                return vec4(0.0);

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

            // Foreground occlusion with the same generous relative margin as the analytic path: sceneDist
            // carries kilometre-scale float32 unprojection noise at planetary distances, so only geometry
            // dramatically in front of the shell entry (ship, nearby terrain) may cut the whole column.
            if (sceneDist < tEntry - max(2000.0, tEntry * 0.02))
                return vec4(0.0);
            // March the shell segment [tEntry, tEnd] with exponential steps so N steps sum exactly to the segment.
            // The x (mode) field no longer switches between the two representations: both are evaluated and
            // weighted by fade so the orbital -> atmospheric transition is a continuous dissolve.
            // Only clamp the exit to the opaque scene when it is clearly closer than the shell exit (terrain
            // / ship inside the layer); a noisy sceneDist sitting a few km around the planet surface must not
            // slice a chunk out of the column.
            float tEnd = tExit;
            if (sceneDist < tExit - max(2000.0, tExit * 0.02))
                tEnd = max(sceneDist, tEntry);
            if (tEnd <= tEntry + 1.0)
                return vec4(0.0);

            // Entry coverage gate: a clear column costs one weather fetch and leaves the background untouched.
            {
                vec3 qGate = (viewDir * min(tEntry + 1.0, tEnd)) - q0;
                vec3 dirGate = normalize(CloudToBody(qGate, bodyRot));
                vec2 uvGate = CloudEquirect(dirGate) + wOffset;
                float cosLatGate = sqrt(max(1.0 - (dirGate.y * dirGate.y), 0.0));
                float grazeGate = abs(dot(dirGate, viewDirBody));
                float lodGate = CloudWeatherLod(max(tEntry, 1.0), grazeGate, cosLatGate, pixelAngle, weatherTexel);
                float covGate = CloudEffectiveCoverage(
                    textureLod(materialTextures[weatherIndex], uvGate, lodGate).r * vol.weather.y);
                if (covGate < CLOUD_GATE)
                    return vec4(0.0);
            }

            float shapeTexel = max(vol.tiling.x / 64.0, 0.5);
            float detailTexel = max(vol.tiling.y / 32.0, 0.25);
            // Sun light march length: 0.15 x thickness (~800 m) only grazed the layers next to the sample, so a
            // sample in the shaded lower half still saw beer ~0.5 and the cloud underside was as bright as its
            // sunlit top (user saw the deck as lit from below: "下面亮上面暗"). 0.45 x thickness lets the march
            // bury a sample under the cloud above it (beer -> ~0.03 inside a thick core) while the top layer
            // still exits the column immediately and stays fully sunlit.
            float lightStep = (0.45 * thickness) / float(CLOUD_LIGHT_STEPS);

            float jitter = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));

            // Step distribution over the whole shell segment [tEntry, tEnd]: exponential stretch so the first step
            // is fine and the last one is ~e^3 = 20x larger while the N steps sum exactly to the segment length.
            // Near clouds keep fine detail; grazing / horizon columns are covered all the way to the cloud top
            // (their footprint picks a coarser noise mip, so the big far steps stay smooth instead of blocky).
            float path = tEnd - tEntry;
            float spanExp = exp(CLOUD_STEP_SPREAD) - 1.0;
            float stepRatio = exp(CLOUD_STEP_SPREAD / float(CLOUD_MAX_STEPS));
            float stepScale = path / spanExp;
            float e = 1.0;
            float t = tEntry;
            vec3 scattered = vec3(0.0);
            float transmittance = 1.0;

            for (int i = 0; i < CLOUD_MAX_STEPS && t < tEnd && transmittance > 0.02; i++)
            {
                float dt = min(stepScale * e * (stepRatio - 1.0), tEnd - t);
                e *= stepRatio;
                // Stochastic position INSIDE the step, proportional to its own dt (interleaved-gradient jitter
                // differs per pixel). The old code only jittered the first step's absolute offset (< first dt,
                // tens of metres) while the tail steps at grazing / horizon rays are kilometres long: those
                // landed on the same relative depth for every screen row, so a distant cloud bank seen nearly
                // edge-on broke into coherent horizontal scanlines. Jittering every step by jitter·dt decorrelates
                // the far steps into fine grain that the half-res upsample averages out.
                float ts = t + (dt * jitter);
                vec3 pRender = viewDir * ts; // camera-relative position (eclipse / fog distances)
                vec3 qBody = CloudToBody(pRender - q0, bodyRot); // planet centre -> sample, body-fixed frame

                // Stable altitude: |P - C|² = d² - 2 bRay t + t²; altitude = (|P - C|² - R²) / (|P - C| + R).
                // Never write length(P - C) - R: at planet radius that cancels to 0.25 m steps in float32.
                float num = (a0 * ((2.0 * R) + a0)) - (2.0 * bRay * ts) + (ts * ts);
                float den = sqrt(max(num + (R * R), 0.0)) + R;
                float altitude = num / max(den, 1.0);
                float h = (altitude - bottom) / thickness;

                if (h > 0.0 && h < 1.0)
                {
                    vec3 bodyDir = normalize(qBody);
                    vec2 wuv = CloudEquirect(bodyDir) + wOffset;
                    float cosLat = sqrt(max(1.0 - (bodyDir.y * bodyDir.y), 0.0));
                    float grazeSample = abs(dot(bodyDir, viewDirBody));
                    float lodWeather = CloudWeatherLod(max(ts, 1.0), grazeSample, cosLat, pixelAngle, weatherTexel);
                    vec4 weather = textureLod(materialTextures[weatherIndex], wuv, lodWeather);
                    float coverage = CloudEffectiveCoverage(saturate(weather.r * vol.weather.y));

                    if (coverage >= CLOUD_GATE)
                    {
                        float footprint = max(dt, ts * pixelAngle);
                        // Footprint-matched mip (every level is rank-normalised, so contrast survives). The detail
                        // volume is biased coarser (1.6x footprint) so its ~400 m billows do not turn the cloud
                        // rims into gravel / dotted speckle at cruise altitude.
                        float lodShape = clamp(log2(max(footprint / shapeTexel, 1.0e-4)), 0.0, 5.0);
                        float lodDetail = clamp(log2(max((footprint * 1.6) / detailTexel, 1.0e-4)), 0.0, 4.0);
                        float density = CloudSampleDensity(vol, qBody, bodyDir, h, weather, coverage, lodShape, lodDetail);

                        if (density > 0.01)
                        {
                            float sigma = density * vol.albedo.w;

                            // Short sun light march: shape noise only, reusing the local coverage (within ~600 m
                            // the weather column barely moves), with the local planar height slope.
                            float tauSun = 0.0;
                            float localUp = dot(bodyDir, sunDirBody);
                            for (int k = 1; k <= CLOUD_LIGHT_STEPS; k++)
                            {
                                float ks = float(k) * lightStep;
                                vec3 qLight = qBody + (sunDirBody * ks);
                                float hLight = h + ((localUp * ks) / thickness);
                                if (hLight > 0.0 && hLight < 1.0)
                                {
                                    vec3 dirLight = normalize(qLight);
                                    vec3 uvwLightRaw = (qLight / vol.tiling.x) + vol.offsets.xyz + (dirLight * vol.evolution.x);
                                    vec3 uvwLight = CLOUD_NOISE_ROT * uvwLightRaw;
                                    float shapeLight = textureLod(cloudShapeNoise, uvwLight, lodShape).r;
                                    float coverLight = pow(max(coverage, 1.0e-3), mix(1.0, 0.55, vol.weather.w * weather.b * hLight));
                                    float rawLight = saturate((shapeLight - (1.0 - coverLight)) / max(coverLight, 1.0e-3));
                                    float baseLight = rawLight * rawLight * (3.0 - 2.0 * rawLight)
                                        * CloudHeightProfile(hLight, weather.g);
                                    tauSun += baseLight * vol.albedo.w * lightStep;
                                }
                            }

                            float beer = exp(-tauSun);
                            // Multiple-scattering approximation: more weight in the wide lobes keeps sunlit cloud tops
                            // bright and lifts shadowed parts out of flat grey.
                            float multi = (0.55 * beer) + (0.38 * exp(-tauSun * 0.5)) + (0.26 * exp(-tauSun * 0.22));
                            // Powder only trims the single-scattering term of dense cores; at 0.65 it crushed the
                            // thin top fade (density low -> 1 - exp(-2 density) ~ 0) so the sunlit crown turned
                            // grey while the dense interior stayed bright beneath it. A light 0.2 trim keeps a
                            // little grain without darkening the cloud tops.
                            float powder = mix(1.0, 1.0 - exp(-2.0 * density), 0.20);
                            float cosTheta = dot(viewDir, sunDir);
                            float phase = CloudPhase(cosTheta, vol.tiling.z, vol.tiling.w);
                            float eclipse = CloudEclipse(pRender, sunDir);
                            float night = smoothstep(-0.06, 0.06, dot(bodyDir, sunDirBody));
                            float daylight = night * eclipse;

                            vec3 sunLight = sunRadiance * daylight * phase
                                * ((beer * powder) + (vol.ambient.w * multi * 1.25)) * CLOUD_LIGHT_SCALE;
                            // Self-shadowing of the sky light: the underside of the deck only sees light scattered
                            // up from below, so it is clearly darker than the sunlit top (0.72 -> 1.0 was too flat).
                            float ao = mix(0.42, 1.0, smoothstep(0.0, 0.70, h)) * (1.0 - (0.10 * density));
                            vec3 ambient = ((CloudAmbientTint(vol.ambient) * (0.06 + (0.36 * daylight))) + frame.ambient.rgb) * ao;
                            vec3 sampleLight = (sunLight + ambient) * vol.albedo.rgb;

                            scattered += transmittance * sampleLight * sigma * dt;
                            transmittance *= exp(-sigma * dt);
                        }
                    }
                }

                t += dt;
            }

            // Premultiplied composite: the cloud's own light is attenuated by the air in front of it, and the air's
            // in-scattered radiance fills the alpha-covered pixel, so distant clouds dissolve into the horizon haze
            // instead of turning into dark / brown silhouettes near the ground.
            vec3 airT;
            vec3 airIn = SkyAtmosphereScattering(
                viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tEntry, airT
            );
            float alpha = (1.0 - transmittance) * weight;
            // Grazing-angle limb fade (the volumetric counterpart of CloudAnalytic's `limb`): near-horizontal
            // rays run for hundreds of kilometres through the cloud shell with km-scale march steps, so the
            // first sunlit upper-layer sample saturates the transmittance and the whole horizon-adjacent deck
            // turns into a flat white band that is clearly brighter than the clouds near the camera (user
            // report: horizon clouds obviously brighter, no gradual distance falloff). Fading coverage by the
            // incidence cosine at the shell entry dissolves those grazing clouds into the horizon sky with a
            // smooth gradient instead of letting them glow; steep near-camera rays keep limbFade = 1.
            vec3 qEntry = CloudToBody((viewDir * tEntry) - q0, bodyRot);
            float grazeEntry = abs(dot(normalize(qEntry), viewDirBody));
            float limbFade = smoothstep(0.02, 0.14, grazeEntry);
            return vec4((((scattered * airT) * weight) + (airIn * alpha)), alpha) * limbFade;
        }

        void main()
        {
            outColor = vec4(0.0);

            float tanHalfFov = frame.cameraForward.w;
            float aspect = frame.cameraRight.w;
            vec3 viewDir = normalize(
                frame.cameraForward.xyz
                + (frame.cameraRight.xyz * (vNdc.x * tanHalfFov * aspect))
                + (frame.cameraUp.xyz * (-vNdc.y * tanHalfFov))
            );

            int volumeIndex = int(cp.params.x + 0.5);
            if (volumeIndex < 0 || volumeIndex >= 4)
                return;
            CloudVolumeGpu vol = cloudStore.volumes[volumeIndex];

            int weatherIndex = int(vol.weather.x + 0.5);
            if (weatherIndex < 0 || vol.weather.y <= 0.0)
                return;

            float R = vol.centerRadius.w;
            float a0 = vol.upAltitude.w;
            float bottom = vol.rotationOccluder.z;
            float top = vol.rotationOccluder.w;
            if (top <= bottom || R <= 1.0)
                return;
            float thickness = top - bottom;
            float bodyRot = vol.rotationOccluder.x;
            float occluderRadius = vol.rotationOccluder.y;
            float fade = clamp(vol.march.w, 0.0, 1.0);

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

            // Angular size of one cloud-pass pixel. This target is rendered at HALF resolution (see
            // RecordCloudPass), so a cloud pixel spans two full-resolution pixels: fold the factor of 2 into
            // pixelAngle here or every footprint/LOD below is one mip too sharp (under-filtered limbs and
            // aliasing stripes along the planet edge).
            float pixelAngle = (4.0 * tanHalfFov * frame.postParams.z) / (1.0 + (tanHalfFov * tanHalfFov));

            vec3 q0 = centerDir * (R + a0); // camera -> planet centre
            float u = dot(viewDir, centerDir);
            float d = R + a0;
            float bRay = d * u; // dot(viewDir, q0): ray / sphere quadratic is t^2 - 2 bRay t + c = 0

            // Camera-view cull before touching scene depth or the weather map: when the eye is above the cloud
            // top the deck is a finite spherical shell, and any ray that misses the outer shell sphere (empty
            // sky / deep space behind or beside the camera) has no cloud to march. Rays that do hit are still
            // occlusion-culled per pixel by the opaque depth test inside CloudVolumetric / CloudAnalytic.
            if (a0 >= top)
            {
                float cOuterCull = (a0 - top) * ((2.0 * R) + a0 + top);
                float discCull = (bRay * bRay) - cOuterCull;
                if (discCull <= 0.0 || (bRay + sqrt(discCull)) <= 0.0)
                    return;
            }

            float rawDepth = CloudSceneDepth(vNdc);
            float sceneDist = CloudSceneDistance(vNdc, rawDepth);

            vec2 wOffset = vec2(vol.offsets.w, vol.offsets2.w);

            int weatherWidth = max(textureSize(materialTextures[weatherIndex], 0).x, 1);
            float weatherTexel = (CLOUD_TWO_PI * R) / float(weatherWidth);

            vec3 sunDirBody = CloudToBody(sunDir, bodyRot);
            vec3 viewDirBody = CloudToBody(viewDir, bodyRot);

            // True cross-dissolve between the two representations: the volumetric march is weighted by (1 - fade)
            // and the analytic deck by fade, both evaluated in the transition band. The map view (fade = 1) pays
            // for the analytic path only; the atmosphere (fade = 0) pays for the march only.
            vec4 accumulated = vec4(0.0);
            if (fade > 0.001)
            {
                accumulated += CloudAnalytic(
                    vol, weatherIndex, viewDir, viewDirBody, sunDir, sunDirBody, planetUp, q0, centerDir, bRay,
                    a0, R, bottom, top, bodyRot, occluderRadius, sceneDist, sunRadiance, densityScale, pixelAngle,
                    weatherTexel, wOffset, fade
                );
            }
            if (fade < 0.999)
            {
                accumulated += CloudVolumetric(
                    vol, weatherIndex, viewDir, sunDir, sunDirBody, planetUp, q0, bRay, a0, R, bottom, top,
                    thickness, bodyRot, sceneDist, sunRadiance, densityScale, pixelAngle, weatherTexel, wOffset,
                    1.0 - fade
                );
            }

            outColor = accumulated;
        }
        """;

    /// <summary>
    ///     Builds the cloud pass fragment shader: depth-sampler variant for MSAA and a reduced budget for the
    ///     low quality tier (step count, step lengths, light steps, gate threshold, detail erosion, anti-tiling).
    /// </summary>
    public static string CloudFragment(bool multisampledDepth, bool lowQuality)
    {
        string defines = multisampledDepth ? "\n#define MSAA_DEPTH 1" : "\n#define MSAA_DEPTH 0";
        defines += lowQuality
            ? "\n#define CLOUD_LOW 1\n"
              + "#define CLOUD_MAX_STEPS 24\n"
              + "#define CLOUD_LIGHT_STEPS 2\n"
              + "#define CLOUD_GATE 0.06\n"
              + "#define CLOUD_DETAIL 0\n"
              + "#define CLOUD_ANTI_TILE 0\n"
              + "#define SKY_VIEW_STEPS 4"
            : "\n#define CLOUD_LOW 0\n"
              + "#define CLOUD_MAX_STEPS 56\n"
              + "#define CLOUD_LIGHT_STEPS 4\n"
              + "#define CLOUD_GATE 0.02\n"
              + "#define CLOUD_DETAIL 1\n"
              + "#define CLOUD_ANTI_TILE 1\n"
              + "#define SKY_VIEW_STEPS 8";
        string prelude = SkyPrelude.Replace("#version 450", "#version 450" + defines);
        return string.Join(
            Environment.NewLine + Environment.NewLine,
            prelude,
            CloudFragmentHead,
            FrameBlock,
            CloudFragmentBody
        );
    }

    /// <summary>
    ///     Composite stage: upsamples the half-resolution premultiplied cloud buffer over the working HDR target
    ///     with the same premultiplied blend state as the sea pass (bilinear fetch, depth-blind).
    /// </summary>
    public static readonly string CloudCompositeFragment = """
        #version 450

        layout(location = 0) in vec2 vNdc;
        layout(location = 0) out vec4 outColor;

        layout(set = 0, binding = 22) uniform sampler2D cloudMap;

        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;
            outColor = textureLod(cloudMap, uv, 0.0);
        }
        """;
}
