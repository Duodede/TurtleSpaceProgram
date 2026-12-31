using System;
using System.Collections.Generic;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using TSP.Core.Editor;
using TSP.Core.Parts;

namespace TSP.Viewer;

/// <summary>
/// VAB 一帧里的会话状态：已放部件、镜头、菜单与"携带部件"的鼠标手势。
/// 部件放置语义与镜头数学都在 TSP.Core.Editor（可 headless 单测）；这里只把它们和窗口输入接起来。
/// </summary>
internal sealed class VabSession
{
    public readonly VabCraft Craft = new();
    public readonly VabOrbitCamera Camera = new();

    public bool MenuOpen;

    /// <summary>触发"携带"的那次鼠标左键是否仍按着（用于区分"拖进画面松手放置"和"点选后再点画面"）。</summary>
    public bool CarryPressHeld;

    /// <summary>上一次保存/启动的结果提示（显示在竖栏底部，几秒后由 UI 自行忽略或覆盖）。</summary>
    public string Status = string.Empty;

    public void OnSidebarPartPressed(PartDefinition part)
    {
        // 空场景：ClickSidebarPart 直接悬浮放置并返回记录；非空场景：进入携带（或换携带部件）。
        Craft.ClickSidebarPart(part.Id);
        CarryPressHeld = Craft.IsCarrying;
    }

    /// <summary>点击场景里已放置的部件：拿起来重新调整位置（携带）；松手/再点击时按吸附位置放置。</summary>
    public bool TryPickUp(int partIndex)
    {
        if (!Craft.TryPickUpPart(partIndex)) return false;

        CarryPressHeld = true;
        return true;
    }

    public void CancelCarry()
    {
        Craft.CancelCarry();
        CarryPressHeld = false;
    }
}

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

    /// <summary>画整帧 VAB UI：竖向部件栏、退出按钮、底部操作提示；菜单打开时只画菜单遮罩。</summary>
    public static void Draw(
        int width,
        int height,
        float scale,
        VabSession session,
        IReadOnlyList<PartDefinition> parts)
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
        DrawStaging(background, font, mouse, width, scale, session.Craft.GetStageGroups());
        DrawHints(foreground, width, height, scale, font);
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
            ? (session.Craft.CarrySnapped ? "Click to attach" : "Aim: caps stack / side surface")
            : session.Craft.IsEmpty
                ? "Click a part to place"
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
        string hint = "Drag empty space: orbit    Wheel: up / down    Shift+Wheel: zoom    Caps: stack    Side: surface";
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
