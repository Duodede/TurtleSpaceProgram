using System;
using TSP.Core.Numerics;

namespace TSP.Core.Vessels;

/// <summary>
/// 手动控制输入。所有轴取 [-1, 1]，与 KSP 的"控制输入"语义一致。
///
/// 刻意**不使用按键码**：这是 Core 层的约定——输入是语义量，
/// 键鼠、手柄、触摸屏各自映射到这里。以后加触屏或手柄，Core 一行不用改。
///
/// 轴映射（体坐标系：+Y = 前 / 推力轴，+X = 右，+Z = 背；右手系 X×Y=Z）：
///   Pitch 绕 X（正 = 抬头：船头朝背部 +Z 转；S 键；W 键低头 = 负 Pitch）
///   Yaw   绕 Z（正 = 左偏：船头朝 −X 转；A 键；D 键右偏 = 负 Yaw）
///   Roll  绕 Y（正 = 从尾部朝前看顺时针，ω 沿 +Y；E 键；Q 键 = 负 Roll）
/// 发射台上的姿态与 KSP 一致：前 +Y 朝上（当地天顶）、右 +X 朝东、背 +Z 朝南。
/// </summary>
public struct ControlInput
{
    public double Pitch;
    public double Yaw;
    public double Roll;

    /// <summary>油门 [0, 1]。</summary>
    public double Throttle;

    /// <summary>RCS 是否开启。关掉之后只剩反作用轮与发动机矢量。</summary>
    public bool RcsEnabled;

    public static ControlInput Neutral => new() { RcsEnabled = true };

    /// <summary>把三轴输入夹到 [-1, 1]。手抖或自动驾驶超调时靠它兜底。</summary>
    public void Clamp()
    {
        Pitch = Math.Clamp(Pitch, -1.0, 1.0);
        Yaw = Math.Clamp(Yaw, -1.0, 1.0);
        Roll = Math.Clamp(Roll, -1.0, 1.0);
        Throttle = Math.Clamp(Throttle, 0.0, 1.0);
    }

    public bool IsNeutral =>
        Math.Abs(Pitch) < 1e-6 && Math.Abs(Yaw) < 1e-6 && Math.Abs(Roll) < 1e-6;
}

/// <summary>
/// 姿态辅助（SAS）模式。对应 KSP 的 SAS：
///   Manual         无 SAS：只有手动输入出力矩，松手不再发力（角速度靠惯性保持）
///   Hold           稳定模式：保持完整姿态；按住方向键时跟着转，松开就停在松手处并刹住
///   TrackDirection 跟踪一个外部给定的世界方向（节点点火自动对准用）
///   Prograde       船头对准速度正向
///   Retrograde     船头对准速度反向
///   Normal         船头对准轨道法向正向（r × v）
///   AntiNormal     船头对准轨道法向反向
///   RadialOut      **轨道径向**向外（Prograde × Normal，不是地面上下）
///   RadialIn       **轨道径向**向内（−Prograde × Normal）
///
/// Hold / 六个方向模式都是让船头（体 +Y）对准目标，差别在目标怎么来：
///   · Hold 的目标是进入/松手那一刻的完整姿态，三轴（含滚转）都锁；
///   · 方向模式的目标每步按当前状态（位置/速度）重算，所以会跟着轨道转，
///     滚转不锁定，只靠 PD 的阻尼项刹住残余角速度。
/// </summary>
public enum SasMode
{
    Manual,
    Hold,
    TrackDirection,
    Prograde,
    Retrograde,
    Normal,
    AntiNormal,
    RadialOut,
    RadialIn,
}

/// <summary>
/// 发动机矢量（万向节）状态。
///
/// 三家的做法对比决定了这个模型：
///   - KSP 的 gimbalResponseSpeed 只是个"插值比例"，且实测和物理步长耦合，
///     调参手感很怪（官方论坛里作者自己都说不好用）；
///   - KSA 用的是**二阶响应 + 速率上限**，并且用 LQR 选 TVC 增益——它是目前
///     唯一把"万向节滞后"当真实动力学处理的；
///   - JNO 用简化的固定速率偏转。
///
/// 这里取 KSA 的做法：临界阻尼二阶系统 + 速率上限。它有两个好处：
/// 参数都有物理意义（响应带宽、最大偏转角速度），而且不会像一阶插值那样
/// 在低帧率下改变行为。
/// </summary>
public struct GimbalState
{
    /// <summary>当前偏转（rad），体坐标系 XZ 平面内的两个分量。</summary>
    public Double3 Deflection;

