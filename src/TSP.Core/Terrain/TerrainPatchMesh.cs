using System;
using System.Collections.Generic;
using System.Linq;
using TSP.Core.Numerics;
using TSP.Core.Rendering;

namespace TSP.Core.Terrain;

/// <summary>
/// 把一个四叉树方块变成三角网格。
///
/// 两件事值得说明：
///
/// <b>1. 为什么只写顶点、索引单独建一次。</b>
/// 每个 patch 的顶点位置都不同，但**连接方式完全相同**（都是 (N+1)×(N+1) 的格子
/// 加四条裙边）。所以索引表只依赖分辨率，可以建一次、所有 patch 共用。
/// 这样每帧更新地形只需要写顶点，不必为几百个 patch 各分配一份索引数组。
///
/// <b>2. 裙边（skirt）。</b>
/// 相邻两个 patch 的细分深度不同时，界面处会出现 T 形缝：细的一侧多出几个顶点，
/// 粗的一侧只有一条直边，中间露出背景。经典解法有两种——
/// 强制相邻深度差 ≤ 1（受限四叉树），或者给每个 patch 加一圈向下的裙边。
/// 这里选裙边：它不需要在递归时回看邻居，代价只是每 patch 多 4×(N+1) 个顶点。
/// 裙边向下拉一小段（patch 弧长的 3%），足够盖住任何 LOD 落差造成的缝隙。
/// </summary>
public static class TerrainPatchMesh
{
    /// <summary>一个 patch 的顶点总数：主体 (N+1)² 加四条裙边各 N+1。</summary>
    public static int VertexCount(int resolution)
    {
        int res = Math.Max(1, resolution);
        return (res + 1) * (res + 1) + 4 * (res + 1);
    }

    /// <summary>一个 patch 的索引总数：主体 N²×2 个三角形，裙边 4×N×2 个。</summary>
    public static int IndexCount(int resolution)
    {
        int res = Math.Max(1, resolution);
        return (res * res * 6) + (4 * res * 6);
    }

