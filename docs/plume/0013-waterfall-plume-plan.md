# 0013 尾焰改走 Waterfall 式分层参数化：计划（v1，待执行）

- 状态：**执行计划**（2026-12-15 用户拍板方向：实时解算做不到，按 KSP Waterfall 模组的原理重做尾焰）
- 关联：`docs/adr/0008-runtime-gpu-plume-solver.md`、`0009`、`0010`、`docs/0011-plume-motion-plan.md`、`docs/0012-plume-pressure-response-plan.md`（本计划取代 0012 的路线）
- 参考源码（已抓取，`_scratch/waterfall-ref/`，gitignore）：
  - <https://github.com/post-kerbin-mining-corporation/Waterfall> `Source/ShaderLab/Additive Dynamic.shader`
  - `Source/ShaderLab/Additive Volumetric.shader`、`Additive Cones Volumetric.shader`
  - `GameData/Waterfall/Templates/waterfall-kerolox-lower-1.cfg`
  - `Source/Waterfall/EffectControllers/AtmosphereDensityController.cs`、`Source/Waterfall/Settings.cs`

---

## 0. 一句话结论

尾焰不再由运行期 3D 解算产生形态，而是**每台发动机画 4 层锥形网格**（模板里的第 5 层 `shock` 仅占位，不参与 draw 也不再提供振幅），每层用一条「环境密度 → 参数」曲线驱动亮度、falloff、噪声、颜色和淡入淡出，顶点半径由 `PlumeOutline` 的物理边界驻波给出；片元用 UV 轴向渐变 + Fresnel 伪体积 + 滚动噪声做加性发光，马赫盘由 `R/R_e = 1 + g·x/R_e + A·sin(2πx/λ)·e^(−x/L_d)` 表现。气压响应是**每帧瞬时**的，成本是 4 次锥体 draw，没有 compute、没有 3D 纹理、没有重播。

求解器路径保留在 `--plume-solver` 后面做对照，默认改为 `waterfall`。

---

## 1. Waterfall 的实际原理（按抓到的源码，不凭印象）

### 1.1 结构：一个 EFFECT = 一个锥形网格 + 一个加性材质

`waterfall-kerolox-lower-1.cfg` 的模板把煤油机拆成这些独立 `EFFECT`（每个都是一个 `fx-cylinder`，`scaleOffset = 0.25,4,0.25`）：

| EFFECT | 作用 | 关键曲线（d = 环境密度） |
| --- | --- | --- |
| `redVacEffect` | 真空红色外鞘 | `_ExpandLinear`: d0→28、0.2→15、0.5→6、0.7→1、1→0；`_Brightness` 乘 `d`: 0→1、0.5→0.5、0.8→0 |
| `blueVacEffect` | 真空蓝色内芯 | 各自一套膨胀/亮度/噪声曲线 |
| `redMidEffect` | 中层橙红 | 在 d≈0.2–0.5 最亮，d→1 淡出 |
| `plume` / `wisp` | 主尾焰 / 絮流 | 噪声与亮度曲线 |
| `shock1` | 激波串 | 独立小锥，按密度阈值淡入淡出 |

**整条尾焰只读一个标量**：`AtmosphereDensityController` 返回 `atmDensity^0.5128`（`Settings.AtmosphereDensityExponent`），真空 0、海平面 1。所有 `FLOATMODIFIER`/`COLORMODIFIER`/`SCALEMODIFIER` 都拿这个 d 查自己的关键帧曲线。

### 1.2 顶点：沿法线做解析膨胀

`Additive Dynamic.shader` 的 `vert`：

```hlsl
float arg = -dot(v.vertex, axis);
float value = _ExpandOffset
            + _ExpandLinear * arg
            + _ExpandSquare * arg * arg
            + _ExpandBounded * (1 - exp(-3 * arg));
v.vertex.xyz += normal * value;
```

- `axis` 是排气方向；`arg` 是从喷口往后的距离（模板里网格局部 -Y）。
- 膨胀量完全由 d 的曲线决定 → **气压变化 = 下一帧顶点位置变化，零延迟、连续**。
- 法线按 `normalize(normal + d(value)/d(arg) * axis)` 重算，Fresnel 才不会错。

