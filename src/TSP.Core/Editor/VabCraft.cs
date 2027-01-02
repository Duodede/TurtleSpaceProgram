using System;
using System.Collections.Generic;
using TSP.Core.Numerics;
using TSP.Core.Parts;

namespace TSP.Core.Editor;

/// <summary>
/// 车间里的一个已放部件：中心在房间坐标里的 (X, BaseY, Z)，BaseY 是底面高度。
/// <see cref="ParentIndex" /> 指向父部件（根为 -1）；<see cref="Attach" /> 说明接在父部件的顶/底节点还是侧壁。
/// </summary>
public readonly record struct VabPartPlacement(
    string PartId,
    double X,
    double BaseY,
    double Z,
    int ParentIndex = -1,
    PartAttachKind Attach = PartAttachKind.Root,
    Quat Rotation = default)
{
    /// <summary>部件姿态（单位四元数；未旋转时为 <see cref="Quat.Identity" />）。</summary>
    public Quat EffectiveRotation => Rotation.LengthSquared > 1e-12 ? Rotation : Quat.Identity;

    public double CenterY(PartDefinition definition) => BaseY + (definition.Length * 0.5);

    /// <summary>部件几何中心（房间坐标；旋转绕的就是这个点）。</summary>
    public Double3 CenterPoint(PartDefinition definition) => new(X, CenterY(definition), Z);

    /// <summary>旋转后部件局部底面中心的位置（模型原点）。</summary>
    public Double3 BottomPoint(PartDefinition definition) =>
        CenterPoint(definition) - (EffectiveRotation.Rotate(Double3.UnitY) * (definition.Length * 0.5));
}

/// <summary>VAB 部件右键菜单里的资源条：当前装填量 / 容量（kg 或 EC）。</summary>
public readonly record struct VabPartResourceState(ResourceType Type, double Amount, double Capacity);

/// <summary>VAB 车间里自动级间段罩的摆放预览（房间坐标，底面中心在 BaseY）。</summary>
public readonly record struct VabInterstagePlacement(
    double X,
    double BaseY,
    double Z,
    double Length,
    double OuterRadius,
    double InnerRadius);

public enum VabHitRegion
{
    Side,
    TopCap,
    BottomCap,
}

/// <summary>VAB 平移/旋转工具的轴（世界坐标轴，也是三轴手柄的三根轴）。</summary>
public enum VabAxis
{
    X = 0,
    Y = 1,
    Z = 2,
}

/// <summary>射线拾取到的一个部件：命中的部件下标、命中点与命中的表面区域。</summary>
public readonly record struct VabRayHit(int Index, double X, double Y, double Z, VabHitRegion Region, double Distance);

/// <summary>部件上的连接节点：底部节点 / 顶部节点（沿部件局部 +Y 轴向的两端）。</summary>
public enum VabNodeSide
{
    Bottom = 0,
    Top = 1,
}

/// <summary>拿取部件时显示的一个连接节点（世界坐标、节点外法线与状态；给 VAB 界面画节点标记）。</summary>
public readonly record struct VabConnectionNode(
    int PartIndex,
    VabNodeSide Side,
    double X,
    double Y,
    double Z,
    double NormalX,
    double NormalY,
    double NormalZ,
    bool IsCarried,
    bool IsSnapped);

/// <summary>VAB 分级面板里的一条动作（某个部件的发动机启动 / 分离环启动）。</summary>
public sealed record VabStageAction(int PartIndex, string PartId, string DisplayName, StageActionKind Kind);

/// <summary>VAB 分级面板里的一级（Index 0 = 第一次按空格触发）。</summary>
public sealed class VabStageGroup
{
    public VabStageGroup(int index)
    {
        Index = index;
    }

    public int Index { get; }

    public List<VabStageAction> Actions { get; } = new();
}


/// <summary>
/// VAB 的树状部件装配状态（无 UI、无渲染依赖，可 headless 单测）。
///
/// 模型（KSP 式）：
///   · 第一个放下的部件是根（悬浮在房间半空，不落地）；其余部件都挂在已有部件上：
///     顶部/底部堆叠节点（StackTop / StackBottom）或**侧贴**父部件侧壁（Surface，保持竖直、径向偏开）。
///   · 每个部件记录 ParentIndex 与 Attach，形成一棵树；<see cref="ExportLayout" /> 导出成与
///     <see cref="VesselAssembly" /> / craft 文件相同的 <see cref="CraftPart" /> 列表。
///   · 点击已放部件拿起的是**整棵子树**：被拿起的部件连同所有后代一起移动（相对位置保持不变），
///     取消时整棵树放回原位。
///   · 携带时用鼠标射线拾取剩余部件：命中顶/底端帽或部件上下两端 → 吸附到堆叠节点；
///     命中中段侧壁 → 侧贴（径向吸附）。未吸附成功时只是自由预览，不能确认放置。
/// </summary>
public sealed class VabCraft
{
    public const int MinSymmetry = 1;
    public const int MaxSymmetry = 10;
    public const double DefaultSurfaceAngleSnapDegrees = 15.0;

    /// <summary>节点连接允许的最大夹角（度）：携带件节点法线与目标节点反向的偏差超过它就不能连接。</summary>
    public const double MaxNodeAttachAngleDegrees = 45.0;

    /// <summary>鼠标射线离空闲节点多近（m）算悬在节点上。</summary>
    private const double NodeSnapRayRadius = 0.9;

    /// <summary>
    /// 该部件在该端是否有连接节点：侧向分离器（<c>stackNodes=false</c>）顶/底都没有节点；
    /// 头锥（Ogive）没有顶部节点，其余部件顶/底都有。
    /// </summary>
    public static bool HasNode(PartDefinition definition, VabNodeSide side) =>
        definition.HasStackNodes && (side == VabNodeSide.Bottom || definition.Shape != PartShape.Ogive);

    /// <summary>旋转工具的支点（部件局部坐标）：头锥绕底面中心、发动机（锥形喷管）绕顶面中心，其余绕自身中心。</summary>
    public static Double3 RotationPivotLocal(PartDefinition definition) => definition.Shape switch
    {
        PartShape.Ogive => new Double3(0.0, -definition.Length * 0.5, 0.0),
        PartShape.Cone => new Double3(0.0, definition.Length * 0.5, 0.0),
        _ => new Double3(0.0, 0.0, 0.0),
    };

    /// <summary>部件旋转支点的世界坐标（几何中心 + 姿态旋转后的局部支点）。</summary>
    public static Double3 RotationPivotPoint(VabPartPlacement placement, PartDefinition definition) =>
        placement.CenterPoint(definition) + placement.EffectiveRotation.Rotate(RotationPivotLocal(definition));

    /// <summary>把旋转角度吸附到 step 度步长（0 = 不吸附，返回原值）。</summary>
    public static double SnapRotationAngle(double angleRadians, double stepDegrees)
    {
        if (stepDegrees <= 0.0) return angleRadians;
        double step = stepDegrees * Math.PI / 180.0;
        return Math.Round(angleRadians / step) * step;
    }

    private sealed class Node
    {
        public string PartId = string.Empty;
        public int Parent = -1;
        public PartAttachKind Attach = PartAttachKind.Root;
        public double Cx;
        public double Cy;
        public double Cz;

        /// <summary>分级级号（显式值；-1 = 按树自动推导）。</summary>
        public int Stage = -1;

        /// <summary>各资源自定义装填量（下标 = ResourceType；null = 全部按容量加满）。</summary>
        public double[]? ResourceLoads;

        /// <summary>对称组编号（0 = 不属于任何对称组）：同组节点是同一个部件围绕对称轴的 N 份副本。</summary>
        public int SymmetryGroup;

        /// <summary>在对称组里的副本序号（0..SymmetryCount-1，与父对称组的序号对齐）。</summary>
        public int SymmetryIndex;

        /// <summary>对称组份数（非对称件为 1）。</summary>
        public int SymmetryCount = 1;

        /// <summary>部件姿态（世界朝向；局部 +Y = 部件轴，Identity = 竖直正放）。</summary>
        public Quat Orientation = Quat.Identity;

        public double Radius(PartDefinition definition) => Math.Max(definition.Diameter, definition.TopDiameter) * 0.5;

        public Node Clone() => new()
        {
            PartId = PartId,
            Parent = Parent,
            Attach = Attach,
            Cx = Cx,
            Cy = Cy,
            Cz = Cz,
            Stage = Stage,
            ResourceLoads = ResourceLoads is null ? null : (double[])ResourceLoads.Clone(),
            SymmetryGroup = SymmetryGroup,
            SymmetryIndex = SymmetryIndex,
            SymmetryCount = SymmetryCount,
            Orientation = Orientation,
        };
    }

    private readonly List<Node> _parts = new();

    private List<Node>? _carryNodes;      // 本地偏移相对被携带子树的根中心；Parent 是本地下标（根为 -1）
    private List<Node>? _carryOriginal;    // 拿起时整张列表的快照（取消时原样还原）
    private double _carryCenterX;
    private double _carryCenterY;
    private double _carryCenterZ;
    private int _carryAttachParent = -1;    // 在 _parts 里的父部件下标
    private PartAttachKind _carryAttachKind = PartAttachKind.Root;
    private bool _carrySnapped;
    // 从对称组里拿起的部件：重新放置时要恢复的对称份数（1 = 非对称拿取）。
    private int _carrySymmetryCount = 1;
    // 吸附到倾斜节点时对整棵携带子树额外施加的世界旋转（对齐节点法线；自由携带为 Identity）。
    private Quat _carryRotation = Quat.Identity;
    private bool _carrySnapTargetTop;
    private bool _carrySnapChildTop;

    private int _symmetryCount = 1;
    private int _nextSymmetryGroup = 1;
    private bool _customSymmetryCenter;
    private double _symmetryCenterX;
    private double _symmetryCenterZ;
    private double _surfaceAngleSnapDegrees = DefaultSurfaceAngleSnapDegrees;
    private int _selectedPart = -1;

    private List<VabPartPlacement>? _partsView;
    private List<VabPartPlacement>? _carryView;

    public IReadOnlyList<VabPartPlacement> Parts
    {
        get
        {
            _partsView ??= BuildView(_parts, 0.0, 0.0, 0.0, asOffsets: false);
            return _partsView;
        }
    }

    public int Count => _parts.Count;

    public bool IsEmpty => _parts.Count == 0;

    /// <summary>对称建造数量（1 = 关闭；1..10，围绕对称轴每 2π/N 复制一份）。</summary>
    public int SymmetryCount => _symmetryCount;

    /// <summary>侧贴时绕目标轴的角度吸附步长（度）；0 = 不限制。</summary>
    public double SurfaceAngleSnapDegrees => _surfaceAngleSnapDegrees;

    /// <summary>当前选中的部件下标（-1 = 无；供平移/旋转工具用）。</summary>
    public int SelectedPart => _selectedPart >= 0 && _selectedPart < _parts.Count ? _selectedPart : -1;

    /// <summary>当前携带的部件是不是从场景里拿起来的（true：可拖到删除区删除整棵子树；false：从竖栏新拿的）。</summary>
    public bool CarriedFromScene => IsCarrying && _carryOriginal is not null;

    /// <summary>对称中心（房间 XZ）：默认取根部件轴线，自选时用 SetSymmetryCenter 指定的点。</summary>
    public (double X, double Z) SymmetryCenter
    {
        get
        {
            if (_customSymmetryCenter)
                return (_symmetryCenterX, _symmetryCenterZ);
            int root = FindRootIndex();
            return root >= 0 ? (_parts[root].Cx, _parts[root].Cz) : (0.0, 0.0);
        }
    }

    public bool CustomSymmetryCenter => _customSymmetryCenter;

    public void SetSymmetryCount(int count) => _symmetryCount = Math.Clamp(count, MinSymmetry, MaxSymmetry);

    public void SetSurfaceAngleSnapDegrees(double degrees) =>
        _surfaceAngleSnapDegrees = degrees <= 0.0 ? 0.0 : Math.Min(degrees, 180.0);

    /// <summary>对称中心恢复为根部件轴线。</summary>
    public void SetSymmetryCenterToRoot()
    {
        _customSymmetryCenter = false;
        _symmetryCenterX = 0.0;
        _symmetryCenterZ = 0.0;
    }

    /// <summary>把对称中心设到某个已放部件的轴线上。</summary>
    public bool SetSymmetryCenterToPart(int partIndex)
    {
        if (partIndex < 0 || partIndex >= _parts.Count) return false;
        _customSymmetryCenter = true;
        _symmetryCenterX = _parts[partIndex].Cx;
        _symmetryCenterZ = _parts[partIndex].Cz;
        return true;
    }

