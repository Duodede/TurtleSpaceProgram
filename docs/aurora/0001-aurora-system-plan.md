# 极光系统计划（Aurora）

状态：**草案（待评审）**，2027-01-01。本文件只是计划，未改任何代码。
关联文档：`AGENTS.md` §3.3（pass 顺序）、§3.5（坐标/浮点原点/体固连）、§3.8（天空/IBL/本影）、§3.11（海面）、§3.12（体积云）；
`docs/clouds/0001-volumetric-cloud-plan.md`（同构的全屏解析球壳 pass，写法与踩坑的主要模板）、`docs/decision-log.md`。

## 1. 目标与现状

**目标**：

- **Tulth 天上有可飞行的极光**：南、北半球各一圈极光卵（auroral oval），是发光帘幕而不是贴图/网格。
  - 地面夜晚仰望：横贯夜空的绿色光带 + 向上延伸的竖向光柱，低处绿、中段蓝紫、高处粉红/红；光带缓慢蜿蜒、
    光柱闪烁；偶发**磁暴**时整圈卵形带变亮、变宽、向赤道扩展、顶高抬升、出现第二/第三道弧。
  - 轨道/远距：夜面上一圈绕着地磁极的发光卵环（不是绕地理自转轴），临边能看到帘幕的立体高度；昼侧被阳光冲淡
    （完全淡出），晨昏线处自然过渡。
  - 遮挡关系正确：地面看极光在**云后**（厚云挡得住）；轨道看极光在**云前**（云在极光下方）；地形/山脊/近处飞船
    按场景深度遮挡；进入 Bloom/ACES 合成。
- **通用、按天体配置**：极光是 `CelestialBody` 上的一份可选配置 `AuroraProfile`（与 `Atmosphere` / `Clouds` 并列，
  默认 `AuroraProfile.None`）。无大气/未配天体（Tunar、Tolar）不提交任何极光体、GPU 零开销；以后给气态巨行星/其他行星
  只换 `AuroraProfile` 参数，不改渲染器、不改 `Scene` 结构。渲染器只认"球心方向 + 球壳高度 + 地磁基 + 外观/状态参数"，
  不认"行星"。
- **性能优先**：目标机仍是 GTX 1050 / Iris Xe 级 1080p 30 fps。极光 pass 的预算是**整帧 ≤ 1 ms（独显级）/ ≤ 2 ms（核显级）**，
  靠低分辨率步进 + 解析空域跳过 + 视锥剔除 + 日侧淡出 + High/Low 两档压住（数字是目标，P3 用日志帧时间验收）。
- **与现有管线一致**：不改 Core 的 `MeshVertex`/地形；不建网格/公告板；不跑 compute/3D 体积求解器；
  **不占 `MaxTextures` 纹理槽位**（全程序化噪声，0 张新贴图）；沿用全屏解析球 pass 的写法（与 `RecordCloudPass` 同构）
  和"一帧在飞/单 command buffer/单 fence"的帧循环。

**现状（要接的地方）**：

| 位置 | 现状 |
| --- | --- |
| `TSP.Core/World/CelestialBody.cs` | 只有 `Atmosphere`（`AtmosphereModel.EarthLike`/`Vacuum`）与 `Clouds`（`CloudProfile`）；没有极光概念 |
| `TSP.Core/World/TolarSystem.cs` | Tulth 有大气（USSA76，顶 90 km）、有云（`CloudProfile.TulthLike()`，1.2–6.5 km）、自转 1 天、无地轴倾角；Tunar/Tolar 无大气无云 |
| `TSP.Render` pass | 场景 → 大气散射 → 海面 → 体积云（半分辨率 march + 合成）→ 粒子/尾焰/等离子 → 线 → 透明 → SSR → Bloom → 合成 → SMAA → UI；没有极光 pass |
| `TSP.Render` 绑定 | 描述符绑定 0–22 已用（19 云卷 SSBO、20/21 云 3D 噪声、22 云半分辨率结果 `cloudMap`）；**23 起空闲** |
| `TSP.Render` 纹理 | `materialTextures[96]` 已用约 83/96（27 地形 + 54 零件 + 1 高度图 + 1 云天气图）；极光计划不占槽 |
| `TSP.Render` 缓冲 | 已有半分辨率 RGBA16F 云 march 目标 `_cloudImage/_cloudView`（随交换链 resize 重建）的现成模式 |
| `TSP.Viewer` | `Program` 每帧给 `RenderExtract` 喂天空/太阳/本影/海面/云（`AddCloudVolume` 用墙钟 `now` 算相位、`simTime` 算自转）；已有 `--no-clouds`、`--quality low`、`--orbit --alt <km>`、`--inspect`、`--distance/--pitch/--yaw/--time`、`--shot/--frame/--frames` 等目检开关 |
| `docs/` | 没有极光相关计划/ADR |

Tulth 常数：半径 `MeanRadius ≈ 2 914 222 m`（`6 371 000 × 0.45742`），海平面 = `MeanRadius`；大气 0–90 km（标高 8 km）；
云顶 6.5 km；自转周期 86 400 s；轨道倾角 0 → 无季节，极光卵只需固定在体固连地磁系里。

## 2. 参考：KSP 极光 mod 与同类实现

只借**思路、参数口径与工程取舍**，不复制代码/贴图/配置（各仓库许可证见下）。

| 来源 | 做法（读到的） | 我们借 | 不借 |
| --- | --- | --- | --- |
| **Realistic Volumetric Aurorae（RVA）** `HereComesTheBoom69/KSP-Realistic-Volumetric-Aurorae`，CC-BY-NC-SA 4.0；源码完整（Unity 着色器 `Unity/Assets/Shaders/Aurora_Shader.shader` + `Plugin/src/*.cs` 17 个文件） | **真正的体积光线步进极光**：在地球周围放一个球壳（`_AltBase`–`_AltTop`），每像素与壳求交后沿视线步进。场函数按球面纬度带组织：`latNorm = asin(p.y/r)/(π/2)`，每半球 3 条弧（主弧 `_LatCenter=0.65`≈58.5° 纬度 + 外/内两条弧），带中心偏移 + 折叠（`foldAt`：3D fbm 的 **值 + 梯度**，`ribbonDistance = |F|/|∇F|` 把"按纬度量宽度"换成"垂直帘幕量宽度"，折叠陡处不挤薄）；蜿蜒/增亮/宽度变化来自 CPU 烘焙的 **Meander LUT**（256×6 行 RGBAFloat：每半球每弧的 shift/flare/width/ribbonLat，按经度索引）；**竖向光柱**来自高频噪声（`rayPattern`：低频 base + 高频 upper，越往上越多、`_RayTaper` 收窄）再阈值化（`threshold + gain`）；**抗锯齿 fbmAA** 按像素足迹把小 octave 淡出成均值；高度包络（底边软、顶部渐隐）+ 低频噪声决定**帘幕顶高起伏**、少数尖峰（`_Spikiness`）；**颜色随高度**三段（绿 `_ColorLow` → 蓝紫 `_ColorMid` → 粉红 `_ColorHigh`，由 `GreenTop/BlueBottom/BlueTop/PinkBottom` 平滑过渡，`_CompressFactor` 压缩上部色带、`_HighAltBoost`）；**空域跳过**：离弧带太远的样本返回带符号距离（米）直接跳过；**日照淡出**（`1 − _DaylightFade·smoothstep(-0.2,0.05,dot(up,sun))`）；**云遮挡用 near/far 两个目标**：以云顶球为界，样本 t<云顶记为 near（云前）、否则 far（云后），分别合成；前景用场景深度和解析遮挡球；另有**风暴调度器**（Quiet→RampUp→Peak→RampDown，静默均值 2700 s、指数型随机、峰值 0.4–1.0，风暴抬 `Activity/AnimSpeed/AltTop`、平纬向赤道扩、逐级开启 arc2/arc3；`baseMatActivity 0.15/storm 0.25` 是最终调好的值）；**低分辨率渲染**（`renderScale 0.2452`，192 步上限，`stepLength 0.0042 · R`、`nearStepScale 0.05`、`stepGrowth 0.1`、蓝噪声/IGN 抖动 + 步长内滤波 `_StepFilter 1.5`）+ **时间累积/重投影**（8 组亚像素抖动序列、历史缓冲、权重 0.9、2σ 限幅、视差上限 3 texel）；按天体 cfg 预设（`altBaseFraction 0.0334 / altTopFraction 0.08` 等）；还有飞船受光 `AuroraVesselLight`、地图视图实例、日食/地形遮挡深度图 | **主蓝图**：球壳 + 光学薄发射步进；纬度带 + 折叠 + 蜿蜒 (meander) + 竖纹 (rays) + 高度包络/顶高起伏 + 高度色带；解析空域跳过；日照淡出；风暴调度（四阶段 + 每天体被模板 + 风暴改宽度/顶高/赤道扩/开弧）；低分辨率 march + 全屏合成；抗锯齿 fbmAA 与足迹；**近/远分离的云遮挡思想**（我们用更省事的"按相机高度决定合成位置"实现，见 §3.2）；"风暴只是把 0.15–0.3 的活动度、顶高、宽度往上拉"这套克制的参数手感 | 源码与 shader 文本（CC-BY-NC-SA，且是 Unity/CG 不是 GLSL）、meander LUT 的独立线程重烘焙（v1 用 shader 内程序化噪声，需要时再上 LUT）、192 步/0.245 分辨率的开销（我们预算更紧，48/24 步 + 0.5/0.4 分辨率起步）、蓝噪声贴图（用 IGN）、地图视图单独实例（我们是同一套渲染器/同一 pass）、遮挡球与遮挡网格深度图（我们有场景深度）、飞船受光（列 P4） |
| **SpacePotato's Volumetric Enhancements（SPVE）** `TheSpacePotato/SpacePotato-s-Volumetric-Enhancements`，CC BY-NC 4.0（仓库只有 README，实现闭源） | 给 Blackrack 体积云做的增强包：**体积极光可同时从地面和太空看见**；按天体给不同风格——Kerbin 常规极光、Eve 蓝色极光、Duna 很弱的极光、Laythe 极地极光 + 全局极光、Jool 极光、Tylo 很弱极光；附带动态天气/卷云/环 | 产品口径：极光按天体可配（强弱/颜色/范围），"地面 + 轨道都好看"作为验收目标；说明极光是体积云的"同层邻居"而非贴图装饰 | 闭源实现（看不到，也不抄） |
| **EVE Volumetrics Aurorae** `jthero3/EVEVolumetricsAurorae`，配置 CC BY-NC-SA、贴图 ARR | 纯 EVE 配置：每个天体一个 `OBJECT`，`_MainTex` 用 **CubeMap 极光贴图**、`_DetailTex` 细节、`_UVNoiseTex` 扰动，`altitude` 固定高度（各天体 10.5–130 km 量级）、`speed/detailSpeed` 漂移、`killBodyRotation=True`、`_Color` 调色，叠 `layer2D` 与 `layerRaymarchedVolumeV5` 空节点 | 按天体设**高度/颜色/漂移速度**的配置习惯；"极光是贴着高纬度的壳层" | 贴图壳方案：没有立体帘幕/竖向光柱/视差，依赖美术贴图；高度按天体半径比例手调（我们按物理高度 + 大气顶约束） |
| 老一代 EVE/AVP/RSSVE 极光（RSSVE changelog 的 Uranus/Neptune aurora、KSRSSVE 的 aurora detail texture） | 同一个 CubeMap + 2D 层的贴图壳家族 | 无（只确认这是"上一代做法"） | 贴图壳 |
| 现实物理口径（设计依据，非代码） | 极光高度约 **90–400 km**（绿线 O 557.7 nm 峰值 ~100–150 km；红线 O 630.0 nm 在更高 ~150–400 km；N₂⁺ 427.8 nm 蓝紫在底部）；形态是绕**地磁极**的卵形带（约 65–70° 磁纬），带内有沿磁力线排列的竖向光线与折叠帘幕；地磁暴时卵形带**向赤道扩展、变宽变亮**；昼侧发射被阳光淹没 | 高度分段、三段颜色、磁纬/磁倾角、卵形带 + 竖纹、风暴扩展、日侧淡出 | — |

