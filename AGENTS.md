# AGENTS.md — ProjectTurtle

乌龟为主角的航天模拟游戏。C# / .NET 10 + BRUTAL 框架，引擎层由我们自己在框架上搭。

给所有在此仓库工作的编码 agent 的长期上下文与硬性规则。**动手前先读完本文件**。

---

## 1. 现状

脚手架已落地并通过验收（`dotnet build` 0 警告 0 错误）：

- `src/ProjectTurtle.Sim` — `SimWorld`（SoA + 空闲槽回收 + 代数句柄）、`FixedStepClock`、`EntityId`
- `src/ProjectTurtle.Render` — `VulkanRenderer`（前向渲染：阴影 pass + HDR 场景 pass + 色调映射合成 pass，动态渲染）、`Camera`、`MeshPrimitives`（立方体/球/平面）、`Material`（金属度-粗糙度）、`Scene`（含粒子实例）、`CameraRelative`、`ShaderSources`、`ParticleInstance`
- `src/ProjectTurtle` — 入口、GLFW 窗口（`GLFW_NO_API` 交给 Vulkan）、帧循环、`FlyCamera` 与场景：`DemoScene`（临时演示内容，接入资产后删除）、`OrbitScene`（`--orbit`）、`PlumeTestScene` + `PlumeBench`（`--plume-test` 交互试验台）
- `tests/ProjectTurtle.Smoke` — 59 项 headless 检查（模拟 + 几何 + 相机矩阵 + glTF 导入 + 光源选择 + 点光阴影面映射 + 粒子系统的过期/确定性/容量/零分配 + 透明排序 + BRDF LUT + 黑体辐射/燃料参数/尾焰网格 + 尾焰求解器（守恒/边界/网格映射/时间步/盒尺寸）+ 点火时序 + 马赫盘燃料/衰减 + 试验台气压扫程两端 + Waterfall 曲线/密度轴/五层模板（shock 仅占位）/208 B 常量（Outline/ShockPositions/ShockStrengths）/PlumeOutline 五档（λ/x1..x4/S1..S4/A/g/confinement、g 三次曲线与单调、S 在 pr 1→2 淡出）/海平面 seaDamping（1 atm |A|≈0.23、0.3 atm 不变）/负 Gerstner（相位 0/π/2π、牛顿残差、q 夹取、曲率比 3.5–5.0）/出口宽度（1 atm core `Dir.w ≥ ExitRadius`、真空 <）/真空 32 点单调轮廓/BuildDraws 四层恒 4 draw 与 8.1 m 鞘长/锥网格拓扑与缠绕），退出码即结果
- 已能出画面：棋盘贴图地面 + glTF 立方体，定向太阳光阴影（2048² 深度图，5×5 PCF）+ 3 盏点光（窗口化反平方衰减），第一盏点光的六面阴影（6×512²）
- 光源：`Scene.Lights` 最多 8 盏（`Scene.MaxLights`，与 UBO 和着色器数组同尺寸）；第一盏定向光投射 2048² 阴影；第一盏点光投射 6×512² 六面阴影，由 `Scene.PointShadowEnabled` 控制（示例场景默认开启，`--point-shadow` 让别的场景也能开）；6 个面矩阵进 UBO，push constant 里的 `shadowMatrixIndex` 选择用哪个
- 纹理管线：图片（PNG/BMP，`Stb.Load`）→ CPU 生成 mip 链 → VMA 暂存一次上传全部层级 → `R8G8B8A8SRGB` 采样；材质带 `BaseColorTexture`/`MetallicRoughnessTexture` 索引（-1 = 无贴图），描述符数组固定 16 槽
- 抗锯齿：4× MSAA（颜色与深度同采样数，HDR 场景 pass 只写不 resolve，由软粒子 pass 结束时 resolve 到单采样浮点图，再由合成 pass 写交换链）；HDR 格式支持不了的采样数会自动退回 1×，启动行会打印 `4x MSAA`
- 采样器：每张贴图自带 wrap（Repeat/MirroredRepeat/ClampToEdge）与 min/mag/mip 过滤，来自 glTF `sampler`；设备支持时自动开 8× 各向异性（启动行会打印 `8x anisotropic sampling`）
- 资源定位：`AssetPaths` 从可执行文件所在目录向上找 `assets/`，找不到就抛异常，不猜路径
- glTF 导入：`GltfImporter`（`Brutal.Gltf` 的 `GltfLoader`）读静态子集——索引三角网格（位置/法线/UV）、金属度-粗糙度材质、内嵌或 URI 图片；节点层级与 TRS/矩阵变换展开成 `SceneObject`
- 资产生成：`tools/GltfFixture` 可重现地写出 `assets/models/test_cube.gltf`+`.bin`（改 fixture 就重跑它，不要手改产物）
- IBL：`IblMaps.CreateBrdfLut()` 在 CPU 上算 split-sum BRDF LUT（64×64，8 位数据贴图）；程序化天空（1024×512）、辐照度（32×16）与预过滤镜面链（512×256，8 级）由 `VulkanRenderer.Ibl.cs` 在启动时**在 GPU 上烘焙**（三个全屏 pass，参数走 push constant，不需要描述符集），着色器里用 equirect 映射采样
- 天空盒：同一张 equirect 天空作为背景绘制（全屏三角形 + 相机基向量重建视线），既补上背景又验证映射方向
- 渲染器拆成五个文件以避免工具截断：`VulkanRenderer.cs`（设备/交换链/管线创建/帧循环）、`VulkanRenderer.Passes.cs`（阴影、反射、场景、粒子、尾焰、色调映射 pass）、`VulkanRenderer.Resources.cs`（交换链尺寸资源、纹理/网格上传、Dispose、与着色器对齐的结构体）、`VulkanRenderer.Ibl.cs`（GPU 端 IBL 烘焙）、`VulkanRenderer.PlumeSim.cs`（求解器 compute 管线、乒乓缓冲、每台机自己的 3D 显示图）
- HDR 管线：场景渲染到 `R16G16B16A16_SFLOAT` + 4× MSAA，resolve 到单采样浮点图，再由独立的合成 pass 做 `Exposure → ACES → sRGB → 抖动` 写交换链。所有几何/天空/粒子 pass 一律输出**线性辐亮度**，不再在着色器里色调映射；`frame.postParams.x` 是曝光。HDR 格式用 `FindSupportedFormat` 选（16F 优先，32F 兜底），还要求格式支持线性和 MSAA，否则直接抛异常而不是悄悄退回 8 位
- 重要坑：`float[]` 的 HDR 贴图上传进 `R16G16B16A16_SFLOAT` 必须先打包成 half（8 B/texel）。直接拷 32 位 float 会让驱动把两个 texel 的字节读成一个，画面变成纯色条纹/彩虹带（排查时先怀疑这条）
- HDR IBL：天空 1024×512、辐照度 32×16、预过滤链 512×256（8 级）全部是 RGBA16F，太阳圆盘（峰值 ~60）不被截断；启动时 GPU 烘焙（此前 CPU 版本约 1 秒）。天空函数同时存在于烘焙着色器（`ShaderSources.IblBakeHead`）与像素着色器，改天空色要两处一起改
- 平面反射：`Scene.PlanarReflectionEnabled/Height/Strength` + `Material.PlanarReflection`，每帧用**镜像相机**把不透明几何与天空多画一遍到半分辨率反射图（自带深度，`CullMode.None`）。镜像相机的 up **不要取反**（取反后反射图是正立的，采到地面上就成了错的镜像）；镜像 pass 用第二份 frame UBO + 主描述符集的拷贝，着色器按 `frame.mirrorParams.y` 在镜像里裁掉平面以下几何
- 反射探针：`Scene.ReflectionProbeEnabled/Position/Range/Strength` + `Material.ReflectionProbe`。每帧把不透明几何 + 天空画进 **6 层 256² 的 HDR array**（采样端用 2D-array 视图 + 与点光阴影同一套 `CubeFace`）；捕获用第三份 frame UBO + 描述符集拷贝，六个面的矩阵复用 UBO 里的 `pointShadowMatrices`，PBR 顶点着色器在 `shadowMatrixIndex >= 0` 时取它；探针天空由 `ProbeSkyFragment` 按面反算方向采天空贴图。**捕获后每条 mip 用 `vkCmdBlitImage` 一次过 6 层下采样**（256→128→64），着色器按 `roughness * (ProbeLevels-1)` 采 LOD，所以粗糙金属拿到的是模糊探针而不是硬采样
- 截图：`--screenshot <path>` 在 `--frames n` 的最后一帧回读交换链并写 PNG（`VulkanRenderer.SaveLastFrame`，会 `WaitIdle`）。它给的是精确像素、不依赖窗口状态，验收对比优先用它而不是桌面截图
- 透明材质：`Material.AlphaMode`（Opaque/Mask/Blend）+ `AlphaCutoff`，glTF 导入映射 alphaMode/alphaCutoff。Mask 在 PBR 着色器里 `discard`，仍写深度；**Blend 不在场景 pass 里画**，而是由 `RecordTransparentPass` 在粒子 pass（此时颜色/深度已 resolve、可采样）之后画进独立目标：颜色附件与场景同 MSAA 数、深度 `Load` 只读，混合 `SrcAlpha/OneMinusSrcAlpha`（alpha 用 `One/OneMinusSrcAlpha` 累加覆盖率），resolve 后由 composite 按 `hdr*(1-a)+rgb` 合成（预乘 over）。片元在 `alphaMode == 2` 分支里做**屏幕空间折射**：用 `dot(n, cameraRight/Up)` 把法线转成屏幕偏移去采场景色（强度 `frame.effectParams.w`），再乘 baseColor 当染色、按“表面与背后几何的距离”做软交界淡出。混合物体不进阴影 pass 与反射 pass
- Masked 阴影：太阳阴影另有一条 `_shadowMaskedPipeline`（同一深度状态 + 深度偏置，多一个片元着色器按 `BaseColorTexture` 的 alpha 与 `AlphaCutoff` `discard`），所以镂空物体投出的是镂空阴影。**点光阴影仍是实心的**（点光 pass 的距离写入 shader 没有 UV/alpha 通道）
- 软粒子：粒子单独一个 pass（scene pass 不再 resolve），颜色附件 `Load` 后由粒子 pass resolve；深度图 `DepthReadOnlyOptimal` 同时作为只读深度附件被采样（`sampler2DMS`，1× 时用 `sampler2D`，靠 `#define MSAA_DEPTH` 切换）。片元用 `invViewProj` 反投影深度得到场景距离，按 `Scene.ParticleSoftDistance` 淡出
- 主深度图必须带 `SampledBit`：软粒子和 SSR 都要采样它。漏掉时带样是 **0**（不是报错），表现为“软粒子不淡出、SSR 一条命中都没有”，排查时先看这里
- 屏幕空间反射：`Scene.ScreenSpaceReflectionEnabled/Strength` + `Material.ScreenSpaceReflection`（push 里的 materialFlags bit 4）。掩码不走额外 G-buffer，而是让 **PBR 给不透明表面把 SSR 开关写进 alpha**（1=反射，0=不反射；blend 保留覆盖率、mask 保留贴图 alpha），SSR pass 用 `alpha >= 0.99 && depth < 1` 判断。pass 在粒子 pass 之后（那里颜色/深度才是最终且可采样），对每个像素用法线（由深度重建位置求 `dFdx/dFdy` 叉积）反投影出反射方向，在深度缓冲里步进 40 步（0.15m 起步、每步 ×1.12）命中后采样解析后的场景色，置信度在屏幕边缘淡出；composite 里按 `a * strength` 混入
- 帧顺序（改 pass 前先看这里）：太阳阴影 → 点光阴影 → 探针捕获 → 平面反射 → 场景 pass（仅 Opaque/Mask，MSAA、不 resolve）→ 粒子 pass（Load + resolve）→ 透明 pass（独立目标 + resolve）→ SSR → bloom → composite
- 火箭尾焰（默认 **Waterfall 式分层参数化**，坑与验收见 `docs/adr/0011-waterfall-plume-system.md`、`docs/0013-waterfall-plume-plan.md`）：`Scene.Plumes[]` / `PlumeCount` / `PlumeTime` + `PlumeInstance`（喷口位置、方向、油门、喷口半径、燃料、大气压、热扰动、`EmissionScale`）。**默认形态来自参数曲线**：`Plumes/WaterfallPlume.cs` 给每种燃料 5 层模板（`core`/`sheath`/`haze`/`shock`/`glow`），但**只画 4 层**：`BuildDraws` 跳过 `shock`，只发 `core`/`sheath`/`haze`/`glow`，`MaxDrawsPerPlume = 4`；`shock` 模板层只保留层位/兼容性（物理振幅来自 `PlumeOutline`，不再读它的 `Brightness`）。所有标量都是 `WaterfallCurve`（按归一化密度 `d = pow(clamp(p_atm, 0, 1), 0.5128)` 线性插值、端点夹住），所以气压响应**每帧瞬时、无缝无极**，没有 compute、没有 3D 存储图、没有重采样。渲染是共享单位开口锥（`Plumes/WaterfallMesh.cs`，缝顶点共享，渲染器用 64×48），顶点按物理边界波做径向缩放（`push.shape` 的旧膨胀项仅为布局保留、shader 不再消费），片元做平面化 Fresnel、UV 轴向渐变、径向衰减、滚动 `plumeNoise`，以及**物理边界波 + 显式激波站位**：新增 `Plumes/PlumeOutline.cs`，每帧由 `RocketPlume.ComputeShape` 给出 `β = shape.ExpansionAngle`（欠膨胀 Prandtl-Meyer 为正、过膨胀斜激波为负）、`λ = shape.CellLength`、`L_d = 2.5λ`，并用 `confinement = smoothstep(5, 200 Pa, p_atm·101325)` 做稀薄气体门控：`lipMixing = 0.08 + 0.10·min(|tanβ|,1)`、`A = clamp((tanβ − lipMixing)·λ/(2πR_e), ±0.45)·confinement`，再乘海平面阻尼 `seaDamping = 1 − 0.45·smoothstep(0.55, 1.0, p_atm)`（1 atm `|A|≈0.23`，0.3 atm 及以下不受影响）、`g = clamp(0.02 + 0.98·(1−p_atm)^3, 0.02, 1.0)`（三次曲线，不做 `pr` 分支）；海平面 `g≈0.02`、0.3 atm `g≈0.36`、0.1 atm `g≈0.73`、真空 `g=1`，所以真空 `A=0`。轮廓用**负 Gerstner 剖面**：`G(θ)=cosθ`，相位映射 `2πx/λ = θ + q·sinθ`（`q=0.35`，牛顿迭代 4 次），包络 `R/R_e = 1 + g·x/R_e + |A|·G(θ)·e^(−x/L_d)·smoothstep(0, 0.08λ, x)`；相位 0 在出口、正好是**圆峰**，半波长处是**尖谷**，中心差分曲率比 `|trough/crest|≈4.3`（解析 `((1+q)/(1−q))²`）。它和正弦的区别是非对称：峰宽谷尖，`x=0` 天然最宽，不需要任何正半周压制。**出口宽度**：已删除 `posScale` 正半周压制；Gerstner 用 `|A|`，相位 0 落在圆峰，出口天然就是最宽处，只保留 `smoothstep(0, 0.08λ, x)` 的小喷口 ramp；core 的 `RadiusScale` 是 0.90（真空）→1.02（海平面），1 atm 的 `Dir.w` 略大于 `ExitRadius`。扩散宽度全程约 5.6×，低压端变化率天然更快（三次曲线，不是台阶）；sheath/haze 的 `FadeIn` 已减半（鞘 0.020–0.045、雾 0.05–0.08）。`BuildDraws` 用 `stationReach = max(shape.PlumeLength, plume.Length) × 1.20 × 1.35` 作为站位截断，算出 4 个显式站位：`x₁ = MachDiskPosition`（有马赫盘时）否则 `0.55λ`，`x_i = x₁ + (i−1)λ`；`S_i = clamp(shape.ShockStrength,0,1)·confinement·(1 − smoothstep(1.0, 2.0, shape.PressureRatio))`（等强，`pr` 在 1→2 之间连续淡出：1 atm 与 0.3 atm 仍有弱亮结，0.2 atm 已基本没有，0.1 atm 及以下为 0；超出 `visibleLength` 的站直接置 0）。着色器在站位处只画**轴线小亮结**：径向 `exp(−(r/0.28)²)·(1−smoothstep(0.55,0.95,r))`、轴向 `exp(−((x−x_i)/(0.10λ))²)`、增益 2.5、白混 15%，不是横贯焰体的亮带。层长按 `max(shape.PlumeLength, plume.Length) × 1.20 × LengthScale`（core 0.55 / sheath 1.35 / haze 1.60 / glow 0.10），1 atm 的鞘约 **8.1 m**；每层 `Outline.x = A × ShockResponse`（core 1.0 / sheath 0.8 / haze 0.5 / glow 0），`λ/g/L_d/站位/强度` 各层相同。push 为 **208 B**（十三个 `vec4`：`Outline=(A,λ,g,L_d)`、`ShockPositions=(x₁..x₄)`、`ShockStrengths=(S₁..S₄)`），仍只画 4 层。**气压响应**：过膨胀（海平面）`A<0`，第一胞先收腰再鼓出，尾端淡出后约 3 个亮结可见；0.1 atm 欠膨胀 `A>0`、`S=0`（没有亮结）；真空 `confinement=0` → `A=0、S=0、g=1`，没有驻波也没有亮结，只有单调变宽的大扩散。参数随 `p_atm` 连续变化、不增加 draw。`One/One` 加性、深度 `LEqual` 不写、`CullMode = Front`，每层推 208 B（启动检查 `maxPushConstantsSize`）。pass 记录在粒子 pass 里、resolve 之前；颜色仍走 `RocketPlume.Blackbody` + `BandColor`/`Bands`，不接 `plumeSpectrum`。**求解器路径保留**：`--plume-style solver`（默认 `waterfall`）或试验台 `P` 键切换，`RocketPlume.ComputeShape`/`BuildSolvedConstants`、`VulkanRenderer.PlumeSim.cs` 与 compute、3D 显示图都还在；`--plume-bake`/梯级预热等 solver-only 开关在默认路径只提示一次并丢弃。点火瞬态照旧：`ProjectTurtle.Sim.EngineIgnition` 是纯函数（阀门提前量 60 ms、点火闪光、室压超调与 18 Hz 振铃、起动激波 120 ms 扫过全场），程序每帧按 `PlumeInstance.IgnitionTime` 求值写回 `Ignition`；`--plume-ignition <s>` 冻结在某一秒，`--no-plume-ignition` 让所有发动机直接处于额定状态。**地形交互**（`Scene.GroundPlaneEnabled/Height`、`p_a_eff = p_a·(1+3·(d_e/h)^1.6)`、壁面射流）与 `--plume-dump` 是求解器路径的能力，默认路径没有壁面射流层。0012 的「快速定常解/重采样/伺服」路线已被 0013 取代，默认路径不需要等稳定或重播。
- 尾焰求解器路径的坑（仅 `--plume-style solver`；都踩过，别再踩）：① 场盒比可见焰大，行进半径要用 CPU 递过来的发射包络（`stateParams.w`），别用盒宽或球包围盒——采样点摊在空场里会变成「条纹」；② 求解场里存的是**排气质量**（`rho·Y`）与相对密度，环境空气也在盒子里，所以发光必须过排气分数门（`PlumeExhaustFraction`，`smoothstep(0.02,0.12,Y)`），否则被数值扩散的 2% 排气会把整团染亮；③ 场里存的是**静温**，烟粒与谱带辐射温度介于静温与滞止温度之间，剪切修正是 `1+0.06·min(M²,9)`（Mach 3 封顶），还要乘冻结门（只有超声速膨胀才冻结）与密度门；④ MSAA 深度要取四个样本的 min（只看 sample 0 会把尾焰裁在错的表面上）；⑤ `--plume-focus 4` 曾因 `cross(up, axis)` 为零向量除零崩溃，朝上/朝下的尾焰取景必须换参考向量。
- 求解器路径的可见运动与尾部外形（仅 `--plume-style solver`；2026-12-13 重做，**别再加回整条焰的摆动，也别用逐采样阈值抠洞**）：`ShaderSources.Plume` 的 `PlumeEddyField` 在羽流自身柱坐标里查同一张 `plumeNoise` 的**四次投影**（粗涡 / 细应变 / 径向褶皱 / 低轴向频率长条 `lane`），以 `EddyScrollRate = 9.0` 贴图/秒向下游滚动，并由它驱动：① `PlumeShearDisplacement` 只在可见边界带（局部包络半径 0.30–1.40）内位移场查找，幅值 `EddyDisplacement = 0.34 × 局部半径`，轴线上恒为 0；② `PlumeEddyContrast`（`EddyContrast = 0.60`）调制发射与吸收，随 `along` 增强；③ `PlumeDissolveFront` 给出**大尺度**熄灭位置（`0.86 ± 方位/长条/褶皱 − 径向`），以 0.26 盒长的软过渡乘进 `survive` —— **不允许**再逐采样比较阈值，那会把尾部变成"原图抠掉一层像素"；④ `PlumeEdgeNibble = 0.34` 移动径向淡出边界，`fadeStart = 0.58`、宽 0.40，并随 `pinch`（0.40 盒长起收到 0.30 倍）把尾部收窄成尖，外层还有 `0.16 × lane` 的淡晕，外鞘不会突然变黑。方位坐标用**未镜像的原始角度**且频率低（0.8/1.3/0.5）：镜像会把上下表面映射到同一坐标，两侧同进同出，读成整条对称呼吸；频率太高则一条视线内的相位被平均掉，轮廓反而不动。稳态终端淡出 `gateWidth = 0.26`。像素级明度沸腾保留，但按视线命中参数与沿程加权（`PlumeBoil` 返回 `vec2(boil, gate)`），焰芯与近场保持稳定。`PlumeMeander` / `PlumeBreathing` / `PlumeTurbulentWarp` 已删除——它们让整条焰以 2–17 Hz 摆动/呼吸，像插在杆子上，用户判定不符合标准。**涡流场必须用隐式 mip 采样**：改成 `textureLod(..., 0)` 会让尾部亮度翻四倍（texel 噪声穿过熄灭阈值成孤岛，见 ADR-0009 §11.18/§11.19）。**马赫盘**由 `PlumeShockNode` 在交叉点画亮度/去饱和，对比度走 `RocketPlume.MachDiskContrast`（吸收系数轴：氢氧 > 甲烷 > 煤油，烟灰会吞掉交点），并乘 `exp(-MachDiskCellDecay × 胞序)`：第一道盘最亮，越往下游越暗。
- 尾焰试验台（可走动）：`--plume-test` 现在是一个能走进去的场景——指针锁定自由看 + WASD 飞行（`M` 释放鼠标；带 `--frames` 的自动运行不抢光标）、`1`–`5` 开关单台发动机、`←`/`→` 扫全台环境气压、`P` 在 `waterfall` 与 `solver` 两种渲染路径之间切换（纯 A/B：气压、油门、点火时钟都不动，标题栏显示当前路径）。`PlumeBench.cs` 只写 `Scene.Plumes[i]` / `Scene.Plume`：关车是 0.45 s 收油门淡出（`EngineIgnition` 没有关机曲线），再点亮走完整点火瞬态；气压按对数斜坡在 `1 atm … 0` 之间走 0.8 decade/s，默认 1 atm；斜坡底端吸附到**真 0**（模型的真空下限是 1 Pa，低于它的值都是同一物理状态），`--bench-pressure <atm>` 钉住它做可复现截图（0 表示真空）。**五台发动机共享一个环境压**（一间房只有一个气压）。默认 `waterfall` 路径没有求解盒，气压变化直接改曲线、当帧到位，不需要等稳定或重播；只有 `solver` 路径会在盒长/半宽变化超过 `PlumeSimDomain.ReseedGeometryFraction`（10%）或环境压变化超过 `ReseedAmbientDecades`（0.6 decade）时，等输入稳定 `SimReseedSettleSeconds`（0.12 s）后用新域重新播种子、清空乒乓场（`ReseedSimSlot`）。状态（气压 + 渲染路径 + 每台开关）打在窗口标题栏上——项目没有文本渲染器，标题栏就是 HUD。
- 阴影：太阳与点光都是 5×5 PCF（25 taps）；太阳 pass 仍是纯顶点管线，点光 pass 仍是距离写入 + 片元管线
- Bloom：场景 pass 之后从 HDR resolve 做半分辨率 5 级链（软阈值 13-tap 下采样 → 9-tap tent **加性**上采样回填），合成 pass 在 ACES 前加回 `Scene.BloomIntensity`。**阈值与强度是显示参考单位**：预过滤阶段先乘曝光再算亮度，否则整块被太阳照到的地面都会超过阈值，画面糊成一片。每级源纹理各占一个 `set 1` 描述符（单 sampler），resize 时统一重写；上采样用 `Load` + `One/One` 保留下级已有的下采样内容
- 金属黑边（已修，别再改回去）：split-sum 环境 BRDF 的 Smith 可见性必须用 **IBL 参数化 k = roughness²/2**，不是解析光的 `(r+1)²/8`。用错时 LUT 在掠射角只剩 ~0.02，金属轮廓反射几乎为零，于是每颗金属球都有一圈黑边（冒烟用 LUT 第一列 texel 的 bias ≥ 0.2 兜底）。采样端另外把 `nDotV` 夹到 0.001，避开 LUT 的零列
- 金属观感补充：低粗糙度（<0.35）时把原始天空贴图与预过滤链按 `smoothstep` 混合，避免抛光金属只剩预过滤基级（512×256）的糊状反射
- 粒子系统：`ProjectTurtle.Sim.ParticleSystem`（SoA + freelist + 自带 xorshift32，固定步长、确定性、`Step/Emit/CopySamples` 零分配）产出世界坐标 `ParticleSample`；渲染层用一张 4096 粒子的 host-visible SSBO + 实例化 billboard（每粒子 6 顶点，无顶点缓冲），加性混合（One/One）、深度测试开/写入关，因此不需要排序。`Scene.Particles` + `Scene.ParticleCount` 由帧循环做唯一的相机相对提取；示例场景的余烬发射器在 `DemoScene`，`--no-particles` 可关掉做 A/B
- 法线贴图：材质带 `NormalTexture`/`NormalScale`，顶点新增切线（`float4`，w 是副切线手性）；着色器做 Gram-Schmidt 正交化后组 TBN
- 朝向约定：网格三角面按「从外侧看逆时针」编写，管线 `FrontFace = CounterClockwise`；冒烟里逐三角形校验朝向，法线贴图的绿通道为 +Y（OpenGL 风格）
- 天空与主光同向：`VulkanRenderer.BakeIbl(lightDirection)` 用场景主光方向决定天空里日面的位置（烘焙着色器与天空像素着色器共用同一函数）
- 轨道演示：`OrbitScene`（`--orbit`）用 `SimWorld` 跑 400 km 圆轨道，星球半径 6 371 km 放在 6.7e6 m 外，相机与物体全部在「焦点相对坐标」里提交——这条路径就是 AGENTS 里 floating origin 约束的活样例，相机近/远平面要显式放到 1 m / 2e7 m
- 交互：`FlyCamera`（WASD/空格/左 Ctrl 移动，右键拖动视角，Shift 加速，R 复位；构造时传 `capturePointer: true` 则改为指针锁定自由看，`M` 释放/重新锁定），窗口标题显示实时 fps
- 窗口可缩放：视口/剪刀是**动态状态**（管线不随尺寸重建），`VulkanRenderer.Resize` 重建交换链、image view、深度、HDR 颜色/resolve 图与每图信号量，并重写合成 pass 的 HDR 描述符；`VK_ERROR_OUT_OF_DATE_KHR` 不再抛异常，而是置 `SwapchainOutOfDate`，下一帧重建
- 色调映射：ACES 拟合曲线，`Scene.Exposure`（默认 0.7）由合成 pass 在映射前乘到线性辐亮度上；天空、几何与粒子全都走同一条曲线，且都是 HDR 源
- 分配约定：渲染循环本身零分配；标题栏 2 Hz 更新会分配几十字节字符串，属于显示层开销，不算破例
- 点光阴影（已跑通，坑都在这，别再踩）：
  1. 目标是 **6 层 2D array 深度图**（每面 512²），采样用 `sampler2DArray` + 自己算 face/layer/uv；cube image view 在这台机器上写不进深度（早期一层层验证过），别换回 cube view
  2. 存的是**线性距离 `length(fragment - light) / range`**（Unity/UE 的做法），由片元着色器的 `gl_FragDepth` 写入；采样端直接比较 `distance/range`，没有反投影那一步
  3. **六个面的投影不能像相机那样翻 Y**（`Camera.Projection` 的 `Y.Y = -Y.Y` 不要照抄）。阴影面是离屏目标，采样端用的是 GL cubemap 约定；翻了 Y 会让每个面里的 v 上下镜像，查到的 texel 不是真正画出来的那个。`PointShadow.BuildMatrices` 与 `PointShadow.FaceUv`（GLSL `CubeFace` 的 C# 副本）必须成对维护，冒烟里用矩阵反投影校验 uv/层号，能复现这个错误
  4. **`VkGraphicsPipelineCreateInfo` 的 `StageCount` 与 `Stages` 是两个字段**：拷一份太阳阴影的 create info 只换 `Stages`，管线还是按 `StageCount = 1` 只取顶点着色器——片元着色器整个不生效，`discard`、`gl_FragDepth` 全被忽略，存进深度图的是光栅器自带的投影深度（看起来"有物体轮廓"，于是很容易误判 pass 正常）。点光管线必须同时改 `StageCount`
  5. push constant 要推到 `Vertex | Fragment`（片元着色器读 `frame.pointShadowParams`）；太阳阴影是纯顶点管线，只推 `Vertex` 就够
  6. 太阳阴影用**纯顶点管线**：只要管线里有 shader 写 `gl_FragDepth`，早深度测试与光栅器 depth bias 都不可靠，2048² 太阳阴影会退化
  7. 深度写在 late fragment tests 阶段，pass 之后的 barrier 的 src stage 要含 `LateFragmentTests`（只等 `EarlyFragmentTests` 不保证写完）
  8. 偏置全在着色器里：先沿**几何法线**（不是法线贴图后的法线，否则逐纹理抖动会啃出麻点）偏移约一个 texel，再加斜率相关的深度偏置 `texelWorld * tanθ / range`；texel 世界尺寸按 `2 * distance / mapSize` 算，换分辨率不用重调
  9. 点光 pass 要 `CullMode.None`：地面是单面平面，否则它自己不写深度；写 `gl_FragDepth` 时光栅器 depth bias 失效，管线里也别再开 `DepthBiasEnable` 装作有效
  10. 调试：`--point-shadow-debug` 把阴影项画成灰阶（白=受光、黑=遮挡、灰=超出光源 range），比截 A/B 图快得多；示例场景点光只是补光，默认曝光下阴影本来就淡
  11. 已知限制：只有第一盏点光投影；PCF 是面内 5×5（512² 边缘仍有阶梯）；法线偏移在掠射面上带一点 peter-pan
