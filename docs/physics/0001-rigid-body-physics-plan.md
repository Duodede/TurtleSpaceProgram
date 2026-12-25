# 0001 刚体物理系统完善计划（v1，首轮已实施）

- 状态：**首轮已实施**（2026-12-25；`dotnet build TSP.slnx` 通过，0 警告 0 错误；沙箱内 testhost 被拦截，测试未执行）
- 关联：`AGENTS.md` §3.5 / §8、`docs/decision-log.md` §12「地面接触改用 BepuPhysics」、§41「天体自转」
- 范围：`TSP.Core`（主体）、`TSP.Viewer`（时间推进与生命周期）、`TSP.Render`（**不动**）
- 三个要求：**固定物理帧**、**自然的刚体碰撞**、**为空气动力学打基础**

---

## 0. 一句话结论

三件事不要分三次造：它们是同一条链上的三层。

1. **一个固定的物理 tick（1/120 s）+ 一个统一的受力累积器**，把现在散在 `Program.cs`、`Vessel`、`BepuContactWorld` 里的三套时钟/三套积分收成一条 `AdvancePhysics` 步进；
2. **把 Bepu 从"整船单盒 + 62.5 m 粗网格 + 径向反弹补丁"升级成"真实湿质量属性 + 零件复合凸体 + 分块地形 + 接触点恢复/摩擦 + 连续碰撞"**；
3. **把大气模型、空气相对速度、受力点接口放进 Core**，并定义 `OnRails / LocalFlight / LocalContact` 三段模拟域——以后写空气动力学只需要加一个"力源"，不用再改时间步、积分器、碰撞或 Viewer。

原则不变：一次只落一个阶段，每阶段 `scripts\build.cmd` + `scripts\run-tests.cmd` 全绿；Core 保持无 GPU 可跑；渲染器不认识玩法概念。

---

## 1. 现状盘点（以当前代码为准）

### 1.1 时间推进：现在没有统一的物理帧

| 位置 | 当前做法 | 问题 |
| --- | --- | --- |
| `Program.cs` 主循环 | `advance = min(frameSeconds, 0.1) * effectiveScale`，`simTime += advance`，再 `vessel.SyncTo(system, simTime)` | 模拟时间随渲染帧长走；帧抖动直接变成物理步长抖动 |
| `Vessel.SyncTo` / `AdvanceBurn` | `PhysicsStep = 0.05` s；循环 `step = min(0.05, target - _clock)`，RK4 | 固定 50 Hz 不是 `AGENTS.md` §8 写的 1/120；每帧末尾会出现一个任意短的尾巴步 |
| `Vessel.AdvanceSurface` | 外层同样 `min(0.05, target - _clock)` → `StepSurfacePhysics(dt)` | 外层 dt 随帧变化 |
| `BepuContactWorld.Step(dt)` | 内部再重采样：`fixedStep=1/60`，`steps=Clamp(Round(dt/fixedStep),1,16)`，`step=dt/steps` | **Bepu 实际步长 = f(渲染帧)**；不是固定步长，接触解算与帧率耦合 |
| 姿态推进 | 滑行/无求解器时 `Program` 调 `vessel.StepAttitude(frameSecondsForControl)`（**真实帧时间**）；点火时在 `StepPhysics` 里按 0.05 推进；地面/求解器时按外层变 dt 推进 | 同一个姿态系统有**三种时钟**；违反"时间可以加速，物理不能变" |
| 时间加速 | 地面/物理模式锁 1x，点火最高 5x，节点前 10x/1x | 规则本身合理，但底层步进不是固定 tick，锁定只是压小了误差 |
| 插值 | 渲染直接读 `StateAt(simTime)` 的最新物理状态 | 固定 tick 与显示器刷新不整除时会抖；没有 prev/current 状态对 |

**结论**：`AGENTS.md` §8 的"模拟固定步长（1/120 s）+ 固定系统顺序"目前只是文档约定，代码没有兑现。

### 1.2 碰撞与刚体：能落地，但离"自然"还有距离

**几何与质量**

- 碰撞体是**整船一个盒子**：`BepuContactWorld` 构造时 `Box(hullWidth, hullHalfHeight*2, hullWidth)`；Viewer 传 `hullWidth: 2.4`，而零件直径是 3.0 m；盒高用 `-LowestContactOffset` 对称放置，默认装配干质心 5.89 m → 盒顶约在船底上方 11.78 m，真实船顶 13.2 m，**头锥上段不在碰撞体内**。
- 刚体惯量有两套：Bepu 用 `Box.ComputeInertia(mass)`，`Vessel.Inertia` 用零件圆柱堆叠（`InertiaTensor.FromAssembly`），两者形状与数值都不一致；离轨姿态用后者、贴地接触用前者，切换时动力学不连续。
- 质心有干/湿两套：`VesselAssembly.CenterOfMassHeight` 只算干重；`PlaceOnSurface` 与 `LandingGear.Build` 用它，而 `Inertia.FromAssembly` 用含推进剂的湿质心。默认装配满油时：干质心 5.89 m、湿质心 5.68 m，**差 0.21 m**。落地基准与接触点相对的是干质心。
- 推进剂消耗后，Bepu 刚体的质量/惯量/质心在 `Rebuild` 之后就不再更新（`_mass` 固定）；地面燃烧时质量账与动力学脱节。
- 碰撞形状里没有零件概念：不存在"喷管边缘先着地 → 产生局部力矩"的天然翻倒；`LandingGear` 的 96 个圆环采样点只用于 `ProbeSurface`（状态判定），不参与 Bepu 接触。

**地形与接触**

- 碰撞地形是**落脚点切平面网格**：`Cells=96`、`Extent=3000 m` → 格距 **62.5 m**，船宽只有 2.4~3.0 m。坡度/凸起在 62.5 m 尺度上被抹平，落地手感靠的是近似地面。
- 船偏离网格中心 > 60%（1800 m）时同步 `Rebuild`，实测一次约 **50 ms** 卡顿；且边界是切平面近似，与远处高度场有接缝高差。
- 接触回调里 `speculativeMargin = float.MaxValue`；材质统一 `friction=0.9`、`MaxRecoveryVelocity=10`、`SpringSettings(60,1)`，没有按材质/零件区分。
- Bepu v2 没有恢复系数（`PairMaterialProperties` 只有摩擦、恢复速度上限、弹簧），弹性靠 `ApplyBounce`：只在接触前把**径向**速度按 0.30 反向。它用的是天体径向 `_centerDirection`，不是接触法线；也不含角速度在接触点的贡献——斜撞/头锥先着地时反弹方向与转动都不对。`_bounceArmed` 防重复弹起是必要的补丁，但模型不是物理的。
- 高速穿模：没有连续碰撞检测；文档已记录 >1 km/s 贴地可能隧穿。Bepu 2.4 实际自带 `ContinuousDetection`（`Continuous(...)`），当前未启用。
- 只有单刚体：没有多刚体世界、碰撞层、接触事件出口。`Vessel.ContactSolver` 是反向指针，生命周期由 Viewer 手写（创建/重建/释放/换星重建）。

**层的耦合**

- `Vessel` 同时承担轨道、点火、姿态、接触、落地判定的全部逻辑（约 2250 行），`Program.cs` 还负责 `RebuildSolverInBodyFrame` 和求解器何时挂/摘；测试只能通过 `Vessel.SyncTo` 间接驱动。这对"加气动力"是最大阻力。
- `--no-bepu` 保留旧的自研弹簧-阻尼路径，两套接触物理都要维护（`SurfaceContactTests` 守着）。

### 1.3 空气动力学：目前为零，但渲染侧已有一条大气曲线