结论：**"球壳内光线步进一个由纬度带/折叠/竖纹/高度包络组成的发射场 + 按高度上色 + 风暴调度 + 低分辨率缓冲合成"是 KSP 系最新实现（RVA）与 SPVE 的共同路线**；EVE 那套 CubeMap 壳是上一代，不做。我们照 RVA 的场函数骨架做 GLSL 重写（程序化噪声、无贴图、预算更紧），并用"合成位置随相机高度切换"替代它的双目标 near/far 切分，以适配 TSP 的 pass 链。

## 3. 总体方案

### 3.1 形态：全屏解析球壳 + 光学薄发射步进

- 每颗有极光的天体在 `Scene.AuroraVolumes` 里是**一条记录**：相机→球心单位向量 `CenterDir`、参考半径 `Radius`、
  相机高度 `Altitude`、球壳底/顶高度、**地磁基**（北/东/前三个渲染系单位向量）、卵形带参数、颜色、风暴/动画相位与画质无关的外观参数。
- 极光是**光学薄自发光**：没有消光/透射累积，只是沿视线把 `密度 × 颜色 × 步长` 加进 HDR（`L += color·density·dt`）。
  没有相函数、不做光照步进（极光自己发光，不靠太阳照亮）。夜侧可见、昼侧淡出（§5.4）。
- 一个**全屏 fragment pass**（与 `RecordCloudPass` 同构）：3 顶点全屏三角形、无顶点输入、无深度附件、读 `sceneDepth`（MSAA 两种写法），
  **先半分辨率 march 进 RGBA16F `_auroraImage`**（清屏、单采样、不混合），再用一个全屏**加法合成** pass（`ONE / ONE`，`LoadOp.Load`）
  叠到工作 HDR 上。march pass 里每像素做**视线 × 球壳（R+bottom .. R+top）解析求交**，在壳内按指数展布步进采样场函数；
  没打到壳、被前景挡住、或整条射线离卵形带太远（解析跳过）的像素直接 `return`。
- 不做网格/公告板（无 LOD、无排序，相机在壳内/壳外/贴地都是同一套求交）；不做 compute/3D 体积纹理（行星尺度体积每个壳层只需要
  球面 2D 场函数，程序化哈希噪声足够）。
- 极光不进地形/高度场/天气图；不占 `materialTextures` 槽位；不建磁盘资产。

### 3.2 Pass 位置与合成（关键：极光与云谁在前）

极光在 **100–320 km**（风暴 450 km），在云顶 6.5 km 与大气顶 90 km 之上。因此同一条视线上谁先谁后只取决于相机在哪：

| 相机位置 | 几何关系 | 极光合成位置（`Layer`） | 结果 |
| --- | --- | --- | --- |
| 地面/大气内（`Altitude < 云顶`） | 相机 → 云 → 极光 | `Layer = 0`：`RecordAtmospherePass` 之后、`RecordOceanPass` 之前（即云/海之前） | 极光先加进工作 HDR；之后海面 pass 与云 pass 用预乘 alpha 混合 `bg·(1−a) + c` 覆盖它 → **云按自身不透明度衰减极光**、海/地形盖住极光，物理正确 |
| 轨道/云顶以上（`Altitude ≥ 云顶`，或该天体没有云） | 相机 → 极光 → 云/地面 | `Layer = 1`：`RecordCloudPass` 之后、`RecordParticlePass` 之前 | 极光加法叠在已合成好的云/海/地表之上 → **轨道看极光在云前**，不被云遮 |

```
… RecordScenePass（不透明 + 天空）
→ RecordAtmospherePass（气透视/天空散射写 _hdrColorImage）
→ RecordOceanPass
→ RecordCloudPass（march → _cloudImage → 预乘合成到 _hdrColorImage）
→ RecordParticlePass（尾焰/等离子）
→ RecordLinePass → RecordTransparentPass → SSR → Bloom → Composite → SMAA → UI
```

改为：

```
… RecordScenePass
→ RecordAtmospherePass
→ if (存在 Layer==0 且可见的极光体) RecordAuroraPass(scene, layer: 0)   // 清 _auroraImage → march → 加法合成
→ RecordOceanPass
→ RecordCloudPass
→ if (存在 Layer==1 且可见的极光体) RecordAuroraPass(scene, layer: 1)
→ RecordParticlePass
→ RecordLinePass → Transparent → SSR → Bloom → Composite → SMAA → UI
```

- `Layer` 由**提取层**按天体算：`body.Clouds.Enabled && 相机高度 < body.Clouds.TopAltitude ? 0 : 1`（无云天体恒 1，顺序无关）。
- `RecordAuroraPass(scene, layer)` 内部：若该层没有可见极光体（或全部被视锥剔除）直接 `return`（零开销，不留旧缓冲内容）；
  否则对 `_auroraImage`（Undefined→ColorAttachmentOptimal；已用过一次时 ShaderReadOnly→ColorAttachmentOptimal）清屏，
  逐个 `PushConstants + Draw(3)` 步进该层每个极光体，屏障到 ShaderReadOnly，再在 `_hdrColorImage` 上 `LoadOp.Load` +
  全屏加法合成（写完的屏障与云合成同法：`ColorAttachmentOutput→ColorAttachmentOutput` read|write）。
- **为什么不做 RVA 的逐样本 near/far 双目标切分**：相机在云下时整段极光都在云后（云 alpha 统一衰减），相机在云上时整段都在云前；
  只有"相机在云层内部"（`Altitude` 落在云底–云顶之间）一个边界情形会被按 Layer 0 处理（极光在云后，可接受）。
  这样省掉第二张 march 目标和每样本 `t` 对云顶球的比较，还让云 pass 的预乘混合自动完成衰减。
- **已知限制（与现有世界树一致，记录在案不修）**：透明层（玻璃）折射采样 `_hdrResolve` 不含极光；SSR/平面反射/反射探针在极光 pass
  之前录制，不含极光；粒子/尾焰叠在极光之上（加性特效按现有约定在最后）；UI 在合成后自然覆盖。极光进入 Bloom 与 ACES。
- 不改 `DrawFrame` 的"一帧在飞 / 单 command buffer / 单 fence"结构。

### 3.3 深度遮挡与前景

- `sceneDepth`（binding 10）是 reversed-Z：0 = 远平面，值越大越近；MSAA 取 4 样本 `max`。从 NDC 重建到场景的距离沿用云 pass 的
  `CloudSceneDistance`（`invViewProj` 重建，**不要**用 `rawDepth > 1e-6` 判天空——轨道上行星 rawDepth ~1e-7）。
- **整像素前景丢弃用宽相对余量**：`if (sceneDist < tEntry − max(2000, tEntry·0.02)) discard;`（云第五/六轮教训：float32 逆矩阵重建
  在行星距离有 km 级噪声，紧公差会在轨道/地图上把整片效果切成竖条或直接消失）。步进终点 `tEnd = min(tExit, sceneDist)`，
  额外留 `tExit` 侧的相对余量（同云 pass 的体积支口径）避免浮点噪声随机截断。
- 这与极光几何天然契合：极光底 ≥ 100 km，所以地面看任何 10 km 内的山/船（`sceneDist ≪ tEntry`）直接判前景丢弃；轨道向下看
  行星表面 `sceneDist > tExit`（壳在球面之上）不受影响。

### 3.4 性能预算

- 只在有极光体且外壳球视锥可见时跑（CPU 视锥剔除，同 `CloudVolumeInView` 的球-视锥平面测试）；否则 march 与合成都不录。
- march 用低分辨率缓冲：High 0.5×（1080p → 960×540），Low 0.4×；**解析空域跳过**：每个样本先只算磁纬（两次点积 + asin），
  离卵形带远的样本不做任何噪声并直接按"到带边的距离"跳到可命中处（RVA 的 `fld.z` 跳步，省掉绝大部分空样本）；
  带内才做噪声。步数 High 48 / Low 24，指数展布沿壳弦覆盖全段，起点与**每步步长内**都用 IGN 抖动（云第八轮：只在起点抖动会有
  掠射扫描线）。早退：累计亮度饱和或到 `tEnd`。
- 预算估算（目标值，P3 实测）：1080p 半分辨率 ≈ 518k 像素，夜间仰视镜头约 35–55% 像素命中壳且 → 卵形带内样本平均 ~18 步
  （其余靠跳步），每带内样本 ~2–3 次 2D 值噪声 fbm（≈ 20–30 次哈希）。合计 ~ 1.5 亿次哈希/帧 ≈ GTX 1050 级 **0.5–1.2 ms**；
  Iris Xe 走 Low（0.4×、24 步、少一层 octave、日侧/无云下仍全屏）预计 **1–2 ms**。超标时按顺序用杠杆：
  ① 分辨率 0.5 → 0.4；② 少一层 octave / 关高频层；③ 步数 48 → 32；④ meander 改 CPU 烘焙 LUT（1 张 RGBA8/RGBA16F 小贴图或 SSBO）；
  ⑤ P4 时间累积（RVA 用 0.245 分辨率 + 历史累积，是最大杠杆）。
- 无极光天体（Tunar/Tolar）`AuroraVolumeCount == 0` → 零成本；`--no-aurora` 使整条链路等于改动前。

## 4. 数据层（TSP.Core）：AuroraProfile + AuroraActivity

### 4.1 AuroraProfile（通用、按天体）

