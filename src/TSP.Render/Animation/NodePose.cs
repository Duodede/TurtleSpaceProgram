using Brutal.Numerics;

namespace TSP.Render.Animation;

/// <summary>Local TRS of one node: the three values a glTF node animation channel can drive.</summary>
public struct NodePose
{
    public float3 Translation;

    public floatQuat Rotation;

    public float3 Scale;

    public static NodePose Identity => new()
    {
        Translation = default,
        Rotation = new floatQuat(0f, 0f, 0f, 1f),
        Scale = new float3(1f, 1f, 1f),
    };
}

/// <summary>
///     Flat node hierarchy of a rigged glTF document: names, parent indices (root = -1), rest TRS and a
///     parent-before-child evaluation order. Blender exports nodes in arbitrary order (a child can sit at index 0
///     while its parent is at index 10), so global transforms must be composed in <see cref="TopologicalOrder" />,
///     never in the raw node index order.
/// </summary>
public sealed class NodeHierarchy
{
    private readonly Dictionary<string, int> _byName = new(StringComparer.Ordinal);

    public NodeHierarchy(string[] names, int[] parents, NodePose[] restPose)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(parents);
        ArgumentNullException.ThrowIfNull(restPose);

        if (names.Length != parents.Length || names.Length != restPose.Length)
            throw new ArgumentException("NodeHierarchy arrays must have the same length");

        Names = names;
        Parents = parents;
        RestPose = restPose;
        TopologicalOrder = BuildTopologicalOrder(parents);

        for (int i = 0; i < names.Length; i++)
        {
            if (!string.IsNullOrEmpty(names[i]))
                _byName.TryAdd(names[i], i);
        }

        // Rest global transforms are used by the in-place root motion lock to rotate the root offset into the
        // parent's frame. They never change after construction (the rest pose is baked into the bind pose).
        RestGlobalMatrices = new float4x4[names.Length];
        var local = new float4x4[names.Length];
        ComputeLocalMatrices(restPose, local);
        ComputeGlobalMatrices(local, RestGlobalMatrices);
    }

    public int Count => Names.Length;

    public string[] Names { get; }

    public int[] Parents { get; }

    public NodePose[] RestPose { get; }

    /// <summary>Node indices ordered so that every parent appears before its children.</summary>
    public int[] TopologicalOrder { get; }

    /// <summary>Rest pose global transforms (row-vector convention), computed once in the constructor.</summary>
    public float4x4[] RestGlobalMatrices { get; }

    /// <summary>Case-sensitive node lookup by name; returns -1 when the name is absent.</summary>
    public int Find(string name) => _byName.TryGetValue(name, out int index) ? index : -1;

    /// <summary>Row-vector local matrix: scale first, then rotate, then translate (matches GltfImporter.NodeTransform).</summary>
    public static float4x4 LocalMatrix(in NodePose pose) =>
        float4x4.CreateScale(pose.Scale)
        * float4x4.CreateFromQuaternion(pose.Rotation)
        * float4x4.CreateTranslation(pose.Translation);

    public void ComputeLocalMatrices(ReadOnlySpan<NodePose> poses, Span<float4x4> local)
    {
        int n = Math.Min(poses.Length, Math.Min(local.Length, Names.Length));
        for (int i = 0; i < n; i++)
            local[i] = LocalMatrix(poses[i]);
    }

    /// <summary>Composes global matrices in topological order: global = local * global[parent].</summary>
    public void ComputeGlobalMatrices(ReadOnlySpan<float4x4> local, Span<float4x4> global)
    {
        int[] order = TopologicalOrder;
        int[] parents = Parents;
        for (int k = 0; k < order.Length; k++)
        {
            int node = order[k];
            int parent = parents[node];
            global[node] = parent >= 0 ? local[node] * global[parent] : local[node];
        }
    }

    private static int[] BuildTopologicalOrder(int[] parents)
    {
        int n = parents.Length;
        var childCount = new int[n];
        for (int i = 0; i < n; i++)
        {
            int p = parents[i];
            if (p >= 0)
            {
                if (p >= n)
                    throw new InvalidOperationException($"Node {i} has parent {p}, outside 0..{n - 1}");
                childCount[p]++;
            }
        }

        var offsets = new int[n + 1];
        for (int i = 0; i < n; i++)
            offsets[i + 1] = offsets[i] + childCount[i];

        var children = new int[offsets[n]];
        var cursor = (int[])offsets.Clone();
        for (int i = 0; i < n; i++)
        {
            int p = parents[i];
            if (p >= 0)
                children[cursor[p]++] = i;
        }

        var order = new int[n];
        int head = 0;
        int tail = 0;
        for (int i = 0; i < n; i++)
        {
            if (parents[i] < 0)
                order[tail++] = i;
        }

        while (head < tail)
        {
            int node = order[head++];
            for (int c = offsets[node]; c < offsets[node + 1]; c++)
                order[tail++] = children[c];
        }

        if (tail != n)
            throw new InvalidOperationException($"Node hierarchy has a cycle: {n - tail} node(s) unreachable from any root");

        return order;
    }
}
