# 0011. 尾焰改用 Waterfall 式分层参数化（默认渲染路径）

- 状态：**已采纳（2026-12-15）**
- 日期：2026-12-15
- 关联：`docs/0013-waterfall-plume-plan.md`（执行计划）、`docs/0012-plume-pressure-response-plan.md`（被本方案取代的路线）、`docs/adr/0008-runtime-gpu-plume-solver.md`、`0009`、`0010`（求解器路径的历史）、`AGENTS.md` §1「火箭尾焰」「尾焰试验台」
- 参考源码（原理与参数组织，未引入其资产）：<https://github.com/post-kerbin-mining-corporation/Waterfall>
- 更新（2026-12-15）：马赫盘从「独立小锥 + 横向亮带」改为**物理边界驻波 + 4 个显式激波站位 + 湍流软边**（`PlumeOutline`），
  真空 `confinement=0` 时单调大扩散，每台 4 层 / 4 draw、push 208 B；见 §3.6、§3.7。

## 0. 结论先看

尾焰默认不再由运行期 3D 解算产生形态，而是**每台发动机只画 4 层**（`core` / `sheath` / `haze` / `glow`，最多 4 次 indexed draw）。
模板里仍保留第 5 层 `shock`，但它**不再产生 draw**，也不再提供振幅参数：它只是保持模板层序的占位，物理外形全部来自
新增的 `PlumeOutline`。每层是一个共享的单位开口锥，顶点按物理边界波做径向缩放（材质曲线仍控制亮度、颜色、衰减与噪声）；片元做 UV 轴向渐变、平面化 Fresnel 伪体积、
径向衰减与滚动噪声，`One/One` 加性混合、深度 `LEqual` 不写。马赫盘不再是独立的小锥、横向亮带或人为 cos 包络，而是
**喷流边界的物理驻波**：`R(x)/R_e = 1 + g·x/R_e + |A|·G(θ)·e^(−x/L_d)·smoothstep(0,0.08λ,x)`，其中 `G(θ)=cosθ` 是负 Gerstner 剖面、
相位 `2πx/λ = θ+q·sinθ`（`q=0.35`，牛顿 4 次），`β` 是喷口偏转角、`λ` 是激波胞长、
`A` 是带符号振幅、`g` 是湍流扩展率、`L_d` 是激波串衰减长度；边界波再叠加 4 个 CPU 解出的显式站位，着色器只在轴线附近
画高斯小亮结（σr=0.28R、σx=0.10λ、增益 2.5），见 §3.6/§3.7。`confinement = smoothstep(5, 200 Pa, p_atm)` 把驻波和站位
一起门控：真空里 `A=0、S=0、g=1`，半径在可见长度上单调变宽，没有收腰也没有亮结。
所有材质参数仍是「归一化大气密度 `d` → 标量」的曲线，`d = pow(clamp(p_atm, 0, 1), 0.5128)`；外形参数（β/λ/A/g/L_d/站位）则
每帧由 `RocketPlume.ComputeShape` 的物理量算出，所以气压变化在**下一帧**直接体现为顶点位置、鼓包间距与符号变化，
没有 compute、没有 3D 纹理、没有重播、没有重采样，也不因为激波而多一次 draw。

求解器路径没有删除，保留在 `--plume-style solver`（以及试验台 `P` 键）后面做对照；默认 `Scene.Plume = PlumeStyle.Waterfall`。

## 1. 背景：0012 的路线为什么没走通

0012 的目标是「气压怎么变，尾焰就无缝、无极、迅速地跟着变」。它选择的路线是在求解器上做快速定常解、场重采样与伺服：
保留运行期 3D Euler 解算，让气压变化时把旧场搬到新几何上，再用控制回路把边界条件拉过去。

失败的原因是结构性的，不是参数没调好：

1. **求解盒的几何是气压的函数**（盒长、半宽、可见长度都随环境压变化），而场是按固定网格存储的。气压一改，每个
   网格单元对应的世界坐标就变了，旧场只能被无插值地拉伸或压缩。去程拉伸一点、回程再压扁一点，反复扫程会累积扭曲。
2. **稳定需要时间**：现有代码只能在输入稳定 0.12 s 后用新域重新播种子、清空乒乓场（`ReseedSimSlot`）。连续扫程时
   永远等不到「稳定」，松手又会跳一下——这正好违反 0012 自己写的「无缝、无极」。
