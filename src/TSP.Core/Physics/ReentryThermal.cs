using System;
using TSP.Core.Numerics;
using TSP.Core.Parts;

namespace TSP.Core.Physics;

/// <summary>
/// 一艘船的可变热状态：每零件皮肤温度 + 剩余烧蚀剂 + 机身级激波/等离子强度。
/// 由 <see cref="ReentryThermalModel" /> 在固定 tick 推进；渲染层只读这些字段。
/// </summary>
public sealed class ReentryThermalState
{
    public ReentryThermalState(int partCount, double ambientTemperatureK)
    {
        if (partCount < 0) throw new ArgumentOutOfRangeException(nameof(partCount));

        TemperatureK = new double[partCount];
        AblatorKg = new double[partCount];
        AblationRateKgPerS = new double[partCount];
        FluxWPerM2 = new double[partCount];
        Reset(ambientTemperatureK);
    }

    /// <summary>零件数（与 <see cref="VehicleGeometry.Parts" /> 同序）。</summary>
    public int PartCount => TemperatureK.Length;

    /// <summary>每零件皮肤温度（K）。</summary>
    public double[] TemperatureK { get; }

    /// <summary>每零件剩余烧蚀剂（kg）；非烧蚀件恒为 0。</summary>
    public double[] AblatorKg { get; }

    /// <summary>每零件当前烧蚀质量流失率（kg/s）。</summary>
    public double[] AblationRateKgPerS { get; }

    /// <summary>每零件当前驻点冷壁热流 × 暴露系数（W/m²，HUD 用）。</summary>
    public double[] FluxWPerM2 { get; }

    /// <summary>整船最高皮肤温度（K）。</summary>
    public double MaxTemperatureK { get; private set; }

    /// <summary>整船烧蚀质量流失率之和（kg/s）。</summary>
    public double TotalAblationRateKgPerS { get; private set; }

    /// <summary>激波后总温（K），用 11000 K 截断近似真实空气解离。</summary>
    public double ShockTemperatureK { get; private set; }

    /// <summary>等离子发光强度 0..1（马赫数 × 驻点热流门控，本 tick 的瞬时值）。</summary>
    public double PlasmaStrength { get; private set; }

    /// <summary>
    /// 气动特效主强度 0..1（对应 KSP Firefly 的 <c>_EntryStrength</c>）：目标值来自动压
    /// <c>q = ½ρV²</c> 与速度/马赫/密度/气压的连续门控，再按 Firefly 的不对称平滑向目标逼近
    /// （变化越大追得越快，固定 tick 下约 0.5–1 s 到位）。渲染层的迎风辉光、拖尾、包覆层与
    /// 表面热辉全部以它作为主输入；<see cref="PlasmaStrength" /> 保留为瞬时门控值供 HUD/测试。
    /// </summary>
    public double EntryStrength { get; private set; }

    /// <summary>
    /// 再入状态 0..1（对应 Firefly 的 <c>_FxState</c>）：0 = 低速白雾段，1 = 再入等离子段。
    /// 由马赫数与速度连续插值；决定配色白→橙→蓝紫的混合比例，并在 &gt;0.55 后启用包覆层。
    /// </summary>
    public double FxState { get; private set; }

    /// <summary>
    /// 攻角（度，0..90）：相对气流与船轴的夹角，0 = 顺轴（头朝前或尾朝前），90 = 横飞。
    /// 对应 Firefly 的 <c>_AngleOfAttack</c>：大攻角时拖尾/包覆层不透明度上调。
    /// </summary>
    public double AngleOfAttackDeg { get; private set; }

    /// <summary>距修复后的初始温度（K）。</summary>
    public double AmbientTemperatureK { get; internal set; }

