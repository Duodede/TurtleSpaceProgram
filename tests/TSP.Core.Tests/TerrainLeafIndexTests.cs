using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Rendering;
using TSP.Core.Terrain;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 地形叶子空间索引的契约测试：结果必须与线性 <see cref="TerrainLod.FindLeaf" /> 完全一致，
/// 否则邻居对接与 patch 缓存校验会悄悄换错块；索引版缓存校验也必须与列表版给出相同结论。
/// </summary>
public sealed class TerrainLeafIndexTests
{
    private const int Resolution = 4;

    [Fact]
    public void Index_ShouldMatchLinearFindLeaf_OnRealLodLeaves()
    {
        TerrainSurface surface = MakeSurface();
        var settings = new TerrainLodSettings
        {
            MaxDepth = 5,
            SplitRatio = 0.5,
            PatchResolution = Resolution,
            MaxLeaves = 4096,
        };

        var state = new TerrainLodState();
        var leaves = new List<TerrainQuad>();
        Double3 observer = new(0.0, 0.0, surface.MeanRadius + 150.0);
        state.Select(surface, observer, settings, leaves);
        Assert.True(leaves.Count > 16, $"LOD 只选出 {leaves.Count} 个叶子，测试没有覆盖面");

        var index = new TerrainLeafIndex();
        index.Build(leaves);
        Assert.Equal(leaves.Count, index.Count);

        // 扫过整张立方球面（含面交界与格点边界附近），逐点与线性查找对比。
        int matched = 0;
        for (int face = 0; face < CubeSphere.FaceCount; face++)
        {
            const int steps = 23;
            for (int iu = 0; iu <= steps; iu++)
            {
                for (int iv = 0; iv <= steps; iv++)
                {
                    double u = -1.0 + (2.0 * iu / steps);
                    double v = -1.0 + (2.0 * iv / steps);
                    Double3 direction = CubeSphere.ToDirection(face, u, v);

                    TerrainQuad? expected = TerrainLod.FindLeaf(leaves, direction);
                    TerrainQuad? actual = index.FindLeaf(direction);

                    Assert.Equal(expected, actual);
                    if (actual is not null) matched++;
                }
            }
        }

        Assert.True(matched > 100, "索引查询几乎没命中，方向采样没有覆盖到叶子");
    }

    [Fact]
    public void IndexedCache_ShouldMatchListedCache_AcrossNeighborChanges()
    {
        TerrainSurface surface = MakeSurface();
        TerrainQuad quad = new(Face: 0, U0: 0.0, V0: 0.0, Size: 0.5, Depth: 3);
        var withCoarse = new List<TerrainQuad>
        {
            quad,
            new TerrainQuad(0, 0.0, -1.0, 1.0, 2),
        };
        var withSameDepth = new List<TerrainQuad>
        {
            quad,
            new TerrainQuad(0, 0.0, -0.5, 0.5, 3),
        };

        var coarseIndex = new TerrainLeafIndex();
        coarseIndex.Build(withCoarse);
        var sameIndex = new TerrainLeafIndex();
        sameIndex.Build(withSameDepth);

        Assert.Equal(
            TerrainPatchMesh.CoarseNeighborSignature(surface, quad, withCoarse),
            TerrainPatchMesh.CoarseNeighborSignature(surface, quad, coarseIndex)
        );
        Assert.Equal(
            TerrainPatchMesh.CoarseNeighborSignature(surface, quad, withSameDepth),
            TerrainPatchMesh.CoarseNeighborSignature(surface, quad, sameIndex)
        );

        var cache = new TerrainPatchCache(Resolution);
        var scratch = new MeshVertex[TerrainPatchMesh.VertexCount(Resolution)];
        TerrainPatchMesh.WriteVertices(surface, quad, Resolution, 0.03, scratch, withCoarse);

        cache.BeginFrame();
        cache.Store(surface, quad, coarseIndex, scratch);

        cache.BeginFrame();
        Assert.True(cache.TryMatch(surface, quad, coarseIndex));
        Assert.Equal(1, cache.Hits);
        // TryMatch 不应覆盖/依赖调用方的暂存区（命中路径不需要顶点数据）。
        scratch[0] = default;
        Assert.True(cache.TryMatch(surface, quad, coarseIndex));
        Assert.Equal(default(MeshVertex), scratch[0]);

        // 邻居从粗块换成同深度块 → 签名变化 → 必须失效。
        Assert.False(cache.TryMatch(surface, quad, sameIndex));
    }

    // ─────────────────────────────────────────────────────────

    private static TerrainSurface MakeSurface()
    {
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