3. **成本与延迟**：求解器每帧只有 16 步的全局预算（5 台机各约 3 步），慢放倍率由预算决定；再叠加 96 步体积积分，
   气压响应不可能在一帧内到位。

结论：只要形态来自「固定网格上的场」，气压响应就绕不开重采样。0013 因此把方向改成**形态来自参数曲线**，见 §2。

## 2. Waterfall 的原理（按抓到的源码，不凭印象）

### 2.1 一个 EFFECT = 一个锥形网格 + 一个加性材质

Waterfall 的模板 `GameData/Waterfall/Templates/waterfall-kerolox-lower-1.cfg` 把煤油机拆成多个独立 `EFFECT`
（`redVacEffect`、`blueVacEffect`、`redMidEffect`、`plume`、`wisp`、`shock1` …），每个都是 `fx-cylinder`，带自己的
膨胀/亮度/颜色/噪声曲线。整条尾焰只读一个标量：`Source/Waterfall/EffectControllers/AtmosphereDensityController.cs`
返回 `atmDensity^0.5128`（指数在 `Source/Waterfall/Settings.cs` 的 `AtmosphereDensityExponent`），真空 0、海平面 1；
所有 `FLOATMODIFIER` / `COLORMODIFIER` / `SCALEMODIFIER` 都拿这个 `d` 去查自己的关键帧。

Waterfall 原模板把 `shock1` 也画成一个独立小锥（以及 `plume` 里的亮带）；我们第一版照做后，实测读起来是一条**硬亮带/一排白药片**，
与参考图要求的「轮廓鼓包 + 湍流软边」不符。因此本实现把激波折进**物理边界驻波**：不再有 shock draw，见 §3.6 与 §3.7。

### 2.2 顶点：沿法线做解析膨胀

`Source/ShaderLab/Additive Dynamic.shader` 的顶点阶段（简化引用）：

```hlsl
float arg = -dot(v.vertex, axis);
float value = _ExpandOffset
            + _ExpandLinear * arg
            + _ExpandSquare * arg * arg
            + _ExpandBounded * (1 - exp(-3 * arg));
v.vertex.xyz += normal * value;
```

膨胀量完全由 `d` 的曲线决定，所以「气压变化」就是「下一帧顶点位置变化」，零延迟、连续。法线按
`normalize(normal + d(value)/d(arg) * axis)` 重算，Fresnel 才不会错。

### 2.3 片元：UV 渐变 + Fresnel 伪体积 + 噪声

同一着色器的片元阶段做四件事：轴向不透明度渐变 `fade = pow(min(1, (1+_FalloffStart)*uv.y), _Falloff)`；
起点/末端色按 `fade` 与 Fresnel 混合；滚动噪声按 `uv * _Tile + _Speed * _Time` 采样（`u` 周向、`v` 轴向，是 2D 纹理）；
头尾淡入淡出与周向对称。混合 `Blend One One`、`ZWrite Off`、`ZTest LEqual`、`Cull OFF`，靠双面叠加与 Fresnel 产生「厚度」。

`Source/ShaderLab/Additive Volumetric.shader` 是另一条可选路线（解析锥求交 + 4 点 Gauss-Legendre 沿视线积分 + 深度裁剪），
模板默认没有使用；本 ADR 采用的是 Dynamic 路线。

## 3. 我们的映射

### 3.1 层与模板（`src/ProjectTurtle.Render/Plumes/WaterfallPlume.cs`）

每种燃料固定 5 层，顺序 `core`、`sheath`、`haze`、`shock`、`glow`（`WaterfallTemplates.LayerCount = 5`），但只有前四个（跳过 `shock`）会进入 draw：

| 层 | 作用 | 关键参数（d = 0 → 1） |
| --- | --- | --- |
| `core` | 短、亮、窄的内芯，唯一接近白热的部分 | 亮度 0.68→0.90（煤油基准），长度 ×0.55，半径 0.90→1.02 |
| `sheath` | 长、暗的外鞘，真空张开成锥 | 亮度 0.38→0.26，长度 ×1.35，半径 1.32→1.49 |
| `haze` | 最宽最暗的雾晕，让尾端没有硬轮廓 | 亮度约 0.09，长度 ×1.60，半径 1.42→1.68 |
| `shock` | **不产生 draw 的占位层**，只为保持模板层序/`IsShock` 兼容；物理外形改由 `PlumeOutline` 提供 | 无（`ShockResponse = 0`） |
| `glow` | 喷口处极短的亮环，补喷嘴辉光 | 长度 ×0.10，亮度 0.42→0.70，半径 0.78→0.64 |

