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

---

## 8. VAB 室内场景模型（`vab_interior.py` / `vab_interior_tex.py`，2027-01-02）

不是可装配零件，而是 VAB（载具装配车间）的室内环境模型：与 `TSP.Core.Editor.VabRoom` 的盒子
**96 m 宽（X）× 72 m 深（Y）× 135 m 高（Z）** 逐面贴合，地面在 z = 0、原点在地面中心。坐标约定：
Blender +X = 游戏 +X；Blender +Y = 游戏 −Z（**巨型提升门在 Blender y = +36 墙**，控制室/夹层在 y = −36 墙）；
Blender +Z = 游戏 +Y。导出 glTF 后顶点已是 Y-up（节点无额外变换），Viewer 以单位矩阵放在房间原点。

### 8.1 内容

- **地面**：整张 4096×3072 唯一贴图（混凝土、6 m 伸缩缝、裂缝、油渍、轮胎印、墙边积灰 + 全部划线）：
  道路环线（圆角矩形中心线，黄边线 / 白虚线 / 导向箭头 / 两处斑马线与停止线 / 轮胎压痕）、中心装配工位
  （黄色四角括号 + 十字线 + 白色虚线圈）、门口黄黑斜纹警示区、设备停放区黄框、消防红框、两侧绿色人行道、
  看台下方黄色边界线、两条排水沟格栅。3D 地面文字：`BAY 1`、`KEEP CLEAR`、`SLOW`、`STOP`。
- **墙面/结构**：12 m 瓦片压型钢板墙（`VabWall`）；侧墙 H 型钢柱（带翼缘板/柱脚）+ 11 道墙梁 + 上部斜撑；
  端墙 12 根格构式墙柱（双弦杆 + 之字腹杆）；屋顶 6 榀华伦桁架、24 根檩条、20 盏高棚灯（自发光板）、
  两条 Ø1.9 m 主风管 + 支管 + 墙百叶、红色消防主管 + 7 道喷淋支管、梯级电缆桥架 + 电缆。
- **两侧钢看台**：每侧 6 层（16/32/48/64/80/96 m），进深 6 m、沿 y −32…+6；格栅铺板 + 边梁/次梁 + 双排立柱
  （柱脚板、层层横梁、交替层斜撑）+ 黄色护栏（上/中栏杆 + 踢脚板）+ 平台底照明灯；**梯塔放在平台中段
  10 m 缺口里**（双梯井折返：每 4 m 一个平台，4 段直梯 × 6 层往返，含斜梁、踏步、两侧扶手）；固定竖梯 2 座。
- **东墙货运电梯（x = +48 侧，2027-01-02 增补）**：站在东墙 6 层看台的 +y 端外侧（占位 x 44.55…47.48、
  y 6.72…10.02，井道贴墙柱；门朝 −y 正对看台尽头），地面 + 6 层平台共 **7 站**（0 / 16 / 32 / 48 / 64 / 80 / 96 m）。
  混凝土基座环（门口敞开）+ 4 根角柱 + 9 道墙拉结；−x / +y / 正面三面深色玻璃幕墙（`VabGlassDark`，每 4 m 横梃、
  层站带、通高竖梃，按层分段留门洞）+ 背面 galv 实板；99.60–100.25 檐口带 + 楼板；100.25–103.30 机房（四面板墙 +
  四角柱 + 正面检修门 + 两处百叶）+ 屋顶（103.30–103.52 深色板 + 女儿墙 + 通风筒 + 空调机组 + 导管 + 红色障碍灯
  `VabEmissiveRed`）。每站一套门组装：门槛钢板、深色门框、门楣楼层号 `1`…`7`、绿色/暖色厅灯、呼梯盒；
  地面站门扇开进暗袋（只露鼻口 + 橡胶边）、其余站闭合中分双扇（中缝/踢脚暗带/腰线/推杆）；门楣上方 galv 招牌板
  `FREIGHT LIFT` / `3000 kg`；地面入口前黄黑相间警示垫 + 钢板；停在 1 层、门开着的轿厢（地板/橡胶垫/黄门槛条/
  三面壁/天花 + 深色灯箱 + `VabEmissiveWarm` 天花灯板/后壁板缝 + 扶手/右壁操纵面板带两颗亮按钮）。
  6 层平台在井道 +y 端各接一段 galv 桥板 + 边梁 + 底梁 + 超黄色护栏，把看台端头的护栏改成从 rx0 到 44.72
  留出上人口（西侧看台不变）。东墙地面油桶/灭火器箱为此让位挪位。相关常量在 `vab_interior.py` 顶部
  `ELV_X0/ELV_X1/ELV_Y0/ELV_Y1/ELV_FLOOR_Z/ELV_ROOF_Z/ELV_DOOR_*/ELV_STOPS/ELV_RAIL_X_END/ELV_BRIDGE_*`；
  几何全部在 `build_elevator()` 里，`build_model()` 在 `build_stairs()` 之后调用。
