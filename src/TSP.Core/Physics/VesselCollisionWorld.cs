using System;
using System.Collections.Generic;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;
using BepuUtilities.Memory;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Vessels;
using TSP.Core.World;

namespace TSP.Core.Physics;

/// <summary>
/// 两艘/多艘船靠近时的**逐零件**刚体碰撞求解器（Bepu）。
///
/// 每艘船用 <see cref="PartCompoundShape" /> 建复合碰撞体：每个零件一个形状（圆柱/扁圆柱/截锥凸包），
/// 相对湿质心定位——与地面接触同一套几何，不做整船胶囊或包围盒近似。
/// 处于本求解器内的船（<see cref="Vessel.CollisionPhysicsActive" />）暂停解析轨道推进，
/// 由这里的刚体每固定 tick 演化；离开碰撞域时按最后状态重新拟合解析轨道。
/// 推进剂消耗、手动点火、姿控力矩（SAS/手动/反作用轮）与推力由
/// <see cref="Vessel.StepCollisionPhysics" /> 每 tick 计算，再以冲量形式施加到对应刚体
/// （与地面 Bepu 接触求解器同一套口径，碰撞域的船仍可正常点火、转向）。
///
/// 宽相触发判据见 <see cref="VesselCollisionProximity" />；它只决定"何时启动精确求解"，不参与碰撞响应。
/// 坐标：相对公共天体质心的惯性系，再减去局部原点 <see cref="_origin" /> 以保持 float32 精度。
/// </summary>
public sealed class VesselCollisionWorld : IDisposable
{
    private const float FixedStep = (float)PhysicsConstants.FixedDt;

    private readonly CelestialBody _body;
    private readonly Double3 _origin;
    private readonly BufferPool _pool = new();
    private readonly Simulation _simulation;
    private readonly GravityState _gravityState = new();
    private readonly ContactState _contactState = new();
    private readonly PairFilter _pairFilter = new();
    private readonly List<Member> _members = new();

    private double _time;

    private sealed class Member
    {
        public required Vessel Vessel { get; init; }
        public required BodyHandle Body { get; init; }

        /// <summary>刚体当前质量（kg）；推进剂消耗后随 Vessel.TotalMass 热更新惯量。</summary>
        public float Mass;
    }

    /// <summary>求解器当前推进到的游戏时刻（固定 tick 边界）。</summary>
    public double Time => _time;

    /// <summary>参与本碰撞域的船数。</summary>
    public int VesselCount => _members.Count;

    /// <summary>碰撞域里的船列表快照（诊断/释放判定用）。</summary>
    public IReadOnlyList<Vessel> Vessels
    {
        get
        {
            var list = new List<Vessel>(_members.Count);
            foreach (Member member in _members)
                list.Add(member.Vessel);
            return list;
        }
    }

    /// <summary>推进过的固定 tick 总数。</summary>
    public long StepCalls { get; private set; }

    /// <summary>最近一个 tick 的接触流形数。</summary>
    public int LastContactCount => _contactState.LastStep;

    /// <summary>发生接触的 tick 数（诊断/测试用）。</summary>
    public long ContactFrames { get; private set; }

    public VesselCollisionWorld(CelestialBody body, Double3 origin, double time)
    {
        ArgumentNullException.ThrowIfNull(body);
        _body = body;
        _origin = origin;
        _time = time;

        _simulation = Simulation.Create(
            _pool,
            new ContactCallbacks(_contactState, _pairFilter),
            new GravityIntegrator(_gravityState),
            new SolveDescription(velocityIterationCount: 16, substepCount: 2));
    }

    /// <summary>
    /// 让 <paramref name="a" /> 与 <paramref name="b" /> 之间不生成接触（其余船照常碰撞）。
    /// 分离环刚拆开的两半用这个做碰撞免疫：分离瞬间两半的碰撞体还嵌在一起
    /// （罩子套着发动机、分离环贴着发动机底面），若立刻互相碰撞会被求解器"焊"住不分开。
    /// </summary>
    public void IgnorePair(Vessel a, Vessel b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        _pairFilter.IgnorePair(a, b);
    }

