# AGENTS.md �?ProjectTurtle

乌龟为主角的航天模拟游戏。C# / .NET 10 + BRUTAL 框架，引擎层由我们自己在框架上搭�?
给所有在此仓库工作的编码 agent 的长期上下文与硬性规则�?*动手前先读完本文�?*�?
---

## 1. 现状

脚手架已落地并通过验收（`dotnet build` 0 警告 0 错误）：

- `src/ProjectTurtle.Sim` �?`SimWorld`（SoA + 空闲槽回�?+ 代数句柄）、`FixedStepClock`、`EntityId`
- `src/ProjectTurtle.Render` �?`VulkanRenderer`（前向渲染：阴影 pass + HDR 场景 pass + 色调映射合成 pass，动态渲染）、`Camera`、`MeshPrimitives`（立方体/�?平面）、`Material`（金属度-粗糙度）、`Scene`（含粒子实例）、`CameraRelative`、`ShaderSources`、`ParticleInstance`
- `src/ProjectTurtle` �?入口、GLFW 窗口（`GLFW_NO_API` 交给 Vulkan）、帧循环、`DemoScene`（临时演示内容，接入资产后删除）
- `tests/ProjectTurtle.Smoke` �?33 �?headless 检查（模拟 + 几何 + 相机矩阵 + glTF 导入 + 光源选择 + 点光阴影面映�?+ 粒子系统的过�?确定�?容量/零分�?+ 透明排序 + BRDF LUT + 黑体辐射/燃料参数/尾焰网格），退出码即结�?- 已能出画面：棋盘贴图地面 + glTF 立方体，定向太阳光阴影（2048² 深度图，5×5 PCF�? 3 盏点光（窗口化反平方衰减），第一盏点光的六面阴影�?×512²�?- 光源：`Scene.Lights` 最�?8 盏（`Scene.MaxLights`，与 UBO 和着色器数组同尺寸）；第一盏定向光投射 2048² 阴影；第一盏点光投�?6×512² 六面阴影，由 `Scene.PointShadowEnabled` 控制（示例场景默认开启，`--point-shadow` 让别的场景也能开）；6 个面矩阵�?UBO，push constant 里的 `shadowMatrixIndex` 选择用哪�?- 纹理管线：图片（PNG/BMP，`Stb.Load`）→ CPU 生成 mip �?�?VMA 暂存一次上传全部层�?�?`R8G8B8A8SRGB` 采样；材质带 `BaseColorTexture`/`MetallicRoughnessTexture` 索引�?1 = 无贴图），描述符数组固定 16 �?- 抗锯齿：4× MSAA（颜色与深度同采样数，HDR 场景 pass 只写�?resolve，由软粒�?pass 结束�?resolve 到单采样浮点图，再由合成 pass 写交换链）；HDR 格式支持不了的采样数会自动退�?1×，启动行会打�?`4x MSAA`
- 采样器：每张贴图自带 wrap（Repeat/MirroredRepeat/ClampToEdge）与 min/mag/mip 过滤，来�?glTF `sampler`；设备支持时自动开 8× 各向异性（启动行会打印 `8x anisotropic sampling`�?- 资源定位：`AssetPaths` 从可执行文件所在目录向上找 `assets/`，找不到就抛异常，不猜路�?- glTF 导入：`GltfImporter`（`Brutal.Gltf` �?`GltfLoader`）读静态子集——索引三角网格（位置/法线/UV）、金属度-粗糙度材质、内嵌或 URI 图片；节点层级与 TRS/矩阵变换展开�?`SceneObject`
- 资产生成：`tools/GltfFixture` 可重现地写出 `assets/models/test_cube.gltf`+`.bin`（改 fixture 就重跑它，不要手改产物）
- IBL：`IblMaps.CreateBrdfLut()` �?CPU 上算 split-sum BRDF LUT�?4×64�? 位数据贴图）；程序化天空�?024×512）、辐照度�?2×16）与预过滤镜面链�?12×256�? 级）�?`VulkanRenderer.Ibl.cs` 在启动时**�?GPU 上烘�?*（三个全�?pass，参数走 push constant，不需要描述符集），着色器里用 equirect 映射采样
- 天空盒：同一�?equirect 天空作为背景绘制（全屏三角形 + 相机基向量重建视线），既补上背景又验证映射方�?- 渲染器拆成四个文件以避免工具截断：`VulkanRenderer.cs`（设�?交换�?管线创建/帧循环）、`VulkanRenderer.Passes.cs`（阴影、反射、场景、粒子、色调映�?pass）、`VulkanRenderer.Resources.cs`（交换链尺寸资源、纹�?网格上传、Dispose、与着色器对齐的结构体）、`VulkanRenderer.Ibl.cs`（GPU �?IBL 烘焙�?- HDR 管线：场景渲染到 `R16G16B16A16_SFLOAT` + 4× MSAA，resolve 到单采样浮点图，再由独立的合�?pass �?`Exposure �?ACES �?sRGB �?抖动` 写交换链。所有几�?天空/粒子 pass 一律输�?*线性辐亮度**，不再在着色器里色调映射；`frame.postParams.x` 是曝光。HDR 格式�?`FindSupportedFormat` 选（16F 优先�?2F 兜底），还要求格式支持线性和 MSAA，否则直接抛异常而不是悄悄退�?8 �?- 重要坑：`float[]` �?HDR 贴图上传�?`R16G16B16A16_SFLOAT` 必须先打包成 half�? B/texel）。直接拷 32 �?float 会让驱动把两�?texel 的字节读成一个，画面变成纯色条纹/彩虹带（排查时先怀疑这条）
- HDR IBL：天�?1024×512、辐照度 32×16、预过滤�?512×256�? 级）全部�?RGBA16F，太阳圆盘（峰�?~60）不被截断；启动�?GPU 烘焙（此�?CPU 版本�?1 秒）。天空函数同时存在于烘焙着色器（`ShaderSources.IblBakeHead`）与像素着色器，改天空色要两处一起改
- 平面反射：`Scene.PlanarReflectionEnabled/Height/Strength` + `Material.PlanarReflection`，每帧用**镜像相机**把不透明几何与天空多画一遍到半分辨率反射图（自带深度，`CullMode.None`）。镜像相机的 up **不要取反**（取反后反射图是正立的，采到地面上就成了错的镜像）；镜像 pass 用第二份 frame UBO + 主描述符集的拷贝，着色器�?`frame.mirrorParams.y` 在镜像里裁掉平面以下几何
- 反射探针：`Scene.ReflectionProbeEnabled/Position/Range/Strength` + `Material.ReflectionProbe`。每帧把不透明几何 + 天空画进 **6 �?256² �?HDR array**（采样端�?2D-array 视图 + 与点光阴影同一�?`CubeFace`）；捕获用第三份 frame UBO + 描述符集拷贝，六个面的矩阵复�?UBO 里的 `pointShadowMatrices`，PBR 顶点着色器�?`shadowMatrixIndex >= 0` 时取它；探针天空�?`ProbeSkyFragment` 按面反算方向采天空贴图�?*捕获后每�?mip �?`vkCmdBlitImage` 一次过 6 层下采样**�?56�?28�?4），着色器�?`roughness * (ProbeLevels-1)` �?LOD，所以粗糙金属拿到的是模糊探针而不是硬采样
- 截图：`--screenshot <path>` �?`--frames n` 的最后一帧回读交换链并写 PNG（`VulkanRenderer.SaveLastFrame`，会 `WaitIdle`）。它给的是精确像素、不依赖窗口状态，验收对比优先用它而不是桌面截�?- 透明材质：`Material.AlphaMode`（Opaque/Mask/Blend�? `AlphaCutoff`，glTF 导入映射 alphaMode/alphaCutoff。Mask �?PBR 着色器�?`discard`，仍写深度；**Blend 不在场景 pass 里画**，而是�?`RecordTransparentPass` 在粒�?pass（此时颜�?深度�?resolve、可采样）之后画进独立目标：颜色附件与场景同 MSAA 数、深�?`Load` 只读，混�?`SrcAlpha/OneMinusSrcAlpha`（alpha �?`One/OneMinusSrcAlpha` 累加覆盖率），resolve 后由 composite �?`hdr*(1-a)+rgb` 合成（预�?over）。片元在 `alphaMode == 2` 分支里做**屏幕空间折射**：用 `dot(n, cameraRight/Up)` 把法线转成屏幕偏移去采场景色（强�?`frame.effectParams.w`），再乘 baseColor 当染色、按“表面与背后几何的距离”做软交界淡出。混合物体不进阴�?pass 与反�?pass
- Masked 阴影：太阳阴影另有一�?`_shadowMaskedPipeline`（同一深度状�?+ 深度偏置，多一个片元着色器�?`BaseColorTexture` �?alpha �?`AlphaCutoff` `discard`），所以镂空物体投出的是镂空阴影�?*点光阴影仍是实心�?*（点�?pass 的距离写�?shader 没有 UV/alpha 通道�?- 软粒子：粒子单独一�?pass（scene pass 不再 resolve），颜色附件 `Load` 后由粒子 pass resolve；深度图 `DepthReadOnlyOptimal` 同时作为只读深度附件被采样（`sampler2DMS`�?× 时用 `sampler2D`，靠 `#define MSAA_DEPTH` 切换）。片元用 `invViewProj` 反投影深度得到场景距离，�?`Scene.ParticleSoftDistance` 淡出
- 主深度图必须�?`SampledBit`：软粒子�?SSR 都要采样它。漏掉时带样�?**0**（不是报错），表现为“软粒子不淡出、SSR 一条命中都没有”，排查时先看这�?- 屏幕空间反射：`Scene.ScreenSpaceReflectionEnabled/Strength` + `Material.ScreenSpaceReflection`（push 里的 materialFlags bit 4）。掩码不走额�?G-buffer，而是�?**PBR 给不透明表面�?SSR 开关写�?alpha**�?=反射�?=不反射；blend 保留覆盖率、mask 保留贴图 alpha），SSR pass �?`alpha >= 0.99 && depth < 1` 判断。pass 在粒�?pass 之后（那里颜�?深度才是最终且可采样），对每个像素用法线（由深度重建位置求 `dFdx/dFdy` 叉积）反投影出反射方向，在深度缓冲里步进 40 步（0.15m 起步、每�?×1.12）命中后采样解析后的场景色，置信度在屏幕边缘淡出；composite 里按 `a * strength` 混入
- 帧顺序（�?pass 前先看这里）：太阳阴�?�?点光阴影 �?探针捕获 �?平面反射 �?场景 pass（仅 Opaque/Mask，MSAA、不 resolve）→ 粒子 pass（Load + resolve）→ 透明 pass（独立目�?+ resolve）→ SSR �?bloom �?composite
- 火箭尾焰（运行期 GPU 解算 + 体积积分，坑与验收见 docs/adr/0008-runtime-gpu-plume-solver.md、0009、0010）：`Scene.Plumes[]` / `PlumeCount` / `PlumeTime` + `PlumeInstance`（喷口位置、方向、油门、喷口半径、燃料、大气压、热扰动、`EmissionScale`）。**形态只来自运行期求解器**：`VulkanRenderer.PlumeSim.cs` 每帧在 `Plumes/PlumeSim.cs` 给出的盒子里推进 MUSCL+HLLC（`ShaderSources.PlumeSim.cs`），结果写进每台发动机自己的 3D 存储图；渲染侧是面向相机的四边形，片元把视线裁到场的圆柱里做 96 步分层采样（`s = t²` 向喷口聚 + IGN 抖动）与发射-吸收积分（`PlumeAbsorption = 2.2`，冷气门控不吸收），颜色查 `PlumeSpectrum` 烘出的 `Planck × CIE 1931 → 线性 sRGB` 色度表（set 0 binding 15），噪声细节在 binding 16。`RocketPlume` 只剩热力学解算（`ComputeShape`、`Blackbody`）与推常量打包（`BuildSolvedConstants`）。烘焙场、`--plume-baked`、`tools/PlumeBake` 与 `.plumefield` 已于 2026-12-13 整体删除（ADR-0009 §11.10），只剩这一条路径。**地形交互**：`Scene.GroundPlaneEnabled/Height` + `RocketPlume.ComputeTerrain` 给出撞击距离、壁面射流半径与强度；贴地时用 `p_a_eff = p_a·(1+3·(d_e/h)^1.6)` 抬背压（尾焰变短变粗），并沿地面再积一层**壁面射流**（幂律衰减 + 水跃亮环）。`--plume-test` 是测试台（四台不同燃料/气压 + 一台对地），`--plume-focus N` 单机取景，`--plume-anim-time` 钉住可见流动相位。
- 尾焰的坑（都踩过，别再踩）：① 场盒比可见焰大，行进半径要用 CPU 递过来的发射包络（`stateParams.w`），别用盒宽或球包围盒——采样点摊在空场里会变成「条纹」；② 求解场里存的是**排气质量**（`rho*Y`）与相对密度，环境空气也在盒子里，所以发光必须过排气分数门（`PlumeExhaustFraction`，`smoothstep(0.02,0.12,Y)`），否则被数值扩散的 2% 排气会把整团染亮；③ 场里存的是**静温**，烟粒与谱带辐射温度介于静温与滞止温度之间，剪切修正是 `1+0.06·min(M²,9)`（Mach 3 封顶），且还要乘冻结下限与密度门；④ MSAA 深度要取四个样本的 min（只看 sample 0 会把尾焰裁在错的表面上）；⑤ `--plume-focus 4` 曾因 `cross(up, axis)` 为零向量除零崩溃，朝上/朝下的尾焰取景必须换参考向量。
- 阴影：太阳与点光都是 5×5 PCF�?5 taps）；太阳 pass 仍是纯顶点管线，点光 pass 仍是距离写入 + 片元管线
- Bloom：场�?pass 之后�?HDR resolve 做半分辨�?5 级链（软阈�?13-tap 下采�?�?9-tap tent **加�?*上采样回填），合�?pass �?ACES 前加�?`Scene.BloomIntensity`�?*阈值与强度是显示参考单�?*：预过滤阶段先乘曝光再算亮度，否则整块被太阳照到的地面都会超过阈值，画面糊成一片。每级源纹理各占一�?`set 1` 描述符（�?sampler），resize 时统一重写；上采样�?`Load` + `One/One` 保留下级已有的下采样内容
- 金属黑边（已修，别再改回去）：split-sum 环境 BRDF �?Smith 可见性必须用 **IBL 参数�?k = roughness²/2**，不是解析光�?`(r+1)²/8`。用错时 LUT 在掠射角只剩 ~0.02，金属轮廓反射几乎为零，于是每颗金属球都有一圈黑边（冒烟�?LUT 第一�?texel �?bias �?0.2 兜底）。采样端另外�?`nDotV` 夹到 0.001，避开 LUT 的零�?- 金属观感补充：低粗糙度（<0.35）时把原始天空贴图与预过滤链�?`smoothstep` 混合，避免抛光金属只剩预过滤基级�?12×256）的糊状反射
- 粒子系统：`ProjectTurtle.Sim.ParticleSystem`（SoA + freelist + 自带 xorshift32，固定步长、确定性、`Step/Emit/CopySamples` 零分配）产出世界坐标 `ParticleSample`；渲染层用一�?4096 粒子�?host-visible SSBO + 实例�?billboard（每粒子 6 顶点，无顶点缓冲），加性混合（One/One）、深度测试开/写入关，因此不需要排序。`Scene.Particles` + `Scene.ParticleCount` 由帧循环做唯一的相机相对提取；示例场景的余烬发射器�?`DemoScene`，`--no-particles` 可关掉做 A/B
- 法线贴图：材质带 `NormalTexture`/`NormalScale`，顶点新增切线（`float4`，w 是副切线手性）；着色器�?Gram-Schmidt 正交化后�?TBN
- 朝向约定：网格三角面按「从外侧看逆时针」编写，管线 `FrontFace = CounterClockwise`；冒烟里逐三角形校验朝向，法线贴图的绿通道�?+Y（OpenGL 风格�?- 天空与主光同向：`VulkanRenderer.BakeIbl(lightDirection)` 用场景主光方向决定天空里日面的位置（烘焙着色器与天空像素着色器共用同一函数�?- 轨道演示：`OrbitScene`（`--orbit`）用 `SimWorld` �?400 km 圆轨道，星球半径 6 371 km 放在 6.7e6 m 外，相机与物体全部在「焦点相对坐标」里提交——这条路径就�?AGENTS �?floating origin 约束的活样例，相机近/远平面要显式放到 1 m / 2e7 m
- 交互：`FlyCamera`（WASD/空格/�?Ctrl 移动，右键拖动视角，Shift 加速，R 复位），窗口标题显示实时 fps
- 窗口可缩放：视口/剪刀�?*动态状�?*（管线不随尺寸重建），`VulkanRenderer.Resize` 重建交换链、image view、深度、HDR 颜色/resolve 图与每图信号量，并重写合�?pass �?HDR 描述符；`VK_ERROR_OUT_OF_DATE_KHR` 不再抛异常，而是�?`SwapchainOutOfDate`，下一帧重�?- 色调映射：ACES 拟合曲线，`Scene.Exposure`（默�?0.7）由合成 pass 在映射前乘到线性辐亮度上；天空、几何与粒子全都走同一条曲线，且都�?HDR �?- 分配约定：渲染循环本身零分配；标题栏 2 Hz 更新会分配几十字节字符串，属于显示层开销，不算破�?- 点光阴影（已跑通，坑都在这，别再踩）：
  1. 目标�?**6 �?2D array 深度�?*（每�?512²），采样�?`sampler2DArray` + 自己�?face/layer/uv；cube image view 在这台机器上写不进深度（早期一层层验证过），别换回 cube view
  2. 存的�?*线性距�?`length(fragment - light) / range`**（Unity/UE 的做法），由片元着色器�?`gl_FragDepth` 写入；采样端直接比较 `distance/range`，没有反投影那一�?  3. **六个面的投影不能像相机那样翻 Y**（`Camera.Projection` �?`Y.Y = -Y.Y` 不要照抄）。阴影面是离屏目标，采样端用的是 GL cubemap 约定；翻�?Y 会让每个面里�?v 上下镜像，查到的 texel 不是真正画出来的那个。`PointShadow.BuildMatrices` �?`PointShadow.FaceUv`（GLSL `CubeFace` �?C# 副本）必须成对维护，冒烟里用矩阵反投影校�?uv/层号，能复现这个错误
  4. **`VkGraphicsPipelineCreateInfo` �?`StageCount` �?`Stages` 是两个字�?*：拷一份太阳阴影的 create info 只换 `Stages`，管线还是按 `StageCount = 1` 只取顶点着色器——片元着色器整个不生效，`discard`、`gl_FragDepth` 全被忽略，存进深度图的是光栅器自带的投影深度（看起来"有物体轮�?，于是很容易误判 pass 正常）。点光管线必须同时改 `StageCount`
  5. push constant 要推�?`Vertex | Fragment`（片元着色器�?`frame.pointShadowParams`）；太阳阴影是纯顶点管线，只�?`Vertex` 就够
  6. 太阳阴影�?*纯顶点管�?*：只要管线里�?shader �?`gl_FragDepth`，早深度测试与光栅器 depth bias 都不可靠�?048² 太阳阴影会退�?  7. 深度写在 late fragment tests 阶段，pass 之后�?barrier �?src stage 要含 `LateFragmentTests`（只�?`EarlyFragmentTests` 不保证写完）
  8. 偏置全在着色器里：先沿**几何法线**（不是法线贴图后的法线，否则逐纹理抖动会啃出麻点）偏移约一�?texel，再加斜率相关的深度偏置 `texelWorld * tanθ / range`；texel 世界尺寸�?`2 * distance / mapSize` 算，换分辨率不用重调
  9. 点光 pass �?`CullMode.None`：地面是单面平面，否则它自己不写深度；写 `gl_FragDepth` 时光栅器 depth bias 失效，管线里也别再开 `DepthBiasEnable` 装作有效
  10. 调试：`--point-shadow-debug` 把阴影项画成灰阶（白=受光、黑=遮挡、灰=超出光源 range），比截 A/B 图快得多；示例场景点光只是补光，默认曝光下阴影本来就�?  11. 已知限制：只有第一盏点光投影；PCF 是面�?5×5�?12² 边缘仍有阶梯）；法线偏移在掠射面上带一�?peter-pan
