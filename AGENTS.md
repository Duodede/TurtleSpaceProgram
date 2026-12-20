# AGENTS.md — TurtleSpaceProgram（TSP）

乌龟为主角的航天模拟游戏。C# / .NET 10 + BRUTAL 框架，引擎层由我们自己在框架上搭。
给所有在此仓库工作的编码 agent 的长期上下文与硬性规则。**动手前先读完本文件**。
（本文件描述的是**合并后**的形态；合并的决策与回滚点见 `docs/adr/0012-render-merge.md`。）

---

## 1. 这是什么项目

- KSP 风格的 3D 航天模拟：层级轨道（patched conics）、机动节点、有限推力点火、SOI 切换、
  转移规划、零件装配、Bepu 地面接触、程序化行星地表。
- 主角是一只乌龟，但**玩法侧还没做**。当前的"玩法"是可复现的工程验证：轨道数学、点火、着陆、
  地形 LOD、渲染。
- 两人协作、碎片时间、AI 辅助开发（vibecoding），娱乐项目。因此：
  **窄而精 > 广而糙**，一次只改一个模块，改完必须能构建 + 测试 + 说明。
- 目标机：GTX 1050 / Iris Xe 级，1080p 30fps；Windows x64 首发，Vulkan 1.3。

## 2. 仓库结构与两层分界

```
TSP.slnx                          解决方案（src 3 个 + tests 2 个 + tools 2 个）
src/TSP.Core/                     玩法与物理层（headless）
src/TSP.Viewer/                   可执行程序：窗口 + 帧循环 + ImGui + 渲染提取
src/TSP.Render/                   渲染器（HDR 前向 PBR + 尾焰栈 + 求解器）
tests/TSP.Core.Tests/             xunit，238 项
tests/TSP.Render.Smoke/           渲染器 headless 冒烟（退出码 0 = 全过）
tools/TSP.Sandbox/                数值体检 CLI
tools/TSP.TerrainGen/             地形素材强制重生成 CLI
tools/TSP.Shot/                   截图裁剪/放大/求差（在磁盘上，不在 slnx 里）
scripts/                          启动脚本：play（不编译）/ test-window / build / run-viewer / run-tests / open-log
data/terrain/                     地形素材（height/color 不入库，detail 四张灰度图入库）
docs/                             决策记录 + ADR + 计划（尾焰计划在 docs/plume/）
artifacts/screenshots/            截图输出（gitignore）
logs/                             viewer 的落盘日志与崩溃现场（gitignore）
Engine/BRUTAL/                    框架上游快照（独立 git 仓库，gitignore，只读）
```

**两层分界（最重要的一条）**

| 层 | 内容 | 依赖 |
| --- | --- | --- |
| `TSP.Core` | 轨道/开普勒求解、机动节点、转移规划、零件与装配、姿态动力学、Bepu 地面接触、地形高度场/LOD/patch 缓存、`MeshData`（纯数据） | 只引 `BepuPhysics`，**不引任何窗口/图形包**，能无 GPU 跑 |
| `TSP.Render` | Vulkan 设备、交换链、管线、pass、网格/纹理上传、尾焰、IBL | 只引 `Ahwoo.Brutal.*` 包，**不引任何游戏层工程** |
| `TSP.Viewer` | 开窗、把 Core 的状态**提取**成 `Scene`、喂时间、ImGui、窗口缩放 | 引 Core + Render |

- **玩法与物理住在 `TSP.Core`。渲染工作不许改它。** 需要顶点色、UV、切线、更多颜色通道，
  在提取层做转换，不要动 Core 的 `MeshVertex`；需要更多地形细分，改 `TerrainLodSettings` 要单独说明理由。
- Core 的可 headless 性（`dotnet test` 不需要显卡）是**测试策略的基础**，不要为了渲染把它弄坏。
- 渲染器不认玩法概念。它只认 `Scene` / `MeshData` / `TextureSource` / `PlumeInstance`。
  想加"这艘船在烧哪台机"这种信息，改的是 `Scene` 的字段，不是往渲染器里塞 `Vessel`。

## 3. 渲染器架构

### 3.1 文件分工（一个类，八个文件）

| 文件 | 内容 |
| --- | --- |
| `VulkanRenderer.cs` | instance/device/queue/VMA、交换链与 image view、管线创建、`DrawFrame` 录制顺序、resize 入口、`Summary` |
| `VulkanRenderer.Passes.cs` | 各 pass 的录制：阴影、点光阴影、场景、粒子、透明、SSR、合成、平面反射、探针、bloom |
| `VulkanRenderer.Resources.cs` | 交换链尺寸的资源、纹理/网格上传、`AddMesh/UpdateMesh/RemoveMesh`、`Dispose`、与着色器对齐的 UBO 结构体 |
| `VulkanRenderer.Ibl.cs` | GPU 端 IBL 烘焙（天空、辐照度、预过滤链） |
| `VulkanRenderer.PlumeSim.cs` | 求解器路径：compute 管线、乒乓缓冲、每台机的 3D 体积纹理 |
| `VulkanRenderer.WaterfallPlume.cs` | Waterfall 分层锥 draw 路径（默认） |
| `VulkanRenderer.Lines.cs` | 屏幕空间线 overlay（星空/轨道/标记） |
| `VulkanRenderer.Ui.cs` | ImGui 的 legacy `VkRenderPass` overlay（**渲染器里唯一不用动态渲染的地方**） |

着色器源码分四个文件：`ShaderSources.cs`（PBR/天空/粒子/合成/IBL/线）、`ShaderSources.Plume.cs`（求解器体积）、
`ShaderSources.PlumeSim.cs`（求解器 compute）、`ShaderSources.WaterfallPlume.cs`（分层锥）。
所有 GLSL 以 C# 字符串常量形式内嵌，运行时用 `Brutal.ShaderC` 编译成 SPIR-V。

