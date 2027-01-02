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
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.World;

namespace TSP.Core.Physics;

/// <summary>接触事件里"另一个物体"的类别（用于材质、音效、特效与测试）。</summary>
public enum StaticColliderTag : byte
{
    Unknown = 0,
    Terrain = 1,
    Structure = 2,
    Vessel = 3,
}

/// <summary>体固连系下的刚体运动学快照（世界 ↔ Vessel 每 tick 交换用）。</summary>
public readonly struct BodyFrameKinematics
{
    /// <summary>相对天体中心的位置（体固连系）。</summary>
    public readonly Double3 PositionBody;

    /// <summary>相对旋转系的速度（体固连系轴）。</summary>
    public readonly Double3 VelocityBody;

    /// <summary>姿态（体固连系）。</summary>
    public readonly Quat OrientationBody;

    /// <summary>相对旋转系的角速度（船体系轴）。</summary>
    public readonly Double3 AngularVelocityBodyRel;

    public BodyFrameKinematics(Double3 positionBody, Double3 velocityBody, Quat orientationBody, Double3 angularVelocityBodyRel)
    {
        PositionBody = positionBody;
        VelocityBody = velocityBody;
        OrientationBody = orientationBody;
        AngularVelocityBodyRel = angularVelocityBodyRel;
    }
}

/// <summary>一次接触（窄相流形）的摘要，写进世界里定长的 step 事件缓冲。</summary>
public struct ContactEvent
{
    /// <summary>动态刚体一侧的 body handle 值（0x7FFFFFFF 表示无）。</summary>
    public int DynamicBodyHandle;

    /// <summary>另一侧的类别（地形 / 建筑 / 船）。</summary>
    public StaticColliderTag OtherTag;

    /// <summary>另一侧若也是动态刚体，它的 body handle；否则 -1。</summary>
    public int OtherBodyHandle;

    /// <summary>接触点相对世界局部原点的位置（float32，体固连系）。</summary>
    public Vector3 LocalPosition;

    /// <summary>接触法线（由 B 指向 A；A 为动态体时指向动态体）。</summary>
    public Vector3 Normal;

    /// <summary>接触前相对法向接近速度（m/s，正值表示互相压上去）。</summary>
    public float ApproachSpeed;

    /// <summary>穿透深度（m）。</summary>
    public float Depth;

    /// <summary>该 pair 的首次接触（上一 tick 没有流形）。</summary>
    public bool FirstContact;

    /// <summary>施加了恢复冲量（弹性）。</summary>
    public bool RestitutionApplied;
}

/// <summary>
/// 局部物理世界（docs/physics/0002）：每天体一个 Bepu 多刚体仿真，**物理气泡**内的所有物体
/// （活动船、附近船、残骸、已落地船）与静态碰撞体（地形瓦片、建筑模块）都在这里自由碰撞。
///
/// 世界跑在宿主天体的**体固连旋转系**里（地形/建筑静止不动）；局部原点 <see cref="_origin" />
/// 取世界创建时的主刚体位置（double 减去它再转 float32，3 km 气泡内精度亚毫米）。
///
/// 两种使用方式（同一套内部实现）：
///   · **多船模式**（<see cref="AddVessel" /> / <see cref="AdvanceTo" />）：调度器把气泡内船加进来，
///     每 tick 调 <c>vessel.PrepareWorldStep</c> 拿净力/净力矩（已含逐 body 位置的重力、科里奥利、离心），
///     注入后统一 <c>Simulation.Timestep(FixedDt)</c>，再回写各船状态；睡眠由 Bepu 负责。
///   · **单刚体数值模式**（<see cref="Rebuild(Double3,double,Double3,Quat?,Double3?)" /> / <see cref="StepFixed" />）：
///     旧 BepuContactWorld 的兼容接口（单元测试与纯数值体检用），外部显式 SetGravity/SetThrust/SetControlTorque。
/// </summary>
public class LocalPhysicsWorld : IDisposable
{
    private const float FixedStep = (float)PhysicsConstants.FixedDt;
    private const float RestLockReleaseForceSquared = 100.0f;     // 10 N
    private const float RestLockReleaseTorqueSquared = 400.0f;    // 20 N·m
    private const double StructureIncludeRange = 4800.0;
    /// <summary>接触中刚体的滚动/自旋阻尼（1/s）。理想刚体在平面上纯滚动不耗能，圆柱躺地会永远滚下去。</summary>
    private const float ContactRollingDamping = 1.5f;

    private readonly TerrainSurface? _surface;
    private readonly PhysicsBubbleSettings _settings;
    private readonly BufferPool _pool = new();
    private readonly Simulation _simulation;
    private readonly GravityState _gravityState = new();
    private readonly ContactState _contactState;
    private readonly List<Member> _members = new();
    private readonly Dictionary<Vessel, Member> _memberByVessel = new();
    private readonly List<(Vessel A, Vessel B, double Until, double UntilGap)> _ignoredPairs = new();
    private readonly List<ContactEvent> _impactLog = new(16);
    private static readonly List<Vessel> EmptyVessels = new();

    private TerrainColliderTiles? _tiles;

    // ── 数值模式（单刚体兼容路径）──
    private TypedIndex _bodyShape;
    private readonly double _hullHalfHeight;
    private bool _compoundShape;
    private BodyHandle _body;
    private bool _hasBody;
    private bool _restLocked;
    private bool _spawnLocked;
    private RigidPose _restPose;
    private Double3 _centerDirection = Double3.UnitY;
    private Vector3 _gravity = new(0f, -9.8f, 0f);
    private Vector3 _thrust;
    private Vector3 _controlTorque;
    private double _mass = 1.0;
    private InertiaTensor _lastInertia;
    private InertiaTensor _defaultInertia;

    private Double3 _origin;
    private double _time;

    // ── 建筑静态体（逐模块裁剪 + 近距网格/中距盒代理）──
    private SpaceCenterColliderSet? _spaceCenterColliders;
    private readonly Dictionary<string, TypedIndex> _structureMeshShapes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Mesh> _structureMeshes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypedIndex> _structureProxyShapes = new(StringComparer.Ordinal);
    private readonly Dictionary<int, StaticHandle> _structureActive = new();
    private readonly Dictionary<int, int> _structureActiveLod = new();
    private int _structureTriangleCount;
    private bool _structureGeometryPrepared;

    public LocalPhysicsWorld(
        TerrainSurface surface,
        double hullWidth,
        double hullHalfHeight,
        PhysicsBubbleSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (hullWidth <= 0.0) throw new ArgumentOutOfRangeException(nameof(hullWidth));
        if (hullHalfHeight <= 0.0) throw new ArgumentOutOfRangeException(nameof(hullHalfHeight));

        _surface = surface;
        _settings = settings ?? PhysicsBubbleSettings.Default;
        HullHalfHeight = hullHalfHeight;
        _hullHalfHeight = hullHalfHeight;
        _contactState = new ContactState(this);
        _simulation = CreateSimulation(_contactState);
        _bodyShape = _simulation.Shapes.Add(new Box((float)hullWidth, (float)(hullHalfHeight * 2.0), (float)hullWidth));
    }

    public LocalPhysicsWorld(
        TerrainSurface surface,
        VesselAssembly assembly,
        double propellantMass,
        PhysicsBubbleSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(assembly);

        _surface = surface;
        _settings = settings ?? PhysicsBubbleSettings.Default;
        MassProperties massProperties = MassProperties.FromAssembly(assembly, propellantMass);
        _hullHalfHeight = Math.Max(0.25, massProperties.CenterOfMassHeight);
        HullHalfHeight = _hullHalfHeight;
        _contactState = new ContactState(this);
        _simulation = CreateSimulation(_contactState);
        _defaultInertia = massProperties.Inertia;
        _lastInertia = massProperties.Inertia;
        _bodyShape = PartCompoundShape.Build(_pool, _simulation.Shapes, assembly, propellantMass, massProperties.CenterOfMassLocal);
        _compoundShape = true;
    }

