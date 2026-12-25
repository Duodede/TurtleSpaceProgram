using System;
using TSP.Core.Numerics;
using TSP.Core.World;

namespace TSP.Core.Physics;

/// <summary>
/// 天体大气的权威模型（Core 层，零图形依赖）。
///
/// <see cref="EarthLike"/> 采用 US Standard Atmosphere 1976（USSA76）的分层结构：
/// 海平面 101325 Pa / 288.15 K / 1.225 kg/m³，对流层到 11 km 递减 6.5 K/km，
/// 之后 11–20 km 等温、20–32 km +1 K/km、32–47 km +2.8 K/km、47–51 km 等温、
/// 51–71 km −2.8 K/km、71–86 km（84.852 km 位势）−2 K/km，86 km 以上按最后层等温延伸到顶部。
/// 每层按理想气体 + 静力平衡解析求气压与密度；86–90 km 之间平滑衰减，**90 km 及以上气压/密度严格为 0**。
/// 渲染侧 <c>TSP.Render.SkyModel</c> 必须与此处同一张表；分层约束禁止 Core 引用 Render。
///
/// 保留旧的等温指数构造（<see cref="AtmosphereModel(double,double,double,double)"/>）作为自定义天体的兼容路径。
/// </summary>
public sealed class AtmosphereModel
{
    /// <summary>无大气天体（Tunar / Tolar 以及未指定大气的天体）。</summary>
    public static readonly AtmosphereModel Vacuum = new(surfaceDensity: 0.0, surfacePressure: 0.0, scaleHeight: 8_000.0, surfaceTemperature: 288.15);

    /// <summary>类地标准大气（USSA76）：海平面 1 atm，90 km 处气压/密度归零。</summary>
    public static readonly AtmosphereModel EarthLike = CreateEarthLike();

    // ── USSA76 常量（与 TSP.Render.SkyModel 保持同表） ──────────────
    private const double StandardGravity = 9.80665;
    private const double StandardGasConstant = 287.05287;
    private const double StandardEarthRadius = 6_356_766.0; // 位势高度换算用地球参考半径
    private const double StandardSeaLevelPressure = 101_325.0;
    private const double StandardSeaLevelTemperature = 288.15;
    private const double StandardTopAltitude = 90_000.0;
    private const double StandardFadeStart = 86_000.0;

    private readonly struct StandardLayer
    {
        public readonly double BaseGeopotential;
        public readonly double BaseTemperature;
        public readonly double LapseRate;
        public readonly double BasePressure;
        public readonly double BaseDensity;

        public StandardLayer(double baseGeopotential, double baseTemperature, double lapseRate,
            double basePressure, double baseDensity)
        {
            BaseGeopotential = baseGeopotential;
            BaseTemperature = baseTemperature;
            LapseRate = lapseRate;
            BasePressure = basePressure;
            BaseDensity = baseDensity;
        }
    }

    // 建表：由各层底温度/递减率按静力平衡递推，基准高度为位势高度（m）。
    private static readonly StandardLayer[] StandardLayers = BuildStandardLayers();

    private static StandardLayer[] BuildStandardLayers()
    {
        (double H, double T, double L)[] definition =
        [
            (0.0, 288.15, -0.0065),
            (11_000.0, 216.65, 0.0),
            (20_000.0, 216.65, 0.001),
            (32_000.0, 228.65, 0.0028),
            (47_000.0, 270.65, 0.0),
            (51_000.0, 270.65, -0.0028),
            (71_000.0, 214.65, -0.002),
            (84_852.0, 186.946, 0.0),
        ];

        var layers = new StandardLayer[definition.Length];
        double pressure = StandardSeaLevelPressure;
        double temperature = StandardSeaLevelTemperature;
        double density = pressure / (StandardGasConstant * temperature);

        for (int i = 0; i < definition.Length; i++)
        {
            double height = definition[i].H;
            if (i == 0)
            {
                layers[i] = new StandardLayer(height, temperature, definition[i].L, pressure, density);
                continue;
            }

            double previousHeight = definition[i - 1].H;
            double previousLapse = definition[i - 1].L;
            double delta = height - previousHeight;

            double layerTemperature;
            double layerPressure;
            if (Math.Abs(previousLapse) < 1e-12)
            {
                layerTemperature = temperature;
                layerPressure = pressure * Math.Exp(-StandardGravity * delta / (StandardGasConstant * layerTemperature));
            }
            else
            {
                layerTemperature = temperature + (previousLapse * delta);
                layerPressure = pressure * Math.Pow(
                    layerTemperature / temperature,
                    -StandardGravity / (previousLapse * StandardGasConstant));
            }

            double layerDensity = layerPressure / (StandardGasConstant * layerTemperature);
            layers[i] = new StandardLayer(height, layerTemperature, definition[i].L, layerPressure, layerDensity);
            pressure = layerPressure;
            temperature = layerTemperature;
            density = layerDensity;
        }

        return layers;
    }