`core` 的半径在海平面到 1.02（略宽于喷口）、真空收到 0.90；`sheath`/`haze` 的 `FadeIn` 减半（鞘 0.020–0.045、雾 0.05–0.08），
保证喷口 ramp 生效时基部亮度不会先掉下去。模板里的 `ExpandOffset/Linear/Square/Bounded` 曲线仍保留在结构里、`push.shape` 仍占布局，但 shader 已不再消费它们：
半径完全由 `PlumeOutline` 的物理边界波给出。`ShockResponse` 是每层对外形波的响应系数：core 1.0 / sheath 0.8 / haze 0.5 / glow 0，
让外鞘比内芯更「软」、喷口辉光保持圆形。`BuildDraws` 跳过 `IsShock` 层、不读它的任何参数，每帧只调用一次
`PlumeOutline.Compute`，再按 `ShockResponse` 缩放 `Outline.x`。五台燃料通过 `FuelProfile`（长度、亮度、噪声、谱带占比、色温偏移）区分：
氢氧最宽最蓝、煤油基准、甲烷略宽，固体最宽最噪最亮、自燃燃料更紧更粉。层数组是 `static readonly` 缓存，`For(fuel)` 直接返回共享引用；
这是 `BuildDraws` 能在帧路径零分配的前提（调用方不得修改）。

### 3.2 曲线与密度轴

```csharp
public readonly struct WaterfallCurve   // keyframes sorted by density, linear between keys, clamped outside
{
    public float Evaluate(float density);   // pure, allocation free
    public static WaterfallCurve Constant(float value);
}

public static float AtmosphereDensity(float pressureAtm) =>
    MathF.Pow(Math.Clamp(pressureAtm, 0.0f, 1.0f), AtmosphereExponent);   // 0.5128
```

`WaterfallCurve` 的构造会对**非升序**关键帧抛 `ArgumentException`；空构造是安全的全零常量（冒烟覆盖）。
`WaterfallTint` 是 `Start`（真空）/ `End`（海平面）的线性 RGB 插值，颜色全部由现有颜色模型算出：
`RocketPlume.Blackbody(kelvin)`（烟灰连续谱）与 `RocketPlume.BandColor(fuel)` / `RocketPlume.Bands(fuel)`（自由基谱带）按
燃料的谱带占比混合，没有引入第二套色度表。

### 3.3 每层推送常量（13 × vec4 = 208 B）

```csharp
[StructLayout(LayoutKind.Sequential)]
public struct WaterfallPlumeConstants
{
    public float4 Head;    // apex.xyz (render space), w = visible length m
    public float4 Dir;     // axis.xyz (unit), w = exit radius m
    public float4 Cam;     // cameraPosition.xyz, w = time s
    public float4 Shape;   // legacy expansion terms (layout only)
    public float4 Optics;  // falloff, falloffStart, tintFalloff, brightness
    public float4 Fresnel; // fresnel, fresnelInvert, noise, spare (0)
    public float4 Fade;    // fadeIn, fadeOut, symmetry, symmetryStrength
    public float4 Motion;  // speedU, speedV, tileU, tileV
    public float4 Tint0;   // startTint.rgb (linear), w = clipBrightness
    public float4 Tint1;   // endTint.rgb (linear), w = noise seed / spare (0)
    public float4 Outline;         // signed amplitude A, cell length λ (m), spreading g, decay L_d (m)
    public float4 ShockPositions;  // x1..x4 downstream station positions, metres
    public float4 ShockStrengths;  // S1..S4 station strengths, 0..1
}
```

`Unsafe.SizeOf<WaterfallPlumeConstants>() == 208`（冒烟断言）；偏移为 `Outline@160`、`ShockPositions@176`、`ShockStrengths@192`。
这超过 Vulkan 保证的 128 B，渲染器启动时检查 `maxPushConstantsSize`，不够就抛异常而不是静默截断。
`Outline=(A, λ, g, L_d)` 是边界波；`ShockPositions/ShockStrengths` 是 CPU 解出的四个显式站位。
旧的 `fresnel.w`（cos 包络振幅）与 `tint1.w`（cells）语义已删除，二者现在固定写 0、只保留布局；原因见 §3.7。

### 3.4 网格（`Plumes/WaterfallMesh.cs`）

