# 0012. 把独立渲染器合进 TSP：谁拥有帧

- 状态：**已采纳（2026-12-15）**
- 日期：2026-12-15
- 关联：`docs/decision-log.md` §13「合入渲染分支」、`docs/adr/0002-forward-pbr-renderer.md`（渲染器自身的第一份 ADR）、
  `docs/adr/0004-image-based-lighting.md`、`docs/adr/0005-winding-and-normal-map-conventions.md`、
  `docs/adr/0011-waterfall-plume-system.md`、`docs/0007-plume-field-format.md`、`docs/0011-plume-motion-plan.md`、
  `docs/0013-waterfall-plume-plan.md`
- 源码位置：`src/TSP.Render/`（新）、`src/TSP.Viewer/Program.cs`（旧的单文件 Vulkan viewer）
- 回滚点：base commit **`5b67169`**（`feat(terrain): 三颗天体风格化地表与地图贴图，修复遮挡/近平面/星空/轨道判据`）

## 1. 背景：两个仓库，两套渲染器

这个项目同时存在两条**无关的历史**：

| | 主分支（TSP） | 渲染分支（ProjectTurtle） |
| --- | --- | --- |
| 产品 | `TurtleSpaceProgram`，KSP 风格航天模拟 | 同一款游戏的表现层试验场 |
| 命名 | `TSP.Core` / `TSP.Viewer` / `TSP.slnx` | `ProjectTurtle.Sim` / `TSP.Render` / `ProjectTurtle.sln` |
| 渲染 | 一个**单文件** Vulkan viewer（`src/TSP.Viewer/Program.cs`，4000+ 行）：自己建 instance / device / swapchain，自己写 render pass + framebuffer + ImGui 回调 | 一个**多层** HDR 前向 PBR 渲染器（`src/TSP.Render/`，14 个部分类文件）：动态渲染、4× MSAA、太阳/点光阴影、IBL、平面反射、六面探针、SSR、bloom、软粒子、透明折射，外加 Waterfall 尾焰栈与可选运行期求解器 |
| 玩法 | 轨道、机动节点、转移规划、零件装配、Bepu 地面物理、程序化地形与 LOD 缓存 | 无（渲染 demo 场景 + 尾焰试验台） |

两条历史各自都「能跑」，但不能同时存在：它们都要创建 `VkInstance`、`VkDevice`、`VkSwapchainKHR`，
都要挂 ImGui 的 Vulkan 后端，都要在窗口上 `Present`。合并的第一件事不是搬代码，而是**决定谁拥有帧**。

渲染器这一侧已经做完了合入前的准备：它把 `EngineIgnition` 从 `ProjectTurtle.Sim` 搬到了
`src/TSP.Render/Plumes/EngineIgnition.cs`，并且 `TSP.Render.csproj` 不引用任何游戏层工程
（只引 `Ahwoo.Brutal.*` 包）。也就是说渲染器现在只认 `Scene` / `MeshData` / `PlumeInstance`，
不知道轨道、飞船、任务的存在。这让「渲染器独立于玩法层」这条边界变成可验证的工程事实，而不是口号。

### 1.1 约束：ImGui 只吃传统 render pass

BRUTAL 的 ImGui Vulkan 后端（`Brutal.ImGui.Backends`）只能往 `VkRenderPass` / `VkFramebuffer` 里画，
不支持 `vkCmdBeginRendering`。渲染器其余所有 pass 都是动态渲染（`docs/adr/0002-forward-pbr-renderer.md` 决策 3），
所以交换链图像上必须留一条**legacy 单附件 render pass** 给 UI：

- `src/TSP.Render/VulkanRenderer.Ui.cs` —— `CreateUiPass` / `RecordUiPass` / `IFrameUi`。
- 附件格式 = 交换链格式，`LoadOp = Load`（载入合成结果）、`StoreOp = Store`、`FinalLayout = PresentSrcKHR`。
- 进 pass 前用一次 `VkImageMemoryBarrier` 把图像从 `PresentSrcKHR` 转到 `ColorAttachmentOptimal`。
- resize 时先拆 UI pass（它的 framebuffer 指向正在退役的 image view），再重建。