### 3.2 场景与材质（host API）

- `Scene`（`Scene.cs`）：扁平数组，无场景图。`Objects` + `ObjectCount`、`Camera`、`Lights`（≤ `MaxLights` = 8）、
  `Ambient`、`Exposure`（默认 0.7）、bloom 三参数、`Particles` + `ParticleCount`、`Plumes` + `PlumeCount` + `PlumeTime`、
  `Lines` + `LineCount`、`Sky`、`Background`，以及反射/SSR/软粒子/透明折射/地面平面的开关与强度。
- `SceneObject`：`Model`（`float4x4`）+ `Material` + `MeshIndex`（**是 `AddMesh` 返回的 handle，不是数组下标**）。
- `Material`：金属度-粗糙度（glTF 2.0 参数化）。`BaseColorTexture` / `MetallicRoughnessTexture` / `NormalTexture`
  是**渲染器纹理表里的下标，-1 = 无贴图**，表容量 `MaxTextures` = 16（构造时传入 `TextureSource[]`）。
  `AlphaMode`（Opaque / Mask / Blend）、`DoubleSided`、以及三个反射开关（`PlanarReflection` / `ReflectionProbe` /
  `ScreenSpaceReflection`）。
- `MeshVertex`：`Position`(0) `Normal`(1) `Uv`(2) `Tangent`(3, w=副切线手性) `Color`(4)。
  **字段顺序就是着色器 attribute location，是契约。** 顶点色与 `BaseColor` 相乘，是线性的，白色 = 无干预。
- `SceneLine`：调用方已经投影好的 NDC（`-1..1`，y 向下）+ 深度 + 线性颜色。
  星空、轨道线、机动节点、HUD 标记全部降维成它——渲染器不需要知道"轨道"是什么。
- 三角形的绕序约定见 `docs/adr/0005-winding-and-normal-map-conventions.md`：从外侧看逆时针，
  `FrontFace = CounterClockwise`，法线贴图 +Y 朝上（OpenGL 风格）。

### 3.3 Pass 顺序（改 pass 前先看这里）

固定在 `VulkanRenderer.DrawFrame` 里的录制顺序就是架构：

```
solver plume ladder（仅 PlumeStyle.Solver）
→ 太阳阴影        RecordShadowPass          2048² 深度图，纯顶点管线，5×5 PCF
→ 点光阴影        RecordPointShadowPass     第一盏点光的 6×512² 2D-array 深度图，写线性距离/range
→ 探针捕获        RecordProbeCapturePass    6 面 256² HDR array，捕获后 blit 出 mip
→ 平面反射        RecordReflectionPass      镜像相机，半分辨率，不透明几何 + 天空
→ 场景 pass       RecordScenePass           Opaque/Mask + 天空，HDR + 4× MSAA，只写不 resolve
→ 粒子 pass       RecordParticlePass        粒子 + 尾焰，结束时 resolve；随后 RecordLinePass 画线
→ 透明 pass       RecordTransparentPass     独立颜色目标（Load 只读深度），片元做屏幕空间折射，再 resolve
→ SSR             RecordSsReflectionPass    屏幕空间光线步进，按 alpha 掩码命中
→ Bloom           RecordBloomPass           半分辨率 5 级链
→ 合成            RecordCompositePass       Exposure → ACES → sRGB → 抖动，写交换链
→ UI overlay      RecordUiPass              ImGui，legacy VkRenderPass（Load/Store，FinalLayout=PresentSrcKHR）
```

为什么顺序是硬的（全是**不报错**的故障，只能靠这条表排查）：

- 软粒子要采样场景深度、SSR 要采样"最终且可采样"的颜色、透明要采样场景色——它们都必须排在 resolve 之后。
- 透明物体在**线 overlay 之后**画，所以透过玻璃看到的线是已画好的像素。
- 线 overlay 深度测试开、写入关；星空在天空 pass 里（`SkyMode.Space` 就是"没有大气"的天空），
  不参与深度，也不该由线层再画一遍。
- 阴影 pass 之后的 barrier 要包含 `LateFragmentTests`（点光 pass 用 `gl_FragDepth` 写深度）。

### 3.4 帧在飞与网格句柄规则

- **一帧在飞。** 一个 command buffer、一个 `_frameFence`；`DrawFrame` 开头 `WaitForFence`，
  所以 per-frame 上传（UBO、镜像 UBO、探针 UBO、粒子 SSBO、线缓冲）都在等过 fence 之后写。
  不要自己加第二个 fence/command buffer 去"提高并行"，那会把所有资源的生命期假设推翻。
- **渲染器拥有 GPU 资源。** 调用方只拿到 handle，不要自己 `DestroyBuffer`。
- `AddMesh(MeshData) → int`：返回**稳定的 handle**（内部是 `_meshes` 的下标），可以长期持有。
- `UpdateMesh(handle, mesh)`：原地换内容。地形 patch 的 LOD 变化**必须**走它，不要 Remove + Add。
- `RemoveMesh(handle)`：把槽置空，缓冲**在下一帧边界**（等过 fence 之后 `FlushPendingMeshFree`）才释放。
  因此"这一帧不再画"可以立刻调用它，不需要自己等 GPU。
- **被 `RemoveMesh` 掉的 handle 不会被复用。** handle 数是单调增长的，别设计"回收再分配"。
- 材质纹理、光源、粒子都有固定上限（16 / 8 / 4096）：超了是被截断，不是报错。

### 3.5 坐标、单位与浮点原点

