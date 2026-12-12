using System;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;
using BepuUtilities.Memory;
using TSP.Core.Numerics;
using TSP.Core.Terrain;

namespace TSP.Core.Physics;

/// <summary>
/// 用 BepuPhysics 求解"飞船与地形"的接触（实验分支 feature/bepu-contact）。
///
/// **这一版刻意不引用 Vessel**：只接受数值（落脚方向、质量、推力、重力），
/// 返回位置/速度/姿态。上一版把求解器寄生在 Vessel.StepSurfacePhysics 里，
/// 每步从 Vessel 取私有状态、再写回去，结果推力怎么都写不进刚体；
/// 解耦之后可以用纯数值测试直接判断"是求解器不会飞，还是桥接写错了"。
///
/// 坐标：Bepu 是 float32，行星绝对坐标（2.9×10⁶ m）里最小间隔约 0.25 m，
/// 着陆要厘米级。所以维护一个**局部原点**（落脚点），所有送进 Bepu 的坐标先减掉它。
///
/// 地形：以落脚点为中心的切平面网格，顶点用 <see cref="TerrainSurface.RadiusAt"/> 真实采样。
/// Bepu 的三角形**单面**，绕序反了不会报错，只会让船直接穿下去。
/// </summary>
public sealed class BepuContactWorld : IDisposable
{
    private readonly TerrainSurface _surface;
    private readonly BufferPool _pool = new();
    private readonly Simulation _simulation;
    private readonly TypedIndex _hullShape;

    private TypedIndex _groundShape;
    private StaticHandle _groundHandle;
    private BodyHandle _body;
    private bool _hasBody;
    private bool _hasGround;

    private Double3 _origin;
    private Double3 _centerDirection;
    private Vector3 _gravity;

    /// <summary>本求解器的重力状态（见 <see cref="GravityState"/>：不能是静态）。</summary>
    private readonly GravityState _gravityState = new();
    private Vector3 _thrust;
    private Vector3 _controlTorque;
    private double _mass = 1.0;

    /// <summary>
    /// <see cref="Step"/> 被调用的累计次数。
    ///
    /// 用来验证"物理模式是否真的在推进"：撞地弹起后 <c>Vessel.IsOnSurface</c> 会变成
    /// false，若那时求解器停摆，船在空中的姿态就冻住了（曾经就是这样）。
    /// 只有这个计数在涨，才说明求解器还在参与。
    /// </summary>
    public long StepCalls { get; private set; }

    /// <summary><see cref="ApplyBounce"/> 被实际施加的次数（诊断用）。</summary>
    public long BounceCalls { get; private set; }

    /// <summary>网格覆盖半径（米）。</summary>
    public double Extent { get; init; } = 3000.0;

    /// <summary>网格每边格子数。</summary>
    public int Cells { get; init; } = 96;

    /// <summary>船体盒半高（米）。</summary>
    public double HullHalfHeight { get; }

    public bool IsReady => _hasBody && _hasGround;

    public BepuContactWorld(TerrainSurface surface, double hullWidth, double hullHalfHeight)
    {
        ArgumentNullException.ThrowIfNull(surface);

        if (hullWidth <= 0.0) throw new ArgumentOutOfRangeException(nameof(hullWidth));
        if (hullHalfHeight <= 0.0) throw new ArgumentOutOfRangeException(nameof(hullHalfHeight));

        _surface = surface;
        HullHalfHeight = hullHalfHeight;

        _simulation = Simulation.Create(
            _pool,
            new ContactCallbacks(),
            new GravityIntegrator(_gravityState),
            new SolveDescription(velocityIterationCount: 12, substepCount: 1));

        var hull = new Box((float)hullWidth, (float)(hullHalfHeight * 2.0), (float)hullWidth);
        _hullShape = _simulation.Shapes.Add(hull);
    }

