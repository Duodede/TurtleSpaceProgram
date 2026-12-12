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
using TSP.Core.Vessels;

namespace TSP.Core.Physics;

/// <summary>
/// 用 BepuPhysics 求解"飞船与地形"的接触（实验分支 feature/bepu-contact）。
///
/// 只接管**地面模式**：轨道、点火、SOI 仍由 <see cref="Vessel"/> 自研逻辑负责。
/// 原因是 Bepu 是 float32：在行星绝对坐标（2.9×10⁶ m）里最小间隔约 0.25 m，
/// 着陆要厘米级，所以这里维护一个**局部原点**（飞船落脚点），
/// 所有送给 Bepu 的坐标都先减掉它；读回来再加回去。
///
/// 地形用切平面网格近似：以落脚点为中心、半径 <c>extent</c> 的一小块，
/// 每格顶点用 <see cref="TerrainSurface.RadiusAt"/> 真实采样。
/// 网格是单面的——绕序必须让法线朝外，反了会"从上方落下来直接穿透"。
/// </summary>
public sealed class BepuContactWorld : IDisposable
{
    private readonly TerrainSurface _surface;
    private readonly BufferPool _pool = new();
    private readonly Simulation _simulation;
    private readonly TypedIndex _hullShape;
    private readonly Box _hull;

    private BodyHandle _body;
    private bool _hasBody;
    private bool _hasGround;
    private StaticHandle _groundHandle;

    private Double3 _origin;          // 局部原点（相对天体中心）
    private Double3 _centerDirection; // 落脚点方向，用于重建网格

    /// <summary>网格覆盖半径（米）。太小会在坡上"走出网格"，太大则三角形变粗。</summary>
    public double Extent { get; init; } = 1200.0;

    /// <summary>网格每边的格子数。64 格 × 2 km ≈ 31 m 一格。</summary>
    public int Cells { get; init; } = 64;

    /// <summary>Bepu 每步的子步数。接触越硬，子步越多。</summary>
    public int SubSteps { get; init; } = 4;

    public BepuContactWorld(TerrainSurface surface, double hullWidth, double hullHeight, double hullDepth)
    {
        ArgumentNullException.ThrowIfNull(surface);

        _surface = surface;

        _hull = new Box((float)hullWidth, (float)hullHeight, (float)hullDepth);

        _simulation = Simulation.Create(
            _pool,
            new ContactCallbacks(),
            new GravityIntegrator(),
            new SolveDescription(velocityIterationCount: 12, substepCount: Math.Max(1, SubSteps)));

        _hullShape = _simulation.Shapes.Add(_hull);
    }

    /// <summary>调试用：网格三角形数与 Y 值范围。</summary>
    public int GroundTriangleCount { get; private set; }

    /// <summary>调试用：最近一步后刚体在局部坐标里的位置。</summary>
    public (double X, double Y, double Z) BodyLocalPosition { get; private set; }

    public (float Min, float Max) GroundYRange { get; private set; }

    /// <summary>调试用：上一步施加的推力大小（N）。</summary>
    public double LastThrustForce { get; private set; }

    /// <summary>调试用：刚体是否存在、上一步的速度与步数。</summary>
    public bool LastBodyExists { get; private set; }

    public int StepCalls { get; private set; }

    /// <summary>调试用：重力积分回调次数。</summary>
    public static int GravityCalls => GravityIntegrator.IntegrationCalls;

    /// <summary>调试用：最近一次设置的重力向量。</summary>
    public (double X, double Y, double Z) LastGravity { get; private set; }

    /// <summary>调试用：刚体是否清醒、线速度大小。</summary>
    public bool LastAwake { get; private set; }

    public float LastSpeed { get; private set; }

    /// <summary>调试用：施加推力后、Timestep 前的竖直速度，以及 Timestep 后的竖直速度。</summary>
    public float SpeedBeforeStep { get; private set; }

    public float SpeedAfterStep { get; private set; }

    /// <summary>当前是否已经建好地形与刚体。</summary>
    public bool IsReady => _hasGround && _hasBody;