    public bool Contains(Vessel vessel)
    {
        for (int i = 0; i < _members.Count; i++)
            if (ReferenceEquals(_members[i].Vessel, vessel))
                return true;
        return false;
    }

    /// <summary>
    /// 把一艘船加入碰撞域：用其装配体逐零件建复合碰撞体，按当前状态建刚体。
    /// 只接受同一中心天体、未落地、未挂地面求解器、不在其它碰撞域中的船。
    /// **点火中的船同样可以进入**：推力与推进剂消耗在域内由 <see cref="Vessel.StepCollisionPhysics" />
    /// 每 tick 施加/结算（旧实现排除点火船，会让"先点火再靠近"的两船互相穿过）。
    /// </summary>
    public bool AddVessel(Vessel vessel, double time)
    {
        ArgumentNullException.ThrowIfNull(vessel);
        if (!ReferenceEquals(vessel.Body, _body))
            return false;
        if (vessel.Assembly is null)
            return false;
        if (vessel.IsOnGround || vessel.ContactSolver is not null || vessel.CollisionPhysicsActive)
            return false;
        if (Contains(vessel))
            return false;

        MassProperties massProperties = vessel.MassProperties;
        if (massProperties.Mass <= 0.0 || !massProperties.Inertia.IsPositive)
            return false;

        TypedIndex shape = PartCompoundShape.Build(
            _pool, _simulation.Shapes, vessel.Assembly, vessel.PropellantMass, massProperties.CenterOfMassLocal);

        OrbitState state = vessel.StateAt(time);
        Double3 localPosition = state.Position - _origin;
        Quat orientation = vessel.Attitude.Orientation.Normalized;
        Double3 angularWorld = orientation.Rotate(vessel.Attitude.AngularVelocity);

        var pose = new RigidPose(
            new Vector3((float)localPosition.X, (float)localPosition.Y, (float)localPosition.Z),
            ToQuaternion(orientation));
        var collidable = new CollidableDescription(
            shape,
            0.02f,
            0.5f,
            ContinuousDetection.Continuous(1e-3f, 0.0f));
        BodyHandle body = _simulation.Bodies.Add(BodyDescription.CreateDynamic(
            pose,
            BepuContactWorld.ToBodyInertia((float)massProperties.Mass, massProperties.Inertia),
            collidable,
            new BodyActivityDescription(-1f, 0)));

        BodyReference created = _simulation.Bodies[body];
        created.Velocity = new BodyVelocity
        {
            Linear = new Vector3((float)state.Velocity.X, (float)state.Velocity.Y, (float)state.Velocity.Z),
            Angular = new Vector3((float)angularWorld.X, (float)angularWorld.Y, (float)angularWorld.Z),
        };

        vessel.EnterCollisionPhysics();
        vessel.SetCollisionPhysicsState(time, state.Position, state.Velocity, orientation, vessel.Attitude.AngularVelocity);
        _members.Add(new Member { Vessel = vessel, Body = body, Mass = (float)massProperties.Mass });
        _pairFilter.Register(body.Value, vessel);
        return true;
    }

