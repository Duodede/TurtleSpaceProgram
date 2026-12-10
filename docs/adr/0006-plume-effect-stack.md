# 0006. 尾焰重构：离线烘焙的求解场 + 分层 effect 栈

- 状态：**提议，待确认**
- 日期：2026-12-10
- 关联：AGENTS.md「火箭尾焰（体积光）」「渲染侧已知限制」
- 证据：`_scratch/plume-audit/`（本轮实拍）、`_scratch/waterfall/`（Waterfall 上游源码快照）

## 1. 背景

### 1.1 现状实现（代码事实）

| 位置 | 内容 |
| --- | --- |
| `src/ProjectTurtle.Render/RocketPlume.cs`（721 行） | 喷管热力学解算（面积比→出流马赫、等熵出流、普朗特-迈耶/斜激波、激波胞长、马赫盘、混合长度）+ `PlumeConstants`（128 B push constant） |
| `ShaderSources.cs` L1115–1790（约 675 行） | 体积场 GLSL：`PlumeSample` 求局部密度/温度，`PlumeGlowFragment` 沿视线 **96 步**均匀 march 做发射-吸收积分，`PlumeDistortionFragment` 32 步算光学厚度。单次 `PlumeSample` 里 `PlumeNoise` 被调 5 次（湍流 3 + 丝状 2），每次 3 个八度 × 8 次 `hash` = **每次采样约 120 次 hash**，乘 96 步 ≈ **每像素 1.2 万次 hash** |
| `VulkanRenderer.Passes.cs` L476–532 | 每台发动机一个**面向相机的四边形**，`Draw(6,1,0,0)`，加性混合，画在粒子 pass 内（深度只读） |
| `MeshPrimitives.Plume` | **死代码**，只有冒烟测试在用（旧锥面方案残留） |

形态全部由**一个**物理场决定：包络半径、激波胞、马赫盘、温度、颜色、亮度都从 `PlumeSample` 一个函数出来。

### 1.2 实拍缺陷（本轮 4 工况 + 接地，1280×720）

1. **读作一团雾，不是喷流**：四台并排时糊成一团粉白雾云，无法分辨几台发动机。
2. **看不到激波胞**：海平面工况零结构；高空工况只有两个与周围无过渡的孤立白斑；马赫盘像"贴上去的高光"。
3. **根部没有亮核**：出口截面呈**圆角矩形/胶囊**（四边形端面的直接体现），喷口处没有贴体高温芯。
4. **末端一条硬切**：尾端是钝圆帽 + 一刀切平的边界；接地焰底部是一条完全平直的横线。
5. **颜色单一**：整根尾焰单一鲑鱼橙/灰粉/淡蓝白，无沿轴色温梯度、无径向核心-边缘差异。
6. **条纹伪影**：可见斜向网格抖动，以及**从喷口放射出的细条纹扇形**（最刺眼的一处非物理结构）。
7. **对场景零照明**：地面亮度全部来自场景自带点光与 bloom，尾焰本身不照亮任何东西。
8. **不参与反射**：尾焰画在粒子 pass 里，位于探针捕获与平面反射**之后**，所以尾焰永远不会出现在金属机身/地面的反射里。`PlumeTestScene.cs:109-114` 那句「chrome bench reflects the plumes through the probe」的注释与管线实际顺序不符。
9. 附带发现缺陷：`--plume-focus 4`（接地焰，轴向 −Y）在 `PlumeTestScene.cs:161` 因 `cross(up, axis)` 为零向量而**除零崩溃**。

### 1.3 Waterfall 的真实做法（已读上游源码，非推测）

`post-kerbin-mining-corporation/Waterfall`，`master`：

- **一台发动机 = 一叠 effect，不是一个体积。** `Templates/waterfall-kerolox-lower-1.cfg`（2532 行）里一台煤油下面级用了 **11 个 EFFECT**：`redVacEffect`、`blueVacEffect`、`redMidEffect`、`plume`、`wisp`、`shock1`、`throttleFX`、`EndFlame2`、`innerGlow`、`distort`、`engineLight`。每个 EFFECT = 一个 MODEL（几乎都是同一个 `Waterfall/FX/fx-cylinder`）+ 一个 MATERIAL（shader + 贴图 + 色/浮点参数）+ 若干个 MODIFIER。
- **形状是"单位圆柱 + 4 个顶点位移参数"**：`Additive Dynamic.shader` 里 `value = _ExpandOffset + _ExpandLinear·arg + _ExpandSquare·arg² + _ExpandBounded·(1−e^{−3arg})`，沿法线位移顶点并用导数重算法线。`arg` 就是轴向坐标。单位圆柱被 `scaleOffset = 0.25,4,0.25` 拉成 4 单位长。
- **"体积感"来自轴对称 fresnel**，不是真体积：先用 `plumeFlow = normalize(cross(cross(plumeDir, worldNormal), worldNormal))` 把流向投影到切平面，再 `view = normalize(cross(cross(viewDir, plumeFlow), plumeFlow))`，最后 `viewdot = |dot(worldNormal, view)|`。这样 fresnel 只随"视线与轴的夹角"变化，圆柱壳才会像轴对称的实心喷流。
- **噪声不是叠 alpha，而是改 fresnel 的指数**：`pow(rim, (1−noise+0.5·_Noise)·_Fresnel)`，所以看不到平铺贴图。参数取自真实模板：`_TileX=3`、`_TileY=1.588`、`_SpeedY=64.7`（**每单位时间滚 64.7 个 UV 单位，快到看不清单块噪声**）、`_Noise=9.33`、`_Falloff=3.13`、`_TintFalloff=0.51`。
- **颜色是轴向渐变 + 边缘修正**：`v = pow(fade·(rim·0.5+0.5), _TintFalloff)`，`Color = lerp(_EndTint, _StartTint, v)`；模板里 `_StartTint=(0.81,0.50,0.34)`、`_EndTint=(0.55,0.23,0.21)`。
- **末端靠"视角相关淡出"消掉硬切**：`fade *= max(0, saturate(viewdot) − max(0, (fOut+arg−1)/fOut))`。
- **`_Symmetry`**：`pow(cos(_Symmetry·π·uv.x), 2)` 把轴对称切成 N 瓣，做"棱纹"。
- **另有一个真体积变体** `Additive (Volumetric)`：解析求视线与椭球/抛物面的交点（`Si`/`Sbound`/`Stex`），然后**只取 4 点高斯-勒让德积分**（位置 0.0694/0.3300/0.6700/0.9306，权重 0.1739/0.3261/0.3261/0.1739），自己拿 `_CameraDepthTexture` 做 z-test（`ZTest Always` + `Cull Front`），入口淡入用积分形式的 `ssint`。柱面 UV 用 `atan2` 并**镜像**（`2·|u−floor(u+0.5)|`）消除接缝。
- **驱动全靠 controller + FloatCurve**：`atmosphereDepth`（= `atmDensity^exponent`）、`throttle`、`thrust`（归一化推力）、`mach`、`random`；MODIFIER 以 `REPLACE`/`MULTIPLY` 组合把曲线值写进 `_Brightness`、缩放、位置。**大气/真空是两套 effect 按密度曲线交叉淡入淡出，不是同一个几何形变。**
- `engineLight` 确认了"尾焰应作为光源照亮世界"这条也在这个方案里。