共享单位开口锥：局部 `+Y` 为轴，`y ∈ [0,1]`，半径 1；`uv.x = segment / segments` 绕周向，`uv.y = ring / rings` 沿轴向；
法线径向朝外，切线 `(-sin, 0, cos, w = -1)`。缝顶点共享，所以
`Create(segments, rings)` 的顶点数是 `(rings + 1) * segments`、索引数是 `rings * segments * 6`
（默认 32×12 为 416 顶点 / 768 三角形；渲染器实际用 64×48，3136 顶点 / 6144 三角形，周向更密以撑住尖谷）。三角形按「从外侧看逆时针」缠绕，
与全项目 `FrontFace = CounterClockwise` 约定一致。每层只靠 `RadiusScale` / `LengthScale` 与 `ShockResponse`（边界波振幅份额）区分形态，不需要多套网格。

### 3.5 管线与 pass（`VulkanRenderer.WaterfallPlume.cs`）

- 一个 graphics pipeline：顶点 `MeshVertex`（position / normal / uv / tangent，法线属性声明但不消费，表面法线解析重建），
  片元读 `set 0` 的 `sceneDepth`（binding 10）与 `plumeNoise`（binding 16），**只用一个描述符集**。
- 混合 `One/One` 加性；`DepthTest = true`、`DepthCompareOp = LessOrEqual`、`DepthWrite = false`；
  `CullMode = Front`（只画背面壳，每个像素每层叠加一次）、`FrontFace = CounterClockwise`。
- 每层一次 `PushConstants(208 B)` + `DrawIndexed`；`BuildDraws` 把当帧可发光的层写进 `Span`，最多
  `MaxDrawsPerPlume = 4`（core / sheath / haze / glow；shock 是占位层，不发 draw），每台机零分配。pass 记录在粒子 pass 内、resolve 之前。
- Waterfall 模式下 `PlumeSim` 的 3D 显示图、compute 管线与梯级预热都不创建/不推进（`Program.cs` 对 solver-only 开关
  只提示一次并丢弃）；切到 `--plume-style solver` 才走原来的路径。

### 3.6 气压响应、显式站位与边界驻波

`PlumeOutline.Compute(in PlumeInstance, in PlumeShape, float visibleLength = 0)` 每帧每台机算一次（纯函数，零分配）：

1. `β = shape.ExpansionAngle`：欠膨胀（Prandtl-Meyer）为正，过膨胀（斜激波）为负；`λ = max(shape.CellLength, 1e-3)`。
2. `confinement = smoothstep(5, 200 Pa, p_atm·101325)`：几帕以下没有环境气体可以驻波，边界振荡和显式站位一起被门控。
3. `lipMixing = 0.08 + 0.10·min(|tanβ|,1)`（唇口湍流混合率），
   `A = clamp((tanβ − lipMixing)·λ/(2πR_e), −0.45, +0.45) · confinement · seaDamping`，其中
   `seaDamping = 1 − 0.45·smoothstep(0.55, 1.0, p_atm)`：只压高气压段，1 atm 为 0.55、0.3 atm 及以下为 1
   （1 atm `|A|` 从 ≈0.42 降到 ≈0.23）；
   平均包络增长 `g = clamp(0.02 + 0.98·(1−p_atm)^3, 0.02, 1.0)`：**只依赖环境压力、没有 `pr` 分支**，
   所以扫程是连续的三次曲线（海平面 0.02、0.3 atm≈0.36、0.1 atm≈0.73、真空 1.0），`L_d = 2.5λ`。
4. 站位：有马赫盘（`shape.MachDiskStrength > 0.005`）时 `x₁ = shape.MachDiskPosition`，否则 `x₁ = 0.55λ`；
   `x_i = x₁ + (i−1)·λ`；`S_i = clamp(shape.ShockStrength,0,1) · confinement · shockFade`，其中
   `shockFade = 1 − smoothstep(1.0, 2.0, shape.PressureRatio)`（四站等强，不额外衰减）：`pr` 从 1 到 2 连续压掉，
   0.3 atm（pr≈1.7）仍有约 0.22 的弱亮结，0.2 atm（pr≈2.5）已基本为 0，0.1 atm 及以下是 0；
   位置超过 `visibleLength` 的站强度置 0。`visibleLength` 为 0 时退回 `shape.CoreLength`。
