using System;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;
using BepuUtilities.Memory;

namespace TSP.Core.Tests;

/// <summary>
/// BepuPhysics 可行性验证（分支 feature/bepu-contact 的探路实验）。
///
/// 只回答一个问题：一个 2 m 的盒子落到地形三角网格上，能不能稳定停住、
/// 不穿模、不弹飞。这过了才有资格谈"用它替换接触求解"。
///
/// 坐标约定：这里的网格是**局部坐标**（原点在落点附近），
/// 不是行星绝对坐标——Bepu 是 float32，2.9e6 m 处的最小间隔约 0.25 m，
/// 飞船着陆要厘米级，直接喂绝对坐标必然抖。
/// </summary>
public sealed class BepuPrototypeTests
{
    [Fact]
    public void Box_ShouldRestOnTerrainMesh_WithoutSinkingOrBouncing()
    {
        var pool = new BufferPool();
        var simulation = Simulation.Create(
            pool,
            new NarrowPhaseCallbacks(),
            new PoseIntegratorCallbacks(new Vector3(0f, -9.81f, 0f)),
            new SolveDescription(velocityIterationCount: 8, substepCount: 1));

        try
        {
            // 一块 200×200 m 的平地。真实地形会是若干 patch 的三角形，
            // 这里先用最小网格验证"接触 + 摩擦 + 静止"这条链。
            const float half = 10f;

            // Bepu 2.4 的 Mesh 接收三角形缓冲，不是"顶点 + 索引"。
            pool.Take<Triangle>(2, out Buffer<Triangle> triangles);
            // 绕序决定三角形正面。Bepu 的三角形碰撞只对正面生效，
            // 反了就变成"从上方掉下去直接穿"——这是最容易踩的一脚。
            triangles[0] = new Triangle(
                new Vector3(-half, 0f, -half),
                new Vector3(half, 0f, -half),
                new Vector3(-half, 0f, half));
            triangles[1] = new Triangle(
                new Vector3(half, 0f, -half),
                new Vector3(half, 0f, half),
                new Vector3(-half, 0f, half));

            var mesh = new Mesh(triangles, Vector3.One, pool);
            TypedIndex meshShape = simulation.Shapes.Add(mesh);
            simulation.Statics.Add(new StaticDescription(Vector3.Zero, meshShape));

            Assert.Equal(1, simulation.Statics.Count);

            // 2 m 立方，1 吨。从 20 m 高自由落体。
            var box = new Box(2f, 2f, 2f);
            TypedIndex boxShape = simulation.Shapes.Add(box);
            BodyInertia inertia = box.ComputeInertia(1000f);

            BodyHandle body = simulation.Bodies.Add(
                BodyDescription.CreateDynamic(
                    new Vector3(0f, 5f, 0f),
                    inertia,
                    boxShape,
                    new BodyActivityDescription(0.01f)));

            for (int step = 0; step < 300; step++)
                simulation.Timestep(1f / 60f);

            BodyReference reference = simulation.Bodies.GetBodyReference(body);

            // 静止后中心高度应当≈1 m（半高）。低于 0.8 说明陷进地面，
            // 高于 1.3 说明还在弹。
            Assert.InRange(reference.Pose.Position.Y, 0.8f, 1.3f);

            // 落定后水平速度与垂直速度都应接近 0。
            Assert.InRange(reference.Velocity.Linear.Length(), 0f, 0.5f);
        }
        finally
        {
            simulation.Dispose();
            pool.Clear();
        }
    }

    private struct NarrowPhaseCallbacks : INarrowPhaseCallbacks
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
            // 推测接触范围必须显式给出：留 0 时高速物体会直接穿过薄面。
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
            // 摩擦 0.9：接近干土/沙地，落地后不会自己滑走。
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

    private struct PoseIntegratorCallbacks : IPoseIntegratorCallbacks
    {
        private readonly Vector3 _gravity;

        public PoseIntegratorCallbacks(Vector3 gravity)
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
