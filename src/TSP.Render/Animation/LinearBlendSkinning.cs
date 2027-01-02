using Brutal.Numerics;

namespace TSP.Render.Animation;

/// <summary>One glTF skin: the joints array (node indices, in palette order) and their inverse bind matrices.</summary>
public sealed class SkinData
{
    public SkinData(string name, int[] jointNodeIndices, string[] jointNames, float4x4[] inverseBindMatrices)
    {
        if (jointNodeIndices.Length != inverseBindMatrices.Length)
            throw new ArgumentException(
                $"Skin '{name}' has {jointNodeIndices.Length} joints but {inverseBindMatrices.Length} inverse bind matrices"
            );

        Name = name;
        JointNodeIndices = jointNodeIndices;
        JointNames = jointNames;
        InverseBindMatrices = inverseBindMatrices;
    }

    public string Name { get; }

    /// <summary>glTF node index for each skin joint slot.</summary>
    public int[] JointNodeIndices { get; }

    public string[] JointNames { get; }

    public float4x4[] InverseBindMatrices { get; }

    public int JointCount => JointNodeIndices.Length;

    /// <summary>
    ///     Computes the joint palette in the asset's model space: palette[j] = inverseBindMatrix[j] * globalMatrix[joint].
    ///     Row-vector convention, matching the glTF definition (B * M) transposed.
    /// </summary>
    public void ComputeJointPalette(ReadOnlySpan<float4x4> globalMatrices, Span<float4x4> palette)
    {
        int count = Math.Min(JointNodeIndices.Length, palette.Length);
        for (int j = 0; j < count; j++)
        {
            int node = JointNodeIndices[j];
            if (node < 0 || node >= globalMatrices.Length)
            {
                palette[j] = float4x4.Identity;
                continue;
            }

            palette[j] = InverseBindMatrices[j] * globalMatrices[node];
        }
    }
}

/// <summary>Per-vertex skinning attributes of one primitive (JOINTS_0 / WEIGHTS_0), 4 influences per vertex.</summary>
public sealed class SkinnedWeights
{
    public SkinnedWeights(int vertexCount, ushort[] joints, float[] weights)
    {
        if (joints.Length != vertexCount * 4 || weights.Length != vertexCount * 4)
            throw new ArgumentException("SkinnedWeights expects 4 joints and 4 weights per vertex");

        VertexCount = vertexCount;
        Joints = joints;
        Weights = weights;
    }

    public int VertexCount { get; }

    /// <summary>4 joint slots (into the primitive's skin joints array) per vertex.</summary>
    public ushort[] Joints { get; }

    /// <summary>4 normalized weights per vertex.</summary>
    public float[] Weights { get; }

    /// <summary>Largest joint slot referenced, used by the importer to validate against skin.joints.Length.</summary>
    public int MaxJointIndex()
    {
        int max = -1;
        for (int i = 0; i < Joints.Length; i++)
            max = Math.Max(max, Joints[i]);
        return max;
    }
}

/// <summary>
///     CPU linear blend skinning (LBS). Transforms rest-pose vertices by a weighted sum of up to four joint
///     matrices; the deformed vertices are written into the caller's reused buffer and uploaded to a dynamic
///     vertex buffer by the renderer, so every existing pass draws the posed mesh with no pipeline changes.
/// </summary>
public static class LinearBlendSkinning
{
    /// <summary>Vertices whose first influence is at least this weight bypass blending (rigid helmet/armour shells).</summary>
    public const float RigidWeightThreshold = 0.9995f;

