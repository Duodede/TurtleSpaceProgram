using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Physics;

namespace TSP.Core.World;

/// <summary>
/// 一个天体：恒星、行星或卫星。
///
/// 位置用**层级轨道**表示——每个天体只记录"绕父天体的轨道"，
/// 绝对位置由父链累加得到。这是"层级局部坐标系"的最小实现：
/// 卫星的轨道参数永远在"月球-地球"这个尺度上，不会因为太阳系尺度而丢精度。
/// </summary>
public sealed class CelestialBody
{
    /// <summary>稳定标识，用于存档与查找。不要用显示名做键。</summary>
    public string Id { get; }

    public string DisplayName { get; }

    /// <summary>平均半径（m）。</summary>
    public double Radius { get; }

    /// <summary>引力参数 μ = GM（m³/s²）。</summary>
    public double GravitationalParameter { get; }

    /// <summary>
    /// 引力影响球半径（m）。进入这个球就由该天体的引力主导。
    /// 根天体用 double.PositiveInfinity。
    /// </summary>
    public double SphereOfInfluence { get; }

    /// <summary>父天体；根天体为 null。</summary>
    public CelestialBody? Parent { get; }

    /// <summary>绕父天体的轨道；根天体为 null。</summary>
    public Orbit? OrbitAroundParent { get; }

    /// <summary>
    /// 自转周期（s），负数表示逆行。自转轴固定为世界 +Y（<see cref="LocalFrame.SpinAxis" />）。
    /// 0 表示不自转（无自转参考系差异）。体固连系在 t=0 与世界系重合：体点 = Ry(+θ) · 世界点。
    /// </summary>
    public double RotationPeriod { get; }

    /// <summary>自转角速度（rad/s），绕世界 +Y；负周期得到负值（逆行）。0 = 不自转。</summary>
    public double RotationRate => RotationPeriod == 0.0 ? 0.0 : (Math.PI * 2.0) / RotationPeriod;

    public bool HasRotation => RotationRate != 0.0;

    /// <summary>天体大气模型。默认真空（无大气）。</summary>
    public AtmosphereModel Atmosphere { get; }

    /// <summary>天体体积云配置。默认 <see cref="CloudProfile.None" />（无云、不提交渲染云体）。</summary>
    public CloudProfile Clouds { get; }

    /// <summary>天体极光配置。默认 <see cref="AuroraProfile.None" />（无极光、不提交渲染极光体）。</summary>
    public AuroraProfile Aurora { get; }

    /// <summary>t 时刻体固连系相对世界系的转角（rad）：<see cref="RotationRate" /> · t。</summary>
    public double RotationAngleAt(double time) => RotationRate * time;

    /// <summary>天体的自转角速度矢量（世界坐标）：(0, RotationRate, 0)。</summary>
    public Double3 AngularVelocity => new(0.0, RotationRate, 0.0);

    /// <summary>
    /// 当前天体表面上（相对天体中心）<paramref name="relativePosition" /> 处的随转速度 Ω × r（世界坐标）。
    /// 赤道 +X 处指向 −Z（东向，与 <see cref="LocalFrame.EastAt" /> 一致）。
    /// </summary>
    public Double3 SurfaceVelocityAt(in Double3 relativePosition) =>
        new(RotationRate * relativePosition.Z, 0.0, -RotationRate * relativePosition.X);

    private static Double3 RotateAroundY(in Double3 v, double angle)
    {
        double c = Math.Cos(angle);
        double s = Math.Sin(angle);
        return new Double3((c * v.X) + (s * v.Z), v.Y, (-s * v.X) + (c * v.Z));
    }

    /// <summary>体固连系向量/位置 → 世界（惯性，相对天体中心）。旋转 Ry(θ)。</summary>
    public Double3 BodyToWorld(in Double3 bodyVector, double time) =>
        RotateAroundY(bodyVector, RotationAngleAt(time));

    /// <summary>世界（惯性，相对天体中心）向量/位置 → 体固连系。旋转 Ry(−θ)。</summary>
    public Double3 WorldToBody(in Double3 worldVector, double time) =>
        RotateAroundY(worldVector, -RotationAngleAt(time));

    /// <summary>世界方向 → 体固连方向（单位向量；用于查询地形/贴图）。</summary>
    public Double3 DirectionToBody(in Double3 worldDirection, double time) =>
        RotateAroundY(worldDirection.Normalized, -RotationAngleAt(time));

