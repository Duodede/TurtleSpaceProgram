using System;
using System.Globalization;

namespace TSP.Render;

/// <summary>
///     Rocket plume shader sources: the camera-facing volume integration, its heat-haze sibling and the shared field
///     sampling.
///     <para>
///         The volume comes from the runtime solver (see <see cref="ShaderSources.PlumeSim" />): a single three
///         dimensional texture in the jet's own box, sampled trilinearly, with the exhaust mass fraction deciding
///         what glows.
///     </para>
/// </summary>
internal static partial class ShaderSources
{
    /// <summary>Push block shared by the plume stages. Layout must match <c>PlumeConstants</c>.</summary>
    private const string PlumePushBlock = """
        layout(push_constant) uniform PlumePush
        {
            vec4 apexLength;        // xyz = exit plane centre, w = visible length
            vec4 axisExitRadius;    // xyz = exhaust direction, w = nozzle exit radius
            vec4 fieldDomain;       // half width, axial clustering, lateral clustering, exit density
            vec4 fieldWindow;       // shock cell fraction, shock strength, startup length fraction, 1 / ambient density
            vec4 colorParams;       // rgb = band emission colour, w = emission gain
            vec4 thermal;           // x = exit temperature, y = chamber temperature, z = throttle, w = radiant scale
            vec4 stateParams;       // x = time, y = distortion, z = soft distance, w = march radius
            vec4 terrainParams;     // x = impact distance, y = wall jet radius, z = wall jet strength, w = ground height
            vec4 morph;             // x = field spreading tangent, y = target spreading tangent, z = axial stretch, w = axial anchor (m)
            vec4 ambientTarget;     // x = ambient pressure the display gates should believe (Pa), yzw spare
        } pp;
        """;

    /// <summary>Blackbody chromaticity table plus the Stefan-Boltzmann radiance curve.</summary>
    private const string PlumeSpectrumGlsl = """
        // Chromaticity of a black body: the CPU bakes a Planck spectrum against the CIE matching functions and
        // stores the result normalised to unit luminance, so this lookup carries hue only.
        vec3 PlumeChromaticity(float kelvin)
        {
            float u = clamp((kelvin - 500.0) / 7500.0, 0.0, 1.0);
            return texture(plumeSpectrum, vec2(((u * 255.0) + 0.5) / 256.0, 0.5)).rgb;
        }

        // What counts as flame. The threshold is relative to the engine's own exit temperature, because that is the
        // only scale that means the same thing across propellants: hydrolox leaves the nozzle at 1190 K and kerosene
        // at 1280 K, but both mix down to a few hundred kelvin within a few diameters. The band is deliberately wide
        // on the cold side: an under-expanded plume cools hard as it balloons, and a gate that starts at 70% of the
        // exit temperature deletes the entire far field, which is what made the vacuum cases read as a small blob
        // at the nozzle.
        float PlumeFlameGate(float kelvin)
        {
            float exitTemperature = max(pp.thermal.x, 400.0);
            return smoothstep(0.30 * exitTemperature, 0.85 * exitTemperature, kelvin);
        }

        // Display radiance of a gas sample. A real T^4 law spans a factor of twenty inside one plume, which a fixed
        // exposure cannot show, so the exponent is softened - but only to 2.6. Softening it to 1.3 (the first
        // calibration) made the cool sheath read at half the brightness of the core, which is what kept the flame
        // from reading as a supersonic jet at all.
        float PlumeIntensity(float kelvin)
        {
            float normalized = max(kelvin, 300.0) / 1300.0;
            return pow(normalized, 2.6) * PlumeFlameGate(kelvin);
        }

        // Soot load, 0..1. The CPU premultiplies the band hue by the propellant's band share and normalises it to
        // unit luminance, so the luminance of colorParams.xyz *is* that share and the remainder is continuum. That
        // keeps the composition on one axis, works for both field paths, and avoids reading the baked path's
        // display absorption as if it were a soot measurement.
        float PlumeSootLoad()
        {
            float bandShare = clamp(dot(pp.colorParams.xyz, vec3(0.2126, 0.7152, 0.0722)), 0.0, 1.0);
            return 1.0 - bandShare;
        }

        // The two emitters are separated on purpose. The continuum is thermal: it needs a hot, dense sample and is
        // what the display temperature decides. The radical bands - OH(A-X, 306 nm), CH(A-X, 431 nm), C2
        // Swan(516 nm) - are chemiluminescence: they are produced where the exhaust reacts and then quench, so
        // they persist into gas whose static temperature has already collapsed. That is exactly the large, faint
        // blue cone a vacuum engine leaves behind, and gating the bands on the thermal flame gate (as a
        // single-emitter model must) deletes it entirely. The layer is also what gives a real plume its two-tone
        // structure: a blue-violet radical core inside an orange soot sheath.
        vec3 PlumeRadiance(float kelvin)
        {
            float soot = PlumeSootLoad();
            vec3 continuum = PlumeChromaticity(kelvin) * (0.10 + (0.90 * soot));
            return continuum * PlumeIntensity(kelvin);
        }

        vec3 PlumeBands(float kelvin, float exhaustFraction, float along, float densityGate, float ambientPressure)
        {
            // Survival is in plume lengths. The radicals are made in the reaction zone and quench as the jet
            // dilutes; how fast depends on how much ambient gas there is to mix with. A 1 kPa plume keeps its
            // blue envelope for several diameters, a sea-level one is quenched almost at once - the first cut
            // used one rate for both and either deleted the thin-atmosphere tail or filled the sea-level case
            // with a blue haze.
            float quench = mix(1.0, 2.2, smoothstep(3000.0, 80000.0, ambientPressure));
            float survival = exp(-quench * along);
            float presence = smoothstep(0.004, 0.10, exhaustFraction);
            float excitation = 0.15 + (0.85 * smoothstep(600.0, 1400.0, kelvin));

            // Vacuum display calibration. A rarefied plume radiates mostly through non-continuum bands and
            // recombination, which this model still carries as a band colour scaled by exhaust mass; per unit
            // mass that under-represents a vacuum plume by more than an order of magnitude, and the result is a
            // cone too faint to read at any exposure that keeps the core visible. The boost is confined to the
            // gas that has actually rarefied (densityGate) and to vacuum ambient conditions, so it cannot
            // brighten a sea-level or 10 kPa plume, and it disappears as the gas is compressed again.
            // The transition is deliberately narrow and sits below a few hundred pascals: at 1 kPa there is still
            // enough ambient gas to quench the radicals, and letting the boost reach that case turned the whole
            // 1 kPa cone into a white cloud (the first cut used 3 kPa as the top of the ramp).
            float vacuum = 1.0 - smoothstep(100.0, 800.0, ambientPressure);
            float rarefied = 1.0 - smoothstep(0.01, 0.25, densityGate);
            float gain = 1.0 + (80.0 * vacuum * vacuum * rarefied);

            return pp.colorParams.xyz * (0.85 * presence * survival * excitation * gain);
        }

        // The field carries the static temperature of the flow. The things that actually radiate - soot particles
        // and radical species - do not follow it all the way down: the expansion is fast enough that their internal
        // energy lags behind the translational one, which is why a plume keeps glowing well past the point where the
        // bulk gas has cooled to a few hundred kelvin. Two corrections, both monotone in temperature:
        //
        //  1. the shear layer runs a little hotter than the static state (the stagnation correction);
        //  2. once the gas has cooled below its own exit state, the radiators are treated as frozen, with a floor
        //     taken from the chamber temperature. The 0.35 factor is a display calibration with a physical anchor:
        //     it sits between the static and the stagnation state, and it is what keeps a vacuum plume a visible
        //     flame instead of a cold, transparent cone.
        //
        // `frozenGate` (the exhaust mass fraction, 0..1) confines the floor to gas that is still part of the jet: the
        // floor is a property of the exhaust, not of whatever trace of it the solve smeared across the box. The
        // Mach term is the other half: only a supersonic expansion freezes. A box that has filled with slow, mixed
        // gas - which is what a closed solve does at low ambient pressure - must not inherit the floor, or the whole
        // box glows and the plume reads as a cloud.
        // `densityGate` is the sample's exhaust density relative to the nozzle exit (1 in the core, far below 1
        // in the rarefied gas that has ballooned to fill a low-pressure box). The frozen floor is a property of
        // concentrated radiators - soot and radicals - so it has to switch off as they disperse; without this the
        // cold (about 330 K), supersonic cloud of a vacuum solve inherits a 1 200 K floor and fills the box with a
        // red glow that has no flame in it.
        float PlumeDisplayTemperature(float staticTemperature, float mach, float frozenGate, float densityGate)
        {
            // The stagnation correction is a shear-layer model, not a licence to heat every supersonic sample: a
            // rarefied vacuum plume reaches Mach 9, and 1 + 0.06 M^2 would turn its 330 K cloud into 1 800 K and
            // make the whole box glow. Past Mach 3 the correction saturates, which is where the shear heating that
            // it models stops growing anyway.
            float shearHeat = 0.06 * min(mach * mach, 9.0);
            float equilibrium = staticTemperature * (1.0 + shearHeat);
            float chamberTemperature = max(pp.thermal.y, 900.0);
            float frozen = 0.35 * chamberTemperature;
            float cooled = 1.0 - smoothstep(0.55, 0.95, staticTemperature / max(pp.thermal.x, 400.0));
            float supersonic = smoothstep(0.8, 2.2, mach);
            float concentrated = smoothstep(0.08, 0.40, densityGate);
            return max(equilibrium, frozen * cooled * supersonic * clamp(frozenGate, 0.0, 1.0) * concentrated);
        }

        // Afterburning. A fuel-rich exhaust leaves the nozzle carrying CO and H2, which keep burning with the
        // ambient oxygen in the mixing layer. It is the reason a sea-level kerosene plume grows a long, bright
        // orange sheath well past the supersonic core, and the reason a vacuum plume does not: with no ambient
        // gas there is nothing to burn. The strength therefore follows ambient pressure, acts only where
        // exhaust and air meet (never on the dense core), and is weak for a propellant that has little soot
        // or unburnt fuel left (hydrolox), which is the observed behaviour rather than a per-engine flag.
        float PlumeAfterburn(float temperature, float exhaustFraction, float ambientPressure, float absorption)
        {
            float oxygen = smoothstep(300.0, 6000.0, ambientPressure);
            float mixing = smoothstep(0.015, 0.14, exhaustFraction)
                * (1.0 - smoothstep(0.55, 0.95, exhaustFraction));
            // Soot is not the right axis here: a clean methalox plume still carries CO and H2 even with almost
            // no soot. The mass absorption coefficient separates the propellants the way the chemistry does
            // (hydrolox 1.2 leaves little unburnt fuel, kerosene 5.0 a lot).
            float fuel = smoothstep(1.5, 4.0, absorption);
            float peak = 0.62 * max(pp.thermal.y, 900.0);
            return mix(temperature, max(temperature, peak), 0.55 * oxygen * mixing * fuel);
        }

        // Display mapping local to the plume. ACES runs per channel in the composite pass, which drives every
        // bright core to white and is why the flame centre used to read as a flat (1,1,1) blob. Compressing the
        // plume's own highlights along luminance keeps the hue through the tone curve; the sky and the ground
        // keep the global curve, so this cannot change the rest of the frame.
        vec3 PlumeHuePreserving(vec3 radiance)
        {
            float luminance = dot(radiance, vec3(0.2126, 0.7152, 0.0722));
            float mapped = luminance / (1.0 + (0.80 * luminance));
            return radiance * (mapped / max(luminance, 1.0e-6));
        }
        """;

