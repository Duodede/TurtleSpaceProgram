# 抗锯齿系统计划（Anti-Aliasing，首选 SMAA 1×）

状态：**已实施（2027-01-01）**。P0–P5 全部落地，详见 `AGENTS.md` §3.13 与 `docs/decision-log.md` §63。落地差异（与计划稿相比）：
- **SMAA 1× 与 4× MSAA 二选一，不叠加**：实测 SMAA 1× 直接吃 4× MSAA 解析后的渐变边时，形态学 1 px 边模式被打断，轮廓出现点状噪点
  （`aa-test-smaa.png` 早期版本），而单采样场景 + SMAA 的轮廓干净平滑（`aa-crop-ground-smaa-nose.png`）。因此默认 `--aa smaa`（High/Low 都是
  单采样场景 + SMAA 1×）；`--aa off` 启动时 High 档才启用旧的 4× MSAA 路径（Low 仍单采样）。`VulkanRenderer.SupportsSmaa` 暴露场景是否可跑 SMAA，
  MSAA 场景下忽略 `Smaa1x`（合成直写交换链），设置页按钮只读显示 `MSAA`。
- **alpha-to-coverage 只挂在 MSAA 路径**：专用 `_pbrMaskedPipeline` / `_pbrMaskedNoCullPipeline`（`AlphaToCoverageEnable = true`）+
  `PbrMaskedFragment`（`ALPHA_TO_COVERAGE 1`：`maskCoverage = clamp((alpha − cutoff)/max(fwidth(alpha),1e-5) + 0.5, 0, 1)` 写入输出 alpha）。
  不能给共享 PBR 管线全局开 A2C：不透明片元的 alpha 是 SSR opt-in 掩码（0/1），会被覆盖清零。默认 SMAA 路径下镂空边由 SMAA 直接抗；
  当前默认内容没有 `AlphaMode.Mask` 材质，A2C 为 glTF MASK 资产与 `--aa off` High 路径准备（管线与着色器在 High+off 启动时编译通过）。
- **实测开销（RTX 2060 SUPER，1920×1080 地面默认视角，`--frames 300/600`）**：`--quality low` 下 SMAA 约 **+0.6 ms/帧**（36.6 → 37.4 fps 的差）；
  High 默认（单采样 + SMAA，32.7 fps ≈ 30.6 ms）比 High + 4× MSAA（31.6 fps ≈ 31.6 ms）还快约 1 ms/帧且抗锯齿覆盖面更大。
  更高分辨率一组（`--size 2564x1415 --frames 300`，各跑两次）：SMAA 31.3 / 31.6 fps，`--aa off`（4× MSAA）30.7 / 33.6 fps——
  两者落在同一 CPU 瓶颈（地形准备）的噪声内，没有可测出的 SMAA 增量；该机桌面最大窗口 2564×1415，`--size 3840x2160` 被窗口系统钳到 2564×1415，
  真正的 4K 帧率本机测不了。显存：三张全屏目标共 10 B/px（1080p ≈ 20 MB，4K 按此推算 ≈ 83 MB）+ 两张 LUT（180 KB）。
- **验证**：Release 构建 0 错误；冒烟新增两条全过（既有 USSA76 失败与 GltfImporter 临时目录权限中止照旧）；xunit 复跑仍被 testhost 权限拒绝
  （Win32Exception 5，环境既有问题，AA 断言全在冒烟里，无 AA xunit 用例）。
  A/B 截图差异只在边缘（`mean abs diff ≈ 0.06–0.09`，`|Δ|>16` 像素 0.1–0.5%），UI 面板逐像素不变；`--minimize-test --frames 240` 通过。
  截图：`artifacts/screenshots/aa-ground-*.png`、`aa-seaside-*.png`、`aa-orbit-*.png`、`aa-map-*.png`、`aa-vab-*.png`、`aa-crop-*.png`、`aa-settings-menu.png`。
- 计划稿里的 `PbrFragment(bool, bool)` 改为独立方法 `PbrMaskedFragment(bool)`（保持原 `PbrFragment(bool)` 签名与既有冒烟反射调用兼容）。

## 1. 结论（TL;DR）

