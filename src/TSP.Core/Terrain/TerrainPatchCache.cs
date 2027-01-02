using System;
using System.Collections.Generic;
using TSP.Core.Rendering;

namespace TSP.Core.Terrain;

/// <summary>
/// patch 网格的跨帧缓存。
///
/// 为什么需要：<see cref="TerrainPatchMesh.WriteVertices"/> 每个顶点要采样一次
/// 高度贴图与彩色贴图，边界顶点还要 5 次高度采样（<see cref="TerrainSurface.NormalAt"/>），
/// 边吸附再把粗邻居的整条边重采样一遍。200 km 高度下 355 个 patch、68 万顶点，
/// 实测每帧 80–100 ms——大部分时间花在**重复计算同一块地形**上。
///
/// 镜头移动时，绝大多数叶子在相邻两帧里完全没变，所以按方块缓存结果。
/// 失效条件有两类：
///   1. 方块本身不同（key 不同）——字典直接 miss；
///   2. 四条边上的"更粗邻居"变了——缝合结果会变，必须重建。
///      用 <see cref="TerrainPatchMesh.CoarseNeighborSignature"/> 的 16 位签名判定。
///
/// 缓存只存 CPU 侧的 <see cref="MeshVertex"/>；转成 GPU 顶点（半径比）每帧仍要做，
/// 但那是纯算术，比采样贴图便宜一个数量级。
/// </summary>
public sealed class TerrainPatchCache
{
    /// <summary>
    /// 方块的身份。用整数格点索引而不是 double 的 U0/V0——
    /// 浮点相等比较在跨帧重建的四叉树上不可靠，整数则天然稳定。
    /// </summary>
    public readonly record struct Key(int Face, int Depth, int U, int V);

    private sealed class Entry
    {
        public required MeshVertex[] Vertices;
        public int Signature;
        public int LastUsedFrame;
        public TerrainSurface Surface = null!;
    }

    private readonly Dictionary<Key, Entry> _entries = new();
    private readonly int _vertexCount;
    private readonly int _capacity;
    private readonly int _staleFrames;
    private int _frame;

    /// <summary>命中次数（自创建或上次 <see cref="ResetStats"/> 起）。</summary>
    public int Hits { get; private set; }

    /// <summary>未命中次数。</summary>
    public int Misses { get; private set; }

    /// <summary>淘汰次数（超出容量或过期）。</summary>
    public int Evictions { get; private set; }

    /// <summary>当前条目数。</summary>
    public int Count => _entries.Count;

    /// <param name="resolution">与 <see cref="TerrainLodSettings.PatchResolution"/> 一致。</param>
    /// <param name="capacity">最多保留多少块。超过后淘汰最久未使用的。</param>
    /// <param name="staleFrames">连续多少帧没被用到就丢弃（切天体、视角瞬移后不会无限堆积）。</param>
    public TerrainPatchCache(int resolution, int capacity = 3072, int staleFrames = 120)
    {
        _vertexCount = TerrainPatchMesh.VertexCount(resolution);
        _capacity = Math.Max(16, capacity);
        _staleFrames = Math.Max(1, staleFrames);
    }

    /// <summary>每帧开头调用一次，驱动 LRU 与过期计时。</summary>
    public void BeginFrame() => _frame++;

    /// <summary>把方块参数换成整数格点 key。Size 与 U0/V0 都是 2 的幂倍，换算精确。</summary>
    public static Key KeyOf(in TerrainQuad quad)
    {
        int cells = 1 << quad.Depth;
        double step = 2.0 / cells;
        int u = (int)Math.Round((quad.U0 + 1.0) / step);
        int v = (int)Math.Round((quad.V0 + 1.0) / step);

        return new Key(quad.Face, quad.Depth, u, v);
    }

    /// <summary>
    /// 命中就把缓存的顶点拷进 <paramref name="destination"/>（至少 <see cref="TerrainPatchMesh.VertexCount"/> 个）。
    /// 未命中时返回 false，调用方应重建并 <see cref="Store"/>。
    ///
    /// 签名只在"这一块确实在缓存里"时才计算——新出现的叶子本来就要重建，
    /// 没必要为它做四次邻居查找。
    /// </summary>
    public bool TryCopy(
        TerrainSurface surface,
        in TerrainQuad quad,
        IReadOnlyList<TerrainQuad> leaves,
        Span<MeshVertex> destination)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(leaves);

        Key key = KeyOf(quad);

        if (!_entries.TryGetValue(key, out Entry? entry) || !ReferenceEquals(entry.Surface, surface))
        {
            Misses++;
            return false;
        }

        int signature = TerrainPatchMesh.CoarseNeighborSignature(surface, quad, leaves);

