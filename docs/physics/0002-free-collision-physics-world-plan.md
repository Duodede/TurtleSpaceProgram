# 0002 自由碰撞物理重构计划：统一局部物理世界 + 距离裁剪

- 状态：**已实施**（2027-01-02；P0–P4 单轮完成，实施记录与偏差见文末 §8）
- 关联：`docs/physics/0001-rigid-body-physics-plan.md`、`AGENTS.md` §3.4 / §3.5、`docs/decision-log.md` §12（地面接触改用 Bepu）、§98（航天中心建筑网格碰撞体 + 低空进场物理接管）
- 范围：`TSP.Core`（主体：新增物理世界/调度/瓦片裁剪，收口 `Vessel` 的物理状态）、`TSP.Viewer`（只保留注册与推进调用，删除触发/生命周期代码）、不改 `TSP.Render`、不改 `Engine/BRUTAL/`
- 一句话需求：**物理不再“碰到才启动”**；像正常引擎一样，附近的东西都在同一个物理世界里自由碰撞（船-地形、船-建筑、船-船、残骸-地面……），**远处的不建碰撞体、不参与推进**。

---

## 0. 一句话结论

把现在“散在 `Vessel` 和 `Program.cs` 里的多个接触后启动的单船求解器”换成**每天体一个常驻的局部物理世界 `LocalPhysicsWorld`（Bepu 多刚体）**，由 **`PhysicsScheduler` 按“物理气泡”决定谁进来**：

1. **进入靠预测，不靠接触**：气泡外的船/残骸继续解析轨道（或冻结落地姿态），但每个推进窗口都做一次“解析轨迹 vs 地表/建筑/其它物体”的**最早接触时刻**求解；在接触发生**之前**那个 tick 把对象物化进世界（`AdvanceTo` 在 `t_enter` 处分段），从那一刻起全部碰撞由同一套 Bepu 约束自然产生。
2. **世界是多人称、多物体的**：活动船、附近船、分离后的残骸、已经落地的船全在同一个 `Simulation` 里；船-船、船-已落地船、残骸-建筑、船-海床不再各走各的求解器或互相排除。
3. **距离裁剪是硬规则**：超出气泡半径的物体**没有 Bepu body**；地形做成按距离分环的碰撞瓦片，只保留清醒刚体附近的；航天中心建筑按模块 AABB 逐块挂/摘；动态物体的碰撞体按距离分三级 LOD；静止物体交给 Bepu 睡眠（重新启用），删掉静置锁/出生锁/径向反弹等补丁。
4. **交互层只管“注册 + 推进 + 读状态”**：`Viewer` 里的 5200 m 低空接管、2000 m 释放、`groundState` 挂求解器、120 m 锁时间加速、`RebuildSolverInBodyFrame` 全部删除；这些判断收敛成 Core 里一个调度器和一份可测的规则表。

原则不变：一次只落一个阶段，每阶段 `scripts\build.cmd` + `scripts\run-tests.cmd` 全绿；Core 保持无 GPU 可跑；渲染器不认识玩法概念。

---

## 1. 现状盘点（以当前代码为准）

### 1.1 现在是“两个接触求解器 + 四条接触触发”

| 现在的东西 | 何时被创建/挂上 | 何时被摘掉 | 关键常量 |
| --- | --- | --- | --- |
| `BepuContactWorld`（**单船** + 地形网格 + 建筑静态网格） | `Program.cs`：`groundState == 1`（`TryEnterSurface` 探到穿地）才 `new` 并挂到 `vessel.ContactSolver`；航天中心低空（水平 5.2 km、高 −20…900 m）提前挂；落水（`IsInWater`）挂；发射台出生时挂 + `LockRestPose()` | `SurfaceAltitude > 2000 m` 或水面净空 > 3 m 才摘 | 地形网格 ±3 km，内核 ±64 m 1 m 格距、外围变疏（约 3.7 万三角形），同步 `Rebuild` |
| `VesselCollisionWorld`（**多船**，逐零件复合体） | `Program.cs::TryActivateCollisionWorld`：任意两船 `CanCollide` 且逐零件包围球间隙 ≤ 2.5 m **并正在接近**（> 0.01 m/s）时新建；附近第三船并入 | 所有船对间隙 > 12 m 后释放 | `ActivateMargin = 2.5`、`ReleaseMargin = 12`、`WarpClampGap = 120` |
| 旧弹簧-阻尼路径（`Vessel.StepSurfacePhysics` 非 Bepu 分支） | `--no-bepu` | — | 仍与 Bepu 路径并存 |
| 时间加速护栏 | 任意两船间隙 < 120 m 且接近 → 强制 1x；接触/落水强制 1x | — | `HasApproachingParts(...WarpClampGap)` |

**结论**：物理不是“世界里一直在模拟”，而是“被接触事件或距离阈值唤醒的副作用”。触发方式、释放方式、几何准备方式全部散落在 `Vessel` 的 5 个布尔状态（`_onSurface` / `_inWater` / `_localFlightMode` / `ContactSolver != null` / `CollisionPhysicsActive`）和 `Program.cs` 的十几个 if 里。

### 1.2 由此产生的具体缺口（这次要修掉的）

1. **已落地的船对别人“不存在”**：`VesselCollisionProximity.CanCollide` 排除 `IsOnGround`（= `_onSurface || _inWater || ContactSolver != null`）。落下来的残骸或第二艘船**不会**撞到停在地面的船——直接穿过去。
2. **船-船触发看“这一帧的间隙和接近速度”**：2.5 m 余量在 1 km/s 相对速度、20 fps 下每帧相对位移 50 m，触发判定根本来不及；`VesselCollisionWorld` 只在帧边界创建，创建时两船可能已经互相穿透。没有基于**预测最近点/扫掠**的进入判定。
3. **建筑碰撞只在“低空 + 场地附近”存在**：5.2 km 外飞来的高速物体、落在 900 m 以上的残骸、被炸飞的零件砸屋顶都没路径；一旦挂上，`SpaceCenterColliderSet` 又把全部 11 个模块的静态网格**一次性全挂**（只有 4800 m 的水平粗筛，没有按模块裁剪）。
4. **地形碰撞网格是“单张 3.7 万三角形网格、同步全量重建”**：挂接瞬间（通常就是撞地那一帧）以及横向移动超过 1800 m 时同步重建 + BVH，造成帧尖峰；没有按距离/LOD 的瓦片流式化。
5. **两个求解器各有一套坐标与重力口径**：`BepuContactWorld` 在体固连旋转系里逐帧算“引力 + 科里奥利 + 离心”（在地心处取值、整船同一加速度）；`VesselCollisionWorld` 在惯性系里、重力只在 `_origin` 取一次。两船在接触域和地面域里切换时重力/自转补偿口径不同。
6. **静置靠补丁**：`_restLocked` / `_spawnLocked` / `RestLockReleaseForceSquared(10 N)` / `SettleResidualMotion` / `LockRestPose`，Bepu 睡眠被显式禁用（`BodyActivityDescription(-1f, 0)`）；反弹靠 `ApplyBounce`：用 `-_hullHalfHeight`（= 湿质心高，对复合体并不是最低点）和天体径向 `_centerDirection` 在碰撞前手动冲量，不是真实接触法线/接触点。
7. **每个接触域只有一艘船**：`BepuContactWorld` 只有一个刚体；多船同时在同一个地面/建筑附近只能拆成两个互不相干的求解器，两艘都贴地的船彼此不可见。
8. **多物体/残骸没有统一入口**：分离产物被塞回 `fleet` 当普通 `Vessel`，走的是同一套 on-rails/局部域切换；没有任何“世界里一堆刚体”的概念，所以无法做“远处的残骸不建碰撞体”。

