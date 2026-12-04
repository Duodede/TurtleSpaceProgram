using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     Face conventions for the point light's omnidirectional shadow map.
///     <para>
///         The renderer rasterises six faces into six array layers with <see cref="BuildMatrices" />; the
///         fragment shader picks a layer and a face-local uv with the mirrored table in
///         <see cref="ShaderSources" />. <see cref="FaceUv" /> is that same table in C#, so the smoke tests can
///         prove the render side and the sample side agree instead of trusting two hand-written copies.
///     </para>
///     <para>
///         The projection deliberately does not flip Y the way the camera does: a shadow face is not shown on
///         screen, and the standard cubemap formulas assume the face image is stored with its first row at the
///         bottom of the GL-style face. Flipping Y here mirrors every lookup vertically.
///     </para>
/// </summary>
public static class PointShadow
{
    public const int FaceCount = 6;

    /// <summary>Face order: +X, -X, +Y, -Y, +Z, -Z, with the up vectors of the cubemap convention.</summary>
    private static readonly (float3 Direction, float3 Up)[] FaceDirections =
    [
        (new float3(1, 0, 0), new float3(0, -1, 0)),
        (new float3(-1, 0, 0), new float3(0, -1, 0)),
        (new float3(0, 1, 0), new float3(0, 0, 1)),
        (new float3(0, -1, 0), new float3(0, 0, -1)),
        (new float3(0, 0, 1), new float3(0, -1, 0)),
        (new float3(0, 0, -1), new float3(0, -1, 0)),
    ];

    /// <summary>Builds the six 90-degree view-projections used to render a point light's shadow faces.</summary>
    public static void BuildMatrices(float3 position, float nearPlane, float farPlane, Span<float4x4> matrices)
    {
        if (matrices.Length < FaceCount)
            throw new ArgumentException($"needs {FaceCount} matrices, got {matrices.Length}", nameof(matrices));

        for (var face = 0; face < FaceCount; face++)
        {
            var (direction, up) = FaceDirections[face];
            var view = float4x4.CreateLookTo(position, direction, up);

            // 90 degrees: the near-plane extent is two near distances on both axes.
            var projection = float4x4.CreatePerspective(
                nearPlane * 2.0f,
                nearPlane * 2.0f,
                nearPlane,
                farPlane
            );

            matrices[face] = view * projection;
        }
    }

    /// <summary>
    ///     Layer and face-local uv for a direction from the light; mirrors <c>CubeFace</c> in the GLSL. The
    ///     input does not have to be normalised and zero-length input is undefined.
    /// </summary>
    public static void FaceUv(float3 direction, out int layer, out float2 uv)
    {
        var absolute = new float3(MathF.Abs(direction.X), MathF.Abs(direction.Y), MathF.Abs(direction.Z));

        float2 faceUv;
        if (absolute.X >= absolute.Y && absolute.X >= absolute.Z)
        {
            layer = direction.X > 0 ? 0 : 1;
            faceUv = new float2(direction.X > 0 ? -direction.Z : direction.Z, -direction.Y) / absolute.X;
        }
        else if (absolute.Y >= absolute.Z)
        {
            layer = direction.Y > 0 ? 2 : 3;
            faceUv = new float2(direction.X, direction.Y > 0 ? direction.Z : -direction.Z) / absolute.Y;
        }
        else
        {
            layer = direction.Z > 0 ? 4 : 5;
            faceUv = new float2(direction.Z > 0 ? direction.X : -direction.X, -direction.Y) / absolute.Z;
        }

        uv = (faceUv * 0.5f) + new float2(0.5f, 0.5f);
    }
}