    /// <summary>多船模式：围绕 <paramref name="originBodyFixed" /> 建立一个气泡世界并立刻建好地形瓦片。</summary>
    public LocalPhysicsWorld(
        CelestialBody body,
        TerrainSurface? surface,
        Double3 originBodyFixed,
        double time,
        PhysicsBubbleSettings? settings = null,
        SpaceCenterColliderSet? spaceCenterColliders = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        Body = body;
        _surface = surface;
        _settings = settings ?? PhysicsBubbleSettings.Default;
        _spaceCenterColliders = spaceCenterColliders;
        _hullHalfHeight = 1.0;
        _origin = originBodyFixed;
        _time = time;
        _contactState = new ContactState(this);
        _simulation = CreateSimulation(_contactState);
        _tiles = CreateTiles(surface, body.Radius);
        _tiles.RebuildAround(originBodyFixed, _origin);
        RefreshStructureColliders(forceAll: false, budget: int.MaxValue);
    }

    private TerrainColliderTiles CreateTiles(TerrainSurface? surface, double bodyRadius)
    {
        var tiles = new TerrainColliderTiles(_pool, _simulation, surface, bodyRadius, _settings);
        tiles.OnStaticAdded = handle => _contactState.RegisterStatic(handle, StaticColliderTag.Terrain);
        tiles.OnStaticRemoved = handle => _contactState.UnregisterStatic(handle);
        return tiles;
    }

    private Simulation CreateSimulation(ContactState contactState)
        => Simulation.Create(
            _pool,
            new ContactCallbacks(contactState),
            new GravityIntegrator(_gravityState),
            new SolveDescription(velocityIterationCount: 12, substepCount: 1));

    /// <summary>多船模式下宿主天体；数值模式为 null。</summary>
    public CelestialBody? Body { get; }

    /// <summary>物理时钟（tick 边界）。</summary>
    public double Time => _time;

    public PhysicsBubbleSettings Settings => _settings;

    /// <summary>网格覆盖半径（数值模式兼容字段）。</summary>
    public double Extent { get; init; } = 3000.0;

    /// <summary>网格每边格子数（数值模式兼容字段）。</summary>
    public int Cells { get; init; } = 96;

    public double HullHalfHeight { get; }

    public bool IsReady => _members.Count > 0 || (_hasBody && _tiles is not null && _tiles.ActiveTileCount > 0);

    public bool UsesCompoundShape => _compoundShape;

    public long StepCalls { get; private set; }
    public long BounceCalls { get; private set; }
    public long TickCount => StepCalls;
    public long ContactFrames { get; private set; }

    /// <summary>最近一个 tick 的接触流形数。</summary>
    public int LastContactCount => _contactState.LastStep;

    /// <summary>最近一个 tick 施加的恢复冲量次数。</summary>
    public int LastImpactCount => _contactState.LastImpacts;

    /// <summary>最近一个 tick 采集的接触事件（只读，下一 tick 前有效）。</summary>
    public IReadOnlyList<ContactEvent> LastStepContactEvents => _contactState.Events;

    /// <summary>多船模式下当前世界里的船数。</summary>
    public int VesselCount => _members.Count;

    /// <summary>多船模式下仍清醒（未睡）的动态刚体数（RequiresRealtime 判据）。</summary>
    public int AwakeVesselCount { get; private set; }

    /// <summary>当前活跃地形瓦片数（诊断）。</summary>
    public int ActiveTileCount => _tiles?.ActiveTileCount ?? 0;

    /// <summary>当前活跃地形瓦片三角形数（诊断）。</summary>
    public int ActiveTileTriangleCount => _tiles?.ActiveTriangleCount ?? 0;

    /// <summary>当前活跃建筑静态体数（诊断）。</summary>
    public int ActiveStructureCount => _structureActive.Count;

    public IReadOnlyList<Vessel> Vessels
    {
        get
        {
            if (_members.Count == 0) return EmptyVessels;
            var list = new List<Vessel>(_members.Count);
            foreach (Member member in _members) list.Add(member.Vessel);
            return list;
        }
    }

    /// <summary>世界原点（体固连系绝对坐标）。</summary>
    public Double3 Origin => _origin;

    /// <summary>
    /// 航天中心建筑网格碰撞体（可为 null：文件缺失或非 Tulth 场景 → 只有地形碰撞）。
    /// 数值模式必须在调用 <see cref="Rebuild(Double3,double,Double3,Quat?,Double3?)" /> 之前设置。
    /// </summary>
    public SpaceCenterColliderSet? SpaceCenterColliders
    {
        get => _spaceCenterColliders;
        set => _spaceCenterColliders = value;
    }

    public bool HasStructureColliders => _structureActive.Count > 0;
    public int StructureTriangleCount => _structureTriangleCount;

    // ─────────────────────────────────────────────────────────
    // 多船模式
    // ─────────────────────────────────────────────────────────

    public bool Contains(Vessel vessel) => _memberByVessel.ContainsKey(vessel);

    /// <summary>
    /// 把一艘船加入世界：按当前状态（<see cref="Vessel.StateAt" /> / 姿态）建刚体与 LOD0 逐零件复合体。
    /// 返回 false 表示不能加入（天体不同 / 已有成员 / 质量非法 / 超过动态体上限）。
    /// </summary>
    public bool AddVessel(Vessel vessel, double time)
    {
        ArgumentNullException.ThrowIfNull(vessel);
        if (Contains(vessel)) return false;
        if (Body is not null && !ReferenceEquals(vessel.Body, Body)) return false;
        if (vessel.Assembly is null) return false;
        if (_members.Count >= _settings.MaxDynamicBodies) return false;

        MassProperties massProperties = vessel.MassProperties;
        if (massProperties.Mass <= 0.0 || !massProperties.Inertia.IsPositive) return false;

        TypedIndex shape = PartCompoundShape.Build(
            _pool, _simulation.Shapes, vessel.Assembly, vessel.PropellantMass, massProperties.CenterOfMassLocal);

        OrbitState state = vessel.StateAt(time);
        Double3 bodyFixed = vessel.Body.WorldToBody(state.Position, time);
        Double3 localPosition = bodyFixed - _origin;
        Quat orientation = vessel.Attitude.Orientation.Normalized;
        Quat bodyOrientation = vessel.Body.WorldOrientationToBody(orientation, time);
        Double3 velocityBody = vessel.Body.WorldToBody(state.Velocity - vessel.Body.SurfaceVelocityAt(state.Position), time);
        Double3 angularWorldInertial = orientation.Rotate(vessel.Attitude.AngularVelocity);
        Double3 angularBodyRel = vessel.Body.WorldToBody(angularWorldInertial, time) - (vessel.Body.AngularVelocity);

        var pose = new RigidPose(
            new Vector3((float)localPosition.X, (float)localPosition.Y, (float)localPosition.Z),
            ToQuaternion(bodyOrientation));
        var collidable = new CollidableDescription(
            shape,
            0.02f,
            0.5f,
            ContinuousDetection.Continuous(1e-3f, 0.0f));
        BodyHandle handle = _simulation.Bodies.Add(BodyDescription.CreateDynamic(
            pose,
            ToBodyInertia((float)massProperties.Mass, massProperties.Inertia),
            collidable,
            new BodyActivityDescription(_settings.SleepThreshold, _settings.MinSleepTicks)));

        BodyReference body = _simulation.Bodies[handle];
        body.Velocity = new BodyVelocity
        {
            Linear = new Vector3((float)velocityBody.X, (float)velocityBody.Y, (float)velocityBody.Z),
            Angular = new Vector3((float)angularBodyRel.X, (float)angularBodyRel.Y, (float)angularBodyRel.Z),
        };

        var member = new Member
        {
            Vessel = vessel,
            Body = handle,
            Mass = (float)massProperties.Mass,
            LastMass = massProperties.Mass,
            LastPropellant = vessel.PropellantMass,
            Lod = 0,
            Shape = shape,
        };
        _members.Add(member);
        _memberByVessel[vessel] = member;
        vessel.ContactSolver = this;
        _contactState.RegisterBody(handle.Value, vessel);
        return true;
    }

