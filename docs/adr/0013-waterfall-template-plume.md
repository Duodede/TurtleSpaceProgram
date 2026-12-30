# 0013. 尾焰改为按 Waterfall 模板原样求值（真实模板数据 + Additive Dynamic 移植）

- 状态：**已采纳（2026-12-27）**
- 日期：2026-12-27
- 取代：`docs/adr/0011-waterfall-plume-system.md`（「Waterfall 式四层 + PlumeOutline 物理边界波」的仿制实现）
- 关联：`docs/plume/0013-waterfall-plume-plan.md`（旧计划，已被本 ADR 取代）、`AGENTS.md` §3.7
- 参考源码（只复刻原理与参数组织，不引入其资产）：
  - Waterfall：<https://github.com/KSPModStewards/Waterfall>（原 `post-kerbin-mining-corporation/Waterfall` 重定向），
    commit `c232b6722496ec991fa0c6fbd87b0ad694b8eb49`
  - ROEngines：<https://github.com/KSP-RO/ROEngines>，commit `c9a50adb0053b4cdb6e945bfba988bf93c3b856d`（模板与 `scale` 配对参照）
  - RealismOverhaul：<https://github.com/KSP-RO/RealismOverhaul>，commit `5297519fb47fda7acdb8a84a68107b5653ebcaed`
    （`Waterfall_Configs/_Templates/rowaterfall-srm-vac-1.cfg`，固体模板）

## 0. 结论先看

0011 的「Waterfall 式」是仿制：5 个手调层（core/sheath/haze/shock 占位/glow）+ `PlumeOutline` 的边界波/站位 + 自造的
长度增益，参数是拍脑袋调的。本次改成 **Waterfall 本尊的做法**：

- 模板 = Waterfall / RO 仓库里 `*Waterfall.cfg` 的 `EFFECTTEMPLATE`，由生成器
  `tools/WaterfallTemplates/extract_templates.py` 直接解析成 C# 数据 `src/TSP.Render/Plumes/WaterfallTemplateData.cs`（勿手改）。
- 每个 `EFFECT` 是共享的 `fx-cylinder` 等效网格（半径 1、长 1、局部 y∈[-1,0]、`uv.y=1` 在喷口）挂
  `Waterfall/Additive (Dynamic)`，顶点沿法线解析膨胀，片元用滚动噪声 + 平面化 Fresnel + 淡入淡出 + 变色渐变。
- 每帧对模板 `Evaluate`：控制器（atmosphereDepth / throttle / random=0.5）→ 修改器链（REPLACE/ADD/MULTIPLY/SUBTRACT，
  按 cfg 顺序）→ Hermite 曲线（Unity AnimationCurve 式，空曲线=0）→ 得到该效果当帧的标量/颜色/缩放/位置；
  亮度 `< 0.005` 的效果不画（`WaterfallTemplates.MinimumBrightness`）。
- 删除了 `PlumeOutline.cs` 与旧层表；`BuildDraws` 直接把最多 15 个效果打包成 12 个 vec4（192 B）push 常量交给移植的着色器。

## 1. 抓到的真实数据与选用表

`extract_templates.py` 列出 10 个模板（燃料类别 × 级段），每个模板带自己的 `ReferenceScale`（模板主柱在模板单位里的半径）与
GitHub permalink（`SourceUrl`）：

| 燃料 | Lower 模板（ReferenceScale） | Upper 模板（ReferenceScale） |
| --- | --- | --- |
| Kerosene | `waterfall-kerolox-lower-1` (0.21) | `waterfall-kerolox-upper-1` (0.22) |
| Hydrolox | `waterfall-hydrolox-lower-4` (0.75) | `waterfall-hydrolox-upper-1` (0.49) |
| Methalox | `waterfall-methalox-lower-raptor-1` (0.75) | `waterfall-methalox-upper-1` (0.46) |
| Hypergolic | `waterfall-hypergolic-UDMH-NTO-lower-1` (0.75) | `waterfall-hypergolic-UDMH-NTO-upper-1` (0.65) |
| Solid | `rowaterfall-srm-vac-1` (1.0) | `rowaterfall-srm-vac-1` (1.0) |

- 只保留 `fx-cylinder` + `Waterfall/Additive (Dynamic)` 的效果；模板里别的 shader / skinned mesh / 粒子 / 畸变锥 / 点光
  一律丢弃（本渲染器只做加性发光）。
