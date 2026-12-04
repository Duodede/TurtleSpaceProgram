using System;

namespace TSP.Core.Orbital;

/// <summary>
/// 开普勒方程求解器。
///
/// 核心方程（椭圆）：M = E − e·sin E
/// 求解方式：牛顿迭代，配 Danby 初值；不收敛时退化为二分法兜底。
/// 之所以要兜底，是因为 e → 1 时牛顿法在 M ≈ 0 附近会剧烈超调，
/// 而"偶发的轨道解不出来"在游戏里表现为偶发的飞船瞬移，极难复现。
/// </summary>
public static class KeplerSolver
{
    private const double TwoPi = Math.PI * 2.0;
    private const int NewtonMaxIterations = 50;
    private const int BisectionMaxIterations = 200;
    private const double ConvergenceTolerance = 1e-13;

    /// <summary>把角度规范化到 [0, 2π)。</summary>
    public static double NormalizeAngle(double angle)
    {
        double a = angle % TwoPi;
        if (a < 0.0) a += TwoPi;
        return a;
    }

    /// <summary>
    /// 由平近点角 M 求偏近点角 E。仅支持椭圆轨道（0 ≤ e &lt; 1）。
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">e 不在 [0, 1) 内。</exception>
    public static double SolveEccentricAnomaly(double meanAnomaly, double eccentricity)
    {
        if (eccentricity < 0.0 || eccentricity >= 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(eccentricity),
                eccentricity,
                "当前仅支持椭圆轨道（0 ≤ e < 1）。双曲线轨道尚未实现。");
        }

        double m = NormalizeAngle(meanAnomaly);

        // e = 0 时 E ≡ M，直接返回，避免无谓迭代。
        if (eccentricity < 1e-14) return m;

        // Danby 初值：小偏心率用 M + e·sin M；大偏心率用 M + 0.85e·sign(sin M)。
        double e = eccentricity;
        double e0 = e < 0.8
            ? m + e * Math.Sin(m)
            : m + 0.85 * e * (Math.Sin(m) >= 0.0 ? 1.0 : -1.0);

        double ek = e0;
        for (int iter = 0; iter < NewtonMaxIterations; iter++)
        {
            double f = ek - e * Math.Sin(ek) - m;
            if (Math.Abs(f) < ConvergenceTolerance) return ek;

            double fp = 1.0 - e * Math.Cos(ek);
            if (Math.Abs(fp) < 1e-15) break; // 导数趋零，牛顿法失效

            double step = f / fp;
            ek -= step;

            if (Math.Abs(step) < ConvergenceTolerance) return ek;
        }