- 世界坐标是 **`double3`**（行星际量级，米）。渲染坐标是 **`float3`**。
- **世界 → 渲染的相对化只准在一处做**：`CameraRelative.ToLocal(world, focus)`（`CameraRelative.cs`）。
  它先减焦点、再窄化成 float；批量版 `ToLocal(ReadOnlySpan<double3>, in double3, Span<float3>)` 用于提取循环。
  别处不许出现第二套坐标换算——浮点原点方案能审计，正是因为只有这一处。
- `Camera`（`Camera.cs`）是右手系透视：`Position/Target/Up/FieldOfView/Near/Far`，行向量矩阵（`p * M`），
  投影里 `Y.Y = -Y.Y` 翻 Y 以匹配 Vulkan 裁剪空间。**翻 Y 只发生在投影矩阵里，顶点数据不跟着翻。**
- 单位：米、秒、千克、弧度。时间用 `double` 秒；角度只在 UI 层出现。
- 近/远平面**按视图分别算**（地图视图与飞行视图差几个数量级）：共用一套公式会把 10 m 级飞船裁掉，
  或让轨道线与星球分不开。经验公式与两次回归在 `docs/decision-log.md`「近远平面」两节。
- 天体球"防缝膨胀"1.002 那类 hack 是刻意的，别当 bug 修掉。

### 3.6 地形流式传输规则

地形在 Core 里是 `CubeSphere` + 四叉树 + 高度图采样，**在渲染器里就是一堆普通网格**。

- 每个可见 patch 一个 handle：首次出现 `AddMesh`，LOD 变化 `UpdateMesh`，视线外 `RemoveMesh`。
  **不要**每帧重建全部 patch，也不要每帧 Add/Remove（handle 不复用，会无限增长）。
- patch 的连接方式与分辨率无关：索引表只按分辨率建一次（`TerrainPatchMesh.BuildIndices`）；
  顶点数 = `(res+1)² + 4(res+1)`（主体 + 四条裙边），索引数 = `res²·6 + 4·res·6`。
- **状态按天体分开存**：`TerrainLodState`（迟滞 `CollapseHysteresis = 1.8`）、`TerrainPatchCache`（容量 3072 / 天体，
  `staleFrames = 120`）。缓存键是 `(面, 深度, u, v)`，**键里不含天体 id**——共用会直接画出别人的地形。
- 顶点暂存区、LOD 结果数组、patch 记录数组全部在循环外预分配。地形准备段是每帧最重的一步（命中缓存时仍约 20 ms），
  在里面 new 数组会把帧时间拉成锯齿。
- Core 的 `MeshData`（`TSP.Core.Rendering`，9 float 顶点：position/normal/color）与渲染器的
  `MeshData`（`TSP.Render`，`MeshVertex[]` + `uint[]`）**不是同一个类型**。转换在提取层做：
  UV 补 0、切线用 `MeshVertex.DefaultTangent`、颜色直接搬。
- **按天体距离分两档渲染**：相机离地表 ≤1.5×半径时画地形 patch 壳；超过 1.5×半径时
  不生成/不上传任何地形 patch，改画启动时烘好顶点色的**天体球**（`TerrainSimplifyEnterMultiple` /
  `ExitMultiple = 1.3` 迟滞防边界抖动）。远距星球靠这颗球保持稳定，别把 LOD 壳留到远距——
  天体尺度下统一深度缓冲的分辨率不够，正反面/多层 patch 会 z-fighting 成"贴图闪烁"。
- **天体球与地形材质必须单面（`DoubleSided = false`）**：Core 绕序是从外侧看逆时针，与渲染器
  `FrontFace = CounterClockwise` 一致；开双面会把球/地形的背面也画进来，在 10⁶ m 尺度下
  与正面撞深度——表现是整颗星球贴图闪烁和近距边缘闪烁。飞船零件仍可双面（小尺度无害）。
- 地表细节贴图（四张 512² 灰度图，`data/terrain/detail/`）走渲染器的纹理表 + triplanar 采样，
  **不要**为它新开描述符或第二套采样器。缺图/指纹不符时 Core 会自动生成（`TerrainDetailAssets.LoadOrCreate`）。
  实现契约：
  - 纹理表槽位 0..3 = 草/岩/沙/雪（`TerrainDetailKind` 顺序；Viewer 启动时 `srgb: false` 上传，
    `terrainDetailTextureBase = 0`）；
  - `Material.DetailTextureBase`：-1 = 无细节（默认）；否则为起始槽，四槽必须连续。地形材质设它，
    天体球、飞船零件、glTF 材质不设；
  - push constant 恰好 128 字节（Vulkan 最低保证），**不要再加字段**：`materialFlags` bit 5 = 启用，
    bits 8..11 = 起始槽（`VulkanRenderer.Passes.cs` 的 `DrawObject` 编码，`PbrFragment` 解码）；
  - 片元用 `vDetailPosition`（顶点本地位置 × 模型尺度，米）做 triplanar（约 10 m 一张图），
    **不能用 `vWorldPosition`**——它是相机相对坐标，镜头一动纹理就滑。顶点色选层（雪/沙/岩/草）、
    4 km 处淡出、`vColor.b - vColor.r` 判水体不采样；灰度均值约 0.75，调制 `0.25 + texel` 均值 ≈ 1.0。

### 3.7 尾焰输入契约（`Scene.Plumes`）

- 默认路径 **Waterfall 分层参数化**（`Scene.Plume = PlumeStyle.Waterfall`）：每台发动机
  **4 次加性 draw**（`core` / `sheath` / `haze` / `glow`，`MaxDrawsPerPlume = LayerCount - 1`），
  模板里第 5 层 `shock` 只占位、不产生 draw。**没有 compute、没有 3D 纹理、没有重采样**；
  气压变化在下一帧直接变成顶点位置（`Plumes/PlumeOutline.cs` + `WaterfallMesh.cs`）。
