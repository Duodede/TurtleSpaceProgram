using Brutal.Numerics;

namespace ProjectTurtle.Sim;

/// <summary>
///     Minimal simulation world: structure-of-arrays storage, semi-implicit Euler under point gravity.
///     All storage is allocated in the constructor; <see cref="Step" /> performs no allocations.
///     <para>
///         Slots are stable: a handle keeps pointing at the same slot for the entity's lifetime, despawned slots
///         are recycled through a free list, and every recycle advances the slot generation so stale handles fail
///         <see cref="IsAlive" />. Dead slots can therefore sit inside the position span; callers must test
///         <see cref="IsAliveAt" /> before reading them.
///     </para>
/// </summary>
public sealed class SimWorld
{
    /// <summary>Earth's standard gravitational parameter, m^3/s^2.</summary>
    public const double Mu = 3.986004418e14;

    private readonly bool[] _alive;
    private readonly int[] _freeSlots;
    private readonly uint[] _generations;
    private readonly double3[] _positions;
    private readonly double3[] _velocities;
    private int _freeSlotCount;
    private int _slotCount;

    public SimWorld(int capacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be positive");

        _positions = new double3[capacity];
        _velocities = new double3[capacity];
        _generations = new uint[capacity];
        _alive = new bool[capacity];
        _freeSlots = new int[capacity];
    }

    public int Capacity => _positions.Length;

    /// <summary>Slots in use, including dead slots waiting to be recycled. Always a prefix of the arrays.</summary>
    public int SlotCount => _slotCount;

    public ReadOnlySpan<double3> Positions => _positions.AsSpan(0, _slotCount);

    public ReadOnlySpan<double3> Velocities => _velocities.AsSpan(0, _slotCount);

    /// <summary>Point render extraction recentres on: the first live entity, or the origin.</summary>
    public double3 Focus
    {
        get
        {
            for (var i = 0; i < _slotCount; i++)
                if (_alive[i])
                    return _positions[i];

            return default;
        }
    }

    public EntityId Spawn(in double3 position, in double3 velocity)
    {
        int index;
        if (_freeSlotCount > 0)
        {
            index = _freeSlots[--_freeSlotCount];
        }
        else
        {
            if (_slotCount >= Capacity)
                throw new InvalidOperationException($"SimWorld is full (capacity {Capacity})");

            index = _slotCount++;
        }

        _positions[index] = position;
        _velocities[index] = velocity;
        _alive[index] = true;
        _generations[index]++;

        return new EntityId(index, _generations[index]);
    }

    public bool IsAliveAt(int slot) => slot >= 0 && slot < _slotCount && _alive[slot];

    public bool IsAlive(EntityId id) =>
        !id.IsNone && id.Index < _slotCount && _alive[id.Index] && _generations[id.Index] == id.Generation;

    public double3 PositionOf(EntityId id)
    {
        if (!IsAlive(id))
            throw new ArgumentException($"Dangling entity handle {id}", nameof(id));

        return _positions[id.Index];
    }

    /// <summary>Advances the world by exactly <paramref name="dt" /> seconds.</summary>
    public void Step(double dt)
    {
        if (dt <= 0)
            throw new ArgumentOutOfRangeException(nameof(dt), dt, "Step must be positive");

        for (var i = 0; i < _slotCount; i++)
        {
            if (!_alive[i])
                continue;

            var r = _positions[i];

            // Acceleration towards the central body: a = -mu * r / |r|^3.
            var r2 = (r.X * r.X) + (r.Y * r.Y) + (r.Z * r.Z);
            var rLength = Math.Sqrt(r2);

            // Inside the body, or a degenerate orbit: hold position instead of producing NaN.
            if (rLength < 1.0)
                continue;

            var accel = r * (-Mu / (r2 * rLength));
            var velocity = _velocities[i] + (accel * dt);
            _velocities[i] = velocity;
            _positions[i] = r + (velocity * dt);
        }
    }

    /// <summary>Frees the slot and advances its generation, which invalidates every handle to it.</summary>
    public void Despawn(EntityId id)
    {
        if (!IsAlive(id))
            return;

        _alive[id.Index] = false;
        _generations[id.Index]++;
        _freeSlots[_freeSlotCount++] = id.Index;
    }
}