新增一个**后处理抗锯齿子系统**，第一版实现并默认启用 **SMAA 1×**（Enhanced Subpixel Morphological Anti-Aliasing，Jorge Jimenez，MIT）：

- 位置上固定在**合成 pass（曝光 → ACES → sRGB → dither）之后、ImGui overlay 之前**：SMAA 必须吃「显示空间（gamma 编码）的 LDR 最终画面」，
  所以它只能挂在 tone map 之后；UI 在 SMAA 之后再画，文字/图标永远不被它抹糊。
- 对外开关是 `Scene.AntiAliasing`（`Off` / `Smaa1x`），**逐帧可切、不重建管线**；Viewer 提供 `--aa off|smaa`
  和 ESC → SETTINGS 里的切换按钮，方便实机 / 截图对比。
- 现有 MSAA 策略不动：**High = 4× MSAA + SMAA 1×**，**Low = 单采样 + SMAA 1×**（Low 以前完全没抗锯齿）。
  `--aa off`（或 `AntiAliasingMode.Off`）走回与今天完全相同的合成直写交换链路径，零额外开销。
- 第一版**不做** temporal（SMAA 2×/4×、TAA）、不做 FXAA、不改 MSAA 档位；枚举和 `RecordAntiAliasing…` 入口给它们留扩展位。

预计代价（RTX 2060 SUPER，以 P4 实测为准）：1080p 约 **+0.3–0.6 ms/帧**，4K 约 +0.6–1.2 ms；
显存 **+10 B/px**（1080p ≈ 20 MB，4K ≈ 83 MB）；启动多两张小 LUT 上传（< 0.2 MB），可以忽略。

## 2. 现状与缺口

| 位置 | 现状 |
| --- | --- |
| `RenderQuality` / `_sampleCount`（`VulkanRenderer.cs`） | High = 场景 HDR 目标 4× MSAA；Low 强制 1×。**这是当前唯一的抗锯齿** |
| Alpha 测试（Mask）材质 | 管线没有开 `AlphaToCoverage`：镂空/贴图裁边（如尾翼标识、桁架贴图边）MSAA 管不到 |
| 透明层（`RecordTransparentPass`） | 独立单采样目标再合成；透明物体轮廓不受 MSAA 作用 |
| 粒子 / 尾焰 / 等离子 / 体积云 / 海面 | 加性 sprite、半分辨率体积云合成、海岸线 `fwidth` 掩码、海面高光：全是 shader 级高频，MSAA 无效，移动时闪烁 |
| 线 overlay（`RecordLinePass`） | 屏幕空间细线（轨道线、星空、标记） |
| 合成 pass（`RecordCompositePass`） | 曝光 → ACES → `pow(1/2.2)` → dither，直接写交换链 `B8G8R8A8UNorm` |
| UI overlay（`RecordUiPass`） | 在交换链上 `Load` 既有画面再画 ImGui，`FinalLayout = PresentSrcKHR` |
| 冒烟测试（`tests/TSP.Render.Smoke`） | 不依赖显卡，按"源码/约定断言 + 纯 CPU 检查"守架构；动态画面靠 `--shot` + `TSP.Shot --diff` |

结论：已有的 4× MSAA 只解决**几何边缘**，而且是 High 专属；着色级、alpha 级、细线级的锯齿目前没有任何机制。
SMAA 1× 恰好补这一块，且不需要运动矢量、历史帧、深度或每个物体的额外输出。

## 3. 选型对比

| 方案 | 原理 | 能修 | 修不了 / 代价 | 结论 |
| --- | --- | --- | --- | --- |
| 现有 4× MSAA | 光栅化级多重采样 | 几何轮廓、深度遮挡边 | alpha 测试边、shading/高光、粒子/云/海面/线；4× 带宽与显存 | 保留，不承担后处理职责 |
| **SMAA 1×** | 后处理形态学：亮度边检测 → 模式搜索 + 面积查表 → 邻域混合 | 几何边、alpha 裁边、高光/纹理高频、细线（近似） | 亚像素几何闪烁只部分改善（无时间信息）；极端细结构会轻微变软 | **第一版实现，默认开** |
| FXAA | 单 pass 亮度近似 | 同上，质量更低、更糊 | 细节保留差、细线容易糊 | 不做；以后需要极低端档位时在同一框架里补一个 pass 即可 |
| SMAA 2×/4×、TAA | 时间累积 + 亚像素抖动/重投影 | 更干净的边缘 + 运动稳定性 | 需要 jitter、速度/运动矢量、历史缓冲、鬼影与透明处理；与现有单帧管线耦合深，工作量大 | 明确留作后续独立计划，不在本期 |
| SSAA | 超采样 | 几乎全部 | 4× 像素开销，不现实 | 不做 |