    /// <summary>
    ///     Solved field: the trilinear volume the compute solver publishes, addressed in the jet's own box. There is
    ///     no window and no blend here, which is the whole point: the only thing that can end the flame is the flow
    ///     itself.
    /// </summary>
    private const string PlumeVolumeGlsl = """
        layout(set = 1, binding = 0) uniform sampler3D plumeVolume;

        // Inverse of the solver's quadratic grid clustering: normalised coordinate -> cell coordinate.
        float PlumeUnstretch(float s, float a)
        {
            float b = 1.0 - a;
            return (-a + sqrt(max((a * a) + (4.0 * b * clamp(s, 0.0, 1.0)), 0.0))) / (2.0 * max(b, 1.0e-4));
        }

        // Render-space point -> normalised coordinate in the solver volume. `inside` is false below the exit plane or
        // outside the box, where the field does not exist and must not be extrapolated.
        //
        // Pressure morph: the solved field keeps the box it was built in, and the display warps that gas onto the
        // envelope the current ambient pressure calls for. The axial map is identity up to the anchor (the barrel
        // shock and the first cells are set by the exit Mach number, not by the ambient pressure) and stretches the
        // downstream tail; the radial map keeps the nozzle radius fixed and opens the cone by the ratio of the two
        // spreading tangents. Both maps collapse to the identity when the field pressure equals the target, which is
        // what keeps the look at a fixed pressure byte-identical to the un-morphed path.
        //
        // `jacobian` is the local volume ratio of that map (display volume / field volume). The gas is squeezed or
        // expanded by the warp, so its density and temperature have to follow: PlumeFieldAt divides the densities by
        // it and cools the gas isentropically.
        vec3 PlumeVolumeCoord(vec3 position, out bool inside, out float jacobian)
        {
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float targetLength = max(pp.apexLength.w, 1.0e-3);
            float halfWidth = max(pp.fieldDomain.x, 1.0e-3);
            float exitRadius = max(pp.axisExitRadius.w, 0.01);

            float anchor = clamp(pp.morph.w, 0.0, targetLength);
            float stretch = max(pp.morph.z, 1.0e-3);

            vec3 relative = position - apex;
            float alongTarget = dot(relative, axis);
            vec3 lateral = relative - (axis * alongTarget);

            float alongField = alongTarget <= anchor
                ? alongTarget
                : anchor + ((alongTarget - anchor) / stretch);
            float fieldLength = anchor + ((targetLength - anchor) / stretch);

            float targetEnvelope = exitRadius + (alongTarget * pp.morph.y);
            float fieldEnvelope = exitRadius + (alongField * pp.morph.x);
            float radialScale = fieldEnvelope / max(targetEnvelope, 1.0e-4);
            vec3 lateralField = lateral * radialScale;

            // Display volume / field volume: the radial map scales both lateral axes by 1/radialScale, and the
            // axial map scales the downstream part by `stretch`.
            float axialScale = alongTarget > anchor ? stretch : 1.0;
            jacobian = axialScale / max(radialScale * radialScale, 1.0e-6);

            vec3 tangent = normalize(cross(axis, abs(axis.y) > 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)));
            vec3 binormal = cross(axis, tangent);
            float u = dot(lateralField, tangent) / halfWidth;
            float v = dot(lateralField, binormal) / halfWidth;
            float s = alongField / fieldLength;

            inside = (s >= 0.0) && (s <= 1.0) && (abs(u) <= 1.0) && (abs(v) <= 1.0);

            float axialEta = PlumeUnstretch(s, pp.fieldDomain.y);
            float uEta = PlumeUnstretch(abs(u), pp.fieldDomain.z);
            float vEta = PlumeUnstretch(abs(v), pp.fieldDomain.z);
            float lateralU = (1.0 + (sign(u) * uEta)) * 0.5;
            float lateralV = (1.0 + (sign(v) * vEta)) * 0.5;

            return vec3(lateralU, lateralV, axialEta);
        }

        // Returns (exhaust mass per cubic metre, temperature kelvin, mach, density ratio).
        vec4 PlumeFieldAt(vec3 position)
        {
            bool inside;
            float jacobian;
            vec3 coord = PlumeVolumeCoord(position, inside, jacobian);
            if (!inside)
                return vec4(0.0);

            // The solver is a relaxation, not a guarantee: a cell that has not settled yet must not be allowed to
            // poison the integral with an infinity or a NaN (the reservoir state is 1.0 bar / 1.4 kg, so anything
            // beyond a few thousand kelvin is an artefact).
            vec4 texel = texture(plumeVolume, coord);
            if (!(texel.r >= 0.0))
                return vec4(0.0);

            // Morph thermodynamics. The warp expands the gas (jacobian > 1 on the way to vacuum), so its density
            // falls by the volume ratio and its static temperature follows the isentropic relation. Without this the
            // expanded field stays sea-level hot and dense, and the vacuum display gates paint a bright cloud where
            // the real plume is a thin, cold blue cone. Gamma is the exhaust's, not the ambient's; the spread across
            // the propellants is small enough for one constant.
            float inverse = clamp(1.0 / max(jacobian, 1.0e-3), 0.02, 64.0);
            float cooling = pow(inverse, 0.25);

            return vec4(
                min(texel.r * inverse, 64.0),
                clamp(texel.g * cooling, 0.0, 3200.0),
                clamp(texel.b / max(sqrt(cooling), 1.0e-3), 0.0, 32.0),
                clamp(texel.a * inverse, 0.0, 512.0)
            );
        }
        """;