    /// <summary>
    ///     Deforms <paramref name="source" /> (rest-pose vertices) into <paramref name="destination" />. UV, color and
    ///     material data are copied unchanged; position, normal, tangent and LocalPosition are skinned. Output is
    ///     written to <paramref name="destination" /> which must be at least as long as <paramref name="source" />.
    /// </summary>
    public static void Deform(
        ReadOnlySpan<MeshVertex> source,
        Span<MeshVertex> destination,
        SkinnedWeights weights,
        ReadOnlySpan<float4x4> jointPalette
    )
    {
        int count = Math.Min(source.Length, Math.Min(destination.Length, weights.VertexCount));
        ushort[] joints = weights.Joints;
        float[] blend = weights.Weights;
        int paletteLength = jointPalette.Length;

        for (int i = 0; i < count; i++)
        {
            ref readonly MeshVertex src = ref source[i];
            ref MeshVertex dst = ref destination[i];

            int b = i * 4;
            int j0 = joints[b];
            float w0 = blend[b];

            dst = src;

            if (j0 >= paletteLength)
            {
                // Invalid joint slot: leave the rest vertex untouched rather than reading out of bounds.
                continue;
            }

            if (w0 >= RigidWeightThreshold)
            {
                ApplySingle(in jointPalette[j0], in src, ref dst, out float3 position);
                dst.Position = position;
                dst.LocalPosition = position;
                continue;
            }

            float w1 = blend[b + 1];
            float w2 = blend[b + 2];
            float w3 = blend[b + 3];
            int j1 = joints[b + 1];
            int j2 = joints[b + 2];
            int j3 = joints[b + 3];
            if (j1 >= paletteLength) j1 = j0;
            if (j2 >= paletteLength) j2 = j0;
            if (j3 >= paletteLength) j3 = j0;

            float4x4 m = BlendMatrix(in jointPalette[j0], w0, in jointPalette[j1], w1, in jointPalette[j2], w2, in jointPalette[j3], w3);
            float3 p = TransformPoint(in m, in src.Position);
            float3 n = Normalize(TransformDirection(in m, in src.Normal), new float3(0f, 1f, 0f));
            float3 t = TransformDirection(in m, new float3(src.Tangent.X, src.Tangent.Y, src.Tangent.Z));
            float dot = (n.X * t.X) + (n.Y * t.Y) + (n.Z * t.Z);
            t = new float3(t.X - (n.X * dot), t.Y - (n.Y * dot), t.Z - (n.Z * dot));
            float lenSquared = (t.X * t.X) + (t.Y * t.Y) + (t.Z * t.Z);
            if (lenSquared < 1e-12f)
            {
                float3 axis = MathF.Abs(n.Y) < 0.9f ? new float3(0f, 1f, 0f) : new float3(1f, 0f, 0f);
                t = Cross(axis, n);
                lenSquared = (t.X * t.X) + (t.Y * t.Y) + (t.Z * t.Z);
            }

            float inv = lenSquared > 1e-20f ? 1f / MathF.Sqrt(lenSquared) : 0f;
            dst.Position = p;
            dst.LocalPosition = p;
            dst.Normal = n;
            dst.Tangent = new float4(t.X * inv, t.Y * inv, t.Z * inv, src.Tangent.W);
        }
    }

    private static void ApplySingle(in float4x4 m, ref readonly MeshVertex src, ref MeshVertex dst, out float3 position)
    {
        position = TransformPoint(in m, in src.Position);
        float3 n = Normalize(TransformDirection(in m, in src.Normal), new float3(0f, 1f, 0f));
        float3 t = TransformDirection(in m, new float3(src.Tangent.X, src.Tangent.Y, src.Tangent.Z));
        float dot = (n.X * t.X) + (n.Y * t.Y) + (n.Z * t.Z);
        t = new float3(t.X - (n.X * dot), t.Y - (n.Y * dot), t.Z - (n.Z * dot));
        float lenSquared = (t.X * t.X) + (t.Y * t.Y) + (t.Z * t.Z);
        if (lenSquared < 1e-12f)
        {
            float3 axis = MathF.Abs(n.Y) < 0.9f ? new float3(0f, 1f, 0f) : new float3(1f, 0f, 0f);
            t = Cross(axis, n);
            lenSquared = (t.X * t.X) + (t.Y * t.Y) + (t.Z * t.Z);
        }

        float inv = lenSquared > 1e-20f ? 1f / MathF.Sqrt(lenSquared) : 0f;
        dst.Normal = n;
        dst.Tangent = new float4(t.X * inv, t.Y * inv, t.Z * inv, src.Tangent.W);
    }

