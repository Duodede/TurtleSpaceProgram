using System;
using TSP.Core.Numerics;
using TSP.Core.World;

namespace TSP.Core.Vessels;

/// <summary>
/// 飞船的姿态状态：朝向 + 角速度。
///
/// 体轴约定（与 KSP 发射台一致）：+Y = 前（船头 / 推力轴），+X = 右，+Z = 背；
/// 右手系 X×Y=Z。发射台上：+Y 朝上（当地天顶）、+X 朝东、+Z 朝南（见 <see cref="LocalFrame" />）。
///
/// 两个约定，写错任何一个都会让姿态"越转越歪"：
///
///   1. **Orientation 是「体 → 父系」的旋转**（父系 = 当前天体的惯性系）。
///      要拿体轴在世界里的方向：<c>Orientation.Rotate(bodyAxis)</c>。
///   2. **AngularVelocity 表达在体坐标系里**（不是世界系）。
///      这是刚体动力学的标准做法：惯量张量在体坐标系下是常数，
///      欧拉方程才能写成 I·ω̇ + ω×(I·ω) = τ。
///      如果存世界系角速度，每步都要把惯量张量转来转去，误差会累积。
/// </summary>
public struct AttitudeState
{
    /// <summary>体 → 父系的旋转。</summary>
    public Quat Orientation;

    /// <summary>角速度，体坐标系（rad/s）。</summary>
    public Double3 AngularVelocity;

    public static AttitudeState Identity => new()
    {
        Orientation = Quat.Identity,
        AngularVelocity = Double3.Zero,
    };

    /// <summary>构造一个让体 +Y（推力轴）指向 <paramref name="worldDirection"/> 的姿态。</summary>
    public static AttitudeState PointingAlong(Double3 worldDirection, Double3? rollReference = null)
    {
        Double3 forward = worldDirection.Normalized;
        if (forward.LengthSquared < 1e-12) return Identity;

        // 最短旋转把体 +Y 转到目标方向
        Quat orientation = Quat.FromToRotation(Double3.UnitY, forward);

        if (rollReference is { } reference && reference.LengthSquared > 1e-12)
        {
            // 把世界参考方向投到垂直于 forward 的平面，再算当前滚转角并补偿掉。
            // 不做这一步的话，绕推力轴的滚转角是任意的——对接和着陆都要求它确定。
            Double3 target = (reference - forward * Double3.Dot(reference, forward)).Normalized;
            if (target.LengthSquared > 1e-12)
            {
                Double3 current = orientation.Rotate(Double3.UnitX);
                Double3 projected = (current - forward * Double3.Dot(current, forward)).Normalized;
                if (projected.LengthSquared > 1e-12)
                {
                    double signed = Math.Atan2(
                        Double3.Dot(Double3.Cross(projected, target), forward),
                        Double3.Dot(projected, target));

                    orientation = (Quat.FromAxisAngle(forward, signed) * orientation).Normalized;
                }
            }
        }

        return new AttitudeState { Orientation = orientation, AngularVelocity = Double3.Zero };
    }

    /// <summary>体轴 → 父系方向。</summary>
    public readonly Double3 ToWorld(Double3 bodyDirection) => Orientation.Rotate(bodyDirection);

    /// <summary>父系方向 → 体轴。</summary>
    public readonly Double3 ToBody(Double3 worldDirection) =>
        Orientation.Conjugate.Rotate(worldDirection);

    /// <summary>推力轴（体 +Y）在世界里的方向。</summary>
    public readonly Double3 ThrustAxisWorld => ToWorld(Double3.UnitY);

    /// <summary>
    /// 积分一步。半隐式：先用当前力矩更新角速度，再用新角速度更新姿态。
    ///
    /// 角速度用欧拉方程（体坐标系）：
    ///     I·ω̇ + ω × (I·ω) = τ
    /// 最后一项是陀螺项，不能省——绕横轴高速旋转时它会让自转轴缓慢进动，
    /// 这正是"火箭滚转时突然开始偏航"的来源。少了它，大姿态机动会失真。
    ///
    /// 姿态用**指数映射**而不是线性近似（q += ½ωq·dt）：
    /// 后者在 ω·dt 较大时会缩放四元数、并引入与真实旋转不同的路径，
    /// 每帧归一化也补不回来。指数映射对任意 ω·dt 都是精确的。
    /// </summary>
    public void Integrate(Double3 torqueBody, in InertiaTensor inertia, double dt)
    {
        if (dt <= 0.0 || !inertia.IsPositive) return;

        Double3 omega = AngularVelocity;
        Double3 angularMomentum = inertia.Apply(omega);
        Double3 gyroscopic = Double3.Cross(omega, angularMomentum);

        Double3 angularAcceleration = inertia.InverseApply(torqueBody - gyroscopic);
        omega += angularAcceleration * dt;

        AngularVelocity = omega;
        Orientation = (Orientation * Quat.FromRotationVector(omega * dt)).Normalized;
    }

    /// <summary>转动动能 ½ωᵀIω（J）。用于验证积分器有没有凭空造能量。</summary>
    public readonly double RotationalKineticEnergy(in InertiaTensor inertia)
    {
        Double3 momentum = inertia.Apply(AngularVelocity);
        return 0.5 * Double3.Dot(AngularVelocity, momentum);
    }

    /// <summary>角动量 I·ω（体坐标系，N·m·s）。</summary>
    public readonly Double3 AngularMomentum(in InertiaTensor inertia) => inertia.Apply(AngularVelocity);

    public override readonly string ToString() =>
        $"attitude ω=({AngularVelocity.X:F4}, {AngularVelocity.Y:F4}, {AngularVelocity.Z:F4}) rad/s";
}