- **顶部龙门吊**：x = ±44 轨道梁（顶部钢轨、牛腿、立柱、端部挡块）；桥架双箱形主梁（上下翼缘、加劲肋、
  两端深色端块、小车轨）；两端梁各 4 个走轮 + 红色警示灯；小车含卷扬筒（带挡边）、电机/减速箱/制动器/控制柜、
  4 根钢丝绳；吊钩组（双黄色侧板 + 滑轮 + 吊杆 + 弯钩 + 防脱舌片）；悬挂操作室（四周玻璃带 + 门缝 + 扶手 +
  顶灯）；桥架外侧检修走道 + 护栏；梁侧立体字 `SWL 250 t` / `CRANE 1`。
- **巨型提升门（y = +36 墙）**：门洞 x ±28、高 98.8 m；门框立柱/上梁、黄色提升导轨、门槛、深色背板；
  两扇门叶各 6 块叠层门板（竖向加劲肋 + 中横肋 + 顶部吊耳）、底部深色防撞带 + 黄条、提升机梁 + 4 组导轮与
  钢丝绳；门板立体字 `HIGH BAY 1` / `VEHICLE ASSEMBLY BUILDING`。端墙格构柱在门两侧（x = ±34、±42）。
- **西墙旗帜（x = −48）**：22.4 m × 11.8 m 的虚构占位旗（白底黑图案、扁平图标、整体紧凑：一颗星球 +
  紧贴星球右侧竖直向上的火箭；**火箭尾迹从喷口向下出发、顺时针螺旋绕星球一周**（325°，半径由 150 px 收到 116 px、
  半宽由 16 px 渐细到 1.4 px，最后 35° 由竖直火箭本体收口，尾迹/火箭/星球是一个连通图形）；另有三颗四角星），
  下方 `TSP` 字标用 Achieve Bold，48×26 网格的褶皱布面（正弦叠浪，下摆振幅大），
  `FLAG_X = −46.62` 挂在墙柱前方 0.3 m，顶部横杆 + 3 组悬臂支架 + 端头 + 4 盏墙面投光灯。
- **控制室墙（y = −36）**：8 m 标高夹层走道（铺板/边梁/次梁/立柱/斜撑/黄护栏，护栏在两处梯口断开）+ 两段
  8 m 直梯（楼梯在走道前方，跨 10 m）+ 11 m 高的观察窗带（深色玻璃 + 21 根竖梃 + 窗台）+ 两组机柜（13 台，
  百叶/把手/指示灯）+ 两扇 `EXIT` 门（自发光绿色标牌 + 白色字）+ 墙面立体字 `VEHICLE ASSEMBLY BUILDING` /
  `HIGH BAY 1` / `CONTROL ROOM` + 两道竖向管 + 红色立管。