### 1.3 保留不动的好东西

- `FixedDt = 1/120` 固定 tick、`PhysicsConstants`、`FixedTickClock`、`StateAt`/`PresentationAttitudeAt` 的插值口径；
- `ForceAccumulator`、`MassProperties`（湿质心 + 柱堆惯量）、`VehicleGeometry`、`ShapeAerodynamics`、`AtmosphereModel`/`AirData`；
- `PartCompoundShape` 的逐零件凸体构造（圆柱 / 扁柱 / 截锥凸包 / 级间段空心环 / 共形 ConvexHull 中心修正）；
- Bepu 侧已验证的坐标方案：**求解器跑在宿主天体的体固连旋转系**（地形/建筑静态不动）、局部原点 float32、`ContinuousDetection.Continuous`、`ToBodyInertia` 完整逆惯量张量；
- `SpaceCenterColliderSet` 的模块网格读取/三角形回填（只改挂载策略与裁剪）；
- `Vessel.Water` 的浮力/入水判定数学（改为世界里的力源/事件，公式不动）。

---

## 2. 目标架构

### 2.1 三个核心概念

| 概念 | 职责 | 关键约束 |
| --- | --- | --- |
| `LocalPhysicsWorld`（**每天体一个**，惰性创建，按对象数/是否空闲自动回收） | 持有唯一一个 Bepu `Simulation`、动态刚体表（`BodyHandle ↔ Vessel`）、静态碰撞体（地形瓦片、建筑模块）、接触材质表、接触事件缓冲、固定步 `StepFixed()` | 不认 `Vessel` 的玩法状态：输入是「质量属性 + 净力/净力矩 + 姿态」，输出是「位置/速度/姿态 + 接触事件」；外部只通过 `PhysicsBody` 句柄操作 |
| `PhysicsScheduler`（Core） | 按物理气泡决定每个 `Vessel`/残骸的域状态：`OnRails` / `InWorld`(dynamic) / `FrozenOnGround`(不建 body) / `Debris`；负责**预测式进入**、**退出**、推进分段 | 唯一物理域真值来源；Viewer 只查询 `Regime`、`RequiresRealtime` |
| `PhysicsBubbleSettings` | 气泡半径、LOD 阈值、瓦片环带、预算、上限等全部常量/可调参数（先给默认值，P4 实测后锁死） | 纯数据；测试可注入小尺寸配置（例如 Rs=200 m 跑快测） |

**权威状态收敛**：`Vessel` 上只保留一份由调度器写入的 `PhysicsRegime`（枚举）+ 由接触事件派生的只读查询（`HasContact`、`InWater`、`IsOnGround` 作 UI/音频兼容）。`ContactSolver` 公共 setter、`CollisionPhysicsActive`、`Enter/Set/ExitCollisionPhysics`、`StepCollisionPhysics` 全部删除。

### 2.2 模拟域（替代 5 个布尔）

| 域 | 含义 | 推进方式 | 有没有 Bepu body | 时间加速 |
| --- | --- | --- | --- | --- |
| `OnRails` | 解析开普勒滑行（真空、无接触风险） | 解析求值 | 无 | 任意（含 warp） |
| `InWorld` | **物理气泡内**：动态刚体，与世界里所有静态/动态物体自由碰撞 | 固定 tick（世界统一 `Timestep`） | 有（dynamic） | 世界里有清醒刚体时 1x（由 `RequiresRealtime` 告知） |
| `Frozen` | 已静止/已落地但在气泡外：不建 body，只保存位姿（解析轨道或落地快照） | 无（零成本） | 无 | 任意 |
| `Debris` | 分离出来的半截：与 `InWorld` 同一套，只是带一个“离开气泡可回收/冻结”标签 | 同 `InWorld` | 在气泡内：有 | 同 `InWorld` |

- `LocalFlight`（大气内固定 tick、无接触）保持现状作为过渡：它在 `OnRails ↔ InWorld` 之间仍按“进入大气密度阈值”切换；区别只是**进入接触不再重新挂求解器**——同一个世界常驻，接触只是世界里自然发生的约束。长期看 `LocalFlight` 就是 `InWorld` 里还没碰地的那艘船。
- `Frozen` 的船在气泡中心靠近时按 2.3 的预测规则被提前物化成 `InWorld` 的静态初值（落地姿态）；
- 切换一律**只换推进器、不重置状态**：位置、速度、姿态、角速度、轮动量、推进剂、热状态原样带过去；离开时 `RefitOrbit()`。

### 2.3 进入/退出气泡：预测式，不是接触式

**进入判据（每个推进窗口做一次，`AdvanceTo(time)` 内部）**

1. **已冻结/在轨的船或残骸 vs 地表**：用解析轨道（或落地快照）在 `[t, t+advance]` 上求“与地形保守球面（`meanRadius + MaxElevation + 物体包围半径 + margin`）的最早接触时刻”；
   - 有大气天体：本来就会在 ρ 阈值处进 `LocalFlight` 固定 tick，预测只需在 `LocalFlight` 的帧推进里做（落点/穿地点）；
   - 无大气天体（Tunar/Tolar）：用开普勒根数求近拱点/与球面的交会，再二分细化到 tick。
   - 预测到 `t_enter` ⇒ 在 `t_enter`（向上取整到 tick 边界）**新建/物化 body**，把 `AdvanceTo` 拆成两段：`[t, t_enter)` 解析、`[t_enter, t]` 固定 tick 物理。**接触永远发生在 body 已经存在的世界里**。
2. **在轨/冻结的船或残骸 vs 别的船（气泡内或另一个即将进入的）**：用相对运动的扫掠球（`partSphereRadius` 或 LOD2 包围球 + margin）求 `t_enter`；`OnRails↔OnRails` 的两船若同时会在窗口内接近，取最早的先物化一辆，再让它在世界里等另一辆（或同时物化）。分离刚拆开的免疫对（`IsSeparationImmune`）改成**限时/限间隙的 pair 过滤**（见 2.6），不再是在世界外不建。
3. **活动船对应帧的“已经在物理里”状态**：只要对象已在世界内，就不看任何“接近速度阈值”；是否离开只看退出规则。
4. **兜底守卫**：对气泡外所有对象，每帧仍只做一次粗距检查（bulk sphere vs 天体壳/气泡）；如果某对象在一个推进窗口内“没被预测到却探到了穿地/穿建筑”，记一条 `[physics][BUG] missed prediction` 并强制 `t_enter = t`（宁可落后一帧也不穿模）；测试里把该日志出现当失败。

