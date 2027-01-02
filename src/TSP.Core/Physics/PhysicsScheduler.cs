using System;
using System.Collections.Generic;
using System.Numerics;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.World;

namespace TSP.Core.Physics;

/// <summary>一次显著撞击（首次接触且接近速度 > 1 m/s）的摘要，给音效/特效/日志用。</summary>
public readonly struct VesselContactNotice
{
    public readonly Vessel Self;
    public readonly Vessel? Other;
    public readonly StaticColliderTag OtherTag;
    public readonly double ApproachSpeed;
    public readonly Vector3 LocalPosition;
    public readonly bool RestitutionApplied;

    public VesselContactNotice(Vessel self, Vessel? other, StaticColliderTag tag, double approachSpeed, Vector3 localPosition, bool restitution)
    {
        Self = self;
        Other = other;
        OtherTag = tag;
        ApproachSpeed = approachSpeed;
        LocalPosition = localPosition;
        RestitutionApplied = restitution;
    }
}

/// <summary>
/// 物理调度器（docs/physics/0002 §2.2–2.3）：所有船的物理域真值都在这里。
///
///   · 每艘登记船要么在某个天体的 <see cref="LocalPhysicsWorld" /> 里（动态刚体，自由碰撞），
///     要么在物理气泡外——解析轨道滑行（OnRails）、自身固定 tick 的局部飞行/点火（Vessel.SyncTo 负责），
///     或冻结的落地位姿（不建 body、零成本）。
///   · **预测式进入**：推进前先求"解析轨道 / 局部飞行轨迹 vs 地表 / 其它船"的最早接触时刻，
///     在接触发生**之前**的 tick 把对象物化进世界（把 AdvanceTo 在事件时刻分段），所以接触永远发生在世界里。
///   · **退出**：离开气泡半径（或落地睡着且附近没有别的动态体）的船摘掉刚体，交回轨道或冻结。
///   · 时间加速：世界里存在清醒刚体（或活动船贴地）时由 <see cref="RequiresRealtime" /> 通知 Viewer 压回 1x。
/// </summary>
public sealed class PhysicsScheduler : IDisposable
{
    /// <summary>单次预测窗口（s）：warp 很大时按窗口分段推进，保证预测（采样开普勒状态）不会跨太久失准。</summary>
    public const double MaxPredictionWindow = 300.0;

    private sealed class BodyContext
    {
        public required CelestialBody Body;
        public TerrainSurface? Surface;
        public LocalPhysicsWorld? World;
    }

    private readonly StarSystem _system;
    private readonly Func<CelestialBody, TerrainSurface?> _surfaceOf;
    private readonly SpaceCenterColliderSet? _spaceCenterColliders;
    private readonly PhysicsBubbleSettings _settings;
    private readonly Action<string>? _log;
    private readonly Dictionary<CelestialBody, BodyContext> _contexts = new();
    private readonly List<Vessel> _vessels = new();
    private readonly List<VesselContactNotice> _notices = new();
    private readonly List<(Vessel A, Vessel B, double Until, double UntilGap)> _pendingIgnores = new();
    private Vessel? _activeVessel;
    private double _time = double.NaN;
    private int _promoteCount;
    private int _demoteCount;

    public PhysicsScheduler(
        StarSystem system,
        Func<CelestialBody, TerrainSurface?> surfaceOf,
        SpaceCenterColliderSet? spaceCenterColliders = null,
        PhysicsBubbleSettings? settings = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(surfaceOf);
        _system = system;
        _surfaceOf = surfaceOf;
        _spaceCenterColliders = spaceCenterColliders;
        _settings = settings ?? PhysicsBubbleSettings.Default;
        _log = log;
    }

    public PhysicsBubbleSettings Settings => _settings;

    /// <summary>调度器的当前时刻（上一次 AdvanceTo 的目标时刻）。</summary>
    public double Time => _time;

    /// <summary>累计物化/摘除次数（诊断）。</summary>
    public int PromoteCount => _promoteCount;
    public int DemoteCount => _demoteCount;

    /// <summary>最近一次 AdvanceTo 产生的显著撞击通知。</summary>
    public IReadOnlyList<VesselContactNotice> RecentContacts => _notices;

    /// <summary>世界里还有清醒动态刚体（或活动船在物理世界内）→ Viewer 应把时间倍率压到 1x。</summary>
    public bool RequiresRealtime
    {
        get
        {
            foreach (BodyContext ctx in _contexts.Values)
                if (ctx.World is { AwakeVesselCount: > 0 })
                    return true;
            if (_activeVessel is { InPhysicsWorld: true })
                return true;
            return false;
        }
    }

