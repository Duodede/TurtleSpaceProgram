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
        // 贮箱底（自由）+ 发动机顶（自由）+ 拿取头锥两个节点 = 4；贮箱顶/发动机底已占用不显示。
        Assert.Equal(4, nodes.Count);
        Assert.Single(nodes, n => !n.IsCarried && n.PartIndex == 0 && n.Side == VabNodeSide.Bottom);
        Assert.DoesNotContain(nodes, n => !n.IsCarried && n.PartIndex == 0 && n.Side == VabNodeSide.Top);
        Assert.Single(nodes, n => !n.IsCarried && n.PartIndex == 1 && n.Side == VabNodeSide.Top);
        Assert.DoesNotContain(nodes, n => !n.IsCarried && n.PartIndex == 1 && n.Side == VabNodeSide.Bottom);
        Assert.Equal(2, nodes.Count(n => n.IsCarried));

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
}
