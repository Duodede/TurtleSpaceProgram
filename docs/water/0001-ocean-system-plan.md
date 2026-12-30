# 星球水系统计划（海面 Ocean Surface）

状态：**已实施（2026-12-30）**。P0–P3、P5 与 P4 的岸线泡沫 / High-Low 降档已落地，详见 `AGENTS.md` §3.11 与
`docs/decision-log.md` §53。落地差异：
- 波法线改成黄金角扇形方向 + 非谐波波数比（1.56）+ 双余弦相位扭曲 + 扩散关系（第一版等比倍频出现规则点阵涟漪，已改）；
- `SkyPrelude` 采样步数加 `#ifndef SKY_VIEW_STEPS`（Low 用 8 步、High 24 步），海面着色器自带 `OceanEclipse`（不 include PBR 头）；
- 画面验证截图在 `artifacts/screenshots/ocean-*.png`（轨道俯视 / 200 km 侧视 / 3 km 海岸 / inspect 掩码 / 夜面 / `--quality low`）。
- 未做：船影投影到海面、水下相机/浮力（按约定以后再做）。

## 1. 目标与现状

**目标**：把"蓝色画在贴图上"改成"海底是岩石、海面是独立球面"：

- 星球地表（地形 + 贴图）只负责**地形、海底、海冰**：海平面以下一律是灰色岩石海底，不再有海水的蓝/青配色，
  水下也有正常的坡度法线与岩石粗糙度。
- **海面是单独的一层球面**，半径 = 海平面 = `TerrainSurface.MeanRadius`（`ElevationFromRaw(raw == SeaLevel) == 0`）。
  海面自己着色：波浪、天空/太阳反射、日光辉光、水体散射与吸收、折射（浅水看得见海底，深水渐变到深蓝）。
- 海岸线/湖泊**不需要额外掩码**：地形几何本来就在海平面上下起伏（`ElevationFromRaw` 对 `raw < SeaLevel`
  返回负高度直到 `-SeaDepth`），海面球与海底深度的前后关系天然决定"哪里是水、哪里是岸"。
- **海冰算陆地**：极地海冰不是海面层画出来的，而是在地形高度生成阶段就把冰盖抬到海平面（≥ 稍高于海平面），
  冰面是白色陆地，海面不会画到冰上，船可以落在冰上，远距掩码也自然把它当陆地。
- 本期**只做视觉**：**浮力、落水、水花、水下相机以后再做**（船仍与地形碰撞；浪高函数预留成 Core 纯函数，方便以后接浮力）。

**现状（要改的地方）**：

| 位置 | 现状 |
| --- | --- |
| `TSP.Core/Terrain/TerrainAssets.cs` | 类地高度场 `GeneratorVersion = 10`，极地海冰只是贴图颜色（`TerrainTextureAssets` 里把水涂白），几何仍是海平面以下；海底的颜色在生成阶段也是蓝色系 |
| `TSP.Core/Terrain/TerrainTextureAssets.cs` `WaterAlbedo()` | 海平面以下的贴图涂成深度渐变的青绿→深蓝 + 极地海冰；水下法线强制平坦、粗糙度 0.07（像水面反光）；`GeneratorVersion = 23`，8K 贴图落盘在 `data/terrain/<body>/`（不入库） |
| `TerrainSurface.ColorAt()` 兜底 | 海是 `(0.10, 0.22, 0.36)` 蓝 |
| `TSP.Render` | 没有任何水体/海面概念；`Scene` 无字段 |
| `TSP.Viewer/RenderExtract.cs` | 只注册天体底球（半径 × `BodyInflation` 1.002）和地形 patch；远距（>1.5R）不画地形壳，只画贴图底球 |
| 纹理槽 | 81/96，已用满大半；新通道尽量别再占槽 |

Tulth 参数：半径 ≈ 2914 km，`SeaLevel = 0.50`，`MaxElevation = 8000 m`，`SeaDepth = 6000 m`；
高度图 4096 宽（~4.5 km/纹素），地表贴图 8192×4096（赤道 ~2.2 km/纹素）。

## 2. 参考：KSP 与同类太空游戏的海面是怎么做的