**退出判据（带迟滞）**

- 无接触、未点火、相对天体高度 > 退出高度（沿用“离地 2 km 交回轨道”，改为相对**气泡顶**/ `Rs` 定义）、到所有其它动态物体间隙 > `Rs`、且持续 N tick（迟滞）⇒ 摘 body、按当前状态 `RefitOrbit()`（或落回 `Frozen`）；
- 睡着的 body（睡眠阈值满足）不摘：它就在世界里零成本待着，直到气泡移走或裁剪规则把它降级。

**时间加速规则（替代 120 m 锁 1x）**

- `PhysicsScheduler.RequiresRealtime(time)`：世界里有任何清醒动态 body（或即将在下一 tick 内物化）时为 true；Viewer 据此把倍率压到 1x；
- 其余时刻自由 warp。在 warp 下 `AdvanceTo` 若预测到 `t_enter` 在窗口内，先按解析推进到 `t_enter`，进入世界后该窗口剩余部分按 1x 物理推进（或留给后续帧），**不靠“提前 120 m 锁 1x”的粗判**。`WarpClampGap`、`HasApproachingParts` 的锁速用途删除。

### 2.4 每 tick 的顺序（架构契约）

```
FixedDt = 1/120 s，世界一个 Simulation.Timestep(FixedDt) 推进所有 body
每个 tick：
  1. PhysicsScheduler（tick 边界）：
       - 气泡内 body 的进入/退出（上一帧的预测结果 + 退出迟滞）
       - 静态碰撞体流式化（地形瓦片环带 / 建筑模块 / 形状 LOD 切换），受每 tick 预算限制
  2. 每个动态 body：Vessel.StepInWorld(dt) → 输入、油门/推进剂扣减、质量/惯量热更新、
       姿控力矩（SAS/手动/反作用轮）、推力（安装点 + gimbal）、气动力（ShapeAerodynamics）、
       浮力（Vessel.Water）——全部经 ForceAccumulator 汇总成世界系净力 + 绕质心净力矩
  3. 世界坐标换算：把上述净力/净力矩转进天体体固连系；对每个 body 计算等效重力
       a = g(r_b) − 2Ω×v_rel_b − Ω×(Ω×r_b)（r_b 为该 body 自身位置，不是公共原点）
       以力 m·a 施加在质心；Ω 为该天体当前自转角速度（常量近似，与现有接触求解一致）
  4. ContactImpactModifier：窄相回调里收集的“新接触 & 法向接近速度超阈值”的流形，
       在 Solve 之前按真实接触法线/接触点施加一次恢复冲量（取代径向 ApplyBounce）
  5. Simulation.Timestep(FixedDt)   ← 整个世界只步进这一次
  6. 读回每个 body：位置/速度/姿态/角速度 → Vessel（体固连→惯性系，叠加自转）
       接触事件写入每 body 的事件环（位置、法线、法向相对速度、穿透深度、是否首次接触）
  7. 落地/入水/起飞/撞击等玩法状态全部由接触事件与浸没采样派生（只读查询），不再改推进模式
  8. 发布 prev/current 状态对供渲染插值（口径不变）
```

**硬约束**

- 每 tick 只 `Timestep` 一次、固定步长；不再有第二个 `Simulation`（`VesselCollisionWorld` 并入后删除）。
- 所有非接触力必须经 `ForceAccumulator`（包含推力安装点力矩、气动压心、浮力）；求解器不认识“发动机/气动”。
- 每 tick 热路径零托管分配（回调 struct 共享引用状态；接触事件缓冲预分配定长）。
- 世界坐标用「气泡中心（第一个 body/活动船位置）为局部原点的 double + 送进 Bepu 前减原点转 float32」：Rs=3 km 处 float32 分辨率 ~0.25 mm，足够。

### 2.5 碰撞体与距离裁剪（用户要的“远处不加、不算”的量化规则）

所有距离都相对**最近清醒动态 body**（没有清醒 body 时相对活动船）度量；`Rs = 3000 m`、`Rd = 150 m`、`Rm = 800 m` 为初始值（P4 实测后可调，`PhysicsBubbleSettings` 统一持有）。

**动态物体（船 / 残骸）**

| 距离 | 世界里有 body 吗 | 碰撞形状 | 推进 |
| --- | --- | --- | --- |
| 活动船 / 正在点火 / 气泡内即将接触（预测 `t_enter` 落在窗口内） | 有，dynamic | LOD0：逐零件复合凸体（现有 `PartCompoundShape`） | 固定 tick |
| 气泡内，距最近其它动态体 ≤ `Rd`（150 m） | 有，dynamic | LOD0 逐零件复合凸体 | 固定 tick（睡着的等 Bepu 休眠） |
| `Rd`–`Rm`（150–800 m） | 有，dynamic | LOD1：简化复合体（小零件并入主体、级间段环改 1 段实体、凸包环 12→6 边、保留主筒/头锥/发动机三段外形） | 固定 tick / 睡眠 |
| `Rm`–`Rs`（0.8–3 km） | 有，dynamic | LOD2：整船单凸包或 OBB+胶囊近似（同 `VehicleGeometry` 的外接包络） | 固定 tick / 睡眠 |
| > `Rs`（3 km）且在轨 | **无 body** | 不建 | 解析开普勒（`OnRails`） |
| > `Rs` 且已落地静止 | **无 body** | 不建（只记录冻结位姿 + 包围球供预测） | 零成本（`Frozen`） |
| 从远处进入 `Rs`/预测将接触 | 在 `t_enter` 物化 | 直接按接触前规则给 LOD0（预测到接触就升到 LOD0） | 固定 tick |

- **LOD 切换必须带迟滞**（例如降级阈值 ×0.9 / 升级阈值 ×1.1），且升级到 LOD0 的时机早于预测接触时刻（间隙 < `2×margin` 前完成），保证真正碰上的那一帧用的是精确逐零件形状。
- **Bepu 睡眠重新启用**：`BodyActivityDescription(sleepThreshold, minTicks)`（初值 0.02 / 30 tick 调参），静止船睡下后零求解成本、速度归零、彻底解决 0001 里那一长串“静置微动”补丁；任何推力 > 10 N、控制力矩 > 20 N·m、气动力 > 阈值或新的接触（Bepu 自动唤醒）会 `Awake = true`。**删除** `_restLocked`、`_spawnLocked`、`SettleResidualMotion`、`LockRestPose`、`_bounceArmed`、`ApplyBounce`。
- **发射台出生不再用假锁**：发射台本身是建筑网格静态碰撞体；出生时把船底放在台面碰撞体上方 ~2 cm，允许它落定（或预跑若干 settle tick 到睡眠再显示），不锁位姿也能静止。若台面网格有洞/精度问题，在建筑资产里给 0 号发射台补一块平板碰撞代理（属于关卡数据，不改物理）。
- **分离瞬间的碰撞免疫**：`IgnorePair` 改为碰撞过滤器上的 `PairFilter` 条目 + 条件（两半包围球间隙 > 1.2×最大包络半径 或 经过 0.5 s 后自动解除），并随对象移除自动清理；分离冲量以两 half 的 body 冲量施加，不再靠“进域前互不相见”。

