# 星球体积云系统计划（Volumetric Clouds）

状态：**已实施（P0–P3 完成；P4 可选项未做）**，2027-01-01。落地与草案的差异见 §12（字段/默认值以代码为准）。
关联文档：`AGENTS.md` §3.3（pass 顺序）、§3.5（坐标/浮点原点）、§3.8（天空/IBL/本影）、§3.11（海面，同构的全屏解析球 pass）、§3.12（体积云）；
`docs/water/0001-ocean-system-plan.md`（写法模板与大量可复用的教训）、`docs/decision-log.md` §54。

## 1. 目标与现状

**目标**：

- Tulth（母星）天上有**可飞行的体积云**：地面仰望是有立体感的积云/层云，穿云有白化过渡，
  轨道/远距看得到云顶、云带与晨昏光照，夜面只剩暗云轮廓。云是球面上的一层体积介质，不是贴图或网格；
  而且**不是静态雕塑**——随风在行星固连系里漂移，形态也随时间自动演化（噪声径向滚动，见 §5.7）。
- **通用、按天体配置**：云是 `CelestialBody` 上的一份可选配置（与 `Atmosphere` 并列，默认 `CloudProfile.None`）。
  无大气天体（Tunar、Tolar）不提交云体、GPU 零开销；以后的气态巨行星/其他行星只换 `CloudProfile` + 天气图风格，
  不改渲染器、不改 `Scene` 结构。渲染器只认"球心方向 + 壳层高度 + 天气图 + 参数"，不认"行星"。
- **性能优先**：目标机仍是 GTX 1050 / Iris Xe 级 1080p 30 fps。云 pass 的预算是**整帧 ≤ 2 ms（独显级）/ ≤ 4 ms（核显级）**，
  靠门控 + 半分辨率步进 + 自适应步长 + 远距解析降级 + High/Low 两档 +（可选 P4）时间累积把开销压住；
  详见 §5.5（数字是预算/目标，不是实测，P3 用日志帧时间验收）。
- **与现有管线一致**：不改 Core 的 `MeshVertex`/地形；不写每帧 compute/3D 体积求解器；
  不占 `MaxTextures` 大量槽位（每颗云行星 1 个 2D 槽，3D 噪声走专用 `sampler3D` 绑定）；
  沿用全屏解析球 pass 的写法（与 `RecordOceanPass` 同构）与一帧在飞的帧循环。

**现状（要接的地方）**：

| 位置 | 现状 |
| --- | --- |
| `TSP.Core/World/CelestialBody.cs` | 只有 `Atmosphere`（`AtmosphereModel.EarthLike` / `Vacuum`）；没有云的概念 |
| `TSP.Core/World/TolarSystem.cs` | Tulth 有大气（USSA76，顶 90 km，标高 8 km），半径 ≈ 2.914e6 m（`Scale = 0.45742`）；Tunar/Tolar 无大气 |
| `TSP.Render` pass | 场景 → 大气散射 → 海面 → 粒子/尾焰 → 线 → 透明 → SSR → Bloom → 合成；没有云 pass |
| `TSP.Render` 绑定 | 描述符绑定 0–18 已用（15/16 尾焰纹理，17 气流的遮蔽图，18 水面泡沫 SSBO）；**19 起空闲** |
| `TSP.Render` 纹理 | `TextureSource` 只有 2D 路径；没有 3D 纹理上传；`materialTextures[96]` 已用约 82/96（27 地形 + 54 零件 + 1 高度图） |
| `TSP.Viewer` | `Program` 每帧写天空/太阳/本影/海面；`RenderExtract` 有 `AddWaterSurface`、`SetSkyFromAltitude`；纹理表在 `Program` 启动时组装 |
| `docs/` | 没有云相关计划/ADR |

Tulth：半径 `MeanRadius ≈ 2 914 222 m`（`6 371 000 × 0.45742`），海平面 = `MeanRadius`；
大气 0–90 km；参考球面上 1 km ≈ 0.0000343 R。

## 2. 参考：KSP 体积云 mod 与同类实现

只借**思路与参数口径**，不复制代码（各仓库许可证见 §11）。

| 来源 | 做法（读到的） | 我们借 | 不借 |
| --- | --- | --- | --- |
| **EVE-Redux**（`LGhassen/EnvironmentalVisualEnhancements`，MIT/GPL 混合；blackrack 的 raymarched clouds，Release 5） | 每颗行星若干 `layerRaymarchedVolume` 层。2D 等距圆柱/立方体 **CoverageMap**：0 晴 1 阴，**中间值不是透明度而是云的膨胀/收缩**（覆盖率当概率侵蚀 3D 噪声）；**CloudTypeMap**（云的"生物群系"，相邻类型全部属性线性插值，≤16 类）；可选 ColorMap / FlowMap。**CloudTypes**：Min/MaxAltitude、CoverageCurve（随高度形状曲线）、DensityCurve、Density、BaseNoiseTiling、EdgeHardness、CurlNoiseStrength。3D 噪声由 Octaves/Periods/Lacunarity/Persistence 生成（Perlin/Worley，Worley `spherical=1` 变圆润 billowy，**Erosion depth** 控制向云内部侵蚀多深）。**RaymarchingSettings**：BaseStepSize / AdaptiveStepSizeFactor / MaxStepSize / LightMarchSteps / LightMarchDistance / ContinuousAccumulationDistance。4 个相位函数（2 单散射 + 2 多散射）。**temporal upscaling** 默认 8×/9×（一帧拆到多帧 + 重投影），wiki 原文：1× 在"不错显卡"上约 20 fps，8× 到 60–90 fps（1080p/1440p），16× 开始明显降质、32× 地平线附近严重；anti-tiling 非平铺噪声（性能贵、默认开）；Release 4 的 **light volume**（独立低分辨率体积负责远距云影/环境光）；Release 5 重新设计噪声/阴影、加 DensityCurve、ContinuousAccumulationDistance（远距更激进吸收噪声换大步长）、重叠层排序、屏幕空间云影、地图视图云淡出。 | 数据模型（覆盖率=概率侵蚀、类型图、高度剖面、侵蚀深度）；步进参数的组织方式；画质档；**"时间累积是最大性能杠杆"的结论与 8× 甜点/16× 劣化**；anti-tiling 与重复平铺的坑；light volume 留作以后。 | FlowMap、闪电、雨滴、湿表面、2D 层兼容、云绘制工具等全家桶；层重叠排序（首版单层）；8× 时间累积（放 P4 可选）。 |
| **Low-End Volumetric Clouds Mod**（`hkha-3/Low-End-Volumetric-Clouds-Mod`，GPL-3.0） | 面向核显的 KSP 真体积云 mod。README 宣称三条：**1/4 分辨率缓冲渲染再合成（降 ~85% 填充率）**、**步进上限 12 层**、**先读 2D Weather Map 判空早退（空区零成本）**；并按天体切天气配置、无大气天体自动停用。实际 shader（`VolumetricCloud.shader`）是屏幕空间近似（weather map 按屏幕 uv 采样 + sin/cos 扰动 + 12 层高度切片），**不是真体积步进**。 | 只借**预算门控思路**：低分辨率缓冲、少步数、天气图空区早退、无大气天体零开销。 | 它的 shader 公式（屏幕空间采样不是体积云，不能当实现参考）。 |
| **Blackrack's Volumetric Clouds 更新日志镜像**（`TheFactoryMustGrow/KSP_Volumetric_Clouds`，只放 changelog/文档；本体闭源） | 变更记录：light volume（远距云影/环境光独立系统）、native cubemap、BC4 纹理、flowmap、**orbit mode for temporal upscaling**、"Load on demand"、2D cloud maps 导出、手绘云图 tile 工具。 | 工程取舍清单：远距云影用独立低分辨率方案而不是拉高主 pass 步数；轨道下时间放大要专门处理；纹理格式/分辨率要省显存。 | 闭源实现细节（看不到也不抄）。 |
| **SebLague/Clouds**（Unity，开源） | 教学向 raymarch：Perlin-Worley 密度、朝太阳 lightmarch、Beer + powder、盒壳步进、每像素抖动起点、`transmittance < 0.01` 早退。 | 光照公式骨架（Beer + powder + 少步 lightmarch）与早退阈值；盒壳换成球壳（见 §5.3）。 | 盒形包围体（行星尺度必须球壳）。 |
| **Nubis / Horizon Zero Dawn**（Guerrilla SIGGRAPH 2015/2017 slides）与 **`KonaBaker/Aerkanis`**（Vulkan+Slang 的 Nubis³ 体素实现） | 行业源头：weather map（coverage + type）、Perlin-Worley base + Worley detail、height gradient、anvil bias（`coverage = pow(coverage, remap(h,0.7,0.8,1,lerp(1,0.5,anvil)))`）、多散射近似。Nubis³ 是离线体素化（SDF/体素纹理）路线。 | 密度模型与 anvil 高度调制、多散射近似的概念；Nubis³ 留作"以后可加"。 | 离线体素化/烘焙资产管线（我们首版不做）。 |
| **Jack Tollenaar《Volumetric Cloud Rendering》**（开源实现 + 文章） | 低分辨率渲染再上采样、低分辨率光照缓存、块压缩等优化总结。 | 佐证"低分辨率 + 上采样"是通用手段。 | — |

结论：**"2D 天气图（覆盖率/类型）+ 3D Perlin-Worley 形状/细节侵蚀 + 高度剖面 + 少量光照步进 + （门控 / 降分辨率 / 可选时间累积）"是 KSP 系（EVE）与主流实现（HZD/Nubis）的共同骨架**。我们不建网格、不跑求解器：像海面 pass 那样把云层球壳的求交做成全屏解析 pass，并把这套结构参数化成按天体可配的 `CloudProfile`。

## 3. 总体方案

### 3.1 形态：全屏解析球壳 + 体积步进

- 每颗云行星在 `Scene.CloudVolumes` 里是**一条记录**：相机→球心单位向量 `CenterDir`、参考半径 `Radius`、
  相机高度 `Altitude`（= |eye − centre| − Radius，double 算好再窄化）、层底/层顶高度（相对 `Radius` 的米数）、
  天气图槽位、外观/步进参数、天体固连旋转 `BodyRotation`、风偏移。渲染器不知道"行星"。
- 云 pass 是一个**全屏 fragment pass**，与 `RecordOceanPass` 同构：3 顶点全屏三角形、无顶点输入、无深度附件、
  读 `sceneDepth`（MSAA 两种写法）与 `materialTextures[]`，写 `_hdrColorImage`（LoadOp.Load，预乘 alpha 混合
  `ONE / ONE_MINUS_SRC_ALPHA`，同海面 pass 的 blend state）。每像素做**视线 × 球壳（R+bottom .. R+top）解析求交**，
  在壳内沿视线步进体积密度；没打到壳、被前景挡住、天气图覆盖率不足的像素**在入口就 return**。
- 不做几何网格/公告板：没有 LOD、没有排序、相机在云内外是同一套解析求交。代价是成本全在片元，所以性能设计
  全部围绕"少像素 × 少步数 × 便宜密度函数"。
- 不做每帧 compute/3D 体积纹理求解器（尾焰 `Solver` 那种）：行星尺度体积分辨率不够，每帧成本与显存都高。
- 云不进地形贴图/高度场；玩法（浮力/雨/雷）以后另行。

### 3.2 Pass 位置与合成

```
… RecordScenePass（不透明 + 天空）
→ RecordAtmospherePass       （气透视/天空散射写到 _hdrColorImage）
→ RecordOceanPass
→ RecordCloudPass（新）       （LoadOp.Load，预乘 alpha 混合）
→ RecordParticlePass         （尾焰/等离子）
→ RecordLinePass → Transparent → SSR → Bloom → Composite → UI
```

- **在大气 pass 之后**：云自己算一次气透视——`SkyAtmosphereScattering(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, maxDistance = tEntry, out T_air)`——
  把 `L_cloud * T_air` 作为 rgb、`1 − T_cloud` 作为 alpha 预乘混合到已经过大气处理的背景上：
  `out = bg * T_cloud + L * T_air`。地平线远云被空气洗淡、云顶亮边进 Bloom 都自然成立（与海面 pass 的末尾做法一致）。
- **在海面 pass 之后**：从空中看云在海面前方，混合顺序正确；从地面看云在头顶，与海面像素不重叠。
- **在粒子/尾焰之前**：尾焰/等离子是加性特效，按现有约定叠在最后、不受云遮挡（已知取舍，与它们和海面的关系一致）。
- **已知限制（与世界树一致）**：透明层（玻璃）折射采样的是 `_hdrResolve`，不含大气也不含云；SSR/平面反射/探针在云 pass 之前录制，
  不含云。跟大气/海面同级的问题，记录在案，不在本期修。
- 不改 `DrawFrame` 的"一帧在飞/单 command buffer/单 fence"结构。

## 4. 数据层（TSP.Core）：CloudProfile + 天气图 + 3D 噪声

### 4.1 CloudProfile（通用、按天体）

```csharp
// src/TSP.Core/World/CloudProfile.cs
public enum CloudWeatherStyle
{
    None,       // 无云（默认）
    EarthLike,  // 类地：赤道辐合带 + 副热带晴带 + 中纬风暴带 + 极地层云
    Banded,     // 条带（气态巨行星：纬向带 + 经向条纹/涡旋）
    Uniform,    // 均匀 fBm（调试/小行星体量级）
}

public sealed class CloudProfile
{
    public static readonly CloudProfile None = new() { Enabled = false };

    public bool Enabled { get; init; } = true;
    public CloudWeatherStyle Weather { get; init; } = CloudWeatherStyle.EarthLike;
    public int Seed { get; init; } = 1;
    public int WeatherWidth { get; init; } = 2048;        // 等距圆柱 宽，高 = 宽/2（Low 档 1024）

    // 层几何（相对参考球面 MeanRadius 的米数）
    public double BottomAltitude { get; init; } = 1200.0;
    public double TopAltitude { get; init; } = 6500.0;    // 厚度 5.3 km

    // 外观
    public Float3 Albedo { get; init; } = new(0.93f, 0.95f, 0.98f); // 云体反照率（受光色）
    public Float3 AmbientTint { get; init; } = new(0.55f, 0.62f, 0.74f); // 天光/阴影色
    public double Density { get; init; } = 0.02;          // 消光尺度（1/m）：σ = Density × 密度场(0..1)
    public double Coverage { get; init; } = 1.0;          // 天气图覆盖率的增益（0 = 关云）
    public double Erosion { get; init; } = 0.55;          // 细节侵蚀深度 0..1
    public double AnvilBias { get; init; } = 0.35;        // 顶砧/塔状对流强度 0..1
    public double ShapeTiling { get; init; } = 32000.0;   // 形状噪声平铺周期（m）
    public double DetailTiling { get; init; } = 3200.0;   // 细节噪声平铺周期（m）
    public double ForwardScatter { get; init; } = 0.75;   // HG 前向 g1
    public double BackScatter { get; init; } = -0.25;     // HG 后向 g2
    public double MultiScatter { get; init; } = 0.5;      // 多散射近似权重

    // 风（体固连，m/s；只影响天气图 u 漂移与噪声偏移，CPU double 取模）
    public double WindEast { get; init; } = 12.0;
    public double WindNorth { get; init; } = 0.0;

    // 时间演化（体固连，m/s）：形状演化 = 噪声沿当地径向缓慢滚动（位置由 Wind* 负责，二者解耦）
    public double EvolutionSpeed { get; init; } = 2.0;        // shape 噪声径向滚动（云团缓慢上涌/翻卷）
    public double DetailEvolutionSpeed { get; init; } = 5.0;  // detail 噪声径向滚动（云边细节更快"沸腾"）
    public bool EvolutionEnabled { get; init; } = true;       // false = 冻结形状（A/B 调试用）

    public static CloudProfile TulthLike() => new() { Weather = CloudWeatherStyle.EarthLike, Seed = 7 };
}
```