    /// <summary>直接指定对称中心（房间 XZ）。</summary>
    public void SetSymmetryCenter(double x, double z)
    {
        _customSymmetryCenter = true;
        _symmetryCenterX = x;
        _symmetryCenterZ = z;
    }

    private int FindRootIndex() => _parts.Count == 0 ? -1 : MainRootIndex();

    /// <summary>主装配体根：森林里节点最多的那棵树（并列取先出现的）；自由放在边上的孤立件不算。</summary>
    private int MainRootIndex()
    {
        int best = -1;
        int bestCount = -1;
        for (int i = 0; i < _parts.Count; i++)
        {
            if (_parts[i].Parent >= 0) continue;
            int count = CollectSubtree(i).Count;
            if (count > bestCount)
            {
                bestCount = count;
                best = i;
            }
        }

        return best >= 0 ? best : 0;
    }

    public void SelectPart(int partIndex)
    {
        _selectedPart = partIndex >= 0 && partIndex < _parts.Count ? partIndex : -1;
    }

    public void ClearSelection() => _selectedPart = -1;

    /// <summary>携带中部件要恢复的对称份数（从对称组拿起时为 N，普通拿取为 1）。</summary>
    public int CarrySymmetryCount => IsCarrying ? _carrySymmetryCount : 1;

    /// <summary>该部件是否属于一个多副本对称组。</summary>
    public bool IsSymmetricPart(int partIndex) =>
        partIndex >= 0 && partIndex < _parts.Count
        && _parts[partIndex].SymmetryGroup != 0 && _parts[partIndex].SymmetryCount > 1;

    /// <summary>该部件所在对称组的全部部件下标（按 SymmetryIndex 升序；非对称件只含自己）。</summary>
    public IReadOnlyList<int> GetSymmetryGroup(int partIndex)
    {
        if (partIndex < 0 || partIndex >= _parts.Count)
            return Array.Empty<int>();
        Node node = _parts[partIndex];
        if (node.SymmetryGroup == 0 || node.SymmetryCount <= 1)
            return new[] { partIndex };

        var members = new List<int>(node.SymmetryCount);
        for (int i = 0; i < _parts.Count; i++)
            if (_parts[i].SymmetryGroup == node.SymmetryGroup)
                members.Add(i);
        members.Sort((a, b) => _parts[a].SymmetryIndex.CompareTo(_parts[b].SymmetryIndex));
        return members;
    }

    /// <summary>该部件是否属于当前选中的对称组（高亮用，选中组里任一成员时整组都亮）。</summary>
    public bool IsSelectedGroupMember(int partIndex)
    {
        int selected = SelectedPart;
        if (selected < 0) return false;
        if (partIndex == selected) return true;
        Node sel = _parts[selected];
        Node node = _parts[partIndex];
        return sel.SymmetryGroup != 0 && node.SymmetryGroup == sel.SymmetryGroup;
    }

    /// <summary>
    /// 携带中的对称组其余副本的预览位置（绕当前对称轴按 2πk/N 旋转），给界面画半透明虚影；
    /// 非对称携带返回空。
    /// </summary>
    public IReadOnlyList<VabPartPlacement> GetCarriedSymmetryGhosts()
    {
        if (!IsCarrying || _carrySymmetryCount <= 1 || _carryNodes is not { Count: > 0 } nodes)
            return Array.Empty<VabPartPlacement>();

        (double axisX, double axisZ) = SymmetryCenter;
        var result = new List<VabPartPlacement>();
        for (int copy = 1; copy < _carrySymmetryCount; copy++)
        {
            double angle = (2.0 * Math.PI * copy) / _carrySymmetryCount;
            double cos = Math.Cos(angle);
            double sin = Math.Sin(angle);
            for (int k = 0; k < nodes.Count; k++)
            {
                Node carried = nodes[k];
                Double3 offset = _carryRotation.Rotate(new Double3(carried.Cx, carried.Cy, carried.Cz));
                double px = _carryCenterX + offset.X - axisX;
                double pz = _carryCenterZ + offset.Z - axisZ;
                double rx = axisX + (px * cos) - (pz * sin);
                double rz = axisZ + (px * sin) + (pz * cos);
                double cy = _carryCenterY + offset.Y;
                PartDefinition definition = RequireDefinition(carried.PartId);
                Quat ghostRotation = (YawQuat(angle) * _carryRotation * carried.Orientation).Normalized;
                result.Add(new VabPartPlacement(
                    carried.PartId,
                    rx,
                    cy - (definition.Length * 0.5),
                    rz,
                    carried.Parent,
                    carried.Parent < 0 ? PartAttachKind.Root : carried.Attach,
                    ghostRotation));
            }
        }

        return result;
    }

    /// <summary>部件右键菜单：该部件当前各资源装填量与容量。</summary>
    public IReadOnlyList<VabPartResourceState> GetPartResources(int partIndex)
    {
        if (partIndex < 0 || partIndex >= _parts.Count)
            return Array.Empty<VabPartResourceState>();

        Node node = _parts[partIndex];
        PartDefinition definition = RequireDefinition(node.PartId);
        IReadOnlyList<ResourceAmount> capacities = ResourceCatalog.CapacitiesOf(definition);
        if (capacities.Count == 0)
            return Array.Empty<VabPartResourceState>();

        var result = new List<VabPartResourceState>(capacities.Count);
        foreach (ResourceAmount capacity in capacities)
        {
            double amount = node.ResourceLoads is { } loads
                ? Math.Clamp(loads[(int)capacity.Type], 0.0, capacity.Mass)
                : capacity.Mass;
            result.Add(new VabPartResourceState(capacity.Type, amount, capacity.Mass));
        }

        return result;
    }

    /// <summary>设置某部件某资源的装填量（钳到 0..容量）；全部回到满箱时清除自定义覆盖。</summary>
    public bool SetPartResource(int partIndex, ResourceType type, double amount)
    {
        if (partIndex < 0 || partIndex >= _parts.Count)
            return false;

        // 对称组同步：改一份副本的装填量，整组一起变。
        bool changed = false;
        foreach (int member in GetSymmetryGroup(partIndex))
            changed |= SetPartResourceSingle(member, type, amount);
        InvalidateViews();
        return changed;
    }

    private bool SetPartResourceSingle(int partIndex, ResourceType type, double amount)
    {
        Node node = _parts[partIndex];
        PartDefinition definition = RequireDefinition(node.PartId);
        IReadOnlyList<ResourceAmount> capacities = ResourceCatalog.CapacitiesOf(definition);
        double capacity = 0.0;
        foreach (ResourceAmount entry in capacities)
        {
            if (entry.Type == type)
            {
                capacity = entry.Mass;
                break;
            }
        }

        if (capacity <= 0.0)
            return false;

        double clamped = Math.Clamp(amount, 0.0, capacity);
        node.ResourceLoads ??= FullLoads(capacities);
        if (Math.Abs(node.ResourceLoads[(int)type] - clamped) < 1e-9)
            return false;
        node.ResourceLoads[(int)type] = clamped;
        NormalizeLoads(node, capacities);
        return true;
    }

    private static double[] FullLoads(IReadOnlyList<ResourceAmount> capacities)
    {
        var loads = new double[ResourceCatalog.Count];
        foreach (ResourceAmount entry in capacities)
            loads[(int)entry.Type] = entry.Mass;
        return loads;
    }

    private static void NormalizeLoads(Node node, IReadOnlyList<ResourceAmount> capacities)
    {
        if (node.ResourceLoads is null) return;
        foreach (ResourceAmount entry in capacities)
        {
            if (Math.Abs(node.ResourceLoads[(int)entry.Type] - entry.Mass) > 1e-9)
                return;
        }

        node.ResourceLoads = null;
    }

    public string? CarriedPartId => _carryNodes is { Count: > 0 } ? _carryNodes[0].PartId : null;

    public bool IsCarrying => _carryNodes is { Count: > 0 };

    /// <summary>携带子树根的预览中心（房间坐标）。</summary>
    public double CarryCenterX => IsCarrying ? _carryCenterX : 0.0;

    public double CarryCenterY => IsCarrying ? _carryCenterY : 0.0;

    public double CarryCenterZ => IsCarrying ? _carryCenterZ : 0.0;

    /// <summary>携带子树根的底面高度（兼容旧渲染/测试的口径）。</summary>
    public double CarryBaseY
    {
        get
        {
            if (_carryNodes is not { Count: > 0 } nodes) return 0.0;
            PartDefinition root = RequireDefinition(nodes[0].PartId);
            return _carryCenterY - (root.Length * 0.5);
        }
    }

    public double CarryX => CarryCenterX;

    public double CarryZ => CarryCenterZ;

    /// <summary>携带部件（含子树）当前是否已吸附到某个已放部件上（未吸附也可以自由放置）。</summary>
    public bool CarrySnapped => IsCarrying && _carrySnapped;

    /// <summary>吸附到倾斜节点时整棵携带子树的额外对齐旋转（未吸附为 Identity）。</summary>
    public Quat CarryRotation => IsCarrying ? _carryRotation : Quat.Identity;

    /// <summary>
    /// 携带中要显示的连接节点：每个已放部件的**空闲**节点 + 拿取部件根节点的两个节点。
    /// </summary>
    public IReadOnlyList<VabConnectionNode> GetCarryNodes()
    {
        if (!IsCarrying || _carryNodes is not { Count: > 0 } nodes)
            return Array.Empty<VabConnectionNode>();

        var result = new List<VabConnectionNode>();
        for (int i = 0; i < _parts.Count; i++)
        {
            Node node = _parts[i];
            PartDefinition definition = RequireDefinition(node.PartId);
            for (int s = 0; s < 2; s++)
            {
                var side = (VabNodeSide)s;
                if (!HasNode(definition, side) || IsNodeOccupied(i, side)) continue;
                (Double3 pos, Double3 normal) = WorldNode(node, definition, side);
                bool snapped = _carrySnapped && _carryAttachParent == i
                    && ((side == VabNodeSide.Top) == _carrySnapTargetTop);
                result.Add(new VabConnectionNode(i, side, pos.X, pos.Y, pos.Z,
                    normal.X, normal.Y, normal.Z, false, snapped));
            }
        }

        Node root = nodes[0];
        PartDefinition rootDef = RequireDefinition(root.PartId);
        for (int s = 0; s < 2; s++)
        {
            var side = (VabNodeSide)s;
            if (!HasNode(rootDef, side)) continue;
            (Double3 pos, Double3 normal) = WorldCarryRootNode(root, rootDef, side);
            bool snapped = _carrySnapped && ((side == VabNodeSide.Top) == _carrySnapChildTop);
            result.Add(new VabConnectionNode(-1, side, pos.X, pos.Y, pos.Z,
                normal.X, normal.Y, normal.Z, true, snapped));
        }

        return result;
    }

    /// <summary>携带中的全部部件（根 + 后代），位置已随当前携带中心移动好。</summary>
    public IReadOnlyList<VabPartPlacement> CarriedParts
    {
        get
        {
            if (_carryNodes is not { Count: > 0 } nodes)
                return Array.Empty<VabPartPlacement>();
            _carryView ??= BuildCarryView(nodes);
            return _carryView;
        }
    }

    /// <summary>
    /// 点击竖栏/侧栏部件进入携带（点击后跟随光标，再点击画面才放置；空场景也一样）。
    /// 不直接落地。
    /// </summary>
    public void BeginCarry(string partId)
    {
        RequireDefinition(partId);
        if (IsCarrying) CancelCarry();
        StartCarrySingle(partId, 0.0, VabRoom.Height * 0.5, 0.0);
        InvalidateViews();
    }

    /// <summary>
    /// 点击左侧竖栏的部件：
    ///   · 空场景：直接悬浮放到房间中心竖轴的半空（根部件），返回放置记录；
    ///   · 非空场景：开始携带（单件，位置初始也在半空），返回 null。
    /// </summary>
    public VabPartPlacement? ClickSidebarPart(string partId)
    {
        PartDefinition definition = RequireDefinition(partId);
        if (IsCarrying) CancelCarry();

        if (_parts.Count == 0)
        {
            double centerY = VabRoom.Height * 0.5;
            return PlaceAt(partId, 0.0, centerY - (definition.Length * 0.5), 0.0);
        }

        StartCarrySingle(partId, 0.0, VabRoom.Height * 0.5, 0.0);
        return null;
    }