    private static float4x4 BlendMatrix(
        in float4x4 a, float wa,
        in float4x4 b, float wb,
        in float4x4 c, float wc,
        in float4x4 d, float wd
    )
    {
        return new float4x4(
            (a.X.X * wa) + (b.X.X * wb) + (c.X.X * wc) + (d.X.X * wd),
            (a.X.Y * wa) + (b.X.Y * wb) + (c.X.Y * wc) + (d.X.Y * wd),
            (a.X.Z * wa) + (b.X.Z * wb) + (c.X.Z * wc) + (d.X.Z * wd),
            (a.X.W * wa) + (b.X.W * wb) + (c.X.W * wc) + (d.X.W * wd),
            (a.Y.X * wa) + (b.Y.X * wb) + (c.Y.X * wc) + (d.Y.X * wd),
            (a.Y.Y * wa) + (b.Y.Y * wb) + (c.Y.Y * wc) + (d.Y.Y * wd),
            (a.Y.Z * wa) + (b.Y.Z * wb) + (c.Y.Z * wc) + (d.Y.Z * wd),
            (a.Y.W * wa) + (b.Y.W * wb) + (c.Y.W * wc) + (d.Y.W * wd),
            (a.Z.X * wa) + (b.Z.X * wb) + (c.Z.X * wc) + (d.Z.X * wd),
            (a.Z.Y * wa) + (b.Z.Y * wb) + (c.Z.Y * wc) + (d.Z.Y * wd),
            (a.Z.Z * wa) + (b.Z.Z * wb) + (c.Z.Z * wc) + (d.Z.Z * wd),
            (a.Z.W * wa) + (b.Z.W * wb) + (c.Z.W * wc) + (d.Z.W * wd),
            (a.W.X * wa) + (b.W.X * wb) + (c.W.X * wc) + (d.W.X * wd),
            (a.W.Y * wa) + (b.W.Y * wb) + (c.W.Y * wc) + (d.W.Y * wd),
            (a.W.Z * wa) + (b.W.Z * wb) + (c.W.Z * wc) + (d.W.Z * wd),
            (a.W.W * wa) + (b.W.W * wb) + (c.W.W * wc) + (d.W.W * wd)
        );
    }

    /// <summary>Row-vector affine point transform: p * M (translation in the fourth row).</summary>
    public static float3 TransformPoint(in float4x4 m, in float3 p) => new(
        (p.X * m.X.X) + (p.Y * m.Y.X) + (p.Z * m.Z.X) + m.W.X,
        (p.X * m.X.Y) + (p.Y * m.Y.Y) + (p.Z * m.Z.Y) + m.W.Y,
        (p.X * m.X.Z) + (p.Y * m.Y.Z) + (p.Z * m.Z.Z) + m.W.Z
    );

    /// <summary>Row-vector direction transform: d * M (no translation).</summary>
    public static float3 TransformDirection(in float4x4 m, in float3 d) => new(
        (d.X * m.X.X) + (d.Y * m.Y.X) + (d.Z * m.Z.X),
        (d.X * m.X.Y) + (d.Y * m.Y.Y) + (d.Z * m.Z.Y),
        (d.X * m.X.Z) + (d.Y * m.Y.Z) + (d.Z * m.Z.Z)
    );

    private static float3 Normalize(float3 v, float3 fallback)
    {
        float lengthSquared = (v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z);
        return lengthSquared > 1e-20f ? v / MathF.Sqrt(lengthSquared) : fallback;
    }

    private static float3 Cross(float3 a, float3 b) =>
        new((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));
}