- Render 侧 `SkyModel.DensityRatio(h)`（指数，`DensityScaleHeight = 8 km`）、`PressureAtAltitude` 服务于天空散射和尾焰；Viewer 用 `vessel.Body.Id == "tulth" ? 1 : 0` 给表面密度系数。**Core 里没有大气概念**：没有密度（kg/m³）、声速、气压、风/随转气流。
- 没有统一受力/力矩接口：重力在积分器里、推力在 Bepu 分支里直接 `Velocity += thrust/m*dt`、控制力矩 `ApplyAngularImpulse`、反弹直接改速度。除 gimbal 外，力基本作用在质心；没有"在某个世界点加力 → 自动产生绕质心力矩"的通用通道。
- 没有 `LocalFlight` 域：不点火、不贴地的下落物体一直走解析轨道，只有穿过地表 `TryEnterSurface` 才进物理——**大气阻力在现有架构里没有可以作用的窗口**。
- `PartDefinition` 注释仍写着"形状只影响渲染，不影响物理"，没有迎风面积、阻力系数、压心等数据。

---

## 2. 目标架构

### 2.1 新的 Core/Physics 模块

| 文件（新增/改造） | 职责 | 关键约束 |
| --- | --- | --- |
| `Physics/FixedTick.cs` | `FixedDt = 1.0 / 120.0`；tick 计数、余量、插值 alpha、每帧最大追赶 tick 数 | 纯值类型；无分配；所有物理模式唯一 dt 来源 |
| `Physics/MassProperties.cs` | 由 `VesselAssembly + PropellantMass` 算：总质量、**湿质心**、体坐标系惯量（X/Z 横向、Y 轴向） | 与 `InertiaTensor.FromAssembly` 同一套公式；UI、Bepu、气动共用 |
| `Physics/ForceAccumulator.cs` | 每 tick 清零；`AddForce(worldPoint, force)`、`AddTorque(worldTorque)`（体/世界约定写死一种）、`AddBodyForce` | 输出净力 + 绕质心净力矩；所有力源只写它，不碰刚体速度 |
| `Physics/AtmosphereModel.cs` | 天体大气参数 + `DensityAt(altitude)` / `PressureAt` / `SpeedOfSoundAt` / `AirVelocityAt(body, r)` | Core 权威；与 Render `SkyModel` 用同一组常量，golden 测试锁住 |
| `Physics/AirData.cs` | 某 tick 的空气状态快照：ρ、p、q、Mach、相对气流 `v_rel`、海拔高度 | 值类型 |
| `Physics/VehicleGeometry.cs` | 由装配体生成：各零件局部包围几何、迎风面积、压心、外接半径、复合碰撞体描述 | 供 Bepu 复合体与未来气动共用 |
| `Physics/LocalContactWorld.cs` | `BepuContactWorld` 的演进：多刚体句柄、零件复合凸体、分块地形、接触事件、CCD、固定步 `StepFixed()` | 不依赖 `Vessel`；不认玩法 |
| `Physics/LocalPhysicsStep.cs`（或并入 `Vessel`） | `LocalFlight` 的固定 tick 双精度积分（重力+累积力）；与接触世界共用 ForceAccumulator | headless 可测 |
| `Physics/Aerodynamics.cs`（**只预留接口**） | `IAerodynamicModel.Accumulate(in AeroContext, in VehicleGeometry, ref ForceAccumulator)`；默认 `NoAerodynamics` | 本计划只落接口与空实现，不落具体阻力模型 |

### 2.2 每 tick 的固定顺序（架构契约）

```
FixedDt = 1/120 s
每个 tick：
  1. 采样控制输入（Control / SAS / 油门按当前 tick 状态计算）
  2. 清空 ForceAccumulator
  3. 力源（固定顺序，全部经 ForceAccumulator）：
       重力（质心）/ 发动机推力（安装点，含 gimbal 偏转与力矩）/ 姿控力矩
       [未来] 气动力：Atmosphere → AirData → IAerodynamicModel → AddForce(压心世界点, F)
  4. 推进：
       LocalFlight（离地>阈值、无接触）：双精度积分器用 ForceAccumulator 推进 position/velocity/orientation/angularVelocity
       LocalContact（近地接触气泡）：ForceAccumulator 转成体固连系净力/净力矩交给 Bepu，Bepu.StepFixed(FixedDt)
  5. 读回状态；推进剂消耗 → 更新 MassProperties（Bepu 同步 SetLocalInertia / 必要时更新复合体偏移）
  6. 状态判定：落地/起飞、大气进入/离开、SOI；记录 prev/current 状态供渲染插值
```

**硬约束**

- 任何一步只能推进 `FixedDt`；不允许 `min(PhysicsStep, target - clock)` 这类变步。
- Bepu 不再内部按 dt 重采样；`StepFixed()` 固定 `Simulation.Timestep(1/120)`。
- 所有力（接触力由 Bepu 内部约束产生除外）必须经过 `ForceAccumulator`；积分器不直接认识推力/气动/重力细节。
- 每 tick 零托管分配（`ForceAccumulator`、`AirData` 等均为 struct；力源列表预分配）。

### 2.3 三段模拟域与切换

| 域 | 进入条件 | 推进方式 | 接触 | 时间加速上限 |
| --- | --- | --- | --- | --- |
| `OnRails` | 滑行、不在点火、不在接触气泡、空气密度可忽略 | 解析开普勒，任意时刻求值 | 无 | 1e7 |
| `LocalFlight` | 点火中 **或** 空气密度 > 进入阈值（默认 ρ > 1e-4 kg/m³，Tulth 约 75 km） | 固定 tick 双精度积分 + ForceAccumulator | 无或有 | 5x（当前点火上限） |
| `LocalContact` | 净空/接触距离进入气泡（默认 AGL < 2 km，带迟滞） | 固定 tick；Bepu 解接触并积分刚体 | Bepu 复合体 vs 分块地形 | 1x（沿用现状） |

- 切换必须携带完整状态（位置、速度、姿态、角速度、轮动量、剩余推进剂），只换推进器不重置状态；切换后 `RefitOrbit`。
- 离开条件带迟滞（例如离开大气在 ρ < 1e-5 ≈ 94 km；离开接触气泡沿用当前"净空 > 2 km 且非接触/径向速度向上"）；状态日志各打一行。
- 姿态的例外只说一次：**无外力的 `OnRails` 滑行段**保留按帧实时积分的 SAS 预对准（它不参与轨迹，只影响进入物理域时的初值）；**一旦进入 `LocalFlight` / `LocalContact`，姿态完全归固定 tick**。这样 1x 与 5x 点火轨道一致，也保留高 warp 下节点前自动对准的操作手感。进入物理域时把当前姿态/角速度快照为初值。

### 2.4 插值与对外读数

- 每个物理根对象保存 `PreviousState` / `CurrentState`（位置、姿态、线速度、角速度）与 `TickTime`（当前 tick 时刻）/ `Remainder`（距下一 tick 的余量）。
- 渲染与 HUD 用 `PresentationStateAt(simTime)`：`alpha = 1 - Remainder/FixedDt`，位置/速度线性插值、姿态 slerp；最多落后 1 tick（8.3 ms）。
- 控制、SAS、SOI、落地判定、测试断言用**最新 tick 状态**，不读插值状态。
- 现有 `StateAt(time)` 保持签名；sliding 仍解析；物理域在 tick 对齐时刻返回 tick 状态、对齐之间返回插值（现有测试都在 0.05 s 的整数倍上取，而 0.05 × 120 = 6，正好落在 tick 上）。

---

## 3. 分阶段实施

每个阶段单独可构建、可测试、可回滚。

### 阶段 P0 — 地基：固定常量与纯数据（不改行为）

**做什么**