工作空间确认：`_ldrImage` 就是合成结果（gamma 编码 8-bit），与上游 SMAA 参考实现假设的输入一致（它**不**做 sRGB↔linear 转换）。

## 4. 渲染管线设计

### 4.1 帧内位置

```
… → Bloom → 合成（Exposure → ACES → sRGB(1/2.2) → dither）
              ├─ AA Off ：直接写交换链（= 今天的代码路径，一字不改）
              └─ AA On  ：写 `_ldrImage`（`_format`，显示空间）
                           → SMAA EdgeDetection       亮度边   → `_smaaEdgesImage`（RG8）
                           → SMAA BlendWeightCalculation  edges+AreaTex+SearchTex → `_smaaWeightsImage`（RGBA8）
                           → SMAA NeighborhoodBlending  ldr+weights → 交换链（ColorAttachmentOptimal → PresentSrcKHR）
          → UI overlay（`RecordUiPass`，不变：Load 交换链 → 画 ImGui → PresentSrcKHR）
```

要点：

- 合成输出完全不变（含 dither）：dither 幅度 ±0.5/255 远小于 SMAA 的亮度阈值 0.1，不会误触发边缘检测。
- SMAA 三个 pass 都是全屏三角形（复用 `ShaderSources.FullscreenVertex`），无深度、无混合。
- **Off 路径不做任何额外拷贝**：`_ldrImage` 只在 AA 开启时才被写。
- 最后一个 SMAA pass（NeighborhoodBlending）写交换链并做与今天 `RecordCompositePass` **完全相同**的收尾 barrier
  （`ColorAttachmentOptimal → PresentSrcKHR`，src `ColorAttachmentOutput` / dst `BottomOfPipe`，`ColorWrite`），
  所以 `RecordUiPass`、`SaveLastFrame`（截图回读）的契约不变。
- 逐 pass 的 barrier（每个 pass 一进一出，`_hdrSampler` 同款 linear-clamp 采样）：
  1. 合成：`_ldrImage` `Undefined → ColorAttachmentOptimal`；结束时 `ColorAttachmentOptimal → ShaderReadOnlyOptimal`
     （src `ColorAttachmentOutput`/`ColorWrite` → dst `FragmentShader`/`ShaderRead`）。
  2. Edge：`_smaaEdgesImage` `Undefined → ColorAttachmentOptimal`；结束转 `ShaderReadOnlyOptimal`（同上）。
  3. Weight：`_smaaWeightsImage` `Undefined → ColorAttachmentOptimal`；结束转 `ShaderReadOnlyOptimal`（同上）。
  4. Blend：交换链 `Undefined → ColorAttachmentOptimal`；结束转 `PresentSrcKHR`（沿用合成今天的收尾 barrier）。
- 仍然**一帧在飞**（`_frameFence` 不变），所有逐帧写资源都在 `WaitForFence` 之后，和现有约定一致。

### 4.2 新增 GPU 资源（全部按交换链尺寸重建）

| 资源 | 格式 | 用途 | 生命周期 |
| --- | --- | --- | --- |
| `_ldrImage` / `_ldrView` | `_format`（当前 `B8G8R8A8UNorm`） | ColorAttachment + Sampled | `CreateSwapchainResources` 建，resize 重建，`Dispose` 销毁 |
| `_smaaEdgesImage` / `_smaaEdgesView` | `R8G8UNorm` | ColorAttachment + Sampled | 同上 |
| `_smaaWeightsImage` / `_smaaWeightsView` | `R8G8B8A8UNorm` | ColorAttachment + Sampled | 同上 |
| `_smaaAreaTex` | `R8G8UNorm` 160×560（179,200 B） | Sampled，常量 LUT | 构造时上传一次（`UploadLevels([new MipLevel(raw,160,560)], …)`，同 `_plumeSpectrumTexture` 路径） |
| `_smaaSearchTex` | `R8UNorm` 64×16（1,024 B） | Sampled，常量 LUT | 同上 |

