using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Parts;

namespace TSP.Core.Physics;

/// <summary>模拟域。决定由谁推进时间、启用哪些力源。</summary>
public enum PhysicsRegime
{
    /// <summary>解析开普勒滑行（无外力/大气可忽略）。</summary>
    OnRails,

    /// <summary>固定 tick 的局部自由飞行：重力 + 推力 + 气动力（双精度积分）。</summary>
    LocalFlight,

    /// <summary>固定 tick 的接触气泡：Bepu 解接触并积分刚体。</summary>
    LocalContact,
}

/// <summary>气动模型求值上下文。</summary>
public readonly struct AeroContext
{
    public readonly AirData Air;
    public readonly MassProperties MassProperties;
    public readonly VehicleGeometry Geometry;
    public readonly Quat Orientation;
    public readonly double Time;
    public readonly double Dt;

    /// <summary>船体坐标系角速度（rad/s，用于气动阻尼）。</summary>
    public readonly Double3 AngularVelocityBody;

    /// <summary>当前发动机推力比例 0..1；用于底部阻力的喷流遮蔽修正。</summary>
    public readonly double ThrustFraction;

    public AeroContext(in AirData air, in MassProperties massProperties, VehicleGeometry geometry,
        in Quat orientation, double time, double dt)
        : this(air, massProperties, geometry, orientation, time, dt, Double3.Zero, 0.0)
    {
    }

    public AeroContext(in AirData air, in MassProperties massProperties, VehicleGeometry geometry,
        in Quat orientation, double time, double dt,
        in Double3 angularVelocityBody, double thrustFraction)
    {
        Air = air;
        MassProperties = massProperties;
        Geometry = geometry;
        Orientation = orientation;
        Time = time;
        Dt = dt;
        AngularVelocityBody = angularVelocityBody;
        ThrustFraction = thrustFraction;
    }

    public bool InAtmosphere => Air.Valid && Air.Density > 1e-12;
}

/// <summary>
/// 气动力模型接口。后续的空气动力学只需实现它并注入 <see cref="TSP.Core.Vessels.Vessel.Aerodynamics"/>，
/// 不需要改时间步、积分器或碰撞。
/// </summary>
public interface IAerodynamicModel
{
    /// <summary>
    /// 把一个物理 tick 的气动力/力矩累加到 <paramref name="forces"/>。
    /// 实现必须无分配，且同输入同输出（确定性）。
    /// </summary>
    void Accumulate(in AeroContext context, ref ForceAccumulator forces);
}

/// <summary>默认气动模型：真空/未启用时零力。</summary>
public sealed class NoAerodynamics : IAerodynamicModel
{
    public static readonly NoAerodynamics Instance = new();

    public void Accumulate(in AeroContext context, ref ForceAccumulator forces)
    {
    }
}

/// <summary>
/// 测试/调试用的常量气动力模型：在压心处施加与相对气流方向相反的阻力。
/// 用来验证受力通道、压心力矩与模拟域切换，不代表最终气动参数。
/// </summary>
public sealed class ConstantDragModel : IAerodynamicModel
{
    public ConstantDragModel(double dragCoefficient = 1.0)
    {
        if (dragCoefficient < 0.0) throw new ArgumentOutOfRangeException(nameof(dragCoefficient));
        DragCoefficient = dragCoefficient;
    }

    public double DragCoefficient { get; }

    public void Accumulate(in AeroContext context, ref ForceAccumulator forces)
    {
        if (!context.InAtmosphere) return;

        Double3 relative = context.Air.RelativeAirVelocity;
        double speed = relative.Length;
        if (speed < 1e-9) return;

        double area = context.Geometry.ReferenceArea;
        Double3 drag = -relative * (0.5 * context.Air.Density * speed * area * DragCoefficient);

        // 在压心处施加合力：压心相对当前湿质心沿船体 +Y 偏移，
        // 由此产生 r × F 的力矩（气动静稳定/失稳的接入点）。
        forces.AddForce(drag);
        double arm = context.Geometry.CenterOfPressureHeight - context.MassProperties.CenterOfMassHeight;
        Double3 offsetBody = new(0.0, arm, 0.0);
        Double3 offsetWorld = context.Orientation.Rotate(offsetBody);
        forces.AddTorque(Double3.Cross(offsetWorld, drag));
    }
}

