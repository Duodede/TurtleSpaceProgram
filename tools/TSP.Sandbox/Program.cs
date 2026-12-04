using System;
using TSP.Core.Numerics;
using TSP.Core.Orbital;

// ─────────────────────────────────────────────────────────────
// TSP Sandbox：数值体检台
// 不是游戏，只用来回答"我的数学对不对"。
// 每次改动 Core 的轨道部分，都应该跑一遍本程序，看数字有没有偏。
// ─────────────────────────────────────────────────────────────

const double EarthMu = 3.986004418e14;
const double EarthRadius = 6_371_000.0;

Console.WriteLine("TSP · 轨道数值体检");
Console.WriteLine(new string('=', 58));

// ── 1. 一条低地球圆轨道 ──────────────────────────────────────
double r1 = EarthRadius + 200_000.0;
double r2 = EarthRadius + 400_000.0;

var circular = new Orbit(new OrbitalElements(r1, 0.0, 0.0, 0.0, 0.0, 0.0), EarthMu);

Console.WriteLine($"\n[1] 低地球圆轨道 r = {r1 / 1000.0:F1} km");
Console.WriteLine($"    周期 T = {circular.Period:F1} s  ({circular.Period / 60.0:F2} min)");
Console.WriteLine($"    速度 v = {circular.StateAt(0.0).Speed:F3} m/s");
Console.WriteLine($"    近点 {circular.PeriapsisRadius / 1000.0:F1} km / 远点 {circular.ApoapsisRadius / 1000.0:F1} km");

// ── 2. 霍曼转移 Δv ──────────────────────────────────────────
double aTransfer = (r1 + r2) * 0.5;
double dv1 = Math.Sqrt(EarthMu / r1) * (Math.Sqrt(2.0 * r2 / (r1 + r2)) - 1.0);
double dv2 = Math.Sqrt(EarthMu / r2) * (1.0 - Math.Sqrt(2.0 * r1 / (r1 + r2)));
double timeOfFlight = Math.PI * Math.Sqrt(aTransfer * aTransfer * aTransfer / EarthMu);

Console.WriteLine($"\n[2] 霍曼转移 {r1 / 1000.0:F0} km → {r2 / 1000.0:F0} km");
Console.WriteLine($"    第一次点火 Δv = {dv1:F3} m/s");
Console.WriteLine($"    第二次点火 Δv = {dv2:F3} m/s");
Console.WriteLine($"    合计        Δv = {dv1 + dv2:F3} m/s");
Console.WriteLine($"    转移时间       = {timeOfFlight:F1} s  ({timeOfFlight / 60.0:F2} min)");
Console.WriteLine("    对照：地球 200→400 km 霍曼转移标准答案 ≈ 58.4 + 57.6 = 116 m/s");

// ── 3. 状态 ↔ 根数 往返 ─────────────────────────────────────
var eccentric = new Orbit(
    new OrbitalElements(12_000_000.0, 0.7, 0.5, 1.1, 0.4, 0.2),
    EarthMu);

OrbitState s = eccentric.StateAt(0.0);
Orbit rebuilt = Orbit.FromStateVectors(s.Position, s.Velocity, EarthMu);
OrbitState s2 = rebuilt.StateAt(0.0);

Console.WriteLine($"\n[3] 根数 ↔ 状态 往返");
Console.WriteLine($"    原始 : {eccentric.Elements}");
Console.WriteLine($"    反解 : {rebuilt.Elements}");
Console.WriteLine($"    位置误差 = {s.Position.DistanceTo(s2.Position):E3} m");
Console.WriteLine($"    速度误差 = {s.Velocity.DistanceTo(s2.Velocity):E3} m/s");

// ── 4. 长期传播漂移 ─────────────────────────────────────────
var longTerm = new Orbit(new OrbitalElements(7_000_000.0, 0.001, 0.0, 0.0, 0.0, 0.0), EarthMu);
double thirtyDays = 30.0 * 86_400.0;

OrbitState atStart = longTerm.StateAt(0.0);
OrbitState atThirty = longTerm.StateAt(thirtyDays);
double drift = atStart.Position.DistanceTo(atThirty.Position);

double completedPeriods = Math.Floor(thirtyDays / longTerm.Period);
double closureTime = completedPeriods * longTerm.Period;
double closure = atStart.Position.DistanceTo(longTerm.StateAt(closureTime).Position);