1. 新增 `PhysicsConstants.FixedDt = 1.0/120.0`、`FixedTickClock`（推进/取余/alpha）。
2. 新增 `MassProperties`，把"湿质心 + 惯量"从 `InertiaTensor.FromAssembly` 抽成统一入口：`MassProperties.FromAssembly(assembly, propellantMass)`；`Inertia` 改为复用它。
3. 新增 `ForceAccumulator`（纯数学，含 `AddForce(point, force)` → 净力 + `r×F` 力矩，单位测试）。
4. 新增 `AtmosphereModel`（Tulth：ρ0=1.225 kg/m³、p0=101325 Pa、H=8000 m、T0 由 p0/(ρ0·R) 反算、γ=1.4、R=287；Tunar/Tolar：ρ0=0）；给 `CelestialBody` 增加大气参数（默认真空）；Viewer 里把 `body.Id == "tulth" ? 1 : 0` 改成读 `body.Atmosphere.SurfaceDensityScale`。
5. `AirData` 值类型与 `AtmosphereModel.Sample(body, position, velocity, time, meanRadius)`：按参考球面（`terrainSurface.MeanRadius`，无地形时 `Body.Radius`）算高度，**不用 AGL**（与 §3.8 天空口径一致）；`v_rel = v − Ω×r`（随转大气，风场暂时为零）。

**验证**

- 新测试：`MassPropertiesTests`（默认装配干/湿质心分别 5.890 / 5.685 m、惯量正定、推进剂变化单调）、`ForceAccumulatorTests`（偏心力的力矩、合力为零只有力偶）、`AtmosphereTests`（h=0/8/50/100 km 密度、声速、相对气流在赤道 = 0 当 v = Ω×r）。
- golden 表：Core `AtmosphereModel.DensityRatio(h)` 在 [0, 8k, 20k, 50k, 100k] 的比值写死测试；同时在 `TSP.Render.Smoke` 给 `SkyModel.DensityRatio` 加同一张表的断言（两边不能互相引用，靠同一组 golden 对齐）。

**明确不做**：不切换任何现有推进路径；`MassProperties` 先只增不改调用方。

---

### 阶段 P1 — 固定物理帧（要求 1）

**做什么**

1. **统一 `AdvancePhysics(target)`**：合并 `AdvanceBurn` / `AdvanceSurface` / `AdvanceFreeFlight` 为一条固定 tick 循环；`_clock` 只在 tick 边界前进；余量留在时钟里，不再产生"帧尾短步"。
2. **Bepu 固定步**：`BepuContactWorld.StepFixed()` 去掉 `Round(dt/fixedStep)` 重采样，固定 `Timestep(FixedDt)`；`Vessel` 把它放进 tick 循环。`SolveDescription` 维持 `substepCount:1`、`velocityIterationCount` 调参（先 12，测性能后决定是否 8）。
3. **点火积分进 tick**：RK4 或半隐式固定步（推荐先用现有 RK4 逻辑换固定 dt，对比精度后再决定是否降阶）；最后一步不缩短 dt，改成**按剩余 Δv 比例缩放本 tick 推力/质量流**，保证"记账 = 动力学"且总步长仍是 `FixedDt`。
4. **姿态归属**：`IntegrateAttitude` 只在 tick 内调用；删掉 `Program.cs` 中物理模式下的 `StepAttitude(frameSecondsForControl)` 调用；滑行段保留实时预对准例外（§2.3）。SAS 目标每 tick 重算（方向类模式、节点跟踪）。
5. **插值与读数**：`PreviousState/CurrentState`、`PresentationStateAt`；渲染提取与 HUD 改读插值；控制/判定读最新 tick 状态。
6. **Viewer 配合**：`effectiveScale` 规则不变（接触 1x、点火 ≤5x、节点前降速）；`simTime` 仍由 Viewer 推进，但物理只消费"目标时刻"，**不再信任 frameSeconds 作为物理 dt**。单帧最大追赶 tick 数上限（例如 48 tick = 0.4 s）防止长时间卡顿后螺旋追帧；超限时丢弃多余模拟时间并记一行日志。
7. **切换与入口**：进入物理域时把 `_entryTime` 定在目标时刻，tick 从此累加；保证 `SyncTo(t)` 的结果只由目标时刻序列决定，与帧怎么切无关。

**验证**

- 新增 `FixedTickTests`：
  - 同一初态（地面静置 10 s、10 m 落体、点火 1 s）用三种帧切法（0.0167 / 0.05 / 0.1 s 调 `SyncTo`）推进相同总时间 → 最终位置/速度/姿态差在浮点容差内（同一进程内建议 ≤1e-9；不做跨 CPU 位一致承诺）。
  - Bepu 实际步数 == 预期 tick 数（`StepCalls` 与 `FixedDt` 对得上，`StepCalls` 不再受帧切法影响）。
  - 同一节点点火在 1x 与 5x 实际倍率下，结果一致（现有"时间加速不改物理"契约）。
  - 固定 tick 下 `BepuContactTests`、`LandingBounceTests`、`TiltLandingTests`、`GroundPhysicsModeTests`、`SurfaceContactTests` 全过（必要时只调容差并记录原因）。
- 手动检查：`scripts\run-viewer.cmd` 地面 600 帧无抖动、无 `error`；`--burn` 的结果与旧版差 < 容差。

**风险 / 回滚**

- 120 Hz 对 50 Hz：点火积分步数 ×2.4，单帧仍远低于预算（测量 `SyncTo` 耗时并记录）；接触弹簧参数随 dt 变，需重新调 `SpringSettings`（P2 一起做）。
- 若固定 tick 造成某些轨道测试超差：先比"固定 1/60 vs 1/120"的数值收敛，不回到变步；容差与物理步长要分开看。
- 回滚点：P1 单独一个提交，旧路径通过一个临时开关保留到 P1 验证完。

---

### 阶段 P2 — 自然的刚体碰撞（要求 2）

#### P2a 真实刚体 + 零件复合碰撞体

- **统一质量属性**：`Vessel` 的 `MassProperties` 成为唯一来源（质量、湿质心、惯量）；`PlaceOnSurface`、`LandingGear`、Bepu `BodyInertia` 全部改用它。默认装配的 0.21 m 干/湿质心差消失。
- **复合碰撞体**：由 `VehicleGeometry` 为每个零件生成凸形状并放进 `CompoundBuilder`：
  - 圆柱 / 扁柱 → `Cylinder`（沿零件轴）；
  - 发动机倒锥 → 凸包或两段 `Cylinder` 逼近（喷管口必须保留边缘）；
  - 头锥卵形 → 旋转凸包（若干环采样点，顶半径 ≥ 0.06 m）。
  - 子形状偏移按"装配体原点 → 湿质心"换算；复合形状自带每零件局部变换，天然得到"局部先着地 → 局部力矩"。
- **Bepu 惯量不再用 Box.ComputeInertia**：用 `MassProperties.Inertia`（体轴对角：X/Z=Transverse、Y=Axial）构造 `BodyInertia`；质量变化时 `BodyReference.SetLocalInertia` 热更新，不重建求解器；推进剂消耗使湿质心位移 > 0.01 m 时重建复合形状偏移（只在燃烧且接触时触发，按阈值节流）。
- **碰撞参数清理**：`speculativeMargin` 从 `float.MaxValue` 改为有界值（按速度与 `FixedDt` 估计，例如 0.05~0.5 m，且由 `ContinuousDetection` 兜底）；`BodyActivityDescription` 设置睡眠阈值（例如 0.02 线性/角速度）与最少 tick 数，并在施加推力/控制力矩/外部力时显式唤醒。
- **连续碰撞**：Bepu 2.4 的 `ContinuousDetection.Continuous(sweepConvergenceThreshold, minimumSweepTimestep)` 用在飞船上（`CollidableDescription`）；地形静态不变。验收：300 m/s 法向撞固定斜坡不穿模；1000 m/s 场景记录为已知边界（若仍穿则进入 P2c 子步守卫）。

#### P2b 接触地形：分块 + 高分辨率

- 放弃"整个 6000 m 网格 96×96 同步 Rebuild"：
  - **碰撞瓦片**：以体固连系球面方向划分瓦片（每片 16×16 格），按距船距离选 LOD：近区（约 ±64 m）格距 ≤ 1.5 m、中区（约 ±512 m）8 m、远区（约 ±3 km）64 m；每片独立 `Static`，以 `(天体, 瓦片坐标, LOD)` 缓存。
  - 瓦片内顶点用与 `TerrainSurface.RadiusAt` 完全一致的球面方向求半径；**相邻瓦片共享边必须用同一组方向**（复用边界采样函数），避免接缝高差。
  - 船移动超过阈值/换 LOD 时只增删边缘瓦片（每帧最多 1~2 片），不再 50 ms 一次性重建；目标单帧地形碰撞准备 ≤ 5 ms（需实测记录）。
  - 保留 `Extent`/`Cells` 作为测试可调参数或兼容构造入口；`BepuContactTests` 用的平面表面走同一套采样。
