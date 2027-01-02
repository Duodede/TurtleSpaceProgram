using System;
using System.Collections.Generic;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using TSP.Core.Editor;
using TSP.Core.Numerics;
using TSP.Core.Parts;

namespace TSP.Viewer;

/// <summary>
/// VAB 一帧里的会话状态：已放部件、镜头、菜单与"携带部件"的鼠标手势。
/// 部件放置语义与镜头数学都在 TSP.Core.Editor（可 headless 单测）；这里只把它们和窗口输入接起来。
/// </summary>
internal enum VabToolMode
{
    None,
    Move,
    Rotate,
}

internal sealed class VabSession
{
    public readonly VabCraft Craft = new();
    public readonly VabOrbitCamera Camera = new();

    public bool MenuOpen;

    /// <summary>当前建造工具：无 / 平移 / 旋转。</summary>
    public VabToolMode Tool = VabToolMode.None;

    /// <summary>平移/旋转是否连同所选的子树（连接部件）一起。</summary>
    public bool IncludeConnected = true;

    /// <summary>等待玩家点击一个部件来设定对称中心。</summary>
    public bool PickCenterMode;

    /// <summary>部件右键资源菜单（打开中的部件下标；-1 关闭）。</summary>
    public int PartMenuIndex = -1;
    public float2 PartMenuPos;

    /// <summary>正在拖动资源条编辑（-1 没有）。</summary>
    public int ResourceDragPart = -1;
    public ResourceType ResourceDragType;

    /// <summary>三轴手柄拖拽状态：-1 = 未拖动；0/1/2 = 正在拖 X/Y/Z 轴；GizmoRotate 区分旋转环。</summary>
    public int GizmoAxis = -1;
    public bool GizmoRotate;
    public double GizmoLastValue;

    /// <summary>
    /// MOVE 拖拽的固定抓取原点（按下那一帧的轴心）与该帧的参数。拖动中**不要**用部件当前位置重算轴心：
    /// 轴心每帧跟着部件走会让参数与位移互相追逐（部件在抓点两侧来回跳）。
    /// 每帧用 "当前参数 − 起始参数" 作为**累计位移**（从按下时的位置算起），浮点不累加漂移。
    /// `GizmoAppliedParam` 已施加的**位移**（单位 m，按下时必须是 0，不是参数值——填成 startParam
    /// 会让按下帧立刻把部件往反方向跳 startParam，抓箭头尖端就是几个米的偏移）。
    /// </summary>
    public double GizmoPivotX;
    public double GizmoPivotY;
    public double GizmoPivotZ;
    public double GizmoStartParam;
    public double GizmoAppliedParam;
    public bool GizmoHasPivot;

    /// <summary>拖动期间冻结的手柄尺寸：否则部件沿轴靠近/远离相机时箭头长度重算，抓点会漂离光标。</summary>
    public double GizmoSize;

    public void ClosePartMenu()
    {
        PartMenuIndex = -1;
        ResourceDragPart = -1;
    }

    /// <summary>上一次保存/启动的结果提示（显示在竖栏底部，几秒后由 UI 自行忽略或覆盖）。</summary>
    public string Status = string.Empty;

    public void OnSidebarPartPressed(PartDefinition part)
    {
        // 点击竖栏部件：进入携带（空场景也一样），跟随光标，再点画面才放置。
        Craft.BeginCarry(part.Id);
    }

    /// <summary>点击场景里已放置的部件：拿起来重新调整位置（携带），再点画面放置。</summary>
    public bool TryPickUp(int partIndex) => Craft.TryPickUpPart(partIndex);

    public void CancelCarry()
    {
        Craft.CancelCarry();
    }
}

/// <summary>VAB 选中部件的三轴手柄（屏幕坐标）：移动是三根带箭头的轴，旋转是三个轴环。</summary>
internal sealed class VabGizmoView
{
    public bool Visible;
    public bool Rotate;
    public float2 Origin;
    public readonly float2[] AxisEnds = new float2[3];
    public readonly bool[] AxisValid = new bool[3];
    public readonly float2[][] Rings = new float2[3][];
    public int HoverAxis = -1;
    public int ActiveAxis = -1;
}

/// <summary>拿取部件时屏幕上的一个连接节点标记：节点位置、沿外法线的箭头端点、归属与吸附高亮。</summary>
internal readonly record struct VabNodeMarkerView(float2 Position, float2 NormalTip, bool Carried, bool Snapped);

/// <summary>
/// VAB 界面的纯绘制 + 屏幕布局（左侧竖栏、右上退出、ESC 菜单）。
/// 不创建 ImGui 窗口：所有元素画在 draw list 上，命中测试用同一套布局函数，避免窗口坐标/缩放漂移。
/// 所有文案用 ASCII（ImGui 默认字体没有中文/特殊符号字形）。
/// </summary>
internal static class VabUi
{
    private const float SidebarWidthBase = 250f;
    private const float SidebarMargin = 12f;
    private const float SidebarItemTop = 82f;
    private const float SidebarItemHeight = 92f;
    private const float SidebarItemGap = 10f;

    private const float ExitButtonWidth = 148f;
    private const float ExitButtonHeight = 40f;
    private const float ExitMargin = 20f;
    private const float LaunchButtonWidth = 116f;
    private const float SaveButtonWidth = 96f;
    private const float LoadButtonWidth = 96f;
    private const float TopButtonGap = 10f;

    private const float MenuPanelWidth = 380f;
    private const float MenuPanelHeight = 270f;
    private const float MenuButtonWidth = 280f;
    private const float MenuButtonHeight = 46f;

    public static float SidebarWidth(float scale) => SidebarWidthBase * scale;

    public static bool IsOverSidebar(float mouseX, float mouseY, int height, float scale) =>
        mouseX >= 0f && mouseX <= SidebarWidth(scale) && mouseY >= 0f && mouseY <= height;

    public static (float2 Min, float2 Max) ItemRect(int index, float scale)
    {
        float x0 = SidebarMargin * scale;
        float x1 = SidebarWidth(scale) - (SidebarMargin * scale);
        float y0 = SidebarItemTop * scale + (index * ((SidebarItemHeight + SidebarItemGap) * scale));
        float y1 = y0 + (SidebarItemHeight * scale);
        return (new float2(x0, y0), new float2(x1, y1));
    }

    public static int HitSidebarItem(float2 mouse, int partCount, float scale)
    {
        for (int i = 0; i < partCount; i++)
        {
            (float2 min, float2 max) = ItemRect(i, scale);
            if (mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y)
                return i;
        }

        return -1;
    }

