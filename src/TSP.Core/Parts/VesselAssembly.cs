using System;
using System.Collections.Generic;
using System.Text;
using TSP.Core.Numerics;
using TSP.Core.Rendering;
using TSP.Core.Vessels;

namespace TSP.Core.Parts;

/// <summary>装配体里的一个零件实例：定义、树关系与几何中心位置。</summary>
public readonly struct PartInstance
{
    public readonly PartDefinition Definition;

    /// <summary>父部件在 <see cref="VesselAssembly.Parts" /> 里的下标；根部件为 -1。</summary>
    public readonly int ParentIndex;

    /// <summary>相对父部件的连接方式。</summary>
    public readonly PartAttachKind Attach;

    /// <summary>
    /// 几何中心在船体局部坐标里的位置（米）。原点在整船最低点、根部件轴线上：+Y 沿推力轴向上，
    /// +X 右、+Z 背。侧贴部件的 X/Z 非零；所有部件保持竖直（零件轴 +Y）。
    /// </summary>
    public readonly Double3 Position;

    /// <summary>分级级号（0 = 最先触发）；非分级动作部件为 -1。由布局/树的默认规则或显式指定决定。</summary>
    public readonly int Stage;

    /// <summary>
    /// 该部件自定义的初始资源装填量（VAB 右键菜单设置；null = 按全船总加注量均匀填充/默认加满）。
    /// </summary>
    public readonly IReadOnlyList<ResourceAmount>? ResourceLoads;

    /// <summary>部件姿态（船体坐标；Identity = 左轴 +Y 竖直向上）。</summary>
    public readonly Quat Orientation;

    public PartInstance(PartDefinition definition, int parentIndex, PartAttachKind attach, Double3 position, int stage = -1,
        IReadOnlyList<ResourceAmount>? resourceLoads = null, Quat orientation = default)
    {
        Definition = definition;
        ParentIndex = parentIndex;
        Attach = attach;
        Position = position;
        Stage = stage;
        ResourceLoads = resourceLoads;
        Orientation = orientation;
    }

    /// <summary>有效姿态（零值按 Identity）。</summary>
    public Quat EffectiveOrientation => Orientation.LengthSquared > 1e-12 ? Orientation.Normalized : Quat.Identity;

    /// <summary>部件轴在世界/船体坐标里的方向（姿态后的局部 +Y）。</summary>
    public Double3 Axis => EffectiveOrientation.Rotate(Double3.UnitY);

    /// <summary>几何中心距装配体原点的高度（m）。</summary>
    public double CenterOffset => Position.Y;

    /// <summary>底面距装配体原点的高度（m）。</summary>
    public double BaseOffset => Position.Y - (Definition.Length * 0.5);

    public double OffsetX => Position.X;

    public double OffsetZ => Position.Z;
}

/// <summary>
/// 装配体里一台发动机的安装信息：位置、喷口与性能都从零件模块汇总。
/// 船体坐标原点 = 整船最低点轴线处（与 <see cref="PartInstance.Position" /> 同系）。
/// </summary>
public readonly struct EngineMount
{
    public readonly int PartIndex;
    public readonly double PartLength;

    /// <summary>发动机零件几何中心（船体坐标）。</summary>
    public readonly Double3 Position;

    /// <summary>喷口底面中心（船体坐标，零件底面）。</summary>
    public readonly Double3 NozzlePosition;

    public readonly double Thrust;
    public readonly double ExhaustVelocity;

    /// <summary>本发动机是否带矢量喷管（来自零件自己的 gimbal 模块）。</summary>
    public readonly bool HasGimbal;
    public readonly double GimbalRange;
    public readonly double GimbalSlewRate;
    public readonly double GimbalResponse;

    public readonly double NozzleExitRadius;
    public readonly double NozzleAreaRatio;
    public readonly double PlumeLength;

    /// <summary>发动机安装姿态（船体坐标）。</summary>
    public readonly Quat Orientation;

    /// <summary>推力方向（船体坐标，= 姿态旋转后的局部 +Y；倾斜安装的发动机沿自己的轴向推）。</summary>
    public readonly Double3 ThrustAxis;

    public EngineMount(
        int partIndex,
        double partLength,
        Double3 position,
        Double3 nozzlePosition,
        double thrust,
        double exhaustVelocity,
        bool hasGimbal,
        double gimbalRange,
        double gimbalSlewRate,
        double gimbalResponse,
        double nozzleExitRadius,
        double nozzleAreaRatio,
        double plumeLength,
        Quat orientation = default)
    {
        PartIndex = partIndex;
        PartLength = partLength;
        Position = position;
        NozzlePosition = nozzlePosition;
        Thrust = thrust;
        ExhaustVelocity = exhaustVelocity;
        HasGimbal = hasGimbal;
        GimbalRange = gimbalRange;
        GimbalSlewRate = gimbalSlewRate;
        GimbalResponse = gimbalResponse;
        NozzleExitRadius = nozzleExitRadius;
        NozzleAreaRatio = nozzleAreaRatio;
        PlumeLength = plumeLength;
        Orientation = orientation.LengthSquared > 1e-12 ? orientation.Normalized : Quat.Identity;
        ThrustAxis = Orientation.Rotate(Double3.UnitY);
    }
}