- 渲染侧已知限制：SSR 只能反射屏幕内的内容（屏幕外/背后的东西没有），法线由深度推导所以曲面和边缘会噪、没有粗糙度模糊；平面反射只支持水平镜面，且只在不透明几何上生效；探针是六面捕获，位置与分辨率固定；金属是“环�?+ 平面/探针/SSR 反射”的组合；粒子只支持加性混合（因此不排序）；bloom 没有 lens dirt / 色差等镜头效果，也没有自动曝光；点光阴影不支�?masked 镂空；反射图是半分辨率、无粗糙度模糊，只在低粗糙度表面上权重高；尾焰走运行期 GPU 解算（慢放的物理推进，尾焰当前不照亮场景）�?8 步、发�?吸收、无激�?CFD）：激波胞是准一维相位的产物，没有斜激波拓扑（亮点是环带而非菱形）、没有小尺度湍流与涡结构，颜色用 32 段光谱近似而非逐谱线传输；地形交互只认显式水平面（`Scene.GroundPlane`），没有屏幕空间深度探测、没有溅射粒子、没有尾焰照明（尾焰当前不照亮地面与机身；早期用点光冒充的方案已判定为错误并删除），热扰动是屏幕空间偏移、不折射真实光线
- 查过 BRUTAL 自带文档与样例，没有阴影参考实现：`docs/` 只有品牌图，`samples/` 里最接近的是 `DemoVulkan.cs`（一个三角形 + 动态渲染），`BeginRendering` 用法与我们一致；框架里与渲染相关的只�?`Brutal.Render.Mesh`、`Brutal.Gltf`、`Brutal.RenderDoc`
- 尚无骨骼动画、玩法、UI

