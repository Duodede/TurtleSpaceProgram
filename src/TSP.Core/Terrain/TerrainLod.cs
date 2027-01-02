using System;
using System.Collections.Generic;
using TSP.Core.Numerics;

namespace TSP.Core.Terrain;

/// <summary>
/// 视相关四叉树 LOD：按视点位置递归细分，输出当前应该绘制的方块列表。
///
/// 不预建树。整棵树只存在于递归栈上——每次视点变化重算一遍，
/// 得到的就是"这一刻该画哪些方块"。好处是内存与星球尺度无关：
/// 一颗 6371 km 的星球和一颗小行星，代价只取决于**屏幕上有多少方块**。
///
/// 细分判据是"方块弧长 / 到眼睛的距离"。这是透视正确性的直接推论：
/// 一个边长 L 的方块，在距离 d 处张角约 L/d；要求这个比值恒定，
/// 屏幕上的三角形尺寸就恒定，既不浪费（远处不该有一像素的三角形），
/// 也不粗糙（近处不该有占满屏幕的方块）。
/// </summary>
public static class TerrainLod
{
    /// <summary>
    /// 选出当前视点下要绘制的叶子方块，写入 <paramref name="destination"/>（会先清空）。
    /// <paramref name="observerPosition"/> 是相对天体中心的坐标（m）。
    /// </summary>
    public static void Select(
        TerrainSurface surface,
        Double3 observerPosition,
        TerrainLodSettings settings,
        List<TerrainQuad> destination)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(destination);

        destination.Clear();

        double observerRadius = observerPosition.Length;
        Double3 observerDirection = observerPosition.Normalized;

        // 地平线剔除的阈值：站在半径 r 处，视线与球面相切的那个点的
        // 方向余弦恰好是 R/r（R 是当地地表半径）。
        // 比它更靠背面的地块一定看不见，不必生成。
        //
        // 视点低于地表（或贴着地表）时不剔除：r ≤ R 时地平线覆盖整个半球以外，
        // 这个公式会退化成 1，把所有东西都剔掉。
        double cosHorizon = observerRadius > surface.MeanRadius
            ? surface.MeanRadius / observerRadius
            : -1.0;

        for (int face = 0; face < CubeSphere.FaceCount; face++)
        {
            Recurse(surface, observerPosition, observerDirection, cosHorizon, settings, TerrainQuad.Root(face), destination);

            if (destination.Count > settings.MaxLeaves)
                throw new InvalidOperationException(
                    $"地形方块数超出上限：{destination.Count} > {settings.MaxLeaves}。" +
                    $"检查 SplitRatio（当前 {settings.SplitRatio}）与 MaxDepth（当前 {settings.MaxDepth}）。");
        }
    }

    private static void Recurse(
        TerrainSurface surface,
        Double3 observerPosition,
        Double3 observerDirection,
        double cosHorizon,
        TerrainLodSettings settings,
        TerrainQuad quad,
        List<TerrainQuad> destination)
    {
        Double3 centerDirection = quad.CenterDirection;

        // ── 地平线剔除 ──
        //
        // ⚠️ 必须用"方块最靠近观察方向的那个点"，不能用中心。
        // 站在 10 km 高空时地平线只有 ±7.9°，而一级子方块的中心在 30° 外——
        // 按中心判，整个正下方的地块都会被剔掉，结果是"地面全没了"。
        // 换算成角度再比较：中心角 − 方块的角半径 > 地平线角 才算真看不见。
        if (cosHorizon > -1.0)
        {
            double centerCosine = Math.Clamp(Double3.Dot(centerDirection, observerDirection), -1.0, 1.0);
            double centerAngle = Math.Acos(centerCosine);

            // 方块的角半径 ≈ 弧长 / 半径 × √2/2（半对角线）。
            double quadAngle = quad.ArcLength(surface.MeanRadius) / surface.MeanRadius * 0.7071;
            double horizonAngle = Math.Acos(Math.Clamp(cosHorizon, -1.0, 1.0));

            if (centerAngle - quadAngle > horizonAngle + settings.HorizonMargin)
                return;
        }

        if (quad.Depth >= settings.MaxDepth || !NeedsSplit(surface, observerPosition, settings, quad, centerDirection))
        {
            destination.Add(quad);
            return;
        }

        for (int i = 0; i < 4; i++)
            Recurse(surface, observerPosition, observerDirection, cosHorizon, settings, quad.Child(i), destination);
    }

    private static bool NeedsSplit(
        TerrainSurface surface,
        Double3 observerPosition,
        TerrainLodSettings settings,
        TerrainQuad quad,
        Double3 centerDirection)
    {
        double arcLength = quad.ArcLength(surface.MeanRadius);

        // 用"到方块中心地表点的距离"减去半个对角线，近似"到方块最近点的距离"。
        // 不减这半格的话，正对着的那个方块会被判成"距离为 0"，于是无谓地细分到底。
        Double3 centerSurface = centerDirection * surface.RadiusAt(centerDirection);
        double distance = (centerSurface - observerPosition).Length - arcLength * 0.7071;

        return arcLength > Math.Max(distance, settings.MinDistance) * settings.SplitRatio;
    }

    /// <summary>
    /// 找出包含给定方向的那个叶子方块（取最深的那个）。
    /// 用于碰撞：飞船脚下的地形是哪个 patch，就拿它的三角形做接触检测。
    /// 找不到返回 null（例如该方向被地平线剔除）。
    /// </summary>
    public static TerrainQuad? FindLeaf(IReadOnlyList<TerrainQuad> leaves, Double3 direction)
    {
        ArgumentNullException.ThrowIfNull(leaves);

        CubeSphere.FromDirection(direction, out int face, out double u, out double v);

        TerrainQuad? best = null;

        foreach (TerrainQuad quad in leaves)
        {
            if (quad.Face != face) continue;
            if (u < quad.U0 || u > quad.U1 || v < quad.V0 || v > quad.V1) continue;

            if (best is null || quad.Depth > best.Value.Depth) best = quad;
        }

        return best;
    }
}

