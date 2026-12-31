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

    /// <summary>RCS 开关（保留给未来带 RCS 喷口的零件；当前载具 RcsTorque=0，开关无效果）。</summary>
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
///   Target         船头朝向目标（世界坐标里从本船指向目标的方向）
///   AntiTarget     船头背向目标（目标方向的反向）
///
/// Hold / 六个方向模式 / Target / AntiTarget 都是让船头（体 +Y）对准目标，差别在目标怎么来：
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
    Target,
    AntiTarget,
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
/// 早期模型让轮子按动量预算饱和（需要 RCS 卸载）。但当前零件目录没有 RCS 喷口、
/// 发动机也不摆动，轮子是唯一姿控执行器；如果保留饱和，载具只要有一点推力偏心
/// （例如 18 件四助推 craft 的推力中心差 2 cm ≈ 5.8 kN·m），SAS 持续抵消外部力矩
/// 十几秒就会把轮子撑满，随后无故失控翻滚——玩家看到的就是"不明原因的滚转"。
/// 因此现在轮子只保留力矩上限、不再随累计动量衰减；<see cref="Momentum" /> 仅作诊断记录。
/// </summary>
public struct ReactionWheelState
{
    /// <summary>轮子累计吸收的角动量（体坐标系，N·m·s；诊断用，不影响可用力矩）。</summary>
    public Double3 Momentum;