    /// <summary>Wall jet: the thin sheet of gas that spreads along the surface after impingement.</summary>
    private const string PlumeWallJetGlsl = """
        // Empirical wall jet profile. r is measured from the axis/surface intersection, y is the height above the
        // surface. The constants come from the standard impinging-jet picture (thickness growing with radius,
        // emission falling like a power law, a thickened ring where the film jumps) and are not a solved field.
        float PlumeWallJetDensity(vec3 position, out float temperature)
        {
            temperature = 0.0;
            if (pp.terrainParams.z <= 0.001 || pp.terrainParams.x <= 0.0)
                return 0.0;

            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float exitRadius = max(pp.axisExitRadius.w, 0.01);
            vec3 hit = apex + (axis * pp.terrainParams.x);

            float height = position.y - pp.terrainParams.w;
            if (height < -0.05)
                return 0.0;

            float radius = length(position.xz - hit.xz);
            float radiusScale = max(pp.terrainParams.y, exitRadius);

            float thickness = exitRadius * (0.10 + (0.02 * radius / exitRadius));
            float vertical = exp(-(height / max(thickness, 0.01)) * (height / max(thickness, 0.01)));
            if (vertical < 0.002)
                return 0.0;

            float radial = pow((radius / exitRadius) + 1.0, -1.3) * (1.0 - smoothstep(radiusScale, radiusScale * 1.35, radius));

            // Hydraulic jump: the supercritical film thickens where it relaxes, which reads as a bright ring.
            float jump = (radius - pp.terrainParams.y) / max(0.25 * pp.terrainParams.y, 0.01);
            radial *= 1.0 + (2.5 * exp(-jump * jump));

            // The gas cools as it spreads, so the ring and the centre glow hotter than the outskirts.
            float spread = clamp(radius / max(radiusScale, 0.01), 0.0, 1.0);
            temperature = mix(pp.thermal.x * 0.95, max(pp.thermal.x * 0.45, 900.0), spread);

            return pp.terrainParams.z * vertical * radial;
        }
        """;

    /// <summary>
    ///     Sub-grid turbulence: the visible eddy field the solver does not resolve, sampled in the jet's own
    ///     cylindrical frame and advected downstream. Every visible fluctuation comes from this one field - the fold
    ///     of the shear layer, the tear in the flame edge, the contrast inside the gas - so the flame changes shape
    ///     while the plume itself stays where it is.
    /// </summary>
    private const string PlumeEddyGlsl = """
        // How fast the visible eddies stream downstream, in noise tiles per second. This is a display rate, not a
        // flow velocity: a real plume crosses its own length in about a third of a millisecond, which at 60 Hz
        // would decorrelate completely between frames (real footage is a steady flame with a violent shimmer for
        // exactly that reason). The rate is uniform along the jet on purpose: a per-sample rate taken from the
        // local Mach number shears the noise phase across every shock, and the shear grows without bound as time
        // advances, which turns the field into grain instead of gas.
        float PlumeEddyScroll()
        {
            return pp.stateParams.x * __EDDY_SCROLL__;
        }

        // One tile read four ways: two octaves along the jet, a projection across the radius and a low-frequency
        // lane field. The azimuth is the raw angle around the axis: the tile wraps in both directions, so there is
        // no seam to hide, and mirroring it (as the first versions did) mapped the top and the bottom of the plume
        // to the same coordinate - which made both edges move in and out together and turned the turbulence into a
        // symmetric breathing of the whole tail.
        //
        // Sampled with the implicit mip level, not at LOD 0. The texture covers a few metres of flame and the
        // marching loop steps through it in centimetres, so the lookup is heavily minified: reading the top mip
        // turns the tile into texel noise (measured: the far tail quadrupled in brightness because a
        // full-contrast noise field crosses an extinction threshold in isolated islands). The filtered sampling is
        // what a sampled flow property should look like at this scale.
        vec4 PlumeEddyField(vec3 position, float along, float radialFraction)
        {
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            vec3 relative = position - apex;

            vec3 tangent = normalize(cross(axis, abs(axis.y) > 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)));
            vec3 binormal = cross(axis, tangent);

            float angle = atan(dot(relative, binormal), dot(relative, tangent)) * 0.15915494309 + 0.5;
            float scroll = PlumeEddyScroll();

            // One feature per few exit diameters along the axis, so a long thin plume does not collapse into a
            // handful of smooth streaks and a short one does not turn into noise.
            float axialFeatures = clamp(pp.apexLength.w / (18.0 * max(pp.axisExitRadius.w, 0.01)), 1.0, 3.5);

            // The azimuth frequencies are low on purpose. A ray crosses the plume and sweeps through a large part
            // of the circumference, so a high azimuth frequency averages away inside one pixel and leaves the
            // silhouette steady; a low one keeps the structure coherent along the ray and lets the edge move. The
            // mapping is not mirrored: the first versions mirrored the angle, which mapped the top and the bottom
            // of the plume to the same coordinate, so both edges moved together and the turbulence read as a
            // symmetric breathing of the whole tail.
            float coarse = texture(plumeNoise, vec2(angle * 0.8, (along * 2.4 * axialFeatures) - scroll)).r;
            float fine = texture(plumeNoise, vec2((angle * 1.3) + 0.31, (along * 5.1 * axialFeatures) - (scroll * 1.4))).g;

            // A third projection that runs along the radius and counter-scrolls: one 2D tile looked like a surface
            // of revolution because the pattern only ever varied with the azimuth; multiplying by this gives the
            // product the look of a volume without a 3D texture.
            float fold = texture(plumeNoise, vec2((radialFraction * 2.2) + (along * 0.9), (along * 1.6) + (scroll * 0.7))).b;

            // Long lanes. The axial frequency is deliberately low: what a real tail dissolves into are structures
            // stretched along the flow, several diameters long. The higher octaves give blobs, which is what made
            // the first version read as noise instead of gas.
            float lane = texture(plumeNoise, vec2((angle * 0.5) + 0.17, (along * 0.8) - (scroll * 0.35))).r;

            return vec4(coarse, fine, fold, lane);
        }

        // Where this parcel of gas ends, as a fraction of the box. Deliberately large-scale and smooth: the visible
        // end of a flame is a few coherent tongues fading over a long stretch, not a per-sample mask. Thresholding
        // the full-resolution eddy field per sample (the first implementation) erased isolated samples, and the tail
        // read as the original plume with pixels punched out of it. The azimuth term gives the end a couple of
        // lobes, the lane term stretches them along the flow, and the radial term makes the sheath die before the
        // core so the cut turns into a taper.
        float PlumeDissolveFront(vec4 eddy, float radialFraction)
        {
            float azimuth = (eddy.x - 0.5) * 0.10;
            float lanes = (eddy.w - 0.5) * 0.14;
            float folds = (eddy.z - 0.5) * 0.06;
            float taper = 0.10 * smoothstep(0.25, 1.05, radialFraction);
            return 0.86 + azimuth + lanes + folds - taper;
        }

        // Radial displacement of the field lookup across the shear layer, metres. Zero on the axis (the core is a
        // solved flow, not a guess) and beyond the outer edge (there is nothing out there to displace), peaking
        // where the visible boundary sits. The amplitude rides the local envelope radius, so a ballooning vacuum
        // plume folds at the same relative scale as a confined sea-level one.
        //
        // This is the only place the volume lookup moves, and that is deliberate. An earlier implementation
        // meandered the whole lookup by up to a full exit radius at 2-4 Hz, which made the flame sway on its
        // nozzle - the one motion a supersonic jet does not have. A real plume is a stable cone whose boundary
        // rolls and tears; the body stays put.
        float PlumeShearDisplacement(vec4 eddy, float radialFraction, float localRadius, float along)
        {
            float band = smoothstep(0.30, 0.85, radialFraction) * (1.0 - smoothstep(1.00, 1.40, radialFraction));
            float grow = smoothstep(0.10, 0.50, along);
            float fold = ((eddy.x - 0.5) * 0.90) + ((eddy.y - 0.5) * 0.20);
            return fold * band * grow * localRadius * __EDDY_DISPLACEMENT__;
        }

        // Emission contrast: the shear layer is a chain of dense, hot rolls separated by thin, cool gaps, so the
        // gas a ray integrates is filamentary rather than a smooth cone. Gated to the shear band (the core is a
        // solved flow, and modulating it only opens artificial holes in the barrel) and growing downstream with
        // the mixing; the caller maps it to a multiplier around one.
        //
        // The weight is on the coarse octave and the lanes. The fine and radial projections vary over a few
        // centimetres of the ray, so using them here multiplies the per-sample emission by what is effectively
        // noise and the volume reads as speckle rather than as gas.
        float PlumeEddyContrast(vec4 eddy, float radialFraction, float along)
        {
            float shear = smoothstep(0.30, 0.95, radialFraction);
            float develop = smoothstep(0.04, 0.50, along);
            float rolls = ((eddy.x - 0.5) * 1.10) + ((eddy.w - 0.5) * 0.70) + ((eddy.y - 0.5) * 0.20);
            return rolls * shear * develop * __EDDY_CONTRAST__;
        }

        // How far the local flame edge moves in and out, as a fraction of the local envelope radius: the outer
        // boundary of the radial fade. Modulating that boundary with the same eddies is what makes the silhouette
        // itself change, and confining it to the boundary is what keeps the motion out of the body of the flame.
        // Coarse octave and lanes only, for the same reason as the contrast: a fine boundary offset would read as
        // a jittery, aliased outline.
        float PlumeEdgeNibble(vec4 eddy, float along)
        {
            float develop = smoothstep(0.03, 0.35, along);
            return (((eddy.x - 0.5) * 0.70) + ((eddy.w - 0.5) * 0.45) + ((eddy.y - 0.5) * 0.25)) * develop * __EDGE_NIBBLE__;
        }
        """;

