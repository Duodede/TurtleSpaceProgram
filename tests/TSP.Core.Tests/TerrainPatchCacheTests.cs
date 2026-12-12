using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Rendering;
using TSP.Core.Terrain;

namespace TSP.Core.Tests;

/// <summary>
/// patch 网格缓存的契约测试。
///
/// 缓存错了不会崩，只会让画面"看起来对但悄悄用了旧地形"——
/// 典型症状是切到另一颗天体后地表还停留在旧贴图上。
/// 所以这里锁三件事：命中必须逐字段一致、失效条件必须真的失效、淘汰不能超容量。
/// </summary>
public sealed class TerrainPatchCacheTests
{
    private const int Resolution = 4;

    [Fact]
    public void EmptyCache_ShouldMiss()
    {
        TerrainSurface surface = MakeSurface();
        var cache = new TerrainPatchCache(Resolution);
        var destination = new MeshVertex[TerrainPatchMesh.VertexCount(Resolution)];
        var leaves = new List<TerrainQuad> { Patch() };

        cache.BeginFrame();

        Assert.False(cache.TryCopy(surface, Patch(), leaves, destination));
        Assert.Equal(0, cache.Hits);
        Assert.Equal(1, cache.Misses);
    }

    [Fact]
    public void StoredPatch_ShouldHitAndCopyIdenticalVertices()
    {
        TerrainSurface surface = MakeSurface();
        var cache = new TerrainPatchCache(Resolution);
        var leaves = new List<TerrainQuad> { Patch() };
        MeshVertex[] generated = Generate(surface, Patch(), leaves);
        var destination = new MeshVertex[generated.Length];

        cache.BeginFrame();
        cache.Store(surface, Patch(), leaves, generated);

        Assert.True(cache.TryCopy(surface, Patch(), leaves, destination));
        Assert.Equal(1, cache.Hits);

        for (int i = 0; i < generated.Length; i++)
        {
            Assert.Equal(generated[i].Position.X, destination[i].Position.X);
            Assert.Equal(generated[i].Position.Y, destination[i].Position.Y);
            Assert.Equal(generated[i].Position.Z, destination[i].Position.Z);
            Assert.Equal(generated[i].Normal.X, destination[i].Normal.X);
            Assert.Equal(generated[i].Normal.Y, destination[i].Normal.Y);
            Assert.Equal(generated[i].Normal.Z, destination[i].Normal.Z);
            Assert.Equal(generated[i].Color.X, destination[i].Color.X);
            Assert.Equal(generated[i].Color.Y, destination[i].Color.Y);
            Assert.Equal(generated[i].Color.Z, destination[i].Color.Z);
        }
    }

    [Fact]
    public void CoarserNeighborDepthChange_ShouldInvalidate()
    {
        // 边吸附结果取决于"邻居是否更粗、有多粗"。邻居从粗块换成同深度的块，
        // 缝合折线就变了——缓存必须跟着失效，否则公共边上留着旧折线的接缝。
        TerrainSurface surface = MakeSurface();
        TerrainQuad quad = Patch();
        var withCoarse = new List<TerrainQuad>
        {
            quad,
            // 南侧一块更粗的（深度 2 对 3），覆盖 u[0,1] v[-1,0]。
            new TerrainQuad(0, 0.0, -1.0, 1.0, 2),
        };
        var withSameDepth = new List<TerrainQuad>
        {
            quad,
            // 南侧换成同深度块：不再有"更粗邻居"，不吸附。
            new TerrainQuad(0, 0.0, -0.5, 0.5, 3),
        };

        int coarseSignature = TerrainPatchMesh.CoarseNeighborSignature(surface, quad, withCoarse);
        int sameSignature = TerrainPatchMesh.CoarseNeighborSignature(surface, quad, withSameDepth);

        Assert.NotEqual(coarseSignature, sameSignature);

        var cache = new TerrainPatchCache(Resolution);
        MeshVertex[] vertices = Generate(surface, quad, withCoarse);
        var destination = new MeshVertex[vertices.Length];

        cache.BeginFrame();
        cache.Store(surface, quad, withCoarse, vertices);

        Assert.True(cache.TryCopy(surface, quad, withCoarse, destination));
        Assert.False(cache.TryCopy(surface, quad, withSameDepth, destination));
    }

    [Fact]
    public void DifferentSurface_ShouldInvalidate()
    {
        // 切换天体后地形贴图完全不同，旧顶点的颜色/高度都是错的。
        TerrainSurface first = MakeSurface();
        TerrainSurface second = MakeSurface();

        var cache = new TerrainPatchCache(Resolution);
        var leaves = new List<TerrainQuad> { Patch() };
        MeshVertex[] vertices = Generate(first, Patch(), leaves);
        var destination = new MeshVertex[vertices.Length];

        cache.BeginFrame();
        cache.Store(first, Patch(), leaves, vertices);

        Assert.False(cache.TryCopy(second, Patch(), leaves, destination));
    }