- `CelestialBody` 构造参数加 `CloudProfile? clouds = null`（默认 `CloudProfile.None`），暴露 `Clouds` 属性（与 `Atmosphere` 并列）。
- `TolarSystem.Create()`：`tulth` 传 `clouds: CloudProfile.TulthLike()`；`tunar`、`tolar` 不传（None）。
- 以后行星只写配置：气态巨行星 = `Banded` + 更厚的层（如 40–70 km）+ 更高 `Density`/不透明色；无大气天体什么都不写。
- 约束：`TopAltitude < Atmosphere.TopAltitude (90 km)`，`Top > Bottom > 0`，在 `CloudProfile` 构造/校验里断言（测试锁）。

### 4.2 天气图 `CloudTextureAssets`（TSP.Core，程序生成 + 缓存）

与 `TerrainTextureAssets` 同一套路：确定性生成、按指纹缓存到磁盘、带 `GeneratorVersion`。

- **输出**：每颗云行星一张等距圆柱 RGBA8 **2048×1024**（Low：1024×512，独立缓存文件），
  路径 `data/clouds/<bodyId>/weather.png` + `weather.meta`（指纹 = 版本 + 宽 + Seed + WeatherStyle + 关键轮廓参数）。
  `.gitignore` 加 `/data/clouds/*/`（生成物不入库，换机器重建）。`GeneratorVersion = 1`。
- **通道约定**（全部 `Srgb = false`，采样器 `TextureSampler.Equirectangular`：U Repeat、V Clamp）：
  - **R = coverage（0..1）**：气候带 + 噪声。类地：赤道辐合带（|lat| < ~8° 抬升）、副热带晴带（±25° 附近压低）、
    中纬风暴带（±45–60° 抬升）、极地层云（> 65° 中等），叠 2–3 列行星波（经向 warp）+ 4–6 octave fBm；
    再叠"风暴单体"（ridged 噪声的局部峰值）让轨道上能看到气旋状云团。值域钳 [0,1]。
  - **G = cloud type（0..1）**：0 = 积云/浓积云（块状、竖厚），0.5 = 积雨云（高塔 + 顶砧），1 = 层云/层积云（扁平、铺开）。
    由纬度 + coverage + 独立噪声得到；shader 用它对高度剖面/侵蚀/顶高做插值（v1 用连续量直接调参，不做 16 类表）。
  - **B = top bias（0..1）**：云顶抬升/砧状潜力（对流强的地方顶更高；`DensityCurve` 的简化）。
  - **A = 高层薄云（卷云）coverage**：v1 只生成不用，留给 P4 的第二薄层/两层共用。
- **生成方式**：对每像素先算**单位球面方向**，在方向域用 3D 值噪声（Core 自带哈希，确定性）取 fBm——
  **不在经纬 uv 域做噪声**：避免经线接缝与极点拉伸（接缝/极点附近空间频率爆炸）。逐行 `Parallel.For`（只写自己行，结果确定）。
  768×384 以下不要做（轨道可见模糊）；2048×1024 的生成量 ≈ 2.1M 像素 × ~3 个噪声场 × 5 octave，Core 并行约 0.5–1.5 s，
  只在首次（或 bump 版本）发生，之后读 PNG（解码 ~0.1–0.2 s）。
- **测试**（`tests/TSP.Core.Tests/CloudTextureAssetsTests.cs`）：
  - 确定性：两次生成字节相等；`.meta` 指纹不变时复用、改 Seed/版本时重建。
  - 无缝：u=0 与 u=w−1 两列差 < 阈值；两极行无 NaN/极端跳变。
  - 气候带：类地风格下赤道带平均 coverage > 副热带晴带；所有通道 ∈ [0,1]；Low 档尺寸 = 宽/2 高。
  - `CloudProfile.TulthLike()`：`Bottom > 0`、`Top > Bottom`、`Top < 90 km`、`None.Enabled == false`。
- **上传**：`Program` 组装 `textureSources` 时在 Tulth 皮肤之后追加一张 `tulth-cloud-weather`（`Srgb=false`、等距圆柱采样器），
  记下槽位号传给 `RenderExtract.RegisterBodies`（与 `surfaceIndex`/`heightIndex` 同法）。纹理表 82 → **83/96**，只占 1 槽/云行星。

### 4.3 3D 噪声体 `CloudNoiseVolume`（TSP.Render，启动时生成，2 张 `sampler3D`）

云形状不能靠 2D 贴图，必须有可三线性插值、可平铺的 3D 噪声；每像素每步要采 1–2 次，所以用**真实 3D 纹理 + 硬件三线性**，
不要在 shader 里现算哈希噪声（每步 8 角点 × 多 octave 太贵）。

- **shape 噪声：64³ RGBA8**（1.0 MiB，含 mip 链 ≈ 1.14 MiB）。通道：R = perlin-worley fBm（主形状，0..1），
  G/B/A = 3 个不同频率/种子的 worley fBm（billowy 细节，给类型/侵蚀用）。生成规则仿 HZD/Nubis/EVE：
  R 是 Perlin fBm 与倒置 Worley fBm 的加权组合再重映射到 0..1（具体系数 P1 目检调），GBA 是倒置 worley（格子到点距离 → 圆润胞体）的 fBm。
- **detail 噪声：32³ RGBA8**（128 KiB，含 mip ≈ 0.15 MiB）。R = worley billow（低频），G = worley（高频），
  B = perlin fBm（wispy），A = perlin-worley（卷曲）。用于「Erosion depth」细节侵蚀。
- **确定性生成**（`CloudNoiseVolume.GenerateShape()/GenerateDetail()`，纯 C# 哈希噪声，`Parallel.For` 按 z 切片只写自己的体素）；
  **可选磁盘缓存** `data/clouds/noise-v1.bin`（版本字节 + shape + detail）；默认先每次启动生成，实测 > 0.5 s 再加缓存（列 P3 验收）。
  预算：262k 体素 × 4 通道 × ~4 octave（worley 3×3×3 邻域）估算 0.2–0.5 s（8 核），启动时间可接受（当前热缓存首帧 2.8 s）。
- **mip**：CPU 盒式下采样生成 64→32→16→8→4→2→1（3D 盒滤波）。shader 里按采样足迹显式 `textureLod(..., lod)`（循环内不能用隐式导数），
  lod 随距离/步长增大，既防远处闪烁，也省缓存带宽。
- **上传**：`VulkanRenderer` 新增 `UploadVolume(byte[] rgba, int size, byte[][] mips)`：
  `_device.CreateImage(ImageType._3D, R8G8B8A8Unorm, Extent(size,size,size), MipLevels, Usage Sampled|TransferDst)` →
  staging buffer → `CopyBufferToImage`（`VkBufferImageCopy` 的 `imageSubresource.layers = depth`、`extent.depth = size`，逐 mip 拷贝）→
  barrier 到 `ShaderReadOnlyOptimal` → `CreateImageView(VkImageViewType._3D, ...)`；采样器 Repeat/Linear/Linear/Linear。
  （实现前先读 `Engine/BRUTAL` 确认 `ImageType._3D`、`ImageViewType._3D`、`CopyBufferToImage` 的 depth 重载可用；不可用就把 4 层 2D atlas 方案当退路，但优先 3D。）
- **绑定**：`binding 20 = sampler3D cloudShapeNoise`、`binding 21 = sampler3D cloudDetailNoise`（`CombinedImageSampler`，Fragment 阶段）。
- **冒烟测试**：确定性（两次生成相同字节）；数值范围（均值 ∈ 合理区间、方差 > 0）；mip 0..6 尺寸合法。

## 5. 渲染层（TSP.Render）：云 pass

### 5.1 Scene API（planet-agnostic）

```csharp
public const int MaxCloudVolumes = 4;

public CloudVolume[] CloudVolumes { get; set; } = new CloudVolume[MaxCloudVolumes];
public int CloudVolumeCount { get; set; }

public struct CloudVolume
{
    public float3 CenterDir;      // 相机→球心，单位向量（render space）
    public float3 PlanetUp;       // 球心→相机，单位向量（= −CenterDir，成对传，省一次取反/防丢精度）
    public float Radius;          // 参考球半径 R（= TerrainSurface.MeanRadius，m）
    public float Altitude;        // 相机高度 a0 = |eye − centre| − R（double 算好再窄化，m）
    public float OccluderRadius;  // 远距/地图视图的不透明底球半径（body.Radius × 1.002；0 = 无）
    public float BodyRotation;    // 体固连 → render frame 绕 +Y 的旋转角（rad）：bodyDir = RotY(−BodyRotation) · renderDir

    // 层
    public float BottomAltitude;  // 相对 R 的层底（m）
    public float TopAltitude;     // 相对 R 的层顶（m）

    // 天气
    public int WeatherTexture;    // materialTextures 槽位；−1 = 不画（安全门）
    public float Coverage;        // 覆盖率增益
    public float Erosion;
    public float AnvilBias;
    public float2 WeatherOffset;  // 天气图 uv 偏移（u ∈ [0,1) 已取模，v = 0）
    public float3 ShapeOffset;    // 形状噪声偏移（以 tile 为单位，已取模；水平风漂）
    public float3 DetailOffset;   // 细节噪声偏移（以 tile 为单位，已取模）
    public float ShapeEvolution;  // 形状噪声径向滚动相位（tile 单位，已取模 [0,1)；0 = 冻结形状）
    public float DetailEvolution; // 细节噪声径向滚动相位（tile 单位，已取模 [0,1)）

    // 外观/光照
    public float3 Albedo;
    public float3 AmbientTint;
    public float Density;         // 消光尺度（1/m）
    public float ShapeTiling;     // m
    public float DetailTiling;    // m
    public float ForwardScatter;  // g1
    public float BackScatter;     // g2
    public float MultiScatter;    // 0..1

    // 步进/模式
    public float MaxMarchDistance; // m（0 → 用画质档默认，见 §5.5）
    public float FarAltitude;      // 相机高度超过它走解析模式（m，相对 R）
    public int Mode;               // 0 = 体积步进，1 = 解析远距（CPU 按高度/视图判定）
    public float Fade;             // 0..1，进出解析模式的交叉淡入权重（CPU 给）
}
```

- `RenderExtract.BeginFrame` 把 `CloudVolumeCount = 0`（像 `_waterSurfaceCount` 一样每帧归零，由 `AddCloudVolume` 累加，
  `EndFrame` 写回 `Scene.CloudVolumeCount`）。
- 和 `WaterSurface` 不同：**不需要球心 hi/lo**——壳层求交与高度都用稳定公式（§5.3），只需要单位向量 + 相机高度 + R，
  而 `Altitude` 是 double 算出的小量（米级），float32 够用。

### 5.2 绑定、push 常量与 GPU 结构

- **新增描述符绑定**（在 `VulkanRenderer.cs` 的 `bindings` 数组，19 → 22 项）：
  - `binding 19`：`StorageBuffer`，Fragment 阶段——`CloudVolumes`（std430，`CloudVolumeGpu[MaxCloudVolumes]`，≤ 4×192 B = 768 B）。
  - `binding 20`：`CombinedImageSampler`（`sampler3D cloudShapeNoise`），Fragment 阶段。
  - `binding 21`：`CombinedImageSampler`（`sampler3D cloudDetailNoise`），Fragment 阶段。
  - 描述符池：`CombinedImageSampler` `3 * (15 + MaxTextures)` → `3 * (17 + MaxTextures)`；`StorageBuffer` `6` → `9`（3 个 set 各多 1 个 SSBO）。
  - **四处写描述符的地方都要补**：构造时的 frame set 初始 `writes`（`VulkanRenderer.cs` ~L1022–1220）、mirror 拷贝 ~L1243、probe 拷贝 ~L1282、
    以及 resize 后重写三个 set 的 ~L2565 / 2612 / 2659。建议抽一个 `WriteCloudDescriptors(...)` 小函数在三处复用，避免漏写（漏写 = 验证层报错/采样全黑）。
- **云数据缓冲**：`_cloudVolumeBuffer`（持久映射 host-visible，写法同 `_waterDisturbanceBuffer`）。
  `DrawFrame` 在等过 fence 之后、录制之前，把 `Scene.CloudVolumes[0..count)` 填进 GPU 结构、其余槽清零（同 WaterDisturbance 做法）。
- **`CloudVolumeGpu` 布局**（std430，12×vec4 = 192 B，冒烟锁大小/偏移；C# struct 末尾手动补 pad）：

  | vec4 | x | y | z | w |
  | --- | --- | --- | --- | --- |
  | 0 `centerRadius` | CenterDir.x | CenterDir.y | CenterDir.z | Radius |
  | 1 `upAltitude` | PlanetUp.x | PlanetUp.y | PlanetUp.z | Altitude (a0) |
  | 2 `rotationOccluder` | BodyRotation | OccluderRadius | BottomAltitude | TopAltitude |
  | 3 `weather` | WeatherTexture（float(int)） | Coverage | Erosion | AnvilBias |
  | 4 `offsets` | ShapeOffset.x | ShapeOffset.y | ShapeOffset.z | WeatherOffset.x |
  | 5 `offsets2` | DetailOffset.x | DetailOffset.y | DetailOffset.z | WeatherOffset.y |
  | 6 `albedo` | Albedo.r | Albedo.g | Albedo.b | Density |
  | 7 `ambient` | AmbientTint.r | AmbientTint.g | AmbientTint.b | MultiScatter |
  | 8 `tiling` | ShapeTiling | DetailTiling | ForwardScatter | BackScatter |
  | 9 `march` | MaxMarchDistance | FarAltitude | Mode (float) | Fade |
  | 10 `evolution` | ShapeEvolution | DetailEvolution | 0 | 0 |
  | 11 | 保留（0） | | | |

- **push 常量** `CloudConstants`：`vec4 params`（16 B：x = 当前卷索引 `volumeIndex`，y = 画质档标志（0 high/1 low，可选），z/w 保留）。
  走现有 `_pipelineLayout`（push 范围 = `ObjectConstants` 212 B），16 B ≤ 212 B，冒烟锁 `sizeof(CloudConstants) == 16`。
  每个卷一次 `PushConstants + BindPipeline + BindDescriptorSet + Draw(3,1,0,0)`（同海面循环 `WaterSurfaces` 的写法）。
- **管线**：`_cloudPipeline`（fullscreen，`compositePipelineInfo` 的副本：无顶点输入、无深度附件、`VulkanRenderer.Clouds.cs` 里建），
  blend 用海面的预乘状态（`SrcColor=One, DstColor=OneMinusSrcAlpha`），`MultisampleState`/颜色格式/hdr target 与大气、海面 pass 相同；
  着色器变体由 `ShaderSources.CloudFragment(multisampledDepth, lowQuality)` 按 `#define MSAA_DEPTH`、`#define CLOUD_LOW` 编译（同 `OceanFragment`）。