### 1.4 矢速Velctor 的路线（B 站 mid 38779232，签名「计算机图形/航天/科幻爱好者」）

他公开写下的技术栈（2025-07-15《基于流体动力学仿真的火箭尾焰特效》BV1bRuBzaEj8）：

> 简单展示了不同燃烧室室压、不同环境气压与光照条件(10-130000lux)下的初步效果。……只是初步整合了近五年断断续续研究的各种技术，如 **GPU流体模拟、PBR光谱渲染、体渲染** 等。

2024-02-13《Unity体积渲染YF77引擎尾焰启停特效测试》BV1u6421g7G7 补充：

> 在尝试**基于高超声速流体模拟**和**基于光谱计算的实时体积渲染**的尾焰特效，尝试支持**全段膨胀比**。

置顶评论承认流体算法来自另一位 UP「法式油炸薯条」（CFD 方向；其空间接口本轮返回 412，未取到细节）。

即：**可压缩（高超声速）求解器在 GPU 上算出喷流场，激波胞与马赫盘是解出来的；体渲染积分这个场；颜色来自光谱积分而不是 RGB 手调。**

从 2022 年那支 60 s 海平面 demo（BV1SP4y1P73m，YF-100/YF-77）的分镜帧（480×270，每片 10 帧）看，画面特征正好落在我们缺的那几条上：

1. 出口平面是**过曝的白蓝色亮核**，边界锋利；
2. 轴上有 **3–5 个规则间隔的亮点**（激波胞），逐个衰减；
3. 颜色沿轴**白蓝 → 黄 → 琥珀橙**有真实梯度；
4. 轮廓**起伏如绸缎**（桶状激波面），不是直锥；
5. 尾焰**照亮试验台结构与地面**（地面一大片暖色光斑 + 反射）；
6. 斜视角下内部柔软，但**外轮廓始终清晰**。

**局限**：只能看到低分辨率分镜帧，数不准激波胞数量与拓扑；求解器格式、网格与时间步长均未公开。所以下面借鉴的是**技术路线**，不是他的实现；凡涉及具体格式的地方都按我们自己的约束重做。

### 1.5 两条路线的对比

| | Waterfall（美术驱动） | 矢速Velctor（物理驱动） | 我们要走的路 |
| --- | --- | --- | --- |
| 形态来源 | 美术用 4 个扩张参数 + 曲线手调 | GPU 上解可压缩流 | **离线烘焙求解结果，运行期查表** |
| 激波胞 / 马赫盘 | 单独一层网格，靠 tiling 伪造 | 求解器解出来 | 求解器解出来，烘焙进贴图 |
| 颜色 | `_StartTint/_EndTint` 手填 | 光谱积分 | **光谱 LUT（CPU 烘焙，运行期查表）** |
| 运行时成本 | 极低 | 高（每台一套求解） | 低（3 次三线性采样 + 8 点求积） |
| 确定性 | 确定 | 时间推进，难保确定 | **确定**（求解在离线） |
| 主要风险 | 换发动机要重画模板 | 帧率与数值稳定性 | 烘焙成本与贴图内存 |

**结论：走"离线烘焙的物理场 + 轻量运行时"**。把矢速的"真形态"和 Waterfall 的"低开销 + 分层质感"各取一半——我们不需要在运行时跑 CFD，也不能接受美术手调的假激波。

## 2. 诊断：不真实的六个根因

| # | 根因 | 证据 |
| --- | --- | --- |
| R1 | **只有一层**。真实尾焰是 8–11 个形状/长度/颜色各不相同的层叠加；单层无论怎么调参都只能像雾 | 实拍 1；Waterfall 一台 11 个 effect |
| R2 | **轮廓与视线无关**。径向 `smoothstep` 软边不随视角变化，眼睛拿不到"这是个有厚度的柱体"的证据 | 实拍 2、3；Waterfall 用轴对称 fresnel |
| R3 | **末端硬切**。`axial = 1−smoothstep(0.72,1,u)` 只在最后 28% 压暗，且不随视角衰减 | 实拍 4 |
| R4 | **颜色来自被夹住的单一温度场**（`clamp(...,600,6000)` + `max(heated, chamber·0.45)`），轴向/径向都没有梯度 | 实拍 5 |
| R5 | **噪声参数化错了**。`q = vec3(lateral/exitRadius, …, x/exitRadius − scroll)` 在近轴处横向梯度爆炸 → 放射条纹；滚动 `time·(2+3·throttle)` 折合约 5 m/s，而真实排气 3000 m/s → 读作静态橘皮 | 实拍 6 |
| R6 | **96 步均匀 march** 在 MSAA 下留下台阶/斜纹；而 `PlumePressureOverAmbient` 是余弦波乘三层衰减，激波胞还没出屏幕就被洗平 | 实拍 2、6 |