/// <summary>
/// 一艘由零件树组成的船。
///
/// 载荷模型与 KSP 一致：第一个放下的部件是**根**（<see cref="PartAttachKind.Root" />），
/// 其它每个部件都挂在某个已放部件上（顶部/底部堆叠节点，或侧贴表面），
/// <see cref="PartInstance.ParentIndex" /> 记下这棵树。零件的几何中心可有 X/Z 偏移（侧贴），
/// 但所有零件轴都沿船体 +Y，所以现有气动/热/惯量仍是轴向模型（横向偏移按平行轴定理计入）。
///
/// 所有性能参数都从模块汇总，不在代码里写死：零件来自 <c>data/parts/*.cfg</c>。
/// </summary>
public sealed class VesselAssembly
{
    private readonly List<PartInstance> _parts = new();
    private readonly List<PartModule> _modules = new();
    private readonly List<EngineMount> _engines = new();

    private VesselAssembly(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public IReadOnlyList<PartInstance> Parts => _parts;

    /// <summary>全部模块（按零件顺序）。</summary>
    public IReadOnlyList<PartModule> Modules => _modules;

    /// <summary>全部发动机安装点（每台发动机一条，按零件顺序）。</summary>
    public IReadOnlyList<EngineMount> Engines => _engines;

    /// <summary>整船最高点到最低点的高度（m，含侧贴件伸出的部分）。</summary>
    public double Length { get; private set; }

    /// <summary>干质量合计（kg）。</summary>
    public double DryMass { get; private set; }

    /// <summary>推进剂容量合计（kg）。</summary>
    public double PropellantCapacity { get; private set; }

    /// <summary>真空推力合计（N）。</summary>
    public double Thrust { get; private set; }

    /// <summary>质量流量合计（kg/s）。</summary>
    public double MassFlow { get; private set; }

    /// <summary>姿控力矩合计（N·m）。</summary>
    public double Torque { get; private set; }

    public double ReactionWheelTorque { get; private set; }

    public double ReactionWheelMomentum { get; private set; }

    public double RcsTorque { get; private set; }

    public double RcsMassFlow { get; private set; }

    public double GimbalRange { get; private set; }

    public double GimbalSlewRate { get; private set; }

    public double GimbalResponse { get; private set; }

    /// <summary>发动机喷口到质心的轴向距离（m，恒为正）。</summary>
    public double GimbalArm { get; private set; }

    /// <summary>干质量质心距装配体底面原点的高度（m）。</summary>
    public double CenterOfMassHeight { get; private set; }

    /// <summary>干质量质心在船体坐标里的完整位置（X/Z 在侧贴时非零）。</summary>
    public Double3 CenterOfMassPosition { get; private set; }

    public double ExhaustVelocity => MassFlow > 0.0 ? Thrust / MassFlow : 0.0;

    public double ThrustToWeight(double totalMass, double gravity) =>
        totalMass > 0.0 && gravity > 0.0 ? Thrust / (totalMass * gravity) : 0.0;

    public bool IsCommandable => _modules.Has<CommandModule>();

    public bool HasEngine => Thrust > 0.0;

    /// <summary>
    /// 从布局项（树 + 中心位置，坐标相对根部件中心）构建装配体并汇总全部统计量。
    /// 这是 VAB 产物、craft 存档与 <see cref="Stack" /> 的统一入口。
    /// </summary>
    public static VesselAssembly FromLayout(string name, IReadOnlyList<CraftPart> layout) =>
        FromLayoutCore(name, layout, generateInterstages: true);

    /// <summary>
    /// 分离拆分用：<paramref name="generateInterstages" /> = false 时不重新推导级间段，
    /// 由调用方把旧装配体里属于各分离环的级间段原样搬过来（避免重复生成/丢失）。
    /// </summary>
    internal static VesselAssembly FromLayoutCore(string name, IReadOnlyList<CraftPart> layout, bool generateInterstages)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (layout.Count == 0)
            throw new ArgumentException("装配体至少要有一个零件。", nameof(layout));

        int rootIndex = -1;
        for (int i = 0; i < layout.Count; i++)
        {
            CraftPart entry = layout[i];
            if (string.IsNullOrWhiteSpace(entry.PartId))
                throw new ArgumentException($"索引 {i} 的部件缺少 PartId。", nameof(layout));

            bool isRoot = entry.Parent < 0;
            if (entry.Parent >= layout.Count)
                throw new ArgumentException($"索引 {i} 的父部件下标 {entry.Parent} 越界。", nameof(layout));
            if (entry.Parent == i)
                throw new ArgumentException($"索引 {i} 的父部件不能是自己。", nameof(layout));

            if (isRoot)
            {
                if (entry.Attach != PartAttachKind.Root)
                    throw new ArgumentException($"索引 {i} 没有父部件，attach 必须是 Root（实际 {entry.Attach}）。", nameof(layout));
                if (rootIndex >= 0)
                    throw new ArgumentException("装配体只能有一个根部件。", nameof(layout));
                rootIndex = i;
            }
            else if (entry.Attach == PartAttachKind.Root)
            {
                throw new ArgumentException($"索引 {i} 有父部件，attach 不能是 Root。", nameof(layout));
            }
        }

        if (rootIndex < 0)
            throw new ArgumentException("装配体缺少根部件（parent = -1）。", nameof(layout));

        // 防环：沿父链走，最多走 Count 步。
        for (int i = 0; i < layout.Count; i++)
        {
            int walker = i;
            for (int steps = 0; steps < layout.Count; steps++)
            {
                walker = layout[walker].Parent;
                if (walker < 0) break;
                if (walker == i)
                    throw new ArgumentException($"索引 {i} 的父链有环。", nameof(layout));
            }
        }

        // 布局坐标相对根中心；转成"整船最低点为 y=0"。
        double minBottom = double.PositiveInfinity;
        var definitions = new PartDefinition[layout.Count];
        for (int i = 0; i < layout.Count; i++)
        {
            CraftPart entry = layout[i];
            PartDefinition definition = PartCatalog.Require(entry.PartId);
            definitions[i] = definition;
            minBottom = Math.Min(minBottom, entry.Y - VerticalHalfExtent(definition, entry.EffectiveRotation));
        }

        // 分级级号：旧存档/未指定（Stage<0）时按树自动推导；显式指定则以显式值为准。
        var stageRefs = new StagePartRef[layout.Count];
        for (int i = 0; i < layout.Count; i++)
            stageRefs[i] = new StagePartRef(definitions[i], layout[i].Parent, layout[i].Stage);
        int[] partStages = StageRules.DeriveStages(stageRefs);

        var assembly = new VesselAssembly(name);
        for (int i = 0; i < layout.Count; i++)
        {
            CraftPart entry = layout[i];
            PartDefinition definition = definitions[i];
            var position = new Double3(entry.X, entry.Y - minBottom, entry.Z);
            assembly._parts.Add(new PartInstance(definition, entry.Parent, entry.Attach, position, partStages[i],
                entry.Resources, entry.EffectiveRotation));
            assembly._modules.AddRange(definition.Modules);
        }

        if (generateInterstages)
            assembly.AppendInterstages();

        assembly.Accumulate();
        return assembly;
    }

