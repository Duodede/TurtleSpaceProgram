using System;

namespace TSP.Render;

/// <summary>
///     Waterfall plume shader sources: a GLSL port of Waterfall's "Additive (Dynamic)" shader
///     (<c>Source/ShaderLab/Additive Dynamic.shader</c>, commit c232b67) driven by the per-effect push constants
///     produced by <see cref="WaterfallPlume" />.
///     <para>
///         The vertex stage reproduces the reference exactly: the unit fx-cylinder is expanded along its normal by
///         <c>ExpandOffset + ExpandLinear*arg + ExpandSquare*arg^2 + ExpandBounded*(1-exp(-3*arg))</c> with
///         <c>arg = -y</c> running from the nozzle to the tail, and the normal is rebuilt from the analytic
///         derivative (<c>normal + deriv * axis</c>). The model transform of the mod (-90 degrees about X, template
///         +Z downstream, per-effect scale and position modifiers) is folded into the axis / right / up basis here,
///         so the template data stays in its original units.
///     </para>
///     <para>
///         The fragment stage is a direct port: scrolling tile noise (<c>uv + Speed*time + Seed</c>, tiled by
///         TileX/TileY), the planarised Fresnel (<c>rim</c> / <c>rim2</c>), the opacity gradient <c>g^Falloff</c>,
///         the start/end tint gradient, the noise contrast control, fade-in / fade-out / circumferential symmetry,
///         and the final <c>pow(rim, ...) * pow(rim2, ...) * fade * noise * Brightness</c> radiance clamped to
///         <c>ClipBrightness</c>. Blend state is <c>One/One</c> (Waterfall forces <c>_DestMode = One</c> for HDR
///         cameras), depth test <c>GreaterOrEqual</c> against the project's reversed-Z scene depth, no depth write,
///         no culling.
///     </para>
///     <para>
///         The only addition to the reference is the soft fade against the opaque scene depth (the same 5 cm knee
///         the previous plume path used) so the gas does not cut a razor edge into the ground or the hull. Positions
///         are in render space (camera-relative), like every other additive pass in the renderer.
///     </para>
/// </summary>
public static class ShaderSourcesWaterfallPlume
{
    /// <summary>
    ///     Push block shared by the two stages. Field names and order must match
    ///     <c>WaterfallPlumeConstants</c> byte for byte: twelve <c>vec4</c>s, 192 bytes, which exceeds the 128 bytes
    ///     Vulkan guarantees and therefore needs the explicit <c>maxPushConstantsSize</c> check on the CPU side.
    /// </summary>
    private const string PushBlock = """
        layout(push_constant) uniform WaterfallPush
        {
            vec4 head;      // xyz = nozzle plane centre (render space), w = axial length in metres
            vec4 dir;       // xyz = exhaust axis (unit), w = radial scale x in metres
            vec4 scale;     // x = radial scale z in metres, y = noise seed, z = scroll time (s / 20), w = 0
            vec4 offset;    // xyz = template-space model offset in metres (right, up, downstream), w = 0
            vec4 cam;       // xyz = camera position (render space), w = 0
            vec4 tint0;     // rgb = _StartTint (linear), w = _ClipBrightness
            vec4 tint1;     // rgb = _EndTint (linear), w = 0
            vec4 shape;     // _ExpandOffset, _ExpandLinear, _ExpandSquare, _ExpandBounded
            vec4 optics;    // _Falloff, _FalloffStart, _TintFalloff, _Brightness
            vec4 fresnel;   // _Fresnel, _FresnelInvert, _Noise, noise texture variant (0..3 = fx-noise-1..4)
            vec4 fade;      // _FadeIn, _FadeOut, _Symmetry, _SymmetryStrength
            vec4 motion;    // _SpeedX, _SpeedY, _TileX, _TileY
        } push;
        """;

    /// <summary>
    ///     The vertex stage. The mesh is Waterfall's fx-cylinder: radius 1, local y in [-1, 0] (nozzle at y = 0),
    ///     outward radial normal, uv.y = 1 at the nozzle. The vertex displacement, its analytic derivative and the
    ///     rebuilt normal follow Additive Dynamic.shader; the template's -90 degree X rotation and scale/position
    ///     offsets map the mesh onto the exhaust axis in render space.
    /// </summary>
    private const string VertexHead = """
        #version 450

        layout(location = 0) in vec3 position;
        layout(location = 2) in vec2 uv;

        layout(location = 0) out vec3 vWorld;
        layout(location = 1) out vec2 vUv;
        layout(location = 2) out float vPlumePos;
        layout(location = 3) out vec3 vNormal;
        layout(location = 4) out float vSeed;
        """;