- 求解器路径（`PlumeStyle.Solver`）仍在：compute 管线 + 乒乓缓冲 + 每台机的 3D 体积纹理 + 体积积分。
  它在**帧最前面**跑（`RecordPlumeLadder`），因为后面的尾焰 pass 要采样它刚写出的场。
- 输入字段（`PlumeInstance`，`RocketPlume.cs`）：
  `Position`（渲染空间）、`Direction`（背离喷口）、`Throttle`（0..1，稳定后的值）、`IgnitionTime`
  （阀门开启时刻；负值 = 已经稳定运行）、`Ignition`（`EngineIgnitionState`，**程序每帧写回**）、
  `Length`、`ExitRadius`、`Fuel`（Kerosene/Methalox/Hydrolox/Hypergolic/Solid）、`Nozzle`、
  `AtmosphericPressure`（0 = 真空，1 = 海平面 101.325 kPa）、`Distortion`、`EmissionScale`。
- 实际油门用 `PlumeInstance.EffectiveThrottle`（= `Throttle × Ignition.Throttle`），
  不要读裸 `Throttle` 判断"这台机现在亮不亮"。
- 点火瞬态是纯函数：`EngineIgnition.Evaluate(secondsSinceLightUp)` → `EngineIgnitionState`
  （`Throttle/ChamberScale/Combustion/ShockPhase`）。填充 60 ms、额定 250 ms、18 Hz 振铃、
  起动激波 120 ms 扫过全场；程序每帧按 `IgnitionTime` 求值写回，渲染器只读。
- 上限 `Scene.MaxPlumes` = 8。`WaterfallPlume.BuildDraws` 在帧路径上**零分配**，不要在里面加 `new` / LINQ。

### 3.8 天空、IBL 与反射

- `Scene.Sky`：`Atmosphere`（程序化大气**叠在星空上**，与 IBL 烘焙共用同一天空函数）、`Space`（同一趟天空 pass，
  大气权重强制为 0，只剩星空）、`None`（清成 `Scene.Background`）。
  **当前实现：地图视图用 `None`（清成 `Background` + 线层星星），飞行视图用 `Atmosphere`，由 `Scene.SkyAir` 按高度决定
  蓝色占多少。** 天空 pass **不再**只是贴一张烘焙好的天图：它每条像素现算大气渐变 + 太阳 + 星空，
  所以 `SkyMode.Space` 也是"有星星的天空"，不需要调用方再画线。
- `Scene.SkyAir`（0..1）是大气在星空前面的份额，`SkyMode.Space` 下被强制当 0；调用方用
  `SkyModel.AirFactor(高度)` 求它（高斯，`AirFadeHeight = 40 km`：10 km ≈0.94、20 km ≈0.78、40 km ≈0.37、60 km ≈0.10）。
  尾焰的 `PlumeInstance.AtmosphericPressure` 用的是**另一条**曲线 `SkyModel.PressureAtAltitude`
  （密度指数，8 km）：可见的蓝天是整个气柱散射出来的，比喷管感受到的密度活得久得多，把两者混用会让天空在 30 km 就黑掉。
- `Scene.SkyUp` 是天空的"上"：世界是行星中心的，**+Y 不是任何地方的地垂线**。提取层每帧传当地径向
  （`RenderExtract.SetSkyUp`），否则地平线画错位置、整个背景变成渐变的下半球（那个半球是暗的）。
- IBL 分两半：CPU 算 split-sum BRDF LUT（`IblMaps.CreateBrdfLut`，64²，128 采样，8 位数据贴图）；
  GPU 在启动时烘焙天空 1024×512、辐照度 32×16、预过滤镜面链 512×256 × 8 级，全是 RGBA16F
  （`VulkanRenderer.Ibl.cs`，三个全屏 pass，参数走 push constant）。
- 天空函数只在 `ShaderSources.SkyPrelude` 里写一份，烘焙着色器与天空 pass 都 include 它：
  **改天空色只改这一处**，否则地面反射与背景对不上。`SkyPrelude` 带 `#version` 行，用它就得排在最前。
  烘焙用的是规范 +Y-up 帧（环境贴图不按当地垂线重定向），这是唯一剩下的近似。
- 星空是程序化的：两层抖动网格（亮星 + 尘埃），星点半径按 `frame.postParams.z`（1/高度）换算成像素，
  所以换分辨率不会变大变小；哈希里的 `sin(theta)` 用来抵消等距柱状投影在两极的密度堆积。
  它只活在天空 pass 里，不参与深度；调用方的 `Scene.Lines` 星星只留给地图视图（飞行视图再画就重了）。
- 反射三件套各有开关与材质位：平面反射（`Scene.PlanarReflectionEnabled/Height/Strength` +
  `Material.PlanarReflection`，镜像相机的 up **不要取反**）、六面探针（`ReflectionProbeEnabled/Position/Range/Strength` +
  `Material.ReflectionProbe`，粗糙度走 blit 出来的 mip）、SSR（`ScreenSpaceReflectionEnabled/Strength` +
  `Material.ScreenSpaceReflection`，掩码写在 PBR 输出的 alpha 里）。平面反射与探针的天空走同一个 `SkyPrelude`，
  所以它们在轨道上反射的是星空。
- **主深度图必须带 `SampledBit`**：软粒子与 SSR 都要采样它。漏掉时带样是 0（不报错），
  表现为"软粒子不淡出、SSR 一条命中都没有"。排查先看这里。

## 4. ImGui 与窗口