    /// <summary>
    /// 点击场景里第 <paramref name="index"/> 个已放部件：连同它的全部后代子树一起拿起来，
    /// 被拿起的部件移出场景列表并进入携带状态。取消携带会把整棵树放回原位。
    /// </summary>
    public bool TryPickUpPart(int index)
    {
        if (IsCarrying) CancelCarry();
        if (index < 0 || index >= _parts.Count) return false;

        // 主件子树（被点中的那一份）连同它带起来的子件，进入携带。
        List<int> subtree = CollectSubtree(index);
        var oldToLocal = new Dictionary<int, int>(subtree.Count);
        for (int k = 0; k < subtree.Count; k++)
            oldToLocal[subtree[k]] = k;

        Node pickupRoot = _parts[index];
        int groupCount = 1;
        if (pickupRoot.SymmetryGroup != 0 && pickupRoot.SymmetryCount > 1)
        {
            IReadOnlyList<int> group = GetSymmetryGroup(index);
            groupCount = group.Count;
        }

        // 对称组：点击任一副本时整组（及其各自子树）一起离开场景——其余副本不留在原地，
        // 重新放置时按新的主件位置同步生成（取消则整组原样还原）。
        IReadOnlyList<int> groupMembers = groupCount > 1 ? GetSymmetryGroup(index) : new[] { index };
        var removed = new HashSet<int>();
        foreach (int member in groupMembers)
        {
            foreach (int descendant in CollectSubtree(member))
                removed.Add(descendant);
        }

        _carryOriginal = CloneList(_parts);
        _carrySymmetryCount = groupCount;

        _carryNodes = new List<Node>(subtree.Count);
        foreach (int oldIndex in subtree)
        {
            Node node = _parts[oldIndex];
            int localParent = node.Parent >= 0 && oldToLocal.TryGetValue(node.Parent, out int mapped) ? mapped : -1;
            _carryNodes.Add(new Node
            {
                PartId = node.PartId,
                Parent = localParent,
                Attach = localParent < 0 ? PartAttachKind.Root : node.Attach,
                Cx = node.Cx - pickupRoot.Cx,
                Cy = node.Cy - pickupRoot.Cy,
                Cz = node.Cz - pickupRoot.Cz,
                Stage = node.Stage,
                ResourceLoads = node.ResourceLoads is null ? null : (double[])node.ResourceLoads.Clone(),
                Orientation = node.Orientation,
            });
        }

        // 从场景里移除整组（含子树）并重建剩余列表的父下标。
        var remaining = new List<Node>(_parts.Count - removed.Count);
        var oldToNew = new Dictionary<int, int>(_parts.Count);
        for (int i = 0; i < _parts.Count; i++)
        {
            if (removed.Contains(i)) continue;
            oldToNew[i] = remaining.Count;
            remaining.Add(_parts[i]);
        }

        foreach (Node node in remaining)
        {
            if (node.Parent >= 0 && oldToNew.TryGetValue(node.Parent, out int mapped))
                node.Parent = mapped;
        }

        _parts.Clear();
        _parts.AddRange(remaining);

        _carryCenterX = pickupRoot.Cx;
        _carryCenterY = pickupRoot.Cy;
        _carryCenterZ = pickupRoot.Cz;
        _carryAttachParent = pickupRoot.Parent >= 0 && oldToNew.TryGetValue(pickupRoot.Parent, out int newParent)
            ? newParent
            : -1;
        _carryAttachKind = PartAttachKind.Root;
        _carrySnapped = false;
        _carryRotation = Quat.Identity;
        _carrySnapTargetTop = false;
        _carrySnapChildTop = false;
        _selectedPart = -1;
        InvalidateViews();
        return true;
    }

        /// <summary>
    /// Alt+左键复制：把第 <paramref name="index"/> 个部件连同全部后代复制一份进入携带，
    /// 原部件留在场景里不动；复制件放到哪就新增在哪（取消/删除只丢弃复制件）。
    /// 若源部件属于对称组，复制组份数记入 <c>_carrySymmetryCount</c>（与原组份数一致）。
    /// </summary>
    public bool TryCarryCopy(int index)
    {
        if (IsCarrying) CancelCarry();
        if (index < 0 || index >= _parts.Count) return false;

        List<int> subtree = CollectSubtree(index);
        var oldToLocal = new Dictionary<int, int>(subtree.Count);
        for (int k = 0; k < subtree.Count; k++)
            oldToLocal[subtree[k]] = k;

        Node sourceRoot = _parts[index];
        int groupCount = 1;
        if (sourceRoot.SymmetryGroup != 0 && sourceRoot.SymmetryCount > 1)
            groupCount = GetSymmetryGroup(index).Count;

        _carryNodes = new List<Node>(subtree.Count);
        foreach (int oldIndex in subtree)
        {
            Node node = _parts[oldIndex];
            int localParent = node.Parent >= 0 && oldToLocal.TryGetValue(node.Parent, out int mapped) ? mapped : -1;
            _carryNodes.Add(new Node
            {
                PartId = node.PartId,
                Parent = localParent,
                Attach = localParent < 0 ? PartAttachKind.Root : node.Attach,
                Cx = node.Cx - sourceRoot.Cx,
                Cy = node.Cy - sourceRoot.Cy,
                Cz = node.Cz - sourceRoot.Cz,
                Stage = node.Stage,
                ResourceLoads = node.ResourceLoads is null ? null : (double[])node.ResourceLoads.Clone(),
                Orientation = node.Orientation,
            });
        }

        _carryOriginal = null;
        _carrySymmetryCount = groupCount;
        _carryCenterX = sourceRoot.Cx;
        _carryCenterY = sourceRoot.Cy;
        _carryCenterZ = sourceRoot.Cz;
        _carryAttachParent = -1;
        _carryAttachKind = PartAttachKind.Root;
        _carrySnapped = false;
        _carryRotation = Quat.Identity;
        _carrySnapTargetTop = false;
        _carrySnapChildTop = false;
        _carryView = null;
        _selectedPart = -1;
        InvalidateViews();
        return true;
    }

    /// <summary>
    /// 把携带的子树吸附到第 <paramref name="targetIndex"/> 个已放部件的堆叠节点上。
    /// <paramref name="preferAbove"/> 先试顶部节点（在它上面），否则先试底部节点；节点被占用或出房间时改试另一个。
    /// </summary>
    public bool TrySnapCarryTo(int targetIndex, bool preferAbove)
    {
        if (!IsCarrying || targetIndex < 0 || targetIndex >= _parts.Count) return false;

        if (TryStackWithFallback(targetIndex, preferAbove)) return true;
        return false;
    }

    /// <summary>
    /// 携带中：用鼠标射线拾取已放部件并吸附（堆叠节点或侧贴）。返回是否吸附成功；
    /// <paramref name="hitIndex"/> 是射线命中的已放部件下标（没命中为 -1）。
    /// </summary>
    public bool TrySnapCarryByRay(Double3 origin, Double3 direction, out int hitIndex)
    {
        hitIndex = -1;
        if (!IsCarrying) return false;

        // 1) 鼠标悬在某个空闲节点附近 → 直接吸到该节点（可显示节点标记让鼠标找得到）。
        if (TrySnapToNodeNearRay(origin, direction))
        {
            hitIndex = _carryAttachParent;
            return true;
        }

        if (!RaycastDetailed(origin, direction, out VabRayHit hit))
        {
            ClearCarrySnap();
            return false;
        }

        hitIndex = hit.Index;
        if (!TrySnapCarryToHit(hit))
        {
            ClearCarrySnap();
            return false;
        }

        return _carrySnapped;
    }

    /// <summary>携带中：没有指向可吸附目标时的自由预览（整棵子树根中心放到给定点，整体钳进房间）。</summary>
    public void MoveCarryFree(double x, double centerY, double z)
    {
        if (!IsCarrying) return;

        // 自由预览用原始姿态（不保留上一次吸附的额外旋转）。
        _carryRotation = Quat.Identity;
        _carrySnapTargetTop = false;
        _carrySnapChildTop = false;
        _carrySnapped = false;
        _carryAttachParent = -1;
        _carryAttachKind = PartAttachKind.Root;

        (double minX, double maxX, double minY, double maxY, double minZ, double maxZ) = CarryLocalExtents(Quat.Identity);
        double margin = VabRoom.WallMargin;

        double cxMin = -(VabRoom.HalfWidth - margin) - minX;
        double cxMax = (VabRoom.HalfWidth - margin) - maxX;
        double czMin = -(VabRoom.HalfDepth - margin) - minZ;
        double czMax = (VabRoom.HalfDepth - margin) - maxZ;
        double cyMin = margin - minY;
        double cyMax = VabRoom.Height - margin - maxY;

        _carryCenterX = ClampIntoRange(x, cxMin, cxMax);
        _carryCenterY = ClampIntoRange(centerY, cyMin, cyMax);
        _carryCenterZ = ClampIntoRange(z, czMin, czMax);
        _carryView = null;
    }

    /// <summary>
    /// 确认放置携带的子树：吸附在节点/侧壁上就按吸附姿态接上去；未吸附时也可以自由放置
    /// （临时放在边上，作为独立根部件，不连接主装配体）。放不下房间时返回 null 并保持携带。
    /// </summary>
    public VabPartPlacement? ConfirmCarry()
    {
        if (_carryNodes is not { Count: > 0 } nodes) return null;

        (double axisX, double axisZ) = SymmetryCenter;
        bool attached = _carrySnapped && _carryAttachParent >= 0 && _carryAttachParent < _parts.Count;

        int copies = 1;
        bool alignToParent = false;
        List<int> parentGroup = new List<int>();
        if (attached)
        {
            Node attachParent = _parts[_carryAttachParent];
            if (attachParent.SymmetryGroup != 0 && attachParent.SymmetryCount > 1)
            {
                parentGroup = new List<int>(GetSymmetryGroup(_carryAttachParent));
                copies = parentGroup.Count;
                alignToParent = copies > 1;
            }
        }

        // 悬空自由放置（没吸附到任何部件/节点）永远只放一份：对称只对连接到主装配体时生效。
        if (attached && !alignToParent)
        {
            if (_carrySymmetryCount > 1) copies = _carrySymmetryCount;
            else if (_symmetryCount > 1) copies = _symmetryCount;
        }

        int rootParent = attached ? _carryAttachParent : -1;
        PartAttachKind attachKind = attached ? _carryAttachKind : PartAttachKind.Root;

        var specs = new List<(double Angle, int RootParent, int SymmetryIndex)>();
        if (copies > 1 && alignToParent)
        {
            double hitAngle = ParentAxisAngle(_carryAttachParent, axisX, axisZ);
            foreach (int member in parentGroup)
            {
                double delta = member == _carryAttachParent
                    ? 0.0
                    : NormalizeAngle(ParentAxisAngle(member, axisX, axisZ) - hitAngle);
                specs.Add((delta, member, _parts[member].SymmetryIndex));
            }

            int primaryIndex = specs.FindIndex(sp => sp.RootParent == _carryAttachParent);
            if (primaryIndex > 0)
            {
                var primary = specs[primaryIndex];
                specs.RemoveAt(primaryIndex);
                specs.Insert(0, primary);
            }
        }
        else if (copies > 1)
        {
            for (int k = 0; k < copies; k++)
                specs.Add(((2.0 * Math.PI * k) / copies, rootParent, k));

            // 围绕对称轴旋转后与主件重合（例如沿轴线堆叠）：无法形成对称，退化为单件。
            for (int k = 1; k < specs.Count; k++)
            {
                RotateAroundAxis(_carryCenterX, _carryCenterZ, axisX, axisZ, specs[k].Angle,
                    out double rx, out double rz);
                double dx = rx - _carryCenterX;
                double dz = rz - _carryCenterZ;
                if ((dx * dx) + (dz * dz) < 1e-8)
                {
                    specs.Clear();
                    specs.Add((0.0, rootParent, 0));
                    copies = 1;
                    break;
                }
            }
        }
        else
        {
            specs.Add((0.0, rootParent, 0));
        }

        // 校验：每一份都完整留在房间里；吸附到节点时目标节点必须仍空着。
        Quat carryRot = _carryRotation;
        for (int sp = 0; sp < specs.Count; sp++)
        {
            (double angle, int rootParentForSpec, _) = specs[sp];
            for (int k = 0; k < nodes.Count; k++)
            {
                Node carried = nodes[k];
                Double3 offset = carryRot.Rotate(new Double3(carried.Cx, carried.Cy, carried.Cz));
                RotateAroundAxis(_carryCenterX + offset.X, _carryCenterZ + offset.Z, axisX, axisZ, angle,
                    out double rx, out double rz);
                double cy = _carryCenterY + offset.Y;
                PartDefinition definition = RequireDefinition(carried.PartId);
                double radius = carried.Radius(definition);
                Quat worldOrientation = (YawQuat(angle) * carryRot * carried.Orientation).Normalized;
                if (!OrientedFits(rx, cy, rz, definition, radius, worldOrientation))
                    return null;
            }

            if (rootParentForSpec >= 0 && rootParentForSpec < _parts.Count
                && attachKind is PartAttachKind.StackTop or PartAttachKind.StackBottom)
            {
                VabNodeSide targetSide = attachKind == PartAttachKind.StackTop ? VabNodeSide.Top : VabNodeSide.Bottom;
                if (IsNodeOccupied(rootParentForSpec, targetSide))
                    return null;
            }
        }

        // 提交：主件 + 其余对称副本。
        bool symmetric = copies > 1;
        int[] groupIds = new int[nodes.Count];
        if (symmetric)
        {
            for (int k = 0; k < nodes.Count; k++)
                groupIds[k] = _nextSymmetryGroup++;
        }

        int baseIndex = _parts.Count;
        for (int sp = 0; sp < specs.Count; sp++)
        {
            (double angle, int rootParentForSpec, int symmetryIndex) = specs[sp];
            int copyStart = _parts.Count;
            for (int k = 0; k < nodes.Count; k++)
            {
                Node carried = nodes[k];
                Double3 offset = carryRot.Rotate(new Double3(carried.Cx, carried.Cy, carried.Cz));
                RotateAroundAxis(_carryCenterX + offset.X, _carryCenterZ + offset.Z, axisX, axisZ, angle,
                    out double rx, out double rz);
                var node = new Node
                {
                    PartId = carried.PartId,
                    Cx = rx,
                    Cy = _carryCenterY + offset.Y,
                    Cz = rz,
                    Stage = carried.Stage,
                    ResourceLoads = carried.ResourceLoads is null ? null : (double[])carried.ResourceLoads.Clone(),
                    Orientation = (YawQuat(angle) * carryRot * carried.Orientation).Normalized,
                };

                if (k == 0)
                {
                    node.Parent = rootParentForSpec;
                    node.Attach = rootParentForSpec < 0 ? PartAttachKind.Root : attachKind;
                }
                else
                {
                    node.Parent = copyStart + carried.Parent;
                    node.Attach = carried.Attach;
                }

                if (symmetric)
                {
                    node.SymmetryGroup = groupIds[k];
                    node.SymmetryIndex = symmetryIndex;
                    node.SymmetryCount = copies;
                }

                _parts.Add(node);
            }
        }

        VabPartPlacement rootPlacement = ToPlacement(_parts[baseIndex], baseIndex);
        ClearCarry();
        InvalidateViews();
        return rootPlacement;
    }

