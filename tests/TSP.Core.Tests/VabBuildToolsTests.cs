using System;
using System.Collections.Generic;
using System.IO;
using TSP.Core.Editor;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Rendering;
using TSP.Core.Vessels;
using Xunit;

namespace TSP.Core.Tests;

/// <summary>
/// VAB 建造工具：对称建造、侧贴角度吸附、部件资源装填、平移/旋转、拖动删除。
/// </summary>
public class VabBuildToolsTests
{
    private const double RootCenterY = VabRoom.Height * 0.5;

    private static VabCraft TankCraft()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-tank-3m");
        Assert.Equal(1, craft.Count);
        return craft;
    }

    private static VabPartPlacement? PlaceSide(VabCraft craft, string partId, double angleDegrees)
    {
        double radians = angleDegrees * Math.PI / 180.0;
        double cos = Math.Cos(radians);
        double sin = Math.Sin(radians);
        var origin = new Double3(cos * 10.0, RootCenterY, sin * 10.0);
        var direction = new Double3(-cos, 0.0, -sin);

        craft.ClickSidebarPart(partId);
        bool snapped = craft.TrySnapCarryByRay(origin, direction, out int hitIndex);
        Assert.True(snapped, "侧贴射线应吸附到根贮箱侧壁");
        Assert.Equal(0, hitIndex);
        return craft.ConfirmCarry();
    }

    [Fact]
    public void 对称建造围绕根轴复制侧贴部件()
    {
        VabCraft craft = TankCraft();
        craft.SetSymmetryCount(4);
        PlaceSide(craft, "tsp-engine-3m", 0.0);

        Assert.Equal(5, craft.Count);
        double radius = 1.5 + 1.5 + 0.02;
        for (int i = 1; i <= 4; i++)
        {
            VabPartPlacement part = craft.Parts[i];
            Assert.Equal(0, part.ParentIndex);
            Assert.Equal(PartAttachKind.Surface, part.Attach);
            double r = Math.Sqrt((part.X * part.X) + (part.Z * part.Z));
            Assert.Equal(radius, r, 4);
        }

        double[] angles = new double[4];
        for (int i = 0; i < 4; i++)
        {
            VabPartPlacement part = craft.Parts[i + 1];
            angles[i] = Math.Atan2(part.Z, part.X);
        }

        for (int i = 0; i < 4; i++)
        {
            double expected = Math.PI * 0.5 * i;
            double diff = Math.Abs(angles[i] - expected);
            diff = Math.Min(diff, Math.Abs(diff - (Math.PI * 2.0)));
            Assert.True(diff < 1e-6, $"第 {i} 份角度 {angles[i]:F4} 应为 {expected:F4}");
        }
    }

    [Fact]
    public void 对称建造支持自选中心()
    {
        VabCraft craft = TankCraft();
        craft.SetSymmetryCenter(2.0, 0.0);
        Assert.True(craft.CustomSymmetryCenter);
        craft.SetSymmetryCount(3);
        PlaceSide(craft, "tsp-engine-3m", 0.0);

        Assert.Equal(4, craft.Count);
        double baseRadius = (1.5 + 1.5 + 0.02) - 2.0;
        for (int i = 1; i <= 3; i++)
        {
            VabPartPlacement part = craft.Parts[i];
            double dx = part.X - 2.0;
            double dz = part.Z;
            Assert.Equal(Math.Abs(baseRadius), Math.Sqrt((dx * dx) + (dz * dz)), 4);
        }

        craft.SetSymmetryCenterToRoot();
        Assert.False(craft.CustomSymmetryCenter);
        Assert.Equal((0.0, 0.0), craft.SymmetryCenter);
    }

    [Fact]
    public void 侧贴角度按步长吸附_关闭时不限制()
    {
        Assert.Equal(15.0, new VabCraft().SurfaceAngleSnapDegrees, 6);

        VabCraft snapped = TankCraft();
        snapped.SetSurfaceAngleSnapDegrees(30.0);
        PlaceSide(snapped, "tsp-engine-3m", 20.0);
        VabPartPlacement engine = snapped.Parts[1];
        double radius = 3.02;
        Assert.Equal(radius * Math.Cos(Math.PI / 6.0), engine.X, 4);
        Assert.Equal(radius * Math.Sin(Math.PI / 6.0), engine.Z, 4);

        VabCraft free = TankCraft();
        free.SetSurfaceAngleSnapDegrees(0.0);
        PlaceSide(free, "tsp-engine-3m", 20.0);
        VabPartPlacement freeEngine = free.Parts[1];
        Assert.Equal(radius * Math.Cos(20.0 * Math.PI / 180.0), freeEngine.X, 4);
        Assert.Equal(radius * Math.Sin(20.0 * Math.PI / 180.0), freeEngine.Z, 4);
    }

    [Fact]
    public void 部件资源装填可改并随craft保存恢复()
    {
        VabCraft craft = TankCraft();
        IReadOnlyList<VabPartResourceState> resources = craft.GetPartResources(0);
        Assert.Equal(2, resources.Count);
        TankModule tank = PartCatalog.Tank.Modules.FindModule<TankModule>()!;
        double fullHydrogen = tank.Capacity * ResourceCatalog.HydroloxFuelFraction;
        double fullOxygen = tank.Capacity * ResourceCatalog.HydroloxOxidizerFraction;
        Assert.Equal(fullHydrogen, resources[0].Amount, 3);
        Assert.Equal(fullOxygen, resources[1].Amount, 3);

        Assert.True(craft.SetPartResource(0, ResourceType.LiquidHydrogen, 100.0));
        Assert.True(craft.SetPartResource(0, ResourceType.LiquidOxygen, 600.0));
        resources = craft.GetPartResources(0);
        Assert.Equal(100.0, resources[0].Amount, 6);
        Assert.Equal(600.0, resources[1].Amount, 6);

        // 导出布局 → 从布局重建 → VesselResources 按自定义装填初始化。
        List<CraftPart> layout = craft.ExportLayout();
        Assert.NotNull(layout[0].Resources);
        VesselAssembly assembly = VesselAssembly.FromLayout("loaded", layout);
        var vesselResources = new VesselResources(assembly, assembly.PropellantCapacity);
        Assert.Equal(100.0, vesselResources.AmountOf(0, ResourceType.LiquidHydrogen), 6);
        Assert.Equal(600.0, vesselResources.AmountOf(0, ResourceType.LiquidOxygen), 6);
        Assert.Equal(700.0, vesselResources.TotalAmount, 6);

        // craft 文件往返。
        string path = Path.Combine(Path.GetTempPath(), $"tsp-res-{Guid.NewGuid():N}.craft");
        try
        {
            VesselCraftFile.Save(path, "ResTest", layout);
            (_, List<CraftPart> loaded) = VesselCraftFile.Load(path);
            Assert.NotNull(loaded[0].Resources);
            double savedHydrogen = 0.0;
            double savedOxygen = 0.0;
            foreach (ResourceAmount amount in loaded[0].Resources!)
            {
                if (amount.Type == ResourceType.LiquidHydrogen) savedHydrogen = amount.Mass;
                if (amount.Type == ResourceType.LiquidOxygen) savedOxygen = amount.Mass;
            }

            Assert.Equal(100.0, savedHydrogen, 4);
            Assert.Equal(600.0, savedOxygen, 4);
        }
        finally
        {
            File.Delete(path);
        }

        // 改回满箱会清除自定义覆盖。
        craft.SetPartResource(0, ResourceType.LiquidHydrogen, fullHydrogen);
        craft.SetPartResource(0, ResourceType.LiquidOxygen, fullOxygen);
        Assert.Null(craft.ExportLayout()[0].Resources);
    }

    [Fact]
    public void 平移旋转可选单个或连同子树()
    {
        VabCraft craft = TankCraft();
        PlaceSide(craft, "tsp-engine-3m", 0.0);
        double radius = 3.02;
        Assert.Equal(radius, craft.Parts[1].X, 3);

        // 单个部件平移：只动发动机，不动根。
        craft.SelectPart(1);
        double engineBaseBefore = craft.Parts[1].BaseY;
        Assert.True(craft.TranslateSelected(0.0, 1.0, 0.0, includeConnected: false));
        Assert.Equal(radius, craft.Parts[1].X, 3);
        Assert.Equal(engineBaseBefore + 1.0, craft.Parts[1].BaseY, 3);
        Assert.Equal(0.0, craft.Parts[0].X, 6);

        // 单个部件旋转（SINGLE）：绕自身中心改变姿态、位置不动。
        craft.SelectPart(1);
        VabPartPlacement beforeRotate = craft.Parts[1];
        Assert.True(craft.RotateSelectedYaw(Math.PI * 0.5, includeConnected: false));
        Assert.Equal(beforeRotate.X, craft.Parts[1].X, 6);
        Assert.Equal(beforeRotate.BaseY, craft.Parts[1].BaseY, 6);
        Assert.Equal(beforeRotate.Z, craft.Parts[1].Z, 6);
        AssertQuatEqual(Quat.FromAxisAngle(Double3.UnitY, -Math.PI * 0.5), craft.Parts[1].EffectiveRotation);

        // 连子树平移：动根时子部件一起动（保持相对偏移）。
        craft.SelectPart(0);
        double childOffsetX = craft.Parts[1].X - craft.Parts[0].X;
        double childOffsetZ = craft.Parts[1].Z - craft.Parts[0].Z;
        Assert.True(craft.TranslateSelected(1.25, 0.0, -0.5, includeConnected: true));
        Assert.Equal(1.25, craft.Parts[0].X, 6);
        Assert.Equal(childOffsetX, craft.Parts[1].X - craft.Parts[0].X, 6);
        Assert.Equal(childOffsetZ, craft.Parts[1].Z - craft.Parts[0].Z, 6);
        Assert.Equal(-0.5, craft.Parts[0].Z, 6);

        // 连子树旋转 180°：子件相对根的偏移反向。
        Assert.True(craft.RotateSelectedYaw(Math.PI, includeConnected: true));
        Assert.Equal(-childOffsetX, craft.Parts[1].X - craft.Parts[0].X, 3);
        Assert.Equal(-childOffsetZ, craft.Parts[1].Z - craft.Parts[0].Z, 3);
    }

    [Fact]
    public void 拖动到删除区删除已放部件及其子树()
    {
        VabCraft craft = TankCraft();
        PlaceSide(craft, "tsp-engine-3m", 0.0);
        Assert.Equal(2, craft.Count);

        Assert.True(craft.TryPickUpPart(1));
        Assert.True(craft.IsCarrying);
        Assert.True(craft.CarriedFromScene);
        Assert.Equal(1, craft.Count);

        Assert.True(craft.DeleteCarried());
        Assert.False(craft.IsCarrying);
        Assert.Equal(1, craft.Count);
        Assert.Equal("tsp-tank-3m", craft.Parts[0].PartId);

        // 取消（非删除）仍会还原。
        Assert.True(craft.TryPickUpPart(0));
        craft.CancelCarry();
        Assert.Equal(1, craft.Count);
        Assert.Equal("tsp-tank-3m", craft.Parts[0].PartId);

        // 从竖栏新拿的部件删除等同于丢弃。
        craft.ClickSidebarPart("tsp-engine-3m");
        Assert.True(craft.IsCarrying);
        Assert.False(craft.CarriedFromScene);
        Assert.True(craft.DeleteCarried());
        Assert.False(craft.IsCarrying);
        Assert.Equal(1, craft.Count);
    }

    private static void AssertQuatEqual(Quat expected, Quat actual, int precision = 4)
    {
        Quat a = expected.Normalized;
        Quat b = actual.Normalized;
        double dot = Math.Abs((a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z) + (a.W * b.W));
        Assert.Equal(1.0, dot, precision);
    }

    private static VabCraft SymmetricSideCraft(int count, string partId = "tsp-engine-3m")
    {
        VabCraft craft = TankCraft();
        craft.SetSymmetryCount(count);
        PlaceSide(craft, partId, 0.0);
        Assert.Equal(1 + count, craft.Count);
        return craft;
    }

    [Fact]
    public void 对称副本属于同一组且拿走一份整组一起消失()
    {
        VabCraft craft = SymmetricSideCraft(4);
        Assert.True(craft.IsSymmetricPart(1));
        Assert.True(craft.IsSymmetricPart(4));
        IReadOnlyList<int> group = craft.GetSymmetryGroup(2);
        Assert.Equal(new[] { 1, 2, 3, 4 }, group);

        // 拿起其中一份：四份副本一起离开场景。
        Assert.True(craft.TryPickUpPart(2));
        Assert.Equal(1, craft.Count);
        Assert.Equal(4, craft.CarrySymmetryCount);
        Assert.NotEmpty(craft.GetCarriedSymmetryGhosts());

        // 取消：整组原样还原。
        craft.CancelCarry();
        Assert.Equal(5, craft.Count);
        Assert.Equal(4, craft.GetSymmetryGroup(1).Count);

        // 删除：整组连同子树一起删掉。
        Assert.True(craft.TryPickUpPart(3));
        Assert.True(craft.DeleteCarried());
        Assert.Equal(1, craft.Count);

        // 重新放置：按新位置绕轴重新生成 4 份对称副本。
        VabCraft redo = SymmetricSideCraft(4);
        Assert.True(redo.TryPickUpPart(1));
        Assert.Equal(1, redo.Count);
        var origin = new Double3(0.0, RootCenterY, 12.0);
        Assert.True(redo.TrySnapCarryByRay(origin, new Double3(0.0, 0.0, -1.0), out int hit));
        Assert.Equal(0, hit);
        Assert.NotNull(redo.ConfirmCarry());
        Assert.Equal(5, redo.Count);
        for (int i = 1; i <= 4; i++)
        {
            VabPartPlacement part = redo.Parts[i];
            Assert.Equal(3.02, Math.Sqrt((part.X * part.X) + (part.Z * part.Z)), 3);
        }

        Assert.Equal(4, redo.GetSymmetryGroup(redo.Count - 1).Count);
    }

    [Fact]
    public void 在对称部件上加子件会同步生成到每一份副本()
    {
        VabCraft craft = SymmetricSideCraft(4);

        craft.ClickSidebarPart("tsp-nose-3m");
        Assert.True(craft.TrySnapCarryTo(1, preferAbove: true));
        Assert.NotNull(craft.ConfirmCarry());
        Assert.Equal(9, craft.Count);

        // 四台发动机各自头顶一个头锥（堆叠，父件是各自的发动机副本）。
        int noses = 0;
        for (int i = 5; i < craft.Count; i++)
        {
            VabPartPlacement nose = craft.Parts[i];
            Assert.Equal("tsp-nose-3m", nose.PartId);
            int parent = nose.ParentIndex;
            Assert.InRange(parent, 1, 4);
            Assert.Equal(craft.Parts[parent].X, nose.X, 3);
            Assert.Equal(craft.Parts[parent].Z, nose.Z, 3);
            Assert.True(nose.BaseY > craft.Parts[parent].BaseY);
            noses++;
        }

        Assert.Equal(4, noses);
        Assert.Equal(4, craft.GetSymmetryGroup(5).Count);
        Assert.Equal(4, craft.GetSymmetryGroup(8).Count);

        // 拿发动机（含头顶头锥）时整组 8 件一起离开；重新贴回根贮箱侧壁后恢复 8 件。
        Assert.True(craft.TryPickUpPart(2));
        Assert.Equal(1, craft.Count);
        Assert.Equal(4, craft.CarrySymmetryCount);
        Assert.True(craft.TrySnapCarryByRay(new Double3(10.0, RootCenterY, 0.0), new Double3(-1.0, 0.0, 0.0), out int rootHit));
        Assert.Equal(0, rootHit);
        Assert.NotNull(craft.ConfirmCarry());
        Assert.Equal(9, craft.Count);
        Assert.Equal(4, craft.GetSymmetryGroup(5).Count);
    }

    [Fact]
    public void 对称组资源装填与平移旋转同步()
    {
        VabCraft craft = SymmetricSideCraft(4, "tsp-tank-3m");
        Assert.True(craft.SetPartResource(3, ResourceType.LiquidHydrogen, 120.0));
        foreach (int member in craft.GetSymmetryGroup(1))
        {
            VabPartResourceState hydrogen = craft.GetPartResources(member)[0];
            Assert.Equal(120.0, hydrogen.Amount, 4);
        }

        // 旋转（SINGLE）：对称组按共轭各自在本位改变姿态，位置不变，姿态 = Qsym(δ)·主副本姿态（保持对称）。
        craft.SelectPart(1);
        double[] posX = new double[4];
        double[] posZ = new double[4];
        for (int i = 0; i < 4; i++)
        {
            posX[i] = craft.Parts[i + 1].X;
            posZ[i] = craft.Parts[i + 1].Z;
        }

        Assert.True(craft.RotateSelected(VabAxis.Y, Math.PI * 0.5, includeConnected: false));
        Quat expectedYaw = Quat.FromAxisAngle(Double3.UnitY, -Math.PI * 0.5);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(posX[i], craft.Parts[i + 1].X, 6);
            Assert.Equal(posZ[i], craft.Parts[i + 1].Z, 6);
            Quat copyYaw = Quat.FromAxisAngle(Double3.UnitY, -(Math.PI * 0.5) * i);
            AssertQuatEqual(copyYaw * expectedYaw, craft.Parts[i + 1].EffectiveRotation);
        }

        // 平移选中副本（副本 2 在 +Z 方向）：沿世界 +Z = 它的径向外侧 → 四份一起沿各自径向外移 0.4 m，对称性保持。
        craft.SelectPart(2);
        double selectedZBefore = craft.Parts[2].Z;
        double radiusBefore = Math.Sqrt((craft.Parts[1].X * craft.Parts[1].X) + (craft.Parts[1].Z * craft.Parts[1].Z));
        Assert.True(craft.TranslateSelected(0.0, 0.0, 0.4, includeConnected: false));
        Assert.Equal(selectedZBefore + 0.4, craft.Parts[2].Z, 4);

        double[] radiusAfter = new double[4];
        double[] angleAfter = new double[4];
        for (int i = 0; i < 4; i++)
        {
            VabPartPlacement part = craft.Parts[i + 1];
            radiusAfter[i] = Math.Sqrt((part.X * part.X) + (part.Z * part.Z));
            angleAfter[i] = Math.Atan2(part.Z, part.X);
            Assert.Equal(radiusAfter[0], radiusAfter[i], 4);
        }

        Assert.Equal(radiusBefore + 0.4, radiusAfter[0], 3);
        Array.Sort(angleAfter);
        for (int i = 1; i < 4; i++)
            Assert.Equal(Math.PI * 0.5, angleAfter[i] - angleAfter[i - 1], 3);
    }

    [Fact]
    public void 对称组绕X轴旋转时各副本绕各自旋转支点倾斜且保持对称()
    {
        VabCraft craft = SymmetricSideCraft(4, "tsp-engine-3m");
        craft.ClickSidebarPart("tsp-nose-3m");
        Assert.True(craft.TrySnapCarryTo(1, preferAbove: true));
        Assert.NotNull(craft.ConfirmCarry());
        Assert.Equal(9, craft.Count);

        PartDefinition engineDef = PartCatalog.Require("tsp-engine-3m");
        var enginePivotBefore = new Double3[4];
        for (int i = 0; i < 4; i++)
        {
            // 发动机绕顶面中心旋转（不是几何中心）。
            enginePivotBefore[i] = VabCraft.RotationPivotPoint(craft.Parts[i + 1], engineDef);
        }

        // 选中第一台助推发动机（含各自头顶头锥），绕 X 轴倾斜 30°：绕发动机顶面支点旋转。
        craft.SelectPart(1);
        Assert.True(craft.RotateSelected(VabAxis.X, Math.PI / 6.0, includeConnected: true));

        PartDefinition noseDef = PartCatalog.Require("tsp-nose-3m");
        var noseOffset = new Double3[4];
        var noseOrientation = new Quat[4];
        for (int i = 0; i < 4; i++)
        {
            VabPartPlacement engine = craft.Parts[i + 1];
            Double3 enginePivotAfter = VabCraft.RotationPivotPoint(engine, engineDef);
            // 支点（发动机顶面中心）转前转后位置不变、姿态倾斜 30°。
            Assert.Equal(enginePivotBefore[i].X, enginePivotAfter.X, 6);
            Assert.Equal(enginePivotBefore[i].Y, enginePivotAfter.Y, 6);
            Assert.Equal(enginePivotBefore[i].Z, enginePivotAfter.Z, 6);

            VabPartPlacement nose = craft.Parts[5 + i];
            var noseCenter = new Double3(nose.X, nose.CenterY(noseDef), nose.Z);
            noseOffset[i] = noseCenter - enginePivotAfter;
            noseOrientation[i] = nose.EffectiveRotation;
        }

        // 主副本（+X 方向）绕 X 轴转 30°：头锥相对支点的偏移从 (0,Δ) 倾斜到 +Z 方向，姿态四元数也是绕 X 轴 30°。
        Quat baseRotation = Quat.FromAxisAngle(Double3.UnitX, Math.PI / 6.0);
        AssertQuatEqual(baseRotation, noseOrientation[0]);
        AssertQuatEqual(baseRotation, craft.Parts[1].EffectiveRotation);
        Assert.True(noseOffset[0].Z > 0.4, $"头锥应随发动机绕 X 轴倾斜：Z={noseOffset[0].Z:F3}");

        // 其余副本 = 主副本绕对称轴（Y）旋转 δ：偏移与姿态都按同一对称关系变换，保持环绕对称。
        for (int i = 0; i < 4; i++)
        {
            double theta = (Math.PI * 0.5) * i;
            Quat yaw = Quat.FromAxisAngle(Double3.UnitY, -theta);
            Double3 expectedOffset = yaw.Rotate(noseOffset[0]);
            Assert.Equal(expectedOffset.X, noseOffset[i].X, 4);
            Assert.Equal(expectedOffset.Y, noseOffset[i].Y, 4);
            Assert.Equal(expectedOffset.Z, noseOffset[i].Z, 4);
            // 副本自身带方位朝向 Qsym(δ)，绕 X 倾斜后 = Qsym(δ)·主副本姿态。
            AssertQuatEqual(yaw * noseOrientation[0], noseOrientation[i]);
            Assert.Equal(noseOffset[0].Length, noseOffset[i].Length, 4);
        }
    }

    [Fact]
    public void 旋转姿态随craft保存恢复()
    {
        VabCraft craft = SymmetricSideCraft(4, "tsp-engine-3m");
        craft.SelectPart(1);
        Assert.True(craft.RotateSelected(VabAxis.Z, Math.PI / 4.0, includeConnected: false));
        Quat tilted = craft.Parts[1].EffectiveRotation;

        List<CraftPart> layout = craft.ExportLayout();
        AssertNotIdentity(layout[1].EffectiveRotation);

        string path = Path.Combine(Path.GetTempPath(), $"tsp-rot-{Guid.NewGuid():N}.craft");
        try
        {
            VesselCraftFile.Save(path, "RotTest", layout);
            (_, List<CraftPart> loaded) = VesselCraftFile.Load(path);
            AssertQuatEqual(tilted, loaded[1].EffectiveRotation);
            VabCraft restored = VabCraft.FromLayout(loaded);
            AssertQuatEqual(tilted, restored.Parts[1].EffectiveRotation);
            AssertQuatEqual(craft.Parts[2].EffectiveRotation, restored.Parts[2].EffectiveRotation);
        }
        finally
        {
            File.Delete(path);
        }

        static void AssertNotIdentity(Quat q)
        {
            double dot = Math.Abs(q.W);
            Assert.True(dot < 0.999, "旋转后的姿态不应还是 Identity");
        }
    }

    [Fact]
    public void 三轴旋转支持X与Z轴()
    {
        VabCraft craft = TankCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: true));
        Assert.NotNull(craft.ConfirmCarry());
        Assert.Equal(2, craft.Count);

        // 根贮箱 + 顶部发动机：绕根部 Z 轴转 90°，发动机中心从根中心 +Y 移到 -X。
        PartDefinition tankDef = PartCatalog.Require("tsp-tank-3m");
        PartDefinition engineDef = PartCatalog.Require("tsp-engine-3m");
        double tankCenterY = craft.Parts[0].BaseY + (tankDef.Length * 0.5);
        double engineCenterY = craft.Parts[1].BaseY + (engineDef.Length * 0.5);
        double offsetY = engineCenterY - tankCenterY;
        craft.SelectPart(0);
        Assert.True(craft.RotateSelected(VabAxis.Z, Math.PI * 0.5, includeConnected: true));
        double newEngineCenterY = craft.Parts[1].BaseY + (engineDef.Length * 0.5);
        double newTankCenterY = craft.Parts[0].BaseY + (tankDef.Length * 0.5);
        Assert.Equal(-offsetY, craft.Parts[1].X - craft.Parts[0].X, 3);
        Assert.Equal(0.0, newEngineCenterY - newTankCenterY, 3);

        // X 轴旋转同样可用（绕根中心把顶部发动机转到 +Z 或 -Z）。
        Assert.True(craft.RotateSelected(VabAxis.X, -Math.PI * 0.5, includeConnected: true));
    }

    [Fact]
    public void 沿轴线堆叠不会复制出重叠的对称件()
    {
        VabCraft craft = TankCraft();
        craft.SetSymmetryCount(4);
        craft.ClickSidebarPart("tsp-engine-3m");
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: true));
        Assert.NotNull(craft.ConfirmCarry());
        Assert.Equal(2, craft.Count);
        Assert.False(craft.IsSymmetricPart(1));
        Assert.Single(craft.GetSymmetryGroup(1));
    }

    [Fact]
    public void 倾斜部件的装配体推力轴喷口与网格都跟着转()
    {
        // 根贮箱 + 顶部发动机，把发动机单独绕 Z 轴倾斜 90°（姿态离散在自身位置不变）。
        VabCraft craft = TankCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: true));
        Assert.NotNull(craft.ConfirmCarry());
        craft.SelectPart(1);
        Assert.True(craft.RotateSelected(VabAxis.Z, Math.PI * 0.5, includeConnected: false));

        VesselAssembly assembly = VesselAssembly.FromLayout("tilt", craft.ExportLayout());
        PartInstance engine = assembly.Parts[1];
        Quat expected = Quat.FromAxisAngle(Double3.UnitZ, Math.PI * 0.5);
        AssertQuatEqual(expected, engine.EffectiveOrientation);

        EngineMount mount = Assert.Single(assembly.Engines);
        Double3 expectedAxis = expected.Rotate(Double3.UnitY); // 绕 +Z 90°：+Y → −X
        Assert.Equal(expectedAxis.X, mount.ThrustAxis.X, 6);
        Assert.Equal(expectedAxis.Y, mount.ThrustAxis.Y, 6);
        Assert.Equal(expectedAxis.Z, mount.ThrustAxis.Z, 6);
        // 喷口 = 中心 − 轴 × 半长（倾斜后喷口在侧面，不是正下方）。
        Double3 expectedNozzle = mount.Position - (mount.ThrustAxis * (mount.PartLength * 0.5));
        Assert.Equal(expectedNozzle.X, mount.NozzlePosition.X, 6);
        Assert.Equal(expectedNozzle.Y, mount.NozzlePosition.Y, 6);
        Assert.Equal(expectedNozzle.Z, mount.NozzlePosition.Z, 6);

        // 把根贮箱单独转 90°，程序化网格（飞行无模型时的兜底路径）应横过来：X 跨度≈长度 6、Y 跨度≈直径 3。
        VabCraft tankOnly = TankCraft();
        tankOnly.SelectPart(0);
        Assert.True(tankOnly.RotateSelected(VabAxis.Z, Math.PI * 0.5, includeConnected: false));
        VesselAssembly tiltedTank = VesselAssembly.FromLayout("tank-tilt", tankOnly.ExportLayout());
        MeshData mesh = tiltedTank.BuildMeshes(8)[0];
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        foreach (MeshVertex vertex in mesh.Vertices)
        {
            minX = Math.Min(minX, vertex.Position.X);
            maxX = Math.Max(maxX, vertex.Position.X);
            minY = Math.Min(minY, vertex.Position.Y);
            maxY = Math.Max(maxY, vertex.Position.Y);
        }

        Assert.Equal(6.0, maxX - minX, 1);
        Assert.Equal(3.0, maxY - minY, 1);
    }

    [Fact]
    public void 分离重建保留部件姿态()
    {
        VabCraft craft = TankCraft();
        craft.ClickSidebarPart("tsp-engine-3m");
        Assert.True(craft.TrySnapCarryTo(0, preferAbove: true));
        Assert.NotNull(craft.ConfirmCarry());
        craft.SelectPart(1);
        Assert.True(craft.RotateSelected(VabAxis.Z, 0.4, includeConnected: false));

        VesselAssembly assembly = VesselAssembly.FromLayout("sep-tilt", craft.ExportLayout());
        SeparationResult? split = VesselSeparation.Split(assembly, 0.0, decouplerPartIndex: -1);
        Assert.Null(split);

        // 用真实分离环分层：上段 = 控制舱+分离环+发动机（发动机倾斜），下段 = 贮箱。
        var layout = new List<CraftPart>
        {
            new("tsp-tank-3m", -1, PartAttachKind.Root, 0.0, 0.0, 0.0),
            new("tsp-separator-3m", 0, PartAttachKind.StackTop, 0.0, 3.9, 0.0),
            new("tsp-control-3m", 1, PartAttachKind.StackTop, 0.0, 5.05, 0.0),
            new("tsp-engine-3m", 2, PartAttachKind.StackTop, 0.0, 6.7, 0.0, 0, null,
                Quat.FromAxisAngle(Double3.UnitZ, 0.4)),
        };
        VesselAssembly twoStage = VesselAssembly.FromLayout("sep-tilt2", layout);
        SeparationResult? separated = VesselSeparation.Split(twoStage, 0.0, decouplerPartIndex: 1);
        Assert.NotNull(separated);
        PartInstance detachedEngine = separated!.Detached.Parts.Single(p => p.Definition.Id == "tsp-engine-3m");
        AssertQuatEqual(Quat.FromAxisAngle(Double3.UnitZ, 0.4), detachedEngine.EffectiveOrientation);

        // 下半段没有倾斜部件；姿态不能丢。
        Assert.All(separated.Remaining.Parts, p => AssertQuatEqual(Quat.Identity, p.EffectiveOrientation));
    }

    [Fact]
    public void 对称组随craft保存并在载入后恢复联动()
    {
        VabCraft craft = SymmetricSideCraft(4);
        string path = Path.Combine(Path.GetTempPath(), $"tsp-sym-{Guid.NewGuid():N}.craft");
        try
        {
            craft.SaveCraft(path, "SymTest");

            var loaded = new VabCraft();
            loaded.LoadCraft(path);
            Assert.Equal(5, loaded.Count);
            Assert.True(loaded.IsSymmetricPart(1));
            Assert.Equal(new[] { 1, 2, 3, 4 }, loaded.GetSymmetryGroup(3));

            // 载入后平移仍整组同步、绕对称轴保持对称（四份半径一起 +0.5）。
            loaded.SelectPart(2);
            Assert.True(loaded.TranslateSelected(0.0, 0.0, 0.5, includeConnected: true));
            for (int i = 1; i <= 4; i++)
            {
                VabPartPlacement part = loaded.Parts[i];
                double radius = Math.Sqrt((part.X * part.X) + (part.Z * part.Z));
                Assert.Equal(3.52, radius, 4);
            }

            // 载入后旋转也整组联动（四份都倾斜且保持对称）。
            int members = loaded.GetSymmetryGroup(1).Count;
            Assert.Equal(4, members);
            Assert.True(loaded.RotateSelected(VabAxis.Z, 0.4, includeConnected: false));
            for (int i = 1; i <= 4; i++)
                Assert.True(Math.Abs(loaded.Parts[i].EffectiveRotation.W) < 0.999);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void 旧版craft没有对称字段时按几何重建对称环()
    {
        VabCraft craft = SymmetricSideCraft(4);
        // 每台发动机头顶再放一个头锥（形成第二组对称子件，父件是各发动机副本）。
        craft.ClickSidebarPart("tsp-nose-3m");
        Assert.True(craft.TrySnapCarryTo(1, preferAbove: true));
        Assert.NotNull(craft.ConfirmCarry());
        Assert.Equal(9, craft.Count);

        // 模拟旧存档：导出的布局去掉全部对称组字段。
        var legacy = new List<CraftPart>();
        foreach (CraftPart entry in craft.ExportLayout())
        {
            legacy.Add(new CraftPart(
                entry.PartId, entry.Parent, entry.Attach, entry.X, entry.Y, entry.Z,
                entry.Stage, entry.Resources, entry.Rotation));
        }

        VabCraft restored = VabCraft.FromLayout(legacy);
        Assert.Equal(9, restored.Count);
        Assert.True(restored.IsSymmetricPart(1));
        Assert.Equal(new[] { 1, 2, 3, 4 }, restored.GetSymmetryGroup(2).OrderBy(i => i).ToArray());
        Assert.True(restored.IsSymmetricPart(5));
        Assert.Equal(new[] { 5, 6, 7, 8 }, restored.GetSymmetryGroup(6).OrderBy(i => i).ToArray());

        // 重建后的发动机整组平移仍然保持对称（发动机原半径 3.02 → 3.52）。
        restored.SelectPart(2);
        Assert.True(restored.TranslateSelected(0.0, 0.0, 0.5, includeConnected: true));
        for (int i = 1; i <= 4; i++)
        {
            VabPartPlacement part = restored.Parts[i];
            Assert.Equal(3.52, Math.Sqrt((part.X * part.X) + (part.Z * part.Z)), 4);
        }
    }

    [Fact]
    public void 悬空自由放置不生成对称副本()
    {
        // 对称数量 = 4，但悬空（没吸附到任何节点）自由放置只放一份。
        var craft = new VabCraft();
        craft.SetSymmetryCount(4);
        craft.BeginCarry("tsp-engine-3m");
        craft.MoveCarryFree(10.0, 50.0, 5.0);
        VabPartPlacement? placed = craft.ConfirmCarry();
        Assert.NotNull(placed);
        Assert.Equal(1, craft.Count);
        Assert.Equal(-1, craft.Parts[0].ParentIndex);
        Assert.False(craft.IsSymmetricPart(0));

        // 已有对称主装配体（4 台侧贴发动机）时，再拿一个新件自由放到边上：不加对称副本。
        VabCraft symmetric = SymmetricSideCraft(4, "tsp-engine-3m");
        Assert.Equal(5, symmetric.Count);
        symmetric.BeginCarry("tsp-nose-3m");
        symmetric.MoveCarryFree(9.0, 34.0, -6.0);
        Assert.False(symmetric.CarrySnapped);
        Assert.NotNull(symmetric.ConfirmCarry());
        Assert.Equal(6, symmetric.Count);
        Assert.Equal(-1, symmetric.Parts[^1].ParentIndex);
        Assert.False(symmetric.IsSymmetricPart(symmetric.Count - 1));

        // 对照：同样对称数量下侧贴到主装配体仍然生成 4 份对称副本。
        VabCraft attached = TankCraft();
        attached.SetSymmetryCount(4);
        Assert.NotNull(PlaceSide(attached, "tsp-engine-3m", 0.0));
        Assert.Equal(5, attached.Count);
        Assert.True(attached.IsSymmetricPart(4));
    }

    [Fact]
    public void 侧向分离器没有上下节点_只能侧贴()
    {
        var craft = new VabCraft();
        craft.ClickSidebarPart("tsp-tank-3m");
        craft.BeginCarry("tsp-side-separator-3m");

        // 携带的侧向分离器自身没有节点可显示；也不能接到根贮箱的顶/底节点上。
        IReadOnlyList<VabConnectionNode> nodes = craft.GetCarryNodes();
        Assert.DoesNotContain(nodes, n => n.IsCarried);
        Assert.False(craft.TrySnapCarryTo(0, preferAbove: true));
        Assert.False(craft.CarrySnapped);
        craft.CancelCarry();

        // 侧贴到根贮箱可行。
        craft.SetSurfaceAngleSnapDegrees(0.0);
        Assert.NotNull(PlaceSide(craft, "tsp-side-separator-3m", 90.0));
        Assert.Equal(2, craft.Count);

        // 已放的侧向分离器不提供空闲节点，别的件也接不上去（只能侧贴它或接别处）。
        craft.BeginCarry("tsp-engine-3m");
        IReadOnlyList<VabConnectionNode> targetNodes = craft.GetCarryNodes();
        Assert.DoesNotContain(targetNodes, n => !n.IsCarried && n.PartIndex == 1);
        Assert.False(craft.TrySnapCarryTo(1, preferAbove: true));
    }

    [Fact]
    public void 侧贴部件统一局部正X朝外_含侧向分离器与贮箱()
    {
        foreach (double angle in new[] { 0.0, 45.0, 90.0, 180.0, -120.0 })
        {
            VabCraft craft = TankCraft();
            craft.SetSurfaceAngleSnapDegrees(0.0);
            Assert.NotNull(PlaceSide(craft, "tsp-side-separator-3m", angle));
            VabPartPlacement placed = craft.Parts[^1];
            double radians = angle * Math.PI / 180.0;
            Double3 outward = placed.EffectiveRotation.Rotate(Double3.UnitX);
            Assert.Equal(Math.Cos(radians), outward.X, 5);
            Assert.Equal(0.0, outward.Y, 5);
            Assert.Equal(Math.Sin(radians), outward.Z, 5);

            double radialLength = Math.Sqrt((placed.X * placed.X) + (placed.Z * placed.Z));
            Assert.Equal(Math.Cos(radians), placed.X / radialLength, 5);
            Assert.Equal(Math.Sin(radians), placed.Z / radialLength, 5);
        }

        // 贮箱等圆柱件侧贴也遵守同一约定：朝向被贴件的是局部 -X 面、局部 +X 朝外。
        VabCraft tankCraft = TankCraft();
        tankCraft.SetSurfaceAngleSnapDegrees(0.0);
        Assert.NotNull(PlaceSide(tankCraft, "tsp-tank-3m", 60.0));
        Double3 tankOut = tankCraft.Parts[^1].EffectiveRotation.Rotate(Double3.UnitX);
        double r60 = 60.0 * Math.PI / 180.0;
        Assert.Equal(Math.Cos(r60), tankOut.X, 5);
        Assert.Equal(Math.Sin(r60), tankOut.Z, 5);
    }
}

internal static class PartModuleListExtensions
{
    public static T? FindModule<T>(this IReadOnlyList<PartModule> modules) where T : PartModule
    {
        foreach (PartModule module in modules)
            if (module is T typed)
                return typed;
        return null;
    }
}
