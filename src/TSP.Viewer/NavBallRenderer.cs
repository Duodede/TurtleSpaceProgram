using System;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using TSP.Core.Numerics;

namespace TSP.Viewer;

/// <summary>
///     KSP 风格的姿态球（导航球 / NavBall）。
/// </summary>
/// <remarks>
///     <para>
///         球面表达的是“世界方向在飞船体坐标系里的分布”：屏幕正中心永远是船头（体 +Y），
///         屏幕上方是滚转参考（体 +Z），屏幕右侧是体 +X。一个世界方向 d 在仪表上的坐标为
///         <c>(dot(d, right), dot(d, up), dot(d, forward))</c>：Z &gt; 0 是朝向观察者的半球，
///         Z &lt;= 0 是背面（不画），贴近 Z = 0 的边缘按 <see cref="EdgeFade" /> 渐隐。
///     </para>
///     <para>
///         球体填充、经纬网、地平线、六个轨道矢量标记全部用同一个 <see cref="ToBall" /> 投影：
///         标记永远贴在它对应的经纬交点上；改变飞船姿态只是整体转动这个球，
///         不会出现“网格转了、点没跟着走”的相对漂移。
///     </para>
///     <para>
///         蓝色 = 天空半球（朝当地天顶，即位置径向向外），橙棕 = 地面半球（朝地表）。
///         经纬网以当地天顶为极轴（θ = 90° 正好是地平线，也是蓝/橙分界），
///         经度零点取世界 +Y 在赤道面上的投影；这些只依赖世界方向，与相机无关。
///         六个矢量标记里，径向 ± 是**轨道径向**（Prograde × Normal），不是位置上下——
///         地面上下已经由蓝/橙半球表达；无速度/纯径向运动时轨道径向无定义，四个方向点一起隐藏。
///     </para>
///     <para>
///         退化情况（船头与滚转参考平行、径向与世界轴重合、速度为零、纯径向速度）
///         都在构造基和取标记方向时逐项兜住——画不出来最多是不画，绝不产生 NaN 或错位。
///     </para>
/// </remarks>
internal static class NavBallRenderer
{
    /// <summary>球半径（以 900p 设计尺寸为 1）。<c>DrawHud</c> 的速度读数也引用它。</summary>
    public const float BallRadius = 84f;

    /// <summary>球与窗口右/下边缘的距离（以 900p 设计尺寸为 1）。</summary>
    public const float BallMargin = 40f;

    // 球面细分：每格 15°（24 经 × 12 纬）。赤道（θ = 90°）正好是纬度格边界，
    // 所以每个格只属于一个半球，蓝/橙不会在同一格里混色。
    private const int LongitudeSegments = 24;
    private const int LatitudeSegments = 12;

    // 经纬线每 30° 一条；地平线（θ = 90°）单独加粗高亮。
    private const int GridMeridians = 12;
    private const int GridParallels = 6;

    private const double TwoPi = Math.PI * 2.0;

    // 屏幕显示色（ImGui 直写 sRGB 交换链，不走 PBR 的线性/ACES 管线）。
    private static readonly Rgba SkyColor = new(49, 98, 187, 255);
    private static readonly Rgba GroundColor = new(178, 97, 48, 255);
    private static readonly Rgba HorizonColor = new(240, 244, 250, 240);
    private static readonly Rgba GridColor = new(255, 255, 255, 54);
    private static readonly Rgba RimColor = new(8, 12, 22, 255);
    private static readonly Rgba RimHighlight = new(122, 142, 178, 220);
    private static readonly Rgba ShipColor = new(250, 205, 70, 255);
    private static readonly Rgba ProgradeColor = new(104, 232, 118, 255);
    private static readonly Rgba RadialColor = new(126, 206, 255, 255);
    private static readonly Rgba NormalColor = new(238, 122, 255, 255);
    private static readonly Rgba NodeColor = new(128, 196, 255, 255);
    private static readonly Rgba MarkerHalo = new(6, 10, 18, 255);

