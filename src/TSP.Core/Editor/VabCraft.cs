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
    PartAttachKind Attach = PartAttachKind.Root)
{
    public double CenterY(PartDefinition definition) => BaseY + (definition.Length * 0.5);
}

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

/// <summary>射线拾取到的一个部件：命中的部件下标、命中点与命中的表面区域。</summary>
public readonly record struct VabRayHit(int Index, double X, double Y, double Z, VabHitRegion Region, double Distance);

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

    /// <summary>携带部件（含子树）当前是否已吸附到某个已放部件上；只有吸附状态才能确认放置。</summary>
    public bool CarrySnapped => IsCarrying && _carrySnapped;

    /// <summary>携带中的全部部件（根 + 后代），位置已随当前携带中心移动好。</summary>
    public IReadOnlyList<VabPartPlacement> CarriedParts
    {
        get
        {
            if (_carryNodes is not { Count: > 0 } nodes)
                return Array.Empty<VabPartPlacement>();
            _carryView ??= BuildView(nodes, _carryCenterX, _carryCenterY, _carryCenterZ, asOffsets: true);
            return _carryView;
        }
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

        // 收集子树（BFS：父一定排在子前面）。
        var subtree = new List<int> { index };
        for (int cursor = 0; cursor < subtree.Count; cursor++)
        {
            int parent = subtree[cursor];
            for (int i = 0; i < _parts.Count; i++)
            {
                if (_parts[i].Parent == parent && !subtree.Contains(i))
                    subtree.Add(i);
            }
        }

        var oldToLocal = new Dictionary<int, int>(subtree.Count);
        for (int k = 0; k < subtree.Count; k++)
            oldToLocal[subtree[k]] = k;

        Node pickupRoot = _parts[index];
        _carryOriginal = CloneList(_parts);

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
            });
        }

        // 从场景里移除子树并重建剩余列表的父下标。
        var removed = new HashSet<int>(subtree);
        var remaining = new List<Node>(_parts.Count - subtree.Count);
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

        if (!RaycastDetailed(origin, direction, out VabRayHit hit))
        {
            _carrySnapped = false;
            return false;
        }

        hitIndex = hit.Index;
        _carrySnapped = TrySnapCarryToHit(hit);
        if (!_carrySnapped)
        {
            _carryAttachParent = -1;
            _carryAttachKind = PartAttachKind.Root;
        }

        return _carrySnapped;
    }

    /// <summary>携带中：没有指向可吸附目标时的自由预览（整棵子树根中心放到给定点，整体钳进房间）。</summary>
    public void MoveCarryFree(double x, double centerY, double z)
    {
        if (!IsCarrying) return;

        (double minX, double maxX, double minY, double maxY, double minZ, double maxZ) = CarryLocalExtents();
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
        _carrySnapped = false;
        _carryAttachParent = -1;
        _carryAttachKind = PartAttachKind.Root;
        _carryView = null;
    }

    /// <summary>确认放置携带的子树；只有已吸附到节点/表面时才成功，否则返回 null 并保持携带。</summary>
    public VabPartPlacement? ConfirmCarry()
    {
        if (_carryNodes is not { Count: > 0 } nodes || !_carrySnapped) return null;

        int baseIndex = _parts.Count;
        for (int k = 0; k < nodes.Count; k++)
        {
            Node carried = nodes[k];
            var node = new Node
            {
                PartId = carried.PartId,
                Cx = _carryCenterX + carried.Cx,
                Cy = _carryCenterY + carried.Cy,
                Cz = _carryCenterZ + carried.Cz,
                Stage = carried.Stage,
            };

            if (k == 0)
            {
                node.Parent = _carryAttachParent;
                node.Attach = _carryAttachKind;
            }
            else
            {
                node.Parent = baseIndex + carried.Parent;
                node.Attach = carried.Attach;
            }

            _parts.Add(node);
        }

        VabPartPlacement rootPlacement = ToPlacement(_parts[baseIndex], baseIndex);
        ClearCarry();
        InvalidateViews();
        return rootPlacement;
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

        foreach (bool above in new[] { onTop, !onTop })
        {
            if (!TryComputeStackSingle(definition, targetIndex, above, out double cx, out double cy, out double cz))
                continue;

            var node = new Node
            {
                PartId = partId,
                Parent = targetIndex,
                Attach = above ? PartAttachKind.StackTop : PartAttachKind.StackBottom,
                Cx = cx,
                Cy = cy,
                Cz = cz,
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
        groups[from].Remove(partIndex);
        groups[to].Add(partIndex);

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
            if (!RayCylinder(origin, direction, node.Cx, node.Cy - (definition.Length * 0.5), node.Cz,
                    radius, definition.Length, out double t, out double x, out double y, out double z,
                    out VabHitRegion region) || t >= bestT)
            {
                continue;
            }

            bestT = t;
            found = true;
            hit = new VabRayHit(i, x, y, z, region, t);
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

    /// <summary>把当前场景导出成布局项（相对根部件中心；顺序与 <see cref="Parts" /> 一致）。</summary>
    public List<CraftPart> ExportLayout()
    {
        var layout = new List<CraftPart>(_parts.Count);
        if (_parts.Count == 0) return layout;

        int rootIndex = _parts.FindIndex(n => n.Parent < 0);
        if (rootIndex < 0) rootIndex = 0;
        Node root = _parts[rootIndex];

        for (int i = 0; i < _parts.Count; i++)
        {
            Node node = _parts[i];
            layout.Add(new CraftPart(
                node.PartId,
                node.Parent,
                node.Parent < 0 ? PartAttachKind.Root : node.Attach,
                node.Cx - root.Cx,
                node.Cy - root.Cy,
                node.Cz - root.Cz,
                node.Stage));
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

        for (int i = 0; i < layout.Count; i++)
        {
            CraftPart entry = layout[i];
            RequireDefinition(entry.PartId);
            craft._parts.Add(new Node
            {
                PartId = entry.PartId,
                Parent = entry.Parent,
                Attach = entry.Parent < 0 ? PartAttachKind.Root : entry.Attach,
                Cx = rootCx + entry.X,
                Cy = rootCy + entry.Y,
                Cz = rootCz + entry.Z,
                Stage = entry.Stage,
            });
        }

        return craft;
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
        ClearCarry();
        InvalidateViews();
    }

    public void Clear()
    {
        _parts.Clear();
        ClearCarry();
        InvalidateViews();
    }

    // ── 吸附计算 ─────────────────────────────────────────────

    private bool TrySnapCarryToHit(VabRayHit hit)
    {
        Node target = _parts[hit.Index];
        PartDefinition targetDefinition = RequireDefinition(target.PartId);

        if (hit.Region == VabHitRegion.TopCap)
            return TryStackWithFallback(hit.Index, preferAbove: true);
        if (hit.Region == VabHitRegion.BottomCap)
            return TryStackWithFallback(hit.Index, preferAbove: false);

        double baseY = target.Cy - (targetDefinition.Length * 0.5);
        double u = (hit.Y - baseY) / Math.Max(targetDefinition.Length, 1e-9);
        if (u >= 0.80)
            return TryStackWithFallback(hit.Index, preferAbove: true);
        if (u <= 0.20)
            return TryStackWithFallback(hit.Index, preferAbove: false);

        return TrySurfaceSnap(hit);
    }

    private bool TryStackWithFallback(int targetIndex, bool preferAbove)
    {
        if (TryComputeStack(targetIndex, preferAbove, out double cx, out double cy, out double cz))
        {
            ApplySnap(targetIndex, preferAbove ? PartAttachKind.StackTop : PartAttachKind.StackBottom, cx, cy, cz);
            return true;
        }

        if (TryComputeStack(targetIndex, !preferAbove, out cx, out cy, out cz))
        {
            ApplySnap(targetIndex, preferAbove ? PartAttachKind.StackBottom : PartAttachKind.StackTop, cx, cy, cz);
            return true;
        }

        _carrySnapped = false;
        return false;
    }

    private void ApplySnap(int targetIndex, PartAttachKind kind, double cx, double cy, double cz)
    {
        _carryCenterX = cx;
        _carryCenterY = cy;
        _carryCenterZ = cz;
        _carryAttachParent = targetIndex;
        _carryAttachKind = kind;
        _carrySnapped = true;
        _carryView = null;
    }

    private bool TryComputeStack(int targetIndex, bool above, out double cx, out double cy, out double cz)
    {
        cx = cy = cz = 0.0;
        if (_carryNodes is not { Count: > 0 } nodes) return false;

        PartDefinition rootDefinition = RequireDefinition(nodes[0].PartId);
        Node target = _parts[targetIndex];
        PartDefinition targetDefinition = RequireDefinition(target.PartId);

        double nodeY = above ? target.Cy + (targetDefinition.Length * 0.5) : target.Cy - (targetDefinition.Length * 0.5);
        double rootCenterY = above ? nodeY + (rootDefinition.Length * 0.5) : nodeY - (rootDefinition.Length * 0.5);
        double rootCenterX = target.Cx;
        double rootCenterZ = target.Cz;

        if (IsNodeOccupied(nodeY, target.Cx, target.Cz, ignoreIndex: targetIndex))
            return false;

        if (!CarryFitsAt(rootCenterX, rootCenterY, rootCenterZ))
            return false;

        cx = rootCenterX;
        cy = rootCenterY;
        cz = rootCenterZ;
        return true;
    }

    private bool TryComputeStackSingle(PartDefinition definition, int targetIndex, bool above,
        out double cx, out double cy, out double cz)
    {
        cx = cy = cz = 0.0;
        Node target = _parts[targetIndex];
        PartDefinition targetDefinition = RequireDefinition(target.PartId);

        double nodeY = above ? target.Cy + (targetDefinition.Length * 0.5) : target.Cy - (targetDefinition.Length * 0.5);
        double rootCenterY = above ? nodeY + (definition.Length * 0.5) : nodeY - (definition.Length * 0.5);

        if (IsNodeOccupied(nodeY, target.Cx, target.Cz, ignoreIndex: targetIndex))
            return false;

        double radius = Math.Max(definition.Diameter, definition.TopDiameter) * 0.5;
        double baseY = rootCenterY - (definition.Length * 0.5);
        if (!VabRoom.Fits(target.Cx, baseY, target.Cz, radius, definition.Length))
            return false;

        cx = target.Cx;
        cy = rootCenterY;
        cz = target.Cz;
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

        double offset = parentRadius + childRadius + 0.02;
        double rootCenterX = target.Cx + (dx * offset);
        double rootCenterZ = target.Cz + (dz * offset);

        (_, _, double minY, double maxY, _, _) = CarryLocalExtents();
        double margin = VabRoom.WallMargin;
        double cyMin = margin - minY;
        double cyMax = VabRoom.Height - margin - maxY;
        if (cyMin > cyMax) return false;

        double rootCenterY = Math.Clamp(hit.Y, cyMin, cyMax);
        if (!CarryFitsAt(rootCenterX, rootCenterY, rootCenterZ))
            return false;

        ApplySnap(hit.Index, PartAttachKind.Surface, rootCenterX, rootCenterY, rootCenterZ);
        return true;
    }

    /// <summary>节点是否已经有其它部件接在上面：有部件底面或顶面落在该点（且轴线对齐）都算占用。</summary>
    private bool IsNodeOccupied(double nodeY, double x, double z, int ignoreIndex)
    {
        const double eps = 1e-6;

        for (int i = 0; i < _parts.Count; i++)
        {
            if (i == ignoreIndex) continue;

            Node node = _parts[i];
            if (Math.Abs(node.Cx - x) > eps || Math.Abs(node.Cz - z) > eps) continue;

            PartDefinition definition = RequireDefinition(node.PartId);
            double baseY = node.Cy - (definition.Length * 0.5);
            double topY = node.Cy + (definition.Length * 0.5);
            if (Math.Abs(baseY - nodeY) <= eps) return true;
            if (Math.Abs(topY - nodeY) <= eps) return true;
        }

        return false;
    }

    /// <summary>携带子树放在以 (cx,cy,cz) 为根中心时，每个部件是否都完整留在房间内。</summary>
    private bool CarryFitsAt(double cx, double cy, double cz)
    {
        if (_carryNodes is not { Count: > 0 } nodes) return false;

        foreach (Node carried in nodes)
        {
            PartDefinition definition = RequireDefinition(carried.PartId);
            double radius = carried.Radius(definition);
            double centerY = cy + carried.Cy;
            double baseY = centerY - (definition.Length * 0.5);
            if (!VabRoom.Fits(cx + carried.Cx, baseY, cz + carried.Cz, radius, definition.Length))
                return false;
        }

        return true;
    }

    /// <summary>携带子树相对根中心的包围范围（含半径）。</summary>
    private (double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ) CarryLocalExtents()
    {
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;

        foreach (Node carried in _carryNodes!)
        {
            PartDefinition definition = RequireDefinition(carried.PartId);
            double radius = carried.Radius(definition);
            double halfLength = definition.Length * 0.5;
            minX = Math.Min(minX, carried.Cx - radius);
            maxX = Math.Max(maxX, carried.Cx + radius);
            minY = Math.Min(minY, carried.Cy - halfLength);
            maxY = Math.Max(maxY, carried.Cy + halfLength);
            minZ = Math.Min(minZ, carried.Cz - radius);
            maxZ = Math.Max(maxZ, carried.Cz + radius);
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
        _carryView = null;
    }

    private void InvalidateViews()
    {
        _partsView = null;
        _carryView = null;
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
            node.Parent < 0 ? PartAttachKind.Root : node.Attach);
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
                node.Parent < 0 ? PartAttachKind.Root : node.Attach));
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