### 1.3 片元：UV 渐变 + Fresnel 伪体积 + 噪声

```hlsl
float fade = pow(min(1, (1 + _FalloffStart) * uv.y), _Falloff);
float rim  = smoothstep(0, 1, abs(dot(normal, viewInPlane)));
float4 tint = lerp(_EndTint, _StartTint, pow(fade * (rim * 0.5 + 0.5), _TintFalloff));
float noise = lerp(tex2D(_MainTex, uv * _Tile + _Speed * _Time).rgb, 1, fade);
fade *= smoothstep(0, _FadeIn, plumePos);                     // 头部淡入
fade *= max(0, saturate(viewdot) - max(0, (fOut + plumePos - 1) / fOut)); // 尾部淡出
fade *= 1 - _SymmetryStrength + _SymmetryStrength * pow(cos(_Symmetry * π * uv.x), 2);
o.Emission = clamp(tint * pow(rim, ...) * fade * noise * _Brightness, 0, _ClipBrightness);
```

- 混合 `Blend One One`、`ZWrite Off`、`ZTest LEqual`、`Cull OFF`，所以是**双面加性**：前后壳都画，天然叠出「厚度」。
- 没有逐样本体积积分；透视上的体积感来自 Fresnel（掠射边缘亮、正对中心暗）+ 双面叠加 + 噪声。
- 纹理是滚动噪声（`u` 绕周向、`v` 沿轴向），不是 3D 噪声。

`Additive Volumetric.shader` 是另一条可选路线：解析椭球/锥求交 + **4 点 Gauss-Legendre** 沿视线积分 + 与场景深度裁剪。模板默认没用它。本计划按模板的实际做法（Dynamic），体积感不足时再选择性引入 Volumetric 的积分项（见 §9）。

---

## 2. 为什么这个方向能解掉 0012 的死结

| 需求（0012 原目标） | 求解器路线 | Waterfall 路线 |
| --- | --- | --- |
| 气压连续、无极、无缝 | 需要 ALE 重采样 + 伺服，实测失败 | 每帧查曲线，天然连续 |
| 迅速 | 慢放 30–170 s | 同一帧到位 |
| 保持现有效果 | 依赖场 | 颜色/分层按现有 `FuelType`/`PlumeShape` 重新调，不逐像素一致（用户已接受换原理） |
| 成本 | 16 步/帧 × 1 ms + 96 步体积积分 | 每台 3–5 次锥体 draw，零 compute |

---

## 3. 数据设计

### 3.1 每台发动机的状态

复用现有 `PlumeInstance`（`Position`、`Direction`、`Throttle`、`ExitRadius`、`Fuel`、`Nozzle`、`AtmosphericPressure`、`EmissionScale`、`Ignition`）和 `RocketPlume.ComputeShape`（给出 `CellLength`、`MachDiskPosition`、`PlumeLength`、`ExpansionTangent` 等）。**不新增模拟状态**。

### 3.2 曲线

```csharp
public readonly struct WaterfallCurve   // 关键帧按 d 升序，线性插值，端点夹住
{
    public float Evaluate(float density);
    public static WaterfallCurve Constant(float value);
}

public sealed class WaterfallLayer      // 一层 = 一套常量 + 曲线
{
    public string Name;
    public WaterfallCurve ExpandOffset, ExpandLinear, ExpandSquare, ExpandBounded;
    public WaterfallCurve Falloff, FalloffStart, TintFalloff, Brightness;
    public WaterfallCurve Fresnel, FresnelInvert, Noise, NoiseFresnel;
    public WaterfallCurve FadeIn, FadeOut, Symmetry, SymmetryStrength;
    public WaterfallCurve RadiusScale, LengthScale;       // 对应 MODEL scaleOffset
    public WaterfallCurve SpeedU, SpeedV, TileU, TileV;
    public WaterfallTint StartTint, EndTint;              // 颜色也按 d 插值
    public WaterfallCurve ClipBrightness;
    public float ShockResponse;                            // 物理边界波振幅对该层的缩放：core 1.0 / sheath 0.8 / haze 0.5 / glow 0
    public bool IsShock;                                   // 占位层：不产生 draw，物理振幅来自 PlumeOutline
}
```