    public IReadOnlyList<Vessel> RegisteredVessels => _vessels;

    public void Register(Vessel vessel)
    {
        ArgumentNullException.ThrowIfNull(vessel);
        if (_vessels.Contains(vessel)) return;
        _vessels.Add(vessel);
        if (!vessel.HasTerrainForCurrentBody && _surfaceOf(vessel.Body) is { } surface)
            vessel.AttachSurface(surface);
    }

    public void Unregister(Vessel vessel)
    {
        if (_vessels.Remove(vessel) && vessel.InPhysicsWorld && vessel.ContactSolver is { } world)
        {
            world.RemoveVessel(vessel, _time);
            DisposeWorldIfEmpty(world);
        }
    }

    public void SetActive(Vessel? vessel) => _activeVessel = vessel;

    public LocalPhysicsWorld? WorldOf(Vessel vessel)
        => vessel.ContactSolver is { } world && world.Contains(vessel) ? world : null;

    /// <summary>
    /// 立刻把船放进它的天体的物理世界（出生在发射台/地面、分离后立即物化等场合）。
    /// 船应已经摆好位置/姿态（例如 <c>PlaceOnSurface</c>）。
    /// </summary>
    public bool PromoteNow(Vessel vessel, double time)
    {
        if (!_vessels.Contains(vessel)) _vessels.Add(vessel);
        if (vessel.InPhysicsWorld) return true;
        return Promote(vessel, time);
    }

    /// <summary>分离环拆开的两半：限时/限间隙忽略彼此接触（世界还没建时先记下来，物化后补上）。</summary>
    public void IgnorePair(Vessel a, Vessel b, double time, double seconds = 12.0, double untilGap = 4.0)
    {
        _pendingIgnores.Add((a, b, time + seconds, untilGap));
        if (a.ContactSolver is { } wa && wa.Contains(a))
        {
            wa.IgnorePair(a, b, time, seconds, untilGap);
        }
        else if (b.ContactSolver is { } wb && wb.Contains(b))
        {
            wb.IgnorePair(a, b, time, seconds, untilGap);
        }
        else if (_contexts.TryGetValue(a.Body, out BodyContext? ctx) && ctx.World is not null)
        {
            ctx.World.IgnorePair(a, b, time, seconds, untilGap);
        }
    }

    /// <summary>时间重置（VAB 重新发射/场景重置）：销毁所有世界、清空登记，重新从 <paramref name="time" /> 开始。</summary>
    public void Reset(double time)
    {
        foreach (BodyContext ctx in _contexts.Values)
        {
            ctx.World?.Dispose();
            ctx.World = null;
        }
        _contexts.Clear();
        _vessels.Clear();
        _notices.Clear();
        _pendingIgnores.Clear();
        _time = time;
    }

    // ─────────────────────────────────────────────────────────
    // 主推进
    // ─────────────────────────────────────────────────────────

    public void AdvanceTo(StarSystem system, double targetTime)
    {
        if (double.IsNaN(_time))
        {
            _time = targetTime;
            foreach (Vessel v in _vessels)
                if (!v.InPhysicsWorld && !(v.IsOnGround && !v.InPhysicsWorld))
                    v.SyncTo(system, targetTime);
            foreach (BodyContext ctx in _contexts.Values)
                ctx.World?.AdvanceTo(targetTime);
            FinishAdvance(targetTime);
            return;
        }

        if (targetTime <= _time + 1e-12)
        {
            FinishAdvance(_time);
            return;
        }

        double now = _time;
        int guard = 0;
        while (now < targetTime - 1e-12 && guard++ < 8192)
        {
            double horizon = Math.Min(targetTime, now + MaxPredictionWindow);
            double eventTime = horizon;
            var promoteList = new List<Vessel>();

            foreach (Vessel v in _vessels)
            {
                if (v.InPhysicsWorld) continue;
                double t = PredictEntry(v, now, horizon);
                if (double.IsPositiveInfinity(t) || t > horizon + 1e-9) continue;
                if (t < eventTime - 1e-9)
                {
                    eventTime = Math.Max(now, t);
                    promoteList.Clear();
                    promoteList.Add(v);
                }
                else if (Math.Abs(t - eventTime) <= 1e-9)
                {
                    promoteList.Add(v);
                }
            }

            // 非成员推进到事件时刻（冻结的落地物体不动）；
            // 物理世界推进到事件时刻（整世界一次 Timestep）。
            foreach (Vessel v in _vessels)
            {
                if (v.InPhysicsWorld) continue;
                if (IsFrozen(v)) continue;
                v.SyncTo(system, eventTime);
            }

            foreach (BodyContext ctx in _contexts.Values)
                ctx.World?.AdvanceTo(eventTime);

            now = Math.Max(now, eventTime);
            _time = now;

            int promoted = 0;
            foreach (Vessel v in promoteList)
            {
                if (v.InPhysicsWorld) continue;
                if (Promote(v, now)) promoted++;
            }

            if (promoted == 0 && eventTime <= now + 1e-12 && now < targetTime - 1e-12)
            {
                // 预测给出"就在此刻"但物化失败（例如没有装配体）：把剩余时间直接交给常规推进，避免空转。
                foreach (Vessel v in _vessels)
                {
                    if (v.InPhysicsWorld || IsFrozen(v)) continue;
                    v.SyncTo(system, targetTime);
                }

                foreach (BodyContext ctx in _contexts.Values)
                    ctx.World?.AdvanceTo(targetTime);
                now = targetTime;
                _time = targetTime;
                break;
            }
        }

        _time = targetTime;
        FinishAdvance(targetTime);
    }