    [Fact]
    public void Trim_ShouldDropEntriesUnusedForTooLong()
    {
        TerrainSurface surface = MakeSurface();
        var cache = new TerrainPatchCache(Resolution, capacity: 64, staleFrames: 3);
        var leaves = new List<TerrainQuad> { Patch() };
        MeshVertex[] vertices = Generate(surface, Patch(), leaves);

        cache.BeginFrame();
        cache.Store(surface, Patch(), leaves, vertices);
        Assert.Equal(1, cache.Count);

        for (int i = 0; i < 5; i++) cache.BeginFrame();

        cache.Trim();

        Assert.Equal(0, cache.Count);
        Assert.True(cache.Evictions >= 1);
    }

    [Fact]
    public void Capacity_ShouldBoundEntryCount()
    {
        TerrainSurface surface = MakeSurface();
        var cache = new TerrainPatchCache(Resolution, capacity: 16, staleFrames: 10_000);
        var vertices = new MeshVertex[TerrainPatchMesh.VertexCount(Resolution)];

        for (int i = 0; i < 40; i++)
        {
            // 深度 5 的格距正好是 2/32 = 0.0625：U0 必须落在格点上，
            // 否则 KeyOf 的格点取整会把不同的块映射到同一个 key（测试就白测了）。
            var quad = new TerrainQuad(0, -1.0 + i * 0.0625, -1.0, 0.0625, 5);
            var leaves = new List<TerrainQuad> { quad };

            cache.BeginFrame();
            TerrainPatchMesh.WriteVertices(surface, quad, Resolution, 0.03, vertices, leaves);
            cache.Store(surface, quad, leaves, vertices);
        }

        Assert.True(cache.Count <= 16, $"条目数 {cache.Count} 超过容量 16");
        Assert.True(cache.Evictions >= 24);
    }

    [Fact]
    public void KeyOf_ShouldBeStableForSameQuad()
    {
        TerrainQuad quad = Patch();

        Assert.Equal(TerrainPatchCache.KeyOf(quad), TerrainPatchCache.KeyOf(Patch()));
        Assert.NotEqual(TerrainPatchCache.KeyOf(quad), TerrainPatchCache.KeyOf(quad.Child(0)));
    }

    [Fact]
    public void CachedFrame_ShouldMatchFreshBuild_OnRealLodLeaves()
    {
        // 端到端一致性：用真实的 LOD 选出来的叶子集合（含不同深度、相邻块、需要缝合的边），
        // 先全量生成一遍存进缓存，再让下一帧全部命中——两次结果必须逐顶点相同。
        // 这是"缓存不会改变画面"的最终证据，比单块测试更能抓住邻居交互的漏洞。
        TerrainSurface surface = MakeSurface();
        var settings = new TerrainLodSettings
        {
            MaxDepth = 3,
            SplitRatio = 1.0,
            PatchResolution = Resolution,
            MaxLeaves = 512,
        };

        var lod = new TerrainLodState();
        var leaves = new List<TerrainQuad>();
        Double3 observer = new Double3(0.0, 0.0, surface.MeanRadius + 200_000.0);

        lod.Select(surface, observer, settings, leaves);

        Assert.True(leaves.Count > 4, $"LOD 只选出 {leaves.Count} 个叶子，测试没有覆盖面");

        var cache = new TerrainPatchCache(Resolution, capacity: 1024, staleFrames: 100);
        var scratch = new MeshVertex[TerrainPatchMesh.VertexCount(Resolution)];
        var fresh = new List<MeshVertex[]>(leaves.Count);

        cache.BeginFrame();

        foreach (TerrainQuad leaf in leaves)
        {
            TerrainPatchMesh.WriteVertices(surface, leaf, Resolution, 0.03, scratch, leaves);
            fresh.Add((MeshVertex[])scratch.Clone());
            cache.Store(surface, leaf, leaves, scratch);
        }

        cache.BeginFrame();

        for (int i = 0; i < leaves.Count; i++)
        {
            Assert.True(cache.TryCopy(surface, leaves[i], leaves, scratch), $"第 {i} 块没有命中");

            MeshVertex[] expected = fresh[i];

            for (int v = 0; v < expected.Length; v++)
            {
                Assert.Equal(expected[v].Position.X, scratch[v].Position.X);
                Assert.Equal(expected[v].Position.Y, scratch[v].Position.Y);
                Assert.Equal(expected[v].Position.Z, scratch[v].Position.Z);
                Assert.Equal(expected[v].Normal.X, scratch[v].Normal.X);
                Assert.Equal(expected[v].Color.X, scratch[v].Color.X);
            }
        }
    }

    // ─────────────────────────────────────────────────────────

    private static TerrainQuad Patch() => new(Face: 0, U0: 0.0, V0: 0.0, Size: 0.5, Depth: 3);

    private static MeshVertex[] Generate(
        TerrainSurface surface,
        in TerrainQuad quad,
        IReadOnlyList<TerrainQuad> leaves)
    {
        var vertices = new MeshVertex[TerrainPatchMesh.VertexCount(Resolution)];

        TerrainPatchMesh.WriteVertices(surface, quad, Resolution, 0.03, vertices, leaves);

        return vertices;
    }

    private static TerrainSurface MakeSurface()
    {
        // 平坦球：几何量（弧长、吸附位移）可预测，缓存行为不被地形起伏干扰。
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
}
