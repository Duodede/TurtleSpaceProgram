using System;
using System.Collections.Generic;
using System.Text;
using TSP.Core.Numerics;
using TSP.Core.Rendering;
using TSP.Core.Vessels;

namespace TSP.Core.Parts;

/// <summary>装配体里的一个零件实例：定义 + 它底面的高度。</summary>
public readonly struct PartInstance
{
    public readonly PartDefinition Definition;

    /// <summary>底面距装配体原点（最底部）的高度（m）。</summary>
    public readonly double BaseOffset;

    public PartInstance(PartDefinition definition, double baseOffset)
    {
        Definition = definition;
        BaseOffset = baseOffset;
    }

    /// <summary>几何中心距装配体原点的高度（m）。</summary>
    public double CenterOffset => BaseOffset + Definition.Length * 0.5;
}

/// <summary>
/// 一艘由零件堆起来的船。
///
/// 现阶段的装配模型是**单链堆叠**：零件从下往上依次相接，不给分叉。
/// 这是刻意的取舍——KSP 的树状附着需要 attach node 求解、子装配、对称镜像，
/// 那是一整套 VAB 的工作量；而"火箭"在实际玩法里有九成就是一条链。
/// 等真的需要助推器并排时，再引入树结构（届时 <see cref="PartInstance"/>
/// 会多一个父节点索引，其余统计代码不变）。
///
/// 所有性能参数都是**从模块汇总出来的**，不是手填的：
/// 想换发动机，换一个零件即可；想知道这艘船能不能起飞，读 <see cref="Thrust"/>。
/// </summary>
public sealed class VesselAssembly
{
    private readonly List<PartInstance> _parts = new();
    private readonly List<PartModule> _modules = new();