/// <summary>
/// 依据火箭外形求值的空气动力模型（FAR 风格的轴对称体速算）。
///
/// FAR（Ferram Aerospace Research）的核心是"按真实外形逐段积分压力/摩擦"：
/// 把船体切成沿轴向的若干站，每站知道当地半径、侧面积、当地横流速度，
/// 再合成升力、阻力与绕质心的力矩。这里在 TSP 的零件堆叠几何上做了同一路思想的
/// 简化实现（不体素化，直接使用零件的外形参数）：
///
///   1. <b>轴向阻力</b>（沿船体轴，阻碍前飞）：
///        表面摩擦（平板湍流/层流公式 + 压缩性修正，按湿表面积 / 参考面积折算）
///      + 迎风平面压差阻力（无头锥的平头/台阶）
///      + 底部阻力（发动机底面 + 贮箱/发动机直径突变形成的背风环面；点火时喷流遮蔽打折）
///      + 超声音爆/波阻（由头锥及前体表面斜率积分 sin³θ dA，乘马赫数 ramp）
///   2. <b>法向力/升力</b>（垂直船体轴，抵抗横流）：
///        细长体线性法向力：N = ½ ρ |v_axial| S C_Nα u_perp，
///          按各零件侧面积比例分布 → 压心落在侧面积形心；
///        横流阻力：每个零件按自身当地横流速度 u 施加 ½ ρ C_d,cross A_side u²，
///          同时把旋转带来的当地速度差算进去（俯仰/偏航气动阻尼）。
///   3. <b>滚转阻尼</b>：湿表面摩擦对绕轴角速度的阻力矩。
///
/// 分解为船体系"轴向 + 法向"，所以任意攻角（包括 90° 横飞）都连续：
/// 小攻角下法向力线性增长（≈ 2 q S sinα cosα），90° 时轴向阻力自然退化为 0、
/// 只剩横流阻力；力矩由每个零件与质心的力臂 r × F 给出（含压心稳定性）。
/// 参考：细长体理论与 FAR 的轴向/法向分解；不包含控制翼面（当前零件目录无翼面）。
/// </summary>
public sealed class ShapeAerodynamics : IAerodynamicModel
{
    /// <summary>无状态默认实例（模型只读入参，可多船共享）。</summary>
    public static readonly ShapeAerodynamics Instance = new();

    /// <summary>细长体法向力斜率 C_Nα（每弧度，以最大横截面为参考面积）。</summary>
    public double BodyLiftSlope { get; init; } = 2.0;

    /// <summary>横流阻力系数（圆柱类截面，按侧投影面积计）。</summary>
    public double CrossflowDragCoefficient { get; init; } = 1.1;

    /// <summary>底部/背风面的压差阻力系数（按底部投影面积计）。</summary>
    public double BaseDragCoefficient { get; init; } = 0.13;

    /// <summary>迎风平面（平头、台阶环面）的压差阻力系数。</summary>
    public double FlatFaceDragCoefficient { get; init; } = 0.90;

    /// <summary>超声速波阻整体缩放系数（1 = Newtonian 上限；轴对称尖头按有限马赫数折算，避免低空过阻）。</summary>
    public double WaveDragScale { get; init; } = 0.25;

    /// <summary>发动机工作时底部阻力最多被喷流遮蔽掉的比例（0..1）；尾焰填充底流区，开通比冲时可到 0.8。</summary>
    public double FiringBaseDragReduction { get; init; } = 0.8;