```csharp
// src/TSP.Core/World/AuroraProfile.cs
public sealed class AuroraProfile
{
    public static readonly AuroraProfile None = new() { Enabled = false };

    public bool Enabled { get; init; } = true;
    public int Seed { get; init; } = 1;

    // 地磁坐标系：地磁北极相对自转轴 +Y 的倾角（°）与经度（°，体固连系绕 Y 的方位）
    public double MagneticTiltDeg { get; init; } = 9.5;
    public double MagneticLongitudeDeg { get; init; } = 72.0;

    // 卵形带（归一化纬度 = 纬度/90° ∈ [-1,1]；0.72 ≈ 65° 磁纬）
    public double OvalLatitude { get; init; } = 0.72;         // 主弧中心
    public double OvalHalfWidth { get; init; } = 0.035;       // 主弧半宽（° 纬度 / 90 → 3.15°）
    public double StormEquatorwardShift { get; init; } = 0.10; // 风暴时中心向赤道移动（最多 ~9°）
    public double StormWiden { get; init; } = 0.8;            // 风暴时半宽放大比例
    public double FoldStrength { get; init; } = 0.28;         // 帘幕折叠幅度（纬度单位）

    // 高度（相对参考球面 MeanRadius，m）
    public double BottomAltitude { get; init; } = 100_000.0;       // 底边，必须高于大气顶 90 km
    public double TopAltitude { get; init; } = 320_000.0;          // 平时顶
    public double StormTopAltitude { get; init; } = 450_000.0;     // 风暴顶

    // 颜色（线性 RGB，按高度：低=绿 O 557.7nm，中=蓝紫 N2+，高=粉红/红 O 630nm）
    public Float3 ColorLow { get; init; } = new(0.20f, 1.00f, 0.45f);
    public Float3 ColorMid { get; init; } = new(0.35f, 0.25f, 0.95f);
    public Float3 ColorHigh { get; init; } = new(1.00f, 0.25f, 0.35f);
    public double Brightness { get; init; } = 8.0;            // HDR 发射增益（P2 目检调）
    public double DaylightFade { get; init; } = 0.92;         // 日侧淡出强度 0..1

    // 外观细节（默认值来自 RVA 的甜点区，P2 目检微调）
    public double WidthVariance { get; init; } = 1.4;
    public double TopSpread { get; init; } = 1.6;
    public double HeightVariance { get; init; } = 0.6;
    public double BottomSoftness { get; init; } = 0.05;
    public double RayScale { get; init; } = 4.5;
    public double RayThreshold { get; init; } = 0.42;
    public double RayGain { get; init; } = 3.6;
    public double RayTaper { get; init; } = 0.8;

    // 动画相位（周期噪声，tile 单位；常数速度 → 与风暴解耦、可封闭求值、wrap 无缝）
    public double AnimSpeed { get; init; } = 0.155;          // 慢速漂移/蜿蜒
    public double FastAnimSpeed { get; init; } = 0.25;       // 光柱闪烁/抖动的快相位倍率

    // 风暴调度（秒；见 §4.3）
    public double QuietMeanSeconds { get; init; } = 2700.0;  // 静默均值（约 45 min 一场）
    public double PeakMin { get; init; } = 0.4;
    public double PeakMax { get; init; } = 1.0;
    public double RampUpMin { get; init; } = 8.0,  RampUpMax { get; init; } = 25.0;
    public double PeakHoldMin { get; init; } = 4.0, PeakHoldMax { get; init; } = 15.0;
    public double RampDownMin { get; init; } = 15.0, RampDownMax { get; init; } = 40.0;
    public double Arc2Threshold { get; init; } = 0.35;       // 风暴强度超过它第二道弧淡入
    public double Arc3Threshold { get; init; } = 0.60;

    public static AuroraProfile TulthLike() => new() { Seed = 7 };
}
```

- `CelestialBody` 构造参数加 `AuroraProfile? aurora = null`（默认 `AuroraProfile.None`），暴露 `Aurora` 属性；
  `TolarSystem.Create()` 只给 `tulth` 传 `aurora: AuroraProfile.TulthLike()`，Tunar/Tolar 不传。
- `Validate()`（`CelestialBody` ctor 里调用）：`Enabled` 时要求 `BottomAltitude ≥ 95_000`（必须在 90 km 大气顶之上，理由见 §10.14）、
  `StormTopAltitude ≥ TopAltitude > BottomAltitude`、`0 ≤ MagneticTiltDeg < 30`、`0.3 < OvalLatitude < 0.95`、`OvalHalfWidth > 0.005`、
  `Brightness ≥ 0`、风暴各区间 `Min ≤ Max`。测试锁。
- 地磁基放在 Core 里算，便于测试与提取层复用：

```csharp
// src/TSP.Core/World/AuroraGeometry.cs
public static class AuroraGeometry
{
    // 体固连系中的地磁基（单位正交）：north 为地磁北极方向，east/  forward 是赤道面参考轴。
    public static (Double3 North, Double3 East, Double3 Forward) MagneticBasisBody(AuroraProfile p);
}
```

  `North = (sin(tilt)·cos(lon), cos(tilt), sin(tilt)·sin(lon))`；`East = normalize(Y × North)`（退化时取 +X），`Forward = North × East`。
  测试锁：正交归一、`dot(North, +Y) == cos(tilt)`。提取层把三个基向量按 `BodyRotation` 转到渲染系（与云的 `CloudToBody` 同一旋转约定），
  shader 里 `dirMag = (dot(dir, magEast), dot(dir, magNorth), dot(dir, magForward))`。

### 4.2 动画相位（确定性、无缝 wrap）

- 所有噪声都是**周期格点哈希噪声**（整数格点按固定周期 `P` 取模，shader 内 `mod(i, P)`），噪声对平移整数个 tile 不变。
- CPU 在 `double` 里算相位：`slowPhase = Fract01(now * profile.AnimSpeed)`、`fastPhase = Fract01(now * profile.FastAnimSpeed)`
  作为 tile 单位偏移传进 shader（乘到格点数后取模）；`now` 用与云/尾焰相同的**墙钟 now**（暂停冻结、不受时间加速跳变）。
- 风暴**不改动画速度**（RVA 的风暴提速用相位积分，我们 v1 不做）：风暴只改活动度/亮度/宽度/顶高/弧线开合/赤道扩（全部是
  当前强度的连续函数，无历史状态），保证 `now` 任意跳变（时间加速、读档、测试）都不突变、不留状态。

### 4.3 风暴调度 `AuroraActivity`（Core，纯函数 O(1)）

```csharp
// src/TSP.Core/World/AuroraActivity.cs
public static class AuroraActivity
{
    // 返回 0..1 的风暴强度；t = 秒（墙钟 now 或测试任意值），对同一 (profile, t) 永远相同。
    public static double Evaluate(double t, AuroraProfile p);
}
```

- 周期 `L = QuietMeanSeconds * 1.6`，周期序号 `k = floor(t / L)`，周期内偏移 `τ = t − kL`。
- 用 `Hash01(seed, k, salt)`（确定性整数哈希 → [0,1)）派生：风暴开始时刻 `tOn = h1 · 0.55·L`（静默等待均匀分布，均值 ≈ 0.44·QuietMean），
  上升 `up = lerp(RampUpMin, RampUpMax, h2)`，峰值保持 `hold = lerp(PeakHoldMin, PeakHoldMax, h3)`，回落 `down = lerp(RampDownMin, RampDownMax, h4)`，
  峰值 `peak = lerp(PeakMin, PeakMax, h5)`。
- `τ < tOn` → 0；`[tOn, tOn+up)` → `peak·SmoothStep(0,1,(τ−tOn)/up)`；`[.. +hold)` → `peak`；`[.. +down)` → `peak·SmoothStep(1,0,..)`；之后 0。
  连续（SmoothStep 两端导数为 0）、有界、无状态。
- 测试：确定性（重复调用相等）、∈[0,1]、峰值处等于 peak（容差）、整周期积分/峰值占比合理、参数 Min==Max 时退化为常值、任意大 t 不溢出。
- 调试覆盖：`--aurora-activity <0..1>` 强制活动度（绕过调度，用于确定性截图）。

## 5. 渲染层（TSP.Render）：极光 pass

### 5.1 Scene API（planet-agnostic）

```csharp
// Scene.cs
public const int MaxAuroraVolumes = 2;

public AuroraVolume[] AuroraVolumes { get; set; } = new AuroraVolume[MaxAuroraVolumes];
public int AuroraVolumeCount { get; set; }

public struct AuroraVolume
{
    public float3 CenterDir;     // 相机→球心，单位向量（render space）
    public float3 PlanetUp;      // 球心→相机（= −CenterDir，成对传）
    public float Radius;         // 参考球半径 R（地形 MeanRadius，m）
    public float Altitude;       // 相机高度 a0 = |eye − centre| − R（double 算好再窄化，m）

    // 地磁基（渲染系单位向量；提取层从体固连基按 BodyRotation 转过来）
    public float3 MagNorth;
    public float3 MagEast;
    public float3 MagForward;

    public float BottomAltitude; // 相对 R 的壳底（m）
    public float TopAltitude;    // 相对 R 的壳顶（已含风暴抬升，m）

    public float AnimPhase;      // 慢相位 tile ∈ [0,1)
    public float FastPhase;      // 快相位 tile ∈ [0,1)

    public float OvalLatitude;   // 已含风暴赤道扩
    public float OvalHalfWidth;  // 已含风暴展宽
    public float FoldStrength;
    public float Seed;

    public float Activity;       // 0..1（风暴强度，--aurora-activity 可强制）
    public float Brightness;
    public float DaylightFade;
    public float3 ColorLow, ColorMid, ColorHigh;

    public float Arc2Fade, Arc3Fade;      // 0..1 第二/三道弧权重（提取层按 Threshold 算）
    public float WidthVariance, TopSpread;
    public float RayScale, RayThreshold, RayGain, RayTaper;
    public float HeightVariance, BottomSoftness;

    public int Layer;            // 0 = 在云/海之前合成（相机在云下）；1 = 在云之后合成（相机在云上/无云天体）
}
```

- `RenderExtract.BeginFrame` 把 `AuroraVolumeCount = 0`，`AddAuroraVolume` 累加，`EndFrame` 写回 `Scene.AuroraVolumeCount`（同 `_cloudVolumeCount`）。
- `Scene` 里不加 `--no-aurora` 之类开关；那是 Viewer 的事（不提交任何极光体即零开销）。

### 5.2 绑定、push 常量与 GPU 结构

- **新增描述符绑定**（`VulkanRenderer.cs` 的 `bindings` 数组 23 → 25 项）：
  - `binding 23`：`StorageBuffer`，Fragment 阶段——`AuroraVolumes`（std430，`AuroraVolumeGpu[MaxAuroraVolumes]`，≤ 2×192 B = 384 B）。
  - `binding 24`：`CombinedImageSampler`（`sampler2D auroraMap`），Fragment 阶段——低分辨率 march 结果，供合成 pass 采样。
  - 描述符池：`CombinedImageSampler` `3 * (18 + MaxTextures)` → `3 * (19 + MaxTextures)`；`StorageBuffer` `9` → `12`（3 个 set 各多 1 个 SSBO）。
  - **四处写描述符都要补**：构造时 frame set 的初始 writes、mirror 拷贝、probe 拷贝，以及 resize 后重写三个 set 的三处路径；
    建议抽 `WriteAuroraDescriptors(...)` 小函数在四处复用（漏写 = 验证层报错 / 采到空描述符，云 pass 的坑 8）。
  - 纹理表 `MaxTextures = 96` 不动（极光不占槽）。
- **极光数据缓冲**：`_auroraBuffer`（持久映射 host-visible，写法同 `_cloudVolumeBuffer` / `_waterDisturbanceBuffer`）。
  `DrawFrame` 在等过 fence 之后、录制之前调用 `FillAuroraVolumes(scene)`：填 `[0..count)`、其余槽清零，`FlushAllocation`。
- **`AuroraVolumeGpu` 布局**（std430，12×vec4 = 192 B；C# struct 末尾按 vec4 对齐，冒烟锁大小/偏移）：

  | vec4 | x | y | z | w |
  | --- | --- | --- | --- | --- |
  | 0 `centerRadius` | CenterDir.x | CenterDir.y | CenterDir.z | Radius |
  | 1 `upAltitude` | PlanetUp.x | PlanetUp.y | PlanetUp.z | Altitude (a0) |
  | 2 `magNorthBottom` | MagNorth.x | MagNorth.y | MagNorth.z | BottomAltitude |
  | 3 `magEastTop` | MagEast.x | MagEast.y | MagEast.z | TopAltitude |
  | 4 `magFwdPhase` | MagForward.x | MagForward.y | MagForward.z | AnimPhase |
  | 5 `ovalSeed` | OvalLatitude | OvalHalfWidth | FoldStrength | Seed |
  | 6 `colorLowActivity` | ColorLow.r | ColorLow.g | ColorLow.b | Activity |
  | 7 `colorMidBrightness` | ColorMid.r | ColorMid.g | ColorMid.b | Brightness |
  | 8 `colorHighDaylight` | ColorHigh.r | ColorHigh.g | ColorHigh.b | DaylightFade |
  | 9 `arcs` | Arc2Fade | Arc3Fade | WidthVariance | TopSpread |
  | 10 `rays` | RayScale | RayThreshold | RayGain | RayTaper |
  | 11 `flow` | FastPhase | HeightVariance | BottomSoftness | 保留（0） |