/// <summary>
/// 叶子方块集合的空间索引：把"找包含某方向的叶子"从 O(叶子数) 线性扫描降到 O(深度) 的哈希查找。
///
/// 为什么需要：<see cref="TerrainLod.FindLeaf" /> 每次都会遍历全部叶子。贴地时约 1000 个叶子，
/// 而平衡（每叶 4 条边）与每帧的邻接签名（每叶 4 条边）各要查询几千次 → 每帧约 800 万次比较，
/// 实测 Select ≈13–19 ms、patch 准备 ≈10 ms，是地面视角 CPU 帧时间的绝对大头（GPU 反而空闲）。
/// 建成索引后每帧查询变成约一万次浅层哈希查找，耗时降到 1 ms 量级。
/// </summary>
public sealed class TerrainLeafIndex
{
    private readonly Dictionary<long, TerrainQuad> _cells = new(2048);
    private int _maxDepth;

    /// <summary>叶子数量（= 索引里的格子数）。</summary>
    public int Count => _cells.Count;

    /// <summary>用当前叶子列表重建索引（会清空旧内容）。</summary>
    public void Build(IReadOnlyList<TerrainQuad> leaves)
    {
        ArgumentNullException.ThrowIfNull(leaves);

        _cells.Clear();
        _maxDepth = 0;

        foreach (TerrainQuad quad in leaves)
        {
            int cells = 1 << quad.Depth;
            double step = 2.0 / cells;
            int u = Math.Clamp((int)Math.Round((quad.U0 + 1.0) / step), 0, cells - 1);
            int v = Math.Clamp((int)Math.Round((quad.V0 + 1.0) / step), 0, cells - 1);

            _cells[Key(quad.Face, quad.Depth, u, v)] = quad;
            if (quad.Depth > _maxDepth) _maxDepth = quad.Depth;
        }
    }

    /// <summary>包含该方向的叶子；没有时返回 null。与 <see cref="TerrainLod.FindLeaf" /> 结果一致。</summary>
    public TerrainQuad? FindLeaf(Double3 direction)
    {
        CubeSphere.FromDirection(direction, out int face, out double u, out double v);

        // 叶子在四叉树上互不重叠：从根往下走，遇到存在的格子就是它。
        for (int depth = 0; depth <= _maxDepth; depth++)
        {
            int cells = 1 << depth;
            double step = 2.0 / cells;
            int iu = Math.Clamp((int)Math.Floor((u + 1.0) / step), 0, cells - 1);
            int iv = Math.Clamp((int)Math.Floor((v + 1.0) / step), 0, cells - 1);

            if (_cells.TryGetValue(Key(face, depth, iu, iv), out TerrainQuad quad))
                return quad;
        }

        return null;
    }

    // face: 3 bit | depth: 8 bit | u: 16 bit | v: 16 bit（MaxDepth=14 时格子数 2^14，远小于 65536）。
    private static long Key(int face, int depth, int u, int v) =>
        ((long)face << 40) | ((long)depth << 32) | ((long)u << 16) | (uint)v;
}