    /// <summary>当前可用的力矩（N·m）：只要电机上限 > 0 就恒定给出，不再随动量衰减。</summary>
    public readonly double AvailableTorque(double maxTorque, double maxMomentum, int axis)
    {
        _ = maxMomentum;
        _ = axis;
        return maxTorque > 0.0 ? maxTorque : 0.0;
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
/// 姿态控制器的执行器能力。
///
/// 旧版只把"角度误差 → 期望角加速度"的 PD 输出交给 Vessel 硬限幅，
/// 但本船横轴惯量约 2.2e4 kg·m²、反作用轮 4000 N·m·s 预算在满力矩下 0.8 s 就饱和、
/// 之后只剩 RCS 2000 N·m（约 0.09 rad/s²）。按 1.6/2.4 的 PD 算，90° 机动会冲到
/// 0.46 rad/s，而 0.09 rad/s² 刹停它要 66°，于是明显超调。
///
/// 所以控制器需要知道"这时到底能刹多快"，把转动做成：
///   目标角速度 = min(角度增益限速, 制动距离曲线 sqrt(2·a_brake·θ), 巡航上限, 轮子动量预算)
///   力矩 = 惯量 · RateGain · (目标角速度 − 当前角速度)
/// 制动曲线用**最坏情况下仍有保证**的减速度：
///   · RCS 开着 → 只按 RCS 的力矩算（轮子饱和时它仍然在）；
///   · RCS 关着 → 按轮子一半力矩算，同时把角速度上限压到轮子一半动量预算内，
///     否则冲过饱和点后轮子双向都没力矩，再也刹不住。
/// 这样制动段不会超调；小角度时曲线退化为线性，仍是临界阻尼。
/// </summary>
public readonly struct AttitudeAuthority
{
    /// <summary>每轴保证可用于减速的角加速度（rad/s²，体轴 X/Y/Z）。</summary>
    public readonly Double3 BrakeAcceleration;

    /// <summary>每轴允许的角速度上限（rad/s）；正无穷表示只受巡航/制动曲线约束。</summary>
    public readonly Double3 RateCap;

    public AttitudeAuthority(Double3 brakeAcceleration, Double3 rateCap)
    {
        BrakeAcceleration = brakeAcceleration;
        RateCap = rateCap;
    }

    /// <summary>在没有执行器信息时的保守默认：按 0.1 rad/s² 减速度、0.5 rad/s 上限。</summary>
    public static AttitudeAuthority Conservative => new(
        new Double3(0.1, 0.1, 0.1),
        new Double3(0.5, 0.5, 0.5));

    public static AttitudeAuthority From(
        Double3 wheelAvailable,
        Double3 rcsAvailable,
        double wheelMaxTorque,
        double wheelMomentumCapacity,
        in InertiaTensor inertia,
        bool rcsEnabled)
    {
        Double3 inertiaAxis = inertia.AxisMoments;
        bool useRcs = rcsEnabled && rcsAvailable.LengthSquared > 1e-12;

        if (useRcs)
        {
            // 轮子动量预算很小，大机动中途必然饱和；只有 RCS 力矩全程可用。
            var brake = new Double3(
                rcsAvailable.X / inertiaAxis.X,
                rcsAvailable.Y / inertiaAxis.Y,
                rcsAvailable.Z / inertiaAxis.Z);
            var infinite = new Double3(
                double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
            return new AttitudeAuthority(brake, infinite);
        }

        // 无 RCS（当前零件没有 RCS）：轮子是唯一执行器，且不再饱和（见 ReactionWheelState）。
        // 可用力矩恒为 wheelMaxTorque，所以制动能力按满力矩算、角速度只受 MaxRate 限制。
        // 旧版用动量预算限速 / 半力矩制动；载具只要有一点推力偏心，持续反力矩就会
        // 让轮子达到动量上限，表现为 SAS 开一会儿后突然滚转/乱动。
        _ = wheelMomentumCapacity;
        double brakeTorque = wheelMaxTorque;
        var wheelBrake = new Double3(
            brakeTorque / inertiaAxis.X,
            brakeTorque / inertiaAxis.Y,
            brakeTorque / inertiaAxis.Z);
        return new AttitudeAuthority(wheelBrake, new Double3(
            double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity));
    }
}

/// <summary>
/// 姿态控制器。把手动输入或"保持/跟踪"目标，变成三轴力矩需求。
///
/// 用串级 P/P（角度误差 → 目标角速度 → 角加速度）而不是直接 PD：
/// 直接 PD 在力矩限幅下等效增益随饱和点漂移，大角度机动会冲过头；
/// 串级形式可以显式塞进制动距离曲线。不要积分项——执行器饱和时积分会累积成
/// 巨大的"欠账"，松手后飞船会突然猛转（KSA 的做法是彻底不要积分）。
/// </summary>
public static class AttitudeController
{
    /// <summary>角度误差 → 目标角速度的比例（1/s）。小角度时 ω_des = AngleGain·θ。</summary>
    public const double AngleGain = 1.6;

    /// <summary>角速度跟踪带宽（1/s）。取 4·AngleGain 时小角度闭环为临界阻尼。</summary>
    public const double RateGain = 4.0 * AngleGain;

    /// <summary>巡航角速度上限（rad/s）：再大的机动也不超过它。</summary>
    public const double MaxRate = 0.9;

    /// <summary>制动距离曲线余量：按"理论制动距离的 70%"限速，留给离散采样和跟踪滞后。</summary>
    public const double BrakeMargin = 0.70;

    /// <summary>角度死区（rad）：指向误差小于它且角速度也进入速率死区时才停机。</summary>
    public const double Deadband = 0.004;

    /// <summary>
    /// 角速度死区（rad/s）。不能沿用角度死区 0.004：那是 0.23°/s，SAS 会把低于它的
    /// 残余滚转/偏航当成"已停稳"而不再阻尼，大惯量自制载具上表现为匀速慢滚。
    /// </summary>
    public const double RateDeadband = 2.0e-4;

    /// <summary>
    /// 按误差方向生成期望角速度：角度大时限速在制动曲线内，接近目标时退化为线性。
    /// 逐轴处理（X/Y/Z 用各自的制动加速度与动量上限），因为横轴惯量是纵轴的好几倍。
    /// </summary>
    private static Double3 ShapeDesiredRate(in Double3 errorBody, in AttitudeAuthority authority)
    {
        return new Double3(
            ShapeAxis(errorBody.X, authority.BrakeAcceleration.X, authority.RateCap.X),
            ShapeAxis(errorBody.Y, authority.BrakeAcceleration.Y, authority.RateCap.Y),
            ShapeAxis(errorBody.Z, authority.BrakeAcceleration.Z, authority.RateCap.Z));
    }

    private static double ShapeAxis(double error, double brakeAcceleration, double rateCap)
    {
        double magnitude = Math.Abs(error);
        if (magnitude < 1e-12) return 0.0;

        double rate = AngleGain * magnitude;
        if (brakeAcceleration > 0.0)
            rate = Math.Min(rate, Math.Sqrt(2.0 * brakeAcceleration * BrakeMargin * magnitude));
        else
            rate = 0.0;

        rate = Math.Min(rate, MaxRate);
        if (rateCap > 0.0)
            rate = Math.Min(rate, rateCap);

        return error < 0.0 ? -rate : rate;
    }

    /// <summary>
    /// 计算把飞船转到 <paramref name="targetDirection"/>（世界系）所需的体坐标力矩。
    ///
    /// 只控制推力轴（体 +Y）指向目标，滚转不参与——这是 KSP 里"指向顺行"的行为。
    /// </summary>
    public static Double3 TorqueToAlign(
        in AttitudeState attitude,
        in InertiaTensor inertia,
        Double3 targetDirection,
        in AttitudeAuthority authority)
    {
        Double3 target = targetDirection.Normalized;
        if (target.LengthSquared < 1e-12 || !inertia.IsPositive) return Double3.Zero;

        Double3 current = attitude.ThrustAxisWorld;
        Double3 cross = Double3.Cross(current, target);
        double sin = cross.Length;
        double cos = Math.Clamp(Double3.Dot(current, target), -1.0, 1.0);
        double angle = Math.Atan2(sin, cos);
        Double3 omega = attitude.AngularVelocity;

        // 死区只在"误差小且角速度也小"时生效，否则会放走残余角速度。
        if (angle < Deadband && omega.Length < RateDeadband) return Double3.Zero;

        Double3 axisBody;
        if (sin > 1e-9)
        {
            axisBody = attitude.ToBody(cross / sin);
        }
        else if (cos < 0.0)
        {
            // 正好反向（180°）时叉积为零、旋转轴欠定。旧实现会把误差轴算成零向量、
            // 完全不出力矩，卡死在反向姿态；这里任选一个垂直轴（体 X）转出去。
            axisBody = Double3.UnitX;
        }
        else
        {
            axisBody = Double3.Zero;
        }

        Double3 errorBody = axisBody * angle;
        Double3 desiredRate = ShapeDesiredRate(errorBody, authority);
        Double3 desiredAcceleration = (desiredRate - omega) * RateGain;
        return inertia.Apply(desiredAcceleration);
    }

    /// <summary>
    /// 把飞船的**完整姿态**（含滚转）锁到 <paramref name="targetOrientation"/>。
    /// 稳定模式（Hold）用：松手时把目标记成当前姿态，控制器会把残余角速度刹住并拉回该姿态。
    /// 误差四元数用 当前⁻¹·目标，旋转向量自然落在体坐标系（右乘是局部旋转）。
    /// </summary>
    public static Double3 TorqueToHoldOrientation(
        in AttitudeState attitude,
        in InertiaTensor inertia,
        Quat targetOrientation,
        in AttitudeAuthority authority)
    {
        if (!inertia.IsPositive) return Double3.Zero;

        Double3 errorBody = (attitude.Orientation.Conjugate * targetOrientation.Normalized)
            .ToRotationVector();
        Double3 omega = attitude.AngularVelocity;

        if (errorBody.Length < Deadband && omega.Length < RateDeadband)
            return Double3.Zero;

        Double3 desiredRate = ShapeDesiredRate(errorBody, authority);
        Double3 desiredAcceleration = (desiredRate - omega) * RateGain;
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