- **push 常量** `AuroraConstants`：`vec4 params`（16 B：x = 当前卷索引 `volumeIndex`，yzw 保留）。走现有 `_pipelineLayout`
  （push 范围 = `ObjectConstants` 212 B），16 B ≤ 212 B，冒烟锁 `sizeof(AuroraConstants) == 16`。
  每个卷一次 `PushConstants + BindPipeline + BindDescriptorSet + Draw(3,1,0,0)`（同云/海面循环写法）。
- **管线**（新建 `src/TSP.Render/VulkanRenderer.Aurora.cs`）：
  - `_auroraPipeline`：全屏 3 顶点、无顶点输入、无深度附件、**单采样**、颜色格式 RGBA16F、**无混合**（直接写 `_auroraImage`）；
    着色器 `ShaderSources.AuroraFragment(multisampledDepth, lowQuality)`（`#define MSAA_DEPTH` / `#define AURORA_LOW` 两个变体，同云）。
  - `_auroraCompositePipeline`：全屏 3 顶点、无深度附件、sample count 与 `_hdrColorImage` 一致（MSAA 时对齐，复用云合成管线的建法）、
    **加法混合 `SrcColor = One, DstColor = One`、alpha 同样 One/One**、颜色格式与 HDR 目标一致；着色器 `AuroraCompositeFragment`
    （顶点/片元共用全屏三角形，采样 binding 24 `auroraMap`：`outColor = vec4(textureLod(auroraMap, uv, 0.0).rgb, 0.0)`）。
  - 目标 `_auroraImage` / `_auroraView`：RGBA16F、单采样，宽高 = 交换链 `× (lowQuality ? 0.4 : 0.5)`（最小 8×8），
    随 `Resize` 释放重建（同 `_cloudImage`）；`UpdateHdrSceneDescriptor` 三套 set 都重写 binding 24 指向新 `_auroraView`。
- **着色器源**：新文件 `src/TSP.Render/ShaderSources.Aurora.cs`（`partial class ShaderSources`）：
  `AuroraFragment(...)` 拼装 `#version 450` + SkyPrelude（High 用 `SKY_VIEW_STEPS` 8 做一次气透射，Low 置 0 关闭，见 §5.3）+
  `FrameBlock` + push `AuroraPush` + `sceneDepth`（binding 10，MSAA 双变体）+ `AuroraVolumes` SSBO（binding 23）+
  主体（不 include PBR 前缀；本影/日照口径照抄云 pass 的 `CloudEclipse`/`daylight` 注释，只保留极光需要的 `frame.lights[0]`）。
  极光不需要 `materialTextures[]`（零贴图），但 binding 声明可以省略（未用绑定不影响 layout）。

### 5.3 每像素流程（`ShaderSources.Aurora.cs`）

```
main():
  1. viewDir = normalize(cameraForward + cameraRight·(ndc.x·tanHalfFov·aspect) + cameraUp·(−ndc.y·tanHalfFov))   // 与大气/云 pass 同式
  2. sceneDist = AuroraSceneDistance(vNdc, rawDepth)   // reversed-Z 同云：rawDepth ≤ 0 → 1e30；MSAA 取 4 样本 max
  3. vol = auroraStore.volumes[cp.params.x]；若 Brightness ≤ 0 或 Activity 无效（NaN 防御）→ outColor = 0, return
  4. 球壳求交（与云 pass 同款稳定因式分解，避免 1e13 量级相减）：
       u   = dot(viewDir, centerDir)               // centerDir: 相机→球心单位向量
       d   = R + a0
       c(h)= (a0 − h)·(2R + a0 + h)                // = d² − (R+h)²
       b   = d·u
       disc = b² − c(h)；disc < 0 → 该壳未命中
       外层壳 h=top：t0o = b − sqrt(disc_o), t1o = b + sqrt(disc_o)    // 注意口径：云记录里 t = bRay ± sqrt(disc)，bRay = d·u
       内层壳 h=bottom 同样求 (t0i, t1i)，按相机在壳内/壳外取区间：
         相机在 bottom 之下（a0 < bottom）→ 云区从出内球开始：tEntry = max(t0o, t1i)，tExit = t1o
         相机在壳内（bottom ≤ a0 ≤ top）→ 射线起点就在壳内：tEntry = 0，tExit = 看天取外球远根 t1o、看地取内球近根 t0i
         相机在 top 之上（a0 > top）→ tEntry = max(t0o, 0)，tExit = t0i（射线进入内球即离开壳层）
       若 tExit ≤ tEntry + 1 → return
  5. 前景：if (sceneDist < tEntry − max(2000, tEntry·0.02)) → outColor = 0, return
     tEnd = min(tExit, sceneDist)（余量只用于"整像素前景丢弃"判定，见 §10.2）
  6. 预计算：q0 = centerDir·d（相机→地心向量）；sunDir/sunRadiance 取 frame.lights[0]（同云）；
             magNorth/magEast/magFwd 取 vol；jitter = IGN(gl_FragCoord.xy)（不随时间变；P4 时间累积再换成帧间抖动）
  7. 沿 [tEntry, tEnd] 指数展布步进（同云 pass：spanExp = exp(SPREAD)−1，ratio = exp(SPREAD/N)，stepScale = path/spanExp，
     dt_i = stepScale·ratio^i·(ratio−1)，AURORA_STEP_SPREAD = 2.2；N = High 48 / Low 24）；每步取样位置 ts = t + jitter·dt_i
  8. 每样本（内联函数 AuroraSample）：
       q = viewDir·ts − q0                    // 相对地心（注意 q0 方向与减号，见云记录「坐标口径」）
       h = 高度（稳定分子/分母式，同云 pass：num = a0(2R+a0) − 2·b·ts + ts²，den = sqrt(num + R²) + R；负号与云实现口径逐一核对）
       h01 = (h − Bottom) / (Top − Bottom)；h01 ∉ [0,1) → 密度 0
       dir = normalize(q)
       latNorm = asin(clamp(dot(dir, MagNorth), −1, 1)) / (π/2)       // 归一化磁纬 ∈ [−1,1]
       // —— 解析空域门（便宜）——
       gate ≈ |latNorm| 离卵形带的最小距离（OvalLatitude ± (HalfWidth·(1+WidthVariance)·(1+TopSpread)) + Fold + 0.23）
       若 |latNorm| 在可命中区间外 → 返回 (0, 0, skipDistanceMeters)；主循环用它跳跃：skip = (|latNorm| − 门槛) · (π/2) · R
       lonMag = atan2(dot(dir, MagFwd), dot(dir, MagEast))            // 带内才算
       // —— 带中心：蜿蜒 + 折叠（RVA Fold/ribbonDistance 简化版，P2 加梯度）——
       shift  = Meander(lonMag, slowPhase, seed)        // 1D 周期值噪声 fbm（低阶 2–3 octave），±0.45·FoldScale 幅度
       fold   = FoldNoise(dir·magBasis, slowPhase)      // 低频 3D fbm（2–3 octave），幅度 FoldStrength；P2 用其梯度做 |F|/|∇F|
       F      = latNorm − (OvalLatitude + shift + fold)
       // —— 带横向剖面（随高度上宽下窄：RVA topSpread）——
       wLat   = OvalHalfWidth · (1 + WidthVariance·(widthNoise(lonMag,slowPhase) − 0.5)·2) · (1 + TopSpread·h01²)
       wLat   = max(wLat, pixelFootprintLat · 1.5)      // 小于足迹时钳到足迹，避免亚像素带消失/闪烁
       dist   = |F| / max(gradArcLen, 0.01)             // P1 先取 |F|；P2 用折叠梯度长度（RVA ribbonDistance）
       latGate= smoothstep(wLat, wLat·0.9·EdgeSharpness, dist) → 0..1（超出为 0，返回 skip）
       // —— 高度包络（底边软、顶渐隐）+ 顶高起伏 ——
       localTop = mix(1 − HeightVariance, 1, ceilingNoise(dir, slowPhase))   // 低频噪声决定帘幕顶起伏 0..1
       e = h01 / max(localTop, 1e-3)
       vEnv = smoothstep(0, BottomSoftness, e) · (1 − smoothstep(1 − topSoft(≈0.18), 1, e))
       // —— 竖向光柱（rays）：横向高频、纵向低频的 2D/3D 噪声，阈值化 ——
       pattern = mix(basePattern(dir, lonMag, phase), upperRayPattern(lonMag·RayScale, e, fastPhase),
                     smoothstep(0.30, 0.60, e))          // 下部成片、上部成丝（RVA rayZone）
       pattern = fbmAA(pattern, cellSize, footprint)      // 足迹大于 cell 的 octave 淡出成 0.5（抗闪）
       density = saturate((pattern·latGate·flare(lonMag,slowPhase) − (RayThreshold + RayTaper·0.1·e)) · RayGain)
       density *= vEnv · (1 + HighAltBoost·e)
       // —— 颜色：按高度三段（绿→蓝紫→粉红）——
       color = AuroraColor(e)     // ColorLow→ColorMid→ColorHigh，用平滑过渡（阈值 GreenTop/BlueBottom/BlueTop/PinkBottom，
                                  // 默认 0.45/0.5/0.6/1.0；上部可加 CompressFactor 压缩色带，P2 调）
       // —— 日照淡出 ——
       dayFade = 1 − DaylightFade · smoothstep(−0.2, 0.05, dot(dir, sunDir))    // 夜侧 1、昼侧 1−DaylightFade≈0.08、晨昏线过渡
       // —— 累加（光学薄，无透射率衰减）——
       kShell  = 0.6 / (Top − Bottom)   // 归一化（同 RVA），亮度最终乘 Brightness
       L     += color · density · dt_i · kShell · dayFade · (0.35 + 0.65·Activity)
       早退：luminance(L) > 8 → break（防过曝与无谓步进）
  9. 气透视：High 档 `vec3 airT; SkyAtmosphereScattering(viewDir, sunDir, sunRadiance, planetUp, R, a0, densityScale, tEntry, airT)`
     （只取 transmittance；maxDistance = tEntry，Low 档不调用、airT = 1）→ 让地平线/轨道临边的极光被大气正确衰减。
  10. outColor = vec4(L · airT · Brightness, 0.0)   // 写入 _auroraImage（RGBA16F）；alpha 不用
```

- **合成 pass**（`AuroraCompositeFragment`）：全屏 3 顶点，`uv = ndc·0.5+0.5`，`outColor = vec4(textureLod(auroraMap, uv, 0.0).rgb, 0.0)`；
  在 `_hdrColorImage` 上 `LoadOp.Load` + `ONE/ONE` 加法混合（MSAA 时在 HDR 目标上做，同云合成管线的 sample count）。
- **不写深度**（全屏 pass 无深度附件）；遮挡全靠 §3.3 与合成位置。
- **不做**：极光对场景的照明（飞船/地面受光）、极光反射/SSR/探针、极光内多次散射/消光、3D curl 域扭曲（P2 可选）。

### 5.4 场函数与外观参数（初始值，P2 目检调）

