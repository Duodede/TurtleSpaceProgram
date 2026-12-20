using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Rendering;
using TSP.Core.Terrain;

namespace TSP.Core.Tests;

/// <summary>
/// 立方球、四叉树、patch 网格的契约测试。
///
/// 这一层错了，表现在画面上是：面与面之间一道发丝裂缝、地形整体被反面剔除
/// （看起来"整颗星球消失了"）、或者裙边露出黑洞。这些在 GPU 上几乎无法定位，
/// 只能在纯几何层面拦住。
/// </summary>
public sealed class TerrainMeshTests
{
    // ─────────────────────────────────────────────────────────
    // 立方球参数化
    // ─────────────────────────────────────────────────────────

    [Fact]
    public void CubeSphere_FaceCenter_ShouldEqualAxis()
    {
        AssertClose(Double3.UnitX, CubeSphere.ToDirection(0, 0, 0));
        AssertClose(-Double3.UnitX, CubeSphere.ToDirection(1, 0, 0));
        AssertClose(Double3.UnitY, CubeSphere.ToDirection(2, 0, 0));
        AssertClose(-Double3.UnitY, CubeSphere.ToDirection(3, 0, 0));
        AssertClose(Double3.UnitZ, CubeSphere.ToDirection(4, 0, 0));
        AssertClose(-Double3.UnitZ, CubeSphere.ToDirection(5, 0, 0));
    }

    [Fact]
    public void CubeSphere_Corners_ShouldBeNormalizedDiagonal()
    {
        // 面角的参数是 (±1, ±1)，warp 后端点到 ±1，所以方向应是轴的归一化对角。
        Double3 corner = CubeSphere.ToDirection(0, 1.0, 1.0);
        Double3 expected = new Double3(1, 1, -1).Normalized;

        AssertClose(expected, corner);
    }

    [Fact]
    public void CubeSphere_SharedEdges_ShouldCoincidePointByPoint()
    {
        // 这条是"面之间不能有裂缝"的唯一保证。
        // 做法：把 6 个面、4 条边、每条边上 8 个采样点全收集起来，
        // 然后要求**每一个点都被至少两个边共享**。共享边上的点如果两侧算出的方向不同，
        // 画面上就是一条贯穿星球的细缝；远处看不见，贴地时非常刺眼。
        const int samples = 8;

        var entries = new List<Double3>(CubeSphere.FaceCount * 4 * (samples + 1));

        for (int face = 0; face < CubeSphere.FaceCount; face++)
        {
            for (int edge = 0; edge < 4; edge++)
            {
                for (int k = 0; k <= samples; k++)
                {
                    double t = -1.0 + 2.0 * k / samples;

                    Double3 direction = edge switch
                    {
                        0 => CubeSphere.ToDirection(face, -1.0, t),
                        1 => CubeSphere.ToDirection(face, 1.0, t),
                        2 => CubeSphere.ToDirection(face, t, -1.0),
                        _ => CubeSphere.ToDirection(face, t, 1.0),
                    };

                    entries.Add(direction);
                }
            }
        }

        for (int i = 0; i < entries.Count; i++)
        {
            int matches = 0;

            for (int j = 0; j < entries.Count; j++)
            {
                if ((entries[i] - entries[j]).LengthSquared < 1e-18) matches++;
            }

            // 边上的内点由 2 条边共享（本面这条 + 邻面那条）；
            // 立方体的 8 个角点由 3 个面共享，每面各有 2 条边含它 → 共 6 次引用。
            // 出现 1 次就是裂缝，出现 4/5 次说明参数化重复了。
            Assert.InRange(matches, 2, 6);
        }
    }

    [Fact]
    public void CubeSphere_FromDirection_ShouldRoundTrip()
    {
        var random = new Random(5150);

        for (int i = 0; i < 400; i++)
        {
            Double3 direction = new Double3(
                random.NextDouble() * 2.0 - 1.0,
                random.NextDouble() * 2.0 - 1.0,
                random.NextDouble() * 2.0 - 1.0).Normalized;

            CubeSphere.FromDirection(direction, out int face, out double u, out double v);
            Double3 recovered = CubeSphere.ToDirection(face, u, v);

            AssertClose(direction, recovered, tolerance: 1e-9);
        }
    }

    // ─────────────────────────────────────────────────────────
    // 四叉树
    // ─────────────────────────────────────────────────────────

