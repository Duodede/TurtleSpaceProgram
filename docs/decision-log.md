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