    /// <summary>把一艘船移出世界（不负责 RefitOrbit；调度器在之后调用 vessel 的域切换）。</summary>
    public bool RemoveVessel(Vessel vessel, double time)
    {
        if (!_memberByVessel.TryGetValue(vessel, out Member? member))
            return false;

        _memberByVessel.Remove(vessel);
        _members.Remove(member);
        _simulation.Bodies.Remove(member.Body);
        _simulation.Shapes.Remove(member.Shape);
        _contactState.UnregisterBody(member.Body.Value);
        if (ReferenceEquals(vessel.ContactSolver, this))
            vessel.ContactSolver = null;
        return true;
    }

    /// <summary>
    /// 分离环刚拆开的两半：在一段时间/间隙内忽略这两艘船之间的接触（条件解除后自动清理）。
    /// </summary>
    public void IgnorePair(Vessel a, Vessel b, double time, double seconds = 15.0, double untilGap = 4.0)
    {
        _ignoredPairs.Add((a, b, time + seconds, untilGap));
    }

    /// <summary>
    /// 把世界推进到 <paramref name="targetTime" />：固定 1/120 s tick，整世界一次 Timestep。
    /// </summary>
    public void AdvanceTo(double targetTime)
    {
        if (_members.Count == 0)
        {
            if (targetTime > _time) _time = targetTime;
            return;
        }

        if (targetTime < _time)
        {
            _time = targetTime;
            return;
        }

        int ticks = 0;
        while (_time + PhysicsConstants.FixedDt <= targetTime + 1e-9)
        {
            if (++ticks > _settings.MaxTicksPerAdvance)
                break;
            StepWorldTick();
        }
    }

    private void StepWorldTick()
    {
        double clockAtStart = _time;
        double newClock = clockAtStart + PhysicsConstants.FixedDt;
        float stepF = FixedStep;

        // 清理过期的分离免疫
        if (_ignoredPairs.Count > 0)
        {
            for (int i = _ignoredPairs.Count - 1; i >= 0; i--)
            {
                (Vessel a, Vessel b, double until, double untilGap) = _ignoredPairs[i];
                bool expired = clockAtStart >= until;
                if (!expired && untilGap > 0.0 && Contains(a) && Contains(b))
                    expired = VesselCollisionProximity.PartGap(a, b, clockAtStart) > untilGap;
                if (expired)
                    _ignoredPairs.RemoveAt(i);
            }
        }

        // 1) 每个成员：姿态同步 + 计算本 tick 的净力/净力矩（体固连系）
        for (int i = 0; i < _members.Count; i++)
        {
            Member member = _members[i];
            Vessel vessel = member.Vessel;
            BodyReference body = _simulation.Bodies[member.Body];

            if (vessel.TryConsumeAttitudeSync(out Quat alignOrientation, out Double3 alignAngularVelocity))
            {
                RigidPose pose = body.Pose;
                pose.Orientation = ToQuaternion(alignOrientation);
                body.Pose = pose;
                Double3 angularWorld = alignOrientation.Rotate(alignAngularVelocity);
                body.Velocity = new BodyVelocity
                {
                    Linear = body.Velocity.Linear,
                    Angular = new Vector3((float)angularWorld.X, (float)angularWorld.Y, (float)angularWorld.Z),
                };
                body.Awake = true;
            }

            // 接触中的滚动阻尼：理想刚体在平面上纯滚动没有能量损耗（躺倒的圆柱/箭体会以淡定的角速度
            // 一直滚、永远低于不了睡眠阈值，看起来像一直抖/停不下来）。贴地时给角速度加一个小阻尼，
            // 让它停下来并由 Bepu 睡眠接管。
            if (body.Awake && member.LastContactTick > 0 && StepCalls - member.LastContactTick <= 1)
            {
                Vector3 angular = body.Velocity.Angular;
                body.Velocity = new BodyVelocity
                {
                    Linear = body.Velocity.Linear,
                    Angular = angular * MathF.Max(0f, 1f - (ContactRollingDamping * FixedStep)),
                };
            }

            BodyFrameKinematics kin = ReadKinematics(body);
            vessel.PrepareWorldStep(PhysicsConstants.FixedDt, kin, out Double3 forceBody, out Double3 torqueBody);

            // 睡眠刚体不吃冲量：Bepu 的 ApplyImpulse 只会改 Velocity、不唤醒也不积分，每 tick 的重力
            // 会在睡眠体上悄悄累积成几十 m/s 的假速度（静止时看不出来，一旦被唤醒就弹飞/猛砸）。
            // 静止时跳过注入；只有推油门/姿控/气动/浮力等外部作用出现时才唤醒并恢复受力。
            if (!body.Awake && vessel.WorldStepNeedsWake)
                body.Awake = true;

            if (body.Awake)
            {
                if (forceBody.LengthSquared > 0.0)
                    body.ApplyImpulse(new Vector3((float)(forceBody.X * PhysicsConstants.FixedDt),
                        (float)(forceBody.Y * PhysicsConstants.FixedDt), (float)(forceBody.Z * PhysicsConstants.FixedDt)), default);
                if (torqueBody.LengthSquared > 0.0)
                    body.ApplyAngularImpulse(new Vector3((float)(torqueBody.X * PhysicsConstants.FixedDt),
                        (float)(torqueBody.Y * PhysicsConstants.FixedDt), (float)(torqueBody.Z * PhysicsConstants.FixedDt)));
            }

            // 质量 / 惯量热更新（推进剂消耗后）
            float massNow = (float)vessel.TotalMass;
            if (MathF.Abs(massNow - member.Mass) > 1e-4f && vessel.Inertia.IsPositive)
            {
                member.Mass = massNow;
                body.SetLocalInertia(ToBodyInertia(massNow, vessel.Inertia));
            }
        }

        // 2) 全世界一次固定步
        _gravityState.Value = Vector3.Zero;
        StepCalls++;
        _contactState.BeginStep();
        _simulation.Timestep(stepF);
        _contactState.EndStep();
        if (_contactState.LastStep > 0)
            ContactFrames++;

        _time = newClock;

        // 3) 回写每个成员状态
        int awake = 0;
        for (int i = 0; i < _members.Count; i++)
        {
            Member member = _members[i];
            BodyReference body = _simulation.Bodies[member.Body];
            if (body.Awake) awake++;
            BodyFrameKinematics kin = ReadKinematics(body);
            // 世界读到的是体固连系下的 tick 结束状态；先取出来再回写（回写可能覆盖 _clock）。
            Double3 positionBody = kin.PositionBody;
            Double3 velocityBody = kin.VelocityBody;
            Quat orientationBody = kin.OrientationBody;
            Double3 angularRel = kin.AngularVelocityBodyRel;
            member.Vessel.ApplyWorldStepResult(newClock,
                new BodyFrameKinematics(positionBody, velocityBody, orientationBody, angularRel));
            member.LastMass = member.Vessel.TotalMass;
            member.LastPropellant = member.Vessel.PropellantMass;
        }
        AwakeVesselCount = awake;

        // 4) 距离裁剪：地形瓦片流式化 / 建筑静态体逐模块裁剪 / 动态体形状 LOD
        if (_tiles is not null)
        {
            (Double3 center, _) = ComputeBubbleCenter();
            _tiles.Stream(center, _origin);
            RefreshStructureColliders(forceAll: false, budget: _settings.MaxStaticChangesPerTick);
            RefreshMemberLods();
        }
    }