结论：**问题不在参数没调好，而在渲染模型选错了。** 继续在这个单一场里加参数，最多是把"雾"调得更像"雾"。

## 3. 决策

**D1（核心）两条腿：近距离走体积（真场），远距离走分层网格（LOD）。** 体积负责"真"——激波胞、马赫盘、桶状轮廓、轴向色温；网格负责"快"——远景、低端机、以及烘焙贴图缺该工况时的兜底。一台发动机 = 体积场 + 一组 effect（网格层）。

**D2 体积场来自离线求解，运行期只做 8 点求积。** `tools/PlumeBake` 用二维轴对称可压缩 Euler 求解器（喷口边界条件取现有解析解给出的 `p_e/T_e/u_e/M_e`）在归一化网格上生成 (ρ, T, M)，按 (p₀, p_a, A_e/A_t) 参数表存成 KTX2 3D 纹理；运行期按 `log10(p_a)` 在相邻切片间插值，3 次三线性采样 + 8 点高斯-勒让德积分。**激波胞与马赫盘由求解器给出，不再有 `cos(2π·phase)`。** 逐像素从"96 步 × 120 次 hash"降到"3 次采样 + 8 点加权"。

**D2b 网格层用 Waterfall 的 *Dynamic* 手法**（表面 + 轴对称 fresnel + 噪声改指数 + `Cull None` 双层叠加），只在 LOD 切到网格时启用。

**D3 形状用"单位圆柱 + 4 个位移参数"**（`_ExpandOffset/_ExpandLinear/_ExpandSquare/_ExpandBounded`）。不引入外部模型资产，`PlumeMeshes` 程序化生成。

**D4 保留我们的物理求解器作为 controller。** Waterfall 的形态是纯美术曲线；我们有已验证的喷管解算（面积比→`M_e`→`p_e`、PM/斜激波、激波胞长、马赫盘、混合长度）。**物理决定层参数，美术决定层的质感**——这是比 Waterfall 更强的地方，不能丢。

**D5 参数走每帧 SSBO + 实例化，不走 push constant。** 单 effect 参数约 80–112 B，11 层 × 8 台 ≈ 88 个实例；push constant 保证只有 128 B，装不下。按（网格, 管线）合批后 4–6 个 draw call。复用粒子的 host-visible SSBO 模式，热路径零分配。

**D6 噪声用程序化可平铺贴图 + 柱面 UV 镜像。** 与 `IblMaps` 同风格，不引入二进制资产；`atan2` 柱面参数化 + 镜像消接缝。

**D7 尾焰当光源。** 每台贡献 1 盏点光（颜色 = 尾焰色，强度 = 质量流 × 油门），复用现有 `Scene.Lights` 路径。这是"真实"里最便宜的一条。

**D8 物理搬到 `ProjectTurtle.Sim`。** 喷管解算本来就不该在渲染层：`Sim` 是可 headless 的，而推力/Isp/质量流是飞控要用的量。渲染层只留"物理态 → effect 参数"的映射。

**D9 颜色改走光谱 LUT。** 把 `RocketPlume.Blackbody` 的 Tanner Helland RGB 拟合换成：CPU 启动期烘焙一张 `T → XYZ → 线性 sRGB` 的查找表（Planck 谱 × CIE 配色函数积分，再叠加各推进剂的谱带项）。这就是他能做出"氢氧偏蓝紫、煤油偏琥珀"而我们只能出单一橙的原因，成本是每个采样点一次纹理查找。

**D10 地形交互不烘焙，走"有效背压 + 壁面射流层 + 溅射粒子"。** 射流撞地是流场质变，不能靠裁剪，也不能把 `h` 塞进烘焙参数（五维爆掉、只能覆盖正撞）。用 `q_imp = 0.5·p₀·(d_e/h)²` 把撞击滞止压折算成**有效环境压**回灌现有求解器（尾焰自动变短变粗、马赫盘上抬），再用解析壁面射流层补"撞地后铺开"，最后用现有粒子系统出扬尘/溅射。详见 §11。

## 4. 目标分层

层序即绘制序（加性混合，顺序不影响结果，但影响调试可读性）：

| # | 层 | 作用 | 手法 | 物理来源 |
| --- | --- | --- | --- | --- |
| 1 | `core` | 高温贴体芯，最短最亮最白 | Dynamic，`_Fresnel` 低、`_Falloff` 高 | `ExitTemperature`、`T_e⁴` |
| 2 | `plume` | 主膨胀包络（真空里最长最宽） | Dynamic | `ExpansionTangent`、`PlumeLength` |
| 3 | `plumeAtmo` | 大气工况包络（与 2 交叉淡化） | Dynamic | `PressureRatio` |
| 4 | `wisp` | 稀疏丝状外层，破掉光滑边界 | Dynamic，高 `_Noise`、低 `_Brightness` | 混合长度尾部 |
| 5 | `shock` | **远景/兜底**的激波环（近景由烘焙场提供） | Dynamic，`_TileY = CellCount` | `CellLength`、`CellCount` |
| 6 | `machDisk` | **远景/兜底**的马赫盘 | Dynamic 或 billboard | `MachDiskStrength`、`MachDiskRadius` |
| 7 | `innerGlow` | 喷管内部/出口泛光，遮住"矩形出口" | Billboard additive | `ExitTemperature` |
| 8 | `endFlame` | 尾端残焰（视角相关淡出） | Dynamic，`_FadeOut` 大 | `MixingTangent` |
| 9 | `distort` | 热扰动 | Distortion，解析求交一次 | `Distortion`、光学厚度 |
| 10 | `light` | 照亮世界 | 点光（非几何） | 质量流 × 油门 |

