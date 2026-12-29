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
using TSP.Core.Parts;
using TSP.Core.Terrain;
using TSP.Core.Vessels;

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
    private TypedIndex _bodyShape;
    private readonly double _hullHalfHeight;
    private bool _compoundShape;

    private TypedIndex _groundShape;
    private StaticHandle _groundHandle;
    private BodyHandle _body;
    private bool _hasBody;
    private bool _hasGround;

    /// <summary>
    /// Rest lock: when the vessel is at rest on the ground (see <see cref="SettleResidualMotion"/>),
    /// the body pose is frozen here and the solver is skipped until a command or external change arrives.
    /// Zeroing velocity alone is not enough: the soft contact solver keeps exchanging tiny tangential
    /// impulses with gravity on a slope, and the old periodic reset turned that into a stick-slip creep
    /// (millimetres per second of horizontal drift / rocking). Holding the pose makes rest exactly still;
    /// thrust, control torque, a bounce, an alignment or a rebuild release the lock.
    /// </summary>
    private bool _restLocked;
    private RigidPose _restPose;

    /// <summary>
    /// 推力/力矩必须超过这个量级才解除静置锁；不能写 `> 0`——静止时气动/接触残差产生的
    /// 1e-2 N / 0.1 N·m 级微力也会命中，锁每 tick 被解开、静置摇摆照旧。
    /// 主发动机 60 kN、RCS/反作用轮上千 N·m，10 N / 20 N·m 远低于任何真实操控输入。
    /// </summary>
    private const float RestLockReleaseForceSquared = 100.0f;     // 10 N
    private const float RestLockReleaseTorqueSquared = 400.0f;    // 20 N·m

    private Double3 _origin;
    private Double3 _centerDirection;
    private Vector3 _gravity;

    /// <summary>本求解器的重力状态（见 <see cref="GravityState"/>：不能是静态）。</summary>
    private readonly GravityState _gravityState = new();
    private readonly ContactState _contactState = new();
    private Vector3 _thrust;
    private Vector3 _controlTorque;
    private double _mass = 1.0;
    private InertiaTensor _lastInertia;
    private InertiaTensor _defaultInertia;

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

    /// <summary>是否使用零件复合凸碰撞体（新构造路径）。</summary>
    public bool UsesCompoundShape => _compoundShape;

    public BepuContactWorld(TerrainSurface surface, double hullWidth, double hullHalfHeight)
    {
        ArgumentNullException.ThrowIfNull(surface);

        if (hullWidth <= 0.0) throw new ArgumentOutOfRangeException(nameof(hullWidth));
        if (hullHalfHeight <= 0.0) throw new ArgumentOutOfRangeException(nameof(hullHalfHeight));

        _surface = surface;
        HullHalfHeight = hullHalfHeight;
        _hullHalfHeight = hullHalfHeight;

        _simulation = Simulation.Create(
            _pool,
            new ContactCallbacks(_contactState),
            new GravityIntegrator(_gravityState),
            new SolveDescription(velocityIterationCount: 12, substepCount: 1));

        var hull = new Box((float)hullWidth, (float)(hullHalfHeight * 2.0), (float)hullWidth);
        _bodyShape = _simulation.Shapes.Add(hull);
    }

    /// <summary>
    /// 用装配体构造**零件复合凸碰撞体**（每个零件一个凸形状，按湿质心定位）。
    /// 这是新的默认构造路径：不再用整船单盒，头锥/喷管也有真实轮廓。
    /// </summary>
    public BepuContactWorld(TerrainSurface surface, VesselAssembly assembly, double propellantMass)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(assembly);

        _surface = surface;
        MassProperties massProperties = MassProperties.FromAssembly(assembly, propellantMass);
        _hullHalfHeight = Math.Max(0.25, massProperties.CenterOfMassHeight);
        HullHalfHeight = _hullHalfHeight;

        _simulation = Simulation.Create(
            _pool,
            new ContactCallbacks(_contactState),
            new GravityIntegrator(_gravityState),
            new SolveDescription(velocityIterationCount: 12, substepCount: 1));

        _defaultInertia = massProperties.Inertia;
        _lastInertia = massProperties.Inertia;
        _bodyShape = BuildCompoundShape(assembly, propellantMass, massProperties.CenterOfMassLocal);
        _compoundShape = true;
    }

    private TypedIndex BuildCompoundShape(VesselAssembly assembly, double propellantMass, Double3 centerOfMass)
    {
        double totalCapacity = Math.Max(assembly.PropellantCapacity, 0.0);
        double prop = totalCapacity > 0.0 ? Math.Clamp(propellantMass, 0.0, totalCapacity) : 0.0;

        var builder = new CompoundBuilder(_pool, _simulation.Shapes, assembly.Parts.Count);
        try
        {
            foreach (PartInstance instance in assembly.Parts)
            {
                PartDefinition part = instance.Definition;
                float bottomRadius = (float)(part.Diameter * 0.5);
                float topRadius = (float)(part.TopDiameter * 0.5);
                float length = (float)part.Length;
                // 刚体原点在**湿质心**：复合体里的每个零件都要减去完整三维质心（侧贴时 X/Z 非零），
                // 只减 Y 会让偏置载具的碰撞体相对画出来的模型横向错位。
                float offsetX = (float)(instance.OffsetX - centerOfMass.X);
                float centerY = (float)(instance.CenterOffset - centerOfMass.Y);
                float offsetZ = (float)(instance.OffsetZ - centerOfMass.Z);

                // 重量权重用零件当前湿质量：CompoundBuilder 的重心只用于校验/排序，
                // 实际刚体惯量由 BodyDescription 显式传入的 MassProperties 决定。
                float weight = (float)Math.Max(part.DryMass, 1.0);
                if (totalCapacity > 0.0 && prop > 0.0)
                {
                    double share = 0.0;
                    foreach (PartModule module in part.Modules)
                        if (module is TankModule tank) share += tank.Capacity;
                    weight += (float)(prop * (share / totalCapacity));
                }

                var pose = new RigidPose(
                    new Vector3(offsetX, centerY, offsetZ),
                    Quaternion.Identity);

                if (part.Shape is PartShape.Cylinder or PartShape.FlatCylinder)
                {
                    float radius = MathF.Max(bottomRadius, topRadius);
                    var cylinder = new Cylinder(radius, length);
                    builder.Add(cylinder, pose, weight);
                }
                else
                {
                    // 截锥 / 卵形头锥：用两圈采样点的凸包，保留真实锥度。
                    const int segments = 12;
                    var points = new List<Vector3>(segments * 2);
                    float half = length * 0.5f;
                    for (int i = 0; i < segments; i++)
                    {
                        float angle = (float)(Math.Tau * i / segments);
                        float c = MathF.Cos(angle), s = MathF.Sin(angle);
                        points.Add(new Vector3(c * bottomRadius, -half, s * bottomRadius));
                        points.Add(new Vector3(c * topRadius, half, s * topRadius));
                    }

                    // ConvexHull 会把输入点集重新以 hullCenter 为局部原点：
                    // 必须把 hullCenter 加回 pose，否则碰撞体会比真实零件高/低几十厘米
                    // （截锥体积质心偏下，默认装配最低点会抬高约 0.37 m → 船整体陷进地面）。
                    var hull = new ConvexHull(points.ToArray(), _pool, out Vector3 hullCenter);
                    var hullPose = new RigidPose(
                        new Vector3(offsetX + hullCenter.X, centerY + hullCenter.Y, offsetZ + hullCenter.Z),
                        Quaternion.Identity);
                    builder.Add(hull, hullPose, weight);
                }
            }

            builder.BuildDynamicCompound(out Buffer<CompoundChild> children, out _, out _);
            var compound = new Compound(children);
            return _simulation.Shapes.Add(compound);
        }
        finally
        {
            builder.Dispose();
        }
    }

    /// <summary>重建地形网格，并把刚体放到指定位置。</summary>
    public void Rebuild(Double3 centerDirection, double mass, Double3 worldPosition, Quat? orientation = null, Double3? velocity = null)
        => RebuildCore(centerDirection, mass, inertia: null, worldPosition, orientation, velocity);

    /// <summary>重建并把湿质量属性（质量 + 真实刚体惯量）交给 Bepu。</summary>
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

        // 非均匀碰撞网格：船附近 ±64 m 用 ~2 m 格距（支撑真实的 3 m 船体局部接触），
        // 外围用粗格延伸到 ±Extent。旧版全局 62.5 m 格距会把坡面抹平。
        double[] axis = BuildCollisionAxis();
        int count = axis.Length - 1;
        _pool.Take<Triangle>(count * count * 2, out Buffer<Triangle> triangles);

        int cursor = 0;

        for (int iz = 0; iz < count; iz++)
        {
            for (int ix = 0; ix < count; ix++)
            {
                double x0 = axis[ix];
                double x1 = axis[ix + 1];
                double z0 = axis[iz];
                double z1 = axis[iz + 1];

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
        Vector3 local = ToLocal(worldPosition);

        // 惯量：装配体路径用 MassProperties 的真实柱堆惯量；旧盒路径退回盒惯量。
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

        // 姿态必须显式给：默认 RigidPose 的四元数是全零，不是单位四元数。
        var pose = new RigidPose(local, orientation is { } q ? ToQuaternion(q) : Quaternion.Identity);

        // 开启 Bepu 的扫掠连续碰撞检测：高速贴地/撞坡时避免整步穿过地形。
        var collidable = new CollidableDescription(_bodyShape, 0.02f, 0.5f,
            ContinuousDetection.Continuous(1e-3f, 0.0f));
        // 负睡眠阈值 = Bepu 保证该刚体永不自发进入睡眠（BodyActivity.SleepThreshold 文档）。
        // 接触域只在一艘船、地面是静态网格的场景里跑，睡眠省不下什么，但会让"睡着时
        // 外部写入速度/姿态"与"唤醒时补算接触"之间出现状态空窗：静止时被推力/地形跟随
        // 唤醒的那一帧容易跳一下，倾斜落地时又可能一直不睡。这里直接禁用睡眠，
        // 静止残余微动由 SettleResidualMotion 在保持活跃的前提下清零。
        _body = _simulation.Bodies.Add(
            BodyDescription.CreateDynamic(pose, bodyInertia, collidable, new BodyActivityDescription(-1f, 0)));

        _hasBody = true;
        _restLocked = false;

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

    private double[] BuildCollisionAxis()
    {
        double extent = Math.Max(Extent, 128.0);
        // 内核：±64 m，由 Cells 控制细分数（默认 96 → 每边 32 格 → 4 m 格距）。
        // 最小保证 2 m 级格距。
        int innerHalfCells = Math.Max(16, Math.Min(Cells, 64));
        double coreHalf = Math.Min(64.0, extent * 0.25);
        var coords = new List<double>(innerHalfCells * 2 + 16);

        // 外围粗格（从 -extent 到 -coreHalf），4 段等比变疏。
        for (int i = 0; i < 4; i++)
        {
            double t = i / 4.0;
            coords.Add(-extent + (-coreHalf + extent) * (t * t));
        }

        for (int i = 0; i <= innerHalfCells * 2; i++)
            coords.Add(-coreHalf + coreHalf * 2.0 * i / (innerHalfCells * 2));

        for (int i = 1; i <= 4; i++)
        {
            double t = i / 4.0;
            coords.Add(coreHalf + (extent - coreHalf) * (1.0 - (1.0 - t) * (1.0 - t)));
        }

        return coords.ToArray();
    }

    private static BodyInertia ToBodyInertia(float mass, InertiaTensor inertia)
    {
        // 完整 3×3 对称逆张量：侧贴/偏置载具的惯量非对角项（Ixy/Ixz/Iyz）必须交给刚体，
        // 否则刚体绕斜轴转动时角加速度方向是错的。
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

    /// <summary>推进剂消耗后热更新刚体质量与惯量，不重建求解器。</summary>
    public void UpdateMassProperties(double mass, InertiaTensor inertia)
    {
        if (!IsReady || mass <= 0.0 || !inertia.IsPositive) return;
        _mass = mass;
        _lastInertia = inertia;
        BodyReference body = _simulation.Bodies[_body];
        body.SetLocalInertia(ToBodyInertia((float)mass, inertia));
    }

    /// <summary>设置本步的重力加速度（世界坐标，指向天体中心）。</summary>
    public void SetGravity(Double3 gravity)
        => _gravity = new Vector3((float)gravity.X, (float)gravity.Y, (float)gravity.Z);

    /// <summary>设置本步的推力（世界坐标，N）。</summary>
    public void SetThrust(Double3 thrust)
    {
        _thrust = new Vector3((float)thrust.X, (float)thrust.Y, (float)thrust.Z);
        if (_thrust.LengthSquared() > RestLockReleaseForceSquared) _restLocked = false;
    }

    /// <summary>设置本步的控制力矩（世界坐标，N·m）。SAS/手动/RCS 都走这条。</summary>
    public void SetControlTorque(Double3 torque)
    {
        _controlTorque = new Vector3((float)torque.X, (float)torque.Y, (float)torque.Z);
        if (_controlTorque.LengthSquared() > RestLockReleaseTorqueSquared) _restLocked = false;
    }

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

        _restLocked = false;
        BodyReference body = _simulation.Bodies[_body];
        RigidPose pose = body.Pose;
        pose.Orientation = ToQuaternion(orientation.Normalized);
        body.Pose = pose;
        body.Awake = true;
    }

    /// <summary>把外部角速度（体坐标）写入刚体。地面模式下每步同步，让求解器从正确状态出发。</summary>
    public void AlignAngularVelocity(Double3 bodyAngularVelocity)
    {
        if (!IsReady) return;

        _restLocked = false;
        BodyReference body = _simulation.Bodies[_body];

        // 体 → 世界：Bepu 的 Angular 是世界坐标。
        Double3 world = Orientation.Rotate(bodyAngularVelocity);

        body.Velocity = new BodyVelocity
        {
            Linear = body.Velocity.Linear,
            Angular = new Vector3((float)world.X, (float)world.Y, (float)world.Z),
        };
        body.Awake = true;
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

        _restLocked = false;
        BodyReference body = _simulation.Bodies[_body];
        Double3 velocity = new(body.Velocity.Linear.X, body.Velocity.Linear.Y, body.Velocity.Linear.Z);
        Double3 angularWorld = new(body.Velocity.Angular.X, body.Velocity.Angular.Y, body.Velocity.Angular.Z);

        // 碰撞点：刚体沿 -up 的最低点（盒底/船底）。斜撞时这个点相对质心有速度，
        // 恢复冲量会同时产生角速度响应。
        Double3 up = _centerDirection;
        Double3 r = -up * _hullHalfHeight;
        Double3 pointVelocity = velocity + Double3.Cross(angularWorld, r);
        double normalSpeed = Double3.Dot(pointVelocity, up);
        if (normalSpeed >= -0.5) return;

        // 接触点法向有效质量：1/m + n·[(I⁻¹(r×n))×r]。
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

        // Bepu 的 impulseOffset 是**世界坐标偏移**；法向力施加在接触点上，
        // 线性与角速度同时被更新，与接触求解同一步叠加。
        body.Awake = true;
        body.ApplyImpulse(new Vector3((float)(up.X * impulseMagnitude), (float)(up.Y * impulseMagnitude), (float)(up.Z * impulseMagnitude)),
            new Vector3((float)r.X, (float)r.Y, (float)r.Z));

        BounceCalls++;
    }

    /// <summary>最近一次固定步里检测到的接触流形数（诊断/接触事件基础）。</summary>
    public int LastContactCount => _contactState.LastContactCount;

    /// <summary>推进精确一个固定物理 tick（1/120 s）。</summary>
    public void StepFixed()
    {
        if (!IsReady) return;
        StepCalls++;
        _gravityState.Value = _gravity;

        // ── 网格跟随（水平离中心超过 60% 才重建）──
        // 不能直接用 |here - _origin|：_origin 永远在**地表**上，刚体离地后这个差包含高度。
        // 火箭垂直上升到 0.6·Extent（约 1800 m）时长度判据会一直成立，而 Rebuild 后
        // _origin 又落回正下方地表、高度差几乎没变 → 每个物理 tick 重建整张碰撞网格，
        // 表现为爬升到 2 km 左右突然掉到 1–2 fps。这里只比较切平面内的水平偏移。
        if (_hasBody && _hasGround)
        {
            Double3 here = Position;
            Double3 offset = here - _origin;
            Double3 up = _centerDirection;
            Double3 horizontal = offset - (up * Double3.Dot(offset, up));
            double followRadius = Extent * 0.6;
            if (horizontal.LengthSquared > followRadius * followRadius)
            {
                Double3 direction = here.Normalized;
                RebuildCore(direction, _mass, _lastInertia.IsPositive ? _lastInertia : null, here, Orientation, Velocity);
            }
        }

        // Do NOT skip the timestep while locked: the contact solver must keep seeing a consistent
// state every tick (skipping leaves stale warm-start impulses that kick the body when the lock
// later releases). Instead, step normally and then pin the pose/velocity back to the rest snapshot.
        const float step = (float)PhysicsConstants.FixedDt;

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

        _simulation.Timestep(step);
        _contactState.EndStep();

        if (_restLocked)
        {
            BodyReference lockedBody = _simulation.Bodies[_body];
            lockedBody.Pose = _restPose;
            lockedBody.Velocity = default;
            lockedBody.Awake = true;
        }
    }

    /// <summary>
    /// 清零贴地静止时的残余线速度/角速度，但**不**让刚体进入睡眠：
    /// 接触约束照常每 tick 求解、地形网格跟随照常生效，避免睡眠/唤醒切换时
    /// 状态不同步（唤醒首帧跳变、倾斜落地不入睡等）。仅在无推力/姿控且
    /// 求解器检测到真实接触时由 Vessel 调用。
    /// </summary>
    public void SettleResidualMotion()
    {
        if (!IsReady) return;
        BodyReference body = _simulation.Bodies[_body];
        _restPose = body.Pose;
        body.Velocity = default;
        body.Awake = true;
        _restLocked = true;
    }

    /// <summary>刚体当前是否被静置锁冻结（诊断/测试用）。</summary>
    public bool RestLocked => _restLocked;

    /// <summary>当前刚体是否处于 Bepu 睡眠状态。睡眠已禁用，恒为 false（保留供诊断读取）。</summary>
    public bool BodySleeping => false;

    /// <summary>
    /// 兼容旧调用：把任意 dt 拆成整数个固定 tick（dt 为 1/120 的整数倍时精确）。
    /// 物理主循环必须用 <see cref="StepFixed"/>，不再按帧长重采样。
    /// </summary>
    public void Step(double dt)
    {
        if (!IsReady || dt <= 0.0) return;
        int ticks = Math.Max(1, (int)Math.Round(dt / PhysicsConstants.FixedDt));
        for (int i = 0; i < ticks; i++)
            StepFixed();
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
            // 有界推测边距：float.MaxValue 会让所有远距离栅格都生成推测接触，
            // 既拖慢求解又容易产生幽灵支撑。真正的连续碰撞由连续检测负责。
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
            pairMaterial.FrictionCoefficient = 0.85f;

            // 弹性由 ApplyBounce 的接触点恢复冲量负责；这里保持临界阻尼，静置不抖不陷。
            pairMaterial.MaximumRecoveryVelocity = 2f;
            pairMaterial.SpringSettings = new SpringSettings(30f, 1f);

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

    /// <summary>接触事件/计数状态：回调 struct 被复制，引用对象让副本共享同一份统计。</summary>
    private sealed class ContactState
    {
        private int _contactsThisStep;

        public int LastContactCount { get; private set; }

        public void EndStep()
        {
            LastContactCount = _contactsThisStep;
            _contactsThisStep = 0;
        }

        public void RecordContact() => _contactsThisStep++;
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
