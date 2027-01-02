using System;
using System.Collections.Generic;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities.Memory;
using TSP.Core.Numerics;
using TSP.Core.Terrain;

namespace TSP.Core.Physics;

/// <summary>
/// 地形碰撞瓦片（docs/physics/0002 §2.5）：立方球（<see cref="CubeSphere" />）规则网格上的
/// 自适应四叉树瓦片，只有**气泡内**的瓦片才在 Bepu 里挂 Static。
///
/// 设计要点：
///   · 瓦片键只由 (面, 级别, ix, iy) 决定，顶点方向用 <see cref="CubeSphere.ToDirection" /> 唯一计算——
///     相邻瓦片公共边的采样方向完全一致，不存在两套采样口径；
///   · 级别按"到气泡中心的距离"选：格距 ≈ 距离 / <see cref="PhysicsBubbleSettings.TileResolutionPerDistance" />，
///     近处（几米）格距米级、3 km 处百米级（球面弦高误差 c²/8R 在 3 km 处也只有厘米级以下）；
///   · 形状缓存按瓦片键复用；不再活跃的瓦片只摘 Static（形状进缓存，LRU 淘汰时才 Dispose）；
///   · 流式增删受 <see cref="PhysicsBubbleSettings.MaxStaticChangesPerTick" /> 预算限制，
///     整张重建只发生在世界创建 / 重定原点时（一次同步建成）。
///
/// 瓦片顶点坐标：先按球面方向算绝对半径（double），再相对**瓦片锚点**（瓦片中心方向的地表点）
/// 转 float32，Static 的位姿把锚点放回世界局部系——远处瓦片自身尺寸几百米，float32 精度足够。
/// </summary>
public sealed class TerrainColliderTiles : IDisposable
{
    public readonly record struct TileKey(int Face, int Level, int Ix, int Iy);

    private sealed class TileEntry
    {
        public TypedIndex Shape;
        public Mesh Mesh;
        public bool Active;
        public StaticHandle Static;
        public long LastUsed;
        public int TriangleCount;
    }

    private readonly BufferPool _pool;
    private readonly Shapes _shapes;
    private readonly Simulation _simulation;
    private readonly TerrainSurface? _surface;
    private readonly double _radius;
    private readonly PhysicsBubbleSettings _settings;

    private readonly Dictionary<TileKey, TileEntry> _entries = new();
    private readonly List<(TileKey Key, double Distance)> _desired = new();
    private readonly HashSet<TileKey> _desiredSet = new();
    /// <summary>某个瓦片 Static 被加入仿真（世界用来登记接触事件类别）。</summary>
    public Action<StaticHandle>? OnStaticAdded;

    /// <summary>某个瓦片 Static 被移除。</summary>
    public Action<StaticHandle>? OnStaticRemoved;

    private int _activeCount;
    private int _activeTriangles;
    private long _tick;
    private Double3 _lastCenterDirection = new(0, 1, 0);
    private bool _hasSelection;

    public TerrainColliderTiles(
        BufferPool pool,
        Simulation simulation,
        TerrainSurface? surface,
        double bodyRadius,
        PhysicsBubbleSettings settings)
    {
        _pool = pool;
        _simulation = simulation;
        _shapes = simulation.Shapes;
        _surface = surface;
        _radius = surface?.MeanRadius ?? bodyRadius;
        _settings = settings;
    }

    /// <summary>当前挂着 Static 的瓦片数量。</summary>
    public int ActiveTileCount => _activeCount;

    /// <summary>当前挂着 Static 的瓦片三角形总数（诊断）。</summary>
    public int ActiveTriangleCount => _activeTriangles;

    /// <summary>缓存里的瓦片形状数（含未挂 Static 的）。</summary>
    public int CachedTileCount => _entries.Count;

    /// <summary>把某方向的球面半径（碰撞真值：<see cref="TerrainSurface.RadiusAt" />，无地形时平均半径球面）。</summary>
    private double RadiusAt(Double3 direction) => _surface?.RadiusAt(direction) ?? _radius;

