using System;
using System.Collections.Generic;
using TSP.Core.Maneuvers;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

public class PatchedConicTrajectoryTests
{
    [Fact]
    public void 双曲逃逸在SOI边界接到父天体轨道()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        CelestialBody tolar = system.Require("tolar");

        double periapsis = tulth.Radius + 200_000.0;
        const double eccentricity = 2.0;
        double semiMajor = periapsis / (1.0 - eccentricity);   // 双曲线 a < 0
        var orbit = new Orbit(
            new OrbitalElements(semiMajor, eccentricity, 0.0895, 0.3, 0.5, 0.1),
            tulth.GravitationalParameter);

        PatchedConicTrajectory trajectory = PatchedConicTrajectory.Predict(
            system, tulth, orbit, 0.0, maxSegments: 2, segmentsPerPatch: 48);

        Assert.Equal(2, trajectory.Segments.Count);

        TrajectorySegment first = trajectory.Segments[0];
        Assert.Same(tulth, first.Center);
        Assert.True(first.EndsAtSoiExit);
        Assert.False(first.EntersChild);
        Assert.Equal(tulth.SphereOfInfluence, first.ClipRadius, 3);

        // 首段每个点都在 SOI 之内，且末点精确落在 SOI 球面上。
        foreach (Double3 point in first.Points)
            Assert.True(point.Length <= tulth.SphereOfInfluence * (1 + 1e-6),
                $"首段点半径 {point.Length:G9} 超出 SOI {tulth.SphereOfInfluence:G9}");

        Assert.InRange(first.Points[^1].Length, tulth.SphereOfInfluence * 0.999999,
            tulth.SphereOfInfluence * 1.000001);

        // 下一段中心切到父天体；切换时刻世界坐标连续（位置在 SOI 边界上一致）。
        TrajectorySegment second = trajectory.Segments[1];
        Assert.Same(tolar, second.Center);
        double switchTime = first.EndTime;
        Assert.Equal(switchTime, second.StartTime, 6);

        OrbitState firstState = first.Orbit.StateAt(switchTime);
        OrbitState secondState = second.Orbit.StateAt(switchTime);

        Double3 worldFirst = tulth.AbsolutePositionAt(switchTime) + firstState.Position;
        Double3 worldSecond = tolar.AbsolutePositionAt(switchTime) + secondState.Position;