    /// <summary>
    /// 写入顶点。位置 = 方向 × 地表半径，颜色取彩色贴图。
    /// <paramref name="destination"/> 至少要有 <see cref="VertexCount"/> 个元素。
    ///
    /// ⚠️ 法线用**网格几何差分**，不要用 <see cref="TerrainSurface.NormalAt"/>：
    /// 后者每点要做 5 次高度采样（切平面上四个方向 + 中心），一帧 4 万个顶点
    /// 就是 20 万次双线性采样——实测把帧率拖进抽搐区。生成完整个位置网格之后，
    /// 法线就是邻点叉积（du × dv = right × up = 朝外），**零额外采样**，
    /// 而且跨两格差分比贴图像素尺度的差分更平滑，光照反而更好看。
    /// </summary>
    public static void WriteVertices(
        TerrainSurface surface,
        in TerrainQuad quad,
        int resolution,
        double skirtFraction,
        Span<MeshVertex> destination,
        IReadOnlyList<TerrainQuad>? leaves = null,
        Double3? anchorOverride = null)
    {
        ArgumentNullException.ThrowIfNull(surface);

        int res = Math.Max(1, resolution);

        // 渲染用（anchorOverride 给出时）顶点位置写成相对锚点的米：行星半径 2.9e6 m 的绝对坐标塞进 float32
        // 只有 0.25 m 的分辨率，贴地时每个顶点都带 ±0.125 m 的径向噪点——0.7 m 高的平坦海滩会被抬出/埋进海面，
        // 海面按深度裁海岸线就会在沙地上画出一圈圈同心圆、镜头一动 LOD 顶点一换又闪。相对锚点（patch 弧长
        // 最多几十 km）float32 精度是毫米级；调用方用 AnchorFor 得到同一个 double 锚点做平移。
        Double3 anchor = anchorOverride ?? default;
        bool relative = anchorOverride.HasValue;
        Float3 ToMeshPosition(in Double3 p) => relative ? (Float3)(p - anchor) : (Float3)p;

        if (destination.Length < VertexCount(res))
            throw new ArgumentException($"顶点缓冲不足：需要 {VertexCount(res)}，实际 {destination.Length}。", nameof(destination));

        // 裙边只需要盖住"细侧顶点凸出粗侧直边"的那点矢高：
        //   sagitta / 边长 ≈ Size·π/32
        // 固定 3% 在粗 LOD 上刚好，在深 LOD 上则是几十倍的富余——
        // 富余出来的裙边会在高处看成一圈竖直的暗带，这就是"部分距离下的接缝"。
        double effectiveSkirt = Math.Clamp(quad.Size * 0.10, 0.004, Math.Max(0.004, skirtFraction));
        double skirtDrop = quad.ArcLength(surface.MeanRadius) * effectiveSkirt;
        int stride = res + 1;
        int mainCount = stride * stride;

        // 工作缓冲。放在这里分配（每帧一个 ~15 KB 的 Gen0 数组）比跨帧缓存简单，
        // 实测 GC 压力可以忽略；真到需要时再上池化。
        var positions = new Double3[mainCount];
        var colors = new Float3[mainCount];

        // ── 第一遍：位置与颜色 ──
        //
        // ⚠️ ±Y 两个面的基向量手性与其他四个面相反（axis × right = −up），
        // 直接用同一套网格绕序会得到"法线朝内 + 被背面剔除"，表现为**两极附近的地形整块消失**。
        //
        // 修法是沿 u **反向**（不是交换 u/v）：
        //   · du 变成 −right，cross(−right, up) = +axis → 法线朝外；
        //   · 三角形在参数空间的绕向也跟着反，正面重新朝外。
        // 只交换 u/v 会让法线翻正但绕序仍是背面，照样被剔除。
        bool flipU = quad.Face is 2 or 3;

        // 顶点间距（弧度）。粗 LOD 用它预滤波高度：一像素 4.5 km 的高度图被 16 个顶点横跨几十公里
        // 直接点采样，山峰会随机落在某些顶点上变成尖刺——远处球缘和山脊因此是锯齿。
        double footprint = VertexFootprint(quad, res);

        for (int r = 0; r <= res; r++)
        {
            for (int c = 0; c <= res; c++)
            {
                double u = flipU
                    ? quad.U1 - quad.Size * ((double)c / res)
                    : quad.U0 + quad.Size * ((double)c / res);

                double v = quad.V0 + quad.Size * ((double)r / res);

                Double3 direction = CubeSphere.ToDirection(quad.Face, u, v);
                int i = r * stride + c;
                bool corner = (r == 0 || r == res) && (c == 0 || c == res);

                // Corners stay unfiltered so the same corner has one position across every LOD that touches it.
                // Filtering depends on a patch's vertex spacing, so a filtered corner would differ between the
                // fine and coarse sides of a seam even though both sit on the same cube-sphere direction.
                positions[i] = direction * (corner
                    ? surface.RadiusAt(direction)
                    : surface.RadiusAtFiltered(direction, footprint));
                colors[i] = surface.ColorAt(direction);
            }
        }

        // ── 第二遍：法线（邻点差分）+ 写入主体顶点 ──
        for (int r = 0; r <= res; r++)
        {
            for (int c = 0; c <= res; c++)
            {
                int i = r * stride + c;

                // 内部用邻点差分；边界改用高度场中心差分（NormalAt）。
                //
                // 为什么边界不能继续用单侧差分：相邻两个 patch 各用自己一侧的
                // 单侧差分，算出的法线在公共边上必然不同（误差 O(格距)）。
                // 两个 patch 的顶点位置完全重合，法线却不一致，光照就在缝上断开——
                // 画面上是一条贯穿地形的暗线/亮线，LOD 深度不同的边界尤其明显。
                // NormalAt 只依赖方向，两侧算出来的是同一个法线，缝就消失了。
                bool boundary = r == 0 || r == res || c == 0 || c == res;
                bool corner = (r == 0 || r == res) && (c == 0 || c == res);

                Double3 normal;

                if (corner)
                {
                    // Four patches at different LODs can share this corner. Its normal has to come from the raw
                    // height field (not any patch's footprint-filtered gradient) for all four to agree.
                    normal = surface.NormalAt(positions[i].Normalized);
                }
                else if (boundary)
                {
                    normal = FilteredNormal(surface, positions[i].Normalized, footprint);
                }
                else
                {
                    Double3 du = positions[r * stride + c + 1] - positions[r * stride + c - 1];
                    Double3 dv = positions[(r + 1) * stride + c] - positions[(r - 1) * stride + c];

                    // du 沿 +u（right）、dv 沿 +v（up），right × up = 朝外。
                    normal = Double3.Cross(du, dv).Normalized;
                }

                // 坡度明暗：越陡越暗。与太阳方向无关——低轨看地形时，
                // 光可能几乎顺着坡面照过来（半兰伯特会把明暗压平），
                // 没有这层调制，山脉在画面上就是一块均匀的绿色。
                double steepness = 1.0 - Math.Clamp(Double3.Dot(normal, positions[i].Normalized), -1.0, 1.0);
                float slopeTint = (float)(1.0 - Math.Clamp(steepness * 2.2, 0.0, 0.32));

                destination[i] = new MeshVertex(
                    ToMeshPosition(positions[i]),
                    (Float3)normal,
                    new Float3(colors[i].X * slopeTint, colors[i].Y * slopeTint, colors[i].Z * slopeTint));
            }
        }

        // ── 边吸附缝合 ──
        // 细侧边界顶点吸附到粗侧边的折线上，位置/颜色/法线全部按粗侧插值。
        // 这样相邻 LOD 的公共边是**同一组线段**，不再有 T 形缝，也没有色带。
        if (leaves is not null)
            SnapBoundaryToCoarserNeighbors(surface, quad, res, positions, colors, destination, leaves, anchor, relative);

        // ── 四条裙边 ──
        // 复用它所在边界上的位置 / 法线 / 颜色，只把点沿径向拉低。
        // 位置必须严格在边界的正下方：偏一点就会在画面上看到一圈错位的暗边。
        int cursor = mainCount;

        Span<(int u, int v)> SkirtEdge(int edge) => edge switch
        {
            0 => Enumerable.Range(0, res + 1).Select(c => (c, 0)).ToArray(),
            1 => Enumerable.Range(0, res + 1).Select(c => (c, res)).ToArray(),
            2 => Enumerable.Range(0, res + 1).Select(r => (0, r)).ToArray(),
            _ => Enumerable.Range(0, res + 1).Select(r => (res, r)).ToArray(),
        };

        for (int edge = 0; edge < 4; edge++)
        {
            foreach ((int c, int r) in SkirtEdge(edge))
            {
                int boundary = r * stride + c;
                Double3 position = positions[boundary];
                double drop = skirtDrop;

                // 沿径向（位置方向）拉低，而不是沿法线——法线在陡坡上是斜的，
                // 沿法线拉低会让裙边横着钻进地形。
                destination[cursor++] = new MeshVertex(
                    ToMeshPosition(position * (1.0 - drop / position.Length)),
                    (Float3)MakeSkirtNormal(destination, r * stride + c, stride, res),
                    colors[boundary]);
            }
        }
    }