    /// <summary>Per-engine phase for the pixel-level boil, so bench engines next to each other do not fizz in step.</summary>
    private const string PlumeSeedGlsl = """
        // The bench engines differ only by position, so hashing the exit plane gives each flame its own boil
        // instead of four copies pulsing in lockstep.
        float PlumeEngineSeed()
        {
            return fract(sin(dot(pp.apexLength.xyz, vec3(12.9898, 78.233, 37.719))) * 43758.5453);
        }
        """;

    /// <summary>
    ///     Fast lightness boil at the flame boundary: the sub-pixel brightness variation that a finite volume
    ///     integral cannot resolve and that a perfectly steady render lacks. It is a scalar over the whole pixel,
    ///     so it changes how deep the flame is and never its hue.
    ///     <para>
    ///         The returned weight is the important half. A real flame's core is steady and its edge is what
    ///         shimmers, so a boil painted uniformly over the whole silhouette reads as a flickering decal; the
    ///         weight confines it to the boundary and the tail. The coherent octaves live in the jet's own
    ///         cylindrical frame and stream downstream with the gas; the per-pixel hash on top is stepped rather
    ///         than scrolled, which is what makes the variation read as random instead of as a pattern sliding
    ///         across the flame.
    ///     </para>
    /// </summary>
    private const string PlumeBoilGlsl = """
        float PlumeBoilHash(vec2 p)
        {
            return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453123);
        }

        // x = signed boil in [-1, 1], y = where it is allowed to act (0..1). The coordinate is the point on the
        // view ray closest to the jet axis, which moves smoothly from pixel to pixel along the flame - a per-pixel
        // emission centroid would jitter between samples and turn the coherent part into white noise. Its impact
        // parameter, divided by the local envelope radius, says whether this pixel looks through the core (small)
        // or across the boundary (near one).
        vec2 PlumeBoil(vec3 origin, vec3 direction, vec2 pixel, float seed)
        {
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            vec3 apex = pp.apexLength.xyz;
            vec3 tangent = normalize(cross(axis, abs(axis.y) > 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)));
            vec3 binormal = cross(axis, tangent);

            vec3 closest = origin + (direction * max(dot(apex - origin, direction), 0.0));
            vec3 relative = closest - apex;
            float along = clamp(dot(relative, axis) / max(pp.apexLength.w, 1.0e-3), 0.0, 1.0);
            vec3 lateral = relative - (axis * dot(relative, axis));
            float angle = atan(dot(lateral, binormal), dot(lateral, tangent)) * 0.15915494309 + 0.5;
            float mirror = 1.0 - abs((2.0 * angle) - 1.0);

            float localRadius = mix(
                max(pp.axisExitRadius.w, 0.01),
                max(pp.stateParams.w, 0.01),
                along
            );
            float impact = length(lateral) / max(localRadius, 1.0e-3);

            // Boundary and tail. The floor keeps a little of the boil on the axis so a view straight down the jet
            // still breathes; the tail gate is what stops the near-field barrel from fizzing, which is where the
            // eye reads a real plume as rock steady.
            float edge = smoothstep(0.35, 0.90, impact) * (1.0 - smoothstep(1.05, 1.55, impact));
            float tail = smoothstep(0.06, 0.40, along);
            float gate = (0.18 + (0.82 * edge)) * tail;

            // Two octaves streaming down the axis at different rates: the coarse one carries the visible boil, the
            // fine one roughens it so the pattern does not repeat along the tail.
            float scroll = pp.stateParams.x * __FLICKER_SCROLL__;
            float coarse = textureLod(plumeNoise, vec2((mirror * 5.0) + (seed * 0.37), (along * 17.0) - scroll), 0.0).r;
            float fine = textureLod(plumeNoise, vec2((mirror * 9.0) + 0.41, (along * 31.0) + (scroll * 1.9)), 0.0).g;
            float weave = ((coarse * 0.62) + (fine * 0.38)) - 0.5;

            // The sub-pixel part: one hash per few pixels, re-rolled at a fixed rate. Stepping the clock is what
            // makes it flicker instead of drift.
            float boilFrame = floor((pp.stateParams.x * __FLICKER_STEP__) + (seed * 17.0));
            float grain = PlumeBoilHash((pixel * 0.46) + vec2(boilFrame * 7.13, boilFrame * 3.71)) - 0.5;

            float boil = clamp(
                (weave * __FLICKER_COHERENT__) + (grain * (1.0 - __FLICKER_COHERENT__)),
                -0.5,
                0.5
            ) * 2.0;

            return vec2(boil, gate);
        }
        """;