    private const string VertexBody = """
        void main()
        {
            // arg = -dot(v.vertex, axis) with axis = +Y of the fx-cylinder mesh: 0 at the nozzle, 1 at the tail.
            float arg = clamp(-position.y, 0.0, 1.0);

            // Additive Dynamic.shader vertex expansion, in mesh-local units (the model scale is applied below).
            float expand = push.shape.x
                + push.shape.y * arg
                + push.shape.z * arg * arg
                + push.shape.w * (1.0 - exp(-3.0 * arg));
            float deriv = push.shape.y
                + 2.0 * push.shape.z * arg
                + 3.0 * push.shape.w * exp(-3.0 * arg);

            vec3 axis = normalize(push.dir.xyz);
            // Reference switch near +/-Y so a vertical plume does not normalise a zero cross product.
            vec3 reference = abs(axis.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
            vec3 right = normalize(cross(axis, reference));
            vec3 up = cross(right, axis);

            // Displace along the outward radial normal: v.vertex.xyz += normal * value.
            vec2 radial = position.xz;
            float radius = length(radial);
            vec2 n2 = radius > 1.0e-5 ? radial / radius : vec2(1.0, 0.0);
            float xLocal = position.x + n2.x * expand;
            float zLocal = position.z + n2.y * expand;

            // Template metres: sx/sz radial, sy axial, offset in (right, up, downstream) template axes.
            float sx = push.dir.w;
            float sz = push.scale.x;
            float sy = push.head.w;

            vec3 world = push.head.xyz
                + axis * (push.offset.z + arg * sy)
                + right * (push.offset.x + xLocal * sx)
                + up * (push.offset.y + zLocal * sz);

            // v.normal = normalize(normal + deriv * axis) in mesh space, then the model inverse-transpose:
            // template normal = (nx/sx, nz/sz, -deriv/sy) with template +Z downstream.
            vec3 nWorld = right * (n2.x / max(sx, 1.0e-5))
                + up * (n2.y / max(sz, 1.0e-5))
                - axis * (deriv / max(sy, 1.0e-5));
            float nLength = length(nWorld);
            vNormal = nLength > 1.0e-6 ? nWorld / nLength : axis;

            vWorld = world;
            vUv = uv;
            vPlumePos = arg;
            vSeed = push.scale.y;

            gl_Position = frame.viewProj * vec4(world, 1.0);
        }
        """;

    /// <summary>
    ///     The fragment stage. Declares <c>sceneDepth</c> as a plain <c>sampler2D</c>; the MSAA variant is produced
    ///     by swapping it for <c>sampler2DMS</c> and defining <c>MSAA_DEPTH</c> (see <see cref="Fragment" />).
    /// </summary>
    private const string FragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorld;
        layout(location = 1) in vec2 vUv;
        layout(location = 2) in float vPlumePos;
        layout(location = 3) in vec3 vNormal;
        layout(location = 4) in float vSeed;
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        layout(set = 0, binding = 16) uniform sampler2D plumeNoise;
        layout(location = 0) out vec4 outColor;
        """;

    private const string FragmentBody = """
        // Width of the soft intersection against opaque geometry, in metres.
        const float WaterfallSoftDistance = 0.05;

        vec2 WaterfallResolution()
        {
        #if MSAA_DEPTH
            return vec2(textureSize(sceneDepth));
        #else
            return vec2(textureSize(sceneDepth, 0));
        #endif
        }

        // Distance from the camera to the nearest opaque surface behind this pixel. With 4x MSAA and reversed-Z
        // the nearest covered sample is the largest depth value (0 is the far plane).
        float WaterfallSceneDistance(vec2 fragmentCoord)
        {
            vec2 resolution = WaterfallResolution();
            ivec2 pixel = clamp(ivec2(fragmentCoord), ivec2(0), ivec2(resolution) - ivec2(1));

        #if MSAA_DEPTH
            float rawDepth = 0.0;
            for (int i = 0; i < 4; i++)
                rawDepth = max(rawDepth, texelFetch(sceneDepth, pixel, i).r);
        #else
            float rawDepth = texelFetch(sceneDepth, pixel, 0).r;
        #endif

            vec2 uv = (vec2(pixel) + 0.5) / resolution;
            vec4 world = frame.invViewProj * vec4((uv * 2.0) - 1.0, rawDepth, 1.0);
            return length((world.xyz / world.w) - frame.cameraPosition.xyz);
        }