5. `BuildDraws`：`displayLength = max(shape.PlumeLength, plume.Length) × 1.20`，`stationReach = displayLength × 1.35`，
   `layerLength = displayLength × layer.LengthScale(d)`（core 0.55 / sheath 1.35 / haze 1.60 / glow 0.10，
   1 atm 的鞘约 8.1 m）；`PlumeOutline.Compute(plume, shape, stationReach)` 后每层 `Scaled(layer.ShockResponse)`，
   只缩放 `A`（core 1.0 / sheath 0.8 / haze 0.5 / glow 0），`λ/g/L_d/站位/强度` 共享。
6. 着色器顶点与片元共用边界波（`x = a · jetLength`，`a` 为轴向参数）：

   ```glsl
   R(x)/R_e = 1 + g*x/R_e + abs(A)*cos(theta)*exp(-x/L_d)*smoothstep(0, 0.08*lambda, x)
   phase = 2*pi*x/lambda = theta + q*sin(theta),  q = 0.35  (4 Newton steps)
   ```

   负 Gerstner 剖面：相位 0 在出口、正好是**圆峰**（`dp/dθ=1+q`，被拉伸），`λ/2` 处是**尖谷**（`dp/dθ=1−q`，被压缩），
   所以喷口天然就是最宽处，不需要 `posScale` 正半周压制；曲率比 `|trough/crest|=((1+q)/(1−q))²≈4.31`。
   core 的 `RadiusScale` 是 0.90（真空）→1.02（海平面），1 atm 的核心 `Dir.w` 略大于 `ExitRadius`；sheath/haze 的
   `FadeIn` 减半（鞘 0.020–0.045、雾 0.05–0.08）。扩散宽度全程约 5.6×，低压端变化率天然更快（三次曲线），不是台阶。

   片元另在四个站位处叠加**轴线小亮结**：

   ```glsl
   nodeWidth = 0.10*lambda
   radialKnot = exp(-(r/0.28)^2) * (1 - smoothstep(0.55, 0.95, r))
   node = clamp(Σ S_i * exp(-((x - x_i)/nodeWidth)^2) * radialKnot, 0, 1)
   ```

   增益 2.5、白混 15%；径向项在轮廓前就归零，所以亮结是轴线上的软斑而不是横贯焰体的亮带。
   边缘噪声 `turbulent = 1 + (0.02 + 0.06·noiseAmount)·(lump − 0.5)` 只把轮廓磨软，不动 λ/相位/符号。

气压响应因此全在物理量上：`β` 决定 A 的符号与大小，`λ` 决定站位间距，`L_d` 决定衰减，`confinement` 决定有没有驻波，
`g` 决定平均变宽速度，`shockFade` 决定亮结还在不在。海平面 `g≈0.02`、`A≈−0.30`：出口几乎不再线性外扩，
第一胞先收腰再鼓出，尾端淡出后约 3 个亮结；0.3 atm `g≈0.36`、`A` 约 0.03、`S` 仍约为峰值的 22%；0.1 atm `g≈0.73`、
`A>0`、`S=0`（没有亮结）；真空 `confinement=0` → `A=0、S=0、g=1`，没有驻波和亮结，半径随 `x` **单调变宽**
（大扩散），不会出现任何收腰。全段随 `p_atm` 连续变化、**没有台阶**；宽度范围约 5.6×，低压端变化率更大是三次曲线的
自然结果。**不增加 draw、也不需要重采样。**

### 3.7 马赫盘为什么改成物理外形

第一版按 Waterfall 模板把激波画成沿轴的独立小锥，并在本体亮度上加 `cos^8` 的横向亮带；后来改成
`1 + amp·cos(2π(a·cells − 0.55))·gate(a)` 的外形包络。两次都不对：小锥/横向亮带与本体是两套轮廓，交叠处读成
**硬亮带**或白色药片；cos 包络虽然动了轮廓，但振幅来自 shock 模板的 d 曲线、相位与衰减是手调常数，读起来像规则波纹，
也不会在压力匹配点自然消失。

参考图与用户要求的是：边界随激波鼓出/收进、过膨胀先收腰、欠膨胀先鼓出、近匹配时几乎平滑、边缘有湍流软边。
这正是喷流边界驻波的标准形式，所以改成 `PlumeOutline`：`β` 来自 `RocketPlume.ComputeShape`（欠膨胀 PM、过膨胀斜激波），
`λ` 来自激波胞长，`A = (tanβ − lipMixing)·λ/(2πR_e)·confinement` 由唇口斜率匹配得到，
`g = clamp(0.02 + 0.98·(1−p_atm)^3, 0.02, 1.0)` 是平均包络增长，`L_d = 2.5λ` 控制激波串衰减。
符号天然正确：过膨胀 A<0（第一胞收腰），欠膨胀 A>0（第一胞鼓出），压力匹配时 `tanβ ≈ g` 让 A 接近 0；真空被
`confinement` 整段关掉，`g` 升到 1.0，轮廓单调张开。