- 说明：`RadiusAt` 仍是碰撞真值；远景视觉用滤波高度（§3.6）的差异维持现状，不混用。

#### P2c 接触响应：摩擦、恢复、接触事件

- **材质**：`SurfaceMaterial { Friction, Restitution }`（默认岩石/土壤 friction 0.8~0.9，restitution 0.1~0.2；零件先按统一船体材质，接口留按零件覆盖；水面/沙地以后由地表分类扩展）。
- **恢复系数**：删掉"径向反向"的 `ApplyBounce`。改为**带接触点的恢复冲量**：
  - 在每个 tick 的接触事件阶段（`INarrowPhaseCallbacks.ConfigureContactManifold` 已能拿到流形；或在 PreStep 前按上一 tick 接触点）找出接近速度最大的接触点，法向取真实接触法线 `n`，按
    `j = −(1+e)·(v_rel·n) / (1/m + n·((I⁻¹(r×n))×r))`
    在接触点施加一次法向冲量（只对足够大的接近速度，静置不触发；`_bounceArmed` 逻辑被"每接触只冲一次"取代）。
  - 这样斜撞会同时得到线速度与角速度响应（头锥先着地会把船转起来），不再是径向弹球。
  - 若需要更贴 Bepu，可用 `ContactConstraintAccessor` 读取解算后的接触数据做后处理；先在 P2c 用手动冲量实现并测稳，再决定是否上 accessor。
- **摩擦**：Bepu 的库仑摩擦系数由 `SurfaceMaterial.Friction` 给出；验证 30° 坡静置、50° 坡滑落、斜坡滑落速度与实测一致（现有 `TiltLandingTests` + 新坡面测试）。
- **接触事件**：每 tick 收集 `ContactEvent { 位置, 法线, 法向相对速度, 是否首次接触, 冲量估计 }` 到预分配缓冲；Vessel 暴露只读快照给 Viewer/日志/测试（后续音效/尘土/损伤就接这里）。
- **接触求解调参**：`FixedDt=1/120` 下重调 `SpringSettings`（刚度与阻尼比），目标静置零漂移、落地不陷、醒来不抖；把"10 m 落体弹起高度、静置漂移、50° 坡滑落、侧翻"四组作为回归测试（现有 `LandingBounceTests`、`BepuContactTests`、`TiltLandingTests` 扩展）。

#### P2d 架构收口：从 Viewer 搬进 Core

- `BepuContactWorld` 演进为 `LocalContactWorld`：
  - 接受/创建刚体句柄（为以后多船/碎片留 N 体能力；本计划只接一艘）；
  - `AttachBody(Vessel)`/`SyncBody` 从 `Vessel.StepHysics` 内部完成，Viewer 不再写 `RebuildSolverInBodyFrame`、不再手管"何时挂/摘求解器"；
  - 删除 `Vessel.ContactSolver` 公共 setter 与 `Program.cs` 的 `lastGroundState` 分支（判断收敛到 Core，一个 `PhysicsRegime` 状态机出口）。
- `--no-bepu` 旧弹簧-阻尼路径：P2 验收通过后删除实现与 `--no-bepu` 开关（`SurfaceContactTests` 迁到新路径或删除重复用例）。若想保留一次性对照，最多保留一个提交的窗口，不进长期代码。
- 碰撞层/过滤位、多体接口先落最小结构（`CollisionGroup`/`BodyHandle`），**不做分离、对接、零件碎裂**（见 §5 不做清单）。

**验证（P2 总）**

- 几何/质量：湿质心与惯量在 `Vessel`、`LocalContactWorld`、`VesselAssembly` 三处读数一致（测试断言）；头锥顶面确实在碰撞体内（射线/包围盒断言）。
- 落地矩阵：10 m / 30 m 落体回弹高度（限制在合理范围，弹一次）；斜 45° 落地产生转动而非纯径向反弹；60°/80° 倾斜落地翻倒；30° 坡静置、50° 坡滑落；静置 10 s 水平漂移 < 0.5 m、速度 < 0.1 m/s（沿用现有阈值）。
- 高速：300 m/s 撞斜坡不穿；开启/关闭 `ContinuousDetection` 对比留档。
- 地形：瓦片接缝顶点逐点相等；移动穿过瓦片边界时位置连续、无瞬跳；单帧地形准备耗时日志。

---

### 阶段 P3 — 空气动力学基础（要求 3）

**目标**：不是把气动做完，而是让"下一份气动计划"只写一个 `IAerodynamicModel` 实现和一个力源注册。

1. **Core 大气权威与对齐**
   - `AtmosphereModel` 在 P0 已落；P3 补 `AirData.Sample` 的完整字段：`Density`（kg/m³）、`Pressure`（Pa）、`DynamicPressure`（0.5ρv_rel²）、`SpeedOfSound`、`Mach`、`AirVelocity`（世界系）、`RelativeAirVelocity`、`Altitude`（相对参考球面）。
   - 与渲染对齐：锁同一张 golden 表；`SkyDensityScale` 改为从 `CelestialBody.Atmosphere` 读；说明 Render 端仍是自己的 `SkyModel.DensityRatio`（分层约束禁止互引），改常量必须同时改两处并跑两组测试。
2. **飞行器几何 → 气动数据**
   - `VehicleGeometry` 输出（从 `VesselAssembly` + 当前推进剂质量）：
     - 各零件轴向区间、最大半径、迎风投影面积（轴向）、侧向面积、质心/压心（长度方向，相对湿质心）；
     - 整船参考面积 `ReferenceArea`、压心高度 `CenterOfPressureOffset`、外接半径；
     - 形状规则：圆柱/扁柱压心在几何中心；锥/倒锥/卵形按形状给默认压心位置与轴向/法向阻力系数占位值（`PartAero` 数据表，先只有数值，不参与力）。
   - `PartDefinition` 注释改为"形状同时用于渲染与物理几何"。
3. **物理模拟域收口**
   - 落 `PhysicsRegime` 状态机与切换条件（§2.3），`LocalFlight` 用固定 tick 双精度积分器 + `ForceAccumulator`；`LocalContact` 用 Bepu。两者外部的力源完全一致（同一份重力/推力/姿控，气动以后也一样）。
   - 大气入口阈值：进入 ρ > 1e-4 kg/m³（Tulth 约 75 km），离开 ρ < 1e-5 kg/m³（约 94 km）；`Scene`/Viewer 的 `SkyAltitude` 等口径不变。
   - 无推力大气下落物体会在 94 km 进入 `LocalFlight`，由固定 tick 演化；`TryEnterSurface` 只在 `OnRails` 段作为兜底，不再让大气内物体"瞬间撞地"。
4. **受力通道与气动接口**
   - 重力/推力/姿控/接触外力的施加全部换成 `ForceAccumulator`；Bepu 分支只把净力与净力矩转到体固连系传入。
   - 定义 `IAerodynamicModel` / `AeroContext { AirData, MassProperties, VehicleGeometry, time }`；默认 `NoAerodynamics`（零力），测试用 `ConstantForceModel` 证明：
     - 0 攻角气流下 `AddForce(压心, 力)` 产生正确线加速度与俯仰力矩（用解析值断言）；
     - 攻角下压心在质心前后得到稳定/不稳趋势（只测力矩符号与力臂，不测具体 Cd）。
   - `Vessel` 暴露调试读数（`AirData`、`Regime`、`TickCount`、`Forces.Magnitude`）；Viewer 面板可显示 q/ρ/Mach，验证不需要开渲染器。