    private BodyFrameKinematics ReadKinematics(in BodyReference body)
    {
        Vector3 p = body.Pose.Position;
        Vector3 v = body.Velocity.Linear;
        Quaternion q = body.Pose.Orientation;
        var orientation = new Quat(q.X, q.Y, q.Z, q.W);
        if (orientation.LengthSquared < 1e-12) orientation = Quat.Identity; else orientation = orientation.Normalized;
        Vector3 w = body.Velocity.Angular;
        Double3 angularRel = orientation.Conjugate.Rotate(new Double3(w.X, w.Y, w.Z));

        return new BodyFrameKinematics(
            _origin + new Double3(p.X, p.Y, p.Z),
            new Double3(v.X, v.Y, v.Z),
            orientation,
            angularRel);
    }

    /// <summary>气泡中心（体固连系）：所有清醒动态体的平均位置；没有清醒的取原点。</summary>
    private (Double3 CenterBody, double Spread) ComputeBubbleCenter()
    {
        Double3 sum = Double3.Zero;
        int count = 0;
        double maxDist = 0.0;
        Double3 first = default;
        foreach (Member member in _members)
        {
            BodyReference body = _simulation.Bodies[member.Body];
            if (!body.Awake) continue;
            Vector3 p = body.Pose.Position;
            Double3 abs = _origin + new Double3(p.X, p.Y, p.Z);
            if (count == 0) first = abs;
            sum += abs;
            count++;
            double d = (abs - first).Length;
            if (d > maxDist) maxDist = d;
        }

        if (count == 0)
            return (_origin, 0.0);
        return (sum * (1.0 / count), maxDist);
    }

    private void RefreshMemberLods()
    {
        if (_members.Count == 0) return;
        for (int i = 0; i < _members.Count; i++)
        {
            Member member = _members[i];
            if (member.Vessel.Assembly is not { } assembly) continue;

            double nearest = double.PositiveInfinity;
            Vector3 pi = _simulation.Bodies[member.Body].Pose.Position;
            for (int j = 0; j < _members.Count; j++)
            {
                if (i == j) continue;
                Vector3 pj = _simulation.Bodies[_members[j].Body].Pose.Position;
                double d = (new Double3(pi.X - pj.X, pi.Y - pj.Y, pi.Z - pj.Z)).Length;
                if (d < nearest) nearest = d;
            }

            // 没有其它动态体时不做 LOD 降级（只有地形的话保持 LOD0 精确形状）
            int targetLod = member.Lod;
            if (nearest < double.PositiveInfinity)
            {
                double hysteresis = _settings.LodHysteresis;
                if (member.Lod == 0)
                {
                    if (nearest > _settings.MidRadius * (1.0 + hysteresis)) targetLod = 2;
                    else if (nearest > _settings.DetailRadius * (1.0 + hysteresis)) targetLod = 1;
                }
                else if (member.Lod == 1)
                {
                    if (nearest > _settings.MidRadius * (1.0 + hysteresis)) targetLod = 2;
                    else if (nearest < _settings.DetailRadius * (1.0 - hysteresis)) targetLod = 0;
                }
                else
                {
                    if (nearest < _settings.DetailRadius * (1.0 - hysteresis)) targetLod = 0;
                    else if (nearest < _settings.MidRadius * (1.0 - hysteresis)) targetLod = 1;
                }
            }

            if (targetLod == member.Lod) continue;

            TypedIndex newShape = PartCompoundShape.BuildLod(
                _pool, _simulation.Shapes, assembly, member.Vessel.PropellantMass,
                member.Vessel.MassProperties.CenterOfMassLocal, targetLod);
            _simulation.Bodies[member.Body].SetShape(newShape);
            _simulation.Shapes.Remove(member.Shape);
            member.Shape = newShape;
            member.Lod = targetLod;
        }
    }

    // ─────────────────────────────────────────────────────────
    // 建筑静态体（逐模块裁剪）
    // ─────────────────────────────────────────────────────────

    private void PrepareStructureGeometry()
    {
        if (_structureGeometryPrepared) return;
        _structureGeometryPrepared = true;
        SpaceCenterColliderSet? set = _spaceCenterColliders;
        if (set is null || set.PlacedTriangleCount == 0) return;

        foreach (SpaceCenterSite.SiteModule placement in SpaceCenterSite.Modules)
        {
            if (!set.TryGetModuleBounds(placement.Module, out Vector3 min, out Vector3 max))
                continue;
            var box = new Box(MathF.Max(max.X - min.X, 0.1f), MathF.Max(max.Y - min.Y, 0.1f), MathF.Max(max.Z - min.Z, 0.1f));
            _structureProxyShapes[placement.Module] = _simulation.Shapes.Add(box);
        }
    }

    private TypedIndex EnsureStructureMeshShape(string module, SpaceCenterColliderSet set)
    {
        if (_structureMeshShapes.TryGetValue(module, out TypedIndex shape))
            return shape;

        int triCount = set.GetModuleTriangleCount(module);
        if (triCount == 0)
            return default;

        _pool.Take<Triangle>(triCount, out Buffer<Triangle> triangles);
        int written = set.FillModuleTriangles(module, triangles);
        if (written <= 0)
        {
            _pool.Return(ref triangles);
            return default;
        }

        Buffer<Triangle> used = written == triCount ? triangles : triangles.Slice(0, written);
        var mesh = new Mesh(used, Vector3.One, _pool);
        shape = _simulation.Shapes.Add(mesh);
        _structureMeshShapes[module] = shape;
        _structureMeshes[module] = mesh;
        return shape;
    }

    private void RefreshStructureColliders(bool forceAll, int budget)
    {
        SpaceCenterColliderSet? set = _spaceCenterColliders;
        if (set is null || set.PlacedTriangleCount == 0)
            return;

        PrepareStructureGeometry();

        Double3 siteOrigin = SpaceCenterSite.AnchorDirection * (_surface?.RadiusAt(SpaceCenterSite.AnchorDirection) ?? 0.0);
        Double3 shift = siteOrigin - _origin;
        (Double3 rawEast, Double3 rawNorth) = TerrainSurface.TangentBasis(SpaceCenterSite.AnchorDirection);
        double frameYaw = SpaceCenterSite.SiteFrameYawRadians;
        double cf = Math.Cos(frameYaw);
        double sf = Math.Sin(frameYaw);
        Double3 eastAxis = (rawEast * cf) - (rawNorth * sf);
        Double3 northAxis = (rawEast * sf) + (rawNorth * cf);
        Quat siteRotation = Quat.FromAxisAngle(SpaceCenterSite.AnchorDirection, -frameYaw)
                            * Quat.FromToRotation(Double3.UnitZ, SpaceCenterSite.AnchorDirection);

        IReadOnlyList<SpaceCenterSite.SiteModule> placements = SpaceCenterSite.Modules;

        // 动态体位置（体固连系）用于裁剪
        Double3 dynCenter = default;
        double dynRadius = 0.0;
        bool hasDynamic = false;
        if (!forceAll)
        {
            (dynCenter, dynRadius) = ComputeBubbleCenter();
            hasDynamic = _members.Count > 0;
            if (_members.Count > 0)
            {
                // 用气泡散布给中心一个保守半径
                dynRadius = Math.Max(dynRadius, 1.0);
            }
        }

        int changes = 0;
        for (int index = 0; index < placements.Count; index++)
        {
            SpaceCenterSite.SiteModule placement = placements[index];
            double yaw = placement.YawDegrees * Math.PI / 180.0;
            Double3 offset = (eastAxis * placement.X) + (northAxis * placement.Y);
            Double3 centerBody = siteOrigin + offset;

            int wantLod = 0;
            if (forceAll)
            {
                Double3 rel = _origin - siteOrigin;
                double vertical = Double3.Dot(rel, SpaceCenterSite.AnchorDirection);
                double horizontalSq = rel.LengthSquared - vertical * vertical;
                if (horizontalSq <= StructureIncludeRange * StructureIncludeRange && Math.Abs(vertical) <= 4000.0)
                    wantLod = 2;
            }
            else if (hasDynamic)
            {
                set.TryGetModuleBounds(placement.Module, out Vector3 min, out Vector3 max);
                float half = 0.5f * MathF.Max(
                    MathF.Max(MathF.Abs(max.X - min.X), MathF.Abs(max.Y - min.Y)), MathF.Abs(max.Z - min.Z));
                double gap = (centerBody - dynCenter).Length - dynRadius - half;
                if (gap <= _settings.StructureDetailRadius) wantLod = 2;
                else if (gap <= _settings.SimulationRadius) wantLod = 1;
            }

            bool active = _structureActiveLod.TryGetValue(index, out int currentLod);
            if (active && currentLod == wantLod) continue;
            if (changes >= budget) continue;

            if (active)
            {
                _simulation.Statics.Remove(_structureActive[index]);
                _contactState.UnregisterStatic(_structureActive[index]);
                _structureActive.Remove(index);
                _structureActiveLod.Remove(index);
                _structureTriangleCount -= set.GetModuleTriangleCount(placement.Module);
                changes++;
                if (wantLod == 0) continue;
                if (changes >= budget) continue;
            }

            if (wantLod == 0)
                continue;

            Quat rotation = (siteRotation * Quat.FromAxisAngle(Double3.UnitZ, yaw)).Normalized;
            TypedIndex shape;
            Double3 staticPos = shift + offset;
            if (wantLod == 1 && _structureProxyShapes.TryGetValue(placement.Module, out TypedIndex proxyShape))
            {
                shape = proxyShape;
                set.TryGetModuleBounds(placement.Module, out Vector3 min, out Vector3 max);
                var localCenter = new Double3((min.X + max.X) * 0.5, (min.Y + max.Y) * 0.5, (min.Z + max.Z) * 0.5);
                staticPos += rotation.Rotate(localCenter);
            }
            else
            {
                shape = EnsureStructureMeshShape(placement.Module, set);
                // 没有该模块的网格（或读取失败）：Ensure 返回 default；用字典里是否登记来判断有效性，
                // 不能只看 shape.Index（default(TypedIndex).Index 是 0，会被当成合法的第 0 个形状）。
                if (!_structureMeshShapes.ContainsKey(placement.Module)) continue;
                shape = _structureMeshShapes[placement.Module];
            }

            StaticHandle handle = _simulation.Statics.Add(new StaticDescription(
                new RigidPose(new Vector3((float)staticPos.X, (float)staticPos.Y, (float)staticPos.Z), ToQuaternion(rotation)),
                shape));
            _contactState.RegisterStatic(handle, StaticColliderTag.Structure);
            _structureActive[index] = handle;
            _structureActiveLod[index] = wantLod;
            _structureTriangleCount += set.GetModuleTriangleCount(placement.Module);
            changes++;
        }
    }