    /// <summary>
    /// 推进到 <paramref name="targetTime" />：按固定 1/120 s 走整数个 tick，每步写回各船状态。
    /// 剩余不足一个 tick 的部分留给 <see cref="Vessel.StateAt" /> 外推（与地面 Bepu 同一口径）。
    /// </summary>
    public void AdvanceTo(double targetTime)
    {
        if (_members.Count == 0)
            return;

        // 时间倒退（重置场景）时只把时钟对齐，不模拟。
        if (targetTime < _time)
        {
            _time = targetTime;
            SyncVessels();
            return;
        }

        Double3 gravity = GravityAtOrigin();
        while (_time + PhysicsConstants.FixedDt <= targetTime + 1e-9)
        {
            _gravityState.Value = new Vector3((float)gravity.X, (float)gravity.Y, (float)gravity.Z);

            // 每 tick 先结算各船的点火/推进剂/姿控力矩，并以冲量施加到刚体（与地面 Bepu 求解器同口径）。
            double step = PhysicsConstants.FixedDt;
            float stepF = (float)step;
            foreach (Member member in _members)
            {
                Vessel vessel = member.Vessel;
                vessel.StepCollisionPhysics(step, out Double3 thrustWorld, out Double3 torqueWorld);

                BodyReference body = _simulation.Bodies[member.Body];
                if (thrustWorld.LengthSquared > 0.0 || torqueWorld.LengthSquared > 0.0)
                {
                    body.Awake = true;
                    if (thrustWorld.LengthSquared > 0.0)
                    {
                        var force = new Vector3((float)thrustWorld.X, (float)thrustWorld.Y, (float)thrustWorld.Z);
                        BodyVelocity velocity = body.Velocity;
                        velocity.Linear += force * (stepF / member.Mass);
                        body.Velocity = velocity;
                        vessel.RecordSolverThrust(thrustWorld.Length);
                    }

                    if (torqueWorld.LengthSquared > 0.0)
                    {
                        var torque = new Vector3((float)torqueWorld.X, (float)torqueWorld.Y, (float)torqueWorld.Z);
                        body.ApplyAngularImpulse(torque * stepF);
                    }
                }

                // 推进剂消耗后热更新刚体质量/惯量（不重建求解器）。
                float massNow = (float)vessel.TotalMass;
                if (MathF.Abs(massNow - member.Mass) > 1e-4f && vessel.Inertia.IsPositive)
                {
                    member.Mass = massNow;
                    body.SetLocalInertia(BepuContactWorld.ToBodyInertia(massNow, vessel.Inertia));
                }
            }

            _simulation.Timestep(FixedStep);
            _contactState.EndStep();
            StepCalls++;
            if (_contactState.LastStep > 0)
                ContactFrames++;
            _time += PhysicsConstants.FixedDt;
            SyncVessels();
        }

        // 不足一个 tick 的剩余时间由 Vessel.StateAt 外推；这里把最新位置写在 _clock=_time 上。
        // SyncVessels 已在最后一步调用；若一帧内不足一步则保持上一 tick 状态不变（外推仍正确）。
    }

    private Double3 GravityAtOrigin()
    {
        double mu = _body.GravitationalParameter;
        double r2 = _origin.LengthSquared;
        double r = Math.Sqrt(r2);
        if (r < 1e-6)
            return Double3.Zero;
        return _origin * (-mu / (r2 * r));
    }

    private void SyncVessels()
    {
        foreach (Member member in _members)
        {
            BodyReference body = _simulation.Bodies[member.Body];
            Quaternion q = body.Pose.Orientation;
            Quat orientation = new(q.X, q.Y, q.Z, q.W);
            if (orientation.LengthSquared < 1e-12)
                orientation = Quat.Identity;
            else
                orientation = orientation.Normalized;

            Double3 position = _origin + new Double3(body.Pose.Position.X, body.Pose.Position.Y, body.Pose.Position.Z);
            Double3 velocity = new(body.Velocity.Linear.X, body.Velocity.Linear.Y, body.Velocity.Linear.Z);
            Double3 angularWorld = new(body.Velocity.Angular.X, body.Velocity.Angular.Y, body.Velocity.Angular.Z);
            Double3 angularBody = orientation.Conjugate.Rotate(angularWorld);

            member.Vessel.SetCollisionPhysicsState(_time, position, velocity, orientation, angularBody);
        }
    }

    /// <summary>所有船对的宽相逐零件包围球间隙是否都已大于 <paramref name="margin" />。</summary>
    public bool AllBroadGapsAbove(double time, double margin)
    {
        for (int i = 0; i < _members.Count; i++)
        {
            for (int j = i + 1; j < _members.Count; j++)
            {
                if (VesselCollisionProximity.PartGap(_members[i].Vessel, _members[j].Vessel, time) <= margin)
                    return false;
            }
        }

        return true;
    }