- **地面道具**：8 个锥桶、3 个红色工具柜、6 只钢桶、6 瓶气瓶架、3 组托盘/木箱、工作台（台钳 + 工具箱）、
  剪叉升降机（黄色平台/护栏/交叉臂）、木电缆盘、移动台阶、4 个灭火器箱、两条过线槽。

### 8.2 贴图 / 材质 / 纹理槽

`vab_interior_tex.py` 用 numpy 生成 10 张 PNG，全部落在 `data/models/vab-interior/`（与 glTF 同目录，
`data/models/*/` 已 gitignore）：

| 文件 | 尺寸 | 说明 |
| --- | --- | --- |
| `floor_albedo/normal/orm.png` | 4096×3072 / 2048×1536 ×2 | 整张地面（唯一 UV 0..1，row0 = y=+36 墙侧，col0 = x=−48） |
| `wall_albedo/normal/orm.png` | 1024² | 12 m × 12 m 瓦片（40 条压型肋 / 3 m 板缝 / 螺栓 / 锈水痕） |
| `metal_albedo/normal/orm.png` | 1024² | 2 m × 2 m 中性漆面钢板（划痕/污渍/斑点），被 9 个 `VabMetal*` 材质共用 |
| `flag_albedo.png` | 1520×800 | 虚构 TSP 占位旗：白底、黑色扁平图标「竖直火箭贴着星球 + 尾迹螺旋绕星一周」（3× 超采样）、`TSP` 字标（Achieve Bold） |

- **字体授权**：`TSP` 用 `fonts/Achieve-Bold.ttf`（Achieve，Lauren Herda / Isosceles，**SIL OFL 1.1**，随附
  `fonts/Achieve-OFL.txt`），是 NASA 1975 "worm" 字标的开源仿作。NASA worm 本身是手绘标志不是字体；Nasalization
  （Typodermic）只有免费桌面许可、不允许嵌入/游戏内使用，所以选 OFL 的 Achieve。`vab_interior_tex.py` 的
  `FLAG_FONT_PATH` 是唯一字体入口，换字体只改这一处（文字经 Blender FONT 曲线转网格后在 numpy 里栅格化，
  不需要 PIL）。

- 共 **10 个纹理槽**（83 → 93 / 96）。`VabMetal*` = 同一套 metal 三图 + glTF `baseColorFactor` 染色 +
  `metallicFactor/roughnessFactor` 因子（`MATERIALS` 表是唯一来源，`patch_gltf_materials` 在导出后写进
  glTF JSON；**因子必须 ≤ 1**，否则 `Brutal.Gltf` 校验抛 `ArgumentOutOfRangeException`）。
- 无贴图材质：`VabGlassDark`、`VabConcrete`、`VabWood`、`VabRubber` 与 5 个 `VabEmissive*`（黑底 + emissiveFactor）。
- UV 规则按材质在 `create_objects` 里**按顶点位置**生成（不依赖面顺序）：`VabFloor` 全房间 0..1；
  `VabFlag` 旗面矩形；`VabWall` 世界空间盒式投影 12 m 瓦片；`VabMetal*` 盒式投影 2 m 瓦片。
- 法线贴图按 OpenGL（+Y 朝上）生成：`ny = +∂h/∂row`（与 `build_parts.normal_from_height` 的符号相反，
  那边是历史实现，不要照抄这个符号）。
- 绕序：地面/四壁/顶棚都是**单面朝房间内**；实体用 `box/bar/cyl/tube` 闭合朝外；唯一双面材质是 `VabFlag`。
- 所有模型对象导出前 `shade_smooth_by_angle(35°)`（`_smooth_by_angle`）；n 边形端盖先三角化再导出，
  否则 Blender 报 "Could not calculate tangents" 且导不出 TANGENT。
- 每个材质一个对象（21 个；电梯基座首次用到 `VabConcrete`）。基元都追加到 `_BUFS[材质]` 的顶点/面列表里（`box/bar/cyl/tube/quad/add_text`），
  不要一个零件一个对象。

### 8.3 重建 / 预览 / 游戏接入