- 采样器复用现有的 `_hdrSampler`（linear / clamp-to-edge / maxLod 1），五张图都用 `textureLod(…, 0.0)` 取。
- LUT **不进** `_textures[96]` 材质纹理表（表已 81/96），是独立的两张 `GpuTexture`。
- 注意：`UploadPixels(span, w, h, …)` 会走按 RGBA 假设的 `BuildMipChain`，**不能**用于 RG8/R8 LUT；
  必须像 plume 光谱表那样直接 `UploadLevels(单层, format, name, TextureSampler.Clamped)`。
- 尺寸：`R8G8_UNorm` / `R8G8B8A8_UNorm` 都是 Vulkan 强制可作颜色附件的格式，无需格式回退。
- `_format` 目前实测是 `B8G8R8A8UNorm`（日志 `[gpu]` 行）。SMAA 全部按 gamma 空间数值处理、不做通道 swizzle，
  BGRA 由 image view 的格式自动完成；将来若换 sRGB 交换链，合成里手写的 `pow(1/2.2)` 本来就要跟着改，不属于本期。

### 4.3 描述符与管线

- 新建**专用**的 `_smaaSetLayout`（5 个 `CombinedImageSampler`，fragment 阶段）和 1 个 `_smaaSet`，
  绑定：`0` sourceColor、`1` edgesTex、`2` weightsTex（blendWeights）、`3` areaTex、`4` searchTex。
  不动主 `_setLayout`（set 0，已经 23 个绑定）和 bloom 的 set 1；用独立小 pool 或复用池扩展，实现时按 BRUTAL 现成写法来。
- 描述符写入放在 `CreateSwapchainResources` 末尾（此时已经 `WaitIdle`/过 fence）：LUT 视图恒定，三张尺寸相关视图每次 resize 重写。
- 新建 `_smaaPipelineLayout`：只挂 `_smaaSetLayout` + 16 字节 push constant（fragment 阶段）：
  `vec4(1/width, 1/height, width, height)`，即上游的 `SMAA_RT_METRICS`，不写死分辨率。
- 构造时创建三条图形管线（动态渲染，`ColorAttachmentCount = 1`、无深度、无混合、`Presets.InputAssembly.TriangleList`、全屏三角形）：

| 管线 | 片元 | 颜色附件格式 |
| --- | --- | --- |
| `_smaaEdgePipeline` | `ShaderSources.SmaaEdgeFragment` | `R8G8UNorm` |
| `_smaaWeightPipeline` | `ShaderSources.SmaaWeightFragment` | `R8G8B8A8UNorm` |
| `_smaaBlendPipeline` | `ShaderSources.SmaaBlendFragment` | `_format` |

  三条管线都在 ctor 一次建好，运行期只切录制路径；`Dispose` 里一并销毁（含 layout、set layout、两张 LUT）。
  写代码前按 AGENTS §7 先读 `Engine/BRUTAL` 里 `CreateGraphicsPipeline` / `AllocateDescriptorSet` / `UpdateDescriptorSets` 的现成签名，不猜 API。

### 4.4 着色器（新文件 `ShaderSources.Smaa.cs`）

从上游 **SMAA 2.9**（`SMAA.hlsl`，MIT）移植 1×（非 temporal）路径，按 Vulkan GLSL 450 改写，风格对齐仓库其它内嵌 GLSL 常量：

- 配置常量集中一块（编译期）：
  `SMAA_THRESHOLD 0.1`、`SMAA_MAX_SEARCH_STEPS 16`、`SMAA_MAX_SEARCH_STEPS_DIAG 8`、`SMAA_CORNER_ROUNDING 25`
  （即上游的 High 预设）；`SMAA_AREATEX_MAX_DISTANCE / PIXEL_SIZE / SUBTEX_SIZE`、`SEARCHTEX_SIZE` 原样照搬；
  **不开** predication（没有深度输入）、**不开** reprojection。