**静态碰撞体（地形 / 建筑）**

| 静态物 | 何时存在 | 详细度 | 裁剪/预算 |
| --- | --- | --- | --- |
| 地形碰撞瓦片 `TerrainColliderTiles` | 只生成**有清醒 body 的附近环带**（睡着的 body 只保底支撑瓦片，见下） | 环 0（≤64 m）：1–2 m 格距；环 1（64–512 m）：8 m；环 2（512–3000 m）：32–64 m | 瓦片 = 球面立方体（CubeSphere）规则网格 `(面, 级别, ix, iy)`，顶点方向唯一 → 相邻瓦片共享边顶点**逐位一致**（无接缝高差）；形状/网格按 `(面,级别,ix,iy)` 缓存复用，LRU 有上限；**每 tick 最多增/删 2 片**（预算），进入前的预取在预测到 `t_enter` 前 5 s 内每帧建 1 片，来不及则同步补齐 |
| 睡眠 body 周围 | 只保留 1 圈（如 128 m 内）支撑瓦片，环 1/2 摘掉 | 粗即可（睡着的 body 不需要精确地形，醒来时按预算升到环 0） | 全场景只有睡眠船时，静态体数量是一个小常数 |
| 航天中心建筑模块（11 个模块） | 模块 AABB（按当前摆位展开 `margin = 50 m + 最大 body 包围半径 + 预测一步位移`）与任一动态 body 的扫掠球相交才挂 `Static` | 近距（≤400 m）：原始三角网格（沿用 `SpaceCenterColliderSet` 的 BVH 缓存，不重建）；`400 m`–`Rs`：凸包/盒代理（按模块预生成一次）；更远：不挂 | 逐模块判定，不再“进 4.8 km 全挂”；不再有单独的 5.2 km / 900 m 接管条件（由气泡预测统一覆盖） |
| 水面 | 不是 Bepu 静态体 | 浮力 = 对 body 的浸没体积采样（沿用 `Vessel.Water`）+ 入水瞬间产生 `WaterEntry` 事件（溅水/音效/可选的入水阻尼） | 只在 body 与海平面球壳相交时算 |

**硬上限（超限时按“先降 LOD，再摘远物，永不摘清醒 body 脚下的碰撞”的顺序降级）**

- 世界内动态 body 上限（初始 16）；地形静态瓦片上限（初始 160）；建筑静态上限（初始 12）；
- 每 tick 静态体增删预算（2）、每帧瓦片预取预算（1）；
- 世界统计 `[physics] bodies=… sleeping=… statics=… tiles=… tickMs=…` 每 N 帧一行（诊断/测试断言用）。

### 2.6 接触材质、恢复与事件

- **材质表**（`ContactMaterials`）：按碰撞组选 `{Friction, SpringHz, SpringDamping, Restitution}`：
  - 船体-地形/海床：friction ≈ 0.85（沿用当前）、临界阻尼、restitution ≈ 0.05–0.1（很弱）；
  - 船体-建筑混凝土：friction ≈ 0.8、restitution ≈ 0.1；
  - 船体-船体（金属）：friction ≈ 0.55、restitution ≈ 0.2；
  - 全部先走同一张表，接口留按零件/地表类别覆盖（`CollisionGroup` 打在形状/静态体上，Bepu 的 `ConfigureContactManifold` 里按组查表）。
- **恢复冲量**：Bepu v2 无恢复系数；在 `ConfigureContactManifold<TManifold>` 里可以拿到流形（世界法线、各接触点位置/深度），由 `ContactImpactModifier` 对“**首次接触**且法向相对接近速度 < −0.5 m/s”的接触，在 Solve 前按
  `j = −(1+e)·(v_rel·n) / (1/m + n·((I⁻¹(r×n))×r))` 施加在**最深接触点**（线速度+角速度同时响应，斜撞自然带转动）。每对 body 的接触“episode”只弹一次，分离后重置。取代 `ApplyBounce`（径向、船底假设点、与复合体最低点不符）。
- **接触事件** `ContactEvent { Self, Other（静态体带 tag：Terrain/Building/Seabed）, Position, Normal, NormalVelocity, Penetration, FirstContact, ImpulseEstimate }`：每 body 定长环（如 32 条/tick 截断），供音频（触地、撞击）、特效（尘土/水花）、HUD、测试使用。落地/起飞/入水状态改为从事件读，不再驱动模拟模式。

### 2.7 坐标、重力与非惯性系（统一口径）

- 世界运行在宿主天体的**体固连旋转系**（沿用 `BepuContactWorld` 已验证的变换）；地形/建筑静态体在系内不动；
- 每个 body 的重力在**它自己的位置**取值：`a_eff(r_b, v_b) = g(r_b) − 2Ω×v_b − Ω×(Ω×r_b)`（`g(r) = −μr/|r|³`；Ω 取该天体当前自转角速度）；以力 `m·a_eff` 交给 Bepu 的 force 通道（`BodyReference.ApplyImpulse` 每 tick 施加 `m·a_eff·dt`，或经统一积分器），不再用 `GravityState` 的全局常量向量；`VesselCollisionWorld` 原先的“原点单点重力”删除。
- 体固连 ↔ 惯性系换算仍集中在 `Vessel` 的进出世界处（`Body.WorldToBody` / `BodyToWorld` / `WorldOrientationToBody` / `BodyOrientationToWorld`），每次 tick 写回惯性态时叠加自转项，口径与今天 `StepSurfacePhysics` 的 Bepu 分支完全一致。
- 局部原点取“世界创建时的第一个 body 位置”，之后不随对象移动（移动到 > 0.5·Rs 时整世界重定原点并平移所有 body/static —— 只发生一次、可测）。

### 2.8 代码归属与文件清单

