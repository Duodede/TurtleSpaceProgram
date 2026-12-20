using System;

namespace TSP.Render;

/// <summary>
///     Waterfall-style plume shader sources.
///     <para>
///         This is a re-implementation of the idea behind Waterfall's "Additive (Dynamic)" shader
///         (<c>Source/ShaderLab/Additive Dynamic.shader</c>), not a port of its assets: one open unit cone whose
///         radius is expanded along its axis, drawn with <c>One/One</c> additive blending. The shape, colour, noise
///         and fade all come from thirteen <c>vec4</c>s of push constants, so a template layer (core / sheath / haze /
///         shock placeholder / nozzle glow) is a parameter set rather than a solver output.
///     </para>
///     <para>
///         The vertex stage expands the cone and places it in render space from the apex, the axis and two
///         orthonormal basis vectors computed on the fly; it deliberately does not go through a matrix. The
///         fragment stage reproduces the parts of the reference shader that carry the look: the planarised Fresnel
///         (which keeps the rim of the tube visible from every angle), the tint gradient driven by the opacity
///         gradient, tile-scrolling RGBA noise, the three fade terms (axial fade in, tail fade out, circumferential
///         symmetry) and a soft intersection against the scene depth so the cone does not cut a hard edge into the
///         ground or the hull.
///     </para>
///     <para>
///         Everything is authored in render space (camera-relative), like the rest of the frame: the CPU hands over
///         positions that are already origin-relative (<see cref="PlumeInstance" /> is documented to be in render
///         space), so no floating-origin conversion happens here.
///     </para>
///     <para>
///         The shock train is a physical boundary wave, not a display-space ripple: both stages evaluate
///         <c>R/R_e = 1 + g*x/R_e + |A|*G(2*pi*x/lambda)*exp(-x/L_d)</c> from the four <c>outline</c> push constants
///         that <see cref="PlumeOutline" /> computed from the nozzle state (signed amplitude, cell length, spreading
///         rate, decay length), with a 0.05 floor so the envelope can never cross the axis. <c>G</c> is the negative
///         Gerstner profile <c>cos(theta)</c> with <c>phase = theta + q*sin(theta)</c>: the outlet is a round crest
///         and half a cell downstream is a sharp trough. On top of that the
///         fragment stage draws the four explicit shock stations the CPU solved for (two more <c>vec4</c>s): a soft
///         Gaussian in <c>x</c> times a radial Gaussian, brightened and whitened where the shock stands. The fragment
///         then fades the emission out towards the silhouette while boosting the projected axis, so one shell reads
///         as gas with thickness instead of a cut-out card. Three octaves of tileable noise only roughen the edge;
///         they never move the wave phase.
///     </para>
/// </summary>
public static class ShaderSourcesWaterfallPlume
{
    /// <summary>
    ///     Push block shared by the two stages. Field names and order must match
    ///     <c>WaterfallPlumeConstants</c> byte for byte: thirteen <c>vec4</c>s, 208 bytes, which exceeds the 128 bytes
    ///     Vulkan guarantees and therefore needs the explicit <c>maxPushConstantsSize</c> check on the CPU side.
    /// </summary>
    private const string PushBlock = """
        layout(push_constant) uniform WaterfallPush
        {
            vec4 head;      // xyz = exit plane centre (render space), w = length in metres
            vec4 dir;       // xyz = exhaust axis (unit), w = exit radius in metres
            vec4 cam;       // xyz = camera position (render space), w = time in seconds
            vec4 shape;     // legacy expansion terms (the physical outline replaced them; kept for layout)
            vec4 optics;    // falloff, falloffStart, tintFalloff, brightness
            vec4 fresnel;   // fresnel, fresnelInvert, noise, max drawn radius in metres (for end-on views)
            vec4 fade;      // fadeIn, fadeOut, symmetry, symmetryStrength
            vec4 motion;    // speedU, speedV, tileU, tileV
            vec4 tint0;     // rgb = start tint (linear), w = clip brightness
            vec4 tint1;     // rgb = end tint (linear), w = noise seed
            vec4 outline;   // signed wave amplitude, cell length (m), spreading rate, decay length (m)
            vec4 shockPositions; // x1..x4 downstream station positions, metres
            vec4 shockStrengths; // S1..S4 station strengths, 0..1
        } push;
        """;