    [Fact]
    public void Quad_Children_ShouldTileParentExactly()
    {
        var random = new Random(77);

        for (int i = 0; i < 50; i++)
        {
            var parent = new TerrainQuad(
                Face: random.Next(CubeSphere.FaceCount),
                U0: random.NextDouble() * 2.0 - 1.0,
                V0: random.NextDouble() * 2.0 - 1.0,
                Size: 0.01 + random.NextDouble() * 0.5,
                Depth: 3);

            double covered = 0.0;

            for (int c = 0; c < 4; c++)
            {
                TerrainQuad child = parent.Child(c);

                Assert.Equal(parent.Face, child.Face);
                Assert.Equal(parent.Depth + 1, child.Depth);

                // 孩子必须完全落在父方块内。
                Assert.True(child.U0 >= parent.U0 - 1e-12 && child.U1 <= parent.U1 + 1e-12);
                Assert.True(child.V0 >= parent.V0 - 1e-12 && child.V1 <= parent.V1 + 1e-12);

                covered += child.Size * child.Size;
            }

            // 四个孩子的面积之和必须等于父方块。
            Assert.Equal(parent.Size * parent.Size, covered, 12);
        }
    }

    [Fact]
    public void Quad_Parent_ShouldInvertChild()
    {
        var random = new Random(1234);

        for (int i = 0; i < 100; i++)
        {
            int depth = random.Next(1, 9);
            double size = 2.0 / (1 << depth);

            // U0 必须落在父网格的整数格点上，否则"父节点"这个概念本身不成立
            // （随便一个 U0 = −0.37 的方块不属于任何标准父方块）。
            int cells = 1 << depth;
            int cellU = random.Next(0, cells);
            int cellV = random.Next(0, cells);

            var quad = new TerrainQuad(
                Face: random.Next(CubeSphere.FaceCount),
                U0: -1.0 + cellU * size,
                V0: -1.0 + cellV * size,
                Size: size,
                Depth: depth);

            for (int c = 0; c < 4; c++)
            {
                TerrainQuad child = quad.Child(c);

                Assert.Equal(quad.Face, child.Parent.Face);
                Assert.Equal(quad.Depth, child.Parent.Depth);
                Assert.Equal(quad.U0, child.Parent.U0, 12);
                Assert.Equal(quad.V0, child.Parent.V0, 12);
                Assert.Equal(quad.Size, child.Parent.Size, 12);
            }
        }
    }

    // ─────────────────────────────────────────────────────────
    // LOD 选择
    // ─────────────────────────────────────────────────────────

    [Fact]
    public void Lod_CloserObserver_ShouldGetFinerDetail()
    {
        TerrainSurface surface = MakeFlatSurface();
        var settings = new TerrainLodSettings { MaxDepth = 8, SplitRatio = 1.5, PatchResolution = 8 };
        var lowLeaves = new List<TerrainQuad>();
        var highLeaves = new List<TerrainQuad>();

        // 高空（1000 km）与低空（10 km）各选一次。
        TerrainLod.Select(surface, Double3.UnitX * (surface.MeanRadius + 1_000_000.0), settings, lowLeaves);
        TerrainLod.Select(surface, Double3.UnitX * (surface.MeanRadius + 10_000.0), settings, highLeaves);

        double lowAverageDepth = AverageDepth(lowLeaves);
        double highAverageDepth = AverageDepth(highLeaves);

        Assert.True(highAverageDepth > lowAverageDepth,
            $"低空应当更细：低空 {highLeaves.Count} 个叶子/平均深度 {highAverageDepth:F2}；" +
            $"高空 {lowLeaves.Count} 个叶子/平均深度 {lowAverageDepth:F2}");
    }

