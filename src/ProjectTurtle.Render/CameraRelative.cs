using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     The single place where world space becomes render space.
///     <para>
///         World positions are absolute metres in <see cref="double3" /> because a solar system does not fit in a
///         float. GPUs take <see cref="float3" />, so everything handed to the renderer is first translated by the
///         frame's focus point and only then narrowed to float. Keeping both conversions in this file is what
///         makes the floating-origin scheme auditable; do not widen or narrow coordinates anywhere else.
///     </para>
/// </summary>
public static class CameraRelative
{
    /// <summary>Translates to focus-relative space, then narrows to float.</summary>
    public static float3 ToLocal(in double3 world, in double3 focus)
    {
        var local = world - focus;
        return new float3((float)local.X, (float)local.Y, (float)local.Z);
    }

    /// <summary>Batched form used by render extraction; <paramref name="destination" /> must be at least as long as the source.</summary>
    public static void ToLocal(ReadOnlySpan<double3> world, in double3 focus, Span<float3> destination)
    {
        if (destination.Length < world.Length)
            throw new ArgumentException($"Destination holds {destination.Length} items, source has {world.Length}", nameof(destination));

        for (var i = 0; i < world.Length; i++)
        {
            var local = world[i] - focus;
            destination[i] = new float3((float)local.X, (float)local.Y, (float)local.Z);
        }
    }
}