| 来源 | 做法 | 对 TSP 的启示 |
| --- | --- | --- |
| **KSP 本体**（`CelestialBody` 的 `ocean` / `oceanFog*` / `oceanSkyColor*` / `oceanSun*` 参数、`PQS`） | 地形是 PQS 四叉树；**海面是另一层球面网格**，海平面高度 = 地形网格的海平面偏移；海洋区域写在星球颜色贴图的 alpha 通道（Kopernicus 文档：`alpha 1.0 = ocean`）；着色 = 滚动法线贴图波浪 + 天空色按视角混合 + 太阳高光 + 按水深的雾色（`oceanFogDensityStart/End`、`oceanFogPQSDepth` 近似深度吸收）。**没有真实的折射/水下可见性**。 | "海面是独立球面、海洋靠掩码/位置判定、用深度做颜色渐变"是 KSP 式的路子；我们额外要补的正是**折射**（透过浅水看见海底）。 |
| **Scatterer**（KSP 最出名的海洋/大气 mod，取代原版海面） | 替换原版 Ocean shader：**FFT（Tessendorf 频谱）海面**（可调 Fourier 网格 64/128/256）生成位移与法线；天空反射；海面接收阴影；**屏幕空间抓取场景色 + 深度做折射和按深度吸收**；泡沫；水下焦散/光柱/变暗；波浪与船只交互（异步 GPU 回读）；低配可关泡沫、关折射、降网格。"最吃性能的功能之一"。 | 屏幕空间折射采样 + 深度吸收是业界标准做法；**画质分档要能开关折射/泡沫**；海面压力大，全屏 pass 要控制开销。 |
| **Crest**（Unity 海洋方案）与 **Nature's Fury**（KSP FFT 海洋 mod，参考 Crest） | 着色器 grab 场景色与深度：`seaDepth = sceneDepth − pixelDepth` 决定散射色与折射强度；反射在物体交界处用深度差淡出；泡沫由波面雅可比生成。 | 我们的"每像素从深度算水深 → 吸收 + 散射色 → 折射偏移采样"就是同一套公式；岸线交界也用深度软化。 |
| **SpaceEngine**（`Creating a planet` 手册、`3D water` 选项） | 行星是分层球面：`Surface` 层 + 独立 `Ocean` 层（自己的贴图/凹凸/高光），海洋层就是一颗球；`3D water` = 海面是**动态动画层 + 水下雾**；颜色贴图 alpha 作为水/冰高光掩码。 | "行星 = 固体层 + 海洋层"的分层模型与我们的方案一致；远处靠高光/颜色表现海面，近处才有波浪与水下效果。 |
| **Michelic & Kenzel, CESCG 2019**《Real-Time Rendering of Procedurally Generated Planets》 | 海面 = 投影网格 + 曲面细分 + **球面 Gerstner 波**顶点位移；着色含水下地形（折射/水下颜色）与大气反射或 SSR；地形与海面共享世界位置和深度。 | 几何波浪需要一层随相机细分的网格（还有 LOD 接缝、曲面球上的 Gerstner 法线）。我们的全屏解析球不走这条路：**首版只做法线级波浪**，几何位移留作以后低空可见的增强项。 |
| **Tessendorf / GPU Gems 1 Ch.1**（海面模拟与着色教科书） | 多正弦/Gerstner 叠加出高度与法线；反射用天空环境，折射按 Snell；水体颜色 = 按吸收系数 `exp(-σ·d)` 过滤的折射光 + 体散射光（品红/红色先被吸收）。 | 水体吸收/散射色板直接用这套物理公式；波法线用多倍频叠加（首版不用 FFT，省 compute 与纹理槽）。 |

结论：**"独立海面球 + 按深度/掩码裁海岸 + 屏幕空间折射 + 深度吸收 + 天空反射"是 KSP 系（Scatterer）与主流海洋实现的共同骨架，我们的方案与之吻合**；
和它们的主要差别只在于：用**每个像素解析求交的球面**代替几何网格（省掉海面网格与 LOD），所以首版波浪是法线级的。

## 3. 数据层（TSP.Core）：海底化 + 海冰变陆地

只改 `TerrainAssets` / `TerrainTextureAssets` 的生成，原则是**让高度图、着色、掩码三处口径一致**，碰撞/海岸搜索/玩法随之自动正确。

1. **海冰抬成陆地（`TerrainAssets` 类地高度生成）**：
   在生成 raw 高度时，极地冰盖区（沿用现有极地噪声边缘，约 |lat| > 82°）把 raw **钳到 `SeaLevel` 以上一个小余量**
   （如 +0.002 raw ≈ +16 m 量级的平台，边缘带噪声），而不是像现在只是在贴图上涂白。
   这样：冰盖 = 海平面以上的地形 → 自动是陆地配色（现有 `LandAlbedo` 的极地雪白项）、自动接碰撞、海面球在冰上被深度挡住、
   远距陆地/海洋掩码也判定为陆地。`TerrainAssets.GeneratorVersion` 10 → **11**。
   （水下颜色的 Core 色图也一并从蓝改成灰，避免 `ColorMap` / 兜底路径留下蓝海。）
