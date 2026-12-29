# 占位零件建模指南（Blender MCP → glTF → GitHub Releases）

## 建模流程规范（硬性，2026-12-29 起）

1. **一律用 Blender MCP 建模**：所有零件的新建与修改都在运行中的 Blender 5.3 里通过 blender-mcp
   （`blender-mcp-cli call execute_blender_code`，用 bpy / bmesh / 材质 / UV 工具）完成；**不再**用「纯 Python
   脚本拼几个几何体」的方式出模型（v6 的 `build_parts.py` 几何体拼接式已弃用，只保留其贴图生成、材质与 UV
   帮助函数）。MCP 用法见本机 blender-mcp 技能（`workspace/.user_skills/blender-mcp/SKILL.md`）。
2. **按用户要求建模**：形状、细节、贴图以用户当次要求为准；定期在 Blender 里 `look`/渲染预览自查后再导出。
3. **每个模型必须带三级 LOD**：每件导出 `<partId>.gltf`（LOD0 全量）、`<partId>_lod1.gltf`（约 45–55% 三角面）、
   `<partId>_lod2.gltf`（约 18–25% 三角面）。三档同源、共用贴图、保持同一高度/包络与 `body`+`accent` 两个绘制
   对象；用 Blender 的 Decimate（COLLAPSE）在导出副本上生成。**新建任何零件也要一次给齐三档**。
4. **示例/脚本**：`tools/blender/optimize_parts.py` 是 models-v7 这套模型的脚本化实现（与 MCP 会话里用的是同一套
   函数，连续回转壳 + 倒角盒 + 球头拉杆，复用 `build_parts.py` 的贴图/材质/UV 帮助函数），用于复现与无头重导；
   新建模先走 MCP，完成后把等效代码落回 `optimize_parts.py` 保持可复现。
5. **每个面都必须有"为它设计"的贴图（禁止回落）**：模型上的每一个面要么在 `body` 贴图上走绕周柱面投影
   （`v = z / height`，**水平面也一样**，不许再按法线切回平面投影去采 body 图中央的一小块），要么是
   `caps` / `inner` 径向贴图（平面圆盘 UV：`u = x/(2R)+0.5, v = y/(2R)+0.5`，且必须属于绕零件轴心的岛），
   要么是无贴图硬件材质（`Accent` / `Copper` / `Steel` / `Pipe`，只许挂在 `accent` 对象上）。**任何**水平面、
   小硬件、内底面如果没专门设计过贴图，就会"用别的地方的贴图"（例：分离环肩部斜面曾落到 body 图平面采样、
   热分离环导流碟/电池托盘甲板曾采到绕周 body 图）；发现这种情况要么补一张专用贴图（`_inner_*` 或新 `caps`
   材质），要么改分到已有材质，要么把该件换到无贴图材质。**导出后必须跑面-贴图审计并 0 违规**：

   ```bash
   blender --background --factory-startup --python tools/blender/audit_part_textures.py   # 期望 AUDIT PASS (0 part(s) with violations)
   ```

6. 导出模型后必须跑 `tools/blender/render_part_shots.py` 刷新 `artifacts/screenshots/parts/<partId>.png`，并同步
   `tests/TSP.Render.Smoke/GltfImporterChecks.cs` 的期望表与本地 `data/models/` 资产。

九个占位零件（发动机 / 贮箱 / 控制舱 / 头锥 / 电池 / 动量轮 / 分离环 / 热分离环 / 侧分离器）的**几何、UV、贴图、材质都在
这里程序化生成**，导出的 `.gltf` / `.bin` / 贴图不进主库，而是打包上传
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

九件规格（`UV_BOUNDS` 与 `PartDefinition` 一致，改尺寸三处都要同步）：

