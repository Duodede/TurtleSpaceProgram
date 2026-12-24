# 占位零件建模指南（Blender → glTF → GitHub Releases）

`tools/blender/build_parts.py` 是四个占位零件（发动机 / 贮箱 / 控制舱 / 头锥）的**唯一真源**：
几何、UV、贴图、材质都在这里程序化生成，导出的 `.gltf` / `.bin` / 贴图不进主库，而是打包上传
GitHub Releases，由 `data/models/manifest.json` + `scripts\fetch-models.cmd` 拉取并校验。

改模型前请读完本文件；渲染侧/资产侧的架构约定见根目录 `AGENTS.md` §3.2、§3.4，历次修订与踩坑见
`docs/decision-log.md` §34–§38。

---

## 1. 坐标、单位与规格

| 项 | 约定 |
| --- | --- |
| 建模空间 | Blender 里 **+Z 向上**，原点在**底面中心**（z = 0），顶面 z = height；导出 glTF 时 Blender 自动转成 Y-up（游戏里堆叠轴 = +Y，原点在底面中心） |
| 单位 | 米（1 Blender 单位 = 1 m） |
| 堆叠 | `RenderExtract` 用 `PartInstance.BaseOffset` 把零件沿 +Y 堆起来，模型自身不许带堆叠偏移 |
| 零件 ID | 文件名、glTF 节点名、`manifest.json` 的 `partId` 都以 `PartDefinition.Id` 为准 |

四件规格（`UV_BOUNDS` 与 `PartDefinition` 一致，改尺寸三处都要同步）：

| 零件 | 高 | 包络半径 | 备注 |
| --- | --- | --- | --- |
| `tsp-engine-3m` | 2.40 | 1.20（喷口） | 喷口出口 r=1.20（⌀2.4）、喉部 r=0.40 → 扩张比 **9.0**；顶部 r≈0.58–0.60 |
| `tsp-tank-3m` | 6.00 | 1.50 | 光滑白漆圆柱 + 橙色色带；**无整圈横向加强筋**；z=2.70–3.30 箱间段有 2 道框环 + 16 条竖向加强筋；+X 侧外置降液管（法兰/进出口/卡箍） |
| `tsp-control-3m` | 1.20 | 1.50 | 扁平设备舱；**顶底盖半径 1.36**，所以 `UV_BOUNDS` 第二项是 1.36 而不是 1.50 |
| `tsp-nose-3m` | 3.60 | 1.50 | 切线卵形头锥/整流罩：底裙 r=1.50 + 卵形曲线收尖；底盖半径 1.50 配安装法兰端盖贴图；深色分离环/检修口/金属防热尖帽 |

- **不得超出半径/高度包络**：碰撞、质量、装配都在 `TSP.Core.PartDefinition`（直径/长度），模型只是外观占位。
  冒烟检查 `VerifyLocalModels()` 会验高度（±0.08 m）、底面 y≈0（±0.05 m）、最大半径（±0.06 m）。
- 允许硬件（螺栓/小凸起）超出几毫米，但要留在上面容差内。
- 发动机喷管是**开口倒锥壳**（内外双层壁），不要给喷口加封口板——点火时由 Viewer 的自发光内钟罩
  `BuildEngineGlowMesh` 填亮，加了封口会挡住它。

### 尺寸联动（改发动机几何必看）

喷管轮廓 `engine_bell_radius(z)` 是建模与尾焰共享的契约：

- `src/TSP.Viewer/RenderExtract.cs`：`VesselPlumeExitRadius`（= 1.20）、`VesselNozzleAreaRatio`（= 9.0，
  写进 `plume.Nozzle.AreaRatio`，影响出口马赫/压力/激波胞间距）、`EngineBellRadius`（内壁辉光网格，内缩 60 mm）；
- `tests/TSP.Render.Smoke/GltfImporterChecks.cs` 里发动机期望半径（1.2）；
- `docs/decision-log.md` / `AGENTS.md` 的槽位与版本号说明。

只改 Blender 不改这些点，尾焰就会属于“另一个喷管”。

---

## 2. 几何规则