- 渲染侧已知限制：SSR 只能反射屏幕内的内容（屏幕外/背后的东西没有），法线由深度推导所以曲面和边缘会噪、没有粗糙度模糊；平面反射只支持水平镜面，且只在不透明几何上生效；探针是六面捕获，位置与分辨率固定；金属是“环境 + 平面/探针/SSR 反射”的组合；粒子只支持加性混合（因此不排序）；bloom 没有 lens dirt / 色差等镜头效果，也没有自动曝光；点光阴影不支持 masked 镂空；反射图是半分辨率、无粗糙度模糊，只在低粗糙度表面上权重高；尾焰默认是 Waterfall 式分层锥壳（每台 4 层、最多 4 次加性 draw）：体积感来自平面化 Fresnel + 径向衰减 + 层叠而非积分，马赫盘是轴对称物理边界驻波（负 Gerstner：`p=θ+q sinθ`、`cosθ`、q=0.35、圆峰/尖谷曲率比≈4.3，加 4 个显式站位的轴线软斑（σr=0.28R、σx=0.10λ、增益 2.5）），Gerstner 是显示剖面、不是真实激波面；站位是解析近似、亮结是软斑，不做真实激波求解，网格尺度涡与激波/剪切层干涉不计算，没有尾焰照明、没有折射/热扰动；`--plume-style solver` 路径仍是运行期求解器的体积积分（96 步、发射-吸收）：求解器是 3D Euler（MUSCL+HLLC、96×96×112、无湍流模型），网格尺度以下的涡与激波/剪切层干涉没有解析出来，慢放倍率由每帧步数预算决定（整个场景共享 16 步，5 台机每台约 3 步），不是 1:1 实时；颜色用 32 段光谱近似而非逐谱线传输；地形交互只认显式水平面（`Scene.GroundPlane`），没有屏幕空间深度探测、没有溅射粒子，热扰动是屏幕空间偏移、不折射真实光线
- 查过 BRUTAL 自带文档与样例，没有阴影参考实现：`docs/` 只有品牌图，`samples/` 里最接近的是 `DemoVulkan.cs`（一个三角形 + 动态渲染），`BeginRendering` 用法与我们一致；框架里与渲染相关的只有 `Brutal.Render.Mesh`、`Brutal.Gltf`、`Brutal.RenderDoc`
- 尚无骨骼动画、玩法、UI

