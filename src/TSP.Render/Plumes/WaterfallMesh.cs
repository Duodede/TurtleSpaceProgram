using Brutal.Numerics;

namespace TSP.Render;

/// <summary>
///     The single mesh every Waterfall plume layer shares: an open cone (no caps) around local +Y, with y in
///     [0, 1], radius 1 at every ring and the seam vertices shared rather than duplicated. The shader rebuilds the
///     actual surface from this unit cone by scaling the radius with the expansion curve, so the mesh only has to
///     provide the topology and the parameterisation:
///     <list type="bullet">
///         <item>uv.x runs around the circumference (0 at the +X seam, increasing with the angle),</item>
///         <item>uv.y runs along the axis (0 at the exit plane, 1 at the tail),</item>
///         <item>the normal is the outward radial direction,</item>
///         <item>the tangent runs along increasing uv.x with the bitangent facing +Y (w = -1).</item>
///     </list>
///     Triangles are counter-clockwise seen from outside, matching the project-wide <c>FrontFace = CounterClockwise</c>
///     convention, and there are no end caps because the plume pipeline rasterises both faces: a view ray always
///     crosses the near wall and the far wall, and the fragment stage halves the emission to account for it (see
///     <c>WaterfallShellGain</c>). Closing the volume with caps would add a third shell on the axis instead.
/// </summary>
public static class WaterfallMesh
{
    /// <summary>Name stored in the generated <see cref="MeshData" />.</summary>
    public const string MeshName = "waterfall-plume";

    /// <summary>
    ///     Builds the unit cone. With the defaults (32 segments, 12 rings) this is 416 vertices and 768 triangles:
    ///     <c>segments * (rings + 1)</c> vertices because the circumference wraps onto itself, and
    ///     <c>segments * rings * 2</c> triangles.
    /// </summary>
    public static MeshData Create(int segments = 32, int rings = 12)
    {
        if (segments < 3)
            throw new ArgumentOutOfRangeException(nameof(segments), segments, "At least three segments are needed to close the circumference.");

        if (rings < 1)
            throw new ArgumentOutOfRangeException(nameof(rings), rings, "At least one ring is needed to span the axis.");

        // The seam vertex is shared: segment `segments` is the same vertex as segment 0, so each ring stores
        // `segments` unique vertices and the index buffer wraps with modulo. That keeps the topology at the plan's
        // 416 vertices instead of duplicating a seam column.
        var vertices = new MeshVertex[(rings + 1) * segments];
        var indices = new uint[rings * segments * 6];

        for (var ring = 0; ring <= rings; ring++)
        {
            var y = ring / (float)rings;

            for (var segment = 0; segment < segments; segment++)
            {
                var u = segment / (float)segments;
                var angle = u * MathF.Tau;
                var sin = MathF.Sin(angle);
                var cos = MathF.Cos(angle);
                var radial = new float3(cos, 0.0f, sin);

                vertices[(ring * segments) + segment] = new MeshVertex(
                    radial + new float3(0.0f, y, 0.0f),
                    radial,
                    new float2(u, y),
                    // d(position)/d(uv.x) is the circumferential tangent; +v runs along +Y, which is
                    // -cross(normal, tangent), hence the negative handedness.
                    new float4(-sin, 0.0f, cos, -1.0f)
                );
            }
        }

        var index = 0;
        for (var ring = 0; ring < rings; ring++)
        {
            var lower = ring * segments;
            var upper = (ring + 1) * segments;

            for (var segment = 0; segment < segments; segment++)
            {
                var next = (segment + 1) % segments;
                var a = (uint)(lower + segment);
                var b = (uint)(lower + next);
                var c = (uint)(upper + segment);
                var d = (uint)(upper + next);

                // Counter-clockwise seen from outside, so back-face culling keeps the far shell.
                indices[index++] = a;
                indices[index++] = c;
                indices[index++] = b;
                indices[index++] = b;
                indices[index++] = c;
                indices[index++] = d;
            }
        }

        return new MeshData(MeshName, vertices, indices);
    }
}
