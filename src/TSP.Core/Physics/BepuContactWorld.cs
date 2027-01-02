using TSP.Core.Parts;
using TSP.Core.Terrain;

namespace TSP.Core.Physics;

/// <summary>
/// 兼容旧调用方的单刚体数值世界外观：实现就是 <see cref="LocalPhysicsWorld" /> 的数值模式
/// （同一个 Simulation、同一套地形瓦片、同一套接触回调）。多船模式（游戏主循环）直接使用
/// <see cref="LocalPhysicsWorld" />；这个类型只留给"纯数值体检"的单元测试引用旧构造签名。
/// </summary>
public sealed class BepuContactWorld : LocalPhysicsWorld
{
    public BepuContactWorld(TerrainSurface surface, double hullWidth, double hullHalfHeight)
        : base(surface, hullWidth, hullHalfHeight)
    {
    }

    public BepuContactWorld(TerrainSurface surface, VesselAssembly assembly, double propellantMass)
        : base(surface, assembly, propellantMass)
    {
    }
}