    /// <summary>某父件相对对称轴的方位角（在轴线上视为 0）。</summary>
    private double ParentAxisAngle(int parentIndex, double axisX, double axisZ)
    {
        Node parent = _parts[parentIndex];
        double dx = parent.Cx - axisX;
        double dz = parent.Cz - axisZ;
        return (dx * dx) + (dz * dz) < 1e-12 ? 0.0 : Math.Atan2(dz, dx);
    }

    private static double NormalizeAngle(double angle)
    {
        while (angle > Math.PI) angle -= 2.0 * Math.PI;
        while (angle < -Math.PI) angle += 2.0 * Math.PI;
        return angle;
    }

    /// <summary>把 (x,z) 绕轴 (axisX,axisZ) 旋转 angle（+X 转向 +Z，与侧贴/对称同向）。</summary>
    private static void RotateAroundAxis(double x, double z, double axisX, double axisZ, double angle,
        out double rotatedX, out double rotatedZ)
    {
        double cos = Math.Cos(angle);
        double sin = Math.Sin(angle);
        double dx = x - axisX;
        double dz = z - axisZ;
        rotatedX = axisX + (dx * cos) - (dz * sin);
        rotatedZ = axisZ + (dx * sin) + (dz * cos);
    }

        /// <summary>取消携带：从场景拿起的子树整棵放回原位；从竖栏拿的新件直接丢弃。</summary>
    public void CancelCarry()
    {
        if (!IsCarrying) return;

        if (_carryOriginal is { } snapshot)
        {
            _parts.Clear();
            _parts.AddRange(snapshot);
        }

        ClearCarry();
        InvalidateViews();
    }

    /// <summary>把携带中的部件丢弃：从场景拿起的子树直接删除（不还原），竖栏新件等同取消。</summary>
    public bool DeleteCarried()
    {
        if (!IsCarrying) return false;
        ClearCarry();
        _selectedPart = -1;
        InvalidateViews();
        return true;
    }

    /// <summary>
    /// 平移选中的部件。对称组按**对称性保持**方式平移：位移先换算到选中副本的局部坐标系
    /// （相对对称轴的径向 / 切向 / 竖直），再按每份副本绕对称轴的方位角旋转到各自坐标系；
    /// 而不是所有副本朝同一个世界方向平移把环打歪。单件（非对称组）就是普通平移。
    /// <paramref name="includeConnected" /> = true 时各副本带上自己的子树一起动。
    /// 边界按统一比例收缩（保持对称）；完全挪不动返回 false。
    /// </summary>
    public bool TranslateSelected(double dx, double dy, double dz, bool includeConnected)
    {
        int selected = SelectedPart;
        if (selected < 0) return false;

        IReadOnlyList<int> roots = GetSymmetryGroup(selected);
        bool symmetric = roots.Count > 1;
        (double axisX, double axisZ) = SymmetryCenter;
        double theta0 = symmetric ? AxisAngleOf(_parts[selected], axisX, axisZ) : 0.0;

        var members = new List<(List<int> Indices, double DX, double DY, double DZ)>(roots.Count);
        foreach (int root in roots)
        {
            double deltaAngle = symmetric ? AxisAngleOf(_parts[root], axisX, axisZ) - theta0 : 0.0;
            double cos = Math.Cos(deltaAngle);
            double sin = Math.Sin(deltaAngle);
            double mdx = (dx * cos) - (dz * sin);
            double mdz = (dx * sin) + (dz * cos);
            List<int> indices = includeConnected ? CollectSubtree(root) : new List<int> { root };
            members.Add((indices, mdx, dy, mdz));
        }

        double tMax = 1.0;
        double margin = VabRoom.WallMargin;
        var seen = new HashSet<int>();
        foreach ((List<int> indices, double mdx, double mdy, double mdz) in members)
        {
            foreach (int index in indices)
            {
                if (!seen.Add(index)) continue;
                Node node = _parts[index];
                PartDefinition definition = RequireDefinition(node.PartId);
                double radius = node.Radius(definition);
                (double ex, double ey, double ez) = HalfExtents(definition, radius, node.Orientation);
                double maxX = VabRoom.HalfWidth - margin - ex;
                double maxZ = VabRoom.HalfDepth - margin - ez;
                double minCenterY = margin + ey;
                double maxCenterY = VabRoom.Height - margin - ey;
                tMax = Math.Min(tMax, AxisMoveLimit(node.Cx, mdx, -maxX, maxX));
                tMax = Math.Min(tMax, AxisMoveLimit(node.Cz, mdz, -maxZ, maxZ));
                tMax = Math.Min(tMax, AxisMoveLimit(node.Cy, mdy, minCenterY, maxCenterY));
            }
        }

        if (tMax <= 1e-12) return false;
        if (tMax > 1.0) tMax = 1.0;

        bool moved = false;
        seen.Clear();
        foreach ((List<int> indices, double mdx0, double mdy0, double mdz0) in members)
        {
            double mdx = mdx0 * tMax;
            double mdy = mdy0 * tMax;
            double mdz = mdz0 * tMax;
            if (Math.Abs(mdx) + Math.Abs(mdy) + Math.Abs(mdz) < 1e-12) continue;
            foreach (int index in indices)
            {
                if (!seen.Add(index)) continue;
                Node node = _parts[index];
                node.Cx += mdx;
                node.Cy += mdy;
                node.Cz += mdz;
                moved = true;
            }
        }

        if (!moved) return false;
        InvalidateViews();
        return true;
    }

    public bool RotateSelectedYaw(double angleRadians, bool includeConnected) =>
        RotateSelected(VabAxis.Y, angleRadians, includeConnected);

    /// <summary>
    /// 绕选中部件**自身中心**旋转（真正改变姿态，部件会倾斜而不是一直正着）：
    /// <paramref name="includeConnected" /> = true 时子树一起刚性绕该中心转（子件位置 + 姿态都跟着）；
    /// false 时只转选中部件本身。
    /// 对称组按共轭 <c>R_y(δ)·旋转·R_y(−δ)</c> 各自绕自己的中心转（δ 为该副本绕对称轴的方位角），
    /// 对称中心始终留在对称轴上。旋转后任何部件超出房间则整组不生效。
    /// </summary>
    public bool RotateSelected(VabAxis axis, double angleRadians, bool includeConnected)
    {
        int selected = SelectedPart;
        if (selected < 0 || Math.Abs(angleRadians) < 1e-9) return false;

        IReadOnlyList<int> roots = GetSymmetryGroup(selected);
        bool symmetric = roots.Count > 1;
        (double axisX, double axisZ) = SymmetryCenter;
        double theta0 = symmetric ? AxisAngleOf(_parts[selected], axisX, axisZ) : 0.0;

        // 世界轴旋转：X/Z 用右手正向；Y 取 −Y 使正角度与轴环拖拽（+X 转向 +Z）同向。
        Double3 worldAxis = axis switch
        {
            VabAxis.X => Double3.UnitX,
            VabAxis.Y => -Double3.UnitY,
            _ => Double3.UnitZ,
        };
        Quat baseRotation = Quat.FromAxisAngle(worldAxis, angleRadians);

        var seen = new HashSet<int>();
        var updates = new List<(int Index, double X, double Y, double Z, Quat Orientation)>();
        foreach (int root in roots)
        {
            Node rootNode = _parts[root];
            double deltaAngle = symmetric ? AxisAngleOf(rootNode, axisX, axisZ) - theta0 : 0.0;
            Quat yaw = YawQuat(deltaAngle);
            Quat memberRotation = (yaw * baseRotation * yaw.Conjugate).Normalized;

            List<int> indices = includeConnected ? CollectSubtree(root) : new List<int> { root };
            // 旋转支点：头锥=底面中心、发动机=顶面中心，其余=部件中心（随姿态旋转）。
            PartDefinition rootDefinition = RequireDefinition(rootNode.PartId);
            Quat rootOrientation = rootNode.Orientation.LengthSquared > 1e-12 ? rootNode.Orientation.Normalized : Quat.Identity;
            Double3 pivotWorld = new Double3(rootNode.Cx, rootNode.Cy, rootNode.Cz)
                + rootOrientation.Rotate(RotationPivotLocal(rootDefinition));
            double pivotX = pivotWorld.X;
            double pivotY = pivotWorld.Y;
            double pivotZ = pivotWorld.Z;

            foreach (int index in indices)
            {
                if (!seen.Add(index)) continue;
                Node node = _parts[index];
                Double3 offset = new(node.Cx - pivotX, node.Cy - pivotY, node.Cz - pivotZ);
                Double3 rotatedOffset = memberRotation.Rotate(offset);
                double nx = pivotX + rotatedOffset.X;
                double ny = pivotY + rotatedOffset.Y;
                double nz = pivotZ + rotatedOffset.Z;
                Quat newOrientation = (memberRotation * node.Orientation).Normalized;

                PartDefinition definition = RequireDefinition(node.PartId);
                double radius = node.Radius(definition);
                if (!OrientedFits(nx, ny, nz, definition, radius, newOrientation))
                    return false;
                updates.Add((index, nx, ny, nz, newOrientation));
            }
        }

        foreach ((int index, double x, double y, double z, Quat orientation) in updates)
        {
            Node node = _parts[index];
            node.Cx = x;
            node.Cy = y;
            node.Cz = z;
            node.Orientation = orientation;
        }

        InvalidateViews();
        return true;
    }

    /// <summary>某部件相对对称轴的方位角（在轴线上视为 0）。</summary>
    private static double AxisAngleOf(Node node, double axisX, double axisZ)
    {
        double dx = node.Cx - axisX;
        double dz = node.Cz - axisZ;
        return (dx * dx) + (dz * dz) < 1e-12 ? 0.0 : Math.Atan2(dz, dx);
    }

    /// <summary>绕竖轴转 angle（+X 转向 +Z，与对称复制/轴环拖拽同向）的四元数。</summary>
    private static Quat YawQuat(double angle) => Quat.FromAxisAngle(Double3.UnitY, -angle);