    /// <summary>
    /// 整表重建：摘掉全部 Static、释放全部形状，围绕 <paramref name="centerBodyFixed" /> 立刻建全套瓦片。
    /// 只在世界创建 / 数值模式 Rebuild 时调用一次（不进每 tick 预算）。
    /// </summary>
    public void RebuildAround(Double3 centerBodyFixed, Double3 worldOrigin)
    {
        Clear();
        if (!double.IsFinite(centerBodyFixed.X) || !double.IsFinite(centerBodyFixed.Y) || !double.IsFinite(centerBodyFixed.Z)
            || centerBodyFixed.LengthSquared < 1e-9)
            return;
        Double3 centerDir = centerBodyFixed.Normalized;
        Select(centerDir);
        foreach ((TileKey key, _) in _desired)
            Activate(key, worldOrigin);
        _hasSelection = true;
        _lastCenterDirection = centerDir;
    }

    /// <summary>
    /// 流式化：气泡中心移动超过阈值才重算集合；每次调用最多改 <see cref="PhysicsBubbleSettings.MaxStaticChangesPerTick" />
    /// 个静态体（先摘不再需要的，再按由近到远补新的）。返回本次是否做了变更。
    /// </summary>
    public bool Stream(Double3 centerBodyFixed, Double3 worldOrigin)
    {
        _tick++;
        if (!double.IsFinite(centerBodyFixed.X) || !double.IsFinite(centerBodyFixed.Y) || !double.IsFinite(centerBodyFixed.Z)
            || centerBodyFixed.LengthSquared < 1e-9)
            return false;
        Double3 centerDir = centerBodyFixed.Normalized;
        double moved = (centerDir * _radius - _lastCenterDirection * _radius).Length;
        if (!_hasSelection || moved > _settings.TileRecenterDistance)
        {
            Select(centerDir);
            _hasSelection = true;
            _lastCenterDirection = centerDir;
        }

        int budget = Math.Max(1, _settings.MaxStaticChangesPerTick);
        bool changed = false;

        // 1) 摘掉不再需要的（由远到近不需要，顺序无所谓，先摘省内存）
        if (_entries.Count > 0)
        {
            List<TileKey>? toRemove = null;
            foreach (KeyValuePair<TileKey, TileEntry> kv in _entries)
            {
                if (kv.Value.Active && !_desiredSet.Contains(kv.Key))
                {
                    toRemove ??= new List<TileKey>();
                    toRemove.Add(kv.Key);
                }
            }

            if (toRemove is not null)
            {
                foreach (TileKey key in toRemove)
                {
                    if (budget <= 0) break;
                    Deactivate(key);
                    budget--;
                    changed = true;
                }
            }
        }

        // 2) 按由近到远补新的
        if (budget > 0 && _desired.Count > 0)
        {
            foreach ((TileKey key, _) in _desired)
            {
                if (budget <= 0) break;
                if (_entries.TryGetValue(key, out TileEntry? existing) && existing.Active)
                    continue;
                Activate(key, worldOrigin);
                budget--;
                changed = true;
            }
        }

        EvictCache();
        return changed;
    }

    /// <summary>摘掉所有 Static 并释放全部瓦片形状。</summary>
    public void Clear()
    {
        foreach (KeyValuePair<TileKey, TileEntry> kv in _entries)
        {
            TileEntry entry = kv.Value;
            if (entry.Active)
            {
                _simulation.Statics.Remove(entry.Static);
                OnStaticRemoved?.Invoke(entry.Static);
                entry.Active = false;
            }
            _shapes.Remove(entry.Shape);
            entry.Mesh.Dispose(_pool);
        }
        _entries.Clear();
        _desired.Clear();
        _desiredSet.Clear();
        _activeCount = 0;
        _activeTriangles = 0;
        _hasSelection = false;
    }

    public void Dispose() => Clear();

    // ─────────────────────────────────────────────────────────
    // 选瓦片
    // ─────────────────────────────────────────────────────────