- **纬度带**：`OvalLatitude 0.72`（65° 磁纬）、`OvalHalfWidth 0.035`（≈3.15°）、`FoldStrength 0.28`、蜿蜒幅度 ±~0.12 纬度。
  南北半球对称（`|latNorm|`）——shader 对两半球各算一遍带，南半球把 `latNorm` 取反、`lonMag` 相位用不同 seed 偏移（对称但不完全镜像）。
- **多弧**：主弧 + 外/内两条（相对主弧 `−0.05·spacing` 与 `+0.04·spacing`，间距 1.0），第二弧权重 `Arc2Fade`、第三 `Arc3Fade`
  由提取层按 `SmoothStep(threshold − 0.15, threshold, Activity)` 算（平时 0.35/0.6 以下隐藏，风暴时依次出现；RVA 的 `ArcFade`）。
- **竖向光柱**：High 档在 `e > 0.6` 的上部叠 1–2 个更高频的细节 octave（每个按足迹 `fade = saturate((cell/px − 1)·0.5)` 淡出，RVA 的 `d7/d16`），
  Low 档只留主 pattern。
- **颜色与增益**：`ColorLow (0.20,1.0,0.45)` 绿、`ColorMid (0.35,0.25,0.95)` 蓝紫、`ColorHigh (1.0,0.25,0.35)` 粉红；
  按 `e` 的平滑过渡阈值：绿直到 ~0.45、蓝紫居中、粉红从 ~0.7 起；默认三种都可见（不是 RVA 把 mid 增益设 0 只留绿+粉红）。
  风暴时可以把 `ColorHigh` 增益与 `TopAltitude` 一起拉高（红/粉高层在风暴时更明显，对应真实红弧）。
- **初始参数**（`AuroraProfile.TulthLike()`）：`Seed=7, MagneticTiltDeg=9.5, MagneticLongitudeDeg=72, OvalLatitude=0.72,
  OvalHalfWidth=0.035, FoldStrength=0.28, Bottom=100 km, Top=320 km, StormTop=450 km, Brightness=8.0, DaylightFade=0.92,
  WidthVariance=1.4, TopSpread=1.6, HeightVariance=0.6, BottomSoftness=0.05, RayScale=4.5, RayThreshold=0.42, RayGain=3.6,
  RayTaper=0.8, AnimSpeed=0.155, FastAnimSpeed=0.25, QuietMean=2700 s, Peak 0.4–1.0, Arc2Threshold=0.35, Arc3Threshold=0.60`。
  这些是**目检起点**，P2 允许改数值并同步文档。

### 5.5 风暴状态怎么进 shader（提取层算好，不留在 shader 里）

`Activity = --aurora-activity ?? AuroraActivity.Evaluate(now, profile)`，则：

- `TopAltitude = lerp(TopAltitude, StormTopAltitude, Activity)`
- `OvalLatitude = OvalLatitude − StormEquatorwardShift·Activity`（向赤道扩）
- `OvalHalfWidth = OvalHalfWidth·(1 + StormWiden·Activity)`
- `Arc2Fade / Arc3Fade = AuroraActivity.ArcFade(threshold, Activity)`（`smoothstep(threshold−0.15, threshold, activity)`；阈值 ≤0.0005 时恒 1）
- 亮度与竖向活动度在 shader 里乘 `(0.35 + 0.65·Activity)`（活动度 0.15–0.3 时仍是底噪级极光，风暴峰值 1 时最亮）

### 5.6 画质档与性能预算

| 项 | High（默认） | Low（`--quality low`，核显/开发迭代） |
| --- | --- | --- |
| march 缓冲分辨率 | 0.5× 交换链（1080p → 960×540），RGBA16F 单采样 | 0.4× |
| MaxSteps `AURORA_MAX_STEPS` | 48 | 24 |
| 步长分布 | 指数展布 `AURORA_STEP_SPREAD = 2.2`，每步步长内 IGN 抖动 | 同左（更少步） |
| 噪声 octave | 蜿蜒 3、折叠 3、base 3、rays 3 + 上部细节 1–2 | 蜿蜒 2、折叠 2、base 2、rays 2，无上部细节 |
| 解析空域跳过 | 开 | 开 |
| 气透视透射率 | 开（`SKY_VIEW_STEPS` 8，一次/像素） | 关（airT = 1） |
| 多弧 | 3 条 | 2 条（arc3 关） |
| 日照淡出 | 开 | 开 |
| 视锥剔除 | 开 | 开 |
| 时间累积（P4 可选） | 8× 亚像素抖动 + 历史重投影 | 关 |

- 日志：`[aurora] tulth ... activity=... top=... km layer=...`（启动/状态变化时打一次）；`--quality low` 走 `AURORA_LOW` 变体。

## 6. 提取层（TSP.Viewer）

- **`RenderExtract`** 新增 `AuroraBody` 注册表（构造自 `body.Aurora`、`surface.MeanRadius`），`RegisterBodies(...)` 里登记（与 `CloudBody` 同处）。
- 新增 `AddAuroraVolume(string bodyId, Double3 worldCenter, Double3 eye, double frameRotation, double bodyRotation, double now, bool flightView, double? activityOverride = null)`：
  - 跳过未注册/`!Enabled` 天体（静默）；超过 `MaxAuroraVolumes` 时保留相机高度最近的 2 个并限流日志一次。
  - `CenterDir = ToLocalDir((worldCenter − eye).Normalized)`、`PlanetUp = −CenterDir`、`R = auroraBody.Radius`、
    `Altitude = (float)(distance − R)`、`BodyRotationLocal = bodyRotation − frameRotation`（与云同口径）。
  - 地磁基：`AuroraGeometry.MagneticBasisBody(profile)` 得到体固连 (N,E,F)，按 `BodyRotationLocal` 转到渲染系（与云 `CloudToBody` 的旋转约定对齐；
    先在 Core 测试 + 冒烟里做 CPU 对照：磁北极方向 → `latMag == 1`，磁赤道方向 → 0，另一半球取负）。
  - `Activity = activityOverride ?? AuroraActivity.Evaluate(now, profile)`；按 §5.5 派生 TopAltitude/OvalLatitude/OvalHalfWidth/Arc2Fade/Arc3Fade。
  - 相位（double → fract）：`AnimPhase = Fract01(now * profile.AnimSpeed)`、`FastPhase = Fract01(now * profile.FastAnimSpeed)`。
  - **`Layer`**：`(body.Clouds.Enabled && (float)(distance − bodyCloudRadius) < body.Clouds.TopAltitude) ? 0 : 1`
    （`bodyCloudRadius` 用同一 `surface.MeanRadius`；没有云或有云但相机在云顶之上 → 1）。
  - 其余外观字段直接从 `profile` 搬。
- **`Program` 启动**：解析新开关（见下），日志打印 `[aurora] tulth 已注册（磁倾角 9.5° …）` 或 `--no-aurora 关闭`；
  无纹理/无资产文件要加载。
- **`Program` 每帧**：在 `AddCloudVolume` 循环后同样遍历 `system.All` 调 `AddAuroraVolume(...)`（传 `simTime` 给天体位置/自转、`now` 给风暴/动画、`flightView`、`activityOverride`）。
- **调试/目检开关**（`Program` 解析，照 `--no-clouds` / `--quality low` 的样子）：
  - `--no-aurora`：不注册任何极光天体、不提交极光体（A/B 对照用，必须与改动前逐像素一致——因为无 GPU 变更被触发）。
  - `--aurora-activity <0..1>`：强制风暴强度（绕过 `AuroraActivity`，截图确定性）。
  - `--aurora-view ground|orbit|limb`：三个确定性目检机位预设（地面：自动在**夜侧高磁纬**找一块陆地落船并抬头；轨道：约 400 km、高倾角圆轨道、
    相机俯视夜面卵环；临边：约 1200 km 看夜侧地平线的帘幕高度）。预设只做"选落点/轨道/机位"，不改渲染路径。
    若嫌预设多，先做 `--site <latDeg> <lonDeg>`（体固连经纬度落点 + `FindSunlitLandingSpot` 同款螺旋找陆地）+ 手工 `--time`，
    但验收截图需要固定机位，推荐保留 `--aurora-view`。
- 模拟/物理/存档**完全不动**（极光是纯视觉，无玩法状态）。

## 7. 阶段与验收

1. **P0 Core 数据与调度**：
   `AuroraProfile`（None/TulthLike + Validate）、`AuroraGeometry.MagneticBasisBody`、`AuroraActivity`、`CelestialBody.Aurora`、
   `TolarSystem` 给 Tulth 配 `AuroraProfile.TulthLike()`。
   验收：`dotnet build`（Release）0 错误；新增 `tests/TSP.Core.Tests/AuroraTests.cs` 全过：
   配置校验拒绝非法值（底高 < 95 km、顶 ≤ 底、风暴顶 < 顶、倾角过大、卵形带越界）；`TulthLike()` 数值；
   地磁基正交归一 / `dot(North,+Y)=cos(tilt)`；`AuroraActivity` 确定性、∈[0,1]、SmoothStep 连续（相邻采样差 < 阈值）、
   峰值命中 `Peak`、最小/最大参数退化；Tunar/Tolar 为 `None`。
2. **P1 极光 pass 基础（正确性优先，单弧 + 高度色带）**：
   `Scene.AuroraVolumes/AuroraVolumeCount/MaxAuroraVolumes/AuroraVolume`；绑定 23/24 + 池大小 + 四处写描述符；
   `VulkanRenderer.Aurora.cs`（`AuroraConstants` 16 B、`AuroraVolumeGpu` 192 B、`_auroraBuffer`/`FillAuroraVolumes`、`_auroraImage/_auroraView`
   随 resize 重建、`_auroraPipeline`/`_auroraCompositePipeline`、`RecordAuroraPass(scene, layer)`、视锥剔除）；
   `ShaderSources.Aurora.cs`（`AuroraFragment(multisampledDepth, lowQuality)` + `AuroraCompositeFragment`：球壳求交、深度遮挡、
   单弧纬度带 + 高度包络 + 高度色带 + 日照淡出、低分辨率 march + 加法合成）；
   `DrawFrame`: `RecordAtmospherePass → [Layer0] → RecordOceanPass → RecordCloudPass → [Layer1] → RecordParticlePass`；
   `RenderExtract.AddAuroraVolume` + `RegisterBodies` 登记 + `Program` 接线 + `--no-aurora` + `--aurora-activity`;
   `--aurora-view ground|orbit|limb`。
   验收（1920×1080 或 1280×720 截图，`artifacts/screenshots/aurora-*.png`）：
   ① 地面夜侧仰视：夜空一条绿色帘幕带（有厚度/渐隐顶，不是平贴图）；
   ② 地面夜侧地平线：帘幕从地平线升起、被地形正确遮挡；
   ③ 轨道夜面：绕地磁极（偏离自转极）的闭合卵环、位于夜面、昼侧没有；
   ④ 穿云视角（地面有云时）：厚云处极光被云压暗/遮住、晴空处可见；轨道向下：极光在云前（不被云遮）；
   ⑤ `--no-aurora` 与改动前同一机位截图逐像素一致（或差异只来自墙钟演化）；⑥ `--inspect tunar` 无变化、日志无 `[aurora]` 工作；
   ⑦ `--quality low` 能启动出图；⑧ `run-tests`（冒烟）全过（新增 `aurora pass:` 检查见下）。