    /// <summary>让所有船离开碰撞域并交回解析轨道（不释放求解器本身，随后应 Dispose）。</summary>
    public void ReleaseVessels(double time)
    {
        foreach (Member member in _members)
            member.Vessel.ExitCollisionPhysics(time);
        _members.Clear();
    }

    public void Dispose()
    {
        _simulation.Dispose();
        _pool.Clear();
    }

    private static Quaternion ToQuaternion(Quat rotation)
        => new((float)rotation.X, (float)rotation.Y, (float)rotation.Z, (float)rotation.W);

    /// <summary>
    /// 碰撞域内的"不接触船对"表（引用类型：Simulation 会复制回调 struct，状态必须共享同一份）。
    /// </summary>
    private sealed class PairFilter
    {
        private readonly Dictionary<int, Vessel> _byBody = new();
        private readonly HashSet<(Vessel A, Vessel B)> _ignored = new();

        public void Register(int bodyHandle, Vessel vessel) => _byBody[bodyHandle] = vessel;

        public void IgnorePair(Vessel a, Vessel b) => _ignored.Add((a, b));

        public bool ShouldIgnore(int handleA, int handleB)
        {
            if (_ignored.Count == 0) return false;
            if (!_byBody.TryGetValue(handleA, out Vessel? vesselA) || !_byBody.TryGetValue(handleB, out Vessel? vesselB))
                return false;
            return _ignored.Contains((vesselA, vesselB)) || _ignored.Contains((vesselB, vesselA));
        }
    }

    private struct ContactCallbacks : INarrowPhaseCallbacks
    {
        public ContactState State;
        public PairFilter Filter;

        public ContactCallbacks(ContactState state, PairFilter filter)
        {
            State = state;
            Filter = filter;
        }

        public void Initialize(Simulation simulation)
        {
        }

        public bool AllowContactGeneration(
            int workerIndex,
            CollidableReference a,
            CollidableReference b,
            ref float speculativeMargin)
        {
            if (a.Mobility == CollidableMobility.Dynamic && b.Mobility == CollidableMobility.Dynamic
                && Filter.ShouldIgnore(a.BodyHandle.Value, b.BodyHandle.Value))
            {
                return false;
            }

            speculativeMargin = Math.Clamp(speculativeMargin, 0.02f, 0.25f);
            return true;
        }

        public bool AllowContactGeneration(
            int workerIndex,
            CollidablePair pair,
            int childIndexA,
            int childIndexB)
            => true;

        public bool ConfigureContactManifold<TManifold>(
            int workerIndex,
            CollidablePair pair,
            ref TManifold manifold,
            out PairMaterialProperties pairMaterial)
            where TManifold : unmanaged, IContactManifold<TManifold>
        {
            // 金属对金属：摩擦系数略低于地面，避免船体像粘在地上一样。
            pairMaterial.FrictionCoefficient = 0.55f;
            pairMaterial.MaximumRecoveryVelocity = 3f;
            pairMaterial.SpringSettings = new SpringSettings(60f, 1f);
            State.RecordContact();
            return true;
        }

        public bool ConfigureContactManifold(
            int workerIndex,
            CollidablePair pair,
            int childIndexA,
            int childIndexB,
            ref ConvexContactManifold manifold)
        {
            State.RecordContact();
            return true;
        }

        public void Dispose()
        {
        }
    }

    private sealed class GravityState
    {
        public Vector3 Value = new(0f, -9.8f, 0f);
    }

    private sealed class ContactState
    {
        private int _contactsThisStep;

        public int LastStep { get; private set; }

        public void EndStep()
        {
            LastStep = _contactsThisStep;
            _contactsThisStep = 0;
        }

        public void RecordContact() => _contactsThisStep++;
    }

    private struct GravityIntegrator : IPoseIntegratorCallbacks
    {
        public GravityState State;

        public GravityIntegrator(GravityState state) => State = state;

        public readonly AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;

        public readonly bool AllowSubstepsForUnconstrainedBodies => true;

        public readonly bool IntegrateVelocityForKinematics => false;

        public void Initialize(Simulation simulation)
        {
        }

        public void PrepareForIntegration(float dt)
        {
        }