这条约束是**选型的硬边界**：任何「把 ImGui 也改成动态渲染」的方案在当前 BRUTAL 版本上都不可行，
而任何「让 viewer 自己开一个 render pass 画 UI」的方案都会重新引出 swapchain 归属问题（见 §3.2）。

## 2. 三个候选方案

### 方案 A：两个渲染器都留着，用开关切换

- `--renderer=old|new` 两套初始化、两套帧循环。
- 优点：零风险，随时 A/B。
- 否决理由：两套代码都要维护同一份窗口/输入/ImGui 初始化，两套 texture/asset 上传路径；
  任何玩法侧的改动（新的 `Scene` 字段、新的 mesh 语义）都要改两遍。这不是「共存」，是把合并的成本
  摊到之后每一次提交上。而且两套 swapchain 逻辑会各自修 bug，永远收敛不到一起。

### 方案 B：把 viewer 移植到新渲染器上，渲染器拥有帧（**采纳**）

- viewer 只负责：开窗（GLFW + `GLFW_NO_API`）、每帧把 `TSP.Core` 的状态**提取**成 `Scene`、调 `DrawFrame`、喂帧间 delta。
- 渲染器拥有：`VkInstance` / `VkDevice` / queue / swapchain / image view / 每帧 fence 与信号量 / ImGui 的 render pass。
- 优点：一条帧循环、一套资源生命期、一处 resize 处理；`TSP.Core` 一行不改；旧渲染器的全部代码留在
  git 历史里，需要时按文件抄回来（见 §5）。
- 代价：viewer 的 Vulkan 代码**全部作废**。它现在含的旧管线（线框 + 半兰伯特 + 地图/飞行双视图 + 地形动态缓冲）
  里那些「用画面调出来的」常量，要按渲染器的语义重写一遍（见 §4）。

### 方案 C：把 `TSP.Core` 嫁接到渲染分支上

- 反向方向：以 `ProjectTurtle` 为主干，把 `TSP.Core` 的轨道/物理/地形搬进去。
- 否决理由：`TSP.Core` 有 238 项单元测试与一整套已验证的数值行为，是**这个项目唯一「必须人能逐行解释」的层**
  （`docs/decision-log.md` §8）。把它搬到一个以渲染为主、`AGENTS.md` 写满尾焰调参的分支上，
  等于让最脆的一层跟着渲染实验一起变。而且渲染分支的工程名、解决方案、启动入口都叫 `ProjectTurtle`，
  搬过去只会让「哪边是产品」更模糊。

## 3. 决策

**方案 B。** 具体到可执行的规则：

### 3.1 渲染器拥有设备与交换链

`VulkanRenderer` 的构造函数签名是
`VulkanRenderer(GlfwWindow window, TextureSource[] textures, float3 keyLightDirection)`：
它自己建 instance、选物理设备与队列族、建 device / VMA allocator、建 swapchain 与 image view、
建每帧 fence 与信号量、烘焙 IBL（`BakeIbl(keyLightDirection)`），并在启动行打印
`4x MSAA` / `no MSAA`、`RGBA16F` / `RGBA32F`、交换链图数量等信息。

viewer 不再持有任何 `Vk*` 句柄。它拿到的入口只有：

- `renderer.DrawFrame(Scene, IFrameUi?)`
- `renderer.Resize(width, height)`（尺寸没变就是空操作）
- `renderer.AddMesh / UpdateMesh / RemoveMesh`
- `renderer.SaveLastFrame(path)`（帧内截图回读）
- `renderer.SwapchainOutOfDate`（窗口在 acquire 与 present 之间改了尺寸时置位，下一帧重建）
- `Device` / `GraphicsQueue` / `UiRenderPass` / `SwapchainFormat` / `SwapchainImageCount` / `SwapchainMinImageCount`
  （只为 UI 层建自己的管线与 per-image 资源而暴露，见 §3.3）

### 3.2 帧由渲染器录制，顺序固定在 `DrawFrame`

