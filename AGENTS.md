# AGENTS.md — TurtleSpaceProgram（TSP）

乌龟为主角的航天模拟游戏。C# / .NET 10 + BRUTAL 框架，引擎层由我们自己在框架上搭。
给所有在此仓库工作的编码 agent 的长期上下文与硬性规则。**动手前先读完本文件**。
（本文件描述的是**合并后**的形态；合并的决策与回滚点见 `docs/adr/0012-render-merge.md`。）

---

## 0. 画面验证（改任何画面/渲染层/材质/特效/相机前必读）

- 先 `scripts\verify.cmd --list` 查层 ID；**要哪层拍哪层**：`scripts\verify.cmd <场景参数> --layer <表达式>`。没有隐式 `all`，整体验收显式写 `--layer all`（或 `all-vessel-ui-lines` 等排除式）。
- `+` 是联合层（`terrain+atmosphere`），`,` 是同帧显式多拍，`-` 是排除；隔离图**不可相加**，整体以显式拍的 `all` 为准。
- 不跟船、不带船用 `--cam-frame world|body:<id>`（`--cam-eye/--cam-target` 或 `--cam-target + --cam-orbit`，支持 `geo:纬度,经度,海拔`）；只有 `--cam-frame vessel` 才跟船。
- 收尾**必须** `scripts\verify.cmd --done` 清掉当前临时会话；只有用户要求留证/交付才用 `--save <目录>`。
- 禁止再造成套截图脚本或 `--no-*` 式分层开关；`--shot` 只保留作整帧/人工兼容入口。完整语义、配方、已知限制见 `docs/verification/README.md`。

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
TSP.slnx                          解决方案（src 3 个 + tests 2 个 + tools 3 个）
src/TSP.Core/                     玩法与物理层（headless）
src/TSP.Viewer/                   可执行程序：窗口 + 帧循环 + ImGui + 渲染提取
src/TSP.Render/                   渲染器（HDR 前向 PBR + 尾焰栈 + 求解器）
tests/TSP.Core.Tests/             xunit，238 项
tests/TSP.Render.Smoke/           渲染器 headless 冒烟（退出码 0 = 全过）
tools/TSP.Sandbox/                数值体检 CLI
tools/TSP.TerrainGen/             地形素材强制重生成 CLI
tools/TSP.Assets/                 资产拉取/校验 CLI（data/models/manifest.json 的 models[] 与 data/ui/manifest.json、data/audio/manifest.json 的 packages[] ↔ GitHub Releases）
tools/blender/                    占位零件建模（Blender MCP 建模；optimize_parts.py 导出 glTF + 三级 LOD）+ VAB 室内场景（vab_interior.py / vab_interior_tex.py → data/models/vab-interior/）+ 航天中心场地（space_center.py / space_center_tex.py → data/models/space-center/，11 个模块 glTF），后两者为本地资产不入库；规则/经验见 README.md（改模型必读）
tools/ui/                         UI 资源生成与打包（draw_<module>_ui.py 纯程序绘制；pack_ui_release.py 打 zip + 更新 data/ui/manifest.json；规则见 §3.14）
tools/audio/                      音频资源打包（pack_audio_release.py 把 data/audio 下的 BGM/音效/环境/语音打 zip + 更新 data/audio/manifest.json；规则见 §3.14.1）
tools/TSP.Shot/                   截图裁剪/放大/求差（在磁盘上，不在 slnx 里）
scripts/                          启动脚本：play（不编译）/ test-window / build / run-viewer / run-tests / open-log / fetch-models / fetch-ui / fetch-audio / verify（按需分层/自由相机截图，--done 清理）
data/terrain/                     地形素材（height/color/planet-* 不入库；detail 的旧灰度图与真实 PBR 八图入库）
data/models/                      零件模型：仅 manifest.json 入库；glTF/.bin/贴图由 fetch-models.cmd 从 Releases（models-vN）拉取（gitignore）
data/ui/                          UI 资源：仅 manifest.json 入库；<module>/*.png 由 fetch-ui.cmd 从独立的 Releases（ui-vN）拉取（gitignore）
data/audio/                       音频资源：audio.cfg + manifest.json 入库；bgm/sfx/ambience/voice/*.wav 由 fetch-audio.cmd 从独立的 Releases（audio-vN）拉取（gitignore）
docs/                             决策记录 + ADR + 计划（尾焰在 docs/plume/；分层验证见 docs/verification/README.md）
artifacts/screenshots/            仅人工选择保留的截图（gitignore）；旧验证截图已清空，验证不再默认写这里
logs/                             viewer 日志与崩溃现场（gitignore）；logs/verify/ 是分层验证的临时会话，收尾用 verify.cmd --done 清空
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
| `VulkanRenderer.Passes.cs` | 各 pass 的录制：阴影、点光阴影、场景、气溶胶/大气、海面、粒子、透明、SSR、合成、平面反射、探针、bloom |
| `VulkanRenderer.Resources.cs` | 交换链尺寸的资源、纹理/网格上传、`AddMesh/UpdateMesh/RemoveMesh`、`Dispose`、与着色器对齐的 UBO 结构体 |
| `VulkanRenderer.Ibl.cs` | GPU 端 IBL 烘焙（天空、辐照度、预过滤链） |
| `VulkanRenderer.PlumeSim.cs` | 求解器路径：compute 管线、乒乓缓冲、每台机的 3D 体积纹理 |
| `VulkanRenderer.WaterfallPlume.cs` | Waterfall 分层锥 draw 路径（默认） |
| `VulkanRenderer.Lines.cs` | 屏幕空间线 overlay（星空/轨道/标记） |
| `VulkanRenderer.Ui.cs` | ImGui 的 legacy `VkRenderPass` overlay（**渲染器里唯一不用动态渲染的地方**） |
| `VulkanRenderer.AntiAliasing.cs` | SMAA 1x 后处理抗锯齿：LDR/edges/weights 目标、Area/Search 查找表、描述符集与三条全屏管线、`RecordSmaaPasses`、`SupportsSmaa` |
| `VulkanRenderer.Aurora.cs` | 极光 pass：`AuroraConstants`（16 B push）、`AuroraVolumeGpu`（12×vec4 = 192 B）、SSBO 填充 `FillAuroraVolumes`、`RecordAuroraPass(scene, layer)`（半分辨率步进写 `_auroraImage` → 加法合成进工作 HDR）、`AuroraVolumeInView` 视锥剔除、`AuroraScale`（High 0.5 / Low 0.4） |

着色器源码分七个文件：`ShaderSources.cs`（PBR/天空/粒子/合成/IBL/线）、`ShaderSources.Ocean.cs`（海面全屏 pass）、
`ShaderSources.Smaa.cs`（SMAA 1x 边检测/混合权重/邻域混合）、`ShaderSources.Plume.cs`（求解器体积）、`ShaderSources.PlumeSim.cs`（求解器 compute）、`ShaderSources.WaterfallPlume.cs`（分层锥）、`ShaderSources.Aurora.cs`（极光步进 + 加法合成；云在 `ShaderSources.Clouds.cs`）。
所有 GLSL 以 C# 字符串常量形式内嵌，运行时用 `Brutal.ShaderC` 编译成 SPIR-V。

### 3.2 场景与材质（host API）

- `Scene`（`Scene.cs`）：扁平数组，无场景图。`Objects` + `ObjectCount`、`Camera`、`Lights`（≤ `MaxLights` = 8）、
  `Ambient`、`Exposure`（默认 0.7）、bloom 三参数、`Particles` + `ParticleCount`、`Plumes` + `PlumeCount` + `PlumeTime`、
  `Lines` + `LineCount`、`Sky`、`Background`、`EclipseSphere`（行星遮挡球：xyz 渲染空间球心、w 半径，
  ≤0 关闭）、`ShadowCenter` / `ShadowRadius` / `ShadowRadiusFar` / `ShadowCascadeCount` / `ShadowStrength`（太阳阴影级联的中心、
  近/远半宽、级数（1..4，默认 4，半径几何递增）与强度，默认原点/12 m/0（关闭外圈）/4/1；viewer 把中心设在飞船中点并开启 1 km 级联，见 §3.8），以及反射/SSR/软粒子/透明折射/地面平面的开关与强度，
  `WaterSurfaces` + `WaterSurfaceCount` + `WaterTime`（海面：每个有海天体一个海平面球，见 §3.11）。
- `SceneObject`：`Model`（`float4x4`）+ `Material` + `MeshIndex`（**是 `AddMesh` 返回的 handle，不是数组下标**）
  + `DetailOriginHi` / `DetailOriginLo`（球面细节纹理原点 `anchor / scale` 的 hi/lo 双 float 拆分；地形 patch 填锚点比，
  天体球等模型原点已在球心的网格填 0，见 §3.9 的高精度细节坐标）。
- **场景 push 常量块（C# `ObjectConstants` ↔ GLSL `Push`）为 212 字节**（`DetailOriginHi/Lo` 两个 `vec4` 紧跟
  `baseColor` 放在偏移 80/96；再入加热的 `heat` vec4 放在 112，`emissive` 顺移到 128）：C# 与 GLSL std430 必须
  逐字节一致，启动时检查设备 `MaxPushConstantsSize`（桌面 GPU 均为 256）。改字段只准在 16 字节对齐边界插
  `vec4`，冒烟测试锁偏移。
- `Material`：金属度-粗糙度（glTF 2.0 参数化）。`BaseColorTexture` / `MetallicRoughnessTexture` / `NormalTexture`
  是**渲染器纹理表里的下标，-1 = 无贴图**，表容量 `MaxTextures` = 96（构造时传入 `TextureSource[]`）。
  `AlphaMode`（Opaque / Mask / Blend）、`DoubleSided`、三个反射开关（`PlanarReflection` / `ReflectionProbe` /
  `ScreenSpaceReflection`），以及球面贴图/多级细节字段（`SphericalMapping`、`DetailTexture`、`DetailScale`、
  `DetailStrength`、`DetailNormalTexture`、`DetailNormalStrength`，以及远距大纹理基址 `DetailTextureLevel1` /
  `DetailNormalTextureLevel1` / `DetailTextureLevel2` / `DetailNormalTextureLevel2`，-1 = 无，见 §3.9）。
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
→ 太阳阴影        RecordShadowPass ×N       最多 4 级 2048² D32F 深度层（2D array，N=ShadowCascadeCount），纯顶点管线，5×5 PCF
→ 气流深度        RecordAirstreamPass       逆相对气流正交视角画 `PlasmaGroup==1` 船体网格到 256² R32F（binding 17，Firefly `Shadow()`）
→ 点光阴影        RecordPointShadowPass     第一盏点光的 6×512² 2D-array 深度图，写线性距离/range
→ 探针捕获        RecordProbeCapturePass    6 面 256² HDR array，捕获后 blit 出 mip
→ 平面反射        RecordReflectionPass      镜像相机，半分辨率，不透明几何 + 天空
→ 场景 pass       RecordScenePass           Opaque/Mask + 天空，HDR + MSAA；结束即 resolve 到 `_hdrResolve`
→ 大气散射        RecordAtmospherePass      全屏单次散射写回工作 HDR；**在加性特效之前**，粒子/尾焰/等离子不被大气冲淡
→ 极光（云下层）  RecordAuroraPass(scene,0)  相机在云顶以下（Layer 0）：半分辨率 RGBA16F `_auroraImage` 步进，再 ONE/ONE 加法合成进工作 HDR；在云/海面之前，云按预乘 alpha 自然遮住它（无可视体直接 return）
（海面 RecordOceanPass → 云 RecordCloudPass 见 §3.12）
→ 极光（云上层）  RecordAuroraPass(scene,1)  相机在云顶以上或无云天体（Layer 1）：云之后合成，极光在云前（无可视体直接 return）
→ 海面 pass       RecordOceanPass           全屏解析海面球（Load 工作 HDR + 预乘 coverage 混合；深度/掩码裁海岸、折射/吸收/天空反射/气透视）
→ 粒子 pass       RecordParticlePass        粒子 + 尾焰 + 等离子网格 pass（Reentry：glow/bowshock/trails/wrap）；结束时把工作 HDR resolve/拷回 `_hdrResolve`；随后 RecordLinePass 画线
→ 透明 pass       RecordTransparentPass     独立颜色目标（Load 只读深度），片元做屏幕空间折射，再 resolve
→ SSR             RecordSsReflectionPass    屏幕空间光线步进，按 alpha 掩码命中
→ Bloom           RecordBloomPass           半分辨率 5 级链
→ 合成            RecordCompositePass       **输出分辨率**（`_extent`，不是 `_renderExtent`）：SSAA 开时 4 抽头各做 Exposure → ACES → sRGB 后平均，再抖动；AA 关=直写交换链，AA 开=写 `_ldrImage`
→ SMAA 1x         RecordSmaaPasses          仅在 SMAA 开且场景单采样时：EdgeDetection（RG8，颜色差检测）→ BlendWeight（RGBA8，查 Area/Search 表）→ NeighborhoodBlending 写交换链（→ PresentSrcKHR）
→ UI overlay      RecordUiPass              ImGui，legacy VkRenderPass（Load/Store，FinalLayout=PresentSrcKHR）
```

**渲染分辨率分两层（2027-01-02 起）**：`_extent` = 交换链/输出尺寸（交换链、合成输出 `_ldrImage`、SMAA 三个目标、UI）；`_renderExtent` = `_extent × SSAA 倍率`（上限 8192），除上述以外所有 HDR/深度/SSR/bloom/反射/云/极光/透明/粒子/线 pass 的尺寸与 viewport 都用它；`FrameUniforms.PostParams.y/z` 给的是 `1/_renderExtent`，`frame.cameraRight.w`（aspect）和投影仍按输出 aspect。新增 pass/目标前先判断属于哪一层。

分层验证只通过 `LayerFramePlan`（`Scene.VerificationMask`）门控，不在各 pass 零散测位：`All` 时所有旧开关/绘制列表不变；对象按 `SceneObject.Layer` 过滤（未打标默认 `vessel`），阴影/探针/平面反射/气流/求解器等支撑 pass 也吃同一过滤。
大气 pass 始终执行（未选 `atmosphere` 时 push 0 只做场景→工作 HDR 拷贝），透明 pass 始终执行以清空目标（未选时不画），粒子阶段始终执行以把工作 HDR resolve 回 `_hdrResolve`（子效果各自门控）；Bloom 未选时合成 push 0 忽略旧纹理。
新增可见 pass 必须在 `VerificationLayers.Catalog` 登记一行、在 `LayerFramePlan` 加门并补冒烟；纯支撑 pass 只声明依赖，不占层 ID。

为什么顺序是硬的（全是**不报错**的故障，只能靠这条表排查）：

- 大气散射必须先于粒子/尾焰/等离子：否则合成 pass 的大气透射率会把加性自发光压暗、把等离子洗成背景色；透明与 SSR 在其后，所以透明物体采样到的是已加特效的颜色。
- 海面 pass 紧跟大气 pass 之后、粒子之前：折射采样的是已带气透视的 `_hdrResolve`，海面自身用同一 `SkyAtmosphereScattering` 沿相机→水面交点距离补一次气透视；尾焰/线/透明/SSR 都在海面之后画，叠在水面之上不受影响。
- 大气 pass 采样不透明的 `_hdrResolve`（MSAA 时由场景 pass 在结束处 resolve），写回工作 HDR；粒子 pass 再 load 工作 HDR，MSAA 直接 resolve 到 `_hdrResolve`，单采样走 `CopyImage` 拷回。
- 软粒子要采样场景深度、SSR 要采样"最终且可采样"的颜色、透明要采样场景色——它们都必须排在场景 resolve 之后。
- 透明物体在**线 overlay 之后**画，所以透过玻璃看到的线是已画好的像素。
- 线 overlay 深度测试开、写入关；星空在天空 pass 里（`SkyMode.Space` 就是"没有大气"的天空），
  不参与深度，也不该由线层再画一遍。
- 阴影 pass 之后的 barrier 要包含 `LateFragmentTests`（点光 pass 用 `gl_FragDepth` 写深度）。
- 合成之后是 SMAA 1x（`RecordSmaaPasses`，仅 `Scene.AntiAliasing == Smaa1x` 且场景单采样 `SupportsSmaa`）：它吃的是合成输出的**显示空间 LDR**（已 `pow(1/2.2)` + dither，非 sRGB 采样），所以必须在 tone map 之后；UI 又必须在它之后画（`RecordUiPass` 的契约与最终 `PresentSrcKHR` 收尾不变，文字/图标不进 SMAA）。AA 关或场景是 MSAA 时合成直接写交换链（旧路径）。**SMAA 1x 不能叠在 4× MSAA 解析图上**：MSAA 已把边缘变成多级渐变，SMAA 的 1 px 阶跃边模式会被打断成点状轮廓（实测；见 §3.13）。

### 3.4 帧在飞与网格句柄规则

- **一帧在飞。** 一个 command buffer、一个 `_frameFence`；`DrawFrame` 开头 `WaitForFence`，
  所以 per-frame 上传（UBO、镜像 UBO、探针 UBO、粒子 SSBO、线缓冲）都在等过 fence 之后写。
  不要自己加第二个 fence/command buffer 去"提高并行"，那会把所有资源的生命期假设推翻。
- **`Resize` / 异常恢复在 `_device.WaitIdle()` 之后必须 `ResetFences([_frameFence])` 再清 `_frameInFlight`**
  （`VulkanRenderer.cs`）：`WaitIdle` 留下 signaled fence；若只清 `_frameInFlight=false` 不重置 fence，
  下一帧会跳过 `WaitForFence` 并带着已 signaled 的 fence 提交，再下一帧会在上一帧还没执行完时 reset/复用
  command buffer → 最大化/全屏（以及最小化恢复）后 1–2 帧 `VK_ERROR_DEVICE_LOST`（2026-12-24 实测修复）。
  `DrawFrame` 的 catch 里 `WaitIdle` 失败时不得覆盖原始异常。
- **渲染器拥有 GPU 资源。** 调用方只拿到 handle，不要自己 `DestroyBuffer`。
- `AddMesh(MeshData) → int`：返回**稳定的 handle**（内部是 `_meshes` 的下标），可以长期持有。
- `UpdateMesh(handle, mesh)`：原地换内容。地形 patch 的 LOD 变化**必须**走它，不要 Remove + Add。
- `RemoveMesh(handle)`：把槽置空，缓冲**在下一帧边界**（等过 fence 之后 `FlushPendingMeshFree`）才释放。
  因此"这一帧不再画"可以立刻调用它，不需要自己等 GPU。
- **被 `RemoveMesh` 掉的 handle 不会被复用。** handle 数是单调增长的，别设计"回收再分配"。
- 材质纹理、光源、粒子都有固定上限（128 / 8 / 4096）：超了是被截断，不是报错。Tulth 目前占 27/128 槽，9 个零件模型
  共 54 槽（发动机 3 张；贮箱/控制舱/头锥/动量轮/分离环带端盖的 body+caps 各 6 张；电池与热分离环各 9 张 =
  body + caps + **内底面 `_inner`**；侧分离器无端盖贴图只 3 张），合计 **81/128**（`MaxTextures` 48 → 96 → 128，
  着色器 6 处 `materialTextures[128]` 同步）；VAB 室内场景模型 `data/models/vab-interior/` 再占 **10** 槽（floor 3 + wall 3 +
  metal 3 多材质共用 + flag 1，加载后 **93/128**，只在 `useModels` 且文件存在时加载）；航天中心场地
  `data/models/space-center/` 再占 **5** 槽（sc_concrete / sc_road / sc_runway / sc_pad / sc_forecourt 各 1；metal/wall/flag
  用相对 URI `../vab-interior/*.png` 与 VAB 室内共用同一张槽查找表 `assetSlots`，加载后 **98/128**）。再加带贴图零件/场景前先算槽位。
- **建模规范（硬性，2026-12-29 起）**：所有零件建模/改模**一律通过 Blender MCP** 在运行中的 Blender 里用
  bpy/bmesh 等工具完成（已弃用「纯 Python 脚本拼几何体」的方式），形状与贴图按用户当次要求做；**每个模型
  （含以后新建的零件）必须一次做好三级 LOD**：`<part>.gltf`(LOD0) / `<part>_lod1.gltf` / `<part>_lod2.gltf`
  （Decimate COLLAPSE，约 45–55% / 18–25% 三角面，同源共用贴图、保持包络）。**每个面都必须有专门为它设计的
  贴图**：`body` 面一律绕周柱面投影（`v = z/height`，水平面也一样，不许回落到平面采样 body 图）；
  `caps` / `inner` 面用径向圆盘 UV 且必须属于绕零件轴心的岛；无贴图材质（Accent/Copper/Steel/Pipe）只许出现在
  `accent` 对象上。导出后必须跑 `tools/blender/audit_part_textures.py` 并 `AUDIT PASS`（0 违规），否则说明有面
  在"用别的地方的贴图"。详见 `tools/blender/README.md` 顶部「建模流程规范」。
- **models-v7 管线是 `tools/blender/optimize_parts.py`**（上述 MCP 建模的脚本化等价实现：在 `build_parts.py` 的
  贴图/材质/UV 帮助函数上重做几何：连续回转壳 + 倒角盒 + 倒角/球头拉杆，替代 v6 的几何体拼接；并为电池托盘甲板、
  热分离环导流碟生成专用内底面贴图与 `<part>_inner` 材质）。每件已导出三级 LOD；引擎已接部件 LOD 切换
  （见下方 `PartLodPolicy` 说明）。
- **零件模型是 glTF 2.0 + GitHub Releases**（**动手改模型前先读 `tools/blender/README.md`**：坐标/规格、UV 投影、端盖贴图、
  ORM 通道、打包发布、踩过的坑都在那份指南里）：`data/models/manifest.json` 入库（url / SHA-256 / 文件清单），
  当前发布 `models-v7`；模型 body 的 UV 必须是绕轴一致的投影（`tools/blender/build_parts.py::project_body_uv`，
  u 连续绕周、v = z / 高度），不要用 smart-project 乱岛——否则条带/接缝贴图在游戏里会错位。**顶/底盖不能直接采
  绕周 body 贴图**：贮箱、控制舱、头锥与 5 个新模块（电池、动量轮、分离环、热分离环、侧分离器）的 ±Z 平面盖面
  单独用 `caps` 材质与径向设计的端盖贴图（贮箱：径向瓣缝/环焊缝/中心加注口+螺栓圈；控制舱：设备甲板；头锥：安装法兰盘；
  电池：8 电芯舱+端子块；动量轮：转子盘+径向槽；分离器：对接口+螺栓圈；热分离环：烧蚀瓦）；侧分离器是无端盖薄板，不生成 caps。
  由 `assign_cap_material` 按 `|normal.z|>0.8 且 z≈0 或 z≈height` 的平盖面分出。发动机顶/底是内部喉罩，不用 caps 材质。
- **新增零件（models-v6）**：`tsp-battery-3m`（FlatCylinder，1.2 m，320 kg，`battery capacity=3600`）：底板托盘上排 8 节独立
  圆柱电芯（深蓝套筒 + 4 个黄色闪电符号、深色电池盖、铜端子与汇流排接到中央电学舱），中央舱顶盖是电池+闪电徽标（闪电
  下端必须是尖的），外圈 8 根立柱 + 上下箍圈 + 顶端围环；`tsp-reactionwheel-3m`（FlatCylinder，1.2 m，480 kg，`reaction-wheel torque=30000`）：
  **侧面封闭的厚壁筒体（内孔 r=1.34，仅上下开口）**，内部一套三轴陀螺式组件：3 块互相垂直的实心圆盘（底部水平 Z 盘 r0.95、
  上方 YZ 平面 X 盘 r0.46、XZ 平面 Y 盘 r0.42，各带轮毂/压环/轴）；`tsp-separator-3m`（Cylinder，0.5 m，130 kg，**真正的空心环**：
  外径 1.50 / 内径 1.24 的闭环截面）；`tsp-hot-separator-3m`（Cylinder，0.8 m，260 kg，**苏联 R-7/联盟式热分离环**）；
  `tsp-side-separator-3m`（FlatCylinder，直径 0.6 × 0.9 m，70 kg，**KSP TT-38K/TT-70 式径向分离板**：0.16×0.34×0.90 m 竖板 +
  中央黄黑警示条 + 2 个分离接口 + 4 根斜撑接方形连接垫块；用 `project_box_uv` 盒投影，无端盖贴图）。`battery` 是新模块
  （`BatteryModule` / `AssemblyStats.ElectricChargeCapacity`），电力系统未实现前只做容量汇总。三种分离器目前只有结构与质量，
  分离/级间逻辑尚未接入。电池的铜端子用 `Copper`、动量轮飞轮用 `Steel`、降液管用 `Pipe` 无贴图材质（不占纹理槽）。
- **贮箱外观约定（models-v6）**：筒体光滑、无整圈横向加强环；body 贴图只留纵向面板缝，不画横向焊缝/铆钉行。
  z=2.70–3.30 m 为箱间段（2 道框环 + **64 条密排竖向加强筋**，贴图行 204–308 为**纯白漆、无 checker/无接缝**）；
  +X 侧外置**粗降液管**（浅灰色 `Pipe` 材质，主管 r=0.165 m、中段法兰 r=0.215；**上下两端是嵌入箱体的半球形端盖**，不是圆盘凸缘）。
  **土星 5 号黑白滚转块涂装**：白漆底 + 上/下两条高块 checker（各两行 64 px≈0.75 m 高的 4 象限交错黑白块，行 28–156 与
  336–464）+ 底部石墨黑裙（行 472–512）；头锥底部色带同样换成黑色（不是橙色）。色块按 u/v 轴对齐，不要改成斜纹/渐变/扁块。
- **3 m 柱体端面规则（models-v6）**：可堆叠回转件的顶/底端面外径做到 1.46–1.50、端圈倒角 ≤0.02 m（bevel body 0.008 /
  accent 0.006），相邻零件叠起来才没有环向黑缝、外表面连续。
- **头锥 `tsp-nose-3m`**：`PartShape.Ogive`，底裙 r=1.50 + 切线卵形到 z=3.60，干重 80 kg；默认装配
  `VesselAssembly.Default()` 按 发动机→贮箱→控制舱→头锥 堆叠（总干重 2080 kg、总长 13.2 m）。
  `.gltf` / `.bin` / 贴图由 `scripts\fetch-models.cmd`（`tools/TSP.Assets`）拉到 `data/models/<part>/`（gitignore）。
  `PartModelCatalog`（Viewer）在构造 `RenderHost` 之前按 `<entry>` + 同目录 `<stem>_lod1.gltf` / `<stem>_lod2.gltf`
  约定加载每个零件的三级 LOD（缺失更粗级只缩短链、回退到最近可用级；`GltfImporter.LoadShared` 按图片路径+sRGB+采样器
  复用 LOD0 的贴图槽，**不会**为 LOD1/LOD2 再占 `MaxTextures` 槽——9 件仍是 81/96）；
  `RenderExtract.RegisterVessel(assembly, partModels)` 按 `PartDefinition.Id` 找模型，为每级 LOD 各上传一套子网格句柄，
  `AddVessel` 每帧按相机到零件中心的距离经 `TSP.Render.PartLodPolicy` 选一级绘制：**≤36 m LOD0、36–120 m LOD1、
  >120 m LOD2**，边界带 `Hysteresis = 0.12` 迟滞（变粗需超过阈值×(1+h)、变细需低于阈值×(1−h)）防抖动，
  未加载的级数自动钳制；VAB 摆件/竖栏图标固定 LOD0。子网格变换按
  `节点变换 × 零件堆叠偏移 × 船体矩阵` 组合；manifest 未登记的零件退回程序化圆柱，`--no-models` 强制程序化。
  模型由 `tools/blender/build_parts.py` 生成（Blender 导出 `GLTF_SEPARATE`；`GltfImporter` 补齐了 accessor
  `ByteOffset`/`byteStride`、缺失法线/切线生成、顶点色、sRGB 区分与 `DoubleSided`）。`project_body_uv` 按**连通网格岛
  自己的轴心**做柱面投影（偏心电芯/立柱不再被全局轴心切成错位贴图；单回转体不变）。**每新增或修改一个零件模型，
  必须跑 `tools/blender/render_part_shots.py` 给该零件留一张标准预览图到 `artifacts/screenshots/parts/<partId>.png`**
  （规则见 `tools/blender/README.md` §7）。资产不进库，别把 `.gltf`/`.bin`/模型贴图提交。**发布时机规则**：只改模型时默认只更新
  本地 `data/models/`（必要时刷新 `artifacts/screenshots/parts/` 预览），**不要自行打包/上传 Release**；只有用户明确说「上传」
  或「push」时才重新打包上传 GitHub Release 并同步 `manifest.json`（用户说 push 时连模型重建 + 上传一起做）。
  **UI 资源同理、但走独立 Release 线**：分级图标等 UI 资源单独打 `ui-vN` Release（不混进 `models-vN`），清单
  `data/ui/manifest.json`、拉取 `scripts\fetch-ui.cmd`，规则见 §3.14。

### 3.4.1 角色动画系统（2027-01-02）

- **纯 CPU 运行时**：`src/TSP.Render/Animation/`（`NodeHierarchy` 拓扑序/rest pose、`AnimationClip` glTF 通道采样、`TransformTrack` 代码驱动平移/旋转/缓动/循环、`AnimationPlayer` crossfade + InPlace 根位移锁定 + `SetTrack`、`LinearBlendSkinning` 4 权重 LBS + 刚性快速路径、`RiggedAsset`/`SkinData`）。不引用任何 Vulkan 类型，可在 `tests/TSP.Render.Smoke` 无 GPU 直接测。
- **glTF 导入**：`GltfImporter` 解析 `skins`/`animations`/`JOINTS_0`/`WEIGHTS_0`/`MAT4`，产出 `GltfContent.Rig`；**蒙皮子网格不进 `Objects`**，非蒙皮节点网格进 `StaticPrimitives`（由节点矩阵驱动）；无 skin/anim 的文件行为不变。要点：Blender 导出的 `nodes` 子节点可能排在父节点前 → 必须按 `TopologicalOrder` 求全局矩阵；glTF 列主序矩阵直接 `new float4x4(span)` 即得行向量矩阵，**不要再次转置**；`CUBICSPLINE` 明确抛 `NotSupportedException`（Blender 默认 LINEAR/STEP 可用）。
- **渲染通道**：`VulkanRenderer.AddDynamicMesh/UpdateDynamicMesh`（持久映射顶点缓冲原位覆写，`Dictionary<int, DynamicMeshUpload>`）；真正写显存 + `FlushAllocation` 在 `DrawFrame` 的 `WaitForFence` 之后 `FlushDirtyDynamicMeshes()`。**蒙皮绝不能用 `UpdateMesh` 逐帧更新**（会重建 VMA 缓冲）。所有现有 pass/管线/描述符布局/push 常量零改动。
- **Viewer**：`CharacterModelCatalog`（`data/characters/manifest.json`，`packages[]`；构造 `RenderHost` 前用 `GltfImporter.LoadShared` 把贴图并入共享纹理表，与零件/VAB 共用 `assetSlots`）、`CharacterVisualSystem`/`CharacterInstance`、`RenderExtract.Characters.cs`（partial：`RegisterCharacters`/`AddCharacter`/`AppendObject`）。角色 LOD 用 `PartLodPolicy.Select(..., 15f, 45f, 0.12f)`。跨 LOD 关节按**关节名**映射到 LOD0 共享 palette（不按下标硬套）。
- **CLI**：`--character-demo` 才加载角色（默认零占用）；`--anim-clip <名>`、`--anim-time <秒>`（冻结播放头，确定性截图）、`--character-count <n>`（≤16，间距 1.8 m）、`--character-height <m>`（默认 1.5）。实例放在 Tulth 航天中心锚点地面，沿东向排开。日志 `[anim]` 每 30 帧输出蒙皮 ms / 上传 KB，`[lod] character … → LODn` 记录切档。
- **资产**：`tools/character/export_turman_gltf.py`（非破坏临时加 Decimate + 导出 `GLTF_SEPARATE`，不保存 `.blend`）生成 `data/characters/turman/turman.gltf` + `_lod1` + `_lod2` + 共享外部 PNG；LOD1/2 不带动画（`export_animations=False`）；LOD0 必须 `export_anim_slide_to_zero=True` + `export_frame_range=False`（否则 Walk 会多一帧到 1.0417 s）。`scripts/fetch-characters.cmd` 复用 `TSP.Assets --manifest data\characters\manifest.json`。`.gitignore` 只跟踪 `data/characters/manifest.json`，`.blend/.gltf/.bin/.png/zip` 不入库；上传 Release 需用户明确同意。导出脚本在内存中把 `Helmet_*` 材质的 `use_backface_culling` 关掉（`.blend` 里 `Helmet_Material` 该标志为开，直接手导会变单面，透过面罩看头盔后壳内壁会被剔除、直接透出背景）；脚本带断言锁 `Helmet_Material.doubleSided == true`，`.blend` 磁盘文件不改。
- **实测基线**（本机，LOD0 47,317 顶点/4 primitive）：稳态 CPU 蒙皮 1.4–1.7 ms/帧，上传约 3.33 MB/帧；纹理槽 98–101 → 102/128。触发升级（Compute 预蒙皮，接口不变）的条件：同时活跃 LOD0 角色 > 8 或蒙皮 CPU 总耗时 > 3 ms/帧。
- **动作与操控（2027-01-02 增补）**：`tools/character/animate_turman.py`（由 `export_turman_gltf.py` 调用，在内存中生成，不改 `.blend` 磁盘）生成 `Idle`（2.0 s 呼吸循环）与 `Jump`（1.125 s：0.125 下蹲 → 0.25 蹬伸 → 0.583 空中收腿 → 0.875 落地缓冲 → 1.125 站立；着地关键帧自动贴地让脚底回到静止地面高度）两个动作，LOD0 导出 `Walk/Idle/Jump` 三段，LOD1/2 不带。`--character-control`（`scripts\play-astronaut.cmd`）进入第三人称操控：`CharacterController` 在体固连系维护球面位置/朝向，WASD 相对镜头移动并转向、Shift 奔跑（1.9 m/s）、空格跳跃（蓄力 0.22 s + 滞空 0.66 s 弹道，最高约 0.53 m，落地时刻与 Jump 落地帧对齐）、鼠标左键拖动环绕/滚轮缩放；`CharacterInstance.ApplyMotion` 按 `CharacterMotionState` 在 Idle / Walk（速度匹配）/ Jump（一次性）之间切换。`AddCharacter` 的 `forward` 与模型视觉正面**同向**（实测；第三人称相机在 `yaw = π` 时位于角色背后）；`--character-demo` 的固定机位/固定时间路径不变。

### 3.5 坐标、单位与浮点原点

- 世界坐标是 **`double3`**（行星际量级，米）。渲染坐标是 **`float3`**。
- **世界 → 渲染的相对化只准在一处做**：`CameraRelative.ToLocal(world, focus)`（`CameraRelative.cs`）。
  它先减焦点、再窄化成 float；批量版 `ToLocal(ReadOnlySpan<double3>, in double3, Span<float3>)` 用于提取循环。
  别处不许出现第二套坐标换算——浮点原点方案能审计，正是因为只有这一处。
  **飞行视图默认在体固连渲染帧**（`RenderExtract.BeginFrame(..., frameRotation: RotationAngleAt(simTime))`，地图视图传 0）：
  用 `CameraRelative.ToLocal(world, focus, frameRotation)` / `ToLocalDouble`（先减焦点再绕 +Y 转 `-frameRotation`）和
  `DirectionToLocal` 旋转相机基/太阳/方向；地形模型旋转角相应改为 `rotationAngle - _frameRotation`，使贴地相机、飞船、
  地形的 double 输入恒定，float 矩阵不随自转每帧重新舍入。
- `Camera`（`Camera.cs`）是右手系透视：`Position/Target/Up/FieldOfView/Near/Far`，行向量矩阵（`p * M`），
  投影里 `Y.Y = -Y.Y` 翻 Y 以匹配 Vulkan 裁剪空间。**翻 Y 只发生在投影矩阵里，顶点数据不跟着翻。**
- **主场景深度是 reversed-Z**（`Camera.ProjectionReversed` / `ViewProjectionReversed`）：近平面 → 1、远平面 → 0，
  主深度图清 0、主场景管线（PBR / 透明 / 粒子 / 尾焰 / 线）用 `GreaterOrEqual`。普通 `Projection`（near→0、far→1、
  `LessOrEqual`、清 1）只留给镜像反射、反射探针、阴影贴图这些自有深度目标的 pass，不要混用。
  所有手动读场景深度的着色器（合成、SSR、线 overlay、软粒子、透明折射、尾焰/Waterfall 软交）都按
  **值越大越近、0 = 远平面** 取值：MSAA 取 `max`，线/SSR 的遮挡比较方向与标准相反。改投影或比较方向必须同步这些点。
  原因：标准深度在 `near=0.24 m / far≈1e7 m` 下，1000 km 高度处的深度分辨率是几百公里，地形表面/背面/天体背面
  会互相覆盖、随镜头运动闪烁（详见 decision-log §28）。
- **船体高度读数必须用 `Vessel.SurfaceAltitudeAt(simTime)`**：滑行段 `_position` 停在最后一次点火/物理位置，
  直接读 `SurfaceAltitude` 会让高度表一直卡在旧高度（例如 110 km），而飞船其实已在几千公里轨道。
- 单位：米、秒、千克、弧度。时间用 `double` 秒；角度只在 UI 层出现。
- 近/远平面**按视图分别算**（地图视图与飞行视图差几个数量级）：共用一套公式会把 10 m 级飞船裁掉，
  或让轨道线与星球分不开。经验公式与两次回归在 `docs/decision-log.md`「近远平面」两节。
- 天体球"防缝膨胀"1.002 那类 hack 是刻意的，别当 bug 修掉。

### 3.6 地形流式传输规则

地形在 Core 里是 `CubeSphere` + 四叉树 + 高度图采样，**在渲染器里就是一堆普通网格**。

- 高度场生成在 `TerrainAssets`（`GeneratorVersion = 11`，类地 `EvaluateTerrestrial`）：在原来的大陆/海岸、
  纬度湿度/副热带沙漠带基础上分出地貌省：**平原**（低省噪声区，细粒起伏仅 ~0.003 raw）、**丘陵**
  （`hillMask` 区的圆润 FBM，42 领域频率、±~0.075 raw）、**山脉**（`relief` 高省区里的 ridged 三尺度
  山系，唯一能到雪线以上的地形）和**沙漠沙丘**（干旱带 + 低地 + 非山 + 沙海噪声的低地沙海；只在
  raw .53–.72 展开、振幅 ±0.030 raw≈±320 m 以免把岸线挖进海里）。
  - **沙丘不能用整片沙漠一个固定风向的正弦波列**（v8 两套固定风向 + 36 km 波列 + 弱扭曲 2 rad@6，
    扭曲相位梯度只有波数的 ~3%，地图/轨道视角就是一片平行斜纹，已被否）。现在是**离散沙丘场拼块**：
    低频分区噪声 `t = .5+.5·clamp(FBM(dir·2.45,2,seed+631)·1.6,±1)`，阈值 .30/.55/.78、过渡半宽 .025，
    把沙漠划成四类不规则块（权重互补且和为 1）：①主风向长波沙垄（`DuneWindAxis`，40 km）；②中间走向
    `DuneAxisC = normalize(A+B)`（约 45°）的**新月形沙丘群**（26 km，`patchGate = SmoothStep(-.08,.20,
    FBM(dir·19))` 把垄切成断续弧段）；③次风向长波沙垄（`DuneWindAxisB`，与 A 夹角约 93°，33 km）；
    ④**星状/杂乱沙丘**（`Ridged(dir·13)` 45% + `Ridged(dir·46)` 55%，无统一走向）。每块内走向固定
    （局部平行是真实沙海形态），块与块走向不同、边界窄带交叉过渡；另有中尺度振幅 `duneAmp =
    .12+.88·SmoothStep(-.34,.20, FBM(dir·8.5,seed+661))` 让部分沙海退成近平坦沙席。相位扭曲只加到
    **中等幅度**（线状 A：9.5 rad@5.8 + 2.8 rad@15 + .55 rad@34；B：8.0@6.5 + 2.4@16；新月形：
    4.2@8 + 1.6@21）使垄脊弯曲/分叉，不再绕成同心指纹环；A 另有 `lineGate .76+.24·SmoothStep` 打断部分
    垄线。**不要再改成风向轴随噪声连续旋转或大幅相位扭曲（|∇warp| 接近/超过波数 k 或轴导数进入相位
    梯度会在 k 尺度产生相位极值，地图上出现同心圆/指纹纹）**。剖面仍是 `DuneProfile = (sin φ +
    .34·sin(2φ+skew))/1.34`（迎风缓/背风陡，skew 随低频噪声微调）。
  - 每像素的 `TerrestrialFields` 同时喂给配色：沙海/砾漠分开、沙丘波峰波谷 ±5% 反照率（`DuneWave` 为
    拼块混合后的值）、平原偏干草原、丘陵偏林、沙漠带沙强度阈值 30–220 m；类地 `Create` 按行
    `Parallel.For`（每像素只依赖方向，确定性）。改高度/调色必须 bump `TerrainAssets.GeneratorVersion` 与
    `TerrainTextureAssets.GeneratorVersion`（当前 11 / 24），否则旧缓存继续复用。高度图 4.5 km/纹素决定
    可表达的沙丘波长下限约 15 km；我们取 26–40 km 是为了 4K 高度图和粗 LOD 预滤波都不混叠，更细的
    沙丘不做（沙丘场形态分区/波长常量都在 `TerrainAssets.cs` 顶部）。
  - **海冰当成陆地**（v11）：极地冰盖由 `PolarIceMask(dir, seed)`（`SmoothStep(0.93, 0.985, |y| + 噪声)`）给出，
    `EvaluateTerrestrial` 在收尾处把冰盖处的 raw 抬到 `SeaLevel + 0.018..0.032`（雪架，pow(1.8) 后几十米）。
    高度场、配色、碰撞、远距海陆掩码都从同一个 raw 派生：冰盖自动算陆地（雪白配色、可落船、海面不画在冰上、
    掩码为 0）。**不要**再把海冰画在海水贴图/海面着色里。
  - **海底是岩石灰**（v11）：`raw < SeaLevel` 的配色是中性灰岩石（浅水浅灰 → 深海暗玄武岩，见
    `SampleTerrestrialColor` 与 `TerrainTextureAssets.SeabedAlbedo`），不再有蓝色海水与海冰；海水是渲染层独立海面（§3.11）。

- 每个可见 patch 一个 handle：首次出现 `AddMesh`，LOD 变化 `UpdateMesh`，视线外 `RemoveMesh`。
  **不要**每帧重建全部 patch，也不要每帧 Add/Remove（handle 不复用，会无限增长）。
- patch 的连接方式与分辨率无关：索引表只按分辨率建一次（`TerrainPatchMesh.BuildIndices`）；
  顶点数 = `(res+1)² + 4(res+1)`（主体 + 四条裙边），索引数 = `res²·6 + 4·res·6`。
- patch 的顶点半径用 **`TerrainSurface.RadiusAtFiltered(direction, footprint)`**（`footprint = quad.Size·π/4 / res`），
  不是裸 `RadiusAt`：高度图一像素约 4.5 km，粗 LOD 的顶点间隔可达几十公里，直接点采样会把山峰随机采成尖刺，
  远处球缘和山脊就成锯齿。`PngImage.SampleGrayFiltered` 在首次使用时建单通道 2× 盒式金字塔（X 环绕、Y 夹紧），
  按足迹宽度做级间线性混合；足迹 < 1 texel 时退回原 `SampleGray`（贴地 LOD 与碰撞用的 `RadiusAt` 完全一致）。
  边界法线用同足迹的 `FilteredNormal`，`SnapBoundaryToCoarserNeighbors` 的粗边（`BuildCoarseEdge`）也按粗邻居
  自己的足迹求位置/法线，否则公共边会因滤波口径不同重新出现亮/暗线。`PickFacingEdge` 的距离只是粗判，
  仍用裸半径。**视觉高度在远 LOD 略低于碰撞高度是有意的**（碰撞/落地判定始终读 `RawHeightAt` 原始高度图）。
  四角（含粗边两端）统一用裸 `RadiusAt/NormalAt`，不随 patch 足迹滤波，保证跨 LOD 角点一致；
  细侧边界吸附按**物理 U0/U1 边**映射顶点列：face 2/3 的 `WriteVertices` 做了 `flipU`，U0 在 `c=res`、U1 在 `c=0`，
  不能固定用 `c=0/c=res`（否则半个星球的真正公共边不会吸附）。
- **状态按天体分开存**：`TerrainLodState`（迟滞 `CollapseHysteresis = 1.8`）、`TerrainPatchCache`（容量 3072 / 天体，
  `staleFrames = 120`）。缓存键是 `(面, 深度, u, v)`，**键里不含天体 id**——共用会直接画出别人的地形。
- 顶点暂存区、LOD 结果数组、patch 记录数组全部在循环外预分配。地形准备段是每帧最重的一步（命中缓存时仍约 20 ms），
  在里面 new 数组会把帧时间拉成锯齿。
- Core 的 `MeshData`（`TSP.Core.Rendering`，9 float 顶点：position/normal/color）与渲染器的
  `MeshData`（`TSP.Render`，`MeshVertex[]` + `uint[]`）**不是同一个类型**。转换在提取层做：
  UV 补 0、切线用 `MeshVertex.DefaultTangent`、颜色直接搬。
- 地表细节使用 `data/terrain/detail/` 的八张真实 PBR 图（4 张 1024² albedo + 4 张 normal/roughness），
  由 `TerrainDetailPbrAssets.Load` 读取并走渲染器纹理表 + 三平面采样；**不要**为细节另开描述符或第二套采样器。
  缺失/尺寸错必须抛异常（旧 `TerrainDetailAssets` 的程序灰度图集不再被渲染路径使用）。
- **按天体距离分两档渲染**：相机离地表 ≤1.5×半径时画地形 patch 壳；超过 1.5×半径时
  不生成/不上传任何地形 patch，改画启动时烘好顶点色的**天体球**（`TerrainSimplifyEnterMultiple` /
  `ExitMultiple = 1.3` 迟滞防边界抖动）。远距星球靠这颗球保持稳定，别把 LOD 壳留到远距——
  天体尺度下统一深度缓冲的分辨率不够，正反面/多层 patch 会 z-fighting 成"贴图闪烁"。
- **天体球与地形材质必须单面（`DoubleSided = false`）**：Core 绕序是从外侧看逆时针，与渲染器
  `FrontFace = CounterClockwise` 一致；开双面会把球/地形的背面也画进来，在 10⁶ m 尺度下
  与正面撞深度——表现是整颗星球贴图闪烁和近距边缘闪烁。飞船零件仍可双面（小尺度无害）。
  单面剔除与 §3.5 的 reversed-Z 主深度是两层保险：前者不画背面，后者让正面之间仍能正确深度排序。

### 3.7 尾焰输入契约（`Scene.Plumes`）

- 默认路径 **Waterfall 模板尾焰**（`Scene.Plume = PlumeStyle.Waterfall`）：**逐行移植** Waterfall 的
  `Waterfall/Additive (Dynamic)` 着色器 + 它的真实模板数据（见 `docs/adr/0013-waterfall-template-plume.md`）。
  **没有 compute、没有 3D 纹理、没有重采样**，也没有手写层表或物理边界波（旧 `PlumeOutline` 已删除）：每台发动机
  每帧把选中的模板求值成最多 `WaterfallPlume.MaxDrawsPerPlume` = 15 次加性 draw（`Plumes/WaterfallPlume.cs`、
  `WaterfallCurve.cs`、`WaterfallTemplateData.cs`、`WaterfallMesh.cs`、`ShaderSources.WaterfallPlume.cs`）。
- **模板数据是生成的，不要手改**：`src/TSP.Render/Plumes/WaterfallTemplateData.cs` 由
  `tools/WaterfallTemplates/extract_templates.py` 从 GitHub 上的 Waterfall（`KSPModStewards/Waterfall`，commit 写在脚本里）
  与 RealismOverhaul 的 `rowaterfall-srm-vac-1.cfg`（固体模板）原样提取：10 个模板（Kero/Hydro/Metha/Hyper/Solid × lower/upper），
  只留 `fx-cylinder` + `Waterfall/Additive (Dynamic)` 效果；每个模板的原始 URL 存在 `SourceUrl`。改数据要重跑脚本并重跑冒烟。
  额外按名字丢掉 `throttleFX`（节流瞬态闪光：大号暖色空心锥，throttle<0.45 时在喷口旁画出一圈光环，点火瞬态必然扫过该区间）、
  `plume1`（贴在喷口平面的短空心反 Fresnel 筒，渲染成绕喷口硬边浮动光环/盘）与 `plume1blue`（hydrolox-lower-4 的真空扩散层：
  SpeedX 116 / TileX 4 高速绕周滚动，真空下 ExpandBounded 跳到 15，在尾焰周围画出一整圈旋转的蓝色扩散带）——
  见脚本 `DROPPED_EFFECT_NAMES`。
  液氢真空层（hydrolox-lower-4 / hydrolox-upper-1 的 `plume2`、`plume2-2`，真空下它们是整条尾焰的全部可见层）在生成器里
  降噪稳焰（`STEADY_VACUUM_*`）：Noise 3.0/4.97 → 0.9、SpeedY 70 → 10（原来 3.5 个纹理周期/秒的轴向滚动 + 噪声直接
  乘 Fresnel 指数，真空里看起来飘忽闪动；降到 0.9 / 10 保留一点轻微闪动，冒烟锁在 Noise 0.5..1、SpeedY 4..10）。
- 原理速查（与 Waterfall 源码一致）：控制器只有 atmosphereDepth / throttle / random（random 运行时取 0.5）；
  大气密度轴 `d = pow(clamp(p_atm, 0, 1), 0.5128)`（`WaterfallTemplates.AtmosphereExponent`）；修改器按 cfg 顺序把 base 值
  `REPLACE/ADD/MULTIPLY/SUBTRACT`；求值后亮度低于 `MinimumBrightness = 0.005` 的效果不画；喷管面积比
  `Nozzle.AreaRatio ≥ UpperStageAreaRatio(25)` 选 upper 模板，否则 lower。`BuildDraws` 在帧路径上**零分配**（scratch 复用）。
- **模板单位**：`fx-cylinder` 等效网格半径 1、长 1（局部 y∈[-1,0]、uv.y=1 在喷口、uv.x 绕周）；世界尺度 =
  `ExitRadius / template.ReferenceScale`（模板自己的主柱半径：kero lower 0.21、hydro lower 0.75、solid 1.0 等），
  即 ROEngines 给每台机配的 `scale` 关系（RD-107 1.285×0.21 ≈ 0.27 m 出口半径）。顶点展开
  `ExpandOffset + ExpandLinear·arg + ExpandSquare·arg² + ExpandBounded·(1−exp(−3·arg))`、法线解析重建、滚动噪声、
  平面化 Fresnel（rim/rim2）、淡入/淡出/对称肋条、StartTint→EndTint 与 `ClipBrightness` 全部照抄 Waterfall。
  模板颜色按 Unity 线性色彩空间从 sRGB 线性化（生成器里转好）。**不要改回 0.5 半径网格，也不要凭感觉改展开系数**。
  网格接缝列必须复制顶点（`WaterfallMesh.Create`：每环 `segments+1` 个顶点，u=0 与 u=1 同位置）：共享接缝顶点会让
  最后一格 u 从 (n−1)/n 插回 0，整段噪声被拉成沿尾焰的一条亮直线（冒烟测试锁每三角 u 跨度 ≤ 1/segments）。
- push 常量块 `WaterfallPlumeConstants` = **12 个 vec4 = 192 字节**（Head/Dir/Scale/Offset/Cam/Tint0/Tint1/Shape/Optics/
  Fresnel/Fade/Motion；启动时检查 `maxPushConstantsSize`，冒烟测试锁偏移），C# 与 GLSL 必须逐字节一致。时间基准
  `_Time.x = seconds / 20` 写进 `Scale.z`；噪声用共享 `plumeNoise` 的单通道按 `NoiseVariant`（fx-noise-1..4 的实测均值/标准差）
  仿射归一化；随机种子写 `Scale.y`，噪声 variant 写 `Fresnel.w`。
- 模板亮度是给 KSP 的 HDR 相机调的，`PlumeInstance.EmissionScale` 是全局亮度增益（Viewer 传 24，`BuildDraws` 夹到 0..64），
  在 0.005 阈值剔除前乘进 `Brightness`，海平面与真空都靠该增益校准。液氢下层用 `waterfall-hydrolox-lower-4`
  （自带 shock 锥 + 下游 MainPlumeDyn 阶梯=**马赫盘**、48 m 长 MainPlume=**长尾焰**），上层用 `waterfall-hydrolox-upper-1`；
  lower-4 里作者给海平面调的暖色/红色层在生成器里按亮度重映射到蓝白冷色（`tint_for_fuel`），保持液氢近乎无色偏蓝的观感。
- 求解器路径（`PlumeStyle.Solver`）仍在：compute 管线 + 乒乓缓冲 + 每台机的 3D 体积纹理 + 体积积分。
  它在**帧最前面**跑（`RecordPlumeLadder`），因为后面的尾焰 pass 要采样它刚写出的场。
- 输入字段（`PlumeInstance`，`RocketPlume.cs`）：
  `Position`（渲染空间）、`Direction`（背离喷口）、`Throttle`（0..1，稳定后的值）、`IgnitionTime`
  （阀门开启时刻；负值 = 已经稳定运行）、`Ignition`（`EngineIgnitionState`，**程序每帧写回**）、
  `Length`、`ExitRadius`、`Fuel`（Kerosene/Methalox/Hydrolox/Hypergolic/Solid）、`Nozzle`、
  `AtmosphericPressure`（0 = 真空，1 = 海平面 101.325 kPa）、`Distortion`、`EmissionScale`。
  模板路径的 throttle 取 `EffectiveThrottle × Ignition.Combustion`。
- 实际油门用 `PlumeInstance.EffectiveThrottle`（= `Throttle × Ignition.Throttle`），
  不要读裸 `Throttle` 判断"这台机现在亮不亮"。
- 点火瞬态是纯函数：`EngineIgnition.Evaluate(secondsSinceLightUp)` → `EngineIgnitionState`
  （`Throttle/ChamberScale/Combustion/ShockPhase`）。填充 60 ms、额定 250 ms、18 Hz 振铃、
  起动激波 120 ms 扫过全场；程序每帧按 `IgnitionTime` 求值写回，渲染器只读。
- 上限 `Scene.MaxPlumes` = 50（2027-01-01 按总师要求由 8→16→50）。
- **发动机亮起（Viewer 侧）**：喷管内部放一个自发光内钟罩（`BuildEngineGlowMesh`，半径按 `tools/blender/build_parts.py`
  的喷管内壁内缩 40–60 mm，只在燃烧/点火时绘制，`Material.Emissive` 每帧按 `throttle × Ignition.Combustion` 写）。
  **这组亮度（`EngineGlowColor=(1.35,1.75,2.35)` × `EngineGlowIntensity=2.4`）是调好的第一版，别再随意调低**。
  旧的喷口两枚加色 billboard 粒子已删除：Waterfall 模板自带喷口亮层，它们只把喷口洗成白球。
- 点火启动过渡：`SetVesselPlume` 按墙钟 `plumeTime` 记录本次点火起点，写 `plume.Ignition = EngineIgnition.Evaluate(t)`，
  尾焰亮度（`Combustion` 进模板油门）与内壁自发光跟随同一 `Combustion/Throttle/ShockPhase` 起亮（约 0.25 s 到额定 + 闪光）。

### 3.8 天空、IBL 与反射

- `Scene.Sky`：`Atmosphere`（物理大气散射叠在星空上）、`Space`（同一趟天空 pass，密度强制为 0，只剩星空与太阳盘）、
  `None`（清成 `Scene.Background`，地图视图）。**当前实现：飞行视图用 `Atmosphere`，地图视图用 `None`；**
  `SkyMode.Space` 也走同一趟天空 pass（有星星的天空），不需要调用方再画线。
- **天空 pass 只画天体背景**（`ShaderSources.SkyFragment`：程序化星空 + 太阳盘，星星按当地空气密度压暗）；大气散射在
  **独立的全屏大气 pass** 里现算（`RecordAtmospherePass` / `ShaderSources.AtmosphereFragment`）：从 `frame.invViewProj` 与深度重建每条像素的视线/表面距离，
  对空气柱做 Rayleigh + Mie 单次散射积分（24 步、解析太阳透射），得到白天的蓝天、晨昏线、地形气透视和轨道上看行星边缘的
  蓝色光晕。**散射结果直接乘到场景色上**，所以地形/天体/飞船与背景同一天空函数，且没有"多少公里以下算大气"的开关。
  **它排在场景 pass 之后、粒子 pass 之前**（工作 HDR 总是存在；MSAA 时场景先 resolve 到 `_hdrResolve` 供其采样，粒子 pass 再把合成后的工作 HDR resolve 回去，单采样走 `CopyImage`），
  这样粒子/尾焰/再入等离子等加性发光叠在大气之后、不被大气透射率压暗或洗白；透明层仍在合成 pass 里按 premultiplied alpha 叠加（不参与大气衰减，属已知取舍）。
  `CompositeFragment` 只做 SSR 混合 → 透明合成 → 曝光/Bloom → ACES/sRGB/抖动，**不要再把散射搬回合成 pass**。
- 积分的 24 步不是均匀铺在弦上：分层大气（对流层密度标高约 10 km）在 1000 km 级弦长上均匀采样会锯齿/闪烁。积分器在**最近地心点**
  （或表面/场景深度截断的端点，`tPeak = clamp(-b, tStart, tEnd)`）把路径分成两段，按两段长度比例分配步数，
  每段用 `u³` 曲率把采样堆到 `tPeak` 附近（`SkyAtmosphereScattering`）。行星命中像素全部步数给近侧，
  掠射/天空像素两侧各占一半。
- **场景深度重建的命中距离只在可靠范围内用**：深度现在是 reversed-Z（`near/z` 型映射，精度约 `z·2⁻²³`），
  但 `AtmosphereParams.w` 仍用 `SkyModel.DepthTrustDistance(near)`（约 4 km）作为界：超出界面的远处地形一律走
  解析行星球遮挡（命中面球用 `tPlanet`，命中行星边缘以上地形用最近点 `-b`），避免斜坡地形的深度量化进入散射
  积分形成等高线。近处地形/飞船仍走深度做气透视（见 decision-log §19）。
- 大气高度输入必须是**相机相对参考球面（平均半径）的高度**：`RenderExtract.SetSkyFromAltitude` 的 `altitude`
  在 `Program.cs` 里由 `(camera.Eye - 天体中心).Length - MeanRadius` 算出，`SetSkyUp` 同传该径向。
  **不要用 `vessel.SurfaceAltitude`**：那是船底接触点相对当地地形的净空，轨道上会随脚下 15 km 起伏的山与海面
  来回跳，低空密度变化快，会给天空亮度打出来自地形的闪烁。尾焰的 `AtmosphericPressure` 用同一口径
  （`SetVesselPlume` 的 `radialAltitude` 参数），不再用相对地形的净空。
- **尾焰环境气压必须乘天体表面大气密度**（`SetVesselPlume(..., atmosphereDensityScale)`，Program 里与天空共用
  同一个 `vessel.Body.Id == "tulth" ? 1 : 0`）：无大气天体（Tunar 等）任意高度都是真空 0，发动机只做单调扩张；
  不能只按高度套 `SkyModel.PressureAtAltitude`，否则无大气的卫星低空也会出现大气里的收缩/激波节。
- 大气输入在 `Scene`：`SkyAltitude`（相机离参考球面高度，m）、`SkyPlanetRadius`（行星平均半径，m）、`SkyDensityScale`
  （表面大气密度系数：Tulth 1、气航天体 0；`Space` / `None` 在渲染器里强制为 0）。提取层每帧用
  `RenderExtract.SetSkyFromAltitude(altitude, radius, density)` 写入。大气轮廓只有一条（USSA76 分层大气：
  海平面 101325 Pa / 288.15 K / 1.225 kg/m³，0–86 km 标准递减率，86–90 km 平滑衰减，**90 km 起气压与密度严格为 0**）：
  `SkyModel.DensityRatio(h)`（归一化密度）与 `SkyModel.PressureAtAltitude(h)`（归一化气压，随温度变化不再等于密度比）；
  天空散射着色器用 `SkyAirDensity` 同一张 8 层表（含当地标高，用于太阳透射）。Core 侧权威是
  `TSP.Core.Physics.AtmosphereModel.EarthLike`（`DensityAtAltitude` / `PressureAtAltitude` / `DensityRatio` / `PressureRatio` /
  `SpeedOfSoundAtAltitude` / `TopAltitude = 90 km`），改表必须两边同步。旧的 `Scene.SkyAir` 高斯 40 km 曲线和
  `SkyModel.AirFactor` 已删除；`DensityScaleHeight = 8 km` 仅作名义参考常数保留。
- 天空的"上"是 `Scene.SkyUp`：世界是行星中心的，**+Y 不是任何地方的地垂线**。提取层每帧传当地径向
  （`RenderExtract.SetSkyUp`），大气壳的球心/相机位置由它与 `SkyAltitude/SkyPlanetRadius` 决定。
- IBL 分两半：CPU 算 split-sum BRDF LUT（`IblMaps.CreateBrdfLut`，64²，128 采样，8 位数据贴图）；
  GPU 在启动时烘焙天空 1024×512、辐照度 32×16、预过滤镜面链 512×256 × 8 级，全是 RGBA16F
  （`VulkanRenderer.Ibl.cs`，三个全屏 pass，参数走 push constant）。烘焙的规范帧是 +Y-up，太阳固定在高仰角
  （`BakeIbl` 不再用 key light 的传播方向：物理散射下晨昏线太阳会把环境烤成暗天，默认起步在阳面）。
  **PBR 采样烘焙天空时必须把方向按最短弧从实时太阳旋到烘焙太阳** `IblCanonicalSun = normalize(vec3(0.20,
  0.90, 0.38))`（`IblBakedDirection(v, liveSunDirection)`；只旋 `irradianceMap` / `prefilteredMap` / `skyMap`
  的查表方向，平面反射与探针是世界空间捕获不旋）；**这个常量必须与 `VulkanRenderer.Ibl.cs` `BakeIbl` 的
  `sunDirection` 字面量同步**。**还要乘 `skyDaylight = smoothstep(-0.10, 0.10, dayElevation) *
  PlanetEclipse(vWorldPosition, liveSunDirection)`**。`dayElevation` 在片元距当前天体球心（`eclipseSphere`）
  4×半径内取**位置径向** `normalize(vWorldPosition - eclipseSphere.xyz)` 与实时太阳方向的点积，否则退回
  `dot(nGeometry, liveSunDirection)`（法线贴图前的几何法线）。**不要用面法线太阳高度代替位置高度**：正午
  太阳在头顶时，竖直箭体贴着太阳的侧壁法线几乎与太阳垂直，按法线算会把整块侧壁判成"夜面"而全黑
  （decision-log §39）。烘焙环境只是白昼天空；星球暗面与夜面船体仍按当地太阳高度/行星遮挡压暗
  （decision-log §26/§27）。夜面只剩固定的 `Scene.Ambient`（viewer 0.02）。
- **行星本影**（`Scene.EclipseSphere` → 帧常量 `eclipseSphere`；`Program` 每帧用飞行视图的
  `planetCenterNow / skyRadius / camera.Eye` 调 `RenderExtract.SetEclipseOccluder`，渲染空间球心）：
  PBR 方向光循环对第一盏方向光（太阳）乘 `PlanetEclipse(vWorldPosition, l)`（球遮挡：射线到太阳穿过球
  即阴影；半影宽 `postParams.w·tca`，`smoothstep(R-penumbra, R+penumbra, 光轴到球心距离)`），并同样乘进
  `skyDaylight`（夜面飞船的竖直侧面也要按位置压掉，不能只看法线朝向太阳方位）。这是球近似，不含地形剪影/日食环；只影响 PBR
  物体，尾焰/粒子是加性自发光不受本影影响（夜里仍发光）。IBL 旋转/本影不改任何纹理表、push 或 pass 顺序。
- **太阳阴影（多级联）**：viewer 开启 `ShadowStrength = 1.0`，所有级联都以 `Scene.ShadowCenter`（`RenderExtract.AddVessel`
  设为船底 + 船轴 × 半长；航天中心在眼点附近时改由 `AddSpaceCenter` 接管，见下）为中心、共用光照方向，半宽由 `ShadowCascades.ComputeRadii` 在 `ShadowRadius` 与 `ShadowRadiusFar` 之间按**近密远疏的幂次曲线**生成（数量 `Scene.ShadowCascadeCount`，1..`Scene.MaxShadowCascades = 4`，默认 4；`t = i/(n−1)`、`radius = near·(far/near)^(t^1.5)`，首末精确等于 near/far；旧的纯几何级数在 far/near=300 时中段已到 8–52 cm/texel，地面几十米外的阴影看起来就是粗的"远级联阴影"）。
  `ShadowRadiusFar <= ShadowRadius`、`BeginFrame` 把它重置 0、或地图视图时退化为单级近级联。viewer 参数 12 m / 1000 m →
  4 级约 12 / 28 / 133 / 1000 m（2048² 下 1.2 / 2.7 / 13 / 98 cm 每 texel）；航天中心接管时 far = 3600 m →
  约 12 / 36 / 268 / 3600 m（1.2 / 3.5 / 26 cm / 3.5 m 每 texel）。航天中心的级联中心追随**视线与场地地面的交点**
  （离相机地面投影最多 1500 m，仰视/平视退回相机投影），所以近三级始终罩在画面中心看的火箭/建筑脚下；
  不要再改回"以场地原点为圆心夹在 1100 m 内"——站在 2/3 号发射台/跑道/厂房时中心会在几百米外，地面阴影只剩最粗的远级联：
  - 存储：一张 2048²×4 层 D32F **2D array**（`_shadowImage`）；每层一个 2D view 作为渲染附件（`_shadowCascadeViews`），
    整体一个 2DArray view 绑到描述符 **binding 1**（GLSL `sampler2DArray shadowMaps`）。原 binding 17 已删除：
    描述符 layout 0..16、池 `3*(14+MaxTextures)`、镜像/探针复制集合 17 个。
  - 管线：层 0（近级联）FrontBit 剔除 + 纯顶点管线（只写背面）保住船体自阴影与接触阴影；层 1..3 用 BackBit 剔除
    （**不能**用 FrontBit，否则单面地形被剔掉没有地形自阴影），Masked 材质对应两套管线（`_shadowMaskedPipeline` /
    `_shadowMaskedFarPipeline`）。每层独立 barrier 只转换自己的子资源范围（Undefined → DepthAttachmentOptimal →
    ShaderReadOnlyOptimal）。
  - 矩阵：`ShadowVertex` 与 `ShadowMaskedVertex` 按 push 的 `shadowMatrixIndex` 选矩阵：`-1..-4` = 级联层 0..3
    （`frame.shadowViewProj[min(-index-1, 3)]`），`0..5` = 点光/探针面。`FrameUniforms` / GLSL `Frame` 里
    `mat4 shadowViewProj[4]`（取代 `lightViewProj` 与 `farLightViewProjection`）、末尾 `vec4 shadowCascadeRadii`
    （x..w 各级半宽）、`shadowParams` = (1/mapSize, strength, cascadeCount, 0)。
  - 稳定性：所有级联共用**同一次吸附**的 `ShadowCenter`——按最近级联的 texel 世界尺寸 `2R₀/mapSize` 在光空间 x/y 轴向上
    round 对齐（轴由 `float4(1,0,0,0)*invNearView` 得），避免船移动时阴影纹素爬行闪烁；`lightUp` 在 `|dir.Y|>0.99` 时
    换 `(1,0,0)` 防 `CreateLookTo` 退化。
  - 采样与过渡：`SampleSunShadow` 从细到粗找第一个包含接收点的级联（盒边界统一归一化到 [-1,1]：
    `edge = max(|x|, |y|, |2z-1|)`，其中 `|2z-1|` 把 0.1..4R 的深度面折算到与 ±R 横向相同的尺度；**不能只看 z∈(0,1)
    跳过深度面**，否则低太阳角下地面会沿光方向被近级联硬切出一圈跳变）；在边缘 `[0.70,0.96]` 内 `smoothstep`
    淡到下一级（`mix(coarser, finer, weight)`，4 级相邻比约 4.4，band 内下一级权重为 1）；最后一级 `[0.88,1.0]`
    淡到受光。每级深度布局相同（box ±R、深度 0.1..4R），5×5 PCF 与偏置公式不变：
    `texelWorld = 2R/mapSize`，法线偏移 `texelWorld·(1+1.5·(1-nDotL))`，深度偏置 NDC `0.25·texel`（世界尺度，
    **不能写死 NDC 0.0008**）。
  - 已知代价：每帧 N 趟全场景不透明深度 pass（默认 4 趟，地形 patch 也进顶点阶段；未做 CPU 视锥剔除）；级数由
    `Scene.ShadowCascadeCount` 可调，地图视图 far=0 只跑近级。
- 太阳盘（`SkySunDisc`）按**真实视半径**画：`Scene.SkySunAngularRadius`（弧度，默认 0.00465 ≈ 太阳/母星比值）
  经 `postParams.w` 传给天空 pass 与探针天空；提取层 `SetSun(toSunNow, sunAngularRadius)` 每帧由
  `asin(恒星半径 / 飞船到恒星距离)` 写入（Tolar 在 Tulth 处 ≈0.266° 半径，太阳从地球看同量级）。盘面边缘是
  按一个屏幕像素角宽（`SkyPixelAngle` 由 `cameraForward.w` 与 `postParams.z` 求）的解析 `smoothstep`，
  `60×` 亮度让它在 bloom 里发亮。**不要再回到 `pow(alignment, 300)` 那类固定角宽公式**——它半亮半径好几度，
  看起来是一块比行星还大的白斑。IBL 烘焙没有 per-frame uniform，用 `SkySunDefaultAngularRadius` 常量（同值）。
- 天空函数只在 `ShaderSources.SkyPrelude` 里写一份（`SkyAtmosphereScattering` / `SkySunDisc` / `SkyStars` /
  `SkyAtmosphere`），IBL 烘焙、天空 pass、探针、大气 pass 都 include 它：**改天空色/散射只改这一处**。
  `SkyPrelude` 带 `#version` 行，用它就得排在最前。
- 星空是程序化的：两层抖动网格（亮星 + 尘埃），星点半径按 `frame.postParams.z`（1/高度）换算成像素，
  所以换分辨率不会变大变小；哈希里的 `sin(theta)` 用来抵消等距柱状投影在两极的密度堆积。星星能见度按当地空气密度
  连续压暗（`SkyStarVisibility`），只活在天空 pass 里，不参与深度；调用方的 `Scene.Lines` 星星只留给地图视图。
- 反射三件套各有开关与材质位：平面反射（`Scene.PlanarReflectionEnabled/Height/Strength` +
  `Material.PlanarReflection`，镜像相机的 up **不要取反**）、六面探针（`ReflectionProbeEnabled/Position/Range/Strength` +
  `Material.ReflectionProbe`，粗糙度走 blit 出来的 mip）、SSR（`ScreenSpaceReflectionEnabled/Strength` +
  `Material.ScreenSpaceReflection`，掩码写在 PBR 输出的 alpha 里）。探针天空走物理散射；平面反射的镜像天空 pass
  仍只画星空/太阳盘（没有单独的合成大气，属已知限制）。
- **主深度图必须带 `SampledBit`**：软粒子、SSR 与大气 pass 的距离重建都要采样它。漏掉时带样是 0（不报错），
  表现为"软粒子不淡出、SSR 一条命中都没有、没有大气气透视"。排查先看这里。

### 3.9 星球贴图与地表细节

- 母星 Tulth 的球体与地形 patch 使用同一套**程序生成、可缓存**的无缝贴图组（`TerrainTextureAssets`，核心层生成 PNG
  到 `data/terrain/tulth/planet-*.png`，`planet.meta` 指纹不符自动重生成）：8192×4096 等距圆柱 albedo（sRGB）、
  切线空间法线、glTF 打包的 ORM（R 遮蔽、G 粗糙度、B 金属度）。映射约定：u 从 +X 起向 +Z 为东，v 北极 0 → 南极 1。
  三张图用满 **`MaxWidth = 8192`**（高度图 4096 宽的 2× 过采样，赤道约 2.2 km/纹素）；生成先读入 `rawGrid`，
  逐行计算（`Parallel.For`，行间独立、结果确定）以控制首次生成时间。
- **海岸线是抗锯齿生成的**：先生成 0/1 陆地 mask，用 5-tap 二项式核沿 X（环绕）/Y（夹紧）各做 4 个可分离 pass
  （共 8 pass）得到平滑的子纹素 `coastalCoverage`，再用 `ShorelineLandFraction` 以 4× 斜率在 0.5 附近收窄颜色混合带
  （保留约 1–2 纹素过渡同时不把海岸糊成宽带）。水侧纹素在混入陆地色时，`ColorMap` 的水蓝色必须改用上坡邻居的
  陆地调色板（否则混合后半段仍是蓝色，台阶依旧）；配色/法线/ORM 的计算全部保持原有 biome 规则。
  改动生成公式时 bump `GeneratorVersion`（当前 24）；首次启动会重建 8192×4096 三张 PNG，之后读盘；
  三张 RGBA8 + 完整 mip 链约占 536 MiB 显存。v24 水侧（`raw < SeaLevel`）是灰色岩石海底 `SeabedAlbedo`
  （按水深浅灰→暗灰、中性亮度扰动），水下与陆地一样按坡度求法线、岩石粗糙度（旧的"水下平坦法线 + 粗糙度 0.07"已删）；
  **`surface` 图 B 通道（metallic，材质 `Metallic = 0` 所以不影响 PBR）存海洋掩码**：`raw < SeaLevel` → 255，陆地/海冰 → 0，
  供远距/地图视图的海面 pass 裁海陆（不占新纹理槽）。
- `Material.SphericalMapping`（push `materialFlags` bit 5）让 PBR 片元逐像素解析球面映射：宏观球面 uv、导数与
  `sphereTangent` 仍用 `vLocalPosition`（`textureGrad` 避免经线接缝取到巨大导数糊一 mip；宏观图 8192²、2.2 km/纹素，
  float32 精度足够），不用改核心 `MeshVertex` 或复制接缝顶点。地形 patch 与球体共用它。
  **精细细节三平面（`detailScale ≈ 150000`）不能直接用 float32 `vLocalPosition` / `detailPosition`**：
  `local * 150000` 分量达 ~1.5e5，float32 ULP 为 0.015625 瓦片 ≈ **0.30 m**（19.4 m 周期），`sampleUv` 小数只剩 64 档，
  且 `dFdx` 在量化坐标上求导会让绝大多数像素块导数为 0、跨阶块突跳 16 纹素（随机跳 mip 形成盐椒噪点与水平 ~0.3 m
  走停抖动，decision-log §46）。现行高精度链路：
  - 地形 patch 模型矩阵的 `position` 属性本来就是 `(v − anchor) / scale` 的小量（量级 ~1e-3，float32 插值精度
    亚毫米级），经 varying location 6 `vLocalOffset` 直通片元（不插值 ~1.0 的单位方向 `vLocalPosition`）；
  - `RenderExtract.AddTerrainPatch` 用同一个 `slot.Anchor / scale` 在 double 里算好并拆成 `hi = (float)v`、
    `lo = (float)(v - hi)`，填进 `SceneObject.DetailOriginHi/Lo`（push 的 `detailOriginHi/Lo`）；天体球为 0；
  - PBR 片元用**双单精度（float-float hi/lo，`dsTwoSum`/`dsTwoProd` 走 `fma`）**合成 `anchorDs + offsetDs` 并
    `dsNormalizeV3` 归一，乘 `detailScale` 得到 ~40 nm 精度的瓦片坐标 `detailPosDs(hi, lo)`；导数用线性抵消
    `dFdx(hi) + dFdx(lo)`（在 `if (spherical ...)` 一致控制流内、biome 分支之前算好）；
  - `DetailCellSplit` 在进三格抗平铺前把坐标拆成精确整数格号 `baseCell`、格内小数 `rel` 与按整数瓦片取模的
    `uvFrac`（levelScale 1、1/16、1/64 都是 2 的幂，对 hi/lo 分别乘是精确的）；`sampleUv = RotateQuarter(uvFrac + random.xy, quarter)`
    只在小数部分变化（与全局 uv 只差整数倍瓦片，Repeat wrap 下采样同一批纹素），抗平铺格哈希与视觉图案不变、无跨 patch 接缝。
  **真实 PBR 细节**由 `TerrainDetailPbrAssets.Load` 从 `data/terrain/detail` 读取（每层 1024²，缺失/尺寸错会抛异常，
  不静默回退）：`grass / rock / sand / snow` 各一张 sRGB albedo（`*-albedo.png`）和一张 OpenGL 切线空间法线
  （`*-normal.png`，RGB 法线、alpha 乘 roughness）。素材来自 Poly Haven CC0，来源与处理写在
  `data/terrain/detail/CREDITS.md`。`Material.DetailTexture / DetailNormalTexture` 分别是 L0 的 4 张 albedo 与
  4 张 normal 槽位基址，`DetailTextureLevel1 / DetailNormalTextureLevel1 / DetailTextureLevel2 /
  DetailNormalTextureLevel2` 是 L1/L2 的基址（各 4 张连续槽位，默认 -1 = 无）；`DetailScale ≈ 150000`，
  `DetailStrength = 0.75`，`DetailNormalStrength = 0.9`。
  **细节是 3 级多级纹理**（`TerrainDetailLodAssets.Build` 确定性生成，不落新磁盘素材；`TileScale` 指一个瓦片
  每边覆盖多少个 L0 瓦片）：L0 `1024²`、`TileScale = 1`（CC0 实拍源图，周期 = 均半径 / DetailScale ≈ 19.4 m，
  名义 ~1.9 cm/纹素，斜投影方向更长）；L1 `512²`、`TileScale = 16`（覆盖 16×16 个 L0 瓦片 ≈ 310 m）；L2
  `512²`、`TileScale = 64`（覆盖 64×64 个 L0 瓦片 ≈ 1.24 km）。L1/L2 是**单张连续的远距大区域 PBR 贴图**，
  不是小图拼贴/马赛克；只有 L0 字段的旧材质在远处用 `DetailAvailableWeights` 把远权重折回 L0，不会掉细节。
  - **远级内容**（`TerrainDetailLodAssets.cs` `BuildLayer`）：对每层源图实测线性 albedo 均值/各通道标准差、
    归一化法线 xy RMS、roughness 均值/标准差；用周期梯度噪声 fBm（5 个八度、基频周期 4 → 4/8/16/32/64，
    低频周期值噪声域扭曲 0.12）生成两张零均值单位方差场（height/hue），按实测均值/标准差合成 albedo
    （线性空间、相关高度+hue 色差；大区域对比 0.55/0.42×源标准差，法线 xy 目标 RMS 0.32/0.22×源、
    roughness ±0.4×源标准差；对比压低是为了低空不抢真实地形）。输出 sRGB albedo 与 OpenGL 法线+alpha，
    随后把线性均值偏移回源均值。整张纹理周期无缝、可平铺、确定性（并行只写各自索引；gradSquare 等统计量
    顺序汇总，禁止并行累加浮点）。实测生成约 0.4–0.55 s。**不要再烘焙多格源图马赛克，也不要把源图直接
    拉伸**：前者/后者都会在远处明显看成小图拼贴/放大后源图自带的规则叶纹（草法线是斜向网格），用户已否决。
  - **着色器**（`ShaderSources.cs`）：三平面投影；`rho = max(|dFdx(uv)|, |dFdy(uv)|)` 是 L0 瓦片/屏幕像素；
    `DetailLevelWeights(rho)`：`w0 = 1 - smoothstep(1/48, 1/16, rho)`；`toL2 = smoothstep(1/128, 1/64,
    rho/16)`；`L2out = 1 - smoothstep(1/128, 1/32, rho/64)`；权重 `(w0, (1-w0)(1-toL2), (1-w0)toL2·L2out)`，
    权重和 ≤1，余量回到宏观图（≈>5.7 km 开始淡出、约 23 km 淡完；1600×900 下 L0→L1 约 240–720 m AGL、
    L1→L2 约 1.4–2.9 km AGL）。L1/L2 的 uv/导数分别乘 `0.0625`、`0.015625`（与 `TileScale 16/64` 同步）。
    **三级都走同一套三角格 3 格哈希抗平铺**（`DetailAlbedoPlane / DetailNormalPlane`）：远级是程序化连续
    图，本身没有照片边缘，3 格混合不会产生“小图叠加”观感，只把 310 m / 1.24 km 的周期重复打散成平滑随机
    起伏；**不要**图省事改成远级单次采样，1.24 km 周期在 8–40 km 高度会出现明显蛋托状重复纹（已踩过）。
    级间线性混合、权重和 <1 时 albedo 回到层均值、法线回到 0、roughness 回到 0.72（连续淡出，不要再除以
    权重和）。
  - **三角格抗平铺**（`DetailAlbedoPlane / DetailNormalPlane`）：每个细节投影平面按该级三角格（间距 1 级
    瓦片）取最近至多 3 格，每格整数哈希出 `[0,1)²` 随机偏移和 90° 旋转（0..3），权重 `(1-r²)²`（r<1）归一
    混合；albedo/normal 共用格哈希、法线逆旋转回切空间；解析导数随象限旋转后走 `textureGrad`；偏离均值量
    除以 `sqrt(Σw²)` 补方差，albedo 截断 [0,1]。三级都走它（L0 打散照片瓦片重复；L1/L2 打散程序化噪声的
    周期重复）；三平面权重 `< 0.004` 投影跳过并归一化。不要删任何一级的抗平铺，也不要把 L1/L2 换回单次
    `textureGrad`（会出现蛋托状周期纹），也不要换回源图拉伸/马赛克（会出现小图叠加/规则叶纹）。
  - 着色器从宏观 albedo 判 biome 权重（草=绿占优、沙=偏红且不绿、雪=高亮、其余为岩，水/海冰跳过细节），
    albedo 除以该层实测线性均值后作为纹理对比系数乘到宏颜色上，法线在宏观法线贴图之后扰动 `n`，roughness
    从 normal 贴图 alpha 读入后调制 ORM 粗糙度。
- 贴图上到渲染器固定的 96 槽纹理表（`RenderHost` 构造函数传入 `TextureSource[]`，`VulkanRenderer` 构造时上传）：
  Tulth 占 27 槽（albedo / normal / ORM + 3 级 × (4 细节 albedo + 4 细节 normal)）；其余天体仍是顶点色球体。
  旧的 `TerrainDetailAssets` 512² 灰度图集生成器保留为早期工具/测试，但渲染路径不再上传它。
- 地形 patch 的顶点色在带贴图的天体上置白（避免贴图×顶点色双重着色）。顶点属性 `Position` 是**减锚点后的半径比小量**
  （`(v-anchor)/scale`，供模型矩阵与 `vLocalOffset`），`LocalPosition` 才是未减锚点的半径比（~1.0，仅供宏观球面 uv）。
- **地形 patch 顶点相对块锚点写入**（`TerrainPatchMesh.WriteVertices(..., Double3? anchorOverride)` + `AnchorFor(surface, quad)`）：
  行星半径 2.9e6 m 的绝对坐标塞进 float32 只有 0.25 m 分辨率，贴地时每个顶点带 ±0.125 m 径向噪点（0.7 m 高海滩被抬出/埋进海面）。
  Viewer 每帧用 `AnchorFor` 算 double 锚点（块 (U0,V0) 角点方向×裸半径，只取决于块本身，缓存命中/重建一致）传给 `WriteVertices`
  和 `RenderExtract.AddTerrainPatch(..., anchor)`；顶点流里的 `MeshVertex.Position` 是**相对该锚点的米**（毫米级），
  提取层再缩成半径比，`LocalPosition` 用 `anchor + rel` 在 double 里相加后缩。`anchorOverride = null`（Core 测试等）仍写绝对坐标不变。
  地形 surface 贴图 R 通道是海洋掩码（occlusion，PBR 不读），B(metallic) 必须恒 0——`TerrainTextureAssets.GeneratorVersion` 当前 25。
- **近地 LOD 深度 `MaxDepth = 14`（Program.cs `terrainLodSettings`，KSP PQS 式贴近观察者细分）**：原先 9 级（8.9 km 块、559 m 顶点间距）在俯视/贴地时把双线性高度场的海岸等值线切成折线多边形（岸边全是"尖尖的锐角"）；
  14 级顶点间距约 17.5 m，海岸线/浅滩剖面由等值线直接切成细曲线（贴地 leaves≈978、verts≈35 万、prep≈9 ms、select≈19 ms；1200 m 俯视 leaves≈990、prep≈10 ms、select≈21 ms；16 级 select 30–41 ms 太慢，别超过 14）。高处的三角面数仍由 `SplitRatio = 0.35` 控制，不会全屏打满。
  海面近距深度偏向 `depthBias = clamp(tHit * 0.0008, 0.8, 1.6)`（贴地保留 ~0.8 m 浅滩、远处封顶 1.6 m 不再随视距增大，否则远处的浅水带会被整段切掉、远处海岸没泡沫），岸线贴边只剩 1 px 级的深度缓冲锯齿（无 MSAA 全屏 pass 的固有极限）。
- **默认选独显、不要取第一个 Vulkan 设备**（`VulkanRenderer` 构造）：混合显卡笔记本上 Vulkan 枚举通常是
  `#0 Intel 核显`、`#1 NVIDIA 独显`，按枚举顺序取首个会直接跑在核显上（症状：8K 贴图上传/IBL 启动
  十几秒，4×MSAA + 27 张细节贴图只有个位数帧率、严重卡顿）。现在按 `VkPhysicalDeviceType` 评分
  `DiscreteGpu > IntegratedGpu > VirtualGpu`，可用环境变量 `TSP_GPU=<枚举下标|名称子串>` 强制覆盖；
  `Summary` 第一段是选中设备名（`[gpu]` 日志可确认）。性能验收以 §1 的目标机/帧率预算为准，不把某台机器的一次帧率当常量。
- 8K 星球皮肤（3 张 RGBA8 + mip 链）约 **536 MiB 显存**，PNG 解码/CPU mip/上传是启动主要耗时；
  首次 bump 生成器版本会重生成高度/颜色/皮肤图（一次性）。
- **低画质档 `--quality low`（`TSP_QUALITY=low` 等效，默认 `high`）**给开发迭代省启动时间：
  - `TerrainTextureAssets.LoadOrCreate(..., LowMaxWidth=4096, ...)` 用独立缓存 `planet-*-4096.png` / `planet-4096.meta`
    （不入库；显存 536→134 MiB），与 8K 互不覆盖；
  - `TerrainDetailLodAssets.Build(source, LowTextureSize, LowTextureSize)` 远层 L1/L2 降到 256²；
  - 地形 `PatchResolution = 8`（patch 顶点 357→117）；`RenderQuality.Low` 关 4×MSAA（`VulkanRenderer` 构造参数）；
  - 低画质下三颗天体高度图并行加载、细节贴图读取/生成与皮肤解码重叠（高画质保持顺序加载）。
  - 着色模型、pass 顺序、细节/地形采样都不变，只是分辨率/采样数降档。改开关只动 `Program.cs` 的 `lowQuality` 分支。
    首次切 low 需生成 4K 缓存并首次编译无 MSAA 管线，启动会比热缓存慢。

### 3.10 再入加热、激波与等离子体（`docs/reentry/0001-reentry-effects-plan.md`）

- **气动（`TSP.Core.Physics.ShapeAerodynamics`）**：底部投影面积 `BaseArea` 取全船最大半径圆面积，
  **不能把每级“上大下小”的台阶环面直接相加**（tank→engine 的环面被直径相同的发动机喷管挡住，重复计入会让
  底部阻力翻倍、低空上不了超音速）。默认 `BaseDragCoefficient = 0.13`、`WaveDragScale = 0.25`
  （Newtonian 系数在有限超声速过于保守）、`FiringBaseDragReduction = 0.8`（尾焰填充底流区），
  波阻 ramp `SmoothStep(0.85→1.25, mach)`；验证口径：5 km、Ma1.2、满推力阻力 < 60 kN 推力（单测已锁）。
  **整体手感缩放 `DragScale = 0.06`（2027-01-02，用户报"空气太粘稠/自由下坠维持很低速度"）**：模型内部系数、
  马赫修正、攻角分解仍保持物理口径，只在收尾把总合力/合力矩乘 `DragScale`（≈ 等效空气密度 1/16.7、终端速度 ×4）。
  默认满载火箭海平面终端：垂直 ~473 m/s、20° ~300、45° ~153、60° ~123、横躺 90° ~111（空箱 90° ~85）；
  改之前只有 ~220 / 145 / 70 / 56 / 38。单测按物理口径除回 `DragScale` 校验系数（`AerodynamicsTests`），另有
  `ShapeAerodynamics_FreeFallTerminalSpeeds_AreNotSyrupy` 锁终端速度下限。不要单独改回 1.0。
- **物理在 Core**：`TSP.Core.Physics.ReentryThermalModel`（Sutton-Graves 驻点冷壁热流
  `1.83e-4·√(ρ/R_n)·V³`、`εσT⁴` 辐射冷却、烧蚀剂质量损失 + 吹气减阻、`11000·tanh` 解离截断的激波温度、
  等离子连续门控）。`Vessel.Thermal` 每零件温度/烧蚀剂/热流 + 整船 `ShockTemperatureK` / `PlasmaStrength`；
  在 `LocalFlight` 固定 tick（自由飞行、点火、地面）推进，OnRails 只做被动辐射冷却；`ResetThermal`
  （放置到地面 / `SetStateForTest`）会重新装满烧蚀剂并回到环境温度。零件热参数来自 cfg 的 `MODULE { name = thermal }`
  （映射到 `PartDefinition.Thermal`；`PartThermal.*` 静态预设仅作默认回落）：头锥 `tsp-nose-3m` 是默认烧蚀防热层（18 kg、1500 K 起始、12 MJ/kg）；
  其余零件按**薄壁表皮热容**（≈表面积×1–2 kJ/m²K，不是整件质量）加热，峰值时贮箱/控制舱/发动机都会到
  ~950–1200 K 的红热温区（全船红热是需求，不是过头）。
  暴露系数按攻角分解：`exposure = |cos α|·(迎风端 1 / 其余 ShieldedExposure) + |sin α|·LateralExposure`
  （横飞时贮箱/控制舱/发动机侧面迎风更热、头锥降温；表面片元再按法线·风矢量出迎风/背风光）。
  **低速加热补偿（2 km/s 特效下限）**：原始 `V³` 热流在 2 km/s 只有峰值 ~1/15，金属件几十秒都不红；
  速度经 `SmoothStep(1400→1800)` 后，**吸收热流**改用 `heatSpeed = max(V, 3600·门控)` 的等效风速
  （≥2 km/s 时等效 3.6 km/s，金属平衡 ~950–1050 K，不至于顶到 1400 K 上限），`FluxWPerM2` 仍报原始
  Sutton-Graves 冷壁热流。**等离子门控**：速度 `SmoothStep(1400→2100)`（2 km/s 时 ~0.94，减速时平滑渐隐、
1.4 km/s 归零）、马赫 2.5→5.5、驻点热流 8e3→5e4 W/m²、**大气密度 `SmoothStep(1e-5→2.5e-4 kg/m³)`
与气压 `SmoothStep(0.6→60 Pa)` 五重连续相乘**——密度/气压随高度平滑淡入（约 70 km 开始微亮、60 km 约 0.2、
55 km 约 0.6，不再在 60 多 km 突然出现），并对真空/极稀薄大气保证为零；跨声速没有凝结锥发光。
**连续摩擦回温**：不再按超声速/亚声速切换。`frictionDominance = max(plasma, fluxGate·machGate·densityGate)`
（有等离子体或高马赫/强驻点热流/稠密大气时接近 1，速度下降/热流衰减/进入真空时连续降到 0）；
环境回温速率 `coolingRate = 1.9·(1 − SmoothStep(0.10→0.80, frictionDominance))` 1/s，
每步 `T += (ambient − T)·(1 − exp(−coolingRate·dt))`——摩擦主导时回温几乎为 0（只靠辐射/烧蚀），
摩擦变弱/等离子体消失后平滑加速到 τ≈0.53 s；实测再入减速段 v1576（plasma .15）Tmax1563 K →
v1426（plasma 0）1482 K → v1300 964 K → v1157 289 K，约 4 秒内连续退热，无分段突变。
- **渲染器只认数据（2026-12-27 按 Firefly 原理重构）**：**PBR 片元不再有黑体表面热发射**（旧的
  `pc.heat` 分支与 `PlumeSpectrum.GlslBlackbody()` include 已整段删除，冒烟断言"PBR 不得再含旧黑体发射"；
  船体在日光下就是普通灰白材质，再入的可视效果全部来自下面的 Firefly 通道）。
  等离子/激波/拖尾按 **KSP Firefly 模组的原理**（参考源码在 `reference/Firefly`，GPL-3.0 只读参考不入库）：
  1. **信号（Core）**：`ReentryThermalState.EntryStrength`（Firefly `_EntryStrength`：动压/热流/速度/马赫/密度/气压
     的连续门控做目标、按 `dt·(1+2|Δ|)` 平滑追踪，渲染全部以它为主输入）、`FxState`（`_FxState`：0 低速白雾 → 1 再入
     等离子，由马赫/速度连续插值，>0.55 启用包覆层）、`AngleOfAttackDeg`（0 顺轴 → 90 横飞，大攻角增强拖尾）；
     `PlasmaStrength` 仍是瞬时门控值（测试/HUD）。
  2. **气流深度图（airstream occlusion）**：`RecordAirstreamPass` 在阴影 pass 之后、场景 pass 之前，把每个等离子实例的
     `PlasmaGroup == 实例序号+1` 真实船体网格从**正交视角**渲染到 512² R32F `_airstreamImage` 的**对应数组层**
     （`MaxPlasmas = 4` 层 2D array，descriptor binding 17 是 `sampler2DArray`；每层独立深度附件视图，渲染完各自 barrier 到
     ShaderReadOnly）。`AirstreamVertex` 用 push 常量 `AirstreamConstants`（96 字节：`model` + `originExtent` + `windReach`）
     解析求 UV/深度，不用矩阵、也不再读 frame 里的旧 airstream 字段。
     **方向必须是"前近后远"**（`vFlowDepth = 1 - depth01`，`LessOrEqual` 留下的是 s 最大的面）：Firefly 的相机摆在下游
     `center + velocity·distance` 往回看，最近面是**迎风的头锥/前缘**；写成"上游近"会把引擎端当可见面、整船的激波和等离子
     都落到船尾（2026-12-27 查实的根因，冒烟有断言锁 `vFlowDepth = 1.0 - depth01`）。效果 shader 在**原始顶点**处做 2×2 tap
     比较 `AirstreamVisibility`（Firefly 的 `Shadow()` 是 5×5；偏置固定为 2/512，按 512 贴图尺度与包络无关）。**超出正交框
     的查询点返回 0（不可见）**，不是 1；框本身由 Viewer 每帧把逐零件代理壳的顶点按真实姿态投影到风向平面/流轴动态求得
     （`PlasmaInstance.AirstreamExtent / AirstreamReach`，中心是整船 AABB 中心、含侧贴偏移），大攻角/宽体/捆绑载具不会裁轮廓。
     气流图只画真实船体网格（跳过 `PlasmaProxy`）。binding 17 的可见阶段含 **GeometryBit**（GS 的中点遮挡判别要采样它）。
  3. **不再有解析体积，也没有手搓激波壳 pass**：删除旧的相机朝向 quad 光线步进（`PlasmaVertex/PlasmaFragment`、
     `PlasmaConstants`、`PlasmaInstance.Profile[8]`）与两种弓形激波壳（`SceneObject.PlasmaShock` 已删，冒烟锁）。
     `RecordPlasmaPass`（粒子 pass 内，push 常量 `PlasmaMeshConstants` **208 字节**（13 vec4，≤212），新增
     `airstreamParams = (reach, layer, valid, reserved)`）按实例画三趟：
     - **GlowPass（mode 0）**：`_plasmaGlowPipeline`（预乘 alpha `One/OneMinusSrcAlpha`）画真实船体网格。沿法线米制外抬
       `clamp(radius*0.10+0.05, 0.08, 0.80)·(0.25+0.55·entry)`（`radius` = 含侧贴的最大离轴距离）。
       片元仍按 `heatK≥650 && fxState≥0.02` 门控，输出 `ramp * glow`（加性项在预乘通道里覆盖迎风面）。
     - **贴形鞘层（mode 5）**：`_plasmaMeshPipeline`（加性）画 `PlasmaProxy`。顶点沿代理法线外推
       `clamp(radius*0.14+0.06, 0.10, 0.85)·(0.42+0.58·局部权重)·(0.45+0.55·entry)·(0.70+0.50·fxState)`；片元 Fresnel
       `pow(1-|dot(n,V)|,1.7)` × 迎风 `smoothstep(-0.25,0.65,dot(n,wind))` × 沿流向滚动角度噪声 × 暖橙→蓝紫混色。
     - **MainPass 丝带（mode 4）**：`_plasmaStreakPipeline`（Vertex+Geometry+Fragment，max_vertices=54，binding 0 与 push
       range 都带 GeometryBit）。`dot(-n,wind) > -0.1 && vis > 0.9` 的迎风轮廓环顶点以基边 `pI/pJ` 沿 `-wind` 拉两段
       （中段 20%、尾段 `min((baseLength + n²·baseLength·5)·lengthMultiplier, maxEffectLength)`，`baseLength = entry·2800·0.0013`、
       `lengthMultiplier = 1+(boundRadius/2-1)·0.3`、`boundRadius = sqrt(halfLen²+radius²)`）；基边外抬
       `clamp(radius*0.10+0.05, 0.08, 0.75)·(0.50+0.50·平均局部权重)`；30% 顶点哈希成更蓝更长 streak；颜色
       `glow×2 → hot → blue`（`interpolation = saturate(speedTerm+fxState)`）；片元 `alpha0/alpha1` 按 `trailPosScalar` 混合、
       `col·alpha·1.5`。**旧 wrap 层（wrapLen/wrapAlpha）保持删除**，包络由 mode 5 鞘层承担。
       中点遮挡：`mix(b0,m0, mix(0.5,0.1,saturate(entrySpeed-0.5)))` 处再查同一实例层 `AirstreamVisibility`，
       `smoothstep(0.10,0.85)` 软衰减尾段（不硬切）。噪声 uv.y=`flowS·k + scroll`（flowS 向船头增大 → 纹向后漂）。
     - **代理网格**：`RenderExtract.BuildPlasmaProxyMesh` 逐零件生成 12 段截锥壳（侧壁 + 上下端盖，约 48 三角），放在零件真实
       `OffsetX/BaseOffset/OffsetZ`，零件之间不桥接；顶点色存"该零件半径 / 最大零件半径"权重。`ComputeVesselEnvelope`
       一次算整船 AABB（含 X/Z 偏移）与真实 `HullRadius = max(|offset_xz|+r)`。旧的绕主轴 24 环旋转体已删除。
     - 深度：三趟均 `GreaterOrEqual` 逆 Z、写深度关、不读 `sceneDepth`。`frame.plasmaData[20]` 仍传实例（4×5 vec4），
       `ReentryPalette` 唯一调色板（`Glow=(0.73,0.12,0.05)`、`Hot=(1.30,0.25,0.13)`、`Blue=(0.15,0.18,1.14)`）。
     - **多船**：`SetReentryPlasma(vessel, baseWorld, shipAxis, rollAxis, eye)` 每帧在 `AddVessel` 之前对每个 fleet 成员调用，
       分配 1-based `PlasmaGroup`（`VesselVisual.PlasmaGroup`，`BeginFrame` 清零）；`AddVessel` 的零件与代理都用它，
       `RecordAirstreamPass` 按 `PlasmaGroup == 实例+1` 画进对应地图层，各船独立。- **烧蚀粒子在渲染层**：`TSP.Render.ReentryParticlePool`（纯数学、冒烟可测；High 2200 / Low 800 容量）在
  风对齐局部系里模拟：沿风速度松弛到 -滑流速度（默认 `0.045·|v|`，18..170 m/s）、横向阻尼、T⁴ 辐射冷却、
  缩小淡出（寿命 0.85–2.0 s、尺寸 0.06–0.19 m）；颜色用 `PlumeSpectrum.LinearColor(T)`。
  `TSP.Viewer.RenderExtract.StepReentryParticles` 按 Core 的最大烧蚀速率在热零件（头锥）外表面撒粒子
  （**16000 粒/kg 烧蚀剂**），并设一条热表面下限：最热零件 >700→1200 K 渐入、最高 **480 粒/s**，
  该下限再乘 `SmoothStep(0.08→0.50, EntryStrength)`（Firefly 式的粒子强度门控）；单帧最多生成 96 粒；
  追加到 `Scene.Particles`（与喷口辉光共享 4096 上限）。
- **调试入口**：`--reentry`（76 km / 5.0 km/s / -8° 航迹角下坠初态，1x 默认；`--warp 2`（10x）加速，大气内
  `LocalFlight` 限 10x）每 2 s 游戏时间打一条 `[reentry]` 遥测日志并在 HUD 显示每零件温度/烧蚀剂/热流；
  `scripts\play-reentry.cmd` 双击即可按展示机位（`--distance 24 --yaw 1.9 --pitch 0.2`，给流星拖尾留画面）以 1x 进入同一初态，额外参数会透传；
  场景不锁姿态，飞行中可用姿控键自由旋转（等离子场按 `ShipAxis` 贴旋转后的船体剖面，热区跟着实际迎风面；
  尾迹以旋转后的实际尾尖为中心；零件温度由 `AirData` 相对风与当前姿态求暴露）。
  `--reentry-tilt <度>`（配合 `--no-attitude`）给初始姿态一个攻角（0/35/90/180），再入模式即使关了姿态物理，
  渲染也走真实姿态（`Program.cs` 的 `useAttitude = AttitudePhysicsEnabled || reentryMode`），否则船永远画成顺速度方向、
  攻角在画面上看不见。`--reentry-fpa <度>`（负 = 下坠；-5 浅再入 / -8 默认 / -18 陡再入）改航迹角；浅再入的等离子峰值
  来得晚、陡再入来得早，对比要各自选同一 `--shot-frame`（例：-8° 第 380 帧、-5° 第 560 帧、-18° 第 210 帧）。验证参数示例：
  `scripts\verify.cmd --reentry --no-attitude --warp 2 --distance 20 --yaw 1.9 --pitch 0.2 --size 1280x720 --shot-frame 380 --layer plasma`（整体验收改 `--layer all`；不带船/换角度加 `--cam-*`）。
- 调参固化点：低速加热下限 3600 m/s 与渐入 1400→1800（`ReentryThermalModel`）、Firefly 等离子增益
  （streak 片元 `col·alpha·1.5`、鞘层 `intensity·0.55`）与 `ReentryPalette` 线性颜色（`ShaderSources.Reentry.cs`）、
  逐零件代理段数 `RenderExtract.ProxySegments = 12` 与米制外抬/鞘层厚度公式、
  粒子撒布 16000 粒/kg + 480 粒/s 热表面下限（`RenderExtract.cs` 顶部常量）、
  `EmissionGain 26` / `CoolingConstant 3.0e-11`（`ReentryParticles.cs`）——亮度已按截图定稿，别随手调高。

### 3.11 海面水系统（`docs/water/0001-ocean-system-plan.md`）

海面不是贴图，而是渲染层的独立海面层（`RecordOceanPass`，紧跟 `RecordAtmospherePass`、先于粒子 pass）：
**近距飞行视图**画相机跟随的极坐标海面网格（160 环 × 256 段，`ShaderSources.OceanMesh.cs`，顶点做 Gerstner 位移）；
**远距 / 地图视图**（`UseMask=1`）仍用全屏解析球（`ShaderSources.Ocean.cs`，`OceanWaveSlope` 法线级波）。
参数由提取层每帧写进 `Scene.WaterSurfaces`（≤ `MaxWaterSurfaces` = 2，`WaterSurfaceCount`、
`WaterTime` 波面时间＝墙钟 `now`）。

- **海面球**：球心 = 天体中心（渲染空间），半径 = `TerrainSurface.MeanRadius`（海拔 0 的海平面，`ElevationFromRaw(raw==SeaLevel)==0`）。
  `RenderExtract.RegisterBodies` 为 `surface.HasSea` 的天体记下 `WaterBody(Radius, MaskTexture = 行星 surface 贴图槽位)`；
  `Program` 每帧按 `system.All` 调 `extract.AddWaterSurface(bodyId, bodyCentroid, eye, useMask, time)`（无海天体静默跳过）。
- **每像素流程**：视线与球解析求交（无网格、无 LOD）→ 裁边 → 波法线 → 吸收/散射 + 折射 → Fresnel 天空反射 + GGX 日光 → 气透视 → 预乘 coverage 写回工作 HDR。
  - **裁剪（当前：静态高度图，不依赖深度缓冲）**：`Scene.WaterSurface` 多带 `HeightTexture / SeaLevel / MetresPerRaw`（push 块 `terrainParams`），
    Tulth 的高度图作为第 4 张贴图 `tulth-height`（R = raw 0..1，等距圆柱，占 1 槽）。着色器用与 `TerrainSurface.ToUv` 相同的
    `u = atan2(z,x)/2π + 0.5`（**+0.5 不能省**，之前掩码少它差 180°）、`v = 0.5 − lat/π` 做**手工双线性**（`texelFetch` 4 个 texel + float 权重，
    **不能用硬件 bilinear**：8 位纹理的亚纹素权重只有 ~8 bit，raw 步进 1.5e-5 对应 15–20 m 的海岸台阶）；`raw < seaLevel` 是水，
    水深 = `(seaLevel − raw) * MetresPerRaw`（线性海底剖面，与 `TerrainAssets.ElevationFromRaw` 一致）。岸线 1 px 抗锯齿用
    `fwidth(raw)`（静态场 → 镜头怎么动都不闪）；水面覆盖率乘 `shoreCoverage`，球缘仍保留 1 px 剪影 AA。
    这是同一张高度图的静态行星空间场，**不要再退回深度缓冲比较来裁海岸**（地形栅格化深度带量化噪声，镜头一动海岸/泡沫就闪，远处浅水还会被偏置切掉）。
    **前景遮挡每个视图都要查深度**：全屏海面 pass 没有深度附件、只写颜色，任何被场景 pass 画在海面前面的实体会被海面盖住——所以海面着色器在**所有视图**都用
    `OceanSceneDistance(ndc, rawDepth)` 从 reversed-Z 深度重建场景距离（**不要用 `rawDepth > 1e-6` 这类固定阈值**：轨道上行星表面的 rawDepth 只有 ~1e-7，会被当成天空），
    近距与海面交点 `tHit` 比（网格：`sceneDist < tHit − max(4, tHit·0.01)`；解析：`max(1.5, tHit·0.003)`；容差远大于水线处深度噪声，海岸线仍全由静态高度图决定、不闪），
    远距 / 地图视图（`useMask=1`）与观察者画的不透明底球半径 `WaterSurface.OccluderRadius`（= `AddBody` 的 `body.Radius·1.002`，经 `OceanPush.CenterRadiusLo.w` 传入）比：
    `sceneDist < tOcc − max(4, occluderRadius·0.0015)` 就 `discard`（容差覆盖底球三角网格弦高与深度重建误差）。**不能只在近距测**：否则轨道飞船经过海面时会被全屏海面整片盖掉（2027-01-01 修）。
    无高度图时的后备：近距仍按深度缓冲普通深度测试 + `clamp(tHit*0.0008, 0.8, 1.6)` 偏置，远距/地图（`UseMask=1`，膨胀 1.002 底球挡深度）
    用 surface 贴图 R 通道海洋掩码（255 = 水，B 通道 metallic 必须恒 0）。
    **不要用 `gap` + `fwidth` 渐变带裁海岸**：在 23 m 海崖上 `fwidth` 被夹到 `pixelWorld*4`，会画出几十像素宽的同心莫尔环。
  - **近距网格海面（`ShaderSources.OceanMesh.cs`，`VulkanRenderer.Ocean.cs`，波谱共享在 `OceanWaveField.cs`）**：200×320 极坐标网格（`t` 对数径向
    0.75 m→地平线×1.2）。顶点 8 个 Gerstner 波（`OceanWaveField.FanAngles/WaveScales/WaveWeights/PhaseOffsets`，shader 常量由它注入）：
    主涌浪 85 m + 7 个尾波（1.000/0.743/0.531/0.409/0.286/0.217/0.149/0.111 互不成谐波，权重 0.30..0.02，扇形 0.05..1.75 rad，
    choppy 上限 1.25、高度系数 0.75，`WaveAmplitude=0.48` → 浪高 rms≈1.3 m、峰≈±3.5 m）。去重复四件套：① 波长互不成整数比；
    ② 双尺度平滑 warp：**4 个不可公度平面波的 `OceanNoiseTheta`**（`OceanWaveField.NoiseKX/NoiseKZ/NoiseDrift` 注入 GLSL，低频 2 个 ±17 m + 高频 2 个 ±1.25 m；相位 `k·q_anchor` CPU double 算好经 push `waveNoisePhase` 传入）；③ 每波相位摆动 `bend`（同一 θ 线性组合，~190 m）+ 波群包络 `group`（θ 组合，0.55..1.40）；
    ④ 采样器解析不了的短波按 `smoothstep(3,6,lambda/sampleSpacing)` 淡出（顶点按网格间距，片元按像素足迹；`chopNoise` 33 m 同理）。
    **禁用哈希 value noise（`OceanNoise2`）做 warp/波群/泡沫扰动**：它虽是平滑插值但有格点（~40 m 格），格点边界 + 有限差分把法线打成三角马赛克、随相机网格移动，泡沫里也呈格纹摩尔纹；平面波叠加 C∞ 且无格点。
    **波的坐标系（踩过三次坑）**：必须用**行星体固连的等距圆柱度量坐标** `q = (R·lon, R·lat)`，锚点是相机正下方海点（`WaterSurface.GroundHi/Lo`
    存锚点图坐标 hi/lo，x/y 分别 = R·lon / R·lat）。绝不能用相机当前切平面的 east/north 投影绝对位置（旧版：相机动波就跟着动、
    且绝对坐标 ~2.9e6 m 在 float32 下 0.25 m 量化 → 三角网格边出现大量割裂亮线）。**相位大项 k·(dir·q_anchor) 在 CPU double 里算好**
    （`OceanWaveField.ComputeBasePhases`，经 push 的 `wavePhase0/1` 传入；噪声相位 `ComputeNoisePhases`→`waveNoisePhase`），
    shader 只算 `k·(dir·q_local)`（局部小坐标，varying 也只传 q_local）；冒烟有“固定世界点相位与相机锚点无关”回归检查；
    shader 局部偏移 `q_local = (east·offset/cosLat, north·offset)`，east 必须是**真东向** `cross(up, +Y)`（纬度增加方向为 `cross(east, up)`；
    用 `cross(Y, up)` 会东西南北全反 → 相位变成 2·base − k·q 随相机滑移）；顶点横向位移回物理米时乘 `cosLat`，片元法线差分步长 x 方向除 `cosLat`。
    噪声平面波只用 `q_local` + CPU 锚点相位（不要再把 q_anchor 加进噪声坐标，float 量化会成阶梯）。
    **波只在相机近场**（`vWaveFade = 1 − smoothstep(waveNear, waveFar, 水平距离)`，`waveNear = max(600, camHeight·1.5)`、
    `waveFar = max(1700, camHeight·4.0)`，`camHeight = |cam−center|−R`；地面视角仍 0.6–1.7 km，轨道高空按高度放大，否则可见海面全在 fade 外
    变成没有波纹的镜面 →“油一样粘稠”）；顶点位移/choppy/片元法线/白沫共用 `steep`，不要再乘第二遍 fade；
    网格仍铺到地平线，窗外是平静海面。片元法线是同一 `OceanWaveDisp` 的有限差分，像素足迹 `pixelFootprint = pixelWorld / max(cosView, 0.02)`
    同时作为短波淡出的 `sampleSpacing`（防远处法线/高光摩尔纹）；`eps = max(0.5, 0.5·pixelFootprint)`；坡度夹 1.0。
  - **岸线柔化（近距网格）**：静态高度图裁边的 `edgeCoverage`（1 px AA）之外再乘
    `smoothstep(0, max(0.22 m, 2·depthPerPixel), waterDepth)`，让水覆盖率在贴岸浅水渐变（透出湿海床，而不是一刀切 alpha）；
    岸线泡沫=**单条 ~0.5 m 水平离岸距离的软带**：`shoreDistance = waterDepth × (pixelWorld / cosView) / fwidth(waterDepth)`
    （**必须除 `cosView`**），`foam = (1 − smoothstep(0, stripWidth, shoreDistance)) × 0.5/stripWidth`，
    `stripWidth = max(0.5, shorePixel·1.5)`（远处加宽到 ~1.5 px 并按比例减淡，避免闪烁）。
    **不要再加任何噪声扰动、拍岸条纹、浪峰白沫**：平滑平面波/哈希噪声/高度阈值白沫在掠射角下都会被压成
    竖条/虚线摩尔纹（用户明确要求就留一条 0.5 m 渐变到透明的带子）。
  - **波浪（远距解析路径）**：切平面（east/north，由径向解析构造）上多倍频解析波法线（`OceanWaveSlope`）：每倍频坡度权重 `steepness·w_i`（w 几何衰减 0.62、和≈1）、
    方向按黄金角扇形散开、波数比 1.56（非谐波，避免规则网格纹）、两个余弦相位扭曲（choppy）、扩散关系 `ω=sqrt(9.81k)·speed`；
    按像素足迹 `tHit·pixelAngle/cosView` 淡掉高频（`cyclesPerPixel` 0.25→0.65）；浅水（`smoothstep(0,12 m, depth)`）波幅衰减；坡度长度夹 0.75。
  - **水体**：`waterDepth`（高度图算出的米，静态平滑），`T = exp(-σ·path)`（σ 默认 `(0.34, 0.06, 0.025)/m`：浅滩透出海床→青绿，深海只剩体散射 `DeepColor=(0.012,0.075,0.19)`×日光）；
    光学路径 `path = min(waterDepth / max(-dot(refracted, radial), 0.25), 80)`（沿折射线走，不是垂直水深；同一 path 用于透射率和折射采样目标偏移）；
    **折射**：`refract(viewDir, normal, 1/1.333)` 把交点沿折射线投到海床深度处、`viewProj` 投影得屏幕 uv，采样 `_hdrResolve`（不含大气），
    采样点重建深度不在水面之后（船体/陆地在前面）就退回不偏移采样；`absorption.w = scene.TransparentRefraction`（0 关折射）。掩码模式下没有水深，按 1500 m 深海（无折射）。
  - **反射/高光**：Fresnel Schlick F0=0.02 **不再按水深削弱**（浅水透出海床交给透射率；`mix(0.35,1,depth/8)` 会让整条近岸带像隔着玻璃看白沙，
    侧面发白）；反射天空用 `SkyAtmosphereScattering(reflectDir, …, skyUp=当地径向, altitude=0, maxDistance=-1)`，只对下探到地平线以下的
    反射射线抬到 0.014（~0.8°，原 0.08/4.6° 把所有掠射反射压到同一条亮地平带 → 像油一样平滑均匀），`ambient × 0.5`（不是 ×2）；
    太阳高光=完整 Cook-Torrance GGX（`roughness mix(0.08,0.24,slope)` 远距到 0.38、Smith G、独立 Schlick `F(vDotH)`），结果夹到
    `2.5 × max(sunLit)`（旧式 `min(D,300)·fresnel·0.25/max(nDotV,0.05)` 在掠射角可放大 1500×，把整片近地平海面烧成白）；
    `OceanEclipse`（与 PBR `PlanetEclipse` 同式的行星本影）与太阳高度压暗（夜面只剩 `ambient`）；
    浅水（`waterDepth` 0.5–14 m）压平波浪 `shoal`；
    前景遮挡测试余量：`occludeMargin = max(4.0, tHit·0.01)`（原 1.5–2 m 在浅水陆架上会误裁海面，被丢弃的像素露出海床，
    在浅滩上形成成片虚线/斜纹摩尔纹）；场景距离用 `OceanSceneDistance(fragmentNdc, rawDepth)` 重建（同样不能用 `rawDepth > 1e-6` 阈值，轨道 rawDepth ~1e-7 会被误当天空 → 海面盖住轨道飞船）；
    反射射线仰角下限 0.014 避开贴海平面积分步进不稳。
    噪声平面波的非线性组合（group/bend/泡沫）一律用**整数**相位系数，CPU wrap 到 [0,2π) 才不引入跳变。
    岸线泡沫 `smoothstep(3.0, 0.3, waterDepth) * (0.70 + 0.30·波陡) * (FoamStrength·2.2)`（`FoamStrength` 0.55，可 0 关；来自高度图的静态水深 → 不闪、远近都在）。
    不要用 8K surface 掩码做泡沫带（2.2 km/texel 太粗）。
  - **气透视**：末尾以 `SkyAtmosphereScattering(viewDir, …, skyUp=frame.skyParams.yzw, atmParams.x/y/z, maxDistance=tHit)` 给整条像素着色（与大气 pass 同口径）。
  - 相机在海面球内（水下）直接 `discard`——**水下相机/浮力/落水/水花尚未实现**（本期纯视觉；船仍与地形碰撞，会沉到海底）。
  - **海面球求交精度**：海面球心离眼睛 ~2.9e6 m，float32 的 `dot(oc,oc)-R²` 会把 8.5e12 相减、丢到 0.25 m 级——`OceanPush.CenterRadiusLo`
    传球心的双单精度低半部，着色器用 `dsTwoSum/dsTwoProd/dsMul/dsSqrt` 求 `oc/b/c/disc/tHit`（约 48 bit）。push 块 `OceanConstants` = 13 个 vec4 = **208 字节**
    （CenterRadius / CenterRadiusLo / Wave(x 波长, y 陡度, z 速度, w 时间) / WindMask(xy 风向, z useMask, w 掩码槽位) / DeepColor(rgb, w 泡沫) / Absorption(rgb, w 折射强度) /
    TerrainParams(x 海平面 raw, y 每 raw 对应水深米数, z 高度图槽位, w 有效标记) / Anchor / GroundHi(xy 波图坐标锚点 hi) / GroundLo(xy 波图坐标锚点 lo) /
    WavePhase0(波 0..3 的 CPU 基础相位) / WavePhase1(波 4..7) / WaveNoisePhase(4 个噪声平面波的锚点相位)；
    `Ocean.cs` 的解析分支只声明前 10 个 vec4 不用后三个），GLSL `OceanPush` 逐字节一致（冒烟锁 208 + `dsMul(ocX,ocX)` +
    `centerRadiusLo` + `terrainParams` + `texelFetch(...heightIndex...)` + 掩码 `.r` + 固定点相位与锚点无关）。
- **画质档**：`OceanFragment(multisampledDepth, lowQuality)`；High 6 个波浪倍频 + `SKY_VIEW_STEPS 24`，Low 3 倍频 + `SKY_VIEW_STEPS 8`
  （`SkyPrelude` 的采样步数改成 `#ifndef SKY_VIEW_STEPS #define … 24 #endif`，默认不变）。MSAA 下与大气 pass 一样读 `sampler2DMS sceneDepth`（取 4 样本 `max`）。
- 提取层当前参数：`WaveScale=85 m`、`WaveAmplitude=0.48`（总陡度，Gerstner 用；解析路径同字段）、`WaveSpeed=1`、`WindDirection=(0.82,0.57)`、`DeepColor=(0.012,0.075,0.19)`、
  `Absorption=(0.34,0.06,0.025)`、`FoamStrength=0.55`（都在 `RenderExtract.AddWaterSurface`，可调；`WaveAmplitude` 是总坡度尺度）。
- 着色器不 include PBR 前缀，行星本影 `OceanEclipse` 在 `ShaderSources.Ocean.cs` 里按 `frame.eclipseSphere` 自行实现（不要直接调 `PlanetEclipse`，它只在 PBR 头里）。

### 3.11.1 落水浮力、摇荡与水花（Core + Viewer + Render）

- **波面 CPU 查询（`src/TSP.Core/Water/OceanSurface.cs`）**：`OceanSurface.Sample(terrain, body, worldDirection, time)` 在**体固连**等距圆柱坐标里复用同一 8 波谱
  （`OceanWaveSpectrum.cs` 是 Core 与 Render 共编的 linked source，`OceanWaveField` 只做包装）→ 返回 `HasWater / SurfaceRadius / Normal / Shoal`。
  物理时钟 `Vessel.WaterTimeOffset = now - simTime`（Viewer 每帧设），让浮力与渲染的海面动画同拍；体固连系防行星自转把波形扫走。
  每 tick 只在船中心采 3 次波（以该点切平面近似垂向水线），不要每探针采样。
- **浮力物理（`Vessel.Water.cs` + `HullBuoyancy.cs`）**：按零件几何体素化出 24 个浮力探针（2 层×4 环），总体积按 `wetMass / (ρ·0.55)` 缩放
  （`TargetSubmergedFraction = 0.55`，保证任何火箭都浮在可读吃水、不沉不飞）；逐探针算浸没体积 → 浮力 + 线性/二次水阻 + 角阻尼，
  经 Bepu 现有的 `SetThrust / SetControlTorque` 通道注入（`--no-bepu` 老积分分支同样加了浮力）。`TryEnterWater` 在轨道/自由落体路径拦到水面后
  `_inWater = true`；Viewer 在 `IsInWater` 时挂 Bepu 求解器，**漂浮期间不因 `SurfaceAltitude > 2000` 释放**（只有 `!_inWater` 才释放）。
  `RaiseWaterEntry` 产生一次 `WaterEntryInfo`（Viewer `ConsumeWaterEntry` 取走）；`WaterImmersion / WaterClearance / WaterHullRadius` 给 HUD/特效。
- **视觉（不改变海面几何）**：Scene 新增 `WaterDisturbance[12]`（render space center/radius/strength/width/fill/seed），经 frames-in-flight 的
  mapped SSBO（binding 18，全部零填）给 `OceanMesh` 片元；扰动**只做颜色混合成白色泡沫**，绝不改顶点位移/法线。落水=较大的不规则白斑
  （半径 ~(1.85..2.6)·hullR + 0.3，角向 3/5/8 次谐波 + 每源随机 `seed` 成锯齿轮廓；0.45–0.8 s 快速淡出后**必须消失**，不留漂浮尾迹圈）。
  喷溅水花用现有 additive 粒子池（`RenderExtract` 多留 320 容量；`_splashParticles`），按冲击速度喷 48–200 颗（大粒子 0.34–1.06 m、
  上喷初速更高）、受重力下落淡出。**所有粒子/泡沫斑存在行星体固连系**（`BodyFixedToLocal` 用 `_frameRotation` 转回 render space），
  不能存惯性世界坐标：行星赤道 212 m/s 自转会立刻把它留在原地。**水体折射已禁用**：`OceanMesh` 不再做折射偏移/深度校验采样，
  只按直线视线做吸收衰减 + 体散射（`sceneColor` 直接按屏幕 uv 取）。
- **验证入口**：`scripts/play.cmd --splash-test --pitch 0.42 --distance 45`（或 `--shot ... --shot-frame 95`）把默认火箭放到日照面深海上方 25 m 落下。
  相机太低时海面 pass 无 depth-write、水下相机未实现，会看到海床（不是泡沫问题）。

### 3.12 体积云（`docs/clouds/0001-volumetric-cloud-plan.md`）

- **数据模型**：`CloudProfile`（Core，`src/TSP.Core/World/CloudProfile.cs`）挂在 `CelestialBody.Clouds` 上，默认 `CloudProfile.None`（无大气天体 Tunar/Tolar 不提交云卷、GPU 零开销）；Tulth 用 `CloudProfile.TulthLike()`（EarthLike、`Seed = 19`、1.2–6.5 km 单层主云、`Density = 0.0020 /m`、`Erosion = 0.55`、`AnvilBias = 0.35`、`ShapeTiling = 32 km`、`DetailTiling = 3.2 km`、`WindEast = 12 m/s`、`EvolutionSpeed = 2 m/s`、`DetailEvolutionSpeed = 5 m/s`）。Core 只定义参数，渲染器只认每帧的 `Scene.CloudVolume`。
- **天气图**：`CloudTextureAssets.LoadOrCreate("data/clouds/<id>", profile, low ? 1024 : profile.WeatherWidth)` 在方向域（单位球 3D 值噪声 fBm）生成等距圆柱 RGBA8——R coverage / G type / B topBias / A cirrus 预留；`data/clouds/*/` 入 gitignore；指纹缓存 `weather[-w].png + .meta`（含 `GeneratorVersion`、风格、seed、尺寸，任何变更自动重建；当前 `GeneratorVersion = 4`）。每颗云行星占 **1 个 2D 纹理槽**（Tulth：槽 28，全表 83/96），`TextureSampler.Equirectangular`、`srgb: false`。
- **3D 噪声**（启动一次，不上盘）：`CloudNoiseVolume`：shape 64³（R=**低频平滑值噪声 fBm**（2/3 周期）+ 圆顶 Worley billow 混合；G/B/A=billow Worley fBm）、detail 32³（R=billow），mip 链在 CPU 盒滤波到 1³。**每一级 mip 的红通道都要 `EqualiseRedMips` 做秩归一化（直方图均衡）到均匀 0..1**——shader 把 coverage 当阈值 `shape > 1−coverage`，均匀场下 coverage 就是云面积占比（~0.3 零散积云、~0.6 有洞的碎云场、~0.9 连成片的云盖）；盒滤波会把粗 mip 拉平到均值，远距/地图阈值化后整片云缩成稀疏小点（踩过）。`UploadVolume` 建 3D RGBA8 image + `_3D` view + Repeat/Linear sampler，走描述符 **binding 20（shape）/ 21（detail）**。
- **地图视图的大气/海面/云（`SkyMode.None` 也要喂天空参数）**：`Program` 每帧按"相机正在看的天体"（`inspectBody ?? (!flightView && !trackVessel ? focus : vessel.Body)`）调 `SetSkyFromAltitude / SetSkyUp / SetEclipseOccluder`，**地图视图不再跳过**；`VulkanRenderer` 的 `AtmosphereParams.z` 直接传 `clamp(SkyDensityScale)`，不再按 `Sky == Atmosphere` 门控（VAB/无大气天体/未喂的帧留 0）。`SkyAtmosphereScattering` 在 `altitude > radius·64` 时提前返回空射线（float32 下 |origin|² 的 ULP 在几百倍半径外会吃掉球壳半径²，系统地图不设防线会出噪点；64R 外 90 km 大气壳 <0.1 px 本来就看不见）。地图背景仍是纯色图表底 + 线层星空；海面/云的 `SkyAtmosphereScattering` 气透视、天空反射、本影都靠这组参数。海面全屏 pass 的前景遮挡命中分支必须 `discard`：以前遗留的 `outColor = vec4(closerThanOcc…)` 调试回显会把地图盘缘的海面画成蓝/品红/青色亮带（"海面渲染缺失/假大气光晕"）。
- **GPU 契约**：`CloudVolumes` 走 SSBO **binding 19**（`CloudVolumeGpu` = 12×vec4 = **192 B**，`volumes[4]`，`MaxCloudVolumes = 4`）；push `CloudConstants` = **16 B**（只放卷下标）；cloudMap 为 **binding 22**（半分辨率 RGBA16F `_cloudImage/_cloudView`，`Resize` 重建，`UpdateHdrSceneDescriptor` 给 main/mirror/probe 三套 set 都重写/复制 binding 22）。`CloudProfile` 的参数顺序映射：`Weather = (槽位, Coverage, Erosion, AnvilBias)`，`Albedo.w = Density`，`Ambient.w = MultiScatter`，`Tiling = (ShapeTiling, DetailTiling, ForwardScatter, BackScatter)`，`March = (0, FarAltitude, Mode, Fade)`，`Evolution = (ShapeEvolution, DetailEvolution)`。改字段只在 16 B 对齐边界加 vec4 并同步冒烟锁大小。
- **Pass 位置与半分辨率**：`DrawFrame` 顺序 `RecordOceanPass → RecordCloudPass → RecordParticlePass`（云在大气/海面之后、加性尾焰/等离子/线/透明/SSR/bloom 之前；全屏解析 pass 无深度附件，`RecordCloudPass` 在无卷时直接 `return`）。`CloudFragment(multisampledDepth, lowQuality)` 先以半分辨率（宽高各 /2、单采样、Clear + 预乘混合）逐卷叠画进 `_cloudImage`，再由 `CloudCompositeFragment`（`_cloudCompositePipeline` 复用 `oceanPipelineInfo`，MSAA 匹配、预乘混合、Load）采样 binding 22 上采样回 `_hdrColorImage`。**`CloudSceneDepth(vNdc)` 必须用 `textureSize(sceneDepth[, 0])` 从 NDC 反算全分辨率深度 texel**，不能用 `gl_FragCoord`（半分辨率下会错读画面上半部）；reversed-Z：`rawDepth <= 0` 才是天空，场景距离由 `invViewProj` 重建（`CloudSceneDistance`），MSAA 变体取 4 样本 `max`。
- **摄像机视角剔除（不是全球渲染，别改回全量）**：`RecordCloudPass` 只画相机视锥内的半分辨率屏幕像素，逐像素视线求交/步进；全球等距圆柱天气图只是启动生成并缓存的数据纹理。CPU `VulkanRenderer.Clouds.cs::CloudVolumeInView` 对云壳外接球（球心 `CenterDir·(R+altitude)`、半径 `(R+top)·1.01`）做视锥球-平面剔除，相机在球外且整卷在视锥外（背对行星/窄视角看天顶）则整卷跳过，全部不可见时连 march+composite 一起跳过（composite 跳过才不会把上一帧 `_cloudImage` 叠回去）。Shader 先算 `bRay`，`a0 >= top` 时 `discCull = bRay² − cOuterCull; if (discCull <= 0 || bRay + sqrt(discCull) <= 0) return;` 在读场景深度/天气图前丢弃未命中云壳的射线（冒烟锁 `(bRay + sqrt(discCull)) <= 0.0`）；命中射线仍走原有 `sceneDist` 不透明深度遮挡与行星背面几何遮挡。不要退回对每像素无条件读深度/天气再判球壳。
- **几何/高度口径（改云 shader 前必须对）**：`CloudVolume.CenterDir` 是**相机→地心**单位向量，`PlanetUp = −CenterDir`；`q0 = centerDir·(R+a0)` = 相机→地心；光线二次方程 `t² − 2·bRay·t + c = 0`（`bRay = d·u`、`c = (a0−h)(2R+a0+h)`），根为 `bRay ± sqrt(bRay² − c)`；高度 `num = a0(2R+a0) − 2·bRay·t + t²`，`altitude = num / (sqrt(num + R²) + R)`；采样点相对地心 = `viewDir·t − q0`，再 `CloudToBody(·, bodyRot)`（`RotY(−(bodyRotation−frameRotation))`）；天气 uv = `atan2(z,x)/(2π)+0.5, 0.5−asin(y)/π` + 风偏移；本影/气透视用相机相对渲染坐标 `pRender = viewDir·t`；夜面 `dot(bodyDir, sunDirBody)` 必须同一体固连系。
- **光照**：4 步（Low 2）太阳短步进（只用 shape，光步 `0.45·thickness / LIGHT_STEPS`——旧 0.15 只能走 ~800 m，云底样本的 beer 还有 ~0.5，整层云底和云顶一样亮，用户看到"云下面亮上面暗、像从下面打光"；0.45 让云底/厚核埋在自身阴影里 beer→~0.03，云顶仍立刻出云保持全亮）、`beer` + 三段多散射近似（`0.55·beer + 0.38·e^-0.5τ + 0.26·e^-0.22τ`，乘 `MultiScatter·1.25`）+ 轻度 powder（`mix(1, 1−e^-2ρ, 0.20)`；旧 0.65 把低密度云顶渐隐带压到 ~0.4 倍直射光，云顶发灰而致密云腹更亮）+ 双叶 HG 限幅 `0.46 + 0.45·min(HG(gF),4) + 0.25·min(HG(gB),2)`（不限幅 `g=0.75` 前向峰 ~28 倍会把正午云层洗成平白）；白天环境光用 `CloudAmbientTint = mix(ambient.rgb, white, 0.45)`（近中性白，去掉旧版灰蓝）乘 `(0.06 + 0.36·daylight)`，自遮蔽 `ao = mix(0.42, 1.0, smoothstep(0,0.70,h))·(1−0.10·density)`（云底只拿约 0.42 的天光、云顶 1.0，形成明确的"上亮下暗"；旧 0.72→1.0 太平均，底面靠环境光就接近白）；daylight=0 时只剩 0.06 的暗剪影（夜面不发光）。密度层：`raw = (shape−(1−coverH))/coverH` 后做 smoothstep 柔边 + `CloudHeightProfile = smoothstep(0,0.18,h)·smoothstep(1,0.66,h)`（顶部渐隐带更宽，从上方看云顶化进半透明薄絮而不是一堵墙），侵蚀 `Erosion·mix(0.45,1.0,h)·(1−0.68·base)`（核心按 base 缩侵蚀：云顶厚核保持整块，只有薄边被雕成絮状；以前整面均匀侵蚀把云顶打成羊毛/棉花粒）。**覆盖度整形**：`CloudEffectiveCoverage(raw) = saturate(raw)·saturate(raw)·sqrt(saturate(raw))`（≈ raw^2.5：只让较强天气系统成云，中覆盖留大片蓝天，是"云少一点"的旋钮）。**天气纹理 lod 统一走 `CloudWeatherLod(t, graze, cosLat, pixelAngle, weatherTexel)`**：`clamp(log2(max(t·pixelAngle,1) / (weatherTexel · max(graze,0.05) · max(cosLat,0.25))) + 1, 0, 10)`——同时含边缘 1/graze 前缩、等距圆柱 cos(lat) 经度压缩与各向异性 +1 级保守偏置；`pixelAngle` 必须是**半分辨率**云像素角（`4·tanHalfFov·postParams.z/(1+tan²)`，是"4"不是"2"）。`CloudEclipse` 自行按 `frame.eclipseSphere` 实现（同海面，不调 PBR 的 `PlanetEclipse`）；`SkyAtmosphereScattering(... maxDistance = tEntry / tHit)` 补气透视。
- **轨道 ↔ 大气无缝过渡（交叉溶解，不是模式开关）**：`CloudVolume.Fade` 是解析权重（`fade`），体积步进权重是 `1 − fade`；shader 两支各自返回预乘 `(rgb, a)` 并按权重相加（`accumulated = fade>0.001 ? CloudAnalytic(..., fade) : 0; if (fade<0.999) accumulated += CloudVolumetric(..., 1−fade)`），过渡带里**同时**渲染两种表示。`RenderExtract.AddCloudVolume`：`fade = clamp((altitude − 0.55·farAlt)/(0.80·farAlt), 0, 1)`（`farAlt = max(160 km, (low?16:30)·thickness)`，Tulth 高空带 ≈87–215 km，整条带在 86 km 大气顶之上；76 km 再入起点及以下都是纯体积步进，解析支只从轨道/地图接管；旧值 `farAlt = max(50 km, (low?8:12)·thickness)` 的 35–86 km 带会让 76 km 再入起始视角被模糊的解析云盖主导）；地图视图 `fade = 1` 只走解析，大气内 `fade = 0` 只走步进）。**不要退回旧写法**：旧版按 `Mode` 二选一早退、且把体积 alpha 乘 `(1−fade)` 却不画解析支，导致 54–64 km 云先淡出再跳回（从太空进入大气的突变）。`Mode` 字段现在只是提示值，shader 不再用它分支。
- **远距/地图解析支（`CloudAnalytic`）**：中云高球面求交 + 天气图覆盖（`CloudEffectiveCoverage`）+ 前景遮挡（**必须用射线与遮挡球面的交点距离 `tOcc` 与 `sceneDist` 比**：`occAlt = OccluderRadius − R`、`cOcc = (a0−occAlt)(2R+a0+occAlt)`、`tOcc = bRay − sqrt(bRay² − cOcc)`，命中时 `occluderLimit = tOcc`，未命中（射线从球旁掠过）退回 `tHit`；近似值 `occluderLimit = occluderRadius` 是**错的**——把"相机到场景的距离"和"行星半径"比大小，会在轨道/远距视角把行星盘中央切出一个无云圆洞；`OccluderRadius` = 底球膨胀半径 `_bodyMeshes[id].Scale`）。**软云盖（不用密度阈值、不采样 3D 噪声体）**：`shape = CloudDeckNoise(hitNormal, evolve, footprint, R)`（shader 内解析值噪声 4 个球面低频倍频（单元 = R/f，f=9/21/46/98），按 `cell/footprint` 淡出即将混叠的倍频；`evolve` 由 `evolution` 相位做周期三角偏移驱动形状演化）；`deckCoverage = coverage · mix(0.42, 1.45, shape)`；`alpha = min(smoothstep(0.18, 0.88, deckCoverage) · smoothstep(0.03, 0.30, graze) · weight, 0.92)`——天气图给大尺度云系、解析噪声给蓬松边缘与内部厚薄、宽 smoothstep + 0.92 上限让云盖轻薄半透明；**解析支绝不能采样 `cloudShapeNoise` 3D 纹理**（轨道足迹下 32 km tile 的 mip 只剩 4–8 voxel，近 Nyquist 采样会在半透明边界出菱形点阵/横条——冒烟已禁），也不要写成密度阈值（会碎成 16 km 小点）。阴影/环境光照沿用 `0.35+0.60·max(sunDot,0)` 那套（与体积支同色语义），气透视照旧加 `airIn`。**边缘（limb）条纹防护**：`graze = |dot(hitNormal, viewDirBody)|`，天气纹理 lod 用 `CloudWeatherLod`（含 1/graze、cos(lat)、+1 偏置、半分辨率 pixelAngle），否则地图视图盘缘出竖向条纹。
- **时间演化（体固连 + 自动变化）**：`RenderExtract.AddCloudVolume` 用 `now = Glfw.Time`（double）算好全部相位再 `Fract01` 取模（整数 tile/u 周期，wrap 无跳）：风漂移 `WeatherOffset = fract(−WindEast·now/(2πR))`、`ShapeOffset = fract(wind·now/ShapeTiling)`、`DetailOffset = fract(wind·now/DetailTiling)`；形状演化 `ShapeEvolution = fract(EvolutionSpeed·now/ShapeTiling)`、`DetailEvolution = fract(DetailEvolutionSpeed·now/DetailTiling)`，shader 里 `uvw += bodyDir·vol.evolution.x/y`（沿当地径向滚动，零额外采样；默认 shape 周期 ~4.4 h、detail ~10.7 min）。无风时云随行星体固连不动，形状仍变；不要传裸时间给 shader 乘速度。`CloudProfile.EvolutionEnabled = false` 只冻结形状演化。
- **两档画质（High / `--quality low`）**：High：`CLOUD_MAX_STEPS 72 / LIGHT 4 / GATE 0.02 / DETAIL 1 / ANTI_TILE 1 / SKY_VIEW_STEPS 8`；Low：`48 / LIGHT 2 / GATE 0.06 / DETAIL 0 / ANTI_TILE 0 / SKY_VIEW_STEPS 4`，天气图宽 1024（`weather-1024.png`）、`FarAltitude` 系数 8、无 MSAA。两档都用**平滑覆盖度驱动的自适应步长**（不是密度驱动）：`dt` 起点 `CLOUD_STEP_START`（High 20 m / Low 35 m），`cloudiness = inShell ? smoothstep(CLOUD_GATE, CLOUD_GATE + 0.25, coverage) : 0.0`，`dt = min(dt * mix(CLOUD_GROW_CLEAR, CLOUD_GROW_CLOUD, cloudiness) + (1-cloudiness)*30, CLOUD_STEP_CLEAR_MAX)`（High 晴空 1.35/6 km、云内 1.08；Low 1.55/12 km、云内 1.12）；两段按射线顺序共享 `int stepsLeft = CLOUD_MAX_STEPS;`，每段从 `max(CLOUD_STEP_START, (s0+1)·pixelAngle·2)` 起步。
- **体积步进范围（不要改回固定步长上限/最远距离截断，也不要让步长读形状密度）**：地表到地平线的掠射视线在 1.2–6.5 km 薄壳里要走 80–195 km，固定世界步长或 `maxMarch`（旧版 24 km / low 12 km + `farFade`）会把天顶周围切成一个圆形云盖、地平线方向全无云且边界生硬；也不能用"远距淡出上限"（如 48 km）去换步长——那会把地平线以上 ~8° 的云整片清掉。现在 `tEnd = min(tExit, sceneDist)`（球壳几何本身有界，不做距离硬截断），区间 `[tEntry, tEnd]`（或两段的 `[s0,s1]`）上用**覆盖度驱动的自适应步进**：起步极细（20 m，保证云缘按步长选 `footprint=max(dt, ts·pixelAngle)` 的 detail mip 保持细碎絮状），云内缓慢几何增长（1.08，使云缘在 tens-of-metres 步长上积分，IG jitter 偏移远小于细节 texel），晴空快速几何增长覆盖 200 km 级弦长。**步长只准依赖平滑的天气覆盖度 `coverage`，绝不能用每步的 `density`/`transmittance` 或逐像素抖动结果驱动下一/当前步**：曾用密度平滑混入增长系数与粗步拒绝分支，逐像素抖动被反馈进步长序列，相邻像素路径分叉 → 云面/云缘出现随镜头运动的有序摩尔纹/噪点（用户反馈"边缘特别多噪点、随镜头运动、没有絮状感"）。"脱离晴空进入云天气"只用**确定性天气预探**（`allowLookahead` 仅在上一步 `cloudiness < 0.5` 时为真；`for (int look = 0; allowLookahead && look < 4 && dt > cloudStep; look++)` 在候选端点取一次天气 `coverage`，命中云天气就把 `dt = cloudStep = max(60, (s0+tLocal)·pixelAngle·2)`；进入云内后不再预探/不反复夹到 60 m，避免预算耗尽整片云消失）。每步仍用 interleaved-gradient jitter `ts = s0 + tLocal + (dt * jitter)` 打散步长格点（不抖动会显出同心壳层/横纹）；半分辨率复合用 **3×3 tent（1-2-1，半径 1 个半分辨率 texel，`float wx = tx == 0 ? 0.5 : 0.25;`）+ 每 tap 独立前景深度测试**，抹平细步抖动留下的单 texel 颗粒同时保持全分辨率前景轮廓。**为什么换掉指数展布与按段分预算（§105/§106）**：按段长比例分 `CLOUD_MAX_STEPS` 在近段 52 km + 远段 150 km 时只给近段 14 步（首步 300 m、尾步 12 km），近云欠积分而透出后方地形/云；指数展布在云底切线两侧拓扑从单段 143 km 切到双段时步长/预算突变还会出现一条横贯屏幕的云底切线伪"地平线"。当前共享预算的平滑自适应使切线两侧近场采样连续、无接缝；`CloudVolume.MaxMarchDistance` 字段保留布局但**不再使用**。
- **壳内双段求交（2027-01-02 修，用户反馈"1.2–1.3 km 高度地平线附近云突然不渲染"）**：球壳与视线可以有两个不相交的壳内段——相机在云壳内（`bottom < a0 < top`）时，近段是相机→近侧穿出云底（`t0i`），**远段是射线绕过行星弧面后从云底重新进入、直到穿出云顶的部分 `[t1i, t1o]`，地平线附近的云就在这一段**。统一求交：`a0 < bottom` 单段 `[t1i, t1o]`；`bottom ≤ a0 ≤ top` 若有内球交则 `hasA`=`[0, t0i]` + `hasB`=`[t1i, t1o]`，否则单段 `[0, t1o]`；`a0 > top` 若射线穿过内球也拆成两段。每段各过 `ClipCloudSegment`（两档相对余量裁剪到 `sceneDist`）；两段按射线顺序（近段→远段）共用同一个自适应步进与 `stepsLeft`、`transmittance`/`scattered`，每段 `tLocal` 归零、`dt` 从 `max(CLOUD_STEP_START, (s0+1)·pixelAngle·2)` 起步；`cloudDist` 取第一个密度 > 0.01 的 `ts`。**不要**按段长比例分预算（近段会被远段饿死而透出后方云/地平线）。
- **入口覆盖度门控（`if (!hasB && (a0 < bottom || a0 > top) && tEntry > 1.0)`，2027-01-02 修）**：门控只在**单段且相机位于云壳外**（地面仰视或云顶以上俯视，`tEntry` = 第一条 marched 段的起点，即该视线到达云壳边界的距离）时按 `tEntry + 1 m` 处天气决定整列提前返回。相机在云壳内时单段起点是 0（`tEntry + 1 m` 实际是相机自己：整屏每像素读脚下同一格天气，覆盖度跨阈值时整层云一起闪现/消失，远处与地平线云也会因脚下恰好"晴"被整列剔除）；双段列也不做粗门控（近端入口晴不代表远段无云）。壳内交给步进里的逐样本 coverage 判定。
- **气透视合成（`CloudAerial`，地平线不得盖住云层）**：体积/解析两支的气透视都走 `CloudAerial(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tCloud, airT)`（`tCloud = tEntry` / `tHit`）：内部调用 `SkyAtmosphereScattering` 取 `airT`/`airIn`，但**按雾霾占比封顶**——`rawHaze = 1 − lum(airT)`、`haze = min(rawHaze, CLOUD_HAZE_MAX=0.65)`，`transmittance = airT · (1−haze)/lum(airT)`（不低于约 0.35）、`airIn` 同比例缩放。体积 `vec4(((scattered*airT)*weight) + (airIn*alpha), alpha)`、解析 `vec4(((color*airT) + airIn)*alpha, alpha)`。原因：地面看地平线的掠射视线在到达云层前已穿过整段稠密低层大气，`SkyAtmosphereScattering` 返回的 `airIn` 等于整片地平线天空亮度且 `airT→0`——原样叠加会把云完全替换成地平线天空色（"云层被地平线/地平线散射挡住"）。以前用 `limbFade = smoothstep(0.02,0.14,grazeEntry)` 把掠射云 alpha 直接淡到 0，视觉上就是地平线上方一条与天空完全同色的无云带（用户反馈），**不要再加回 limbFade**。只乘 `airT` 不给 `airIn` 会让远处/地平线云变成暗褐色剪影；非掠射角 `haze == rawHaze` 时 `CloudAerial` 与原始公式逐项相同。
- **坑**：① 天气图 EarthLike 气候带只做概率偏置（赤道 ITCZ、副热带干带、中纬风暴带 + 低频经向干湿扇区），别把 band 直接加到覆盖上变成整圈 255 阴云带；② `CloudPhase` 不限幅会平白；③ `Density` 别回到 0.02（一两步就光学厚成灰板，应 0.0015–0.0025 量级，当前 0.0020）；④ 半分辨率下 `gl_FragCoord` 不能采全分辨率深度；⑤ `TulthLike.Seed = 19` 是挑过的（默认黎明与正午着陆点当地覆盖 0.6/0.78，可见碎云）；换 seed 后需重新目检 `--pitch -0.55 --distance 14` 的仰视与 `--inspect tulth --distance 5500000`；⑥ 改云 shader 后请跑 `--shot` 与 `--quality low` 两档（Low 无 MSAA 走 `textureSize(sceneDepth, 0)` 分支，曾漏掉导致 low 启动编译失败）；⑦ 透明层/反射/探针/SSR/粒子不含云（已知取舍，与大气/海面同类）；⑧ 云在**体固连渲染帧**下渲染，地图视图 `frameRotation = 0` 时 `BodyRotation = bodyRotation` 也要传对；⑨ 判前景遮挡**只准带大相对余量地比较距离**：解析支 `sceneDist < tHit − max(2000, tHit·0.02)`、体积支 entry/exit 同 `max(2000, t·0.02)`；既不比半径，也**不要解遮挡球求交 `tOcc = bRay − sqrt(bRay²−cOcc)` 再紧公差比较**——`sceneDist` 由 float32 `invViewProj` 重建（far/near≈1e7，行星距离下 km 级逐像素噪声），而 inflated body sphere（R×1.002）比云层中面高 1978 m，掠射时 `tOcc` 先于 `tHit` 且二次式抵消，布尔值在云半透明区逐体素翻转 → 云被切成 1 体素宽竖条/横杠（1080p 地图与入大气俯视必现、720p 与地面仰视看不出；用户第五轮"竖条纵列"真凶，冒烟已禁 `occluderLimit`/`tOcc` 并锁三条相对余量表达式）；⑩ 掠射视线必须覆盖整段球壳并补 `airIn`，否则地平线处出现圆形硬边/褐色块（冒烟已锁 `const float CLOUD_STEP_START = 20.0;`/`const float CLOUD_GROW_CLOUD = 1.08;`/`int stepsLeft = CLOUD_MAX_STEPS;`/`float cloudiness = inShell ? smoothstep(CLOUD_GATE, CLOUD_GATE + 0.25, coverage) : 0.0;`/`allowLookahead = cloudiness < 0.5;`/`float ts = s0 + tLocal + (dt * jitter);`/`airIn * alpha` 并禁止 `sceneDist < occluderRadius`、`farFade`、`CLOUD_MAX_MARCH`、`CLOUD_BASE_STEP`）；⑪ 解析支天气 lod 必须走 `CloudWeatherLod`（1/graze + cos(lat) + +1 偏置 + 半分辨率 `pixelAngle`），别只除 graze（地图视图边缘竖条纹的根因，第二轮只除 graze 仍残留）；过渡必须两支都画按 `fade`/`1−fade` 加权（按 `Mode` 二选一会突变）；⑫ 不要给步进加回最远距离硬上限（48 km 上限会清掉地平线以上 8° 的云）；⑬ 云发灰多半是环境光太暗/太蓝或 ao 太狠（现用白化环境色 + `0.08+1.05·daylight` + 弱 ao），别靠调高密度找回体积感（会回到灰棉团）；⑭ 云的形状噪声每级 mip 必须秩归一化（均匀 0..1），否则远距/地图视图阈值化后云变稀疏点阵/小棉团（冒烟锁各级 mip 均值 0.42–0.58、方差 ≥ 0.04）；形状场**不要用 2/3 周期值噪声当主项**（2–3 个格子/32 km tile 几乎就是 cos 之和，从高空俯视读成规则波浪纵列、平铺后是成行成列的相同云团——用户第五轮"像波浪/纵列"）。现在是周期性域扭曲（周期 2 值噪声 ±0.18/0.14/0.18 + 周期 3 梯度噪声 ±0.075 二次扭曲）上的**周期梯度（Perlin）fBm**：base period 4（3 octave，8/4/2 km）+ period 7（2 octave，4.6/2.3 km），权重 0.46/0.38，再混 0.16 的 period 4 两 octave Worley billow 保圆润；`FbmPeriodic` 每一级 octave 用不同的幺模整数剪切矩阵偏斜立方格点（主坐标 +period 经整数变换后仍是整数格点，`PeriodicGradient` 取模后严格 tile 周期），八度的格点平面不再共面；且 `CLOUD_ANTI_TILE` 第二层用**独立的真旋转矩阵** `CLOUD_NOISE_ROT_ALT`×0.61（~52 km 周期）采样**恒混 0.42**（再 ×1.4 恢复方差）破坏平铺——旧版 `vec3(-uvw.z, uvw.x, -uvw.y)` 只是轴置换，格点平面仍与世界轴对齐。⑮ 地图视图（`SkyMode.None`）必须喂天空参数（`SetSkyFromAltitude/SetSkyUp/SetEclipseOccluder`），不要在 `Program` 里用 `if (flightView)` 把大气 pass、海面反射/气透视、云气透视一起关掉；`SkyAtmosphereScattering` 的 `altitude > radius·64` 精度防线别删；⑯ 解析远距云盖必须用解析噪声 `CloudDeckNoise`，不能采样 3D 形状纹理（轨道足迹 ~8 km 下 mip 只剩 4–8 voxel，会在半透明边缘画出菱形点阵/一条条横线——用户报的"一格一格点"根因）；⑰ 体积云边缘的絮状/丝状感来自**在阈值化之前把纤维噪声加到 shape 上**（`shape += fibre·0.50·coverH`，`fibre` 由细节体素 R/G 脊线 `1−|2g−1|` + B 绒毛 fBm 组成，第二层采样 `uvwFibre` 用**各向同性**偏移 + 0.83× 缩放；加法只影响 raw∈(0,1) 的过渡带、实心核 raw=1 不受影响），再乘一层软裙 `softSkirt`；纤维采样**绝不能沿水平/切向拉伸**——曾把查找坐标沿本地水平轴拉伸 0.66（~3× 拉长），结果地面斜着往远处看时云缘被拉成一条条横向台阶/横线（用户第七轮"斜着看远处云边一条一条横纹"）；只在阈值后乘标量（密度 ±20%）肉眼几乎看不出。解析远距支边缘同理由 `CloudDeckFringe`（两档球面各向异性拉伸值噪声、按 `cell/footprint` 淡出）在 `4·a·(1−a)` 半透明带扰动 alpha。`lodDetail` 用 `footprint×1.6` 偏粗一档 mip 防麻点；⑱ **地图/远距海面整片缺失**（用户第六轮）同样是 `sceneDist` float32 `invViewProj` km 级噪声 + 紧公差导致：旧海面 shader 用 `sceneDist < tOcc(膨胀底球) − 4.4 km` 判断，底球在 30 Mm 处噪声偏置超过公差就整片 `discard`，靠近（相机坐标变小、噪声变小）又出现；现在海面在 `useMask`（远距/地图）用宽相对余量 `sceneDist < tHit − max(2000, tHit·0.02)` 直接对海面命中距离比较（只藏近景飞船），近距飞行仍用 `max(1.5, tHit·0.003)`；⑲ **云不能像自发光**（用户第七轮"太亮像在发光"）：相位函数按 ~1 归一（不是 1/4π）而太阳辐射是 3.0，直乘出来云顶亮度 3–7（全白+bloom 光晕），环境项 `0.08+1.05·daylight` 单靠天光就 0.85；现统一乘 `CLOUD_LIGHT_SCALE = 0.34`、环境改 `0.06+0.36·daylight`（云顶场景亮度 ~1.0–1.2，暗面 ~0.35 冷灰），调云亮度只动这两个系数，别回去把环境项拉满。⑳ **`play-seaside.cmd` / `play-reentry.cmd` 云"不对劲"不是脚本问题**（脚本只是 `--seaside` / `--reentry --distance 24 --yaw 1.9 --pitch 0.2` 转发给 play.cmd）：seaside 机位抬高（pitch 0.42 / distance 85）后地平线云堤落在画面上沿，暴露的是步进只抖首步的掠射横向扫描线；reentry 76 km 起点的解析/体积交叉溶解带太低（35–86 km）让模糊的解析云盖主导。两处分别由"每步 `ts = t + dt·jitter` 抖动"与"Fade 带抬到 87–215 km"修掉，别再回头改脚本或把 fade 带压回 35–86 km；改完用 `--seaside --shot` 与 `--reentry --distance 24 --yaw 1.9 --pitch 0.2 --shot` 两张图回归。㉑ **云看起来"从下面打光"（用户第九轮：从天上往下看云下面亮上面暗）**：三个量共同造成——太阳光步太短（0.15·thickness，云底 beer 仍 ~0.5，底面直射光没被云身挡住）、powder 对低密度云顶渐隐带压得太狠（0.65）、环境光自遮蔽太平（0.72→1.0，底面靠天光就接近白）。现为 `0.45·thickness` 光步 + `powder 0.20` + `ao mix(0.42, 1.0, smoothstep(0, 0.70, h))`；冒烟锁 `0.45 * thickness`、`0.20)`、`mix(0.42, 1.0, smoothstep(0.0, 0.70, h))`。云太暗/太亮仍优先调 `CLOUD_LIGHT_SCALE` 与环境系数，别把这三个改回去。㉒ **远处云总比近处亮（用户第十轮）**：`fibre` 里的脊线 `1−|2g−1|` 在 g=0.5 处折叠，box 滤波后粗 mip 的均值会往上漂——实测 detail 体素 G 通道经脊线变换后的均值：L0 0.610 / L1 0.671 / L2 0.719 / L3 0.716 / L4 0.714；固定基线 0.68 时 `fibre` 均值从 L0 的 −0.168 变成 L2 的 −0.068，远处云的 shape 凭空多 ~+0.05·coverH → 更密、更不透明、更亮。修法：基线随 lod 抬高 `strandBaseline = clamp(0.68 + 0.0675·lodDetail − 0.0065·lodDetail², 0.68, 0.79)`（近处观感不变，远处补回这 0.05；冒烟锁 `strandBaseline` 与多项式）。R 通道每级都被 `EqualiseRedMips` 拉成均匀 0..1（strandLow 均值恒 0.5）、B 通道 wispy 均值各级稳定，无需补偿。别改回固定 0.68，也别对 detail 体素做和 shape 一样的 mip 等化（会把 billow 纹路抹平）。㉓ **地平线附近的云明显比近处亮（用户第十一轮：还是没有渐变过程，只有地平线那一圈特别亮）**：不是第十轮那个 mip 偏置（那只影响俯视远云密度）。根因是**掠射射线**：地面/低空看向地平线的云，视线以接近切线的入射角穿过云层壳底，路径长达数百公里，指数展布步进第一步就是公里级；一旦那个大 dt 的采样点落在被太阳直射的云顶薄层上，`sigma*dt >> 1` 一步就把 transmittance 打到 0，整条路径的颜色 = 单个云顶亮点的颜色（+ 近地平线的气透视 `airIn` 也最亮）→ 地平线云堤成了亮白平带。解析远距支本来有 `limb = smoothstep(0.03, 0.30, graze)` 在边缘淡出，体积支没有对应项。修法：体积支在返回处乘掠射淡出 `qEntry = CloudToBody(viewDir*tEntry − q0, bodyRot); grazeEntry = |dot(normalize(qEntry), viewDirBody)|; limbFade = smoothstep(0.02, 0.14, grazeEntry); return vec4(..., alpha) * limbFade;`（premult 颜色与 alpha 同乘 = 覆盖率随掠射角平滑淡出；垂直/大俯角看近云 `limbFade=1` 不受影响）；冒烟锁 `grazeEntry`/`limbFade`/`alpha) * limbFade;`。**不要**靠删除 `airIn` 或改 `airT` 修（删了地平线云变暗褐色剪影、`airT` 单独还带 Rayleigh 发黄），也别把 `smoothstep` 下限压到 0（地平线云会恢复成亮白带）。㉔ **云分布像网格 / 偏好长在网格线上（用户第十二轮）**：根因两层——① `CloudNoiseVolume.GenerateShape` 的主场是值噪声（lattice 角点赋值、角点梯度为 0），阈值化后云块沿立方格点呈方块/方阵；② 3D 噪声体直接在体固连 x/y/z 坐标采样（格点平面与行星坐标面平行，俯视呈网格行），`CLOUD_ANTI_TILE` 的第二层 `vec3(-uvw.z, uvw.x, -uvw.y)` 只是轴置换，格点平面依旧对齐世界轴、并互相加强。修法：生成端 `PeriodicValue` fBm 换成周期梯度噪声 `PeriodicGradient`（12 方向 Perlin 梯度）+ 每级 octave 不同幺模整数剪切矩阵偏斜格点（保持严格 tile 周期）+ 二次周期 3 梯度扭曲 + 0.16 Worley billow；采样端给 `cloudShapeNoise` / `cloudDetailNoise` 的查表坐标乘固定正交旋转矩阵 `CLOUD_NOISE_ROT`（detail 用 `CLOUD_NOISE_ROT_DETAIL`）、反平铺第二层用独立旋转 `CLOUD_NOISE_ROT_ALT`，光照步进里的 `uvwLight` 必须同样乘 `CLOUD_NOISE_ROT`（否则阴影采样与密度场错位）。冒烟锁三个旋转矩阵与四处乘法、禁 `vec3(-uvw.z, uvw.x, -uvw.y)`、锁 `CloudNoiseVolume.PeriodicGradient` 存在。**不要**把旋转改回轴置换/去掉旋转（网格感会回来），也别把 R 通道的 rank 归一化去掉（面积覆盖语义靠它）。
- **测试与验证**：冒烟 `cloud pass: ...`（shader 三变体串检查、`CloudConstants` 16 B、`CloudVolumeGpu` 192 B、`Scene`/`CloudVolume` 字段、`RecordCloudPass`/`FillCloudVolumes` 存在、球壳/高度公式 CPU 对照、`CloudNoiseVolume` 尺寸/确定性/mip/**各级 mip R 通道均匀分布**统计；必须含 `CloudWeatherLod(`/`CloudEffectiveCoverage(`/`max(cosLat, 0.25)`/`4.0 * tanHalfFov * frame.postParams.z`/`weatherTexel * max(graze, 0.05)`/`CloudDeckNoise(`/`CloudDeckFringe(`/`sceneDist < tHit - max(2000.0, tHit * 0.02)`/`bool ClipCloudSegment(`/`float endMargin = a0 < 2.0e5 ? max(2.0, s1 * 0.003) : max(2000.0, s1 * 0.02);`/`if (sceneDist < s1 - endMargin)`/`segB0 = t1i;`/`const float CLOUD_STEP_START = 20.0;`/`const float CLOUD_GROW_CLOUD = 1.08;`/`int stepsLeft = CLOUD_MAX_STEPS;`/`for (int look = 0; allowLookahead && look < 4 && dt > cloudStep; look++)`/`float cloudiness = inShell ? smoothstep(CLOUD_GATE, CLOUD_GATE + 0.25, coverage) : 0.0;`/`allowLookahead = cloudiness < 0.5;`/`float ts = s0 + tLocal + (dt * jitter);`/`if (!hasB && (a0 < bottom || a0 > top) && tEntry > 1.0)`/`softSkirt`/`strandHigh`/`strandBaseline`/`0.68 + (0.0675 * lodDetail) - (0.0065 * lodDetail * lodDetail)`/`vec3 CloudAerial(`/`CLOUD_HAZE_MAX = 0.65`/`CLOUD_AIR_TRANSMITTANCE_MIN = 0.35`/`CloudAerial(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tEntry, airT)`/`CloudAerial(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tHit, airT)`/`uvwFibre`/`CLOUD_LIGHT_SCALE`/`float lightStep = (0.45 * thickness) / float(CLOUD_LIGHT_STEPS);`/`float powder = mix(1.0, 1.0 - exp(-2.0 * density), 0.20);`/`float ao = mix(0.42, 1.0, smoothstep(0.0, 0.70, h)) * (1.0 - (0.10 * density));`/`mix(shape, shapeAlt, 0.42)`，禁止 `occluderLimit`/`tOcc`/`strandAxis`/`sceneDist < occluderRadius`/`limbFade`，且 `CloudAnalytic` 体内不得出现 `cloudShapeNoise`、必须保留 `float alpha = min(feathered * limb * weight, 0.92)`）；ocean pass 冒烟锁 `useMask ? max(2000.0, tHit * 0.02) : max(1.5, tHit * 0.003)`、禁止 `tOccDs`/`discOcc`/`closerThanOcc`/`muchCloser`/`farGap`；atmosphere 冒烟锁 `altitude > radius * 64.0`；`tests/TSP.Core.Tests/CloudTextureAssetsTests.cs`（7 条）。分层验证入口：`scripts\verify.cmd --quality low --map --inspect tulth --distance 5500000 --shot-frame 50 --layer clouds,sky+clouds+atmosphere+ocean+terrain`；地面仰视加 `--pitch -0.55 --distance 14`，正午加 `--time 21600`。不再把旧截图文件当验收清单。

### 3.13 抗锯齿（SMAA 1x 后处理 + 掩码材质 alpha-to-coverage，`docs/antialiasing/0001-anti-aliasing-smaa-plan.md`）

- **默认策略**：后处理抗锯齿是 `Scene.AntiAliasing`（`AntiAliasingMode { Off = 0, Smaa1x = 1 }`，默认 `Smaa1x`）。默认 High/Low 都是**单采样场景 + SMAA 1x**；`--aa off` 启动时 High 才回到旧的 **4× MSAA** 场景（Low 仍单采样），`--aa smaa`（默认）走 SMAA。**SMAA 与 MSAA 是二选一**：SMAA 作用在合成后的单采样 LDR 上（边上只有硬 1 px 阶跃才符合它的形态学假设）；在 4× MSAA 解析后的渐变边上跑 SMAA 会把轮廓变成点状噪点（2026-01-01 实测，不要改回去）。`VulkanRenderer.SupportsSmaa`（=`_sampleCount == 1`）决定能否跑 SMAA；4× 场景下请求 `Smaa1x` 被当作 Off 处理（合成直写交换链），设置页按钮只读显示 `MSAA`。
- **帧内位置与目标**：合成 →（AA 开）`_ldrImage`（`_format`，显示空间，`ShaderReadOnlyOptimal`）→ SMAA 三步 → 交换链 `PresentSrcKHR` → UI。`_ldrImage`、`_smaaEdgesImage`（RG8）、`_smaaWeightsImage`（RGBA8）都是交换链尺寸单采样，`CreateSwapchainResources → CreateSmaaTargets` 建，`Resize`/`Dispose → DestroySmaaTargets` 释放，`UpdateSmaaDescriptors` 在 resize 后重写描述符。Off 路径不建任何额外拷贝（`RecordCompositePass(targetImage, targetView, finalLayout)` 三参，Off 传交换链 + `PresentSrcKHR`）。
- **SMAA 1x（High 预设）**：`ShaderSources.Smaa.cs` 三个片元（`SmaaEdgeFragment` 亮度边检测→RG8；`SmaaWeightFragment` edges+area+search→RGBA8 权重；`SmaaBlendFragment` LDR+权重→交换链，alpha 固定 1）。配置写死 `#define SMAA_THRESHOLD 0.1 / MAX_SEARCH_STEPS 16 / MAX_SEARCH_STEPS_DIAG 8 / CORNER_ROUNDING 25`，与 `Smaa.cs` 常量成对（冒烟锁死）。**不转色彩空间**（输入已是 gamma 编码 LDR）；分辨率不写死，`SmaaConstants`（16 B = 1/w,1/h,w,h）push constant 传 `rtMetrics`。
- **描述符契约（冒烟锁）**：`_smaaSetLayout` 5 个 `CombinedImageSampler`，**binding 0 = LDR 源色、1 = edges、2 = weights、3 = area(160×560 RG8)、4 = search(64×16 R8)**；三个着色器各自只声明自己用到的 binding（Edge: 0；Weight: 1/3/4；Blend: 0/2）。曾因 weight/blend 声明成 0/1/2 而整体错位、边缘全是黑点——改 binding 必须三处同步。查找表用 `UploadLevels([new MipLevel(bytes,w,h)], R8G8UNorm/R8UNorm, …, TextureSampler.Clamped)` 单层上传（不用 `UploadPixels(span,…)` 的 RGBA mip 链），独立于 96 个材质槽。
- **LUT 数据**：`src/TSP.Render/AntiAliasing/SmaaAreaTex.bin`（179,200 B）、`SmaaSearchTex.bin`（1,024 B），来自 `iryoku/smaa` commit `71c806a838bdd7d517df19192a20f0c61b3ca29d` 的 `Textures/AreaTex.h` / `SearchTex.h`（MIT，`reference/SMAA/LICENSE`）；`tools/SmaaTools/fetch_luts.py` 重新拉取并校验 SHA-256；csproj `EmbeddedResource` + `Smaa.cs` 读取校验长度（缺失/长度不对直接抛）。
- **掩码材质 alpha-to-coverage（MSAA 路径）**：`PbrMaskedFragment(multisampledDepth)` = `#define ALPHA_TO_COVERAGE 1` 的 PBR 变体：`alphaMode == 1` 不再 `discard`，改 `maskCoverage = clamp((alpha − alphaCutoff)/max(fwidth(alpha),1e-5) + 0.5, 0, 1)` 并把覆盖率写进输出 alpha（`outAlpha = maskCoverage`）。专用管线 `_pbrMaskedPipeline` / `_pbrMaskedNoCullPipeline`（`AlphaToCoverageEnable = true`），只在 `_sampleCount != 1`（High + `--aa off`）时创建；`RecordScenePass` 按 `variant`（bit0 双面、bit1 Mask+A2C）选择管线。**不透明材质绝不能绑这两条管线**：不透明片元的 alpha 是 SSR opt-in 掩码（`outAlpha = materialFlags & 16 ? 1 : 0`），A2C 会把 alpha=0 的像素覆盖清零。普通 `PbrFragment` 保持旧的二进制 `discard`（Low/单采样/镜面/阴影）。**注意：默认 SMAA 路径下镂空边由 SMAA 直接抗掉（`discard` 后是硬像素阶跃），A2C 只在 4× MSAA 旧路径生效；当前默认内容没有 AlphaMode.Mask 材质，A2C 是为 glTF MASK 资产与旧 MSAA 路径准备的。**
- **入口/开关**：Viewer `--aa off|smaa`（默认 `smaa`，未知值 `Log.Warn` 回落 smaa），启动值经 `RenderHost` → `VulkanRenderer` ctor（决定 `_sampleCount`）；ESC → SETTINGS 的 `Anti-aliasing` 按钮（OFF/SMAA）逐帧改 `extract.Scene.AntiAliasing` 即时生效（`SupportsSmaa == false` 时只读显示 `MSAA` + `restart with --aa smaa`）。设置页其它选项不落盘，AA 同样不落盘。`Summary` 输出 `no MSAA, SMAA 1x post AA` 或 `4x MSAA, post AA off (MSAA scene)`。飞行/地图/VAB/`--shot` 共用 `DrawFrame`，自动都走。
- **验证**：A/B 用同一场景帧分别传 `--aa smaa` 与 `--aa off`（经 `scripts\verify.cmd ... --layer all`），差异应只在边缘，UI 面板/文字不变。冒烟两条：`anti-aliasing: SMAA 1x tables, shaders, bindings and default mode are wired` 与 `alpha-to-coverage: masked MSAA variant …`。**已知**：SMAA 1x 无时间信息（亚像素几何闪烁只部分改善），无 FXAA/DLSS/FSR/SSAA；`--minimize-test --frames 240` 回归过 resize 重建路径。性能目标以 §1 的目标机为准，不再把某台旧显卡的一次实测毫秒数当硬指标。

### 3.13.1 超采样（SSAA）与云层全分辨率前景切边（2027-01-02）

- **SSAA**：`VulkanRenderer` 构造参数 `supersampleScale`（`--ssaa 1..2`，默认 **1.0（关闭）**，clamp 1..2，内部尺寸上限 8192）。`_renderExtent = round(_extent × scale)`；`_extent` 只用于交换链 / 合成输出 `_ldrImage` / SMAA / UI / `SaveLastFrame`，其余 HDR、深度、SSR、bloom、反射（`_renderExtent/2`）、云（`/2`）、极光（`×AuroraScale`）、透明、粒子、线全部用 `_renderExtent`。`FrameUniforms.PostParams.y/z` 改传 `1/_renderExtent`；`frame.cameraRight.w`/投影仍用输出 aspect。合成 pass 在输出分辨率上执行：`CompositePush` 由 4 字节扩成 4 个 float（`bloomEnabled / ssaaEnabled / 1/输出宽 / 1/输出高`，与 `vec4` push 对应）；SSAA 开时在输出像素内 4 抽头（±0.25 输出像素；2× 时精确落在 2×2 渲染像素中心）各自做 SSR/透明/曝光/ACES/sRGB 后平均，再抖动。改 pass 尺寸时先分清 `_extent` 与 `_renderExtent`。
- **云层前景切边（修「不透明物体在云前锯齿严重」）**：云 march 半分辨率目标新增第二张同尺寸 RGBA16F 距离图 `_cloudDepthImage`（R = 首个密云样本距离/16，65000=无云；MIN 混合跨云层取最近；binding 25）。`CloudAnalytic/CloudVolumetric` 增加 `out cloudDist`；云 march 遮挡裁剪走 `ClipCloudSegment`（相机海拔 `< 2e5 m` 用 `max(2.0, s*0.003)` 与海面一致，否则保留 `max(2000, s*0.02)` 相对余量；壳内双段各自裁剪到 `sceneDist`）；半分辨率深度改用 `CloudFootprintSceneDistance` 取覆盖的 2×2 全分辨率深度里**最远**的样本（不再因单个前景角把整个半分辨率 texel 剔掉）。`CloudCompositeFragment(bool multisampledDepth)` 改手动双线性上采样：逐 tap 读全分辨率深度/距离，`sceneDist < cloudDist - max(20, cloudDist*0.005)` 的 tap 丢弃，前景轮廓恢复全分辨率 1 px 精度。
- **SMAA 调参**：边检测从纯亮度改颜色差（`SMAAColorDelta` = 最大通道差），`SMAA_THRESHOLD` 0.1 → 0.05（`Smaa.Threshold` 同步；冒烟锁值已同步更新）。搜索上限仍为 16 px（Area LUT 最大距离限制，不能只改 `#define`）。
- **地形 LOD CPU 瓶颈（2027-01-02 修）**：`TerrainLod.FindLeaf`（线性扫全部叶子）被平衡与邻居签名每叶 4 条边反复调用，贴地约 1000 叶 → 每帧约 800 万次比较，实测 `Select` 13–19 ms、patch 准备 10 ms（GPU 空闲）。新增 `TerrainLeafIndex`（按 (face,depth,u,v) 哈希 + 深度下降，O(深度)），`TerrainLodState.Balance` / `TerrainPatchMesh.CoarseNeighborSignature` / `TerrainPatchCache.TryMatch` / `Store` 走索引版；`TryMatch` 命中不拷顶点；缓存命中不再重算锚点；观察者位移小于 `max(1 m, alt*0.01)` 时跳过 `Select` 复用上一帧叶子。桌面 1080p 实测 `select` 19 ms → 0 ms、`prep` 10 ms → 2 ms。

### 3.14 UI 资源与独立 Release 包（`ui-vN`）

- **定位**：界面图标/贴图等 UI 资源与零件模型一样**不进 git**，由 `data/ui/manifest.json`（入库）描述、GitHub Releases 分发；但 UI 资源有**自己独立的一条 Release 线**（tag `ui-vN`：`ui-v1`、`ui-v2`…），**不要**和 `models-vN` 混在同一个 Release，也不要覆盖旧 Release 的资产——每次打包都用新 tag。之后所有新增 UI 资源（分级图标、VAB 图标、HUD 图标……）一律照这条规则走（2027-01-01 用户定）。
- **文件分工**：
  - `tools/ui/draw_<module>_ui.py`：该模块的生成器（纯程序绘制，如 `draw_staging_ui.py` 用 Pillow 画分级图标 + 总览图；约定入口 `generate(out_dir)`，也可 `--out DIR` 单独跑）。
  - `tools/ui/pack_ui_release.py --tag ui-vN [--module staging]`：调用生成器把资源写进 `_scratch/ui_release/<tag>/<module>/`，打成 `_scratch/ui_release/<tag>/tsp-ui-<module>-<vN>.zip`（zip 内路径 = 清单 `files[].path`，固定时间戳保证字节可复现），并重写 `data/ui/manifest.json`（`schema` / `release` / `kind: "ui"` / `packages[]`：`name` / `title` / `archive` / `url` / `sha256` / `bytes` / `files[]`）。新增模块：在 `MODULES` 登记 + 放一个 `draw_<module>_ui.py`。
  - `data/ui/manifest.json`：入库清单；拉下来的产物落在 `data/ui/<module>/`（.gitignore 的 `/data/ui/*/`）。`tools/TSP.Assets` 同时支持两种清单形状：`models`（模型，条目用 `partId`/`entry`）与 `packages`（UI，条目用 `name`）。
  - `scripts/fetch-ui.cmd [verify] [fetch --force]`：按 `data/ui/manifest.json` 下载到 `data/ui/` 并逐文件校验 SHA-256（整包读入内存校验/解压，不落临时文件，避免依赖外部临时目录权限）。
- **发布流程（用户明确说「上传」/「push」时才做）**：改生成器 → `python tools/ui/pack_ui_release.py --tag ui-vN` → 建 GitHub Release `ui-vN`（target `main`）并上传 `tsp-ui-<module>-vN.zip`（`gh release create` 或 REST API：`POST /repos/{owner}/{repo}/releases` 建 Release，`POST https://uploads.github.com/repos/{owner}/{repo}/releases/{id}/assets?name=<archive>` 上传资产）→ `scripts\fetch-ui.cmd fetch --force` 从线上回拉校验通过 → 清单与脚本随提交入库。**只改资源没让上传时**：只更新本地 `data/ui/`（或 `artifacts/` 预览）与脚本，不要自行打 Release。
- **当前清单（ui-v1，2027-01-01）**：`staging` 包（`tsp-ui-staging-v1.zip`，4 个文件）：`staging/icon_engine.png`（发动机 512×512 透明圆角：左下带肋喷管是全图形唯一的喷管，右上又短又大的截锥座 + 厚法兰，中段不画圆球）、`staging/icon_decoupler_stack.png`（堆叠分离器：横向两板 + 橙点）、`staging/icon_decoupler_radial.png`（径向分离器：竖向两板 + 橙点）、`staging/staging_ui_preview.png`（总览图 1920×1080：三枚图标 + 分级栏组装示意）。调色板（扁平，无渐变/阴影）：面板底 `#11141A`、容器 `#232832`、图标底 `#303744`、外框 `#586376`、图标白 `#F0F3F8`、KSP 橙 `#F08020`。

### 3.14.1 音频资源与独立 Release 包（`audio-vN`，2027-01-02 用户定）

- **定位**：音频二进制（`data/audio/{bgm,sfx,ambience,voice}/` 下的 `.wav/.ogg/.mp3/.flac`）不进 git，由 `data/audio/manifest.json`（入库）描述、GitHub Releases 分发，走**自己的独立 Release 线** `audio-vN`（`audio-v1`、`audio-v2`…），**不要**和 `models-vN` / `ui-vN` 混在同一个 Release，也不要覆盖旧 Release 的资产——每次新包都用新 tag。`data/audio/audio.cfg` 与 `manifest.json` 两个文本文件入库。
- **打包**：`python tools/audio/pack_audio_release.py --tag audio-vN` → 收集 4 个子目录下全部受支持扩展名文件，打成 `_scratch/audio_release/<tag>/tsp-audio-<vN>.zip`（zip 内路径 = 相对 `data/audio/` 的 `bgm/...`、`sfx/...`，固定时间戳字节可复现），并重写 `data/audio/manifest.json`（`schema:1` / `release` / `kind:"audio"` / `packages[]`：`name:"audio"`、`title`、`archive`、`url`、`sha256`、`bytes`、`files[]`）。脚本不联网、不碰令牌。
- **拉取/校验**：`scripts\fetch-audio.cmd [verify] [fetch --force]` → `TSP.Assets --manifest data\audio\manifest.json`（复用既有 packages 清单解析：根目录 = `data/audio`，整包下载校验 sha256 后解压并逐文件校验）；不会动 `audio.cfg`/`manifest.json`。
- **发布流程（用户明确说「上传」/「push」时才做；用户 2027-01-02 已要求并完成 audio-v1）**：`pack_audio_release.py --tag audio-vN` → GitHub REST `POST /repos/Duodede/TurtleSpaceProgram/releases`（tag `audio-vN`、target `main`）→ `POST https://uploads.github.com/.../releases/{id}/assets?name=tsp-audio-vN.zip`（144 MB 级别上传实测约 41 s；`curl.exe` 走 schannel 出现 SSL exit 35，改用 PowerShell `Invoke-RestMethod -InFile` 成功；凭据取 `git credential fill`，勿把令牌写进文件/日志）→ `scripts\fetch-audio.cmd fetch --force` 线上回拉校验通过 → 清单/脚本随提交入库。
- **当前清单（audio-v1，2027-01-02）**：`tsp-audio-v1.zip`（143,812,004 B，sha256 `85ac92681295181f840f7b31a39f63f8e2bf079a05888ff01edec3515548ccdb`，8 个文件）：`bgm/reentry_calm.wav`、`bgm/reentry_intense.wav`、`bgm/space_orbital.wav`、`bgm/vab_build.wav`、`sfx/splash.wav`、`sfx/splash_1.wav`、`sfx/surf.wav`、`sfx/surf_1.wav`。Release: https://github.com/Duodede/TurtleSpaceProgram/releases/tag/audio-v1 。以后新增/替换音频资产 → 重新打包用新 tag（audio-v2…）。

### 3.15 极光（`docs/aurora/0001-aurora-system-plan.md`）

- **数据模型（Core）**：`AuroraProfile`（`src/TSP.Core/World/AuroraProfile.cs`）挂在 `CelestialBody.Aurora`，默认 `AuroraProfile.None`（无大气 Tunar/Tolar 不提交极光体，渲染器零开销）；Tulth 用 `AuroraProfile.TulthLike()`（`Seed = 7`、`MagneticTiltDeg = 9.5`、`MagneticLongitudeDeg = 72`、`OvalLatitude = 0.72`、`StormEquatorwardShift = 0.09`、`StormWiden = 0.45`、`FoldStrength = 0.22`、`BottomAltitude = 100 km`、`TopAltitude = 340 km`、`StormTopAltitude = 460 km`、`Brightness = 1.5`（自然强度，2027-01-01 用户验收效果后从测试期的 2.4 调回））。`AuroraGeometry`（体固连地磁基 `MagneticBasisBody` 正交归一、`MagneticLatitudeNorm`）与 `AuroraActivity`（无状态确定性风暴调度 `Evaluate(seconds, profile)`、`ArcFade(threshold, activity)`）。**`ActivityFloor = 0.15`**（必须 `< PeakMin`）：风暴包络取 `max(floor, storm(t))`，谷底只剩主弧一条淡淡的底光（第二条弧阈值 0.35，只在风暴里渐开；第三条弧阈值 0.60 只在接近峰值时出现），天空不至于全黑但自然多了——测试期是 0.45（保证一直可见），验收后已调回 0.15。当前调度 `QuietMeanSeconds = 420`（周期 672 s ≈ 11 分钟，风暴 25–45 s 峰值 + 4–12 s 上升 + 8–20 s 下降；测试期是 240）、`PeakMin/Max = 0.65/1.0`。想要更暗的间隙把 `ActivityFloor` 降到 0；想要常见风暴就调小 `QuietMeanSeconds`。
- **颜色三段**：`ColorLow = (0.18, 1.00, 0.42)` 绿 → `ColorMid = (0.32, 0.28, 0.95)` 蓝紫 → `ColorHigh = (1.00, 0.28, 0.38)` 粉红；shader `AuroraColor(vol, e, colorShift, tip)` 两段过渡 `smoothstep(0.20 + 0.10·colorShift, 0.42 + 0.14·colorShift, e)`（绿→蓝紫）与 `smoothstep(0.50 + 0.14·colorShift, 0.74 + 0.14·colorShift, e) · (0.55 + 0.45·tip)`（蓝紫→粉红）。过渡高度沿飘带随机游走（`colorShift` 来自 `AuroraCircle` 噪声），粉红只在 `tip = smoothstep(0.35, 0.80, colN)` 高的光柱上占主导——三段都可见，但不再是三条平行彩虹条纹。
- **GPU 契约（冒烟锁死）**：`Scene.AuroraVolumes` / `AuroraVolumeCount`（`MaxAuroraVolumes = 2`，= shader `volumes[2]`），`AuroraVolume` 是纯数据（CenterDir/PlanetUp/Radius/Altitude/**体固连** MagNorth/MagEast/MagForward/BodyRotation、Bottom/TopAltitude、AnimPhase/FastPhase、OvalLatitude/OvalHalfWidth/FoldStrength/Seed、Activity/Brightness/DaylightFade、ColorLow/Mid/High、Arc2Fade/Arc3Fade/WidthVariance/TopSpread/HeightVariance/BottomSoftness/RayScale/RayThreshold/RayGain/RayTaper、Layer）。SSBO **binding 23**（`AuroraVolumeGpu` 12×vec4 = **192 B**，字段顺序 CenterRadius/UpAltitude/MagNorthBottom/MagEastTop/MagFwdPhase/OvalSeed/ColorLowActivity/ColorMidBrightness/ColorHighDaylight/Arcs/Rays/Flow），push `AuroraConstants` **16 B**（`Params = (volumeIndex, 1/AuroraScale, 0, 0)`），半分辨率 `_auroraImage` 采样器在 **binding 24**（`_auroraImage/_auroraView/_auroraExtent` 随 `Resize` 重建，RGBA16F 单采样，宽高 `max(8, round(extent·scale))`）。**不占任何材质纹理槽**（程序化**梯度（Perlin）噪声** `AuroraCellHash(ivec3)` + 12 方向表 `AURORA_GRADS[12]` + `AuroraPerlin/AuroraNoise3/AuroraNoise2/AuroraCircle/AuroraCircleFbm/AuroraCurtainNoise`，`cos/sin(lon)` 球面嵌入无接缝；**不要退回值噪声 `fract(p*0.1031)`/`AuroraHash3/AuroraHash2`**——值噪声平台被阈值切出来就是矩形方块，用户反馈“太方了/太有规律”的根因），也不引 Core 类型进渲染器。`Program.cs` 的 `AuroraCellHash/AuroraGrad/AuroraPerlinCpu/AuroraNoise3Cpu/AuroraBandOffsetCpu` 是同一哈希与方向表的 CPU 移植（只用于 ground 固定机位落点，改噪声必须两边同步）。23/24 与云 19–22 一样写进 4 处：构造 frame set writes、mirror copy、probe copy、`UpdateHdrSceneDescriptor` resize 三套 set（池 `CombinedImageSampler 3*(19+MaxTextures)` + `StorageBuffer 12`）。
- **Shader 流程（`ShaderSources.Aurora.cs`）**：`AuroraFragment(multisampledDepth, lowQuality)`（全屏三角 `vNdc`，读 `sceneDepth` binding 10，MSAA 变体 `sampler2DMS` 取 4 样本 max）+ `AuroraCompositeFragment`（binding 24 `textureLod(auroraMap…)` 的 **5-tap tent**：中心 0.40 + 上下左右邻 texel 各 0.15，用来抹掉 march 步进抖动留下的单 texel 抖动；RGB 写掩码、ONE/ONE 加法、`LoadOp.Load`；MSAA 时复合管线与 `oceanPipelineInfo` 同采样数）。每像素：外球空天剔除（`a0 >= top` 时 `discCull <= 0 || bRay + sqrt(discCull) <= 0` return）→ 场景距离（reversed-Z：`rawDepth <= 0` 才是天空）→ 球壳求交（`c(h) = (a0−h)(2R+a0+h)`，相机在壳内 `a0 < bottom` 取 `t1i` 为 `tEntry`；`tExit` 钳到内球 `t0i`）→ 前景遮挡 `sceneDist < tEntry − max(2000, tEntry·0.02)`（宽相对余量；`tEnd = min(tExit, max(sceneDist, tEntry))`）→ **带状区间限制步进**：`preGate = halfWidth(1+widthVar)(1+topSpread) + 1.9·foldStrength + 0.20`，沿 `[tEntry,tEnd]` 17 点扫描 `|dot(dirBody, magNorth)|` 落在 `[sin(thetaLo), sin(thetaHi)]` 的 first..last 命中，`tMarchStart = max(tEntry, scanT0 − scanStep)`、`tMarchEnd = min(tEnd, scanT1 + scanStep)`，无命中直接 return；步进指数展布 `AURORA_STEP_SPREAD = 1.7`、`stepRatio = exp(SPREAD/N)`、`dt = min(stepScale·eStep·(ratio−1), tMarchEnd − t)`，`ts = t + dt·jitter`（interleaved gradient；**不要改回确定性中点**——阈值化发射 + 大末步会变成水平阶梯条纹；也**不要白噪声 jitter**——会变成椒盐点；交错梯度 + 5-tap tent 才平滑），稳定高度 `num = a0(2R+a0) − 2·bRay·ts + ts²; alt = num/(sqrt(num+R²)+R)`。每样本：`dirBody = AuroraToBody(normalize(viewDir·ts − q0), BodyRotation)` → 磁纬 `latAbs = |asin(dot(dirBody, magNorth))·2/π|`（南半球 `sSeed = seed + 41.7`）→ gate 跳步 → `lon = atan2(dot(dirBody, magFwd), dot(dirBody, magEast))` → **不规则性栈（全部写成梯度噪声，按 `lonW = lon + 0.55·warpSlow` 域扭曲后的经度采样）**：
  - 主弧中心 `ribbonMain = ovalLat + shiftMain + foldMain`：`shiftMain = (AuroraCircleFbm(lon, 2.2, …) − 0.5)·0.95·foldStrength`（大尺度蜿蜒）；`foldMain = (0.95·fold1 + 0.62·fold2 + 0.34·fold3)·foldStrength`（3D `AuroraNoise3(dirBody·5.2 / 12.7 / 27.0)` 三尺度折叠，High 三档 / Low 只第一档）——帘幕会弯折、打结、分叉，不再是一条均匀的圆环带。
  - 半宽 `wBase = max(halfWidth·(1+widthVar·(2·wNoise−1)), 0.006)`，`widthFluc = mix(0.55,1.45, smoothstep(0.30,0.70,wBroad))·(0.72+0.56·wNoise)`，`wMain = max(halfWidth·(1+topSpread·h01²)·(wBase/halfWidth)·widthFluc·edgeTear, fpLat·1.5)`；`edgeTear = mix(0.68, 1.14, edgeN)`（高频 `AuroraCircle(lonW, 8.5)`）让纬向边缘撕裂/毛糙；`fpLat = footprint/(1.5708·R)` 足迹下限防走样。
  - **断裂**：`clump = AuroraCircleFbm(lonW, 4.1, …)`，`gapMain = smoothstep(0.36, 0.43, clump)`，`flare = 0.55 + 1.25·smoothstep(0.25, 0.75, clump)`——飘带沿经度时亮时暗、在 `clump` 低谷断成若干独立弧段（暗缝/空洞），不再是整条闭环。
  - **arc2 / arc3 各自独立**（不是主弧的等比例平移副本）：各自有独立的 `shift2/3`（`AuroraCircleFbm(lon, 2.6 / 2.9)`）、`foldA2/3`（`AuroraNoise3(dirBody·7.3 / 8.4)`）、`off2/3`（`AuroraCircle(lonW±, 3.8 / 4.4)` ±0.16/±0.14 rad 的纬向漂移）、`width2N/3N`、`edge2/3`、`clump2/3` 与 `gap2 = smoothstep(0.40,0.48,clump2)` / `gap3 = smoothstep(0.44,0.52,clump3)`；`center2 = ovalLat − 0.050 + shift2 + foldA2·foldStrength·1.25 + off2`（`arc2Fade·0.75`，宽 `wMain·(0.48+0.62·width2N)`），`center3 = ovalLat + 0.046 + shift3 + foldA3·foldStrength·1.2 + off3`（`arc3Fade·0.60`，宽 `wMain·(0.40+0.55·width3N)`）。边核心 `AURORA_EDGE_CORE = 0.25`；`bandGate ≤ 0.001` 跳过。
  - **顶缘锯齿（picket fence）**：`ceilN = AuroraCircleFbm(lonW, 3.3)`，`ceilSpike = AuroraCircle(lonW, 11.0)`，`colN = AuroraCircle(lonW, rayScale·9.0)`（逐光柱高度）；`localTop = mix(1 − heightVar, 1, ceilN) · mix(0.86, 1.12, ceilSpike) · mix(0.70, 1.16, smoothstep(0.28, 0.72, colN))`，`e = h01/max(localTop, 0.1)`，`vEnv = smoothstep(0, bottomSoft, e)·(1 − smoothstep(1 − AURORA_TOP_SOFTNESS, 1, e))`。高柱比邻居高出一截，顶缘不再是光滑帽沿。
  - **竖光柱**：`baseFreq = rayScale·20`、`rayFreq = rayScale·34`，按每像素足迹 `fpAng = footprint/(R·max(cosLat, 0.15))` 的 `saturate((cell/fpAng − 1)·0.5)` 把 `basePat/rayPat` 淡到 0.5 均值；`AuroraCurtainNoise(lon, e, warpRay, freq, off, zScale, shear)`——**噪声沿高度要柱状**（zScale：base 0.45 / ray 0.16 / High 细节 0.35），`shear` 幅度只有 `0.08`（`e*shear` 只倾几度），`rayWarp` 幅度 0.06：早先 zScale 0.55 + shear 1.6 让光柱沿高度拧过上百个噪声格 → 采样走样成斜纹/满屏噪点；High 且 `e > 0.45` 叠 `rayFreq·2.1` 细节 `+(det−0.5)·0.46·fadeDet`（Low 关）。`pattern = mix(basePat, rayPat, smoothstep(0.08, 0.40, e))`，再 `pattern = saturate(0.5 + (pattern − 0.5)·2.3)` 拉回对比（梯度噪声分布比旧值噪声窄）。
  - **密度/颜色**：`thr = rayThreshold + rayTaper·0.16·e`、`density = saturate((pattern·bandGate·flare − thr)·rayGain)·vEnv·(1 + 0.25·e)·mix(1, 0.78, smoothstep(0.5, 1, e))`（`AURORA_HIGH_ALT_BOOST = 0.25`）；`dayFade = 1 − daylightFade·smoothstep(−0.75, 0.10, dot(dirRender, sunDir))`（宽过渡，临边不出现竖直硬切边）；`colorShift = (AuroraCircle(lonW, 5.3) − 0.5)·2`、`tip = smoothstep(0.35, 0.80, colN)`、`AuroraColor(vol, e, colorShift, tip)`；`L += col·density·dt·kShell·dayFade·actMul`，`kShell = 1.5/thickness`，`actMul = 0.45 + 0.55·activity`；`L` 和 >4 早退；High 用 `SkyAtmosphereScattering(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tEntry, airT)` 乘气透视（Low 不开）→ `outColor = vec4(L·brightness, 0)`。
  - **两档宏**：High `AURORA_MAX_STEPS 64 / AURORA_MEANDER_OCT 2 / AURORA_DETAIL 1 / AURORA_SKY_TRANSMITTANCE 1 / SKY_VIEW_STEPS 8`；Low `24 / 1 / 0 / 0 / 4`。默认 profile：`RayThreshold = 0.40`、`RayGain = 4.6`、`RayTaper = 0.45`、`BottomSoftness = 0.14`、`HeightVariance = 0.72`、`FoldStrength = 0.22`。
- **提取层与 Viewer 接线**：`RenderExtract.RegisterBodies` 给 `body.Aurora.Enabled` 的天体登记 `AuroraBody(radius, profile, 是否有云, cloudTopAltitude)`；`BeginFrame`/`EndFrame` 清空/写回 `Scene.AuroraVolumes`；`AddAuroraVolume(bodyId, worldCenter, eye, frameRotation, bodyRotation, now, flightView, double? activityOverride)` 计算：`Radius = surface.MeanRadius`、`CenterDir = 相机→地心单位`、`PlanetUp = 地心→相机单位`、`Altitude = 相机高度`、`BodyRotation = bodyRotation − frameRotation`、`MagNorth/East/Forward = AuroraGeometry.MagneticBasisBody(profile)`（体固连基，shader 把采样方向转到体固连系后点积）、`Activity = override ?? AuroraActivity.Evaluate(now, profile)`、`TopAltitude = lerp(TopAltitude, StormTopAltitude, activity 平滑)`、`OvalLatitude = OvalLatitude − StormEquatorwardShift·activity`、`OvalHalfWidth = OvalHalfWidth·(1 + StormWiden·activity)`、`Arc2Fade = ArcFade(Arc2Threshold, activity)`、`Arc3Fade = ArcFade(Arc3Threshold, activity)`、`AnimPhase = now·AnimSpeed` / `FastPhase = now·FastAnimSpeed`（double 累积成 float，不 wrap——噪声周期由相位单位连续平移，绝对相位不跳）、`Layer = HasClouds && Altitude < CloudTopAltitude ? 0 : 1`。`Program` 每帧在 `AddCloudVolume` 循环后 `if (useAurora) foreach body AddAuroraVolume(...)`。**固定机位目检**（`--aurora-view ground|orbit|limb`）：`ground` 落在夜侧一块晴空陆地（`FindAuroraGroundSpot`：用 CPU 移植的 shader 同式噪声 `AuroraBandOffsetCpu` 求该经度实际蜿蜒+折叠偏移，落点取"卵形带中心 + 偏移 − 半宽 − 26° 视线从地面到 100 km 的纬距"，使 26° 仰角视线正好从帘幕底绿穿到顶粉，天气图 coverage 低 + 东西 ±0.10 rad 偏移小者优先；落点体固连算一次，落地与机位共用）、`orbit`（1700 km、眼磁纬 0.32 看向 0.82）、`limb`（1300 km、眼磁纬 0.18 看向极向 0.92 倍地平线角）；`--aurora-view` 强制 `flightView = true`、默认 `--aurora-activity 0.85`、**不渲染火箭/尾焰/等离子也不画整套 HUD/导航球**（截图无遮挡），相机与近远平面覆盖在 inspect 之后（地面 near 0.05、轨道 `max(1, altitude·0.002)`、far `planetFar·1.5`），glide/`hasLastFrameCamera` 对固定机位关闭；`--no-aurora` 不提交任何极光体（且 `--aurora-view` 同时失效回到普通开场）。**固定机位每帧按当前 `simTime` 的体固连方向重建**（只算一次会被自转把镜头带进地下/白天）；`--aurora-view` 下极光动画相位冻结在 `AuroraViewPhaseSeconds = 40`（落点 CPU 镜像与 shader 用同一相位，同一条命令每次出同一张图；普通游玩仍用墙钟 `now`）。
- **坑**：① 相机/飞船默认在体固连渲染帧里，极光基是体固连的，shader 必须先 `AuroraToBody` 再点积（直接用渲染空间基会在自转时漂移）；② 地面目检相机必须随自转重建，并选天气图 coverage 低的陆地——否则厚云把 layer 0 遮死/白天地面开场全黑；③ 带半宽别低于 `0.018` 且地面落点要按实时摇头噪声放，否则极光带隔着半个屏幕；④ `AnimPhase` 不要 fract wrap（相位平移是整段连续，wrap 会跳变）；⑤ 前方遮挡只准用宽相对余量（同云 §3.12 坑⑨），不要解遮挡球；⑥ `a0 < bottom`（地面相机在壳内）内球根取 `t1i` 作 `tEntry`，不是 `t0i`；⑦ 极光只叠加在 `_hdrColorImage` 上、不进反射/探针/SSR/透明折射（已知取舍，与大气/云/海面同类）；⑧ 分层验证：`scripts\verify.cmd --quality low --size 1280x720 --aurora-view ground|orbit|limb --shot-frame 50 --layer aurora`（整体改 `--layer all`；A/B 加 `--no-aurora`，此时不加 `--aurora-view` 回到普通开场）；⑨ **“太有规律 / 太方 / 像平板彩虹”别回退**：根因是值噪声晶格 + 单八度小幅折叠 + 三条等比例平行弧 + 无断裂的均匀满带 + 干净顶帽；现在的做法是梯度噪声、三度折叠 + 域扭曲、arc2/arc3 各自独立的中心/宽度/断裂、`clump` 暗缝、`edgeTear` 撕边、逐光柱 `colN` 锯齿顶、颜色过渡随 `colorShift`/`tip` 游走。改外观时保持 `zScale ≤ 0.45`、`shear` 幅值 ≤ 0.08、交错梯度 jitter + 5-tap tent（改回确定性中点会出水平阶梯条纹，改回白噪声 jitter 会出椒盐点，加大 shear/zScale 会出斜纹）。
- **测试与验证**：冒烟新增 `aurora pass: analytic shell + band-restricted march, layout locked, binding 23/24 wired`（`AuroraFragment` 三变体必含串、`AuroraConstants` 16 B、`AuroraVolumeGpu` 192 B 全 float4、`Scene.AuroraVolumes/AuroraVolumeCount/MaxAuroraVolumes=2`、`AuroraVolume` 全字段、`RecordAuroraPass/FillAuroraVolumes/CreateAuroraResources/DisposeAuroraResources` 与 `_aurora*` 字段、`AuroraScale` 存在、球壳/高度公式 CPU 对照、禁旧 fold 幅度）；`tests/TSP.Core.Tests/AuroraTests.cs` 5 条（Profile/Validate/地磁基/调度有界连续且不低于 floor/峰值与 ArcFade）。分层验证用 `scripts\verify.cmd --quality low --aurora-view ground|orbit|limb --shot-frame 50 --layer aurora` 或 `--layer all`；`--no-aurora` 可做 A/B 对照；验收以当次实跑和 manifest 为准，不依赖旧截图文件。

### 3.16 音频系统（`docs/audio/0001-audio-system-plan.md`）

- **工程与依赖**：`src/TSP.Audio` 独立工程（不引 `TSP.Core` / `TSP.Render`，只引 `Ahwoo.Brutal.OpenAl` 2026.10.3（带 OpenAl.Native，win-x64 `OpenAL32.dll`，openal-soft）与 `Ahwoo.Brutal.Sdl.Mixer` 2026.10.3（带 Sdl.Mixer.Native/Sdl.Native，解码 OGG/MP3/FLAC））。`TSP.Core`/`TSP.Render` 不感知音频。测试 `tests/TSP.Audio.Smoke`（普通 Exe，退出码 0 = 全过，已进 `TSP.slnx` 与 `scripts\run-tests.cmd` 第 3 步）。
- **口径**：内部统一 48 kHz / 双声道 / float32；混音块 512 帧（10.67 ms）；输出 = 单条 OpenAL 流式源（`AL_FORMAT_STEREO_FLOAT32`，4 块环形缓冲，`SourceRelative=true`、`Position=0`、4 块预排 ≈43 ms）。设备打不开 → 记 warn 退回 `NullOutput`；`--no-audio` 不碰设备，仍用 `NullOutput` 节拍线程消费命令。`Dispose` 顺序：停线程（join 1.5 s）→ 停/删 AL 源与缓冲 → `MakeCurrent(null)` → 删 Context → 关 Device。
- **线程（零分配热路径）**：主线程只做三件事——写命令环（`AudioCommand[256]` SPSC：`PlayOneShot / StartLoop / StopLoop / MusicSetPlaylist / MusicStop / DialoguePlay`）、写 volatile 参数（`Controls[i]` 的 `Gain/Pitch/Throttle/Pressure/RelX/Y/Z`、`BedWeights[]`、五条音量+Muted、监听者 `Right`）、读统计；音频线程（`Output/AudioThread.cs`，AboveNormal）每块 `MixerCore.RenderBlock` → `IAudioOutput.Submit`。循环声部用控制 id（`AudioEngine.AcquireControl(key)`，引擎用 `"memberId:engineIndex"`）；同控制同 cue 的 `StartLoop` 幂等，`StopLoop` 解绑并淡出（默认 cue `FadeOut`）。音频线程**不写日志**、不取锁、不抛异常；线程异常 → 捕获并记一条 `[audio] audio thread stopped: …`。
- **总线与 duck**：`Master → {Music, Sfx, Ambience, Voice}`，每级 `用户音量² × 程序增益 × duck`。Duck：对话活动 → Music −6 dB / Ambience −4 dB / Sfx −2 dB（attack 80 ms / release 400 ms）；暂停菜单打开 → Music/Ambience −6 dB（attack 150 / release 300）。主输出软限幅（阈值 0.85，之上 tanh 封顶 ≤1；实测 8 路满幅叠加 peak ≤ 1.0 且 ≥ 0.9）。
- **声部池**：64 槽：0..1 = Music（交叉淡化），2..3 = Dialogue，4..63 共享 Sfx/Ambience。分配：空闲 → 否则抢"最低优先级、同优先级最旧"；**不抢** Music/Dialogue/Bed（没有可抢槽就丢本次触发）；`MaxInstances`（按 cue 计未处于 Stopping 的声部）与 `MinInterval`（`_lastPlayFrame[cue]`）在分配前检查。高优先级被低优先级抢是允许的（简化规则，见计划）。
- **声部渲染（`Mixer/MixerCore.cs`）**：来源 = `PcmClip`（double 播放头 + 线性插值，`pitch ∈ 0.25..4` 变调）或实时 `SynthState`；每样本 20 ms 一阶增益平滑（`GainSmooth = 0.00104`）+ sin 曲线淡入淡出（循环默认 `cue.FadeIn/FadeOut`，one-shot 64 帧 ≈1.3 ms 防爆音）；**one-shot 首个渲染块 `Voice.GainSnap = true`：L/R 增益直接跳到目标值（不再从 0 走 20 ms 斜坡——那是给循环淡入用的，会把 90 ms 短点击的前几 ms 起音吃掉，实测 peak 0.009 直接听不见）**，起始防爆音仍靠 64 帧 sin 淡入；淡出结束/文件播完/Hold 完成即释放。3D：`rel = worldPos − camera.Eye`（double 差在 Viewer 里做，窄化成三个 float 传进引擎），`g = 1/(1 + rolloff·(d−min)/min)`，`max` 的 80%→100% 线性收尾，`pan = clamp(dot(rel̂, listenerRight), −1, 1)` 等功率声像。立体声直通 = Music/Voice/Ambience 的文件声部；其余取 L/R 均值和再 pan（非 spatial 的 Sfx 用命令里给的等功率 pan）。
- **数据（`SoundBank.cs`）**：内置 21 条默认 cue（`engine_loop`（Gain 2.15，min 60 / max 4000 m）、`engine_ignite`（Gain 2.2，min 40 / max 3000 m，默认走程序化爆炸）、`reactor_loop`（Gain 1.1，ReactorPulse 独立 cue 保留，发动机本体也已并入空气脉动层）、`ui.click, ui.stage, decouple, decouple_blast, impact, touchdown, splash, vab.pick/snap/cancel/save/load/launch, wind, aero_wind, surf, reentry, vab`）+ 4 个床（`wind→wind`, `surf→surf`, `reentry→reentry`, `vab→vab`）；`data/audio/audio.cfg`（入库，只有注释示例 + 实际 `space`/`reentry`/`vab` 播放列表 + `splash`/`reentry_*` CUE 覆盖）用 `CUE / PLAYLIST / BED` 块覆盖；**音频二进制经 `data/audio/manifest.json` 由独立 GitHub Release `audio-v1` 分发，`scripts\fetch-audio.cmd` 拉取校验（规则见 §3.14.1）**；**`PLAYLIST { id = space … tracks = space_orbital }` 已启用，指向 `data/audio/bgm/space_orbital.wav`（AI 生成的太空氛围 BGM，纯合成器、无人声呢喃，4:47，48 kHz 立体声，本地二进制不入库）；`PLAYLIST { id = reentry, mode = adaptive, crossfade = 3.0, thresholds = 0.5, tracks = reentry_calm, reentry_intense }` + `CUE reentry_calm(volume −1)/reentry_intense(volume +4)`，指向 `data/audio/bgm/reentry_calm.wav`（慢板钢琴+大提琴+暖 pad，2:00）与 `reentry_intense.wav`（原创管弦+军鼓/大鼓+铜管齐奏+无词合唱，2:00，同为 AI 生成）；`PLAYLIST { id = vab, loop = true, crossfade = 2.0, tracks = vab_build }` 指向 `data/audio/bgm/vab_build.wav`（AI 生成的 VAB 建造 BGM：马林巴琴为主 + 钟琴/音乐盒 + 柔和电钢琴/pad，慢速轻声带童趣，2:17）；**环境/音效实拍素材（Mixkit Sound Effects Free License，2027-01-01 下载转 48 kHz WAV，二进制不入库）：海浪循环必须放 `data/audio/sfx/` 文件夹（**扫描器按文件夹强制重设 cue 的 Bus：sfx→Sfx、ambience→Ambience**，放 ambience 文件夹会被改回 10% 音量的 Ambience 总线，实测 −70 dB 听不见）→ `data/audio/sfx/surf.wav`（Mixkit 1196 "Sea waves loop" 0:48，surf cue 主变体）、`surf_1.wav`（Mixkit 1206 "Sea coast breaking waves" 2:00，变体 1）、`splash.wav`（Mixkit 1180 "Jump into the water" 经 ffmpeg 重加工：降调 0.80× + 叠加 64→38 Hz 衰减正弦重击与 92 Hz 低频冲击，时长 2.62 s，均值由 −20.6 → −14.3 dB）、`splash_1.wav`（Mixkit 1198 "Sea water splash" 同样降调 0.78× + 叠 66→36 Hz 重击，2.05 s，均值 −13.5 dB）；来源 https://mixkit.co/free-sound-effects/ocean/ 与 /splash/。**`surf` cue 已从 Ambience 挪到 Sfx 总线、Gain 1.8（原来在默认 10% 的 Ambience 总线上等于 −70 dB 根本听不见）；`splash` cue 在 audio.cfg 里 volume = +6 dB，`GameAudio.PlaySplash(impactSpeed, hullRadius)` 再按冲击速度/船体尺寸乘增益（`clamp(impactSpeed/12,0.8,2)×clamp(hullRadius/1.5,0.8,1.6)` 夹 0.9..2.4，13.6 m/s 实测 1.13），在 `ConsumeWaterEntry` 块触发（取代原来的入水上升沿）**；扫描 `data/audio/{bgm,sfx,ambience,voice}/`（`.wav/.ogg/.mp3/.flac`，二进制被 `.gitignore` 忽略），文件名去扩展名 = cue id，尾部 `_数字` = 同 cue 变体；`TSP_AUDIO_DIR` 优先，否则从程序目录/当前目录向上找 `data/audio`；目录不存在 = 0 文件仍可用程序化配方。WAV 走托管 `Decoders/WavDecoder.cs`（PCM 8/16/24/32 + float32/64、单/双声道，`Resampler.ToStereo48k` 线性重采样），其余走 `Decoders/SdlDecoder.cs`（`MIX_CreateAudioDecoder` → `MIX_DecodeAudio`（请求 F32le/2ch/48k）→ `Destroy`，首次先 `SdlMixer.Init()`）。坏文件 → 记日志 + `FailedFiles++` + 跳过。`Load` 末尾 `FinalizeIndices()` 写 `AudioCue.Index` / `PlaylistCues` / `BedCues`。
- **程序化合成（`Synth/`）**：`SynthState` 九个配方，块间滤波/相位/PRNG 状态连续，同种子逐字节确定（`StageBolt` 爆炸螺栓一次性配方走 `RenderStageBolt`；`UiClick / PartPick / PartSnap / PartCancel` 四个机械一次性配方由 `RenderClick` 共用一张参数表 `ClickSpec` 实时求值，直接吃 voice 的原始 pitch×`pitchJitter`、不走 50 ms 平滑；其余四个循环/大爆炸配方走原路径）：
  - `EngineRocket`（`engine_loop`，多次调校后当前值）：Brown→LP（≈220 Hz×pitch）隆隆 `×3.10` + Pink→BP（≈170 Hz×pitch Q0.6）**低中频轰隆主体 `×2.15`**（小喇叭可闻） + Pink→BP（≈520×pitch）轰鸣 `(0.5+0.5p)×1.50` + White→HP（≈1800×pitch）噼啪 `p²·0.28`（火花概率 0.0032、衰减 0.992） + 周期性音爆/激波 pop（概率 0.00016、78→123 Hz、衰减 0.988、`×1.40`） + **空心空气柱脉动层（“拍塑料管子”，2.6 Hz×pitch：165 Hz 下坠正弦 50 ms 包络 + BP300 Q2.8 共振环，`×1.35` / `×2.00`）** + **双三角波底噪（88 Hz×pitch `×0.55` + 137 Hz×pitch `×0.35`，稳态三角载波）**——三角波是“底噪地板”，随机噪声低谷不会再让发动机听起来断断续续；`pressure` 控制轰鸣与噼啪，并乘总气压包络 **`airScale = 0.02 + 0.98·p^0.65`**（海平面 1，真空只剩约 2% 的固体传声小哼声）；`throttle` 线性定幅（上升 90 ms；**`throttle ≤ 0` 时 20 ms 去 click 斜坡后严格静音**）；驱动 `level = th·0.48·airScale`（压在 tanh 饱和区以下，油门仍能听出强弱；响度靠 cue Gain 2.15 与主限幅），`tanh(mix·level·mod·1.15)·0.95`。cue 空间参数 `MinDistance 60 / MaxDistance 4000 / Rolloff 0.6`（旧 15 m/0.8 在默认 85 m 相机下只有 0.21 增益——叠加默认用户音量后只剩高频噼啪，是“只听得到噼啪”的主因）；
  - `IgnitionBoom`（`engine_ignite`，**一次性** 1.5 s）：55→205 Hz 快速下扫正弦 thump（衰减 0.30 s）+ Pink→BP190 中频冲拳（衰减 0.16 s，`×1.65`）+ Pink→LP1800 爆炸主体（衰减 0.32 s）+ White→HP300 噼啪（衰减 0.06 s），`tanh×1.35`；`SynthState.Finished` 到时长后由 `MixerCore.RenderVoice` 释放声部（一次性 synth 声部自动结束）；cue `MinDistance 40 / Rolloff 0.6 / Gain 2.2`（85 m 默认机位仍清晰可闻）；
  - `ReactorPulse`（`reactor_loop`）：2.1 Hz×pitch 节奏的“空心空气柱”脉冲——95 Hz 下坠正弦 thump（`_pulseEnv` 衰减 τ≈60 ms）+ Pink→BP260 Q3.2 共振环 + White→BP900 持续气流底噪 0.10 + 50 Hz 电流哼声 0.05，`throttle` 定幅（0 严格静音）——听感像“拍塑料管子 / 空气震动”；
  - `FilteredNoise`（`wind`/`reentry`/`aero_wind`）：白/粉/棕噪声经 LP/BP/HP，截止 `BaseCutoff×(0.72+0.28·pressure)×pitch`（只随密度略微变暗：高空稀薄空气仍要有风声，不能闷成隆隆），`level = throttle × 2.8`（窄带带通噪声本身很轻，生成器内归一，cue Gain 不必写成天文数字）。`wind` 床与 `aero_wind` **在 Sfx 总线上**（用户要求“风声要比环境音大”：环境床留在默认 10% 的 Ambience 总线，风声走 Sfx 不受它影响）：`wind` = **Pink→BP320 Q0.6、Gain 0.9**（cue 保留但默认不再被驱动：地面持续环境音已停）；`aero_wind` = **Pink→BP320 Q0.6、Gain 1.25**（与 wind 同一音色，速度为主、密度只微调）；`reentry` 仍在 Ambience，Gain 0.8。`BakedSynthLoop.Bake` 把配方烘成无缝循环（多算一段尾等功率叠回头部）——`audio.cfg` 写 `synthBaked = true` 即变普通循环片段。**来源规则**：`source = auto`（默认）= 有文件用文件（变体随机）、否则用 `synth` 配方、都没有则静音 + 该 cue 首次 warn `[audio] cue '…' has no audio file and no synth recipe (silent)`；`file` / `synth` 强制其一。**配了配方的 cue**：`engine_loop`（engine_rocket）、`engine_ignite`（ignition_boom）、`reactor_loop`（reactor_pulse）、`wind`/`reentry`/`aero_wind`（filtered_noise）、**`ui.click`（ui_click）、`ui.stage`（stage_bolt）、`vab.pick`（part_pick）、`vab.snap`（part_snap）、`vab.cancel`（part_cancel）**；其它一次性音效（`decouple/decouple_blast/impact/touchdown/splash/vab.save/vab.load/vab.launch`）没有程序化兜底、等素材。`StopLoop` 与 `StartLoop` 的换绑都经 `UnbindControl`：把控制槽当前 Gain/Pitch/Throttle/Pressure/RelXYZ **烘进声部**再解绑，淡出声部按最后值渲染（否则会掉回声部默认值——引擎在油门 0 停声时曾因此在淡出 0.3 s 内跳回满油门声）。
  - **`StageBolt`（`ui.stage`，0.36 s，一次性；用户 2027-01-02 明确要求分级声 = 爆炸螺栓“小小一声爆炸”，不是开关声）**：起爆管“啪”= White→HP1500×p Q0.7 噪声 τ4 ms ×0.9 + 燃气压力 thump = 165→46 Hz 下扫正弦（解析相位，τ65 ms）×0.95 + Pink→BP220×p Q0.7 装药冲拳 τ35 ms ×2.0 + Pink→LP900×p Q0.65 爆炸主体 τ55 ms ×1.6 + 30 ms 后螺栓头/挡圈的微弱金属余音（2350 Hz×p ×0.55 + 3480 Hz×p ×0.30，τ12 ms ×0.14）；`tanh(y·1.15)·0.95`；cue Gain 0.75、`PitchJitter 0.03` —— 默认音量 peak ≈0.19、前 60 ms RMS ≈0.10、180 Hz 以下低频能量占比 ≈0.84（明显是低频“砰”而不是高频点击；但峰值仍只有发动机/点火爆炸的约 1/5，保持“小声”）。
  - **机械一次性配方（`RenderClick`，用户要求“小声、写实”的按钮/VAB 点按音，2027-01-02）**：模态合成 = 低频 body thock（下扫正弦，解析相位）+ 3 个非谐阻尼模态（外壳/卡扣）+ 短带通白噪瞬态；`ClickSpec(EchoDelay, EchoGain)` 叠第二次更轻的接触（卡扣落位）。全部按 `t = elapsed` 直接求值、结束置 `Finished` 释放声部，`tanh×1.1×0.95`。四张表（时长 / body Start→End、衰减、幅值 / 模态 (f, τ, a) / 噪声 BP f、Q、τ、幅 / echo）：
    - `UiClick`（`ui.click`，0.09 s）：250→150 Hz τ16 ms a0.30 + (2000, 5 ms, .30)(3200, 3.5 ms, .14)(760, 11 ms, .16) + BP2400 Q1.1 τ4 ms a0.40；cue Gain 0.55、`PitchJitter 0.04`（Gain 0.30 时默认音量 peak 仅 0.05，听不见——**这套 cue 的 Gain 是按“默认 0.8×0.8 下 peak ≈ 0.08–0.19”实测调的，别按别的 cue 的 0.8 量级调**）。
    - `PartPick`（`vab.pick`，0.09 s，拿起部件）：300→190 Hz τ20 ms a0.32 + (830, 12 ms, .28)(1680, 7 ms, .17)(2650, 4 ms, .07) + BP2100 Q1.2 τ5 ms a0.32；cue Gain 0.55。
    - `PartSnap`（`vab.snap`，0.17 s，吸附放置）：200→85 Hz τ42 ms a0.56 + (430, 28 ms, .27)(980, 17 ms, .19)(1950, 9 ms, .11) + BP1300 Q0.9 τ12 ms a0.32 + echo 28 ms ×0.30；cue Gain 0.70（peak ≈ 0.15）。
    - `PartCancel`（`vab.cancel`，0.11 s，取消/丢进删除区）：165→80 Hz τ30 ms a0.48 + (305, 20 ms, .18)(610, 12 ms, .07) + BP700 Q0.7 τ10 ms a0.16；cue Gain 0.50（peak ≈ 0.08）。
- **四层机**：`MusicPlayer`：`MusicSetPlaylist(index, fade)`——旧声部淡出（槽 0..1 交替），新曲淡入，同播放列表在播则 no-op；曲终自动下一首，列表尾 `loop=true` 回绕，单曲列表直接循环整段；**自适应播放列表**（`PLAYLIST { mode = adaptive; thresholds = …; tracks = 平静档, 激烈档 }` → `Playlist.Adaptive / Thresholds`，曲目按强度从平静到激烈排序）：`AudioEngine.SetMusicIntensity(0..1)` 写 volatile 目标值，混音线程按 0.9 s 一阶平滑成 `_musicIntensityCur`，越过档位阈值（±0.04 迟滞防抖）→ `StartAdaptiveTrack` 在另一条音乐槽启动该档整段自循环（`v.Loop = true`）并按 `playlist.Crossfade` 淡出旧档（3 s）；`UpdateMusic(frames)` 驱动，当前档声部意外结束则原位重起。**播完再切**：`AudioEngine.MusicSetPlaylistAfterTrack(playlistIndex, fade)`（`CmdType.MusicSetPlaylistAfterTrack = 7`）把当前音乐声部 `Loop=false` 并记 `_musicQueuedPlaylist/_musicQueuedFade`，让当前曲放完这一遍（不循环）后再启动排队列表；排队期间 `UpdateMusic` 直接 return（不推进/不重起）；被 `MusicStop` 或显式 `MusicSetPlaylist` 取消（对同一自适应列表再 Set 会把声部 `Loop` 恢复 true）。**BGM 目前整段解码成 PcmClip（非流式）**。`AmbienceRack`：`SetAmbienceWeight(bed, 0..1)`（`BedWeights[]`），权重 0.15 s 平滑、声部 gain = `cue.Gain × 权重`，权重→0 且 <0.001 后按 `cue.FadeOut` 淡出释放，再次抬起时新建声部；synth 床把权重当 `pressure`（渐隐变暗）。`DialoguePlayer`：`PlayDialogue(cue, priority, interrupt)`，活动行 + 8 条队列、同 cue 去重、仅 `interrupt && priority > 当前` 打断（旧行 80 ms 淡出，新行用另一个 Dialogue 槽）；播完自动取队首；`DialogueActive / CurrentCue / StartFrame` 为 volatile 发布（预留给 HUD 字幕，UI 未画）。`Music/Dialogue` 各自独占保留槽，绝不与 Sfx 互抢。
- **Viewer 接线（`src/TSP.Viewer/Audio/GameAudio.cs`、`AudioSettingsStore.cs`，全局命名空间）**：`Program.cs` 在 `RenderHost` 之后 `using var gameAudio = new GameAudio(args, Log.Info); Program.UiClickHook = gameAudio.PlayUiClick;`。主循环 fleet 循环里 `gameAudio.UpdateMemberEngines(member.Id, memberVessel, member.Assembly, memberBase, memberVessel.Attitude.Orientation, camera.Eye, memberAltitude, memberAtm)`：逐台 `vessel.IsEngineActive(partIndex) && EffectiveThrottle > 1e-4` 的发动机 → `StartLoop(engine_loop)`（首次点火边沿同帧 `PlayOneShot(engine_ignite)`），每帧 `SetControl(gain 1, pitch 1, throttle = EffectiveThrottle, pressure = clamp(SkyModel.PressureAtAltitude(altitude) × atmosphereDensityScale))` + `SetControlPosition(rel)`（喷口 = `baseWorld + orientation.Rotate(engine.NozzlePosition)`）；**节流阀 ≤ 1e-4 或发动机未激活 → 该发动机必无声**：先 `SetControl(control, 1, 1, 0, pressure)` 再 `StopLoop(0.12s)`（合成器 20 ms 归零 + 短淡出）；同一方法里还驱动**气动风声** `aero_wind`（`UpdateAeroWind`）：`air = vessel.AirData`，**不再用 `air.Valid` 做门**（它在 90 km 大气顶界处变 false → 旧实现在 90 km 硬切断风声，用户报过 bug）；只要 `atmosphereDensityScale > 0.01` 就用 `air.RelativeAirVelocity`（`AirData.Vacuum` 里也照常算相对速度）：`pressure = clamp(SkyModel.DensityRatio(air.Altitude) × densityScale)`、`altitudeFade = smoothstep(clamp((90 km − 高度) / 15 km, 0, 1))`（75 km 以下满、**到 90 km 刚好衰减到 0**）、`densityWeight = (0.70 + 0.30·pressure^0.25) × altitudeFade`、`intensity = clamp(|RelativeAirVelocity|/200, 0, 1) × densityWeight`（**速度为主、密度只微调**：70–76 km 稀薄高空只要 2–4 km/s 照样大声（76 km 实测 0.71、80 km 0.53、86 km 0.13、88 km 0.03、89 km 起低于 0.02 停、90 km 为 0）；无大气天体 `atmosphereDensityScale <= 0.01` → 0）；`intensity > 0.02` → `StartLoop(aero_wind)` + `SetControl(c, 1, 1, intensity, pressure)`（合成器截止随 pressure、增益随 throttle = 速度×密度：越快越响、越慢越小）；≤ 0.02 → `SetControl(…, 0, pressure)` + `StopLoop(0.35s)`。原地停放/真空里 intensity=0 不发声；控制 key `"memberId:aero_wind"`。**风声现在只来自这个飞船气动风（按速度）**。`extract.EndFrame()` 之前先 `gameAudio.SetPaused(paused || menuOpen)`（每帧，飞行分支；VAB 分支不调）→ **飞行暂停（`/` 暂停或 ESC 暂停菜单）时 `AudioEngine.SetSuspended(true)`：混音器 60 ms 内淡出并释放全部声部（音乐、发动机/气动风循环、环境床、一次性音效），清空音乐/对话/床表；挂起期间 `UpdateMusic/UpdateBeds/StartLoop/DialoguePlay/MusicSetPlaylist` 全部忽略，一次性 `PlayOneShot`（暂停菜单按钮点击）仍可播；`GameAudio` 同时把各成员 `Running=false` 并置 `IgniteSkip[i]=true`（恢复后发动机循环重起不重播点火爆炸），`UpdateMemberEngines`/`UpdateFrame` 在挂起时直接 return；恢复（`SetPaused(false)`）→ `SetSuspended(false)` 并清 `_musicContext`，下一帧重新按上下文发音乐、UpdateMemberEngines 重起发动机/风循环**；`UpdateVabFrame` 开头若 `_audioPaused` 则解除挂起（VAB 是活动场景，只播 VAB 音乐；暂停时被停掉的飞行发动机/风循环在 VAB 里不会重起）→ 修“暂停进 VAB 后发动机/空气声还响”。`extract.EndFrame()` 之前 `gameAudio.UpdateFrame(cameraAltitude, atmosphereDensity, vessel.Thermal.EntryStrength, camera, menuOpen)`：设监听者 Right、菜单 duck（仅变化时发命令）、**环境床：只有海面/海岸的 `surf` 床在驱动（`UpdateSurfBed(cameraAltitude, camera, surface, body, simTime)`，`UpdateFrame` 新签名尾部多收 `skySurface, skyBody, simTime`）**：无海/无地表 → 0；`altFade = clamp(1 − (高度 − 200 m)/6000 m, 0, 1)`；相机星下点体固连方向 `body.DirectionToBody(worldDir, simTime)`，`RawHeightAt(dir) < SeaLevel` 判海：正下方是海 → 权重 1；否则在 2 km 与 6 km 各采 12 方位圆环求海洋占比 `near/far` → `clamp(0.85·near + 0.40·far, 0, 1)`，再乘 `altFade`（海边陆地实测 0.66、海面 1.00；约 0.05 以上才算可闻，`--audio-log` 写 `surf bed on/off weight=…`）；`wind`/`reentry`/`vab` 床仍恒 0、**音乐上下文按环境选择（优先级 reentry > space > flight）**：`UpdateReentryMusic(vessel, densityScale)`（在 `UpdateMemberEngines` 里紧跟 `UpdateAeroWind` 之后调用）——`air.Valid && density > 0` 时 `speedN = clamp(speed/6000, 0, 1)`、`heatN = clamp(EntryStrength/0.5, 0, 1)`；`speedN < 0.10 && heatN < 0.10` 视为普通慢速飞行不算再入；否则 `intensity = clamp(0.7·speedN + 0.3·heatN, 0, 1)`，把本帧所有成员取最大值暂存 `_reentryMusicActive / _reentryMusicIntensity`（在 `UpdateFrame` 消费后清零）；`UpdateFrame` 里若再入 → `SetMusicIntensity(intensity)` + `SetMusicContext("reentry")`（播放自适应列表 `reentry`：`reentry_calm → reentry_intense`，thresholds 0.5，crossfade 3.0 s，cue `reentry_calm` −1 dB / `reentry_intense` +4 dB），否则 `inSpace = atmosphereDensity <= 0.01 || cameraAltitude > 90 km` → `"space"`（`space` 列表：`space_orbital`），否则 `"flight"`（无 flight 列表→静音）；**从 `reentry` 进 `space`（上升冲出大气）时不等交叉淡化，而是 `MusicSetPlaylistAfterTrack(space, 2.5 s)`：让正在放的再入曲（再入清单两首激昂管弦曲）把当前这一遍播完再切太空 BGM**（日志 `music context -> space after reentry track ends (playlist space)`）；若排队期间又回再入（`SetMusicContext("reentry")`）会取消排队并恢复循环。VAB 整帧分支开头 `gameAudio.UpdateVabFrame()`（四个床同样 0、清再入标记、音乐上下文 `vab`）。**音乐切换自愈（2027-01-02 修“在太空进 VAB 后太空 BGM 一直响”）：`GameAudio.SetMusicContext` 每帧都调，不只是上下文变化时发命令；稳态下对比混音线程每块发布的 `AudioEngine.MusicCurrentPlaylist / MusicQueuedPlaylist`（`MixerCore.PubMusicPlaylist / PubMusicQueuedPlaylist`）——不是当前上下文要的播放列表（也不是 AfterTrack 排队中的那个）时计数，持续 20 帧仍不符就重发 `MusicSetPlaylist`（或 `MusicStop`）并写 `music context resync …`（`--audio-log`）。正常切换只发一次命令；即使命令丢失或状态错位，旧 BGM 也最多再响约 0.3 s 就被切到 VAB/目标列表，不会一直循环。**事件：`SeparateFiredDecouplers` 每次成功 `Split` 后 `PlayDecouple()`；stage 触发后 `PlayStage()`；船-船接触 `contactThisFrame` 块 `PlayImpact(1)`；`lastGroundState` 0→1 `PlayTouchdown(1)`；`vessel.IsInWater` 上升沿 `PlaySplash()`；`PauseMenuButton` 点击调 `Program.UiClickHook`；**飞行/地图面板里所有 `ImGui.Button` 统一走本地 `UiButton(ImString, float2? = null)` 包装（点中即 `UiClickHook`）**，HUD 里可点的读数/标记（高度 AGL/ASL、速度系、轨道事件标记）点击也调同一 hook；**VAB 分支（自绘 draw-list 按钮 + 自判命中）在退出 / LOAD / SAVE / LAUNCH / 分级箭头 / 工具栏 8 个按钮 / 部件菜单 Close / 暂停菜单按钮的点击分支显式调 `UiClickHook`；部件组装事件走三个专用 cue：`GameAudio.PlayVabPick()`（点竖栏进入携带、或画布上 `TryPickUp` 拿起已放件 → `vab.pick`）、`PlayVabSnap()`（空场景竖栏直接放下、`ConfirmCarry()` 成功（点画布或拖拽松手吸附）→ `vab.snap`）、`PlayVabCancel()`（右键取消携带、拖进删除区 `DeleteCarried` → `vab.cancel`）**；飞行分级仍由 stage 触发后的 `PlayStage()`（`ui.stage` = 小爆炸螺栓声）发声（空格键与测试路径同一入口）。`GameAudio.UpdateReactor(memberId, running, power, worldPos, cameraEye)`（控制 key `"memberId:reactor0"`，`StartLoop(reactor_loop)` + `SetControl(1,1,power,1)` + 位置；熄火先归零再 `StopLoop(0.25s)`）已就绪但**尚无调用点**（当前没有核反应堆零件/模块）。`--audio-test` 在进主循环前 `gameAudio.RunSelfTest()`（同时武装 `engine_loop` 0.85、`aero_wind` 控制 0.6/0.8 与 `reactor_loop` 0.6；不再武装 wind 环境床）。
- **设置**：`AudioSettings {Master, Music, Sfx, Ambience, Voice, Muted}` 默认 0.8 / 0.6 / 0.8 / **0.1**（Ambience = 10%，只给 surf/vab/reentry 等环境床用；风声在 Sfx 上不受影响） / 0.9 / false，存 `saves/settings.cfg` 的 `AUDIO { … }` 节（`/saves/` 已 gitignore；缺文件/坏值用默认；每次改动即 `ApplySettings()` + `SaveSettings()`）。ESC → SETTINGS 底部行改为 `BACK`（左 150px）+ `AUDIO / GAMEPLAY`（右 150px）翻页；AUDIO 页 5 行 `- 值 +`（10% 步进，显示百分比）+ MUTE 开关。`--settings-audio` 启动直接停在 AUDIO 页（验证：`scripts\verify.cmd --settings --settings-audio --layer ui` 或 `--layer all`）。注意 `PauseMenuButton` 与 `UiButton` 是统一的点击音入口（`ui.click`），VAB 自绘按钮各自显式调 `UiClickHook`，SETTINGS 里点 +/- 也会触发 `ui.click`。
- **开关**：`--no-audio`（不碰设备，NullOutput）、`--mute`（主增益 0）、`--audio-log`（引擎起停/音乐上下文写 info）、`--audio-test`（武装测试循环并打 `[audio-test] PASS/FAIL`）、`--audio-render <wav> [--audio-render-seconds N]`（在开窗与地形加载**之前**走 `GameAudio.RenderOfflineScript`：离线引擎 0.25 s 起 0.4 s 内油门 0→1、末尾 0.5 s 收油门、`start+ramp+0.3` 播 `ui.stage`，写 16-bit 立体声 WAV 后 `return`；不需要声卡）、`--settings-audio`。
- **测试与实测**：`tests/TSP.Audio.Smoke` 29 项（WAV 16/float 解码、44.1k 单声道重采样过零 ≈1 kHz、单发/硬左 pan、两半增益 = 一全增益线性叠加 <1e-3、循环回绕不断、MaxInstances/MinInterval/池上限 60、淡入无首样本 click + 淡出归零释放、对话 duck 比值 0.5 附近且 release 恢复 >0.85 且清空当前行、交叉淡化无 20 ms 静音窗、风床权重→增益→释放、8 路满幅被限幅 ≤1 且 ≥0.9、`engine_loop` 控制端到端（含幂等 StartLoop、油门 0 尾窗 <2e-3、StopLoop 释放）、合成器同种子相同/异种子不同/油门 0 严格静音/油门→RMS 单调/气压→高频亮度 atmo>1.5×vac/块边界跳变不超全局最大、烘焙循环无缝、坏 WAV 跳过 + cfg 覆盖（volume dB→增益、source=synth、pitchJitter）+ 变体归并 `beep_1/_2`、空目录静音不崩、离线渲染逐字节确定、**StopLoop 淡出沿用最后控制值不跳增益**、**发动机油门 0 严格静音且 StopLoop 淡出不再出声**、**`aero_wind` 程序化风声（intensity 0 静音 / 0.8 有声 / 稀薄空气更暗 brightness < 0.8×）**、**风床在出厂默认音量（master 0.8 / sfx 0.8）下 RMS > 0.02**（wind 已挪到 Sfx）、**三角波底噪抗断音（100 ms 窗最小 RMS / 平均 RMS > 0.55）**、**气压→响度（真空稳定尾段 RMS < 海平面 0.12× 且 > 0.01×）**、**`engine_ignite` 点火爆炸（前 0.15 s RMS > 0.25、远超 0.8–1.3 s 段 4 倍以上、峰值 ≤1、1.5 s 后静音、声部自动释放、85 m 距离仍 > 0.08）**、**`reactor_loop` 脉冲（有声 RMS > 0.03、60 ms 窗 max/min > 1.8、油门 0 静音）**、**发动机低中频占比（一阶 380 Hz 低通 RMS/总 RMS > 0.35）与空气脉动节奏（50 ms 窗 max/min > 1.3）**、**UI/VAB 机械一次性配方（默认音量 0.8/0.8 下 peak：ui.click 0.096 / vab.pick 0.100 / vab.snap 0.147 / vab.cancel 0.080，均在 0.03..上限之间；0.5–0.6 s 尾段 <1e-4 且声部释放；首样本 <0.01 无起始爆音）与 `ui.stage` 爆炸螺栓（peak ≈0.19 ≤0.34、前 60 ms RMS >0.03 且 >0.25–0.36 s 尾段 4 倍、180 Hz 以下低频占比 >0.35（实测 0.84）、0.36 s 后静音）**、**真实素材音乐切换：space → vab 交叉淡化后波形与 vab 参考逐样本一致（err <0.002，旧 space 误差 0.08）；AfterTrack 排队期间改切 vab 同样落到 vab 且 `MusicCurrentPlaylist/MusicQueuedPlaylist` 发布正确**、**暂停/恢复（`SetSuspended`）：暂停后 60 ms 内所有声部静音且 ActiveVoices=0、`MusicCurrentPlaylist=-1`；挂起期间新音乐/循环命令被忽略、一次性 UI 点击仍可播；恢复后音乐与循环可重新起**）。`dotnet run --project tests/TSP.Audio.Smoke -c Release` 全过；`--audio-test --audio-log --frames 90 --quality low` → `output=OpenAL (OpenAL Soft)` + `[audio-test] PASS`；`--burn 2.5 --audio-log --frames 160` → `engine start tulsat-1:engine0 throttle=1.00 pressure=0.99` → 2.44 s 后 `engine stop`；`--audio-render artifacts\audio-render-test.wav --audio-render-seconds 6` 的 0.5 s 窗 RMS ≈ 0.87–0.93（master/sfx=1 口径；默认用户音量 master 0.8²×sfx 0.8² ×0.41、默认 85 m 机位空间增益 0.8 后约 0.29–0.31）。
- **已知限制 / 未做**：BGM 未流式（整段解码常驻）；`surf` 床权重恒 0（缺离岸距离输入）；字幕 HUD 未画；程序化只有 `engine_loop / engine_ignite / reactor_loop / wind / reentry / aero_wind / ui.click / ui.stage / vab.pick / vab.snap / vab.cancel`（其余一次性音效 `decouple / decouple_blast / impact / touchdown / splash / vab.save / vab.load / vab.launch` 等素材；UI/VAB 配方 `source = auto`，以后丢同名的 `sfx/ui.click.wav` 等文件即可自动覆盖）；`reactor_loop` 配方与 `GameAudio.UpdateReactor` 已就绪但当前没有核反应堆零件可接；多普勒/HRTF/遮挡/EFX 混响/电台 DSP 不做；`SdlDecoder`（OGG/MP3/FLAC）没有真实素材做过端到端验证（失败会记 error 跳过，不崩）。

---

### 3.17 物理：统一局部物理世界与自由碰撞（`docs/physics/0002-free-collision-physics-world-plan.md`，2027-01-02 已实施）

- **一句话**：物理不再“碰到才启动”。每天体一个 `LocalPhysicsWorld`（唯一 Bepu `Simulation`，可多船），`PhysicsScheduler` 按“物理气泡”决定谁有 Bepu body；**进入靠预测（在接触发生之前的 tick 物化），距离裁剪是硬规则（气泡外无 body、远地不建碰撞体）**。
- **新文件**（`src/TSP.Core/Physics/`）：
  - `PhysicsBubbleSettings`：全部阈值集中在这里（默认 `SimulationRadius=3000 m`、`EntryMargin=150 m`、`Rd/Rm=150/800 m`、`TileResolution=10`、`TileMaxLevel=19`、`TileResolutionPerDistance=8`、`MaxDynamicBodies=16`、`MaxTiles=160`、`MaxTileCache=320`、`MaxStaticChangesPerTick=4`、`TileRecenterDistance=32`、`StructureMargin=60`、`StructureDetailRadius=400`、`SleepThreshold=0.02`、`MinSleepTicks=30`、`MaxTicksPerAdvance=2400`）。测试用 `SmallForTest(radius)` 缩尺（例如 Rs=400 m、Rd/Rm 同比缩小）。调裁剪/预测先改这里。
  - `LocalPhysicsWorld`：体固连旋转系、局部原点 float32（创建时取第一个 body 位置，之后不移动）、逐 body 位置等效重力（引力 + 科里奥利 + 离心）、`AdvanceTo(target)` 逐 FixedTick 推进所有成员；多船成员 `AddVessel/RemoveVessel`，逐成员 `Vessel.TryConsumeAttitudeSync → PrepareWorldStep → 注入净力/力矩 → 单次 Simulation.Timestep → ApplyWorldStepResult`。接触窄相 `HandleManifold`（材质近似：动-动 e=0.20、动-静 e=0.08，仅**真正的新接触**（`ContactState.IsFirstContactThisStep`：上一 tick 无流形；不再用"冷却 6 tick"——持续接触的船每 6 tick 会被重复施加恢复冲量）+ 法向接近 > 0.5 m/s 施加一次恢复冲量；**分母必须是接触点沿法线的有效逆质量** `EffectiveInverseMassAlongNormal = 1/m + n·(I⁻¹(r×n)×r)`，只除 1/m 会让偏心/倾斜着地放大数倍冲量→弹飞、越弹越高；Bepu 碰撞对不保证 A 是动态体，统一取动态侧/另一侧）+ 事件环 `DrainImpactEvents`。**睡眠刚体不吃冲量**（`ApplyImpulse` 会改 Velocity 但不唤醒也不积分：每 tick 的重力会在睡眠体上累积假速度 ~g·t；`body.Awake` 为 false 时仅在 `vessel.WorldStepNeedsWake` 时唤醒，否则跳过注入）；接触中（`Member.LastContactTick` 距当前 ≤1 tick）的刚体每 tick 乘 `1 - ContactRollingDamping(1.5/s)·dt` 做角速度阻尼（理想刚体纯滚动无耗能，躺倒的箭体会永远滚/抖）。数值兼容层（`Rebuild/StepFixed/SetGravity/SetThrust/SetControlTorque/ApplyBounce/LockRestPose/RestLocked/SettleResidualMotion/...`）保留给旧测试夹具/`--no-bepu`，新代码不要用。
  - `TerrainColliderTiles`：CubeSphere 规则瓦片 `(面, 级别, ix, iy)`，顶点相对瓦片锚点按锚点 `Static`（float32），按最近距离判据 `nearest >= tileSpan * K / res` 细分；`Stream(center)` 每 tick 增删受预算、LRU 形状/网格缓存、更新就重选中心（`TileRecenterDistance`）。**非有限中心点直接跳过**（避免用 NaN 顶点建 `Mesh` 让 Bepu 的 BVH 递归爆栈）。
  - `PhysicsScheduler`：`Register/Unregister/SetActive/PromoteNow/IgnorePair/Reset/AdvanceTo(system,target)/RequiresRealtime`；`AdvanceTo` 先跑会话、再按 `MaxPredictionWindow=300 s` 的窗口预测并**在 `t_enter` 分段物化**（气泡成员即刻物化；轨道船对保守球壳按近点二分；局部飞行按净空/接近速度；双船对用 32 点采样 + 二分）。退出规则：**成员 ≤1（单飞）按 `SurfaceAltitude > SimulationRadius` 交回轨道；成员 >1（挤在一起冲突）按“离最近其它成员 > Rs+hysteresis”裁剪，不因一起飞得高而拆散碰撞中的两艘船**（曾因高空碰撞被拆导致 NaN，已修）。另有落地静止冻结（`leaveFrozen`）与远离（`leaveFar`）两种退出。显著撞击通过 `RecentContacts` 通知（Viewer 播 `PlayImpact` + `ui.Say("collision")`）。
  - `BepuContactWorld` 现在是 `LocalPhysicsWorld` 的薄子类 shim（旧的单船构造签名仍可创建它，测试夹具继续用）。
  - `PartCompoundShape.BuildLod(0/1/2)`：LOD0 逐零件复合凸体；LOD1 简化复合体（凸包 6 边、级间段实体）；LOD2 每柱一个外接 `Cylinder`。`RefreshMemberLods` 按到最近其它成员距离切换带迟滞。
  - `SpaceCenterColliderSet.TryGetModuleBounds` 提供模块本地 AABB：`RefreshStructureColliders` 逐模块判定（gap ≤ `StructureDetailRadius(400 m)` 用原网格 `Mesh`，≤ `SimulationRadius` 用盒代理，更远不挂；每 tick 最多改 `MaxStaticChangesPerTick` 个）。**没有网格的模块（`EnsureStructureMeshShape` 返回 default）必须用 `_structureMeshShapes.ContainsKey` 判断**——`default(TypedIndex).Index` 是 0，会被当作合法第 0 个形状，`Statics.Add` 里 NullReference。
- **`Vessel` 侧**：`ContactSolver` 是 `LocalPhysicsWorld?`，`InPhysicsWorld` 只读；世界成员在 `AdvanceSurface` 里调 `world.AdvanceTo(target)`，`RefreshMassDependentState` 对成员跳过；`ApplySolverState` 净空 ≤0.20 m 置 `_onSurface=true`（建筑/发射台上的船靠这个保持 landed 读数）；新增 `TryConsumeAttitudeSync/PrepareWorldStep/ApplyWorldStepResult/EnterPhysicsWorld/ExitPhysicsWorldToOrbit/FreezeAtCurrentState`。**`PrepareWorldStep` 输出的 `forceBody` 必须是力（N）/力矩（N·m）**——世界注入是 `ApplyImpulse(force·dt)`；引力/科里奥利/离心算的是加速度（m/s²），**必须先乘质量**再与推力/气动/浮力（本来就是 N）相加。漏乘会把气泡里的等效重力压到 g/m（3.5 t 火箭只剩 1/3580），自由落体在气动阻力下平衡成 ~1 m/s 匀速下坠，看起来像"空气像糖浆一样粘"（2027-01-02 已修，`FreeCollisionTests.FreeFallInPhysicsWorld_AcceleratesAtFullGravity_NotDividedByMass` 锁住）。同函数顺带设置 `WorldStepNeedsWake`（推力/气动/浮力 > 1e-3 m/s² 等效力，或姿控/气动力矩 > 1e-3 N·m 量级），供世界决定要不要唤醒已睡眠的刚体。
- **Viewer `Program.cs`**：只做 `physics.Register/SetActive` + 每帧 `physics.AdvanceTo(system, simTime)`；旧触发（`TryActivateCollisionWorld`、`RebuildSolverInBodyFrame`、`bepuWorld` 提前挂/`groundState` 挂/5.2 km 低空挂/落水挂/2000 m 释放/120 m 锁 warp）已删；`startOnGround` 与 `LaunchVabCraft` 用 `PromoteNow`；分离处 `Unregister` 旧船 → 注册两半 → `IgnorePair(remaining, detached, time)` → `PromoteNow`；warp 1x 条件是 `vessel.IsOnGround || (useBepu && physics.RequiresRealtime)`；`--no-bepu` 仍走旧逐船 `SyncTo` 弹簧路径。`snap` 行后新增 `phys   t=… inWorld=… alt=… bodies=… awake=… tiles=… statics=… contacts=… promoted=… demoted=…` 诊断行（每 5 s 仿真秒）。
- **测试**：`tests/TSP.Core.Tests/FreeCollisionTests.cs` 10 项（已落地船被下落残骸砸中并有接触事件与位移；气泡外 500 km 船无 body 仍按解析轨道；无大气下落提前净空物化不穿地；800 m/s 相对接近预测进入后碰撞交换动量；静置船进入 Bepu 睡眠；地形瓦片预算流式且 ≤ 上限；400 m 船碰撞形状 LOD>0；气泡内自由落体走满重力加速度而不是 g/m；睡眠体不累积假速度；倾斜 75° 落地 12 s 内停稳入睡）。测试 csproj 加了 `<_MSTestEnableParentProcessQuery>false</_MSTestEnableParentProcessQuery>`（否则 testhost 的 `OpenProcess` 被拒启动失败）。全量：450 通过 / 15 失败（15 项为既有的 TEMP 权限失败与 `SurfaceContactTests.RestingVessel_ShouldNotSinkOrDrift` 旧弹簧容差基线；AerodynamicsTests 10 项含终端速度回归）。
- **实测**：Viewer 默认发射台开局 300 帧：`promote tulsat-1 t=0.00s alt=10.1m bodies=1 tiles=146`，`phys t=4.2s inWorld=True alt=10.13m bodies=1 awake=0 tiles=146 statics=29 contacts=0`（建筑静态体在头几 tick 内按预算挂上，船真的被发射台/栅格网格托住并睡下，不用 `LockRestPose`；`alt` 不下降即说明没掉进 10 m 方洞）；`--burn 30` 420 帧正常离台（alt 10→159→718 m，仍在世界，无 error）；`--collision-test` 420 帧 `promote … t=0.61s` → `contact self=tulsat-1 other=tunar-1 approach=6.00m/s` → `[collision-test] after PASS relSpeedBefore=6.00 relSpeedAfter=1.20 inWorld=True/True`。帧率与改造前同量级（本机 25–29 fps 窗口渲染）。
- **遗留/明确未做**：`--no-bepu` 旧弹簧路径与 `VesselCollisionWorld` 类（及它的测试 `VesselCollisionTests`）暂未删除（Viewer 已不用它，`BepuContactWorld` 仅作兼容子类）；`EntryPredictor` 独立文件未单列（预测逻辑在 `PhysicsScheduler` 内）；`ContactMaterials`/`ContactEvents` 独立文件未单列（在 `LocalPhysicsWorld.HandleManifold`/`_impactRing` 内）；`SpaceCenterColliderSet` 仍是每次近距用原网格、中距盒代理（无凸包代理）；海面不是静态体（浮力仍在 `Vessel.Water`，未接世界力源）；地面/水面事件驱动查询沿用旧的 `_onSurface/_inWater` 语义；未 git commit。

---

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
    自转已接入（2026-12-24）：调用方按当前速度口径传矢量（SURFACE 用 `GroundVelocityAt`，ORBIT 用 `VelocityAt`），
    自转轴仍是世界 +Y；`NavBallRenderer` 本身不用改。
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
    - **当前执行器（2026-12-29）**：控制模块只有反作用轮（`data/parts/control.cfg`：`torque = 40000`、
      `maxMomentum = 80000`）；**没有 RCS 模块、发动机也没有 gimbal 模块**（当前零件不能摆喷管）。
      `ControlInput.RcsEnabled` 与 `RcsModule`/`GimbalModule`/`GimbalState` 仍保留为未来零件的能力，
      但当前目录下 `RcsTorque=0`、`GimbalRange=0`，开关 RCS 不改变任何力矩（`AttitudeTests.RCS开关...` 锁住）。
      Viewer HUD 在没有 RCS/矢量能力时隐藏对应行，R 键提示 `no rcs thrusters`。
    - ⚠️ **姿态控制器不要退回直接 PD**：大型自制载具（9 件侧挂）横轴惯量可达 ~2.8e5 kg·m²，
      旧轮子 4000 N·m·s 预算 / 30% 限速会把角速度压到 0.017 rad/s，SAS 看起来"不收敛/姿态混乱"。
      现在是串级 P/P + 制动距离曲线：`AttitudeAuthority.From` 由 Vessel 按当前可用力矩算出每轴
      `BrakeAcceleration`；**轮子不再饱和**（`ReactionWheelState.AvailableTorque` 恒为上限，
      `Momentum` 只做诊断），无 RCS 时按满轮力矩制动、RateCap=∞（只受 MaxRate=0.9 限制）。
      控制器 `ω_target_i = clamp(AngleGain·e_i, ±sqrt(2·a_brake·0.7·|e_i|), MaxRate)`、
      `α = RateGain·(ω_target − ω)`。`AngleGain=1.6, RateGain=4·AngleGain` 小角度临界阻尼。
      死区分离：角度 `Deadband=0.004 rad`、角速度 `RateDeadband=2e-4 rad/s`（共用 0.004 会留下
      0.23°/s 的匀速慢滚——SAS Prograde 在大惯量自制载具上表现为"不明原因滚转"）。
      回归：`AttitudeOvershootTests`（30/90/150/180° 均要求过零后 < 0.02 rad）+
      `MultiEngineDynamicsTests.CustomAsymmetricCraft_SasTrackDirection_Converges/SasHold_RestoresOrientation`。
      另：`TorqueToAlign` 在正好反向（180°）时叉积为零、旋转轴欠定，回退用体 X 轴转出去，
      否则会完全不出力矩卡死。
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
- **ESC 暂停菜单 / 设置 / 轨道预测与 HUD（2026-12-23）**：
  - `ESC` 不再退出程序：打开 `menuOpen` 暂停菜单（RESUME / SETTINGS / QUIT），菜单期间时间推进与 `StepAttitude`
    都冻结，游戏键位/鼠标拖拽/滚轮全部屏蔽；设置页可调"预测轨道段数"（1–8，默认 4）与
    `AN / DN markers` 开关（只控制升/降交点标记，**默认关**，`--node-markers` 调试强制开；Ap/Pe 始终显示）。
    ⚠️ 轨道事件标记（圆点 + 短标签 + 悬停框）**只在地图视图显示**：`EmitPatchedTrajectory` 的 `showMarkers`
      在飞行视图为 false（不画圆点、不登记 markers），`DrawOrbitMarkerOverlay` 也只在 `!flightView` 调；
      轨道折线本身两种视图都画。只藏标签不藏圆点/登记会留下不一致的"半套标记"。
      `showNodes` 是设置页的 `AN / DN markers` 开关，只在循环内跳过 `AscendingNode/DescendingNode`。
    ⚠️ 标记的字符要能被遮挡：`DrawOrbitMarkerOverlay` 画在 **`GetBackgroundDrawList()`**（不是前景），
      所以左侧信息栏窗口、导航球/SAS/HUD（前景）自然盖住它；星球遮挡靠 `IsOrbitMarkerOccluded`：
      相机→`OrbitMarkerInfo.World` 的射线对每个天体球（半径 `body.Radius`）求最近交，`t∈(0,1)` 即被挡
      （相机/点在球内时跳过该球）。被遮挡的标记不画短标签/悬停框、不参与悬停命中；`Pinned` 保留，露出后恢复。
      用 `--map-yaw <弧度>` / `--map-pitch <弧度>` 可把标记转到星球背面或面板/导航球下目检。
    AN/DN 的悬停框第二行额外显示 `inc <倾角> deg`（来自当前段的 `Orbit.Elements.Inclination`，弧度转度）。
    ⚠️ HUD/导航球/SAS 按钮画在 `GetForegroundDrawList()` 上，**始终盖在 ImGui 窗口之上**——菜单打开时必须跳过
    绘制它们，否则菜单会被 HUD 盖住；设置页/菜单按钮文字用前景 draw list 按字号重绘（默认字体 13px 在 46px 按钮里太小）。
    `--menu`/`--settings` 仅作无人值守截图调试开关。
    ⚠️ `/` 暂停（`paused`，不呼出菜单）必须与菜单一样冻结全部飞船操纵：键处理里暂停时只放行镜头/视图/焦点/时间挡位键，
    其余按键（WASD/QE/Shift/Ctrl/Z/X/T/R/G）一律丢弃；主循环的控制块用 `if (!paused && !menuOpen)` 包住
    油门/SAS/RCS/放置/节点自动对准/`--burn`，`StepAttitude` 也要 `!paused && !menuOpen`。
    旧版只把 `menuOpen` 当冻结条件，导致 `/` 暂停时 SAS 与手动姿态继续转、Shift/Ctrl/Z/X 还能改 `Control.Throttle`
    让 `SyncTo` 点着/关掉发动机。面板的 `Place on ground` / `Abort burn` 暂停时禁用，`Execute` 暂停时忽略点击。
    回归开关 `--pause-test`（配 `--orbit --alt 200 --frames 120`）：第 20 帧故意错位姿态并开 SAS、第 30 帧 `/` 暂停并快照、
    第 40–45 帧模拟 W/Shift/Z/T/R/G、第 90 帧比对姿态/油门/发动机/SAS/RCS；日志应为 `[pause-test] PASS`。
  - **数据驱动部件系统与树状载具（2026-12-28 重做）**：
    - 部件定义在 `data/parts/*.cfg`（KSP 风格 `PART { name/displayName/shape/dryMass/diameter/topDiameter/length/sortOrder ... }`，
      每个功能一个 `MODULE { name = ... }` 块）。当前 cfg 在用 `engine`（thrust、isp、`nozzleExitRadius/nozzleAreaRatio/plumeLength`；
      **isp = 1630 s**，不挂 gimbal）、`tank`、`command`、`reaction-wheel`（`torque = 40000`、`maxMomentum = 80000`）、
      `thermal`（映射 `PartThermal` 字段）；`gimbal`/`rcs` 的模块类与解析保留但当前没有零件挂。
      `TSP.Core.Data.ConfigNode` 是通用 cfg 解析/序列化（`//`、`#` 注释、嵌套块、`key = value`、带引号值）；`PartCatalog` 从
      `data/parts/*.cfg` 加载（`TSP_DATA_DIR` 可覆盖；否则从当前目录/程序目录向上找 `data/parts`），按 `sortOrder`
      排序；未知 MODULE/shape/缺字段直接抛 `InvalidDataException`。加零件只加 cfg，加功能加 `PartModule` 子类 +
      `ParseModule` 登记。`PartCatalog.Engine/Tank/Control/Nose` 仍按 Id 查 cfg。
    - `PartInstance` 变成树节点：`Definition, ParentIndex, Attach(PartAttachKind: Root/StackTop/StackBottom/Surface),
      Position(中心，船体局部坐标，原点 = 整船最低点)`；`CenterOffset`/`BaseOffset` 保留为 `Position.Y` 的旧口径，
      `OffsetX/OffsetZ` 给侧贴。`VesselAssembly.FromLayout(name, IReadOnlyList<CraftPart>)` 是唯一构建入口
      （`CraftPart(PartId, Parent, Attach, X, Y, Z)` 相对根中心），`Stack()` 仍按旧单链快捷构造；校验唯一根/无环/
      父下标合法/零件存在。`CenterOfMassHeight` 保留，新增 `CenterOfMassPosition` 与 `MassProperties.CenterOfMassLocal`
      （三维质心）；`InertiaTensor` 是完整 3×3 对称张量（六分量 + 解析求逆，X/Z 横向不再合并成均值），
      `LandingGear`/Bepu 复合凸体（零件偏移减去完整三维质心）/`BuildMeshes`/`RenderExtract`（`_partOffsets`）/
      Program 的 `baseWorld`/`Vessel.PlaceOnSurface` 都按三维偏移处理。
      **飞行物理按 2026-12-29 修正**：`VesselAssembly.Engines`（`EngineMount`）逐台记录发动机位置、喷口、推力、
      矢量参数与羽流几何（cfg 的 `nozzleExitRadius/nozzleAreaRatio/plumeLength`）；`Vessel.AccumulateEngineThrust`
      把每台推力作用在各自安装点，`r × F` 产生绕**湿质心**的力矩（当前无 gimbal，方向恒为 +Y；未来挂 gimbal 会共用偏转）。
      自由飞行与 Bepu 求解器（力矩并入 `SetControlTorque`）都走这一条；`SolverThrustForce` 与
      `PhysicsStep` 的推力方向用合力方向。渲染 `SetVesselPlume` 每台发动机一个羽流 + 喷口内壁发光
      （`Scene.MaxPlumes=50` 上限），用 `Vessel.EffectiveThrottle`（节点点火=1，手动看油门）。
      气动按"柱"处理自制载具：`VehicleGeometry.Columns` 把同一 X/Z 轴线的零件归为一柱（侧贴助推器各自成柱），
      `ReferenceArea`/底部投影/迎风台阶/波阻都逐柱求和；`PartGeometry` 带 `OffsetX/OffsetZ/HasEngine`，
      横流按零件三维偏移与完整 ω×r 算力矩；`AxialOrder/TopPartIndex/BottomPartIndex` 供热与旧接口，
      `ReentryThermal` 迎风端取 Top/BottomPartIndex；再入粒子从侧贴零件自己的 X/Z 位置喷出。
      ⚠️ 仍是近似的部分：每根柱做独立细长体（不模拟柱间遮挡/干扰流场）、再入等离子 proxy 按零件截锥壳近似
      （逐零件独立、含真实 X/Z 偏移，但零件内部细节如尾翼/管线不单独建模）、
      RCS 模块虽有每轴汇总模型但当前无零件挂载、`Gimbal` 类保留但当前发动机不摆动。
    - `VesselCraftFile`：craft 文本存档 `SHIP { name, partCount, PART { part, parent, attach, x, y, z } }`
      （`x/y/z` 相对根中心，`0.######` 格式）；`Save/Load/LoadAssembly`。VAB `SAVE/LOAD/LAUNCH` 用
      `saves/tulsat-1.craft`（`/saves/` 已加入 gitignore），启动参数 `--craft <文件>` 直接加载为飞行载具。
  - **航天中心场地（2027-01-02，室外世界固定模型；三次改版：发射台在 VAB 东边、默认出生在 0 号发射台、正交路网、单台发射台）**：
    - Core `TSP.Core.World.SpaceCenterSite`：位置锁在 Tulth 体固连 uv (0.72210884, 0.500)（海拔 36.47 m 等高台地）。
      场地原点 = 默认出生点 = **0 号发射台中心**；`SiteFrameYawRadians = 0.65` 仍让场地 +Y 对默认机位。
      **火箭区**：4 套 `Complexes` 前庭中心 `(-1380,0/900/1800/2700)`（排距 `ComplexRowSpacing = 900`，排间净距约 500 m）、**全部 yaw −90°**（本地 +Y→场地 +X），所以每套
      从西到东 = 前庭 → VAB → 转运道+转运平台 → **发射台（VAB 东边）**；模块偏移 `ComplexModules`：forecourt (0,0)、
      vab (0,136.5)、crawlerway (0,182.5，长 817.5)、crawler (0,446.5)、pad (0,1380) → 四座发射台中心 (0, 0/900/1800/2700)，
      工位统一朝东（排烟口朝 +X）。**中间带**：comm (-800,-890)、command (250,-900，朝北面向发射台列)、training (1450,-900)。
      **飞机区**：runway (0,-1462)/(0,-2450)，hab (±700, -1080)/(±700, -2068)（4 座，每条跑道 2 座）。
      **正交路网常量** `BoulevardY=-990`、`WestSpineX=-1560`、`PerimeterX=1720`、`PerimeterSouthY=-2700`、`Row2ServiceY=-1990`。
      共 30 个摆位，`Radius = 4800`；`PadDeckHeight=10`、`PadGrateHeight=0.08`、`DefaultSpawnLiftMeters=10.08`。
      **建筑网格碰撞体**：`tools/blender/space_center.py::export_colliders()` 在导出 glTF 后写 `data/models/space-center/colliders.bin`
      （`TSPC`：10 个模块本地三角网格，跳过 `roads` 与 `ScFlag`，共 42,730 本地三角 / 摆位后 121,549 静态三角）。Core 新增
      `TSP.Core.Physics.SpaceCenterColliderSet`（`TryLoad`，缺失时优雅退回无建筑碰撞）；`BepuContactWorld.SpaceCenterColliders`
      在 `RebuildCore` 里距场地水平 <4800 m 时挂上：每模块建一次共享 `Mesh` 形状（BVH 缓存）、30 个 `Static` 按 `Modules`
      位置+偏航摆放（四元数 = 场地三轴基 × 模块偏航；三角形绕序反转使碰撞面与渲染可见面一致）；地形旧 `Mesh` 也会
      `Dispose` 归还缓冲池。`Program` 在四处 `new BepuContactWorld` 后都挂上该碰撞集，并新增“低空进场接管”：飞行视图、
      离场地上空水平 5.2 km 且场地高度 −20…900 m 时提前挂 Bepu 求解器，避免从空中飞向 VAB/发射塔时直接穿过建筑。
    - Viewer 加载：同前（11 模块 `training`，`assetSlots` 共享，124 对象，98/128 纹理槽）；`AddSpaceCenter` 阴影接管同前。
      **默认出生改到 0 号发射台**：`Program.cs` 地面开局分支在 `useBepu && tulth && spaceCenterModules != null` 时用
      `SpaceCenterSite.AnchorDirection` 代替 `FindSunlitLandingSpot`；`PlaceOnSurface` 后 `Vessel.RaiseOnSurface(up, 10.08)`，
      Bepu 重建后 `BepuContactWorld.LockRestPose()`。`LockRestPose` 引入独立 `_spawnLocked`（不被 `AlignOrientation/AlignAngularVelocity`
      清除；普通 `_restLocked` 会被清，导致 150 帧后掉进台面），每 tick 钉住位姿，只有 `SetThrust/SetControlTorque` 超阈值才解锁起飞。
      `--no-bepu` / `--seaside` 等其他分支不变。
    - 资产：`tools/blender/space_center.py` + `space_center_tex.py`（5 张新 PNG；11 模块；约 5.84 万顶点 / 4.32 万三角）。
      **三次改版**：① 发射台重写（本地方向 +Y=前=场地东）：220×220 台面、10 m 台高；**四次改版**把中心改为 **10×10 m 方形火焰洞**
      （HOLE=5 m，取消圆环形发射台）：洞下 8 m 深导流坑（坑底 z=2 m，熏黑混凝土壁 + 底带 + 朝 +Y 暗色隧道口/钢过梁通向排烟口），
      坑底立**钢制导流锥**（底 r=3.7 m、尖顶在台面下 2 m，底缘熏黑裙 + 焰尖 + 8 条肋）；洞口罩**下水道式钢栅格**（5.38 m 外框 +
      15 根沿 X 栅条 + 3 根沿 Y 横条，框顶高台面 0.08 m，四角黄标），火箭默认站在栅格上（抬高 10.08 m）。**+Y 侧 48×8 m 排烟口房**（外框
      68×11.2、内壁/顶板/坡地/后壁/肋框/警示条/`FLAME TRENCH`/翼墙/熏黑砼坪），−Y 侧 270 m 缓坡（≈2.1°），−X 侧 92 m 脐带塔
      **无塔吊、无勤务臂**，+X 侧两座 92 m 燃料塔，**喷水器全部落地**（r=15 m 平铺红管环 + 12 个低矮喷嘴 + 4 个 1.9 m 高落地喷水炮），
      水塔/火炬/旗杆/4 根 150 m 避雷针/泛光灯；台面贴图 `sc_pad.png` 改为 5.9–7.5 m 方形黄黑警示带 + 方洞周边烟熏。
      **五次改版（模型细化）**：① 10×10 洞下导流坑 + 导流锥经 8 m 宽地下风道（底 2.0→1.3 m、顶 6.2 m）直通 +Y 排烟口房后墙 8×4.2 m
      真开口（坑 +Y 壁与后墙都是真洞，非贴片）；② VAB 门洞侧壁/顶面（门套）绕序改为朝内（原来背面剔除漏天光=门缝），8 层门叶满宽贴
      ±21 m 门框/门楣（只留 2 cm 工艺缝），基座与门框齐平 + 立面钢包边；③ comm 铺 148×124 m 硬化场（z=0.06）、command 铺
      134×65 m（z=0.05）、training 铺 194×61 m（z=0.055），都接车道且盖住各自建筑；`colliders.bin` 42,730 本地三角 / 121,549 摆位。② 总平面改四排东西向
      （发射台在 VAB 东边），middle/aircraft 坐标整体重排（跑道 -1462/-2450，HAB -1080/-2068）。③ 路网改**全直线横平竖直**
      （主干道 Y=-990、西纵干道 X=-1560 + 4 前庭直支路、3 条共用直车道、第一排厂房 8 条支路、第二排勤务道 Y=-1990 + 4 支路、
      矩形外围环路 ±1720 / -2700；只有 42 个三角）。训练中心/指挥中心/通讯站内容沿用。
    - 验证：Release 构建 0 错误；`TSP.Render.Smoke` 只剩既有 USSA76 12000 m 失败 1 项；默认 `play.cmd` 出生日志
      `航天中心发射台出生…抬高 10.08 m`，`--shot-frame 150` 仍稳在发射台上；`artifacts/screenshots/sc3_*.png` 16 张
      （default / default_150 / whole / top / rocket / portal / portal_close / pad_top / pad_side / pad_ground / air / mid /
      training / command / comm / hab）。本地资产未打包/未提交。重建：`import space_center as sc; sc.build_all(); sc.export_all()`。
  - **VAB 载具装配车间（2026-12-28）**：
    - Core `src/TSP.Core/Editor/`：`VabRoom`（宽 96 / 深 72 / 高 135 m，`WallMargin=1.5`，`ClampPart`/`Fits`/`Contains`）、
      `VabCraft`、`VabOrbitCamera`。
      - 放置模型（连接节点，2027-01-02 重做）：每个部件（局部 +Y 为轴）自带**顶部/底部两个连接节点**（`VabNodeSide`，位置 ±Length/2，
        外法线 ±Y；随部件 `Orientation` 旋转）。首件是**根**，悬浮在房间半空；其余部件接在已有部件的**空闲节点**上：
        `TrySnapCarryTo(target, preferAbove)` / 射线吸附 `TrySnapCarryByRay` 选携带件根节点与目标节点：两节点外法线必须反向
        （携带件节点法线对齐 `-目标节点法线`，夹角 ≤ `MaxNodeAttachAngleDegrees = 45°`），所以两个竖直件永远是"底接顶"，
        顶部对顶部必须先把其中一件翻过来（`RotateSelected` 180°）；夹角超限拒绝。吸附后整棵携带子树绕根中心旋转
        `Quat.FromToRotation(节点法线, -目标法线)`（`_carryRotation`，`CarryRotation`），**子件顺着被连接件倾斜**而不是硬竖直，
        根中心 = 目标节点世界位置 − 新姿态旋转的节点局部偏移；`CarryFitsAt(..., rotation)` 用倾斜 AABB 检查房间。
        节点占用是结构判定（`IsNodeOccupied(partIndex, side)`）：有子件 `Attach == StackTop/StackBottom` 占对应端，部件自身经
        Stack 连接父件时按几何对齐（`OwnConnectedNode`）占它那一端；`Surface` 侧贴不占节点。**头锥（Ogive）没有顶部节点**、
        **侧向分离器 `stackNodes=false`（`PartDefinition.HasStackNodes`）顶底都没有节点**（`HasNode`，枚举节点/吸附都要先判）；
        侧壁中段仍是 `PartAttachKind.Surface`（径向偏开 parentR+childR+0.02，中心 Y 跟命中点）。**侧贴统一朝向：局部 -X 贴被贴件、
        局部 +X 朝外**（`TrySurfaceSnap` 用 `YawQuat(径向角 − 当前+X角)` 得 `_carryRotation`，`ApplySurfaceSnap(..., rotation)` 存旋转；
        侧向分离器杆件在 +X 因此始终朝外，贮箱等各方位也是同一面朝外）。
        `GetCarryNodes()` 在拿取时返回所有已放部件的**空闲节点** + 拿取件根节点的两个节点（`VabConnectionNode`，带世界位置/法线/
        `IsCarried/IsSnapped`），Viewer 投影成 `VabNodeMarkerView` 画圆环+法线短线（绿色=已放空闲，橙色=拿取件，黄亮=吸附中）。
      - `TryPickUpPart(index)` 拿起的是**整棵子树**（BFS 收集后代；移出 `_parts`，`_carryNodes` 存相对根中心的本地偏移，
        记住 `_carryOriginal` 快照）。`MoveCarryFree` 重置 `_carryRotation=Identity` 并按子树倾斜 AABB 整体钳进房间；
        `ConfirmCarry` **吸附或未吸附都能放置**：未吸附就自由放在原地（`Parent=-1, Attach=Root`，临时放在边上，允许多棵树
        森林）；`ExportLayout` 只导出 `MainRootIndex()` 主装配体（节点最多的树），自由孤立件只是车间临时件、不入 craft；
        吸附时把子树按 `_carryRotation` 旋转后追加（根接 `_carryAttachParent/Attach`，后代父下标映射到新位置）；
        `CancelCarry` 用快照整棵还原；`DeleteCarried` 对根部件同样可用（连同子树删除整个主装配体）。
        `TryPickUpPart`/`BeginCarry`/`ClickSidebarPart`：`BeginCarry` 永远进入携带（UI 用），`ClickSidebarPart` 保留旧语义
        （空场景直接放根）供测试/演示。`CarriedParts` 给渲染/UI 画全部携带件（含 `_carryRotation`）；
        `ExportLayout`/`FromLayout`/`SaveCraft`/`LoadCraft` 与 `CraftPart` 互转。
      - `VabOrbitCamera`：默认注视 `Height/2`、`DefaultDistance=26`、`MaxFocusY=130`、`MinPitch=-1.25`/`MaxPitch=1.35`
        （大幅抬头看火箭底部/俯视）；`Orbit`/`Elevate`/`Zoom`；`Clamp()` 先钳 FocusY，再按 `MinDistance` 与地板/天花板动态收窄
        俯仰角，`MaxInsideDistance()` 把眼点限制在房间内。
      回归 `VabRoomTests`（26 项）+ `PartDataTests`（cfg/树/craft）。
    - Viewer `VabUi.cs`：**只用 draw list + 手工命中测试**画左侧零件栏（`PartCatalog.All()` 全部零件，**3 个一行**的正方形
      3D 预览框、按行滚动 `VabSession.SidebarScrollRow` + 右侧滚动条；卡片内不写文字，右键弹信息框
      `VabSession.SidebarInfoIndex/InfoPos` + `BuildPartInfo/DrawSidebarInfo`：大预览、名称、几何/质量、简介 `PartDefinition.Description`
      （cfg `description`）、模块标题与摘要 `PartInspector.DescribeModule`）+ 右上 `LOAD / SAVE / LAUNCH / EXIT VAB`（`LoadRect/SaveRect/LaunchRect/ExitRect`，
      `IsOverTopButtons`）+ 底部操作提示 + ESC 的 `VAB MENU`（RESUME / EXIT TO GAME）。`VabSession.Status` 显示
      保存/读取结果。布局函数同时供绘制和命中测试使用；不要改成 ImGui 窗口。UI 文案必须纯 ASCII。
      ⚠️ **图标框必须“挖空”底色**：draw list 不能擦除 —— `DrawSidebar` 的竖栏底色按可见行拆成条带绕开每个卡片方格，
      信息框底色也拆成预览框外的四块。只挖卡片不挖竖栏底色，图标会被 235 alpha 的底色盖成近黑。
      **对称与角度面板在零件栏底部**（`BuildSidebarTools`：SYM -/SYM n/+、CENTER ROOT|PART、PICK、ANGLE），顶部工具条只剩
      MOVE [1] / ROTATE [2] / WITH PARTS；快捷键 1=MOVE、2=ROTATE（`HandleKey` 的 `vabActive` 分支，同键再按关闭）。
    - 交互（`VabSession` + Program 的 VAB 整帧分支）：
      - **点击-跟随-再点击放置**：零件栏点击 → `OnSidebarPartPressed`（`ClickSidebarPart`）：**场景为空时第一个零件直接悬浮放在房间中心**（不进入携带），非空才 `BeginCarry`；画布空手点击已放部件 →
        `TryPickUpPart` 拿起整棵子树。**没有按住拖动/松手放置**（旧 `CarryPressHeld` 已删）。
      - 携带中每帧（鼠标在画布上）：`TrySnapCarryByRay` 先找射线附近（≤0.9 m）的空闲节点并吸上去，否则按
        `RaycastDetailed` 命中区域（端帽/上下 28% → 节点，带失败改试另一节点；中段侧壁 → 表面侧贴）；没吸附成功时用鼠标射线与
        过焦点、垂直相机朝向的平面求交（`TryVabPlaneHit`）做自由预览。
      - 携带中左键点画布：`ConfirmCarry`（吸附 → 接节点；未吸附 → 自由放在光标位置，不连主装配体）；
        点右下删除区 **单击即删**（不再要求按住拖过去；主根/根部件同样可删）；右键 / ESC `CancelCarry`（拿起的部件还原原位；
        竖栏新件丢弃）。
      - 拖动空白处绕房间中心竖轴旋转（携带中/竖栏/退出按钮/部件上不转镜头）；滚轮 `Elevate` 上下、`Shift+滚轮`
        `Zoom`；**滚轮在零件栏上则滚动零件列表**（`ClampSidebarScroll`，行步进）。右键零件栏打开信息框（左键/ESC/点外面关闭，
        `VabPointerOverUi` 与 `overCanvas` 都要排除信息框面板）。`OnMouseButton/OnCursorPos/OnScroll/HandleKey` 都必须先分支 `vabActive`。
    - 渲染（`RenderExtract`）：`RegisterVabParts`（glTF 子网格或程序化圆柱，`--no-models` 可退）、
      `RegisterVabInterior`、`BeginVabFrame`、`AddVabRoom`、`AddVabPart`、`AddVabSidebarIcons`。
      **室内场景（2027-01-02）**：`Program` 在零件模型之后用 `GltfImporter.LoadShared`（空槽表）加载
      `data/models/vab-interior/vab-interior.gltf`（21 个材质对象 / 约 12.8 万三角 / 10 张贴图，本地资产不入库，
      由 `tools/blender/vab_interior.py` 用 Blender MCP 生成），`AddVabRoom` 有模型就画模型、模型缺失
      （`--no-models` 或文件不在）退回原来的 6 个朝内四边形白盒（顶点色区分面）。模型内容：96×72×135 m 与
      `VabRoom` 对齐——混凝土地面（整张 4096×3072 贴图烘焙：道路环线/斑马线/箭头/危险斜纹/中心十字与虚线圈/
      绿色人行道/排水沟/伸缩缝/油渍）＋ 3D 地面文字（BAY 1 / KEEP CLEAR / SLOW / STOP）、压型钢板墙面＋H 型钢柱/墙梁/
      格构墙柱、屋顶华伦桁架/檩条/高棚灯/风管/消防红管/电缆桥架、两侧 6 层钢工作平台看台（黄色护栏、格栅梯塔
      在平台缺口里折返）、东墙（x=+48）看台 +y 端外侧的货运电梯（井道 x 44.55…47.48 / y 6.72…10.02，门朝 −y 对看台尽头，
      地面 + 6 层共 7 站；混凝土基座、三面深色玻璃幕墙 + 背面 galv 实板、檐口/楼板、100.25–103.30 机房 + 屋顶通风筒/
      空调机组/红色障碍灯、每站门框/楼层号 1…7/厅灯/呼梯盒、`FREIGHT LIFT` `3000 kg` 招牌、黄黑警示垫、停在 1 层
      开着门的轿厢、6 层 galv 平台桥 + 黄护栏；常量 `ELV_*` + `build_elevator()`，看台 +y 端东侧护栏在 44.72 处留口）、
      顶部双梁桥式龙门吊（轨道梁、端梁走轮、主梁加劲肋、检修走道、小车/卷扬/电机、
      钢丝绳、吊钩组与吊钩、悬挂操作室、"SWL 250 t" 字样）、y=+36 墙上的巨型提升门（HIGH BAY 1，6 层门板×2 扇、
      提门导轮与钢丝绳）、x=−48 西墙上悬挂的虚构 TSP 占位旗（白底黑图案扁平图标：星球 + 紧贴其右侧竖直向上的火箭，
      尾迹从喷口螺旋绕星球一周；`TSP` 字标；Achieve Bold / OFL 1.1 字体 `tools/blender/fonts/Achieve-Bold.ttf`；
      褶皱布面，双面材质）、y=−36 控制室墙（观察窗带、夹层走道＋
      两段直梯、机柜、EXIT 门、立体字）与地面道具（锥桶、工具柜、油桶、气瓶架、托盘木箱、工作台、剪叉升降机、
      电缆盘、移动台阶、灭火器箱）。
      ⚠️ 材质因子：Blender 导出的 `VabMetal*` 共享同一套 metal 贴图，`baseColorFactor` 染色由 exporter 写出，
      `metallicFactor/roughnessFactor` 由 `patch_gltf_materials` 补写且**必须 ≤1**（`Brutal.Gltf` 校验 >1 直接抛
      `ArgumentOutOfRangeException`）；flag 必须 `doubleSided`。
      灯光：`_vabLights` 扩到 8 槽——6 盏室内点光（[0] 高空主灯 (0,104,0) 16000、[1][2] 中层两侧 (−24/24,48,±20) 5200、
      [3][4][5] 低位地面补光 4200/3200）+ 保留槽 [6]/[7]（恒为 `Light.Point` 零强度灯；图标已改 Unlit 材质，不再补光）。
      `VabExposure = 0.36`、`VabAmbient = 0.17`（白盒时期是 0.42 / 0.20）。
      **竖栏图标/信息框预览直接用零件 3D 模型**：`AddVabSidebarIcons` 把模型放在相机前方固定深度（0.9 m）的
      相机空间位置，屏幕投影落在 `VabUi`（`FillIconSlots`/`ItemRect`/`ItemIconRect`）留出的透明方框里（自适应缩放、微俯 + 绕竖轴侧转）；
      背后垫一块深色底板（`_vabIconBackdropMesh`，深 1.06 m）防透出房间。**图标/信息框预览材质用 `Material.Unlit=true`**
      （`MaterialFlags` bit 6）：片元跳过全部灯光/环境光，改用相机空间法线 + 固定棚灯（`ShaderSources.cs`），所以镜头
      怎么转、房间灯怎么照，图标打光都不变（曾用相机随身点光补光，仍会被房间灯随视角影响，已删）。网格/贴图仍是同一套模型。
      ⚠️ **`_vabLights` 里未用的槽必须是 `Light.Point(default, default, 0, 1)`，不能是 `default`**：`default(Light)`
        的 `Type` 是 `Directional`，会被渲染器当成太阳方向光去算级联阴影，零方向 `float3.Normalize` 直接除零
        （菜单打开跳过图标时必现 `DivideByZeroException`）。
      ⚠️ **不要给 VAB 加方向光**：无方向光时太阳级联阴影不跑、IBL 昼夜因子=0；室内用点光 + `VabAmbient`。
      `BeginFrame` 必须恢复游戏的光照/曝光（`_scene.Lights = _lights`、`Exposure`、`Ambient`、阴影开关），
      否则从 VAB 退回游戏后场景用错灯光。
    - 菜单流向：暂停菜单新增 `ENTER VAB`（`DrawPauseMenu(..., ref bool enterVab, ...)`）→ `vabActive=true`、
      `menuOpen=false`、`paused=true`；主循环在最小化恢复之后走独立整帧分支（跳过游戏仿真/相机，自己
      `BeginUiFrame` → VAB 交互和 `VabUi.Draw` → `extract.BeginVabFrame/AddVabRoom/AddVabPart/AddVabSidebarIcons`
      → `EndUiFrame` → `Host.Draw` → 截图/帧数退出 → `continue`）。退出按钮 / 菜单 `EXIT TO GAME` → `vabActive=false`、
      `menuOpen=true`、`paused=true`（回到暂停菜单，游戏保持冻结）。
    - SAVE / LOAD / LAUNCH（Program）：`SaveVabCraft()` 只在非空且未携带时 `SaveCraft(saves/tulsat-1.craft)`；
      `LAUNCH` 保存后置 `launchRequested`，VAB 分支末尾调本地函数 `LaunchVabCraft()`（定义在 `extract` 创建之后）：
      用 `ExportLayout → VesselAssembly.FromLayout` 造新装配体、新建 `Vessel`、`extract.RegisterVessel` 重注册网格、
      重置 simTime/warp/暂停/菜单/输入/相机焦点、`PlaceOnSurface` 放到母星阳面地面、重建 Bepu 求解器，
      然后 `vabActive=false` 下一帧直接进飞行视图。`--craft <file>` 在启动时用 `VesselCraftFile.LoadAssembly` 加载。
      `--vab` 启动即进 VAB；`--vab-demo` 按节点堆好整船（发动机→贮箱→控制舱→头锥）悬浮目检；`--vab-side-demo`
      额外侧贴一个贮箱；`--vab-menu` 启动即开 VAB 菜单；`--vab-test` 自检（配 `--frames 100`，日志 `[vab-test] PASS`）；
      `--vab-launch-test` 堆船 → 保存 → LAUNCH 切飞行（配 `--frames 90`，日志 `[vab-launch]`）。
  - **分级 / 分级编辑（2026-12-31）**：
    - 模块：`DecouplerModule`（`name = decoupler`，`ejectionForce`）已挂到 `separator.cfg`/`hot_separator.cfg`/`side_separator.cfg`；
      触发时 `VesselStaging` 记 `IsDecouplerFired(partIndex)`，实际拆分见下一条"分离"。
    - **分离（`VesselSeparation.Split`）**：以分离环为界，中心高于分离环的相邻部件所在子树脱出（堆叠分离环上方那一级）；
      **径向/侧向分离器（`Attach == Surface` 或 `!HasStackNodes`）永远只切它的子部件（外侧助推器）**，不能按 Y 高度找上方邻居
      （芯级/助推器中心常比侧分离器高，会把父件甚至助推器当上方邻居切错边）；分离环本体留在原船一半。两半用
      `VesselAssembly.FromLayout` 按子集重建（局部原点各自归零到最低点，X/Z 保留），推进剂按各自贮箱容量比例分配，
      方向 = 脱出半湿质心 − 剩余半湿质心，冲量 = `ejectionForce × VesselSeparation.PushDuration(0.25 s)`，
      相对速度 = 冲量 × (1/m1 + 1/m2)。`SeparationResult.PreferDetachedForControl`：仅当剩余半无控制模块而脱出半有
      （`VesselAssembly.IsCommandable`）时切到脱出半。分级状态用 `VesselStaging.FromAssembly(assembly, engineActive,
      decouplerFired)` 继承：已生效动作不占未来级。Viewer `SeparateFiredDecouplers` 在空格/`--burn` 触发后调用：
      两半继承湿质心位置/速度/姿态/角速度（`Vessel.SetFlightState`），`extract.RegisterVessel` 重注册网格，
      脱出半加入 `fleet`（Id `原Id-sepN`），必要时 `ActivateVessel`；`--sep-test` 自检（配 `--orbit --craft data/crafts/two-stage.craft`）。
      ⚠️ **刚分离的两半必须互不碰撞**：分离瞬间两半碰撞体仍嵌在一起（罩子套着发动机、分离环贴着发动机底面），
      若立即互相碰撞会被 Bepu 按重叠接触"焊"住分不开（日志表现：碰撞域含两半+第三船时永不 release）。Viewer 的
      `separationImmunity` 记录该成员对，`TryActivateCollisionWorld`/warp 1x 锁跳过它们，建好的域用
      `VesselCollisionWorld.IgnorePair(a,b)`（窄相 `AllowContactGeneration` 按 body→vessel 过滤，引用类型 `PairFilter` 共享）
      屏蔽这一对（不影响第三船正常碰撞）；免疫到 15 s 或包围球间隙 > 4 m 解除。`--sep-test-wait-collision` 配
      `--collision-test` 可回归"碰撞域内分离"。
    - **级间段罩（`Interstage.cs` / `PartShape.Interstage`）**：`VesselAssembly.FromLayout` 自动给"正下方紧贴分离环（中心低于发动机
      且接触面 ≤0.12 m）的发动机"加一个零干质量合成零件（`tsp-interstage-auto`，`Stage=-1`，挂在分离环下）：
      外半径 = max(发动机最大半径, 上级半径)（与 3 m 级齐平不凸出）、内半径 = 发动机模块 `nozzleExitRadius` + 0.02
      （3 m 发动机 1.22，最小壁厚 0.04），轴向 = 发动机全长（小缝时补到上级底面）。
      规则唯一来源 `InterstageRules.Compute`；VAB 预览用 `VabCraft.GetInterstages()` + `RenderExtract.AddVabInterstage`。
      渲染走 `ProceduralMesh.HollowCylinder`（`BuildMeshes` 外壁/内壁/上下环面；无 glTF 模型走程序化网格路径）；
      碰撞在 `PartCompoundShape` 里用 12 块切向薄盒子绕轴拼空心环（不是实心圆柱）；`VehicleGeometry.FromAssembly` 跳过它
      （避免与发动机同轴向区间破坏气动柱）；`VesselSeparation` 切边时排除它，拆完按"罩子跟分离环走"用
      `FromLayoutCore(..., generateInterstages:false)` + `AppendGeneratedPart` 原样搬进含分离环的那一半（两半都可能带罩子）。
    - **镜头过渡**：`ActivateVessel` 在 `flightView && hasLastFrameCamera` 时记录 `lastFrameCamera.Eye - lastFrameVesselWorld`
      （必须相对旧船取，直接减新船当前世界位置会把轨道帧间位移算进去）并在主循环用 `ViewerCamera.Interpolate` 做 0.65 s
      smoothstep；`lastFrameCamera/lastFrameVesselWorld` 每帧在相机算完后存。
    - **VAB 建造工具（2027-01-01）**：`VabCraft` 新增 `SymmetryCount`(1..10)/`SetSymmetryCount`、`CustomSymmetryCenter`/`SymmetryCenter`/
      `SetSymmetryCenterToPart`/`SetSymmetryCenterToRoot`、`SurfaceAngleSnapDegrees`(默认 15，0=free，`SetSurfaceAngleSnapDegrees`；
      `TrySurfaceSnap` 里绕目标轴四舍五入步长)、`GetPartResources`/`SetPartResource`（Node.ResourceLoads 按 ResourceType 存装填量，
      全满时归 null；`ExportLayout`/`CraftPart.Resources` 写 `lh2/lox/ec` 键，`FromLayout` 读回；`PartInstance.ResourceLoads` →
      `VesselResources` 按部件自定义装填，`Vessel.PropellantMass = Resources.TotalAmount`）、`SelectedPart`/`SelectPart`/`TranslateSelected`/
      `RotateSelectedYaw`（带房间边界钳制；includeConnected=false 时旋转绕父轴，根绕对称轴）、`CarriedFromScene`/`DeleteCarried`
      （不还原直接删子树）。`ConfirmCarry` 按 copies 旋转复制整棵携带子树（越界/节点被占 → 整组拒绝保持携带）。
      **对称组（`Node.SymmetryGroup/Index/Count`）**：同组节点是同部件的 N 份副本。`ConfirmCarry` 份数：**悬空自由放置
      （attached=false）永远 copies=1**；贴对称组成员 → 用父组份数并对齐到每个父副本（子组与父组序号对应，堆叠/侧贴都同步生成）；
      连到非对称件时用 `_carrySymmetryCount`（从对称组拿起）或当前 `SymmetryCount`；
      旋转后与主件重合（轴线堆叠）退化单件不建组。`TryPickUpPart` 拿组内任一份 → 整组（各自子树）移出场景并快照，
      `_carrySymmetryCount=N`，`GetCarriedSymmetryGhosts` 预览其余副本；取消整组还原 / 删除整组删除。
      `TranslateSelected`/`RotateSelected`/`SetPartResource`/`MovePartStage` 按 `GetSymmetryGroup(selected)` 整组同步；`IsSelectedGroupMember` 供整组高亮。
      ⚠️ 2027-01-02 一度误改为"只动选中件"，被总师立即否决（对称组必须能一起动，见 decision-log §70/§71）——勿再删对称变换。
      **部件姿态（2027-01-01）**：`Node.Orientation`（`Quat`，Identity=竖直）、`VabPartPlacement.Rotation`+`EffectiveRotation`+
      `CenterPoint`/`BottomPoint`；对称副本生成时姿态带方位朝向 `YawQuat(angle)*carried.Orientation`（`YawQuat(a)=Quat.FromAxisAngle(UnitY,-a)`
      与旋转同向）；`RaycastDetailed` 把射线转进部件局部系求圆柱（倾斜也能点中）；边界用 `HalfExtents`（倾斜圆柱 AABB）+`OrientedFits`；
      `ExportLayout`/`FromLayout`/`VesselCraftFile` 存 `rot = x y z w`（Identity 不写，读回 default 保持记录相等）。
      **对称组持久化（2027-01-01）**：`CraftPart` 带 `SymmetryGroup/SymmetryIndex/SymmetryCount`，craft 写 `symGroup/symIndex/symCount`
      （非对称件不写）；`VabCraft.LoadCraft` 保留 `_nextSymmetryGroup`。旧存档没有这些键 → `FromLayout` 走
      `InferLegacySymmetryGroups` 按几何重建：同 PartId/连接方式/高度/到根轴半径、角度均匀（±0.05 rad）的环成组，
      父件须同一或本身同组（镜像子件环）。⚠️ 否则载入后 MOVE/ROTATE 只动一份、同组副本留在原位，看起来就是"重影"。
      `RotateSelected(VabAxis, angle, includeConnected)` 是**绕选中件自身几何中心改姿态**（部件会真正倾斜）：主轴 X/Z 右手正向、Y 取 −Y
      与轴环同向；`includeConnected` 子树绕该中心刚性转并同步姿态；对称组用共轭 `R_y(δ)·旋转·R_y(−δ)` 乘到各自姿态、位置各自绕自身中心，
      旋转后姿态保持 `Qsym(δ)·主副本姿态`。`TranslateSelected` 把位移换算到选中副本局部系（`δ_k=θ_k−θ0` 绕对称轴），每份副本按方位角
      旋转位移（`R_y(δ_k)·delta`），边界统一 `tMax` 收缩。**不要**把同一世界位移/同一世界轴旋转直接套给所有副本（对称环会歪/中心甩离轴）。
      Viewer `VabUi`：顶部工具条（MOVE [1] / ROTATE [2] / WITH PARTS；对称与角度工具 SYM± / CENTER / PICK / ANGLE 循环 0,5,15,30,45 在零件栏底部）、
      右下删除区（`DeleteZone`）、部件右键资源菜单（`BuildPartMenu` 布局 + 条内拖动改装填）。**平移/旋转是三轴手柄**（不是抓在手上拖）：
      `Program.TryBuildVabGizmo` 把选中部件（**移动与旋转都取部件自身几何中心** `Cx,Cy,Cz`）投影成 `VabGizmoView`——MOVE 是 X/Y/Z 三根箭头
      （`AxisEnds/AxisValid`），ROTATE 是三个 44 段轴环（`Rings`）；`HitVabGizmo` 屏幕距离命中（线 11px / 环 8.5px × scale）。
      `VabSession.GizmoAxis(-1/0/1/2)/GizmoRotate/GizmoLastValue`：MOVE 用 `TryVabAxisParam`（射线与轴线最近点参数差）→
      `TranslateSelected(axisDir*delta)`；ROTATE 用 `TryVabAxisAngle`（射线与垂直该轴平面交点角度差）→ `RotateSelected((VabAxis)axis, delta)`。
      点部件只选中不拖、点空白保持选中（拖空白是转视角）；`VabUi.DrawGizmo` 画箭头/轴环/轴字母（X 红 Y 绿 Z 蓝，悬停/拖动变亮）；
      手柄在建好 `VabCameraNow` 之后重建，拖动后箭头跟着部件走。**旋转环中心 = 选中部件自身几何中心**（与移动箭头同一中心），
      Core `RotateSelected` 绕该中心改姿态；不要再改回父部件中心当支点（总师反馈"中心对不准"）。
      拖拽起始前必须 `TryVabAxisParam`（denom < 0.03*a 视为视线平行失败）或 `TryVabAxisAngle` 成功才进 `GizmoAxis`。
      **旋转支点不都是几何中心**：`VabCraft.RotationPivotLocal`——头锥绕底面中心、发动机（Shape=Cone）绕顶面中心、其余绕自身中心；
      `RotateSelected` 与 `TryBuildVabGizmo` 的 ROTATE 轴环中心共用 `RotationPivotPoint`（MOVE 箭头仍在几何中心）。
      ROTATE 拖动按累计原始角 `GizmoRotationRaw` 经 `VabCraft.SnapRotationAngle(step=SurfaceAngleSnapDegrees)` 吸附，再以
      `GizmoAppliedAngle` 差分施加（0=自由）；`ANGLE` 按钮左键正向循环、右键反向（`CycleAngleSnap`）。
      **Alt+左键**：`Craft.TryCarryCopy` 复制部件及全部子部件进入携带（原件留在原地，`CarriedFromScene=false`，取消/删除只丢复制件）。
      `ANGLE` 右键反向只在零件栏底部按钮上（右键分支先判 `BuildSidebarTools(host.Height, uiScale).Angle`）。
      ⚠️ **MOVE 拖拽的轴心必须在按下那一帧固定**（`VabSession.GizmoPivotX/Y/Z` + `GizmoStartParam/GizmoAppliedParam/GizmoHasPivot`）；
      每帧用部件当前位置重算轴心会让 `param` 与位移互相追逐、部件在两点间逐帧乒乓（"两个透明同类物"的真相，decision-log §72）。
      拖动期间还要用按下帧冻结的手柄尺寸 `VabSession.GizmoSize`（`TryBuildVabGizmo(..., fixedSize)`）：否则部件沿轴靠近/远离相机时
      箭头长度重算、抓点漂离光标（decision-log §73）。
      ⚠️ `GizmoAppliedParam` 记录的是**已施加位移（m）**，按下帧必须置 **0**；填成 `startParam` 会让按下帧立刻把部件
      反向跳 startParam（抓箭头尖端 ≈ 4.7 m ≈ 144 px 的固定偏移，decision-log §74）。
      **相机拖拽与工具互斥**：`OnMouseButton` 按下只在 `!menuOpen && !IsCarrying && !VabPointerOverUi && !VabPointerHitsGizmo &&
      !VabPointerHitsPart` 才令 `dragging=true`（`VabPointerOverUi` 覆盖竖栏/顶栏/工具条/分级/删除区/资源菜单）；`OnCursorPos`
      另加 `vab.GizmoAxis < 0` 才算相机轨道。曾因手柄箭头伸在空白处，一拖箭头相机就一起转、旋转环角度乱跳。
      **VAB 光照**：要均匀——`VabAmbient=0.72` 为主（房间材质 0.58/0.60/0.63）、主光挪到 y≈92 强度 ~900（**别再放 112 贴天花板**，
      会把天花板打爆）、建造区 4 盏短距工作灯（650–800，range 34–36）；`VabExposure=0.50`。竖栏图标补光必须放 `_vabLights[5]/[6]`
      （相机空间固定）且压过房间光；VAB 放置件与图标共用低金属度材质副本（无 IBL 时原高金属度材质背光全黑）。
      `AddVabPart(..., orientation)` 用 `Quat` 旋转模型基（up=`orientation.Rotate(UnitY)`、forward=`orientation.Rotate(UnitZ)`，位置传
      `BottomPoint`）；携带件也带姿态；**不要画对称副本虚影预览**（不透明副本会被当成平移时的"重影"，Program 已去掉该绘制）。
      `--vab-tools-test` 自检（帧 18 绕 Z 旋转一次验证倾斜）。
      **飞行侧姿态沿用**：`CraftPart.Rotation → PartInstance.Orientation/EffectiveOrientation/Axis`；`VesselAssembly.FromLayoutCore`
      最低点/`Length` 用 `VerticalHalfExtent`；`EngineMount.Orientation/ThrustAxis`（喷口 = 中心 − 轴×半长，推力沿 `ThrustAxis`，
      `Vessel.AccumulateEngineThrust` 与 `RenderExtract.SetVesselPlume` 同口径）；`BuildMeshes` 程序化网格按姿态旋转再平移到轴底基准点；
      `PartCompoundShape` 各形状 pose 带姿态（凸包 `hullCenter` 与级间段圆环偏移也要旋转）；`InertiaTensor.FromAssembly` 自身惯量
      `It·1+(Ia−It)·a aᵀ`；`LandingGear` 环心沿轴取站、圆环在垂直平面（姿态 u/v）；`VesselSeparation.BuildHalf/AppendPreservedInterstages`
      透传姿态；`RenderExtract.RegisterVessel` 存 `PartLocalMatrices[i]=ModelMatrix(partBase, up, forward)`（glTF `placement=PartLocalMatrices[i]*model`）。
      **尾焰上限**：`Scene.MaxPlumes = 50`（原 8→16，按总师要求 50；不足时后续发动机被截断无尾焰/无喷口辉光，推力本身不受影响）。
    - **部件右键菜单 / 高亮（2027-01-01）**：Core `PartPicker.Pick(assembly, originLocal, directionLocal, out distance)` 在船体局部坐标里与每个零件轴向圆柱（半径 = max(直径,顶径)/2、长 = Length，含端盖）求交取最近；Viewer `PickPartAtScreen` 用与 `ModelMatrix` 同一套姿态轴（y=shipAxis、z=去掉 y 分量的 rollAxis、x=y×z）把相机射线转进局部系。飞行视图（`ImGui.GetIO().WantCaptureMouse == false`）右键命中当前受控船部件 → `partMenuIndex/partMenuVesselId/partMenuPos`，`DrawPartMenu` 用 `PartInspector.Inspect(assembly, index, vessel)`（Core，字段文本 ASCII）画面板；右键空白/左键点外面/Close/切船/切地图/暂停菜单都清空。高亮走 `RenderExtract.AddVessel(..., highlightedPart)`：该部件所有子网格改用 `_highlightMaterial`（亮黄 BaseColor + Emissive，覆盖原材质/贴图，`LastHighlightedPart` 记录 primary 船实际高亮下标供自检），非主船/非飞行视图传 -1。`--part-menu-test` 自检。
    - **资源系统（2027-01-01）**：旧设计只有飞船上的单一 `PropellantMass` 标量（贮箱只汇总容量），没有按部件/按资源状态；
      现在 `Parts/ResourceSystem.cs` 定义 `ResourceType.LiquidHydrogen/LiquidOxygen` 与 `ResourceCatalog`（液氢:液氧 = 1:6，
      `ResourceDefinition.ConfigKey` = `liquidHydrogen`/`liquidOxygen`）；`TankModule` 持有各资源容量（cfg 显式键优先，
      未写按 1:6 拆 `capacity`，两者之和必须等于 `capacity`）。`Vessels/VesselResources.cs` 持有每部件每资源容量/存量：
      构造时按总加注量均匀填充（部分加注保持 1:6），`Consume` 按混合比并从各贮箱按存量比例扣减，最后 <1e-6 kg 清账；
      `Vessel.Resources` 由构造函数建立，`ConsumePropellant` 统一扣推进剂并把 `PropellantMass` 直接同步为
      `Resources.TotalAmount`（**勿再逐次做 PropellantMass-=实测值**，浮点残差 3e-9 会让引擎卡在 Burning、烧完不关机）。
      菜单：`PartInspector` 带 `Resources`（`PartResourceState`：Type/Amount/Capacity），Viewer `DrawResourceBar` 在 `[TANK]`
      模块下画推进剂进度条（LH2 浅蓝 / LOX 深蓝，条上居中写 `LH2 214.3 / 214.3 kg`），在 `[BATTERY]` 下画电能条（黄色，`EC 500.0 / 500.0`）。
      **分离器资源隔离**：`VesselResources.BuildSegments` 用并查集按 `DecouplerModule` 切资源段（分离环本身 `SegmentOf = -1`；
      父/子经过分离环不连通）；`ConsumeInSegment` 只扣该段的推进剂；`Vessel.IsEngineFed(partIndex)` 判所在段**按混合比是否还凑得齐所有推进剂组分**（`UsablePropellantInSegment = min_r(amount_r/share_r)`；只判总量会让液氢烧光后靠剩余液氧"无限燃烧"且不扣任何推进剂，decision-log §75），
      `Thrust`/`ExhaustVelocity`/`MassFlowRate`/`AccumulateEngineThrust`/gimbal arm/Viewer 羽流 全部按 `IsEngineFed` 过滤
      （没油那段的发动机停推、不喷）；`ConsumeEnginePropellant` 按激活且供油的发动机推力权重分到各段取油（新增引擎燃烧
      路径必须用它，别用全局 `ConsumePropellant`；后者只留给 RCS / `ApplyImpulse`）。`VesselSeparation.Split(..., VesselResources?)`
      传旧船账本时按各部件实际存量分两半推进剂（不传仍按容量比例，旧测试用）。**电能**：`ResourceType.ElectricCharge`
      （ConfigKey `electricCharge`）；`BatteryModule.capacity` 计入 `VesselResources`（初始加满、不计入 `TotalAmount`/`PropellantMass`）；
      `control.cfg` 加了内置 `battery` 500 EC；`DrawResourceBar` 对非推进剂资源不写单位 kg；进度条高 15 px（`15f*scale`，字号 11.5）别调回 22。
      **动量轮耗电**：`IntegrateAttitude` 里 `ReactionWheels.Spin` 后调 `DrainReactionWheelElectricCharge`：按
      `|wheelTorque|/(wheelMax·√3)` 负载 × `Assembly.Modules` 里所有 `ReactionWheelModule.PowerDraw` 之和 ×
      `Vessel.ReactionWheelEcPerWattSecond = 1e-4` × dt 调 `VesselResources.ConsumeElectricCharge`（满力矩 400W ≈ 0.04 EC/s，不动不耗；
      目前只扣电，不因 EC=0 禁用轮子）。**部件菜单交互**：`DrawPartMenu(..., ref menuPos, ref pinned, placeAtMenuPos, ...)`——
      标题是 `InvisibleButton` 拖动手柄（`NoMove` 下手动 `SetWindowPos`，位置写回 `menuPos`），`placeAtMenuPos` 只在刚打开时把窗口放到鼠标旁
      （`partMenuNeedsPos`）；`Pin` 后点外面不关闭（`partMenuPinned`，切船/切地图/暂停/Close 清掉）；`Details` 与各模块 `parameters`
      用 `CollapsingHeader`（`PushID(module.Title.GetHashCode(StringComparison.Ordinal))` 跨部件记住展开态），`Active`/`Fueled (this stage)`/`Fired`
      状态字段常驻。
    - **目标参考系 / 地图右键菜单**：`targetMember`/`targetBody` 互斥；`speedFrame` 0=SURFACE 1=ORBIT 2=TARGET
      （无目标时 DrawHud 自动回退，点击速度读数按 2/3 种循环）；TARGET 相对速度 = 船绝对世界速度 − 目标绝对世界速度，
      导航球速度标记同步用该向量；**SAS 参考系必须与速度口径同步**：`speedFrame==2 && HasTarget` → `SasFrame=Target` 且
      Viewer 每帧写 `vessel.SasTargetRelativeVelocity`（与 HUD 同一表达式），Core `ResolveSasTargetDirection` 用该矢量算
      Prograde/Normal/Radial；`SasMode.Target/AntiTarget` 用 Viewer 每帧写入的 `vessel.SasTargetDirection`
      （本船→目标，没目标时 Clear 会强制回 Hold；SAS 按钮栏 5 行含 Target/Anti-Target，无目标禁用）。`DrawVesselMapOverlay` 左右键点击标记都弹
      `##vessel_menu`（Control / Set Target|Clear Target / Close）；`DrawBodyMapOverlay` 右键星球经 `PickBodyAtScreen`
      （鼠标射线与天体球求交取最近命中）弹 `##body_menu`（Set Target|Clear Target / Focus / Close）；`--target-test` 自检。
    - `StageRules`（`VesselStaging.cs`）：默认级号 = 全船分离环数 − 该部件祖先链上的分离环数，再按数值升序规范化成
      0..k-1（0 最先触发）；只有带 engine/decoupler 模块的部件参与分级，其它 `PartInstance.Stage = -1`。
      显式 `CraftPart.Stage >= 0` 覆盖自动值；craft 文件写 `stage = n`（旧存档缺省 -1 → 自动推导）。
    - `VesselStaging`：`FromAssembly(assembly)` 按 `PartInstance.Stage` 建 `StageGroup`；`ActivateNextStage()` 逐级激活
      发动机（`IsEngineActive`）并触发分离环（`IsDecouplerFired`），返回本级 `StageAction(PartIndex, Kind, PartId, DisplayName)`。
    - `Vessel` 可选构造参数 `staging`：**不传 = 旧行为**（`Staging == null`，所有发动机默认可用；全部旧单测依赖这个）。
      Viewer 为每个船传 `VesselStaging.FromAssembly(assembly)`：未触发所在级时 `Thrust == 0`（`Thrust`、`ExhaustVelocity`、
      `MassFlowRate` 改为按已激活发动机实时汇总，`RatedThrust` 保留额定总推力）；`AccumulateEngineThrust`、
      `RenderExtract.SetVesselPlume` 跳过未激活发动机；`TryBeginManualThrust` 因 `Thrust == 0` 自动拒绝点火。
      碰撞域的 `StepCollisionPhysics` 用同一套属性，所以域内也受分级门控。
    - VAB：`VabCraft.GetStageGroups()` / `MovePartStage(partIndex, direction)`（+1 = 更晚/界面 `^`，-1 = 更早/界面 `v`；
      首次调整 `MaterializeStaging()` 把自动级号写成显式；空级删除并重排；已有显式分级时新放部件进最后一级）。
      `VabUi.DrawStaging/IsOverStaging/HitStagingButton` 右侧面板（背景 drawlist、`STAGE 1` 在最下面、按动作给 `^`/`v` 按钮，
      `BuildStagingLayout` 同时供绘制与命中）；Program 点击命中时 `overCanvas` 要排除 `overStaging`。`ExportLayout`/`FromLayout`
      透传 `Stage`，`SaveCraft`/`LoadCraft` 因此保留手动分级。
    - 飞行输入：`Space` 此前未绑定；现设 `stageRequested`（`ClearHeldInput` 要清），仅在 `!paused && !menuOpen` 的输入块消费：
      `vessel.ActivateNextStage()` → 日志 `[stage] fired stage=...` + `ui.Say`。`--burn` 调试参数会在需要时自动
      `ActivateNextStage` 直到有发动机可用（免去调试时按空格）。`--stage-test`（`--orbit --frames 80`）验证触发前推力 0、
      触发后 60000 N + 点火耗推进剂，日志 `[stage-test] PASS`。
    - HUD：`DrawStagingHud` 用**前景 drawlist**、放在 `x = 430*scale`（TSP 面板宽 404*scale 且常占满整列，用背景 drawlist
      会被面板整个盖住——踩过）；只画未触发的级，最下面 = 下一次触发的级（与 VAB 同序），触发后剩余级上移。
    - ⚠️ `--vab-launch-test`/`--vab-test` 会写 `saves/tulsat-1.craft`（默认路径），跑之前先备份用户存档。
  - **多航天器 / 舰队（2026-12-30）**：
    - Viewer 侧 `FleetMember` 列表（`fleet`，`activeMember` 指向唯一受控船）；`vessel` / `assembly` 仍是"当前受控船"的
      局部变量，切换时由 `ActivateVessel(target)` 一起重绑：停用旧船的 `ContactSolver` / `bepuWorld`、清零油门、清输入、
      切换地形 `terrainBody/terrainSurface/LodState/Cache`、`AttachSurface`、`focus=Body`、重置 `lastGroundState`/`ui.Plan`。
      非受控船每帧 `SyncTo(system, simTime)` 走解析轨道（贴地或挂求解器的冻结不推）；输入/节点/姿态只作用于 `vessel`。
    - 开局第二艘 `tunar-1`（`Tunar Relay`）= `VesselAssembly.Default()`（`--fleet-craft <文件>` 时改为该存档，且主船也一起换；`--craft` 仍只改主船），Tunar 120 km 圆轨（a=914.7 km、i≈0.25 rad）；
      VAB `LAUNCH` 替换 `fleet` 中 `tulsat-1` 条目并切为受控（保留探针）。
    - `RenderExtract` 按 `vesselId` 维护 `VesselVisual` 字典（零件网格/偏移/LOD 记忆/外形采样/proxy/点火计时）；
      `RegisterVessel(id, assembly, models)`、`AddVessel(id, ..., primary)`（只有 primary 写阴影中心）、`SetVesselPlume`
      按船追加尾焰（≤`MaxPlumes`）、`SetReentryPlasma` 按船追加（≤`MaxPlasmas`）；飞行视图提取遍历全舰队。
    - 地图：所有船都画标记/轨道（非受控船浅蓝、keyPrefix=8+4*index）；`vesselMapMarkers` 记录屏幕坐标+遮挡；
      `FindVesselMarker` 命中检测；左键点标记弹 `##vessel_menu`（`Control` / `Close`），`Control` 设 `pendingVesselSwitch`，
      主循环在帧首 `PollEvents` 后调用 `ActivateVessel`。`--multi-test` 自检（配 `--frames 120`，日志 `[multi-test] ... PASS`）。
    - **船-船碰撞（2026-12-30，逐零件，已废除胶囊近似）**：`TSP.Core.Physics.PartCompoundShape` 从
      `BepuContactWorld.BuildCompoundShape` 抽出的逐零件复合碰撞体（每零件一个 Cylinder/FlatCylinder/ConvexHull，
      相对湿质心；**和地面接触同一套几何**）。`VesselCollisionWorld` 用 Bepu `Simulation` 建多个刚体（各自复合形状、
      真实质量/惯量、碰撞/摩擦/子步），无地面；船进域时 `Vessel.EnterCollisionPhysics()` 置 `CollisionPhysicsActive`
      并让 `SyncTo` 直接返回，`AdvanceTo(simTime)` 按 1/120 tick 步进并 `SetCollisionPhysicsState` 写回；
      离域时 `Vessel.ExitCollisionPhysics(time)` 用当前状态重拟合 `Orbit.FromStateVectors`。⚠️ `VesselCollisionWorld`
      构造时必须传**当前 `simTime`** 作初始 `_time`（漏传会让首帧 `AdvanceTo` 一次补走几百 tick，错过接触日志）。
      ⚠️ Bepu 的 `LastContactCount` 只反映最近 tick；Viewer 用累计 `ContactFrames` 增大判断"这一帧发生过接触"。
      宽相 `VesselCollisionProximity.PartGap` = **逐零件包围球**最小间隙（只决定压 warp）；启动精确求解用
      `HasApproachingParts`：间隙 ≤ margin 且某对零件的接近速度 > `ApproachSpeedThreshold=0.01 m/s`，
      **接近速度按零件接触点算** `v + ω×r`（含两船姿态角速度）——只看质心线速度会漏掉"两船无平动、只是姿态转到
      侧挂件扫到对方"。候选对必须同中心天体、解析滑行（`CanCollide`）；`ActivateMargin=2.5 m`、`ReleaseMargin=12 m`（迟滞）、
      `WarpClampGap=120 m`。Viewer：接触结束后 0.25 s 无接触才 `ReleaseVessels` 交回解析轨道（防接触流形闪断导致来回切换）；
      **碰撞域内可正常点火/姿态控制（2026-12-31）**：`SyncTo` 在 `CollisionPhysicsActive` 时直接返回（不再走解析轨道），
      所以点火/推进剂/姿控改由 `Vessel.StepCollisionPhysics(dt, out thrustWorld, out torqueWorld)` 在
      `VesselCollisionWorld.AdvanceTo` 每 tick 调：启动手动点火（`TryBeginManualThrust`）、按油门烧推进剂与
      `BurnRemainingDeltaV`/`BurnElapsedTime`、`RefreshMassDependentState`、`StepAttitude`（`CollisionPhysicsActive`
      时 `IntegrateAttitude` 只产 `_solverControlTorque` 不自行积分）；碰撞世界把世界推力以 `F·dt/m` 加到刚体线速度、
      控制力矩以角冲量施加，并在质量变化时 `SetLocalInertia`。`VesselCollisionProximity.CanCollide` 与
      `AddVessel` 不再排除 `IsBurning`（否则"先点火再靠近"的两船会互相穿过）。Viewer 仍跳过碰撞域内船的
      `StepAttitude`，由碰撞世界逐 tick 调用。回归 `VesselCollisionTests` 5 项 + 新增 2 项（域内手动点火推力/耗推进剂、
      域内姿态输入产生力矩）。
      非受控船也 `StepAttitude` 并跳过碰撞域内船的姿态积分；`--fleet-close <米>` 目检同屏，`--collision-test`（轴向 6 m/s，
      按装配体真实长度留 8 m 间隙）与 `--collision-test-side`（侧向 3 m/s，外侧侧挂件先碰、芯级留空；配 `--craft <文件>`
      让 Tunar Relay 复用同一复杂装配体）。回归 `VesselCollisionTests` 7 项：轴向对撞停止/防穿透+离域拟合、四侧挂复杂船
      侧撞停在 ~9 m（芯级不接触）、头锥旁放置小零件不误报（旧整船包络会误报）、纯自转扫掠的宽相触发与求解器接触/冲量。仍限制：只处理解析滑行阶段
      （点火/地面/大气局部飞行不走这个求解器）；跨天体 SOI 边界的碰撞不处理。
  - **Patched conic 轨迹**（`TSP.Core/Orbital/PatchedConicTrajectory.cs`）：`Predict(system, body, orbit, startTime,
    maxSegments, segmentsPerPatch)` 每段找"离开当前 SOI / 进入子天体 SOI"最早事件，在边界用
    `SoiTransition.ToParentFrame/ToChildFrame` 切参考系并接下一段。段数就是总段数（含当前段，默认 4）。
    - `SoiTransition.TimeToExit` 椭圆改成解析解；**起点恰在 SOI 边界朝内（刚进入子天体）不能判成"已离开"**，
      否则切进子天体后下一段立刻又退出，预测链原地自环（判据：r>SOI 或 贴边且 r·v≥0 才算已出界）。
    - `OrbitPolyline.FromOrbit(..., maxRadius: soi)`：双曲线按真实 SOI 半径截断（旧 `20×近点半径` 截断在
      Tulth SOI 处只到 6.2e7 m，远没到 4.22e8 m）；椭圆超过 SOI 时只保留入界→近点→出界弧段。
      根天体无有限 SOI，双曲线沿用 20×近点半径。显示轨迹时**首段画完整截断曲线**（椭圆闭合/双曲弧段），
      后续段按 `[StartTime, EndTime]` 时间弧采样（`TrajectorySegment.PointTimes` 保存每个顶点时刻）。
    - **显示位置 = 各段中心天体的当前位置（KSP 风格）**：`EmitPatchedTrajectory` 里后代段用
      `RelativePositionUnderAnchor(anchorBody, segment.Center, simTime)`（固定用当前时刻，不随顶点时间变化）：
      Tulth 段焦点严格在 Tulth 当前显示位置；Tunar 的飞掠双曲线整段刚性贴在 **Tunar 当前所在位置**；
      向上越过祖先 SOI（Tulth→Tolar）才把锚点切到该祖先当前位置。事件标记与 SOI 标记用同一偏移。
      （§33.1 曾按顶点时刻平移使 Tunar 段与前后 Tulth 段在 SOI 边界相接，但这样飞掠段会悬在 Tunar 未来位置、
      不贴当前 Tunar；现在按总师要求改成当前天体锚定，`PointTimes` 仍保留在 Core 里供连续性测试，不再用于显示位置。）
    - **SOI 进/出界点**（`OrbitMarkerKind.SoiEntry/SoiExit`，短标签 `Enter SOI` / `Exit SOI`，长标签带天体名）：
      只有中心有有限 SOI 且 `ClipRadius == SOI` 才有边界点。入界：段起点在 SOI 上（上一段 `EntersChild` 切入的新段，
      或首段是被 SOI 截断的双曲/越界椭圆，时间 `NaN` 显示 `already passed`）；出界：`EndsAtSoiExit` 且末点在 SOI 半径。
      段数上限截断在入界时，在父段末点补一个进入子天体 SOI 的标记。`OrbitMarkerInfo.Kind` 是 Viewer 自己的
      `OrbitMarkerKind`（0..3 与 `OrbitEventKind` 同序），新增 `Subject` 给 SOI 长标签用。
    - 子天体 SOI 进入检测：在父天体轨道上对每个子天体扫 `distance(orbit(t), child(t)) − child.SOI` 的最早
      正→负过零（1024 采样 + 二分），跳过刚离开的子天体避免边界自触发；根天体椭圆只扫一个周期。
    - 视图里节点预测同样走 `Predict`（`node.Time` 起、`node.PredictResult` 轨道）；落地时仍不画轨道。
  - **轨道事件标记**（`OrbitEvents`，`Core/Orbital/OrbitEvents.cs`）：Pe ν=0、Ap ν=π、AN ν=−ω、DN ν=π−ω
    （参考平面 XZ，法线 +Y；i≈0 不画 AN/DN，双曲线无 Ap）。标记在 `EmitPatchedTrajectory` 里登记到
    `OrbitMarkerSet`（Key = 轨迹前缀<<12 | 段号<<4 | 事件种类，最多 96 个）；`DrawOrbitMarkerOverlay` 在 ImGui
    帧里做悬停（11px 命中半径）和左键常驻（`Pinned` HashSet）。短标签按事件种类分四角，避免圆轨道/赤道轨道叠字。
    左侧面板飞船段显示 a/e/倾角/周期/近点/远点（高度）。
  - **地图视图镜头跟踪**：`F` 键或面板 `Track vessel` 按钮切换 `trackVessel`；打开瞬间用
    `SuggestedTrackDistance` 给一个能看全当前轨道/星球的视距；地图相机目标改为 `vesselWorld`，飞行视图本来就绕飞船。
    `trackVessel` 只在非飞行视图响应 F（避免飞行视图里按了却看不出来）。
  - **地图视图也显示 HUD**：`DrawHud`（高度/速度可点击切 AGL/ASL、SURFACE/ORBIT）、`NavBallRenderer`、
    `DrawSasButtons` 不再包在 `if (flightView)` 里；地图视图同样可看姿态并点 SAS 模式。
- **天体自转（2026-12-24 接入，`CelestialBody.RotationRate` / `RotationAngleAt`）**：
  - 周期：Tolar 25.4 天、Tulth 86400 s（赤道约 465 m/s）、Tunar = 公转周期（潮汐锁定）。自转轴固定世界 +Y；
    体固连系 t=0 与世界重合；`BodyToWorld = Ry(+θ)`（x'=cx+sz, z'=−sx+cz，+X 朝 −Z 东向），`WorldToBody = Ry(−θ)`；
    `SurfaceVelocityAt(r) = Ω×r = (ω·z, 0, −ω·x)`；世界方向查地形一律经 `DirectionToBody(direction, time)`。
  - **Vessel 的 `_position/_velocity/Attitude` 始终是惯性（相对天体中心）**；新增 `GroundVelocityAt(time) = v − Ω×r`。
    `PlaceOnSurface` 置惯性速度 `Ω×r`（贴地静止 = 相对地面 0）并把姿态角速度置为随转 `QᵀΩ`；
    `SetSurfaceVelocity` 语义是**相对地面**速度（自动叠 `Ω×r`）；`ProbeSurface`/`SurfaceRadiusAt`/`SurfaceNormalAt`
    接收世界方向/带时间参数，内部转体固连系采样。`SurfaceAltitudeAt(time)` 必须传 time（高度场随自转）。
  - **Bepu 求解器内部是体固连（随转）系**：地形网格在那里不动。Program 建/重建求解器统一走
    `RebuildSolverInBodyFrame`（世界位置/速度/姿态 → 体固连：位置 `R(−θ)r`、速度 `R(−θ)(v−Ω×r)`、
    姿态 `R(−θ)Q`）。Vessel 的 `StepSurfacePhysics` 求解器分支每步换算：重力/推力/控制力矩转进体固连系，
    重力附加 `−2Ω×v_rel − Ω×(Ω×r)`（科氏 + 离心），姿态相对角速度 `ω_rel = ω_inertial − QᵀΩ`；
    `Step` 后用新时刻 `t+dt` 的 θ 换回惯性（位置 `R(θ)p`、速度 `R(θ)v_rel + Ω×r`、姿态 `R(θ)Q_b`、
    角速度 `ω_rel_ship + Q⁻¹Ω`），再 `ApplySolverState`；`_clock` 必须在 `ApplySolverState` 之前更新。
    ⚠️ 测试里直接 `solver.Rebuild(...)` 传世界量的老写法只在天体不自转或 t=0/极点（`up=UnitY`）等价。
  - **自研弹簧路径**（`ContactSolver is null`）：接触点相对速度改为 `v_point − Ω×worldPoint` 再算法向/摩擦，
    地形采样仍走旋转感知的 `SurfaceRadiusAt/NormalAt(direction, _clock)`。赤道落地会先按 μ·g 滑行约 1 分钟
    才被地面带成共转——物理上正确，测试断言用 `GroundVelocityAt` 而不是惯性 `StateAt.Velocity`。
  - **渲染**：天体球与地形壳都是体固连网格，`RenderExtract.SpunModelMatrix` 用
    `ModelMatrix(trans, scale, UnitY, (sinθ, 0, cosθ))` 绕 +Y 旋转（球面 UV 来自 `vLocalPosition`，随模型一起转）。
    地形 LOD 选择与诊断方向用**体固连的观察者** `Body.WorldToBody(camera.Eye − center, simTime)`；
    `AddTerrainPatch(..., rotationAngle)` / `AddBody(..., rotationAngle)` 传 `RotationAngleAt(simTime)`。
  - HUD 速度：`speedFrame == 0` 是 SURFACE（`GroundVelocityAt`，贴地 0），`1` 是 ORBIT（`VelocityAt` 相对天体中心）；
    点击切换；导航球速度标记传对应口径的速度矢量。`--speed-orbit` 启动即 ORBIT（截图验证），`--time <秒>` 改初始时刻。
  - **SAS 方向模式跟随速度参考系**：`Vessel.SasFrame`（`SasReferenceFrame.Orbit/Surface`，默认 Orbit）只影响
    `ResolveSasTargetDirection` 的六个方向模式——`referenceVelocity = SasFrame==Surface ? v − Ω×r : v`，
    Prograde/Retrograde 取它，Normal = normalize(r × referenceVelocity)，轨道径向 = Prograde × Normal；
    `SasMode.TrackDirection`（机动节点 Δv）与 `DirectionFor`/节点规划始终是惯性/轨道系，不受影响。
    Viewer 在主循环 `vessel.SyncTo` 之前按 `speedFrame` 同步 `vessel.SasFrame`（0=SURFACE→Surface，1=ORBIT→Orbit），
    这样 HUD 读数、导航球六个标记、SAS 指向三者同参考系。SURFACE 口径下速度 < 5 cm/s（例如贴地静止）时
    Prograde/Normal 等仍按原约定退回当前船头保持（不打转）。
- `VK_ERROR_OUT_OF_DATE_KHR` 不抛异常：acquire/present 之间窗口改尺寸时置 `SwapchainOutOfDate`，下一帧重建。
- **窗口最小化时帧缓冲是 0×0，必须整帧跳过**：继续用旧交换链 acquire/present 会把设备打丢
  （实测 `VK_ERROR_DEVICE_LOST`，随后恢复窗口 `vkDeviceWaitIdle` 抛错崩溃；日志里最小化期间每帧刷
  `warn [render] swapchain resized to 0x0, rebuilding the UI layer` 就是前兆）。
  - 主循环在 `Glfw.PollEvents` 后判 `IsIconified || FramebufferSize <= 0`：`lastTime` 照常更新（恢复不跳帧）、
    不推进仿真、不 NewFrame/Render/Draw，`Sleep(16)` 后 `continue`。
  - 恢复时 `RenderHost.NotifyWindowRestored()` → `VulkanRenderer.MarkSwapchainOutOfDate()` 强制下一帧
    `Resize` 重建（尺寸没变也重建，因为最小化期间表面可能已失效）。`RenderHost.RebuildSwapchain` 对 0×0 直接 return。
  - 回归开关：`--minimize-test`（第 60 帧最小化、第 150 帧恢复，配 `--frames 240`；日志应无 `resized to 0x0`、
    无 `DEVICE_LOST`，恢复后一行 `swapchain out of date at ... rebuilding in place`，`--shot-frame 200` 截图正常）。
- **帧内异常不许把帧循环弄死**：`_frameInFlight` 只在真正 submit 过时为 true，失败路径 `WaitIdle` → 置
  `SwapchainOutOfDate` → 下一帧重建；否则下一次 `WaitForFence` 会等一个永远不会 signal 的 fence（32 km 卡死就是这么来的）。

## 5. 构建、运行与验证

```powershell
# 改完代码：构建一次（Release）
scripts\build.cmd

# 日常启动：不编译、不 restore，直接跑已构建的 exe（秒开）
scripts\play.cmd
scripts\play.cmd --map
scripts\play.cmd --seaside             # 地面起步但落点在向阳海岸（scripts\play-seaside.cmd 同款）
scripts\play.cmd --size 1920x1080
scripts\play.cmd shot ground        # 旧式整帧截图（兼容入口），输出到 artifacts\screenshots\ground.png

# 按需分层 / 自由相机验证（推荐；规则见 §0 与 docs/verification/README.md）
scripts\verify.cmd --list
scripts\verify.cmd --quality low --size 960x540 --map --inspect tulth --distance 5500000 --shot-frame 20 --no-audio --layer terrain+atmosphere,all
scripts\verify.cmd --done            # 收尾清掉当前临时会话

# 改完代码想“构建 + 启动 + 退出后打印日志尾部”
scripts\run-viewer.cmd

# 全量验证：xunit + 渲染冒烟 + 音频冒烟（headless）
scripts\run-tests.cmd

# 只跑音频离线冒烟（不需要声卡；退出码 0 = 全过）
dotnet run --project tests/TSP.Audio.Smoke -c Release
```

Viewer 的开关（**全部以 `src/TSP.Viewer/Program.cs` 的解析代码为准**）：

| 开关 | 作用 |
| --- | --- |
| （默认） | 地面起步：船放在母星阳面地表，接触由 Bepu 解算；飞行视图 |
| `--seaside` | 地面起步但落点改为"海边"（`scripts\play-seaside.cmd` 双击入口）：扫高度图纹素找向阳半球里低海拔（≤40 m）、1 纹素内是海、沿该方向 6 纹素（≈27 km）都是开阔海的岸边，再沿海方向二分挪到海拔约 0.05 m 的滩上（离水线约 500 m）；开场相机默认 `pitch 0.42 / distance 85` 并自动对准"背海看海"的 yaw（`--yaw/--pitch/--distance` 显式给出时不覆盖） |
| `--orbit` | 轨道起步（合并前的主分支行为） |
| `--map` | 地图视图（星系全景、轨道规划）；飞行视图是默认，没有 `--flight` 解析器 |
| `--no-bepu` | 地面接触退回自研弹簧-阻尼 |
| `--no-attitude` | 关闭姿态物理 |
| `--no-terrain-cache` | 关掉地形 patch 缓存（A/B 基线，帧率会掉到个位数） |
| `--quality low` | 低画质档（开发迭代用，启动快）：4K 皮肤、细节远层 256²、地形 patch 8、无 MSAA、并行加载；环境变量 `TSP_QUALITY=low` 等效；默认 `high` |
| `--aa off\|smaa` | 抗锯齿模式（默认 `smaa` = SMAA 1x，场景单采样；`off` = 无后处理 AA，High 档回到 4× MSAA 旧路径）。运行期可 ESC → SETTINGS → `Anti-aliasing` 在 OFF/SMAA 间即时切换（`--aa off` 的 4× MSAA 场景下按钮只读显示 `MSAA`） |
| `--ssaa <1..2>` | 超采样倍率（HDR 内部按 `输出×倍率` 渲染、合成 pass 4 抽头色调映射下采样）。默认 1（关闭）；1080p 下 1.5× 像素量 2.25 倍，RTX 2060 SUPER 实测地面/看天视角 GPU 帧从 ~15 ms 涨到 ~33–35 ms，按需开到 1.25/1.5。改倍率需重启 |
| `--predict <n>` | 预测轨道最多段数（含当前段，1–8，默认 4；ESC → SETTINGS 同项） |
| `--menu` / `--settings` / `--track` | 调试用：启动即打开暂停菜单 / 设置页 / 地图视图跟踪飞船（正常交互：ESC / 地图视图 F） |
| `--node-markers` | 调试用：强制打开升/降交点（AN/DN）标记（默认关；等价于 ESC → SETTINGS 里的 `AN / DN markers`；Ap/Pe 不受影响） |
| `--map-yaw <弧度>` / `--map-pitch <弧度>` | 调试用：地图视图初始机位（目检标记遮挡用） |
| `--minimize-test` | 调试用：第 60 帧最小化、第 150 帧恢复（配 `--frames 240` 回归最小化/恢复不崩） |
| `--pause-test` | 调试用：暂停冻结回归（配 `--orbit --alt 200 --frames 120`；第 30 帧 `/` 暂停、40–45 帧乱按 W/Shift/Z/T/R/G、第 90 帧比对状态，日志 `[pause-test] PASS`） |
| `--vab` / `--vab-demo` / `--vab-menu` | 调试用：启动即进 VAB（96×72×135 m 车间：有 `data/models/vab-interior/` 模型画带贴图室内场景，缺失/`--no-models` 退回无贴图白盒 + 竖栏 + 3D 模型图标）/ 按节点堆好整船悬浮目检 / 启动即开 VAB 菜单 |
| `--vab-view <yaw>,<pitch>,<distance>,<focusY>` | 调试/截图用固定 VAB 机位（弧度/米，经 `VabOrbitCamera.SetView` 仍受房间边界钳制；如 `--vab-view 0.55,-0.15,30,130` 看龙门吊） |
| `--vab-side-demo` | 调试用：整船再侧贴一个贮箱到主贮箱侧面，目检侧贴 |
| `--vab-launch-test` | 调试用：堆船 → 保存 craft → LAUNCH 切到飞行（配 `--frames 90`，日志 `[vab-launch]`） |
| `--vab-test` | 调试用：VAB 自检（首件悬浮、节点吸附、拿起子树改接/取消还原、镜头边界；配 `--frames 100`，日志 `[vab-test] PASS`） |
| `--craft <文件>` | 启动时加载 craft 文件（`saves/*.craft`）作为飞行载具 |
| `--time <秒>` | 调试用：初始游戏时刻（例如 `21600` = 6 h 后；目检自转相位/落点） |
| `--speed-orbit` | 调试用：速度 HUD 启动即为 ORBIT 口径（默认 SURFACE，点击可切） |
| `--list-layers` | 不开窗打印验证层目录（`--json` 给工具读）；`scripts\verify.cmd --list` 走这个入口 |
| `--layer <表达式>` | 低层单张分层入口（配 `--shot` 用；表达式见 §0 / 验证手册）；普通 `--shot` 建议改用 `verify.cmd` |
| `--shot <path>` | **整帧兼容入口**：在第 40 帧把渲染结果回读成 PNG（扩展名改成 `.png`）后退出；不等于分层验证，默认落 `artifacts\screenshots\` 时请自行清理 |
| `--shot-frame <n>` | 改截图帧号（`--shot` 与 `verify.cmd` 共用） |
| `--cam-frame world\|body:<id>\|vessel` + `--cam-eye/--cam-target/--cam-orbit/--cam-roll/--cam-fov/--cam-near/--cam-far` | 自由验证相机（不跟船，支持直角与 `geo:` 地理坐标）；由 `verify.cmd` 原样透传，详见验证手册 |
| `--size WxH` | 窗口初始尺寸，默认 `1920x1080`（窗口可自由缩放，UI 按高度等比缩放） |
| `--frames <n>` | 开窗跑 n 帧后自动关闭（`scripts\test-window.cmd` 的后端；0 = 一直跑） |
| `--burn <秒>` | 启动后满油门烧指定时长（无人值守点火验证） |
| `--demo` / `--demo --hold` | 自动规划并执行 Tulth→Tunar 转移；`--hold` 停在节点上目检 |
| `--coast` | 只点火不捕获，一路滑行（复刻崩溃现场用） |
| `--alt <km>` / `--ma <度>` / `--inc <度>` | 初始轨道高度 / 平近点角 / 倾角（目检地形、极轨） |
| `--inspect <天体>` / `--distance <米>` | 把相机搬到某天体旁目检；`--distance` 覆盖视距（飞行视图里改环绕半径，默认 24 m；inspect 里改到天体的距离） |
| `--spin <度/秒>` / `--pitch <弧度>` / `--stress` | 绕焦点匀速转 / 压向地面 / 相机与视图压力测试 |
| `--side-velocity <m/s>` | 落地后给横向初速（贴地横飞、弹道线） |
| `--trace-panel` | 面板每次数字格式化前落盘，定位"格式化里崩" |
| `--crash-test` / `--crash-test-overflow` | 自毁开关，验证崩溃取证链路 |
| `--no-audio` | 不打开音频设备（`NullOutput` 节拍线程，主线程音频调用照常）；无声卡/截图/CI |
| `--mute` | 打开设备但主增益 0（SETTINGS 的 MUTE 等效） |
| `--audio-log` | 引擎起停/音乐上下文等写 `[audio] …` info 日志 |
| `--audio-test` | 启动即武装程序化引擎循环 + 风床 + `ui.click`，日志 `[audio-test] PASS/FAIL` |
| `--audio-render <wav>` / `--audio-render-seconds <秒>` | 不开窗、不碰声卡的离线渲染（程序化发动机油门 0→1→0 脚本，默认 8 s，16-bit 立体声 WAV），退出码 0 |
| `--settings-audio` | 配 `--settings --shot` 截图用：SETTINGS 直接停在 AUDIO 页 |

- **落盘日志是唯一的崩溃证据**：`logs/viewer-*.log` + `logs/last-stage.txt`（`src/TSP.Viewer/Diagnostics/Log.cs`）。
  `scripts\open-log.cmd` 打开最新一份。窗口崩溃时 cmd 会跟着消失，控制台里的堆栈等于没写，所以 `Log.Open(args)` 必须最先调用。
- 截图**只认程序内回读**（`--shot` / `verify.cmd`），不要用桌面截图做验收：窗口被压住、息屏、位置漂移都会毁掉证据。
  分层/自由机位验证统一用 `scripts\verify.cmd --layer <表达式>`：默认落 `logs\verify\<session>\runs\`（gitignore、临时、收尾 `--done` 清空），
  整体验收显式 `--layer all`；现状以 `docs\verification\README.md` 和 `scripts\verify.cmd --list` 为准。
  `--shot` 只保留作整帧/人工兼容入口；`artifacts\screenshots\` 仅放人工决定保留的截图（旧验证图已清空）。
  `tools/TSP.Shot` 仍用于裁剪放大与 `--diff a.png b.png` 求差；判"改了没有"要看差异图，别只看缩略图。
- **渲染器这一侧只有一个 headless 冒烟工程**：`tests/TSP.Render.Smoke`（普通 Exe，不是测试框架，
  退出码 0 = 全过，非 0 带失败原因）。它只引用 `TSP.Render`，覆盖相机相对提取、图元拓扑与绕序、
  相机矩阵、光源选择与点光阴影面映射、透明排序、BRDF LUT、尾焰（点火时序、喷管与光谱、求解器打包/稳定性、
  Waterfall 曲线/模板/激波站位、负 Gerstner 剖面）——**不需要显卡**。
  它已经在 `TSP.slnx` 里（`dotnet build` 会带上），但要单独跑才有退出码：

  ```powershell
  dotnet run --project tests/TSP.Render.Smoke   # 退出码即结果（含尾焰全高度段回归）
  ```

  它守的是**不需要显卡**的那部分（数学、拓扑、打包、曲线、验证层目录/帧计划），动态画面先按层隔离（`verify.cmd --layer`）定位、
  再显式拍整体（`--layer all`）验收，需要 A/B 时用 `TSP.Shot --diff`。两样都要跑，别只跑一样。
## 6. 两条历史的由来（读 `git log` 前先知道）

- 仓库由两条无关历史按文件合并：玩法/物理在 `TSP.Core`、`TSP.Viewer`；渲染由 `ProjectTurtle.Render` 按文件导入后统一改名为
  `TSP.Render`（`src/ProjectTurtle*`、`ProjectTurtle.sln` 不存在）。导入不是 `git merge`，渲染器旧提交在
  `origin/fix/point-light-shadows`（`08abd9e`）；合并前回滚点 `5b67169`，详见 `docs/adr/0012-render-merge.md`。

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
  启动脚本进 `scripts/`；分层验证截图默认进 `logs/verify/` 并用 `verify.cmd --done` 清掉，只有人工决定保留的截图才进 `artifacts/screenshots/`；临时物放 `_scratch/`（gitignore、随时可删）。

## 9. 渲染侧已知限制（不是 bug，是没做）

- SSR 只反射屏幕内内容；法线由深度推导，曲面与边缘会噪，没有粗糙度模糊。
- 平面反射只支持水平镜面，只作用于不透明几何，半分辨率、无粗糙度模糊。
- 探针是固定位置、固定分辨率（256² × 6）的六面捕获。
- 只有第一盏点光投射阴影；点光阴影是实心的（masked 镂空只对太阳生效）。
- 粒子只支持加性混合（因此不排序）；透明物体每帧最多排序 256 个，超出按场景顺序画。
- bloom 没有镜头污渍、色差、自动曝光。
- 大气是单次散射（Rayleigh + Mie，24 步曲率加密积分，解析太阳透射近似）；没有多次散射、臭氧吸收层、云层与
  天气，也没有太阳盘被行星遮挡的软半影。太阳透射用 `H·rho·airmass` 的斜程近似，太阳在地平线附近
  会平滑变红而不是解析 Chapman 函数。散射的发射项乘了 `SkyScatteringGain` 而消光用原系数（为了地面天空亮度
  不把直射阳光染红），所以从高空斜看行星时积在这层空气中的蓝雾比"同消光"的物理值更厚。
  地形气透视超过深度可靠距离后改用解析行星球遮挡（见 §3.8），透明层在散射之后合成。
- IBL 只在启动时烘一次，烤在规范 +Y-up 帧里、太阳固定高仰角；现行做法是 PBR 查表时按最短弧把实时太阳旋到
  烘焙太阳（`IblBakedDirection`），并按片元位置相对当前天体的太阳高度 `skyDaylight` 淡入暮光/夜面（§3.8）。它仍不是每帧
  重烤的当地天空：天顶方向不随当地垂线旋转，晨昏天空的色温分布是近似；平面反射的镜像天空 pass 仍只画
  星空/太阳盘，没有合成大气。
- 行星本影已覆盖 PBR 物体（`Scene.EclipseSphere` → 方向光 + `skyDaylight`，§3.8）：夜面飞船/部件不再被
  直射阳光照亮，剩余极暗环境色/尾焰自发光；但本影用平均半径的球近似，不含山体/飞船自身投影，也不作用于
  尾焰/粒子（有意保留夜间发光）。太阳阴影为飞船周围 4 级联（§3.8，12→1000 m 几何递增、级间混合带过渡）：
  近级保船体自身/接触阴影，外级含地形自阴影与长投影；超过 1 km 无阴影，最外圈 98 cm/texel 的软边和法线偏移
  未做自适应细化。
- 星球皮肤贴图是程序生成的（4096×2048 高度/彩色图派生 8192×4096 albedo/normal/ORM，2× 过采样）；近地面用 4 套真实 CC0 PBR detail（1024² albedo + normal/roughness，三平面投影），不再用程序灰度噪声。只有 Tulth 配贴图，Tolar/Tunar 仍是顶点色球体/地形；贴图不含云、城市灯光、水体法线波。
  8192 海岸线来自平滑的 8 位高度场 + 抗锯齿覆盖率（低轨 120 km 不呈方格台阶，但走向受 8 位量化限制，约 2.2 km/纹素会抹掉极小海湾/岛礁）。
  细节纹理 3 级：L0 `1024²` CC0 实拍（周期 ~19.4 m）；L1/L2 各一张 `512²` 连续程序化大区域 PBR（周期 ~310 m / ~1.24 km，按 biome 均值/标准差/法线 RMS 生成，对比压到 0.55/0.42、0.32/0.22），都走三角格 3 格哈希抗平铺（albedo/normal 共用格哈希、偏离均值按 `1/sqrt(Σw²)` 补方差，albedo 截断使亮度低约 1–3%）；L0 在 48→16 px 占屏带淡向 L1，L1 在 128→64 px 淡向 L2，L2 在 128→32 px 淡回宏观图（约 >5.7 km 开始淡、23 km 淡完），权重和 ≤1、余量回层均值/零扰动/roughness 0.72。三级共 +21 MiB 显存（512² RGBA8 × 16 张含 mip），纹理表 27/96 槽（+51 给 9 个零件模型）；只有 Tulth 有，Tolar/Tunar 无细节；远级是程序化大尺度变化（不是新实拍地貌），细节 AO 未单独使用（normal alpha 只装 roughness），水面/海冰不采样 detail；低对比浓雾地表在 8 位上会有 1–3 级量化等高线（dither 只部分打散）；60 km 俯视的 1 px 细暗线来自大气深度反解量化，已按 §3.8 收紧可信距离修复。
- 地形粗 LOD 的视觉高度用了足迹预滤波（`RadiusAtFiltered`，见 §3.6），所以远处的可视地形与碰撞/落点
  所依据的原始高度场在粗网格上有 ≤ 滤波尺度的高差；近地面 LOD（足迹 < 1 texel）两者逐点一致。
- 类地地貌省（平原/丘陵/山地/沙丘）的颜色与法线来自 4K 高度图：沙丘波长取 26–40 km（4K 高度图 4.5 km/纹素
  ≈6–9 texel）才能既被高度几何看见又不混叠，真实沙漠里百米级沙丘在这个分辨率下做不出来；丘陵/山脉是程序
  噪声地貌省，不是地球板块/侵蚀模拟，海岸线与大陆形状仍由原低频大陆噪声决定；沙丘场是四类确定性地貌块
  （两套近垂直走向长波沙垄 + 45° 新月形短垄 + 星状沙丘）按低频噪声拼块，不是风沙输运/流体模拟，局部块内
  仍可读出一组平行垄脊（这是真实沙海形态）；旧缓存必须随 `GeneratorVersion` 失效（当前高度/配色 11、
  星球贴图 24，与 §3.6/§3.9 一致）。
- 默认尾焰是 Waterfall 模板分层锥壳（逐行移植模板求值，每台最多 15 次加性 draw，见 §3.7），不是体积积分，
  也不做真实激波/流体求解；模板数据由 `extract_templates.py` 生成，**不要手改**。尾焰照明未做；
  热扰动由透明阶段的 `RecordPlumeDistortionPass` 提供（见 §3.3 透明 pass）。求解器路径是 3D Euler
  （MUSCL+HLLC，96×96×112，无湍流模型），整个场景共享 16 步/帧预算，不是 1:1 实时；颜色用 32 段光谱近似。
- 没有骨骼动画、没有玩法、没有存档。
- 抗锯齿默认是 **SMAA 1x**（单采样场景、合成后 LDR、UI 之前），没有时间信息（SMAA 2x/4x、TAA 未做，亚像素几何闪烁只部分改善）、没有 FXAA/DLSS/FSR/SSAA；SMAA 与 4× MSAA 互斥（旧 MSAA 仅 High + `--aa off`）。镂空（AlphaMode.Mask）边缘在默认 SMAA 路径由 SMAA 处理；4× MSAA 路径才走 alpha-to-coverage 专用管线（当前内容无 Mask 材质，为 glTF MASK 资产准备）。

## 10. 参考

- 分层画面验证（按需选层、自由相机、临时会话清理）：`docs/verification/README.md`、`scripts\verify.cmd --help`
- 合并决策与回滚：`docs/adr/0012-render-merge.md`
- 渲染器自身的设计：`docs/adr/0002`（前向 PBR + 动态渲染）、`0004`（IBL）、`0005`（绕序/法线贴图）、
  `0006`（尾焰栈）、`0008`（运行期求解器）、`0009`（点火/外形/颜色）、`0010`（光谱与补燃）、
  `0011`（Waterfall 分层，默认路径）
- 尾焰细节：`docs/plume/0007-plume-field-format.md`、`docs/plume/0011-plume-motion-plan.md`、
  `docs/plume/0012-plume-pressure-response-plan.md`（已被 0013 取代的路线）、`docs/plume/0013-waterfall-plume-plan.md`
- 项目决策全表：`docs/decision-log.md`
- 抗锯齿（SMAA 1x + alpha-to-coverage）：`docs/antialiasing/0001-anti-aliasing-smaa-plan.md`；上游 SMAA（Jorge Jimenez，MIT）<https://github.com/iryoku/smaa>，查找表来源与许可见 `reference/SMAA/`
- 框架：<https://github.com/ahwootech/BRUTAL>（`Engine/BRUTAL/README.md`、`samples/`）