    private readonly bool _standard;
    private readonly double _surfaceDensity;
    private readonly double _surfacePressure;
    private readonly double _scaleHeight;
    private readonly double _surfaceTemperature;

    /// <summary>海平面密度（kg/m³）。0 表示真空/无大气。</summary>
    public double SurfaceDensity => _surfaceDensity;

    /// <summary>海平面气压（Pa）。</summary>
    public double SurfacePressure => _surfacePressure;

    /// <summary>等温指数模型的标高（m）；标准分层模型下该值仅作名义参考，实际标高随高度变化。</summary>
    public double ScaleHeight => _scaleHeight;

    /// <summary>海平面温度（K）。</summary>
    public double SurfaceTemperature => _surfaceTemperature;

    /// <summary>大气顶界（几何高度，m）。标准模型 90 km；到顶界及以上气压/密度严格为 0。</summary>
    public double TopAltitude { get; }

    /// <summary>比热比 γ。</summary>
    public double AdiabaticIndex { get; init; } = 1.4;

    /// <summary>气体常数 R（J/(kg·K)）。</summary>
    public double SpecificGasConstant { get; init; } = StandardGasConstant;

    /// <summary>渲染侧密度系数：有大气为 1，无大气为 0。</summary>
    public double SurfaceDensityScale => _surfaceDensity > 0.0 ? 1.0 : 0.0;

    public bool HasAtmosphere => _surfaceDensity > 0.0;

    /// <summary>是否为标准分层大气（USSA76），否则为旧等温指数模型。</summary>
    public bool IsStandardAtmosphere => _standard;

    private static AtmosphereModel CreateEarthLike()
    {
        double density = StandardSeaLevelPressure / (StandardGasConstant * StandardSeaLevelTemperature);
        return new AtmosphereModel(
            standard: true,
            surfaceDensity: density,
            surfacePressure: StandardSeaLevelPressure,
            scaleHeight: 8_000.0,
            surfaceTemperature: StandardSeaLevelTemperature,
            topAltitude: StandardTopAltitude);
    }

    /// <summary>旧等温指数大气（兼容自定义天体）。</summary>
    public AtmosphereModel(double surfaceDensity, double surfacePressure, double scaleHeight, double surfaceTemperature)
        : this(false, surfaceDensity, surfacePressure, scaleHeight, surfaceTemperature, 1_000_000.0)
    {
    }

    private AtmosphereModel(bool standard, double surfaceDensity, double surfacePressure,
        double scaleHeight, double surfaceTemperature, double topAltitude)
    {
        if (surfaceDensity < 0.0) throw new ArgumentOutOfRangeException(nameof(surfaceDensity));
        if (surfacePressure < 0.0) throw new ArgumentOutOfRangeException(nameof(surfacePressure));
        if (scaleHeight <= 0.0) throw new ArgumentOutOfRangeException(nameof(scaleHeight));
        if (surfaceTemperature < 0.0) throw new ArgumentOutOfRangeException(nameof(surfaceTemperature));

        _standard = standard;
        _surfaceDensity = surfaceDensity;
        _surfacePressure = surfacePressure;
        _scaleHeight = scaleHeight;
        _surfaceTemperature = surfaceTemperature;
        TopAltitude = topAltitude;
    }