    /// <summary>
    ///     Negative Gerstner profile shared by both stages. The profile is <c>cos(theta)</c> with the phase mapping
    ///     <c>p = theta + q*sin(theta)</c> (<c>dp/dtheta = 1 + q*cos(theta)</c>). At theta = 0 the crest is
    ///     stretched (round and wide), at theta = pi the trough is compressed (sharp). The equation has a unique
    ///     solution for q = 0.35 and four Newton steps from theta = p are ample. The outlet must sit on the round
    ///     crest, so the plume uses <c>|A| * cos(theta)</c> with phase zero: the signed <c>A</c> plus a pi phase
    ///     shift would put x = 0 on the sharp extremum instead. Returns (cos(theta), d cos(theta)/dp) so the vertex
    ///     stage can keep its analytical normal.
    /// </summary>
    private const string GerstnerGlsl = """
        const float WaterfallGerstnerQ = 0.35;
        const int WaterfallGerstnerIterations = 4;

        vec2 WaterfallNegativeGerstner(float phase)
        {
            const float TAU = 6.28318530718;
            phase = mod(phase, TAU);
            float theta = phase;
            for (int i = 0; i < WaterfallGerstnerIterations; i++)
            {
                float f = theta + (WaterfallGerstnerQ * sin(theta)) - phase;
                float df = 1.0 + (WaterfallGerstnerQ * cos(theta));
                theta -= f / max(df, 1.0e-4);
            }

            float cosine = cos(theta);
            float dThetaDPhase = 1.0 / max(1.0 + (WaterfallGerstnerQ * cosine), 1.0e-4);
            return vec2(cosine, -sin(theta) * dThetaDPhase);
        }
        """;

    /// <summary>
    ///     The vertex stage. <c>location 1</c> (the mesh normal) is intentionally not consumed: the cone is a body
    ///     of revolution whose normal follows analytically from the expansion derivative, and skipping the
    ///     attribute keeps the pipeline free to bind a reduced vertex layout (the masked shadow stage does the same).
    /// </summary>
    private const string VertexHead = """
        #version 450

        layout(location = 0) in vec3 position;
        layout(location = 2) in vec2 uv;

        layout(set = 0, binding = 16) uniform sampler2D plumeNoise;

        layout(location = 0) out vec3 vWorld;
        layout(location = 1) out vec2 vUv;
        layout(location = 2) out float vAlong;
        layout(location = 3) out vec3 vNormal;
        layout(location = 4) out float vLump;
        """;

