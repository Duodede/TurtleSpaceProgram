using System;

namespace ProjectTurtle.Render;

/// <summary>
///     Compute shaders for the runtime plume solver: a three dimensional compressible Euler solver living in the
///     jet's own box (lateral <c>x, y</c> about the axis, <c>z</c> along it with the exit plane at zero).
///     <para>
///         This is the route the reference implementation takes (a solved flow field rather than an authored
///         envelope): the shock cells, the barrel shock and the Mach disk are what the solve produces, not a curve
///         drawn on top of it. The scheme is a finite volume MUSCL reconstruction with van Leer limiting and an
///         HLLC Riemann solver whose wave speeds are the Einfeldt (Roe averaged) estimates; the grid is quadratically
///         clustered towards the exit plane and the axis so the near field is resolved without paying for the far
///         field.
///     </para>
///     <para>
///         The solver marches one global physical time step per dispatch. A supersonic exhaust crosses its own
///         plume in roughly a millisecond, so real time advancement is slow motion on screen, but it is still
///         time advancement: the jet streams, and the inlet perturbation below keeps the field from settling into a
///         fixed point. The sub-grid boil that sells the flame is added by the volume shader.
///     </para>
/// </summary>
internal static partial class ShaderSources
{
    /// <summary>Push block shared by the solver stages. Layout must match <c>PlumeSimConstants</c>.</summary>
    private const string PlumeSimPushBlock = """
        layout(push_constant) uniform SimPush
        {
            vec4 domain;    // x = axial extent (m), y = lateral half width (m), z = axial clustering, w = lateral clustering
            vec4 grid;      // x = nx, y = ny, z = nz, w = read base (floats)
            vec4 live;      // x = write base (floats), y = physical time step (s), z = physical steps, w = local CFL (0 = physical)
            vec4 inflow;    // x = density, y = axial velocity, z = pressure, w = temperature
            vec4 ambient;   // x = density, y = pressure, z = temperature, w = gamma
            vec4 geometry;  // x = nozzle exit radius, y = gas constant, z = density floor, w = lip expansion tangent
            vec4 limits;    // x = max static temperature, y = max pressure, z = min temperature, w = min pressure
            vec4 extra;     // remap only: previous domain (length, half width, axial cluster, lateral cluster)
        } sp;
        """;