`Engine/BRUTAL/`（上游快照，已 gitignore）与 `_scratch/`（临时物、权限备份）不参与版本管理。发现约定与现实冲突时，先改约定再写代码，不要默默破例。

## 2. 引擎：BRUTAL 是什么

**BRUTAL 是框架，不是引擎。** 它没有编辑器、没有场景图、没有渲染器，上游明确拒绝往这个方向加东西（PR 会被拒）。它提供的是"内核级"底座：

| 层 | 内容 |
| --- | --- |
| 互操作 | `Brutal.Interop` — C# 直连原生 API 的自定义 interop 层 |
| 内存 | `Mem`（Alloc/Realloc/Free）、`Ptr`/`PtrOwner<T>`、非托管分配器 |
| 容器/字符串 | `NativeList<T>`、`String8`、`StringBuilder<byte>`（UTF-8，零分配导向） |
| 数学 | `Brutal.Numerics`（`float3`/`float4x4`/`int2`/`double3` …）、`Brutal.Maths`（随机数扩展） |
| 并发 | `Brutal.Concurrency` — `JobScheduler` 作业系统 |
| 窗口/UI | `Brutal.Glfw`、`Brutal.Sdl`、`Brutal.ImGui`（含 `[TerminalAction]` 游戏内控制台）、`ImPlot` |
| 图形 | `Brutal.Vulkan`（含 `.Abstractions`/`.Vma`）、`Brutal.OpenGl`、`ShaderC`/`Slang`（SPIR-V 编译） |
| 音频/物理/网络 | `Fmod`、`OpenAl`、`Jolt`、`Box2D`、`RakNet` |
| 资源 | `Gltf`、`Texture`/`Ktx`/`Stb`、`Render.Mesh`（程序化网格）、`ZLib` |

