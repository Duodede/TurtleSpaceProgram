namespace TSP.Core.Physics;

/// <summary>
/// 局部物理世界（物理气泡）的全部距离/预算参数。
///
/// 规则见 docs/physics/0002-free-collision-physics-world-plan.md §2.5：
///   · 气泡半径 <see cref="SimulationRadius" /> 之外不建刚体、不推进（解析轨道或冻结位姿）；
///   · 动态物体碰撞形状按到最近其它动态体的距离分三级 LOD（<see cref="DetailRadius" /> / <see cref="MidRadius" />）；
///   · 地形碰撞瓦片按到清醒刚体的距离分环，环带/admins 由 <see cref="TileResolution" /> 等控制；
///   · 每 tick 对静态碰撞体的增删上限（防止流式化尖峰）。
/// 全部字段都是"初始值"，P4 实测后可调；测试可注入小尺寸配置跑快测。
/// </summary>
public sealed class PhysicsBubbleSettings
{
    /// <summary>默认配置（按计划 §2.5 初值）。</summary>
    public static PhysicsBubbleSettings Default { get; } = new();

    /// <summary>气泡半径 Rs（m）：超出之后不持有 Bepu body（在轨的回到解析轨道，落地的冻结为零成本位姿）。</summary>
    public double SimulationRadius { get; set; } = 3000.0;

    /// <summary>LOD0 半径 Rd（m）：距最近其它动态体小于它的动态体用逐零件复合凸体。</summary>
    public double DetailRadius { get; set; } = 150.0;

    /// <summary>LOD1 半径 Rm（m）：150–800 m 用简化复合体；超过它到 Rs 用单凸包/柱近似。</summary>
    public double MidRadius { get; set; } = 800.0;

    /// <summary>退出迟滞（m）：气泡内物体离所有其它动态体超过 Rs 且无接触/点火，还要再多出这么多才会被摘掉。</summary>
    public double ReleaseHysteresis { get; set; } = 200.0;

    /// <summary>进入气泡前的预测余量（m）：净空/间隙到这个量级就提前物化进世界（保证接触一定发生在世界内）。</summary>
    public double EntryMargin { get; set; } = 4.0;

    /// <summary>LOD 切换迟滞（比例）：降级阈值 ×(1+h)，升级阈值 ×(1−h)。</summary>
    public double LodHysteresis { get; set; } = 0.12;

    /// <summary>动态刚体上限（超过后新进入的只做包围球占位？本版：拒绝进入并记日志）。</summary>
    public int MaxDynamicBodies { get; set; } = 16;

    /// <summary>地形碰撞瓦片：每边格数（res×res 格 → 2·res² 个三角形）。</summary>
    public int TileResolution { get; set; } = 10;

    /// <summary>地形碰撞瓦片：最深细分级（19 → 面弧长 4.55e6/2^19/10 ≈ 0.87 m 格距）。</summary>
    public int TileMaxLevel { get; set; } = 19;

    /// <summary>每格 LOD 密度：格距 ≈ 最近距离 / 该值（越大越密、瓦片越多）。</summary>
    public double TileResolutionPerDistance { get; set; } = 8.0;

    /// <summary>同时活跃的地形碰撞瓦片上限（含缓存则是缓存上限的几倍）。</summary>
    public int MaxTiles { get; set; } = 160;

    /// <summary>瓦片形状缓存上限（超过后淘汰不活跃的最久未用项）。</summary>
    public int MaxTileCache { get; set; } = 320;

    /// <summary>每物理 tick 最多增/删多少个静态碰撞体（瓦片 + 建筑模块）。</summary>
    public int MaxStaticChangesPerTick { get; set; } = 4;

    /// <summary>地形瓦片流式化的重算阈值（m）：气泡中心移动超过它才重算瓦片集合。</summary>
    public double TileRecenterDistance { get; set; } = 32.0;

    /// <summary>建筑模块的裁剪余量（m）：AABB 向外扩这么多才判断是否挂 Static。</summary>
    public double StructureMargin { get; set; } = 60.0;

    /// <summary>建筑模块近距（原三角网格）半径（m）；超过它到气泡半径之间用凸包/盒代理。</summary>
    public double StructureDetailRadius { get; set; } = 400.0;

    /// <summary>Bepu 睡眠阈值（线性/角速度平方量级，见 BodyActivityDescription）与最少低于阈值 tick 数。</summary>
    public float SleepThreshold { get; set; } = 0.02f;

    /// <summary>进入睡眠前必须连续低于阈值的 tick 数。</summary>
    public byte MinSleepTicks { get; set; } = 30;

    /// <summary>单次 AdvanceTo 最多推进的 tick 数（防螺旋追帧；物理域本身被 1x 限制）。</summary>
    public int MaxTicksPerAdvance { get; set; } = 2400;

    /// <summary>测试用的小气泡配置（200 m 气泡、少量瓦片）。</summary>
    public static PhysicsBubbleSettings SmallForTest(double radius = 200.0)
    {
        return new PhysicsBubbleSettings
        {
            SimulationRadius = radius,
            DetailRadius = 30.0,
            MidRadius = 90.0,
            ReleaseHysteresis = 20.0,
            EntryMargin = 2.0,
            TileRecenterDistance = 10.0,
        };
    }
}
