using System;
using Brutal.Numerics;

namespace TSP.Render;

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

    /// <summary>
    ///     Translates to focus-relative space and rotates the frame around +Y by <c>-frameRotation</c>, then
    ///     narrows to float. Flight rendering near a rotating body uses the body-fixed frame as render space:
    ///     with the camera standing still on the ground, every world-space input is then constant in double, so
    ///     the float model/view matrices no longer re-round every frame as the planet spins (that rounding
    ///     used to shift terrain and vessel meshes by a fraction of a millimetre per frame, which the high-
    ///     frequency ground detail textures amplified into visible shimmer).
    /// </summary>
    public static float3 ToLocal(in double3 world, in double3 focus, double frameRotation)
    {
        var local = ToLocalDouble(world, focus, frameRotation);
        return new float3((float)local.X, (float)local.Y, (float)local.Z);
    }

    /// <summary>Same as <see cref="ToLocal(in double3, in double3, double)" /> but stays in double (callers add a body-fixed offset before narrowing).</summary>
    public static double3 ToLocalDouble(in double3 world, in double3 focus, double frameRotation)
    {
        var local = world - focus;
        if (frameRotation == 0.0)
            return local;

        // Inverse of the body-to-world Ry(+angle): world x' = c x + s z, z' = -s x + c z
        // => body x = c x' - s z', z = s x' + c z'.
        var c = Math.Cos(frameRotation);
        var s = Math.Sin(frameRotation);
        return new double3(c * local.X - s * local.Z, local.Y, s * local.X + c * local.Z);
    }

    /// <summary>Rotates a world-space direction into the render frame (no translation; centre of mass is irrelevant for axes).</summary>
    public static float3 DirectionToLocal(in double3 direction, double frameRotation)
    {
        if (frameRotation == 0.0)
            return new float3((float)direction.X, (float)direction.Y, (float)direction.Z);

        var c = Math.Cos(frameRotation);
        var s = Math.Sin(frameRotation);
        return new float3(
            (float)(c * direction.X - s * direction.Z),
            (float)direction.Y,
            (float)(s * direction.X + c * direction.Z));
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
