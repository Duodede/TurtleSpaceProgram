using System;
using System.Collections.Generic;
using System.Globalization;
using TSP.Core.Vessels;

namespace TSP.Core.Parts;

/// <summary>部件信息面板里的一行「标签 + 数值」（文本已格式化，UI 只负责画）。</summary>
public readonly record struct PartModuleField(string Label, string Value);

/// <summary>一个功能模块的描述：标题 + 若干字段。</summary>
public sealed class PartModuleDescription
{
    public PartModuleDescription(string title, IReadOnlyList<PartModuleField> fields)
    {
        Title = title;
        Fields = fields;
    }

    public string Title { get; }

    public IReadOnlyList<PartModuleField> Fields { get; }
}

/// <summary>飞行视图右键查看单个部件时的完整信息：几何/质量基础信息 + 各模块的参数与运行态。</summary>
public sealed class PartInspection
{
    public required int PartIndex { get; init; }

    public required string PartId { get; init; }

    public required string DisplayName { get; init; }

    public required string ShapeName { get; init; }

    public required double DryMass { get; init; }

    public required double Diameter { get; init; }

    public required double TopDiameter { get; init; }

    public required double InnerDiameter { get; init; }

    public required double Length { get; init; }

    /// <summary>几何中心距船体底面（装配体原点）的高度（m）。</summary>
    public required double CenterHeight { get; init; }

    /// <summary>侧贴偏移：X/Z 距船轴的横向偏移（m）。</summary>
    public required double OffsetX { get; init; }

    public required double OffsetZ { get; init; }

    public required int ParentIndex { get; init; }

    public required int Stage { get; init; }

    public required IReadOnlyList<PartModuleDescription> Modules { get; init; }

    /// <summary>该部件的资源存量/容量（如贮箱的液氢、液氧）；未传 <c>vessel</c> 或该部件无贮箱时为空。</summary>
    public required IReadOnlyList<PartResourceState> Resources { get; init; }
}

/// <summary>
/// 把零件定义里的模块参数（以及可选的在船运行态）翻成可直接显示的文字。
/// 放在 Core 是为了能脱离窗口单测：Viewer 只负责把这些字段画成菜单。
/// </summary>
public static class PartInspector
{
    public const string PartTitle = "PART";
    public const string EngineTitle = "ENGINE";
    public const string TankTitle = "TANK";
    public const string CommandTitle = "COMMAND";
    public const string ControlTitle = "CONTROL";
    public const string ReactionWheelTitle = "REACTION WHEEL";
    public const string BatteryTitle = "BATTERY";
    public const string DecouplerTitle = "DECOUPLER";
    public const string GimbalTitle = "GIMBAL";
    public const string RcsTitle = "RCS";
    public const string ThermalTitle = "THERMAL";

    /// <summary>读取 <paramref name="assembly" /> 的第 <paramref name="partIndex" /> 个部件；<paramref name="vessel" /> 可选，用来补运行态（发动机是否激活、分离环是否已触发）。</summary>
    public static PartInspection Inspect(VesselAssembly assembly, int partIndex, Vessel? vessel = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (partIndex < 0 || partIndex >= assembly.Parts.Count)
            throw new ArgumentOutOfRangeException(nameof(partIndex));

        PartInstance part = assembly.Parts[partIndex];
        PartDefinition definition = part.Definition;

        var modules = new List<PartModuleDescription>(definition.Modules.Count);
        foreach (PartModule module in definition.Modules)
            modules.Add(DescribeModule(module, vessel, partIndex));

        return new PartInspection
        {
            PartIndex = partIndex,
            PartId = definition.Id,
            DisplayName = definition.DisplayName,
            ShapeName = definition.Shape.ToString(),
            DryMass = definition.DryMass,
            Diameter = definition.Diameter,
            TopDiameter = definition.TopDiameter,
            InnerDiameter = definition.InnerDiameter,
            Length = definition.Length,
            CenterHeight = part.CenterOffset,
            OffsetX = part.OffsetX,
            OffsetZ = part.OffsetZ,
            ParentIndex = part.ParentIndex,
            Stage = part.Stage,
            Modules = modules,
            Resources = vessel?.Resources is { } resources
                ? resources.GetPartResources(partIndex)
                : Array.Empty<PartResourceState>(),
        };
    }