    private const string PlumeSharedGlsl = """
        vec2 PlumeResolution()
        {
        #if MSAA_DEPTH
            return vec2(textureSize(sceneDepth));
        #else
            return vec2(textureSize(sceneDepth, 0));
        #endif
        }

        // Distance to the first opaque surface along this pixel. With 4x MSAA the depth image has four samples per
        // pixel; taking only sample zero (as an earlier implementation did) clipped the plume against a quarter of
        // the real surface and left a hard edge. Scene depth is reversed-Z, so the largest value is the nearest
        // surface and 0 is the far plane — which is what clipping against the scene wants.
        float PlumeSceneDistance(vec2 fragmentCoord)
        {
            vec2 resolution = PlumeResolution();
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

        // Mass fraction of exhaust at a sample, from the two channels the solver publishes: r is exhaust mass per
        // cubic metre (rho * Y) and a is density relative to the ambient reservoir. Their ratio is Y scaled by the
        // reservoir density, so the CPU hands over 1 / rho_ambient in fieldWindow.w to normalise it.
        //
        // This gate is what stops the plume reading as a cloud. A finite-volume solve diffuses a trace of exhaust
        // through the entire box (the sponge relaxes the far field towards the reservoir, but never to exactly
        // zero), and once the frozen-expansion floor is in place that trace glows everywhere: a large box full of
        // two percent exhaust integrates to more light than the jet itself.
        float PlumeExhaustFraction(vec4 field)
        {
            return clamp((field.x / max(field.a, 1.0e-6)) * pp.fieldWindow.w, 0.0, 1.0);
        }

        // The exhaust gate is the only thing that keeps the far field from glowing: see PlumeExhaustFraction.
        float PlumeJetGate(vec4 field)
        {
            return smoothstep(0.02, 0.12, PlumeExhaustFraction(field));
        }

        // Exhaust density relative to the nozzle exit: 1 inside the core, small in gas that has expanded away.
        float PlumeDensityGate(vec4 field)
        {
            return field.x / max(pp.fieldDomain.w, 1.0e-9);
        }

        // How visible a shock crossing is, per propellant. The crossing is a compression, so it is brighter and
        // whiter than the gas around it; what decides whether the eye can see it is the contrast against that gas.
        // A clean hydrolox plume is almost transparent (mass absorption 1.2 m2/kg) and its diamonds read as bright
        // knots in a blue cone, while a sooty kerosene plume (5.0 m2/kg) is an opaque orange column that swallows
        // them. The absorption coefficient is the propellant axis the shader already carries, so this needs no
        // extra push slot. Hydrolox > methalox > kerosene, as observed.
        float PlumeMachDiskContrast()
        {
            float soot = smoothstep(__MACH_SOOT_LOW__, __MACH_SOOT_HIGH__, pp.thermal.w);
            return mix(__MACH_CONTRAST_CLEAN__, __MACH_CONTRAST_SOOT__, soot);
        }

        // Ambient pressure the display should believe, pascals. The morph push block carries the *current* ambient
        // pressure, so the bands, the afterburn and the Mach-disk gate follow the pressure the user set, not the
        // pressure the solved field was built at. The reservoir is air at 250 K, which is what the solver uses.
        float PlumeAmbientPressure()
        {
            return max(pp.ambientTarget.x, 1.0e-3);
        }

        // Shock crossings. The solver resolves the compression cells - a dump measured 1 279 -> 1 660 K and a
        // fourfold exhaust density on the axis in the first 1.5 m - but the volume integral and the display curve
        // average them into a few per cent of screen brightness: at 96 steps a cell is a handful of samples against
        // a bright afterburning sheath. The phase below is the cell length the CPU derives from the Mach angle and
        // the pressure mismatch, i.e. the same physics the solve is marching, so the crossings are stable instead of
        // the sub-pixel shimmer a barely resolved cell gives. What is drawn is only the crossing itself: a narrow
        // axial peak on the axis, where the oblique shocks meet and the compression is strongest, fading with radius
        // and over the three or four cells that survive before mixing takes over. Brightness only - the crossing is
        // hotter, so it is also a little whiter.
        //
        // The train decays cell by cell: each crossing loses compression to the mixing layer, so the first disk is
        // the brightest and the ones downstream fade instead of reading as a row of equal beads. The propellant
        // contrast is applied here so the whole accent scales together.
        float PlumeShockNode(float along, float radial)
        {
            float fraction = max(pp.fieldWindow.x, 0.005);
            float strength = clamp(pp.fieldWindow.y, 0.0, 1.0);
            float cell = along / fraction;
            float phase = cell - 0.55;
            float distance = phase - floor(phase + 0.5);
            float axialNode = exp(-(distance * distance) / 0.010);
            float core = exp(-(radial * radial) / 0.05);
            float axialFade = 1.0 - smoothstep(0.55, 0.95, along);
            float decay = exp(-__MACH_CELL_DECAY__ * cell);
            float ambient = PlumeAmbientPressure();
            return axialNode * core * axialFade * decay * smoothstep(2000.0, 20000.0, ambient) * strength
                * PlumeMachDiskContrast();
        }
        """;

    // Fixed-step stratified quadrature. A Gauss rule with eight nodes is only valid for a smooth integrand; a plume
    // with a shock train in it is not, and eight nodes turn into eight detached blobs. The near half of the ray gets
    // half of the samples because that is where the exit, the barrel shock and the first cells are.
    private const string PlumeQuadratureGlsl = """
        const int PlumeSteps = 96;
        const int PlumeNearSteps = 48;
        const float PlumeNearSplit = 0.15;

        // Absorption coefficient per unit of exhaust mass fraction per cubic metre, in square metres per kilogram.
        // Chosen so a dense core a metre deep is optically thick and the thin envelope stays translucent.
        const float PlumeAbsorption = 2.2;

        // Ray/cylinder clip against the field volume. The bound has to be this tight: a sphere around a long thin
        // jet gives its samples metres of empty space to spend on, and the result flickers.
        bool PlumeRayCylinder(
            vec3 origin,
            vec3 direction,
            vec3 apex,
            vec3 axis,
            float jetLength,
            float radius,
            out float enter,
            out float leave
        )
        {
            vec3 q = origin - apex;
            float x0 = dot(q, axis);
            float dx = dot(direction, axis);
            vec3 qPerp = q - (axis * x0);
            vec3 dPerp = direction - (axis * dx);

            float a = dot(dPerp, dPerp);
            float b = 2.0 * dot(qPerp, dPerp);
            float c = dot(qPerp, qPerp) - (radius * radius);

            float t0 = 0.0;
            float t1 = 1.0e20;

            if (a > 1.0e-7)
            {
                float discriminant = (b * b) - (4.0 * a * c);
                if (discriminant <= 0.0)
                {
                    enter = 0.0;
                    leave = 0.0;
                    return false;
                }

                float root = sqrt(discriminant);
                t0 = max(t0, (-b - root) / (2.0 * a));
                t1 = min(t1, (-b + root) / (2.0 * a));
            }
            else if (c > 0.0)
            {
                enter = 0.0;
                leave = 0.0;
                return false;
            }

            if (abs(dx) > 1.0e-6)
            {
                float ta = (0.0 - x0) / dx;
                float tb = (jetLength - x0) / dx;
                t0 = max(t0, min(ta, tb));
                t1 = min(t1, max(ta, tb));
            }
            else if (x0 < 0.0 || x0 > jetLength)
            {
                enter = 0.0;
                leave = 0.0;
                return false;
            }

            enter = max(t0, 0.0);
            leave = t1;
            return leave > enter;
        }

        // Interleaved gradient noise: breaks the step pattern without a texture.
        float PlumeDither(vec2 fragment)
        {
            return fract(52.9829189 * fract(dot(fragment, vec2(0.06711056, 0.00583715))));
        }
        """;