| 文件（新增/改造/退役） | 内容 | 约束 |
| --- | --- | --- |
| `Physics/LocalPhysicsWorld.cs`（新） | 唯一 Bepu `Simulation` 所有者；`AddBody(Vessel, in BodyInit)` / `RemoveBody`；每 tick 力注入（位置相关重力、科里奥利、离心）、`StepFixed()`、读回、`AdvanceTo` 的物理段；统计/诊断 | 不认 `Vessel` 以外玩法状态；无 GPU；可 headless 构造 |
| `Physics/PhysicsScheduler.cs`（新） | 域状态机（§2.2）、气泡成员判定、预测式进入（`EntryPrediction`）、退出迟滞、`RequiresRealtime`、`AdvanceTo` 分段 | 纯 Core；输入是各 `Vessel` 的解析/冻结状态 + 时间，输出是 tick 行动列表 |
| `Physics/EntryPredictor.cs`（新） | 解析轨道/落地快照 vs 球面壳/其它物体的最早接触时刻（粗采样 + 二分到 tick）；含“missed prediction”兜底守卫 | 纯数学，可单测 |
| `Physics/PhysicsBubbleSettings.cs`（新） | `Rs/Rd/Rm`、环带、预算、上限、LOD 迟滞、睡眠阈值等 | 默认值 + 测试小尺寸注入 |
| `Physics/TerrainColliderTiles.cs`（新） | 立方球瓦片生成、环带 LOD、缓存、每 tick 预算、遮罩（水面/冰盖下仍是地形；海面不是静态体） | 顶点唯一方向采样；复用 `TerrainSurface.RadiusAt` |
| `Physics/StructureColliders.cs`（由 `SpaceCenterColliderSet` 演进） | 模块 AABB 裁剪、近距网格/中距代理、复用 BVH 缓存 | 摆位数据仍来自 `SpaceCenterSite.Modules` |
| `Physics/CollisionShapeLod.cs`（新，`PartCompoundShape` 扩展） | LOD0/1/2 形状构建与缓存（按装配体 + 推进剂代次） | 湿度质心偏移随推进剂消耗重建（阈值节流，补 0001 遗留） |
| `Physics/ContactMaterials.cs` / `ContactImpactModifier.cs` / `ContactEvents.cs`（新） | 材质表、恢复冲量、事件环 | 回调共享引用状态；零分配 |
| `Physics/BepuContactWorld.cs`、`VesselCollisionWorld.cs`（退役） | 功能被 `LocalPhysicsWorld` + 调度器吸收，P4 删除文件与测试里的直接引用 | 过渡期仅作测试夹具保留 |
| `Vessels/Vessel.cs`（改造） | 删 `ContactSolver` setter、`CollisionPhysicsActive`、`Enter/Set/ExitCollisionPhysics`、`StepCollisionPhysics`、非 Bepu 的 `StepSurfacePhysics` 分支、静置锁相关调用；新增 `PhysicsRegime`、`StepInWorld(world, dt, out netForceWorld, out netTorqueWorld)`、由接触事件派生的只读查询 | 对外 `StateAt`/`PresentationAttitudeAt` 签名不变 |
| `Vessels/Vessel.Water.cs`（微调） | 浮力作为世界力源输出（公式不动），`WaterEntryInfo` 改由事件驱动 | — |
| `TSP.Viewer/Program.cs`（清理） | 删 `RebuildSolverInBodyFrame`、`groundState` 挂求解器、5.2 km 低空接管、落水挂载、2000 m 释放、`TryActivateCollisionWorld`、`HasApproachingParts` 锁 warp、物理域内的 `StepAttitude` 调用；改为 `physics.Register(vessel)` + `physics.AdvanceTo(simTime)` + 读 `RequiresRealtime` / 事件 | 只留输入映射与渲染提取 |

---

## 3. 分阶段实施

每个阶段单独可构建、可测试、可回滚。

### P0 — 安全网与基线（不改行为）

**做什么**

1. 把“自由碰撞”验收场景写成 headless 诊断/测试骨架（先在现有系统上跑出**失败/现状**，作为红→绿对照）：
   - 落下来的船砸向已落地静止的船（现状：穿过）；
   - 残骸砸 VAB 屋顶 / 撞发射塔（现状：无碰撞体则穿过）；
   - 两船 1 km/s 相对接近（不同帧率切法）；
   - 无大气天体从轨道直撞地面；
   - warp 100× 下落到地面；
   - 跨地形碰撞瓦片边界移动。
2. 现有物理测试盘点归类（`BepuContactTests` / `BepuWorldFlightTests` / `LandingBounceTests` / `TiltLandingTests` / `GroundAttitudeAuthorityTests` / `GroundPhysicsModeTests` / `SurfaceContactTests` / `VesselCollisionTests` / `OceanBuoyancyTests` / `InterstageTests` / `PhysicsFoundationTests`），标记哪些是“口径锁定”必须保持、哪些是“补丁行为”允许随重构改变。
3. 加性能/计数诊断：世界 tick 耗时、静态体/瓦片/body 数量、分配字节（测试可读）。

**验证**：构建通过；既有测试全绿；新场景骨架在当前代码上明确记录为“预期失败”（或标记 `[Fact(Skip=...)]` + 原因，P2/P3 打开）。

**回滚**：纯新增测试/诊断，无生产行为改动。

### P1 — `LocalPhysicsWorld` 基石（单世界、多刚体、统一重力）

**做什么**

1. 实现 `LocalPhysicsWorld`：一个 `Simulation`；`AddBody/RemoveBody`；体固连旋转系；**按 body 位置**算等效重力（引力 + 科里奥利 + 离心）；`StepFixed` 恰好一次 `Timestep(FixedDt)`；无睡眠改动（暂沿用现有睡眠阈值）；多刚体只是“结构上支持”，本阶段先接一艘活动船。
2. `Vessel` 接入：世界内的船走 `StepInWorld` → `ForceAccumulator` → 净力/净力矩转体固连系 → `LocalPhysicsWorld`；把 `StepSurfacePhysics` 的 Bepu 分支与 `BepuContactWorld` 的力通道并成这一条；`RebuildSolverInBodyFrame` 的逻辑搬进 Core（`BodyInit` 构建）。
3. 地形先用**旧的整张网格**挂进 `LocalPhysicsWorld`（`TerrainColliderTiles` 放 P3），建筑先沿用全挂，确保行为等价；`BepuContactWorld` 退成 `LocalPhysicsWorld` 的薄适配（或直接把其调用方改到新类）。
4. `VesselCollisionWorld` 本阶段仍存在但**接到同一个世界**的接口预留（不激活）。

**验证**

- 既有 Bepu/落地/斜坡/倾斜/浮力/点火测试全部通过，阈值变化逐条记录（口径：位置/速度容差按 1 tick 量级说明）；
- 多 body 单测：两个盒体在同一世界先后落到同一平面、互相碰撞，质量/惯量/接触计数正确；球面行星重力随 `r_b` 变化（1000 km 高度差下 1/|r|² 断言）；
- 固定 tick 帧切不变性（0.0167 / 0.05 / 0.1 s 切法结果一致）。

**风险/回滚**：重力从“公共原点取值”变成逐 body 取值，接触域内同一艘船结果应逐位相同（原点=船位）；若多体测试超差先查旋转系科里奥利/离心项符号。回滚：P1 单提交，旧类保留。

### P2 — 连续气泡 + 自由碰撞（把“碰到才启动”彻底换掉）

**做什么**

1. `PhysicsScheduler` + `EntryPredictor`：`AdvanceTo` 拆段（解析到 `t_enter`，物理从 `t_enter` 起）；实现 `OnRails / InWorld / Frozen / Debris` 域切换、退出迟滞、`RequiresRealtime`。
2. 世界接入**所有**气泡内/即将进入的对象：活动船、附近 fleet 船、已落地冻结船、分离半截；`VesselCollisionWorld` 并入后删除其求解器与 `PairFilter`/`PartGap` 触发；分离免疫改为限时 pair 过滤（`LocalPhysicsWorld.IgnorePair(a, b, untilGap, maxSeconds)`）。
3. 恢复/材质/事件：`ContactMaterials`、`ContactImpactModifier`（真实法线接触点恢复，替代 `ApplyBounce` + `_bounceArmed`）；`ContactEvents` 环；落地/入水/起飞查询改由事件派生。
4. 删除 `Program.cs` 的 `TryActivateCollisionWorld` 激活逻辑、`groundState` 挂求解器、落水挂载、120 m 锁 warp；`Vessel` 删 `ContactSolver`/`CollisionPhysicsActive` 的公共状态机（保留只读兼容属性）。

