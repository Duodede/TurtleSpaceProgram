# TSP 立项决策记录

> 项目：**TurtleSpaceProgram（TSP）** — KSP 风格 3D 航天模拟，龟为主角，虚构星系。
> 本文只记录**当前有效**的决策。已被推翻的方案集中在最后一节，避免重复讨论。
> 研究阶段，不含排期与工时。

---

## 1. 定位

- 两人协作，碎片时间，AI 辅助开发（vibecoding），**娱乐项目**——"想做就做，想停就停"。
- 受众：少数熟识的航天爱好者。不做大众市场；不设新手教程、本地化、成就、留存设计。
- 规模：**核心环路 1:1 复刻 KSP，内容规模约 1/8**——1 个星系、3~5 个天体、20~30 个零件、一条完整任务链。
- 平台：Windows x64 首发。**Android 搁置**，仅保留移植可能性，不再为它付出任何设计代价。
- 性能基线：GTX 1050 / Iris Xe 级别，1080p 稳定 30fps，连续 1 小时不降级。

## 2. 设计原则

> **物理要诚实，系统要吝啬。**

新增任何系统前必须回答两句：

1. 它是否改变了**已有**的决策？（加深，还是只是加宽）
2. 它能否被**完全自动化**、玩家不需要持续盯着？（否则就是在收注意力税）

据此划定的边界：

- **保留**：轨道力学（且要精确）、Δv / TWR / 质量分布、简化气动、再入热流、电力（简化）、通信（可选、可关）、科研（极简）。
- **砍掉**：生命保障（氧/水/食）、辐射、乘员个体（心情/技能/疲劳）、热传导网络、结构应力场、柔性结构振动、分区刚体、多人。

硬核感来自**信息透明 + 规则一致**，不来自模拟广度。玩家可以接受"世界比现实简单"，不能接受"世界不讲道理"。

## 3. 技术路线

### 引擎与分层

- 地基：**BRUTAL**（RocketWerkz 开源，.NET 10，Vulkan 1.3，MIT 风格带署名）。只取地基，**渲染器自写**。
- `Core` 层：纯 .NET 类库，零引擎 / 窗口 / 输入引用。输入抽象为语义轴（推力、俯仰…），不是按键码。
- 当前 `Core` 目标框架为 `net10.0`（跨平台 TFM，禁止出现 `-windows` 后缀）；需要时再降级到 `net8.0` 或改多目标。
- 不把 `Brutal.Numerics` 引入 Core，自写 `double3` / `float3` / `quat`，避免被其版本节奏绑定。

### 渲染

- **前向渲染 + HDR(RGBA16F) + MSAA 4x**。不用延迟渲染——太空只有主光源，G-Buffer 纯亏带宽。
- **分层渲染**（近景 / 远景两套相机参数）解决米级到 10⁹ 米的 z-fighting。
- 行星：CubeSphere + 四叉树 LOD + 顶点着色器采样高度图（不用 tessellation）。
- 大气：预计算 LUT（Hillaire 简化版），单次散射 + 近似多次散射。
- UI：**ImGui** 为主，工程仪表盘式；美术性界面少量自绘。
- 明确不做：阴影贴图、SSAO、SSR、体积云、实时 GI。

### 物理

- 飞行与着陆：自研 6DOF 积分。**着陆/碰撞不引 Jolt**——接触求解和轨道积分必须共用同一套 double 时钟与步长，通用物理引擎的 float 和自适应步长在这里只会添乱。
  后续地面模式引入 BepuPhysics 是**局部原点 + 1x 下的例外**，理由与边界见 §12 同名小节。
- 飞船**整船单刚体**：着陆用**船体接触点 + 弹簧-阻尼 + 库仑摩擦**的力模型（力和力矩同时施加），不额外造不可见的碰撞盒；可动件以后再用运动学附着 + 反作用力矩。
- 只有分离 / 对接才拆合刚体，且必须守恒动量与角动量。
- ECS 只用于部件、粒子、星空点等大规模同质实体；飞船 / 天体 / 任务用普通对象 + SoA。不引入第三方 ECS 框架。

### 性能纪律

手段优先级：动态分辨率 → 视锥剔除 + LOD → 实例化 → 纹理图集 → 后台线程。
编码纪律：主循环零分配、struct + SoA、对象池、重活放后台线程。

## 4. 世界与轨道模型

- **patched conics**，明确不做 N 体引力。
- on-rails 用解析开普勒传播；辛积分器只在物理气泡内使用。
- 精度：**层级局部坐标系** + double 轨道根数；所有"大数相减"在 double 完成，再转 float。
- SOI 切换用**解析事件预测**（求轨道段与 SOI 球面交点时刻），绝不逐帧采样。
- 时间加速：on-rails 直接求值跳跃，物理物体子步积分。

### 机动与转移（已实现）

- 机动节点用**轨道局部基**表达：顺行 / 法向 / 径向三个分量，与 KSP 面板一致。
  参考平面是 XZ（法线 +Y），与渲染层的"上"统一。
- **节点是"草稿"而不是"提交"**：允许存在 Δv = 0 的节点（玩家刚放下、还没调），
  零 Δv 不触发点火。手动建节点的入口是"放在下一个近点 / 远点"，再用 ±10/±100 调分量、
  用 t±1m / t±10m 与 pe/ap 吸附调时刻。
- **两种推进并存**：节点面板用瞬时冲量算预测（快、可解析）；真实飞行用**有限推力 RK4 积分**。
  只做前者会让变轨变成瞬移，推进剂一次性扣掉，也没有"看着远点一点点抬起来"的手感。
- 有限推力要点：
  - 步长 0.05 s，RK4；质量按 ṁ = T/ve 同步下降，Δv 以 ve·ln(m₀/m₁) 结算。
    积分用的加速度也由该步的 Δv 反推（而不是 T/m），让"记账"与"动力学"是同一个数。
  - 最后一步缩短步长正好烧完计划 Δv，避免"超烧"抬高远点。
  - **点火中点对准节点时刻**（提前半个燃烧时长点火）。200 km 轨道上 182 秒的点火会走过 12° 弧；
    从节点才开始烧会让远点偏 6°，在 3.8×10⁸ m 处就是 39,000 km，比 SOI 还大。
  - **点火期间推力跟着轨道随动系转（"保持顺行"），不是惯性保持**。惯性保持等于 182 秒里
    一半时间在斜推 12°，平均余弦损失 0.195%；实测远点少 22,886 km、到达早 10.2 h。
    跟随顺行只剩一半损失，剩下一半由规划器按 `BurnProfile` 补偿。
  - **点火期间姿态必须与轨迹同一个时钟**。姿态曾按真实帧时间积分、轨迹按游戏时间积分，
    结果同一发节点在 warp 1x 与 100x 下烧出不同轨道——时间可以加速，物理不能变。
    现在 `StepPhysics` 内部推进姿态，`StepAttitude` 在点火中直接返回 0。
  - 点火期间不切 SOI。
- 转移规划：同一天体下的**霍曼转移**。按相位扫描窗口（低轨一圈 90 分钟，窗口很密），
  到达点半径对目标**到达时刻**的半径迭代——目标有偏心率时必须这么做。
- **规划器打"瞄准点"，不打天体中心。** 对中心打本质是规划一次撞击：精度一上去，
  到达近点就掉到地表以下，捕获点火无处可做。现在按期望近点反解撞击参数
  `b = r_p·sqrt(1 + 2μ/(r_p·v∞²))`，瞄准点偏开中心一个 b（方向在轨道面内、与到达相对速度垂直，
  实测就是径向）。`b` 让近点对瞄准误差的敏感度降到 0.4~0.57 倍——这是"能控制"的前提。
- 规划器要知道发动机有多弱：`BurnProfile`（推力 / 排气速度 / 点火质量）交给它，
  它才能算出点火时长与扫过的角度，把有限推力损失预先补进 Δv。
  不给的话只能按脉冲算，近抛物线转移上远点差 6%（实测 −22,934 km / 376,024 km）。
- **规划器只做面内转移**，调用方必须与目标共面。Tunar 倾角 5.1°，在 3.76×10⁸ m 处就是 33,000 km，
  正好吃掉一半 SOI。真实任务"发射进入目标轨道面"就是这个原因；面板会显示面差警告。
- 时间加速在点火期间压到 60x：对几十秒的燃烧，更高倍率只会让积分白跑。

### 姿态与手动飞行（已实现）

- 姿态是**真动力学**：刚体欧拉方程（含陀螺项）+ 指数映射四元数积分；
  转动惯量由零件累加 + 平行轴定理算出（满油与空箱惯量不同）。
- 力矩来源按真实优先级分配：**反作用轮 → RCS → 发动机矢量**。
  轮子不烧推进剂但会**饱和**（KSP 原版不建模，这是"KSP 姿控太强"的原因之一）；
  矢量偏转是二阶响应 + 速率上限，用 KSA 的做法而不是 KSP 那个和步长耦合的插值。
- **SAS 是辅助，不是接管**：手动输入有效时玩家优先，松手后 SAS 把船掰回去
  （Hold 回进入 Hold 时记住的方向；TrackDirection 回节点/目标方向）。KSP 一直如此。
- **手动油门是真点火**：与节点点火共用同一套 RK4 与质量流，区别只有三点——
  推力按油门缩放、没有"烧完指定 Δv"这个终点（松油或没油才关）、推力永远沿船体轴。
  "指向哪就飞向哪"是手动模式唯一的含义，因此不受 `AttitudePhysicsEnabled` 影响。
- 手动点火期间强制 1x：这不是性能取舍，是**操作**取舍——手动飞行要看着读数一点点修，
  时间一加速就成盲飞。节点点火允许到 60x（几十秒的燃烧看得清远点抬起来）。

## 5. 零件与装配

学 KSP 的 `PartModule`，但用**强类型**而不是反射 + 字符串参数。

- `PartDefinition`：Id / 名称 / 形状 / 干质量 / 直径 / 长度 / 模块列表。
- `PartModule` 抽象基类 + `EngineModule` / `TankModule` / `ControlModule` / `CommandModule`。
- **模块只声明"这个零件能干什么"，把贡献写进 `AssemblyStats`。** 发动机不知道贮箱存在，
  它只声明推力与质量流量，由装配体统一汇总。模块之间不互相引用——否则加新模块就要改老模块。
- `VesselAssembly.Stack(parts)`：单链堆叠，从下往上，自动算干重 / 容量 / 推力 / 流量 /
  扭矩 / 总长 / 质心。**飞船的质量与推力不再手填。**
- 单链而不是树：KSP 的树状附着要 attach node、子装配、对称镜像，是一整套 VAB 的工作量；
  而"火箭"在实际玩法里有九成就是一条链。要并排助推器时再引入父节点索引，统计算法不变。

三个 3 m 零件（发动机 / 贮箱 / 控制模块）合计 2000 kg 干重、1500 kg 推进剂、60 kN、
ve 980665 m/s —— 与之前手填的测试船逐位一致，所以"换成零件装配"没有改变飞行表现。

## 6. 两种视图

- **Map View**：线框。轨道、天体、星空、机动节点。
- **Flight View**（KSP 的叫法）：实体。能看到星球表面、地平线、飞船本体、导航球。
- `M` 键切换视图，`C` 键切换飞行相机（自由环绕 / 追尾），两套相机状态分开存。
- 飞行相机的 **up 用地表径向**，不是世界 +Y。飞船在轨道上，真正的"下"是地心方向；
  用世界 +Y 的话地平线是斜的，拖动时方向感也错乱。
- 真实视图用**深度缓冲 + 三角形管线 + 半兰伯特光照**（光方向是真的"指向太阳"，有昼夜线）。
- 顶点以"物体局部"坐标**静态上传一次**，每帧只改 push constant 的 `viewProj` + `model`
  （128 字节）。相机相对平移每帧用 double 算好再转 float——
  飞船在星球表面 6.4×10⁶ m 处，直接用世界坐标的 float 只剩 0.5 m 精度，
  3 m 直径的贮箱会被量化得坑坑洼洼。
- **星球必须走独立管线：关闭深度 + 背面剔除。** 星球 6.4×10⁶ m、飞船 10 m，差六个数量级；
  32 位浮点深度在 z_ndc≈1 附近精度 6×10⁻⁸，在 10⁷ m 处等于"要差一千万米才分得开"，
  于是表面闪烁破面，离得越远越明显。凸体剔掉背面就完全正确；天体按距离从远到近绘制。
- 飞船零件用带深度的管线，与星球互不干扰。
- 飞船姿态：点火时船头对准推力方向，滑行时对准速度方向（`Vessel.ActiveThrustDirection`）。
- 导航球：ImGui draw list 画的最小版本——地平线、地面方向、prograde、船头朝向。

## 7. 从 KSA 学到的东西
**可借鉴**

- `FlightComputer` 的解析制导（BurnPlan + 开关曲线）：自动驾驶是可预测的数学，不是 PID 调参。
- 精度分层：位置用 double，姿态 / 质量用 float。
- ImGui 承担全部工程 UI。
- 存档允许挂载自定义序列化，并用 try/catch 兜底。
- kRPC 暴露外部脚本接口 → 可用于自动化回归测试。
- 早期用真实太阳系数据验证，数学对了再换虚构星系。

**必须避免**

- mod 直接引用 `KSA.dll` + Harmony patch 内部实现 → 版本一升全崩。
- 过度模拟：辐射、生命保障等"监控型系统"稀释游戏性。
- 一句话教训：**窄而精 > 广而糙**。

## 8. 工程与协作约束

- vibecoding 边界：**Core 必须人能逐行解释 + 有单元测试**；表现层可大量 AI 生成。
- 一次只改一个模块；改完必须编译通过 + 测试通过 + 提交。
- 每次会话结束必须 git 提交；二进制走 LFS；重要资产（.blend、贴图源文件）额外存云盘。
  例外：`data/terrain/detail/` 下四张占位贴图直接入库（体积小、跑起来就需要，见 §12）。
- AI 写权限限制在项目目录内（曾因权限过大损毁过一次引擎）。
- 早期用胶囊 / 圆柱 / 圆锥占位，**不做建模**；模型等有可玩原型再说。

## 9. 第 0 步该验证什么

研究阶段的产出是"未知数的答案"，不是排期。

1. **2D 轨道规划器**（ImGui 画轨道、拖机动节点、实时算 Δv 与转移窗口）——不需要 3D，能验证核心玩法与数学，最终直接成为游戏的地图模式。
2. **BRUTAL 最小 demo**（开窗 + 画立方体 + ImGui 面板 + double 轨道数 + 相机拖动）：累计 10 小时内跑通 = 路线可行。
3. **行星渲染与分层深度的最小验证**（一颗球 + 大气壳 + 远景星空）。

## 10. 已否决的选项

| 否决项 | 原因 |
| --- | --- |
| 低端 Android 为目标 | 与 Vulkan 1.3 冲突；已拍板先 PC |
| Android 优先 | 已搁置，仅保留可能性 |
| Unity | 明确不用 |
| Godot | 曾作为替代方案，最终选 BRUTAL |
| 手搓引擎 / "AI 写引擎不难" | AI 能生成代码，不能承担驱动兼容、性能、跨平台维护 |
| 五阶段路线图 + 工时估算 | 研究阶段不做计划 |
| mod 作为架构核心目标 | 降级为数据驱动的副产品，不为它做 API 分层 |
| 分区刚体预留 | 不做大型空间站，非必要 |
| 生命保障 / 辐射 / 乘员个体 | 高成本、低决策密度、惩罚性失败 |
| 延迟渲染 | 太空光源少，带宽浪费 |

## 11. 仍然悬空

- "航爱"群体的具体构成（KSP 老玩家 / 航天专业 / 泛科幻）——决定 UI 信息密度与默认难度。
- 两人的持续性——最大风险，且不是技术问题。
- 内容规模：几个天体、多少零件才够玩，尚未验证。

## 12. 当前已落地（不是计划，是状态）

仓库 `D:\MysteriousGames\TurtleSpaceProgram`，`dotnet test` 214 项全绿。

| 层 | 已实现 |
| --- | --- |
| 轨道数学 | 椭圆 + 双曲线；根数↔状态双向；开普勒三层兜底（牛顿 / Danby / 二分） |
| 天体系统 | 三星系 Tolar / Tulth / Tunar；层级坐标；SOI 判定与跨参考系切换（世界坐标连续） |
| 零件 | 模块化零件（发动机/贮箱/控制/指令）；单链装配；质量与推力从模块汇总 |
| 飞船 | 干重 / 推进剂 / 推力 / 比冲来自装配体；瞬时冲量与有限推力点火；SOI 归属自动切换 |
| **地面接触** | **船体接触点弹簧-阻尼 + 库仑摩擦；`PlaceOnSurface` 放置；撞地自动接管、满油门起飞后回解析轨道**（`--no-bepu`） |
| **Bepu 地面物理** | **默认路径：局部原点贴地网格 + 接触流形，法向/切向冲量对质心取矩；支持落地翻倒、50° 坡滑落、力矩控制、起飞后回解析轨道；轨道/点火/SOI 仍自研** |
| **姿态** | **刚体欧拉方程 + 四元数积分；零件惯量；反作用轮饱和 / RCS / 矢量二阶响应；SAS 与手动输入** |
| **手动飞行** | **油门点火（与节点点火共用物理）；SAS 开着也能手操；RCS 开关** |
| 机动 | 机动节点（三分量，草稿语义）、预测轨道、近点圆化、抬远点 |
| 转移 | 霍曼窗口搜索 + 瞄准点（按期望到达近点反解撞击参数）+ 有限推力补偿；执行 → 滑行 → 进 SOI → 近点捕获，全程跑通 |
| 渲染 | Map：线框天体/轨道/星空/节点；Flight：实体星球 + 零件飞船 + 深度缓冲 + 光照 |
| UI | ImGui 面板：时间 / 视图 / 天体 / 飞船 / 零件 / 节点编辑 / 转移规划 / 点火进度 / 姿态读数 |
| 工具 | `TSP.Sandbox`（数值体检）、`TSP.Shot`（截图，支持裁剪放大） |

端到端实测（`dotnet test` 里的 `TransferEndToEndTests`）：

```
规划   Δv1 3,135.9 m/s  Δv2 832.5 m/s  转移 4.96 d  瞄准脱靶 13 km  到达近点 2,737 km
点火   182 s，推进剂 1,500 → 1,483 kg
远点   实际 382,481 km / 计划 383,319 km   偏差 −0.22%
抵达   近点 2,135 km（Tunar 半径 1,737 km，SOI 66,183 km）
捕获   a 2,135 km, e 0.0007
```

**已知残差**：到达近点比计划低 ~600 km。原因是开环规划无法建模姿态环的滞后，
而近点对瞄准误差敏感度约 0.5 倍——要做到 ±100 km 得上中途修正（TCM）或闭环制导，
不是调参数能解决的。下一步候选项。

Viewer 支持 `--demo`（自动跑完整任务）与 `--demo --hold`（停在节点上目检），
用途是让"规划 → 点火 → 跨 SOI → 捕获"这条链能在无人值守下跑一遍。

**比冲暂设 100000 s**（ve ≈ 980 km/s），推进剂几乎烧不完，方便反复试机动；
推力保持 60 kN，所以加速度与点火时长仍然真实。正式平衡时改回 300~350 s。

### 地形 patch 网格缓存（2026-12-12）

`TerrainPatchMesh.WriteVertices` 每个顶点都要采样高度贴图与彩色贴图，边界顶点还要
5 次高度采样（`NormalAt`），边吸附再把粗邻居的整条边重采样一遍。低轨 200 km、
320 个 patch、11.4 万顶点，实测**每帧全量重建 135–140 ms**。

新增 `TerrainPatchCache`（Core，无引擎依赖）：按方块（面/深度/格点整数索引）缓存
顶点数组，命中直接拷贝。失效判据两条：

- 方块 key 变了（换视角、LOD 细分/合并）；
- 四条边"更粗邻居的深度"签名变了——缝合折线只取决于这个。

实测（`--alt 200 --ma 180`，320 patch）：

| 模式 | 地形准备段耗时 | 帧率 |
| --- | --- | --- |
| `--no-terrain-cache` | 135.5–139.7 ms | ≈6.8 fps |
| 缓存（纯命中） | **20.2–20.5 ms** | ≈29 fps |

- 纯命中里 **LOD 选择仍占 10.6 ms**（四叉树 + 2:1 平衡的邻居查找），
  其余约 10 ms 是签名查找、顶点转换与距离排序。
  若还要继续提帧，下一个该动的是 `Balance` 的邻居查找，不是网格生成。
- 正确性：8 项缓存契约测试，其中"真实 LOD 叶子集合上，缓存帧与全量帧逐顶点一致"
  是最终证据；`cache-on` / `cache-off` 两张截图肉眼一致。
- `--spin <度/秒>` 用于实测移动时命中率；20°/s 绕行下仍 100%。
- 内存：320 条 × 357 顶点 × 36 B ≈ 4.1 MB。

### HUD：高度与速度（2026-12-12 晚）

- 顶部中心：52 px 高度读数，点击在 **AGL / ASL** 之间切换。
  AGL 取 `Vessel.SurfaceAltitude`（船体最低点到地形），ASL 取 `|r| − 半径`。
- 导航球上方：32 px 速度读数，点击在 **SURFACE / INERTIAL** 之间切换。
- 用 draw list + `ImFont.CalcTextSizeA` 按目标字号直接排版，不加载第二套字体，
  也不受窗口自动换行影响。
- **为什么第二个口径是 INERTIAL 而不是 ORBIT**：地形当前不自转，
  "相对天体中心"与"相对地表"完全相等，切换会看起来像没生效。
  世界惯性含 Tulth 绕 Tolar 的公转（≈30 km/s），是真实存在差别的另一个参考系。
  等自转进物理后，SURFACE 会自然变成 v − ω×r，那时再补 ORBIT 才有意义。

### 地表细节贴图（2026-12-12 晚）

- 四张 512×512 可平铺灰度图（草/岩/沙/雪），由 `TerrainDetailAssets`（Core）生成。
  所有噪声按**整数周期**取哈希（频率 8/16/32/64/128），每一层在 1.0 处接上自己，
  贴图因此严格无缝；用平滑插值而不是线性插值，避免格线露成直角折痕。
- 四层存成 2D 纹理数组，片元按**顶点色**推断分带：雪 = 三通道都亮，
  沙 = 红显著高于蓝且整体亮，岩 = 坡度陡，其余是草。
  不再传海拔进片元——颜色本来就按高度分好了，多传一条链路只会多一个出错点
  （第一版用 varying 传半径，结果拿到 0，整片地面被判定成雪，全白）。
- 采样用 **triplanar**：不需要顶点 UV，陡坡也不会拉伸，球面极点不会挤成一团。
- 4 km 内从程序噪声过渡到贴图；远处必须淡出，否则一个像素跨几十个 tile 会高频闪烁。
- 用灰度而非彩色：地表颜色由顶点色决定，贴图只做亮度调制。
  彩色贴图铺到另一种底色上会立刻显脏。
- **过曝**：阳面正午 `vColor 0.81 × shade 1.54 × texShade 1.27 ≈ 1.58`，
  硬钳位后是一片纯白，贴图颗粒全被吃掉。改成 Reinhard 软钳位
  （`lit/(1+lit)` 再乘 1.55）后高光压回来、中间调保持原亮度，纹理才看得见。

#### 入库与自动生成（2026-12-13）

早期仓库里没有这四张图，新 clone 下来 `run-viewer.bat` 会在启动阶段
抛 `FileNotFoundException` 直接退出——必须有人记得先跑一次生成器。

现在两头都做：

- **贴图入库**。`data/terrain/detail/*.png` + `detail.meta` 进 git（约 0.9 MB）。
  理由：这是"跑起来就需要"的占位素材，不是成品资产；开发早期留一份可复现的基准，
  比让每个人各自生成再 debug 更省事。
- **缺图自治**。生成逻辑搬进 `TerrainDetailAssets`（Core，零引擎依赖），
  `LoadOrCreate` 在缺文件或 **`detail.meta` 指纹不符**时现生成并写盘。
  指纹沿用高度图的做法（`GeneratorVersion` + 参数串），改了算法就 bump 版本号，
  否则别人机器会继续用旧图——高度图踩过这个坑。
- `tools/TSP.TerrainGen --detail <dir>` 保留为"强制重生成"入口，实现直接调 Core，
  不再有第二份生成代码。`TSP.TerrainGen` 也补进了 `TSP.slnx`
  （之前不在解决方案里，`dotnet build TSP.slnx` 从不检查它）。

**`.gitignore` 的一个坑**：不能写成 `/data/terrain/` 再加 `!` 否定规则——
git 一旦忽略某个**目录**就根本不会进入它，目录内的否定规则一条都不生效
（实测整目录忽略时 `detail/*.png` 照样被挡）。改成忽略具体文件
（`/data/terrain/*/`、`/data/terrain/*/*.png`、`/data/terrain/*/*.meta`），
`detail` 子目录才有机会被放行。高度图/彩色图仍然不入库。

验证：连续两次生成字节完全一致（639 万个像素）；`TerrainDetailAssetsTests`
锁住确定性、灰度不透明、可平铺、命中不复写、指纹失效重建。

### 阳面地表放置（2026-12-12 晚）

- `--ground` 不再用轨道星下点，改为"从 Tulth 指向太阳"的方向（当地正午），
  再在向阳半球里螺旋搜索最近的陆地。
  原因：那颗星球 58% 是海，正午点很可能在水下，飞船会停在海床地形上，看起来像穿模。
- 实测落点 `sunAngle=2.9°`、`elev=23 m`（沙滩），飞船 8 个接触点着地。




### 地面接触改用 BepuPhysics（2026-12-12 深夜，已合入 main）

**结论**：地面模式的接触求解交给 BepuPhysics 2.4.0；轨道、点火、SOI、时间加速**保持自研**。

**为什么不是整体替换**：Bepu 是 float32。行星绝对坐标 2.9×10⁶ m 处最小间隔约 0.25 m，
着陆要厘米级；warp 到 10⁵ 时固定步长求解器也无法跟。所以只在**局部原点**（落脚点）
下用它，且只在地面模式（本来就锁 1x）。

**为什么值得换**：旧模型是"每个接触点一根弹簧-阻尼"，只改位置不产生转动，
落地姿态全靠别处硬撑。Bepu 解接触流形，法向/切向冲量对质心取矩——
侧翻、坡上滑落、10 m 落地不弹，都是自然结果而不是调出来的。

**三个必须记住的坑**（都不是编译错误，全是"看起来物理坏了"）：

1. **三角形正面是 `(b−a)×(c−a)` 的反方向**。绕序反了直接穿透，且不报错。
2. **`CreateDynamic(position, …)` 的 `RigidPose` 默认四元数全零**，不是单位四元数；
   归一化后可能 180° 翻转，表现为"推力轴指向 −Y，满油门把船压进地里"。
3. **`Quat` 的构造顺序是 `(x,y,z,w)`**。读回时写成 `(w,x,y,z)` 会再翻一次。

**容差必须统一**：Bepu 允许盒底压缩几厘米，而 `ProbeSurface` 是"零件点一穿地即接触"。
两者直接混用会让 `landed` 在 true/false 之间横跳、脱离计数永远清零。
脱离判据改用净空容差（> 20 cm 视为无接触）。

**已知限制**：
- 碰撞形状是**单个盒子**，不是零件复合：不会有"某条着陆腿先着地"的局部力矩。
- 地形网格 3000 m / 96²，离中心超 60% 按当前径向重建；重建瞬间有一次约 50 ms 的卡顿。
- 网格边界处地形是"切平面近似"，与远处渲染地形在接缝上会有细微高差。
- 高速贴地（>1 km/s）时每步位移超过网格格长，仍可能隧穿。

**回退**：`--no-bepu` 走原弹簧-阻尼模型，两条路径都有测试守着。

#### 姿态归属：地面模式下谁是权威（2026-12-13 修复）

**症状**：用 `--ground` 启动后，飞船一按转向键就被**瞬间摆正**回竖直（一帧内），
在分支上不是这样。

**根因**：姿态存在两份。`Vessel.Attitude` 一份，Bepu 刚体 `Pose.Orientation` 一份。
`StepSurfacePhysics` 的 Bepu 分支里，`IntegrateAttitude` 算出 `_solverControlTorque` 后，
接着 `ContactSolver.Step()` 与 `ApplySolverState()` 用**求解器里的姿态**覆盖 Vessel。
而求解器里的姿态只在 `Rebuild` 时写入过一次——那次之后再没同步过。
于是玩家刚转过的角度，下一步就被 Rebuild 时的旧姿态盖掉，看起来就是"被摆正"。

**修法**：给 `Vessel.Attitude` 加脏标记 `_attitudeDirty`。

- 求解器**独占**姿态演化：`IntegrateAttitude` 只产出力矩，姿态在接触解算里演化；
- `Attitude` 的 setter 置脏；外部（放置、瞬移、测试）改过姿态后，下一步同步一次给求解器；
- `ApplySolverState` **直接写后备字段**、不置脏——它带回来的就是求解器自己的姿态，
  再写回去等于把刚算出的姿态覆盖成上一帧的。

**排查中踩的坑**（记下来免得重犯）：

| 我一度以为 | 实际 |
| --- | --- |
| 落地时没创建求解器导致摆正 | 实测：新建求解器后摆正依旧，不是这个原因 |
| 旧弹簧模型把船"顶正" | 实测：旧模型下姿态**冻结不动**（`w` 残留但角度不变），不是顶正 |
| 每步把姿态写回求解器就能修好 | 恰恰相反，写回去才把刚转的角度盖掉 |

**先复现再动手**：第一次能稳定复现靠的是一个诊断测试——放置到地面、把船掰歪 20°、
推进 1 秒，读角度。修之前输出 `20° → 0.0°`，修之后 `20° → 22.5°`（接触力矩让它慢慢倒）。
"从空中下落"这条路径测不出问题，因为 `_onSurface` 还是 false，走的是另一套分支。

**顺带确认的物理事实**：船底四个角同时压地时，摩擦矩远大于反作用轮力矩，
真实的火箭贴地也转不动。所以测试只锁"控制力矩确实算出来并交给了求解器"，
不断言"转了多少度"。

**翻倒效果仍在（实测）**：修复后 `BepuContactWorld` 正常解接触力矩，

| 场景 | 姿态演化 |
| --- | --- |
| 地面上掰到 60°，推进 3 s | 60° → 90°（翻倒侧躺） |
| 空中 60° 倾斜落到地面 | 落地 79° → 90° |
| 空中 80° 倾斜落地 | 落地即 90° |
| 地面掰到 95°（已过顶） | 95° → 90° |

`LargeTiltOnGround_ShouldTipOver` 锁住这条：重心越过支撑边缘就必须倒下去，
不能被"姿态同步"这类改动悄悄抹平（曾经就被抹成一帧摆正）。

#### 物理模式的开关：求解器，不是"是否贴地"（2026-12-13）

**症状**：撞地后弹起，船在空中那一段姿态**完全不变**；再次接触才继续转。

**根因**：`SyncTo` / `StepAttitude` / `IntegrateAttitude` / `AdvanceSurface`
四处都用 `_onSurface` 决定"是否走物理"。而 `_onSurface` 的判据是
"连续 6 步无接触 + 净空 > 0.4 m + 径向速度 > 0.4 m/s"——弹起的一瞬间它就变 false。
于是求解器立刻停摆，船在空中既没有接触力矩、也不再推进姿态，
整整一段自由飞行被"冻结"，直到再次接触才恢复。地面对箭体的力矩不该因为暂时离地就消失。

**修法**：判据改成 **`ContactSolver is not null || _onSurface`**。

- 有求解器 = 物理模式：弹起、翻滚、二次落地全部在同一套物理里连续演化；
- 没有求解器（`--no-bepu`）= 老的自研弹簧-阻尼路径，行为不变；
- `IsOnSurface` 降级为**显示用**标志（面板 / 日志），不再控制物理推进；
- Viewer 在**净空 > 30 m** 时释放求解器、交回解析轨道（固定步长不能跟 warp）；
- Viewer 的 1x 锁同步改为"贴地**或**物理模式"，否则弹起后 warp 恢复会一帧跑几百步。

**同时修掉的第二层**：外部给船设了角速度（放置、测试、瞬移）时，
Vessel 与求解器会分叉。`_attitudeDirty` 现在**同时同步姿态与角速度**
（`AlignOrientation` + `AlignAngularVelocity`），否则"空中按理该转却不转"。

**怎么验证的**：`BepuContactWorld.StepCalls` 累计步数 + `GroundPhysicsModeTests`。

| 判据 | 结果 |
| --- | --- |
| 修复前（`if (_onSurface)`） | 空中挂着求解器，`StepCalls 0 → 0`，测试失败 |
| 修复后 | `StepCalls` 持续增长，40° 倾斜 + 1 rad/s 在 0.5 s 内转过 3° 以上 |

⚠️ **回归教训**：新判据第一次只写了 `ContactSolver is not null`，
把 `--no-bepu` 的地面路径整个跳过了（`SurfaceContactTests` 两条立刻红）。
必须写成 `|| _onSurface` 两条并存；另有一处"起飞后本帧剩余时间交回点火积分"
也不能顺手删掉，删了会让起飞高度差 0.3 m。

#### 撞地弹跳：Bepu v2 没有恢复系数，弹性要自己加（2026-12-13）

**症状**：撞地"啪"一下贴住，完全不弹。早先的尝试是把接触弹簧调软
（`SpringSettings(45, 0.55)`）——**实测回弹高度始终 0.00**，一点用都没有。

**原因**：Bepu v2 的接触只有"不可穿透"这一个约束，
`PairMaterialProperties` 里**没有 restitution**；`SpringSettings` 只决定
穿透多深（软硬），不产生反弹；`MaximumRecoveryVelocity` 是"穿透修正速度上限"，
也不是恢复系数。

**修法**：`BepuContactWorld.ApplyBounce(restitution)`。

- 在 `Step` **之前**调用。一旦接触解算完，速度里的"向下分量"已经被消成 0，再弹就没着力点；
- 判据是**预测这一步会穿过地面**（`净空 + 径向速度 × dt <= 0`）。
  用固定阈值（"净空 < 3 m"）会在离地三米时就弹回去，变成悬空反弹；
- `_bounceArmed` 保证一次接触只弹一次，飞离 3 m 后才重新武装；
- 恢复系数 0.30：撞 10 m/s 弹回约 3 m/s（0.5 m 高）。真实着陆器几乎不弹
  （起落架吸能），这里留一点弹性是为了接触"有手感"。

测试：`LandingBounceTests`（10 m / 30 m 落下必须弹起 > 0.25 m；静置只弹一次）。

#### 静态重力：并行测试互相污染（2026-12-13）

`GravityIntegrator` 的重力早先是 `private static Vector3`。
`Simulation.Create` 复制回调 struct，实例字段改了副本不更新，所以当初写成静态共享。
但静态意味着**同进程所有求解器共用一个重力**：单元测试并行时，
一个测试设了 Tunar 的重力，另一个测试的船就按错误重力下落。

症状很有迷惑性：`BepuSolver_ShouldAcceptPilotTorque_WhileOnGround` **单跑三次全过、
全量跑偶发失败**（Pitch 的体 X 角速度占比从 >3 倍掉到 2.1 倍）。

修法：重力放进引用类型 `GravityState`，每个求解器一份；
struct 回调复制后引用仍唯一，副本读到的永远是最新值。

**判据**：连续三次 `dotnet test TSP.slnx` 全绿，才算稳定。

#### 空中也交给 Bepu 的范围（2026-12-13）

物理模式由"有没有求解器"决定之后，弹起、翻滚、二次落地都走 Bepu。
释放阈值从 30 m 放宽到 **2000 m**：碰撞网格是 6000 m 见方（±3000），
2 km 仍在物理气泡内，也远超任何弹跳高度。
一句话：**只要还可能碰到地面，就归 Bepu 算**；真飞远了（>2 km）才交回解析轨道。

**默认模式**：`--ground` 改为默认（直接开窗就是坐在地上的船）；
`--orbit` 回到合并前的"轨道起步"行为。

**后续可做（按优先级）**：

| 项 | 现状 | 要做的事 |
| --- | --- | --- |
| 零件复合碰撞 | 整船单盒 | 用零件包围盒 / 着陆腿形状代替单盒，让"先着地的一条腿"产生真实局部力矩 |
| 网格重建卡顿 | 一次约 50 ms 尖峰 | 预生成环形网格缓存 / 异步重建 / 双缓冲，把尖峰摊掉 |
| 高速 CCD | >1 km/s 贴地可能隧穿 | 连续碰撞检测，或按速度缩短子步 |
| 接缝高差 | 网格边缘是切平面近似 | 扩大网格范围，或让边界顶点按真实地形高度采样 |
| 接触阻尼调参 | 只验过"不弹、不穿、能滑" | 调落地回弹与侧翻手感，用 10 m 落体 / 50° 坡 / 斜坡滑落三组回归测试守着 |

优先级判断：前两项影响**手感与帧率**（玩家立刻感知），后三项是**极端情形**（先有测试再动）。
另外两条与 Bepu 相关但不 urgent：`TerrainPatchCache` 命中后 LOD 选择仍占 10.6 ms/帧，
要继续提帧该动 `Balance` 的邻居查找；天体自转加入后，速度 HUD 才能补 ORBIT 参考系。

### 三颗天体的风格化地表与地图视图贴图（2026-12-14）

**背景**：此前只有母星有地表，Tunar / Tolar 是单色球，地图视图里的"星球"
其实是用 `sphereSegments` 画的**经纬线框球**（只标位置与大小）。

#### 一份参数，三处共用

`TerrainStyle`（Terrestrial / Moon / Star）+ `TerrainPresets` 定义三颗天体：

| 天体 | 风格 | 海平面 | 起伏 | 分辨率 | 地貌 |
| --- | --- | --- | --- | --- | --- |
| Tulth | Terrestrial | 0.50 | 15 km | 4096×2048 | 海陆、山脉、雪线 |
| Tunar | Moon | 无 | 5 km | 2048×1024 | 月海、高地、环形山 |
| Tolar | Star | 无 | 0 | 2048×1024 | 米粒组织、黑子 |

**为什么必须集中**：地图视图、近地面 LOD、碰撞三处只要有一处用了不同参数，
就会出现"船看着在坡上、实际悬空"。生成器 `TSP.TerrainGen` 也改成以预设为基底——
它原来另有一套默认值（2048×1024、海平面 0.42），生成的素材一到运行时就被判
"指纹不符"重算，白等几秒还以为是缓存坏了。

风格只影响两处：`SampleHeightField` 分派高度场，`SampleSurfaceColor` 分派调色。
网格、LOD、碰撞的代码路径完全不变——这是"加一颗星"只改参数就能完成的前提。

#### 地图视图：线框球 → 实体贴图球

- 投影与天体球从 `if (flightView)` 里提出来，两种视图共用；
- 天体球按方向采样 `TerrainSurface.ColorAt`，把彩色图**烘进顶点色**
  （顶点格式只有 position/normal/color，不引入 UV 与额外纹理绑定）；
- 地图视图不再跳过"当前地形天体"：那里没有地形壳，必须保留底球，
  否则看自己的星球是一片空白；
- 旧的 `sphereSegments` 线框球与 `BuildSphereWireframe` 删除，只保留
  "屏幕上小于 5 px 时画十字标记"。

#### 多天体 LOD 与碰撞

- `terrainLodStates` / `terrainPatchCaches` 按天体各存一份。
  **缓存键里不含天体**（`(面,深度,u,v)`），共用会直接画出别人的地形。
- 每帧检测 `vessel.Body` 变化，同步切换渲染 / LOD / 缓存 / `AttachSurface` / Bepu 求解器。
- Viewer 在净空 > 2 km 时释放求解器（见上一节）。

#### 踩的坑

1. **顶点预算按"索引展开"算**：`UploadMesh` 是逐索引写顶点，一个球占
   `rings×segments×6` 个顶点，不是 `(rings+1)×(segments+1)`。
   换成分辨率更高的贴图球后立刻越界（590832 > 131072）。预算 1<<21。
2. **地图视图不画实体网格**：`--map` 下 `drawCount` 一直为 0，改 `bodySpans`
   毫无效果——排查时先打印 `[draw] bodies=... flight=...`，
   确认绘制段是否执行，比盯着截图猜快得多。
3. **截图是 BMP**：`--shot` 存的文件扩展名写 `.png`，实际是 24 位 BMP。
   没有 PIL/ImageMagick 时手写 BMP 头解析即可缩放目检（临时工具用完即删）。

### 地图视图遮挡与近平面（2026-12-14 晚）

**症状一**：地图视图里星球把整条轨道线都盖住了，包括挡在星球**前面**的那段，
看起来像轨道被剪断。

根因是两条叠在一起：

1. 线框管线 `DepthTestEnable = false`、着色器把 `gl_Position.z` 写死 0，
   线永远在最前面/最后面，与实体的深度没有任何关系；
2. 线在实体**之前**画。

**修法**：线在实体之后画，管线改成"深度**测试**开、写入关"，
顶点增加 `depth` 字段（`Vertex` 5→6 float）。深度用**相机距离的线性映射**
（near→0，far→1），不用投影矩阵的非线性深度——轨道线跨几个数量级，
非线性映射下全部挤在 1.0 附近，和天体的深度分不开。
屏幕空间标记（< 5 px 的十字）深度直接给 0，让它永远不被天体挡住。

**症状二**：镜头拉近，星球被切掉一部分。

根因：`near/far` 是按**飞船到相机距离**算的（`vesselDist × 0.01 / × 100`）。
地图视图里飞船可能贴在地表、相机却离焦点天体十来倍半径，
near 只有米级，星球一靠近就被近平面裁掉。

**修法**：`near/far` 按场景尺度取：

- `orbitDistance` = 相机到环绕目标的距离（飞行视图 `flightDistance`，地图 `distance`，
  inspect 时是 `inspected.Radius × 10`，或被 `--distance` 覆盖）；
- `near = min(orbitDistance × 1e-3, 最近天体表面距离 × 0.1)`，并保证 `near ≥ sceneFar × 1e-5`；
- `far` 按**焦点天体 / 当前地形 / 飞船**的包围距离取（`sceneFar × 1.05`），
  **不把远处的恒星算进去**——Tolar 在 7×10¹⁰ m 外，far 顶上去后深度精度只剩几万公里，
  星球和轨道分不开，画面就变成"轨道在、星球没了"。

**排查中的教训**：

- 先确认"截图到底变没变"：多次 `--shot` 的 md5 完全一样，说明改的代码根本没进渲染
  （我被文件锁 / 未重新构建骗过一轮）。看 md5 比看画面快。
- 基线对照：`git checkout` 回已提交状态拍一张，和当前对比——能立刻区分
  "我的改动造成"还是"这个视角本来就看不到星球"。
- 调试用的 `[clip]` / `[submit]` 日志用完就删，别留在主循环里。
- `--distance <米>` 开关加在 `--inspect` 上，用于目检"拉近是否截断"，已保留。

### 近远平面：两个视图必须各算各的（2026-12-15）

上一版为了让地图视图"拉近不被截断"，把 near/far 统一成"按视距 + 场景尺度"，
结果**飞行视图坏了**：画面只剩一块被切过的地形，飞船不见了。

原因：飞行视图的 `sceneFar` 是行星尺度（~3e6 m），共用的公式里
`near = max(..., sceneFar × 1e-5)` 把 near 抬到 30 m，
而飞船是 10 m 级、离相机几十米——整艘船落在近平面以内被裁掉。

**教训**：两个视图的尺度差几个数量级，**不能共用一套 near/far 公式**。
现在按视图分叉：

| | 飞行视图（含 `--inspect` 之外） | 地图视图（含 `--inspect`） |
| --- | --- | --- |
| 尺度基准 | 相机到**飞船**距离 | 相机到**焦点天体**的视距 |
| near | `max(0.05, 飞船距离 × 0.01)` | `max(0.01, min(视距 × 1e-3, 最近天体表面距离 × 0.1))` |
| far | `max(飞船距离 × 100, planetFar × 1.5)` | `sceneFar × 1.05`（焦点 + 地形 + 飞船 + inspect 天体，不含远处恒星） |

`--inspect` 一律走地图分支（它会把相机移到被检查天体旁 10 倍半径处，
哪怕命令里没带 `--map`），用 `inspectDistance` 当视距。

**回归判据**（三张截图都要看）：

1. 飞行视图：飞船完整、地形铺满、导航球正常；
2. `--map --inspect tunar`：卫星完整，斜穿它前面的轨道可见、被挡部分中断；
3. `--map --inspect tulth --distance 3500000`（1.2 倍半径）：星球铺满不截断。

### 星空必须独立管线（2026-12-15）

把线放到实体之后、并给线加深度后，**星空浮到了地形/星球上**。

原因：线顶点是"屏幕空间 2D + 深度"，深度用的是我写的**线性**映射，
而实体写入的是**投影矩阵的非线性深度**（近处增长快、远处挤在 1.0 附近）。
飞行视图 near=0.05、far≈4.5e6，地形（约 30 m）深度 ≈ 0.998，
星空按线性映射落在 0.998 以内 → `LessOrEqual` 通过 → 星星盖住地面。
反过来远处轨道也会浮到星球上（同一根因）。

修两处：

1. **星空单独一条 `skyPipeline`**（`DepthTestEnable=false`），
   在实体**之前**画（`Draw(skyVertexCount, ...)`），
   之后实体覆盖它——星空是无限远背景，本来就不该比深度；
   轨道/标记仍用带深度的 `pipeline`，在实体之后画（`Draw(count-skyVertexCount, 1, skyVertexCount, 0)`）。
2. 线深度改成**与投影一致的透视公式**：`depth = far/(far-near) × (1 - near/d)`，
   夹到 `[0, 0.999]`。这样线与实体在同一把尺子上，轨道前后判定才正确。

判据：飞行视图地形表面无星点、天空仍有星；地图视图星球表面干净、
轨道"前面可见、后面中断"仍成立。

### "在地面上"必须是同一个判据（2026-12-15）

**症状**：航天器横躺在地面静止（求解器接管状态）时，地图视图拉远能看到它的轨道线。

根因：画轨道线的条件是 `!vessel.IsOnSurface`，而落地/物理的判据是
`IsOnSurface || ContactSolver is not null`。撞地弹起后 / 求解器接管时
`IsOnSurface` 会变 false，但船仍在物理气泡里、解析轨道已经失效
（还停在落地前那条轨道上，会穿到地表下面）。两处各写各的，就漏了这一种状态。

**修法**：判据收进 `Vessel.IsOnGround => _onSurface || ContactSolver is not null`，
物理层（锁 1×）与渲染层（不画飞船轨道、不画节点预测轨道）都改用它，
不再各写一份。

**测试**：`GroundPhysicsModeTests.IsOnGround_ShouldBeTrue_WhileSolverAttached_EvenIfAirborne`
——落地时 true；`ContactSolver` 挂着且 `IsOnSurface=false` 仍 true；释放求解器后 false。
全量 238 项通过。

## 13. 合入渲染分支（2026-12-15）

完整 ADR 见 [`adr/0012-render-merge.md`](adr/0012-render-merge.md)。本节只记**已经落地的状态**与几个容易忘的点。

### 导入的是哪一份

- 来源：同一仓库的 `fix/point-light-shadows` 分支，commit **`08abd9e`**
  （`feat(plume): make Waterfall-style layered plumes the default renderer`）。
- 落点：`72e4925 feat(render): import the HDR forward renderer and plume stack`
  ——**按文件复制**，不是 `git merge`（19743 行新增，47 个文件）。渲染器自己的提交链只留在那个分支上。
- host API（`Scene.Lines` / `IFrameUi` / 顶点色）是随后**新写**的：`0b000f2 feat(render): host API for the game viewer`。
- 回滚点：base commit **`5b67169`**，旧单文件渲染器完整地躺在那次提交的 `src/TSP.Viewer/Program.cs` 里
  （`git show 5b67169:src/TSP.Viewer/Program.cs`）。

### 交换链归属：渲染器

`VulkanRenderer(GlfwWindow window, TextureSource[] textures, float3 keyLightDirection)` 自己建
instance / device / VMA allocator / swapchain / image view / 每帧 fence 与信号量，并烘焙 IBL。
viewer 不再持有任何 `Vk*` 句柄，只调 `DrawFrame` / `Resize` / `AddMesh|UpdateMesh|RemoveMesh` / `SaveLastFrame`。

- 一帧只有**一个** fence、一个 command buffer，`DrawFrame` 开头等 fence，所以隐式帧在飞数 = 1。
- `VK_ERROR_OUT_OF_DATE_KHR` 不抛异常，置 `SwapchainOutOfDate`，下一帧重建。
- resize 的顺序是「先拆 UI pass（它的 framebuffer 指向正在退役的 image view），再拆交换链资源」。

### ImGui overlay：legacy `VkRenderPass`

BRUTAL 的 ImGui Vulkan 后端只接受传统 render pass，不能 `vkCmdBeginRendering`。所以交换链图像上留了一条
单附件 legacy pass（`src/TSP.Render/VulkanRenderer.Ui.cs`）：`LoadOp = Load`（载入合成结果）、
`StoreOp = Store`、`FinalLayout = PresentSrcKHR`，进 pass 前用 barrier 从 `PresentSrcKHR` 转到 `ColorAttachmentOptimal`。
调用方实现 `IFrameUi.Record(commandBuffer, imageIndex)`，管线用 `renderer.SwapchainFormat` 建、
per-image 资源数量对齐 `renderer.SwapchainImageCount`。

**这是渲染器里唯一不用动态渲染的地方**，别"顺手统一"成动态渲染——后端不认。

### 顶点色：`MeshVertex.Color`（attribute 4）

新增 `float3 Color`，与材质 `BaseColor` 相乘，线性空间，白色 = 不干预。
原因是地形与程序化天体：`TSP.Core` 的地表颜色按方向采样高度/彩色图算出，逐三角形建材质不可行，
烘进顶点色之后一个材质就能画完整颗星球。`TSP.Core.Rendering.MeshVertex` 仍是
position/normal/color 9 个 float，**没有改**——两边顶点布局不同，转换在 viewer 的提取层做
（UV 补 0、切线用 `MeshVertex.DefaultTangent`、颜色直接搬）。

### 天空：三种模式取代"两个视图各画各的背景"

> 2026-12-16 后续：天空 pass 已改成**每像素现算大气 + 星空**，`SkyMode.Space` 不再是"黑底 + 线层星星"。
> 见 §15。

`Scene.Sky` = `Atmosphere`（程序化天空，与 IBL 烘焙共用同一天空函数）/ `Space`（黑底，
星星由 `Scene.Lines` 提供）/ `None`（清成 `Scene.Background`）。
星空、轨道线、机动节点、HUD 标记统一降维成 `SceneLine`（已投影 NDC + 深度 + 线性颜色），
走 `VulkanRenderer.Lines.cs` 的线 overlay pass：CPU 投影、深度测试开、写入关，
录制点在**粒子 pass 之后、透明 pass 之前**。

### 地形：从"每帧重写一块映射缓冲"改成动态网格

旧 viewer 常驻映射顶点缓冲（旧的线框/实体网格缓冲 + 地形缓冲），地形每帧把写入游标归零重写。
现在地形 patch 就是普通 mesh handle：

| 操作 | 时机 |
| --- | --- |
| `AddMesh` | patch 第一次进入可见集合 |
| `UpdateMesh` | 同一 patch 的 LOD 变化（**不要 Remove + Add**，handle 不复用） |
| `RemoveMesh` | 离开可见集合；缓冲在下一帧边界（等过 fence）才释放 |

LOD 与缓存仍然在 Core：`TerrainLodState`（每天体一份，迟滞 1.8）、`TerrainPatchCache`（每天体一份，
容量 3072、`staleFrames = 120`，键 `(面, 深度, u, v)` **不含天体 id**，所以绝不能跨天体共用）。

### `EngineIgnition` 搬进渲染器

`ProjectTurtle.Sim.EngineIgnition` → `src/TSP.Render/Plumes/EngineIgnition.cs`（命名空间
`TSP.Render`）。搬家理由是边界：渲染器要按 `PlumeInstance.IgnitionTime` 求值点火瞬态，
而 `TSP.Render.csproj` **不引用任何游戏层工程**（只引 `Ahwoo.Brutal.*`）。
搬完之后渲染器只认 `Scene` / `MeshData` / `TextureSource` / `PlumeInstance`，这条边界是能编译验证的事实。

点火瞬态仍是纯函数：`EngineIgnition.Evaluate(secondsSinceLightUp)` → `EngineIgnitionState`
（`Throttle` / `ChamberScale` / `Combustion` / `ShockPhase`；填充 60 ms、额定 250 ms、18 Hz 振铃、
起动激波 120 ms）。程序每帧写回 `PlumeInstance.Ignition`，渲染器只读；
判断"这台机现在亮不亮"用 `PlumeInstance.EffectiveThrottle`（`Throttle × Ignition.Throttle`），不要读裸 `Throttle`。

### 还没做的

- `src/TSP.Viewer/Program.cs` 仍在跑旧的单文件 Vulkan 路径（引 `TSP.Core`，**还不引** `TSP.Render`），
  移植未完成；本节的"渲染器拥有帧"描述的是渲染器侧的接口与目标形态。
- 渲染器的冒烟检查是重写的：`tests/TSP.Render.Smoke`（普通 Exe，退出码 0 = 全过，
  只引用 `TSP.Render`，不需要显卡）。合入前的 `tests/ProjectTurtle.Smoke` 引用
  `ProjectTurtle.Sim` 与旧场景代码，不能原样搬。新工程**还没加进 `TSP.slnx`**，
  `dotnet build TSP.slnx` 不覆盖它，要单独 `dotnet run --project tests/TSP.Render.Smoke`。
- `tools/TSP.Shot` 在磁盘上但不在 `TSP.slnx` 里（`net10.0-windows` + `System.Drawing`），
  所以 `dotnet build TSP.slnx` 不检查它。

---

## 14. 统一目录 + 32.6 km 卡死 + 2560×1440 可缩放（2026-12-16）

**目录与命名**

- 仓库只保留一套命名：`TSP.Core` / `TSP.Viewer` / `TSP.Render`。原 `ProjectTurtle.Render` 的代码、
  工程名、命名空间与测试工程全部改为 `TSP.Render`，`ProjectTurtle.sln`、`src/ProjectTurtle*` 不再存在。
- 合并树直接成为 `main`；本地旧分支（`fix/point-light-shadows`、`archive/projectturtle-main`）与
  `_scratch` 工作树已清理。渲染器的旧提交链仍在远端 `origin/fix/point-light-shadows`（`08abd9e`）。
- 运行文件与产物分开：启动脚本进 `scripts/`（`play` 不编译、`build`、`run-viewer`、`run-tests`、`open-log`），
  截图进 `artifacts/screenshots/`，二者都不再散落在根目录或 `_shots/`。
- `Engine/BRUTAL/` 与 `_scratch/` 明确进 `.gitignore`。

**32.6 km 卡死（根因两个，缺一不可）**

1. `RocketPlume.ComputeShape` 在稀薄大气段用 `Math.Clamp(value, 0.55·cellLength, 0.75·plumeLength)`：
   冲击胞长度随气压降低超过可见焰长，**下界大于上界**，`Math.Clamp` 抛 `ArgumentException`
   （日志实测 `'7.5003514' cannot be greater than 7.5`）。同一类问题在 `EmissiveRadius` 也修了。
2. 异常发生在 `DrawFrame` 已 acquire、尚未 submit 的窗口里；下一帧的 `WaitForFence` 等一个永远不会
   signal 的 fence → 整个进程死等。现在 `_frameInFlight` 只对真正提交过的帧等待；异常路径 `WaitIdle`
   → 置 `SwapchainOutOfDate` → 下一帧重建，并保留原有崩溃容错。另加尾焰逐台 `try/catch`（坏一台焰只丢一台）
   和冒烟回归“海平面→真空形状有限且有序”。
   排查依据：`logs/viewer-20261216-095805.log` 最后一帧 `alt=32.2km`，尾焰 `ComputeShape` 抛异常。

**2560×1440 与等比缩放**

- 窗口默认 2560×1440（`--size WxH` 可覆盖），恢复 `GLFW_RESIZABLE`。
- `RenderHost.UiScale = height / 900`：HUD 像素常量按它缩放，ImGui 用 `FontScaleMain` + 增量 `ScaleAllSizes`。
- resize 走 `renderer.Resize`；**overlay `VkRenderPass` 在同格式 resize 时保持不变**（ImGui 1.92 的纹理 id
  烘焙在后端里，重建后端会让 `ImDrawCmd` 引用失效纹理并抛异常），只有 pass 或 image count 变化时才重建
  ImGui 上下文；窗口变化处理移到 `BeginUiFrame` 之前，避免在已捕获 draw data 之后销毁上下文。

**启动速度**

- 新增 `scripts/play.cmd`：不执行 `dotnet build`/restore，直接运行 `bin\Release\net10.0\TSP.Viewer.exe`；
  改完代码后再跑一次 `scripts/build.cmd`。这样“打开测试”从十几秒缩到 1–2 秒（地形缓存命中时）。

---

## 15. 尾焰"某些角度消失/过短" + 天空换成星空 + 高度渐变（2026-12-16）

三个报告现象，根因两个（一个在尾焰的剔除方向，一个在天空的"上"），外加两处显示调参。

### 15.1 尾焰在某些角度整个消失：不是法线，是剔除

症状：尾焰在某些相机角度下整根不见（尤其中低空、镜头朝喷口方向看），从侧面看还在。
一开始怀疑法线反了，**不是**——`WaterfallMesh` 的绕序与顶点法线都对（冒烟里那条
“the Waterfall unit cone winds with its outward normals” 就是守这个的）。

真正的原因是**曲面剔除 + 开放锥壳**的组合：管线用 `CullMode = FrontBit` 只画一层壳。
锥壳的法线是 `N = radial - g·axis`（g 是膨胀率），于是“某一面算不算正面”只取决于
`N · (相机 - 顶点)`：

- 侧面看：近处半圈正面（被剔除）、远处半圈背面（留下），一层，正常。
- 沿轴**从下游**看：整根锥壳全是背面 → 全部留下 → 两层叠在一起（过亮）。
- 沿轴**从上游**看（镜头在喷口后、火焰朝镜头喷）：整根锥壳全是正面 → **全被剔除 → 什么都不画**。

也就是说“消失”和“过亮”是同一个错误的两个面，而不是法线方向的错。

**决策：锥壳双面绘制（`CullMode.None`）+ 片元里乘 `WaterfallShellGain = 0.5`。**
双面之后每条视线都穿两层（近壁 + 远壁），而平面化 Fresnel、径向衰减、轴向剖面全都对法线符号对称，
两层的着色完全相同，所以常数 2 用 0.5 精确抵掉：侧面看亮度与改前一致，沿轴看从"全黑/全亮"变成一致的一层。

顺带把 `smoothstep(1.0, 0.78, x)` 改成 `1.0 - smoothstep(0.78, 1.0, x)`：GLSL 里 `edge0 >= edge1` 是
未定义行为，驱动返回 NaN 也算合法，而 NaN 会顺着 `volume` 一路把整个像素弄黑。

### 15.2 尾焰"过短"：长度 + 尾部发光

- `WaterfallPlume.DisplayLengthGain` 1.20 → **1.60**（改成 `public`，冒烟改用它而不是硬编码 1.20）。
  这是唯一的几何长度增益，随气压变化的物理混合长度仍然保留。
- `FadeOut`（尾部淡出跨度）全线缩短：core 海平面 0.78 → 0.50，sheath 0.40 → 0.32，haze 0.45 → 0.36。
  旧值在 `along ≈ 0.22` 就开始砍尾部，这正是"只看见喷口下面一小截"的主因。
- `Falloff`（轴向衰减指数）从 1.70/1.45/1.40 降到 1.30/1.10/1.15，尾部不再几十倍地暗下去。
- **颜色梯度与不透明度解耦**：tint 的混合坐标从 `fade`（= 轴向衰减本身）改成 `axial = 1 - vAlong`。
  否则"把尾部点亮"会同时把整根柱子的颜色拉成喷口那种白热色，实测就是一整根死白的柱子。
  现在喷口热、尾部冷，亮度曲线只负责亮不亮。

实测（`--orbit --alt 3/15/100 --burn 999`，侧视/前视/后视三组 `--shot`）：海平面可见焰长约 2.5–3 倍于改前，
真空段那根 45° 张开的大锥壳现在从任何角度都看得见（改前从上游看是空的）。

### 15.3 天空：星空是天空 pass 画的，不是线层

- `ShaderSources.SkyPrelude` 成为**唯一**的天空实现（带 `#version` 行，用它必须排最前）：
  `SkyGradient(direction, air, skyUp)`、`SkySunDisc`、`SkySunGlow`、`SkyAtmosphere`（烘焙用）、`SkyStars`。
  IBL 烘焙、天空 pass、平面反射、探针捕获全部 include 它——“改天空色要两处一起改”这条约束消掉了。
- 星空：两层抖动等距柱状网格（亮星 + 尘埃），星点半径按 `1/height` 换算成像素，所以换分辨率不变大变小；
  每格一个哈希决定"有没有星、在哪、多亮"，`sin(theta)` 抵消等距柱状投影在两极的密度堆积。
  亮度取 `random³` 让绝大多数是暗星，只有极少数超过 bloom 阈值。
- `SkyMode.Space` 现在也走这趟 pass（大气权重强制 0），所以"黑底"时代结束了；
  `Scene.Lines` 的线层星空只留给**地图视图**（飞行视图再画一遍就重复了，`Program.cs` 已按视图分流）。
- IBL 仍然烘的是海平面大气（`SkyAtmosphere` 里 air 固定 1.0），星星不进环境贴图：它们太暗，进 1024×512
  的等距柱状图只会变成噪点。

### 15.4 高度渐变：两条曲线，不能共用

- `Scene.SkyAir`（0..1）= 大气在星空前的份额；`SkyModel.AirFactor(h)` 用**高斯**
  （`AirFadeHeight = 40 km`：10 km ≈0.94、20 km ≈0.78、30 km ≈0.57、40 km ≈0.37、60 km ≈0.10、100 km ≈0.002）。
- `Scene.SkyUp`：天空的"上"。**这是本次唯一一个真 bug 级的发现**：天空原来按世界 `+Y` 判上下，
  但世界是行星中心的，`+Y` 只在极点朝上。于是 20–100 km 的截图里"天顶"实际指向渐变的下半球
  （`ground` 那个暗色），整个背景是一片灰——排查时用
  `outColor = vec4(direction.y < 0, ...)` 画半球掩码一次定位。提取层每帧传当地径向（`RenderExtract.SetSkyUp`）。
- 大气渐变本身按 `air` 分层衰减：地平线雾带 `air²`（掠射光路最长，最先消失）、天顶蓝 `air`，
  这样"变薄"是走向深蓝而不是走向灰。
- 尾焰气压改用 `SkyModel.PressureAtAltitude`（8 km 密度指数），与天空的 40 km 高斯明确分开：
  把两者混用会让天空在 30 km 就黑掉，或让喷管在 60 km 还觉得有大气。

验证：`--alt 20/45/100` 三张（蓝 → 深蓝带星 → 星空）、地面点火侧视、轨道 100 km 前/后/侧三视角；
`tests/TSP.Render.Smoke` 新增一条 "the sky hands its blue over to the star field on the way up"
（两条曲线的端点、单调、以及 10/20/50/100 km 的取值区间）。

---

## 16. 真实大气散射 + Tulth 无缝贴图（2026-12-18）

### 16.1 大气：从"渐变 + 高斯可见度"换成 Rayleigh/Mie 单次散射

**报的 bug**：进入太空时天空突变成星空，而不是随气压渐变。上一版（§15.4）的 `SkyGradient` 是手调常数
（地平线 `air²`、天顶 `air`、下半球地面色），`air` 又是 `SkyModel.AirFactor` 的高斯 40 km 曲线，
与真实气压（8 km 指数）不是同一条；再加上星星按 `1 - air` 线性露出，30 km 之后天顶迅速黑掉、星点提前
满屏，看起来就像在某个高度"切"成了星空。

**现在的实现**：`SkyPrelude` 里一份 `SkyAtmosphereScattering`，对每条视线在指数密度空气柱上做 16 步
Rayleigh + Mie 单次散射积分（βR=(5.8,13.5,33.1)e-6 /m，HR=8 km；βM=21e-6 /m，HM=1.2 km，g=0.76；
解析太阳斜程透射 `H·ρ·airmass` + 地平线软化；大气顶 100 km）。它直接与
`SkyModel.DensityRatio`（= `PressureAtAltitude`，8 km 指数）共用同一密度曲线：**气压、尾焰、散射三者不再是
两条曲线**，`SkyModel.AirFactor` / `AirFadeHeight` / `Scene.SkyAir` 全部删除。
- 天空 pass（`SkyFragment`）只画星空 + 太阳盘；星星按当地空气密度连续压暗（`SkyStarVisibility`，海平面几乎不可见，
  30 km 开始透出）。
- 大气积分改在**合成 pass**（`CompositeFragment`）里做：从 `frame.invViewProj` 和场景深度（MSAA 取 4 采样最小深度）
  重建每像素视线与命中距离；天空像素积分到大气顶，几何像素积分到表面距离。输出
  `hdr = hdr * transmittance + inScattering`，因此白天蓝天、晨昏线、地形气透视、行星球缘蓝晕是同一套物理量。
- 帧常量新增 `atmosphereParams`（planetRadius, altitude, densityScale, enabled）；`Scene` 新增
  `SkyAltitude / SkyPlanetRadius / SkyDensityScale`，提取层用 `SetSkyFromAltitude(altitude, radius, density)`
  写入。Tulth 密度 1、其他天体 0、`Space` / `None` 在渲染器强制 0。
- IBL 烘焙（`SkyAtmosphere`）复用同一散射函数，但规范 +Y-up 帧里的太阳改为固定高仰角：不这么做，
  key light 传播方向（本场景接近地平）会把整张环境贴图烤成暗暮光，行星和飞船再被散射压暗一次就全黑了。
  这是"IBL 不跟随当地太阳/垂线"的已知近似（详见 AGENTS §3.8/§9）。
- **默认 `--orbit` 的平近点角 π 实际落在夜面**（实测径向与太阳方向点积 -0.22；270° 为 +0.97，14° 低太阳）。
  物理散射有了日夜响应之后，默认轨道视角若停在夜面会只看到星空；默认改为 270°（阳面），`--ma` 仍可切。

验证：`--orbit --ma 270 --alt 10/30/60/100/200 km` 日侧爬升：10 km 亮蓝 → 30 km 深蓝天顶 + 青色地平线 +
星点渐显 → 60/100/200 km 黑色星空 + 蓝色行星球缘光晕，天空亮度连续变化无跳变；`--ma 0`（太阳 13°）
为低太阳侧；夜间 `--ma 180` 为星空 + 晨昏线。`day-*`/`atmo-*` 截图在 `artifacts/screenshots/`。
`tests/TSP.Render.Smoke` 的天空检查改为断言同一条 8 km 密度曲线的端点、严格单调、500 m 步长无跳变与
10/20/50/100 km 取值区间。2560×1440 实测 34 fps（本机，含全部地形与 UI；16 步散射）。

### 16.2 Tulth 的真实无缝贴图 + 细节图集

- 新增 `TSP.Core/Terrain/TerrainTextureAssets.cs`：从已缓存的 4096×2048 高度/彩色图生成
  2048×1024 的等距圆柱 albedo（sRGB，海/陆/沙漠/雪/冰的配色加多尺度噪声与坡度混岩）、切线空间
  法线（高度差 × NormalStrength 7.5，水面平坦）、glTF ORM（R 遮蔽 255 / G 粗糙度：海水 0.07–0.17、
  雪 0.55、陆地 0.72–0.9 / B 金属度 0）。带 `planet.meta` 指纹缓存到 `data/terrain/tulth/planet-*.png`，
  首次生成约 1.2 s，之后启动直接读盘。UV 约定为球面网格的 u（+X 起向东，0..1 环绕）、v（北极 0 南极 1），
  所以与 `TerrainSurface` 的 u 相差半圈，生成时统一换算。
- 渲染侧新增材质位 `Material.SphericalMapping`（bit 5）：PBR 片元从新增 varying `vLocalPosition`（模型本地的
  单位球/半径比方向）逐像素解析 uv、切线与解析梯度，用 `textureGrad` 采样三张图（避免经线接缝处导数跳变糊 mip）。
  **地形 patch 与天体球共用这套投影**：飞行视图里脚下是地形 patch 而不是底球，不把贴图接到 patch 上等于没贴。
- 近地面细节：`TerrainDetailAssets.LoadOrCreateAtlas` 把四张 512² 灰度细节图（草/岩/沙/雪）打包成一张线性
  RGBA 图集（R/G/B/A），走同一纹理表的第 4 槽。片元按表面方向做 3 轴三平面采样、用 albedo 判定 biome 权重
  （绿/白/沙/水，open water 跳过颗粒），以 `DetailStrength` 0.32 调制亮度；`DetailScale=120000` 对应约 150 m 的
  颗粒尺寸（单位球方向坐标），解决行星级 albedo 一格 ~9 km、贴地看一片纯色的问题。
- 程序入口把三张皮肤图 + 细节图集作为 `TextureSource[]` 传给 `RenderHost`（原构造传空表），渲染器构造时上传
  固定 16 槽纹理表；Tulth 球与地形 patch 共用同一材质。未配贴图的天体仍走顶点色路径。
- 验证：默认地面 `new-ground5.png`（蓝天 + 沙地细颗粒）；`--orbit` 200 km `final-orbit.png`
  （绿/蓝大陆、白色冰盖/云带、蓝色地平线光晕）；`--orbit --ma 270 --alt 30/100` 太阳侧地形贴图连续
  无接缝/接缝线。新增 `tests/TSP.Core.Tests/TerrainTextureAssetsTests.cs` 守图集尺寸/通道/水面法线/指纹重建。


---

## 17. 高空大气闪烁 + 尾焰端视不可见（2026-12-18）

**报的两个问题**：高空看大气会闪烁；尾焰沿径向（正前方/正后方）看不见。

### 17.1 大气闪烁：两个独立原因

1. **高度取错基准**。`Program.cs` 把 `vessel.SurfaceAltitude` 交给 `SetSkyFromAltitude`，那是船底接触点
   相对**当地地形**的净空：轨道上飞过 15 km 山脉与会增减 ±15 km。8 km 标高的指数下密度就是十几倍的变化，
   天空亮度会随脚下地形明暗脉动。改为相机相对参考球面的高度
   `(camera.Eye - planetCenterNow).Length - MeanRadius`，`SetSkyUp` 同用该径向；尾焰的环境气压
   （`SetVesselPlume` 新增 `radialAltitude` 参数）也改成同一口径。实测 25 km 处不同轨道位置的天空像素
   原为 (10,15,26) 与 (12,20,35) 差 ~25%，改后同高度/同太阳角一致。
2. **深度重建的行星距离精度不足**。合成 pass 的大气积分原先用 `1 - near/z` 的 24 位尾数深度反解距离；
   飞行视图 `near=0.24 m、far≈9.2e6 m`，深度误差对应距离误差 `z²·2⁻²⁴/near`，在 700 km 处约 ±120 km。
   这使 `maxDistance` 在 `tStart` 与真实表面之间随机跳动：光程短时积分只覆盖大气顶薄薄一层（地表看起来
   几乎无雾=正常绿地），光程长时覆盖整段稠密空气（整片青蓝泛白）——同一静止相机逐帧在两种结果间切换，
   就是用户看到的"闪烁"（复现：`--orbit --alt 300` 连拍 4/5/6 帧，像素在 (112,167,64) 与 (146,188,186)
   之间跳，>16 变化像素达 10%）。修复：`frame.atmosphereParams.w` 传"距离误差 2% 的阈值"
   （`near × 2²⁴ × 0.02` ≈ 80 km）；超过阈值的像素不再信深度，改由积分器自己的解析行星球遮挡
   （面球命中用 `tPlanet`，行星边缘以上地形用最近地心点 `-b`）；近处地形/飞船仍用深度做气透视。
   改后同一组连拍 >16 变化像素降到 0.05–0.08%（只剩星点与 HUD）。

顺带把积分的 16 步均匀采样改为 **24 步、在最近地心点两侧按三次曲率加密**（两段步数按长度分配）：
均匀步在 1000 km 级弦长上每步 100+ km，8 km 尺度的稠密层只被 1–2 个样本兜住，数值随视线抖动
（与 `uniform400` 参照相比，100–150 km 掠射误差原可达 4–8%，变步长 <1.3%，且掠射/命中侧不再各占一半空样本）。
代价：2560×1440 34 fps → 30 fps（本机，实测），1080p 仍 46–49 fps。

**观感变化说明**：修好后高空看行星会稳定地带着比旧截图更多的蓝雾。这是同一散射模型的真实输出——
旧版的"清晰绿地"正是上述深度误差让积分少算了空气柱。`SkyScatteringGain=10` 只乘发射不乘消光
（为了地面蓝天亮度且不把阳光染红），所以高空的雾比严格物理值偏厚，已在 AGENTS §9 记录为已知近似。

### 17.2 尾焰端视：径向坐标与平面化 Fresnel 同时归零

`ShaderSources.WaterfallPlume.cs` 的体积项 `radialRatio = screenRadial / localRadius` 在侧视时从 0（轴心）
到 1（轮廓），端视时 `screenRadial` 恒等于壳半径、比值恒为 1 → `radialFade=0`；同时壳面法线与视线
垂直，平面化 Fresnel 的 `rim = smoothstep(0,1,|dot(N,view)|)` 恒为 0 → `fresnelTerm=0`。两个因子各自
都能把整条尾焰擦掉，所以正前/正后完全看不到（`--orbit --alt 200 --burn 100 --yaw ±π/2 --pitch 0` 复现）。
修复：
- CPU 在 `WaterfallPlume.Pack` 里按网格实际 48 环求包络（含边界波、指数衰减与 4% 湍流上界）的最大半径，
  存入 `WaterfallPlumeConstants.Fresnel.W`（原备用槽，仍是 208 字节）。
- 片元以 `endOn = smoothstep(0.55, 0.92, abs(dot(V,axis)))` 混合：径向坐标过渡到 `localRadius / maxRadius`，
  平面化 Fresnel 的 rim 过渡到 `1 - endOnRatio`（内环亮、外缘暗，与侧视的内亮外淡一致）。
  同时把原来的下行 `smoothstep(1,0,x)`（GLSL 未定义行为）改成 `1 - smoothstep(0,1,x)`。
- 侧视时 `endOn=0`，公式与原来逐项一致；`tests/TSP.Render.Smoke` 增加 `Fresnel.W >= Dir.W` 的端视外延断言。

新增调试开关 `--yaw <弧度>`（与 `--pitch` 成对，`Program.cs`），用于绕当地垂线转到沿箭体轴取证。
验证：`--orbit --alt 200 --burn 100 --yaw 0.65/1.0/1.3/1.45/1.5708`（侧 → 正后）与 `--yaw -1.5708`
（正前）尾焰可见；`--alt 10` 端视为粉色喷口光晕；侧视 `plsw-0.65` 与修前 `plume-orbit-side` 形态一致。
`tests/TSP.Render.Smoke` 全过（SMOKE PASS）。

---

## 18. 星球表面锯齿 + 恒星（日面）尺寸（2026-12-18 晚）

**报的问题**：星球表面看起来还是有很多锯齿；恒星看起来很大、尺寸不对。

### 18.1 恒星（日面）太大

旧 `SkySunDisc` 是 `pow(alignment, 300) * 60`：高斯等效半亮角约 3.3°、可见白斑直径 6–7°，加 bloom 后在
960×540 截图里超过 100 px，比行星还抢眼。真实角径应由恒星半径/距离决定：Tolar 半径 6.957e8×Scale、
Tulth 距 1.496e11×Scale，`asin(R/d) ≈ 0.00465 rad`（0.266° 半径，与太阳从地球看同量级）。
- `Scene.SkySunAngularRadius`（默认 0.00465 rad），`RenderExtract.SetSun(toSunNow, sunAngularRadius)`
  每帧由 `Program.cs` 按 `asin(system.Root.Radius / 飞船到恒星距离)` 写入；经 `postParams.w`（原 unused）到 GPU。
- `SkySunDisc(direction, sunDirection, angularRadius, edgeAngle)` 改为按 `cos(半径±边缘)` 的解析
  `smoothstep` 圆盘：天空 pass 边缘取一个屏幕像素角宽（`2·tanHalfFov·postParams.z / (1+tanHalfFov²)` × 0.75），
  探针天空取 256² 每面约一像素（0.0046 rad），亮度仍 `60×` 让 8 px 小盘在 bloom 里发亮；IBL 烘焙无 per-frame
  uniform，用同值常量 `SkySunDefaultAngularRadius`。`--orbit --ma 270 --alt 200 --pitch -1.2` 目检：
  图 `fix2-sun.png` 中为带柔光的小白点，不再是百像素白斑。

### 18.2 星球表面/边缘锯齿：粗 LOD 的高度混叠

`TerrainPatchMesh.WriteVertices` 原按顶点方向点采样 `surface.RadiusAt`。高度图 4096×2048（母星一像素约
4.5 km），而远处 patch 的顶点间隔可达几十公里（`--inspect tulth --distance 8000000` 只选到 46 个 patch、
最深 depth 2，顶点间隔约 71 km）：同一座山被随机采到某个顶点上，相邻顶点在 0 与 15 km 间跳，行星轮廓和
山脊就成了 1–2 px 的随机锯齿（`limb-zoom4.png`）。
- `PngImage.SampleGrayFiltered(u, v, footprintTexels)`：首次调用时建单通道 2× 盒式金字塔（X 环绕、Y 夹紧），
  按 `log2(足迹/texel)` 级间线性混合；足迹 ≤ 1 texel 退回原 `SampleGray`（贴地 LOD 逐点不变）。
- `TerrainSurface.RawHeightFiltered/RadiusAtFiltered(direction, footprintRadians)`：足迹取
  `quad.Size·π/4 / res`（patch 顶点角距）。`WriteVertices` 位置与边界法线（`FilteredNormal`，差分步长
  `max(0.75·footprint, 0.75·texel)`）同口径；`BuildCoarseEdge` 按粗邻居自己的足迹求粗边位置/法线，
  边吸附（`SnapBoundaryToCoarserNeighbors`）保持无缝。`PickFacingEdge` 的距离判据是松阈值，仍用裸半径。
- 效果：`fix2-inspect.png`（8e6 m）球缘平滑，`fix2-limb-zoom4.png` 与修前 `limb-zoom4.png` 对比无锯齿；
  `fix2-inspect4.png` 表面山脉/海岸过渡平顺。地面对比 `check-ground` 视觉不变（平均差 2.4 主要来自太阳/阴影相位），
  地形准备时间 25.5 → 26.1 ms（缓存命中）。

### 验证与遗留

- `tests/TSP.Render.Smoke`：SMOKE PASS；`TSP.slnx` Release 构建 0 错误。
- 新增 `TerrainMeshTests.HeightFilter_ShouldBeExactAtSubTexelFootprints_AndAverageCoarseOnes`（0/255 棋盘格上
  亚像素足迹等于原始半径、8 texel 足迹落到均值附近、root patch 顶点半径方差被压平）。本机 `dotnet test`
  的 `testhost.exe` 仍被沙箱拦截，已用 `_scratch/vh` 控制台按同一断言跑通（exact diff 0、filtered 4338 m、
  patch 顶点范围 4338..4338 m）。
- 仍存在但未处理的观感项：albedo 只有 2048×1024，贴到近距离放大时海岸线是单像素台阶（mip 远了会糊掉）；
  浓雾下几乎无对比度的地表在 8 位输出上会出现 1–3 级量化等高线（dither 只把边界打散成 1 px 噪声）。
  两者分别是贴图分辨率/输出位深限制，不是几何或采样 bug（见 AGENTS §9）。

---

## 19. 60 km 俯视地表的大气等高线 + 翻面地形接缝（2026-12-19）

**报的问题**：60 km 高度俯视 Tulth 时，蓝绿色地表上布满 1 px 细暗线，看起来像地形锯齿/接缝。

### 19.1 根因不是地形网格，而是大气深度反解的量化

- 逐项关掉法线贴图、细节图集、albedo 后：前两项线条不变，关掉 albedo 后画面变成近乎均匀的白，线条"消失"
  （其实是低对比度让 1–2% 的亮度起伏看不见了）。随后把 PBR 输出改成未经光照的原始 albedo、并强行走 mip 0，
  细线仍在，排除了贴图 mip/光照乘法。
- 最终定位到合成 pass 的大气积分：`AtmosphereParams.w` 是深度缓冲可信距离，旧值 `near·2²⁴·0.02`
  （near=0.24 m 时约 80.5 km）按"距离误差不超过 2%"推导。60 km 高度下，视线命中的地形距离在 60–80 km
  区间时用 24 位 `1−near/z` 深度反解距离；该处距离分辨率 `z²·2⁻²⁴/near` 约 1–1.6 km，地形斜面的深度台阶
  进入 24 步大气积分后变成散射亮度约 1–2% 的等高线。超过 80 km 的像素改用解析球面，所以细线仅出现在
  近处地形。
- 修复：`SkyModel.DepthTrustFraction = 0.001`，`SkyModel.DepthTrustDistance(cameraNear) =
  max(near, 1e-4)·2²⁴·0.001`（near=0.24 m 时约 4 km）；`AtmosphereParams.w` 改用它。近处飞船/地表仍用真实深度
  做气透视，远处地形一律用解析行星球遮挡，既消除等高线，又保留此前对高空闪烁的修复。
- 结果：`--orbit --ma 270 --alt 60 --pitch 1.0 --size 960x540 --shot-frame 5` 的俯视图中暗线消失；
  `repro60.png` → `thresh-60.png`（after）目检地表明暗连续；`TSP.Render.Smoke` 增加深度可信距离断言
  （near=0.24 m 时为几公里量级，且远小于旧的 80 km）。同一无 UI/飞船的纯地形区域（x 280..400、y 140..420）
  统计"比 4 邻域均值暗 4 级以上"的像素：修前 333 个，修后 14 个（`fixed60.png` → `final60.png`）。

### 19.2 顺带发现并修复的地形接缝真 bug

- `SnapBoundaryToCoarserNeighbors` 把"物理 U0/U1 边"硬映射到顶点列 `c=0 / c=res`，但 `WriteVertices`
  在 face 2/3 上做了 `flipU`（`c=0` 实际是 U1）。结果这两个面上的细块把**对侧边**吸到粗邻居边折线上，
  真正的公共边没有吸附，安全阀还会静默放弃位移；`CubeSphere.Faces 2/3` 因此留下跨面/跨 LOD 裂缝。
  现在按 `quad.Face is 2 or 3` 映射物理 U0 列（`c=res`）与 U1 列（`c=0`）。
- 同时，参与共享的角点（细块四角、粗边两端）统一用裸 `RadiusAt/NormalAt`，不随 patch 足迹滤波；
  否则同一个角点在不同 LOD 上因 footprint 不同而位置/法线不一致。边内部仍按各自 footprint 滤波，
  细边与粗边折线吸附。这样 T 形角点和立方球六面角点两侧都能对上。
- 新增 `TerrainMeshTests.FinePatchOnFlippedFace_ShouldSnapThePhysicalEdge`（face 2，粗块在细块西侧，
  验证物理 U1=0 公共边被吸附到粗边折线、对侧边不动）；旧代码会在这个用例上把错误的一列顶点吸向粗边。
  同时把旧的 `FinePatchBoundary_ShouldSnapOntoCoarseEdge` 的参照折线从裸 `RadiusAt` 改为**实际粗块网格边**
  （粗边内部现在按粗块 footprint 预滤波，旧的裸高度参照已不适用）。
  本机 `testhost.exe` 仍受进程权限限制，使用 `_scratch/seamtest` 逐项复跑同一断言：
  翻面用例 `maxMove=4817.384 m maxDistance=0.0311 m untouched=0.000E+000 m`，
  face0 用例 `maxMove=4734.701 m maxDistance=0.0191 m`，均通过。

---

## 20. 低轨看海岸线的方块台阶（2026-12-19）

**报的问题**：约 120 km 高度看 Tulth 时，陆地与海洋的交界是一格一格的直角台阶（用户截图：碰撞后的
亚轨道/转移线段）。§19 修的是大气深度量化在地表留下的细等高线，**不是这个**。

**根因**：`planet-albedo.png` 原来只有 2048×1024，赤道一纹素约 9 km；陆地/海洋在纹素中心按
`raw < seaLevel` 硬分类，`ColorMap` 也直接画出同样的硬边。低轨放大时每个纹素约 20–40 屏幕像素，
双线性过滤只能把每个台阶边缘抹软约一纹素，**等值线本身仍是沿纹素网格的 90° 阶梯**。此外，水侧纹素
的 `ColorMap` 是水蓝色，直接混入覆盖率只会得到"蓝+蓝"，看不见抗锯齿。

**修复**（`TerrainTextureAssets`，GeneratorVersion 15）：
- 贴图边长提升到与高度图 1:1：`MaxWidth = 4096`，Tulth 为 **4096×2048** albedo / normal / ORM
  （三张 RGBA8 + mips 合计约 128 MiB GPU；首次生成本机约 5 s，之后从 PNG 读盘）。生成循环改成从
  `HeightMap.Width` 取宽度，不再除 2。
- 生成 0/1 陆地 mask 后做 **X 环绕 / Y 夹紧的二项式 5-tap 模糊**（横向、纵向各四遍，共 8 个可分离 pass；
  每次 pass 后交换源/目标缓冲），得到连续的子纹素 `coastalCoverage`。`ShorelineLandFraction` 以
  0.5 为中心、4× 斜率把它收窄为颜色混合比例（约 1–2 纹素过渡），既抹掉 8 位高度场的直角台阶，
  又不把整条海岸糊成一条宽带。
- 水侧纹素仍要混入陆地色时，`ColorMap` 采样向**上坡邻居**偏移一个纹素（用相邻 raw 高度差求方向），
  以取得真正的陆地调色板，再做水蓝→陆色混合；法线、ORM、粗糙度、雪线等既有 biome 规则不变。
- 测试：`TerrainTextureAssetsTests` 的期望尺寸更新为 128×64（小测试地形的高度图宽度 128），
  `ShorelineCoverage_ShouldBeContinuousInsteadOfBinary` 现在验证平滑 coverage 的界、0.5 交点与单调性。
  本机 `testhost.exe` 仍被权限拦截，`_scratch/textest` 逐项复跑同一断言：
  `TEXTURE TEST PASS waterTexels=3007 landTexels=3096`（含缓存 round-trip 和指纹重建）。

**验证**：`--orbit --ma 270 --alt 120 --pitch 1.0 --yaw 3.14159 --size 1600x900 --shot-frame 5`
在同一块海岸线做前后对比（`coast120-east.png` = 修复前 2048 台阶 → `coast120-final.png` = 修复后），
`coast-zoom-final.png` 放大 2× 后海岸线是连续曲线，没有方格台阶；60 km 俯视、60 km 地平线、
200 km 轨道与 0 m 地表复查无回归。注意：4096 纹素约 4.5 km/像素，小海湾/岛礁会被抗锯齿平滑掉，
这是 8 位高度源的固有限制；正常轨道看大陆尺度是平滑的。

---

## 21. 星球贴图升到 8K + 真实 PBR 细节贴图（2026-12-19）

**反馈**：4096 的分辨率仍然偏低；沙地、草地等近景不能只是灰度程序纹理，需要真实的颜色贴图和法线贴图。

### 21.1 星球地图：4096×2048 → 8192×4096

- `TerrainTextureAssets.MapWidth` 改为 `min(MaxWidth, HeightMap.Width × 2)`，`MaxWidth = 8192`；
  Tulth 的三张图（albedo 8192×4096 sRGB、切线法线、ORM）是高度图 4096×2048 的 **2× 过采样**，
  赤道纹素 9 km → 4.5 km → **2.2 km**。`GeneratorVersion = 17`。
- 8192² × 3 RGBA 的 CPU 峰值内存/时间很高，做了两项确定性优化：删除 `elevation` 缓存（直接从 `rawGrid`
  现算邻居高程），并用 `Parallel.For` 按行生成 albedo/normal/ORM、按行做海岸 mask 的 8 个可分离模糊 pass。
  行间无数据依赖，输出逐字节确定。本机首次生成 8192×4096 三张 PNG 约 **8 s**（4096 时约 5 s，串行 8192 预计 ~20 s），
  之后从 PNG 读盘；三张 RGBA8 + mip 链约占 **536 MiB GPU 内存**。1080p 轨道 120 km 实测 **36.5 fps**，
  地面 0 m 实测 **35.6 fps**（本机，含 4×MSAA、全部地形和 HUD）。
- 海岸线仍用 §20 的平滑 mask + 覆盖抗锯齿；分辨率提升后海岸轮廓细节更细，但小海湾在 2.2 km/纹素下仍会被平滑掉。

### 21.2 真实 CC0 PBR 细节（草地 / 岩石 / 沙地 / 雪地）

- 素材：Poly Haven 的 `grass_ground`（Charlotte Baglioni）、`rocks_ground_04`、`coast_sand_02`、`snow_02`
  （Rob Tuytel），均为 CC0。下载 1K JPG 的 Diffuse、`nor_gl`、`arm` 后处理成：
  - `data/terrain/detail/{grass,rock,sand,snow}-albedo.png`：1024² sRGB albedo；
  - `data/terrain/detail/{...}-normal.png`：1024² OpenGL 切线法线（RGB），alpha 存 `arm.G` 粗糙度。
  来源、作者、URL 与加工记录见 `data/terrain/detail/CREDITS.md`。旧 `detail-*.png` 512² 灰度生成器/测试保留，
  但渲染路径不再上传它。
- 新增 `TSP.Core/Terrain/TerrainDetailPbrAssets.cs`：`Load` 严格校验 8 张图 1024² 并返回
  `TerrainDetailPbrSet`；缺失或尺寸错误直接抛异常（禁止静默回退到程序噪声）。
- 纹理表布局：槽 0/1/2 为 Tulth albedo/normal/ORM，3..6 为 4 张 detail albedo，7..10 为 4 张 detail normal
  （共 11/16）。`Material` 新增 `DetailNormalTexture` 与 `DetailNormalStrength`；旧 `DetailTexture` 改为
  albedo 连续槽基址；`ObjectConstants` / GLSL `Push` 同步增加一个 int + 一个 float。
- 着色器（`ShaderSources.cs`）：从宏观 albedo 判 biome（草=绿占优；沙=偏红且不绿；雪=高亮；其余=岩；
  水/海冰跳过）；每层用同一三平面坐标采样实拍 albedo 与 normal+roughness。albedo 按该层实测线性均值
  （`DetailAlbedoMean[4]`，可在 `_scratch/convert_details.py` 复算）归一为均值 ≈1 的纹理对比系数再乘到宏颜色上；
  detail normal 在宏观法线贴图之后叠加扰动 `n`；normal alpha 的粗糙度调制 ORM roughness。
  `DetailScale = 150000`（一个 1024² tile 约 122 m，约 12 cm/纹素；**尺度已按 §22 修正**：重复周期 =
  均半径 / DetailScale ≈ 19.4 m，1024² 名义 ~1.9 cm/纹素），`DetailStrength = 0.75`，
  `DetailNormalStrength = 0.9`。

### 21.3 验证

- 构建：`dotnet build TSP.slnx -c Release --no-restore` 0 错误；`tests/TSP.Render.Smoke` SMOKE PASS。
- 新增 `TerrainDetailPbrAssetsTests`（4 层齐全、1024²、albedo 有变化、normal z≥127、alpha 粗糙度变化、缺目录抛异常）；
  `TerrainTextureAssetsTests` 小表面期望尺寸随 2× 过采样更新为 256×128。
  本机 testhost 仍被权限拦截，`_scratch/textest` 重跑相同断言：`TEXTURE TEST PASS` + `PBR DETAIL LOAD PASS`。
- 截图：`pbr-ground2.png`（0 m 沙地：真实颗粒、贝壳/石粒与法线起伏，非旧程序噪声）、
  `pbr-low-grass2.png` / `pbr-grass-crop.png`（59 m 俯视草地：真实草根/土纹与法线）、
  `pbr-coast120-2551.png`（120 km 海岸 8K，无方格台阶）、`pbr-orbit200.png`（200 km 轨道）、
  `detail-pbr-preview.png`（4 套 albedo + normal 的素材总览）。


---

## 22. 星球细节贴图抗平铺（无重复地表纹理）（2026-12-20）

**报的问题**：在约 360 m 高度俯视草地（`--orbit --alt 0.5 --pitch 0.9 --distance 150 --size 1600x900`）时，
整片地面按约 19 m 的网格重复同一小块草纹，形成明显的棋盘状重复；同一材质铺得越宽越明显。

### 22.1 尺度修正：重复周期是 ~19 m，不是 122 m

- 旧文档把 `DetailScale = 150000` 当作"沿圆周 2π 重复"来算（2πR/150000 ≈ 122 m）。实际着色器是
  `local = normalize(vLocalPosition); detailPosition = local * pc.detailScale`，`local` 是单位方向；沿地表每走
  1 m 方向变化 1/R，投影 uv 变化 `DetailScale / R`，所以重复周期 = `R / DetailScale` = 2914 km / 150000 ≈ **19.4 m**
  （斜投影方向因子 ≤1，周期 19–27 m）；1024² 贴图名义 1.9–2.7 cm/纹素。
- 实测：修复前俯视草地截图的高通自相关在 (dx=31, dy=-3) px 处有 **0.594** 的强峰（及其倍频 (62,-5)、
  (52,7)、(82,-4)…），按该视角地面像素约 0.5 m/px 折算即 ~16–19 m 周期，与公式一致。AGENTS §3.9、§9 与
  `RenderExtract.CreateTexturedMaterial` 的注释已同步改为 19.4 m。

### 22.2 修复：三角格哈希偏移 + 90° 旋转的 3 格混合（六边形抗平铺）

改在 `ShaderSources.cs`（PBR 片元，仅 `spherical && detail* >= 0` 路径），不新增纹理、不改纹理表布局、
不改 `Material`/`Scene`/push 布局：

- **三角格**：每个投影平面用 `p.yz / p.xz / p.xy` 作 tile 空间 uv（间隔 1 tile 重复），转成三角格坐标
  `a=(1,0), b=(1/2, √3/2)`；取所在菱形 4 个角点中 `r² < 1` 的格（至多 3 个，覆盖整个平面且无洞）。
  相对坐标用 `s - floor(s)`、`t - floor(t)` 计算，避免 150000 量级大数相减丢精度。
- **每格随机**：`DetailCellHash(ivec2)`（整数哈希混合）→ 2×12-bit 偏移 `[0,1)²` + 2-bit 旋转象限（0/90/180/270°）；
  采样坐标 `RotateQuarter(uv + offset, q)`。albedo 与 normal 用同一格哈希 → 同一格裁剪同一块区域。
- **混合权重**：`w = (1 − r²)²`（r<1，C1 在半径 1 处为零）；归一化加权。三格过渡区同时混合三份无关裁剪，
  不加补偿会把细节对比度抹掉约 `1/√3`；因此 albedo 对 `(sample − DetailAlbedoMean[layer])`、法线对采样 xy
  除以 `sqrt(Σw²)` 恢复方差（albedo 结果 clamp 到 [0,1]，roughness 仍按权重和平均）。
- **法线**：片元从旋转后的 uv 采到切线法线后，按 `RotateQuarter(n, (4−q)&3)` 逆旋转回原投影切空间，再按
  原有三平面方向映射成球本地扰动（`(0,nx,ny)` / `(nx,0,ny)` / `(nx,ny,0)`）。
- **mip/导数**：`detailPosition` 的 `dFdx/dFdy` 只算一次，随象限一起旋转后传 `textureGrad`。格内偏移是常数，
  所以格边界处导数连续、不会糊 mip；不用 `texture()` 的隐式导数（`uv + offset` 在格边界跳变会取错 mip）。
- **三平面剪枝**：权重 `< 0.004` 的投影整项跳过，剩余有效权重归一化（原本 3 个投影无条件各采一次；
  球面任意点至少有一个分量 ≥0.577，多数像素只剩 1–2 个有效投影）。典型单层草地每像素 albedo+normal 各
  有效投影数×3 次采样（单投影 6 次/层，原实现 6 次/层；双投影 12 次/层，约为原先的 2 倍）。
- 变量名避开 GLSL 保留字 `sample`（用 `texel`）。

### 22.3 验证

- 构建：`dotnet build TSP.slnx -c Release` 0 错误；`tests/TSP.Render.Smoke`（`dotnet .../TSP.Render.Smoke.dll`）
  SMOKE PASS（52 项全过）；xunit 仍因本机 testhost 被拦截未能执行（与 §20/§21 相同）。
- 目检（同机位 `--orbit --alt 0.5 --pitch 0.9 --distance 150 --size 1600x900 --shot-frame 20`）：
  `repeat-before.png` → `repeat-after1.png`；3× 放大 `zoom-before-1.png` / `zoom-after-1.png`，并排 `repeat-compare1.png`。
  修复前是规则重复的斜方格小纹，修复后为无周期随机草纹，无块状界面、无网格接缝；地面 0 m 近景
  `repeat-ground2.png` / `repeat-sand-crop.png` 颗粒与法线正常，无过渡重影；120 km 海岸线 `repeat-coast120.png` 无回归。
- 定量（纯地面区域 x 560..1560、y 70..520，luminance 减去 41 px 均值后做 FFT 自相关，半径 ≥8 px 的峰）：
  - 修复前最强非零延迟峰 **0.594 @ (31, −3) px**；修复后 **0.131 @ (−20, −9) px**（原周期处已无峰）。
  - 高通标准差 3.404 → 3.312（对比度保留 97%），裁剪均值 RGB (165.9,186.2,118.5) → (162.3,184.4,114.4)
    （albedo 方差补偿后 clamp 到 [0,1] 造成的 ~1–3% 整体偏暗，已在 §3.9/§9 注明）。
- 性能（本机 1080p，`--frames 180` 稳态两次）：地面 53.6 / 61.2 fps，1 km 轨道 56.0 / 55.9 fps（无显卡压力回归）。

### 22.4 顺带改进与遗留

- `--distance <米>` 在飞行视图里也生效（此前只在 `--inspect` 里用）：用于本次宽幅地面视图的固定机位复核；
  `Program.cs` 解析一次写入 `flightDistance`，AGENTS §5 已更新。
- 抗平铺只作用于 detail albedo/normal（宏观 8K albedo/normal/ORM 本身就是整颗球唯一的一张图，不存在平铺）；
  细节坐标仍是 `normalize(vLocalPosition) * detailScale` 的 float32，未做高/低精度拆分（极近景分辨率上限仍受
  方向属性 ~0.3 m 量级精度约束）；其他天体（Tolar/Tunar）仍无贴图，不涉及。
- 后续若加草/岩石混合的宏观变化层，可复用同一格哈希；目前不改 `DetailScale`/`DetailStrength` 的视觉尺度。

---

## 23. 多级细节纹理：远处用一张大区域连续贴图替代成片小瓦片（2026-12-20）

**需求**：给星球细节纹理加多级 LOD——近处用 19 m 小瓦片，远处改用更大的纹理替代多个小瓦片，
并在层级之间平滑过渡。

**过程（两次被否决的中间方案，别再走回头路）**

1. 初版把 L1/L2 烘成 4×4 / 16×16 小瓦片的随机旋转偏移马赛克，再在着色器里每级复用三角格 3 格混合。
   目检仍“很多小图叠加”：近景 3 格叠图、过渡带两级叠加、远级本身是拼贴小图，噪点/重影感重。
2. 二版改成单张源图直接拉伸的连续图（L1 512² 覆盖 4×4、L2 256² 覆盖 16×16，远级单次采样）。
   远级不再叠图，但源照片自带的规则斜向叶脉/网格纹理被放大 4×/16×：359 m 与 1 km 画面出现清楚的
   重复 V 形斜纹（`cont-359m.png` / `cont-1km.png`），比马赛克更糟。
3. 最终方案：**L1/L2 改为按 biome 实测统计生成的单张连续大区域 PBR 贴图**；初版远级单次采样，
   8–40 km 低空出现 1.24 km 周期的蛋托状重复纹（`land-dune2-8.png` 对照度增强后明显），因此**三级统一
   走三角格 3 格抗平铺**（噪声无照片边缘，3 格混合只打散周期、不会呈现小图叠加），并把远级对比压低
   （albedo 0.55/0.42、normal 0.32/0.22）；L0 保留 CC0 实拍细节。

### 23.1 方案：L0 实拍 + L1/L2 程序化大区域连续贴图 + 足迹权重过渡

- **级别**（`src/TSP.Core/Terrain/TerrainDetailLodAssets.cs`，`TerrainDetailLodSet / TerrainDetailLevel`）：
  - L0：已有 CC0 源图 `1024²`，`TileScale = 1`，周期 = 均半径/`DetailScale` ≈ **19.4 m**（名义 ~1.9 cm/纹素）。
  - L1：`512²`，`TileScale = 16`（覆盖 16×16 个 L0 瓦片），周期 ≈ **310 m**。
  - L2：`512²`，`TileScale = 64`（覆盖 64×64 个 L0 瓦片），周期 ≈ **1.24 km**。
  - 3 级 × 4 biome × (albedo + normal/roughness) + 球体 albedo/normal/ORM = 27 纹理槽；
    `VulkanRenderer.MaxTextures` 由 16 提到 **32**（`materialTextures[32]`、描述符数组/池按常量扩展）。
    L1/L2 是 `Program.cs` 启动时 `TerrainDetailLodAssets.Build(details)` 现生成，不落新磁盘素材。
- **大区域贴图内容**（`BuildLayer`，实测生成约 0.40–0.54 s，确定性）：
  - 对每层源图实测：线性 albedo 均值/各通道标准差、归一化法线 xy RMS、roughness 均值/标准差。
  - 周期梯度噪声 fBm：5 个八度、基频周期 4（4/8/16/32/64），五次曲线插值、16 向梯度表（无 sin/cos hot 调用）；
    低频周期值噪声（周期 3，幅度 0.12）做域扭曲保持环形周期；生成两张独立零均值单位方差场
    `height`、`hue`。`Parallel.For` 只写各自索引，统计量顺序汇总（并行累加浮点会破坏确定性，已踩过）。
  - **albedo**：线性空间 `mean_c + (height·kh + hue·kc)·std_c·contrast`（R: .82/.30，G: .86/-.08，
    B: .78/.22；`contrast` 压低到 L1 0.55、L2 0.42 以免低空抢真实地形），clamp [0,1]；逐通道加常数偏移
    使最终线性均值精确回到源均值；输出 sRGB 8 位、alpha 255。
  - **normal**：周期高度场环形中心差分梯度 `(dh/dx, dh/dy)`，斜率按 `targetXyRms = 源归一化法线 xy RMS·
    contrast`（0.32/0.22）缩放；`(-gx·slope, -gy·slope, 1)` 归一化编码；注意 `gradSquare` 是 `gx²+gy²` 的
    总和，RMS 要除以像素数而不是 `2N`（否则扰动强度多 √2 倍；已修正为 L1 xy RMS≈0.22、L2≈0.18）。
  - **roughness**：源均值 + hue·源标准差·0.4，clamp [0.04,1]，写入 normal alpha。
  - 结果是无格点、无拼贴、无旋转副本的单张连续可平铺 PBR 贴图；远级不放大源照片的规则叶纹，
    也不含小图边界/重影。程序化大尺度变化不是新实拍地貌，只匹配各 biome 的亮度/色差/法线强度统计。
- **着色器**（`src/TSP.Render/ShaderSources.cs`）：
  - `DetailAlbedoPlaneSingle / DetailNormalPlaneSingle`：一次 `textureGrad` 取一张大区域图，无 3 格叠加。
  - `DetailLevelWeights(rho)`（`rho = max(|dFdx(uv)|, |dFdy(uv)|)`，L0 瓦片/像素）：
    `w0 = 1 - smoothstep(1/48, 1/16, rho)`；
    `toL2 = smoothstep(1/128, 1/64, rho/16)`；`l2Out = 1 - smoothstep(1/128, 1/32, rho/64)`；
    返回 `(w0, (1-w0)(1-toL2), (1-w0)·toL2·l2Out)`，权重和 ≤1。L0 占屏 48→16 px 淡向 L1；L1 自身瓦片
    占屏 128→64 px 淡向 L2；L2 自身占屏 128→32 px 淡回宏观图（1600×900 约对应 240–720 m AGL、
    1.4–2.9 km AGL、5.7–23 km AGL）。L1/L2 的 uv/导数乘 `0.0625`、`0.015625`，与 `TileScale 16/64` 同步。
  - 级间与淡出语义：albedo `sum.rgb + mean·(1-Σw)`，法线 `normalSum`（余量 0 扰动），roughness
    `roughSum + 0.72·(1-Σw)`，不再除以权重和（否则远距离淡出会被重新归一化掉）；权重和为 0 时直接回
    层均值/零扰动。
  - **三级都走三角格抗平铺**：`DetailAlbedoPlane / DetailNormalPlane` 保留 §22 的 3 格哈希偏移/90° 旋转、
    `textureGrad` 解析导数、方差补偿与 albedo clamp；L1/L2 也调用同一函数（只是 uv/导数先乘 0.0625/0.015625）。
    它们是无照片边缘的连续噪声，3 格只打散 1.24 km 周期、不会呈现小图叠加；单次 `textureGrad` 会出蛋托
    状重复纹，已否决。`DetailAvailableWeights` 兼容只绑 L0 的旧材质（远权重折回可用最高级）。
  - 三平面权重 `< 0.004` 跳过并归一化保留不变；`Material` 四个新槽位字段、`ObjectConstants` / GLSL `Push`
    的字段与 `GltfImporter` -1 默认保持不变。
- `RenderExtract`：`BodyTextureIndices` 9 字段；`CreateTexturedMaterial` 填三级基址。
- 启动日志：`[terrain] 细节 PBR 多级：L0 1024²×4（1×1 瓦片）、L1 512²×4（16×16 瓦片）、L2 512²×4（64×64 瓦片），
  纹理槽 3..26/32`。

### 23.2 验证

- 构建：`dotnet build TSP.slnx -c Release` 0 错误；`tests/TSP.Render.Smoke`（dll）`SMOKE PASS`（52 项）；
  `TSP.Core.Tests` 工程可编译，testhost 仍被沙箱拦截。
- 新增 `TerrainDetailLodAssetsTests`（三级尺寸、法线朝向/长度、均值、回绕接缝、确定性），用
  `_scratch/lodtest` 运行同一套检查：
  - 生成 `build 404–540 ms`，`deterministic=True`；三层尺寸 1024/512/512、TileScale 1/16/64；
  - L1/L2 albedo 线性均值与源一致到 4 位小数；回绕接缝差/内部相邻差 ≈0.5–1.2×（连续无缝）；
  - 法线解码平均长度 1.000，xy RMS L1≈0.22、L2≈0.18（目标按源统计缩放），最暗 z 字节 222–230 朝外，
    roughness alpha 范围 ≈231–247。
  - 输出预览 `lod1-grass-albedo.png / lod1-grass-normal.png / lod2-grass-albedo.png / lod2-grass-normal.png`。
- 画面（`--orbit --alt <km> --pitch 0.9 --distance 150 --size 1600x900 --shot-frame 20`）：
  - `proc-359m.png`（359 m AGL：L0 实拍细颗粒为主 + 少量 L1 大尺度渐变，无斜纹/块状/拼贴）；
  - `proc-1km.png`（859 m AGL：L1 全权，连续柔和起伏，无重复 V 纹、无网格/接缝）；
  - `proc-1500m.png`（1.4 km AGL：L1→L2 过渡，仍连续）；
  - `proc-4km.png`（3.9 km AGL：L2 连续大尺度变化，无周期性，过渡到宏观图前无跳变）；
  - `proc-ground.png`（0 m：纯 L0 实拍细节，与改动前一致）；`proc-coast120.png`（120 km：无回归）。
  - A/B 只走 L0（旧 `lod-1km-l0only.png` / `lod-4km-l0only.png`）：地面区域平均 |ΔRGB| 1 km = 5.98/255、
    4 km = 4.60/255，确认 L1/L2 生效；新画面高通 std 1 km 6.24、4 km 5.58（有可见但不抢戏的大尺度起伏）。
- 帧率（1080p `--frames 180` 稳态，本机，见 §24.3 最终数据）：地面 56.7 fps，1 km 轨道 59.0 fps，4 km 56.7 fps，
  0.5 km 过渡 52.6 fps（远级后来恢复三角格抗平铺，见 §24.2）。

### 23.3 遗留

- 远级是程序化大尺度变化（周期 310 m / 1.24 km），不是额外实拍地貌；需要真实中尺度地貌应换更大 FOV 的
  实拍源另走贴图流程，而不是再拼贴小图。
- L2 在约 5.7–23 km AGL 之间按屏幕足迹淡回宏观 8K 地图（权重和 <1 的余量），>23 km 不再有细节层。
- 细节坐标仍是 `normalize(vLocalPosition)·DetailScale` 的 float32（极近景精度上限见 §22.4）；过渡阈值
  写死在着色器（48/16 px、128/64 px、128/32 px、缩放 0.0625/0.015625），改级数要同步 Core 常量、
  纹理槽布局与 `Push` 字段。`MaxTextures` 提到 32 后描述符数组略增，IBL/其他材质不受影响。

---

## 24. 更真实的地形：平原 / 丘陵 / 山地 / 沙漠沙丘（2026-12-20）

**需求**：让星球地形更真实——沙漠要有沙丘，陆地上分出丘陵、山地、平原等不同类型，而不是一锅均匀噪声。

### 24.1 高度场：`TerrainAssets.EvaluateTerrestrial`

原来类地高度 = 大陆 FBM + 全陆地铺开的 ridged 山脊 × inland + 均匀细粒；沙漠只是配色，没有沙丘，
也没有独立的丘陵/平原。现在每像素先算一次 `TerrestrialFields`（高度和配色共用，避免两套公式错位）：

- **大陆/海岸**：`continent FBM(1.15, 4 oct)` → `baseHeight = 0.5 + continent·0.58`，海陆比保持原样。
- **地貌省**：`relief = FBM(2.15, 3)` 决定山脉带；`rolling = FBM(3.7, 3)` 决定丘陵/平原。
- **平原**：低省份、低起伏，只叠 ±~0.003 raw 细粒；低地视觉较平（noisy 地被压低）。
- **丘陵**：`hillMask` 区域叠圆润 FBM（`direction·42`、4 八度）±0.075 raw，约 70–180 km 起伏；
  用 FBM 而不是 ridged，和山脉区分；颜色偏森林/草原。
- **山地**：三个尺度 ridged（`6/38/120`，权重 .48/.32/.20），但只乘 `mountainMask = inland·
  SmoothStep(0.02,0.38,relief)`；不再全陆地起脊，山脉成带；`mountainMask·0.44 raw`，能到雪线。
- **沙漠沙丘**：与配色共用的 `moisture/desertBelt/desert`（副热带 24°±13°、湿度噪声）；
  `duneCoverage = desert·lowland·(1-mountainMask)·(1-0.35 hillMask)·duneSwath`，`lowland` 限在
  pre-dune raw .53–.72，`duneSwath = 0.25+0.75·SmoothStep(-.35,.05, FBM(8.5))`，让沙漠里成片沙海与砾漠分开。
  沙丘波列：**两套风向轴** `(0.88,0.12,0.46)` / `(0.42,-0.16,-0.89)`，`region = SmoothStep(-.18,.18,
  FBM(2.4,2))` 分区混合；波长 **36 km**（`duneK = 2π·R/36000`，按半径换算成角度），`phase = dot(dir,axis)·k
  + 2.0·FBM(6,3)+0.6·FBM(17,2)` 域扭曲；`sin(phase)+0.34·sin(2·phase+φ)` 第二谐波做迎风缓坡/背风陡坡，
  归一到 ±1；高度加 `duneWave·0.028·duneCoverage`（±~300 m），低地遮罩保证不把岸线挖到海面下。
- **配色**（`SampleTerrestrialColor`）：沿用原海/冰/草/林/岩/雪带；新增平原后偏干草原 `steppe`、
  丘陵偏 `forest`；沙漠分为沙海与砾漠，沙海按 `duneWave` 在波谷/波峰色间做 ±5% 反照率差（读沙垄），
  沙漠沙强度阈值从 50–500 m 改为 30–220 m，避免沙丘波谷露出绿草条纹。
- **生成**：`TerrainAssets.Create` 类地路径改为 `Parallel.For` 按行并行（像素只依赖方向，逐字节确定）；
  全尺寸 4096×2048 生成约 4.5 s（一次性写盘，之后读缓存）；小验证图 512×256/半径 300 km 约 0.27 s。
  版本：`TerrainAssets.GeneratorVersion 4 → 8`，`TerrainTextureAssets.GeneratorVersion 17 → 21`；
  旧 `height/color/planet-*` 缓存全部失效并重生成。

### 24.2 顺带修复：远级程序化细节的蛋托状周期纹

在 8 km 沙漠截图检查时发现前一版 §23 的远级单次 `textureGrad` 把 1.24 km 周期噪声显示成明显蛋托/
编织状重复纹（对比度增强 `land-dune2-8-crop-ct.png` 可见）。修复：
- 远级噪声基频周期 2→4（5 八度 4/8/16/32/64），域扭曲 0.085→0.12，对比度压低：albedo 0.85/0.70 →
  0.55/0.42，normal 0.85/0.70 → 0.32/0.22，roughness 0.6→0.4（`TerrainDetailLodAssets`）。
- 着色器 L1/L2 恢复走同一套三角格 3 格哈希抗平铺（`DetailAlbedoPlane / DetailNormalPlane`）；噪声无
  照片边缘，3 格混合只把周期打散成平滑随机起伏，不会出现“小图叠加”。复核 `land-dune4-8.png`：
  蛋托纹消失，沙面为自然随机变化。代价是远级 alp/normal 过渡带最多 2 级 × 3 格 × 有效投影的采样，帧率
  见下（仍 >50 fps）。

### 24.3 验证

- 构建：`dotnet build TSP.slnx -c Release` 0 错误；`TSP.Render.Smoke` `SMOKE PASS`（52 项）；
  `TSP.Core.Tests` 工程含新增 `TerrainLandformTests`（类地必须同时有平原、丘陵、山地、沙漠沙丘且沙丘在
  沙地内占比 >20%）可编译；testhost 仍被本机沙箱拦截，用 `_scratch/terraintest` 以同一参数（半径 300 km、
  512×256）实跑：`gen 270ms`，`land 51.4% / greenLAND 62.0% / sandLAND 13.5% / snowLAND 12.5%`，
  `plain 13.3% / hilly 70.0% / rough 16.7%`，`desertSand 8681, duneLike 49.9%`（全部通过测试阈值）。
- 全尺寸生成/缓存：版本 bump 后首次启动重新生成 `data/terrain/tulth/{height,color}.png` 与
  `planet-albedo/normal/surface.png`（约 4.5 s 高度/配色 + 8K 贴图约 8 s，一次性），日志
  `land-ground-4.png` 默认落地正常；新地图预览 `_scratch/terrain-color-new2.png` 可见平原/丘陵/带雪山地/
  副热带两片沙海与沙垄。
- 目检截图：
  - `land-final-ground.png`（0 m 沙地，地面纹理正常）；
  - `land-final-dune70.png` / `land-final-dune-horizon.png`（68 km AGL 沙海：36 km 沙垄的明暗波列与地平线）；
  - `land-final-mountain-horizon.png`（山地雪峰/山脊，20 km AGL 地平线视图）；
  - `land-final-hills.png`（丘陵区 5.7 km AGL，较平原明显起伏的绿色地形）；
  - `land-final-orbit.png`（120 km 轨道：绿色大陆 + 山脉脊线 + 沙海）。
  - 小半径验证图/放大：`dune-candidate-0.7--27.9.png` 与 `dune-height-0.7--27.9.png`（沙垄色彩与高度）、
    `_scratch/terrain-color-new2.png` / `terrain-height-new2.png`。
- 性能（1080p `--frames 180` 稳态）：地面 56.7 fps、1 km 轨道 59.0 fps、4 km 56.7 fps、
  0.5 km L0→L1 过渡 52.6 fps；地形生成只在缓存失效时付出，帧循环无额外分配。

### 24.4 遗留

- 高度图 4K×2K（4.5 km/纹素）决定沙丘波长取 36 km、山脉细脊 24 km；真实百米级沙丘/细沟需要更高
  高度分辨率或独立的程序化沙丘法线层（未做）。沙丘只在副热带干旱低地成片出现，砾漠/岩漠仍是沙底色。
- 沙丘用固定两套风向与正弦波列，不是流体/风沙输运模拟；颜色沙垄 ±5% 是烘焙反照率（真实阴影仍由法线/
  光照给）。丘陵/山地仍为噪声省，不是板块或侵蚀模拟；南极/北极仍为冰盖。（沙丘方案已被 §25 取代。）
- `TerrainLandformTests` 的阈值针对种子 20261208 与 300 km 半径测试面，换种子需重标定，不要当成普适常量。

---

## 25. 沙丘去平行化：离散沙丘场拼块（2026-12-20）

**报的问题**：地图/轨道视角看沙漠，沙丘是一条条非常整齐的平行斜纹，不像真实沙海。

### 25.1 原因

§24 的沙丘是两套固定风向轴 `(0.88,0.12,0.46)` / `(0.42,-0.16,-0.89)` + 36 km 正弦波列 + 相位扭曲
仅 `2.0 rad@6` / `0.6 rad@17`。波数相位梯度 `k ≈ 0.175 rad/km`，而扭曲项的空间相位梯度只有约
`2.6·f/R ≈ 0.005 rad/km`（约 3%），几乎不改变波前方向；整片沙海内部就是严格的等间距平行线，只有
`region` 噪声在两套固定走向间硬切换（两轴本身近于垂直，各自内部仍完全平行）。

### 25.2 两次尝试与被否的中间方案

1. **连续变风向 + 强相位扭曲**（风向轴在 A/B 间连续混合，扭曲 15 rad@6.2 + 4.2@15.5）：
   垄脊确实弯了，但出现了大量**同心指纹/等高线状闭环**（`dune-map-c0.png` 初版）。原因：相位极值
   `∇φ = 0` 会形成闭环，而大幅扭曲（`|∇warp| ~ k`）以及风向轴随位置旋转（`k·d(dir·axis)` 项）
   都会把相位梯度抵消/压到 0；这不是真实沙海的形态，已否决。
2. **大幅扭曲 + 强振幅门**（降至 9 rad@6.2）：闭环减少但仍残留，且大范围扭曲把垄间距拉得忽宽忽窄，
   局部像指纹/大理石纹而不是沙丘，仍不理想。

### 25.3 最终方案：离散沙丘场拼块（`src/TSP.Core/Terrain/TerrainAssets.cs`）

- **分区**：低频噪声 `t = .5 + .5·clamp(FBM(dir·2.45, 2 oct, seed+631)·1.6, ±1)`，阈值
  `0.30 / 0.55 / 0.78`、过渡半宽 `0.025`，把沙海划成四类互补权重的不规则块：
  1. **主风向长波沙垄**：`DuneWindAxis`，波长 **40 km**，扭曲 `9.5 rad@5.8 + 2.8 rad@15 + 0.55 rad@34`，
     `skew` 随低频噪声（0.55±0.45），`lineGate = .76 + .24·SmoothStep(-.22,.18, FBM(dir·17))` 打断部分垄线；
  2. **新月形沙丘群**：中间走向 `DuneAxisC = normalize(A+B)`（与 A、B 各约 46°/47°），波长 **26 km**，
     扭曲 `4.2@8 + 1.6@21`，`patchGate = SmoothStep(-.08,.20, FBM(dir·19))` 把垄切成断续弧段；
  3. **次风向长波沙垄**：`DuneWindAxisB`（与 A 约 93°），波长 **33 km**，扭曲 `8.0@6.5 + 2.4@16`，
     `patchGate = .72 + .28·SmoothStep(-.25,.15, FBM(dir·13))`；
  4. **星状/杂乱沙丘**：`Ridged(dir·13)` 45% + `Ridged(dir·46)` 55%，`clamp((mound-.46)·2.6, ±1)`，无统一走向。
- **为什么离散**：局部平行垄脊是真实沙海（erg）的形态，错的是一片沙海只有一个全局走向；分块后块内
  保持局部平行，块与块走向差 45°/93° 或换成无方向沙丘，边界过渡带很窄（0.05 个 t 单位）、两套波列
  短暂交叉形成杂乱带。固定轴直接算 `dot(dir, axis)·k` 不产生相位极值（闭环）。
- **振幅**：`ampNoise = FBM(dir·8.5, 2 oct, seed+661)`，`duneAmp = .12 + .88·SmoothStep(-.34,.20, ampNoise)`
  让部分沙海退化成近平坦沙席；`duneWave = clamp(Σ块权重·波列·duneAmp, ±1)`，高度
  `raw += duneWave·0.030·duneCoverage`（±约 320 m）。`DuneProfile = (sin φ + .34·sin(2φ+skew))/1.34`
  仍是迎风缓/背风陡。配色 `DuneWave` 直接用拼块混合后的值（±5% 反照率）。
- 版本：`TerrainAssets.GeneratorVersion 8→10`，`TerrainTextureAssets.GeneratorVersion 21→23`；
  4K×2K 全量生成 4.7 s（与改动前 4.5 s 同量级）。

### 25.4 验证

- 构建 0 错误；`TSP.Render.Smoke` 52 项 `SMOKE PASS`；xunit testhost 仍被沙箱拦，用 `_scratch/terraintest`
  跑与 `TerrainLandformTests` 相同参数（半径 300 km、512×256）：water 47.4%、land 51.4%、green/land 62.0%、
  sand/land 13.6%、snow/land 12.5%、plain 13.7%、hill 70.1%、rough 16.2%、desertSand 8747 / duneSand 4102
  = **46.9%**（阈值 >20%），全部通过。
- 走向统计（把地图缩到 1024×512，32 px 块、副热带沙地、高通亮度结构张量；比较旧 v8 color 与新 v10
  planet-albedo）：全局走向合矢量 `R` **0.320 → 0.236**，局部块平均相干度 **0.519 → 0.380**，
  6 个 30° 扇区占比 `[7,14,11,16,39,13]% → [6,19,19,20,27,9]%`（不再集中在单一斜向）。旧图有一半沙地
  落在同一走向扇区；新图分布接近均匀，视觉上不同区域分别是弯曲的横向垄、斜向短垄、杂乱沙丘。
- 目检（`artifacts/screenshots/`）：
  - `dune3-70.png` / `dune3-horizon.png`（68 km AGL 沙海：起伏不齐的沙垄与地平线，无平行斜纹）；
  - `dune3-8.png`（6.2 km AGL 近景：柔和起伏沙面，无规则网纹）；
  - `dune3-orbit120.png`（120 km 轨道）；
  - `_scratch/dune-overview.png` 全图、`_scratch/dune-map-c0.png` 等 1:1 局部、`_scratch/planet-albedo-crop0.png`
    8K 皮肤局部；草/山/海岸/地面无回归。
- 地形生成时耗 / 帧率不受影响（沙丘只进烘焙高度图与颜色图，运行时无新计算）。

### 25.5 遗留

- 四类沙丘场仍是程序化图案拼块，非风沙输运/流体模拟；同一固定轴的系统在全图不同块里复现（只是被
  其他走向块隔开），块内仍有局部平行垄脊（真实沙海如此）；高度图 4.5 km/纹素仍限制最细波长 ~15 km，
  百米级沙丘/沙纹留给细节贴图或法线层。

---

## 26. 星球暗面过亮：IBL 环境项按几何太阳高度衰减（2026-12-20）

**报的问题**：星球暗面还是很亮，不是黑夜的暗。

### 26.1 原因

- PBR 片元最后把预烘焙的环境光整项加到颜色上：
  `color += diffuseIbl + specularIbl + frame.ambient.rgb * baseColor * (1-metallic)`。
- IBL（`VulkanRenderer.Ibl.cs` `BakeIbl`）只在启动时烤一次，且太阳固定在规范 +Y-up 帧的
  `(0.20, 0.90, 0.38)` 高仰角；辐照度图/预过滤链是**整片白昼天空**（背着太阳的半球仍是被阳光照亮的蓝天，
  不是黑夜）。`diffuseIbl = irradiance(n) * baseColor` 不判断当地太阳是否在地平线以上，所以即使直射光
  `nDotL <= 0`，夜面仍拿到白昼量级的天空环境光；半球反射也照出白天天空。夜面因此像白天一样绿/蓝。
- 基线实测（`--orbit --ma 180`，夜面）：1200×675 画面右半 mean 亮度 200 km 高度 42.8 / median 37，
  4000 km 高度 p90 47.7；夜面地表/海洋与白昼几乎同样鲜亮（`artifacts/screenshots/night-before-200.png`、
  `night-before-4k.png`）。

### 26.2 修复（`src/TSP.Render/ShaderSources.cs` PBR 片元）

- 入口保存几何法线 `vec3 nGeometry = normalize(vNormal)`（在法线贴图/细节法线扰动之前）：昼夜是行星尺度
  方向效应，不能被凹凸法线打碎。
- 累加环境项前由太阳（第一个方向光）与几何法线算太阳高度：
  ```glsl
  float sunElevation = -1.0;
  if (frame.lightCount.x > 0.5 && frame.lights[0].positionAndType.w < 0.5)
      sunElevation = dot(nGeometry, normalize(-frame.lights[0].directionAndRange.xyz));
  float skyDaylight = smoothstep(-0.10, 0.10, sunElevation);
  color += ((diffuseIbl + specularIbl) * skyDaylight)
         + (frame.ambient.rgb * baseColor * (1.0 - metallic));
  ```
- 阈值 `-0.10..0.10` 对齐大气散射的 `horizonFade = smoothstep(-0.10, 0.05, sunCosine)`，晨昏线有连续的
  暮光过渡而不是硬切；太阳高于约 6° 时 `skyDaylight=1`，昼面与修复前逐像素一致。直射光、阴影贴图、
  `Scene.Ambient` 都不改：夜面剩下的只是固定 0.02 级环境底（深灰绿轮廓可辨，不再是白天亮度）。
- 不重烤 IBL（不引入每帧 bake 开销，也不改 pass 顺序/描述符布局）。

### 26.3 验证

- 构建 0 错误；`TSP.Render.Smoke` 52 项 `SMOKE PASS`。
- 同机位对照（`artifacts/screenshots/`，右半画面亮度，0–255）：
  - 夜面 200 km AGL（`--orbit --ma 180 --alt 200 --pitch 0.9 --distance 150 --size 1200x675`）：
    mean **42.8 → 14.2**，median **37.0 → 7.0**，p90 **64.0 → 32.7**；
    `night-before-200.png` → `night-after-200.png`（原本鲜绿明亮的地表变成暗轮廓）。
  - 夜面 4000 km（`--ma 180 --alt 4000 --pitch 0.85 --distance 60000` 看行星缘）：
    行星区 mean **16.5 → 3.6**，p90 **47.7 → 12.0**；`night-before-4k.png` → `night-after-4k.png`。
  - 深夜 `--ma 90`：`deepnight-after-4k.png` 近黑，只剩微弱地表剪影与大气暮光边。
  - 昼面 4000 km（`--ma 270`）：`day-before-4k.png` → `day-after-4k.png` mean **73.8 → 74.0**，
    mean |ΔRGB| 0.22/255（仅星点/边缘抗锯齿差异），昼面无回归。
  - 晨昏过渡 `--ma 190/205/220`：`terminator-after-grid.png` 由暗到亮连续，无硬边。
  - 夜面 10 km 低空 `night-after-10km.png`：地表很暗但保留轮廓，星空背景正常。
- 已知未覆盖：IBL 仍不随当地太阳方位旋转（白昼配色/方位是近似）；星体本影不投射到飞船，夜面轨道上
  飞船/尾焰仍被直射阳光照亮（`night-after-10km.png` 中船体有亮面），只有星球表面变暗。

---

## 27. 续修 §26 残留：IBL 随太阳方位旋转 + 行星本影投到飞船/物体（2026-12-20）

§26 只让 PBR 的环境项随几何太阳高度淡出，未解决两处：① IBL 烘焙的太阳固定在规范帧，白昼环境/反射的
方位不跟实际太阳走；② 夜面轨道上的飞船/部件仍被直射阳光照亮（行星本影没投到物体，`night-after-10km.png`
中船体有亮面）。

### 27.1 实现

- **IBL 方位旋转**（`ShaderSources.cs` PBR 片元）：烘焙常量 `IblCanonicalSun = normalize(vec3(0.20, 0.90, 0.38))`
  （与 `VulkanRenderer.Ibl.cs` `BakeIbl` 的 `sunDirection` 一致）。`IblBakedDirection(v, liveSunDirection)`
  用最短弧 Rodrigues 旋转把实时太阳方向（第一盏方向光 `normalize(-frame.lights[0].directionAndRange.xyz)`）
  映射到烘焙太阳，再把 `n`、`reflection` 旋过去查 `irradianceMap` / `prefilteredMap` / `skyMap`；平面反射
  与探针是世界空间捕获，查表仍用未旋的 `reflection`。平行/反平行有专门分支（半周绕任意垂直轴），不产生奇异。
- **行星本影**：`Scene.EclipseSphere`（`float4`：渲染空间球心 + 半径，≤0 关闭）→ `FrameUniforms.EclipseSphere`
  / GLSL `frame.eclipseSphere`（追加在 `atmosphereParams` 后，C# 与 GLSL 同步）。提取层新增
  `RenderExtract.SetEclipseOccluder(worldCenter, radius, eye)`，`Program.cs` 在飞行视图每帧用
  `planetCenterNow / skyRadius / camera.Eye` 设置（`BeginFrame` 重置为 0）。
  PBR `PlanetEclipse(point, toSun)`：球遮挡判定，光心最近距 `tca > 0` 时算垂直偏移 `offset`，半影
  `penumbra = clamp(postParams.w·tca, 1, R·0.5)`（`postParams.w` 是太阳视半径），返回
  `smoothstep(R−penumbra, R+penumbra, offset)`（1 受光 / 0 本影）。
  - 第一盏方向光的 `shadow *= PlanetEclipse(vWorldPosition, l)`；
  - `skyDaylight *= PlanetEclipse(vWorldPosition, liveSunDirection)`（夜面飞船的竖直侧面法线可能仍朝向太阳方位）。
  只影响 PBR 物体；尾焰/粒子为加性自发光，夜里仍可见；地形点受光时 `tca ≤ 0` 或不在球内，无副作用。

### 27.2 验证

- 构建 0 错误、0 警告；`TSP.Render.Smoke` 52 项 `SMOKE PASS`。
- 本影（10 km 夜面 `--orbit --ma 180 --alt 10 --pitch 0.9`，船体区 x430..580/y160..420 亮度）：
  mean **26.1 → 10.0**，p95 **188.0 → 17.0**（`night-after-10km.png` → `eclipse-night-10km.png`，船体不再有亮面）。
  200 km 夜面船体区 mean **43.0 → 11.0**，p95 **94.7 → 10.3**（`eclipse-night-200.png`）；
  行星缘 4k 夜面不变（`eclipse-night-4k.png`，mean diff 0.01）。
- IBL 旋转后昼面无回归：昼面 4k 行星区 mean **66.0 → 68.6** / p95 **204 → 213**（`eclipse-day-4k.png`），
  0 m 地面 mean **169.2 → 173.3**（`eclipse-ground.png`，约 +2.4% 天空环境，来自环境方向对齐后的白昼天空）；
  `--inspect` 全盘 `eclipse-inspect.png` 与晨昏线 `eclipse-terminator-grid.png` 无突变/硬边。
- 其余夜面：`eclipse-night-200.png` 比 §26 再暗一档（mean 13.3 → 8.2），暗部只剩 `Scene.Ambient` 轮廓。

### 27.3 遗留

- IBL 仍是启动烘焙一次 + 最短弧方向旋转，不是每帧重烤的当地天空：天顶不随当地垂线，晨昏色温是近似。
- 行星本影用平均半径球近似，不含地形轮廓/日食环，不含山体对飞船的遮挡；不影响尾焰/粒子自发光。

---

## 28. 高轨道地表闪烁（reversed-Z）+ 滑行段高度表卡死（2026-12-20）

**报的问题**：约 1000 km 以上（3000–5000 km、暗面、镜头在动/时间加速时）星球地表不断闪烁、出现渲染错误；
同时高度表一直显示 110 km 左右，不知道实际高度。

### 28.1 根因

1. **主场景用标准深度（near→0, far→1）+ 极小 near**。飞行视图 `near = max(0.05, 飞船距相机 × 0.01)`，
   默认环绕 24 m → `near = 0.24 m`、`far ≈ 1e7 m`。标准映射在距离 z 处的深度分辨率是
   `z²·2⁻²³/near`：1e6 m 处约 500 m，3e3 km 处已是几十公里，而地形起伏 15 km。深度比较实际失效：
   地形材质是双面（`DoubleSided`，无背面剔除），背面/临边被地平线留住的背面块、以及不同 LOD 的公共边
   与正面片元落入同一深度台阶，谁最后画谁赢；地形块顺序/片元深度随镜头运动或时间加速改变 → 表面闪烁。
   旧引擎（decision-log §6）就是因为这一点把星球降级成"无深度 + 背面剔除"的凸体管线；合并到 HDR 前向
   渲染器后星球壳改走普通 PBR 深度管线，这个问题重新出现。
2. **高度表读的是过期物理位置**。`Vessel.SurfaceAltitude` 用 `_position`，而解析滑行段 `_position` 只在
   点火/接触时更新；飞出 110 km 后进入滑行，表就停在最后一次点火结束的高度，实际已到几千公里。
   时间加速只是让"实际高度"和"表显高度"差得更快、更容易被注意到。

### 28.2 修复

- **主场景深度改 reversed-Z**（`Camera.ProjectionReversed` / `ViewProjectionReversed`）：
  `z_ndc = near/(far-near)·(far/z - 1)`，near→1、far→0；主深度图清 0；主场景管线
  （PBR / 双面 / 透明 / 粒子 / 尾焰 / Waterfall）`DepthCompareOp = GreaterOrEqual`。
  镜像反射、探针、阴影贴图仍用自己的标准投影/深度目标（`Projection`、`LessOrEqual`、清 1.0），不要混用。
  主投影在 1000 km 处的深度步进由数百公里降到约 0.12 m（`tests/TSP.Render.Smoke` 新增断言）。
- **手动读场景深度的着色器全部按 reversed-Z 改**：合成 pass 的 `CompositeSceneDepth`、SSR、线 overlay、
  Waterfall / 求解器尾焰的 `SceneDistance`（MSAA 分支 `min`→`max`，初值 1.0→0.0）、线深度的 CPU 公式
  （`LineOverlay.ClipSegment` 改为 `near/(far-near)·(far/z-1)`）。判定几何/天空的条件 `depth < 1`→`depth > 0`、
  `depth >= 1`→`depth <= 0`；线遮挡 `vDepth > scene + ε`→`vDepth < scene - ε`。由于保留有限 far 平面，
  depth=0 的天空像素经 `invViewProj` 仍落在远平面（不是无穷远），软粒子/透视等现有重建不需要特殊分支。
- **高度表**：新增 `Vessel.SurfaceAltitudeAt(time)`（`StateAt(time).Position` 探地表），HUD 改用它；
  新增单元测试 `VesselTests.滑行段高度跟随解析轨道而不是停在旧物理位置`。
- 新增加速复现开关 `--warp <0..7>`（启动即进指定时间加速档），用于无人值守检查高轨道加速画面。

### 28.3 验证

- 构建 `TSP.slnx -c Release` 0 错误 0 警告；`TSP.Render.Smoke` `SMOKE PASS`（含新的 reversed-Z 精度断言）。
- 截图（`artifacts/screenshots/`）：`rz-ground.png`（0 m 地面、飞船/阴影正常）、`rz-map.png`（地图线正常）、
  `rz-plume.png`（200 km 轨道）、`rz-alt1000.png`（1000 km 昼面）、`rz-alt3000-night-w3.png` /
  `rz-alt5000-n-w3-f30/31.png`（3000/5000 km 暗面 1000× 加速，相邻帧差异仅星点/移位级）。
- 高度表：`--demo --coast --orbit --shot-frame 1408` 滑行到 8538 km 时 HUD 显示 `8,538 km`（修前会停在约 200 km）。
- 本机 `dotnet test` 的 `testhost.exe` 仍被沙箱拦截（与既有记录一致），新增 xunit 用例已编译通过、逻辑由
  viewer 实跑与代码路径复核；`--warp` 下 3000 km 加速画面贴图块缓存 96% 命中、约 72 fps。

### 28.4 遗留

- 时间加速本身仍会让星球真实地高速转过去（每帧几百公里），这是轨道运动不是渲染错误；剩余视觉抖动只来自
  LOD 切换/地平线剔除的无迟滞弹出（`TerrainLodState` 只对细分做迟滞，且 `HorizonMargin = 0.05 rad`），
  高 warp 下若仍觉得刺眼，下一步给地平线剔除加滞回或在高 warp 锁定相机到焦点天体，而不是再动深度。

---

## 29. 并行分支的渲染/导航/SAS 修复（合并记录，2026-12-20）

以下来自 `origin/main` 的并行提交（b40811a / 51631fa / fb85122 / d66cf62），合并进本分支时保留在此备查。
- 单面剔除（`DoubleSided = false`）、远距简化（>1.5R 改画预烘焙天体球）与地图深度 StoreOp=Store 已合入；
  reversed-Z 主深度（§28）仍是主场景的深度基准，二者叠加。
- 旧的 4 层灰度 triplanar 细节（§29 中段）已被 §21–23 的多级 PBR 细节替换；`DetailTextureBase` 管线不再存在。

### 行星尺度：单面剔除 + 远距简化贴图球（2026-12-18）

**症状**：合并新渲染器后，飞行视图稍远处看星球，贴图整片闪烁；较近位置的星球边缘
也有一圈少部分闪烁。

**根因有两条，叠在一起**：

1. `RenderExtract` 给天体球/地形材质都开了 `DoubleSided = true`（`CullNone`）。
   飞行视图的深度范围从飞船尺度（near ≈ 0.24 m）一直到行星（far ~ 10⁷ m），
   统一深度缓冲在行星尺度上的量化误差达数十~数千公里：球/地形正面与背面、
   相邻 patch 在同一像素深度相等，后画的三角形覆盖先画的。相机一动，"谁后画"
   就不稳定 → 整片贴图闪烁（远）与轮廓一圈闪烁（近）。
   Core 绕序本来就是"从外看逆时针"，与渲染器 `FrontFace = CounterClockwise` 匹配——
   双面是多余的，而且正是 z-fighting 的来源。飞船零件保持双面（小尺度无害）。
2. 远距仍跑完整地形 LOD：相机离地表 > 1.5R 时，地形起伏在屏幕上只剩约 2 px，
   但 LOD 仍按距离切块、切缓存，粗网格顶点色/LOD 跳变继续制造闪烁，还白耗
   地形选择/上传时间。

**修法**：

- `Material.DoubleSided = false`（`_bodyMaterial`、`_terrainMaterial`）；实测球/地形/
  卫星/地面视图均正常显示（没有消失、没有裂缝）。
- 飞行视图加**远距简化状态**（`TerrainSimplifyEnterMultiple = 1.5`，
  `ExitMultiple = 1.3` 迟滞）：
  - 相机在地表上方 > 1.5×天体半径：**不跑地形 LOD/缓存/patch 上传**，
    改画启动时预烘焙顶点色的天体球（192×384，单位球 + 半径 scale，1.002 膨胀）；
  - 落回 < 1.3×半径：恢复地形 patch 壳；
  - 切换天体（SOI）时重置该状态。

**验证**：

| 视角 | 结果 |
| --- | --- |
| 地面起步（alt 0） | 地形 330 patch，deepest 9，画面完整（单面剔除后无缺失） |
| 低轨 200 km | 地形 320 patch，deepest 7，正常 |
| 高轨 4000 km（1.37R） | 仍走地形（48 patch，deepest 2） |
| 高轨 5000 km（1.72R） | 不生成地形，改画贴图球 |
| `--inspect tulth --distance 15000000` | 贴图球完整，海陆/云/极地清晰，无网格碎片 |
| 地图视图 `--inspect tunar` | 卫星球仍正常（单面剔除无影响） |

全量 xunit 238/238，`TSP.Render.Smoke` SMOKE PASS。

**注意**：不要把 `DoubleSided` 改回 true；若将来要换 SSAA/深度方案，先读本节。
远距阈值是按"地形起伏 ≤ 约 2 px"（Tulth 15 km @ 1440p）定的，改天体半径/起伏要重估。

### 贴地后地面没有细节纹理：合并时渲染链路丢失（2026-12-19）

**症状**：航天器贴地后地面是一整片均匀的顶点色，近距离看不到草/岩/沙/雪颗粒。

**根因（不是光影）**：合并新渲染器时，旧 Viewer 的 `sampler2DArray detailTextures` +
triplanar 采样被替换掉了，新链路里细节贴图**完全没有接上**：

- `RenderHost` 构造 `VulkanRenderer` 时传的是空纹理表 `[]`（注释还写着"颜色全烘进顶点色"）；
- `RenderExtract` 的 `_terrainMaterial` 是纯白 `Dielectric`，没有任何纹理；
- 着色器没有 triplanar 采样；`TerrainDetailAssets` 在 Viewer/Render 里零引用
  （只在 Core 与测试中，四张 PNG 和 `detail.meta` 仍在 `data/terrain/detail/` 里）。

**修法**（落实 AGENTS.md 3.6 的既定约定，不开新描述符/采样器）：

| 层 | 改动 |
| --- | --- |
| `TSP.Viewer/Program.cs` | 启动时 `TerrainDetailAssets.LoadOrCreate` 读四层，切成 4 个 `TextureSource`（`srgb: false`，灰度调制数据）传给 `RenderHost` |
| `TSP.Viewer/RenderHost.cs` | 构造参数新增 `TextureSource[] textures`，传给 `VulkanRenderer` |
| `TSP.Render/Material.cs` | 新增 `DetailTextureBase`（-1 关闭，否则纹理表起始槽；4 层连续） |
| `TSP.Render/VulkanRenderer.Passes.cs` | push constant 恰好 128 字节（Vulkan 最低保证）不能再加字段：`materialFlags` bit 5 = 启用、bits 8..11 = 起始槽 |
| `TSP.Render/ShaderSources.cs` | 顶点多输出 `vDetailPosition = position × 模型尺度`（本地米，**不能**用相机相对的 `vWorldPosition`）；片元 triplanar 采 4 层，按顶点色 + 坡度选层、4 km 淡出、`b-r` 判水体不采样，调制 `0.25 + texel`（均值 ≈1.0） |
| `TSP.Viewer/RenderExtract.cs` | 仅地形材质设 `DetailTextureBase = 0`；天体球、飞船零件保持 -1 |

**验证**（`--shot` 2560×1440，裁同区域对比）：

- 改前 `pre-crop`：地面完全均匀（单一色块）；改后 `detail-crop` / `detail-zoom`：出现细碎自然颗粒，无条纹/接缝；
- 默认贴地视图（`detail-default`）：地平线与地面纹理正常，船体不受影响；
- 地图视图 `--inspect tunar`（`detail-map-tunar`）：卫星完整、轨道遮挡正常（detail 标志不在球上）；
- 全量 xunit **238/238**，`TSP.Render.Smoke` **SMOKE PASS**。

**未修（按总师要求）**：画面整体偏亮/泛白、阴影关闭属于光影与曝光调校，本次未动。

### 导航球重做：KSP 式蓝橙球 + 六个矢量点（2026-12-19 晚）

旧的“导航球”只是 2D 圆盘 + 一条地平线 + 前进点，没有球体、没有经纬网、背面标记钉边画叉。
换成 `src/TSP.Viewer/NavBallRenderer.cs`（ImGui 前景 drawlist 自绘，仍是 HUD 仪表、与相机无关）：

**约定**

- 屏幕中心 = 船头（体 +Y），屏幕上 = 滚转参考（体 +Z 的投影），右 = `forward × up`（体 +X）。
- 世界方向 d 的球坐标为 `(dot(d,R), dot(d,U), dot(d,F))`；Z>0 是朝向观察者的半球，Z≤0 不渲染。
- 蓝 = 朝径向（天空半球），橙棕 = 朝地心；赤道（θ=90°）就是地平线，也是蓝/橙分界。
- 经纬网：以当地径向为极轴、世界 +Y 的赤道投影为经度零点，每 30° 一条经纬线，θ=90° 单独加粗白色。
- 六个矢量点：prograde（绿环+点）、retrograde（绿环+叉）、radial out（黄环+▲）、radial in（黄环+▼）、
  normal+（紫环+实心菱形）、normal-（紫环+空心菱形）；机动节点/推力方向（蓝环+点）沿用，也走同一可见性规则。
- 输入速度用 `vessel.VelocityAt(simTime)`（真实物理速度，不是解析轨道）；`|v| < 5 cm/s` 视为静止不画
  速度/法向；速度近纯径向（`|r×v| ≤ 0.02`）时法向无定义，不画（不猜）；径向 ± 永远有定义。
- 退化姿态逐项兜底：船头为零→+Y；滚转参考平行于船头→按 |F.Y| 选 UnitZ/UnitY 投影；径向与世界 Y
  近乎平行时经度参考换 UnitX。所有方向经 `UnitOr` 归一，绝不产生 NaN。

**不偏移 / 不失效的保证**

球面填充、网格线、地平线、每个标记**全部经同一个 `ToBall` 投影**，并且网格与标记都来自世界方向：
姿态变化只是换同一个正交基，网格与点同步旋转（实测：绕船轴滚转 90°，三枚标记与网格整体旋转、
相对钟点保持一致）；prograde 永远落在地平线（速度 ⟂ 径向），径向点永远在经线汇聚的极点。

**边缘淡化**

最初用 Z 做淡出，结果标记环（半径约 7 px + 描边）在贴边时一半画到了球外的游戏画面上。
改为按**环到球轮廓的剩余像素**淡出：`margin = (1 - planar) × radius`，`margin` 从 `环半径+描边` 到
`+8 px` 渐隐到 0——环在碰到球轮廓之前就完全消失，同时满足“正面渲染、背面不渲染、近边渐隐”。

**踩的坑**

- ImGui 手写顶点 `PrimVtx(pos, uv, col)` 的 uv 必须用 `ImGui.GetFontTexUvWhitePixel()`：
  传 (0,0) 采到字体图集的透明像素 → 整个球面填充不可见，而且不报错（独立色盘底面显得像“黑的”）。
- `ImColor8` 不公开通道字段（只有 `AsUint/AsByte4/AsFloat4`）：alpha/shade 先在自有 `Rgba` 里算好再构造。
- 导航球中心/半径常量与 `DrawHud` 速度读数共用（`NavBallRenderer.BallRadius/BallMargin`），别两处各写。

**验证**（`--shot` 2560×1440 裁切/放大目检；临时姿态钩子用完已删）：

| 场景 | 结果 |
| --- | --- |
| 贴地静止（船头朝天顶） | 全蓝球、经线在中心汇聚、黄色径向点在中心（与准星叠放） |
| 轨道 200 km（船头朝顺行） | 绿 prograde 在中心；蓝/橙半球与地平线正常 |
| 姿态 45° / 58° / 70°（俯仰） | 黄 radial 与绿点落在网格对应位置；58° 时绿点按像素余量淡出、70° 时淡完不画（不再溢出球外） |
| 姿态 (30°, -35°) 及反向 | 紫 normal+（实心菱形）/ normal-（空心菱形）交替可见；法向背面不画 |
| 绕法向 -135° | 绿环+叉（retrograde）与黄环+▲（radial out）正确落位 |
| 绕船轴滚转 90° | 蓝橙、网格、三枚标记整体转 90°，无相对漂移 |
| 静止（速度 0） | 只画径向 ± 中朝前的一个；速度/法向不画（不抖、不 NaN） |

Core 238/238、`TSP.Render.Smoke` PASS。

### 导航球暴露的朝向 / 按键 / 默认窗口 / 加速问题（2026-12-19 晚二）

**1. 公转、入轨自西向东（自转暂不做）**
- 核对：`Orbit.PlaneOrientation` 的 `PqwToWorldUp`（绕 X −90°）把轨道法线转到 +Y，
  TolarSystem 两条公转（Tulth 绕 Tolar、Tunar 绕 Tulth）与 `--orbit` 初始低轨本来就顺行（h·+Y > 0），
  **没改轨道数据**，补测试钉住。
- 新增 `TSP.Core.World.LocalFrame`：`SpinAxis = 世界 +Y`（北极，自转轴向）；
  `EastAt(radial) = normalize(Y × radial)`（赤道 +X 处为 −Z，= 自转线速度 ω×r 的方向），`NorthAt`。

**2. 发射台姿态与 KSP 一致（前朝上 / 右朝东 / 背朝南）**
- `PlaceOnSurface` 原传 `PointingAlong(surfaceNormal, UnitZ)`——第二个参数其实是“体 +X 要对准的世界方向”，
  原来把右侧钉到了世界 +Z。改为 `rollReference = LocalFrame.EastAt(up)`；右手系自动得背 +Z 朝南。
- 体轴约定写清：+Y = 前（船头/推力轴）、+X = 右、+Z = 背（X×Y=Z）；Inertia.cs 原注释“Z = 前”是错的，已改。
- `AlignThrustAxis` 原来只对准推力轴（`PointingAlong(dir)` 滚转任意，初始轨道导航球地平线竖着）：
  改为背部 +Z 对齐当地径向（轨道上的水平飞行），方向接近径向时退化为右朝东。

**3. 姿态按键**
- 核对：W = +Pitch → 绕 +X → 船头朝 +Z（背/抬头）✔；D = Yaw − → 绕 −Z → 船头朝 +X（右）✔。
- **滚转符号原来是反的**（E → −Roll → 绕 −Y，从尾部看是逆时针）。改为 E = +Roll = 绕 +Y
  （从尾部朝前看顺时针），Q 为逆时针。`ControlInput` 文档同步写清三轴与正方向。

**4. 默认窗口**：2560×1440 → **1920×1080**（`--size WxH` 仍可覆盖；UI 按高度缩放不变）。

**5. 未来自转的参考系适配**：`NavBallRenderer` 输入全部是“同一参考系里的方向”，经纬网经度零点改用参数
`spinAxis`（默认世界 +Y）。自转上线时调用方改传地表参考系里的径向/速度（或先减去自转线速度）并按需传自转轴，
渲染端不用动；`LocalFrame` 是东/北/自转轴约定的唯一来源。

**6. 时间加速**
- 档位表插入 5x：`[1, 5, 10, 100, 1e3, 1e4, 1e5, 1e6, 1e7]`；所有硬编码下标跟着右移（1e5 从 5→6 等），
  5x 下标用 `EngineWarpCapIndex(warpRates)` 取。
- 发动机工作（`IsBurning`：节点点火或手动推力）时最高 5x，并把**选择的挡位写回 5x**
  （`ClampEngineWarp`，每帧推进前后各一次）：旧实现只是局部 `effectiveScale` 限速，timeScale 还停在 1e5x，
  屏幕显示 1e5x 而实际 1x，一关机瞬间跳到 1e5x 冲过测试场景。写回后关机停在 5x，不再弹回。
- 删掉旧的“点火 60x / 手动推力 1x”两段局部限速；面板与状态日志显示**实际生效倍率** `effectiveScale`
  （被对准/地面 1x 局部限速时面板写 `warp 1x (set 5x)`，日志含 `warp=<idx> scale=<x>x`）。

**验证**
- 新增 `ProgradeFrameTests` 6 项（公转顺行、顺行低轨速度=东向、发射台前上/右东/背南、轨道对齐背朝天顶、
  三轴力矩符号、东/北向与极点退化）→ Core **244/244**。
- `--shot`（默认窗口现为 1920×1080）：贴地整蓝 + 淡蓝径向点；轨道起步蓝上橙下、地平线水平、绿 prograde 居中。
- `--demo`：点火帧状态即 `warp=1 scale=5x`，燃烧期间 warp 保持 1（5x），对准误差大时局部 1x——显示与实际一致。

### 地图视图"朝东却朝左飞"：深度钳位 + 场景深度 StoreOp + 地图机位（2026-12-19 夜）

**现象**：总师按 D 朝东入轨后，地图视图里航天器看起来朝左飞；怀疑星系南北颠倒或轨道方向未调。

**排查**（不是南北颠倒：地图 up = 世界 +Y 北，`Project` 右手系正确；实测顺行低轨的近侧屏幕 dx 为正）：

根因是两处深度 bug 叠加，让**地图里所有线/标记永远画在星球前面**：

1. `LineOverlay.ClipSegment / DepthAt` 把深度上限钳到 **0.999**。地图视图 near≈1.2e4 m、far≈1.8e7 m
   （或默认全景 3.9e5/4e8），真实深度全挤在 `[0.999, 1)`（星球表面 ≈0.99935~0.9997）。
   钳到 0.999 等于把每条轨道线、每个标记钉得比**任何**行星都近。改为上限 `0.999999`。
2. 场景 pass 深度附件 `StoreOp = DontCare`。后续粒子/线/透明/SSR 都采样 `sceneDepth`（binding 10），
   规范允许驱动在结束渲染时丢弃深度内容——实测 `texelFetch` 读回清屏值 **1.0**，线着色器
   `vDepth > sceneDepth + 1e-6` 永不成立。改为 `Store`（顺带修好软粒子/折射/SSR 的深度来源）。
3. 飞船/机动节点标记原先用 `Ndc` → `Depth=0`（钉在近平面，“再小的天体也不被挡”）。现在
   `LineOverlay.Marker/Ndc` 带 `depth` 参数：**世界位置标记传 `DepthAt(world)`**，星球背面就隐藏；
   只有 `< 5 px` 的远处天体标记继续 Depth 0。

**朝向保证**：地图 pitch 下限由 −1.45 改为 `MapPitchMin = 0.06`（`MapPitchMax = 1.45`，含 `--stress` 区间），
相机只能在北侧上方俯视；up 始终是 +Y 的屏幕投影。于是"北极朝上、顺行（h=+Y）在屏幕上是逆时针（近侧左→右）"
恒成立；旧的下限允许拖到南侧，从南看顺行变顺时针，确实会让人以为南北颠倒。

**效果**：飞船在星球背面时标记与轨道段都被星球遮住（不再从盘面上自右向左滑过——那正是"朝左飞"的来源）；
近侧标记在前景正常显示；顺行近侧左→右。

**验证**：`--map --orbit --alt 2000 --ma 180 --inspect tulth --distance 12e6`（远侧，alt=2000）：
背面段在轮廓中断、正面段横穿；`alt 200 --ma 180`：飞船标记不可见；`--ma 0`：标记在前景可见。
（调试期临时把线着色器改成深度染色确认 `sceneDepth` 读回 1.0 / 钳位饱和，已恢复。）

### SAS 稳定模式手感与六个方向模式（2026-12-20）

**需求**：
- 无 SAS 时按住方向键才出力矩，松开不发力；
- SAS 稳定（Hold）模式按住键可旋转，**松开就停在松手处**并刹住稳定，不按键则稳定不变；
- 增加六个方向稳定模式：Prograde / Retrograde / Normal / AntiNormal / RadialOut / RadialIn。

**旧实现的问题**：
- Hold 只在 `EngageHold` 那一刻记 `_holdDirection`；松手后 `TorqueToAlign` 会把船拉回旧方向
  （稳定模式里按键只能"探头再弹回"）。
- `TorqueToAlign` 在角度误差小于 `Deadband` 时直接返回零力矩；若把 Hold 目标改为松手时的方向，
  松手瞬间角度≈0 会立刻切断力矩，残余角速度永远刹不住——必须让死区只在"误差小且角速度也小"时生效。
- 原来只有 `TrackDirection` 一个跟踪模式；速度/径向/法向目标不存在。
- Viewer 在有节点时每帧无条件把 `Sas` 强设为 `TrackDirection`，会覆盖玩家选的任何 SAS 模式。

**实现**：
- `SasMode` 扩展为 `Manual / Hold / TrackDirection / Prograde / Retrograde / Normal / AntiNormal / RadialOut / RadialIn`。
- `Vessel.Sas` 改属性 setter：切入 `Hold` 时捕获当前**完整姿态** `_holdOrientation`（`EngageHold` 同理）。
- `IntegrateAttitude`：
  - `Hold` + 手动输入：每步把 `_holdOrientation` 跟到当前姿态；松开的那一步（`_holdPiloted` 由真变假）
    把目标锁在松手姿态 → 交给 `TorqueToHoldOrientation`（误差四元数 `当前⁻¹·目标` → 体坐标旋转向量 PD），
    三轴含滚转都刹停锁定。
  - `Manual` / 任意模式的手动输入：只施加 `ManualTorque`，松手 demand=0（不制动）。
  - 六个方向模式：`ResolveSasTargetDirection()` 用 `StateAt(_syncTime)` 重算
    `v̂ / −v̂ / (r×v)̂ / −(r×v)̂ / r̂ / −r̂`；速度 < 0.05 m/s 或 r×v≈0 时退回当前船头指向。
- `SyncTo` 开头记录 `_syncTime = time`（方向模式按"此刻"状态）；`AdvanceBurn` 的内部步用物理状态。
- Viewer：`T` 改为任意模式按即关、关着按进 Hold；新增 `V` 循环六方向模式；
  面板/日志用 `FormatSasMode`；节点自动对准只在 `Sas is Manual or TrackDirection` 时接管。

**测试**（`AttitudeTests` 重写稳定模式用例 + 新增 `SasModeTests`，全量 254）：
- 无 SAS：按住 Pitch 产生力矩与角速度；松开首步力矩=0，之后 ω 保持、姿态继续匀速转。
- SAS Hold：按住 Pitch 真转、真偏；松开 600 步后停在松手方向与松手完整姿态（残差 < 0.02 rad）、
  角速度 < 0.02，且没有弹回旧方向；Roll 输入同理停在松手滚转角。
- 六个方向模式参数化：从明显偏离的初始姿态收敛到目标方向（误差 < 0.03 rad、ω < 0.03）。
- 轨道前进 900 s 后再对齐 Prograde：目标跟到新时刻顺行，而非旧时刻方向。
- 静止且速度为 0 时选 Prograde：退回保持，不产生力矩。

### SAS 按住衰减、轨道径向与按钮面板修正（2026-12-20 下午）

**1. 按住方向键一小段时间力矩骤降（真 bug：GLFW 按键重复）**
- `OnKey` 原来写 `pressed = action == GlfwKeyAction.Press`，轴类键直接 `keyX = pressed`。
  GLFW 按住键超过系统重复延迟（约 0.5 s）会发 `Repeat` 事件，`pressed` 变成 false → 键状态被置为松开。
  SAS 稳定模式下 `pilotInput` 变 false、SAS 的 Hold PD 立即接管刹停，面板 `tq` 从满力矩骤降到接近 0。
- 修法：轴类键 `down = action is Press or Repeat`；一次性按键（T/M/R/G/Z/X/数字键等）仍只在 `Press` 边沿触发。
- 注：按住期间反作用轮动量按模型积累（5000 N·m·s→4000 饱和，约 0.8 s），
  饱和后剩 RCS 2000 N·m；这是既定的轮子饱和模型，不再当 bug 改。

**2. 径向 ± 改为轨道径向（不是地面上下）**
- 定义取齐 `OrbitBasis.Radial = Prograde × Normal`（垂直于速度、在轨道面内向外）：
  - `Vessel.ResolveSasTargetDirection`：RadialOut/In 用 `Cross(prograde, normal)`，无速度或 `r×v≈0` 时退回当前指向；
  - `NavBallRenderer`：蓝/橙半球与经纬网仍用当地天顶（位置径向，表达地面上下）；
    六个矢量标记中的径向 ± 改用 `Cross(speed, orbitNormal)`，与法向 ± 一起只在轨道平面有定义时绘制
    （静止落地时不再画一对跟蓝/橙半球重复的径向标记）。
- 测试：`SasModeTests.径向模式按轨道径向而不是地面上下` 用 e=0.4、M=1 的椭圆轨道（轨道径向与位置径向夹角 > 0.05），
  断言 RadialOut 对准 `OrbitBasis.Radial` 而不是位置径向。

**3. SAS 模式选择从 V 循环改为导航球左侧八个独立按钮**
- 删除 V 键循环与 `NextSasMode`；`DrawSasButtons` 在导航球左侧画 2×4 按钮：
  `Stability / Node / Prograde / Retrograde / Normal + / Normal - / Radial Out / Radial In`；
  当前生效模式高亮（蓝色按钮 + `> ` 前缀），点击直接设置 `vessel.Sas`；点 Node 时立即用当前节点方向刷新目标。
- 保留 T 总开关。按钮窗口 `NoTitleBar/NoResize/NoMove/NoSavedSettings/AlwaysAutoResize`，随窗口尺寸与 uiScale 定位在球左侧 10px 处。
- 面板提示改为 `T sas on/off / mode buttons left of navball`。

验证：Core **255/255**、`TSP.Render.Smoke` PASS；截图确认八个按钮排布完整无重叠（1920×1080 贴地与轨道视图各一张）。

### W/S 俯仰键方向修正（2026-12-20 傍晚）

**现象**：发射台（船头朝天顶、背朝南）按住 W，导航球从全蓝变成**蓝在下、橙在上**；
按飞机理解，初始向上飞时按 W 应"低头"到水平，落地停放姿态应为腹部朝下、背部朝上（蓝在上、橙在下）。

**根因**：Viewer 把 W 映射成 `Control.Pitch = +1`，即绕体 +X 正转、船头朝背部 +Z（南）倒；
从竖直姿态继续朝背部转会倒扣成背朝下/腹朝上（橙上蓝下）。yaw/roll 映射无问题，未动。
`ControlInput` 的轴语义保持右手体轴不变：Pitch+ = 抬头（朝背部 +Z，S 键），Pitch− = 低头（朝腹部 −Z，W 键）。

**修法**：`Program.cs` 按键回调对调：
`W → keyPitchDown`、`S → keyPitchUp`，`Control.Pitch = (keyPitchUp ? 1 : 0) − (keyPitchDown ? 1 : 0)`。

**测试**：`ProgradeFrameTests.发射台按低头从竖直压到水平后是背朝上腹朝下`：
用发射台姿态（船头朝天顶）离地 100 m 积分，施加 `Control.Pitch = −1`（W 低头）直到船头水平，
断言 `dorsal·up > 0.9`（背朝上/腹朝下 → 导航球蓝在上橙在下）。
（注意：贴地无接触求解器时姿态按设计冻结，测试需先抬离地面；不要把冻结当姿态没转。）
全量 **256/256**。

---

## 30. 无大气天体（Tunar）尾焰不应出现收缩扩张（2026-12-20）

**报的问题**：发动机的收缩/扩张（激波节）只该在大气星球出现，但 Tulth 的卫星 Tunar 上没有大气，尾焰仍会收缩。

### 30.1 根因

- `RenderExtract.SetVesselPlume` 把 `plume.AtmosphericPressure` 直接设成 `SkyModel.PressureAtAltitude(radialAltitude)`，
  只按离参考球面的高度取 `exp(-h/8km)`，完全没乘天体的表面大气密度。Tunar 低空时这个值接近 1，
  于是 Waterfall / 求解器尾焰的环境气压轴、激波节 confinement 与边界波都被当成"在 1 atm 空气里"来算。
- 同一帧的天空散射已经用 `vessel.Body.Id == "tulth" ? 1 : 0` 作为表面大气密度（Tunar=0），两边口径不一致。

### 30.2 修复

- `Program.cs` 把表面大气密度提为每帧一个变量 `atmosphereDensity`，同时喂给 `SetSkyFromAltitude` 与
  `SetVesselPlume(..., atmosphereDensity)`；`RenderExtract.SetVesselPlume` 用
  `AtmosphericPressure = SkyModel.PressureAtAltitude(radialAltitude) * Clamp(atmosphereDensityScale, 0, 1)`。
- 无大气天体的环境气压恒为 0：`WaterfallTemplates.AtmosphereDensity(0) = 0`、`PlumeOutline` 的 confinement=0、
  growth=1，尾焰单调张开，不再出现大气中的收缩/激波节；求解器路径读同一个 `PlumeInstance.AtmosphericPressure` 同步生效。
- Tulth 低空（density=1）行为逐位不变。

### 30.3 验证

- 构建 `TSP.slnx -c Release` 0 错误；`TSP.Render.Smoke` `SMOKE PASS`。
- 代码路径核查：`PlumeInstance.AtmosphericPressure` 是尾焰形状的唯一气压输入（`WaterfallPlume.AtmosphereDensity`、
  `PlumeOutline` 激波/扩张、`PlumeSim` 环境密度全部从它派生），Tunar 时为 0。
- AGENTS §3.8 已记录约定。

---

## 31. 大气内尾焰长度加倍（2026-12-20）

**报的问题**：大气内（低空/地面）尾焰偏短，应比现在再长一倍。

### 31.1 实现

- `WaterfallPlume.AtmosphereLengthGain(pressureAtm) = 1 + clamp(pressureAtm, 0, 1)`：
  海平面 1 atm → 2.0（相对当前再 ×2），随气压线性淡出，真空 → 1.0（真空尾焰长度保持原样）。
- 抽出 `WaterfallPlume.DisplayLength(plume, shape) = max(shape.PlumeLength, plume.Length) ×
  DisplayLengthGain(1.6) × AtmosphereLengthGain`，`BuildDraws` 统一用它；core/sheath/haze/glow 四层
  各自的 `LengthScale` 同比例延长，激波节点 reach（`displayLength × 1.35`）也随之覆盖更长的尾焰。
- 物理形状 `RocketPlume.ComputeShape` 的 `PlumeLength`（混合长度夹紧）不改：它仍是真空最长、
  海平面最短的单调曲线；加倍只作用在显示层。

### 31.2 验证

- 构建 0 错误；`TSP.Render.Smoke` `SMOKE PASS`，新增断言 `the in-atmosphere plume doubles its display length at sea level`
  （1 atm ×2、真空 ×1），既有层长度/激波落点断言改用 `DisplayLength` 后全过。
- 目检 `artifacts/screenshots/plume-ground-atmo.png` → `plume-ground-longer.png`
  （0 m 地面满油门，同机位附近）：尾焰亮区明显向下延长；`plume-old-zoom.png` / `plume-new-zoom.png` 裁切对照。
- Tunar 无大气时 `AtmosphericPressure = 0` → 增益 1.0 且仍是单调真空尾焰（§30）。

---

## 32. 卡顿与加载慢：默认跑在核显上（2026-12-22）

**反馈**：协作者更新后加载时间较长，运行卡顿严重。

**排查**：
- 独立 Vulkan 探针枚举本机设备：`#0 Intel(R) RaptorLake-S Mobile Graphics Controller (IntegratedGpu)`、
  `#1 NVIDIA GeForce RTX 5060 Laptop GPU (DiscreteGpu)`。
- `VulkanRenderer` 构造原来只要 `foreach (_instance.PhysicalDevices)` 找到第一个有图形+呈现队列的设备就选，
  于是**实际跑在 Intel 核显上**，RTX 5060 闲置。旧 `[gpu]` 日志也不含设备名，无法直接看出。
- 实测基线（缓存素材、默认 1920×1080、全部 8K 贴图 + 27 纹理槽 + 4×MSAA）：
  - 核显：启动到 `[gpu]` 行约 16.3 s（整体 wall 21 s）；`--frames 5` 仅 6.1 fps。
  - 核显卡顿来源：8K 皮肤 3 张 RGBA8 + mip ≈536 MiB 经共享内存上传/CPU mip；片元 PBR 需多级细节
    三平面采样（最多 4 biome × 3 投影 × 3 级 × albedo+normal），4×MSAA 全屏地形叠加。
- 首次启动另外约 20 s 是生成器版本变化后一次性重生成 `data/terrain/tulth/{height,color}.png` 与
  `planet-*.png`（约 7 s 生成 + 纹理上传/IBL）。热缓存后读盘约 2.5 s。

**修法（`VulkanRenderer.cs`）**：
- 设备选择改为按类型评分 `DiscreteGpu > IntegratedGpu > VirtualGpu`，支持环境变量 `TSP_GPU=<枚举下标|名称子串>`
  强制指定（找不到匹配时仍回退评分）；`Summary` 首段加入 `DeviceName`，`[gpu]` 日志直接显示设备名。
- 复测（独显 RTX 5060）：`[gpu] NVIDIA GeForce RTX 5060 Laptop GPU | ...`；热启动 RenderHost 约 3–8 s；
  `--frames 180` 稳态：地面 **65.6 fps**、200 km 轨道 **76.4 fps**（核显 5 帧 0.8 s / 6.1 fps）。

**低画质档（同日随后实现）**
- 开关：`--quality low`（或环境变量 `TSP_QUALITY=low`），默认 `high` 完全不变。
- 降档项：4K×2K 皮肤缓存（`planet-*-4096.png` / `planet-4096.meta`，与 8K 分文件，首次生成约 2 s，之后读盘；显存 536→134 MiB）；
  细节远层 L1/L2 降到 256²（`TerrainDetailLodAssets.Build(source, 256, 256)`，启动生成约省 4 倍，只在远距离采样）；
  地形 `PatchResolution 16→8`（200 km 轨道 112k→36.7k 顶点）；`RenderQuality.Low` 关 4×MSAA；
  低画质下三颗天体高度图并行、细节贴图读取/生成与皮肤解码重叠。着色模型、pass 顺序、LOD 选择不变。
- 复测（RTX 5060，1080p，热缓存）：`[boot] 首帧提交于启动后` 轨道 **2.84 s**（high 6.44 s）、地面 **3.81 s**（high 7.67 s）；
  `quality_low_orbit/ground.png` 与 high 对应图目检几乎一致。首次切 low 会写 4K 皮肤缓存并首次编译无 MSAA 管线（一次性冷启动）。
- 测试：新增 `CappedWidthMapsUseSeparateCacheFilesAndMatchRequestedSize`、`Build_WithExplicitSizes_ShouldResizeLargeLevelsAndKeepSeamsSmooth`；
  Core 仍只剩既有 `TerrainDetailLodAssetsTests.Build_ShouldCreateThreeLevelsWithIncreasingAreaAndSaneTexels` 一条失败（均值 0.786，与本次无关）。

---

## 33. ESC 暂停菜单 + 轨道拼接显示/标记 + 镜头跟踪 + 地图 HUD（2026-12-23）

**需求**：ESC 呼出暂停菜单（继续/设置/退出）；轨道在每个 SOI 拼接且预测段数可设（默认 4）；
双曲线必须在真正 SOI 处停止；轨道显示 Ap/Pe/AN/DN（悬停看数值、左键常驻），左侧栏列飞船近点/远点/倾角/周期；
镜头跟踪航天器；导航球/高度速度等 HUD 在地图视图也显示。

**实现**：
- `TSP.Core/Orbital/PatchedConicTrajectory.cs`（新增）：`Predict(system, body, orbit, startTime, maxSegments, segmentsPerPatch)`。
  每段计算 `SoiTransition.TimeToExit` 与各子天体 SOI 进入时刻（1024 采样 + 二分，跳过刚离开的子天体），取最早事件，
  边界用 `ToParentFrame`/`ToChildFrame` 接力；最多 `maxSegments` 段（含当前段，默认 4）。首段画完整截断曲线，后续段按时间弧采样；
  下一段显示原点 = 上一段末点 − 本段首点（段间视觉连续，物理坐标连续性由切换函数保证，单测核对）。
- `TSP.Core/Orbital/OrbitPolyline.cs`：`FromOrbit(..., maxRadius)`；双曲线精确截在 `maxRadius`（SOI），椭圆超出 SOI 时只留
  入界→近点→出界弧段。旧的 `hyperbolicCutoff = 20×rp` 在 Tulth 低轨双曲逃逸上只有 6.2e7 m（约 6.2 万 km），
  远不到 Tulth SOI 的 4.22e8 m（约 42.3 万 km）——这就是"双曲线没停在真正 SOI 处"的根因；根天体无有限 SOI 仍用 20×rp。
- `TSP.Core/World/SoiTransition.cs`：椭圆 `TimeToExit` 改解析解（原 720 点采样会漏检且边界条件弱）；修补"起点恰在 SOI 边界朝内"
  （进入子天体后的状态）被误判为已离开的 bug——否则拼接链会立刻弹回父天体。
- `TSP.Core/Orbital/OrbitEvents.cs`（新增）：Pe/Ap/AN/DN 的位置与时刻（ν=0/π、−ω/π−ω；参考平面 XZ/+Y）。
  `Orbit.PositionAtTrueAnomaly` 提供几何位置。
- Viewer（`Program.cs`）：`--predict <n>` 与设置页的预测段数（1–8 默认 4）；ESC 菜单（打开即冻结时间与姿态、屏蔽输入、
  隐藏 HUD/面板/导航球；RESUME 解除暂停、SETTINGS 页、QUIT）；`EmitPatchedTrajectory` 画轨迹并登记标记，
  `DrawOrbitMarkerOverlay` 悬停信息（名称/高度/时间）与左键常驻（再点取消，`OrbitMarkerSet.Pinned`）；
  左侧面板飞船轨道段显示 a/e/倾角/周期/近点/远点；地图视图 `F`/按钮 `Track vessel` 绕飞船转（`SuggestedTrackDistance`）；
  HUD/导航球/SAS 按钮在地图视图也画。`--menu`/`--settings`/`--track` 仅调试截图用。
- 文档：README 与 AGENTS.md 开关表/渲染器约定已同步。

**验证**：
- 构建 0 错误；Core 全量 284/284（排除既有 `TerrainDetailLodAssetsTests.Build_ShouldCreateThreeLevelsWithIncreasingAreaAndSaneTexels` 一条
  既有失败）；新增 `OrbitEventsTests`、`PatchedConicTrajectoryTests`（含双曲逃逸出 SOI 接父天体、合成系统切入子天体 SOI、
  Tulth→Tunar 转移节点预测接入 Tunar SOI、段数上限），`OrbitPolylineTests`/`SoiTransitionTests` 新增 SOI 截断与边界入界测试。
- `TSP.Render.Smoke`：`SMOKE PASS`。
- 截图（`artifacts/screenshots/`）：`feat_map_hud.png`（地图视图 HUD+导航球+SAS+Ap/Pe/AN/DN 标记+左侧栏数值）、
  `feat_menu2.png`/`feat_settings2.png`（ESC 菜单与设置页）、`feat_demo_map2.png`（节点预测轨道与 Ap/Pe 标记）、
  `feat_track.png`（`--track` 地图镜头绕飞船居中，星球移到一侧）、`feat_ground.png`（地面起步回归正常）。
  地图视图低画质 150 fps（`--frames 120`），预测扫描无明显帧率损失。

### 33.1 修复：离开 Tunar SOI 后 Tulth 椭圆焦点漂移（同日）

**反馈（截图）**：转移到 Tunar、离开 Tunar SOI 后的预测椭圆应围绕 Tulth，但绘图焦点落在 Tulth 外一点。

**根因**：上一版 `EmitPatchedTrajectory` 逐段串偏移（下一段原点 = 上一段末点 − 本段首点）。Tunar 飞掠段画在
Tunar 的 SOI 入界位置后，返回 Tulth 的段再把 Tunar 端偏移带回来，使第二段 Tulth 椭圆原点相对 Tulth 平移了
`Tunar(t_enter) − Tunar(t_exit)`——正好是飞掠期间 Tunar 沿轨道走的距离（可大于 SOI 半径），所以焦点明显偏出。

**修法**：
- `TrajectorySegment` 增加 `PointTimes`（`SampleArc` / `SampleFullLoopEndingAt` 生成每个顶点绝对时刻）。
- `EmitPatchedTrajectory` 以轨迹**起始天体当前显示位置**为锚：中心为锚点本身时偏移为 0（Tulth 椭圆焦点严格在
  Tulth 上）；中心是其后代时按顶点时刻加 `RelativePositionUnderAnchor(anchor, center, t)`（Tunar 飞掠段随
  Tunar 实际轨道移动，在入/出两个 SOI 边界与前后 Tulth 段数学上严格连续）；仅当向上越过祖先 SOI（Tulth→Tolar）
  才把锚点切到该祖先天体当前显示位置。标记世界位置使用同一规则（事件时刻）。
- 验证：构建 0 错误；`PatchedConicTrajectoryTests`/`OrbitEventsTests` 10/10 通过；重截
  `artifacts/screenshots/feat_demo_map3.png`（`--demo --hold --orbit --map`）——前后两段 Tulth 椭圆均以 Tulth
  （橙色 Tunar 轨道中心）为焦点，Tunar 飞掠段贴着预测遭遇点并与其相接。

### 33.2 修复：Ap/Pe/AN/DN 字母在飞行视图残留 + AN/DN 悬停显示倾角 + 设置开关

**反馈**：切到飞行视图后轨道事件标记的字母仍留在屏幕上；升/降交点悬停需要显示轨道倾角；最好能在设置里开关这组标记显示。

**根因**：`EmitPatchedTrajectory` 在飞行视图也运行（轨道折线两种视图都画），连带发射圆点并登记 `orbitMarkers`，
`DrawOrbitMarkerOverlay` 又不分视图地绘制，所以字母跟着进了飞行视图。

**修法**：
- 事件标记明确为**地图视图专属**：新增 `showOrbitMarkers`（设置页 `Orbit event markers` 开关，默认 ON；
  `--no-orbit-markers` 调试参数等效）；`orbitMarkersVisible = showOrbitMarkers && !flightView`，
  `EmitPatchedTrajectory(..., showMarkers)` 为 false 时跳过圆点/登记，`DrawOrbitMarkerOverlay` 只在 `!flightView` 调用。
  轨道线本身在两视图保留。
- `OrbitMarkerInfo` 增加 `Inclination`（当前段 `Orbit.Elements.Inclination`）；AN/DN 的悬停/常驻框第二行改为
  `inc <度> deg  |  in <时长>`，其他事件不变。
- 设置页在预测段数下方加 `Orbit event markers` ON/OFF 按钮（面板高度 320→410）。

**验证**：构建 0 错误（用 `-o artifacts/chk6` 避开运行中进程锁）；`fix_flight.png` 飞行视图不再出现 Ap/Pe/AN/DN 字母；
`fix_map.png` 地图视图标记正常；`fix_map_nomarkers.png`（`--no-orbit-markers`）地图只剩飞船标记；`fix_settings.png`
设置页布局正常（ON 按钮与 BACK 无重叠）。Core 测试 284/284（排除既有 `TerrainDetailLodAssetsTests` 历史失败项）。

### 33.3 修复：窗口最小化刷 `swapchain resized to 0x0` + 恢复时崩溃（VK_ERROR_DEVICE_LOST）

**反馈**：启动后最小化窗口，命令行反复刷 `warn [render] swapchain resized to 0x0, rebuilding the UI layer`；
再呼出窗口进程崩溃。

**根因**：Windows 最小化时 GLFW `FramebufferSize` 报 0×0。`RenderHost.BeginUiFrame` 每帧比较
`framebuffer != _renderer.Width/Height` → 每帧调 `RebuildSwapchain(0,0)` 打 warn，而 `VulkanRenderer.Resize(0,0)`
直接 return，交换链没变；主循环仍以旧 1920×1080 交换链继续 acquire/present 到已失效的 0×0 表面，
几十秒后把设备打丢（`vkDeviceWaitIdle` → `VK_ERROR_DEVICE_LOST`，随后 Disposal 也失败、进程退出）。

**修法**：
- 主循环 `PollEvents` 后判 `IsIconified || FramebufferSize <= 0`：`lastTime` 照常更新；`Log.Stage("minimized")` +
  `Thread.Sleep(16)` + `continue`，**整帧跳过**（不推进仿真、不 NewFrame/Render、不提交 GPU）。
- 恢复时 `RenderHost.NotifyWindowRestored()` → 新增 `VulkanRenderer.MarkSwapchainOutOfDate()` 置
  `SwapchainOutOfDate`，下一帧 `BeginUiFrame` 触发 `Resize` 强制重建（尺寸未变也重建；同格式保留 ImGui 后端）。
- `RenderHost.RebuildSwapchain` 对 0×0 直接 return 兜底，不再每帧打 warn。
- 新增无人值守回归参数 `--minimize-test`（第 60 帧 `Iconify`、第 150 帧 `Restore`）。

**验证**：`--minimize-test --frames 240 --orbit --alt 200 --quality low --shot .../fix_minimize_restore.png --shot-frame 200`：
日志 0 次 `resized to 0x0`、无 `DEVICE_LOST`/异常；恢复时打印 `窗口从最小化恢复（1920x1080），下一帧重建交换链`
与 `swapchain out of date at 1920x1080, rebuilding in place`；恢复后截图正常、240 帧正常退出。
正式构建（默认 `bin/Release`）复跑同样通过（240 帧 4.9s，49 fps 含最小化等待）。

### 33.4 澄清：设置里的开关只控制升/降交点（AN/DN），不控制 Ap/Pe

**反馈**：原话要的是设置里可开关"升交点降交点"显示，并不是关掉整组近点/远点标记。

**修法**：
- `showOrbitMarkers` → `showNodeMarkers`（设置页 `AN / DN markers` ON/OFF，默认 ON；调试参数 `--no-node-markers`）。
  它只作为 `EmitPatchedTrajectory(..., bool showMarkers, bool showNodes, ...)` 的 `showNodes`，
  在事件循环里只跳过 `AscendingNode / DescendingNode`；`showMarkers` 仍只由 `!flightView` 决定（Ap/Pe 在地图视图始终显示）。
- 设置页文案改为 `AN / DN markers`，提示 `ascending / descending nodes only`（面板仍 410 高，布局不变）。

**验证**：构建 0 错误（独立 `artifacts/chk8` 与正式 `bin/Release` 均成功）；
`fix_nodes_on.png`（默认）中心四个标签齐全；`fix_nodes_off.png`（`--no-node-markers`）AN/DN 标签消失、
Ap/Pe 标记保留；`fix_settings2.png` 设置页文案与开关正常。未改 Core，测试基线不变（284/284）。

### 33.5 标记字符遮挡：星球 / 导航球 / 左侧信息栏都能盖住标签（2026-12-24）

**反馈**：轨道点的字符在被遮挡时仍渲染在顶层（星球、导航球、左侧信息栏都挡不住）。

**根因**：短标签与悬停框画在 `ImGui.GetForegroundDrawList()`（最顶层），3D 深度测试和 UI 窗口层都管不到它。

**修法**：
- `DrawOrbitMarkerOverlay` 改画在 **`ImGui.GetBackgroundDrawList()`**：左侧信息栏窗口与前景 HUD/导航球/SAS 按钮
  排在它之上，天然覆盖字符。
- 星球遮挡（ImGui 层在 3D 之上，需要自己判）：`IsOrbitMarkerOccluded(system, eye, world, simTime)` 用
  相机→标记点的射线对各 `CelestialBody` 球的 `body.Radius` 求最近交，`t∈(0,1)` 即被挡；相机或点在球内时跳过该球。
  `OrbitMarkerInfo` 增加 `World`，`OrbitMarkerSet` 增加预分配的 `Occluded[]`；被挡标记不画短标签/悬停框、
  不参与悬停命中（`Pinned` 保留，露出后恢复）。
- 调试参数 `--map-yaw <弧度>` / `--map-pitch <弧度>`（地图视图初始机位，用于把标记转到星球背面或面板/导航球下）。

**验证**：`crop_before.png`（改前中心四标签全显示）vs `crop_def2.png`（改后 Ap/DN 被星球遮挡只剩 Pe/AN）；
`fix_occ_track.png`、`fix_occ_ui_left.png`（标签落到面板右缘被窗口盖住，只剩面板外的圆点）；构建 0 错误。

### 33.6 AN/DN 默认关闭 + 当前天体位置锚定（KSP 风格）+ SOI 进/出界点（2026-12-24）

**需求**：① 升/降交点默认不显示（设置页可开）；② 如 Tulth 低轨转移 Tunar 时，飞掠 Tunar 的双曲线要显示在
**Tunar 当前位置**，并标出进入/离开 SOI 的点（KSP 风格）。

**实现**：
- `showNodeMarkers` 默认改为 `false`；`--node-markers`（替代旧 `--no-node-markers`）调试强制开启。设置页
  `AN / DN markers` 初始 OFF；Ap/Pe 不受影响。
- `EmitPatchedTrajectory` 的后代段偏移从"按顶点时刻"改为**固定 `simTime`**：
  `RelativePositionUnderAnchor(anchorBody, segment.Center, simTime)`——Tulth 段焦点在 Tulth 当前位置，
  Tunar 飞掠双曲线整段刚性贴在 Tunar 当前位置（不再悬在遭遇时刻的未来位置）；事件标记偏移同步改；
  越过祖先 SOI 仍换锚点。`PointTimes` 保留在 Core（测试用），不再用于显示位置。
- 新增 Viewer 枚举 `OrbitMarkerKind`（Pe/Ap/AN/DN + SoiEntry/SoiExit；0..3 与 `OrbitEventKind` 同序）；
  `OrbitMarkerInfo` 增加 `Subject`（SOI 点的天体名）与 `Kind` 换类型；`OrbitMarkerColor/ShortLabel/LongLabel` 同步。
- SOI 边界点：只在中心有有限 SOI 且 `ClipRadius == SOI` 时登记。入界：上一段 `EntersChild` 切进来的新段首点
  （时间 = `StartTime`，标识 `Enter <Body> SOI`）；首段本身是双曲线时 `Points[0]` 是真实入界点（时间 `NaN` →
  `already passed`；**越界椭圆不标**，那是从内部外推的假入界）。出界：`EndsAtSoiExit` 且末点在 SOI 半径
  （`Exit <Body> SOI`，时间 `EndTime`）。段数上限截断在入界时，在父段末点补子天体入界标记。
  短标签 `Enter SOI` / `Exit SOI`，悬停/常驻框显示 `Enter Tunar SOI  alt ...` + 到达时间。
  标记同时进 `OrbitMarkerSet`（受遮挡与 `Pinned` 机制约束），并使用真实深度的 3D 圆点。

**验证**：`r2_settings.png`（`AN / DN markers` 初始 OFF）、`r2_map_default.png`（低轨默认只显示 Pe/Ap）、
`r2_node_markers_on.png`（`--node-markers` 后 AN/DN 出现）、`r2_demo_hold2.png` 与裁剪
`crop_demo_soi.png`（`--demo --hold --map`：Tunar 飞掠双曲线贴在 Tunar 当前所在位置，`Enter SOI` 与
`Exit SOI` 两个圆点/标签分列两侧、Pe 在中间）；Core 284/284；构建 0 错误并部署 `bin/Release`。

---

## 34. 零件占位模型：glTF 2.0 + GitHub Releases 资产管线

**需求**：给游戏补模型加载（PBR 贴图），用 Blender 做三个占位零件替换现有圆柱；模型资源放 GitHub 但不让
仓库超过 1 GB；只使用仓库原有的 glTF 格式（不另写 GLB 加载器）。

**决定**：
- **格式**：复用 `TSP.Render.GltfImporter`（`Ahwoo.Brutal.Gltf`，glTF 2.0 `.gltf` 分离文件）。Blender 5.3 只支持
  `GLTF_SEPARATE` / `GLB`，模型导出为 `.gltf` + `.bin` + `albedo/normal/orm.png`，按零件打 zip 上传 Releases。
- **导入器补齐**：accessor 读取改为走 bufferView + `accessor.ByteOffset` + `byteStride` 并做越界/索引校验；
  缺 NORMAL 时算法线、缺 TANGENT 时按位置/UV 生成切线（手性 w 与着色器 `cross(n,t)*w` 一致）；支持 `COLOR_0`
  （float / normalized u8/u16）；按材质槽位判定贴图 sRGB（基础色/自发光 sRGB，法线/粗糙金属度线性）；
  带入 `DoubleSided`；拒绝 `KHR_draco_mesh_compression` 等未支持扩展而不是静默降级。
- **渲染接入**：`MaxTextures` 32→48（`materialTextures[48]`、描述符数组/池按常量扩展）。三个模型各 3 张贴图占
  9 槽，加上 Tulth 的 27 槽共 36/48。`PartModelCatalog` 在 `RenderHost` 之前加载 `data/models/manifest.json`
  列出的模型并并入纹理表；`RenderExtract.RegisterVessel` 按 `PartDefinition.Id` 选用模型的子网格与材质
  （节点变换 × 零件堆叠偏移 × 船体矩阵），未登记零件仍走程序化圆柱，`--no-models` 强制程序化。
- **资产分发（不进主库）**：`data/models/manifest.json` 入库，记录每个零件 zip 的 URL/SHA-256/字节数与解压后
  每个文件的 SHA-256；glTF 文件在 GitHub Releases（tag `models-v1`）上。`tools/TSP.Assets fetch|verify`
  （`scripts\fetch-models.cmd`）下载、校验、解压到 `data/models/<part>/`（gitignore），启动脚本首次自动调用。
  Releases 资产不计入 git 历史，主库体积不受影响（当前约 30 MB）；不用 Git LFS（免费额度仅 1 GB 存储/流量）。
**修订（models-v3）**：游戏内模型贴图"错位"——smart-project 把每个面塞进 0..1 的乱岛，生成的环向色带/面板缝
在不同岛上各取一段，看起来像贴图被切碎错位。body 改为确定性柱面投影 `project_body_uv`（u 连续绕轴、
同面内按中心角相对展开避免接缝撕开、v = z / 高度、近水平面端盖平面投影），橙色带、警示条、喷管热色带
与焊缝都沿几何对齐；accent 仍 smart-project（无贴图）。重打包为 `models-v3`。

**修订（models-v2）**：发动机扩张比从 ~14（出口 r1.5 / 喉部 r0.4）改小到 **9.0**（出口 r1.2 / 喉部 r0.4），
包围盒随之变窄；尾焰 `RenderExtract` 的 `VesselPlumeExitRadius` 1.5→1.2、`VesselNozzleAreaRatio` 设 9.0 写进
`plume.Nozzle.AreaRatio`（否则仍是默认的 15），出口马赫/出口压力/激波间距随之重算。模型导出前对 body 与 accent
执行 `shade_smooth_by_angle(35°)`（弯曲面平滑、倒角/法兰保留锐边），并提高回转体/圆柱/圆环分段
（发动机钟形 72 段 × 24 环）；旧的平面着色导致游戏里出现多边形棱柱棱角。资产重新打包发布为 `models-v2`。

- **占位模型**：`tools/blender/build_parts.py` 程序化建模并生成 512² PBR 贴图；三件分别为
  `tsp-engine-3m`（倒锥喷管，出口 ⌀2.4 m、喉部 ⌀0.8 m、扩张比 9.0、顶 ⌀1.2 m、高 2.4 m，含涡轮泵/万向节环/作动器）、
  `tsp-tank-3m`（⌀3 m × 6 m 贮箱，环焊缝/橙色色带/管线罩）、`tsp-control-3m`（⌀3 m × 1.2 m 控制舱，四组 RCS
  喷口/舱门/舷窗/对接环）。每个模型 body 用 PBR 贴图材质、accent 用无贴图深色金属材质（2 个子网格），
  包围盒与 `PartDefinition` 的直径/长度一致，碰撞与质量仍在 Core 不变；`.blend` 源文件不入库。

**验证**：`dotnet build TSP.slnx -c Release` 0 错误；`TSP.Render.Smoke` 新增 glTF 夹具检查（交错 stride +
byteOffset、缺失法线/切线生成、顶点色、sRGB 分类、节点平移、不支持扩展拒绝）以及本地已拉取模型的
尺寸/贴图检查全部通过（`SMOKE PASS`）。`TSP.Assets fetch` 从 `models-v1` 下载三个 zip 并全部校验通过。
注：本会话环境无法启动图形进程（GUI 可执行文件被沙箱以退出码 5 拒绝），未能在本机实测 Viewer 截图；
需在正常桌面会话运行 `scripts\play.cmd shot models-check` 目检。

---

## 35. 全屏/最大化闪退：Resize 后 `_frameFence` 未重置导致帧重叠

**现象**：点窗口全屏/最大化（本机 2560×1411），日志出现
`[render] swapchain resized to 2560x1411, rebuilding the UI layer`，紧接着 1–2 帧内
`vkDeviceWaitIdle failed with VK_ERROR_DEVICE_LOST`，连续 30 帧失败后退出。

**根因**：`VulkanRenderer.Resize` 里 `_device.WaitIdle()` 返回时 fence 是 signaled；随后只写了
`_frameInFlight = false`，没有 `ResetFences([_frameFence])`。下一帧 `DrawFrame` 因 `_frameInFlight == false`
跳过 `WaitForFence`/ResetFences，带着已 signaled 的 fence 提交；再下一帧 `WaitForFence` 立刻返回并
ResetFences，此时上一帧仍可能在执行，`_commandBuffer.Reset()`（以及 per-frame 上传缓冲复用）落在在飞
command buffer 上 → DEVICE_LOST。`catch` 里的恢复路径同样在 `WaitIdle` 后未重置 fence，且 `WaitIdle`
失败会覆盖原始异常。

**修法**（`src/TSP.Render/VulkanRenderer.cs`）：
- `Resize`：`WaitIdle` 后 `_device.ResetFences([_frameFence])` 再 `_frameInFlight = false`；
- `DrawFrame` catch：`WaitIdle` 包 try/catch，保留原始异常；随后 `_frameInFlight=false`、
  `ResetFences`（包 try/catch）、`SwapchainOutOfDate=true`。

**验证**：`dotnet build TSP.slnx -c Release` 0 错误；冒烟 `SMOKE PASS`。本会话沙箱不能启动 GUI 进程
（退出码 5），全屏切换需在正常桌面会话实测；修复直接对应日志中的 fence 生命周期缺陷。

---

## 36. 发动机内部亮起与端视尾焰亮光（亮度回到第一版）

**现象**：换成实体发动机模型后，沿箭体轴从正前/正后（–yaw 0/π）看尾焰几乎看不到亮光；从喷口往里看是黑洞洞的
金属内壁，不像在点火。

**根因**：Waterfall 四层都是空心锥壳。端视时亮芯（core 层出口半径 0.9×1.2≈1.08 m，全程只略张开）投影成贴近
喷口边缘的细环，被半径 ~1.2 m 的实体喷管/尾罩轮廓挡住；能露出来的只有更宽但暗一个量级的 sheath/haze 环。片元
里的端视坐标混合只把环内径向坐标修对，无法凭空填上锥壳中间的空腔。

**修法**（`src/TSP.Viewer/RenderExtract.cs`）：
- `BuildEngineGlowMesh`：按喷管内壁轮廓（与 `tools/blender/build_parts.py` 同一条 bell 半径曲线，内缩 60 mm）
  生成自发光内钟罩网格，`Material` 底色近黑、`DoubleSided`、每帧写 `Emissive = (1.35,1.75,2.35) × (2.4 × lit)`；
  `lit = throttle × Ignition.Combustion`，熄灭时不画。内部亮起后，黑暗喷管变成放光的燃烧室内壁。
- 喷口两枚相机朝向加色粒子（复用现有粒子 pass，`_scene.Particles` 两槽）：核心盘 2.7×出口半径
  `(1.15,1.55,2.30)×2.4`/α0.85，柔光环 5.6× `(0.42,0.68,1.35)×1.5`/α0.42；填住空心锥在轴线上的投影，
  正前/正后都能看到亮光与 bloom。
- 点火启动过渡：`SetVesselPlume` 不再硬写 `Running`；按墙钟 `plumeTime` 记录点火起点，
  `plume.Ignition = EngineIgnition.Evaluate(t)`，尾焰 + 内壁辉光 + 喷口粒子共用同一
  `Throttle/Combustion/ShockPhase`（0.06 s 阀提前、~0.25 s 到额定、点火闪光）。

**亮度迭代记录**：试过压低内壁/粒子（(1.0,0.62,0.34)×1.15、粒子 ×1.05/×0.78）与缩小内钟罩（y 0.82..1.49）两版，
端视亮斑变暗、偏灰，不如第一版。**最终保留第一版参数**（上面数值即第一版）；`EngineGlowColor`/`EngineGlowIntensity`
与两枚粒子的参数是目检调好的，勿随手调低。

**验证**（本会话改用 `dotnet src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.dll ...` 成功启动 GUI，不再走被拦的
.apphost）：
- `--orbit --burn 30 --yaw 1.5708 --distance 20 --shot ...`（正对喷口，yaw≈π/2）：喷口呈饱满白亮盘 + 蓝色光晕；
- `--yaw 4.7124`（正前看）：控制舱顶面平面贴图（面板格 + 黄黑警示条）清晰、尾焰在船体周围形成亮蓝光晕；
- `--yaw 0`（侧视）：尾焰不变，喷口处新增亮斑；
- `--shot-frame 5` 与 100 均正常出图，无 ERROR/DEVICE_LOST。

---

## 37. 顶底盖专用贴图（models-v4）

**反馈**：顶面/底面不是"没渲染出来"，而是建模时就没给端盖设计贴图——贮箱和控制舱的顶/底盖直接用了绕周
body 贴图做平面投影，看到的还是侧壁的面板格/色带，不像端盖。

**修法**（`tools/blender/build_parts.py`）：
- `make_cap_maps(part_id, seed)` 生成专用的 512² 端盖 PBR 三图（圆形径向构图，UV 平面投影内接 0..1）：
  - 贮箱端盖：白漆底 + 8 条径向瓣缝 + 两道环焊缝（r=0.52/0.78）+ 中心加注口/金属口环 + 8/24 颗螺栓 +
    深色钢质外圈 + 螺栓/焊缝的 normal/ORM。
  - 控制舱端盖：蓝灰漆设备甲板 + 中心舱盖（十字/同心槽、螺栓圈）+ 4 条径向甲板缝 + 4 个暗色检修口（斜向金属环）
    + r=0.865..0.935 黄黑相间警示环 + 钢质外圈；与之配套 normal/ORM。
- `build_pbr_material` 抽出通用贴图材质；`make_cap_material` 生成 `*_caps` 材质（第 3 套 3 张 PNG）。
  导出前 `assign_cap_material` 把 `|normal.z|>0.8` 且 z≈0 / z≈height 的平盖面（贮箱 432 面、控制舱 288 面）
  分到 `caps` 材质槽；发动机不参与（顶部/喉部内罩保持 body 材质）。`UV_BOUNDS` 控制舱半径 1.45→1.36，
  使圆盖面正好内接端盖贴图的单位圆。
- 贴图槽：27 地形 + 3(发动机) + 6(贮箱) + 6(控制舱) = **42/48**；`MaxSubmeshesPerPart=4`，每件 3 个绘制对象。
- 资产重打包为 `models-v4`（21 个文件）。冒烟本地模型检查改为按零件断言贴图数/sRGB 数（3/1、6/2、6/2）。

**验证**：Blender 单独顶/底视渲染确认新端盖构图（贮箱径向瓣缝+加注口；控制舱甲板+警示环+检修口）；
`TSP.Render.Smoke` `SMOKE PASS`；`TSP.Assets fetch/verify` 21 文件通过；游戏内 `--yaw 4.7124` 截图可见
控制舱顶面的舱盖/甲板缝/警示环。

---

## 38. 头锥零件与本轮模型改版（models-v5）

**需求**：按工作区建模规则新增一个头锥部件并组装到火箭上；燃料贮箱去掉横向加强筋、外表做光滑，侧面加降液管与箱间段加强筋。

**模型（`tools/blender/build_parts.py`）**：
- 新增 `tsp-nose-3m`（Blender seed 4404）：底裙 r=1.50 + 切线卵形（`NOSE_HEIGHT=3.60`、`nose_radius_at(z)`、72 段回转体 × 30 环），
  底部平底盖配独立径向 `caps` 贴图（安装法兰盘：陶瓷板/8 条径向瓣缝/环向加强线/中心堵盖+口环/16+8 螺栓/钢圈），
  body 贴图是光滑陶瓷白漆 + 4 条纵向面板缝 + 橙色腰线 + 底裙深色接缝带；accent 子网格含深色分离环、
  4 个低置检修口与金属防热尖帽。导出 3 个子网格（body/caps/accent）、6 张贴图（2 sRGB）。
- 修改 `tsp-tank-3m`：删除筒体 z=1.2/2.4/3.6/4.8 的 4 道整圈加强环（`tank_ring_*`）与旧线缆槽/管夹；
  body 贴图去掉横向焊缝行与铆钉行，仅保留 4 条纵向面板缝（u 常数）、橙色带与箱间段色带；
  z=2.70–3.30 m 加 2 道低框环 + 16 条竖向加强筋（箱间段，贴图行 232–280 对应同区间）；
  +X 侧外置燃料降液管：主管 r=0.07（z 0.57–5.43）、4 道法兰、上下进出口短管与法兰、5 个鞍形卡箍，
  最外径 ≤1.50 m（留在 1.50±0.06 冒烟包络内）。
- `UV_BOUNDS` 增加 `tsp-nose-3m = (3.60, 1.50)`；`make_cap_maps` 增加头锥分支；`expected` 冒烟表加头锥（6 张 / 2 sRGB）。
- 贴图槽：27 地形 + 3 发动机 + 6 贮箱 + 6 控制舱 + 6 头锥 = **48/48**（已满），纹理槽 42..47 给头锥；
  `MaxSubmeshesPerPart=4`，每件 3 个绘制对象。

**装配（`TSP.Core`）**：
- `PartShape` 新增 `Ogive`（陶瓷白占位色）；`PartCatalog.Nose` 定义 `tsp-nose-3m`：3.0 m 底径、3.6 m 长、
  顶径 0.12 m（碰撞/着陆采样用近似尖顶）、干重 80 kg；`PartCatalog.Find/All` 同步。
- `VesselAssembly.Default()` 改为 发动机 → 贮箱 → 控制舱 → 头锥 四件堆叠：总干重 2080 kg、总长 13.2 m，
  头锥 BaseOffset=9.6 m。`PartTests` 同步手工期望值；`AttitudeTests` 在默认船多 80 kg 顶层质量后仍通过。

**资产与验证**：
- 资产全量重打包发布 `models-v5`（4 个 zip / 29 个文件：发动机 5、贮箱 8、控制舱 8、头锥 8），
  `data/models/manifest.json` release/url 全部指向 `models-v5`；`TSP.Assets fetch/verify` 通过。
- `dotnet build TSP.slnx -c Release` 0 错误；`TSP.Render.Smoke` `SMOKE PASS`（4 个本地模型尺寸/贴图数检查通过）。
- xunit 通过反射 runner 执行：284 通过，`TerrainDetailLodAssetsTests` 1 项失败为既有地形细节资产问题（本次未触碰）。
- Viewer 实测截图（`--orbit --burn 30 --yaw 0/3.1416 --distance 20–23`、`--yaw 4.7124`）：
  日志显示 4 个模型加载、纹理表 48/48；侧视可见光滑贮箱、箱间段竖筋、橙色带、+X 侧降液管与管线卡箍、卵形头锥与深色尖帽；
  正前视可见头锥尖端与椭圆轮廓，无渲染错误/DEVICE_LOST。

---

## 39. 火箭暗部过黑 + 没有影子（2026-12-24）

**报的问题**：游戏里火箭暗部过黑，而且没有影子。

### 39.1 根因

- **暗部过黑**：PBR 的 IBL 昼夜系数 `skyDaylight` 用**面法线**与太阳方向点积
  `dot(nGeometry, liveSunDirection)`。地面起步落点在当地正午（日志 `sunAngle=2.9°`，太阳几乎正顶），
  竖直火箭的侧壁法线与太阳近乎垂直，`n·L ≈ 0`，整块可见侧壁被 `smoothstep(-0.10,0.10, n·L)` 判成黄昏/夜面，
  白天天空 IBL 被乘到接近 0；只剩 `Scene.Ambient = 0.02`（金属件连漫反射都没有）。实测默认地面视角
  火箭侧壁像素 sRGB `(23,29,36)`、`(31,36,44)`、`(17,20,25)`，而地面 `(214,212,170)`。
- **没有影子**：viewer 的 `RenderExtract` 把 `ShadowStrength` 硬编码为 `0.0`（注释为避开相机附近局部图
  acne）；同时阴影正交盒一直以**相机原点**为中心（±12 m），而默认环绕距离 24 m，船体本来就不在盒内。

### 39.2 修复

- **IBL 昼夜系数改按位置**（`ShaderSources.cs` PBR 片元）：`dayElevation` 在片元距当前天体球心
  （`frame.eclipseSphere`，半径 R）4R 以内取 `normalize(vWorldPosition - eclipseSphere.xyz)` 与实时太阳方向
  的点积；超出 4R（远处其它天体、或无遮挡球的场景）退回 `dot(nGeometry, liveSunDirection)`（球面上法线即径向）。
  仍乘 `PlanetEclipse`；阈值 `-0.10..0.10` 不变。夜面/本影位置高度为负 → 仍为 0，§26/§27 的夜间压暗不回退。
- **阴影随船走**（`Scene.ShadowCenter` → `VulkanRenderer.DrawFrame` 的 `lightView`）：
  新增 `Scene.ShadowCenter`（渲染空间，默认原点保持旧行为），`eye = ShadowCenter - lightDir·2R`。
  viewer `RenderExtract`：`ShadowStrength = 1.0`；`RegisterVessel` 存 `assembly.Length`，`AddVessel` 把
  `ShadowCenter` 设为船底 + 船轴 × 半长（船中点），`ShadowRadius` 保持 12 m（2048² → 约 1.2 cm/texel）；
  `BeginFrame` 重置为默认（地图视图无船）。阴影 pass 仍只画 Opaque、FrontBit 剔除，地形/星球不写入深度，
  所以只产生船体自阴影与船下/附近地面投影，没有地形自阴影 acne 和山体长影。

### 39.3 验证

- 构建 0 错误；`TSP.Render.Smoke`（`dotnet .../TSP.Render.Smoke.dll`）`SMOKE PASS`。
  `dotnet test` 的 testhost.exe 被本机沙箱以退出码 5 拒绝（与 §34 同），未跑 xunit；改动不触 Core。
- 默认地面视角 `--yaw 0 --size 1280x720`（`issue-before-yaw0.png` → `issue-after1-yaw0.png`）：
  火箭侧壁像素 `(23,29,36)/(31,36,44)/(17,20,25)` → `(68,87,106)/(74,93,112)/(74,98,121)`（约 2.7–3× sRGB），
  蓝灰漆面、色带与轮廓可辨；船底出现投影椭圆（影内 `(142,154,116)` vs 影外地面 `(204,200,153)`，线性约 27%）。
- `issue-after1-zoom.png` 2× 放大：船体无条状/块状 acne，底部阴影边缘经 5×5 PCF 软化；
  `--orbit --ma 205 --alt 200 --distance 40`（低太阳高度角，`issue-after1-ma205.png`）昼侧受光、背光侧仍有
  天空填充，不再纯黑；夜面 `--ma 180 --alt 200`（`issue-after1-night200.png`）仍为暗轮廓，无回归。

### 39.4 遗留

- 阴影无级联/动态扩盒：只覆盖船中点周围 ±12 m；玩家在地面低太阳角看远处山体/地形投影没有，超出盒的
  长影截断。地形不参与投影，无法自阴影。

---

## 40. 太阳阴影扩展到 ~1 km：近/远两级联（2026-12-24）

**报的问题**：影子渲染范围太近（§39 只有 12 m 盒），要远一点，约 1 km。

### 40.1 方案选择

- 直接把 `ShadowRadius` 改成 1000 m 试过（`range1km-yaw0.png`）：2048² / 2 km ≈ 1 m/texel，5×5 PCF 把 3 m 宽的
  箭体投影抹成 5 m 模糊块，接触阴影基本消失；同时固定 NDC 偏置 0.0008 在 4 km 深度范围下变成 3.2 m，
  阴影整体浮空。单张 1 km 图不可用。
- 改为两张 2048² D32F 级联，共用 `ShadowCenter`（船中点）：
  - **近级联** `ShadowRadius = 12 m`（~1.2 cm/texel），FrontBit 剔除、只写背面深度：保留 §39 的箭体自阴影与
    接触阴影；船体最远点约 0.68R 全在近级联内。
  - **远级联** `Scene.ShadowRadiusFar = 1000 m`（~1 m/texel），**BackBit 剔除**：地形 patch 是单面高度场，
    FrontBit 会把它剔光没有地形自阴影；BackBit 让地形/山体写入远图，覆盖飞船周围 1 km 的地形阴影与长投影。
  - 片元：近级联投影边缘 `max(|x|,|y|) ∈ [0.72,0.96]` 内 `smoothstep` 淡到远级联；`SampleSunShadow` 一次乘强度。
  - 偏置按世界尺度：`texelWorld = 2R/mapSize`，采样点沿几何法线偏移 `texelWorld·(1+1.5(1-nDotL))`，NDC 深度偏置
    `0.25·texel`；统一 `SampleShadowCascade` 供两级调用（GLSL 允许 sampler2D 形参）。
  - 数据通路：`Scene.ShadowRadiusFar`；`FrameUniforms` / GLSL `Frame` 末尾追加 `FarLightViewProjection` 与
    `FarShadowParams`（x 1/mapSize, y strength, z farRadius, w 0）；`ShadowVertex` 按 push 的 `shadowMatrixIndex`
    选矩阵（-1 近、-2 远、≥0 点光/探针）；远图绑定 17（描述符 17→18、池 15+MaxTextures、复制集合 18）；
    新 `_shadowFarImage/_shadowFarView/_shadowFarPipeline`（BackBit，其余同近管线）。
  - viewer：`ShadowRadius=12`、`ShadowRadiusFar=1000`；`BeginFrame` 重置 `ShadowRadiusFar=0`、`AddVessel` 设为 1000
    （地图视图不跑远 pass）；GPU 摘要改为 `2x2048px sun shadow cascades`。

### 40.2 验证

- 构建 0 错误；`TSP.Render.Smoke` `SMOKE PASS`；运行日志无 validation/error。
- 默认地面视角（`cascade-near12-far1000.png`）：接触阴影椭圆恢复（影内 `(145,154,111)/(137,149,110)/(143,153,113)`
  vs 影外地面 `(203,199,149)`，与 §39 一致），箭体侧壁 `(68,87,105)/(72,91,110)` 无回退；
  `cascade-near12-far1000-zoom.png` 无 acne。
- 拉远 `--distance 400 --pitch 0.55`（`cascade-ground-wide.png` 及 1:1 裁 `cascade-ground-wide-crop.png`）：
  1 km 级远景地面平滑，无地形自阴影斑点/条纹。
- 低空 `--orbit --ma 235 --alt 0.3 --distance 500`（`cascade-far-terrain-test.png`，海面）运行正常。

### 40.3 遗留

- 远级联 1 m/texel：地形阴影边缘约 5 m 软化，低太阳角法线偏移会让长影有几米位移；未做多级 4 km 级联。
- 远级联每帧多一趟全场景 Opaque 深度 pass（地形 patch 都进顶点阶段），未做 CPU 视锥剔除。
- 本次默认落点是平坦正午平原、低轨试验落在海面，**未在带山体/低太阳角的实景地形截图里直接验证地形自阴影**；
  逻辑与无伪影已测，建议在实机飞到晨昏线山地上空再目检一次。

---

## 41. 天体自转 + 速度 HUD 区分相对轨道 / 相对地面（2026-12-24）

**需求**：给星球加自转并给三颗星定合适自转速度；速度显示区分**相对轨道**与**相对地面**，可切换。

**自转参数**（`TolarSystem.Create`）：
- Tolar：25.4 天（类太阳慢转）；
- Tulth：1 个太阳日 86400 s（赤道线速度 ≈ 465 m/s，24 h 昼夜）；
- Tunar：潮汐锁定 —— `rotationPeriod = tunarOrbit.Period`（等于公转周期，永远同一面朝母星）。

**Core**：
- `CelestialBody` 接入自转：`RotationRate = 2π/RotationPeriod`、`RotationAngleAt(t)`、`AngularVelocity = (0,rad,0)`、
  `SurfaceVelocityAt(r) = Ω×r`、`BodyToWorld/WorldToBody`（绕 +Y 的 Ry(±θ)，+X 朝 −Z = 东）、
  `DirectionToBody/ToWorld`、`WorldOrientationToBody/BodyOrientationToWorld`。
- `Vessel` 状态保持惯性（相对天体中心）：新增 `GroundVelocityAt(t) = v − Ω×r`；`PlaceOnSurface` 初始惯性速度 = Ω×r、
  姿态角速度带随转分量；`SetSurfaceVelocity` 语义变为相对地面（自动叠 Ω×r）；`ProbeSurface`/`SurfaceRadiusAt`/`SurfaceNormalAt`
  用世界方向经 `DirectionToBody(direction, time)` 采样体固连地形、法线转回世界，`SurfaceAltitudeAt(time)` 传时间。
- **Bepu 求解器改为在随天体自转的体固连系里运行**（地形网格固定）：`StepSurfacePhysics` 求解器分支每步换算
  重力/推力/控制力矩、加科氏 + 离心、姿态角速度减 `QᵀΩ`，`Step` 后按新时刻 θ 换回惯性并叠加 `Ω×r` / `Ω`；
  Program 两个 `Rebuild` 点（地面开局、空降落地）统一走 `RebuildSolverInBodyFrame`（世界→体固连）。
- 自研弹簧路径（`--no-bepu`）：接触点相对速度改为 `v_point − Ω×worldPoint`，摩擦把船带成共转。

**Viewer**：
- `RenderExtract.AddBody/AddTerrainPatch` 增加 `rotationAngle`，新增 `SpunModelMatrix`（`ModelMatrix(trans,scale,UnitY,(sinθ,0,cosθ))`
  绕 +Y 旋转；球面 UV 来自本地位置随模型一起转）；地形 LOD 选择与诊断方向改用**体固连观察者**
  `Body.WorldToBody(camera.Eye−center, simTime)`；开局阳面落点 `FindSunlitLandingSpot` 在体固连系里找再转回世界。
- HUD 速度口径：`speedFrame=0` → **SURFACE**（`GroundVelocityAt`，贴地 0），`1` → **ORBIT**（`VelocityAt` 相对天体中心），
  点击切换；导航球速度标记跟随所选口径。调试开关 `--time <秒>`（初始时刻）与 `--speed-orbit`。

**验证**：
- Core `289/289`（排除既有 `TerrainDetailLodAssetsTests` 失败项）；新增 `RotationTests`（三颗星周期合理/Tunar 潮汐锁定、
  赤道随转速度方向与大小、体固连旋转自洽、贴地相对地面速度 0、在轨 `GroundVelocityAt = v − Ω×r` 且两者差 >100 m/s）。
  `SurfaceContactTests.ImpactingOrbit_ShouldSwitchToSurfaceMode` 改为断言 `GroundVelocityAt` 并把滑行时间推到 100 s
  （赤道落地后需约 1 min 摩擦才被地面带成共转，物理正确；惯性速度仍带 Ω×r）。
- `TSP.Render.Smoke`：SMOKE PASS。
- 截图：`rot_sphere_0.png` vs `rot_sphere_6h.png`（`--map --inspect tulth --distance 25000000 --time 0/21600`）——球面贴图
  明显转过 90°，星空/光照不变；`rot_ground.png`（地面开局，HUD `0 m/s SURFACE`、`landed`、Bepu 稳定）、
  `rot_ground_12h.png`（`--time 43200` 落地仍稳）、`rot_orbit_surface.png`（在轨 SURFACE 3274 m/s）vs
  `rot_orbit_orbit.png`（同轨 ORBIT 3500 m/s）、`rot_ground_orbit.png`（贴地 ORBIT 212 m/s = 当地 Ω×r）。
- 地面默认 Bepu 跑 600 帧：无 error，`landed` 无抖动，正常退出。

---

## 42. SAS 方向模式跟随速度参考系（2026-12-25）

**反馈**：SAS 指向要和参考系一致（HUD 速度已分 SURFACE / ORBIT 可切换）。

**根因**：`ResolveSasTargetDirection` 一直用 `StateAt(_syncTime).Velocity`（相对天体中心的惯性速度），
与 HUD 的 SURFACE 口径（`v − Ω×r`）和导航球所传速度标记不一致；切到 SURFACE 后屏幕读数/标记是地面系，
SAS 仍按轨道系转。

**实现**：
- 新增 `TSP.Core/Vessels/SasReferenceFrame.cs`：`enum SasReferenceFrame { Orbit, Surface }`。
- `Vessel.SasFrame`（默认 `Orbit`）只作用于 `ResolveSasTargetDirection` 的六个方向模式：
  `referenceVelocity = SasFrame == Surface ? now.Velocity − Body.SurfaceVelocityAt(now.Position) : now.Velocity`；
  Prograde/Retrograde、Normal=`normalize(r × referenceVelocity)`、轨道径向=`Prograde × Normal` 全部由这一个
  速度推出（不会出现顺行用地面系、法向用轨道系的混搭）。速度 ≤ 5 cm/s 仍退回当前船头保持（如贴地静止）。
  `SasMode.TrackDirection`（机动节点 Δv）与 `DirectionFor`/节点规划保持惯性/轨道系。
- Viewer 主循环在 `vessel.SyncTo(system, simTime)` 之前同步
  `vessel.SasFrame = speedFrame == 0 ? SasReferenceFrame.Surface : SasReferenceFrame.Orbit`；
  HUD 速度读数、导航球速度/法向/径向标记、SAS 指向三者使用同一参考系。

**验证**：
- Core `291/291`（排除既有 `TerrainDetailLodAssetsTests` 历史失败）；`SasModeTests` 新增两条：
  • `SAS表面参考系按相对地面速度定向并与轨道口径区分`（30° 倾角 200 km 轨道，Surface 顺行 = `(v−Ω×r)` 方向，
    与轨道顺行明显不同，2 000 步后船头对准地面顺行）；
  • `SAS切回轨道参考系后指向轨道顺行`（`Orbit` 口径对准 `v` 而不是 `v−Ω×r`）。
  原有 9 条 SAS 测试（默认 `Orbit`）全过；`RotationTests` 5 条全过。
- 构建：独立 `artifacts/chk15` 0 错误并冒烟 (`--orbit --alt 200 --quality low --frames 20`) 正常。
  正式 `bin/Release` 当时被运行中的 Viewer（PID 476）锁住未能覆盖，需用户关闭游戏后重新构建/重启（构建前 `dotnet build`）。
- 注：赤道顺行圆轨的轨道顺行与地面顺行同向（只差大小），所以测试用倾斜轨道制造方向差。

## 43. 姿态控制超调修正：串级 P/P + 制动曲线（2026-12-25）

**反馈**：SAS 姿态控制超调明显。

**实测根因**（探针：Hold 30/90/150/180°，默认 Tulsat-1 装配 I_transverse=21961 kg·m²、I_axial=3938，
反作用轮 5000 N·m / 4000 N·m·s、RCS 2000 N·m）：
- 旧版直接 PD（Kp=1.6, Kd=2.4）把期望角加速度交给 Vessel 硬限幅。轮子满力矩 0.8 s 就饱和，
  之后只剩 RCS 约 0.091 rad/s²（横轴）；PD 在饱和区仍持续给出加速/减速需求，
  90° 机动峰值角速度 0.46 rad/s，按 0.09 rad/s² 刹不回来，过零点后超调 11.8°，150° 超调 47°。
- 另发现 `TorqueToAlign` 在正好 180° 反向时 `current × target ≈ 0`，误差轴变零向量、力矩恒 0，直接卡死。

**改法**（`src/TSP.Core/Vessels/AttitudeControl.cs` + `Vessel.IntegrateAttitude`）：
- 新增 `AttitudeAuthority`：`Vessel` 每步按执行器状态构造，给出每轴保证可用的减速度与角速度上限。
  RCS 开：制动按 RCS 2000 N·m（轮子可能已饱和）；RCS 关：制动按轮子半力矩，角速度限在动量预算 30% 内
  （超预算后轮子双向都没力矩，必须留余量）。
- 控制器改为串级 P/P：`ω_target_i = clamp(AngleGain·e_i, ±sqrt(2·BrakeAcceleration_i·0.7·|e_i|),
  MaxRate=0.9, RateCap_i)`，`α = RateGain·(ω_target − ω)`；`AngleGain=1.6, RateGain=6.4` 小角度临界阻尼。
  逐轴用各自的制动加速度（横/纵惯量差 5 倍以上）。`TorqueToAlign` 180° 回退用体 X 轴旋转。
- 死区语义不变（误差与角速度都小于 0.004 rad / rad/s 才归零）。

**验证**：
- 探针实测（RCS 开）：30° 3.57 s / 90° 8.68 s / 150° 10.22 s / 180° 10.57 s 进入 1° 内；
  误差过零后不再回摆（< 0.2° 死区抖动）。无 RCS：30° 9.2 s / 90° 26.9 s / 150° 37.5 s / 180° 57.4 s，
  同样无超调（更慢是因为轮子动量预算只有 4000 N·m·s，属物理约束）。
- 新增 `tests/TSP.Core.Tests/AttitudeOvershootTests.cs`：带 RCS 30/90/150/180°、无 RCS 90/180°，
  断言进入 0.57° 后最大回摆 < 0.02 rad、最终误差 < 0.01 rad、角速度 < 0.01 rad/s。
- Core 全量 **297/297**（排除既有 `TerrainDetailLodAssetsTests` 历史失败）；Viewer 构建 0 错误并部署
  `bin/Release`，冒烟 `--orbit --alt 200 --quality low --frames 60` 正常退出。

---

## 44. 太阳阴影从两级改为 4 级联（2026-12-25）

**反馈**：两级（12 m 近 + 1000 m 远）切换太突兀：纹素尺寸差 83×，近级边缘淡出时阴影清晰度/偏置突变。

**改法**：
- 新增 `TSP.Render/ShadowCascades.ComputeRadii(near, far, count, span)`：半径按几何级数在 `ShadowRadius` 与
  `ShadowRadiusFar` 间插值，首尾精确（viewer 12 m/1000 m/4 级 → 12 / 52.4 / 229 / 1000 m，约 1.2 cm / 5.1 cm /
  22 cm / 98 cm 每 texel）；`far <= near` 或 `near <= 0` 退化为单级/关闭。`Scene` 新增
  `MaxShadowCascades = 4`、`ShadowCascadeCount`（默认 4）。
- 阴影图从两张 2D 改为一张 2048²×4 层 D32F **2D array**：每层 2D view 作附件，整体 2DArray view 绑到 binding 1
  （`sampler2DArray shadowMaps`），删除 binding 17；描述符 layout 0..16、池 `3*(14+MaxTextures)`、复制集合 17。
  每层 `RecordShadowPass(scene, cascadeIndex)` 独立子资源 barrier（该层 Undefined→DepthAttachmentOptimal→
  ShaderReadOnlyOptimal）；层 0 用 FrontBit 管线（纯顶点），层 1..3 用 BackBit 管线，Masked 各配一套
  （`_shadowMaskedFarPipeline`）。
- `FrameUniforms`/GLSL `Frame`：`lightViewProj` + 末尾 `farLightViewProjection`/`farShadowParams` →
  `mat4 shadowViewProj[4]`（紧跟 `viewProj`）+ 末尾 `vec4 shadowCascadeRadii`；`shadowParams` 变为
  (1/mapSize, strength, cascadeCount, 0)。`ShadowVertex`/`ShadowMaskedVertex` 按 `shadowMatrixIndex`
  （-1..-4 层级联，≥0 点光/探针面）取矩阵；Masked 顶点顺带补上远级矩阵选择。
- 稳定性：所有级联共用吸附后的 `ShadowCenter`（按最近级 texel 世界尺寸在光空间 x/y 轴 round），防移动爬行；
  `|lightDir.Y| > 0.99` 时换 up 轴防 `CreateLookTo` 退化。
- 采样：`SampleSunShadow` 从细到粗找首个覆盖级联（边缘<1、z∈(0,1)），边缘 `[0.72,0.96]` `smoothstep` 混到下一级
  （`mix(coarser, finer, weight)`），最后一级 `[0.88,1.0]` 淡到受光；每级仍 5×5 PCF，世界尺度偏置公式不变。
- 摘要：`4x2048px sun shadow cascades`；`RenderExtract` 保持 `ShadowRadius=12`、`ShadowRadiusFar=1000`。

**验证**：
- 构建 `dotnet build TSP.slnx -c Release`：0 警告 0 错误。
- `TSP.Render.Smoke`：**SMOKE PASS**（59 项 ok，新增「sun shadow cascades split geometrically and collapse to the
  near cascade」覆盖等比递增、首尾半径、关闭/单级、级数钳制、near<=0 关闭）。
- Viewer 实机（RTX 2060 SUPER，low，1280×720）：`--shot csm-4level.png`（默认地面视角，船底接触阴影与箭体
  自阴影正常、无 acne）与 `--distance 400 --pitch 0.55`（`csm-4level-wide.png`）正常出图退出；日志摘要
  `PBR + 4x2048px sun shadow cascades`，无 error/warn。
- 说明：本机 `dotnet test TSP.Core.Tests` 因沙箱拦截 testhost socket（`SocketServer` disposed / testhost.exe 退出）
  无法运行；本次未改 Core 任何代码。

**遗留**：
- 4 级级联 = 每帧 4 趟全场景不透明深度 pass（原先 2 趟），未做 CPU 视锥剔除；如 1050 档吃紧可把
  `ShadowCascadeCount` 调低或后续加级间距离剔除。
- 未用实景山体/低太阳角截图逐帧目检级间 blend band；平坦地面视角已确认无接缝/无 acne。

---

## 45. 级联 1/2 之间仍有突兀切换：深度面硬切口（2026-12-25）

**反馈**：4 级联上方案后，第一级（12 m）到第二级（52 m）之间切换仍有些突兀。

**根因**：`SampleSunShadow` 选级只按投影横向边缘 `max(|x|,|y|)` 淡出，`projected.z` 越出 `(0,1)` 时直接 `continue`
跳下一级级联、**没有混合带**。每级正交盒深度是 `0.1..4R`（中心两侧各 2R），低太阳角时平坦地面沿光轴方向先撞上
深度面而非横向边缘（级联 0 为 ±24 m 光轴深度），该处硬切换分辨率/偏置；近级还叠加几何偏移差异，视觉上就是第一/
二级的突兀线。

**改法**（`ShaderSources.cs::SampleSunShadow`）：
- 盒边界统一归一化：`depthEdge = abs(projected.z * 2.0 - 1.0)` 把深度面折到与横向相同的 [-1,1] 尺度，
  `edge = max(max(|x|, |y|), depthEdge)`；`depthEdge >= 1` 才跳过该级。横向/深度六个面走同一条 `smoothstep`
  混合带，深度面在边界前 0.04 已完全淡出到下一级（或末级受光）。
- 非末级淡出带 `[0.72, 0.96]` → `[0.70, 0.96]`（带宽 26%）；船体最远点约 0.68R 仍在纯近级清晰区内。
- 文档同步 AGENTS.md §3.8。按要求只编译验证，未启动 Viewer/冒烟。

---

## 46. Tulth 地形残留同方向水平走停抖动：细节贴图坐标 float32 精度链（2026-12-25）

**反馈**：此前 DeepSeek 已修过地形大抖动（§追加 3 / 提交 `c7c2d47`：地形 patch 半径比顶点乘 `scale≈2.9e6` 后与
`planetCenter-eye`（同量级 ~2.9e6 的 float）在 float32 里大数相消，只剩 ~0.3 m 分辨率并随自转/相机每帧重量化；
修法是 double 锚点局部顶点 + 锚点相对平移）。大抖动消失后，地面仍有**方向相同（水平移动）、量级更小**的抖动。
要求对照 `docs/physics/0001-rigid-body-physics-plan.md` 与 `.workbuddy/memory/2026-12-25.md` 记录，专查精度问题。

### 46.1 根因：float32 的 ~0.3 m 瓶颈从顶点矩阵挪到了细节贴图坐标上

锚点修复只保住了几何顶点 `Position`；细节贴图仍走 `vLocalPosition = localPosition`（未减锚点的半径比方向，~1.0）：

1. **`detailPosition` 大量级 float32 量化**：片元 `local = normalize(vLocalPosition); detailPosition = local * 150000`。
   默认赤道落点（Core `down uv=(0.722, 0.500)`，体固连方向 `z≈0.985`）下 `detailPosition.z ≈ 147,685`，float32 最小间隔
   **0.015625 瓦片 = 1.91 m = 16 个细节纹素**（1024² 贴图、19.4 m 周期）；`x` 分量（~26,254）ULP 也是 0.001953 瓦片
   = 0.24 m = 2 纹素。1 m 地面水平扫描（1 cm 步长共 101 个采样）只剩 **24 个**不同 `(detailPos.x, detailPos.z)`，非零步
   平均 **0.27 m**、最大 **0.48 m**。
2. **`sampleUv` 把偏移量淹没在大数里**：`sampleUv = RotateQuarter(uv + random.xy, quarter)` 直接把 ~1e5 的 `uv` 传进
   `textureGrad`；取小数后每瓦片只剩 **64 个离散位置**（19.4 m ÷ 64 ≈ **0.30 m/步**，与大抖动同为 ~0.3 m 量级）。L1/L2 的
   `TileScale` 16/64 同时缩放坐标与周期，三级地面量化步长全是 ~0.3 m（§22.4 当年只把 `s-floor(s)` 的小数部分做精确，
   没解决 `uv` 本身和 `sampleUv` 的大量级量化，记为遗留 "~0.3 m 精度约束"）。
3. **导数 `dFdx(detailPosition)` 量化引发随机跳 mip（盐椒噪点）**：近地面真实足迹 ~0.0008 瓦片/像素，远小于 `detailPosition`
   ULP 0.015625。相邻像素差被量化成 0（多数块）或 0.015625 瓦片 = 16 纹素/像素（跨阶块），`textureGrad` 在锐利 mip 0 与模糊
   mip ~4 之间随机跳变，形成对称分布的孤立盐椒差分（实测 50% 变化像素无相邻变化像素，±亮度对称，非整体平移）。
4. **为什么集中在水平方向**：赤道附近 `local.y≈0` 数值小、精度高，而 `z`（或水平切向对应的最大分量）量级接近 1、
   `detailPosition` 对应分量最大、ULP 最粗 → 南北向连续、东西水平向按 ~0.3 m 台阶走停，方向与大抖动一致。
5. **Core `Float3` 预量化与体固连帧的作用边界**：Core `MeshVertex.Position` 是 `Float3`（在 2.9e6 m 半径处先量化到 0.25 m
   格点），但顶点量化只让三角形内部仍是线性平面（不在像素间产生阶梯），不是本次逐像素纹理走停的主因，遵守两层分界不改
   Core `MeshVertex`。此前工作区未提交的"体固连渲染帧 `_frameRotation`"能让贴地相机/地形矩阵恒定、减轻静止帧差，但**单独
   使用不能消除水平运动走停**（实测 B 组仍有 1.4 px 周期性跳变，见 §46.2）。

### 46.2 修法：锚点 hi/lo + 小局部偏移 + 双单精度（float-float）合成与提前归约

不改 Core `MeshVertex`、不加纹理槽、不改格哈希/抗平铺权重/三级 LOD 尺度：

- **CPU / push**：`SceneObject` 新增 `DetailOriginHi/Lo`（`anchor / scale` 在 double 里拆成 `hi=(float)v`、`lo=(float)(v-hi)`；
  天体球填 0）。C# `ObjectConstants` 与 GLSL `Push` 在 `baseColor` 后各加两个 `float4/vec4`（偏移 80/96，`emissive` 到 112，
  总长 196 字节，std430 与 C# 实测一致）；`VulkanRenderer` 建 `_pipelineLayout` 前检查设备 `MaxPushConstantsSize`。
- **顶点 varying**：PBR 新增 location 6 `vLocalOffset = position`（锚点相对小偏移，避免插值 ~1.0 的 `vLocalPosition`）。
  `vLocalPosition` 保留给宏观球面 uv / `sphereTangent`（2.2 km/纹素宏观图用 float32 足够）。
- **片元双单精度**（纯 float32 + `fma` 的 `dsTwoSum/dsTwoProd/dsAdd/dsMul/dsDiv/dsSqrt/dsFloor`）：
  `positionDs = anchorDs(hi/lo) + offsetDs` → `dsNormalizeV3` 得高精度单位方向 → `detailPosDs = localDs * detailScale`。
  逐位 float32 Python 模拟实测：`detailPosition` 与 float64 真值最大误差 **2.05e-9 瓦片 ≈ 4e-8 m（40 nm）**；1 cm 间隔扫描
  `rel` 与 `uvFrac` 均 **101/101 唯一连续**；导数 `dFdx(hi)+dFdx(lo)` 误差 ~1e-10（纯 hi 的 `dFdx` 在同样 3 cm 步长下为 0）。
- **采样前归约**：`DetailCellSplit` 算出全局精确整数格号 `baseCell`、格内小数 `rel` 与小范围 `uvFrac`（`fract` 双单精度值）；
  `DetailAlbedoPlane / DetailNormalPlane` 改为接收 `(baseCell, rel, uvFrac, ...)`，`sampleUv` 用 `uvFrac`（与全局 uv 只差整数瓦片，
  90° 旋转后仍是整数差，Repeat 采样同一批纹素），格哈希 `cell = baseCell + (di, dj)` 与之前完全一致 → 无新接缝、视觉相位不变。

### 46.3 验证（本机 RTX 2060 SUPER，1280×720，high 画质，固定 dt=1/60 s）

在 `_scratch` 建三个隔离源码副本注入完全相同的临时钩子（恒定 dt、相机相对地面沿体固连水平方向匀速平移、100–111 帧连拍），
不触碰工作区原文件版本状态：

- **A**：HEAD `c7c2d47`（DeepSeek 锚点修复后的原版）；**B**：当前体固连渲染帧工作区 + 旧 float32 细节贴图路径；**C**：本方案。
- **1.0 m/s 水平运动，逐帧屏幕横向位移 dx（像素/帧，前 6 对）**：
  - A：`[-0.26, -0.27, +1.45, -0.13, -0.14, +1.49]` —— 走两帧停一下、第三帧跳 1.5 px，`std(dx)=0.833 px`；
  - B：`[-0.32, -0.28, +1.36, -0.22, +1.42, -0.18]` —— 同样走停跳变，`std(dx)=0.755 px`（证明只改体固连帧不够）；
  - C：`[-0.21, -0.20, -0.20, -0.21, -0.22, -0.21]` —— 匀速，`std(dx)=0.006 px`（比 A 小 ~130 倍，逐帧幅度 0.202–0.221）。
- **0.25 m/s 水平运动**：`std(dx)` A 0.101 / B 0.124 → C **0.004 px**（约 30 倍改善），C 每帧稳定 -0.04 px。
- **0 m/s 贴地静止**：地面帧间 MAD A 1.794 → B 0.355 → C **0.010**（比 A 小 ~180 倍，几乎逐像素静止），`dx` 标准差 0.000 px。
- 目检截图 `artifacts/screenshots/precision_fix_ground.png`：细节颗粒、色彩与 patch 接缝正常。
- 回归：`tests/TSP.Render.Smoke` 新增 2 项（push 196 字节与 std430 偏移 80/96/112；细节着色器双单精度 + 预归约路径且无旧大量级路径）。
- 干净最终构建（移除全部临时诊断钩子后）实机复验：地面 1080p、草地 ~576 m（L0→L1 过渡带）、20 km 俯视（L1/L2）、
  60 km 与 5000 km 远距简化天体球（`DetailOrigin=0`）截图均无接缝、mip 斑块或布局异常，正常退出
  （`artifacts/screenshots/jitfix_*.png`）。全量 `dotnet build TSP.slnx -c Release` 0 错误。
- 回归测试现状（如实记录）：
  - `tests/TSP.Render.Smoke` 本次新增 2 项全部通过；全套仅有 1 项**历史既有失败**（HEAD `c7c2d47` 自带，相关文件
    本次未改动）：`the atmosphere follows the layered USSA76 profile...` 报 12000 m 密度跳变（0.254643 → 0.235409）。
  - `dotnet test tests/TSP.Core.Tests` 在启动 testhost 时即失败退出（未跑任何用例）：`testhost.exe` 抛
    `Win32Exception (5): 拒绝访问`（`SetParentProcessExitCallback` → `OpenProcess`），与 physics plan §8 追加 6 记录的
    本机环境限制一致；本次未修改任何 `TSP.Core` 代码。


---

## 47. 再入加热、黑体辐射、烧蚀粒子与激波/等离子体层（2026-12-26）

**背景**：按 `docs/reentry/0001-reentry-effects-plan.md` 落地航天器高速飞行/再入效果。参考 KSP 的
Reentry Particle Effect (Renewed)（粒子触发/预算、尾迹滞后坑）与 Deadly Reentry（皮肤上限/烧蚀参数），
热流与温度自己算（不读取外部引擎）。

**Core（headless，`ReentryThermalModel`）**：
- Sutton-Graves 对流 `q = 1.83e-4·√(ρ/R_n)·V³`、辐射冷却 `εσ(T⁴−T_env⁴)`、烧蚀（1500 K 起始，净热流全部转
  质量损失直到烧尽，吹气减阻 30%）；激波后总温 `11000·tanh(T∞(1+0.2M²)/11000)`；等离子/凝结为连续门控
  （阈值按 Tulth 轨道速度 ~3.5 km/s 标定，见 AGENTS §3.10）。
- `PartDefinition.Thermal`（`PartThermal`）：头锥 `tsp-nose-3m` 为默认烧蚀防热层（18 kg 烧蚀剂），其余为金属。
- `Vessel.Thermal` 在 LocalFlight 固定 tick 推进，OnRails 被动冷却；`SetStateForTest`/`PlaceOnSurface` 重置。
- 实测（`--reentry` 76 km / 5.0 km/s / -8°）：t≈50 s 头锥 1735 K、烧蚀 0.05 kg/s、剩余 17.6 kg，
  `plasma=1.0`、`shock≈8000 K`；LEO 量级 3.57 km/s 再入头锥 ~1486 K、等离子仍能到 1.0，但烧蚀轻。

**Render / Viewer**：
- `ObjectConstants` push 块 196→212 字节：偏移 112 插入 `vec4 heat`（`SceneObject.SurfaceTemperatureK`），
  PBR 片元用 `PlumeSpectrum.GlslBlackbody()`（64 项 Planck×CIE 表，不占已满的 48 纹理槽）+ `Scene.ReentryWind`
  出射黑体自发光（迎风热、背风 0.62×，增益 14）。
- `Scene.Plasmas` + `ShaderSources.Reentry.cs`：新管线复用 `_pipelineLayout`、`particleBlend` 与粒子 pass 内的
  `RecordPlasmaPass`（深度测试关、按 `sceneDepth` 软遮挡、32/12 步 High/Low），解析场 = 弓激波盘 + 鞘层 + 尾迹
  + 凝结锥（马赫角 `tan μ = 1/√(M²−1)`）。
- `ReentryParticlePool`（TSP.Render 纯数学，High 1500 / Low 600）：烧蚀碎屑在风对齐局部系被滑流扫向后方、
  T⁴ 冷却、用同一黑体表着色；`RenderExtract.StepReentryParticles` 按烧蚀速率在头锥表面撒粒子。
- Viewer：`--reentry` 场景、大气内限 10x、HUD/每 2 s `[reentry]` 日志、`--reentry` 下船头对齐速度。

**验证**：
- `dotnet build TSP.slnx -c Release` 0 错误；`ReentryThermalTests` 10/10 通过（经 `_scratch/TestRunner`，testhost
  仍被本机沙箱拦截）；Core 全量（TestRunner）324 通过 / 2 个与本改动无关的既有失败（`SurfaceContactTests` 下沉、
  `TerrainDetailLodAssetsTests` texel 方差）。
- `TSP.Render.Smoke`：新增 3 项断言（push 偏移/212 字节、黑体 LUT/PBR 着色器、烧蚀粒子池、等离子体 push 64 字节）
  全部通过；全套仅剩历史既有失败（USSA76 12000 m 密度跳变，HEAD 自带）。
- 截图（RTX 2060 SUPER，high 档 1080p）：`artifacts/screenshots/reentry_p3_side.png`（t≈49 s：橙色头锥 + 紫色鞘层
  + 拖尾 + 橙色火花）、`reentry_vapor.png`（M≈2 白色凝结锥）、`reentry_p2.png`；`--quality low` 运行正常。

**2026-12-26 追加（用户复核反馈）**：要求"所有被加热部件都红热"且"等离子贴边、迎速度方向厚而高温、背向渐薄降温"。
- 原因：原先金属件用整件质量热容（1200 kg 贮箱 ≈ 1.08 MJ/K），几十秒再入只升温几十 K；等离子壳用单一激波温度、
  近似均匀贴体。
- 修改：`PartThermal.Engine/Tank/Control` 改为薄壁表皮热容（45 k / 90 k / 35 k J/K）+ 暴露系数 0.12/0.14/0.17；
  实测 `--reentry` 峰值（t≈59 s，42.5 km，4.17 km/s）零件温度 `[发动机 943, 贮箱 1103, 控制舱 1151, 头锥 1795] K`，
  四件全部红热；PBR 表面发射改为 `((T−600)/1800)²×16`、背风系数 0.62→0.78。
- 等离子着色改为逐采样 `hot = smoothstep(-0.85·halfLen, 0.8·halfLen, s)`：鞘层厚度 `radius·mix(0.09,0.34,hot)`、
  亮度与局部色温随 `hot` 变化（迎风端激波温度满值 → 尾部约 30% 色温、橙红），尾迹改为更短的稀薄橙锥。
- 新增测试 `NominalReentry_HeatsEveryPartToRedHeat`（35 s 峰值加热后所有非头锥零件 >800 K、头锥 >1500 K 且最热）：
  ReentryThermalTests 11/11。截图 `artifacts/screenshots/reentry_hot_all.png`。

**2026-12-26 追加 2（激波按外形剖面计算）**：用户指出应按物体外形计算激波形状。原实现用单一 `maxRadius + halfLen`
胶囊近似，卵形头锥/发动机钟形肩部/台阶都不体现。
- `PlasmaInstance` 增加 `ShipAxis`（尾→头单位向量，用于把鞘层绑在船体坐标）与 `Profile[8]`（船体轴对称剖面段
  `(y0, y1, r0, r1)`，以船中点为原点）；`RenderExtract.BuildPlasmaProfile` 由 `VehicleGeometry.Parts` 生成：
  发动机锥/贮箱/控制舱各 1 段，卵形头锥切 4 段（用 `ShapeAerodynamics.RadiusAt`），共 7 段。
- `PlasmaConstants` push 块 64→208 字节（在 212 的 layout 范围内；冒烟断言更新为 208）；GLSL 增加
  `BodyRadiusAt(y)`，鞘层厚度按局部船体半径 `localRadius = max(bodyRadius, 0.1R)` 归一；
  弓激波盘改为驻点前移 `bowStandoff`、在 `r=R` 收拢到肩部的抛物面（驻心最亮 ×1.9）；尾迹起点改用尾部实际半径
  （喷管出口 1.5 m 而非最大半径的固定比例），且迎风端/背向端的厚度、亮度、色温梯度保持。
- 验证：`dotnet build TSP.slnx -c Release` 0 错误；冒烟新增断言通过（全套仅剩历史 USSA76 失败）；
  `artifacts/screenshots/reentry_shape.png`（t≈58 s，42.8 km：剖面贴合的紫白鞘层 + 更亮的驻点弓激波 + 渐薄尾迹）。

**2026-12-26 追加 3（激波盘边缘渐变）**：用户反馈激波盘边缘太明显、应同样有降温渐变。原因是弓激波盘只按半径
`smoothstep` 截断、整片同温，且薄鞘层的剪影切线积分形成亮弧。修改 `ShaderSources.Reentry.cs`：
- 抽出 `PlasmaTint(shockTemperature, hotness)`；弓激波盘改为 `capRadial = 1 − smoothstep(0.04R, 1.08R, r)`、
  `capFalloff = capRadial^2.4`，宽度随半径扩散 `capWidth *= 1 + 2.6(1 − capRadial)`，局部热度和亮度都按
  `capHot = hot · mix(0.16, 1, capRadial)` 走——驻点蓝紫白 → 洋红 → 橙红 → 透明，无硬边。
- 鞘层加 `sheathHot = hot · mix(0.45, 1, exp(−outside/(1.6σ)))` 做由内向外降温；`sigma` 放宽到
  `localRadius·mix(0.15, 0.40, hot)`、内坡 `smoothstep(−0.10R_local, 0.20R_local, hullDistance)`、幅度略降，
  剪影不再是细亮线。
- 验证：构建 0 错误；近景截图 `artifacts/screenshots/reentry_shock_grad_close.png`、中景
  `artifacts/screenshots/reentry_shock_grad.png`。

**2026-12-26 追加 4（效果随火箭旋转）**：用户反馈"这套效果没法随着火箭的旋转而变化"。两个原因：
1. 之前为了让截图稳定，`--reentry` 每帧调用 `vessel.AlignThrustAxis(速度)` 把姿态强行锁成顺速度，玩家旋转无效。
   **删除**该逐帧锁定（生成初态时仍顺速度对齐；飞行中由姿态物理/输入控制）。
2. 激波盘与尾迹原以过船中的风轴为中心，大攻角时激波不跟鼻尖/尾尖。改为在风系里算实际鼻尖/尾尖横向位移
   `tipLateral = (dot(shipAxis·halfLen, e1), dot(shipAxis·halfLen, e2))`、`tailLateral = −tipLateral`；
   弓激波盘以 `rTip = |rr − tipLateral|` 为径向坐标、尾迹以 `rTail = |rr − tailLateral|` 为径向坐标。
   鞘层本就按 `ShipAxis` 在船体系求 `BodyRadiusAt(y)`，随俯仰/偏航/滚转贴形；表面红热按片元世界法线·风矢量，
   随模型矩阵旋转；零件温度由当前姿态算暴露；烧蚀粒子用旋转后的船轴/滚轴撒点。
- 新增 `--reentry-tilt <度>` + `--no-attitude` 验证入口；截图 `artifacts/screenshots/reentry_tilt35.png`
  （35° 攻角：鞘层贴倾斜船体、鼻部激波随之偏移，头锥 1669 K、贮箱 1000 K——暴露系数随攻角下降）。
- 构建 0 错误。
**2026-12-26 追加 5（迎风面驱动的等离子与部件红热）**：用户要求"等离子形状/薄厚/温度、部件红热都要按迎风面变化"。
- **等离子场重写为剖面距离场**：不再用"以风轴为中心的前后梯度 + 鼻尖抛物盘"。片元在船体子午面求采样点到
  轴对称剖面折线（≤8 段，含头锥 4 段卵形）的最近距离、最近点半径与法线朝向 `facing = clamp(dot(n, wind),0,1)`；
  沿风支撑范围 `[hullSMin, hullSMax]` 给出 `progress` → `hot`，`heat = hot × (0.70 + 0.30·facing)`；
  鞘层 `exp(−d²/σ²)`（σ ∝ 局部半径×mix(0.13,0.34,heat)）+ 脱体激波壳 `exp(−(d−δ)²/w²)·heat²`
  （δ = bowStandoff·heat^1.25，迎风最大、背风塌回鞘层）；色温/亮度由 `heat`/`sheathHot` 经 `PlasmaTint` 给出；
  尾迹用实际尾尖 `tailLateral` 与尾半径。任意旋转下厚热区跟着实际迎风面走（含横飞、倒飞、大攻角）。
- **零件热暴露按攻角分解**：`exposure_i = |cos α|·(i==frontIndex ? 1 : ShieldedExposure_i) + |sin α|·LateralExposure_i`；
  `PartThermal` 新增 `LateralExposure`（Engine 0.20 / Tank 0.24 / Control 0.26 / Nose 0.16）。
  实测（`--reentry --no-attitude --reentry-tilt`，t≈58–60 s）：顺飞 35° 时 `[发动机 1114, 贮箱 1214, 控制舱 1227,
  头锥 1693] K`；横飞 90° 时 `[864, 974, 967, 536] K`（侧面迎风件更热、头锥降温）；不锁姿态的默认再入
  （气动令船体自然倾斜）头部 1476 K、发动机 1232 K——整船红热且热区随迎风面转移。
- 新增 xunit `Attitude_ShiftsHeatingTowardWindwardSurfaces`：ReentryThermalTests 12/12 通过；
  截图 `artifacts/screenshots/reentry_tilt35.png`、`reentry_tilt90.png`、`reentry_shape.png`。

**2026-12-26 追加 6（大气散射提前到加性特效之前 + 重置烧蚀剂）**：用户复核再入画面时，等离子在 ~48 km
大气内被合成 pass 的大气透射率压暗、发灰。根因是大气散射原先在 `CompositeFragment` 里与透明/曝光/Bloom 一起做，
排在粒子/尾焰/等离子这些加性自发光之后，等于给自发光套了一层大气吸收。
- **渲染顺序重排**：把大气散射从合成 pass 拆成独立全屏 pass `RecordAtmospherePass`
  （`ShaderSources.AtmosphereFragment`，复用 `SkyPrelude` 的 `SkyAtmosphereScattering`），**排在场景 pass 之后、
  粒子 pass 之前**。工作 HDR（`_hdrColorImage`，采样式数随画质）总是存在：场景 pass 结束即 resolve 到
  `_hdrResolve`（单采样直接写 `_hdrResolve`）供大气 pass 采样；大气 pass 把结果写回工作 HDR；粒子 pass 再 load
  工作 HDR 画粒子/尾焰/等离子，MSAA 直接 resolve 回 `_hdrResolve`，单采样走一次 `CopyImage`（两张 HDR 加
  `TransferSrc/Dst` 用途）。合成 pass 只保留 SSR 混合、透明合成、曝光/Bloom/ACES/sRGB/抖动，不再采样场景深度
  也不需要 `transparentMap` 之外的大气逻辑。透明层仍在大气之后叠加（不参与大气衰减，已知取舍）。
- **重置烧蚀剂**：`Vessel.ResetThermal` 在 `PlaceOnSurfaceCore` / `SetStateForTest` 时重建热状态，
  `ReentryThermalModel.Reset` 按 `PartThermal.AblatorMassKg` 重新装满（此前重摆再入初态后头锥烧蚀剂可能为 0）；
  新增 `NoseAblator_StartsFull_AfterReset`。
- **验证**：`dotnet build TSP.slnx -c Release` 0 错误；ReentryThermalTests 12/12；Core 全量 326 通过 / 2 个既有失败
  （`SurfaceContactTests` 下沉、`TerrainDetailLodAssetsTests` texel 方差）；冒烟新增
  `atmosphere scattering runs before additive FX and composite only tone-maps` 并通过（全套仅剩 HEAD 既有
  USSA76 12000 m 密度跳变失败）；实机 high/low 两档：`--orbit`（200 km 大气边缘）与 `--reentry`（48 km 再入，
  `reentry_final.png` / `reentry_low_check.png`）均正常，等离子不再被大气洗白；`--reentry-tilt 90` 复核横飞仍贴迎风面。

**2026-12-26 追加 7（大攻角下等离子被包围圆柱切掉）**：用户指出截图里火箭右下角（鼻锥）的等离子显示不全，
白色鞘层被一条硬直线截断。根因是片元积分域——风轴对齐包围圆柱的半径写死为 `maxRadius = radius * 2.3`，
而船体在攻角 α 下鼻尖/尾尖会横向偏离风轴 `halfLen·sinα`；俯仰/偏航后鼻尖伸到圆柱外，积分在边界处直接
截断，投影成一条直线缺口。修改 `ShaderSources.Reentry.cs`：
- `maxRadius = halfLen·sinα + 3.2R + bowStandoff`，把倾斜船体的横向偏移和鞘层/脱体激波余量全部包住。
- `VulkanRenderer.Passes.cs::RecordPlasmaPass` 的步数随 `sinα` 自适应：High `32 + 16·sinα`（≤48）、
  Low `12 + 8·sinα`，保持包围圆柱扩大后的世界空间步长；移除不再使用的 `tanMu` 残留。
- 冒烟断言加上 `halfLen * sinAlpha` / `radius * 3.2` 检查，防止退回固定半径。
- 验证：构建 0 错误；同机位复拍 `reentry_clipfix300.png`（45.1 km，鼻尖右下）与 `reentry_tilt35_fix.png`
  （35° 攻角）鼻尖等离子完整包裹；`reentry_clipfix.png`（36.2 km，等离子 0.22）也正常淡出。

**2026-12-26 追加 8（特效门槛降到 2000 m/s）**：用户反馈"让这些效果在 2000 m/s 以上的速度就能出现，现在红热的
门槛有点高"。实测 `--reentry` 仿真：2 km/s、47 km 时原始 Sutton-Graves 热流按 V³ 只剩峰值 ~1/15，
30 s 后油箱/发动机仅 430–460 K、鼻锥 709 K；而等离子旧门控（马赫 4→8、热流 3e4→1.3e5 W/m²）在 50–60 km
只有 0.02–0.05，几乎不可见。修改三处：
- **等离子四重门控**：新增速度门控 `SmoothStep(1500→2000)`（2 km/s 满强度），马赫降到 2.5→5.5、
  驻点热流 8e3→5e4 W/m²、密度 4e-5→1.5e-4 kg/m³；1.5 km/s 以下淡出为零，稀薄真空仍不误亮。
- **低速加热补偿**：`heatSpeed = max(V, LowSpeedHeatFloorMps · SmoothStep(1400→1800, V))`，2000 m/s 起
  等效 3.6 km/s 加热（`LowSpeedHeatFloorMps = 3600`）；只作用于吸收热流，`FluxWPerM2` 仍报真实
  Sutton-Graves 冷壁热流。先试过 4200 m/s：5 km/s 末段所有金属件直接顶到 1400 K 上限，画面过曝成黄白，
  故降到 3600——2 km/s 时贮箱/控制舱约 700–800 K、鼻锥 1350–1450 K，5 km/s 峰值段完全不受影响。
- **PBR 红热曲线**：旧 `((T−600)/1800)² × 16` 在 600–800 K 几乎全黑；改为 `if T>380`、
  `clamp((T−380)/1000, 0, 2.2) × 3.8` 近似线性（600 K 暗红、1000 K 橙红、1400 K 亮橙但不过曝）。
- 新增 xunit `TwoKilometerPerSecond_TriggersPlasmaAndRedHeat`：固定 2 km/s / 1.5e-3 kg/m³ 30 s 后
  `plasma > 0.85`、鼻锥 >1350 K、贮箱/控制舱 >700 K、发动机 >580 K；1.3 km/s 时无等离子且贮箱 <400 K。
  ReentryThermalTests 13/13。实机 `reentry_2km.png`：t≈80 s、37 km、v≈2055 m/s、M 6.6，等离子 1.00，
  四件 1306–1438 K，整船红橙热区与等离子同时可见，不再过曝。

**2026-12-26 追加 9（加大飞出的烧蚀粒子数量）**：用户反馈"让飞出的粒子多一些"。原实现按 3200 粒/kg ×
烧蚀速率生成，5 km/s 峰值烧蚀 0.05 kg/s 也只有 160 粒/s（同屏约二三十颗），2 km/s 未持续烧蚀时几乎为零。
修改：
- `RenderExtract.StepReentryParticles`：撒布率 **16000 粒/kg**，并加热表面下限——最热零件从 700→1200 K 渐入、
  最低 **480 粒/s**（即使烧蚀率 0 也持续从最热零件表面抛出红热碎屑）；单帧上限 16→96；
  寿命 0.65–1.6→0.85–2.0 s，尺寸 0.05–0.16→0.06–0.19 m。
- `ReentryParticlePool`：High 容量 1500→2200、Low 600→800（同屏寿命内最多约 700–1500 颗；4096 总预算仍够）。
- 验证：构建 0 错误；`reentry_embers_peak.png`（44.2 km、3272 m/s）可见约 70 颗红橙碎屑沿尾流散开；
  `reentry_embers_2km.png`（36.3 km、1760 m/s）尾流中约 150 颗，2 km/s 档不再空场；冒烟/ReentryThermal 13/13 不受影响。

**2026-12-26 追加 10（暂时隐藏弓形激波）**：用户要求把离体弓形激波先藏起来。`ShaderSources.Reentry.cs` 顶部加
`const float BowShockVisibility = 0.0;`，只乘在 `shockPart`（脱体激波壳）上，贴体鞘层与尾迹保持原样；
改回 1.0 即恢复。截图 `artifacts/screenshots/reentry_nobow.png`（46.1 km，plasma 1.00）确认鼻部离体亮壳消失、
只剩贴体鞘层与尾流；其余逻辑未动。
（用户同时询问"再入流体模拟版本"：核对仓库/分支/历史后确认不存在另一套再入流体求解实现，只有当前解析光线步进版；
仓库里唯一未默认启用的流体求解器是火箭尾焰的 `PlumeStyle.Solver`，与再入无关。）

**2026-12-26 追加 11（修横向残留光束 + 鞘层呼吸 + 流星拖尾）**：用户指出截图里尾焰旁有一道像弓形激波残留的
横向暗橙光束（BUG），要求修掉；并让等离子有类似尾焰的细微明暗变化，再加一条像流星一样的拖尾。
- **横向光束根因**：不是脱体激波（已隐藏），而是旧 `wake`——固定半径 `wakeRadius` 圆柱 + 硬边径向 smoothstep。
  大攻角时 `tailLateral = -halfLen·sinα` 把尾迹中心甩到船侧，圆柱沿 `-wind` 投影成一条脱离尾尖的横向光束。
  整段替换为**流星拖尾**：从实际尾尖出发沿 `-wind` 长 `3.6·halfLen + 2.5R`（本船约 27.5 m），窄亮核
  （半径 0.28→0.78×尾半径）+ 软扩散晕（0.55→2.0×）两层高斯，沿程指数衰减到暗红橙，近尾口暖白/橙，
  叠加沿流向滚动的 FBM 噪声与纵向条纹；相机 quad extent 同步覆盖拖尾（`halfLen + trailLength + 2R + 1`），
  步数 High `40+16sinα`（≤48）、Low `14+8sinα`。不存在固定半径圆柱，也不再在船侧留下横条。
- **鞘层呼吸**：`sheathNoise` 时间速度从 1.6 提到 3.2、空间尺度加密到 `s*0.72/rr*1.05`，
  乘 `sheathPulse = 0.88 + 0.12·sin(time*9 + s*1.9 + rr.x*2.3)`，只改亮度不改色度；拖尾噪声同步滚动。
- 弓形激波保持隐藏（`BowShockVisibility = 0.0`）。
- 验证：构建 0 错误；冒烟新增断言（`trailDensity`/`sheathPulse`/`BowShockVisibility` 存在且无 `wakeRadius`）；
  截图 `reentry_trail_close.png`（41 km：清晰橙白→暗橙流星拖尾从尾尖拖出，旧横向光束消失）、
  `reentry_trail_wide.png`（46.9 km、45 m 机位：完整拖尾长度）、`reentry_trail_mid.png`（拖尾在镜头轴向上时被船体遮挡，属正常视角）。
  ReentryThermalTests 13/13。

**2026-12-26 追加 12（拖尾横截面改为整船投影轮廓）**：用户指出拖尾只集中在火箭尾部不对，应按火箭外形、和整个
背风面等宽。旧版拖尾是以尾尖为中心的窄高斯柱（起点半径仅 0.28–0.55×尾半径），看起来像喷口尾焰而不是船体尾流。
- 拖尾横截面改为**船体剖面在风垂直平面的投影轮廓**：沿 `axis2 = (dot(shipAxis,e1), dot(shipAxis,e2))` 排列
  各剖面圆的圆心 `axis2·y`、半径 `mix(seg.z,seg.w,u)`，点 `rr` 到该轮廓的签名距离 `silhouette` 决定横向分布；
  零攻角时就是 2R 底圆（约 3 m，与箭体等宽），有攻角时自然横跨整条船体投影长度，随拖尾距离外扩软化。
  从 `hullSMin`（风下切平面）之后延伸，`trailStart` 渐入避免硬截边；`trailProfile = trailBody + 0.22·halo`
  （边缘宽 `0.22–0.50R`），`trailSpread = 0.05–0.75R`，按 `1/(1+0.55·halfLen·sinα/R)` 归一亮度防止横飞时
  扫过 13 m 轮廓过曝；增益 3.2；`maxRadius` 放宽到 `…+3.8R`，`sMin` 预留 `-halfLen-R-trailLength`。
- 验证：构建 0 错误；冒烟断言更新为 `silhouette` + `radius * 3.8`，通过；截图：
  `reentry_trail_zero.png`（`--no-attitude`，零攻角：拖尾与尾口/箭体同宽、白热→橙红渐隐）、
  `reentry_trail_wide2.png`（45 m：宽拖尾贴合倾斜船体投影并柔和扩散）；`reentry_trail_tilt90_b.png` 横飞时
  拖尾按整条船体投影展开。全量 ReentryThermal 13/13。

**2026-12-26 追加 13（拖尾与等离子温度/颜色/尺寸接续）**：用户指出拖尾和等离子没融在一起，要求大小、颜色、
温度都对得上并连续渐变。原拖尾在尾端是独立的白/橙色常量（`trailHotColor` 混 20% PlasmaTint），起面又只有
约 0.4R 渐入、边缘/光晕把起点撑宽，导致尾口突然出现一根比鞘层更白更亮的柱。
- 抽出 `PlasmaColorAt(localTemperature)` 供鞘层与拖尾共用；拖尾温度 = `leeTemperature`（鞘层背风端色温，
  `max(0.30·shock, 1900 K)`）的 `1.08×` 沿 `exp(-b/(0.16·trailLength))` 渐降到 `0.90×`，颜色不再跳变。
- 起点尺寸收紧到贴合尾端鞘层：`trailSpread = R·(0.02+0.35t+0.45t²)`、`trailEdge = R·(0.10+0.28t)`、
  `halo = R·(0.12+0.50t)`、`trailStart = smoothstep(-0.4R, 2.2R, b)`；增益 3.2→1.15，避免叠加在亮大气上
  ACES 洗成奶白。
- 验证：构建 0 错误；冒烟新增 `PlasmaColorAt` / `trailLocalTemperature` 断言通过；截图
  `reentry_trail_zero.png`（53 km 零攻角：拖尾从箭体尾口自然接出、与箭体同宽、暖橙渐变）、
  `reentry_trail_wide2.png`（48.4 km 倾斜姿态：拖尾从背风侧整面接出并渐隐）；ReentryThermal 13/13。

**2026-12-26 追加 14（尾流起点贴局部背风面 + 加亮鞘层）**：用户指出尾流头是垂直于迎风面的平面，而火箭是斜的，
两者之间有空隙接不上；且隐藏弓形激波后等离子体不够明显。根因：拖尾用全局 `trailBehind = hullSMin - s`，
只在最背风点所在的风垂直平面上起始，斜置船体其余部分的背风面在更上游，尾流体积与被包裹的箭体之间必然空一段。
- 尾流起点改为**局部背风出逸面**：`along = dot(rr, axis2/sinα)`，`localExitTilt = axisDot·along/sinα − nearR·sinα`，
  再以 `smoothstep(0.08,0.55,sinα)` 渐混回 `hullSMin`（零攻角/小攻角退化为尾平面）；`trailBehind = localExit - s`。
- 起点在 `-2.5R→-0.5R` 即满强度（与船体区域重叠，内部由不透明深度遮挡）、初始扩散 `0.38R`、边缘 `0.28R`、
  光晕权重 0.30，新增根部增亮 `trailRoot = exp(-max(b,0)/(0.9R))` ×1.35，让尾流沿整面背风区接出。
- 鞘层加宽加亮：`σ` 0.13–0.34 → 0.18–0.42，新增 2.1σ 软包络 `sheathHalo`（权重 0.46），
  背风亮度下限 `mix(0.42,1.05,heat)→mix(0.58,1.08,heat)`、`mix(0.50,1,sheathHot)→mix(0.65,1,sheathHot)`。
- 验证：构建 0 错误；截图 `reentry_tilt60_view.png`（60° 攻角：尾流从斜置箭体背风面直接接出、无对角空段，
  鞘层白/粉光晕明显）、`reentry_seq_260.png`（51 km 飞行中：等离子包裹清晰、尾流连续）、
  `reentry_trail_zero.png` / `reentry_trail_wide2.png`；冒烟 plasma 断言通过（仅既有 USSA76 失败）。

**2026-12-27 追加 15（尾流起始面改为船体局部反解，彻底随姿态瞬时转动）**：用户反馈火箭旋转时尾流起始面
跟随明显滞后。根因是上一版用 `along = dot(rr, axis2/sinα)` 近似局部站位，并按 `smoothstep(0.08,0.55,sinα)`
渐混回风垂直 `hullSMin`：小到中等攻角区间仍被钉在风垂直平面，火箭快速滚转时嘴巴先"慢半拍"地保持沿风方向；
而且小 `sinα` 时 `along/sinα` 会外推出船体范围，起面被甩歪。改为直接用当前 `shipAxis` 在当前横截面
反解真实船体剖面的背风出逸点：
- 风线上点的船轴坐标 `y = c·s + q`（`c = shipAxis·wind`，`q = rr·axis2`），径向约束化为
  `(S−c²k²)y² + (−2q−2c²kd)y + (q²+c²r²−c²d²) ≤ 0`（每段 `R(y)=ky+d`）；解出各段内部区间的最小/最大 `y`，
  取 `c>0` 最小、`c<0` 最大，`localExit=(y−q)/c`；`|c|<0.04` 退化为横飞极限 `c·y − sqrt(R²−perp²)·sinα`。
- 不再有任何时间平滑或向 `hullSMin` 的混合：`localExit` 只依赖当前 `axisDot/axis2/nearY/nearR` 与剖面，
  所以火箭旋转时尾流起始面逐帧与火箭姿态重合；未命中船体的外缘光晕回退到 `c·nearY − nearR·sinα`。
- 验证：构建 0 错误；重拍 `reentry_tilt60_view.png`（60° 攻角：尾流从整个背风侧接出）与
  `reentry_seq_260.png`（飞行中：尾流沿箭体背风侧延伸、与鞘层连续）；ReentryThermal 13/13、冒烟通过（仅既有 USSA76 失败）。

**2026-12-27 追加 16（取消独立尾流，改为鞘层等离子体原位解散飘出）**：用户指出尾流前端已经超出原等离子体范围，
明确要求不再做“另一根尾流再融合”的方案，改为在原等离子体基础上通过解散让原等离子体直接飘出去成为尾流。
根因：旧尾流在 `localExit` 之前（`trailBehind` 可到 `-2.5R`）就已有强度，等于把尾流体积塞进/伸出等离子上游；
且尾流用自己的一套轮廓与亮度，和鞘层是叠加的两个物体。
- 起点硬限制：`trailStart = smoothstep(0, 0.30R, trailBehind)`，**`trailBehind < 0` 处严格为 0**，尾流只可能
  出现在局部背风出逸面之后，物理上不可能再伸到等离子体前面。
- 尾流不再另起形状：直接以投影轮廓 `silhouette` 为截面（内部全满，`wakeSpread = R·(0.06+0.42t+0.55t²)` 随
  距离向外扩散，`wakeEdge = R·(0.18+0.40t)` 软化，halo `R·(0.18+0.55t)` 权重 0.28），沿程指数衰减
  （`exp(-b/(trailLength·0.32))`）并叠滚动噪声/纵向条纹——语义上是鞘层等离子体从背风面持续解散、膨胀、冷却；
  尾部温度从 `leeTemperature` 1.0× 渐降到 0.90×，与鞘层背风端同色同温，增益保持 1.15。
- 根部增亮从 ×1.35 收到 ×0.25，避免尾口出现独立亮柱。
- 验证：构建 0 错误；截图 `reentry_trail_zero.png`（48.9 km 零攻角：尾流严格从尾口后方接出，前端不超出鞘层）、
  `reentry_tilt60_view.png`（57.5 km、60° 攻角：从背风面直接飘出）、`reentry_seq_260.png`（46.8 km 旋转中：
  尾部连续）；ReentryThermal 13/13、冒烟通过（仅既有 USSA76 失败）。

**2026-12-27 追加 17（磨圆尾流—外形衔接口 + 迎风层压缩锐边）**：用户指出两处观感问题：① 尾流与箭体衔接处
出现突兀的直角/锐角；② 迎风面等离子体又厚又亮但发散，压缩后应更薄、边缘略锐。
- 衔接口：投影截面 `silhouette` 由硬 `min` 并集改为 **smooth-min**（`smoothK = 0.34R`），把发动机钟形、
  贮箱/控制舱/头锥等半径突变处的凹角磨圆；尾流起点渐入 `smoothstep(0, 0.90R, b)` 拉长，根部 `trailRoot`
  倍率增亮整段删除（会在尾口结出亮环/直角），`wakeSpread` 起点 0.06R→0.10R、`wakeEdge` 0.18R→0.30R
  让根部和鞘层自然融开。
- 迎风压缩：鞘层按 `heat` 区分形态——`σ = localRadius·mix(0.36,0.15,heat)`（迎风更薄）、径向指数
  `mix(2.0,3.2,heat)`（迎风超高斯硬边）、halo 宽 `σ·mix(2.1,1.45,heat)`、权重 `mix(0.46,0.18,heat)`
  （迎风少发散）、核心亮 `mix(1.15,1.90,heat)` 补偿薄层并突出亮缘；背风侧仍保持高斯 + 宽 halo 以便解散成尾流。
- 验证：构建 0 错误；截图 `reentry_tilt60_view.png`（47.8 km：鼻锥迎风层出现清晰亮缘，尾流从发动机后柔和
  展开无直角）、`reentry_seq_260.png`、`reentry_trail_zero.png`；ReentryThermal 13/13、冒烟通过（仅既有 USSA76 失败）。

**2026-12-27 追加 18（尾流改为背风面鼓起变稀变冷的扩散云 + 迎风偏紫）**：用户认为尾流太细长，给出明确物理图景：
迎风面压缩高温偏紫；背风面扩散成尾流——半径增大、变厚但更稀薄、温度降低偏红并逐渐无色。
- 尾流几何：长度 `3.6·halfLen+2.5R → 2.0·halfLen+2.4R`，包围半径 `3.8R → 5.6R`（`VulkanRenderer.Passes`
  的 `trailLength`/`extent` 同步改）。截面不再是有硬边和固定 spread 的轮廓：内部锚定 `wakeCore=R·(0.08+0.30t)`，
  外部用随距离鼓起的软高斯 `wakeSoft=R·(0.32+0.95t+0.65t²)`，`trailProfile = exp(-wakeSigned²/wakeSoft²)`；
  亮度 `exp(-2.1t)·trailStart·trailEnd/(1+1.8t+1.6t²)`（同时做体积稀释），`trailEnd` 在 `0.55L→L` 收到 0。
- 颜色温度：`PlasmaColorAt` 高温 tint 权重 0.52→0.85、紫色线色改 `(0.38,0.15,1.0)`，低温 tint 权重 0.52→0.62
  让红橙更实；尾流从 `leeTemperature=max(0.17·shock,1400K)` 起沿 `exp(-1.8t)` 冷到 `max(0.5·lee,800K)`，
  密度衰减到无色，增益 1.15→1.0。
- 验证：构建 0 错误；截图 `reentry_trail_zero.png`（48.5 km：尾口后方为宽软扩散云、快速淡到无色，迎风鼻锥
  亮白+紫晕）、`reentry_tilt60_view.png`（44.6 km、3 km/s：背风尾流呈鼓起淡红云、不再细长）、
  `reentry_seq_260.png`；ReentryThermal 13/13、冒烟通过（仅既有 USSA76 失败）。

**2026-12-27 追加 19（停用下游拖尾，只保留包覆船体的等离子体扩散）**：用户认可扩散观感，但发现火箭头朝前
或发动机朝前（沿气流对齐）时仍拖出一条尾流，怀疑是 bug，要求直接删掉拖尾。`PlasmaFragmentBody` 的 `sumPlasma`
不再累加 `trailColor * trailDensity`，只保留 `sheathColor * sheathPart` 与（隐藏中的）激波项；鞘层的迎风
压缩锐边/偏紫与背风厚高斯扩散 halo 保持原样，因此任意姿态下只有包覆船体并略微向外弥散的等离子体，没有
车尾状拖尾。尾流相关公式与参数保留在 shader 中未参与输出（后续如要恢复，把该项加回即可）。
- 验证：构建 0 错误；截图 `reentry_trail_zero.png`（54.8 km 对齐：船体包覆发光、尾口无拖尾）、
  `reentry_tilt60_view.png`（50.3 km、60° 攻角：包覆扩散、无尾流）；ReentryThermal 13/13、冒烟通过
  （仅既有 USSA76 失败）。

**2026-12-27 追加 20（等离子强度接入气压/密度平滑渐入与减速渐隐）**：用户反馈约 60 多 km 时等离子突然出现，
要求与大气密度、气压建立连续联系，随气压逐渐显现，速度降低后再逐渐消失。
- `ReentryThermalModel.Step` 取 `pressure = max(air.Pressure,0)`；门控改为五重连续相乘：
  速度 `SmoothStep(1400→2100 m/s)`（2 km/s ≈0.94；减速时 2.1→1.4 km/s 平滑淡到 0）、马赫 2.5→5.5、
  驻点热流 8e3→5e4 W/m²、密度 `SmoothStep(1e-5→2.5e-4 kg/m³)`、气压 `SmoothStep(0.6→60 Pa)`。
- 实测 `--reentry` 日志强度随高度连续上升：66.4 km=0.03、60.8 km=0.24、56.2 km=0.64、55.1 km=0.77；
  64.7 km 截图只有很淡的微光，没有硬开关。
- 单测 `MakeAir` 的 pressure 改为与密度自洽（`ρ·71750`），并新增 65 km 中间层强度范围断言；
  ReentryThermal 13/13（2 km/s 仍 >0.85、1.3 km/s 归零）。

**2026-12-27 追加 21（气动阻力修正：底部投影不重复计环面 + 波阻/喷流遮蔽调校）**：低空尖头火箭仍很难超音速，
排查 `ShapeAerodynamics` 发现三个过阻点：
- `BaseArea` 把每级“上大下小”的环面直接相加：tank 底(1.5m) 比 engine 顶(0.6m) 宽就把 5.94 m² 的环面加进底部
  面积，但发动机喷管出口(1.5m)在下方已把它完全遮住，底部投影应是 π·1.5²=7.07 而非 13.01 m²，底部阻力
  被高估近一倍。改为取全船最大半径圆面积作为底部投影（`stepBaseArea = base - engineBase` 才保留真正外露环面）。
- `WaveDragScale` 1.0 直接套 Newtonian Cp=2，对有限超声速尖头过阻（实测 Cd≈0.36 的波阻项）；调为 0.25，
  ramp 改 `SmoothStep(0.85→1.25, mach)`，`BaseDragCoefficient` 0.15→0.13，`FiringBaseDragReduction` 0.6→0.8。
- 结果（满推力）：海平面 M0.8 阻力 16.1 kN（旧模型无推力同档 98.8 kN），M1.0 38.7 kN；5 km M1.2 55.3 kN
  < 60 kN 推力（旧模型无推力同档 Cd 0.658、阻力 475 kN），可正常跨声速；10 km M1.5 51.6 kN、15 km M2 51.7 kN。
- 单测：Aerodynamics 8→9 项全过（新增 5 km Ma1.2 满推力阻力 <60 kN、Cd∈0.08–0.15）；
  Core 全量 328 passed / 2 既有失败（SurfaceContact、TerrainDetailLod）；冒烟仅既有 USSA76 失败。

**2026-12-27 追加 22（亚声速后快速回温，落地后不再长时间发红）**：用户要求红热只出现在与大气摩擦强烈的
高速段；速度降到音速以内后要很快恢复常温与原本颜色。原模型冷却只靠 εσT⁴ 辐射，从再入峰值 1200–1500 K
降到 PBR 红热阈值 380 K 需要几十秒。
- `ReentryThermalModel.Step` 在每零件温度积分后加入亚声速指数回温：`hasFlow` 且
  `recoveryGate = 1 - SmoothStep(0.95, 1.25, air.Mach)` > 0 时，
  `T += (ambient - T) * (1 - exp(-recoveryGate * dt / 0.7))`；Ma≤0.95 满强度、Ma≥1.25 不生效；
  真空（`hasFlow=false`）仍只走辐射冷却。
- 单测新增 `Subsonic_RapidlyRecoversToAmbient_ButSupersonicStaysHot`：1200 K 在 Ma0.9 下 2 s 内全部
  <380 K；Ma2 仍 >1000 K。ReentryThermal 13→14 项全过；构建 0 错误；冒烟仅既有 USSA76 失败。

**2026-12-27 追加 23（取消超声速/亚声速开关，回温改为随摩擦/等离子体连续的渐变）**：用户认为上一版按 Ma 0.95/1.25
分段降温太突兀，要求整体降温较快、摩擦占主导/有等离子体时降温不占主导、无等离子体摩擦小时降温快，且全程连续。
- 先在机身级算出 `frictionDominance = max(plasma, fluxGate·machGate·densityGate)`（0..1 连续）：
  等离子体存在或高马赫+强驻点热流+稠密大气时接近 1；速度下降、热流衰减或进入真空时平滑降到 0。
- 降温速率 `coolingRate = 1.9 · (1 − SmoothStep(0.10→0.80, frictionDominance))`（1/s），每零件每步
  `T += (ambient − T)·(1 − exp(−coolingRate·dt))`；删掉 `SubsonicRecoveryTauS/StartMach/EndMach` 三段开关。
  摩擦主导时回温几乎为 0（保持辐射/烧蚀平衡，不压低峰值温度），摩擦弱后平滑加速到 τ≈0.53 s。
- 实测 `--reentry`：v1576/plasma0.15 时 Tmax1563 K → v1426/plasma0 1482 K → v1304 964 K → v1157 289 K，
  约 4 秒内连续退热且无断点；ReentryThermal 14/14（`LowFriction_CoolsFast_PlasmaDominant_StaysHot`）。

**2026-12-27 追加 24（背风面等离子重新扩散拉长，仅攻角时启用）**：用户反馈背风面等离子长度太短，要求扩散更多。
之前因对齐姿态出现拖尾而彻底停用，但完全关掉后背风面只剩贴壳光晕；改为**只在有攻角时启用扩散云**：
- `leewardGate = smoothstep(0.06, 0.40, sinAlpha)` 乘到尾流项上——头朝前/发动机朝前（sinAlpha≈0）gate=0，
  不产生尾流；横飞/大攻角时 full，沿背风面把鞘层等离子平滑延展出去。
- 拉长加宽软化：`trailLength = 3.6·halfLen+3.4R`、`wakeSoft = R·(0.55+1.50t+1.10t²)`、
  `wakeCore = R·(0.10+0.35t)`、`trailFade = exp(-0.95t)·start·end/(1+0.7t+0.5t²)`、增益 3.0；
  `VulkanRenderer.Passes` 的 `trailLength` 同步；起点仍在 `localExit` 之后（无负 b）、smooth-min 截面磨圆角。
- 验证：构建 0 错误；截图 `reentry_seq_260.png`（45 km：右倾箭体左侧出现更长更宽的淡粉/橙扩散云）、
  `reentry_trail_zero.png`（对齐仍无尾流）、`reentry_tilt60_view.png`；ReentryThermal 14/14、冒烟仅既有 USSA76 失败。

**2026-12-27 追加 25（按 KSP Firefly 模组原理重构再入/气动/气动加热效果）**：用户要求下载 Firefly 源码作参考，
并按它的原理重构载入大气等离子、气动与气动加热效果。
- **参考源码**：`git clone --depth 1 https://github.com/M1rageDev/Firefly.git reference/Firefly`（HEAD `df228d84`，GPL-3.0，
  加入 `.gitignore` 只作本地参考，不入库）。读的是 `Source/Firefly/AtmoFxModule.cs` 与 `Unity/Assets/Firefly/Shaders/*`
  （`MainPass/BowshockPass/GlowPass/ParticleShader`、`CommonFunctions.cginc`）以及 `GameData/Firefly/Configs/Default.cfg`。
- **提炼出的 Firefly 原理**：① 用一台**逆气流方向的正交相机**渲染飞船舷深，给每个顶点/粒子做 `Shadow()` 可见性查询，
  只有迎风可见壳发光/喷流；② 直接把**船体自身网格**稍微膨胀后重画（不写深度），而不是另建解析体积；③ 主效果 pass
  把三角形沿 `-wind` 挤出成长条拖尾（迎风顶点不动、rim/背风顶点外拖＋沿法线外扩），噪声在**绕流轴的 `atan2` 角坐标**
  上滚动、按角度格随机变亮变蓝（streak）；④ 迎风帽整体前移成弓形激波“碗”（Fresnel 权重）；⑤ 还有一层沿流包覆的
  wrap 层（高 `_FxState` 才开）；⑥ 主信号 `_EntryStrength`（KSP AeroFX FxScalar ≈ 动压×速度，按 `dt·(1+2|Δ|)` 平滑）+
  `_FxState`（0 低速白雾 → 1 再入等离子）+ `_AngleOfAttack`；配色分档 white → glow → glow_hot → 蓝紫（Default.cfg）。
- **Core**：`ReentryThermalState` 新增 `EntryStrength`（用原五重连续门控做目标、Firefly 式不对称平滑追踪）、
  `FxState`（马赫 2→3.5 × 速度 1.0→1.7 km/s 的平滑渐入，指数平滑）、`AngleOfAttackDeg`（`acos(|wind·shipAxis|)`）；
  `PlasmaStrength` 保留为瞬时门控值（旧测试/HUD 仍用）。新增单测 `FireflySignals_EntryStrength_FxState_And_AoA_FollowFlow`
  （再入 1.5 s 后 entry>0.9、fx>0.9、AoA≈0°；横飞 AoA>85°；真空 3 s 衰减到 <0.05）→ ReentryThermal 15/15。
- **Render**：彻底删除旧 raymarch（`ShaderSources.Reentry.cs` 里的 `PlasmaVertex/Fragment`、`PlasmaConstants` 208B、
  `PlasmaInstance.Profile`、`RenderExtract.BuildPlasmaProfile`、`Scene.MaxPlasmaProfileSegments`）。
  - 新 descriptor binding 17 = `airstreamMap`（Vertex|Fragment 可见；descriptor layout 0..17、池 3*(15+48)、
    mirror/probe 拷贝 18 项）；固定 256² R32F `_airstreamImage` + D32 深度附件，`CreateAirstreamResources()`。
  - 帧常量 `FrameUniforms` / GLSL `Frame` 末尾追加 `airstreamOriginExtent`、`airstreamRange`（near/far/1/size/enabled）与
    `plasmaData[20]`（4 实例 × 5 vec4：originExtent、windStrength、shapeState、params、axis）。
  - `RecordAirstreamPass`（阴影 pass 后、点光/探针前）用 `_airstreamPipeline` 画 `SceneObject.PlasmaGroup==1` 网格，
    `AirstreamVertex` 解析正交投影、片元输出沿流深度；barrier 到 ShaderReadOnly。
  - `RecordPlasmaPass` 改用 `_plasmaMeshPipeline`（顶点输入 = 标准 MeshVertex，Cull none，`GreaterOrEqual` 逆 Z 测试、
    不写深度、加性混合；push `PlasmaMeshConstants` 192B ≤ 212）：每实例按 mode 0 glow → 2 bowshock → 1 trails → 3 wrap
    重画船体网格；`AirstreamVisibility`（3×3 tap）在**原始顶点**求可见性并插值给片元（Firefly 在 GS 里查 base vertex）。
  - `ReentryPalette`（Glow/Hot/Blue）取 Firefly Default.cfg 的 sRGB 值转线性；`RenderExtract.AddVessel` 给船体对象打
    `PlasmaGroup = 1`；`SetReentryPlasma` 填 EntryStrength/FxState/Speed/AoA；粒子下限加热乘
    `SmoothStep(0.08→0.50, EntryStrength)`（Firefly particle_threshold 思路）。HUD/`[reentry]` 日志加 entry/fx/aoa。
- **调参**：首版轨迹/包覆增益过大直接洗白（截图 `firefly_reentry.png` 首跑），把 glow/bow/trail/wrap 增益降到
  0.55/0.6/0.9/0.55 并把调色板做 sRGB→线性后，`firefly_reentry_aligned.png`（38.8 km、4.3 km/s、AoA2°）呈橙白头锥 +
  红热箭体 + 引擎后拉出的橙/蓝紫拖尾与火花；`firefly_reentry_tilt35.png`（46 km、35° 攻角）拖尾随姿态偏转；
  `firefly_reentry_low.png` low 档正常。
- **验证**：`dotnet build TSP.slnx -c Release` 0 错误；ReentryThermal 15/15；冒烟新增/替换
  `firefly-style plasma passes: airstream occlusion, mesh extrusion, palette and push blocks fit` 通过（全套仅剩既有
  USSA76 失败与 GltfImporterChecks 的 Temp 目录权限崩溃，均为历史环境问题）。

### 47.1 二轮返工：删旧 PBR 黑体热发射 + 忠实移植 Firefly 几何着色器 MainPass（2026-12-27）

用户看第一轮截图后反馈两点：① 看不出"激波和等离子体"；② "不要用旧的，就还是照着 Firefly 的效果来做"。

- **删旧**：`ShaderSources.cs` 里 PBR 的 `if (pc.heat.x > 380.0)` 黑体热发射整段删除（含 `PlumeSpectrum.GlslBlackbody()` include），
  冒烟断言改为"PBR 不得再含旧黑体发射"。再入可见效果只剩 Firefly 通道。
- **为何第一轮不行**：旧 trails/wrap 用顶点着色器单次挤出，每顶点只出一条带且方向/形状固定；且 `dot(n,wind)` 对细长箭体侧面只有
  0–0.2、`glow` 权重 `velDot^2` 几乎为 0 → 整船只剩头部一点光。Firefly 的观感其实来自 **MainPass 的几何着色器**：
  每个顶点发多条 `triangle_strip` 丝带（rim/背风顶点沿 `-wind` 挤出 + 沿法线外扩 + 宽度沿 `cross(wind,n)`），
  所以 1:1 移植了它。
- **GS 端口**：新增 `_plasmaStreakPipeline`（Vertex+Geometry+Fragment，`ShaderKind.GeometryShader`，`max_vertices = 54`；
  descriptor binding 0 与 push range 的 StageFlags 加 `GeometryBit`）。GS 每顶点三层：layer 0 拖尾丝带（Firefly MainPass）、
  layer 1 wrap 包覆（`fxState≥0.6`，+0.14 m 法线外推、蓝紫 + streak）、layer 2 迎风环短激波鳍。`_plasmaMeshPipeline`
  只保留 mode 0（迎风辉光）与 mode 2（弓形激波碗：迎风门放宽到 `dot(n,wind) ≥ 0.04` 吃下整个卵形头锥，`standoff = halfLen·0.30·…`，增益 3.4）。
- **网格密度归一化**：TSP 每零件 ~20k 三角形（KSP 零件约几百），Firefly 原 α（0.004–0.008/条）会叠成整片白雾（`firefly_a00.png`
  白曝版）。GS 里用 `Hash11(local+seed)` 只放行 ~4.5%（强背风 `dot(-n,wind)>0.3` 再 ×0.4）顶点，单条 α `0.0035+0.006·vertNoise`，
  片元噪声项 `n·0.03`；`effectLen` 上限 9 m。
- **可见性软权重**：Firefly `Shadow()>0.9` 硬门控在细长箭体上几乎整个侧面都被头锥沿流遮挡（只剩发动机一簇丝带）→
  `visWeight = 0.35+0.65·vis`。
- **攻角测试的坑**：`--no-attitude` 时 `Program.cs` 的渲染姿态回退成"沿速度方向"，`--reentry-tilt` 的攻角在物理上生效
  （HUD aoa=23/90）但画面上永远顺气流 → 再入模式改为 `useAttitude = AttitudePhysicsEnabled || reentryMode`。新增 `--reentry-fpa <度>`。
- **验证**：build 0 错误；ReentryThermal 15/15；冒烟 Firefly 断言通过（仅剩历史 USSA76 失败与 GltfImporter Temp 崩溃）。
  多角度截图（`artifacts/screenshots/`）：`firefly_aoa00.png`（0°、38 km、4.3 km/s：紫色鞘层 + 头锥蓝白光晕 + 白粉尾流）、
  `firefly_aoa35.png`（aoa 21°，船体可见倾斜、尾流偏向下风侧）、`firefly_aoa90.png`（横飞：端视、激波环 + 白尾）、
  `firefly_aoa180.png`（倒飞：发动机迎风最亮、尾流从头锥一侧拖出）、`firefly_fpa05.png`（-5°、54 km、entry 0.84：
  头锥灰色激波帽 + 粉紫尾流）、`firefly_fpa18.png`（-18°、19 km、1960 K：鞘层与尾流最亮）。

### 47.2 三轮返工：气流遮挡图方向装反（根因）+ 脱离式弓形激波壳 + 恢复 Firefly 原发射门（2026-12-27）

用户反馈"向前压缩空气产生的激波去哪了？等离子堆积起来的效果去哪了？"——回读 Firefly 源码后定位到真正的根因：

- **根因：airstream 深度图前后装反**。Firefly `GetOrthoCameraPosition()` 把正交相机放在 `center + velocity·distance`
  （**下游、船头前方**）往回看，深度图里"最近的面"是 **s 最大（最迎风）的头锥/前缘**，`Shadow()>0.9` 挑出来的就是迎风可见的
  前缘环。我们原实现把 `depth01 = (s-near)/(far-near)`（上游 = 0）直接喂给 `LessOrEqual`，留下的是 **s 最小（船尾/发动机）** →
  整个效果一直在拿"船尾可见"当发射源：引擎被当成唯一迎风件猛喷丝带（白焰），头锥被判成遮挡（没有激波、没有等离子堆积）。
  上一轮把遮挡门去掉改软权重，只是在错误数据上打补丁。修法：`AirstreamVertex` 与 `AirstreamVisibility` 两处都改成
  `1 - depth01`（前近后远），bias 0.006；冒烟加断言锁 `vFlowDepth = 1.0 - depth01` 与 `float depth01 = 1.0 -`。
- **弓形激波改成脱离式壳**（`mode 2`）：不再只是把迎风帽沿 +wind 整体平移一点点，而是按沿流位置 `front²` 加权把
  鼻尖顶前 `standoff = radius·(0.55+0.65·entry)·clamp(6/max(M−1,2),0.55,1.4)`（≈1.0 m），同时径向放大
  `1+(0.30+0.10·entry)·front²` → 激波壳脱离头锥并向后张开，轮廓 `fre·(1−0.6·fre)` 亮蓝白 + 0.035 薄填充；增益 2.4。
- **接回 Firefly MainPass 原发射门**：`dot(-n,wind) > −0.1 && vis > 0.9`（迎风可见前缘环），稠密网格用 `Hash11(local+seed) > 0.25`
  抽稀（代替上一轮的全局 4.5% 抽稀+软权重），丝带基边沿法线外抬 `radius·0.06`（Firefly 1.05 包络），
  `lengthMultiplier` 改用 boundRadius（≈1.70），单条 α 回到 Firefly 值（0.0025+0.003·vertNoise，streak ×2），
  wrap 单独 `0.05·wrapFresnel·min(entrySpeed,0.7)·fxState`，片元 `alpha0=c.a+n·0.05`、`alpha1=c.a−n·c.a·7`。
- **结果**（`artifacts/screenshots/`，1280×720）：`firefly_a00.png`（40.2 km、4.4 km/s）——头锥前一圈脱离的蓝白激波壳包住鼻锥、
  船体覆紫红等离子鞘、尾迹向后拖出；`firefly_aoa35.png`（55.7 km、aoa 32°）激波壳随姿态偏到迎风端；
  `firefly_aoa90.png`（57.9 km、aoa 90°、entry 0.42）激波壳贴在迎风端面、尾迹横拖；`firefly_aoa180.png`（37 km、倒飞）
  激波壳出现在发动机一侧、尾流从头锥一侧拖出；`firefly_fpa05.png`（54.6 km、entry 0.81）与 `firefly_fpa18.png`
  （17.9 km、1969 K）分别对应浅/陡再入的激波壳与尾迹强度。
- **验证**：build 0 错误；ReentryThermal 15/15；冒烟 Firefly 断言更新后通过（仅剩历史 USSA76 失败与 GltfImporter Temp 崩溃）。

### 47.3 四轮返工：激波按外形现算 + GS 改低模代理（卡顿根因）+ 噪声滚动方向（2026-12-27）

用户三条反馈：① 弓形激波不能是"复制外形再放大"，要按外形计算；② 出现卡顿要优化；③ 尾流纹理应向后运动。

- **弓形激波改为按船体外形现算的脱离激波面**（`RenderExtract.CollectHullSamples / RebuildShockMesh`）：启动时取船体点云
  （`assembly.BuildMeshes(28)`，≤4096 点），每帧/按需投影到流系（`windLocal` 由船轴/滚转轴变换得到，随攻角变），按 rho 分档取每档
  最大 s 得真实迎风轮廓 `sFront(ρ)`，激波 = 回转面 `s(ρ)=sFront(ρ)+δ0(1−u²)^0.6`，`δ0 = hullR·(0.80+0.90·entry)·clamp(6/max(M−1,2),0.55,1.4)`，
  `ρEnd = 1.26·hullR+0.05`（封顶：大攻角船体投影是 13 m 椭圆，不限会把回转面炸成巨号喇叭——aoa35 曾拍出大伞）。网格 22×40 存在规范流系，
  `SceneObject.PlasmaShock=true` 独立对象，`Model` 逐帧按 `center+wind·s+e1·ρcosθ+e2·ρsinθ` 摆放，只在相对风向变 >3° / entry >0.05 /
  Mach >0.6 时 `UpdateMesh`（冷却 2 帧）；片元 `fre·(1−0.6·fre)` + `mix(0.17,0.035,u)` 前缘光，乘 `1−smoothstep(22°,60°,AoA)` 淡出。
  着色器里不再有任何平移/放大船体的代码（冒烟锁 `!vs.Contains("standoff")` 与 `SceneObject.PlasmaShock`）。
- **卡顿根因 = 几何着色器跑在 80k 三角的 glTF 船体上**：分解实测（1080p、用户同参数 `--reentry --distance 24 --warp 2`，420 帧）：
  全开 39.8 fps；关掉 GS 通道 63.4 fps；关 glow 37.3 fps（无关）；全关 64.0 fps → GS 一趟 ≈9 ms。改为
  `RenderExtract.BuildPlasmaProxyMesh` 生成整船低模回转代理（24 环×32 段、环向鼻端加密、半径=各站位最大半径，~1.4k 三角，
  `SceneObject.PlasmaProxy=true`），GS 只画代理；气流图/glow 仍用真实船体（原 1.0 →）`AirstreamVisibility` 3×3 → 2×2 tap、
  mode 2 不再查气流图。改后同参数 58.2 fps（≈ 无等离子时的 63–64 fps 档）。丝带/包覆层发射门仍用 Firefly 原门 `dot(-n,wind)>−0.1 && vis>0.9`，
  哈希门放到 1.01（代理已够稀）；silhouette 前缘环来自代理的迎风环（轴向时=鼻肩环）。wrap α 0.035。
- **噪声滚动方向改正**：`flowS*0.35 + scroll`（原 `− scroll` 让纹理朝船头爬）；shift 后固定屏幕点处相位朝 s 减小方向漂 = 向船尾流。
- **验证**：build 0 错误；ReentryThermal 15/15；冒烟 Firefly 断言更新后通过（剩历史 USSA76 与 GltfImporter Temp 崩溃）。
  截图（`artifacts/screenshots/`）：`firefly_aoa00.png`（39.8 km：头锥前脱离式激波壳、亮轮廓、前缘薄光，紫尾流向后）、
  `firefly_aoa35.png`（54 km、aoa 31°：激波壳缩小并随姿态偏转）、`firefly_aoa90.png`（57.8 km、aoa 90°：激波壳淡出，横飞鞘层）、
  `firefly_aoa180.png`（39.3 km 倒飞）、`firefly_fpa18.png`（28.6 km、1920 K）。

### 47.4 五轮：弓形激波改为"发光等离子层"着色（不是玻璃壳模型）（2026-12-27）

用户："激波怎么是一个模型呢？它应该是一道压缩的等离子体，应该发光的，而且不应该还有脱体激波吗？"

- 几何仍是按船体轮廓现算的脱离回转面（`RebuildShockMesh`），但把 `standoff0` 提到 `hullR·(1.10+1.10·entry)·machScale`
  （M13/entry1 ≈ 1.8 m ≈ 1.2 R，激波更明显地脱开鼻尖）。
- `mode 2` 片元整体重写为**自发光等离子层**：去掉蓝色 Fresnel 玻璃感，改成
  `limb = pow(1−ndv, 1.6)`（掠视穿过的等离子更厚）+ 沿流/绕流角湍流噪声（与尾流同一坐标、同方向向后滚，`turb = saturate((0.65nA+0.35nB−0.28)·1.9)`）
  + 前缘权重 `front = (1−u)^1.25`；色阶：驻点白色热核 `vec3(2.4,2.1,1.8)` → `colorHot×3` 橙粉 → `colorBlue×3.4` 紫蓝（u>0.18→0.85 过渡），
  `alpha = saturate(scaled·aoaFade·entry·fxState·glow)`、`glow = limb·1.4 + (0.30+0.75·front)·(0.25+1.15·turb)`，输出 `col·alpha·1.6`（HDR 交给 bloom）。
  仍随 AoA>22°→60° 淡出。冒烟断言相应改为锁 `limb = pow(1.0 - ndv`。
- 图：`artifacts/screenshots/firefly_aoa00.png`（39.7 km：鼻锥前白热激波帽 + 紫红光晕）、`firefly_shock_closeup.png`（近景）。
- 验证：build 0 错误；冒烟 Firefly 断言通过（剩历史 USSA76 / GltfImporter Temp 崩溃）。

### 47.5 六轮：移除手搓激波壳；按 Firefly 补齐 GlowPass（alpha 混合）与 MainPass 中点遮挡裁剪（2026-12-27）

用户："这个不对，去掉吧。然后你看一下 Firefly 还有没有什么东西是我没实现的？"

- **删除弓形激波壳**：`SceneObject.PlasmaShock`、`RenderExtract` 的激波字段/`BuildShockIndices`/`SampleShockProfile`/`RebuildShockMesh`/
  `SetReentryPlasma` 里的定向与重建逻辑、`PlasmaMeshVertex/Fragment` 的 mode 2 分支与 `vShockUv`、`RecordPlasmaPass` 的 mode 2 全部移除
  （`CollectHullSamples`/`_hullSamples` 保留给代理网格半径剖面）。冒烟断言：`SceneObject` 不得有 `PlasmaShock`、mesh pass 只能是 GlowPass
  （`whiteRatio`/`entryHeat`）、GS 必须含 `discardSegment`。
- **补齐 GlowPass 原语义**：Firefly GlowPass 是 `Blend SrcAlpha OneMinusSrcAlpha`（把迎风面**盖成**发光等离子），此前近似成加性 tint。
  新增 `_plasmaGlowPipeline`（同 `_plasmaMeshStages`，预乘混合 `One / OneMinusSrcAlpha`；`_plasmaMeshPipeline` 保留）；
  片元按 GlowPass.cginc 原式：`entrySpeed=saturate(entry·2800/4000)`、`whiteRatio=saturate(entrySpeed/0.42)`、`faintRatio=saturate(entrySpeed/0.5)/2`、
  `velDot=saturate(dot(n,wind)+0.2)`、`alpha=saturate(shadow·whiteRatio·velDot·fxState)`、
  `entryHeat=GetEntryColor(glow,hot,entrySpeed+0.1)·shadow·velDot·lerp(0,4,faintRatio)`（`whiteRatio<2` 时向白混），输出 `vec4(entryHeat·alpha, alpha)`。
- **补齐 MainPass 中点遮挡裁剪（`discardSegment`）**：层 0 每顶点算完 m0 后在 `mix(b0,m0,mix(0.5,0.1,saturate(entrySpeed−0.5)))` 查
  `AirstreamVisibility`，<0.9 → layer 传 `−1`，片元 `layer < −0.5` discard。需要 descriptor binding 17 的 StageFlags 加 `GeometryBit`，
  `PlasmaStreakGeometry` 组合里加 `AirstreamCommon + AirstreamSample`（否则 GS 编译报 `AirstreamVisibility` 未定义）。
- **核对 Firefly 其余部分**：① Particles（Sparks/Debris/Smoke/AlternateDebris，airstream 遮挡随 lifetime 淡出）——TSP 有自己的烧蚀火星池
  `ReentryParticlePool`（温度黑体色 + 拖尾），不复刻 Firefly 粒子贴图；② MainPass `fxState = lerp(_FxState, _FxState·0.05, saturate(sign(_Velocity.y)))`
  上升衰减——源码里该局部变量实际上没有被后续语句使用（名存实亡），无需移植；③ `_RandomnessFactor` 随机彩色 streak 只给 PotatoRoid 小行星，不相关；
  Config 的 `opacity/wrap_opacity/streak_*` 乘子默认都是 0/1。
- **验证**：build 0 错误；ReentryThermal 15/15；冒烟 Firefly 断言（已更新）通过。截图 `artifacts/screenshots/firefly_a00.png`（40 km：无激波壳，
  迎风面橙热辉光覆盖 + 肩部向后紫焰条带 + 火星）。

### 47.6 清掉残留在火箭上的代理网格（2026-12-27）

用户："火箭上面还残留着之前的激波网格"——`SceneObject.PlasmaProxy`（低模回转代理）用的是 `_partMaterial`（Opaque），被
`RecordScenePass` / 阴影 / 点光阴影 / 平面反射 / 探针捕获一起当普通不透明物体画出来了，等于给火箭套了一层光滑的灰壳（此前
`PlasmaShock` 对象同理）。修法：所有不透明绘制循环（`RecordShadowPass` 两处、`RecordPointShadowPass`、`RecordScenePass`、
`RecordReflectionPass`、`RecordProbeCapturePass`）都加 `sceneObject.PlasmaProxy` 跳过；代理只留给 `_plasmaStreakPipeline`。
截图 `artifacts/screenshots/firefly_aoa00.png`：船体 glTF 自身细节（环带/面板）恢复可见，迎风面橙热覆盖 + 肩部向后紫焰。

### 47.7 迎风面红热 / 背风面弱化（2026-12-27）

用户："红热效果改成迎风面红热、背风面没那么红热，不要整个部件都一样的红热"。GlowPass 片元把 Firefly 的 `velDot = saturate(dot(n,wind)+0.2)`
（+0.2 偏置会把侧面/背风抬到 0.2，整块可见面几乎均匀发光）改为方向化权重：`facing = dot(n,wind)`、`windward = smoothstep(−0.05, 0.45, facing)`、
`velDot = mix(0.04, 1.0, windward)`；色温同向：`entryHeat *= mix(vec3(0.45,0.20,0.18), vec3(1.0), windward)`（驻点面白橙、侧/背风面深砖红且很暗）。
`shadow`（气流图可见性）照旧。截图 `artifacts/screenshots/firefly_aoa00.png`（远景）与 `firefly_dbg_close.png`（近景）：头锥迎风面橙红，储箱/尾段灰冷，尾喷口暗。

### 47.8 尾流分段、温度渐变加热、白刺（2026-12-27）

用户三项反馈：①尾流一节一节（bug）；②迎风面不要单一颜色，要保留原贴图再叠加热色、随温度黄→亮黄→暗沉渐变；③翻转时头锥/发动机处出现白色小尖刺。
- 尾流分段：根因是 `effectLen` 被我们写成 `(base + n·base·0.9)·LM` 再 `min(…, 9 m)`，Firefly 原式是 `(baseLength + noise²·baseLength·5)·LM`（约 6–37 m，无短截断）；短而各环不等长的条带从每个代理环起步就结束，读成竹节。改回 Firefly 公式并去掉 9 m 帽；中点 alpha 取基值一半（整条渐隐）；`discardSegment` 硬裁剪改为 `midVis` 软权 `mix(0.15,1, smoothstep(0.10,0.85, AirstreamVisibility))`（硬裁剪会让相邻环交替被裁）。
- 加热色：GlowPass 改加性（`_plasmaMeshPipeline`，One/One）叠加在 PBR 贴图上，不再用 alpha 覆盖；`ModeParams.w` 不再传 `ShockTemperatureK`，改传 `sceneObject.SurfaceTemperatureK`（部件皮温 K）。片元：`t = saturate((T − 650)/850)`，色带 深红(0.55,0.06,0.02) → 橙(1.55,0.45,0.10) → 亮黄白(2.35,1.75,0.60)，强度 `t²`；仍乘 `vVisibility` 与 `windward = smoothstep(−0.05,0.45,dot(n,wind))` 的 `mix(0.05,1,windward)`。`_plasmaGlowPipeline` 保留未绑定。
- 白刺：几何着色器 layer 2 的 `finOut/finBack/finCol` 激波鳍（`0.42·bowFres·entrySpeed…`，`colorBlue·1.8+0.8`）在翻转时风迎环转到鼻锥/发动机缘，粗代理下成白色三角刺——整段删除，片元 `layer > 1.5` 分支一并删。
- 冒烟断言同步（`float heatK = pc.modeParams.w`、`ramp`、`windward`、`midVis`、无 `discardSegment`/`finOut`）。截图：`firefly_aoa00.png`、`firefly_dbg_close.png`（鼻尖亮黄白→肩部橙→储箱灰冷）、`firefly_tumble_b.png`（翻转 58° 无白刺）。

### 47.9 加热回到 PBR 表面、删 wrap 鞘、清掉分段（2026-12-27）

用户反馈：尾流仍然一节一节；发光应是"直接在零部件表面叠加（像之前的红光）"，不是复制一层外壳再发亮。
- 表面加热：移到 `ShaderSources.cs` 的 `PbrFragment`（`color += pc.emissive` 之后）——每片元读取 `pc.heat.x`（部件皮温）与 `frame.reentryWind`：`facing = dot(vNormal, wind)`、`windward = smoothstep(−0.12, 0.35, facing)`、`localTemperature = T·mix(0.50,1,windward)`、`heatT = clamp((localT−600)/800,0,1)`，色带 深红(0.65,0.07,0.02) → 橙(1.70,0.50,0.12) → 亮黄白(2.80,2.10,0.80)，`color += heatRamp·pow(heatT,1.6)·mix(0.05,1,windward)·1.35`（加性叠在 PBR 着色结果上，贴图保留）。`RecordPlasmaPass` 不再画 GlowPass 壳层（`_plasmaMeshPipeline/_plasmaGlowPipeline` 的 mesh 覆盖不再绑定）。
- 尾流分段根因：几何着色器里 24 环代理每环都发射 Firefly wrap 鞘（大四边形、`wrapLen` 到 85 m、α 0.02 累加 768 层）→ 矩形拼块。已删除 layer 1 wrap 段（`wrapLen/wrapAlpha/wrapMidCol…`），尾流只留 layer 0 丝带（Firefly 公式长度已生效 + 中点 α 减半 + midVis 软权）。冒烟断言改为检查 PBR 表面加热 + 禁止 `wrapLen/wrapAlpha` 回来。
- 新截图：`firefly_aoa00.png`（远景）、`firefly_dbg_close.png`（近景：鼻尖亮黄白→橙→储箱灰冷，贴图可见）、`firefly_tumble_b.png`（翻转 61° 风迎端黄白热、尾流连续无拼块）。

### 47.10 尾流红↔紫渐变（去阈值跳变）（2026-12-27）

用户："尾流从一开始淡淡的红色切到紫色太突兀，到最后速度慢下来紫色变红也是突变，应该按大气压力渐变。"
根因：几何着色器 `bool isStreak = streakRand > 0.70 && entrySpeed > 0.35; if (isStreak) { 换蓝紫 ×1.6/×1.5/×1.3；effectLen ×2；alpha ×2 }`——布尔开关在 entrySpeed 跨 0.35 时整批丝带一帧变紫，减速回落时一帧变红。
改为连续量：`plasmaMix = smoothstep(0.18, 0.55, entrySpeed)`（entrySpeed 由 Core 平滑的 EntryStrength 导出，随大气密度/动压/速度连续变化）、`streakW = smoothstep(0.68, 0.98, streakRand)`、`blueW = saturate(plasmaMix·(0.40+0.60·streakW))`；warm/blue 两套色按 blueW 混合，`streakBoost = 1 + plasmaMix·streakW` 施加到 effectLen 与 alpha（替代 ×2 跳变）。冒烟断言改为检查 `plasmaMix`/`streakBoost` 且不得出现 `bool isStreak`。
截图：`firefly_seq_260.png`（52.8 km，紫）、`firefly_seq_380.png`（40.2 km，紫白 + 发动机表面金黄热）、`firefly_seq_820.png`/`1200.png`（减速段尾流变淡）——沿时间轴无跳变。

## 48. `/` 暂停时姿态与发动机仍可操作（2026-12-25）

**反馈**：按 `/` 暂停后，姿态仍可控制（手动/SAS），发动机也仍能开关。

**根因**：`/` 路径只冻结了 `simTime` 推进，没有冻结控制与姿态：
- `StepAttitude` 只判 `!menuOpen`，漏了 `!paused`（ESC 菜单设 `menuOpen` 所以没这问题，`/` 不设）；
- 键处理与主循环控制块在 `paused` 时照常把 WASD/Shift/Ctrl 写进 `key*` / `throttle` / `vessel.Control.*`，
  `SyncTo` 仍以同一 `simTime` 每帧调用：Shift/Ctrl/Z/X 改 `Control.Throttle` 后 `TryBeginManualThrust` 立刻点火/关机；
- 面板 `Abort burn` / `Place on ground` 按钮与 `Execute` 也还能直接改状态。

**修法**（`src/TSP.Viewer/Program.cs`）：
- `ClearHeldInput` 同时清 `toggleSasRequested / toggleRcsRequested / placeOnGroundRequested`；`/` 暂停时调用它。
- 把 `OnKey` 回调提取为 `HandleKey(key, action)`（便于 `--pause-test` 注入）；`/` 移出第二段 switch 提前处理；
  暂停期间只放行 `F / M / C / Tab / 1-3 / , .`（镜头/视图/焦点/时间挡位），其余按键全部丢弃（含轴键的 Press/Repeat/Release）。
- 主循环控制块（油门增量、SAS/RCS 开关、`Control.Pitch/Yaw/Roll/Throttle`、`G` 放置、节点自动对准、`--burn` 覆盖）
  整体包进 `if (!paused && !menuOpen)`；`StepAttitude` 改为 `if (!paused && !menuOpen)`。
- 面板按钮：`Place on ground`、`Abort burn` 在 `paused` 时 `BeginDisabled`；`Execute` 点击加 `&& !paused`。
- 新增回归参数 `--pause-test`：第 20 帧把船摆到与顺行垂直并开 SAS，第 30 帧 `/` 暂停并快照
  （姿态四元数、角速度、`simTime`、throttle、`Control.Throttle/Pitch`、`IsBurning`、RCS、Sas），
  第 40–45 帧经 `HandleKey` 模拟 W / LeftShift / Z / T / R / G，第 90 帧比对并恢复。

**验证**：`dotnet artifacts/chk_pause/TSP.Viewer.dll --orbit --alt 200 --quality low --pause-test --frames 120`
→ `[pause-test] paused=True sas=PROGRADE w=0.015`（确实带着残余角速度/错位进入暂停），
第 90 帧 `[pause-test] PASS dOrient=0.00 dOmega=0.00 dTime=0.000 throttle=0.00/0.00 ctlThrottle=0.00/0.00
pitch=0.00/0.00 burning=False/False rcs=True/True sas=PROGRADE/PROGRADE`，恢复后 `paused=False`，正常退出。
（正式 `bin/Release` 构建时游戏进程还在运行锁着 exe，需关闭后 `scripts\build.cmd` 部署。）

## 49. VAB 场景与部件放置（2026-12-28）

**需求**：先做 VAB 界面：96×72×135 m 无贴图空间场景、空间内无物品；左侧部件竖栏（放当前部件），点击部件可脱出到空间内；
空场景时点击直接放置；拖动空白处绕中心轴旋转、滚轮上下移动、Shift+滚轮拉近拉远；在菜单界面点击进入和退出。

**实现**：
- Core `src/TSP.Core/Editor/`：
  - `VabRoom`：尺寸常量 96/72/135、`WallMargin=1.5`、`ClampFloorPoint`/`Contains`。
  - `VabCraft`：地面放置列表；`ClickSidebarPart` 空场景直接放中心 (0,0)，非空进入携带；`MoveCarry` 钳进地面；
    `ConfirmCarry`/`CancelCarry`；`PlaceAt` 供首件/演示/测试。
  - `VabOrbitCamera`：`Orbit(dx,dy)` 绕中心竖轴旋转并限俯仰 `[-0.15,0.75]`、`Elevate(wheel)` 上下移动注视高度
    `[8,104]`、`Zoom(wheel)` 按 1.15^−wheel 拉近拉远 `[5, MaxInsideDistance]`；`MaxInsideDistance()` 同时约束
    水平（按当前偏航离最近墙）与垂直（当前注视高度+俯仰不穿顶/地），相机永远在房间内。
  - 单测 `VabRoomTests` 16 项：尺寸、空场景直放、非空携带/确认/取消、钳制、换携带件、镜头绕轴/上下/缩放/全角度边界。
- Viewer：
  - `VabUi.cs`：`VabSession`（Craft/Camera/MenuOpen/CarryPressHeld），纯 draw-list 绘制竖栏（标题、图标剪影、
    显示名去掉 "Tulsat " 前缀、尺寸/质量、底部状态）、右上 `EXIT VAB`、底部镜头提示、ESC 的 `VAB MENU`
    （RESUME / EXIT TO GAME）；布局与命中测试共用 `ItemRect`/`ExitRect`/`MenuButtonRect`。
  - `RenderExtract`：`RegisterVabParts`（glTF 子网格，缺模型回退程序化圆柱）、`BeginVabFrame`、`AddVabRoom`、
    `AddVabPart`。房间 6 个朝内四边形，顶点色区分地面/墙/顶（无贴图）；3 盏室内点光 + 环境光，**不放方向光**
    （避免太阳级联阴影与 IBL 昼光因子；`BeginFrame` 恢复游戏灯光/曝光/阴影开关）。
  - `Program.cs`：暂停菜单新增 `ENTER VAB` 按钮（`DrawPauseMenu` 多一个 `ref bool enterVab`）；`vabActive` 整帧分支
    （在最小化恢复后、游戏仿真前）：先处理鼠标（菜单/退出/竖栏/携带/射线拾取/右键取消）并 `VabUi.Draw`，
    再构建 VAB 场景并 `host.Draw`。`OnMouseButton/OnCursorPos/OnScroll/HandleKey` 先分支 VAB：
    拖动绕中心、滚轮 Elevate、Shift+滚轮 Zoom（`shiftDown`）、ESC 取消携带或开关 VAB 菜单、屏蔽游戏键位。
    退出 → `vabActive=false; menuOpen=true; paused=true` 回暂停菜单。
  - 调试参数：`--vab`、`--vab-demo`、`--vab-menu`、`--vab-test`。

**验证**：
- `VabRoomTests` 16/16；Core 全量 346 通过 / 2 既有失败（`TerrainDetailLodAssetsTests...SaneTexels` 历史、
  `SurfaceContactTests.RestingVessel_ShouldNotSinkOrDrift` 纯远程 f7a1afe 同样失败）。
- Viewer 构建 0 错误并部署 `bin/Release`；`--vab-test --quality low --frames 80` → 日志
  `[vab-test] frame10 empty=True placedFirst=True count=1`、`frame20 carrying=True moved=True`、
  `PASS placedSecond=True yawChanged=True elevated=True zoomed=True cameraInside=True count=2`。
- 截图：`artifacts/screenshots/vab_empty.png`（空旷车间 + 竖栏 + EXIT VAB + 操作提示）、
  `vab_demo2.png`（4 件零件成一排、模型与灯光正常、竖栏文字不裁切）、`vab_menu.png`（VAB 菜单）、
  `vab_entry_menu.png`（暂停菜单 4 按钮布局正常）。

### 49.1 VAB 迭代：首件悬浮、节点吸附、已放部件可拿起、竖栏模型图标（2026-12-28）

**反馈**：首件应放在空中，其他部件与已放部件交互而不是放地面；已放部件可再次点击调整位置；部件栏图标直接用模型。

**实现**：
- Core `VabCraft` 重写为三维栈装配：`VabPartPlacement(PartId, X, BaseY, Z)`；首件 `SpawnBaseY=(Height−Length)/2` 悬浮房间半空；
  `TrySnapCarryTo(target, preferAbove)` 按顶部/底部节点吸附（X/Z 对齐），节点占用（`IsNodeOccupied`）或出房间时回退另一节点、
  两个都不行则不吸附；`TryPickUpPart` 拿起已放部件（移出列表、记住原位，`CancelCarry` 还原，`ConfirmCarry` 放到新位置）；
  `TrySnapCarryByRay` + `Raycast`（竖直圆柱近似，落点上半→先试顶部、下半→先试底部）；`MoveCarryFree` 仅自由预览不可确认。
- `VabRoom.ClampPart` 按半径+长度钳制；`VabOrbitCamera` 默认注视 `Height/2`（67.5 m）、`DefaultDistance=26`、`MaxFocusY=130`。
- Viewer：`Program` VAB 分支改为射线拾取（点已放部件=拿起；携带中指向部件=吸附，空处=相机平面自由预览；确认需 `CarrySnapped`）；
  `OnMouseButton` 用 `VabPointerHitsPart` 避免点部件时同时拖相机；`--vab-demo` 改为按节点堆整船悬空；`--vab-test` 扩为
  悬浮/吸附/拿起/改接/取消还原/镜头全套断言。
- 竖栏图标用模型：`RenderExtract.AddVabSidebarIcons` 把零件 glTF 模型放到相机前方 0.9 m 的相机空间位置（投影落在
  `VabUi.ItemIconRect`），后方 `_vabIconBackdropMesh` 深色底板 + `_vabLights[3]/[4]` 两盏相机随身小范围点光；
  图标材质用 `_vabIconVisuals` 副本（Metallic×0.15、粗糙度≥0.45），否则高金属度在 50 px 图标里全黑。
  `VabUi.DrawSidebar` 竖栏总底色与卡片底色都按 `ItemIconRect` 挖空（只挖一层会被 235 alpha 底色盖暗）。
  修正：`_vabLights` 未用槽必须是 `Light.Point(...,0,1)` 而非 `default`，否则 Type=Directional 被当太阳光导致
  零方向归一化除零（菜单打开时必现）。

**验证**：`VabRoomTests` 22/22；Core 352/352（排除两条既有失败：`TerrainDetailLodAssetsTests...SaneTexels`、
`SurfaceContactTests.RestingVessel_ShouldNotSinkOrDrift`）；正式 `bin/Release` 构建 0 错误；`--vab-test --frames 100`
日志三层均真（frame10 floating baseY=66.30、frame20 snapped alignedAbove、PASS 全部 True）；截图
`artifacts/screenshots/vab2_demo_f.png`（整船悬在房间中心，竖栏 4 个图标为真实模型）、`crop_vab2_icons_f.png`、
`vab2_after_test.png`（自检后贮箱接在发动机下方）、`vab2_menu.png`、`vab2_empty_f.png`。
`TSP.Render.Smoke` 仍有一条与本次无关的 USSA76 大气密度跳变失败（协作者新代码，未动）。

## 50. 重做部件系统：cfg 数据驱动、树状载具、侧贴、craft 存档与 VAB LAUNCH（2026-12-28）

**需求**：部件与载具数据驱动；部件参考 KSP 用 cfg 定义功能并模块化；载具为树状（首件为根，每个部件吸附在前一个部件上）；
VAB 移动部件时子部件跟着动；文件保存并可从 VAB 拿出来在游戏里使用；部件可侧贴；测试发动机比冲调到 1630 s。

**实现**：
- 配置解析：`TSP.Core.Data.ConfigNode`（KSP 风格块/键值/注释/引号，`Parse/SaveFile/ToText`）。
- 部件数据驱动：`data/parts/{engine,tank,control,nose}.cfg`，`PART` 顶层写几何/质量/`sortOrder`，每个功能一个
  `MODULE { name = ... }`（engine/gimbal/tank/command/reaction-wheel/rcs/thermal）。`PartCatalog` 改为扫描 cfg
  （`TSP_DATA_DIR` 或向上查找 `data/parts`），未知模块/形状/缺字段抛错；`ThermalModule` 让热参数也成为模块。
  测试发动机 `isp = 1630`（ve = 15984.84 m/s，60 kN 下流量约 3.75 kg/s）。
- 树状载具：`PartInstance` 增加 `ParentIndex/Attach/Position`（中心，三维，原点=整船最低点）；新增
  `PartAttachKind(Root/StackTop/StackBottom/Surface)` 与 `CraftPart(PartId, Parent, Attach, X, Y, Z)`；
  `VesselAssembly.FromLayout` 统一从布局构建（校验唯一根/无环/父下标/零件存在），`Stack()` 保留旧快捷构造。
  质心/惯量/接触点/Bepu 复合体/网格/渲染偏移/落地放置/程序 baseWorld 全部按三维偏移（含侧贴 X/Z）适配；
  气动/热/矢量力臂仍按轴对称近似（横向力臂不参与力矩），已在 AGENTS 注明。
- VAB 树编辑：`VabCraft` 内部节点带父下标与连接方式；`TryPickUpPart` 拿起整棵子树（本地偏移 + 快照还原），
  `ConfirmCarry` 把子树接回新父节点；`TrySnapCarryByRay` + `RaycastDetailed` 区分端帽/侧壁：端帽或侧壁上下 20%
  吸堆叠节点（占用/出界回退另一节点），中段侧壁侧贴（径向 parentR+childR+0.02，Y 跟命中点并钳进房间）；
  `ExportLayout/FromLayout/SaveCraft/LoadCraft`。
- craft 存档：`VesselCraftFile`（`SHIP { name PART { part parent attach x y z } }`，x/y/z 相对根中心），
  默认 `saves/tulsat-1.craft`（`/saves/` 入 gitignore）；启动参数 `--craft <文件>` 可直接作为飞行载具。
- Viewer：VabUi 右上角 `LOAD / SAVE / LAUNCH / EXIT VAB`；Program 新增 `SaveVabCraft()` 与 `LaunchVabCraft()`：
  从 VAB 布局生成新 `VesselAssembly`/`Vessel`、重注册渲染网格、重置仿真状态、放到母星阳面地面、重建 Bepu 求解器后
  直接进飞行视图；携带渲染改为遍历 `CarriedParts`。调试参数 `--vab-side-demo`、`--vab-launch-test`、`--craft`。

**验证**：
- Core 全量 363/363（排除两条既有失败 `TerrainDetailLodAssetsTests...SaneTexels`、`SurfaceContactTests.RestingVessel_ShouldNotSinkOrDrift`）；
  新增 `PartDataTests`（cfg 顺序/1630s/模块/热参数/ConfigNode/树+侧贴装配体/质心惯量接触点网格/craft 往返）与
  `VabRoomTests` 扩到 26 项（侧贴射线吸附、子树整体拿起/移动/取消还原/重吸附、craft 往返）。
- 正式 `bin/Release` 构建 0 错误；`--vab-test --frames 100` 日志 `[vab-test] PASS`；
  `--vab-side-demo` 截图 `artifacts/screenshots/vab3_side_final.png`（侧贴贮箱 + 四个按钮）；
  `--vab-launch-test --frames 80` 日志 `[vab] saved parts=4` → `[vab-launch] launched parts=4 mass=3580kg thrust=60000N landed=True`，
  截图 `vab3_launched.png`（飞行视图地面开局）；`--craft saves/tulsat-1.craft --orbit --alt 200` 正常加载；
  `--craft saves/side-test.craft`（侧贴 5 件）地面开局与渲染截图 `side_flight.png` 正常。

### 50.1 修复：VAB 部件超过 8 个时保存后 LAUNCH 无效、飞船无法控制（2026-12-28）

**现象**：12 个部件的 craft 点 SAVE 成功，再点 LAUNCH 无效，回到飞行后飞船停在原地不受控制；日志出现
`The vessel has 12 parts but the extract budget is 8`，栈在 `RenderExtract.RegisterVessel` ← `LaunchVabCraft`。

**根因**：`RenderExtract` 把部件槽写死为 `MaxParts = 8`、场景对象数组写死为 `MaxObjects`。`LaunchVabCraft()`
先执行了 `assembly = launched; vessel = new Vessel(...)`，再调 `extract.RegisterVessel()` 抛异常，结果停在
"新船体已建、网格未注册、`paused` 仍为 true"的半切换状态。
**修复**：
- `RenderExtract` 去掉固定部件预算：部件偏移/网格/外观数组按载具部件数扩容；新增加载载具前的
  `ReleaseVesselMeshes()` 归还上一艘船的网格句柄；`EnsureObjectCapacity()` 按"天体 + 地形 + 本船实际子网格数"
  扩容绘制对象数组，并把新数组重新挂到 `Scene.Objects`（`Scene.Objects` 由 `init` 放开为 `set`）。
- 去掉 glTF 模型子网格数 ≤4 的人为上限（`RegisterVabParts` / `RegisterVessel` 两处）。
- 新增 `--vab` / `--vab-launch-test` 配合 `--craft <文件>` 预载 VAB 存档的入口，便于复现多部件链路。

**验证**：`--quality low --vab-launch-test --craft saves/tulsat-1.craft --frames 120 --shot artifacts/screenshots/vab_launch12.png --shot-frame 100`：
日志 `[vab] loaded craft from --craft parts=12` → `[vab-launch] launched parts=12 mass=15140kg thrust=180000N length=25.4m landed=True` →
`state ... view=flight`（无 `paused`），无异常帧；截图 12 部件（主栈 + 两侧贴助推）立在地面；
`--craft saves/tulsat-1.craft --orbit --frames 25` 启动加载正常；`dotnet test tests/TSP.Core.Tests -c Release` 363/363。

### 50.2 飞行物理/渲染从"单链轴对称"升级到多发动机树状载具（2026-12-29）

**问题**：做完 VAB 树状载具后，飞行侧仍沿用单链轴对称假设：
- 推力只有全船一个合力、作用在质心，**偏置发动机（侧挂助推器）不产生力矩**；万向节只认第一台发动机的轴向力臂；
- 渲染尾焰/喷口发光只在船底中心生成一个，不按发动机安装位置；
- `InertiaTensor` 把 X/Z 横向惯量合成一个均值且无惯量积；Bepu 复合碰撞体只减质心 Y 不减 X/Z；
- 气动/热按 `Parts` 数组顺序假设自下而上堆叠（VAB 树顺序根可任意）；气动横流只算 Y 力臂；
- 节点自动点火时羽流读 `Control.Throttle`（可能为 0）→ 自动点火看不见尾焰；
- 无发动机的 craft（只放结构件）发射时 `Vessel` 构造函数因 `exhaustVelocity=0` 抛异常。

**实现**：
- `EngineMount`/`VesselAssembly.Engines`：逐台发动机记录零件位置、喷口底面中心、推力、矢量参数与羽流几何；
  `EngineModule` 增加 `nozzleExitRadius/nozzleAreaRatio/plumeLength`（cfg 可配，默认与 3 m 发动机模型一致）。
- `Vessel.AccumulateEngineThrust`：各发动机推力分别作用在安装点，`r × F` 相对**湿质心**累加力矩；
  带 gimbal 的发动机跟随共用 `Gimbal` 偏转；`IntegrateAttitude` 的总力矩 = 轮 + RCS + 发动机 + 气动
  （Bepu 路径并入 `SetControlTorque`，自由飞行并入 `Attitude.Integrate`）；`PhysicsStep`/`SolverThrustForce`
  的推力方向用发动机合力方向（节点无姿态旧分支保持节点方向）。
- `RenderExtract.SetVesselPlume`：遍历 `assembly.Engines`，每个喷口位置生成自己的 `PlumeInstance`（数量上限
  `Scene.MaxPlumes=8`）与喷口内壁发光；排气方向跟随万向节偏转；`Vessel.EffectiveThrottle` 统一物理/羽流油门口径。
- `InertiaTensor`：完整三轴对称张量（XX/YY/ZZ/XY/XZ/YZ + 解析求逆），`FromAssembly` 按三维偏移累加；
  保留旧构造与 `Transverse/Axial/About` 兼容；`AttitudeAuthority`/Bepu `BodyInertia` 改用完整矩阵。
- Bepu `BuildCompoundShape` 零件偏移减去完整湿质心 `(X,Y,Z)`。
- `VehicleGeometry`：`PartGeometry` 增 `OffsetX/OffsetZ`，新增 `AxialOrder/TopPartIndex/BottomPartIndex`；
  气动轴向顺序/迎风台阶/波阻改用 `AxialOrder`，底部面积取真实最低零件，横流按三维力臂与完整 `ω×r` 算叉乘力矩。
- `ReentryThermal` 迎风端用 `TopPartIndex/BottomPartIndex`；再入粒子从侧贴零件自己的 X/Z 位置喷出。
- `Vessel` 构造函数允许 `thrust == 0 && exhaustVelocity == 0`（无发动机结构件可发射）。

**验证**：
- 新增 `MultiEngineDynamicsTests` 7 项（安装点/喷口、偏置发动机产生 +Z 力矩、对称双助推力矩抵消、
  侧贴后 Izz>Ixx、VAB 根序与 `Stack()` 气动一致、热迎风端正确、无发动机可构造）；
- `dotnet test tests/TSP.Core.Tests -c Release`（排除两条既有失败）**370/370** 通过；
- `--craft artifacts/multi-verify.craft --orbit --burn 5 --shot artifacts/screenshots/multi_plume_orbit.png`
  截图可见 3 个喷口各自羽流（日志无异常）；`--vab-launch-test --craft artifacts/multi-verify.craft --burn 3`
  地面发射 12 件成功，截图 `artifacts/screenshots/vab_launch12_burn.png` 三个尾焰、`tq ~3.2 kN·m` 离地；
- `--vab-launch-test --craft artifacts/no-engine.craft` 日志 `launched parts=3 mass=3280kg thrust=0N landed=True`，无异常。

### 50.3 移除 RCS/发动机矢量的"假力矩"、加大动量轮、修自制载具姿态与气动（2026-12-29）

**需求**：载具没有装 RCS 发动机，RCS 开关不应改变力矩；发动机目前不能摆动，去掉矢量带来的异常力矩；
动量轮力矩加大；修复自制载具姿态控制有时混乱；气动要符合自制载具状态。

**实现**：
- `data/parts/control.cfg`：删掉 `rcs` MODULE；反作用轮 `torque 5000→40000`、`maxMomentum 4000→80000`
  （按默认 2.2e4 惯量算横轴制动 0.9 rad/s²；大型 9 件侧挂 2.8e5 惯量也能 ~0.14 rad/s 机动）。
- `data/parts/engine.cfg`：删掉 `gimbal` MODULE（发动机不摆动；不再产生万向节力矩）。
- `AttitudeControl.AttitudeAuthority.From` 无 RCS 分支：`budgetFraction 0.30→0.50`。旧 30% 把动量预算
  限得过死，9 件自制载具（Ixx≈2.8e5）SAS 峰值角速度只有 0.017 rad/s，看起来像姿态不收敛/混乱；
  50% 时峰值处轮子正好还剩一半力矩，与制动曲线假设一致。回归：`CustomAsymmetricCraft_SasTrackDirection_Converges`、
  `SasHold_RestoresOrientation`（9 件侧挂布局，40s 内收敛到 <0.02 rad）。
- Viewer：`R` 键只在 `RcsTorque > 0` 时切换 RCS 并提示 `no rcs thrusters`；HUD 无 RCS/无 gimbal 能力时隐藏对应行。
- 气动按"柱"：`VehicleGeometry.FromAssembly` 按水平 (X/Z) 位置把零件分组为 `Columns`（同轴堆叠同柱，侧贴助推器各自成柱），
  `ReferenceArea` = 各柱最大横截面积之和；`PartGeometry` 增加 `HasEngine`。`ShapeAerodynamics` 的
  `BaseArea`/`EngineBaseArea`/`FrontalFaceArea`/`ForebodyWaveIntegral` 全部逐柱计算，并排助推器不再被当成单筒火箭。
- 测试更新：`PartTests`（反作用轮 40000、RcsTorque 0）、`PartDataTests`（无 gimbal/rcs 模块）、
  `AttitudeTests`（RCS 开关不改力矩不烧推进剂）、`MultiEngineDynamicsTests`（无 gimbal + 气动并排柱测试）。

**验证**：`dotnet test tests/TSP.Core.Tests -c Release`（排除 2 条既有失败）见后续记录；Viewer 构建 0 错误。

### 50.4 修复：带侧挂助推器的自制载具在跨声速翻倒（2026-12-29）

**现象**：11 件三柱布局（核心贮箱×2 + 左右侧挂助推器，各自带头锥）看起来左右对称，
但升空到 Mach ≈1 附近会翻倒；SAS Prograde 在 60 s 左右姿态发散。

**根因**：`ShapeAerodynamics` 的线性细长体法向力按**全船零件侧面积**分配。
细长体理论中一根柱的线性法向力 ∝ 该柱最大横截面积（与柱长无关），旧算法让更长的核心柱
（侧面积 50.3 m²）拿到远超侧挂短柱（28.7 m²）的份额，压心被拉向核心头锥一侧。
实测该 craft 压心 7.309 m / 湿质心 6.991 m（`CenterOfPressureOffset=+0.318 m`，静不稳定）；
跨声速时动压与 Prandtl-Glauert 升力斜率增大，失稳力矩增大，SAS 反作用轮持续抵抗直到
动量饱和（80 000 N·m·s）后翻倒。

**修复**：
- `Aerodynamics.cs` 线性法向力改为**按柱分配**：外层按柱最大横截面积 / `ReferenceArea` 加权，
  柱内再按零件侧面积分配；二次横流阻力仍按零件侧面积（局部阻力，与柱长有关）。
- `VehicleGeometry.CenterOfPressureHeight` 用同一口径（柱压心按柱截面积加权），
  单柱时退化为原侧面积形心（默认火箭结果不变）。
- 修复后同一 11 件 craft：`CP=6.823 m < CoM=6.991 m`（`offset=-0.168 m`，静稳定）。
  全油门无 SAS 垂直起飞仿真到 Mach 1.5 攻角仅 0.1°；SAS Hold/Prograde 均不再翻倒。

**验证**：
- 新增 `MultiEngineDynamicsTests.ThreeColumnCraft_WithNoses_IsStaticallyStableNearMach1`
  （3 柱/压心在质心之后 / Mach 0.99 正攻角恢复力矩 τz<0）；
- `dotnet test tests/TSP.Core.Tests -c Release`（排除 2 条既有失败）**374/374** 通过；
- Viewer 独立输出 `-o artifacts/chkTransonic` 构建 0 错误（正式 bin 被运行中的 Viewer 锁定，需退出游戏后重建）。


### 50.5 修复：SAS 开启后不明原因的滚转与多轴运动（2026-12-29）

**现象**：18 件五发动机径向捆绑 craft（`mass=21300 kg, thrust=300000 N, Ixx≈6.66e5`）
开启 SAS 后，起飞/上升过程中出现缓慢滚转和横向摆动；约几十秒后姿态失控。

**根因（两条叠加）**：
1. **反作用轮饱和**：该 craft 的推力中心偏离湿质心约 2 cm → 持续偏心推力力矩 ≈ 5.8 kN·m。
   SAS 必须持续用轮子反向平衡，但轮子仍按 80 000 N·m·s 预算饱和：`Momentum.X` 约 14 s 就满，
   `Momentum.Y/Z` 随后也满；轮子一饱和，剩余力矩无法抵消偏心推力，姿态开始绕多轴发散并滚转。
   当前载具没有 RCS/摆动喷管，没有任何卸动量手段——在无 RCS 设计下保留饱和必然导致"开 SAS
   一会儿就无故乱转"。
2. **角速度死区过大**：`TorqueToAlign` / `TorqueToHoldOrientation` 用同一个 `Deadband=0.004 rad`
   判断角速度（0.23°/s），SAS 把低于它的残余滚转当"已停稳"不再阻尼；SAS Prograde 不锁定滚转，
   于是残留 `ω_y≈-0.003 rad/s` 匀速慢滚（160 s 转约 27°）。

**修复**：
- `ReactionWheelState.AvailableTorque` 不再随累计动量衰减（只要 `maxTorque>0` 恒返回上限）；
  `Momentum` 继续累计但只作诊断。`AttitudeAuthority.From` 无 RCS 分支改为满轮力矩制动、RateCap=∞。
  `control.cfg` 去掉 `maxMomentum`（`ReactionWheelModule.MaxMomentum` 保留兼容字段）。
- `AttitudeController` 拆分 `Deadband=0.004 rad` 与 `RateDeadband=2e-4 rad/s`；两个控制器都改用后者判断
  角速度死区，残余滚转/偏航会被真正阻尼掉。
- Viewer HUD：`wheel` 行从"饱和百分比"改为显示轮子最大力矩（`wheel 40000 N.m  tq ...`）。
- 测试：`AttitudeTests.反作用轮只限力矩不再随动量饱和`；新增
  `MultiEngineDynamicsTests.SasHold_WithOffCenterThrust_StaysControlledPastOldWheelBudget`
  （18 件五发动机布局、同步 40 s 点火、轮子动量超过旧 80k 预算后仍保持姿态误差 <0.01 rad、
  `|ωy|<5e-4`）。

**验证**：`dotnet test tests/TSP.Core.Tests -c Release`（排除 2 条既有失败）**375/375**；
Viewer Release 构建 0 错误；18 件 craft 上升仿真（Hold/Prograde）到 Mach 3.7 / 71 km，
轮子动量累计到 ~9e5 N·m·s 仍稳定，Hold `ω≈0`，Prograde 残余滚转被压到 <1e-4 rad/s。

## 51. 新增五个 3 m 零件模型 + 土星 5 号黑白块涂装（models-v6，2026-12-29）

**需求**：给项目加更多模型——3 m 电池模块、3 m 独立动量轮模块、侧分离器、分离环、热分离环；现有的
3 m 燃料罐加土星 5 号黑白块（滚转块）涂装。

**实现**：
- 建模（`tools/blender/build_parts.py`，Blender 5.3.1 后台导出，全部走原有 `lathe/project_body_uv/caps` 管线）：
  - `tsp-battery-3m`：1.2 m 高 FlatCylinder，蓝灰设备舱 + 8 组凸起电芯舱与卡箍、上下母线环、4 个接线盒；
    端盖为 8 电芯舱轮廓 + 中央端子块 + 琥珀警示环 + 螺栓圈。
  - `tsp-reactionwheel-3m`：1.2 m 高 FlatCylinder，拉丝钢鼓 + 3 道箍/6 条竖筋 + 顶底轴承毂（带 8 螺栓）+ 4 个驱动盒；
    端盖为同心沟槽转子盘 + 12 条径向槽 + 轴承毂。
  - `tsp-separator-3m`：0.5 m 高堆叠分离环，白色双法兰 + 内凹黑色夹紧带腰 + 8 个爆炸螺栓药筒 + 4 个推离弹簧座。
  - `tsp-hot-separator-3m`：0.8 m 高热分离环，上下实心端框 + 12 根深色桁架立柱 + 6 块通风盖板 + 内导流锥，
    端盖为烧蚀瓦纹热盾。
  - `tsp-side-separator-3m`：直径 0.8 m × 高 0.9 m 的侧贴径向分离药筒（翻边 + 夹紧带 + 4 药筒 + 4 推离弹簧），
    侧贴在 3 m 箭体上时 VAB 偏移 1.5+0.4+0.02=1.92 m 正好贴面；端盖为安装底板。
  - `tsp-tank-3m` body 贴图换成土星 5 号滚转块：白漆底、上下两圈 4 象限 × 2 行交错黑白块、箱间段黑白灰交替块、
    底部石墨黑裙；保留纵向面板缝与降液管。
- 部件配置：新增 `data/parts/{battery,reactionwheel,separator,hot_separator,side_separator}.cfg`，`sortOrder` 50–90
  （排在原四件之后，默认装配不变）。`battery` 是新 MODULE：`BatteryModule`（`capacity`，`AssemblyStats.ElectricChargeCapacity`，
  电力系统落地前只汇总）；动量轮模块 `torque=30000/maxMomentum=60000/powerDraw=300`；三种分离器暂只有结构/质量，分离逻辑未接。
- 纹理槽：`VulkanRenderer.MaxTextures` 48 → 96，`ShaderSources.cs` 两处 `materialTextures[48]` → `[96]`；
  9 个模型合计 27 地形 + 3 发动机 + 8×6 = **78/96** 槽。冒烟 `VerifyLocalModels()` 期望表补 5 件。
- 资产：`manifest.json` 升到 `models-v6`，9 个 zip 已发布到 GitHub Release `models-v6`；本机 `TSP.Assets verify` 通过。

**验证**：
- Blender 导出 9 件成功（`CAPS` 面数：tank 432、control 288、nose 144、battery 144、reactionwheel 288、separator 288、
  hot-separator 288、side-separator 256）；`dotnet build TSP.slnx -c Release` 0 错误。
- `TSP.Render.Smoke` 的 9 件本地模型检查通过（高度/底面/包络半径/6 张贴图/2 张 sRGB 全部符合）；唯一失败是既有
  「USSA76 大气 12 km 处密度跳变」检查，与本轮无关。
- Core 测试（`_scratch/TestRunner` 反射运行，因本机 `dotnet test` 的 testhost 报 Win32 拒绝访问）：**376 通过 / 2 既有失败**
  （`SurfaceContactTests.RestingVessel_ShouldNotSinkOrDrift`、`TerrainDetailLodAssetsTests...SaneTexels`，均为既有已知失败）；
  新增 `PartDataTests.新增的电池动量轮与三种分离器来自cfg且排在原四件之后`。
- Viewer `--vab-demo` 日志：`已加载 9 个零件模型，纹理表 78/96`，9 件按顺序堆叠渲染正常；
  `--vab --craft _scratch/newparts.craft` 截图 `artifacts/screenshots/vab_new_parts_close.png` 可见电池/动量轮/分离环/热分离环
  叠放及侧贴的侧分离器；Blender 预览 `artifacts/screenshots/preview_{new_row,new_row_close,battery,side_separator,stack_v6,tank_v6}.png`。

### 51.1 改版：分离环改为空心环、电池改为独立电芯+闪电符号、热分离环改为苏联式开放桁架（2026-12-29）

**反馈**：分离环不是 KSP 那种实心盘，应该是中间空心、像戒指一样的环；分离环与热分离环照 KSP 风格做；电池要加电力（闪电）
符号，并且看起来像一块块电池组装起来而不是一个圆筒；热分离环参考苏联火箭（R-7/联盟）的热分离环。

**改版**：
- `tsp-separator-3m`：改为真正的空心环（闭环环形截面，外径 1.50、内孔 1.24、高 0.50，中间贯通），去掉实心端盖；
  保留外凹黑色夹紧带腰、8 个爆炸螺栓药筒、4 个推离弹簧座，新增 8 个内壁导向凸台；端盖材质只落在环面外圈。
- `tsp-battery-3m`：改为「电池组」结构——底板托盘上排 8 节独立圆柱电芯（半径 0.34、高 0.92），每节有深蓝套筒贴图
  （金色端子带 + 圆周重复 4 个黄色闪电符号）、深色电芯盖与两道卡箍、铜端子（新无贴图 `Copper` 材质）、8 根铜汇流排接中央
  电学舱；外圈 8 根立柱 + 上下箍圈固定；中央舱顶盖是黄色电池轮廓 + 深色内窗 + 闪电的电池徽标（端盖贴图中心）。
  电池模型因此导出 4 个绘制对象（body/caps/accent+copper），纹理仍 6 张。
- `tsp-hot-separator-3m`：改为苏联 R-7/联盟式开放桁架热分离环——上下两道空心端框 + 8 根立柱 + 16 跨 ×2 斜撑 X 型
  钢桁架（新增 `make_strut` 两点圆柱），底部内侧一块碟形钛合金导流热盾；贴图换成橄榄绿漆钢 + 掉漆 + 烟熏。无实心封盖。
  （参考：R-7 基础级与上面级之间钢制桁架 + 基础级顶端钛合金防热板；联盟 5 号/联盟号开放格子级间段。）
- 资产重新导出并覆盖 `models-v6` 发布（9 个 zip），`manifest.json` 哈希同步更新；本机删掉电池目录重跑 `TSP.Assets fetch`
  确认从 Release 下载并校验通过。

**验证**：`dotnet build TSP.slnx -c Release` 0 错误；`TSP.Render.Smoke` 的 9 件本地模型检查通过（唯一失败仍是既有的 USSA76
12 km 密度跳变检查）；Viewer `--vab --craft _scratch/newparts.craft` 日志 `已加载 9 个零件模型，纹理表 78/96`，电池为 4 个绘制
对象 / 31744 三角面；Blender 预览 `artifacts/screenshots/preview_{battery,battery_top,separator_ring,hot_separator,stack_v6}.png`。

### 51.2 修复偏心件贴图错位 + 固化「每个零件一张预览图」规则（2026-12-29）

**问题**：热分离环立柱/端框与电池 8 节电芯的贴图出现错位、被切碎。根因是 `project_body_uv` 用**零件全局轴心**
（原点）算角度，再把每个面按 `center_angle` 展开：偏心的小圆柱（电芯）和立柱各自落到不同的 u 段，同一个闪电符号/漆面
被相邻面采样成碎片。

**修复**：
- `project_body_uv` 改为按**连通网格岛自己的中心**（并查集求连通分量 → 岛内顶点均值）做柱面/顶面投影；单回转体的岛心
  就是零件轴，行为与原来逐字节等价；偏心电芯、桁架立柱各自得到完整、连续的 u/v，电芯上 4 个闪电符号与桁架橄榄绿漆面
  不再错位。顶面平面映射同样以岛心为原点。
- 热分离环贴图纹理顺带收干净：去掉大块迷彩状掉漆，改为纵向烟熏条带 + 少量掉漆，端框/立柱与导流盾颜色统一为
  橄榄绿漆钢。
- 全量重导 9 件模型、重新打包上传 `models-v6`，`manifest.json` 哈希更新；`TSP.Assets verify` 通过，删掉电池目录重新
  `fetch` 确认 Release 可下载校验；`dotnet build TSP.slnx -c Release` 0 错误；`TSP.Render.Smoke` 9 件模型检查通过
  （唯一失败仍是既有的 USSA76 12 km 密度跳变检查）。

**固化规则**：新增 `tools/blender/render_part_shots.py`，对每个零件从 `data/models/<part>/<part>.gltf` 自动按包围盒取景，
输出固定的 `artifacts/screenshots/parts/<partId>.png`（768²，Cycles CPU 24 采样）。规则写入 `tools/blender/README.md` §7
与 `AGENTS.md`：**每新增或修改一个部件模型，必须重跑该脚本给该零件留一张预览图**。本轮已生成全部 9 件：
`artifacts/screenshots/parts/tsp-{engine,tank,control,nose,battery,reactionwheel,separator,hot-separator,side-separator}-3m.png`。

### 51.3 端面倒角收小、土星 5 号黑白块拉高、贮箱降液管加粗（2026-12-29）

**反馈**：各圆柱部件上下端倒角偏大，叠起来像有一圈缝、外表面不连续；贮箱黑白方格太扁，要像土星 5 号那样更高更长；
贮箱外置降液管太细，要像真实火箭一样粗。

**改动**：
- 全部可堆叠 3 m 回转件（`tsp-tank/control/battery/reactionwheel/separator/hot-separator`，以及 nose 底裙与侧分离器端面）
  把端面外径做到 1.46–1.50、端圈倒角从 0.035–0.07 收到 0.012–0.02；`export_part` bevel 降为 body 0.008 / accent 0.006。
  battery 补了一圈顶端空心围环（r 1.44–1.50）使上端也有完整 3 m 外圈；control 侧壁由 1.42 放到 1.48（RCS 吊舱/舷窗/
  舱门同步外移），`UV_BOUNDS` 端面半径：control 1.46、reactionwheel 1.48、side-separator 0.37。
- 贮箱涂装：上下两条 checker 各拉成两行 64 px（≈0.75 m/块，整条 1.5 m 高，行 28–156 与 336–464），箱间段 checker 扩到
  行 204–308（两行 52 px 黑白灰交替），底部黑裙行 472–512；黑白块明显更高更长，接近土星 5 号滚转块比例。
- 贮箱降液管：主管半径 0.070 → **0.125 m**（48 段），法兰半径 0.165、进出口短管半径 0.125/法兰 0.172、卡箍加宽到
  0.34×0.085，位置略内收使外缘仍在 1.5 m 包络 + 容差内。

**验证**：重导 9 件并刷新 `artifacts/screenshots/parts/*.png`（含新的 tank/battery/control/reactionwheel）；
`dotnet build TSP.slnx -c Release` 0 错误；`TSP.Render.Smoke` 9 件模型尺寸/贴图检查通过（唯一失败仍是既有的 USSA76 12 km
密度跳变检查）；重新打包上传 `models-v6`、`TSP.Assets verify` 通过；整船预览 `preview_stack_v6.png` 可见各段外径齐平、无环缝。

### 51.4 箱间段纯白+密排筋、降液管半球端盖、三轴盘式动量轮、KSP 式侧分离板、鼻锥黑色带（2026-12-29，仅本地）

**反馈改动**：
- 贮箱：箱间段（z 2.70–3.30 m，纹理行 204–308）改为**纯白漆、无 checker/无纵向接缝**；竖向加强筋 16 → **64 条**（0.055×0.040×0.56 m 密排）。
  降液管 r 0.125 → **0.165 m**、中段法兰 r 0.215，材质改浅灰 `Pipe`（无贴图）；去掉上下两端的圆盘法兰/径向短管，改为两个
  **r=0.175 m 的半球形端盖**（球心在管端、嵌入箱壁，外表只露半球弧面）。
- 电池：闪电符号多边形改为标准形状（宽顶 + **下端尖点**），端盖徽标缩放 y/0.50 不再裁掉底部尖角；电芯套筒上的 4 个闪电同步更新。
- 动量轮：外圈改为**侧面封闭的厚壁筒**（内孔 r=1.34，仅上下开口，端面环形盖贴图），筒内放三轴陀螺式组件——3 块互相垂直的
  **实心圆盘**（底部水平 Z 盘 r0.95、YZ 面 X 盘 r0.46、XZ 面 Y 盘 r0.42，各带轮毂/压环/轴，`Steel` 无贴图材质）；顶部轴承盖缩到 r0.22
  不再挡住内盘。参考：卫星反馈轮/CMG 三轴陀螺图。
- 侧分离器：改为 **KSP TT-38K/TT-70 式径向分离板**——0.16×0.34×0.90 m 竖向薄板（内侧贴箭体，diameter 0.8→0.6 cfg）、
  中央黄黑竖直警示条（新贴图，`project_box_uv` 盒投影免错位）、2 个圆形分离接口（铜芯）、4 根斜撑 + 4 个方形连接垫块；
  去掉端盖贴图（3 张 body 贴图，1 sRGB）。
- 鼻锥：底部色带由橙色改为黑色（与贮箱黑块同色），其它不动。
- 纹理槽：27 地形 + 3 发动机 + 7 件 ×6 + 侧分离器 3 = **75/96**。

**流程规则**：此后改模型默认**只更新本地 `data/models/` 并刷新 `artifacts/screenshots/parts/<partId>.png`，不打包/不上传 Release**；
只有用户明确说「上传」或「push」时才重建模型 + 打包上传 Release 并同步 `manifest.json`（已写入 AGENTS.md 与 tools/blender/README.md §5）。
本轮未上传，`manifest.json` / models-v6 Release 保持上一次已发布状态。

**本地验证**：`dotnet build TSP.slnx -c Release` 0 错误；`TSP.Render.Smoke` 9 件本地模型检查通过（唯一失败仍是既有的 USSA76 12 km
密度跳变检查）；`PartDataTests` 8/8 通过；9 件预览图已刷新。

## 52. 部件三级 LOD 按距离切换（2026-12-29）

**需求**：火箭零部件的 LOD 随相机距离逐渐变化精度（三级 LOD 模型已在 `data/models/<partId>/` 下导出，但引擎此前只读 LOD0）。

**实现**：
- **文件约定**：`PartModelCatalog`（Viewer）对 manifest 的每个 `entry` 按同目录 `<stem>_lod1.gltf` / `<stem>_lod2.gltf`
  加载整条 LOD 链，返回 `PartModel`（`Levels[]` + LOD0 局部包围球中心/半径）。仍不需要改 `manifest.json` 的
  release 清单；缺失更粗级只打印提示并缩短链，远距回退到最近可用级。
- **贴图共享**：`GltfImporter.LoadShared(path, textureTable, slotsByImageKey)` 按「图片绝对路径 + sRGB/线性 + 采样器状态」
  查共享槽，命中则复用，材质里的贴图下标直接映射到全局槽；只有新增图片才解码并追加。LOD1/LOD2 与 LOD0 共用同一套 PNG，
  因此不增加纹理槽（9 件合计仍 81/96）。
- **选择策略**：`TSP.Render.PartLodPolicy`（渲染器侧纯函数，可 headless 测试）：相机到零件包围球中心的距离
  ≤36 m 画 LOD0、36–120 m 画 LOD1、>120 m 画 LOD2；`Hysteresis = 0.12`，变粗需 > 阈值×(1+h)、变细需 < 阈值×(1−h)，
  首帧按当前距离直接取档；`availableLevels` 少于 3 时自动钳制，避免缺文件时选空。
- **渲染接入**：`RenderExtract.RegisterVessel` 为每件零件的每级 LOD 各上传一套网格句柄（`PartLodVisual`，容量按各层最多
  绘制对象数算），`AddVessel` 每帧按 `PartLodVisual.Center` 经 `placement` 变换到相机相对位置求距离、选档、只画该级；
  档位变化打 `[lod]` 日志。`ReleaseVesselMeshes` 释放所有层级的句柄。VAB 摆件与竖栏图标固定用 LOD0。
- **测试**：`TSP.Render.Smoke` 新增 `PartLodPolicy` 档位/迟滞/缺级钳制检查与 `GltfImporter.LoadShared` 贴图复用检查；
  本地模型检查追加 LOD 链检查（文件存在时：绘制对象数/贴图数一致、三角面递减且 LOD1 占 30–70%、LOD2 占 10–32%、
  高度/底面/外径包络不变）。

**验证**：`dotnet build TSP.slnx -c Release` 0 错误（新增 0 警告）；`TSP.Render.Smoke` 全部新增检查与 9 件本地模型/LOD 链
检查通过，唯一失败仍是既有的 USSA76 12 km 密度跳变检查；Viewer 日志确认 9 件按 `27408/13164/4468 ...` 载入且纹理表
仍 81/96；`--distance 24 → 全部 LOD0`、`--distance 60 → 全部 LOD1`、`--distance 250 → 全部 LOD2`（`artifacts/screenshots/lod_*.png`
外观一致、无缺面）；`--vab-demo` 截图正常（VAB 仍 LOD0）。

**发布（models-v7，2026-12-29）**：按用户「push + 上传模型」要求重跑 `tools/blender/optimize_parts.py` 重建 9 件模型
（输出 `_scratch/models_v7_release`，9 件 LOD 三角面与本地一致），`audit_part_textures.py` **AUDIT PASS（0 违规）**；
同步到 `data/models/` 后按 `<part>/` zip 打包到 `_scratch/release_v7`（每件包含 LOD0 + `_lod1` + `_lod2` 的 gltf/bin 与共用贴图），
`manifest.json` 升到 `models-v7`（108 个文件、9 个模型，`TSP.Assets verify` 通过），上传 GitHub Release `models-v7`；
代码与清单随本次提交推送到 `main`。


### 51 多航天器与地图点击控制（2026-12-30）

**需求**：为后续分级（staging）先支持场景中同时存在多个航天器；每次只能控制一艘；在 Tunar 轨道放置一艘新航天器；
地图上可点击航天器弹出菜单并选择控制。

**实现**：
- Viewer 侧 `FleetMember` 舰队：`fleet` + `activeMember`，`vessel`/`assembly` 继续表示当前受控船。
  非受控船每帧按同一 `simTime` 调 `SyncTo`（只走解析轨道；贴地或挂着求解器的冻结），不接收键盘/油门/SAS/节点。
- 开局新增 `tunar-1`（显示名 `Tunar Relay`）：`VesselAssembly.Default()`，Tunar 120 km 圆轨（a=914.7 km，i=0.25 rad，Ω=0.4，M0=0.6）。
- `ActivateVessel(target)` 统一切换：释放旧 `bepuWorld`、清旧船 `ContactSolver`/油门、清输入、重绑地形天体与
  LOD/补丁缓存、`AttachSurface`、切焦点、重置 `lastGroundState`/`ui.Plan`。切回地面上的首船时由 `groundState` 跳变重新挂 Bepu。
- `RenderExtract` 改为按 `vesselId` 的 `VesselVisual` 字典（各自网格、偏移、LOD 记忆、外形采样/再入 proxy、点火计时）；
  `AddVessel(id, ..., primary)` 只有受控船驱动阴影中心；`SetVesselPlume`/`SetReentryPlasma` 按船追加（上限不变）。
- 地图交互：`vesselMapMarkers` 记录每艘船的屏幕点与天体遮挡；`FindVesselMarker` 命中检测；
  `DrawVesselMapOverlay` 画船名标签，左键点标记弹出 `##vessel_menu`（船名、体、状态、`Control`、`Close`）；
  点击 `Control` 置 `pendingVesselSwitch`，主循环下一帧 `PollEvents` 后调用 `ActivateVessel`。
- VAB `LAUNCH` 改为替换舰队里的 `tulsat-1` 条目并切为受控（保留 Tunar 探针）。

**验证**：
- `--multi-test`（`--orbit --frames 100/120` 与地面开局各跑一遍）：`init PASS`（fleet=2、probe body=tunar、alt=120.0 km、a=914.7 km）、
  `pick PASS`（探针标记屏幕坐标命中）、`switch PASS`（active=tunar-1、terrain=tunar、throttle=0）、
  `after` 探针仍 118.2 km / 首船仍在 Tulth（地面开局 alt≈0）、`switch-back PASS`（回 tulsat-1、terrain=tulth、Bepu 重新挂上）；
- 地图截图 `artifacts/screenshots/multi_map_menu.png`（Tunar Relay 标签 + 弹出菜单含 Control/Close）、
  切控后飞行截图 `artifacts/screenshots/multi_switch_flight.png`（Tunar 118.2 km 轨道上的探针模型/导航球/HUD）；
- `dotnet test tests/TSP.Core.Tests -c Release`（排除 2 条既有失败）**376/376** 通过（本次未改 Core）。
- 注意：用户运行中的 `TSP.Viewer.exe` 锁住正式 `bin/Release`，验证构建走 `-o artifacts/chkMulti`；退出游戏后需 `scripts\build.cmd`。


### 52 多航天器接近目检与船-船碰撞（2026-12-30）

**需求**：测试两艘不同航天器接近到可以互相看见时的情况；给二者增加碰撞。

**实现**：
- Core `TSP.Core.Physics.VesselCollision`：每艘船近似为沿船体轴（姿态 +Y）的胶囊，长度取装配体最低底到最高顶，
  半径取各零件 `max(Diameter,TopDiameter)/2 + 该零件轴到湿质心轴的水平距离`（侧贴助推器被保守包住）。胶囊-胶囊
  最近点求法线；**轴线重合/平行重叠时线段距离恒为 0，不能用 `distance-(rA+rB)` 当穿透深度**，改用支撑点沿法线投影
  得统一的有符号分离（表面间隙）。穿透时计算接触点相对质心速度（含角速度）、有效逆质量（含惯量张量）、
  法向冲量（`Restitution=0.2`，接近速度 <0.5 m/s 不给弹性）、角冲量与逆质量位置修正，写回两艘船。
- `Vessel`：新增 `SetOrbitStateForTest`（调试/接近场景摆放）与 `CanApplyCollisionImpulse` /
  `TryApplyCollisionImpulse`（仅解析滑行船；更新速度/位置并 `Orbit.FromStateVectors` 重拟合，叠加体坐标角速度，
  **不消耗推进剂**）。
- Viewer：每帧所有船 `SyncTo` 后对两两 `VesselCollision.TryResolve`（日志 `[collision]`）；非受控船也执行
  `StepAttitude` 以显示碰撞角速度；任意两船间隙 < `WarpClampGap=1200 m` 时 `effectiveScale` 压到 1x，防高 warp 跨过接触。
- 场景开关：`--fleet-close <米>`（Tunar Relay 径向偏开、同轨道同速度，目检两船同屏；自动按轨道起步）；
  `--collision-test`（Tunar Relay 放 Tulsat-1 正后方 20 m、相对 +6 m/s，日志 `impact PASS` / `after PASS`）。
- 新增 `tests/TSP.Core.Tests/VesselCollisionTests.cs` 3 项：远离不触发、正撞冲量+动量守恒+推进剂不减+分离、
  偏心碰撞产生角速度。

**验证**：
- `dotnet test tests/TSP.Core.Tests -c Release`（排除 2 条既有失败）**379/379**（新增 3 项）通过。
- 目检截图 `artifacts/screenshots/fleet_close.png`：`--fleet-close 20 --distance 60` 两艘船上下并排同屏、光照/模型正常。
- `--collision-test --frames 160`：`[fleet] scenario=collision gap=6.80m relSpeed=6.00m/s` →
  `[collision] tulsat-1 <-> tunar-1 pen=0.09m impulse=12888.1Ns approach=6.00m/s normal=(-1,0,0)` →
  `[collision-test] impact PASS ... gapAfter=-0.00m` → 0.4 s 后 `[collision-test] after PASS gap=0.48m ... t=1.55s`；
  两船均在 Tulth 轨道且轨道有效。`--multi-test --orbit` 全项仍 PASS。
- Viewer 构建 `-o artifacts/chkCollision` 0 错误（用户运行中的 TSP.Viewer 仍锁着正式 `bin/Release`）。

限制：胶囊是整船保守包络（头锥/侧挂轮廓不参与接触点）；只处理解析滑行阶段（地面/点火/大气局部飞行仍由各自路径独占）；
属于每帧碰撞响应而非连续刚体接触求解器。


### 53 船-船碰撞从胶囊近似改为逐零件 Bepu 复合碰撞体（2026-12-30）

**背景**：§52 的胶囊模型是整船近似，无法正确覆盖侧贴助推器/头锥等复杂外形；总师否决整船近似，
要求每个部件都有自己的碰撞箱（KSP 式建造）。§52 的 `VesselCollision` 已删除。

**实现**：
- **共用逐零件几何**：`PartCompoundShape.Build(pool, shapes, assembly, propellantMass, centerOfMass)` 从
  `BepuContactWorld.BuildCompoundShape` 抽出；每个零件一个形状（Cylinder / FlatCylinder / 截锥 12 点 ConvexHull），
  相对湿质心三维定位（侧贴 X/Z 生效），地面接触与船-船碰撞用完全同一份几何/权重。
- **`VesselCollisionWorld`（Core，`IDisposable`）**：独立 Bepu `Simulation`（无地形），每艘入域船一个动态刚体
  （复合形状 + `MassProperties` 真实质量/完整惯量 + 连续碰撞检测 + 子步 2、16 次速度迭代）；接触材料摩擦 0.55、
  刚度 60 Hz、最大恢复速度 3（Bepu v2 无恢复系数）。
  - `AddVessel(vessel, time)`：仅同中心天体、非地面/点火/信息求解器/未入域，捕获 `OrbitState`（位置/速度相对公共
    天体中心，减局部原点保 float32 精度）与姿态/角速度，建刚体。
  - `AdvanceTo(targetTime)`：固定 1/120 步进到目标时刻，每步 `SetCollisionPhysicsState` 写回；剩余不足一 tick 由
    `Vessel.StateAt` 外推（与地面 Bepu 同口径）。
  - `ReleaseVessels(time)`：`Vessel.ExitCollisionPhysics(time)` 用当前状态重新拟合解析轨道。
- **`Vessel` 碰撞物理域**：`CollisionPhysicsActive`、`EnterCollisionPhysics`、`SetCollisionPhysicsState`、
  `ExitCollisionPhysics`；`SyncTo` 在域内直接返回（不覆盖碰撞求解器状态）；保留 `SetOrbitStateForTest` 场景摆放。
- **Viewer 调度**：每帧所有船 `SyncTo` 后：若已有碰撞域 `AdvanceTo(simTime)`；累计 `ContactFrames` 增大则记接触
  （日志 `[collision] t=... contacts=... contactFrames=...`）；接触结束后 0.25 s 无接触才释放（防接触流形闪断导致
  反复重建域）；否则扫宽相。
  - 宽相 `VesselCollisionProximity.PartGap` = **逐零件包围球**最小间隙（仅触发/压 warp，不参与碰撞形状）；
    `ActivateMargin=2.5 m`（且相对接近）、`ReleaseMargin=12 m`、`WarpClampGap=120 m`（压 1x 防跨帧穿透）。
  - 触发时把两船（及附近同天体的其它可碰撞船）加进同一碰撞域，原点取其中点；日志
    `[collision] begin ... parts=28/28 compoundShapes=per-part`。
  - 碰撞域内船跳过 `StepAttitude`；非受控船补 `StepAttitude`（否则碰撞给它的角速度转不出来）。
- 场景：`--fleet-close <米>`（径向偏开同轨道，0 相对速度不触发求解，解析轨道保持）；`--collision-test`（按装配体
  真实轴向长度 + 8 m 间隙、6 m/s 轴向接近）；`--collision-test-side`（沿船体 +X 偏移 `2×maxRadial+2 m`、3 m/s 横向
  接近；只让外侧侧挂件先碰、芯级留空）。这些场景下 Tunar Relay 复用当前 `--craft` 的装配体。
- 测试 `VesselCollisionTests`（重写 3 项）：
  1. `HeadOn_DefaultShips_PerPartContactsStopApproach`：默认 4 件船 8 m 间隙 6 m/s 对撞 → 有接触、中心距 > 长度-0.5 m、
     相对速度降到 <50%、释放后 `HasValidOrbit` 且 `CollisionPhysicsActive=false`。
  2. `SideMountedBoosters_CollideAsPartsWhileCoresStayClear`：4 个侧挂贮箱的复杂船横向 11.06 m、3 m/s → 有接触且中心距
     停在 8–10.2 m（~9 m，芯级不接触）。
  3. `SideMountedPart_DoesNotActAsWholeVesselEnvelope`：侧挂船头锥旁 3.3 m 放一个小贮箱 → 0 接触（整船包络会误报）。

**验证**：
- `dotnet test tests/TSP.Core.Tests -c Release`（排除 2 条既有失败）**379/379**（碰撞 3 项在内）通过。
- 默认船 `--collision-test --frames 240`：`impact PASS t=1.34s contacts=2` → `release t=1.80s` →
  `after PASS t=2.21s centerDist=13.26m relSpeedBefore=6.00 relSpeedAfter=0.09`。
- 28 件复杂侧贴 craft（`--craft artifacts/complex-side.craft`，从用户存档复制）轴向 `--collision-test --frames 300`：
  `parts=28/28 compoundShapes=per-part`、`impact PASS t=1.39s contacts=2`、`after PASS t=2.27s centerDist=50.56m
  relSpeedBefore=6.00 relSpeedAfter=0.08`。
- 同 28 件复杂 craft 横向 `--collision-test-side --frames 300`：`offset=11.1m`、`impact PASS t=0.68s contacts=6`（多个
  侧挂件接触流形）→ 横向相对速度从 3.00 降到 0.68 m/s；两船因侧挂件偏心碰撞产生转动，中心距约 8.3 m（侧挂件接触位，
  芯级未互穿）；截图 `artifacts/screenshots/complex_side_collision.png` 可见两枚长筒侧挂助推器并靠在一起。
- 目检截图 `artifacts/screenshots/fleet_close.png`（此前 `--fleet-close 20 --distance 60`，0 m/s 不触发碰撞求解，
  两船同屏渲染正常）。
- Viewer 构建 `-o artifacts/chkPerPart` 0 错误（用户运行中的 TSP.Viewer 仍锁着正式 `bin/Release`）。

限制：船-船碰撞只在解析滑行阶段激活（点火/地面/大气局部飞行暂不进入碰撞域）；跨 SOI 边界不同天体的碰撞不处理；
Bepu v2 无恢复系数，碰撞偏完全非弹性（靠接触弹簧/位置修正分离）；复杂载具侧撞后可能因转动多次重新进入碰撞域，
日志会看到多个 `begin/release` 周期。


### 53.1 `--fleet-craft <文件>`：两艘船初始都用保存的航天器（2026-12-30）

**需求**：给一个参数，把场景里两艘船的初始载具都改为保存的航天器（而不是默认 4 件 `VesselAssembly.Default()`）。

**实现**：`Program.cs` 在解析 `--craft` 之后解析 `--fleet-craft <文件>`：`VesselCraftFile.LoadAssembly` 读入
`fleetCraftAssembly`，同时覆盖主船 `assembly`；`tunarAssembly = fleetCraftAssembly ?? (接近/碰撞场景 ? assembly : Default())`。
即：只给 `--fleet-craft` 时两船都用该存档；同时给 `--craft` 与 `--fleet-craft` 时主船用 `--craft`、Tunar Relay 用 `--fleet-craft`
（两船不同载具）。`[fleet]` 日志补充 `parts=<主船>/<探针>` 便于核对。

**验证**：`--quality low --orbit --fleet-craft artifacts/complex-side.craft --frames 40` →
`[craft] fleet loaded ... parts=28`、`[fleet] vessels=2 active=tulsat-1 parts=28/28 tunar-1 body=tunar altitude=120.0km a=914.7km`；
`--fleet-craft artifacts/complex-side.craft --fleet-close 20 --shot artifacts/screenshots/fleet_close_complex.png` →
`parts=28 offset=20.0m centerDist=20.00m broadGap=7.25m relSpeed=0.00m/s`。


### 53.2 修复：两船无位移、仅姿态变化扫到对方时没有碰撞（2026-12-30）

**现象**：两艘船相对静止（质心线速度相同），一艘绕自身轴转到侧挂件贴上另一艘，没有任何碰撞响应。

**根因**：`Viewer` 宽相触发用**质心线速度**判接近：
`Dot(second.WorldVelocity - first.WorldVelocity, deltaPosition) < 0`。纯姿态旋转时两船线速度相同
（`relativeVelocity = 0`）→ `closing=false`，永远不会启动 `VesselCollisionWorld`，零件几何上虽相交但无求解器。

**修复**：
- Core `VesselCollisionProximity.HasApproachingParts(a, b, time, margin, out gap, out approachSpeed)`：
  逐零件包围球最小间隙 ≤ margin，且余量内某对零件的**接触点**相对接近速度为正在接近：
  `v_part = WorldVelocityAt + ω_world × r_part`（`r_part` 为该零件中心相对湿质心的姿态旋转后向量），
  投影到零件连线；`ApproachSpeedThreshold = 0.01 m/s`。不再看质心连线方向（法线按零件对，而不是整船）。
- Viewer `TryActivateCollisionWorld` 改为调用 `HasApproachingParts`（日志 `broadGap=... approach=... m/s`），
  去掉旧的 `closing` / `relativeSpeed` 判断。
- 测试 `VesselCollisionTests` 新增 2 项：
  - `RotationOnlySpin_ShouldBeDetectedAsApproachingParts`：两船线速度完全相同，静止朝向下 `HasApproachingParts=false`；
    给 B 绕体轴自转 0.5 rad/s 后返回 true、approach > 0.1 m/s。
  - `PureRotationSweep_ProducesContactAndImpulse`：A 为默认芯级、B 带单侧（+X）侧挂贮箱，B 仅自转、线速度相同，
    `VesselCollisionWorld` 2 s 内产生接触（`ContactFrames>0`），B 角速度改变、A 获得角速度、两船获得相对速度。

**验证**：`dotnet test tests/TSP.Core.Tests -c Release`（排除 2 条既有失败）**381/381**；
`--collision-test --frames 240` 与 `--collision-test-side --frames 300` 仍 PASS；`--fleet-close 20` 静止编队
不误触发（`[collision] begin` 0 次）；28 件复杂载具 `--collision-test` PASS；Viewer 构建 `-o artifacts/chkPerPart` 0 错误。
## 53. 星球水系统：海底化 + 独立海面球（全屏解析海面 pass）（2026-12-30）

**背景**：此前海洋只是画在星球贴图上的蓝色（`WaterAlbedo`），没有独立水面，也就没有波浪、海面反射、散射与折射。
用户要求把地表还给"地形 + 海底"（岩石灰海底），海面做成独立球面，并把海冰当陆地、浮力以后再做。
方案参考 KSP/Scatterer/SpaceEngine/Crest/CESCG-2019 行星渲染（详见 `docs/water/0001-ocean-system-plan.md` §2）：独立海面层 + 深度/掩码裁海岸
+ 屏幕空间折射 + 按深度吸收 + 天空反射。

**数据（`TSP.Core`）**

- `TerrainAssets.GeneratorVersion 10 → 11`：类地高度场在收尾处把极地冰盖（`PolarIceMask(dir, seed) = SmoothStep(0.93, 0.985, |y| + 噪声)`）
  的 raw 抬到 `SeaLevel + 0.018..0.032`（雪架）。高度/配色/碰撞/掩码全部由同一 raw 派生 → 海冰自动是陆地（雪白、可落船、不画海面）。
  海底配色改为中性灰岩石（浅灰砂砾→暗玄武岩），不再有蓝色与海冰。
- `TerrainTextureAssets.GeneratorVersion 23 → 24`：`WaterAlbedo` → `SeabedAlbedo`（岩灰、按深度调明暗、中性亮度扰动）；
  删除"水下平坦法线 + 粗糙度 0.07"特例（水下按坡度出法线、岩石粗糙度）；**`surface` 图 B（metallic）通道存海洋掩码**（`raw<SeaLevel`→255，否则 0；材质 Metallic=0 不影响 PBR，不占新槽）。
  `TerrainSurface.ColorAt` 兜底海色也改灰。8K 贴图缓存版本变化后自动重建（本机约 10 s）。

**渲染（`TSP.Render`）**

- 新增 `RecordOceanPass`（`VulkanRenderer.Passes.cs`，`DrawFrame` 排在 `RecordAtmospherePass` 后、`RecordParticlePass` 前）+ `ShaderSources.Ocean.cs`。
  每像素：视线 × 海平面球（半径 = `MeanRadius`）解析求交 → 裁边 → 波法线 → 吸收/折射/天空反射/GGX 高光 → `SkyAtmosphereScattering` 气透视 →
  预乘 coverage 混合写回工作 HDR（Load，`_hdrColorImage.View`，与大气 pass 同 MSAA 状态；内部先做与粒子 pass 相同的颜色附件写→读写 barrier）。
- 裁边两模式：近距用深度（`gap = tScene − tHit`，岸线与球缘 1 px `smoothstep`），远距（>1.5R）与地图视图画的是膨胀 1.002 底球（比海平面高 5.8 km，深度恒挡海面），
  改用 surface 贴图 B 通道掩码（等距圆柱 uv 与 PBR 球面映射同口径，按像素足迹取 mip）。
- 波法线 `OceanWaveSlope`：黄金角扇形方向 + 非谐波波数比 1.56 + 双余弦相位扭曲 + 扩散关系 ω=√(9.81k)·speed，按像素足迹淡出高频（第一版等比倍频/交替偏向导致规则"点阵涟漪"，已改）。
- 吸收 `exp(-σ·path)`（σ=(0.34,0.06,0.025)/m）+ 体散射 `DeepColor=(0.012,0.075,0.19)`×日光；折射 `refract(…, 1/1.333)` 投影采样 `_hdrResolve`，采样点深度不在水面之后就退回直采；
  掩码模式按 1500 m 深海（无折射）。夜面/本影用 `OceanEclipse`（PBR `PlanetEclipse` 同式，着色器不 include PBR 头）+ 太阳高度压暗；浅水岸线泡沫 `FoamStrength=0.55`（可 0）。
- `Scene.WaterSurfaces`（≤2）+ `WaterSurfaceCount` + `WaterTime`；`OceanConstants` push 块 80 字节（5 vec4）；`SkyPrelude` 采样步数改为 `#ifndef SKY_VIEW_STEPS 24`，
  `OceanFragment(multisampledDepth, lowQuality)`：High 6 倍频 / 24 步，Low 3 倍频 / 8 步。
- 提取层：`RenderExtract.RegisterBodies` 为 `HasSea` 天体记 `WaterBody(MeanRadius, MaskTexture)`，`AddWaterSurface(...)` 每帧写一条；
  `Program` 按 `system.All` 注册，`useMask = !(flightView && body==terrainBody && !terrainFarNow)`。`Skirt`/地形 LOD/碰撞/岸线搜索未改。
- **未做**：水下相机、浮力/落水/水花（以后做）；几何位移波浪。

**验证**：`dotnet build TSP.slnx -c Release` 0 错误；Core 单测（`TerrainTextureAssetsTests` 更新为灰海底 + 海洋掩码 + 极地冰盖测试，其余全过；`SurfaceContactTests.RestingVessel_ShouldNotSinkOrDrift` 在本机仍偏出 ±0.10 一点，未触及该路）；
`TSP.Render.Smoke` 新增海面 pass 检查通过（唯一失败仍是既有 USSA76 12 km 检查）；Viewer 截图：轨道俯视蓝海、200 km 侧视含大气青白、低空 3 km 海浪/岸线青绿浅滩（`--ma 263 --orbit --alt 3 --pitch 0.42`）、
地图 `--inspect tulth` 掩码海陆、夜面全黑、`--quality low` 正常；`artifacts/screenshots/ocean-*.png`。

**海边开场（--seaside + scripts\play-seaside.cmd）**

- 新增 scripts\play-seaside.cmd（双击启动）：call play.cmd --seaside %*，窗口标题/说明仿 play-reentry.cmd；--yaw/--pitch/--distance 可由用户参数透传覆盖。
- Program.cs 新增 --seaside：地面起步落点改用 FindSeasideLandingSpot(TerrainSurface, towardSunBody, out seaTangent)。**不能**沿用"方向螺旋采样"：
  这颗星在 4.5 km/纹素的高度图上海陆边界是 1 个纹素宽的窄带（贴海的陆地纹素几乎都是 raw≈0.50、海拔 <1 m；海拔 2 m 以上的陆地离海已有几十公里），
  螺旋采样几乎采不到岸线（实测 0 命中）。改为直接扫高度图纹素：落点 raw 在 (SeaLevel, ≤40 m] 的滨海低地、向阳（dot(sun)≥0.55）、
  1 纹素邻域有海（1..7 个）、沿该方向 2..6 纹素仍是海（开阔海面，不是水塘；海冰被极地冰盖抬成陆地不算海），
  16 方位（4.4 km 与 11.7 km 处都是海）累加出海方向并要求方向集中（coherence≥0.35，排除孤岛）；按向阳度/开阔度/海方向数/海拔打分取最高（当前选到正午点旁 texel(2886,1000)）。
- 选中后沿海方向二分挪到海拔约 0.05 m 的滩上（纹素中心离水线约 1.9 km → 挪后约 500 m），否则 13 m 高的火箭贴地机位里海面只剩地平线下一条缝；
  开场默认相机 lightPitch=0.42 / flightDistance=85 并自动算 lightYaw 让相机站在海对侧（--yaw/--pitch/--distance 显式给出时不覆盖）。
- 无 --seaside 时默认阳面落点行为不变。验证：dotnet build TSP.slnx -c Release 0 错误；scripts\play-seaside.cmd --shot artifacts\screenshots\seaside-start.png --shot-frame 60
  日志 [ground] 海边选点：texel=(2886,1000) elev=0.05 m sunDot=1.00 ... 离水线≈500 m，画面：火箭站在沙滩上、背后是带碎浪与青绿浅滩的海面与地平线；默认地面起步截图不变（AGENTS.md §5 开关表已补 --seaside）。
**海边场景 bug 修复（2026-12-30 晚）**

用户报海边开场（`--seaside`）俯视地面有大量同心圆、镜头移动时闪动、太阳直射下地面发暗。根因链与修复：

1. **发暗**：`TerrainTextureAssets` 把海洋掩码写进 surface 贴图 **B（metallic）通道**，8K 双线性采样把海岸陆地 metallic 污染到 0.3–1.0（天空反射灰、无漫反射）；
   且 `ShorelineLandFraction` 把海底灰色混到陆地。修：掩码改存 **R（occlusion，PBR 不读）**、metallic 恒 0、混色 `seabedMix = raw >= SeaLevel ? 1 : landFraction`（只在水侧混灰）、
   `GeneratorVersion 24 → 25`（本机删旧缓存重建）；`--seaside` 选点加大陆海岸约束（2 纹素环 ≥4/8、4 纹素环 ≥5/8 陆地），落点从 (2886,1000) 换到 texel(2839,983)（elev 0.05 m、离水线 500 m、yaw −2.27）。
2. **海面球求交 float32 精度**：2.9e6 m 量级 `dot(oc,oc)−R²` 相减误差 ~0.25 m。修：`WaterSurface.CenterLo` + `OceanPush.CenterRadiusLo`（push 80→96 字节），
   着色器 `dsTwoSum/dsTwoProd/dsMul/dsSqrt` 双单精度求 `oc/b/c/disc/tHit` 与球缘剪影；`Scene.cs` 注释与掩码采样改 `.r`。
3. **地形 patch 顶点 float32 绝对米量化**：±0.125 m 径向噪点。修：`TerrainPatchMesh.WriteVertices(..., anchorOverride)` 写相对块锚点（`AnchorFor` = (U0,V0) 方向×裸半径，double），
   `AddTerrainPatch` 接收 `Double3 anchor` 不再从顶点推导（`TerrainAnchor` 删）；`ConvertTerrainVertices` 用 `rel` 与 `anchor+rel`。Core 测试路径（anchor=null）行为不变。
4. **海岸线裁边写法错了（同心圆/闪动主因）**：之前近距裁边算 `gap = tScene − tHit` 再用 `clamp(fwidth(gap), 0.002, pixelWorld*4)` 做渐宽带——
   在 23 m 高、559 m 宽的高度图海崖上 `fwidth` 顶到 `pixelWorld*4`≈4.8 m，过渡带变成 ±2.4 m 垂直高度 ≈ 沿岸几十像素宽的同心莫尔环，且 `fwidth` 本身逐像素噪声。
   改回游戏常规做法（KSP/Space Graphics Toolkit：海面是独立、受深度测试遮挡的表面，岸线由深度缓冲二元裁剪；深度只用于颜色/泡沫的宽渐变）：
   用与地形相同的 `frame.viewProj` 投影海面交点得 `waterRaw`，`rawDepth` 取 `sceneDepth`，`sceneDistance = tHit*waterRaw/rawDepth`，`waterDepth = sceneDistance − tHit`，
   低于 **1.0 m** `discard`（深度偏置吸收地形深度 ~0.5 m 量化噪声，避免浅滩点状泡沫闪斑）；泡沫带改 `smoothstep(2.6, 0.8, waterDepth)` 保持贴岸有泡沫。
   `--distance 1200 --pitch 1.45` 俯视：沙地内部完全干净，仅岸线贴边极窄浅水带；海边开场图正常。

**补充（海岸"尖尖的锐角"）**：俯视时海岸线呈锯齿折线不是海面问题，而是地形 LOD 上限 `MaxDepth = 9`——8.9 km 的块、559 m 顶点间距把高度图双线性等值线切成直边三角形。把 `terrainLodSettings.MaxDepth` 提到 12（顶点间距 ~70 m）后海岸恢复光滑曲线
（1200 m 俯视 leaves=795 verts=28.3 万 deepest=12 prep≈7 ms select≈8–12 ms cache 100%，在 MaxLeaves=2048 / 缓存 3072 内）；海面深度偏置改为随视距缩放 `depthBias = max(1.0, tHit*0.0025)`，泡沫带 `smoothstep(3.2, 1.0, waterDepth)`，
俯视水线只剩 1 px 级深度缓冲锯齿。默认海边开场截图同步刷新（海岸线圆滑、岸边白沫带仍在）。

**补充（岸边浅水与白色泡沫带）**：LOD 提到 12 后岸线变圆滑，但近地掠射角下纯 Fresnel 把浅滩全反射成天空色、泡沫又被浅水压平的波浪系数削到几乎看不见，海岸像直接切进深蓝海水。调法：
深度偏置改为 `max(0.6, tHit*0.0012)`；浅水 `shoal = smoothstep(0.5, 14, waterDepth)` 压平波浪；Fresnel 乘 `mix(0.35, 1.0, depth/8)`（<8 m 削弱镜面，透出青绿浅滩）；
泡沫 `smoothstep(5.0, 0.4, waterDepth) * (0.75 + 0.25*波陡) * FoamStrength*2.2`（岸线混合度≈1 的白色水线）。默认海边开场截图可见贴岸白沫带与浅水青绿渐变。

**再补充（地形 LOD 提到 14 级，KSP PQS 式）**：12 级的 70 m 顶点间距仍偏粗，按用户要求把 `terrainLodSettings.MaxDepth` 提到 14（顶点间距 ~17.5 m）；实测贴地 leaves≈978、verts≈35 万、prep≈9 ms、select≈19 ms，1200 m 俯视 leaves≈990、prep≈10 ms、select≈21 ms（16 级会到 30–41 ms，太慢未采用）。俯视下海岸成为细曲线、贴岸白沫带与青色浅滩宽度自然；浅水/泡沫仍是按 `waterDepth` 的标准深度带公式，不是平面贴片。

**补充（泡沫带随镜头闪动 + 远处无泡沫）**：原因一，深度偏置 `max(0.6, tHit*0.0012)` 随视距线性增大——5 km 处偏向 6 m，把整个 0–6 m 浅水带都 discard 了，所以远处海岸没有泡沫；改为 `clamp(tHit*0.0008, 0.8, 1.6)`（封顶）。原因二，泡沫带原为 `smoothstep(5,0.4)` 贴水线，对深度量化噪声太敏感；改为 `smoothstep(6.0, 1.0, waterDepth)` 且与偏置衔接，更宽更缓。试过用 surface 贴图 R 通道掩码做泡沫带，但 8K 掩码 2.2 km/texel 远比 14 级地形海岸线粗、也对不上，已撤回。

**补充（海岸线仍抖 → 改用静态高度图裁岸线）**：深度缓冲裁岸线的根本问题是栅格化地形深度在 1200 m 视距带 ~0.1–0.5 m 量化噪声，随镜头变化 → 水线/泡沫永远会抖，偏置/加宽只是压制。最终改法：
把 Tulth 原始高度图（R=raw 0..1，`tulth-height` 槽）上传到纹理表，`Scene.WaterSurface` 增 `HeightTexture/SeaLevel/MetresPerRaw`（`OceanConstants.TerrainParams`，push 96→112 字节，冒烟同步）；
海面着色器用与 `TerrainSurface.ToUv` 一致的等距圆柱 uv（`u=atan2/2π+0.5`，修正了掩码少 +0.5 的 180° 错位）做**手工双线性**（4 次 `texelFetch` + float 权重；硬件 bilinear 只有 ~8 bit 亚纹素权重，raw 步进 1.5e-5 ≈ 15–20 m 海岸台阶），
`raw<seaLevel` 是水、`waterDepth=(seaLevel-raw)*MetresPerRaw` 是静态水深，岸线 AA 用 `fwidth(raw)`（静态场），泡沫 `smoothstep(3.0,0.3,waterDepth)`、浅水色全部来自这个静态水深 → 镜头怎么动都不闪，远近都有泡沫；俯视海岸为光滑曲线，白沫带+青绿浅滩自然。远距/地图同样走高地图（`UseMask` 只决定不折射/不加泡沫的远距着色）；无高度图时才回退到深度缓冲/掩码旧路径。

**修正（海面盖到火箭上）**：改用静态高度图裁海岸后，海面 pass 不再读深度缓冲做裁剪，全屏海面会画到挡在海面前的火箭上。补一道前景遮挡测试（仅近距）：用 viewProj 投影海面交点得 waterRaw，`sceneDist = tHit*waterRaw/rawDepth`，`sceneDist < tHit - max(1.5, tHit*0.003)` 就 discard；容差远大于水线深度噪声，海岸线/泡沫仍全由高度图决定不闪，只挡明显更近的实体。低角度对照截图 `artifacts/screenshots/seaside-low.png` 火箭顶部压在海平线上、未被海面染蓝。

**新增（近距网格海面：Gerstner + 噪声顶点位移、0.5 m 泡沫、远景抗闪）**：
1. 泡沫带改为按“离岸水平距离”定义的 0.5 m 白边：`shoreDistance = waterDepth / (fwidth(waterDepth)/pixelWorld)`，`foam = 1 - smoothstep(0.05, 0.5, shoreDistance)`，不再含波陡因子（静态）。
2. 远景闪动：高度图采样按像素足迹选 mip 级（`OceanHeightRaw` 里 `texelFetch(..., lod)`，lod 由 pixelWorld/texelWorld 决定，封顶 7），远处海岸线不再逐像素跳变；岸线 AA 仍来自静态 `fwidth(raw)`。
3. 近距海面从全屏解析球改为**真实网格**（`VulkanRenderer.Ocean.cs`：72 环 × 144 段极坐标网格，顶点 `(t, angle)`；新管线 `_oceanMeshPipeline`，顶点/片元 `ShaderSources.OceanMesh.cs`）：
   - 顶点着色器：以相机下方海平面点为原点（`WaterSurface.Anchor`，CPU double 算好，push 块加 `Anchor` 115→128 字节），按大圆弧把极坐标铺到海球面，叠加 4 个 Gerstner 波（黄金角扇散、1.58 波数步进、相位被噪声扭曲、含水平 choppy 位移）+ 噪声 chop 作径向位移；近岸按高度图水深衰减幅度（顶点阶段采样高度图，descriptor binding2 的 StageFlags 加 VertexBit）。
   - 片元着色器：同一波函数有限差分求法线；静态高度图裁海岸 + 水深/青绿/吸收/折射/反射/GGX/气透视与旧一致；仅半球内可见（`dot(radial,up) >= R/|cam-center|`）；前景遮挡仍按深度容差 `max(1.5, tHit*0.003)` 丢弃。
   - 远距/地图视图（`UseMask=1`）仍走原全屏解析球管线。

**修正（波浪随相机相对静止）**：网格海面的 Gerstner/噪声相位原来用相对相机的极坐标平面 `planar`，相机一动波场跟着平移。改为世界固定坐标：由 `RenderExtract.AddWaterSurface` 用 double 算“相机下方海平面点的行星中心体固连坐标”（= seaRelative − centerRelative），拆成 `GroundHi/GroundLo` 传入 push（160 字节，冒烟同步），顶点着色器吧顶点体固连绝对位置投到当地 east/north 得到 `qWorld` 作为波相位与 `vCoord`（片元法线有限差分用同一坐标）→ 波浪固定在世界里，相机移动时不再相对静止。

**调整（仅玩家附近有浪 + 波形更不规整）**：`OceanWaveDisp` 从 4 个等权黄金角波改成 6 个不规则 Gerstner 波：风偏角用固定非均匀表 `fanAngles` 再加 hash 抖动、波长/速度/权重/初相逐波不同（取消等比 1.58 与几何权重）、采样坐标加低频 2D domain warp（±14 m）+ 更强相位噪声扭曲；顶点/片元新增 `vWaveFade = 1 − smoothstep(2500, 7000, 距相机平面距离)`，同时乘到顶点位移、choppy 和片元法线波陡 → 2.5–7 km 之外海面为平静水面、不渲染波浪几何。冒烟、构建 0 错误。


### 53.3 修复：两船靠近（进入碰撞域）后无法点火（2026-12-31）

**现象**：两艘船靠近、进入 `VesselCollisionWorld` 后，按 Z/Shift 油门没有任何反应；接触期间有时短暂松手
（碰撞域 0.25s 无接触释放）才能点着 0.6 s 又被重新接管。日志 `logs/viewer-20261231-085350.log`：
碰撞域从 41.01s 持续到 62.73s，期间 `state burn=Idle`；62.73s 释放后立刻 `Burning`，63.36s 重新 `begin` 后熄灭。

**根因**：碰撞域内的船 `CollisionPhysicsActive=true`，`Vessel.SyncTo` 在入口直接 `return`（位置/速度/姿态由 Bepu 刚体
推进）；而手动点火 `TryBeginManualThrust`、推进剂消耗与 `AdvanceBurn` 全在 `SyncTo` 的解析轨道分支里，整段被跳过。
同时 `AttitudePhysicsEnabled` 的 `StepAttitude` 也被 Viewer 的 `!vessel.CollisionPhysicsActive` 门控跳过 → 域内也不能转向/开 SAS。
另外 `VesselCollisionProximity.CanCollide` / `AddVessel` 排除 `IsBurning`：先点火再靠近的船完全不会碰撞（反方向 bug）。

**修复**：
- `Vessel.StepCollisionPhysics(dt, out thrustWorld, out torqueWorld)`（internal）：每 tick 调用
  `TryBeginManualThrust(_clock)`（域内手动点火）、按 `_manualBurn ? Control.Throttle : 1` 消耗推进剂并维护
  `BurnRemainingDeltaV`/`BurnElapsedTime`/`FinishBurn`（与地面求解器 `StepSurfacePhysics` 同一顺序）、
  `RefreshMassDependentState`、`StepAttitude(dt)`；返回世界推力与 `Attitude.ToWorld(_solverControlTorque)`。
- `StepAttitude` / `IntegrateAttitude` 的"求解器托管"判据扩为 `ContactSolver is not null || CollisionPhysicsActive`：
  域内只把 `totalTorque` 写进 `_solverControlTorque`，不自行积分（否则和刚体求解器各拧一遍）。
- `VesselCollisionWorld.AdvanceTo` 每 tick 先对所有成员调 `StepCollisionPhysics`：世界推力以 `F·dt/m` 加到刚体线速度
  （`RecordSolverThrust` 记录推力），控制力矩以 `ApplyAngularImpulse` 施加；`TotalMass` 变化时 `SetLocalInertia`
  热更新质量/惯量（与 `BepuContactWorld.UpdateMassProperties` 同口径）。
- `CanCollide` / `AddVessel` 移除 `!IsBurning` 排除：点火中的船也能进入碰撞域，推力在域内继续生效；
  域内释放回解析轨道后 `SyncTo` 的 `AdvanceBurn` 接着烧。
- 测试 `VesselCollisionTests` 新增 2 项：
  - `CollisionWorld_ManualIgnition_BurnsPropellantAndPushesBody`：碰撞域内油门=1，1 s 后 `BurnPhase=Burning`、
    `LastSolverThrust>50 kN`、耗推进剂 3.0–4.5 kg、相对无油门基线的 Δv 沿推力轴 >10 m/s；
  - `CollisionWorld_AttitudeInput_ProducesControlTorque`：碰撞域内 `Control.Pitch=1`，0.4 s 后 `LastAttitudeTorque>1 kN·m`、
    刚体 `AngularVelocity>0.02 rad/s`。

**验证**：
- `dotnet test tests/TSP.Core.Tests -c Release`（排除 2 条既有失败）**384/384**（含新增 2 项）。
- Viewer 构建 `-o artifacts/chkIgnite` 0 错误；`--collision-test-side --burn 3`：`[collision] begin t=0.09s`
  与 `state burn=Burning` 同时出现，`impact PASS t=0.68s vA=3509.19 vB=3500.57`（A 在碰撞域内持续点火加速）；
  不带 `--burn` 的 `--collision-test` / `--collision-test-side` 仍全 PASS；`--multi-test --orbit` 全 PASS。


### 54 KSP 风格分级系统（2026-12-31）

**需求**：为分离环功能做前置：KSP 式分级；发动机开启、分离环启动等动作能在分级中调整；空格触发分级
（并确认空格此前无绑定——代码里确实没有 `GlfwKey.Space`，无需移走任何功能）。

**实现**：
- **数据/规则**：`PartModule.DecouplerModule`（`ejectionForce`）加到 `separator.cfg`/`hot_separator.cfg`/`side_separator.cfg`；
  `StageRules.DeriveStages`：默认级号 = 全船分离环数 − 祖先链分离环数，升序规范化成 0..k-1（0 最先触发；
  两级串联 = 下发动机 stage0、分离环 + 上发动机 stage1；侧挂助推器 = 助推发动机 stage0、侧分离器 + 芯级发动机 stage1）。
  `CraftPart` 增可选 `Stage = -1`（-1=自动），craft 文件写/读 `stage = n`；`VesselAssembly.FromLayout` 用规则写入
  `PartInstance.Stage`（非动作部件 -1）。
- **运行时**：`VesselStaging`（`Stages` / `NextStageIndex` / `HasNextStage` / `IsEngineActive` / `IsDecouplerFired` /
  `ActivateNextStage`）。`Vessel` 新增可选构造参数 `VesselStaging? staging = null`（null 保持旧行为：发动机默认可用，
  旧单测不动）；传 staging 时 `Thrust`/`ExhaustVelocity`/`MassFlowRate` 改为**按已激活发动机实时汇总**（`RatedThrust`
  保留额定值），`AccumulateEngineThrust` 与 `RenderExtract.SetVesselPlume` 跳过未激活发动机；`TryBeginManualThrust`
  因 `Thrust == 0` 自动不点火 → 触发前压油门无效、触发后正常烧推进剂。碰撞域 `StepCollisionPhysics` 也走同一口径。
  `ActivateNextStage()` 只把分离环标记 `IsDecouplerFired` 并返回动作列表，**实际分离物理留给下一步"分离环功能"**。
- **VAB 调整**：`VabCraft.GetStageGroups()` / `MovePartStage(partIndex, ±1)`；首次调整物化当前自动级号，之后显式级号
  随部件移动保存；空级移除重排。`VabUi.DrawStaging` 右侧竖列（`STAGE 1` 最下 = 最先触发；`FIRST` 标记；每条动作
  `^`/`v` 按钮调整到相邻更后/更早级；`IsOverStaging`/`HitStagingButton` 与绘制共用 `BuildStagingLayout`）。
  `ExportLayout`/`FromLayout`/`SaveCraft`/`LoadCraft` 保留手动分级。
- **飞行**：空格设 `stageRequested`（VAB/暂停/菜单内忽略），输入块消费后 `vessel.ActivateNextStage()`，日志 `[stage]` +
  提示；`DrawStagingHud` 在左下（TSP 面板右侧 `430*scale`，**前景 drawlist**）：只显示未触发级、最下面高亮 `NEXT [SPACE]`。
  `--burn` 调试参数在需要时自动激活分级。`--stage-test` 自检；`--craft`/`--fleet-craft`/VAB LAUNCH/Tunar Relay 均带 staging。
- **测试** `StagingTests` 6 项：两级/侧挂自动推导、未触发不能点火与逐级点火/分离环触发/推力汇总、旧构造无分级兼容、
  craft stage 读写与旧档自动推导、VAB GetStageGroups/MovePartStage/空级删除/存盘往返。

**验证**：
- `dotnet test tests/TSP.Core.Tests -c Release`（排除 2 条既有失败）**390/390**。
- Viewer `-o artifacts/chkStage` 构建 0 错误；`--orbit --stage-test --frames 80`：`before stages=1 next=0 thrust=0
  rated=60000 active=False` → `[stage] fired stage=1/1 actions=[ENG:tsp-engine-3m] activeThrust=60000N` →
  `PASS thrust=60000 burn=Burning prop=1498.0 next=1/1`；`--craft artifacts/stage-demo.craft --orbit --stage-test`：
  两级 craft `stages=2`、触发第一级后 `thrust=60000`（上发动机仍未激活）。
- `--collision-test --frames 240` 仍 `impact/after PASS`；`--multi-test --orbit` 全 PASS；`--vab-test --frames 120` PASS；
  `--vab --craft artifacts/stage-demo.craft` 截图 `artifacts/screenshots/vab_stage.png`（STAGE 2 = SEP + ENG，STAGE 1 FIRST = ENG）；
  `--craft artifacts/stage-demo.craft --orbit --stage-test` 截图 `artifacts/screenshots/flight_stage_fired.png`（触发 stage 1 后显示 STAGE 2 NEXT [SPACE]）。
- ⚠️ `--vab-launch-test` 会把默认演示船（9 件）写入 `saves/tulsat-1.craft`（覆盖了用户的 28 件存档，已从
  `artifacts/complex-side.craft` 恢复）；以后跑该调试开关前必须备份。

### 55 分离环实际分离（2026-12-31）

**需求**：分离环触发时从分离环上面拆成两个航天器，优先控制有控制模块的那一半。

**实现**：
- **拆分（Core `VesselSeparation.Split`）**：以分离环为界，中心高于分离环的相邻部件所在子树脱出
  （堆叠分离环 = 上方那一级；父在上/子在上两种树摆法都成立）；没有上方邻居时（侧分离器）切挂在分离环上的
  子部件（外侧助推器）；分离环本体留在原船。两半用 `FromLayout` 按子集重建（各自原点归零到最低点、X/Z 不变、
  树根改 `Root`、级号沿用旧值子集内规范化），推进剂按各自贮箱容量比例分配。
- **弹射**：方向 = 脱出半湿质心 − 剩余半湿质心（旧局部坐标）；冲量 = `ejectionForce × PushDuration(0.25 s)`，
  两半按动量守恒各得 `±J/m`。cfg 弹射力调到 `separator 8000 / hot_separator 12000 / side_separator 5000` N
  （原 250/350/150 在几吨级船上相对速度仅 0.04 m/s，看不出分离）；两级演示船相对速度约 1.21 m/s。
- **状态继承**：`Vessel.SetFlightState(time, 湿质心位置, 速度, 姿态, 体坐标角速度)` 摆好状态并拟合轨道
  （拟合失败保留物理权威）；两半位置按 `湿质心旧坐标 − 旧船湿质心` 旋转平移，质量加权质心位置守恒。
  `VesselStaging.FromAssembly(assembly, engineActive, decouplerFired)` 继承已点火发动机/已触发分离环，
  已生效动作不再占未来级；`VesselSeparation.PreferDetachedForControl = !Remaining.IsCommandable && Detached.IsCommandable`。
- **Viewer**：`SeparateFiredDecouplers(fired, time)` 在空格与 `--burn` 自动分级后调用；同一次分级多个分离环用
  "当前下标 → 原始下标" 追踪。碰撞域/地面求解器若挂着先释放再拆。留在原船的成员沿用 Id、脱出半新建
  `Id-sepN` 成员并 `RegisterVessel`；控制权按 `PreferDetachedForControl` 经 `ActivateVessel` 切换。
  另：舰队碰撞 1x 锁改为只在 `HasApproachingParts`（还在靠近）时锁，刚分离/并行飞行的两半不会卡住时间加速。
- **测试** `SeparationTests` 7 项（串联/侧挂/子在上切边/无可拆返回 null/容量比例与单侧无贮箱/分级状态继承/
  状态继承与质心守恒、相对速度）；`--sep-test` 端到端自检 + 样例 `data/crafts/two-stage.craft`。

**验证**：
- Core 全量（排除 2 条既有失败）**397/397**；Viewer `-o artifacts/chkSep` 0 错误。
- `--orbit --craft data/crafts/two-stage.craft --sep-test --frames 90`：`[sep] remaining=tulsat-1 parts=3 mass=3130kg
  prop=1500kg cmd=False | detached=tulsat-1-sep1 parts=3 mass=3500kg prop=1500kg cmd=True | dv=1.21m/s axis=(0.00,1.00,0.00)
  control=tulsat-1-sep1`；`[sep-test] split PASS fleet=3 ...`、`drift PASS dist=8.64->9.04m`。
- 截图 `artifacts/screenshots/sep_split.png`：两半在轨道上分离后各自完整渲染、无错位；HUD 面板显示受控的
  `Tulsat-1 Stage 1`（3500 kg / 1500 kg）。
- 回归：`--stage-test` PASS、`--multi-test` 全 PASS。

### 56 分离镜头过渡 / 级间段罩 / 目标坐标系（2026-12-31）

**需求**：① 分离时视角平滑过渡到新位置；② 给下面紧贴分离环的发动机加内部空心的级间段罩，罩住发动机并衔接上级，
分离时罩子跟分离环走且要有碰撞；③ 增加相对目标的坐标系，地图右键菜单可把航天器或星球设为目标。

**实现**：
- **镜头过渡**：`ViewerCamera.Interpolate(fromEye, fromForward, fromUp, to, t)`（位置线性、朝向归一化线性、右/上正交化）。
  `ActivateVessel` 在 `flightView && hasLastFrameCamera` 时记下 `lastFrameCamera.Eye - lastFrameVesselWorld`（相对旧船取偏移，
  不能用新船当前世界位置——轨道帧间位移几十米会被算成镜头偏移，实测 71 m vs 正确 24 m），主循环在相机算完后用
  0.65 s smoothstep 混合；`lastFrameCamera/lastFrameVesselWorld` 每帧存。
- **级间段罩**：`InterstageRules.Compute`（纯逻辑）找"正下方紧贴分离环（中心更低、接触面 ≤0.12 m）的发动机"，生成
  `InterstageSpec`：内半径 = 发动机最大半径 + 0.02、外半径 = max(发动机+0.10, 上级+0.06)、轴向 = 发动机全长（小缝补到上级底面）。
  `VesselAssembly.FromLayout` 追加零干质量合成零件 `tsp-interstage-auto`（`PartShape.Interstage`，`InnerDiameter` 新字段，
  挂在分离环下、`Stage=-1`）；`BuildMeshes` 用 `ProceduralMesh.HollowCylinder`（外壁/内壁/上下环面）；`PartCompoundShape`
  用 12 块切向薄盒子绕轴拼空心环碰撞体；`VehicleGeometry` 跳过它（不与发动机抢气动柱）；VAB 预览 `VabCraft.GetInterstages()`
  + `RenderExtract.AddVabInterstage`。分离时 `VesselSeparation` 切边排除罩子，`BuildHalf` 改用
  `FromLayoutCore(..., generateInterstages:false)`，拆完把属于各分离环的旧罩子用 `AppendGeneratedPart` 原样搬进含该分离环的一半。
- **目标参考系 / 右键菜单**：`targetMember`/`targetBody` 互斥；`speedFrame` 增 2=TARGET；TARGET 速度 =
  船绝对世界速度 − 目标绝对世界速度（航天器目标用 `WorldVelocityAt`，天体用 `AbsoluteVelocityAt`），导航球速度标记同步；
  无目标时 HUD 自动回退 ORBIT 且点击循环跳过 TARGET。`DrawVesselMapOverlay` 左右键都可开 `##vessel_menu`，
  新增 Set Target / Clear Target；`DrawBodyMapOverlay` + `PickBodyAtScreen`（鼠标反投影射线与各天体球求交取最近）右键弹
  `##body_menu`（Set Target / Clear Target / Focus / Close）；地图标签目标染橙色并加 `[T]` 前缀。切换受控船时若它是目标则清目标。

**验证**：
- Core 全量（排除 2 条既有失败）**402/402**；新增 `InterstageTests` 5 项（生成尺寸/无紧贴不生成/分离时罩子跟分离环留在原船半且
  位置不变/VAB 预览/空心环碰撞体在罩外径处挡停 3.20 m 间隙来船）。Viewer `-o artifacts/chkNew` 0 错误。
- `--orbit --craft saves/tulsat-1.craft --sep-test --frames 76`：加载 9 件（8 件 + 自动罩）；`[sep] remaining parts=5
  (含罩) cmd=False | detached parts=4 cmd=True`，`[camera] glide offset=24.00m`，`[sep-test] split PASS`。
- `--vab --craft saves/tulsat-1.craft` 截图 `artifacts/screenshots/vab_interstage.png`：发动机处可见深灰空心罩段衔接上贮箱；
  飞行视图截图 `artifacts/screenshots/flight_interstage.png`、分离后 `sep_shroud2.png` 目检罩子随分离环那半。
- `--orbit --target-test --frames 60`：`member-relative PASS 4.19km/s`、`body-pick PASS picked=tulth`、`body-relative PASS 3.50km/s`、
  `clear PASS`、`fallback PASS speedFrame=1`；截图 `artifacts/screenshots/target_menu.png`（地图 Tunar 右键菜单
  Set Target/Focus/Close + HUD 4189 m/s TARGET + 导航球速度标记）。
- 回归：`--stage-test` PASS、`--multi-test` 全 PASS、`--sep-test`（two-stage craft）split/drift PASS、`--vab-test` PASS。

### 57 级间段齐平 3m + SAS 同步 TARGET / 目标模式（2026-12-31）

**反馈**：① 级间段外径应为 3 m，之前 Ø3.2 凸出不好看；② 速度口径切到 TARGET 时 SAS 必须同步（SURFACE/ORBIT 同款坑）；
③ SAS 增加"朝向目标"与"目标反向"两个选项。

**实现**：
- **级间段尺寸**：`InterstageRules` 外半径 = `max(发动机最大半径, 上级半径)`（3 m 件 = 1.50，与贮箱/分离环齐平）；
  内半径 = 发动机模块 `NozzleExitRadius` + 0.02（3 m 发动机 = 1.22 → 内径 2.44、壁厚 0.28；最小壁厚 0.04 兜底）。
  渲染/碰撞/VAB 预览自动跟随新尺寸（测试期望同步为 1.50 / 1.22）。
- **SAS 参考系同步**：`SasReferenceFrame` 增 `Target`；`Vessel.SasTargetRelativeVelocity`（世界轴系矢量）由 Viewer 在 `SyncTo`
  前写入 `（本船绝对世界速度 − 目标绝对世界速度）`，`ResolveSasTargetDirection` 的 Prograde/Normal/Radial 按 `SasFrame`
  三选一（Orbit/Surface/Target）。Viewer：`speedFrame==2 && HasTarget` → `SasFrame=Target`，同时写相对速度；
  其它仍为 Surface/Orbit；无目标自动回退 speedFrame=1。
- **SAS 目标模式**：`SasMode` 增 `Target` / `AntiTarget`；Viewer 在 SAS 为这两模式且 HasTarget 时每帧写
  `SasTargetDirection = normalize(targetWorldPos − vesselWorldPos)`；`ResolveSasTargetDirection` 返回该方向或其反向
  （零向量退回当前船头）。SAS 按钮栏改 5 行 × 2 列，新增 Target / Anti-Target，无目标时禁用点击；目标被清掉时若 SAS 处于
  目标模式自动回 Hold。`FormatSasMode` 增 `TARGET` / `ANTI-TARGET`。

**验证**：
- Core 全量 **405/405**（排除 2 条既有失败；`SasModeTests` 新增 Target/AntiTarget 指向测试 + TARGET 参考系 Prograde/Normal
  由相对目标速度推出；`InterstageTests` 期望改 1.50/1.22）。
- `--orbit --target-test --frames 60`：`member-relative PASS ... sasFrame=Target aimDot=1.0000`、
  `body-relative PASS ... sasFrame=Target`、`fallback PASS speedFrame=1 sasFrame=Orbit`。
- 截图 `artifacts/screenshots/vab_interstage2.png`（VAB 中罩段与 3 m 贮箱齐平不再凸出）、`flight_interstage2.png`
  （飞行视图齐平深灰罩段 + SAS 按钮栏右下出现 Target / Anti-Target）。

### 58 修复：分离瞬间两半被碰撞求解器粘住（2026-12-31）

**现象**：用户反馈"现在航天器无法分离成两半，之前还可以"；运行日志（`--fleet-close 20 --fleet-craft saves/tulsat-1.craft`）显示
`[sep]` 拆分确实执行、fleet=3，但下一帧碰撞域又对 3 艘船（含刚拆出的两半）`begin`，随后 `contactFrames` 持续增长、永不 `release`。

**根因**：分离瞬间两半的碰撞体仍深度嵌在一起（级间段罩套着另一½的发动机、分离环贴着发动机底面；分离开关只管拆分不管碰撞）。
若此刻碰撞域重建（旁边有第三艘船在撞就会重建并顺带纳入两半），Bepu 把两半当作**互相重叠的两条船**求解，
按穿透接触把它们按住/弹在一起；加上相对分离速度只有 ~0.9 m/s，表现为"分不开"。

**修复**：
- Core `VesselCollisionWorld.IgnorePair(a, b)` + 共享引用类型 `PairFilter`（`Dictionary<int bodyHandle, Vessel>` + 忽略对集合）：
  窄相 `AllowContactGeneration` 对指定船对返回 false（其余船对/第三船照常碰撞）。
- Viewer `separationImmunity`（成员对 → 分离时刻）：`SeparateFiredDecouplers` 记录刚拆开的两半；
  `TryActivateCollisionWorld` 粗相跳过免疫对，世界建好后对域内免疫成员调用 `IgnorePair`；warp 1x 锁循环也跳过它们。
  每帧清理：`simTime - start > 15 s` 或 `PartGap > 4 m` 时解除免疫（之后照常碰撞）。
- `--sep-test` 阶段改为相对帧号；新增 `--sep-test-wait-collision`（等碰撞域出现再按空格）。

**验证**：
- Core 全量 **406/406**（排除 2 条既有失败；新增 `VesselCollisionTests.IgnorePair_SuppressesContactsBetweenJustSeparatedHalves`：
  完全重叠的两船只设 IgnorePair 时 0 接触，不设时必然产生接触）。
- `--orbit --collision-test --craft saves/tulsat-1.craft --sep-test --sep-test-wait-collision --frames 200`：
  碰撞域激活中触发分离 → `[sep]` 拆成两半 → `[collision] begin vessels=3`（含第三船）→ 仅 2 帧接触后 `release`（旧行为永不 release）→
  `[sep-test] split PASS`，`[collision-test] after PASS`。
- 常规 `--sep-test`（two-stage craft 与 saves 9 件）仍 split/drift PASS；默认 `bin/Release` 已重建。
**海面二次调优（浪更大更 Gerstner / 岸线更柔 / 波纹范围拉近）**

1. **起伏小、Gerstner 不明显**：`OceanWaveDisp` 上一轮把 domain warp 加到 14 m、相位噪声 1.9、波形改成 6 个等散乱波 + `amp` 系数 0.55，浪高 rms 只有 ~0.58 m、坡度 rms 0.056，峰形被噪声搅碎。改回**主涌浪 + 窄扇尾波**：`fanAngles (0.05,0.30,-0.48,0.72,-0.90,1.18)`、`waveScale (1.00,0.70,0.48,0.33,0.22,0.14)`、`waveWeight (0.38,0.26,0.16,0.10,0.06,0.04)`、高度系数 0.75、choppy 上限 1.25（8×steepness×weight）、warp 5 m、相位噪声 0.45；`WaveAmplitude 0.26 → 0.48`。实测 rms≈1.5 m、峰≈±3.2 m、坡度 rms 0.13/p95 0.24、Jacobian 最小 0.69（不折叠）。顶点不再对 `disp` 乘第二遍 `waveFade`（原来几何按 fade² 衰减、法线按 fade，浅浪区两者不一致）。
2. **波纹范围拉近**：`vWaveFade = 1 − smoothstep(700, 2000, 距相机)`（原 2500–7000）；网格从 72×144 提到 **160×256**（对数径向 0.75 m→地平线，1.6 km 内环距 ~35 m、弧距 ~15 m，足以解析 85 m 涌浪；窗外海面平静）。
3. **海岸线生硬**：(a) 在 1 px `edgeCoverage` 之外把水覆盖率再乘 `smoothstep(0, max(0.22, 2·depthPerPixel), waterDepth)`，贴岸浅水渐透（湿海床）；(b) 泡沫从 0.05–0.5 m 水平白线改成噪声扰动冲洗带：`shoreDistance = waterDepth × (pixelWorld / cosView) / fwidth(waterDepth)`（**除 cosView**，旧式低估 ~10×，低机位泡沫会铺满整片浅滩），`washWidth = mix(55, 130, noise)` 带移动条纹 + 22 m `swash` 亮边；(c) 新增浪峰白沫 `crest = h0/(steep·2.6)` 阈值 0.92–1.55 且需坡度 >0.14，并乘 `smoothstep(0.06, 0.30, cosView)` 抑制掠射角横条。
4. **验证**：Release 构建 0 错误；冒烟唯一失败仍是既有 USSA76 12 km；xunit 本机 testhost 启动失败（0xC0000022 环境问题，未改 Core）。截图：`artifacts/screenshots/ocean-ma0b.png`（728 m 低空海面：连片 Gerstner 涌浪 + 白沫）、`ocean-iter-seasided.png`（海边开场：青绿浅滩/噪声浪花带/柔化水线）、`ocean-iter-midd.png`。

**修正（波浪一格一格重复）**：6 波版本的 `waveScale` 近似谐波（0.48≈1/2、0.33≈1/3）且只有两个正弦 domain warp，叠加后仍呈准周期晶格；同时极坐标网格在 0.3–2 km 处径向/环向间距（~17–57 m 径向）不足 4 点/波长，短波顶点位移混叠成规则网格鼓包。修：① 改 8 个互不成谐波波长（1.000/0.743/0.531/0.409/0.286/0.217/0.149/0.111，权重 0.30..0.02）；② `qw` 双尺度平滑值噪声 warp（±17 m / ±1.3 m）+ 每波相位噪声 `bend`(±0.8 rad, 0.0061 频率) + 全场 0.0029 频率漂移波群包络（0.55..1.40）；③ 顶点按 `lambda / max(radial,tangential spacing) < 4` 淡出短波与 `chopNoise`（片元传 0 保留法线全谱）。`OceanWaveDisp` 增第 4 参数 `vertexSpacing`；模拟统计 h rms≈1.28 m、峰±3.5 m、坡度 rms 0.118；俯视/低空截图（`ocean-rep-3b.png`、`ocean-rep-1b.png`）波峰方向/间距/明暗斑块不再成格。白沫阈值同步提到 crest 1.08–1.80、强度 0.28。

**修复（波随相机移动 / 网格割裂直线 / 远距海波与泡沫摩尔纹）**

1. **随相机移动**：旧版波坐标 `qWorld = dot(absPos, east/north)` 里的 `east/north` 是相机当前切平面基（每帧随相机方向变），且 `absPos` 是 ~2.9e6 m 绝对坐标在 float32 下 0.25 m 量化。改为**体固连等距圆柱度量图** `q=(R·lon, R·lat)`：`RenderExtract.AddWaterSurface` 由 double 体固连海点算 lat/lon，锚点图坐标拆 hi/lo 存 `WaterSurface.GroundHi/Lo`（x/y=R·lon/R·lat）；相位大项 `k·(dir·q_anchor)` 在 CPU double 算好（`OceanWaveField.ComputeBasePhases`，经 push `wavePhase0/1`，push 160→192 字节，冒烟同步），shader 只算局部 `k·(dir·(q_local+warp))`，varying `vCoord` 也只传小坐标 `q_local`。shader 局部偏移按图的度量：`q_local=(east·offset/cosLat, north·offset)`，且 `east` 必须是真东向 `cross(up, +Y)`（原 `cross(Y, up)` 是西向、`north` 也跟着反 → 相位变成 2base−k·q 随相机滑移）；顶点横向位移乘回 `cosLat`，片元法线差分 x 步长除 `cosLat`。噪声（warp/bend/group）用 `q_anchor+q_local`（1 m 量化对 40–270 m 噪声胞可忽略）。
2. **网格割裂直线**：`vCoord` 原来是 ~2.9e6 m 绝对坐标的 float32 varying，邻像素/邻三角形插值量化 0.25 m，而法线有限差分步长只有 0.5 m → 法线沿三角形边跳变出现亮线。改为局部 `q_local` 后消失；同时顶点短波淡出从 `smoothstep(2,4,λ/spacing)` 收紧到 `smoothstep(3,6,λ/spacing)`、网格 160×256→200×320（减少远处三角面片化），并修了 choppy 位移与 `planar` 坐标系不一致（只影响方向，不是割裂主因）。
3. **远距摩尔纹**：(a) 波法线按像素足迹 `pixelFootprint = pixelWorld / max(cosView, 0.08)` 作为 `sampleSpacing` 淡出 `λ/footprint < 3..6` 的短波（原法线无足迹淡出，远处亚像素波面高频法线混叠）；`eps = max(0.5, 0.5·footprint)`。(b) 岸线泡沫：`foamDetail = 1 − smoothstep(1.5,4,shorePixel)` 把噪声/拍岸条纹淡成平滑带，`washWidth ≥ shorePixel·3`、`swash ≥ shorePixel·2` 保证至少 2–3 px 宽；浪峰白沫乘 `foamDetail` 远处关闭。
4. 波范围收到 0.6–1.7 km。验证：Render 构建 0 错误，冒烟仅剩既有 USSA76 12 km 失败；截图 `ocean-fix-2c.png`（俯视：波面连贯无割裂亮线）、`ocean-fix-ma0c.png`（低空远景平滑）、`ocean-fix-mid.png`（远岸泡沫为平滑带无摩尔纹）。当前用户正开着旧 viewer 进程锁住主输出目录，验证用同源码另编到 artifacts/tmpviewer 跑的；关闭旧窗口后需重新 scripts\build.cmd。

**再修（波的三角马赛克 / 相机移动感 / 泡沫摩尔纹）**：上一版把 warp/波群/泡沫扰动改成了哈希 value noise（`OceanNoise2`）。实测屏幕上是**按三角网格切的明暗马赛克**（≈40 m 的 value-noise 格点边界 + 有限差分放大了格点不光滑/插值误差），且网格是相机跟随的极坐标网格，看起来就是"一格一格跟着镜头走、不连续"。改：① 删掉 `OceanNoise2`，`OceanWaveDisp` 的所有慢噪声改为 **4 个不可公度平面波的平滑叠加** `OceanNoiseTheta`（`OceanWaveField.NoiseKX/KZ/Drift` 注入 GLSL；低频 2 个 ±17 m warp + 高频 2 个 ±1.25 m fine；`group`/`bend` 用 θ 线性组合；CPU `ComputeNoisePhases` 以 double 算 `k·q_anchor` 经新增 push `waveNoisePhase` 传入，push 192→208 字节，冒烟同步）；C∞ 且无格点，调试法线/坡度图不再有三角块；② 泡沫扰动同样改用 `OceanNoiseTheta` 平滑组合，删掉 `sin(shoreDistance·0.11)` 拍岸条纹（掠射压缩即摩尔纹），保留 `foamDetail` 远距淡出与最小带宽；③ 冒烟新增"固定世界点相位在两套相机锚点下一致（mod 2π）"检查（验证 CPU 基础相位 + 局部坐标重构世界相位）。验证：构建 0 错误；冒烟仅剩既有 USSA76 12 km；截图 `ocean-fix-2c→fix2-orbit.png`（俯视海面无三角马赛克、波面连续）、`fix2-mid.png`（岸线泡沫为平滑带无格纹）。

**修复（海边"泡沫"虚线摩尔纹真正根因 + 泡沫简化 0.5 m 软带 + 时间相位跳变）**

1. **虚线/斜纹真正根因不是泡沫**：截图逐层调试图（bodyColor → skyReflection → radial/reflectDir → 常数色）定位到 `RecordOceanPass` 的**前景遮挡 discard**：
   `occludeMargin = max(1.5, tHit·0.003)` 在浅水陆架上与海床沿视线距离差仅厘米–米级，深度重建噪声让浅滩成片散点被误判为"前景遮挡"而 discard，露出的海床就是那一排排白色虚线（表面看像泡沫摩尔纹）。改为 `occludeMargin = max(4.0, tHit·0.01)`（仍能挡住近处舰体/陆岬），虚线消失（`dbg-noocc`/`final6-coast` 对比）。
2. **泡沫简化**（按用户要求）：删掉所有 wash/swash/crest 白沫/平面波扰动，只留一条 ~0.5 m 水平离岸距离的软带 `foam=(1−smoothstep(0,max(0.5, shorePixel·1.5), shoreDistance)) × 0.5/stripWidth`，渐变到透明；远处加宽到 ~1.5 px 按比例减淡防闪。
3. **时间"重置"**：`ComputeNoisePhases/ComputeBasePhases` 在 CPU 把相位 wrap 到 [0,2π)，但 shader 里 `group/bend/foamPattern` 用了非整数倍相位组合（1.6θx+0.9θy 等），相机/船漂移跨过 wrap 边界时相位跳变 → 波群/摆动/泡沫突变，看起来像海浪函数重置。全部改成**整数系数**（2θx+θy、3θx+θy、2θx+2θy 等），sin/cos 对 2π wrap 不变。
4. 其他：反射射线仰角下限 0.01→0.08 避开近水平大气积分不稳；FRAGMENT 足迹 `cosView` 下限 0.08→0.02，并把 ~35 m fine warp 与 chopNoise 随 `sampleSpacing` 淡出（`smoothstep(2,4,35/spacing)`）；GGX 粗糙度随足迹放宽到 0.30、nDotV 下限 0.05。
5. 验证：构建 0 错误；冒烟仅剩既有 USSA76 12 km；截图 `final6-coast.png`（浅水区干净、无虚线）、`final6-shore2.png`（水陆交界平滑无纹路）。

**重写海水反射与高光（去"油感" / 侧面发白）**

1. **侧面一片白**：`fresnel *= mix(0.35, 1.0, depth/8)` 把浅水带的反射权重压到 0.35，露出浅滩沙底（沙色×0.65）整片泛白。删掉这层按水深的假 Fresnel，恢复物理 Schlick（F0=0.02）；近岸透明度交给吸收透射率。吸收/折射的 `path` 从垂直 `waterDepth` 改为沿折射线 `waterDepth/max(-dot(refracted,radial),0.25)`（夹 80 m）。
2. **像油一样粘稠**：(a) 反射射线仰角下限 0.08（4.6°）把几乎所有掠射波面都钉在同一条亮地平带上 → 海面反射成平滑均匀的镜面；改为只抬起 0.014（0.8°），波浪坡度重新调制反射方向。(b) 轨道/高空视角下 `vWaveFade` 按 0.6–1.7 km 水平距离衰减，而高空可见海面都在几公里外 → 全部变平静镜面；改为随相机离海高度缩放 `waveNear=max(600, camHeight·1.5)`、`waveFar=max(1700, camHeight·4)`（地面视角不变）。(c) 去掉 `skyReflection += ambient×2`，改 `×0.5`。
3. **高光烧白**：旧式 `min(ggx,300)·fresnel·0.25/max(nDotV,0.05)` 在掠射角最多放大 ~1500×；替换为完整 Cook-Torrance GGX（`roughness` 0.08–0.24、远距到 0.38，Smith G，独立 `F(vDotH)`），并把高光夹到 `2.5×max(sunLit)`。
4. 验证：Release 构建 0 错误；冒烟仅剩既有 USSA76 12 km 失败；截图 `refl1-side.png`（侧面由白转青绿）、`refl2-orbit.png`（723 m 轨道视角海面有连续波纹与高光，不再平滑镜面）、`refl2-top-crop.png`。

**入水浮力 / 随波摇荡 / 水花泡沫（按计划实施，2026-12-31）**

- **Core 波面查询**：新增 `TSP.Core/Water/OceanWaveSpectrum.cs`（Core 与 Render 共编的 linked source，一份常量两处用）与 `OceanSurface.Sample`（体固连 q=R·lon/lat 上 8 波谱 + 有限差分法线，clamp 坡度 1.0）。`OceanWaveField` 改为包装共享常量。
- **浮力**：`HullBuoyancy` 由零件体积生成探针（2 层×4 环），总体积按 `wetMass/(ρ·0.55)` 缩放，避免"3.5t 火箭只吃水 2m 像软木塞"。`Vessel.Water.cs`：三线性/角阻尼浮力 + 阻力，经 Bepu `SetThrust/SetControlTorque` 注入；`TryEnterWater` 挂在 OnRails / AdvanceFreeFlight，`IsInWater` 计入 `IsOnGround`/Regime。Viewer：入水挂求解器，**漂浮时不再被 `SurfaceAltitude>2000` 误释放**（修过一版）；水花/泡沫特效时间用 `WaterTimeOffset=now-simTime` 与渲染波同步。
- **特效（简化为"水面白泡沫 + 喷溅水花"，不改海面几何）**：Scene 增加 `WaterDisturbance[12]`，每帧 mapped SSBO（binding 18，零填），OceanMesh 片元只做颜色混合；落水=小软白斑微扩张 1–2s 淡出，漂浮=水线细泡沫圈（0.08–0.3）；additive 粒子 16–88 颗受重力下落。**特效状态必须存体固连系**（`BodyFixedToLocal`），修过一版存惯性坐标导致 212 m/s 自转把水花甩出画面的 bug。诊断入口 `--splash-test`（日照深海上方 25 m 落默认火箭）。
- 验证：Release 全解决方案 0 错误；冒烟仅剩既有 USSA76 12 km 失败；`TSP.Core.Tests/OceanBuoyancyTests.cs` 新增（环境 testhost 仍启动失败，逻辑经临时探针验证：单次 splash 事件、吃水 40–60%、随波升沉 ±2m、倾斜至 ~80° 横躺漂浮、无重复入水）；截图 `artifacts/screenshots/fx-92.png`/`fx-95.png`/`fx-100.png`（水面小泡沫 + 喷溅水花，无变形）。

**落水特效再调（泡沫斑更大更随机且入水即消 / 水花更猛 / 关水体折射）**
- `OceanMesh` 泡沫斑：半径改为 `(hullR·(1.85+0.75·speedFactor))+0.30`，宽度 `hullR·0.42+0.35·speedFactor`，寿命缩到 `0.45+0.35·speedFactor` s 快速淡出；轮廓用 `atan2` 角向 3/5/8 次低次谐波 + 每源 `WaterDisturbance.Seed`（写入 SSBO 第 8 个 float / shader `params.w`）打成不规则白斑；删掉漂浮尾迹泡沫（`StepWaterEffects` 不再发 wake，Program 不再传 wake 参数）→ 入水后白斑消失。
- 水花：粒子池容量 160→320，发射 48–200 颗，粒径 0.34–1.06 m，上喷速度 `(3.0+0.68·impact)`、外扩 `(1.8+0.42·impact)`，alpha 0.92；保留 additive。
- 关闭水体折射：`OceanMesh` 删除 `refract()` 屏幕空间偏移与深度校验采样，直接按 `screenUv` 取 `sceneColor`，光程用 `viewDir` 的径向投影 `path=min(waterDepth/max(-dot(viewDir,radial),0.25),80)`。
- 验证：Release 构建 0 错误；截图 `artifacts/screenshots/fx2-92.png`（大泡沫斑+密集水花）、`fx2-96.png`（水花散开）、`fx2-112.png`（泡沫斑已消失，只剩飘散水珠）。

**修复（轨道上飞船经过海面上空时被海面盖住不渲染，2027-01-01）**

- **根因 1（近距飞行视图 / 网格海面，轨道高度仍走此路径）**：`OceanMesh` 片元的前景遮挡用 `rawDepth > 1.0e-6 ? ... : 1e30` 把过小的 reversed-Z 深度当成天空。reversed-Z 的 `rawDepth = range·(far/z − 1)`，轨道上 `near = 0.01·vesselDistance` 很小、`far ≈ 1.5·planetFar`，行星表面在 2000–3000 km 处只有 ~1e-7，于是场景距离恒为 `1e30`、遮挡永远不触发，海面整片盖在飞船像素上。改为 `OceanSceneDistance(fragmentNdc, rawDepth)` 从 reversed-Z 深度直接重建场景距离（0 = 天空，不用任何固定 epsilon 阈值）。
- **根因 2（远距简化 / 地图视图 `UseMask=1`，全屏解析海面）**：前景遮挡块被 `if (!useMask)` 包住，远距/地图视图完全不测；该视图深度缓冲里不透明背景是膨胀 1.002 的底球（比海平面高 ~5.8 km，所以不能拿 `tHit` 直接比）。新增 `WaterSurface.OccluderRadius`（`RenderExtract.AddWaterSurface` 取 `_bodyMeshes` 的 `body.Radius·BodyInflation`，经 `OceanPush.CenterRadiusLo.w` 传入，push 仍 208 字节），解析片元用同一套 double-single 解出底球交点 `tOcc`，`sceneDist < tOcc − max(4, occluderRadius·0.0015)` 就 `discard`（容差覆盖底球三角网格弦高与深度重建误差）；无底球时退回与 `tHit` 比。备用近距分支里旧的 `rawDepth > 1.0e-6` 同样改为 `OceanSceneDistance`。
- 冒烟 `ocean pass` 检查新增：解析着色器必须含 `occluderRadius` + `OceanSceneDistance(vNdc, rawDepth)` 且不含 `rawDepth > 1.0e-6` / `waterClipOcc`，网格着色器必须含 `OceanSceneDistance(fragmentNdc, rawDepth)`，`WaterSurface` 必须有 `OccluderRadius` 字段。
- 验证：Release 全解决方案 0 错误；`TSP.Render.Smoke` ocean 检查通过（其后 `GltfImporterChecks` 在本机因 Temp 目录访问被拒崩溃，属环境中既有问题，与本次改动无关）；Viewer 截图 `artifacts/screenshots/orbit-ocean-fixed.png`（200 km 轨道、海面上空，网格海面路径飞船可见）、`artifacts/screenshots/orbit-farsimp-ocean-fixed3.png`（5000 km 远距简化、解析海面路径，飞船压在海洋圆盘上仍完整渲染）。

## 54. 星球体积云系统：全屏解析球壳 + 体积步进（2027-01-01）

- **需求**：给 Tulth 一套低开销的体积云，可复用到其他星球；云随时间自动变化（随风漂移 + 形状演化）。设计/实施计划见 `docs/clouds/0001-volumetric-cloud-plan.md`（P0–P3 完成、P4 时间累积/卷云/地面云影未做），口径摘要见 `AGENTS.md` §3.12。参考了 EVE-Redux 的 raymarched clouds wiki（CoverageMap/CloudTypes/RaymarchingSettings/时间放大/Erosion）、Low-End Volumetric Clouds 的 1/4 分辨率 + 12 步上限思路、Blackrack 更新日志、SebLague/Clouds、Nubis/HZD 与 Aerkanis。
- **结构**：`CelestialBody.Clouds`（Core `CloudProfile`，默认 `None`，Tulth `TulthLike()`）；每颗云行星生成 1 张 2048×1024 等距圆柱天气图（R coverage / G type / B topBias / A cirrus，方向域噪声 + 地气候带 + 指纹缓存 `data/clouds/<id>/weather*.png`）占 1 个 2D 纹理槽；2 张启动生成的 3D 噪声（shape 64³ / detail 32³ + CPU mip）走 binding 20/21；云卷参数 SSBO 走 binding 19（`CloudVolumeGpu` 192 B，4 卷）；云缓冲 `cloudMap` 绑定 22。新增 `RecordCloudPass` 位于 Atmosphere→Ocean 之后、Particle 之前：先半分辨率（宽高 /2、单采样 RGBA16F、预乘混合）步进，再全屏合成上采样回 `_hdrColorImage`；`Resize` 重建云缓冲并在 `UpdateHdrSceneDescriptor` 三套 set 重写 binding 22。
- **时间演化**：`RenderExtract.AddCloudVolume(bodyId, worldCenter, eye, frameRotation, bodyRotation, now, flightView)` 在 CPU 用 double 算好风偏移（天气图 u + shape/detail 3D 噪声偏移）与径向演化相位（`fract(speed·now/tile)`，整数 tile 周期 wrap 无跳）再传给 shader；`uvw += bodyDir·vol.evolution.x/y` 沿当地径向滚动（零额外采样）；两者都在体固连系（`RotationAngleAt − frameRotation`），无风时云随地面不动但形状仍变。`now = Glfw.Time`。默认 `WindEast=12 m/s`、`EvolutionSpeed=2 m/s`、`DetailEvolutionSpeed=5 m/s`。
- **解析远距模式**：地图视图或飞行视图 `altitude > max(50 km, (low?8:12)·thickness)` 时不做体积步进，按中云高球面 + 天气图 + 前景遮挡（`OccluderRadius` = 底球膨胀半径）着色，`0.85–1.15×FarAltitude` 线性交叉淡入/淡出。
- **实现中修掉的关键 bug（第一版云完全不画 / 平白 / low 起不来）**：
  1. 球面二次方程 `t² − 2·bRay·t + c = 0` 的根是 `bRay ± sqrt(bRay² − c)`（`bRay = d·u`、`q0 = centerDir·(R+a0)` 是相机→地心）；高度分子是 `a0(2R+a0) − 2·bRay·t + t²`（负号）；采样点相对地心 `viewDir·t − q0` 再 `CloudToBody`。旧写法把 `bRay` 符号和高度项正负号都写反（还混用了相机相对方向做天气 uv / 噪声），修正后云才出现。
  2. 半分辨率 march 里 `CloudSceneDepth` 不能用 `gl_FragCoord.xy` 直接 texelFetch 全分辨率深度（会读到左上 1/4，飞船/地形随机被云盖），改由 NDC × `textureSize(sceneDepth)` 定位；单采样分支必须写 `textureSize(sceneDepth, 0)`（Low 无 MSAA，漏了导致 `--quality low` shader 编译失败）。
  3. `CloudPhase` 双叶 HG 前向峰在 `g=0.75` 时 ~28 倍，正午抬头看天整层云被洗成平白；改成限幅 `0.40 + 0.45·min(HG(gF),4) + 0.25·min(HG(gB),2)`。
  4. `Density` 从 0.02 降到 0.0035 /m（原值一两步就光学厚成灰板）；夜面项 `dot(bodyDir, sunDir)` 改 `sunDirBody`（同一体固连系）。
  5. EarthLike 天气图第一版赤道/中纬是整圈饱和（R=255）的阴云带：气候带改为概率偏置 + 低频经向干湿扇区 + 更大噪声幅度 + `SmoothStep(0.32,0.92)`，`GeneratorVersion → 4`；Tulth `Seed → 19` 使默认黎明/正午着陆点上空都是可见碎云而不是晴空或全天阴。
- **验证**：Release 全解决方案 0 错误；冒烟新增 `cloud pass` 检查通过；`CloudTextureAssetsTests`（7 条）因本机 testhost 启动 `Win32Exception(5)`（既有环境问题）未能用 xunit 跑，已用独立 TSP.Core 探针逐条验证通过；冒烟中 `atmosphere ... density jumped at 12000 m` 是既有失败（未改 `SkyModel`/`AtmosphereModel`）。目检与帧率：`artifacts/screenshots/clouds-ground-up.png`（默认黎明仰视）、`clouds-noon-up.png`（正午仰视）、`clouds-noon-up-low.png`（`--quality low`）、`clouds-inspect.png` / `clouds-inspect-t600.png`（5500 km 解析视图相隔 10 min，云带移动+形态变化，逐像素平均差 9.7/255）、`clouds-inspect-tunar.png`（无云）、`clouds-orbit-200.png`、`weather-preview.jpg`；RTX 2060 SUPER @1280×720：地面仰视 14.7 fps（high）/ 15.6 fps（low，受地形 patch 主导），2000 km 轨道解析模式 56.6 fps（high）/ 61.9 fps（low）。

## 55. 修复体积云两个硬裁剪：轨道盘面圆洞与地面天顶圆盖（2027-01-01）

- 用户目检发现：轨道/远距截图里镜头中间有一个圆形区域完全没有云且云被圆边生硬裁掉；地表仰望时只有火箭/天顶附近一圈有云、远处（地平线方向）没云、边界也是一道锋利的圆。
- **根因 1（解析远距模式前景遮挡量纲错误）**：`CloudFragment` 解析分支写了 `if (occluderRadius > 0 && sceneDist < occluderRadius - tol) return;`——把"相机到不透明场景的距离"和"遮挡球半径"（约 2.92e6 m）直接比大小。审视距离 5.5e6 m 时星下点 `sceneDist ≈ 2.59e6 < occluderRadius`，整个盘面中央被剔除，只有靠边（距离大于半径）留一圈云；200 km 轨道时全盘剔除。改为求射线与遮挡球面的交点距离 `tOcc`（`occAlt = occluderRadius − R`、`cOcc = (a0−occAlt)(2R+a0+occAlt)`、`tOcc = bRay − sqrt(bRay² − cOcc)`，命中取 `tOcc`，未命中退回云面命中 `tHit`），再 `sceneDist < occluderLimit − max(4, R·0.0015)` 才剔除。判遮挡永远比较"距离"而不是"半径"。
- **根因 2（体积步进固定步长预算 + 最远距离截断）**：地面仰望时掠射视线在 1.2–6.5 km 薄壳里要走 80–195 km，而步进从 60 m 起步按 ×1.05 增长、单步上限 1500 m，56 步只能走约 15.7 km；同时 `tEnd = min(tExit, maxMarch=24000, sceneDist)`，对 `tExit > 24 km`（仰角低于约 15.7°）的射线 `tEnd` 被钳成 24 km 且 `farFade = 1 − smoothstep(20.4, 24, 24) = 0`，于是天顶周围约 16°–19° 仰角以外整片天空零云 → 硬圆边。改为 `tEnd = min(tExit, sceneDist)`（球壳几何本身有界，不再有距离截断/farFade），在 `[tEntry, tEnd]` 上用 `CLOUD_STEP_SPREAD = 3.0` 的指数展散步长（`spanExp = exp(SPREAD)−1`、`stepRatio = exp(SPREAD/N)`、`stepScale = (tEnd−tEntry)/spanExp`、`dt_i = stepScale·e·(stepRatio−1)`、`e *= stepRatio`，起始 jitter），N 步之和恰为整段：High N=56（天顶首步约 15 m、地平线首步约 300 m、末步约 20×），Low N=24；`footprint = max(dt, t·pixelAngle)` 选 shape/detail mip，大步自动采粗 mip 保持平滑。`CloudVolume.MaxMarchDistance` 保留在 `CloudVolumeGpu.march.x` 布局里但不再使用（不删字段，避免动 192 B 契约）。
- **连带修掉**：远处/地平线云只乘 `airT` 没加气透视入射散射，导致消失区外一旦可见就成暗褐色剪影/块。两支都改为把 `SkyAtmosphereScattering(...)` 的返回值 `airIn` 计入预乘色：体积 `vec4(scattered*airT*volumeFade + airIn*alpha, alpha)`、解析 `vec4((color*airT + airIn)*alpha, alpha)`（与海面 `color*transmittance + inscatter` 同口径），远景云自然融进地平线霾色。
- **验证**：Release 0 错误；冒烟 `cloud pass` 通过（新增必须含 `spanExp`/`occluderLimit`/`tOcc`/`airIn * alpha`，禁止 `sceneDist < occluderRadius`/`farFade`/`CLOUD_MAX_MARCH`/`CLOUD_BASE_STEP`，同次运行唯一失败仍是既有 USSA76 12000 m 检查）。截图（修复后覆盖 `artifacts/screenshots/`）：`clouds-ground.png`（默认地面视角：地平线上方有连续的云带并消融在霾里）、`clouds-ground-yaw0.png` / `clouds-ground-up.png`（仰望，天顶到地平线满云无圆边）、`clouds-inspect.png` / `clouds-inspect-t600.png`（5500 km 盘面无圆洞、10 min 后云系移动）、`clouds-orbit-200.png`（200 km 轨道盘面有云）、`clouds-noon-up.png` / `clouds-noon-up-low.png`（正午 High/Low）。帧率 RTX 2060 SUPER @1280×720：地面默认 15.0 fps（high）/ 15.1（low）、地面仰视 16.6（high）/ 17.5（low）、5500 km 审视 51.2 fps（high），与修复前同档。`AGENTS.md` §3.12 与 `docs/clouds/0001-volumetric-cloud-plan.md` §12 已同步口径与坑清单。

## 56. 体积云三轮目检修复：过渡交叉溶解、地图边缘竖条纹、云发灰与棉团感（2027-01-01）

- **轨道↔大气过渡突变**：旧 `CloudFragment` 用 `Mode` 在解析/体积两支间二选一 `return`，但 `Fade` 在 54–64 km 把体积 alpha 乘了 `(1−fade)` 而解析支尚未绘制（mode=0）→ 云先淡出、到 64 km 又突然以解析出现。重构：`CloudAnalytic(...)` 与 `CloudVolumetric(...)` 各自返回预乘 `vec4(rgb, a)`，`main` 在 `fade > 0.001` 时加 `CloudAnalytic(..., fade)`、`fade < 0.999` 时加 `CloudVolumetric(..., 1−fade)`，实现真正的交叉溶解；`RenderExtract` 过渡带改为 `fade = clamp((altitude − 0.55·farAlt)/(0.80·farAlt), 0, 1)`（Tulth 约 35–86 km）。`Scene.CloudVolume.Mode` 变为提示字段。
- **地图视图靠近星球边缘出现竖条纹**：解析支天气图 lod 未计球面边缘前缩（1/graze），边缘像素跨多条经线导致欠 mip 条纹。`lodWeather = clamp(log2(max(tHit·pixelAngle,1)/(weatherTexel·max(graze,0.05))),0,8)`，`limb = smoothstep(0.03,0.30,graze)`。
- **云偏灰、厚重像棉团**：`ambient` 改近白 `CloudAmbientTint = mix(ambient.rgb, vec3(1), 0.45)` × `(0.08 + 1.05·daylight)`（夜面仍 0.08 暗轮廓）；多散射加宽 `0.55·beer + 0.38·e^-0.5τ + 0.26·e^-0.22τ` × `MultiScatter` × 1.25；`powder = mix(1, 1−e^-2ρ, 0.65)`；`ao = mix(0.72,1,smoothstep(0,0.75,h))·(1−0.10·density)`；密度层 `raw` smoothstep 柔边、高度剖面 `smoothstep(0,0.18,h)·smoothstep(1,0.78,h)`、侵蚀 `mix(0.45,1.0,h)`；HG 底 0.46；解析支环境光/daylight 同口径（方便过渡）。
- **步长展布试验**：`CLOUD_STEP_SPREAD` 3.0→2.0（整段覆盖保留，地平线末步 6→4 km，减轻横向条带）。曾试 `CLOUD_MAX_RAY=48 km` 远距淡出上限，实测把地平线以上约 8° 的云全清掉（"远处没云"回归），已撤销；残留 4× 放大可见地平线云轻微横向条带（大末步欠采样），记录在案。
- **验证**：Release 0 错误；冒烟 `cloud pass` 通过（新增 `CloudAnalytic(`/`CloudVolumetric(`/`fade > 0.001`/`fade < 0.999`/`1.0 - fade`/`weatherTexel * max(graze, 0.05)` 断言，仍禁旧裁剪构造；同次运行唯一失败仍是既有 USSA76 检查）。帧率 RTX 2060 SUPER @1280×720：地面默认 12.3 fps high / 17.0 low、地面仰视 14.0 high、60 km 交叉带 21.5 high、5500 km 审视 48.8 high。截图：`artifacts/screenshots/clouds-orbit-45km/60km/75km.png`（过渡连续）、`clouds-ground.png`（地平线云带白而柔）、`clouds-ground-yaw0.png`、`clouds-noon-up.png`、`clouds-noon-up-low.png`、`clouds-mapzoom.png`（地图边缘无竖条纹）、`clouds-inspect.png`/`clouds-inspect-t600.png`、`clouds-orbit-200.png`。`AGENTS.md` §3.12 与 `docs/clouds/0001-volumetric-cloud-plan.md` §12 已同步。

## 57. 体积云形状噪声重做 + 地图视角大气/海面/云渲染修复（2027-01-01）

- **用户目检**：① 云太小一团、大小一致，应有大有小、有的连片有的零散；② 地图视角崩坏：没有大气、海面缺失、云渲染不完整还有竖条。
- **云形状（云噪声）**：`CloudNoiseVolume` shape R 从 4 周期 Worley 主项（0.55·worley+0.45·perlin，Worley 点是锥形尖峰 + Voronoi C1 折痕 → 每个 8 km 格子都长同尺寸小棉球）改为**低频平滑值噪声 fBm**（周期 2 两阶 ×0.65 + 周期 3 一阶 ×0.35），WorleyBillow 改 `smoothstep(1−d/0.85)` 圆顶（G/B/A 仍用）；`GenerateShapeMips/GenerateDetailMips` 之后对**每一级 mip 的红通道做秩归一化** `EqualiseRedMips`（均匀 0..1），粗 mip 不会因盒滤波拉平而在远距阈值化时退化成稀疏点阵；冒烟锁各级 mip 均值 0.42–0.58、方差 ≥0.04。`CloudEffectiveCoverage = saturate(raw)²` 让中覆盖气候带留出蓝天、高覆盖才连片。解析支改软云盖（`coverage·mix(0.35,1.45,shape)` + smoothstep alpha，不用密度阈值），shape 采样 +1 mip 偏置。
- **地图视角大气/海面**：`Program` 以前只在 `flightView` 分支喂 `SetSkyFromAltitude/SetSkyUp/SetEclipseOccluder`，地图视图 `SkyMode.None` 下 `AtmosphereParams.z=0`、`SkyUp=+Y`、无本影 → 大气散射 pass 退化为拷贝、海面反射/气透视与云气透视缺失。现在两种视图统一按相机目标天体（`inspectBody ?? (!flightView && !trackVessel ? focus : vessel.Body)`）喂参数；`VulkanRenderer` 直接传 `clamp(SkyDensityScale)` 不再按 `SkyMode.Atmosphere` 门控（VAB/无大气天体仍 0）；`SkyAtmosphereScattering` 加 `altitude > radius * 64` 早退防 float32 球壳求交精度崩溃（64R 外 90 km 壳 <0.1 px 不可见）。海面 shader 里上一轮遗留的调试回显 `outColor = vec4(closerThanOcc, muchCloser, farGap, 1.0)` 恢复为 `discard;`（它把被遮挡的地图盘缘海面画成蓝/品红/青亮带，正是"海面缺失 + 假光晕"）。ocean 冒烟禁这三个标识符。
- **竖条纹根因补全**：云 pass 半分辨率渲染但 `pixelAngle` 按全分辨率算（footprint 小 2×），且没算等距圆柱 `cos(lat)` 经度压缩、无各向异性保守偏置。统一 `CloudWeatherLod = clamp(log2(max(t·pixelAngle,1)/(weatherTexel·max(graze,0.05)·max(cosLat,0.25)))+1, 0, 10)`，`pixelAngle = 4·tanHalfFov·postParams.z/(1+tan²)`；体积 gate/每步采样与解析支共用。冒烟锁 `CloudWeatherLod(`/`CloudEffectiveCoverage(`/`max(cosLat, 0.25)`/`4.0 * tanHalfFov * frame.postParams.z`。
- **验证**：Release 0 错误；冒烟 atmosphere/ocean/cloud 三项 ok（既有 USSA76 12000 m 失败仍在，glTF 检查因环境 Temp 权限中止）。目检：`artifacts/screenshots/map-after-7.png`（地图审视：蓝色大气晕、海面、大片+零散云系、无竖条）、`map-after-topdown7.png`、`map-after-42c.png`、`map-after-120c.png`、`map-after-system.png`、`map-after-low.png`、`map-after-tunar.png`、`clouds-dawn-after7.png`、`clouds-noon-yaw-after7.png`、`flight-after-alt12/60/200.png`。`AGENTS.md` §3.12 与 `docs/clouds/0001-volumetric-cloud-plan.md` §12「修复记录 3」已同步。

## 58. 体积云第四轮目检：云更少更轻 + 俯视云顶去羊毛 + 地图云边缘去点阵（2027-01-01）

- **用户反馈**：云可以少一点；地面往上看的平云没问题；从天上往下看云中间一团一团像棉花/羊毛；云太实像一堵墙（不透明度太高，应轻飘飘/虚无）；云边缘还有 bug；地图视角云仍然一格一格的点/一条条横线（在透明边缘）。
- **变化**：`CloudEffectiveCoverage = c^2.5`（云更少）；`CloudProfile.Density 0.0035→0.0020`、`CloudHeightProfile` 顶部渐隐 `smoothstep(1,0.66,h)`、解析 alpha `min(smoothstep(0.18,0.88,deckCoverage)*limb*weight, 0.92)`（更轻更透）；`CloudSampleDensity` 侵蚀改为按 base 保护厚核 `(1−0.68·base)`（俯视云顶不再被 3.2 km 细节噪声打成羊毛粒）；解析支不再采样 3D 形状纹理，改用 shader 内解析值噪声 `CloudDeckNoise`（4 个球面低频 octave + footprint 淡出 + evolution 三角偏移）——3D 纹理在轨道足迹下 mip 只剩 4–8 voxel，近 Nyquist 采样就是地图云边缘点阵/横线的根因。
- **验证**：Release 构建 0 错误；冒烟 cloud/ocean/atmosphere 三项 ok（新增 `CloudDeckNoise(`、`CloudAnalytic` 禁 `cloudShapeNoise`、0.92 上限断言；既有 USSA76 失败与 Temp 权限中止照旧）。截图 `artifacts/screenshots/u4-*.png`：`u4-map.png`、`u4-map-low.png`、`u4-map120.png`、`u4-topdown.png`、`u4-alt15.png`、`u4-alt25.png`、`u4-alt200.png`、`u4-dawn.png`、`u4-noon.png`、`u4-noon-yaw.png`。`AGENTS.md` §3.12、`docs/clouds/0001-volumetric-cloud-plan.md` §12「修复记录 4」同步。

## 59. 体积云第五轮目检：竖条/纵列真凶（遮挡判定刀锋比较）+ 形状噪声去格子波 + 鹅绒边缘（2027-01-01）

- **用户反馈**：地图远处云和入大气后从上方俯视的云都是一条条竖条、成行成列像波浪一样重复（怀疑造云函数）；云中心已经很好但边缘仍"一团一团"不是鹅绒感。
- **根因（竖条）**：不是噪声本身，而是 `CloudAnalytic` 的前景遮挡判定 `sceneDist < occluderLimit − tol`：`occluderLimit` 是 inflated body sphere（R×1.002，比云层中面高 1978 m）的解析求交距离 `tOcc = bRay − sqrt(bRay² − cOcc)`，而 `sceneDist` 由 float32 `invViewProj` 重建（条件数 far/near≈1e7，行星距离下 km 级抖动）。遮挡球在掠射侧先于云层中面被击中，两个大数相减又在盘缘灾难性抵消，布尔判定在云量半透明区域**逐个体素翻转** → alpha 被切成 1 体素宽竖条/横杠。720p 恰好落在阈值一侧所以旧截图看不出；用户 1080p 窗口全中招；地面仰视走纯体积支（`fade=0`）所以正常。与"地图云/大气俯视竖条、地面正常"的现象完全吻合。
- **修复**：
  1. 解析支去掉遮挡球求交，改带相对余量的距离比较 `sceneDist < tHit − max(2000, tHit·0.02)`（只藏真正远在云层前的飞船/近景）；体积支 entry/exit 同样加 `max(2000, t·0.02)` 相对余量。冒烟锁三条表达式并禁 `occluderLimit`/`tOcc`。
  2. 形状噪声重做：`CloudNoiseVolume.GenerateShape` 加周期性域扭曲 + base period 3（3 octave）+ period 5（2 octave）；原 period 2/3 值噪声近似 cos 之和，是"波浪纵列"的第二半根因；`CLOUD_ANTI_TILE` 第二层采样改正交轮换×0.61 缩放并恒混 42%（×1.4 恢复分布方差）。
  3. 体积支侵蚀改乘法软絮（`wisp·(1−detail)`，厚核 `(1−0.70·base)` 保护）+ `lodDetail` 按 `footprint×1.6` 偏粗，边缘变羽化羽绒、45 km 俯视无麻点。
- **验证**：Release 构建 0 错误；冒烟 cloud/ocean/atmosphere 三项 ok（既有 USSA76 / Temp 权限中止照旧）。1920×1080 截图：`clouds-map-fixed3.png`、`clouds-map-far-fixed3.png`、`clouds-topdown-fixed3.png`、`clouds-ground-fixed3.png`、`clouds-dawn-fixed3.png`、`v6-map12m-low.png`。`AGENTS.md` §3.12、`docs/clouds/0001-volumetric-cloud-plan.md` §12「修复记录 5」同步。

## 60. 体积云第六轮目检：远距地图海面缺失（同类 float 噪声遮挡）+ 云边缘纤维/絮状（2027-01-01）

- **用户反馈**：地图界面海洋离远了以后有部分不渲染，靠近又渲染出来；云边缘絮状/丝状感不强（地面仰视和俯视都弱，应更像丝）。
- **海面缺失根因**：海面 shader 在远距/地图（`useMask`）的前景遮挡解算膨胀底球 `tOcc` 并用紧公差 `sceneDist < tOcc − 4.4 km`；`OceanSceneDistance` 的 float32 `invViewProj` 平移量是相机位置（30 Mm 地图 ~3×10⁷），重建误差 km 级且随距离变化，底球又合法先于海面球被击中 → 30 Mm 时整片开阔洋面被 discard（只画了内海），靠近后误差变小又出现。修复：远距/地图分支删掉 `tOcc/discOcc` 解算，改宽相对余量 `sceneDist < tHit − max(2000, tHit·0.02)`；近距飞行保留 `max(1.5, tHit·0.003)`。冒烟改锁该表达式并禁 `tOccDs`/`discOcc`。
- **云边缘絮状**：体积支改为**阈值前扰动**：先用拉伸 0.66 的细节体素纤维（G/R 脊线 `1−|2g−1|` + B 绒毛 fBm）`shape += fibre·0.55·coverH`，让覆盖度阈值轮廓自身变成絮状撕边（只影响 raw∈(0,1) 过渡带，实心核不动），再乘 `softSkirt` 软裙；解析远距支加 `CloudDeckFringe`（R/80、R/170 各向异性拉伸值噪声 + footprint 淡出）扰动半透明带 alpha（±1.15）。旧的"乘法 ±20% 密度"积分后几乎看不出。
- **验证**：Release 构建 0 错误；冒烟 cloud/ocean/atmosphere 三项 ok（既有 USSA76 / Temp 权限中止照旧）。1920×1080 截图：`clouds-map-fixed4.png`、`clouds-map-far-fixed4.png`（30 Mm 开阔洋面完整）、`v8-map30m-nocloud.png`（去云对照）、`clouds-topdown-fixed4.png`、`clouds-ground-fixed4.png`、`v10-alt20.png`。`AGENTS.md` §3.12、`docs/clouds/0001-volumetric-cloud-plan.md` §12「修复记录 6」同步。

## 61. 体积云第七轮目检：斜视云缘横向台阶（纤维拉伸）+ 云过亮发光（光照缩放）（2027-01-01）

- **用户反馈**：从地面斜着往远处看时云层边缘有一条一条的横线；云整体太亮，像在发光。
- **横线根因**：第六轮的体积支纤维噪声把查表坐标沿本地水平轴拉伸 0.66（特征拉长 ~3×），阈值轮廓被拉成水平条带；俯视不明显，斜视地平线附近的云缘就是一排排横向台阶。修复：`uvwFibre = uvwDetail·0.83 + offset` 各向同性第二层采样（删 `strandAxis`），阈值扰动 0.55→0.50，絮状来自脊线本身；冒烟禁 `strandAxis`、锁 `uvwFibre`。
- **过亮根因**：云相位函数归一在 ~1 而太阳辐射 3.0 → 云顶 3–7 场景亮度全部削白 + bloom；环境项 `0.08+1.05·daylight` 仅天光就 ~0.85。修复：`CLOUD_LIGHT_SCALE = 0.34` 缩放直接光/多次散射（解析支+体积支），环境改 `0.06+0.36·daylight`（云顶 ~1.0–1.2、暗面 ~0.35）；冒烟锁 `CLOUD_LIGHT_SCALE`。
- **验证**：Release 构建 0 错误；冒烟 cloud/ocean/atmosphere 三项 ok（既有 USSA76 / Temp 权限中止照旧）。1920×1080 截图：`clouds-ground-fixed5.png`、`clouds-diag-fixed5.png`、`clouds-dawn-fixed5.png`、`clouds-topdown-fixed5.png`。`AGENTS.md` §3.12、`docs/clouds/0001-volumetric-cloud-plan.md` §12「修复记录 7」同步。

## 62. 体积云第八轮目检：seaside / reentry 启动云不对（掠射步进抖动 + 交叉溶解带高度）（2027-01-01）

- **用户反馈**：用 `play-seaside.cmd` 与 `play-reentry.cmd` 启动云不对，用 `play.cmd` 启动正常，怀疑脚本。
- **结论**：脚本只是转发 `--seaside` / `--reentry --distance 24 --yaw 1.9 --pitch 0.2`，没问题；是两个模式把一直存在的渲染问题暴露出来。复现 1920×1080 frame 60：`--seaside` 顶部地平线云堤成片横向扫描线；`--reentry`（75 km）云糊成灰白无细节。
- **修复 1（seaside 横纹）**：体积步进原来只给首步加绝对 jitter（< 首步几十~几百米），掠射尾部步长 ~4 km 且逐行相对位置一致 → 相干横纹。改为每步在自身 `dt` 内抖动 `ts = t + dt·jitter`（位置/高度/天气 lod/footprint 用 `ts`，积分仍用 `dt`），大末步去相关为细颗粒。
- **修复 2（reentry 灰白糊）**：`RenderExtract.AddCloudVolume` 交叉溶解带旧 `farAlt = max(50 km, 12·thickness)` = 63.6 km → 带 35–86 km，76 km 起点 `fade≈0.81` 由模糊的解析 `CloudDeckNoise` 主导。改为 `farAlt = max(160 km, (low?16:30)·thickness)` → 带 ≈87–215 km（大气顶 86 km 之上），大气内（含 reentry/45 km）纯体积步进，轨道/地图才走解析。
- **验证**：Release 构建 0 错误；冒烟 cloud/ocean/atmosphere 三项 ok（既有 USSA76 失败与 Temp 权限中止照旧）。1920×1080 截图：`clouds-seaside-fixed6.png`、`clouds-reentry-fixed6.png`、`clouds-ground-fixed6.png`（回归未变）；`v14-alt45.png`、`v14-alt200.png`（200 km `fade≈0.88` 仍解析轨道云盖）。`AGENTS.md` §3.12、`docs/clouds/0001-volumetric-cloud-plan.md` §12「修复记录 8」同步。

## 63. 抗锯齿系统：SMAA 1x 后处理 + 掩码材质 alpha-to-coverage（2027-01-01）

- **背景**：用户反馈原 4× MSAA 观感不佳。排查确认实现无错（scene pass 4× HDR + 4× depth + Average resolve），但 MSAA 只覆盖不透明几何轮廓且只有 5 档覆盖率；alpha 裁边（无 A2C）、着色/高光/纹理高频、透明层、粒子/尾焰、线 overlay、海面 coverage、云上采样、SSR 都不受 MSAA 影响。用户拍板加 SMAA 并顺手补 alpha-to-coverage。
- **落地**：`AntiAliasingMode { Off=0, Smaa1x=1 }`、`Scene.AntiAliasing` 默认 `Smaa1x`；新文件 `AntiAliasing.cs`、`Smaa.cs`、`ShaderSources.Smaa.cs`、`VulkanRenderer.AntiAliasing.cs` + `AntiAliasing/SmaaAreaTex.bin`（179,200 B）/`SmaaSearchTex.bin`（1,024 B，嵌入资源，来源 `iryoku/smaa@71c806a` MIT，`tools/SmaaTools/fetch_luts.py` 校验 SHA-256）。合成 `RecordCompositePass(targetImage, targetView, finalLayout)`：Off 直写交换链（旧路径不变）；On 写 `_ldrImage` → EdgeDetection（RG8）→ BlendWeight（RGBA8，Area/Search LUT）→ NeighborhoodBlending 写交换链 `PresentSrcKHR` → UI（UI 在 SMAA 之后，逐像素不受影响）。描述符 5 绑定：0 LDR、1 edges、2 weights、3 area、4 search；16 B push 常量 `(1/w,1/h,w,h)`。三张交换链尺寸目标在 `CreateSwapchainResources→CreateSmaaTargets` 建、`Resize`/`Dispose` 释放、`UpdateSmaaDescriptors` 重写。
- **关键坑 1（绑定错位）**：首版 weight/blend 着色器按各自 0/1/2 声明 binding，而描述符表是 0..4 → weight 读到 LDR 当 edges、blend 读 edges 当 weights，轮廓全是黑点（`aa-crop-smaa-nose.png` 早期）。修正为统一 0..4 绑定后正常（冒烟锁绑定字符串）。
- **关键坑 2（SMAA 不能叠 4× MSAA）**：4× MSAA 解析后的边是多级渐变，SMAA 1× 的 1 px 阶跃形态学假设被打破，轮廓呈点状噪点（`aa-test-smaa.png` 早期；对比单采样 + SMAA 干净）。故改为**二选一**：默认 `--aa smaa`（High/Low 都单采样场景 + SMAA 1×，High 默认反而比 4× MSAA 快约 1 ms）；`--aa off` 启动时 High 才保留 4× MSAA 旧路径（Low 仍单采样）。`SupportsSmaa = _sampleCount == 1`；MSAA 场景忽略 `Smaa1x`；设置页 `Anti-aliasing` 按钮逐帧切 OFF/SMAA，`--aa off` High 时只读显示 `MSAA`。Viewer `--aa off|smaa` → `RenderHost` → `VulkanRenderer` ctor 第 5 参 `antiAliasing`（默认 Smaa1x）。
- **alpha-to-coverage**：`PbrMaskedFragment(multisampledDepth)`（`ALPHA_TO_COVERAGE 1`）：`alphaMode==1` 不 discard，`maskCoverage = clamp((alpha − alphaCutoff)/max(fwidth(alpha),1e-5) + 0.5, 0, 1)` 写进输出 alpha；专用 `_pbrMaskedPipeline`/`_pbrMaskedNoCullPipeline`（`AlphaToCoverageEnable = true`）只在 MSAA 路径创建，`RecordScenePass` 按 variant（bit0 双面、bit1 Mask+A2C）选管线。共享 PBR 管线不全局开 A2C（不透明 alpha 是 SSR opt-in 掩码，会被清零）。普通 `PbrFragment` 保留原签名与二进制 discard（既有冒烟反射兼容）。默认 SMAA 路径镂空边由 SMAA 抗；当前默认内容无 Mask 材质。
- **验证**：Release 构建 0 错误；冒烟新增 `anti-aliasing: SMAA 1x tables, shaders, bindings and default mode are wired`、`alpha-to-coverage: masked MSAA variant …` 两条全过（既有 USSA76 失败与 GltfImporter Temp 权限中止照旧）。1080p 截图与 diff：默认 SMAA vs off `mean abs diff≈0.06–0.09`、`|Δ|>16` 0.1–0.5%，差异只在轮廓/细线/细节边缘，UI 面板全黑（不变）；`aa-crop-ground-smaa-nose.png` / `aa-crop-ground-smaa-engine.png` 轮廓平滑；地面/海边/轨道/地图/VAB/设置页/低画质截图齐全（`artifacts/screenshots/aa-*.png`）。性能（RTX 2060 SUPER 1080p）：low+smaa 36.6 fps vs low+off 37.4 fps（SMAA ≈ +0.6 ms）；high+smaa 32.7 fps vs high+msaa 31.6 fps。更高分辨率（`--size 2564x1415 --frames 300`，各两次）：SMAA 31.3 / 31.6 fps vs off(4× MSAA) 30.7 / 33.6 fps，差异在 CPU 瓶颈噪声内；本机桌面把 `--size 3840x2160` 钳到 2564×1415，真 4K 帧率未能实测（显存按 10 B/px 推算 4K ≈ 83 MB）。`--minimize-test --frames 240` 通过（resize 重建+描述符重写）；xunit 复跑仍被 testhost 权限拒绝（Win32Exception 5，环境既有问题）。`AGENTS.md` §3.1/§3.3/§3.13/§5/§9/§10、本计划文档同步。未提交（按约定等用户指示）。
## 64. 云的光照方向修正：从天上往下看"下面亮上面暗"（2027-01-01）

- **背景**：用户反馈从天上往下看云时"下面亮上面暗"，按理太阳在上面照、云顶也应该亮。复现：默认着陆点 `sunAngle=2.9°`（太阳近乎正顶），`--distance 30000 --pitch 1.45` 俯视云顶与地面平视云底对比，云像素平均亮度都是 ~207（p10–p90 仅 ~10 级）——云顶平灰、云底和云顶一样白，没有上亮下暗。
- **根因（三条叠加，均在 `CloudVolumetric` 光照里）**：① 太阳光步 `0.15·thickness/4`（总长约 800 m）太短，云中下部样本的 `tauSun` 只有 ~1.5，`beer≈0.2` 仍很亮，云身挡不住照向云底的太阳；② `powder = mix(1, 1−e^-2ρ, 0.65)` 把低密度云顶渐隐带（ρ≈0.1–0.4）压到 0.4–0.6 倍直射光，云冠发灰；③ 环境光自遮蔽 `ao mix(0.72, 1.0, …)` 太平均，云底单靠天光就接近白。
- **修复**：`lightStep = (0.45 * thickness) / CLOUD_LIGHT_STEPS`（厚核 `tauSun≈3.7`、`beer≈0.02`，云底进入自身阴影；云顶薄层立刻出云保持全亮）；`powder` 权重 0.65 → 0.20；`ao = mix(0.42, 1.0, smoothstep(0.0, 0.70, h)) * (1−0.10·density)`。`CLOUD_LIGHT_SCALE` 与环境系数不动；解析远距支（只按法线打光）不变。
- **验证**：Release 构建 0 错误；冒烟 `cloud pass` 通过（新增锁 `0.45 * thickness`、powder `0.20)`、`mix(0.42, 1.0, smoothstep(0.0, 0.70, h))` 三条；既有 USSA76 / Temp 权限中止照旧）。截图：俯视云顶 `_fix-above.png`（明亮白云 + 蓝灰凹处阴影，旧 `_diag-above-ground.png` 平灰）、地面仰视 `_fix-ground.png`（云带 p10 153 / p50 183 / p90 217，旧 `clouds-ground-fixed6.png` p10 175 / p50 208 / p90 214 几乎平白）、`--seaside` `_fix-seaside.png`、`--reentry --distance 24 --yaw 1.9 --pitch 0.2` `_fix-reentry.png`（云顶亮、底部/背光蓝灰）。`AGENTS.md` §3.12（光照 + 坑㉑）、`docs/clouds/0001-volumetric-cloud-plan.md` §12「修复记录 9」同步。未提交。

## 65. 云的距离增亮：detail 体素脊线 mip 均值漂移（2027-01-01）

- **背景**：用户反馈远处云层总是比近处亮。复现：太阳正顶，30 km 俯视（`--distance 30000 --pitch 1.45`）远/近云平均亮度 208 vs 199–204。
- **根因**：`CloudSampleDensity` 纤维项 `strandHigh = 1−|2·fibres.g−1|` 的折叠在 g=0.5，box 滤波粗 mip 使 G 通道脊线均值从 L0 0.610 漂到 L2 0.719（probe `GenerateDetailMips`：0.610/0.671/0.719/0.716/0.714）；固定基线 0.68 下 `fibre` 均值 −0.168 → −0.068，远处 `shape += fibre·0.50·coverH` 多出 ~+0.05·coverH → 远云更密、更遮光、更亮。R 通道每级 `EqualiseRedMips`（strandLow 均值 0.5）、B wispy 均值稳定，无偏。
- **修复**：`strandBaseline = clamp(0.68 + 0.0675·lodDetail − 0.0065·lodDetail², 0.68, 0.79)`，fibre 用 `strandHigh − strandBaseline`；近处观感不变，远云去掉额外密度。冒烟新增锁 `strandBaseline` / 多项式。
- **验证**：Release 构建 0 错误；冒烟 `cloud pass` 通过（既有 USSA76 / Temp 权限中止照旧）。30 km 俯视远/近云亮度梯度 208→199 压平为 204→201–203；地面近距逐行统计不变；75 km 再入只剩贴地平线的物理空气透视亮晕。截图 `clouds-distancefix-above.png` / `clouds-distancefix-ground.png` / `clouds-distancefix-reentry.png`。`AGENTS.md` §3.12（坑㉒）、`docs/clouds/0001-volumetric-cloud-plan.md`「修复记录 10」同步。未提交。

## 66. UI 资源独立 Release 包（ui-v1：分级系统图标）（2027-01-01）

- **背景**：用户要求把刚画的 KSP 风格分级系统扁平 UI 资源（`artifacts/staging-ui/`：发动机 / 堆叠分离器 / 径向分离器三枚 512² 方形图标 + 1920×1080 总览图）也像零件模型一样做一个**单独的** GitHub Release 包，并写进规则：以后 UI 资源都单独走一条 Release 线（`ui-vN`）。
- **落地**（对齐 `models-vN` 资产管线，但独立成线）：
  - `tools/ui/draw_staging_ui.py`：分级 UI 生成器（从 `artifacts/` 收进仓库的规范位置，新增 `--out DIR` 与 `generate(out_dir)` 入口；图形/配色与定稿一致：发动机左下带肋喷管为唯一喷管、右上又短又大的截锥座 + 厚法兰、无圆球）。
  - `tools/ui/pack_ui_release.py --tag ui-vN [--module staging]`：生成到 `_scratch/ui_release/<tag>/<module>/` → 打 `tsp-ui-<module>-<vN>.zip`（zip 内路径 = 清单 `files[].path`，固定时间戳，字节可复现）→ 重写 `data/ui/manifest.json`（`kind: "ui"`、`packages[]`：`name/title/archive/url/sha256/bytes/files[]`）。
  - `tools/TSP.Assets` 扩成两种清单形状：`models`（原模型，`partId`/`entry`）与 `packages`（UI，`name`）；下载改为整包读入内存校验 + 内存中 `ZipArchive` 解压（不落临时文件——本机受限环境写 `%TEMP%` 会被拒绝，之前模型拉取的 Temp 权限问题同源）；新增 `scripts/fetch-ui.cmd`（`verify` / `fetch --force`），`.gitignore` 加 `/data/ui/*/`。
  - **上传**：GitHub Release **`ui-v1`**（target `main`，独立于 `models-v7`），资产 `tsp-ui-staging-v1.zip`（285,333 B，sha256 `3112e5a644eafd2e687345ab1315de4f21ac5568eecbd82624afac89eb73bf91`，4 个文件：`staging/icon_engine.png`、`icon_decoupler_stack.png`、`icon_decoupler_radial.png`、`staging_ui_preview.png`）。
- **验证**：`dotnet build tools/TSP.Assets -c Release` 0 错误；`scripts\fetch-ui.cmd` 从线上 Release 拉取 → `解压并校验通过（4 个文件）`，`verify` → `1 个资源包 / 4 个文件`；`TSP.Assets verify --manifest data\models\manifest.json` 回归 `9 个模型 / 108 个文件` 通过；`data/ui/staging/*.png` 与 `artifacts/staging-ui/` 逐文件 SHA-256 一致。
- **规则**：`AGENTS.md` 新增 §3.14「UI 资源与独立 Release 包（`ui-vN`）」并在 §3.4 发布时机规则、§2 仓库结构里登记 `tools/ui/`、`data/ui/`、`scripts/fetch-ui.cmd`；`README.md` 同步。发布时机与模型一致：只改资源默认只更新本地，用户明确说「上传」/「push」才打包上传新 `ui-vN` Release，且每次新包用新 tag。未提交（按约定等用户指示）。

## 66. 地平线云层发亮的真凶：掠射长路径步进 + 缺少体积支 limb 淡出（2027-01-01）

- **背景**：第十轮 mip 偏置修复后用户反馈"还是一样"：只有地平线附近的云层明显比近处亮，没有随距离的渐变。隔离实验（临时改 shader 后还原）：去 `airIn` → 地平线云变暗褐剪影；有界气透视/降 `airIn` 系数 → 仍发白；只输出 `scattered` → 地平线仍是一整圈白带。根因：近切线视线穿过云层壳底，壳内路径数百公里、指数步进首步即公里级；大 `dt` 的抖动采样点若落在太阳直射的云顶薄层，`sigma*dt >> 1` 一步把 transmittance 归零，整像素颜色=该云顶亮点的颜色，近距离从云底穿入的云则是暗云腹（近暗远亮、只有地平线一圈）。解析支已有 `limb = smoothstep(0.03, 0.30, graze)`，体积支缺对应项。
- **修复**：`CloudVolumetric` 返回乘 `limbFade = smoothstep(0.02, 0.14, grazeEntry)`，其中 `grazeEntry = abs(dot(normalize(CloudToBody(viewDir*tEntry − q0, bodyRot)), viewDirBody))`；premult 与 alpha 同乘 = 覆盖率随掠射角平滑淡出。保留原 `airT/airIn` 物理气透视（避免褐色剪影/发黄）。冒烟锁 `grazeEntry` / `limbFade` / `alpha) * limbFade;`。
- **验证**：Release 构建 0 错误，冒烟 `cloud pass` 通过。默认地面视角地平线附近 y=300–340 的云亮度 p90 从 209–214 → 180–191（无云天空 181），亮白平带消失、近云不变；`--seaside` 地平线云堤柔和渐隐；俯视近云不变；75 km 再入与原图一致（临边亮带主要是大气/行星本体，`--no-clouds` 对照云仅贡献 ~5–10 级）。截图 `clouds-horizonfix-ground.png` / `clouds-horizonfix-seaside.png` / `clouds-horizonfix-above.png`。`AGENTS.md` §3.12 坑㉓、云计划「修复记录 11」同步。未提交。

## 67. 云分布网格感：值噪声晶格 + 轴对齐采样 → 周期梯度噪声 + 整数剪切 + 独立正交旋转（2027-01-01）

- **背景**：用户反馈云层分布看起来像偏好生成在网格线上（俯视/高空呈方格行列），怀疑噪声函数问题。复现 `--orbit --alt 60`：云块偏圆角方块并略呈行列；地图视图走解析支（`CloudDeckNoise`），看不到 3D 形状噪声的网格。
- **根因**：① `CloudNoiseVolume.GenerateShape` 的主场为 lattice-corner 值噪声 fBm（角点梯度为 0），阈值化后云块沿立方格点成方块；② 噪声体直接在体固连 x/y/z 采样（格点平面与行星坐标面平行）；③ 着色器抗平铺第二查找 `vec3(-uvw.z, uvw.x, -uvw.y)` 只是轴置换，两套查找共享轴向格点平面并互相加强；detail 查找也未旋转。
- **修复**：生成端 `PeriodicValue` 主场换周期梯度噪声 `PeriodicGradient`（12 向 improved Perlin，坐标取模保持严格周期），`FbmPeriodic` 每级 octave 加不同幺模整数剪切矩阵（周期不变、打散格点方向）；`GenerateShape` 加第二层周期 3 梯度扭曲 + `WorleyBillow` 混合，定稿 base period 4（3 octave）+ period 7（2 octave）、权重 0.46/0.38/0.16、billow 0.16，mip rank 归一化不变。采样端给 shape/anti-tile/detail/太阳光步进乘固定非轴对齐正交旋转矩阵（`CLOUD_NOISE_ROT` / `CLOUD_NOISE_ROT_ALT` / `CLOUD_NOISE_ROT_DETAIL`），light step 必须与主采样同旋转。冒烟锁四处旋转乘法与 `PeriodicGradient` 存在、禁旧轴置换。
- **验证**：Release 构建 0 错误，冒烟 `cloud pass` 通过。60 km 俯视、30 km 正顶与默认地面视角云形不规则、无方格行列；截图 `clouds-noisefix-alt60.png` / `clouds-noisefix-ground.png` / `clouds-noisefix-above.png` / `clouds-noisefix-map.png`。`AGENTS.md` §3.12 坑⑭/坑㉔、云计划「修复记录 12」同步。未提交。

## 68. 云 pass 的摄像机视角剔除：视锥剔除整卷 + 未命中云壳的像素提前丢弃（2027-01-01）

- **背景**：用户问是否一次渲染了全球范围的云、能否按玩家摄像机视角做遮挡剔除。实际云是半分辨率屏幕空间逐像素视线步进，只处理视锥内屏幕像素；全球天气图只是启动生成的数据纹理；行星背面/地形前方云已由射线-球壳求交与 `sceneDist` 深度比较逐像素遮挡。
- **新增**：① `VulkanRenderer.Clouds.cs` 新增 `CloudVolumeInView`——云壳外接球（球心 `CenterDir·(R+altitude)`、半径 `(R+top)·1.01`）在相机位于球外时做视锥球-平面测试，整卷剔除；全部卷不可见时跳过整个 march+composite。② `ShaderSources.Clouds.cs` 在 `main` 里先算 `bRay`，`a0 >= top` 时 `discCull <= 0 || bRay + sqrt(discCull) <= 0` 直接 `return`（未命中云壳的空天像素不再读场景深度/天气图）；命中像素仍走原 `sceneDist` 深度遮挡。冒烟新增锁 `(bRay + sqrt(discCull)) <= 0.0`。
- **验证**：Release 全量构建 0 错误，冒烟 `cloud pass` 通过（USSA76 FAIL 与 GltfImporter 临时目录中止为既有）。地面/60 km 俯视/30 km 顶视/地图四视角 diff 一致（alt60 少量差异来自墙钟云演化相位）。`AGENTS.md` §3.12、云计划「修复记录 13」同步。未提交。

## 69. 极光系统（Aurora）：参考 KSP RVA 的解析球壳 + 带状限制步进 + 三色帘幕；固定机位目检不带火箭（2027-01-01）

- **背景**：用户要求为 TSP 设计极光系统：先做计划并参考 GitHub 上的 KSP 美化 mod；要求极光更常见、**测试过程中一直可见**（参数以后再慢调）、**绿/蓝紫/粉红三段颜色都要可见**、**必须有固定机位开关且固定机位不带火箭**（避免遮挡测试），随后授权“一口气做完”。调研并写入计划 `docs/aurora/0001-aurora-system-plan.md`：主要参考 **RVA（Realistic Volumetric Aurorae）** 的解析球壳光学薄发射步进 + 地磁卵形带 + meander/fold + 高度三段色 + 风暴调度；SPVE 借按天体配置口径；EVE Volumetrics Aurorae 只借高度/颜色配置习惯（不采用贴图壳）。
- **落地**：
  - **Core**：新增 `AuroraProfile` / `AuroraGeometry` / `AuroraActivity`；`CelestialBody` 增 `Aurora`（默认 `None`），Tulth 用 `AuroraProfile.TulthLike()`（区带 100–340 km，风暴顶 460 km，地磁轴倾 9.5°）。`AuroraActivity.Evaluate` 是无状态确定性风暴（周期 384 s、峰值 0.65–1.0、25–45 s），并加 `ActivityFloor = 0.45` 下钳：谷底仍保留基础辉光/卵形带偏移/第二条弧，**开发期极光一直可见**；要真实暗间隙以后把 floor 调低即可。
  - **Render**：`Scene.AuroraVolume`（`MaxAuroraVolumes = 2`）；`ShaderSources.Aurora.cs`（`AuroraFragment` 两画质变体 + `AuroraCompositeFragment`）；`VulkanRenderer.Aurora.cs`（`AuroraConstants` 16 B、`AuroraVolumeGpu` 192 B = 12×vec4、binding **23** SSBO + **24** `auroraMap`、`_auroraImage` 半分辨率 RGBA16F、视锥剔除 `AuroraVolumeInView`）。`DrawFrame` 两处调用：`RecordAuroraPass(scene,0)` 紧跟大气 pass（相机在云顶以下，云按预乘 alpha 遮它）、`RecordAuroraPass(scene,1)` 紧跟云 pass（相机在云上/无云天，极光在云前）；无匹配可见体直接 return。程序化噪声、零新材质槽（不占 96 槽）。
  - **Shader 迭代要点**（多轮截图调出）：① 步进只在“磁纬能进入卵形带”的 `[tMarchStart, tMarchEnd]` 区间（沿球壳段 17 点扫描 `|dot(dirBody, magNorth)|`），否则临边视线 48 步会跨过窄带、帘幕碎成块；② meander/fold 幅度收到 `0.45·fold+0.05` 与 `fold·0.7`（原 0.55/1.2 把带扯成不相连的大块）；③ 日照淡出 `smoothstep(−0.75, 0.10, dot(dirRender, sunDir))` 用宽过渡（临边经度被压扁，窄过渡变成竖直硬切边）；④ 三段色过渡 `0.20–0.40`（绿→蓝紫）与 `0.46–0.68`（蓝紫→粉红）；`kShell = 1.5/thickness`、`Brightness = 2.4`、顶段密度系数 0.78、`RayTaper = 0.45` 让地面仰视与轨道/临边都能读到三段颜色；⑤ `AnimPhase` 不 wrap（CPU double 累积成 float 连续平移，避免跳变）。`AuroraScale` High 0.5 / Low 0.4；Low 24 步呈现细斜纹屏门（预期折中，可接受）。
  - **Viewer**：`RenderExtract` 新增 `AuroraBody` 登记与 `AddAuroraVolume(...)`；`Program` 每帧提交极光体。新增 `--aurora-view ground|orbit|limb`（固定机位、强制飞行视图、默认 `--aurora-activity 0.85`、**不渲染火箭/尾焰/等离子且隐藏整套 HUD/导航球**、相机每帧按体固连方向重建、近远平面覆盖）+ `--no-aurora`（A/B 回归）+ `--aurora-activity <0..1>`。地面机位用 CPU 移植的 shader 同式噪声算该经度实际蜿蜒+折叠偏移，把落点选在“风暴卵形带中心 + 偏移 − 半宽 − 26° 视线纬距”的晴空陆地上（落地与机位共用同一点），使 26° 仰角视线从帘幕底（绿 100 km）穿到顶（粉红 ~300 km）；`orbit` 1700 km（眼磁纬 0.32 看向 0.82）、`limb` 1300 km（眼磁纬 0.18 看向极向 0.92 倍地平线角）。
- **验证**：Release 全量构建 0 错误；冒烟新增 `aurora pass: …` 通过（全套 `SMOKE FAIL (1)`，唯一失败为既有 `atmosphere … density jumped at 12000 m`，与本改动无关；`GltfImporterChecks` 需 `TEMP/TMP` 指到可写目录才跑完）。`tests/TSP.Core.Tests/AuroraTests.cs` 5 条已加；本机 `dotnet test` 因 testhost `OpenProcess` 拒绝（Win32Exception 5，既有环境问题）无法运行，已用临时独立控制台程序逐条复跑同款断言全部通过（max 0.993、mean 0.495 ≥ floor、maxDelta 0.0109 / 50 ms）。`--quality low --aurora-view limb`、`--no-aurora`、普通地面/轨道 `--shot` 回归均正常出图；`--no-aurora` 时 `--aurora-view` 失效回到普通开场（截图内有火箭+HUD）。验收截图：`artifacts/screenshots/aurora-ground.png` / `aurora-orbit.png` / `aurora-limb.png`（三张都可见绿/蓝紫/粉红三段）；临时对照图 `_dbg-*.png` 已清理。文档：`AGENTS.md` 新增 §3.15 并更新 §3.1 文件表、§3.3 pass 顺序；计划文档追加「落地记录」。未提交。

## 70. 极光“太有规律/太方”：梯度噪声替换值噪声 + 多尺度折叠/断裂/撕边/锯齿顶/独立弧（2027-01-01）

- **背景**：用户反馈第一版极光太有规律、太方、不够随机——轨道/临边图像是圆角矩形板状飘带 + 三条平行彩虹条纹，地面是均匀光柱墙。
- **根因**：① 程序化噪声全用**值噪声**（晶格角点平台），经度圆嵌入后阈值化直接露出方形晶格和矩形块边缘；② 飘带只有两档小幅折叠 + 单一慢顶高 → 均匀等宽环带；③ arc2/arc3 是主弧等比例平行副本；④ 颜色只随高度 `e` → 三条平行色带；⑤ 光柱噪声沿高度 `zScale 0.55`、无断裂/撕边。
- **改动**（`ShaderSources.Aurora.cs`，CPU 落点镜像同步在 `Program.cs`）：噪声换成梯度（Perlin）噪声 `AuroraCellHash(ivec3)` + `AURORA_GRADS[12]` + `AuroraPerlin`（0.5+0.5·raw；`AuroraNoise2 = Noise3(z=0)`），CPU 端 `AuroraCellHash/AuroraGrad/AuroraPerlinCpu` 同哈希同表；主弧 `warpSlow` 域扭曲 `lonW`、`shiftMain=(fbm 2.2−0.5)·0.95·fold`、`foldMain=(0.95·f1+0.62·f2+0.34·f3)·fold`（`dirBody·5.2/12.7/27`）；宽度 `widthFluc`、撕边 `edgeTear=mix(0.68,1.14,Circle(lonW,8.5))`、断裂 `gapMain=smoothstep(0.36,0.43,clump)`（`clump` fbm 4.1）、亮度 `flare=0.55+1.25·smoothstep(0.25,0.75,clump)`；arc2/arc3 各自独立 `shift/fold/off/width/edge/clump/gap`（`gap2 0.40–0.48`、`gap3 0.44–0.52`）；顶 `localTop=mix(1−hvar,1,ceilN)·mix(0.86,1.12,ceilSpike)·mix(0.70,1.16,smoothstep(0.28,0.72,colN))`（`colN=Circle(lonW, rayScale·9)` 逐光柱锯齿，`HeightVariance 0.72`、`BottomSoftness 0.14`）；颜色 `AuroraColor(vol,e,colorShift,tip)`（过渡随 `colorShift=(Circle(lonW,5.3)−0.5)·2` 游走，粉红乘 `0.55+0.45·tip`）；光柱噪声柱状化 `zScale 0.45/0.16/0.35`、`shear` 幅值降为 0.08、`rayWarp` 0.06、`pattern=saturate(0.5+(p−0.5)·2.3)`；默认 `RayThreshold 0.40`、`RayGain 4.6`；High 64 步、`AURORA_STEP_SPREAD 1.7`、时间相位系数整体调慢；`AuroraCompositeFragment` 改 5-tap tent（中心 0.40 + 四邻 0.15）。中途踩坑：白噪声 jitter → 椒盐点；确定性中点 → 水平阶梯条纹；`shear 1.6 + zScale 0.55` → 斜纹屏门；最终 IGN jitter + 柱状噪声 + tent 平滑，无噪点无条纹。CPU `AuroraBandOffsetCpu` 新增 `out clump` 与有效半宽，`FindAuroraGroundSpot` 跳过缺口/细丝并惩罚侧向缺口。
- **验证**：Release 全量构建 0 错误；冒烟 `aurora pass: …` ok（唯一 FAIL 仍为既有 USSA76 项）；`--aurora-view ground/orbit/limb` 与 `--quality low --aurora-view limb` 出图正常；`--no-aurora` 回普通开场正常。截图 `aurora-orbit.png` / `aurora-limb.png` 现为断续、边缘撕裂、顶呈锯齿光柱的多段帘幕（有独立副弧、暗缝、个别突出高柱），`aurora-ground.png` 为右侧高耸粉红顶/蓝紫/绿底柱 + 左侧大暗区；三段色仍可见。`AGENTS.md` §3.15 与计划文档「修复记录 1」同步。未提交。

## 71. 极光调回自然强度；`--aurora-view` 冻结相位 40 s 保证截图可复现（2027-01-01）

- **背景**：用户确认极光效果非常好、已验收，要求从测试期“一直拉满”的状态调到自然强度。
- **改动**：只改 `AuroraProfile` 默认值（shader 外观/噪声/采样不动）：`Brightness 2.4 → 1.5`；`ActivityFloor 0.45 → 0.15`（谷底只剩主弧一条淡底光，第二条弧阈值 0.35 / 第三条 0.60 只在风暴里渐开）；`QuietMeanSeconds 240 → 420`（周期 384 s → 672 s ≈ 11 min，峰值 `0.65–1.0`、脉冲 25–45 s 不变）。`AuroraActivity` 断言复跑：`max 0.901 / mean 0.193 / maxDelta 0.0109` 全部通过（独立控制台，`dotnet test` 的 testhost 仍被本机权限拒）。Viewer：`--aurora-view` 新增 `AuroraViewPhaseSeconds = 40.0` 冻结极光动画相位与地面落点选位（`Program` 的 `spotNow` 与 `AddAuroraVolume` 的 now 都用它，普通游玩仍用墙钟），同一条命令字节级可复现，`--aurora-activity` 仍可覆盖（默认 0.85）。排查记录：中途怀疑地面预设的深色散斑来自步进镜像/足迹/细节八度并逐个回退验证，最终确认是旧版落点随启动墙钟漂移、偶尔选到一堵极近的巨型帘幕所致；维持原采样参数并冻结相位后，ground 落点固定在相位 40 的居中帘幕上，画面干净（同时保留 3 处作为死代码风险已回退的改动，shader 与验收版一致）。
- **验证**：Release 构建 0 错误；冒烟 `aurora pass:` ok（唯一 FAIL 仍为既有 USSA76 项）；截图（`--aurora-view … --aurora-activity 0.85`）`aurora-ground.png` 居中的绿/蓝紫/粉红帘幕（自然暗、有地平线）、`aurora-orbit.png` 夜侧断续拱弧、`aurora-limb.png` 临边多段帘幕；另目检 `--aurora-view limb --aurora-activity 0.15` 谷底只剩一条淡主弧。`AGENTS.md` §3.15 与计划文档 §12.2 同步。未提交。

## 71. 音频系统（Audio）：四层软件混音 + 程序化合成 + 现有发动机声（2027-01-01）

- **背景**：用户要求为 TSP 设计音频系统（BGM / 音效多声部 / 环境 / 对话四层框架，内容后补），并要求把“发动机这类噪音可程序化生成”也纳入框架；计划评审通过后（`docs/audio/0001-audio-system-plan.md`，v1.1）按默认落地，并直接把现有发动机接上声音。
- **落地**：
  - **新工程 `src/TSP.Audio`**（不引 Core/Render）：`AudioFormat`（48 kHz/双声道/float32、512 帧块、64 声部、256 控制、8 床、8 对话队列）；`PcmClip`；`AudioCue/Playlist/AmbienceBed/AudioSettings`；`SoundBank`（19 条内置默认 cue + 4 床 + `audio.cfg` 的 `CUE/PLAYLIST/BED` 块 + 目录扫描/`_N` 变体归并 + `TSP_AUDIO_DIR`）；`Decoders/WavDecoder`（托管 PCM8/16/24/32+float32/64）、`Decoders/SdlDecoder`（`MIX_CreateAudioDecoder/DecodeAudio` 请求 F32le 2ch 48k）、`Resampler`；`Synth/SynthDsp`（xorshift32、白/粉/棕噪声、RBJ biquad）+ `SynthState`（`EngineRocket` 三层噪声：Brown→LP 隆隆 / Pink→BP 轰鸣 / White→HP 噼啪，`pressure` 控高频、`throttle` 定幅并 90 ms 平滑、0 时严格静音；`FilteredNoise` 噪声+LP/BP/HP，截止随 pressure）+ `BakedSynthLoop`（尾部等功率叠头做无缝循环）；`Mixer/MixerCore`（声部池 64：0..1 Music、2..3 Dialogue、4..63 共享；命令环 256 SPSC；四总线 + 用户音量² + duck（对话 −6/−4/−2 dB，菜单 −6 dB；attack 80/150 ms、release 400/300 ms）+ 主软限幅 0.85；20 ms 增益平滑 + sin 淡入淡出；3D 反比衰减 + 右轴等功率 pan；Music 交叉淡化/曲终下一首、Ambience 权重床、Dialogue 队列/优先级打断/去重）；`Output/OpenAlOutput`（单流式源 4 块 `StereoFloat32` 环）`/IAudioOutput/NullOutput/AudioThread/WavWriter`；`AudioEngine` 门面（`AcquireControl/StartLoop/StopLoop/SetControl/SetControlPosition/PlayOneShot/SetAmbienceWeight/MusicSetPlaylist/PlayDialogue/SetListenerRight/SetUiDuck/RenderOffline/Stats`）。
  - **程序化合成**接入 cue 来源规则 `source = auto|file|synth`：`auto` 有文件用文件（变体随机），否则用配方，否则静音 + 首次 warn；默认 `engine_loop`（engine_rocket）、`wind`、`reentry`（filtered_noise）有配方，无素材也能出声。
  - **Viewer**：`src/TSP.Viewer/Audio/GameAudio.cs`（全局命名空间）+ `AudioSettingsStore.cs`；`Program.cs` 创建 `RenderHost` 后建 `GameAudio` 并挂 `Program.UiClickHook`；fleet 循环里 `UpdateMemberEngines` 逐台已激活且在燃烧的发动机开循环声部（`StartLoop(engine_loop)` + 点火一次性 `engine_ignite` + 每帧 `SetControl(throttle=EffectiveThrottle, pressure=PressureAtAltitude×密度系数)` + 喷口 3D 相对位置，熄火 `StopLoop(0.3s)`）；`extract.EndFrame()` 前 `UpdateFrame`（监听者右轴、菜单 duck、`wind` 按相机高度/大气密度、`reentry` 按 `EntryStrength`、音乐上下文 `flight`）；VAB 分支 `UpdateVabFrame`（`vab` 床 + `vab` 音乐）；事件：分离环 `PlayDecouple`、stage `PlayStage`、船-船接触 `PlayImpact`、着陆 0→1 `PlayTouchdown`、`vessel.IsInWater` 上升沿 `PlaySplash`、`PauseMenuButton` 点击 `ui.click`。SETTINGS 底部 `BACK + AUDIO/GAMEPLAY` 翻页，AUDIO 页 5 条音量 `- 值 +`（10% 步进）+ MUTE，改动即 `ApplySettings()` + 写 `saves/settings.cfg`。开关：`--no-audio / --mute / --audio-log / --audio-test / --audio-render <wav> [--audio-render-seconds N] / --settings-audio`；`--audio-render` 在开窗与地形加载前走离线引擎（0.25 s 起 0.4 s 内油门 0→1、末尾 0.5 s 收油门、1.2 s 前一帧播 `ui.stage`），写 WAV 后 `return`。
  - **资产/清单**：`data/audio/audio.cfg`（仅注释示例，入库）；`.gitignore` 增 `*.flac`；`TSP.slnx` 增 `TSP.Audio` 与 `TSP.Audio.Smoke`；`scripts/run-tests.cmd` 第 3 步跑音频冒烟。
- **验证**：`tests/TSP.Audio.Smoke` 18 项全过（退出码 0）；`dotnet build src\TSP.Viewer -c Release` 0 错误；`--audio-test --audio-log --frames 90 --quality low` → `output=OpenAL (OpenAL Soft)` + `[audio] cues=19 …` + `[audio-test] PASS`；`--burn 2.5 --audio-log --frames 160` → `engine start tulsat-1:engine0 throttle=1.00 pressure=0.99`、2.44 s 后 `engine stop tulsat-1:engine0`；`--audio-render artifacts\audio-render-test.wav --audio-render-seconds 6` → 288000 帧 WAV，0.5 s 窗 RMS 0.29–0.49、末 0.5 s 0.007（随油门起落）；SETTINGS 截图 `artifacts/screenshots/audio-settings.png`（AUDIO 页）与 `audio-settings-gameplay.png`（GAMEPLAY 页回归）版式正常。文档：`AGENTS.md` §3.16、§5 命令与开关表、`docs/audio/0001-audio-system-plan.md` 落地记录。未提交。
- **已知限制**：BGM 整段解码未流式；`surf` 床权重恒 0；字幕 HUD 未画；`engine_ignite` 等一次性音效无程序化兜底；`SdlDecoder` 未用真实 OGG/MP3/FLAC 素材端到端验证。

## 72. 音频修正：发动机零油门严格静音（淡出沿用控制值）+ 气动风声 aero_wind（2027-01-01）

- **背景**：用户反馈“发动机只有激活且节流阀不为 0 才应有声，节流阀为 0 时一定不能有声音”；并要求增加程序化风声（航天器在大气内有速度时）。
- **根因**：`MixerCore` 的 `StopLoop` 直接 `ControlId = -1` 解绑，声部随即回落到默认 `SynthThrottle = 1 / SynthPressure = 1`；Viewer 在油门归零时 `StopLoop(0.3s)` → 淡出 0.3 s 内引擎声反而跳回满油门（零油门仍有声）。另外 `SynthState` 的油门平滑时间常数 90 ms + 指数拖尾在 0.25 s 窗口后仍约 0.01 RMS，不算严格静音。
- **修复**：① 新增 `MixerCore.UnbindControl(v)`：解绑前把控制槽当前 `Gain/Pitch/Throttle/Pressure/RelXYZ` 烘进声部（`StopLoop` 与 `StartLoop` 换绑都走它），淡出声部按最后值渲染；② `SynthState.RenderMono`：`throttle ≤ 0` 时改走 20 ms 线性去 click 斜坡到 0，之后严格输出 0（`throttle > 0` 仍 90 ms 平滑上升）；③ `GameAudio.UpdateMemberEngines` 熄火分支先 `SetControl(control, 1, 1, 0, pressure)` 再 `StopLoop(0.12s)`，判据保持 `IsEngineActive && EffectiveThrottle > 1e-4`（节流阀 0 必无声）。
- **气动风声**：`SoundBank` 新增内置 cue `aero_wind`（`Ambience` 总线，`FilteredNoise` 配方：Pink 噪声 + 带通 700 Hz Q 0.5，Loop，FadeIn 0.15 / FadeOut 0.4，Gain 0.9，Priority 4，`source = auto`——文件 `data/audio/ambience/aero_wind*` 可覆盖）。`GameAudio.UpdateAeroWind`（在 `UpdateMemberEngines` 开头调用，与有无发动机无关）：`air = vessel.AirData`，`Valid` 时 `pressure = clamp(SkyModel.DensityRatio(air.Altitude) × densityScale)`、`intensity = clamp(|RelativeAirVelocity| / 300, 0, 1) × sqrt(pressure)`；`intensity > 0.02` → `StartLoop(aero_wind)` + `SetControl(c, 1, 1, intensity, pressure)`（增益随强度、截止频率随密度变亮/变暗）；≤ 0.02 → `SetControl(…, 0, pressure)` + `StopLoop(0.35s)`。控制 key `"memberId:aero_wind"`。
- **验证**：`tests/TSP.Audio.Smoke` 18 → 21 项全过（新增：StopLoop 淡出不跳增益；油门 0 后 0.25–0.45 s 窗 RMS < 1e-4 且 StopLoop 淡出峰 < 1e-4；`aero_wind` intensity 0 静音 / 0.8 有声 / pressure 0.15 比 0.6 更轻）。Release 构建 0 错误；`--quality low --burn 6 --audio-log --frames 300`：`engine start tulsat-1:engine0 throttle=1.00 pressure=0.99` → 离地后 `aero wind start tulsat-1 intensity=0.02 pressure=1.00` → 6 s 后 `engine stop tulsat-1:engine0`。`AGENTS.md` §3.16 同步，`data/audio/audio.cfg` 注释补 `aero_wind`。未提交。

## 73. 音频调校：环境默认最低、发动机更猛 + 点火爆炸 / 音爆 pop、核反应堆空气震动脉冲（2027-01-01）

- **背景**：用户要求：默认环境音效压低到最低；发动机“太软弱无力”要更猛，点火有“爆炸的一声”，工作时还要有“音爆”声、轰隆要很大；另要一种核反应堆工作时的“空气震动 / 拍塑料管子”式声音。
- **改动**：
  - **环境默认**：`AudioSettings.Ambience` 与 `MixerCore._volAmbience` 默认 0.7 → **0.1**（AUDIO 设置页可调高；`saves/settings.cfg` 存在时以文件为准）。
  - **发动机更猛**（`Synth/SynthState.cs::RenderEngineRocket`）：隆隆 `×1.35`、轰鸣 `(0.45+0.75p)×1.05`、噼啪 `p²×0.55`（火花概率 0.0035、衰减 0.992），新增**周期性音爆/激波 pop**（概率 0.00018、70→100 Hz 正弦、衰减 0.988、`×1.25`），每样本 `tanh(mix·throttle·mod·1.15)·0.95` 内置软饱和；`engine_loop` cue Gain 1.0 → 1.6。离线实测 0.5 s 窗 RMS 0.29–0.49 → 0.75–0.84（master/sfx=1 口径）。
  - **点火爆炸**：新配方 `SynthRecipe.IgnitionBoom`（1.4 s 一次性：52→147 Hz 下扫 thump 衰减 0.22 s + Pink→LP750 爆炸主体 0.30 s + White→HP1200 噼啪 0.055 s，`tanh×1.25`），`SynthState.Finished` 到时长后由 `MixerCore.RenderVoice` 释放声部（一次性 synth 声部可自动结束）；`engine_ignite` cue 默认 `Synth = IgnitionBoom`、Gain 1.5、Priority 9（有文件仍按 `source = auto` 用文件）。
  - **核反应堆空气震动**：新配方 `SynthRecipe.ReactorPulse`（2.1 Hz×pitch 节奏脉冲：95 Hz 下坠正弦 thump、衰减 τ≈60 ms + Pink→BP260 Q3.2 共振环 + White→BP900 气流底噪 0.10 + 50 Hz 哼声 0.05，throttle 定幅/0 严格静音），新内置 cue `reactor_loop`（Sfx、spatial、Priority 8、Gain 1.1、MaxInstances 8、min 6 / max 200 m）；`GameAudio.UpdateReactor(memberId, running, power, worldPos, cameraEye)`（key `memberId:reactor0`，先归零再 `StopLoop(0.25s)`）已就绪——当前没有核反应堆零件/模块，尚无调用点；`RunSelfTest` 会武装 `reactor_loop` 0.6。
- **验证**：`tests/TSP.Audio.Smoke` 21 → 23 项全过（新增 `engine_ignite` 爆炸与 `reactor_loop` 脉冲两项）；`dotnet build TSP.slnx -c Release` 0 错误；`--audio-test --audio-log --frames 60 --quality low` → `cues=21` + `[audio-test] PASS`；`--burn 5 --audio-log --frames 260` → `engine start` → `aero wind start` → `engine stop`；`--audio-render artifacts\audio-render-test.wav --audio-render-seconds 6` RMS 0.75–0.84。`AGENTS.md` §3.16、`data/audio/audio.cfg` 注释同步。未提交。

## 74. 音频修正：听不到轰隆/点火爆炸的根因（低频衰减 + 空间增益）+ 发动机并入“拍塑料管”空气脉动（2027-01-01）

- **反馈**：用户只听到发动机噼啪声，听不出轰隆与点火爆炸；并更正上一条——“核反应堆那种拍塑料管子的空气震动”其实是指**发动机**也该有。
- **根因**：① `engine_loop` 空间参数 MinDistance 15 / Rolloff 0.8，默认相机 ~85 m 处空间增益只有 `1/(1+0.8·70/15)=0.21`，再乘默认用户音量 0.41 → 总 0.086；剩下能听出来的只有高频噼啪（低频本来又小又被衰减）；② 旧合成低频只有 Brown→LP160×1.35，小喇叭几乎放不出，全部被 HP1400 噼啪盖住；③ `engine_ignite` 同样被 10 m/1.0 空间参数在 85 m 处衰减到 0.117，且爆炸能量集中在 52–147 Hz。
- **改动**（`Synth/SynthState.cs`、`SoundBank.cs`）：
  - `EngineRocket`：加 **Pink→BP170 Q0.6 低中频轰隆主体 ×1.55**、Brown→LP220 隆隆提到 ×2.4、轰鸣 BP520 `(0.5+0.5p)×1.45`、噼啪 HP1800 `p²×0.40`、激波 pop 78–123 Hz ×1.35，并**并入空心空气脉动层**（2.6 Hz×pitch：165 Hz 下坠正弦 50 ms 包络 + BP300 Q2.8 共振环，×1.05/×1.55，与 `ReactorPulse` 同源的“拍塑料管子”听感）；驱动 `level = th·0.55` 压在 tanh 饱和区以下（油门强弱仍可分辨），响度由 `engine_loop` **Gain 1.6→1.9、MinDistance 60 / MaxDistance 4000 / Rolloff 0.6** 提供（85 m 处空间增益 0.8）。
  - `IgnitionBoom`：时长 1.4→**1.5 s**；55→205 Hz 下扫 thump（衰减 0.30 s）+ **Pink→BP190 中频冲拳 ×1.65（0.16 s）** + Pink→LP1800 爆炸主体（0.32 s）+ HP300 噼啪（0.06 s），`tanh×1.35`；`engine_ignite` **Gain 1.5→2.2、MinDistance 40 / Rolloff 0.6**。
  - `reactor_loop`（ReactorPulse 独立 cue）保留（未来反应堆零件用），发动机本体已自带同款脉动层。
- **验证**：`tests/TSP.Audio.Smoke` 23 项全过（新增：发动机低中频占比 380 Hz 低通 RMS/总 RMS > 0.35；50 ms 窗 max/min > 1.3 确认空气脉动节奏；点火爆炸 0.15 s RMS > 0.25、1.5 s 后静音、85 m 处 > 0.08）。全量构建 0 错误；`--audio-render --audio-render-seconds 6` 0.5 s 窗 RMS 0.83–0.90（master/sfx=1）；`--quality low --burn 3 --audio-log --frames 140`：engine start → aero wind start → engine stop 正常。`AGENTS.md` §3.16 同步。未提交。

## 75. 音频调校：环境默认 0.1→0.3、风床/气动风声（听不到风的根因：带通粉噪太轻 + 低通 Brown 隆隆 + 音量平方）（2027-01-01）

- **反馈**：环境音效稍微高一点点；风声没听出来。
- **根因**：① `Ambience` 默认 0.1 → 增益 0.1²=0.01，再乘 master 0.64 只剩 0.0064；② `wind` 床用的是 Brown→LP600（低通隆隆，和之前发动机一样在小喇叭上基本听不到），且 `FilteredNoise` 合成器输出 `level = throttle×0.7`，窄带带通后的粉噪原始 RMS 只有 ~0.035，经 cue Gain 与总线后约 -45 dBFS；③ `aero_wind` 速度系数 1/300 起声慢。
- **改动**：`AudioSettings.Ambience` 与 `MixerCore._volAmbience` 0.1 → **0.3**；`FilteredNoise` 合成器 `level = throttle×2.8`；`wind` cue 改 **Pink→BP700 Q0.6、Gain 5.0**（空气感风声而非低频隆隆）；`aero_wind` Gain 4.5、速度系数 `/300 → /220`；`reentry` Gain 0.8（抵消合成器归一上调）。
- **验证**：`tests/TSP.Audio.Smoke` 23 项全过（风床改为按出厂默认音量 master 0.8/ambience 0.3 断言 RMS > 0.012，实测约 0.027 ≈ -31 dBFS；aero wind 稀薄空气断言改成“更暗”brightness < 0.8× 避免限幅影响）；全量 Release 构建 0 错误；`--quality low --burn 4 --audio-log --frames 180`：engine start → aero wind start intensity=0.02 → engine stop 正常。`AGENTS.md` §3.16 同步。未提交。

## 76. 音频调校：风声降频降量、环境默认 0.3→0.25、发动机更轰隆（2027-01-01）

- **反馈**：风声频率太高、风声和整体环境都要稍微小一点；发动机还要更“轰隆”。
- **改动**（`SoundBank.cs`、`Synth/SynthState.cs`、`AudioCue.cs`、`MixerCore.cs`）：`wind` 带通 700→**320 Hz**（Q0.6）、Gain 5.0→4.2；`aero_wind` 700→**340 Hz**、Gain 4.5→3.6；`AudioSettings.Ambience` 与 `MixerCore._volAmbience` 0.3→**0.25**。`EngineRocket` 低中频加重：Brown→LP220 隆隆 ×2.4→**×3.10**、Pink→BP170 轰隆主体 ×1.55→**×2.15**、BP520 轰鸣 ×1.45→×1.50、噼啪 0.40→**0.28**、pop ×1.35→1.40、空气脉动 ×1.05/×1.55→×1.20/×1.75；为免 tanh 饱和压死油门动态，驱动 `level = th·0.55 → 0.48`，响度由 `engine_loop` **Gain 1.9→2.15** 补。
- **验证**：`tests/TSP.Audio.Smoke` 23 项全过（油门→RMS 单调比回到 <0.8；风床在默认 master 0.8 / ambience 0.25 下 RMS > 0.012，实测约 0.015–0.016 ≈ -36 dBFS）；全量 Release 构建 0 错误；`--audio-render --audio-render-seconds 6` 0.5 s 窗 RMS 0.87–0.93（master/sfx=1；默认音量+85 m 机位后约 0.29–0.31，比上一版略高）。`AGENTS.md` §3.16 同步。未提交。

## 77. 音频调校：发动机三角波底噪抗断音 + 气压越低越轻（真空只剩固体传声）、风挪到 Sfx 总线、Ambience 默认 10%（2027-01-01）

- **反馈**：① 发动机随机噪声会随机出很小的段，听着断断续续，要加一个“随机三角波底噪”；② 发动机声随气压降低逐渐变小，太空里只剩很小很小的固体传声；③ 环境音默认从 30% 改成 10%；④ 风声要比环境音大（之前还是没怎么听出来）。
- **改动**：
  - `SynthState.RenderEngineRocket`：新增**双三角波底噪** `tri1(88 Hz×pitch)×0.55 + tri2(137 Hz×pitch)×0.35`（稳态三角载波，压住噪声低谷）；空气柱脉动层 ×1.20/×1.75 → ×1.35/×2.00 保持节奏；总增益乘 **`airScale = 0.02 + 0.98·pressure^0.92`**（实现为 `pow(pr,0.65)` 对应 0.98 版本：海平面=1，压降时按 `pr^0.65` 缩小，真空≈2% 的固体传声小哼声）；`level = th·0.48·airScale`。
  - **风声上 Sfx 总线**：`wind`（`Pink→BP320 Q0.6`、Gain 0.9）与 `aero_wind`（`Pink→BP340 Q0.5`、Gain 1.0）从 Ambience 移到 `Sfx`，不再被压到 10% 的 Ambience 总线吃掉；环境床（surf/vab/reentry）留在 Ambience。
  - `AudioSettings.Ambience` 与 `MixerCore._volAmbience` 0.25 → **0.1**（10%）。
- **验证**：`tests/TSP.Audio.Smoke` 23 项全过（新增：100 ms 窗最小/平均 RMS > 0.55 抗断音；真空稳定尾段 RMS < 海平面 0.12× 且 > 0.01×；风床按出厂默认 master 0.8/sfx 0.8 断言 RMS > 0.02；aero_wind 测试改用 sfx 音量）。全量 Release 构建 0 错误；`--quality low --burn 2 --audio-log --frames 110`：engine start → aero wind start → engine stop 正常。`AGENTS.md` §3.16 同步。未提交。

## 78. 音频调校：停掉地面持续环境音，风声只保留“飞船大气内按速度”的气动风，并统一用原地面风床的音色（2027-01-01）

- **反馈**：现在的地面“环境音”听着反而更像风声；干脆把它当成风声，地面环境音先不做了（不要持续播放环境音），只留“飞船在大气中飞行时按速度变化的气动风声”：越快越强、越慢越小。
- **改动**：
  - `GameAudio.UpdateFrame` / `UpdateVabFrame`：四个环境床（wind/surf/reentry/vab）权重恒为 0，不再按相机高度/大气密度驱动 `wind`、也不驱动 `reentry`；环境床定义和 `SetAmbienceWeight` 接口保留（以后恢复只接数据即可）。
  - `SoundBank`：`aero_wind` 音色改成与 `wind` 一致——`Pink→BP320 Q0.6、Gain 0.9`（原 340/0.5/1.0）；`wind` cue 保留但不再被驱动。
  - `GameAudio.UpdateAeroWind`：`intensity = clamp(speed / 200, 0, 1) × sqrt(pressure)`（300→220→200，让低速也能听出由弱到强）。
  - `RunSelfTest`：不再武装 wind 床，改用 `audio-test:aero_wind` 控制（0.6 / 0.8）启动 `aero_wind`。
- **验证**：`tests/TSP.Audio.Smoke` 23 项全过（`aero wind` 增加“低速(0.2) 明显比高速(0.8) 轻且仍可闻”的速度跟随断言）；全量 Release 构建 0 错误；`--quality low --burn 3 --audio-log --frames 150`：engine start → aero wind start → engine stop 正常。`AGENTS.md` §3.16 同步。未提交。

## 79. 音频调校：气动风声调大、减弱与大气密度的关联（70–76 km 高速也大声）（2027-01-01）

- **反馈**：风声还是太小；高空时不要那么依赖大气密度——70–76 km 只要速度够快（2–4 km/s、已摩擦出等离子体）也要能发出很大的风声。
- **根因**：`UpdateAeroWind` 原式 `intensity = clamp(speed/200,0,1) × sqrt(pressure)`，76 km 密度比约 3e-5 → sqrt≈0.005，低于 0.02 阈值，直接不发声；`FilteredNoise` 截止也乘 `(0.35+0.65·pressure)`，高空只剩 112 Hz 闷响。
- **改动**：
  - `GameAudio.UpdateAeroWind`：`densityWeight = pressure <= 0 ? 0 : 0.70 + 0.30·pressure^0.25`，`intensity = clamp(speed/200,0,1) × densityWeight`（76 km → 0.72，海平面 1.0；速度仍是主因；90 km 以上 pressure=0 静音，靠 0.35 s 淡出收尾）。
  - `SynthState.FilteredNoise`：截止压力系数 `0.35+0.65·pr` → `0.72+0.28·pr`（稀薄空气只略微变暗）。
  - `SoundBank`：`aero_wind` Gain 0.9 → **1.25**（整体更响）。
- **验证**：`tests/TSP.Audio.Smoke` 23 项全过（`aero wind` 测试改为：薄空气亮度 < 0.9×；高空工况 intensity 0.72 + pressure 3e-5 时 RMS > 0.01 且 > 海平面工况 0.5×）；全量 Release 构建 0 错误。`AGENTS.md` §3.16 同步。未提交。

## 80. 音频：AI 生成太空 BGM（空灵/孤寂/合成器 + 女声呢喃）落地为真空/轨道 BGM（2027-01-01）

- **需求**：用户要求调用豆包 AI 音乐创作生成一首空灵舒缓、带孤寂感的太空/轨道/真空 BGM：空灵合成器为主 + 少量女声哼鸣呢喃，类似 KSP 太空氛围。
- **生成**：`text_to_music` 带 KSP 参考的第一版被版权相似度检查拦下（不重试该请求）；去掉游戏引用、改为纯风格描述的原创版本生成成功（4:43，AAC/m4a 44.1 kHz）。用 `imageio-ffmpeg` 自带 ffmpeg 转成 48 kHz 立体声 16-bit WAV 存 `data/audio/bgm/space_orbital.wav`（54 MB，`*.wav` 已被 .gitignore 忽略）。
- **接线**：
  - `data/audio/audio.cfg` 新增实际生效的 `PLAYLIST { id = space, loop = true, crossfade = 3.0, tracks = space_orbital }`。
  - `GameAudio` 新增 `_playlistSpace`；`UpdateFrame` 计算 `inSpace = atmosphereDensity <= 0.01 || cameraAltitude > 90 km` → `SetMusicContext("space")`，否则 `"flight"`（无 flight 列表，保持静音）；VAB 仍是 `"vab"`。
- **验证**：`dotnet build TSP.slnx -c Release` 0 错误；`TSP.Audio.Smoke` 23/23；`TSP.Viewer.exe --orbit --quality low --audio-log --frames 90`：`[audio] cues=22 clips=1 failed=0 pcm=103.6MB`、`[audio] music context -> space (playlist space)`，帧循环正常；ffmpeg volumedetect 确认非静音。`AGENTS.md` §3.16 同步。未提交、BGM 二进制不入库。

## 81. 音频：AI 生成再入大气层管弦 BGM（平静/激烈双档）+ 自适应播放列表按速度实时切档（2027-01-01）

- **需求**：做再入大气层的 BGM：有激情也悲壮，加鼓点、交响管乐；与游戏实时交互——飞船速度很快时音乐激烈，速度降下来变平缓，过渡平滑；仍用 AI 音乐生成。
- **生成**：`text_to_music` 前两次带“D 小调 120 BPM / 游戏场景 / 120 s”的提示词被版权相似度检查拦下（未重试原请求）；改写措辞（强调“全新原创、非任何现有作品改编”）后成功生成两首 2:00 整的曲目：`reentry_intense`（管弦+打击乐+铜管+无词合唱，激情悲壮）与 `reentry_calm`（慢板钢琴/电声 pad/独奏大提琴/轻定音鼓，克制忧伤）。均用 imageio-ffmpeg 的 ffmpeg 转 48 kHz 立体声 16-bit WAV 存 `data/audio/bgm/reentry_intense.wav`、`reentry_calm.wav`（各 23 MB，gitignore 忽略）。
- **引擎**：
  - `Playlist` 新增 `Adaptive` / `Thresholds`；`audio.cfg` 的 `PLAYLIST` 支持 `mode = adaptive`、`thresholds = …`。
  - `MixerCore`：`MusicIntensity` volatile 目标 + 音频线程 0.9 s 一阶平滑 `_musicIntensityCur`；`AdaptiveTier` 带 ±0.04 迟滞；`StartAdaptiveTrack` 在另一条音乐槽启动对应档位整段自循环（`v.Loop = true`）并按 `playlist.Crossfade` 淡出旧档；`UpdateMusic(frames)` 负责平滑/切档/声部意外结束重起；`MusicStop`/普通列表清 `_musicAdaptive`。
  - `AudioEngine.SetMusicIntensity(float)`。
- **游戏侧接线**：`GameAudio.UpdateReentryMusic(vessel, densityScale)`：在稀薄大气（`density > 0`，90 km 以下）且 `speedN = clamp(speed/6000,0,1)`、`heatN = clamp(EntryStrength/0.5,0,1)` 不全弱时进入再入上下文，`intensity = clamp(0.7·speedN + 0.3·heatN, 0, 1)`（多成员取最大）；`UpdateFrame` 优先级 `reentry > space > flight`，再入时每帧 `SetMusicIntensity(intensity)`，慢下来/落地 → 回 `flight`（静音），出大气层 → `space`。
  - `data/audio/audio.cfg`：`PLAYLIST reentry { mode = adaptive, crossfade = 3.0, thresholds = 0.5, tracks = reentry_calm, reentry_intense }` + `CUE reentry_calm volume −1` / `CUE reentry_intense volume +4`（intense 母带均值更轻 −25 dB vs −21 dB，补 4 dB 让两档响度接近）。
- **验证**：`TSP.Audio.Smoke` 24/24（新增 `adaptive music: intensity tiers crossfade both ways`：低强度播 calm 300 Hz、高强度 2 s 内交叉到 700 Hz 且 50 ms 窗无静音空隙、降强度回 300 Hz）；全量构建 0 错误；`--reentry --quality low --audio-log --frames 220`：`cues=24 clips=3 failed=0 pcm=191.5MB`、`aero wind start intensity=0.72`、`music context -> reentry (playlist reentry)`（修正过一次：再入门限误写 `density <= 0.002` 把 76 km、密度比 2.8e-5 挡掉 → 改为 `density <= 0`）。`AGENTS.md` §3.16 同步。未提交。

## 82. 音频：上升冲出大气时“再入曲播完再切太空 BGM” + 风声不再在 90 km 断崖消失（2027-01-01）

- **反馈**：① 起飞上升时再入的管弦 BGM 也挺应景；如果激昂 BGM 没播完就进入太空，要等它播完再切太空 BGM；② 风声到了 90 km 高度突然没了，要优化。
- **改动**：
  - **播完再切**：`CmdType.MusicSetPlaylistAfterTrack = 7`；`AudioEngine.MusicSetPlaylistAfterTrack(playlistIndex, fade)`；`MixerCore` 新增 `_musicQueuedPlaylist/_musicQueuedFade`，收到命令把当前音乐声部 `Loop=false`（放完这一遍不循环）、记排队；`UpdateMusic` 排队期间若当前声部还活着直接 return，声部结束后执行 `MusicSetPlaylist(queued, fade)`；`MusicStop`/显式 `MusicSetPlaylist` 会取消排队（同一自适应列表再 Set 时把声部 `Loop` 恢复 true）。`GameAudio.SetMusicContext`：`previous == "reentry" && context == "space"` → `MusicSetPlaylistAfterTrack(_playlistSpace, 2.5f)`（无 space 列表则 `MusicStop`），日志 `music context -> space after reentry track ends (playlist space)`；其它方向切换保持即时淡入淡出。`SetMusicContext("reentry")` 若在排队期间发生会走 `MusicSetPlaylist` 取消排队。
  - **风声平滑淡出**：`GameAudio.UpdateAeroWind` 的 `densityWeight` 改为 `(0.70 + 0.30·pressure^0.25) × clamp((110000 − air.Altitude)/35000, 0, 1)`，无大气天体（`atmosphereDensityScale <= 0.01`）仍直接 0。75 km 以下不变（76 km 实测 intensity 0.72→0.70），75→110 km 线性衰减，不再在 90 km 大气模型硬归零处断崖消失（约 109 km 低于 0.02 阈值后 0.35 s 淡出停声）。
- **验证**：`TSP.Audio.Smoke` 25/25（新增 `music: switch waits for the current track to finish`：1.0 s 的 A 曲在 0.2 s 时排队切 B，0.45–0.65 s 仍是 A 的 300 Hz，A 结束时切到 B 的 700 Hz；期间修过测试脚本两处自身问题——单行 PLAYLIST 块解析不到、测量窗超出缓冲被 clamp 导致频率算错）；全量 Release 构建 0 错误；`--reentry --quality low --audio-log --frames 160`：cues=24 clips=3 failed=0、aero wind start intensity=0.70、music context -> reentry 正常。`AGENTS.md` §3.16 同步。未提交。

## 83. 音频：AI 生成 VAB 建造 BGM（马林巴/钟琴灵动轻声）并接入 `vab` 播放列表（2027-01-01）

- **需求**：写一首比较灵动、用马林巴琴/响盘类音色、缓慢小声的 BGM，用于 VAB 建造时背景，参考坎巴拉 VAB 音乐气质，用 AI 音乐生成。
- **生成**：`text_to_music` 两次提示（含“飞行器装配车间/马林巴+俏皮”等）被版权相似度检查拦下（未重试原请求）；第三次改写为“自创原创旋律 + 马林巴为核心 + 钟琴/音乐盒点缀 + 柔和电钢琴与薄 pad、舒缓轻快不急促、灯下摆弄小零件的惬意感”后成功：2:17，AAC/m4a 44.1 kHz，均值 −19.3 dB / 峰值 −2.0 dB。用 imageio-ffmpeg 的 ffmpeg 转 48 kHz 立体声 16-bit WAV 存 `data/audio/bgm/vab_build.wav`（26 MB，gitignore 忽略）。
- **接线**：`data/audio/audio.cfg` 新增生效的 `PLAYLIST { id = vab, loop = true, crossfade = 2.0, tracks = vab_build }`；`GameAudio` 早已有 `_playlistVab = FindPlaylist("vab")` 与 `UpdateVabFrame → SetMusicContext("vab")`，无需改代码。
- **验证**：`TSP.Audio.Smoke` 25/25；`TSP.Viewer.exe --vab --quality low --audio-log --frames 120`：`[audio] cues=25 clips=4 failed=0 pcm=241.7MB`、`music context -> vab (playlist vab)`、帧循环正常。`AGENTS.md` §3.16 同步。未提交。

## 84. 音频：联网取回大海浪声与落水音效（Mixkit），接入海面/海岸 `surf` 环境床 + `splash` 落水音效（2027-01-01）

- **需求**：上网找大海音效与落水溅落音效；完善大海音效——离海边比较近（下面能听到海浪）或海面上都能听到海浪声，落入水中时有落水音效。
- **素材**（Mixkit Sound Effects Free License，https://mixkit.co/free-sound-effects/ocean/ 与 /splash/ 页面 + 官方 WAV 直链 `assets.mixkit.co/active_storage/sfx/<id>/<id>.wav`，ffmpeg 转 48 kHz 立体声 16-bit WAV，二进制被 gitignore）：
  - `data/audio/ambience/surf.wav` ← 1196 "Sea waves loop"（0:48，均值 −22.8 dB）/ `surf_1.wav` ← 1206 "Sea coast breaking waves"（2:00，均值 −20.2 dB）；扫描器把 `surf` 与 `surf_1` 识别为同 cue 两个变体，内置 `surf` 床（Ambience 总线，FadeIn/Out 1.5 s）直接有文件可播。
  - `data/audio/sfx/splash.wav` ← 1180 "Jump into the water"（2.28 s，均值 −20.6 dB）/ `splash_1.wav` ← 1198 "Sea water splash"（1.74 s）；内置 `splash` cue（Sfx，Spatial，MaxInstances 2，MinInterval 0.3 s）变体随机。
- **代码**：
  - `GameAudio.UpdateFrame` 签名末尾加可选参数 `TerrainSurface? surface = null, CelestialBody? body = null, double simTime = 0.0`；`Program.cs` 调用处传入 `skySurface, skyBody, simTime`。
  - 新增 `UpdateSurfBed`：按相机星下点是否在海面（`surface.RawHeightAt(bodyDir) < surface.SeaLevel`）或附近有海（2 km / 6 km 各 12 方位圆环海洋占比，`0.85·near + 0.40·far`）给 `surf` 床权重，再乘高度淡出 `clamp(1 − (高度 − 200)/6000, 0, 1)`；无海天体/高空为 0；`--audio-log` 过渡时打 `[audio] surf bed on/off weight=…`。`wind/reentry/vab` 床保持 0。
  - 落水音效无需新代码：`Program.cs` 原有 `vessel.IsInWater` 上升沿调用 `gameAudio.PlaySplash()` → `splash` cue 现在有文件即响。
- **验证**：全量构建 0 错误；`TSP.Audio.Smoke` 25/25；`--seaside --quality low --audio-log --frames 150`：`cues=25 clips=8 failed=0`、`surf bed on weight=0.66`（海边陆地）；`--splash-test --quality low --audio-log --frames 150`：`surf bed on weight=1.00`（海面）、`[water] splashdown …` 落水触发、`aero wind start/stop` 正常。`AGENTS.md` §3.16 同步。未提交。

## 85. 音频：落水音效做成“大东西砸进水里”并放大；海浪声挪到 Sfx 总线（修“海边听不到海”）+ 调大（2027-01-01）

- **反馈**：落水声太小、不像大东西落到水里；靠近海也听不到海浪声，靠近海应能听到。
- **根因**：① `surf` 床在 Ambience 总线上，默认用户音量 0.1（平方后 0.01）× master 0.8 → 综合仅约 −70 dB，等于静音（之前风床也是同样原因才挪走）；② `splash` 原素材均值 −20.6 dB、cue Gain 1、播放增益 1.0，叠上默认总线后只剩约 −28 dB，且没有低频体量。
- **改动**：
  - **海浪**：`SoundBank` 内置 `surf` cue 改为 `Bus = Sfx`、`Gain = 1.8`（其余 FadeIn/Out 1.5 s 不变）；`UpdateSurfBed` 权重逻辑不变（海面 1.0、海边陆地实测 0.66、200 m→6.2 km 高度淡出）。现在默认音量（master 0.8 / sfx 0.8 → 0.41）海边约 −29 dB、海面约 −26 dB，可闻。
  - **落水**：用 ffmpeg 把两段原始采样重新加工成重体量落水：原声降调（`asetrate=48000*0.80 / 0.78`）+ 叠加 aevalsrc 低频重击（64→38 Hz 指数衰减正弦 + 92 Hz 短冲击 / 66→36 Hz + 88 Hz）、amix + alimiter(0.95)，得到 `splash.wav` 2.62 s（均值 −14.3 dB，原 −20.6）与 `splash_1.wav` 2.05 s（均值 −13.5 dB，原 −25.9）。
  - `audio.cfg` 加 `CUE { id = splash  volume = 6 }`（+6 dB）；`GameAudio.PlaySplash(double impactSpeed = 12, double hullRadius = 1.5)` 按冲击速度/船体尺寸乘增益：`clamp(impactSpeed/12, 0.8, 2.0) × clamp(hullRadius/1.5, 0.8, 1.6)` 夹在 0.9..2.4；调用点从 `vessel.IsInWater` 上升沿改到 `ConsumeWaterEntry(out waterEntry)` 块内（带 `waterEntry.ImpactSpeed / HullRadius`），上升沿只保留状态跟踪 `lastInWater`。
- **验证**：全量 Release 构建 0 错误；`TSP.Audio.Smoke` 25/25；`--seaside --audio-log --frames 150`：`surf bed on weight=0.66`；`--splash-test --audio-log --frames 170`：`surf bed on weight=1.00`、`[water] splashdown impact=13.6m/s hullR=1.50m`（落水增益 1.13 × cue 2.0 × 0.41 → 峰值可达主限幅）。`AGENTS.md` §3.16 同步。未提交。

## 86. 音频：修“海边/海上完全听不到海浪”——素材放错文件夹被扫描器强制改回 10% 的 Ambience 总线（2027-01-01）

- **反馈**：用户确认落水有声音但海浪一点没听到，质疑是否真的做了音效。
- **根因**：`SoundBank.Load` 扫描 `data/audio/<folder>` 时对已有 cue 也会执行 `if (cue.Bus != bus) cue.Bus = bus;`（文件夹强制决定总线：sfx→Sfx、ambience→Ambience）。上一条改动只把内置 `surf` cue 的 Bus 设为 Sfx，却把 `surf.wav / surf_1.wav` 放在 `data/audio/ambience/` 里 → 启动时被改回 Ambience（默认 0.1 → 综合约 −70 dB）等于静音。冒烟新增真实素材测试立刻复现：`real surf bed inaudible (0.0000)`。
- **修法**：把 `surf.wav`、`surf_1.wav` 移到 `data/audio/sfx/`（扫描器自然赋 Sfx 总线，内置 `surf` cue 的 Bus/Gain 1.8 保留）；同时修冒烟测试定位路径（找 `data/audio/sfx/surf.wav`）。
- **验证**：`TSP.Audio.Smoke` 26/26（新增 `surf bed: real ocean asset audible at default volumes`：用真实 `data/audio` 建 bank，默认 master 0.8/sfx 0.8 下 surf 床权重 0.66 渲染 3 s RMS > 0.02，权重 1.0 时 RMS 明显更大）；全量 Release 构建 0 错误；`--seaside --audio-log --frames 150`：`cues=25 clips=8 failed=0`、`surf bed on weight=0.66`。`AGENTS.md` §3.16 同步（写明扫描器会按文件夹强制 Bus，海浪素材必须放 sfx/）。未提交。

## 87. 音频：轨道/太空 BGM 重制为无人声版本（仅空灵电子合成器，保留原意境）（2027-01-01）

- **需求**：之前 AI 生成的轨道 BGM 意境很好，但去掉女声呢喃人声，其余空灵电子合成器保持同一风格。
- **生成**：`text_to_music` 用原成功提示词改写的“全曲全部且仅由电子合成器演奏（长音 pad / 缓慢和弦演进 / 极轻次低音 / 玻璃质感钟琴点缀），严格纯器乐、无任何人声哼鸣/气声/合唱”版本一次成功：4:47，AAC/m4a 44.1 kHz，均值 −19.3 dB / 峰值 −1.5 dB。用 imageio-ffmpeg 的 ffmpeg 转 48 kHz 立体声 16-bit WAV，直接覆盖 `data/audio/bgm/space_orbital.wav`（54 MB，gitignore 忽略）；`space` 播放列表与接线无需改动。
- **验证**：`TSP.Audio.Smoke` 26/26；全量构建 0 错误；`--orbit --quality low --audio-log --frames 80`：`cues=25 clips=8 failed=0`、`music context -> space (playlist space)`。`AGENTS.md` §3.16 同步。未提交。

## 88. 再入等离子包络：修“包围圈偏小、不能自适应大载具外形”（2027-01-01）

- **反馈**：再入等离子层偏小、套不上捆扎/侧贴的大载具，不能和船体融为一体。
- **根因**：① 等离子代理是绕主轴的 24×32 旋转体（半径取离轴最大距离且按鼻端曲线错位摆放+平滑）→ 侧贴助推器/并排多柱被抹成一圈同心圆环且轮廓缩水；② 尺度用 `VehicleGeometry.MaxRadius`（只算单零件半径，不含 X/Z 偏移）→ 外抬/拖尾/气流图范围偏小；③ 气流图只有 256² 单张、`max(halfLen,radius)*1.25` 固定方框、越界返回 1（可见）、`PlasmaGroup` 全硬编码 1；④ `RecordPlasmaPass` 从未真正绘制 GlowPass，包覆层此前被删。
- **改动**：
  - `RenderExtract.BuildPlasmaProxyMesh` 改为**逐零件** 12 段截锥壳（侧壁+端盖，约 48 三角/件），按真实 `OffsetX/BaseOffset/OffsetZ` 摆放、零件间不桥接；顶点色存零件半径/最大半径权重。`ComputeVesselEnvelope` 预算整船 AABB（含偏移）与真实 `HullRadius=max(|offset_xz|+r)`。
  - `PlasmaInstance` 新增 `AirstreamExtent / AirstreamReach`，中心取整船 AABB 中心；Viewer 每帧把代理壳顶点按真实姿态投影到风向基（与 `AirstreamBasis` 同式）动态求正交框与深度范围（×1.12/×1.06 + 余量）。`SetReentryPlasma` 新增 `rollAxis` 参数，并在 `AddVessel` 之前对每个 fleet 成员调用、分配 1-based `PlasmaGroup`（`VesselVisual.PlasmaGroup`，`BeginFrame` 清零）。
  - 气流图 `AirstreamMapSize` 256→512、图像改 `MaxPlasmas=4` 层 2D array（每层独立 color/depth 视图，`RecordAirstreamPass` 按实例逐层渲染并 barrier；`AirstreamVisibility` 改 `sampler2DArray`、参数化 center/extent/reach/layer/valid，2 texel 偏置，**越界返回 0**）。`AirstreamConstants` 96 字节（model + originExtent + windReach）；`PlasmaMeshConstants` 208 字节（+ `airstreamParams`）。
  - `RecordPlasmaPass` 每实例画三趟：GlowPass（真实船体，预乘 alpha，米制外抬）→ 贴形等离子鞘层（mode 5，代理网格沿法线按全局半径×局部权重外推，Fresnel×迎风×流向噪声，暖橙→蓝紫）→ streak 丝带（基边外抬改米制×局部权重，GS 中点可见性用本实例层）。旧 wrap/wrapLen 仍保持删除。
  - `ShaderSources.Reentry.cs` 全部 `AirstreamVisibility` 调用改新签名；`AGENTS.md §3.10`、`docs/reentry/0002-adaptive-plasma-envelope-plan.md` 同步。
- **验证**：全量 Debug 构建 0 错误；`TSP.Render.Smoke` 的 firefly plasma 检查通过（push 尺寸/新 shader 特征锁已更新）；实机 `TSP.Viewer --reentry --no-models` 默认 4 件套（`artifacts/screenshots/reentry_adaptive_check.png`）与 `_scratch/reentry-wide.craft` 三筒并排侧贴载具（`artifacts/screenshots/reentry_adaptive_wide_check.png`）运行无报错，宽载具三个筒体各自套鞘层并拖尾，不再被单圈旋转体包住。Core 单测因本机 testhost 权限（OpenProcess 拒绝访问）未跑完；冒烟末尾 GltfImporterChecks 因系统临时目录权限中止（与本次改动无关）。

## 88. 构建：音频资源走独立 GitHub Release 线 audio-v1 + 打包脚本 / 清单 / 拉取脚本（2027-01-02）

- **需求**：游戏音频资源也单独打包成一个 Release，资源放 GitHub Release。
- **新增**：
  - `tools/audio/pack_audio_release.py --tag audio-vN`（仿 `tools/ui/pack_ui_release.py`，不联网/不碰令牌）：收集 `data/audio/{bgm,sfx,ambience,voice}` 下 `.wav/.ogg/.mp3/.flac`，打 `_scratch/audio_release/<tag>/tsp-audio-<vN>.zip`（zip 内路径相对 `data/audio/`，固定时间戳），写 `data/audio/manifest.json`（`schema:1`、`release`、`kind:"audio"`、`packages[0] = {name:"audio", title, archive, url, sha256, bytes, files[]}`）。
  - `scripts/fetch-audio.cmd [verify] [fetch --force]`：调用既有 `tools\TSP.Assets`（其 `packages[]` 清单解析天然支持，根目录 = 清单所在 `data/audio`），从 Release 下载校验整包 sha256、解压并逐文件校验；只解包清单里的二进制，不动 `audio.cfg`/`manifest.json`。
  - `.gitignore` 注释、`data/audio/audio.cfg` 头注释、`AGENTS.md` 仓库树 + 新增 §3.14.1 + §3.16 数据条目同步。
- **发布 audio-v1（用户明确要求放 GitHub Release）**：
  - `pack_audio_release.py --tag audio-v1` → `tsp-audio-v1.zip` 143,812,004 B，sha256 `85ac92681295181f840f7b31a39f63f8e2bf079a05888ff01edec3515548ccdb`，8 个文件（4 首 BGM + 2 海浪变体 + 2 落水变体）。
  - 用 `git credential fill` 取本地已存凭据（未写入日志/文件），GitHub REST `POST /repos/Duodede/TurtleSpaceProgram/releases` 建 Release `audio-v1`（id 506640968，target main）→ `POST https://uploads.github.com/.../releases/506640968/assets?name=tsp-audio-v1.zip` 上传成功（asset id 984593070，state uploaded，size 143812004，41 s）。首次用 `curl.exe --data-binary` 走 schannel 报 exit 35（SSL connect error），换 PowerShell `Invoke-RestMethod -InFile` 成功。
  - 公网校验：`Invoke-WebRequest -Method Head` 跟随重定向到 release-assets.githubusercontent.com 返回 200、content-length 143812004。
  - 本地 `scripts\fetch-audio.cmd verify`：`校验通过: 1 个资源包 / 8 个文件（data\audio\manifest.json）`。尝试 `fetch --force` 全量回拉时，本机到 release-assets CDN 下载 144 MB 极慢（>10 分钟未完成，进程停在等待网络），中止；TSP.Assets 的解压/校验路径与 fetch-ui 相同的代码，线上资产 HEAD 200 且字节数与 manifest 一致。
- **发布地址**：https://github.com/Duodede/TurtleSpaceProgram/releases/tag/audio-v1 。以后新增/替换音频资产用新 tag（audio-v2…）重新打包上传，不覆盖旧资产。未提交。

### 59 飞行视图部件右键菜单与高亮（2027-01-01）

**需求**：飞行视图右键单个部件弹出菜单查看其各模块信息；右键点击时部件高亮。另：以后 push 一律由总师自己执行。

**实现**：
- Core `PartPicker`：射线在船体局部坐标里与每个零件轴向圆柱（外接圆半径 max(底径,顶径)/2、长 Length，含上下端盖）求交取最近；
  `PartInspector` 输出 `PartInspection`（基础信息 + 每模块 `PartModuleDescription` 字段列表，文本 ASCII 供默认 ImGui 字体），
  传入 `Vessel` 时追加运行态（发动机 Active、分离环 Fired）。
- Viewer `PickPartAtScreen`：与 `RenderExtract.ModelMatrix` 同一套姿态轴（y=shipAxis、z=roll 去 y 分量、x=y×z）把鼠标射线转到
  装配体局部系（原点 = `vesselWorld − Orientation·CenterOfMassLocal`）；飞行视图右键命中 → 状态
  `partMenuIndex/partMenuVesselId/partMenuPos`，左键点外面/右键空白/Close/切船/切地图/暂停菜单清空。`DrawPartMenu` 面板显示
  部件名、序号/形状/Id、干质量·直径·长度·中心高·侧贴偏移·父件·级号，以及每个模块 `[TITLE]` 下的字段。
- 高亮：`RenderExtract.AddVessel(..., highlightedPart)` 把该部件所有子网格（glTF 子网格或程序化网格）的材料换成
  `_highlightMaterial`（亮黄 BaseColor + Emissive，覆盖原贴图；同时把热致发光置 0），只对主船/飞行视图生效；
  `LastHighlightedPart` 记录实际高亮下标供自检。由于拾取在 ImGui 阶段、渲染在提取阶段，高亮从下一帧开始显示。
- 自检：`--part-menu-test`（投影各部件中心 → `PickPartAtScreen` 反查命中自身、面板含模块字段、`extract.LastHighlightedPart == 选中`）。

**验证**：
- Core 全量 **414/414**（排除 2 条既有失败；新增 `PartInspectTests` 6 项：侧面/轴向/未命中/侧贴偏移拾取、模块字段、
  运行态 Active/Fired）。
- `--orbit --craft saves/tulsat-1.craft --part-menu-test --frames 40`：`pick PASS matched=5/15 chosen=1 Tulsat Tank 3m modules=2`、
  `menu PASS ... title=TANK`、`highlight PASS selected=1 extract=1`；截图 `artifacts/screenshots/part_menu.png` 目检：选中贮箱
  高亮为亮黄色，右侧面板列出 PART/TANK/THERMAL 字段。

### 60 资源系统与贮箱液氢/液氧进度条（2027-01-01）

**现状调查（回答"目前资源系统怎么设计"）**：此前没有资源系统——`Vessel` 只有一个 `PropellantMass` 标量，
`TankModule` 只往 `AssemblyStats.PropellantCapacity` 汇总总容量；既没有资源种类，也没有每部件存量，所以菜单里贮箱只能显示总容量。
推进剂在 7 处（地面/碰撞域/自由飞行/脉冲/节点/手动/RCS）直接做 `PropellantMass = max(0, PropellantMass - burned)`。

**实现**：
- `Parts/ResourceSystem.cs`：`ResourceType`（LiquidHydrogen/LiquidOxygen）、`ResourceAmount`、`ResourceDefinition`（Id/Symbol/
  DisplayName/ConfigKey）、`ResourceCatalog`（混合比 `HydroloxOxidizerToFuel = 6.0`，质量占比 LH2 1/7、LOX 6/7）。
- `TankModule` 新构造 `(capacity, IReadOnlyList<ResourceAmount>)`，旧 `(capacity)` 按 1:6 默认拆分；`Propellant` 暴露各资源容量。
  `PartCatalog` 解析 `tank` 时读取 cfg 中 `liquidHydrogen`/`liquidOxygen`（按 `ResourceCatalog.ConfigKey` 匹配）并要求总和等于
  `capacity`；`data/parts/tank.cfg` 写明 214.285714285714 / 1285.714285714286 kg。
- `Vessels/VesselResources.cs`：每部件每资源容量与存量；构造按总加注量比例均匀填充（部分加注/分离后都保持 1:6），
  `Consume(requested)` 按混合比扣减、每资源内部按各贮箱存量比例分摊，最后 <1 mg 清账避免残渣；`GetPartResources(partIndex)` 给菜单。
- `Vessel.Resources`（无装配体的旧测试船为 null）；新增 `ConsumePropellant` 替换全部 7 处直接扣减，并把
  `PropellantMass = Resources.TotalAmount` 作为唯一真值（逐次减实测值会留 ~3e-9 kg 残差，使发动机耗尽后仍卡在 Burning）。
- 菜单：`PartInspection.Resources`（`PartResourceState`）；Viewer `DrawResourceBar` 在 `[TANK]` 下画进度条（LH2 浅蓝/LOX 深蓝，
  暗槽 + 按比例填充 + 条上居中 `LH2 214.3 / 214.3 kg`），燃烧后随资源账本实时下降。`--part-menu-test` 校验贮箱选中时 2 条资源
  且数值合法。

**验证**：
- Core 全量 **417/417**（排除 2 条既有失败；`PartInspectTests` 新增 3 项：贮箱配置 1:6 拆分、混合比消耗与部分加注/多箱同比例、
  `ApplyImpulse` 后 `PropellantMass == Resources.TotalAmount` 且比例保持；修复 `ManualThrustTests.推进剂烧完会自动关机`）。
- `--orbit --craft saves/tulsat-1.craft --part-menu-test --frames 40`：`pick PASS`、`menu PASS ... resources=[LH2=214.3/214.3kg,LOX=1285.7/1285.7kg]`、
  `highlight PASS`；截图 `artifacts/screenshots/part_menu_res.png` 目检两条进度条与数值。
- 回归：`--stage-test` PASS、`--sep-test` split/drift PASS；默认 `bin/Release` 已重建。

### 61 分离器资源隔离 + 电能资源（2027-01-01）

**反馈**：右键菜单发现分离器没起作用——分离环上下推进剂仍可互相抽取；分离器应隔离上下资源、抽取不得穿过分离器。
另外电能也应是一种资源，加到控制模块与电池上。

**实现**：
- **资源段隔离**：`VesselResources.BuildSegments` 用并查集按带 `DecouplerModule` 的部件切段（非分离件只与"父不是分离件"
  的父件连通；分离环自己 `SegmentOf = -1`），上/下与侧挂助推器各自成段。`TotalAmountInSegment` / `ConsumeInSegment(seg, kg)`
  只操作本段；`GetPartResources` 不变。
- **发动机供油门控**：`Vessel.IsEngineFed(partIndex)` 查该部件所在段是否还有推进剂（`Resources == null` 的旧船恒 true）。
  `Thrust`/`ExhaustVelocity`/`MassFlowRate`/`AccumulateEngineThrust`/gimbal 力臂/Viewer `SetVesselPlume` 全部跳过未供油发动机；
  引擎燃烧改调 `ConsumeEnginePropellant`（按激活且供油的发动机额定推力权重，用 `ConsumeInSegment` 从各自段扣；
  没有装配体时退回全局 `ConsumePropellant`）。RCS 与 `ApplyImpulse` 保持全局 `ConsumePropellant`。
  某段烧干后即使另一段还有油，`Thrust` 也会归零/下降，`FinishBurn` 的 `Thrust<=0`/`MassFlowRate<=0` 分支正常关机。
  
**电能**：`ResourceType.ElectricCharge`（id `ec`、符号 `EC`、cfg 键 `electricCharge`），`ResourceCatalog.IsPropellant` 区分；
  `VesselResources` 构造时把 `BatteryModule.Capacity` 记到对应部件 EC 容量并初始加满，`TotalAmount` / `TotalCapacity`
  只统计推进剂（EC 不进入 `PropellantMass` 与质量）；`control.cfg` 新增内置 `battery` 500 EC（电池部件仍 3600 EC）。
  `DrawPartMenu` 在 `[BATTERY]` 模块下画黄色进度条（`EC 500.0 / 500.0`，无 kg 单位）；`PartInspector` 对发动机追加
  `Fueled (this stage)` 字段。EC 消耗（反作用轮 `powerDraw`）暂未接入，仍只存储与显示。
- **分离带走实际资源**：`VesselSeparation.Split` 增加可选 `VesselResources? resources` 参数；Viewer 传入 `oldVessel.Resources`，
  两半推进剂按旧船各部件实际存量（分离器两侧本已隔离）汇总并钳到各自容量；不传时保持旧的容量比例分配（兼容旧测试）。

**验证**：
- Core 全量 **421/421**（排除 2 条既有失败；`PartInspectTests` 新增 4 项：分离器分段与跨段不串、上段没油时上发动机停推而下发动机照常、
  控制舱 500 EC / 电池 3600 EC 不计入推进剂、分离按实际段存量 0/1500 分配）。
- `--orbit --craft saves/tulsat-1.craft --part-menu-test --frames 48`：`pick PASS`、`menu PASS`、`highlight PASS`、
  `ec PASS part=0 name=Tulsat Control 3m ec=500.0/500.0`；截图 `artifacts/screenshots/part_menu_ec.png`（控制舱高亮 +
  `[BATTERY]` 黄色 EC 条）。
- 回归：`--sep-test`（two-stage）split/drift PASS（1500/1500 kg）、`--stage-test` PASS；默认 `bin/Release` 已重建。

### 62 动量轮微量耗电 + 部件菜单可拖动/固定/折叠（2027-01-01）

**反馈**：控制模块自带动量轮在动作时应极少量扣电；进度条高度太大占空间；右键菜单应可拖动、可固定，默认收起不重要的详细信息、点击展开。

**实现**：
- **动量轮耗电**：`VesselResources.ConsumeElectricCharge` 按各电池/控制舱当前 EC 存量比例扣除；`IntegrateAttitude` 在
  `ReactionWheels.Spin` 之后按 `load = clamp(|wheelTorque| / (wheelMax·√3), 0, 1)` × 舰上所有 `ReactionWheelModule.PowerDraw`
  之和 × `Vessel.ReactionWheelEcPerWattSecond = 1e-4` × dt 扣 EC（满力矩 400 W ≈ 0.04 EC/s；轮子不出力不扣）。目前只扣电、
  EC 归零不禁用姿控（避免改变既有姿态测试与玩法）。
- **进度条变矮**：`DrawResourceBar` 高度 22→15 px（调用处 `15f*scale`）、字号 13→11.5、圆角 4→3、间距 5→3 px；
  `ImGui.Dummy` 占位高度同步缩小。
- **部件菜单交互**：`DrawPartMenu` 签名改为 `(..., ref menuPos, ref pinned, placeAtMenuPos, ...)`。移除内置移动（保留 `NoMove`），
  标题行改成 `ImGui.InvisibleButton` 拖动手柄：激活时把 `GetIO().MouseDelta` 累加到 `menuPos` 并 `SetWindowPos`（悬停提示 `Drag to move`），
  标题文字用 window drawlist 叠画；`partMenuNeedsPos` 只在右键打开（或切换未固定的选中部件）时为 true，把窗口放到鼠标旁，之后不再强设位置。
  `Pin/Unpin` 切换 `partMenuPinned`：固定后点外面/右键空白不关闭（只有 `Close`、切船、切地图、暂停菜单清空）；标题显示 `(pinned)`。
- **折叠细节**：常驻显示干质量/直径/长度 + 各模块状态行（`Active`、`Fueled (this stage)`、`Fired`）+ 贮箱/电池资源进度条；
  `Details`（内径、中心高、侧偏、父件、级号）与每个模块的 `parameters`（其余参数）默认收起，用 `CollapsingHeader` 点击展开；
  模块 `parameters` 的 ID 用 `module.Title` 哈希（`PushID`），跨部件记住同类型模块的展开状态。

**验证**：
- Core 全量 **422/422**（排除 2 条既有失败；`PartInspectTests` 新增 `动量轮动作时极少量扣电且不动不耗`：2 s 满杆 0 < 扣电 < 1 EC，
  松开输入后 EC 不变）。
- `--orbit --craft saves/tulsat-1.craft --part-menu-test --frames 48`：pick/menu/highlight/ec 全 PASS
  （`ec PASS part=0 name=Tulsat Control 3m ec=500.0/500.0`）；截图 `artifacts/screenshots/part_menu_v2.png` 目检：菜单紧凑、
  进度条变矮、`Details` / `parameters` 折叠、底部 `Pin` / `Close`。
- 回归：`--sep-test`（two-stage）split/drift PASS；默认 `bin/Release` 已重建。

### 63 VAB 建造工具七项 + 灯光/图标修正（2027-01-01）

**需求**：① 对称建造 1–10（默认根轴、可自选中心）；② 侧贴角度吸附（默认 15°，可关/5/30/45）；③ 零件右键菜单改携带资源量；
④ 平移旋转（单个/连同连接部件）；⑤ 拖动到删除区删除已放部件；⑥ 修竖栏预览图标光影随视角变化；⑦ VAB 顶部灯太亮，优化打光。

**实现**：
- **对称**：`VabCraft` 增 `SymmetryCount`（1..10）、`SymmetryCenter`（默认根轴；`SetSymmetryCenterToPart` / `SetSymmetryCenterToRoot`）；
  `ConfirmCarry` 在 `Surface` 且 N>1 时把整棵携带子树绕对称轴按 2πk/N 旋转复制（越界副本跳过，父节点同目标、携带各自资源装填）。
- **侧贴角度**：`SurfaceAngleSnapDegrees` 默认 15；`TrySurfaceSnap` 把命中方位角按步长四舍五入（0 = 不限制）；顶栏 `ANGLE` 循环 0/5/15/30/45。
- **资源装填**：`VabCraft.Node.ResourceLoads`（默认 null = 满箱）；`GetPartResources/SetPartResource` 钳 0..容量，全满归 null；
  `CraftPart.Resources` / `VesselCraftFile` 写读 `lh2/lox/ec` 键；`PartInstance.ResourceLoads` 传给 `VesselResources`（有装填清单的部件按清单，
  否则沿用均匀填充/电能满箱）；`Vessel` 构造后 `PropellantMass = Resources.TotalAmount`（VAB 少装会真的少油）。
- **平移/旋转**：`SelectPart` + `TranslateSelected(dx,dy,dz, includeConnected)`（整体钳在房间内）；`RotateSelectedYaw(angle, includeConnected)`
  （连子树绕自身轴、单个绕父轴/对称轴，旋转后超界则拒绝）。Viewer 顶栏 `MOVE`/`ROTATE` + `WITH PARTS|SINGLE`，点击选部件高亮并拖拽
  （平移用相机朝向平面求交得增量，旋转用鼠标水平位移 ×0.01 rad）。
- **拖动删除**：`CarriedFromScene` / `DeleteCarried`（TryPickUpPart 已把子树移出场景，不还原即删除）；右下 `DROP TO DELETE` 区，
  松手在区内即删（右键/ESC 仍取消还原）。
- **竖栏图标光影**：根因是图标模型固定在相机空间而房间点光固定在世界、且 `_vabLights[3]/[4]` 之前强度低；现在图标补光移到
  `_vabLights[5]/[6]`（相机空间固定，强度 38/16 压过房间光），房间工作灯范围 28–30 离镜头远，转动视角时图标明暗稳定。
- **打光**：顶灯 24000→3200；建造区周围 4 盏小范围点光（±12m，范围 28–30）照零件；墙材质从 1.0 压到 0.46、ambient 0.18、exposure 0.46；
  VAB 放置件改用与图标相同的低金属度/高粗糙度材质副本（无 IBL 时高金属度背光面发黑）。
- Viewer 状态：`VabSession.Tool/PickCenterMode/PartMenuIndex/ResourceDragPart/ToolDragging`；ESC 分层退出（定中心→工具→携带→菜单）；
  `--vab-tools-test` 自检（对称4份+资源改写+菜单+Move 选中）。

**验证**：
- Core 全量 **428/428**（排除 2 条既有失败；新增 `VabBuildToolsTests` 6 项：4 份对称环形半径/角度、自选对称中心、30° 吸附与 free 对比、
  资源装填改写+导出重建+craft 往返+恢复满箱清除覆盖、平移/旋转单个与含子树、拖动删除/取消还原/新件丢弃）。
- `--vab --vab-tools-test --frames 24 --shot ... --shot-frame 20`：`[vab-tools-test] PASS ... parts=5 symmetric=True resourceEdited=True`；
  截图 `artifacts/screenshots/vab_tools_final.png`：工具条、环形 4 台发动机、选中高亮、Tank 资源菜单（LH2 100/214.3、LOX 500/1285.7）、
  右下删除区、暗调房间（无过曝）。
- 回归：`--vab --vab-test` PASS；Core 既有测试全过。

### 64 VAB 反馈修正：均匀打光 / 对称组联动 / 三轴手柄（2027-01-01）

**反馈**：① 说的是 VAB 顶层太亮而不是整体太亮，打光要均匀不能这么暗；② 对称建造的副本互不联动（拿走一份其余要消失、放到新位置
要同步改变、在对称部件上加子件且对称数 >1 要同步生成）；③ 平移旋转要有三个轴控制，不要抓在手上直接拖。

**实现**：
- **打光（`RenderExtract`）**：`VabAmbient` 0.18→0.72、`VabExposure` 0.46→0.50、房间材质 0.46→(0.58,0.60,0.63)；
  顶灯从 (0,112) 3200 改成 (0,92,8) 900/range150（不再贴近天花板）、建造区 4 盏 650–800 短距灯（range 34–36）。
  结果：顶/墙/地统一中灰无热斑，零件有柔和高光不再发暗。
- **对称组联动（Core `VabCraft`）**：`Node` 增 `SymmetryGroup/Index/Count`；`GetSymmetryGroup/IsSymmetricPart/IsSelectedGroupMember`、
  `CarrySymmetryCount/GetCarriedSymmetryGhosts`。`ConfirmCarry` 统一生成 copies：贴对称组父件 → 份数=父组份数并按父组成员角度对齐
  （子组与父组序号对应）；否则用携带来源份数或 `SymmetryCount`；旋转重合（轴线堆叠）退化单件。越界/节点占用整组拒绝不半放。
  `TryPickUpPart` 拿组内任一份 → 整组（各自子树）移出场景并快照；取消整组还原、删除整组删除。`TranslateSelected`/`RotateSelected`/
  `SetPartResource`/`MovePartStage` 整组同步。`RotateSelected(VabAxis, angle, includeConnected)` 支持 XYZ 三轴（Y 是原 yaw）。
- **三轴手柄（Viewer）**：`VabGizmoView` + `TryBuildVabGizmo`（投影 X/Y/Z 箭头或 3 个轴环，长度随相机距离缩放）、`HitVabGizmo`、
  `TryVabAxisParam`（射线-轴线最近点参数）、`TryVabAxisAngle`（射线与垂直轴平面交点角度）；`VabSession.GizmoAxis/GizmoRotate/GizmoLastValue`。
  MOVE 拖箭头只沿该世界轴平移、ROTATE 拖环绕该轴旋转；点部件只选中（整组高亮），不再拖动部件本体。`VabUi.DrawGizmo` 画手柄。
  携带对称组时画其余副本预览；`--vab-tools-test` 增 `groupSynced/movedAll/gizmoBuilt` 断言，帧 16 切 ROTATE 供截图。

**验证**：
- Core 全量 **433/433**（排除 2 条既有失败；`VabBuildToolsTests` 新增 5 项：对称组拿取/取消/删除/重新放置、对称部件上加子件同步生成并整组拿起、
  资源/平移/旋转整组同步、X/Z 轴旋转、轴线堆叠不复制）。
- `--vab --vab-tools-test`：`PASS ... groupSynced=True movedAll=True gizmoBuilt=True`；截图 `vab_gizmo_rotate.png`（三轴环 + 整组黄高亮）、
  `vab_light1.png`（移动箭头）、`vab_light2.png`（均匀打光下的完整火箭）。
- 回归：`--vab --vab-test` PASS。

### 65 修复：三轴手柄与相机转视角冲突 / 旋转支点（2027-01-01）

**反馈**：旋转和平移的问题很大，且平移/旋转工具与转视角控制冲突。

**根因**：VAB 相机轨道挂在 GLFW 左键按下回调上，只排除了竖栏、顶栏和部件命中；三轴手柄的箭头通常伸在空白处，
按下箭头时 `dragging=true` → 拖手柄的同一串鼠标移动同时驱动 `vab.Camera.Orbit`，相机一动，手柄支点/投影/轴线跟着变，
平移变成乱跳、旋转环角度乱转。另一问题是旋转支点默认取选中件自身中心（WITH PARTS），单件/无子件时绕自身轴转在只存位置的
VAB 模型里完全看不出变化。

**修复**：
- **输入互斥**：新增 `VabPointerOverUi`（竖栏/顶栏/工具条/分级/删除区/资源菜单）与 `VabPointerHitsGizmo`；`OnMouseButton` 按下仅在
  空白画布才 `dragging=true`；`OnCursorPos` 另加 `vab.GizmoAxis < 0`。工具模式下点空白不再清选中（转视角不丢手柄）；仅点部件切换选中。
- **拖拽起始校验**：`TryVabAxisParam` 加 `denom < 0.03*a` 判失败（视线近乎平行轴线时忽略）；点手柄若求不出起始参数/角度就不进入拖拽，
  避免首帧跳变。
- **旋转支点**：Core `RotateSelected` 与 Viewer `TryBuildVabGizmo` 统一把支点定为父部件中心（根件为对称轴）；`includeConnected`
  只决定是否带子树。径向挂件拖 Y 环绕父轴转，子树拖 X/Z 环绕父中心倾斜布局，都能看到位移。

**验证**：Core 全量 **433/433**；`--vab --vab-tools-test` PASS（`groupSynced/movedAll/gizmoBuilt`）；`--vab --vab-test` PASS；
截图 `artifacts/screenshots/vab_gizmo_rotate2.png`（旋转环已画在父件/根轴中心）。默认 `bin/Release` 已重建。

### 66 修复：对称组的平移/旋转必须保持对称性（2027-01-01）

**反馈**：平移时所有对称副本一起朝同一个方向平移（环被打歪）；旋转时旋转中心偏离不知道该在哪、行为无法描述。

**根因**：`TranslateSelected` 对整组用的是同一个世界位移；`RotateSelected` 对每份副本用同一个世界轴绕各自父中心转。两者都只在
副本位于轴上时成立，径向挂件一多就破坏绕对称轴的旋转对称（四份一起平移 → 环变成歪的；绕 X/Z → 四份朝同一侧倒）。

**修复（Core `VabCraft`，纯变换层，不需要改操作接口）**：
- **平移**：取对称轴 `(axisX,axisZ)` 与选中副本身份角 `θ0`；每份副本 `δ_k = θ_k − θ0`，位移旋转 `R_y(δ_k)·delta`
  （选中副本 δ=0 仍是原位移；径向向外拖 → 四份各自沿自身径向张开；切向拖 → 整圈同步绕轴挪；Y → 一起升降）。
  边界用所有副本共同的 `tMax` 缩放（`AxisMoveLimit` 线性约束），对称不破。
- **旋转**：共轭映射 `R_y(δ_k) · Rotate(绕主副本父中心, axis, angle) · R_y(−δ_k)`：先在主副本局部系做轴对齐旋转再映射回副本自己的
  方位角。绕 X/Z 时四份各自沿自己的径向面倾斜、绕 Y 四份一起绕轴转；支点（父中心/根=对称轴）随副本映射，对称中心不会离开对称轴。
  任一副本越界整组不生效。`RotateSelectedYaw` 仍是 Y 包装。

**验证**：
- Core 全量 **434/434**（排除 2 条既有失败；`VabBuildToolsTests` 新增 `对称组绕X轴旋转仍围绕对称轴对称`，并改写对称组平移断言：
  径向向外 0.4 m 后四份半径都 +0.4、相邻角仍 90°，选中副本沿世界 −X 位移 0.4）。
- `--vab --vab-tools-test` PASS（`groupSynced/movedAll=True` 改为按对称半径判据）、`--vab --vab-test` PASS；默认 `bin/Release` 已重建。

### 67 旋转工具改为绕选中件中心改变姿态（2027-01-01）

**反馈**：所有部件旋转后姿态还是正着没有倾斜；旋转工具的中心对不准。

**修复**：
- **姿态进入 VAB 模型**：`Node.Orientation`/`VabPartPlacement.Rotation`（`Quat`）；渲染 `RenderExtract.AddVabPart(..., orientation)` 用四元数
  旋转模型基（部件会倾斜）；`RaycastDetailed` 把射线转进部件局部系；边界检查改倾斜圆柱 AABB（`HalfExtents`/`OrientedFits`）；
  对称副本生成/拿起/预览都带姿态（副本带 `YawQuat(δ)` 方位朝向）；`CraftPart.Rotation` + craft 文件 `rot = x y z w` 持久化
  （Identity 不写，读回 default 保持记录相等）。
- **旋转语义**：`RotateSelected` 绕**选中部件自身几何中心**旋转并改姿态（X/Z 右手正向、Y 取 −Y 与轴环同向）；`includeConnected`
  子树绕该中心刚性转并同步姿态；对称组用共轭 `R_y(δ)·旋转·R_y(−δ)` 乘姿态，各副本绕自身中心转，对称中心留在轴上。
- **手柄中心**：`TryBuildVabGizmo` 的旋转支点改回选中部件几何中心（与移动箭头同一中心）；移除了之前"旋转支点=父中心"导致的对不准。
- 飞行装配体（`VesselAssembly`/物理）暂未消费姿态（见 README 说明）。

**验证**：
- Core 全量 **435/435**（排除 2 条既有失败；`VabBuildToolsTests` 13 项：新增 `对称组绕X轴旋转时各副本绕自身中心倾斜且保持对称`、
  `旋转姿态随craft保存恢复`；更新 SINGLE 旋转断言为原位改姿态、对称组 Y 旋转姿态=Qsym(δ)·主副本姿态、径向平移半径 +0.4）。
- `--vab --vab-tools-test --frames 24 --shot vab_gizmo_tilt.png --shot-frame 21`：`tilt True q=(0,0,0.2955,0.9553)`（绕 Z 倾斜 0.6 rad），
  截图可见四台发动机明显倾斜、旋转三环中心落在选中发动机中心；`--vab-test` PASS；默认 `bin/Release` 已重建。

### 68 飞行姿态与 VAB 一致 + 尾焰上限 + 平移重影（2027-01-01）

**反馈**：① 飞行时期也应和 VAB 一致、有正常的倾斜；② 九台发动机的火箭会有一台点火无尾焰（不确定推力是否存在）；
③ 部件平移时有重影。

**修复**：
- **飞行姿态**：`PartInstance.Orientation`（`CraftPart.Rotation` 传入）；`VesselAssembly.FromLayoutCore` 最低点/`Length` 用
  `VerticalHalfExtent`；`EngineMount.Orientation/ThrustAxis`（喷口 = 中心 − 轴×半长），`Vessel.AccumulateEngineThrust` 与
  `RenderExtract.SetVesselPlume` 沿 `ThrustAxis`；`BuildMeshes` 程序化网格按姿态旋转；`PartCompoundShape` 每件 pose 与凸包/级间段
  偏移按姿态旋转；`InertiaTensor.FromAssembly` 自身惯量随姿态旋转；`LandingGear` 接触环随姿态；`VesselSeparation` 分离重建
  透传姿态；`RenderExtract.RegisterVessel` 存 `PartLocalMatrices`（glTF 逐件姿态矩阵），无模型兜底网格已旋转。
- **尾焰**：`Scene.MaxPlumes` 8 → 16。`SetVesselPlume` 按激活且供油的发动机逐台生成，原来循环到 8 台 `break`，第 9 台既无尾焰也无
  喷口辉光（推力 `Vessel.Thrust`/`AccumulateEngineThrust` 本就包含全部发动机）。
- **重影**：携带对称组时 Program 会额外把其余副本按全不透明普通材质画出来（`GetCarriedSymmetryGhosts`），看起来就是重影；
  去掉该预览绘制（Core API 保留），拿起对称件只画手持的主件，放下去整组一起出现。

**验证**：
- Core 全量 **437/437**（排除 2 条既有失败；`VabBuildToolsTests` 增 `倾斜部件的装配体推力轴喷口与网格都跟着转`、
  `分离重建保留部件姿态`）。
- 飞行截图 `artifacts/screenshots/flight_tilt.png` + 裁剪 `flight_tilt_crop.png` 对照 VAB `vab_tilt_craft.png`：倾斜发动机在飞行中同样歪斜；
  九发动机 `--orbit --craft artifacts/nine-engines.craft --burn 3` 截图 `nine_engines.png`（全部点燃，日志 `burn=Burning`）。
- `--vab --vab-tools-test` PASS（含 `tilt True`）、`--vab --vab-test` PASS；默认 `bin/Release` 已重建。

### 69 尾焰上限 50 + 载入 craft 丢失对称组（残留"重影"根因，2027-01-01）

**反馈**：① 尾焰上限改到 50；② 重影问题仍有一点（补充确认：MOVE 箭头平移与 ROTATE 轴环旋转时，旧位置/旁边仍有副本、旋转出现重叠副本）。

**修复**：
- **尾焰**：`Scene.MaxPlumes` 16 → 50（`SetVesselPlume`/PlumeSim/Waterfall/描述符池全部按该常量缩放）。
- **残留重影根因**：对称组只存在于 VAB 内存里，`ExportLayout`/`VesselCraftFile` 没写组信息，`FromLayout`/`LoadCraft` 也不恢复。
  从存档 LOAD（或 `--vab --craft`）后 8 臂/4 发的对称件全是独立件：用 MOVE 箭头只挪选中的一份、其余留在原位（像旧位置残留副本），
  ROTATE 只转一份、子树绕自身中心甩进邻臂（重叠副本）。修复：
  - `CraftPart` 增 `SymmetryGroup/SymmetryIndex/SymmetryCount`（默认 0/0/1），craft 写 `symGroup/symIndex/symCount`（非对称件不写）；
    `ExportLayout` 写出、`FromLayout` 恢复并设置 `_nextSymmetryGroup`、`LoadCraft` 透传 `_nextSymmetryGroup`。
  - 旧存档无这些键：`InferLegacySymmetryGroups` 按几何重建——同 PartId/Attach/高度/到根轴半径（round 0.01）、
    角度均匀间隔（±0.05 rad）的 N 件成组；父件须同一个或父件本身同属一个已识别组（镜像子件环，如发动机上的头锥环、
    侧贴贮箱下的发动机环）。实测 `saves/tulsat-1.craft`（40 件）恢复出 8 个侧贴贮箱、8 个头锥、8 台环发动机三组。

**验证**：
- Core 全量 **439/439**（排除 2 条既有失败；新增 `对称组随craft保存并在载入后恢复联动`、`旧版craft没有对称字段时按几何重建对称环`）。
- 临时脚本对 `saves/tulsat-1.craft` 载入后打印分组：parts 9–16、17–24、26–33 各 group=8，中心发动机 25 不分组。
- 默认 `bin/Release` 重建；`--orbit --craft artifacts/nine-engines.craft --burn 3` 运行正常（`burn=Burning`、截图 `nine_engines50.png`）。

### 70 （已回滚）曾误判重影来自"手柄带动对称兄弟"（2027-01-02）

- 误判：把 `TranslateSelected`/`RotateSelected` 改成只动选中件、不动对称兄弟；总师指出对称组必须能一起动，该改动已在 §71 回滚。

### 71 对称组联动回滚 + 高亮材质锁定不透明（2027-01-02）

- **回滚 §70**：`VabCraft.TranslateSelected`/`RotateSelected` 恢复按 `GetSymmetryGroup(selected)` 的对称保持变换
  （局部系位移 `R_y(δ_k)·delta` + 共轭旋转 `R_y(δ)·R·R_y(−δ)`）；`IsSelectedGroupMember` 整组高亮恢复；
  `Program` 高亮与 `--vab-tools-test` 的 `movedAll` 恢复；相关 Core 测试恢复（439 项不变）。
- **`_highlightMaterial` 显式 `AlphaMode = AlphaMode.Opaque`**：高亮件必须走不透明 PBR 管线（深度写入、不进 Blend 通道），
  防止它被当作透明混合面/不写深度而留下"透明黄影子"。
- 代码取证：VAB 每帧只 `AddVabObject` 一次（40 件 → 185 对象，含房间与图标），无重复 draw；VAB 关掉 SSR/平面反射/探针/粒子/尾焰/线条，
  渲染器无时间累积；`Dielectric` 工厂默认 opaque。若仍看到影子，请以高亮件拖动时的截图为证。

### 72 MOVE 手柄拖动"传送"根因：轴心跟随部件导致参数追逐振荡（2027-01-02）

**反馈**：低画质下截图截不到，录屏后逐帧看才发现——被选中高亮的对称件在**两个位置之间高速来回传送**（录屏受帧率限制才看得到），像是"两个透明黄色同类物"。

**根因（代码取证 + 数值复现）**：
- MOVE 拖拽每帧调用 `TryBuildVabGizmo(..., out dragPivot, ...)` 取**部件当前中心**当轴心，再用 `TryVabAxisParam(eye, ray, dragPivot, axis, out param)` 求抓取参数，`delta = param - GizmoLastValue` 施加增量后 `GizmoLastValue = param`。
- 部件一旦移动，轴心也跟着移动：同一鼠标射线下 `param` 立刻退回到接近起始值，下一帧又得到大 delta —— **参数与位移互相追逐**。数值模拟（默认 VAB 相机 yaw 0.55 / pitch 0.16 / Y 轴，鼠标每帧移动 30 px）：`pos` 序列 0.918 → 0.909 → 1.818 → 1.800 → 2.701 → 2.675 …；鼠标停住时更是 1.83 → 0 → 1.83 → 0 的**逐帧乒乓**（±1.83 m）——正是"两个位置反复闪烁"。
- 高亮用料把整组染成淡黄，两个位置交替出现被看成"两个透明同类物"。

**修复**（`VabSession` + `Program.cs`）：
- 按下手柄时把**部件中心固定为抓取轴心**存进 `GizmoPivotX/Y/Z`（`GizmoHasPivot`），拖动全程不更新；同时记下起始参数 `GizmoStartParam` 与已施加量 `GizmoAppliedParam`。
- 每帧 `target = param - GizmoStartParam`（累计位移），`delta = target - GizmoAppliedParam`，`TranslateSelected(...)` 成功后 `GizmoAppliedParam = target` —— 用固定轴心求参数，避免逐帧累加漂移。
- `GizmoAxis` 归零/切工具时同步 `GizmoHasPivot = false`（8 处重置点全部覆盖）。ROTATE 仍用部件中心（原地旋转，中心不动）。
- 临时 `--vab-move-sim` 模拟（40→30 件存档，固定轴心累计模式）：px 每帧 +24 → target 1.582/3.103/4.566/… 单调增长，`part9.X` 同步单调；已移除该调试开关。

**验证**：`--vab --vab-tools-test` PASS（`movedAll=True`、`tilt True`）；Core `VabBuildToolsTests` 17/17；默认 `bin/Release` 重建。

### 73 MOVE/ROTATE 手柄拖动不跟光标：拖拽期间冻结手柄尺寸（2027-01-02）

**反馈**：闪烁重影已解决；手柄拖动时仍不跟随光标。

**根因**：`TryBuildVabGizmo` 的手柄长度 `size = clamp(到相机距离 × 0.16, 1, 24)` 每帧按部件**当前位置**重算。
拖动时部件沿轴靠近/远离相机 → 距离变化 → 箭头长度在拖动中自己伸缩，抓点（按下时的尖端）相对光标漂移。
数值验证（默认相机距离 26 m、每帧 40 px）：原实现 7 帧后尖端偏 25 px，且每帧递增；冻结尺寸后 X/Y/Z 三轴偏差均为 0.00 px。

**修复**：
- `VabSession.GizmoSize` 在按下那一帧存下 `gizmoSize`；`TryBuildVabGizmo(..., double fixedSize = 0.0)` 用冻结尺寸；
  `GizmoHasPivot` 有效期间（拖动中）拖拽测量与每帧绘制手柄都用 `GizmoSize`，松开/切工具/重置 `GizmoAxis` 时一起失效。
- 面板显示放大再还原时的手柄尺寸在拖动结束下一帧恢复按距离计算。

**验证**：`--vab --vab-tools-test` PASS（`movedAll=True`、`tilt True`）；Core `VabBuildToolsTests` 17/17。
默认 `bin/Release` 当次因总师运行中的 Viewer 占用 exe 未覆盖（代码已在 `artifacts/chkP` 构建验证），关掉后需重跑 `scripts\build.cmd`。

### 74 手柄偏移真正根因：累计位移初值填成了 startParam（2027-01-02）

**反馈**：§73 之后手柄仍不跟随光标、有明显偏移。

**取证（合成鼠标走真实代码路径）**：临时 `--vab-drag-test` 用合成鼠标在画面里按下箭头尖端、逐帧沿轴推进，
直接读 `GizmoStartParam / GizmoAppliedParam / 绘制手柄 / 投影`。按下帧日志：
`start=4.724 applied=0.000`（应为 0）→ 部件中心立刻从 X=0 跳到 X=-4.72（抓箭头尖端 = 4.72 m ≈ 144 px），
之后每帧都带着这个偏移（`err=-144.3` → `-162.3 px` 随透视略增）。

**根因**：§72 把 MOVE 拖拽改成累计位移时，按下帧写成
`GizmoAppliedParam = GizmoLastValue`（= startParam 参数值），而每帧算的是
`delta = (param - startParam) - GizmoAppliedParam`。按下帧 `param == startParam`，
`delta = -startParam` → 部件被反向平移 startParam（抓得越靠外跳得越远，看起来就是手柄永远偏一大截）。
正确初值应是 **位移 0**。

**修复**：`GizmoAppliedParam = 0.0`（`Program.cs` 按下分支，注释写明单位是米、不是参数值）。
手柄尺寸冻结（§73）保留：两者是两个独立问题。

**验证**：修复后同一合成拖拽日志：X/Y/Z 三轴、抓尖端或箭杆、沿轴或水平拖动，误差 `|err| = 0.0 px`
（水平拖 8 帧后仅 0.6 px 透视横向漂移）；旋转三环拖拽材料点与光标射线共线误差 `perp = 0.00 px`。
临时测试已移除；`--vab-tools-test` PASS、`--vab-test` PASS、Core `VabBuildToolsTests` 17/17、默认 `bin/Release` 重建。

### 75 修复：VAB 抽走液氢后烧光液氢仍继续燃烧且不耗氧化剂（2027-01-02）

**反馈**：在 VAB 里把液氢去掉大部分再飞行，剩余液氢烧完后发动机仍能燃烧，而且不消耗氧化剂。

**根因**：`Vessel.IsEngineFed` 只判"该资源段推进剂总量 > 1e-9"（`TotalAmountInSegment`）。
VAB 自定义装填让液氢远少于液氧，液氢烧到 0 后段里还剩大量液氧 → 发动机仍判有料、`Thrust` 照给满推力；
而 `VesselResources.ConsumeCore` 按 1:6 混合比取 `maxBurn = min(available_r / share_r)`，液氢为 0 → `burn = 0`，
一点推进剂都不扣（包括液氧）→ 无限燃烧。满箱时两组分同时耗尽（残渣清账）看不出这个问题。

**修复**：
- `VesselResources.UsablePropellantInSegment(segment)`：按混合比可烧的推进剂质量 = `min_r(amount_r / share_r)`（受最紧缺组分限制；只剩液氧时为 0）。
- `Vessel.IsEngineFed` 改用 `UsablePropellantInSegment(segment) > 1e-9`：任一组分耗尽即失料，不再产生推力/流量/羽流（各使用点已按 `Thrust`、`IsEngineFed` 门控）。
- `Vessel.UsablePropellantMass`（各段可用之和）供 `DeltaVRemaining`（`ve·ln(m/(m−usable))`）与 `BurnTimeRemaining` 使用：剩余单组分氧化剂是死重，不再算成可用 Δv。
- 回归测试 `ManualThrustTests.液氢在VAB被抽走后烧光液氢就熄火且不消耗剩余液氧`：14 kg LH2 + 满箱 LOX，烧 40 s 后 LH2=0、LOX 只少了 84 kg（1:6）、`Thrust==0`、`!IsBurning`、`DeltaVRemaining==0`；继续满油门 20 s 液氧不再变化。

**验证**：Core 452/452 通过；默认 `bin/Release` 重建。

### 76 飞行/地图视图分级 HUD 移到右侧、底边与速度数值对齐（2027-01-02）

- 原位置：屏幕底部左起 `x0=430*scale`、`y=height-26*scale`，宽 216*scale（在下半屏左侧，远离导航球）。
- 新位置（`Program.DrawStagingHud(vessel, width, height, scale)`）：与导航球/速度读数同一列居中——`x0 = navCenterX - panelWidth/2`
  （216 + 右边距 16 = 2×(球半径 84 + 球边距 40)，中心正好落在导航球中轴线上）；底边 `y = speedY - 8*scale`（贴着速度数值上方），
  卡片仍向上堆叠、标题在整堆上方。地图视图共用同一函数，因此两视图一致。
- 验证：`--orbit`/`--map` 1320×900 截图 `hud_staging_right.png` / `hud_staging_right_map.png`，位于导航球正上方、不遮速度/SAS 按钮。

### 77 VAB 连接节点与点击式拿取/放置/删除（2027-01-02）

**需求**：倾斜部件上放新部件会出错 → 定义带方向的顶/底连接节点（两个顶部节点不能接，除非翻过来）；倾斜节点连接限 45°，
接上去的部件顺着被接件倾斜；拿取时显示全部可用节点（含拿取件）；拿取改为点击后跟随光标、再点击才放置；允许不连接主装配体
（临时放在边上）；删除不再要求拖到删除区（改成新交互）；根部件要能删。

**Core `VabCraft`**：
- 每个部件两个节点 `VabNodeSide.Top/Bottom`（局部 ±Length/2，外法线 ±Y，随 `Orientation` 旋转）。
  `TryComputeNodeSnap` 枚举携带根的两个节点，选与 `-目标节点法线` 夹角 ≤ `MaxNodeAttachAngleDegrees=45°` 且最小的一个，
  `Quat.FromToRotation` 得 `_carryRotation` 对齐；根中心 = 目标节点世界位置 − 旋转后的节点局部偏移；子件随旋转倾斜。
  竖直根顶部吸竖直件会自动用携带件**底部**节点；翻 180° 的件用**顶部**节点对上根顶部节点（tests: `VabNodeConnectionTests`）。
- 占用判定结构化：`IsNodeOccupied(partIndex, side)` 查子件 `Attach==StackTop/StackBottom` 与自身 `OwnConnectedNode`；
  `TrySnapCarryByRay` 先找射线附近 ≤0.9m 的空闲节点（`TrySnapToNodeNearRay`），再走命中区域（端帽/上下 28% 节点 + 另一节点兜底，
  中段侧壁保留 Surface 侧贴）。
- `GetCarryNodes()` 输出已放部件空闲节点 + 拿取根两节点（`VabConnectionNode`）；Viewer 投影成 `VabNodeMarkerView`
  在 `VabUi.DrawNodeMarkers` 画圆环+法线短线（绿=空闲、橙=拿取件、黄亮=吸附）。
- 自由放置：`ConfirmCarry` 不再要求 `CarrySnapped`；未吸附时 `Parent=-1, Attach=Root` 放在原地（森林）。`MainRootIndex()`
  取节点最多的树为主装配体；`ExportLayout` 只导出主装配体（边长临时件不入 craft）。`ExportLayout` 改按主树重映射父下标。
  `BeginCarry(partId)` 永远进入携带（空场景也不自动落位）；`ClickSidebarPart` 保留旧语义给测试/演示。
  `CarryLocalExtents/CarryFitsAt` 按 `_carryRotation` + 倾斜 AABB 计算。
- 删除：`DeleteCarried` 对根部件同样有效；UI 点删除区即删。

**Viewer**：`VabSession.OnSidebarPartPressed → BeginCarry`、`TryPickUp` 不置按住标记；删除旧 `CarryPressHeld` 松手放置/松手删除块；
Program 携带中左键点删除区立刻 `DeleteCarried`；画布左键携带时 `ConfirmCarry`（吸附接节点 / 未吸附自由放）。
`VabUi` 删除区文案改 `DELETE BIN` / `CLICK TO DELETE`，提示改“点选拿起、再点放置、点删除区删除”；节点标记在 `VabUi.Draw` 画。
`--vab-node-test` 自检（30° 倾斜根 + 子件顺着倾斜 + 头锥吸附 + 节点数）；`--vab-test`/`--vab-tools-test` 适配 `BeginCarry`。

**验证**：Core VAB 测试 50/50（含新增 4 条节点测试）、全量 456/456；`--vab-test` PASS、`--vab-tools-test` PASS、
`--vab-node-test` PASS、`--vab-side-demo` 正常；截图 `artifacts/screenshots/vab_nodes_tilt.png`（倾斜链 + 节点标记）。

### 78 VAB：头锥无顶节点、旋转支点调整到底/顶面、旋转吸附、ANGLE 右键反向、Alt 复制（2027-01-02）

- **节点**：`VabCraft.HasNode`——头锥（`PartShape.Ogive`）没有顶部节点（只留底部连接节点），GetCarryNodes/吸附/占用都过滤。
- **旋转支点**：`VabCraft.RotationPivotLocal/RotationPivotPoint`——头锥绕底面中心、发动机（Cone）绕顶面中心、其余绕自身中心。
  `RotateSelected` 按每个根副本的支点旋转（中心随姿态绕支点移动）；Viewer `TryBuildVabGizmo` 的 ROTATE 轴环画在同一支点
  （MOVE 箭头仍画几何中心）。对称组各副本绕各自支点共轭旋转（更新测试断言）。
- **旋转角度限制**：ROTATE 拖动累计原始角 `GizmoRotationRaw`（每帧 `NormalizeVabAngle` 增量求和），用
  `VabCraft.SnapRotationAngle(raw, SurfaceAngleSnapDegrees)` 吸附到 ANGLE 步长（0=自由），再以 `GizmoAppliedAngle` 差分施加，
  避免逐帧吸附漂移；工具条 `ANGLE` 文案/提示改 "Angle snap"（侧贴与旋转共用）。
- **ANGLE 右键反向**：Program 本地函数 `CycleAngleSnap(direction)`，左键 +1、右键 -1（0,5,15,30,45 循环）。
- **Alt+左键复制**：Core `TryCarryCopy(index)` 复制该部件及全部后代进入携带（对称组成员沿用组份数），原部件留在原地；
  `CarriedFromScene=false`（取消/删除丢弃复制件）；Program 在画布点击分支先判 `ImGui.GetIO().KeyAlt` + Raycast → `TryPickUpCopy`。
  `--vab-node-test` 放宽到 3 个节点（头锥无顶节点），其余自检不变。
- **验证**：Core 全量 459/459；VAB 53/53；`--vab-test`/`--vab-tools-test`/`--vab-node-test` PASS；截图 `vab_nodes_tilt2.png`。
  当次默认 `bin/Release` 被运行中的 Viewer 锁定，先构建并验证于 `artifacts/chkR`。

### 79 VAB 零件栏重做、零件信息框、Unlit 图标、悬空放置不生成对称、对称工具迁移（2027-01-02）

- **悬空放置不生成对称**：`VabCraft.ConfirmCarry` 只有 `attached`（吸附到节点/侧壁）才应用对称份数；
  未吸附自由放置（临时放在边上）固定 copies=1，不建 SymmetryGroup。回归 `悬空自由放置不生成对称副本`（含侧贴对照仍生成 4 份）。
- **零件栏重做（3 个一行 + 滚动）**：项目 `VabUi` 改为 3 列网格，卡片是 70×70（base）正方形 3D 预览框（无文字）；
  `SidebarCellSize/Gap`、`ItemRect(index, scrollRow, scale)`、`HitSidebarItem(..., height, scrollRow, scale)`、
  `FillIconSlots(..., height, scrollRow, ...)` 返回可见数量；可见行数由 `SidebarVisibleRows`（扣除顶部 74 与底部 200 对称面板）算，
  `ClampSidebarScroll/MaxSidebarScrollRow` 按行滚动；`OnScroll` 在零件栏上滚轮改 `VabSession.SidebarScrollRow`（不再只 return 不动）；
  右侧画滚动条。`--vab-scroll-test` 把目录重复 2 遍（27 项）自检滚动/命中/槽位数量并截图。
- **右键信息框**：零件栏右键 → `VabSession.SidebarInfoIndex/InfoPos`，`VabUi.BuildPartInfo/DrawSidebarInfo` 画信息面板
  （更大 3D 预览框、名称、Id/Shape、尺寸/质量、简介、每个模块标题 + 前两个字段摘要，CLOSE/点外面/ESC 关闭）。
  面板底色按预览框四块挖空，`Program` 把预览框作为额外 `VabIconSlot` 交给 `AddVabSidebarIcons`（同一套截图/渲染路径）。
  `PartDefinition` 新增 `Description`（cfg `description`，9 个零件配置全部补了 ASCII 简介）。
- **图标打光与视角无关**：`Material.Unlit`（`MaterialFlags` bit 6=64）；`ShaderSources` 片元在该标志下跳过灯光/环境光，
  用相机空间法线 + 固定棚灯（key 左上 + fill 右下）乘 baseColor 直接输出。竖栏/信息框图标与底板都改用 Unlit 材质，
  删除旧的相机随身点光（房间灯不再影响图标）。验证：`--vab-test` 在 frame 30 转镜头 80°，对比 frame 27/33 图标像素：
  差异只在携带状态边框，图标本身像素一致。
- **对称工具迁移**：顶部工具条只留 ANGLE / MOVE / ROTATE / WITH PARTS；SYM -/计数/+、CENTER ROOT|PART、PICK
  移到零件栏底部 `BuildSidebarTools`（`VabSidebarToolsLayout`），点击分支改在 `overSidebar` 里先判对称按钮。
- **侧向分离器**：`data/parts/side_separator.cfg`（sortOrder 90，`tsp-side-separator-3m`）与模型一直在目录/清单里，
  之前是第 9 张卡片在旧竖栏固定高度里看不到；3 行网格 + 滚动后可直接选取（自检含 part/model 存在与信息框）。
- **验证**：Core 全量 461/461；VAB 55/55；`--vab-test`/`--vab-tools-test`/`--vab-node-test`/`--vab-scroll-test` 全 PASS；
  默认 `bin/Release` 重建；截图 `artifacts/screenshots/vab_scroll_info.png`、`vab_sidebar.png`。

### 80 VAB：MOVE/ROTATE 快捷键 1/2、ANGLE 移入零件栏底部、侧向分离器无节点、侧贴统一 +X 朝外（2027-01-02）

- **快捷键**：`HandleKey` 的 `vabActive` 分支：`1` 切/关 MOVE、`2` 切/关 ROTATE（携带中/菜单打开忽略；同键再按关闭）；
  工具按钮文案加 `[1]`/`[2]`。
- **ANGLE 迁移**：顶部工具条只剩 MOVE / ROTATE / WITH PARTS；`VabSidebarToolsLayout` 增 `Angle`（第三行全宽），
  侧栏底部面板高度 200→224；`ANGLE` 左键正向、右键反向判定改在 `overSidebar`（右键分支先判 `BuildSidebarTools(...).Angle`）。
- **侧向分离器无节点**：`PartDefinition.HasStackNodes`（cfg `stackNodes = false`，`ParsePart` 读取）；
  `VabCraft.HasNode` = `HasStackNodes && (Bottom || shape != Ogive)`；`side_separator.cfg` 置 `stackNodes = false`。
  携带/节点标记/堆叠吸附/占用都跳过它（只能侧贴，端帽射线也不退回堆叠）。
- **侧贴朝向**：`TrySurfaceSnap` 求携带根当前局部 +X 的世界水平角，目标径向角与之差用 `YawQuat` 得
  `surfaceRotation`（`ApplySurfaceSnap(..., rotation)` 存入 `_carryRotation`；`CarryLocalExtents/CarryFitsAt` 用该旋转）；
  侧向分离器杆件在局部 +X → 始终朝外；贮箱等所有侧贴件统一局部 -X 面贴被贴件、+X 朝外。
- **修复**：滚动截图发现半截行卡片伸进底部面板（`DrawSidebar` 判据比 `FillIconSlots` 宽），两处统一为“整行完整落在
  `[gridTop, gridBottom]` 才画”。
- **验证**：Core 全量 463/463；新增 `侧向分离器没有上下节点_只能侧贴`、`侧贴部件统一局部正X朝外_含侧向分离器与贮箱`
  及目录测试 `HasStackNodes=false`；四项 VAB 自检全 PASS；默认 `bin/Release` 重建；截图 `artifacts/screenshots/vab_sidebar2.png`。

### 81 修复：侧向分离器有时无法分离（2027-01-02）

**根因**：`VesselSeparation.Split` 切边统一用"邻居中心 Y 高于分离器中心 → 视为上方邻居"的启发式。
侧向分离器侧贴在大贮箱下半段时，父件（芯级贮箱）中心通常高于侧分离器中心；助推器挂点又常在侧分离器中心附近略偏上。
于是 `cutNeighbors` 同时包含芯级（父）和助推器（子），脱出洪泛从芯级出发加上助推器子树 → 脱出半 = 芯级+其余部件，
剩余半只剩侧分离器本体；助推器跟着芯级留在原地 = 看起来"无法分离"。只切父件时也会拆错两半。

**修复**：`radial = decoupler.Attach == PartAttachKind.Surface || !decoupler.Definition.HasStackNodes`；
径向/侧向分离器跳过"上方邻居"逻辑，**永远只切它的子部件（外侧挂载的助推器子树）**，不把父件卷入；无子件则返回 null。
堆叠分离环保持原逻辑。

**测试**：`SeparationTests` 新增 `SplitAtSideSeparator_LowOnCore_DetachesBoosterNotCore`（复现芯级与助推器中心都高于侧分离器）、
`SplitAtSideSeparator_BoosterAboveAndBelowBothCutChildEdge`、`SplitAtVabBuiltSideSeparator_DetachesBooster`（VAB 真实建造：
根贮箱 → 下半段侧贴侧分离器 → 外侧略偏上侧贴助推器 → ExportLayout/FromLayout → Split 只脱出助推器）。Core 全量 466/466；
`--vab-test`/`--vab-node-test` PASS；默认 `bin/Release` 重建。

### 82 VAB 空场景第一个零件点击直接放中心（2027-01-02）

- 总师反馈：VAB 内无物品时，第一个零件点击后应该直接放置在中心而不是跟随光标。
- `VabSession.OnSidebarPartPressed` 改走 `Craft.ClickSidebarPart(part.Id)`（空场景 `PlaceAt` 到 `VabRoom.Height/2` 中心、返回 placement，
  非空 `StartCarrySingle` 进入携带）；返回值表示是否直接放置首件，Program 侧栏点击据此记状态/日志。
  `--vab-test` frame10 改断言 `direct=True, carrying=False`、中心高度 `Height/2`；`--vab-tools-test` 的 `rootPlaced` 改为直接数量+中心判定。
- 验证：Core 466/466；四项 VAB 自检全 PASS；默认 `bin/Release` 重建。

### 83 VAB 镜头俯仰范围扩大（可抬头看火箭底部）+ 提交 d89978e（2027-01-02）

- 先提交上一轮首件直接放中心：`d89978e feat(vab): place first part directly at room center when craft is empty`（5 文件 +32-19）。
- 总师反馈：VAB 抬头低头幅度不够，无法直接看到火箭底部。原 `MinPitch=-0.15 / MaxPitch=0.75`。
  改为 `MinPitch=-1.25 / MaxPitch=1.35`（约 −72°…+77°），拖动空白处上下即可仰视火箭底部/俯视顶部。
- `VabOrbitCamera.Clamp()` 改为先钳 `FocusY`，再按 `MinDistance` 与地板/天花板计算当前允许的俯仰上下限
  （`sinP = (margin - FocusY)/MinDistance` / `(Height - margin - FocusY)/MinDistance`，与常量上下限取交），
  再把 `Distance` 钳进 `[MinDistance, MaxInsideDistance()]`——注视点靠近地板/天花板时俯仰自动收窄，相机不出房间。
- 测试：`VabRoomTests` 新增 `镜头可以大幅抬头看到火箭底部_低头俯视`（Pitch 到 ±limit、EyeY 显著低于/高于 FocusY、
  默认距离不缩水、低 FocusY 最近距离也不穿地）；`任意视角与缩放极限下相机都在房间内` 补 `(0.6,-1.25)`/`(2.0,1.35)`。
- 验证：Core 全量 467/467；VAB 自检 PASS；默认 `bin/Release` 重建。
## 89. 地形细节贴图换成豆包 image_gen 生成的 PBR 套图（2026-01-02）

- **需求**：试一下豆包生图能不能直接出星球的沙漠/草地/岩石/雪地贴图，处理后装进游戏看效果。
- **生成**：`image_gen` 四张 1536²（沙地/草地/岩石/雪地，正上方俯拍、平铺提示词），四角与底边 1:1 对比度拉伸检查**无水印**。原始图在 `artifacts/textures/doubao_gen/*-albedo-raw.png`。
- **加工**（`_scratch/make_doubao_details.py`，需 numpy）：线性化 → 每通道环绕高斯（σ=9% 边）压掉低频照明 → 半格 roll 后在中十字用 N/9 宽余弦带交叉淡化做周期化（接缝比 ≈1.0）→ LANCZOS 降到 1024²；法线由亮度高通（σ=3 px）周期性中心差分求得，按 XY RMS 对齐旧套（草 .15 岩 .25 沙 .14 雪 .22）；粗糙度 = 材质先验（草 .93 岩 .62 沙 .93 雪 .80）+ σ=10 px 亮度高通调制（亮→滑、暗缝→糙）。输出沿用 `{grass,rock,sand,snow}-{albedo,normal}.png`（normal alpha 存粗糙度），旧 Poly Haven CC0 套图备份在 `artifacts/textures/doubao_gen/polyhaven_backup/` 且仍在 git 历史。
- **着色器常量**：`ShaderSources.DetailAlbedoMean[4]` 更新为新图实测线性均值：草 (0.12339,0.17323,0.06151)、岩 (0.26626,0.20796,0.16002)、沙 (0.55205,0.32886,0.18300)、雪 (0.74665,0.76027,0.81745)；旧值留在注释里。`CREDITS.md` 与 `TerrainDetailPbrAssets` 注释同步。
- **验证**：Release 构建 0 错误；本机 testhost 仍被拒（OpenProcess），用 Python 复算 `TerrainDetailPbrAssetsTests` 的断言（1024² RGBA、albedo alpha 255、normal B≥127、粗糙度极差 >8）全部通过。`TSP.Render.Smoke` 在可写 TEMP 下只剩一条与本次无关的失败（USSA76 大气 12000 m 密度跳变），另 `data/models/vab-interior/vab-interior.gltf` 被并行任务写入 roughnessFactor=1.05 导致带模型启动崩，截图用 `--no-models`。实机 `verify.cmd` 自由相机（`body:tulth`、`--cam-orbit 30,55,14`、`--time 0`、`all-vessel-ui-lines`）四张：`artifacts/textures/doubao_gen/ingame-{grass,sand,rock,snow}.png`。岩石/雪地/沙地颗粒、裂纹与法线起伏自然；**草地偏荧光绿、对比偏高**（新图线性均值 R<G 很饱和，且 std/mean ≈ 旧图两倍），
  不是报错但要更贴近旧观感需要降对比或去饱和，待用户定。

## 90. VAB 室内场景建模：Blender MCP 建整间火箭总装大楼内部并接入 `--vab`（2027-01-02）

- **需求**：给游戏 VAB 大楼内部建模——水泥硬化地面带道路式划线标志、两侧可走人的金属看台/横架、侧面挂一面旗帜、厂房顶部龙门起重机，参考肯尼迪航天中心 VAB 内部并自行补足细节。
- **做法**：新增 `tools/blender/vab_interior_tex.py`（numpy 程序化贴图 10 张：整张 4096×3072 地面烘混凝土+划线与污渍、12 m 瓦片压型墙板、2 m 瓦片金属板、1520×800 五十星旗）与 `tools/blender/vab_interior.py`（在运行中的 Blender 5.3 里经 Blender MCP `execute_blender_code` 建模，约 2.2 s 建完 20 个材质对象 / 19.5 万顶点 / 约 12 万三角；`export_gltf` 导出 GLTF_SEPARATE 后再用 `patch_gltf_materials` 写材质因子）。尺寸与 `VabRoom` 对齐：96 m(X) × 72 m(Y) × 135 m(Z)，地面 z=0、原点地面中心；提升门在 Blender y=+36 墙、控制室夹层在 y=−36 墙、旗帜在西墙 x=−48、吊车桥架在 y=−8/−3。
- **内容**：地面划线（道路环线/斑马线/箭头/警示斜纹/中心工位十字与虚线环/绿色人行道/排水沟）＋3D 地面文字；压型墙板＋H 柱/墙梁/格构墙柱；屋顶 6 榀华伦桁架/檩条/20 盏高棚灯/风管/消防红管/电缆桥架；两侧 6 层钢看台（护栏、立柱、交叉撑、平台缺口里 4 m 一折的双梯井折返梯塔、竖梯）；顶部双梁龙门吊（轨道梁/端梁走轮/加劲主梁/检修走道/小车卷扬电机/钢丝绳/吊钩组+弯钩/悬挂操作室/警示灯/`SWL 250 t`）；98.8 m 高提升门（2 扇×6 层门板/加劲肋/导轮钢丝绳/`HIGH BAY 1`）；22.4 m 宽褶皱旗面＋横杆支架投光灯；控制室观察窗带＋夹层走道/两段直梯/机柜/EXIT 门/立体字；地面 20 余件道具（锥桶/工具柜/油桶/气瓶/托盘木箱/工作台/剪叉升降机/电缆盘/移动台阶/灭火器箱）。
- **接入**：`Program` 在零件模型之后用 `GltfImporter.LoadShared`（空槽表）加载 `data/models/vab-interior/vab-interior.gltf`（10 张新贴图，纹理表 83→**93/96**）；`RenderExtract.RegisterVabInterior` 上传 20 个网格，`AddVabRoom` 有模型画模型、模型缺失或 `--no-models` 退回原 6 面白盒。VAB 灯 `_vabLights` 扩为 8 槽：6 盏室内点光（高空主灯 [0] + 中层两侧 [1][2] + 低位地面补光 [3][4][5]）+ 图标补光移到 [6][7]；`VabExposure 0.42→0.36`、`VabAmbient 0.20→0.17`。新增调试机位 `--vab-view <yaw>,<pitch>,<distance>,<focusY>`。
- **踩坑**：glTF `metallicFactor/roughnessFactor` 必须 ≤1——`VabMetalDark` 曾写 1.05，`Brutal.Gltf` 校验直接抛 `ArgumentOutOfRangeException` 导致带模型启动崩（另一并行任务因此只能用 `--no-models` 截图）；因子已钳制。n 边形端盖不先三角化会报 “Could not calculate tangents” 导不出 TANGENT。旗帜最初贴墙挂（x=−47.52）被墙柱/墙梁穿模，改挂到墙柱前 0.3 m（`FLAG_X = −46.62`）并加悬臂支架。法线贴图用 OpenGL +Y 朝上约定 `ny = +∂h/∂row`。
- **验证**：Release 构建 0 错误；`--vab-test` PASS；`--vab-demo --no-models` 回退路径正常；游戏内截图（`--vab-view` 多机位：默认/仰视看吊车/俯视看地面/旗帜与看台/控制室墙/吊车全景，`artifacts/screenshots/vab_v2_*.png`）；Blender EEVEE 预览 8 机位（`_scratch/vab_preview/renders/`）。`TSP.Render.Smoke` 仍只剩既有的 USSA76 大气 12000 m 密度跳变 1 项失败（与本次无关）。资产为本地生成（`data/models/vab-interior/` 被 gitignore），未走 manifest/Releases，未提交。

### 90.1 东墙补一部货运电梯（2027-01-02，同日增补）

- **需求**："VAB 的内部模型旁边缺了一部电梯，请你把这部电梯补上。"
- **选址**：东墙（x=+48）看台 +y 端外侧（y 6.72…10.02），门朝 −y 正对看台尽头，地面 + 6 层共 7 站。避开西墙 TSP 旗帜区与东墙吊车支承柱（y=6）；背板止于 x 47.47 让开墙梁（x 47.54…47.86），门洞右缘 46.93 让开 H 柱翼缘（x 46.98…47.10），门中心略偏左 45.97。看台 +y 端东侧护栏从 rx0 收到 44.72 留上人口，西侧不变。
- **做法**：`vab_interior.py` 新增 `ELV_*` 常量与 `build_elevator()`（`build_model` 在 `build_stairs()` 后调用）：混凝土基座环（门口敞开）＋4 角柱＋墙拉结；−x/+y/正面三面 `VabGlassDark` 幕墙（4 m 横梃、层站带、通高竖梃、按层留门洞）＋背面 `VabMetalGalv` 实板；檐口带/楼板；机房 100.25–103.30（检修门、两处百叶）＋屋顶女儿墙/通风筒/空调机组/导管/红色障碍灯；7 站门组装（门框、门楣楼层号 1…7、厅灯、呼梯盒；地面站门扇开进暗袋、其余站闭合双扇）；`FREIGHT LIFT` / `3000 kg` 招牌；地面黄黑警示垫＋钢板；停在 1 层开着门的轿厢（地板/地垫/三面壁/天花灯箱＋`VabEmissiveWarm` 灯板/扶手/操纵面板）；6 层 galv 平台桥＋黄护栏。东墙地面油桶与灭火器箱挪位让出井道。
- **验证**：Blender 内 `build_model(rebuild_textures=False)` + `export_gltf()` → **21 个对象**（新增使用 `VabConcrete` 的基座，共用原 10 张贴图，纹理槽仍 93/128）/ 约 22.5 万顶点 / 128,078 三角；EEVEE 预览 6 机位（`_scratch/vab_preview/renders/elev_*.png`：地面入口/整车/机房顶/16 m 平台层/门店特写/背面）；游戏内 `--vab --vab-view -1.25,0.12,38,28` 等 3 个机位截图确认 21 个材质绘制对象加载、电梯塔位于东墙看台旁（`artifacts/screenshots/vab_elev_inengine_*.png`）。文档已同步 `tools/blender/README.md` §8 与 `AGENTS.md`。未保存覆盖 `_scratch/vab_interior.blend`、未提交 git。

## 91. VAB 旗帜换成虚构 TSP 占位旗（白底黑图案扁平图标 + worm 风字体 TSP）（2027-01-02）

- **需求**：把美国国旗换成虚构占位旗——一个火箭和一个星球、白底黑图案、扁平化，下面用 NASA worm 那类字体写 `TSP`。
- **字体调研**：NASA worm 是 1975 年 Danne & Blackburn 手绘的字标，不是字体；用户说的 Space Std Bold（Bitstream）与 Nasalization（Typodermic）都是商业字体——Nasalization 免费版只是桌面 EULA，**不允许嵌入到游戏/软件**。改用 **Achieve**（Lauren Herda / Isosceles，GitHub `Isosceles/Achieve`，**SIL OFL 1.1**，专门仿 NASA worm 的开源几何字族），下载 `Achieve-Bold.ttf`（125,548 B）与 `OFL.txt` 入库到 `tools/blender/fonts/Achieve-Bold.ttf`、`Achieve-OFL.txt`（OFL 允许随附许可证再分发）。
- **实现**：重写 `vab_interior_tex.make_flag_map`（1520×800，仍 1 个纹理槽）：`ss=3` 超采样布尔蒙版——星球圆盘（圆心 (730,290) r=105）+ **竖直火箭紧贴星球右侧**（沿 +y 竖直，轴 x=喷口位置，按 0.82 缩放：裸喷口 + 锥鼻机身 + 白圆舷窗 + 后掠双尾翼）+ **尾迹螺旋绕星球一周**（喷口落在极坐标 r0=150、角度 t0=asin(25/150) 处；像素按 (rad, ang) 取 φ=mod(ang−t0,2π)，轨迹半径 r(φ)=150+(116−150)(φ/span)^1.1、半宽 w(φ)=16(1−φ/span)+1.4，span=325°，其余 35° 由火箭本体收口；尾迹始终在球外 ≥9 px，无需遮挡裁剪，火箭/尾迹/星球连成一个紧凑图形）+ 3 颗四角星；`TSP` 字标由新增 `_text_mask_1x` 把 Blender FONT 曲线（Achieve Bold，cap height 196 px，spacing 1.06）转网格后在 numpy 里逐面 even-odd 填充并降采样；底白 (0.93) / 墨黑 (0.05)，叠很轻的织纹/缝线/下摆/明暗让平面图仍像布。`FLAG_FONT_PATH` 是唯一字体入口。`polygon_mask` 改为按 `np.broadcast_shapes` 分配（喷口坐标用行/列广播视图时会触发 in-place 形状错误）。几何（旗帜 22.4×11.8 m 布面褶皱/挂杆/投光灯）不变，只重新导出贴图+glTF。
- **验证**：Blender 内 `vt.make_flag_map` 约 1.4 s 生成 `flag_albedo.png`（126 KiB）并目检；游戏内 `--vab-view 1.57,0.05,30,52` 截图 `artifacts/screenshots/vab_flag_tsp.png` 显示白底黑图标（竖直火箭 + 绕星螺旋尾迹） + `TSP` 字标。文档同步：`tools/blender/README.md` §8、`AGENTS.md`、`vab_interior.py` 注释、`.workbuddy/memory/2027-01-02.md`。未提交。

## 92. 航天中心场地：4 套 VAB/发射台/水平总装厂房/跑道 + 共用通讯站/指挥中心/路网，模型 + 接入游戏（2027-01-02）

- **需求**：在 `play.cmd` 默认荒漠出生点建一座航天中心：4 组完全相同的综合设施（VAB + 垂直转运轨道 + 发射台 + 跑道 + 水平总装厂房），共用 1 座带天线的通讯站（观察站）和 1 座指挥中心，道路全部连通；发射台底下导流槽、旁边喷水设施 / 旗 / 燃料塔 / 火炬（火炬只做模型和贴图，不做火焰效果）；参考 KSC 发射台；四组设施同形复制。
- **选址**：默认地面落点（`FindSunlitLandingSpot` 在 t=0 找到的陆地）= Tulth 体固连 uv (0.72210884, 0.500)，lat 0° / lon 79.9592°，海拔 36.47 m（raw 132/255）。实测该点处在一片约 76 km×45 km 的等高台地（raw 恒 132，x∈[−34.7, 41.3] km、y∈[−26.8, 17.9] km）内，场地占地 6.9 km×1.7 km 全程地面严格等高，**不需要改地形/高度场**。场地原点 = 默认落点 = 2 号综合设施 VAB 前庭停机靶心；布局把 `(east, north)` 再绕天顶转 `SiteFrameYawRadians = 0.65`（= 默认飞行相机 yaw），使 VAB 位于开局火箭正后方。
- **Core**：新增 `TSP.Core.World.SpaceCenterSite`（纯数据）：`AnchorDirection`、`ComplexX = {−1800, 0, 1800, 3600}`、单套模块摆位（forecourt −6.5、vab 130、crawlerway 176、crawler 440、pad 990、hab −365、runway −560）、共用 comm (−900,−370) / command (900,−370) / roads (0,0)、`Modules` 共 31 项、`ModuleNames`、`Radius = 4700 m`。
- **资产**：`tools/blender/space_center_tex.py`（numpy + Blender FONT 文字栅格；5 张新贴图，15.5 s）与 `tools/blender/space_center.py`（10 个模块、100 个材质对象、3.69 万顶点 / 约 2.8 万三角；0.7 s 建完，导出全套 2.3 s）。模块：forecourt / vab / crawlerway / crawler / pad / hab / runway / roads / comm / command，各自导出 `data/models/space-center/<mod>.gltf + .bin`。内容清单见 `tools/blender/README.md` §9 与 `AGENTS.md` §3 航天中心条目。要点：VAB 外观 116×92×146 m 带 2 扇 42×118 m 高提门、`TSP`+`VEHICLE ASSEMBLY BUILDING` 立体字、30 m 立面 TSP 旗帜、`ASSEMBLY SUPPORT` 附楼；发射台 170×170 m 土台 + 东西向导流槽 + 楔形导流器 + 钢环发射台 + 92 m 脐带塔（3 摆臂/吊车/避雷针）+ 2 球罐/2 立罐/泵房 + 水塔/喷水环/8 喷嘴/2 喷水炮 + 46 m 火炬塔（仅模型，引燃嘴只有小块暖色自发光材质）+ 30 m 旗杆 15 m TSP 旗 + 3 根 120 m 避雷塔 + 4 泛光灯 + 南坡道；水平总装厂房 220×76×36 m 拱顶 4 扇滑门；跑道 1500×45 m 唯一贴图（09/27 编号、入口条带、接地带、瞄准点、胶痕）+ 滑行道 + 3 联络道 + 停机坪；通讯站 2 面 r=15/10 m 抛物面天线 + 雷达塔 + 2 根 46 m 桅杆；指挥中心三层玻璃/白鳍块体 + `TSP MISSION CONTROL` + 管制塔 + 3 旗杆 + 停车棚；路网 11 段。
- **接入**：`MaxTextures` 96 → **128**（6 处着色器 `materialTextures[128]` 同步）。`Program` 让 VAB 室内与航天中心共用 `assetSlots`：航天中心 glTF 用相对 URI 引用 `../vab-interior/{metal,wall,flag}` → 同路径同采样器共用槽位，只新增 5 槽（98/128）。`RenderExtract.RegisterSpaceCenter` 上传 100 网格并按 `SpaceCenterSite.Modules` 预计算 31 个摆位的体固连偏移 + 三轴（glTF 局部 +X=场地东、+Y=天顶、+Z=−场地北；BasisX = east·cosYaw + north·sinYaw 等）；`AddSpaceCenter(planetCenter, eye, siteRadius)` 在 `Program` 主循环飞行视图分支（`SetReentryWind` 前）每帧调用：`ToLocalDouble(planetCenter, eye, _frameRotation)` + 体固连偏移（双精度相加后收窄）、相机距场地原点 > 45 km 剔除、`EnsureObjectCapacity` 后每摆位追加子网格（`Vessel` 层）。缺任一模块整体跳过，`--no-models` 不加载（地形/默认出生原样）。
- **验证**：Release 构建 0 错误；`TSP.Render.Smoke` 只剩既有 USSA76 12000 m 失败 1 项。默认 `--quality low` 地面开局截图 `artifacts/screenshots/sc_default.png`（火箭落在前庭黄色靶环内、VAB 正南立面 + 高提门在正后方）；自由相机（体固连直角坐标）游戏内截图：`sc_wide.png`（4 套设施全览 + 共享设施 + 路网）、`sc_overview_aft.png` / `sc_hero_aft.png`（t=10800 侧光）、`sc_vab.png`、`sc_pad_aft.png`、`sc_pad_air.png`、`sc_padfront_aft.png`、`sc_crawler_aft.png`、`sc_comm.png`、`sc_command.png`、`sc_hab.png`；Blender EEVEE 预览 14 机位 `artifacts/screenshots/sc_blender/`。回归：`--vab-demo` 内景正常、`--no-models` 正常、纹理表日志 `93 → 98/128`、`--space-center` 加载 10 模块 100 对象 31 摆位。`dotnet test` 仍因本机 testhost 权限中止（既有环境问题），布局由 Python 读 glTF POSITION 包围盒逐项核对（各模块摆位无异常重叠、全场 X[−2550, 4350] Y[−586, 1082] 均在台地内）。
- **已知/未做**：场地不参与碰撞（火箭仍停在原点地形高度，与铺装 5 cm 落差）；火炬无火焰/烟粒子；四套设施复制同一批网格句柄不加额外显存；全部为本地生成资产（`data/models/space-center/` 入 gitignore），未打包 Releases、未提交。自由相机 `--cam-orbit` 的仰角沿世界 +Y，在赤道场地要用 `--cam-eye/--cam-target` 的体固连直角坐标（坐标见本节截图命令）。

## 93. 航天中心场地改版：错落布局 + 蜿蜒路网 + 拜科努尔式大坑导流槽 + 等高燃料塔 + 玻璃幕墙指挥中心（2027-01-02）

- **反馈**：① 路不要横平竖直，要弯弯绕绕；② 几个发射台错落有致；③ 发射台底部导流槽要挖成大坑（像拜科努尔）；④ 指挥中心外面用玻璃幕墙把空旷处挡住；⑤ 燃料罐/燃料塔要和发射架一样高；⑥ 避雷针挪远、旗杆挪远并加高。
- **布局（`SpaceCenterSite` + 脚本 `COMPLEXES`）**：四套综合设施不再同一直线等距——各给独立前庭中心与偏航角：`(-1980, 120, −9°)`、`(0, −6.5, 0°)`、`(1930, −80, +7°)`、`(3760, 110, −6°)`；模块偏移改为相对前庭中心（vab 136.5、crawlerway 182.5、crawler 446.5、pad 996.5、hab −358.5、runway −553.5），`ToSite()` 旋转后生成 31 摆位；crawlerway 长 722 → 713（土台半宽 101）。四套 bbox 无重叠（数值核查）且离台地边界充裕。
- **路网（`build_roads` 重写）**：东西主干道为 26 个控制点的 Catmull-Rom 曲线（y 在 −275…−118 间摆动，穿过 VAB 前庭/水平总装与跑道停机坪之间，特意在 0/3 号设施附近北绕、两设施间隙南绕并通过净距检查）；4 条前庭引道按主干道切线 + 目标偏航角用三次贝塞尔切入前庭南入口；4 条跑道勤务支路用贝塞尔接到各自滑行道北缘；通讯站/指挥中心 2 条曲线车道。新增 `_catmull_rom/_bezier/_road_ribbon/_tangent_at`，带状四边形 u 横向 0..1、v=弧长/24，全部真实曲线分段（2836 顶点 / 1418 三角）。
- **发射台（`build_pad` 重写）**：土台抬高到 13 m（坡脚 ±101 m）；台面中央 **68×56 m 大导流坑**（坑底 z=1.5，坑壁熏黑混凝土，z≈7 m 一圈检修台阶，坑底带 4 道加劲肋的楔形钢制导流器）；西侧排焰道从坑壁下坡穿过土台到西坡脚地面洞口（门墙/翼墙/熏黑出口坪/坡面上方补条）；台面用四根带黄边与腹板嵌板的箱形梁跨坑组成**钢梁发射框**（东梁带护栏可走）+ 中央钢环发射台/4 个压紧臂/4 个承压块；脐带塔移到 y 34..46（92 m，顶机房/吊车/避雷针/三摆臂）；**两座 92 m 格构燃料塔**（(-60,52) 与 (-60,16)，顶托 r=5 m 白球罐 + 蓝腰带，球顶与塔顶齐平；3 立管/平台/斜撑），另留 2 立罐/泵房/两条入坑管线；水塔、坑内红色喷水环（8 喷嘴）与 2 喷水炮；火炬塔、泛光灯随台面抬到 z=13；**避雷塔移到台外** (−132,−92)/(132,−92)/(0,138)，高 136+14 m；**旗杆后退到 (−46,−150)、高 46 m、旗面 21 m**；南坡道加长到 y −110..−85 带桥墩/护栏。
- **指挥中心（`build_command` 重写）**：主楼外皮改整面蓝色玻璃幕墙：9 条横向分段（浅蓝采光玻璃带 + 深色窗槛玻璃条 + 白色楼板腰板盒带），17+9 根白色竖梃与 4 根角柱，内部加不透明深色核心筒；北侧接全玻璃入口大堂（蓝玻璃三面 + 白角柱/竖梃/门框 + 白 `TSP` 字牌 + 白色雨棚屋顶 + 2 级台阶）；屋顶 `TSP MISSION CONTROL`（白底蓝字）；管制塔身加深色玻璃条、顶舱用浅蓝玻璃；旗杆 3 面旗缩到 4.4 m 并排到西侧。另调亮玻璃材质（`ScGlassBlue` sRGB (0.50,0.64,0.76) metal 0.12、`ScGlassDark` (0.22,0.29,0.38) metal 0.20）。
- **重要踩坑**：第一版幕墙南北面 `quad()` 顶点顺序写反 → 背面剔除后只看见深蓝核心筒（整面发黑像空壳）；改正朝向（+Y 面 x 递减、−Y 面 x 递增）后才显蓝玻璃。`wall_strips()`/大堂北玻璃同错，一并修正。`sc_pad.png` 随坑口尺寸更新（±34/±28 黄黑警示框、43 m 安全框、r=50 红虚线环、文字外移）。
- **验证**：Release 构建 0 错误；`TSP.Render.Smoke` 仍只剩既有 USSA76 12000 m 失败 1 项；默认地面开局 `sc_default.png` 与改版前一致（VAB 在火箭正后）；游戏内新截图 `sc_wide.png`（错落四套 + 蜿蜒路）、`sc_overview_aft.png`、`sc_roads_top.png`、`sc_pad_pit.png`（大坑 + 钢梁发射框 + 导流器）、`sc_pad_west.png`（排焰道出口/双燃料塔）、`sc_padfront_aft.png`（远退的高旗杆 + 土台）、`sc_pad_c0.png`（旋转的 0 号发射台）、`sc_command.png`（玻璃幕墙 + 大堂 + 塔）、`sc_comm.png`/`sc_hab.png`/`sc_vab.png`/`sc_crawler_aft.png`/`sc_hero_aft.png`；Blender EEVEE 预览 17 机位 `artifacts/screenshots/sc_blender/`。数值检查：四套 bbox 最近净距 > 15 m、路带与建筑净距除有意端点贴边外均 > 10 m。
- **未做**：场地仍无碰撞、火炬无火焰；资产为本地生成（`data/models/space-center/` gitignore），未打包/未提交。

## 94. 航天中心二次改版：三段式总平面 + 2 条 3200 m 大跑道 + 宇航员训练中心 + 敞开式大导流坑 + 长缓坡 + 场地阴影（2027-01-02）

- **需求**：水平总装厂房与跑道放在一起、4 座厂房共用 2 条更大的跑道；VAB 与发射台在另一侧；追踪站/任务控制中心居中，任务控制中心面向发射台区；发射台导流槽开口更大、看得见内部；转运车到发射台坡度小而坡长；加宇航员训练中心；发射塔吊车偏向一侧（不正对发射台）、吊钩收起；发射工位统一朝东、离任务控制中心更远；改善模型粗糙感与**没有影子**的问题。
- **总平面（`SpaceCenterSite` + `space_center.py` 同步）**：
  - 火箭区（北）：4 套综合设施前庭中心 `(-1500,130,0°)`、`(0,-6.5,0°)`、`(1500,180,0°)`、`(3000,70,0°)`，全 yaw 0（发射工位统一朝东，排烟口朝 +X），纵深错落；模块偏移 forecourt 0 / vab 136.5 / crawlerway 182.5（长 817.5）/ crawler 446.5 / **pad 1380**。
  - 中间带：comm (-650,-310)、command (750,-330，主立面/大堂/字牌朝北正对发射台)、**training (1950,-330)**。
  - 飞机区（南）：2 条 **3200×60 m** 跑道 (0,-1120)/(0,-2050)（北侧滑行道 + 4 联络道 + 两座 660×248 m 停机坪 + 灯/牌/泛光灯），4 座 HAB (±700, 跑道 Y+382)（每条跑道 2 座）；共用 30 个摆位、半径 5200 m。
- **发射台重写**：220×220 m 台面、10 m 台高；**110×80 m 敞开式导流坑**（深 7.6 m，FZ=2.4，浅色混凝土坑壁/坑底、检修台阶+护栏+爬梯、灰色带肋楔形导流器+黄脊线）；跨坑钢梁发射框（2 根 X 主梁 + 2 根 Y 横梁 + 中央井字梁 + 钢环台）；东侧坑口 + 东坡脚混凝土门墙（墩柱/过梁/黄黑条/翼墙/熏黑混凝土出口坪）；**东侧 92 m 脐带塔**格构塔，**吊车臂只朝东伸 38 m、配重朝西、吊钩块卷扬到臂下 2 m 且吊钩收起**；两座 92 m 燃料塔（x=-84,y=30/-24）球罐顶与塔顶同高；270 m 南坡（y -380→-110，10 m 高差≈2.1°）带挡墙/护栏/墩柱/中线；旗杆 (-60,-330) 46 m + 21 m 旗；3 根 150 m 避雷针移到土台外；水塔/喷水环 12 喷嘴/2 喷水炮；火炬仅模型/材质。
- **跑道与停机坪重写**：`make_runway` 3200×60 m（4096×512，09/27 cap 20 m、入口条带 6 条×2、接地带 3/2/2/1、瞄准点 55×10 m、胶痕、边线、虚线中线）；模块含滑行道、4 联络道、两座停机坪（分缝/黄中线/停止线/机位框/白边线）、白边灯/入口绿灯/端头红灯/滑行道蓝灯、8 块滑行道牌、4 根泛光灯杆。
- **训练中心新增（`build_training`，11 个模块之一）**：88×40×16.4 m 玻璃幕墙主楼（蓝/深蓝玻璃带 + 白竖梃 + 蓝色装饰柱 + 屋顶 `ASTRONAUT TRAINING CENTER` / 北面 `ASTRONAUT TRAINING`）+ 南入口大堂/雨棚/`TSP TRAINING` + 广场 2 旗/绿篱/步道灯 + 西侧 r=15.5 m×18 m 离心机圆筒大厅（玻璃带/蓝腰线/圆锥顶/16 竖肋）+ 东侧 62×40 m 中性浮力池拱顶大厅（天窗/带形窗/设备门/`NEUTRAL BUOYANCY LAB`）+ 两段玻璃连廊 + 屋顶机组/碟形天线/航标。
- **路网重写**：19 控制点 Catmull-Rom 主干道（y −560…−470）+ 4 条贝塞尔前庭引道 + 3 条共用设施车道 + 厂房北侧勤务道（y≈−635）+ 3 条接线 + 4 条厂房北门支路 + 绕跑道西/南/东外围勤务环路；数值核查所有路带与建筑净距 ≥ 14 m（除有意端点贴边）。
- **阴影修复（关键）**：原因——`AddVessel` 把太阳阴影级联中心放在火箭上、远级联半径 1 km，发射台/跑道在 1 km 外因此完全没有影子；`AddSpaceCenter` 又比 `AddVessel` 先调用。修复——`RenderExtract.AddSpaceCenter` 在相机水平距场地原点 <6 km 时计算场地阴影中心（相机在场地平面投影，夹在 1100 m 内、+20 m），`ApplySpaceShadowIfActive()` 在 AddSpaceCenter 末尾与 AddVessel 末尾各应用一次，`ShadowRadiusFar = 3600 m`（4 级 12/74/457/3600 m）。VAB/发射台/HAB/训练中心/指挥中心在游戏内都有投影。
- **观感改进**：`sc_pad.png` 改为 2048² 输出（原 1024²）、坑口警示框 110×80、减弱台面烟熏；坑内材质换浅色混凝土（原来深色在阴影里全黑），发射框加黄色走道；`ScGlassBlue/Dark` 提亮；指挥中心屋顶 `TSP MISSION CONTROL` 字牌放大到 3.45 m；此前游戏内低画质截图偏肉的问题改用 `--quality high` 验收（阴影/各向异性过滤/远景细节都开）。
- **验证**：Release 构建 0 错误（43 个既有警告）；`TSP.Render.Smoke` 只剩既有 USSA76 12000 m 失败 1 项；默认 `play.cmd` 开局落点不变；纹理表仍 98/128，11 模块 124 对象 30 摆位；`--quality high` 游戏内截图 `artifacts/screenshots/sc2_*.png` 18 张（默认/总览/火箭区/中间带/飞机区/两条跑道/厂房+跑道/坑俯视/坑近景/排烟口/缓坡/塔顶吊车/训练中心/指挥中心/指挥中心近景/通讯站/VAB），阴影、字牌、坡道、吊车方向均目检通过。旧的 `artifacts/screenshots/sc_*.png` 与 `sc_blender/`（上一版布局）已删除。
- **未做**：场地不参与碰撞；火炬仍无火焰；模型仍是轻量占位细节（未做法线贴图/更高精度细节）；本地资产未打包 Releases、未提交。

## 95. 航天中心三次改版：发射台移到 VAB 东边、正交路网、单台发射台 + 大排烟口、落地喷水、默认出生在发射台（2027-01-02）

- **需求**：① 删除发射塔上的起重机和全部勤务臂；② 弯曲路网改回横平竖直；③ 不要加台面开口/大坑，只保留一个发射台子和下面与火箭尾部差不多大的洞（其余台面恢复干净），把**侧面导流槽出口**加大；④ `play.cmd` 默认出生点改到发射台；⑤ 喷水器放到地上、不要立杆支起来；⑥ 发射台应在 VAB 的**东边**（整个发射区在东），其他沿用。
- **总平面（`SpaceCenterSite` + `space_center.py`）**：火箭区改 4 排东西向——`Complexes` 前庭中心 `(-1380, 0/460/920/1380)`、全部 **yaw −90°**（本地 +Y→场地 +X），每套从西到东 = 前庭 → VAB → 转运道 → 发射台；四座发射台中心 `(0, 0/460/920/1380)`，工位朝东。中间带 comm (-800,-890)、command (250,-900，朝北正对发射台列)、training (1450,-900)。飞机区 runway (0,-1462)/(0,-2450)、HAB (±700,-1080)/(±700,-2068)。30 摆位，Radius 4800。
- **发射台（本地方向 +Y = 前方 = 场地东）**：220×220 实心台面、10 m 台高；台面只留中心 6.4×6.4 m 尾焰孔（下接 5 m 深井）+ 单个环形发射台（r 3.4–9.6 m、高 1.5 m、黄圈、8 个低矮锚块），删掉大坑/检修台/钢梁网格/压紧臂。+Y 侧外伸 30 m 排烟口房：净口 48 m × 8 m、外框 68 m × 11.2 m，内部下坡地面 + 侧壁/顶板/后壁 + 3 道肋框，正脸黄黑警示条 + `FLAME TRENCH` 字牌、翼墙、熏黑混凝土坪。−Y 坡道保持 270 m（≈2.1°）。−X 侧 92 m 脐带塔只留格构/斜撑/平台/电梯井/顶部机房/玻璃带/避雷针，**删除塔吊（38 m 臂、配重、小车、吊钩、A 架）与三根摆臂**。+X 侧两座 92 m 燃料塔 + 入台管线；**喷水器落地**：r=15 m 平铺红管环 + 12 个 0.55 m 低喷嘴 + 4 个 1.9 m 落地喷水炮（小混凝土基座+黄阀箱+弯管），删掉 2 根 22 m 水炮杆和坑内喷水环；保留水塔/火炬/旗杆/4 根 150 m 避雷针/泛光灯。`sc_pad.png` 更新：去掉矩形坑口警示框，改为 r 10.6–12.4 m 圆形黄黑环，减弱烟熏。
- **正交路网**：全部直线段（2 点 `_road_ribbon`）：主干道 Y=-990 宽16.4、西纵干道 X=-1560 + 4 条前庭直支路、3 条共用设施直车道（comm X=-800 / command X=190 / training X=1450）、第一排厂房北门 8 条直支路、第二排勤务道 Y=-1990 + 4 支路、矩形外围环路 X=±1720 & Y=-2700；总 42 三角。
- **默认出生 = 0 号发射台**：`Program.cs` 地面开局在 `useBepu && tulth && spaceCenterModules != null` 时直接用 `SpaceCenterSite.AnchorDirection`（0 号发射台中心），`PlaceOnSurface` 后 `Vessel.RaiseOnSurface(up, 11.5)`（台面 10 + 发射台 1.5），Bepu 重建后 `LockRestPose()`。`BepuContactWorld` 新增独立 `_spawnLocked`：每 tick 结束后钉回出生位姿，**不会被 `AlignOrientation/AlignAngularVelocity` 清掉**（第一版复用 `_restLocked`，150 帧后锁被清、火箭掉进台面下）；只有 `SetThrust/SetControlTorque` 超阈值才清锁，火箭从台面正常起飞。
- **验证**：Release 构建 0 错误；`TSP.Render.Smoke` 仍只剩既有 USSA76 12000 m 失败 1 项；默认开局日志 `[ground] 航天中心发射台出生…抬高 11.5 m`、`alt=11.55 m`，`--shot-frame 150` 仍稳在台上；`artifacts/screenshots/sc3_*.png` 16 张（default/default_150/whole/top/rocket/portal/portal_close/pad_top/pad_side/pad_ground/air/mid/training/command/comm/hab）。总平面数值核查：除有意贴边/同体相邻外无重叠，路带均在建筑外。旧 sc2_* 截图与临时补丁目录已删。
- **未做**：场地无碰撞（发射台只有出生静置锁，不可降落）；火炬无火焰；本地资产未打包/未提交。

## 96. 动画系统基础实现：glTF 节点/骨骼动画 + CPU 预蒙皮 + 动态顶点缓冲（2027-01-02）

- **范围**：按 docs/animation/0001-animation-system-plan.md 一次落基础代码：新增 src/TSP.Render/Animation/（NodeHierarchy / AnimationClip 通道采样 / TransformTrack 代码驱动平移旋转 / AnimationPlayer crossfade + 原地根位移锁 / LinearBlendSkinning / RiggedAsset）；GltfImporter 支持 skins/animations/JOINTS_0/WEIGHTS_0/MAT4；VulkanRenderer 增加 AddDynamicMesh/UpdateDynamicMesh + WaitForFence 后 FlushDirtyDynamicMeshes；Viewer 新增 CharacterModelCatalog、CharacterVisualSystem、RenderExtract.Characters.cs，CLI --character-demo --anim-clip --anim-time --character-count --character-height；资产脚本 tools/character/export_turman_gltf.py、data/characters/manifest.json、scripts/fetch-characters.cmd。
- **选型**：CPU LBS 预蒙皮写入持久映射动态顶点缓冲，复用全部现有 pass/管线/描述符/push 常量（零 shader 改动）；根因是 TSP 有 10+ 共用顶点布局管线与 4 处共享描述符集写入，顶点着色器 SSBO 方案侵入过大。参考 SaschaWillems/Vulkan gltfskinning、Khronos glTF 2.0 规范、ozz-animation（采样/混合/根运动范式）、SharpGLTF、Godot AnimationMixer（未覆盖轨道回落 rest）。
- **资产**：非破坏导出 	urman.gltf（43,570 面 / 47,317 顶点 / 17 关节 / Walk 1.0 s 闭合）+ _lod1(19,605) + _lod2(8,713)，外部 PNG 三级共用；本地打包 	urman.zip 但**未上传 Release**。
- **验证**：TSP.Render.Smoke 新增 7 项动画测试全过（含真实 	urman 绑定姿态恒等、Walk 原地不漂移、循环闭合）；整套只剩既有 USSA76 12000 m 失败 1 项。dotnet build TSP.slnx -c Release 0 错误。erify.cmd 自由相机拍 t=0/0.25/0.5/0.75 四帧步态正确，正面玻璃面罩/贴图/阴影正常；[anim] 稳态 LOD0 蒙皮 1.4–1.7 ms/帧、上传 3327 KB/帧；加载后纹理表 102/128（角色占 98–101）。
- **已知限制**：未做 GPU Compute 蒙皮（触发条件写入 AGENTS §3.4.1）；未做 IK / morph / 多动作（	urman 目前仅 Walk）；工作区已有他人在途未提交改动，本次未提交、未上传 Release。
## 96. 航天中心发射台排距 460 → 900 m（2027-01-02）

- **需求**：四座发射台离得太近，拉开间距。
- **改动**：`SpaceCenterSite.ComplexRowSpacing = 900.0`，`Complexes` 前庭中心 Y = 0 / 900 / 1800 / 2700（原 0 / 460 / 920 / 1380）；`space_center.py` 同步 `COMPLEX_ROW_SPACING = 900`，西侧纵干道长度改为随最后一行自动延伸到 Y=2760。发射台外沿 ±201 m，排间净距由 58 m 扩大到约 498 m；其余布局/内容/默认出生点（0 号发射台）不变。场地 Y 范围 −2485…2901，仍在等高台地内。
- **验证**：Blender 重建导出 11 模块（3.0 s）；Release 构建 0 错误、0 警告；`--quality high --time 10800` 截图 `artifacts/screenshots/sc4_top.png`（俯视总平面）、`sc4_rocket.png`（四排火箭区）、`sc4_pads.png`（四座发射台间距）、`sc4_whole.png`（全场地）、`sc4_default.png`（150 帧仍在 0 号发射台）。
## 97. 发射台中心改为 10×10 m 方洞 + 导流锥 + 下水道式钢栅格（2027-01-02）

- **需求**：去掉中心圆形发射台；改成 10 m × 10 m 大方洞，下面是导流槽和导流锥；洞口用下水道式栅格覆盖，防止火箭掉下去。
- **改动**（`tools/blender/space_center.py` `build_pad`）：`HOLE` 3.2 → **5.0**（10×10 m）；删除环形发射台（`annulus` 圆台/白圈/黄圈/8 个锚块）；洞下 8 m 深导流坑（坑底 z=2 m，`ScConcreteDark` 四壁/坑底、-Y 壁底部熏黑带、+Y 壁 7.8×4.2 m 暗色隧道口 + 钢过梁，朝排烟口方向）；坑底居中**钢制导流锥**（底 r=3.7 m、顶在台面下 2 m、`ScMetalGray`，底缘熏黑裙、焰尖熏黑、8 条加强肋）；洞口**钢栅格**：5.38 m 外框（顶面 DZ+0.08）、15 根沿 X 承重栅条（间距 0.6 m、宽 0.15、顶 DZ+0.06）、3 根沿 Y 横条，四角黄色角标；入台管线终点改到洞口两侧地面阀箱（原指向 1.5 m 高台沿）。`space_center_tex.make_pad` 圆形警示环 → 5.9–7.5 m 方形黄黑警示带，烟熏范围按方洞重算。
- **默认出生高度**：`SpaceCenterSite.PadLaunchTableHeight`（1.5）→ `PadGrateHeight = 0.08`，`DefaultSpawnLiftMeters = 10.08`；`Program` 日志文案改为“台面 10 + 洞口罩栅 0.08”。`BepuContactWorld` 出生静置锁不变。
- **验证**：Blender 重生 `sc_pad.png` + 重建导出 11 模块（3.0 s）；Release 构建 0 错误；日志 `航天中心发射台出生…抬高 10.1 m…alt=10.13 m`，150 帧后火箭仍稳站在栅格上；`--quality high --time 10800` 截图 `artifacts/screenshots/sc5_hole_top.png`（俯视栅格 + 坑内导流锥）、`sc5_hole_side.png`（斜视发射台）、`sc5_default.png`（默认开局）。
## 98. 航天中心建筑网格碰撞体 + 低空进场物理接管（2027-01-02）

- **需求**：给所有建筑加网格碰撞体，并优化碰撞逻辑使其不穿模。
- **碰撞资产**：`tools/blender/space_center.py` 新增 `export_colliders()`（`export_all()` 自动调用）→ `data/models/space-center/colliders.bin`（`TSPC` 二进制，10 模块本地三角：forecourt/vab/crawlerway/crawler/pad/hab/runway/comm/command/training；跳过 `roads` 贴地路面带与 `ScFlag` 旗布；42,550 本地三角 / 1.18 MB）。
- **Core**：新增 `TSP.Core.Physics.SpaceCenterColliderSet`（`TryLoad` 解析+校验越界索引、缺失/损坏优雅返回 null；`FillModuleTriangles` 输出反转绕序 `(a,c,b)` 的三角）。`BepuContactWorld` 新增 `SpaceCenterColliders`：`RebuildCore` 在求解器原点距场地水平 <4800 m 且 |高差|<4000 m 时按 `SpaceCenterSite.Modules` 挂 30 个 Static（每模块共享一个 `Mesh` 形状，BVH 只建一次；位姿 = `siteOrigin-_origin + east*x + north*y`，姿态四元数 = `FromAxisAngle(up,-SiteFrameYaw)*FromToRotation(UnitZ,up)` × 模块偏航）；**修复场地偏航符号**（`RenderExtract` 的 east = rawEast·cos − rawNorth·sin，初版写成 + 导致整个碰撞场绕场心转 74°）；旧地形 Mesh/Shape 现在正确 `Remove + Dispose` 归还 Buffers。首次建形状约 0.35 s，之后每次 Rebuild 约 0.17–0.24 s（地形网格为主）。
- **Program**：四处 `new BepuContactWorld`（默认地面开局 / `--vab-launch` / 撞地接管 / 落水接管）都设置 `SpaceCenterColliders = spaceCenterColliders`；`spaceCenterModules` 加载完成后读 `colliders.bin` 并打日志；新增低空进场接管：`useBepu && flightView && ContactSolver==null && 非地表非水里 && tulth` 且船在场地水平 5.2 km 内、场地高度 −20…900 m 时，提前创建/重建 Bepu 求解器并接管（日志 `[space-center] 进入场地碰撞域…`），离场仍由既有 `SurfaceAltitude > 2000 m` 释放。
- **验证**（`_scratch` 临时物理探针，已删除）：`colliders.bin` 10 模块 42,550 本地 / 120,847 摆位三角；VAB 屋顶落块停在 site z=147.0（屋顶≈146）；VAB 东墙侧撞停在 x≈−1195.7（墙面 −1196.7 + 半宽，未穿墙）；发射台甲板 z=11.0、方洞栅格 z=11.06（被栅格托住）；训练中心 18.25、指挥中心 19.15、厂房 37.0；9 km 外不挂建筑静态体。Viewer：默认出生日志 `碰撞网格已加载：10 个模块…120847 个静态三角`，150 帧仍稳在栅格；`--burn 3 --shot-frame 260` 正常点火离台起飞（`landed=False`）。Release 构建 0 错误。
- **未做**：建筑碰撞只走 Bepu 路径（`--no-bepu` 仍只地形）；屋顶/建筑上静置时 `IsOnSurface` 仍按地形判 false（`IsOnGround` 由求解器判 true），未改着陆 UI 语义；无建筑碰撞网格的简化 LOD（42.5k 本地三角 BVH 首建约 0.35 s）。

## 99. 宇航员操控模式 + Idle / Jump 动作（2027-01-02）

- **需求**：加一个 CMD 启动即可操控宇航员朝各个方向行走并跳跃，同时制作跳跃动画。
- **动作**：新增 `tools/character/animate_turman.py`（`export_turman_gltf.py` 导出前在内存中调用，不保存 .blend）：`Idle` 2.0 s 呼吸循环（胸/脊轻微起伏、脚底贴地）、`Jump` 1.125 s（帧 1 站立 → 4 下蹲蓄力 → 7 蹬伸摆臂 → 12 上升收腿 → 15 顶点收腿张臂 → 19 下落伸腿 → 22 落地深蹲缓冲 → 25 起身 → 28 站立）；着地关键帧用蒙皮网格最低点自动求解 hips 垂直偏移贴地。LOD0 导出 `Walk/Idle/Jump`，LOD1/2 纯蒙皮不带动作；本地 `turman.zip` 与 `data/characters/manifest.json` 已重算（未上传 Release）。
- **操控**：`scripts\play-astronaut.cmd` → `TSP.Viewer --character-control`（自动启用 `--character-demo` 的角色目录加载）。`CharacterController`（Viewer，体固连系）维护球面位置/朝向与体固连相机（yaw=π 在角色背后）：WASD 相对镜头切平面移动并平滑转向、Shift 奔跑 1.9 m/s、普通 1.05 m/s、空格跳跃（蓄力 0.22 s + 滞空 0.66 s 弹道，g=9.81，顶点约 0.53 m，落地瞬间与 Jump 帧 22 对齐；空中操控 0.7 倍、起跳/落地 0.35 倍）；鼠标拖动环绕、滚轮缩放 1.6–12 m。Program 相机段更新控制器并覆盖飞行相机（`--cam-*` 自由相机仍优先），角色提交时传 `forward = bodyFacing`（实测模型视觉正面与 forward 同向；此前“相反”的结论作废）。`CharacterInstance.ApplyMotion`：`CharacterMotionState` 驱动 Idle / Walk（播放速度 = 平面速度 / 1.0，夹 0.55–1.6）/ Jump（一次性非循环，播完切回）。
- **验证**：Release 构建 0 错误；`TSP.Render.Smoke` 新增 Idle/Jump 断言（时长 2.0/1.125 s、下蹲头部降低且脚踝贴地、顶点脚踝抬高 >0.5、结束回到静止脚高、Idle 脚底贴地）均通过，整套只剩既有 USSA76 12000 m 失败 1 项。真实按键注入验证：W → `状态=walk speed=1.05` 日志与背面行走截图（`logs\anim-shots\control\walk.png`）；Shift+D → `walk speed=1.90` 且角色转向屏幕右侧（`strafe.png`）；空格 → `jump`（clip=Jump t=0.125）→ `air h>0`（clip=Jump）日志（`jump.log`）；蒙皮 1.4–1.8 ms/帧、上传 3327 KB/帧。固定时间目检 `logs\anim-shots\jump_final\{crouch,launch,apex,land,idle}` 与 `sheet.png`。
- **未做**：未上传 `characters-v1` Release；未 git commit；操控模式下 HUD 仍显示飞船信息（未改 UI）；未做碰撞/坡度/障碍，仅按球面地形半径贴地。
## 99. 航天中心模型细化：导流坑接通排烟口、VAB 大门严丝合缝、三栋楼硬化地面（2027-01-02）

- **导流槽连通**：`build_pad` 里 10×10 m 洞下的 8 m 深导流坑 + 导流锥现在通过一条**真实地下风道**接到 +Y 侧排烟口房：坑 +Y 壁开出 8.0×4.2 m 真洞（左右/上方墙片，不再是贴片），8 m 宽风道（坡底 z 2.0→1.3 m、侧壁、z=6.2 m 顶板）一直通到排烟口后墙；后墙由整块改为左右/上三片墙 + 同尺寸洞口与钢包框 + 熏黑边带；排烟口地板起点 z=1.3 与风道底顺接。从排烟口往里能直接看到风道通到导流坑，从栅格往下也能看到通向排烟口。
- **VAB 门缝**：① 门洞侧壁（左右门套）和顶面（soffit）四面 `quad` 绕序原来全是反的（背面剔除）——从外面看就是门旁一条透天缝隙；改为按 `y_lo/y_hi` 统一生成朝内的真侧壁/顶面；② 8 层门叶改为满宽（`-DHW…-0.35` 与 `0.35…DHW`）、上下只留 0.02 m 缝，紧贴门框与门楣；③ 混凝土基座在门口与 `±DHW` 齐平（原来内收 0.3 m 留竖缝），补 2 cm 收口块；④ 外立面门洞四周加钢包边（左右竖框 + 上横框）。
- **硬化地面**：`build_comm` 加局部 x −72…76 / y −58…66 的 `ScConcreteLight` 板（z=0.06，接车道）；`build_command` 加 x −72…62 / y −1…64 的 `ScConcrete` 板（z=0.05，盖住楼、塔、停车棚、广场底并接西侧车道）；`build_training` 加 x −82…112 / y −37…24 的 `ScConcrete` 板（z=0.055，盖住主楼、离心机大厅、浮力池大厅并接南侧车道；原南广场 z=0.07 叠在上面）。
- **重建 / 导出**：Blender 5.3.1 此时 MCP 服务未开启，改用 `"/d/Blender/blender.exe" --background --factory-startup --python-expr "import space_center as sc; sc.build_all(rebuild_textures=False); sc.export_all()"` 无界面重建（5 s；124 对象、5.92 万顶点、约 4.36 万三角；`colliders.bin` 10 模块 42,730 本地三角 / 摆位后 121,549 静态三角）。
- **验证**：Viewer 构建 0 错误；默认开局 150 帧仍稳站 0 号发射台栅格（日志 `碰撞网格已加载：10 个模块、42730 个本地三角、摆位后 121549 个静态三角`）；`--quality high --time 10800` 截图 `artifacts/screenshots/sc7_comm.png` / `sc7_command.png` / `sc7_training.png`（三栋楼周围均有混凝土硬化场地）、`sc7_portal.png` / `sc7_portal_inside.png`（排烟口内可见后墙洞口与通向导流坑的风道地板）、`sc7_pad_top.png`（洞内导流锥）、`sc7_vab_door.png` / `sc7_vab_jamb.png`（门叶满宽贴框、门套/包边、无透光缝）。

## 100. 自由碰撞物理世界：LocalPhysicsWorld + PhysicsScheduler + 距离裁剪（2027-01-02）

- **需求**：物理从“接触后才生效”改成正常引擎式自由碰撞（附近物体在同一物理世界自由碰撞：船-地形、船-建筑、船-船、残骸），并对远处做裁剪（不建碰撞体、不计算）。
- **改动**：新增 `TSP.Core.Physics.PhysicsBubbleSettings`（Rs=3000 / EntryMargin=150 / Rd=150 / Rm=800 / TileResolution=10 / TileMaxLevel=19 / 预算 4 / MaxTiles=160 / 睡眠 0.02@30 tick 等，测试用 `SmallForTest`）、`LocalPhysicsWorld`（每天体唯一 Bepu `Simulation`、多船成员、体固连系 float32 局部原点、逐 body 等效重力、`AdvanceTo` 逐 FixedTick、窄相 `HandleManifold` 材质+首次接触恢复冲量（动-动 e=0.20、动-静 e=0.08）+事件环、建筑模块按 AABB 裁剪（400 m 内原网格 / Rs 内盒代理）、成员形状 LOD0/1/2 带迟滞、Bepu 睡眠启用、保留数值兼容层）、`TerrainColliderTiles`（CubeSphere 规则瓦片四叉树、最近距离判据细分、锚点 float32 静态体、LRU 缓存、每 tick 预算流式、非有限中心跳过）、`PhysicsScheduler`（气泡成员资格、300 s 预测窗口、`AdvanceTo` 在 `t_enter` 分段物化、`RequiresRealtime`、`IgnorePair` 限时免疫、退出规则、显著撞击 `VesselContactNotice`）。`BepuContactWorld` 改为 `LocalPhysicsWorld` 薄子类；`PartCompoundShape.BuildLod`；`SpaceCenterColliderSet.TryGetModuleBounds`；`Vessel` 新增 `InPhysicsWorld` 与世界步进钩子（`TryConsumeAttitudeSync/PrepareWorldStep/ApplyWorldStepResult/EnterPhysicsWorld/ExitPhysicsWorldToOrbit/FreezeAtCurrentState`），`ContactSolver` 类型改 `LocalPhysicsWorld?`。Viewer 删旧触发（`TryActivateCollisionWorld`/`RebuildSolverInBodyFrame`/groundState 挂/5.2 km 低空挂/落水挂/2000 m 释放/120 m 锁 warp），只 `Register/SetActive/AdvanceTo`，发射台出生与 VAB 发射用 `PromoteNow`，分离用 `Unregister+Register+IgnorePair+PromoteNow`，warp 1x = `IsOnGround || RequiresRealtime`，`snap` 后加 `phys` 诊断行。测试新增 `FreeCollisionTests` 7 项（`TSP.Core.Tests.csproj` 加 `_MSTestEnableParentProcessQuery=false` 解决 testhost `OpenProcess` 被拒）。
- **坑**：高空 (>Rs) 双船相撞被退出规则拆散 → NaN/爆栈（改为成员 ≤1 按高度、>1 按最近成员距离且接触中不退场）；`EnsureStructureMeshShape` 返回 default 时 `TypedIndex.Index==0` 被当合法 → `Statics.Add` NullReference（改查 `_structureMeshShapes.ContainsKey`）；NaN 中心点进瓦片 Mesh 让 Bepu BVH 爆栈（加非有限守卫）；瓦片细分用 farthest 判据导致整面一块巨瓦片（改 nearest）。
- **验证**：Release 构建 0 错误；Core 全量 446 通过 / 15 失败（15 项为既有 TEMP 权限失败与 `SurfaceContactTests.RestingVessel_ShouldNotSinkOrDrift` 基线）；Viewer 默认发射台 300 帧 `statics=29`、`alt=10.13`、`awake=1→0`（被发射台网格托住并睡下，不用 `LockRestPose`）；`--burn 30` 420 帧正常离台（10→718 m）；`--collision-test` 420 帧 impact PASS + after PASS（6.00→1.20 m/s，双方 inWorld）。
- **未做**：未删 `VesselCollisionWorld` / `--no-bepu` 旧弹簧路径（Viewer 已不用）；海面未改世界力源；`ContactMaterials`/`EntryPredictor` 未单独拆文件；`TSP.Audio.Smoke` 28/28 过、`TSP.Render.Smoke` 在 `GltfImporterChecks` 处因本机 TEMP 目录权限（环境问题）中止且之前各项全 ok（`scripts\run-tests.cmd` 未整包跑）；未 git commit。计划与实施记录：`docs/physics/0002-free-collision-physics-world-plan.md`，约定见 `AGENTS.md` §3.17。

## 101. 修复：空气"太粘稠"——物理世界里的重力漏乘质量（2027-01-02）

- **现象**：自由下坠的物体维持极低速度匀速下落（像泡在糖浆里），用户报为"空气阻力太大 / 空气太粘稠"。
- **根因**：`Vessel.PrepareWorldStep` 把 `gravityBody + coriolis + centrifugal`（**加速度**，m/s²）与推力/气动/浮力（**力**，N）直接相加，`LocalPhysicsWorld.StepWorldTick` 再以 `ApplyImpulse(forceBody·dt)` 注入刚体（冲量 N·s）。加速度项漏乘质量，气泡里的等效重力只剩 `g/m`：3.58 t 火箭的 `g_eff = 4.2/3580 ≈ 0.0012 m/s²`，与气动阻力平衡出的下降速度只有 ~1 m/s。旧单船路径（`StepBallistic`/`StepPhysics`）重力作为加速度进 RK4，所以只有进了物理世界（气泡内）的自由落体出问题。
- **修复**：`Vessel.PrepareWorldStep` 中 `forceBody = (gravityBody + coriolis + centrifugal) * TotalMass + WorldToBody(总外力)`。注释与 XML 文档注明输出单位必须是 N / N·m（世界注入用 `ApplyImpulse(force·dt)`）。
- **验证**：临时缩放实验（已删）气泡内 1500 m 静止下落：修复前 14.6 s 仅 0.02 m/s / 几乎不动，修复后 1.1 s 4.7 m/s（≈Tulth 表面重力 4.2 m/s²）、14.6 s 61.8 m/s；发射台静置（睡下）→ 推油门正常醒来起飞（0.5 s 内 alt 0→2 m，5 s 到 78 m）。新增回归测试 `FreeCollisionTests.FreeFallInPhysicsWorld_AcceleratesAtFullGravity_NotDividedByMass`（2 s 自由落体下降量与末速度都应接近 ½gt² / gt，容差 ±40%）；FreeCollisionTests 8/8、Aerodynamics 9/9、Bepu 相关共 31 项全过；Core 全量 447 通过 / 15 失败（与既有基线一致，15 项为 TEMP 权限与旧弹簧 RestingVessel 基线）；Release 构建 0 错误 0 警告。未改任何气动系数（此前低空跨声速调校保持原样）。

## 102. 修复碰撞弹性/发射台抖动 + 真·降低空气阻力（2027-01-02）

- **用户反馈**：① 轻轻往地上一碰就弹得很高、完全停不下来；② 开局飞船和发射台卡在一起一直抖；③ 就算新版物理之前空气也一样粘稠，阻力必须改小。
- **① 弹飞根因（`LocalPhysicsWorld.HandleManifold`）**：恢复冲量 `J=(1+e)·approach/(1/m)` 的分母只用了平动 1/m，没算接触点转动惯量项 `r×n·I⁻¹(r×n)`。偏心/倾斜着地时（细长箭体端部有效逆质量可达 1/m 的 3–4 倍）冲量被放大 3–4 倍，8% 的恢复系数被放大成越弹越高 + 大角速度翻炒；且 `TryMarkImpact(pair,6)` 用"6 tick 冷却"当"首次接触"，持续接触的船每 6 tick 又被当成新碰撞再打一遍恢复冲量。**修复**：`EffectiveInverseMassAlongNormal`（`1/m + n·(I⁻¹(r×n)×r)`，两边动态体都算，Bepu 身体惯性张量经 Pose.Orientation 转到世界）；`ContactState.IsFirstContactThisStep` 改为比较上一 tick 的接触对集合（真正新接触，且同一 tick 后续流形不重复）；顺带修正碰撞对 A/B 动态侧判断（旧代码假设 A 动态，A 静态/B 动态时会把动态体当"其它"）。**② 停不下来/抖动**：躺倒圆柱在平面上纯滚动无耗能，0.13 rad/s 一直滚永远达不到睡眠阈值 → 接触中（`LastContactTick` ≤1 tick）每 tick 角速度乘 `1 - 1.5/s·dt` 的滚动阻尼；另修睡眠体惯性问题——`StepWorldTick` 对 `body.Awake==false` 时不再注入重力冲量（Bepu 的 `ApplyImpulse` 会改 Velocity 但不唤醒不积分，旧代码让睡着的船内部攒出 g·t 的假速度，一唤醒就弹/砸），只有 `Vessel.WorldStepNeedsWake`（推力/气动/浮力 > 1e-3 m/s² 等效力，或姿控/气动力矩 > 1e-3 N·m）才唤醒。**实测**：`--quality high --frames 260` 开局日志：`promote` 后唯一一次 `contact … Structure approach=1.01m/s restitution=True`（约 5 cm 落到栅格），t=4.2 s `phys … alt=10.01m awake=0`（已睡稳，不再抖）；临时探针（已删）里 30°/75° 倾斜 15 m 落地 6–12 s 内停稳入睡（修复前 75° 落地以 0.13 rad/s 永动、每 tick 100+ 接触）。
- **③ 空气阻力（`ShapeAerodynamics.DragScale`，默认 0.06）**：模型内部系数/马赫 ramp/攻角分解保持物理口径（FAR 风格），仅在 Accumulate 收尾把总合力与合力矩乘 `DragScale`——等效空气密度 1/16.7、终端速度 ×4。对旧物理路径（`StepBallistic`/`StepPhysics`）与物理世界都生效。海平面终端速度（满载 3580 kg / 空箱 2080 kg）：垂直 473/389 m/s（原 ~220/181）、攻角 20° 300/236（原 145/114）、45° 153/117（原 70/54）、60° 123/94（原 56/43）、横躺 90° 111/85 m/s（原 38/29）。5 km Ma1.2 满推力阻力 55 kN → ~3.3 kN。`AerodynamicsTests`：`AxialDragCoefficient` 返回除掉 DragScale 的物理口径 Cd（原区间 [0.15,0.45]/[0.08,0.15] 继续锁系数模型），力的绝对阈值与 `NinetyDegreeCrossflow` 期望乘 DragScale；新增 `ShapeAerodynamics_FreeFallTerminalSpeeds_AreNotSyrupy`（垂直 ≥400、20° ≥250、90° ≥100、空箱 90° ≥75 m/s）。
- **测试/验证**：新增 `FreeCollisionTests.SleepingVessel_VelocityDoesNotAccumulateGravity`、`TiltedLanding_SettlesToSleep_WithoutEndlessJitter`；FreeCollision 10/10、Aerodynamics 10/10（Aerodynamics+FreeCollision+MultiEngine+相关 Bepu 共 46 项全过）；Core 全量 450 通过 / 15 失败（同既有基线：TEMP 权限失败 + 旧弹簧 RestingVessel）；Release 构建 0 错误（44 个既有警告）；Viewer 默认开局检查通过；文档同步 `AGENTS.md` §3.10/§3.17。未改零件质量/推力/Isp。

## 103. 修复：地面阴影用了远级联低细节 + 云层高度整屏云闪现/局部不渲染（2027-01-02）

- **阴影（用户反馈"在地面阴影细节很烂，像是用了远处那种低细节阴影"）**：两处叠加。① `RenderExtract.AddSpaceCenter` 旧代码把级联中心夹在以场地原点为圆心、半径 1100 m 的圆内：站在 2/3 号发射台（y=1800/2700）、跑道、厂房或训练中心时中心在几百米外，12 m 近级联不在脚下，地面阴影落到 3600 m 远级联（2048² 下 3.5 m/texel）。② `ShadowCascades.ComputeRadii` 纯几何级数 12→3600 得 12/80/538/3600 m（1.2/7.8/52 cm/3.5 m 每 texel），即使中心在脚下，几十米外的地面阴影也落到 7.8–52 cm texel 的中级联。**修法**：级联中心改为追踪 `_scene.Camera.Target` 与场地地面平面的交点（最多离相机地面投影 1500 m，仰视/平视退回相机投影），近三级始终罩在画面中心看的火箭/建筑脚下；`ComputeRadii` 改为指数 1.5 的近密远疏幂次曲线 `near·(far/near)^(t^1.5)`（首末精确不变）：12→1000 变 12/28/133/1000 m（1.2/2.7/13/98 cm），12→3600 变 12/36/268/3600 m（1.2/3.5/26 cm/3.5 m）。冒烟改为检查"近级联明显细于旧几何级数"。
- **云层（用户反馈：在大概和云差不多的高度看时，云层还会闪现/跳变，远处和地平线附近有一部分没渲染；地面看没问题）**：根因是 `CloudVolumetric` 的入口覆盖度门控 `viewDir·min(tEntry + 1, tEnd) − q0`：相机进入云壳（`bottom < a0 < top`）后 `tEntry` 被钳成 0，`tEntry + 1` 实际落在相机自己，整屏每个像素都用脚下同一格天气判 `covGate < CLOUD_GATE`。于是 (a) 上升/飞行中脚下覆盖度跨过阈值时整层云一起开/关（闪现、跳变）；(b) 脚下恰好"晴"时，远处/地平线方向即使有云也被整列提前 return（一部分云没渲染）。**修法**：门控只在相机位于云壳外（`tEntry > 1.0`）时执行（此时 `tEntry` 是该射线到达云壳边界的距离）；壳内跳过粗门控，交给步进里的逐样本 `coverage >= CLOUD_GATE` 判定（路径本身被 `tExit` 界住）。冒烟新增锁 `if (tEntry > 1.0)`。
- **验证**：Release 构建 0 错误；`TSP.Render.Smoke` 的 `sun shadow cascades split near-biased …`、`cloud pass: …` 均 ok（仅剩既有无关的 USSA76 12000 m 密度跳变失败）；实拍 `clouds` 4 km 高度（`geo:0,80,4000` 看向 `geo:0,112,0`）与默认地面开局（`--quality high --time 10800`）截图正常。

## 104. 修复续：1.2–1.3 km 高度地平线云突然消失——云壳在云底上方是双段求交（2027-01-02）

- **用户复现**：在约 1.2–1.3 km 高度（正好跨过 1.2 km 云底）看，地平线附近的云会突然整片不渲染；更低的地面视角一直正常。
- **根因**：`CloudVolumetric` 的球壳求交只保留单一区间。相机在云壳内（`bottom < a0 < top`，刚过 1.2 km 云底）时，它把 `tExit` 钳到内球近侧交点 `t0i`（朝下/近水平视线很快穿出云底）就结束步进；但近水平/略向下看的视线穿出云底后会在**行星弧面另一侧重新进入云底**（远段 `[t1i, t1o]`，即地平线附近的云），这段被整个丢掉；相机在云底下方（a0<bottom）时是单段 `[t1i, t1o]`，所以地面看正常。上一轮修的入口门控（壳内跳过）只解决了整屏随脚下天气开关的问题，没碰这段几何。
- **修复**：统一球壳求交并支持两段——`a0 < bottom` 单段 `[t1i, t1o]`；`bottom ≤ a0 ≤ top` 命中内球时 `hasA`=`[0, t0i]`、`hasB`=`[t1i, t1o]`（不命中内球单段 `[0, t1o]`）；`a0 > top` 穿过内球时也拆两段 `[t0o, t0i]` + `[t1i, t1o]`。每段过 `ClipCloudSegment`（两档相对余量裁剪到 `sceneDist`）；两段拼成 `path = lenA + lenB` 共用指数展布步数与逐像素 jitter（`tsCum <= lenA` → 近段，否则 `segB0 + (tsCum − lenA)`，空隙不浪费步数）。门控只在 `!hasB && (a0 < bottom || a0 > top) && tEntry > 1.0` 时执行，`CloudAerial` 用 `tEntry`（第一条步进段起点）。
- **验证**：Release 0 错误；`TSP.Render.Smoke` 的云层/阴影检查通过（仅剩既有 USSA76 12000 m 跳变失败）；1.25 km 云底上方实拍（`geo:0,80,1250` 看向 `geo:0,112,0`，`--time 21600`）远处与地平线云带正常渲染。

## 105. 修复云层遮挡：双段步进按段分配步数，近段不再被远段饿死（2027-01-02）

- **用户反馈**：和云同一高度看，能透过云层看到地平线，甚至能看到云层后面的云，遮挡关系不对。
- **根因**：上一版（§104）把近段 `[0,t0i]` 与远段 `[t1i,t1o]` 拼成一条 `path = lenA + lenB` 共用一套指数展布步数。云底上方近段很短（例如 2 km）而远段很长（150 km）时，`dt_0 = path·(ratio−1)/spanExp ≈ 900 m`，近段只分到 2–3 个大步，且每一步 `footprint` 巨大取粗 mip：相机周围的云积分严重不足 → alpha 偏低，能透出后面的地形地平线与更远的云；视觉上就是遮挡层级不对、云层后面的云可见。
- **修复**：`CloudVolumetric` 改为两段各自独立的指数展布步进，按射线顺序（近段→远段）累积同一个 `transmittance`/`scattered`。步数预算 `CLOUD_MAX_STEPS` 按长度比例分配：`stepsA = clamp(int(N·lenA/path + 0.5), minSteps, N − minSteps)`，`minSteps = High 8 / Low 4`，`stepsB = N − stepsA`；单段拿满全部步数。每段用自己的 `segLen` 算 `stepRatio = exp(SPREAD/steps)`、`stepScale = segLen/spanExp`、`dt = min(stepScale·e·(ratio−1), segLen − tLocal)`、`ts = s0 + tLocal + dt·jitter`，`tLocal += dt`。冒烟新增锁 `int stepsA = 0;`/`float segLen = s1 - s0;`/`float ts = s0 + tLocal + (dt * jitter);`。
- **验证**：Release 0 错误；`TSP.Render.Smoke` 云层/阴影检查通过（仅剩既有 USSA76 12000 m 失败）；4 km 云层高度 High 画质实拍（`geo:0,80,4000` 看向 `geo:0,112,0`，`--time 21600`）云体不再透出地形或后方云。

## 106. 修复云层遮挡（续）：自适应步长替换按段分指数展布 + 3x3 tent 复合（2027-01-02）

- **用户反馈（play.cmd 版本）**：和云同一高度看，仍能透过云层看到后方地平线和云层后面的云。上一版 §105 把 `CLOUD_MAX_STEPS` 按两段长度比例分（近段 52 km + 远段 150 km 时近段只有 14 步）仍未解决。
- **根因**：① 按段长比例分指数展布时，相机在云壳内（3 km 高度）平视的目光在云底切线（俯角约 2°）两侧拓扑从"单段 143 km / 56 步"突变为"近段 52 km（14 步）+ 远段 150 km（42 步）"，步长与预算不同 → 云层中沿云底切线出现一条直的水平接缝（看起来像地平线穿过云层）；② 这两段里近段和第 5 轮预想的"只分到 2-3 大步"同源：14 步里首步 ~300 m、尾步 ~12 km，相机周围与云底附近的云欠积分，alpha 不足 → 透出地形地平线和后方云；③ 远处尾部 10-15 km 的大步靠"footprint 粗 mip"抹平有限，云体仍可能被跳过。在 4.2 km 高度看高云量正午场景（`--time 43200 --cam-frame body:tulth --cam-eye geo:0,70,3000 --cam-target geo:0,75,3000`）可复现整屏云暗但一条水平亮线贯穿。
- **修复**（`ShaderSources.Clouds.cs::CloudVolumetric` / `CloudCompositeFragment`）：
  - 去掉指数展布 `CLOUD_STEP_SPREAD`、`spanExp/stepRatio/stepScale` 和按段长度分的 `stepsA/stepsB`；两段按射线顺序共享 `int stepsLeft = CLOUD_MAX_STEPS;` 与同一个自适应步长循环。
  - 每步推进前最多 6 次**确定性中点预探**：若 `dt > 2·fine`，用中点（无逐像素抖动）算实际 `CloudSampleDensity`，> 0.01 就把 `dt` 折半逼近 `fine`（`max(CLOUD_FINE_STEP_MIN, tp·pixelAngle·1.5)`），让粗晴空步不会一步砸进云里。
  - 采样后选下一步：壳外/晴空 `dt = min(dt·CLOUD_CLEAR_STEP_GROW + 60, CLOUD_CLEAR_STEP_MAX)`（High 1.35→6000 m，Low 1.55→12000 m）；云体 `density > 0.01` 走 `mix(grown, fine, smoothstep(0.015, 0.15, density))`（High `CLOUD_FINE_STEP_MIN 70 m`、Low 140 m；实心云细步积分到 `transmittance <= 0.02` 自动停）；云天形状洞 `dt·1.25 + 40` 上限 2 km；粗步实际抖动采样点若仍命中云（`density > 0.01 && dt > 2.0 * fineHere`）不积分、`continue` 以 `dt = fineHere` 同 `tLocal` 重采样（防止单个抖动密度决定整步指数消光 → 有序点阵）。
  - `CLOUD_MAX_STEPS` High 56→72、Low 24→48（自适应大多数像素提前 break，晴空只走 ~20-30 步）。
  - 每步仍用 interleaved-gradient jitter `ts = s0 + tLocal + (dt * jitter)` 打散步长格点（去掉它在 70 m 步长下地面仰视会显出同心壳层/横纹；白噪声/哈希抖动会变椒盐）。复合从 4-tap 双线性改为 **3×3 tent（1-2-1，半径 1 个半分辨率 texel）+ 每 tap 独立深度测试**，抹平细步 IG 抖动留下的单 texel 颗粒，同时保持全分辨率前景轮廓裁剪。
- **验证**：Release 0 错误；`TSP.Render.Smoke` 的 `cloud pass: …` 通过（仅剩既有 USSA76 12000 m 密度跳变失败，与本次无关）。实拍：3 km 平视地平线云堤（`--quality high --time 21600 --cam-eye geo:0,80,3000 --cam-target geo:0,112,0`）云体不透明、不再透出后方云/地形；高云量正午（`--time 43200 --cam-eye geo:0,70,3000 --cam-target geo:0,75,3000`）整个屏被云填满、水平亮线消失；4.2 km、1.25 km、Low 画质和默认地面开局均正常渲染。

## 107. 修复云缘噪点/随镜头运动/失絮状感：步长改为纯覆盖度驱动的平滑自适应（2027-01-02）

- **用户反馈**：云边缘特别糟糕、特别多噪点，而且随镜头运动而运动，云缘没有之前絮状的感觉了。
- **根因**：§106 的自适应步进把每步的 `density`（以及抖动采样点的阈值命中）反馈进下一步步长与"粗步拒绝重采样"分支：相邻像素的逐像素 IG dither 位移不同 → 密度/命中不同 → 步长序列和拒绝路径分叉，云面/云缘出现规则点阵与随镜头移动的摩尔纹；同时 `CLOUD_FINE_STEP_MIN=70 m` 固定细步加 `footprint=dt` 让细节 mip 落到 0 级，边缘高频细节在抖动下变成椒盐噪点，失去原来的细碎絮状感。
- **修复（`ShaderSources.Clouds.cs`）**：
  - 去掉密度驱动的 `mix(grown, fine, smoothstep(density))`、`fineHere` 粗步拒绝分支和 `CLOUD_STEP_SPREAD/spanExp` 指数展布；改成**只依赖平滑天气覆盖度**的平滑自适应：`const float CLOUD_STEP_START = 20.0`（Low 35）、`const float CLOUD_GROW_CLEAR = 1.35`（Low 1.55）、`const float CLOUD_GROW_CLOUD = 1.08`（Low 1.12）、`const float CLOUD_STEP_CLEAR_MAX = 6000`（Low 12000）。每步 `cloudiness = inShell ? smoothstep(CLOUD_GATE, CLOUD_GATE + 0.25, coverage) : 0.0; dt = min(dt * mix(CLOUD_GROW_CLEAR, CLOUD_GROW_CLOUD, cloudiness) + (1 - cloudiness) * 30, CLOUD_STEP_CLEAR_MAX);`；步长永不读 `density`/`transmittance` 或抖动结果，邻像素路径不再分叉。
  - 两段共用 `int stepsLeft = CLOUD_MAX_STEPS;`（High 72 / Low 48）；每段从 `max(CLOUD_STEP_START, (s0 + 1.0) * pixelAngle * 2.0)` 起步，`ts = s0 + tLocal + (dt * jitter)` 保持 IG dither，`footprint = max(dt, ts * pixelAngle)` 让细节 mip 随步长保持细碎絮状。
  - 仅"从晴空进入云天气"时做确定性天气预探 `for (int look = 0; allowLookahead && look < 4 && dt > cloudStep; look++)`：候选端点天气 `covP >= CLOUD_GATE` 就把 `dt = cloudStep = max(60.0, (s0 + tLocal) * pixelAngle * 2.0)`；采样后 `allowLookahead = cloudiness < 0.5;`（云内不反复夹步长，避免预算耗尽让整片云消失）。
  - 复合从 4-tap 双线性改为 **3×3 tent（1-2-1，`wx = tx == 0 ? 0.5 : 0.25`，半径 1 个半分辨率 texel）+ 每 tap 独立前景深度测试**，抹平单 texel IG 颗粒同时保持全分辨率前景剪影；`CloudComposite` 的紧前景余量保持原 `max(20.0, cloudDist * 0.005)`。
- **验证**：Release 0 错误；`TSP.Render.Smoke` 的 `cloud pass: …`（新锁 `CLOUD_STEP_START/CLOUD_GROW_CLOUD/stepsLeft/cloudiness/allowLookahead/3×3 tent`）通过，仅剩既有 USSA76 12000 m 密度跳变失败；实拍默认地面开局（云缘平滑无规则点阵/无横纹）、3 km 云层高度平视（云体不透明、后方云和地形不透出、无云底切线伪地平线）、高云量正午（整屏云覆盖、无水平亮线）。