    [Fact]
    public void Lod_Leaves_ShouldNotOverlapWithinSameFace()
    {
        TerrainSurface surface = MakeFlatSurface();
        var settings = new TerrainLodSettings { MaxDepth = 7, SplitRatio = 1.5 };
        var leaves = new List<TerrainQuad>();

        TerrainLod.Select(surface, Double3.UnitX * (surface.MeanRadius + 200_000.0), settings, leaves);

        Assert.NotEmpty(leaves);

        // 同面内两两检查：要么完全不相交，要么其中一个严格包含另一个。
        // 不允许"部分重叠"——那说明父节点被当成了叶子却又展开了孩子，
        // 画面上是 z-fighting 造成的斑块闪烁。
        for (int i = 0; i < leaves.Count; i++)
        {
            for (int j = i + 1; j < leaves.Count; j++)
            {
                TerrainQuad a = leaves[i];
                TerrainQuad b = leaves[j];

                if (a.Face != b.Face) continue;

                bool disjoint = a.U1 <= b.U0 + 1e-12 || b.U1 <= a.U0 + 1e-12 ||
                                a.V1 <= b.V0 + 1e-12 || b.V1 <= a.V0 + 1e-12;

                bool aContainsB = a.U0 <= b.U0 + 1e-12 && a.U1 >= b.U1 - 1e-12 &&
                                  a.V0 <= b.V0 + 1e-12 && a.V1 >= b.V1 - 1e-12;

                bool bContainsA = b.U0 <= a.U0 + 1e-12 && b.U1 >= a.U1 - 1e-12 &&
                                  b.V0 <= a.V0 + 1e-12 && b.V1 >= a.V1 - 1e-12;

                Assert.True(disjoint || aContainsB || bContainsA,
                    $"方块部分重叠：{a} 与 {b}");
            }
        }
    }

    [Fact]
    public void Lod_FindLeaf_ShouldLocateContainingQuad()
    {
        TerrainSurface surface = MakeFlatSurface();
        var settings = new TerrainLodSettings { MaxDepth = 8, SplitRatio = 1.5 };
        var leaves = new List<TerrainQuad>();

        Double3 observer = Double3.UnitX * (surface.MeanRadius + 50_000.0);
        TerrainLod.Select(surface, observer, settings, leaves);

        // 视点正下方（+X 极点）必须能找到叶子。
        TerrainQuad? leaf = TerrainLod.FindLeaf(leaves, Double3.UnitX);

        Assert.NotNull(leaf);
        Assert.Equal(0, leaf!.Value.Face);
    }

    // ─────────────────────────────────────────────────────────
    // Patch 网格
    // ─────────────────────────────────────────────────────────

    [Fact]
    public void Patch_ShouldHaveExpectedVertexAndIndexCounts()
    {
        const int resolution = 8;

        Assert.Equal(9 * 9 + 4 * 9, TerrainPatchMesh.VertexCount(resolution));
        Assert.Equal((8 * 8 * 6) + (4 * 8 * 6), TerrainPatchMesh.IndexCount(resolution));

        TerrainSurface surface = MakeFlatSurface();
        MeshData mesh = TerrainPatchMesh.Build(surface, TerrainQuad.Root(0), resolution, 0.03);

        Assert.Equal(TerrainPatchMesh.VertexCount(resolution), mesh.Vertices.Length);
        Assert.Equal(TerrainPatchMesh.IndexCount(resolution), mesh.Indices.Length);
        Assert.Equal(TerrainPatchMesh.IndexCount(resolution) / 3, mesh.TriangleCount);
    }

    [Fact]
    public void Patch_CoreTriangles_ShouldFaceOutward()
    {
        // 绕序错了，整颗星球会被背面剔除直接吃掉——看起来像"地形没画出来"。
        const int resolution = 6;

        TerrainSurface surface = MakeFlatSurface();
        var quad = new TerrainQuad(Face: 0, U0: -0.5, V0: -0.5, Size: 0.4, Depth: 3);
        MeshData mesh = TerrainPatchMesh.Build(surface, quad, resolution, 0.03);

        int coreTriangles = resolution * resolution * 2;

        for (int t = 0; t < coreTriangles; t++)
        {
            Double3 a = ToDouble(mesh.Vertices[mesh.Indices[t * 3]].Position);
            Double3 b = ToDouble(mesh.Vertices[mesh.Indices[t * 3 + 1]].Position);
            Double3 c = ToDouble(mesh.Vertices[mesh.Indices[t * 3 + 2]].Position);

            Double3 normal = Double3.Cross(b - a, c - a);
            Double3 centroid = ((a + b + c) / 3.0).Normalized;

            Assert.True(Double3.Dot(normal, centroid) > 0.0,
                $"第 {t} 个主体三角形朝内，绕序错了（点积 {Double3.Dot(normal, centroid):E3}）");
        }
    }