```python
# 在运行中的 Blender（Blender MCP 的 execute_blender_code）里：
import sys; sys.path.insert(0, r"D:/GameDevelopment/ProjectTurtle/tools/blender")
import vab_interior as vi
vi.build_model(rebuild_textures=False)   # 贴图缺失或 rebuild_textures=True 时重生成 10 张 PNG（约 30 s）
vi.export_gltf()                         # → data/models/vab-interior/vab-interior.gltf/.bin + 10 PNG，并补丁材质因子
```

- 模型建在独立集合 `VAB_Interior` 里，**不动**当前场景里的其它对象；重复运行会先清掉旧集合。约 2.2 s 建完，
  21 个对象 / 约 22.5 万顶点 / 约 12.8 万三角（2027-01-02 加东墙货运电梯之后）。
- 本机预览脚本在 `_scratch/vab_preview/vab_preview.py`（EEVEE 渲染、自带顶灯/点光、按机位出图到
  `_scratch/vab_preview/renders/`；本地 `.blend` 副本 `_scratch/vab_interior.blend`）。不提交。
- Viewers 接入：`Program.cs` 在零件模型之后用 `GltfImporter.LoadShared(path, textureSources, 空槽表)` 加载，
  `extract.RegisterVabInterior(content)` 上传 21 个材质网格；`AddVabRoom` 有模型画模型、缺文件或
  `--no-models` 退回原来的 6 面白盒。VAB 灯扩成 `_vabLights[8]`：6 盏室内点光 + 2 盏图标补光（[6]/[7]）。
- 调试机位：`--vab-view <yaw>,<pitch>,<distance>,<focusY>`（如 `--vab-view 0.55,-0.15,30,130` 看吊车、
  `--vab-view 0.55,0.62,30,10` 看地面、`--vab-view 1.57,0.05,30,52` 看旗帜与看台、`--vab-view 3.1416,0.12,33,34` 看控制室墙、`--vab-view -1.25,0.12,38,28` 看东墙货运电梯）。
- **未走 manifest / GitHub Releases**：`vab-interior` 目前是本地生成资产（在 `data/models/vab-interior/`，被
  gitignore）。要分发再按模型资产规则打包发版（新 tag `models-v8` 或独立 tag）并写进 manifest。

---

## 9. 航天中心场地模型（`space_center.py` / `space_center_tex.py`，2027-01-02 三次改版）

给 `scripts\play.cmd` 默认出生地（Tulth 体固连 uv 0.72210884, 0.500，海拔 36.47 m 的平坦沙漠台地）建的整座航天中心。
**世界固定模型**，模型全部本地生成、不入库。默认出生点现在直接放在 0 号发射台的发射台上。

### 9.1 总平面（与 `TSP.Core.World.SpaceCenterSite` 一一对应，改这里必须两边一起改）

- 场地原点 = 默认出生点 = **0 号发射台中心**（发射台上的火箭站位）；Blender +X 东 / +Y 北 / +Z 天顶，地面 z = 0。
  Viewer 再把整个布局绕天顶转 `SiteFrameYawRadians = 0.65 rad`（= 默认飞行相机 yaw）。
- **火箭区（北侧，4 排东西向）**：四套综合设施的**前庭中心** `(X, Y, yaw°)` = `(-1380, 0, -90)`、`(-1380, 900, -90)`、
  `(-1380, 1800, -90)`、`(-1380, 2700, -90)`（排距 `COMPLEX_ROW_SPACING = 900 m`，发射台外沿 ±201 m，排间净距约 500 m）。偏航 −90° 把模块本地 +Y 转到场地 +X，于是每套从西到东依次是
  前庭 → VAB → 转运道 + 转运平台 → **发射台（在 VAB 东边）**；四座发射台中心正好在 `(0, 0/900/1800/2700)`，全部朝东。
  模块本地偏移（相对前庭中心，`MODULE_OFFSETS`）：forecourt (0,0)、vab (0,136.5)、crawlerway (0,182.5)、
  crawler (0,446.5)、pad (0,1380)；转运道 `CRAWLERWAY_LEN = 817.5`（到发射台长坡坡脚，pad 本地 y = −380）。