    private void FinishAdvance(double time)
    {
        _notices.Clear();
        foreach (BodyContext ctx in _contexts.Values)
        {
            LocalPhysicsWorld? world = ctx.World;
            if (world is null) continue;
            foreach (ContactEvent evt in world.DrainImpactEvents())
            {
                if (!world.TryResolveContact(evt, out Vessel? self, out Vessel? other) || self is null)
                    continue;
                _notices.Add(new VesselContactNotice(self, other, evt.OtherTag, evt.ApproachSpeed, evt.LocalPosition, evt.RestitutionApplied));
            }
        }

        Demote(time);
    }

    private static bool IsFrozen(Vessel vessel) => !vessel.InPhysicsWorld && vessel.IsOnGround;

    // ─────────────────────────────────────────────────────────
    // 物化 / 退出
    // ─────────────────────────────────────────────────────────

    private bool Promote(Vessel vessel, double time)
    {
        if (vessel.InPhysicsWorld) return true;
        if (vessel.Assembly is null) return false;
        MassProperties massProperties = vessel.MassProperties;
        if (massProperties.Mass <= 0.0 || !massProperties.Inertia.IsPositive) return false;

        if (!_contexts.TryGetValue(vessel.Body, out BodyContext? ctx))
        {
            TerrainSurface? surface = _surfaceOf(vessel.Body);
            ctx = new BodyContext { Body = vessel.Body, Surface = surface };
            _contexts[vessel.Body] = ctx;
        }

        if (ctx.World is null)
        {
            Double3 position = vessel.StateAt(time).Position;
            Double3 origin = vessel.Body.WorldToBody(position, time);
            SpaceCenterColliderSet? colliders = ReferenceEquals(vessel.Body.Id, SpaceCenterSite.BodyId) ? _spaceCenterColliders : null;
            ctx.World = new LocalPhysicsWorld(vessel.Body, ctx.Surface, origin, time, _settings, colliders);
        }

        vessel.EnterPhysicsWorld(time);
        if (!ctx.World.AddVessel(vessel, time))
        {
            _log?.Invoke($"[physics] promote FAILED {vessel.Id} (bodies={ctx.World.VesselCount})");
            return false;
        }

        _promoteCount++;
        if (_pendingIgnores.Count > 0)
        {
            for (int i = _pendingIgnores.Count - 1; i >= 0; i--)
            {
                (Vessel a, Vessel b, double until, double untilGap) = _pendingIgnores[i];
                if (time >= until) { _pendingIgnores.RemoveAt(i); continue; }
                if (ReferenceEquals(a, vessel) || ReferenceEquals(b, vessel))
                    ctx.World.IgnorePair(a, b, time, Math.Max(0.1, until - time), untilGap);
            }
        }
        _log?.Invoke($"[physics] promote {vessel.Id} t={time:F2}s alt={vessel.SurfaceAltitude:F1}m bodies={ctx.World.VesselCount} tiles={ctx.World.ActiveTileCount}");
        return true;
    }