- 窗口：GLFW + `GLFW_NO_API`，Vulkan 表面由 GLFW 创建。开窗前先碰一下 `Vulkan.GetInstanceProcAddr`
  （GLFW 找的是 BRUTAL 自带的 loader `libVulkanEx`，不是 `libvulkan.1`）。
- ImGui 的 Vulkan 后端（`VulkanBackend`）只接受**传统 render pass**，不接受动态渲染。渲染器为此保留一条
  legacy 单附件 pass（`VulkanRenderer.Ui.cs`，`IFrameUi.Record(commandBuffer, imageIndex)`）。
- 实现 `IFrameUi` 的一侧负责：建与 `renderer.UiRenderPass` 兼容的管线、用 `renderer.SwapchainFormat` 建、
  per-image 资源数量对齐 `renderer.SwapchainImageCount`、`MinImageCount` 用 `renderer.SwapchainMinImageCount`。
- 窗口默认 **1920×1080**（`--size WxH` 覆盖），**可缩放**；UI 以 1320×900 为设计基准按高度等比缩放
  （`RenderHost.UiScale = height / 900`，HUD 像素常量乘它，ImGui 用 `style.FontScaleMain` + `ScaleAllSizes`）。
- resize 由渲染器负责（`renderer.Resize(w, h)`）：尺寸变了重建交换链；表面过期（含帧失败后的恢复）即使尺寸不变也重建。
- UI 侧的 framebuffer 指向正在退役的 image view，所以先拆 framebuffer 再拆交换链资源。**overlay 的
  `VkRenderPass` 在同格式 resize 时保持同一个对象**：ImGui 1.92 的纹理 id 是烘焙进后端的，重建后端会让旧纹理 id
  失效并在下一帧抛 `ImDrawCmd ... wasn't uploaded`。只有 pass 或 image count 真变化时才重建 ImGui 上下文。
- 导航球（`src/TSP.Viewer/NavBallRenderer.cs`）是 ImGui 前景 drawlist 自绘的 2D 仪表，不碰 3D 渲染：
  - 球面填充、经纬网/地平线、六个矢量标记**共用**同一个 `ToBall` 投影（世界方向 → `(dot d,R / U / F)`）；
    屏幕中心 = 船头（体 +Y），屏幕上 = 滚转参考（体 +Z），右 = `forward × up`。
    任何一类元素另写一套投影，旋转时就会“网格转了、点没跟着走”。
  - 蓝 = 朝径向（天空），橙 = 朝地心；经纬网以当地径向为极轴（θ = 90° 是地平线，也是蓝橙分界）。
    只在 Z > 0 的前半球渲染；**标记淡出按环到球轮廓的剩余像素算**（环有半径，必须在碰到球轮廓前淡到 0，
    否则环会画到球外的游戏画面上）。
  - 输入必须是世界方向：`shipAxis` / `rollAxis` / `radialNow` / `vessel.VelocityAt(simTime)`（地面/点火时解析
    轨道不可信）；速度 < 5 cm/s 判静止、速度近纯径向时法向无定义，对应标记不画；径向 ± 永远画。
  - 六点配色：速度 ± 绿、径向 ± **淡蓝**（与 KSP 一致）、法向 ± 紫、节点/推力蓝。
  - 自转参考系适配：所有方向参数必须来自**同一个参考系**；经纬网经度零点用参数 `spinAxis`（自转轴，默认世界 +Y）。
    自转上线时调用方传地表参考系里的径向/速度（或先减自转线速度）并按需传入自转轴，`NavBallRenderer` 本身不用改。
  - **手写 ImGui 顶点必须带白色像素 UV**：`list.PrimVtx(pos, uv, col)` 的 uv 要用
    `ImGui.GetFontTexUvWhitePixel()`；传 (0,0) 会采到透明像素，整片三角形不可见（踩过，不报错）。
    `ImColor8` 不公开通道字段，alpha/shade 在自有的 `Rgba` 结构里算完再构造。