    /// <summary>描述单个功能模块（文本用英文 ASCII，默认 ImGui 字体没有中文字形）。</summary>
    public static PartModuleDescription DescribeModule(PartModule module, Vessel? vessel = null, int partIndex = -1)
    {
        ArgumentNullException.ThrowIfNull(module);

        var fields = new List<PartModuleField>();
        string title = module switch
        {
            EngineModule => EngineTitle,
            TankModule => TankTitle,
            CommandModule => CommandTitle,
            ControlModule => ControlTitle,
            ReactionWheelModule => ReactionWheelTitle,
            BatteryModule => BatteryTitle,
            DecouplerModule => DecouplerTitle,
            GimbalModule => GimbalTitle,
            RcsModule => RcsTitle,
            ThermalModule => ThermalTitle,
            _ => module.Name.ToUpperInvariant(),
        };

        switch (module)
        {
            case EngineModule engine:
                fields.Add(Field("Thrust", Number(engine.Thrust / 1000.0, "F1") + " kN"));
                fields.Add(Field("Isp", Number(engine.Isp, "F0") + " s"));
                fields.Add(Field("Exhaust velocity", Number(engine.ExhaustVelocity, "F0") + " m/s"));
                fields.Add(Field("Mass flow", Number(engine.MassFlow, "F2") + " kg/s"));
                fields.Add(Field("Nozzle exit radius", Number(engine.NozzleExitRadius, "F2") + " m"));
                fields.Add(Field("Nozzle area ratio", Number(engine.NozzleAreaRatio, "F1")));
                fields.Add(Field("Plume length", Number(engine.PlumeLength, "F1") + " m"));
                if (vessel is not null && partIndex >= 0)
                {
                    fields.Add(Field("Active", vessel.IsEngineActive(partIndex) ? "yes" : "no"));
                    fields.Add(Field("Fueled (this stage)", vessel.IsEngineFed(partIndex) ? "yes" : "no"));
                }

                break;

            case TankModule tank:
                fields.Add(Field("Capacity", Number(tank.Capacity, "F0") + " kg"));
                break;

            case CommandModule command:
                fields.Add(Field("Crewed", command.Crewed ? "yes" : "no"));
                break;

            case ControlModule control:
                fields.Add(Field("Torque", Number(control.Torque, "F0") + " N*m"));
                break;

            case ReactionWheelModule wheel:
                fields.Add(Field("Torque", Number(wheel.Torque, "F0") + " N*m"));
                fields.Add(Field("Max momentum", Number(wheel.MaxMomentum, "F0") + " N*m*s"));
                fields.Add(Field("Power draw", Number(wheel.PowerDraw, "F0") + " W"));
                break;

            case BatteryModule battery:
                fields.Add(Field("Capacity", Number(battery.Capacity, "F0") + " EC"));
                break;

            case DecouplerModule decoupler:
                fields.Add(Field("Ejection force", Number(decoupler.EjectionForce, "F0") + " N"));
                if (vessel is not null && partIndex >= 0)
                    fields.Add(Field("Fired", vessel.IsDecouplerFired(partIndex) ? "yes" : "no"));
                break;

            case GimbalModule gimbal:
                fields.Add(Field("Range", Number(gimbal.Range * 180.0 / Math.PI, "F1") + " deg"));
                fields.Add(Field("Slew rate", Number(gimbal.SlewRate * 180.0 / Math.PI, "F1") + " deg/s"));
                fields.Add(Field("Response", Number(gimbal.Response, "F1") + " Hz"));
                break;

            case RcsModule rcs:
                fields.Add(Field("Torque per axis", Number(rcs.Torque, "F0") + " N*m"));
                fields.Add(Field("Exhaust velocity", Number(rcs.ExhaustVelocity, "F0") + " m/s"));
                fields.Add(Field("Arm length", Number(rcs.ArmLength, "F2") + " m"));
                fields.Add(Field("Mass flow", Number(rcs.MassFlow, "F3") + " kg/s"));
                break;

            case ThermalModule thermal:
                PartThermal t = thermal.Thermal;
                fields.Add(Field("Absorptivity", Number(t.Absorptivity, "F2")));
                fields.Add(Field("Emissivity", Number(t.Emissivity, "F2")));
                fields.Add(Field("Heat capacity", Number(t.HeatCapacityJPerK, "F0") + " J/K"));
                fields.Add(Field("Max skin temp", Number(t.MaxSkinTemperatureK, "F0") + " K"));
                fields.Add(Field("Reference radius", Number(t.ReferenceRadiusM, "F2") + " m"));
                if (t.IsAblative)
                {
                    fields.Add(Field("Ablator mass", Number(t.AblatorMassKg, "F1") + " kg"));
                    fields.Add(Field("Ablation onset", Number(t.AblationOnsetK, "F0") + " K"));
                    fields.Add(Field("Ablation enthalpy", Number(t.AblationEnthalpyJPerKg / 1e6, "F1") + " MJ/kg"));
                }

                fields.Add(Field("Exposure axial", Number(t.ShieldedExposure, "F2")));
                fields.Add(Field("Exposure lateral", Number(t.LateralExposure, "F2")));
                break;
        }

        return new PartModuleDescription(title, fields);
    }

    private static PartModuleField Field(string label, string value) => new(label, value);

    private static string Number(double value, string format) =>
        value.ToString(format, CultureInfo.InvariantCulture);
}