同框架产品：Kitten Space Agency（直接建在 BRUTAL 上）、RimWorld 的 Waylith 引擎。

**这意味着：所有架构决策都是我们的。** 没有现成的 ECS、场景、序列化、资源管线、UI 布局、输入映射——需要什么就自己写，写之前先确认框架里是不是已经有了。

## 3. 仓库与工具链

### 目录约定

```
ProjectTurtle/
├── AGENTS.md                 本文件（根目录白名单成员）
├── README.md                 项目简介 + 构建/运行入口
├── ProjectTurtle.sln         解决方案（5 个项目，含 tests 与 tools）
├── global.json / Directory.Build.props / NuGet.config / .editorconfig
├── .gitignore / .gitattributes
├── Engine/
│   └── BRUTAL/               BRUTAL 上游源码快照，只读，不改不提交
├── src/
│   ├── ProjectTurtle/        可执行程序：入口、窗口、帧循环、启动画面
│   ├── ProjectTurtle.Sim/    模拟层：时间、轨道、物理、实体（headless，不引用图形包）
│   └── ProjectTurtle.Render/ 渲染层：Vulkan 设备、管线、资源上传
├── assets/
│   ├── models/               glTF 源文件
│   ├── textures/             KTX2
│   ├── shaders/              GLSL / Slang
│   └── scenes/               场景、关卡、轨道初始条件（文本格式）
├── tools/                    自建 CLI 工具（网格烘焙、场景转换、着色器编译）
├── tests/                    测试工程与冒烟样例
├── docs/                     设计文档；docs/adr/ 放架构决策记录
├── build/                    构建脚本（是脚本，不是产物）
└── _scratch/                 临时文件、一次性实验、抓取物（默认 gitignore，可随时清空）
```