2. **`WaterAlbedo` → `SeabedAlbedo`（`TerrainTextureAssets`）**：按水深分层级的**岩灰**色板，例如
   浅水陆架 = 浅灰砂砾 `(≈0.42, 0.41, 0.39)`，中等深度 = 中灰岩 `(≈0.30, 0.29, 0.28)`，
   深海盆 = 暗玄武岩灰 `(≈0.16, 0.16, 0.17)`；保留 `mottleLarge/mottleMid/ripple` 的明暗扰动（去掉蓝/青色偏）；
   贴图里不再画海冰（海冰已是陆地的白色雪面）。
3. **水下法线/粗糙度**：取消"水下 = 平坦法线 + 粗糙度 0.07"的特例，与陆地一样按坡度求法线、给 0.85–0.95 的岩石粗糙度。
   （岸线抗锯齿的 `BuildCoastalCoverage` / `ShorelineLandFraction` 可保留，用来平滑海底灰↔陆地色的过渡。）
4. **海洋掩码通道**：`planet-surface.png` 的 **B 通道（metallic，当前恒 0）** 写入 `raw < SeaLevel ? 255 : 0`（海冰已抬到陆地，不在此列）。
   材质 `Metallic = 0`，PBR 金属度不受影响；远距/地图视图的海面用这个通道区分海陆（见 §4.4），**不新增纹理槽**。
5. **`TerrainSurface.ColorAt` 兜底**：海改中性灰。
6. `TerrainTextureAssets.GeneratorVersion` 23 → **24**（两个版本号都要 bump，旧缓存自动重建；启动时多花几秒生成 8K 贴图）。
7. 测试 `TerrainTextureAssetsTests` / `TerrainStyleTests`：替换"water is flat/glossy"断言，改为
   海底 texel 近中性灰（R≈G≈B）、越深越暗、水下法线不恒平、表面图 B 通道 = 海洋掩码、极地冰盖区高度 ≥ 海平面且归为陆地。

## 4. 渲染层（TSP.Render）：全屏解析海面

### 4.1 做法选择：全屏解析球（推荐）

新增一个**全屏 fragment pass**（与现有大气 pass `RecordAtmospherePass` 同构），每像素做**相机射线 × 海平面球**解析求交：

- **不用几何球/海面网格**：不需要新的网格、LOD 状态、patch 缓存（KSP/CESCG 走几何网格要额外付这些代价）；
  球面几何是精确的（没有 100 m 级弦高误差）；1.5R 以内/以外、地图视图、轨道视图同一套代码；
  避开了星球尺度下深度精度与 `BodyInflation` 的坑。
- 代价：只有法线级波浪（不做顶点位移）。海浪波长 10–100 m、振幅厘米到米级，除贴海悬停外看不出几何位移，首版不做
  （见 §9 以后可加：低空海面 patch + 球面 Gerstner 顶点位移，参考 CESCG 2019）。

**接入点**：`VulkanRenderer.DrawFrame` 里放在
`RecordAtmospherePass → RecordOceanPass（新） → RecordParticlePass` 之间。理由：

- 大气 pass 之后：海面折射采样的是**已经带了气透视**的不透明场景颜色（`_hdrResolve`），海面自身再叠一次同一套
  `SkyAtmosphereScattering`（相机→海面交点距离），与大气/地形口径一致；
- 粒子/线/透明/SSR 之后才画：尾焰、舰船玻璃、轨道线叠在海面之上，现有顺序不变。

### 4.2 每像素流程（`ShaderSources.Ocean.cs` 新增，复用 `SkyPrelude` + `Frame` 常量）

1. 从 `frame.cameraForward/Right/Up` + `tanHalfFov` 求视线方向；对 `Scene.WaterSurfaces[i]` 的
   （渲染空间球心 `Center`，半径 `Radius`）做射线-球求交，取近交点 `tHit`。没打到或相机在球内 → 直接 `discard`。
2. **遮挡**：用与大气 pass 相同的深度回读（MSAA 取 4 个采样的 `max`，reversed-Z 越大越近）重建场景距离 `tScene`；
   `tScene < tHit`（岸/山/冰盖/船在前面）→ `discard`。交界处用 1–2 px 的深度差 `smoothstep` 软化海岸线（Crest 同法）。