    /// <summary>诊断/测试用：以给定体固连系中心做一次地形瓦片流式化（受每 tick 预算限制）。</summary>
    public bool StreamTerrainStep(Double3 centerBodyFixed) => _tiles is not null && _tiles.Stream(centerBodyFixed, _origin);

    /// <summary>该成员当前到世界原点的体固连系距离（诊断/气泡判据用）。</summary>
    public double MemberDistanceToOrigin(Vessel vessel)
    {
        if (!_memberByVessel.TryGetValue(vessel, out Member? member)) return double.PositiveInfinity;
        Vector3 p = _simulation.Bodies[member.Body].Pose.Position;
        return new Double3(_origin.X + p.X, _origin.Y + p.Y, _origin.Z + p.Z).Length;
    }

    /// <summary>该成员当前碰撞形状 LOD 级别（0=逐零件，1=简化复合，2=柱体近似）；不在世界里返回 -1。</summary>
    public int MemberShapeLod(Vessel vessel)
        => _memberByVessel.TryGetValue(vessel, out Member? member) ? member.Lod : -1;

    /// <summary>该成员刚体当前是否清醒（未睡）。</summary>
    public bool IsMemberAwake(Vessel vessel)
        => _memberByVessel.TryGetValue(vessel, out Member? member) && _simulation.Bodies[member.Body].Awake;

    /// <summary>该成员最近 <paramref name="ticks" /> 个 tick 内是否发生过接触。</summary>
    public bool MemberInContactWithin(Vessel vessel, long ticks)
        => _memberByVessel.TryGetValue(vessel, out Member? member)
           && member.LastContactTick >= 0
           && StepCalls - member.LastContactTick <= ticks;

    /// <summary>该成员到世界里其它动态刚体的最近距离（m）；没有其它成员时返回 +∞。</summary>
    public double NearestOtherMemberDistance(Vessel vessel)
    {
        if (!_memberByVessel.TryGetValue(vessel, out Member? member)) return double.PositiveInfinity;
        Vector3 p = _simulation.Bodies[member.Body].Pose.Position;
        double nearest = double.PositiveInfinity;
        for (int i = 0; i < _members.Count; i++)
        {
            if (ReferenceEquals(_members[i], member)) continue;
            Vector3 q = _simulation.Bodies[_members[i].Body].Pose.Position;
            double d = new Double3(p.X - q.X, p.Y - q.Y, p.Z - q.Z).Length;
            if (d < nearest) nearest = d;
        }
        return nearest;
    }

    /// <summary>把接触事件里的 body handle 解析回船（事件消费者用）。</summary>
    public bool TryResolveContact(in ContactEvent evt, out Vessel? self, out Vessel? other)
    {
        self = null;
        other = null;
        for (int i = 0; i < _members.Count; i++)
        {
            int handle = _members[i].Body.Value;
            if (handle == evt.DynamicBodyHandle) self = _members[i].Vessel;
            if (evt.OtherBodyHandle >= 0 && handle == evt.OtherBodyHandle) other = _members[i].Vessel;
        }
        return self is not null;
    }

    private bool IsPairIgnored(int bodyHandleA, int bodyHandleB)
    {
        if (_ignoredPairs.Count == 0) return false;
        if (!_contactState.TryGetVessel(bodyHandleA, out Vessel? va) || !_contactState.TryGetVessel(bodyHandleB, out Vessel? vb))
            return false;
        for (int i = 0; i < _ignoredPairs.Count; i++)
        {
            (Vessel a, Vessel b, _, _) = _ignoredPairs[i];
            if ((ReferenceEquals(a, va) && ReferenceEquals(b, vb)) || (ReferenceEquals(a, vb) && ReferenceEquals(b, va)))
                return true;
        }
        return false;
    }

    // ─────────────────────────────────────────────────────────
    // 数值模式（旧 BepuContactWorld 接口）
    // ─────────────────────────────────────────────────────────

    public void Rebuild(Double3 centerDirection, double mass, Double3 worldPosition, Quat? orientation = null, Double3? velocity = null)
        => RebuildCore(centerDirection, mass, inertia: null, worldPosition, orientation, velocity);

    public void Rebuild(Double3 centerDirection, MassProperties massProperties, Double3 worldPosition, Quat? orientation = null, Double3? velocity = null)
    {
        if (massProperties.Mass <= 0.0 || !double.IsFinite(massProperties.Mass))
            throw new ArgumentOutOfRangeException(nameof(massProperties));
        RebuildCore(centerDirection, massProperties.Mass, massProperties.Inertia, worldPosition, orientation, velocity);
    }