    /// <summary>偏转角速度（rad/s）。</summary>
    public Double3 Rate;

    public static GimbalState Rest => new() { Deflection = Double3.Zero, Rate = Double3.Zero };

    /// <summary>
    /// 朝目标偏转走一步。<paramref name="response"/> 是二阶系统的自然频率（rad/s），
    /// 越高越"跟手"；<paramref name="slewRate"/> 是最大偏转角速度（rad/s）。
    /// </summary>
    public void Step(
        Double3 target,
        double range,
        double response,
        double slewRate,
        double dt)
    {
        if (dt <= 0.0 || range <= 0.0) return;

        // 目标限幅：矢量偏转的合成角不得超过最大摆角
        double magnitude = target.Length;
        if (magnitude > range) target *= range / magnitude;

        const double damping = 0.9;   // 略欠阻尼：响应快一点，超调很小
        double omega = Math.Max(response, 1e-3);

        Double3 acceleration = (target - Deflection) * (omega * omega) - Rate * (2.0 * damping * omega);
        Rate += acceleration * dt;

        // 速率上限：真实作动器有最大角速度，这一条决定了"急转弯时矢量跟不跟得上"
        double rateMagnitude = Rate.Length;
        double maxRate = Math.Max(slewRate, 1e-6);
        if (rateMagnitude > maxRate) Rate *= maxRate / rateMagnitude;

        Deflection += Rate * dt;

        double deflectionMagnitude = Deflection.Length;
        if (deflectionMagnitude > range)
        {
            // 撞到机械限位：位置夹住，速度归零（否则会卡在限位上抖动）
            Deflection *= range / deflectionMagnitude;
            Rate = Double3.Zero;
        }
    }

    /// <summary>推力方向（体坐标系的单位向量）。小角度下就是 +Y 加两个横向分量。</summary>
    public readonly Double3 ThrustDirection => (Double3.UnitY + Deflection).Normalized;
}

/// <summary>
/// 反作用轮状态。
///
/// 与 RCS 的本质区别：**它不消耗推进剂，靠动量交换产生力矩**，
/// 所以有"饱和"——轮子转速到上限后就没有力矩了，必须用 RCS 卸载。
/// KSP 原版不建模饱和（轮子无限用），这也是"KSP 的姿控太强"的原因之一；
/// 我们建模它，因为它是真实航天器最重要的约束之一，而且它给玩家一个
/// 明确的决策：什么时候该用 RCS 卸动量。
/// </summary>
public struct ReactionWheelState
{
    /// <summary>轮子积累的角动量（体坐标系，N·m·s）。</summary>
    public Double3 Momentum;

    /// <summary>
    /// 当前可用的力矩（N·m）：随着动量接近上限线性衰减到 0。
    /// 这是简化处理——真实反作用轮的饱和曲线取决于电机与轮速，
    /// 但"接近饱和时力矩下降"这个定性行为是对的。
    /// </summary>
    public readonly double AvailableTorque(double maxTorque, double maxMomentum, int axis)
    {
        if (maxTorque <= 0.0) return 0.0;
        if (maxMomentum <= 0.0) return maxTorque;

        double used = Math.Abs(Component(Momentum, axis)) / maxMomentum;
        return maxTorque * Math.Clamp(1.0 - used, 0.0, 1.0);
    }

    /// <summary>轮子对船体施加力矩 τ 时，轮子自身动量反向积累。</summary>
    public void Spin(Double3 bodyTorque, double dt) => Momentum -= bodyTorque * dt;

    public static double Component(Double3 v, int axis) => axis switch
    {
        0 => v.X,
        1 => v.Y,
        _ => v.Z,
    };
}

/// <summary>
/// 姿态控制器。把手动输入或"保持/跟踪"目标，变成三轴力矩需求。
///
/// 用 PD 而不是 PID：积分项在姿态控制里几乎总是帮倒忙——一旦执行器饱和
/// （反作用轮到顶、RCS 推进剂耗尽），积分项会累积成巨大的"欠账"，
/// 松手后飞船会突然猛转。KSA 的做法更彻底：解析开关曲线（bang-bang），
/// 死区 + 速率限制，完全不要积分。我们先用 PD + 死区，够用且好调。
/// </summary>
public static class AttitudeController
{
    /// <summary>比例增益（1/s²）。乘以角度误差得到角加速度量级。</summary>
    public const double ProportionalGain = 1.6;

