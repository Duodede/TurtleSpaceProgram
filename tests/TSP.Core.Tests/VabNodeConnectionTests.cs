using System;
using System.Collections.Generic;
using System.Linq;
using TSP.Core.Editor;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// VAB 连接节点：顶/底节点方向性、45° 倾角限制与倾斜贴合、拿取时的空闲节点显示、
/// 自由放置（不连主装配体）与根部件删除。
/// </summary>
public class VabNodeConnectionTests
{
    private static PartDefinition Def(string id) => PartCatalog.Require(id);

    private static Double3 NodePosition(VabPartPlacement part, VabNodeSide side)
    {
        PartDefinition definition = Def(part.PartId);
        double half = (side == VabNodeSide.Top ? 1.0 : -1.0) * definition.Length * 0.5;
        return part.CenterPoint(definition) + part.EffectiveRotation.Rotate(new Double3(0.0, half, 0.0));
    }

    private static void AssertVectorsEqual(Double3 expected, Double3 actual, double tolerance = 4)
    {
        Assert.Equal(expected.X, actual.X, tolerance);
        Assert.Equal(expected.Y, actual.Y, tolerance);
        Assert.Equal(expected.Z, actual.Z, tolerance);
    }

    [Fact]
    public void 节点有方向_竖直时接底部节点_翻过来后顶部对顶部连接()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-tank-3m");