**验证（需求 1 的核心验收，全部来自 P0 骨架，由红转绿）**

- 落地静止的船被残骸砸中：有接触事件、有冲量、被撞船从睡眠唤醒并移动/翻倒；
- 两船 1 km/s 相对接近（20–240 fps 各种帧切）：在 `t_enter` 物化，无穿透；不同帧切最终状态一致（固定 tick 序列一致）；
- 残骸撞 VAB 屋顶 / 发射塔：停在屋顶/被弹开，不穿；
- 无大气天体轨道直撞月面：预测进入并正确触地反弹/停住；
- warp 100× 下落：`AdvanceTo` 在预测 `t_enter` 自动拆分，进入后 1x，无提前 120 m 锁速；
- 分离两半：分离后立刻互相可见、限时免疫，之后能重新相撞/落地；
- 静置 10 s 无漂移、睡眠、推力唤醒不跳；斜坡/倾斜矩阵沿用现有阈值；
- `missed prediction` 日志在全部测试里为 0。

**风险/回滚**：恢复冲量可能能量爆/抖 → 只对首次接触且 |vn| > 0.5 m/s 施加，先锁现有落地/斜坡回归；分段预测出错会漏穿 → 兜底守卫 + 日志即失败。回滚：调度器保留一个临时开关可退回旧触发路径（仅一个提交窗口）。

### P3 — 距离裁剪与静态碰撞体流式化（需求 2 的核心）

**做什么**

1. `TerrainColliderTiles`：立方球瓦片 + 三环 LOD（1–2 m / 8 m / 32–64 m）+ 缓存 + 每 tick 增删预算 + 进入前预取；**删除** `BepuContactWorld.RebuildCore` 的整张非均匀网格与跟随重建。
2. 建筑模块裁剪：逐模块 AABB vs 扫掠球判定挂/摘；近距原网格、中距代理；删除“4800 m 全挂”与 Viewer 的 5.2 km 低空判断。
3. `CollisionShapeLod`：动态物体 LOD0/1/2 + 迟滞；推进剂变化时复合体偏移按阈值重建（补 0001 遗留）。
4. 睡眠与静置：重新启用 Bepu 睡眠、删除 rest/spawn lock 与 `SettleResidualMotion`/`LockRestPose`；发射台出生改“落在台面碰撞体上/预 settle”；睡眠 body 周围只留支撑瓦片。
5. 裁剪统计与上限：实现 §2.5 的硬上限和降级顺序；`[physics]` 诊断行。

**验证**

- 裁剪断言（测试用 `Rs=200 m` 小配置跑）：距活动体 > `Rs` 的船/残骸 **0 个 Bepu body**；地形瓦片数与距离环带一致；建筑模块只在 AABB 相交时挂；睡眠体周边只有支撑瓦片；每 tick 静态体增删 ≤ 预算；
- 跨瓦片边界移动位置连续、公共边顶点逐点相等（golden 断言）；
- 性能：默认船+航天中心满场景单 tick 耗时不超过现状（记录实测数）；挂接/横向移动无 > 5 ms 重建尖峰；物理 tick 稳态 0 托管分配；远处 100 艘冻结船对帧时间无贡献；
- 全部既有回归 + P0 场景绿。

**风险/回滚**：瓦片接缝高差 → 顶点由唯一方向生成，边共享 golden；睡眠重新引入抖动 → 先以 12 个缓坡落点实测位移 0.000 mm 为准，若某姿态不睡用睡眠阈值/接触参数调，**不恢复位姿钉死**；建筑代理导致近距碰撞精度变化 → 只在 ≤400 m 外使用代理。

### P4 — 清理、文档与性能实测

1. 删除 `--no-bepu` 旧弹簧路径与 `Vessel.StepSurfacePhysics` 非世界分支、`BepuContactWorld` / `VesselCollisionWorld` 文件、死 flags/tests；`SurfaceContactTests` 迁到新路径或删除重复用例。
2. 更新 `AGENTS.md`（§2 Core 职责、§3.5 物理约定、§3.4 相关条目）、`docs/decision-log.md` 新增一条（实现后再写）；物理目录留 0002 本文档转“已实施”。
3. 性能/预算实测记录：默认船（接触/飞行/点火）、双船相撞、残骸落建筑、warp 进场分段，记录 tick ms、body/static/tile 数量、分配字节。
4. 全量验证：`scripts\build.cmd`、`scripts\run-tests.cmd`、`scripts\run-viewer.cmd` 地面/`--burn`/`--shot` 抽查；日志无 error、无 `missed prediction`。

---

## 4. 需求对照验收表

| 需求 | 交付物 | 判据 |
| --- | --- | --- |
| 物理不再“接触后才生效”，改成正常引擎式自由碰撞 | `LocalPhysicsWorld`（多刚体常驻世界）、`PhysicsScheduler` + `EntryPredictor`（预测式进入、分段推进）、统一材质/恢复/接触事件、删除 Viewer 触发与双求解器 | §3 P2 的 7 组场景由“现状失败/穿模”转为通过：残骸砸已落地船、两船 1 km/s 不穿、残骸砸建筑、无大气天体直撞、分离两半再相撞、warp 下落自动分段、静置/斜坡/倾斜回归保持；`missed prediction=0` |
| 远处碰撞体不加、不算 | 气泡半径 `Rs` 外无 body；`TerrainColliderTiles` 三环 LOD + 预算/缓存；建筑逐模块 AABB 裁剪 + 中距代理；动态体 LOD0/1/2；Bepu 睡眠 + 睡眠体支撑瓦片；硬上限与降级顺序 | P3 裁剪断言全过；> `Rs` 的船/残骸 0 body；传感器统计：body/static/tile 数只随气泡内对象数量变化；跨瓦片与睡眠静置回归通过；单 tick 耗时不高于现状、无重建尖峰、稳态 0 分配 |
| 对本游戏玩法（策划侧）的优化 | 停在发射台/地面的船可被撞、残骸可砸建筑、分离更真实、warp 不再被 120 m 粗判锁 1x、落地手感（睡眠、真实接触点恢复）更自然、帧时间稳定 | 上述场景 + 帧率实测：默认船在发射台/航天中心/空地落地 30 fps 目标机无掉帧；20–240 fps 变帧结果一致 |

---

## 5. 明确不做（本计划边界）