`d = pow(clamp(p_atm, 0, 1), 0.5128)`（与 Waterfall 一致）。所有 `Evaluate` 纯函数、零分配、可 headless 测。

### 3.3 模板（每种燃料一套）

每种燃料 5 层模板（`core`、`sheath`、`haze`、`shock`、`glow`），但只画 4 层，`shock` 仅占位：

1. `core`：短、亮、低膨胀、噪声少，颜色最接近现有 `RocketPlume.Bands`。
2. `sheath`：长、较暗、膨胀大、噪声强，真空时张开成锥。
3. `haze`：最宽最暗的雾晕，让尾端没有硬轮廓。
4. `shock`（**不 draw**）：只为保持层序/`IsShock` 兼容而保留，`BuildDraws` 跳过它；马赫盘改由 `PlumeOutline` 给出的物理边界驻波表现，并在 shader 里按 4 个显式站位画轴线亮斑。
5. `glow`：喷口处一小段亮锥（`LengthScale` 很小），补喷嘴辉光。

颜色来源：可画层的 `StartTint` 取现有谱带色（`RocketPlume.Bands`/`BandColor`），`EndTint` 取冷却后的同族色；`shock` 不再有自己的颜色（不发 draw），边界波颜色由所在层的 tint 与压缩峰微白化给出。**不再接 `plumeSpectrum` 纹理**（那是解算路径的色度表），避免两套颜色系统打架；如后续要黑体温度曲线，再加。

### 3.4 每层推送常量（13 × vec4 = 208 B，与 GLSL push block 逐字节一致）

```csharp
[StructLayout(LayoutKind.Sequential)]
public struct WaterfallPlumeConstants
{
    public float4 Head;    // apex.xyz (render space), length m
    public float4 Dir;     // axis.xyz (unit), exitRadius m
    public float4 Cam;     // cameraPosition.xyz, time s
    public float4 Shape;   // legacy expansion terms (layout only)
    public float4 Optics;  // falloff, falloffStart, tintFalloff, brightness
    public float4 Fresnel; // fresnel, fresnelInvert, noise, spare (0)
    public float4 Fade;    // fadeIn, fadeOut, symmetry, symmetryStrength
    public float4 Motion;  // speedU, speedV, tileU, tileV
    public float4 Tint0;   // startTint.rgb (linear), clipBrightness
    public float4 Tint1;   // endTint.rgb (linear), noise seed / spare (0)
    public float4 Outline;         // A (signed), λ (m), g, L_d (m)
    public float4 ShockPositions;  // x1..x4 downstream station positions (m)
    public float4 ShockStrengths;  // S1..S4 station strengths (0..1)
}
```

208 B 超过 Vulkan 保证的 128 B（也超过常见实现的更低上限），但现有 `PlumeConstants` 已经是 160 B 并在启动时检查 `MaxPushConstantsSize`；沿用同样的显式检查，不够就抛异常而不是静默丢参数。`Outline = (A, λ, g, L_d)`：`confinement = smoothstep(5,200 Pa,p_atm·101325)`、`lipMixing = 0.08 + 0.10·min(|tanβ|,1)`、`A = clamp((tanβ−lipMixing)·λ/(2πR_e), ±0.45)·confinement·seaDamping`（`seaDamping = 1 − 0.45·smoothstep(0.55,1.0,p_atm)`，1 atm |A|≈0.23、0.3 atm 及以下不变）、`λ = max(shape.CellLength, 1e-3)`、`g = clamp(0.02 + 0.98·(1−p_atm)^3, 0.02, 1.0)`（三次曲线，无 `pr` 分支；海平面 0.02、0.3 atm≈0.36、0.1 atm≈0.73、真空 1.0）、`L_d = 2.5λ`；每层只把 A 乘 `ShockResponse`，λ/g/L_d/站位/强度共享。`ShockPositions` 首站取 `MachDiskPosition` 或 `0.55λ`，逐站 +λ；`ShockStrengths = clamp(shape.ShockStrength,0,1)·confinement·(1 − smoothstep(1,2,pr))`，超出 `visibleLength` 的站为 0。