- **主体用回转体**：`lathe(name, profile, segments, material)` 绕 Z 转闭合剖面（`(radius, z)` 列表，半径 0 的点
  自动变极点）。小硬件用 `make_cylinder / make_cone / make_torus / make_box`。
- `body` 与 `accent` 分开 `join_objects`（`bevel=0.012` / `0.008`，倒角在 join 后加）；每个零件导出 2–3 个子网格：
  `body`（带 body 贴图）、`caps`（贮箱/控制舱/头锥，端盖贴图）、`accent`（无贴图深色金属）。
  渲染器每零件最多 4 个子网格（`RenderExtract.MaxSubmeshesPerPart`）。
- **平滑着色**：导出前必须对 body 和 accent 调 `smooth_by_angle(35°)`（`bpy.ops.object.shade_smooth_by_angle`）。
  曲面（钟形、圆柱、圆环）法线连续平滑；倒角/法兰/端面靠 >35° 夹角保留硬边。只靠平面着色 + 低分段会出现
  明显的“多边形棱柱棱角”（models-v1 踩过）。
- **分段数底线**：回转体/圆柱 ≥ 64 圆周段（发动机钟形 72 段 × 24 环，圆环 64×12，小圆柱 24–32，舱门 36）。
  不要为了省面数退回 16–32 段；单件也就一两千三角面，GTX 1050 无压力。
- 材质 `use_backface_culling = True`（单面，从外侧看逆时针，glTF `doubleSided=false`）。游戏绕序约定见
  `docs/adr/0005-winding-and-normal-map-conventions.md`；别开双面。

---

## 3. UV 规则（最常见、最贵的坑）

### 3.1 body：绕轴一致的柱面投影，禁止 smart_project

`project_body_uv(obj, height, radius)` 是 body 唯一的 UV 方式：

- 侧壁面：`u = 面中心角/2π + 相对角/2π + 0.5`（同面内按面中心角相对展开，跨接缝不撕裂），**v = z / height**；
- 近水平面（`|normal.z| > 0.8`）：按 XY 平面投影到 0..1 圆（以 `radius` 归一）。
- 后果：**body 贴图必须按“u 绕周、v 沿高度”设计**——横向色带 = 常数 v 的一整行，纵向面板缝 = 常数 u 的列。
  同一张 512² 图在贮箱（6 m）上被拉 6 m、在控制舱（1.2 m）上被压 1.2 m，设计图案要按各零件高度定坐标。
- 用 Blender 默认的 `smart_project`（乱岛）会让每段条带/接缝各取贴图的一小片，游戏里看起来贴图被切碎错位
  （models-v2 踩过，已改 models-v3）。
- 贴图方向：PNG 第 0 行（顶部）对应 `v = 1` → 零件顶端 `z = height`；第 511 行对应 `z = 0`。
  Blender 贴图坐标 v 从底往上，glTF 导出器自动写 `1 - v`，**不要在脚本里手动翻转**。

### 3.2 顶/底盖：专用径向贴图 + 独立 `caps` 材质

**端盖不能复用 body 的绕周贴图**——平面投影后看到的只会是侧壁的面板/色带，不像端盖（models-v3 踩过）。

- `make_cap_maps(part_id)` 生成 512² 径向构图的端盖 PBR 三图（设计在单位圆里，UV 用 `project_body_uv`
  对水平面做的 0..1 平面投影，正圆内接贴图）：
  - 贮箱：白漆 + 8 条径向瓣缝 + 两道环焊缝 + 中心加注口（暗金属口 + 口环 + 8 螺栓）+ 外圈 24 螺栓 + 钢质外环；
  - 控制舱：蓝灰设备甲板 + 中心舱盖（十字/同心槽 + 12 螺栓圈）+ 4 条径向甲板缝 + 4 个暗色检修口 + 黄黑警示环 + 钢圈；
  - 头锥：底盖安装法兰盘——陶瓷底板 + 8 条径向瓣缝 + 环向加强线 + 中心暗色堵盖/口环（各 8 螺栓）+ 外圈 16 螺栓 + 钢质外环。
