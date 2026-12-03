using System.Diagnostics.CodeAnalysis;

namespace ProjectTurtle.Sim;

/// <summary>
///     Handle to a simulation entity. The generation guards against dangling handles after a slot is reused.
/// </summary>
public readonly struct EntityId(int index, uint generation) : IEquatable<EntityId>
{
    public int Index { get; } = index;

    public uint Generation { get; } = generation;

    public static EntityId None => new(-1, 0);

    public bool IsNone => Index < 0;

    public bool Equals(EntityId other) => Index == other.Index && Generation == other.Generation;

    public override bool Equals([NotNullWhen(true)] object? obj) => obj is EntityId other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Index, Generation);

    public static bool operator ==(EntityId left, EntityId right) => left.Equals(right);

    public static bool operator !=(EntityId left, EntityId right) => !left.Equals(right);

    public override string ToString() => $"EntityId({Index}:{Generation})";
}