---

## 4. 网格

- 一个共享网格：开口圆台（无端盖），局部 +Y 为轴、`y∈[0,1]`、半径 1。生成器默认 32 段 × 12 环 = 416 顶点、768 三角形；渲染器实际用 `Create(64, 48)` = 3136 顶点、6144 三角形，周向密度足够撑住 Gerstner 尖谷。
- 顶点属性沿用全局 `MeshVertex`（position=0、normal=1、uv=2、tangent=3）。`uv.x = 段/32`（周向），`uv.y = 环/12`（轴向）。
- 法线径向朝外；三角形按「从外侧看逆时针」缠绕（与全项目约定一致）。
- 生成器 `WaterfallMesh.Create(int segments, int rings)` 返回 `MeshData`，纯 CPU、确定性、可冒烟测。
- 每层通过 `RadiusScale`/`LengthScale` 与 Gerstner 振幅份额区分形态，不需要多套网格。

---

## 5. 着色器（新文件 `ShaderSources.WaterfallPlume.cs`）

### 5.1 顶点

输入 `MeshVertex`；push constants 见 §3.4。局部坐标 `p`：

```glsl
float arg = p.y;                                   // 0 喷口 → 1 尾端
float x = arg * length;                            // 喷口下游米数
float phase = 6.28318530718 * x / push.outline.y;
float theta = phase;                               // 负 Gerstner: phase = theta + q*sin(theta), q = 0.35
for (int i = 0; i < 4; i++) { float f = theta + 0.35 * sin(theta) - phase; theta -= f / (1.0 + 0.35 * cos(theta)); }
float waveProfile = cos(theta);                    // 相位 0 = 圆峰，pi = 尖谷
float nozzleRamp = smoothstep(0.0, max(push.outline.y * 0.08, 1.0e-4), x);
float wave = abs(push.outline.x) * waveProfile * exp(-x / push.outline.w) * nozzleRamp;
float meanRadius = 1.0 + push.outline.z * (x / exitRadius);
p.xz *= max((meanRadius + wave) * turbulent, 0.05);   // 片元用同一式重算 localRadius
vec3 world = apex + axis * (p.y * length)
           + right * (p.x * exitRadius)
           + up    * (p.z * exitRadius);
```

`head.w` 与 `dir.w` 由 CPU 按层乘好 `LengthScale` / `RadiusScale`（`length = max(shape.PlumeLength, plume.Length) × DisplayLengthGain × layer.LengthScale`，`DisplayLengthGain = 1.60`（2026-12-16 由 1.20 提高，见 decision-log §15）、`exitRadius × layer.RadiusScale`；LengthScale core 0.55 / sheath 1.35 / haze 1.60 / glow 0.10），着色器不再单独带缩放，push 为 **208 B**。`Outline = (A, λ, g, L_d)`、`ShockPositions`、`ShockStrengths` 在 push 里；`A` 每层乘 `ShockResponse`，λ/g/L_d/站位/强度共享。`push.shape` 的旧膨胀项仅为布局保留、shader 不再消费。`turbulent` 只来自 `plumeNoise` 的径向软边，没有 cos/方位/谐波/相位扰动（见 ADR-0011 §3.6）。`right/up` 由 axis 现算（朝上/朝下用参考向量兜底，避免 0009 §11.x 的 `cross(up, axis)` 除零）。输出 `vWorld`、`vUv`（`uv * (tileU, tileV)`）、`vAlong = arg`。

### 5.2 片元

1. 视图向量 `V = normalize(cam - vWorld)`，法线 `N` 用插值法线（径向）；`rim` 用 Waterfall 的平面化公式：
   `flow = normalize(cross(cross(axis, N), N)); view = normalize(cross(cross(V, flow), flow)); rim = smoothstep(0,1,abs(dot(N, view)))`。
2. `fade = pow(min(1, (1+falloffStart)*vUv.y), falloff)`；`tint = mix(endTint, startTint, pow(axial*(rim*0.5+0.5), tintFalloff))`，
   `axial = 1 - along`。**色温坐标不能挂 `fade`**：把尾部点亮（减小 falloff / fadeOut）会连带把整根柱子染成喷口那色，
   实测是一根死白的柱体（decision-log §15.2）。