    private const string VertexBody = """
        void main()
        {
            // Local model: +Y is the axis, y in [0, 1] runs from the exit plane to the tail end, and the ring radius
            // is one, so xz is a point on the unit circle (its angle is the circumferential uv).
            float along = clamp(position.y, 0.0, 1.0);

            float jetLength = push.head.w;
            float exitRadius = max(push.dir.w, 1.0e-4);

            // Turbulent edge. Three octaves of the tileable plume noise in the plume's own cylindrical frame displace
            // the silhouette in and out; the combined lump is handed to the fragment stage so the radial attenuation
            // evaluates the same envelope instead of guessing at it. The circumferential coordinate is measured in
            // turns, so its wrap at the seam advances by a whole texture tile (2, 5 and 9) and the shell has no crease
            // along the seam meridian. This only roughens the edge: the wavelength and phase belong to the physical
            // outline below and are deliberately not offset by the noise.
            float angleTurns = (atan(position.z, position.x) * 0.15915494309) + 0.5;
            float noiseTime = push.cam.w;
            float coarse = textureLod(plumeNoise, vec2(angleTurns * 2.0, (along * 3.0) - (noiseTime * 0.6)), 0.0).r;
            float fine = textureLod(plumeNoise, vec2((angleTurns * 5.0) + 0.37, (along * 7.0) - (noiseTime * 1.3)), 0.0).g;
            float grain = textureLod(plumeNoise, vec2((angleTurns * 9.0) + 0.71, (along * 13.0) - (noiseTime * 2.1)), 0.0).b;
            float lump = (0.42 * coarse) + (0.30 * fine) + (0.28 * grain);
            float noiseAmount = clamp(push.fresnel.z, 0.0, 1.0);
            float turbAmp = 0.02 + (0.06 * noiseAmount);
            float turbulent = 1.0 + (turbAmp * (lump - 0.5));

            // Physical boundary wave, straight from PlumeOutline.Compute:
            //     R(x)/R_e = 1 + g * x/R_e + A * sin(2*pi*x/lambda) * exp(-x/L_d)
            // with x in metres downstream of the exit plane. Over-expanded jets have A < 0 (the first cell pinches
            // in), under-expanded ones A > 0 (the first cell balloons); the decay term fades the train out. There is
            // no extra frequency, phase offset or azimuthal term: the silhouette is this equation and nothing else.
            float x = along * jetLength;
            float cellLength = max(push.outline.y, 1.0e-4);
            float decayLength = max(push.outline.w, 1.0e-4);
            float waveNumber = 6.28318530718 / cellLength;
            // Negative Gerstner profile: the phase mapping is p = theta + q*sin(theta) and the profile is
            // cos(theta). Using |A| with phase zero puts x = 0 on the round crest (widest) and x = lambda/2 on the
            // sharp trough, for both over- and under-expanded jets. The small nozzle ramp only hides the open cone's
            // first texels; there is no positive-half suppression and no hard cap.
            vec2 gerstner = WaterfallNegativeGerstner(waveNumber * x);
            float waveProfile = gerstner.x;
            float dWaveProfileDPhase = gerstner.y;
            float nozzleRamp = smoothstep(0.0, max(cellLength * 0.08, 1.0e-4), x);
            float boundaryWave = abs(push.outline.x)
                * waveProfile
                * exp(-x / decayLength)
                * nozzleRamp;
            float meanRadius = 1.0 + (push.outline.z * (x / exitRadius));
            float envelope = meanRadius + boundaryWave;
            float radialProfile = max(envelope * turbulent, 0.05);

            vec2 planar = position.xz * radialProfile;

            // Orthonormal basis around the axis, built here instead of being pushed. The reference vector has to
            // flip near +/-Y: cross(axis, up) with an axis parallel to Y is the zero vector and normalising it
            // produces NaNs (the same trap that broke --plume-focus 4 on a vertical plume). The basis also has to
            // be a right-handed (right, up, axis) triple, so up = cross(right, axis) - never cross(up, axis).
            vec3 axis = normalize(push.dir.xyz);
            vec3 reference = abs(axis.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
            vec3 right = normalize(cross(axis, reference));
            vec3 up = cross(right, axis);

            vec3 world = push.head.xyz
                + (axis * (along * jetLength))
                + (right * (planar.x * exitRadius))
                + (up * (planar.y * exitRadius));

            // Normal of the boundary surface. R(a) = R_e * (mean + wave) with x = a * jetLength, so
            // dR/da = R_e * [g * jetLength/R_e + A * (k*cos(kx) - sin(kx)/L_d) * exp(-x/L_d) * jetLength].
            // The inverse-transpose of the local->world map (radial * R_e, axial * jetLength) turns that into
            // radial * jetLength + axial * -R' * R_e; the turbulent derivative is left out (sub-percent, softens rim).
            float waveDerivative = abs(push.outline.x)
                * ((waveNumber * dWaveProfileDPhase) - (waveProfile / decayLength))
                * exp(-x / decayLength)
                * nozzleRamp;
            float radialDerivative = (push.outline.z * (jetLength / exitRadius))
                + (waveDerivative * jetLength);

            vec2 ring = position.xz;
            float ringLength = length(ring);
            ring = ringLength > 1.0e-5 ? ring / ringLength : vec2(1.0, 0.0);

            vec3 normal = (right * (ring.x * jetLength))
                + (up * (ring.y * jetLength))
                - (axis * (radialDerivative * exitRadius));
            float normalLength = length(normal);
            vNormal = normalLength > 1.0e-6 ? normal / normalLength : axis;

            vWorld = world;
            vUv = uv * push.motion.zw;
            vAlong = along;
            vLump = lump;

            gl_Position = frame.viewProj * vec4(world, 1.0);
        }
        """;