Console.WriteLine($"\n[4] 长期传播闭合性（近圆轨道）");
Console.WriteLine($"    30 天 ≈ {thirtyDays / longTerm.Period:F2} 个周期（非整数，本就不应回到起点）");
Console.WriteLine($"    {completedPeriods:F0} 个完整周期后返回误差 = {closure:E3} m");
Console.WriteLine($"    30 天时距出发点 {drift / 1000.0:F1} km（轨道直径 {2 * 6571.0:F0} km，属正常位置）");

// ── 5. 一次变轨的可视化核验 ─────────────────────────────────
Console.WriteLine($"\n[5] 变轨前后轨道要素");
OrbitState beforeState = circular.StateAt(0.0);
double transferSpeed = Math.Sqrt(EarthMu * (2.0 / r1 - 1.0 / aTransfer));
var after = Orbit.FromStateVectors(
    beforeState.Position,
    beforeState.Velocity.Normalized * transferSpeed,
    EarthMu);

Console.WriteLine($"    变轨前 : a={circular.Elements.SemiMajorAxis / 1000.0:F1} km  e={circular.Elements.Eccentricity:F5}");
Console.WriteLine($"    变轨后 : a={after.Elements.SemiMajorAxis / 1000.0:F1} km  e={after.Elements.Eccentricity:F5}");
Console.WriteLine($"    新轨道近点 {after.PeriapsisRadius / 1000.0:F1} km / 远点 {after.ApoapsisRadius / 1000.0:F1} km");
Console.WriteLine($"    变轨后速度 {transferSpeed:F3} m/s");

// ── 6. 双曲线逃逸轨道 ───────────────────────────────────────
var escape = new Orbit(new OrbitalElements(-10_000_000.0, 1.5, 0.0, 0.0, 0.0, 0.0), EarthMu);
OrbitState peri = escape.StateAt(0.0);
double localEscapeSpeed = Math.Sqrt(2.0 * EarthMu / peri.Radius);
double asymptote = Math.Acos(-1.0 / escape.Elements.Eccentricity) * 180.0 / Math.PI;

Console.WriteLine($"\n[6] 双曲线逃逸轨道  |a| = 10000 km, e = 1.5");
Console.WriteLine($"    近点半径 {peri.Radius / 1000.0:F1} km");
Console.WriteLine($"    近点速度 {peri.Speed:F1} m/s   （该处圆轨道 {Math.Sqrt(EarthMu / peri.Radius):F1} / 逃逸 {localEscapeSpeed:F1}）");
Console.WriteLine($"    超出逃逸速度 {peri.Speed - localEscapeSpeed:F1} m/s");
Console.WriteLine($"    渐近线方向 ν∞ = ±{asymptote:F2}°");
Console.WriteLine($"    1000 s 后距地心 {escape.StateAt(1000.0).Radius / 1000.0:F0} km");

// ── 7. 姿态能力体检 ───────────────────────────────────────
var ship = TSP.Core.Parts.VesselAssembly.Default();
var wet = ship.MomentOfInertia(1_500.0);
var dry = ship.MomentOfInertia(0.0);
double armTorque = ship.Thrust * ship.GimbalArm;

Console.WriteLine($"\n[7] 姿态能力（3 m 标准船：干重 {ship.DryMass:F0} kg / 满载 3500 kg）");
Console.WriteLine($"    质心高度 {ship.CenterOfMassHeight:F2} m   总长 {ship.Length:F1} m");
Console.WriteLine($"    惯量（满油）横轴 {wet.Transverse:N0} / 纵轴 {wet.Axial:N0} kg·m²");
Console.WriteLine($"    惯量（空箱）横轴 {dry.Transverse:N0} / 纵轴 {dry.Axial:N0} kg·m²");
Console.WriteLine($"    反作用轮 {ship.ReactionWheelTorque:F0} N·m（储能 {ship.ReactionWheelMomentum:F0} N·m·s）");
Console.WriteLine($"    RCS        {ship.RcsTorque:F0} N·m（流量 {ship.RcsMassFlow:F2} kg/s）");
Console.WriteLine($"    矢量        ±{ship.GimbalRange * 180.0 / Math.PI:F1}°，力臂 {ship.GimbalArm:F2} m");
Console.WriteLine($"    角加速度（满油）：滚转 {ship.ReactionWheelTorque / wet.Axial:F2} rad/s²" +
                  $"  俯仰 {ship.ReactionWheelTorque / wet.Transverse:F2}" +
                  $"  矢量满偏 {armTorque * ship.GimbalRange / wet.Transverse:F2}");
Console.WriteLine($"    轮子满力矩饱和时间 {ship.ReactionWheelMomentum / ship.ReactionWheelTorque:F2} s");

Console.WriteLine("\n" + new string('=', 58));
Console.WriteLine("体检结束。上面任何一项和手算不符，就不要往下写渲染。");
