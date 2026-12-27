using System;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Physics;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// 再入加热集总模型：Sutton-Graves 标度、辐射平衡、烧蚀质量守恒与耗尽、激波截断、
/// 等离子/凝结门控、极端输入稳定。全部纯数学，不需要 GPU 或时间步进。
/// </summary>
public sealed class ReentryThermalTests
{
    private const double Ambient = 250.0;

    private static VehicleGeometry Geometry => VehicleGeometry.FromAssembly(VesselAssembly.Default(), 0.0);

    private static PartThermal[] DefaultThermals() => new[]
    {
        PartThermal.Engine,
        PartThermal.Tank,
        PartThermal.Control,
        PartThermal.NoseShield,
    };

    private static AirData MakeAir(double density, double speed, double mach, double altitude = 60_000.0)
    {
        double sound = mach > 0.0 ? speed / mach : 300.0;
        double q = 0.5 * density * speed * speed;
        // 与 Tulth 低层大气一致的压力量级（p ≈ ρ·R_air·T，T≈250 K），让气压门控在单测里也随密度变化。
        double pressure = Math.Max(density * 71_750.0, 0.0);
        var relative = new Double3(0.0, speed, 0.0);   // 船体系 +Y = 船头：鼻锥迎风
        return new AirData(true, altitude, density, pressure, sound, q, mach, Double3.Zero, relative);
    }

    private static (ReentryThermalState State, PartThermal[] Thermal) NewState(PartThermal[]? thermal = null)
    {
        PartThermal[] props = thermal ?? DefaultThermals();
        var state = new ReentryThermalState(props.Length, Ambient);
        ReentryThermalModel.Reset(state, props, Ambient);
        return (state, props);
    }

    private static void Run(ReentryThermalState state, PartThermal[] thermal, AirData air, double seconds,
        double orientation = 0.0)
    {
        // 绕体 X 轴俯仰 orientation 弧度：0 = 顺飞、π = 倒飞、π/2 = 横飞（风从侧面来）。
        Quat q = orientation == 0.0 ? Quat.Identity : Quat.FromAxisAngle(new Double3(1.0, 0.0, 0.0), orientation);

        int steps = (int)Math.Ceiling(seconds / 0.05);
        for (int i = 0; i < steps; i++)
            ReentryThermalModel.Step(state, air, q, Geometry, thermal, Ambient, 0.05);
    }

    [Fact]
    public void Vacuum_StaysAtAmbient_NoGlow()
    {
        var (state, props) = NewState();
        state.TemperatureK[3] = 1500.0; // 余热带进真空

        Run(state, props, AirData.Vacuum(80_000.0, Double3.Zero, new Double3(0.0, 7000.0, 0.0)), 5.0);

        Assert.True(state.TemperatureK[3] < 1500.0); // 真空里只做辐射冷却
        Assert.True(state.TemperatureK[0] >= Ambient - 1e-9);
        Assert.Equal(0.0, state.PlasmaStrength);
        Assert.Equal(Ambient, state.ShockTemperatureK, 6);
        Assert.Equal(0.0, state.TotalAblationRateKgPerS);
    }

    [Fact]
    public void SuttonGraves_ScalesWithDensityAndSpeedCubed()
    {
        var (state, props) = NewState();
        AirData air1 = MakeAir(3.0e-4, 7000.0, 22.0);
        Run(state, props, air1, 0.05);

        int nose = 3;
        double expected = ReentryThermalModel.SuttonGravesConstant
                          * Math.Sqrt(3.0e-4 / props[nose].ReferenceRadiusM)
                          * Math.Pow(7000.0, 3.0);
        Assert.Equal(expected, state.FluxWPerM2[nose], 6);
        // 被遮蔽的零件只吃到一小部分热流
        Assert.True(state.FluxWPerM2[0] < state.FluxWPerM2[nose] * 0.2);

        // 速度翻倍 → 热流 ×8
        var (st2, pr2) = NewState();
        Run(st2, pr2, MakeAir(3.0e-4, 14_000.0, 44.0), 0.05);
        Assert.Equal(8.0, st2.FluxWPerM2[nose] / state.FluxWPerM2[nose], 6);

        // 密度 ×4 → 热流 ×2
        var (st3, pr3) = NewState();
        Run(st3, pr3, MakeAir(1.2e-3, 7000.0, 22.0), 0.05);
        Assert.Equal(2.0, st3.FluxWPerM2[nose] / state.FluxWPerM2[nose], 6);
    }