/// <summary>
/// 带迟滞的持久化四叉树 LOD。
///
/// ⚠️ 为什么必须持久化：无状态的 <see cref="TerrainLod.Select"/> 是纯函数——
/// 同一输入给同一输出，**单帧看永远正确**。但视点在移动，临界深度的方块
/// 会在"细分"与"合并"之间逐帧翻转：顶点集合一变，无深度绘制下
/// 画面就闪（总师报告的"星球贴图部分闪烁"就是它）。
///
/// 迟滞的做法：展开（细分）用正常阈值 `arc > d·ratio`；
/// 收缩（合并）用放宽后的阈值 `arc < d·ratio / 1.3`。
/// 两条阈值之间的灰色地带里**维持现状**——刚展开的不会马上收起，
/// 刚收起的不会马上展开。抖动消失。
///
/// 树本身很轻：节点只记"是否展开"，方块参数由路径推算，每帧重建输出列表。
/// </summary>
public sealed class TerrainLodState
{
    /// <summary>收缩阈值相对展开阈值的放宽倍数。1.0 等于没有迟滞。</summary>
    public double CollapseHysteresis { get; init; } = 1.3;

    private readonly Node?[] _roots = new Node?[CubeSphere.FaceCount];

    /// <summary>平衡后处理的临时列表。跨帧复用，避免每帧分配。</summary>
    private readonly List<TerrainQuad> _balanceScratch = new(4096);

    /// <summary>平衡阶段的叶子空间索引（每轮按当轮叶子重建），避免每叶 4 条边做全表扫描。</summary>
    private readonly TerrainLeafIndex _balanceIndex = new();

    private sealed class Node
    {
        public Node?[]? Children;
    }

    /// <summary>
    /// 选出当前视点下要绘制的叶子方块（会先清空 <paramref name="destination"/>）。
    /// 首次调用与无状态版本行为一致；之后带着历史，临界区不再抖动。
    /// </summary>
    public void Select(
        TerrainSurface surface,
        Double3 observerPosition,
        TerrainLodSettings settings,
        List<TerrainQuad> destination)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(destination);

        destination.Clear();

        double observerRadius = observerPosition.Length;
        Double3 observerDirection = observerPosition.Normalized;

        double cosHorizon = observerRadius > surface.MeanRadius
            ? surface.MeanRadius / observerRadius
            : -1.0;

        for (int face = 0; face < CubeSphere.FaceCount; face++)
        {
            TerrainQuad rootQuad = TerrainQuad.Root(face);

            _roots[face] = Visit(
                surface, observerPosition, observerDirection, cosHorizon,
                settings, rootQuad, _roots[face], destination);
        }

        // 受限四叉树：相邻叶子的深度差必须 ≤1。
        // 否则细块旁边可能是一块非常粗的块，后者的边折线会切掉大片地形；
        // 无论"边吸附"还是"裙边"都救不回来（吸附位移可达几公里）。
        Balance(surface, settings, destination);

