using System;

namespace TSP.Core.Editor;

/// <summary>
/// VAB 镜头：绕房间中心竖轴旋转、滚轮上下移动、Shift+滚轮拉近拉远。
///
/// 相机始终留在房间内部（96×72×135 的盒子里），所以距离上限取决于当前偏航角：
/// 朝房间角落看时能退得更远，正对长墙时会被墙面挡住。这里只算纯数学状态，
/// 不依赖窗口/渲染，便于 headless 验证"拖动绕中心轴、滚轮上下、缩放不穿墙"。
///
/// 部件现在是悬浮在房间中部的（首件放在房间半空），所以默认注视点也在半高附近，
/// 而不是贴近地面。
/// </summary>
public sealed class VabOrbitCamera
{
    public const double MinDistance = 5.0;
    /// <summary>俯仰下限（rad）：负值 = 相机低于注视点向上看（抬头看火箭底部）。</summary>
    public const double MinPitch = -1.25;

    /// <summary>俯仰上限（rad）：正值 = 相机高于注视点向下看（低头俯视）。</summary>
    public const double MaxPitch = 1.35;
    public const double MinFocusY = 5.0;
    public const double MaxFocusY = 130.0;

    /// <summary>默认注视高度：房间半高（首件悬浮高度）。</summary>
    public const double DefaultFocusY = VabRoom.Height * 0.5;

    /// <summary>默认注视距离：把 13 m 长的整船放进画面里的大半个高度。</summary>
    public const double DefaultDistance = 26.0;

    /// <summary>拖动像素 → 弧度（与其它视图的手感一致）。</summary>
    public const double OrbitSensitivity = 0.006;

    /// <summary>滚轮一格 → 上下移动的米数。</summary>
    public const double ElevateStep = 4.0;

    /// <summary>Shift+滚轮缩放倍率（与飞行/地图视图一致：每格 1.15×）。</summary>
    public const double ZoomFactorPerStep = 1.15;

    public VabOrbitCamera()
    {
        Yaw = 0.55;
        Pitch = 0.16;
        Distance = DefaultDistance;
        FocusY = DefaultFocusY;
        Clamp();
    }

    /// <summary>水平偏航角（rad）：0 时相机在 +Z 一侧，正值绕 +Y 轴转向 +X。</summary>
    public double Yaw { get; private set; }

    /// <summary>俯仰角（rad）：正值为从上方俯视。</summary>
    public double Pitch { get; private set; }

    /// <summary>相机到注视点的斜距（按俯仰修正后；水平半径 = Distance·cos(Pitch)）。</summary>
    public double Distance { get; private set; }

    /// <summary>注视点（中心竖轴上）离地高度（m）。</summary>
    public double FocusY { get; private set; }

    /// <summary>注视点始终在房间中心竖轴上。</summary>
    public (double X, double Y, double Z) Focus => (0.0, FocusY, 0.0);

    public double EyeX => Distance * Math.Cos(Pitch) * Math.Sin(Yaw);

    public double EyeY => FocusY + (Distance * Math.Sin(Pitch));

    public double EyeZ => Distance * Math.Cos(Pitch) * Math.Cos(Yaw);

    /// <summary>当前偏航/俯仰/注视高度下，相机还留在房间内所允许的最大距离。</summary>
    public double MaxInsideDistance()
    {
        double margin = VabRoom.WallMargin;

        double maxHorizontal = double.PositiveInfinity;
        double sinYaw = Math.Abs(Math.Sin(Yaw));
        double cosYaw = Math.Abs(Math.Cos(Yaw));

        if (sinYaw > 1e-9)
            maxHorizontal = Math.Min(maxHorizontal, (VabRoom.HalfWidth - margin) / sinYaw);
        if (cosYaw > 1e-9)
            maxHorizontal = Math.Min(maxHorizontal, (VabRoom.HalfDepth - margin) / cosYaw);

        double cosPitch = Math.Max(Math.Cos(Pitch), 0.2);
        double maxByHorizontal = maxHorizontal / cosPitch;

        double maxByVertical = double.PositiveInfinity;
        double sinPitch = Math.Sin(Pitch);
        if (sinPitch > 1e-9)
            maxByVertical = (VabRoom.Height - margin - FocusY) / sinPitch;
        else if (sinPitch < -1e-9)
            maxByVertical = (FocusY - margin) / -sinPitch;

        return Math.Max(MinDistance, Math.Min(maxByHorizontal, maxByVertical));
    }

    /// <summary>拖动空白处：水平拖动绕中心竖轴旋转，垂直拖动微调俯仰（都绕中心转）。</summary>
    public void Orbit(double deltaPixelsX, double deltaPixelsY)
    {
        Yaw -= deltaPixelsX * OrbitSensitivity;
        // 偏航保持在 (−π, π]，避免长时间拖动后数值过大。
        if (Yaw > Math.PI) Yaw -= Math.PI * 2.0;
        else if (Yaw < -Math.PI) Yaw += Math.PI * 2.0;

        Pitch = Math.Clamp(Pitch + (deltaPixelsY * OrbitSensitivity), MinPitch, MaxPitch);
        Clamp();
    }

    /// <summary>滚轮（不带 Shift）：相机与注视点一起上下移动；正值为上。</summary>
    public void Elevate(double wheelSteps)
    {
        FocusY = Math.Clamp(FocusY + (wheelSteps * ElevateStep), MinFocusY, MaxFocusY);
        Clamp();
    }

    /// <summary>Shift+滚轮：拉近/拉远镜头；正值为拉近（距离变小）。</summary>
    public void Zoom(double wheelSteps)
    {
        Distance = Math.Clamp(
            Distance * Math.Pow(ZoomFactorPerStep, -wheelSteps),
            MinDistance,
            MaxInsideDistance());
        Clamp();
    }

    /// <summary>直接指定视角参数（调试/截图/测试用），结果仍受房间边界约束。</summary>
    public void SetView(double yaw, double pitch, double distance, double focusY)
    {
        Yaw = yaw;
        Pitch = pitch;
        Distance = distance;
        FocusY = focusY;
        Clamp();
    }

    private void Clamp()
    {
        FocusY = Math.Clamp(FocusY, MinFocusY, MaxFocusY);

        // 抬/低头的物理限制：保证最近距离（MinDistance）下相机也不穿地板/天花板。
        // 注视点在中段时上下都能到很大角度（看得到火箭底部/顶部）；注视点贴近地板/天花板时自动收窄。
        double margin = VabRoom.WallMargin;
        double minSin = (margin - FocusY) / MinDistance;
        double maxSin = (VabRoom.Height - margin - FocusY) / MinDistance;
        double minPitch = minSin > -1.0
            ? Math.Max(MinPitch, Math.Asin(Math.Clamp(minSin, -1.0, 1.0)))
            : MinPitch;
        double maxPitch = maxSin < 1.0
            ? Math.Min(MaxPitch, Math.Asin(Math.Clamp(maxSin, -1.0, 1.0)))
            : MaxPitch;

        Pitch = Math.Clamp(Pitch, minPitch, maxPitch);
        Distance = Math.Clamp(Distance, MinDistance, MaxInsideDistance());
    }
}