    [Fact]
    public void TailFirst_HeatsEngineNotNose()
    {
        var (state, props) = NewState();
        AirData tailFirst = MakeAir(3.0e-4, 7000.0, 22.0);
        // 相对气流 −Y：船尾迎风
        tailFirst = new AirData(true, tailFirst.Altitude, tailFirst.Density, tailFirst.Pressure,
            tailFirst.SpeedOfSound, tailFirst.DynamicPressure, tailFirst.Mach,
            tailFirst.AirVelocity, new Double3(0.0, -7000.0, 0.0));

        Run(state, props, tailFirst, 0.05);

        // 暴露系数在 FluxWPerM2 里：尾部（发动机）为整 q_s，头锥被遮蔽
        Assert.True(state.FluxWPerM2[0] > state.FluxWPerM2[3] * 5.0);
    }

    [Fact]
    public void NonAblativePart_ReachesRadiativeEquilibrium()
    {
        // 自定义单参数零件：α=ε=1、满暴露、无烧蚀 → 平衡时 q_abs = σ(T⁴−T_env⁴)
        var thermal = new PartThermal
        {
            Absorptivity = 1.0,
            Emissivity = 1.0,
            HeatCapacityJPerK = 50_000.0,
            MaxSkinTemperatureK = 5000.0,
            ReferenceRadiusM = 1.0,
            ShieldedExposure = 1.0,
            HeatedAreaFraction = 1.0,
        };
        var props = new[] { thermal, thermal, thermal, thermal };
        var (state, _) = NewState(props);

        AirData air = MakeAir(3.0e-4, 7000.0, 22.0);
        Run(state, props, air, 600.0);

        double q = ReentryThermalModel.SuttonGravesConstant * Math.Sqrt(3.0e-4 / 1.0) * Math.Pow(7000.0, 3.0);
        double expected = Math.Pow((q / ReentryThermalModel.StefanBoltzmann) + Math.Pow(Ambient, 4.0), 0.25);

        Assert.InRange(state.TemperatureK[3], expected * 0.97, expected * 1.03);
        Assert.True(state.TemperatureK[3] > 1500.0); // 约 2200 K，明显红热
        Assert.Equal(0.0, state.TotalAblationRateKgPerS);
    }

    [Fact]
    public void Ablator_ConservesMass_CoolsSurface_AndRunsOut()
    {
        AirData peak = MakeAir(1.0e-3, 7000.0, 23.0);

        var (ablating, propsA) = NewState();
        Run(ablating, propsA, peak, 20.0);
        int nose = 3;
        double consumed = propsA[nose].AblatorMassKg - ablating.AblatorKg[nose];

        Assert.True(consumed > 0.1, $"应发生明显烧蚀，实际消耗 {consumed:F3} kg");
        Assert.InRange(ablating.AblatorKg[nose], 0.0, propsA[nose].AblatorMassKg);
        Assert.True(ablating.TemperatureK[nose] > 1500.0);
        Assert.True(ablating.TotalAblationRateKgPerS > 0.0);

        // 同条件下的非烧蚀件应该更热（没有烧蚀吸热与吹气减阻）
        PartThermal[] noAblator = (PartThermal[])propsA.Clone();
        noAblator[nose] = noAblator[nose] with { AblatorMassKg = 0.0 };
        var (plain, propsB) = NewState(noAblator);
        Run(plain, propsB, peak, 20.0);
        Assert.True(plain.TemperatureK[nose] > ablating.TemperatureK[nose]);

        // 持续加热直到耗尽（烧蚀期间温度被钉在起始+斜坡附近，持续剥离）；耗尽后温度继续上升
        double pinned = ablating.TemperatureK[nose];
        Run(ablating, propsA, peak, 200.0);
        Assert.Equal(0.0, ablating.AblatorKg[nose], 9);
        Assert.Equal(0.0, ablating.TotalAblationRateKgPerS);
        Assert.True(ablating.TemperatureK[nose] > pinned + 100.0);
    }