- 三个片元各一个字符串常量：
  1. `SmaaEdgeFragment`：亮度边检测（`LumaEdgeDetection`，比 `ColorEdgeDetection` 便宜；若 P3 目检发现彩色低对比边漏检再换）。
     输入 `sourceColor` 用 2×2 邻域 4 次线性采样取 4 个亮度，输出 RG8（边标志，边界像素钳 0）。
  2. `SmaaWeightFragment`：`BlendingWeightCalculation`，读 `edgesTex` + `areaTex` + `searchTex`，
     输出 RGBA8 的 4 个混合权重（left / top / right / bottom）。
  3. `SmaaBlendFragment`：`NeighborhoodBlending`，原样 `mix(color, color + …)` 参考公式，读 `sourceColor` + `blendingWeightTex`，输出到交换链。
- 移植坑（写进注释防回归）：
  - HLSL `texture()` → `textureLod(tex, uv, 0.0)`（三张运行期目标都只有 1 级 mip）；LUT 必须线性采样。
  - `SMAA_RT_METRICS` 从 push constant 取，禁止写死 1920×1080。
  - **不做任何 sRGB 转换**：输入已是 gamma 编码的显示值。
  - 坐标系：Vulkan `gl_FragCoord` 原点在左上、y 向下，与本渲染器 `vNdc → uv` 约定一致，**不要翻 y**。
  - 输出按各目标格式写（RG8 的边标志别写成 RGBA）。
- 着色器源码常量加入 `ShaderSources`（`partial` 文件，和 `ShaderSources.Ocean.cs`/`.Clouds.cs` 同级）。

### 4.5 查找表数据（LUT）

- 上游 MIT 许可的预计算表：`AreaTex`（160×560，RG8）与 `SearchTex`（64×16，R8）。
  面积表是 SMAA 的质量核心，自己重算既慢又容易和参考实现差 1 ulp，**直接取官方数据**。
- `tools/SmaaTools/fetch_luts.py`：从固定 commit 的 `iryoku/smaa` 拉 `Data/AreaTex.h` / `Data/SearchTex.h`，
  校验 SHA-256，转存为二进制：
  `src/TSP.Render/AntiAliasing/SmaaAreaTex.bin`、`src/TSP.Render/AntiAliasing/SmaaSearchTex.bin`，
  并在 `TSP.Render.csproj` 里 `<EmbeddedResource Include="AntiAliasing\Smaa*.bin" />`。
  运行期 `Assembly.GetManifestResourceStream` 读一次、长度校验（缺失/尺寸不对直接抛，不静默降级）。
- 许可：`reference/SMAA/LICENSE` + `reference/SMAA/README.md` 记录来源 commit 与哈希；`docs` 与 AGENTS §3.13 注明。

### 4.6 合成 pass 的参数化

- `RecordCompositePass` 现在写死 `swapchainImage`/`_imageViews[imageIndex]` 与收尾 `PresentSrcKHR`。
  改为接受（目标 image、目标 view、收尾 layout）三个参数：Off 时传交换链 + `PresentSrcKHR`（默认值，行为完全不变），
  On 时传 `_ldrImage`/`_ldrView` + `ShaderReadOnlyOptimal`。合成管线本身不改（两种目标格式都是 `_format`）。
- 新增 `VulkanRenderer.AntiAliasing.cs`（第 11 个 partial 文件）：SMAA 资源/描述符/管线辅助、`RecordSmaaPasses(swapchainImage, imageIndex)`。
  `DrawFrame` 里把 `RecordCompositePass(swapchainImage, imageIndex)` 换成一个小分发（见 §4.1）。

## 5. API、设置与入口

