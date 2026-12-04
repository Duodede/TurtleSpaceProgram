using Brutal.Numerics;

namespace ProjectTurtle.Render;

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

    public readonly float4x4 ViewProjection(float aspectRatio) => View() * Projection(aspectRatio);
}