`Engine/BRUTAL/`（上游快照，�?gitignore）与 `_scratch/`（临时物、权限备份）不参与版本管理。发现约定与现实冲突时，先改约定再写代码，不要默默破例�?
## 2. 引擎：BRUTAL 是什�?
**BRUTAL 是框架，不是引擎�?* 它没有编辑器、没有场景图、没有渲染器，上游明确拒绝往这个方向加东西（PR 会被拒）。它提供的是"内核�?底座�?
| �?| 内容 |
| --- | --- |
| 互操�?| `Brutal.Interop` �?C# 直连原生 API 的自定义 interop �?|
| 内存 | `Mem`（Alloc/Realloc/Free）、`Ptr`/`PtrOwner<T>`、非托管分配�?|
| 容器/字符�?| `NativeList<T>`、`String8`、`StringBuilder<byte>`（UTF-8，零分配导向�?|
| 数学 | `Brutal.Numerics`（`float3`/`float4x4`/`int2`/`double3` …）、`Brutal.Maths`（随机数扩展�?|
| 并发 | `Brutal.Concurrency` �?`JobScheduler` 作业系统 |
| 窗口/UI | `Brutal.Glfw`、`Brutal.Sdl`、`Brutal.ImGui`（含 `[TerminalAction]` 游戏内控制台）、`ImPlot` |
| 图形 | `Brutal.Vulkan`（含 `.Abstractions`/`.Vma`）、`Brutal.OpenGl`、`ShaderC`/`Slang`（SPIR-V 编译�?|
| 音频/物理/网络 | `Fmod`、`OpenAl`、`Jolt`、`Box2D`、`RakNet` |
| 资源 | `Gltf`、`Texture`/`Ktx`/`Stb`、`Render.Mesh`（程序化网格）、`ZLib` |