| 层 | 改动 |
| --- | --- |
| 渲染器公共 API | 新文件 `src/TSP.Render/AntiAliasing.cs`：`public enum AntiAliasingMode { Off = 0, Smaa1x = 1 }`（XML 注释写清语义与代价，后续 FXAA/SMAA2x 追加枚举值即可） |
| 场景数据 | `Scene.AntiAliasing { get; set; } = AntiAliasingMode.Smaa1x;`（挨着 `Exposure`/`Bloom*` 等后处理开关） |
| `Summary` | 末尾追加 `SMAA 1x` 或 `AA off`，例如 `… 4x MSAA + SMAA 1x, dynamic rendering`；启动日志 `[gpu]` 一行可见 |
| Viewer 命令行 | `--aa off \| smaa`（默认 `smaa`；未知值按现有 `--quality` 的风格打 `Log.Warn` 并落回 `smaa`）。无人值守截图两条命令即可 A/B |
| Viewer 设置页 | `DrawPauseMenu` 的 SETTINGS 页在 `AN / DN markers` 之后加一行 `Anti-aliasing` + `OFF`/`SMAA` 按钮（复用 `PauseMenuButton`），运行期即时切换；逐帧写 `extract.Scene.AntiAliasing = aaMode` |
| 生效范围 | 飞行视图、地图视图、VAB、`--shot` 截图全部走同一个 `DrawFrame`，自动都有；`recordUiPass` 之后的 UI 不受影响 |

> 说明：Viewer 的 ESC 设置页目前所有选项都只存在内存里（`predictedOrbitCount`/`showNodeMarkers` 同样不落盘），AA 选项保持一致，不引入新的持久化格式；默认值由代码给。

## 6. 改动文件清单

| 文件 | 改动 |
| --- | --- |
| `src/TSP.Render/AntiAliasing.cs`（新） | `AntiAliasingMode` 枚举与说明 |
| `src/TSP.Render/Smaa.cs`（新） | LUT 常量/尺寸/嵌入资源读取与校验 |
| `src/TSP.Render/AntiAliasing/SmaaAreaTex.bin`、`SmaaSearchTex.bin`（新） | 生成的 LUT 数据（入库） |
| `src/TSP.Render/TSP.Render.csproj` | 两个 `EmbeddedResource` |
| `src/TSP.Render/ShaderSources.Smaa.cs`（新） | 三个 SMAA 片元着色器 + 配置常量 |
| `src/TSP.Render/VulkanRenderer.AntiAliasing.cs`（新） | SMAA 资源/描述符/管线/录制 |
| `src/TSP.Render/VulkanRenderer.cs` | 字段；LUT 上传；`_smaaSetLayout`/pool/set；三条管线；`Summary`；`DrawFrame` 分发；销毁 |
| `src/TSP.Render/VulkanRenderer.Resources.cs` | `CreateSwapchainResources` 建三张尺寸相关图 + 写描述符；销毁块释放 |
| `src/TSP.Render/VulkanRenderer.Passes.cs` | `RecordCompositePass` 加目标参数（默认保持原行为） |
| `src/TSP.Render/Scene.cs` | `AntiAliasing` 属性 |
| `src/TSP.Viewer/Program.cs` | `--aa` 解析、设置页按钮、每帧写 `Scene.AntiAliasing` |
| `tests/TSP.Render.Smoke/Program.cs` | 新增 AA 约定断言（见 §8）；`AGENTS.md §5` 的检查描述同步 |
| `tools/SmaaTools/fetch_luts.py`（新）、`reference/SMAA/*`（新） | LUT 获取、哈希与 MIT 许可 |
| `docs/antialiasing/0001-anti-aliasing-smaa-plan.md`、`AGENTS.md`（§3.1 文件表、§3.3 pass 顺序、新增 §3.13、§9 已知限制、§5 开关表）、`docs/decision-log.md`（新一节） | 文档同步 |

## 7. 分阶段实施

**P0 — LUT 与许可（半天）**
- 写 `fetch_luts.py`，拉官方 `AreaTex.h` / `SearchTex.h`（固定 commit），导出两个 `.bin`，校验字节数（179,200 / 1,024）与哈希。
- `Smaa.cs` 读嵌入资源；`TSP.Render.csproj` 加 `EmbeddedResource`。
- 出口：`dotnet build` 通过；单测/冒烟确认两张 LUT 长度、头尾抽样字节符合 SMAA 2.9 数据。

**P1 — 管线打通（1 天）**
- 三个片元着色器移植（先用 `#define` 常量，vNdc 全屏三角形，push 16 B metrics）。
- `VulkanRenderer.AntiAliasing.cs`：建 `_smaaSetLayout`/layout/pool/set/三管线、LUT `UploadLevels` 上传、`RecordSmaaPasses`；
  `CreateSwapchainResources` 建 `_ldrImage`/edges/weights 与描述符写入；`Dispose` 清理；`RecordCompositePass` 参数化；`DrawFrame` 分发。
