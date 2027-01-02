namespace TSP.Render;

// SMAA 1x (spatial, no temporal reprojection) fragment shaders, ported from Jorge Jimenez's reference
// implementation SMAA.hlsl (SMAA 2.9, MIT licence - see reference/SMAA/). Three passes:
//
//   SmaaEdgeFragment    LDR colour -> edgesTex (RG8: r = edge at west, g = edge at north)
//   SmaaWeightFragment  edgesTex + areaTex + searchTex -> blend weights (RGBA8: l, t, r, b)
//   SmaaBlendFragment   LDR colour + weights -> final colour (written straight to the swapchain)
//
// The input is the composite output: gamma-encoded (pow 1/2.2) LDR colour in the swapchain format. SMAA
// expects exactly that (luma edge detection needs gamma-corrected, non-sRGB values), so nothing here converts
// colour spaces. Resolution metrics arrive through a 16-byte push constant instead of being compiled in.
internal static partial class ShaderSources
{
    private const string SmaaCommon = """
        layout(location = 0) in vec2 vNdc;

        layout(push_constant) uniform SmaaPush
        {
            // xy: 1 / width, 1 / height; zw: width, height.
            vec4 rtMetrics;
        } pc;

        #define SMAA_RT_METRICS pc.rtMetrics
        #define SMAASampleLevelZero(tex, coord) textureLod(tex, coord, 0.0)
        #define SMAASampleLevelZeroOffset(tex, coord, offset) textureLodOffset(tex, coord, 0.0, offset)
        #define SMAASample(tex, coord) textureLod(tex, coord, 0.0)
        #define saturate(a) clamp(a, 0.0, 1.0)
        #define mad(a, b, c) (((a) * (b)) + (c))

        void SMAAMovc(bvec2 cond, inout vec2 variable, vec2 value)
        {
            if (cond.x) variable.x = value.x;
            if (cond.y) variable.y = value.y;
        }

        void SMAAMovc(bvec4 cond, inout vec4 variable, vec4 value)
        {
            SMAAMovc(cond.xy, variable.xy, value.xy);
            SMAAMovc(cond.zw, variable.zw, value.zw);
        }
        """;

    private const string SmaaEdgeFragmentBody = """
        layout(set = 0, binding = 0) uniform sampler2D colorTex;
        layout(location = 0) out vec2 outEdges;

        // Colour edge detection: largest per-channel difference, so saturated or differently-hued surfaces with
        // similar luma (haze vs pale sky, cloud vs terrain, painted hull panels) are detected too. Pure luma
        // detection missed those edges entirely and left distant silhouettes aliased.
        float SMAAColorDelta(vec3 a, vec3 b)
        {
            vec3 d = abs(a - b);
            return max(max(d.r, d.g), d.b);
        }

        void main()
        {
            vec2 texcoord = (vNdc * 0.5) + 0.5;
            vec4 offset0 = vec4(texcoord.x - SMAA_RT_METRICS.x, texcoord.y, texcoord.x, texcoord.y - SMAA_RT_METRICS.y);
            vec4 offset1 = vec4(texcoord.x + SMAA_RT_METRICS.x, texcoord.y, texcoord.x, texcoord.y + SMAA_RT_METRICS.y);
            vec4 offset2 = vec4(
                texcoord.x - (2.0 * SMAA_RT_METRICS.x),
                texcoord.y,
                texcoord.x,
                texcoord.y - (2.0 * SMAA_RT_METRICS.y)
            );

            vec2 threshold = vec2(SMAA_THRESHOLD, SMAA_THRESHOLD);

            vec3 C = SMAASampleLevelZero(colorTex, texcoord).rgb;
            vec3 Cleft = SMAASampleLevelZero(colorTex, offset0.xy).rgb;
            vec3 Ctop = SMAASampleLevelZero(colorTex, offset0.zw).rgb;

            vec4 delta;
            delta.xy = vec2(SMAAColorDelta(C, Cleft), SMAAColorDelta(C, Ctop));
            vec2 edges = step(threshold, delta.xy);

            // No edge at all: leave the cleared target untouched.
            if (dot(edges, vec2(1.0, 1.0)) == 0.0)
                discard;

            vec3 Cright = SMAASampleLevelZero(colorTex, offset1.xy).rgb;
            vec3 Cbottom = SMAASampleLevelZero(colorTex, offset1.zw).rgb;
            delta.zw = vec2(SMAAColorDelta(C, Cright), SMAAColorDelta(C, Cbottom));

            vec2 maxDelta = max(delta.xy, delta.zw);

            vec3 Cleftleft = SMAASampleLevelZero(colorTex, offset2.xy).rgb;
            vec3 Ctoptop = SMAASampleLevelZero(colorTex, offset2.zw).rgb;
            delta.zw = vec2(SMAAColorDelta(Cleft, Cleftleft), SMAAColorDelta(Ctop, Ctoptop));

            maxDelta = max(maxDelta.xy, delta.zw);
            float finalDelta = max(maxDelta.x, maxDelta.y);

            // Local contrast adaptation (SMAA_LOCAL_CONTRAST_ADAPTATION_FACTOR = 2.0).
            edges.xy *= step(finalDelta, 2.0 * delta.xy);

            outEdges = edges;
        }
        """;