5. **不落地的部分**：气动力数值（Cd/升力/激波/再入热流/风场/机身遮蔽）留给下一份 `docs/physics/0002-aerodynamics-plan.md`；本计划只承诺接口、数据、模拟域和空实现。

**验证**

- `AeroFoundationTests`：`AirData` 在 0/8/75/94/100 km 的 ρ/q/Mach；随转大气赤道静止相对风为 0；`ForceAccumulator` 偏心力矩 = r×F；`VehicleGeometry` 默认装配压心/参考面积与手工计算一致。
- `RegimeTests`：从轨道下降到 94 km 进入 `LocalFlight`、到 2 km 进入 `LocalContact`、上升离开；切换前后位置/速度/姿态连续（步前后差 ≈ v·dt）；切换时刻日志。
- 现有全部测试 + 渲染冒烟通过。

---

### 阶段 P4 — 收口、文档与性能

1. 删除旧路径（`--no-bepu`、`Vessel.StepSurfacePhysics` 非 Bepu 分支、`ApplyBounce`、`ContactSolver` 反向指针）与对应死代码；`Vessel` 只保留一个物理权威。
2. 更新 `AGENTS.md`：§2 Core 物理描述、§3.5 物理约定、§8 "固定 1/120 s" 与实际一致；补 `docs/decision-log.md` 一条（实现后再写，不提前填）。
3. 性能验收：
   - `FixedDt` 相关：无物理/纯轨道时 tick 开销为 0；点火积分单 tick < 0.1 ms（默认船，需实测）；地面接触单 tick < 1.5 ms（RTX 5060 本机实测并记录）；瓦片重建不出现 >5 ms 尖峰。
   - 托管分配：物理 tick 热路径稳态 0 分配（用 `GC.GetAllocatedBytesForCurrentThread()` 围绕 N tick 断言或记录，允许首次 JIT 的预热在循环外）。
4. 全量验证：`scripts\build.cmd`、`scripts\run-tests.cmd`（Core + 渲染冒烟）、`scripts\run-viewer.cmd` 地面/`--burn`/`--demo` 抽查；日志无 error。

---

## 4. 需求对照验收表

| 要求 | 交付物 | 判据 |
| --- | --- | --- |
| 1. 固定物理帧 | `FixedDt=1/120`、统一 `AdvancePhysics`、Bepu `StepFixed`、姿态进 tick、插值、追赶上限 | 不同帧切法同初态结果一致；`StepCalls` 与 tick 对应；1x/5x 点火轨道一致；地面/点火/大气三域共用同一 tick |
| 2. 自然刚体碰撞 | 湿质量属性统一、零件复合凸体、分块高精度地形、接触点恢复+摩擦、接触事件、CCD、多体接口 | 质量/惯量/质心三处一致；头锥/喷管可着地；10/30 m 落地、45° 斜撞、30°/50° 坡、60°/80° 翻倒、300 m/s 不穿模全部通过；静置无漂移；无 50 ms 重建卡顿 |
| 3. 气动基础 | Core `AtmosphereModel`+`AirData`、`VehicleGeometry` 气动数据、`ForceAccumulator`、`PhysicsRegime`、`IAerodynamicModel` 空实现 | Core 与 Render 密度 golden 表一致；赤道随转大气相对风为 0；力源偏心力矩解析通过；大气内下落物体自动进 `LocalFlight`；新气动只需新增一个力源实现 |

---

## 5. 明确不做（本计划边界）

- 不做 N 体引力、不做软体/绳索、不做结构应力/振动（`decision-log` §2 已砍）。
- 不做分离/对接/碎裂/多船碰撞逻辑（`LocalContactWorld` 只留体句柄与过滤位接口，真做时另开计划）。
- 不写空气动力学具体模型（阻力系数、升力、激波、再入热流、云/风场）；不实现再入加热。
- 不把 Bepu 换成自研求解器；不把整个轨道系统搬进本地物理域（`OnRails` 解析传播保留）。
- 不改渲染器、不动 `Engine/BRUTAL/`、不为了物理去改 `MeshVertex` / 渲染 `Scene`。
- 不承诺跨 CPU/跨编译器的逐位确定性；确定性承诺限定为"同一进程/同一构建、固定 tick 序列、固定系统顺序"。

## 6. 主要风险与对策

| 风险 | 影响 | 对策 |
| --- | --- | --- |
| 1/120 固定步改变现有点火/落地数值，测试阈值漂移 | 测试红、轨道差 | 先做 P0 的数值基准（记录旧结果与新结果的差）；容差只调有物理依据的项，每次改动写清楚 |
| 120 Hz 增加 CPU 开销（点火步数 ×2.4、Bepu 解算频率 ×2） | 帧率下降 | P1 先测 tick 耗时；Bepu 迭代次数、接触地形规模按实测调；物理只在 Local 域运行 |
| 复合凸体 + 分块地形导致 Bepu 广相/窄相成本上升 | 接触帧掉帧 | 地形瓦片 LOD + 远处粗网格；碰撞形状只用低面数凸包；`speculativeMargin` 有界；每 tick 只允许 1~2 片地形变更 |
| 恢复冲量实现不好会抖/爆能量 | 落地抖动、静置漂移 | 先只对首次接触且接近速度 > 阈值施加；用落地/静置/坡面三组回归锁；必要时退回 Bepu accessor 后处理 |
| 湿质心改变导致现有落地/倾斜测试的基准变化 | 测试红 | P0 先把 MassProperties 的数值测出来；P2 改调用方时逐项更新并解释（0.21 m 是修 bug，不是调参） |
| Core 与 Render 的大气曲线各自维护而漂移 | 天空/尾焰与气动不一致 | 同一组 golden 表锁定两侧；`CelestialBody.Atmosphere` 成为参数源；改常量必须同时改两处测试 |
| 固定 tick 与节点自动对准的 warp 操作冲突 | 高 warp 下无法对准/每帧数万 tick | 保持 `OnRails` 姿态预对准例外；物理域 warp 上限 5x + 单帧 tick 追赶上限；节点前降速规则保留 |
| 范围膨胀（一边做一边加气动力数值） | 模块久不落地 | 本计划 P3 只落空接口；气动数值单开 `0002` 计划；每阶段结束必须构建+全测试+日志记录 |

## 7. 建议执行顺序与提交粒度

1. **P0 一个提交**：纯新增类型 + 新测试 + Render golden 表；不改任何行为。
2. **P1 一个提交**：固定 tick 推进与 Bepu 固定步、插值、Viewer 调用调整；旧变步路径删除前先对比日志。
3. **P2a / P2b / P2c / P2d 各一个提交**：质量属性 → 地形瓦片 → 接触响应 → Core 收口；每步跑落地回归矩阵。
4. **P3 一到两个提交**：大气/几何/域 + 受力通道与接口；随后才单独开空气动力学计划。
5. **P4 一个提交**：删除旧路径、更新文档、性能实测记录。

每步完成条件统一为：`scripts\build.cmd` 通过、`scripts\run-tests.cmd` 退出码 0、对应阶段新增测试通过、日志无 error；改到物理约定时同步更新 `AGENTS.md` 与（实现后）`decision-log.md`。

---

## 8. 首轮实施记录（2026-12-25）

### 已落地