    /// <summary>
    /// 整体气动力/力矩缩放（手感调校，默认 0.06）。模型内部的系数、马赫修正、攻角分解都保持物理口径，
    /// 只有最后施加到船体上的合力与合力矩乘这个系数。用户反馈"空气像糖浆一样粘"（自由下坠维持很低的速度）：
    /// 0.06 约等于把等效空气密度降到 1/16.7，终端速度 ×4。默认满载火箭（3580 kg）海平面下落终端速度：
    /// 垂直 ~470 m/s、攻角 20° ~300、45° ~153、60° ~123、横躺 90° ~111 m/s
    /// （缩之前只有 ~220 / ~145 / ~70 / ~56 / ~38 m/s）；空箱（2080 kg）横躺 ~85 m/s。
    /// 5 km Ma1.2 满推力阻力 55 kN → ~3.3 kN，低空跨声速更轻松。不要单独改回 1.0（除非同时重调其余系数）。
    /// </summary>
    public double DragScale { get; init; } = 0.06;

    /// <summary>海平面参考动力黏度（kg/(m·s)，288 K 空气）。</summary>
    private const double ReferenceViscosity = 1.7894e-5;

    /// <summary>头锥/锥段波阻积分的子段数（卵形曲线需要细分）。</summary>
    private const int OgiveSlices = 12;