### 文件放置规则（硬规定）

**新建任何文件前，先回答"它属于哪个目录"。答不上来就先问，不要先写再找地方放。**

根目录**白名单**，只允许这些：`AGENTS.md`、`README.md`、`LICENSE`、`.gitignore`、`.gitattributes`、`.editorconfig`、`*.sln`、`global.json`、`Directory.Build.props`、`NuGet.config`。**根目录出现白名单以外的文件，视为缺陷，必须修复。**

| 目录 | 放什么 | 明确禁止 |
| --- | --- | --- |
| `Engine/BRUTAL/` | 上游源码快照，原样保留 | 游戏代码、补丁、我们的资产、"顺手改一下" |
| `src/<项目>/` | 只放该项目的 `.cs` 与 `.csproj` | 资产、脚本、数据文件、别人的实验代码 |
| `assets/` | 运行期要读的资产，按类型分四类子目录 | 源工程文件（.blend/.psd）、未压缩的百 MB 大图、临时导出物 |
| `tools/` | 能独立 `dotnet run` 的 CLI 工具，一个工具一个子目录 | 游戏运行期代码、构建产物 |
| `tests/` | 测试工程与冒烟样例 | 手工调试脚本（放 `_scratch/`） |
| `docs/` | 设计文档、取舍记录、`adr/NNNN-<title>.md` | 代码、资产、截图以外的二进制 |
| `build/` | `*.ps1`/`*.sh` 构建与打包脚本 | `bin/`/`obj/`/`dist/` 等产物 |
| `_scratch/` | 一次性实验、临时日志、下载物、备份 | 任何被 `src/` 引用的东西 |