    /// <summary>几何高度（m）处的温度（K）。真空或顶界及以上返回 0。</summary>
    public double TemperatureAtAltitude(double altitude)
    {
        if (!HasAtmosphere || !double.IsFinite(altitude) || altitude >= TopAltitude) return 0.0;
        if (!_standard) return _surfaceTemperature;

        double z = Math.Max(altitude, 0.0);
        double geopotential = GeometricToGeopotential(z);
        (double temperature, _, _) = EvaluateStandard(geopotential);
        return temperature;
    }

    /// <summary>相对参考球面高度（m）处的密度（kg/m³）。90 km 及以上为 0。</summary>
    public double DensityAtAltitude(double altitude)
    {
        if (!HasAtmosphere || !double.IsFinite(altitude) || altitude >= TopAltitude) return 0.0;

        double z = Math.Max(altitude, 0.0);
        if (!_standard)
            return _surfaceDensity * Math.Exp(-z / _scaleHeight);

        double geopotential = GeometricToGeopotential(z);
        (_, _, double density) = EvaluateStandard(geopotential);
        return density * TopFade(z);
    }

    /// <summary>相对参考球面高度（m）处的气压（Pa）。90 km 及以上为 0。</summary>
    public double PressureAtAltitude(double altitude)
    {
        if (!HasAtmosphere || !double.IsFinite(altitude) || altitude >= TopAltitude) return 0.0;

        double z = Math.Max(altitude, 0.0);
        if (!_standard)
            return _surfacePressure * Math.Exp(-z / _scaleHeight);

        double geopotential = GeometricToGeopotential(z);
        (_, double pressure, _) = EvaluateStandard(geopotential);
        return pressure * TopFade(z);
    }

    /// <summary>归一化密度（1 = 海平面），与渲染侧 <c>SkyModel.DensityRatio</c> 对齐。</summary>
    public double DensityRatio(double altitude) =>
        HasAtmosphere ? DensityAtAltitude(altitude) / _surfaceDensity : 0.0;

    /// <summary>归一化气压（1 = 海平面 = 1 atm），与渲染侧 <c>SkyModel.PressureAtAltitude</c> 对齐。</summary>
    public double PressureRatio(double altitude) =>
        HasAtmosphere ? PressureAtAltitude(altitude) / _surfacePressure : 0.0;

    /// <summary>海平面声速（m/s）。</summary>
    public double SpeedOfSound => SpeedOfSoundAtAltitude(0.0);

    /// <summary>给定几何高度处的声速（m/s）；真空或顶界及以上为 0。</summary>
    public double SpeedOfSoundAtAltitude(double altitude)
    {
        if (!HasAtmosphere || !double.IsFinite(altitude) || altitude >= TopAltitude) return 0.0;
        double temperature = TemperatureAtAltitude(altitude);
        return temperature > 0.0
            ? Math.Sqrt(AdiabaticIndex * SpecificGasConstant * temperature)
            : 0.0;
    }

    /// <summary>
    /// USSA76 分层求值：输入位势高度（m），返回该层温度（K）、气压（Pa）、密度（kg/m³）。
    /// 调用方负责顶部衰减与几何高度校正。
    /// </summary>
    private static (double Temperature, double Pressure, double Density) EvaluateStandard(double geopotential)
    {
        int index = 0;
        for (int i = StandardLayers.Length - 1; i >= 0; i--)
        {
            if (geopotential >= StandardLayers[i].BaseGeopotential)
            {
                index = i;
                break;
            }
        }

        StandardLayer layer = StandardLayers[index];
        double delta = geopotential - layer.BaseGeopotential;
        double temperature;
        double pressure;

        if (Math.Abs(layer.LapseRate) < 1e-12)
        {
            temperature = layer.BaseTemperature;
            pressure = layer.BasePressure *
                       Math.Exp(-StandardGravity * delta / (StandardGasConstant * temperature));
        }
        else
        {
            temperature = layer.BaseTemperature + (layer.LapseRate * delta);
            pressure = layer.BasePressure *
                       Math.Pow(temperature / layer.BaseTemperature,
                           -StandardGravity / (layer.LapseRate * StandardGasConstant));
        }

        double density = pressure / (StandardGasConstant * temperature);
        return (temperature, pressure, density);
    }

