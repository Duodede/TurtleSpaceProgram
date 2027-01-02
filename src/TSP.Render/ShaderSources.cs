namespace TSP.Render;

/// <summary>
///     GLSL for the forward PBR pass, the shadow passes, the particle pass and the tone mapping composite,
///     compiled at startup by shaderc.
///     <para>
///         Matrices are uploaded row-major from <c>float4x4</c>; GLSL reads that memory as column-major, so
///         <c>M * v</c> in the shader is exactly <c>v * M</c> on the CPU side. Do not transpose.
///     </para>
///     <para>
///         The shared blocks are concatenated rather than copy-pasted: the uniform layout must stay identical
///         across every pass, and the CPU-side structs must match it byte for byte.
///     </para>
///     <para>
///         The scene is rendered into an RGBA16F target. Every pass writes linear radiance without tone mapping;
///         the composite pass applies exposure, ACES and the sRGB transfer to the swapchain, and integrates the
///         atmosphere along each pixel's view ray before compositing the blended layer. That split is what lets
///         sun highlights, emissive materials and additive particles exceed 1 and survive.
///     </para>
/// </summary>
internal static partial class ShaderSources
{
    private const string FrameBlock = """
        struct LightData
        {
            vec4 positionAndType;    // xyz: point position, w: type (0 directional, 1 point)
            vec4 directionAndRange;  // xyz: direction, w: point range
            vec4 colorAndIntensity;  // rgb: colour, a: intensity
        };

        layout(set = 0, binding = 0) uniform Frame
        {
            mat4 viewProj;
            // One view-projection per sun-shadow cascade, near -> far (see ShadowCascades); entries past
            // shadowParams.z stay identity.
            mat4 shadowViewProj[4];
            vec4 cameraPosition;
            vec4 shadowParams;   // x: 1/shadowMapSize, y: strength, z: cascade count, w: unused
            vec4 ambient;        // rgb: constant ambient
            vec4 lightCount;     // x: active light count
            vec4 cameraForward;  // xyz: forward, w: tan(fov/2)
            vec4 cameraRight;    // xyz: right, w: aspect
            vec4 cameraUp;       // xyz: up
            LightData lights[8];

            // One view-projection per cube face of the shadow-casting point light, used by the depth pass.
            mat4 pointShadowMatrices[6];

            // x: light index, y: range, z: debug selector.
            vec4 pointShadowParams;

            // x: exposure applied by the composite pass, y: 1/width, z: 1/height, w: sun disc angular radius (rad).
            vec4 postParams;

            // x: bloom threshold, y: soft knee, z: bloom intensity, w: unused.
            vec4 bloomParams;

            // World position from a depth-buffer sample: used by the soft-particle fade.
            mat4 invViewProj;

            // x: soft-particle fade distance in metres, y/z/w: reserved.
            vec4 effectParams;

            // View-projection of the camera mirrored across the planar reflection plane.
            mat4 mirrorViewProj;

            // x: plane height, y: 1 while rendering the mirror pass (clip below the plane),
            // z: reflection strength, w: 1 when planar reflection is available to the main pass.
            vec4 mirrorParams;

            // x: probe strength, y: 1 when a probe capture is available, z: probe range, w: reserved.
            vec4 probeParams;

            // x: 1 when the sky pass draws the celestial background, y/z/w: local sky-up vector (zero = +Y).
            vec4 skyParams;

            // x: planet radius (m), y: camera altitude (m), z: surface atmosphere density scale (0 = airless),
            // w: largest distance from the depth buffer the atmosphere integration trusts (m).
            vec4 atmosphereParams;

            // Planet occluder for the sun: xyz sphere centre in render space, w radius (m, <= 0 disables).
            vec4 eclipseSphere;

            // x..w: orthographic half-extent (m) of each sun-shadow cascade, near -> far; unused slots are 0.
            vec4 shadowCascadeRadii;

            // xyz: unit direction the craft moves relative to the air, in render space (zero = no wind).
            // The PBR surface-heat term uses it to make the windward faces hotter than the lee side.
            vec4 reentryWind;

            // Firefly-style airstream occlusion map (orthographic view down the flow direction):
            // xyz = vessel centre in render space, w = ortho half-extent (m).
            vec4 airstreamOriginExtent;

            // x: near flow coordinate s (m), y: far s (m), z: 1/airstream map size, w: 1 when the map is valid.
            vec4 airstreamRange;

            // Up to 4 plasma instances, five vec4 each (stride 20 floats):
            // [0] originExtent, [1] windStrength (xyz wind, w entry strength), [2] shapeState (radius, halfLen,
            // fx state, Mach), [3] params (shock temperature K, time, seed, speed m/s), [4] axis (xyz ship axis, w AoA°).
            vec4 plasmaData[20];
        } frame;
        """;

    private const string PushBlock = """
        layout(push_constant) uniform Push
        {
            mat4 model;
            vec4 baseColor;
            // Detail/spherical texture origin in model-local scale units (patch anchor / model scale),
            // split into hi/lo floats; zero for meshes whose position is already model-origin-relative.
            vec4 detailOriginHi;
            vec4 detailOriginLo;
            // Reentry surface heat: x = skin temperature (K), yzw reserved (aberration/char in later passes).
            vec4 heat;
            vec3 emissive;
            float metallic;
            float roughness;
            int baseColorTexture;
            int metallicRoughnessTexture;
            int normalTexture;
            float normalScale;
            int shadowMatrixIndex; // -1..-4 = sun cascade layer, 0..5 = cube face of the point light or probe
            int materialFlags;     // bits 0-1: alpha mode; bit 2: planar reflection; bit 3: reflection probe
            float alphaCutoff;     // coverage threshold for masked materials
            int detailTexture;       // first of four triplanar detail albedo slots, -1 = none
            float detailScale;       // detail repeats per unit direction
            float detailStrength;    // albedo modulation strength
            int detailNormalTexture; // first of four detail normal+roughness slots, -1 = none
            float detailNormalStrength;
            int detailTextureLevel1;       // first of four large-area (4x4 tile) detail albedo slots, -1 = none
            int detailNormalTextureLevel1; // first of four large-area detail normal+roughness slots, -1 = none
            int detailTextureLevel2;       // first of four far-area (16x16 tile) detail albedo slots, -1 = none
            int detailNormalTextureLevel2; // first of four far-area detail normal+roughness slots, -1 = none
        } pc;
        """;

    private const string PbrVertexHead = """
        #version 450

        layout(location = 0) in vec3 position;
        layout(location = 1) in vec3 normal;
        layout(location = 2) in vec2 uv;
        layout(location = 3) in vec4 tangent;
        layout(location = 4) in vec3 color;
        layout(location = 5) in vec3 localPosition;
        """;

    private const string PbrVertexBody = """
        layout(location = 0) out vec3 vWorldPosition;
        layout(location = 1) out vec3 vNormal;
        layout(location = 2) out vec2 vUv;
        layout(location = 3) out vec4 vTangent;
        layout(location = 4) out vec3 vColor;
        layout(location = 5) out vec3 vLocalPosition;
        layout(location = 6) out vec3 vLocalOffset;

        void main()
        {
            vec4 world = pc.model * vec4(position, 1.0);

            vWorldPosition = world.xyz;
            // Uniform scale only for now; a non-uniform scale would need the inverse transpose.
            vNormal = mat3(pc.model) * normal;
            vUv = uv;
            vColor = color;
            // Macro spherical mapping still reads the model-space direction; fine ground detail uses the
            // small anchor-relative position varying (location 6) plus the hi/lo anchor push constant.
            vLocalPosition = localPosition;
            vLocalOffset = position;

            vec3 tangentWorld = mat3(pc.model) * tangent.xyz;
            vTangent = vec4(tangentWorld, tangent.w);

            // The probe capture renders the scene once per cube face and selects the face matrix through the
            // same push field the shadow pass uses; -1 means the normal camera.
            mat4 viewProj = pc.shadowMatrixIndex >= 0
                ? frame.pointShadowMatrices[pc.shadowMatrixIndex]
                : frame.viewProj;

            gl_Position = viewProj * world;
        }
        """;

    private const string PbrFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorldPosition;
        layout(location = 1) in vec3 vNormal;
        layout(location = 2) in vec2 vUv;
        layout(location = 3) in vec4 vTangent;
        layout(location = 4) in vec3 vColor;
        layout(location = 5) in vec3 vLocalPosition;
        layout(location = 6) in vec3 vLocalOffset;
        """;

    private const string PbrFragmentBody = """
        // Sun shadow cascades: one 2048² depth layer per cascade, near -> far.
        layout(set = 0, binding = 1) uniform sampler2DArray shadowMaps;

        // Material textures. Fixed size because the descriptor array is fixed; -1 means "not bound".
        layout(set = 0, binding = 2) uniform sampler2D materialTextures[128];

        // Cube shadow map for the first point light.
        layout(set = 0, binding = 7) uniform sampler2DArray pointShadowMap;

        // Resolved scene colour and depth, read by blended (refractive) surfaces. Opaque fragments never
        // sample these; the declarations only serve the refraction branch.
        layout(set = 0, binding = 8) uniform sampler2D sceneColor;

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif

        // Sky background, generated at startup (see IblMaps) and also the source of every convolution.
        layout(set = 0, binding = 6) uniform sampler2D skyMap;

        // Half-resolution mirror pass output, sampled by planar-reflective surfaces.
        layout(set = 0, binding = 11) uniform sampler2D reflectionMap;

        // Six-face local reflection probe, sampled by probe-reflective surfaces.
        layout(set = 0, binding = 12) uniform sampler2DArray probeMap;

        // Image based lighting, generated at startup (see IblMaps). All three are linear HDR.
        layout(set = 0, binding = 3) uniform sampler2D irradianceMap;
        layout(set = 0, binding = 4) uniform sampler2D prefilteredMap;
        layout(set = 0, binding = 5) uniform sampler2D brdfLut;

        layout(location = 0) out vec4 outColor;

        const float PI = 3.14159265359;

        // Cook-Torrance GGX, the model glTF 2.0 describes.
        float DistributionGGX(vec3 n, vec3 h, float roughness)
        {
            float a = roughness * roughness;
            float a2 = a * a;
            float nDotH = max(dot(n, h), 0.0);
            float d = (nDotH * nDotH) * (a2 - 1.0) + 1.0;
            return a2 / max(PI * d * d, 1e-6);
        }

        float GeometrySchlickGGX(float nDotV, float roughness)
        {
            float r = roughness + 1.0;
            float k = (r * r) / 8.0;
            return nDotV / (nDotV * (1.0 - k) + k);
        }

        float GeometrySmith(vec3 n, vec3 v, vec3 l, float roughness)
        {
            return GeometrySchlickGGX(max(dot(n, v), 0.0), roughness)
                 * GeometrySchlickGGX(max(dot(n, l), 0.0), roughness);
        }

        vec3 FresnelSchlick(float cosTheta, vec3 f0)
        {
            return f0 + (1.0 - f0) * pow(clamp(1.0 - cosTheta, 0.0, 1.0), 5.0);
        }

        // Canonical sun direction the startup IBL bake used (VulkanRenderer.Ibl.cs BakeIbl). The maps are baked
        // once and never re-rendered; rotating lookups by the shortest arc from the live sun onto this direction
        // re-orients the sky irradiance/reflection around the actual sun. Keep both literals in sync.
        const vec3 IblCanonicalSun = normalize(vec3(0.20, 0.90, 0.38));

