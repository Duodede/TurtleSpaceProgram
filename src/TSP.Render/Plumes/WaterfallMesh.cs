using Brutal.Numerics;

namespace TSP.Render;

/// <summary>
///     The mesh every Waterfall dynamic-cylinder effect shares. It is the procedural stand-in for Waterfall's
///     <c>Waterfall/FX/fx-cylinder</c> model: an open cylinder with radius 1 and length 1, origin at the nozzle
///     plane, spanning local -Y down to y = -1 (the mod rotates the mesh -90 degrees about X so that local -Y maps
///     to the downstream +Z of the template's thrust transform; here the vertex shader applies the axis mapping
///     directly). The radius is one because Waterfall's scaleOffsets are authored against a unit-radius cylinder:
///     kerolox-lower-1's `plume` at scale x 0.21 with ROEngines' RD-107 scale 1.285 gives the 0.27 m RD-107 exit
///     radius.
///     <list type="bullet">
///         <item>uv.x runs around the circumference (0 at the +X seam, increasing with the angle),</item>
///         <item>uv.y runs along the axis and is 1 at the nozzle (y = 0) and 0 at the tail (y = -1), matching the
///             V direction of the original model that the Additive (Dynamic) shader's falloff and tint use,</item>
///         <item>the normal is the outward radial direction,</item>
///         <item>the tangent runs along increasing uv.x with the bitangent facing +Y (w = -1).</item>
///     </list>
///     Triangles are counter-clockwise seen from outside, matching the project-wide <c>FrontFace = CounterClockwise</c>
///     convention. There are no end caps: the plume pipeline rasterises both faces like Waterfall's <c>Cull OFF</c>.
/// </summary>
public static class WaterfallMesh
{
    /// <summary>Name stored in the generated <see cref="MeshData" />.</summary>
    public const string MeshName = "waterfall-plume";

    /// <summary>Radius of the unit cylinder in mesh-local units (Waterfall's fx-cylinder radius).</summary>
    public const float Radius = 1.0f;

    /// <summary>Length of the unit cylinder along local -Y in mesh-local units.</summary>
    public const float Length = 1.0f;

    /// <summary>
    ///     Builds the unit cylinder. With the defaults (32 segments, 12 rings) this is 429 vertices and 768
    ///     triangles: <c>(segments + 1) * (rings + 1)</c> vertices because the circumference wraps onto itself
    ///     with a duplicated seam column (uv.x = 0 on the first, 1 on the last), and
    ///     <c>segments * rings * 2</c> triangles. The duplicate is what keeps the seam quad's u span at 1/segments
    ///     instead of interpolating from (segments - 1)/segments back to 0 — a shared seam vertex smeared the whole
    ///     noise texture into a bright radial streak along one generator of the plume.
    /// </summary>
    public static MeshData Create(int segments = 32, int rings = 12)
    {
        if (segments < 3)
            throw new ArgumentOutOfRangeException(nameof(segments), segments, "At least three segments are needed to close the circumference.");

        if (rings < 1)
            throw new ArgumentOutOfRangeException(nameof(rings), rings, "At least one ring is needed to span the axis.");

        // Each ring stores `segments + 1` vertices: segment `segments` repeats segment 0's position / normal /
        // tangent with uv.x = 1, so every quad interpolates u over 1/segments (see the type comment).
        var vertices = new MeshVertex[(rings + 1) * (segments + 1)];
        var indices = new uint[rings * segments * 6];

        for (var ring = 0; ring <= rings; ring++)
        {
            var along = ring / (float)rings;             // 0 at the nozzle, 1 at the tail
            var y = -along * Length;                     // local -Y is downstream
            var v = 1.0f - along;                        // uv.y = 1 at the nozzle

            for (var segment = 0; segment <= segments; segment++)
            {
                var u = segment / (float)segments;
                var angle = u * MathF.Tau;
                var sin = MathF.Sin(angle);
                var cos = MathF.Cos(angle);
                var radial = new float3(cos, 0.0f, sin);

                vertices[(ring * (segments + 1)) + segment] = new MeshVertex(
                    new float3(cos * Radius, y, sin * Radius),
                    radial,
                    new float2(u, v),
                    // d(position)/d(uv.x) is the circumferential tangent; +v runs towards the nozzle (+Y), which
                    // is -cross(normal, tangent), hence the negative handedness.
                    new float4(-sin, 0.0f, cos, -1.0f)
                );
            }
        }

        var index = 0;
        for (var ring = 0; ring < rings; ring++)
        {
            var near = ring * (segments + 1);
            var far = (ring + 1) * (segments + 1);

            for (var segment = 0; segment < segments; segment++)
            {
                var next = segment + 1;
                var a = (uint)(near + segment);
                var b = (uint)(near + next);
                var c = (uint)(far + segment);
                var d = (uint)(far + next);

                // Counter-clockwise seen from outside (the outward normal of each triangle agrees with the
                // radial vertex normal).
                indices[index++] = a;
                indices[index++] = b;
                indices[index++] = c;
                indices[index++] = b;
                indices[index++] = d;
                indices[index++] = c;
            }
        }

        return new MeshData(MeshName, vertices, indices);
    }
}