    private void Select(Double3 centerDir)
    {
        _desired.Clear();
        _desiredSet.Clear();

        Double3 centerPos = centerDir * _radius;
        double maxRadius = _settings.SimulationRadius;
        double perDistance = Math.Max(2.0, _settings.TileResolutionPerDistance);
        double faceArc = Math.PI * 0.5 * _radius;
        int maxLevel = Math.Clamp(_settings.TileMaxLevel, 1, 22);
        int res = Math.Max(2, _settings.TileResolution);
        int guard = 0;
        int maxTiles = Math.Max(8, _settings.MaxTiles * 4);

        void Visit(int face, int level, int ix, int iy)
        {
            if (guard++ > 200_000 || _desired.Count >= maxTiles)
                return;

            int n = 1 << level;
            double u0 = -1.0 + (2.0 * ix / n);
            double u1 = -1.0 + (2.0 * (ix + 1) / n);
            double v0 = -1.0 + (2.0 * iy / n);
            double v1 = -1.0 + (2.0 * (iy + 1) / n);

            Double3 dirC = CubeSphere.ToDirection(face, (u0 + u1) * 0.5, (v0 + v1) * 0.5);
            Double3 dir00 = CubeSphere.ToDirection(face, u0, v0);
            Double3 dir10 = CubeSphere.ToDirection(face, u1, v0);
            Double3 dir01 = CubeSphere.ToDirection(face, u0, v1);
            Double3 dir11 = CubeSphere.ToDirection(face, u1, v1);

            Double3 posC = dirC * _radius;
            double centerDist = (posC - centerPos).Length;
            double halfDiag = Math.Max(
                Math.Max((dir00 * _radius - posC).Length, (dir10 * _radius - posC).Length),
                Math.Max((dir01 * _radius - posC).Length, (dir11 * _radius - posC).Length));

            double nearest = Math.Max(0.0, centerDist - halfDiag);
            if (nearest > maxRadius)
                return;

            // 细分判据（按"最近距离"而不是最远）：瓦片尺寸 span 相对于它离气泡中心的最近距离足够小就停，
            // 否则继续四分。等价于 格距 ≈ 最近距离 / TileResolutionPerDistance：
            //   span ≈ res·cell = res·nearest/K  ⇒  nearest ≥ span·K/res
            // 近处（几米）自动细到最大级别（米级格距），远处（3 km）只到百米级格距。
            double tileSpan = faceArc / (1 << level);
            if (level >= maxLevel || nearest >= tileSpan * perDistance / res)
            {
                var key = new TileKey(face, level, ix, iy);
                if (_desiredSet.Add(key))
                    _desired.Add((key, centerDist));
                return;
            }

            Visit(face, level + 1, ix * 2, iy * 2);
            Visit(face, level + 1, ix * 2 + 1, iy * 2);
            Visit(face, level + 1, ix * 2, iy * 2 + 1);
            Visit(face, level + 1, ix * 2 + 1, iy * 2 + 1);
        }

        for (int face = 0; face < CubeSphere.FaceCount; face++)
            Visit(face, 0, 0, 0);

        _desired.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
    }

    // ─────────────────────────────────────────────────────────
    // 瓦片形状与 Static
    // ─────────────────────────────────────────────────────────

    private void Activate(TileKey key, Double3 worldOrigin)
    {
        if (!_entries.TryGetValue(key, out TileEntry? entry))
        {
            entry = BuildTile(key, worldOrigin);
            _entries[key] = entry;
        }

        if (!entry.Active)
        {
            Double3 anchorDir = TileCenterDirection(key);
            Double3 anchorAbs = anchorDir * RadiusAt(anchorDir);
            Double3 local = anchorAbs - worldOrigin;
            entry.Static = _simulation.Statics.Add(new StaticDescription(
                new RigidPose(new Vector3((float)local.X, (float)local.Y, (float)local.Z)),
                entry.Shape));
            OnStaticAdded?.Invoke(entry.Static);
            entry.Active = true;
            _activeCount++;
            _activeTriangles += entry.TriangleCount;
        }

        entry.LastUsed = _tick;
    }

    private void Deactivate(TileKey key)
    {
        if (!_entries.TryGetValue(key, out TileEntry? entry) || !entry.Active)
            return;
        _simulation.Statics.Remove(entry.Static);
        OnStaticRemoved?.Invoke(entry.Static);
        entry.Active = false;
        _activeCount--;
        _activeTriangles -= entry.TriangleCount;
    }