补充细则：

1. **一类东西一个位置。** 同一类文件出现第二个位置就是分类出了问题，先合并再写。
2. **子目录按"用途"分，不按"来源/作者/日期"分。** 拆子目录的门槛：同类文件 ≥ 5 个，或语义明显不同（如 `assets/models` vs `assets/scenes`）。
3. **临时产物只准待在 `_scratch/`**，它进 `.gitignore`，任何时候删掉都不该影响构建。
4. **构建产物只准待在 `bin/` 与 `obj/`**，由 `.gitignore` 排除，禁止手工提交或复制到别处当"发布版"。
5. **第三方源码只准进 `Engine/`（框架）或 `third_party/`（其它库）**，并在本文件登记：来源 URL、版本/commit、许可证。禁止拷进 `src/`。
6. **单个二进制资产 > 10 MB 不进 git**，走 Git LFS 或在 `assets/` 里留说明 + 下载脚本。
7. 命名：C# 文件 `PascalCase.cs`，文件名 = 主类型名；资产文件 `snake_case`；文档 `NNNN-title.md`；目录名 `PascalCase`（`src/` 下）或小写（`assets/`、`docs/` 下）。
8. 一个文件一个主要类型；`Program.cs` 只做入口与依赖装配，逻辑进 `src/` 对应项目。
9. **提交前自检**：`git status` 里不出现意外路径；根目录没有新增散文件；没有 `bin/`/`obj/`/`*.log`/`*.tmp` 被暂存。

> 现状提醒：一次权限修复的备份已移入 `_scratch/acl-recovery/`（gitignore，随时可删），根目录保持白名单干净。

### 误删防护（硬规定）

用户曾被 AI 误删过整盘文件，这条是红线，不是建议：