    public void Accumulate(in AeroContext context, ref ForceAccumulator forces)
    {
        if (!context.InAtmosphere) return;

        VehicleGeometry geometry = context.Geometry;
        if (geometry.ReferenceArea <= 0.0 || geometry.Parts.Count == 0) return;

        AirData air = context.Air;
        double rho = air.Density;
        Double3 relative = air.RelativeAirVelocity;
        double speed = relative.Length;
        if (speed < 1e-6) return;

        double area = geometry.ReferenceArea;
        double dynamicPressure = 0.5 * rho * speed * speed;
        double mach = air.Mach;

        // 相对气流速度转到船体系：+Y 为船头/推力轴。
        Double3 velocityBody = context.Orientation.Conjugate.Rotate(relative);
        double axialSpeed = velocityBody.Y;
        double absAxial = Math.Abs(axialSpeed);
        double cosAlpha = absAxial / speed;

        // ── 几何汇总（每 tick 现算，零件只有几个，零分配） ──
        double wettedArea = 0.0;
        double rollRadiusIntegral = 0.0;

        for (int i = 0; i < geometry.Parts.Count; i++)
        {
            PartGeometry part = geometry.Parts[i];
            double wet = WettedArea(part);
            wettedArea += wet;
            double averageRadius = 0.5 * (part.BottomDiameter + part.TopDiameter) * 0.5;
            rollRadiusIntegral += wet * averageRadius * averageRadius * averageRadius;
        }

        // 柱按 X/Z 轴线划分（VAB 里侧贴助推器各自成柱）：底部投影、迎风台阶与波阻都逐柱算，
        // 参考面积 = 各柱最大横截面之和，并排助推器不会再被当成单筒火箭。
        double baseArea = geometry.ReferenceArea;
        double engineBaseArea = EngineBaseArea(geometry);
        double stepBaseArea = Math.Max(baseArea - engineBaseArea, 0.0);
        double flatFaceArea = FrontalFaceArea(geometry);
        double waveIntegral = ForebodyWaveIntegral(geometry);

        // ── 轴向阻力系数（按最大横截面归一） ──
        double reynolds = rho * speed * Math.Max(geometry.Length, 1.0) / ReferenceViscosity;
        double cf = SkinFrictionCoefficient(reynolds, mach);
        double cdFriction = cf * (wettedArea / area);

        double firing = Math.Clamp(context.ThrustFraction, 0.0, 1.0);
        double baseMachFactor = 1.0 + (0.5 * SmoothStep(0.9, 1.8, mach));
        double exposedBase = (engineBaseArea * (1.0 - (FiringBaseDragReduction * firing))) + stepBaseArea;
        double cdBase = BaseDragCoefficient * baseMachFactor * (exposedBase / area);

        // 无头锥的平头/迎风台阶：高空/低马赫下也按平板压差阻力计。
        double cdFace = FlatFaceDragCoefficient * (flatFaceArea / area) * (axialSpeed >= 0.0 ? 1.0 : 1.2);

        // 超声速波阻：前体斜率积分 × 有限马赫折算（Newtonian 系数 2 在低超声速过于保守）× 跨声速 ramp。
        double cdWave = WaveDragScale * 2.0 * (waveIntegral / area) * SmoothStep(0.85, 1.25, mach);

        double cdAxial = cdFriction + cdBase + cdFace + cdWave;
        if (cdAxial < 0.0) cdAxial = 0.0;

        double forceX = 0.0;
        double forceY = 0.0;
        double forceZ = 0.0;
        double torqueX = 0.0;
        double torqueY = 0.0;
        double torqueZ = 0.0;

        if (absAxial > 1e-9 && cdAxial > 0.0)
        {
            double drag = dynamicPressure * area * cdAxial * cosAlpha;
            forceY = axialSpeed > 0.0 ? -drag : drag;
        }

        // ── 法向力：线性细长体 + 二次横流，按零件截面分布 ──
        double liftMachFactor = LiftSlopeMachFactor(mach);
        double linearCoefficient = 0.5 * rho * absAxial * area * BodyLiftSlope * liftMachFactor;
        // 0.5·ρ·|v_axial|·S·C_Nα 的单位是 N/(m/s)：乘当地法向速度得到力。
        Double3 angularVelocity = context.AngularVelocityBody;
        Double3 centerOfMass = context.MassProperties.CenterOfMassLocal;
        double crossflowCoefficient = 0.5 * rho * CrossflowDragCoefficient;

        // 线性细长体法向力按"柱"分：每根并排筒体的线性法向力 ∝ 自身最大横截面积
        // （细长体理论 N = q·S_ref·C_Nα·α，与筒长无关），柱内再按零件侧面积分布。
        // 旧实现按全船零件侧面积分布，长核心柱的线性法向力被放大，压心被拉向前方，
        // 导致带侧挂助推器的自制载具在跨声速被误判成静不稳定。
        foreach (int[] column in geometry.Columns)
        {
            if (column.Length == 0) continue;

            double columnSideArea = 0.0;
            double columnRadius = 0.0;
            for (int k = 0; k < column.Length; k++)
            {
                PartGeometry part = geometry.Parts[column[k]];
                columnSideArea += part.SideArea;
                columnRadius = Math.Max(columnRadius, Math.Max(part.BottomDiameter, part.TopDiameter) * 0.5);
            }

            double columnArea = Math.PI * columnRadius * columnRadius;
            double columnWeight = geometry.ReferenceArea > 1e-12
                ? columnArea / geometry.ReferenceArea
                : 1.0 / geometry.Columns.Count;
            if (columnWeight <= 0.0) continue;

            for (int k = 0; k < column.Length; k++)
            {
                PartGeometry part = geometry.Parts[column[k]];

                // 零件中心相对湿质心的完整三维力臂（侧贴部件 X/Z 非零）。
                var arm = new Double3(
                    part.OffsetX - centerOfMass.X,
                    part.CenterHeight - centerOfMass.Y,
                    part.OffsetZ - centerOfMass.Z);

                // 刚体旋转带来的当地速度差：u = v_rel + ω × r，取横向分量做横流。
                Double3 localVelocity = velocityBody + Double3.Cross(angularVelocity, arm);
                double localX = localVelocity.X;
                double localZ = localVelocity.Z;
                double localSpeed = Math.Sqrt((localX * localX) + (localZ * localZ));
                if (localSpeed < 1e-12) continue;

                double partWeight = columnSideArea > 1e-12
                    ? part.SideArea / columnSideArea
                    : 1.0 / column.Length;
                double weight = columnWeight * partWeight;
                double linear = linearCoefficient * weight;
                double quadratic = crossflowCoefficient * part.SideArea * localSpeed;
                double scale = -(linear + quadratic);

                double fx = scale * localX;
                double fz = scale * localZ;
                forceX += fx;
                forceZ += fz;

                // τ = r × F，F = (fx, 0, fz)。
                Double3 torque = Double3.Cross(arm, new Double3(fx, 0.0, fz));
                torqueX += torque.X;
                torqueY += torque.Y;
                torqueZ += torque.Z;
            }
        }

        // 滚转阻尼：湿表面摩擦对绕轴的角速度的阻力矩。
        double rollRate = angularVelocity.Y;
        if (Math.Abs(rollRate) > 1e-9 && rollRadiusIntegral > 0.0 && cf > 0.0)
        {
            torqueY -= 0.5 * rho * cf * rollRate * Math.Abs(rollRate) * rollRadiusIntegral;
        }

        double dragScale = DragScale;
        forces.AddForce(context.Orientation.Rotate(new Double3(forceX * dragScale, forceY * dragScale, forceZ * dragScale)));
        forces.AddTorque(context.Orientation.Rotate(new Double3(torqueX * dragScale, torqueY * dragScale, torqueZ * dragScale)));
    }