    /// <summary>
    /// 竖栏卡片里给 3D 模型图标留出的透明框（屏幕像素）。渲染器用同一矩形把模型放在那个位置；
    /// 卡片背景只画框外的四块，里面露出场景里的 3D 模型与暗色底板。
    /// </summary>
    public static (float2 Min, float2 Max) ItemIconRect(int index, float scale)
    {
        (float2 min, float2 max) = ItemRect(index, scale);
        float2 center = new(min.X + (36f * scale), (min.Y + max.Y) * 0.5f);
        return (
            new float2(center.X - (25f * scale), center.Y - (27f * scale)),
            new float2(center.X + (25f * scale), center.Y + (27f * scale)));
    }

    /// <summary>把全部零件卡片的图标框填成渲染器要的图标槽位（模型用）。</summary>
    public static void FillIconSlots(
        IReadOnlyList<PartDefinition> parts,
        float scale,
        Span<RenderExtract.VabIconSlot> slots)
    {
        for (int i = 0; i < parts.Count && i < slots.Length; i++)
        {
            (float2 min, float2 max) = ItemIconRect(i, scale);
            slots[i] = new RenderExtract.VabIconSlot(
                parts[i].Id,
                (min.X + max.X) * 0.5f,
                (min.Y + max.Y) * 0.5f,
                max.X - min.X,
                max.Y - min.Y);
        }
    }

    public static (float2 Min, float2 Max) ExitRect(int width, float scale)
    {
        float x1 = width - (ExitMargin * scale);
        float x0 = x1 - (ExitButtonWidth * scale);
        float y0 = ExitMargin * scale;
        float y1 = y0 + (ExitButtonHeight * scale);
        return (new float2(x0, y0), new float2(x1, y1));
    }

    public static bool HitExitButton(float2 mouse, int width, float scale)
    {
        (float2 min, float2 max) = ExitRect(width, scale);
        return mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
    }

    public static (float2 Min, float2 Max) LaunchRect(int width, float scale)
    {
        (float2 exitMin, _) = ExitRect(width, scale);
        float x1 = exitMin.X - (TopButtonGap * scale);
        float x0 = x1 - (LaunchButtonWidth * scale);
        float y0 = ExitMargin * scale;
        return (new float2(x0, y0), new float2(x1, y0 + (ExitButtonHeight * scale)));
    }

    public static bool HitLaunchButton(float2 mouse, int width, float scale)
    {
        (float2 min, float2 max) = LaunchRect(width, scale);
        return mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
    }

    public static (float2 Min, float2 Max) SaveRect(int width, float scale)
    {
        (float2 launchMin, _) = LaunchRect(width, scale);
        float x1 = launchMin.X - (TopButtonGap * scale);
        float x0 = x1 - (SaveButtonWidth * scale);
        float y0 = ExitMargin * scale;
        return (new float2(x0, y0), new float2(x1, y0 + (ExitButtonHeight * scale)));
    }

    public static bool HitSaveButton(float2 mouse, int width, float scale)
    {
        (float2 min, float2 max) = SaveRect(width, scale);
        return mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
    }

    public static (float2 Min, float2 Max) LoadRect(int width, float scale)
    {
        (float2 saveMin, _) = SaveRect(width, scale);
        float x1 = saveMin.X - (TopButtonGap * scale);
        float x0 = x1 - (LoadButtonWidth * scale);
        float y0 = ExitMargin * scale;
        return (new float2(x0, y0), new float2(x1, y0 + (ExitButtonHeight * scale)));
    }

    public static bool HitLoadButton(float2 mouse, int width, float scale)
    {
        (float2 min, float2 max) = LoadRect(width, scale);
        return mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
    }

    /// <summary>右上角四个按钮（LOAD / SAVE / LAUNCH / EXIT VAB）任意一个被指到。</summary>
    public static bool IsOverTopButtons(float2 mouse, int width, float scale) =>
        HitExitButton(mouse, width, scale)
        || HitLaunchButton(mouse, width, scale)
        || HitSaveButton(mouse, width, scale)
        || HitLoadButton(mouse, width, scale);

    private static void DrawToolbar(
        ImDrawListPtr background,
        ImDrawListPtr foreground,
        ImFontPtr font,
        float2 mouse,
        int width,
        int height,
        float scale,
        VabSession session)
    {
        VabToolbarLayout layout = BuildToolbar(width, height, scale);
        bool busy = session.Craft.IsCarrying || session.MenuOpen;

        void Button(ImDrawListPtr dl, VabRect rect, string label, bool active, bool enabled = true)
        {
            bool hovered = enabled && rect.Contains(mouse);
            ImColor8 fill = !enabled
                ? new ImColor8(20, 25, 34, 190)
                : active
                    ? new ImColor8(38, 102, 152, 245)
                    : hovered ? new ImColor8(36, 54, 78, 245) : new ImColor8(21, 30, 45, 232);
            ImColor8 border = !enabled
                ? new ImColor8(42, 52, 68, 180)
                : active
                    ? new ImColor8(128, 212, 255, 255)
                    : hovered ? new ImColor8(124, 170, 224, 250) : new ImColor8(64, 86, 116, 230);
            ImColor8 textColor = !enabled
                ? new ImColor8(92, 104, 122, 200)
                : active ? new ImColor8(238, 250, 255, 255) : new ImColor8(206, 220, 238, 255);
            dl.AddRectFilled(rect.Min, rect.Max, fill, 3f * scale);
            dl.AddRect(rect.Min, rect.Max, border, 3f * scale);
            DrawCenteredText(dl, font, label, 11.5f * scale, rect.Min, rect.Max, textColor);
        }

        // 工具条底板
        float x0 = layout.SymMinus.Min.X - (5f * scale);
        float x1 = layout.WithConnected.Max.X + (5f * scale);
        background.AddRectFilled(new float2(x0, 8f * scale), new float2(x1, 46f * scale),
            new ImColor8(11, 16, 25, 220), 4f * scale);

        Button(foreground, layout.SymMinus, "-", false, !busy);
        DrawCenteredText(foreground, font, $"SYM {session.Craft.SymmetryCount}", 12f * scale,
            layout.SymLabel.Min, layout.SymLabel.Max, new ImColor8(228, 238, 252, 255));
        Button(foreground, layout.SymPlus, "+", false, !busy);

        string angleLabel = session.Craft.SurfaceAngleSnapDegrees <= 0.0
            ? "ANGLE FREE"
            : $"ANGLE {session.Craft.SurfaceAngleSnapDegrees:0}";
        Button(foreground, layout.Angle, angleLabel, false, !busy);

        bool customCenter = session.Craft.CustomSymmetryCenter;
        Button(foreground, layout.Center, customCenter ? "CENTER PART" : "CENTER ROOT", customCenter, !busy);
        Button(foreground, layout.Pick, session.PickCenterMode ? "PICK*" : "PICK", session.PickCenterMode, !busy);

        Button(foreground, layout.Move, "MOVE", session.Tool == VabToolMode.Move, !busy);
        Button(foreground, layout.Rotate, "ROTATE", session.Tool == VabToolMode.Rotate, !busy);
        Button(foreground, layout.WithConnected, session.IncludeConnected ? "WITH PARTS" : "SINGLE", session.IncludeConnected, !busy);

        if (session.PickCenterMode)
        {
            foreground.AddText(font, 12f * scale,
                new float2(layout.SymMinus.Min.X, 50f * scale),
                new ImColor8(255, 214, 140, 245), "Click a placed part to set the symmetry axis (Esc cancels)");
        }
        else if (session.Tool != VabToolMode.None && !session.Craft.IsCarrying)
        {
            string tip = session.Tool == VabToolMode.Move
                ? "MOVE: click a part, then drag the X / Y / Z arrow"
                : "ROTATE: click a part, then drag the X / Y / Z ring";
            foreground.AddText(font, 12f * scale,
                new float2(layout.SymMinus.Min.X, 50f * scale),
                new ImColor8(170, 210, 240, 235), tip + (session.IncludeConnected ? " (with attached)" : " (single)"));
        }
    }