- 不做全太阳系物理、不做 N 体引力、不把轨道解析传播搬进物理世界：气泡外的船/残骸仍然是解析轨道或冻结位姿；
- 不处理“两颗都在轨道上的船远距离截交”（不进入预测范围不算碰撞，与 KSP 同口径）；只有气泡内或预测将进入的才物化；
- 不换 Bepu、不写自研求解器；不做软体/绳索/结构应力/零件碎裂/可破坏建筑；不做流体模拟（水仍是浮力 + 表面事件）；
- 不做角色（宇航员）动态刚体：当前第三人称操控沿用运动学，不纳入世界（后续如需要，以 kinematic body 另开）；
- 不改渲染器、不动 `Engine/BRUTAL/`、不为了物理改 `MeshVertex`/渲染 `Scene`；不动地形高度场生成与视觉 LOD（只共享 `TerrainSurface.RadiusAt`）；
- 不承诺跨 CPU/跨编译器的逐位确定性；确定性限定为“同一构建、固定 tick 序列、固定系统顺序”。

## 6. 主要风险与对策

| 风险 | 影响 | 对策 |
| --- | --- | --- |
| 删静置锁/出生锁后静置微抖回归（0001 追加 9–11 的坑） | 落地后画面抖 | 重新启用 Bepu 睡眠（速度归零 + 停止求解）+ 接触参数按 1/120 调；用 12 个缓坡落点/10°·20°·45° 倾斜/发射台出生矩阵锁“位移 0.000 mm”；若某姿态不睡调阈值/材质阻尼，**不恢复位姿钉死** |
| 预测进入漏判/误判（高速、低帧率、时间加速） | 穿模或该进不进 | 粗采样 + 区间保守下界 + 二分到 tick；每个推进窗口的兜底守卫（未被预测却探到穿透即日志失败）；帧切不变性测试；P0 骨架先红后绿 |
| 恢复冲量能量不守恒/爆能量 | 弹飞、抖 | 只对首次接触且法向接近 > 0.5 m/s 施加；按真实法线/接触点 + 完整惯量张量；落地/斜坡/静置回归锁；必要时退回“只对深撞施加、其他临界阻尼” |
| 多刚体 + 复合体 + 瓦片的 Bepu 开销 | tick 变慢/掉帧 | 上限（body 16 / 瓦片 160）+ 形状 LOD + 睡眠 + 预算化流式化；默认场景保持单 body 同量级成本；P1/P3 各自实测记录 |
| 体固连旋转系下逐 body 重力/科里奥利/离心写错符号 | 静置漂移/轨道偏 | 单测对照：静止在赤道/极点的自由体应保持相对地表静止（给 Ω×r 初速）、自由落体方向沿 −g；与今天 `StepSurfacePhysics` 的 Bepu 分支逐项对照 |
| 地形瓦片接缝 / 与 `RadiusAt` 口径不一致 | 公共边高差、落地细节变化 | 顶点方向唯一（立方球规则网格），共享边由同一组方向采样；接缝 golden 断言；碰撞真值仍是 `RadiusAt`（视觉滤波差异维持现状，不混用） |
| 既有落地数值基准漂移 | 测试红 | P0 先把“口径锁定”与“补丁行为”分开；每处阈值改动写明物理依据；P1 先证明同一艘船结果逐位一致再扩多体 |
| 范围膨胀 | 久不落地 | 每阶段独立提交、独立验收；气动数值/尾焰/角色等不在本计划；P2 完成即满足需求 1，P3 完成即满足需求 2，可分批交付 |

## 7. 建议执行顺序与提交粒度

1. **P0 一个提交**：验收场景骨架 + 现有测试分类 + 诊断计数（纯新增）。
2. **P1 一个提交**：`LocalPhysicsWorld` + `Vessel` 接入 + 重力/受力通道统一（既有测试保持绿）。
3. **P2 两个提交**：`PhysicsScheduler` + `EntryPredictor` + 分段推进（吸收 `VesselCollisionWorld`）；恢复/材质/接触事件 + 删除 Viewer 触发（自由碰撞场景转绿）。
4. **P3 两个提交**：`TerrainColliderTiles` + 建筑模块裁剪 + 形状 LOD；睡眠/去锁/发射台出生/裁剪上限与预算。
5. **P4 一个提交**：删旧路径与死代码、更新 `AGENTS.md` / `decision-log`、性能实测记录、全量验证。

每步完成条件统一为：`scripts\build.cmd` 通过、`scripts\run-tests.cmd` 退出码 0、对应阶段新增测试通过、日志无 error、无 `missed prediction`；改到物理约定时同步更新 `AGENTS.md` 与（实现后）`decision-log.md`。

---

## 8. 实施记录（2027-01-02，与计划的偏差）

### 8.1 实际落地

| 计划项 | 落地 | 说明 |
| --- | --- | --- |
| P0 安全网 | `tests/TSP.Core.Tests/FreeCollisionTests.cs`（7 项）+ Viewer `phys` 诊断行 | 没有把“现状失败”的场景先留成 Skip 再打开，而是一步到位写完并全绿 |
| P1 `LocalPhysicsWorld` | `src/TSP.Core/Physics/LocalPhysicsWorld.cs` | 多船成员、体固连旋转系、逐 body 等效重力、单次 `Simulation.Timestep`；保留数值兼容层给旧测试 |
| P1 `BepuContactWorld` | 改为 `LocalPhysicsWorld` 的薄子类 shim | 旧单船构造签名仍可用，测试夹具不改 |
| P2 `PhysicsScheduler` + 预测 | `src/TSP.Core/Physics/PhysicsScheduler.cs` | `EntryPredictor` 没有单列文件，预测逻辑（球壳近点二分 / 局部飞行净空+接近速度 / 双船 32 点采样+二分）在同一文件里 |
| P2 材质/恢复/事件 | `LocalPhysicsWorld.HandleManifold` + 事件环 `DrainImpactEvents` + `VesselContactNotice` | `ContactMaterials.cs` / `ContactImpactModifier.cs` / `ContactEvents.cs` 未拆独立文件；恢复冲量只对首次接触且法向接近 > 0.5 m/s 施加（动-动 e=0.20，动-静 e=0.08，cooldown 6 step） |
| P3 地形瓦片 | `src/TSP.Core/Physics/TerrainColliderTiles.cs` | CubeSphere 规则瓦片四叉树（默认 `TileResolution=10`、`TileMaxLevel=19`、`TileResolutionPerDistance=8`、`MaxTiles=160`、`MaxTileCache=320`、每 tick 静态变更预算 4、重选中心距离 32 m），按**最近距离**判据 `nearest >= tileSpan * K / res` 细分（曾写成 farthest 判据导致整面只产 1 块大瓦片、静置抖动，已改）；顶点相对瓦片锚点 float32；LRU 缓存；非有限中心点直接跳过（防 NaN 顶点进 Bepu BVH 递归爆栈） |
| P3 建筑裁剪 | `SpaceCenterColliderSet.TryGetModuleBounds` + `LocalPhysicsWorld.RefreshStructureColliders` | 逐模块 AABB 判定：gap ≤ `StructureDetailRadius(400 m)` 原网格，≤ `SimulationRadius` 盒代理，更远不挂；不再整场全挂 |
| P3 形状 LOD | `PartCompoundShape.BuildLod(0/1/2)` + `RefreshMemberLods` | LOD1 简化复合体（凸包 6 边、级间段实体）；LOD2 每柱外接 Cylinder；阈值带迟滞 |
| P3 睡眠/去锁 | Bepu 睡眠重新启用（`SleepThreshold=0.02`、`MinSleepTicks=30`） | 发射台出生改为 `PromoteNow` 直接进世界，由发射台/栅格网格静态体托住并自然睡下（实测 `awake=1 → 0`、`alt` 不变）；`LockRestPose` 等只留在数值兼容层 |
| P3 上限与预算 | `PhysicsBubbleSettings` 统一持有 | `MaxDynamicBodies=16`、`MaxTiles=160`、`MaxStaticChangesPerTick=4`、`MaxTileCache=320` |
| P4 清理 | `Program.cs` 删除旧触发与生命周期代码 | `TryActivateCollisionWorld` / `RebuildSolverInBodyFrame` / `bepuWorld` / `collisionWorld` 提前挂、groundState 挂、5.2 km 低空挂、落水挂、2000 m 释放、120 m 锁 warp 全删；`--no-bepu` 保留旧逐船 `SyncTo` 分支；`snap` 后新增 `phys` 行 |