    /// <summary>清零到常温、恢复初始烧蚀剂。</summary>
    public void Reset(double ambientTemperatureK)
    {
        AmbientTemperatureK = ambientTemperatureK;
        for (int i = 0; i < TemperatureK.Length; i++)
        {
            TemperatureK[i] = ambientTemperatureK;
            AblatorKg[i] = 0.0;
            AblationRateKgPerS[i] = 0.0;
            FluxWPerM2[i] = 0.0;
        }

        MaxTemperatureK = ambientTemperatureK;
        TotalAblationRateKgPerS = 0.0;
        ShockTemperatureK = ambientTemperatureK;
        PlasmaStrength = 0.0;
        EntryStrength = 0.0;
        FxState = 0.0;
        AngleOfAttackDeg = 0.0;
    }

    internal void SetDerived(
        double maxTemperature,
        double totalAblation,
        double shockTemperature,
        double plasma,
        double entryStrength,
        double fxState,
        double angleOfAttackDeg)
    {
        MaxTemperatureK = maxTemperature;
        TotalAblationRateKgPerS = totalAblation;
        ShockTemperatureK = shockTemperature;
        PlasmaStrength = plasma;
        EntryStrength = entryStrength;
        FxState = fxState;
        AngleOfAttackDeg = angleOfAttackDeg;
    }
}

/// <summary>
/// 再入加热的集总参数模型（headless、确定性）。
///
/// <para>
///   对流加热用 Sutton-Graves 驻点冷壁热流（地球空气）：
///   <c>q̇_s = 1.83e-4 · sqrt(ρ / R_n) · V³</c> [W/m²]。
/// </para>
/// <para>
///   每个零件按单节点热平衡：
///   <c>C dT/dt = A_heat · (α q̇ w (1−吹气) − ε σ (T⁴ − T_env⁴)) − ṁ h_eff</c>。
///   迎风端零件拿到 1.0 的暴露系数，被前方零件遮蔽的取各自的 <see cref="PartThermal.ShieldedExposure" />；
///   横飞时所有零件都退到一个较小的横流暴露值。烧蚀件超过烧蚀起始温度后，一部分净热流转为
///   质量损失（降温 + 吹气减阻），烧蚀剂耗尽后温度继续按辐射平衡上升。
/// </para>
/// <para>
///   激波后总温 <c>T∞(1+0.2M²)</c> 用 <c>11000·tanh(T/11000)</c> 做解离截断；
///   等离子与凝结锥强度是马赫数 / 热流 / 密度的连续门控——没有硬开关，顶层大气里会平滑淡入。
/// </para>
/// </summary>
public static class ReentryThermalModel
{
    /// <summary>Sutton-Graves 常数（SI，空气约 1.83e-4；Tulth 与地球同量级，沿用）。</summary>
    public const double SuttonGravesConstant = 1.83e-4;

    /// <summary>Stefan-Boltzmann 常数（W/(m²·K⁴)）。</summary>
    public const double StefanBoltzmann = 5.670374419e-8;

    /// <summary>真实空气解离/电离后的激波层温度上限（K）。</summary>
    public const double ShockTemperatureCapK = 11000.0;

    /// <summary>烧蚀剂吹气最多带走多少比例的吸收热流。</summary>
    public const double BlowingReduction = 0.30;

    /// <summary>
    /// 烧蚀净热流中最多转入质量损失的比例。取 1（超过烧蚀起始 + 斜坡后全部净热流都用于烧蚀）：
    /// 这样有烧蚀剂时表面温度被钉在 ~onset+ramp（持续剥离），烧完才继续升温——否则辐射平衡会
    /// 先于烧蚀把净热流吃光，剩下半箱烧蚀剂却不再流失。
    /// </summary>
    public const double AblationFluxFractionMax = 1.0;

    /// <summary>烧蚀起始到满强度之间跨过的温度（K）。</summary>
    public const double AblationRampK = 500.0;

    /// <summary>单个 Step 调用的最大积分步长（s）；更大的时间跨度由调用方拆开。</summary>
    public const double MaxStepDt = 0.25;