`VulkanRenderer.DrawFrame`（`src/TSP.Render/VulkanRenderer.cs`）里的录制顺序就是架构：

```
solver plume ladder（仅 PlumeStyle.Solver）
→ RecordShadowPass            太阳阴影（2048²，纯顶点管线）
→ RecordPointShadowPass       第一盏点光的 6×512² 面阴影
→ RecordProbeCapturePass      六面探针捕获（Scene.ReflectionProbeEnabled）
→ RecordReflectionPass        平面反射（Scene.PlanarReflectionEnabled）
→ RecordScenePass             不透明几何 + 天空，HDR + 4× MSAA，只写不 resolve
→ RecordParticlePass          粒子 + 尾焰，结束时 resolve；线 overlay 紧跟其后（RecordLinePass）
→ RecordTransparentPass       透明物体写独立目标，片元做屏幕空间折射
→ RecordSsReflectionPass      屏幕空间反射（Scene.ScreenSpaceReflectionEnabled）
→ RecordBloomPass             半分辨率 5 级链
→ RecordCompositePass         Exposure → ACES → sRGB → 抖动，写交换链
→ RecordUiPass                ImGui（legacy VkRenderPass，Load/Store，FinalLayout=PresentSrcKHR）
```

这张表是**改 pass 前必须先看的地方**：软粒子要采样深度、SSR 要采样最终颜色、透明要采样场景色，
位置一错就是「不淡出」「一条命中都没有」「透明看起来是实的」这类不报错的故障。

一帧只有**一个** fence、一个 command buffer：`DrawFrame` 开头 `WaitForFence(_frameFence)`，
所以隐式的帧在飞数量是 1。所有 per-frame 上传（UBO、镜像 UBO、探针 UBO、粒子 SSBO）都在等过 fence
之后才写，非永久映射的缓冲不许在帧中间改。

### 3.3 ImGui 走 legacy overlay pass，但 pass 由渲染器注册

- viewer 实现 `IFrameUi.Record(commandBuffer, imageIndex)`，在回调里用 BRUTAL 的 `VulkanBackend`
  （`Brutal.ImGuiApi`，包 `Brutal.ImGui.Backends`）提交 ImGui 的 draw list。
- 管线与 per-image 资源由 viewer 建，**但必须与 `renderer.UiRenderPass` 兼容、用
  `renderer.SwapchainFormat` 建、数量对齐 `renderer.SwapchainImageCount`**；后端要的 `MinImageCount`
  用 `renderer.SwapchainMinImageCount`。
- 渲染器只会在这条 pass 里交出自己的 command buffer，别的地方不允许 viewer 再录命令。

### 3.4 `TSP.Core` 不动

渲染工作是**表现层的事**。合并期间和合并之后，`src/TSP.Core/` 不得为了「画得出来」而改：

- 不为了顶点色、UV、切线去改 `TSP.Core.Rendering.MeshVertex`（它是 position/normal/color 9 个 float）；
- 不改 `TerrainLodSettings` / `TerrainPatchCache` 去迁就渲染器的 mesh handle；
- 不改轨道、姿态、Bepu 接触求解的任何数值。

两边的顶点布局本来就不同（Core 9 float vs 渲染器 `position + normal + uv + tangent + color`），
转换只在提取层做一次：UV 补 0、切线补 `MeshVertex.DefaultTangent`、颜色直接搬。
这条转换属于 viewer 的提取代码，不属于 `TSP.Core`。

## 4. 后果

### 4.1 viewer 失去自己的 Vulkan 代码

- `src/TSP.Viewer/Program.cs` 里所有 `VkInstance` / `PhysicalDevice` / `DeviceEx` / `VmaAllocator` /
  `CreateSwapchainKHR` / `CreateRenderPass` / `CreateFramebuffer` / `AllocateCommandBuffer` /
  `AcquireNextImageKHR` / `PresentKHR` 段落全部删除，换成 `new VulkanRenderer(window, textures, sunDirection)`。