    private void Demote(double time)
    {
        if (_contexts.Count == 0) return;

        foreach (BodyContext ctx in _contexts.Values)
        {
            LocalPhysicsWorld? world = ctx.World;
            if (world is null) continue;

            IReadOnlyList<Vessel> members = world.Vessels;
            for (int i = 0; i < members.Count; i++)
            {
                Vessel vessel = members[i];
                if (ReferenceEquals(vessel, _activeVessel))
                    continue;
                if (vessel.IsBurning)
                    continue;

                double clearance = vessel.SurfaceAltitude;
                double nearest = world.NearestOtherMemberDistance(vessel);
                bool inContact = world.MemberInContactWithin(vessel, 24);
                int memberCount = world.VesselCount;

                // 只有一艘（活动船单飞）：离地超过气泡半径就交回轨道；
                // 多艘挤在一起时按"最近其它动态体"的距离裁剪，不因为一起飞得高就拆散。
                bool leaveToOrbit = !inContact
                    && ((memberCount <= 1 && clearance > _settings.SimulationRadius)
                        || (memberCount > 1 && nearest > _settings.SimulationRadius + _settings.ReleaseHysteresis
                            && clearance > _settings.SimulationRadius));
                bool leaveFrozen = !leaveToOrbit
                    && !inContact
                    && clearance < 0.5
                    && !world.IsMemberAwake(vessel)
                    && nearest > _settings.SimulationRadius;
                bool leaveFar = !leaveToOrbit && !leaveFrozen
                    && !inContact
                    && clearance > _settings.EntryMargin
                    && nearest > _settings.SimulationRadius + _settings.ReleaseHysteresis;

                if (!leaveToOrbit && !leaveFrozen && !leaveFar)
                    continue;

                world.RemoveVessel(vessel, time);
                if (leaveFrozen)
                    vessel.FreezeAtCurrentState(time);
                else
                    vessel.ExitPhysicsWorldToOrbit(time);

                _demoteCount++;
                _log?.Invoke($"[physics] demote {vessel.Id} t={time:F2}s alt={clearance:F1}m nearest={nearest:F0}m mode={(leaveFrozen ? "frozen" : "orbit")}");
            }

            if (world.VesselCount == 0)
            {
                ctx.World = null;
                world.Dispose();
            }
        }
    }

    private void DisposeWorldIfEmpty(LocalPhysicsWorld world)
    {
        if (world.VesselCount > 0) return;
        foreach (BodyContext ctx in _contexts.Values)
        {
            if (ReferenceEquals(ctx.World, world))
            {
                ctx.World = null;
                break;
            }
        }
        world.Dispose();
    }

    // ─────────────────────────────────────────────────────────
    // 预测式进入
    // ─────────────────────────────────────────────────────────

    private double PredictEntry(Vessel vessel, double now, double horizon)
    {
        double best = double.PositiveInfinity;
        bool frozen = IsFrozen(vessel);

        // 气泡成员资格：已经离某个世界成员不到气泡半径 → 立刻物化（附近的东西都在同一个世界里）。
        foreach (BodyContext ctx in _contexts.Values)
        {
            LocalPhysicsWorld? world = ctx.World;
            if (world is null || !ReferenceEquals(ctx.Body, vessel.Body)) continue;
            IReadOnlyList<Vessel> members = world.Vessels;
            if (members.Count == 0) continue;
            Double3 pv = vessel.Body.WorldToBody(vessel.StateAt(now).Position, now);
            for (int i = 0; i < members.Count; i++)
            {
                Vessel m = members[i];
                if (ReferenceEquals(m, vessel)) continue;
                Double3 pm = m.Body.WorldToBody(m.StateAt(now).Position, now);
                if ((pv - pm).Length < _settings.SimulationRadius)
                    return now;
            }
        }

        if (!frozen)
        {
            double terrain = PredictTerrainEntry(vessel, now, horizon);
            if (terrain < best) best = terrain;
        }

        for (int i = 0; i < _vessels.Count; i++)
        {
            Vessel other = _vessels[i];
            if (ReferenceEquals(other, vessel)) continue;
            if (IsFrozen(other) && frozen) continue;
            double t = PredictPairApproach(vessel, other, now, horizon);
            if (t < best) best = t;
        }

        return best;
    }

    private double BoundingRadius(Vessel vessel)
    {
        if (vessel.Assembly is null) return 2.0;
        double r = vessel.VehicleGeometry.BoundingRadius;
        return r > 0.1 ? r : 2.0;
    }