    private const string SmaaWeightFragmentBody = """
        // Bindings follow the descriptor set: 0 source colour, 1 edges, 2 blending weights, 3 area, 4 search.
        layout(set = 0, binding = 1) uniform sampler2D edgesTex;
        layout(set = 0, binding = 3) uniform sampler2D areaTex;
        layout(set = 0, binding = 4) uniform sampler2D searchTex;
        layout(location = 0) out vec4 outWeights;

        vec2 SMAADecodeDiagBilinearAccess(vec2 e)
        {
            // Bilinear access at a 0.25 offset: unpack R (0.25 / 1.0) and G (0.75 / 1.0) back to 0 / 1.
            e.r = e.r * abs(5.0 * e.r - 5.0 * 0.75);
            return round(e);
        }

        vec4 SMAADecodeDiagBilinearAccess(vec4 e)
        {
            e.rb = e.rb * abs(5.0 * e.rb - 5.0 * 0.75);
            return round(e);
        }

        vec2 SMAASearchDiag1(vec2 texcoord, vec2 dir, out vec2 e)
        {
            vec4 coord = vec4(texcoord, -1.0, 1.0);
            vec3 t = vec3(SMAA_RT_METRICS.xy, 1.0);
            while (coord.z < float(SMAA_MAX_SEARCH_STEPS_DIAG - 1) && coord.w > 0.9)
            {
                coord.xyz = mad(t, vec3(dir, 1.0), coord.xyz);
                e = SMAASampleLevelZero(edgesTex, coord.xy).rg;
                coord.w = dot(e, vec2(0.5, 0.5));
            }
            return coord.zw;
        }

        vec2 SMAASearchDiag2(vec2 texcoord, vec2 dir, out vec2 e)
        {
            vec4 coord = vec4(texcoord, -1.0, 1.0);
            coord.x += 0.25 * SMAA_RT_METRICS.x; // @SearchDiag2Optimization
            vec3 t = vec3(SMAA_RT_METRICS.xy, 1.0);
            while (coord.z < float(SMAA_MAX_SEARCH_STEPS_DIAG - 1) && coord.w > 0.9)
            {
                coord.xyz = mad(t, vec3(dir, 1.0), coord.xyz);
                e = SMAASampleLevelZero(edgesTex, coord.xy).rg;
                e = SMAADecodeDiagBilinearAccess(e);
                coord.w = dot(e, vec2(0.5, 0.5));
            }
            return coord.zw;
        }

        vec2 SMAAAreaDiag(vec2 dist, vec2 e, float offset)
        {
            vec2 texcoord = mad(vec2(SMAA_AREATEX_MAX_DISTANCE_DIAG, SMAA_AREATEX_MAX_DISTANCE_DIAG), e, dist);
            texcoord = mad(SMAA_AREATEX_PIXEL_SIZE, texcoord, 0.5 * SMAA_AREATEX_PIXEL_SIZE);
            // Diagonal areas are on the second half of the texture.
            texcoord.x += 0.5;
            texcoord.y += SMAA_AREATEX_SUBTEX_SIZE * offset;
            return SMAASampleLevelZero(areaTex, texcoord).rg;
        }

        vec2 SMAACalculateDiagWeights(vec2 texcoord, vec2 e, vec4 subsampleIndices)
        {
            vec2 weights = vec2(0.0, 0.0);

            // Search for the line ends.
            vec4 d;
            vec2 end;
            if (e.r > 0.0)
            {
                d.xz = SMAASearchDiag1(texcoord, vec2(-1.0, 1.0), end);
                d.x += float(end.y > 0.9);
            }
            else
            {
                d.xz = vec2(0.0, 0.0);
            }
            d.yw = SMAASearchDiag1(texcoord, vec2(1.0, -1.0), end);

            if (d.x + d.y > 2.0)
            {
                // Fetch the crossing edges.
                vec4 coords = mad(vec4(-d.x + 0.25, d.x, d.y, -d.y - 0.25), SMAA_RT_METRICS.xyxy, texcoord.xyxy);
                vec4 c;
                c.xy = SMAASampleLevelZeroOffset(edgesTex, coords.xy, ivec2(-1, 0)).rg;
                c.zw = SMAASampleLevelZeroOffset(edgesTex, coords.zw, ivec2(1, 0)).rg;
                c.yxwz = SMAADecodeDiagBilinearAccess(c.xyzw);

                // Merge crossing edges at each side into a single value.
                vec2 cc = mad(vec2(2.0, 2.0), c.xz, c.yw);

                // Remove the crossing edge if we did not find the end of the line.
                SMAAMovc(greaterThanEqual(d.zw, vec2(0.9)), cc, vec2(0.0, 0.0));

                weights += SMAAAreaDiag(d.xy, cc, subsampleIndices.z);
            }

            // Search for the line ends.
            d.xz = SMAASearchDiag2(texcoord, vec2(-1.0, -1.0), end);
            if (SMAASampleLevelZeroOffset(edgesTex, texcoord, ivec2(1, 0)).r > 0.0)
            {
                d.yw = SMAASearchDiag2(texcoord, vec2(1.0, 1.0), end);
                d.y += float(end.y > 0.9);
            }
            else
            {
                d.yw = vec2(0.0, 0.0);
            }

            if (d.x + d.y > 2.0)
            {
                // Fetch the crossing edges.
                vec4 coords = mad(vec4(-d.x, -d.x, d.y, d.y), SMAA_RT_METRICS.xyxy, texcoord.xyxy);
                vec4 c;
                c.x = SMAASampleLevelZeroOffset(edgesTex, coords.xy, ivec2(-1, 0)).g;
                c.y = SMAASampleLevelZeroOffset(edgesTex, coords.xy, ivec2(0, -1)).r;
                c.zw = SMAASampleLevelZeroOffset(edgesTex, coords.zw, ivec2(1, 0)).gr;
                vec2 cc = mad(vec2(2.0, 2.0), c.xz, c.yw);

                SMAAMovc(greaterThanEqual(d.zw, vec2(0.9)), cc, vec2(0.0, 0.0));

                weights += SMAAAreaDiag(d.xy, cc, subsampleIndices.w).gr;
            }

            return weights;
        }

        float SMAASearchLength(vec2 e, float offset)
        {
            // The search texture is flipped vertically, with left and right cases taking half the space.
            vec2 scale = SMAA_SEARCHTEX_SIZE * vec2(0.5, -1.0);
            vec2 bias = SMAA_SEARCHTEX_SIZE * vec2(offset, 1.0);

            // Scale and bias to access texel centres.
            scale += vec2(-1.0, 1.0);
            bias += vec2(0.5, -0.5);

            // Convert from pixel coordinates to texcoords (packed size because the texture is cropped).
            scale *= 1.0 / SMAA_SEARCHTEX_PACKED_SIZE;
            bias *= 1.0 / SMAA_SEARCHTEX_PACKED_SIZE;

            return SMAASampleLevelZero(searchTex, mad(scale, e, bias)).r;
        }

        float SMAASearchXLeft(vec2 texcoord, float end)
        {
            // @PSEUDO_GATHER4: texcoord arrives offset by (-0.25, -0.125), sampling between edges.
            vec2 e = vec2(0.0, 1.0);
            while (texcoord.x > end && e.g > 0.8281 && e.r == 0.0)
            {
                e = SMAASampleLevelZero(edgesTex, texcoord).rg;
                texcoord = mad(-vec2(2.0, 0.0), SMAA_RT_METRICS.xy, texcoord);
            }

            float offset = mad(-(255.0 / 127.0), SMAASearchLength(e, 0.0), 3.25);
            return mad(SMAA_RT_METRICS.x, offset, texcoord.x);
        }

        float SMAASearchXRight(vec2 texcoord, float end)
        {
            vec2 e = vec2(0.0, 1.0);
            while (texcoord.x < end && e.g > 0.8281 && e.r == 0.0)
            {
                e = SMAASampleLevelZero(edgesTex, texcoord).rg;
                texcoord = mad(vec2(2.0, 0.0), SMAA_RT_METRICS.xy, texcoord);
            }

            float offset = mad(-(255.0 / 127.0), SMAASearchLength(e, 0.5), 3.25);
            return mad(-SMAA_RT_METRICS.x, offset, texcoord.x);
        }

        float SMAASearchYUp(vec2 texcoord, float end)
        {
            vec2 e = vec2(1.0, 0.0);
            while (texcoord.y > end && e.r > 0.8281 && e.g == 0.0)
            {
                e = SMAASampleLevelZero(edgesTex, texcoord).rg;
                texcoord = mad(-vec2(0.0, 2.0), SMAA_RT_METRICS.xy, texcoord);
            }

            float offset = mad(-(255.0 / 127.0), SMAASearchLength(e.gr, 0.0), 3.25);
            return mad(SMAA_RT_METRICS.y, offset, texcoord.y);
        }

        float SMAASearchYDown(vec2 texcoord, float end)
        {
            vec2 e = vec2(1.0, 0.0);
            while (texcoord.y < end && e.r > 0.8281 && e.g == 0.0)
            {
                e = SMAASampleLevelZero(edgesTex, texcoord).rg;
                texcoord = mad(vec2(0.0, 2.0), SMAA_RT_METRICS.xy, texcoord);
            }

            float offset = mad(-(255.0 / 127.0), SMAASearchLength(e.gr, 0.5), 3.25);
            return mad(-SMAA_RT_METRICS.y, offset, texcoord.y);
        }

        vec2 SMAAArea(vec2 dist, float e1, float e2, float offset)
        {
            // Rounding prevents precision errors of bilinear filtering.
            vec2 texcoord = mad(vec2(SMAA_AREATEX_MAX_DISTANCE, SMAA_AREATEX_MAX_DISTANCE), round(4.0 * vec2(e1, e2)), dist);
            texcoord = mad(SMAA_AREATEX_PIXEL_SIZE, texcoord, 0.5 * SMAA_AREATEX_PIXEL_SIZE);
            texcoord.y = mad(SMAA_AREATEX_SUBTEX_SIZE, offset, texcoord.y);
            return SMAASampleLevelZero(areaTex, texcoord).rg;
        }

        void SMAADetectHorizontalCornerPattern(inout vec2 weights, vec4 texcoord, vec2 d)
        {
            vec2 leftRight = step(d.xy, d.yx);
            vec2 rounding = (1.0 - SMAA_CORNER_ROUNDING_NORM) * leftRight;

            // Reduce blending for pixels in the centre of a line.
            rounding /= leftRight.x + leftRight.y;

            vec2 factor = vec2(1.0, 1.0);
            factor.x -= rounding.x * SMAASampleLevelZeroOffset(edgesTex, texcoord.xy, ivec2(0, 1)).r;
            factor.x -= rounding.y * SMAASampleLevelZeroOffset(edgesTex, texcoord.zw, ivec2(1, 1)).r;
            factor.y -= rounding.x * SMAASampleLevelZeroOffset(edgesTex, texcoord.xy, ivec2(0, -2)).r;
            factor.y -= rounding.y * SMAASampleLevelZeroOffset(edgesTex, texcoord.zw, ivec2(1, -2)).r;

            weights *= saturate(factor);
        }

        void SMAADetectVerticalCornerPattern(inout vec2 weights, vec4 texcoord, vec2 d)
        {
            vec2 leftRight = step(d.xy, d.yx);
            vec2 rounding = (1.0 - SMAA_CORNER_ROUNDING_NORM) * leftRight;

            rounding /= leftRight.x + leftRight.y;

            vec2 factor = vec2(1.0, 1.0);
            factor.x -= rounding.x * SMAASampleLevelZeroOffset(edgesTex, texcoord.xy, ivec2(1, 0)).g;
            factor.x -= rounding.y * SMAASampleLevelZeroOffset(edgesTex, texcoord.zw, ivec2(1, 1)).g;
            factor.y -= rounding.x * SMAASampleLevelZeroOffset(edgesTex, texcoord.xy, ivec2(-2, 0)).g;
            factor.y -= rounding.y * SMAASampleLevelZeroOffset(edgesTex, texcoord.zw, ivec2(-2, 1)).g;

            weights *= saturate(factor);
        }

        void main()
        {
            vec2 texcoord = (vNdc * 0.5) + 0.5;
            vec2 pixcoord = texcoord * SMAA_RT_METRICS.zw;

            // Offsets for the @PSEUDO_GATHER4 reads and the ends of the search loops.
            vec4 offset[3];
            offset[0] = mad(SMAA_RT_METRICS.xyxy, vec4(-0.25, -0.125, 1.25, -0.125), texcoord.xyxy);
            offset[1] = mad(SMAA_RT_METRICS.xyxy, vec4(-0.125, -0.25, -0.125, 1.25), texcoord.xyxy);
            offset[2] = mad(
                SMAA_RT_METRICS.xxyy,
                vec4(-2.0, 2.0, -2.0, 2.0) * float(SMAA_MAX_SEARCH_STEPS),
                vec4(offset[0].xz, offset[1].yw)
            );

            vec4 weights = vec4(0.0, 0.0, 0.0, 0.0);

            vec2 e = SMAASample(edgesTex, texcoord).rg;

            if (e.g > 0.0)
            {
                // Edge at north. Diagonals have both north and west edges; if one is found,
                // horizontal / vertical processing is skipped.
                weights.rg = SMAACalculateDiagWeights(texcoord, e, vec4(0.0));

                if (weights.r == -weights.g)
                {
                    vec2 d;

                    // Distance to the left.
                    vec4 coords;
                    coords.x = SMAASearchXLeft(offset[0].xy, offset[2].x);
                    coords.y = offset[1].y;
                    d.x = coords.x;

                    // Left crossing edges, two at a time through bilinear filtering.
                    float e1 = SMAASampleLevelZero(edgesTex, coords.xy).r;

                    // Distance to the right.
                    coords.z = SMAASearchXRight(offset[0].zw, offset[2].y);
                    d.y = coords.z;

                    d = abs(round(mad(SMAA_RT_METRICS.zz, d, -pixcoord.xx)));

                    // The area texture is compressed quadratically.
                    vec2 sqrt_d = sqrt(d);

                    float e2 = SMAASampleLevelZeroOffset(edgesTex, coords.zy, ivec2(1, 0)).r;

                    weights.rg = SMAAArea(sqrt_d, e1, e2, 0.0);

                    coords.y = texcoord.y;
                    SMAADetectHorizontalCornerPattern(weights.rg, coords.xyzy, d);
                }
                else
                {
                    e.r = 0.0; // Skip vertical processing.
                }
            }

            if (e.r > 0.0)
            {
                // Edge at west.
                vec2 d;

                // Distance to the top.
                vec4 coords;
                coords.y = SMAASearchYUp(offset[1].xy, offset[2].z);
                coords.x = offset[0].x;
                d.x = coords.y;

                float e1 = SMAASampleLevelZero(edgesTex, coords.xy).g;

                // Distance to the bottom.
                coords.z = SMAASearchYDown(offset[1].zw, offset[2].w);
                d.y = coords.z;

                d = abs(round(mad(SMAA_RT_METRICS.ww, d, -pixcoord.yy)));

                vec2 sqrt_d = sqrt(d);

                float e2 = SMAASampleLevelZeroOffset(edgesTex, coords.xz, ivec2(0, 1)).g;

                weights.ba = SMAAArea(sqrt_d, e1, e2, 0.0);

                coords.x = texcoord.x;
                SMAADetectVerticalCornerPattern(weights.ba, coords.xyxz, d);
            }

            outWeights = weights;
        }
        """;

