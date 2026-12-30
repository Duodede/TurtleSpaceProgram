using System;
using TSP.Core.Numerics;

namespace TSP.Core.Terrain;

/// <summary>
/// 一颗星球的地表数据：一张高度图 + 一张彩色贴图，都是等距圆柱投影（equirectangular）。
///
/// 坐标约定与 <see cref="ProceduralMesh.Sphere"/> 一致：+Y 是北极。
///   纬度  lat = asin(y)
///   经度  lon = atan2(z, x)
///   纹理  u = lon / 2π + 0.5（环绕），v = 0.5 − lat / π（0 在北极）
///
/// 为什么用等距圆柱而不是立方体贴图：
///   · 它是"图片"最自然的格式——任何绘图软件都能做，任何卫星影像都能直接贴；
///   · 两极的挤压只在采样阶段出现（u 方向跨 1 格的弧长随 cos(lat) 收缩），
///     而高度是标量，不会因为采样密度不均而错，只是精度低；
///   · 几何由立方球四叉树负责，它**不**用这套 uv，只在采样高度时把方向交给这里。
///
/// 也就是说：高度的精度由图片分辨率决定，几何的分辨率由四叉树决定，两者解耦。
/// </summary>
public sealed class TerrainSurface
{
    /// <summary>平均半径（m）。高度是相对它的偏移。</summary>
    public double MeanRadius { get; }

    /// <summary>高度图上视为海平面的灰度值（0..1）。0 表示没有海。</summary>
    public double SeaLevel { get; }

    /// <summary>海平面以上最大高度（m）。</summary>
    public double MaxElevation { get; }

    /// <summary>海平面以下最大深度（m）。</summary>
    public double SeaDepth { get; }

    public bool HasSea => SeaLevel > 1e-6;

    /// <summary>高度图（灰度）。</summary>
    public PngImage HeightMap { get; }

    /// <summary>彩色贴图。为 null 时按高度分带配色。</summary>
    public PngImage? ColorMap { get; }

    public TerrainSurface(
        double meanRadius,
        PngImage heightMap,
        PngImage? colorMap = null,
        double seaLevel = 0.0,
        double maxElevation = 8000.0,
        double seaDepth = 4000.0)
    {
        ArgumentNullException.ThrowIfNull(heightMap);

        if (meanRadius <= 0.0) throw new ArgumentOutOfRangeException(nameof(meanRadius));
        if (seaLevel < 0.0 || seaLevel >= 1.0) throw new ArgumentOutOfRangeException(nameof(seaLevel));
        if (maxElevation < 0.0) throw new ArgumentOutOfRangeException(nameof(maxElevation));
        if (seaDepth < 0.0) throw new ArgumentOutOfRangeException(nameof(seaDepth));

        MeanRadius = meanRadius;
        HeightMap = heightMap;
        ColorMap = colorMap;
        SeaLevel = seaLevel;
        MaxElevation = maxElevation;
        SeaDepth = seaDepth;
    }

    // ─────────────────────────────────────────────────────────
    // 坐标转换
    // ─────────────────────────────────────────────────────────

    /// <summary>单位方向 → 纹理坐标。u 环绕，v 从北极的 0 到南极的 1。</summary>
    public static void ToUv(Double3 direction, out float u, out float v)
    {
        Double3 d = direction.Normalized;

        double latitude = Math.Asin(Math.Clamp(d.Y, -1.0, 1.0));
        double longitude = Math.Atan2(d.Z, d.X);

        u = (float)(longitude / (Math.PI * 2.0) + 0.5);
        v = (float)(0.5 - latitude / Math.PI);

        // 浮点误差可能让 u 略微越过 1，采样时按环绕处理，这里只夹一下预防极端情况。
        if (u < 0f) u = 0f;
        if (u > 1f) u = 1f;
    }

    /// <summary>纹理坐标 → 单位方向。<see cref="ToUv"/> 的逆运算。</summary>
    public static Double3 FromUv(double u, double v)
    {
        double latitude = (0.5 - v) * Math.PI;
        double longitude = (u - 0.5) * Math.PI * 2.0;

        double cosLat = Math.Cos(latitude);
        return new Double3(cosLat * Math.Cos(longitude), Math.Sin(latitude), cosLat * Math.Sin(longitude));
    }

    // ─────────────────────────────────────────────────────────
    // 高度
    // ─────────────────────────────────────────────────────────

    /// <summary>采样高度图，返回 0..1 的原始灰度。</summary>
    public double RawHeightAt(Double3 direction)
    {
        ToUv(direction, out float u, out float v);
        return HeightMap.SampleGray(u, v);
    }

    /// <summary>
    /// 把高度图的灰度映射成相对平均半径的偏移（m）。
    /// 实现在 <see cref="TerrainAssets.ElevationFromRaw"/>——几何与配色必须共用同一个映射，
    /// 否则雪线会和真实地形对不上。
    /// </summary>
    public double ElevationFromHeight(double rawHeight) =>
        TerrainAssets.ElevationFromRaw(rawHeight, SeaLevel, MaxElevation, SeaDepth, HasSea);

    /// <summary>该方向上的地表半径（m）。</summary>
    public double RadiusAt(Double3 direction) => MeanRadius + ElevationFromHeight(RawHeightAt(direction));