- 先硬编码 `Scene.AntiAliasing` 默认值跑通。
- 出口：Release 构建 0 错误；开窗无 Vulkan 校验错误（开校验层或看 stderr 日志）；`--shot` 能出图；`--aa off` 截图与改动前基线**逐像素一致**（`TSP.Shot --diff` 全 0）。

**P2 — 开关与入口（半天）**
- `AntiAliasingMode`、`Scene.AntiAliasing`、Summary 文案、`--aa` 参数、设置页按钮、每帧写入。
- 出口：实机按 ESC 切 OFF/SMAA 即时生效、不闪不崩；启动日志 `[gpu]` 显示 `SMAA 1x` / `AA off`；窗口 resize、最小化恢复（配 `--minimize-test --frames 240`）不触发 device lost。

**P3 — 画面验收与调参（半天）**
- 固定机位成对截图（`--aa off` / `--aa smaa`，同帧同尺寸），`TSP.Shot` 放大裁切 + 求差：

| 场景 | 命令要点 | 看什么 |
| --- | --- | --- |
| 地面起步 | 默认；`--shot-frame 120` | 船体/发动机轮廓、尾翼/细杆、地面纹理与高光闪烁、太阳光盘 |
| 海边 | `--seaside` | 海岸线水线、波浪高光、泡沫边 |
| 轨道 | `--orbit --alt 200` | 行星地平线、大气边缘、飞船在亮/暗背景交界 |
| 地图 | `--map` | 轨道细线、标记、星点是否被糊掉 |
| VAB | `--vab --vab-demo` | 零件边缘、竖栏图标（UI 应完全不变） |
| 低画质 | `--quality low` 同地面场景 | Low 档也吃到 SMAA |

- 判定：边缘锯齿显著减少；细亮线/星点不被吃没；UI 文字逐像素不变（证明 UI 在 SMAA 之后）；无明显过曝白边或鬼影（1× 无历史帧，理论上不可能有鬼影）。
- 若出现边缘过度柔化/细线被抹：按顺序调 `SMAA_THRESHOLD`（0.1 → 0.05 更敏感 / 0.15 更保守）、`CORNER_ROUNDING`、搜索步数；
  若彩色低对比边漏检：把亮度边换成颜色边（只换入口函数）。
- 出口：六组截图 + 裁切图存 `artifacts/screenshots/aa-*.png`，用户目检确认观感（这一步**停下等用户确认**再继续后续默认值定稿）。

**P4 — 性能与回归（半天）**
- RTX 2060 SUPER 上 `--frames 600` 读 `[frames] … (x fps)`：同场景 `--aa off` vs 默认，1080p 与 4K（`--size 3840x2160`）各一组；记录 ms 差与显存（任务管理器/`nvidia-smi`）。
- 全量 `scripts\run-tests.cmd`：xunit + 冒烟（已知仅 USSA76 12 km / testhost 等既有失败，新增项必须全过）。
- `--minimize-test`、resize、VAB 进出、`--shot` 回读各走一遍。
- 出口：性能数字写进 docs；若 High 档 4×MSAA+SMAA 目检偏软或代价偏高，再和用户确认是否给 High 加"仅 SMAA（关 MSAA）"启动选项（本期只记录数据，不擅自改档位）。

**P5 — 文档与收尾（2 小时）**
- `AGENTS.md`：§3.1 文件表加 `VulkanRenderer.AntiAliasing.cs` / `ShaderSources.Smaa.cs`；§3.3 pass 顺序插 SMAA 三步并写明"在合成之后、UI 之前、只处理显示空间 LDR"；新增 §3.13「抗锯齿（SMAA 1×）」；§9 已知限制补"无 temporal、无运动矢量、无 alpha-to-coverage、无 FXAA"；§5 开关表加 `--aa`；§10 参考加 SMAA 论文/仓库。
- `docs/decision-log.md` 新一节（§56 起）：选型、管线位置、LUT 来源、实测代价、未做项。
- 本轮不 `git commit`/`push`（除非用户明确要求）。

## 8. 验证与冒烟