    private const string SmaaBlendFragmentBody = """
        // Bindings follow the descriptor set: 0 source colour, 1 edges, 2 blending weights, 3 area, 4 search.
        layout(set = 0, binding = 0) uniform sampler2D colorTex;
        layout(set = 0, binding = 2) uniform sampler2D blendTex;
        layout(location = 0) out vec4 outColor;

        void main()
        {
            vec2 texcoord = (vNdc * 0.5) + 0.5;
            vec4 offset = mad(SMAA_RT_METRICS.xyxy, vec4(1.0, 0.0, 0.0, 1.0), texcoord.xyxy);

            // Blending weights for the current pixel.
            vec4 a;
            a.x = SMAASample(blendTex, offset.xy).a; // Right
            a.y = SMAASample(blendTex, offset.zw).g; // Top
            a.wz = SMAASample(blendTex, texcoord).xz; // Bottom / Left

            vec4 color;
            if (dot(a, vec4(1.0, 1.0, 1.0, 1.0)) < 1e-5)
            {
                color = SMAASampleLevelZero(colorTex, texcoord);
            }
            else
            {
                bool h = max(a.x, a.z) > max(a.y, a.w); // max(horizontal) > max(vertical)

                vec4 blendingOffset = vec4(0.0, a.y, 0.0, a.w);
                vec2 blendingWeight = a.yw;
                SMAAMovc(bvec4(h, h, h, h), blendingOffset, vec4(a.x, 0.0, a.z, 0.0));
                SMAAMovc(bvec2(h, h), blendingWeight, a.xz);
                blendingWeight /= dot(blendingWeight, vec2(1.0, 1.0));

                vec4 blendingCoord = mad(blendingOffset, vec4(SMAA_RT_METRICS.xy, -SMAA_RT_METRICS.xy), texcoord.xyxy);

                // Bilinear filtering mixes the current pixel with the chosen neighbour.
                color = blendingWeight.x * SMAASampleLevelZero(colorTex, blendingCoord.xy);
                color += blendingWeight.y * SMAASampleLevelZero(colorTex, blendingCoord.zw);
            }

            // The presentation image is opaque; keep alpha at 1 so the UI overlay blends as before.
            outColor = vec4(color.rgb, 1.0);
        }
        """;