    // 逐三角形裁剪的复用缓冲：ImGui 的 draw list 没有深度缓冲，球面只能先裁到 Z >= 0
    // 再提交。每帧只有主线程画一个导航球，静态缓冲不会引入竞争，也避免热路径分配。
    private static readonly BallPoint[] ClipInput = new BallPoint[3];
    private static readonly BallPoint[] ClipOutput = new BallPoint[4];

    private enum MarkerKind
    {
        Prograde,
        Retrograde,
        RadialOut,
        RadialIn,
        NormalPlus,
        NormalMinus,
        Node,
    }

    /// <summary>
    ///     画导航球。所有方向参数都是世界方向（与相机无关）：
    ///     <paramref name="shipAxis" /> 是船头（体 +Y），<paramref name="rollAxis" /> 是滚转参考（体 +Z），
    ///     <paramref name="radial" /> 是当地天顶（位置径向，朝外；只用于蓝/橙半球与经纬网），
    ///     <paramref name="velocity" /> 是航天器速度（不要求归一；小于 5 cm/s 视为静止，速度/法向/轨道径向标记不显示），
    ///     <paramref name="nodeDirection" /> 是机动节点 Δv 或当前推力方向（可空），
    ///     <paramref name="spinAxis" /> 是天体自转轴（北极，当前为世界 +Y）：只用于经纬网的经度零点。
    ///     <para>
    ///         自转参考系适配：所有方向参数都必须在**同一个姿态参考系**里（当前是天体惯性系）。
    ///         以后行星自转上线时，调用方改传地表参考系里的径向 / 速度（或先减去自转线速度），
    ///         并把自转轴按需传入即可；本类全部用同一个 <see cref="ToBall" /> 投影、不假设惯性系，
    ///         这里不用改。
    ///     </para>
    /// </summary>
    public static void Draw(
        Double3 shipAxis,
        Double3 rollAxis,
        Double3 radial,
        Double3 velocity,
        Double3? nodeDirection,
        Double3 spinAxis,
        int width,
        int height,
        float scale)
    {
        float radius = BallRadius * scale;
        var center = new float2(
            width - radius - (BallMargin * scale),
            height - radius - (BallMargin * scale));

        // ── 显示基：体坐标 → 屏幕 ──
        // 屏幕中心 = 体 +Y（船头），屏幕上 = 体 +Z 去掉船头分量，右 = forward × up（= 体 +X）。
        Double3 forward = UnitOr(shipAxis, Double3.UnitY);
        Double3 up = rollAxis - forward * Double3.Dot(rollAxis, forward);

        if (up.LengthSquared < 1e-8)
        {
            // 滚转参考和船头平行（或为零）：任选一个与船头垂直的轴兜底。
            Double3 alternate = Math.Abs(forward.Y) > 0.9 ? Double3.UnitZ : Double3.UnitY;
            up = alternate - forward * Double3.Dot(alternate, forward);
        }

        up = UnitOr(up, Double3.UnitY);
        Double3 right = Double3.Cross(forward, up);

        // ── 经纬网参考：极轴 = 当地天顶（位置径向朝外），经度零点 = 自转轴在赤道面上的投影 ──
        // 自转轴作为参数传入（默认世界 +Y，天体北极）：自转上线后经度网格可跟着天体参考系走，
        // 而所有点/网格仍共用同一投影，不会相对漂移。
        // 注意：天顶只决定球面配色/网格（蓝上橙下）；六个**矢量标记**里的径向是轨道径向，见下。
        Double3 zenith = UnitOr(radial, forward);
        Double3 spin = UnitOr(spinAxis, Double3.UnitY);
        Double3 reference = Math.Abs(Double3.Dot(zenith, spin)) > 0.9
            ? (Math.Abs(Double3.Dot(zenith, Double3.UnitX)) > 0.9 ? Double3.UnitZ : Double3.UnitX)
            : spin;
        Double3 e1 = UnitOr(reference - zenith * Double3.Dot(reference, zenith), Double3.UnitX);
        Double3 e2 = Double3.Cross(zenith, e1);

        ImDrawListPtr list = ImGui.GetForegroundDrawList();

        // ── 1) 圆盘底 + 球面填充（只画朝向观察者的半球，逐三角形裁到 Z >= 0）──
        list.AddCircleFilled(center, radius, RimColor.ToIm(), 48);
        FillSphere(list, center, radius, right, up, forward, zenith, e1, e2);

        // ── 2) 经纬网与地平线（同一投影、同一世界参考）──
        for (int m = 0; m < GridMeridians; m++)
        {
            double phi = TwoPi * m / GridMeridians;
            StrokeMeridian(list, center, radius, right, up, forward, zenith, e1, e2, phi, GridColor, 1.0f * scale);
        }

        for (int p = 1; p < GridParallels; p++)
        {
            if (p == GridParallels / 2)
                continue; // 地平线（θ = 90°）单独画

            StrokeParallel(list, center, radius, right, up, forward, zenith, e1, e2,
                Math.PI * p / GridParallels, GridColor, 1.0f * scale);
        }

        StrokeParallel(list, center, radius, right, up, forward, zenith, e1, e2,
            Math.PI * 0.5, HorizonColor, 1.8f * scale);

        // ── 3) 六个轨道矢量点（速度 ± / 轨道径向 ± / 法向 ±）──
        // 径向 = **轨道径向**（OrbitBasis.Radial = Prograde × Normal），不是地面上下：
        // 蓝/橙半球已经把地面上下画出来了，不需要再用标记重复一遍；椭圆轨道上轨道径向
        // 垂直于速度，和位置径向并不相同。无速度/纯径向运动时轨道平面无定义，四个点都不画。
        Double3 speed = UnitOrZero(velocity);

        if (speed.LengthSquared > 0.5)
        {
            DrawMarker(list, center, radius, right, up, forward, speed, ProgradeColor, MarkerKind.Prograde, scale);
            DrawMarker(list, center, radius, right, up, forward, -speed, ProgradeColor, MarkerKind.Retrograde, scale);

            // 轨道法向 = (r × v) 方向；速度几乎纯径向时法向没有定义，不画（KSP 同样会消失）。
            Double3 orbitNormalRaw = Double3.Cross(zenith, speed);

            if (orbitNormalRaw.LengthSquared > 1e-4)
            {
                Double3 orbitNormal = UnitOr(orbitNormalRaw, Double3.UnitY);
                Double3 orbitalRadial = UnitOr(Double3.Cross(speed, orbitNormal), zenith);

                DrawMarker(list, center, radius, right, up, forward, orbitNormal, NormalColor, MarkerKind.NormalPlus, scale);
                DrawMarker(list, center, radius, right, up, forward, -orbitNormal, NormalColor, MarkerKind.NormalMinus, scale);
                DrawMarker(list, center, radius, right, up, forward, orbitalRadial, RadialColor, MarkerKind.RadialOut, scale);
                DrawMarker(list, center, radius, right, up, forward, -orbitalRadial, RadialColor, MarkerKind.RadialIn, scale);
            }
        }

        // 机动节点 / 点火期间当前推力方向（沿用原来的标记语义，改由同一套可见性规则绘制）。
        if (nodeDirection is { } node)
        {
            Double3 nodeUnit = UnitOr(node, zenith);
            DrawMarker(list, center, radius, right, up, forward, nodeUnit, NodeColor, MarkerKind.Node, scale);
        }

        // ── 4) 外圈、船头准星、标签 ──
        list.AddCircle(center, radius, RimHighlight.ToIm(), 72, 1.6f * scale);
        list.AddCircle(center, radius - (1.6f * scale), RimColor.ToIm(0.75f), 72, 1.4f * scale);

        DrawShipReticle(list, center, scale);

        list.AddText(
            new float2(center.X - (28f * scale), center.Y + radius + (6f * scale)),
            RimHighlight.ToIm(),
            "NAVBALL"u8);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 球面填充
    // ─────────────────────────────────────────────────────────────────────────

    private static void FillSphere(
        ImDrawListPtr list,
        in float2 center,
        float radius,
        in Double3 right,
        in Double3 up,
        in Double3 forward,
        in Double3 north,
        in Double3 e1,
        in Double3 e2)
    {
        for (int lat = 0; lat < LatitudeSegments; lat++)
        {
            double theta0 = Math.PI * lat / LatitudeSegments;
            double theta1 = Math.PI * (lat + 1) / LatitudeSegments;

            // θ < 90°：朝径向（天顶）= 天空蓝；θ > 90°：朝地心 = 地面橙。
            Rgba baseColor = lat < LatitudeSegments / 2 ? SkyColor : GroundColor;

            for (int lon = 0; lon < LongitudeSegments; lon++)
            {
                double phi0 = TwoPi * lon / LongitudeSegments;
                double phi1 = TwoPi * (lon + 1) / LongitudeSegments;

                BallPoint p00 = ToBall(SphereDirection(theta0, phi0, north, e1, e2), right, up, forward);
                BallPoint p01 = ToBall(SphereDirection(theta0, phi1, north, e1, e2), right, up, forward);
                BallPoint p10 = ToBall(SphereDirection(theta1, phi0, north, e1, e2), right, up, forward);
                BallPoint p11 = ToBall(SphereDirection(theta1, phi1, north, e1, e2), right, up, forward);

                FillTriangle(list, center, radius, p00, p10, p11, baseColor);
                FillTriangle(list, center, radius, p00, p11, p01, baseColor);
            }
        }
    }

    private static void FillTriangle(
        ImDrawListPtr list,
        in float2 center,
        float radius,
        in BallPoint a,
        in BallPoint b,
        in BallPoint c,
        in Rgba baseColor)
    {
        if (a.Z <= 0f && b.Z <= 0f && c.Z <= 0f)
            return;

        if (a.Z >= 0f && b.Z >= 0f && c.Z >= 0f)
        {
            EmitTriangle(list, center, radius, a, b, c, baseColor);
            return;
        }

        // 正射投影下球坐标 (X, Y, Z) 到屏幕是线性映射，所以 Sutherland-Hodgman
        // 直接在线性空间里裁 Z >= 0 即可，交点不会偏离球面投影。
        ClipInput[0] = a;
        ClipInput[1] = b;
        ClipInput[2] = c;

        int count = 0;

        for (int i = 0; i < 3; i++)
        {
            BallPoint current = ClipInput[i];
            BallPoint next = ClipInput[(i + 1) % 3];
            bool currentInside = current.Z >= 0f;
            bool nextInside = next.Z >= 0f;

            if (currentInside)
                ClipOutput[count++] = current;

            if (currentInside != nextInside)
            {
                float t = current.Z / (current.Z - next.Z);
                ClipOutput[count++] = new BallPoint(
                    current.X + (next.X - current.X) * t,
                    current.Y + (next.Y - current.Y) * t,
                    0f);
            }
        }

        for (int i = 1; i + 1 < count; i++)
            EmitTriangle(list, center, radius, ClipOutput[0], ClipOutput[i], ClipOutput[i + 1], baseColor);
    }

    private static void EmitTriangle(
        ImDrawListPtr list,
        in float2 center,
        float radius,
        in BallPoint a,
        in BallPoint b,
        in BallPoint c,
        in Rgba baseColor)
    {
        list.PrimReserve(3, 3);
        WriteVertex(list, center, radius, a, baseColor);
        WriteVertex(list, center, radius, b, baseColor);
        WriteVertex(list, center, radius, c, baseColor);
    }

    private static void WriteVertex(
        ImDrawListPtr list,
        in float2 center,
        float radius,
        in BallPoint point,
        in Rgba baseColor)
    {
        // 中心朝向观察者最亮、边缘稍暗：给出球面的体积感（屏幕坐标 Z 即视线深度）。
        float shade = 0.70f + 0.30f * Math.Clamp(point.Z, 0f, 1f);

        var position = new float2(center.X + point.X * radius, center.Y - point.Y * radius);

        // UV 必须是字体纹理里的白色像素：ImGui 的 shader 会把顶点色乘上采样到的那一刻。
        // 传 (0,0) 会采到透明像素，整颗球会画成全透明（踩过一次）。
        list.PrimVtx(position, ImGui.GetFontTexUvWhitePixel(), baseColor.ToIm(shade: shade));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 经纬线 / 地平线
    // ─────────────────────────────────────────────────────────────────────────

    private static void StrokeParallel(
        ImDrawListPtr list,
        in float2 center,
        float radius,
        in Double3 right,
        in Double3 up,
        in Double3 forward,
        in Double3 north,
        in Double3 e1,
        in Double3 e2,
        double theta,
        Rgba color,
        float thickness)
    {
        const int steps = 96;
        BallPoint previous = default;

        for (int i = 0; i <= steps; i++)
        {
            double phi = TwoPi * i / steps;
            BallPoint current = ToBall(SphereDirection(theta, phi, north, e1, e2), right, up, forward);

            if (i > 0)
                StrokeFrontSegment(list, center, radius, previous, current, color, thickness);

            previous = current;
        }
    }

    private static void StrokeMeridian(
        ImDrawListPtr list,
        in float2 center,
        float radius,
        in Double3 right,
        in Double3 up,
        in Double3 forward,
        in Double3 north,
        in Double3 e1,
        in Double3 e2,
        double phi,
        Rgba color,
        float thickness)
    {
        const int steps = 72;
        BallPoint previous = default;

        for (int i = 0; i <= steps; i++)
        {
            double theta = Math.PI * i / steps;
            BallPoint current = ToBall(SphereDirection(theta, phi, north, e1, e2), right, up, forward);

            if (i > 0)
                StrokeFrontSegment(list, center, radius, previous, current, color, thickness);

            previous = current;
        }
    }

    private static void StrokeFrontSegment(
        ImDrawListPtr list,
        in float2 center,
        float radius,
        in BallPoint a,
        in BallPoint b,
        Rgba color,
        float thickness)
    {
        if (a.Z <= 0f && b.Z <= 0f)
            return;

        float ax = a.X, ay = a.Y, az = a.Z;
        float bx = b.X, by = b.Y, bz = b.Z;

        if (az <= 0f)
        {
            float t = az / (az - bz);
            ax += (bx - ax) * t;
            ay += (by - ay) * t;
            az = 0f;
        }
        else if (bz <= 0f)
        {
            float t = bz / (bz - az);
            bx += (ax - bx) * t;
            by += (ay - by) * t;
            bz = 0f;
        }

        float fade = Math.Min(EdgeFade(az), EdgeFade(bz));

        if (fade <= 0.02f)
            return;

        list.AddLine(
            new float2(center.X + ax * radius, center.Y - ay * radius),
            new float2(center.X + bx * radius, center.Y - by * radius),
            color.ToIm(alpha: fade),
            thickness);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 六个轨道矢量标记
    // ─────────────────────────────────────────────────────────────────────────

    private static void DrawMarker(
        ImDrawListPtr list,
        in float2 center,
        float radius,
        in Double3 right,
        in Double3 up,
        in Double3 forward,
        in Double3 direction,
        Rgba color,
        MarkerKind kind,
        float scale)
    {
        BallPoint p = ToBall(direction, right, up, forward);

        // 只画朝向屏幕的一面；背面不渲染。
        if (p.Z <= 0f)
            return;

        // 淡出按"标记环到球轮廓还有多少像素"算，而不是按 Z：
        // 环本身有半径（外圈还带描边），必须在环碰到球轮廓之前就淡到 0，
        // 否则标记会画到球外的游戏画面上。贴边时为 0，再往里一个带宽到 1。
        const float markerRadius = 7.2f;
        const float haloHalf = 2.0f;
        const float fadeBand = 8.0f;

        float planar = MathF.Sqrt(p.X * p.X + p.Y * p.Y);
        float edgeMargin = (1f - planar) * radius;
        float fade = Math.Clamp(
            (edgeMargin - (markerRadius + haloHalf) * scale) / (fadeBand * scale),
            0f, 1f);
        fade = fade * fade * (3f - 2f * fade);

        if (fade <= 0.02f)
            return;

        var position = new float2(center.X + p.X * radius, center.Y - p.Y * radius);
        float markerSize = markerRadius * scale;
        float ringThickness = 1.9f * scale;
        float alpha = fade;

        ImColor8 halo = MarkerHalo.ToIm(alpha * 0.85f);
        ImColor8 ink = color.ToIm(alpha);

        // 深色描边 + 彩色圆环：蓝/橙背景和白色网格上都读得出来。
        list.AddCircle(position, markerSize, halo, 16, 4.0f * scale);
        list.AddCircle(position, markerSize, ink, 16, ringThickness);

        switch (kind)
        {
            case MarkerKind.Prograde:
                list.AddCircleFilled(position, markerSize * 0.45f, ink, 10);
                break;

            case MarkerKind.Retrograde:
            {
                float h = markerSize * 0.42f;
                list.AddLine(new float2(position.X - h, position.Y - h),
                    new float2(position.X + h, position.Y + h), ink, ringThickness);
                list.AddLine(new float2(position.X - h, position.Y + h),
                    new float2(position.X + h, position.Y - h), ink, ringThickness);
                break;
            }

            case MarkerKind.RadialOut:
                list.AddTriangleFilled(
                    new float2(position.X, position.Y - (markerSize * 0.52f)),
                    new float2(position.X - (markerSize * 0.48f), position.Y + (markerSize * 0.34f)),
                    new float2(position.X + (markerSize * 0.48f), position.Y + (markerSize * 0.34f)),
                    ink);
                break;

            case MarkerKind.RadialIn:
                list.AddTriangleFilled(
                    new float2(position.X, position.Y + (markerSize * 0.52f)),
                    new float2(position.X - (markerSize * 0.48f), position.Y - (markerSize * 0.34f)),
                    new float2(position.X + (markerSize * 0.48f), position.Y - (markerSize * 0.34f)),
                    ink);
                break;

            case MarkerKind.NormalPlus:
            {
                float h = markerSize * 0.50f;
                list.AddTriangleFilled(new float2(position.X, position.Y - h),
                    new float2(position.X - h, position.Y), new float2(position.X, position.Y), ink);
                list.AddTriangleFilled(new float2(position.X, position.Y - h),
                    new float2(position.X, position.Y), new float2(position.X + h, position.Y), ink);
                list.AddTriangleFilled(new float2(position.X, position.Y + h),
                    new float2(position.X - h, position.Y), new float2(position.X, position.Y), ink);
                list.AddTriangleFilled(new float2(position.X, position.Y + h),
                    new float2(position.X, position.Y), new float2(position.X + h, position.Y), ink);
                break;
            }

            case MarkerKind.NormalMinus:
            {
                float h = markerSize * 0.50f;
                list.AddLine(new float2(position.X, position.Y - h),
                    new float2(position.X + h, position.Y), ink, ringThickness);
                list.AddLine(new float2(position.X + h, position.Y),
                    new float2(position.X, position.Y + h), ink, ringThickness);
                list.AddLine(new float2(position.X, position.Y + h),
                    new float2(position.X - h, position.Y), ink, ringThickness);
                list.AddLine(new float2(position.X - h, position.Y),
                    new float2(position.X, position.Y - h), ink, ringThickness);
                break;
            }

            default: // Node：机动节点 / 点火推力方向
                list.AddCircleFilled(position, markerSize * 0.30f, ink, 8);
                break;
        }
    }

    private static void DrawShipReticle(ImDrawListPtr list, in float2 center, float scale)
    {
        float arm = 10f * scale;

        // 船头准星永远固定在球心：深色衬底 + 黄色十字与圆点。
        ImColor8 shadow = MarkerHalo.ToIm(0.80f);
        ImColor8 ship = ShipColor.ToIm();

        list.AddLine(new float2(center.X - arm, center.Y), new float2(center.X + arm, center.Y), shadow, 4.2f * scale);
        list.AddLine(new float2(center.X, center.Y - arm), new float2(center.X, center.Y + arm), shadow, 4.2f * scale);

        list.AddLine(new float2(center.X - arm, center.Y), new float2(center.X + arm, center.Y), ship, 1.7f * scale);
        list.AddLine(new float2(center.X, center.Y - arm), new float2(center.X, center.Y + arm), ship, 1.7f * scale);
        list.AddCircleFilled(center, 2.8f * scale, ship, 10);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 数学
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    ///     世界方向 → 球坐标：X = 屏幕右、Y = 屏幕上、Z = 朝向观察者（&gt; 0 在正面）。
    ///     这是全仪表唯一的投影函数：球面、经纬线、标记都用它，保证三者不会相对漂移。
    /// </summary>
    private static BallPoint ToBall(
        in Double3 direction,
        in Double3 right,
        in Double3 up,
        in Double3 forward) => new(
        (float)Double3.Dot(direction, right),
        (float)Double3.Dot(direction, up),
        (float)Double3.Dot(direction, forward));

    /// <summary>球面参数方向：θ 从北极（天顶 / 径向朝外）量起，φ 为经度。</summary>
    private static Double3 SphereDirection(
        double theta,
        double phi,
        in Double3 north,
        in Double3 e1,
        in Double3 e2)
    {
        double sinTheta = Math.Sin(theta);
        double cosTheta = Math.Cos(theta);

        return north * cosTheta + (e1 * Math.Cos(phi) + e2 * Math.Sin(phi)) * sinTheta;
    }

    /// <summary>正面边缘渐隐：Z = 0 时为 0，Z ≥ 0.25 时为 1（0.25 约是半径的 96.8% 处）。</summary>
    private static float EdgeFade(float z)
    {
        if (z <= 0f)
            return 0f;

        if (z >= 0.25f)
            return 1f;

        float t = z * 4f;
        return t * t * (3f - 2f * t);
    }

    private static Double3 UnitOr(in Double3 value, in Double3 fallback)
    {
        double length = value.Length;
        return length > 1e-12 ? value * (1.0 / length) : fallback;
    }

    private static Double3 UnitOrZero(in Double3 value)
    {
        double length = value.Length;
        return length > 0.05 ? value * (1.0 / length) : default;
    }

    /// <summary>8 位显示色。ImGui 的 ImColor8 不公开通道字段，所以在自己这边做 alpha/shade 再构造。</summary>
    private readonly struct Rgba(byte r, byte g, byte b, byte a)
    {
        private readonly byte _r = r;
        private readonly byte _g = g;
        private readonly byte _b = b;
        private readonly byte _a = a;

        public ImColor8 ToIm(float alpha = 1f, float shade = 1f) => new(
            (byte)Math.Clamp(_r * shade, 0f, 255f),
            (byte)Math.Clamp(_g * shade, 0f, 255f),
            (byte)Math.Clamp(_b * shade, 0f, 255f),
            (byte)Math.Clamp(_a * alpha, 0f, 255f));
    }

    private readonly struct BallPoint(float x, float y, float z)
    {
        public readonly float X = x;
        public readonly float Y = y;
        public readonly float Z = z;
    }
}