    /// <summary>体固连方向 → 世界方向（单位向量）。</summary>
    public Double3 DirectionToWorld(in Double3 bodyDirection, double time) =>
        RotateAroundY(bodyDirection, RotationAngleAt(time));

    /// <summary>体→世界的姿态四元数 Q 转为相对体固连系的姿态：R(−θ) · Q。</summary>
    public Quat WorldOrientationToBody(Quat worldOrientation, double time) =>
        (Quat.FromAxisAngle(LocalFrame.SpinAxis, -RotationAngleAt(time)) * worldOrientation).Normalized;

    /// <summary>体固连系姿态 Q_b 转回世界惯性姿态：R(+θ) · Q_b。</summary>
    public Quat BodyOrientationToWorld(Quat bodyOrientation, double time) =>
        (Quat.FromAxisAngle(LocalFrame.SpinAxis, RotationAngleAt(time)) * bodyOrientation).Normalized;

    public bool IsRoot => Parent is null;

    public CelestialBody(
        string id,
        string displayName,
        double radius,
        double gravitationalParameter,
        double sphereOfInfluence,
        CelestialBody? parent = null,
        Orbit? orbitAroundParent = null,
        double rotationPeriod = 0.0,
        AtmosphereModel? atmosphere = null,
        CloudProfile? clouds = null,
        AuroraProfile? aurora = null)
    {
        if (radius <= 0.0) throw new ArgumentOutOfRangeException(nameof(radius));
        if (gravitationalParameter <= 0.0) throw new ArgumentOutOfRangeException(nameof(gravitationalParameter));
        if (sphereOfInfluence <= 0.0) throw new ArgumentOutOfRangeException(nameof(sphereOfInfluence));

        if (parent is null && orbitAroundParent is not null)
            throw new ArgumentException("根天体不应有绕父轨道。", nameof(orbitAroundParent));
        if (parent is not null && orbitAroundParent is null)
            throw new ArgumentException("非根天体必须有绕父轨道。", nameof(orbitAroundParent));

        Id = id;
        DisplayName = displayName;
        Radius = radius;
        GravitationalParameter = gravitationalParameter;
        SphereOfInfluence = sphereOfInfluence;
        Parent = parent;
        OrbitAroundParent = orbitAroundParent;
        RotationPeriod = rotationPeriod;
        Atmosphere = atmosphere ?? AtmosphereModel.Vacuum;
        Clouds = clouds ?? CloudProfile.None;
        Clouds.Validate();
        Aurora = aurora ?? AuroraProfile.None;
        Aurora.Validate();
    }

    /// <summary>相对父天体的位置（根天体恒为原点）。</summary>
    public Double3 RelativePositionAt(double time) =>
        OrbitAroundParent is { } orbit ? orbit.StateAt(time).Position : Double3.Zero;

    /// <summary>相对父天体的速度。</summary>
    public Double3 RelativeVelocityAt(double time) =>
        OrbitAroundParent is { } orbit ? orbit.StateAt(time).Velocity : Double3.Zero;

    /// <summary>相对根天体的绝对位置，沿父链累加。</summary>
    public Double3 AbsolutePositionAt(double time)
    {
        Double3 position = Double3.Zero;
        for (CelestialBody? body = this; body is not null; body = body.Parent)
            position += body.RelativePositionAt(time);
        return position;
    }

    /// <summary>相对根天体的绝对速度。</summary>
    public Double3 AbsoluteVelocityAt(double time)
    {
        Double3 velocity = Double3.Zero;
        for (CelestialBody? body = this; body is not null; body = body.Parent)
            velocity += body.RelativeVelocityAt(time);
        return velocity;
    }

    /// <summary>
    /// 拉普拉斯影响球半径：r_soi ≈ a · (m / M)^(2/5)。
    /// 这是 KSP 与多数简化模型采用的近似；真实三体问题没有闭合解，这个够用。
    /// </summary>
    public static double ComputeSphereOfInfluence(double semiMajorAxis, double bodyMu, double parentMu) =>
        semiMajorAxis * Math.Pow(bodyMu / parentMu, 0.4);

    public double SoiRadiusInParentUnits => SphereOfInfluence / (Parent?.Radius ?? 1.0);

    public override string ToString() => $"{Id} (R={Radius / 1000.0:F0}km, μ={GravitationalParameter:G4})";
}