- **着色器源**：新文件 `src/TSP.Render/ShaderSources.Clouds.cs`（`partial class ShaderSources`）：
  拼装 `#version 450` + SkyPrelude（顶部重定义 `SKY_VIEW_STEPS`：High 8 / Low 4，云的气透视不需要大气 pass 的 24 步）+ `FrameBlock` + 云 push + `materialTextures[96]` + `sceneColor`/`sceneDepth` 绑定 + `cloudShapeNoise`/`cloudDetailNoise` 绑定 + `CloudVolumes` SSBO + 主体。云不 include PBR 前缀，行星本影复制一份 `CloudEclipse`（照抄 `OceanEclipse`/`PlanetEclipse` 的口径）。

### 5.3 每像素流程（`ShaderSources.Clouds.cs`）

```
main():
  1. viewDir = normalize(cameraForward + cameraRight·(ndc.x·tanHalfFov·aspect) + cameraUp·(−ndc.y·tanHalfFov))   // 与大气 pass 同式
  2. sceneDist = CloudSceneDistance(vNdc, rawDepth)     // reversed-Z：rawDepth ≤ 0 → 1e30；MSAA 取 4 样本 max；用 invViewProj 重建（禁止 rawDepth > 1e-6 判天空）
  3. 对每个 volume（当前 Draw 的 volumeIndex 指向的那一个；整卷模式由 vol.march.z 决定）：
       若 WeatherTexture < 0 或 Coverage ≤ 0 → return（未改背景）
       ── 解析远距模式（Mode == 1，CPU 判定）：见 §5.6 ──
       ── 体积模式 ──
       a. 球壳求交（稳定写法）：
            u  = dot(viewDir, centerDir)               // centerDir: 相机→球心单位向量；PlanetUp = −centerDir
            d  = R + a0                                // 相机到球心的距离（a0 = 相机高度）
            c(h) = (a0 − h) · (2R + a0 + h)            // = d² − (R+h)²，避免两个 1e13 量级相减
            b  = d · u
            disc < 0 → 该壳未命中；两根 t0 = −b − sqrt(disc)，t1 = −b + sqrt(disc)
            外层壳 h=top 求 (t0o, t1o)：未命中（或 t1o ≤ 0）→ 不画；tEntry = max(t0o, 0)；tExit = t1o
            内层壳 h=bottom 求 (t0i, t1i)，只在“前方相交”（t1i > 0）时约束：
              相机在层底以下（a0 < bottom，在内球里）→ 云区从出内球开始：tEntry = max(tEntry, t1i)
              否则（相机在层底以上）→ 云区在进内球前结束：tExit = min(tExit, max(t0i, 0))
            tEnd = min(tExit, MaxMarchDistance, sceneDist)       // 远距上限 + 前景/地形截断
            若 tEnd ≤ tEntry + 1 → return（相机在层外、向下看穿层底的情形由上面两条自动处理）
       b. 高度函数（稳定写法，无大数相减）：
            // 采样点相对相机 P = viewDir·t；相对球心 = P + centerDir·d
            // |P + centerDir·d|² = d² + 2 d u t + t²
            // altitude(t) = (a0(2R+a0) + 2 d u t + t²) / (sqrt(num + R²) + R)
            // 分子/分母量级 ~1e11 / 6e6 → 高度误差毫米级（不要写 length(P−C) − R 直接相减）
       c. 采样循环（自适应步长，起点抖动）见 §5.4；每个样本：
            h01 = (altitude(t) − BottomAltitude) / (TopAltitude − BottomAltitude)
            h01 ∉ [0,1] → 密度 0
            bodyDir = normalize(RotY(−BodyRotation) · (P + centerDir·d))        // 体固连方向（天气图）
            wuv = EquirectUv(bodyDir) + WeatherOffset                          // u = atan2(z,x)/2π + 0.5（+0.5 不能省），v = 0.5 − asin(y)/π
            w  = textureGrad(materialTextures[WeatherTexture], wuv, …)         // 或显式 textureLod；U Repeat / V Clamp
            cov = saturate(w.r · Coverage)
            if (cov < Gate) continue / break;                                   // 空列门控（入口处先整体判一次，可整像素早退）
            density = 密度函数(h01, cov, w.g, w.b, qB, bodyDir)（§5.4：qB 体固连坐标 + 风偏移 + 径向演化相位）
       d. 光照（只在 density > 0.01 时做，见 §5.4）：累加 L、T
       e. 输出（预乘）：
            airT = SkyAtmosphereScattering(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tEntry, …)
            outColor = vec4(L · airT, 1 − T)          // 混合 ONE / ONE_MINUS_SRC_ALPHA → bg·T + L·airT
  4. 未命中/被门控剔除：outColor = vec4(0)（混合对背景无影响）。
```

说明：

- **不能每帧加/删 GPU 资源**（这条 pass 只读固定缓冲/纹理，没有 handle 生命周期问题）。
- `tEntry` 取「相机到云层入口」的距离做气透视的 `maxDistance`；相机在层内 tEntry=0 → `airT = 1`。
- 深度测试：全屏 pass 无深度附件，靠 `tEnd = min(…, sceneDist)` 截断 + 入口 `sceneDist < tEntry` 直接 return（同海面 pass 的遮挡口径）。
  地形/船体在云前 → 不画云；船在云后（云在船前）→ 正常混合。

### 5.4 密度函数、步进与光照

**步进（自适应 + 抖动）**：

```
float t = tEntry + jitter * stepLen;                // jitter ∈ [0,1)：帧内 IGN / 蓝噪声化的像素抖动；P4 换时间抖动
float stepLen = BaseStep;                            // 每步后 stepLen = min(stepLen · Growth, MaxStep)
for (int i = 0; i < MaxSteps && t < tEnd && T > 0.02; i++) {
    ...
    t += stepLen;  stepLen = min(stepLen * Growth, MaxStep);
}
// 超过 tEnd 的最后一步截到 tEnd - t，并给最后一段乘覆盖率淡出（t / MaxMarchDistance 的 smoothstep(0.75, 1.0) 渐隐）
```

- 初始步长、增长、上限、最大步数来自画质档（§5.5）；`BaseStep` 从相机处开始、越远越大（EVE 的 BaseStepSize/AdaptiveStepSizeFactor/MaxStepSize 同构）。
- 起始偏移抖动把条带变成细噪点；P1 用屏幕空间 IGN 抖动即可（有半分辨率上采样后噪声被平滑）；P4 用逐帧时间抖动 + 累积。
- 早退：`T < 0.02` 或到达 `tEnd`。

**密度函数**（单位是无量纲 0..1，乘 `Density` 变成消光系数 σ 1/m）：

```glsl
// 形状（perlin-worley）在体固连坐标里采样；qB = 相对球心的采样点（已转到体固连系），bodyDir = normalize(qB)
// 时间演化：沿当地径向滚动（bodyDir · ShapeEvolution，tile 单位 [0,1)；整 tile 平移 == 噪声不变 → wrap 无跳，见 §5.7）
vec3 uvwShape = qB / shapeTiling + shapeOffset + bodyDir * ShapeEvolution;
float shape = textureLod(cloudShapeNoise, uvwShape, shapeLod).r;
// 高度调制 coverage（HZD 的 anvil：高处覆盖率被压低，云顶散开/成砧；h01 ∈ [0,1]）
float covH = pow(cov, mix(1.0, 0.55, AnvilBias * w.b * h01));   // 系数可调
// 覆盖率当概率侵蚀：coverage=0 恒 0，coverage=1 基本全满（EVE：中间值是膨胀/收缩）
float dBase = saturate((shape - (1.0 - covH)) / max(covH, 1e-3)) * HeightProfile(h01, w.g);
// 高度剖面（解析式代替 EVE 的 CoverageCurve）：底部/顶部柔边 + 类型（层云更平）
HeightProfile(h, type) = smoothstep(0.0, 0.12, h) * smoothstep(1.0, 0.82, h) * mix(1.0, 0.6, type);
// 细节侵蚀（只有 dBase > 0.02 才采 detail —— 空处省一次 3D 采样）
if (dBase > 0.02) {
    vec3 uvwDetail = qB / detailTiling + detailOffset + bodyDir * DetailEvolution;
    float detail = textureLod(cloudDetailNoise, uvwDetail, detailLod).r;   // billow（R 通道；或 .rg 组合，P2 定）
    float erosionDepth = Erosion * mix(0.35, 0.90, h01);        // 底薄顶深的侵蚀剖面（EVE 的 Erosion depth）
    density = saturate(dBase - (1.0 - detail) * erosionDepth);
} else density = 0;
```

**光照**（单散射 + 多散射近似；不是物理精确，参数为可调初值）：

```glsl
// 只对 density > 0.01 的样本做：
float sigma = density * vol.Density;                 // 消光系数 1/m
// ① 朝太阳的光步进：LightSteps 步（High 4 / Low 2），步长 lightStep = 0.15 × thickness / LightSteps（≈200 m）
float tauSun = 0;
for (int k = 1; k <= LightSteps; k++) {              // 只采 shape 噪声（不采 detail，省一半）；越界高度=0
    tauSun += SampleShapeAt(p + sunDir * (k * lightStep)) * vol.Density * lightStep;
}
float beer  = exp(-tauSun);
float multi = 0.60*beer + 0.30*exp(-tauSun*0.5) + 0.10*exp(-tauSun*0.25);   // 多散射八度近似（Wrenninge/HZD 风格，可调）
float powder = 1.0 - exp(-2.0 * sigma);              // 面向太阳的粉末/银边（只乘单散射项）
float cosTheta = dot(viewDir, sunDir);
float phase = mix(HG(cosTheta, ForwardScatter), HG(cosTheta, BackScatter), 0.3);   // HG(c, g) = (1-g²)/(4π(1+g²-2gc)^1.5)
float eclipse = CloudEclipse(pRelativeRender, sunDir);       // 复用 frame.eclipseSphere（同 OceanEclipse）
float night = smoothstep(-0.06, 0.06, dot(normalize(q), sunDir));   // 当地太阳高度（晨昏线平滑）
float daylight = night * eclipse;                            // 1 = 白昼照得到太阳；夜面/本影 = 0
vec3 sunLight = sunRadiance * daylight * phase * (beer * powder + MultiScatter * multi);
// ② 环境：底部暗、顶部亮 + 天光；夜面只剩很暗的环境色
float ao = mix(0.45, 1.0, smoothstep(0.0, 0.7, h01)) * (1.0 - 0.3 * density);
vec3 amb = (AmbientTint * (0.08 + 0.50 * daylight) + frame.ambient) * ao;
// ③ 累加（前到后）
vec3 sampleLight = (sunLight + amb) * Albedo;
L += T * sampleLight * sigma * dt;                    // 积分 dt = 该步步长
T *= exp(-sigma * dt);
```

- `sunRadiance` 取 `frame.lights[0].colorAndIntensity.rgb × intensity`（与大气 pass 同口径；无方向光时取默认白 3.0）。
- **不做**屏幕空间云影、地面云影、云对海面/船体的投射阴影（以后可加：见 §9）。
- 参数初值（P2 目检调）：`Albedo (0.93,0.95,0.98)`、`AmbientTint (0.55,0.62,0.74)`、`Density 0.02 /m`、`Erosion 0.55`、`AnvilBias 0.35`、
  `ForwardScatter 0.75 / BackScatter −0.25 / MultiScatter 0.5`、形状平铺 32 km、细节平铺 3.2 km。

### 5.5 画质档与性能预算

**总原则**：先门控（不画没云的像素）、再降分辨率（省填充）、再省步数（增长步长/上限）、最后才是时间累积。
每一项都是显式常量（`ShaderSources.CloudFragment(multisampledDepth, lowQuality)` 里的 `#define` 或常量），不按帧随机切档。

| 项 | High（默认） | Low（`--quality low`，核显/开发迭代） |
| --- | --- | --- |
| 步进缓冲 | **半分辨率**（每维 ×0.5，1080p → 960×540；P3 起）+ 双线性/深度感知上采样合成；P1 先全分辨率直出（正确性版） | 同左（0.5×0.5；或 P3 实测后降到 0.35×0.5） |
| MaxSteps | 56 | 24 |
| BaseStep | 60 m | 120 m |
| Growth / MaxStep | ×1.05 / 1500 m | ×1.08 / 2500 m |
| MaxMarchDistance（默认） | 24 km（超过按 0.75–1.0 渐隐） | 12 km |
| 光步进 LightSteps | 4（步长 = 0.15×thickness/4） | 2 |
| 3D 采样 | shape + detail（detail 仅在 dBase>0.02 时） | 仅 shape（不做侵蚀；或 detail 用单通道） |
| anti-tiling（二次 shape 采样） | 开（P2） | 关 |
| 风漂移 + 形状演化（径向滚动） | 开（偏移/相位来自 SSBO，零额外采样） | 开（同左） |
| 天气门控阈值 cov·gain < | 0.02 | 0.06 |
| 3D 噪声 mip | 是（`textureLod` 按足迹） | 是（lod 更粗） |
| 解析远距阈值 FarAltitude | max(50 km, 12×thickness) ≈ 64 km（Tulth），带 ±15% 交叉淡入 | max(50 km, 8×thickness) ≈ 42 km |
| 地图视图 | 一律解析模式（同远距） | 同左 |
| 时间累积（P4 可选） | 8×（1/8 像素/帧 + 重投影） | 关 |
| 天气图分辨率 | 2048×1024 | 1024×512 |

**预算估算（目标值，待 P3 实测）**：

- 1080p 半分辨率 = 960×540 = 518k 云像素；假设 55% 被门控/遮挡剔除 → 步进约 233k 像素。
- High：平均 ~28 步（自适应 + 早退），每步 1×(2D 天气) + 1×(shape 3D) + ~0.3×(detail 3D) ≈ 2.3 次采样；
  光步进 4 次只在 ~30% 有密度的样本上 → 平均每步再 ~1.2 次 shape 采样。合计 ≈ 233k × 28 × 3.5 ≈ **23M texel 采样/帧**。
- 形状纹理 1 MiB、细节 128 KiB，均能落在 L2；2D 天气图 8 MiB（高 mip 命中率高）。显存带宽以命中为主，
  瓶颈更可能在纹理采样吞吐/指令数：GTX 1050 级预计 **1–2 ms**、Iris Xe 级（Low 档，24 步、无侵蚀）预计 **2–4 ms**；RTX 5060 级可忽略。
- 若实测超标，按顺序启用：① 半分辨率 → 0.35；② 天气图采样每 2 步一次 / 竖直射线缓存入口 cov；
  ③ P4 时间累积 8×（EVE wiki：1× ≈ 20 fps → 8× ≈ 60–90 fps，在 1080p/1440p，是最大杠杆）；
  ④ 减少 `MaxSteps`/`MaxMarchDistance`；⑤ 关 anti-tiling（先 Low 后 High）。

### 5.6 远距 / 轨道 / 地图视图：解析模式（`Mode = 1`）

- **何时切换**：`CameraAltitude > FarAltitude`（默认 High ≈ 64 km / Low ≈ 42 km，见上表）或地图视图（`!flightView`）。
  理由：轨道/地图上云层厚度相对视距只有几个像素，体积步进既慢又容易噪；EVE/Blackrack 的"scaled fade / orbit mode"、
  我们的海面远距走掩码模式都是同一个取舍。