    private static void DrawDeleteZone(
        ImDrawListPtr dl,
        ImFontPtr font,
        float2 mouse,
        int width,
        int height,
        float scale,
        VabSession session)
    {
        VabRect zone = DeleteZone(width, height, scale);
        bool active = session.Craft.IsCarrying;
        bool fromScene = active && session.Craft.CarriedFromScene;
        bool hovered = active && zone.Contains(mouse);
        if (!active)
        {
            dl.AddRectFilled(zone.Min, zone.Max, new ImColor8(18, 22, 30, 150), 4f * scale);
            dl.AddRect(zone.Min, zone.Max, new ImColor8(66, 76, 92, 170), 2f * scale);
            DrawCenteredText(dl, font, "DELETE BIN", 11f * scale, zone, new ImColor8(112, 124, 142, 190));
            return;
        }

        // 携带模式是"点击跟随、再点击放置"：删除也改成携带中点一下删除区即可（不用按住拖）。
        ImColor8 fill = hovered ? new ImColor8(132, 38, 44, 245) : new ImColor8(74, 28, 34, 225);
        ImColor8 border = hovered ? new ImColor8(255, 150, 150, 255) : new ImColor8(190, 90, 96, 240);
        dl.AddRectFilled(zone.Min, zone.Max, fill, 4f * scale);
        dl.AddRect(zone.Min, zone.Max, border, 2.5f * scale);
        string label = fromScene ? "CLICK TO DELETE" : "CLICK: DISCARD NEW PART";
        DrawCenteredText(dl, font, label, 10.5f * scale, zone,
            fromScene ? new ImColor8(255, 224, 224, 255) : new ImColor8(180, 190, 206, 235));
    }

    /// <summary>画拿取时的连接节点：空闲节点圆环 + 沿节点外法线的方向短线；吸附中的节点高亮放大。</summary>
    private static void DrawNodeMarkers(ImDrawListPtr dl, IReadOnlyList<VabNodeMarkerView> markers, float scale)
    {
        foreach (VabNodeMarkerView node in markers)
        {
            ImColor8 color = node.Snapped
                ? new ImColor8(255, 238, 150, 255)
                : node.Carried
                    ? new ImColor8(255, 184, 96, 245)
                    : new ImColor8(128, 226, 196, 240);
            float radius = (node.Snapped ? 7.5f : 5.0f) * scale;
            dl.AddLine(node.Position, node.NormalTip, color, (node.Snapped ? 2.2f : 1.6f) * scale);
            dl.AddCircleFilled(node.NormalTip, 2.0f * scale, color, 10);
            dl.AddCircleFilled(node.Position, radius * 0.35f, color, 12);
            dl.AddCircle(node.Position, radius, color, 16, (node.Snapped ? 2.4f : 1.8f) * scale);
        }
    }