同框架产品：Kitten Space Agency（直接建�?BRUTAL 上）、RimWorld �?Waylith 引擎�?
**这意味着：所有架构决策都是我们的�?* 没有现成�?ECS、场景、序列化、资源管线、UI 布局、输入映射——需要什么就自己写，写之前先确认框架里是不是已经有了�?
## 3. 仓库与工具链

### 目录约定

```
ProjectTurtle/
├── AGENTS.md                 本文件（根目录白名单成员�?├── README.md                 项目简�?+ 构建/运行入口
├── ProjectTurtle.sln         解决方案�? 个项目，�?tests�?├── global.json / Directory.Build.props / NuGet.config / .editorconfig
├── .gitignore / .gitattributes
├── Engine/
�?  └── BRUTAL/               BRUTAL 上游源码快照，只读，不改不提�?├── src/
�?  ├── ProjectTurtle/        可执行程序：入口、窗口、帧循环、启动画�?�?  ├── ProjectTurtle.Sim/    模拟层：时间、轨道、物理、实体（headless，不引用图形包）
�?  └── ProjectTurtle.Render/ 渲染层：Vulkan 设备、管线、资源上�?├── assets/
�?  ├── models/               glTF 源文�?�?  ├── textures/             KTX2
�?  ├── shaders/              GLSL / Slang
�?  └── scenes/               场景、关卡、轨道初始条件（文本格式�?├── tools/                    自建 CLI 工具（网格烘焙、场景转换、着色器编译�?├── tests/                    测试工程与冒烟样�?├── docs/                     设计文档；docs/adr/ 放架构决策记�?├── build/                    构建脚本（是脚本，不是产物）
└── _scratch/                 临时文件、一次性实验、抓取物（默�?gitignore，可随时清空�?```