- **解析模式流程**（同一管线里的 `if (Mode == 1)` 分支，一次 `Draw`）：
  1. 视线与云中面球（`R + 0.5·(Bottom+Top)`）解析求交（同样用稳定因式分解）；未命中 → 不画。
  2. 与海面远距同口径的**前景遮挡**：全屏 pass 无深度附件；用 `sceneDist` 与 `OccluderRadius`（不透明底球，`body.Radius×1.002`）比：
     `sceneDist < OccluderRadius − max(4, R·0.0015)` 说明有别的物体挡在星球前 → `discard`；
     等于底球距离（画的是星球本体或天空）→ 继续画。**不能只看近距深度**（同海面 2027-01-01 的教训）。
  3. 命中方向 → 体固连 EquirectUv → 天气图 `cov = w.r·Coverage`。`alpha = smoothstep(0.05, 0.85, cov) × Fade × limbFade`
     （`limbFade = smoothstep(0, 0.25, |dot(hitNormal, −viewDir)|)`，避免球缘硬边一圈）。
  4. 着色：`albedo × (sunRadiance·eclipse·max(dot(n,sun),0) × 0.9 + ambient·AmbientTint)`（球面法线 = 命中点径向），
     `outColor = vec4(color·alpha, alpha)`（预乘混合，覆盖在底球云层方向上的那部分像素）。
- **交叉淡入**：体积→解析的过渡带 `[FarAltitude·0.85, FarAltitude·1.15]`：体积模式把 `alpha ×= (1 − Fade)`、解析模式把 `alpha ×= Fade`
  （`Fade` 由提取层按相机高度算好写进 `CloudVolume.Fade`，两模式各用一次，不同时满权重）。防止切档跳变/闪烁。
- **地图视图**：`Sky = None`，背景是清屏色+线层；解析云层只用天气图 + 太阳朝向，不开体积。

### 5.7 时间、风、形状演化与体固连

云随时间有两件独立的事：**位置在动**（风）和**形状在变**（演化）。两者都体固连、都在 CPU double 里算相位后 `fract` 取模。

- **体固连**：天气图 uv 与 3D 噪声坐标都必须在**天体固连系**采样（否则行星自转时云会相对地面滑动，或随渲染帧旋转漂移）。
  `BodyRotation = body.RotationAngleAt(simTime) − frameRotation`（提取层算）：飞行视图当前地形天体时 = 0（render frame 已经是它的体固连系），
  地图视图（frameRotation = 0）时 = 天体自转角；其它可见天体同理。shader 里 `bodyDir = RotY(−BodyRotation) · renderDir`。
- **位置漂移（风）**：`CloudProfile.WindEast/WindNorth`（m/s，体固连）；提取层每帧在 **double** 里算偏移并取模：
  - 噪声偏移：`ShapeOffset = fract(windBodyVector · now / ShapeTiling)`（vec3，tile 单位；`fract` 取正），
    `DetailOffset = fract(wind · now / DetailTiling)`（同一物理风速，detail tile 小 10× → 相位走得快 10×，正好是小尺度湍流更快流过）。
  - 天气图偏移：`WeatherOffset.u = fract(−WindEast · now / (2π·R))`（u 是一整圈经度；v 不动）。
  - **不要**把裸 `(float)now` 直接乘速度传进 shader（大时间 float 精度不够、会抖）；也**不要**让 wrap 周期不是整数 tile
    （跨周期会跳；tile 单位的 `fract` 天然满足：平移整数个 tile 后噪声/天气图完全相同）。
- **形状演化（自动变形，v1 就做）**：两层噪声沿**当地径向**滚动——
  `uvwShape = qB/ShapeTiling + ShapeOffset + bodyDir·ShapeEvolution`、
  `uvwDetail = qB/DetailTiling + DetailOffset + bodyDir·DetailEvolution`（`qB` = 相对球心的体固连坐标，`bodyDir = normalize(qB)`，天气图本来就要算它，**零额外采样**）。
  提取层在 double 里算相位：`ShapeEvolution = fract(EvolutionSpeed·now / ShapeTiling)`、`DetailEvolution = fract(DetailEvolutionSpeed·now / DetailTiling)`
  （`EvolutionEnabled = false` 时都置 0）。物理意义：3D 噪声沿径向以 2 m/s（shape）/ 5 m/s（detail）穿过不动的采样点 →
  观感是云团缓慢上涌/翻卷、云边细节更快地"沸腾"，而云的位置（天气图覆盖率）不动：**风管位置、径向滚动管形状，两者解耦**。
  - **wrap 为什么无跳**：3D 纹理在 tile 单位上周期；`fract` 每次回绕等于把采样坐标平移整数个 tile（32 km / 3.2 km）→ 每点噪声值相同。
    Tulth 参数下：shape 32 km @ 2 m/s ≈ 4.4 h 一个回绕周期，detail 3.2 km @ 5 m/s ≈ 10.7 min（太快就把 `DetailEvolutionSpeed` 调到 1–2 m/s）。
  - **为什么是径向而不是世界 +Y**：行星是球，世界 +Y 只在两极算"上"；径向滚动在任何纬度都读作"云在长高/翻腾"，且与体固连语义一致。
  - **可选增强（P2，按观感取舍）**：`WarpStrength`——用 detail 噪声对 shape 采样坐标做小幅域扭曲让形体更有机（每样本多 1 次 detail 采样，只 High 开）。
- **不做（v1）**：天气图本身除了整体漂移之外的系统演化——云层整片长出/散掉、雨/雾的淡入淡出（EVE 的 Time-settings：coverage 过渡=膨胀/收缩、density 过渡=变透/变实）、
  全场动态天气图；`FlowMap` 的局部环流（气态巨行星条带/气旋旋转，EVE Release 2 起）。都列 §9。
- 无大气/无云天体：`CloudProfile.None` → 提取层不提交卷 → 渲染器 `CloudVolumeCount == 0` → 整个 pass `return`（零开销）。

## 6. 提取层（TSP.Viewer）

- **`Program` 启动**：收集有云的天体（`body.Clouds.Enabled`），为每个调用 `CloudTextureAssets.LoadOrCreate(dataDir, body.Id, profile, low ? 1024 : profile.WeatherWidth, low)`，
  把生成的天气图作为 `TextureSource(..., Srgb=false)` 追加到 `textureSources`，记录 `bodyId → 槽位号`；把 `(profile, weatherSlot)` 传给 `RenderExtract.RegisterBodies`。
  （纹理槽预算：Tulth 现在 82/96，加 1 张 = 83/96；`MaxTextures` 不动。）
- **`RenderExtract`**：新增 `CloudBody` 注册表 + `AddCloudVolume(string bodyId, Double3 worldCenter, Double3 eye, double frameRotation, double bodyRotation, double now, bool flightView)`（写在 `AddWaterSurface` 旁边；`bodyRotation = body.RotationAngleAt(simTime)`）：
  - 跳过未注册/无云天体（静默，同 `AddWaterSurface`）。
  - `CenterDir = ToLocalDir((worldCenter − eye).Normalized)`、`PlanetUp = −CenterDir`；
    `d = (worldCenter − eye).Length`（double）；`R = cloudBody.Radius`（`terrainSurface.MeanRadius`，无地形时 `body.Radius`）；
    `Altitude = (float)(d − R)`；`OccluderRadius = body.Radius × 1.002`（与 `AddBody` 的 `BodyInflation` 同值）。
  - `BodyRotation = bodyRotation − frameRotation`（`ToLocal` 已经按 `frameRotation` 旋转，这里对正）。
  - 风偏移 + 径向演化相位（`now`、double，§5.7）：`ShapeOffset / DetailOffset / WeatherOffset`、`ShapeEvolution / DetailEvolution`
    （`EvolutionEnabled = false` 时两个演化相位置 0）；`FarAltitude = max(50 km, (low ? 8 : 12) × thickness)`；
    `Mode = (!flightView || Altitude > FarAltitude) ? 1 : 0`；`Fade = clamp((Altitude − 0.85·FarAltitude) / (0.30·FarAltitude), 0, 1)`（平滑过渡带）。
  - 超过 `MaxCloudVolumes` 时丢弃最远的（或只提交当前/最近 4 颗）并限流日志一次。
- **`Program` 每帧**：在 `AddWaterSurface` 的循环后面同样遍历 `system.All` 调 `AddCloudVolume(body.Id, body.AbsolutePositionAt(simTime), camera.Eye, renderFrameRotation, body.RotationAngleAt(simTime), now, flightView)`；
  不提交无云天体。
- `--quality low`：`lowQuality` 同时决定天气图宽度（1024）与着色器 `CLOUD_LOW` 变体，以及 `FarAltitude` 的低档系数。
- 模拟/物理/存档**完全不动**（云是纯视觉，无玩法状态）。

## 7. 阶段与验收

1. ✅ **P0 Core 数据与资产**：`CloudProfile`（None/EarthLike/TulthLike）+ `CelestialBody.Clouds` + `TolarSystem` Tulth 配置；
   `CloudTextureAssets`（类地气候带 + 程序噪声、2048×1024 / Low 1024×512、指纹缓存 `data/clouds/<body>/weather.png`、`.gitignore` 加 `/data/clouds/*/`）；
   `Program` 把天气图放进纹理表并传给 `RenderExtract`。
   验收：`dotnet build`（Release）0 错误；`CloudTextureAssetsTests` 全过（确定性/无缝/气候带/尺寸/指纹）；
   生成的 weather.png 目检（R 通道有清楚的气候带 + 涡旋）；纹理表日志 83/96。
2. ✅ **P1 云 pass 基础（全分辨率直出，正确性优先）**：`Scene.CloudVolumes/CloudVolumeCount`；绑定 19–21 + 池 + 四处描述符写入；
   3D 噪声生成与 `UploadVolume`（shape 64³ / detail 32³ + mip）；`ShaderSources.Clouds.cs`（稳定球壳求交/高度、
   天气门控、密度函数（含径向滚动相位）、简单光照、气透视 + 预乘混合）；`VulkanRenderer.Clouds.cs`（管线、`_cloudVolumeBuffer` 填充、`RecordCloudPass`）；
   `DrawFrame`: `RecordOceanPass → RecordCloudPass → RecordParticlePass`；`RenderExtract.AddCloudVolume`（风偏移 + 演化相位）+ `Program` 接线。
   验收：4 张截图——① 地面仰视晴空积云（有立体感、地平线被气透视洗淡）；② 低空穿过云层（白化过渡平滑、无硬切）；
   ③ 200 km 轨道看云顶/晨昏线（解析模式生效、没有整层被底球挡掉或盖住飞船）；④ 夜面云（只剩暗轮廓）；
   再拍同一机位相隔 60 s 的两帧：云的形状/位置随 `now` 变化；另拍 Tunar（无云、无 pass 开销）；`--quality low` 能启动并出图；`run-tests`（冒烟）全过。
3. ✅ **P2 外观**：细节侵蚀、多散射/powder/双叶 HG、云类型 G 通道（积云↔层云剖面/侵蚀/顶高）、
   anti-tiling（双 shape 采样加权）、云的 Fade/远端渐隐、风向与体固连回归（无风时固定地面点 1 小时内云位置不漂、形状仍在变）、
   形状演化手感调参（`EvolutionSpeed / DetailEvolutionSpeed`；可临时把速度 ×20 快进跨 wrap 周期验证无跳）、可选 `WarpStrength` 域扭曲，
   调到可看的默认参数并写进 `CloudProfile.TulthLike()`。
4. ✅ **P3 性能与分档**：半分辨率步进缓冲（RGBA16F，`_cloudImage`）+ 合成 pass（全屏采样上采样，深度感知可选）+ resize 处理；
   步长/lod 细节、`CLOUD_LOW` 变体接通 `--quality low`；解析远距模式与交叉淡入；实测 High/Low 帧时间（日志 + `--quality low` 对比），
   按 §5.5 的杠杆调参；若形状噪声生成 > 0.5 s 加 `data/clouds/noise-v1.bin` 缓存。
   验收：在目标机（或同档）记录 High/Low 的云 pass 开销；`scripts\play.cmd --quality low` 启动/目检 OK；无明显条带/闪烁/切档跳变。
5. ⏸ **P4 可选（本期未做）**：时间累积 8×（1/8 像素/帧 + IGN 时间抖动 + 历史 ping-pong 两图 + 重投影：上一帧 `viewProj` +
   提取层给的 `PrevRenderToPrevClip` 矩阵；resize/切换视图/传送/时间跳变必须 reset history；EVE wiki 的 8× 甜点与 16× 劣化作参照）；
   高层薄云（天气图 A 通道，第二薄层或同 pass 第二次求交）；地面云影的廉价近似（地面点沿太阳方向投影到云层采天气图覆盖度，改 PBR/海面太阳项）。
6. ✅ **P5 收尾**：`AGENTS.md` 新增 §3.12 体积云小节（口径/常量/坑）；`decision-log.md` 记录；最终截图清单；
   全量 `dotnet test`（注意本机 testhost 环境问题记在 2026-12-31：xunit testhost 曾 0xC0000022 起不来，Core 测试以 CI/临时探针为准）+ `dotnet run --project tests/TSP.Render.Smoke`。

**冒烟测试（`tests/TSP.Render.Smoke/Program.cs`，不必显卡，仿海面 `ocean pass:` 那条）**：

- `CloudFragment(false,false)` / `(true,false)` / `(false,true)` 反射取源码字符串：包含 `CloudPush`、`sampler3D`、`cloudShapeNoise`、
  `cloudDetailNoise`、`CloudVolumes`、`SkyAtmosphereScattering`、`CloudEclipse`、`CloudSceneDistance`、门控 `coverage` 判断、
  `ShapeEvolution` / `DetailEvolution`（径向滚动项）；MSAA 变体含 `sampler2DMS` 与 `#define MSAA_DEPTH 1`；Low 变体含更少的 `SKY_VIEW_STEPS` 与 `CLOUD_LOW` 标记。
- `sizeof(CloudConstants) == 16`（≤ `ObjectConstants` 的 212 B push 范围）；`CloudVolumeGpu` == 192 B 且首字段偏移正确（声明的 vec4 槽数 × 16）。
- `Scene.CloudVolumes` / `CloudVolumeCount` / `MaxCloudVolumes == 4` 存在；`CloudVolume` 含 `WeatherTexture/CenterDir/Altitude/OccluderRadius/BodyRotation/Mode/Fade/ShapeEvolution/DetailEvolution`。
- `VulkanRenderer` 有 `RecordCloudPass`；`VulkanRenderer.Clouds.cs` 的 shader/绑定常量包含 binding 19/20/21（反射字段或文本检查）。
- `CloudNoiseVolume` 确定性 + 尺寸/范围/mip 检查；球壳公式的 CPU 对照（用小 R 算两根的解析值 == 公式值；`c(h)` 因式分解与 `d²−(R+h)²` 双精度结果一致）。
- `DrawFrame` 顺序检查（与现有 atmosphere/ocean 检查同风格）：`RecordCloudPass` 在 `RecordOceanPass` 之后、`RecordParticlePass` 之前。

## 8. 默认决定（待确认）