    /// <summary>倾斜圆柱在房间轴向上的保守半尺寸（AABB 近似，用于边界检查）。</summary>
    private static (double Ex, double Ey, double Ez) HalfExtents(PartDefinition definition, double radius,
        Quat orientation)
    {
        Quat q = orientation.LengthSquared > 1e-12 ? orientation : Quat.Identity;
        Double3 up = q.Rotate(Double3.UnitY);
        double h = definition.Length * 0.5;
        double sx = Math.Sqrt(Math.Max(0.0, 1.0 - (up.X * up.X)));
        double sy = Math.Sqrt(Math.Max(0.0, 1.0 - (up.Y * up.Y)));
        double sz = Math.Sqrt(Math.Max(0.0, 1.0 - (up.Z * up.Z)));
        return (Math.Abs(up.X) * h + (radius * sx), Math.Abs(up.Y) * h + (radius * sy),
            Math.Abs(up.Z) * h + (radius * sz));
    }

    private static bool OrientedFits(double cx, double cy, double cz, PartDefinition definition, double radius,
        Quat orientation)
    {
        (double ex, double ey, double ez) = HalfExtents(definition, radius, orientation);
        double margin = VabRoom.WallMargin;
        return Math.Abs(cx) + ex <= VabRoom.HalfWidth - margin
            && Math.Abs(cz) + ez <= VabRoom.HalfDepth - margin
            && cy - ey >= margin
            && cy + ey <= VabRoom.Height - margin;
    }

    /// <summary>沿单轴位移的边界缩放上限：当前位置 + t*delta 保持在 [min,max] 内的最大 t（≥0）。</summary>
    private static double AxisMoveLimit(double position, double delta, double min, double max)
    {
        if (delta > 1e-12) return Math.Max(0.0, (max - position) / delta);
        if (delta < -1e-12) return Math.Max(0.0, (min - position) / delta);
        return double.PositiveInfinity;
    }

    private List<int> CollectSubtree(int rootIndex)
    {
        var result = new List<int> { rootIndex };
        for (int cursor = 0; cursor < result.Count; cursor++)
        {
            int parent = result[cursor];
            for (int i = 0; i < _parts.Count; i++)
            {
                if (_parts[i].Parent == parent && !result.Contains(i))
                    result.Add(i);
            }
        }

        return result;
    }

    /// <summary>直接在房间某点放一个根部件（钳进可用范围）。用于空场景首件、调试与测试。</summary>
    public VabPartPlacement PlaceAt(string partId, double x, double baseY, double z)
    {
        PartDefinition definition = RequireDefinition(partId);
        (x, baseY, z) = VabRoom.ClampPart(x, baseY, z, definition.Diameter * 0.5, definition.Length);
        var node = new Node
        {
            PartId = partId,
            Parent = -1,
            Attach = PartAttachKind.Root,
            Cx = x,
            Cy = baseY + (definition.Length * 0.5),
            Cz = z,
        };
        _parts.Add(node);
        InitializeStageForNewNode(node);
        InvalidateViews();
        return ToPlacement(node, _parts.Count - 1);
    }

    /// <summary>把一个单件直接接到已放部件的堆叠节点上（演示 / 测试用）；节点被占或出界时抛异常。</summary>
    public VabPartPlacement PlaceAttached(string partId, int targetIndex, bool onTop)
    {
        PartDefinition definition = RequireDefinition(partId);
        if (targetIndex < 0 || targetIndex >= _parts.Count)
            throw new ArgumentOutOfRangeException(nameof(targetIndex));

        VabNodeSide preferred = onTop ? VabNodeSide.Top : VabNodeSide.Bottom;
        VabNodeSide fallback = preferred == VabNodeSide.Top ? VabNodeSide.Bottom : VabNodeSide.Top;
        foreach (VabNodeSide targetSide in new[] { preferred, fallback })
        {
            if (!TryComputeStackSingle(definition, targetIndex, targetSide,
                    out double cx, out double cy, out double cz, out Quat rotation))
            {
                continue;
            }

            var node = new Node
            {
                PartId = partId,
                Parent = targetIndex,
                Attach = targetSide == VabNodeSide.Top ? PartAttachKind.StackTop : PartAttachKind.StackBottom,
                Cx = cx,
                Cy = cy,
                Cz = cz,
                Orientation = rotation,
            };
            _parts.Add(node);
            InitializeStageForNewNode(node);
            InvalidateViews();
            return ToPlacement(node, _parts.Count - 1);
        }

        throw new InvalidOperationException(
            $"部件 {partId} 无法接到索引 {targetIndex} 的节点上（节点已占用或会超出房间）。");
    }

    /// <summary>让新放的部件接入当前显式分级（已有手动分级时放进最后一级；否则保持自动推导）。</summary>
    private void InitializeStageForNewNode(Node node)
    {
        PartDefinition definition = RequireDefinition(node.PartId);
        if (!StageRules.IsStageable(definition)) return;

        int maxStage = -1;
        foreach (Node other in _parts)
        {
            if (ReferenceEquals(other, node)) continue;
            if (!StageRules.IsStageable(RequireDefinition(other.PartId))) continue;
            if (other.Stage > maxStage) maxStage = other.Stage;
        }

        if (maxStage >= 0)
            node.Stage = maxStage;
    }

    private StagePartRef[] BuildStageRefs()
    {
        var refs = new StagePartRef[_parts.Count];
        for (int i = 0; i < _parts.Count; i++)
        {
            Node node = _parts[i];
            refs[i] = new StagePartRef(RequireDefinition(node.PartId), node.Parent, node.Stage);
        }

        return refs;
    }

    /// <summary>把推导出的级号写进所有部件（首次手动调整前调用一次，之后显式值保持不变）。</summary>
    private void MaterializeStaging()
    {
        int[] stages = StageRules.DeriveStages(BuildStageRefs());
        for (int i = 0; i < _parts.Count; i++)
            _parts[i].Stage = stages[i];
    }

    /// <summary>
    /// 当前分级视图（按触发顺序 0..k-1；每个级组列出该级里的发动机启动/分离环启动动作）。
    /// 只读派生，不改写节点的显式分级。
    /// </summary>
    public IReadOnlyList<VabStageGroup> GetStageGroups()
    {
        var groups = new List<VabStageGroup>();
        if (_parts.Count == 0) return groups;

        int[] stages = StageRules.DeriveStages(BuildStageRefs());
        int maxStage = -1;
        for (int i = 0; i < stages.Length; i++)
            if (stages[i] > maxStage) maxStage = stages[i];

        for (int s = 0; s <= maxStage; s++)
            groups.Add(new VabStageGroup(s));

        for (int i = 0; i < _parts.Count; i++)
        {
            int stage = stages[i];
            if (stage < 0) continue;
            PartDefinition definition = RequireDefinition(_parts[i].PartId);
            VabStageGroup group = groups[stage];
            if (StageRules.HasEngine(definition))
                group.Actions.Add(new VabStageAction(i, _parts[i].PartId, definition.DisplayName, StageActionKind.Engine));
            if (StageRules.HasDecoupler(definition))
                group.Actions.Add(new VabStageAction(i, _parts[i].PartId, definition.DisplayName, StageActionKind.Decoupler));
        }

        return groups;
    }

    /// <summary>
    /// 把某个动作部件移到相邻级：<paramref name="direction" /> = +1 推后触发（界面向上），
    /// -1 提前触发（界面向下）。首次调整会把当前自动分级物化成显式级号；空出来的级自动删除并重排。
    /// </summary>
    public bool MovePartStage(int partIndex, int direction)
    {
        if (direction != 1 && direction != -1) return false;
        if (partIndex < 0 || partIndex >= _parts.Count) return false;
        if (!StageRules.IsStageable(RequireDefinition(_parts[partIndex].PartId))) return false;

        MaterializeStaging();

        int maxStage = -1;
        for (int i = 0; i < _parts.Count; i++)
            if (_parts[i].Stage > maxStage) maxStage = _parts[i].Stage;
        if (maxStage < 0) return false;

        var groups = new List<List<int>>(maxStage + 2);
        for (int s = 0; s <= maxStage; s++)
            groups.Add(new List<int>());
        for (int i = 0; i < _parts.Count; i++)
        {
            if (_parts[i].Stage >= 0)
                groups[_parts[i].Stage].Add(i);
        }

        int from = _parts[partIndex].Stage;
        if (from < 0) return false;
        int to = from + direction;
        if (to < 0) return false; // 已经是最先触发的级

        if (to >= groups.Count)
            groups.Add(new List<int>());
        // 对称组同步：同一组里处在同一级的动作件一起移动。
        IReadOnlyList<int> moving = GetSymmetryGroup(partIndex);
        var movingSet = new HashSet<int>();
        foreach (int index in moving)
        {
            if (_parts[index].Stage == from)
                movingSet.Add(index);
        }

        if (movingSet.Count == 0) movingSet.Add(partIndex);
        groups[from].RemoveAll(i => movingSet.Contains(i));
        foreach (int index in movingSet)
            groups[to].Add(index);

        // 空级删除（保持相对顺序），然后把级号重排成连续 0..k-1。
        groups.RemoveAll(g => g.Count == 0);
        for (int s = 0; s < groups.Count; s++)
        {
            foreach (int index in groups[s])
                _parts[index].Stage = s;
        }

        InvalidateViews();
        return true;
    }

    /// <summary>射线拾取已放部件（竖直圆柱近似）；返回最近命中的部件下标与命中点高度（兼容旧接口）。</summary>
    public bool Raycast(Double3 origin, Double3 direction, out int index, out double hitY)
    {
        if (RaycastDetailed(origin, direction, out VabRayHit hit))
        {
            index = hit.Index;
            hitY = hit.Y;
            return true;
        }

        index = -1;
        hitY = 0.0;
        return false;
    }

    /// <summary>射线拾取已放部件，同时给出命中点与表面区域（侧壁 / 顶盖 / 底盖）。</summary>
    public bool RaycastDetailed(Double3 origin, Double3 direction, out VabRayHit hit)
    {
        hit = default;
        bool found = false;
        double bestT = double.PositiveInfinity;

        for (int i = 0; i < _parts.Count; i++)
        {
            Node node = _parts[i];
            PartDefinition definition = RequireDefinition(node.PartId);
            double radius = Math.Max(definition.Diameter, definition.TopDiameter) * 0.5;
            var center = new Double3(node.Cx, node.Cy, node.Cz);
            Quat rotation = node.Orientation.LengthSquared > 1e-12 ? node.Orientation : Quat.Identity;
            Quat inverse = rotation.Conjugate;
            // 把射线转进部件局部系（部件轴 = 局部 +Y、中心在原点）再与竖直圆柱求交，倾斜部件也能点中。
            Double3 localOrigin = inverse.Rotate(origin - center);
            Double3 localDirection = inverse.Rotate(direction);
            if (!RayCylinder(localOrigin, localDirection, 0.0, -(definition.Length * 0.5), 0.0,
                    radius, definition.Length, out double t, out double lx, out double ly, out double lz,
                    out VabHitRegion region) || t >= bestT)
            {
                continue;
            }

            Double3 worldHit = center + rotation.Rotate(new Double3(lx, ly, lz));
            bestT = t;
            found = true;
            hit = new VabRayHit(i, worldHit.X, worldHit.Y, worldHit.Z, region, t);
        }

        return found;
    }

    /// <summary>
    /// 当前场景会自动生成的级间段罩（"正下方紧贴分离环的发动机"外面套的空心圆柱），
    /// 给 VAB 渲染预览用；与 <see cref="VesselAssembly.FromLayout" /> 的生成规则同源（<see cref="InterstageRules" />）。
    /// </summary>
    public IReadOnlyList<VabInterstagePlacement> GetInterstages()
    {
        if (_parts.Count == 0) return Array.Empty<VabInterstagePlacement>();

        var inputs = new List<InterstagePartInput>(_parts.Count);
        foreach (Node node in _parts)
            inputs.Add(new InterstagePartInput(RequireDefinition(node.PartId), node.Parent, node.Cx, node.Cy, node.Cz));

        List<InterstageSpec> specs = InterstageRules.Compute(inputs);
        if (specs.Count == 0) return Array.Empty<VabInterstagePlacement>();

        var result = new List<VabInterstagePlacement>(specs.Count);
        foreach (InterstageSpec spec in specs)
            result.Add(new VabInterstagePlacement(spec.OffsetX, spec.BaseY, spec.OffsetZ, spec.Length, spec.OuterRadius, spec.InnerRadius));
        return result;
    }

