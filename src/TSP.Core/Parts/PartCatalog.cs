using System;
using System.Collections.Generic;

namespace TSP.Core.Parts;

/// <summary>
/// 零件目录。对应 KSP 的 GameData 里那一堆 cfg，只不过现在是强类型代码。
///
/// 三个零件刚好凑成"一艘能飞的船"：
///   发动机（推力 + 比冲） + 贮箱（容量） + 控制模块（指令 + 姿控）
///
/// 数值刻意与前一批的测试飞船对齐：干重合计 2000 kg、推进剂 1500 kg、
/// 推力 60 kN、比冲 100000 s。这样"换成零件拼装"之后，飞行表现和之前逐位一致，
/// 不会出现"只是重构了一下，结果轨道全变了"这种没法排查的偏差。
/// </summary>
public static class PartCatalog
{
    /// <summary>统一环直径（m）。1.25 / 2.5 / 3.75 是 KSP 的常用档，我们用 3 m。</summary>
    public const double StandardDiameter = 3.0;

    /// <summary>
    /// 3 m 液体发动机：60 kN 真空推力，测试用 100000 s 比冲。
    ///
    /// 形状是**倒锥**：底面（喷管出口）3 m 朝下，向上收窄到 1.2 m 接到贮箱。
    /// 喷管本来就是喇叭口 —— 大端朝外、小端朝内。写成上大下小会变成头锥，
    /// 那是整流罩的形状，装反了等于把发动机当成了整流罩。
    /// </summary>
    public static PartDefinition Engine => new PartDefinition(
        id: "tsp-engine-3m",
        displayName: "Tulsat Engine 3m",
        shape: PartShape.Cone,
        dryMass: 300.0,
        diameter: 3.0,       // 底面（喷管出口，朝外）
        length: 2.4,
        topDiameter: 1.2)    // 顶面（接贮箱）
        .With(new EngineModule(thrust: 60_000.0, isp: 100_000.0));

    /// <summary>3 m 贮箱：6 m 长，装 1500 kg 推进剂。</summary>
    public static PartDefinition Tank => new PartDefinition(
        id: "tsp-tank-3m",
        displayName: "Tulsat Tank 3m",
        shape: PartShape.Cylinder,
        dryMass: 1_200.0,
        diameter: StandardDiameter,
        length: 6.0)
        .With(new TankModule(capacity: 1_500.0));

    /// <summary>3 m 控制模块：扁柱，含指令舱与反作用轮。</summary>
    public static PartDefinition Control => new PartDefinition(
        id: "tsp-control-3m",
        displayName: "Tulsat Control 3m",
        shape: PartShape.FlatCylinder,
        dryMass: 500.0,
        diameter: StandardDiameter,
        length: 1.2)
        .With(new CommandModule(crewed: true))
        .With(new ControlModule(torque: 5_000.0));

    /// <summary>按 Id 取零件，供数据文件与存档引用。</summary>
    public static PartDefinition? Find(string id) => id switch
    {
        "tsp-engine-3m" => Engine,
        "tsp-tank-3m" => Tank,
        "tsp-control-3m" => Control,
        _ => null,
    };

    /// <summary>目录里的全部零件（每次调用返回新实例，避免共享可变状态）。</summary>
    public static IReadOnlyList<PartDefinition> All() => new[] { Engine, Tank, Control };
}