- **形态**：全屏解析球壳 + 体积步进（不做网格/公告板/求解器）；与海面 pass 同构（预乘混合、大气 pass 之后、粒子之前）。
- **数据模型**：`CloudProfile` 挂 `CelestialBody`（默认 None）；天气图 1 张/行星（R coverage、G type、B top bias、A cirrus 预留），
  2048×1024（Low 1024×512），程序生成 + 指纹缓存；每颗云行星占 1 个纹理表槽。
- **噪声**：2 张 3D 纹理（shape 64³ RGBA8、detail 32³ RGBA8，带 mip，启动生成，必要时磁盘缓存），新绑定 20/21；卷参数走 SSBO 绑定 19。
- **首版只做 1 个主云层**（积云/层云，Tulth 1.2–6.5 km）+ 远距解析模式；高层薄云/第二层放 P4。
- **时间演化（v1 就做）**：位置漂移（风：天气图 u + 噪声偏移）与形状演化（shape/detail 噪声沿当地径向滚动）都要有，零额外采样；
  相位在 CPU double 取模（整数 tile 周期，wrap 无跳）；天气系统生消/Time-settings、FlowMap、强域扭曲放以后。
- **性能档**：半分辨率步进（P3）+ 门控 + 自适应步长 + High/Low 两档；**时间累积 8× 放 P4（可选）**，若 P3 达标可不做。
- **不做（本期）**：地面云影/云影投海面、云反射/探针、SSR 里的云、透明玻璃后的云、云内雨/雷/音效、玩法（浮力/气象）、手绘天气图工具、
  云层整片生消/动态天气图、FlowMap 局部环流。
- **未知待定**：是否要把 `CloudProfile` 同时做成 `AtmosphereModel` 那样的只读单例预设集合（`CloudProfile.TulthLike` 已是工厂）；
  Low 档的半分辨率系数 0.5 还是 0.35（等 P3 实测）。

## 9. 以后可加（不在本期）

- **时间累积 8× + 重投影**（EVE 的最大优化）；**light volume**（低分辨率 3D 光照体积，负责远距云影 + 环境光，EVE Release 4 / Blackrack changelog）；
- **地面云影**：廉价版用天气图沿太阳投影采样；完整版用 light volume / 屏幕空间云影（EVE/Blackrack 同款）；
- **多层/重叠**：高层卷云（A 通道）、积雨云独立层；重叠层的渲染顺序（EVE Release 5 的 overlapRenderOrder）；
- **FlowMap**（气态巨行星的经向条带/气旋旋转，EVE Release 2+ / Jool 的做法）；`Banded` 天气风格 + 流场；
- **天气图随时间变化 / 云层生消**：两张天气图相位交叉淡入或低频 3D 噪声调制 coverage；EVE 式 Time-settings（coverage 过渡=膨胀/收缩、density 过渡=变透/变实）做雨/雾周期与局部天气；
- **更强的形状演化**：域扭曲（warp/curl 噪声）与形态 morph（两相 shape 噪声按时间权重混合），代价是每样本额外采样；
- **Nubis³ 式体素烘焙云**（离线体素/SDF 换近景极限质量，代价是烘焙资产管线）；
- **云与载具交互**：穿云时的音效/雨/结冰/进气（需求以后定）；
- 云在反射探针/平面反射/SSR/透明层里的可见性；手绘/编辑天气图的工具（参考 EVE in-game painter）。

## 10. 坑与规避

1. **行星尺度 float32 精度**：球壳求交不要写 `dot(oc,oc) − (R+h)²`（两个 1e13 量级相减）；
   用因式分解 `c(h) = (a0 − h)(2R + a0 + h)`；高度不要写 `length(P − C) − R`，用 §5.3 的分子/分母式（毫米级误差）。
   如果轨道/地平线（disc → 0 附近）仍抖动，再借海面 shader 的 `dsTwoSum/dsTwoProd/dsMul/dsSqrt` 做双单精度判别式。
2. **天气图接缝与极点**：uv 公式必须与地形一致：`u = atan2(z,x)/(2π) + 0.5`（**+0.5 不能省**，少了差 180°），`v = 0.5 − asin(y)/π`；
   采样用 `textureGrad` 或显式 `textureLod`（`atan2` 缝上隐式导数会爆掉糊 mip）；天气图生成必须在**方向域**做 3D 噪声，不在 uv 域。
3. **3D 噪声平铺重复**：shape 平铺不要 < ~16 km（轨道上会看到规则重复网格）；32 km + 天气覆盖率变化 + anti-tiling（High）掩盖；
   detail 平铺 3.2 km 很小但有 shape/覆盖调制，重复不明显。mip 必须用（循环里显式 lod），否则远处闪成噪点。
4. **时间/风/演化的精度与 wrap**：风偏移与演化相位都在 CPU double 算好再取模（tile 单位 / u ∈ [0,1)），**不要**传裸时间给 shader 乘速度；
   模数必须是整数 tile（`fract(speed·t/tile)` 天然满足），否则每个周期跳一下；径向演化的相位只加在噪声坐标的 tile 单位上
   （`+ bodyDir * phase`），不要在外面再乘任意缩放（会破坏周期）；速度乘以 20 加速测试时也要保持 `fract`（只改速度不改模数）。
5. **体固连**：`BodyRotation` 语义要写死并测（无风时云不相对地面滑）；地图视图（frameRotation=0）与飞行视图（当前天体=0、别的天体非 0）都要对。
6. **reversed-Z 深度**：深度 0 = 天空，**不要**用 `rawDepth > 1e-6` 判天空（轨道上行星 rawDepth ~1e-7，海面踩过的坑）；
   用 `invViewProj` 重建距离（`CloudSceneDistance`），MSAA 深度取 4 样本 `max`。
7. **远距/地图遮挡**：全屏 pass 无深度附件；解析模式要像海面那样用 `OccluderRadius`（底球半径）做前景遮挡测试，
   不能只在近距测（否则轨道飞船被云盖住 / 云被底球挡掉）。底球膨胀 1.002（≈ +5.8 km）与云顶 6.5 km 很接近，数值要按 §5.6 的口径对。
8. **描述符漏写**：绑定 19–21 要同时写进 frame/mirror/probe 三套 set 和 resize 重写路径（共 4 处）；漏一处 = 验证层报错或采到空描述符。
9. **push/SSBO 与 GLSL 逐字节一致**：`CloudVolumeGpu` 192 B、`CloudConstants` 16 B，冒烟锁大小/偏移；改字段按 16 字节对齐边界改。
10. **透明层/反射/探针/粒子不含云**：已知取舍（同大气/海面），别当 bug 修；文档里写清。
11. **MSAA 变体**：云 pass 与海面一样要 `sampler2DMS` / `sampler2D` 两个 shader 变体（`#define MSAA_DEPTH`），Low 档无 MSAA。
12. **半分辨率缓冲/时间累积的生命周期**：resize 要重建 `_cloudImage`（和 history）；时间累积在切视图/传送/时间跳变/resize 时要 reset；
   **不要**为了云引入第二个 command buffer/fence（一帧在飞规则不动）。P1 全分辨率直出不存在这个问题，P3/P4 再按海面 `_oceanGrid`/`_oceanImage` 的方式管。
13. **性能回归防线**：每个阶段都跑 `--quality low` 与默认 `high`，看日志帧时间与截图；云 pass 没提交任何卷时必须 `return`（零成本）；
   不要让天气图/噪声在每帧重生成（启动一次 + 缓存）。

## 11. 参考链接

- EVE-Redux（KSP raymarched clouds，源码 + wiki）：
  - 仓库 <https://github.com/LGhassen/EnvironmentalVisualEnhancements>
  - 概览（CoverageMap / CloudTypeMap / FlowMap / 层阴影等）<https://github.com/LGhassen/EnvironmentalVisualEnhancements/wiki/Raymarched-Clouds-Overview>
  - 配置（CloudTypes、噪声 octave/lacunarity/persistence/erosion depth、RaymarchingSettings、相位函数）<https://github.com/LGhassen/EnvironmentalVisualEnhancements/wiki/Raymarched-cloud-configuration>
  - 时间放大与去平铺（8× 60–90 fps vs 1× ~20 fps）<https://github.com/LGhassen/EnvironmentalVisualEnhancements/wiki/Temporal-upscaling-and-noise-detiling>
  - Release 5 changelog（Erosion depth/DensityCurve/anti-tiling/light volume/重叠层等）<https://github.com/LGhassen/EnvironmentalVisualEnhancements/wiki/Release-5-changelog-(28%E2%80%9009%E2%80%902025)>
- Low-End Volumetric Clouds Mod（KSP，核显优化，GPL-3.0）：<https://github.com/hkha-3/Low-End-Volumetric-Clouds-Mod>
- Blackrack's Volumetric Clouds 更新日志镜像：<https://github.com/TheFactoryMustGrow/KSP_Volumetric_Clouds/blob/main/Changelog.txt>
- SebLague/Clouds（Unity raymarch 教学实现）：<https://github.com/SebLague/Clouds>
- KonaBaker/Aerkanis（Nubis³ 体素云，Vulkan+Slang）：<https://github.com/KonaBaker/Aerkanis>
- Nubis: Authoring Real-Time Volumetric Cloudscapes with the Decima Engine（SIGGRAPH 2017）：
  <https://advances.realtimerendering.com/s2017/Nubis%20-%20Authoring%20Realtime%20Volumetric%20Cloudscapes%20with%20the%20Decima%20Engine%20-%20Final%20.pdf>
- Jack Tollenaar, Volumetric Cloud Rendering（低分辨率体素云实现与优化总结）：<https://www.jacktollenaar.top/articles/clouds.html>

## 12. 落地记录（2027-01-01，与草案的差异）

**文件清单**

| 文件 | 内容 |
| --- | --- |
| `src/TSP.Core/World/CloudProfile.cs` | 新建：`CloudWeatherStyle`（None/EarthLike/Banded/Uniform）、`CloudProfile`（全部参数 + `Validate()` + `None` + `TulthLike()`） |
| `src/TSP.Core/World/CelestialBody.cs` / `TolarSystem.cs` | `CelestialBody.Clouds`（默认 `CloudProfile.None`，ctor 校验）；Tulth 传 `CloudProfile.TulthLike()` |
| `src/TSP.Core/Clouds/CloudTextureAssets.cs` | 新建：`CloudWeatherTexture` + `Create` / `LoadOrCreate`，方向域 3D 值噪声 fBm 生成天气图（R coverage / G type / B topBias / A cirrus 预留），指纹缓存 `data/clouds/<id>/weather[-w].png + .meta`；**`GeneratorVersion = 4`** |
| `src/TSP.Render/Scene.cs` | `CloudVolume` 结构、`CloudVolumes` / `CloudVolumeCount` / `MaxCloudVolumes = 4` |
| `src/TSP.Render/CloudNoiseVolume.cs` | 新建：确定性周期 value/Worley 噪声，shape 64³（R=perlin-worley 归一 0..1，G/B/A=billow Worley fBm 4/3/8/16 周期）、detail 32³（R/G=billow，B=wispy value fBm，A=mix），CPU 盒滤波 mip 链到 1³ |
| `src/TSP.Render/ShaderSources.Clouds.cs` | 新建：`CloudFragment(multisampledDepth, lowQuality)`（全屏解析球壳 + 体积步进 / 远距解析）、`CloudCompositeFragment`（半分辨率云缓冲上采样） |
| `src/TSP.Render/VulkanRenderer.Clouds.cs` | 新建：`CloudConstants`(16 B push)、`CloudVolumeGpu`(192 B = 12 vec4)、3D 纹理上传、`FillCloudVolumes`、`RecordCloudPass`（半分辨率 march → 合成） |
| `src/TSP.Render/VulkanRenderer.Resources.cs` / `VulkanRenderer.cs` | `UploadVolume`；绑定 19（SSBO）/20（shape 3D）/21（detail 3D）/22（cloudMap）；描述符池 `3*(18+MaxTextures)` + 9 storage；writes/copy 23 项；`_cloudImage/_cloudView`（宽高各 /2，RGBA16F，无 MSAA）、`_cloudExtent`，`Resize` 释放重建，`UpdateHdrSceneDescriptor` 三套 set 加写 binding 22；`DrawFrame` 在 `RecordOceanPass` 后调 `RecordCloudPass` |
| `src/TSP.Viewer/RenderExtract.cs` / `Program.cs` | `CloudBody`/`_cloudBodies`/`AddCloudVolume`（double 算风偏移与演化相位并 `Fract01` 取模）；`RegisterBodies(..., cloudWeatherTextures)`；天气图进纹理表（`srgb: false`、`Equirectangular`，日志 `[clouds] ...`）；每帧 `AddCloudVolume` |
| `tests/TSP.Render.Smoke/Program.cs` | 新增 `cloud pass:` 检查（源码串/变体/结构体大小/字段/RecordCloudPass/球壳公式/噪声确定性与 mip/统计） |
| `tests/TSP.Core.Tests/CloudTextureAssetsTests.cs` | 新增 7 条 xunit（确定性、接缝、ITCZ>副热带、缓存指纹与重建、风格区分、Tulth/Tunar 配置、Validate 拒绝非法值） |

**与草案的数值/口径差异（以此为准）**