        Assert.True(worldFirst.NearlyEquals(worldSecond, 1.0),
            $"SOI 切换处世界位置断开了 {worldFirst.DistanceTo(worldSecond):G6} m");
        Assert.True(first.Points[^1].NearlyEquals(firstState.Position, 1.0),
            "首段折线末点应正好是离界时刻的位置");
        Assert.True(second.Points[0].NearlyEquals(secondState.Position, 1.0),
            "父天体段折线首点应正好是切换时刻的位置");
    }

    [Fact]
    public void 绕母星椭圆在近月点之前进入卫星SOI并切换参考系()
    {
        // 合成系统：root 在原点；child 在半径 D 的圆轨道上。母星椭圆远点正好等于 D，
        // 调整初始相位让远点（+X 方向）与 child 到达 +X 的时刻重合。
        const double rootMu = 1.0e15;
        const double rootRadius = 1.0e6;
        const double childRadius = 1.0e5;
        const double D = 1.0e9;
        const double childSoi = 8.0e7;

        var root = new CelestialBody("root", "Root", rootRadius, rootMu, double.PositiveInfinity);

        double childMeanMotion = Math.Sqrt(rootMu / (D * D * D));
        double vesselA = 0.6 * D;
        double vesselE = 2.0 / 3.0;   // 远点 a(1+e) = D
        double vesselMeanMotion = Math.Sqrt(rootMu / (vesselA * vesselA * vesselA));
        double timeToApoapsis = Math.PI / vesselMeanMotion;

        // child 在 tApo 时刻平近点角为 0 → 位于 +X（SemiMajorAxis 沿 +X）。
        double childM0 = KeplerSolver.NormalizeAngle(-childMeanMotion * timeToApoapsis);
        var childOrbit = new Orbit(
            new OrbitalElements(D, 0.0, 0.0, 0.0, 0.0, childM0),
            rootMu,
            epoch: 0.0);

        var child = new CelestialBody(
            "child", "Child", childRadius, rootMu * 0.01, childSoi,
            parent: root, orbitAroundParent: childOrbit);

        var system = new StarSystem(root).Add(child);

        // 母星轨道近点在 −X（ω = π）→ 远点在 +X；t=0 时恰在近点（M0 = 0）。
        var vesselOrbit = new Orbit(
            new OrbitalElements(vesselA, vesselE, 0.0, 0.0, Math.PI, 0.0),
            rootMu);

        PatchedConicTrajectory trajectory = PatchedConicTrajectory.Predict(
            system, root, vesselOrbit, 0.0, maxSegments: 3, segmentsPerPatch: 32);

        Assert.True(trajectory.Segments.Count >= 2);

        TrajectorySegment first = trajectory.Segments[0];
        Assert.Same(root, first.Center);
        Assert.False(first.EndsAtSoiExit);
        Assert.True(first.EntersChild);
        Assert.Same(child, first.NextBody);
        Assert.True(first.EndTime < timeToApoapsis);

        double entryTime = first.EndTime;
        Double3 childAtEntry = child.AbsolutePositionAt(entryTime);
        Double3 entryWorld = first.Points[^1];   // root 在原点
        double boundaryDistance = entryWorld.DistanceTo(childAtEntry);
        Assert.InRange(boundaryDistance, childSoi * 0.9999, childSoi * 1.0001);

        TrajectorySegment second = trajectory.Segments[1];
        Assert.Same(child, second.Center);
        Assert.Equal(entryTime, second.StartTime, 6);

        OrbitState secondStart = second.Orbit.StateAt(entryTime);
        Double3 secondWorld = child.AbsolutePositionAt(entryTime) + secondStart.Position;
        Assert.True(entryWorld.NearlyEquals(secondWorld, 1.0),
            $"切入子天体 SOI 处世界位置断开了 {entryWorld.DistanceTo(secondWorld):G6} m");

        Assert.InRange(secondStart.Position.Length, childSoi * 0.999999, childSoi * 1.000001);
        Assert.True(second.Points[0].NearlyEquals(secondStart.Position, 1.0));
    }

    [Fact]
    public void 地月转移的节点预测在Tunar_SOI处接入下一段()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        CelestialBody tunar = system.Require("tunar");

        var parking = new Orbit(
            new OrbitalElements(tulth.Radius + 200_000.0, 0.0, 0.0895, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        TransferPlan? maybePlan = TransferPlanner.Plan(
            parking, tulth, tunar, 0.0,
            targetPeriapsis: tunar.Radius + TransferPlanner.DefaultArrivalAltitude,
            burn: new BurnProfile(60_000.0, 100_000.0 * 9.80665, 3_500.0));
        Assert.NotNull(maybePlan);
        TransferPlan plan = maybePlan!.Value;
        Assert.True(plan.IsIntercept);

        ManeuverNode node = plan.ToManeuverNode(parking);
        Orbit postBurn = node.PredictResult(parking);

        PatchedConicTrajectory trajectory = PatchedConicTrajectory.Predict(
            system, tulth, postBurn, node.Time, maxSegments: 4, segmentsPerPatch: 64);

        Assert.True(trajectory.Segments.Count >= 2, "转移预测应至少包含 Tulth 段与 Tunar 段");
        TrajectorySegment first = trajectory.Segments[0];
        TrajectorySegment second = trajectory.Segments[1];

        Assert.Same(tulth, first.Center);
        Assert.True(first.EntersChild, "转移轨道应在离开 Tulth SOI 前进入 Tunar SOI");
        Assert.Same(tunar, first.NextBody);
        Assert.Same(tunar, second.Center);
        Assert.Equal(first.EndTime, second.StartTime, 6);

        double boundary = first.Points[^1].DistanceTo(tunar.RelativePositionAt(first.EndTime));
        Assert.InRange(boundary, tunar.SphereOfInfluence * 0.9999, tunar.SphereOfInfluence * 1.0001);

        OrbitState entry = second.Orbit.StateAt(second.StartTime);
        Assert.InRange(entry.Position.Length, tunar.SphereOfInfluence * 0.999999,
            tunar.SphereOfInfluence * 1.000001);
        Assert.NotNull(second.PointTimes);
        Assert.Equal(second.Points.Length, second.PointTimes!.Length);
        Assert.Equal(second.StartTime, second.PointTimes[0], 3);
        Assert.Equal(second.EndTime, second.PointTimes[^1], 3);

        // 飞掠 Tunar 之后离开其 SOI：应回到 Tulth 参考系形成新的一段大椭圆（焦点在 Tulth，投影时锚点不能漂移）。
        Assert.True(trajectory.Segments.Count >= 3, "飞掠后应还有一段绕 Tulth 的逃逸/椭圆段");
        TrajectorySegment third = trajectory.Segments[2];
        Assert.True(second.EndsAtSoiExit);
        Assert.Same(tulth, third.Center);
        Assert.Equal(second.EndTime, third.StartTime, 6);

        OrbitState exitChild = second.Orbit.StateAt(second.EndTime);
        OrbitState startParent = third.Orbit.StateAt(third.StartTime);
        Double3 worldChild = tunar.AbsolutePositionAt(second.EndTime) + exitChild.Position;
        Double3 worldParent = tulth.AbsolutePositionAt(third.StartTime) + startParent.Position;
        Assert.True(worldChild.NearlyEquals(worldParent, 1.0),
            $"离开 Tunar SOI 处世界位置断开了 {worldChild.DistanceTo(worldParent):G6} m");

        // 截到 1 段时只画 Tulth 段（在 Tunar SOI 入口结束），验证可配置段数生效。
        PatchedConicTrajectory clipped = PatchedConicTrajectory.Predict(
            system, tulth, postBurn, node.Time, maxSegments: 1, segmentsPerPatch: 32);
        Assert.Single(clipped.Segments);
        Assert.True(clipped.Segments[0].EntersChild);
    }

    [Fact]
    public void 默认四段且不可超过上限()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");

        var orbit = new Orbit(
            new OrbitalElements(tulth.Radius + 200_000.0, 0.05, 0.0895, 0.0, 0.0, 0.0),
            tulth.GravitationalParameter);

        PatchedConicTrajectory trajectory = PatchedConicTrajectory.Predict(
            system, tulth, orbit, 0.0, maxSegments: 4, segmentsPerPatch: 24);

        Assert.Single(trajectory.Segments);
        Assert.True(trajectory.Segments[0].IsClosed);
        Assert.True(trajectory.Segments[0].IsInitial);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PatchedConicTrajectory.Predict(system, tulth, orbit, 0.0, maxSegments: 0));
    }
}