        if (destination.Count > settings.MaxLeaves)
            throw new InvalidOperationException(
                $"地形方块数超出上限：{destination.Count} > {settings.MaxLeaves}。" +
                $"检查 SplitRatio（当前 {settings.SplitRatio}）与 MaxDepth（当前 {settings.MaxDepth}）。");
    }

    /// <summary>
    /// 把叶子集合细分成 2:1 平衡：任何叶子与邻居的深度差不超过 1。
    /// 只改输出列表，不改持久化状态——下一帧 Visit 仍可能先给出粗叶子，
    /// 但这里会再次平衡，最终画面稳定（代价是每帧多做几轮平衡）。
    /// </summary>
    private void Balance(TerrainSurface surface, TerrainLodSettings settings, List<TerrainQuad> leaves)
    {
        // 最多做 4 轮：每轮只多细分一级，4 轮足够从深度 0 追到 9。
        for (int pass = 0; pass < 4; pass++)
        {
            bool changed = false;
            _balanceScratch.Clear();
            _balanceIndex.Build(leaves);

            foreach (TerrainQuad quad in leaves)
            {
                bool mustSplit = quad.Depth < settings.MaxDepth && HasMuchFinerNeighbor(surface, quad, _balanceIndex);

                if (!mustSplit)
                {
                    _balanceScratch.Add(quad);
                    continue;
                }

                for (int child = 0; child < 4; child++)
                    _balanceScratch.Add(quad.Child(child));

                changed = true;
            }

            leaves.Clear();
            leaves.AddRange(_balanceScratch);

            if (!changed) break;
        }
    }

    private static bool HasMuchFinerNeighbor(
        TerrainSurface surface,
        in TerrainQuad quad,
        TerrainLeafIndex index)
    {
        for (int edge = 0; edge < 4; edge++)
        {
            Double3 probe = EdgeProbe(surface, quad, edge, index, out _);
            TerrainQuad? found = index.FindLeaf(probe);

            if (found is not { } neighbor || neighbor == quad) continue;
            if (neighbor.Depth > quad.Depth + 1) return true;
        }

        return false;
    }

    /// <summary>边中点向外挪一小段的方向。用于找邻居。</summary>
    private static Double3 EdgeProbe(
        TerrainSurface surface,
        in TerrainQuad quad,
        int edge,
        TerrainLeafIndex index,
        out double distance)
    {
        double delta = Math.Max(quad.Size * 0.25, 1e-6);

        for (int attempt = 0; attempt < 2; attempt++, delta *= 2.0)
        {
            Double3 probe = edge switch
            {
                0 => CubeSphere.ToDirection(quad.Face, quad.CenterU, quad.V0 - delta),
                1 => CubeSphere.ToDirection(quad.Face, quad.CenterU, quad.V1 + delta),
                2 => CubeSphere.ToDirection(quad.Face, quad.U0 - delta, quad.CenterV),
                _ => CubeSphere.ToDirection(quad.Face, quad.U1 + delta, quad.CenterV),
            };

            TerrainQuad? found = index.FindLeaf(probe);

            if (found is { } candidate && candidate != quad)
            {
                distance = delta * surface.MeanRadius;
                return probe;
            }
        }

        distance = 0.0;
        return CubeSphere.ToDirection(quad.Face, quad.CenterU, quad.CenterV);
    }

    /// <summary>访问一个节点，返回它更新后的状态（null 表示收缩成叶子）。</summary>
    private Node? Visit(
        TerrainSurface surface,
        Double3 observerPosition,
        Double3 observerDirection,
        double cosHorizon,
        TerrainLodSettings settings,
        TerrainQuad quad,
        Node? node,
        List<TerrainQuad> destination)
    {
        Double3 centerDirection = quad.CenterDirection;

        // 地平线剔除（整个子树一起走）。
        if (cosHorizon > -1.0)
        {
            double centerCosine = Math.Clamp(Double3.Dot(centerDirection, observerDirection), -1.0, 1.0);
            double centerAngle = Math.Acos(centerCosine);
            double quadAngle = quad.ArcLength(surface.MeanRadius) / surface.MeanRadius * 0.7071;
            double horizonAngle = Math.Acos(Math.Clamp(cosHorizon, -1.0, 1.0));

            if (centerAngle - quadAngle > horizonAngle + settings.HorizonMargin)
                return null;
        }

        bool expanded = node?.Children is not null;

        if (expanded)
        {
            // 已经展开：用**放宽的阈值**判断是否值得保持细分。
            // 灰色地带（arc ∈ [d·ratio/H, d·ratio]）里维持现状，这就是迟滞。
            bool depthLimitReached = quad.Depth >= settings.MaxDepth;
            bool stillWorthSplit = NeedsSplit(surface, observerPosition, settings, quad, centerDirection, CollapseHysteresis);

            if (depthLimitReached || !stillWorthSplit)
            {
                destination.Add(quad);
                return null;    // 收缩
            }

            Node?[] children = node!.Children!;

            for (int i = 0; i < 4; i++)
                children[i] = Visit(
                    surface, observerPosition, observerDirection, cosHorizon,
                    settings, quad.Child(i), children[i], destination);

            return node;
        }

        // 尚未展开：用正常阈值判断是否细分。
        if (quad.Depth < settings.MaxDepth &&
            NeedsSplit(surface, observerPosition, settings, quad, centerDirection, hysteresis: 1.0))
        {
            var newNode = new Node { Children = new Node?[4] };

            for (int i = 0; i < 4; i++)
                newNode.Children[i] = Visit(
                    surface, observerPosition, observerDirection, cosHorizon,
                    settings, quad.Child(i), null, destination);

            return newNode;
        }

        destination.Add(quad);
        return null;
    }

    private static bool NeedsSplit(
        TerrainSurface surface,
        Double3 observerPosition,
        TerrainLodSettings settings,
        TerrainQuad quad,
        Double3 centerDirection,
        double hysteresis)
    {
        double arcLength = quad.ArcLength(surface.MeanRadius);
        Double3 centerSurface = centerDirection * surface.RadiusAt(centerDirection);
        double distance = (centerSurface - observerPosition).Length - arcLength * 0.7071;

        // 除以 hysteresis（> 1）让判据更容易满足 → 更难收缩 → 迟滞。
        return arcLength > Math.Max(distance, settings.MinDistance) * settings.SplitRatio / hysteresis;
    }
}