        // 竖直携带：接根顶部节点时用的是携带件的底部节点（顶-底相配）。
        craft.BeginCarry("tsp-tank-3m");
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: true));
        IReadOnlyList<VabConnectionNode> nodes = craft.GetCarryNodes();
        Assert.Contains(nodes, n => n.IsCarried && n.IsSnapped && n.Side == VabNodeSide.Bottom);
        Assert.Contains(nodes, n => !n.IsCarried && n.IsSnapped && n.Side == VabNodeSide.Top);
        Assert.NotNull(craft.ConfirmCarry());
        VabPartPlacement upright = craft.Parts[1];
        AssertVectorsEqual(NodePosition(craft.Parts[0], VabNodeSide.Top),
            NodePosition(upright, VabNodeSide.Bottom));
        Assert.Equal(1.0, upright.EffectiveRotation.Rotate(Double3.UnitY).Y, 6);

        // 把第二件翻过来（绕 X 轴 180°）再拿去接根顶部：顶部节点对顶部节点。
        var flippedCraft = new VabCraft();
        flippedCraft.ClickSidebarPart("tsp-tank-3m");
        flippedCraft.PlaceAttached("tsp-tank-3m", 0, onTop: true);
        flippedCraft.SelectPart(1);
        Assert.True(flippedCraft.RotateSelected(VabAxis.X, Math.PI, includeConnected: false));
        Assert.True(flippedCraft.TryPickUpPart(1));
        Assert.True(flippedCraft.TrySnapCarryTo(0, preferAbove: true));
        nodes = flippedCraft.GetCarryNodes();
        Assert.Contains(nodes, n => n.IsCarried && n.IsSnapped && n.Side == VabNodeSide.Top);
        Assert.NotNull(flippedCraft.ConfirmCarry());
        VabPartPlacement flipped = flippedCraft.Parts[1];
        Assert.Equal(0, flipped.ParentIndex);
        Assert.Equal(PartAttachKind.StackTop, flipped.Attach);
        // 翻过来的件：局部 +Y 朝下，顶部节点成为接合面。
        Assert.Equal(-1.0, flipped.EffectiveRotation.Rotate(Double3.UnitY).Y, 6);
        AssertVectorsEqual(NodePosition(flippedCraft.Parts[0], VabNodeSide.Top),
            NodePosition(flipped, VabNodeSide.Top));
    }

    [Fact]
    public void 倾斜节点45度内连接并顺着倾斜_超过45度拒绝()
    {
        // 30°：允许连接，子件顺着目标一起倾斜，节点位置重合。
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-tank-3m");
        craft.SelectPart(0);
        Assert.True(craft.RotateSelected(VabAxis.Z, 30.0 * Math.PI / 180.0, includeConnected: false));

        craft.BeginCarry("tsp-tank-3m");
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: true));
        Assert.True(craft.CarrySnapped);
        Assert.NotNull(craft.ConfirmCarry());
        VabPartPlacement root = craft.Parts[0];
        VabPartPlacement child = craft.Parts[1];
        Assert.Equal(0, child.ParentIndex);
        Assert.Equal(PartAttachKind.StackTop, child.Attach);
        AssertVectorsEqual(NodePosition(root, VabNodeSide.Top), NodePosition(child, VabNodeSide.Bottom));
        Double3 rootUp = root.EffectiveRotation.Rotate(Double3.UnitY);
        Double3 childUp = child.EffectiveRotation.Rotate(Double3.UnitY);
        AssertVectorsEqual(rootUp, childUp);
        Assert.True(Math.Abs(childUp.Y - Math.Cos(30.0 * Math.PI / 180.0)) < 1e-6);

        // 46°：超过 45° 限制，不能接节点（两根节点都不行）。
        var steep = new VabCraft();
        steep.ClickSidebarPart("tsp-tank-3m");
        steep.SelectPart(0);
        Assert.True(steep.RotateSelected(VabAxis.Z, 46.0 * Math.PI / 180.0, includeConnected: false));
        steep.BeginCarry("tsp-tank-3m");
        Assert.False(steep.TrySnapCarryTo(0, preferAbove: true));
        Assert.False(steep.TrySnapCarryTo(0, preferAbove: false));
        Assert.False(steep.CarrySnapped);
        Assert.Equal(1, steep.Count);
    }

    [Fact]
    public void 拿取时显示所有空闲节点与拿取件的节点()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-tank-3m");
        craft.PlaceAttached("tsp-engine-3m", 0, onTop: true);
        craft.BeginCarry("tsp-nose-3m");

        IReadOnlyList<VabConnectionNode> nodes = craft.GetCarryNodes();
        // 贮箱底（自由）+ 发动机顶（自由）+ 拿取头锥只有底部节点（头锥没有顶部节点）= 3；
        // 贮箱顶/发动机底已占用不显示。
        Assert.Equal(3, nodes.Count);
        Assert.Single(nodes, n => !n.IsCarried && n.PartIndex == 0 && n.Side == VabNodeSide.Bottom);
        Assert.DoesNotContain(nodes, n => !n.IsCarried && n.PartIndex == 0 && n.Side == VabNodeSide.Top);
        Assert.Single(nodes, n => !n.IsCarried && n.PartIndex == 1 && n.Side == VabNodeSide.Top);
        Assert.DoesNotContain(nodes, n => !n.IsCarried && n.PartIndex == 1 && n.Side == VabNodeSide.Bottom);
        Assert.Single(nodes, n => n.IsCarried && n.Side == VabNodeSide.Bottom);
        Assert.DoesNotContain(nodes, n => n.IsCarried && n.Side == VabNodeSide.Top);

        VabConnectionNode tankBottom = nodes.Single(n => !n.IsCarried && n.PartIndex == 0 && n.Side == VabNodeSide.Bottom);
        Assert.Equal(-1.0, tankBottom.NormalY, 6);
        VabConnectionNode engineTop = nodes.Single(n => !n.IsCarried && n.PartIndex == 1 && n.Side == VabNodeSide.Top);
        Assert.Equal(1.0, engineTop.NormalY, 6);

        // 吸附后目标节点与携带节点都标记为高亮。
        Assert.True(craft.TrySnapCarryTo(1, preferAbove: true));
        nodes = craft.GetCarryNodes();
        Assert.Contains(nodes, n => !n.IsCarried && n.IsSnapped && n.PartIndex == 1 && n.Side == VabNodeSide.Top);
        Assert.Contains(nodes, n => n.IsCarried && n.IsSnapped && n.Side == VabNodeSide.Bottom);
    }

    [Fact]
    public void 自由放置可临时放在边上_根部件可以删除()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        craft.PlaceAttached("tsp-tank-3m", 0, onTop: true);

        craft.BeginCarry("tsp-nose-3m");
        Assert.True(craft.IsCarrying);
        craft.MoveCarryFree(9.0, 30.0, -5.0);
        Assert.False(craft.CarrySnapped);
        VabPartPlacement? loose = craft.ConfirmCarry();
        Assert.NotNull(loose);
        Assert.Equal(3, craft.Count);
        Assert.Equal(-1, craft.Parts[2].ParentIndex);
        Assert.Equal(PartAttachKind.Root, craft.Parts[2].Attach);
        Assert.Equal(9.0, craft.Parts[2].X, 3);
        Assert.Equal(-5.0, craft.Parts[2].Z, 3);
        Assert.Equal(30.0, loose!.Value.CenterY(Def("tsp-nose-3m")), 3);

        // 自由件不进 craft 导出（只有主装配体：发动机 + 贮箱两件）。
        Assert.Equal(2, craft.ExportLayout().Count);

        // 根部件（连同主装配体子树）可以拿起删除；边上的临时件保留。
        Assert.True(craft.TryPickUpPart(0));
        Assert.True(craft.DeleteCarried());
        Assert.Equal(1, craft.Count);
        Assert.Equal("tsp-nose-3m", craft.Parts[0].PartId);
        Assert.Equal(-1, craft.Parts[0].ParentIndex);

        // 剩下的孤立根也能删除，场景清空。
        Assert.True(craft.TryPickUpPart(0));
        Assert.True(craft.DeleteCarried());
        Assert.True(craft.IsEmpty);
    }

    [Fact]
    public void 头锥没有顶部节点_放置后只显示底部节点()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-nose-3m"); // 根头锥（自动落在半空）
        craft.BeginCarry("tsp-tank-3m");

        IReadOnlyList<VabConnectionNode> nodes = craft.GetCarryNodes();
        Assert.Single(nodes, n => !n.IsCarried && n.PartIndex == 0 && n.Side == VabNodeSide.Bottom);
        Assert.DoesNotContain(nodes, n => !n.IsCarried && n.PartIndex == 0 && n.Side == VabNodeSide.Top);
        Assert.Equal(3, nodes.Count); // 头锥底 1 + 拿取贮箱 2

        // 顶部节点不存在：优先顶部的吸附会回退到头部底部节点（两件仍可合法相连）。
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: true));
        Assert.NotNull(craft.ConfirmCarry());
        Assert.Equal(PartAttachKind.StackBottom, craft.Parts[1].Attach);
    }

    [Fact]
    public void 旋转支点_头锥绕底面_发动机绕顶面_其它绕中心()
    {
        PartDefinition noseDef = Def("tsp-nose-3m");
        var noseCraft = new VabCraft();
        noseCraft.ClickSidebarPart("tsp-nose-3m");
        noseCraft.SelectPart(0);
        Double3 noseBottomBefore = noseCraft.Parts[0].CenterPoint(noseDef)
            - noseCraft.Parts[0].EffectiveRotation.Rotate(new Double3(0.0, noseDef.Length * 0.5, 0.0));
        Double3 noseCenterBefore = noseCraft.Parts[0].CenterPoint(noseDef);
        Assert.True(noseCraft.RotateSelected(VabAxis.X, 0.5, includeConnected: false));
        Double3 noseBottomAfter = noseCraft.Parts[0].CenterPoint(noseDef)
            - noseCraft.Parts[0].EffectiveRotation.Rotate(new Double3(0.0, noseDef.Length * 0.5, 0.0));
        AssertVectorsEqual(noseBottomBefore, noseBottomAfter, 6);
        Assert.True((noseCraft.Parts[0].CenterPoint(noseDef) - noseCenterBefore).Length > 0.1,
            "头锥绕底面旋转时几何中心应该移动");

        PartDefinition engineDef = Def("tsp-engine-3m");
        var engineCraft = new VabCraft();
        engineCraft.ClickSidebarPart("tsp-engine-3m");
        engineCraft.SelectPart(0);
        Double3 engineTopBefore = engineCraft.Parts[0].CenterPoint(engineDef)
            + engineCraft.Parts[0].EffectiveRotation.Rotate(new Double3(0.0, engineDef.Length * 0.5, 0.0));
        Double3 engineCenterBefore = engineCraft.Parts[0].CenterPoint(engineDef);
        Assert.True(engineCraft.RotateSelected(VabAxis.X, 0.5, includeConnected: false));
        Double3 engineTopAfter = engineCraft.Parts[0].CenterPoint(engineDef)
            + engineCraft.Parts[0].EffectiveRotation.Rotate(new Double3(0.0, engineDef.Length * 0.5, 0.0));
        AssertVectorsEqual(engineTopBefore, engineTopAfter, 6);
        Assert.True((engineCraft.Parts[0].CenterPoint(engineDef) - engineCenterBefore).Length > 0.05,
            "发动机绕顶面旋转时几何中心应该移动");

        PartDefinition tankDef = Def("tsp-tank-3m");
        var tankCraft = new VabCraft();
        tankCraft.ClickSidebarPart("tsp-tank-3m");
        tankCraft.SelectPart(0);
        Double3 tankCenterBefore = tankCraft.Parts[0].CenterPoint(tankDef);
        Assert.True(tankCraft.RotateSelected(VabAxis.X, 0.5, includeConnected: false));
        AssertVectorsEqual(tankCenterBefore, tankCraft.Parts[0].CenterPoint(tankDef), 6);

        // 旋转工具的角度吸附步长：45 度上限步进、0 度自由。
        Assert.Equal(0.0, VabCraft.SnapRotationAngle(7.0 * Math.PI / 180.0, 15.0), 6);
        Assert.Equal(45.0 * Math.PI / 180.0, VabCraft.SnapRotationAngle(47.0 * Math.PI / 180.0, 15.0), 6);
        Assert.Equal(-30.0 * Math.PI / 180.0, VabCraft.SnapRotationAngle(-29.0 * Math.PI / 180.0, 15.0), 6);
        Assert.Equal(0.37, VabCraft.SnapRotationAngle(0.37, 0.0), 9);
    }

    [Fact]
    public void Alt复制部件及全部子部件_原件留在原地()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-tank-3m");
        craft.PlaceAttached("tsp-engine-3m", 0, onTop: true);

        // 复制单个发动机接到根贮箱底部：原件不动，复制件新增在底部。
        Assert.True(craft.TryCarryCopy(1));
        Assert.True(craft.IsCarrying);
        Assert.False(craft.CarriedFromScene);
        Assert.Equal(2, craft.Count);
        Assert.Equal("tsp-engine-3m", craft.CarriedPartId);
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: false));
        Assert.NotNull(craft.ConfirmCarry());
        Assert.Equal(3, craft.Count);
        Assert.Equal(0, craft.Parts[1].ParentIndex);
        Assert.Equal(PartAttachKind.StackTop, craft.Parts[1].Attach);
        Assert.Equal(0, craft.Parts[2].ParentIndex);
        Assert.Equal(PartAttachKind.StackBottom, craft.Parts[2].Attach);

        // 复制整棵主装配体（根 + 发动机）：带全部子件，原树不动；自由放到边上。
        var treeCraft = new VabCraft();
        treeCraft.ClickSidebarPart("tsp-tank-3m");
        treeCraft.PlaceAttached("tsp-engine-3m", 0, onTop: true);
        Assert.True(treeCraft.TryCarryCopy(0));
        Assert.True(treeCraft.IsCarrying);
        Assert.Equal(2, treeCraft.Count);
        Assert.Equal(2, treeCraft.CarriedParts.Count);
        treeCraft.MoveCarryFree(12.0, 60.0, 3.0);
        Assert.NotNull(treeCraft.ConfirmCarry());
        Assert.Equal(4, treeCraft.Count);
        Assert.Equal(-1, treeCraft.Parts[2].ParentIndex);
        Assert.Equal(PartAttachKind.Root, treeCraft.Parts[2].Attach);
        Assert.Equal(2, treeCraft.Parts[3].ParentIndex);
        Assert.Equal(12.0, treeCraft.Parts[2].X, 3);
        Assert.Equal(3.0, treeCraft.Parts[2].Z, 3);
        Assert.Equal(0, treeCraft.Parts[1].ParentIndex);
    }

    [Fact]
    public void 零件目录包含侧向分离器且带简介()
    {
        PartDefinition side = PartCatalog.Require("tsp-side-separator-3m");
        Assert.False(string.IsNullOrWhiteSpace(side.Description));
        Assert.Contains(side.Modules, module => module is DecouplerModule);
        Assert.False(side.HasStackNodes);
        Assert.False(VabCraft.HasNode(side, VabNodeSide.Top));
        Assert.False(VabCraft.HasNode(side, VabNodeSide.Bottom));
        Assert.Contains(PartCatalog.All(), part => part.Id == "tsp-side-separator-3m");
        Assert.False(string.IsNullOrWhiteSpace(PartCatalog.Require("tsp-tank-3m").Description));
    }
}