| 零件 | 高 | 包络半径 | 备注 |
| --- | --- | --- | --- |
| `tsp-engine-3m` | 2.40 | 1.20（喷口） | 喷口出口 r=1.20（⌀2.4）、喉部 r=0.40 → 扩张比 **9.0**；顶部 r≈0.58–0.60 |
| `tsp-tank-3m` | 6.00 | 1.50 | 光滑白漆圆柱 + **土星 5 号高块黑白滚转块涂装**（上下带各两行 64 px≈0.75 m 高的 4 象限交错块、底部石墨黑裙；**箱间段纯白无 checker**）；端面半径 1.48、倒角 0.015；**箱间段 64 条密排竖向加强筋** + 2 道框环；+X 侧外置**粗降液管**（浅灰 `Pipe` 材质，r=0.165 m、法兰 r=0.215，**上下两端为嵌入箱体的半球形端盖**） |
| `tsp-control-3m` | 1.20 | 1.50 | 扁平设备舱；**端面半径 1.46**（侧壁 1.48），所以 `UV_BOUNDS` 第二项是 1.46 |
| `tsp-nose-3m` | 3.60 | 1.50 | 切线卵形头锥/整流罩：底裙 r=1.50 + 卵形曲线收尖；底部色带为黑色（与贮箱同色）；底盖半径 1.50 配安装法兰端盖贴图；深色分离环/检修口/金属防热尖帽 |
| `tsp-battery-3m` | 1.20 | 1.50 | 电池模块：底板托盘 + **8 节独立圆柱电芯**（深蓝套筒印 4 个黄色闪电符号、深色盖/卡箍）+ 铜端子与 8 根汇流排接中央电学舱；外圈立柱+上下箍圈 + 顶端空心围环，中央舱顶盖是电池+闪电徽标（闪电下端要尖） |
| `tsp-reactionwheel-3m` | 1.20 | 1.50 | 动量轮模块：**侧面封闭厚壁筒（内孔 r=1.34，仅上下开口）** + 顶部转子盘端盖；内部三轴陀螺组件：3 块互相垂直的实心圆盘（底部水平 Z 盘 r0.95、YZ 面 X 盘 r0.46、XZ 面 Y 盘 r0.42，带轮毂/压环/轴），飞轮用 `Steel` 无贴图材质 |
| `tsp-separator-3m` | 0.50 | 1.50 | **空心分离环**（中孔半径 1.24，外径 1.50）：闭环环形截面 + 内凹黑色夹紧带腰 + 8 个爆炸螺栓药筒 + 4 个推离弹簧座 + 8 个内壁导向凸台；没有实心封盖 |
| `tsp-hot-separator-3m` | 0.80 | 1.50 | **苏联 R-7/联盟式热分离环**：上下空心端框 + 8 根立柱 + 16 跨 ×2 斜撑的开放钢桁架（橄榄绿漆+烟熏）+ 底部内侧碟形导流热盾；没有实心封盖 |
| `tsp-side-separator-3m` | 0.90 | 0.30 | **KSP TT-38K/TT-70 式径向分离板**（⌀0.6 m 侧贴）：0.16×0.34×0.90 m 竖向薄板 + 中央黄黑竖直警示条 + 2 个圆形分离接口（铜芯）+ 4 根斜撑接方形连接垫块；`project_box_uv` 盒投影，无端盖贴图 |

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
- **上下端倒角要小、端面半径贴满 3 m 包络**：可堆叠圆柱件的顶/底外圈倒角只留 ~0.015 m、端面外径做到 1.48–1.50，
  相邻零件叠起来才不会有环向凹槽/黑缝（models-v6：tank/control/battery/reactionwheel/separator/hot-separator 全部按此改，
  bevel 降到 body 0.008 / accent 0.006）。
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
  - 头锥：底盖安装法兰盘——陶瓷底板 + 8 条径向瓣缝 + 环向加强线 + 中心暗色堵盖/口环（各 8 螺栓）+ 外圈 16 螺栓 + 钢质外环；
  - 电池：中央电池徽标——黄色电池轮廓（带正极端子凸块）+ 深色内窗 + 黄色闪电符号 + 琥珀色环 + 24 外圈螺栓 + 钢圈；
  - 动量轮：同心沟槽 + 12 条径向槽 + 中央轴承毂/6 螺栓 + 16 外圈螺栓 + 钢圈；
  - 分离环：外沿止口 + 16 条径向缝 + 8 内圈螺栓 + 24 外圈螺栓 + 钢圈（只落在环面外圈，中孔不渲染）；
  - 热分离环：端框外沿烧蚀瓦缝 + 24 外圈螺栓 + 熏黑钢圈（只落在环面外圈）；
  - 侧分离器：4 条径向缝 + 中心剪切销/钢套 + 8 安装螺栓 + 黄黑警示环 + 钢圈。
- `make_cap_material` 生成 `<part>_caps` 材质（第 3 套 3 张 PNG）；导出前 `assign_cap_material(body, cap_mat, height)`
  按 `|normal.z| > 0.8 且 |z| ≤ 0.03 或 |z - height| ≤ 0.03` 把平盖面分到 caps 材质槽
  （贮箱 432 面、控制舱 288 面）。