### 文件放置规则（硬规定�?
**新建任何文件前，先回�?它属于哪个目�?。答不上来就先问，不要先写再找地方放�?*

根目�?*白名�?*，只允许这些：`AGENTS.md`、`README.md`、`LICENSE`、`.gitignore`、`.gitattributes`、`.editorconfig`、`*.sln`、`global.json`、`Directory.Build.props`、`NuGet.config`�?*根目录出现白名单以外的文件，视为缺陷，必须修复�?*

| 目录 | 放什�?| 明确禁止 |
| --- | --- | --- |
| `Engine/BRUTAL/` | 上游源码快照，原样保�?| 游戏代码、补丁、我们的资产�?顺手改一�? |
| `src/<项目>/` | 只放该项目的 `.cs` �?`.csproj` | 资产、脚本、数据文件、别人的实验代码 |
| `assets/` | 运行期要读的资产，按类型分四类子目录 | 源工程文件（.blend/.psd）、未压缩的百 MB 大图、临时导出物 |
| `tools/` | 能独�?`dotnet run` �?CLI 工具，一个工具一个子目录 | 游戏运行期代码、构建产�?|
| `tests/` | 测试工程与冒烟样�?| 手工调试脚本（放 `_scratch/`�?|
| `docs/` | 设计文档、取舍记录、`adr/NNNN-<title>.md` | 代码、资产、截图以外的二进�?|
| `build/` | `*.ps1`/`*.sh` 构建与打包脚�?| `bin/`/`obj/`/`dist/` 等产�?|
| `_scratch/` | 一次性实验、临时日志、下载物、备�?| 任何�?`src/` 引用的东�?|

