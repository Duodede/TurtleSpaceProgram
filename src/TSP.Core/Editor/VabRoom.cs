using System;

namespace TSP.Core.Editor;

/// <summary>
/// VAB（载具装配车间）的室内空间尺寸（米）。
///
/// 约定：地面在 y = 0，x/z 以房间中心为原点；宽度沿 X、进深沿 Z、高度沿 +Y。
/// 这个尺寸是后续部件堆叠、节点吸附和相机范围约束的共同基准，渲染与玩法都只读这里。
/// </summary>
public static class VabRoom
{
    public const double Width = 96.0;
    public const double Depth = 72.0;
    public const double Height = 135.0;

    public const double HalfWidth = Width * 0.5;
    public const double HalfDepth = Depth * 0.5;

    /// <summary>放置/镜头到墙面与顶底的保温距离（m），避免模型或相机贴进墙里。</summary>
    public const double WallMargin = 1.5;

    /// <summary>
    /// 把部件（底面中心 + 半径 + 长度）钳进房间可用范围：左右/前后留出半径与墙边距，上下不穿地不穿顶。
    /// </summary>
    public static (double X, double BaseY, double Z) ClampPart(
        double x, double baseY, double z, double radius, double length)
    {
        double maxX = Math.Max(0.0, HalfWidth - WallMargin - radius);
        double maxZ = Math.Max(0.0, HalfDepth - WallMargin - radius);
        double minY = WallMargin;
        double maxY = Math.Max(minY, Height - WallMargin - length);

        return (
            Math.Clamp(x, -maxX, maxX),
            Math.Clamp(baseY, minY, maxY),
            Math.Clamp(z, -maxZ, maxZ));
    }

    /// <summary>部件（底面中心 + 半径 + 长度）是否完整落在房间可用范围内（不触发钳制）。</summary>
    public static bool Fits(double x, double baseY, double z, double radius, double length)
    {
        (double cx, double cy, double cz) = ClampPart(x, baseY, z, radius, length);
        return Math.Abs(cx - x) < 1e-9
            && Math.Abs(cy - baseY) < 1e-9
            && Math.Abs(cz - z) < 1e-9;
    }

    /// <summary>点是否在房间体积内（含边界）。</summary>
    public static bool Contains(double x, double y, double z) =>
        Math.Abs(x) <= HalfWidth
        && Math.Abs(z) <= HalfDepth
        && y >= 0.0
        && y <= Height;
}