    [Fact]
    public void Patch_SkirtTriangles_ShouldFaceOutward()
    {
        // 裙边是竖直的薄壁，法线与径向接近垂直，所以不能用"与径向点积"判断。
        // 改用"从 patch 中心指向该边中点"的切向作为外侧方向。
        const int resolution = 6;

        TerrainSurface surface = MakeFlatSurface();
        var quad = new TerrainQuad(Face: 0, U0: -0.5, V0: -0.5, Size: 0.4, Depth: 3);
        MeshData mesh = TerrainPatchMesh.Build(surface, quad, resolution, 0.03);

        Double3 center = quad.CenterDirection;

        // 每个三角形用它自己的重心判断"外侧"。
        // 不能用统一的边中点方向：角上的三角形真实外侧会偏出 45° 以上，
        // 拿轴对齐的方向去比，会把正确绕序判成错误。
        Double3 OutwardAt(Double3 centroid)
        {
            Double3 unit = centroid.Normalized;
            return (unit - center * Double3.Dot(unit, center)).Normalized;
        }

        int coreTriangles = resolution * resolution * 2;
        int perSkirt = resolution * 2;

        // 一次收集全部结果再断言：否则第一个失败的三角形会把后面三条边的信息挡住，
        // 而裙边的绕序往往是"某几条对、某几条反"，需要一次看全才知道规律。
        var wrong = new List<string>();

        for (int edge = 0; edge < 4; edge++)
        {
            int inward = 0;

            for (int t = 0; t < perSkirt; t++)
            {
                int triangle = coreTriangles + edge * perSkirt + t;

                Double3 a = ToDouble(mesh.Vertices[mesh.Indices[triangle * 3]].Position);
                Double3 b = ToDouble(mesh.Vertices[mesh.Indices[triangle * 3 + 1]].Position);
                Double3 c = ToDouble(mesh.Vertices[mesh.Indices[triangle * 3 + 2]].Position);

                Double3 normal = Double3.Cross(b - a, c - a);
                Double3 outward = OutwardAt((a + b + c) / 3.0);

                if (Double3.Dot(normal, outward) <= 0.0)
                {
                    inward++;
                    wrong.Add($"边{edge}#{t}:dot={Double3.Dot(normal, outward):E2}" +
                              $"(idx {mesh.Indices[triangle * 3]},{mesh.Indices[triangle * 3 + 1]},{mesh.Indices[triangle * 3 + 2]})");
                }
            }

            if (inward > 0) wrong.Add($"边 {edge} 有 {inward}/{perSkirt} 个三角形朝内");
        }

        Assert.True(wrong.Count == 0, "裙边绕序错误：" + string.Join("；", wrong));
    }

    [Fact]
    public void Patch_SkirtVertices_ShouldSitBelowSurface()
    {
        const int resolution = 4;

        TerrainSurface surface = MakeFlatSurface();
        var quad = new TerrainQuad(Face: 2, U0: -0.4, V0: -0.4, Size: 0.3, Depth: 2);
        MeshData mesh = TerrainPatchMesh.Build(surface, quad, resolution, 0.05);

        int stride = resolution + 1;
        int mainCount = stride * stride;

        for (int i = mainCount; i < mesh.Vertices.Length; i++)
        {
            Double3 skirt = ToDouble(mesh.Vertices[i].Position);
            Double3 direction = skirt.Normalized;

            double surfaceRadius = surface.RadiusAt(direction);

            Assert.True(skirt.Length < surfaceRadius,
                $"裙边顶点在球面之上：{skirt.Length:F3} ≥ {surfaceRadius:F3}");
        }
    }