- 旧的线框管线、半兰伯特实体管线、地形映射顶点缓冲（`MaxVertices` / `MaxMeshVertices` / `MaxTerrainVertices`
  三块常量的容量推演）随之作废；地形不再走「每帧重写一块映射缓冲」，而是走 mesh handle（见 4.2）。
- 旧的 ImGui 集成（viewer 自己建的 render pass + framebuffer + draw list 提交）改成 `IFrameUi` 实现：
  pass 由渲染器持有，viewer 只管在回调里提交 draw list。
- 旧的 `WriteBmp` 手写 BMP 编码器可以删：`renderer.SaveLastFrame` 已经是渲染器侧的截图入口。

### 4.2 地形变成动态网格

- 每个可见 patch 一个 mesh handle：**第一次出现时 `AddMesh`，之后 LOD 变化只 `UpdateMesh`**，
  绝不允许「每帧 Remove + Add」——那会把 handle 变成每帧不同的数，所有 `SceneObject.MeshIndex` 全部失效，
  同时把分配压力压到 allocator 上。
- 不再有「静态网格缓冲」与「地形缓冲」两块分开的映射内存；地形 patch 与天体球、飞船零件一样，
  都是渲染器 `_meshes` 数组里的一个槽。
- 缓存与 LOD 仍然在 `TSP.Core`：`TerrainLodState`（每天体一份，`CollapseHysteresis = 1.8`）、
  `TerrainPatchCache`（每天体一份，键 `(面, 深度, u, v)` **不含天体 id**，所以绝不能跨天体共用）。
- 一条硬规则：**被 `RemoveMesh` 掉的 handle 不会再被复用**（`_meshes[handle] = null`），
  所以地形 patch 的 handle 要跟着 patch 的生命期走，别指望「回收再分配」。

### 4.3 天空有三种模式

旧 viewer 的两种视图（Map / Flight）各自画自己的背景；渲染器把背景收敛成一个枚举
`Scene.Sky`（`src/TSP.Render/Scene.cs`）：

| `SkyMode` | 行为 | 用途 |
| --- | --- | --- |
| `Atmosphere` | 程序化天空（与 IBL 烘焙共用同一个天空函数） | 飞行视图、地表 |
| `Space` | 纯黑，星星由调用方用 `Scene.Lines` 画 | 地图视图（星空是「无限远背景」，不能吃深度测试） |
| `None` | 清成 `Scene.Background` | 平面 2D 画面 / 纯工具视图 |

星空、轨道线、机动节点标记、HUD 屏幕标记统一降维成 `SceneLine`（已投影的 NDC + 深度 + 线性颜色），
渲染器只知道「一条线」，不知道轨道是什么。这一层是合入时新加的 host API
（`src/TSP.Render/VulkanRenderer.Lines.cs`，`MaxLines = 65536`），
旧 viewer 的 `skyPipeline` / `pipeline` 两条管线被它取代。

### 4.4 顶点色变成一等属性

渲染器顶点格式 `MeshVertex` 多了一个 `Color`（attribute 4，`float3`，与材质 `BaseColor` 相乘），
这是为地形和程序化天体加的：`TSP.Core` 的地表颜色是按方向采样高度/彩色图烘出来的，
逐三角形建材质不可行。于是：

- 地形、天体球的 albedo 走顶点色，材质保持一个（粗糙度/金属度固定的）常量；
- 顶点色是**线性**的，不是 sRGB；它乘在 base color 上，白色表示「不干预」；
- 改顶点格式必须同步改所有着色器的 attribute location（`MeshVertex.cs` 的注释写着顺序是契约）。

### 4.5 线 overlay 成了一个 pass

`Scene.Lines` + `VulkanRenderer.Lines.cs`：CPU 投影、顶点流式上传、深度测试开、深度写入关。
录制点固定在**粒子 pass 之后、透明 pass 之前**（见 §3.2）——透明物体在它之后画，
所以透过玻璃看到的轨道线是「已经画好的像素」，符合「透明只混合背景」的语义。

### 4.6 半改名的历史