    /// <summary>
    ///     The fragment stage. Declares <c>sceneDepth</c> as a plain <c>sampler2D</c>; the MSAA variant is produced by
    ///     replacing it with <c>sampler2DMS</c> and defining <c>MSAA_DEPTH</c> (see <see cref="Fragment" />).
    /// </summary>
    private const string FragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorld;
        layout(location = 1) in vec2 vUv;
        layout(location = 2) in float vAlong;
        layout(location = 3) in vec3 vNormal;
        layout(location = 4) in float vLump;
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        layout(set = 0, binding = 16) uniform sampler2D plumeNoise;
        layout(location = 0) out vec4 outColor;
        """;

    private const string FragmentBody = """
        // Width of the soft intersection against opaque geometry, in metres. A hard depth test plus additive
        // blending makes the cone end in a razor edge wherever it meets the ground or the hull, which reads as a
        // card sticking out of the model rather than as gas; this fade turns the intersection into a soft knee.
        const float WaterfallSoftDistance = 0.05;

        // The cone is rasterised double-sided, so a view ray through the plume crosses two shells: the near wall and
        // the far wall. Every term below that shapes the emission - the planarised Fresnel (which takes the absolute
        // value of the normal dot), the radial attenuation (which measures a distance from the projected axis) and
        // the axial profile (which reads the interpolated downstream coordinate) - is symmetric in the sign of the
        // surface normal. Both shells therefore shade identically and would add up to twice the emission the
        // templates were authored against. Halving it here keeps the layer curves the only place that decides how
        // bright a plume is, and it is what makes the flame read the same from any camera angle.
        const float WaterfallShellGain = 0.5;

        vec2 WaterfallResolution()
        {
        #if MSAA_DEPTH
            return vec2(textureSize(sceneDepth));
        #else
            return vec2(textureSize(sceneDepth, 0));
        #endif
        }