单独的边界波还不够：观众要看到「激波在哪里」。所以再由 CPU 解出 4 个显式站位（首站取马赫盘或 0.55λ，逐站加 λ），
着色器只在轴线附近画高斯软斑（σr=0.28R、σx=0.10λ、增益 2.5）。它们是**解析近似**的驻点位置，不是真实激波求解；
亮结是软斑，不写深度、不加额外 draw。旧的 `ShockCells`、`fresnel.w` amp、`tint1.w` cells 断言与 8-draw 断言随之删除。

使用中用户又反馈：**海平面出口比下游第一道激波处还细**，与参考图基座（实测 79/63 px ≥ 70/61、63/59、57/48）相反。
第一次修正把 `g` 在过膨胀时降到 0.02、`A` 改用唇口混合率 `lipMixing`，并在 shader 里对 `A<0` cap 到 `R/R_e ≤ 1.0`、
喷口后 0.5–0.9 m ramp，core `RadiusScale` 海平面提到 1.02；出口宽度的问题解决了。

第二次反馈是**扫程不匀、大扩散时仍有马赫盘**。根因是第一次修正留下了两处不连续：`A<0` 的硬 cap/分支 ramp 在 `A` 过零处
有台阶；`S` 只乘 `confinement`，所以 0.1 atm/真空那种大扩散仍画着亮结。修正为：
1. 撤掉硬 cap 与分支 ramp，改 `posScale = smoothstep(−0.20, 0, A)`：只连续衰减正半周，负半周保留，`A` 过零连续；
2. `g` 改成 `0.02 + 0.98·(1−p_atm)^3`：只依赖环境压力（不再用 `pr` 分支），扫程是一条三次曲线，
   海平面 0.02、0.3 atm≈0.36、0.1 atm≈0.73、真空 1.0；
3. `S` 乘 `shockFade = 1 − smoothstep(1.0, 2.0, pr)`：`pr` 从 1 到 2 连续淡出，0.2 atm（pr≈2.5）已基本没有，
   0.1 atm/0.05 atm/真空为 0；
4. `A` 的唇口匹配改用 `lipMixing`，不把平均变宽算进斜率条件，符号与过零都连续。

**为什么不能用「每步 <20%」作为判据**：连续扫程时每帧的气压步长取决于扫描速率和帧时，局部每步变化小并不代表整体均匀；
硬分支/硬 cap 只要在 `A` 过零或 ramp 端点存在，就会在某个瞬间产生可见台阶。必须在公式层面保证连续，而不是限制每步幅度。
宽度范围约 5.6×，低压端变化率更大是三次曲线的自然结果，不是台阶。

第三次反馈：出口宽度对了，但波形仍是正弦式的**对称峰谷**，参考图要的是**出口圆峰 + 半波长尖谷**。正弦 `cos` 的峰谷曲率相同，
做不到「出口宽而圆、下游迅速收窄」；上一次的 `posScale` 只是把正半周压平，峰谷仍对称。改用**负 Gerstner**：
`G(θ)=cosθ`、`phase = θ + q·sinθ`（`q=0.35`，牛顿 4 次），相位 0 在出口、`λ/2` 在尖谷；包络用 `|A|`，
`x=0` 天然是圆峰，因此**删除 `posScale`**。曲率比 `((1+q)/(1−q))²≈4.31`（实测约 4.4）；1 atm 像素验收为
出口 83/75 px ≥ 尖谷 62/58、下一圆峰 78/75。网格从 64×24 提到 **64×48**（3136 顶点 / 6144 三角形），
周向密度才撑得住尖谷。Gerstner 仍是**显示剖面**，不是真实激波面。

第四次反馈：海平面波幅过大。1 atm 的 `|A|` 已到 ≈0.42（接近 ±0.45 clamp），波谷过深、整条焰读起来像「锯齿」。
加 **海平面阻尼** `seaDamping = 1 − 0.45·smoothstep(0.55, 1.0, p_atm)`，只在高气压段生效：
1 atm 从 ≈0.42 降到 **0.23**（Hydrolox 实测 −0.419→−0.230），0.3 atm / 0.1 atm / 真空完全不变。
1 atm 像素验收相应从出口/尖谷 83/62 px 变为 **82/64 px**（出口略收、尖谷略宽），峰/谷/下一峰的层级不变。