3. **P2 外观**：
   蜿蜒 meander / 折叠 + 折叠梯度（`|F|/|∇F|`）/ 多弧（arc2/arc3 风暴淡入）/ 顶高起伏 ceiling 噪声 / 竖向光柱（阈值、锥度、
   上部细节 octave + 足迹 fbmAA）/ 高度三段色带（绿-蓝紫-粉红阈值与增益）/ `HighAltBoost` 与上部压缩 /
   风暴改宽度、顶高、赤道扩、弧线开合、亮度；High 档气透视透射率；日照/晨昏线过渡（`--time` 扫过晨昏线）；
   动画相位无缝 wrap 验证（把 `AnimSpeed` 临时 ×20 快进跨 tile 边界，前后两帧差 ≈ 0）；
   风向/体固连回归（固定地面点 1 小时内星空/极光卵随天体自转保持体固连、不相对地面漂移）；
   调到可看的默认参数并写回 `AuroraProfile.TulthLike()`。
4. **P3 性能与分档**：
   低分辨率缓冲 Scale（High 0.5 / Low 0.4）、`AURORA_LOW` 变体接通 `--quality low`、解析空域跳过、视锥剔除、每步 IGN 抖动；
   实测 High/Low 帧时间（日志 + `--quality low` 对比；开发机 RTX 2060 SUPER 1280×720/1920×1080 记录数值，再按 §3.4 的顺序调杠杆），
   必要时上 CPU 烘焙 meander LUT（SSBO/1 张 RGBA8；若用贴图则槽位 83→84/96 并在文档里写明）。
   验收：记录 High/Low 开销；夜间地面/轨道两种机位无条带/闪烁/切档跳变；`scripts\play.cmd --quality low` 启动目检 OK；
   白天下与 `--no-aurora` 的帧时间差 ≈ 0（日侧/无壳像素被早退）。
5. **P4 可选（本期不做）**：
   时间累积 8× + 重投影（RVA：8 组亚像素抖动、历史 ping-pong、权重 0.9、2σ 限幅、视差 3 texel；切视图/传送/时间跳变/resize 重置历史）；
   极光对飞船/地面照明（RVA `AuroraVesselLight` 采样 32 点 / 或廉价版把夜侧环境光按极光方向加一点）；尖峰（spikiness）与绿色射线；
   3D 域扭曲；地图视图远距淡出/简化；太阳活动周期/季节变化（Tulth 无轴倾角暂不需要）；其他天体风格（气态巨行星）；
   极光在反射/探针/SSR/透明里的可见性。
6. **P5 收尾**：
   `AGENTS.md` 新增 §3.13 极光小节（口径/常量/坑），`docs/decision-log.md` 记录；最终截图清单；
   全量 `dotnet test`（本机 testhost 环境问题沿用云计划记录的临时探针法）+ `dotnet run --project tests/TSP.Render.Smoke`。

**冒烟测试（`tests/TSP.Render.Smoke/Program.cs`，仿 `cloud pass:` 一条）**：
- `AuroraFragment(false,false)` / `(true,false)` / `(false,true)` 反射源码：包含 `AuroraPush`、`AuroraVolumes`、`auroraMap`、
  `AuroraSceneDistance`、`MagNorth/MagEast/MagForward`（或等价字段名）、`OvalLatitude`、`OvalHalfWidth`、`DaylightFade`、
  `AURORA_MAX_STEPS`（High/Low 不同值）、`AURORA_STEP_SPREAD`、`skip`、`fbmAA`/`footprint`、`smoothstep` 色带、`SkyAtmosphereScattering`（High 变体）；
  MSAA 变体含 `sampler2DMS` 与 `#define MSAA_DEPTH 1`；Low 变体含 `#define AURORA_LOW 1` 与更少步数；
  禁止 token（如旧的 `CLOUD_MAX_MARCH` 式后门、紧公差 `sceneDist < tEntry` 无余量写法）。
- 结构体：`sizeof(AuroraConstants) == 16`（≤ `ObjectConstants` 212 B）；`AuroraVolumeGpu == 192 B` 且 12 个 vec4 偏移 = 槽数×16。
- `Scene.AuroraVolumes / AuroraVolumeCount / MaxAuroraVolumes == 2`；`AuroraVolume` 含 `CenterDir/MagNorth/BottomAltitude/TopAltitude/Activity/AnimPhase/ColorLow/ColorMid/ColorHigh/Layer`。
- `VulkanRenderer` 有 `RecordAuroraPass`；`VulkanRenderer.Aurora.cs` 绑定常量含 23/24；描述符池尺寸字符串/常量与云一致地更新；
  `DrawFrame` 顺序检查：`RecordAuroraPass` 恰有两处调用条件（在 `RecordOceanPass` 之前与 `RecordCloudPass` 之后、`RecordParticlePass` 之前），
  `RecordCloudPass` 仍在 `RecordOceanPass` 之后。
- 球壳/高度公式 CPU 对照（同云 pass 那条：小 R 解析值 == 因式分解值）；地磁基对照（`latMag` 极点 = 1、赤道 = 0）。

## 8. 默认决定（待确认）

- **形态**：全屏解析球壳 + 光学薄发射步进（不做网格/贴图壳/求解器）；低分辨率（0.5/0.4）march + 全屏加法合成；与云/海 pass 同构。
- **数据模型**：`AuroraProfile` 挂 `CelestialBody`（默认 `None`）；只有 Tulth 启用；全部程序化、不占纹理槽、无磁盘资产；
  风暴调度是 Core 里的纯函数（确定性、无状态），动画相位常数速度 + 周期噪声 wrap。
- **遮挡/顺序**：按相机高度 vs 云顶的 `Layer`（低 = 大气后/云前合成，云预乘 alpha 衰减极光；高 = 云后合成，极光叠在云前）；
  不做 RVA 的逐样本 near/far 双目标；前景用宽相对余量 + sceneDepth；地形/船由深度遮挡。
- **外观**：南北两圈卵形带、主弧 + 风暴开启 2/3 弧、绿低→蓝紫中→粉红高、竖纹 + 折叠 + 蜿蜒、顶高起伏；日侧完全淡出；
  高度 100–320 km（风暴 450 km），高于 90 km 大气顶。
- **性能档**：High 0.5× / 48 步 / 3 弧 / 气透射；Low 0.4× / 24 步 / 2 弧 / 无透射率；时间累积放 P4。
- **不做（本期）**：极光照明飞船/地面、音效、玩法、反射/SSR/探针/透明里的极光、其他行星风格手工调校、地图视图单独简化实例、日侧极光、时间累积。
- **未知待定**：Low 档系数 0.4 vs 0.5（等 P3 实测）；`Brightness` 初值（等 P2 目检，可能 4–15 之间）；是否需要把蜿蜒/宽度变化改为
  CPU 烘焙 LUT（等 P3 实测）；`--aurora-view` 预设是否保留为正式开发开关。

## 9. 以后可加（不在本期）

- 时间累积 + 重投影（RVA 的最大性能杠杆）；极光对飞船/地面的照明（RVA `AuroraVesselLight`）；尖峰/绿色射线（RVA `_Spikiness`）；
  3D 域扭曲（curl/warp）；日侧微弱发射/晨昏线红弧；太阳活动周期（强/弱年）、行星地磁轴进动；气态巨行星风格的
  全球极光（参考 SPVE 的 Laythe 全局极光）与蓝色极光（SPVE Eve）；极光与云/温度/大气的玩法耦合；地图视图远距简化；
  极光在反射/SSR/透明层中的可见性；极光音频/环境音。

## 10. 坑与规避

1. **行星尺度 float32 精度**：球壳求交不要写 `dot(oc,oc) − (R+h)²`（1e13 量级相减），用云 pass 的因式分解 `c(h) = (a0 − h)(2R + a0 + h)`；
   高度用分子/分母稳定式，不要 `length(P − C) − R`。轨道/临边 `disc → 0` 处若抖，再借海面 shader 的双单精度判别式。
2. **reversed-Z 与深度噪声**：深度 0 = 天空；**不要**用 `rawDepth > 1e-6` 判天空；前景丢弃用**宽相对余量**
   `sceneDist < tEntry − max(2000, tEntry·0.02)`，不要紧公差（云第五/六轮：float32 `invViewProj` 在行星距离有 km 级噪声，
   紧公差会把整片效果切成竖条或在地图上直接消失）。MSAA 深度取 4 样本 `max`。
3. **坐标口径符号**：`CenterDir` = 相机→地心；`q0 = CenterDir·(R+a0)` 是相机→地心向量；采样点相对地心 = `viewDir·t − q0`
   （云记录：第一版把 `bRay` 符号写反导致云完全不画）。地磁基先转渲染系再点积，或在 shader 里把 `dir` 转体固连后点积，
   两种口径只能选一种并全链路一致；用 CPU 对照测试（磁北方向 → `latNorm=1`）锁死。
4. **体固连与渲染帧**：极光卵必须跟着地面（体固连地磁基 + `BodyRotation`）；地图视图（frameRotation = 0）与飞行视图
   （当前天体 = 0、别的天体非 0）都要对；别把极光卵做成"跟着相机/渲染帧转"。
5. **日照淡出与晨昏线**：`dot(dir, sunDir)` 用 `smoothstep(−0.2, 0.05)` 过渡；夜侧 1、昼侧 `1−DaylightFade`；太阳方向与云同取
   `frame.lights[0]`（无光时按默认）。不要把整颗行星的昼夜判成相机处太阳高度（极光覆盖整个半球，逐样本用采样点方向）。
6. **合成顺序（云谁在前）**：地面/大气内相机必须让极光在云/海之前合成（被云 alpha 衰减）；轨道/云上相机必须在云之后合成
   （极光在云前）。放错会出现"地面极光盖在厚云上"或"轨道上云挡住极光"。`Layer` 由提取层按相机高度 vs 云顶算；冒烟锁 `DrawFrame` 两处调用。
7. **低分辨率缓冲生命期**：`_auroraImage/_auroraView` 随 resize 重建，binding 24 在三套 set 的 resize 重写里都要指向新 view；
   `Resize` 后布局状态重置（第二次 `RecordAuroraPass` 调用要正确从 ShaderReadOnly 转回 ColorAttachmentOptimal）；不要引入第二个 fence/command buffer。
8. **描述符漏写**：23/24 要同时写进 frame、mirror copy、probe copy 三处和 resize 重写的三处（共 6 处写入点）；抽 helper 复用；
   漏写 = 验证层报错/采到空描述符。
9. **push/SSBO 逐字节一致**：`AuroraVolumeGpu` 192 B、`AuroraConstants` 16 B，冒烟锁大小/偏移；改字段按 16 字节 vec4 边界。
10. **抗走样/闪烁**：竖向光柱高频噪声必须按足迹 `fbmAA`（`saturate((cell/px − 1)·0.5)` 淡出成均值）——否则镜头一转/远去/临边
    就成噪点或麻点；带半宽小于像素足迹时钳到 `1.5×footprint`，否则低分辨率下细带会闪成虚线；步进起点与**每步步长内**都抖动
    （云第八轮：只在起点抖动会在掠射长路径上出相干扫描线）。
11. **解析空域跳过**：跳步距离 `(|lat| − 门槛)·(π/2)·R` 不能越过 `tExit/tEnd`；相机在壳内（200 km 轨道正在壳里）时
    `tEntry=0`，跳过逻辑要按"离带距离"在当前剩余段内钳制；早退（亮度饱和）别在还没进入带时触发。