3. 噪声：`texture(plumeNoise, vUv + vec2(speedU, speedV)*time)`（复用 `set 0 binding 16`），`noiseFactor = mix(tex.rgb, 1, fade)`；`_Noise` 控制纹理对比度。
4. 淡入/淡出：`fade *= smoothstep(0, fadeIn, along)`；尾部按 `fadeOut` 和 `rim` 收；周向对称 `cos(symmetry*π*u)`。
5. Fresnel 指数：`pow(rim, (1-noise+0.5*noiseAmt)*fresnel)` 与 `pow(rimInverted, ...*fresnelInvert)`。
6. 输出：`outColor = vec4(clamp(tint * rimTerms * fade * noiseFactor * brightness, 0, clipBrightness), 0.0)`；混合 `One/One`，不写深度。4 个显式站位在片元里叠加轴线软斑：`radialKnot = exp(-(r/0.28)^2) * (1 - smoothstep(0.55,0.95,r))`、`node = clamp(Σ S_i·exp(-((x-x_i)/(0.10λ))^2)·radialKnot, 0, 1)`，增益 2.5、白混 15%，只加亮度不加 draw。
7. 深度：管线开 `DepthTest = LEqual`、`DepthWrite = false`；再用 `sceneDepth`（MSAA 时 `sampler2DMS`，取 4 样本 min）做一档软交界淡出，避免与地面/机身形成硬切边（复用 `PlumeSceneDistance` 的写法，本文件自带一份，避免动旧着色器文件）。片元的 `localRadius` 用与顶点相同的物理边界驻波重算（`(meanRadius + wave) * turbulent`），径向衰减才贴着鼓包而不是光滑锥。
8. `CullMode = None`（双面）+ 片元乘 `WaterfallShellGain = 0.5`：每条视线穿过近壁与远壁两层，而平面化 Fresnel / 径向衰减 /
   轴向剖面都对法线符号对称，两层着色相同，所以 0.5 精确抵掉第二层。**不要再改回 `CullMode.Front`**：开放锥壳在
   "镜头沿轴从上游看"时整根壳全是正面，会被剔到一根不剩——这就是"尾焰在某些角度消失"的根因（decision-log §15.1）。

MSAA 变体：`Fragment(bool multisampledDepth)` 在 `#version 450` 后注入 `#define MSAA_DEPTH`，与现有尾焰着色器的做法一致。

### 5.3 为什么不用矩阵

`apex/axis/exitRadius/length` 已经足够把单位锥放到世界，少 64 B push、少一次 CPU 矩阵乘；相机相对坐标由场景层保证（`PlumeInstance.Position` 本来就是 render space）。

---

## 6. 渲染集成

- 新文件 `VulkanRenderer.WaterfallPlume.cs`：
  - `CreateWaterfallPlume()`：创建 mesh（`CreateMesh`）、管线（顶点/片元、`One/One`、深度 LEqual/不写、`CullMode.None`、`FrontFace.CounterClockwise`）、push range 208 B；复用 `_setLayout`（set 0 已含 `sceneDepth`、`plumeNoise`），不需要 set 1。
  - `RecordWaterfallPlumePass(scene)`：与现有 `RecordPlumeGlowPass` 同位置（粒子 pass 内、resolve 前），按 `Scene.PlumeStyle` 二选一；每台机按模板层数循环，逐层 push + draw，**零分配**。
  - `Dispose` 里销毁管线/mesh（mesh 走现有 `GpuMesh` 释放路径）。
- `Scene` 新增：

```csharp
public enum PlumeStyle { Waterfall = 0, Solver = 1 }
public PlumeStyle Plume { get; set; } = PlumeStyle.Waterfall;
```