- **内底面专用贴图（models-v7 新增）**：电池托盘内底面（z≈0.14 的电芯安装甲板）和热分离环的导流碟/内框底面
  以前会被 `project_body_uv` 当水平面做平面投影、直接采到绕周 body 贴图（看着像"别的地方的贴图"）。现在
  `make_inner_maps(part_id, seed)` 生成第 4 套 `<part>_inner_albedo/normal/orm.png`，`assign_inner_material`
  按 `|normal.z| > 0.8` 且 z 落在内底面区间（电池 0.06–0.22；热分离环 0.06–0.36 及 z≈0.70 的顶框下表面）
  把面分到 `<part>_inner` 材质。电池是石墨检修甲板（8 个电芯座环 + 电缆槽 + 轮毂脚环 + 黄黑警示边），
  热分离环是烧蚀导流碟（中心受热色 + 16 条径向瓣缝 + 同心膨胀筋 + 中心螺栓堵盖 + 熏黑外沿）。
- `UV_BOUNDS[part_id]` 的第二项（radius）必须 ≥ 端盖外径，否则平面投影会超出 0..1 把贴图裁掉/拉伸；
  控制舱端盖 1.36 m 就是为此把 `UV_BOUNDS` 从 1.50 改成 1.36；头锥底盖 r=1.50 与 UBounds 一致。
- 发动机不参与 caps（顶部/喉部是内部喉罩，保持 body 材质）。
- 贮箱 body 贴图只保留纵向面板缝（常数 u）和色带/箱间段色带，不要画横向焊缝/铆钉行，否则光滑筒体上会出现假横向加强筋；箱间段色带行 232–280 对应 z=2.70–3.30，与几何框环/竖筋对齐。
- accent 无贴图，`smart_uv` 即可（仍需 UV 层，供切线生成）。电池的铜端子/汇流排用另一个无贴图 `Copper` 材质（并入 accent 对象，
  多一个材质槽/绘制对象，不占纹理槽）。

---

## 4. 贴图生成与材质

- 512²、纯 numpy 程序化（`smooth_noise` 值噪声，无外部依赖），每件固定 seed，**重跑必须逐字节可复现**。
- 文件命名：`<part>_albedo.png / _normal.png / _orm.png`，端盖 `<part>_cap_albedo.png / _cap_normal.png / _cap_orm.png`，
  内底面 `<part>_inner_albedo.png / _inner_normal.png / _inner_orm.png`（仅电池、热分离环）。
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
- 贴图槽预算：引擎渲染器 `MaxTextures = 96`（原 48，models-v6 扩到 96，`ShaderSources.cs` 的 `materialTextures[96]` 同步）。
  models-v7：Tulth 占 27；发动机 3（仅 body）；贮箱/控制舱/头锥/动量轮/分离环各 6（body 3 + 端盖 3）；电池与热分离环
  各 9（body + 端盖 + **内底面**）；侧分离器 3 → 共 **81/96**。新增带贴图零件/材质前先算槽位；
  超过 96 会被截断，且多一张图会把后面所有材质下标错位。新零件还要检查 `MaxSubmeshesPerPart`（4，现不限）。
- **三级 LOD（models-v7）**：每件导出三份 glTF，几何同源、贴图共用：`<partId>.gltf`（LOD0 全量）、
  `<partId>_lod1.gltf`（约 45–55% 三角面）、`<partId>_lod2.gltf`（约 18–25% 三角面），由 Blender 的 Decimate
  （COLLAPSE）在导出副本上生成（`LOD_RATIOS`：body/accent 分别取比例，accent 是小硬件少减一些）。三档都保持
  同样高度/包络，且仍是 `body` + `accent` 两个绘制对象。LOD0 三角面合计约 15.6 万（旧 v6 约 14.4 万）。

---

## 5. 构建、打包、发布、校验

