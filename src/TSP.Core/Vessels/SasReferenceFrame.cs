namespace TSP.Core.Vessels;

/// <summary>
/// SAS 方向模式（Prograde / Retrograde / Normal / AntiNormal / RadialOut / RadialIn）使用的速度参考系。
///   Orbit   —— 相对天体中心的惯性速度（开普勒轨道使用的速度，HUD 的 ORBIT 口径）；
///   Surface —— 相对天体自转表面的速度 <c>v − Ω×r</c>（HUD 的 SURFACE 口径，贴地静止为 0）；
///   Target  —— 相对目标的绝对速度差（HUD 的 TARGET 口径，由 Viewer 每帧写入 Vessel.SasTargetRelativeVelocity）。
/// 轨道法向 = 位置径向 × 该速度，轨道径向 = Prograde × Normal，均按所选参考系同一个速度算。
/// </summary>
public enum SasReferenceFrame
{
    Orbit,
    Surface,
    Target,
}