    /// <summary>Proxy quad: a camera-facing square around the box that contains the whole contribution.</summary>
    private const string PlumeVolumeVertexBody = """
        layout(location = 0) out vec3 vWorldPosition;

        void main()
        {
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float jetLength = max(pp.apexLength.w, 0.05);
            float radius = max(max(pp.stateParams.w, pp.axisExitRadius.w), pp.terrainParams.y);

            vec3 centre = apex + (axis * (jetLength * 0.5));
            float bound = (jetLength * 0.5) + radius + 0.35;

            vec3 right = frame.cameraRight.xyz;
            vec3 up = frame.cameraUp.xyz;

            vec2 corner;
            if (gl_VertexIndex == 0) corner = vec2(-1.0, -1.0);
            else if (gl_VertexIndex == 1) corner = vec2(1.0, -1.0);
            else if (gl_VertexIndex == 2) corner = vec2(1.0, 1.0);
            else if (gl_VertexIndex == 3) corner = vec2(-1.0, -1.0);
            else if (gl_VertexIndex == 4) corner = vec2(1.0, 1.0);
            else corner = vec2(-1.0, 1.0);

            vec3 world = centre + (right * (corner.x * bound)) + (up * (corner.y * bound));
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

    private const string PlumeGlowFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorldPosition;

        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        layout(set = 0, binding = 15) uniform sampler2D plumeSpectrum;
        layout(set = 0, binding = 16) uniform sampler2D plumeNoise;
        layout(location = 0) out vec4 outColor;
        """;

