using System;

namespace TSP.Core.Parts;

/// <summary>
/// 零件的气动热 / 热防护参数，供 <c>TSP.Core.Physics.ReentryThermalModel</c> 做集总热平衡。
///
/// 全部是"单节点"近似：整个零件一个温度、一个热容，迎风暴露程度由
/// <see cref="ShieldedExposure" /> 与 <see cref="HeatedAreaFraction" /> 粗化。
/// 数值参考 KSP 部件（emissiveConstant ~0.85、skinMaxTemp ~2300 K）与常规金属/烧蚀材料。
/// </summary>
public readonly struct PartThermal
{
    /// <summary>太阳/激波辐射吸收率 α（冷壁热流中被表面吸收的比例）。</summary>
    public double Absorptivity { get; init; }

    /// <summary>热发射率 ε（辐射冷却 εσT⁴）。</summary>
    public double Emissivity { get; init; }

    /// <summary>
    /// 皮肤等效热容 C（J/K）。再入几十秒内只有很薄的一层表皮在升温（内部质量来不及热透），
    /// 所以这里是"表皮面积 × 薄壁面密度"的量级，而不是整件质量乘比热。
    /// </summary>
    public double HeatCapacityJPerK { get; init; }

    /// <summary>皮肤温度上限（K），到顶后不再升温（本期不做烧毁）。</summary>
    public double MaxSkinTemperatureK { get; init; }

    /// <summary>烧蚀剂质量（kg）。0 = 非烧蚀金属件。</summary>
    public double AblatorMassKg { get; init; }

    /// <summary>烧蚀起始温度（K）。</summary>
    public double AblationOnsetK { get; init; }

    /// <summary>有效烧蚀焓（J/kg，含热解/炭化/汽化带走的能量）。</summary>
    public double AblationEnthalpyJPerKg { get; init; }

    /// <summary>Sutton-Graves 参考鼻半径（m）。</summary>
    public double ReferenceRadiusM { get; init; }

    /// <summary>
    /// 顺船轴飞行时被前方零件遮蔽的暴露系数（0..1）：被遮住的圆柱面/尾部只吃到驻点热流的一小部分。
    /// 最终暴露 = |cos AoA|·轴向项 + |sin AoA|·<see cref="LateralExposure" />。
    /// </summary>
    public double ShieldedExposure { get; init; }

    /// <summary>
    /// 横飞（速度垂直船轴）时该零件侧面迎风的暴露系数（0..1）：此时圆柱/锥面直接吃横流热流，
    /// 贮箱/控制舱等大侧面积零件会比顺飞时明显更热。
    /// </summary>
    public double LateralExposure { get; init; }

    /// <summary>参与冷壁热流吸收的湿面积比例（头锥只有鼻部驻点区吃到满热流，取 &lt; 1）。</summary>
    public double HeatedAreaFraction { get; init; }

    public bool IsAblative => AblatorMassKg > 0.0 && AblationEnthalpyJPerKg > 0.0;

    /// <summary>未指定热参数的零件回落值：普通薄壁金属件。</summary>
    public static PartThermal Default => new()
    {
        Absorptivity = 0.45,
        Emissivity = 0.35,
        HeatCapacityJPerK = 200_000.0,
        MaxSkinTemperatureK = 1000.0,
        AblatorMassKg = 0.0,
        AblationOnsetK = double.PositiveInfinity,
        AblationEnthalpyJPerKg = 0.0,
        ReferenceRadiusM = 1.0,
        ShieldedExposure = 0.10,
        LateralExposure = 0.12,
        HeatedAreaFraction = 1.0,
    };

    /// <summary>
    /// 3 m 发动机（金属喷管/机匣）。尾部背风，暴露系数略低于贮箱；表皮薄热容小，
    /// 再入峰值时到暗红-橙红（~1100 K），朝尾部迎风时成为首当其冲的金属面。
    /// </summary>
    public static PartThermal Engine => new()
    {
        Absorptivity = 0.55,
        Emissivity = 0.40,
        HeatCapacityJPerK = 45_000.0,
        MaxSkinTemperatureK = 1400.0,
        ReferenceRadiusM = 1.0,
        ShieldedExposure = 0.12,
        LateralExposure = 0.20,
        HeatedAreaFraction = 1.0,
    };

    /// <summary>
    /// 3 m 贮箱（铝合金薄壁）。迎风侧/侧壁被激波层加热，峰值约 1100–1250 K 的暗橙红；
    /// 表皮薄、热容小（~1.4 kJ/m²K），不是整箱 1.2 吨铝一起升温。
    /// </summary>
    public static PartThermal Tank => new()
    {
        Absorptivity = 0.60,
        Emissivity = 0.40,
        HeatCapacityJPerK = 90_000.0,
        MaxSkinTemperatureK = 1400.0,
        ReferenceRadiusM = 1.5,
        ShieldedExposure = 0.14,
        LateralExposure = 0.24,
        HeatedAreaFraction = 1.0,
    };

    /// <summary>3 m 控制舱（500 kg 短粗段，迎风台阶略吃热；峰值约 1200–1300 K 的橙红）。</summary>
    public static PartThermal Control => new()
    {
        Absorptivity = 0.60,
        Emissivity = 0.45,
        HeatCapacityJPerK = 35_000.0,
        MaxSkinTemperatureK = 1400.0,
        ReferenceRadiusM = 1.5,
        ShieldedExposure = 0.17,
        LateralExposure = 0.26,
        HeatedAreaFraction = 1.0,
    };

    /// <summary>
    /// 3 m 头锥：默认烧蚀防热层（~18 kg 轻质烧蚀材料 + 结构），高发射率，
    /// 鼻部驻点区吃满热流、其余锥面与侧壁只吃一部分。
    /// </summary>
    public static PartThermal NoseShield => new()
    {
        Absorptivity = 0.90,
        Emissivity = 0.88,
        HeatCapacityJPerK = 85_000.0,
        MaxSkinTemperatureK = 2800.0,
        AblatorMassKg = 18.0,
        AblationOnsetK = 1500.0,
        AblationEnthalpyJPerKg = 12_000_000.0,
        ReferenceRadiusM = 0.75,
        ShieldedExposure = 0.04,
        LateralExposure = 0.16,
        HeatedAreaFraction = 0.40,
    };
}