    private const string SmaaWeightConfig = """
        // Preset "High" of the reference implementation (Smaa.cs repeats these numbers; the smoke test locks them).
        // Threshold lowered from the reference 0.1 and paired with colour edge detection: distant silhouettes
        // after tone mapping + aerial haze sit at 0.03-0.08 display-space contrast and were skipped entirely.
        #define SMAA_THRESHOLD 0.05
        #define SMAA_MAX_SEARCH_STEPS 16
        #define SMAA_MAX_SEARCH_STEPS_DIAG 8
        #define SMAA_CORNER_ROUNDING 25

        #define SMAA_AREATEX_MAX_DISTANCE 16
        #define SMAA_AREATEX_MAX_DISTANCE_DIAG 20
        #define SMAA_AREATEX_PIXEL_SIZE (1.0 / vec2(160.0, 560.0))
        #define SMAA_AREATEX_SUBTEX_SIZE (1.0 / 7.0)
        #define SMAA_SEARCHTEX_SIZE vec2(66.0, 33.0)
        #define SMAA_SEARCHTEX_PACKED_SIZE vec2(64.0, 16.0)
        #define SMAA_CORNER_ROUNDING_NORM (float(SMAA_CORNER_ROUNDING) / 100.0)
        """;

    public static readonly string SmaaEdgeFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450\n#define SMAA_THRESHOLD 0.05",
        SmaaCommon,
        SmaaEdgeFragmentBody
    );

    public static readonly string SmaaWeightFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        SmaaWeightConfig,
        SmaaCommon,
        SmaaWeightFragmentBody
    );

    public static readonly string SmaaBlendFragment = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        SmaaCommon,
        SmaaBlendFragmentBody
    );
}