- 丢弃模板里拼错的属性名 `_Fallof` / `_TintFallof`（Waterfall 运行时同样读不到）。
- `NoiseVariant` 按 cfg 引用的 `fx-noise-N` 记录（生成器里由模板里 `_MainTex`/噪声纹理名解析），着色器把共享
  `plumeNoise` 的单通道按该 variant 在 mod 的 `fx-noise-*.dds` 中实测的均值/标准差做仿射归一化
  （fx-noise-1..4：0.4267/0.0816、0.5855/0.0957、0.1259/0.0863、0.5831/0.0608）。
- `StartTint` / `EndTint` 在 cfg 里是 sRGB 颜色；KSP 在 Linear 色彩空间下由 Unity 把 Color 属性 sRGB→线性后再进 shader，
  所以生成器里线性化，渲染器全程在线性辐射度下工作。
- 液氢（`fuel == "Hydrolox"`）的暖色（R > B）tint 在生成器里按相对亮度重映射到蓝白冷色 `HYDROLOX_BLUE=(0.50,0.68,1.0)`
  （`tint_for_fuel`）：下层 lower-4 的结构（shock 锥、MainPlumeDyn 下游阶梯的马赫盘、48 m 长 MainPlume 的长尾焰）照搬，
  但保持液氢近乎无色偏蓝，不再出现海平面红/橙层。
- 随机控制器（`WaterfallController.Random`）在运行时按 0.5 求值（确定性），不做 `useRandomness` 的每帧抖动。

## 2. 运行时求值（`Plumes/WaterfallPlume.cs`、`WaterfallCurve.cs`）

- 大气密度轴：`d = pow(clamp(plume.AtmosphericPressure, 0, 1), 0.5128)`（`WaterfallTemplates.AtmosphereExponent`，
  对应 Waterfall 的 `Settings.AtmosphereDensityExponent`）。
- 模板选择：`Nozzle.AreaRatio ≥ UpperStageAreaRatio(25)` 选 upper，否则 lower；按 `Fuel` 分类。
- 顺序：base 值 → 依次应用每个修改器的控制器值（曲线求值或常量）与合成方式。
- 每个 draw 的打包（`BuildDraws(plume, time, cameraPos, destination)`，帧路径零分配）：
  - `unit = ExitRadius / template.ReferenceScale`（ROEngines 对每台机配的 `scale` 关系：RD-107 1.285×0.21 ≈ 0.27 m）；
  - 模板位置 `Position`（模板单位）乘 `unit` 得世界空间偏移（下游 = 喷口 + axis）；
  - `throttle = EffectiveThrottle × Ignition.Combustion`，`Brightness *= plume.EmissionScale` 后再做 0.005 剔除；
  - 时间基准用 Unity `_Time.x = seconds / 20`（`Scale.z`），`Seed` 进 `Scale.y`，`NoiseVariant` 进 `Fresnel.w`。
- 所有输出在打包前检查有限性，非有限值抛异常（由渲染器按「坏一台不坏一帧」记录并跳过该台）。

## 3. 着色器移植（`ShaderSources/WaterfallPlume.cs`）

- 顶点：`arg = clamp(-y, 0, 1)`，
  `expand = ExpandOffset + ExpandLinear·arg + ExpandSquare·arg² + ExpandBounded·(1−exp(−3·arg))`，
  `deriv = ExpandLinear + 2·ExpandSquare·arg + 3·ExpandBounded·exp(−3·arg)`；沿径向外法线膨胀并用导数重建法线
  （`normal/(sx,sz) − deriv/sy·axis` 归一）。模板的 -90°X 旋转与 `(right, up, downstream)` 轴映射在此折叠。
- 片元：滚动噪声 `uv + Speed·_Time.x + Seed` 乘 `Tile`；平面化 Fresnel（`plumeFlow`/`view` 投影，`rim`/`rim2`）；
  `g = min(1, (1+FalloffStart)·uv.y)`，`fade = g^Falloff`；`v = pow(fade·(rim·0.5+0.5), TintFalloff)`，
  `gradient = lerp(EndTint, StartTint, min(1,v))`；`noise = lerp(lerp(0.5, c, Noise), 1, fade)`；
  `fade *= smoothstep(0, FadeIn, plumePos)`（FadeIn=0 用 `step` 等价实现，避免 GLSL 退化）、尾切
  `fade *= max(0, saturate(viewdot) − max(0, (FadeOut+plumePos−1)/FadeOut))`、周向对称肋条；
  `Emission = clamp(gradient · pow(rim, (1−noise+0.5·Noise)·Fresnel) · pow(rim2, clamp((1−noise+0.5·Noise)·FresnelInvert, 0.001, 10)) · fade · noise · Brightness, 0, ClipBrightness)`。
  混合 `One/One`、不开剔除（`Cull OFF`）、深度 `GreaterOrEqual` 对 reversed-Z 场景深度、不写深度。
