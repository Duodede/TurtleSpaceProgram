using System;

namespace ProjectTurtle.Render;

/// <summary>
///     Rocket plume shader sources: the camera-facing volume integration, its heat-haze sibling and the shared field
///     sampling.
///     <para>
///         Two field sources live here behind one push block. With <c>SOLVED_FIELD</c> the volume comes from the
///         runtime solver (see <see cref="ShaderSources.PlumeSim" />): a single three dimensional texture in the
///         jet's own box, sampled trilinearly, with the exhaust mass fraction deciding what glows. Without it the
///         volume is the baked axisymmetric field blended between two ambient-pressure slices, which is kept as the
///         A/B baseline and as the fallback when the solver is switched off.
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
            vec4 fieldDomain;       // baked: layer index, blend, rows per layer, layer count
                                    // solved: half width, axial clustering, lateral clustering, exit density
            vec4 fieldWindow;       // baked: length/radius of layer A, length/radius of layer B
                                    // solved: axial cells, march radius, warm-up progress, spare
            vec4 colorParams;       // rgb = band emission colour, w = emission gain
            vec4 thermal;           // x = exit temperature, y = chamber temperature, z = throttle, w = radiant scale
            vec4 stateParams;       // x = time, y = distortion, z = soft distance, w = march radius
            vec4 terrainParams;     // x = impact distance, y = wall jet radius, z = wall jet strength, w = ground height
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
    ///     Baked axisymmetric field: one texel lookup in two adjacent ambient-pressure layers. Only compiled into
    ///     the fallback variant.
    /// </summary>
    private const string PlumeFieldGlsl = """
        // The layers are stacked vertically in one 2D texture. Clamping the row inside the band matters: without
        // it, bilinear filtering pulls texels from the neighbouring layer and the plume shimmers at every cut.
        vec4 PlumeFieldTexel(float layer, vec2 uv)
        {
            float totalRows = float(textureSize(plumeField, 0).y);
            float rows = max(pp.fieldDomain.z, 1.0);
            float row = clamp(uv.y * rows, 0.5, rows - 0.5);
            return texture(plumeField, vec2(uv.x, ((layer * rows) + row) / totalRows));
        }

        // The sampled window ends somewhere, and a hard cut there is a hard line across the plume. Fade the
        // contribution out over the last fourteen percent instead; only the density is faded, because scaling the
        // temperature would fake a cooling that is not in the field.
        float PlumeWindowFade(vec2 uv)
        {
            return (1.0 - smoothstep(0.86, 1.0, uv.x)) * (1.0 - smoothstep(0.86, 1.0, uv.y));
        }

        // Returns (density ratio, temperature kelvin, mach, unused) at a render-space point, or zero outside the
        // sampled window.
        vec4 PlumeFieldAt(vec3 position)
        {
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            vec3 relative = position - apex;
            float x = dot(relative, axis);
            if (x < 0.0)
                return vec4(0.0);

            float r = length(relative - (axis * x));

            // Each baked layer carries its own sampling window (a sea-level plume spans metres, a vacuum plume a
            // hundred), so the point is normalised per layer before the two values are blended. Sharing a single
            // normalisation stretched one layer into the other's window and tore the plume where they disagreed.
            float layerA = pp.fieldDomain.x;
            float layerB = min(layerA + 1.0, pp.fieldDomain.w - 1.0);

            vec4 a = vec4(0.0);
            if (x <= pp.fieldWindow.x && r <= pp.fieldWindow.y)
            {
                vec2 uv = vec2(x / max(pp.fieldWindow.x, 1.0e-4), r / max(pp.fieldWindow.y, 1.0e-4));
                a = PlumeFieldTexel(layerA, uv);
                a.x *= PlumeWindowFade(uv);
            }

            vec4 b = vec4(0.0);
            if (x <= pp.fieldWindow.z && r <= pp.fieldWindow.w)
            {
                vec2 uv = vec2(x / max(pp.fieldWindow.z, 1.0e-4), r / max(pp.fieldWindow.w, 1.0e-4));
                b = PlumeFieldTexel(layerB, uv);
                b.x *= PlumeWindowFade(uv);
            }

            return mix(a, b, pp.fieldDomain.y);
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
        vec3 PlumeVolumeCoord(vec3 position, out bool inside)
        {
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            float length = max(pp.apexLength.w, 1.0e-3);
            float halfWidth = max(pp.fieldDomain.x, 1.0e-3);

            vec3 relative = position - apex;
            float along = dot(relative, axis);
            vec3 lateral = relative - (axis * along);

            vec3 tangent = normalize(cross(axis, abs(axis.y) > 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)));
            vec3 binormal = cross(axis, tangent);
            float u = dot(lateral, tangent) / halfWidth;
            float v = dot(lateral, binormal) / halfWidth;
            float s = along / length;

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
            vec3 coord = PlumeVolumeCoord(position, inside);
            if (!inside)
                return vec4(0.0);

            // The solver is a relaxation, not a guarantee: a cell that has not settled yet must not be allowed to
            // poison the integral with an infinity or a NaN (the reservoir state is 1.0 bar / 1.4 kg, so anything
            // beyond a few thousand kelvin is an artefact).
            vec4 texel = texture(plumeVolume, coord);
            if (!(texel.r >= 0.0))
                return vec4(0.0);

            return vec4(
                min(texel.r, 64.0),
                clamp(texel.g, 0.0, 3200.0),
                clamp(texel.b, 0.0, 32.0),
                clamp(texel.a, 0.0, 512.0)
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

    /// <summary>Turbulence: a tileable noise texture sampled in cylindrical coordinates around the jet axis.</summary>
    private const string PlumeTurbulenceGlsl = """
        // How fast the visible gas streams, in plume-lengths per second.
        // The solver already knows the speed at every sample - it is in the field as a Mach number - so the structure
        // convects at a rate the flow sets, not at an authored constant. A kerosene plume really crosses its own
        // length in about a third of a millisecond, which at 60 Hz would decorrelate completely between frames (real
        // plume footage is a steady flame with a violent shimmer for exactly that reason), so the real rate is
        // compressed into something the eye can follow. What is preserved is the ratio: the supersonic core streams
        // several times faster than the subsonic sheath, which is what makes the near field read as a jet and the far
        // field as smoke.
        float PlumeConvectionRate(float mach)
        {
            return 1.0 + (1.6 * clamp(mach, 0.0, 6.0));
        }

        // Two octaves from one tileable texture, scrolled along the axis. The azimuth is mirrored before lookup so
        // the atan seam does not show up as a crease down one side of the plume. The radial coordinate is divided by
        // the *local* envelope radius, not by the widest point of the box: a vacuum plume is several times wider at
        // its tail than at its lip, and one radial scale for the whole jet either smears the near field or
        // over-resolves the far field. The axial coordinate gains one feature per length/diameter, so a long, thin
        // plume does not collapse into a handful of smooth streaks.
        float PlumeTurbulence(vec3 position, float along, float mach)
        {
            vec3 apex = pp.apexLength.xyz;
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            vec3 relative = position - apex;

            vec3 tangent = normalize(cross(axis, abs(axis.y) > 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)));
            vec3 binormal = cross(axis, tangent);

            float angle = atan(dot(relative, binormal), dot(relative, tangent)) * 0.15915494309 + 0.5;
            float mirror = 1.0 - abs((2.0 * angle) - 1.0);
            float scroll = pp.stateParams.x * PlumeConvectionRate(mach);
            float alongAxis = dot(relative, axis);
            float radius = length(relative - (axis * alongAxis));
            float localRadius = mix(
                max(pp.axisExitRadius.w, 0.01),
                max(pp.stateParams.w, 0.01),
                pow(clamp(along, 0.0, 1.0), 0.6)
            );
            float radial = radius / max(localRadius, 1.0e-3);
            float axialFeatures = clamp(pp.apexLength.w / (18.0 * max(pp.axisExitRadius.w, 0.01)), 1.0, 3.5);

            // The coarse octave scrolls with the flow and the fine one a little faster, which is what a shear layer
            // looks like: the small eddies are carried and strained by the large ones.
            float coarse = texture(plumeNoise, vec2(mirror * 2.0, (along * 2.4 * axialFeatures) - scroll)).r;
            float fine = texture(plumeNoise, vec2((mirror * 3.0) + 0.31, (along * 5.1 * axialFeatures) - (scroll * 1.4))).g;

            // A third projection that runs along the radius and counter-scrolls. One 2D tile looked like a surface
            // of revolution because the pattern only ever varied with the azimuth; multiplying by this gives the
            // product the look of a volume - the same trick the first implementation used, without a 3D texture.
            float volumetric = texture(plumeNoise, vec2((radial * 2.2) + (along * 0.9), (along * 1.6) + (scroll * 0.7))).b;

            // The product of three lookups is not centred on 0.5 any more: multiplying by the volumetric term drags
            // the mean down to about a third, and a burn threshold of 0.7 then deletes the whole tail instead of
            // tearing it. Renormalise to [0, 1] so the threshold means the same thing at every scale.
            return clamp((mix(coarse, fine, 0.45) * (0.30 + (0.70 * volumetric)) - 0.12) / 0.55, 0.0, 1.0);
        }
        """;

    /// <summary>
    ///     Visible flow: the time-varying motion the steady solve cannot carry. The solver converges to the mean
    ///     jet, and a mean jet is a still photograph; a real flame is never still. These functions displace the
    ///     field lookup (never the camera ray) and breathe the burn threshold, so the silhouette itself moves.
    /// </summary>
    private const string PlumeMotionGlsl = """
        // Per-engine phase. The bench engines differ only by position, so hashing the exit plane gives each flame
        // its own turbulence instead of four copies pulsing in lockstep.
        float PlumeEngineSeed()
        {
            return fract(sin(dot(pp.apexLength.xyz, vec3(12.9898, 78.233, 37.719))) * 43758.5453);
        }

        float PlumeOsc(float frequency, float phase)
        {
            return sin((pp.stateParams.x * 6.28318530718 * frequency) + phase);
        }

        // Displacement applied to the field lookup. It is zero at the exit plane and grows downstream, so the
        // nozzle stays bolted to the engine while the gas meanders: the solver resolves the mean field, but not the
        // large eddies that make a real flame wander. The amplitudes are a fraction of the exit radius - enough to
        // move the outline, not enough to detach the flame from its own box.
        vec3 PlumeMeander(vec3 position, float along, float seed)
        {
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            vec3 tangent = normalize(cross(axis, abs(axis.y) > 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)));
            vec3 binormal = cross(axis, tangent);

            float grow = smoothstep(0.04, 1.0, along);
            float radius = max(pp.axisExitRadius.w, 0.01);

            // Two separated bands: a 2-4 Hz sway of the whole envelope and a 10-17 Hz ripple of the shear layer.
            // They are not harmonics of each other, so the pattern does not repeat on a short cycle.
            float slowA = PlumeOsc(2.3, seed * 6.28318530718) * (0.6 + (0.4 * along));
            float slowB = PlumeOsc(3.7, (seed * 4.1) + (along * 2.0));
            float fastA = PlumeOsc(11.0, (seed * 9.2) + (along * 7.0));
            float fastB = PlumeOsc(17.0, (seed * 13.7) - (along * 5.0));

            // The azimuthal phase moves opposite sides out of phase, which is what keeps the motion from reading as
            // the whole volume being translated sideways.
            float angle = atan(
                dot(position - pp.apexLength.xyz, binormal),
                dot(position - pp.apexLength.xyz, tangent)
            );
            float twist = PlumeOsc(1.6, (seed * 3.0) + angle);

            float lateral = ((0.70 * slowA) + (0.30 * slowB) + (0.16 * fastA) + (0.08 * fastB)) * radius * grow;
            float swirl = ((0.14 * twist) + (0.05 * fastA)) * radius * grow;
            float axial = (0.22 * PlumeOsc(8.5, (seed * 7.3) + (along * 4.0))) * radius * grow;

            return (tangent * (lateral + (0.35 * swirl)))
                + (binormal * ((0.35 * lateral) - swirl))
                + (axis * axial);
        }

        // 0..1 breathing for the burn threshold: the visible end advances and retreats instead of sitting on one
        // fixed contour. `along` shifts the phase so the motion travels down the tail rather than pulsing as a block.
        float PlumeBreathing(float seed, float along)
        {
            return 0.5 + (0.5 * (
                (0.7 * PlumeOsc(1.7, seed * 2.1)) + (0.3 * PlumeOsc(4.3, (seed * 5.3) + (along * 3.0)))
            ));
        }

        // Domain warp. The solve converges to the mean jet, and a mean shear layer is a smooth surface; a real
        // one is a chain of eddies that folds the boundary in and out. Displacing the lookup radially by a
        // noise-driven offset (never the ray) turns the smooth cone into filaments. The amplitude rides the
        // local envelope radius, so the folds keep their proportion on a 30 m vacuum plume instead of vanishing.
        vec3 PlumeTurbulentWarp(vec3 position, float along, float seed)
        {
            vec3 axis = normalize(pp.axisExitRadius.xyz);
            vec3 tangent = normalize(cross(axis, abs(axis.y) > 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)));
            vec3 binormal = cross(axis, tangent);

            vec3 relative = position - pp.apexLength.xyz;
            vec3 lateral = relative - (axis * dot(relative, axis));
            float radius = length(lateral);
            if (radius < 1.0e-4)
                return vec3(0.0);

            float angle = atan(dot(lateral, binormal), dot(lateral, tangent)) * 0.15915494309 + 0.5;
            float mirror = 1.0 - abs((2.0 * angle) - 1.0);
            float scroll = pp.stateParams.x * 0.55;
            float localRadius = mix(
                max(pp.axisExitRadius.w, 0.01),
                max(pp.stateParams.w, 0.01),
                pow(clamp(along, 0.0, 1.0), 0.6)
            );
            float grow = smoothstep(0.02, 0.30, along);

            // Two octaves, read at different scroll rates: the coarse one folds the whole sheath, the fine one
            // roughens the lip of each fold.
            float coarse = texture(plumeNoise, vec2((mirror * 2.0) + 0.13, (along * 3.1) - scroll)).r;
            float fine = texture(plumeNoise, vec2((mirror * 3.4) + 0.57, (along * 6.3) - (scroll * 1.3))).g;
            float offset = (((coarse - 0.5) * 0.90) + ((fine - 0.5) * 0.35)) * localRadius * 0.55 * grow;

            return (lateral / radius) * offset;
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
        // the real surface and left a hard edge. The minimum is the nearest surface, which is what clipping wants.
        float PlumeSceneDistance(vec2 fragmentCoord)
        {
            vec2 resolution = PlumeResolution();
            ivec2 pixel = clamp(ivec2(fragmentCoord), ivec2(0), ivec2(resolution) - ivec2(1));

        #if MSAA_DEPTH
            float rawDepth = 1.0;
            for (int i = 0; i < 4; i++)
                rawDepth = min(rawDepth, texelFetch(sceneDepth, pixel, i).r);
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

        // 1 for the baked field (its density channel is jet-only by construction), the exhaust gate for the solved
        // one, where it is the only thing that keeps the far field from glowing.
        float PlumeJetGate(vec4 field)
        {
        #if SOLVED_FIELD
            return smoothstep(0.02, 0.12, PlumeExhaustFraction(field));
        #else
            return 1.0;
        #endif
        }

        // Exhaust density relative to the nozzle exit: 1 inside the core, small in gas that has expanded away.
        // The solved path carries the exit density in fieldDomain.w; the baked field is axisymmetric and does not
        // need the gate (its density channel is already jet-only).
        float PlumeDensityGate(vec4 field)
        {
        #if SOLVED_FIELD
            return field.x / max(pp.fieldDomain.w, 1.0e-9);
        #else
            return 1.0;
        #endif
        }

        // Ambient pressure, pascals, recovered from the solved field's geometry. fieldWindow.w carries
        // 1 / rho_ambient (BuildSolvedConstants), so no extra push slot is needed; the reservoir is air at 250 K,
        // which is what the solver uses. The baked path has no such channel and no afterburning term.
        float PlumeAmbientPressure()
        {
        #if SOLVED_FIELD
            float ambientDensity = 1.0 / max(pp.fieldWindow.w, 1.0e-12);
            return ambientDensity * 287.05 * 250.0;
        #else
            return 0.0;
        #endif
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
        layout(set = 0, binding = 15) uniform sampler2D plumeField;
        layout(set = 0, binding = 16) uniform sampler2D plumeSpectrum;
        layout(set = 0, binding = 17) uniform sampler2D plumeNoise;
        layout(location = 0) out vec4 outColor;
        """;

    /// <summary>Emission/absorption integral along the view ray, shared by both field sources.</summary>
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

            // --- Free jet ------------------------------------------------------------------------------------
            // Clip the ray to the volume the gas occupies. Using a generous bound here instead is a trap: it spreads
            // the samples over metres of empty space and the flame aliases into bands.
        #if SOLVED_FIELD
            // The box is deliberately wider than the visible plume (a vacuum jet balloons, then mixes out), so the
            // clip radius is the *emissive* envelope handed over from the CPU, not the box: marching 96 samples
            // across the box spends most of them on gas that is not part of the jet.
            float radiusBound = max(pp.stateParams.w, exitRadius) + 0.02;
        #else
            float radiusBound = max(pp.stateParams.w, exitRadius) + 0.02;
        #endif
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
        #if SOLVED_FIELD
                        float along = clamp(dot(position - apex, axis) / max(jetLength, 1.0e-4), 0.0, 1.0);
        #else
                        float along = clamp(
                            dot(position - apex, axis) / max(max(pp.fieldWindow.x, pp.fieldWindow.z), 1.0e-4),
                            0.0,
                            1.0
                        );
        #endif

                        // Unresolved eddies: the lookup is displaced, never the ray, so the nozzle stays fixed while
                        // the visible gas meanders. Two displacements with different jobs: the meander moves the
                        // whole envelope, the turbulent warp folds the shear layer into filaments.
                        float seed = PlumeEngineSeed();
                        vec3 samplePosition = position
                            + PlumeMeander(position, along, seed)
                            + PlumeTurbulentWarp(position, along, seed);
                        vec4 field = PlumeFieldAt(samplePosition);
        #if SOLVED_FIELD
                        float exhaustFraction = PlumeExhaustFraction(field);
        #else
                        float exhaustFraction = 0.0;
        #endif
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
                            // Only the very end is tapered, and only as a guard against the box boundary. The visible
                            // end is decided per sample below: a plume does start abruptly at the exit plane, and it
                            // ends wherever mixing puts the flame out, which is not a plane at all.
                            float taper = 1.0 - smoothstep(0.96, 1.0, along);

                            // Local extinction. The threshold rises along the plume, so the tail breaks into tongues
                            // that no longer agree from one ray to the next: this is what replaces the old uniform
                            // fade, which ended every plume on a straight line across its own axis.
                            float develop = smoothstep(0.08, 0.40, along);
                            float burn = 1.0;
                            float texture = 1.0;
                            if (develop > 0.0)
                            {
                                float noise = PlumeTurbulence(samplePosition, along, field.z);

                                // The threshold ramp has to reach further and start earlier than it did: the
                                // low-pressure plumes are long, thin and evenly lit, so a gate that only bites in the
                                // last few percent - or that is faded out by the "interior" weight - leaves their tail
                                // as smooth as the old global taper. M4 measured 0 turns on all three of them.
                                float threshold = mix(0.05, 0.72, smoothstep(0.25, 1.00, along));

                                // Breathing: the terminal contour advances and retreats as the flame sheds. Without
                                // this the gate is a fixed surface and even an animated noise field leaves the
                                // silhouette pinned in place.
                                threshold += 0.06 * (PlumeBreathing(seed, along) - 0.5);
                                float flame = smoothstep(threshold, min(threshold + 0.28, 1.0), noise);

                                // Brightness still rides the same noise, but only *inside* what survives the burn
                                // gate: the gate decides where there is flame, the modulation decides how bright.
                                // The range now reaches well below one: the old 0.60 floor meant the noise could
                                // dim the flame but never open a hole in it, and a volume with no holes integrates
                                // into the smooth cone the M4 metric kept reporting.
                                float interior = smoothstep(1000.0, 1800.0, display);
                                float gateWeight = develop * max(interior, 0.60);
                                burn = mix(1.0, flame, gateWeight);
                                texture = mix(1.0, 0.38 + (1.30 * noise), gateWeight);
                            }

                            // Emission and absorption are separate quantities, and conflating them was the single
                            // reason an under-expanded plume looked transparent: emission was weighted by
                            // (1 - exp(-sigma ds)), i.e. by its own opacity, so any optically thin sample - which
                            // is most of a vacuum plume - radiated essentially nothing no matter how hot it was.
                            //
                            // Now the radiance a sample adds is j(T) * exhaust mass * ds, which is the radiance of
                            // an optically thin emitter, and the optical depth only attenuates what is behind it.
                            // `display` is computed above, after the afterburn term, so all three uses agree.

                            // Lateral guard. The ray is clipped to a cylinder, so a plume that reaches the wall is
                            // cut by a straight line - which is exactly what the 1 kPa case showed: a wedge with a
                            // ruled top edge. Fading against the *local* envelope (the cone from the lip to the
                            // widest point) instead of the global radius turns that cut into the plume's own
                            // spreading boundary; the last 28% is the part no flow puts gas in anyway.
                            vec3 lateral = (position - apex) - (axis * dot(position - apex, axis));
                            float localRadius = mix(
                                exitRadius,
                                max(pp.stateParams.w, exitRadius),
                                pow(clamp(along, 0.0, 1.0), 0.6)
                            );
                            float radialFade = 1.0 - smoothstep(
                                0.72,
                                1.0,
                                length(lateral) / max(localRadius, 1.0e-3)
                            );
                            float taperAndTexture = taper * texture * jet * burn * radialFade;

                            // Absorption: soot and water vapour, per unit exhaust mass, gated on the display
                            // temperature so cold gas does not dim the flame behind it.
                            float sigma = field.x * pp.thermal.w * PlumeFlameGate(display);

                            vec3 radiance = PlumeRadiance(display)
                                + PlumeBands(display, exhaustFraction, along, densityGate, ambientPressure);
                            emission += radiance * (field.x * stepSize) * taperAndTexture * transmittance;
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
                            emission += PlumeRadiance(temperature) * density * stepLength
                                * exp(-density * PlumeAbsorption * 0.35 * stepLength);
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

            outColor = vec4(emission, 0.0);
        }
        """;

    /// <summary>Plume glow: the field integrated along the view ray, drawn additively.</summary>
    public static string PlumeGlowFragment(bool multisampledDepth, bool solvedField)
    {
        var head = PlumeGlowFragmentHead.Replace(
            "#version 450",
            multisampledDepth
                ? "#version 450\n#define MSAA_DEPTH 1"
                : "#version 450\n#define MSAA_DEPTH 0"
        );

        head = head.Replace("#version 450", "#version 450\n" + (solvedField ? "#define SOLVED_FIELD 1" : "#define SOLVED_FIELD 0"));

        if (multisampledDepth)
            head = head.Replace("uniform sampler2D sceneDepth;", "uniform sampler2DMS sceneDepth;");

        return string.Join(
            Environment.NewLine + Environment.NewLine,
            head,
            FrameBlock,
            PlumePushBlock,
            PlumeSpectrumGlsl,
            solvedField ? PlumeVolumeGlsl : PlumeFieldGlsl,
            PlumeTurbulenceGlsl,
            PlumeMotionGlsl,
            PlumeWallJetGlsl,
            PlumeSharedGlsl,
            PlumeQuadratureGlsl,
            PlumeGlowFragmentBody
        );
    }

    private const string PlumeDistortionFragmentHead = """
        #version 450

        layout(location = 0) in vec3 vWorldPosition;

        layout(set = 0, binding = 8) uniform sampler2D sceneColor;
        layout(set = 0, binding = 10) uniform sampler2D sceneDepth;
        layout(set = 0, binding = 15) uniform sampler2D plumeField;
        layout(set = 0, binding = 16) uniform sampler2D plumeSpectrum;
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
        #if SOLVED_FIELD
            float radiusBound = max(max(pp.stateParams.w, pp.axisExitRadius.w), pp.fieldDomain.x) + 0.02;
        #else
            float radiusBound = max(pp.stateParams.w, pp.axisExitRadius.w) + 0.02;
        #endif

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
    public static string PlumeDistortionFragment(bool multisampledDepth, bool solvedField)
    {
        var head = PlumeDistortionFragmentHead.Replace(
            "#version 450",
            multisampledDepth
                ? "#version 450\n#define MSAA_DEPTH 1"
                : "#version 450\n#define MSAA_DEPTH 0"
        );

        head = head.Replace("#version 450", "#version 450\n" + (solvedField ? "#define SOLVED_FIELD 1" : "#define SOLVED_FIELD 0"));

        if (multisampledDepth)
            head = head.Replace("uniform sampler2D sceneDepth;", "uniform sampler2DMS sceneDepth;");

        return string.Join(
            Environment.NewLine + Environment.NewLine,
            head,
            FrameBlock,
            PlumePushBlock,
            PlumeSpectrumGlsl,
            solvedField ? PlumeVolumeGlsl : PlumeFieldGlsl,
            PlumeSharedGlsl,
            PlumeQuadratureGlsl,
            PlumeDistortionFragmentBody
        );
    }
}
