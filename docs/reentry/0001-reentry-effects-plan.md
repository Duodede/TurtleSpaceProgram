# 再入加热与激波效果计划（Reentry Heating, Shock & Plasma）

> 2026-12-27 更新：等离子/激波/拖尾的渲染已按 KSP **Firefly** 模组原理重构（参考源码 `reference/Firefly`，GPL-3.0，不入库）：
> 正交 airstream 深度图可见性 + 在船体自身网格上做 glow / 挤出拖尾 / 弓形激波碗 / 包覆层四 pass，旧解析体积 raymarch 已删除；
> Core 新增 `EntryStrength` / `FxState` / `AngleOfAttackDeg` 作为 Firefly 式主信号。详见 AGENTS.md §3.10 与 decision-log §47 追加 25。
> 下文 4.2 节为旧实现在重构前的记录，保留作历史背景。

状态：**已实施（2026-12-26）**。P1–P5 已落地并完成构建/冒烟/截图验证，调参常量与最终形态见 AGENTS.md §3.10。
落地差异：低马赫凝结锥已移除（跨声速不再发光，只有等离子）；等离子壳最终用船体剖面距离场 + 迎风面驱动
（`ShaderSources.Reentry.cs`），并重排渲染 pass 使大气散射先于加性等离子绘制（decision-log §47 追加 5/6）。

## 1. 目标

航天器在大气里高速飞行 / 再入时出现：

1. **激波形状**（不依赖红热）：跨声速到低超声速是白色水汽凝结锥（半角 = 马赫角 `μ = asin(1/M)`），
   更高马赫数变成贴鼻锥的脱体弓形激波 + 鞘层 + 尾迹。
2. **表面红热**：真实黑体辐射（Planck × CIE 1931，与尾焰共用同一套色度学），迎风面热、背风面冷。
3. **等离子体包裹**：激波层高温电离发光（黑体色为主，少量离子紫偏移），从再入峰值前平滑淡入。
4. **烧蚀剥落粒子**：头锥烧蚀层受热剥离，红热颗粒随气流后飘、辐射冷却、变暗缩小。

本期只做**视觉 + 状态读数**，不做烧穿/烧毁等玩法后果。高时间加速（大气内 >10x）时关粒子与壳层。

## 2. 参考（KSP 模组）

- **Reentry Particle Effect / Renewed**（pizzaoverhead / leatherneck6017，GPL-2.0）：
  用 `AeroFX.FxScalar × AeroFX.state > 0.4` 触发闲置的 `fx_reentryTrail`；最多 3000 粒子、200/s；
  发射点在 `CoM + v·dt`，朝向 `-v`，`startSpeed=|v|`。它自己列的坑：顶层大气不渐入、尾迹太密太短。
- **Deadly Reentry**（Starwaster，CC-BY-SA）：不重算气动热，读取 KSP 引擎的
  `thermalConvectionFlux`/`thermalRadiationFlux`；自己做皮肤 6 面损伤、>85% 皮肤上限着火、
  烧蚀参数（`ablationTempThresh 500 K`、`emissiveConstant 0.85`、`skinMaxTemp ~2300 K`、烧蚀剂耗尽后上限 1200 K）。
- **KSP 本体**：AeroFX 有 `state 0 = 凝结 / 1 = 再入` 两态；部件红热是 `skinTemperature` 自发光。

我们取它们的**触发/参数/事件模型**，但热流与温度自己算（Sutton-Graves + 辐射平衡），
激波和等离子不做 CFD，用解析场近似。

## 3. 物理（TSP.Core，headless）

新增 `Physics/ReentryThermal.cs`：

- 零件热参数 `PartThermal`（挂在 `PartDefinition.Thermal`，可空则回落默认值）：
  吸收率 α、发射率 ε、集总热容 `C = m·cp`、皮肤上限、烧蚀剂质量 / 烧蚀起始温度 /
  有效烧蚀焓、参考鼻半径 `R_n`、背风遮蔽暴露系数。
- 驻点冷壁对流热流（Sutton-Graves，空气）：
  `q_s = 1.83e-4 · sqrt(ρ / R_n) · V³`  [W/m²]
- 每零件吸收：`q_abs,i = α_i · q_s(R_n,i) · w_i`（`w_i`：迎风端零件 1.0，被前方零件遮蔽的取
  各自的 `ShieldedExposure`；按相对气流在船体系的 Y 分量决定是从头锥还是尾部迎风）。
- 表面能量平衡（每个固定 tick，显式但步长稳定）：
  `C dT/dt = A_i · ( q_abs,i − ε_i σ (T⁴ − T_env⁴) − q_ablation,i )`
  烧蚀：`T > T_onset` 后按平滑因子 f 把净热流一部分转为质量损失 `ṁ = f·q_net·A / h_eff`，
  同时吹气减阻降低吸收热流；烧蚀剂耗尽后 f = 0，温度继续按辐射平衡上升。
- 机身级派生量（给渲染层）：
  - `ShockTemperatureK`：激波后总温 `T∞·(1+0.2 M²)`，用 `11000·tanh(T0/11000)` 做真实空气
    解离截断；
  - `PlasmaStrength`：马赫数（4→8）× 驻点热流（3e4→1.3e5 W/m²，按 Tulth 轨道速度 3.5 km/s 标定）× 密度（8e-5→3e-4 kg/m³）三重门控；
  - `VaporStrength`（凝结锥）：马赫数带宽（0.75→1.05 升，1.8→3.2 降）× 密度门控（0.002→0.03 kg/m³）。