- 网格（`Plumes/WaterfallMesh.cs`）：开放圆柱 r=1、长 1；圆周接缝列**复制顶点**（每环 `segments+1` 个，u=0 与 u=1
  同位置）。共享接缝顶点时最后一格 u 从 (n−1)/n 插回 0，噪声贴图会被拉成从喷口斜出的一条亮直线（已修，冒烟锁
  每三角 u 跨度 ≤ 1/segments）。
- 唯一新增：对不透明场景深度的 5 cm 软淡出（防止尾焰硬切地面/船体），其余与参考逐行对应。

## 4. 校准与限制

- 模板 `_Brightness` 是给 KSP 的 HDR 相机调的；本渲染器在 exposure 0.7 + ACES 的白天很亮。`PlumeInstance.EmissionScale`
  作为全局增益注入 `Brightness`（Viewer 传 24，`BuildDraws` 夹到 0..64）。
- 生成器按名字丢掉三类效果（`DROPPED_EFFECT_NAMES`）：`throttleFX`（节流瞬态闪光，大号暖色空心锥，throttle<0.45 时出现，
  点火瞬态会扫过该区间）；`plume1`（贴在喷口平面的短空心反 Fresnel 筒，渲染成绕喷口硬边浮动光环/盘）；`plume1blue`
  （hydrolox-lower-4 的真空扩散层：SpeedX 116 / TileX 4 高速绕周滚动，真空下 ExpandBounded=15 把半径撑到十几米，
  在尾焰周围形成一圈旋转的蓝色扩散带——不符合物理的盘状光带）。去掉后喷口附近不再出现围绕喷管的环形物，
  真空只剩 `plume2` / `plume2-2` 的蓝色膨胀锥（SpeedX=0，不旋转），其余层原样保留。
- 真空尾焰稳定性（`STEADY_VACUUM_*`）：真空下 atmosphere 层的亮度曲线归零，`plume2` / `plume2-2` 就是整条尾焰；
  它们原本以 `_SpeedY = 70`（Unity `_Time.x = t/20` → 3.5 个纹理周期/秒）沿轴向滚噪声，且 `Noise` 3.0 / 4.97 的强对比
  直接进 Fresnel 指数和亮度，逐帧看起来飘忽闪动。生成器把液氢模板这两层的 `Noise` 改成 0.9、`SpeedY` 改成 10
  （几何/颜色/修改器曲线不动）——保留轻微的闪动让发动机看着确实在工作，但不再整体飘忽；
  冒烟测试锁住这两层在真空下 `SpeedY ∈ [4, 10]`、`Noise ∈ [0.5, 1]`。
- Viewer 删除了旧的喷口两枚加色 billboard 粒子（模板自带喷口亮层）；**保留**喷管内壁自发光内钟罩
  （`BuildEngineGlowMesh`，`EngineGlowColor=(1.35,1.75,2.35)` × `EngineGlowIntensity=2.4`，用户验收过的亮度）。
- 未做：模板的粒子/点光/畸变锥、`useRandomness` 抖动、KSP 调制器/水汽交互。

## 5. 验证

- `dotnet build TSP.slnx` 0 error。
- `tests/TSP.Render.Smoke`：新增曲线（Hermite/夹取/切线/极值）、密度轴、10 模板完整性（ReferenceScale/NoiseVariant/有限性/≤15）、
  模板名表、kerolox-lower-1 关键数值、修改器叠加顺序、模板选择与 RD-107 参照、`BuildDraws` 打包逐项、气压/油门响应、
  push 块 192 B 偏移、着色器文本、fx-cylinder 网格尺寸/缠绕、旧测试清理。全部通过（唯一失败的 USSA76 大气测试为改动前既有）。
- 目检：真空（hydrolox-upper-1，蓝白长羽流 + 内钟罩喷口亮光、无绕喷口光环）与 250 m 空中（hydrolox-lower-4 蓝色重映射后的
  马赫盘阶梯 + 长尾焰）稳态截图（`artifacts/screenshots/`，不入库）。