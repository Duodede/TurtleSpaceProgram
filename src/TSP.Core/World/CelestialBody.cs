using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;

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

    /// <summary>自转周期（s），负数表示逆行。仅用于渲染，不参与物理。</summary>
    public double RotationPeriod { get; }

    public bool IsRoot => Parent is null;

    public CelestialBody(
        string id,
        string displayName,
        double radius,
        double gravitationalParameter,
        double sphereOfInfluence,
        CelestialBody? parent = null,
        Orbit? orbitAroundParent = null,
        double rotationPeriod = 0.0)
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