- **不需要显卡的冒烟**（`tests/TSP.Render.Smoke/Program.cs` 追加，照现有风格）：
  1. `AntiAliasingMode` 默认值与 `Scene.AntiAliasing` 默认是 `Smaa1x`；
  2. 三个 SMAA 着色器源码包含配置常量（THRESHOLD 0.1 / 16 / 8 / 25）、用 `textureLod`、无 sRGB 转换、无 `#define SMAA_GLSL_3` 之类 HLSL 残留；
  3. 帧内顺序断言（源码级）：`RecordComposite` 在 bloom 之后，SMAA 三步在合成之后、`RecordUiPass` 之前；`Off` 分支直接调合成写交换链；
  4. 描述符布局断言：`_smaaSetLayout` 恰 5 个 binding（0..4）且 push constant 16 字节；
  5. LUT 资源长度与抽样（或 `Smaa.cs` 常量 `Width/Height/ByteLength` 断言）；
  6. `Summary` 文案包含 `SMAA 1x`。
- **开窗验证**：见 P1/P3/P4 的出口条件。截图只认程序内 `--shot`，A/B 用 `tools/TSP.Shot --diff`（AGENTS §5）。
- **回归红线**：`Off` 模式画面与改动前逐像素一致；UI overlay 在 SMAA 前后逐像素一致；现有 4× MSAA / Low 单采样路径行为不变。

## 9. 风险与应对

| 风险 | 说明 | 应对 |
| --- | --- | --- |
| 与 4× MSAA 叠加偏软 | SMAA 会对已被 MSAA 平滑过的几何边再混合，边缘可能略柔 | P3 放大对比裁切；阈值/CORNER_ROUNDING 调参；实在不行再议 High 默认档（P4 仅记录数据，不擅自改） |
| 细亮线/星点被抹 | 1–2 px 的线 overlay、星空线段经形态学混合会变淡 | 调 `SMAA_THRESHOLD`；颜色边 vs 亮度边切换；P3 专门用 `--map` 与星空场景验收 |
| 动作中闪烁仍有残留 | SMAA 1× 无时间信息，亚像素几何闪烁只部分改善 | 如实写进 §9 已知限制；真正的运动稳定交给以后的 temporal 方案（另立项） |
| Vulkan 校验/布局错 | 新目标图的 layout、barrier stage/access 写错会在部分驱动上静默或崩 | 严格按 §4.1 表写屏障；开校验层跑一遍；`--minimize-test` 回归 resize 重建路径 |
| BRUTAL API 猜错 | 仓库明确禁止猜 API | 动手前读 `Engine/BRUTAL` 源码/samples 确认 `CreateGraphicsPipeline`、descriptor pool/set、push constant、`UploadLevels` 签名 |
| LUT 用错上传路径 | `UploadPixels(span,w,h,format)` 走 RGBA 假设的 mip 链，会读越界/错位 | 用 `UploadLevels(单层, format, name, Clamped)`（同 `_plumeSpectrumTexture`）；冒烟锁尺寸 |
| 4K 显存 | 三张全屏目标 +83 MB | RTX 2060S 8 GB 足够；Low 档也保留（SMAA 成本远低于 MSAA） |
| 低端/核显性能 | Low 档以前无 AA，现在多 3 个全屏 pass | 实测数据说话；`--aa off` 随时可退；FXAA 可在同一框架追加 |

## 10. 明确不做（Non-goals，本期）

- 不做 temporal AA（SMAA 2×/4×、TAA）、不做 jitter、不需要运动矢量/历史缓冲/重投影。
- 不做 FXAA、DLSS/FSR、SSAA、alpha-to-coverage。
- 不改 MSAA 的启用条件与 `RenderQuality` 语义，不删现有 4× MSAA。
- 不把 AA 选项写入存档/配置文件（沿用设置页其它选项的内存态做法）。
- 不做 SMAA 调试可视化（edges/weights 预览）——需要时临时加、验收后删，不留在正式渲染路径。

## 11. 建议默认值（如无异议按此实施）

| 画质档 | 现状 | 加 SMAA 后（默认） | `--aa off` 时 |
| --- | --- | --- | --- |
| High | 4× MSAA | 4× MSAA + SMAA 1× | 4× MSAA（同现状） |
| Low | 无 AA | SMAA 1×（无 MSAA） | 无 AA（同现状） |