补充细则�?
1. **一类东西一个位置�?* 同一类文件出现第二个位置就是分类出了问题，先合并再写�?2. **子目录按"用�?分，不按"来源/作�?日期"分�?* 拆子目录的门槛：同类文件 �?5 个，或语义明显不同（�?`assets/models` vs `assets/scenes`）�?3. **临时产物只准待在 `_scratch/`**，它�?`.gitignore`，任何时候删掉都不该影响构建�?4. **构建产物只准待在 `bin/` �?`obj/`**，由 `.gitignore` 排除，禁止手工提交或复制到别处当"发布�?�?5. **第三方源码只准进 `Engine/`（框架）�?`third_party/`（其它库�?*，并在本文件登记：来�?URL、版�?commit、许可证。禁止拷�?`src/`�?6. **单个二进制资�?> 10 MB 不进 git**，走 Git LFS 或在 `assets/` 里留说明 + 下载脚本�?7. 命名：C# 文件 `PascalCase.cs`，文件名 = 主类型名；资产文�?`snake_case`；文�?`NNNN-title.md`；目录名 `PascalCase`（`src/` 下）或小写（`assets/`、`docs/` 下）�?8. 一个文件一个主要类型；`Program.cs` 只做入口与依赖装配，逻辑�?`src/` 对应项目�?9. **提交前自检**：`git status` 里不出现意外路径；根目录没有新增散文件；没有 `bin/`/`obj/`/`*.log`/`*.tmp` 被暂存�?
> 现状提醒：一次权限修复的备份已移�?`_scratch/acl-recovery/`（gitignore，随时可删），根目录保持白名单干净�?
### 误删防护（硬规定�?
用户曾被 AI 误删过整盘文件，这条是红线，不是建议�?
1. **删除前必�?*：打印并人工核对**绝对路径**（`$p = Resolve-Path ...; $p`），确认它确实在 `D:\GameDevelopment\ProjectTurtle` 之内，再执行删除。不要删变量拼接出来的、没打印过的路径�?2. **禁止**对工作区以外的任何路径做删除、移动、改名。沙箱会挡，但规则先于沙箱�?3. **禁止** `Remove-Item -Recurse -Force` 作用于通配符或运算得到的路径；需要批量清理时逐个列举，先 `-WhatIf`�?4. **大范围重写前�?`git commit`**，让每次批量改动都有还原点；删除类操作单独一�?commit，便�?`git revert`�?5. `_scratch/` 是唯一允许"随便清空"的目录，其余目录一律按上面四条走�?6. 发现自己误删：立刻停手，先用 `git status` / `git reflog` 找可恢复的提交，不要用第二个错误去掩盖第一个�?
### Engine/BRUTAL 的规�?
- **只读**：不改、不提交、不在里面放游戏代码。需要补框架缺口就在 `src/` 里包一层�?- 它是独立 git 仓库（`origin` = GitCode 镜像，`upstream` = GitHub 真源），更新方式�?  ```sh
  git -C Engine/BRUTAL fetch upstream main
  git -C Engine/BRUTAL merge --ff-only upstream/main
  ```
- 该仓库内设了 `http.sslVerify=false`（本机证书链不通，且全局 git �?github.com 改写�?ghproxy 代理会超时），只影响这个仓库�?- 更新后先�?`Engine/BRUTAL/README.md` �?`samples/README.md` 有没有变化，再改我们的封装�?
### 工具�?
- **.NET 10 SDK**（必须）、C# 最新版
- 渲染需�?**Vulkan 1.3** 显卡 + 新驱动；调试�?Vulkan SDK 开校验�?- 平台：Windows x64 为主目标；包内含 Windows x64 / Linux x64 / macOS arm64 原生�?- `AllowUnsafeBlocks=true`（BRUTAL �?API 大量�?unsafe/指针�?
### 构建

框架仓库�?*没有 .sln**（上游只�?NuGet 包）�?*我们�?*解决方案是根目录�?`ProjectTurtle.sln`�?
```powershell
# 一条命令跑完全部验收（本机执行策略限制，必须带 Bypass�?powershell -NoProfile -ExecutionPolicy Bypass -File build\verify.ps1

# 或者分�?dotnet build ProjectTurtle.sln
dotnet run --project tests/ProjectTurtle.Smoke           # 冒烟检查，退出码 0 = 全过
dotnet run --project src/ProjectTurtle -- --frames 240   # 开�?240 帧后自动�?```

本机�?**Windows PowerShell 5.1**（没有安�?`pwsh`），且执行策略为 Restricted：脚本要么带 `-ExecutionPolicy Bypass` 运行，要么先 `Set-ExecutionPolicy -Scope CurrentUser RemoteSigned`�?
**本机环境限制（踩过，别重复踩）：**