- **固定物理帧**：新增 `PhysicsConstants`（`FixedDt = 1/120`）；`Vessel.PhysicsStep` 改为同源；`AdvanceBurn` / `AdvanceSurface` / `AdvanceFreeFlight` 全部按固定 tick 推进，去掉帧尾短步；`BepuContactWorld.StepFixed()` 精确走一个 `1/120`，`Step(dt)` 仅作测试兼容（拆成整数 tick）；点火最后一 tick 用剩余 Δv 反解燃烧质量而不是缩短步长；姿态在点火/接触 tick 内推进，Viewer 在求解器/点火时不再额外 `StepAttitude`；`StateAt` 在物理域按 prev/current tick 插值，新增 `PresentationAttitudeAt`；Viewer 渲染质心位置读 `Vessel.CenterOfMassHeight`。
- **自然刚体碰撞**：新增 `MassProperties`（湿质心 + 柱堆惯量）并接管 `PlaceOnSurface`、`LandingGear` 接触点、`Inertia`、Bepu 刚体惯量；推进剂消耗触发接触点重建与 `BepuContactWorld.UpdateMassProperties`（`SetLocalInertia` 热更新）；新增 `VehicleGeometry`；`BepuContactWorld` 新增装配体复合凸体构造函数（圆柱 + 截锥/卵形 ConvexHull，按湿质心定位，Viewer 使用它），保留旧单盒构造作测试兼容；碰撞地形改为非均匀网格（±64 m 内核 1 m 级、外围粗格到 ±3 km）；`speculativeMargin` 从 `float.MaxValue` 改为 0.05~0.5 m 有界值；启用 Bepu `ContinuousDetection.Continuous`；Bepu 接触域点火现在会扣推进剂并更新剩余 Δv/质量/惯量；`ApplyBounce` 改为在船底接触点用含惯量的恢复冲量（`ApplyImpulse`），不再只改径向线速度；接触回调记录接触流形计数（`LastContactCount`），接触弹簧刚度调到 90 Hz、睡眠阈值 0.02/8 tick。
- **气动基础**：`CelestialBody.Atmosphere`（Tulth = `AtmosphereModel.EarthLike`，Tunar/Tolar 默认真空）；新增 `AtmosphereModel`（等温指数、8 km 标高、密度/气压/声速/随转）与 `AirData`（q/Mach/相对气流）；新增 `ForceAccumulator`（偏心力的力矩）；新增 `VehicleGeometry`（参考面积/侧面积/压心/外接半径）；新增 `IAerodynamicModel`、`NoAerodynamics`、测试用 `ConstantDragModel`（压心处阻力+力矩）；`Vessel.Aerodynamics` 注入点；`PhysicsRegime`（OnRails / LocalFlight / LocalContact）；大气密度 >1e-4（约 75 km）进入 `LocalFlight` 固定 tick 推进、<1e-5（约 94 km）迟滞退出；`StepBallistic` 与点火 `StepPhysics` 均通过 `ForceAccumulator` 接入气动模型；Viewer 表面大气系数改读 `Body.Atmosphere.SurfaceDensityScale`。
- **测试**：新增 `tests/TSP.Core.Tests/PhysicsFoundationTests.cs`（固定 tick、湿质量属性、力/力矩、大气 golden 表、随转空气、真空天体、几何、Regime 初值）。

### 尚未完成 / 与计划的偏差

- 接触地形仍是"单静态网格 + 非均匀高分辨率"，**未做**分块瓦片缓存/增量换片（50 ms 级重建尖峰可能仍在，取决于地形采样成本）。
- 碰撞材质仍统一 `friction=0.85`，未做按零件/地表分类的 `SurfaceMaterial`；接触事件只有计数，没有位置/法线/法向速度的结构化事件缓冲。
- `--no-bepu` 旧弹簧-阻尼路径与 `Vessel.ContactSolver` 公共 setter 尚未删除；求解器生命周期仍在 Viewer（`RebuildSolverInBodyFrame`），未完全搬进 Core。
- 复合碰撞体的推进剂消耗只热更新惯量/质量，不重建子形状相对湿质心的偏移（推进剂导致质心移动时形状偏移仍是构造时的值；阈值重建/热更新偏移待补）。
- `BepuContactWorld` 接触域仍用 `SetThrust/SetControlTorque` 独立通道，未全部改成 `ForceAccumulator` 单通道。
- ~~空气动力学具体模型未实现~~ → 已在"追加 5"实现 `ShapeAerodynamics`（外形阻力/升力/压心力矩/横流/气动阻尼，Viewer 已注入）；仍未做尾翼控制面、再入热流、风场。
- `TSP.Render.Smoke` 未加与 Core 同表的 `SkyModel.DensityRatio` golden 断言。
- 首轮未运行测试（沙箱限制 testhost），落地行为需在可运行环境跑 `scripts\run-tests.cmd` 复核。

### 地面接触抖动修复（2026-12-25 追加）

- **根因 1：ConvexHull 局部原点错位。** `new ConvexHull(points, pool, out center)` 会把输入点集重新以 `center` 为局部原点（截锥体积质心偏下），构造复合体时忽略了 `out center`，默认装配的发动机锥壳碰撞体被整体抬高约 0.37 m；船底接触点/视觉网格与碰撞体不一致，落地后表现为持续抖动/下陷。现已把 `center` 加回子形状 `pose`。
- **根因 2：静止微动未清零。** 接触软约束在静止时仍有 ~0.01 rad/s 残余角速度/微小线速度，Bepu 入睡时不变量级仍被渲染；现新增 `Vessel.UpdateRestSleep`（连续 24 tick 相对速度/角速度 <0.05 且净空 <0.15 m、无操控时调用 `BepuContactWorld.SleepBody()`，清速度并置睡眠；任何推力/控制力矩/外部对齐会唤醒）。
- **接触参数回稳**：`MaximumRecoveryVelocity` 10→2、`SpringSettings` 90→30 Hz（临界阻尼），降低 120 Hz 固定步下的接触抽动。
- 无窗口诊断（TSP.Sandbox 临时 jitter 探针，已还原）验证：默认阳面落点 4 s 内位置/姿态保持静止，残余角速度清零；完整 `dotnet build TSP.slnx` 0 错误。

### 横向抖动修复（2026-12-25 追加 2）

- **根因：固定 tick 插值 alpha 方向写反。** `StateAt` 用了 `alpha = 1 - remainder/FixedDt`，展示时刻变成 `target - 2·remainder`（随帧相位在 0..2 tick 间摆），而不是标准的恒定 `target - FixedDt`。贴地时地表随自转约 200 m/s 运动，相位误差每帧被放大成米级横向位移。
- **修法**：`StateAt` / `PresentationAttitudeAt` 改为 `alpha = remainder / FixedDt`（标准 accumulator：prev → current，恒定延迟一个 tick）。
- 探针验证（真实地形、默认阳面落点、变帧 8–31 ms、`AttitudePhysicsEnabled=true`）：静止后渲染位置转到体固连系的最大偏差从米级降到 **0.000 mm**，刚体睡眠。
- 同时补建 Release：`scripts\play.cmd` / `test-window.cmd` 跑的是 `bin\Release`，改完代码必须 `scripts\build.cmd` 或 `dotnet build TSP.slnx -c Release`。

### 地形上下抖动修复（2026-12-25 追加 3）

- 逐帧日志确认船体渲染位姿稳定（船底/船顶 `ndcY` 变化 1e-8，船底在相机空间 Y 恒定到 1e-6 m），真正的抖动源是**地形渲染矩阵的 float 抵消**。
- 原因：地形 patch 顶点以半径比（≈1）存储，模型矩阵先 `scale≈2.9e6` 放大、旋转后再加 `planetCenter-eye`（同样是 ~2.9e6 量级的 float 平移），相机空间结果全靠大数相消；float32 只剩 ~0.3 m 分辨率，而且随星球自转/相机移动每帧重新量化 → 地面持续上下跳。
- 修法（`src/TSP.Viewer/RenderExtract.cs`）：每个 patch 存一个**锚点**（首顶点位置，double）；顶点在 double 里减去锚点后再除半径转成小的局部坐标，模型矩阵平移改为 `planetCenter + R_y(angle)·anchor - eye`（相机到锚点的小量）。patch 内部相对精度不再被大数相消吃掉；锚点随 `PatchSlot` 缓存，重建时更新。
- 临时 `[jit]` 日志已移除；Debug/Release 重新构建均 0 错误。

### 地形贴图错乱修复（2026-12-25 追加 4）

- 锚点改造后，地形 patch 的顶点 `position` 变成"相对锚点的小量"，而 PBR 着色器的球面映射
  （宏观经纬 UV 与细节三平面）从 `vLocalPosition = position` 取帕行星中心方向，`normalize(小量)` 退化为随机方向 → 贴图错乱。
