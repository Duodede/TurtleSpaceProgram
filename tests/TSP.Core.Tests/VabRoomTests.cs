using System;
using System.Collections.Generic;
using TSP.Core.Editor;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using Xunit;

namespace TSP.Core.Tests;

public class VabRoomTests
{
    private static PartDefinition Def(string id) => PartCatalog.Find(id)!;

    [Fact]
    public void 房间尺寸为九十六乘七十二乘一百三十五米()
    {
        Assert.Equal(96.0, VabRoom.Width, 9);
        Assert.Equal(72.0, VabRoom.Depth, 9);
        Assert.Equal(135.0, VabRoom.Height, 9);
        Assert.Equal(48.0, VabRoom.HalfWidth, 9);
        Assert.Equal(36.0, VabRoom.HalfDepth, 9);
        Assert.True(VabRoom.Contains(47.0, 134.0, 35.0));
        Assert.False(VabRoom.Contains(49.0, 1.0, 0.0));
        Assert.False(VabRoom.Contains(0.0, 136.0, 0.0));
        Assert.False(VabRoom.Contains(0.0, -0.1, 0.0));
    }

    [Fact]
    public void 空场景点击部件悬浮在房间半空()
    {
        var craft = new VabCraft();
        Assert.True(craft.IsEmpty);

        VabPartPlacement? placed = craft.ClickSidebarPart("tsp-engine-3m");

        Assert.True(placed.HasValue);
        VabPartPlacement part = placed!.Value;
        Assert.Equal(0.0, part.X, 9);
        Assert.Equal(0.0, part.Z, 9);
        Assert.Equal((VabRoom.Height - Def("tsp-engine-3m").Length) * 0.5, part.BaseY, 9);
        Assert.True(part.BaseY > 10.0, "首件应该悬在空中而不是放地面");
        Assert.Equal(VabRoom.Height * 0.5, part.CenterY(Def("tsp-engine-3m")), 9);
        Assert.Single(craft.Parts);
        Assert.False(craft.IsCarrying);
    }

    [Fact]
    public void 非空场景点击部件进入携带并吸附到已放部件顶部()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        VabPartPlacement engine = craft.Parts[0];

        Assert.Null(craft.ClickSidebarPart("tsp-tank-3m"));
        Assert.True(craft.IsCarrying);
        Assert.False(craft.CarrySnapped);
        Assert.Single(craft.Parts); // 还没放置

