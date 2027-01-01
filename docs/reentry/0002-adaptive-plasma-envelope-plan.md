# 再入等离子包络：自适应载具外形改造计划

> **2027-01-01 已实施**。P1–P4 已落地：逐零件截锥代理（含真实偏移/局部权重）、整船 AABB 中心 + 真实最大离轴半径、每帧按风向投影动态定框的气流图（512²、4 层 2D array、越界判不可见）、GlowPass 真画 + mode 5 贴形等离子鞘层、逐船 `PlasmaGroup`。实机验证截图：
> `artifacts/screenshots/reentry_adaptive_check.png`（默认 4 件套）与 `artifacts/screenshots/reentry_adaptive_wide_check.png`（三筒并排侧贴宽载具）。详见 `AGENTS.md §3.10` 与 `docs/decision-log.md §88`。
> 未做项：Core 热模型未动；凸包/壳层采用逐零件截锥近似（不单独建尾翼/管线细节）。
> 下文为原始计划，保留作背景。

> 2027-01-01。针对用户反馈：**载入大气时的再入特效"包围圈"偏小，且不能自适应载具外形；侧贴/捆扎的大载具套不进这层等离子，不能和船体融为一体**。
> 本文只定方案与验收口径，未动代码。现状依据 `src/TSP.Render/ShaderSources.Reentry.cs`、`VulkanRenderer.Passes.cs`、`RenderExtract.cs` 逐行核对。

## 1. 现象与根因

"包围圈"指的是贴在船体外围的再入等离子层（Firefly 式拖尾丝带 + 迎风辉光；旧解析体与手搓激波壳已在 2026-12-27 删除）。
现在它由 **一张绕船轴的旋转体低模代理网格** 生成，尺寸信号也来自绕船轴口径，所以一大、一偏、一捆就露馅。核对到 5 个具体问题：

| 编号 | 根因 | 位置 | 后果 |
| --- | --- | --- | --- |
| R1 | 代理网格是**绕主轴的旋转体**：所有船体顶点只取 `r = sqrt(x²+z²)` 再按 24 个站位取最大半径回旋 | `RenderExtract.BuildPlasmaProxyMesh`（`ProxyStations=24 / ProxySegments=32`） | 侧贴助推器、并排多柱、尾翼、偏心载荷全被抹成一圈同轴圆环；两个并排的筒体也会被画成"套着二者的圆锥/圆筒"，产生假环 |
| R2 | 代理**半径与环位置的 Y 映射不一致**：半径按均匀 Y 站位采样，顶点却按鼻端加密曲线 `yMin + span·(1−(1−t)^1.8)` 摆放；再加两遍 `[r₋₁+2r+r₊₁]/4` 平滑与 `±0.75·spacing` 采样窗 | 同上 | 半径整体被前移/摊平，肩部、台阶、局部鼓包被削掉 → 等离子层比真实船体**小一圈**、凹进去，看起来"包不住" |
| R3 | 规模信号用了 `VehicleGeometry.MaxRadius`（**只取单个零件的最大半径，不含侧贴 `OffsetX/OffsetZ`、不含各柱并排后的总半宽**） | `RenderExtract.SetReentryPlasma` → `PlasmaInstance.ShipRadius/ShipHalfLength` | 捆绑/侧贴大载具：法线外抬 `radius·0.06`、拖尾长度、激波尺度、包络尺寸全按一根芯级算，偏小 |
| R4 | 气流深度图只覆盖**实例 0**，且正方形正交半宽 `PlasmaEnvelopeExtent = max(halfLen, radius)·1.25 + 0.5`，中心固定取船轴中点；超出 UV 的采样在 `AirstreamVisibility` 里直接返回 `1.0`（视作完全迎风）；所有 `AddVessel` 又硬编码 `PlasmaGroup=1` | `VulkanRenderer.cs` 3370 附近 / `PlasmaEnvelopeExtent` / `AirstreamSample` / `RenderExtract.AddVessel` | 宽体、斜置（大攻角）时真实轮廓超出正交范围被裁掉；范围外反而被判"完全可见"；多船共用同一张图，串船 |
| R5 | `RecordPlasmaPass` 绑了 `_plasmaMeshPipeline` 却立刻改绑 `_plasmaStreakPipeline`，**GlowPass 实际没有被画**；GS 里的包覆层（wrap layer）此前因代理环叠成"竹节片"被整段移除；丝带外抬只有 `radius·0.06` 且用全局半径 | `RecordPlasmaPass` 1208–1270 / `ShaderSources.Reentry.cs` `PlasmaStreakGeometryBody` | 外观只剩贴着代理的低亮丝带，没有随外形膨胀、覆盖整船表面的等离子鞘层 → 观感上就是"包围圈小、贴不上去" |