    /// <summary>Grid mapping, primitive state, bounds and Riemann helpers shared by the solver stages.</summary>
    private const string PlumeSimCommonGlsl = """
        const int Channels = 6;       // rho, rho*u, rho*v, rho*w, E, rho*Y
        const int ChRho = 0;
        const int ChMomX = 1;
        const int ChMomY = 2;
        const int ChMomZ = 3;
        const int ChEnergy = 4;
        const int ChSpecies = 5;

        layout(std430, binding = 0) buffer SimState
        {
            float simCells[];
        };

        // Primitive variables: a = (rho, u, v, w), b = (p, Y).
        struct Prim
        {
            vec4 a;
            vec2 b;
        };

        struct Flux
        {
            float mass;
            vec3 mom;
            float energy;
            float species;
        };

        float SimGamma()
        {
            return sp.ambient.w;
        }

        float SimDensityFloor()
        {
            return max(sp.geometry.z, 1.0e-12);
        }

        // An adiabatic jet cannot be denser than its own stagnation value; a few exit densities either side of the
        // expansion covers every state the flow can legitimately reach, and it is what keeps a locally bad cell from
        // turning into a rocket motor that pushes the whole box.
        float SimDensityCeiling()
        {
            return max(sp.inflow.x * 12.0, SimDensityFloor() * 64.0);
        }

        // Highest speed the stagnation enthalpy allows: u_max = sqrt(2 cp T0).
        float SimSpeedCeiling()
        {
            float gamma = SimGamma();
            float stagnation = sp.limits.x;
            return sqrt(max(2.0 * (gamma / max(gamma - 1.0, 1.0e-3)) * max(sp.geometry.y, 1.0) * stagnation, 1.0));
        }

        // Quadratic clustering: eta in [0, 1] -> [0, 1], where `a` is the fraction of the spacing that survives at
        // the fine end. a = 1 is a uniform grid; a = 0.2 puts most cells near the exit plane / the axis.
        float SimStretch(float eta, float a)
        {
            return (a * eta) + ((1.0 - a) * eta * eta);
        }

        float SimStretchInverse(float s, float a)
        {
            float b = 1.0 - a;
            return (-a + sqrt(max((a * a) + (4.0 * b * s), 0.0))) / (2.0 * b);
        }

        float SimAxialCoord(int k)
        {
            return sp.domain.x * SimStretch((float(k) + 0.5) / sp.grid.z, sp.domain.z);
        }

        float SimAxialWidth(int k)
        {
            return sp.domain.x * abs(
                SimStretch(float(k + 1) / sp.grid.z, sp.domain.z) - SimStretch(float(k) / sp.grid.z, sp.domain.z)
            );
        }

        // The lateral mapping is symmetric: w in [-1, 1] -> [-1, 1] with the same clustering, so the axis stays
        // refined while the outer cells cover the ballooned far field.
        float SimLateralMap(float w)
        {
            float aw = abs(w);
            return sign(w) * ((sp.domain.w * aw) + ((1.0 - sp.domain.w) * aw * aw));
        }

        // Inverse of SimLateralMap: normalized radius -> w in [-1, 1]. The remap stage needs it to address the old
        // grid from a physical position; the display's PlumeUnstretch is the same quadratic, but the solver keeps its
        // own copy so the compute stages never depend on the display math.
        float SimLateralUnmap(float s, float a)
        {
            float b = 1.0 - a;
            float magnitude = abs(s);
            return sign(s)
                * ((-a + sqrt(max((a * a) + (4.0 * b * magnitude), 0.0))) / (2.0 * max(b, 1.0e-4)));
        }

        float SimLateralCoord(int k, float count)
        {
            float w = (((float(k) + 0.5) * 2.0) / count) - 1.0;
            return sp.domain.y * SimLateralMap(w);
        }

        float SimLateralWidth(int k, float count)
        {
            float w0 = ((float(k) * 2.0) / count) - 1.0;
            float w1 = ((float(k + 1) * 2.0) / count) - 1.0;
            return sp.domain.y * abs(SimLateralMap(w1) - SimLateralMap(w0));
        }

        int SimIndex(ivec3 cell, float sizeX, float sizeY)
        {
            return ((cell.z * int(sizeY)) + cell.y) * int(sizeX) + cell.x;
        }

        Prim SimAmbientPrim()
        {
            return Prim(vec4(sp.ambient.x, 0.0, 0.0, 0.0), vec2(sp.ambient.y, 0.0));
        }

        // A real engine's exit flow is never perfectly axial: combustion instability and gimbal wander leave a
        // transverse component. Feeding a small one at the inlet is what keeps the solve from settling into a fixed
        // point; without it a steady inflow converges to a still photograph and only the shading moves.
        //
        // The phase comes from the solver's own clock (`iterations * dt`, i.e. simulated seconds since the box was
        // seeded), not from the wall clock, so the field stays deterministic. 780 Hz is a plausible chamber mode;
        // because the solve advances in slow motion, it reads on screen as the few-hertz wander the eye expects.
        Prim SimInflowPrim(float lateralX, float lateralY)
        {
            float time = sp.live.z * sp.live.y;
            float phase = 6.28318530718 * 780.0 * time;
            float amplitude = 0.025 * sp.inflow.y;

            // Two incommensurate modes: a bulk gimbal tilt and a weak first azimuthal mode that seeds the shear
            // layer so the jet does not simply translate.
            float radius = max(sp.geometry.x, 1.0e-3);
            float tilt = sin(phase) + (0.35 * sin((phase * 2.3) + 1.1));
            float azimuth = 0.35 * sin((phase * 0.87) + (lateralX / radius * 2.0));
            float u = amplitude * (tilt + azimuth);
            float v = amplitude * 0.7 * cos((phase * 0.83) + (lateralY / radius * 1.5));
            return Prim(vec4(sp.inflow.x, u, v, sp.inflow.y), vec2(sp.inflow.z, 1.0));
        }

        Prim SimPrimFromConserved(float rho, vec3 mom, float energy, float rhoY)
        {
            float density = clamp(rho, SimDensityFloor(), SimDensityCeiling());
            vec3 velocity = mom / max(density, SimDensityFloor());
            float kinetic = 0.5 * density * dot(velocity, velocity);
            float pressure = clamp(
                (SimGamma() - 1.0) * (energy - kinetic),
                sp.limits.w,
                sp.limits.y
            );
            return Prim(vec4(density, velocity), vec2(pressure, clamp(rhoY / density, 0.0, 1.0)));
        }

        Prim SimReadCell(int index)
        {
            int base = int(sp.grid.w) + (index * Channels);
            return SimPrimFromConserved(
                simCells[base + ChRho],
                vec3(simCells[base + ChMomX], simCells[base + ChMomY], simCells[base + ChMomZ]),
                simCells[base + ChEnergy],
                simCells[base + ChSpecies]
            );
        }

        Prim SimReadInterior(ivec3 cell)
        {
            return SimReadCell(SimIndex(cell, sp.grid.x, sp.grid.y));
        }

        // Ghost state for a neighbour that left the domain. The step says which boundary was crossed: below the
        // exit plane the engine body is a wall (mirror the axial momentum, so no mass crosses the nozzle face),
        // downstream is a zero gradient outflow, and the lateral faces keep the interior state while the gas is
        // leaving and fall back to the ambient reservoir when it is being drawn in.
        Prim SimGhost(ivec3 interior, ivec3 step)
        {
            Prim state = SimReadInterior(interior);

            if (step.z < 0)
                return Prim(vec4(state.a.x, state.a.y, state.a.z, -state.a.w), state.b);

            if (step.z > 0)
                return state;

            if (((step.x * state.a.y) + (step.y * state.a.z)) > 0.0)
                return state;

            return SimAmbientPrim();
        }

        Prim SimLoad(ivec3 cell)
        {
            ivec3 size = ivec3(int(sp.grid.x), int(sp.grid.y), int(sp.grid.z));
            if (all(greaterThanEqual(cell, ivec3(0))) && all(lessThan(cell, size)))
                return SimReadInterior(cell);

            // Step back to the closest cell inside the domain and use it as the interior side of the ghost.
            ivec3 interior = clamp(cell, ivec3(0), size - ivec3(1));
            ivec3 step = ivec3(sign(vec3(cell - interior)));
            return SimGhost(interior, step);
        }

        // van Leer limited slope from the two one sided differences (a = left, b = right).
        float SimLimit(float a, float b)
        {
            if (a * b <= 0.0)
                return 0.0;

            float sum = abs(a) + abs(b);
            return sum <= 1.0e-12 ? 0.0 : (sign(a) * 2.0 * abs(a) * abs(b) / sum);
        }

        vec4 SimLimit4(vec4 a, vec4 b)
        {
            return vec4(SimLimit(a.x, b.x), SimLimit(a.y, b.y), SimLimit(a.z, b.z), SimLimit(a.w, b.w));
        }

        vec2 SimLimit2(vec2 a, vec2 b)
        {
            return vec2(SimLimit(a.x, b.x), SimLimit(a.y, b.y));
        }

        Prim PrimSlope(Prim previous, Prim current, Prim next)
        {
            return Prim(
                SimLimit4(current.a - previous.a, next.a - current.a),
                SimLimit2(current.b - previous.b, next.b - current.b)
            );
        }

        Prim PrimOffset(Prim state, Prim slope, float offset)
        {
            float density = clamp(
                state.a.x + (slope.a.x * offset),
                SimDensityFloor(),
                SimDensityCeiling()
            );
            float pressure = clamp(state.b.x + (slope.b.x * offset), sp.limits.w, sp.limits.y);
            float species = clamp(state.b.y + (slope.b.y * offset), 0.0, 1.0);
            return Prim(vec4(density, state.a.yzw + (slope.a.yzw * offset)), vec2(pressure, species));
        }

        float PrimSoundSpeed(Prim state)
        {
            return sqrt(SimGamma() * state.b.x / max(state.a.x, SimDensityFloor()));
        }

        float PrimEnergy(Prim state)
        {
            float kinetic = 0.5 * state.a.x * dot(state.a.yzw, state.a.yzw);
            return (state.b.x / max(SimGamma() - 1.0, 1.0e-3)) + kinetic;
        }

        Flux PrimFlux(Prim state, vec3 normal, float normalSpeed)
        {
            Flux flux;
            flux.mass = state.a.x * normalSpeed;
            flux.mom = (state.a.x * normalSpeed * state.a.yzw) + (state.b.x * normal);
            flux.energy = (PrimEnergy(state) + state.b.x) * normalSpeed;
            flux.species = state.a.x * state.b.y * normalSpeed;
            return flux;
        }

        // HLLE: two waves, no contact. More diffusive than HLLC, but it cannot produce a negative density, which
        // makes it the right fallback whenever the contact construction degenerates.
        Flux SimHll(Prim left, Prim right, vec3 normal, float leftWave, float rightWave)
        {
            float rl = max(left.a.x, SimDensityFloor());
            float rr = max(right.a.x, SimDensityFloor());
            float vnl = dot(left.a.yzw, normal);
            float vnr = dot(right.a.yzw, normal);
            Flux leftFlux = PrimFlux(left, normal, vnl);
            Flux rightFlux = PrimFlux(right, normal, vnr);

            if (leftWave >= 0.0)
                return leftFlux;

            if (rightWave <= 0.0)
                return rightFlux;

            float gap = max(rightWave - leftWave, 1.0e-6);
            float invGap = 1.0 / gap;
            Flux flux;
            flux.mass = ((rightWave * leftFlux.mass) - (leftWave * rightFlux.mass)
                + (leftWave * rightWave * (rr - rl))) * invGap;
            flux.mom = ((rightWave * leftFlux.mom) - (leftWave * rightFlux.mom)
                + (leftWave * rightWave * ((rr * right.a.yzw) - (rl * left.a.yzw)))) * invGap;
            flux.energy = ((rightWave * leftFlux.energy) - (leftWave * rightFlux.energy)
                + (leftWave * rightWave * (PrimEnergy(right) - PrimEnergy(left)))) * invGap;
            flux.species = ((rightWave * leftFlux.species) - (leftWave * rightFlux.species)
                + (leftWave * rightWave * ((rr * right.b.y) - (rl * left.b.y)))) * invGap;
            return flux;
        }

        bool SimFluxFinite(Flux flux)
        {
            return !isnan(flux.mass) && !isinf(flux.mass) && !any(isnan(flux.mom)) && !any(isinf(flux.mom))
                && !isnan(flux.energy) && !isinf(flux.energy) && !isnan(flux.species) && !isinf(flux.species);
        }

        // HLLC with the Einfeldt wave speed estimates: the contact wave is carried explicitly, so a fuel / air
        // interface stays sharp instead of smearing, and the Roe-averaged bounds guarantee that the star state stays
        // between the two physical states. The plain Davis min/max used here first is not enough across a strong
        // expansion fan - which is exactly what a strongly under-expanded jet has at its lip - and that is where the
        // field used to grow without bound.
        Flux SimHllc(Prim left, Prim right, vec3 normal)
        {
            float gamma = SimGamma();
            float rl = max(left.a.x, SimDensityFloor());
            float rr = max(right.a.x, SimDensityFloor());
            float pl = max(left.b.x, sp.limits.w);
            float pr = max(right.b.x, sp.limits.w);
            vec3 ul = left.a.yzw;
            vec3 ur = right.a.yzw;
            float vnl = dot(ul, normal);
            float vnr = dot(ur, normal);
            float al = sqrt(gamma * pl / rl);
            float ar = sqrt(gamma * pr / rr);

            // Roe averages for the wave speed bounds.
            float sqrtLeft = sqrt(rl);
            float sqrtRight = sqrt(rr);
            float weightSum = max(sqrtLeft + sqrtRight, 1.0e-12);
            vec3 velocityTilde = ((sqrtLeft * ul) + (sqrtRight * ur)) / weightSum;
            float enthalpyLeft = (PrimEnergy(left) + pl) / rl;
            float enthalpyRight = (PrimEnergy(right) + pr) / rr;
            float enthalpyTilde = ((sqrtLeft * enthalpyLeft) + (sqrtRight * enthalpyRight)) / weightSum;
            float speedTilde = sqrt(
                max((gamma - 1.0) * (enthalpyTilde - (0.5 * dot(velocityTilde, velocityTilde))), 1.0e-8)
            );
            float normalTilde = dot(velocityTilde, normal);

            float sl = min(vnl - al, normalTilde - speedTilde);
            float sr = max(vnr + ar, normalTilde + speedTilde);

            if (sl >= 0.0)
                return PrimFlux(left, normal, vnl);

            if (sr <= 0.0)
                return PrimFlux(right, normal, vnr);

            float leftGap = sl - vnl;
            float rightGap = sr - vnr;
            float denom = (rl * leftGap) - (rr * rightGap);
            if (abs(denom) < 1.0e-12)
                return SimHll(left, right, normal, sl, sr);

            float sm = ((pr - pl) + (rl * vnl * leftGap) - (rr * vnr * rightGap)) / denom;
            if (!(sm > sl) || !(sm < sr))
                return SimHll(left, right, normal, sl, sr);

            Flux flux;
            if (sm >= 0.0)
            {
                float scale = rl * leftGap / (sl - sm);
                float starEnergy = scale * ((PrimEnergy(left) / rl) + ((sm - vnl) * (sm + (pl / (rl * leftGap)))));
                if (!(scale > 0.0) || !(starEnergy > 0.0))
                    return SimHll(left, right, normal, sl, sr);

                flux = PrimFlux(left, normal, vnl);
                flux.mass += sl * (scale - rl);
                flux.mom += sl * ((scale * ((normal * sm) + (ul - (vnl * normal)))) - (rl * ul));
                flux.energy += sl * (starEnergy - PrimEnergy(left));
                flux.species += sl * ((scale * left.b.y) - (rl * left.b.y));
                return SimFluxFinite(flux) ? flux : SimHll(left, right, normal, sl, sr);
            }

            float scale = rr * rightGap / (sr - sm);
            float starEnergy = scale * ((PrimEnergy(right) / rr) + ((sm - vnr) * (sm + (pr / (rr * rightGap)))));
            if (!(scale > 0.0) || !(starEnergy > 0.0))
                return SimHll(left, right, normal, sl, sr);

            flux = PrimFlux(right, normal, vnr);
            flux.mass += sr * (scale - rr);
            flux.mom += sr * ((scale * ((normal * sm) + (ur - (vnr * normal)))) - (rr * ur));
            flux.energy += sr * (starEnergy - PrimEnergy(right));
            flux.species += sr * ((scale * right.b.y) - (rr * right.b.y));
            return SimFluxFinite(flux) ? flux : SimHll(left, right, normal, sl, sr);
        }

        // Flux across the face between `cell` and `cell + step`, both sides reconstructed to the face.
        Flux SimFaceFlux(ivec3 cell, ivec3 step, vec3 normal, Prim previous, Prim current, Prim next, Prim after)
        {
            Prim leftSlope = PrimSlope(previous, current, next);
            Prim rightSlope = PrimSlope(current, next, after);
            return SimHllc(PrimOffset(current, leftSlope, 0.5), PrimOffset(next, rightSlope, -0.5), normal);
        }
        """;