`smoke` / 接地溅射**不在本期**：那属于粒子系统（`ParticleSystem` 已有），单独排期。

**两条腿的分工（决定每台发动机画什么）：**

- 近景（距相机 < `LodDistance`，默认 60 m）：**体积场**画形态与激波，网格只画 `core` / `innerGlow` / `endFlame` / `distort`。
- 远景：体积关掉，改用 `plume` / `wisp` / `shock` / `machDisk` 网格层（Waterfall 打法），成本与现在的粒子同量级。
- 切档用淡入淡出，不允许跳变。

## 5. 物理 → 视觉映射

| 视觉量 | 物理来源 | 映射 |
| --- | --- | --- |
| 包络扩张 | `ExpansionTangent`、`MixingTangent` | `_ExpandLinear = tan(θ_exp)·L/d_e`，`_ExpandSquare` 取混合角的二次项 |
| 可见长度 | `PlumeLength` | `scaleOffset.y`，`_FadeOut` 控尾端 |
| 激波胞间距 | `CellLength` | 近景由烘焙场直接给出（求解结果）；远景 `shock` 层用 `_TileY = CellCount` |
| 激波强度 | `ShockStrength` | 场的密度台阶幅度；远景用 `shock` 层 `_Brightness` 曲线 |
| 马赫盘 | `MachDiskStrength/Position/Radius` | 近景由场给出（正激波温度尖峰）；远景用 `machDisk` 层，`≤0` 时不提交 |
| 亮度 | `RadiantScale`（质量流归一）× `T⁴` | 体积积分的权重；网格层用 `_Brightness` |
| 颜色 | `Blackbody(T_exit)`、`Blackbody(T_afterburn)`、`BandColor` | **光谱 LUT**：`T` → XYZ → 线性 sRGB，叠加推进剂谱带；不再用 Tanner Helland RGB 拟合 |
| 大气/真空 | `PressureRatio` | 两条曲线（自变量 `log10(p_e/p_a)`）：`plumeAtmo` 淡出、`plume` 淡入 |
| 湍流速度 | `ExitVelocity / PlumeLength` | `_SpeedY = clamp(u_e/L·k, 8, 40)`（感知夹取，见风险 R-a） |
| 热扰动 | `Distortion` | 屏幕偏移强度 |

## 6. 着色器技术要点（对照 Waterfall 与矢速路线）

1. **轴对称 fresnel**（D2 的关键）：`plumeFlow` 投影 + 二次叉积，得到只随"视线-轴夹角"变化的 fresnel。**这条单独就能把"扁贴片"变成"柱体"。**
2. **噪声改指数而非改 alpha**：`pow(rim, (1−noise+0.5·_Noise)·_Fresnel)`，纹理强的地方 fresnel 更快衰减。
3. **颜色渐变吃 fresnel**：`v = pow(fade·(rim·0.5+0.5), _TintFalloff)`，`lerp(EndTint, StartTint, v)`。
4. **末端视角淡出**：`fade *= max(0, saturate(viewdot) − max(0, (fOut+arg−1)/fOut))`。消硬切。
5. **`_Symmetry` 棱纹**：`pow(cos(N·π·uv.x), 2)`，做"瓣状"结构避免完美轴对称。
6. **`Cull None` + `ZWrite Off` + 加性**：正反两层都画，加性叠加自带"厚度"。这是 Waterfall 让薄壳像体积的另一半原因。
7. **4 点高斯 + 自定义 z-test**（Volumetric 层）：解析求交拿 `[Si.x, Si.y]`，用 `sceneDepth` 裁剪（入口在实心后 → `discard`，出口在实心后 → 按比例缩短），再 4 点积分。
8. **柱面 UV 镜像**：`u = 2·|u − floor(u+0.5)|`，消 `atan2` 接缝。
9. **入口淡入用积分 smoothstep**（`ssint`），而不是逐像素 smoothstep。

**体积路径（近景主形态，Phase 1–2）：**

10. **场来自求解器，不是解析式**：沿 `[Si.x, Si.y]` 取 8 个高斯节点，三线性采样烘焙场得到 (ρ, T, M)，`radiance = LUT_spectral(T) · ρ · w_i · (Si.y − Si.x)`。马赫盘处 T 有尖峰、ρ 有台阶——这些是求解器的输出，不需要任何 `smoothstep` 伪造。
11. **自适应加密**：先用 8 点定位 T 的最大梯度位置，若梯度超过阈值，在该处再插 4 点。总采样 8–12 次，仍远低于 96 步。
12. **入场淡入仍用 `ssint`**：积分的 smoothstep 在粗采样下比逐点 smoothstep 稳，喷口附近不会出现台阶。

**我们的两处改进（不照抄）：**

- 当前 `PlumeSceneDistance` 对 MSAA 深度只取 sample 0（`texelFetch(..., 0)`）——4× MSAA 下等于只看了 1/4 的样本。新实现取 4 个样本的 **min**（最近表面）用于裁剪。
- 现有噪声是 CPU 式 hash value noise（每次 8 次 hash，两层噪声 40 次），换贴图后每层 1 次采样。

## 7. 文件级改动清单

### 新增（Sim）

```
src/ProjectTurtle.Sim/Propulsion/Propellant.cs        // enum + 物性表（原 FuelType + 派生常量）
src/ProjectTurtle.Sim/Propulsion/NozzleParameters.cs  // 从 Render 搬
src/ProjectTurtle.Sim/Propulsion/NozzleSolver.cs      // ExitMach/AreaRatio/PM/激波/ComputeState
src/ProjectTurtle.Sim/Propulsion/PlumeState.cs        // 原 PlumeShape，去掉渲染含义
```

