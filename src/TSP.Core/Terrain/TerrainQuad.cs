using System;
using TSP.Core.Numerics;

namespace TSP.Core.Terrain;

/// <summary>
/// 立方球上的一个方块，四叉树的节点。
///
/// 用"左下角 + 边长"表示（U0, V0, Size），不用"中心 + 半径"：
/// 细分时左下角与边长都是直接折半，没有 0.5 的累积误差。
///
/// 节点本身**不含网格**，只是一段参数范围。网格在需要渲染时才生成，
/// 所以整棵树可以只存在于递归栈上——这是视相关 LOD 的好处：
/// 不需要为整颗星球预生成任何东西，只在视点周围按需细分。
/// </summary>
public readonly record struct TerrainQuad(int Face, double U0, double V0, double Size, int Depth)
{
    /// <summary>立方球一面的根节点（u,v ∈ [-1,1]）。</summary>
    public static TerrainQuad Root(int face) => new(face, -1.0, -1.0, 2.0, 0);

    public double U1 => U0 + Size;

    public double V1 => V0 + Size;

    public double CenterU => U0 + Size * 0.5;

    public double CenterV => V0 + Size * 0.5;

    /// <summary>方块中心的单位方向。</summary>
    public Double3 CenterDirection => CubeSphere.ToDirection(Face, CenterU, CenterV);

    /// <summary>
    /// 四个角的方向，按 (西南, 东南, 西北, 东北) 顺序。
    /// 与 <see cref="Child"/> 的索引编号一致，便于对照。
    /// </summary>
    public Double3 CornerDirection(int index) => index switch
    {
        0 => CubeSphere.ToDirection(Face, U0, V0),
        1 => CubeSphere.ToDirection(Face, U1, V0),
        2 => CubeSphere.ToDirection(Face, U0, V1),
        3 => CubeSphere.ToDirection(Face, U1, V1),
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    /// <summary>第 index 个子方块（0=西南 1=东南 2=西北 3=东北）。</summary>
    public TerrainQuad Child(int index)
    {
        double half = Size * 0.5;

        return index switch
        {
            0 => new TerrainQuad(Face, U0, V0, half, Depth + 1),
            1 => new TerrainQuad(Face, U0 + half, V0, half, Depth + 1),
            2 => new TerrainQuad(Face, U0, V0 + half, half, Depth + 1),
            3 => new TerrainQuad(Face, U0 + half, V0 + half, half, Depth + 1),
            _ => throw new ArgumentOutOfRangeException(nameof(index)),
        };
    }

    /// <summary>父方块；根节点返回自身（没有父）。</summary>
    public TerrainQuad Parent
    {
        get
        {
            if (Depth == 0) return this;

            double parentSize = Size * 2.0;

            // 父方块的左下角 = 把 U0 向下取整到父尺寸的格点。
            //
            // ⚠️ 不能用 Math.Round：子方块的 U0 可能正好落在父尺寸的**半格**上
            // （u = −0.3125、父尺寸 0.125 时比值是 −2.5），而 Round 在 .5 处取偶，
            // −2.5 会round到 −2，父节点因此算成 −0.25 而不是正确的 −0.375。
            // 这个错误只在"子方块位于父方块中点"时出现，也就是一半的情况。
            double parentU = Math.Floor(U0 / parentSize) * parentSize;
            double parentV = Math.Floor(V0 / parentSize) * parentSize;

            return new TerrainQuad(Face, parentU, parentV, parentSize, Depth - 1);
        }
    }

    /// <summary>这个方块在球面上的边长估计（m）。一面覆盖 90°，所以 Size = 2 对应 π/2。</summary>
    public double ArcLength(double radius) => radius * Size * Math.PI * 0.25;

    public override string ToString() => $"face{Face} depth{Depth} u[{U0:F4},{U1:F4}] v[{V0:F4},{V1:F4}]";
}

/// <summary>视相关 LOD 的参数。</summary>
public sealed record TerrainLodSettings
{
    /// <summary>
    /// 最大细分深度。不要盲目调大——它决定"能看见多细"，
    /// 而高度图的精度是有限的：贴图一个像素在赤道约 8.9 km（2048 宽、2914 km 半径），
    /// 细分到 patch 边长远小于一个像素时，顶点只是插值，看不出更多细节，白烧顶点。
    /// 深度 9 时一面 512×512，赤道 patch 边长约 8.9 km，正好一个像素。
    /// </summary>
    public int MaxDepth { get; init; } = 9;

    /// <summary>
    /// 细分阈值：patch 弧长 / 到视点的距离 超过它就把这块切开。
    /// 越小越细。1.5 表示"一个 patch 的宽度不要超过它到眼睛距离的 1/1.5"。
    /// </summary>
    public double SplitRatio { get; init; } = 1.5;

    /// <summary>每个 patch 的网格分辨率（每边的段数）。</summary>
    public int PatchResolution { get; init; } = 16;

    /// <summary>裙边高度占 patch 弧长的比例（用来遮住不同 LOD 之间的 T 形缝）。</summary>
    public double SkirtFraction { get; init; } = 0.03;

    /// <summary>距离下限：防止视点正好贴在 patch 中心时出现除零/无限细分。</summary>
    public double MinDistance { get; init; } = 1.0;

    /// <summary>地平线剔除余量（弧度）。负值表示多保留一些背面的地块。</summary>
    public double HorizonMargin { get; init; } = 0.02;

    /// <summary>一次选择允许的最大叶子数。超了说明 SplitRatio 或 MaxDepth 配错，直接报错而不是卡死。</summary>
    public int MaxLeaves { get; init; } = 4096;
}
