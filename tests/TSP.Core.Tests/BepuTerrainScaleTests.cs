using System;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;
using TSP.Core.Terrain;
using BepuUtilities.Memory;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// Bepu 在**真实尺度**下的对照验证：星球半径 2.9e6 m、飞船 3.5 t、落脚点附近 2 km 网格。
///
/// 为什么单独一组：前一组只证明"接口能用"，这一组要回答"在 2.9e6 m 的行星上、
/// 用局部原点把坐标压到 ±1 km，float32 的精度够不够让 3.5 t 的船静置不漂"。
/// 这是能不能用 Bepu 接管接触的真正门槛。
///
/// 原点约定：场景里的坐标全是"相对落脚点"的米，不是行星绝对坐标。
/// float 在 1 km 处的间隔约 6e-5 m，厘米级泊车够用；到 2.9e6 m 就变成 0.25 m，不够。
/// </summary>
public sealed class BepuTerrainScaleTests
{
    [Fact]
    public void HeavyBox_ShouldSettleOnLocalTerrain_WithoutDrifting()
    {
        var pool = new BufferPool();
        var simulation = Simulation.Create(
            pool,
            new ContactCallbacks(),
            new GravityIntegrator(new Vector3(0f, -9.8f, 0f)),
            new SolveDescription(velocityIterationCount: 12, substepCount: 2));

        try
        {
            // 2 km × 2 km 的起伏地面，10 m 一个格子。
            // 起伏 ±12 m、坡度约 1.2%：接近平坦着陆场，但足以检验接触是否真的贴合。
            const int cells = 200;
            const float spacing = 10f;
            const float half = cells * spacing * 0.5f;

            int trianglesPerCell = 2;
            pool.Take<Triangle>(cells * cells * trianglesPerCell, out Buffer<Triangle> triangles);

            float HeightAt(int ix, int iy)
            {
                float x = -half + ix * spacing;
                float z = -half + iy * spacing;

                return 12f * MathF.Sin(x * 0.0035f) * MathF.Cos(z * 0.0028f);
            }

            int cursor = 0;

            for (int iy = 0; iy < cells; iy++)
            {
                for (int ix = 0; ix < cells; ix++)
                {
                    float x0 = -half + ix * spacing;
                    float z0 = -half + iy * spacing;
                    float x1 = x0 + spacing;
                    float z1 = z0 + spacing;

                    var v00 = new Vector3(x0, HeightAt(ix, iy), z0);
                    var v10 = new Vector3(x1, HeightAt(ix + 1, iy), z0);
                    var v01 = new Vector3(x0, HeightAt(ix, iy + 1), z1);
                    var v11 = new Vector3(x1, HeightAt(ix + 1, iy + 1), z1);

                    // 绕序必须让法线朝 +Y。Bepu 的三角形是单面的，
                    // 反了就变成"从上方落下来直接穿透"，而且完全不报错。
                    triangles[cursor++] = new Triangle(v00, v10, v01);
                    triangles[cursor++] = new Triangle(v10, v11, v01);
                }
            }

            var ground = new Mesh(triangles, Vector3.One, pool);
            TypedIndex groundShape = simulation.Shapes.Add(ground);
            simulation.Statics.Add(new StaticDescription(Vector3.Zero, groundShape));

            // 船体先用包住整机的盒子：2.4 m 宽、4 m 高、2.4 m 深，3.5 t。
            // 真实接入时会换成零件复合形状，惯性张量用 Assembly.MomentOfInertia。
            var hull = new Box(2.4f, 4f, 2.4f);
            TypedIndex hullShape = simulation.Shapes.Add(hull);
            BodyInertia inertia = hull.ComputeInertia(3500f);

            // 从地面以上 0.1 m 落下（落地那一刻的真实状态）。
            float startY = HeightAt(cells / 2, cells / 2) + 2f + 0.1f;

            BodyHandle body = simulation.Bodies.Add(
                BodyDescription.CreateDynamic(
                    new Vector3(0f, startY, 0f),
                    inertia,
                    hullShape,
                    new BodyActivityDescription(0.001f)));

            // 10 秒 = 600 步 @ 60 Hz。
            for (int step = 0; step < 600; step++)
                simulation.Timestep(1f / 60f);

            BodyReference reference = simulation.Bodies.GetBodyReference(body);

            float groundHere = HeightAt(cells / 2, cells / 2);

            // 盒底应当贴在地面上：中心高度 = 地面 + 半高（2 m），允许 10 cm 沉降。
            Assert.InRange(reference.Pose.Position.Y, groundHere + 1.9f, groundHere + 2.3f);

            // 水平漂移：坡面上允许一点点，但不能"自己走掉"。
            Assert.InRange(MathF.Abs(reference.Pose.Position.X), 0f, 0.15f);
            Assert.InRange(MathF.Abs(reference.Pose.Position.Z), 0f, 0.15f);

            // 停稳后速度接近 0。
            Assert.InRange(reference.Velocity.Linear.Length(), 0f, 0.05f);
        }
        finally
        {
            simulation.Dispose();
            pool.Clear();
        }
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
            pairMaterial.FrictionCoefficient = 0.9f;
            pairMaterial.MaximumRecoveryVelocity = 2f;
            pairMaterial.SpringSettings = new SpringSettings(30f, 1f);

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
        private readonly Vector3 _gravity;

        public GravityIntegrator(Vector3 gravity)
        {
            _gravity = gravity;
        }

        public readonly AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;

        public readonly bool AllowSubstepsForUnconstrainedBodies => false;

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
            velocity.Linear += Vector3Wide.Broadcast(_gravity) * dt;
        }

        public void Dispose()
        {
        }
    }
}