    /// <summary>
    /// 再入特效的低速加热下限（m/s）：原始 Sutton-Graves 热流按 V³ 衰减，2 km/s 时只有再入峰值的
    /// ~1/15，金属件几十秒都到不了红热。速度从 1400 平滑升到 1800 m/s 后，吸收热流改用
    /// <c>max(V, LowSpeedHeatFloorMps)</c> 的等效风速加热（2000 m/s 起等效 3.6 km/s，金属件平衡在
    /// ~950–1050 K 的红热区，而不是直接顶到 1400 K 上限）；
    /// <see cref="ReentryThermalState.FluxWPerM2" /> 仍报真实 Sutton-Graves 冷壁热流，不影响物理观测。
    /// </summary>
    public const double LowSpeedHeatFloorMps = 3600.0;

    /// <summary>低速加热补偿的渐入区间（m/s）：1400 以下不补偿，1800 以上满强度（2000 m/s 起完全生效）。</summary>
    public const double LowSpeedHeatFadeStart = 1400.0;

    /// <summary>低速加热补偿满强度速度（m/s）。</summary>
    public const double LowSpeedHeatFadeEnd = 1800.0;

    /// <summary>
    /// 连续环境回温速率（1/s，对 T-ambient 做指数松弛）：等离子体/强摩擦占主导时回温被平滑抑制
    /// （主要交给辐射/烧蚀），等离子体消失、摩擦变弱后回温速率连续升到 <see cref="FrictionCoolingRateFast"/>；
    /// 用 plasma 强度做平滑插值，不按马赫数分段切换。
    /// </summary>
    public const double FrictionCoolingRateFast = 1.9;

    /// <summary>等离子体强度低于此值时环境回温开始起作用（随等离子体衰减平滑渐入）。</summary>
    public const double FrictionCoolingSuppressStart = 0.10;

    /// <summary>等离子体强度高于此值时回温几乎完全被摩擦/等离子体抑制。</summary>
    public const double FrictionCoolingSuppressFull = 0.80;

    /// <summary>
    /// 推进一个时间步。空气状态与姿态取自本 tick 的采样（与气动力同源）。
    /// </summary>
    /// <param name="state">可变热状态。</param>
    /// <param name="air">本 tick 空气状态（真空时 <see cref="AirData.Valid" /> = false）。</param>
    /// <param name="orientation">船体→世界的当前姿态。</param>
    /// <param name="geometry">整船几何（零件顺序与 <paramref name="thermal" /> 一致）。</param>
    /// <param name="thermal">每零件热参数。</param>
    /// <param name="ambientTemperatureK">环境气温（K，辐射冷却的背景温度）。</param>
    /// <param name="dt">时间步长（s）。</param>
    public static void Step(
        ReentryThermalState state,
        in AirData air,
        Quat orientation,
        VehicleGeometry geometry,
        IReadOnlyList<PartThermal> thermal,
        double ambientTemperatureK,
        double dt)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(thermal);

        if (dt <= 0.0) return;
        if (dt > MaxStepDt) dt = MaxStepDt;

        double ambient = Math.Max(ambientTemperatureK, 3.0);
        state.AmbientTemperatureK = ambient;

        int partCount = Math.Min(state.PartCount, Math.Min(geometry.Parts.Count, thermal.Count));
        double density = air.Valid ? Math.Max(air.Density, 0.0) : 0.0;
        double pressure = air.Valid ? Math.Max(air.Pressure, 0.0) : 0.0;
        double speed = air.RelativeAirVelocity.Length;
        bool hasFlow = density > 1.0e-12 && speed > 1.0e-6 && partCount > 0;

        double frontFacing = 0.0;
        double sideFacing = 0.0;
        int frontIndex = 0;
        if (hasFlow)
        {
            // 相对气流在船体系的分量：+Y 是船头（与 ShapeAerodynamics 同一约定）。
            Double3 windBody = orientation.Conjugate.Rotate(air.RelativeAirVelocity);
            double dy = windBody.Y / speed;
            frontFacing = Math.Abs(dy);
            sideFacing = Math.Sqrt(Math.Max(0.0, 1.0 - (dy * dy)));
            // 迎风端取几何上最高/最低的零件（VAB 部件树顺序不是按高度排的，不能取首尾下标）。
            frontIndex = dy >= 0.0 ? geometry.TopPartIndex : geometry.BottomPartIndex;
        }