1. **删除前必须**：打印并人工核对**绝对路径**（`$p = Resolve-Path ...; $p`），确认它确实在 `D:\GameDevelopment\ProjectTurtle` 之内，再执行删除。不要删变量拼接出来的、没打印过的路径。
2. **禁止**对工作区以外的任何路径做删除、移动、改名。沙箱会挡，但规则先于沙箱。
3. **禁止** `Remove-Item -Recurse -Force` 作用于通配符或运算得到的路径；需要批量清理时逐个列举，先 `-WhatIf`。
4. **大范围重写前先 `git commit`**，让每次批量改动都有还原点；删除类操作单独一个 commit，便于 `git revert`。
5. `_scratch/` 是唯一允许"随便清空"的目录，其余目录一律按上面四条走。
6. 发现自己误删：立刻停手，先用 `git status` / `git reflog` 找可恢复的提交，不要用第二个错误去掩盖第一个。

### Engine/BRUTAL 的规则

- **只读**：不改、不提交、不在里面放游戏代码。需要补框架缺口就在 `src/` 里包一层。
- 它是独立 git 仓库（`origin` = GitCode 镜像，`upstream` = GitHub 真源），更新方式：
  ```sh
  git -C Engine/BRUTAL fetch upstream main
  git -C Engine/BRUTAL merge --ff-only upstream/main
  ```
- 该仓库内设了 `http.sslVerify=false`（本机证书链不通，且全局 git 把 github.com 改写到 ghproxy 代理会超时），只影响这个仓库。
- 更新后先看 `Engine/BRUTAL/README.md` 与 `samples/README.md` 有没有变化，再改我们的封装。

### 工具链

- **.NET 10 SDK**（必须）、C# 最新版
- 渲染需要 **Vulkan 1.3** 显卡 + 新驱动；调试装 Vulkan SDK 开校验层
- 平台：Windows x64 为主目标；包内含 Windows x64 / Linux x64 / macOS arm64 原生库
- `AllowUnsafeBlocks=true`（BRUTAL 的 API 大量是 unsafe/指针）

### 构建

框架仓库里**没有 .sln**（上游只发 NuGet 包）；**我们的**解决方案是根目录的 `ProjectTurtle.sln`：

```powershell
# 一条命令跑完全部验收（本机执行策略限制，必须带 Bypass）
powershell -NoProfile -ExecutionPolicy Bypass -File build\verify.ps1

# 或者分步
dotnet build ProjectTurtle.sln
dotnet run --project tests/ProjectTurtle.Smoke           # 冒烟检查，退出码 0 = 全过
dotnet run --project src/ProjectTurtle -- --frames 240   # 开窗 240 帧后自动关
```

本机是 **Windows PowerShell 5.1**（没有安装 `pwsh`），且执行策略为 Restricted：脚本要么带 `-ExecutionPolicy Bypass` 运行，要么先 `Set-ExecutionPolicy -Scope CurrentUser RemoteSigned`。

**本机环境限制（踩过，别重复踩）：**

1. **沙箱内没有外网**：`dotnet restore` 会卡在 TLS 握手（NU1301）。需要拉新包时，让用户用完整权限跑一次 restore，或把包预置到 NuGet 缓存。
2. **沙箱内没有命名管道**：Roslyn 编译器与 MSBuild 需要 `\\.\pipe\`，受限模式下报 `MSB3883 / Access to the path '\\.\pipe\LOCAL\dotnet_...' is denied`。编译要么在用户自己的终端跑，要么用完整权限跑。**不要**为此改项目文件（`UseSharedCompilation=false` 实测无效）。
3. `dotnet` 首次运行会写 `%USERPROFILE%\.dotnet\*.sentinel`，沙箱内被拒时把 `DOTNET_CLI_HOME` 指到 `_scratch/dotnet-home` 可绕过。
4. **单文件读写工具在约 5 万字符处截断**：`VulkanRenderer.cs` 曾两次被写成半截（编译报"应输入 }"）。大文件一律拆分，或改完立刻确认文件尾部还在。
5. 框架的日志会把 `debug.log` 写到**进程当前工作目录**，所以从仓库根启动就会在根目录出现 `debug.log`。它已进 `.gitignore`，发布版需另行配置日志目录。
6. **git 出网依赖 Watt Toolkit（Watt Toolkit / Steam++，进程名 `Steam++`）**：这台机器的 GitHub 直连是断的（`Failed to connect to github.com port 443`），必须靠它做加速。`git push/fetch`、`dotnet restore`、拉子模块之前先确认它在跑**并且加速已开启**；如果用户忘了开，**先提醒用户开 Watt Toolkit，不要反复重试失败的网络操作、也不要为了绕过去改 remote/proxy 配置**。判断方法：`Get-Process Steam++` 有进程只说明应用开着，还要看它的网络加速是否处于启动状态（系统代理 `ProxyEnable` 或 hosts 重定向）。CI/无网环境按“没有外网”处理。

试跑框架自带样例（单文件、`#:package` 直引 NuGet，无需项目文件）：

```sh
cd Engine/BRUTAL
dotnet run samples/Hello/HelloGlfw.cs
dotnet run samples/Demo/DemoVulkan.cs     # 三角形 + Vulkan + VMA
```

引包方式（版本为 `YYYY.M.P` 日期戳，跟上游发版走，不要用浮动版本）：

```xml
<PackageReference Include="Ahwoo.Brutal.Core" Version="2026.10.4" />
<PackageReference Include="Ahwoo.Brutal.Glfw" Version="2026.10.5" />
<PackageReference Include="Ahwoo.Brutal.Numerics" Version="2026.10.2" />
```

单文件脚本里用 `#:package Ahwoo.Brutal.Glfw@2026.10.5`。

### 最小启动骨架（已验证的写法）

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

注意点（都踩过）：
- 用 Vulkan 时先碰一下 `_ = Vulkan.GetInstanceProcAddr;`，否则 GLFW 找不到 BRUTAL 自带的 Vulkan loader（`libVulkanEx`，不是 `libvulkan.1`）。
- 用 Vulkan 时窗口 hint 设 `Glfw.Constants.GLFW_NO_API`；窗口可缩放就要自己重建 swapchain，早期固定尺寸省事。
- 对象用 `using` 并注意声明顺序（先声明的后释放）。

## 4. 代码约定