    /// <summary>微分增益（1/s）。负责把角速度刹住，避免绕着目标来回摆。</summary>
    public const double DerivativeGain = 2.4;

    /// <summary>死区（rad）：误差小于它就不再修正，否则推进剂会被无意义的抖动烧光。</summary>
    public const double Deadband = 0.004;

    /// <summary>
    /// 计算把飞船转到 <paramref name="targetDirection"/>（世界系）所需的体坐标力矩。
    ///
    /// 只控制推力轴（体 +Y）指向目标，滚转不参与——这是 KSP 里"指向顺行"的行为。
    /// 需要控制滚转时（对接、着陆）会另外给一个滚转目标。
    /// </summary>
    public static Double3 TorqueToAlign(
        in AttitudeState attitude,
        in InertiaTensor inertia,
        Double3 targetDirection)
    {
        Double3 target = targetDirection.Normalized;
        if (target.LengthSquared < 1e-12 || !inertia.IsPositive) return Double3.Zero;

        Double3 current = attitude.ThrustAxisWorld;

        // 误差轴 = current × target（世界系），角度 = 夹角；再转回体坐标
        Double3 axisWorld = Double3.Cross(current, target);
        double sin = axisWorld.Length;
        double cos = Math.Clamp(Double3.Dot(current, target), -1.0, 1.0);
        double angle = Math.Atan2(sin, cos);

        // 死区只用来压掉"完全静止"时的噪声；角速度还很大时必须继续阻尼，
        // 否则松手时目标刚好等于当前指向（角度误差≈0）会直接返回零力矩——
        // 船带着残余角速度一直转下去，看起来就像 SAS 没刹住。
        if (angle < Deadband && attitude.AngularVelocity.Length < Deadband) return Double3.Zero;

        Double3 axisBody = sin > 1e-12
            ? attitude.ToBody(axisWorld / sin)
            : Double3.Zero;

        // PD：α = kp·θ − kd·ω，再乘惯量换成力矩
        Double3 desiredAcceleration = axisBody * (ProportionalGain * angle)
                                     - attitude.AngularVelocity * DerivativeGain;

        return inertia.Apply(desiredAcceleration);
    }

    /// <summary>
    /// 把飞船的**完整姿态**（含滚转）锁到 <paramref name="targetOrientation"/>。
    /// 稳定模式（Hold）用：松手时把目标记成当前姿态，PD 会把残余角速度刹住并拉回该姿态。
    ///
    /// 误差四元数用 当前⁻¹·目标，旋转向量自然落在体坐标系（右乘是局部旋转），
    /// 直接乘增益再经惯量张量换成体轴力矩。
    /// </summary>
    public static Double3 TorqueToHoldOrientation(
        in AttitudeState attitude,
        in InertiaTensor inertia,
        Quat targetOrientation)
    {
        if (!inertia.IsPositive) return Double3.Zero;

        Double3 errorBody = (attitude.Orientation.Conjugate * targetOrientation.Normalized)
            .ToRotationVector();
        Double3 omega = attitude.AngularVelocity;

        if (errorBody.Length < Deadband && omega.Length < Deadband)
            return Double3.Zero;

        Double3 desiredAcceleration = errorBody * ProportionalGain - omega * DerivativeGain;
        return inertia.Apply(desiredAcceleration);
    }

    /// <summary>把三轴手动输入换成力矩需求（按各轴可用力矩缩放）。</summary>
    public static Double3 ManualTorque(in ControlInput input, Double3 authorityPerAxis)
    {
        Double3 demand = new(input.Pitch, input.Roll, input.Yaw);
        return new Double3(
            demand.X * authorityPerAxis.X,
            demand.Y * authorityPerAxis.Y,
            demand.Z * authorityPerAxis.Z);
    }

    /// <summary>按轴限幅。</summary>
    public static Double3 ClampPerAxis(Double3 value, Double3 limit) => new(
        Math.Clamp(value.X, -limit.X, limit.X),
        Math.Clamp(value.Y, -limit.Y, limit.Y),
        Math.Clamp(value.Z, -limit.Z, limit.Z));
}