## 4. 为什么这解决了 0012 的气压响应

| 需求 | 0012 / 求解器路线 | Waterfall 路线 |
| --- | --- | --- |
| 连续、无极、无缝 | 需要 ALE 重采样 + 伺服，实测失败 | 每帧查曲线，天然连续，无状态 |
| 迅速 | 慢放 30–170 s，稳定还要 0.12 s | 同一帧到位 |
| 反复扫程不累积扭曲 | 旧场被反复拉伸/压扁 | 无场可扭曲 |
| 成本 | 16 步/帧 × 1 ms + 96 步体积积分 | 每台最多 4 次小 draw，零 compute |
| 保持现有效果 | 依赖场 | 分层颜色与形状按现有燃料/谱带模型重调（已接受换原理） |

## 5. 取舍与已知限制

- **没有实时解算**：网格尺度以下的涡、激波/剪切层干涉、真实马赫盘都不再计算。马赫盘是轴对称边界驻波 + 4 个解析站位的近似：
  半径只是 `x` 的单值函数，站位是解析近似，亮结是着色器里的软高斯斑，没有真实激波面、没有三维结构/剪切层；
  `λ` 与 `CellLength` 同源，但不保证与 `MachDiskPosition` 等解析量逐点一致；`A/g/L_d/S` 是解析式加经验系数，不是逐条激波求解。
  **负 Gerstner 剖面（`G(θ)=cosθ`、`p=θ+q·sinθ`、`q=0.35`）是显示剖面，不是真实激波面**：
  它只保证出口圆峰/半波长尖谷的形状与曲率比，没有对应的真实边界层/激波物理；站位位置与强度也不由它推导。
- **没有尾焰照明、没有折射**：尾焰不照亮地面/机身；Waterfall 路径也没有求解器 pass 的屏幕空间热扰动（`Distortion` 只对
  solver 路径有意义），只有对着深度图的 0.05 m 软交界淡出。
- **Bloom 会放大尾焰**：加性多层叠加容易过曝，所以每层带 `ClipBrightness`（1.0–1.9）且基础亮度压得较低；
  调参时优先改 `Brightness` / `ClipBrightness`，不要靠提高曝光。
- **层数预算**：每台 ≤ 4 draw，`Scene.MaxPlumes = 8` 时最坏 32 次小 draw；`Cull Front` 只画一层壳，
  `Additive Volumetric` 的解析积分没有启用，所以体积感来自 Fresnel + 径向衰减 + 层叠，而非真实积分。边界驻波与
  4 个站位软斑都不占 draw；调大 `A` 或站位强度只改轮廓/亮度，不会加成本。
- **锥壳近似**：片元用「投影像平面内到轴的距离 / 局部半径」伪造径向厚度，轮廓与真实气柱不是同一件事；
  掠射角与层间遮挡关系是艺术近似。
- **曲线域只有 0–1 atm**：`NozzleParameters` 只认识 0..1 的归一化环境压，超过 1 atm 直接夹住；燃料/层参数是手工标定的，
  不是从文献谱线反推的。
- **208 B push constants**：超过 128 B 保证值（也超过常见 256 B 以下的实现下限），目标设备若不支持会在启动时报错；
  回退方案是并入 `set 0` 的 UBO（未实现）。
- 求解器路径保留，但它的资产（`.plumeladder`、梯级目录）与 `--plume-bake` 只影响 `--plume-style solver` 的运行；
  默认路径不加载它们。Waterfall 的纹理/网格资产没有引入，只复刻了原理与参数组织。

## 6. 验收

```powershell
dotnet build ProjectTurtle.sln
dotnet run --project tests/ProjectTurtle.Smoke
```