### 新增（Render）

```
src/ProjectTurtle.Render/Plumes/PlumeInstance.cs      // 渲染实例（原 PlumeInstance 收窄）
src/ProjectTurtle.Render/Plumes/PlumeEffectSpec.cs    // 一层的静态定义（形状/色/曲线/混合/变体）
src/ProjectTurtle.Render/Plumes/PlumeProfile.cs       // 一个发动机模板 = effect 数组 + 绑定
src/ProjectTurtle.Render/Plumes/PlumeProfiles.cs      // 内置模板：kerolox-lower / hydrolox-upper / methalox-lower / hypergolic-upper / solid-booster / vernier
src/ProjectTurtle.Render/Plumes/PlumeCurve.cs         // 1D 分段曲线（FloatCurve 等价物）
src/ProjectTurtle.Render/Plumes/PlumeControllers.cs   // throttle/atmo/random/mach 求值，纯函数
src/ProjectTurtle.Render/Plumes/PlumeEffectParams.cs  // GPU 结构（SSBO 布局，AoS→SoA 可后置）
src/ProjectTurtle.Render/Plumes/PlumeBatch.cs         // 每帧展开 effect 列表 + 合批（零分配）
src/ProjectTurtle.Render/Plumes/PlumeMeshes.cs        // 单位圆柱/锥/盘/billboard，uv.x=环向 uv.y=轴向
src/ProjectTurtle.Render/Plumes/PlumeNoise.cs         // 程序化可平铺噪声贴图（256²，4 通道）
src/ProjectTurtle.Render/Plumes/PlumeField.cs         // 烘焙场贴图：按环境压选切片 + 参数插值
src/ProjectTurtle.Render/Plumes/PlumeSpectral.cs      // 光谱 LUT（Planck × CIE 配色函数 → 线性 sRGB）
src/ProjectTurtle.Render/ShaderSources.Plume.cs       // partial：体积/网格/distortion 三套
src/ProjectTurtle.Render/VulkanRenderer.Plumes.cs     // pass：SSBO 上传、合批绘制、点光注入
```

### 新增（tools）

```
tools/PlumeBake/PlumeBake.csproj
tools/PlumeBake/Program.cs              // CLI：参数扫描 → 求解 → 写 KTX2
tools/PlumeBake/AxisymmetricEuler.cs    // 二维轴对称可压缩求解（HLLC + MUSCL）
tools/PlumeBake/NozzleBoundary.cs       // 喷口边界条件（吃 NozzleSolver 的结果）
tools/PlumeBake/FieldWriter.cs          // 归一化网格 → 2D array 纹理
```

### 新增（assets）

```
assets/textures/plumes/plume_field_<fuel>.ktx2   // 2D array，每层一个工况，256×128 RGBA16F ≈ 2 MB
```

按 AGENTS「单个二进制资产 > 10 MB 不进 git」，一个文件控制在 2–4 MB：只存 ρ / T / M 三个通道 + 一个备用位（密度走对数编码，温度单独 16 bit）。

### 修改

| 文件 | 改动 |
| --- | --- |
| `ShaderSources.cs` | 声明改 `internal static partial class`；删除 L1115–1790 旧尾焰段 |
| `VulkanRenderer.cs` | 新管线：Dynamic（`Cull None`/`ZTest LEqual`/`One, OneMinusSrcColor`，Waterfall 默认软加性，可退化为 `One,One`）、Volumetric（`Cull Front`/`ZTest Always`/`One,One`）、Distortion、Billboard；SSBO 与噪声贴图绑定 |
| `VulkanRenderer.Passes.cs` | 尾焰 pass 从"每台一个 quad"改为"合批 effect 列表"；点光注入在帧前处理 |
| `VulkanRenderer.Resources.cs` | SSBO/贴图销毁 |
| `Scene.cs` | `Plumes` 保留；新增 `PlumeLightBudget`（默认 2）供点光池分配 |
| `src/ProjectTurtle/PlumeTestScene.cs` | 修 `:161` 除零（轴与 up 平行时换参考向量）；bench 扩到 6 台（加一台超扩张/一台离子蓝） |
| `src/ProjectTurtle/LaunchOptions.cs` | `--plume-debug <layer>`（隔离单层）、`--plume-legacy`（A/B） |
| `tests/ProjectTurtle.Smoke/Program.cs` | 尾焰检查拆到新文件 |
| `AGENTS.md` | 更新「火箭尾焰」整段与已知限制 |

### 新增（测试）

```
tests/ProjectTurtle.Smoke/PlumeChecks.cs   // ≥12 项
```

### 删除

- `src/ProjectTurtle.Render/RocketPlume.cs`（内容拆到 Sim + Plumes）
- `MeshPrimitives.Plume`（死代码）
- `PlumeConstants` / `BuildConstants`（被 `PlumeEffectParams` 取代）

## 8. 分阶段计划

每个阶段独立可验收，任何一步卡住都能停在能出画面的状态。

### Phase 0 — 基线、拆分、修缺陷（不改画质）✅ 已完成（2026-12-10）

- ✅ 还原点：`6c82b44 chore(plume): checkpoint before plume refactor`
- ✅ `ShaderSources` 改 `partial`，尾焰段（686 行）切到 `ShaderSources.Plume.cs`（1438 + 695 行）
- ✅ 修 `--plume-focus 4` 除零（轴与 up 平行时换水平参考向量）
- ✅ 基线截图冻结到 `_scratch/plume-audit/baseline/`（bench + focus 0–4，六张，全部 exit 0）
- ⏭ `--plume-legacy` 开关**推迟到 Phase 1**——现在只有一套实现，提前加就是死代码；等新路径落地时再加
- **验收结果**：`dotnet build` **0 警告 0 错误**；冒烟 **23/23 通过**；六张截图与审计基线结构一致（像素差来自 `PlumeTime` 逐帧滚动，无法逐字节比对）
- **附带产出**：`baseline/focus-4.png` 正好把 §11 的 T1/T2 缺陷拍清楚——底部一条平直的方形切口，地面无溅射、无受光