    /// <summary>零件表面在 0（底面）到 1（顶面）处的半径（m）。</summary>
    public static double RadiusAt(PartGeometry part, double t)
    {
        double rb = part.BottomDiameter * 0.5;
        double rt = part.TopDiameter * 0.5;
        if (t <= 0.0) return rb;
        if (t >= 1.0) return rt;

        switch (part.Shape)
        {
            case PartShape.Ogive:
            {
                if (rb <= rt || part.Length <= 0.0) return rb + ((rt - rb) * t);
                // 切线卵形：圆弧在底面与柱体相切，圆心在底面平面内。
                double ogiveRadius = ((part.Length * part.Length) + (rb * rb)) / (2.0 * rb);
                double y = t * part.Length;
                double r = Math.Sqrt(Math.Max((ogiveRadius * ogiveRadius) - (y * y), 0.0)) + (rb - ogiveRadius);
                double normalized = Math.Clamp(r / rb, 0.0, 1.0);
                return rt + ((rb - rt) * normalized);
            }
            case PartShape.Cone:
                return rb + ((rt - rb) * t);
            default:
                return rb;
        }
    }

    private static double WettedArea(PartGeometry part)
    {
        if (part.Shape == PartShape.Ogive)
        {
            double area = 0.0;
            double previous = RadiusAt(part, 0.0);
            for (int s = 1; s <= OgiveSlices; s++)
            {
                double t = (double)s / OgiveSlices;
                double current = RadiusAt(part, t);
                double dy = part.Length / OgiveSlices;
                double dr = current - previous;
                area += Math.PI * (current + previous) * Math.Sqrt((dy * dy) + (dr * dr));
                previous = current;
            }

            return area;
        }

        double rb = part.BottomDiameter * 0.5;
        double rt = part.TopDiameter * 0.5;
        double slant = Math.Sqrt((part.Length * part.Length) + ((rt - rb) * (rt - rb)));
        return Math.PI * (rb + rt) * slant;
    }

    /// <summary>
    /// 各柱底部发动机喷口投影面积之和（只有柱底零件带发动机模块时才计入喷流遮蔽）。
    /// 参考面积用 <see cref="VehicleGeometry.ReferenceArea" />（各柱最大横截面积之和）。
    /// </summary>
    private static double EngineBaseArea(VehicleGeometry geometry)
    {
        double area = 0.0;
        foreach (int[] column in geometry.Columns)
        {
            if (column.Length == 0) continue;
            PartGeometry bottom = geometry.Parts[column[0]];
            if (!bottom.HasEngine) continue;
            double radius = RadiusAt(bottom, 0.0);
            area += Math.PI * radius * radius;
        }

        return area;
    }