12. **亮度/过曝/Bloom**：极光是 HDR 自发光，`Brightness` 与颜色增益要调成 ACES 后仍有绿/紫/粉层次（别整片洗白成青白；
    参考云 `CLOUD_LIGHT_SCALE` 的教训）；风暴峰值别让 Bloom 把整片天空泛白；日侧 `1−DaylightFade` 不应是纯 0（留 0.08 抗锯齿/抗跳变）。
13. **时间/相位数值**：相位在 CPU `double` 算好取模（tile 单位 fract）；不要传裸大 `now` 给 shader 乘速度；噪声必须周期格点
    （整数 tile 平移 = 噪声不变），否则 wrap 会跳；风暴不改速度（无积分状态）；墙钟 now 在暂停时冻结（与云/尾焰一致）。
14. **极光底必须在 90 km 大气顶之上**：底 100 km；`Validate` 断言 `BottomAltitude ≥ 95 km`。否则会与大气散射/云口径纠缠
    （气透视透射率按 `tEntry` 采，若在壳内 tEntry=0 → 失去衰减）。
15. **性能回归防线**：每个阶段都跑 `--quality low` 与默认 high 看日志帧时间与截图；`AuroraVolumeCount == 0` 或该层无可视体时
    `RecordAuroraPass` 必须直接 return（零成本）；白天下与 `--no-aurora` 的帧时间差应接近 0；不要把噪声资产每帧重算（程序化哈希在
    shader 内，无磁盘/启动开销）。

## 11. 参考链接

- **Realistic Volumetric Aurorae（RVA）**（KSP 1.12，CC-BY-NC-SA 4.0，源码完整）：
  - 仓库 <https://github.com/HereComesTheBoom69/KSP-Realistic-Volumetric-Aurorae>
  - 着色器 `Unity/Assets/Shaders/Aurora_Shader.shader`：<https://raw.githubusercontent.com/HereComesTheBoom69/KSP-Realistic-Volumetric-Aurorae/main/Unity/Assets/Shaders/Aurora_Shader.shader>
  - 插件：`Plugin/src/AuroraRenderer.cs` / `AuroraBlit.shader` 相关 `AuroraRenderer.cs` <https://raw.githubusercontent.com/HereComesTheBoom69/KSP-Realistic-Volumetric-Aurorae/main/Plugin/src/AuroraRenderer.cs>；
    `AuroraSettings.cs`（全部默认值：renderScale 0.2452、latCenter 0.65、foldStrength 0.3…）<https://raw.githubusercontent.com/HereComesTheBoom69/KSP-Realistic-Volumetric-Aurorae/main/Plugin/src/AuroraSettings.cs>；
    `AuroraMeanderTexture.cs`（256×6 经度 LUT）<https://raw.githubusercontent.com/HereComesTheBoom69/KSP-Realistic-Volumetric-Aurorae/main/Plugin/src/AuroraMeanderTexture.cs>；
    `AuroraStormScheduler.cs`（Quiet/RampUp/Peak/RampDown）<https://raw.githubusercontent.com/HereComesTheBoom69/KSP-Realistic-Volumetric-Aurorae/main/Plugin/src/AuroraStormScheduler.cs>；
    `AuroraNoise.cs`（蜿蜒/折叠/宽度噪声）<https://raw.githubusercontent.com/HereComesTheBoom69/KSP-Realistic-Volumetric-Aurorae/main/Plugin/src/AuroraNoise.cs>；
    `AuroraConfigs.cs`（按天体预设）<https://raw.githubusercontent.com/HereComesTheBoom69/KSP-Realistic-Volumetric-Aurorae/main/Plugin/src/AuroraConfigs.cs>
  - SpaceDock 页面（说明与功能清单）<https://spacedock.info/mod/4689/Realistic%20Volumetric%20Aurorae>
- **SpacePotato's Volumetric Enhancements（SPVE）**（CC BY-NC 4.0，仓库仅 README）：<https://github.com/TheSpacePotato/SpacePotato-s-Volumetric-Enhancements>；
  SpaceDock <https://spacedock.info/mod/4547/SpacePotato%27s%20Volumetric%20Enhancements%20(SPVE)%20-%20V5>
- **EVE Volumetrics Aurorae**（EVE 配置，CC BY-NC-SA / 贴图 ARR）：<https://github.com/jthero3/EVEVolumetricsAurorae>；
  配置示例 `Aurora.cfg` <https://raw.githubusercontent.com/jthero3/EVEVolumetricsAurorae/main/GameData/StockEVEAurora/EVE/Aurora.cfg>；
  SpaceDock <https://spacedock.info/mod/3843/EVE%20Volumetrics%20Aurorae>
- KSP-RO/RSSVE Releases（Uranus/Neptune aurora 的贴图壳路线与 aurora detail texture 来源）：<https://github.com/KSP-RO/RSSVE/releases>
- 本地同构参考：`docs/clouds/0001-volumetric-cloud-plan.md`（全屏解析球壳 + 半分辨率 march + 合成 + 体固连/时相口径 + 十余轮踩坑记录）、
  `docs/water/0001-ocean-system-plan.md`

## 12. 落地记录（2027-01-01，实现与上面初版计划的差异以本节为准）

**状态**：已实现并出验收截图；Release 全量构建 0 错误；冒烟新增 `aurora pass: …` 通过（整套 SMOKE 唯一失败为既有 USSA76 大气项，与极光无关）；`AuroraTests` 5 条断言已用临时控制台程序逐条复跑通过（本机 `dotnet test` 的 testhost 被拒，Win32Exception 5，既有环境问题）。未提交。

- **差异 1（参数默认值）**：`AuroraProfile.TulthLike()` 实际：`Seed=7`、`MagneticTiltDeg=9.5`、`MagneticLongitudeDeg=72`、`OvalLatitude=0.72`、`OvalHalfWidth=0.030`、`StormEquatorwardShift=0.09`、`StormWiden=0.45`、`FoldStrength=0.22`、`BottomAltitude=100 km`、`TopAltitude=340 km`、`StormTopAltitude=460 km`、`ColorLow=(0.18,1.0,0.42)`、`ColorMid=(0.32,0.28,0.95)`、`ColorHigh=(1.0,0.28,0.38)`、`Brightness=2.4`、`DaylightFade=0.95`、`WidthVariance=1.0`、`TopSpread=1.1`、`HeightVariance=0.5`、`BottomSoftness=0.06`、`RayScale=4.5`、`RayThreshold=0.46`、`RayGain=3.8`、`RayTaper=0.45`、`AnimSpeed=0.16`、`FastAnimSpeed=0.28`、`QuietMeanSeconds=240`、`PeakMin/Max=0.65/1.0`、`RampUp 4–12 s`、`PeakHold 25–45 s`、`RampDown 8–20 s`、`Arc2Threshold=0.35`、`Arc3Threshold=0.60`。**新增 `ActivityFloor=0.45`**（Validate 要求 `0 ≤ floor < PeakMin`）：`AuroraActivity.Evaluate = max(floor, storm(t))`，满足用户“测试过程中一直可见”；`AuroraProfile.None` 仍返回 0。已删除原计划的 `EdgeSharpness` / `HighAltitudeBoost` 两个 profile 属性（值改为 shader 常量 `AURORA_EDGE_CORE = 0.25`、`AURORA_HIGH_ALT_BOOST = 0.25`）。
- **差异 2（GPU 布局/命名）**：`AuroraVolumeGpu` 12 vec4 = 192 B：`CenterRadius / UpAltitude / MagNorthBottom / MagEastTop / MagFwdPhase / OvalSeed / ColorLowActivity / ColorMidBrightness / ColorHighDaylight / Arcs / Rays / Flow`；push `AuroraConstants = (volumeIndex, 1/AuroraScale, 0, 0)` 16 B；极光目标 `_auroraImage` 半分辨率 RGBA16F 单采样，High `AuroraScale=0.5`、Low `0.4`；绑定 **23**（SSBO `volumes[2]`）、**24**（`auroraMap`）；描述符池 `CombinedImageSampler 3*(19+MaxTextures)`、`StorageBuffer 12`；写入点 4 处（构造 frame writes、mirror copy、probe copy、`UpdateHdrSceneDescriptor` 三套 set）。`Scene.MaxAuroraVolumes = 2`。
- **差异 3（时相）**：`AnimPhase = now·AnimSpeed`、`FastPhase = now·FastAnimSpeed` 在 CPU 用 double 累积后窄化为 float，**不取模 wrap**（§10 坑 13 的“取模”做法作废）：周期噪声只吃相位差，连续平移本身就无周期边界，绝不会在 wrap 处跳变。
- **差异 4（shader 迭代结论）**：
  - **带状限制步进**：沿 `[tEntry, tEnd]` 17 点扫描 `|dot(dirBody, magNorth)| ∈ [sin(ovalLat−preGate), sin(min(ovalLat+preGate, 1))]` 的首末命中，`tMarchStart/tMarchEnd` 外扩一个扫描步长；无命中直接返回。临边视线在壳内可走几千公里而穿过带只有几百公里，48 步覆盖全弦会跨过带 → 帘幕碎成块状段。
  - **幅度**：meander `shift = meander·(0.45·foldStrength + 0.05)`；fold `(noise3(dir·5+off) − 0.5 + 0.5·(High: noise3(dir·11.3+off2) − 0.5)) · foldStrength · 0.7`；第二/三条弧中心 `−0.055` / `+0.050`，幅度 `arc2Fade·0.75` / `arc3Fade·0.6`，宽度 `wMain·0.82` / `wMain·0.72`。
  - **颜色与亮度**：`AuroraColor` 过渡 `smoothstep(0.20,0.40,e)`（绿→蓝紫）与 `smoothstep(0.46,0.68,e)`（蓝紫→粉红）；`kShell = 1.5/thickness`；顶段密度乘 `mix(1.0, 0.78, smoothstep(0.5,1,e))`；早退阈值 `(L.r+L.g+L.b) <= 1.0e-6` 仅用于跳过气透视；日照淡出 `smoothstep(−0.75, 0.10, dot(dirRender, sunDir))`（宽过渡，临边经度压缩下不出现竖直硬切边）。
  - **最高弧（arc3）在 Low 档**：High 的 `AURORA_DETAIL` 只关最高频细节 octave；arc3 仍按 `arc3Fade` 开启（Low 变体主要降为 24 步 / 1 meander octave / 无气透视 / 4 步天空）。
  - **shader 宏**：High `AURORA_MAX_STEPS 48, AURORA_MEANDER_OCT 2, AURORA_DETAIL 1, AURORA_SKY_TRANSMITTANCE 1, SKY_VIEW_STEPS 8`；Low `24, 1, 0, 0, 4`；常量 `AURORA_STEP_SPREAD=2.2, AURORA_TOP_SOFTNESS=0.25, AURORA_DETAIL_START=0.45, AURORA_HIGH_ALT_BOOST=0.25, AURORA_EDGE_CORE=0.25`。
