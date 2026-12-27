using System;
using System.Collections.Generic;

namespace TSP.Core.Parts;

/// <summary>
/// 零件目录。对应 KSP 的 GameData 里那一堆 cfg，只不过现在是强类型代码。
///
/// 四个零件凑成"一艘完整的船"：
///   发动机（推力 + 比冲） + 贮箱（容量） + 控制模块（指令 + 姿控） + 头锥（气动外形占位）。
///
/// 数值刻意与前一批的测试飞船对齐：干重合计 2080 kg（含头锥 80 kg）、推进剂 1500 kg、
/// 推力 60 kN、比冲 100000 s。这样"换成零件拼装"之后，飞行表现和之前同一套物理模型一致，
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
        topDiameter: 1.2,    // 顶面（接贮箱）
        thermal: PartThermal.Engine)
        .With(new EngineModule(thrust: 60_000.0, isp: 100_000.0))
        // 矢量：±5°、最快 20°/s、响应带宽 12 rad/s。
        // 参考现实中的上面级发动机（±3°~±8°），太小控制不了大船，
        // 太大又会像 KSP 那样"晃一下就把船甩过去"。
        .With(new GimbalModule(rangeDegrees: 5.0, slewRateDegreesPerSecond: 20.0, response: 12.0));

    /// <summary>3 m 贮箱：6 m 长，装 1500 kg 推进剂。</summary>
    public static PartDefinition Tank => new PartDefinition(
        id: "tsp-tank-3m",
        displayName: "Tulsat Tank 3m",
        shape: PartShape.Cylinder,
        dryMass: 1_200.0,
        diameter: StandardDiameter,
        length: 6.0,
        thermal: PartThermal.Tank)
        .With(new TankModule(capacity: 1_500.0));

    /// <summary>
    /// 3 m 头锥 / 整流罩：3.6 m 高的切线卵形，装在最顶端。
    /// 质量只计入干重（无动力模块），几何与原模型 tsp-nose-3m 一致。
    /// </summary>
    public static PartDefinition Nose => new PartDefinition(
        id: "tsp-nose-3m",
        displayName: "Tulsat Nose Cone 3m",
        shape: PartShape.Ogive,
        dryMass: 80.0,
        diameter: StandardDiameter,
        length: 3.6,
        topDiameter: 0.12,   // 近似尖顶，供碰撞/着陆采样使用
        thermal: PartThermal.NoseShield);

    /// <summary>
    /// 3 m 控制模块：扁柱，含指令舱、反作用轮与 RCS。
    ///
    /// 反作用轮 5000 N·m、可存 4000 N·m·s——满力矩下 0.8 秒就饱和，
    /// 逼玩家在大角度机动时改用 RCS。这是刻意的：KSP 原版轮子无限用，
    /// 结果"只要堆轮子就能转"，姿态控制失去了成本。
    /// </summary>
    public static PartDefinition Control => new PartDefinition(
        id: "tsp-control-3m",
        displayName: "Tulsat Control 3m",
        shape: PartShape.FlatCylinder,
        dryMass: 500.0,
        diameter: StandardDiameter,
        length: 1.2,
        thermal: PartThermal.Control)
        .With(new CommandModule(crewed: true))
        .With(new ReactionWheelModule(torque: 5_000.0, maxMomentum: 4_000.0))
        // RCS 每轴 2000 N·m、力臂 2 m、单组元推进剂 ve 2900 m/s
        // → 满力矩流量约 0.34 kg/s。主发动机比冲虽高，RCS 是另一套系统。
        .With(new RcsModule(torquePerAxis: 2_000.0, exhaustVelocity: 2_900.0, armLength: 2.0));

    /// <summary>按 Id 取零件，供数据文件与存档引用。</summary>
    public static PartDefinition? Find(string id) => id switch
    {
        "tsp-engine-3m" => Engine,
        "tsp-tank-3m" => Tank,
        "tsp-control-3m" => Control,
        "tsp-nose-3m" => Nose,
        _ => null,
    };

    /// <summary>目录里的全部零件（每次调用返回新实例，避免共享可变状态）。</summary>
    public static IReadOnlyList<PartDefinition> All() => new[] { Engine, Tank, Control, Nose };
}