    private static double GeometricToGeopotential(double geometricAltitude) =>
        StandardEarthRadius * geometricAltitude / (StandardEarthRadius + geometricAltitude);

    /// <summary>86–90 km 平滑衰减到 0（1 → 0，两端导数也为 0）。</summary>
    private static double TopFade(double geometricAltitude)
    {
        if (geometricAltitude <= StandardFadeStart) return 1.0;
        double t = Math.Clamp((geometricAltitude - StandardFadeStart) / (StandardTopAltitude - StandardFadeStart), 0.0, 1.0);
        return 1.0 - (t * t * (3.0 - (2.0 * t)));
    }

    public override string ToString() =>
        HasAtmosphere
            ? (_standard
                ? $"USSA76 ρ0={SurfaceDensity:F4}kg/m³ p0={SurfacePressure:F0}Pa top={TopAltitude / 1000.0:F0}km"
                : $"ρ0={SurfaceDensity:F3}kg/m³ H={ScaleHeight:F0}m a={SpeedOfSound:F1}m/s")
            : "vacuum";
}

/// <summary>某一时刻某位置的空气状态快照（值类型，无分配）。</summary>
public readonly struct AirData
{
    /// <summary>是否处于有大气且低于物理顶界的区域。</summary>
    public readonly bool Valid;

    /// <summary>相对参考球面的高度（m）。</summary>
    public readonly double Altitude;

    /// <summary>密度（kg/m³）。</summary>
    public readonly double Density;

    /// <summary>气压（Pa）。</summary>
    public readonly double Pressure;

    /// <summary>声速（m/s）。</summary>
    public readonly double SpeedOfSound;

    /// <summary>动压 0.5ρ|v_rel|²（Pa）。</summary>
    public readonly double DynamicPressure;

    /// <summary>马赫数（|v_rel| / a）。</summary>
    public readonly double Mach;

    /// <summary>空气速度（随天体自转的惯性速度，世界系，m/s）。</summary>
    public readonly Double3 AirVelocity;

    /// <summary>相对空气速度（v − v_air，世界系，m/s）。</summary>
    public readonly Double3 RelativeAirVelocity;

    public AirData(bool valid, double altitude, double density, double pressure, double speedOfSound,
        double dynamicPressure, double mach, Double3 airVelocity, Double3 relativeAirVelocity)
    {
        Valid = valid;
        Altitude = altitude;
        Density = density;
        Pressure = pressure;
        SpeedOfSound = speedOfSound;
        DynamicPressure = dynamicPressure;
        Mach = mach;
        AirVelocity = airVelocity;
        RelativeAirVelocity = relativeAirVelocity;
    }

    public static AirData Vacuum(double altitude, Double3 airVelocity, Double3 relativeAirVelocity) =>
        new(false, altitude, 0.0, 0.0, 0.0, 0.0, 0.0, airVelocity, relativeAirVelocity);

    /// <summary>按天体、惯性位置/速度与参考半径采样空气状态。</summary>
    public static AirData Sample(CelestialBody body, Double3 position, Double3 velocity, double referenceRadius)
    {
        ArgumentNullException.ThrowIfNull(body);
        AtmosphereModel atmosphere = body.Atmosphere;
        double altitude = position.Length - referenceRadius;
        Double3 airVelocity = body.SurfaceVelocityAt(position);   // 随转大气 Ω × r；风场暂为零
        Double3 relative = velocity - airVelocity;

        if (!atmosphere.HasAtmosphere)
            return Vacuum(altitude, airVelocity, relative);

        double density = atmosphere.DensityAtAltitude(altitude);
        if (density <= 0.0)
            return Vacuum(altitude, airVelocity, relative);

        double pressure = atmosphere.PressureAtAltitude(altitude);
        double soundSpeed = atmosphere.SpeedOfSoundAtAltitude(altitude);
        double speed = relative.Length;
        double q = 0.5 * density * speed * speed;
        double mach = soundSpeed > 1e-6 ? speed / soundSpeed : 0.0;
        return new AirData(true, altitude, density, pressure, soundSpeed, q, mach, airVelocity, relative);
    }
}