        public void IntegrateVelocity(
            Vector<int> bodyIndices,
            Vector3Wide position,
            QuaternionWide orientation,
            BodyInertiaWide localInertia,
            Vector<int> integrationMask,
            int workerIndex,
            Vector<float> dt,
            ref BodyVelocityWide velocity)
        {
            velocity.Linear += Vector3Wide.Broadcast(State.Value) * dt;
        }

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// 船-船碰撞的宽相与触发判据。用**逐零件包围球**（每个零件的轴对齐包围球，比整船单球紧得多）
/// 决定何时启动/关闭精确的逐零件 <see cref="VesselCollisionWorld" /> 与何时压时间加速；
/// 它只做"要不要启动精确求解"的粗判，绝不参与碰撞面、接触点或冲量的计算。
/// </summary>
public static class VesselCollisionProximity
{
    /// <summary>逐零件包围球间隙小于它就开始精确求解（m）。</summary>
    public const double ActivateMargin = 2.5;

    /// <summary>逐零件包围球间隙大于它才释放（m，迟滞）。</summary>
    public const double ReleaseMargin = 12.0;

    /// <summary>时间加速压回 1x 的逐零件包围球间隙（m）。</summary>
    public const double WarpClampGap = 120.0;

    /// <summary>
    /// 两船**逐零件包围球**之间的最小间隙（m，负值表示某对零件包围球重叠）。
    /// 只是宽相：启动精确求解的阈值，不是碰撞判定。
    /// </summary>
    public static double PartGap(Vessel a, Vessel b, double time)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        VesselAssembly? assemblyA = a.Assembly;
        VesselAssembly? assemblyB = b.Assembly;
        if (assemblyA is null || assemblyB is null || assemblyA.Parts.Count == 0 || assemblyB.Parts.Count == 0)
            return (a.WorldPositionAt(time) - b.WorldPositionAt(time)).Length - 2.0;

        Double3 posA = a.WorldPositionAt(time);
        Double3 posB = b.WorldPositionAt(time);
        Quat orientationA = a.Attitude.Orientation;
        Quat orientationB = b.Attitude.Orientation;
        Double3 comA = a.CenterOfMassLocal;
        Double3 comB = b.CenterOfMassLocal;

        double minGap = double.PositiveInfinity;
        for (int i = 0; i < assemblyA.Parts.Count; i++)
        {
            PartInstance pa = assemblyA.Parts[i];
            Double3 localA = new(pa.OffsetX - comA.X, pa.CenterOffset - comA.Y, pa.OffsetZ - comA.Z);
            Double3 centerA = posA + orientationA.Rotate(localA);
            double radiusA = PartSphereRadius(pa.Definition);

            for (int j = 0; j < assemblyB.Parts.Count; j++)
            {
                PartInstance pb = assemblyB.Parts[j];
                Double3 localB = new(pb.OffsetX - comB.X, pb.CenterOffset - comB.Y, pb.OffsetZ - comB.Z);
                Double3 centerB = posB + orientationB.Rotate(localB);
                double gap = (centerA - centerB).Length - radiusA - PartSphereRadius(pb.Definition);
                if (gap < minGap)
                    minGap = gap;
            }
        }

        return minGap;
    }

    private static double PartSphereRadius(PartDefinition definition)
    {
        double halfLength = definition.Length * 0.5;
        double radius = Math.Max(definition.Diameter, definition.TopDiameter) * 0.5;
        return Math.Sqrt((halfLength * halfLength) + (radius * radius));
    }

    /// <summary>判为"正在接近"的最小相对接近速度（m/s）。</summary>
    public const double ApproachSpeedThreshold = 0.01;

    /// <summary>
    /// 宽相触发判据：两船逐零件包围球的最小间隙 ≤ <paramref name="margin" />，
    /// 且余量内的某对零件正在互相接近。相对接近速度按**零件接触点**计算
    /// （质心线速度 + 两船姿态角速度 ω×r），所以两船没有平动、只是姿态转到
    /// 侧挂件扫到对方时同样会被判定为接近、启动精确求解。
    /// 这里只做"要不要启动求解器"的判据，不参与接触面/冲量计算。
    /// </summary>
    public static bool HasApproachingParts(
        Vessel a,
        Vessel b,
        double time,
        double margin,
        out double gap,
        out double approachSpeed)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        gap = double.PositiveInfinity;
        approachSpeed = 0.0;

