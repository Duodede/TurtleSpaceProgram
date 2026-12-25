using TSP.Core.Numerics;

namespace TSP.Core.Physics;

/// <summary>
/// 每 tick 的合力/合力矩累积器。
///
/// 所有力源（重力、推力、姿控、未来的气动力）只写这里，不直接改刚体速度；
/// 积分器或 Bepu 桥接器统一消费净力与绕质心的净力矩。
/// 力矩使用世界系（相对当前天体惯性系），轴转换由调用方或 <see cref="BodyTorque"/> 完成。
/// </summary>
public struct ForceAccumulator
{
    /// <summary>世界系净力（N）。</summary>
    public Double3 Force;

    /// <summary>世界系绕参考点（通常是质心）净力矩（N·m）。</summary>
    public Double3 Torque;

    public void Clear()
    {
        Force = Double3.Zero;
        Torque = Double3.Zero;
    }

    /// <summary>在质心施加一个力（不产生力矩）。</summary>
    public void AddForce(in Double3 force)
    {
        Force += force;
    }

    /// <summary>在世界坐标点 <paramref name="worldPoint"/> 施加力，产生绕 <paramref name="centerOfMassWorld"/> 的力矩。</summary>
    public void AddForceAt(in Double3 worldPoint, in Double3 centerOfMassWorld, in Double3 force)
    {
        Force += force;
        Torque += Double3.Cross(worldPoint - centerOfMassWorld, force);
    }

    /// <summary>施加纯力偶（N·m，世界系）。</summary>
    public void AddTorque(in Double3 torque)
    {
        Torque += torque;
    }

    /// <summary>把世界系力矩转到体坐标系。</summary>
    public readonly Double3 BodyTorque(in Quat orientation) =>
        orientation.Conjugate.Rotate(Torque);

    public readonly Double3 BodyForce(in Quat orientation) =>
        orientation.Conjugate.Rotate(Force);

    public readonly bool IsZero => Force.LengthSquared < 1e-24 && Torque.LengthSquared < 1e-24;
}