- **差异 5（Viewer 开关与固定机位，已实现）**：
  - `--aurora-view ground|orbit|limb`：固定机位、强制 `flightView=true`、未指定 activity 时 `--aurora-activity 0.85`；**不渲染火箭/尾焰/等离子，且 `!auroraViewActive` 分支隐藏整套 HUD/导航球**；相机每帧按当前 `simTime` 的体固连方向重建（只算一次会随自转漂走/进地）；`near/far` 专用分支（ground near 0.05；orbit/limb `near = max(1, cameraAltitude·0.002)`；far 均为 `planetFar·1.5`，见 `Program.cs`）；glide / `hasLastFrameCamera` 对固定机位关闭。
  - `ground`：`FindAuroraGroundSpot(surface, towardSunBody, profile, weather, now, activity)`：在夜侧磁子午线 −90°..+90° 步 4.5° 上，用 **CPU 移植的 shader 同式噪声**（`AuroraHash3/AuroraNoise3Cpu/AuroraHash2/AuroraNoise2Cpu/AuroraCircleCpu/AuroraCircleFbmCpu/AuroraBandOffsetCpu`，位于 `Program.cs`）算该经度实际偏移 `ribbon = shift + fold` 与本地半宽 `halfWidth`（跳过 `< 0.018`），落点纬度 `= ovalLat_storm + ribbon − halfWidth − latGain100km(26°)`，再 `FindAuroraLandNear` 找陆地、按天气图 coverage（落点 + 朝极向 0.06/0.13 rad）+ 东西 ±0.10 rad 处偏移绝对值惩罚打分取最小；落点在开场算一次、**落地与机位共用**（`auroraGroundSiteBody`）。相机眼高 `RadiusAt + 2 m`，朝磁北切向、**仰角 26°**、`fovY = 1.0 rad`、near 0.05（地面图底部有地平线；视线从 100 km 的绿底穿到 ~300 km 的粉红顶）。
  - `orbit`：高度 **1_700_000 m**，眼磁纬 **0.32**，目标磁纬 **0.82**（夜侧子午线）；`limb`：高度 **1_300_000 m**，眼磁纬 **0.18**，目标方向 `RotateToward(eyeDir, north, horizon·0.92)`，upHint 径向。
  - `--no-aurora`：不提交任何极光体；`auroraViewActive = auroraView is not null && useAurora`，所以与 `--aurora-view` 同用时固定机位关闭、落回普通开场（回归截图里是带火箭与 HUD 的地面白天场景）。
- **验收截图（`artifacts/screenshots/`）**：`aurora-ground.png`（绿底竖光柱 + 右侧蓝紫/粉红帘幕 + 地平线；机位带的左半偏暗是蜿蜒/折叠的自然结果）、`aurora-orbit.png`（1700 km 沿临边/夜侧的三段色彩虹弧带，两端被行星本体遮挡切成物理正确的竖直边）、`aurora-limb.png`（1300 km 临边彩虹弧带，带清晰绿/蓝紫/粉红分层）。对照：`--quality low --aurora-view limb` 正常出图（24 步抖动有细斜纹屏门）；`--no-aurora` + `--aurora-view limb` 回到普通地面开场；普通地面与 `--orbit` 截图无回归（白天极光被日照淡出）。
- **复现命令**：
  - 构建：`dotnet build TSP.slnx -c Release -v q --nologo`（0 错误，11 警告均为既有）。
  - 截图：`src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.exe --aurora-view ground --shot artifacts/screenshots/aurora-ground.png --shot-frame 50 --frames 70 --size 1280x720`（orbit / limb 同理，每次约 10–15 s）。
  - 冒烟：把 `TEMP/TMP` 指向可写目录后 `dotnet run --project tests\TSP.Render.Smoke -c Release --no-build`（`aurora pass:` ok；唯一 FAIL 为既有 USSA76 密度跳变项）。
- **以后可调**：`ActivityFloor`（0 = 允许完全暗的间隙）、`QuietMeanSeconds`、`OvalHalfWidth/TopSpread/FoldStrength`、`Brightness`、三段颜色与过渡位置（`AuroraColor` 的 `colorShift/tip` 两个 smoothstep 基础值）、`RayThreshold/RayGain`。

### 12.2 调整记录 2（2027-01-01）：验收通过后调回自然强度

用户确认极光效果非常好、已验收，要求从“测试期一直拉满”的状态调回自然强度。只动 `AuroraProfile` 三个默认值（不动 shader 外观/噪声/采样）：
- `Brightness` **2.4 → 1.5**（HDR 发光增益；峰值风暴下不再偏亮，谷底依然是暗夜里能读出的淡光）。
- `ActivityFloor` **0.45 → 0.15**（谷底从“主弧 + 第二条弧常开”退成只剩一条主弧的淡底光；第二条弧阈值 0.35、第三条弧 0.60 只在风暴升起后按 `ArcFade` 渐开）。
- `QuietMeanSeconds` **240 → 420**（风暴周期 384 s → 672 s ≈ 11 分钟；峰值强度 `0.65–1.0`、脉冲 25–45 s 不变）。
- `AuroraActivity.Evaluate` 断言复核（独立控制台复跑 `AuroraTests` 同款断言）：`max = 0.901`、`mean = 0.193`（≥ floor 0.15 且在 [0.15, 0.75] 内）、50 ms 最大跳变 `0.0109`，全部通过。
- `--aurora-view` 固定机位：新增 `AuroraViewPhaseSeconds = 40.0` 把检查模式的极光动画相位与落点选位冻结在同一时刻（此前落点用启动墙钟，每次启动可能选到不同子午线，偶尔正好站在一堵巨大的近帘幕下）；同一条命令现在字节级可复现，`--aurora-activity` 仍可临时覆盖风暴强度（默认 0.85）。普通游玩不受影响（仍用墙钟 `now`）。
- 验收截图（相位 40、`--aurora-activity 0.85`）：`aurora-ground.png`（地平线上方居中的绿底→蓝紫→粉红顶帘幕，自然暗）、`aurora-orbit.png`（夜侧断续拱弧）、`aurora-limb.png`（临边多段帘幕）；另用 `--aurora-view limb --aurora-activity 0.15` 目检了谷底状态：只剩沿临边的一条淡主弧，符合“自然强度”。冒烟 `aurora pass:` 仍通过（全套唯一失败仍是既有 USSA76 项）。未提交。

### 12.1 修复记录 1（2027-01-01）：形状太有规律、太方 → 梯度噪声 + 多尺度折叠 + 断裂/撕边/锯齿顶/独立弧

- **用户反馈**：极光太有规律、太方、不随机；形状和边缘应该更不规则。
- **根因**：① 所有噪声是**值噪声**（晶格角点平台，阈值化后呈矩形块/直边）；② 飘带只有两档小幅折叠（`0.45·fold+0.05` / `fold·0.7`）+ 单一慢顶高 → 均匀平行的环带；③ arc2/arc3 是主弧的等比例平行副本 → 三条彩虹条纹；④ 颜色只随高度 `e` → 平行三色带；⑤ 光柱噪声 `zScale 0.55`、无断裂。
- **改动（`ShaderSources.Aurora.cs` / 对应 CPU 落点镜像在 `Program.cs`）**：
  - 噪声原语全部换成**梯度（Perlin）噪声**：`AuroraCellHash(ivec3)`（uint 哈希）+ `AURORA_GRADS[12]` 12 方向表 + `AuroraPerlin/AuroraNoise3(0.5+0.5·raw)/AuroraNoise2=Noise3(z=0)`；`AuroraCircle/AuroraCircleFbm/AuroraCurtainNoise` 接口不变。CPU 端 `AuroraCellHash/AuroraGrad/AuroraPerlinCpu/AuroraNoise3Cpu/AuroraNoise2Cpu/AuroraMixCpu/AuroraSmoothStepCpu` 逐位同式。
  - 主弧：`warpSlow` 域扭曲经度 `lonW = lon + 0.55·warpSlow`；`shiftMain = (CircleFbm(lon,2.2)−0.5)·0.95·foldStrength`；`foldMain = (0.95·fold1 + 0.62·fold2 + 0.34·fold3)·foldStrength`（`dirBody·5.2/12.7/27.0` 三尺度，Low 只有第一档）。
  - 宽度/亮度/断裂：`wNoise`（4.6）、`wBroad`（fbm 3.1 2 oct）、`widthFluc`、`edgeN`（8.5）→ `edgeTear = mix(0.68,1.14)`、`clump`（fbm 4.1 2 oct）→ `gapMain = smoothstep(0.36,0.43,clump)`、`flare = 0.55+1.25·smoothstep(0.25,0.75,clump)`。
  - arc2/arc3 独立：各自 `shift2/3`（fbm 2.6/2.9）、`foldA2/3`（Noise3 7.3/8.4）、`off2/3`（Circle 3.8/4.4 ±0.16/±0.14）、`width2N/3N`、`edge2/3`、`clump2/3`、`gap2=smoothstep(0.40,0.48)`/`gap3=smoothstep(0.44,0.52)`；宽 `(0.48+0.62·width2N)` / `(0.40+0.55·width3N)`。
  - 顶：`ceilN`（fbm 3.3 2 oct）、`ceilSpike`（11.0）、`colN`（`rayScale·9.0`）→ `localTop = mix(1−heightVar,1,ceilN)·mix(0.86,1.12,ceilSpike)·mix(0.70,1.16,smoothstep(0.28,0.72,colN))`；`HeightVariance 0.5→0.72`，`BottomSoftness 0.06→0.14`。
  - 颜色：`AuroraColor(vol,e,colorShift,tip)`：`lo = smoothstep(0.20+0.10·cs, 0.42+0.14·cs, e)`、`hi = smoothstep(0.50+0.14·cs, 0.74+0.14·cs, e)·(0.55+0.45·tip)`，`colorShift=(Circle(lonW,5.3)−0.5)·2`，`tip=smoothstep(0.35,0.80,colN)`。
  - 光柱：`AuroraCurtainNoise(lon,e,warpRay,freq,off,zScale,shear)`——zScale base 1.3→0.45、ray 0.55→0.16、detail 1.1→0.35；`shear=(fbm(lon,2.4)−0.5)·0.08`、`rayWarp=(Circle(lonW,6.0)−0.5)·0.06`；`pattern = saturate(0.5+(pattern−0.5)·2.3)`；默认 `RayThreshold 0.46→0.40`、`RayGain 3.8→4.6`。
  - 积分/合成：High `AURORA_MAX_STEPS 48→64`、`AURORA_STEP_SPREAD 2.2→1.7`（Low 仍 24 步）；交错梯度 jitter（时间相位系数整体调慢以避免 15 s 内高八度换相，列表见代码）；`AuroraCompositeFragment` 改 **5-tap tent**（中心 0.40 + 四邻各 0.15）。中途试过白噪声 jitter（椒盐点）与确定性中点（水平阶梯条纹），均被否。
  - CPU 落点：`AuroraBandOffsetCpu(dir, profile, now, out halfWidthEff, out clump)` 复刻 `warpSlow/shiftMain/foldMain/wNoise/wBroad/widthFluc/clump/edgeTear`；`FindAuroraGroundSpot` 跳过 `clump<0.42` 或有效半宽 `<0.022` 的方向，东西 ±0.10 rad 处同时惩罚偏移与缺口，防止固定机位落在暗缝里。
- **验证**：Release 全量构建 0 错误；冒烟 `aurora pass` ok（仍仅既有 USSA76 失败）；`--aurora-view ground/orbit/limb` 高画质与 `--quality low` 均正常出图，`--no-aurora` 回普通开场。验收截图已更新：`aurora-orbit.png` / `aurora-limb.png` 为沿临边断续、边缘撕裂、顶部呈锯齿光柱的蓝紫-粉红-绿帘幕（多段独立弧、暗缝、单个高光柱突出）；`aurora-ground.png` 为右半屏高耸粉红顶 + 蓝紫中段 + 绿底柱、左侧大暗区（残缺带自然遮挡）；无斜纹/椒盐噪点（5-tap tent + IGN jitter + 柱状噪声）。冒烟新增锁梯度原语存在、禁 `fract(p*0.1031)`/`AuroraHash3`/`AuroraHash2`、锁各新公式串与 5-tap tent。