- **中间带（Y ≈ −950 … −830）**：共用通讯站 `comm` (-800,-890)、任务控制中心 `command` (250,-900，玻璃大堂/字牌朝北
  正对发射台列)、宇航员训练中心 `training` (1450,-900)、正交路网 `roads`。
- **飞机区（南侧）**：2 条 **3200 × 60 m** 平行跑道 `runway`，中心 `(0, -1462)` 与 `(0, -2450)`；每条跑道北侧带 24 m
  平行滑行道、4 条联络道、两座 660×248 m 停机坪；4 座水平总装厂房 `hab` 在 X = ±700、Y = 跑道中心 + 382
  （-1080 / -2068），南侧滑门正对停机坪，每条跑道 2 座厂房。
- **正交路网（横平竖直，全部 2 点直线带）**：东西主干道 Y = −990（X −1720…1720，宽 16.4）；西侧纵干道 X = −1560
  （Y −990…2760，宽 16.4）+ 四条前庭直支路（各排 Y，X −1560 → −1468，宽 14.4）；三条共用设施直车道
  （comm X=−800 → 建筑南缘、command X=190 → 停车棚南缘、training X=1450 → 建筑南缘，宽 12.4）；第一排厂房北门
  直支路 8 条（Y −990 → 厂房北墙，X = ±700±42，宽 9）；第二排厂房北侧勤务道 Y = −1990（X −1720…1720，宽 10.5）
  + 4 条北门直支路；矩形外围环路 X = ±1720、南边 Y = −2700（宽 12.4）。