    private static void DrawGizmo(ImDrawListPtr dl, ImFontPtr font, VabGizmoView gizmo, float scale)
    {
        if (!gizmo.Visible) return;

        static ImColor8 BaseColor(int axis) => axis switch
        {
            0 => new ImColor8(240, 88, 88, 245),
            1 => new ImColor8(92, 216, 118, 245),
            _ => new ImColor8(92, 150, 250, 245),
        };

        static ImColor8 HotColor(int axis) => axis switch
        {
            0 => new ImColor8(255, 150, 150, 255),
            1 => new ImColor8(160, 255, 186, 255),
            _ => new ImColor8(160, 205, 255, 255),
        };

        int active = gizmo.ActiveAxis;
        int hover = active >= 0 ? active : gizmo.HoverAxis;

        if (gizmo.Rotate)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                float2[]? ring = gizmo.Rings[axis];
                if (ring is null || ring.Length < 2) continue;
                bool hot = hover == axis;
                ImColor8 color = hot ? HotColor(axis) : BaseColor(axis);
                float thickness = (hot ? 3.2f : 2.0f) * scale;
                for (int i = 0; i < ring.Length - 1; i++)
                    dl.AddLine(ring[i], ring[i + 1], color, thickness);
            }
        }
        else
        {
            for (int axis = 0; axis < 3; axis++)
            {
                if (!gizmo.AxisValid[axis]) continue;
                float2 origin = gizmo.Origin;
                float2 end = gizmo.AxisEnds[axis];
                bool hot = hover == axis;
                ImColor8 color = hot ? HotColor(axis) : BaseColor(axis);
                float thickness = (hot ? 3.6f : 2.6f) * scale;
                dl.AddLine(origin, end, color, thickness);

                float2 delta = end - origin;
                float length = MathF.Sqrt((delta.X * delta.X) + (delta.Y * delta.Y));
                if (length > 1e-3f)
                {
                    float2 dir = delta / length;
                    float2 perp = new(-dir.Y, dir.X);
                    float2 baseCenter = end - (dir * (12f * scale));
                    float2 p1 = baseCenter + (perp * (5.5f * scale));
                    float2 p2 = baseCenter - (perp * (5.5f * scale));
                    dl.AddTriangleFilled(end, p1, p2, color);
                }

                string label = axis switch { 0 => "X", 1 => "Y", _ => "Z" };
                float2 labelPos = end + (delta / MathF.Max(length, 1e-3f) * (14f * scale))
                                  - new float2(4f * scale, 8f * scale);
                dl.AddText(font, 13f * scale, labelPos, color, label);
            }
        }

        dl.AddCircleFilled(gizmo.Origin, 4f * scale, new ImColor8(246, 248, 252, 255));
    }

    private static void DrawPartMenu(
        ImDrawListPtr dl,
        ImFontPtr font,
        int width,
        int height,
        float scale,
        VabSession session,
        IReadOnlyList<PartDefinition> parts)
    {
        VabPartMenuLayout layout = BuildPartMenu(
            session.Craft, session.PartMenuIndex, session.PartMenuPos, width, height, scale);
        dl.AddRectFilled(layout.Panel.Min, layout.Panel.Max, new ImColor8(13, 18, 28, 245), 4f * scale);
        dl.AddRect(layout.Panel.Min, layout.Panel.Max, new ImColor8(84, 112, 150, 240), 2f * scale);

        VabPartPlacement placement = session.Craft.Parts[session.PartMenuIndex];
        string title = placement.PartId;
        foreach (PartDefinition part in parts)
        {
            if (part.Id == placement.PartId)
            {
                title = part.DisplayName.StartsWith("Tulsat ", StringComparison.Ordinal)
                    ? part.DisplayName["Tulsat ".Length..]
                    : part.DisplayName;
                break;
            }
        }

        dl.AddText(font, 13f * scale,
            new float2(layout.Panel.Min.X + (10f * scale), layout.Panel.Min.Y + (8f * scale)),
            new ImColor8(238, 246, 255, 255), title);
        dl.AddText(font, 10.5f * scale,
            new float2(layout.Panel.Min.X + (10f * scale), layout.Panel.Min.Y + (26f * scale)),
            new ImColor8(136, 156, 184, 255), "RIGHT-CLICK PART MENU  -  drag bars to set load");

        if (layout.Rows.Count == 0)
        {
            dl.AddText(font, 12f * scale,
                new float2(layout.Panel.Min.X + (10f * scale), layout.Panel.Min.Y + (48f * scale)),
                new ImColor8(150, 166, 190, 255), "No resources on this part");
        }

        float2 mouse = ImGui.GetIO().MousePos;
        foreach ((ResourceType type, VabRect bar, double amount, double capacity) in layout.Rows)
        {
            DrawPartMenuResourceBar(dl, font, bar, type, amount, capacity, scale,
                session.ResourceDragPart == session.PartMenuIndex && session.ResourceDragType == type, mouse);
        }

        bool closeHovered = layout.Close.Contains(mouse);
        dl.AddRectFilled(layout.Close.Min, layout.Close.Max,
            closeHovered ? new ImColor8(86, 46, 52, 245) : new ImColor8(28, 36, 52, 240), 3f * scale);
        dl.AddRect(layout.Close.Min, layout.Close.Max,
            closeHovered ? new ImColor8(240, 140, 148, 255) : new ImColor8(76, 94, 122, 230), 2f * scale);
        DrawCenteredText(dl, font, "CLOSE", 12f * scale, layout.Close.Min, layout.Close.Max,
            new ImColor8(232, 240, 252, 255));
    }

    private static void DrawPartMenuResourceBar(
        ImDrawListPtr dl,
        ImFontPtr font,
        VabRect bar,
        ResourceType type,
        double amount,
        double capacity,
        float scale,
        bool editing,
        float2 mouse)
    {
        float fraction = capacity > 0.0 ? (float)Math.Clamp(amount / capacity, 0.0, 1.0) : 0f;
        dl.AddRectFilled(bar.Min, bar.Max, new ImColor8(22, 30, 44, 245), 3f * scale);
        if (fraction > 0f)
        {
            ImColor8 fill = type switch
            {
                ResourceType.LiquidHydrogen => new ImColor8(80, 170, 240, 245),
                ResourceType.LiquidOxygen => new ImColor8(70, 110, 225, 245),
                ResourceType.ElectricCharge => new ImColor8(235, 196, 70, 245),
                _ => new ImColor8(120, 200, 160, 245),
            };
            dl.AddRectFilled(bar.Min, new float2(bar.Min.X + (bar.Width * fraction), bar.Max.Y), fill, 3f * scale);
        }

        dl.AddRect(bar.Min, bar.Max,
            editing ? new ImColor8(255, 224, 150, 255) : new ImColor8(104, 132, 170, 240), 2f * scale);

        ResourceDefinition definition = ResourceCatalog.Get(type);
        string unit = ResourceCatalog.IsPropellant(type) ? " kg" : "";
        string text = $"{definition.Symbol}   {amount:F1} / {capacity:F1}{unit}";
        DrawCenteredText(dl, font, text, 11.5f * scale, bar.Min, bar.Max, new ImColor8(246, 250, 255, 255));
    }

    public static (float2 Min, float2 Max) MenuButtonRect(int index, int width, int height, float scale)
    {
        float panelX = (width - (MenuPanelWidth * scale)) * 0.5f;
        float panelY = (height - (MenuPanelHeight * scale)) * 0.5f;
        float x0 = panelX + ((MenuPanelWidth - MenuButtonWidth) * 0.5f * scale);
        float y0 = panelY + ((96f + (index * 62f)) * scale);
        return (new float2(x0, y0), new float2(x0 + (MenuButtonWidth * scale), y0 + (MenuButtonHeight * scale)));
    }

    public static bool HitMenuButton(int index, float2 mouse, int width, int height, float scale)
    {
        (float2 min, float2 max) = MenuButtonRect(index, width, height, scale);
        return mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
    }

    internal readonly record struct VabRect(float2 Min, float2 Max)
    {
        public bool Contains(float2 p) => p.X >= Min.X && p.X <= Max.X && p.Y >= Min.Y && p.Y <= Max.Y;
        public float Width => Max.X - Min.X;
        public float Height => Max.Y - Min.Y;
    }

    /// <summary>VAB 顶部建造工具条（对称数量 / 侧贴角度 / 对称中心 / 平移旋转工具 / 包含子树）的屏幕布局。</summary>
    internal sealed class VabToolbarLayout
    {
        public VabRect SymMinus, SymLabel, SymPlus, Angle, Center, Pick, Move, Rotate, WithConnected;
    }

    internal static VabToolbarLayout BuildToolbar(int width, int height, float scale)
    {
        float x = SidebarWidth(scale) + (14f * scale);
        float y = 12f * scale;
        float h = 28f * scale;
        float gap = 5f * scale;

        VabRect Next(float w)
        {
            var rect = new VabRect(new float2(x, y), new float2(x + (w * scale), y + h));
            x += (w * scale) + gap;
            return rect;
        }

        return new VabToolbarLayout
        {
            SymMinus = Next(22f),
            SymLabel = Next(58f),
            SymPlus = Next(22f),
            Angle = Next(96f),
            Center = Next(122f),
            Pick = Next(48f),
            Move = Next(62f),
            Rotate = Next(74f),
            WithConnected = Next(108f),
        };
    }

    internal static bool IsOverToolbar(float2 mouse, int width, int height, float scale)
    {
        VabToolbarLayout layout = BuildToolbar(width, height, scale);
        return layout.SymMinus.Contains(mouse) || layout.SymLabel.Contains(mouse) || layout.SymPlus.Contains(mouse)
               || layout.Angle.Contains(mouse) || layout.Center.Contains(mouse) || layout.Pick.Contains(mouse)
               || layout.Move.Contains(mouse) || layout.Rotate.Contains(mouse) || layout.WithConnected.Contains(mouse);
    }

    internal static VabRect DeleteZone(int width, int height, float scale)
    {
        float x1 = width - (20f * scale);
        float y1 = height - (52f * scale);
        float w = 176f * scale;
        float h = 58f * scale;
        return new VabRect(new float2(x1 - w, y1 - h), new float2(x1, y1));
    }

    internal static bool IsOverDeleteZone(float2 mouse, int width, int height, float scale) =>
        DeleteZone(width, height, scale).Contains(mouse);

    internal sealed class VabPartMenuLayout
    {
        public VabRect Panel;
        public VabRect Close;
        public readonly List<(ResourceType Type, VabRect Bar, double Amount, double Capacity)> Rows = new();
    }

    internal static VabPartMenuLayout BuildPartMenu(
        VabCraft craft, int partIndex, float2 menuPos, int width, int height, float scale)
    {
        IReadOnlyList<VabPartResourceState> resources = craft.GetPartResources(partIndex);
        float panelW = 286f * scale;
        float pad = 10f * scale;
        float headerH = 40f * scale;
        float rowH = 24f * scale;
        float rowGap = 5f * scale;
        float closeH = 26f * scale;
        float contentH = resources.Count == 0 ? (20f * scale) : ((resources.Count * rowH) + ((resources.Count - 1) * rowGap));
        float panelH = pad + headerH + contentH + (8f * scale) + closeH + pad;

        float x = Math.Clamp(menuPos.X + (14f * scale), 4f, MathF.Max(4f, width - panelW - 4f));
        float y = Math.Clamp(menuPos.Y + (14f * scale), 4f, MathF.Max(4f, height - panelH - 4f));
        var panel = new VabRect(new float2(x, y), new float2(x + panelW, y + panelH));
        var layout = new VabPartMenuLayout
        {
            Panel = panel,
            Close = new VabRect(
                new float2(x + pad, panel.Max.Y - pad - closeH),
                new float2(x + pad + (78f * scale), panel.Max.Y - pad)),
        };

        float rowY = y + pad + headerH;
        foreach (VabPartResourceState resource in resources)
        {
            var bar = new VabRect(
                new float2(x + pad, rowY),
                new float2(panel.Max.X - pad, rowY + rowH));
            layout.Rows.Add((resource.Type, bar, resource.Amount, resource.Capacity));
            rowY += rowH + rowGap;
        }

        return layout;
    }

    /// <summary>画整帧 VAB UI：竖向部件栏、退出按钮、底部操作提示；菜单打开时只画菜单遮罩。</summary>
    public static void Draw(
        int width,
        int height,
        float scale,
        VabSession session,
        IReadOnlyList<PartDefinition> parts,
        VabGizmoView? gizmo = null,
        IReadOnlyList<VabNodeMarkerView>? nodeMarkers = null)
    {
        if (session.MenuOpen)
        {
            DrawMenu(width, height, scale);
            return;
        }

        float2 mouse = ImGui.GetIO().MousePos;
        ImDrawListPtr background = ImGui.GetBackgroundDrawList();
        ImDrawListPtr foreground = ImGui.GetForegroundDrawList();
        ImFontPtr font = ImGui.GetFont();

        DrawSidebar(background, mouse, width, height, scale, session, parts, font);
        DrawTopButtons(foreground, mouse, width, scale, font);
        DrawToolbar(background, foreground, font, mouse, width, height, scale, session);
        DrawDeleteZone(foreground, font, mouse, width, height, scale, session);
        if (nodeMarkers is { Count: > 0 })
            DrawNodeMarkers(foreground, nodeMarkers, scale);
        if (gizmo is { Visible: true })
            DrawGizmo(foreground, font, gizmo, scale);
        DrawStaging(background, font, mouse, width, scale, session.Craft.GetStageGroups());
        DrawHints(foreground, width, height, scale, font);
        if (session.PartMenuIndex >= 0 && session.Craft.Count > 0
            && session.PartMenuIndex < session.Craft.Count)
            DrawPartMenu(foreground, font, width, height, scale, session, parts);
    }

    private static void DrawSidebar(
        ImDrawListPtr dl,
        float2 mouse,
        int width,
        int height,
        float scale,
        VabSession session,
        IReadOnlyList<PartDefinition> parts,
        ImFontPtr font)
    {
        float sidebarW = SidebarWidth(scale);

        // 竖栏底色避开每个卡片的图标框（draw list 不能擦除，只能按行拆成若干块画）：
        // 图标框里要露出 3D 场景里的零件模型，不能被半透明底色盖暗。
        ImColor8 sidebarBg = new(11, 15, 23, 235);
        float bandTop = 0f;
        for (int i = 0; i < parts.Count; i++)
        {
            (float2 iconMin, float2 iconMax) = ItemIconRect(i, scale);
            if (iconMin.Y > bandTop)
                dl.AddRectFilled(new float2(0f, bandTop), new float2(sidebarW, iconMin.Y), sidebarBg);
            if (iconMin.X > 0f)
                dl.AddRectFilled(new float2(0f, iconMin.Y), new float2(iconMin.X, iconMax.Y), sidebarBg);
            if (iconMax.X < sidebarW)
                dl.AddRectFilled(new float2(iconMax.X, iconMin.Y), new float2(sidebarW, iconMax.Y), sidebarBg);
            bandTop = iconMax.Y;
        }
        if (bandTop < height)
            dl.AddRectFilled(new float2(0f, bandTop), new float2(sidebarW, height), sidebarBg);

        dl.AddRectFilled(new float2(sidebarW - (2f * scale), 0f), new float2(sidebarW, height), new ImColor8(60, 82, 112, 200));
        dl.AddRectFilled(new float2(0f, 0f), new float2(sidebarW, 66f * scale), new ImColor8(17, 23, 34, 255));

        dl.AddText(font, 25f * scale, new float2(16f * scale, 12f * scale),
            new ImColor8(232, 241, 255, 255), "PARTS");
        dl.AddText(font, 12f * scale, new float2(17f * scale, 44f * scale),
            new ImColor8(135, 158, 190, 255), "VAB 96 x 72 x 135 m");

        for (int i = 0; i < parts.Count; i++)
        {
            PartDefinition part = parts[i];
            (float2 min, float2 max) = ItemRect(i, scale);
            bool hovered = mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
            bool carrying = session.Craft.CarriedPartId == part.Id;

            ImColor8 bg = carrying
                ? new ImColor8(32, 68, 104, 245)
                : hovered
                    ? new ImColor8(30, 43, 63, 240)
                    : new ImColor8(19, 26, 40, 225);
            ImColor8 border = carrying
                ? new ImColor8(96, 205, 255, 255)
                : hovered
                    ? new ImColor8(120, 155, 205, 240)
                    : new ImColor8(48, 63, 87, 210);

            (float2 iconMin, float2 iconMax) = ItemIconRect(i, scale);

            // 卡片底色只填图标框以外的四块：图标框本身留空，让场景里渲染的零件 3D 模型透出来。
            dl.AddRectFilled(min, new float2(max.X, iconMin.Y), bg);
            dl.AddRectFilled(new float2(min.X, iconMax.Y), max, bg);
            dl.AddRectFilled(new float2(min.X, iconMin.Y), new float2(iconMin.X, iconMax.Y), bg);
            dl.AddRectFilled(new float2(iconMax.X, iconMin.Y), new float2(max.X, iconMax.Y), bg);
            dl.AddRect(min, max, border, 4f * scale);
            dl.AddRect(iconMin, iconMax, new ImColor8(42, 56, 80, 200), 0f);

            float textX = min.X + (72f * scale);
            string shortName = part.DisplayName.StartsWith("Tulsat ", StringComparison.Ordinal)
                ? part.DisplayName["Tulsat ".Length..]
                : part.DisplayName;
            dl.AddText(font, 15f * scale, new float2(textX, min.Y + (15f * scale)),
                new ImColor8(232, 240, 252, 255), shortName);
            dl.AddText(font, 12f * scale, new float2(textX, min.Y + (40f * scale)),
                new ImColor8(154, 172, 198, 255), $"{part.Length:F1} m  {part.Diameter:F1} m");
            dl.AddText(font, 12f * scale, new float2(textX, min.Y + (58f * scale)),
                new ImColor8(126, 143, 168, 255), $"{part.DryMass:F0} kg");
        }

        // 底部状态与鼠标操作说明
        float footerY = (SidebarItemTop * scale)
                        + (parts.Count * ((SidebarItemHeight + SidebarItemGap) * scale))
                        + (16f * scale);
        dl.AddLine(
            new float2(SidebarMargin * scale, footerY),
            new float2(sidebarW - (SidebarMargin * scale), footerY),
            new ImColor8(52, 68, 92, 220), 1f);
        footerY += 14f * scale;

        string status = session.Craft.IsCarrying
            ? (session.Craft.CarrySnapped ? "Click to attach" : "Click to place (free)")
            : session.Craft.IsEmpty
                ? "Click a part to start"
                : "Click a part to add / pick up";

        dl.AddText(font, 13f * scale, new float2(SidebarMargin * scale, footerY),
            session.Craft.IsCarrying ? new ImColor8(112, 216, 255, 255) : new ImColor8(180, 197, 220, 255), status);
        footerY += 24f * scale;
        dl.AddText(font, 12f * scale, new float2(SidebarMargin * scale, footerY),
            new ImColor8(128, 146, 172, 255), $"Placed: {session.Craft.Count}");
        footerY += 40f * scale;
        dl.AddText(font, 11f * scale, new float2(SidebarMargin * scale, footerY),
            new ImColor8(110, 126, 150, 255), session.Craft.IsCarrying ? "Right-click / ESC: cancel" : "ESC: VAB menu");

        if (session.Status.Length > 0)
        {
            footerY += 24f * scale;
            dl.AddText(font, 11f * scale, new float2(SidebarMargin * scale, footerY),
                new ImColor8(130, 205, 170, 255), session.Status);
        }
    }

    private static void DrawTopButtons(ImDrawListPtr dl, float2 mouse, int width, float scale, ImFontPtr font)
    {
        DrawTopButton(dl, font, mouse, LoadRect(width, scale), scale, "LOAD",
            new ImColor8(30, 38, 54, 225), new ImColor8(78, 98, 128, 235),
            new ImColor8(48, 74, 108, 240), new ImColor8(140, 186, 240, 255), new ImColor8(228, 238, 252, 255));

        DrawTopButton(dl, font, mouse, SaveRect(width, scale), scale, "SAVE",
            new ImColor8(34, 48, 38, 225), new ImColor8(128, 172, 140, 235),
            new ImColor8(64, 104, 80, 240), new ImColor8(170, 232, 186, 255), new ImColor8(236, 246, 238, 255));

        DrawTopButton(dl, font, mouse, LaunchRect(width, scale), scale, "LAUNCH",
            new ImColor8(26, 54, 72, 232), new ImColor8(88, 150, 186, 240),
            new ImColor8(42, 104, 146, 250), new ImColor8(140, 214, 255, 255), new ImColor8(238, 248, 255, 255));

        (float2 min, float2 max) = ExitRect(width, scale);
        bool hovered = mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
        dl.AddRectFilled(min, max, hovered ? new ImColor8(122, 42, 48, 235) : new ImColor8(34, 25, 31, 220));
        dl.AddRect(min, max, hovered ? new ImColor8(255, 132, 132, 255) : new ImColor8(118, 78, 84, 230), 3f * scale);
        DrawCenteredText(dl, font, "EXIT VAB", 15f * scale, min, max, new ImColor8(245, 235, 235, 255));
    }

    private static void DrawTopButton(
        ImDrawListPtr dl, ImFontPtr font, float2 mouse, (float2 Min, float2 Max) rect, float scale,
        string label, ImColor8 normalFill, ImColor8 normalBorder, ImColor8 hoverFill, ImColor8 hoverBorder,
        ImColor8 textColor)
    {
        (float2 min, float2 max) = rect;
        bool hovered = mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
        dl.AddRectFilled(min, max, hovered ? hoverFill : normalFill);
        dl.AddRect(min, max, hovered ? hoverBorder : normalBorder, 3f * scale);
        DrawCenteredText(dl, font, label, 14f * scale, min, max, textColor);
    }

    private static void DrawHints(ImDrawListPtr dl, int width, int height, float scale, ImFontPtr font)
    {
        float sidebarW = SidebarWidth(scale);
        float y = height - (38f * scale);
        float x0 = sidebarW + (20f * scale);
        float x1 = width - (20f * scale);
        dl.AddRectFilled(new float2(x0, y - (7f * scale)), new float2(x1, y + (23f * scale)), new ImColor8(8, 12, 19, 185));
        string hint = "Click part: pick up, click again: place (node or free)   Drag empty: orbit   Wheel: zoom   Click bin: delete   Right-click: cancel";
        float2 size = font.CalcTextSizeA(13f * scale, float.MaxValue, 0f, hint);
        float2 pos = new(
            x0 + ((x1 - x0 - size.X) * 0.5f),
            y + (((30f * scale) - size.Y) * 0.5f) - (4f * scale));
        dl.AddText(font, 13f * scale, pos, new ImColor8(188, 204, 226, 255), hint);
    }

    // ── 分级面板（右侧竖列：最下面的 STAGE 1 最先触发，往上依次推后）──

    private const float StagingWidthBase = 206f;
    private const float StagingRightMargin = 16f;
    private const float StagingTopBase = 98f;
    private const float StagingHeaderHeight = 22f;
    private const float StagingRowHeight = 23f;
    private const float StagingCardPadBottom = 7f;
    private const float StagingCardGap = 7f;

    internal sealed class StagingRowLayout
    {
        public required VabStageAction Action;
        public float2 RowMin, RowMax, UpMin, UpMax, DownMin, DownMax;
    }

    internal sealed class StagingGroupLayout
    {
        public required int StageIndex;
        public float2 CardMin, CardMax;
        public readonly List<StagingRowLayout> Rows = new();
    }

    private static List<StagingGroupLayout> BuildStagingLayout(
        IReadOnlyList<VabStageGroup> groups, int width, float scale)
    {
        var result = new List<StagingGroupLayout>(groups.Count);
        if (groups.Count == 0) return result;

        float x1 = width - (StagingRightMargin * scale);
        float x0 = x1 - (StagingWidthBase * scale);
        float y = StagingTopBase * scale;

        // 屏幕上从高到低：先画最后触发的级（顶部），最先触发的 STAGE 1 落在最下面。
        for (int gi = groups.Count - 1; gi >= 0; gi--)
        {
            VabStageGroup group = groups[gi];
            float cardH = ((StagingHeaderHeight + (group.Actions.Count * StagingRowHeight) + StagingCardPadBottom) * scale);
            var layout = new StagingGroupLayout
            {
                StageIndex = group.Index,
                CardMin = new float2(x0, y),
                CardMax = new float2(x1, y + cardH),
            };

            float rowTop = y + (StagingHeaderHeight * scale);
            foreach (VabStageAction action in group.Actions)
            {
                float rowY = rowTop + (1f * scale);
                float rowH = (StagingRowHeight - 3f) * scale;
                float btnH = 16f * scale;
                float btnW = 18f * scale;
                float btnY = rowY + ((rowH - btnH) * 0.5f);

                float downX = x1 - (6f * scale) - btnW;
                float upX = downX - (2f * scale) - btnW;
                var row = new StagingRowLayout
                {
                    Action = action,
                    RowMin = new float2(x0 + (5f * scale), rowY),
                    RowMax = new float2(x1 - (5f * scale), rowY + rowH),
                    UpMin = new float2(upX, btnY),
                    UpMax = new float2(upX + btnW, btnY + btnH),
                    DownMin = new float2(downX, btnY),
                    DownMax = new float2(downX + btnW, btnY + btnH),
                };
                layout.Rows.Add(row);
                rowTop += StagingRowHeight * scale;
            }

            result.Add(layout);
            y += cardH + (StagingCardGap * scale);
        }

        return result;
    }

    public static string ShortStageName(string displayName)
    {
        string name = displayName.StartsWith("Tulsat ", StringComparison.Ordinal)
            ? displayName["Tulsat ".Length..]
            : displayName;
        const int maxLength = 15;
        return name.Length > maxLength ? name[..(maxLength - 2)] + ".." : name;
    }

    private static void DrawStaging(
        ImDrawListPtr dl,
        ImFontPtr font,
        float2 mouse,
        int width,
        float scale,
        IReadOnlyList<VabStageGroup> groups)
    {
        if (groups.Count == 0) return;

        List<StagingGroupLayout> layout = BuildStagingLayout(groups, width, scale);
        // 列标题
        float titleX = layout[0].CardMin.X;
        dl.AddText(font, 14f * scale, new float2(titleX, (StagingTopBase - 24f) * scale),
            new ImColor8(196, 214, 238, 255), "STAGING");
        dl.AddText(font, 10f * scale, new float2(titleX + (66f * scale), (StagingTopBase - 21f) * scale),
            new ImColor8(120, 140, 168, 255), "SPACE fires next");

        foreach (StagingGroupLayout group in layout)
        {
            dl.AddRectFilled(group.CardMin, group.CardMax, new ImColor8(15, 21, 32, 225));
            dl.AddRect(group.CardMin, group.CardMax, new ImColor8(56, 76, 104, 230), 4f * scale);

            string header = $"STAGE {group.StageIndex + 1}" + (group.StageIndex == 0 ? "  FIRST" : string.Empty);
            dl.AddText(font, 13f * scale,
                new float2(group.CardMin.X + (9f * scale), group.CardMin.Y + (4f * scale)),
                group.StageIndex == 0 ? new ImColor8(255, 214, 140, 255) : new ImColor8(214, 228, 246, 255),
                header);

            foreach (StagingRowLayout row in group.Rows)
            {
                bool engine = row.Action.Kind == StageActionKind.Engine;
                ImColor8 tagColor = engine ? new ImColor8(255, 188, 108, 255) : new ImColor8(126, 214, 240, 255);
                dl.AddRectFilled(row.RowMin, new float2(row.RowMax.X, row.RowMax.Y), new ImColor8(23, 31, 46, 235));
                string kind = engine ? "ENG" : "SEP";
                dl.AddText(font, 11f * scale,
                    new float2(row.RowMin.X + (5f * scale), row.RowMin.Y + (4f * scale)),
                    tagColor, kind);
                dl.AddText(font, 11f * scale,
                    new float2(row.RowMin.X + (32f * scale), row.RowMin.Y + (4f * scale)),
                    new ImColor8(222, 232, 246, 255), ShortStageName(row.Action.DisplayName));

                DrawStageAdjustButton(dl, font, mouse, scale, row.UpMin, row.UpMax, "^");
                DrawStageAdjustButton(dl, font, mouse, scale, row.DownMin, row.DownMax, "v");
            }
        }
    }

    private static void DrawStageAdjustButton(
        ImDrawListPtr dl, ImFontPtr font, float2 mouse, float scale, float2 min, float2 max, string label)
    {
        bool hovered = mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
        dl.AddRectFilled(min, max, hovered ? new ImColor8(56, 92, 132, 245) : new ImColor8(31, 43, 61, 235));
        dl.AddRect(min, max, hovered ? new ImColor8(140, 196, 250, 255) : new ImColor8(72, 92, 120, 220), 2f * scale);
        DrawCenteredText(dl, font, label, 12f * scale, min, max, new ImColor8(230, 238, 250, 255));
    }

    /// <summary>鼠标是否落在右侧分级面板（含列标题/卡片）上；落在面板里就不做画布拾取/旋转镜头。</summary>
    public static bool IsOverStaging(float2 mouse, int width, float scale, IReadOnlyList<VabStageGroup> groups)
    {
        if (groups.Count == 0) return false;
        List<StagingGroupLayout> layout = BuildStagingLayout(groups, width, scale);
        float x0 = layout[0].CardMin.X - (6f * scale);
        float top = (StagingTopBase - 28f) * scale;
        float bottom = layout[^1].CardMax.Y + (4f * scale);
        return mouse.X >= x0 && mouse.Y >= top && mouse.Y <= bottom;
    }

    /// <summary>命中分级行上的 ^ / v 按钮：返回部件下标与方向（+1 推后触发，-1 提前触发）。</summary>
    public static bool HitStagingButton(
        float2 mouse, int width, float scale, IReadOnlyList<VabStageGroup> groups,
        out int partIndex, out int direction)
    {
        partIndex = -1;
        direction = 0;
        if (groups.Count == 0) return false;

        foreach (StagingGroupLayout group in BuildStagingLayout(groups, width, scale))
        {
            foreach (StagingRowLayout row in group.Rows)
            {
                if (mouse.X >= row.UpMin.X && mouse.X <= row.UpMax.X && mouse.Y >= row.UpMin.Y && mouse.Y <= row.UpMax.Y)
                {
                    partIndex = row.Action.PartIndex;
                    direction = 1;
                    return true;
                }

                if (mouse.X >= row.DownMin.X && mouse.X <= row.DownMax.X && mouse.Y >= row.DownMin.Y && mouse.Y <= row.DownMax.Y)
                {
                    partIndex = row.Action.PartIndex;
                    direction = -1;
                    return true;
                }
            }
        }

        return false;
    }

    private static void DrawMenu(int width, int height, float scale)
    {
        ImDrawListPtr dl = ImGui.GetBackgroundDrawList();
        ImFontPtr font = ImGui.GetFont();
        float2 mouse = ImGui.GetIO().MousePos;

        dl.AddRectFilled(new float2(0f, 0f), new float2(width, height), new ImColor8(3, 6, 14, 185));

        float panelW = MenuPanelWidth * scale;
        float panelH = MenuPanelHeight * scale;
        float panelX = (width - panelW) * 0.5f;
        float panelY = (height - panelH) * 0.5f;

        dl.AddRectFilled(new float2(panelX, panelY), new float2(panelX + panelW, panelY + panelH),
            new ImColor8(16, 22, 33, 248));
        dl.AddRect(new float2(panelX, panelY), new float2(panelX + panelW, panelY + panelH),
            new ImColor8(74, 98, 132, 255), 4f * scale);

        string title = "VAB MENU";
        float titleSize = 30f * scale;
        float2 titleExtent = font.CalcTextSizeA(titleSize, float.MaxValue, 0f, title);
        dl.AddText(font, titleSize,
            new float2(panelX + ((panelW - titleExtent.X) * 0.5f), panelY + (28f * scale)),
            new ImColor8(235, 243, 255, 255), title);

        DrawMenuButton(dl, font, mouse, 0, width, height, scale, "RESUME");
        DrawMenuButton(dl, font, mouse, 1, width, height, scale, "EXIT TO GAME");
    }

    private static void DrawMenuButton(
        ImDrawListPtr dl,
        ImFontPtr font,
        float2 mouse,
        int index,
        int width,
        int height,
        float scale,
        string label)
    {
        (float2 min, float2 max) = MenuButtonRect(index, width, height, scale);
        bool hovered = mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;

        dl.AddRectFilled(min, max, hovered ? new ImColor8(42, 86, 136, 255) : new ImColor8(25, 36, 54, 255));
        dl.AddRect(min, max, hovered ? new ImColor8(120, 186, 255, 255) : new ImColor8(62, 82, 112, 255), 3f * scale);
        DrawCenteredText(dl, font, label, 19f * scale, min, max, new ImColor8(238, 245, 255, 255));
    }

    private static void DrawCenteredText(
        ImDrawListPtr dl,
        ImFontPtr font,
        string text,
        float fontSize,
        VabRect rect,
        ImColor8 color) => DrawCenteredText(dl, font, text, fontSize, rect.Min, rect.Max, color);

    private static void DrawCenteredText(
        ImDrawListPtr dl,
        ImFontPtr font,
        string text,
        float fontSize,
        float2 min,
        float2 max,
        ImColor8 color)
    {
        float2 extent = font.CalcTextSizeA(fontSize, float.MaxValue, 0f, text);
        float2 pos = new(
            min.X + ((max.X - min.X - extent.X) * 0.5f),
            min.Y + ((max.Y - min.Y - extent.Y) * 0.5f));
        dl.AddText(font, fontSize, pos, color, text);
    }
}