    /// <summary>
    /// 把当前场景导出成布局项（相对主装配体根部件中心；顺序与原列表一致）。
    /// 自由放在边上、没连到主装配体的临时件不进入导出（它们只是车间里的临时摆放）。
    /// </summary>
    public List<CraftPart> ExportLayout()
    {
        var layout = new List<CraftPart>(_parts.Count);
        if (_parts.Count == 0) return layout;

        int rootIndex = MainRootIndex();
        var included = new HashSet<int>(CollectSubtree(rootIndex));
        var oldToNew = new Dictionary<int, int>(included.Count);
        for (int i = 0; i < _parts.Count; i++)
            if (included.Contains(i))
                oldToNew[i] = oldToNew.Count;
        Node root = _parts[rootIndex];

        for (int i = 0; i < _parts.Count; i++)
        {
            if (!included.Contains(i)) continue;
            Node node = _parts[i];
            int parent = node.Parent >= 0 && oldToNew.TryGetValue(node.Parent, out int mappedParent)
                ? mappedParent
                : -1;
            IReadOnlyList<ResourceAmount>? resources = null;
            if (node.ResourceLoads is { } loads)
            {
                IReadOnlyList<ResourceAmount> capacities = ResourceCatalog.CapacitiesOf(RequireDefinition(node.PartId));
                var list = new List<ResourceAmount>(capacities.Count);
                foreach (ResourceAmount capacity in capacities)
                {
                    double amount = Math.Clamp(loads[(int)capacity.Type], 0.0, capacity.Mass);
                    list.Add(new ResourceAmount(capacity.Type, amount));
                }

                if (list.Count > 0) resources = list;
            }

            layout.Add(new CraftPart(
                node.PartId,
                parent,
                parent < 0 ? PartAttachKind.Root : node.Attach,
                node.Cx - root.Cx,
                node.Cy - root.Cy,
                node.Cz - root.Cz,
                node.Stage,
                resources,
                node.Orientation,
                node.SymmetryCount > 1 ? node.SymmetryGroup : 0,
                node.SymmetryCount > 1 ? node.SymmetryIndex : 0,
                node.SymmetryCount > 1 ? node.SymmetryCount : 1));
        }

        return layout;
    }

    /// <summary>从布局项恢复 VAB 场景：根部件重新放在房间半空，其余部件按相对偏移摆好。</summary>
    public static VabCraft FromLayout(IReadOnlyList<CraftPart> layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var craft = new VabCraft();
        if (layout.Count == 0) return craft;

        int rootIndex = -1;
        for (int i = 0; i < layout.Count; i++)
        {
            CraftPart entry = layout[i];
            if (entry.Parent >= layout.Count || entry.Parent == i)
                throw new ArgumentException($"布局项 {i} 的父下标 {entry.Parent} 非法。", nameof(layout));
            if (entry.Parent < 0)
            {
                if (rootIndex >= 0) throw new ArgumentException("布局只能有一个根部件。", nameof(layout));
                rootIndex = i;
            }
        }

        if (rootIndex < 0) throw new ArgumentException("布局缺少根部件。", nameof(layout));

        double rootCx = 0.0;
        double rootCy = VabRoom.Height * 0.5;
        double rootCz = 0.0;
        bool hasExplicitSymmetry = false;
        int maxGroupId = 0;

        for (int i = 0; i < layout.Count; i++)
        {
            CraftPart entry = layout[i];
            PartDefinition definition = RequireDefinition(entry.PartId);
            double[]? loads = null;
            IReadOnlyList<ResourceAmount> capacities = ResourceCatalog.CapacitiesOf(definition);
            if (entry.Resources is { Count: > 0 } resources && capacities.Count > 0)
            {
                loads = FullLoads(capacities);
                foreach (ResourceAmount entryResource in resources)
                {
                    double capacity = FindCapacity(capacities, entryResource.Type);
                    if (capacity > 0.0)
                        loads[(int)entryResource.Type] = Math.Clamp(entryResource.Mass, 0.0, capacity);
                }
            }

            var node = new Node
            {
                PartId = entry.PartId,
                Parent = entry.Parent,
                Attach = entry.Parent < 0 ? PartAttachKind.Root : entry.Attach,
                Cx = rootCx + entry.X,
                Cy = rootCy + entry.Y,
                Cz = rootCz + entry.Z,
                Stage = entry.Stage,
                ResourceLoads = loads,
                Orientation = entry.Rotation.LengthSquared > 1e-12 ? entry.Rotation.Normalized : Quat.Identity,
            };
            if (entry.IsSymmetryMember && entry.SymmetryIndex >= 0 && entry.SymmetryIndex < entry.SymmetryCount)
            {
                node.SymmetryGroup = entry.SymmetryGroup;
                node.SymmetryIndex = entry.SymmetryIndex;
                node.SymmetryCount = entry.SymmetryCount;
                hasExplicitSymmetry = true;
                maxGroupId = Math.Max(maxGroupId, entry.SymmetryGroup);
            }
            if (node.ResourceLoads is not null)
                NormalizeLoads(node, capacities);
            craft._parts.Add(node);
        }

        if (hasExplicitSymmetry)
            craft._nextSymmetryGroup = maxGroupId + 1;
        else
            craft._nextSymmetryGroup = InferLegacySymmetryGroups(craft._parts);

        return craft;
    }

    /// <summary>
    /// 旧版 craft 文件没有对称组字段（那时保存/载入会丢分组，再平移/旋转就只动一份、看起来像"重影"）：
    /// 载入时按几何重建——同 PartId、同连接方式、同一高度、到根轴等半径、角度均匀分布的一组部件视为对称组；
    /// 它们要么挂在同一个父件上（同父环），要么父件本身同属一个对称组（镜像子件环）。
    /// 只在布局里完全没有对称组信息时调用；返回下一个可用的组号。
    /// </summary>
    private static int InferLegacySymmetryGroups(List<Node> nodes)
    {
        int nextGroup = 1;
        Node? root = nodes.Find(n => n.Parent < 0);
        if (root is null || nodes.Count < 3) return nextGroup;

        double axisX = root.Cx;
        double axisZ = root.Cz;
        var buckets = new Dictionary<(string PartId, PartAttachKind Attach, double Y, double Radius), List<int>>();
        for (int i = 0; i < nodes.Count; i++)
        {
            Node node = nodes[i];
            if (node.Parent < 0) continue;
            double dx = node.Cx - axisX;
            double dz = node.Cz - axisZ;
            double radius = Math.Sqrt((dx * dx) + (dz * dz));
            if (radius < 0.05) continue; // 轴线上的部件不是对称环
            var key = (node.PartId, node.Attach, Math.Round(node.Cy, 2), Math.Round(radius, 2));
            if (!buckets.TryGetValue(key, out List<int>? list))
                buckets[key] = list = new List<int>();
            list.Add(i);
        }

        // 镜像子件环依赖父件环先分组：反复扫描，直到没有新组产生。
        bool assignedAny = true;
        while (assignedAny)
        {
            assignedAny = false;
            foreach (List<int> members in buckets.Values)
            {
                if (members.Count < 2) continue;
                if (members.Exists(index => nodes[index].SymmetryGroup != 0)) continue;

                // 父件一致性：同一个父件，或者父件们同属一个已识别对称组。
                int commonParent = nodes[members[0]].Parent;
                bool sameParent = true;
                int parentGroup = -1;
                foreach (int index in members)
                {
                    Node node = nodes[index];
                    if (node.Parent != commonParent) sameParent = false;
                    if (node.Parent < 0 || node.Parent >= nodes.Count) { sameParent = false; continue; }
                    int group = nodes[node.Parent].SymmetryGroup;
                    if (parentGroup < 0) parentGroup = group;
                    else if (parentGroup != group) parentGroup = -2;
                }

                if (!sameParent && parentGroup <= 0) continue;

                // 按绕根轴的方位角排序，检查角间隔均匀（2π/N）。
                int count = members.Count;
                var angled = new List<(double Angle, int Index)>(count);
                foreach (int index in members)
                {
                    Node node = nodes[index];
                    double angle = Math.Atan2(node.Cz - axisZ, node.Cx - axisX);
                    angled.Add((angle, index));
                }

                angled.Sort((a, b) => a.Angle.CompareTo(b.Angle));
                double idealGap = (2.0 * Math.PI) / count;
                bool uniform = true;
                for (int i = 0; i < count; i++)
                {
                    double current = angled[i].Angle;
                    double next = i + 1 < count ? angled[(i + 1) % count].Angle : angled[0].Angle + (2.0 * Math.PI);
                    if (Math.Abs((next - current) - idealGap) > 0.05)
                    {
                        uniform = false;
                        break;
                    }
                }

                if (!uniform) continue;

                int groupId = nextGroup++;
                for (int i = 0; i < count; i++)
                {
                    Node node = nodes[angled[i].Index];
                    node.SymmetryGroup = groupId;
                    node.SymmetryIndex = i;
                    node.SymmetryCount = count;
                }

                assignedAny = true;
            }
        }

        return nextGroup;
    }

    /// <summary>把场景保存成 craft 文件（cfg 文本格式，见 <see cref="VesselCraftFile" />）。</summary>
    public void SaveCraft(string path, string name = "Tulsat-1")
    {
        if (_parts.Count == 0)
            throw new InvalidOperationException("场景里没有部件，无法保存。");
        if (IsCarrying)
            throw new InvalidOperationException("携带中的部件尚未放置，不能保存（先确认或取消携带）。");

        VesselCraftFile.Save(path, name, ExportLayout());
    }

    /// <summary>从 craft 文件读入 VAB 场景（替换当前内容）。</summary>
    public void LoadCraft(string path)
    {
        (_, List<CraftPart> layout) = VesselCraftFile.Load(path);
        VabCraft loaded = FromLayout(layout);
        _parts.Clear();
        _parts.AddRange(loaded._parts);
        _nextSymmetryGroup = loaded._nextSymmetryGroup;
        ClearCarry();
        _selectedPart = -1;
        InvalidateViews();
    }

    public void Clear()
    {
        _parts.Clear();
        ClearCarry();
        _selectedPart = -1;
        InvalidateViews();
    }

    // ── 吸附计算 ─────────────────────────────────────────────

    private bool TrySnapCarryToHit(VabRayHit hit)
    {
        Node target = _parts[hit.Index];
        PartDefinition targetDefinition = RequireDefinition(target.PartId);

        if (hit.Region == VabHitRegion.TopCap)
        {
            if (!HasNode(targetDefinition, VabNodeSide.Top)) return false;
            return TryStackWithFallback(hit.Index, preferAbove: true);
        }
        if (hit.Region == VabHitRegion.BottomCap)
        {
            if (!HasNode(targetDefinition, VabNodeSide.Bottom)) return false;
            return TryStackWithFallback(hit.Index, preferAbove: false);
        }

        Quat targetInverse = target.Orientation.Conjugate;
        Double3 localHit = targetInverse.Rotate(
            new Double3(hit.X, hit.Y, hit.Z) - new Double3(target.Cx, target.Cy, target.Cz));
        double u = (localHit.Y / Math.Max(targetDefinition.Length, 1e-9)) + 0.5;
        if (u >= 0.72)
        {
            if (HasNode(targetDefinition, VabNodeSide.Top)
                && TrySnapToNode(hit.Index, VabNodeSide.Top, allowFallback: true))
            {
                return true;
            }
        }
        else if (u <= 0.28)
        {
            if (HasNode(targetDefinition, VabNodeSide.Bottom)
                && TrySnapToNode(hit.Index, VabNodeSide.Bottom, allowFallback: true))
            {
                return true;
            }
        }

        return TrySurfaceSnap(hit);
    }

    /// <summary>射线是否悬在某个空闲节点附近；是则直接吸到最近的节点上。</summary>
    private bool TrySnapToNodeNearRay(Double3 origin, Double3 direction)
    {
        if (_carryNodes is not { Count: > 0 }) return false;
        double dirLen2 = direction.LengthSquared;
        if (dirLen2 < 1e-12) return false;

        int bestPart = -1;
        VabNodeSide bestTargetSide = VabNodeSide.Bottom;
        VabNodeSide bestChildSide = VabNodeSide.Bottom;
        double bestDist = double.PositiveInfinity;
        double bestCx = 0.0, bestCy = 0.0, bestCz = 0.0;
        Quat bestRotation = Quat.Identity;

        for (int i = 0; i < _parts.Count; i++)
        {
            Node node = _parts[i];
            PartDefinition definition = RequireDefinition(node.PartId);
            for (int st = 0; st < 2; st++)
            {
                var side = (VabNodeSide)st;
                if (!HasNode(definition, side) || IsNodeOccupied(i, side)) continue;
                (Double3 pos, _) = WorldNode(node, definition, side);
                Double3 rel = pos - origin;
                double t = Double3.Dot(rel, direction) / dirLen2;
                if (t <= 0.0) continue;
                double dist = (rel - (direction * t)).Length;
                if (dist > NodeSnapRayRadius || dist >= bestDist) continue;
                if (!TryComputeNodeSnap(i, side, out double cx, out double cy, out double cz,
                        out Quat rotation, out VabNodeSide childSide))
                {
                    continue;
                }

                bestDist = dist;
                bestPart = i;
                bestTargetSide = side;
                bestChildSide = childSide;
                bestCx = cx;
                bestCy = cy;
                bestCz = cz;
                bestRotation = rotation;
            }
        }

        if (bestPart < 0) return false;
        ApplySnap(bestPart, bestTargetSide, bestCx, bestCy, bestCz, bestRotation, bestChildSide);
        return true;
    }