    /// <summary>一个网格顶点的角距（弧度）：patch 覆盖 Size·π/4 弧度，均分给 res 段。</summary>
    private static double VertexFootprint(in TerrainQuad quad, int res) =>
        Math.Max(quad.Size * (Math.PI * 0.25) / Math.Max(res, 1), 1.0e-7);

    /// <summary>
    /// 与 <see cref="TerrainPatchMesh.WriteVertices" /> 同口径的法线：高度和差分步长都按该 patch 的
    /// 顶点足迹预滤波。边界顶点不能用裸 <see cref="TerrainSurface.NormalAt" />——粗 LOD 的边界会因此
    /// 带上与内部（已预滤波的邻点差分）不一致的高频法线，公共边上出现一条亮/暗线。
    /// </summary>
    private static Double3 FilteredNormal(TerrainSurface surface, Double3 direction, double footprint)
    {
        Double3 d = direction.Normalized;
        double texelAngle = Math.PI * 2.0 / surface.HeightMap.Width;
        double epsilon = Math.Max(footprint * 0.75, texelAngle * 0.75);
        (Double3 east, Double3 north) = TerrainSurface.TangentBasis(d);
        double step = Math.Max(surface.MeanRadius * epsilon, 1.0e-3);

        double radiusEast = surface.RadiusAtFiltered((d + (east * epsilon)).Normalized, footprint);
        double radiusWest = surface.RadiusAtFiltered((d - (east * epsilon)).Normalized, footprint);
        double radiusNorth = surface.RadiusAtFiltered((d + (north * epsilon)).Normalized, footprint);
        double radiusSouth = surface.RadiusAtFiltered((d - (north * epsilon)).Normalized, footprint);

        double slopeEast = (radiusEast - radiusWest) / (2.0 * step);
        double slopeNorth = (radiusNorth - radiusSouth) / (2.0 * step);

        return (d - (east * slopeEast) - (north * slopeNorth)).Normalized;
    }