    /// <summary>Emission/absorption integral along the view ray.</summary>
    private const string PlumeGlowFragmentBody = """
        void main()
        {
            vec3 origin = frame.cameraPosition.xyz;
            vec3 direction = normalize(vWorldPosition - origin);

            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float jetLength = max(pp.apexLength.w, 0.05);
            float exitRadius = max(pp.axisExitRadius.w, 0.01);

            float sceneDistance = PlumeSceneDistance(gl_FragCoord.xy);
            float soft = max(pp.stateParams.z, 0.02);

            vec3 emission = vec3(0.0);

            // Optical mass collected at the shock crossings; turned into a brightness/whiteness accent after the
            // plume's own tone curve, where a step is still visible. `flameMass` is the same integral without the
            // node mask, so the accent is a fraction of what the ray actually emits and does not fade with distance.
            float shockMass = 0.0;
            float flameMass = 0.0;


            // --- Free jet ------------------------------------------------------------------------------------
            // Clip the ray to the volume the gas occupies. Using a generous bound here instead is a trap: it spreads
            // the samples over metres of empty space and the flame aliases into bands.
            // The box is deliberately wider than the visible plume (a vacuum jet balloons, then mixes out), so the
            // clip radius is the *emissive* envelope handed over from the CPU, not the box: marching 96 samples
            // across the box spends most of them on gas that is not part of the jet.
            float radiusBound = max(pp.stateParams.w, exitRadius) + 0.02;
            float enter;
            float leave;
            if (PlumeRayCylinder(origin, direction, apex, axis, jetLength, radiusBound, enter, leave))
            {
                leave = min(leave, sceneDistance + soft);
                if (leave > enter)
                {
                    float span = leave - enter;
                    float dither = PlumeDither(gl_FragCoord.xy);
                    float transmittance = 1.0;

                    for (int i = 0; i < PlumeSteps; i++)
                    {
                        float t;
                        float stepSize;
                        if (i < PlumeNearSteps)
                        {
                            t = ((float(i) + dither) / float(PlumeNearSteps)) * PlumeNearSplit;
                            stepSize = span * PlumeNearSplit / float(PlumeNearSteps);
                        }
                        else
                        {
                            float tail = (float(i - PlumeNearSteps) + dither) / float(PlumeSteps - PlumeNearSteps);
                            t = PlumeNearSplit + (tail * (1.0 - PlumeNearSplit));
                            stepSize = span * (1.0 - PlumeNearSplit) / float(PlumeSteps - PlumeNearSteps);
                        }

                        vec3 position = origin + (direction * (enter + (span * t)));
                        vec3 relative = position - apex;
                        float along = clamp(dot(relative, axis) / max(jetLength, 1.0e-4), 0.0, 1.0);
                        vec3 lateralVector = relative - (axis * dot(relative, axis));
                        float lateralDistance = length(lateralVector);
                        float localRadius = mix(exitRadius, max(pp.stateParams.w, exitRadius), along);
                        float lateralFraction = lateralDistance / max(localRadius, 1.0e-3);

                        // Sub-grid turbulence. One coherent eddy field drives every visible fluctuation: the
                        // displacement of the field lookup across the shear layer, the tear in the flame edge, the
                        // emission contrast and the outer boundary of the radial fade. Nothing displaces the jet
                        // as a whole - a real plume is a stable cone whose boundary rolls and churns, and an
                        // earlier implementation that swayed the entire lookup read as a flame on a wobbling stick.
                        vec4 eddy = PlumeEddyField(position, along, lateralFraction);
                        vec3 samplePosition = position;
                        if (lateralDistance > 1.0e-5)
                        {
                            float displacement = PlumeShearDisplacement(eddy, lateralFraction, localRadius, along);
                            samplePosition += (lateralVector / lateralDistance) * displacement;
                        }

                        vec4 field = PlumeFieldAt(samplePosition);
                        float exhaustFraction = PlumeExhaustFraction(field);
                        float jet = PlumeJetGate(field);
                        float densityGate = PlumeDensityGate(field);
                        float ambientPressure = PlumeAmbientPressure();

                        // One display temperature for the whole sample: the burn gate, the emission and the
                        // afterburn term must all agree, or a sample can be "hot enough to burn" and still radiate
                        // as if it were not.
                        float display = PlumeAfterburn(
                            PlumeDisplayTemperature(field.y, field.z, jet, densityGate),
                            exhaustFraction,
                            ambientPressure,
                            pp.thermal.w
                        );
                        if (field.x * jet > 0.0005)
                        {
                            // Visible length. A jet that has just lit has not filled its own box yet, so the CPU
                            // hands over the starting shock's progress as a fraction of the box and this gate turns
                            // it into a gas front that sweeps down the plume. Without it the flame pops to its
                            // established length on the first lit frame; with it, the extension is over in about a
                            // tenth of a second. Once established the gate becomes a long, soft fade instead of a
                            // cut: a real plume does not stop at the box wall, it thins out over its last metres.
                            float startupLength = clamp(pp.fieldWindow.z, 0.02, 1.0);
                            float gateWidth = mix(0.10, 0.26, smoothstep(0.90, 1.0, startupLength));
                            float taper = 1.0 - smoothstep(max(startupLength - gateWidth, 0.0), startupLength, along);

                            // Extinction. The flame ends where a large-scale dissolve front passes, not where a
                            // per-sample threshold happens to fall: the first implementation compared every sample's
                            // full-resolution noise against a rising threshold, which deleted isolated samples and
                            // made the tail read as the same plume with pixels erased. `survive` is a smooth
                            // multiplier, so the gas thins out instead of being cut.
                            float develop = smoothstep(0.10, 0.45, along);
                            float survive = 1.0;
                            float brightness = 1.0;
                            float tear = 0.0;
                            if (develop > 0.0)
                            {
                                float front = PlumeDissolveFront(eddy, lateralFraction);
                                float dissolve = smoothstep(front - 0.26, front, along);
                                survive = mix(1.0, 1.0 - dissolve, develop);

                                // Interior weighting: gas that has cooled below the display gate keeps only the
                                // coarse brightness structure, so the tail dims without acquiring holes.
                                float interior = smoothstep(1000.0, 1800.0, display);
                                float gateWeight = develop * max(interior, 0.60);

                                // Brightness structure: long lanes stretched along the flow plus the coarse eddies.
                                // The amplitude never reaches zero, because a multiplier that can reach zero is only
                                // a softer hole.
                                float lanes = ((eddy.w - 0.5) * 0.70) + ((eddy.x - 0.5) * 0.55);
                                brightness = mix(1.0, 1.0 + lanes, gateWeight);

                                // Filaments inside the gas: the shear layer is a chain of dense, hot rolls separated
                                // by thin, cool gaps. Zero on the axis and growing downstream with the mixing, so the
                                // near-field barrel stays clean while the tail breaks up.
                                tear = PlumeEddyContrast(eddy, lateralFraction, along);
                            }

                            // Emission and absorption are separate quantities, and conflating them was the single
                            // reason an under-expanded plume looked transparent: emission was weighted by
                            // (1 - exp(-sigma ds)), i.e. by its own opacity, so any optically thin sample - which
                            // is most of a vacuum plume - radiated essentially nothing no matter how hot it was.
                            //
                            // Now the radiance a sample adds is j(T) * exhaust mass * ds, which is the radiance of
                            // an optically thin emitter, and the optical depth only attenuates what is behind it.
                            // `display` is computed above, after the afterburn term, so all three uses agree.

                            // The plume's outer boundary. A wide feather, not a step: the emission of a real plume
                            // falls off over the whole outer third of its visible radius, which is what gives the
                            // edge its glow. The eddy offset moves that boundary in and out, so the silhouette
                            // changes; the feather is what keeps it from reading as a cut-out.
                            //
                            // The visible radius also pinches as the flame dissolves. The outer gas is the first to
                            // fall below the display gate, so what survives at the end is a thin core; without the
                            // pinch the fade dims a constant-width tube and the tip still reads as a cap.
                            float pinch = mix(1.0, 0.30, smoothstep(0.40, 0.95, along));
                            float fadeStart = (0.58 + PlumeEdgeNibble(eddy, along)) * pinch;
                            float fadeEnd = min(fadeStart + (0.40 * pinch), 1.02);
                            float core = 1.0 - smoothstep(fadeStart, fadeEnd, lateralFraction);

                            // A faint envelope around the core. The outer mixing layer never goes fully dark, it just
                            // stops being flame: what is left is a cool, translucent haze that carries the lane
                            // structure, and that haze is what gives a real tail its wisps instead of a clean cone.
                            // It rides the same eddies, so it moves with the gas and breaks up the silhouette.
                            float halo = (1.0 - smoothstep(0.55, 1.02, lateralFraction)) * (0.55 + (0.90 * eddy.w));
                            float radialFade = core + (0.16 * halo * (1.0 - core));
                            float taperAndTexture = taper * brightness * jet * survive * radialFade;
                            float densityContrast = clamp(1.0 + tear, 0.30, 1.70);

                            // Absorption: soot and water vapour, per unit exhaust mass, gated on the display
                            // temperature so cold gas does not dim the flame behind it.
                            float sigma = field.x * pp.thermal.w * PlumeFlameGate(display) * densityContrast;

                            vec3 radiance = PlumeRadiance(display)
                                + PlumeBands(display, exhaustFraction, along, densityGate, ambientPressure);

                            // The crossings are collected separately: they are applied after the hue-preserving knee,
                            // where a brightness step still survives (the core is already on the flat shoulder of the
                            // curve, so adding radiance here would only deepen the clip). The density gate makes a
                            // crossing light up only where the solved gas is actually compressed, so the chain is not
                            // four identical beads.
                            float shockNode = PlumeShockNode(along, lateralFraction)
                                * smoothstep(0.12, 0.40, densityGate);
                            float opticalMass = field.x * stepSize * taperAndTexture * densityContrast;
                            shockMass += shockNode * opticalMass;
                            flameMass += opticalMass;

                            emission += radiance * opticalMass * transmittance;
                            transmittance *= exp(-sigma * stepSize);
                        }
                    }
                }
            }

            // --- Wall jet ------------------------------------------------------------------------------------
            // A separate, short integral: the sheet is a few centimetres thick, so sampling it with the plume's
            // quadrature would alias it into stripes. Clip the ray to a slab around the surface instead.
            if (pp.terrainParams.z > 0.001 && pp.terrainParams.x > 0.0)
            {
                float ground = pp.terrainParams.w;
                float slab = exitRadius * 1.5;
                float tA = (-1.0e9);
                float tB = (1.0e9);

                if (abs(direction.y) > 1.0e-5)
                {
                    float t0 = ((ground - slab) - origin.y) / direction.y;
                    float t1 = ((ground + slab) - origin.y) / direction.y;
                    tA = min(t0, t1);
                    tB = max(t0, t1);
                }
                else if (abs(origin.y - ground) > slab)
                {
                    tA = 1.0;
                    tB = 0.0;
                }

                tA = max(tA, 0.0);
                tB = min(tB, sceneDistance + soft);

                if (tB > tA)
                {
                    const int Steps = 16;
                    float span = tB - tA;
                    float stepLength = span / float(Steps);

                    for (int i = 0; i < Steps; i++)
                    {
                        vec3 position = origin + (direction * (tA + (stepLength * (float(i) + 0.5))));
                        float temperature;
                        float density = PlumeWallJetDensity(position, temperature);
                        if (density > 0.0005)
                        {
                            // Same emission/absorption split as the free jet: the sheet radiates per unit mass,
                            // so a thin film still contributes instead of being weighted by its own opacity.
                            float contribution = density * stepLength
                                * exp(-density * PlumeAbsorption * 0.35 * stepLength);
                            emission += PlumeRadiance(temperature) * contribution;
                        }
                    }
                }
            }

            // The per-engine gains are folded into one number on the CPU (emission gain times the engine's mass
            // flow), so nothing here needs to scale the radiance again.
            emission *= pp.colorParams.w * (0.35 + (0.65 * pp.thermal.z));

            // Keep a gradient inside the hottest core instead of clipping everything to flat white. The knee has to
            // be soft enough that the tone mapper sees the difference between the shock-heated core and the mixing
            // sheath: at 0.18 the ratio between them collapsed to about 2:1 and the flame read as one flat blob.
            emission = min(emission, 800.0);
            emission = emission / (1.0 + (emission * 0.05));
            emission = PlumeHuePreserving(emission);

            // Shock crossings: the gas at the intersection of the oblique shocks is the hottest and densest on the
            // axis, and it is the only place in the plume where that is true. The accent is applied after the
            // plume's own highlight curve so it is not swallowed by it, and it is brightness plus a little
            // desaturation (a hotter soot particle radiates whiter), never a hue rotation of the surrounding gas.
            float shock = clamp((shockMass / max(flameMass, 1.0e-6)) * 3.0, 0.0, 1.0);
            if (shock > 0.0)
            {
                emission *= 1.0 + (0.8 * shock);
                float white = max(max(emission.r, emission.g), emission.b);
                emission = mix(emission, vec3(white), 0.35 * shock);
            }

            // The boil runs after the hue-preserving knee, so its amplitude is not compressed by the plume's own
            // highlight curve. It is one scalar on the whole vector, which is exactly "only the depth changes".
            // Gating on the emitted luminance keeps the modulation inside the flame: the empty quad, the sky and
            // the ground behind it have no radiance and therefore never fizz. The second component of the Boil
            // pair is where it is allowed to act - the boundary and the tail - so the barrel near the nozzle and
            // the hot core stay steady, which is what a real plume does.
            float boilWeight = smoothstep(0.0005, 0.01, dot(emission, vec3(0.2126, 0.7152, 0.0722)));
            if (boilWeight > 0.0)
            {
                vec2 boil = PlumeBoil(origin, direction, gl_FragCoord.xy, PlumeEngineSeed());
                emission *= 1.0 + (boil.x * __FLICKER_DEPTH__ * boilWeight * boil.y);
            }

            outColor = vec4(emission, 0.0);
        }
        """;