        // HLSL smoothstep(0, 0, x) returns 1 for x >= 0; GLSL leaves equal edges undefined. The templates rely on
        // _FadeIn = 0 meaning "no fade-in", so the degenerate case is spelled out with step().
        float WaterfallSmoothStep(float edge0, float edge1, float x)
        {
            return edge0 >= edge1 ? step(edge0, x) : smoothstep(edge0, edge1, x);
        }

        void main()
        {
            vec3 axis = normalize(push.dir.xyz);
            vec3 V = normalize(push.cam.xyz - vWorld);
            vec3 N = normalize(vNormal);

            // ---- Waterfall/Additive (Dynamic) surf(), ported line for line --------------------------------
            // Scroll the tile noise: scrollUV = uv + (SpeedX, SpeedY) * _Time.x + _Seed, then tile it. Waterfall samples
            // one of four grayscale tile textures (fx-noise-1..4, R = G = B); the shared plumeNoise atlas carries
            // four octaves instead, so the referenced texture's channel is remapped onto that fx-noise's measured
            // mean and contrast (statistics read from the mod's fx-noise-*.dds files).
            vec2 scrollUV = vUv + (push.motion.xy * push.scale.z) + vec2(vSeed);
            vec4 noiseSample = texture(plumeNoise, scrollUV * push.motion.zw);
            int variant = int(clamp(floor(push.fresnel.w + 0.5), 0.0, 3.0));
            float noiseChannel;
            float channelMean;
            float channelStd;
            float variantMean;
            float variantStd;
            if (variant == 0)
            {
                noiseChannel = noiseSample.r;
                channelMean = 0.4390; channelStd = 0.2027; variantMean = 0.4267; variantStd = 0.0816;
            }
            else if (variant == 1)
            {
                noiseChannel = noiseSample.g;
                channelMean = 0.5055; channelStd = 0.1888; variantMean = 0.5855; variantStd = 0.0957;
            }
            else if (variant == 2)
            {
                noiseChannel = noiseSample.b;
                channelMean = 0.4897; channelStd = 0.2263; variantMean = 0.1259; variantStd = 0.0863;
            }
            else
            {
                noiseChannel = noiseSample.a;
                channelMean = 0.4941; channelStd = 0.2189; variantMean = 0.5831; variantStd = 0.0608;
            }

            float noiseValue = variantMean + ((noiseChannel - channelMean) * (variantStd / channelStd));
            vec3 c = vec3(noiseValue);

            // Planarised Fresnel ("complicated fresnel stuff" in the original): flatten the normal and the view
            // direction into the plane spanned by the plume axis and the normal so the rim term measures how much
            // of the tube's cross section the eye looks through. Guarded where the crosses vanish.
            vec3 plumeFlowAxis = cross(cross(axis, N), N);
            float plumeFlowLength = length(plumeFlowAxis);
            vec3 plumeFlow = plumeFlowLength > 1.0e-5 ? plumeFlowAxis / plumeFlowLength : N;
            vec3 viewAxis = cross(cross(V, plumeFlow), plumeFlow);
            float viewLength = length(viewAxis);
            vec3 view = viewLength > 1.0e-5 ? viewAxis / viewLength : V;

            float viewdot = abs(dot(N, view));
            float rim = smoothstep(0.0, 1.0, clamp(viewdot, 0.0, 1.0));
            float rim2 = clamp(1.0 - rim, 0.001, 10.0);

            // Opacity gradient: everything affected by the falloff runs from FalloffStart to 1.
            float g = min(1.0, (1.0 + push.optics.y) * vUv.y);
            float fade = pow(g, push.optics.x);
            float v = pow(fade * (rim * 0.5 + 0.5), push.optics.z);
            vec3 gradient = mix(push.tint1.rgb, push.tint0.rgb, min(1.0, v));

            // Noise contrast control, then less texture near the throat (fade -> 1 => flat white).
            vec3 noiseCol = mix(vec3(0.5), c, push.fresnel.z);
            vec3 noise = mix(noiseCol, vec3(1.0), fade);

            // Head fade-in and tail fade-out, then circumferential symmetry ribs.
            fade *= WaterfallSmoothStep(0.0, push.fade.x, vPlumePos);
            float fOut = push.fade.y + 0.0001;
            fade *= max(0.0, clamp(viewdot, 0.0, 1.0) - max(0.0, (fOut + vPlumePos - 1.0) / fOut));

            const float PI = 3.1415926535;
            fade *= 1.0 - push.fade.w + push.fade.w * pow(cos(push.fade.z * PI * vUv.x), 2.0);

            // Fresnel and inverted Fresnel, both shaped by the texture ("1 - noise + 0.5 * _Noise").
            vec3 fresnelShape = 1.0 - noise + (0.5 * push.fresnel.z);
            vec3 rimExponent = max(fresnelShape * push.fresnel.x, vec3(0.0));
            vec3 rimTerm = pow(vec3(max(rim, 1.0e-4)), rimExponent);
            vec3 invertedExponent = clamp(fresnelShape * push.fresnel.y, vec3(0.001), vec3(10.0));
            vec3 invertedTerm = pow(vec3(rim2), invertedExponent);

            vec3 emission = gradient
                * rimTerm
                * invertedTerm
                * fade
                * noise
                * push.optics.w;
            emission = clamp(emission, vec3(0.0), vec3(push.tint0.w));

            // Soft intersection with the opaque scene, then additive output (blend One/One, no depth write).
            float sceneDistance = WaterfallSceneDistance(gl_FragCoord.xy);
            float worldDistance = length(vWorld - push.cam.xyz);
            emission *= smoothstep(0.0, WaterfallSoftDistance, sceneDistance - worldDistance);

            outColor = vec4(emission, 0.0);
        }
        """;

    /// <summary>Vertex shader source.</summary>
    public static string Vertex(bool multisampledDepth)
    {
        var head = InjectDepthMode(VertexHead, multisampledDepth);
        return string.Join(
            Environment.NewLine + Environment.NewLine,
            head,
            FrameGlsl(),
            PushBlock,
            VertexBody
        );
    }

    /// <summary>
    ///     Fragment shader source. With a multisampled depth image the sampler becomes <c>sampler2DMS</c> and the
    ///     helper reads four samples per pixel.
    /// </summary>
    public static string Fragment(bool multisampledDepth)
    {
        var head = InjectDepthMode(FragmentHead, multisampledDepth);

        if (multisampledDepth)
            head = head.Replace("uniform sampler2D sceneDepth;", "uniform sampler2DMS sceneDepth;");

        return string.Join(
            Environment.NewLine + Environment.NewLine,
            head,
            FrameGlsl(),
            PushBlock,
            FragmentBody
        );
    }

    /// <summary>
    ///     Adds the <c>MSAA_DEPTH</c> define the depth helper switches on. Both values are spelled out (rather than
    ///     only defining it for the multisampled case) so <c>#if MSAA_DEPTH</c> never depends on an undefined macro.
    /// </summary>
    private static string InjectDepthMode(string source, bool multisampledDepth)
    {
        return source.Replace(
            "#version 450",
            multisampledDepth
                ? "#version 450\n#define MSAA_DEPTH 1"
                : "#version 450\n#define MSAA_DEPTH 0"
        );
    }

    /// <summary>
    ///     The frame uniform block. It is the repository's single <c>Frame</c> declaration
    ///     (<c>ShaderSources.FrameBlock</c>), fetched through the partial-class shim at the bottom of this file
    ///     instead of being copied: the block's std430 offsets have to match the CPU-side UBO exactly, and a second
    ///     copy would drift silently the first time a frame field is inserted.
    /// </summary>
    private static string FrameGlsl() => ShaderSources.WaterfallFrameGlsl;
}

/// <summary>
///     Bridges this file's standalone class to the single <c>Frame</c> GLSL declaration kept in
///     <see cref="ShaderSources" />. <c>FrameBlock</c> is private to that partial class, so a part declared here
///     exposes it to <see cref="ShaderSourcesWaterfallPlume" />; nothing else in the renderer is touched.
/// </summary>
internal static partial class ShaderSources
{
    /// <summary>The shared <c>Frame</c> uniform block, for the Waterfall plume sources.</summary>
    internal static string WaterfallFrameGlsl => FrameBlock;
}