- **姿态与方向约定**（2026-12-19 定，`ProgradeFrameTests` 钉住）：
  - 体轴：+Y = 前（船头 / 推力轴），+X = 右，+Z = 背；右手系 X×Y=Z。
    发射台（`PlaceOnSurface`）：前 +Y 朝上（地表法线）、右 +X 朝东、背 +Z 朝南（与 KSP 一致）。
  - `LocalFrame`：自转轴 = 世界 +Y（北极）；自西向东自转 / 公转 / 入轨都是绕 +Y 正方向，
    `EastAt(radial) = normalize(Y × radial)`、`NorthAt`。行星/卫星公转和 `--orbit` 低轨已经顺行（h·+Y > 0）。
  - 键位：**W/S = 低头/抬头**（W → 朝腹部 −Z 转 = Control.Pitch −1；S → 朝背部 +Z 转 = +1）。
    从发射台竖直姿态按 W 低头，水平时背朝上/腹朝下（导航球蓝在上橙在下）。
    A/D = 左/右偏航，Q/E = 从尾部朝前看逆时针/顺时针滚转（E = +Roll = 绕 +Y）。
    力矩映射：Pitch → 绕 X，Roll → 绕 Y，Yaw → 绕 Z（`AttitudeController.ManualTorque`）。
  - SAS（`SasMode`）：T = SAS 总开关（关着按 T 进入 Hold；任意模式按 T 关闭）；导航球左侧有**八个独立按钮**
    `Stability / Node / Prograde / Retrograde / Normal + / Normal - / Radial Out / Radial In`，点击直接切模式
    （当前模式高亮加 `> ` 前缀）；面板/日志用英文短名。不再用 V 循环。
    - **Manual（无 SAS）**：按住方向键才有手动力矩，松开力矩归零——角速度靠惯性保持，不自动刹。
    - **Hold（稳定模式）**：按住方向键旋转；**松开的那一刻把完整姿态（含滚转）记为目标**，
      `AttitudeController.TorqueToHoldOrientation` 把残余角速度刹停并锁在松手处。不按键时保持不动。
      （旧行为是松手飞回进入 SAS 时的旧方向，已被 `SAS稳定模式_松开按键停在松手位置并稳定` 推翻。）
    - **六个方向模式**：Target 每步用 `StateAt(_syncTime)`（`SyncTo` 记下的当前时刻）重算——
      Prograde = v̂、Retrograde = −v̂、Normal = (r×v)̂、AntiNormal = −(r×v)̂；
      **RadialOut/In = 轨道径向 `±(Prograde × Normal)`（`OrbitBasis.Radial`，垂直于速度），不是地面上下**。
      导航球蓝/橙半球已经表达地面上下；椭圆轨道上轨道径向与位置径向差一个飞行路径角。
      由 `TorqueToAlign` 只控船头方向（阻尼项刹住滚转速度，但不锁滚转角度）。速度 < 0.05 m/s、
      纯径向（r×v≈0）时目标无定义，退回当前指向不乱转。手动输入仍可临时接管，松手后继续跟踪方向。
    - **TrackDirection（NODE）**：节点自动对准。节点存在时只在 SAS 为 Manual 或 TrackDirection 时接管，
      玩家选了 Prograde 等方向模式不被每帧覆盖；节点消失后 TrackDirection 自动回 Manual。
    - `TorqueToAlign` / `TorqueToHoldOrientation` 的死区只在"误差与角速度都小"时归零；
      松手时目标≈当前指向仍有残余角速度，必须继续阻尼才能刹住。
  - ⚠️ **GLFW 按键处理必须把 `GlfwKeyAction.Repeat` 当成"按住"**：轴类键（WASD/QE/Shift/Ctrl）用
    `down = action is Press or Repeat`；一次性开关（T/M/R/G/Z/X/数字键等）只在真正的 `Press` 边沿触发。
    以前把 Repeat 当松开，系统重复延迟（约 0.5 s）后键状态被置 false——按住方向键转一小会儿
    力矩突然掉光/停止，就是这条导致的。
  - 初始/对齐姿态：`AlignThrustAxis` 让背部 +Z 朝当地天顶（轨道水平飞行 → 导航球地平线水平）；
    方向近径向时退化为"右朝东"。**别只构造 `PointingAlong(dir)` 不带滚转参考**——滚转任意会让地平线竖着。
- **时间加速**：档位表 `[1, 5, 10, 100, 1e3, 1e4, 1e5, 1e6, 1e7]`，下标硬编码都跟着表走（加 5x 时整体右移过）。
  发动机开启（`vessel.IsBurning`：节点点火或手动推力）时最高 **5x**，并且**把选择的挡位写回**
  （`ClampEngineWarp`，每帧推进前后各一次）而不是只做局部限速——否则关机时会瞬间弹回旧高挡。
  面板与状态日志显示**实际生效倍率** `effectiveScale`（被对准/地面 1x 限速时面板写成 `warp 1x (set 5x)`）。
- **地图视图朝向与遮挡**（2026-12-19 夜，总师报"朝东飞但地图里朝左"）：
  - 相机 up = 世界 +Y（北极）在屏幕上的投影 → 北极始终朝上；地图 pitch 锁在 `[0.06, 1.45]`
    （`MapPitchMin/Max`）→ 相机只在北侧上方俯视，顺行（h=+Y）轨道在屏幕上是逆时针（近侧左→右）。
    旧下限 −1.45 能拖到南侧；从南看顺行变顺时针，像星系南北颠倒。
  - 两个让地图线"永远浮在星球前面"的坑：
    ① `LineOverlay.ClipSegment/DepthAt` 的深度上限**不能是 0.999**：地图 near/far 比很大时全部真实深度都在
      [0.999, 1)（星球表面 ≈0.9994），钳到 0.999 等于把每条线和每个标记都钉在星球前面；用 `0.999999`。
    ② 场景 pass 的深度附件 `StoreOp` 必须是 `Store`（不能 `DontCare`）：后面粒子/线/透明/SSR 都采样它；
      `DontCare` 下驱动可丢弃，实测读回清屏值 1.0，线着色器的深度丢弃永不触发（软粒子/折射同理）。
  - 标记：有世界位置的（飞船、机动节点）用 `LineOverlay.DepthAt` 传真实深度，被星球挡住就不画——
    否则飞船在背面时标记仍穿过盘面自右向左滑，看起来就是"朝左飞/逆行"；< 5 px 的远处天体标记仍钉 Depth 0。
- `VK_ERROR_OUT_OF_DATE_KHR` 不抛异常：acquire/present 之间窗口改尺寸时置 `SwapchainOutOfDate`，下一帧重建。
- **帧内异常不许把帧循环弄死**：`_frameInFlight` 只在真正 submit 过时为 true，失败路径 `WaitIdle` → 置
  `SwapchainOutOfDate` → 下一帧重建；否则下一次 `WaitForFence` 会等一个永远不会 signal 的 fence（32 km 卡死就是这么来的）。

## 5. 构建、运行与验证

```powershell
# 改完代码：构建一次（Release）
scripts\build.cmd

# 日常启动：不编译、不 restore，直接跑已构建的 exe（秒开）
scripts\play.cmd
scripts\play.cmd --map
scripts\play.cmd --size 1920x1080
scripts\play.cmd shot ground        # 渲染 120 帧到 artifacts\screenshots\ground.png

# 改完代码想“构建 + 启动 + 退出后打印日志尾部”
scripts\run-viewer.cmd

# 全量验证：xunit + 渲染冒烟（headless）
scripts\run-tests.cmd
```