        if (entry.Signature != signature)
        {
            Misses++;
            return false;
        }

        if (destination.Length < _vertexCount)
            throw new ArgumentException($"顶点缓冲不足：需要 {_vertexCount}，实际 {destination.Length}。", nameof(destination));

        entry.Vertices.AsSpan().CopyTo(destination);
        entry.LastUsedFrame = _frame;
        Hits++;
        return true;
    }

    /// <summary>
    ///     只校验缓存是否命中并刷新 LRU，<b>不拷贝顶点</b>。命中后调用方无需重建，也就用不到顶点数据；
    ///     旧 <see cref="TryCopy" /> 在贴地时每帧会把约 1000 块 × 357 顶点（≈20 MB）再拷一遍，纯属浪费。
    /// </summary>
    public bool TryMatch(
        TerrainSurface surface,
        in TerrainQuad quad,
        TerrainLeafIndex index)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(index);

        Key key = KeyOf(quad);

        if (!_entries.TryGetValue(key, out Entry? entry) || !ReferenceEquals(entry.Surface, surface))
        {
            Misses++;
            return false;
        }

        int signature = TerrainPatchMesh.CoarseNeighborSignature(surface, quad, index);

        if (entry.Signature != signature)
        {
            Misses++;
            return false;
        }

        entry.LastUsedFrame = _frame;
        Hits++;
        return true;
    }

    /// <summary>同 <see cref="Store" />，但邻居签名用空间索引计算（O(深度) 而不是 O(叶子数)）。</summary>
    public void Store(
        TerrainSurface surface,
        in TerrainQuad quad,
        TerrainLeafIndex index,
        ReadOnlySpan<MeshVertex> source)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(index);

        if (source.Length < _vertexCount)
            throw new ArgumentException($"顶点数据不足：需要 {_vertexCount}，实际 {source.Length}。", nameof(source));

        Key key = KeyOf(quad);

        if (!_entries.TryGetValue(key, out Entry? entry))
        {
            if (_entries.Count >= _capacity)
                EvictOldest();

            entry = new Entry { Vertices = new MeshVertex[_vertexCount] };
            _entries[key] = entry;
        }

        source[.._vertexCount].CopyTo(entry.Vertices);
        entry.Signature = TerrainPatchMesh.CoarseNeighborSignature(surface, quad, index);
        entry.LastUsedFrame = _frame;
        entry.Surface = surface;
    }

    /// <summary>把刚生成好的顶点存进缓存。</summary>
    public void Store(
        TerrainSurface surface,
        in TerrainQuad quad,
        IReadOnlyList<TerrainQuad> leaves,
        ReadOnlySpan<MeshVertex> source)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(leaves);

        if (source.Length < _vertexCount)
            throw new ArgumentException($"顶点数据不足：需要 {_vertexCount}，实际 {source.Length}。", nameof(source));

        Key key = KeyOf(quad);

        if (!_entries.TryGetValue(key, out Entry? entry))
        {
            if (_entries.Count >= _capacity)
                EvictOldest();

            entry = new Entry { Vertices = new MeshVertex[_vertexCount] };
            _entries[key] = entry;
        }

        source[.._vertexCount].CopyTo(entry.Vertices);
        entry.Signature = TerrainPatchMesh.CoarseNeighborSignature(surface, quad, leaves);
        entry.LastUsedFrame = _frame;
        entry.Surface = surface;
    }

    /// <summary>丢弃连续 <c>staleFrames</c> 帧没被用到的条目。每帧末尾调一次即可。</summary>
    public void Trim()
    {
        List<Key>? dead = null;

        foreach ((Key key, Entry entry) in _entries)
        {
            if (_frame - entry.LastUsedFrame > _staleFrames)
                (dead ??= new List<Key>()).Add(key);
        }

        if (dead is null) return;

        foreach (Key key in dead)
        {
            _entries.Remove(key);
            Evictions++;
        }
    }

    /// <summary>清空全部条目（切换天体或重建贴图时用）。</summary>
    public void Clear()
    {
        Evictions += _entries.Count;
        _entries.Clear();
    }

    /// <summary>把统计归零，便于按区间观察命中率。</summary>
    public void ResetStats()
    {
        Hits = 0;
        Misses = 0;
    }

    private void EvictOldest()
    {
        Key oldestKey = default;
        int oldestFrame = int.MaxValue;
        bool found = false;

        foreach ((Key key, Entry entry) in _entries)
        {
            if (entry.LastUsedFrame >= oldestFrame) continue;

            oldestFrame = entry.LastUsedFrame;
            oldestKey = key;
            found = true;
        }

        if (!found) return;

        _entries.Remove(oldestKey);
        Evictions++;
    }
}