- 修法：`MeshVertex` 增加第 6 个顶点属性 `LocalPosition`（location 5，PBR 着色器已预留该输入），
  构造时默认等于 `Position`；地形 patch 在 `ConvertTerrainVertices` 里把**未减锚点的半径比坐标**填入该属性，
  着色器改为 `vLocalPosition = localPosition`。顶点位置仍用锚点相对坐标保精度，球面映射恢复原先的稳定世界方向。
- 相关：`VulkanRenderer` 与 WaterfallPlume 的 `VertexInput` 属性数 5→6；行星球体等其他网格 `LocalPosition == Position`，行为不变。
- 构建：Debug / Release 均 0 错误。

### 外形气动模型实现（2026-12-25 追加 5）

参照 FAR（Ferram Aerospace Research）"按轴对称外形逐段积分压力/摩擦"的思路，新增 `ShapeAerodynamics`（`src/TSP.Core/Physics/Aerodynamics.cs`），Viewer 创建飞船时注入 `vessel.Aerodynamics = ShapeAerodynamics.Instance`。

- **几何输入**：直接从 `VehicleGeometry.Parts`（发动机截锥 / 贮箱圆柱 / 控制舱扁柱 / 头锥切线卵形）读取每段底/顶直径与长度；卵形用切线圆弧公式 `r(y)=√(ρ²−y²)+(R−ρ)`（ρ=(R²+L²)/2R）复现真实外形，湿表面积按斜锥台积分。
- **轴向阻力**（船体系 +Y，按最大横截面 S=πR² 归一）：
  - 表面摩擦：Re<5e5 层流 `Cf=1.328/√Re`，否则湍流 `0.074·Re^-0.2`（压缩性修正 `(1+0.144M²)^-0.65`），乘湿表面积/S；
  - 底部阻力：发动机底面 + 上大下小台阶环面，`0.15·(Abase/S)·马赫因子`；发动机点火（`AeroContext.ThrustFraction`）时喷流遮蔽发动机底面 60%；
  - 迎风平面阻力：平头/迎风台阶面积 × 0.9（无头锥的钝头圆柱因此 Cd 明显更大）；
  - 超声速波阻：前体压缩面 Newtonian 积分 `2·∫sin³θ dA_nose / S`，乘跨声速 ramp（M 0.75→1.3）。
- **法向力/升力**：细长体线性项 `½ρ|v_axial|·S·C_Nα·u_perp`（C_Nα=2，含 Prandtl-Glauert 亚声速修正）按各零件侧面积加权 → 压心落在侧面积形心；再叠加逐零件二次横流阻力 `½ρ·Cd_cross·A_side·u²`（Cd_cross=1.1）。两项都使用**当地横流速度** `u = v_perp + ω×r`，所以旋转自然产生俯仰/偏航气动阻尼；任意攻角（含 90° 横飞）连续。另加湿表面摩擦滚转阻尼。
- **力矩**：每个零件在 `r=(0, y−CoM, 0)` 处施加法向力做 `r×F`，压心在湿质心之上时给出静不稳定力矩（默认堆叠压心 6.19 m vs 湿质心 5.69 m，符合无尾翼箭体特性）。
- **接入**：
  - 自由飞行 `StepPhysics`（点火）/ `StepAttitude`（滑行）把气动力矩并入 `IntegrateAttitude`，气动力进 RK4；`StepBallistic` 气动力进二体 RK4；
  - Bepu 接触域 `StepSurfacePhysics` 把气动力/力矩叠加进 `SetThrust` / `SetControlTorque`；旧弹簧接触路径同样叠加；
  - `AeroContext` 新增 `AngularVelocityBody` 与 `ThrustFraction`；真空/静止自动零力（不影响着陆静置睡眠）。
- **数值体检**（临时 Sandbox 探针，已还原）：默认满油船 S=7.07 m²、湿质心 5.685 m、压心 6.190 m；海平面 100 m/s（M0.29）Cd=0.307、阻力 13.3 kN；400 m/s（M1.18）Cd=0.639；5°/15° 攻角阻力分别 16.3/39.4 kN 并产生压心力矩；90° 横飞阻力 217 kN（≈1.1×q×贴面积 32.3 m²）；纯贮箱钝头 Cd=1.07（头锥降低约 3.5 倍）；点火使底部阻力下降约 15%。
- **测试**：新增 `tests/TSP.Core.Tests/AerodynamicsTests.cs`（真空/静止零力、轴向阻力与马赫上升、头锥减阻、点火降底阻、攻角升力与压心力矩、90° 横流、俯仰/偏航/滚转阻尼、偏航对称）。沙箱限制 testhost 未执行，需在可运行环境跑 `scripts\run-tests.cmd`。
- **未做**：控制翼面/尾翼（当前零件目录无翼面；模型已按零件侧面积分布，后续加翼面只需扩展按翼面面积/展长计算升力线斜率与诱导阻力）、再入热流、风场/阵风、体素化激波细节。

### 大气模型改为 USSA76（2026-12-25 追加 6）

- 需求：海平面 1 个大气压，海拔 90 km 气压变为 0，参照真实星球大气分布。
- `TSP.Core.Physics.AtmosphereModel.EarthLike` 从等温指数（8 km 标高）改为 **US Standard Atmosphere 1976**：
  海平面 101325 Pa / 288.15 K / 1.225 kg/m³；位势高度分层 0–11 km（−6.5 K/km）、11–20 km 等温、20–32 km（+1 K/km）、
  32–47 km（+2.8 K/km）、47–51 km 等温、51–71 km（−2.8 K/km）、71–86 km（−2 K/km）、86 km 以上等温；
  每层按静力平衡解析求 p、T、ρ（理想气体 R=287.05287）。几何高度 ↔ 位势高度用地球参考半径 6356766 m 换算。
  86–90 km 用 smoothstep 衰减，**≥90 km 时 PressureAtAltitude / DensityAtAltitude / DensityRatio / PressureRatio / 声速严格为 0**。
  新增 `PressureRatio`、`TemperatureAtAltitude`、`TopAltitude`、`IsStandardAtmosphere`；旧等温构造函数保留作自定义天体兼容。
- `AirData.Sample`：密度为 0（≥90 km 或真空）返回 `Vacuum`（Valid=false）。
- `Vessel` 局部模拟阈值注释更新：进入 ρ>1e-4 ≈ 67 km，退出 ρ<1e-6 ≈ 89 km（与 90 km 顶界对齐）。
- `TSP.Render.SkyModel` 同步同一张 USSA76 表（`DensityRatio` 为密度比、`PressureAtAltitude` 为气压比，二者因温度变化不再相等）；
  `SkyModel.AtmosphereHeight = 90_000`；天空散射 shader `SkyPrelude.SkyAirDensity` 用相同的 8 层常量与当地标高，替换 `exp(-h/8000)`。
- 典型值：5 km p=0.5334 atm / ρ=0.6012；10 km 0.2615 / 0.3376；20 km 0.05457 / 0.07258；50 km 0.000787 / 0.000838；
  86 km 后衰减，90 km 为 0。
- 更新 `PhysicsFoundationTests` 与 `tests/TSP.Render.Smoke` 的大气 golden 断言；Debug 构建 0 错误（testhost 仍被沙箱阻断）。

### 起飞即被弹飞修复（2026-12-25 追加 7）

- 根因：`AtmosphereModel.DensityAtAltitude` / `PressureAtAltitude` 解构 `EvaluateStandard` 返回的 `(Temperature, Pressure, Density)` 时把第二、三项取反了，导致海平面密度返回 101325、气压返回 1.225 Pa。密度大 8 万倍 → 点火起飞时哪怕 0.1 m/s 的相对气流/微小转速都会产生十万牛级气动力与巨大力矩，火箭瞬间被弹飞。
- 修法：`DensityAtAltitude` 取第三项 `density`，`PressureAtAltitude` 取第二项 `pressure`。
- 验证：修后海平面 `rho=1.22499 kg/m³ / p=101325 Pa`，10 km 密度比 0.337559 / 气压比 0.261533，90 km 为 0；无窗口 Bepu 起飞探针（默认满油船，真实 ShapeAerodynamics）从地面垂直上升，速度/高度连续增长，不再弹飞。Debug/Release 构建 0 错误。

