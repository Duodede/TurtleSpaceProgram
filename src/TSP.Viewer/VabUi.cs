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

    /// <summary>ROTATE 拖拽的累计原始角度（未吸附）与已施加的吸附角度（按 ANGLE 步长取整）。</summary>
    public double GizmoRotationRaw;
    public double GizmoAppliedAngle;

    /// <summary>拖动期间冻结的手柄尺寸：否则部件沿轴靠近/远离相机时箭头长度重算，抓点会漂离光标。</summary>
    public double GizmoSize;

    /// <summary>零件栏按行滚动（3 个一行）：当前最上面一行是第几行（0 基）。</summary>
    public int SidebarScrollRow;

    /// <summary>零件栏右键信息框：打开中的零件下标（-1 关闭）与点击位置（面板锚点）。</summary>
    public int SidebarInfoIndex = -1;
    public float2 SidebarInfoPos;

    public void CloseSidebarInfo()
    {
        SidebarInfoIndex = -1;
    }

    public void ClosePartMenu()
    {
        PartMenuIndex = -1;
        ResourceDragPart = -1;
    }

    /// <summary>上一次保存/启动的结果提示（显示在竖栏底部，几秒后由 UI 自行忽略或覆盖）。</summary>
    public string Status = string.Empty;

    /// <summary>
    /// 点击零件栏零件：场景为空时**第一个零件直接悬浮放在房间中心**（不跟随光标）；
    /// 已有零件时进入携带、跟随光标，再点画面放置。返回是否直接放置了首件。
    /// </summary>
    public bool OnSidebarPartPressed(PartDefinition part) => Craft.ClickSidebarPart(part.Id) is not null;

    /// <summary>点击场景里已放置的部件：拿起来重新调整位置（携带），再点画面放置。</summary>
    public bool TryPickUp(int partIndex) => Craft.TryPickUpPart(partIndex);

    /// <summary>Alt+左键：复制部件及其全部子部件进入携带（原件留在场景里）。</summary>
    public bool TryPickUpCopy(int partIndex) => Craft.TryCarryCopy(partIndex);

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
    private const float SidebarItemTop = 74f;
    private const int SidebarColumns = 3;
    private const float SidebarCellSize = 70f;
    private const float SidebarCellGap = 8f;
    private const float SidebarBottomHeight = 224f;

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

    public static float SidebarGridTop(float scale) => SidebarItemTop * scale;

    public static float SidebarGridBottom(int height, float scale) => height - (SidebarBottomHeight * scale);

    /// <summary>零件栏网格区（不含顶部标题与底部对称工具面板）里能完整显示的行数。</summary>
    public static int SidebarVisibleRows(int height, float scale)
    {
        float available = SidebarGridBottom(height, scale) - SidebarGridTop(scale);
        float stride = (SidebarCellSize + SidebarCellGap) * scale;
        return Math.Max(1, (int)MathF.Floor((available + (SidebarCellGap * scale)) / stride));
    }

    public static int MaxSidebarScrollRow(int partCount, int height, float scale)
    {
        int rows = (partCount + SidebarColumns - 1) / SidebarColumns;
        return Math.Max(0, rows - SidebarVisibleRows(height, scale));
    }

    public static int ClampSidebarScroll(int row, int partCount, int height, float scale) =>
        Math.Clamp(row, 0, MaxSidebarScrollRow(partCount, height, scale));

    /// <summary>第 index 个零件卡片（正方形预览框，按 3 个一行排列、带滚动行偏移）的屏幕矩形。</summary>
    public static (float2 Min, float2 Max) ItemRect(int index, int scrollRow, float scale)
    {
        int col = index % SidebarColumns;
        int row = (index / SidebarColumns) - scrollRow;
        float size = SidebarCellSize * scale;
        float gap = SidebarCellGap * scale;
        float x0 = (SidebarMargin * scale) + (col * (size + gap));
        float y0 = SidebarGridTop(scale) + (row * (size + gap));
        return (new float2(x0, y0), new float2(x0 + size, y0 + size));
    }

    public static int HitSidebarItem(float2 mouse, int partCount, int height, int scrollRow, float scale)
    {
        float top = SidebarGridTop(scale);
        float bottom = SidebarGridBottom(height, scale);
        if (mouse.Y < top || mouse.Y > bottom) return -1;

        float stride = (SidebarCellSize + SidebarCellGap) * scale;
        float relX = mouse.X - (SidebarMargin * scale);
        float relY = (mouse.Y - top) + (scrollRow * stride);
        if (relX < 0f || relY < 0f) return -1;

        int col = (int)MathF.Floor(relX / stride);
        int row = (int)MathF.Floor(relY / stride);
        if (col < 0 || col >= SidebarColumns || row < 0) return -1;

        float localX = relX - (col * stride);
        float localY = relY - (row * stride);
        if (localX > SidebarCellSize * scale || localY > SidebarCellSize * scale) return -1;

        int index = (row * SidebarColumns) + col;
        return index < partCount ? index : -1;
    }

    /// <summary>零件卡片里给 3D 模型预览的透明框（屏幕像素）：整个正方形卡片就是预览框。</summary>
    public static (float2 Min, float2 Max) ItemIconRect(int index, int scrollRow, float scale) =>
        ItemRect(index, scrollRow, scale);

    /// <summary>把当前可见的零件卡片填成渲染器图标槽位（模型用），返回填了几个。</summary>
    public static int FillIconSlots(
        IReadOnlyList<PartDefinition> parts,
        int height,
        int scrollRow,
        float scale,
        Span<RenderExtract.VabIconSlot> slots)
    {
        float top = SidebarGridTop(scale);
        float bottom = SidebarGridBottom(height, scale);
        int count = 0;
        for (int i = 0; i < parts.Count && count < slots.Length; i++)
        {
            (float2 min, float2 max) = ItemRect(i, scrollRow, scale);
            if (min.Y < top - 0.01f || max.Y > bottom + 0.01f) continue;
            slots[count++] = new RenderExtract.VabIconSlot(
                parts[i].Id,
                (min.X + max.X) * 0.5f,
                (min.Y + max.Y) * 0.5f,
                max.X - min.X,
                max.Y - min.Y);
        }

        return count;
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

    private static void DrawToolButton(
        ImDrawListPtr dl, ImFontPtr font, VabRect rect, string label, bool active, bool enabled,
        float scale, float2 mouse)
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

        // 工具条底板：只放平移/旋转工具与包含子树（对称/角度工具在零件栏底部）
        float x0 = layout.Move.Min.X - (5f * scale);
        float x1 = layout.WithConnected.Max.X + (5f * scale);
        background.AddRectFilled(new float2(x0, 8f * scale), new float2(x1, 46f * scale),
            new ImColor8(11, 16, 25, 220), 4f * scale);

        DrawToolButton(foreground, font, layout.Move, "MOVE [1]", session.Tool == VabToolMode.Move, !busy, scale, mouse);
        DrawToolButton(foreground, font, layout.Rotate, "ROTATE [2]", session.Tool == VabToolMode.Rotate, !busy, scale, mouse);
        DrawToolButton(foreground, font, layout.WithConnected,
            session.IncludeConnected ? "WITH PARTS" : "SINGLE", session.IncludeConnected, !busy, scale, mouse);

        if (session.PickCenterMode)
        {
            foreground.AddText(font, 12f * scale,
                new float2(layout.Move.Min.X, 50f * scale),
                new ImColor8(255, 214, 140, 245), "Click a placed part to set the symmetry axis (Esc cancels)");
        }
        else if (session.Tool != VabToolMode.None && !session.Craft.IsCarrying)
        {
            string tip = session.Tool == VabToolMode.Move
                ? "MOVE: click a part, then drag the X / Y / Z arrow"
                : "ROTATE: click a part, then drag the X / Y / Z ring";
            foreground.AddText(font, 12f * scale,
                new float2(layout.Move.Min.X, 50f * scale),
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

    /// <summary>VAB 顶部建造工具条（平移、旋转、包含子树）。对称与角度工具在零件栏底部。</summary>
    internal sealed class VabToolbarLayout
    {
        public VabRect Move, Rotate, WithConnected;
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
            Move = Next(78f),
            Rotate = Next(90f),
            WithConnected = Next(108f),
        };
    }

    internal static bool IsOverToolbar(float2 mouse, int width, int height, float scale)
    {
        VabToolbarLayout layout = BuildToolbar(width, height, scale);
        return layout.Move.Contains(mouse) || layout.Rotate.Contains(mouse) || layout.WithConnected.Contains(mouse);
    }

    /// <summary>零件栏底部的对称与角度工具面板：对称数量、对称中心、拾取中心、角度限制。</summary>
    internal sealed class VabSidebarToolsLayout
    {
        public float Top;
        public VabRect SymMinus, SymLabel, SymPlus, Center, Pick, Angle, Panel;
    }

    internal static VabSidebarToolsLayout BuildSidebarTools(int height, float scale)
    {
        float top = SidebarGridBottom(height, scale);
        float x0 = SidebarMargin * scale;
        float w = SidebarWidth(scale) - (2f * SidebarMargin * scale);
        float h = 28f * scale;
        float button = 30f * scale;

        float y1 = top + (26f * scale);
        var minus = new VabRect(new float2(x0, y1), new float2(x0 + button, y1 + h));
        var label = new VabRect(new float2(x0 + button + (4f * scale), y1),
            new float2(x0 + w - button - (4f * scale), y1 + h));
        var plus = new VabRect(new float2(x0 + w - button, y1), new float2(x0 + w, y1 + h));

        float y2 = y1 + h + (6f * scale);
        float centerW = (w - (6f * scale)) * 0.64f;
        var center = new VabRect(new float2(x0, y2), new float2(x0 + centerW, y2 + h));
        var pick = new VabRect(new float2(x0 + centerW + (6f * scale), y2), new float2(x0 + w, y2 + h));

        float y3 = y2 + h + (6f * scale);
        var angle = new VabRect(new float2(x0, y3), new float2(x0 + w, y3 + h));

        return new VabSidebarToolsLayout
        {
            Top = top,
            Panel = new VabRect(new float2(0f, top), new float2(SidebarWidth(scale), height)),
            SymMinus = minus,
            SymLabel = label,
            SymPlus = plus,
            Center = center,
            Pick = pick,
            Angle = angle,
        };
    }

    // ── 零件栏右键信息框（大预览 + 名称 / 模块 / 简介）──

    internal sealed class VabPartInfoLayout
    {
        public VabRect Panel;
        public VabRect Preview;
        public VabRect Close;
        public string Title = string.Empty;
        public string Subtitle = string.Empty;
        public string ShapeLine = string.Empty;
        public readonly List<string> DescriptionLines = new();
        public readonly List<(string Title, List<string> Lines)> Modules = new();
    }

    internal static VabPartInfoLayout BuildPartInfo(PartDefinition part, float2 anchor, int width, int height, float scale)
    {
        ImFontPtr font = ImGui.GetFont();
        float panelW = 332f * scale;
        float pad = 12f * scale;
        float textW = panelW - (2f * pad);
        float previewSize = 116f * scale;

        var layout = new VabPartInfoLayout
        {
            Title = part.DisplayName,
            Subtitle = $"{part.Id}  /  {part.Shape}",
            ShapeLine = $"Size {part.Length:F1} x {part.Diameter:F1} m   Mass {part.DryMass:F0} kg",
        };

        if (!string.IsNullOrWhiteSpace(part.Description))
            layout.DescriptionLines.AddRange(WrapText(font, 12f * scale, textW, part.Description));

        foreach (PartModule module in part.Modules)
        {
            PartModuleDescription described = PartInspector.DescribeModule(module);
            var lines = new List<string>();
            if (described.Fields.Count > 0)
            {
                string summary = $"{described.Fields[0].Label}: {described.Fields[0].Value}";
                if (described.Fields.Count > 1)
                    summary += $"   {described.Fields[1].Label}: {described.Fields[1].Value}";
                lines.AddRange(WrapText(font, 11f * scale, textW, summary));
            }

            layout.Modules.Add((described.Title, lines));
        }

        float ContentHeight(float preview) =>
            pad + preview + (8f * scale)
            + (22f * scale) + (16f * scale) + (16f * scale)
            + (layout.DescriptionLines.Count > 0 ? ((6f * scale) + (layout.DescriptionLines.Count * 16f * scale)) : 0f)
            + ModuleBlockHeight(layout, scale)
            + (10f * scale) + (26f * scale) + pad;

        float panelH = ContentHeight(previewSize);
        float maxPanelH = MathF.Max(120f * scale, height - (16f * scale));
        if (panelH > maxPanelH)
        {
            float shrink = panelH - maxPanelH;
            previewSize = MathF.Max(56f * scale, previewSize - shrink);
            panelH = ContentHeight(previewSize);
        }

        float x = SidebarWidth(scale) + (16f * scale);
        if (x + panelW > width - (8f * scale))
            x = MathF.Max(8f * scale, width - panelW - (8f * scale));
        float maxY = MathF.Max(8f * scale, height - panelH - (8f * scale));
        float minY = MathF.Min(56f * scale, maxY);
        float y = Math.Clamp(anchor.Y - (36f * scale), minY, maxY);

        layout.Panel = new VabRect(new float2(x, y), new float2(x + panelW, y + panelH));
        layout.Preview = new VabRect(
            new float2(x + ((panelW - previewSize) * 0.5f), y + pad),
            new float2(x + ((panelW + previewSize) * 0.5f), y + pad + previewSize));
        layout.Close = new VabRect(
            new float2(x + pad, y + panelH - pad - (26f * scale)),
            new float2(x + pad + (84f * scale), y + panelH - pad));
        return layout;
    }

    private static float ModuleBlockHeight(VabPartInfoLayout layout, float scale)
    {
        float h = 0f;
        foreach ((_, List<string> lines) in layout.Modules)
            h += (16f * scale) + (lines.Count * 14.5f * scale) + (4f * scale);
        return h;
    }

    private static List<string> WrapText(ImFontPtr font, float size, float maxWidth, string text)
    {
        var lines = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return lines;

        foreach (string paragraph in text.Split('\n'))
        {
            string current = string.Empty;
            foreach (string word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = current.Length == 0 ? word : current + " " + word;
                if (current.Length == 0 || font.CalcTextSizeA(size, float.MaxValue, 0f, candidate).X <= maxWidth)
                    current = candidate;
                else
                {
                    lines.Add(current);
                    current = word;
                }
            }

            if (current.Length > 0) lines.Add(current);
        }

        return lines;
    }

    private static void DrawSidebarInfo(ImDrawListPtr dl, ImFontPtr font, VabPartInfoLayout layout, float scale)
    {
        VabRect panel = layout.Panel;
        VabRect preview = layout.Preview;
        ImColor8 bg = new(13, 18, 28, 248);

        // 面板底色避开大预览框（露出场景里渲染的 3D 零件模型）
        dl.AddRectFilled(panel.Min, new float2(panel.Max.X, preview.Min.Y), bg);
        dl.AddRectFilled(new float2(panel.Min.X, preview.Max.Y), panel.Max, bg);
        dl.AddRectFilled(new float2(panel.Min.X, preview.Min.Y), new float2(preview.Min.X, preview.Max.Y), bg);
        dl.AddRectFilled(new float2(preview.Max.X, preview.Min.Y), new float2(panel.Max.X, preview.Max.Y), bg);
        dl.AddRect(panel.Min, panel.Max, new ImColor8(96, 128, 172, 245), 2f * scale);
        dl.AddRect(preview.Min, preview.Max, new ImColor8(46, 62, 88, 225), 1.2f * scale);

        float x = panel.Min.X + (12f * scale);
        float y = preview.Max.Y + (8f * scale);
        dl.AddText(font, 15f * scale, new float2(x, y), new ImColor8(238, 246, 255, 255), layout.Title);
        y += 22f * scale;
        dl.AddText(font, 11f * scale, new float2(x, y), new ImColor8(142, 162, 190, 255), layout.Subtitle);
        y += 16f * scale;
        dl.AddText(font, 11f * scale, new float2(x, y), new ImColor8(162, 180, 206, 255), layout.ShapeLine);
        y += 16f * scale;

        foreach (string line in layout.DescriptionLines)
        {
            dl.AddText(font, 12f * scale, new float2(x, y), new ImColor8(196, 212, 234, 255), line);
            y += 16f * scale;
        }

        if (layout.DescriptionLines.Count > 0) y += 6f * scale;

        foreach ((string title, List<string> lines) in layout.Modules)
        {
            dl.AddText(font, 11.5f * scale, new float2(x, y), new ImColor8(120, 200, 255, 255), title);
            y += 16f * scale;
            foreach (string line in lines)
            {
                dl.AddText(font, 11f * scale, new float2(x, y), new ImColor8(188, 202, 222, 255), line);
                y += 14.5f * scale;
            }

            y += 4f * scale;
        }

        float2 mouse = ImGui.GetIO().MousePos;
        bool closeHovered = layout.Close.Contains(mouse);
        dl.AddRectFilled(layout.Close.Min, layout.Close.Max,
            closeHovered ? new ImColor8(86, 46, 52, 245) : new ImColor8(28, 36, 52, 240), 3f * scale);
        dl.AddRect(layout.Close.Min, layout.Close.Max,
            closeHovered ? new ImColor8(240, 140, 148, 255) : new ImColor8(76, 94, 122, 230), 2f * scale);
        DrawCenteredText(dl, font, "CLOSE", 12f * scale, layout.Close.Min, layout.Close.Max,
            new ImColor8(232, 240, 252, 255));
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
        if (session.SidebarInfoIndex >= 0 && session.SidebarInfoIndex < parts.Count)
        {
            VabPartInfoLayout info = BuildPartInfo(
                parts[session.SidebarInfoIndex], session.SidebarInfoPos, width, height, scale);
            DrawSidebarInfo(foreground, font, info, scale);
        }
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
        float gridTop = SidebarGridTop(scale);
        float gridBottom = SidebarGridBottom(height, scale);
        int scrollRow = ClampSidebarScroll(session.SidebarScrollRow, parts.Count, height, scale);
        session.SidebarScrollRow = scrollRow;

        ImColor8 sidebarBg = new(11, 15, 23, 235);
        float cellSize = SidebarCellSize * scale;
        float gap = SidebarCellGap * scale;
        float stride = cellSize + gap;

        // 顶部标题区
        dl.AddRectFilled(new float2(0f, 0f), new float2(sidebarW, gridTop), new ImColor8(17, 23, 34, 255));

        // 网格区：背景按行拆开，把每个可见卡片的正方形预览框留空（场景里的 3D 模型从洞里透出来）。
        float cursorY = gridTop;
        for (int i = 0; i < parts.Count; i++)
        {
            (float2 min, float2 max) = ItemRect(i, scrollRow, scale);
            // 与 FillIconSlots 用同一可见判据：只画完整落在网格视口里的行，避免半截卡片伸进底部面板。
            if (min.Y < gridTop - 0.01f || max.Y > gridBottom + 0.01f) continue;
            if (min.Y > cursorY)
                dl.AddRectFilled(new float2(0f, cursorY), new float2(sidebarW, MathF.Min(min.Y, gridBottom)), sidebarBg);

            if (i % SidebarColumns == 0)
            {
                float rowTop = MathF.Max(min.Y, gridTop);
                float rowBottom = MathF.Min(max.Y, gridBottom);
                dl.AddRectFilled(new float2(0f, rowTop), new float2(min.X, rowBottom), sidebarBg);
                for (int col = 0; col < SidebarColumns; col++)
                {
                    float cellLeft = (SidebarMargin * scale) + (col * stride);
                    float cellRight = cellLeft + cellSize;
                    if (col > 0)
                        dl.AddRectFilled(new float2(cellLeft - gap, rowTop), new float2(cellLeft, rowBottom), sidebarBg);
                    if (col == SidebarColumns - 1)
                        dl.AddRectFilled(new float2(cellRight, rowTop), new float2(sidebarW, rowBottom), sidebarBg);
                }
            }

            cursorY = MathF.Max(cursorY, MathF.Min(max.Y, gridBottom));
        }
        if (cursorY < gridBottom)
            dl.AddRectFilled(new float2(0f, cursorY), new float2(sidebarW, gridBottom), sidebarBg);

        // 底部对称工具面板底色
        dl.AddRectFilled(new float2(0f, gridBottom), new float2(sidebarW - (2f * scale), height),
            new ImColor8(15, 20, 30, 250));
        // 右侧竖线与顶部分隔
        dl.AddRectFilled(new float2(sidebarW - (2f * scale), 0f), new float2(sidebarW, height),
            new ImColor8(60, 82, 112, 200));
        dl.AddRectFilled(new float2(0f, 64f * scale), new float2(sidebarW - (2f * scale), 66f * scale),
            new ImColor8(38, 52, 74, 230));

        dl.AddText(font, 25f * scale, new float2(16f * scale, 10f * scale),
            new ImColor8(232, 241, 255, 255), "PARTS");
        string scrollInfo = MaxSidebarScrollRow(parts.Count, height, scale) > 0
            ? $"3 per row  -  scroll {scrollRow + 1}/{(parts.Count + SidebarColumns - 1) / SidebarColumns - SidebarVisibleRows(height, scale) + 1}"
            : "3 per row  -  right-click info";
        dl.AddText(font, 11f * scale, new float2(17f * scale, 45f * scale),
            new ImColor8(135, 158, 190, 255), scrollInfo);

        // 卡片：只画正方形预览框的边框（内部留空给 3D 模型）
        for (int i = 0; i < parts.Count; i++)
        {
            (float2 min, float2 max) = ItemRect(i, scrollRow, scale);
            if (min.Y < gridTop - 0.01f || max.Y > gridBottom + 0.01f) continue;

            PartDefinition part = parts[i];
            bool hovered = mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y
                && mouse.Y >= gridTop && mouse.Y <= gridBottom;
            bool carrying = session.Craft.CarriedPartId == part.Id;
            bool info = session.SidebarInfoIndex == i;

            ImColor8 border = carrying
                ? new ImColor8(96, 205, 255, 255)
                : info
                    ? new ImColor8(255, 196, 110, 255)
                    : hovered
                        ? new ImColor8(150, 190, 240, 250)
                        : new ImColor8(50, 66, 92, 220);
            float thickness = (carrying || info || hovered ? 2.2f : 1.2f) * scale;
            dl.AddRect(min, max, border, 4f * scale, 0, thickness);
            if (hovered && !carrying && !info)
                dl.AddRectFilled(max - new float2(8f * scale, 14f * scale), max - new float2(3f * scale, 3f * scale),
                    new ImColor8(140, 190, 240, 220), 1.5f * scale);
        }

        // 滚动条（只有多于一屏时显示）
        int totalRows = (parts.Count + SidebarColumns - 1) / SidebarColumns;
        int visibleRows = SidebarVisibleRows(height, scale);
        int maxScroll = MaxSidebarScrollRow(parts.Count, height, scale);
        if (totalRows > visibleRows)
        {
            float trackX0 = sidebarW - (10f * scale);
            float trackX1 = sidebarW - (5f * scale);
            float trackTop = gridTop + (2f * scale);
            float trackBottom = gridBottom - (2f * scale);
            dl.AddRectFilled(new float2(trackX0, trackTop), new float2(trackX1, trackBottom),
                new ImColor8(28, 38, 56, 220), 2f * scale);
            float thumbH = MathF.Max(22f * scale, (trackBottom - trackTop) * (visibleRows / (float)totalRows));
            float t = maxScroll > 0 ? scrollRow / (float)maxScroll : 0f;
            float thumbY = trackTop + ((trackBottom - trackTop - thumbH) * t);
            dl.AddRectFilled(new float2(trackX0, thumbY), new float2(trackX1, thumbY + thumbH),
                new ImColor8(112, 152, 204, 245), 2f * scale);
        }

        // ── 底部对称工具面板 ──
        VabSidebarToolsLayout tools = BuildSidebarTools(height, scale);
        bool busy = session.Craft.IsCarrying || session.MenuOpen;
        dl.AddLine(new float2(SidebarMargin * scale, tools.Top),
            new float2(sidebarW - (SidebarMargin * scale), tools.Top),
            new ImColor8(68, 90, 124, 235), 1f * scale);
        dl.AddText(font, 10.5f * scale, new float2(SidebarMargin * scale, tools.Top + (8f * scale)),
            new ImColor8(128, 158, 196, 255), "SYMMETRY");

        DrawToolButton(dl, font, tools.SymMinus, "-", false, !busy, scale, mouse);
        DrawCenteredText(dl, font, $"SYM {session.Craft.SymmetryCount}", 12f * scale,
            tools.SymLabel.Min, tools.SymLabel.Max, new ImColor8(228, 238, 252, 255));
        DrawToolButton(dl, font, tools.SymPlus, "+", false, !busy, scale, mouse);

        bool customCenter = session.Craft.CustomSymmetryCenter;
        DrawToolButton(dl, font, tools.Center, customCenter ? "CENTER PART" : "CENTER ROOT",
            customCenter, !busy, scale, mouse);
        DrawToolButton(dl, font, tools.Pick, session.PickCenterMode ? "PICK*" : "PICK",
            session.PickCenterMode, !busy, scale, mouse);

        string angleLabel = session.Craft.SurfaceAngleSnapDegrees <= 0.0
            ? "ANGLE FREE"
            : $"ANGLE {session.Craft.SurfaceAngleSnapDegrees:0}";
        DrawToolButton(dl, font, tools.Angle, angleLabel, false, !busy, scale, mouse);

        float y = tools.Top + (130f * scale);
        string status = session.Craft.IsCarrying
            ? (session.Craft.CarrySnapped ? "Click to attach" : "Click to place (free)")
            : session.Craft.IsEmpty
                ? "Click a part to start"
                : "Click a part to add / pick up";
        dl.AddText(font, 12f * scale, new float2(SidebarMargin * scale, y),
            session.Craft.IsCarrying ? new ImColor8(112, 216, 255, 255) : new ImColor8(180, 197, 220, 255), status);
        y += 21f * scale;
        dl.AddText(font, 11.5f * scale, new float2(SidebarMargin * scale, y),
            new ImColor8(140, 158, 184, 255), $"Placed: {session.Craft.Count}");
        y += 23f * scale;
        dl.AddText(font, 10.5f * scale, new float2(SidebarMargin * scale, y),
            new ImColor8(112, 130, 156, 255),
            session.Craft.IsCarrying ? "Right-click / ESC: cancel" : "Right-click part: info   ESC: menu");

        if (session.Status.Length > 0)
        {
            y += 21f * scale;
            dl.AddText(font, 10.5f * scale, new float2(SidebarMargin * scale, y),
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