    /// <summary>
    /// 给"正下方紧贴分离环的发动机"自动套级间段罩：作为无模块、零干质量的附加零件挂在分离环上，
    /// 几何/碰撞/分离归属都由 <see cref="PartShape.Interstage" /> 识别。
    /// </summary>
    private void AppendInterstages()
    {
        var inputs = new List<InterstagePartInput>(_parts.Count);
        foreach (PartInstance instance in _parts)
            inputs.Add(new InterstagePartInput(instance.Definition, instance.ParentIndex, instance.OffsetX, instance.CenterOffset, instance.OffsetZ));

        foreach (InterstageSpec spec in InterstageRules.Compute(inputs))
        {
            PartDefinition definition = InterstageRules.BuildDefinition(spec);
            _parts.Add(new PartInstance(
                definition,
                spec.DecouplerPartIndex,
                PartAttachKind.StackTop,
                new Double3(spec.OffsetX, spec.BaseY + (spec.Length * 0.5), spec.OffsetZ),
                stage: -1));
        }
    }

    /// <summary>把旧装配体里保留下来的附加工件（分离时的级间段罩）挂到重建后的装配体上，并重算汇总。</summary>
    internal void AppendGeneratedPart(PartInstance instance)
    {
        _parts.Add(instance);
        Accumulate();
    }