    /// <summary>
    ///     Fills the whole grid, both halves. The initial field is not the resting reservoir: inside the cone the lip
    ///     expansion opens to, the gas already carries the nozzle state, expanding isentropically towards the ambient
    ///     pressure. Seeding the reservoir instead made every warm-up start with a puff, and the shock train only
    ///     appeared once the exhaust had crossed the whole box - thousands of iterations later, which at a few steps
    ///     per frame is several seconds of a flame that is not there yet.
    /// </summary>
    public static readonly string PlumeSimClear = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        PlumeSimPushBlock,
        PlumeSimCommonGlsl,
        """
        layout(local_size_x = 8, local_size_y = 8, local_size_z = 4) in;

        Prim SimSeedPrim(ivec3 cell)
        {
            float z = SimAxialCoord(cell.z);
            float x = SimLateralCoord(cell.x, sp.grid.x);
            float y = SimLateralCoord(cell.y, sp.grid.y);
            float radius = sqrt((x * x) + (y * y));

            // The lip expansion cone: the jet boundary leaves the nozzle at the Prandtl-Meyer angle and widens from
            // there, so the gas inside it is the jet and everything outside is still the reservoir.
            float cone = sp.geometry.x + (z * clamp(sp.geometry.w, 0.04, 1.6));
            if (radius > cone)
                return SimAmbientPrim();

            // Along the cone the gas relaxes from the exit state to the ambient pressure; the temperature follows
            // the isentropic relation, which is the same curve the real expansion fan follows.
            float relaxation = clamp(z / max(sp.domain.x * 0.65, 1.0e-4), 0.0, 1.0);
            float pressure = mix(sp.inflow.z, sp.ambient.y, relaxation);
            float ratio = pressure / max(sp.inflow.z, 1.0e-4);
            float temperature = sp.inflow.w
                * pow(max(ratio, 1.0e-6), (sp.ambient.w - 1.0) / max(sp.ambient.w, 1.0e-3));
            float density = pressure / (max(sp.geometry.y, 1.0) * max(temperature, 1.0));

            return Prim(vec4(density, 0.0, 0.0, sp.inflow.y), vec2(pressure, 1.0));
        }

        void main()
        {
            ivec3 size = ivec3(int(sp.grid.x), int(sp.grid.y), int(sp.grid.z));
            ivec3 cell = ivec3(gl_GlobalInvocationID);
            if (any(greaterThanEqual(cell, size)))
                return;

            Prim seed = SimSeedPrim(cell);
            float energy = PrimEnergy(seed);
            int offset = SimIndex(cell, sp.grid.x, sp.grid.y) * Channels;
            int readBase = int(sp.grid.w) + offset;
            int writeBase = int(sp.live.x) + offset;

            float species = seed.a.x * seed.b.y;
            simCells[readBase + ChRho] = seed.a.x;
            simCells[readBase + ChMomX] = 0.0;
            simCells[readBase + ChMomY] = 0.0;
            simCells[readBase + ChMomZ] = seed.a.x * seed.a.w;
            simCells[readBase + ChEnergy] = energy;
            simCells[readBase + ChSpecies] = species;

            simCells[writeBase + ChRho] = seed.a.x;
            simCells[writeBase + ChMomX] = 0.0;
            simCells[writeBase + ChMomY] = 0.0;
            simCells[writeBase + ChMomZ] = seed.a.x * seed.a.w;
            simCells[writeBase + ChEnergy] = energy;
            simCells[writeBase + ChSpecies] = species;
        }
        """
    );

    /// <summary>One finite volume step over the whole grid, written into the other half of the state buffer.</summary>
    public static readonly string PlumeSimStep = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        PlumeSimPushBlock,
        PlumeSimCommonGlsl,
        """
        layout(local_size_x = 8, local_size_y = 8, local_size_z = 4) in;

        void main()
        {
            ivec3 size = ivec3(int(sp.grid.x), int(sp.grid.y), int(sp.grid.z));
            ivec3 cell = ivec3(gl_GlobalInvocationID);
            if (any(greaterThanEqual(cell, size)))
                return;

            int writeBase = int(sp.live.x) + (SimIndex(cell, sp.grid.x, sp.grid.y) * Channels);

            // The exit plane inside the nozzle radius is a fixed supersonic inflow: information travels in only, so
            // nothing downstream can influence it and pinning the state is exact.
            if (cell.z == 0)
            {
                float x = SimLateralCoord(cell.x, sp.grid.x);
                float y = SimLateralCoord(cell.y, sp.grid.y);
                if (sqrt((x * x) + (y * y)) <= sp.geometry.x)
                {
                    Prim inlet = SimInflowPrim(x, y);
                    simCells[writeBase + ChRho] = inlet.a.x;
                    simCells[writeBase + ChMomX] = inlet.a.x * inlet.a.y;
                    simCells[writeBase + ChMomY] = inlet.a.x * inlet.a.z;
                    simCells[writeBase + ChMomZ] = inlet.a.x * inlet.a.w;
                    simCells[writeBase + ChEnergy] = PrimEnergy(inlet);
                    simCells[writeBase + ChSpecies] = inlet.a.x;
                    return;
                }
            }

            Prim current = SimReadInterior(cell);
            float dx = SimLateralWidth(cell.x, sp.grid.x);
            float dy = SimLateralWidth(cell.y, sp.grid.y);
            float dz = SimAxialWidth(cell.z);

            // One global physical time step for every cell, so the field advances in simulated seconds. A per-cell
            // local step instead relaxes each cell towards the steady jet at its own CFL bound, which converges to a
            // still photograph and then has nothing left to do: the plume looks frozen and the only thing that moves
            // is whatever the shading adds on top. Marching time is what makes the jet stream and shed.
            float dt = sp.live.y;

            // Pseudo-time (pressure servo) dispatch: every cell at its own CFL bound, so the far field can converge
            // without waiting for the smallest near-axis cell. `sp.live.w` is the local CFL; zero keeps the physical
            // step above. The servo only runs while the ambient pressure is moving, so the steady state is still
            // the physical march.
            if (sp.live.w > 0.0)
            {
                // Same shape as the CPU's global bound: the three face crossings share the CFL budget, so the
                // near-axis cell gets exactly the physical step and the far cells only grow with their own spacing.
                float wave = length(current.a.yzw) + PrimSoundSpeed(current) + 1.0e-3;
                float rate = (wave / max(dx, 1.0e-9)) + (wave / max(dy, 1.0e-9)) + (wave / max(dz, 1.0e-9));
                dt = sp.live.w / max(rate, 1.0e-9);
            }

            vec3 normalX = vec3(1.0, 0.0, 0.0);
            vec3 normalY = vec3(0.0, 1.0, 0.0);
            vec3 normalZ = vec3(0.0, 0.0, 1.0);
            ivec3 stepX = ivec3(1, 0, 0);
            ivec3 stepY = ivec3(0, 1, 0);
            ivec3 stepZ = ivec3(0, 0, 1);

            Prim xm2 = SimLoad(cell - (stepX * 2));
            Prim xm1 = SimLoad(cell - stepX);
            Prim xp1 = SimLoad(cell + stepX);
            Prim xp2 = SimLoad(cell + stepX * 2);
            Flux east = SimFaceFlux(cell, stepX, normalX, xm1, current, xp1, xp2);
            Flux west = SimFaceFlux(cell - stepX, stepX, normalX, xm2, xm1, current, xp1);

            Prim ym2 = SimLoad(cell - (stepY * 2));
            Prim ym1 = SimLoad(cell - stepY);
            Prim yp1 = SimLoad(cell + stepY);
            Prim yp2 = SimLoad(cell + stepY * 2);
            Flux north = SimFaceFlux(cell, stepY, normalY, ym1, current, yp1, yp2);
            Flux south = SimFaceFlux(cell - stepY, stepY, normalY, ym2, ym1, current, yp1);

            Prim zm2 = SimLoad(cell - (stepZ * 2));
            Prim zm1 = SimLoad(cell - stepZ);
            Prim zp1 = SimLoad(cell + stepZ);
            Prim zp2 = SimLoad(cell + stepZ * 2);
            Flux forward = SimFaceFlux(cell, stepZ, normalZ, zm1, current, zp1, zp2);
            Flux back = SimFaceFlux(cell - stepZ, stepZ, normalZ, zm2, zm1, current, zp1);

            float rho = current.a.x;
            vec3 mom = rho * current.a.yzw;
            float energy = PrimEnergy(current);
            float species = rho * current.b.y;

            float invDx = dt / max(dx, 1.0e-9);
            float invDy = dt / max(dy, 1.0e-9);
            float invDz = dt / max(dz, 1.0e-9);

            float mass = rho - (invDx * (east.mass - west.mass)) - (invDy * (north.mass - south.mass))
                - (invDz * (forward.mass - back.mass));
            vec3 momentum = mom
                - (invDx * (east.mom - west.mom))
                - (invDy * (north.mom - south.mom))
                - (invDz * (forward.mom - back.mom));
            float total = energy
                - (invDx * (east.energy - west.energy))
                - (invDy * (north.energy - south.energy))
                - (invDz * (forward.energy - back.energy));
            float fuel = species
                - (invDx * (east.species - west.species))
                - (invDy * (north.species - south.species))
                - (invDz * (forward.species - back.species));

            // Project the update back into the physical envelope instead of throwing the step away. Reverting to the
            // old state - as an earlier version did - is non-conservative *and* it pins the bad cell in place for
            // ever, so its neighbours keep pumping mass into a state that can never change again: one unlucky cell
            // freezes into a pressure source that fills the whole box.
            float gamma = SimGamma();
            float density = clamp(mass, SimDensityFloor(), SimDensityCeiling());
            vec3 velocity = momentum / max(mass, SimDensityFloor());
            float speedCeiling = SimSpeedCeiling();
            float velocityLength = length(velocity);
            if (velocityLength > speedCeiling)
                velocity *= speedCeiling / velocityLength;

            float rawPressure = (gamma - 1.0) * (total - (0.5 * dot(momentum, momentum) / max(mass, SimDensityFloor())));
            float pressure = clamp(rawPressure, sp.limits.w, sp.limits.y);

            // The static temperature has to stay inside the same envelope: an adiabatic jet never runs hotter than
            // its own stagnation temperature, and never colder than the reservoir it expands into.
            float gasConstant = max(sp.geometry.y, 1.0);
            float temperature = pressure / (density * gasConstant);
            if (temperature > sp.limits.x)
                pressure = sp.limits.x * density * gasConstant;
            else if (temperature < sp.limits.z)
                pressure = sp.limits.z * density * gasConstant;
            pressure = clamp(pressure, sp.limits.w, sp.limits.y);

            // Sponge layer. The box is a closed reservoir, so whatever the jet entrains comes back and is re-heated:
            // left alone the far field drifts to several hundred kelvin and the whole box starts to glow. A real
            // plume entrains an infinite atmosphere instead, so the outer cells are relaxed towards the surroundings.
            // Relaxing (rather than pinning) keeps the boundary transparent to pressure waves.
            //
            // The layer starts earlier than it used to (0.70 of the half width instead of 0.82). The old onset left
            // a ring of fully developed jet between the plume and the boundary, and in the low-pressure cases that
            // ring is most of the box: the solve fills it with supersonic exhaust, the renderer integrates it, and
            // the plume reads as an even cloud with a hard rectangular edge.
            float acrossX = abs(((float(cell.x) + 0.5) / (0.5 * sp.grid.x)) - 1.0);
            float acrossY = abs(((float(cell.y) + 0.5) / (0.5 * sp.grid.y)) - 1.0);
            float acrossZ = (float(cell.z) + 0.5) / sp.grid.z;
            float sponge = max(
                max(smoothstep(0.70, 1.0, acrossX), smoothstep(0.70, 1.0, acrossY)),
                smoothstep(0.86, 1.0, acrossZ)
            );

            if (sponge > 0.0)
            {
                // The relaxation is a rate per unit of march time. A pseudo-time step has its own dt (larger in the
                // coarse far field), so the fraction has to scale with it; otherwise the far field relaxes faster
                // than the near field and the steady state depends on the local clock instead of the equations.
                float pseudoScale = sp.live.w > 0.0 ? (dt / max(sp.live.y, 1.0e-12)) : 1.0;
                float relax = min(sponge * 0.30 * pseudoScale, 1.0);

                // The exhaust species is relaxed harder than the bulk: it is the one channel that makes the far
                // field radiate, and it has no business lingering in gas that has already mixed out.
                density = mix(density, sp.ambient.x, relax);
                velocity = mix(velocity, vec3(0.0), relax);
                pressure = mix(pressure, sp.ambient.y, relax);
                fuel = mix(fuel, 0.0, min(relax * 1.6, 1.0));
            }

            simCells[writeBase + ChRho] = density;
            simCells[writeBase + ChMomX] = density * velocity.x;
            simCells[writeBase + ChMomY] = density * velocity.y;
            simCells[writeBase + ChMomZ] = density * velocity.z;
            simCells[writeBase + ChEnergy] = (pressure / max(gamma - 1.0, 1.0e-3))
                + (0.5 * density * dot(velocity, velocity));
            simCells[writeBase + ChSpecies] = clamp(fuel, 0.0, density);
        }
        """
    );

    /// <summary>
    ///     Moves the conserved field from the previous domain into the next one by sampling it at physical positions.
    ///     The box is sized from the ambient pressure, so when the pressure moves every cell keeps its index but
    ///     changes its physical size; without this pass the stored field would be stretched or squeezed instead of
    ///     transported. The conserved channels are densities per unit volume, which is what trilinear interpolation
    ///     is meaningful for.
    /// </summary>
    public static readonly string PlumeSimRemap = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        PlumeSimPushBlock,
        PlumeSimCommonGlsl,
        """
        layout(local_size_x = 8, local_size_y = 8, local_size_z = 4) in;

        // Centre of a cell in the *new* domain, metres.
        vec3 SimTargetPosition(ivec3 cell)
        {
            float etaZ = (float(cell.z) + 0.5) / sp.grid.z;
            float wx = (((float(cell.x) + 0.5) * 2.0) / sp.grid.x) - 1.0;
            float wy = (((float(cell.y) + 0.5) * 2.0) / sp.grid.y) - 1.0;
            return vec3(
                sp.domain.y * SimLateralMap(wx),
                sp.domain.y * SimLateralMap(wy),
                sp.domain.x * SimStretch(etaZ, sp.domain.z)
            );
        }

        // Fractional cell coordinate in the *previous* domain, whose geometry is packed in sp.extra. False when the
        // position lies outside it: those cells start as clean ambient gas, because the gas has not reached them.
        bool SimPreviousCell(vec3 position, out vec3 cell)
        {
            cell = vec3(0.0);
            if (position.z < 0.0 || position.z > sp.extra.x)
                return false;

            float halfWidth = max(sp.extra.y, 1.0e-6);
            float wx = position.x / halfWidth;
            float wy = position.y / halfWidth;
            if (abs(wx) > 1.0 || abs(wy) > 1.0)
                return false;

            float etaZ = SimStretchInverse(position.z / max(sp.extra.x, 1.0e-6), sp.extra.z);
            float etaX = SimLateralUnmap(wx, sp.extra.w);
            float etaY = SimLateralUnmap(wy, sp.extra.w);

            cell = vec3(
                ((etaX + 1.0) * 0.5 * sp.grid.x) - 0.5,
                ((etaY + 1.0) * 0.5 * sp.grid.y) - 0.5,
                (etaZ * sp.grid.z) - 0.5
            );
            return true;
        }

        void SimInterpolateState(vec3 cell, out float density, out vec3 momentum, out float energy, out float fuel)
        {
            ivec3 size = ivec3(int(sp.grid.x), int(sp.grid.y), int(sp.grid.z));
            vec3 clamped = clamp(cell, vec3(0.0), vec3(size) - vec3(1.0));
            ivec3 first = ivec3(floor(clamped));
            ivec3 second = min(first + ivec3(1), size - ivec3(1));
            vec3 fraction = clamped - vec3(first);
            int base = int(sp.grid.w);

            density = 0.0;
            momentum = vec3(0.0);
            energy = 0.0;
            fuel = 0.0;

            for (int dz = 0; dz < 2; dz++)
            for (int dy = 0; dy < 2; dy++)
            for (int dx = 0; dx < 2; dx++)
            {
                ivec3 index = ivec3(
                    dx == 0 ? first.x : second.x,
                    dy == 0 ? first.y : second.y,
                    dz == 0 ? first.z : second.z
                );
                float weight = ((dx == 0) ? (1.0 - fraction.x) : fraction.x)
                    * ((dy == 0) ? (1.0 - fraction.y) : fraction.y)
                    * ((dz == 0) ? (1.0 - fraction.z) : fraction.z);
                int offset = base + (SimIndex(index, sp.grid.x, sp.grid.y) * Channels);
                density += weight * simCells[offset + ChRho];
                momentum += weight * vec3(
                    simCells[offset + ChMomX],
                    simCells[offset + ChMomY],
                    simCells[offset + ChMomZ]
                );
                energy += weight * simCells[offset + ChEnergy];
                fuel += weight * simCells[offset + ChSpecies];
            }
        }

        void main()
        {
            ivec3 size = ivec3(int(sp.grid.x), int(sp.grid.y), int(sp.grid.z));
            ivec3 cell = ivec3(gl_GlobalInvocationID);
            if (any(greaterThanEqual(cell, size)))
                return;

            float density;
            vec3 momentum;
            float energy;
            float fuel;

            vec3 previous;
            if (SimPreviousCell(SimTargetPosition(cell), previous))
                SimInterpolateState(previous, density, momentum, energy, fuel);
            else
            {
                density = sp.ambient.x;
                momentum = vec3(0.0);
                energy = sp.ambient.y / max(SimGamma() - 1.0, 1.0e-3);
                fuel = 0.0;
            }

            int writeBase = int(sp.live.x) + (SimIndex(cell, sp.grid.x, sp.grid.y) * Channels);
            simCells[writeBase + ChRho] = density;
            simCells[writeBase + ChMomX] = momentum.x;
            simCells[writeBase + ChMomY] = momentum.y;
            simCells[writeBase + ChMomZ] = momentum.z;
            simCells[writeBase + ChEnergy] = energy;
            simCells[writeBase + ChSpecies] = fuel;
        }
        """
    );

    /// <summary>
    ///     Pulls the fine field's thermodynamic state towards a coarse solve of the same ambient pressure. The coarse
    ///     grid catches up with a moving boundary in a fraction of a second (its cells are larger, so its CFL step is
    ///     larger), while the fine grid's physical march is hundreds of times slower than the wall clock. Only
    ///     density, pressure and exhaust fraction are blended; the fine velocity field - and with it the shear layer
    ///     and the shock train - is left alone. The rate is driven by how much pressure actually moved, so a static
    ///     pressure leaves the field untouched.
    /// </summary>
    public static readonly string PlumeSimRelax = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        PlumeSimPushBlock,
        PlumeSimCommonGlsl,
        """
        layout(binding = 1) uniform sampler3D coarseState;

        layout(local_size_x = 8, local_size_y = 8, local_size_z = 4) in;

        void main()
        {
            ivec3 size = ivec3(int(sp.grid.x), int(sp.grid.y), int(sp.grid.z));
            ivec3 cell = ivec3(gl_GlobalInvocationID);
            if (any(greaterThanEqual(cell, size)))
                return;

            // Fine cell centre -> physical position, using the fine grid's clustering.
            float etaZ = (float(cell.z) + 0.5) / sp.grid.z;
            float wx = (((float(cell.x) + 0.5) * 2.0) / sp.grid.x) - 1.0;
            float wy = (((float(cell.y) + 0.5) * 2.0) / sp.grid.y) - 1.0;
            float z = sp.domain.x * SimStretch(etaZ, sp.domain.z);
            float x = sp.domain.y * SimLateralMap(wx);
            float y = sp.domain.y * SimLateralMap(wy);

            // The same physical position in the coarse solve's box. sp.inflow carries the coarse domain: the box is
            // shared with the fine grid, only the clustering differs.
            float coarseZ = clamp(z / max(sp.inflow.x, 1.0e-4), 0.0, 1.0);
            float coarseX = clamp(x / max(sp.inflow.y, 1.0e-4), -1.0, 1.0);
            float coarseY = clamp(y / max(sp.inflow.y, 1.0e-4), -1.0, 1.0);

            vec3 coarseCoordinate = vec3(
                (SimLateralUnmap(coarseX, sp.inflow.w) + 1.0) * 0.5,
                (SimLateralUnmap(coarseY, sp.inflow.w) + 1.0) * 0.5,
                SimStretchInverse(coarseZ, sp.inflow.z)
            );

            vec4 coarse = texture(coarseState, coarseCoordinate);
            if (!(coarse.r >= 0.0))
                return;

            // The coarse display volume packs (exhaust mass, static temperature, Mach, density ratio). Rebuild the
            // primitive state the fine field needs from those and the coarse reservoir density in sp.ambient.x.
            float coarseDensity = max(coarse.a * max(sp.ambient.x, 1.0e-9), 1.0e-9);
            float coarseTemperature = clamp(coarse.g, 200.0, sp.limits.x);
            float coarsePressure = clamp(
                coarseDensity * max(sp.geometry.y, 1.0) * coarseTemperature,
                sp.limits.w,
                sp.limits.y
            );
            float coarseFuel = clamp(coarse.r / coarseDensity, 0.0, 1.0);

            Prim current = SimReadInterior(cell);
            float rate = clamp(sp.live.y, 0.0, 1.0);
            float density = clamp(
                mix(current.a.x, coarseDensity, rate),
                SimDensityFloor(),
                SimDensityCeiling()
            );
            float pressure = clamp(mix(current.b.x, coarsePressure, rate), sp.limits.w, sp.limits.y);
            float fuel = clamp(mix(current.b.y, coarseFuel, rate), 0.0, 1.0);
            vec3 velocity = current.a.yzw;

            int writeBase = int(sp.live.x) + (SimIndex(cell, sp.grid.x, sp.grid.y) * Channels);
            simCells[writeBase + ChRho] = density;
            simCells[writeBase + ChMomX] = density * velocity.x;
            simCells[writeBase + ChMomY] = density * velocity.y;
            simCells[writeBase + ChMomZ] = density * velocity.z;
            simCells[writeBase + ChEnergy] = (pressure / max(SimGamma() - 1.0, 1.0e-3))
                + (0.5 * density * dot(velocity, velocity));
            simCells[writeBase + ChSpecies] = clamp(density * fuel, 0.0, density);
        }
        """
    );

    /// <summary>
    ///     Blends two reference-pressure fields into the display volume, in the box the current pressure asks for.
    ///     This is the pressure response: each rung is a solved steady field for its own ambient pressure, and the
    ///     display is a continuous interpolation between the two neighbours of the current atmosphere. Because both
    ///     inputs are solutions, the blend keeps the state (temperature, density, shock structure) instead of
    ///     stretching one pressure's gas into another's envelope.
    /// </summary>
    public static readonly string PlumeSimBlend = string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        PlumeSimPushBlock,
        PlumeSimCommonGlsl,
        """
        layout(binding = 0) uniform sampler3D rungA;
        layout(binding = 1) uniform sampler3D rungB;
        layout(binding = 2, rgba16f) uniform writeonly image3D blended;

        layout(local_size_x = 8, local_size_y = 8, local_size_z = 4) in;

        void main()
        {
            ivec3 size = ivec3(int(sp.grid.x), int(sp.grid.y), int(sp.grid.z));
            ivec3 cell = ivec3(gl_GlobalInvocationID);
            if (any(greaterThanEqual(cell, size)))
                return;

            // Blend in normalized (shape) space, not at a physical position. The rungs' boxes differ with pressure,
            // so a physical-position blend would sample the smaller box outside itself at intermediate pressures and
            // clamp to its ambient edge - which is exactly how the flame used to vanish in the middle of a sweep.
            vec3 coord = (vec3(cell) + vec3(0.5)) / vec3(sp.grid.xyz);
            vec4 a = texture(rungA, coord);
            vec4 b = texture(rungB, coord);
            float weight = clamp(sp.live.y, 0.0, 1.0);

            // r, g, b are physical quantities. a is density *relative to each rung's own reservoir*, so it has to be
            // converted to a physical density before mixing and back to the display's ambient after: mixing the
            // ratios directly makes the exhaust gate read a wrong density and dims the flame at intermediate
            // pressures. sp.ambient = (rho_a of rung A, rho_a of rung B, rho_a of the display box).
            vec4 result;
            result.r = mix(a.r, b.r, weight);
            result.g = mix(a.g, b.g, weight);
            result.b = mix(a.b, b.b, weight);
            result.a = mix(a.a * sp.ambient.x, b.a * sp.ambient.y, weight)
                / max(sp.ambient.z, 1.0e-9);

            imageStore(blended, cell, result);
        }
        """
    );

    /// <summary>Packs the solved grid into the display volume the volume integrator samples.</summary>
    public static string PlumeSimResolve(string imageFormat) => string.Join(
        Environment.NewLine + Environment.NewLine,
        "#version 450",
        PlumeSimPushBlock,
        PlumeSimCommonGlsl,
        $$"""
        layout(local_size_x = 8, local_size_y = 8, local_size_z = 4) in;

        layout(binding = 1, {{imageFormat}}) uniform writeonly image3D plumeVolume;

        void main()
        {
            ivec3 size = ivec3(int(sp.grid.x), int(sp.grid.y), int(sp.grid.z));
            ivec3 cell = ivec3(gl_GlobalInvocationID);
            if (any(greaterThanEqual(cell, size)))
                return;

            Prim state = SimReadCell(SimIndex(cell, sp.grid.x, sp.grid.y));
            float density = max(state.a.x, SimDensityFloor());
            float speed = length(state.a.yzw);
            float sound = PrimSoundSpeed(state);

            // r = exhaust mass per cubic metre (density times the fuel fraction), g = static temperature,
            // b = Mach number, a = density relative to the ambient reservoir.
            imageStore(
                plumeVolume,
                cell,
                vec4(
                    density * state.b.y,
                    state.b.x / (density * max(sp.geometry.y, 1.0)),
                    speed / max(sound, 1.0e-3),
                    density / max(sp.ambient.x, 1.0e-9)
                )
            );
        }
        """
    );
}