    private bool TrySnapToNode(int targetIndex, VabNodeSide side, bool allowFallback)
    {
        if (TryComputeNodeSnap(targetIndex, side, out double cx, out double cy, out double cz,
                out Quat rotation, out VabNodeSide childSide))
        {
            ApplySnap(targetIndex, side, cx, cy, cz, rotation, childSide);
            return true;
        }

        if (!allowFallback) return false;
        VabNodeSide other = side == VabNodeSide.Top ? VabNodeSide.Bottom : VabNodeSide.Top;
        if (TryComputeNodeSnap(targetIndex, other, out cx, out cy, out cz, out rotation, out childSide))
        {
            ApplySnap(targetIndex, other, cx, cy, cz, rotation, childSide);
            return true;
        }

        return false;
    }

    private bool TryStackWithFallback(int targetIndex, bool preferAbove)
    {
        VabNodeSide preferred = preferAbove ? VabNodeSide.Top : VabNodeSide.Bottom;
        if (TrySnapToNode(targetIndex, preferred, allowFallback: true)) return true;
        ClearCarrySnap();
        return false;
    }

    private void ApplySnap(int targetIndex, VabNodeSide targetSide, double cx, double cy, double cz,
        Quat rotation, VabNodeSide childSide)
    {
        _carryCenterX = cx;
        _carryCenterY = cy;
        _carryCenterZ = cz;
        _carryRotation = rotation.LengthSquared > 1e-12 ? rotation.Normalized : Quat.Identity;
        _carryAttachParent = targetIndex;
        _carryAttachKind = targetSide == VabNodeSide.Top ? PartAttachKind.StackTop : PartAttachKind.StackBottom;
        _carrySnapTargetTop = targetSide == VabNodeSide.Top;
        _carrySnapChildTop = childSide == VabNodeSide.Top;
        _carrySnapped = true;
        _carryView = null;
    }

    private void ApplySurfaceSnap(int targetIndex, double cx, double cy, double cz, Quat rotation)
    {
        _carryCenterX = cx;
        _carryCenterY = cy;
        _carryCenterZ = cz;
        _carryRotation = rotation.LengthSquared > 1e-12 ? rotation.Normalized : Quat.Identity;
        _carryAttachParent = targetIndex;
        _carryAttachKind = PartAttachKind.Surface;
        _carrySnapTargetTop = false;
        _carrySnapChildTop = false;
        _carrySnapped = true;
        _carryView = null;
    }

    private void ClearCarrySnap()
    {
        _carrySnapped = false;
        _carryAttachParent = -1;
        _carryAttachKind = PartAttachKind.Root;
        _carryRotation = Quat.Identity;
        _carrySnapTargetTop = false;
        _carrySnapChildTop = false;
        _carryView = null;
    }

    /// <summary>
    /// 计算把携带子树根节点的某一端接到目标部件某个节点上的位姿：
    /// 节点法线必须与目标节点反向（夹角 ≤ 45°），携带件整体绕根中心旋转对齐（顺着目标倾斜）。
    /// </summary>
    private bool TryComputeNodeSnap(int targetIndex, VabNodeSide targetSide,
        out double cx, out double cy, out double cz, out Quat rotation, out VabNodeSide childSide)
    {
        cx = cy = cz = 0.0;
        rotation = Quat.Identity;
        childSide = VabNodeSide.Bottom;
        if (_carryNodes is not { Count: > 0 } nodes) return false;
        if (targetIndex < 0 || targetIndex >= _parts.Count) return false;
        Node target = _parts[targetIndex];
        PartDefinition targetDefinition = RequireDefinition(target.PartId);
        if (!HasNode(targetDefinition, targetSide)) return false;
        if (IsNodeOccupied(targetIndex, targetSide)) return false;
        (Double3 nodePosition, Double3 targetNormal) = WorldNode(target, targetDefinition, targetSide);

        Node carriedRoot = nodes[0];
        PartDefinition rootDefinition = RequireDefinition(carriedRoot.PartId);
        Quat rootOrientation = carriedRoot.Orientation.LengthSquared > 1e-12
            ? carriedRoot.Orientation.Normalized
            : Quat.Identity;
        Double3 desiredNormal = -targetNormal;
        double limit = MaxNodeAttachAngleDegrees * Math.PI / 180.0;

        bool found = false;
        double bestAngle = double.PositiveInfinity;
        Quat bestRotation = Quat.Identity;
        VabNodeSide bestSide = VabNodeSide.Bottom;
        for (int st = 0; st < 2; st++)
        {
            var side = (VabNodeSide)st;
            if (!HasNode(rootDefinition, side)) continue;
            Double3 nodeNormal = rootOrientation.Rotate(NodeLocalNormal(side));
            double dot = Math.Clamp(Double3.Dot(nodeNormal, desiredNormal), -1.0, 1.0);
            double angle = Math.Acos(dot);
            if (angle > limit + 1e-6) continue;
            if (angle < bestAngle - 1e-9
                || (Math.Abs(angle - bestAngle) <= 1e-9 && side == VabNodeSide.Bottom && bestSide != VabNodeSide.Bottom))
            {
                bestAngle = angle;
                // 对齐节点法线（target 节点外法线的反向 = 携带件节点外法线）
                bestRotation = Quat.FromToRotation(nodeNormal, desiredNormal);
                bestSide = side;
                found = true;
            }
        }

        if (!found) return false;

        Quat newOrientation = (bestRotation * rootOrientation).Normalized;
        Double3 childNodeOffset = newOrientation.Rotate(NodeLocalOffset(rootDefinition, bestSide));
        Double3 rootCenter = nodePosition - childNodeOffset;
        if (!CarryFitsAt(rootCenter.X, rootCenter.Y, rootCenter.Z, bestRotation))
            return false;

        cx = rootCenter.X;
        cy = rootCenter.Y;
        cz = rootCenter.Z;
        rotation = bestRotation;
        childSide = bestSide;
        return true;
    }

    /// <summary>单件（新部件，竖直姿态）接到目标节点：供调试/构建测试直接放件。</summary>
    private bool TryComputeStackSingle(PartDefinition definition, int targetIndex, VabNodeSide targetSide,
        out double cx, out double cy, out double cz, out Quat rotation)
    {
        cx = cy = cz = 0.0;
        rotation = Quat.Identity;
        Node target = _parts[targetIndex];
        PartDefinition targetDefinition = RequireDefinition(target.PartId);
        if (!HasNode(targetDefinition, targetSide)) return false;
        if (IsNodeOccupied(targetIndex, targetSide)) return false;

        (Double3 nodePosition, Double3 targetNormal) = WorldNode(target, targetDefinition, targetSide);
        Double3 desiredNormal = -targetNormal;
        double limit = MaxNodeAttachAngleDegrees * Math.PI / 180.0;

        bool found = false;
        double bestAngle = double.PositiveInfinity;
        Quat bestRotation = Quat.Identity;
        VabNodeSide bestSide = VabNodeSide.Bottom;
        for (int st = 0; st < 2; st++)
        {
            var side = (VabNodeSide)st;
            if (!HasNode(definition, side)) continue;
            Double3 nodeNormal = NodeLocalNormal(side);
            double dot = Math.Clamp(Double3.Dot(nodeNormal, desiredNormal), -1.0, 1.0);
            double angle = Math.Acos(dot);
            if (angle > limit + 1e-6) continue;
            if (angle < bestAngle - 1e-9
                || (Math.Abs(angle - bestAngle) <= 1e-9 && side == VabNodeSide.Bottom && bestSide != VabNodeSide.Bottom))
            {
                bestAngle = angle;
                bestRotation = Quat.FromToRotation(nodeNormal, desiredNormal);
                bestSide = side;
                found = true;
            }
        }

        if (!found) return false;

        Quat newOrientation = bestRotation;
        Double3 nodeOffset = newOrientation.Rotate(NodeLocalOffset(definition, bestSide));
        Double3 rootCenter = nodePosition - nodeOffset;
        double radius = Math.Max(definition.Diameter, definition.TopDiameter) * 0.5;
        if (!OrientedFits(rootCenter.X, rootCenter.Y, rootCenter.Z, definition, radius, newOrientation))
            return false;

        cx = rootCenter.X;
        cy = rootCenter.Y;
        cz = rootCenter.Z;
        rotation = newOrientation;
        return true;
    }

    private bool TrySurfaceSnap(VabRayHit hit)
    {
        if (_carryNodes is not { Count: > 0 } nodes) return false;

        Node target = _parts[hit.Index];
        PartDefinition targetDefinition = RequireDefinition(target.PartId);
        PartDefinition rootDefinition = RequireDefinition(nodes[0].PartId);

        double parentRadius = Math.Max(targetDefinition.Diameter, targetDefinition.TopDiameter) * 0.5;
        double childRadius = Math.Max(rootDefinition.Diameter, rootDefinition.TopDiameter) * 0.5;

        double dx = hit.X - target.Cx;
        double dz = hit.Z - target.Cz;
        double length = Math.Sqrt((dx * dx) + (dz * dz));
        if (length < 1e-9)
        {
            dx = 1.0;
            dz = 0.0;
        }
        else
        {
            dx /= length;
            dz /= length;
        }

        // 侧贴角度吸附：绕目标轴按步长取整（0 = 不限制；默认 15°）。
        if (_surfaceAngleSnapDegrees > 0.0)
        {
            double step = _surfaceAngleSnapDegrees * Math.PI / 180.0;
            double angle = Math.Atan2(dz, dx);
            angle = Math.Round(angle / step) * step;
            dx = Math.Cos(angle);
            dz = Math.Sin(angle);
        }

        double offset = parentRadius + childRadius + 0.02;
        double rootCenterX = target.Cx + (dx * offset);
        double rootCenterZ = target.Cz + (dz * offset);

        // 侧贴朝向：所有部件统一让**局部 -X 面贴着被贴件、局部 +X 朝外**（绕世界 Y 转到径向朝外），
        // 这样带杆件的一侧（如侧向分离器的支撑杆在 +X）始终朝外，贮箱等在每个方位贴上去都是同一面朝外。
        Node carriedRoot = nodes[0];
        Quat rootOrientation = carriedRoot.Orientation.LengthSquared > 1e-12
            ? carriedRoot.Orientation.Normalized
            : Quat.Identity;
        Double3 localOut = rootOrientation.Rotate(Double3.UnitX);
        double currentAngle = Math.Atan2(localOut.Z, localOut.X);
        double radialAngle = Math.Atan2(dz, dx);
        Quat surfaceRotation = YawQuat(radialAngle - currentAngle);

        (_, _, double minY, double maxY, _, _) = CarryLocalExtents(surfaceRotation);
        double margin = VabRoom.WallMargin;
        double cyMin = margin - minY;
        double cyMax = VabRoom.Height - margin - maxY;
        if (cyMin > cyMax) return false;

        double rootCenterY = Math.Clamp(hit.Y, cyMin, cyMax);
        if (!CarryFitsAt(rootCenterX, rootCenterY, rootCenterZ, surfaceRotation))
            return false;

        ApplySurfaceSnap(hit.Index, rootCenterX, rootCenterY, rootCenterZ, surfaceRotation);
        return true;
    }

    private static Double3 NodeLocalOffset(PartDefinition definition, VabNodeSide side) =>
        new(0.0, (side == VabNodeSide.Top ? 1.0 : -1.0) * definition.Length * 0.5, 0.0);

    private static Double3 NodeLocalNormal(VabNodeSide side) =>
        side == VabNodeSide.Top ? Double3.UnitY : -Double3.UnitY;

    /// <summary>已放部件的某个节点在世界坐标里的位置与外法线（按部件姿态旋转）。</summary>
    private static (Double3 Position, Double3 Normal) WorldNode(Node node, PartDefinition definition, VabNodeSide side)
    {
        Quat rotation = node.Orientation.LengthSquared > 1e-12 ? node.Orientation.Normalized : Quat.Identity;
        Double3 position = new Double3(node.Cx, node.Cy, node.Cz) + rotation.Rotate(NodeLocalOffset(definition, side));
        return (position, rotation.Rotate(NodeLocalNormal(side)));
    }