    /// <summary>各柱迎风平面（顶部平头 + 上小下大的迎风台阶环面）的面积之和。</summary>
    private static double FrontalFaceArea(VehicleGeometry geometry)
    {
        IReadOnlyList<PartGeometry> parts = geometry.Parts;
        double area = 0.0;

        foreach (int[] column in geometry.Columns)
        {
            if (column.Length == 0) continue;

            double topRadius = RadiusAt(parts[column[^1]], 1.0);
            area += Math.PI * topRadius * topRadius;

            for (int k = 0; k < column.Length - 1; k++)
            {
                double lowerTop = RadiusAt(parts[column[k]], 1.0);
                double upperBottom = RadiusAt(parts[column[k + 1]], 0.0);
                if (lowerTop > upperBottom + 1e-4)
                    area += Math.PI * ((lowerTop * lowerTop) - (upperBottom * upperBottom));
            }
        }

        return area;
    }

    /// <summary>
    /// 各柱前体表面压力波阻积分 ∫ sin³θ dA（m²）。每根柱从顶部向下、尚未被台阶遮挡的
    /// 迎风压缩面；一遇到"上宽下窄"的突然台阶就停止（后面的表面处于尾流里）。
    /// </summary>
    private static double ForebodyWaveIntegral(VehicleGeometry geometry)
    {
        IReadOnlyList<PartGeometry> parts = geometry.Parts;
        double integral = 0.0;

        foreach (int[] column in geometry.Columns)
        {
            for (int k = column.Length - 1; k >= 0; k--)
            {
                PartGeometry part = parts[column[k]];

                if (k < column.Length - 1)
                {
                    double upperBottom = RadiusAt(parts[column[k + 1]], 0.0);
                    double lowerTop = RadiusAt(part, 1.0);
                    if (upperBottom > lowerTop + 1e-4)
                        break;
                }

                int slices = part.Shape == PartShape.Ogive ? OgiveSlices : 1;
                double previousRadius = RadiusAt(part, 1.0);

                for (int s = 1; s <= slices; s++)
                {
                    double t = 1.0 - ((double)s / slices);
                    double currentRadius = RadiusAt(part, t);
                    double dy = part.Length / slices;
                    double dr = currentRadius - previousRadius;

                    if (dr > 1e-6)
                    {
                        double slope = dr / dy;
                        double sinTheta = slope / Math.Sqrt(1.0 + (slope * slope));
                        double slant = Math.Sqrt((dy * dy) + (dr * dr));
                        double stripArea = Math.PI * (currentRadius + previousRadius) * slant;
                        integral += sinTheta * sinTheta * sinTheta * stripArea;
                    }

                    previousRadius = currentRadius;
                }
            }
        }

        return integral;
    }

    private static double SkinFrictionCoefficient(double reynolds, double mach)
    {
        if (reynolds < 1e3) reynolds = 1e3;
        double cf = reynolds < 5e5
            ? 1.328 / Math.Sqrt(reynolds)
            : 0.074 / Math.Pow(reynolds, 0.2);
        if (cf > 0.02) cf = 0.02;

        // 可压缩平板摩阻修正（绝热壁近似）。
        return cf * Math.Pow(1.0 + (0.144 * mach * mach), -0.65);
    }

    /// <summary>
    /// 亚/跨声速法向力斜率的 Prandtl-Glauert 修正：亚声速升高、跨声速回落到超声速 1.0。
    /// </summary>
    private static double LiftSlopeMachFactor(double mach)
    {
        if (mach <= 0.0) return 1.0;
        if (mach < 0.8)
        {
            double denominator = Math.Sqrt(Math.Max(1.0 - (mach * mach), 0.36));
            return 1.0 / denominator;
        }

        if (mach < 1.2)
        {
            double t = (mach - 0.8) / 0.4;
            double subsonicPeak = 1.0 / 0.6;
            return subsonicPeak + ((1.0 - subsonicPeak) * SmoothStep(0.0, 1.0, t));
        }

        return 1.0;
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - (2.0 * t));
    }
}