    [Fact]
    public void Lod_State_ShouldHoldExpandedInsideHysteresisBand()
    {
        // 迟滞是"贴图闪烁"的解药：无状态选择在临界高度上逐帧翻转
        // （细分 ↔ 合并），顶点集合变化在无深度绘制下就是闪烁。
        // 持久化树让"收缩"需要比"展开"更大的高度变化——灰色地带维持现状。
        TerrainSurface surface = MakeFlatSurface();
        var settings = new TerrainLodSettings { MaxDepth = 4, SplitRatio = 1.5, PatchResolution = 8 };
        var probe = new List<TerrainQuad>();

        // 判据不能用 maxDepth：视点正下方的方块 dist 为负（观察者悬在它上方），
        // 按判据永远细分到底（物理正确）——maxDepth 永远不会归零。
        // 也不能用太偏的方向：低空时地平线只有几度，侧翼全被剔除。
        // 30° 侧翼在扫描高度范围内（3e5 ~ 9e5）始终可见，且深度随高度单调下降。
        Double3 flank = new Double3(Math.Cos(30.0 * Math.PI / 180.0), Math.Sin(30.0 * Math.PI / 180.0), 0.0);

        int FlankDepth()
        {
            TerrainQuad? leaf = TerrainLod.FindLeaf(probe, flank);
            return leaf?.Depth ?? 0;
        }

        // 从低到高扫出"无状态选择"的收缩临界高度（不硬编码，扫描出来的值更稳）。
        double critical = -1.0;
        var scan = new List<string>();

        for (double h = 300_000.0; h < surface.MeanRadius * 3.0; h *= 1.1)
        {
            TerrainLod.Select(surface, Double3.UnitX * (surface.MeanRadius + h), settings, probe);
            scan.Add($"{h / 1000.0:F0}km→{FlankDepth()}");

            if (FlankDepth() == 0)
            {
                critical = h;
                break;
            }
        }

        Assert.True(critical > 0, $"扫描范围内没有找到收缩临界高度。序列：{string.Join(", ", scan)}");

        var state = new TerrainLodState();
        var leaves = new List<TerrainQuad>();

        int StateFlankDepth()
        {
            TerrainQuad? leaf = TerrainLod.FindLeaf(leaves, flank);
            return leaf?.Depth ?? 0;
        }

        // 迟滞的直接验证：**有历史的收缩点必须晚于无历史的收缩点**。
        // （不能用 critical 的固定倍数当"带内点"——判据里的距离含常数项，
        // 高度的比例关系不等于判据的比例关系。）
        //
        // 先在临界高度下方站稳（已展开），然后逐步升高，记录有历史时真正收缩的高度。
        state.Select(surface, Double3.UnitX * (surface.MeanRadius + critical * 0.9), settings, leaves);
        Assert.True(StateFlankDepth() >= 1, "临界高度下方应当处于展开状态");

        double collapseWithState = -1.0;

        for (double h = critical * 0.95; h < surface.MeanRadius * 3.0; h *= 1.05)
        {
            state.Select(surface, Double3.UnitX * (surface.MeanRadius + h), settings, leaves);

            if (StateFlankDepth() == 0)
            {
                collapseWithState = h;
                break;
            }
        }

        Assert.True(collapseWithState > critical * 1.01,
            $"有历史的收缩点（{collapseWithState:F0}）应晚于无历史（{critical:F0}）——迟滞失效就是闪烁的来源");
    }

    // ─────────────────────────────────────────────────────────
    // 辅助
    // ─────────────────────────────────────────────────────────