- `PlumeSim`/ladder 的 `_displaySlots` 在 Waterfall 模式下**不创建/不推进**（省掉整段 compute），但对象仍存在以便 `--plume-solver` 切回。
- 头锥/马赫盘不再是独立 draw：`PlumeOutline.Compute(plume, shape, stationReach)` 用 `β = shape.ExpansionAngle`、`λ = shape.CellLength`、
  `confinement = smoothstep(5,200 Pa,p_atm·101325)`、`lipMixing = 0.08 + 0.10·min(|tanβ|,1)`、
  `A = clamp((tanβ−lipMixing)·λ/(2πR_e), ±0.45)·confinement·seaDamping`（`seaDamping = 1 − 0.45·smoothstep(0.55,1,p_atm)`）、
  `g = clamp(0.02 + 0.98·(1−p_atm)^3, 0.02, 1.0)`、`L_d = 2.5λ`
  给出 `Outline = (A, λ, g, L_d)` 与 4 个显式站位：`x₁ = MachDiskPosition` 或 `0.55λ`、`x_i = x₁+(i−1)λ`、
  `S_i = clamp(ShockStrength,0,1)·confinement·(1 − smoothstep(1,2,pr))`（超出 `stationReach` 为 0）。顶点/片元用负 Gerstner 包络
  `R/R_e = 1 + g·x/R_e + |A|·cosθ·e^(−x/L_d)·smoothstep(0, 0.08λ, x)`，其中相位 `2πx/λ = θ + q·sinθ`（q=0.35，牛顿 4 次）；
  相位 0 在出口即**圆峰**、`λ/2` 是**尖谷**，曲率比 `((1+q)/(1−q))²≈4.31`（实测 4.44）；已**删除 `posScale`**。片中在站位处叠轴线软斑；
  过膨胀 A<0（先收腰）、欠膨胀 A>0（先鼓出）；真空 `confinement=0` → `A=0、g=1、S=0`，半径单调变宽。
  core 的 `RadiusScale` 为 0.90（真空）→1.02（海平面），1 atm 的 `Dir.w` 略大于 `ExitRadius`；sheath/haze 的 `FadeIn` 减半。
  `MachDiskPosition` 不再用于摆小锥。
- 层长按 `max(shape.PlumeLength, plume.Length) × DisplayLengthGain × LengthScale`（`DisplayLengthGain = 1.60`，
  core 0.55 / sheath 1.35 / haze 1.60 / glow 0.10），层数上限固定（4 层 = 4 次 draw/台，`shock` 仅占位），
  `Scene.MaxPlumes = 8` 时最坏 32 次小 draw，可接受。

---

## 7. 文件级清单

### 新增

| 文件 | 内容 | 归属 |
| --- | --- | --- |
| `src/TSP.Render/Plumes/WaterfallPlume.cs` | `WaterfallCurve`、`WaterfallTint`、`WaterfallLayer`、`WaterfallTemplate`（每种燃料 5 层，shock 仅占位）、`WaterfallPlumeConstants`（13 vec4 / 208 B）、`BuildDraws`、`d = p^0.5128` | 模型 agent |
| `src/TSP.Render/Plumes/PlumeOutline.cs` | `PlumeOutline`（`Compute`/`Scaled`；`CellLength`、带符号 `Amplitude`、`Growth`、`DecayLength`、`MachDiskPosition`、`ExpansionAngle`、`ShockPositions`/`ShockStrengths`、`Confinement`） | 模型 agent |
| `src/TSP.Render/Plumes/WaterfallMesh.cs` | `Create(segments, rings)` → `MeshData` | 模型 agent |
| `src/TSP.Render/ShaderSources.WaterfallPlume.cs` | 顶点/片元 GLSL 字符串 + MSAA 变体 | 着色器 agent |
| `src/TSP.Render/VulkanRenderer.WaterfallPlume.cs` | 管线/网格创建、pass 记录、dispose | 渲染 agent |
| `docs/adr/0011-waterfall-plume-system.md` | 决策记录（含与 0012 路线的取舍、Waterfall 许可与引用） | 文档 agent |

### 修改