**结论**：不是调大某个系数能解决的。核心是**代理几何的空间口径错了**（旋转体 + 错位采样），其次是**尺度/深度图范围只认单柱半径**，以及**包络外壳 pass 缺失**。

## 2. 目标与不做的事

目标（可见验收）：

1. 任意装配（默认 4 件套、VAB 侧贴助推器、多柱并排、带尾翼/侧分离板的大载具）在任意攻角（0°/35°/90°）下，等离子层**始终在船体外侧并贴合真实轮廓**，不出现"船体穿出等离子"或"等离子套着一圈空气"。
2. 包围圈厚度随船体尺度增长（小 3 m 火箭不至于糊成大火球，大 20 m+ 载具也明确包得住），与船体之间平滑融合，不留硬边/同心环。
3. 多艘船各自有独立的等离子包络；主体仍是正在再入的那艘，分离后的残骸如果也在再入也能单独显示。
4. 性能不回退：低模代理合计 ≤约 4k 三角，1080p 实测帧时间不高于现版本 +1 ms；Low 档仍可用。

不做：重做 Core 热模型/信号门控；恢复 2026-12-27 被否的"平移船体做弓形激波壳"；引入 compute/3D 纹理；改 PBR 红热逻辑。

## 3. 方案

### 3.1 代理几何：从"绕轴旋转体"改为"逐零件外形包络"

- 新增 `PlasmaProxyBuilder`（`TSP.Viewer`，紧挨 `RenderExtract`；渲染器仍只收 `MeshData`，不认载具概念）：
  - 输入：`VesselAssembly` 的每个零件真实几何（有 glTF 模型时取其 LOD2/抽样顶点；缺模型时用 `PartDefinition` 的 Cylinder/Ogive/HollowCylinder 程序网格）与 `PartInstance` 的 `OffsetX/BaseOffset/OffsetZ`。
  - 对**每个零件单独**求低模凸包/外包壳（QuickHull，顶点先按体素或步长抽稀），保留**零件各自独立**的截面与偏移：助推器就是偏在一边的独立筒体，两柱之间留空，不跨零件桥接。
  - 对回转件优先用 12–16 段的圆柱/锥台（保留鼻锥卵形用 3–4 环近似）；对薄板件（侧分离器、尾翼）用包围盒/凸包；空腔件（级间段、喷管）取外表面包络。
  - 烘焙到顶点属性：`normal`（用于外抬与 Fresnel）、`uv`（供环向角度噪声）、**顶点色存"局部特征半径/厚度权重"**（该顶点所在零件的局部半径，按整船最大半径归一），用来替代全局 `radius` 做外抬与丝带宽度；顶点位置为整船局部系，代理与真实网格共用同一 `model` 矩阵。
  - 预算：每船代理目标 600–3000 三角（默认 4 件套约 1k，侧贴 2 助推器约 2k），超限时按零件体积分配减面；只在 `RegisterVessel` 时构建一次，`Unregister` 时回收。
- 删除 `BuildPlasmaProxyMesh` 的旋转体与 `CollectHullSamples` 的绕轴半径采样；`ProxyStations/ProxySegments` 常量退场。

### 3.2 包络尺度：改用真实三维包围盒（含侧向偏移）

- `PlasmaInstance` 的 `ShipRadius / ShipHalfLength` 改为语义明确的包络量（或增字段，沿用 60 字节对齐的 `plasmaData` 20 vec4 布局即可不扩 stride）：
  - `Center`：整船局部 AABB 中心（含 `OffsetX/Z`），不再固定 `base + shipAxis·L/2`；在 `RenderExtract` 由零件 AABB 并集得到，持久化在 `VesselVisual`。
  - `HalfExtent`（船轴系下的 X/Y/Z 三半宽）与 `BoundingRadius`；`ShipRadius` 保留但改为**真实最大离轴距离**（等于 `max sqrt(x²+z²)`，含侧贴）。