- `CloudProfile.Density` 默认 **0.0035 /m**（草案 0.02 在第一版里一两步就光学厚成灰板；现在 opaque 积云几百米厚，光步进能分辨内部）。
- `TulthLike()`：`Seed = 19`（使默认黎明/正午着陆点上空都是"局部 0.5–0.8 覆盖"的碎云而不是晴空或全天阴）、`Coverage = 1.0`、`Erosion = 0.55`、`AnvilBias = 0.35`、`ShapeTiling = 32 km`、`DetailTiling = 3.2 km`、`ForwardScatter = 0.75`、`BackScatter = -0.25`、`MultiScatter = 0.5`、`WindEast = 12 m/s`、`EvolutionSpeed = 2 m/s`、`DetailEvolutionSpeed = 5 m/s`。
- 天气图 EarthLike：气候带只做"覆盖概率偏置"，主噪声幅度 ±0.35×(n 5 阶 fBm) + 1.7 低频经向干湿扇区 + 0.35×(n2 4 阶) + 0.30×风暴，最后 `SmoothStep(0.32, 0.92, ...)`——避免赤道/中纬变成整圈饱和的 255 阴云带（均需同步 `CloudTextureAssets.GeneratorVersion = 4`）。
- **坐标口径（踩坑，务必保持）**：`CloudVolume.CenterDir` = 相机→行星心单位向量；`q0 = centerDir*(R+a0)` 是"相机→地心"向量。光线球面二次方程 `t² − 2·bRay·t + c = 0`，根是 **`bRay ± sqrt(bRay² − c)`**（`bRay = d·u`）；高度分子是 `a0(2R+a0) − 2·bRay·t + t²`（**负号**）；采样点相对地心 = `viewDir·t − q0` 再 `CloudToBody(·, bodyRot)`；本影/气透视用相机相对渲染坐标 `pRender = viewDir·t`。第一版把 `bRay` 符号和 `+2bRay·t` 写反，云完全不画；`night = smoothstep(dot(bodyDir, sunDirBody))` 必须同一体固连系。
- 云片元在**半分辨率**渲染：`CloudSceneDepth(vNdc)` 必须由 NDC 乘 `textureSize(sceneDepth)`（MSAA 分支 `textureSize(sceneDepth)`，单采样分支 `textureSize(sceneDepth, 0)`）定位全分辨率深度 texel；**不能**用 `gl_FragCoord.xy`（会取到画面左上 1/4 的深度，出现随机遮挡错误）。
- `CloudPhase` 双叶 HG 必须限幅：`0.40 + 0.45·min(HG(gF),4) + 0.25·min(HG(gB),2)`——未限幅的 `g=0.75` 前向峰 ~28 倍，抬头看天/正午会把整层云洗成平白。
- 解析模式（`Mode = 1`：地图视图或飞行视图 `altitude > FarAltitude`，`FarAltitude = max(50 km, (low?8:12)·thickness)`，淡入带 0.85–1.15 倍 FarAltitude）：用中云高球面求交 + 天气图覆盖 + 前景遮挡（**射线与遮挡球面的交点距离**：`occAlt = OccluderRadius − R`、`cOcc = (a0−occAlt)(2R+a0+occAlt)`、`tOcc = bRay − sqrt(bRay² − cOcc)`，命中 `occluderLimit = tOcc`，否则退回 `tHit`；`sceneDist < occluderLimit − max(4, R·0.0015)` 才剔除，`OccluderRadius` 取 `_bodyMeshes[bodyId].Scale` = 底球膨胀 1.002 半径）。体积模式 `Fade ∈ [0,1]` 为向解析淡出的权重，体积 alpha 乘 `(1 − fade)`。
- **体积步进范围（修正后的口径）**：`tEnd = min(tExit, sceneDist)`（球壳几何有界，不做距离硬截断，无 `farFade`）；在 `[tEntry, tEnd]` 上用 `CLOUD_STEP_SPREAD = 3.0` 的指数展散步长 `dt_i = stepScale·ratio^i·(ratio−1)`（`spanExp = exp(SPREAD)−1`、`ratio = exp(SPREAD/N)`、`stepScale = path/spanExp`，N 步和恰为整段；起始 jitter），High `N = 56`（首步约 15 m@天顶 / 300 m@地平线，末步约 20×），Low `N = 24`；shape/detail 的 `textureLod` 用 `footprint = max(dt, t·pixelAngle)`。`CloudVolume.MaxMarchDistance` 字段保留布局但不再使用。
- **气透视**：体积/解析两支都把 `SkyAtmosphereScattering(...)`（`maxDistance = tEntry` / `tHit`）的入射散射 `airIn` 计入预乘颜色：`outColor = vec4(scattered·airT·volumeFade + airIn·alpha, alpha)`（解析：`outColor = vec4((color·airT + airIn)·alpha, alpha)`）。

**修复记录（同日，用户目检发现两个「硬裁剪」bug）**

1. **轨道/远距视图行星盘中出现无云圆洞 + 环形硬边**：解析模式前景遮挡把"相机到场景距离" `sceneDist` 与 `occluderRadius`（行星半径本身，约 2.92e6 m）直接比大小。相机距行星中心 5.5e6 m 时星下点 `sceneDist ≈ 2.59e6 < occluderRadius` → 整个盘面被剔除；200 km 轨道时全盘被剔除，靠边只有一圈贴边的云。改为与射线−遮挡球交点 `tOcc` 比较（见上）。
2. **地面仰望只有天顶一圈有云、往地平线方向被一个圆形硬边切掉、远处还有褐色块**：体积步进用固定步长预算（60 m 起步、每步 ×1.05、上限 1500 m、最远 24 km）只能覆盖约 15 km 路径，而地表到地平线的掠射视线在薄壳里要走 80–195 km；射线 `tExit > 24 km` 时 `tEnd` 被钳到 24 km、`farFade = 1 − smoothstep(20.4, 24, 24) = 0` → 天顶周围一个约 16°–19° 仰角的圆之外**整片天空零云**。改为在 `[tEntry, tEnd]` 上指数展布覆盖整段（见上）；同时补上气透视入射散射 `airIn`，否则远处云只乘透射率会变成暗褐色剪影/块（之前被圆边挡在视野外所以没暴露）。
- 修复后复测（RTX 2060 SUPER @1280×720，`--frames 60`）：地面默认视角 15.0 fps（high）/ 15.1（low）；地面仰视 16.6（high）/ 17.5（low）；5500 km 审视视图 51.2 fps（high）。冒烟 `cloud pass` 检查通过并新增防线：必须含 `spanExp`、`occluderLimit`、`tOcc = bRay − sqrt(discOcc)`、`airIn * alpha`，禁止 `sceneDist < occluderRadius`、`farFade`、`CLOUD_MAX_MARCH`、`CLOUD_BASE_STEP`。截图已用修复后版本覆盖 `artifacts/screenshots/clouds-*.png`（新增 `clouds-ground-yaw0.png` 仰视满云天空）。
- 半分辨率缓冲 `_cloudImage` 是 RGBA16F **单采样**（`_cloudPipeline` 的 sample count 1、预乘混合 `One / OneMinusSrcAlpha`，加载 Clear 后逐卷叠画）；合成 pass `_cloudCompositePipeline` 复用 `oceanPipelineInfo`（MSAA sample count 与 `_hdrColorImage` 匹配、预乘混合、Load），采样 binding 22 `cloudMap`。
- `RecordCloudPass` 在 `count <= 0`、或没有任何 `WeatherTexture >= 0 && Coverage > 0 && Mode >= 0` 的卷时直接 `return`（零开销）；Tunar/Tolar 不注册 `CloudBody`。

**实测与验证（本机 NVIDIA RTX 2060 SUPER，1280×720，`--frames 60`）**

- 地面仰视（`--time 21600 --pitch -0.55 --distance 14`，高画质 14.7 fps / 低画质 15.6 fps，地面帧时间主要被 939–1011 个地形 patch 拖住）；2000 km 轨道解析模式 56.6 fps（high）/ 61.9 fps（low）——解析云在远距几乎零成本。
- 截图（`artifacts/screenshots/`，均为程序内 `--shot` 读回）：`clouds-ground-up.png`（默认黎明仰视）、`clouds-noon-up.png`（正午仰视）、`clouds-noon-up-low.png`（`--quality low`）、`clouds-inspect.png`（5500 km 解析视图，t=0）、`clouds-inspect-t600.png`（+10 min：云带移动/形态变化，逐像素平均差 9.7/255）、`clouds-inspect-tunar.png`（无云）、`clouds-orbit-200.png`（200 km 轨道）、`weather-preview.jpg`（天气图 R/G/B 预览）。
- 冒烟：`cloud pass` 检查通过；同一运行里 `the atmosphere follows the layered USSA76 profile ...: density jumped at 12000 m` 是**既有失败**（`SkyModel`/`AtmosphereModel` 未在本次改动中修改，与云无关）。`dotnet test` 本机仍因 testhost 启动 `Win32Exception (5) 拒绝访问`（既有环境问题）；`CloudTextureAssetsTests` 的 7 条断言已用独立的 TSP.Core 探针程序逐条跑通（确定性/接缝/ITCZ/缓存/风格/配置/校验全过）。
- 未做/已知限制（与 §9 一致）：P4（时间累积 8×、高层卷云 A 通道、地面云影）、云在反射/探针/SSR/透明里的可见性、云片元不做深度写（透明层按既有取舍在合成 pass 叠在云之上）；半分辨率缓冲合成是双线性上采样（无深度感知权重），近景云边缘略软。

**修复记录 2（同日，用户第二轮目检）**

1. **轨道↔大气过渡突变**：旧 shader 按 `Mode` 在解析/体积两支里二选一 `return`，但 `Fade` 在 54–64 km 区间把体积 alpha 乘了 `(1−fade)` 而解析支还没画——云先淡出再在 64 km 跳回解析，形成突变。现在 shader 把两支拆成 `CloudAnalytic(...)` / `CloudVolumetric(...)` 各自返回预乘 `(rgb, a)`，按 `fade`（解析）与 `1−fade`（体积）**同时加权相加**；过渡带 `fade = clamp((altitude − 0.55·farAlt)/(0.80·farAlt), 0, 1)`（Tulth 高空带约 35–86 km），地图视图 `fade = 1`、大气内 `fade = 0`。`Mode` 字段仅提示，不参与分支。
2. **地图视图星球边缘的竖条纹**：解析支天气纹理 lod 只按 `tHit·pixelAngle` 算，未计球面边缘前缩——边缘处一个像素跨越多条经线，纹理欠 mip 出条纹。改为 `log2(max(tHit·pixelAngle,1) / (weatherTexel·max(graze, 0.05)))`（`graze = |dot(hitNormal, viewDirBody)|`），alpha 柔边 `smoothstep(0.03, 0.30, graze)`。
3. **云厚重偏灰/像棉团**：环境光由 `ambient.rgb·(0.08+0.50·daylight)`（偏蓝灰）改为 `CloudAmbientTint = mix(ambient.rgb, white, 0.45)`（近中性白）乘 `(0.08 + 1.05·daylight)`（夜面仍压到 0.08 留暗轮廓）；多散射加宽（`0.55·beer + 0.38·e^-0.5τ + 0.26·e^-0.22τ`，×MultiScatter×1.25）；powder 柔化 `mix(1, 1−e^-2ρ, 0.65)`；自遮蔽 `ao = mix(0.72,1,smoothstep(0,0.75,h))·(1−0.10·density)`；密度层 `raw` 做 smoothstep 柔边、`CloudHeightProfile` 基数 0.12→0.18、顶 0.82→0.78、侵蚀 `mix(0.45,1.0,h)`；HG 各向同性底 0.40→0.46。
4. **步长展布回归**：`CLOUD_STEP_SPREAD` 3.0→2.0（保留整段覆盖，地平线末步由 ~6 km 降到 ~4 km，减轻横向条带）；曾试过 48 km 远距淡出上限，实测把地平线以上 ~8° 的云整片清掉、又出现"远处没云"，已撤销（不做距离硬上限）。剩余已知：4× 放大看地平线云仍有轻微横向条带。
5. 冒烟 `cloud pass` 新增断言：必须含 `CloudAnalytic(`、`CloudVolumetric(`、`if (fade > 0.001)`、`if (fade < 0.999)`、`1.0 - fade`、`weatherTexel * max(graze, 0.05)`；仍禁止 `farFade`/`sceneDist < occluderRadius`/`CLOUD_MAX_MARCH`/`CLOUD_BASE_STEP`。
6. 复测（RTX 2060 SUPER @1280×720，`--frames 60`）：地面默认 12.3 fps（high）/ 17.0（low）、地面仰视 14.0（high）、60 km 交叉溶解带 21.5 fps（high）、5500 km 审视 48.8 fps（high）。截图：`clouds-orbit-45km/60km/75km.png`（过渡带连续）、`clouds-ground.png`、`clouds-ground-yaw0.png`、`clouds-noon-up.png`、`clouds-noon-up-low.png`、`clouds-mapzoom.png`（地图视图边缘）、`clouds-inspect.png`/`clouds-inspect-t600.png`、`clouds-orbit-200.png`。

**修复记录 3（同日，用户第三轮目检：云太小一团 + 地图视角崩坏）**

1. **云"每个都是小小一团"**：根因在 `CloudNoiseVolume` 的形状场——旧版 4 周期 Worley-dominated `worley·0.55 + perlin·0.45` 在每个 Worley 点形成尖峰（`1 − d/0.72` 是锥形尖顶，C1 折痕），不论覆盖多少都在同样的 8 km 格子上长同尺寸小棉球。改为**低频平滑值噪声 fBm**（周期 2 的 2 阶 fBm ×0.65 + 周期 3 的 1 阶 ×0.35；值噪声五次插值处处 C1 连续）+ Worley billow 改为 `1−t` 的 smoothstep 圆顶（G/B/A 通道仍用），并给**每一级 mip 的红通道做秩归一化 `EqualiseRedMips`**（均匀 0..1）：shader 的 `shape > 1−coverage` 阈值语义下 coverage 直接等于云面积占比，粗 mip 不再被盒滤波拉平（否则远距/地图阈值化会把整片云缩成稀疏点阵）。`CloudEffectiveCoverage = saturate(raw)²`：中覆盖气候带（着陆点 0.6–0.78）留出蓝天缝隙，接近 1 的列才铺成连片云盖。解析支顺带改成**软云盖**（`deckCoverage = coverage·mix(0.35,1.45,shape)`、`alpha = smoothstep(0.16,0.72,deckCoverage)·limb·fade`），不再用密度阈值（阈值化在 5500 km 下把云打碎成 16 km 小点）；shape 采样 `+1` 级 mip 偏置让边缘平滑。
2. **地图视角大气/海面缺失**：`Program` 以前只在 `if (flightView)` 里调 `SetSkyFromAltitude / SetSkyUp / SetEclipseOccluder`，地图视图（`SkyMode.None`）`AtmosphereParams.z = 0`、`SkyUp` 默认 +Y、本影球为 0 → 大气 pass 直接拷贝场景、海面天空反射/气透视和云气透视全无。现在两种视图都按"相机正在看的天体"（`inspectBody ?? (!flightView && !trackVessel ? focus : vessel.Body)`）喂这三项；`VulkanRenderer` 的 `AtmosphereParams.z` 直接传 `clamp(SkyDensityScale)`（不再按 `Sky == Atmosphere` 门控；VAB/无大气天体仍为 0）。`SkyAtmosphereScattering` 加 `altitude > radius * 64` 早退（float32 下几百倍行星半径外球壳求交精度崩溃，系统地图会出噪点；此时 90 km 大气壳 <0.1 px 不可见）。
3. **地图视角海面盘缘蓝/品红亮带**：上一轮调试遗留的 ocean 遮罩分支 `outColor = vec4(closerThanOcc, muchCloser, farGap, 1.0); return;` 把被遮挡的海面像素输出成 HDR 20 的纯色（蓝/品红/青），恢复为 `discard;`（与 HEAD 一致）。海面本身在有大气参数后恢复蓝色反射与远景气透视。
4. **地图视角残留竖条纹**：上一轮只除了 `graze`；这次发现 `pixelAngle` 用的是全分辨率像素角（云 pass 半分辨率渲染，footprint 少算 2×）、且没有算等距圆柱的 `cos(lat)` 经度压缩、也没给各向异性采样加保守偏置。新增 `CloudWeatherLod(t, graze, cosLat, pixelAngle, weatherTexel)`（含 `max(graze,0.05)`、`max(cosLat,0.25)`、`+1.0` 偏置、上限 10），`pixelAngle = 4·tanHalfFov·postParams.z/(1+tan²)`（半分辨率），体积步进的 entry gate 和每步采样、解析支都改用它；`limb = smoothstep(0.03,0.30,graze)` 保留。
5. 冒烟更新：`cloud pass` 新增必须含 `CloudWeatherLod(`/`CloudEffectiveCoverage(`/`max(cosLat, 0.25)`/`4.0 * tanHalfFov * frame.postParams.z`；`CloudNoiseVolume` 新增各级 mip（≥64 体素）R 通道均值 0.42–0.58、方差 ≥0.04 的均匀性断言与 `EqualiseRedMips` 存在；ocean pass 禁止 `closerThanOcc/muchCloser/farGap`；atmosphere 锁 `altitude > radius * 64.0`。本机复测：三项检查 ok（同次运行唯一失败仍是既有 USSA76 12000 m；glTF 检查因环境 Temp 目录无权限中止，与改动无关）。目检截图：`map-after-6/7.png`（地图审视：大气晕、海面、云系完整无竖条）、`map-after-topdown7.png`、`map-after-42c.png`、`map-after-120c.png`、`map-after-system.png`、`map-after-low.png`、`map-after-tunar.png`（无云无大气）、`clouds-dawn-after7.png`、`clouds-noon-yaw-after7.png`（大云盖+零散小云）、`flight-after-alt12/60/200.png`。