        // 没吸附到任何节点时也能自由放置（临时放在边上，不连主装配体）——另见自由放置测试。
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: true));
        Assert.True(craft.CarrySnapped);
        Assert.Equal(engine.X, craft.CarryX, 9);
        Assert.Equal(engine.Z, craft.CarryZ, 9);
        Assert.Equal(engine.BaseY + Def("tsp-engine-3m").Length, craft.CarryBaseY, 9);

        VabPartPlacement? placed = craft.ConfirmCarry();
        Assert.True(placed.HasValue);
        Assert.Equal("tsp-tank-3m", placed!.Value.PartId);
        Assert.Equal(2, craft.Count);
        Assert.False(craft.IsCarrying);
    }

    [Fact]
    public void 携带部件可以吸附到已放部件底部()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        VabPartPlacement engine = craft.Parts[0];
        craft.ClickSidebarPart("tsp-tank-3m");

        Assert.True(craft.TrySnapCarryTo(0, preferAbove: false));
        Assert.Equal(engine.BaseY - Def("tsp-tank-3m").Length, craft.CarryBaseY, 9);

        Assert.NotNull(craft.ConfirmCarry());
        Assert.Equal(engine.BaseY - Def("tsp-tank-3m").Length, craft.Parts[1].BaseY, 9);
    }

    [Fact]
    public void 点击已放置部件可拿起并取消还原()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        craft.PlaceAttached("tsp-tank-3m", 0, onTop: true);
        VabPartPlacement original = craft.Parts[1];

        Assert.True(craft.TryPickUpPart(1));
        Assert.True(craft.IsCarrying);
        Assert.Equal("tsp-tank-3m", craft.CarriedPartId);
        Assert.Equal(1, craft.Count); // 已从场景里拿起来

        craft.CancelCarry();
        Assert.False(craft.IsCarrying);
        Assert.Equal(2, craft.Count);
        Assert.Equal(original, craft.Parts[^1]);
    }

    [Fact]
    public void 拿起的部件可以改接到另一个节点再确认()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        craft.PlaceAttached("tsp-tank-3m", 0, onTop: true);

        Assert.True(craft.TryPickUpPart(1));
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: false));
        Assert.NotNull(craft.ConfirmCarry());

        Assert.Equal(2, craft.Count);
        VabPartPlacement engine = craft.Parts[0];
        VabPartPlacement tank = craft.Parts[1];
        Assert.Equal(engine.BaseY - Def("tsp-tank-3m").Length, tank.BaseY, 9);
        Assert.True(tank.BaseY + Def("tsp-tank-3m").Length < engine.BaseY + 1e-9);
    }

    [Fact]
    public void 首选节点被占用时改试另一节点()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        craft.PlaceAttached("tsp-tank-3m", 0, onTop: true); // 发动机顶部被贮箱占用
        craft.ClickSidebarPart("tsp-control-3m");

        Assert.True(craft.TrySnapCarryTo(0, preferAbove: true));
        VabPartPlacement engine = craft.Parts[0];
        Assert.Equal(engine.BaseY - Def("tsp-control-3m").Length, craft.CarryBaseY, 9);
    }

    [Fact]
    public void 两个节点都被占用时无法吸附()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        craft.PlaceAttached("tsp-tank-3m", 0, onTop: true);
        craft.PlaceAttached("tsp-control-3m", 1, onTop: true);
        craft.ClickSidebarPart("tsp-nose-3m");

        // 贮箱上下两个节点分别被发动机和控制舱占用 → 不可吸附
        Assert.False(craft.TrySnapCarryTo(1, preferAbove: true));
        Assert.False(craft.CarrySnapped);
        Assert.Equal(3, craft.Count);

        // 控制舱顶部还空着 → 头锥可以接上去
        Assert.True(craft.TrySnapCarryTo(2, preferAbove: true));
        Assert.True(craft.CarrySnapped);
    }

    [Fact]
    public void 射线拾取最近的部件与命中高度()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        VabPartPlacement engine = craft.Parts[0];
        PartDefinition engineDef = Def("tsp-engine-3m");
        craft.PlaceAttached("tsp-tank-3m", 0, onTop: true);
        VabPartPlacement tank = craft.Parts[1];
        PartDefinition tankDef = Def("tsp-tank-3m");

        var direction = new Double3(0.0, 0.0, -1.0);

        double tankCenterY = tank.BaseY + (tankDef.Length * 0.5);
        Assert.True(craft.Raycast(new Double3(0.0, tankCenterY, 20.0), direction, out int index, out double hitY));
        Assert.Equal(1, index);
        Assert.Equal(tankCenterY, hitY, 6);

        double engineCenterY = engine.BaseY + (engineDef.Length * 0.5);
        Assert.True(craft.Raycast(new Double3(0.0, engineCenterY, 20.0), direction, out index, out hitY));
        Assert.Equal(0, index);
        Assert.Equal(engineCenterY, hitY, 6);

        Assert.False(craft.Raycast(new Double3(5.0, tankCenterY, 20.0), direction, out _, out _));
    }

    [Fact]
    public void 鼠标射线指向部件上半吸顶部下半吸底部()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        VabPartPlacement engine = craft.Parts[0];
        PartDefinition engineDef = Def("tsp-engine-3m");
        craft.ClickSidebarPart("tsp-tank-3m");

        var direction = new Double3(0.0, 0.0, -1.0);
        double upperY = engine.BaseY + (engineDef.Length * 0.9);
        Assert.True(craft.TrySnapCarryByRay(new Double3(0.0, upperY, 20.0), direction, out int hitIndex));
        Assert.Equal(0, hitIndex);
        Assert.Equal(engine.BaseY + engineDef.Length, craft.CarryBaseY, 9);

        double lowerY = engine.BaseY + (engineDef.Length * 0.1);
        Assert.True(craft.TrySnapCarryByRay(new Double3(0.0, lowerY, 20.0), direction, out hitIndex));
        Assert.Equal(0, hitIndex);
        Assert.Equal(engine.BaseY - Def("tsp-tank-3m").Length, craft.CarryBaseY, 9);
    }

    [Fact]
    public void 射线指向部件中段侧壁可以侧贴()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        VabPartPlacement engine = craft.Parts[0];
        PartDefinition engineDef = Def("tsp-engine-3m");
        craft.ClickSidebarPart("tsp-tank-3m");

        // 瞄准发动机中段侧壁（+Z 方向打过去）
        double midY = engine.BaseY + (engineDef.Length * 0.5);
        var origin = new Double3(0.0, midY, 20.0);
        var direction = new Double3(0.0, 0.0, -1.0);

        Assert.True(craft.TrySnapCarryByRay(origin, direction, out int hitIndex));
        Assert.Equal(0, hitIndex);
        Assert.True(craft.CarrySnapped);

        double expectedOffset = (engineDef.Diameter * 0.5) + (Def("tsp-tank-3m").Diameter * 0.5) + 0.02;
        Assert.Equal(0.0, craft.CarryX, 6);
        Assert.Equal(expectedOffset, craft.CarryZ, 6);
        Assert.Equal(midY, craft.CarryCenterY, 6);

        VabPartPlacement? placed = craft.ConfirmCarry();
        Assert.True(placed.HasValue);
        Assert.Equal(PartAttachKind.Surface, craft.Parts[1].Attach);
        Assert.Equal(0, craft.Parts[1].ParentIndex);
        Assert.Equal(expectedOffset, craft.Parts[1].Z, 6);
    }

    [Fact]
    public void 点击已放部件会连同子树一起拿起并整体移动()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        craft.PlaceAttached("tsp-tank-3m", 0, onTop: true);
        craft.PlaceAttached("tsp-control-3m", 1, onTop: true);
        VabPartPlacement originalTank = craft.Parts[1];
        VabPartPlacement originalControl = craft.Parts[2];
        PartDefinition tankDef = Def("tsp-tank-3m");
        PartDefinition controlDef = Def("tsp-control-3m");

        // 拿起中间的贮箱：控制舱是它的子部件，应一起被拿起
        Assert.True(craft.TryPickUpPart(1));
        Assert.Equal(1, craft.Count); // 场景里只剩发动机
        Assert.Equal(2, craft.CarriedParts.Count);
        Assert.Equal("tsp-tank-3m", craft.CarriedParts[0].PartId);
        Assert.Equal("tsp-control-3m", craft.CarriedParts[1].PartId);
        Assert.Equal(0, craft.CarriedParts[1].ParentIndex);

        // 整体挪动：两件的相对位置保持不变
        double deltaY = (tankDef.Length * 0.5) + (controlDef.Length * 0.5);
        craft.MoveCarryFree(12.0, 80.0, -6.0);
        Assert.Equal(12.0, craft.CarriedParts[0].X, 9);
        Assert.Equal(80.0, craft.CarriedParts[0].CenterY(tankDef), 9);
        Assert.Equal(-6.0, craft.CarriedParts[0].Z, 9);
        Assert.Equal(12.0, craft.CarriedParts[1].X, 9);
        Assert.Equal(80.0 + deltaY, craft.CarriedParts[1].CenterY(controlDef), 9);
        Assert.Equal(-6.0, craft.CarriedParts[1].Z, 9);

        // 取消：整棵树还原到原位
        craft.CancelCarry();
        Assert.False(craft.IsCarrying);
        Assert.Equal(3, craft.Count);
        Assert.Equal(originalTank, craft.Parts[1]);
        Assert.Equal(originalControl, craft.Parts[2]);
    }

    [Fact]
    public void 子树重新吸附后父子关系与导出布局正确()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        craft.PlaceAttached("tsp-tank-3m", 0, onTop: true);
        craft.PlaceAttached("tsp-control-3m", 1, onTop: true);

        Assert.True(craft.TryPickUpPart(1));
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: true));
        Assert.NotNull(craft.ConfirmCarry());

        Assert.Equal(3, craft.Count);
        Assert.Equal(0, craft.Parts[1].ParentIndex);
        Assert.Equal(PartAttachKind.StackTop, craft.Parts[1].Attach);
        Assert.Equal(1, craft.Parts[2].ParentIndex);

        List<CraftPart> layout = craft.ExportLayout();
        Assert.Equal(-1, layout[0].Parent);
        Assert.Equal(0, layout[1].Parent);
        Assert.Equal(1, layout[2].Parent);
        Assert.Equal(0.0, layout[0].Y, 9);
        Assert.Equal(4.2, layout[1].Y, 9); // 1.2 + 3.0
        Assert.Equal(7.8, layout[2].Y, 9); // 4.2 + 3.0 + 0.6

        // 同一份布局可以直接生成飞行用的装配体
        VesselAssembly assembly = VesselAssembly.FromLayout("Tree-1", layout);
        Assert.Equal(3, assembly.Parts.Count);
        Assert.Equal(0, assembly.Parts[1].ParentIndex);
        Assert.Equal(1, assembly.Parts[2].ParentIndex);
    }

    [Fact]
    public void craft文件保存并读取能还原VAB场景()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        craft.PlaceAttached("tsp-tank-3m", 0, onTop: true);
        // 再侧贴一个控制舱到贮箱中段（直接手工构造布局，验证侧贴也能存档）
        List<CraftPart> layout = craft.ExportLayout();
        layout.Add(new CraftPart("tsp-control-3m", 1, PartAttachKind.Surface, 3.02, 4.2, 0.0));

        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tsp-vab-test-{Guid.NewGuid():N}.craft");
        try
        {
            VesselCraftFile.Save(path, "Saved-1", layout);
            (string name, List<CraftPart> loaded) = VesselCraftFile.Load(path);
            Assert.Equal("Saved-1", name);
            Assert.Equal(layout.Count, loaded.Count);
            for (int i = 0; i < layout.Count; i++)
            {
                Assert.Equal(layout[i].PartId, loaded[i].PartId);
                Assert.Equal(layout[i].Parent, loaded[i].Parent);
                Assert.Equal(layout[i].Attach, loaded[i].Attach);
                Assert.Equal(layout[i].X, loaded[i].X, 5);
                Assert.Equal(layout[i].Y, loaded[i].Y, 5);
                Assert.Equal(layout[i].Z, loaded[i].Z, 5);
            }

            VabCraft restored = VabCraft.FromLayout(loaded);
            Assert.Equal(layout.Count, restored.Count);
            Assert.Equal(PartAttachKind.Surface, restored.Parts[2].Attach);
            Assert.Equal(1, restored.Parts[2].ParentIndex);
            Assert.Equal(3.02, restored.Parts[2].X, 6);
            Assert.Equal(PartAttachKind.StackTop, restored.Parts[1].Attach);

            // 从同一 craft 文件直接生成飞行装配体
            VesselAssembly assembly = VesselCraftFile.LoadAssembly(path);
            Assert.Equal(3, assembly.Parts.Count);
            Assert.Equal(PartAttachKind.Surface, assembly.Parts[2].Attach);
        }
        finally
        {
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void 自由携带位置被钳在房间内且可放到边上()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        craft.ClickSidebarPart("tsp-tank-3m");

        craft.MoveCarryFree(999.0, 999.0, -999.0);

        Assert.False(craft.CarrySnapped);
        PartDefinition tank = Def("tsp-tank-3m");
        double radius = tank.Diameter * 0.5;
        Assert.Equal(VabRoom.HalfWidth - VabRoom.WallMargin - radius, craft.CarryX, 9);
        Assert.Equal(-(VabRoom.HalfDepth - VabRoom.WallMargin - radius), craft.CarryZ, 9);
        Assert.Equal(VabRoom.Height - VabRoom.WallMargin - tank.Length, craft.CarryBaseY, 9);

        // 未吸附也可以确认：临时放在边上（独立根，不连主装配体）。
        VabPartPlacement? placed = craft.ConfirmCarry();
        Assert.NotNull(placed);
        Assert.False(craft.IsCarrying);
        Assert.Equal(2, craft.Count);
        Assert.Equal(-1, craft.Parts[1].ParentIndex);
        Assert.Equal(PartAttachKind.Root, craft.Parts[1].Attach);
        // 只有主装配体进导出布局。
        Assert.Single(craft.ExportLayout());
    }

    [Fact]
    public void 携带中途点另一个部件会换成新部件()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        craft.ClickSidebarPart("tsp-tank-3m");

        Assert.Null(craft.ClickSidebarPart("tsp-control-3m"));
        Assert.Equal("tsp-control-3m", craft.CarriedPartId);
        Assert.Single(craft.Parts);
        Assert.False(craft.CarrySnapped);
    }

    [Fact]
    public void 初始镜头在房间内且注视房间中心()
    {
        var camera = new VabOrbitCamera();

        Assert.Equal(0.0, camera.Focus.X, 9);
        Assert.Equal(0.0, camera.Focus.Z, 9);
        Assert.Equal(VabRoom.Height * 0.5, camera.FocusY, 9);
        AssertInRoom(camera);
        Assert.Equal(VabOrbitCamera.DefaultDistance, camera.Distance, 9);
    }

    [Fact]
    public void 水平拖动绕中心竖轴旋转且半径与高度不变()
    {
        var camera = new VabOrbitCamera();
        double yawBefore = camera.Yaw;
        double horizontalRadius = Math.Sqrt((camera.EyeX * camera.EyeX) + (camera.EyeZ * camera.EyeZ));
        double eyeY = camera.EyeY;

        camera.Orbit(120.0, 0.0);

        Assert.NotEqual(yawBefore, camera.Yaw);
        double radiusAfter = Math.Sqrt((camera.EyeX * camera.EyeX) + (camera.EyeZ * camera.EyeZ));
        Assert.Equal(horizontalRadius, radiusAfter, 6);
        Assert.Equal(eyeY, camera.EyeY, 6);
        Assert.Equal(0.0, camera.Focus.X, 9);
        Assert.Equal(0.0, camera.Focus.Z, 9);
        AssertInRoom(camera);
    }

    [Fact]
    public void 滚轮上下移动镜头且不越出房间()
    {
        var camera = new VabOrbitCamera();
        double yBefore = camera.EyeY;
        double focusBefore = camera.FocusY;

        camera.Elevate(1.0);
        Assert.True(camera.FocusY > focusBefore);
        Assert.True(camera.EyeY > yBefore);

        camera.Elevate(-2.0);
        Assert.True(camera.FocusY < focusBefore);
        AssertInRoom(camera);

        for (int i = 0; i < 200; i++) camera.Elevate(1.0);
        Assert.Equal(VabOrbitCamera.MaxFocusY, camera.FocusY, 9);
        AssertInRoom(camera);

        for (int i = 0; i < 200; i++) camera.Elevate(-1.0);
        Assert.Equal(VabOrbitCamera.MinFocusY, camera.FocusY, 9);
        AssertInRoom(camera);
    }

    [Fact]
    public void 滚轮缩放改变距离并被房间边界钳住()
    {
        var camera = new VabOrbitCamera();
        double before = camera.Distance;

        camera.Zoom(1.0);
        Assert.True(camera.Distance < before);
        AssertInRoom(camera);

        for (int i = 0; i < 100; i++) camera.Zoom(1.0);
        Assert.Equal(VabOrbitCamera.MinDistance, camera.Distance, 9);
        AssertInRoom(camera);

        for (int i = 0; i < 200; i++) camera.Zoom(-1.0);
        Assert.True(camera.Distance > before);
        AssertInRoom(camera);
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.785, 0.3)]
    [InlineData(1.57, 0.75)]
    [InlineData(3.14, -0.15)]
    [InlineData(-2.4, 1.0)]
    [InlineData(0.6, -1.25)]
    [InlineData(2.0, 1.35)]
    public void 任意视角与缩放极限下相机都在房间内(double yaw, double pitch)
    {
        var camera = new VabOrbitCamera();

        for (int y = 0; y <= 24; y++)
        {
            double angle = (Math.Tau * y) / 24.0;
            camera.SetView(angle, pitch, 999.0, 0.0);
            AssertInRoom(camera);
        }

        camera.SetView(yaw, pitch, 999.0, 130.0);
        AssertInRoom(camera);
        camera.SetView(yaw, pitch, 999.0, 8.0);
        AssertInRoom(camera);
    }

    [Fact]
    public void 镜头可以大幅抬头看到火箭底部_低头俯视()
    {
        var camera = new VabOrbitCamera();
        double defaultFocus = camera.FocusY;

        // 连续向上拖：俯仰到最低（相机低于注视点仰视），仍然留在房间里，默认距离不缩水。
        for (int i = 0; i < 100; i++) camera.Orbit(0.0, -100.0);
        Assert.Equal(VabOrbitCamera.MinPitch, camera.Pitch, 6);
        Assert.True(camera.Pitch < -1.0, $"pitch={camera.Pitch:F3}");
        Assert.True(camera.EyeY < camera.FocusY - 5.0, "相机应明显低于注视点（从下往上看到火箭底部）");
        Assert.Equal(VabOrbitCamera.DefaultDistance, camera.Distance, 6);
        AssertInRoom(camera);

        // 连续向下拖：俯仰到最高，从上方俯视。
        for (int i = 0; i < 100; i++) camera.Orbit(0.0, 100.0);
        Assert.Equal(VabOrbitCamera.MaxPitch, camera.Pitch, 6);
        Assert.True(camera.Pitch > 1.0, $"pitch={camera.Pitch:F3}");
        Assert.True(camera.EyeY > camera.FocusY + 5.0, "相机应明显高于注视点（俯视）");
        AssertInRoom(camera);

        // 注视点贴地板时仍可抬头，但角度受地板约束自动收窄，最近距离也不穿地。
        camera.Elevate(-1000.0);
        Assert.Equal(VabOrbitCamera.MinFocusY, camera.FocusY, 9);
        for (int i = 0; i < 50; i++) camera.Orbit(0.0, -100.0);
        camera.Zoom(1000.0);
        Assert.True(camera.Pitch < -0.4, $"低注视点仍能抬头看上方：pitch={camera.Pitch:F3}");
        AssertInRoom(camera);

        // 默认注视高度不变。
        Assert.Equal(VabOrbitCamera.DefaultFocusY, defaultFocus, 9);
    }

    [Fact]
    public void 偏航角回绕不会无限增长()
    {
        var camera = new VabOrbitCamera();
        for (int i = 0; i < 1000; i++)
            camera.Orbit(497.0, 0.0);

        Assert.InRange(camera.Yaw, -Math.PI, Math.PI);
        AssertInRoom(camera);
    }

    private static void AssertInRoom(VabOrbitCamera camera)
    {
        double margin = VabRoom.WallMargin - 1e-6;
        Assert.InRange(camera.EyeX, -(VabRoom.HalfWidth - margin), VabRoom.HalfWidth - margin);
        Assert.InRange(camera.EyeZ, -(VabRoom.HalfDepth - margin), VabRoom.HalfDepth - margin);
        Assert.InRange(camera.EyeY, margin, VabRoom.Height - margin);
        Assert.True(camera.Distance >= VabOrbitCamera.MinDistance - 1e-9);
    }
}