    /// <summary>裙边法线取它对应边界顶点的法线（位置网格已写好，直接读）。</summary>
    private static Float3 MakeSkirtNormal(Span<MeshVertex> destination, int boundaryIndex, int stride, int res)
        => destination[boundaryIndex].Normal;

    // ─────────────────────────────────────────────────────────
    // 边吸附缝合
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 四条边上"更粗邻居"的深度签名：每条边 4 bit，没有更粗邻居记 15。
    ///
    /// <see cref="WriteVertices"/> 的边吸附结果只取决于这四条边的邻居深度——
    /// 邻居变粗/变细/变成同深度，吸附折线就会不同。缓存用这个签名判断旧网格能否复用。
    /// （最大深度 9，15 不会与真实深度冲突。）
    /// </summary>
    public static int CoarseNeighborSignature(
        TerrainSurface surface,
        in TerrainQuad quad,
        IReadOnlyList<TerrainQuad> leaves)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(leaves);

        int signature = 0;

        for (int edge = 0; edge < 4; edge++)
        {
            int depth = TryFindCoarserNeighbor(surface, quad, edge, leaves, out TerrainQuad neighbor)
                ? neighbor.Depth
                : 15;

            signature |= (depth & 0xF) << (edge * 4);
        }

        return signature;
    }

    /// <summary>
    ///     与 <see cref="CoarseNeighborSignature(TerrainSurface, in TerrainQuad, IReadOnlyList{TerrainQuad})" />
    ///     相同，但用 <see cref="TerrainLeafIndex" /> 做邻居查找（每次查询 O(深度) 而不是 O(叶子数)）。
    ///     贴地时每帧约 1000 块 × 4 条边都要算签名，线性扫叶子列表会让 patch 准备吃掉 10 ms；索引版约 0.3 ms。
    /// </summary>
    public static int CoarseNeighborSignature(
        TerrainSurface surface,
        in TerrainQuad quad,
        TerrainLeafIndex index)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(index);

        int signature = 0;

        for (int edge = 0; edge < 4; edge++)
        {
            int depth = TryFindCoarserNeighbor(surface, quad, edge, index, out TerrainQuad neighbor)
                ? neighbor.Depth
                : 15;

            signature |= (depth & 0xF) << (edge * 4);
        }

        return signature;
    }

    /// <summary>
    /// 把本块四条边中"邻居更粗"的那些边，吸附到邻居边的折线上。
    ///
    /// 为什么不做受限四叉树 + 三角扇：那需要邻居深度、公共边重排索引，
    /// 还得保证 2:1 平衡。吸附法达到同样的"无缝"结果，但只改顶点：
    ///   · 细侧边界顶点的位置 → 粗侧边折线上最近点；
    ///   · 颜色/法线 → 粗侧同一段的线性插值。
    /// 两侧公共边因此是**同一组线段、同一组颜色**，没有 T 形缝，也没有色带。
    /// 粗侧不需要改，细侧被拉过去——视觉上只损失公共边一条极窄的细节带。
    /// </summary>
    /// <summary>
    ///     块锚点（双精度、米、行星中心为原点）：用块的 (U0, V0) 角点方向乘裸半径 <see cref="TerrainSurface.RadiusAt" />。
    ///     只取决于块本身，与顶点网格是否重建无关，缓存命中与重建两帧拿到同一个值。
    ///     传给 <see cref="WriteVertices" /> 的 <c>anchorOverride</c> 让顶点位置以它为原点写进 float32。
    /// </summary>
    public static Double3 AnchorFor(TerrainSurface surface, in TerrainQuad quad)
    {
        ArgumentNullException.ThrowIfNull(surface);

        Double3 direction = CubeSphere.ToDirection(quad.Face, quad.U0, quad.V0);
        return direction * surface.RadiusAt(direction);
    }

    private static void SnapBoundaryToCoarserNeighbors(
        TerrainSurface surface,
        in TerrainQuad quad,
        int res,
        Double3[] positions,
        Float3[] colors,
        Span<MeshVertex> destination,
        IReadOnlyList<TerrainQuad> leaves,
        in Double3 anchor,
        bool relative)
    {
        var edgeIds = new int[4];
        var depths = new int[4];
        int count = 0;

        for (int edge = 0; edge < 4; edge++)
        {
            if (!TryFindCoarserNeighbor(surface, quad, edge, leaves, out TerrainQuad neighbor)) continue;

            edgeIds[count] = edge;
            depths[count] = neighbor.Depth;
            count++;
        }

        // 粗邻居最后处理（深度数值越小越粗）：角点归最粗的那条边，
        // 避免两条边互相覆盖后留下小缝。所以按 depth 从大到小排。
        for (int i = 0; i < count - 1; i++)
        {
            for (int j = i + 1; j < count; j++)
            {
                if (depths[j] <= depths[i]) continue;

                (depths[i], depths[j]) = (depths[j], depths[i]);
                (edgeIds[i], edgeIds[j]) = (edgeIds[j], edgeIds[i]);
            }
        }

        for (int i = 0; i < count; i++)
        {
            int edge = edgeIds[i];

            // 重新查一次：排序只换了 edge id，邻居本身没变。
            if (!TryFindCoarserNeighbor(surface, quad, edge, leaves, out TerrainQuad neighbor)) continue;

            int neighborEdge = PickFacingEdge(surface, neighbor, quad, edge, out _);
            BuildCoarseEdge(
                surface, neighbor, neighborEdge, res,
                out Double3[] edgePositions,
                out Float3[] edgeColors,
                out Double3[] edgeNormals);

            // Face 2/3 reverse u in the vertex grid (flipU, see WriteVertices), so the physical U0 edge
            // lives in column res there and U1 in column 0. EdgeEndpoints and the neighbour probe always
            // use physical (u,v) directions; using fixed columns here moved the wrong boundary on half
            // the planet and left the real one unsnapped.
            bool flipU = quad.Face is 2 or 3;
            int firstColumn = flipU ? res : 0;
            int lastColumn = flipU ? 0 : res;

            for (int k = 0; k <= res; k++)
            {
                int index = edge switch
                {
                    0 => k,                        // 南：r=0
                    1 => res * (res + 1) + k,      // 北：r=res
                    2 => (k * (res + 1)) + firstColumn,   // 西：U0
                    _ => (k * (res + 1)) + lastColumn,    // 东：U1
                };

                Double3 originalPosition = positions[index];

                SnapToPolyline(
                    originalPosition,
                    edgePositions,
                    edgeColors,
                    edgeNormals,
                    out Double3 snappedPosition,
                    out Float3 snappedColor,
                    out Double3 snappedNormal);

                // 安全阀：2:1 平衡后正常位移只有矢高量级（几十米），
                // 2% 弧长已经足够宽裕。超过它说明邻居判断错了，
                // 宁可留缝也不能把顶点拉出去——那就是横穿地形的黑色长条。
                if ((snappedPosition - originalPosition).Length > quad.ArcLength(surface.MeanRadius) * 0.02)
                    continue;

                positions[index] = snappedPosition;
                colors[index] = snappedColor;
                destination[index] = new MeshVertex(
                    relative ? (Float3)(snappedPosition - anchor) : (Float3)snappedPosition,
                    (Float3)snappedNormal,
                    snappedColor);
            }
        }
    }

    private static bool TryFindCoarserNeighbor(
        TerrainSurface surface,
        in TerrainQuad quad,
        int edge,
        IReadOnlyList<TerrainQuad> leaves,
        out TerrainQuad neighbor)
    {
        neighbor = default;

        (double u, double v) = EdgeMidpoint(quad, edge);
        double delta = Math.Max(quad.Size * 0.25, 1e-6);

        // 只探两档。继续放大 delta 会跨过邻居、落到不相邻的块上，
        // 吸附过去就是一根横穿地形的黑色长条（踩过）。
        for (int attempt = 0; attempt < 2; attempt++, delta *= 2.0)
        {
            Double3 probe = edge switch
            {
                0 => CubeSphere.ToDirection(quad.Face, u, quad.V0 - delta),
                1 => CubeSphere.ToDirection(quad.Face, u, quad.V1 + delta),
                2 => CubeSphere.ToDirection(quad.Face, quad.U0 - delta, v),
                _ => CubeSphere.ToDirection(quad.Face, quad.U1 + delta, v),
            };

            TerrainQuad? found = TerrainLod.FindLeaf(leaves, probe);

            if (found is not { } candidate || candidate == quad) continue;

            // 深度数值越小越粗。只处理"邻居更粗"，细邻居会自己吸过来。
            if (candidate.Depth >= quad.Depth) return false;

            // 命中粗块还不够：它必须真的贴着这条边。
            // 用我方边的**两个端点**到邻居四条边的距离验证——只看中点会在角点误判：
            // 垂直的那条边也经过同一个角，中点距离很近，但整条边方向完全不同。
            PickFacingEdge(surface, candidate, quad, edge, out double distance);

            if (distance > quad.ArcLength(surface.MeanRadius) * 0.5)
                return false;

            neighbor = candidate;
            return true;
        }

        return false;
    }

    private static bool TryFindCoarserNeighbor(
        TerrainSurface surface,
        in TerrainQuad quad,
        int edge,
        TerrainLeafIndex index,
        out TerrainQuad neighbor)
    {
        neighbor = default;

        (double u, double v) = EdgeMidpoint(quad, edge);
        double delta = Math.Max(quad.Size * 0.25, 1e-6);

        // 同列表版：只探两档，继续放大 delta 会跨过邻居落到不相邻的块上。
        for (int attempt = 0; attempt < 2; attempt++, delta *= 2.0)
        {
            Double3 probe = edge switch
            {
                0 => CubeSphere.ToDirection(quad.Face, u, quad.V0 - delta),
                1 => CubeSphere.ToDirection(quad.Face, u, quad.V1 + delta),
                2 => CubeSphere.ToDirection(quad.Face, quad.U0 - delta, v),
                _ => CubeSphere.ToDirection(quad.Face, quad.U1 + delta, v),
            };

            TerrainQuad? found = index.FindLeaf(probe);

            if (found is not { } candidate || candidate == quad) continue;
            if (candidate.Depth >= quad.Depth) return false;

            PickFacingEdge(surface, candidate, quad, edge, out double distance);
            if (distance > quad.ArcLength(surface.MeanRadius) * 0.5)
                return false;

            neighbor = candidate;
            return true;
        }

        return false;
    }

    private static (double U, double V) EdgeMidpoint(in TerrainQuad quad, int edge) => edge switch
    {
        0 => (quad.U0 + quad.Size * 0.5, quad.V0),
        1 => (quad.U0 + quad.Size * 0.5, quad.V1),
        2 => (quad.U0, quad.V0 + quad.Size * 0.5),
        _ => (quad.U1, quad.V0 + quad.Size * 0.5),
    };

    /// <summary>
    /// 邻居的哪条边朝着我们：按"我方边中点到邻居四条边（线段）的距离"选最近的。
    ///
    /// 不能用四条边中点的方向点积：当我们的边只占邻居边的一小段（或靠近角点）时，
    /// 对边的中点方向也可能更接近，结果吸到对边去，拉出横穿地形的长条。
    /// </summary>
    private static int PickFacingEdge(
        TerrainSurface surface,
        in TerrainQuad neighbor,
        in TerrainQuad quad,
        int quadEdge,
        out double distance)
    {
        (double ou0, double ov0, double ou1, double ov1) = EdgeEndpoints(quad, quadEdge);

        // This is only a proximity heuristic (an edge counts as facing when its endpoints are within half a
        // patch arc), so raw radius is plenty; the mesh itself uses the footprint-filtered radius.
        Double3 d0 = CubeSphere.ToDirection(quad.Face, ou0, ov0);
        Double3 d1 = CubeSphere.ToDirection(quad.Face, ou1, ov1);
        Double3 ourA = d0 * surface.RadiusAt(d0);
        Double3 ourB = d1 * surface.RadiusAt(d1);

        int best = 0;
        double bestDistance = double.MaxValue;

        for (int edge = 0; edge < 4; edge++)
        {
            (double au, double av, double bu, double bv) = EdgeEndpoints(neighbor, edge);

            Double3 da = CubeSphere.ToDirection(neighbor.Face, au, av);
            Double3 db = CubeSphere.ToDirection(neighbor.Face, bu, bv);

            Double3 a = da * surface.RadiusAt(da);
            Double3 b = db * surface.RadiusAt(db);

            // 两端都要贴线；取较大的那个距离作为这条候选边的误差。
            double candidate = Math.Max(
                PointSegmentDistance(ourA, a, b),
                PointSegmentDistance(ourB, a, b));

            if (candidate >= bestDistance) continue;

            bestDistance = candidate;
            best = edge;
        }

        distance = bestDistance;
        return best;
    }

    private static double PointSegmentDistance(Double3 point, Double3 a, Double3 b)
    {
        Double3 ab = b - a;
        double lengthSquared = ab.LengthSquared;

        double t = lengthSquared > 1e-12
            ? Math.Clamp(Double3.Dot(point - a, ab) / lengthSquared, 0.0, 1.0)
            : 0.0;

        return (point - (a + ab * t)).Length;
    }

    /// <summary>把邻居的一条边采样成 res+1 个顶点（位置/颜色/法线），与它自己的网格一致。</summary>
    private static void BuildCoarseEdge(
        TerrainSurface surface,
        in TerrainQuad neighbor,
        int edge,
        int res,
        out Double3[] positions,
        out Float3[] colors,
        out Double3[] normals)
    {
        positions = new Double3[res + 1];
        colors = new Float3[res + 1];
        normals = new Double3[res + 1];

        (double au, double av, double bu, double bv) = EdgeEndpoints(neighbor, edge);
        double footprint = VertexFootprint(neighbor, res);

        for (int k = 0; k <= res; k++)
        {
            double t = (double)k / res;
            double u = au + (bu - au) * t;
            double v = av + (bv - av) * t;

            Double3 direction = CubeSphere.ToDirection(neighbor.Face, u, v);
            bool corner = k == 0 || k == res;
            positions[k] = direction * (corner
                ? surface.RadiusAt(direction)
                : surface.RadiusAtFiltered(direction, footprint));
            colors[k] = surface.ColorAt(direction);
            normals[k] = corner
                ? surface.NormalAt(direction)
                : FilteredNormal(surface, direction, footprint);
        }
    }

    private static (double Au, double Av, double Bu, double Bv) EdgeEndpoints(in TerrainQuad quad, int edge) => edge switch
    {
        0 => (quad.U0, quad.V0, quad.U1, quad.V0),   // 南
        1 => (quad.U0, quad.V1, quad.U1, quad.V1),   // 北
        2 => (quad.U0, quad.V0, quad.U0, quad.V1),   // 西
        _ => (quad.U1, quad.V0, quad.U1, quad.V1),   // 东
    };

    /// <summary>最近点吸附：位置取折线上最近点，颜色/法线取同一段的插值。</summary>
    private static void SnapToPolyline(
        Double3 point,
        Double3[] positions,
        Float3[] colors,
        Double3[] normals,
        out Double3 snappedPosition,
        out Float3 snappedColor,
        out Double3 snappedNormal)
    {
        int bestSegment = 0;
        double bestFraction = 0.0;
        double bestDistance = double.MaxValue;

        for (int k = 0; k < positions.Length - 1; k++)
        {
            Double3 a = positions[k];
            Double3 ab = positions[k + 1] - a;
            double lengthSquared = ab.LengthSquared;

            double fraction = lengthSquared > 1e-12
                ? Math.Clamp(Double3.Dot(point - a, ab) / lengthSquared, 0.0, 1.0)
                : 0.0;

            Double3 candidate = a + ab * fraction;
            double distance = (point - candidate).LengthSquared;

            if (distance >= bestDistance) continue;

            bestDistance = distance;
            bestSegment = k;
            bestFraction = fraction;
        }

        Double3 start = positions[bestSegment];
        Double3 direction = positions[bestSegment + 1] - start;
        snappedPosition = start + direction * bestFraction;

        Float3 c0 = colors[bestSegment];
        Float3 c1 = colors[bestSegment + 1];
        float t = (float)bestFraction;
        snappedColor = new Float3(
            c0.X + (c1.X - c0.X) * t,
            c0.Y + (c1.Y - c0.Y) * t,
            c0.Z + (c1.Z - c0.Z) * t);

        snappedNormal = (normals[bestSegment] + (normals[bestSegment + 1] - normals[bestSegment]) * bestFraction).Normalized;
    }

    /// <summary>
    /// 索引表。只依赖分辨率，所有 patch 共用，建一次即可。
    ///
    /// 绕序统一为"从球外看逆时针"，与 <see cref="ProceduralMesh.Sphere"/> 一致——
    /// 这样地形可以直接走星球那条管线（关深度、剔背面），不必单独改状态。
    /// </summary>
    public static int[] BuildIndices(int resolution)
    {
        int res = Math.Max(1, resolution);
        int stride = res + 1;
        int mainCount = stride * stride;

        var indices = new int[IndexCount(res)];
        int cursor = 0;

        void Tri(int a, int b, int c)
        {
            indices[cursor++] = a;
            indices[cursor++] = b;
            indices[cursor++] = c;
        }

        // ── 主体 ──
        for (int r = 0; r < res; r++)
        {
            for (int c = 0; c < res; c++)
            {
                int a = r * stride + c;
                int b = a + 1;
                int cc = (r + 1) * stride + c;
                int d = cc + 1;

                // 绕序：a → b → d 与 a → d → cc。
                // 用参数平面想：u 沿 right、v 沿 up，而 right × up = axis（朝球外），
                // 所以 "先走 u 再走 v" 的那条路径从外看是逆时针。
                // 反过来写（先走 v 再走 u）法线会朝球心，整颗星球会被背面剔除吃掉。
                Tri(a, b, d);
                Tri(a, d, cc);
            }
        }

        // ── 裙边 ──
        // 每条裙边是一个四边形长条：上沿是主体边界，下沿是裙边顶点。
        // 从 patch 外侧看过去，上沿在"远"、下沿在"近"，所以顺序是先下沿再上沿。
        //
        // 四条边**分开写**，不要塞进同一个 i 循环里交错写入——
        // 那样索引表的分区就变成"每 i 一组"，任何按边索引的检查都会错位
        // （调试时踩过：按边取三角形，取到的却是隔壁边的）。
        int south = mainCount;
        int north = mainCount + stride;
        int west = mainCount + 2 * stride;
        int east = mainCount + 3 * stride;

        // 南（外侧朝 −v）：k_i → k_{i+1} → s_{i+1} → s_i
        for (int i = 0; i < res; i++)
        {
            Tri(south + i, south + i + 1, i + 1);
            Tri(south + i, i + 1, i);
        }

        // 北（外侧朝 +v，绕序与南相反）：k_i → s_i → s_{i+1} → k_{i+1}
        for (int i = 0; i < res; i++)
        {
            int edge = res * stride + i;
            Tri(north + i, edge, edge + 1);
            Tri(north + i, edge + 1, north + i + 1);
        }

        // 西（外侧朝 −u）：k_i → s_i → s_{i+1} → k_{i+1}
        for (int i = 0; i < res; i++)
        {
            int edge = i * stride;
            Tri(west + i, edge, edge + stride);
            Tri(west + i, edge + stride, west + i + 1);
        }

        // 东（外侧朝 +u，绕序与西相反）：k_i → k_{i+1} → s_{i+1} → s_i
        for (int i = 0; i < res; i++)
        {
            int edge = i * stride + res;
            Tri(east + i, east + i + 1, edge + stride);
            Tri(east + i, edge + stride, edge);
        }

        return indices;
    }

    /// <summary>便利方法：一次生成完整网格（测试与小规模使用）。</summary>
    public static MeshData Build(TerrainSurface surface, in TerrainQuad quad, int resolution, double skirtFraction)
    {
        var vertices = new MeshVertex[VertexCount(resolution)];
        WriteVertices(surface, quad, resolution, skirtFraction, vertices);

        return new MeshData(vertices, BuildIndices(resolution));
    }
}
