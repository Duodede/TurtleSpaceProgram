using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.World;

namespace TSP.Core.Orbital;

/// <summary>
/// 一段 patched conic：以 <see cref="Center" /> 为中心的一条开普勒轨道，只画有效时间窗
/// [<see cref="StartTime" />, <see cref="EndTime" />] 内的部分（首段可能画完整条截到 SOI 内的轨道）。
/// <see cref="Points" /> 是相对中心天体的位置序列，首尾点对应边界事件，下一段可以从这里接上。
/// </summary>
public sealed class TrajectorySegment
{
    internal TrajectorySegment(
        CelestialBody center,
        Orbit orbit,
        double startTime,
        double endTime,
        Double3[] points,
        double[]? pointTimes,
        bool isClosed,
        bool isInitial,
        CelestialBody? nextBody,
        bool endsAtSoiExit,
        bool entersChild,
        double clipRadius)
    {
        Center = center;
        Orbit = orbit;
        StartTime = startTime;
        EndTime = endTime;
        Points = points;
        PointTimes = pointTimes;
        IsClosed = isClosed;
        IsInitial = isInitial;
        NextBody = nextBody;
        EndsAtSoiExit = endsAtSoiExit;
        EntersChild = entersChild;
        ClipRadius = clipRadius;
    }

    public CelestialBody Center { get; }

    public Orbit Orbit { get; }

    public double StartTime { get; }

    public double EndTime { get; }

    /// <summary>相对中心天体的折线点；首段截断时为出/入界点。</summary>
    public Double3[] Points { get; }

    /// <summary>
    /// 每个折线点对应的绝对时刻（用于显示时按天体在该时刻的位置做层级平移）。
    /// 首段折线在所属天体自己的参考系里展示，不参与次级平移，因此可为 null。
    /// </summary>
    public double[]? PointTimes { get; }

    public bool IsClosed { get; }

    public bool IsInitial { get; }

    /// <summary>本段结束后的新中心（离开 SOI 时为父天体，进入子天体 SOI 时为该子天体）。</summary>
    public CelestialBody? NextBody { get; }

    /// <summary>本段因离开 <see cref="Center" /> 的 SOI 而结束。</summary>
    public bool EndsAtSoiExit { get; }

    /// <summary>本段因进入 <see cref="NextBody" /> 的 SOI 而结束。</summary>
    public bool EntersChild { get; }

    /// <summary>显示时的半径上限：有限 SOI 时为 SOI 半径，根天体双曲线为截断半径。</summary>
    public double ClipRadius { get; }
}

/// <summary>
/// patched conics 轨迹预测：从当前天体与轨道出发，在每个 SOI 边界切换到下一段开普勒轨道，
/// 最多产生 <c>maxSegments</c> 段（默认玩家可设 4）。每段时间上首尾相接：
///   当前天体 SOI 内飞行 → 在 SOI 出界点转到父天体参考系（位置/速度连续）
///   → 在父天体轨道上搜寻子天体 SOI 的进入点（如 Tulth → Tunar）→ 转到子天体参考系 …
/// 只做二体开普勒传播，不做数值积分；到达子天体 SOI 后的轨道由进入瞬间的状态矢量拟合。
/// </summary>
public sealed class PatchedConicTrajectory
{
    private const double RootHyperbolicCutoff = 20.0;
    private const int ChildScanSamples = 1024;
    private const double TwoPi = Math.PI * 2.0;

    private PatchedConicTrajectory(TrajectorySegment[] segments) => Segments = segments;

    public IReadOnlyList<TrajectorySegment> Segments { get; }

    public static PatchedConicTrajectory Predict(
        StarSystem system,
        CelestialBody body,
        Orbit orbit,
        double startTime,
        int maxSegments,
        int segmentsPerPatch = 192)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(body);
        if (maxSegments < 1)
            throw new ArgumentOutOfRangeException(nameof(maxSegments), "至少需要 1 段轨道。");
        if (segmentsPerPatch < 3)
            throw new ArgumentOutOfRangeException(nameof(segmentsPerPatch), "至少需要 3 段采样。");