    private void RebuildCore(Double3 centerDirection, double mass, InertiaTensor? inertia, Double3 worldPosition, Quat? orientation, Double3? velocity)
    {
        if (mass <= 0.0 || !double.IsFinite(mass))
            throw new ArgumentOutOfRangeException(nameof(mass));

        _mass = mass;
        _centerDirection = centerDirection.Normalized;

        if (_surface is null)
            throw new InvalidOperationException("数值模式世界没有地形（TerrainSurface）。");

        Double3 up = _centerDirection;
        _origin = up * _surface.RadiusAt(up);

        // 地形碰撞瓦片：整表重建（围绕落脚点）
        _tiles ??= CreateTiles(_surface, _surface.MeanRadius);
        _tiles.RebuildAround(_origin, _origin);

        // 建筑静态体（旧行为：范围内全挂网格）
        RefreshStructureColliders(forceAll: true, budget: int.MaxValue);

        Vector3 local = ToLocal(worldPosition);

        BodyInertia bodyInertia;
        InertiaTensor effectiveInertia = inertia ?? (_compoundShape ? _defaultInertia : default);
        if (effectiveInertia.IsPositive)
        {
            _lastInertia = effectiveInertia;
            bodyInertia = ToBodyInertia((float)mass, effectiveInertia);
        }
        else
        {
            Box hullBox = _simulation.Shapes.GetShape<Box>(_bodyShape.Index);
            bodyInertia = hullBox.ComputeInertia((float)mass);
        }

        if (_hasBody)
        {
            _simulation.Bodies.Remove(_body);
            _hasBody = false;
        }

        var pose = new RigidPose(local, orientation is { } q ? ToQuaternion(q) : Quaternion.Identity);
        var collidable = new CollidableDescription(_bodyShape, 0.02f, 0.5f, ContinuousDetection.Continuous(1e-3f, 0.0f));
        // 数值兼容模式：睡眠禁用（与旧 BepuContactWorld 相同，静置由外部锁存位姿）。
        _body = _simulation.Bodies.Add(BodyDescription.CreateDynamic(pose, bodyInertia, collidable, new BodyActivityDescription(-1f, 0)));
        _hasBody = true;
        _restLocked = false;
        _spawnLocked = false;

        if (velocity is { } v)
        {
            BodyReference created = _simulation.Bodies[_body];
            created.Velocity = new BodyVelocity
            {
                Linear = new Vector3((float)v.X, (float)v.Y, (float)v.Z),
                Angular = created.Velocity.Angular,
            };
        }
    }

    internal static BodyInertia ToBodyInertia(float mass, InertiaTensor inertia)
    {
        if (!inertia.InverseMatrix(out double xx, out double xy, out double xz,
                out double yy, out double yz, out double zz))
        {
            return new BodyInertia
            {
                InverseMass = 1f / mass,
                InverseInertiaTensor = new Symmetric3x3
                {
                    XX = 1f / (float)Math.Max(inertia.Transverse, 1e-6),
                    YY = 1f / (float)Math.Max(inertia.Axial, 1e-6),
                    ZZ = 1f / (float)Math.Max(inertia.Transverse, 1e-6),
                },
            };
        }

        return new BodyInertia
        {
            InverseMass = 1f / mass,
            InverseInertiaTensor = new Symmetric3x3
            {
                XX = (float)xx,
                YY = (float)yy,
                ZZ = (float)zz,
                YX = (float)xy,
                ZX = (float)xz,
                ZY = (float)yz,
            },
        };
    }

    public void UpdateMassProperties(double mass, InertiaTensor inertia)
    {
        if (mass <= 0.0 || !inertia.IsPositive) return;
        _mass = mass;
        _lastInertia = inertia;
        if (_hasBody && _members.Count == 0)
            _simulation.Bodies[_body].SetLocalInertia(ToBodyInertia((float)mass, inertia));
    }

    public void SetGravity(Double3 gravity) => _gravity = new Vector3((float)gravity.X, (float)gravity.Y, (float)gravity.Z);

    public void SetThrust(Double3 thrust)
    {
        _thrust = new Vector3((float)thrust.X, (float)thrust.Y, (float)thrust.Z);
        if (_thrust.LengthSquared() > RestLockReleaseForceSquared)
        {
            _restLocked = false;
            _spawnLocked = false;
        }
    }

    public void SetControlTorque(Double3 torque)
    {
        _controlTorque = new Vector3((float)torque.X, (float)torque.Y, (float)torque.Z);
        if (_controlTorque.LengthSquared() > RestLockReleaseTorqueSquared)
        {
            _restLocked = false;
            _spawnLocked = false;
        }
    }

    public void AlignOrientation(Quat orientation)
    {
        if (!_hasBody) return;
        _restLocked = false;
        BodyReference body = _simulation.Bodies[_body];
        RigidPose pose = body.Pose;
        pose.Orientation = ToQuaternion(orientation.Normalized);
        body.Pose = pose;
        body.Awake = true;
    }

    public void AlignAngularVelocity(Double3 bodyAngularVelocity)
    {
        if (!_hasBody) return;
        _restLocked = false;
        BodyReference body = _simulation.Bodies[_body];
        Double3 world = Orientation.Rotate(bodyAngularVelocity);
        body.Velocity = new BodyVelocity
        {
            Linear = body.Velocity.Linear,
            Angular = new Vector3((float)world.X, (float)world.Y, (float)world.Z),
        };
        body.Awake = true;
    }

    /// <summary>
    /// 数值兼容路径的撞地反弹（旧 BepuContactWorld.ApplyBounce）：多船模式下弹性由窄相回调里的
    /// 接触点恢复冲量负责，不再调用这个函数。
    /// </summary>
    public void ApplyBounce(double restitution)
    {
        if (!_hasBody || restitution <= 0.0) return;

        _restLocked = false;
        _spawnLocked = false;
        BodyReference body = _simulation.Bodies[_body];
        Double3 velocity = new(body.Velocity.Linear.X, body.Velocity.Linear.Y, body.Velocity.Linear.Z);
        Double3 angularWorld = new(body.Velocity.Angular.X, body.Velocity.Angular.Y, body.Velocity.Angular.Z);

        Double3 up = _centerDirection;
        Double3 r = -up * _hullHalfHeight;
        Double3 pointVelocity = velocity + Double3.Cross(angularWorld, r);
        double normalSpeed = Double3.Dot(pointVelocity, up);
        if (normalSpeed >= -0.5) return;

        InertiaTensor inertia = _lastInertia;
        double effectiveInvMass;
        if (inertia.IsPositive)
        {
            Double3 rn = Double3.Cross(r, up);
            Double3 localRn = Orientation.Conjugate.Rotate(rn);
            Double3 invLocal = inertia.InverseApply(localRn);
            Double3 invWorld = Orientation.Rotate(invLocal);
            Double3 angularTerm = Double3.Cross(invWorld, r);
            effectiveInvMass = (1.0 / _mass) + Double3.Dot(up, angularTerm);
        }
        else
        {
            effectiveInvMass = 1.0 / _mass;
        }

        if (effectiveInvMass <= 1e-12) return;
        double impulseMagnitude = -(1.0 + restitution) * normalSpeed / effectiveInvMass;
        if (impulseMagnitude <= 0.0) return;

        body.Awake = true;
        body.ApplyImpulse(new Vector3((float)(up.X * impulseMagnitude), (float)(up.Y * impulseMagnitude), (float)(up.Z * impulseMagnitude)),
            new Vector3((float)r.X, (float)r.Y, (float)r.Z));
        BounceCalls++;
    }

    /// <summary>数值兼容模式：推进精确一个固定 tick。</summary>
    public void StepFixed()
    {
        if (_members.Count > 0)
        {
            StepWorldTick();
            return;
        }

        if (!_hasBody) return;
        StepCalls++;
        _gravityState.Value = _gravity;

        const float step = FixedStep;

        if (_controlTorque.LengthSquared() > 0f)
        {
            BodyReference torqueBody = _simulation.Bodies[_body];
            torqueBody.Awake = true;
            torqueBody.ApplyAngularImpulse(_controlTorque * step);
        }

        if (_thrust.LengthSquared() > 0f)
        {
            BodyReference body = _simulation.Bodies[_body];
            body.Awake = true;
            Vector3 linear = body.Velocity.Linear;
            body.Velocity = new BodyVelocity
            {
                Linear = linear + _thrust * (step / (float)_mass),
                Angular = body.Velocity.Angular,
            };
        }

        _contactState.BeginStep();
        _simulation.Timestep(step);
        _contactState.EndStep();

        if (_restLocked || _spawnLocked)
        {
            BodyReference lockedBody = _simulation.Bodies[_body];
            lockedBody.Pose = _restPose;
            lockedBody.Velocity = default;
            lockedBody.Awake = true;
        }
    }