    /// <summary>重建地形网格，并把刚体放到 <paramref name="altitude"/> 高度（相对地表）。</summary>
    public void Rebuild(Double3 centerDirection, double mass, Double3 worldPosition, Quat? orientation = null, Double3? velocity = null)
    {
        if (mass <= 0.0 || !double.IsFinite(mass))
            throw new ArgumentOutOfRangeException(nameof(mass));

        _mass = mass;
        _centerDirection = centerDirection.Normalized;

        Double3 up = _centerDirection;
        Double3 right = Double3.Cross(up, Double3.UnitY);

        if (right.LengthSquared < 1e-8)
            right = Double3.Cross(up, Double3.UnitZ);

        right = right.Normalized;

        // right × tangentUp = up，保证 (v10-v00)×(v01-v00) 朝外。
        Double3 tangentUp = Double3.Cross(up, right);

        _origin = up * _surface.RadiusAt(up);

        if (_hasGround)
        {
            _simulation.Statics.Remove(_groundHandle);
            _hasGround = false;
        }

        int cells = Math.Max(4, Cells);
        double step = Extent * 2.0 / cells;

        _pool.Take<Triangle>(cells * cells * 2, out Buffer<Triangle> triangles);

        int cursor = 0;

        for (int iz = 0; iz < cells; iz++)
        {
            for (int ix = 0; ix < cells; ix++)
            {
                double x0 = -Extent + ix * step;
                double z0 = -Extent + iz * step;
                double x1 = x0 + step;
                double z1 = z0 + step;

                Vector3 v00 = SampleLocal(right, tangentUp, x0, z0);
                Vector3 v10 = SampleLocal(right, tangentUp, x1, z0);
                Vector3 v01 = SampleLocal(right, tangentUp, x0, z1);
                Vector3 v11 = SampleLocal(right, tangentUp, x1, z1);

                // Bepu 的三角形正面由 (b−a)×(c−a) 的**反方向**定义。
                // 这里必须用 (v00, v01, v10)：叉积指向上方时反而是背面，
                // 从上方落下会直接穿过去，而且不报任何错。
                triangles[cursor++] = new Triangle(v00, v01, v10);
                triangles[cursor++] = new Triangle(v10, v01, v11);
            }
        }

        var mesh = new Mesh(triangles, Vector3.One, _pool);
        _groundShape = _simulation.Shapes.Add(mesh);
        _groundHandle = _simulation.Statics.Add(new StaticDescription(Vector3.Zero, _groundShape));
        _hasGround = true;

        // 刚体：局部坐标里沿 up 抬高。up 不一定是世界 +Y，位移必须用 up 算。
        // 用**精确位置**而不是"半径 + 净空"：网格跟随重建时，船可能偏离径向，
        // 按径向放会把船横向吸回去，看起来就是一次跳变。
        Vector3 local = ToLocal(worldPosition);

        // 惯量必须用盒子的真实值：手填 1/(m·2) 之类的近似会让船"太容易翻"。
        // 盒惯量 I = m/12·(a²+b²)，细长体绕纵轴与绕横轴差 20 倍，不能拍脑袋。
        Box hullBox = _simulation.Shapes.GetShape<Box>(_hullShape.Index);
        BodyInertia inertia = hullBox.ComputeInertia((float)mass);

        if (_hasBody)
        {
            _simulation.Bodies.Remove(_body);
            _hasBody = false;
        }

        // 姿态必须显式给：`CreateDynamic(position, ...)` 的重载里 RigidPose 的
        // 默认四元数是全零，不是单位四元数。全零归一化后可能得到 180° 翻转，
        // 表现就是"推力轴指向 −Y，满油门反而把船压进地里"。
        var pose = new RigidPose(local, orientation is { } q ? ToQuaternion(q) : Quaternion.Identity);

        _body = _simulation.Bodies.Add(
            BodyDescription.CreateDynamic(pose, inertia, _hullShape, new BodyActivityDescription(0f)));

        _hasBody = true;

        // 初速必须带过来：撞地那一刻的速度、或者放置时给的水平初速，
        // 丢掉的话船会"凭空静止"，接触解算也就跟着失真。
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

    /// <summary>设置本步的重力加速度（世界坐标，指向天体中心）。</summary>
    public void SetGravity(Double3 gravity)
        => _gravity = new Vector3((float)gravity.X, (float)gravity.Y, (float)gravity.Z);

    /// <summary>设置本步的推力（世界坐标，N）。</summary>
    public void SetThrust(Double3 thrust)
        => _thrust = new Vector3((float)thrust.X, (float)thrust.Y, (float)thrust.Z);

    /// <summary>设置本步的控制力矩（世界坐标，N·m）。SAS/手动/RCS 都走这条。</summary>
    public void SetControlTorque(Double3 torque)
        => _controlTorque = new Vector3((float)torque.X, (float)torque.Y, (float)torque.Z);

    /// <summary>
    /// 把刚体的姿态对齐到外部姿态。
    ///
    /// ⚠️ 地面模式下**不要**每帧调用：姿态由求解器独占演化（SAS 只提供力矩，
    /// 变成角冲量交给求解器施加）。每步把 Vessel 的旧姿态写回去会让刚转过的角度
    /// 被覆盖，表现就是"一按转向键，船一帧内被摆正回原来的朝向"。
    /// 只在"一次性重置"（如 Rebuild、清空旋转）时使用。
    /// </summary>
    public void AlignOrientation(Quat orientation)
    {
        if (!IsReady) return;

        BodyReference body = _simulation.Bodies[_body];
        RigidPose pose = body.Pose;
        pose.Orientation = ToQuaternion(orientation.Normalized);
        body.Pose = pose;
    }

    /// <summary>把外部角速度（体坐标）写入刚体。地面模式下每步同步，让求解器从正确状态出发。</summary>
    public void AlignAngularVelocity(Double3 bodyAngularVelocity)
    {
        if (!IsReady) return;

        BodyReference body = _simulation.Bodies[_body];

        // 体 → 世界：Bepu 的 Angular 是世界坐标。
        Double3 world = Orientation.Rotate(bodyAngularVelocity);

        body.Velocity = new BodyVelocity
        {
            Linear = body.Velocity.Linear,
            Angular = new Vector3((float)world.X, (float)world.Y, (float)world.Z),
        };
    }

    /// <summary>
    /// 施加一次撞地反弹。
    ///
    /// Bepu v2 的接触只有"不可穿透"约束，法向接近速度会被消成 0，
    /// 没有恢复系数可用（`PairMaterialProperties` 里没有 restitution）。
    /// 所以弹性必须自己给：把刚体线速度的径向分量按恢复系数反过来一次，
    /// 之后的穿透交给接触求解照常处理。
    ///
    /// 只应在外层判定"刚从空中进入接触"的那一步调用一次；
    /// 连续调用会把静置的船越弹越高。
    /// </summary>
    public void ApplyBounce(double restitution)
    {
        if (!IsReady || restitution <= 0.0) return;

        BodyReference body = _simulation.Bodies[_body];
        Double3 velocity = new(body.Velocity.Linear.X, body.Velocity.Linear.Y, body.Velocity.Linear.Z);

        // 径向 = 指向天体中心的反方向（世界坐标里就是中心方向）。
        Double3 up = _centerDirection;
        double radialSpeed = Double3.Dot(velocity, up);

        // 只在"还在往地里钻"时反向；已经分离就不该再给能量。
        if (radialSpeed >= -0.5) return;

        Double3 bounced = velocity - up * ((1.0 + restitution) * radialSpeed);

        body.Velocity = new BodyVelocity
        {
            Linear = new Vector3((float)bounced.X, (float)bounced.Y, (float)bounced.Z),
            Angular = body.Velocity.Angular,
        };

        BounceCalls++;
    }

    /// <summary>推进若干固定子步（Bepu 对 dt 敏感，统一按 1/60 切）。</summary>
    public void Step(double dt)
    {
        if (!IsReady || dt <= 0.0) return;

        StepCalls++;

        _gravityState.Value = _gravity;

        // ── 网格跟随 ──
        // 船驶出网格后，Bepu 脚下就没有地面了；而接触判定用的是真实球面，
        // 于是 landed 会在 true/false 之间反复横跳、轨道永远不更新。
        // 离中心超过 60% 就按当前径向重建。
        if (_hasBody && _hasGround)
        {
            Double3 here = Position;
            Double3 offset = here - _origin;

            if (offset.Length > Extent * 0.6)
            {
                Double3 direction = here.Normalized;

                Rebuild(direction, _mass, here, Orientation, Velocity);
            }
        }

        const double fixedStep = 1.0 / 60.0;
        int steps = Math.Clamp((int)Math.Round(dt / fixedStep), 1, 16);
        float step = (float)(dt / steps);

        for (int i = 0; i < steps; i++)
        {
            if (_controlTorque.LengthSquared() > 0f)
            {
                // 角冲量 = 力矩 × 时长。刚体的 InverseInertiaTensor 负责把它变成角速度，
                // 接触力矩在同一求解器里，两者会互相拉扯——这正是想要的。
                BodyReference torqueBody = _simulation.Bodies[_body];
                torqueBody.ApplyAngularImpulse(_controlTorque * step);
            }

            if (_thrust.LengthSquared() > 0f)
            {
                BodyReference body = _simulation.Bodies[_body];

                // 整体赋值而不是 `ref ... +=`：上一版用 ref 绑定，读得到、写不进，
                // 表现为"推力 60 kN 施加了，速度纹丝不动"。
                Vector3 linear = body.Velocity.Linear;

                body.Velocity = new BodyVelocity
                {
                    Linear = linear + _thrust * ((float)(step / _mass)),
                    Angular = body.Velocity.Angular,
                };
            }

            _simulation.Timestep(step);
        }
    }

    /// <summary>刚体在世界坐标里的位置。</summary>
    public Double3 Position
    {
        get
        {
            BodyReference body = _simulation.Bodies[_body];

            return _origin + new Double3(body.Pose.Position.X, body.Pose.Position.Y, body.Pose.Position.Z);
        }
    }

    /// <summary>刚体在世界坐标里的速度。</summary>
    public Double3 Velocity
    {
        get
        {
            BodyReference body = _simulation.Bodies[_body];

            return new Double3(body.Velocity.Linear.X, body.Velocity.Linear.Y, body.Velocity.Linear.Z);
        }
    }

    /// <summary>刚体姿态（四元数）。</summary>
    public Quat Orientation
    {
        get
        {
            BodyReference body = _simulation.Bodies[_body];
            Quaternion q = body.Pose.Orientation;

            // Quat 的构造顺序是 (x, y, z, w)，不是 (w, x, y, z)。
            // 写反了不会报错，只会得到一个莫名 180° 翻转的姿态。
            return new Quat(q.X, q.Y, q.Z, q.W);
        }
    }

    /// <summary>刚体角速度（体坐标，与 <c>AttitudeState.AngularVelocity</c> 一致）。</summary>
    public Double3 AngularVelocityBody
    {
        get
        {
            BodyReference body = _simulation.Bodies[_body];
            Vector3 world = body.Velocity.Angular;

            Double3 angular = new(world.X, world.Y, world.Z);

            return Orientation.Conjugate.Rotate(angular);
        }
    }

    /// <summary>调试用：刚体局部坐标（相对原点）。</summary>
    public (double X, double Y, double Z) LocalPosition
    {
        get
        {
            BodyReference body = _simulation.Bodies[_body];

            return (body.Pose.Position.X, body.Pose.Position.Y, body.Pose.Position.Z);
        }
    }

    private static Quaternion ToQuaternion(Quat rotation)
        => new((float)rotation.X, (float)rotation.Y, (float)rotation.Z, (float)rotation.W);

    private Vector3 ToLocal(Double3 world)
    {
        Double3 relative = world - _origin;

        return new Vector3((float)relative.X, (float)relative.Y, (float)relative.Z);
    }

    private Vector3 SampleLocal(Double3 right, Double3 tangentUp, double dx, double dz)
    {
        // 以平均半径做球面投影：切平面上的 ±1 km 偏移在 2.9e6 m 的球面上足够精确。
        Double3 direction = (_centerDirection * _surface.MeanRadius + right * dx + tangentUp * dz).Normalized;
        Double3 point = direction * _surface.RadiusAt(direction);

        return ToLocal(point);
    }

    public void Dispose()
    {
        _simulation.Dispose();
        _pool.Clear();
    }

    private struct ContactCallbacks : INarrowPhaseCallbacks
    {
        public void Initialize(Simulation simulation)
        {
        }

        public bool AllowContactGeneration(
            int workerIndex,
            CollidableReference a,
            CollidableReference b,
            ref float speculativeMargin)
        {
            speculativeMargin = float.MaxValue;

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
            pairMaterial.FrictionCoefficient = 0.9f;

            // 注意：Bepu v2 的接触约束是"把法向接近速度消到 0"，**没有恢复系数**。
            // SpringSettings 只决定接触的软硬（穿透多深），不会让船弹起来——
            // 早先以为调低阻尼比就能弹，实测回弹高度始终是 0.00。
            // 弹性只能自己加：见 ApplyBounce（首次触地时按恢复系数反过来一次）。
            // 这里保持临界阻尼，让静置时不抖、不陷。
            pairMaterial.MaximumRecoveryVelocity = 10f;
            pairMaterial.SpringSettings = new SpringSettings(60f, 1f);

            return true;
        }

        public bool ConfigureContactManifold(
            int workerIndex,
            CollidablePair pair,
            int childIndexA,
            int childIndexB,
            ref ConvexContactManifold manifold)
            => true;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// 本求解器的重力（引用类型）。
    ///
    /// 为什么不能像早先那样用 <c>static</c> 字段：`Simulation.Create` 会把回调 struct
    /// **复制**一份进仿真，实例字段改了副本也不会更新；当初于是写成静态共享。
    /// 但静态意味着同进程里所有求解器共用一个重力——单元测试并行跑时，
    /// 一个测试设了 Tunar 的重力，另一个测试的船就按错误的重力下落，
    /// 表现为随机失败（实测：单跑必过、全量跑偶发）。
    /// 用一个引用对象既能让副本看到最新值，又保证每个求解器互不干扰。
    /// </summary>
    private sealed class GravityState
    {
        public Vector3 Value = new(0f, -9.8f, 0f);
    }

    private struct GravityIntegrator : IPoseIntegratorCallbacks
    {
        /// <summary>指向本求解器的重力状态；struct 被复制，引用仍然唯一。</summary>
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