3. **波浪法线**：以交点球面切平面（东/北基，由径向解析构造）上的多倍频方向波叠加（风驱动，带风向/波速/choppiness，
   叠加出高度梯度），用 `Scene.WaterTime` 动画；按像素足迹（`tHit × pixelAngle / cos(view)`）淡掉高频倍频，抗闪烁；
   浅水区（见 4）波幅衰减。
4. **水体深度**：`waterDepth ≈ tScene − tHit`（沿视线，够用；与 Crest 的 `sceneZ − pixelZ` 同义）。
5. **着色**（线性 HDR）：
   - Fresnel（Schlick，F0 = 0.02，粗糙度由波面坡度方差给）；
   - 反射：`SkyAtmosphereScattering(reflectDir, …)`（交点处、局部天顶 = 当地径向；`SkyDensityScale = 0` 时只有星空/背景）；
     方向光（太阳）用 GGX 高光 + `PlanetEclipse` / 当地太阳高度（夜里海面变暗，不能靠烘焙 IBL）；
   - 折射：把视线按法线折射（Snell，n = 1.333）后做屏幕空间偏移采样 `_hdrResolve`（与透明 pass 同一个套路），
     偏移量随水深/坡度缩放；采样点的重建深度不满足"在水面后面"就退回不偏移采样；
   - 吸收与散射：透射率 `exp(-σ·path)`（σ 红 > 绿 > 蓝，浅水剩红→绿→蓝逐级吸收，自然出浅滩青绿、深海深蓝）
     × 折射采到的海底色 + `(1 − 透射率)` × 水体散射色（散射色乘当地日光）；
   - 最后沿 `tHit` 套一次 `SkyAtmosphereScattering`（透射×海面色 + 散射），与大气 pass 同口径。
6. 输出：**直接覆盖** `_hdrColorImage` 工作 HDR 的该像素（非海面像素 `discard`，不动大气结果）。
   渲染目标 `LoadOp.Load`、无混合。

### 4.3 MSAA 与格式

- 场景 pass 结束后 `_hdrResolve` 是单采样的（MSAA 已 resolve），大气 pass 写 `_hdrColorImage` 也是单采样；
  海面 pass 与大气 pass 一样是单采样全屏 pass（读 `_hdrResolve` + `_depthImage`，写 `_hdrColorImage`，`LoadOp.Load`），
  不需要新附件、不需要新的采样数变体。海岸线是 1 px 级的硬边 + `smoothstep` 软化（无 MSAA shoreline，已知取舍，与 Scatterer 一样）。

### 4.4 远距/地图视图：掩码模式

远距简化（相机离地 > 1.5R）和地图视图里画的是**膨胀 1.002 的底球**（比海平面高约 5.8 km），
深度比较永远判"海面在后面"→ 海面全部被挡。所以海面参数带一个 `UseMask` 开关（提取层用现有
`terrainFarSimplified` 同一个迟滞状态填）：

- 近距飞行视图：`UseMask = false`，靠深度比较裁海岸线（贴图掩码太粗，~2 km/纹素）。
- 远距/地图视图：`UseMask = true`，用 §3.4 的海洋掩码（`surface` 贴图 B 通道，按交点球面方向求等距圆柱 uv，
  与 PBR 球面映射同口径）裁剪陆地（海冰已是陆地，自然被裁掉）。地图视图 `Sky = None` 时反射色 = `Scene.Background`，
  深海色 + 日光高光仍然成立。

### 4.5 Scene / 渲染器 API

`Scene` 新增（渲染器只认几何与参数，不认"行星"）：

```csharp
public const int MaxWaterSurfaces = 2;
public WaterSurface[] WaterSurfaces { get; set; } = new WaterSurface[MaxWaterSurfaces];
public int WaterSurfaceCount { get; set; }

public struct WaterSurface
{
    public float3 Center;          // 渲染空间球心
    public float Radius;           // 海平面半径（m）
    public float WaveScale;        // 主波长（m）
    public float WaveAmplitude;    // 法线扰动强度
    public float WaveSpeed;
    public float2 WindDirection;   // 交点切平面上的风向（东/北）
    public float3 DeepColor;       // 水体散射色
    public float3 Absorption;      // 每米吸收系数（RGB）
    public int MaskTexture;        // terrain surface 贴图的纹理表下标，-1 = 无（近距不用）
    public float UseMask;          // 0 = 深度裁剪，1 = 掩码裁剪
    public float FoamStrength;     // 岸线泡沫（P4 可选）
}
```