1. **沙箱内没有外�?*：`dotnet restore` 会卡�?TLS 握手（NU1301）。需要拉新包时，让用户用完整权限跑一�?restore，或把包预置�?NuGet 缓存�?2. **沙箱内没有命名管�?*：Roslyn 编译器与 MSBuild 需�?`\\.\pipe\`，受限模式下�?`MSB3883 / Access to the path '\\.\pipe\LOCAL\dotnet_...' is denied`。编译要么在用户自己的终端跑，要么用完整权限跑�?*不要**为此改项目文件（`UseSharedCompilation=false` 实测无效）�?3. `dotnet` 首次运行会写 `%USERPROFILE%\.dotnet\*.sentinel`，沙箱内被拒时把 `DOTNET_CLI_HOME` 指到 `_scratch/dotnet-home` 可绕过�?4. **单文件读写工具在�?5 万字符处截断**：`VulkanRenderer.cs` 曾两次被写成半截（编译报"应输�?}"）。大文件一律拆分，或改完立刻确认文件尾部还在�?5. 框架的日志会�?`debug.log` 写到**进程当前工作目录**，所以从仓库根启动就会在根目录出�?`debug.log`。它已进 `.gitignore`，发布版需另行配置日志目录�?6. **git 出网依赖 Watt Toolkit（Watt Toolkit / Steam++，进程名 `Steam++`�?*：这台机器的 GitHub 直连是断的（`Failed to connect to github.com port 443`），必须靠它做加速。`git push/fetch`、`dotnet restore`、拉子模块之前先确认它在�?*并且加速已开�?*；如果用户忘了开�?*先提醒用户开 Watt Toolkit，不要反复重试失败的网络操作、也不要为了绕过去改 remote/proxy 配置**。判断方法：`Get-Process Steam++` 有进程只说明应用开着，还要看它的网络加速是否处于启动状态（系统代理 `ProxyEnable` �?hosts 重定向）。CI/无网环境按“没有外网”处理�?
试跑框架自带样例（单文件、`#:package` 直引 NuGet，无需项目文件）：

```sh
cd Engine/BRUTAL
dotnet run samples/Hello/HelloGlfw.cs
dotnet run samples/Demo/DemoVulkan.cs     # 三角�?+ Vulkan + VMA
```

引包方式（版本为 `YYYY.M.P` 日期戳，跟上游发版走，不要用浮动版本）：

```xml
<PackageReference Include="Ahwoo.Brutal.Core" Version="2026.10.4" />
<PackageReference Include="Ahwoo.Brutal.Glfw" Version="2026.10.5" />
<PackageReference Include="Ahwoo.Brutal.Numerics" Version="2026.10.2" />
```

单文件脚本里�?`#:package Ahwoo.Brutal.Glfw@2026.10.5`�?
### 最小启动骨架（已验证的写法�?
```csharp
using Brutal.GlfwApi;
using Brutal.Numerics;

if (!Glfw.Init()) throw new InvalidOperationException("GLFW init failed");
try {
    using var window = Glfw.CreateWindow(new GlfwWindow.CreateInfo {
        Title = "ProjectTurtle", Size = new int2(1280, 720),
        Monitor = GlfwMonitor.Null, Share = null,
    });
    while (!window.ShouldClose) Glfw.PollEvents();
} finally { Glfw.Terminate(); }
```

注意点（都踩过）�?- �?Vulkan 时先碰一�?`_ = Vulkan.GetInstanceProcAddr;`，否�?GLFW 找不�?BRUTAL 自带�?Vulkan loader（`libVulkanEx`，不�?`libvulkan.1`）�?- �?Vulkan 时窗�?hint �?`Glfw.Constants.GLFW_NO_API`；窗口可缩放就要自己重建 swapchain，早期固定尺寸省事�?- 对象�?`using` 并注意声明顺序（先声明的后释放）�?
## 4. 代码约定

