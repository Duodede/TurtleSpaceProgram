namespace ProjectTurtle.Render;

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
///         <see cref="CompositeFragment" /> applies exposure, ACES and the sRGB transfer to the swapchain. That
///         split is what lets sun highlights, emissive materials and additive particles exceed 1 and survive.
///     </para>
/// </summary>
internal static class ShaderSources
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
            mat4 lightViewProj;
            vec4 cameraPosition;
            vec4 shadowParams;   // x: 1/shadowMapSize, y: strength, z: bias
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

            // x: exposure applied by the composite pass, y: 1/width, z: 1/height, w: unused.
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
        } frame;
        """;

    private const string PushBlock = """
        layout(push_constant) uniform Push
        {
            mat4 model;
            vec4 baseColor;
            vec3 emissive;
            float metallic;
            float roughness;
            int baseColorTexture;
            int metallicRoughnessTexture;
            int normalTexture;
            float normalScale;
            int shadowMatrixIndex; // -1 = directional/sun, 0..5 = cube face of the point light or probe
            int materialFlags;     // bits 0-1: alpha mode; bit 2: planar reflection; bit 3: reflection probe
            float alphaCutoff;     // coverage threshold for masked materials
        } pc;
        """;

    private const string PbrVertexHead = """
        #version 450

        layout(location = 0) in vec3 position;
        layout(location = 1) in vec3 normal;
        layout(location = 2) in vec2 uv;
        layout(location = 3) in vec4 tangent;
        """;

    private const string PbrVertexBody = """
        layout(location = 0) out vec3 vWorldPosition;
        layout(location = 1) out vec3 vNormal;
        layout(location = 2) out vec2 vUv;
        layout(location = 3) out vec4 vTangent;

        void main()
        {
            vec4 world = pc.model * vec4(position, 1.0);

            vWorldPosition = world.xyz;
            // Uniform scale only for now; a non-uniform scale would need the inverse transpose.
            vNormal = mat3(pc.model) * normal;
            vUv = uv;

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
        """;

    private const string PbrFragmentBody = """
        layout(set = 0, binding = 1) uniform sampler2D shadowMap;

        // Material textures. Fixed size because the descriptor array is fixed; -1 means "not bound".
        layout(set = 0, binding = 2) uniform sampler2D materialTextures[16];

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

        float SampleShadow(vec3 worldPosition, float nDotL)
        {
            vec4 lightSpace = frame.lightViewProj * vec4(worldPosition, 1.0);
            vec3 projected = lightSpace.xyz / lightSpace.w;

            if (projected.z <= 0.0 || projected.z >= 1.0)
                return 1.0;

            vec2 uv = projected.xy * 0.5 + 0.5;
            if (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0))))
                return 1.0;

            float bias = frame.shadowParams.z + (1.0 - nDotL) * 0.0015;
            float texel = frame.shadowParams.x;
            float occluded = 0.0;

            // 5x5 PCF: 25 taps take the staircase off a 2048 map without making the penumbra mushy.
            for (int x = -2; x <= 2; x++)
            for (int y = -2; y <= 2; y++)
            {
                float stored = texture(shadowMap, uv + vec2(x, y) * texel).r;
                occluded += (projected.z - bias) > stored ? 0.0 : 1.0;
            }

            float lit = occluded / 25.0;
            return mix(1.0, lit, frame.shadowParams.y);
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
        // ProjectTurtle.Render.PointShadow.FaceUv, and assumes the face is stored unflipped: the point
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

        void main()
        {
            // The mirror pass draws the scene from below the plane; anything at or under the plane would be
            // the floor (or geometry below it) reflecting into itself, so it is clipped there.
            if (frame.mirrorParams.y > 0.5 && vWorldPosition.y < frame.mirrorParams.x + 1e-3)
                discard;

            vec3 n = normalize(vNormal);
            vec3 v = normalize(frame.cameraPosition.xyz - vWorldPosition);

            vec3 baseColor = pc.baseColor.rgb;
            float alpha = pc.baseColor.a;
            if (pc.baseColorTexture >= 0)
            {
                vec4 sampled = texture(materialTextures[pc.baseColorTexture], vUv);
                baseColor *= sampled.rgb;
                alpha *= sampled.a;
            }

            // Masked materials keep depth writes but drop sub-cutoff coverage; blended materials are drawn by
            // the blend pipeline, which consumes the alpha written at the end.
            int alphaMode = pc.materialFlags & 3;
            if (alphaMode == 1 && alpha < pc.alphaCutoff)
                discard;

            float metallic = pc.metallic;
            float roughness = pc.roughness;
            if (pc.metallicRoughnessTexture >= 0)
            {
                // glTF packs occlusion/roughness/metallic into one texture.
                vec4 packed = texture(materialTextures[pc.metallicRoughnessTexture], vUv);
                roughness *= packed.g;
                metallic *= packed.b;
            }

            if (pc.normalTexture >= 0)
            {
                // Gram-Schmidt the interpolated tangent against the normal, then rebuild the bitangent.
                vec3 tangent = normalize(vTangent.xyz - (n * dot(n, vTangent.xyz)));
                vec3 bitangent = cross(n, tangent) * vTangent.w;

                vec3 sampled = (texture(materialTextures[pc.normalTexture], vUv).xyz * 2.0) - 1.0;
                sampled.xy *= pc.normalScale;
                n = normalize(mat3(tangent, bitangent, n) * sampled);
            }

            metallic = clamp(metallic, 0.0, 1.0);
            roughness = clamp(roughness, 0.045, 1.0);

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
                    shadow = SampleShadow(vWorldPosition, nDotL);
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
            vec3 irradiance = texture(irradianceMap, DirectionToEquirect(n)).rgb;
            vec3 diffuseIbl = irradiance * baseColor * (1.0 - metallic);

            float maxLod = float(max(textureQueryLevels(prefilteredMap) - 1, 0));
            vec3 prefiltered = textureLod(prefilteredMap, DirectionToEquirect(reflection), roughness * maxLod).rgb;

            // A polished metal is a mirror, and its reflections are only as sharp as the texture it reads. The
            // prefiltered chain's base level is deliberately small, so at low roughness the raw sky carries
            // more detail; fade it in there and keep the GGX chain for everything rougher.
            float mirrorMix = 1.0 - smoothstep(0.08, 0.35, roughness);
            vec3 mirror = textureLod(skyMap, DirectionToEquirect(reflection), 0.0).rgb;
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

            color += diffuseIbl + specularIbl + (frame.ambient.rgb * baseColor * (1.0 - metallic));

            color += pc.emissive;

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
            mat4 shadowViewProj = pc.shadowMatrixIndex >= 0
                ? frame.pointShadowMatrices[pc.shadowMatrixIndex]
                : frame.lightViewProj;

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
            multisampledDepth ? "#version 450\n#define MSAA_DEPTH 1" : "#version 450\n#define MSAA_DEPTH 0"
        );

        return string.Join(Environment.NewLine + Environment.NewLine, head, FrameBlock, PushBlock, PbrFragmentBody);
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

    private const string SkyFragmentHead = """
        #version 450

        layout(location = 0) in vec2 vNdc;

        layout(set = 0, binding = 6) uniform sampler2D skyMap;

        layout(location = 0) out vec4 outColor;

        const float PI = 3.14159265359;

        vec2 DirectionToEquirect(vec3 dir)
        {
            return vec2(
                atan(dir.z, dir.x) * (0.5 / PI) + 0.5,
                1.0 - acos(clamp(dir.y, -1.0, 1.0)) / PI
            );
        }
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

            // Explicit LOD 0: the equirect u wraps from +PI to -PI behind the camera, and letting the hardware
            // pick a mip from those derivatives draws a seam down the sky.
            // Linear HDR: the sun disc and the bright horizon are far above 1 and are compressed by the
            // composite pass rather than clipped here.
            outColor = vec4(textureLod(skyMap, DirectionToEquirect(direction), 0.0).rgb, 1.0);
        }
        """;

    public static readonly string SkyVertex =
        string.Join(Environment.NewLine + Environment.NewLine, FullscreenVertexHead, FrameBlock, FullscreenVertexBody);

    /// <summary>
    ///     Sky for the reflection probe capture. Each face layer is filled by evaluating the sky along the
    ///     direction the cube-face mapping assigns to that texel, so the probe is sampled with the same
    ///     <c>CubeFace</c> helper the point shadow pass uses. The face index arrives in the push constant.
    /// </summary>
    private const string ProbeSkyFragmentHead = """
        #version 450

        layout(location = 0) in vec2 vNdc;

        layout(set = 0, binding = 6) uniform sampler2D skyMap;

        layout(location = 0) out vec4 outColor;

        const float PI = 3.14159265359;

        vec2 DirectionToEquirect(vec3 dir)
        {
            return vec2(
                atan(dir.z, dir.x) * (0.5 / PI) + 0.5,
                1.0 - acos(clamp(dir.y, -1.0, 1.0)) / PI
            );
        }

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
            outColor = vec4(textureLod(skyMap, DirectionToEquirect(direction), 0.0).rgb, 1.0);
        }
        """;

    public static readonly string ProbeSkyFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        ProbeSkyFragmentHead,
        FrameBlock,
        PushBlock,
        ProbeSkyFragmentBody
    );

    public static readonly string SkyFragment =
        string.Join(Environment.NewLine + Environment.NewLine, SkyFragmentHead, FrameBlock, SkyFragmentBody);

    private const string CompositeFragmentHead = """
        #version 450

        layout(location = 0) in vec2 vNdc;

        // Resolved linear HDR scene colour.
        layout(set = 0, binding = 8) uniform sampler2D sceneColor;

        // Additive bloom chain, half resolution.
        layout(set = 1, binding = 0) uniform sampler2D bloomMap;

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

        void main()
        {
            // NDC y = -1 is the top of the target, which is texture row 0, so no flip is needed.
            vec2 uv = (vNdc * 0.5) + 0.5;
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
            hdr = (hdr * (1.0 - clamp(transparent.a, 0.0, 1.0))) + transparent.rgb;

            // Exposure, then bloom: the chain already carries the exposed highlights, so it is added after the
            // exposure multiply and before the tone curve. That keeps bright embers glowing instead of turning
            // into flat white patches.
            vec3 exposed = (hdr * frame.postParams.x)
                + (textureLod(bloomMap, uv, 0.0).rgb * frame.bloomParams.z);

            vec3 mapped = ToneMapAces(exposed);

            // The swapchain format is UNORM, so the sRGB transfer lives here rather than in hardware.
            mapped = pow(clamp(mapped, 0.0, 1.0), vec3(1.0 / 2.2));

            // One code unit of interleaved gradient noise: cheap, and it breaks up banding in the sky and
            // in the broad falloffs the tone curve produces.
            float dither = (fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715)))) - 0.5)
                / 255.0;

            outColor = vec4(mapped + dither, 1.0);
        }
        """;

    public static readonly string CompositeFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        CompositeFragmentHead,
        FrameBlock,
        CompositeFragmentBody
    );

    /// <summary>
    ///     Shared prologue of the three IBL bake stages. Everything is procedural: the sky function, the
    ///     direction mapping and the sampling helpers are ports of the CPU versions that used to bake these
    ///     maps, so the result is equivalent but orders of magnitude faster. Push constants carry the sun
    ///     direction and the per-stage parameters, so the bake needs no descriptor sets at all.
    /// </summary>
    private const string IblBakeHead = """
        #version 450

        layout(location = 0) in vec2 vNdc;

        layout(push_constant) uniform Bake
        {
            vec4 sunDirection;  // xyz: unit vector towards the sun
            vec4 params;        // x: roughness, y: sample count, z/w: reserved
        } bake;

        layout(location = 0) out vec4 outColor;

        const float PI = 3.14159265359;

        // Equirectangular sky: horizon haze, blue zenith, dark ground bounce, one sun disc. Must stay in sync
        // with what the sky pass draws, since the irradiance and prefilter stages integrate the same function.
        vec3 SkyRadiance(vec3 direction)
        {
            vec3 zenith = vec3(0.16, 0.34, 0.68);
            vec3 horizon = vec3(0.62, 0.78, 0.98);
            vec3 ground = vec3(0.32, 0.28, 0.24);

            vec3 color;
            if (direction.y >= 0.0)
            {
                float t = pow(direction.y, 0.65);
                color = mix(horizon, zenith, t);
            }
            else
            {
                float t = pow(-direction.y, 0.5);
                color = mix(horizon, ground, t);
            }

            float alignment = max(0.0, dot(direction, bake.sunDirection.xyz));
            float disc = pow(alignment, 300.0) * 60.0;
            float glow = pow(alignment, 12.0) * 1.2;
            return color + (vec3(1.0, 0.93, 0.82) * (disc + glow));
        }

        // Matches IblMaps.DirectionFromUv: v = 0 is the bottom of the map (nadir), v = 1 the zenith.
        vec3 DirectionFromUv(vec2 uv)
        {
            float phi = (uv.x - 0.5) * 2.0 * PI;
            float theta = (1.0 - uv.y) * PI;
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
            float phi = 2.0 * PI * xi.x;
            float cosTheta = sqrt((1.0 - xi.y) / (1.0 + (((a * a) - 1.0) * xi.y)));
            float sinTheta = sqrt(max(0.0, 1.0 - (cosTheta * cosTheta)));

            vec3 local = vec3(sinTheta * cos(phi), sinTheta * sin(phi), cosTheta);
            return TangentToWorld(normal, local);
        }

        vec3 CosineSampleHemisphere(vec2 xi)
        {
            float phi = 2.0 * PI * xi.x;
            float radius = sqrt(xi.y);
            return vec3(radius * cos(phi), radius * sin(phi), sqrt(max(0.0, 1.0 - xi.y)));
        }
        """;

    private const string IblBakeSkyBody = """
        void main()
        {
            vec2 uv = (vNdc * 0.5) + 0.5;
            outColor = vec4(SkyRadiance(DirectionFromUv(uv)), 1.0);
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
                sum += SkyRadiance(direction);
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

                sum += SkyRadiance(direction) * nDotL;
                weight += nDotL;
            }

            if (weight > 0.0)
                sum /= weight;

            outColor = vec4(sum, 1.0);
        }
        """;

    public static readonly string IblBakeSky = string.Join(
        Environment.NewLine + Environment.NewLine,
        IblBakeHead,
        IblBakeSkyBody
    );

    public static readonly string IblBakeIrradiance = string.Join(
        Environment.NewLine + Environment.NewLine,
        IblBakeHead,
        IblBakeIrradianceBody
    );

    public static readonly string IblBakePrefilter = string.Join(
        Environment.NewLine + Environment.NewLine,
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
            if (depth >= 1.0)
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
        """;
    /// <summary>Push block shared by every plume stage. Layout must match <c>PlumeConstants</c>.</summary>
    private const string PlumePushBlock = """
        layout(push_constant) uniform PlumePush
        {
            vec4 apexLength;
            vec4 axisExitRadius;
            vec4 geometry;
            vec4 thermal;
            vec4 fuelTintSoot;
            vec4 densitySheath;
            vec4 state;
            vec4 distortionSoft;
        } pp;
        """;

    private const string PlumeVolumeVertexBody = """
        layout(location = 0) out vec3 vWorldPosition;

        void main()
        {
            vec3 apex = pp.apexLength.xyz;
            float jetLength = pp.apexLength.w;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float exitRadius = pp.axisExitRadius.w;
            float tanHalfAngle = max(pp.geometry.x, 0.02);

            // Bounding sphere of the jet volume; the quad is built in the camera's screen plane so it always
            // covers the marcher's working set without any per-plume draw state.
            float bound = (exitRadius * 2.0) + (jetLength * (tanHalfAngle + 0.15));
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
        // Conservative ray/sphere clip around the plume's bounding volume.
        bool PlumeRayBounds(vec3 origin, vec3 direction, out float enter, out float leave)
        {
            vec3 apex = pp.apexLength.xyz;
            float jetLength = pp.apexLength.w;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float exitRadius = pp.axisExitRadius.w;
            float tanHalfAngle = max(pp.geometry.x, 0.02);

            float bound = (exitRadius * 2.0) + (jetLength * (tanHalfAngle + 0.15));
            vec3 center = apex + (axis * (jetLength * 0.5));
            vec3 offset = origin - center;

            float b = dot(offset, direction);
            float c = dot(offset, offset) - (bound * bound);
            float discriminant = (b * b) - c;

            if (discriminant <= 0.0)
            {
                enter = 0.0;
                leave = 0.0;
                return false;
            }

            float root = sqrt(discriminant);
            enter = max(-b - root, 0.0);
            leave = -b + root;
            return leave > enter;
        }

        // Emissivity and radiating temperature at one point of the jet.
        //
        // Geometry follows the physics of an underexpanded jet:
        //   - the outer boundary is MONOTONIC: it may neck in briefly when the jet is over-expanded, then it
        //     expands (with only a few percent of turbulent ripple). A sine wave along the whole boundary would
        //     be a sausage, not a jet.
        //   - the shock cells live INSIDE that boundary: the first cell ends in a Mach disk, then reflected
        //     shocks decay, so the bright knots sit on the axis with a radius that shrinks cell by cell.
        float PlumeSample(vec3 position, out float temperature)
        {
            temperature = 0.0;

            vec3 apex = pp.apexLength.xyz;
            float jetLength = pp.apexLength.w;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float exitRadius = pp.axisExitRadius.w;
            float tanHalfAngle = max(pp.geometry.x, 0.02);
            float neck = clamp(pp.geometry.z, 0.0, 0.7);
            float tipFade = clamp(pp.geometry.w, 0.05, 0.9);
            float time = pp.state.z;

            vec3 relative = position - apex;
            float x = dot(relative, axis);
            if (x <= 0.0 || x >= jetLength)
            return 0.0;

            float u = x / jetLength;
            float radius = length(relative - (axis * x));

            // Curl-style advection: a divergence-free-ish swirl built from two noise fields, growing with the
            // downstream distance. Sampling the field through this displacement is what gives the flame its
            // stringy, torn filaments instead of smooth blobs.
            vec3 tangentA = normalize(cross(axis, abs(axis.y) > 0.9 ? vec3(1, 0, 0) : vec3(0, 1, 0)));
            vec3 tangentB = cross(axis, tangentA);
            float swirlTime = time * 1.7;
            float swirlA = PlumeNoise(vec3(u * 3.5, swirlTime, 0.5)) - 0.5;
            float swirlB = PlumeNoise(vec3(u * 3.5, swirlTime + 11.0, 4.5)) - 0.5;
            float swirlAmount = (0.12 + (0.55 * u)) * exitRadius;
            vec3 swirl = ((tangentA * swirlA) + (tangentB * swirlB)) * swirlAmount;

            position -= swirl;
            relative = position - apex;
            x = dot(relative, axis);
            radius = length(relative - (axis * x));
            if (x <= 0.0 || x >= jetLength)
            return 0.0;
            u = x / jetLength;

            // Turbulence: a coarse roll plus a fine filament field, both scrolling downstream. It perturbs the
            // boundary by a few percent, never by a shock-sized amplitude.
            float turbulence = PlumeNoise(vec3(u * 6.0, (u * 9.0) - (time * 6.5), time * 1.1));
            float filaments = PlumeNoise(vec3(radius * 26.0, (u * 38.0) - (time * 26.0), time * 3.1));
            float micro = PlumeNoise(vec3(radius * 62.0, (u * 88.0) - (time * 58.0), time * 5.4));
            filaments = clamp((filaments * 0.65) + (micro * 0.55), 0.0, 1.6);

            // Outer boundary: monotonic expansion, minus a short neck right behind the lip when over-expanded.
            float neckProfile = 1.0 - (neck * (1.0 - smoothstep(0.0, 0.28, u)));
            float boundary = (exitRadius + (tanHalfAngle * x * 0.45)) * neckProfile;
            boundary *= 1.0 + (0.035 * (turbulence - 0.5));

            if (radius >= boundary)
                return 0.0;

            float normalized = radius / max(boundary, 1.0e-4);

            // Shock cells: descending strength and descending radius, exactly like a real shock train.
            float cellPhase = u * max(pp.thermal.w, 1.0);
            float cellIndex = floor(cellPhase);
            float cellFraction = fract(cellPhase);
            float cellStrength = 1.0 / (1.0 + (0.9 * cellIndex));

            // The first cell terminates in a Mach disk; later cells are weaker reflected shocks.
            float shockRadius = exitRadius * (1.10 + (0.55 * clamp(pp.thermal.z, 0.0, 2.5)));
            shockRadius /= 1.0 + (0.30 * cellIndex);
            float insideShock = 1.0 - smoothstep(shockRadius * 0.70, shockRadius, radius);

            // Bright knot at the end of each cell (the diamond), sharp instead of a soft ripple.
            float knot = pow(max(0.0, cos(cellFraction * 6.2831853)), 14.0);
            float knotBoost = pp.thermal.z * knot * insideShock * cellStrength;

            // Mach disk: the first shock cell terminates in a normal shock disc. Its radius grows with the
            // pressure ratio; downstream of the disc the flow is subsonic and re-expands.
            float machDiskU = 1.0 / max(pp.thermal.w, 1.0);
            float machBoost = clamp(pp.thermal.z, 0.0, 2.5);
            float machDiskRadius = exitRadius * (0.55 + (0.45 * machBoost));
            float machDiskWidth = 0.030 + (0.020 * machBoost);
            // The normal shock is a shallow bowl that bows downstream towards the axis, not a flat disc.
            float bowlOffset = 0.020 * machDiskRadius * (1.0 - pow(clamp(radius / max(machDiskRadius, 1e-4), 0.0, 1.0), 2.0));
            float diskBand = exp(-pow((u - machDiskU - bowlOffset) / machDiskWidth, 2.0));
            float diskMask = 1.0 - smoothstep(machDiskRadius * 0.80, machDiskRadius, radius);
            float machDisk = diskBand * diskMask * machBoost;

            // Reflected shocks: from the Mach disk rim the flow re-expands and a fresh oblique shock forms at
            // the boundary; the cells decay so the reflected cone fades downstream.
            float reflected = 0.0;
            if (u > machDiskU)
            {
                float reflectedRadius = machDiskRadius + ((u - machDiskU) * x * 0.30);
                float reflectedWidth = max(exitRadius * 0.30, 0.008);
                reflected = exp(-pow((radius - reflectedRadius) / reflectedWidth, 2.0));
                reflected /= 1.0 + (1.6 * (u - machDiskU) * max(pp.thermal.w, 1.0));
            }

            // 1) The flame column: shock-heated gas inside the shock train.
            float coreWidth = clamp(shockRadius / boundary, 0.02, 0.9);
            float core = 1.0 - smoothstep(0.0, coreWidth, normalized);
            core *= core;
            core *= 0.65 + (0.7 * filaments);
            core *= 1.0 + (knotBoost * 2.4) + (machDisk * 4.5);

            // 2) Shear-layer rim: afterburning with ambient oxygen along the jet boundary.
            float rim = exp(-pow((normalized - 0.80) / 0.17, 2.0));
            rim *= 0.40 + (1.05 * turbulence);
            rim += reflected * 0.9;

            // 3) Envelope: the wide, faint turbulent gas of the plume proper.
            float envelope = (1.0 - normalized) * (1.0 - normalized);
            envelope *= 0.18 + (0.75 * filaments);
            if (cellIndex < 0.5)
                envelope *= 0.45; // the near field is the flame, not the cloud

            float axial = 1.0 - smoothstep(0.62, 1.0, u);
            float tipTaper = 1.0 - (smoothstep(1.0 - tipFade, 1.0, u) * 0.5);

            float coreWeight = core * 3.0;
            float rimWeight = rim * 1.0;
            float envelopeWeight = envelope * 0.16;

            float density = (coreWeight + rimWeight + envelopeWeight) * axial * tipTaper * pp.state.x;
            density *= pp.densitySheath.x * 0.6;

            // Temperature: core at the afterburning peak (plus the shock heating at the knots), rim slightly
            // cooler, envelope cools towards the tail.
            float total = max(coreWeight + rimWeight + envelopeWeight, 1.0e-4);
            float coreShare = coreWeight / total;
            float rimShare = rimWeight / total;

            float peak = pp.distortionSoft.z;
            float tip = pp.thermal.y;

            temperature = (peak * (coreShare + (rimShare * 0.82))) + (tip * (1.0 - coreShare - rimShare));
            temperature *= 1.0 + (knotBoost * coreShare * 1.6) + (machDisk * 0.45);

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
            leave = min(leave, sceneDistance + pp.distortionSoft.y);
            if (leave <= enter)
                discard;

            const int Steps = 48;
            float stepSize = (leave - enter) / float(Steps);

            // Interleaved gradient dither breaks up the stepping without any noise texture.
            float dither = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));

            vec3 emission = vec3(0.0);
            float transmittance = 1.0;
            float travel = enter + (stepSize * dither);

            for (int i = 0; i < Steps; i++)
            {
                vec3 position = origin + (direction * travel);
                float temperature;
                float density = PlumeSample(position, temperature);

                if (density > 0.0005)
                {
                    float along = clamp(travel / max(leave, 1.0e-4), 0.0, 1.0);

                    vec3 radiance = PlumeBlackbody(temperature) * pp.fuelTintSoot.xyz * pp.densitySheath.z * pp.distortionSoft.w;

                    // Soot: the core runs rich, which dims and reddens the light near the nozzle.
                    radiance *= mix(1.0, 0.55, pp.fuelTintSoot.w * (1.0 - along));

                    emission += radiance * density * stepSize * transmittance;
                    transmittance *= exp(-density * pp.densitySheath.w * stepSize);
                }

                travel += stepSize;
            }

            // Display calibration: the integral is physically scaled, so the hottest core accumulates values
            // far above what the tone curve can show. A saturating transfer keeps the gradient inside the core
            // (and the shock knots visible) instead of clipping everything to flat white.
            emission = emission / (1.0 + (emission * 0.55));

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
            leave = min(leave, sceneDistance + pp.distortionSoft.y);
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
            float time = pp.state.z;

            // Two scrolling noise fields bent radially around the plume axis give the rising heat pattern.
            float noiseA = PlumeNoise(vec3(screenUv * 9.0, time * 0.8)) - 0.5;
            float noiseB = PlumeNoise(vec3((screenUv * 9.0) + 31.0, (time * 1.1) + 7.0)) - 0.5;

            vec2 offset = vec2(noiseA, noiseB) * opticalDepth * pp.distortionSoft.x * 0.02;
            vec3 behind = textureLod(sceneColor, clamp(screenUv + offset, vec2(0.001), vec2(0.999)), 0.0).rgb;

            float alpha = 1.0 - exp(-opticalDepth * 1.4);
            outColor = vec4(behind, clamp(alpha, 0.0, 0.8));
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

    /// <summary>Two vec4s per particle, matching <c>ProjectTurtle.Render.ParticleInstance</c> byte for byte.</summary>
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
            mat4 shadowViewProj = pc.shadowMatrixIndex >= 0
                ? frame.pointShadowMatrices[pc.shadowMatrixIndex]
                : frame.lightViewProj;

            vShadowWorld = (pc.model * vec4(position, 1.0)).xyz;
            vUv = uv;

            gl_Position = shadowViewProj * pc.model * vec4(position, 1.0);
        }
        """;

    private const string ShadowMaskedFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vShadowWorld;
        layout(location = 1) in vec2 vUv;

        layout(set = 0, binding = 2) uniform sampler2D materialTextures[16];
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
}