Viewer 的开关（**全部以 `src/TSP.Viewer/Program.cs` 的解析代码为准**）：

| 开关 | 作用 |
| --- | --- |
| （默认） | 地面起步：船放在母星阳面地表，接触由 Bepu 解算；飞行视图 |
| `--orbit` | 轨道起步（合并前的主分支行为） |
| `--map` | 地图视图（星系全景、轨道规划）；飞行视图是默认，没有 `--flight` 解析器 |
| `--no-bepu` | 地面接触退回自研弹簧-阻尼 |
| `--no-attitude` | 关闭姿态物理 |
| `--no-terrain-cache` | 关掉地形 patch 缓存（A/B 基线，帧率会掉到个位数） |
| `--shot <path>` | 在第 40 帧把**渲染结果**回读存成 PNG（扩展名会被改成 `.png`），然后退出 |
| `--shot-frame <n>` | 改截图帧号 |
| `--size WxH` | 窗口初始尺寸，默认 `1920x1080`（窗口可自由缩放，UI 按高度等比缩放） |
| `--frames <n>` | 开窗跑 n 帧后自动关闭（`scripts\test-window.cmd` 的后端；0 = 一直跑） |
| `--burn <秒>` | 启动后满油门烧指定时长（无人值守点火验证） |
| `--demo` / `--demo --hold` | 自动规划并执行 Tulth→Tunar 转移；`--hold` 停在节点上目检 |
| `--coast` | 只点火不捕获，一路滑行（复刻崩溃现场用） |
| `--alt <km>` / `--ma <度>` / `--inc <度>` | 初始轨道高度 / 平近点角 / 倾角（目检地形、极轨） |
| `--inspect <天体>` / `--distance <米>` | 把相机搬到某天体旁目检；`--distance` 覆盖视距 |
| `--spin <度/秒>` / `--pitch <弧度>` / `--stress` | 绕焦点匀速转 / 压向地面 / 相机与视图压力测试 |
| `--side-velocity <m/s>` | 落地后给横向初速（贴地横飞、弹道线） |
| `--trace-panel` | 面板每次数字格式化前落盘，定位"格式化里崩" |
| `--crash-test` / `--crash-test-overflow` | 自毁开关，验证崩溃取证链路 |

- **落盘日志是唯一的崩溃证据**：`logs/viewer-*.log` + `logs/last-stage.txt`（`src/TSP.Viewer/Diagnostics/Log.cs`）。
  `scripts\open-log.cmd` 打开最新一份。窗口崩溃时 cmd 会跟着消失，控制台里的堆栈等于没写，所以 `Log.Open(args)` 必须最先调用。