    /// <summary>携带根节点的世界位置与外法线（含吸附对齐旋转）。</summary>
    private (Double3 Position, Double3 Normal) WorldCarryRootNode(Node root, PartDefinition definition, VabNodeSide side)
    {
        Quat rootOrientation = root.Orientation.LengthSquared > 1e-12 ? root.Orientation.Normalized : Quat.Identity;
        Quat rotation = (_carryRotation * rootOrientation).Normalized;
        Double3 position = new Double3(_carryCenterX, _carryCenterY, _carryCenterZ)
            + rotation.Rotate(NodeLocalOffset(definition, side));
        return (position, rotation.Rotate(NodeLocalNormal(side)));
    }

    /// <summary>某部件的某个节点是否已被占用：父件连接占用一端、有子件挂在该端节点上也占用。</summary>
    private bool IsNodeOccupied(int partIndex, VabNodeSide side)
    {
        if (partIndex < 0 || partIndex >= _parts.Count) return true;
        if (!HasNode(RequireDefinition(_parts[partIndex].PartId), side)) return true;

        PartAttachKind childAttach = side == VabNodeSide.Top ? PartAttachKind.StackTop : PartAttachKind.StackBottom;
        for (int i = 0; i < _parts.Count; i++)
        {
            Node other = _parts[i];
            if (other.Parent == partIndex && other.Attach == childAttach)
                return true;
        }

        Node node = _parts[partIndex];
        if (node.Parent >= 0 && node.Parent < _parts.Count
            && (node.Attach == PartAttachKind.StackTop || node.Attach == PartAttachKind.StackBottom))
        {
            if (OwnConnectedNode(partIndex) == side) return true;
        }

        return false;
    }

    /// <summary>部件自身通过哪一端节点连接到父件（仅 Stack 连接；没有则返回 Bottom，调用前先看 Attach）。</summary>
    private VabNodeSide OwnConnectedNode(int partIndex)
    {
        Node node = _parts[partIndex];
        if (node.Parent < 0 || node.Parent >= _parts.Count
            || (node.Attach != PartAttachKind.StackTop && node.Attach != PartAttachKind.StackBottom))
        {
            return VabNodeSide.Bottom;
        }

        Node parent = _parts[node.Parent];
        PartDefinition parentDefinition = RequireDefinition(parent.PartId);
        VabNodeSide parentSide = node.Attach == PartAttachKind.StackTop ? VabNodeSide.Top : VabNodeSide.Bottom;
        (_, Double3 targetNormal) = WorldNode(parent, parentDefinition, parentSide);
        PartDefinition definition = RequireDefinition(node.PartId);
        (_, Double3 topNormal) = WorldNode(node, definition, VabNodeSide.Top);
        (_, Double3 bottomNormal) = WorldNode(node, definition, VabNodeSide.Bottom);
        return Double3.Dot(topNormal, -targetNormal) >= Double3.Dot(bottomNormal, -targetNormal)
            ? VabNodeSide.Top
            : VabNodeSide.Bottom;
    }

    /// <summary>携带子树按给定对齐旋转与根中心摆放时，是否每个部件都完整留在房间内。</summary>
    private bool CarryFitsAt(double cx, double cy, double cz, Quat rotation)
    {
        if (_carryNodes is not { Count: > 0 } nodes) return false;
        foreach (Node carried in nodes)
        {
            PartDefinition definition = RequireDefinition(carried.PartId);
            double radius = carried.Radius(definition);
            Double3 offset = rotation.Rotate(new Double3(carried.Cx, carried.Cy, carried.Cz));
            Quat orientation = (rotation * carried.Orientation).Normalized;
            if (!OrientedFits(cx + offset.X, cy + offset.Y, cz + offset.Z, definition, radius, orientation))
                return false;
        }

        return true;
    }

    /// <summary>携带子树按给定对齐旋转后的包围范围（相对根中心；含各部件倾斜后的 AABB 半尺寸）。</summary>
    private (double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ) CarryLocalExtents(Quat rotation)
    {
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;

        foreach (Node carried in _carryNodes!)
        {
            PartDefinition definition = RequireDefinition(carried.PartId);
            double radius = carried.Radius(definition);
            Quat orientation = (rotation * carried.Orientation).Normalized;
            Double3 offset = rotation.Rotate(new Double3(carried.Cx, carried.Cy, carried.Cz));
            (double ex, double ey, double ez) = HalfExtents(definition, radius, orientation);
            minX = Math.Min(minX, offset.X - ex);
            maxX = Math.Max(maxX, offset.X + ex);
            minY = Math.Min(minY, offset.Y - ey);
            maxY = Math.Max(maxY, offset.Y + ey);
            minZ = Math.Min(minZ, offset.Z - ez);
            maxZ = Math.Max(maxZ, offset.Z + ez);
        }

        return (minX, maxX, minY, maxY, minZ, maxZ);
    }

    private static double ClampIntoRange(double value, double min, double max) =>
        min > max ? 0.5 * (min + max) : Math.Clamp(value, min, max);

    private void StartCarrySingle(string partId, double cx, double cy, double cz)
    {
        _carryNodes = new List<Node>
        {
            new() { PartId = partId, Parent = -1, Attach = PartAttachKind.Root },
        };
        _carryOriginal = null;
        _carryCenterX = cx;
        _carryCenterY = cy;
        _carryCenterZ = cz;
        _carryAttachParent = -1;
        _carryAttachKind = PartAttachKind.Root;
        _carrySnapped = false;
        _carryRotation = Quat.Identity;
        _carrySnapTargetTop = false;
        _carrySnapChildTop = false;
        _carryView = null;
    }

    private void ClearCarry()
    {
        _carryNodes = null;
        _carryOriginal = null;
        _carryCenterX = 0.0;
        _carryCenterY = 0.0;
        _carryCenterZ = 0.0;
        _carryAttachParent = -1;
        _carryAttachKind = PartAttachKind.Root;
        _carrySnapped = false;
        _carrySymmetryCount = 1;
        _carryRotation = Quat.Identity;
        _carrySnapTargetTop = false;
        _carrySnapChildTop = false;
        _carryView = null;
    }

    private void InvalidateViews()
    {
        _partsView = null;
        _carryView = null;
    }

    private static double FindCapacity(IReadOnlyList<ResourceAmount> capacities, ResourceType type)
    {
        foreach (ResourceAmount entry in capacities)
            if (entry.Type == type)
                return entry.Mass;
        return 0.0;
    }

    private static List<Node> CloneList(List<Node> source)
    {
        var clone = new List<Node>(source.Count);
        foreach (Node node in source)
            clone.Add(node.Clone());
        return clone;
    }

    private VabPartPlacement ToPlacement(Node node, int index)
    {
        PartDefinition definition = RequireDefinition(node.PartId);
        return new VabPartPlacement(
            node.PartId,
            node.Cx,
            node.Cy - (definition.Length * 0.5),
            node.Cz,
            node.Parent,
            node.Parent < 0 ? PartAttachKind.Root : node.Attach,
            node.Orientation);
    }

    /// <summary>
    /// 构建对外展示的部件列表。<paramref name="asOffsets"/> 为 true 时把 node 的 Cx/Cy/Cz 当作相对
    /// (<paramref name="originX"/>, <paramref name="originY"/>, <paramref name="originZ"/>) 的偏移（携带子树）。
    /// </summary>
    private List<VabPartPlacement> BuildView(
        List<Node> nodes, double originX, double originY, double originZ, bool asOffsets)
    {
        var view = new List<VabPartPlacement>(nodes.Count);
        for (int i = 0; i < nodes.Count; i++)
        {
            Node node = nodes[i];
            PartDefinition definition = RequireDefinition(node.PartId);
            double cx = asOffsets ? originX + node.Cx : node.Cx;
            double cy = asOffsets ? originY + node.Cy : node.Cy;
            double cz = asOffsets ? originZ + node.Cz : node.Cz;
            view.Add(new VabPartPlacement(
                node.PartId,
                cx,
                cy - (definition.Length * 0.5),
                cz,
                node.Parent,
                node.Parent < 0 ? PartAttachKind.Root : node.Attach,
                node.Orientation));
        }

        return view;
    }

    /// <summary>携带视图：节点偏移按 CarryRotation 旋转、姿态同样叠加对齐旋转。</summary>
    private List<VabPartPlacement> BuildCarryView(List<Node> nodes)
    {
        var view = new List<VabPartPlacement>(nodes.Count);
        Quat rotation = _carryRotation;
        for (int i = 0; i < nodes.Count; i++)
        {
            Node node = nodes[i];
            PartDefinition definition = RequireDefinition(node.PartId);
            Double3 offset = rotation.Rotate(new Double3(node.Cx, node.Cy, node.Cz));
            double cx = _carryCenterX + offset.X;
            double cy = _carryCenterY + offset.Y;
            double cz = _carryCenterZ + offset.Z;
            Quat orientation = (rotation * node.Orientation).Normalized;
            view.Add(new VabPartPlacement(
                node.PartId,
                cx,
                cy - (definition.Length * 0.5),
                cz,
                node.Parent,
                node.Parent < 0 ? PartAttachKind.Root : node.Attach,
                orientation));
        }

        return view;
    }

    private static PartDefinition RequireDefinition(string partId)
    {
        if (string.IsNullOrWhiteSpace(partId))
            throw new ArgumentException("部件 Id 不能为空。", nameof(partId));

        return PartCatalog.Find(partId)
            ?? throw new ArgumentException($"未知部件 Id: {partId}", nameof(partId));
    }

    // ── 射线 / 圆柱求交 ─────────────────────────────────────

    private static bool RayCylinder(
        Double3 origin,
        Double3 direction,
        double centerX,
        double baseY,
        double centerZ,
        double radius,
        double length,
        out double hitT,
        out double hitX,
        out double hitY,
        out double hitZ,
        out VabHitRegion region)
    {
        hitT = double.PositiveInfinity;
        hitX = hitY = hitZ = 0.0;
        region = VabHitRegion.Side;

        double ox = origin.X - centerX;
        double oz = origin.Z - centerZ;
        double topY = baseY + length;

        // 侧面：水平分量解一元二次方程，高度必须落在 [baseY, topY] 内。
        double a = (direction.X * direction.X) + (direction.Z * direction.Z);
        if (a > 1e-12)
        {
            double b = 2.0 * ((ox * direction.X) + (oz * direction.Z));
            double c = (ox * ox) + (oz * oz) - (radius * radius);
            double discriminant = (b * b) - (4.0 * a * c);
            if (discriminant >= 0.0)
            {
                double root = Math.Sqrt(discriminant);
                ConsiderSide(origin, direction, centerX, centerZ, (-b - root) / (2.0 * a), baseY, topY,
                    ref hitT, ref hitX, ref hitY, ref hitZ);
                ConsiderSide(origin, direction, centerX, centerZ, (-b + root) / (2.0 * a), baseY, topY,
                    ref hitT, ref hitX, ref hitY, ref hitZ);
            }
        }

        // 上下底面。
        if (Math.Abs(direction.Y) > 1e-12)
        {
            double tBase = (baseY - origin.Y) / direction.Y;
            double tTop = (topY - origin.Y) / direction.Y;
            ConsiderCap(origin, direction, centerX, centerZ, tBase, baseY, radius, VabHitRegion.BottomCap,
                ref hitT, ref hitX, ref hitY, ref hitZ, ref region);
            ConsiderCap(origin, direction, centerX, centerZ, tTop, topY, radius, VabHitRegion.TopCap,
                ref hitT, ref hitX, ref hitY, ref hitZ, ref region);
        }

        return double.IsFinite(hitT);
    }

    private static void ConsiderSide(
        Double3 origin,
        Double3 direction,
        double centerX,
        double centerZ,
        double t,
        double baseY,
        double topY,
        ref double bestT,
        ref double bestX,
        ref double bestY,
        ref double bestZ)
    {
        if (t <= 1e-6 || t >= bestT) return;

        double y = origin.Y + (t * direction.Y);
        if (y < baseY || y > topY) return;

        bestT = t;
        bestX = origin.X + (t * direction.X);
        bestY = y;
        bestZ = origin.Z + (t * direction.Z);
    }

    private static void ConsiderCap(
        Double3 origin,
        Double3 direction,
        double centerX,
        double centerZ,
        double t,
        double planeY,
        double radius,
        VabHitRegion capRegion,
        ref double bestT,
        ref double bestX,
        ref double bestY,
        ref double bestZ,
        ref VabHitRegion region)
    {
        if (t <= 1e-6 || t >= bestT) return;

        double x = origin.X + (t * direction.X);
        double z = origin.Z + (t * direction.Z);
        double dx = x - centerX;
        double dz = z - centerZ;
        if ((dx * dx) + (dz * dz) > radius * radius) return;

        bestT = t;
        bestX = x;
        bestY = planeY;
        bestZ = z;
        region = capRegion;
    }
}