        // Distance from the camera to the first opaque surface behind this pixel. The depth image is sampled as a
        // texture rather than tested, so with 4x MSAA there are four samples per pixel: reversed-Z keeps the
        // nearest surface at the largest value (0 is the far plane), which is the one a soft intersection has to
        // respect. Taking only sample zero clips against a quarter of the real surface and leaves a visible step
        // along geometry edges.
        float WaterfallSceneDistance(vec2 fragmentCoord)
        {
            vec2 resolution = WaterfallResolution();
            ivec2 pixel = clamp(ivec2(fragmentCoord), ivec2(0), ivec2(resolution) - ivec2(1));

        #if MSAA_DEPTH
            // Reversed-Z: the nearest covered sample is the largest value; 0 is the far plane.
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

        void main()
        {
            vec3 axis = normalize(push.dir.xyz);
            vec3 V = normalize(push.cam.xyz - vWorld);
            vec3 N = normalize(vNormal);

            // Radial attenuation, which is what turns the cone from a lit shell into a volume. The mesh is a shell,
            // so the reconstructed radial distance |vWorld - axis| is always the local surface radius and a naive
            // ratio would be one at every fragment. What actually varies across the projected cone is how far the
            // surface point sits from the axis *in the image plane*: on the axis of the projected cone the far wall
            // lies almost behind the axis (small offset), while at the silhouette the surface normal is tangent to
            // the view (offset = radius). Measuring the radial vector perpendicular to the view direction gives that
            // coordinate, is exactly 1 at the silhouette and 0 on the projected axis, and needs no extra push data:
            // the axial position comes back from vWorld with the same expansion polynomial the vertex stage used.
            vec3 relative = vWorld - push.head.xyz;
            float axialDistance = dot(relative, axis);

            // Same physical boundary wave and turbulent lump the vertex stage used, so the radial attenuation
            // measures the radius of the deformed shell rather than of a smooth cone. The lump is the interpolated
            // vertex value: sampling the noise here again would put the shading contour somewhere the geometry is
            // not. The wave is R/R_e = 1 + g*x/R_e + |A|*G(2*pi*x/lambda)*exp(-x/L_d), where G is the negative
            // Gerstner cos profile solved by the same function as the vertex stage; x = 0 is the round crest.
            float x = vAlong * push.head.w;
            float exitRadius = max(push.dir.w, 1.0e-4);
            float cellLength = max(push.outline.y, 1.0e-4);
            float decayLength = max(push.outline.w, 1.0e-4);
            float waveNumber = 6.28318530718 / cellLength;
            vec2 gerstner = WaterfallNegativeGerstner(waveNumber * x);
            float waveProfile = gerstner.x;
            float dWaveProfileDPhase = gerstner.y;
            float nozzleRamp = smoothstep(0.0, max(cellLength * 0.08, 1.0e-4), x);
            float boundaryWave = abs(push.outline.x)
                * waveProfile
                * exp(-x / decayLength)
                * nozzleRamp;
            float meanRadius = 1.0 + (push.outline.z * (x / exitRadius));
            float envelope = meanRadius + boundaryWave;
            float turbAmp = 0.02 + (0.06 * clamp(push.fresnel.z, 0.0, 1.0));
            float turbulent = 1.0 + (turbAmp * (vLump - 0.5));
            float radialProfile = max(envelope * turbulent, 0.05);
            float localRadius = max(push.dir.w * radialProfile, 1.0e-5);
            vec3 radialVector = relative - (axis * axialDistance);
            float viewDepth = dot(radialVector, V);
            float screenRadial = length(radialVector - (V * viewDepth));
            float sideRatio = clamp(screenRadial / localRadius, 0.0, 1.0);

            // End-on (camera on the exhaust axis, looking into or out of the nozzle) the shell projects as the
            // annulus between the exit ring and the widest ring, and a surface point's screen offset from the
            // projected axis is its own radius — the side-view measure is 1 on every fragment, so the radial fade
            // would erase the whole flame. There the radial coordinate is the ring radius relative to the widest
            // drawn ring (package.fresnel.w), which reproduces the same bright-inner / fading-outer profile as a
            // projected disc. The blend runs over the range where the projected axis is degenerating.
            float endOn = smoothstep(0.55, 0.92, abs(dot(V, axis)));
            float endOnRatio = clamp(localRadius / max(push.fresnel.w, 1.0e-5), 0.0, 1.0);
            float radialRatio = mix(sideRatio, endOnRatio, endOn);

            // Explicit shock stations, solved on the CPU. Each station is a soft Gaussian in the downstream
            // coordinate (width 0.10 cell) times a narrow radial profile, so it reads as a diamond/circular knot on
            // the axis and not as a bright line across the whole flame. The radial profile is a narrow Gaussian with
            // an explicit cutoff that reaches zero before the silhouette: centre bright, edges dark. The 2.5 gain is
            // a display calibration (the physical station strengths are small in the dim outer layers); it does not
            // move the station positions.
            const float ShockNodeGain = 2.5;
            float nodeWidth = max(push.outline.y * 0.10, 1.0e-3);
            float radialKnot = exp(-((radialRatio * radialRatio) / (0.28 * 0.28)))
                * (1.0 - smoothstep(0.55, 0.95, radialRatio));
            float node = 0.0;
            float d0 = (x - push.shockPositions.x) / nodeWidth;
            float d1 = (x - push.shockPositions.y) / nodeWidth;
            float d2 = (x - push.shockPositions.z) / nodeWidth;
            float d3 = (x - push.shockPositions.w) / nodeWidth;
            node += push.shockStrengths.x * exp(-(d0 * d0));
            node += push.shockStrengths.y * exp(-(d1 * d1));
            node += push.shockStrengths.z * exp(-(d2 * d2));
            node += push.shockStrengths.w * exp(-(d3 * d3));
            node = clamp(node * radialKnot, 0.0, 1.0);

            // Fade the shell to zero at the silhouette (soft outline instead of a cut-out card) while making the
            // projected axis up to 1.65x brighter (a thick column of gas instead of an empty tube). The square-root
            // term keeps the falloff convex so the brightness drops slowly through the body and quickly at the rim.
            // The smoothstep is written in ascending edge order on purpose: GLSL leaves smoothstep undefined when
            // edge0 >= edge1, and some drivers do return NaN for it.
            float radialFade = 1.0 - smoothstep(0.78, 1.0, radialRatio);
            float radialBody = 0.55 + (1.1 * sqrt(max(0.0, 1.0 - (radialRatio * radialRatio))));
            float volume = radialFade * radialBody;

            // Planarised Fresnel, straight from Waterfall's Additive (Dynamic) shader. The usual dot(N, V) rim term
            // collapses a conical shell into a thin outline; flattening both the normal and the view direction into
            // the plane spanned by the axis and the normal instead measures how much of the *tube's* cross section
            // the eye looks through, which is what makes a translucent sheet of gas read as a volume. Both crosses
            // are guarded: on the axis they vanish and normalising them would return NaNs.
            vec3 flowAxis = cross(cross(axis, N), N);
            float flowLength = length(flowAxis);
            vec3 flow = flowLength > 1.0e-5 ? flowAxis / flowLength : N;

            vec3 viewAxis = cross(cross(V, flow), flow);
            float viewLength = length(viewAxis);
            vec3 view = viewLength > 1.0e-5 ? viewAxis / viewLength : V;

            // End-on the tube wall is perpendicular to the view on every fragment, so the planarised Fresnel reads
            // rim = 0 across the whole projected disc and blacks the flame out together with the radial fade. Let
            // the projected radial coordinate play the rim's role there: 1 on the bright inner ring, 0 at the
            // outer edge, which keeps the Fresnel falloff continuous with the volume term.
            float sideRim = smoothstep(0.0, 1.0, abs(dot(N, view)));
            float rim = mix(sideRim, 1.0 - endOnRatio, endOn);

            // Opacity gradient along the tube. vAlong is the mesh's axial uv (the generator writes uv.y = ring / rings
            // and position.y = the same parameter), so it is measured from the exit plane: 0 at the nozzle, 1 at the
            // tail. Waterfall's source mesh runs its MainTex V the other way round (its UV.y is 1 at the nozzle), and
            // the whole gradient - falloff, tint and the noise wash-out - was authored against that convention.
            // Evaluating it on (1 - vAlong) therefore reproduces the reference: dense and hot at the exit plane,
            // thin and cool at the tail. The fade-in and tail-fade terms below stay nozzle-relative, exactly like
            // Waterfall's plumePos, so they are not flipped.
            float axial = 1.0 - vAlong;
            float falloffBase = max(min(1.0, (1.0 + push.optics.y) * axial), 1.0e-4);
            float fade = pow(falloffBase, max(push.optics.x, 0.0));

            // Colour runs from the tail tint towards the start tint as the gas leaves the nozzle, with the rim folded
            // in so the edges cool off slightly faster than the core. The blend is driven by the axial coordinate,
            // not by the opacity falloff: tying it to `fade` made a long plume one flat white column, because the
            // gentle falloff that keeps the tail visible is the same curve that would have cooled it down. The
            // layer's `tintFalloff` (optics.z) is the exponent on the coordinate, so each layer still decides how
            // fast it cools.
            float tintBlend = pow(max(axial * ((rim * 0.5) + 0.5), 1.0e-4), max(push.optics.z, 0.0));
            vec3 tint = mix(push.tint1.rgb, push.tint0.rgb, tintBlend);

            // At a shock station the gas is compressed and hotter, so the knot is nudged towards white. The mix is
            // only 15% and follows the same narrow radial profile, so the knot has no hard rim and no wide band.
            tint = mix(tint, vec3(1.0), 0.15 * node);

            // Scrolling RGBA tile noise. `noise` (fresnel.z) is the contrast control of the reference shader: at 0
            // the sample is a flat mid grey, at 1 it is the texture as authored. Mixing it towards white by the
            // opacity gradient keeps the throat smooth - texture detail right at the exit plane reads as dirt on
            // the nozzle rather than as turbulence.
            vec3 noiseSample = texture(plumeNoise, vUv + (push.motion.xy * push.cam.w)).rgb;
            float noiseAmount = clamp(push.fresnel.z, 0.0, 1.0);
            vec3 noiseContrast = mix(vec3(0.5), noiseSample, noiseAmount);
            vec3 noiseFactor = mix(noiseContrast, vec3(1.0), fade);

            // Axial fade in: the cone starts at zero width, so a linear ramp over the first `fadeIn` of its length
            // hides the polygonal exit ring.
            fade *= smoothstep(0.0, max(push.fade.x, 0.001), vAlong);

            // Tail fade out, in Waterfall's form: the fraction (fadeOut + along - 1) / fadeOut is how far past the
            // start of the tail section this fragment is, and it is subtracted from the rim term so the tube closes
            // along its silhouette instead of ending on a flat cap. A fadeOut of zero leaves the whole length.
            float tailSpan = max(push.fade.y, 0.001);
            float tailCut = max(0.0, (push.fade.y + vAlong - 1.0) / tailSpan);
            fade *= max(0.0, rim - tailCut);

            // Circumferential symmetry: bright ribs around the tube. vUv.x is tiled, so the raw mesh uv is recovered
            // by dividing the tile out; the guard covers a zero tile.
            float tileU = push.motion.z;
            float symmetryU = abs(tileU) > 1.0e-5 ? vUv.x / tileU : vUv.x;
            float rib = cos(push.fade.z * 3.14159265 * symmetryU);
            fade *= (1.0 - push.fade.w) + (push.fade.w * rib * rib);

            // The boundary wave is a shape feature, not a separate bright object: emission follows the gas and the
            // only extra structure is the physical contour itself. The old cos^8 axial bars, node whitening and
            // in-phase brightness ripple are gone - they read as painted highlights rather than as compressions.

            // Fresnel and inverted Fresnel, both modulated by the noise so the highlight does not have a hard edge
            // where the texture darkens. The inverted term is the reference shader's "thicker at grazing angles"
            // contribution and needs its exponent clamped: it diverges towards zero.
            vec3 fresnelShape = vec3(1.0) - noiseFactor + (0.5 * noiseAmount);
            vec3 rimExponent = max(fresnelShape * push.fresnel.x, vec3(0.0));
            vec3 rimTerm = pow(vec3(max(rim, 1.0e-4)), rimExponent);

            // Ascending edges on purpose: GLSL leaves smoothstep undefined when edge0 >= edge1.
            float rimInverted = 1.0 - smoothstep(0.0, 1.0, abs(dot(N, normalize(V))));
            vec3 invertedExponent = clamp(fresnelShape * push.fresnel.y, vec3(0.001), vec3(10.0));
            vec3 invertedTerm = pow(vec3(max(rimInverted, 1.0e-4)), invertedExponent);

            // Waterfall multiplies the two Fresnel terms, which is exactly zero on the projected axis (rim = 1,
            // inverted = 0) and at the silhouette (rim = 0): that product draws a bright ring with a hollow core,
            // the "flashlight cone" look. The volume already comes from the radial attenuation above, so the
            // inverted term here only modulates the body instead of gating it. The result is a solid hot core with
            // the grazing-angle boost kept at the sides.
            vec3 fresnelTerm = rimTerm * (0.62 + (0.38 * invertedTerm));

            // Soft intersection with the opaque scene, then the additive contribution. The pass does not write depth
            // and blends with One/One, so this is radiance only; the CPU clips it to `clipBrightness` so a runaway
            // parameter set cannot blow out the bloom chain.
            float sceneDistance = WaterfallSceneDistance(gl_FragCoord.xy);
            float worldDistance = length(vWorld - push.cam.xyz);
            fade *= smoothstep(0.0, WaterfallSoftDistance, sceneDistance - worldDistance);

            vec3 radiance = tint * fresnelTerm * fade * noiseFactor * volume
                * (1.0 + (ShockNodeGain * node)) * push.optics.w * WaterfallShellGain;
            outColor = vec4(clamp(radiance, vec3(0.0), vec3(push.tint0.w)), 0.0);
        }
        """;

    /// <summary>
    ///     Vertex shader source. <paramref name="multisampledDepth" /> is applied even though this stage samples no
    ///     depth, so both stages of a pipeline declare the same feature macro.
    /// </summary>
    public static string Vertex(bool multisampledDepth)
    {
        var head = InjectDepthMode(VertexHead, multisampledDepth);
        return string.Join(
            Environment.NewLine + Environment.NewLine,
            head,
            FrameGlsl(),
            PushBlock,
            GerstnerGlsl,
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
            GerstnerGlsl,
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