```bash
# 1) 生成模型（当前管线：models-v7；Blender 5.3，路径按本机；_scratch 已 gitignore）
"/d/Blender/blender.exe" --background --factory-startup --python tools/blender/optimize_parts.py -- _scratch/models_v7
# 控制台应打印 JOINED / CAPS <part>: N faces / INNER <part>: N faces / EXPORTED / LOD <part>: lod1=.., lod2=..
# 面-贴图审计（必须 AUDIT PASS）：blender --background --factory-startup --python tools/blender/audit_part_textures.py
# 旧 v6 生成器（几何体拼接式，仅作对照）：build_parts.py -- _scratch/models_out
# 在已打开的 Blender 里也可以 import optimize_parts as op; op.build_one("tsp-battery-3m", "data/models")

# 2) 打包：每件 zip 内为 <part>/ 目录，deflate level 9；写 data/models/manifest.json
#    （字段：schema/release/dest/models[partId, entry, archive, url, sha256, bytes, files[path,sha256,bytes]]）
# 3) 发布：在 GitHub 建 tag models-vN 的 Release，上传九个 zip；manifest.release 与 url 里的 tag 必须同号
#    参考脚本：_scratch/package_v6.py（打包+写 manifest）与 _scratch/upload_v6.py（建 Release+上传资产）
# 4) 本机拉取校验（仅在需要从 Release 拉取/校验时；本地改模型后 manifest 未更新时 verify 会报哈希不符）
dotnet tools/TSP.Assets/bin/Release/net10.0/TSP.Assets.dll fetch
dotnet tools/TSP.Assets/bin/Release/net10.0/TSP.Assets.dll verify

# 发布时机（规则）：只改模型时默认只更新本地 data/models/ 与 artifacts/screenshots/parts/ 预览，
# 不要自行打包或上传 Release。只有用户明确说「上传」或「push」时才重新打包/上传 Release 并同步 manifest.json；
# 用户说 push 时把模型重建 + 打包 + 上传 Release 一并做掉。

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
| 游戏里模型全黑/发灰 | 贴图槽不够被截断，或把 Linear 图接到 Base Color | 先算 96 槽预算；非颜色图设 `Non-Color` |
| 多个电芯/立柱上的贴图被切碎、错位 | `project_body_uv` 按零件全局轴心做角度投影，偏心柱体的每个面取到不同 u 段 | `project_body_uv` 按**连通网格岛自己的中心**投影（单回转体岛心=零件轴，行为不变）；单件内多圆柱/多立柱必须走这条 |
| 零件内底面/内框面出现绕周 body 贴图的色带（像"别处的贴图"） | 水平面（\|nz\|>0.8）被 `project_body_uv` 平面投影后采了 body 贴图，又没分到 caps 材质 | 内底面要生成专用 `_inner_*` 贴图并用 `assign_inner_material` 分到 `<part>_inner` 材质（v7 的电池甲板 / 热分离环导流碟）；v7 的 `project_body_uv_v7` 里 body 面**一律柱面投影**，只有 caps/inner 面才平面投影；导出后跑 `audit_part_textures.py` 须 0 违规 |
| 小硬件/水平面"没有贴图"、用别处的颜色（如分离环肩部斜面、电池电芯顶面、电池/热分离环内底面） | 面落在 body 材质且法线接近 ±Z 时被切到平面投影；或小岛的 UV 绕岛心 unwrap 越过 u=0..1 | body 面恒用柱面投影（含水平面）、跨岛心/接缝面绕零件轴兜底；绕轴的岛才可分到 `_inner`；硬件用 accent 或专门设计贴图；**审计脚本兜底** |

---

## 7. 每做一个部件都要留一张预览图（固定规则）

- 每个零件模型（新增或修改后）都必须生成一张标准 3/4 自动构图预览图，路径固定为
  `artifacts/screenshots/parts/<partId>.png`（768×768，Cycles CPU 24 采样，深蓝背景，自动按包围盒取景）。
- 生成命令（**每次改完/导出模型后跑一遍**）：

```bash
"D:/Blender/blender.exe" --background --factory-startup --python tools/blender/render_part_shots.py
```

- 脚本从 `data/models/<partId>/<partId>.gltf` 导入、按包围盒自动摆相机并渲染；新增零件时把 `partId` 加进
  脚本顶部的 `PARTS` 列表。`artifacts/` 不入库，预览图是本地验收物，随每次改版刷新。
| 尾焰端视看不到亮光 | Waterfall 四层都是空心锥壳，亮芯成细环被喷管挡住 | 由 Viewer 自发光内钟罩 + 喷口加色粒子补亮；**这组亮度是调好的第一版，别随意调低**（详见 `AGENTS.md` 尾焰条目） |
| 面板/零件意外双面 | 没关 `use_backface_culling` | 材质统一单面，绕序朝外 |
| GUI 启动被拒（退出码 5） | 沙箱拦截 `.exe` apphost | 用 `dotnet src/TSP.Viewer/bin/Release/net10.0/TSP.Viewer.dll ...` |