    /// <summary>Plume glow: the field integrated along the view ray, drawn additively.</summary>
    public static string PlumeGlowFragment(bool multisampledDepth)
    {
        var head = PlumeGlowFragmentHead.Replace(
            "#version 450",
            multisampledDepth
                ? "#version 450\n#define MSAA_DEPTH 1"
                : "#version 450\n#define MSAA_DEPTH 0"
        );

        if (multisampledDepth)
            head = head.Replace("uniform sampler2D sceneDepth;", "uniform sampler2DMS sceneDepth;");

        var source = string.Join(
            Environment.NewLine + Environment.NewLine,
            head,
            FrameBlock,
            PlumePushBlock,
            PlumeSpectrumGlsl,
            PlumeVolumeGlsl,
            PlumeEddyGlsl,
            PlumeSeedGlsl,
            PlumeBoilGlsl,
            PlumeWallJetGlsl,
            PlumeSharedGlsl,
            PlumeQuadratureGlsl,
            PlumeGlowFragmentBody
        );

        return ReplaceMachDiskConstants(source)
            .Replace("__FLICKER_DEPTH__", GlslFloat(RocketPlume.FlickerDepth))
            .Replace("__FLICKER_SCROLL__", GlslFloat(RocketPlume.FlickerScrollRate))
            .Replace("__FLICKER_STEP__", GlslFloat(RocketPlume.FlickerStepRate))
            .Replace("__FLICKER_COHERENT__", GlslFloat(RocketPlume.FlickerCoherentWeight))
            .Replace("__EDDY_SCROLL__", GlslFloat(RocketPlume.EddyScrollRate))
            .Replace("__EDDY_DISPLACEMENT__", GlslFloat(RocketPlume.EddyDisplacement))
            .Replace("__EDDY_CONTRAST__", GlslFloat(RocketPlume.EddyContrast))
            .Replace("__EDGE_NIBBLE__", GlslFloat(RocketPlume.EdgeNibble));
    }

    /// <summary>
    ///     The shock-crossing calibration lives in <see cref="RocketPlume" /> so the smoke test can assert the
    ///     propellant ordering and the downstream decay; the shader reads the same numbers as literals.
    /// </summary>
    private static string ReplaceMachDiskConstants(string source)
    {
        return source
            .Replace("__MACH_SOOT_LOW__", GlslFloat(RocketPlume.MachDiskSootLow))
            .Replace("__MACH_SOOT_HIGH__", GlslFloat(RocketPlume.MachDiskSootHigh))
            .Replace("__MACH_CONTRAST_CLEAN__", GlslFloat(RocketPlume.MachDiskContrastClean))
            .Replace("__MACH_CONTRAST_SOOT__", GlslFloat(RocketPlume.MachDiskContrastSoot))
            .Replace("__MACH_CELL_DECAY__", GlslFloat(RocketPlume.MachDiskCellDecay));
    }

    /// <summary>
    ///     Substitutes the authored flicker and eddy constants into the GLSL. They live in <see cref="RocketPlume" />
    ///     so a headless check can bound the depth, the rates and the amplitudes; the shader reads the same numbers
    ///     as literals.
    /// </summary>
    private static string GlslFloat(float value) => value.ToString("0.0###", CultureInfo.InvariantCulture);

    private const string PlumeDistortionFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorldPosition;

        layout(set = 0, binding = 8) uniform sampler2D sceneColor;
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        layout(set = 0, binding = 15) uniform sampler2D plumeSpectrum;
        layout(location = 0) out vec4 outColor;
        """;

    private const string PlumeDistortionFragmentBody = """
        float PlumeHash(vec2 p)
        {
            return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453123);
        }

        void main()
        {
            vec3 origin = frame.cameraPosition.xyz;
            vec3 direction = normalize(vWorldPosition - origin);
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);

            float jetLength = max(pp.apexLength.w, 0.05);
            float radiusBound = max(max(pp.stateParams.w, pp.axisExitRadius.w), pp.fieldDomain.x) + 0.02;

            float enter;
            float leave;
            if (!PlumeRayCylinder(origin, direction, apex, axis, jetLength, radiusBound, enter, leave))
                discard;

            float sceneDistance = PlumeSceneDistance(gl_FragCoord.xy);
            leave = min(leave, sceneDistance + max(pp.stateParams.z, 0.02));
            if (leave <= enter)
                discard;

            // Optical depth of the jet along this ray: the thicker the gas, the stronger the shimmer. Only the
            // shock-heated core counts. Gating on the mixing-layer temperature instead (650 K, the threshold the
            // glow pass uses to decide what is flame at all) put a translucent sheet over the whole mixing region,
            // and the frame read as fog rather than heat haze.
            const int HazeSteps = 32;
            float span = leave - enter;
            float stepLength = span / float(HazeSteps);
            float opticalDepth = 0.0;
            for (int i = 0; i < HazeSteps; i++)
            {
                vec3 position = origin + (direction * (enter + (stepLength * (float(i) + 0.5))));
                vec4 field = PlumeFieldAt(position);
                opticalDepth += field.x * PlumeFlameGate(field.y) * stepLength;
            }

            if (opticalDepth <= 0.02)
                discard;

            vec2 resolution = PlumeResolution();
            vec2 screenUv = gl_FragCoord.xy / resolution;
            float time = pp.stateParams.x;

            // The shimmer has to churn at the speed the gas moves, not drift: a heat haze over a 3 km/s jet reforms
            // on the scale of a frame, so the hash is advanced quickly in both screen directions.
            float noiseA = PlumeHash((screenUv * 9.0) + vec2(time * 5.0, 0.0)) - 0.5;
            float noiseB = PlumeHash((screenUv * 9.0) + vec2(31.0, time * 6.5)) - 0.5;

            vec2 offset = vec2(noiseA, noiseB) * opticalDepth * pp.stateParams.y * 0.004;
            offset = clamp(offset, vec2(-0.008), vec2(0.008));
            vec3 behind = textureLod(sceneColor, clamp(screenUv + offset, vec2(0.001), vec2(0.999)), 0.0).rgb;

            float alpha = 1.0 - exp(-opticalDepth * 0.8);
            outColor = vec4(behind, clamp(alpha, 0.0, 0.30));
        }
        """;

    /// <summary>Plume heat haze: volumetric shimmer of the resolved scene, drawn with the transparent layer.</summary>
    public static string PlumeDistortionFragment(bool multisampledDepth)
    {
        var head = PlumeDistortionFragmentHead.Replace(
            "#version 450",
            multisampledDepth
                ? "#version 450\n#define MSAA_DEPTH 1"
                : "#version 450\n#define MSAA_DEPTH 0"
        );

        if (multisampledDepth)
            head = head.Replace("uniform sampler2D sceneDepth;", "uniform sampler2DMS sceneDepth;");

        return ReplaceMachDiskConstants(
            string.Join(
                Environment.NewLine + Environment.NewLine,
                head,
                FrameBlock,
                PlumePushBlock,
                PlumeSpectrumGlsl,
                PlumeVolumeGlsl,
                PlumeSharedGlsl,
                PlumeQuadratureGlsl,
                PlumeDistortionFragmentBody
            )
        );
    }
}