    [Fact]
    public void HeightFilter_ShouldBeExactAtSubTexelFootprints_AndAverageCoarseOnes()
    {
        // A one-texel checkerboard is the worst case for point-sampling: adjacent samples flip between the
        // bottom (0 m) and the top (15 km) of the elevation range. A coarse patch vertex placed on this field
        // would randomly land on peaks or troughs — the saw-toothed planet limb seen from orbit. Filtering to
        // the vertex footprint has to shrink that swing towards the mean while leaving fine sampling exact.
        const int width = 64;
        const int height = 32;
        var pixels = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte value = (byte)((((x + y) & 1) == 0) ? 0 : 255);
                int offset = ((y * width) + x) * 4;
                pixels[offset] = value;
                pixels[offset + 1] = value;
                pixels[offset + 2] = value;
                pixels[offset + 3] = 255;
            }
        }

        var surface = new TerrainSurface(
            meanRadius: 1_000_000.0,
            heightMap: new PngImage(width, height, pixels),
            seaLevel: 0.0,
            maxElevation: 15_000.0,
            seaDepth: 0.0);

        Double3 direction = CubeSphere.ToDirection(0, 0.1, -0.2);
        double texelAngle = Math.PI * 2.0 / width;

        // Sub-texel footprint must be identical to the unfiltered radius (ground/near LOD is untouched).
        Assert.Equal(
            surface.RadiusAt(direction),
            surface.RadiusAtFiltered(direction, texelAngle * 0.25),
            6);

        // An 8-texel footprint averages the checkerboard: the raw radius is either 1,000,000 or 1,015,000,
        // while the filtered one lands around the mean elevation 0.5^1.8 * 15 km ≈ 4.3 km — never a spike.
        double filtered = surface.RadiusAtFiltered(direction, texelAngle * 8.0) - surface.MeanRadius;
        Assert.InRange(filtered, 1_000.0, 8_000.0);

        // Coarse patches use the same footprint as their vertex spacing, so a root patch (res 8) on this
        // surface gets the filtered radius at every vertex rather than the raw alternating one.
        var vertices = new MeshVertex[TerrainPatchMesh.VertexCount(8)];
        TerrainPatchMesh.WriteVertices(surface, TerrainQuad.Root(0), 8, 0.03, vertices);
        for (int i = 0; i < 81; i++)
        {
            double radius = ToDouble(vertices[i].Position).Length;
            Assert.InRange(radius - surface.MeanRadius, 1_000.0, 8_000.0);
        }
    }

    private static TerrainSurface MakeFlatSurface()
    {
        // 常数高度 = 完全平坦的球。几何问题应当在"平球"上暴露：
        // 一旦有地形起伏，就分不清异常是绕序错了还是高度算错了。
        const int size = 16;
        var pixels = new byte[size * size * 4];

        for (int i = 0; i < size * size; i++)
        {
            pixels[i * 4] = 128;
            pixels[i * 4 + 1] = 128;
            pixels[i * 4 + 2] = 128;
            pixels[i * 4 + 3] = 255;
        }

        return new TerrainSurface(
            meanRadius: 1_000_000.0,
            heightMap: new PngImage(size, size, pixels),
            seaLevel: 0.0,
            maxElevation: 5_000.0,
            seaDepth: 0.0);
    }

    [Fact]
    public void PatchNormals_ShouldPointOutward_OnAllSixFaces()
    {
        // ±Y 两个面的基向量手性相反。没有针对它们翻转绕序时，
        // 这两个面的法线朝内、被背面剔除 —— 画面上就是两极附近整块地形消失。
        TerrainSurface surface = MakeFlatSurface();
        var vertices = new MeshVertex[TerrainPatchMesh.VertexCount(8)];

        for (int face = 0; face < 6; face++)
        {
            TerrainPatchMesh.WriteVertices(surface, TerrainQuad.Root(face), 8, 0.03, vertices);

            // 只看主体中点：边界与裙边会掺入邻点差分，不参与这条断言。
            int middle = 4 * 9 + 4;

            Double3 normal = ToDouble(vertices[middle].Normal);
            Double3 radial = ToDouble(vertices[middle].Position).Normalized;

            Assert.True(Double3.Dot(normal, radial) > 0.9,
                $"面 {face} 的法线朝内（dot={Double3.Dot(normal, radial):F3}）");
        }
    }

    [Fact]
    public void PatchTriangles_ShouldFaceOutward_OnAllSixFaces()
    {
        // 法线朝外还不够：三角形绕序也必须朝外，否则 GPU 背面剔除会把整块面吃掉。
        // ±Y 面曾经因为只翻法线没翻绕序，极区出现大片空洞（露出底球）。
        TerrainSurface surface = MakeFlatSurface();
        const int res = 4;
        var vertices = new MeshVertex[TerrainPatchMesh.VertexCount(res)];
        int[] indices = TerrainPatchMesh.BuildIndices(res);

        for (int face = 0; face < 6; face++)
        {
            TerrainPatchMesh.WriteVertices(surface, TerrainQuad.Root(face), res, 0.03, vertices);

            // 主体三角形：res × res × 2 个，取中心那一个。
            int tri = (res / 2 * res + res / 2) * 6;
            Double3 a = ToDouble(vertices[indices[tri]].Position);
            Double3 b = ToDouble(vertices[indices[tri + 1]].Position);
            Double3 c = ToDouble(vertices[indices[tri + 2]].Position);

            Double3 geometricNormal = Double3.Cross(b - a, c - a);
            Assert.True(Double3.Dot(geometricNormal, a.Normalized) > 0.0,
                $"面 {face} 的三角形绕序朝内（dot={Double3.Dot(geometricNormal, a.Normalized):E2}）");
        }
    }

    [Fact]
    public void SelectedLeaves_ShouldBeTwoToOneBalanced()
    {
        TerrainSurface surface = MakeFlatSurface();
        var settings = new TerrainLodSettings
        {
            MaxDepth = 6,
            SplitRatio = 0.5,
            MaxLeaves = 4096,
            PatchResolution = 8,
        };

        var leaves = new List<TerrainQuad>();
        var state = new TerrainLodState();
        state.Select(surface, Double3.UnitX * (surface.MeanRadius + 10_000.0), settings, leaves);

        foreach (TerrainQuad quad in leaves)
        {
            for (int edge = 0; edge < 4; edge++)
            {
                Double3 probe = ProbeDirection(quad, edge);

                if (TerrainLod.FindLeaf(leaves, probe) is not { } neighbor || neighbor == quad)
                    continue;

                Assert.True(neighbor.Depth <= quad.Depth + 1,
                    $"叶子 {quad} 的邻居 {neighbor} 深度差超过 1");
            }
        }
    }

    private static Double3 ProbeDirection(in TerrainQuad quad, int edge)
    {
        double delta = Math.Max(quad.Size * 0.25, 1e-6);

        return edge switch
        {
            0 => CubeSphere.ToDirection(quad.Face, quad.CenterU, quad.V0 - delta),
            1 => CubeSphere.ToDirection(quad.Face, quad.CenterU, quad.V1 + delta),
            2 => CubeSphere.ToDirection(quad.Face, quad.U0 - delta, quad.CenterV),
            _ => CubeSphere.ToDirection(quad.Face, quad.U1 + delta, quad.CenterV),
        };
    }

    [Fact]
    public void FinePatchBoundary_ShouldSnapOntoCoarseEdge()
    {
        // 合成一张在公共边上起伏的高度图，否则平坦地形吸附前后位置一样，测不出东西。
        const int size = 64;
        var pixels = new byte[size * size * 4];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double dx = (x + 0.5) / size - 0.5;
                double dy = (y + 0.5) / size - 0.62;
                double bump = Math.Exp(-(dx * dx + dy * dy) * 900.0);
                byte gray = (byte)Math.Clamp(40 + bump * 200.0, 0, 255);

                int o = (y * size + x) * 4;
                pixels[o] = gray;
                pixels[o + 1] = gray;
                pixels[o + 2] = gray;
                pixels[o + 3] = 255;
            }
        }

        var surface = new TerrainSurface(
            1_000_000.0,
            new PngImage(size, size, pixels),
            seaLevel: 0.0,
            maxElevation: 12_000.0);

        // 粗块：face0 u[-1,0] v[-1,0]，depth1；细块贴着它的东边，占南半段。
        var coarse = new TerrainQuad(0, -1.0, -1.0, 1.0, 1);
        var fine = new TerrainQuad(0, 0.0, -1.0, 0.5, 2);
        var leaves = new[] { coarse, fine };

        const int res = 4;
        const int stride = res + 1;
        var coarseMesh = new MeshVertex[TerrainPatchMesh.VertexCount(res)];
        var unsnapped = new MeshVertex[TerrainPatchMesh.VertexCount(res)];
        var snapped = new MeshVertex[TerrainPatchMesh.VertexCount(res)];

        TerrainPatchMesh.WriteVertices(surface, coarse, res, 0.03, coarseMesh);
        TerrainPatchMesh.WriteVertices(surface, fine, res, 0.03, unsnapped);
        TerrainPatchMesh.WriteVertices(surface, fine, res, 0.03, snapped, leaves);

        double maxMove = 0.0;

        // 细块的西边：c=0, r=0..res
        for (int r = 0; r <= res; r++)
        {
            Double3 before = ToDouble(unsnapped[r * (res + 1)].Position);
            Double3 after = ToDouble(snapped[r * (res + 1)].Position);
            maxMove = Math.Max(maxMove, (after - before).Length);
        }

        Assert.True(maxMove > 1.0, $"细块边界没有吸附：最大位移 {maxMove:F3} m");

        // 吸附后的点必须落在粗块东边的折线上（粗块 res=4 段）。粗边内部按它自己的顶点足迹
        // 做了高度预滤波，所以要用实际生成的粗块网格，不能拿裸 RadiusAt 的 EdgePoint 当折线。
        var coarseEdge = new Double3[stride];
        for (int r = 0; r <= res; r++)
            coarseEdge[r] = ToDouble(coarseMesh[(r * stride) + res].Position);

        for (int r = 0; r <= res; r++)
        {
            Double3 point = ToDouble(snapped[r * stride].Position);
            double distance = double.MaxValue;

            for (int k = 0; k < res; k++)
                distance = Math.Min(distance, PointSegmentDistance(point, coarseEdge[k], coarseEdge[k + 1]));

            // Both sides agree to sub-centimetre; leave room for the metre-space float vertex quantisation.
            Assert.True(distance < 0.05,
                $"第 {r} 个边界点离粗边折线 {distance:F3} m");
        }
    }

    [Fact]
    public void FinePatchOnFlippedFace_ShouldSnapThePhysicalEdge()
    {
        // Face 2 reverses u in the vertex grid. The coarse patch is immediately west of the fine patch, so
        // the shared line is the fine patch's physical U1 edge (column 0 on this face) and the coarse patch's
        // physical U0 edge (column res on this face). Snapping must follow those physical edges, not assume
        // column 0 is always west.
        const int size = 64;
        var pixels = new byte[size * size * 4];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double dx = ((x + 0.5) / size) - 0.5;
                double dy = ((y + 0.5) / size) - 0.62;
                double bump = Math.Exp(-(dx * dx + dy * dy) * 900.0);
                byte gray = (byte)Math.Clamp(40 + (bump * 200.0), 0, 255);
                int offset = (y * size + x) * 4;
                pixels[offset] = gray;
                pixels[offset + 1] = gray;
                pixels[offset + 2] = gray;
                pixels[offset + 3] = 255;
            }
        }

        var surface = new TerrainSurface(
            1_000_000.0,
            new PngImage(size, size, pixels),
            seaLevel: 0.0,
            maxElevation: 12_000.0);

        var coarse = new TerrainQuad(2, 0.0, 0.0, 1.0, 1);
        var fine = new TerrainQuad(2, -0.5, 0.0, 0.5, 2);
        var leaves = new[] { coarse, fine };

        const int res = 4;
        const int stride = res + 1;
        var coarseMesh = new MeshVertex[TerrainPatchMesh.VertexCount(res)];
        var rawMesh = new MeshVertex[TerrainPatchMesh.VertexCount(res)];
        var snappedMesh = new MeshVertex[TerrainPatchMesh.VertexCount(res)];

        TerrainPatchMesh.WriteVertices(surface, coarse, res, 0.03, coarseMesh);
        TerrainPatchMesh.WriteVertices(surface, fine, res, 0.03, rawMesh);
        TerrainPatchMesh.WriteVertices(surface, fine, res, 0.03, snappedMesh, leaves);

        var coarseEdge = new Double3[stride];
        for (int r = 0; r <= res; r++)
            coarseEdge[r] = ToDouble(coarseMesh[(r * stride) + res].Position);

        double maxMove = 0.0;
        for (int r = 0; r <= res; r++)
        {
            int index = r * stride;
            Double3 before = ToDouble(rawMesh[index].Position);
            Double3 after = ToDouble(snappedMesh[index].Position);
            maxMove = Math.Max(maxMove, (after - before).Length);

            double distance = double.MaxValue;
            for (int k = 0; k < res; k++)
                distance = Math.Min(distance, PointSegmentDistance(after, coarseEdge[k], coarseEdge[k + 1]));

            Assert.True(distance < 0.05,
                $"Flipped-face seam vertex {r} sits {distance:F3} m off the coarse boundary polyline.");
        }

        Assert.True(maxMove > 1.0, $"The shared flipped-face edge was not snapped (max move {maxMove:F3} m).");

        // The world-space west edge (column res on this face) has no coarser neighbour and must stay put.
        for (int r = 0; r <= res; r++)
        {
            int index = (r * stride) + res;
            double untouched = (ToDouble(snappedMesh[index].Position) - ToDouble(rawMesh[index].Position)).Length;
            Assert.True(untouched < 1.0e-4,
                $"The opposite flipped-face edge moved by {untouched:F3} m.");
        }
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

    private static double AverageDepth(List<TerrainQuad> leaves)
    {
        double sum = 0.0;

        foreach (TerrainQuad quad in leaves) sum += quad.Depth;

        return leaves.Count > 0 ? sum / leaves.Count : 0.0;
    }

    private static Double3 ToDouble(Float3 value) => new(value.X, value.Y, value.Z);

    private static void AssertClose(Double3 expected, Double3 actual, double tolerance = 1e-9)
    {
        Assert.True((expected - actual).Length < tolerance,
            $"期望 {expected}，实际 {actual}（偏差 {(expected - actual).Length:E3}）");
    }
}
