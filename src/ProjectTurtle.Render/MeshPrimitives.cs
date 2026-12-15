using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     Procedural primitives. Winding is counter-clockwise seen from outside; normals point outwards.
///     Kept deliberately plain: no tangents yet, because no normal mapping exists.
/// </summary>
public static class MeshPrimitives
{
    public static MeshData Cube(float size = 1.0f)
    {
        var h = size * 0.5f;
        var vertices = new MeshVertex[24];
        var indices = new uint[36];

        ReadOnlySpan<float3> normals =
        [
            new(0, 0, 1), new(0, 0, -1), new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0),
        ];

        var v = 0;
        for (var face = 0; face < 6; face++)
        {
            var n = normals[face];
            var tangent = MathF.Abs(n.Y) > 0.9f ? new float3(1, 0, 0) : new float3(0, 1, 0);
            var bitangent = float3.Cross(n, tangent);

            // Four corners of the face, in the local frame of its normal.
            ReadOnlySpan<float2> corners = [new(-1, -1), new(1, -1), new(1, 1), new(-1, 1)];
            for (var c = 0; c < 4; c++)
            {
                var p = (n * h) + (tangent * (corners[c].X * h)) + (bitangent * (corners[c].Y * h));

                vertices[v++] = new MeshVertex(
                    p,
                    n,
                    new float2((corners[c].X + 1) * 0.5f, (corners[c].Y + 1) * 0.5f),
                    // u runs along the face's own tangent and v along cross(normal, tangent).
                    new float4(tangent, 1)
                );
            }

            var baseIndex = (uint)(face * 4);
            var i = face * 6;
            indices[i + 0] = baseIndex + 0;
            indices[i + 1] = baseIndex + 1;
            indices[i + 2] = baseIndex + 2;
            indices[i + 3] = baseIndex + 0;
            indices[i + 4] = baseIndex + 2;
            indices[i + 5] = baseIndex + 3;
        }

        return new MeshData("cube", vertices, indices);
    }

    /// <summary>
    ///     Unit plume tube around +Y: y = 0 is the nozzle exit, y = 1 the far end. The plume shader ignores the
    ///     positions and rebuilds the surface from uv.x (axial 0..1) and uv.y (angle 0..1), so the mesh only has
    ///     to provide the topology and that parameterisation. Both sides are drawn (the shader renders with
    ///     culling off, which is what gives the plume volume when the near and far walls add up additively).
    /// </summary>
    public static MeshData Plume(int rings = 28, int segments = 28)
    {
        var vertices = new MeshVertex[(rings + 1) * (segments + 1)];
        var indices = new uint[rings * segments * 6];

        for (var ring = 0; ring <= rings; ring++)
        {
            var u = ring / (float)rings;
            for (var segment = 0; segment <= segments; segment++)
            {
                var v = segment / (float)segments;
                var angle = v * MathF.Tau;
                var radius = 0.35f + (0.65f * u);
                var radial = new float3(MathF.Cos(angle), 0, MathF.Sin(angle));

                vertices[(ring * (segments + 1)) + segment] = new MeshVertex(
                    (radial * radius) + new float3(0, u, 0),
                    float3.Normalize(radial + new float3(0, 0.2f, 0)),
                    new float2(u, v),
                    new float4(-MathF.Sin(angle), 0, MathF.Cos(angle), 1)
                );
            }
        }

        var index = 0;
        for (var ring = 0; ring < rings; ring++)
        for (var segment = 0; segment < segments; segment++)
        {
            var a = (uint)((ring * (segments + 1)) + segment);
            var b = a + 1;
            var c = (uint)(((ring + 1) * (segments + 1)) + segment);
            var d = c + 1;

            indices[index++] = a;
            indices[index++] = c;
            indices[index++] = b;
            indices[index++] = b;
            indices[index++] = c;
            indices[index++] = d;
        }

        return new MeshData("plume", vertices, indices);
    }

    public static MeshData Sphere(float radius = 0.5f, int segments = 32, int rings = 16)
    {
        var vertices = new MeshVertex[(segments + 1) * (rings + 1)];
        var indices = new uint[segments * rings * 6];

        var v = 0;
        for (var ring = 0; ring <= rings; ring++)
        {
            var theta = MathF.PI * ring / rings;
            var sinTheta = MathF.Sin(theta);
            var cosTheta = MathF.Cos(theta);

            for (var segment = 0; segment <= segments; segment++)
            {
                var phi = 2.0f * MathF.PI * segment / segments;
                var normal = new float3(sinTheta * MathF.Cos(phi), cosTheta, sinTheta * MathF.Sin(phi));

                // Tangent runs along the u direction (increasing phi); degenerate at the poles, where the
                // fragment shader's Gram-Schmidt pass cleans it up.
                var tangentDir = new float3(-MathF.Sin(phi), 0, MathF.Cos(phi));
                vertices[v++] = new MeshVertex(
                    normal * radius,
                    normal,
                    new float2((float)segment / segments, (float)ring / rings),
                    new float4(tangentDir, 1)
                );
            }
        }

        var i = 0;
        for (var ring = 0; ring < rings; ring++)
        {
            for (var segment = 0; segment < segments; segment++)
            {
                var current = (uint)((ring * (segments + 1)) + segment);
                var next = (uint)(((ring + 1) * (segments + 1)) + segment);

                // Counter-clockwise seen from outside, so back-face culling keeps the near surface.
                indices[i++] = current;
                indices[i++] = current + 1;
                indices[i++] = next;

                indices[i++] = current + 1;
                indices[i++] = next + 1;
                indices[i++] = next;
            }
        }

        return new MeshData("sphere", vertices, indices);
    }

    public static MeshData Plane(float size = 10.0f, int subdivisions = 4)
    {
        var vertices = new MeshVertex[(subdivisions + 1) * (subdivisions + 1)];
        var indices = new uint[subdivisions * subdivisions * 6];

        var v = 0;
        for (var z = 0; z <= subdivisions; z++)
        {
            for (var x = 0; x <= subdivisions; x++)
            {
                var fx = (float)x / subdivisions;
                var fz = (float)z / subdivisions;
                vertices[v++] = new MeshVertex(
                    new float3((fx - 0.5f) * size, 0, (fz - 0.5f) * size),
                    new float3(0, 1, 0),
                    // One texture tile per 4 metres, so large planes do not stretch their maps.
                    new float2(fx * size * 0.25f, fz * size * 0.25f),
                    // v runs along +Z, which is -cross(normal, tangent): hence the negative handedness.
                    new float4(1, 0, 0, -1)
                );
            }
        }

        var i = 0;
        for (var z = 0; z < subdivisions; z++)
        {
            for (var x = 0; x < subdivisions; x++)
            {
                var row = (uint)(z * (subdivisions + 1));
                indices[i++] = row + (uint)x;
                indices[i++] = row + (uint)x + (uint)(subdivisions + 1);
                indices[i++] = row + (uint)x + 1;

                indices[i++] = row + (uint)x + 1;
                indices[i++] = row + (uint)x + (uint)(subdivisions + 1);
                indices[i++] = row + (uint)x + (uint)(subdivisions + 1) + 1;
            }
        }

        return new MeshData("plane", vertices, indices);
    }
}