- **热路径零分配**：不允许每帧 new 引用类型、闭包、LINQ、字符串拼接、装箱。用 `NativeList<T>`、`Span<T>`、`String8`、池化的非托管内存�?- **数据�?struct，逻辑�?static/非虚方法**，避免深继承层次；大型系统之间通过显式参数传依赖，不搞全局单例（单例只给日志、平台、断言这类）�?- 非托管内存一律走 `Mem.Alloc` + `PtrOwner<T>`/`using`，禁止裸 `Marshal.AllocHGlobal`；分配器对称释放要有注释说明归属�?- 命名空间 `ProjectTurtle.*`；文件级 namespace�? 空格缩进；Allman 大括号（�?BRUTAL 一致）�?- 私有字段 `_camelCase`，公共成�?`PascalCase`，常�?`PascalCase`�?- 错误处理：初始化/资源加载用异常（`InvalidOperationException`/`IOException`，消息带上下文）；帧内热路径不抛异常，用返回�?`bool` 并记日志�?- 注释写英文，文档与对话用中文�?*每条 unsafe 代码说明为什么必�?unsafe�?*
- 不引入第三方大依赖（除官�?`Ahwoo.Brutal.*` 包）。要加库先在本文件里记一笔理由�?
## 5. 本项目架构约定（必须遵守�?
1. **单位**：米、秒、千克、弧度。时间用 `double` 秒。角度只�?UI 层出现�?2. **坐标�?*：右手系、Y 向上、公制。世界坐标用 `double3` 表示（行星际量级），渲染坐标�?`float3`�?3. **浮点原点（floating origin）是硬约�?*：任何时刻只把相机附近的场景送进 GPU；世界坐标→相机相对坐标的转换只在一处做（`RenderExtract`），别处不得出现两套坐标换算�?4. **double 矩阵不能指望框架**：`double3`/`double4` 向量齐全，但 `double2x2/3x3/4x4` �?`Brutal.Numerics` 里是标注 "not well-supported" 的占位实现。轨道运算用向量 + 四元�?自身实现的矩阵，或先降到以焦点为原点的局�?float�?*不要**直接调不存在�?double 矩阵方法�?5. **固定步长模拟**：模�?`1/120s` 固定步、渲染可变帧率；累加�?+ 插值。物理（Jolt）在固定步内跑，不允许在渲染回调里推进世界�?6. **模拟层可 headless**：`ProjectTurtle.Sim` 不引用任何窗�?图形包，能在�?GPU 环境下跑（测试、回放、加速模拟）�?7. **场景表示**：无场景图，用扁平数组：实体 = `(index, generation)` 句柄；组件用 SoA 数组（`NativeList<Position>`、`NativeList<Velocity>` …）。句柄失效必须能检测（generation 不匹配即失效）�?8. **资源管线**：glTF 2.0 静态网�?�?运行�?离线烘焙成二进制；纹�?KTX2；着色器 GLSL �?Slang，构建期�?ShaderC 编成 SPIR-V 并缓存。资源加载失败要打印路径 + 成因，不要静默降级�?9. **确定�?*：模拟用固定步长 + 固定系统顺序（Input �?Sim �?RenderExtract �?Render），随机数走种子�?PRNG（同一 seed 同一序列）：Sim 层用自带�?xorshift32（见 `ParticleSystem`，因为该层只�?Core+Numerics 且要求跨运行稳定），其它地方�?`Brutal.Maths`；禁止用 `DateTime.Now`/`Guid.NewGuid` 影响模拟�?10. **存档**：小端二进制，头部含 magic + 版本 + 校验和；升级路径写在一处�?
## 6. 游戏侧设定（乌龟主角�?
- 主角是一只乌龟：低重心、推进慢、耐冲击，壳既是装甲也是可挂载点（太阳能板、推进器、生命维持）�?- 设计含义：运动数值偏"重且�?，转向与加速有明显惯性；步行/攀爬与飞行是两套控制器；壳受损影响气密与结构强度�?- 技术上：角色控制器与载具控制统一为`ICharacterController`式的参数化实现，别为乌龟另写一套物理�?- 剧情、美术风格、关卡内容不在本文件范围内，�?`docs/`�?
## 7. 许可合规（发布前必须满足，别等到最后）

BRUTAL �?**BRUTAL License v1.0**：基�?MIT，但有署名条件。以 BRUTAL 构建并发布的产品必须�?
1. �?Credits 里放 BRUTAL 版权声明�?2. **游戏开始前显示 BRUTAL logo**（非营利项目、或展示 logo 会损害产品目的时可申请豁免）�?3. 随产品分�?`NOTICE.txt`�?
- logo 源文件在 `Engine/BRUTAL/docs/branding/LOGO_BRUTAL_BLK.png`�?K 版），品牌页 <https://ahwoo.com/brutal-branding>�?- 不想满足这几条就走商业授权�?- 每个 NuGet 包内�?`LICENSES/` 目录是第三方组件许可，分发时保留�?- **实现方式**：启动画面（splash）作为独立模块，logo 显示时长/尺寸可配置，不要硬编码在渲染器里�?
## 8. 验证

没有现成测试框架，验证靠自己建的冒烟样例�?
- 每加一个子系统，配一个能�?`dotnet run` 直接跑的 headless 或单帧示例（参�?`Engine/BRUTAL/samples/Hello`）�?- 提交前至少跑一遍：窗口能开、能关、模拟层 1000 步无异常�?- 性能下限：稳态每�?GC 分配 = 0（用 `GC.GetAllocatedBytesForCurrentThread` 自查）�?
## 9. �?agent 的硬规则

1. **不许凭记忆猜 BRUTAL �?API�?* 写之前先�?`Engine/BRUTAL/<Package>/` 下的源码确认类型与签名，或在 `samples/` 里找现成用法。猜�?API 是最常见的失败方式�?2. **不许�?`Engine/BRUTAL/`�?* 需要框架没有的能力，在 `src/` 里封装�?3. **不许引入 Unity / Godot / MonoGame / ECS 库的概念与代�?*。这里没�?GameObject、Scene、Prefab、MonoBehaviour�?4. **不许�?编辑�?�?* 上游不做，我们也不做；工具走 CLI（`tools/`）�?5. **不许为绕过问题而降低精�?*：航天尺度不接受悄悄改用 float 世界坐标�?6. 大改动前先给方案（文件级清单 + 取舍），等确认再动手；小修补直接做并说明�?7. 环境提示：shell �?PowerShell（Windows）。工作区�?DSH 沙箱 `workspace-write`，写文件限定�?`D:\GameDevelopment\ProjectTurtle` 内。曾出现 `Engine` 目录 ACL 缺权限导致建文件失败（已修复，备份在 `_scratch/acl-recovery/`）�?8. **文件放置遵守 §3 的分类规�?*：根目录白名单之外不放东西，临时产物只进 `_scratch/`，新类型文件先定目录再写。拿不准就问�?9. 与用户交流用中文，代码与注释用英文�?
## 10. 参�?
- 框架源码：`Engine/BRUTAL/`（`README.md`、`samples/README.md`、`CONTRIBUTING.md`�?- 上游�?https://github.com/ahwootech/BRUTAL>
- NuGet�?https://www.nuget.org/profiles/Ahwoo>
- 论坛�?https://forums.ahwoo.com/forums/brutal/>
- 同框架参考项目：Kitten Space Agency�?https://ahwoo.com/app/100000/kitten-space-agency/>