**修复记录 4（同日，用户第四轮目检：云要少一点/轻飘飘、俯视像羊毛、地图云边缘点阵横线）**

1. **云少一点 + 轻薄半透明**：`CloudEffectiveCoverage = raw^2.5`（`c*c*sqrt(c)`，比 c² 更稀，只让较强天气系统成云）；`CloudProfile.Density` 0.0035 → 0.0020 /m（厚核仍不透明，薄边更透）；`CloudHeightProfile` 顶部渐隐带改成 `smoothstep(1.0, 0.66, h)`（从上方看云顶渐隐成薄絮而不是一刀切的墙）；解析支 alpha 改 `min(smoothstep(0.18, 0.88, deckCoverage) * limb * weight, 0.92)`（更宽的半透明过渡 + 0.92 上限）。
2. **俯视云顶像羊毛/棉花团**：根因是 `CloudSampleDensity` 的细节侵蚀对整片云均匀生效——从上方看云顶表面被 3.2 km 周期的细节噪声打成均匀小凸包。改为按 `base` 保护厚核：`erosionDepth = Erosion·mix(0.45,1,h)·(1 − 0.68·base)`，厚核基本保持整块、只有薄边被雕成絮状；配合更低的密度与顶部渐隐，俯视云顶变平滑轻柔（`alt15/alt25` 截图复测）。
3. **地图/远距云边缘的点阵与横线**：根因是解析支采样 `cloudShapeNoise` 3D 纹理——轨道足迹（半分辨率像素 ~6–16 km）下 32 km tile 的 mip 只剩 4–8 个体素，近 Nyquist 采样（含三线性 mip 过渡）产生规则菱形点阵/横条，在半透明边缘最明显。解析支改为 **shader 内解析值噪声 `CloudDeckNoise`**（4 个球面低频 octave，单元 = R/9、R/21、R/46、R/98 米，按 `cell/footprint` 平滑淡出即将混叠的倍频；无纹理、无 mip 晶格；用 evolution 相位的周期三角偏移做形状演化）→ `shape` 再进 `deckCoverage = coverage·mix(0.42,1.45,shape)` 与宽 smoothstep；冒烟锁 `CloudAnalytic` 体内必须有 `CloudDeckNoise(` 且不得出现 `cloudShapeNoise`、保留 0.92 上限表达式。
4. 冒烟 `cloud pass` 通过（新增上述三条断言；同次运行唯一失败仍是既有 USSA76 12000 m，glTF 检查因环境 Temp 权限中止）。目检截图：`artifacts/screenshots/u4-map.png`（地图审视：云更少、边缘柔滑无点阵）、`u4-map-low.png`、`u4-map120.png`、`u4-topdown.png`、`u4-alt15.png` / `u4-alt25.png`（俯视云顶无羊毛粒）、`u4-alt200.png`、`u4-dawn.png`、`u4-noon.png`、`u4-noon-yaw.png`（地面仰视大云盖轻薄透蓝）。`AGENTS.md` §3.12 与 `docs/decision-log.md` §58 已同步。

**修复记录 5（同日，用户第五轮目检：地图/大气俯视竖条纵列、云边缘一团一团）**

1. **竖条 / 栅格 / 横线的真正根因：解析支前景遮挡的刀锋比较**。`CloudAnalytic` 用 `sceneDist < occluderLimit − max(4, R·0.0015)` 判前景，其中 `occluderLimit` 是**解析遮挡球（inflated body sphere，R×1.002 = R+5828 m）的求交距离** `tOcc = bRay − sqrt(bRay² − cOcc)`。两个问题叠加：① `sceneDist` 由 `frame.invViewProj`（CPU 上 float32 求逆，条件数 far/near≈1e7）重建，行星距离下每像素带 km 级噪声；② 渲染球面（R+5828）高于云层中面（R+3850），掠射时近缘 `tOcc` 比 `tHit` 小、且 `bRay²−cOcc` 在盘缘附近灾难性抵消。于是这个布尔判定在**云量半透明区域逐体素翻转**，把 alpha 切成 1 体素宽的竖条 / 横杠（1080p 窗口必现；720p 只是恰好落在阈值一侧看不出来——用户"从上方往下看一条条竖条、有规律纵列"、"地图远处云变竖条"、以及地面仰视没问题（地面走纯体积支）全都来自这同一个 bug）。修复：**解析支不再解遮挡球**，改为带巨大相对余量的距离比较 `sceneDist < tHit − max(2000, tHit·0.02)`（行星像素永远差不到 2%，真前景（离机 ~60 m 的飞船 / 近地地形）必然触发）；体积支 entry / exit 同样加相对余量（`tEntry − max(2000, tEntry·0.02)`、`tExit − max(2000, tExit·0.02)` 才钳 `tEnd`），否则行星表面 km 级噪声会随机切掉云柱一段。冒烟改为锁这三条相对余量表达式并禁止 `occluderLimit` / `tOcc`。
2. **竖条/纵列的另一半：32 km 形状噪声 tile 的格子波**。原形状场是 base period 2（2 格）+ period 3（1 格）的值噪声：几乎等于 cos 之和，在 32 km tile 上就是规则格子波，重复平铺后从高空俯视就是成行成列的相同云团（"像波浪一样有规律的纵列排列"、"像羊毛/棉花团"）。重做 `CloudNoiseVolume.GenerateShape`：先对采样坐标加一层**周期性域扭曲**（period-2 值噪声偏移 ×0.15/0.10），再用 base period 3（3 octave：10.7/5.3/2.7 km）+ period 5（2 octave：6.4/3.2 km）的 fBm，大小结构混合、没有单一轴向波列；shader 侧 `CLOUD_ANTI_TILE` 第二层采样改为正交轮换 + 0.61× 缩放（~52 km 周期）的旋转采样并**恒混 42%**（再围绕 0.5 ×1.4 恢复分布方差），两套不可通约的格子互相拍频，彻底消掉 32 km 平铺的行列感。
3. **云边缘"一团一团" → 鹅绒/羽化**。体积支细节侵蚀从"硬减阈值"（`base − (1−detail)·erosionDepth`，在边缘切出一圈扇贝状棉花凸包）改为**乘法软絮**：`base · (1 − wisp·(1−detail))`，`wisp = Erosion·mix(0.35,1,h)·(1−0.70·base)`，边缘密度平滑变薄成半透明羽绒而不是被切出团块；`lodDetail` 取 `footprint×1.6`（细节体素 100 m→更粗一档 mip），45 km 俯视不再出现 ~400 m 的碎粒/麻点。
4. 冒烟 `cloud pass` 通过（新增相对余量 / `wisp * (1.0 - detail)` / `mix(shape, shapeAlt, 0.42)` 断言；既有 USSA76 12000 m 失败与 glTF Temp 权限中止照旧）。目检截图（1920×1080，即用户窗口尺寸）：`clouds-map-fixed3.png`（地图审视：云少而柔、边缘无竖条）、`clouds-map-far-fixed3.png`（12 Mm 地图：此前必现的竖条栅格完全消失）、`clouds-topdown-fixed3.png`（45 km 俯视：大片柔软云盖、无格子/无麻点）、`clouds-ground-fixed3.png` / `clouds-dawn-fixed3.png`（地面仰视轻薄透蓝）；`--quality low` 1080p 地图 (`v6-map12m-low.png`) 同样干净。`AGENTS.md` §3.12 与 `docs/decision-log.md` §59 已同步。

**修复记录 6（同日，用户第六轮目检：地图远距海面部分缺失、云边缘絮状/丝状感弱）**

1. **远距地图海面缺失（靠近就出现）**：根因与第五轮云竖条同源——海面 shader 的前景遮挡在 `useMask`（远距/地图）分支里解算膨胀底球（R×1.002）的命中距离 `tOcc` 并紧公差 `sceneDist < tOcc − 4.4 km`。`OceanSceneDistance` 走 float32 `invViewProj`，`invViewProj` 的平移量就是相机位置（地图 30 Mm 时 ~3×10⁷），重建误差在行星距离下达 km 级且随画面/距离变化；底球又合法地先于海面球被击中，于是 30 Mm 时整片开阔洋面被 `discard`（只剩中间内海），镜头靠近后误差减小、海面又出现。修复：删掉 `tOcc/discOcc` 那套解算，`useMask` 时改用宽相对余量对海面命中距离比较 `sceneDist < tHit − max(2000, tHit·0.02)`（行星永远不遮自己的海，离相机几十米的飞船仍遮挡）；近距飞行分支保持 `max(1.5, tHit·0.003)`（相机在渲染原点附近，重建误差只有米级）。冒烟锁该表达式并禁 `tOccDs`/`discOcc`。
2. **云边缘絮状/丝状感弱**：原乘法侵蚀只把密度整体乘 0.8–1.0（积分后肉眼几乎不可见），且旧加法只作用于很窄的 rim 权重。改为**先加纤维噪声再阈值化**：`CloudSampleDensity` 在算 `raw` 之前把 `fibre`（细节体素一张 fetch：G 通道高倍频 billow 的脊线 `1−|2g−1|`、R 通道脊线、B 通道绒毛 fBm；查找坐标沿本地水平轴拉伸 0.66 → 纤维拉长约 3×）加到 shape 上：`shape += fibre·0.55·coverH`。这样覆盖度阈值轮廓本身就变成絮状/丝状（只在 raw∈(0,1) 过渡带生效，实心核不动），再保留软裙 `softSkirt` 让边缘更透。解析远距支加 `CloudDeckFringe`（两档各向异性拉伸值噪声 R/80、R/170，按 `cell/footprint` 淡出）在 `4·a·(1−a)` 半透明带扰动 `feathered` alpha（±1.15），地图远距云边同样呈羽绒状撕边。
3. 冒烟通过（cloud pass 改锁 `CloudDeckFringe(`/`softSkirt`/`strandHigh`/`strandAxis`、`float alpha = min(feathered * limb * weight, 0.92)`；ocean pass 改锁相对余量表达式并禁 `tOccDs`/`discOcc`；既有 USSA76 / Temp 权限中止照旧）。目检截图（1920×1080）：`clouds-map-fixed4.png`（5.5 Mm 地图：云边絮状）、`clouds-map-far-fixed4.png`（30 Mm 地图：开阔洋面全部渲染、云边丝状）、`v8-map30m-nocloud.png`（30 Mm 去云对照：全部海洋都在）、`clouds-topdown-fixed4.png`（45 km 俯视：云边撕裂羽绒状）、`clouds-ground-fixed4.png` / `clouds-dawn-fix3.png`（地面仰视云边絮状）。`AGENTS.md` §3.12 与 `docs/decision-log.md` §60 同步。

**修复记录 7（同日，用户第七轮目检：地面斜着看远处云缘有横向台阶/横线、云太亮像自发光）**

1. **斜视云缘的横向横线**：第六轮给体积云加的纤维噪声把查找坐标沿本地水平轴拉伸 0.66（`uvwStretch = uvwDetail − strandAxis·0.66·dot(...)`，特征沿水平拉长约 3×）→ 云阈值轮廓被拉成一排排水平台阶/横条，从上往下看不明显，但从地面斜着往远处看云层边缘就是"一条一条的横线"。修复：纤维采样改**各向同性**——第二层查表用 `uvwFibre = uvwDetail·0.83 + (0.41, 0.27, 0.63)`（独立偏移 + 0.83× 缩放，不再拉伸），阈值扰动幅度 0.55→0.50；絮状/丝状来自脊线本身而不再依赖拉伸方向，冒烟把 `strandAxis` 列入禁止 token。
2. **云太亮、像在发光**：相位函数归一在 ~1（不是 1/4π）而太阳辐射 3.0，`sunLight = sunRadiance·phase·((beer·powder)+multi·1.25)` 出来峰值 3–7，云顶全部削白并带 bloom 光晕；环境项 `0.08+1.05·daylight` 单靠天光就 ~0.85，暗面也近白。修复：加 `CLOUD_LIGHT_SCALE = 0.34` 统一缩放直接光/多次散射（解析支与体积支），环境项降为 `0.06 + 0.36·daylight`（云顶场景亮度 ~1.0–1.2，受光/背光面有可读明暗，暗面 ~0.35 冷灰）；冒烟锁 `CLOUD_LIGHT_SCALE`。
3. 冒烟通过（cloud pass 锁 `uvwFibre`/`CLOUD_LIGHT_SCALE` 并禁 `strandAxis`；ocean/atmosphere 照旧；既有 USSA76 / Temp 权限中止照旧）。目检截图（1920×1080）：`clouds-ground-fixed5.png`（正午仰视：云不再发白发光、灰白有体积明暗）、`clouds-diag-fixed5.png`（正午斜视远处云缘：无横向台阶）、`clouds-dawn-fixed5.png`（黎明地平线云堤自然）、`clouds-topdown-fixed5.png`（45 km 俯视：亮度正常、边缘絮状保留）。`AGENTS.md` §3.12 与 `docs/decision-log.md` §61 同步。

**修复记录 8（同日，用户第八轮目检：`play-seaside.cmd` / `play-reentry.cmd` 启动时云不对、`play` 正常）**

复现（1920×1080，`--shot-frame 60`）：`--seaside` 画面顶部地平线远处的白色云堤布满**一条条横向扫描线**（3× 裁图可见整片远云带成行条纹 + 地平线上细白横虚线）；`--reentry --distance 24 --yaw 1.9 --pitch 0.2`（75 km）从轨道俯视的云**糊成大片灰白无细节**，和 `play` 地面/45 km 的清晰絮状云完全不同。两个脚本本身没毛病——只是这两个模式的机位/高度把两处一直存在的渲染问题暴露出来：

1. **掠射横向扫描线（seaside）**：体积步进只在起始点加 `t = tEntry + jitter·stepScale·(stepRatio−1)`（偏移量 < 首步，掠射时首步仅几百米），而指数展布的尾部步长在地平线视线有 ~4 km，且每行相对位置完全相同 → 近水平穿过云壳时每行在同样的相对深度上欠采样，输出成相干横纹。修复：**每一步**都在自身步长内按该像素的 interleaved-gradient jitter 随机取样 `ts = t + dt·jitter`（`pRender`/高度 `num`/天气 lod/footprint 用 `ts`；`dt` 积分与 `t += dt` 推进不变），大末步被逐像素去相关成细颗粒，半分辨率上采样平均掉；`v14-seaside-top.png` 中扫描线变为均匀细颗粒，1× 下云堤正常（地平线正线仍留极细白色水平虚线，可接受）。
2. **76 km 再入起点云糊成灰白（reentry）**：`RenderExtract.AddCloudVolume` 的交叉溶解带 `fade = clamp((altitude − 0.55·farAlt)/(0.80·farAlt),0,1)` 旧取 `farAlt = max(50 km, 12·thickness)` = 63.6 km → 带 35–86 km，76 km 时 `fade ≈ 0.81`，解析支（`CloudDeckNoise`，单元 30–300 km 的球面低频值噪声）主导 → 近看是一团模糊灰白，细絮全无。修复：`farAlt = max(160 km, 30·thickness)`（low 16×）→ 带 ≈87–215 km（整条在 86 km 大气顶之上）：大气内（含 76 km 再入与 45 km 俯视）纯体积步进，轨道/地图才交给解析支。
3. 冒烟通过（cloud/ocean/atmosphere 三项 ok；既有 USSA76 / Temp 权限中止照旧）。目检截图：`clouds-seaside-fixed6.png`（`--seaside`）、`clouds-reentry-fixed6.png`（`--reentry --distance 24 --yaw 1.9 --pitch 0.2`：75 km 清晰絮状体积云）、`clouds-ground-fixed6.png`（正午仰视回归，未变）；另回归 `v14-alt45.png`、`v14-alt200.png`（200 km `fade≈0.88` 仍为解析轨道云盖）。`AGENTS.md` §3.12 与 `docs/decision-log.md` §62 同步。

