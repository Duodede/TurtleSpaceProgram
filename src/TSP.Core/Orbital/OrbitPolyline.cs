using System;
using TSP.Core.Numerics;

namespace TSP.Core.Orbital;

/// <summary>
/// 把一条轨道离散成折线点列。这是渲染层唯一需要消费的轨道表示。
///
/// 采样策略：
///   椭圆 —— 按偏近点角 E 均匀取点，首尾重合（闭合折线）。
///           不按平近点角 M 采样，因为 M 在近点附近变化最快，会留下可见的棱角。
///   双曲 —— 按双曲近点角 H 在 [−Hmax, Hmax] 均匀取点，Hmax 由"最大半径"截断，
///           因为双曲线延伸到无穷远，画到一定距离就够了。
/// </summary>
public sealed class OrbitPolyline
{
    /// <summary>折线顶点，世界坐标（相对中心天体）。椭圆时首尾为同一点。</summary>
    public Double3[] Points { get; }

    /// <summary>是否闭合。渲染上闭合线可以省掉最后一段。</summary>
    public bool IsClosed { get; }

    private OrbitPolyline(Double3[] points, bool isClosed)
    {
        Points = points;
        IsClosed = isClosed;
    }

    /// <summary>
    /// 离散一条轨道。
    /// </summary>
    /// <param name="orbit">源轨道。</param>
    /// <param name="segments">分段数；顶点数为 segments+1。</param>
    /// <param name="hyperbolicCutoff">
    /// 双曲线采样到"近点半径 × 该倍数"为止（仅当未给 <paramref name="maxRadius" /> 时使用）。
    /// 20 倍大约对应离开近点后飞出一段足够长的尾迹。
    /// </param>
    /// <param name="maxRadius">
    /// 半径上限（m）。给出比椭圆远点小的值时，椭圆只保留 SOI 内的弧段（从入界点到出界点）；
    /// 双曲线则精确截在半径等于此值处。轨道显示用 SOI 半径传入，避免双曲线飞过影响球。
    /// </param>
    public static OrbitPolyline FromOrbit(
        Orbit orbit,
        int segments = 256,
        double hyperbolicCutoff = 20.0,
        double maxRadius = double.PositiveInfinity)
    {
        if (segments < 3)
            throw new ArgumentOutOfRangeException(nameof(segments), "至少需要 3 段才能成形。");
        if (hyperbolicCutoff <= 1.0)
            throw new ArgumentOutOfRangeException(nameof(hyperbolicCutoff), "截断倍数必须大于 1。");
        if (maxRadius <= 0.0 || double.IsNaN(maxRadius))
            throw new ArgumentOutOfRangeException(nameof(maxRadius), "半径上限必须大于 0。");

        return orbit.Elements.IsElliptic
            ? FromElliptic(orbit, segments, maxRadius)
            : FromHyperbolic(orbit, segments, hyperbolicCutoff, maxRadius);
    }

    private static OrbitPolyline FromElliptic(Orbit orbit, int segments, double maxRadius)
    {
        double e = orbit.Elements.Eccentricity;
        double a = orbit.Elements.SemiMajorAxis;
        double apoapsis = orbit.ApoapsisRadius;

        if (!double.IsFinite(maxRadius) || apoapsis <= maxRadius)
        {
            var points = new Double3[segments + 1];

            for (int i = 0; i <= segments; i++)
            {
                double eccentricAnomaly = Math.PI * 2.0 * i / segments;
                double meanAnomaly = eccentricAnomaly - e * Math.Sin(eccentricAnomaly);
                points[i] = orbit.StateAtMeanAnomaly(meanAnomaly).Position;
            }

            return new OrbitPolyline(points, isClosed: true);
        }

        double periapsis = orbit.PeriapsisRadius;
        if (periapsis >= maxRadius)
        {
            // 整个轨道都在半径上限之外（理论上飞船不会被放进这种状态）：退化成一个点。
            Double3 atPeriapsis = orbit.StateAtMeanAnomaly(0.0).Position;
            return new OrbitPolyline([atPeriapsis, atPeriapsis], isClosed: true);
        }

        // r = a(1 − e cos E) = maxRadius ⇒ cos E = (1 − maxRadius / a) / e
        double cosE = e > 1e-14 ? (1.0 - maxRadius / a) / e : -1.0;
        double eExit = Math.Acos(Math.Clamp(cosE, -1.0, 1.0));

        // 保留 SOI 内弧段：从入界侧（2π − E_exit）经过近点（2π）到出界侧（2π + E_exit）。
        double startE = (Math.PI * 2.0) - eExit;
        double endE = (Math.PI * 2.0) + eExit;

        var arc = new Double3[segments + 1];
        for (int i = 0; i <= segments; i++)
        {
            double eccentricAnomaly = startE + ((endE - startE) * i / segments);
            double meanAnomaly = eccentricAnomaly - e * Math.Sin(eccentricAnomaly);
            arc[i] = orbit.StateAtMeanAnomaly(meanAnomaly).Position;
        }

        return new OrbitPolyline(arc, isClosed: false);
    }

    private static OrbitPolyline FromHyperbolic(Orbit orbit, int segments, double cutoff, double maxRadius)
    {
        double e = orbit.Elements.Eccentricity;
        double a = orbit.Elements.SemiMajorAxis;   // < 0
        double rMax = double.IsFinite(maxRadius)
            ? maxRadius
            : orbit.PeriapsisRadius * cutoff;

        // r = a(1 − e·cosh H)  ⇒  cosh Hmax = (1 − rMax/a) / e，其中 a < 0 使 −rMax/a 为正。
        double coshMax = (1.0 - rMax / a) / e;
        if (coshMax <= 1.0)
        {
            Double3 atPeriapsis = orbit.StateAtMeanAnomaly(0.0).Position;
            return new OrbitPolyline([atPeriapsis, atPeriapsis], isClosed: false);
        }

        double hMax = Math.Acosh(coshMax);

        var points = new Double3[segments + 1];
        for (int i = 0; i <= segments; i++)
        {
            double h = -hMax + 2.0 * hMax * i / segments;
            double meanAnomaly = e * Math.Sinh(h) - h;
            points[i] = orbit.StateAtMeanAnomaly(meanAnomaly).Position;
        }

        return new OrbitPolyline(points, isClosed: false);
    }
}