`VulkanRenderer`：`CreateOceanPipeline`（与 `_atmospherePipeline` 同构：无顶点输入的全屏三角形、无深度附件、
`_pipelineLayout`；着色器从 `_descriptorSet` 读 `sceneColor`/`sceneDepth`/`materialTextures[]`，+ 一组 water push 常量），
`RecordOceanPass` 在 `DrawFrame` 里按上面位置调用；`WaterSurfaceCount == 0` 时整段跳过（Tunar/Tolar 不注册）。

## 5. 提取层（TSP.Viewer）

- `RenderExtract`：`RegisterBodies` 时为 `surface.HasSea` 的天体记下海平面半径（`MeanRadius`）；每帧在建完天体/地形后，
  往 `Scene.WaterSurfaces` 写一条（球心 = `ToLocal(bodyCenter, eye, frameRotation)`，半径 = `MeanRadius`，
  `UseMask = terrainFarNow || !flightView`）。`WaterTime` 跟 `PlumeTime` 一样由墙钟推进（高时间加速时按比例放慢）。
- 地图视图同样写（`UseMask = 1`）。
- 其余（岸线搜索、地形 LOD、碰撞、`Vessel`）**不动**。

## 6. 画质档位

参考 Scatterer 的开关清单（低配关泡沫/关折射、降网格）：

| 项 | High | Low（GTX 1050 / Iris Xe） |
| --- | --- | --- |
| 波浪倍频 | 5–6 | 3 |
| 反射天空 | `SkyAtmosphereScattering` 全步数 | 简化（低步数/渐变近似） |
| 折射采样 | 1–2 次 + 深度校验 | 1 次，不做深度校验（或关） |
| 岸线泡沫 | 开 | 关 |

## 7. 阶段与验收

1. **P0 海底化 + 海冰陆地化（Core）**：`SeabedAlbedo`、水下法线/粗糙度、海冰在高度生成阶段抬到海平面以上、
   海洋掩码通道、`TerrainAssets.GeneratorVersion 10→11`、`TerrainTextureAssets.GeneratorVersion 23→24`、测试更新。
   验收：`dotnet test` 全过；无海面时星球是灰海底 + 白色极地冰盖截图；Tulth 海岸搜索/碰撞等既有测试不受影响。
2. **P1 海面 pass 基础**：`Scene.WaterSurfaces`、`WaterSurface`、`CreateOceanPipeline` / `RecordOceanPass`、
   解析球求交、深度遮挡、Fresnel 天空反射 + 深海色 + 日光高光、远距/地图掩码模式。验收：轨道 / 低空 / 岸边 / 夜景截图；
   冒烟测试（管线创建、push 常量对齐、`WaterSurfaceCount = 0` 不画）。
3. **P2 波浪**：多倍频解析波法线、像素足迹淡出、时间动画、风向/波速参数。验收：低空连续帧无闪烁、无条纹走样。
4. **P3 折射与吸收**：屏幕空间折射采样、`exp(-σ·d)` 吸收 + 散射色、浅滩青绿→深海深蓝；船体在水面上方不误采。验收：浅水能看见海底与地形细节、深海不透、海岸线连续、海冰上没有海面。
5. **P4 细化（可选）**：岸边泡沫、船影投到海面、高时间加速处理、High/Low 帧时间实测。
6. **P5 收尾**：`AGENTS.md` 新增水系统小节、`decision-log` 记录、全量 `dotnet test` + 冒烟 + 最终截图。

## 8. 默认决定（已确认 / 待确认）

- **海面做法**：全屏解析球面 pass（参考 KSP/Scatterer/SpaceEngine 的"独立海面层 + 深度裁边 + 屏幕空间折射"），
  波浪只做法线扰动；首版不做几何位移海面网格。
- **海底贴图**：灰色岩石 + 按水深调明暗，去掉贴图里的蓝色；海洋掩码写在 surface 贴图 B 通道（不新增纹理槽）。
- **海冰 = 陆地**：在高度生成阶段把极地冰盖抬到海平面以上，冰面按陆地着色（雪白），海面不画在冰上，船可落在冰上。
- **远距/地图视图**：海面用掩码模式（轨道与地图上能看到蓝色海洋）；近距用深度模式。
- **浮力/落水/水花/水下相机**：以后再做；本期纯视觉（船落水会继续沉到海底）。

## 9. 以后可加（不在本期）

- 浮力/落水/溅水、水下相机与水下雾（Scatterer 的 underwater 部分）；波高做成 Core 纯函数供物理复用。
- 几何位移波浪：低空海面 patch + 球面 Gerstner 顶点位移（CESCG 2019 路线），或 FFT 频谱海面（Scatterer / Tessendorf）。
- 水下焦散、水下光柱、海面接收舰船阴影（Scatterer 有 shadowsOnOcean）。