| 模块（glTF） | 本地坐标轴 | 摆位 | 主要内容 |
| --- | --- | --- | --- |
| `forecourt` | 前庭中心 | 4 套前庭中心 | 236×181 m 前庭（唯一贴图：停机靶环/进近车道/`TSP SPACE CENTER`/`KEEP CLEAR`）、道牙、防撞柱、灯杆、小旗；偏航后入口朝西 |
| `vab` | VAB 中心 | 每套本地 (0,136.5) | 116×92×146 m 外观：南北 42×118 m 高提门（偏航后朝东西；门叶满宽贴到 ±21 m 门框、上下只留 2 cm 缝，门洞两侧/顶面有朝内的真门套 + 立面钢包边，基座与门框齐平无漏缝）、`TSP` + `VEHICLE ASSEMBLY BUILDING` 立体字、30 m TSP 立面旗、东侧 `ASSEMBLY SUPPORT` 附楼、屋顶机组/避雷针 |
| `crawlerway` | 南端中心 | 每套本地 (0,182.5) | 817.5 m 双车道碎石转运道（±10 m 车道 + 中央隔离带 + 道牙 + 6 对灯杆）；偏航后沿 +X 伸向发射台 |
| `crawler` | 车体中心 | 每套本地 (0,446.5) | 履带底盘 + 4 驾驶室 + 油罐 + 垂直转运平台（2 排气孔、4 压紧臂、护栏）停在转运道上 |
| `pad` | 发射台台心 | 每套本地 (0,1380) → 场地 (0, 0/900/1800/2700) | **本地 +Y = 前方（场地东）**。220×220 m 实心台面、10 m 高土台（坡脚 ±150）；台面中心开 **10×10 m 方形火焰洞**（HOLE=5 m），洞下是 8 m 深导流坑（坑底 z=2 m、熏黑混凝土壁 + 底带 + 朝 +Y 的 8.0×4.2 m 真实开口，
+ 一条 8 m 宽地下风道（坡底 z 2.0→1.3 m、侧壁、顶板 z=6.2 m）一直通到排烟口房后墙并把后墙切开同样大小的口，导流坑/导流锥/流道与外面排烟口连通；通向 +Y 侧排烟口）；坑底立**钢制导流锥**（底 r=3.7 m、尖顶在台面下 2 m，灰色钢 + 底缘熏黑裙 + 焰尖熏黑 + 8 条加强肋）；洞口罩**下水道式钢栅格**：5.38 m 外框 + 15 根沿 X 的承重栅条（间距 0.6 m）+ 3 根沿 Y 的横条，框顶比台面高 0.08 m（火箭就站在栅格上），四角有黄色角标；**+Y 侧外伸 30 m 的混凝土排烟口房**：净口 **48 m 宽 × 8.0 m 高**（外框 68 m 宽 × 11.2 m 高），内部有下坡地面、侧壁/顶板、深色后壁、三道肋框，正面有黄黑警示条 + `FLAME TRENCH` 字牌，前伸翼墙和熏黑混凝土出口坪；**−Y 侧 270 m 长缓坡**（y −380→−110，10 m 高差≈2.1°，挡墙/护栏/墩柱/中线）接转运道；**−X 侧 92 m 格构脐带塔**——**无塔吊、无勤务臂**，只有格构柱、橙色斜撑、5 层平台、电梯井/管缆、顶部机房 + 玻璃带 + 屋顶机组 + 避雷针；**+X 侧两座 92 m 燃料塔**（y=±38，格构 + 顶部 r=5 m 白球罐 + 蓝腰带，球顶与脐带塔同高）+ 两条入台管线（终点为洞口两侧地面阀箱）；**落地喷水设施**：台面 r=15 m 平铺红管环 + 12 个低矮喷嘴（高 0.55 m）+ 4 个落地式喷水炮（±30,±30，混凝土小基座 + 黄阀箱 + 1.9 m 高弯管喷口，无立杆），另有水塔（+X/+Y 角）、2 个立罐 + 泵房；−X/+Y 角火炬塔（仅模型/材质，无火焰）；坡道旁 46 m 旗杆 + 21 m 旗（本地 (−80,−300)，地面）；土台外 4 根 150 m 避雷针 ((±198,−90)、(±198,150))；台面四角 4 根 24 m 泛光灯 |
| `hab` | 厂房中心 | (±700, -1080) 与 (±700, -2068) | 同前：220×76×36 m 拱顶、南面 4 扇 36×22 m 滑门、北面立体字、东附楼 + 塔台 |
| `runway` | 跑道中心 | (0,-1462)、(0,-2450) | 同前：3200×60 m 跑道（唯一 4096×512 贴图）+ 滑行道 + 4 联络道 + 两座停机坪 + 灯光/滑行道牌/4 根泛光灯 |
| `roads` | 场地原点 | (0,0) | 正交路网（见上）；z 0.075–0.092 分层避免路口重叠闪烁，合计只有 42 个三角 |
| `comm` | 场地中心 | (-800,-890) | **整块 148×124 m 混凝土硬化场地**（局部 x −72…76 / y −58…66，z=0.06，与南侧车道相接）；机房 + 2 面抛物面天线 + 雷达塔 + 2 根桅杆 + 集装箱/机柜/旗 |
| `command` | 场地中心 | (250,-900) | **整块 134×65 m 混凝土硬化场地**（局部 x −72…62 / y −1…64，z=0.05，接西侧车道与北广场）；84×38×17.2 m 三层蓝玻璃幕墙主楼，北向全玻璃大堂正对发射台列，屋顶 `TSP MISSION CONTROL`（字高 3.45 m），东端管制塔，北广场 3 旗，西侧停车棚 |
| `training` | 训练中心主楼中心 | (1450,-900) | **整块 194×61 m 混凝土硬化场地**（局部 x −82…112、y −37…24，z=0.055，南接车道、上叠南广场）；88×40×16.4 m 玻璃幕墙主楼 + `ASTRONAUT TRAINING CENTER` / `ASTRONAUT TRAINING` 字牌 + 南广场 2 旗；西侧 r=15.5 m 离心机圆筒大厅；东侧 62×40 m 中性浮力池拱顶大厅；两段玻璃连廊 |