    [Fact]
    public void MaxSkinTemperature_IsClamped()
    {
        PartThermal[] props = DefaultThermals();
        props[3] = props[3] with { MaxSkinTemperatureK = 500.0, AblatorMassKg = 0.0 };
        var (state, _) = NewState(props);

        Run(state, props, MakeAir(1.0, 8000.0, 23.0), 30.0);

        Assert.Equal(500.0, state.TemperatureK[3], 9);
        double capMax = Math.Max(Math.Max(props[0].MaxSkinTemperatureK, props[1].MaxSkinTemperatureK),
            Math.Max(props[2].MaxSkinTemperatureK, props[3].MaxSkinTemperatureK));
        Assert.True(state.MaxTemperatureK <= capMax);
    }

    [Fact]
    public void ShockTemperature_UsesDissociationCap()
    {
        var (state, props) = NewState();

        Run(state, props, MakeAir(1.0e-4, 300.0, 2.0), 0.05);
        double ideal = Ambient * (1.0 + 0.2 * 4.0);
        double expected = ReentryThermalModel.ShockTemperatureCapK
                          * Math.Tanh(ideal / ReentryThermalModel.ShockTemperatureCapK);
        Assert.Equal(expected, state.ShockTemperatureK, 6);

        Run(state, props, MakeAir(1.0e-3, 7000.0, 80.0), 0.05);
        Assert.InRange(state.ShockTemperatureK, 10_900.0, 11_000.0);
    }

    [Fact]
    public void PlasmaGate_IsContinuousAndFollowsSpeedAndDensity()
    {
        var (state, props) = NewState();

        // 亚声速稠密大气：没有等离子（低速凝结锥已移除，不产生任何发光）。
        Run(state, props, MakeAir(0.5, 200.0, 0.6), 0.05);
        Assert.Equal(0.0, state.PlasmaStrength);

        // 跨声速：马赫数还不够高，不触发等离子。
        Run(state, props, MakeAir(0.5, 420.0, 1.25), 0.05);
        Assert.Equal(0.0, state.PlasmaStrength);

        // 再入高马赫高动压稠密大气：等离子强。
        Run(state, props, MakeAir(1.0e-3, 7000.0, 23.0), 0.05);
        Assert.True(state.PlasmaStrength > 0.8);

        // 顶层大气（极稀薄）再入：等离子平滑变弱而不是硬开关。
        Run(state, props, MakeAir(1.0e-5, 7000.0, 23.0), 0.05);
        Assert.InRange(state.PlasmaStrength, 0.0, 0.05);

        // 约 60–70 km 的中间层：密度/气压下降时强度连续减弱，而不是突然消失/出现。
        Run(state, props, MakeAir(1.0e-4, 4500.0, 14.0, 65_000.0), 0.05);
        Assert.InRange(state.PlasmaStrength, 0.003, 0.3);
    }

    [Fact]
    public void ExtremeInputs_StayFinite()
    {
        var (state, props) = NewState();
        AirData crazy = MakeAir(1.2, 25_000.0, 70.0);

        for (int i = 0; i < 200; i++)
            ReentryThermalModel.Step(state, crazy, Quat.Identity, Geometry, props, Ambient, 0.25);

        for (int i = 0; i < state.PartCount; i++)
        {
            Assert.True(double.IsFinite(state.TemperatureK[i]));
            Assert.True(double.IsFinite(state.AblatorKg[i]));
            Assert.True(state.TemperatureK[i] <= props[i].MaxSkinTemperatureK);
            Assert.True(state.TemperatureK[i] >= Ambient - 1e-9);
            Assert.True(state.AblatorKg[i] >= 0.0);
        }

        Assert.True(double.IsFinite(state.ShockTemperatureK));
        Assert.InRange(state.PlasmaStrength, 0.0, 1.0);
    }

