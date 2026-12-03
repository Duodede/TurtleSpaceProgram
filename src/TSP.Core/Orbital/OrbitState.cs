using TSP.Core.Numerics;

namespace TSP.Core.Orbital;

/// <summary>
/// 某时刻的位置与速度（相对中心天体，惯性地心/日心坐标系）。
/// 单位：m、m/s。
/// </summary>
public readonly struct OrbitState
{
    public readonly Double3 Position;
    public readonly Double3 Velocity;

    public OrbitState(Double3 position, Double3 velocity)
    {
        Position = position;
        Velocity = velocity;
    }

    public double Radius => Position.Length;

    public double Speed => Velocity.Length;

    /// <summary>比机械能 ε = v²/2 − μ/r（调用方提供 μ）。</summary>
    public double SpecificEnergy(double gravitationalParameter) =>
        Velocity.LengthSquared * 0.5 - gravitationalParameter / Radius;

    /// <summary>比角动量向量 h = r × v。</summary>
    public Double3 SpecificAngularMomentum => Double3.Cross(Position, Velocity);

    public override string ToString() => $"r={Position} v={Velocity}";
}