- 渲染器代码的命名空间仍是 `TSP.Render`，工程文件是 `src/TSP.Render/TSP.Render.csproj`，
  而玩法层是 `TSP.Core` / `TSP.Viewer`。这不是笔误，是**导入时故意不改**：改命名空间会让 8 个 `VulkanRenderer`
  部分类文件、全部着色器内字符串、所有 `project.assets.json` 一起动，而合入阶段最不需要的就是大范围改名。
- 解决方案文件 `TSP.slnx` 里现在有 3 个 `src` 工程 + 1 个 `tests` 工程 + 2 个 `tools` 工程；
  `tools/TSP.Shot` 在磁盘上但**不在**解决方案里（它要 `System.Drawing`，TFM 是 `net10.0-windows`）。
- 因此「按名字搜索」在合入后不可靠：先看目录再信名字。

## 5. 回滚

旧渲染器**没有删除，它还在 git 历史里**：

- base commit **`5b67169`** 是合入前的最后状态，`src/TSP.Viewer/Program.cs` 就是完整的旧单文件渲染器
  （含线框管线、半兰伯特、双视图、地形动态缓冲、BMP 截图）。
- 取回方式（不需要切分支）：
  ```sh
  git show 5b67169:src/TSP.Viewer/Program.cs > _scratch/old-viewer.cs
  git diff 5b67169 72e4925 --stat          # 看导入到底加了什么
  ```
- 渲染器这一侧的历史在 `fix/point-light-shadows`（`08abd9e`，
  `feat(plume): make Waterfall-style layered plumes the default renderer`）；
  导入发生在 `72e4925`（`feat(render): import the HDR forward renderer and plume stack`，
  19743 行新增），host API 在 `0b000f2`（`feat(render): host API for the game viewer`）。
- 真要整体回滚：`git revert` 掉 `72e4925` 与 `0b000f2`，或把工作树 reset 回 `5b67169`（会丢掉这两次提交）。
  **不要**用 `git reset --hard` 在带未提交改动的树上做这件事。

## 6. 待办 / 已知缺口（合入时点）

- 渲染器的冒烟检查是**重写**的，不是搬来的：`tests/TSP.Render.Smoke` 是一个普通 Exe
  （退出码 0 = 全过），只引用 `TSP.Render`，覆盖相机相对提取、图元拓扑与绕序、相机矩阵、
  光源选择与点光阴影面映射、透明排序、BRDF LUT、尾焰（点火时序/喷管与光谱/求解器打包与稳定性/
  Waterfall 曲线与模板/激波站位/负 Gerstner 剖面）。合入前的 `tests/ProjectTurtle.Smoke` 引用
  `ProjectTurtle.Sim` 与旧场景代码，不能原样搬。新工程**还没加进 `TSP.slnx`**，
  所以 `dotnet build TSP.slnx` 不覆盖它，要单独 `dotnet run --project tests/TSP.Render.Smoke`。
- `src/TSP.Viewer/Program.cs` 目前仍是旧渲染器（引用 `TSP.Core`，不引用 `TSP.Render`），
  移植是**未完成状态**；AGENTS.md 里描述的是目标形态与已经存在的渲染器边界。
- 点光阴影只投射第一盏点光、masked 阴影只对太阳生效、SSR 只反射屏幕内内容、探针位置/分辨率固定——
  这些限制继承自渲染器，合并不会改善，见 AGENTS.md「渲染侧已知限制」。

---

## 附录（2026-12-16）：目录与命名的最终形态

合并后的代码已经不再保留导入时的路径：

- `src/ProjectTurtle.Render` → `src/TSP.Render`，工程名、命名空间、程序集名统一为 `TSP.Render`；
  `tests/ProjectTurtle.Render.Smoke` → `tests/TSP.Render.Smoke`。
- 渲染器代码按文件导入后作为普通提交进入历史（`72e4925`），此后与玩法侧共用同一个 `main`；
  旧分支与旧工作树清理完毕，回滚仍以 `5b67169` 为准。
- 启动脚本统一到 `scripts/`，截图输出统一到 `artifacts/screenshots/`（gitignore）。