    [Fact]
    public void NominalReentry_HeatsEveryPartToRedHeat()
    {
        // 峰值再入条件（~47 km、4.45 km/s）：除头锥（最热）外，贮箱/控制舱/发动机的皮肤也要到红热温区，
        // 不能只有头锥发红。持续约 35 秒（从进入稠密大气到峰值加热的时间量级）。
        var (state, props) = NewState();
        Run(state, props, MakeAir(1.5e-3, 4450.0, 13.5, 47_000.0), 35.0);

        int nose = 3;
        for (int i = 0; i < nose; i++)
            Assert.True(state.TemperatureK[i] > 800.0,
                $"part {i} should be red hot, got {state.TemperatureK[i]:F0} K");

        Assert.True(state.TemperatureK[nose] > 1500.0, $"nose too cold: {state.TemperatureK[nose]:F0} K");
        Assert.True(state.TemperatureK[nose] > state.TemperatureK[2],
            "nose cone must stay the hottest part");
    }

    [Fact]
    public void Attitude_ShiftsHeatingTowardWindwardSurfaces()
    {
        AirData peak = MakeAir(1.5e-3, 4450.0, 13.5, 47_000.0);

        // 顺飞：头锥独占鳌头，贮箱/控制舱只吃遮蔽热流。
        var (aligned, aProps) = NewState();
        Run(aligned, aProps, peak, 25.0, 0.0);
        Assert.True(aligned.TemperatureK[3] > aligned.TemperatureK[1] + 200.0);

        // 35° 攻角：贮箱与头锥侧面迎风，侧壁更热、头锥降温。
        var (tilted, tProps) = NewState();
        Run(tilted, tProps, peak, 25.0, 35.0 * Math.PI / 180.0);
        Assert.True(tilted.TemperatureK[1] > aligned.TemperatureK[1] + 30.0,
            $"tank should heat more at AoA: {tilted.TemperatureK[1]:F0} vs {aligned.TemperatureK[1]:F0}");
        Assert.True(tilted.TemperatureK[3] < aligned.TemperatureK[3],
            $"nose should cool at AoA: {tilted.TemperatureK[3]:F0} vs {aligned.TemperatureK[3]:F0}");

        // 横飞：侧面全迎风，大侧面零件（控制舱/贮箱）明显热于顺飞，头锥显著降温。
        var (side, sProps) = NewState();
        Run(side, sProps, peak, 25.0, Math.PI / 2.0);
        Assert.True(side.TemperatureK[1] > aligned.TemperatureK[1] + 100.0,
            $"tank should heat strongly broadside: {side.TemperatureK[1]:F0} vs {aligned.TemperatureK[1]:F0}");
        Assert.True(side.TemperatureK[2] > side.TemperatureK[3],
            $"broadside control side should beat the nose: {side.TemperatureK[2]:F0} vs {side.TemperatureK[3]:F0}");
        Assert.True(side.TemperatureK[3] < tilted.TemperatureK[3]);
    }

    [Fact]
    public void TwoKilometerPerSecond_TriggersPlasmaAndRedHeat()
    {
        // 2 km/s 是特效的可见下限：原始 V³ 热流在这一档只有峰值 ~1/15，必须靠低速加热补偿
        // 才能在一二十秒内把整船带到红热温区；同时等离子速度门控在 2000 m/s 满强度。
        var (state, props) = NewState();
        AirData air = MakeAir(1.5e-3, 2000.0, 6.5, 47_000.0);
        Run(state, props, air, 30.0);

        Assert.True(state.PlasmaStrength > 0.85,
            $"2 km/s should show full plasma, got {state.PlasmaStrength:F2}");
        Assert.True(state.TemperatureK[3] > 1350.0,
            $"2 km/s nose should be bright orange-hot, got {state.TemperatureK[3]:F0} K");
        Assert.True(state.TemperatureK[0] > 580.0,
            $"2 km/s engine should already be dull red, got {state.TemperatureK[0]:F0} K");
        for (int i = 1; i < 3; i++)
            Assert.True(state.TemperatureK[i] > 700.0,
                $"2 km/s part {i} should be visibly red hot, got {state.TemperatureK[i]:F0} K");

        // 低于渐入区间（1400 m/s）不应误触发：无等离子、金属件仍是冷的。
        var (slow, slowProps) = NewState();
        Run(slow, slowProps, MakeAir(1.5e-3, 1300.0, 4.2, 47_000.0), 30.0);
        Assert.Equal(0.0, slow.PlasmaStrength, 3);
        Assert.True(slow.TemperatureK[1] < 400.0,
            $"1.3 km/s should stay cold at the tank, got {slow.TemperatureK[1]:F0} K");
    }