    private VesselAssembly(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public IReadOnlyList<PartInstance> Parts => _parts;

    /// <summary>全部模块，按零件从下到上的顺序。</summary>
    public IReadOnlyList<PartModule> Modules => _modules;

    /// <summary>干质量合计（kg）。</summary>
    public double DryMass { get; private set; }

    /// <summary>推进剂容量合计（kg）。</summary>
    public double PropellantCapacity { get; private set; }

    /// <summary>真空推力合计（N）。</summary>
    public double Thrust { get; private set; }

    /// <summary>质量流量合计（kg/s）。</summary>
    public double MassFlow { get; private set; }

    /// <summary>姿控力矩合计（N·m）。反作用轮 + RCS，面板显示用。</summary>
    public double Torque { get; private set; }

    /// <summary>反作用轮力矩（N·m，每轴）。</summary>
    public double ReactionWheelTorque { get; private set; }

    /// <summary>反作用轮可储存角动量（N·m·s）。</summary>
    public double ReactionWheelMomentum { get; private set; }

    /// <summary>RCS 力矩（N·m，每轴）。</summary>
    public double RcsTorque { get; private set; }

    /// <summary>RCS 满力矩时的推进剂流量（kg/s）。</summary>
    public double RcsMassFlow { get; private set; }

    /// <summary>发动机矢量最大摆角（rad）。</summary>
    public double GimbalRange { get; private set; }

    /// <summary>发动机矢量最大偏转角速度（rad/s）。</summary>
    public double GimbalSlewRate { get; private set; }

    /// <summary>发动机矢量二阶响应自然频率（rad/s）。</summary>
    public double GimbalResponse { get; private set; }

    /// <summary>
    /// 发动机喷口到质心的轴向距离（m，恒为正）。
    /// 矢量偏转产生的力矩 = 推力 × 摆角 × 这个力臂，所以它同时是
    /// "发动机能提供多少姿控能力"的分子。
    /// </summary>
    public double GimbalArm { get; private set; }

    /// <summary>总长（m）。</summary>
    public double Length => _parts.Count == 0 ? 0.0 : _parts[^1].BaseOffset + _parts[^1].Definition.Length;

    /// <summary>
    /// 干质量质心距底部的高度（m）。
    /// 推进剂的质量分布暂时忽略——它在飞行中会移动，而渲染需要一个固定的船体基准点。
    /// 等姿态动力学落地后，这里要改成"按当前剩余推进剂计算"。
    /// </summary>
    public double CenterOfMassHeight { get; private set; }

    /// <summary>有效排气速度 ve = T / ṁ（m/s）。没有发动机时返回 0。</summary>
    public double ExhaustVelocity => MassFlow > 0.0 ? Thrust / MassFlow : 0.0;

    /// <summary>推重比（以指定总质量为基准）。</summary>
    public double ThrustToWeight(double totalMass, double gravity) =>
        totalMass > 0.0 && gravity > 0.0 ? Thrust / (totalMass * gravity) : 0.0;

    /// <summary>是否装了指令舱（没有人或没有计算机的船不能控制）。</summary>
    public bool IsCommandable => _modules.Has<CommandModule>();

    /// <summary>是否有发动机。</summary>
    public bool HasEngine => Thrust > 0.0;

    /// <summary>
    /// 从下往上堆叠零件。返回的装配体已经算好全部统计量。
    /// </summary>
    public static VesselAssembly Stack(string name, params PartDefinition[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Length == 0) throw new ArgumentException("装配体至少要有一个零件。", nameof(parts));

        var assembly = new VesselAssembly(name);
        double height = 0.0;

        foreach (PartDefinition part in parts)
        {
            ArgumentNullException.ThrowIfNull(part);

            assembly._parts.Add(new PartInstance(part, height));
            assembly._modules.AddRange(part.Modules);
            height += part.Length;
        }

        assembly.Accumulate();
        return assembly;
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
        foreach (PartInstance instance in _parts)
            moment += instance.Definition.DryMass * instance.CenterOffset;

        CenterOfMassHeight = DryMass > 0.0 ? moment / DryMass : 0.0;

        // 矢量力臂：取第一个带发动机的零件（单链堆叠里它总在最底下）
        GimbalArm = 0.0;
        foreach (PartInstance instance in _parts)
        {
            bool hasEngine = false;
            foreach (PartModule module in instance.Definition.Modules)
                if (module is EngineModule) hasEngine = true;

            if (!hasEngine) continue;

            GimbalArm = Math.Abs(instance.CenterOffset - CenterOfMassHeight);
            break;
        }
    }

    /// <summary>
    /// 当前装载下的转动惯量。加注量会影响质心，所以满油和空箱转起来完全两样。
    /// </summary>
    public InertiaTensor MomentOfInertia(double propellantMass) =>
        InertiaTensor.FromAssembly(this, propellantMass);

    /// <summary>
    /// 生成整船的网格（相对船体原点 = 最底部，沿 +Y）。
    /// 渲染层拿到之后只需要平移到飞船位置。
    ///
    /// 每个零件独立生成，不做网格合并——零件数很少，合并的收益抵不上
    /// "想单独高亮某个零件"带来的麻烦（将来点选零件要用）。
    /// </summary>
    public MeshData[] BuildMeshes(int segments = 24)
    {
        var meshes = new MeshData[_parts.Count];

        for (int i = 0; i < _parts.Count; i++)
        {
            PartInstance instance = _parts[i];
            PartDefinition part = instance.Definition;

            float bottomRadius = (float)(part.Diameter * 0.5);
            float topRadius = (float)(part.TopDiameter * 0.5);

            MeshData mesh = ProceduralMesh.Cylinder(
                bottomRadius,
                topRadius,
                (float)part.Length,
                segments,
                part.Color);

            meshes[i] = Translate(mesh, new Float3(0f, (float)instance.BaseOffset, 0f));
        }

        return meshes;
    }

    /// <summary>把一个网格整体平移（装配体里零件沿 Y 堆叠，不需要旋转）。</summary>
    private static MeshData Translate(MeshData mesh, Float3 offset)
    {
        var vertices = new MeshVertex[mesh.Vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            MeshVertex v = mesh.Vertices[i];
            vertices[i] = new MeshVertex(v.Position + offset, v.Normal, v.Color);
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
