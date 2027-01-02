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
        // Distance along the view ray to the first dense cloud sample, encoded as distance / 16 (65000 = no
        // cloud; RGBA16F target blended with MIN). The composite pass uses it to cut the cloud against the
        // full-resolution opaque silhouette per half-res texel.
        layout(location = 1) out float outCloudDist;

        layout(set = 0, binding = 2) uniform sampler2D materialTextures[128];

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
        // Adaptive march (see CloudVolumetric): starts at a very fine step (same near-camera sampling as the old
        // exponential march, so footprint/detail mip stay fine and cloud rims keep their soft fibrous look) and
        // grows geometrically - slowly in dense cloud, fast in clear air - across the 80-200 km shell chord.
        #if CLOUD_LOW
        const float CLOUD_STEP_START = 35.0;
        const float CLOUD_GROW_CLEAR = 1.55;
        const float CLOUD_GROW_CLOUD = 1.12;
        const float CLOUD_STEP_CLEAR_MAX = 12000.0;
        #else
        const float CLOUD_STEP_START = 20.0;
        const float CLOUD_GROW_CLEAR = 1.35;
        const float CLOUD_GROW_CLOUD = 1.08;
        const float CLOUD_STEP_CLEAR_MAX = 6000.0;
        #endif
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

        // Reversed-Z scene depth at full-res <pixel>; on multisampled scenes the nearest (largest) sample wins so
        // a foreground object covering any sample hides what is behind it.
        float CloudSampleDepth(ivec2 pixel)
        {
        #if MSAA_DEPTH
            return max(
                max(texelFetch(sceneDepth, pixel, 0).r, texelFetch(sceneDepth, pixel, 1).r),
                max(texelFetch(sceneDepth, pixel, 2).r, texelFetch(sceneDepth, pixel, 3).r)
            );
        #else
            return texelFetch(sceneDepth, pixel, 0).r;
        #endif
        }

        ivec2 CloudFullSize()
        {
        #if MSAA_DEPTH
            return textureSize(sceneDepth);
        #else
            return textureSize(sceneDepth, 0);
        #endif
        }

        // Distance from the eye along the pixel ray to the opaque scene; 1e30 when the ray is sky. Same
        // reconstruction as the ocean pass: never judge sky with a fixed reversed-Z epsilon.
        float CloudSceneDistance(vec2 ndc, float rawDepth)
        {
            if (rawDepth <= 0.0)
                return 1.0e30;
            vec4 world = frame.invViewProj * vec4(ndc, rawDepth, 1.0);
            vec3 worldPosition = world.xyz / world.w;
            return length(worldPosition - frame.cameraPosition.xyz);
        }

        // Scene distance for a half-resolution cloud pixel: the FARTHEST of the 2x2 full-res depth samples it
        // covers. Sampling one (or the nearest) corner culled the whole half-res texel as soon as any corner
        // touched a foreground silhouette; the bilinear composite then smeared that half-res hole over the
        // full-resolution object edge. Keeping the farthest sample keeps cloud up to the silhouette; the exact
        // full-res object edge is cut in CloudCompositeFragment from the stored cloud hit distance.
        float CloudFootprintSceneDistance(vec2 ndc)
        {
            vec2 uv = clamp((ndc * 0.5) + 0.5, vec2(0.0), vec2(1.0));
            ivec2 fullSize = CloudFullSize();
            ivec2 block = clamp(
                ivec2(floor((uv * vec2(fullSize)) - 0.5)),
                ivec2(0),
                max(fullSize - 2, ivec2(0))
            );
            float farthest = 0.0;
            for (int dy = 0; dy < 2; dy++)
            {
                for (int dx = 0; dx < 2; dx++)
                {
                    ivec2 pixel = clamp(block + ivec2(dx, dy), ivec2(0), fullSize - 1);
                    float rawDepth = CloudSampleDepth(pixel);
                    vec2 sampleNdc = (((vec2(pixel) + 0.5) / vec2(fullSize)) * 2.0) - 1.0;
                    farthest = max(farthest, CloudSceneDistance(sampleNdc, rawDepth));
                }
            }
            return farthest;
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

        // ── Aerial perspective in front of a cloud sample at distance <tCloud> ──
        // A grazing ray (ground observer looking at the horizon) crosses the whole dense lower atmosphere before
        // it reaches the deck: SkyAtmosphereScattering then returns the full horizon-sky radiance with
        // transmittance ~ 0. Adding that at full strength turned the cloud into the flat horizon colour — the
        // horizon glow appeared in front of the cloud deck and hid it down to a hard band above the terrain
        // horizon (user report: "地平线把云层挡住"). Cloud decks sit above the dense air, so cap the haze
        // fraction and floor the transmittance: distant clouds still fade into the horizon sky and keep a warm
        // tint, but remain visible in front of it instead of dissolving into a flat horizon-coloured band.
        const float CLOUD_HAZE_MAX = 0.65;
        const float CLOUD_AIR_TRANSMITTANCE_MIN = 0.35;

        vec3 CloudAerial(
            vec3 viewDir,
            vec3 sunDir,
            vec3 sunRadiance,
            vec3 planetUp,
            float R,
            float a0,
            float densityScale,
            float tCloud,
            out vec3 transmittance
        )
        {
            vec3 airT;
            vec3 airIn = SkyAtmosphereScattering(
                viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tCloud, airT
            );
            float airLum = dot(airT, vec3(0.2126, 0.7152, 0.0722));
            float rawHaze = clamp(1.0 - airLum, 0.0, 1.0);
            float haze = min(rawHaze, CLOUD_HAZE_MAX);
            // Keep the transmittance tint but cap its opacity with the haze fraction (1 - haze); with no cap
            // this is exactly airT, so every non-grazing view keeps the stock aerial perspective.
            transmittance = airT * ((1.0 - haze) / max(airLum, 1.0e-4));
            return airIn * (rawHaze > 1.0e-4 ? haze / rawHaze : 0.0);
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
            float weight,
            out float cloudDist
        )
        {
            cloudDist = 0.0;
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
            // geometry in front of the layer. Near views (camera below 200 km) use a tight metre-scale margin
            // like the ocean pass; orbital / map views keep the wide relative margin because sceneDist is
            // rebuilt through the float32 invViewProj, whose reconstruction carries kilometre-scale noise at
            // planetary distances. A tight comparison flips per pixel and shreds the analytic deck into bars.
            float occludeMargin = a0 < 2.0e5 ? max(2.0, tHit * 0.003) : max(2000.0, tHit * 0.02);
            if (sceneDist < tHit - occludeMargin)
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
            cloudDist = tHit;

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
            vec3 airIn = CloudAerial(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tHit, airT);
            return vec4(((color * airT) + airIn) * alpha, alpha);
        }

        // Clips one in-shell ray segment [s0, s1] against the opaque scene distance (same two-tier relative
        // margins as the analytic path: tight near the surface, wide from orbit where the depth reconstruction
        // is noisy). Returns false when the whole segment is hidden behind terrain / the ship.
        bool ClipCloudSegment(inout float s0, inout float s1, float sceneDist, float a0)
        {
            if (s1 <= s0 + 1.0)
                return false;
            float startMargin = a0 < 2.0e5 ? max(2.0, s0 * 0.003) : max(2000.0, s0 * 0.02);
            if (sceneDist < s0 - startMargin)
                return false;
            float endMargin = a0 < 2.0e5 ? max(2.0, s1 * 0.003) : max(2000.0, s1 * 0.02);
            if (sceneDist < s1 - endMargin)
                s1 = max(sceneDist, s0);
            return s1 > s0 + 1.0;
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
            float weight,
            out float cloudDist
        )
        {
            cloudDist = 0.0;
            vec3 viewDirBody = CloudToBody(viewDir, bodyRot);
            float cOuter = (a0 - top) * ((2.0 * R) + a0 + top);
            float discOuter = (bRay * bRay) - cOuter;
            if (discOuter <= 0.0)
                return vec4(0.0);
            float sqrtOuter = sqrt(discOuter);
            float t0o = bRay - sqrtOuter;
            float t1o = bRay + sqrtOuter;
            if (t1o <= 0.0)
                return vec4(0.0);

            float cInner = (a0 - bottom) * ((2.0 * R) + a0 + bottom);
            float discInner = (bRay * bRay) - cInner;
            bool hitsInner = false;
            float t0i = 0.0;
            float t1i = 0.0;
            if (discInner > 0.0)
            {
                float sqrtInner = sqrt(discInner);
                t0i = bRay - sqrtInner;
                t1i = bRay + sqrtInner;
                hitsInner = true;
            }

            // Intersect the ray with the spherical shell. A ray can cross the deck in TWO disjoint stretches:
            // the slice around the camera and — when the eye is inside the deck (or above the top looking past
            // the limb) — a second far-side stretch where the ray re-enters the bottom of the shell near the
            // horizon. The old single-interval code cut an inside-deck ray at its near bottom exit (t0i), so
            // the moment the camera rose through the 1.2 km cloud base the horizon deck vanished: those clouds
            // live in the far [t1i, t1o] stretch. Both stretches are marched now (concatenated as one path).
            float segA0 = 0.0;
            float segA1 = 0.0;
            float segB0 = 0.0;
            float segB1 = 0.0;
            bool hasA = false;
            bool hasB = false;
            if (a0 < bottom)
            {
                // Eye below the cloud base (inside the inner sphere): enters the deck at t1i.
                if (!hitsInner || t1i <= 0.0)
                    return vec4(0.0);
                segA0 = t1i;
                segA1 = t1o;
                hasA = true;
            }
            else if (a0 <= top)
            {
                // Eye inside the deck: near slice (camera -> bottom exit) plus the far re-entry slice.
                if (hitsInner && t1i > 0.0)
                {
                    segA0 = 0.0;
                    segA1 = t0i;
                    segB0 = t1i;
                    segB1 = t1o;
                    hasA = true;
                    hasB = true;
                }
                else
                {
                    segA0 = 0.0;
                    segA1 = t1o;
                    hasA = true;
                }
            }
            else
            {
                // Eye above the cloud top: enters through the top at t0o; may dip below the base in between.
                segA0 = max(t0o, 0.0);
                if (hitsInner && t0i > segA0 && t1i > t0i)
                {
                    segA1 = t0i;
                    segB0 = t1i;
                    segB1 = t1o;
                    hasA = true;
                    hasB = true;
                }
                else
                {
                    segA1 = t1o;
                    hasA = true;
                }
            }

            if (hasA)
                hasA = ClipCloudSegment(segA0, segA1, sceneDist, a0);
            if (hasB)
                hasB = ClipCloudSegment(segB0, segB1, sceneDist, a0);
            if (!hasA && !hasB)
                return vec4(0.0);

            float path = (hasA ? (segA1 - segA0) : 0.0) + (hasB ? (segB1 - segB0) : 0.0);
            if (path <= 1.0)
                return vec4(0.0);
            float tEntry = hasA ? segA0 : segB0;

            // Entry coverage gate: a clear column costs one weather fetch and leaves the background untouched.
            // Only valid for a single stretch that starts at the cloud boundary with the eye OUTSIDE the shell.
            // With the eye inside the deck the segment starts at 0 and "start + 1 m" is the camera itself:
            // every pixel read the weather directly overhead, so the whole layer toggled together when the local
            // coverage crossed CLOUD_GATE and distant / horizon clouds were skipped whenever the sky overhead
            // was clear. Dual-stretch columns skip the gate too (the far side can be cloudy while the near
            // entry is clear) and let the per-step coverage test decide per sample.
            if (!hasB && (a0 < bottom || a0 > top) && tEntry > 1.0)
            {
                vec3 qGate = (viewDir * (tEntry + 1.0)) - q0;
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
            // Per-pixel dither inside each step: without it the fixed step lattice shows as concentric shells /
            // slices on clouds seen from the ground. Interleaved-gradient noise is used (near-blue low-discrepancy
            // and far smoother than white noise, which turns fine cloud edges into salt-and-pepper grain).
            float jitter = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));

            // Two stretches are marched in ray order (near slice -> far slice) with ONE shared adaptive step
            // counter and transmittance/scattered accumulator. The step starts very fine (CLOUD_STEP_START, 20 m
            // High / 35 m Low) and grows geometrically: slowly inside dense cloud (CLOUD_GROW_CLOUD, 1.08) so
            // near-camera clouds are integrated over tens-of-metres steps exactly like the old exponential march
            // (footprint and detail mip follow dt, preserving soft fibrous edges and keeping the per-pixel IG
            // dither offset tiny), fast in clear air / outside the shell (CLOUD_GROW_CLEAR, 1.35, up to 6 km)
            // so an 80-200 km grazing chord is still crossed within the budget, and slowly in thin cloud. Each
            // stretch restarts at a footprint-scale fine step (so the near slice is never starved by a long far
            // slice, unlike the old length-proportional split) and the step depends only on smooth local values
            // (no per-pixel rejection branch), so cloud edges do not crawl with camera motion.
            vec3 scattered = vec3(0.0);
            float transmittance = 1.0;
            int stepsLeft = CLOUD_MAX_STEPS;
            for (int seg = 0; seg < 2; seg++)
            {
                if (seg == 0 && !hasA)
                    continue;
                if (seg == 1 && !hasB)
                    continue;
                if (stepsLeft <= 0 || transmittance <= 0.02)
                    break;
                float s0 = seg == 0 ? segA0 : segB0;
                float s1 = seg == 0 ? segA1 : segB1;
                float segLen = s1 - s0;
                if (segLen <= 1.0)
                    continue;
                float tLocal = 0.0;
                float dt = max(CLOUD_STEP_START, (s0 + 1.0) * pixelAngle * 2.0);
                bool allowLookahead = true;
                for (int i = 0; i < CLOUD_MAX_STEPS && tLocal < segLen && stepsLeft > 0 && transmittance > 0.02; i++)
                {
                    stepsLeft--;
                    dt = min(dt, segLen - tLocal);
                    // Deterministic weather look-ahead only (no density, no per-pixel dither): a coarse clear-air
                    // step that would reach a cloud-bearing weather column is shrunk towards a cloud-scale step
                    // BEFORE it is integrated. Otherwise the coarse step's dithered sample lands inside cloud and
                    // one random density value decides the pixel (ordered stipple / crawling cloud rims). Weather
                    // coverage is a smooth ~30-100 km field, so neighbouring pixels make the same decision.
                    float cloudStep = max(60.0, (s0 + tLocal) * pixelAngle * 2.0);
                    for (int look = 0; allowLookahead && look < 4 && dt > cloudStep; look++)
                    {
                        float tp = s0 + tLocal + dt;
                        vec3 qp = CloudToBody((viewDir * tp) - q0, bodyRot);
                        float numP = (a0 * ((2.0 * R) + a0)) - (2.0 * bRay * tp) + (tp * tp);
                        float altP = numP / max(sqrt(max(numP + (R * R), 0.0)) + R, 1.0);
                        float hP = (altP - bottom) / thickness;
                        if (hP <= 0.0 || hP >= 1.0)
                            break;
                        vec3 dirP = normalize(qp);
                        vec2 uvP = CloudEquirect(dirP) + wOffset;
                        float cosLatP = sqrt(max(1.0 - (dirP.y * dirP.y), 0.0));
                        float lodWP = CloudWeatherLod(max(tp, 1.0), abs(dot(dirP, viewDirBody)), cosLatP, pixelAngle, weatherTexel);
                        vec4 weatherP = textureLod(materialTextures[weatherIndex], uvP, lodWP);
                        float covP = CloudEffectiveCoverage(saturate(weatherP.r * vol.weather.y));
                        if (covP < CLOUD_GATE)
                            break;
                        dt = cloudStep;
                    }
                    float ts = s0 + tLocal + (dt * jitter);
                    vec3 pRender = viewDir * ts; // camera-relative position (eclipse / fog distances)
                    vec3 qBody = CloudToBody(pRender - q0, bodyRot); // planet centre -> sample, body-fixed frame

                    // Stable altitude: |P - C|² = d² - 2 bRay t + t²; altitude = (|P - C|² - R²) / (|P - C| + R).
                    // Never write length(P - C) - R: at planet radius that cancels to 0.25 m steps in float32.
                    float num = (a0 * ((2.0 * R) + a0)) - (2.0 * bRay * ts) + (ts * ts);
                    float den = sqrt(max(num + (R * R), 0.0)) + R;
                    float altitude = num / max(den, 1.0);
                    float h = (altitude - bottom) / thickness;

                    bool inShell = h > 0.0 && h < 1.0;
                    float coverage = 0.0;
                    float density = 0.0;
                    if (inShell)
                    {
                        vec3 bodyDir = normalize(qBody);
                        vec2 wuv = CloudEquirect(bodyDir) + wOffset;
                        float cosLat = sqrt(max(1.0 - (bodyDir.y * bodyDir.y), 0.0));
                        float grazeSample = abs(dot(bodyDir, viewDirBody));
                        float lodWeather = CloudWeatherLod(max(ts, 1.0), grazeSample, cosLat, pixelAngle, weatherTexel);
                        vec4 weather = textureLod(materialTextures[weatherIndex], wuv, lodWeather);
                        coverage = CloudEffectiveCoverage(saturate(weather.r * vol.weather.y));

                        if (coverage >= CLOUD_GATE)
                        {
                            float footprint = max(dt, ts * pixelAngle);
                            // Footprint-matched mip (every level is rank-normalised, so contrast survives). The detail
                            // volume is biased coarser (1.6x footprint) so its ~400 m billows do not turn the cloud
                            // rims into gravel / dotted speckle at cruise altitude.
                            float lodShape = clamp(log2(max(footprint / shapeTexel, 1.0e-4)), 0.0, 5.0);
                            float lodDetail = clamp(log2(max((footprint * 1.6) / detailTexel, 1.0e-4)), 0.0, 4.0);
                            density = CloudSampleDensity(vol, qBody, bodyDir, h, weather, coverage, lodShape, lodDetail);

                            if (density > 0.01)
                            {
                                if (cloudDist == 0.0)
                                    cloudDist = ts;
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

                    tLocal += dt;
                    // Next step size depends ONLY on the smooth weather coverage (never on the per-sample
                    // density/transmittance at the dithered position): letting high-frequency shape density
                    // drive the step size fed the per-pixel dither back into the step schedule, so neighbouring
                    // pixels diverged and cloud faces filled with a crawling ordered moire. Weather coverage is
                    // a ~30-100 km field, so the IG dither offset barely changes it and the schedule stays
                    // smooth and camera-stable while still fine inside cloud-bearing air.
                    float cloudiness = inShell ? smoothstep(CLOUD_GATE, CLOUD_GATE + 0.25, coverage) : 0.0;
                    float grow = mix(CLOUD_GROW_CLEAR, CLOUD_GROW_CLOUD, cloudiness);
                    dt = min((dt * grow) + ((1.0 - cloudiness) * 30.0), CLOUD_STEP_CLEAR_MAX);
                    // Only the transition out of clear air uses the coarse-step weather look-ahead; inside a
                    // cloud-bearing column the 1.08 cloud growth runs without re-clamping, so the step budget
                    // is not burnt on few-metre steps through the whole deck.
                    allowLookahead = cloudiness < 0.5;
                }
            }

            // Premultiplied composite: the cloud's own light is attenuated by the air in front of it, and the air's
            // in-scattered radiance fills the alpha-covered pixel, so distant clouds dissolve into the horizon haze
            // instead of turning into dark / brown silhouettes near the ground. CloudAerial caps the grazing haze
            // so the horizon glow stays behind the deck and the clouds remain visible down to the terrain horizon.
            vec3 airT;
            vec3 airIn = CloudAerial(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tEntry, airT);
            float alpha = (1.0 - transmittance) * weight;
            return vec4(((scattered * airT) * weight) + (airIn * alpha), alpha);
        }

        void main()
        {
            outColor = vec4(0.0);
            outCloudDist = 65000.0;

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

            float sceneDist = CloudFootprintSceneDistance(vNdc);

            vec2 wOffset = vec2(vol.offsets.w, vol.offsets2.w);

            int weatherWidth = max(textureSize(materialTextures[weatherIndex], 0).x, 1);
            float weatherTexel = (CLOUD_TWO_PI * R) / float(weatherWidth);

            vec3 sunDirBody = CloudToBody(sunDir, bodyRot);
            vec3 viewDirBody = CloudToBody(viewDir, bodyRot);

            // True cross-dissolve between the two representations: the volumetric march is weighted by (1 - fade)
            // and the analytic deck by fade, both evaluated in the transition band. The map view (fade = 1) pays
            // for the analytic path only; the atmosphere (fade = 0) pays for the march only.
            vec4 accumulated = vec4(0.0);
            float analyticDist = 0.0;
            float volumetricDist = 0.0;
            if (fade > 0.001)
            {
                accumulated += CloudAnalytic(
                    vol, weatherIndex, viewDir, viewDirBody, sunDir, sunDirBody, planetUp, q0, centerDir, bRay,
                    a0, R, bottom, top, bodyRot, occluderRadius, sceneDist, sunRadiance, densityScale, pixelAngle,
                    weatherTexel, wOffset, fade, analyticDist
                );
            }
            if (fade < 0.999)
            {
                accumulated += CloudVolumetric(
                    vol, weatherIndex, viewDir, sunDir, sunDirBody, planetUp, q0, bRay, a0, R, bottom, top,
                    thickness, bodyRot, sceneDist, sunRadiance, densityScale, pixelAngle, weatherTexel, wOffset,
                    1.0 - fade, volumetricDist
                );
            }

            // Nearest cloud sample of whichever representation(s) contributed (sentinel 65000 = none). The target
            // is cleared to 65000 and blended with MIN across stacked decks; distances are stored in units of
            // 16 m (valid up to ~1024 km, which covers every foreground silhouette test).
            float nearestDist = analyticDist > 0.0 && volumetricDist > 0.0
                ? min(analyticDist, volumetricDist)
                : max(analyticDist, volumetricDist);
            outCloudDist = nearestDist > 0.0 ? min(nearestDist * 0.0625, 64000.0) : 65000.0;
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
              + "#define CLOUD_MAX_STEPS 48\n"
              + "#define CLOUD_LIGHT_STEPS 2\n"
              + "#define CLOUD_GATE 0.06\n"
              + "#define CLOUD_DETAIL 0\n"
              + "#define CLOUD_ANTI_TILE 0\n"
              + "#define SKY_VIEW_STEPS 4"
            : "\n#define CLOUD_LOW 0\n"
              + "#define CLOUD_MAX_STEPS 72\n"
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

    // Composite stage: upsamples the half-resolution premultiplied cloud buffer over the working HDR target
    // with the same premultiplied blend state as the sea pass. The march ran at half resolution, so its
    // occlusion was decided per 2x2 full-res block; this pass re-tests the full-resolution opaque depth
    // against the stored cloud hit distance (binding 25) and removes the cloud wherever the opaque scene at
    // THIS pixel sits clearly in front of the cloud's first sample. That restores the exact full-res object
    // silhouette against clouds instead of letting bilinearly upsampled half-res coverage smear over it.
    private const string CloudCompositeHead = """
        layout(location = 0) in vec2 vNdc;
        layout(location = 0) out vec4 outColor;

        layout(set = 0, binding = 22) uniform sampler2D cloudMap;
        layout(set = 0, binding = 25) uniform sampler2D cloudDistMap;

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif
        """;

    private const string CloudCompositeBody = """
        float CloudCompositeDepth(vec2 uv)
        {
        #if MSAA_DEPTH
            ivec2 fullSize = textureSize(sceneDepth);
            ivec2 pixel = clamp(ivec2(uv * vec2(fullSize)), ivec2(0), fullSize - 1);
            return max(
                max(texelFetch(sceneDepth, pixel, 0).r, texelFetch(sceneDepth, pixel, 1).r),
                max(texelFetch(sceneDepth, pixel, 2).r, texelFetch(sceneDepth, pixel, 3).r)
            );
        #else
            ivec2 fullSize = textureSize(sceneDepth, 0);
            ivec2 pixel = clamp(ivec2(uv * vec2(fullSize)), ivec2(0), fullSize - 1);
            return texelFetch(sceneDepth, pixel, 0).r;
        #endif
        }

        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;

            // Full-resolution opaque scene distance at this pixel; 1e30 when the ray hits sky / nothing.
            float sceneDist = 1.0e30;
            float rawDepth = CloudCompositeDepth(uv);
            if (rawDepth > 0.0)
            {
                vec4 world = frame.invViewProj * vec4(vNdc, rawDepth, 1.0);
                vec3 worldPosition = world.xyz / world.w;
                sceneDist = length(worldPosition - frame.cameraPosition.xyz);
            }

            // Half-resolution cloud buffer upsampled with a 3x3 tent (1-2-1 in each axis, one half-res texel
            // radius) and a per-tap foreground test. The tent averages the per-step interleaved-gradient dither
            // grain that otherwise crawls along cloud rims at the fine adaptive step sizes; the per-tap depth
            // test keeps the full-resolution foreground silhouette exact.
            ivec2 cloudSize = textureSize(cloudMap, 0);
            vec2 coord = (uv * vec2(cloudSize)) - 0.5;
            ivec2 centreTap = clamp(ivec2(floor(coord + 0.5)), ivec2(0), cloudSize - 1);
            vec4 accumulated = vec4(0.0);
            for (int ty = -1; ty <= 1; ty++)
            {
                for (int tx = -1; tx <= 1; tx++)
                {
                    ivec2 p = clamp(centreTap + ivec2(tx, ty), ivec2(0), cloudSize - 1);
                    float wx = tx == 0 ? 0.5 : 0.25;
                    float wy = ty == 0 ? 0.5 : 0.25;
                    float weight = wx * wy;
                    vec4 tap = texelFetch(cloudMap, p, 0);
                    if (tap.a <= 0.0)
                        continue;
                    float encoding = texelFetch(cloudDistMap, p, 0).r;
                    if (encoding < 64000.0)
                    {
                        float cloudDist = encoding * 16.0;
                        float margin = max(20.0, cloudDist * 0.005);
                        if (sceneDist < cloudDist - margin)
                            continue;
                    }
                    accumulated += tap * weight;
                }
            }
            outColor = accumulated;
        }
        """;

    public static string CloudCompositeFragment(bool multisampledDepth)
    {
        string defines = multisampledDepth ? "#version 450\n#define MSAA_DEPTH 1" : "#version 450\n#define MSAA_DEPTH 0";
        return string.Join(
            Environment.NewLine + Environment.NewLine,
            defines,
            CloudCompositeHead,
            FrameBlock,
            CloudCompositeBody
        );
    }
}
