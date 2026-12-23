using System;
using TSP.Core.Numerics;

namespace TSP.Core.Orbital;

/// <summary>
/// 一条二体轨道：六根数 + 中心天体引力参数 + 历元。
///
/// 这是 on-rails 传播的全部内容——任意时刻的状态都由解析式求出，
/// 不做增量积分，因此不存在累积漂移。只有进入物理气泡的飞船才需要数值积分。
/// </summary>
public readonly struct Orbit
{
    private const double DegenerateEpsilon = 1e-10;

    public readonly OrbitalElements Elements;

    /// <summary>中心天体引力参数 μ（m³/s²）。</summary>
    public readonly double GravitationalParameter;

    /// <summary>历元时刻（s）。M₀ 是这一时刻的平近点角。</summary>
    public readonly double Epoch;

    public Orbit(OrbitalElements elements, double gravitationalParameter, double epoch = 0.0)
    {
        if (gravitationalParameter <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(gravitationalParameter));

        if (elements.IsParabolic)
            throw new NotSupportedException("抛物线轨道（e = 1）需要半通径参数化，尚未实现。");

        if (elements.IsElliptic && elements.SemiMajorAxis <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(elements), "椭圆轨道要求 a > 0。");

        if (elements.IsHyperbolic && elements.SemiMajorAxis >= 0.0)
            throw new ArgumentOutOfRangeException(nameof(elements), "双曲线轨道要求 a < 0。");

        Elements = elements;
        GravitationalParameter = gravitationalParameter;
        Epoch = epoch;
    }

    /// <summary>平均角速度 n = √(μ/|a|³)（rad/s）。双曲线用 |a|，语义为"双曲平近点角的变化率"。</summary>
    public double MeanMotion =>
        Math.Sqrt(GravitationalParameter / Math.Pow(Math.Abs(Elements.SemiMajorAxis), 3));

    /// <summary>轨道周期（s）。双曲线没有周期，访问即抛异常。</summary>
    public double Period => Elements.IsElliptic
        ? 2.0 * Math.PI / MeanMotion
        : throw new InvalidOperationException("双曲线轨道没有周期。");

    public double PeriapsisRadius => Elements.PeriapsisRadius;

    /// <summary>远点半径。双曲线返回 NaN。</summary>
    public double ApoapsisRadius => Elements.ApoapsisRadius;

    /// <summary>求任意时刻的惯性状态（相对中心天体）。</summary>
    public OrbitState StateAt(double time)
    {
        double dt = time - Epoch;
        double meanAnomaly = Elements.MeanAnomalyAtEpoch + MeanMotion * dt;
        return StateAtMeanAnomaly(meanAnomaly);
    }

    /// <summary>给定平近点角（双曲线时为双曲平近点角）求状态。</summary>
    public OrbitState StateAtMeanAnomaly(double meanAnomaly) => Elements.IsElliptic
        ? EllipticStateAt(meanAnomaly)
        : HyperbolicStateAt(meanAnomaly);

    /// <summary>
    /// 真近点角对应的位置（相对中心天体）。用于拱点与交点标记这类只需几何位置的事件：
    /// 公式 r = p / (1 + e·cosν) 同时覆盖椭圆与双曲线，不经过近点角换算，也不受历元影响。
    /// 双曲线上真近点角越出渐近线（分母 ≤ 0）时返回 NaN 位置，由调用方判断。
    /// </summary>
    public Double3 PositionAtTrueAnomaly(double trueAnomaly)
    {
        double e = Elements.Eccentricity;
        double p = Elements.SemiLatusRectum;
        double denom = 1.0 + e * Math.Cos(trueAnomaly);
        if (!(p > 0.0) || denom <= 1e-12)
            return new Double3(double.NaN, double.NaN, double.NaN);

        double r = p / denom;
        var pqw = new Double3(r * Math.Cos(trueAnomaly), r * Math.Sin(trueAnomaly), 0.0);
        return PlaneOrientation().Rotate(pqw);
    }

    private OrbitState EllipticStateAt(double meanAnomaly)
    {
        double e = Elements.Eccentricity;
        double a = Elements.SemiMajorAxis;

        double eccentricAnomaly = KeplerSolver.SolveEccentricAnomaly(meanAnomaly, e);

        double cosE = Math.Cos(eccentricAnomaly);
        double sinE = Math.Sin(eccentricAnomaly);

        double oneMinusECosE = 1.0 - e * cosE;
        double radius = a * oneMinusECosE;

        // 轨道平面坐标系（PQW）：x 指向近点，z 为轨道法线。
        double sqrtOneMinusESq = Math.Sqrt(1.0 - e * e);
        double sqrtMuA = Math.Sqrt(GravitationalParameter * a);

        var positionPqw = new Double3(
            a * (cosE - e),
            a * sqrtOneMinusESq * sinE,
            0.0);

        var velocityPqw = new Double3(
            -sqrtMuA / radius * sinE,
            sqrtMuA / radius * sqrtOneMinusESq * cosE,
            0.0);

        Quat toInertial = PlaneOrientation();
        return new OrbitState(
            toInertial.Rotate(positionPqw),
            toInertial.Rotate(velocityPqw));
    }

    /// <summary>
    /// 双曲线的 PQW 公式（a &lt; 0，e &gt; 1）：
    ///   r = a(1 − e·cosh H)
    ///   x = a(cosh H − e),  y = −a·√(e²−1)·sinh H
    ///   vx = −√(−μa)/r·sinh H,  vy = √(−μa)/r·√(e²−1)·cosh H
    /// H = 0 时应回到近点：x = a(1−e) &gt; 0，v 沿 +y 方向。
    /// </summary>
    private OrbitState HyperbolicStateAt(double meanAnomaly)
    {
        double e = Elements.Eccentricity;
        double a = Elements.SemiMajorAxis; // < 0

        double h = KeplerSolver.SolveHyperbolicAnomaly(meanAnomaly, e);
        double coshH = Math.Cosh(h);
        double sinhH = Math.Sinh(h);

        double radius = a * (1.0 - e * coshH);

        double sqrtNegMuA = Math.Sqrt(-GravitationalParameter * a);
        double sqrtESqMinus1 = Math.Sqrt(e * e - 1.0);

        var positionPqw = new Double3(
            a * (coshH - e),
            -a * sqrtESqMinus1 * sinhH,
            0.0);

        var velocityPqw = new Double3(
            -sqrtNegMuA / radius * sinhH,
            sqrtNegMuA / radius * sqrtESqMinus1 * coshH,
            0.0);

        Quat toInertial = PlaneOrientation();
        return new OrbitState(
            toInertial.Rotate(positionPqw),
            toInertial.Rotate(velocityPqw));
    }

    /// <summary>
    /// PQW → 世界坐标的基准旋转：绕 X 轴 −90°，把 PQW 的轨道法线 Z 转到世界的 +Y，
    /// 同时让近点方向仍落在 +X。
    ///
    /// 这一步是必需的：航天教材用 Z-up（轨道面 = XY 平面），而游戏世界与渲染层用 Y-up
    /// （轨道面 = XZ 平面）。两边不做统一，倾角为 0 的轨道在画面上会是"立着"的。
    /// </summary>
    private static readonly Quat PqwToWorldUp = Quat.FromAxisAngle(Double3.UnitX, -Math.PI * 0.5);

    /// <summary>
    /// PQW → 世界坐标：先套用 Y-up 基准旋转，再按 Ω（绕 Y）、i（绕 X，即节点线）、
    /// ω（绕 Y，即轨道法线）依次旋转。四元数左结合，最后施加的写在最左。
    /// </summary>
    private Quat PlaneOrientation()
    {
        Quat ryNode = Quat.FromAxisAngle(Double3.UnitY, Elements.AscendingNode);
        Quat rxInclination = Quat.FromAxisAngle(Double3.UnitX, Elements.Inclination);
        Quat ryPeriapsis = Quat.FromAxisAngle(Double3.UnitY, Elements.ArgumentOfPeriapsis);
        return ryNode * rxInclination * ryPeriapsis * PqwToWorldUp;
    }

    /// <summary>
    /// 从 time 起，到下一个远点的时间（s）。双曲线没有远点，返回正无穷。
    /// 圆轨道视为"半个周期后到达某个远点"。
    /// </summary>
    public double TimeToApoapsis(double time)
    {
        if (!Elements.IsElliptic) return double.PositiveInfinity;
        if (Elements.Eccentricity < 1e-8) return Period * 0.5;

        double mean = Elements.MeanAnomalyAtEpoch + MeanMotion * (time - Epoch);
        double normalized = mean % (2.0 * Math.PI);
        if (normalized < 0.0) normalized += 2.0 * Math.PI;

        double delta = Math.PI - normalized;
        if (delta < 0.0) delta += 2.0 * Math.PI;

        return delta / MeanMotion;
    }

    /// <summary>
    /// 从 time 起，到下一个近点的时间（s）。
    /// 椭圆：按平近点角绕回 0；双曲线：若尚未过近点则返回剩余时间，已过则返回 0。
    /// </summary>
    public double TimeToPeriapsis(double time)
    {
        double mean = Elements.MeanAnomalyAtEpoch + MeanMotion * (time - Epoch);

        if (!Elements.IsElliptic)
        {
            // 双曲线的 M 单调递增，M = 0 就是近点；M > 0 表示已经过去了
            return mean < 0.0 ? -mean / MeanMotion : 0.0;
        }

        double normalized = mean % (2.0 * Math.PI);
        if (normalized < 0.0) normalized += 2.0 * Math.PI;

        // 已经（几乎）在近点上就返回 0，否则绕回 M = 0
        if (normalized < 1e-9) return 0.0;
        return (2.0 * Math.PI - normalized) / MeanMotion;
    }

    /// <summary>某时刻的圆轨道速度 √(μ/r)。</summary>
    public double CircularSpeedAt(double time)
    {
        double r = StateAt(time).Position.Length;
        return Math.Sqrt(GravitationalParameter / r);
    }

    /// <summary>
    /// 把历元平移到 time、其余根数不变的轨道。
    /// </summary>
    public Orbit RebasedTo(double time)
    {
        double dt = time - Epoch;
        double m0 = Elements.MeanAnomalyAtEpoch + MeanMotion * dt;
        if (Elements.IsElliptic) m0 = KeplerSolver.NormalizeAngle(m0);

        var moved = new OrbitalElements(
            Elements.SemiMajorAxis,
            Elements.Eccentricity,
            Elements.Inclination,
            Elements.AscendingNode,
            Elements.ArgumentOfPeriapsis,
            m0);

        return new Orbit(moved, GravitationalParameter, time);
    }

    /// <summary>
    /// 由某一时刻的位置速度反解轨道。退化情形（圆轨道、赤道轨道、两者兼有）
    /// 会被显式处理，保证"状态 → 根数 → 状态"能往返而不产生 NaN。
    /// </summary>
    public static Orbit FromStateVectors(
        Double3 position,
        Double3 velocity,
        double gravitationalParameter,
        double epoch = 0.0)
    {
        double r = position.Length;
        if (r < 1e-9)
            throw new ArgumentException("位置向量为零，无法定义轨道。", nameof(position));

        double v2 = velocity.LengthSquared;
        double mu = gravitationalParameter;

        Double3 h = Double3.Cross(position, velocity);
        double hMag = h.Length;
        if (hMag < 1e-9)
            throw new ArgumentException("角动量为零（纯径向运动），无法定义轨道。", nameof(velocity));

        // 参考平面为 XZ（法线 +Y），因此节点向量 = Y × h。
        Double3 node = Double3.Cross(Double3.UnitY, h);
        double nodeMag = node.Length;

        Double3 eVec = ((v2 - mu / r) * position - Double3.Dot(position, velocity) * velocity) / mu;
        double e = eVec.Length;

        double energy = v2 * 0.5 - mu / r;
        if (Math.Abs(energy) < 1e-20)
            throw new NotSupportedException("抛物线轨道（比机械能 ε = 0）尚未实现。");

        if (Math.Abs(e - 1.0) < 1e-9)
            throw new NotSupportedException("接近抛物线（e ≈ 1）的轨道数值不稳定，暂不支持。");

        double a = -mu / (2.0 * energy);

        // 倾角是轨道法线与参考法线（+Y）的夹角。
        double inclination = Math.Acos(Clamp(h.Y / hMag, -1.0, 1.0));

        // 升交点赤经：绕 Y 轴从 +X 量到节点向量。绕 +Y 正向旋转把 +X 转向 −Z，
        // 所以这里取 atan2(−n.Z, n.X)。
        double ascendingNode = nodeMag > DegenerateEpsilon
            ? KeplerSolver.NormalizeAngle(Math.Atan2(-node.Z, node.X))
            : 0.0;

        double argumentOfPeriapsis;
        if (e > DegenerateEpsilon && nodeMag > DegenerateEpsilon)
        {
            double y = Double3.Dot(Double3.Cross(node, eVec), h) / hMag;
            double x = Double3.Dot(node, eVec);
            argumentOfPeriapsis = KeplerSolver.NormalizeAngle(Math.Atan2(y, x));
        }
        else if (e > DegenerateEpsilon)
        {
            // 赤道轨道：节点无定义，近点方向直接取 e 向量在 XZ 平面内的方位角。
            argumentOfPeriapsis = KeplerSolver.NormalizeAngle(Math.Atan2(-eVec.Z, eVec.X));
        }
        else
        {
            argumentOfPeriapsis = 0.0;
        }

        // 注意：这里保留 atan2 的原始符号（[-π, π]），不做归一化。
        // 双曲线的真近点角可以为负（近点之前），归一化会把符号信息抹掉。
        double trueAnomaly;
        if (e > DegenerateEpsilon)
        {
            double y = Double3.Dot(Double3.Cross(eVec, position), h) / hMag;
            double x = Double3.Dot(eVec, position);
            trueAnomaly = Math.Atan2(y, x);
        }
        else if (nodeMag > DegenerateEpsilon)
        {
            // 圆轨道：用纬度幅角（从升交点量到位置）。
            double y = Double3.Dot(Double3.Cross(node, position), h) / hMag;
            double x = Double3.Dot(node, position);
            trueAnomaly = Math.Atan2(y, x);
        }
        else
        {
            // 圆赤道轨道：直接取位置在 XZ 平面内的方位角。
            trueAnomaly = Math.Atan2(-position.Z, position.X);
        }

        double meanAnomaly;
        if (e < 1.0)
        {
            double nu = KeplerSolver.NormalizeAngle(trueAnomaly);
            double eccentricAnomaly = KeplerSolver.EccentricFromTrueAnomaly(nu, e);
            meanAnomaly = KeplerSolver.NormalizeAngle(eccentricAnomaly - e * Math.Sin(eccentricAnomaly));
        }
        else
        {
            // 双曲线：H 与 M 都在实数轴上，不归一化。
            double hyperbolic = KeplerSolver.HyperbolicFromTrueAnomaly(trueAnomaly, e);
            meanAnomaly = e * Math.Sinh(hyperbolic) - hyperbolic;
        }

        var elements = new OrbitalElements(a, e, inclination, ascendingNode, argumentOfPeriapsis, meanAnomaly);
        return new Orbit(elements, mu, epoch);
    }

    private static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);

    public override string ToString() => $"Orbit[{Elements}] μ={GravitationalParameter:G6} t0={Epoch:G9}";
}