- 包络外抬（shader 里原来的 `radius·(0.035+0.05·entry)` / `radius·0.06`）改为：**米制基准厚度** `lift = baseLift(size)·(0.5 + 0.8·entry)`，其中 `baseLift = clamp(0.03·BoundingRadius, 0.08, 0.75)`，再乘顶点色里的局部权重（局部复杂处略厚，细杆处略薄）。不再用单柱半径。

### 3.3 气流深度图：按当帧风向动态定框，范围外不再"自动可见"

- 每帧 CPU 用整船 AABB 的 8 个角点（船轴系 → 渲染系）沿 `Wind` 投影：`e1/e2` 半宽取所有角点投影最大值 × 1.15 余量；`reach = [min s, max s]` 同理加余量。即**正方形/深度范围随姿态和外形自适应**，大攻角横飞也不会裁掉轮廓。
- `airstreamOriginExtent.xyz` 用真实 AABB 中心；`AirstreamVisibility` 中 UV 超出 `[0,1]` 的返回值从 `1.0` 改为 `0.0`（范围外=不可见），并在 CPU 侧保证真实船体永不越界，防止"越界即迎风"。
- 清晰度：把 `AirstreamMapSize` 256 → 512（约 0.25 MB R32F，可忽略）；`bias` 从固定 0.006 改为按 `texel ≈ 1/512` 与包络尺寸换算的**米制偏置**（约 2 texel 对应的真实米数再除深度范围），保证大船小船边缘判定一致。
- 多船：`PlasmaGroup = 实例序号+1`（`AddVessel` 带 `plasmaGroup` 参数，由 `RegisterVessel`/fleet 分配或按船 id 映射），`Program` 对每个成员船调用 `SetReentryPlasma`；气流图若保持单张则只服务实例 0、其它实例退化为按法线与风向的局部迎风判定（不做全局遮挡），或扩成 `MaxPlasmas=4` 张 2D array（优先做 2D array，描述符只多一个 array view，双船同屏才正确）。

### 3.4 让等离子"融进外形"的渲染补齐

- **恢复并落实现有 GlowPass**：`RecordPlasmaPass` 在 streak 之前真正绑 `_plasmaGlowPipeline`（或改为统一的加性/预乘管线）画真实船体网格：沿法线外抬 `lift`（同 3.2），按 `AirstreamVisibility × dot(n,wind) × 温度/强度` 出迎风面覆盖辉光；这是"贴壳"而不是悬浮圆环。
- **包覆层（sheath）换实现**：不再用代理环拉大四边形（会成竹节），改为**壳层方式**——把每零件代理网格沿法线外推约 `lift×1.8` 画一层背面/加性、Fresnel 边缘 + 流场滚动噪声，并在 `AirstreamVisibility` 下随风向变化；壳层厚度随 `entrySpeed/FxState` 渐入，自然随船体外形包一圈，且对侧贴助推器各自成壳、在间隙处断开而不是糊成一个筒。
- **丝带起点与宽度局部化**：`envelopeLift` 改用米制 `lift` + 顶点色权重；`lengthMultiplier`、`side/middleSide/endSide` 与 `effectLen` 继续由整船 `BoundingRadius` 驱动，但改为在 shader 内计算 `boundRadius = length(ShapeParams.xyz)`（三半宽），侧贴大船自动更长更宽。哈希门限保留（现为全放行），必要时按新顶点密度重调。
- 颜色/密度/亮度只做最小必要改动以贴合"融为一体"（外层边缘透明、迎风面实、背风面拖尾），不重做调色板；旧 `PlasmaMeshFragment` 里被弃的 `modeParams` 分支顺手清理。

### 3.5 接口与测试调整

- `Scene.PlasmaInstance` 字段变动（`Center`/`HalfExtents`/`BoundingRadius`）；帧 UBO `plasmaData` 保持 20 vec4/实例，注释与冒烟测试同步。
- `TSP.Render.Smoke`：
  - 锁旧旋转体写法已删除（`BuildPlasmaProxyMesh` 不得再出现 `ProxyStations`/`sqrt(x*x+z*z)` 回旋）；
  - 锁代理网格包含侧贴偏移（用含侧贴的测试装配，断言代理 AABB ⊇ 真实网格 AABB，且误差 ≤ 10% / 代理三角数 ≤ 4000）；
  - 锁气流框公式（大攻角 90° 时角点投影在 `±extent` 内）与越界返回 0；
  - 锁 `RecordPlasmaPass` 真正发出 glow pass + sheath 层，且 `_plasmaMeshPipeline` 不再"绑了不画"；
  - 锁多实例 `PlasmaGroup` 不再硬编码 1。
