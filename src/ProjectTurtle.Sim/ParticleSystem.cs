using Brutal.Numerics;

namespace ProjectTurtle.Sim;

/// <summary>
///     One live particle as the renderer consumes it: world-space metres and linear RGB.
///     This is plain data, not a handle: the renderer forwards samples to the GPU and never mutates them.
/// </summary>
public readonly struct ParticleSample
{
    /// <summary>World-space centre of the particle, metres.</summary>
    public readonly double3 Position;

    /// <summary>Linear RGB; values may exceed 1 for emissive sparks.</summary>
    public readonly float3 Color;

    /// <summary>Particle diameter in metres.</summary>
    public readonly float Size;

    /// <summary>Opacity in [0, 1]; fades linearly from 1 to 0 over the particle's lifetime.</summary>
    public readonly float Alpha;

    public ParticleSample(in double3 position, in float3 color, float size, float alpha)
    {
        Position = position;
        Color = color;
        Size = size;
        Alpha = alpha;
    }
}

/// <summary>
///     Emission settings for one emitter. All angles are radians, all lengths metres.
///     The same struct is reused every frame: fill in the fields, then call
///     <see cref="ParticleSystem.Emit" />.
/// </summary>
public struct ParticleEmitter
{
    /// <summary>Emission point in world space, metres.</summary>
    public double3 Position;

    /// <summary>Emission axis; normalised internally. A zero vector falls back to +Y.</summary>
    public double3 Direction;

    /// <summary>Cone half-angle in radians, clamped to [0, PI]; PI covers the full sphere.</summary>
    public double Spread;

    /// <summary>Initial speed range along the sampled cone direction, m/s.</summary>
    public double SpeedMin;

    public double SpeedMax;

    /// <summary>Particle lifetime range in seconds.</summary>
    public double LifetimeMin;

    public double LifetimeMax;

    /// <summary>Initial particle diameter range in metres.</summary>
    public float SizeMin;

    public float SizeMax;

    /// <summary>Linear RGB tint, may exceed 1 for emissive looks.</summary>
    public float3 Color;

    /// <summary>Emission rate in particles per second.</summary>
    public double Rate;
}

/// <summary>
///     Fixed-capacity, deterministic CPU particle system for thruster plumes, sparks and similar effects.
///     <para>
///         Storage is structure-of-arrays: position, velocity, age, lifetime, size and colour each live in their
///         own array, and freed slots are recycled through a free list (no handles, so no generation counter is
///         needed). All memory is allocated once in the constructor; <see cref="Emit" />, <see cref="Step" /> and
///         <see cref="CopySamples" /> allocate nothing and use no LINQ, boxing or closures.
///     </para>
///     <para>
///         Determinism: emission uses the private xorshift32 below, seeded from the constructor. The simulation
///         layer only references Brutal.Core and Brutal.Numerics, and particle effects must reproduce bit-for-bit
///         across runs, machines and framework updates, so the generator lives here instead of depending on a
///         package or on <see cref="System.Random" /> (whose algorithm is not part of the game's contract).
///     </para>
/// </summary>
public sealed class ParticleSystem
{
    /// <summary>Lifetimes are clamped to this so age/lifetime stays finite; shorter particles retire on the next step.</summary>
    private const double MinLifetime = 1e-6;

    private readonly bool[] _alive;
    private readonly int[] _freeSlots;
    private readonly double3[] _positions;
    private readonly double3[] _velocities;
    private readonly double[] _ages;
    private readonly double[] _lifetimes;
    private readonly float[] _sizes;
    private readonly float3[] _colors;
    private int _aliveCount;
    private int _freeSlotCount;
    private double _spawnAccumulator;
    private int _slotCount;
    private uint _rngState;

    /// <param name="capacity">Maximum number of live particles; fixed for the system's lifetime.</param>
    /// <param name="seed">PRNG seed. Zero is remapped internally because xorshift32 locks up at zero.</param>
    public ParticleSystem(int capacity, uint seed)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be positive");

        _positions = new double3[capacity];
        _velocities = new double3[capacity];
        _ages = new double[capacity];
        _lifetimes = new double[capacity];
        _sizes = new float[capacity];
        _colors = new float3[capacity];
        _alive = new bool[capacity];
        _freeSlots = new int[capacity];