**修复记录 9（同日，用户第九轮目检：从天上往下看云"下面亮上面暗"，像从下面打光）**

复现：默认着陆点（`sunAngle=2.9°` 即太阳近乎正顶）从 `--distance 30000 --pitch 1.45` 俯视云顶，与地面平视云底对比：两者云像素平均亮度都在 ~207（几乎一样亮、几乎无明暗，p10–p90 仅 ~10 级），俯视云顶是一整片平灰，地面仰视反而更白。根因三条叠加：

1. **太阳光步太短**：`lightStep = 0.15·thickness/4`（总长 0.15·5.3 km ≈ 800 m），云中下部样本向太阳走的 4 步仍全在云腹里，`tauSun` 只有 ~1.5，`beer≈0.2`（加上多散射）——云底/云腹没被上面的云身挡住，直射光仍然照亮底面。改为 `0.45·thickness`：厚核样本 `tauSun≈3.7`（`beer≈0.02`、多散射降到 ~0.19），云底明显变暗；云顶薄层一步就出云保持全亮。冒烟锁 `float lightStep = (0.45 * thickness) / float(CLOUD_LIGHT_STEPS);`。
2. **powder 压暗云顶**：`powder = mix(1, 1−e^-2ρ, 0.65)`，云顶渐隐带密度低（ρ≈0.1–0.4）→ powder 只有 0.4–0.6，正被太阳照到的云冠被当成致密核压暗；改权重 0.20（只给致密核一点颗粒感，不再压薄云顶）。冒烟锁 `float powder = mix(1.0, 1.0 - exp(-2.0 * density), 0.20);`。
3. **环境光自遮蔽太平**：`ao = mix(0.72, 1.0, smoothstep(0, 0.75, h))`，云底单靠天光就有 0.72×的环境亮度 → 约 0.3 线性值，经曝光/ACES 后仍接近浅灰；改为 `mix(0.42, 1.0, smoothstep(0, 0.70, h))`，云底只拿 42% 天光，云顶 100%，底面读成冷灰阴影而不是白。冒烟锁 `float ao = mix(0.42, 1.0, smoothstep(0.0, 0.70, h)) * (1.0 - (0.10 * density));`。

验证（1920×1080，Release 构建 0 错误，冒烟 `cloud pass` 通过）：俯视云顶（`--distance 30000 --pitch 1.45`）云块变成明亮白顶 + 蓝灰凹处阴影（`_fix-above.png` / `_fix-crop-above.png`，旧版 `_diag-above-ground.png` 平灰）；地面仰视云底明显压暗、云顶/云缘白亮（`_fix-ground.png`：云带 p10 153 / p50 183 / p90 217，旧版 p10 175 / p50 208 / p90 214 几乎平白）；`--seaside`（`_fix-seaside.png`）与 `--reentry --distance 24 --yaw 1.9 --pitch 0.2`（`_fix-reentry.png`，75 km 俯视云顶白亮、背光侧与底部蓝灰）恢复上亮下暗。`AGENTS.md` §3.12 与 `docs/decision-log.md` §64 同步。

**修复记录 10（同日，用户第十轮目检：远处的云层总是比近处的亮）**

复现与定位：太阳近乎正顶时从 30 km 俯视（`--distance 30000 --pitch 1.45`），远（画面上方）近（画面下方）云块平均亮度 208 vs 199–204，远处云块明显更白更不透明；近处云观感不变。检查 `CloudSampleDensity` 的纤维项：

- `strandHigh = 1−|2·fibres.g−1|` 在 g=0.5 处折叠，box 滤波生成的粗 mip 会把均值往上抬（实测 detail 体素脊线均值 L0 0.610 / L1 0.671 / L2 0.719 / L3 0.716 / L4 0.714）；`strandLow` 的 R 通道每级被 `EqualiseRedMips` 等化成均匀 0..1（均值恒 0.5），B 通道 wispy 均值各级 ~0.49 稳定，只有 G 漂移。固定基线 0.68 时整个 `fibre` 均值从 L0 的 −0.168 升到 L2 的 −0.068，远处云 `shape += fibre·0.50·coverH` 凭空多 ~+0.05·coverH → `raw`/density/opacity 升高，远云更密更白（lodDetail = log2(footprint·1.6/detailTexel)，越远越大）。
- 修复：基线随 lod 抬高 `float strandBaseline = clamp(0.68 + (0.0675 * lodDetail) - (0.0065 * lodDetail * lodDetail), 0.68, 0.79);`（拟合 0.68 → 0.741 → 0.789 使 fibre 各级均值绑定在 L0 的值），`fibre = ((strandHigh − strandBaseline)·0.95) + ((strandLow − 0.68)·0.55) + ((detail.b − 0.5)·0.90)`。近处 `lodDetail≈0` 观感不变；远处补回多出来的 0.05 密度。冒烟锁 `strandBaseline` 与多项式。

验证：Release 构建 0 错误，冒烟 `cloud pass` 通过。30 km 俯视远/近云平均亮度梯度从 208→199（9 级）压平到 204→201–203（≈1–3 级），`clouds-distancefix-above.png` 远近白度一致；近距地面仰视（`clouds-distancefix-ground.png`）与修复前逐行统计一致（未动近处观感）；75 km 再入（`clouds-distancefix-reentry.png`）除贴地平线处的空气透视亮晕（物理预期）外无额外增亮。`AGENTS.md` §3.12（坑㉒）与 `docs/decision-log.md` §65 同步。

**修复记录 11（同日，用户第十一轮：地平线附近的云层明显比近处亮，没有随距离渐变）**

第十轮的 detail 体素脊线 mip 偏置只影响俯视远云的密度，并不能解释地平线云堤发亮（用户反馈"还是一样"）。逐项隔离（临时改 shader 截图对比后已还原）：

- 去掉 `airIn` 项（只留 `scattered*airT`）：地平线云变暗褐剪影（`airT` 在长气柱上把蓝光滤掉、且透射率→0），说明全量 `airIn` 确实把远云推向亮色地平线天空；但把 `airIn` 乘 0.35 或做「上限 0.45 的有界气透视 + 标量透射率」后，地面地平线的云底仍然发白——因为 `scattered` 本身在掠射时就是亮的。
- 只输出 `scattered`（不经 `airT/airIn`）的实验同样看到地平线一整圈白带（`_exp7-ground.png` / `_exp7-reentry.png`）：**根因是掠射射线的采样**。看向地平线的视线以近切线入射角进入云层壳底，在壳内路径长达数百公里；指数步进在长路径上首步就是公里级，一旦那个大 `dt` 的抖动采样点落在被太阳直射的云顶薄层，`sigma*dt >> 1` 一步把 transmittance 打到 0，整条路径颜色=单个云顶亮点的颜色（再加上近地平线气透视 `airIn` 也在该角度饱和）→ 地平线云堤成了一条均匀亮白带，而近处云是从云底向上穿过（先遇到被自阴影压暗的云腹），所以近暗远亮、且只有贴地平线那一圈。解析远距支已有 `limb = smoothstep(0.03, 0.30, graze)` 在边缘淡出，体积支没有对应项。
- 修复：体积支返回处乘掠射淡出（与解析支 `limb` 同语义）：`qEntry = CloudToBody((viewDir * tEntry) - q0, bodyRot); grazeEntry = abs(dot(normalize(qEntry), viewDirBody)); float limbFade = smoothstep(0.02, 0.14, grazeEntry); return vec4((((scattered * airT) * weight) + (airIn * alpha)), alpha) * limbFade;`（premult 颜色与 alpha 同乘，云层覆盖率随入射角平滑淡出；垂直/俯视近云 `limbFade=1` 不变）。冒烟新增锁 `grazeEntry` / `limbFade = smoothstep(0.02, 0.14, grazeEntry)` / `alpha) * limbFade;`。

验证：Release 构建 0 错误，冒烟 `cloud pass` 通过。默认地面视角地平线附近云带（y=300–340）p90 从 209–214 降到 180–191（接近无云天空的 181），与上方近云亮度明显分开，不再有亮白平带；`clouds-horizonfix-seaside.png` 地平线云堤变为柔和渐隐；`clouds-horizonfix-above.png` 俯视近云不变；75 km 再入与原图一致（那里地平线亮带主要是大气/行星本体的临边辉光，`--no-clouds` 对照确认云只多 ~5–10 级）。`AGENTS.md` §3.12（坑㉓）与 `docs/decision-log.md` §66 同步。

**修复记录 12（同日，用户第十二轮：云分布像偏好长在网格线上）**

复现：`--orbit --alt 60` 俯视（`_grid-alt60.png`）云块偏方块/块状、略呈行列排布；地图视图的解析远距云盖不经过 3D 形状噪声，看不到此现象（`_grid-map.png`）。

根因：① `CloudNoiseVolume.GenerateShape` 的主场用值噪声 fBm（`PeriodicValue`：只在立方格点角赋值、角点梯度为 0），阈值化后云块沿格点方向拉成圆角方块；② 3D 噪声体直接在体固连 x/y/z 采样，立方格点平面与行星坐标面平行，俯视读到的是规则网格行列；③ `CLOUD_ANTI_TILE` 第二层 `vec3(-uvw.z, uvw.x, -uvw.y)` 只是带符号轴置换，两套查找仍共享同一组轴向格点平面，互相加强网格感；detail 查找同样没有旋转。

修法：
- 生成端（`CloudNoiseVolume.cs`）：新增周期梯度噪声 `PeriodicGradient` / `Grad3`（12 方向 improved Perlin 梯度，坐标按周期取模，严格 tile 周期），`FbmPeriodic` 改成 `0.5+0.5·clamp(PeriodicGradient·1.15,−1,1)`，并给每一级 octave 加不同的幺模整数剪切矩阵（`switch(o&3)`：剪切后格点仍是整数格点，周期性不变，八度的格点平面不再共面）；`GenerateShape` 在原有周期 2 值噪声域扭曲（±0.18/0.14/0.18）外再叠一层周期 3 梯度噪声二次扭曲（±0.075），并混入 period 4 两 octave 的 `WorleyBillow`（权重 0.16）保圆润；最终 `baseField = broad·0.46 + lumps·0.38 + billows·0.16`，`broad = FbmPeriodic(wx,wy,wz, 4, 3, 0.5, 11)`（8/4/2 km）、`lumps = FbmPeriodic(wx+0.23, wy+0.61, wz+0.47, 7, 2, 0.5, 23)`（4.6/2.3 km）。R 通道的 mip rank 归一化（`EqualiseRedMips`）不变，覆盖面积语义不变。
- 采样端（`ShaderSources.Clouds.cs`）：新增三个固定非轴对齐正交旋转矩阵 `CLOUD_NOISE_ROT` / `CLOUD_NOISE_ROT_ALT` / `CLOUD_NOISE_ROT_DETAIL`；`CloudSampleDensity` 的 `uvwRaw → CLOUD_NOISE_ROT * uvwRaw`、反平铺第二层 `CLOUD_NOISE_ROT_ALT * (uvwRaw * 0.61)`、detail `uvwDetailRaw → CLOUD_NOISE_ROT_DETAIL * uvwDetailRaw`；体积支太阳光步进 `uvwLightRaw → CLOUD_NOISE_ROT * uvwLightRaw`（必须与主采样同一旋转，否则阴影/密度错位）。删掉旧轴置换表达式。冒烟新增锁四个旋转乘法、禁 `vec3(-uvw.z, uvw.x, -uvw.y)`、锁 `CloudNoiseVolume.PeriodicGradient` 存在。

验证：Release 构建 0 错误，冒烟 `cloud pass` 通过。60 km 俯视（`clouds-noisefix-alt60.png`）与 30 km 正顶俯视（`clouds-noisefix-above.png`）云块为不规则羽状/团絮状、大小不一，无方块与行列；默认地面视角（`clouds-noisefix-ground.png`）云形自然、有蓝天缝隙；地图视图（`clouds-noisefix-map.png`，解析支）不变。`AGENTS.md` §3.12（坑⑭、坑㉔）与 `docs/decision-log.md` §67 同步。

**修复记录 13（同日，用户第十三轮："是不是一次性渲染了全球范围的云？能否按摄像机视角做遮挡剔除"）**

澄清：云不是全球一次性渲染。`RecordCloudPass` 是半分辨率全屏 pass，对**摄像机视锥内的每个屏幕像素**发一条视线做球壳求交与步进（体积步进 56 步 / Low 24 步），只渲染视线命中的云；不生成、也不遍历全球云几何。全球等距圆柱天气图只是启动生成并落盘缓存的**数据纹理**（coverage/type/topBias），不是每帧渲染。行星背面/地平线以下/被地形与飞船挡住的云本来就靠每像素几何与不透明深度遮挡（`sceneDist` 与 `tEntry/tHit` 比较）。

本轮补上两层显式的按摄像机视角剔除：
- CPU（`VulkanRenderer.Clouds.cs`）：`CloudVolumeInView(camera, aspect, volume)` 对每个云卷做**视锥剔除**——云壳外接球（球心 = `CenterDir·(R + cameraAltitude)`，半径 `R + topAltitude` 外扩 1%）在相机位于球外时对相机近平面/远平面/左右/上下四个视锥侧面做球-平面测试，完全在视锥外（如背对行星看深空、或窄视角看向天顶无云区域）则整卷跳过；若全部卷被剔除则连半分辨率的云 march + composite pass 一起跳过（不会留下上一帧的 `_cloudImage`——composite 也一并跳过）。相机在球内（大气内/云层中）不剔除，交给逐像素判。
- Shader（`ShaderSources.Clouds.cs`）：`a0 >= top`（相机在云顶之上、云壳是有限球壳）时，先用外球二次方程 `discCull = bRay² − cOuterCull`、`bRay + sqrt(discCull) <= 0` 在读取场景深度、天气图、3D 噪声之前直接丢弃未命中云壳的射线（空天/背向天空）；命中射线继续走原有 `sceneDist` 不透明深度遮挡（地形/飞船/行星背面）。

验证：Release 全量构建 0 错误，冒烟 `cloud pass` 通过（新增锁 `(bRay + sqrt(discCull)) <= 0.0`）。地面/60 km 俯视/30 km 正顶/地图四视角重渲染与修复前逐像素 diff 一致（alt60 的 2.98% >16 差异来自按墙钟演化的云形相位，非剔除错误；mean abs diff 0.004–1.585）；`_cull-*.png` 已清理。`AGENTS.md` §3.12 与 `docs/decision-log.md` §68 同步。