### Phase 1 — 离线求解器与场贴图（`tools/PlumeBake`）✅ 已完成（2026-12-10，提交 `3d75b31`）

- ✅ `tools/PlumeBake`：解析激波胞场生成器 + `.plumefield` 写入/读回/校验 + 预览 PNG，零 NuGet 依赖
- ✅ 三套预设（kerosene / methalox / hydrolox）× 8 个气压切片，256×128，每套 4.00 MiB，**两次独立烘焙字节一致**
- ✅ 格式契约 `docs/0007-plume-field-format.md`；`--verify` 的五条不变量全部通过
- ⚠️ **二维轴对称 Euler 求解器没有实现**：解析场是唯一来源。激波胞的周期、衰减、马赫盘站位与盘后温升都出来了，但**没有斜激波拓扑**（亮点是横贯的环带而不是菱形）
- **验收结果**：激波胞数/间距与 `CellLength` 自洽（kerosene 3000 Pa 层：`L_c = 2.35 m`，峰位 1.61/3.98/6.26 m，衰减 ≈0.45/胞）；马赫盘站位 `0.67·d_e·√Π` 精确复现；真空层 0 胞、无盘

### Phase 2 — 体积渲染改造 ✅ 已完成（2026-12-10，提交 `3d75b31`）

- ✅ `PlumeFieldSet` 把 5 个燃料槽展平成一张纹理（缺料回退：hypergolic→methalox→kerosene，solid→kerosene）
- ✅ `PlumeSpectrum`：Planck × CIE 1931（Wyman 拟合）→ 线性 sRGB 色度表，binding 16
- ✅ 着色器重写：圆柱裁剪 + **48 步分层采样**（`s = t²` 向喷口聚集 + IGN 抖动）+ **发射-吸收积分**
- ✅ MSAA 深度取 4 样本 min；T1 软接触；`distort` 只对热气算光学厚度
- ⚠️ **偏离 D2**：原定"4/8 点高斯"实测对非光滑场变成 8 个离散亮斑，改成 48 步分层（每次仍只 2 次纹理取样）
- ⚠️ **偏离 D9 的一半**：光谱表做了，但温度→亮度用了 `(T/1300)^2.65` 的**压缩幂**而不是物理 T⁴（固定曝光下 T⁴ 在胞间跨度 20 倍，直接爆白）
- **验收结果**：focus 四图无条纹、无放射伪影；海平面工况能看到过膨胀收腰；单机帧时间 240 帧 / 3.29 s（≈73 fps，5 台发动机，稳态分配 808 B）


### Phase 3 — 地形交互（T2/T3/T4，见 §11）

- `PlumeImpact`：撞击点/法线/距离（优先 `Scene.GroundPlane`，否则场景深度）
- `PlumeWallJet`：壁面射流经验式 + 水跃环；`q_imp → p_a_eff → Π_eff` 回灌求解器（T3）
- 溅射粒子（大气尘卷 / 真空弹道溅射）+ 热斑点光（T4）
- 测试台改为 `h/d_e` 高度扫描六台并排
- **验收**：§11.6 的六条

### Phase 4 — 分层网格（LOD 与细节）

- `PlumeMeshes` / `PlumeNoise` / `PlumeEffectSpec` / `PlumeBatch` + Dynamic 着色器
- 近景层 `core` / `innerGlow` / `endFlame` / `wisp`；远景切 `plume` / `shock` / `machDisk`
- `--plume-debug <layer>` 单层隔离、`--plume-lod <m>` 手动切档
- **验收**：远景不糊团、近景有亮核、切档无跳变；8 台发动机 1280×720 仍达基线帧率

### Phase 5 — 照明、反射、调参工具、文档

- 点光注入（`PlumeLightBudget`）
- 可选：把尾焰加入探针/平面反射捕获（需要在该 pass 里换成捕获用的 frame UBO 绑定；做不动就退化为"反射图里放一枚同色发光片"）
- `tools/PlumeTuner`（CLI：改参数 → 出截图 → 出对比，不做编辑器）
- **三档光照工况验收**：10 lux（夜）/ 2 000 lux（黄昏）/ 130 000 lux（正午），对应他点出的那个动态范围，也验证我们的曝光与 bloom 阈值在这三档下都成立
- `docs/adr` 转"已接受"、AGENTS 更新、`docs/plume-rendering.md` 调参手册
- **验收**：地面上能看到尾焰投下的暖色亮区；冒烟 ≥16 项新检查；稳态每帧 0 分配

## 9. 风险与取舍