        _rngState = seed == 0 ? 0x9E3779B9u : seed;
        Gravity = new double3(0, -1, 0);
        Drag = 0.5;
    }

    /// <summary>Maximum number of live particles; <see cref="AliveCount" /> never exceeds it.</summary>
    public int Capacity => _positions.Length;

    /// <summary>Number of live particles currently simulated.</summary>
    public int AliveCount => _aliveCount;

    /// <summary>Uniform acceleration applied to every particle, m/s^2. Default (0, -1, 0).</summary>
    public double3 Gravity { get; set; }

    /// <summary>Exponential velocity damping coefficient, 1/s. Default 0.5.</summary>
    public double Drag { get; set; }

    /// <summary>
    ///     Spawns particles for the elapsed time: the fractional accumulator gains Rate * dt and one particle is
    ///     spawned per whole unit accumulated. When the system is full the extra spawns are dropped silently,
    ///     never thrown, and <see cref="AliveCount" /> stays at <see cref="Capacity" />.
    /// </summary>
    public void Emit(in ParticleEmitter emitter, double dt)
    {
        // Emit runs inside the frame loop, so a paused or invalid frame is ignored instead of throwing.
        if (dt <= 0 || !double.IsFinite(dt) || !(emitter.Rate > 0))
            return;

        _spawnAccumulator += emitter.Rate * dt;

        // At most one capacity's worth of attempts per call: a huge rate or a long stall must not spin the loop,
        // and anything beyond capacity would be dropped anyway.
        var budget = Capacity;
        while (_spawnAccumulator >= 1.0 && budget > 0)
        {
            _spawnAccumulator -= 1.0;
            budget--;
            Spawn(in emitter);
        }

        // Everything that did not fit this call is dropped, matching the "full system skips new particles" rule.
        if (_spawnAccumulator >= 1.0)
            _spawnAccumulator = 0.0;
    }

    /// <summary>
    ///     Integrates one fixed step: ages every live particle, retires the ones past their lifetime, then moves
    ///     the rest with semi-implicit Euler (gravity, then exponential drag, then position).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dt" /> is not positive.</exception>
    public void Step(double dt)
    {
        if (dt <= 0)
            throw new ArgumentOutOfRangeException(nameof(dt), dt, "Step must be positive");

        var gravity = Gravity;
        var damping = Math.Exp(-Drag * dt);

        for (var i = 0; i < _slotCount; i++)
        {
            if (!_alive[i])
                continue;

            var age = _ages[i] + dt;
            if (age >= _lifetimes[i])
            {
                _alive[i] = false;
                _aliveCount--;
                _freeSlots[_freeSlotCount++] = i;
                continue;
            }

            _ages[i] = age;

            var velocity = (_velocities[i] + (gravity * dt)) * damping;
            _velocities[i] = velocity;
            _positions[i] += velocity * dt;
        }
    }

    /// <summary>
    ///     Copies the live particles into <paramref name="destination" /> in slot order, compacting the gaps the
    ///     free list leaves behind. Stops once the destination is full and returns the number of samples written.
    ///     Alpha fades linearly with age; size shrinks to 40% of its spawn value by the end of the lifetime.
    /// </summary>
    public int CopySamples(Span<ParticleSample> destination)
    {
        var written = 0;

        for (var i = 0; i < _slotCount && written < destination.Length; i++)
        {
            if (!_alive[i])
                continue;

            var age = _ages[i];
            var lifetime = _lifetimes[i];
            var t = age / lifetime;
            if (t < 0)
                t = 0;
            else if (t > 1)
                t = 1;

            var remaining = 1.0 - t;
            destination[written++] = new ParticleSample(
                in _positions[i],
                in _colors[i],
                _sizes[i] * (float)(0.4 + (0.6 * remaining)),
                (float)remaining
            );
        }

        return written;
    }

    /// <summary>Fills a free slot, or returns without touching anything when the system is full.</summary>
    private void Spawn(in ParticleEmitter emitter)
    {
        int index;
        if (_freeSlotCount > 0)
        {
            index = _freeSlots[--_freeSlotCount];
        }
        else
        {
            if (_slotCount >= Capacity)
                return;

            index = _slotCount++;
        }

        var axis = double3.NormalizeOrZero(emitter.Direction);
        if (axis.X == 0 && axis.Y == 0 && axis.Z == 0)
            axis = new double3(0, 1, 0);

        // Sampling the direction: cos(theta) is uniform in [cos(spread), 1], which is uniform over the cone's
        // solid angle (cos over the full sphere's solid angle is uniform in [-1, 1]).
        var spread = Math.Clamp(emitter.Spread, 0.0, Math.PI);
        var cosMin = Math.Cos(spread);
        var cosTheta = cosMin + ((1.0 - cosMin) * NextDouble());
        var sinTheta = Math.Sqrt(Math.Max(0.0, 1.0 - (cosTheta * cosTheta)));
        var phi = 2.0 * Math.PI * NextDouble();

        // Orthonormal basis around the axis. The helper must not be parallel to the axis, or the cross product
        // degenerates and the cone collapses to a line.
        var helper = Math.Abs(axis.Y) < 0.999 ? new double3(0, 1, 0) : new double3(1, 0, 0);
        var tangent = double3.Normalize(double3.Cross(helper, axis));
        var bitangent = double3.Cross(axis, tangent);

        var direction = (tangent * (sinTheta * Math.Cos(phi)))
            + (bitangent * (sinTheta * Math.Sin(phi)))
            + (axis * cosTheta);

        // Draw order is part of the deterministic sequence: keep it stable when editing.
        var speed = emitter.SpeedMin + ((emitter.SpeedMax - emitter.SpeedMin) * NextDouble());
        var lifetime = emitter.LifetimeMin + ((emitter.LifetimeMax - emitter.LifetimeMin) * NextDouble());
        if (!(lifetime > MinLifetime))
            lifetime = MinLifetime;

        var size = emitter.SizeMin + ((emitter.SizeMax - emitter.SizeMin) * (float)NextDouble());

        _positions[index] = emitter.Position;
        _velocities[index] = direction * speed;
        _ages[index] = 0;
        _lifetimes[index] = lifetime;
        _sizes[index] = size;
        _colors[index] = emitter.Color;
        _alive[index] = true;
        _aliveCount++;
    }

    // xorshift32 (Marsaglia): 32-bit state, no allocations, identical sequence for identical seeds on every
    // runtime. Zero state is a fixed point, which is why the constructor remaps a zero seed.
    private uint NextUInt()
    {
        var state = _rngState;
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        _rngState = state;
        return state;
    }

    /// <summary>Uniform double in [0, 1).</summary>
    private double NextDouble() => NextUInt() * (1.0 / 4294967296.0);
}
