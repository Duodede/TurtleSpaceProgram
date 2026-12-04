namespace ProjectTurtle.Render;

/// <summary>
///     GLSL for the forward PBR pass and the shadow pass, compiled at startup by shaderc.
///     <para>
///         Matrices are uploaded row-major from <c>float4x4</c>; GLSL reads that memory as column-major, so
///         <c>M * v</c> in the shader is exactly <c>v * M</c> on the CPU side. Do not transpose.
///     </para>
///     <para>
///         The shared blocks are concatenated rather than copy-pasted: the uniform layout must stay identical
///         across the two passes, and the CPU-side structs must match it byte for byte.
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
            int shadowMatrixIndex; // -1 = directional/sun, 0..5 = cube face of the point light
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

            gl_Position = frame.viewProj * world;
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

        // Sky background, generated at startup (see IblMaps) and also the source of every convolution.
        layout(set = 0, binding = 6) uniform sampler2D skyMap;

        // Image based lighting, generated at startup (see IblMaps).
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

            // 3x3 PCF; enough to take the staircase off a 2048 map at this scene scale.
            for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
            {
                float stored = texture(shadowMap, uv + vec2(x, y) * texel).r;
                occluded += (projected.z - bias) > stored ? 0.0 : 1.0;
            }

            float lit = occluded / 9.0;
            return mix(1.0, lit, frame.shadowParams.y);
        }

        // ACES fit: keeps highlights from clipping to flat white the way Reinhard does.
        vec3 ToneMapAces(vec3 color)
        {
            const float a = 2.51;
            const float b = 0.03;
            const float c = 2.43;
            const float d = 0.59;
            const float e = 0.14;
            return clamp((color * ((a * color) + b)) / ((color * ((c * color) + d)) + e), 0.0, 1.0);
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

            for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
            {
                float stored = texture(pointShadowMap, vec3(uv + (vec2(float(x), float(y)) * texel), float(layer))).r;
                lit += ((sampleDistance / range) - bias) <= stored ? 1.0 : 0.0;
            }

            return lit / 9.0;
        }

        void main()
        {
            vec3 n = normalize(vNormal);
            vec3 v = normalize(frame.cameraPosition.xyz - vWorldPosition);

            vec3 baseColor = pc.baseColor.rgb;
            if (pc.baseColorTexture >= 0)
                baseColor *= texture(materialTextures[pc.baseColorTexture], vUv).rgb;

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
            vec3 reflection = reflect(-v, n);
            vec3 irradiance = texture(irradianceMap, DirectionToEquirect(n)).rgb;
            vec3 diffuseIbl = irradiance * baseColor * (1.0 - metallic);

            float maxLod = float(max(textureQueryLevels(prefilteredMap) - 1, 0));
            vec3 prefiltered = textureLod(prefilteredMap, DirectionToEquirect(reflection), roughness * maxLod).rgb;
            vec2 environmentBrdf = texture(brdfLut, vec2(nDotV, roughness)).rg;
            vec3 specularIbl = prefiltered * ((f0 * environmentBrdf.x) + environmentBrdf.y);

            color += diffuseIbl + specularIbl + (frame.ambient.rgb * baseColor * (1.0 - metallic));

            color += pc.emissive;

            // Exposure comes from the scene, then ACES and sRGB (the swapchain format is UNORM, not sRGB).
            color = ToneMapAces(color * frame.shadowParams.w);
            color = pow(clamp(color, 0.0, 1.0), vec3(1.0 / 2.2));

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

            outColor = vec4(color, pc.baseColor.a);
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

    public static readonly string PbrFragment =
        string.Join(Environment.NewLine + Environment.NewLine, PbrFragmentHead, FrameBlock, PushBlock, PbrFragmentBody);

    private const string SkyVertexBody = """
        void main()
        {
            // Full-screen triangle generated from the vertex index; no vertex buffer involved.
            vec2 corner = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
            vNdc = (corner * 2.0) - 1.0;
            gl_Position = vec4(vNdc, 1.0, 1.0);
        }
        """;

    private const string SkyVertexHead = """
        #version 450

        layout(location = 0) out vec2 vNdc;
        """;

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
            vec3 color = textureLod(skyMap, DirectionToEquirect(direction), 0.0).rgb;

            // Same exposure and tone curve as the PBR pass so the background sits behind the geometry.
            const float a = 2.51;
            const float b = 0.03;
            const float c = 2.43;
            const float d = 0.59;
            const float e = 0.14;
            color *= frame.shadowParams.w;
            color = clamp((color * ((a * color) + b)) / ((color * ((c * color) + d)) + e), 0.0, 1.0);
            color = pow(clamp(color, 0.0, 1.0), vec3(1.0 / 2.2));
            outColor = vec4(color, 1.0);
        }
        """;

    public static readonly string SkyVertex =
        string.Join(Environment.NewLine + Environment.NewLine, SkyVertexHead, FrameBlock, SkyVertexBody);

    public static readonly string SkyFragment =
        string.Join(Environment.NewLine + Environment.NewLine, SkyFragmentHead, FrameBlock, SkyFragmentBody);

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
}