        double speedCubed = speed * speed * speed;
        // 2000 m/s 以上再入特效需要可见：低速段把吸收热流的等效风速平滑抬到 3.6 km/s（见常量说明）。
        double heatSpeed = hasFlow
            ? Math.Max(speed, LowSpeedHeatFloorMps * SmoothStep(LowSpeedHeatFadeStart, LowSpeedHeatFadeEnd, speed))
            : speed;
        double heatSpeedCubed = heatSpeed * heatSpeed * heatSpeed;
        double maxTemperature = ambient;
        double totalAblation = 0.0;

        // ── 机身级派生量（等离子强度同时驱动连续降温速率） ──
        double shockTemperature = ambient;
        double plasma = 0.0;
        double frictionDominance = 0.0;
        double fxStateTarget = 0.0;
        double angleOfAttackDeg = 0.0;
        if (hasFlow)
        {
            double mach = air.Mach;
            double stagnation = ambient * (1.0 + (0.2 * mach * mach));
            shockTemperature = ShockTemperatureCapK * Math.Tanh(stagnation / ShockTemperatureCapK);

            // 驻点热流用迎风端零件的参考半径估算机身整体强度。
            int front = Math.Clamp(frontIndex, 0, partCount - 1);
            double frontRadius = Math.Max(thermal[front].ReferenceRadiusM, 0.05);
            double vehicleStagFlux = SuttonGravesConstant * Math.Sqrt(density / frontRadius) * speedCubed;

            // 连续门控：速度（约 1.4→2.1 km/s 渐入，减速时同步渐隐）、马赫数、驻点热流、
            // 大气密度与气压（两者随高度平滑淡入，避免 60 多 km 突然出现）。
            double speedGate = SmoothStep(1400.0, 2100.0, speed);
            double machGate = SmoothStep(2.5, 5.5, mach);
            double fluxGate = SmoothStep(8.0e3, 5.0e4, vehicleStagFlux);
            double densityGate = SmoothStep(1.0e-5, 2.5e-4, density);
            double pressureGate = SmoothStep(0.6, 60.0, pressure);
            plasma = speedGate * machGate * fluxGate * densityGate * pressureGate;
            // 摩擦占主导的连续量：有等离子体、或马赫数/驻点热流/密度都高时接近 1；速度降下来、
            // 热流变弱或进入真空时平滑降到 0，环境回温随之连续加快。
            frictionDominance = Math.Max(plasma, fluxGate * machGate * densityGate);

            // Firefly `_FxState`：0 = 低速白雾段，1 = 再入等离子段。由马赫数与速度连续给出。
            fxStateTarget = SmoothStep(2.0, 3.5, mach) * SmoothStep(1000.0, 1700.0, speed);

            // Firefly `_AngleOfAttack`：相对气流与船轴的夹角（0 = 顺轴，90 = 横飞）。
            angleOfAttackDeg = Math.Acos(Math.Clamp(frontFacing, 0.0, 1.0)) * (180.0 / Math.PI);
        }

        // Firefly `_EntryStrength` 时间平滑：`lerp(last, target, dt·(1 + 2·|Δ|))`——变化越大追得越快。
        // 目标仍是上面那套连续门控（动压/热流/速度/马赫/密度/气压），所以顶层大气平滑淡入、减速平滑淡出。
        double entryDelta = Math.Abs(plasma - state.EntryStrength);
        double entryBlend = Math.Clamp(dt * (1.0 + (2.0 * entryDelta)), 0.0, 1.0);
        double entryStrength = state.EntryStrength + ((plasma - state.EntryStrength) * entryBlend);
        double fxState = state.FxState + ((fxStateTarget - state.FxState) * (1.0 - Math.Exp(-dt * 6.0)));