### 9.2 贴图 / 材质 / 纹理槽

`space_center_tex.py`（numpy + Blender FONT 栅格文字）只新生成 5 张 PNG 到 `data/models/space-center/`：

| 文件 | 尺寸 | 内容 |
| --- | --- | --- |
| `sc_concrete.png` | 1024² 平铺 8 m | 中性浅灰现浇混凝土（2×2 块 4 m 板：切缝、倒角、板间色差、污渍） |
| `sc_road.png` | 512×1024 平铺 16.4 m×24 m | 双向两车道沥青路：碎石路肩、白边线、双黄中心线、轮迹、修补块 |
| `sc_runway.png` | 4096×512 唯一 3200×60 m | 沥青、边线、虚线中线、入口条带 6×2、接地带 3/2/2/1、瞄准点 55×10 m、`09`/`27`（cap 20 m）、胶痕、路肩尘土 |
| `sc_pad.png` | 2048² 唯一 220×220 m | 10 m 分缝混凝土；10×10 m 方洞周围柔和烟熏；**5.9…7.5 m 方形黄黑警示带**；76 m 黄色安全框 + 四角括号；r=91 m 红色虚线环；`KEEP CLEAR`（y=±103）/ `LAUNCH PAD`（y=±84） |
| `sc_forecourt.png` | 2048×1536 唯一 236×181 m | 7.375 m 分缝混凝土、黄黑警示边、绿色人行道、靶环 + 十字线 + 四角括号、进近车道/箭头、`TSP SPACE CENTER`/`KEEP CLEAR`/`FLIGHT HARDWARE ONLY` |

- `SET_FILES` 把 `metal` / `wall` / `flag` 指向 `../vab-interior/*.png`，Viewer 共用 `assetSlots`，只多占 5 槽（98/128）。
  `training` 只用现有材质，不新增槽。外墙/金属材质的金属度因子按之前策略压低，玻璃材质用较亮的 `ScGlassBlue/Dark`。

### 9.3 重建 / 导出 / 出生点 / 阴影

```python
# 在运行中的 Blender（Blender MCP execute_blender_code）里：
import sys; sys.path.insert(0, r"D:/GameDevelopment/ProjectTurtle/tools/blender")
import space_center as sc
sc.build_all()            # 11 个模块建进集合 Space_Center（约 1 s）；rebuild_textures=True 重生 5 张贴图（约 20 s）
sc.export_all()           # 每个模块单独导出 data/models/space-center/<mod>.gltf + .bin（约 2 s 全套）
```

- 网格缓冲按 `(模块, 材质)` 分桶，共 **124 个材质对象**、约 **5.84 万顶点 / 4.32 万三角**；`SpaceCenterSite.Modules` 共 **30 个摆位**。
  `RenderExtract.RegisterSpaceCenter` 上传全部网格并预计算体固连偏移与偏航三轴；`AddSpaceCenter` 只在飞行视图、地形天体 =
  Tulth、相机离场地 45 km 内时追加 124 个 `SceneObject`（`Vessel` 层）。
- **建筑网格碰撞体**：`export_all()` 末尾调用 `export_colliders()` 写同目录 `colliders.bin`（`TSPC` 二进制：每模块本地三角网格，
  Blender 轴 +X 东 / +Y 北 / +Z 天顶；跳过 `roads` 路面带与 `ScFlag` 旗面；10 个模块共 42,730 本地三角、1.18 MB）。Core
  `SpaceCenterColliderSet` 读入；`BepuContactWorld` 在求解器原点距场地水平 <4800 m 时按模块各建一次共享 Bepu `Mesh`
  形状（BVH 缓存，首建约 0.35 s），再按 `SpaceCenterSite.Modules` 用 30 个 `Static` 位姿摆到场地（位置 =
  `siteOrigin − _origin + east·x + north·y`，姿态 = 场地三轴基四元数 `FromAxisAngle(up, −SiteFrameYaw) * FromToRotation(UnitZ, up)`
  × 模块偏航）；三角形绕序反转为 `(a, c, b)`，使碰撞面落在渲染可见侧。`Program` 把碰撞集挂到所有 `BepuContactWorld`，
  并在飞行视图、场地水平 5.2 km 内、场地高度 −20…900 m 时提前创建求解器接管（否则从空中飞向 VAB/发射塔会穿过去）。
  没有 `colliders.bin` 时优雅退回“只有地形碰撞”。