- `make_cap_material` 生成 `<part>_caps` 材质（第 3 套 3 张 PNG）；导出前 `assign_cap_material(body, cap_mat, height)`
  按 `|normal.z| > 0.8 且 |z| ≤ 0.03 或 |z - height| ≤ 0.03` 把平盖面分到 caps 材质槽
  （贮箱 432 面、控制舱 288 面）。
- `UV_BOUNDS[part_id]` 的第二项（radius）必须 ≥ 端盖外径，否则平面投影会超出 0..1 把贴图裁掉/拉伸；
  控制舱端盖 1.36 m 就是为此把 `UV_BOUNDS` 从 1.50 改成 1.36；头锥底盖 r=1.50 与 UBounds 一致。
- 发动机不参与 caps（顶部/喉部是内部喉罩，保持 body 材质）。
- 贮箱 body 贴图只保留纵向面板缝（常数 u）和色带/箱间段色带，不要画横向焊缝/铆钉行，否则光滑筒体上会出现假横向加强筋；箱间段色带行 232–280 对应 z=2.70–3.30，与几何框环/竖筋对齐。
- accent 无贴图，`smart_uv` 即可（仍需 UV 层，供切线生成）。

---

## 4. 贴图生成与材质

- 512²、纯 numpy 程序化（`smooth_noise` 值噪声，无外部依赖），每件固定 seed，**重跑必须逐字节可复现**。
- 文件命名：`<part>_albedo.png / _normal.png / _orm.png`，端盖 `<part>_cap_albedo.png / _cap_normal.png / _cap_orm.png`。
- **ORM 通道**（glTF 约定）：`R = AO`、`G = Roughness`、`B = Metallic`。引擎片元着色器
  （`ShaderSources.cs`）只乘 `packed.g`（粗糙度）和 `packed.b`（金属度），`R` 目前不采样（留给将来/外部工具）。
  别把粗糙度/金属度换到别的通道，也别把金属度/粗糙度 bake 进 albedo。
- 法线图由高度场 `normal_from_height` 生成，材质里 `Normal Map` 节点 `Strength = 1.0`。
- 材质接线（`build_pbr_material`）：
  - albedo → Base Color（sRGB，保持图片 `colorspace_settings` 默认 sRGB）；
  - normal → Normal Map → Normal（图片必须设 `Non-Color`）；
  - ORM → Separate Color → Green→Roughness、Blue→Metallic（图片必须设 `Non-Color`）。
- `GltfImporter` 按材质槽判定 sRGB（基础色 sRGB，法线/ORM 线性），所以别把非颜色图接到基础色槽。
- glTF 导出参数固定：`export_format="GLTF_SEPARATE"`、`use_selection=True`、`export_apply=True`、
  `export_tangents=True`、`export_texcoords=True`、`export_normals=True`、`export_materials="EXPORT"`。
  Blender 5.3 只支持 GLTF_SEPARATE / GLB；用户要求沿用仓库原有 glTF 格式，**不要改 GLB 或另写加载器**。
- 贴图槽预算：引擎渲染器 `MaxTextures = 48`。Tulth 占 27；发动机 3（body）、贮箱 6、控制舱 6、头锥 6 → 共 **48/48**（已满，再加贴图前必须扩槽或合并）。
  新增带贴图零件/材质前先算槽位；超过 48 会被截断，且多一张图会把后面所有材质下标错位。新零件还要
  检查 `MaxSubmeshesPerPart`（4）。

---

## 5. 构建、打包、发布、校验