    /// <summary>从下往上堆叠零件（经典单链快捷构造；根 = 第一个零件）。</summary>
    public static VesselAssembly Stack(string name, params PartDefinition[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Length == 0) throw new ArgumentException("装配体至少要有一个零件。", nameof(parts));

        var layout = new List<CraftPart>(parts.Length);
        double centerY = 0.0;
        for (int i = 0; i < parts.Length; i++)
        {
            PartDefinition part = parts[i] ?? throw new ArgumentNullException(nameof(parts));
            if (i == 0)
            {
                layout.Add(new CraftPart(part.Id, -1, PartAttachKind.Root, 0.0, 0.0, 0.0));
                centerY = 0.0;
            }
            else
            {
                PartDefinition previous = parts[i - 1];
                centerY += (previous.Length * 0.5) + (part.Length * 0.5);
                layout.Add(new CraftPart(part.Id, i - 1, PartAttachKind.StackTop, 0.0, centerY, 0.0));
            }
        }

        return FromLayout(name, layout);
    }

    /// <summary>目录里的四个零件按"发动机 → 贮箱 → 控制模块 → 头锥"叠一艘标准船。</summary>
    public static VesselAssembly Default() =>
        Stack("Tulsat-1", PartCatalog.Engine, PartCatalog.Tank, PartCatalog.Control, PartCatalog.Nose);

    private void Accumulate()
    {
        var stats = new AssemblyStats();

        foreach (PartInstance instance in _parts)
            stats.DryMass += instance.Definition.DryMass;

        foreach (PartModule module in _modules)
            module.Accumulate(ref stats);

        DryMass = stats.DryMass;
        PropellantCapacity = stats.PropellantCapacity;
        Thrust = stats.Thrust;
        MassFlow = stats.MassFlow;
        Torque = stats.Torque;
        ReactionWheelTorque = stats.ReactionWheelTorque;
        ReactionWheelMomentum = stats.ReactionWheelMomentum;
        RcsTorque = stats.RcsTorque;
        RcsMassFlow = stats.RcsMassFlow;
        GimbalRange = stats.GimbalRange;
        GimbalSlewRate = stats.GimbalSlewRate;
        GimbalResponse = stats.GimbalResponse;

        double moment = 0.0;
        double momentX = 0.0;
        double momentZ = 0.0;
        double top = 0.0;
        foreach (PartInstance instance in _parts)
        {
            double m = instance.Definition.DryMass;
            moment += m * instance.CenterOffset;
            momentX += m * instance.OffsetX;
            momentZ += m * instance.OffsetZ;
            top = Math.Max(top,
                instance.CenterOffset + VerticalHalfExtent(instance.Definition, instance.EffectiveOrientation));
        }

        Length = top;
        CenterOfMassHeight = DryMass > 0.0 ? moment / DryMass : 0.0;
        CenterOfMassPosition = DryMass > 0.0
            ? new Double3(momentX / DryMass, CenterOfMassHeight, momentZ / DryMass)
            : Double3.Zero;

        // ── 发动机安装点：逐台发动机记下位置、喷口与性能 ──
        // 多发动机（侧挂助推器）时每台各自产生推力和绕质心的力矩（r × F），
        // 不能用"第一台发动机 + 轴向力臂"代表全船。
        _engines.Clear();
        for (int i = 0; i < _parts.Count; i++)
        {
            PartInstance instance = _parts[i];
            PartDefinition definition = instance.Definition;

            GimbalModule? gimbal = null;
            foreach (PartModule module in definition.Modules)
                if (module is GimbalModule found)
                {
                    gimbal = found;
                    break;
                }

            foreach (PartModule module in definition.Modules)
            {
                if (module is not EngineModule engine) continue;

                Quat orientation = instance.EffectiveOrientation;
                Double3 axis = orientation.Rotate(Double3.UnitY);
                _engines.Add(new EngineMount(
                    i,
                    definition.Length,
                    instance.Position,
                    instance.Position - (axis * (definition.Length * 0.5)),
                    engine.Thrust,
                    engine.ExhaustVelocity,
                    gimbal is not null && gimbal.Range > 0.0,
                    gimbal?.Range ?? 0.0,
                    gimbal?.SlewRate ?? 0.0,
                    gimbal?.Response ?? 0.0,
                    engine.NozzleExitRadius,
                    engine.NozzleAreaRatio,
                    engine.PlumeLength,
                    orientation));
            }
        }

        // 兼容旧诊断/沙盒的"等效矢量力臂"：gimbaled 发动机推力加权的轴向力臂（相对干质心）。
        double gimbalThrust = 0.0;
        double gimbalArmMoment = 0.0;
        foreach (EngineMount mount in _engines)
        {
            if (!mount.HasGimbal) continue;
            gimbalThrust += mount.Thrust;
            gimbalArmMoment += mount.Thrust * Math.Abs(mount.Position.Y - CenterOfMassHeight);
        }

        GimbalArm = gimbalThrust > 0.0 ? gimbalArmMoment / gimbalThrust : 0.0;
    }