        // 摩擦越占主导，环境回温越被抑制（≥0.8 时几乎为 0，只剩辐射/烧蚀）；摩擦变弱/消失时
        // 回温速率经 SmoothStep 连续升到快速冷却，不分超声速/亚声速段。
        double coolingRate = FrictionCoolingRateFast
            * (1.0 - SmoothStep(FrictionCoolingSuppressStart, FrictionCoolingSuppressFull, frictionDominance));

        for (int i = 0; i < partCount; i++)
        {
            PartThermal t = thermal[i];
            PartGeometry g = geometry.Parts[i];
            double area = SurfaceArea(g);
            double heatedArea = area * Math.Max(t.HeatedAreaFraction, 0.0);
            double heatCapacity = Math.Max(t.HeatCapacityJPerK, 1.0);
            double emissivity = Math.Clamp(t.Emissivity, 0.01, 1.0);
            double temperature = Math.Max(state.TemperatureK[i], ambient);
            double ablator = t.IsAblative ? state.AblatorKg[i] : 0.0;

            // ── 吸收的冷壁热流 ──
            double qStag = 0.0;
            double absorbedFlux = 0.0;
            if (hasFlow)
            {
                double referenceRadius = Math.Max(t.ReferenceRadiusM, 0.05);
                qStag = SuttonGravesConstant * Math.Sqrt(density / referenceRadius) * speedCubed;
                double qHeat = SuttonGravesConstant * Math.Sqrt(density / referenceRadius) * heatSpeedCubed;

                // 暴露系数按攻角分解：顺轴分量（迎风端 1 / 被遮蔽件取 ShieldedExposure）与横流分量
                // （所有零件的侧面；横飞时贮箱/控制舱等大侧面比顺飞更热，头锥不再独占加热）。
                double axialExposure = i == frontIndex ? 1.0 : t.ShieldedExposure;
                double lateralExposure = t.LateralExposure;
                double exposure = (frontFacing * axialExposure) + (sideFacing * lateralExposure);

                absorbedFlux = Math.Max(t.Absorptivity, 0.0) * qHeat * Math.Clamp(exposure, 0.0, 1.0);
                state.FluxWPerM2[i] = qStag * exposure;
            }
            else
            {
                state.FluxWPerM2[i] = 0.0;
            }

            bool canAblate = t.IsAblative && ablator > 1.0e-9;
            double onset = t.AblationOnsetK;
            double above = canAblate && double.IsFinite(onset) ? temperature - onset : 0.0;

            // 烧蚀吹气：热解气体在边界层里挡住一部分对流热。
            double blow = above > 0.0 ? BlowingReduction * SmoothStep(0.0, 1.0, above / AblationRampK) : 0.0;
            if (blow > 0.0)
                absorbedFlux *= 1.0 - blow;

            double qRadiation = emissivity * StefanBoltzmann
                * ((temperature * temperature * temperature * temperature)
                   - (ambient * ambient * ambient * ambient));

            double netFlux = absorbedFlux - qRadiation;
            double surfacePower = netFlux * heatedArea; // W，>0 升温
            double massFlow = 0.0;

            if (canAblate && above > 0.0 && surfacePower > 0.0)
            {
                double fraction = AblationFluxFractionMax * SmoothStep(0.0, 1.0, above / AblationRampK);
                double enthalpy = Math.Max(t.AblationEnthalpyJPerKg, 1.0);
                double requested = (fraction * surfacePower) / enthalpy;
                double available = ablator / dt;
                massFlow = Math.Min(requested, available);
                surfacePower -= massFlow * enthalpy;
            }

            double nextTemperature = temperature + ((surfacePower / heatCapacity) * dt);
            if (nextTemperature < ambient) nextTemperature = ambient;

            // 连续环境回温：按当前等离子体/摩擦强度插值降温速率，有等离子体时慢、摩擦弱/无等离子体时快，
            // 全程连续变化（不按马赫数分段切换）。
            if (nextTemperature > ambient)
            {
                double relax = 1.0 - Math.Exp(-coolingRate * dt);
                nextTemperature += (ambient - nextTemperature) * relax;
                if (nextTemperature < ambient) nextTemperature = ambient;
            }
            if (nextTemperature > t.MaxSkinTemperatureK) nextTemperature = t.MaxSkinTemperatureK;

            if (massFlow > 0.0)
            {
                ablator = Math.Max(0.0, ablator - (massFlow * dt));
                state.AblatorKg[i] = ablator;
            }

            state.TemperatureK[i] = nextTemperature;
            state.AblationRateKgPerS[i] = massFlow;
            totalAblation += massFlow;
            if (nextTemperature > maxTemperature) maxTemperature = nextTemperature;
        }

