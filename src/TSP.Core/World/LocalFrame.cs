using System;
using TSP.Core.Numerics;

namespace TSP.Core.World;

/// <summary>
/// 行星参考系约定：自转轴、当地东向与北向。
///
/// <para>
///     所有天体的自转轴取世界 <b>+Y（北极）</b>，自西向东自转即角速度
///     <c>ω = +Y × |ω|</c>：地表点的东向速度是 <c>ω × r</c>。
///     于是 <c>East(r) = normalize(Y × r)</c>——在赤道 r=+X 处是 −Z，
///     与"自西向东入轨 / 卫星与行星公转都是顺行（轨道角动量沿 +Y）"一致。
/// </para>
/// <para>
///     这是玩法层共用的唯一来源：发射台姿态（右朝东、背朝南）、入轨方向、
///     以及将来行星自转 / 地表参考系速度换算都从这里取，避免各处各写一个"东"。
/// </para>
/// </summary>
public static class LocalFrame
{
    /// <summary>天体自转轴 / 北极方向（世界 +Y）。自西向东自转的角速度沿它。</summary>
    public static readonly Double3 SpinAxis = Double3.UnitY;

    /// <summary>
    /// 给定径向（当地天顶）处的东向单位向量：<c>normalize(SpinAxis × radial)</c>。
    /// 极点处东向无定义，返回一个确定的切向（不产生 NaN）。
    /// </summary>
    public static Double3 EastAt(in Double3 radial)
    {
        Double3 up = radial.LengthSquared > 1e-18 ? radial.Normalized : Double3.UnitY;
        Double3 tangent = Double3.Cross(SpinAxis, up);

        if (tangent.LengthSquared > 1e-12)
            return tangent.Normalized;

        // 极点（或与自转轴平行的方向）：东向本来就会随经度跳变，这里只保证确定、单位、正交。
        Double3 fallback = Math.Abs(up.X) > 0.9 ? Double3.UnitZ : Double3.UnitX;
        tangent = fallback - up * Double3.Dot(fallback, up);
        return tangent.LengthSquared > 1e-12 ? tangent.Normalized : Double3.UnitX;
    }

    /// <summary>
    /// 给定径向处的当地北向（沿经线指向北极）单位向量：<c>radial × east</c>。
    /// 极点处同样退化为确定性的切向。
    /// </summary>
    public static Double3 NorthAt(in Double3 radial)
    {
        Double3 up = radial.LengthSquared > 1e-18 ? radial.Normalized : Double3.UnitY;
        Double3 tangent = Double3.Cross(up, EastAt(up));
        return tangent.LengthSquared > 1e-12 ? tangent.Normalized : Double3.UnitZ;
    }
}