- **默认出生 = 0 号发射台**：`Program.cs` 的地面开局分支在 `useBepu && terrainBody.Id == "tulth" && spaceCenterModules != null`
  时跳过 `FindSunlitLandingSpot`，直接取 `SpaceCenterSite.AnchorDirection`（0 号发射台中心）。`PlaceOnSurface` 之后调用
  `Vessel.RaiseOnSurface(landingDirection, SpaceCenterSite.DefaultSpawnLiftMeters = 10 + 0.08 m)` 把火箭抬到台面 + 钢栅格顶；
  Bepu 求解器重建后调用 `BepuContactWorld.LockRestPose()`。`LockRestPose` 设独立于普通静置锁的 `_spawnLocked`：
  每 tick 结束后把刚体位姿钉在出生位姿，**不会被 `AlignOrientation` / `AlignAngularVelocity` 清掉**（普通 `_restLocked` 会被清，
  第一版因此 150 帧后掉进台面）；只有推力/姿控力矩超过阈值（`SetThrust` / `SetControlTorque`）才同时清掉两个锁，火箭从台面直接起飞。
  `--no-bepu`、`--seaside`、`--orbit` 等分支不受影响。`Vessel.RaiseOnSurface` 只改位置/插值，不改贴地标记与姿态。
- **航天中心阴影**：`AddSpaceCenter` 在相机水平距场地原点 <6 km 时计算阴影中心（相机在场地平面投影夹在 1100 m 内、+20 m），
  `ApplySpaceShadowIfActive()` 在 `AddSpaceCenter` 末尾与 `AddVessel` 末尾各应用一次，`ShadowRadiusFar = 3600 m`。
- **只读验证**：默认 `play.cmd` 直接落在 0 号发射台圆形发射台上（150 帧后仍稳定），日志有 `[ground] 航天中心发射台出生…`；自由相机用
  `--cam-frame body:tulth --cam-eye x,y,z --cam-target x,y,z` 的体固连直角坐标（`--time 10800` 侧光、`--quality high`）。
  验证截图在 `artifacts/screenshots/sc3_*.png`：default / default_150 / whole / top / rocket / portal / portal_close /
  pad_top / pad_side / pad_ground / air / mid / training / command / comm / hab。
- 坑：① `annulus()` 顶点基址用 `len(b["verts"])`；② 高提门背板放门叶后方；③ `bpy.data.images.load` 用 `check_existing=False`；
  ④ `add_text` 的 `cap_h` 是真实字高；⑤ 放坡/山墙/桁架用 `g.add_face([...])`，`quad()` 只收 4 点；⑥ 贴地平面高于 z=0 5–12 cm；
  ⑦ `quad()` 从外侧看逆时针（−Y 面 x 递增→z 递增，+Y 面 x 递减→z 递增，+X 面 y 递增→z 递增；否则背面剔除整面发黑）；
  ⑧ 排烟口房：侧壁/顶板直接由两墩 + 过梁的盒子内侧提供，**不要再叠重复的内壁/顶板四边形**（同面 z-fight），只补地板 + 后壁
  （后壁朝 +Y，x 递减→z 递增）；⑨ 出生静置锁必须用单独 `_spawnLocked`，别只依赖 `_restLocked`（每步 `AlignOrientation` 会清它）。