    public void SettleResidualMotion()
    {
        if (!_hasBody || _members.Count > 0) return;
        BodyReference body = _simulation.Bodies[_body];
        _restPose = body.Pose;
        body.Velocity = default;
        body.Awake = true;
        _restLocked = true;
    }

    public void LockRestPose()
    {
        if (!_hasBody || _members.Count > 0) return;
        BodyReference body = _simulation.Bodies[_body];
        _restPose = body.Pose;
        body.Velocity = default;
        body.Awake = true;
        _restLocked = true;
        _spawnLocked = true;
    }

    public bool RestLocked => _restLocked;
    public bool BodySleeping => false;

    public void Step(double dt)
    {
        if (dt <= 0.0) return;
        int ticks = Math.Max(1, (int)Math.Round(dt / PhysicsConstants.FixedDt));
        for (int i = 0; i < ticks; i++)
            StepFixed();
    }

    public Double3 Position
    {
        get
        {
            BodyReference body = _simulation.Bodies[_body];
            return _origin + new Double3(body.Pose.Position.X, body.Pose.Position.Y, body.Pose.Position.Z);
        }
    }

    public Double3 Velocity
    {
        get
        {
            BodyReference body = _simulation.Bodies[_body];
            return new Double3(body.Velocity.Linear.X, body.Velocity.Linear.Y, body.Velocity.Linear.Z);
        }
    }

    public Quat Orientation
    {
        get
        {
            BodyReference body = _simulation.Bodies[_body];
            Quaternion q = body.Pose.Orientation;
            return new Quat(q.X, q.Y, q.Z, q.W);
        }
    }

    public Double3 AngularVelocityBody
    {
        get
        {
            BodyReference body = _simulation.Bodies[_body];
            Vector3 world = body.Velocity.Angular;
            return Orientation.Conjugate.Rotate(new Double3(world.X, world.Y, world.Z));
        }
    }

    public (double X, double Y, double Z) LocalPosition
    {
        get
        {
            BodyReference body = _simulation.Bodies[_body];
            return (body.Pose.Position.X, body.Pose.Position.Y, body.Pose.Position.Z);
        }
    }

    private static Quaternion ToQuaternion(Quat rotation)
    {
        Quat q = rotation.LengthSquared > 1e-12 ? rotation.Normalized : Quat.Identity;
        return new Quaternion((float)q.X, (float)q.Y, (float)q.Z, (float)q.W);
    }

    private Vector3 ToLocal(Double3 world)
    {
        Double3 relative = world - _origin;
        return new Vector3((float)relative.X, (float)relative.Y, (float)relative.Z);
    }

    public void Dispose()
    {
        _tiles?.Dispose();
        _tiles = null;
        foreach (Member member in _members)
        {
            _simulation.Bodies.Remove(member.Body);
            _simulation.Shapes.Remove(member.Shape);
        }
        _members.Clear();
        _memberByVessel.Clear();
        foreach (KeyValuePair<int, StaticHandle> kv in _structureActive)
            _simulation.Statics.Remove(kv.Value);
        _structureActive.Clear();
        _structureActiveLod.Clear();
        foreach (TypedIndex shape in _structureMeshShapes.Values)
            _simulation.Shapes.Remove(shape);
        foreach (TypedIndex shape in _structureProxyShapes.Values)
            _simulation.Shapes.Remove(shape);
        foreach (Mesh mesh in _structureMeshes.Values)
            mesh.Dispose(_pool);
        _structureMeshShapes.Clear();
        _structureProxyShapes.Clear();
        _structureMeshes.Clear();
        _simulation.Dispose();
        _pool.Clear();
    }

    // ─────────────────────────────────────────────────────────
    // 成员
    // ─────────────────────────────────────────────────────────

    private sealed class Member
    {
        public required Vessel Vessel { get; init; }
        public required BodyHandle Body { get; init; }
        public required TypedIndex Shape { get; set; }
        public float Mass;
        public double LastMass;
        public double LastPropellant;
        public int Lod;
        public long LastContactTick = -1;
    }

    private sealed class GravityState
    {
        public Vector3 Value = new(0f, -9.8f, 0f);
    }

    // ─────────────────────────────────────────────────────────
    // 接触回调：材质表 + 接触点恢复冲量 + 事件
    // ─────────────────────────────────────────────────────────

    private sealed class ContactState
    {
        private readonly LocalPhysicsWorld _world;
        private readonly Dictionary<int, Vessel> _vesselsByBody = new();
        private readonly Dictionary<int, StaticColliderTag> _staticTags = new();
        private HashSet<long> _pairsPrevStep = new();
        private HashSet<long> _pairsThisStep = new();
        private int _contactsThisStep;
        private int _impactsThisStep;

        public readonly List<ContactEvent> Events = new(32);
        public int LastStep { get; private set; }
        public int LastImpacts { get; private set; }
        public int CurrentStep { get; private set; }

        public ContactState(LocalPhysicsWorld world) => _world = world;

        public LocalPhysicsWorld World => _world;

        public void RegisterBody(int handle, Vessel vessel) => _vesselsByBody[handle] = vessel;
        public void UnregisterBody(int handle) => _vesselsByBody.Remove(handle);
        public bool TryGetVessel(int handle, out Vessel? vessel) => _vesselsByBody.TryGetValue(handle, out vessel);

        public void RegisterStatic(StaticHandle handle, StaticColliderTag tag) => _staticTags[handle.Value] = tag;
        public void UnregisterStatic(StaticHandle handle) => _staticTags.Remove(handle.Value);

        public StaticColliderTag TagOfStatic(StaticHandle handle)
            => _staticTags.TryGetValue(handle.Value, out StaticColliderTag tag) ? tag : StaticColliderTag.Unknown;

        public void BeginStep()
        {
            CurrentStep++;
            Events.Clear();
            _impactsThisStep = 0;
            // 上一 tick 的接触对集合变成"前一步"，本步集合清空重新收集。
            (_pairsPrevStep, _pairsThisStep) = (_pairsThisStep, _pairsPrevStep);
            _pairsThisStep.Clear();
        }

        public void RecordContact() => _contactsThisStep++;

        public void RecordImpact() => _impactsThisStep++;

        /// <summary>
        /// 这一 tick 这个接触对是不是**真正的新接触**（上一 tick 没有流形；同一 tick 的后续流形也不算）。
        /// 旧实现用"同一对冷却 6 tick"，静止/持续接触的船每 6 tick 又被当成首次接触重复施加恢复冲量。
        /// </summary>
        public bool IsFirstContactThisStep(long pairKey)
        {
            if (!_pairsThisStep.Add(pairKey)) return false;
            return !_pairsPrevStep.Contains(pairKey);
        }

        public void AddEvent(in ContactEvent evt)
        {
            if (Events.Count < 64)
                Events.Add(evt);
        }

        public void EndStep()
        {
            LastStep = _contactsThisStep;
            LastImpacts = _impactsThisStep;
            _contactsThisStep = 0;
            _impactsThisStep = 0;
        }
    }

    private struct ContactCallbacks : INarrowPhaseCallbacks
    {
        public ContactState State;

        public ContactCallbacks(ContactState state) => State = state;

        public void Initialize(Simulation simulation)
        {
        }