        state.SetDerived(
            maxTemperature,
            totalAblation,
            shockTemperature,
            plasma,
            entryStrength,
            fxState,
            angleOfAttackDeg
        );
    }

    /// <summary>把状态重置为常温，并按零件热参数装满烧蚀剂（发射前 / 放回地面时调用）。</summary>
    public static void Reset(ReentryThermalState state, IReadOnlyList<PartThermal> thermal, double ambientTemperatureK)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(thermal);

        state.Reset(ambientTemperatureK);
        int count = Math.Min(state.PartCount, thermal.Count);
        for (int i = 0; i < count; i++)
            state.AblatorKg[i] = thermal[i].IsAblative ? thermal[i].AblatorMassKg : 0.0;
    }

    /// <summary>零件湿表面积（m²，含两端面），用于辐射冷却与吸热。</summary>
    public static double SurfaceArea(in PartGeometry part)
    {
        double rb = part.BottomDiameter * 0.5;
        double rt = part.TopDiameter * 0.5;
        double length = Math.Max(part.Length, 0.0);

        double side;
        if (part.Shape == PartShape.Ogive)
        {
            // 与 ShapeAerodynamics.WettedArea 相同的切线卵形切片积分。
            side = 0.0;
            const int slices = 12;
            double radius = RadiusOf(part, 0.0);
            double dy = length / slices;
            for (int s = 1; s <= slices; s++)
            {
                double current = RadiusOf(part, (double)s / slices);
                double dr = current - radius;
                side += Math.PI * (current + radius) * Math.Sqrt((dy * dy) + (dr * dr));
                radius = current;
            }
        }
        else
        {
            side = Math.PI * (rb + rt) * Math.Sqrt((length * length) + ((rt - rb) * (rt - rb)));
        }

        double ends = Math.PI * ((rb * rb) + (rt * rt));
        return Math.Max(side + ends, 1.0e-4);
    }

    private static double RadiusOf(in PartGeometry part, double t)
    {
        double rb = part.BottomDiameter * 0.5;
        double rt = part.TopDiameter * 0.5;
        if (t <= 0.0) return rb;
        if (t >= 1.0) return rt;

        switch (part.Shape)
        {
            case PartShape.Ogive when rb > rt && part.Length > 0.0:
            {
                double ogiveRadius = ((part.Length * part.Length) + (rb * rb)) / (2.0 * rb);
                double y = t * part.Length;
                double r = Math.Sqrt(Math.Max((ogiveRadius * ogiveRadius) - (y * y), 0.0)) + (rb - ogiveRadius);
                double normalized = Math.Clamp(r / rb, 0.0, 1.0);
                return rt + ((rb - rt) * normalized);
            }
            case PartShape.Cone:
                return rb + ((rt - rb) * t);
            default:
                return rb;
        }
    }

    /// <summary>输入 y 由 0 到 1 的 Hermite 平滑：0 以下为 0、1 以上为 1。</summary>
    public static double SmoothStep(double edge0, double edge1, double value)
    {
        if (edge1 <= edge0) return value >= edge1 ? 1.0 : 0.0;
        double t = Math.Clamp((value - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - (2.0 * t));
    }
}