    /// <summary>当前装载下的转动惯量。</summary>
    public InertiaTensor MomentOfInertia(double propellantMass) =>
        InertiaTensor.FromAssembly(this, propellantMass);

    /// <summary>生成整船的网格（相对船体原点 = 整船最低点，沿 +Y；侧贴件带 X/Z 偏移）。</summary>
    public MeshData[] BuildMeshes(int segments = 24)
    {
        var meshes = new MeshData[_parts.Count];

        for (int i = 0; i < _parts.Count; i++)
        {
            PartInstance instance = _parts[i];
            PartDefinition part = instance.Definition;

            float bottomRadius = (float)(part.Diameter * 0.5);
            float topRadius = (float)(part.TopDiameter * 0.5);

            MeshData mesh;
            if (part.Shape == PartShape.Interstage)
            {
                // 级间段罩：内部空心的薄壁圆柱（外壁 + 内壁 + 上下环形端面），从外面能看到罩内的发动机。
                mesh = ProceduralMesh.HollowCylinder(
                    bottomRadius,
                    (float)(part.InnerDiameter * 0.5),
                    (float)part.Length,
                    segments,
                    part.Color);
            }
            else
            {
                mesh = ProceduralMesh.Cylinder(
                    bottomRadius,
                    topRadius,
                    (float)part.Length,
                    segments,
                    part.Color);
            }

            Quat orientation = instance.EffectiveOrientation;
            Double3 axis = orientation.Rotate(Double3.UnitY);
            Double3 basePoint = instance.Position - (axis * (part.Length * 0.5));
            meshes[i] = RotateAndTranslate(mesh, orientation,
                new Float3((float)basePoint.X, (float)basePoint.Y, (float)basePoint.Z));
        }

        return meshes;
    }

    /// <summary>零件竖直高度方向的保守半尺寸（倾斜零件按外接 AABB 计，Identity 时等于 Length/2）。</summary>
    public static double VerticalHalfExtent(PartDefinition definition, Quat orientation)
    {
        Quat q = orientation.LengthSquared > 1e-12 ? orientation.Normalized : Quat.Identity;
        Double3 up = q.Rotate(Double3.UnitY);
        double h = definition.Length * 0.5;
        double radius = Math.Max(definition.Diameter, definition.TopDiameter) * 0.5;
        double sin = Math.Sqrt(Math.Max(0.0, 1.0 - (up.Y * up.Y)));
        return (Math.Abs(up.Y) * h) + (radius * sin);
    }

    private static MeshData RotateAndTranslate(MeshData mesh, Quat orientation, Float3 offset)
    {
        bool identity = Math.Abs(orientation.W - 1.0) < 1e-12
            && Math.Abs(orientation.X) + Math.Abs(orientation.Y) + Math.Abs(orientation.Z) < 1e-12;
        var vertices = new MeshVertex[mesh.Vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            MeshVertex v = mesh.Vertices[i];
            if (identity)
            {
                vertices[i] = new MeshVertex(v.Position + offset, v.Normal, v.Color);
                continue;
            }

            Double3 p = orientation.Rotate(new Double3(v.Position.X, v.Position.Y, v.Position.Z));
            Double3 n = orientation.Rotate(new Double3(v.Normal.X, v.Normal.Y, v.Normal.Z));
            vertices[i] = new MeshVertex(
                new Float3((float)p.X + offset.X, (float)p.Y + offset.Y, (float)p.Z + offset.Z),
                new Float3((float)n.X, (float)n.Y, (float)n.Z),
                v.Color);
        }

        return new MeshData(vertices, mesh.Indices);
    }

    public override string ToString()
    {
        var builder = new StringBuilder();
        builder.Append($"{Name}  {DryMass:F0}kg  {Length:F1}m");
        if (Thrust > 0.0) builder.Append($"  T={Thrust / 1000.0:F0}kN");
        if (PropellantCapacity > 0.0) builder.Append($"  prop={PropellantCapacity:F0}kg");
        return builder.ToString();
    }
}