- 推进：在 `Vessel` 的 `LocalFlight` 固定 tick（自由飞行 / 点火）里调用；贴地时只做冷却。
  空中解析轨道（OnRails）期间按模拟时间差做被动辐射冷却，避免上次再入的热量一直留着。
- 参数预设（目录）：头锥 `tsp-nose-3m` 是默认烧蚀防热层（约 18 kg 烧蚀剂）；发动机 / 贮箱 / 控制舱
  是非烧蚀金属件（低发射率、大热容，只暗红）。

## 4. 渲染（TSP.Render，不认玩法）

### 4.1 表面黑体红热

- `Scene` 新增 `SceneObject.Heat`（`float TemperatureK`, `float AblationGlow`）与 `float3 ReentryWind`
  （渲染空间相对气流方向，与 `PlumeTime` 同级由提取层填）。
- PBR 顶点/片元：片元用世界法线与 `ReentryWind` 得迎风因子
  `w = smoothstep(0.0, 0.85, dot(n, -wind))`，局部温度在 `0.45·T_part .. T_part` 之间插值；
  出射项 `Blackbody(T) · gain`（按 T⁴ 缩放、色度用 Planck×CIE LUT，从 `PlumeSpectrum` 生成的低分辨率常量表，
  不占纹理槽——48/48 已满）。
- 推到 `ObjectConstants` / GLSL `Push`：在偏移 112 的 16 字节对齐边界插 `vec4 heat`
  （x=温度 K，y=迎风映射基准，z=烧蚀炭化闪光，w=保留），块从 196 → 212 字节（≤256）。
  冒烟测试更新偏移锁。

### 4.2 激波层 / 等离子体包裹

- `Scene` 新增 `PlasmaInstance[] Plasma` + `PlasmaCount`（上限 4），字段：
  位置（渲染空间）、气流方向（渲染空间）、机身半径/长度、`VaporStrength`、`PlasmaStrength`、
  `ShockTemperatureK`、`Seed`、`Time` 由渲染器统一取 `Scene.PlumeTime`。
- 着色：按相对气流对齐、**按船体外形剖面塑形**的解析场（0,2 处见追加：轴对称剖面 `(y,r)` 8 段经 push 常量传入，鞘层贴 `r − bodyRadius(y)`；脱体弓激波抛物面在 `r=R_max` 收拢到肩部；尾迹从尾部实际半径起步），在包围盒内
  fragment 里步进积分（High 32 步 / Low 12 步），加性混合、软深度（复用粒子的深度回读），
  在现有粒子 pass 内多录一个 draw（不加 pass、不用 compute）。
  - 白色凝结项：马赫锥角 `μ = asin(1/M)` 界定锥面，白/灰散射，无温度依赖；
  - 高温发射项：`Blackbody(T_shock)` × 离子紫偏移，强度随 `PlasmaStrength` 渐入。
- 两条强度都在 Core 连续，所以 亚声速 → 跨声速 → 超声速 → 再入 无切换跳变。

### 4.3 烧蚀剥落粒子

- `TSP.Render/ReentryParticles.cs`：粒子池（纯数学，冒烟可测）。每个粒子有位置、速度、
  温度 K、尺寸、寿命。更新：阻力减速（按当前 ρ）+ 重力忽略 + 辐射冷却 `dT/dt = -εσA(T⁴−T_env⁴)/(m cp)`；
  颜色由 `PlumeSpectrum.LinearColor(T)` 与 T⁴ 亮度出；尺寸随剩余寿命/温度收缩。
- 提取层（Viewer）按 Core 的 `AblationRateKgPerS` 在头锥外表面撒粒子：初速 = 船速 + 沿法线外抛速度
  + 切向随机；粒子世界坐标转相机相对后写入 `Scene.Particles`（与现有喷口辉光共享 4096 预算）。
- 预算：High ≤1500 活跃粒子，Low ≤600。

## 5. 画质档位

`RenderQuality` 仍只有 `High` / `Low`，不新增档位：

| 项 | High（默认；本机 RTX 2060S） | Low（GTX 1050 / Iris Xe） |
| --- | --- | --- |
| SDF 步进 | 32 | 12 |
| 壳层细节噪声 | 完整 | 关 |
| 烧蚀粒子预算 | 1500 | 600 |
| 热浪扭曲（可选） | 开 | 关 |

## 6. 阶段与验收

1. **P1a** Core 热模型 + xunit（真空为零、单调、辐射平衡、烧蚀质量守恒/耗尽、激波截断、稳定性）。
2. **P1b** Viewer `--reentry` 场景（默认 120 km 亚轨道近点 ~15 km、1x 可看全程）+ ImGui 读数。
3. **P2** 表面黑体红热（push 块 196→212、PBR 黑体发射、冒烟偏移/色度测试、昼夜截图）。
4. **P3** 烧蚀粒子（池 + 提取 + 冒烟测试 + 截图）。
5. **P4** 激波/等离子体层（`--shock` 场景、M 1.2 / 2.5 / 6 / 再入 截图、High/Low 帧时间实测）。
6. **P5** 调参固化、AGENTS.md §3.10、decision-log、全量 `dotnet test` + 冒烟。

## 7. 默认决定（用户已确认 / 待异议）

- 本期只做视觉 + 状态读数，不做烧穿/烧毁。
- 烧蚀层挂在现有头锥 `tsp-nose-3m` 上，不新增零件。
- 大气内时间加速上限 10x；更高 warp 时关粒子与壳层（只保留 HUD 数值）。
- 视觉风格写实克制：黑体橙红 → 黄白，等离子偏紫可调；可调增益集中在常量里。
- 本机默认 `High`，不主动降档。