    private double PredictTerrainEntry(Vessel vessel, double now, double horizon)
    {
        TerrainSurface? surface = vessel.HasTerrainForCurrentBody ? vessel.Surface : null;
        double groundMax = surface is not null ? surface.MeanRadius + surface.MaxElevation : vessel.Body.Radius;
        double shell = groundMax + BoundingRadius(vessel) + _settings.EntryMargin;

        if (vessel.Regime == PhysicsRegime.OnRails && !vessel.IsBurning && !vessel.InPhysicsWorld)
        {
            // 解析轨道 vs 保守球壳：求 (now, horizon] 内的最早进入时刻（近点前 r(t) 单调减小）。
            OrbitState s0 = vessel.StateAt(now);
            double r0 = s0.Position.Length;
            if (r0 <= shell) return now;

            Orbit orbit = vessel.Orbit;
            if (orbit.PeriapsisRadius >= shell) return double.PositiveInfinity;

            double toPeriapsis = orbit.TimeToPeriapsis(now);
            if (!double.IsFinite(toPeriapsis)) return double.PositiveInfinity;

            if (!orbit.Elements.IsElliptic && toPeriapsis <= 0.0)
            {
                // 双曲线已过近点：正在远离，不会再进入。
                return double.PositiveInfinity;
            }

            double tPeri = now + toPeriapsis;
            double upper = Math.Min(horizon, tPeri);
            if (upper <= now + 1e-9) return double.PositiveInfinity;

            double rUpper = orbit.StateAt(upper).Position.Length;
            if (rUpper > shell)
            {
                // 还没降到壳内（or 近点在窗口之外且窗口内没进壳）
                return double.PositiveInfinity;
            }

            // 二分：r(lo) > shell >= r(hi)。
            double lo = now;
            double hi = upper;
            for (int k = 0; k < 48; k++)
            {
                double mid = (lo + hi) * 0.5;
                double rMid = orbit.StateAt(mid).Position.Length;
                if (rMid <= shell) hi = mid;
                else lo = mid;
            }
            return hi;
        }

        // 局部飞行 / 点火 / 物理状态权威（尚未进世界）：用净空 + 接近速度估计。
        if (vessel.IsOnSurface || vessel.IsInWater) return now;
        OrbitState state = vessel.StateAt(now);
        Double3 up = state.Position.Normalized;
        Double3 relVelocity = state.Velocity - vessel.Body.SurfaceVelocityAt(state.Position);
        double closing = -Double3.Dot(relVelocity, up);
        double clearance = vessel.SurfaceAltitudeAt(now);
        if (!double.IsFinite(clearance)) return double.PositiveInfinity;
        if (clearance <= BoundingRadius(vessel) + _settings.EntryMargin) return now;
        if (closing <= 0.01) return double.PositiveInfinity;
        double t = now + (clearance - BoundingRadius(vessel) - _settings.EntryMargin) / closing;
        return t <= horizon ? t : double.PositiveInfinity;
    }

    private double PredictPairApproach(Vessel a, Vessel b, double now, double horizon)
    {
        double rsum = BoundingRadius(a) + BoundingRadius(b) + _settings.EntryMargin;
        bool aRails = a.Regime == PhysicsRegime.OnRails && !a.IsBurning;
        bool bRails = b.Regime == PhysicsRegime.OnRails && !b.IsBurning;

        if (aRails && bRails)
        {
            const int samples = 32;
            double prevT = now;
            if ((a.StateAt(now).Position - b.StateAt(now).Position).Length <= rsum) return now;
            for (int i = 1; i <= samples; i++)
            {
                double t = now + (horizon - now) * i / samples;
                double d = (a.StateAt(t).Position - b.StateAt(t).Position).Length;
                if (d <= rsum)
                {
                    double lo = prevT;
                    double hi = t;
                    for (int k = 0; k < 30; k++)
                    {
                        double mid = (lo + hi) * 0.5;
                        double dm = (a.StateAt(mid).Position - b.StateAt(mid).Position).Length;
                        if (dm <= rsum) hi = mid;
                        else lo = mid;
                    }
                    return hi;
                }
                prevT = t;
            }
            return double.PositiveInfinity;
        }

        OrbitState sa = a.StateAt(now);
        OrbitState sb = b.StateAt(now);
        Double3 va = IsFrozen(a) ? a.Body.SurfaceVelocityAt(sa.Position) : sa.Velocity;
        Double3 vb = IsFrozen(b) ? b.Body.SurfaceVelocityAt(sb.Position) : sb.Velocity;
        Double3 delta = sb.Position - sa.Position;
        double dist = delta.Length;
        if (dist <= rsum) return now;
        Double3 relative = vb - va;
        double closing = -Double3.Dot(relative, delta * (1.0 / dist));
        if (closing <= 0.01) return double.PositiveInfinity;
        double tHit = now + (dist - rsum) / closing;
        return tHit <= horizon ? tHit : double.PositiveInfinity;
    }

    public void Dispose()
    {
        foreach (BodyContext ctx in _contexts.Values)
        {
            ctx.World?.Dispose();
            ctx.World = null;
        }
        _contexts.Clear();
        _vessels.Clear();
    }
}