| # | 风险 | 处理 |
| --- | --- | --- |
| R-a | `_SpeedY` 若真的按 3000 m/s 滚动，会时间走样（高速糊成一片） | 按 `u_e/L` 缩放后**夹到感知范围** 8–40；这是感知近似，写进文档 |
| R-b | 分层是"美术化"的，可能被质疑失去物理正确性 | 物理量仍决定每一层的长度/间距/亮度/颜色；只放弃"逐样本积分"这一条 |
| R-c | 沿轴看（相机正对喷口）时圆柱壳会出现截面 | `innerGlow` billboard 层 + 轴向淡出；Waterfall 同样有此限制 |
| R-d | 加性 + MSAA 的边缘闪烁 | 保持 `Cull None` 双层叠加（更平滑），必要时给 Dynamic 管线开 alpha-to-coverage |
| R-e | 88 个 effect 的 draw call / 填充率 | 按（网格, 管线）合批；远距离按距离降层（LOD 门限在 profile 里） |
| R-f | 物理搬到 Sim 会大面积改测试与命名 | Phase 0 一次性搬完，改名集中在一个 commit；`NozzleSolver` 保持纯函数以便回归 |
| R-g | 我们无法验证 Unity 侧的部分行为（渲染队列、`_CameraDepthTexture` 精度） | 只借算法与参数范围，不借实现细节；所有层在本引擎重新验收 |
| R-h | 尾焰点光会占用 8 盏光源预算 | `PlumeLightBudget` 默认 2，超预算时按亮度淘汰；只有第一盏点光投影，照明不带阴影 |
| R-i | 尾焰进反射需要额外的 frame UBO 绑定，可能牵动 pass 结构 | 列为 Phase 4 可选项，做不动就退化为反射图里的发光片，不影响其余验收 |
| R-j | 自己写二维 Euler 求解器有工作量，且稳态收敛可能很慢 | 先用"一维特征线 + 激波串近似"出 v0 场跑通管线，再换二维；求解只在离线，慢不是问题 |
| R-k | 工况切片之间线性插值，会在"马赫盘出现/消失"的临界处闪烁 | 参数轴按 `log10(p_a)` 加密取样；临界面做时间平滑（与 `PlumeTime` 解耦的滞后项） |
| R-l | 256×128 的场贴图撑不住小尺度丝状结构 | 高频细节交给 `wisp` 网格层与噪声，场只负责"形与热" |
| R-m | 光谱 LUT 需要 CIE 1931 配色函数的常数表 | 表是公开常数，内置为 `static readonly` 数组，不引第三方包 |

## 10. 明确不做

- 不做 ingame 编辑器/调参 UI（AGENTS：不写编辑器），工具走 CLI
- 不做烟雾/凝结尾迹（留给粒子系统，单独排期）
- **地面溅射的"地形蒸发/烧蚀/熔融"不做**：只做溅射粒子 + 热斑 + 发光，不做材质退化与地形形变
- **不做运行时 CFD**：求解只在 `tools/PlumeBake` 里离线跑，运行期是纯查表（确定性 + 帧率）
- 不做逐谱线辐射传输（用 32 段光谱 + CIE 积分近似）
- 不引入外部模型或贴图资产（网格与噪声全部程序化）
- 不改 `Engine/BRUTAL`

## 11. 地形交互（硬需求）

### 11.1 为什么这条和"烘焙场"天然冲突

烘焙的稳态场是**自由射流**：它在真空/大气里膨胀、出激波胞，但它不知道下面有东西。射流撞到面之后流场结构是**质变**的——板前激波（plate shock）把超声速流顶住、气体被迫转 90° 变成**径向壁面射流**、远处出现**水跃环**、颗粒被吹起来。

靠"把场裁掉"永远得不到这些，只会得到我们现在实拍里那条**一刀切的横线**。

而且**不能靠把 h 也烘焙进去**：参数空间会变成 `p₀ × p_a × A_e/A_t × h/d_e × 入射角`，五维，贴图与烘焙时间都失控，而且地形法线任意，烘焙只能覆盖正撞。

### 11.2 四层解法（各自独立可验收）

| # | 组件 | 解决什么 | 手段 | 成本 |
| --- | --- | --- | --- | --- |
| T1 | **软接触裁剪** | 现在的硬横线 | 把 `leave = min(leave, sceneDistance)` 换成按距离淡出；MSAA 深度取 4 样本 min | 几乎为零 |
| T2 | **壁面射流层** | 撞地后铺开的那层热气 | 解析模型，在表面点的切平面里求值（见 11.4） | 每像素几次算术 |
| T3 | **有效背压** | 尾焰随接近地面**自动变短变粗**、马赫盘上抬 | `Π_eff = p_e / (p_a + q_imp)` 喂回**现有求解器**，不新增物理 | 零（复用） |
| T4 | **溅射粒子 + 热斑** | 扬尘/溅射、地面被照亮 | 现有 `ParticleSystem` + 点光 + 局部 emissive | 粒子预算 |

四层可以分别上线：只有 T1+T3 就已经"不像被切断"了；T2 给出撞地后的形态；T4 给出材质感。

### 11.3 地形信息从哪来（我们现在没有地形系统）

| 档 | 来源 | 覆盖范围 | 用在哪 |
| --- | --- | --- | --- |
| D1 | **场景深度缓冲**（现成，尾焰着色器已经在采样） | 屏幕内的任意几何，含建筑/斜坡 | 默认路径，T1/T2 都靠它 |
| D2 | **可选显式地面** `Scene.GroundPlane`（高度 + 法线） | 解析，屏幕外也成立 | 测试台与"已知平地"的关卡；也是深度法失效时的兜底 |
| D3 | 未来地形高度场 | 全场景 | 预留 `IPlumeTerrain` 接口，本期只实现 D1/D2 |

**关键约束**（AGENTS §5.3）：撞击点在 `RenderExtract` 里算，仍然是**相机相对坐标**；不允许在着色器里另起一套世界坐标换算。

### 11.4 各层的做法

**T1 软接触**：现在 `leave = min(leave, sceneDistance + soft)` 是硬截断，且 MSAA 深度只取 sample 0。改成：
- 深度取 4 个样本的 **min**（最近的表面），避免 1/4 采样导致的裁剪错位；
- 积分在接近表面 `softDistance` 内按 `1 − t²` 收尾，让尾焰"融进"地面而不是被切平。

**T2 壁面射流**：在撞击点的切平面里建局部坐标 `(r, y)`（`r` = 到轴-面交点的距离，`y` = 离面高度），求值：