    /// <summary>
    /// 以某个地表方向为中心构建地形网格，并把飞船放上去。
    /// 网格重建会丢弃旧静态体——只在放置、或飞船走出网格时调用。
    /// </summary>
    public void Rebuild(Vessel vessel, Double3 centerDirection, double mass)
    {
        ArgumentNullException.ThrowIfNull(vessel);

        _centerDirection = centerDirection.Normalized;

        Double3 up = _centerDirection;
        Double3 right = Double3.Cross(up, Double3.UnitY);

        if (right.LengthSquared < 1e-8)
            right = Double3.Cross(up, Double3.UnitZ);

        right = right.Normalized;

        // right × tangentUp = up，保证三角形绕序朝外（单面碰撞）。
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

                // 绕序：(v10-v00) × (v01-v00) = X × tangentUp = +up，法线朝外。
                // tangentUp = up × right，所以这里不能随手调换后两个顶点：
                // 反了就是背面朝上，单面碰撞不会报错，只会让船被"吸"在地面上推不动。
                triangles[cursor++] = new Triangle(v00, v10, v01);
                triangles[cursor++] = new Triangle(v10, v11, v01);
            }
        }

        GroundTriangleCount = cursor;

        float minY = float.MaxValue;
        float maxY = float.MinValue;

        for (int i = 0; i < cursor; i++)
        {
            minY = MathF.Min(minY, MathF.Min(triangles[i].A.Y, MathF.Min(triangles[i].B.Y, triangles[i].C.Y)));
            maxY = MathF.Max(maxY, MathF.Max(triangles[i].A.Y, MathF.Max(triangles[i].B.Y, triangles[i].C.Y)));
        }

        GroundYRange = (minY, maxY);

        var mesh = new Mesh(triangles, Vector3.One, _pool);
        TypedIndex groundShape = _simulation.Shapes.Add(mesh);

        _groundHandle = _simulation.Statics.Add(new StaticDescription(Vector3.Zero, groundShape));
        _hasGround = true;

        PlaceBody(vessel, mass);
    }

    /// <summary>把飞船的当前状态写进 Bepu 刚体（位置、姿态、速度）。</summary>
    public void PlaceBody(Vessel vessel, double mass)
    {
        ArgumentNullException.ThrowIfNull(vessel);

        if (_hasBody)
        {
            _simulation.Bodies.Remove(_body);
            _hasBody = false;
        }

        if (mass <= 0.0) return;

        Double3 local = vessel.SolverPosition - _origin;

        var pose = new RigidPose(
            new Vector3((float)local.X, (float)local.Y, (float)local.Z),
            ToQuaternion(vessel.SolverAttitude.Orientation));

        // 真实惯量是轴对称的：绕体 X/Z 用 Transverse，绕体 Y 用 Axial。
        InertiaTensor inertia = vessel.SolverInertia;
        double transverse = inertia.IsPositive ? inertia.Transverse : 1.0;
        double axial = inertia.IsPositive ? inertia.Axial : 1.0;

        var bodyInertia = new BodyInertia
        {
            InverseMass = (float)(1.0 / mass),
            InverseInertiaTensor = new Symmetric3x3
            {
                XX = (float)(1.0 / transverse),
                YY = (float)(1.0 / axial),
                ZZ = (float)(1.0 / transverse),
            },
        };

        _body = _simulation.Bodies.Add(
            BodyDescription.CreateDynamic(pose, bodyInertia, _hullShape, new BodyActivityDescription(0f)));

        _hasBody = true;

        // 初速从 Vessel 带过来（放置时通常是 0，撞地时是撞地速度）。
        BodyReference reference = _simulation.Bodies.GetBodyReference(_body);
        Double3 velocity = vessel.SolverVelocity;
        reference.Velocity.Linear = new Vector3((float)velocity.X, (float)velocity.Y, (float)velocity.Z);
    }

    /// <summary>
    /// 推进一步地面物理：施加重力与推力，让 Bepu 解接触，再把结果写回飞船。
    /// 姿态由接触力矩自然演化（这正是比弹簧-阻尼模型好的地方：会侧翻、会卡住）。
    /// </summary>
    public void Step(Vessel vessel, double dt, Double3 gravity)
    {
        ArgumentNullException.ThrowIfNull(vessel);

        if (!IsReady || dt <= 0.0) return;

        double mass = vessel.SolverMass;
        if (mass <= 0.0 || !mass.Equals(mass)) return;

        // 重力方向随位置变化（指向天体中心），所以每步重设，不能用固定 -Y。
        GravityIntegrator.SetGravity(new Vector3((float)gravity.X, (float)gravity.Y, (float)gravity.Z));
        LastGravity = (gravity.X, gravity.Y, gravity.Z);

        StepCalls++;
        LastBodyExists = _simulation.Bodies.BodyExists(_body);

        BodyReference reference = _simulation.Bodies.GetBodyReference(_body);

        // 求解器会把长时间静止的刚体送去睡眠；睡眠中的 body 写速度是无效的，
        // 表现为"推力 60 kN 施加了，船纹丝不动"。每步显式唤醒。
        // 睡眠中的 body 写速度是无效的（表现为"推力照算、船纹丝不动"）。
        // 地面物理每帧都要接管，所以无条件保持唤醒。
        _simulation.Awakener.AwakenBody(_body);
        reference = _simulation.Bodies.GetBodyReference(_body);
        reference.Awake = true;

        // 推进剂在烧，质量每步都在变。
        double inverseMass = 1.0 / mass;

        if (Math.Abs(reference.LocalInertia.InverseMass - inverseMass) > 1e-9 * Math.Max(1.0, inverseMass))
            reference.LocalInertia.InverseMass = (float)inverseMass;

        // 推力作为外力：Bepu 的加速度积分只负责重力，推力在这里加。
        Double3 thrust = vessel.SolverThrustForce;
        LastThrustForce = thrust.Length;
        bool hasThrust = thrust.LengthSquared > 0.0;

        // 重力在本步内是常量，直接由积分器负责；这里只补推力。
        //
        // ⚠️ 不要再按 SubSteps 拆 dt：Bepu 的 Timestep(dt) 内部已经按
        // SolveDescription.substepCount 拆过了。再拆一次会让时间被压缩 4 倍，
        // 表现为"重力只有 1/16、船几乎不动"，但重力向量和积分次数看起来都正常。
        for (int i = 0; i < 1; i++)
        {
            double subStep = dt;

            if (hasThrust)
            {
                double dv = 1.0 / mass;
                var impulse = new Vector3(
                    (float)(thrust.X * subStep),
                    (float)(thrust.Y * subStep),
                    (float)(thrust.Z * subStep));

                // 必须用 ref 绑定：BodyReference 是 struct，
                // `reference.Velocity.Linear += x` 在部分版本上会写进副本，
                // 表现为"冲量算了、速度没变"。
                BodyReference stepReference = _simulation.Bodies.GetBodyReference(_body);
                ref BodyVelocity stepVelocity = ref stepReference.Velocity;
                stepVelocity.Linear += impulse * (float)(1.0 / mass);
                SpeedBeforeStep = stepVelocity.Linear.Y;
            }

            _simulation.Timestep((float)subStep);
            SpeedAfterStep = _simulation.Bodies.GetBodyReference(_body).Velocity.Linear.Y;
        }

        BodyLocalPosition = (reference.Pose.Position.X, reference.Pose.Position.Y, reference.Pose.Position.Z);
        LastAwake = reference.Awake;
        LastSpeed = reference.Velocity.Linear.Length();

        // 读回：位置/速度/姿态。
        Double3 position = _origin + new Double3(
            reference.Pose.Position.X,
            reference.Pose.Position.Y,
            reference.Pose.Position.Z);

        Double3 velocity = new(
            reference.Velocity.Linear.X,
            reference.Velocity.Linear.Y,
            reference.Velocity.Linear.Z);

        Quat orientation = FromQuaternion(reference.Pose.Orientation);

        // Bepu 给的是世界角速度，AttitudeState 用的是体坐标。
        Double3 angularWorld = new(
            reference.Velocity.Angular.X,
            reference.Velocity.Angular.Y,
            reference.Velocity.Angular.Z);

        Double3 angularBody = orientation.Conjugate.Rotate(angularWorld);

        var attitude = new AttitudeState
        {
            Orientation = orientation.Normalized,
            AngularVelocity = angularBody,
        };

        vessel.ApplySolverState(position, velocity, attitude);
    }

    /// <summary>把切平面上的 (dx, dz) 采样成局部坐标顶点。</summary>
    private Vector3 SampleLocal(Double3 right, Double3 tangentUp, double dx, double dz)
    {
        Double3 direction = (_centerDirection * _surface.MeanRadius + right * dx + tangentUp * dz).Normalized;

        Double3 point = direction * _surface.RadiusAt(direction);
        Double3 relative = point - _origin;

        return new Vector3((float)relative.X, (float)relative.Y, (float)relative.Z);
    }

    private static Quaternion ToQuaternion(Quat rotation)
        => new((float)rotation.X, (float)rotation.Y, (float)rotation.Z, (float)rotation.W);

    private static Quat FromQuaternion(Quaternion rotation)
        => new(rotation.W, rotation.X, rotation.Y, rotation.Z);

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
            // 输出参数：漏赋值等于 0，薄面上高速运动会直接穿过去。
            speculativeMargin = float.MaxValue;

            return a.Mobility != CollidableMobility.Static || b.Mobility != CollidableMobility.Static;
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
            // 0.9 接近干土/沙地：落地后不会自己滑走，但坡陡了仍会滑。
            pairMaterial.FrictionCoefficient = 0.9f;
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

    private struct GravityIntegrator : IPoseIntegratorCallbacks
    {
        private static Vector3 _gravity = new(0f, -9.8f, 0f);

        public static void SetGravity(Vector3 gravity) => _gravity = gravity;

        /// <summary>调试用：积分回调被调用的次数。</summary>
        public static int IntegrationCalls;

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
            IntegrationCalls++;
            velocity.Linear += Vector3Wide.Broadcast(_gravity) * dt;
        }

        public void Dispose()
        {
        }
    }
}