| 文件 | 改动 | 归属 |
| --- | --- | --- |
| `src/TSP.Render/Scene.cs` | `PlumeStyle` + `Plume` 属性 | 渲染 agent |
| `src/TSP.Render/VulkanRenderer.cs` | 管线字段、`CreateWaterfallPlume()`、销毁 | 渲染 agent |
| `src/TSP.Render/VulkanRenderer.Passes.cs` | `RecordPlumeGlowPass` 按 style 分流 | 渲染 agent |
| `src/ProjectTurtle/LaunchOptions.cs` / `Program.cs` | `--plume-style waterfall\|solver`（默认 waterfall） | 应用 agent |
| `src/ProjectTurtle/PlumeBench.cs` | 标题栏显示 style；`P` 切换；气压扫程直接看形态变化 | 应用 agent |
| `tests/ProjectTurtle.Smoke/Program.cs` | 曲线求值/端点、模板层数、常量打包、网格拓扑/法线/缠绕、d 单调性 | 测试 agent |
| `AGENTS.md` | 「火箭尾焰」段落改写：默认 Waterfall 式，求解器降为对照 | 文档 agent |
| `docs/0012-…-plan.md` | 顶部加一行：路线已被 0013 取代 | 文档 agent（或 lead） |

### 不动

`Engine/BRUTAL/`、求解器 compute 管线与 `PlumeSim.cs`/`PlumeLadder` 逻辑（保留为 `--plume-solver`）、粒子/透明/SSR/bloom 等无关 pass。

---

## 8. 验收

1. `dotnet build ProjectTurtle.sln` 0 警告 0 错误；`dotnet run --project tests/ProjectTurtle.Smoke` 通过。
2. 截图（`--plume-test --plume-focus 3 --frames 240 --screenshot ...`）：
   - `--bench-pressure 1`：海平面、过膨胀（A<0），第一胞先收腰再鼓出，尾端淡出后约 **3 个亮斑**；
   - `--bench-pressure 0.3`：`g≈0.36`、近匹配（|A| 约 0.03）、S 约峰值的 22%，仍保留弱亮斑；
   - `--bench-pressure 0.1`：欠膨胀（A>0、g≈0.73），`S=0`，**没有亮斑**；
   - `--bench-pressure 0.05 / 0`：`S=0`，**没有亮斑**；真空 `confinement=0` → A=0、g=1，轮廓随长度单调变宽；
   - 1 atm 像素宽度：出口圆峰 82/70 px ≥ 尖谷 64/58 px、下一圆峰 75/71 px，出口是局部最宽；波谷/波峰曲率比 4.44；
   - 扫程宽度序列（1 → 0 atm）：64/65/86/109/145/195/261/300/313/362 px，连续但非线性（低压端变化更快，不是台阶）；
   - 四档之间切换无跳变、无重播（同一进程扫程截图）。
3. 帧时：Waterfall 模式下不跑 plume compute（`--plume-sim-debug` 或帧时间对比），稳态 P50 不高于改动前；层数×机数 draw 不超预算。
4. 无 3D 体积纹理采样、无 compute dispatch 在默认路径。

---

## 9. 风险与回退

| 风险 | 概率 | 回退 |
| --- | --- | --- |
| 锥壳 + Fresnel 看起来扁、像贴片 | 中 | 先调 Fresnel/falloff/分层；仍不行则在 core 层引入 `Additive Volumetric` 的 4 点解析积分（已抓源码，独立着色器变体） |
| 多层叠加过曝 / 颜色脏 | 高 | 每层 `Brightness` 与 `ClipBrightness` 先低后调；用 `--frames` 截图对 1/0.3/0 atm 三档迭代 |
| 真空大扩散、穿插机体 | 中 | 真空 `A=0、g=1` 已是最宽单调扩散；必要时收 `g` 上限或截断可见长度 |
| 深度软交界与 MSAA 采样不一致 | 低 | 沿用现有 `PlumeSceneDistance` 的 4 样本 min 写法 |
| 208 B push 在目标设备不支持 | 低 | 启动检查 + 明确异常；必要时并进一个 uniform buffer（现有 `set 0` 有空位） |

---

## 10. 不做

- 不做运行期 CFD、不算定常解、不加载 `.plumeladder`（ladder 工具与资产保留但不再默认使用）。
- 不做尾焰照明（地面/机身照明仍不实现）、不做溅射粒子、不做真实折射。
- 不引入 Waterfall 的纹理/网格资产（许可与格式都不适合直接搬），只复刻原理与参数组织。
- 不删除求解器代码，等 Waterfall 路径验收后再单独决定是否移除。