- 截图**只认程序内回读**（`--shot`），不要用桌面截图做验收：窗口被压住、息屏、位置漂移都会毁掉证据。
  截图统一落在 `artifacts\screenshots\`（gitignore）。`tools/TSP.Shot` 可以裁剪放大与求差（`--diff a.png b.png`），
  判"改了没有"要看差异图，别只看缩略图。
- **渲染器这一侧只有一个 headless 冒烟工程**：`tests/TSP.Render.Smoke`（普通 Exe，不是测试框架，
  退出码 0 = 全过，非 0 带失败原因）。它只引用 `TSP.Render`，覆盖相机相对提取、图元拓扑与绕序、
  相机矩阵、光源选择与点光阴影面映射、透明排序、BRDF LUT、尾焰（点火时序、喷管与光谱、求解器打包/稳定性、
  Waterfall 曲线/模板/激波站位、负 Gerstner 剖面）——**不需要显卡**。
  它已经在 `TSP.slnx` 里（`dotnet build` 会带上），但要单独跑才有退出码：

  ```powershell
  dotnet run --project tests/TSP.Render.Smoke   # 退出码即结果（含尾焰全高度段回归）
  ```

  它守的是**不需要显卡**的那部分（数学、拓扑、打包、曲线），动态画面仍要靠开窗 + 多视角 `--shot` 目检 +
  `TSP.Shot --diff` 对比。两样都要跑，别只跑一样。
- **权限边界**：运行/开窗测试（`scripts\play.cmd`、`scripts\test-window.cmd`）只执行已构建的 exe，
  在默认沙箱权限下即可，**不要为了开窗而提权**；受限沙箱里只有 `dotnet build`/restore 会因命名管道
  （`MSB3883 / \\.\pipe\dotnet_...`）或 TLS 被拒，那一步交给用户终端或单独授权，**不要为此改项目文件**。

## 6. 两条历史的由来（读 `git log` 前先知道）

- 仓库由两条**无关历史**按文件合并而来，现在只有一套目录与命名：
  - 玩法/物理：`TSP.Core`、`TSP.Viewer`（队友仓库）；
  - 渲染：原 `ProjectTurtle.Render` 的代码按文件导入后整体改名为 `TSP.Render`——工程名、命名空间、
    测试工程、解决方案条目都已统一，`src/ProjectTurtle*`、`ProjectTurtle.sln` 在本仓库**不存在**。
- 导入不是 `git merge`：`git log` 里看不到渲染器自己的提交链。那些提交在远端分支
  `origin/fix/point-light-shadows`（`08abd9e`）上；本地旧工作树与旧分支已经清理，需要对照时从远端取。
- `EngineIgnition` 跟着渲染器搬到了 `src/TSP.Render/Plumes/EngineIgnition.cs`（`TSP.Render` 命名空间）。
- 回滚点：base commit **`5b67169`** 保留合并前的旧渲染器实现
  （`git show 5b67169:src/TSP.Viewer/Program.cs`）。详见 `docs/adr/0012-render-merge.md` §5。

## 7. 不要碰 `Engine/BRUTAL/`

- **`Engine/BRUTAL/` 是上游快照**：独立 git 仓库、在 `.gitignore` 里、只读，不作为本仓库内容提交。
- 规则是硬的：
  - 不改、不提交、不在里面放游戏代码，也不"顺手补一下框架"；
  - 需要框架没有的能力，在 `src/` 里包一层；
  - 不许凭记忆猜 BRUTAL 的 API。写之前先读 `Engine/BRUTAL/<Package>/` 的源码确认类型与签名，
    或在 `samples/` 里找现成用法。猜 API 是这类任务最常见的失败方式。
  - 框架是独立 git 仓库，更新只走 `fetch upstream main` + `merge --ff-only`。
- BRUTAL 是**框架不是引擎**：没有编辑器、场景图、渲染器、资源管线。所有架构决策都是我们的。

## 8. 代码约定（和框架一致的部分）

- 单位/坐标见 §3.5。**先改约定、再写代码**，不要默默破例；发现约定与现实冲突，先改本文件。
- **热路径零分配**：不允许每帧 `new` 引用类型、闭包、LINQ、字符串拼接、装箱。
  用 `NativeList<T>` / `Span<T>` / 池化的非托管内存。渲染循环的稳态 GC 分配必须是 0
  （标题栏/日志的字符串属于显示层开销，但别在 pass 录制里做）。
- **数据用 struct，逻辑用 static/非虚方法**；无场景图、无 ECS 框架、无 `GameObject` / `MonoBehaviour`。
  实体用 `(index, generation)` 句柄 + SoA 数组，句柄失效必须能检测。
- 非托管内存走 `Mem.Alloc` + `PtrOwner<T>`；**每段 unsafe 代码都要写清为什么必须 unsafe**。
- 命名：`PascalCase` 类型与公共成员，`_camelCase` 私有字段，`PascalCase` 常量；文件级 namespace；
  4 空格缩进；Allman 大括号。
- **注释写英文，文档与对话写中文。** 文档里的数字（阈值、分辨率、时长）要么来自代码，要么标明是实测值。
- 错误处理：初始化/资源加载用异常（`InvalidOperationException` / `IOException`，消息带路径与成因）；
  帧内热路径不抛异常，用返回值 + 日志。资源加载失败**不许静默降级**。
- 确定性：模拟固定步长（1/120 s）+ 固定系统顺序；随机数走种子化 PRNG（Core 自带 xorshift32）。
  `DateTime.Now` / `Guid.NewGuid` 不得影响模拟。
- 文件放置：新文件先想清楚属于 `src/<项目>/`、`docs/`、`tests/`、`tools/`、`data/` 还是 `logs/`；
  根目录保持现状（解决方案、README/AGENTS、忽略文件、`NuGet.Config.example`），不要往根目录加散文件；
  启动脚本进 `scripts/`，截图进 `artifacts/screenshots/`，临时物放 `_scratch/`（gitignore、随时可删）。

## 9. 渲染侧已知限制（不是 bug，是没做）

- SSR 只反射屏幕内内容；法线由深度推导，曲面与边缘会噪，没有粗糙度模糊。
- 平面反射只支持水平镜面，只作用于不透明几何，半分辨率、无粗糙度模糊。
- 探针是固定位置、固定分辨率（256² × 6）的六面捕获。
- 只有第一盏点光投射阴影；点光阴影是实心的（masked 镂空只对太阳生效）。
- 粒子只支持加性混合（因此不排序）；透明物体每帧最多排序 256 个，超出按场景顺序画。
- bloom 没有镜头污渍、色差、自动曝光。
- 天空不是散射解：蓝-白渐变、地平线雾带、太阳盘与光晕都是手调常数，只按高度整体变薄；
  没有日夜、没有日出日落、没有大气对太阳方向的响应（太阳在背面时天空照样亮）。
  IBL 只在启动时烘一次，且烤在规范 +Y-up 帧里，不跟随当地垂地线与太阳方向；
  所以"蓝天下的反射"和"蓝天下的背景"在轨道上会有偏差。
- 尾焰默认是分层锥壳（每台 4 次加性 draw）：体积感来自平面化 Fresnel + 径向衰减 + 层叠，
  不是体积积分；马赫盘是解析驻波 + 4 个显式站位软斑，不做真实激波求解；
  **没有尾焰照明、没有折射、没有热扰动**（求解器路径有屏幕空间热扰动与地形交互，但那是另一条路径）。
- 求解器路径是 3D Euler（MUSCL+HLLC，96×96×112，无湍流模型），整个场景共享 16 步/帧预算，
  不是 1:1 实时；颜色用 32 段光谱近似。
- 没有骨骼动画、没有玩法、没有存档。

## 10. 参考

- 合并决策与回滚：`docs/adr/0012-render-merge.md`
- 渲染器自身的设计：`docs/adr/0002`（前向 PBR + 动态渲染）、`0004`（IBL）、`0005`（绕序/法线贴图）、
  `0006`（尾焰栈）、`0008`（运行期求解器）、`0009`（点火/外形/颜色）、`0010`（光谱与补燃）、
  `0011`（Waterfall 分层，默认路径）
- 尾焰细节：`docs/plume/0007-plume-field-format.md`、`docs/plume/0011-plume-motion-plan.md`、
  `docs/plume/0012-plume-pressure-response-plan.md`（已被 0013 取代的路线）、`docs/plume/0013-waterfall-plume-plan.md`
- 项目决策全表：`docs/decision-log.md`
- 框架：<https://github.com/ahwootech/BRUTAL>（`Engine/BRUTAL/README.md`、`samples/`）
