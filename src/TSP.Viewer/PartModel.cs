using Brutal.Numerics;
using TSP.Render;

namespace TSP.Viewer;

/// <summary>
///     One rocket part's models at every authored LOD level, ordered finest → coarsest
///     (LOD0 full detail, LOD1 ~50% triangles, LOD2 ~20% triangles). The coarser levels share the LOD0
///     textures and draw objects; when a LOD file is absent only the levels that exist are stored, and
///     <see cref="PartLodPolicy" /> clamps the selection to them.
/// </summary>
internal sealed class PartModel(GltfContent[] levels, float3 center, float radius)
{
    public GltfContent[] Levels { get; } = levels;

    public GltfContent Lod0 => Levels[0];

    /// <summary>Part-local centre of the LOD0 bounds (metres, part base at the origin).</summary>
    public float3 Center { get; } = center;

    /// <summary>Radius of the LOD0 bounding sphere around <see cref="Center" /> (metres).</summary>
    public float Radius { get; } = radius;
}