        // 兜底：E 必然落在 [M − e, M + e] 内（因为 |E − e·sin E − M| = 0 且 |E − M| ≤ e）。
        return SolveByBisection(m, e);
    }

    private static double SolveByBisection(double m, double e)
    {
        double lo = m - e;
        double hi = m + e;

        // 保证 f(lo) ≤ 0 ≤ f(hi)
        if (lo - e * Math.Sin(lo) - m > 0.0) lo = m - e - 1e-9;
        if (hi - e * Math.Sin(hi) - m < 0.0) hi = m + e + 1e-9;

        for (int iter = 0; iter < BisectionMaxIterations; iter++)
        {
            double mid = 0.5 * (lo + hi);
            double f = mid - e * Math.Sin(mid) - m;

            if (Math.Abs(f) < ConvergenceTolerance || (hi - lo) < 1e-15) return mid;

            if (f < 0.0) lo = mid;
            else hi = mid;
        }

        return 0.5 * (lo + hi);
    }

    /// <summary>
    /// 由偏近点角 E 求真近点角 ν。
    /// 使用 atan2 的半角形式，四个象限自动正确，无需额外符号判断。
    /// </summary>
    public static double TrueAnomalyFromEccentric(double eccentricAnomaly, double eccentricity)
    {
        double halfE = eccentricAnomaly * 0.5;
        double y = Math.Sqrt(1.0 + eccentricity) * Math.Sin(halfE);
        double x = Math.Sqrt(1.0 - eccentricity) * Math.Cos(halfE);
        return NormalizeAngle(2.0 * Math.Atan2(y, x));
    }

    /// <summary>由真近点角 ν 求偏近点角 E。</summary>
    public static double EccentricFromTrueAnomaly(double trueAnomaly, double eccentricity)
    {
        double halfNu = trueAnomaly * 0.5;
        double y = Math.Sqrt(1.0 - eccentricity) * Math.Sin(halfNu);
        double x = Math.Sqrt(1.0 + eccentricity) * Math.Cos(halfNu);
        return NormalizeAngle(2.0 * Math.Atan2(y, x));
    }

    // ─────────────────────────────────────────────────────────────
    // 双曲线（e > 1，a < 0）
    // 与椭圆的根本区别：双曲近点角 H 是实数轴上的值，不做 2π 归一化，
    // 因为双曲线只有一次通过近点，不具备周期性。
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 由双曲平近点角 M 求双曲近点角 H，解 M = e·sinh H − H。
    /// 该方程左端对 H 严格单调递增且为凸函数，牛顿法全域收敛，无需二分兜底。
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">e ≤ 1。</exception>
    public static double SolveHyperbolicAnomaly(double meanAnomaly, double eccentricity)
    {
        if (eccentricity <= 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(eccentricity), eccentricity, "双曲求解要求 e > 1。");
        }

        double e = eccentricity;
        double m = meanAnomaly;

        if (Math.Abs(m) < 1e-12) return 0.0;

        // M 超过 ~1e30 时 sinh 会溢出成 Infinity，位置随之变成 NaN。
        // 双曲线飞到这个距离早已不在任何天体的 SOI 里，没人会看它，
        // 但必须保证返回值是有限数，否则会污染整条链路。
        if (!double.IsFinite(m) || Math.Abs(m) > 1e30)
            m = Math.Clamp(m, -1e30, 1e30);

        double absM = Math.Abs(m);
        double sign = m > 0.0 ? 1.0 : -1.0;

        // 大 M 时 H ≈ ln(2M/e)；小 M 时 H ≈ M。两者拼起来做初值。
        double h = absM < 1.0 ? m : sign * Math.Log(2.0 * absM / e + 1.8);

        for (int iter = 0; iter < 100; iter++)
        {
            double f = e * Math.Sinh(h) - h - m;
            if (!double.IsFinite(f)) break;

            // M 可能很大，用相对容差
            if (Math.Abs(f) < 1e-13 * Math.Max(1.0, absM)) return h;

            double fp = e * Math.Cosh(h) - 1.0;
            if (!double.IsFinite(fp) || Math.Abs(fp) < 1e-15) break;

            double step = f / fp;
            h -= step;

            if (Math.Abs(step) < 1e-14 * Math.Max(1.0, Math.Abs(h))) return h;
        }

        return h;
    }

    /// <summary>由双曲近点角 H 求真近点角 ν（不归一化，范围 ±ν∞）。</summary>
    public static double TrueAnomalyFromHyperbolic(double hyperbolicAnomaly, double eccentricity)
    {
        double e = eccentricity;
        double factor = Math.Sqrt((e + 1.0) / (e - 1.0));
        return 2.0 * Math.Atan(factor * Math.Tanh(hyperbolicAnomaly * 0.5));
    }

    /// <summary>由真近点角 ν 求双曲近点角 H（不归一化）。</summary>
    public static double HyperbolicFromTrueAnomaly(double trueAnomaly, double eccentricity)
    {
        double e = eccentricity;
        double factor = Math.Sqrt((e - 1.0) / (e + 1.0));
        double argument = factor * Math.Tan(trueAnomaly * 0.5);

        // 真近点角接近渐近线 ν∞ = acos(−1/e) 时 tan(ν/2) 趋于无穷，
        // factor·tan 会越过 ±1，而 Atanh 在 |x| ≥ 1 时返回 NaN。
        // 一旦这里出 NaN，整条轨道的平近点角就是 NaN，
        // 之后的每一次 StateAt 都是 NaN——这正是"偶发崩溃"的来源。
        // 渐近线之外本来就没有对应的 H，钉在最接近的边界上即可。
        const double limit = 1.0 - 1e-12;
        argument = Math.Clamp(argument, -limit, limit);

        return 2.0 * Math.Atanh(argument);
    }
}
