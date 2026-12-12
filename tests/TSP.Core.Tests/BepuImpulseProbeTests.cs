using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;
using BepuUtilities.Memory;

namespace TSP.Core.Tests;

/// <summary>
/// 隔离实验：一个已经静止在地面上的刚体，手动给一个向上的速度，它到底会不会飞起来。
///
/// 这决定了接入层"推力无效"的锅该谁背：
///   · 这里能飞 → Bepu 正常，问题在 BepuContactWorld 的网格/法线/引用写法；
///   · 这里也不飞 → 是我的调用方式有系统性问题（接触把速度投影掉了）。
/// </summary>
public sealed class BepuImpulseProbeTests
{
    [Fact]
    public void RestingBody_ShouldLiftOff_WhenGivenUpwardVelocity()
    {
        var pool = new BufferPool();
        var simulation = Simulation.Create(
            pool,
            new ProbeCallbacks(),
            new ProbeGravity(),
            new SolveDescription(velocityIterationCount: 12, substepCount: 2));

        try
        {
            var ground = new Box(200f, 1f, 200f);
            TypedIndex groundShape = simulation.Shapes.Add(ground);
            simulation.Statics.Add(new StaticDescription(new Vector3(0f, -0.5f, 0f), groundShape));

            var box = new Box(2f, 2f, 2f);
            TypedIndex boxShape = simulation.Shapes.Add(box);
            BodyInertia inertia = box.ComputeInertia(3500f);

            BodyHandle body = simulation.Bodies.Add(
                BodyDescription.CreateDynamic(
                    new Vector3(0f, 3f, 0f),
                    inertia,
                    boxShape,
                    new BodyActivityDescription(0f)));

            for (int step = 0; step < 300; step++)
                simulation.Timestep(1f / 60f);

            BodyReference settled = simulation.Bodies.GetBodyReference(body);
            float restingY = settled.Pose.Position.Y;
            float restingSpeed = settled.Velocity.Linear.Length();

            Assert.InRange(restingY, 0.9f, 1.2f);
            Assert.InRange(restingSpeed, 0f, 0.05f);

            // 直接写速度（ref 绑定），这是接入层用的同一种写法。
            ref BodyVelocity velocity = ref settled.Velocity;
            velocity.Linear = new Vector3(0f, 8f, 0f);

            for (int step = 0; step < 60; step++)
                simulation.Timestep(1f / 60f);

            BodyReference after = simulation.Bodies.GetBodyReference(body);

            Assert.True(after.Pose.Position.Y > restingY + 2f,
                $"给 8 m/s 向上速度后 1 秒应至少上升 2 m；实际 {after.Pose.Position.Y - restingY:F2} m");
        }
        finally
        {
            simulation.Dispose();
            pool.Clear();
        }
    }

    private struct ProbeCallbacks : INarrowPhaseCallbacks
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

    private struct ProbeGravity : IPoseIntegratorCallbacks
    {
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
            velocity.Linear += Vector3Wide.Broadcast(new Vector3(0f, -9.8f, 0f)) * dt;
        }

        public void Dispose()
        {
        }
    }
}
