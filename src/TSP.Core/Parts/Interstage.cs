using System;
using System.Collections.Generic;

namespace TSP.Core.Parts;

/// <summary>级间段规则需要的最小部件输入（装配体或 VAB 场景都能给）。</summary>
public readonly record struct InterstagePartInput(
    PartDefinition Definition,
    int ParentIndex,
    double OffsetX,
    double CenterY,
    double OffsetZ);

/// <summary>自动生成的级间段罩：套在"下面紧挨着分离环的发动机"外面，从分离环顶面罩到发动机顶面（上级底面）。</summary>
public readonly record struct InterstageSpec(
    int EnginePartIndex,
    int DecouplerPartIndex,
    int UpperPartIndex,
    double OffsetX,
    double BaseY,
    double OffsetZ,
    double Length,
    double OuterRadius,
    double InnerRadius);

/// <summary>
/// 级间段罩的几何规则（纯逻辑，headless 可测）：
///   · 只给"正下方紧贴分离环（堆叠接触面）的发动机"生成罩子；
///   · 罩子外径与上级/分离环齐平（不凸出）；内壁按发动机喷口半径留 2 cm 余量，刚好套住喷管；
///   · 轴向从分离环顶面到发动机顶面（若上级底面略高则补齐到上级底面）；
///   · 罩子归属分离环（分离时跟着分离环留在原船那一半）。
/// </summary>
public static class InterstageRules
{
    /// <summary>内壁相对发动机喷口半径的余量（m）。</summary>
    public const double InnerClearance = 0.02;

    /// <summary>罩壁最小厚度（m）：喷口半径接近上级半径时仍保留一层薄壁。</summary>
    public const double MinWallThickness = 0.04;

    /// <summary>接触面判定容差（m）。</summary>
    public const double ContactTolerance = 0.12;

    public static List<InterstageSpec> Compute(IReadOnlyList<InterstagePartInput> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var result = new List<InterstageSpec>();
        int count = parts.Count;
        if (count == 0) return result;

        var children = new List<int>[count];
        for (int i = 0; i < count; i++) children[i] = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int parent = parts[i].ParentIndex;
            if (parent >= 0 && parent < count) children[parent].Add(i);
        }

        for (int e = 0; e < count; e++)
        {
            InterstagePartInput engine = parts[e];
            if (!HasEngine(engine.Definition)) continue;

            double engineBottom = engine.CenterY - (engine.Definition.Length * 0.5);
            double engineTop = engine.CenterY + (engine.Definition.Length * 0.5);

            int decoupler = -1;
            for (int n = 0; n < count; n++)
            {
                if (n == e || !IsAdjacent(parts, e, n)) continue;
                InterstagePartInput candidate = parts[n];
                if (!StageRules.HasDecoupler(candidate.Definition)) continue;
                if (candidate.CenterY >= engine.CenterY) continue;

                double decouplerTop = candidate.CenterY + (candidate.Definition.Length * 0.5);
                if (Math.Abs(decouplerTop - engineBottom) <= ContactTolerance)
                {
                    decoupler = n;
                    break;
                }
            }

            if (decoupler < 0) continue;

            // 找发动机正上方与之接触的部件（上级）：决定罩子外径要不要衔接它。
            int upper = -1;
            double bestUpperGap = double.PositiveInfinity;
            for (int n = 0; n < count; n++)
            {
                if (n == e || n == decoupler || !IsAdjacent(parts, e, n)) continue;
                InterstagePartInput candidate = parts[n];
                if (candidate.CenterY <= engine.CenterY) continue;

                double candidateBottom = candidate.CenterY - (candidate.Definition.Length * 0.5);
                double gap = Math.Abs(candidateBottom - engineTop);
                if (gap <= ContactTolerance && gap < bestUpperGap)
                {
                    bestUpperGap = gap;
                    upper = n;
                }
            }

            double engineRadius = Math.Max(engine.Definition.Diameter, engine.Definition.TopDiameter) * 0.5;
            double upperRadius = upper >= 0
                ? Math.Max(parts[upper].Definition.Diameter, parts[upper].Definition.TopDiameter) * 0.5
                : engineRadius;

            // 外径与上级/分离环齐平（3 m 件就是 Ø3.00 m，不凸出台阶）：取两者较大者作外径。
            double outerRadius = Math.Max(engineRadius, upperRadius);
            // 内径按发动机喷口半径留 2 cm 余量（喷口几何来自 engine 模块 nozzleExitRadius），刚好套住喷管。
            double nozzleRadius = engineRadius;
            foreach (PartModule module in engine.Definition.Modules)
            {
                if (module is EngineModule engineModule && engineModule.NozzleExitRadius > 0.0)
                {
                    nozzleRadius = engineModule.NozzleExitRadius;
                    break;
                }
            }

            double innerRadius = nozzleRadius + InnerClearance;
            if (innerRadius > outerRadius - MinWallThickness)
                innerRadius = Math.Max(0.01, outerRadius - MinWallThickness);

            double baseY = engineBottom;
            double topY = engineTop;
            if (upper >= 0)
            {
                double upperBottom = parts[upper].CenterY - (parts[upper].Definition.Length * 0.5);
                // 上级与发动机之间有小缝（不是紧贴）时，罩子延伸到上级底面把缝补上。
                if (upperBottom > topY && upperBottom - topY <= 0.5)
                    topY = upperBottom;
            }

            double length = Math.Max(0.1, topY - baseY);
            result.Add(new InterstageSpec(
                EnginePartIndex: e,
                DecouplerPartIndex: decoupler,
                UpperPartIndex: upper,
                OffsetX: engine.OffsetX,
                BaseY: baseY,
                OffsetZ: engine.OffsetZ,
                Length: length,
                OuterRadius: outerRadius,
                InnerRadius: innerRadius));
        }

        return result;
    }

    private static bool HasEngine(PartDefinition definition)
    {
        foreach (PartModule module in definition.Modules)
            if (module is EngineModule) return true;
        return false;
    }

    private static bool IsAdjacent(IReadOnlyList<InterstagePartInput> parts, int a, int b)
    {
        int parentA = parts[a].ParentIndex;
        int parentB = parts[b].ParentIndex;
        return parentA == b || parentB == a;
    }

    /// <summary>给一条级间段规则造出对应零件定义（零干质量，只承担外形/碰撞；id 唯一标识类型）。</summary>
    public static PartDefinition BuildDefinition(in InterstageSpec spec) =>
        new(
            id: "tsp-interstage-auto",
            displayName: "Interstage Shroud",
            shape: PartShape.Interstage,
            dryMass: 0.0,
            diameter: spec.OuterRadius * 2.0,
            length: spec.Length,
            topDiameter: spec.OuterRadius * 2.0,
            thermal: null,
            innerDiameter: spec.InnerRadius * 2.0);
}