### 爬升到约 2 km 后掉帧卡顿修复（2026-12-25 追加 8）

- 日志证据：前 35 s 正常 60 fps，火箭升到 1.8–2 km、即将脱离接触求解器时帧时间突增到约 0.5 s（`snap` 每 5 s 真实时间只推进约 0.2–1 s 模拟时间）。
- 根因：`BepuContactWorld.StepFixed` 的网格跟随判据是 `|Position − _origin| > 0.6·Extent`，但 `_origin` 永远是**地表**点，这个差包含刚体高度。火箭垂直升到约 1800 m 后判据持续成立；而 `RebuildCore` 又把 `_origin` 放回正下方地表、高度差几乎不变 → 每个 120 Hz 物理 tick 重建整张碰撞网格，持续掉帧直到 2 km 释放求解器。
- 修法：只比较**切平面内的水平偏移**（`offset − up·dot(offset, up)`），垂直高度不再触发重建；水平漂移超过 0.6·Extent 仍会重建一次并把网格重新居中。
- 附带性能清理：`Vessel.VehicleGeometry` 改为按装配体引用缓存（不再随每次推进剂消耗逐 tick 重建 `List/数组`）；`MassProperties` 按推进剂值缓存；`MassProperties/InertiaTensor/VehicleGeometry` 的热循环改为索引遍历，去掉 `foreach` 接口枚举器的装箱分配；`ConstantDragModel` 改用 `MassProperties.CenterOfMassHeight` 计算压心力臂。
- Debug/Release 构建均 0 错误。

### 远处倾斜落地后地面左右抖动修复（2026-12-25 追加 9）

- 现象：飞行/落到远离初始点的区域后，画面中的地面持续左右抖动；日志显示远处落地姿态倾斜 43.8°、`landed=True alt=0.40m`，且此后飞船一直未进入静置睡眠。
- 根因：`Vessel.UpdateRestSleep` 用 `ProbeSurface` 的地形采样净空 `_surfaceAltitude < 0.15` 作为贴地判据。倾斜/侧躺时真实接触在碰撞体（喷管外壳/贮箱侧面），与 `LandingGear` 的采样环点不重合，地形采样净空可达 0.4 m 以上 → 永远不睡；Bepu 软接触的残余横向微动保留，相机跟随飞船把它放大成"地面左右抖动"。
- 修法：静置判据改用求解器真实接触计数 `ContactSolver.LastContactCount > 0`（不再依赖采样净空/接触点），线速度/角速度阈值 0.08；有推力/姿态指令时仍然唤醒，不受影响。
- Debug/Release 构建均 0 错误。

### 禁用 Bepu 睡眠（2026-12-25 追加 10）

- 需求/判断：睡眠会让刚体在"静止 → 被推力/地形跟随/外部写入唤醒"之间出现状态空窗（唤醒首帧接触补算跳变、倾斜落地不入睡等），而接触域只有一艘船 + 静态网格，睡眠没有性能收益。
- 改法：`BepuContactWorld` 创建刚体时 `BodyActivityDescription(-1f, 0)` —— 按 Bepu 文档，负睡眠阈值保证刚体永不自发睡眠，接触约束每 tick 照常求解、网格跟随照常生效。`SleepBody()` 替换为 `SettleResidualMotion()`：仅在 `Vessel.UpdateRestStabilize` 判定贴地静止且无操控时清零残余线速度/角速度，**不置睡眠**；`BodySleeping` 恒为 false（保留供诊断）。`Vessel.UpdateRestSleep` 更名为 `UpdateRestStabilize`。
- 验证（临时 Sandbox 探针，已还原；真实 Tulth 地形、变帧 8–31 ms、`AttitudePhysicsEnabled=true`、`ShapeAerodynamics`）：静止段 599 帧体固连系位移最大 **0.058 mm**、姿态变化 3.9e-5 rad、净空波动 0.04 mm（接触 33 流形，睡眠恒 false）；满油门 10 s 连续上升无弹飞。Debug/Release 构建均 0 错误。

### 静止水平抖动修复（2026-12-25 追加 11）

- 现象：火箭贴地静止后仍有厘米级水平晃动/缓慢滑移（缓坡 0.3–2.7° 落点最明显），且行星自转下渲染的船体与地形相位差一个 tick（赤道约 1.8 m 水平错位）。
- 根因 1：`SettleResidualMotion` 只把线速度/角速度清零，刚体位姿仍由 Bepu 软接触每 tick 求解。静止时气动/接触微力（10^-2 N / 10^-1 N·m 级）周期性打破平衡，重力切向分量与摩擦来回拉扯 → 原地摇摆 + "清零后再滑" 的 ratchet 漂移。
- 修法 1：`BepuContactWorld` 新增**静置锁**（`_restLocked` / `_restPose`）。`SettleResidualMotion` 锁存当前位姿；锁定期间 `StepFixed` 直接保持位姿、跳过 `Timestep` 求解；只有推力 > 10 N、控制力矩 > 20 N·m、外部姿态对齐、撞地反弹或 Rebuild 才解锁（不能用 `> 0` 判据，静止残差会每 tick 解开锁）。
- 根因 2：`Vessel.StateAt` 取 prev→current 插值，展示时刻恒为 `target - FixedDt`；地形按 `RotationAngleAt(simTime)` 渲染，导致火箭相对落脚点/接触阴影整体滞后 Ω×r·dt。`PresentationAttitudeAt` 同样晚一 tick 且渲染端未使用。
- 修法 2：`StateAt` / `PresentationAttitudeAt` 改为从 tick 边界用当前速度/角速度外推到 `time`（最多一个 tick）；Viewer 渲染 `shipAxis`/`shipRollAxis` 改用 `PresentationAttitudeAt(simTime)`，船体位置、姿态与地形同一自转相位。
- 回归：`tests/TSP.Core.Tests/BepuContactTests.cs` 新增 `BepuSolver_RestLock_ShouldHoldPoseUntilThrust`（静置锁保持位姿逐位不变、油门即解锁起飞）与 `RenderedPosition_ShouldShareTerrainRotationPhase`（赤道处各帧相位地固系位置偏差 < 5 mm）。
- 验证：无窗口场景（默认阳面落点 / 变帧 8–31 ms / SAS Hold / 12 个地形落点 / 倾斜落地）静置段水平位移全部 0.000 mm；Core 测试 307 通过（新增 2 项；余 9 项为既有环境 TEMP 权限与既有范围断言失败）；Release 构建 0 错误；Viewer `--frames 90` 与 `--shot` 正常退出。

### 落地后仍抖动（追加 11 的修正，2026-12-25）

- 现象：起飞 → 落地后，躺倒/倾斜的船在地面上仍持续缓慢滚动/抖动（第 11 条的首版静置锁导致：`_restLocked` 期间直接 `return` 跳过 `Timestep`，滚动速度在 0.08 m/s 阈值上下徘徊时 24 tick 连续静止永远不成立，且解锁时会带着过期 warm-start 接触冲量踢一脚）。
- 改法：静置锁改为**照常步进、步进后把位姿/速度钉回锁存快照**（`StepFixed` 末尾 reassert `_restPose` 与零速度），接触约束状态每 tick 保持一致；静止判定阈值放宽到 0.15 m/s / 0.15 rad/s（真实滑落加速度会让速度持续超过阈值，不会误锁）；解除锁仍只在推力 > 10 N、力矩 > 20 N·m、对齐/反弹/重建时。
- 验证：默认落点 / SAS Hold / 缓坡 12 落点 / 10°·20°·45° 倾斜落地（真实 Tulth 地形）静置段水平位移全部 **0.000 mm**；Core 测试 307 通过；Release 构建 0 错误；Viewer `--frames 90` 正常退出。