冒烟覆盖（纯 CPU，无 GPU，退出码即结果）：曲线端点/插值/Constant/空构造/非升序拒绝、`AtmosphereDensity` 的
0→0 / 1→1 / 0.25→pow(0.25,0.5128) / 越界夹住 / 单调性、五种燃料各 5 层与曲线有限性、`core.brightness(1) > sheath.brightness(1)`、
`shock.IsShock` 仅一个且不产生 draw（`MaxDrawsPerPlume == 4`，`BuildDraws` 在 1 / 0.5 / 0.3 / 0 atm 都返回 4 个 draw、
apex 不偏移、`Outline.x = A × ShockResponse`、λ/g/L_d/4 个站位/4 个强度各层完全相同、1 atm 鞘长 > 7 m、
1 atm core `Dir.w ≥ ExitRadius` / 真空 core `Dir.w < ExitRadius`）、
`PlumeOutline` 五档（1 / 0.5 / 0.3 / 0.1 / 0 atm：λ>0、|A|≤0.45、g∈(0,1]、L_d=2.5λ；g 三次曲线且随 p 下降单调、
1 atm<0.05 / 0.1 atm>0.6 / 真空=1.0；x₁ 为马赫盘或 0.55λ、x_{i+1}−x_i=λ、
S_i=clamp(ShockStrength,0,1)·confinement·(1−smoothstep(1,2,pr)) 且超出 visibleLength 为 0；1/0.3 atm 有弱亮结、
0.2 atm 已明显衰减、0.1/0.05/真空为 0；
过膨胀 A<0、欠膨胀 A>0、0.3 atm |A|<0.05；confinement 随气压单调；真空 confinement=0、A=0、S 全 0、λ 最长，
且 32 点半径单调不减）、`PlumeOutline.NegativeGerstner`（相位 0→+1 圆峰、π→−1 尖谷、2π→+1；
牛顿解残差 <1e-4、与独立 cos(θ) 解一致；q 夹取 [0,0.95]；中心差分曲率比 |trough/crest| 3.5–5.0，解析 4.31）、
海平面 `seaDamping`（Hydrolox 1 atm |A| 0.20–0.26、等于未阻尼的 55%；0.3 atm 与未阻尼差 <0.06；0.1 atm A>0、真空 0）、
`Unsafe.SizeOf<WaterfallPlumeConstants>() == 208`（Outline@160 / ShockPositions@176 / ShockStrengths@192）、
tint 非负有限、`Cam.xyz` 等于传入相机、`WaterfallMesh.Create(32,12)` 的 416 顶点 / 2304 索引 / 索引范围 / 单位外法线 / uv / 缠绕。

画面验收（同一进程内扫程，确保无跳变、无重播）：

```powershell
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --frames 240 --bench-pressure 1   --screenshot _scratch/plume-1atm.png
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --frames 240 --bench-pressure 0.3 --screenshot _scratch/plume-03atm.png
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --frames 240 --bench-pressure 0.1 --screenshot _scratch/plume-01atm.png
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --frames 240 --bench-pressure 0   --screenshot _scratch/plume-vac.png
```

期望：1 atm 过膨胀（`A≈−0.23`）——第一胞先收腰再鼓出，尾端淡出后约 **3 个亮结**，出口是圆峰（像素宽度 82/70 px）
≥ 尖谷 64/58、下一圆峰 75/71；0.3 atm 近压力匹配——轮廓接近平滑；0.1 atm 欠膨胀（`A>0`、`S=0`）——**没有亮结**；
0 atm 真空（`confinement=0、A=0、g=1`）——也没有亮结，轮廓随长度单调变宽、没有收腰。
默认路径不应出现 compute dispatch 或 3D 体积纹理采样；帧时对比可用 `--plume-style solver` 做 A/B。

## 7. 参考

- Waterfall（KSP 模组，原理与参数组织参考，未引入资产）：
  - 仓库：<https://github.com/post-kerbin-mining-corporation/Waterfall>
  - `Source/ShaderLab/Additive Dynamic.shader`、`Source/ShaderLab/Additive Volumetric.shader`
  - `GameData/Waterfall/Templates/waterfall-kerolox-lower-1.cfg`
  - `Source/Waterfall/EffectControllers/AtmosphereDensityController.cs`、`Source/Waterfall/Settings.cs`
- 本仓库：
  - 计划：`docs/0013-waterfall-plume-plan.md`
  - 实现：`src/ProjectTurtle.Render/Plumes/WaterfallPlume.cs`、`WaterfallMesh.cs`、`src/ProjectTurtle.Render/ShaderSources.WaterfallPlume.cs`、
    `src/ProjectTurtle.Render/VulkanRenderer.WaterfallPlume.cs`
  - 开关：`Scene.Plume`（默认 `PlumeStyle.Waterfall`）、`--plume-style waterfall|solver`、试验台 `P` 键
  - 历史：`docs/adr/0008-runtime-gpu-plume-solver.md`、`0009`、`0010`、`docs/0012-plume-pressure-response-plan.md`