### 8.2 与计划的明确偏差 / 没做的部分

- **没有删除** `VesselCollisionWorld`（及其 `VesselCollisionTests`）、`--no-bepu` 旧弹簧路径、`BepuContactWorld` 类：Viewer 已不用 `VesselCollisionWorld`，`BepuContactWorld` 作为 `LocalPhysicsWorld` 子类兼容旧测试。后续清理单开一轮，不阻塞本次验收。
- **海面**仍是 `Vessel.Water` 的浮力/入水判定（`--no-bepu` 也保留浮力），未改成世界力源，也未产生 `WaterEntry` 事件；落地/入水/起飞的玩法查询仍走旧的 `_onSurface` / `_inWater` 语义（`ApplySolverState` 净空 ≤ 0.20 m 置 `_onSurface=true`），`ContactEvent` 目前只用于撞击音效/测试日志与测试断言。
- **碰撞材质**是一张近似的常量表（未按零件/地表类别分组）；**建筑中距代理**是轴对齐 OBB 盒（取模块 AABB），不是凸包；**动态形状 LOD 推进剂代次重建**未做（只在进出世界/距离档切换时重建）。
- **入水/发射台外的“Frozen”**只在调度器里以“世界内静止且无接触 + 远离到 Rs 外才摘 body”的方式实现；没有额外的落地快照缓存结构。

### 8.3 调试中修掉的坑（回归时优先看这里）

1. 瓦片细分判据用 farthest 而不是 nearest → 整面只产 1 块 512 三角巨瓦片，静置数值测试抖动。
2. `PhysicsScheduler` 退出规则曾按 `SurfaceAltitude > SimulationRadius` 对所有成员生效，两船在高空（>Rs）相撞时被拆散 → 高速碰撞里 NaN（表现为探查进程 `StackOverflow`/测试中止）。修法：成员数 ≤1 才按高度交回轨道；成员 >1 时按“离最近其它成员 > Rs+hysteresis”判定，且碰撞接触中（`MemberInContactWithin(24)`）不退场。
3. `EnsureStructureMeshShape` 返回 `default(TypedIndex)` 时 `shape.Index == 0` 被当作合法形状 → `Statics.Add` 里 NullReferenceException（Viewer 首帧 `frame failed`）。修法：用 `_structureMeshShapes.ContainsKey(module)` 判断有效性。
4. `TerrainColliderTiles.Select/Stream` 对非有限中心点加守卫：否则 NaN 顶点进 `Mesh` 会让 Bepu 的 BVH 构建无限递归爆栈（0xC000013A / StackOverflow）。
5. `MassProps` 是 `Vessel.cs` 的别名、需用 `MassProperties`；`Quat.Normalized` 是属性不是方法；`Orbit.FromStateVectors` 对逆行轨道不保状态（测试里在 Tulth +X 处用 `tangent = -Double3.UnitZ` 构造顺行接近）。

### 8.4 验证记录（2027-01-02，本机）

- `dotnet build TSP.slnx -c Release`：0 错误（44 个既有 BRUTALCORE0011 风格警告）。
- `dotnet test tests\TSP.Core.Tests\TSP.Core.Tests.csproj -c Release`：**446 通过 / 15 失败 / 共 461**。15 项失败与改造前基线一致（14 项为 `C:\Users\Ade-Hong\AppData\Local\Temp` 写入 `UnauthorizedAccessException`：`VabRoomTests` 1、`VabBuildToolsTests` 3、`TerrainTextureAssetsTests` 3、`TerrainDetailAssetsTests` 1、`StagingTests` 2、`PartDataTests` 1、`TerrainTests` 3；另有 `SurfaceContactTests.RestingVessel_ShouldNotSinkOrDrift` 旧弹簧路径容差基线）。`FreeCollisionTests` 7/7 通过，物理相关既有测试（`BepuContactTests` / `BepuWorldFlightTests` / `LandingBounceTests` / `TiltLandingTests` / `GroundAttitudePhysicsTests` / `GroundPhysicsModeTests` / `VesselCollisionTests` / `InterstageTests` / `OceanBuoyancyTests` 等）全部通过。
- Viewer 默认地面开局（`--frames 300`，发射台出生）：无 error；`promote tulsat-1 t=0.00s alt=10.1m bodies=1 tiles=146`；`phys t=0.1s inWorld=True alt=10.13m bodies=1 awake=1 tiles=146 statics=29 contacts=0 promoted=1 demoted=0`；`phys t=4.2s … awake=0 … statics=29`（船被建筑/发射台网格托住并睡下，高度不变、无穿台）；`t=9.2s` 同上。约 28 fps。
- Viewer `--frames 420 --burn 30`：正常点火离台（`landed=False`，`alt` 10→159.66→718.57 m，`inWorld=True`、`awake=1`），无 error，约 29 fps。
- Viewer `--frames 420 --collision-test`：`promote tulsat-1 t=0.61s alt=199883.9m`、`promote tunar-1 t=0.61s … bodies=2` → `[physics] contact self=tulsat-1 other=tunar-1 approach=6.00m/s restitution=True` → `[collision-test] impact PASS` → `[collision-test] after PASS … relSpeedBefore=6.00 relSpeedAfter=1.20 inWorld=True/True`。
- `tests\TSP.Audio.Smoke`：28 项全过（退出码 0）。`tests\TSP.Render.Smoke`：全部检查在 `GltfImporterChecks` 处因本机 `C:\Users\Ade-Hong\AppData\Local\Temp` 建目录 `UnauthorizedAccessException`（与上面 Core 测试的 TEMP 权限问题同源，环境问题非代码）中止，之前各项全部 `ok`。`scripts\run-tests.cmd` 未整包跑（会卡在同样 TEMP 失败上）。
- 未跑：`--sep-test` / `--fleet-close` 诊断场景未逐一跑；未记录单 tick 物理耗时/托管分配的细项（`phys` 行只有数量，未打 ms）。