```
δ(r)  = d_e · (0.10 + 0.02·r/d_e)           // 射流厚度随半径增长
ε(r,y)= ε₀ · (r/d_e + 1)^−1.3 · exp(−(y/δ)²)  // 发射率：径向幂律衰减 × 高度剖面
ε₀    = ε_e · exp(−h / L_mix)                 // 只有真正到达地面的那部分质量在发光
r_j   = clamp(2.0·d_e·√Π, 1.5·d_e, 12·d_e)    // 水跃环半径
ring  = exp(−((r − r_j)/(0.25·r_j))²)         // 水跃处薄膜增厚 → 亮环
```

`ε₀` 里的 `exp(−h/L_mix)` 是让"悬停很高时地面看不到东西，贴地时才炸开"这条直觉成立的关键项。**这套是视觉近似用的经验式，不是求解结果**——写进代码注释和文档，避免以后被当成物理。

**T3 有效背压**：超声速射流的滞止压沿轴衰减约为 `p_stag(h) ≈ 0.5·p₀·(d_e/h)²`（经典射流冲击关联式）。于是

```
q_imp   = 0.5 · p₀ · min(1, (d_e/h)²)          // 撞击滞止压，h 大时趋于 0
p_a_eff = p_a + q_imp
Π_eff   = p_e / p_a_eff
```

把 `Π_eff` 换掉 `PlumeShape` 里的 `PressureRatio`，**马赫盘位置、激波胞强度、可见长度全部跟着变**——贴地时尾焰自动变短变粗、马赫盘上抬，不需要新代码路径。这是四层里性价比最高的一层。

**T4 溅射与热斑**：
- **大气**：径向尘卷（entrained dust）——粒子沿地面向外扩散，速度随 `q_imp` 上升，颜色取地面材质。
- **真空**：没有气体夹带，只有**弹道溅射**——颗粒沿面法线以小角度抛出、走抛物线落回（月面着陆那种"贴地喷射"），密度服从 `cos^n` 分布。
- **热斑**：撞击点附近一个局部 emissive 加亮 + 一盏短程点光（复用 `PlumeLightBudget`），让地面看起来"被烤着"。

### 11.5 文件级改动（追加到 §7）

```
src/ProjectTurtle.Render/Plumes/PlumeImpact.cs      // 撞击点/法线/距离（D1 深度或 D2 显式地面）
src/ProjectTurtle.Render/Plumes/PlumeWallJet.cs     // T2 经验式参数 + 水跃环；T3 的 q_imp
```

| 文件 | 改动 |
| --- | --- |
| `Scene.cs` | 新增可选 `GroundPlane`（高度 + 法线），D2 兜底 |
| `Sim/Propulsion/PlumeState.cs` | `PressureRatio` 改为可由 `p_a_eff` 构造 |
| `src/ProjectTurtle/PlumeTestScene.cs` | 接地台改成**高度扫描**：`h/d_e = 0.5/1/2/4/8/∞` 六台并排 |
| `DemoScene`/粒子发射器 | 增加溅射发射器（真空/大气两种模态） |
| `tests/ProjectTurtle.Smoke/PlumeChecks.cs` | T3 单调性、T2 有限性、撞击点解算、真空/大气模态切换 |

### 11.6 验收

1. **高度扫描六图**：`h/d_e` 从 ∞ 到 0.5，尾焰长度单调缩短、撞击区亮度单调上升、马赫盘位置上抬；
2. **无硬横线**：接地工况的截断处没有平直边界（对比现在的实拍）；
3. **壁面射流可见**：贴地时有明确的外扩薄层与一道亮环；
4. **真空 vs 大气**：真空工况没有尘卷、只有弹道溅射；大气工况有尘卷；
5. **地面被照亮**：撞击点附近地面亮度显著高于背景，且随油门变化；
6. 帧时间不高于基线；冒烟新增 ≥6 项。

### 11.7 风险

| # | 风险 | 处理 |
| --- | --- | --- |
| T-a | 深度缓冲只含屏幕内表面，屏幕外的地面不可见 | 有 `GroundPlane` 时优先用它；都没有就退化为不触发撞击（宁可少画，不要画错） |
| T-b | 斜撞（射流与面法线夹角大）时轴对称假设失效 | `q_imp` 乘 `cosθ` 软化；壁面射流沿切平面铺开，视觉上可接受；真正的斜撞流场不做 |
| T-c | 每像素多做一次壁面射流求值 | 只在 `y < 4δ` 且 `r < 12 d_e` 的包围盒里算，其余早退 |
| T-d | 溅射粒子在 8 台发动机同时工作时爆预算 | 只给"最近/最亮"的 2 台发粒子，其余只画壁面射流层 |
| T-e | 经验式看不出是近似，日后被当成物理 | 公式进文档、常量集中在 `PlumeWallJet`，注释标明 empirical |

## 12. 待确认

1. **总路线**：接受"离线烘焙求解场 + 近景体积 / 远景网格"这个混合方案吗？（相对：A 纯网格美术路线——最快但激波是假的；B 运行时 GPU CFD——最真但我们拿不到确定性，帧率也不可控）
2. **Phase 1 的求解器投入**：是先上"一维特征线 + 激波串"的 v0 场（约 2–3 天，形对但拓扑简化），还是直接上二维轴对称 Euler（约 1 周，能出真马赫盘/桶状激波）？
3. 物理是否搬到 `ProjectTurtle.Sim`（D8）。收益是 Sim 能算推力/Isp；代价是一次改名与测试改动。
4. profile / 网格层定义放 **C# 静态表**（类型安全、可测试、零解析，本期推荐）还是**文本资产**（可调、可外挂，后期）。
5. **地形信息走哪档**：只做 D1（场景深度，任意几何但只在屏幕内），还是同时做 D2（`Scene.GroundPlane`，屏幕外也成立、测试台更好验收）？
6. **T4 溅射粒子的预算**：只给最近的 2 台发动机发粒子是否够（其余只画壁面射流层）？