        // Rotate v by the shortest-arc rotation that maps `sunDirection` onto `IblCanonicalSun` (i.e. the
        // inverse of the rotation taking the canonical baked sun to the live sun). Handles parallel and
        // antiparallel cases so there is no singular cross product.
        vec3 IblBakedDirection(vec3 v, vec3 sunDirection)
        {
            float cosAngle = clamp(dot(sunDirection, IblCanonicalSun), -1.0, 1.0);
            vec3 axis = cross(sunDirection, IblCanonicalSun);
            float sinAngle = length(axis);
            if (sinAngle < 1.0e-5)
            {
                if (cosAngle > 0.0)
                    return v;
                vec3 ortho = cross(
                    sunDirection,
                    abs(sunDirection.x) < 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)
                );
                ortho = normalize(ortho);
                return (2.0 * dot(ortho, v) * ortho) - v;
            }
            axis /= sinAngle;
            return (v * cosAngle) + (cross(axis, v) * sinAngle) + (axis * dot(axis, v) * (1.0 - cosAngle));
        }

        // Planet umbra: the occluder is a sphere in render space (frame.eclipseSphere). A point whose ray to
        // the sun passes through it is shadowed. The penumbra follows the sun's angular radius and distance
        // along the ray, so the limb/terminator transition is soft and stable. Returns 1 lit .. 0 umbra.
        float PlanetEclipse(vec3 point, vec3 toSun)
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

        // One cascade of the sun shadow map, stored in one layer of shadowMaps. The orthographic box covers
        // [-radius, +radius] over a depth range of 4*radius (depth 0.1..4*radius), so one shadow texel is
        // 2*radius/mapSize across: express offsets in world metres and let the projection own the scale. The
        // normal offset moves the receiver sample off its own surface; the slope term widens it at grazing
        // angles. The near cascade rasterises front-face culled solids; the outer terrain cascades rasterise
        // the single-sided heightfield with back-face culling and need the offset to keep their slopes from
        // shadowing themselves.
        float SampleShadowCascade(
            int cascade,
            vec3 worldPosition,
            vec3 geometricNormal,
            float nDotL,
            float radius
        )
        {
            float texel = frame.shadowParams.x;
            float texelWorld = 2.0 * radius * texel;
            vec3 offsetPosition = worldPosition + geometricNormal * (texelWorld * (1.0 + (1.5 * (1.0 - nDotL))));
            vec4 lightSpace = frame.shadowViewProj[cascade] * vec4(offsetPosition, 1.0);
            vec3 projected = lightSpace.xyz / lightSpace.w;

            if (projected.z <= 0.0 || projected.z >= 1.0)
                return 1.0;

            vec2 uv = projected.xy * 0.5 + 0.5;
            if (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0))))
                return 1.0;

            // Half a world texel along the light: 0.5 * (2R/N) / 4R = 0.25 texel in NDC depth.
            float bias = texel * 0.25;
            float occluded = 0.0;

            // 5x5 PCF: 25 taps take the staircase off a 2048 map without making the penumbra mushy.
            for (int x = -2; x <= 2; x++)
            for (int y = -2; y <= 2; y++)
            {
                float stored = texture(
                    shadowMaps,
                    vec3(uv + vec2(x, y) * texel, float(cascade))
                ).r;
                occluded += (projected.z - bias) > stored ? 0.0 : 1.0;
            }

            return occluded / 25.0;
        }

        // Half-extent of one cascade; a switch keeps this free of dynamic vec4 indexing across drivers.
        float CascadeRadius(int cascade)
        {
            if (cascade == 0)
                return frame.shadowCascadeRadii.x;
            if (cascade == 1)
                return frame.shadowCascadeRadii.y;
            if (cascade == 2)
                return frame.shadowCascadeRadii.z;
            return frame.shadowCascadeRadii.w;
        }

        // Cascaded sun shadow. The cascades share ShadowCenter and the light direction, so their boxes nest;
        // the finest box that contains the receiver is sampled. Toward every face of that cascade's box
        // (left/right, bottom/top and near/far) the result cross-fades into the next coarser cascade over a
        // blend band, which turns the resolution handover into a gradual transition instead of a step. The
        // last cascade fades into unshadowed at its border.
        float SampleSunShadow(vec3 worldPosition, vec3 geometricNormal, float nDotL)
        {
            int count = min(int(frame.shadowParams.z + 0.5), 4);
            if (count <= 0)
                return 1.0;

            int cascade = -1;
            float edge = 2.0;
            for (int i = 0; i < 4; i++)
            {
                if (i >= count)
                    break;
                vec4 clip = frame.shadowViewProj[i] * vec4(worldPosition, 1.0);
                if (clip.w <= 0.0)
                    continue;
                vec3 projected = clip.xyz / clip.w;

                // The orthographic box is [-R, R] across x/y but spans 4R in depth (2R either side of the
                // centre), so bring depth to the same [-1, 1] scale before taking the border distance.
                // Skipping on projected.z alone clipped the near cascade along the light direction with a
                // hard step (glaring on flat ground at grazing sun angles) instead of fading into the next one.
                float depthEdge = abs((projected.z * 2.0) - 1.0);
                if (depthEdge >= 1.0)
                    continue;

                float candidate = max(max(abs(projected.x), abs(projected.y)), depthEdge);
                if (candidate >= 1.0)
                    continue;

                cascade = i;
                edge = candidate;
                break;
            }

            if (cascade < 0)
                return 1.0;

            bool last = cascade == count - 1;
            float fadeStart = last ? 0.88 : 0.70;
            float fadeEnd = last ? 1.0 : 0.96;
            float weight = 1.0 - smoothstep(fadeStart, fadeEnd, edge);

            float shadow = SampleShadowCascade(
                cascade,
                worldPosition,
                geometricNormal,
                nDotL,
                CascadeRadius(cascade)
            );

            if (weight < 1.0)
            {
                float coarser = 1.0;
                if (!last)
                    coarser = SampleShadowCascade(
                        cascade + 1,
                        worldPosition,
                        geometricNormal,
                        nDotL,
                        CascadeRadius(cascade + 1)
                    );
                shadow = mix(coarser, shadow, weight);
            }

            return mix(1.0, shadow, frame.shadowParams.y);
        }

        // Equirectangular lookup; v = 0 is the bottom of the map, matching IblMaps.DirectionFromUv.
        vec2 DirectionToEquirect(vec3 dir)
        {
            return vec2(
                atan(dir.z, dir.x) * (0.5 / PI) + 0.5,
                1.0 - acos(clamp(dir.y, -1.0, 1.0)) / PI
            );
        }

        // Picks the cube face layer a direction falls into, and its face-local uv. Mirrors
        // TSP.Render.PointShadow.FaceUv, and assumes the face is stored unflipped: the point
        // shadow projection must not negate Y the way the camera projection does.
        void CubeFace(vec3 direction, out int layer, out vec2 uv)
        {
            vec3 a = abs(direction);

            if (a.x >= a.y && a.x >= a.z)
            {
                layer = direction.x > 0.0 ? 0 : 1;
                uv = vec2(direction.x > 0.0 ? -direction.z : direction.z, -direction.y) / a.x;
            }
            else if (a.y >= a.z)
            {
                layer = direction.y > 0.0 ? 2 : 3;
                uv = vec2(direction.x, direction.y > 0.0 ? direction.z : -direction.z) / a.y;
            }
            else
            {
                layer = direction.z > 0.0 ? 4 : 5;
                uv = vec2(direction.z > 0.0 ? direction.x : -direction.x, -direction.y) / a.z;
            }

            uv = (uv * 0.5) + 0.5;
        }

        // 3x3 PCF inside the face, comparing distance/range instead of projected depth.
        //
        // Two corrections are needed because the stored value is a distance from the light and the kernel
        // spreads over neighbouring surface points:
        //   1. Pushing the lookup along the receiver's normal by about one texel makes the stored depth at
        //      the resolved texel the depth of the surface the receiver sits on, so a flat receiver stops
        //      shadowing itself.
        //   2. The 3x3 taps still land on points whose distance differs by up to one texel of surface slope
        //      (tan of the angle to the light), so the comparison gets a slope-scaled bias as well.
        // Both are expressed through the world size of a texel at the receiver, so they hold for any range.
        float SamplePointShadow(vec3 worldPosition, vec3 worldNormal, vec3 lightPosition, float range)
        {
            vec3 toLight = lightPosition - worldPosition;
            float distanceToLight = length(toLight);
            vec3 toLightDirection = toLight / max(distanceToLight, 1e-4);
            vec3 n = normalize(worldNormal);
            float nDotL = dot(n, toLightDirection);
            if (nDotL <= 0.0)
                return 1.0;

            float mapSize = float(textureSize(pointShadowMap, 0).x);

            // A face spans 90 degrees, so its two-unit clip width covers two receiver distances: one texel
            // is (2 * distance / mapSize) metres across at the receiver.
            float texelWorld = distanceToLight * (2.0 / mapSize);

            vec3 samplePosition = worldPosition + (n * texelWorld);
            float sampleDistance = length(samplePosition - lightPosition);

            int layer;
            vec2 uv;
            CubeFace(samplePosition - lightPosition, layer, uv);

            // Depth error the kernel can pick up from the receiver's slope, in distance/range units.
            float tanTheta = sqrt(max(1.0 - (nDotL * nDotL), 0.0)) / max(nDotL, 1e-3);
            float bias = ((texelWorld * tanTheta) / range) + 1e-4;

            float texel = 1.0 / mapSize;
            float lit = 0.0;

            // 5x5 taps inside the face; the bias above already covers the slope error the wider kernel sees.
            for (int x = -2; x <= 2; x++)
            for (int y = -2; y <= 2; y++)
            {
                float stored = texture(pointShadowMap, vec3(uv + (vec2(float(x), float(y)) * texel), float(layer))).r;
                lit += ((sampleDistance / range) - bias) <= stored ? 1.0 : 0.0;
            }

            return lit / 25.0;
        }

        // Mean linear albedo of the four detail maps (grass, rock, sand, snow), measured after sRGB decode.
        // Current maps are Doubao image_gen textures periodised into 1024² tiles by _scratch/make_doubao_details.py
        // (re-run its mean printout whenever the detail set is replaced); the Poly Haven CC0 backup means were
        // grass (0.15813, 0.11908, 0.04921) / rock (0.25013, 0.21764, 0.17523) / sand (0.22409, 0.17203, 0.10797) /
        // snow (0.37901, 0.37856, 0.38863).
        // Dividing the sample by its material mean turns the real photograph into a texture-contrast
        // multiplier around 1.0, so it adds real grain and hue variation without double-darkening the macro map.
        const vec3 DetailAlbedoMean[4] = vec3[4](
            vec3(0.12339, 0.17323, 0.06151),
            vec3(0.26626, 0.20796, 0.16002),
            vec3(0.55205, 0.32886, 0.18300),
            vec3(0.74665, 0.76027, 0.81745)
        );

        // Anti-tiling detail sampling: the detail maps repeat every ~20 m, so one tap shows the same
        // stone/grass pattern over any wide stretch of one biome. Each cell of a triangular lattice
        // gets a hashed offset and 90-degree rotation; the three nearest cells are blended with a C1
        // kernel (radius 1 in tile units), which breaks the tile grid without a new texture. Offsets
        // are constant inside a cell, so textureGrad keeps mip selection continuous across cells.
        const float HexHalfSqrt3 = 0.86602540378;
        const float HexInvSqrt3 = 0.57735026919;
        const float HexTwoInvSqrt3 = 1.15470053838;
        const float DetailPlaneCutoff = 0.004;

        uint DetailCellHash(ivec2 cell)
        {
            uint h = (uint(cell.x) * 374761393u) + (uint(cell.y) * 668265263u);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            h *= 2246822519u;
            h ^= h >> 13;
            return h;
        }

        // xy: random tile offset in [0, 1), z: random quarter-turn index 0..3.
        vec3 DetailCellRandom(ivec2 cell)
        {
            uint h = DetailCellHash(cell);
            return vec3(
                float(h & 0xFFFu) * (1.0 / 4096.0),
                float((h >> 12) & 0xFFFu) * (1.0 / 4096.0),
                float((h >> 24) & 3u)
            );
        }

        vec2 RotateQuarter(vec2 p, int quarter)
        {
            quarter &= 3;
            if (quarter == 0) return p;
            if (quarter == 1) return vec2(-p.y, p.x);
            if (quarter == 2) return -p;
            return vec2(p.y, -p.x);
        }

        // Double-single (float-float) arithmetic: each number is a pair (hi, lo) with ~48-bit mantissa.
        // Terrain detail tiles repeat every ~19.4 m at scale 150000 per unit direction, so detailPosition
        // reaches ~1.5e5 where one float32 ULP is 0.015625 tiles (~0.30 m) and sampleUv only keeps ~64
        // fractional positions per tile. Interpolating unanchored unit directions in float32 adds ~0.17 m
        // steps on top of that, and dFdx of the rounded coordinate collapses to 0 on most quads and jumps
        // to ~16 texels on boundary quads (random mip changes / salt-and-pepper ground shimmer). Keeping
        // the hi/lo anchor separate from the small anchor-relative vertex offset until the fragment shader
        // combines them in double-single keeps ground texture coordinates and derivatives smooth.
        struct DsVec3
        {
            vec3 hi;
            vec3 lo;
        };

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
            float l = a.y + b.y;
            float t = s.y + l;
            return dsTwoSum(s.x, t);
        }

        vec2 dsMulF(vec2 a, float b)
        {
            vec2 p = dsTwoProd(a.x, b);
            float e = (a.y * b) + p.y;
            return dsTwoSum(p.x, e);
        }

        vec2 dsMul(vec2 a, vec2 b)
        {
            vec2 p = dsTwoProd(a.x, b.x);
            float e = ((a.x * b.y) + (a.y * b.x)) + p.y;
            return dsTwoSum(p.x, e);
        }

        vec2 dsDiv(vec2 a, vec2 b)
        {
            float q1 = a.x / b.x;
            vec2 p1 = dsTwoProd(q1, b.x);
            vec2 r1 = dsAdd(a, vec2(-p1.x, -p1.y));
            float q2 = (r1.x + r1.y) / b.x;
            return dsTwoSum(q1, q2);
        }

        vec2 dsSqrt(vec2 a)
        {
            float x = sqrt(a.x);
            vec2 xx = dsTwoProd(x, x);
            vec2 r = dsAdd(a, vec2(-xx.x, -xx.y));
            float c = (r.x + r.y) / (2.0 * x);
            return dsTwoSum(x, c);
        }

        DsVec3 dsAddV3(DsVec3 a, DsVec3 b)
        {
            vec2 x = dsAdd(vec2(a.hi.x, a.lo.x), vec2(b.hi.x, b.lo.x));
            vec2 y = dsAdd(vec2(a.hi.y, a.lo.y), vec2(b.hi.y, b.lo.y));
            vec2 z = dsAdd(vec2(a.hi.z, a.lo.z), vec2(b.hi.z, b.lo.z));
            return DsVec3(vec3(x.x, y.x, z.x), vec3(x.y, y.y, z.y));
        }

        DsVec3 dsScaleDsV3(DsVec3 a, vec2 b)
        {
            vec2 x = dsMul(vec2(a.hi.x, a.lo.x), b);
            vec2 y = dsMul(vec2(a.hi.y, a.lo.y), b);
            vec2 z = dsMul(vec2(a.hi.z, a.lo.z), b);
            return DsVec3(vec3(x.x, y.x, z.x), vec3(x.y, y.y, z.y));
        }

        DsVec3 dsScaleV3(DsVec3 a, float b)
        {
            vec2 x = dsMulF(vec2(a.hi.x, a.lo.x), b);
            vec2 y = dsMulF(vec2(a.hi.y, a.lo.y), b);
            vec2 z = dsMulF(vec2(a.hi.z, a.lo.z), b);
            return DsVec3(vec3(x.x, y.x, z.x), vec3(x.y, y.y, z.y));
        }

        DsVec3 dsNormalizeV3(DsVec3 v)
        {
            vec2 l2 = dsMul(vec2(v.hi.x, v.lo.x), vec2(v.hi.x, v.lo.x));
            l2 = dsAdd(l2, dsMul(vec2(v.hi.y, v.lo.y), vec2(v.hi.y, v.lo.y)));
            l2 = dsAdd(l2, dsMul(vec2(v.hi.z, v.lo.z), vec2(v.hi.z, v.lo.z)));
            vec2 invLen = dsDiv(vec2(1.0, 0.0), dsSqrt(l2));
            return dsScaleDsV3(v, invLen);
        }

        float dsFloor(vec2 a)
        {
            float f = floor(a.x);
            if (((a.x - f) + a.y) < 0.0)
                f -= 1.0;
            return f;
        }

        float dsFrac(vec2 a, float f)
        {
            vec2 r = dsTwoSum(a.x - f, a.y);
            return r.x + r.y;
        }

        // Splits one tile-space coordinate (hi/lo, scaled by an exact power-of-two level scale) into exact
        // global lattice cell indices plus small [0,1) fractional and wrapped sampling coordinates. Wrapping
        // uv by an integer vector only shifts sampleUv by integers (and quarter turns keep integers integers),
        // which samples identical texels under Repeat wrap while keeping sampleUv inside [0,3).
        void DetailCellSplit(
            vec2 uHi,
            vec2 uLo,
            float levelScale,
            out ivec2 baseCell,
            out vec2 rel,
            out vec2 uvFrac
        )
        {
            vec2 x = vec2(uHi.x * levelScale, uLo.x * levelScale);
            vec2 y = vec2(uHi.y * levelScale, uLo.y * levelScale);
            vec2 s = dsAdd(x, dsMulF(y, -HexInvSqrt3));
            vec2 t = dsMulF(y, HexTwoInvSqrt3);
            float sf = dsFloor(s);
            float tf = dsFloor(t);
            baseCell = ivec2(int(sf), int(tf));
            rel = vec2(dsFrac(s, sf), dsFrac(t, tf));
            uvFrac = vec2(dsFrac(x, dsFloor(x)), dsFrac(y, dsFloor(y)));
        }

        // Blends the three nearest rotated/offset cells of one projected detail albedo map.
        // Variance is restored around the measured layer mean so blending three unrelated
        // crops does not wash out the detail contrast in the transition zones.
        vec4 DetailAlbedoPlane(
            int index,
            ivec2 baseCell,
            vec2 rel,
            vec2 uvFrac,
            vec2 duvDx,
            vec2 duvDy,
            vec3 mean
        )
        {
            vec2 relUv = vec2(rel.x + (0.5 * rel.y), rel.y * HexHalfSqrt3);

            vec4 sum = vec4(0.0);
            float weightSum = 0.0;
            float weightSqSum = 0.0;
            for (int dj = 0; dj <= 1; dj++)
            {
                for (int di = 0; di <= 1; di++)
                {
                    vec2 center = vec2(float(di) + (0.5 * float(dj)), float(dj) * HexHalfSqrt3);
                    vec2 d = relUv - center;
                    float r2 = dot(d, d);
                    if (r2 >= 1.0) continue;
                    float w = 1.0 - r2;
                    w *= w;

                    ivec2 cell = baseCell + ivec2(di, dj);
                    vec3 random = DetailCellRandom(cell);
                    int quarter = int(random.z);
                    vec2 sampleUv = RotateQuarter(uvFrac + random.xy, quarter);
                    sum += textureGrad(
                        materialTextures[index],
                        sampleUv,
                        RotateQuarter(duvDx, quarter),
                        RotateQuarter(duvDy, quarter)
                    ) * w;
                    weightSum += w;
                    weightSqSum += w * w;
                }
            }

            float safeSq = max(weightSqSum, 1.0e-5);
            vec3 rgb = clamp(mean + ((sum.rgb - (mean * weightSum)) / sqrt(safeSq)), vec3(0.0), vec3(1.0));
            return vec4(rgb, sum.a / max(weightSum, 1.0e-5));
        }

        // Blends the same three cells of one projected detail normal/roughness map. Sampled
        // normals are rotated back into the projection's tangent frame before blending.
        void DetailNormalPlane(
            int index,
            ivec2 baseCell,
            vec2 rel,
            vec2 uvFrac,
            vec2 duvDx,
            vec2 duvDy,
            out vec2 normalXY,
            out float roughness
        )
        {
            vec2 relUv = vec2(rel.x + (0.5 * rel.y), rel.y * HexHalfSqrt3);

            vec2 normalSum = vec2(0.0);
            float roughnessSum = 0.0;
            float weightSum = 0.0;
            float weightSqSum = 0.0;
            for (int dj = 0; dj <= 1; dj++)
            {
                for (int di = 0; di <= 1; di++)
                {
                    vec2 center = vec2(float(di) + (0.5 * float(dj)), float(dj) * HexHalfSqrt3);
                    vec2 d = relUv - center;
                    float r2 = dot(d, d);
                    if (r2 >= 1.0) continue;
                    float w = 1.0 - r2;
                    w *= w;

                    ivec2 cell = baseCell + ivec2(di, dj);
                    vec3 random = DetailCellRandom(cell);
                    int quarter = int(random.z);
                    vec2 sampleUv = RotateQuarter(uvFrac + random.xy, quarter);
                    vec4 texel = textureGrad(
                        materialTextures[index],
                        sampleUv,
                        RotateQuarter(duvDx, quarter),
                        RotateQuarter(duvDy, quarter)
                    );
                    vec2 n = RotateQuarter((texel.xy * 2.0) - 1.0, (4 - quarter) & 3);
                    normalSum += n * w;
                    roughnessSum += texel.a * w;
                    weightSum += w;
                    weightSqSum += w * w;
                }
            }

            // Normal maps average to zero, so dividing by the root of the squared weights restores the
            // vector contrast instead of shrinking it where three cells overlap.
            normalXY = normalSum / sqrt(max(weightSqSum, 1.0e-5));
            roughness = roughnessSum / max(weightSum, 1.0e-5);
        }

        // Multi-level detail LOD. Level 0 is the 1024² CC0 photo detail (19.4 m period); level 1 is one
        // continuous 512² procedural large-area PBR map covering 16×16 near tiles (~310 m period); level 2
        // is one 512² map covering 64×64 near tiles (~1.24 km period). All three levels run through the
        // same triangular-cell hash anti-tiling above: for the procedural far maps that only breaks their
        // 310 m / 1.24 km repeat into smooth random mottling (there are no pasted photos or grid seams).
        // Level 0 fades out over the 48..16 px band of its own tile; level 1 fades into level 2 when its
        // 16x larger tile shrinks through 128..64 px; level 2 fades back to the macro map when its 64x tile
        // shrinks through 128..32 px, so all hand-offs are smooth and far detail never repeats.
        const float DetailLevelScale1 = 0.0625; // 1 / 16
        const float DetailLevelScale2 = 0.015625; // 1 / 64
        const float DetailFadeNear = 1.0 / 48.0;
        const float DetailFadeFar = 1.0 / 16.0;

        // rho: level-0 tiles per pixel (largest screen-space derivative of the projected detail uv).
        // Returned weights sum to <= 1; the remainder is "no detail" (the macro planet map).
        vec3 DetailLevelWeights(float rho)
        {
            float w0 = 1.0 - smoothstep(DetailFadeNear, DetailFadeFar, rho);
            float toLevel2 = smoothstep(1.0 / 128.0, 1.0 / 64.0, rho * DetailLevelScale1);
            float level2Out = 1.0 - smoothstep(1.0 / 128.0, 1.0 / 32.0, rho * DetailLevelScale2);
            return vec3(
                w0,
                (1.0 - w0) * (1.0 - toLevel2),
                (1.0 - w0) * toLevel2 * level2Out
            );
        }

        // Materials authored before the multi-level maps existed only bind level 0. Fold the far weights
        // back onto the highest available level instead of dropping detail (which would darken the tint).
        vec3 DetailAvailableWeights(vec3 w, int first0, int first1, int first2)
        {
            if (first0 >= 0 && first1 >= 0 && first2 >= 0) return w;
            if (first0 >= 0 && first1 >= 0) return vec3(w.x + w.z, w.y, 0.0);
            if (first0 >= 0) return vec3(1.0, 0.0, 0.0);
            if (first1 >= 0 && first2 >= 0) return vec3(0.0, w.x + w.y, w.z);
            if (first1 >= 0) return vec3(0.0, 1.0, 0.0);
            if (first2 >= 0) return vec3(0.0, 0.0, 1.0);
            return vec3(0.0);
        }

        vec4 DetailAlbedoPlaneLevels(
            int layer,
            int first0,
            int first1,
            int first2,
            vec2 uHi,
            vec2 uLo,
            vec2 duvDx,
            vec2 duvDy,
            vec3 mean
        )
        {
            vec3 level = DetailAvailableWeights(
                DetailLevelWeights(max(length(duvDx), length(duvDy))),
                first0,
                first1,
                first2
            );
            vec4 sum = vec4(0.0);
            float weights = 0.0;

            if (first0 >= 0 && level.x > 0.0)
            {
                ivec2 cell;
                vec2 rel;
                vec2 uvFrac;
                DetailCellSplit(uHi, uLo, 1.0, cell, rel, uvFrac);
                sum += DetailAlbedoPlane(first0 + layer, cell, rel, uvFrac, duvDx, duvDy, mean) * level.x;
                weights += level.x;
            }
            if (first1 >= 0 && level.y > 0.0)
            {
                ivec2 cell;
                vec2 rel;
                vec2 uvFrac;
                DetailCellSplit(uHi, uLo, DetailLevelScale1, cell, rel, uvFrac);
                sum += DetailAlbedoPlane(
                    first1 + layer,
                    cell,
                    rel,
                    uvFrac,
                    duvDx * DetailLevelScale1,
                    duvDy * DetailLevelScale1,
                    mean
                ) * level.y;
                weights += level.y;
            }
            if (first2 >= 0 && level.z > 0.0)
            {
                ivec2 cell;
                vec2 rel;
                vec2 uvFrac;
                DetailCellSplit(uHi, uLo, DetailLevelScale2, cell, rel, uvFrac);
                sum += DetailAlbedoPlane(
                    first2 + layer,
                    cell,
                    rel,
                    uvFrac,
                    duvDx * DetailLevelScale2,
                    duvDy * DetailLevelScale2,
                    mean
                ) * level.z;
                weights += level.z;
            }

            if (weights <= 0.0) return vec4(mean, 1.0);
            // weights may sum to less than 1 during the far fade; the missing weight stays at the layer mean.
            return vec4(clamp(sum.rgb + (mean * (1.0 - weights)), vec3(0.0), vec3(1.0)), 1.0);
        }

        void DetailNormalPlaneLevels(
            int layer,
            int first0,
            int first1,
            int first2,
            vec2 uHi,
            vec2 uLo,
            vec2 duvDx,
            vec2 duvDy,
            out vec2 normalXY,
            out float roughness
        )
        {
            vec3 level = DetailAvailableWeights(
                DetailLevelWeights(max(length(duvDx), length(duvDy))),
                first0,
                first1,
                first2
            );
            vec2 normalSum = vec2(0.0);
            float roughnessSum = 0.0;
            float weights = 0.0;
            vec2 planeNormal;
            float planeRoughness;

            if (first0 >= 0 && level.x > 0.0)
            {
                ivec2 cell;
                vec2 rel;
                vec2 uvFrac;
                DetailCellSplit(uHi, uLo, 1.0, cell, rel, uvFrac);
                DetailNormalPlane(first0 + layer, cell, rel, uvFrac, duvDx, duvDy, planeNormal, planeRoughness);
                normalSum += planeNormal * level.x;
                roughnessSum += planeRoughness * level.x;
                weights += level.x;
            }
            if (first1 >= 0 && level.y > 0.0)
            {
                ivec2 cell;
                vec2 rel;
                vec2 uvFrac;
                DetailCellSplit(uHi, uLo, DetailLevelScale1, cell, rel, uvFrac);
                DetailNormalPlane(
                    first1 + layer,
                    cell,
                    rel,
                    uvFrac,
                    duvDx * DetailLevelScale1,
                    duvDy * DetailLevelScale1,
                    planeNormal,
                    planeRoughness
                );
                normalSum += planeNormal * level.y;
                roughnessSum += planeRoughness * level.y;
                weights += level.y;
            }
            if (first2 >= 0 && level.z > 0.0)
            {
                ivec2 cell;
                vec2 rel;
                vec2 uvFrac;
                DetailCellSplit(uHi, uLo, DetailLevelScale2, cell, rel, uvFrac);
                DetailNormalPlane(
                    first2 + layer,
                    cell,
                    rel,
                    uvFrac,
                    duvDx * DetailLevelScale2,
                    duvDy * DetailLevelScale2,
                    planeNormal,
                    planeRoughness
                );
                normalSum += planeNormal * level.z;
                roughnessSum += planeRoughness * level.z;
                weights += level.z;
            }

            if (weights <= 0.0)
            {
                normalXY = vec2(0.0);
                roughness = 0.72;
                return;
            }
            // weights sum to <= 1 during the far fade; residual roughness stays at the neutral default.
            normalXY = normalSum;
            roughness = roughnessSum + (0.72 * (1.0 - weights));
        }

        vec4 DetailAlbedoTriplanar(
            int first0,
            int first1,
            int first2,
            int layer,
            vec3 pHi,
            vec3 pLo,
            vec3 dpdx,
            vec3 dpdy,
            vec3 blend
        )
        {
            vec3 mean = DetailAlbedoMean[layer];
            vec4 sum = vec4(0.0);
            float weightSum = 0.0;
            if (blend.x > DetailPlaneCutoff)
            {
                sum += DetailAlbedoPlaneLevels(layer, first0, first1, first2, pHi.yz, pLo.yz, dpdx.yz, dpdy.yz, mean) * blend.x;
                weightSum += blend.x;
            }
            if (blend.y > DetailPlaneCutoff)
            {
                sum += DetailAlbedoPlaneLevels(layer, first0, first1, first2, pHi.xz, pLo.xz, dpdx.xz, dpdy.xz, mean) * blend.y;
                weightSum += blend.y;
            }
            if (blend.z > DetailPlaneCutoff)
            {
                sum += DetailAlbedoPlaneLevels(layer, first0, first1, first2, pHi.xy, pLo.xy, dpdx.xy, dpdy.xy, mean) * blend.z;
                weightSum += blend.z;
            }
            return sum / max(weightSum, 1.0e-5);
        }

        void DetailNormalTriplanar(
            int first0,
            int first1,
            int first2,
            int layer,
            vec3 pHi,
            vec3 pLo,
            vec3 dpdx,
            vec3 dpdy,
            vec3 blend,
            out vec3 perturb,
            out float roughness
        )
        {
            vec3 normalSum = vec3(0.0);
            float roughnessSum = 0.0;
            float weightSum = 0.0;
            vec2 planeNormal;
            float planeRoughness;

            if (blend.x > DetailPlaneCutoff)
            {
                DetailNormalPlaneLevels(layer, first0, first1, first2, pHi.yz, pLo.yz, dpdx.yz, dpdy.yz, planeNormal, planeRoughness);
                normalSum += vec3(0.0, planeNormal.x, planeNormal.y) * blend.x;
                roughnessSum += planeRoughness * blend.x;
                weightSum += blend.x;
            }
            if (blend.y > DetailPlaneCutoff)
            {
                DetailNormalPlaneLevels(layer, first0, first1, first2, pHi.xz, pLo.xz, dpdx.xz, dpdy.xz, planeNormal, planeRoughness);
                normalSum += vec3(planeNormal.x, 0.0, planeNormal.y) * blend.y;
                roughnessSum += planeRoughness * blend.y;
                weightSum += blend.y;
            }
            if (blend.z > DetailPlaneCutoff)
            {
                DetailNormalPlaneLevels(layer, first0, first1, first2, pHi.xy, pLo.xy, dpdx.xy, dpdy.xy, planeNormal, planeRoughness);
                normalSum += vec3(planeNormal.x, planeNormal.y, 0.0) * blend.z;
                roughnessSum += planeRoughness * blend.z;
                weightSum += blend.z;
            }

            float inv = 1.0 / max(weightSum, 1.0e-5);
            perturb = normalSum * inv;
            roughness = roughnessSum * inv;
        }

        void main()
        {
            // The mirror pass draws the scene from below the plane; anything at or under the plane would be
            // the floor (or geometry below it) reflecting into itself, so it is clipped there.
            if (frame.mirrorParams.y > 0.5 && vWorldPosition.y < frame.mirrorParams.x + 1e-3)
                discard;

            vec3 n = normalize(vNormal);
            // Geometric normal before normal mapping: the planet-scale day/night terminator must come from
            // the surface orientation, not from a bump-mapped micro normal.
            vec3 nGeometry = n;
            vec3 v = normalize(frame.cameraPosition.xyz - vWorldPosition);

            // Spherical (equirectangular) projection for planet textures: derive the uv and its gradients from
            // the per-pixel surface direction around the model origin. Using analytic gradients keeps the wrap
            // seam from taking a huge derivative and blurring a mip level along the meridian.
            int materialFlags = pc.materialFlags;
            bool spherical = (materialFlags & 32) != 0;
            vec2 texUv = vUv;
            vec2 texUvDx = dFdx(vUv);
            vec2 texUvDy = dFdy(vUv);
            vec3 sphereTangent = vec3(0.0);
            vec3 sphereBitangent = vec3(0.0);

            if (spherical)
            {
                vec3 ball = normalize(vLocalPosition);
                float radiusXZ = max(length(ball.xz), 1.0e-5);
                float longitude = atan(ball.z, ball.x);
                float latitude = asin(clamp(ball.y, -1.0, 1.0));
                texUv = vec2(longitude / (2.0 * PI), 0.5 - (latitude / PI));

                float invR = 1.0 / (2.0 * PI * radiusXZ * radiusXZ);
                vec3 dx = dFdx(ball);
                vec3 dy = dFdy(ball);
                float duDx = ((ball.x * dx.z) - (ball.z * dx.x)) * invR;
                float duDy = ((ball.x * dy.z) - (ball.z * dy.x)) * invR;
                float invLat = 1.0 / (PI * max(sqrt(max(1.0 - (ball.y * ball.y), 1.0e-5)), 1.0e-5));
                float dvDx = -dx.y * invLat;
                float dvDy = -dy.y * invLat;
                texUvDx = vec2(duDx, dvDx);
                texUvDy = vec2(duDy, dvDy);

                sphereTangent = normalize(vec3(-ball.z, 0.0, ball.x));
                sphereBitangent = cross(ball, sphereTangent);
            }

            vec3 baseColor = pc.baseColor.rgb;
            float alpha = pc.baseColor.a;
            vec3 albedoMap = vec3(1.0);
            if (pc.baseColorTexture >= 0)
            {
                vec4 sampled = textureGrad(materialTextures[pc.baseColorTexture], texUv, texUvDx, texUvDy);
                baseColor *= sampled.rgb;
                albedoMap = sampled.rgb;
                alpha *= sampled.a;
            }

            // Real PBR ground detail for spherical worlds: four CC0 texture sets (grass, rock, sand, snow) with
            // albedo and tangent normals. The macro albedo map is kilometres per texel, so this is what gives
            // close terrain its actual grain, stones, cracks and micro-relief. Layers are weighted by the biome
            // decoded from the macro albedo itself.
            vec3 detailPerturb = vec3(0.0);
            float detailRoughness = 0.72;
            bool hasDetailAlbedo = pc.detailTexture >= 0 || pc.detailTextureLevel1 >= 0 || pc.detailTextureLevel2 >= 0;
            bool hasDetailNormal = pc.detailNormalTexture >= 0 || pc.detailNormalTextureLevel1 >= 0 || pc.detailNormalTextureLevel2 >= 0;
            if (spherical && hasDetailAlbedo &&
                (pc.detailStrength > 0.0 || pc.detailNormalStrength > 0.0))
            {
                // Reconstruct the planet-centred model-space position from the patch's hi/lo anchor and the
                // interpolated small anchor-relative offset (attribute 0) in double-single precision.
                // vLocalPosition is only precise to ~0.17-0.35 m on the ground and must not drive detail UV.
                DsVec3 positionDs = dsAddV3(
                    DsVec3(pc.detailOriginHi.xyz, pc.detailOriginLo.xyz),
                    DsVec3(vLocalOffset, vec3(0.0)));
                DsVec3 localDs = dsNormalizeV3(positionDs);
                DsVec3 detailPosDs = dsScaleV3(localDs, pc.detailScale);
                vec3 local = localDs.hi;
                // Derivatives of hi and lo sum linearly, cancelling the float32 ULP steps on hi (~1e5).
                vec3 detailDx = dFdx(detailPosDs.hi) + dFdx(detailPosDs.lo);
                vec3 detailDy = dFdy(detailPosDs.hi) + dFdy(detailPosDs.lo);
                vec3 detailWeights = pow(abs(local), vec3(4.0));
                detailWeights /= max(detailWeights.x + detailWeights.y + detailWeights.z, 1.0e-5);

                float greenness = clamp((albedoMap.g - max(albedoMap.r, albedoMap.b)) * 5.0, 0.0, 1.0);
                float whiteness = smoothstep(0.42, 0.72, min(min(albedoMap.r, albedoMap.g), albedoMap.b));
                float sandness = clamp((albedoMap.r - albedoMap.b) * 2.5, 0.0, 1.0)
                    * (1.0 - greenness) * (1.0 - whiteness);
                float waterness = clamp((albedoMap.b - max(albedoMap.r, albedoMap.g)) * 5.0, 0.0, 1.0);
                float rockness = clamp(1.0 - greenness - whiteness - sandness, 0.0, 1.0);

                vec4 biome = vec4(greenness, rockness, sandness, whiteness) * (1.0 - waterness);
                float biomeSum = biome.x + biome.y + biome.z + biome.w;
                if (biomeSum > 1.0e-4)
                {
                    biome /= biomeSum;
                    vec3 detailTint = vec3(0.0);
                    float roughnessSum = 0.0;
                    vec3 normalSum = vec3(0.0);

                    if (biome.x > 0.01)
                    {
                        vec4 a = DetailAlbedoTriplanar(pc.detailTexture, pc.detailTextureLevel1, pc.detailTextureLevel2, 0, detailPosDs.hi, detailPosDs.lo, detailDx, detailDy, detailWeights);
                        detailTint += (a.rgb / DetailAlbedoMean[0]) * biome.x;
                        if (hasDetailNormal)
                        {
                            vec3 layerNormal;
                            float layerRough;
                            DetailNormalTriplanar(pc.detailNormalTexture, pc.detailNormalTextureLevel1, pc.detailNormalTextureLevel2, 0, detailPosDs.hi, detailPosDs.lo, detailDx, detailDy, detailWeights,
                                layerNormal, layerRough);
                            normalSum += layerNormal * biome.x;
                            roughnessSum += layerRough * biome.x;
                        }
                    }
                    if (biome.y > 0.01)
                    {
                        vec4 a = DetailAlbedoTriplanar(pc.detailTexture, pc.detailTextureLevel1, pc.detailTextureLevel2, 1, detailPosDs.hi, detailPosDs.lo, detailDx, detailDy, detailWeights);
                        detailTint += (a.rgb / DetailAlbedoMean[1]) * biome.y;
                        if (hasDetailNormal)
                        {
                            vec3 layerNormal;
                            float layerRough;
                            DetailNormalTriplanar(pc.detailNormalTexture, pc.detailNormalTextureLevel1, pc.detailNormalTextureLevel2, 1, detailPosDs.hi, detailPosDs.lo, detailDx, detailDy, detailWeights,
                                layerNormal, layerRough);
                            normalSum += layerNormal * biome.y;
                            roughnessSum += layerRough * biome.y;
                        }
                    }
                    if (biome.z > 0.01)
                    {
                        vec4 a = DetailAlbedoTriplanar(pc.detailTexture, pc.detailTextureLevel1, pc.detailTextureLevel2, 2, detailPosDs.hi, detailPosDs.lo, detailDx, detailDy, detailWeights);
                        detailTint += (a.rgb / DetailAlbedoMean[2]) * biome.z;
                        if (hasDetailNormal)
                        {
                            vec3 layerNormal;
                            float layerRough;
                            DetailNormalTriplanar(pc.detailNormalTexture, pc.detailNormalTextureLevel1, pc.detailNormalTextureLevel2, 2, detailPosDs.hi, detailPosDs.lo, detailDx, detailDy, detailWeights,
                                layerNormal, layerRough);
                            normalSum += layerNormal * biome.z;
                            roughnessSum += layerRough * biome.z;
                        }
                    }
                    if (biome.w > 0.01)
                    {
                        vec4 a = DetailAlbedoTriplanar(pc.detailTexture, pc.detailTextureLevel1, pc.detailTextureLevel2, 3, detailPosDs.hi, detailPosDs.lo, detailDx, detailDy, detailWeights);
                        detailTint += (a.rgb / DetailAlbedoMean[3]) * biome.w;
                        if (hasDetailNormal)
                        {
                            vec3 layerNormal;
                            float layerRough;
                            DetailNormalTriplanar(pc.detailNormalTexture, pc.detailNormalTextureLevel1, pc.detailNormalTextureLevel2, 3, detailPosDs.hi, detailPosDs.lo, detailDx, detailDy, detailWeights,
                                layerNormal, layerRough);
                            normalSum += layerNormal * biome.w;
                            roughnessSum += layerRough * biome.w;
                        }
                    }

                    detailTint = clamp(detailTint, vec3(0.25), vec3(3.0));
                    baseColor *= mix(vec3(1.0), detailTint, pc.detailStrength);
                    detailPerturb = normalSum;
                    detailRoughness = roughnessSum;
                }
            }

            // Procedural geometry bakes its albedo into the vertex stream; white leaves the material as authored.
            baseColor *= vColor;

            // Masked materials keep depth writes but drop sub-cutoff coverage; blended materials are drawn by
            // the blend pipeline, which consumes the alpha written at the end.
            int alphaMode = materialFlags & 3;
        #if ALPHA_TO_COVERAGE
            // MSAA variant: instead of a binary discard, fade alpha through the cutoff over roughly one pixel
            // and let the pipeline's alpha-to-coverage turn that fraction into per-sample coverage. The output
            // alpha below carries the coverage, so the mask edge gets the same 4x MSAA treatment as geometry.
            float maskCoverage = 1.0;
            if (alphaMode == 1)
                maskCoverage = clamp(((alpha - pc.alphaCutoff) / max(fwidth(alpha), 1.0e-5)) + 0.5, 0.0, 1.0);
        #else
            if (alphaMode == 1 && alpha < pc.alphaCutoff)
                discard;
        #endif

            float metallic = pc.metallic;
            float roughness = pc.roughness;
            if (pc.metallicRoughnessTexture >= 0)
            {
                // glTF packs occlusion/roughness/metallic into one texture.
                vec4 packed = textureGrad(materialTextures[pc.metallicRoughnessTexture], texUv, texUvDx, texUvDy);
                roughness *= packed.g;
                metallic *= packed.b;
            }

            if (pc.normalTexture >= 0)
            {
                // Gram-Schmidt the interpolated tangent against the normal, then rebuild the bitangent.
                vec3 tangent = spherical
                    ? normalize(sphereTangent - (n * dot(n, sphereTangent)))
                    : normalize(vTangent.xyz - (n * dot(n, vTangent.xyz)));
                vec3 bitangent = spherical
                    ? normalize(sphereBitangent - (n * dot(n, sphereBitangent)))
                    : cross(n, tangent) * vTangent.w;

                vec3 sampled = (textureGrad(materialTextures[pc.normalTexture], texUv, texUvDx, texUvDy).xyz * 2.0) - 1.0;
                sampled.xy *= pc.normalScale;
                n = normalize((tangent * sampled.x) + (bitangent * sampled.y) + (n * sampled.z));
            }

            if (spherical && hasDetailNormal && pc.detailNormalStrength > 0.0)
                n = normalize(n + (detailPerturb * pc.detailNormalStrength));

            if (spherical && hasDetailAlbedo && hasDetailNormal)
                roughness = clamp(roughness + ((detailRoughness - 0.72) * 0.45 * pc.detailStrength), 0.04, 1.0);

            metallic = clamp(metallic, 0.0, 1.0);
            roughness = clamp(roughness, 0.045, 1.0);

            // Unlit previews (VAB sidebar / part info): fixed studio light defined in camera space, ignoring
            // scene lights and ambient, so the shading never changes as the camera orbits the room.
            if ((materialFlags & 64) != 0)
            {
                vec3 nView = normalize(vec3(
                    dot(n, frame.cameraRight.xyz),
                    dot(n, frame.cameraUp.xyz),
                    -dot(n, frame.cameraForward.xyz)));
                vec3 keyDir = normalize(vec3(-0.42, 0.58, 0.70));
                vec3 fillDir = normalize(vec3(0.62, -0.18, 0.76));
                float key = max(dot(nView, keyDir), 0.0);
                float fill = max(dot(nView, fillDir), 0.0);
                float shade = 0.58 + (0.68 * key) + (0.20 * fill);
                float previewAlpha = alphaMode == 0 ? 0.0 : alpha;
                outColor = vec4(baseColor * shade, previewAlpha);
                return;
            }

            float nDotV = max(dot(n, v), 0.0);
            vec3 f0 = mix(vec3(0.04), baseColor, metallic);
            vec3 color = vec3(0.0);

            int lightCount = int(frame.lightCount.x);
            for (int i = 0; i < lightCount; i++)
            {
                LightData light = frame.lights[i];
                bool directional = light.positionAndType.w < 0.5;

                vec3 l;
                vec3 radiance;

                if (directional)
                {
                    l = normalize(-light.directionAndRange.xyz);
                    radiance = light.colorAndIntensity.rgb * light.colorAndIntensity.a;
                }
                else
                {
                    vec3 toLight = light.positionAndType.xyz - vWorldPosition;
                    float distance = length(toLight);
                    float range = max(light.directionAndRange.w, 1e-3);
                    if (distance >= range)
                        continue;

                    l = toLight / max(distance, 1e-4);

                    // Windowed inverse-square: reaches exactly zero at range, so lights can be culled.
                    float falloff = clamp(1.0 - pow(distance / range, 4.0), 0.0, 1.0);
                    radiance = light.colorAndIntensity.rgb * light.colorAndIntensity.a
                             * (falloff * falloff) / (distance * distance + 1.0);
                }

                float nDotL = max(dot(n, l), 0.0);
                if (nDotL <= 0.0)
                    continue;

                vec3 h = normalize(v + l);
                vec3 fresnel = FresnelSchlick(max(dot(h, v), 0.0), f0);
                float distribution = DistributionGGX(n, h, roughness);
                float geometry = GeometrySmith(n, v, l, roughness);

                vec3 specular = (distribution * geometry * fresnel) / max(4.0 * nDotV * nDotL, 1e-4);
                vec3 diffuse = ((vec3(1.0) - fresnel) * (1.0 - metallic) * baseColor) / PI;

                // The first directional light owns the 2D shadow map; the first point light owns the array.
                // Point shadows use the geometric normal, not the normal-mapped one: the offset that keeps a
                // receiver off its own depth depends on the surface, so a bump-mapped normal makes it jitter
                // at texel scale and eats holes into the shadow term.
                float shadow = 1.0;
                if (directional && i == 0)
                {
                    shadow = SampleSunShadow(vWorldPosition, nGeometry, nDotL);
                    // Planet umbra on vessels/objects: the sun does not shine through the planet at night.
                    shadow *= PlanetEclipse(vWorldPosition, l);
                }
                else if (!directional && float(i) == frame.pointShadowParams.x && nDotL > 0.0)
                    shadow = SamplePointShadow(
                        vWorldPosition,
                        normalize(vNormal),
                        light.positionAndType.xyz,
                        light.directionAndRange.w
                    );

                color += (diffuse + specular) * radiance * nDotL * shadow;
            }

            // Image based lighting: diffuse irradiance plus the split-sum specular term.
            //
            // The split-sum LUT is integrated with the image-based Smith visibility (k = roughness^2 / 2,
            // see IblMaps.IntegrateBrdf). Sampling it at nDotV = 0 lands on the LUT's zero column, which
            // shades a grazing metal edge almost black; the clamp keeps that edge on the first texel.
            vec3 reflection = reflect(-v, n);
            // Live sun direction (first directional light, same convention as the light loop).
            bool hasDirectionalSun = frame.lightCount.x > 0.5 && frame.lights[0].positionAndType.w < 0.5;
            vec3 liveSunDirection = hasDirectionalSun
                ? normalize(-frame.lights[0].directionAndRange.xyz)
                : vec3(0.0, 1.0, 0.0);
            // Sample the startup-baked sky in the frame where its canonical sun lines up with the live sun.
            // The mirror pass and the reflection probe are captured in world space and keep the unrotated
            // reflection vector; only the baked sky/irradiance/prefiltered maps need the rotation.
            vec3 bakedNormal = hasDirectionalSun ? IblBakedDirection(n, liveSunDirection) : n;
            vec3 bakedReflection = hasDirectionalSun ? IblBakedDirection(reflection, liveSunDirection) : reflection;
            vec3 irradiance = texture(irradianceMap, DirectionToEquirect(bakedNormal)).rgb;
            vec3 diffuseIbl = irradiance * baseColor * (1.0 - metallic);

            float maxLod = float(max(textureQueryLevels(prefilteredMap) - 1, 0));
            vec3 prefiltered = textureLod(prefilteredMap, DirectionToEquirect(bakedReflection), roughness * maxLod).rgb;

            // A polished metal is a mirror, and its reflections are only as sharp as the texture it reads. The
            // prefiltered chain's base level is deliberately small, so at low roughness the raw sky carries
            // more detail; fade it in there and keep the GGX chain for everything rougher.
            float mirrorMix = 1.0 - smoothstep(0.08, 0.35, roughness);
            vec3 mirror = textureLod(skyMap, DirectionToEquirect(bakedReflection), 0.0).rgb;
            vec3 environment = mix(prefiltered, mirror, mirrorMix);

            // Planar reflection: the mirror pass rendered the scene from the camera reflected across the plane,
            // so the lookup is this surface point projected through that camera. Smooth surfaces take more of
            // the reflection, rough ones keep the environment.
            if ((pc.materialFlags & 4) != 0 && frame.mirrorParams.w > 0.5)
            {
                vec4 mirrorClip = frame.mirrorViewProj * vec4(vWorldPosition, 1.0);
                if (mirrorClip.w > 0.0)
                {
                    vec2 mirrorUv = (mirrorClip.xy / mirrorClip.w) * 0.5 + 0.5;
                    if (all(greaterThanEqual(mirrorUv, vec2(0.0))) && all(lessThanEqual(mirrorUv, vec2(1.0))))
                    {
                        vec3 reflected = textureLod(reflectionMap, mirrorUv, 0.0).rgb;
                        float weight = frame.mirrorParams.z * (1.0 - roughness);
                        environment = mix(environment, reflected, clamp(weight, 0.0, 1.0));
                    }
                }
            }

            // Reflection probe: a six-face capture of the local scene. Curved metal needs this: the procedural
            // sky carries none of the things standing next to it. The cube-face lookup is the same one the
            // point shadow pass uses; the sample LOD follows roughness (the capture chain is blitted down).
            if ((pc.materialFlags & 8) != 0 && frame.probeParams.y > 0.5)
            {
                int probeLayer;
                vec2 probeUv;
                CubeFace(reflection, probeLayer, probeUv);

                vec3 probed = textureLod(
                    probeMap,
                    vec3(probeUv, float(probeLayer)),
                    roughness * frame.probeParams.w
                ).rgb;

                float probeWeight = frame.probeParams.x * (1.0 - roughness);
                environment = mix(environment, probed, clamp(probeWeight, 0.0, 1.0));
            }

            vec2 environmentBrdf = texture(brdfLut, vec2(max(nDotV, 0.001), roughness)).rg;
            vec3 specularIbl = environment * ((f0 * environmentBrdf.x) + environmentBrdf.y);

            // The image-based environment is baked from one daytime sky. That is skylight above the day side
            // only: on the night side the local sky is dark, so the ambient terms must follow the local sun
            // elevation or the night side stays daylight-bright regardless of the sun light. The band
            // matches the atmosphere twilight cutoff so the terminator fades smoothly into night.
            //
            // The elevation is taken at the fragment's location (planet radial), not from the surface normal:
            // a vertical rocket wall on the day side faces sideways to a high sun, so its normal sees almost no
            // sun while the whole sky hemisphere still lights it. Using the normal blacked out every shaded
            // side of the vessel while the terrain around it stayed lit. Within four planet radii of the
            // current body's centre (frame.eclipseSphere) the radial is reliable; distant bodies and scenes
            // without an occluder fall back to the geometric normal, which already is the radial on a sphere.
            float sunElevation = -1.0;
            if (hasDirectionalSun)
                sunElevation = dot(nGeometry, liveSunDirection);
            float dayElevation = sunElevation;
            if (hasDirectionalSun && frame.eclipseSphere.w > 0.0)
            {
                vec3 fromPlanet = vWorldPosition - frame.eclipseSphere.xyz;
                float distanceSq = dot(fromPlanet, fromPlanet);
                float nearLimit = frame.eclipseSphere.w * 4.0;
                if (distanceSq > 1.0e-6 && distanceSq < nearLimit * nearLimit)
                    dayElevation = dot(fromPlanet * inversesqrt(distanceSq), liveSunDirection);
            }
            float skyDaylight = smoothstep(-0.10, 0.10, dayElevation);
            // Objects behind the planet (night-side vessel, high orbit in umbra) see no daylight sky either:
            // their vertical faces can still point toward the sun azimuth while the planet blocks it.
            if (hasDirectionalSun)
                skyDaylight *= PlanetEclipse(vWorldPosition, liveSunDirection);

            color += ((diffuseIbl + specularIbl) * skyDaylight)
                + (frame.ambient.rgb * baseColor * (1.0 - metallic));

            color += pc.emissive;

            // Reentry skin heating, rendered ON the part's own surface as additive emission over the PBR shade (the
            // livery / texture stays visible underneath). Temperature-ramped: off below ~600 K → deep red → orange
            // → bright yellow-white at the hottest end. Windward faces (normal toward the relative airflow) run
            // hot; the lee side uses a reduced local temperature so it only keeps a faint dull-red glow instead of
            // glowing the whole part uniformly.
            if (pc.heat.x > 600.0)
            {
                float facing = dot(normalize(vNormal), frame.reentryWind.xyz);
                float windward = smoothstep(-0.12, 0.35, facing);
                float localTemperature = pc.heat.x * mix(0.50, 1.0, windward);
                float heatT = clamp((localTemperature - 600.0) / 800.0, 0.0, 1.0);
                vec3 heatRamp = mix(vec3(0.65, 0.07, 0.02), vec3(1.70, 0.50, 0.12), smoothstep(0.0, 0.55, heatT));
                heatRamp = mix(heatRamp, vec3(2.80, 2.10, 0.80), smoothstep(0.55, 1.0, heatT));
                color += heatRamp * pow(heatT, 1.6) * mix(0.05, 1.0, windward) * 1.35;
            }

            // Blended surfaces are drawn into their own target after the opaque pass, where the resolved
            // scene colour and depth can be read back. Refract the scene behind the surface with a normal-based
            // screen offset, tint it by the base colour and fade where the surface meets geometry.
            if (alphaMode == 2)
            {
                #if MSAA_DEPTH
                ivec2 resolution = ivec2(textureSize(sceneDepth));
                #else
                ivec2 resolution = ivec2(textureSize(sceneDepth, 0));
                #endif

                vec2 screenUv = gl_FragCoord.xy / vec2(resolution);
                vec2 screenNormal = vec2(dot(n, frame.cameraRight.xyz), -dot(n, frame.cameraUp.xyz));

                float distanceToEye = max(length(vWorldPosition - frame.cameraPosition.xyz), 0.5);
                vec2 refractionUv = clamp(
                    screenUv + (screenNormal * (0.05 * frame.effectParams.w)) / distanceToEye,
                    vec2(0.001),
                    vec2(0.999)
                );

                vec3 behind = textureLod(sceneColor, refractionUv, 0.0).rgb;

                // Soft intersection: fade the surface out as it approaches what is behind it.
                float rawDepth = texelFetch(sceneDepth, ivec2(screenUv * vec2(resolution)), 0).r;
                vec4 scenePoint = frame.invViewProj * vec4((screenUv * 2.0) - 1.0, rawDepth, 1.0);
                vec3 sceneWorld = scenePoint.xyz / scenePoint.w;
                float sceneDistance = length(sceneWorld - frame.cameraPosition.xyz);
                float soft = clamp(
                    (sceneDistance - distanceToEye) / max(frame.effectParams.w * 0.35, 1e-3),
                    0.0,
                    1.0
                );

                // Mostly the refracted scene, slightly the shaded glass surface for its highlights.
                color = mix(behind * baseColor, color, 0.18);
                alpha *= soft;
            }

            // Debug view: paint the point light's shadow term, so the projected shape and any acne are
            // visible without having to isolate the light.
            if (frame.pointShadowParams.z > 0.5 && frame.pointShadowParams.x >= 0.0)
            {
                int debugIndex = int(frame.pointShadowParams.x);
                float debugDistance = length(frame.lights[debugIndex].positionAndType.xyz - vWorldPosition);

                // Beyond the light's range there is no shadow map to compare against; show that as grey.
                if (debugDistance >= frame.lights[debugIndex].directionAndRange.w)
                {
                    outColor = vec4(vec3(0.35), 1.0);
                    return;
                }

                float debugShadow = SamplePointShadow(
                    vWorldPosition,
                    normalize(vNormal),
                    frame.lights[debugIndex].positionAndType.xyz,
                    frame.lights[debugIndex].directionAndRange.w
                );
                outColor = vec4(vec3(debugShadow), 1.0);
                return;
            }

            // Linear radiance: exposure, ACES and the sRGB transfer happen in the composite pass.
            //
            // Opaque surfaces hand their alpha channel to the screen-space reflection pass as an opt-in mask
            // (1 = reflect here). Blend keeps its coverage and masked surfaces keep their texture alpha.
            float outAlpha = alpha;
            if (alphaMode == 0)
                outAlpha = (pc.materialFlags & 16) != 0 ? 1.0 : 0.0;
        #if ALPHA_TO_COVERAGE
            if (alphaMode == 1)
                outAlpha = maskCoverage;
        #endif

            outColor = vec4(color, outAlpha);
        }
        """;

    private const string ShadowVertexHead = """
        #version 450

        layout(location = 0) in vec3 position;
        """;

    private const string ShadowVertexBody = """
        layout(location = 0) out vec3 vShadowWorld;

        void main()
        {
            // -1..-4: sun cascade layers (near -> far); >= 0: one cube face of the point light or probe.
            int index = pc.shadowMatrixIndex;
            mat4 shadowViewProj = index >= 0
                ? frame.pointShadowMatrices[index]
                : frame.shadowViewProj[min(-index - 1, 3)];

            vShadowWorld = (pc.model * vec4(position, 1.0)).xyz;

            gl_Position = shadowViewProj * pc.model * vec4(position, 1.0);
        }
        """;

    public static readonly string PbrVertex =
        string.Join(Environment.NewLine + Environment.NewLine, PbrVertexHead, FrameBlock, PushBlock, PbrVertexBody);

    /// <summary>Forward PBR fragment stage, compiled for the scene's sample count (the refraction branch samples depth).</summary>
    public static string PbrFragment(bool multisampledDepth)
    {
        var head = PbrFragmentHead.Replace(
            "#version 450",
            multisampledDepth
                ? "#version 450\n#define MSAA_DEPTH 1\n#define ALPHA_TO_COVERAGE 0"
                : "#version 450\n#define MSAA_DEPTH 0\n#define ALPHA_TO_COVERAGE 0"
        );

        return string.Join(Environment.NewLine + Environment.NewLine, head, FrameBlock, PushBlock,
            PbrFragmentBody);
    }

    /// <summary>
    ///     Masked-material variant used by the dedicated alpha-to-coverage pipelines on the MSAA scene path:
    ///     instead of discarding sub-cutoff texels it writes a coverage fraction into the output alpha, which the
    ///     hardware turns into per-sample coverage (so cut-out edges resolve with the same 4x MSAA as geometry).
    /// </summary>
    public static string PbrMaskedFragment(bool multisampledDepth)
    {
        var head = PbrFragmentHead.Replace(
            "#version 450",
            multisampledDepth
                ? "#version 450\n#define MSAA_DEPTH 1\n#define ALPHA_TO_COVERAGE 1"
                : "#version 450\n#define MSAA_DEPTH 0\n#define ALPHA_TO_COVERAGE 1"
        );

        return string.Join(Environment.NewLine + Environment.NewLine, head, FrameBlock, PushBlock,
            PbrFragmentBody);
    }

    // A full-screen triangle generated from the vertex index; used by the sky and the composite pass.
    private const string FullscreenVertexHead = """
        #version 450

        layout(location = 0) out vec2 vNdc;
        """;

    private const string FullscreenVertexBody = """
        void main()
        {
            vec2 corner = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
            vNdc = (corner * 2.0) - 1.0;
            gl_Position = vec4(vNdc, 1.0, 1.0);
        }
        """;

    public static readonly string FullscreenVertex =
        string.Join(Environment.NewLine + Environment.NewLine, FullscreenVertexHead, FullscreenVertexBody);

    // The sky pass draws the celestial background only: the star field and the sun disc, with the stars dimmed
    // by the local air density glare. The atmosphere itself is integrated in the composite pass, where the scene
    // depth is available to cap each ray at geometry (aerial perspective and a planet's limb halo).
    private const string SkyFragmentHead = """

        layout(location = 0) in vec2 vNdc;

        layout(location = 0) out vec4 outColor;
        """;

    private const string SkyFragmentBody = """
        void main()
        {
            // Rebuild the view ray from the camera basis; the projection flips Y, hence the -vNdc.y.
            float tanHalfFov = frame.cameraForward.w;
            float aspect = frame.cameraRight.w;

            vec3 direction = normalize(
                frame.cameraForward.xyz
                + (frame.cameraRight.xyz * (vNdc.x * tanHalfFov * aspect))
                + (frame.cameraUp.xyz * (-vNdc.y * tanHalfFov))
            );

            // The directional light's direction is the direction the light travels, so the sky needs it negated.
            // A scene with no light at all gets a fixed direction instead of a NaN from normalizing a zero vector.
            vec3 sunDirection = frame.lightCount.x > 0.5
                ? normalize(-frame.lights[0].directionAndRange.xyz)
                : vec3(0.0, 1.0, 0.0);

            // The sky pass draws only the celestial background here: the sun star and the procedural star field.
            // The atmosphere is added in the composite pass, where it has the scene depth to integrate along each
            // pixel's ray (sky blue, aerial perspective over terrain and the scattering halo on a planet's limb).
            float starScaleHeight;
            float airDensity = frame.atmosphereParams.z * SkyAirDensity(max(frame.atmosphereParams.y, 0.0), starScaleHeight);
            float starVisibility = SkyStarVisibility(airDensity);

            // One pixel edge on the sun disc: d(fovY)/height = 2 tan(fovY/2) / ((1 + tan^2) height).
            float pixelAngle = 2.0 * tanHalfFov * frame.postParams.z / (1.0 + (tanHalfFov * tanHalfFov));

            outColor = vec4(
                SkySunDisc(direction, sunDirection, frame.postParams.w, pixelAngle * 0.75)
                + (SkyStars(direction, frame.postParams.z) * starVisibility),
                1.0
            );
        }
        """;

    public static readonly string SkyVertex =
        string.Join(Environment.NewLine + Environment.NewLine, FullscreenVertexHead, FrameBlock, FullscreenVertexBody);

    /// <summary>
    ///     Sky for the reflection probe capture. Each face layer is filled by evaluating the sky along the
    ///     direction the cube-face mapping assigns to that texel, so the probe is sampled with the same
    ///     <c>CubeFace</c> helper the point shadow pass uses. The face index arrives in the push constant. It draws
    ///     the same composite as the sky pass, so a mirror in orbit reflects stars instead of a blue sky it cannot
    ///     see.
    /// </summary>
    private const string ProbeSkyFragmentHead = """

        layout(location = 0) in vec2 vNdc;

        layout(location = 0) out vec4 outColor;

        // Inverse of the CubeFace helper in the PBR shader: layer + face uv -> world direction.
        vec3 CubeDirection(int layer, vec2 uv)
        {
            vec2 st = (uv * 2.0) - 1.0;

            if (layer == 0) return vec3(1.0, -st.y, -st.x);
            if (layer == 1) return vec3(-1.0, -st.y, st.x);
            if (layer == 2) return vec3(st.x, 1.0, st.y);
            if (layer == 3) return vec3(st.x, -1.0, -st.y);
            if (layer == 4) return vec3(st.x, -st.y, 1.0);
            return vec3(-st.x, -st.y, -1.0);
        }
        """;

    private const string ProbeSkyFragmentBody = """
        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;
            vec3 direction = normalize(CubeDirection(pc.shadowMatrixIndex, uv));

            vec3 sunDirection = frame.lightCount.x > 0.5
                ? normalize(-frame.lights[0].directionAndRange.xyz)
                : vec3(0.0, 1.0, 0.0);

            float starScaleHeight;
            float airDensity = frame.atmosphereParams.z * SkyAirDensity(max(frame.atmosphereParams.y, 0.0), starScaleHeight);
            float starVisibility = SkyStarVisibility(airDensity);

            vec3 sunRadiance = frame.lightCount.x > 0.5
                ? frame.lights[0].colorAndIntensity.rgb * frame.lights[0].colorAndIntensity.a
                : vec3(1.0, 0.97, 0.92) * 3.0;
            vec3 skyUp = SkyUpVector(frame.skyParams.yzw);
            vec3 transmittance;
            vec3 atmosphere = SkyAtmosphereScattering(
                direction,
                sunDirection,
                sunRadiance,
                skyUp,
                frame.atmosphereParams.x,
                frame.atmosphereParams.y,
                frame.atmosphereParams.z,
                -1.0,
                transmittance
            );
            // Probe faces are 90 degrees over 256 texels; one texel edge keeps the disc antialiased in a reflection.
            vec3 background = SkySunDisc(direction, sunDirection, frame.postParams.w, 0.0046)
                + (SkyStars(direction, frame.postParams.z) * starVisibility);

            outColor = vec4((background * transmittance) + atmosphere, 1.0);
        }
        """;

    public static readonly string ProbeSkyFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        SkyPrelude,
        ProbeSkyFragmentHead,
        FrameBlock,
        PushBlock,
        ProbeSkyFragmentBody
    );

    public static readonly string SkyFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        SkyPrelude,
        SkyFragmentHead,
        FrameBlock,
        SkyFragmentBody
    );

    private const string CompositeFragmentHead = """

        layout(location = 0) in vec2 vNdc;

        // Resolved linear HDR scene colour.
        layout(set = 0, binding = 8) uniform sampler2D sceneColor;

        // Additive bloom chain, half resolution.
        layout(set = 1, binding = 0) uniform sampler2D bloomMap;
        // x: bloom enabled, y: supersampling enabled, z/w: 1 / output width, 1 / output height.
        layout(push_constant) uniform CompositePush
        {
            float bloomEnabled;
            float ssaaEnabled;
            float outTexelX;
            float outTexelY;
        } compositePush;

        // Screen-space reflection result (rgb: reflected colour, a: confidence).
        layout(set = 0, binding = 13) uniform sampler2D ssrMap;

        // Transparent layer: premultiplied colour in rgb, coverage in a.
        layout(set = 0, binding = 14) uniform sampler2D transparentMap;

        layout(location = 0) out vec4 outColor;

        const float PI = 3.14159265359;
        """;

    private const string CompositeFragmentBody = """
        // ACES fit, same curve the forward pass used before the HDR target existed.
        vec3 ToneMapAces(vec3 color)
        {
            const float a = 2.51;
            const float b = 0.03;
            const float c = 2.43;
            const float d = 0.59;
            const float e = 0.14;
            return clamp((color * ((a * color) + b)) / ((color * ((c * color) + d)) + e), 0.0, 1.0);
        }

        // Linear HDR scene colour at <uv>: scene resolve + SSR replacement + premultiplied transparent layer.
        vec3 CompositeSceneHdr(vec2 uv)
        {
            vec3 hdr = textureLod(sceneColor, uv, 0.0).rgb;

            // Screen-space reflections replace the shaded colour where the ray march found something.
            if (frame.effectParams.z > 0.5)
            {
                vec4 ssr = textureLod(ssrMap, uv, 0.0);
                hdr = mix(hdr, ssr.rgb, clamp(ssr.a * frame.effectParams.y, 0.0, 1.0));
            }

            // Transparent surfaces rendered into their own target (they refract the resolved scene); the layer
            // is premultiplied, so compositing is a lerp towards it.
            vec4 transparent = textureLod(transparentMap, uv, 0.0);
            return (hdr * (1.0 - clamp(transparent.a, 0.0, 1.0))) + transparent.rgb;
        }

        // Exposure -> bloom (already scaled by visibility) -> ACES -> sRGB transfer for one subsample.
        vec3 CompositeDisplay(vec3 hdr, vec3 bloom)
        {
            vec3 exposed = (hdr * frame.postParams.x) + bloom;
            vec3 mapped = ToneMapAces(exposed);
            return pow(clamp(mapped, 0.0, 1.0), vec3(1.0 / 2.2));
        }

        void main()
        {
            // NDC y = -1 is the top of the target, which is texture row 0, so no flip is needed.
            vec2 uv = (vNdc * 0.5) + 0.5;
            float bloomWeight = compositePush.bloomEnabled > 0.5 ? frame.bloomParams.z : 0.0;
            vec3 bloom = textureLod(bloomMap, uv, 0.0).rgb * bloomWeight;

            vec3 mapped;
            if (compositePush.ssaaEnabled > 0.5)
            {
                // Supersampling resolve: the HDR scene was rendered at a higher internal resolution. Gather four
                // subsamples inside this output pixel (2x2 box at +/-0.25 output pixel; with a 2x scale each tap
                // lands on an exact render pixel centre, with 1.5x it is a tent over 1.5 render pixels), tone map
                // each in display space and average — averaging display values keeps bright-over-dark edge
                // coverage instead of letting one bright subsample dominate.
                vec2 o = vec2(compositePush.outTexelX, compositePush.outTexelY) * 0.25;
                mapped = vec3(0.0);
                mapped += CompositeDisplay(CompositeSceneHdr(uv + vec2(-o.x, -o.y)), bloom);
                mapped += CompositeDisplay(CompositeSceneHdr(uv + vec2( o.x, -o.y)), bloom);
                mapped += CompositeDisplay(CompositeSceneHdr(uv + vec2(-o.x,  o.y)), bloom);
                mapped += CompositeDisplay(CompositeSceneHdr(uv + vec2( o.x,  o.y)), bloom);
                mapped *= 0.25;
            }
            else
            {
                mapped = CompositeDisplay(CompositeSceneHdr(uv), bloom);
            }

            // One code unit of interleaved gradient noise: cheap, and it breaks up banding in the sky and
            // in the broad falloffs the tone curve produces.
            float dither = (fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715)))) - 0.5)
                / 255.0;

            outColor = vec4(mapped + dither, 1.0);
        }
        """;


    /// <summary>
    ///     Fullscreen atmosphere pass: integrates single-scattered Rayleigh + Mie light along each pixel's view
    ///     ray against the opaque scene (depth-capped aerial perspective and the planet limb halo) and writes the
    ///     result into the working HDR target. Runs right after the opaque scene pass and BEFORE the additive
    ///     particle / plume / plasma passes, so emissive effects are never attenuated or washed out by the
    ///     atmosphere behind them.
    /// </summary>
    private const string AtmosphereFragmentHead = """
        layout(location = 0) in vec2 vNdc;
        layout(location = 0) out vec4 outColor;
        layout(set = 0, binding = 8) uniform sampler2D sceneColor;
        layout(push_constant) uniform AtmospherePush { float scatterEnabled; } atmospherePush;

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif
        """;

    private const string AtmosphereFragmentBody = """
        // Reversed-Z scene depth: the nearest covered sample is the largest value; 0 is the far plane.
        float AtmosphereSceneDepth()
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

        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;
            vec4 scene = textureLod(sceneColor, uv, 0.0);
            vec3 hdr = scene.rgb;

            if (atmospherePush.scatterEnabled > 0.5)
            {
        __ATMOSPHERE_BLOCK__
            }

            outColor = vec4(hdr, scene.a);
        }
        """;

    private const string AtmosphereScatterBlock = """
            float atmosphereDensity = clamp(frame.atmosphereParams.z, 0.0, 1.0);
            if (atmosphereDensity > 0.0)
            {
                float tanHalfFov = frame.cameraForward.w;
                float aspect = frame.cameraRight.w;
                vec3 direction = normalize(
                    frame.cameraForward.xyz
                    + (frame.cameraRight.xyz * (vNdc.x * tanHalfFov * aspect))
                    + (frame.cameraUp.xyz * (-vNdc.y * tanHalfFov))
                );

                float depth = AtmosphereSceneDepth();
                float maxDistance = -1.0;
                if (depth > 0.0)
                {
                    vec4 world = frame.invViewProj * vec4(vNdc, depth, 1.0);
                    vec3 worldPosition = world.xyz / world.w;
                    float distance = length(worldPosition - frame.cameraPosition.xyz);

                    // Reversed-Z keeps a roughly constant relative resolution (z·2⁻²³) across the scene, but
                    // beyond the trusted range the analytic planet occluder is still the stable choice for
                    // distant terrain and the limb halo: the optical path length must not depend on depth
                    // quantisation of a sloped surface. Close geometry — the ship, the ground near the
                    // observer — uses the depth buffer for its aerial perspective.
                    if (distance <= frame.atmosphereParams.w)
                    {
                        maxDistance = distance;
                    }
                    else
                    {
                        vec3 planetUp = SkyUpVector(frame.skyParams.yzw);
                        vec3 planetOrigin = planetUp * (frame.atmosphereParams.x + frame.atmosphereParams.y);
                        float along = dot(planetOrigin, direction);
                        maxDistance = along < 0.0 ? -along : distance;
                    }
                }

                vec3 sunDirection = frame.lightCount.x > 0.5
                    ? normalize(-frame.lights[0].directionAndRange.xyz)
                    : vec3(0.0, 1.0, 0.0);
                vec3 sunRadiance = frame.lightCount.x > 0.5
                    ? frame.lights[0].colorAndIntensity.rgb * frame.lights[0].colorAndIntensity.a
                    : vec3(1.0, 0.97, 0.92) * 3.0;
                vec3 skyUp = SkyUpVector(frame.skyParams.yzw);

                vec3 transmittance;
                vec3 scattered = SkyAtmosphereScattering(
                    direction,
                    sunDirection,
                    sunRadiance,
                    skyUp,
                    frame.atmosphereParams.x,
                    frame.atmosphereParams.y,
                    atmosphereDensity,
                    maxDistance,
                    transmittance
                );

                hdr = (hdr * transmittance) + scattered;
            }
        """;

    /// <summary>Builds the fullscreen atmosphere-composite stage for the scene's depth sample count.</summary>
    public static string AtmosphereFragment(bool multisampledDepth)
    {
        string prelude = SkyPrelude.Replace(
            "#version 450",
            multisampledDepth ? "#version 450\n#define MSAA_DEPTH 1" : "#version 450\n#define MSAA_DEPTH 0"
        );

        string body = AtmosphereFragmentBody.Replace("__ATMOSPHERE_BLOCK__", AtmosphereScatterBlock);

        return string.Join(
            Environment.NewLine + Environment.NewLine,
            prelude,
            AtmosphereFragmentHead,
            FrameBlock,
            body
        );
    }

    /// <summary>Composite stage for the scene's sample count (the atmosphere reads the depth attachment).</summary>
    public static string CompositeFragment(bool multisampledDepth)
    {
        string prelude = SkyPrelude.Replace(
            "#version 450",
            multisampledDepth ? "#version 450\n#define MSAA_DEPTH 1" : "#version 450\n#define MSAA_DEPTH 0"
        );

        return string.Join(
            Environment.NewLine + Environment.NewLine,
            prelude,
            CompositeFragmentHead,
            FrameBlock,
            CompositeFragmentBody
        );
    }

    /// <summary>
    ///     The atmospheric scattering model, the sun disc and the star field, in one place, for every shader that
    ///     draws the background or bakes it. The IBL bake (which convolves this function into the environment
    ///     maps), the sky pass (which draws the celestial background) and the composite pass (which integrates
    ///     the air column along each pixel's ray) include this block, so the background and every reflection of
    ///     it can never drift apart. The direction towards the star is a parameter rather than a uniform because
    ///     the bake receives it in its push constants and the pixel passes read it off the first directional light.
    ///     <para>
    ///         It carries the <c>#version</c> line, so every shader built from it has to put this block first.
    ///     </para>
    ///     <para>
    ///         The atmosphere is single-scattered Rayleigh + Mie light integrated against the USSA76 density
    ///         column of <see cref="SkyModel.DensityRatio" /> (zero at 90 km). Because the integrated radiance
    ///         depends directly on that column, climbing thins the blue continuously with pressure; there is no
    ///         second visibility curve that could snap to a star field at an altitude threshold.
    ///     </para>
    /// </summary>
    private const string SkyPrelude = """
        #version 450

        const float SkyPI = 3.14159265359;

        // Equirectangular parameterisation of a direction. v = 0 is the nadir, v = 1 the zenith, matching the
        // layout the IBL bake writes. Used by the sky pass and by the star field, so it is defined once.
        vec2 DirectionToEquirect(vec3 dir)
        {
            return vec2(
                atan(dir.z, dir.x) * (0.5 / SkyPI) + 0.5,
                1.0 - acos(clamp(dir.y, -1.0, 1.0)) / SkyPI
            );
        }

        // The sky's local vertical, packed into skyParams.yzw. A zero vector means the caller never set one, and +Y
        // is the sane default rather than a normalized NaN that would black the whole background.
        vec3 SkyUpVector(vec3 packed)
        {
            return length(packed) > 1.0e-4 ? normalize(packed) : vec3(0.0, 1.0, 0.0);
        }

        // ── Atmospheric scattering ───────────────────────────────────────────────────────────────────────────
        // Single-scattering Rayleigh + Mie model integrated along the view ray against the US Standard
        // Atmosphere 1976 density profile (mirrors TSP.Render.SkyModel and TSP.Core AtmosphereModel): sea-level
        // 1.0, layered temperature/density to 86 km, then a smooth fade that reaches zero at 90 km.
        // The composite pass adds this in front of the resolved scene (aerial perspective and planet limb halo)
        // and the IBL bake convolves the same function so reflections and background stay in sync.
        const float SkyAtmosphereHeight = 90000.0;
        const float SkyAtmosphereFadeStart = 86000.0;
        const float SkyEarthRadius = 6356766.0;
        const float SkyMieScaleHeight = 1200.0;
        const float SkyGasConstant = 287.05287;
        const float SkyGravity = 9.80665;
        const float SkyLapsePerTemperature = SkyGravity / SkyGasConstant;
        const vec3 SkyRayleighCoefficient = vec3(5.8e-6, 13.5e-6, 33.1e-6);
        const float SkyMieCoefficient = 21.0e-6;
        const float SkyMieAnisotropy = 0.76;
        const float SkyScatteringGain = 10.0;
        // Samples per ray, split between the two sides of the closest-approach point. Cubic-warped around that
        // point (see SkyAtmosphereScattering): 24 points keep the dense lower atmosphere resolved on limb rays
        // whose chord is a thousand kilometres long, which 16 uniform steps did not (the halo shimmered with view).
        // A pass may lower the budget for itself (the ocean's reflection and view rays redefine it before the
        // prelude on the low quality tier).
        #ifndef SKY_VIEW_STEPS
        #define SKY_VIEW_STEPS 24
        #endif
        const int SkyViewSteps = SKY_VIEW_STEPS;

        // USSA76 air density ratio (1 = sea level) and local density scale height (metres) at geometric altitude.
        // Layer base values are precomputed from the same table Constants used by Core/SkyModel.
        float SkyAirDensity(float geometricAltitude, out float localScaleHeight)
        {
            localScaleHeight = 8000.0;
            if (geometricAltitude >= SkyAtmosphereHeight)
                return 0.0;

            float z = max(geometricAltitude, 0.0);
            float h = SkyEarthRadius * z / (SkyEarthRadius + z);
            float baseH;
            float baseT;
            float baseRho;
            float lapse;

            if (h < 11000.0) { baseH = 0.0; baseT = 288.15; baseRho = 1.0; lapse = -0.0065; }
            else if (h < 20000.0) { baseH = 11000.0; baseT = 216.65; baseRho = 0.297076; lapse = 0.0; }
            else if (h < 32000.0) { baseH = 20000.0; baseT = 216.65; baseRho = 0.0718650; lapse = 0.001; }
            else if (h < 47000.0) { baseH = 32000.0; baseT = 228.65; baseRho = 0.0107959; lapse = 0.0028; }
            else if (h < 51000.0) { baseH = 47000.0; baseT = 270.65; baseRho = 0.00116533; lapse = 0.0; }
            else if (h < 71000.0) { baseH = 51000.0; baseT = 270.65; baseRho = 0.000703348; lapse = -0.0028; }
            else if (h < 84852.0) { baseH = 71000.0; baseT = 214.65; baseRho = 5.24168e-5; lapse = -0.002; }
            else { baseH = 84852.0; baseT = 186.946; baseRho = 5.67985e-6; lapse = 0.0; }

            float dh = h - baseH;
            float density;
            if (abs(lapse) < 1.0e-7)
            {
                float scale = SkyGasConstant * baseT / SkyGravity;
                density = baseRho * exp(-dh / scale);
                localScaleHeight = scale;
            }
            else
            {
                float temperature = baseT + (lapse * dh);
                float exponent = -((SkyGravity / (lapse * SkyGasConstant)) + 1.0);
                density = baseRho * pow(temperature / baseT, exponent);
                localScaleHeight = temperature / (SkyLapsePerTemperature + lapse);
            }

            // Local scale height is in geopotential metres; convert to geometric for the vertical column.
            float radiusScale = 1.0 + (z / SkyEarthRadius);
            localScaleHeight *= radiusScale * radiusScale;

            if (z > SkyAtmosphereFadeStart)
            {
                float u = clamp(
                    (z - SkyAtmosphereFadeStart) / (SkyAtmosphereHeight - SkyAtmosphereFadeStart),
                    0.0,
                    1.0
                );
                float fade = 1.0 - (u * u * (3.0 - (2.0 * u)));
                density *= fade;
                localScaleHeight = max(localScaleHeight, 1.0);
            }

            return density;
        }

        // Stars are point sources far behind the air column; the scattered daylight glare washes the faint ones
        // out long before the geometric extinction would. Keyed on the local density so it fades continuously.
        float SkyStarVisibility(float airDensity)
        {
            return exp(-6.0 * clamp(airDensity, 0.0, 1.0));
        }

        // Apparent angular radius the IBL bake assumes for the star's disc: Tolar seen from Tulth is ~0.00465 rad
        // (~0.27 deg, the same as the Sun from Earth). Per-frame passes read the live value from postParams.w.
        const float SkySunDefaultAngularRadius = 0.00465;

        // The sun's disc. It is a star, not atmosphere: a camera in space still sees it, so the atmosphere only
        // extinguishes it by its transmittance rather than replacing it. The disc is drawn at the star's true
        // apparent angular radius with a soft one-pixel analytic edge — the previous pow(alignment, 300) gave a
        // multi-degree white blob louder than the planet. 60x radiance keeps the small disc blooming.
        vec3 SkySunDisc(vec3 direction, vec3 sunDirection, float angularRadius, float edgeAngle)
        {
            float alignment = clamp(dot(direction, sunDirection), -1.0, 1.0);
            float radius = max(angularRadius, 1.0e-5);
            float edge = max(edgeAngle, 1.0e-5);
            float inner = cos(min(radius + edge, 3.0));
            float outer = cos(max(radius - edge, 0.0));
            float coverage = smoothstep(inner, outer, alignment);
            return vec3(1.0, 0.93, 0.82) * (coverage * 60.0);
        }

        // Single-scattering radiance along a ray from the observer towards `direction`.
        //   direction:      unit view ray (world/render space)
        //   sunDirection:   unit vector towards the sun
        //   skyUp:          unit local vertical at the camera
        //   planetRadius / altitude: metres, planet mean radius and camera height above it
        //   densityScale:   surface atmosphere density multiplier (0 = airless)
        //   maxDistance:    clamp the integration to scene geometry (metres, < 0 = infinite / sky)
        //   transmittance:  outgoing transmittance of the air in front of the scene along the same ray
        vec3 SkyAtmosphereScattering(
            vec3 direction,
            vec3 sunDirection,
            vec3 sunRadiance,
            vec3 skyUp,
            float planetRadius,
            float altitude,
            float densityScale,
            float maxDistance,
            out vec3 transmittance
        )
        {
            transmittance = vec3(1.0);
            float densityScaleClamped = clamp(densityScale, 0.0, 1.0);
            if (densityScaleClamped <= 0.0001)
                return vec3(0.0);

            float radius = max(planetRadius, 1.0);
            // Floating-point guard for the system map: |origin|^2 is float32 and its ULP overtakes the shell's
            // radius^2 once the camera is a few hundred radii away, which would turn the ray/shell solve into
            // noise. At that distance the 90 km shell is far below one screen pixel anyway (0.1 px at 64 R), so
            // the air contributes nothing visible — return the transparent empty ray.
            if (altitude > radius * 64.0)
                return vec3(0.0);
            float topRadius = radius + SkyAtmosphereHeight;
            vec3 up = SkyUpVector(skyUp);
            vec3 origin = up * (radius + max(altitude, 0.0));
            vec3 dir = normalize(direction);
            vec3 sun = normalize(sunDirection);

            // Intersect the atmosphere shell; if the ray misses it there is nothing to integrate.
            float b = dot(origin, dir);
            float cTop = dot(origin, origin) - (topRadius * topRadius);
            float discTop = (b * b) - cTop;
            if (discTop <= 0.0)
                return vec3(0.0);

            float sqrtTop = sqrt(discTop);
            float tStart = max(-b - sqrtTop, 0.0);
            float tEnd = -b + sqrtTop;
            if (tEnd <= tStart)
                return vec3(0.0);

            // Stop at the planet surface or at scene geometry, whichever comes first.
            float cSurface = dot(origin, origin) - (radius * radius);
            float discSurface = (b * b) - cSurface;
            if (discSurface > 0.0)
            {
                float tPlanet = -b - sqrt(discSurface);
                if (tPlanet > 0.0)
                    tEnd = min(tEnd, tPlanet);
            }

            if (maxDistance >= 0.0)
                tEnd = min(tEnd, maxDistance);

            if (tEnd <= tStart + 1.0)
                return vec3(0.0);

            // Air density falls off over the layered atmosphere while the path can run for a thousand kilometres
            // (limb rays, or a high orbit looking down). Uniform steps over that chord alias badly: neighbouring pixels
            // put their one dense sample at different heights, so the halo shimmers and the optical depth jumps.
            // Split the chord at the point of closest approach — the densest point, or the endpoint nearest the
            // planet when the surface or scene depth clips the ray — and sample each side with a cubic warp that
            // piles the samples up at that point. The step counts follow the two side lengths so a clipped ray
            // spends its whole budget on the side that actually has air in it.
            float tPeak = clamp(-b, tStart, tEnd);
            float nearLength = tPeak - tStart;
            float farLength = tEnd - tPeak;

            int nearSteps;
            if (nearLength <= 1.0)
                nearSteps = 0;
            else if (farLength <= 1.0)
                nearSteps = SkyViewSteps;
            else
                nearSteps = clamp(
                    int((float(SkyViewSteps) * (nearLength / (nearLength + farLength))) + 0.5),
                    1,
                    SkyViewSteps - 1
                );
            int farSteps = SkyViewSteps - nearSteps;

            float viewTauRayleigh = 0.0;
            float viewTauMie = 0.0;

            float cosTheta = dot(dir, sun);
            float phaseRayleigh = (3.0 / (16.0 * SkyPI)) * (1.0 + (cosTheta * cosTheta));
            float g = SkyMieAnisotropy;
            float phaseMieDenominator = max(1.0 + (g * g) - (2.0 * g * cosTheta), 1.0e-4);
            float phaseMie = (1.0 - (g * g)) / (4.0 * SkyPI * pow(phaseMieDenominator, 1.5));

            vec3 inscatter = vec3(0.0);

            for (int i = 0; i < SkyViewSteps; i++)
            {
                // Sample index within its side, counted from the closest approach outwards; the near side is walked
                // from its far end towards tPeak so both sides keep the loop in increasing path order and the view
                // optical depth accumulates front to back.
                float u;
                float span;
                float t;
                float weight;

                if (i < nearSteps)
                {
                    float count = float(nearSteps);
                    float index = float(nearSteps - 1 - i);
                    u = (index + 0.5) / count;
                    span = nearLength;
                    float u3 = u * u * u;
                    t = tPeak - (span * u3);
                    weight = span * 3.0 * u * u / count;
                }
                else
                {
                    float count = float(farSteps);
                    float index = float(i - nearSteps);
                    u = (index + 0.5) / count;
                    span = farLength;
                    float u3 = u * u * u;
                    t = tPeak + (span * u3);
                    weight = span * 3.0 * u * u / count;
                }

                vec3 point = origin + (dir * t);
                float radiusHere = length(point);
                float height = max(radiusHere - radius, 0.0);

                float rayleighScaleHeight;
                float densityRayleigh = densityScaleClamped * SkyAirDensity(height, rayleighScaleHeight);
                float densityMie = densityScaleClamped * exp(-height / SkyMieScaleHeight);

                // Midpoint optical depth along the view ray up to this sample.
                float sampleTauRayleigh = viewTauRayleigh + (densityRayleigh * weight * 0.5);
                float sampleTauMie = viewTauMie + (densityMie * weight * 0.5);
                vec3 viewTransmittance = exp(
                    -((SkyRayleighCoefficient * sampleTauRayleigh) + vec3(SkyMieCoefficient * sampleTauMie))
                );

                // Sun transmittance from the sample: the vertical column above it is density * scale height; the
                // slant air mass uses the usual secant approximation with a small horizon softener so the
                // terminator turns orange instead of snapping to black.
                float sunCosine = radiusHere > 1.0e-3
                    ? dot(point / radiusHere, sun)
                    : dot(up, sun);
                float horizonFade = smoothstep(-0.10, 0.05, sunCosine);
                float airMass = min(1.0 / max(sunCosine + 0.05, 0.05), 20.0);
                float sunTauRayleigh = rayleighScaleHeight * densityRayleigh * airMass;
                float sunTauMie = SkyMieScaleHeight * densityMie * airMass;
                vec3 sunTransmittance = exp(
                    -((SkyRayleighCoefficient * sunTauRayleigh) + vec3(SkyMieCoefficient * sunTauMie))
                ) * horizonFade;

                vec3 scattering = (SkyRayleighCoefficient * (densityRayleigh * phaseRayleigh))
                    + vec3(SkyMieCoefficient * densityMie * phaseMie);

                inscatter += viewTransmittance * sunTransmittance * scattering * weight;

                viewTauRayleigh += densityRayleigh * weight;
                viewTauMie += densityMie * weight;
            }

            transmittance = exp(
                -((SkyRayleighCoefficient * viewTauRayleigh) + vec3(SkyMieCoefficient * viewTauMie))
            );

            return inscatter * sunRadiance * SkyScatteringGain;
        }

        // What the environment maps are baked from: a sea-level column of air around a canonical planet, with
        // the sun in it. Must stay in sync with what the composite pass draws at altitude 0 and density 1.
        vec3 SkyAtmosphere(vec3 direction, vec3 sunDirection)
        {
            vec3 transmittance;
            vec3 sunRadiance = vec3(1.0, 0.97, 0.92) * 3.0;
            vec3 scattered = SkyAtmosphereScattering(
                direction,
                sunDirection,
                sunRadiance,
                vec3(0.0, 1.0, 0.0),
                6371000.0,
                0.0,
                1.0,
                -1.0,
                transmittance
            );

            return (SkySunDisc(direction, sunDirection, SkySunDefaultAngularRadius, 0.0012) * transmittance)
                + scattered;
        }

        // ── Star field ───────────────────────────────────────────────────────────────────────────────────────
        // Procedural stars over the same equirectangular parameterisation. Two layers: a coarse one for the handful
        // of bright, blooming stars and a fine one for the dust between them. Each grid cell holds at most one star
        // at a jittered position, and the radius is derived from the pixel size, so a star is about two pixels
        // across at any resolution instead of a blob or a sub-pixel flicker.
        vec3 SkyStarHash(vec2 cell, float layer)
        {
            vec3 p = vec3(cell, (cell.x * 0.37) + (cell.y * 57.0) + (layer * 19.0));
            p = fract(p * vec3(0.1031, 0.1030, 0.0973));
            p += dot(p, p.yxz + 33.33);
            return fract((p.xxy + p.yxx) * p.zyx);
        }

        vec3 SkyStars(vec3 direction, float pixelSize)
        {
            vec2 uv = DirectionToEquirect(direction);

            // The vertical axis spans PI radians over the height, so one pixel is this much uv, and it is also the
            // unit the star radius below is measured in once it is scaled by the cell count.
            float pixel = max(pixelSize, 1.0e-6);

            // The equirect grid packs the same number of cells into less solid angle near the poles; scaling the
            // acceptance by sin(theta) keeps the star density even instead of bunching them at the zenith.
            float sinTheta = length(direction.xz);

            vec3 total = vec3(0.0);

            for (int layer = 0; layer < 2; layer++)
            {
                float cells = 96.0 * exp2(float(layer));
                vec2 grid = vec2(cells * 2.0, cells);
                vec2 scaled = uv * grid;
                vec2 cell = floor(scaled);

                vec3 random = SkyStarHash(cell, float(layer));

                // Sparse cells: most of the sky is empty. The fine layer is denser because its stars are fainter.
                float acceptance = (layer == 0 ? 0.045 : 0.020) * sinTheta;
                if (random.z >= acceptance)
                    continue;

                vec2 offset = scaled - (cell + random.xy);
                float radius = max((0.55 + (0.75 * random.x)) * pixel * grid.y, 1.0e-5);
                float core = 1.0 - smoothstep(0.0, radius, length(offset));

                // Bright stars read white-blue, the faint ones slightly warm. Magnitudes are cubed so the field is
                // mostly faint dust with a handful of bright stars, which is what keeps it from looking like snow:
                // only the coarse layer's brightest few climb above the bloom threshold.
                float magnitude = pow(random.x, 3.0);
                vec3 tint = mix(vec3(0.72, 0.82, 1.0), vec3(1.0, 0.86, 0.68), random.y);
                float brightness = layer == 0 ? 2.4 : 0.55;
                total += tint * (core * core * brightness * (0.10 + (0.90 * magnitude)));
            }

            return total;
        }
        """;

    /// <summary>
    ///     Shared prologue of the three IBL bake stages. Everything is procedural: the sky function, the
    ///     direction mapping and the sampling helpers are ports of the CPU versions that used to bake these
    ///     maps, so the result is equivalent but orders of magnitude faster. Push constants carry the sun
    ///     direction and the per-stage parameters, so the bake needs no descriptor sets at all.
    /// </summary>
    private const string IblBakeHead = """

        layout(location = 0) in vec2 vNdc;

        layout(push_constant) uniform Bake
        {
            vec4 sunDirection;  // xyz: unit vector towards the sun
            vec4 params;        // x: roughness, y: sample count, z/w: reserved
        } bake;

        layout(location = 0) out vec4 outColor;

        // Matches IblMaps.DirectionFromUv: v = 0 is the bottom of the map (nadir), v = 1 the zenith.
        vec3 DirectionFromUv(vec2 uv)
        {
            float phi = (uv.x - 0.5) * 2.0 * SkyPI;
            float theta = (1.0 - uv.y) * SkyPI;
            float sinTheta = sin(theta);
            return vec3(sinTheta * cos(phi), cos(theta), sinTheta * sin(phi));
        }

        float RadicalInverseVdC(uint bits)
        {
            bits = (bits << 16u) | (bits >> 16u);
            bits = ((bits & 0x55555555u) << 1u) | ((bits & 0xAAAAAAAAu) >> 1u);
            bits = ((bits & 0x33333333u) << 2u) | ((bits & 0xCCCCCCCCu) >> 2u);
            bits = ((bits & 0x0F0F0F0Fu) << 4u) | ((bits & 0xF0F0F0F0u) >> 4u);
            bits = ((bits & 0x00FF00FFu) << 8u) | ((bits & 0xFF00FF00u) >> 8u);
            return float(bits) * 2.3283064365386963e-10;
        }

        vec2 Hammersley(int index, int count)
        {
            return vec2(float(index) / float(count), RadicalInverseVdC(uint(index)));
        }

        vec3 TangentToWorld(vec3 normal, vec3 local)
        {
            vec3 up = abs(normal.z) < 0.999 ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);
            vec3 tangent = normalize(cross(up, normal));
            vec3 bitangent = cross(normal, tangent);
            return normalize((tangent * local.x) + (bitangent * local.y) + (normal * local.z));
        }

        vec3 ImportanceSampleGgx(vec2 xi, vec3 normal, float roughness)
        {
            float a = roughness * roughness;
            float phi = 2.0 * SkyPI * xi.x;
            float cosTheta = sqrt((1.0 - xi.y) / (1.0 + (((a * a) - 1.0) * xi.y)));
            float sinTheta = sqrt(max(0.0, 1.0 - (cosTheta * cosTheta)));

            vec3 local = vec3(sinTheta * cos(phi), sinTheta * sin(phi), cosTheta);
            return TangentToWorld(normal, local);
        }

        vec3 CosineSampleHemisphere(vec2 xi)
        {
            float phi = 2.0 * SkyPI * xi.x;
            float radius = sqrt(xi.y);
            return vec3(radius * cos(phi), radius * sin(phi), sqrt(max(0.0, 1.0 - xi.y)));
        }
        """;

    private const string IblBakeSkyBody = """
        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;
            outColor = vec4(SkyAtmosphere(DirectionFromUv(uv), bake.sunDirection.xyz), 1.0);
        }
        """;

    private const string IblBakeIrradianceBody = """
        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;
            vec3 normal = DirectionFromUv(uv);
            int sampleCount = int(bake.params.y);

            vec3 sum = vec3(0.0);
            for (int i = 0; i < sampleCount; i++)
            {
                vec2 xi = Hammersley(i, sampleCount);
                vec3 direction = TangentToWorld(normal, CosineSampleHemisphere(xi));
                sum += SkyAtmosphere(direction, bake.sunDirection.xyz);
            }

            outColor = vec4(sum / float(sampleCount), 1.0);
        }
        """;

    private const string IblBakePrefilterBody = """
        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;
            vec3 normal = DirectionFromUv(uv);
            float roughness = bake.params.x;
            int sampleCount = int(bake.params.y);

            vec3 sum = vec3(0.0);
            float weight = 0.0;

            for (int i = 0; i < sampleCount; i++)
            {
                vec2 xi = Hammersley(i, sampleCount);
                vec3 halfVector = ImportanceSampleGgx(xi, normal, roughness);
                vec3 direction = normalize((halfVector * (2.0 * dot(normal, halfVector))) - normal);

                float nDotL = dot(normal, direction);
                if (nDotL <= 0.0)
                    continue;

                sum += SkyAtmosphere(direction, bake.sunDirection.xyz) * nDotL;
                weight += nDotL;
            }

            if (weight > 0.0)
                sum /= weight;

            outColor = vec4(sum, 1.0);
        }
        """;

    public static readonly string IblBakeSky = string.Join(
        Environment.NewLine + Environment.NewLine,
        SkyPrelude,
        IblBakeHead,
        IblBakeSkyBody
    );

    public static readonly string IblBakeIrradiance = string.Join(
        Environment.NewLine + Environment.NewLine,
        SkyPrelude,
        IblBakeHead,
        IblBakeIrradianceBody
    );

    public static readonly string IblBakePrefilter = string.Join(
        Environment.NewLine + Environment.NewLine,
        SkyPrelude,
        IblBakeHead,
        IblBakePrefilterBody
    );

    /// <summary>
    ///     Screen-space reflection pass: marches a ray per reflective pixel through the depth buffer and samples
    ///     the resolved scene colour on a hit. The depth sampler type follows the scene's sample count, exactly
    ///     like the particle pass; the scene alpha carries the per-material opt-in written by the PBR pass.
    /// </summary>
    private const string SsReflectionFragmentHead = """
        #version 450

        layout(location = 0) in vec2 vNdc;

        layout(set = 0, binding = 8) uniform sampler2D sceneColor;

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif

        layout(location = 0) out vec4 outColor;
        """;

    private const string SsReflectionFragmentBody = """
        vec2 SceneResolution()
        {
        #if MSAA_DEPTH
            return vec2(textureSize(sceneDepth));
        #else
            return vec2(textureSize(sceneDepth, 0));
        #endif
        }

        float FetchDepth(vec2 uv)
        {
            ivec2 resolution = ivec2(SceneResolution());
            ivec2 pixel = clamp(ivec2(uv * vec2(resolution)), ivec2(0), resolution - ivec2(1));
            return texelFetch(sceneDepth, pixel, 0).r;
        }

        vec3 WorldFromDepth(vec2 uv, float depth)
        {
            vec4 clip = vec4((uv * 2.0) - 1.0, depth, 1.0);
            vec4 world = frame.invViewProj * clip;
            return world.xyz / world.w;
        }

        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;

            // The scene alpha carries the opt-in mask written by the PBR pass.
            if (textureLod(sceneColor, uv, 0.0).a < 0.99)
            {
                outColor = vec4(0.0);
                return;
            }

            float depth = FetchDepth(uv);
            if (depth <= 0.0)
            {
                outColor = vec4(0.0);
                return;
            }

            vec3 world = WorldFromDepth(uv, depth);
            vec3 toEye = normalize(frame.cameraPosition.xyz - world);

            // The depth buffer has no normals, so use the derivatives of the reconstructed position.
            vec3 normal = normalize(cross(dFdx(world), dFdy(world)));
            if (dot(normal, toEye) < 0.0)
                normal = -normal;

            // A surface facing the camera reflects away from it: nothing to march.
            if (dot(normal, toEye) > 0.92)
            {
                outColor = vec4(0.0);
                return;
            }

            vec3 direction = reflect(-toEye, normal);

            float stepLength = 0.15;
            vec3 position = world + (normal * 0.03);

            for (int i = 0; i < 40; i++)
            {
                position += direction * stepLength;
                stepLength *= 1.12;

                vec4 clip = frame.viewProj * vec4(position, 1.0);
                if (clip.w <= 0.0)
                    break;

                vec2 sampleUv = (clip.xy / clip.w) * 0.5 + 0.5;
                if (any(lessThan(sampleUv, vec2(0.0))) || any(greaterThan(sampleUv, vec2(1.0))))
                    break;

                float sampledDepth = FetchDepth(sampleUv);
                vec3 sampledWorld = WorldFromDepth(sampleUv, sampledDepth);

                float rayDistance = length(position - frame.cameraPosition.xyz);
                float sceneDistance = length(sampledWorld - frame.cameraPosition.xyz);
                float thickness = 0.8 + (rayDistance * 0.1);

                if (rayDistance > sceneDistance && (rayDistance - sceneDistance) < thickness)
                {
                    // Fade to zero at the screen edges: rays that leave the screen have no information.
                    float edge = min(min(sampleUv.x, 1.0 - sampleUv.x), min(sampleUv.y, 1.0 - sampleUv.y));
                    float confidence = smoothstep(0.0, 0.12, edge);
                    outColor = vec4(textureLod(sceneColor, sampleUv, 0.0).rgb, confidence);
                    return;
                }
            }

            outColor = vec4(0.0);
        }
        """;

    /// <summary>SSR fragment stage for the scene's sample count (same depth-sampler split as the particles).</summary>
    public static string SsReflectionFragment(bool multisampledDepth)
    {
        var head = SsReflectionFragmentHead.Replace(
            "#version 450",
            multisampledDepth ? "#version 450\n#define MSAA_DEPTH 1" : "#version 450\n#define MSAA_DEPTH 0"
        );

        return string.Join(Environment.NewLine + Environment.NewLine, head, FrameBlock, SsReflectionFragmentBody);
    }


    /// <summary>Shared head of the three bloom stages: each one reads the previous chain level from set 1.</summary>
    private const string BloomFragmentHead = """
        #version 450

        layout(location = 0) in vec2 vNdc;

        layout(set = 1, binding = 0) uniform sampler2D sourceMap;

        layout(location = 0) out vec4 outColor;
        """;

    /// <summary>Thresholds the HDR image into the half-resolution chain. Runs once per frame.</summary>
    private const string BloomPrefilterFragmentBody = """
        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;

            // Exposure first: bloom threshold and intensity are authored in display-referred units, so the
            // scene exposure has to be applied here rather than only in the composite.
            vec3 color = textureLod(sourceMap, uv, 0.0).rgb * frame.postParams.x;

            float luma = dot(color, vec3(0.2126, 0.7152, 0.0722));
            float threshold = frame.bloomParams.x;
            float knee = max(frame.bloomParams.y, 1e-3);

            // Soft knee: a hard cut makes highlights pop in and out as a material crosses the threshold.
            float soft = clamp(luma - threshold + knee, 0.0, 2.0 * knee);
            soft = (soft * soft) / (4.0 * knee);
            float contribution = max(soft, luma - threshold) / max(luma, 1e-4);

            outColor = vec4(color * contribution, 1.0);
        }
        """;

    /// <summary>13-tap box downsample (the Call of Duty filter): wide enough to hide the pixel grid.</summary>
    private const string BloomDownFragmentBody = """
        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;
            vec2 texel = 1.0 / vec2(textureSize(sourceMap, 0));

            vec3 a = textureLod(sourceMap, uv + (texel * vec2(-2.0, 2.0)), 0.0).rgb;
            vec3 b = textureLod(sourceMap, uv + (texel * vec2(0.0, 2.0)), 0.0).rgb;
            vec3 c = textureLod(sourceMap, uv + (texel * vec2(2.0, 2.0)), 0.0).rgb;
            vec3 d = textureLod(sourceMap, uv + (texel * vec2(-2.0, 0.0)), 0.0).rgb;
            vec3 e = textureLod(sourceMap, uv, 0.0).rgb;
            vec3 f = textureLod(sourceMap, uv + (texel * vec2(2.0, 0.0)), 0.0).rgb;
            vec3 g = textureLod(sourceMap, uv + (texel * vec2(-2.0, -2.0)), 0.0).rgb;
            vec3 h = textureLod(sourceMap, uv + (texel * vec2(0.0, -2.0)), 0.0).rgb;
            vec3 i = textureLod(sourceMap, uv + (texel * vec2(2.0, -2.0)), 0.0).rgb;
            vec3 j = textureLod(sourceMap, uv + (texel * vec2(-1.0, 1.0)), 0.0).rgb;
            vec3 k = textureLod(sourceMap, uv + (texel * vec2(1.0, 1.0)), 0.0).rgb;
            vec3 l = textureLod(sourceMap, uv + (texel * vec2(-1.0, -1.0)), 0.0).rgb;
            vec3 m = textureLod(sourceMap, uv + (texel * vec2(1.0, -1.0)), 0.0).rgb;

            vec3 color = (e * 0.125)
                + ((a + c + g + i) * 0.03125)
                + ((b + d + f + h) * 0.0625)
                + ((j + k + l + m) * 0.125);

            outColor = vec4(color, 1.0);
        }
        """;

    /// <summary>9-tap tent upsample, blended additively into the level below.</summary>
    private const string BloomUpFragmentBody = """
        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;
            vec2 texel = 1.0 / vec2(textureSize(sourceMap, 0));

            vec3 color = vec3(0.0);
            color += textureLod(sourceMap, uv + (texel * vec2(-1.0, -1.0)), 0.0).rgb * 0.0625;
            color += textureLod(sourceMap, uv + (texel * vec2(0.0, -1.0)), 0.0).rgb * 0.125;
            color += textureLod(sourceMap, uv + (texel * vec2(1.0, -1.0)), 0.0).rgb * 0.0625;
            color += textureLod(sourceMap, uv + (texel * vec2(-1.0, 0.0)), 0.0).rgb * 0.125;
            color += textureLod(sourceMap, uv, 0.0).rgb * 0.25;
            color += textureLod(sourceMap, uv + (texel * vec2(1.0, 0.0)), 0.0).rgb * 0.125;
            color += textureLod(sourceMap, uv + (texel * vec2(-1.0, 1.0)), 0.0).rgb * 0.0625;
            color += textureLod(sourceMap, uv + (texel * vec2(0.0, 1.0)), 0.0).rgb * 0.125;
            color += textureLod(sourceMap, uv + (texel * vec2(1.0, 1.0)), 0.0).rgb * 0.0625;

            outColor = vec4(color, 1.0);
        }
        """;

    public static readonly string BloomPrefilterFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        BloomFragmentHead,
        FrameBlock,
        BloomPrefilterFragmentBody
    );

    public static readonly string BloomDownFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        BloomFragmentHead,
        FrameBlock,
        BloomDownFragmentBody
    );

    public static readonly string BloomUpFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        BloomFragmentHead,
        FrameBlock,
        BloomUpFragmentBody
    );

    /// <summary>Two vec4s per particle, matching <c>TSP.Render.ParticleInstance</c> byte for byte.</summary>
    private const string ParticleBlock = """
        struct Particle
        {
            vec4 positionAndSize;  // xyz: world position, w: diameter in metres
            vec4 colorAndAlpha;    // rgb: linear colour (may exceed 1), a: opacity
        };
        """;

    private const string ParticleVertexHead = """
        #version 450

        layout(location = 0) out vec2 vCorner;
        layout(location = 1) out vec4 vColor;
        layout(location = 2) out vec3 vWorldPosition;
        """;

    private const string ParticleVertexBody = """
        layout(set = 0, binding = 9) readonly buffer Particles
        {
            Particle particles[];
        } particleBuffer;

        void main()
        {
            // Two triangles per particle, generated from the vertex index; nothing is bound as a vertex buffer.
            vec2 corners[6] = vec2[6](
                vec2(-1.0, -1.0), vec2(1.0, -1.0), vec2(-1.0, 1.0),
                vec2(-1.0, 1.0), vec2(1.0, -1.0), vec2(1.0, 1.0)
            );

            Particle particle = particleBuffer.particles[gl_InstanceIndex];
            vec2 corner = corners[gl_VertexIndex];

            // Billboard in the camera's right/up basis; that basis is orthonormal, so no view matrix is needed.
            vec3 world = particle.positionAndSize.xyz
                + (((frame.cameraRight.xyz * corner.x) + (frame.cameraUp.xyz * corner.y))
                   * (particle.positionAndSize.w * 0.5));

            vCorner = corner;
            vColor = particle.colorAndAlpha;
            vWorldPosition = world;

            gl_Position = frame.viewProj * vec4(world, 1.0);
        }
        """;

    /// <summary>
    ///     The depth sampler type depends on the scene's sample count: a multisampled depth image needs
    ///     <c>sampler2DMS</c> and cannot be sampled as <c>sampler2D</c>. The fetch itself is identical.
    /// </summary>
    private const string ParticleFragmentHead = """
        #version 450

        layout(location = 0) in vec2 vCorner;
        layout(location = 1) in vec4 vColor;
        layout(location = 2) in vec3 vWorldPosition;

        layout(location = 0) out vec4 outColor;

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif
        """;

    private const string ParticleFragmentBody = """
        // textureSize() has no LOD argument for multisampled samplers, hence the two helpers.
        vec2 SceneResolution()
        {
        #if MSAA_DEPTH
            return vec2(textureSize(sceneDepth));
        #else
            return vec2(textureSize(sceneDepth, 0));
        #endif
        }

        // Soft particles: a billboard that intersects geometry fades out instead of ending on a hard line.
        // The opaque depth is read back through the inverse view-projection and compared in metres.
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

        void main()
        {
            // Round soft sprite: hard quad corners would read as squares, especially once additive.
            float radius = length(vCorner);
            float falloff = smoothstep(1.0, 0.0, radius);
            float core = falloff * falloff;

            float softDistance = max(frame.effectParams.x, 1e-3);
            float fragmentDistance = length(vWorldPosition - frame.cameraPosition.xyz);
            float soft = clamp((SceneDistance() - fragmentDistance) / softDistance, 0.0, 1.0);

            // Premultiplied additive output: the colour is scaled by opacity, then accumulated one-to-one.
            float alpha = vColor.a * core * soft;
            outColor = vec4(vColor.rgb * alpha, alpha);
        }
        """;

    public static readonly string ParticleVertex = string.Join(
        Environment.NewLine + Environment.NewLine,
        ParticleVertexHead,
        FrameBlock,
        ParticleBlock,
        ParticleVertexBody
    );

    /// <summary>
    ///     Builds the particle fragment stage for the scene's sample count. The only difference is the depth
    ///     sampler type: a multisampled depth image cannot be declared as <c>sampler2D</c>.
    /// </summary>
    public static string ParticleFragment(bool multisampledDepth)
    {
        var head = ParticleFragmentHead.Replace(
            "#version 450",
            multisampledDepth ? "#version 450\n#define MSAA_DEPTH 1" : "#version 450\n#define MSAA_DEPTH 0"
        );

        return string.Join(Environment.NewLine + Environment.NewLine, head, FrameBlock, ParticleFragmentBody);
    }

    /// <summary>
    ///     Fragment stage of the point shadow pass only. The directional pass has no fragment shader at all:
    ///     a shader that writes <c>gl_FragDepth</c> would turn off the rasteriser's early depth test and its
    ///     polygon offset, which the sun's 2048px map relies on.
    /// </summary>
    private const string PointShadowFragmentBody = """
        layout(location = 0) in vec3 vShadowWorld;

        void main()
        {
            // Point lights store distance/range as a linear depth, the way Unity and UE do it, so the
            // comparison is a plain "<" against length(lightToFragment)/range with no unprojection.
            int index = int(frame.pointShadowParams.x);
            float range = max(frame.lights[index].directionAndRange.w, 1.0);
            float distance = length(vShadowWorld - frame.lights[index].positionAndType.xyz);
            gl_FragDepth = clamp(distance / range, 0.0, 1.0);
        }
        """;

    public static readonly string PointShadowFragment =
        string.Join(Environment.NewLine + Environment.NewLine, PointShadowFragmentHead, FrameBlock, PointShadowFragmentBody);

    private const string PointShadowFragmentHead = """
        #version 450
        """;

    public static readonly string ShadowVertex =
        string.Join(Environment.NewLine + Environment.NewLine, ShadowVertexHead, FrameBlock, PushBlock, ShadowVertexBody);

    /// <summary>
    ///     Alpha-masked shadow caster. The plain sun shadow pipeline has no fragment stage (that is what keeps the
    ///     rasteriser's early depth and polygon offset working); masked materials need one so they can discard
    ///     the sub-cutoff fragments instead of casting a solid silhouette.
    /// </summary>
    private const string ShadowMaskedVertexHead = """
        #version 450

        layout(location = 0) in vec3 position;
        layout(location = 2) in vec2 uv;
        """;

    private const string ShadowMaskedVertexBody = """
        layout(location = 0) out vec3 vShadowWorld;
        layout(location = 1) out vec2 vUv;

        void main()
        {
            int index = pc.shadowMatrixIndex;
            mat4 shadowViewProj = index >= 0
                ? frame.pointShadowMatrices[index]
                : frame.shadowViewProj[min(-index - 1, 3)];

            vShadowWorld = (pc.model * vec4(position, 1.0)).xyz;
            vUv = uv;

            gl_Position = shadowViewProj * pc.model * vec4(position, 1.0);
        }
        """;

    private const string ShadowMaskedFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vShadowWorld;
        layout(location = 1) in vec2 vUv;

        layout(set = 0, binding = 2) uniform sampler2D materialTextures[128];
        """;

    private const string ShadowMaskedFragmentBody = """
        void main()
        {
            float alpha = pc.baseColor.a;
            if (pc.baseColorTexture >= 0)
                alpha *= texture(materialTextures[pc.baseColorTexture], vUv).a;

            if ((pc.materialFlags & 3) == 1 && alpha < pc.alphaCutoff)
                discard;
        }
        """;

    public static readonly string ShadowMaskedVertex = string.Join(
        Environment.NewLine + Environment.NewLine,
        ShadowMaskedVertexHead,
        FrameBlock,
        PushBlock,
        ShadowMaskedVertexBody
    );

    public static readonly string ShadowMaskedFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        ShadowMaskedFragmentHead,
        PushBlock,
        ShadowMaskedFragmentBody
    );

    /// <summary>
    ///     Screen-space line overlay. The caller projects on the CPU and supplies the depth value it wants the
    ///     line tested against, so orbit lines behind a planet disappear without the renderer knowing what an
    ///     orbit is.
    /// </summary>
    private const string LineVertex = """
        #version 450

        layout(location = 0) in vec2 position;
        layout(location = 1) in float depth;
        layout(location = 2) in vec3 color;

        layout(location = 0) out vec3 vColor;
        layout(location = 1) out float vDepth;

        void main()
        {
            // position is already in NDC; Vulkan's clip-space z is the depth buffer value, so no matrix.
            gl_Position = vec4(position, depth, 1.0);
            vColor = color;
            vDepth = depth;
        }
        """;

    private const string LineFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vColor;
        layout(location = 1) in float vDepth;

        #if MSAA_DEPTH
        layout(set = 0, binding = 10) uniform sampler2DMS sceneDepth;
        #else
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        #endif

        layout(location = 0) out vec4 outColor;

        void main()
        {
            ivec2 pixel = ivec2(gl_FragCoord.xy);

        #if MSAA_DEPTH
            // Reversed-Z: the nearest covered sample is the largest value.
            float sceneDepthValue = max(
                max(texelFetch(sceneDepth, pixel, 0).r, texelFetch(sceneDepth, pixel, 1).r),
                max(texelFetch(sceneDepth, pixel, 2).r, texelFetch(sceneDepth, pixel, 3).r)
            );
        #else
            float sceneDepthValue = texelFetch(sceneDepth, pixel, 0).r;
        #endif

            // Occluded lines are dropped instead of blended: the overlay is used for orbit charts and markers,
            // where a line that should be behind a planet must simply not be there. Reversed-Z: larger depth is
            // nearer, so the line is hidden when its value is the smaller one. The tolerance is relative — at
            // orbit distances a depth value is ~1e-7, so an absolute 1e-6 epsilon would disable occlusion entirely.
            if (vDepth < sceneDepthValue * 0.9999)
                discard;

            outColor = vec4(vColor, 1.0);
        }
        """;

    public static readonly string LineVertexSource = LineVertex;

    public static string LineFragment(bool multisampledDepth)
    {
        var head = LineFragmentHead.Replace(
            "#version 450",
            multisampledDepth ? "#version 450\n#define MSAA_DEPTH 1" : "#version 450\n#define MSAA_DEPTH 0"
        );

        return head;
    }
}