    private void EvictCache()
    {
        if (_entries.Count <= _settings.MaxTileCache)
            return;

        int excess = _entries.Count - _settings.MaxTileCache;
        var candidates = new List<(TileKey Key, long LastUsed)>();
        foreach (KeyValuePair<TileKey, TileEntry> kv in _entries)
            if (!kv.Value.Active)
                candidates.Add((kv.Key, kv.Value.LastUsed));
        candidates.Sort(static (a, b) => a.LastUsed.CompareTo(b.LastUsed));
        for (int i = 0; i < candidates.Count && excess > 0; i++)
        {
            TileKey key = candidates[i].Key;
            TileEntry entry = _entries[key];
            _shapes.Remove(entry.Shape);
            entry.Mesh.Dispose(_pool);
            _entries.Remove(key);
            excess--;
        }
    }

    private static Double3 TileCenterDirection(TileKey key)
    {
        int n = 1 << key.Level;
        double u = -1.0 + (2.0 * (key.Ix + 0.5) / n);
        double v = -1.0 + (2.0 * (key.Iy + 0.5) / n);
        return CubeSphere.ToDirection(key.Face, u, v);
    }

    private TileEntry BuildTile(TileKey key, Double3 worldOrigin)
    {
        int res = Math.Max(2, _settings.TileResolution);
        int n = 1 << key.Level;
        double u0 = -1.0 + (2.0 * key.Ix / n);
        double u1 = -1.0 + (2.0 * (key.Ix + 1) / n);
        double v0 = -1.0 + (2.0 * key.Iy / n);
        double v1 = -1.0 + (2.0 * (key.Iy + 1) / n);

        Double3 anchorDir = TileCenterDirection(key);
        Double3 anchorAbs = anchorDir * RadiusAt(anchorDir);
        Double3 anchorLocalDouble = anchorAbs - worldOrigin;

        int side = res + 1;
        var vertexAbs = new Double3[side * side];
        for (int j = 0; j < side; j++)
        {
            double v = v0 + (v1 - v0) * j / res;
            for (int i = 0; i < side; i++)
            {
                double u = u0 + (u1 - u0) * i / res;
                Double3 dir = CubeSphere.ToDirection(key.Face, u, v);
                vertexAbs[(j * side) + i] = dir * RadiusAt(dir);
            }
        }

        int cellCount = res * res;
        _pool.Take<Triangle>(cellCount * 2, out Buffer<Triangle> triangles);

        // 绕序：Bepu 三角形正面在 (b−a)×(c−a) 的反方向；取第一格判断该面参数化的朝向是否要翻转。
        Double3 p00 = vertexAbs[0];
        Double3 p10 = vertexAbs[1];
        Double3 p01 = vertexAbs[side];
        Double3 cross = Double3.Cross(p10 - p00, p01 - p00);
        bool flip = Double3.Dot(cross, p00) > 0.0;

        Vector3 Local(in Double3 p) => new(
            (float)(p.X - anchorAbs.X), (float)(p.Y - anchorAbs.Y), (float)(p.Z - anchorAbs.Z));

        int cursor = 0;
        for (int j = 0; j < res; j++)
        {
            for (int i = 0; i < res; i++)
            {
                Vector3 a = Local(vertexAbs[(j * side) + i]);
                Vector3 b = Local(vertexAbs[(j * side) + i + 1]);
                Vector3 c = Local(vertexAbs[((j + 1) * side) + i]);
                Vector3 d = Local(vertexAbs[((j + 1) * side) + i + 1]);

                if (!flip)
                {
                    triangles[cursor++] = new Triangle(a, b, c);
                    triangles[cursor++] = new Triangle(b, d, c);
                }
                else
                {
                    triangles[cursor++] = new Triangle(a, c, b);
                    triangles[cursor++] = new Triangle(b, c, d);
                }
            }
        }

        var mesh = new Mesh(triangles, Vector3.One, _pool);
        TypedIndex shape = _shapes.Add(mesh);
        return new TileEntry
        {
            Shape = shape,
            Mesh = mesh,
            Active = false,
            TriangleCount = cellCount * 2,
            LastUsed = _tick,
        };
    }
}