- **热路径零分配**：不允许每帧 new 引用类型、闭包、LINQ、字符串拼接、装箱。用 `NativeList<T>`、`Span<T>`、`String8`、池化的非托管内存。
- **数据用 struct，逻辑用 static/非虚方法**，避免深继承层次；大型系统之间通过显式参数传依赖，不搞全局单例（单例只给日志、平台、断言这类）。
- 非托管内存一律走 `Mem.Alloc` + `PtrOwner<T>`/`using`，禁止裸 `Marshal.AllocHGlobal`；分配器对称释放要有注释说明归属。
- 命名空间 `ProjectTurtle.*`；文件级 namespace；4 空格缩进；Allman 大括号（与 BRUTAL 一致）。
- 私有字段 `_camelCase`，公共成员 `PascalCase`，常量 `PascalCase`。
- 错误处理：初始化/资源加载用异常（`InvalidOperationException`/`IOException`，消息带上下文）；帧内热路径不抛异常，用返回值/`bool` 并记日志。
- 注释写英文，文档与对话用中文。**每条 unsafe 代码说明为什么必须 unsafe。**
- 不引入第三方大依赖（除官方 `Ahwoo.Brutal.*` 包）。要加库先在本文件里记一笔理由。

## 5. 本项目架构约定（必须遵守）

1. **单位**：米、秒、千克、弧度。时间用 `double` 秒。角度只在 UI 层出现。
2. **坐标系**：右手系、Y 向上、公制。世界坐标用 `double3` 表示（行星际量级），渲染坐标用 `float3`。
3. **浮点原点（floating origin）是硬约束**：任何时刻只把相机附近的场景送进 GPU；世界坐标→相机相对坐标的转换只在一处做（`RenderExtract`），别处不得出现两套坐标换算。
4. **double 矩阵不能指望框架**：`double3`/`double4` 向量齐全，但 `double2x2/3x3/4x4` 在 `Brutal.Numerics` 里是标注 "not well-supported" 的占位实现。轨道运算用向量 + 四元数/自身实现的矩阵，或先降到以焦点为原点的局部 float。**不要**直接调不存在的 double 矩阵方法。
5. **固定步长模拟**：模拟 `1/120s` 固定步、渲染可变帧率；累加器 + 插值。物理（Jolt）在固定步内跑，不允许在渲染回调里推进世界。
6. **模拟层可 headless**：`ProjectTurtle.Sim` 不引用任何窗口/图形包，能在无 GPU 环境下跑（测试、回放、加速模拟）。
7. **场景表示**：无场景图，用扁平数组：实体 = `(index, generation)` 句柄；组件用 SoA 数组（`NativeList<Position>`、`NativeList<Velocity>` …）。句柄失效必须能检测（generation 不匹配即失效）。
8. **资源管线**：glTF 2.0 静态网格 → 运行期/离线烘焙成二进制；纹理 KTX2；着色器 GLSL 或 Slang，构建期用 ShaderC 编成 SPIR-V 并缓存。资源加载失败要打印路径 + 成因，不要静默降级。
9. **确定性**：模拟用固定步长 + 固定系统顺序（Input → Sim → RenderExtract → Render），随机数走种子化 PRNG（同一 seed 同一序列）：Sim 层用自带的 xorshift32（见 `ParticleSystem`，因为该层只引 Core+Numerics 且要求跨运行稳定），其它地方用 `Brutal.Maths`；禁止用 `DateTime.Now`/`Guid.NewGuid` 影响模拟。
10. **存档**：小端二进制，头部含 magic + 版本 + 校验和；升级路径写在一处。

## 6. 游戏侧设定（乌龟主角）

- 主角是一只乌龟：低重心、推进慢、耐冲击，壳既是装甲也是可挂载点（太阳能板、推进器、生命维持）。
- 设计含义：运动数值偏"重且慢"，转向与加速有明显惯性；步行/攀爬与飞行是两套控制器；壳受损影响气密与结构强度。
- 技术上：角色控制器与载具控制统一为`ICharacterController`式的参数化实现，别为乌龟另写一套物理。
- 剧情、美术风格、关卡内容不在本文件范围内，见 `docs/`。

## 7. 许可合规（发布前必须满足，别等到最后）

BRUTAL 用 **BRUTAL License v1.0**：基于 MIT，但有署名条件。以 BRUTAL 构建并发布的产品必须：

1. 在 Credits 里放 BRUTAL 版权声明；
2. **游戏开始前显示 BRUTAL logo**（非营利项目、或展示 logo 会损害产品目的时可申请豁免）；
3. 随产品分发 `NOTICE.txt`。

- logo 源文件在 `Engine/BRUTAL/docs/branding/LOGO_BRUTAL_BLK.png`（4K 版），品牌页 <https://ahwoo.com/brutal-branding>。
- 不想满足这几条就走商业授权。
- 每个 NuGet 包内的 `LICENSES/` 目录是第三方组件许可，分发时保留。
- **实现方式**：启动画面（splash）作为独立模块，logo 显示时长/尺寸可配置，不要硬编码在渲染器里。

## 8. 验证

没有现成测试框架，验证靠自己建的冒烟样例：

- 每加一个子系统，配一个能用 `dotnet run` 直接跑的 headless 或单帧示例（参考 `Engine/BRUTAL/samples/Hello`）。
- 提交前至少跑一遍：窗口能开、能关、模拟层 1000 步无异常。
- 性能下限：稳态每帧 GC 分配 = 0（用 `GC.GetAllocatedBytesForCurrentThread` 自查）。

## 9. 给 agent 的硬规则

1. **不许凭记忆猜 BRUTAL 的 API。** 写之前先读 `Engine/BRUTAL/<Package>/` 下的源码确认类型与签名，或在 `samples/` 里找现成用法。猜错 API 是最常见的失败方式。
2. **不许改 `Engine/BRUTAL/`。** 需要框架没有的能力，在 `src/` 里封装。
3. **不许引入 Unity / Godot / MonoGame / ECS 库的概念与代码**。这里没有 GameObject、Scene、Prefab、MonoBehaviour。
4. **不许写"编辑器"。** 上游不做，我们也不做；工具走 CLI（`tools/`）。
5. **不许为绕过问题而降低精度**：航天尺度不接受悄悄改用 float 世界坐标。
6. 大改动前先给方案（文件级清单 + 取舍），等确认再动手；小修补直接做并说明。
7. 环境提示：shell 是 PowerShell（Windows）。工作区是 DSH 沙箱 `workspace-write`，写文件限定在 `D:\GameDevelopment\ProjectTurtle` 内。曾出现 `Engine` 目录 ACL 缺权限导致建文件失败（已修复，备份在 `_scratch/acl-recovery/`）。
8. **文件放置遵守 §3 的分类规则**：根目录白名单之外不放东西，临时产物只进 `_scratch/`，新类型文件先定目录再写。拿不准就问。
9. 与用户交流用中文，代码与注释用英文。

## 10. 参考

- 框架源码：`Engine/BRUTAL/`（`README.md`、`samples/README.md`、`CONTRIBUTING.md`）
- 上游：<https://github.com/ahwootech/BRUTAL>
- NuGet：<https://www.nuget.org/profiles/Ahwoo>
- 论坛：<https://forums.ahwoo.com/forums/brutal/>
- 同框架参考项目：Kitten Space Agency（<https://ahwoo.com/app/100000/kitten-space-agency/>）