    [Fact]
    public void NoseAblator_StartsFull_AfterReset()
    {
        var (state, props) = NewState();
        Assert.Equal(props[3].AblatorMassKg, state.AblatorKg[3]);
        Assert.Equal(0.0, state.AblatorKg[0]);
        Assert.Equal(Ambient, state.TemperatureK[3]);
    }

    [Fact]
    public void FireflySignals_EntryStrength_FxState_And_AoA_FollowFlow()
    {
        // Firefly 原理的主信号：EntryStrength（平滑后的动压/热流/速度门控）、FxState（再入状态 0..1）、
        // AngleOfAttackDeg（相对气流与船轴夹角）。瞬时 PlasmaStrength 保留，EntryStrength 用它做目标平滑逼近。
        AirData reentry = MakeAir(1.0e-3, 5000.0, 16.0, 40_000.0);
        var (state, props) = NewState();
        Run(state, props, reentry, 1.5);

        Assert.True(state.PlasmaStrength > 0.95, $"instant gate should be full, got {state.PlasmaStrength:F2}");
        Assert.True(state.EntryStrength > 0.90, $"smoothed entry strength should catch up, got {state.EntryStrength:F2}");
        Assert.True(state.FxState > 0.90, $"reentry state should be ~1, got {state.FxState:F2}");
        Assert.InRange(state.AngleOfAttackDeg, 0.0, 1.0);

        // 横飞：攻角 → 90°，动压/热流与姿态无关所以强度不变。
        var (side, sideProps) = NewState();
        Run(side, sideProps, reentry, 1.5, Math.PI / 2.0);
        Assert.True(side.AngleOfAttackDeg > 85.0, $"broadside AoA should be ~90°, got {side.AngleOfAttackDeg:F1}");
        Assert.True(side.EntryStrength > 0.90);

        // 真空：没有气流 → 平滑强度衰减到 0、FxState 归零、攻角清零。
        Run(state, props, AirData.Vacuum(120_000.0, Double3.Zero, new Double3(0.0, 7000.0, 0.0)), 3.0);
        Assert.True(state.EntryStrength < 0.05, $"entry strength should decay in vacuum, got {state.EntryStrength:F3}");
        Assert.True(state.FxState < 0.05, $"fx state should decay in vacuum, got {state.FxState:F3}");
        Assert.Equal(0.0, state.AngleOfAttackDeg, 6);
    }

    [Fact]
    public void LowFriction_CoolsFast_PlasmaDominant_StaysHot()
    {
        var (state, props) = NewState();
        for (int i = 0; i < state.PartCount; i++)
            state.TemperatureK[i] = 1200.0;

        // 低摩擦且没有等离子体（Ma 0.9）：2 秒内快速回到不发红的温度（<380 K）。
        Run(state, props, MakeAir(1.225, 306.0, 0.9, 1_000.0), 2.0);
        for (int i = 0; i < state.PartCount; i++)
            Assert.True(state.TemperatureK[i] < 380.0,
                $"low-friction part {i} should cool back below glow threshold, got {state.TemperatureK[i]:F0} K");

        // 等离子体占主导的强摩擦段：降温速率被连续压低，不应被快速拉回常温。
        var (hot, hotProps) = NewState();
        for (int i = 0; i < hot.PartCount; i++)
            hot.TemperatureK[i] = 1200.0;
        Run(hot, hotProps, MakeAir(1.0, 4500.0, 13.0, 40_000.0), 0.2);
        Assert.True(hot.TemperatureK[3] > 1000.0,
            $"plasma-dominant nose should stay hot, got {hot.TemperatureK[3]:F0} K");
    }
}