    /// <summary>
    /// 按顶点间距预滤波的原始高度（0..1）：<paramref name="footprintRadians"/> 是承载这个采样的
    /// 网格顶点之间的角距。粗 LOD 的顶点相隔几十公里，直接点采样 4.5 km 的高度图会把山峰打成随机
    /// 尖刺（星球边缘/山脊的锯齿）；按同尺度做区域平均后，粗网格只保留大尺度起伏，细节交给贴图。
    /// 细 LOD（顶点间距不足一像素）与 <see cref="RawHeightAt" /> 完全一致。
    /// </summary>
    public double RawHeightFiltered(Double3 direction, double footprintRadians)
    {
        ToUv(direction, out float u, out float v);
        float texels = (float)(footprintRadians * HeightMap.Width / (Math.PI * 2.0));
        return HeightMap.SampleGrayFiltered(u, v, texels);
    }

    /// <summary><see cref="RadiusAt" /> 的预滤波版本，与 <see cref="RawHeightFiltered" /> 同一映射。</summary>
    public double RadiusAtFiltered(Double3 direction, double footprintRadians) =>
        MeanRadius + ElevationFromHeight(RawHeightFiltered(direction, footprintRadians));

    // ─────────────────────────────────────────────────────────
    // 配色
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 该方向的表面颜色（线性 0..1）。
    /// 有彩色贴图就用贴图；没有就按高度分带（海 / 滩 / 草 / 岩 / 雪）——
    /// 这是给"只有高度图"的素材兜底的，不至于整颗星一个色。
    /// </summary>
    public Float3 ColorAt(Double3 direction)
    {
        Double3 d = direction.Normalized;
        ToUv(d, out float u, out float v);

        if (ColorMap is { } map)
        {
            map.SampleBilinear(u, v, out float r, out float g, out float b);
            return new Float3(r, g, b);
        }

        double elevation = ElevationFromHeight(HeightMap.SampleGray(u, v));

        if (HasSea && HeightMap.SampleGray(u, v) < SeaLevel)
            return new Float3(0.30f, 0.29f, 0.28f);   // 海底：中性灰岩石（海面由渲染层单独绘制）

        double t = MaxElevation <= 0.0 ? 0.0 : elevation / MaxElevation;

        if (t < 0.02) return new Float3(0.72f, 0.68f, 0.52f);   // 滩
        if (t < 0.45) return new Float3(0.27f, 0.44f, 0.22f);   // 草
        if (t < 0.72) return new Float3(0.42f, 0.38f, 0.31f);   // 岩
        return new Float3(0.92f, 0.93f, 0.95f);                 // 雪
    }

    // ─────────────────────────────────────────────────────────
    // 法线
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 地表法线（单位向量）。
    ///
    /// 用切平面上的**有限差分**求坡度，而不是解析导数：高度是采样出来的，
    /// 解析导数只能对"图片的插值方式"求导，等于把双线性插值的棱角当成了山脊。
    ///
    /// ⚠️ 差分步长必须与**高度图一个像素的角宽**同量级。
    /// 早先取 R·4e-5（6371 km 上是 256 m），而赤道上一个像素是 19.6 km——
    /// 差分永远落在同一个像素内，采到的两个值完全相同，法线因此恒等于径向。
    /// 表现是"地形完全没有光照起伏，像一张平涂的色块"，而代码看起来毫无问题。
    /// 传 0 表示自动按一像素角宽取，这是唯一正确的默认值。
    /// </summary>
    public Double3 NormalAt(Double3 direction, double epsilonRadians = 0.0)
    {
        Double3 d = direction.Normalized;

        // 一像素在经度方向的角宽。乘 0.75 是留一点余量：步长若正好等于一像素，
        // 采样点会落在两个像素的边界上，双线性插值的结果对位移不连续。
        if (epsilonRadians <= 0.0)
            epsilonRadians = Math.PI * 2.0 / HeightMap.Width * 0.75;

        (Double3 east, Double3 north) = TangentBasis(d);

        // 沿两个切向各偏移一点，弧长 = 当地半径 × 角度。
        double step = Math.Max(MeanRadius * epsilonRadians, 1e-3);

        double radiusHere = RadiusAt(d);
        double radiusEast = RadiusAt((d + east * epsilonRadians).Normalized);
        double radiusWest = RadiusAt((d - east * epsilonRadians).Normalized);
        double radiusNorth = RadiusAt((d + north * epsilonRadians).Normalized);
        double radiusSouth = RadiusAt((d - north * epsilonRadians).Normalized);

        // 弧长差分 → 每米水平距离对应多少米高度变化。
        double slopeEast = (radiusEast - radiusWest) / (2.0 * step);
        double slopeNorth = (radiusNorth - radiusSouth) / (2.0 * step);

        return (d - east * slopeEast - north * slopeNorth).Normalized;
    }

    /// <summary>
    /// 某方向的当地切平面基：东向与北向，都垂直于 <paramref name="direction"/>。
    /// 极点退化时（east 无定义）用 +X 代替，保证任何输入都能返回正交基。
    /// </summary>
    public static (Double3 East, Double3 North) TangentBasis(Double3 direction)
    {
        Double3 d = direction.Normalized;

        Double3 reference = Math.Abs(d.Y) > 0.999999 ? Double3.UnitX : Double3.UnitY;

        Double3 east = Double3.Cross(reference, d).Normalized;
        Double3 north = Double3.Cross(d, east).Normalized;

        return (east, north);
    }
}
