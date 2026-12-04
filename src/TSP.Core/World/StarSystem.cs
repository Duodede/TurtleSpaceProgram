using System;
using System.Collections.Generic;
using TSP.Core.Numerics;

namespace TSP.Core.World;

/// <summary>
/// 一个恒星系：一组天体 + 常用的查询。
///
/// 所有位置都以**根天体的质心**为原点、绝对坐标（米）。层级坐标的精度优势体现在
/// 每一层轨道参数都只在自己那一层的尺度上计算，绝对坐标只在需要时累加一次。
/// </summary>
public sealed class StarSystem
{
    private readonly List<CelestialBody> _all = new();
    private readonly Dictionary<string, CelestialBody> _byId = new(StringComparer.Ordinal);

    public CelestialBody Root { get; }

    /// <summary>全部天体，先根后子，顺序即加入顺序。</summary>
    public IReadOnlyList<CelestialBody> All => _all;

    public StarSystem(CelestialBody root)
    {
        Root = root ?? throw new ArgumentNullException(nameof(root));
        if (!root.IsRoot) throw new ArgumentException("根天体不能有父天体。", nameof(root));

        _all.Add(root);
        _byId[root.Id] = root;
    }

    /// <summary>
    /// 加入一个天体。父天体必须已经在系统里——这保证树是自上而下构建的，
    /// 不会出现"子天体先于父天体存在"的悬空引用。
    /// </summary>
    public StarSystem Add(CelestialBody body)
    {
        ArgumentNullException.ThrowIfNull(body);

        if (body.Parent is null)
            throw new ArgumentException("根天体只能通过构造函数加入。", nameof(body));

        if (!_byId.ContainsKey(body.Parent.Id))
            throw new ArgumentException($"父天体 {body.Parent.Id} 尚未加入系统。", nameof(body));

        if (_byId.ContainsKey(body.Id))
            throw new ArgumentException($"天体 Id 重复: {body.Id}", nameof(body));

        _all.Add(body);
        _byId[body.Id] = body;
        return this;
    }

    public CelestialBody? Find(string id) => _byId.GetValueOrDefault(id);

    public CelestialBody Require(string id) =>
        _byId.TryGetValue(id, out var body)
            ? body
            : throw new KeyNotFoundException($"系统中没有天体 {id}");

    /// <summary>
    /// 判断某绝对位置落在哪个天体的引力影响球内。返回影响球最小的那个
    /// （即层级最深的），都不在则返回根天体。
    /// </summary>
    public CelestialBody DominantBodyAt(Double3 absolutePosition, double time)
    {
        CelestialBody dominant = Root;
        double smallestSoi = double.PositiveInfinity;

        foreach (CelestialBody body in _all)
        {
            if (body.IsRoot) continue;

            double distance = body.AbsolutePositionAt(time).DistanceTo(absolutePosition);
            if (distance <= body.SphereOfInfluence && body.SphereOfInfluence < smallestSoi)
            {
                dominant = body;
                smallestSoi = body.SphereOfInfluence;
            }
        }

        return dominant;
    }

    /// <summary>某天体的全部直接子天体。</summary>
    public IReadOnlyList<CelestialBody> ChildrenOf(CelestialBody parent)
    {
        var children = new List<CelestialBody>();
        foreach (CelestialBody body in _all)
            if (ReferenceEquals(body.Parent, parent))
                children.Add(body);
        return children;
    }

    public double DistanceBetween(CelestialBody a, CelestialBody b, double time) =>
        a.AbsolutePositionAt(time).DistanceTo(b.AbsolutePositionAt(time));

    public override string ToString() => $"StarSystem[{Root.Id}, {_all.Count} bodies]";
}