```bash
# 1) 生成模型（Blender 5.3，路径按本机；_scratch 已 gitignore）
"/d/Blender/blender.exe" --background --factory-startup --python tools/blender/build_parts.py -- _scratch/models_out --blend-dir _scratch/models_src
# 控制台应打印 EXPORTED、CAPS <part>: N faces...

# 2) 打包：每件 zip 内为 <part>/ 目录，deflate level 9；写 data/models/manifest.json
#    （字段：schema/release/dest/models[partId, entry, archive, url, sha256, bytes, files[path,sha256,bytes]]）
# 3) 发布：在 GitHub 建 tag models-vN 的 Release，上传四个 zip；manifest.release 与 url 里的 tag 必须同号
# 4) 本机拉取校验
dotnet tools/TSP.Assets/bin/Release/net10.0/TSP.Assets.dll fetch
dotnet tools/TSP.Assets/bin/Release/net10.0/TSP.Assets.dll verify

# 5) 构建 + 冒烟（VerifyLocalModels 会校验已拉取模型的尺寸/贴图数/sRGB 数）
dotnet build TSP.slnx -c Release
dotnet tests/TSP.Render.Smoke/bin/Release/net10.0/TSP.Render.Smoke.dll   # 期望 SMOKE PASS
```

游戏内目检（本机沙箱里直接跑 `TSP.Viewer.exe` 可能以退出码 5 被拒，用 `dotnet ...dll` 可正常开窗）：

```bash
dotnet src/TSP.Viewer/bin/Release/net10.0/TSP.Viewer.dll --orbit --burn 30 --yaw 3.1416 --distance 20 --shot artifacts/screenshots/x.png --shot-frame 100
# yaw 0 / 3.1416 = 两侧侧视（较长船体用 distance 20–23）；yaw 1.5708 = 正对喷口；yaw 4.7124 = 正前方看头锥/控制舱
# --pitch 1.35 --distance 12 = 地面俯视（看顶盖/船体上方）
```

- 改了几何尺寸（高/半径）或贴图数量，**必须同步更新** `tests/TSP.Render.Smoke/GltfImporterChecks.cs`
  的 `expected` 表（高度、半径、贴图数、sRGB 数）与 `AGENTS.md` 的槽位/版本号。
- 发布后把 `models-vN` 写进 `data/models/manifest.json`（入库），并在 `docs/decision-log.md` 追加一节。
- 资产入库禁令：`.gltf` / `.bin` / 模型 PNG / `.blend` 都不进 git（`.gitignore` 已挡），主库只多了
  `manifest.json` 和 `tools/blender/build_parts.py`。临时预览脚本（`_scratch/render_preview.py`、
  `_scratch/render_caps.py`）不入库。
- 模型全量重发才新建 Release tag；只改代码不改资产不必发版。

---

## 6. 踩过的坑（速查）

| 症状 | 原因 | 规则 |
| --- | --- | --- |
| 游戏里贴图被切碎/条带错位 | body 用 `smart_project` 乱岛 | 只用 `project_body_uv`（u 绕周连续、v=z/height） |
| 零件表面有明显棱柱棱角 | 平面着色 + 分段低 | `smooth_by_angle(35°)` + 回转体 ≥64 段 |
| 顶/底盖显示成侧壁图案 | 端盖复用绕周 body 贴图 | 专用 `make_cap_maps` + `assign_cap_material` 分材质 |
| 改了发动机喷口后尾焰变怪 | 尾焰出口半径/扩张比/内壁辉光网格没跟着改 | 同步 `RenderExtract` 的 `VesselPlumeExitRadius`、`VesselNozzleAreaRatio`、`EngineBellRadius` 及冒烟期望 |
| 端盖贴图被裁一圈或拉伸 | `UV_BOUNDS` 半径 ≠ 端盖外径 | 两处一起改 |
| 游戏里模型全黑/发灰 | 贴图槽不够被截断，或把 Linear 图接到 Base Color | 先算 48 槽预算；非颜色图设 `Non-Color` |
| 尾焰端视看不到亮光 | Waterfall 四层都是空心锥壳，亮芯成细环被喷管挡住 | 由 Viewer 自发光内钟罩 + 喷口加色粒子补亮；**这组亮度是调好的第一版，别随意调低**（详见 `AGENTS.md` 尾焰条目） |
| 面板/零件意外双面 | 没关 `use_backface_culling` | 材质统一单面，绕序朝外 |
| GUI 启动被拒（退出码 5） | 沙箱拦截 `.exe` apphost | 用 `dotnet src/TSP.Viewer/bin/Release/net10.0/TSP.Viewer.dll ...` |