        VesselAssembly? assemblyA = a.Assembly;
        VesselAssembly? assemblyB = b.Assembly;
        Double3 posA = a.WorldPositionAt(time);
        Double3 posB = b.WorldPositionAt(time);

        if (assemblyA is null || assemblyB is null || assemblyA.Parts.Count == 0 || assemblyB.Parts.Count == 0)
        {
            Double3 fallbackDelta = posB - posA;
            double fallbackDistance = fallbackDelta.Length;
            gap = fallbackDistance - 2.0;
            if (gap > margin || fallbackDistance <= 1e-9)
                return false;
            Double3 relativeFallback = b.WorldVelocityAt(time) - a.WorldVelocityAt(time);
            approachSpeed = -Double3.Dot(relativeFallback, fallbackDelta * (1.0 / fallbackDistance));
            return approachSpeed > ApproachSpeedThreshold;
        }

        Quat orientationA = a.Attitude.Orientation;
        Quat orientationB = b.Attitude.Orientation;
        Double3 velocityA = a.WorldVelocityAt(time);
        Double3 velocityB = b.WorldVelocityAt(time);
        Double3 omegaAWorld = orientationA.Rotate(a.Attitude.AngularVelocity);
        Double3 omegaBWorld = orientationB.Rotate(b.Attitude.AngularVelocity);
        Double3 comA = a.CenterOfMassLocal;
        Double3 comB = b.CenterOfMassLocal;
        Double3 fallbackNormal = posB - posA;
        if (fallbackNormal.LengthSquared < 1e-12)
            fallbackNormal = Double3.UnitX;
        fallbackNormal = fallbackNormal.Normalized;

        double minGap = double.PositiveInfinity;
        double maxApproach = 0.0;
        for (int i = 0; i < assemblyA.Parts.Count; i++)
        {
            PartInstance pa = assemblyA.Parts[i];
            Double3 localA = new(pa.OffsetX - comA.X, pa.CenterOffset - comA.Y, pa.OffsetZ - comA.Z);
            Double3 rA = orientationA.Rotate(localA);
            Double3 centerA = posA + rA;
            double radiusA = PartSphereRadius(pa.Definition);

            for (int j = 0; j < assemblyB.Parts.Count; j++)
            {
                PartInstance pb = assemblyB.Parts[j];
                Double3 localB = new(pb.OffsetX - comB.X, pb.CenterOffset - comB.Y, pb.OffsetZ - comB.Z);
                Double3 rB = orientationB.Rotate(localB);
                Double3 centerB = posB + rB;
                Double3 delta = centerB - centerA;
                double distance = delta.Length;
                double pairGap = distance - radiusA - PartSphereRadius(pb.Definition);
                if (pairGap < minGap)
                    minGap = pairGap;
                if (pairGap > margin)
                    continue;

                Double3 normal = distance > 1e-9 ? delta * (1.0 / distance) : fallbackNormal;
                Double3 partVelocityA = velocityA + Double3.Cross(omegaAWorld, rA);
                Double3 partVelocityB = velocityB + Double3.Cross(omegaBWorld, rB);
                double approach = -Double3.Dot(partVelocityB - partVelocityA, normal);
                if (approach > maxApproach)
                    maxApproach = approach;
            }
        }

        gap = minGap;
        approachSpeed = maxApproach;
        return minGap <= margin && maxApproach > ApproachSpeedThreshold;
    }

    /// <summary>解析滑行或点火中且可与别的船发生碰撞（非地面/非接触求解器/未在其它碰撞域）。</summary>
    public static bool CanCollide(Vessel vessel) =>
        vessel.Assembly is not null
        && !vessel.IsOnGround
        && vessel.ContactSolver is null
        && !vessel.CollisionPhysicsActive;
}
