using Brutal.Numerics;

namespace TSP.Render;

/// <summary>
///     Right-handed perspective camera. Returns row-vector matrices (p * M), matching Brutal.Numerics;
///     the GLSL side multiplies as M * p, which is the same operation.
/// </summary>
public struct Camera
{
    public float3 Position;

    public float3 Target;

    public float3 Up;

    /// <summary>Vertical field of view in radians.</summary>
    public float FieldOfView;

    public float Near;

    public float Far;

    public static Camera LookAt(float3 position, float3 target, float fieldOfView = 1.0f) => new()
    {
        Position = position,
        Target = target,
        Up = new float3(0, 1, 0),
        FieldOfView = fieldOfView,
        Near = 0.1f,
        Far = 500.0f,
    };

    public readonly float4x4 View() =>
        float4x4.CreateLookTo(Position, float3.Normalize(Target - Position), Up);

    public readonly float4x4 Projection(float aspectRatio)
    {
        // Brutal.Numerics takes the near-plane width and height, not the fov and aspect.
        var height = 2.0f * MathF.Tan(FieldOfView * 0.5f) * Near;
        var width = height * aspectRatio;

        var projection = float4x4.CreatePerspective(width, height, Near, Far);

        // Vulkan's clip space has Y pointing down; the matrices above assume Y up.
        projection.Y.Y = -projection.Y.Y;
        return projection;
    }

    /// <summary>
    ///     Reversed-Z variant of <see cref="Projection" /> (near maps to 1, far to 0), used by the main scene.
    ///     With a standard depth buffer the precision at distance z in front of a small near plane degrades as
    ///     z²·2⁻²³/near: at 1000 km altitude with near = 0.24 m a terrain fragment's depth step is hundreds of
    ///     kilometres, so every patch and back face z-fights and the surface flickers. Reversed-Z spends the float
    ///     mantissa on the near range and gives a roughly constant relative error of z·2⁻²³ (order metres at
    ///     planetary distances). The mirror and probe cameras keep the standard projection because they render
    ///     into their own targets.
    /// </summary>
    public readonly float4x4 ProjectionReversed(float aspectRatio)
    {
        var tanHalf = MathF.Tan(FieldOfView * 0.5f);
        var xScale = 1.0f / (tanHalf * aspectRatio);
        // Vulkan's clip space has Y pointing down; negate the Y scale rather than flipping the row after.
        var yScale = -1.0f / tanHalf;

        // z_ndc = (near / (far - near)) * (far / z + 1) on a row-vector p * M with w_clip = -z_view
        // (view space looks down -Z). near -> 1, far -> 0.
        var range = Near / (Far - Near);
        var zOffset = range * Far;

        return new float4x4(
            xScale, 0, 0, 0,
            0, yScale, 0, 0,
            0, 0, range, -1,
            0, 0, zOffset, 0
        );
    }

    public readonly float4x4 ViewProjection(float aspectRatio) => View() * Projection(aspectRatio);

    public readonly float4x4 ViewProjectionReversed(float aspectRatio) => View() * ProjectionReversed(aspectRatio);
}