- Core 热模型与 `ReentryThermalTests` 不动。

## 4. 分阶段实施

| 阶段 | 内容 | 验收 |
| --- | --- | --- |
| P0 | 复现与留档：用 `--reentry` 场景 + 新建一个"侧贴双助推器"大载具（VAB 或测试 craft），0°/35°/90° 各截一张 after 之前的基线图 | `artifacts/screenshots/reentry-before-*.png` |
| P1 | `PlasmaProxyBuilder` 逐零件包络 + `VesselVisual` 保存 AABB/局部权重；替换旋转体；冒烟锁代理几何 | 侧贴/并排载具的特效不再出现同心假环；代理三角数/构建耗时进日志 |
| P2 | 包络尺度与帧 UBO：`Center/HalfExtents/BoundingRadius`、米制 `lift`、局部权重进着色器 | 默认 4 件套观感不明显变差（必要时回调 `baseLift` 系数）；大船明确包住 |
| P3 | 气流图自适应定框 + 512² + 越界判不可见 + 多实例 group/array | 大攻角 90° 横飞无轮廓裁切；两船同屏互不串用 |
| P4 | 渲染补齐：真正画 GlowPass、壳层（sheath）新实现、丝带局部外抬/宽度 | 0°/35°/90° 截图：船体能"融进"等离子，无竹节、无漂浮圆环、无硬边 |
| P5 | 调参固化（`baseLift`、壳层厚度/透明度/噪声频率、拖尾长度系数）、性能实测（High/Low 1080p）、更新 `AGENTS.md §3.10`、`docs/reentry/0001` 追加说明、decision-log | 全量 `dotnet test`、`TSP.Render.Smoke` 全过；帧时间 ≤ 现版本 +1 ms；截图验收通过 |

## 5. 风险 / 待确认

- **凸包近似**：发动机喷管钟形、级间段空腔用外凸包会略胖；是否接受"外层包络略胖、内部细节由真实 GlowPass 贴壳"的取向（推荐接受；如不接受，对回转件走程序圆柱/锥台+轮廓环精确建）。
- **壳层方案二选一**：A. 代理网格法线外推壳（随形、便宜，推荐）；B. 仅靠真实船体网格顶点外抬画背壳（最贴合但 glTF 面数高，只对近景 LOD0 开）。先做 A，B 留作 High 档增强。
- **多实例气流图**：2D array（正确、稍多代码） vs 仍只服务受控船 + 其它船局部迎风（简单）。默认按 2D array 做。
- **是否需要新增"包络尺度"用户可调项**：默认不做设置项，常数集中在 `ShaderSources.Reentry.cs` / `RenderExtract` 顶部与 §3.10 固化点。

## 6. 预计涉及文件

- `src/TSP.Viewer/RenderExtract.cs`：`RegisterVessel` / `AddVessel` / `SetReentryPlasma` / 代理构建替换 / `VesselVisual` 增 AABB 字段。
- `src/TSP.Viewer/PlasmaProxyBuilder.cs`（新）：逐零件低模包络（QuickHull 或回转件专用）。
- `src/TSP.Render/Scene.cs`：`PlasmaInstance` 字段。
- `src/TSP.Render/VulkanRenderer.cs`：帧 UBO `plasmaData` 布局、气流图框/范围、多实例气流图资源（如 2D array）。
- `src/TSP.Render/VulkanRenderer.Passes.cs`：`RecordAirstreamPass`（每实例/数组层）、`RecordPlasmaPass`（GlowPass 真画、sheath、group）。
- `src/TSP.Render/ShaderSources.Reentry.cs`：`AirstreamSample` 越界与米制 bias、`PlasmaMesh*` 用米制 lift/局部权重、streak/sheath 几何。
- `src/TSP.Viewer/Program.cs`：每个 fleet 成员调用 `SetReentryPlasma`（按实例 group）。
- `tests/TSP.Render.Smoke/Program.cs`：新增/更新断言。
- `AGENTS.md §3.10`、`docs/reentry/0001-reentry-effects-plan.md`、`docs/decision-log.md`。