        var result = new List<TrajectorySegment>(Math.Min(maxSegments, 4));
        CelestialBody center = body;
        Orbit current = orbit;
        double tStart = startTime;
        CelestialBody? excludedChild = null;

        for (int index = 0; index < maxSegments; index++)
        {
            double soi = center.SphereOfInfluence;
            bool finiteSoi = double.IsFinite(soi);

            double exitTime = finiteSoi
                ? (SoiTransition.TimeToExit(current, soi, tStart) ?? double.PositiveInfinity)
                : double.PositiveInfinity;
            double clipRadius = finiteSoi
                ? soi
                : current.Elements.IsElliptic
                    ? double.PositiveInfinity
                    : current.PeriapsisRadius * RootHyperbolicCutoff;

            double horizon = exitTime;
            if (!double.IsFinite(horizon))
            {
                horizon = current.Elements.IsElliptic
                    ? tStart + current.Period
                    : TimeToRadius(current, tStart, clipRadius);
            }

            // 在本中心天体的所有子天体里寻找下一个 SOI 进入时刻（早于离开本 SOI 才算）。
            double childTime = double.PositiveInfinity;
            CelestialBody? child = null;
            if (horizon > tStart + 1e-6)
            {
                foreach (CelestialBody candidate in system.ChildrenOf(center))
                {
                    if (ReferenceEquals(candidate, excludedChild)) continue;
                    double? entry = FindChildSoiEntry(current, candidate, tStart, horizon);
                    if (entry is { } candidateTime && candidateTime < childTime)
                    {
                        childTime = candidateTime;
                        child = candidate;
                    }
                }
            }

            bool exits = double.IsFinite(exitTime) && exitTime <= childTime;
            bool enters = child is not null && childTime < exitTime;

            double tEnd;
            if (exits)
                tEnd = exitTime;
            else if (enters)
                tEnd = childTime;
            else
                tEnd = current.Elements.IsElliptic
                    ? tStart + current.Period
                    : Math.Min(horizon, TimeToRadius(current, tStart, clipRadius));

            if (!(tEnd > tStart))
                tEnd = tStart + 1e-6;

            Double3[] points;
            double[]? pointTimes = null;
            bool closed = false;

            if (index == 0)
            {
                if (exits || (!enters && !current.Elements.IsElliptic))
                {
                    // 首段展示完整截在 SOI 内的轨道（椭圆是 SOI 内弧段，双曲线严格止于 SOI）；
                    // 弧段按入界 → 近点 → 出界排列，末点正好是出界点，后面一段从这个点接出去。
                    OrbitPolyline line = OrbitPolyline.FromOrbit(
                        current, segmentsPerPatch, RootHyperbolicCutoff, finiteSoi ? soi : double.PositiveInfinity);
                    points = line.Points;
                    closed = line.IsClosed;
                }
                else if (enters)
                {
                    if (current.Elements.IsElliptic)
                    {
                        // 闭合椭圆内进入子天体 SOI：画完整一圈，但让末点落在进入 SOI 的时刻，
                        // 这样下一段能锚在同一个世界点上。
                        points = SampleFullLoopEndingAt(current, tEnd, segmentsPerPatch, out pointTimes);
                        closed = true;
                    }
                    else
                    {
                        points = SampleArc(current, tStart, tEnd, segmentsPerPatch, out pointTimes);
                    }
                }
                else
                {
                    OrbitPolyline line = OrbitPolyline.FromOrbit(
                        current, segmentsPerPatch, RootHyperbolicCutoff, double.PositiveInfinity);
                    points = line.Points;
                    closed = line.IsClosed;
                }
            }
            else if (exits || enters)
            {
                points = SampleArc(current, tStart, tEnd, segmentsPerPatch, out pointTimes);
            }
            else if (current.Elements.IsElliptic)
            {
                points = SampleArc(current, tStart, tStart + current.Period, segmentsPerPatch, out pointTimes);
                closed = true;
            }
            else
            {
                points = SampleArc(current, tStart, tEnd, segmentsPerPatch, out pointTimes);
            }

            if (exits)
            {
                CelestialBody parent = center.Parent!;
                result.Add(new TrajectorySegment(
                    center, current, tStart, tEnd, points, pointTimes, closed, index == 0,
                    parent, endsAtSoiExit: true, entersChild: false, clipRadius));

                if (index + 1 >= maxSegments)
                    break;

                Orbit next;
                try
                {
                    next = SoiTransition.ToParentFrame(current, center, tEnd);
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                {
                    break;
                }

                excludedChild = center;
                center = parent;
                current = next;
                tStart = tEnd;
                continue;
            }

            if (enters)
            {
                result.Add(new TrajectorySegment(
                    center, current, tStart, tEnd, points, pointTimes, closed, index == 0,
                    child, endsAtSoiExit: false, entersChild: true, clipRadius));

                if (index + 1 >= maxSegments)
                    break;

                Orbit next;
                try
                {
                    next = SoiTransition.ToChildFrame(current, child!, tEnd);
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                {
                    break;
                }

                excludedChild = null;
                center = child!;
                current = next;
                tStart = tEnd;
                continue;
            }

            result.Add(new TrajectorySegment(
                center, current, tStart, tEnd, points, pointTimes, closed, index == 0,
                null, endsAtSoiExit: false, entersChild: false, clipRadius));
            break;
        }

        return new PatchedConicTrajectory(result.ToArray());
    }

    /// <summary>
    /// 双曲线轨道从 fromTime 到半径达到 radius（出界侧）的时刻；椭圆返回一个周期后。
    /// </summary>
    private static double TimeToRadius(Orbit orbit, double fromTime, double radius)
    {
        if (orbit.Elements.IsElliptic)
            return fromTime + orbit.Period;

        OrbitalElements elements = orbit.Elements;
        double e = elements.Eccentricity;
        double a = elements.SemiMajorAxis;   // < 0

        double r = Math.Max(radius, orbit.PeriapsisRadius * (1.0 + 1e-9));
        double coshMax = (1.0 - (r / a)) / e;
        if (coshMax <= 1.0)
            return fromTime;

        double hMax = Math.Acosh(coshMax);
        double meanAtRadius = (e * Math.Sinh(hMax)) - hMax;
        double meanNow = elements.MeanAnomalyAtEpoch + (orbit.MeanMotion * (fromTime - orbit.Epoch));
        if (meanAtRadius <= meanNow)
            return fromTime;

        return fromTime + ((meanAtRadius - meanNow) / orbit.MeanMotion);
    }

    private static double? FindChildSoiEntry(
        Orbit orbit,
        CelestialBody child,
        double fromTime,
        double untilTime)
    {
        double span = untilTime - fromTime;
        if (!(span > 1e-6))
            return null;

        double Gap(double time) =>
            orbit.StateAt(time).Position.DistanceTo(child.RelativePositionAt(time)) - child.SphereOfInfluence;

        double previousTime = fromTime;
        double previousGap = Gap(previousTime);

        // 起点已经在 SOI 内（例如刚进入时的边界点）不算"进入"，向前找下一个真正的入界。
        if (previousGap <= 0.0)
            return null;

        double step = span / ChildScanSamples;
        for (int i = 1; i <= ChildScanSamples; i++)
        {
            double time = i == ChildScanSamples ? untilTime : fromTime + (step * i);
            double gap = Gap(time);

            if (gap <= 0.0)
            {
                double lo = previousTime;
                double hi = time;
                for (int iteration = 0; iteration < 60; iteration++)
                {
                    double mid = 0.5 * (lo + hi);
                    if (Gap(mid) <= 0.0) hi = mid;
                    else lo = mid;

                    if (hi - lo < 1e-4) break;
                }

                return 0.5 * (lo + hi);
            }

            previousTime = time;
            previousGap = gap;
        }

        return null;
    }

    private static Double3[] SampleArc(
        Orbit orbit,
        double startTime,
        double endTime,
        int segments,
        out double[] pointTimes)
    {
        var points = new Double3[segments + 1];
        pointTimes = new double[segments + 1];

        if (!(endTime > startTime))
        {
            Double3 atStart = orbit.StateAt(startTime).Position;
            for (int i = 0; i <= segments; i++)
            {
                points[i] = atStart;
                pointTimes[i] = startTime;
            }

            return points;
        }

        double e = orbit.Elements.Eccentricity;
        double meanMotion = orbit.MeanMotion;
        double epoch = orbit.Epoch;
        double m0 = orbit.Elements.MeanAnomalyAtEpoch;

        if (orbit.Elements.IsElliptic)
        {
            double startE = UnwrappedEccentricAnomaly(orbit, startTime, e);
            double endE = UnwrappedEccentricAnomaly(orbit, endTime, e);
            for (int i = 0; i <= segments; i++)
            {
                double eccentricAnomaly = startE + ((endE - startE) * i / segments);
                double meanAnomaly = eccentricAnomaly - (e * Math.Sin(eccentricAnomaly));
                points[i] = orbit.StateAtMeanAnomaly(meanAnomaly).Position;
                pointTimes[i] = epoch + ((meanAnomaly - m0) / meanMotion);
            }

            return points;
        }

        double startH = UnwrappedHyperbolicAnomaly(orbit, startTime, e);
        double endH = UnwrappedHyperbolicAnomaly(orbit, endTime, e);
        for (int i = 0; i <= segments; i++)
        {
            double h = startH + ((endH - startH) * i / segments);
            double meanAnomaly = (e * Math.Sinh(h)) - h;
            points[i] = orbit.StateAtMeanAnomaly(meanAnomaly).Position;
            pointTimes[i] = epoch + ((meanAnomaly - m0) / meanMotion);
        }

        return points;
    }

    private static Double3[] SampleFullLoopEndingAt(
        Orbit orbit,
        double endTime,
        int segments,
        out double[] pointTimes)
    {
        var points = new Double3[segments + 1];
        pointTimes = new double[segments + 1];

        double e = orbit.Elements.Eccentricity;
        double meanMotion = orbit.MeanMotion;
        double epoch = orbit.Epoch;
        double m0 = orbit.Elements.MeanAnomalyAtEpoch;
        double endE = UnwrappedEccentricAnomaly(orbit, endTime, e);
        double startE = endE - TwoPi;

        for (int i = 0; i <= segments; i++)
        {
            double eccentricAnomaly = startE + ((TwoPi * i) / segments);
            double meanAnomaly = eccentricAnomaly - (e * Math.Sin(eccentricAnomaly));
            points[i] = orbit.StateAtMeanAnomaly(meanAnomaly).Position;
            pointTimes[i] = epoch + ((meanAnomaly - m0) / meanMotion);
        }

        return points;
    }

    private static double UnwrappedEccentricAnomaly(Orbit orbit, double time, double e)
    {
        double raw = orbit.Elements.MeanAnomalyAtEpoch +
                     (orbit.MeanMotion * (time - orbit.Epoch));
        double cycles = Math.Floor(raw / TwoPi);
        double remainder = raw - (cycles * TwoPi);
        double eccentric = KeplerSolver.SolveEccentricAnomaly(remainder, e);
        return (cycles * TwoPi) + eccentric;
    }

    private static double UnwrappedHyperbolicAnomaly(Orbit orbit, double time, double e)
    {
        double raw = orbit.Elements.MeanAnomalyAtEpoch +
                     (orbit.MeanMotion * (time - orbit.Epoch));
        return KeplerSolver.SolveHyperbolicAnomaly(raw, e);
    }
}