        public bool AllowContactGeneration(
            int workerIndex,
            CollidableReference a,
            CollidableReference b,
            ref float speculativeMargin)
        {
            if (a.Mobility == CollidableMobility.Dynamic && b.Mobility == CollidableMobility.Dynamic)
            {
                if (State.World.IsPairIgnored(a.BodyHandle.Value, b.BodyHandle.Value))
                    return false;
            }

            speculativeMargin = Math.Clamp(speculativeMargin, 0.02f, 0.5f);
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
            bool aDynamic = pair.A.Mobility == CollidableMobility.Dynamic;
            bool bDynamic = pair.B.Mobility == CollidableMobility.Dynamic;

            if (aDynamic && bDynamic)
            {
                // 金属对金属
                pairMaterial.FrictionCoefficient = 0.55f;
                pairMaterial.MaximumRecoveryVelocity = 3f;
                pairMaterial.SpringSettings = new SpringSettings(60f, 1f);
            }
            else
            {
                StaticColliderTag tag = StaticColliderTag.Unknown;
                if (!aDynamic && pair.A.Mobility == CollidableMobility.Static)
                    tag = State.TagOfStatic(pair.A.StaticHandle);
                else if (!bDynamic && pair.B.Mobility == CollidableMobility.Static)
                    tag = State.TagOfStatic(pair.B.StaticHandle);

                pairMaterial.FrictionCoefficient = tag == StaticColliderTag.Structure ? 0.80f : 0.85f;
                pairMaterial.MaximumRecoveryVelocity = 2f;
                pairMaterial.SpringSettings = new SpringSettings(30f, 1f);
            }

            State.RecordContact();
            State.World.HandleManifold(in pair, ref manifold, aDynamic, bDynamic);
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

    /// <summary>
    /// 多船模式下处理一个流形：记录接触事件；对"新接触 + 法向接近速度足够大"的接触在 Solve 之前
    /// 施加一次恢复冲量（Bepu v2 没有恢复系数，弹性由这里给）。数值模式不启用（由外部 ApplyBounce 负责）。
    /// </summary>
    private void HandleManifold<TManifold>(in CollidablePair pair, ref TManifold manifold, bool aDynamic, bool bDynamic)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        if (_members.Count == 0) return;
        if (manifold.Count == 0) return;

        manifold.GetContact(0, out Vector3 offset, out Vector3 normal, out float depth, out _);

        // A 静态时，接触点 = A 的位姿位置 + offset（offset 相对 A 的位置）。
        Vector3 contactLocal;
        if (aDynamic)
        {
            BodyReference a = _simulation.Bodies[pair.A.BodyHandle];
            contactLocal = a.Pose.Position + offset;
        }
        else
        {
            Vector3 staticPos = _simulation.Statics.GetStaticReference(pair.A.StaticHandle).Pose.Position;
            contactLocal = staticPos + offset;
        }

        // Bepu 的碰撞对不保证 A 是动态体：统一取出"动态侧"和"另一侧"。
        bool bothDynamic = aDynamic && bDynamic;
        BodyHandle dynHandle = aDynamic ? pair.A.BodyHandle : pair.B.BodyHandle;
        BodyReference dynBody = _simulation.Bodies[dynHandle];
        Vector3 rDyn = contactLocal - dynBody.Pose.Position;
        dynBody.GetVelocityForOffset(rDyn, out Vector3 vDyn);
        Vector3 vOther = default;
        BodyReference otherBodyRef = default;
        Vector3 rOther = default;
        if (bothDynamic)
        {
            otherBodyRef = _simulation.Bodies[pair.B.BodyHandle];
            rOther = contactLocal - otherBodyRef.Pose.Position;
            otherBodyRef.GetVelocityForOffset(rOther, out vOther);
        }

        // Bepu 的流形法线由 B 指向 A。统一成"由另一侧指向动态体"。
        Vector3 nDyn = aDynamic ? normal : -normal;
        Vector3 vRel = vDyn - vOther;
        float approach = -Vector3.Dot(vRel, nDyn); // 接近时 vRel·nDyn < 0 → approach > 0

        int aKey = pair.A.Mobility == CollidableMobility.Dynamic ? pair.A.BodyHandle.Value : ~pair.A.StaticHandle.Value;
        int bKey = pair.B.Mobility == CollidableMobility.Dynamic ? pair.B.BodyHandle.Value : ~pair.B.StaticHandle.Value;
        long pairKey = ((long)aKey << 32) | (uint)bKey;
        bool first = _contactState.IsFirstContactThisStep(pairKey);

        var evt = new ContactEvent
        {
            DynamicBodyHandle = dynHandle.Value,
            OtherTag = bothDynamic
                ? StaticColliderTag.Vessel
                : (aDynamic ? _contactState.TagOfStatic(pair.B.StaticHandle)
                    : _contactState.TagOfStatic(pair.A.StaticHandle)),
            OtherBodyHandle = bothDynamic ? pair.B.BodyHandle.Value : -1,
            LocalPosition = contactLocal,
            Normal = nDyn,
            ApproachSpeed = approach,
            Depth = depth,
            FirstContact = first,
        };

        // 恢复冲量：只对真正的新接触（上一 tick 没碰着）且接近速度 > 0.5 m/s 的接触在 Solve 之前施加一次。
        // 分母必须用**接触点沿法线的有效逆质量**（含两边的转动项 r×n · I⁻¹(r×n)）：只除 1/m 时，
        // 偏心/倾斜碰撞会把冲量放大好几倍（例如细长箭体端部着地有效质量只有 m/4 左右），越弹越高、停不下来。
        if (first && approach > 0.5f && !(bothDynamic && IsPairIgnored(pair.A.BodyHandle.Value, pair.B.BodyHandle.Value)))
        {
            float restitution = bothDynamic ? 0.20f : 0.08f;
            float invMassDyn = EffectiveInverseMassAlongNormal(dynBody, rDyn, nDyn);
            float invMassOther = bothDynamic ? EffectiveInverseMassAlongNormal(otherBodyRef, rOther, nDyn) : 0f;

            float denom = invMassDyn + invMassOther;
            if (denom > 1e-12f)
            {
                float impulse = (1f + restitution) * approach / denom;
                Vector3 impulseVec = nDyn * impulse;
                dynBody.ApplyImpulse(impulseVec, rDyn);
                if (bothDynamic)
                    otherBodyRef.ApplyImpulse(-impulseVec, rOther);
                evt.RestitutionApplied = true;
                _contactState.RecordImpact();
            }
        }

        _contactState.AddEvent(evt);
        for (int i = 0; i < _members.Count; i++)
        {
            if (_members[i].Body.Value == dynHandle.Value)
            {
                _members[i].LastContactTick = StepCalls;
                break;
            }
        }

        // 撞击事件（首次接触且接近速度 > 1 m/s）攒起来给上层做音效/特效/测试；由 DrainImpactEvents 取走。
        if (first && approach > 1.0f && _impactLog.Count < 64)
            _impactLog.Add(evt);
    }

    /// <summary>
    /// 刚体在接触点沿法线方向的有效逆质量：1/m + n · ((I⁻¹(r×n)) × r)（含转动惯量项）。
    /// 与数值兼容路径 <see cref="ApplyBounce" /> 的算法一致。
    /// </summary>
    private static float EffectiveInverseMassAlongNormal(in BodyReference body, Vector3 offset, Vector3 normal)
    {
        BodyInertia inertia = body.LocalInertia;
        float invMass = inertia.InverseMass;
        if (offset.LengthSquared() < 1e-12f) return invMass;

        Vector3 rnWorld = Vector3.Cross(offset, normal);
        Quaternion orientation = body.Pose.Orientation;
        Vector3 rnLocal = Vector3.Transform(rnWorld, Quaternion.Conjugate(orientation));
        Symmetric3x3.TransformWithoutOverlap(rnLocal, inertia.InverseInertiaTensor, out Vector3 wLocal);
        Vector3 wWorld = Vector3.Transform(wLocal, orientation);
        Vector3 angularTerm = Vector3.Cross(wWorld, offset);
        return invMass + Vector3.Dot(normal, angularTerm);
    }

    /// <summary>取走并清空自上次调用以来的撞击事件（首次接触且接近速度 > 1 m/s）。</summary>
    public List<ContactEvent> DrainImpactEvents()
    {
        if (_impactLog.Count == 0) return new List<ContactEvent>();
        var copy = new List<ContactEvent>(_impactLog);
        _impactLog.Clear();
        return copy;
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
