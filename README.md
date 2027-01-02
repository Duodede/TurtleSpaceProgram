# TurtleSpaceProgram (TSP)

KSP 风格的围绕龟龟展开的 3D 航天模拟游戏，使用 VibeCoding 开发。

技术选型、设计边界与已否决方案见 [`docs/decision-log.md`](docs/decision-log.md)；
渲染器合并进本仓库的决策与回滚点见 [`docs/adr/0012-render-merge.md`](docs/adr/0012-render-merge.md)。
给编码 agent 的长期约定见 [`AGENTS.md`](AGENTS.md)。

## 仓库长什么样

| 路径 | 内容 |
| --- | --- |
| `src/TSP.Core` | 玩法与物理层：轨道、机动节点、转移规划、零件、Bepu 地面接触、程序化地形（headless，不引图形包） |
| `src/TSP.Viewer` | 可执行程序：窗口、帧循环、渲染提取、ImGui 面板/HUD |
| `src/TSP.Render` | HDR 前向 PBR 渲染器：阴影、IBL、反射、SSR、bloom、尾焰与运行期求解器 |
| `tests/TSP.Core.Tests` | 单元测试（xunit） |
| `tests/TSP.Render.Smoke` | 渲染器 headless 冒烟（退出码 0 = 全过，不需要显卡） |
| `tools/TSP.*` | CLI：数值体检、地形素材重生成、模型资产拉取、截图裁剪/求差 |
| `tools/blender/` | 占位零件建模脚本与规则（`build_parts.py`、[建模指南](tools/blender/README.md)） |
| `tools/ui/` | UI 资源生成与打包（`draw_<module>_ui.py` 程序绘制、`pack_ui_release.py` 打 zip + 清单）；规则见 AGENTS.md §3.14 |
| `scripts/` | 启动脚本（见下） |
| `data/terrain/` | 地形素材（高度/颜色图首次启动现生成，细节贴图入库） |
| `data/models/` | 零件模型清单 `manifest.json` 入库；glTF 资产走 GitHub Releases，由 `scripts\fetch-models.cmd` 拉取校验 |
| `data/ui/` | UI 资源清单 `manifest.json` 入库；图标等资产走**独立**的 GitHub Releases（`ui-vN`），由 `scripts\fetch-ui.cmd` 拉取校验 |
| `data/parts/` | 部件定义 cfg（KSP 风格 `PART` + `MODULE` 块，数据驱动）；测试发动机比冲 1630 s |
| `docs/` | 决策记录、ADR、尾焰计划（`docs/plume/`） |
| `artifacts/screenshots/` | `--shot` 的截图输出（gitignore） |
| `logs/` | 运行日志与崩溃现场（gitignore） |

## 怎么跑起来

需要：**.NET 10 SDK**、Vulkan 1.3 驱动。

```powershell
# 1) 第一次（或改了代码之后）构建一次
scripts\build.cmd

# 2) 日常启动：不编译，直接跑构建好的 exe（秒开）
scripts\play.cmd
scripts\play.cmd --map
scripts\play.cmd --size 1920x1080
scripts\play.cmd shot ground      # 渲染 120 帧，存到 artifacts\screenshots\ground.png
scripts\test-window.cmd           # 开窗跑 240 帧自动关闭（开窗冒烟，不写截图）
```

运行与开窗测试**不需要提权**：它们只是执行已构建的 `bin\Release\...\TSP.Viewer.exe`。
只有 `dotnet build` / restore 会被受限环境的命名管道与 TLS 挡住，那一步需要你自己终端或授权。

`scripts\run-viewer.cmd` 是“构建 + 启动 + 退出后打印日志尾部”的一体入口；
`scripts\run-tests.cmd` 跑 xunit 与渲染冒烟；`scripts\open-log.cmd` 打开最新一份日志。
`scripts\fetch-models.cmd` 按 `data/models/manifest.json` 从 GitHub Releases 下载零件模型到 `data/models/`
并逐个校验 SHA-256（`play.cmd` / `run-viewer.cmd` / `test-window.cmd` 首次运行会自动调用）；`verify` 只校验本地文件。
UI 资源同理：`scripts\fetch-ui.cmd` 按 `data/ui/manifest.json` 从独立的 `ui-vN` Release 下载到 `data/ui/` 并校验
（如 `ui-v1` 的分级系统图标，打包脚本 `tools/ui/pack_ui_release.py`，规则见 `AGENTS.md` §3.14）。

窗口默认 **1920×1080**，可以自由拖动缩放；HUD、导航球与面板按 1320×900 的设计比例随窗口高度等比缩放，
画面保持透视比例不变形。

常用开关（接在 `scripts\play.cmd` 或 `scripts\run-viewer.cmd` 后面，原样透传给 viewer）：

| 开关 | 作用 |
| --- | --- |
| （默认） | 地面起步：船放在母星阳面地表，地面接触由 Bepu 解算；相机是飞行视图 |
| `--orbit` | 回到轨道起步（合并前的主分支行为） |
| `--map` | 地图视图（星系全景、轨道规划）。飞行视图是默认，不需要额外开关 |
| `--size WxH` | 窗口初始尺寸，默认 `1920x1080` |
| `--shot <路径>` | 在第 40 帧把**渲染结果本身**回读成 PNG 后退出；配合 `--shot-frame <n>` 换帧号 |
| `--burn <秒>` | 启动后满油门燃烧指定时长（无人值守的点火验证） |
| `--demo` / `--demo --hold` | 自动规划并执行 Tulth→Tunar 转移；`--hold` 停在节点上目检 |
| `--alt <km>` / `--ma <度>` / `--inc <度>` | 初始轨道高度 / 平近点角 / 倾角（目检地形与极轨） |
| `--inspect <天体>` / `--distance <米>` | 把相机搬到指定天体旁目检，`--distance` 覆盖视距 |
| `--side-velocity <m/s>` / `--coast` / `--stress` / `--spin <度/秒>` | 贴地横飞 / 只点火滑行 / 压力测试 / 绕焦点匀速转 |
| `--no-bepu` / `--no-attitude` / `--no-terrain-cache` | 退回自研接触模型 / 关姿态物理 / 关地形缓存（A/B 用） |
| `--no-models` | 不加载零件 glTF，退回程序化圆柱（A/B 与离线对照） |
| `--quality low` | 开发用低画质档（`TSP_QUALITY=low` 等效）：4K 皮肤、细节远层 256²、地形 patch 8、关 MSAA，并并行加载素材；观感接近高画质、启动快约一半 |
| `--predict <n>` | 预测轨道最多段数（含当前段，1–8，默认 4；等价于 ESC → SETTINGS 里调整） |
| `--menu` / `--settings` / `--track` | 调试用：启动即打开暂停菜单 / 设置页 / 地图视图镜头跟踪飞船（正常用 ESC、地图视图 F） |
| `--node-markers` | 调试用：强制打开升/降交点（AN/DN）标记（默认关闭；设置页 `AN / DN markers` 开关，Ap/Pe 始终显示） |
| `--map-yaw <弧度>` / `--map-pitch <弧度>` | 调试用：指定地图视图初始机位（目检标记遮挡等） |
| `--minimize-test` | 调试用：第 60 帧最小化、第 150 帧恢复（配 `--frames 240` 回归最小化/恢复不崩） |
| `--pause-test` | 调试用：第 20 帧故意错位姿态并开 SAS，第 30 帧 `/` 暂停，第 40–45 帧乱按 W/Shift/Z/T/R/G，第 90 帧比对姿态/油门/发动机/SAS/RCS 不变（配 `--orbit --frames 120`） |
| `--vab` | 启动即进入 VAB（96×72×135 m 无贴图车间 + 左侧部件竖栏）；`--vab-demo` 预放整船目检；`--vab-menu` 启动即打开 VAB 菜单 |
| `--vab-side-demo` | 调试用：整船再侧贴一个贮箱到主贮箱侧面，目检侧贴 |
| `--vab-tools-test` | 调试用：VAB 建造工具自检（对称 4 份侧贴 → 5 件、3.02 m 半径环、资源装填改写、对称组联动平移、三轴手柄投影出 X/Y/Z 三轴；日志 `[vab-tools-test] PASS`，可配 `--shot` 目检：帧 16 起切 ROTATE 展示三轴环） |
| `--vab-launch-test` | 调试用：堆好整船 → 保存 craft → 走 LAUNCH 流程切到飞行（配 `--frames 90`，日志有 `[vab-launch]`） |
| `--vab-test` | 调试用：VAB 自检（首件悬浮 / 节点吸附 / 拿起改接 / 取消还原 / 镜头，配 `--frames 100`，日志应有 `[vab-test] PASS`） |
| `--stage-test` | 调试用：分级自检（第 12 帧模拟按空格 + 满油门，日志 `[stage-test] before ...` / `[stage] fired ...` / `PASS`，配 `--orbit --frames 80`） |
| `--sep-test` | 调试用：分离环自检（配 `--orbit --craft data/crafts/two-stage.craft --frames 90`：触发含分离环的级后拆成两艘、优先控制有控制模块的上半级、两半按分离速度远离，日志 `[sep]` 与 `[sep-test] split/drift PASS`） |
| `--sep-test-wait-collision` | 与 `--sep-test` 同用：等宽相触发碰撞域（两船已挨在一起）后再触发分级，验证分离出的两半不会被碰撞粘住（可配 `--collision-test` 快速复现） |
| `--target-test` | 调试用：目标参考系与地图右键菜单自检（设定航天器/天体目标、TARGET 相对速度、天体屏幕拾取、清目标后回退 ORBIT，配 `--orbit --frames 60`，日志应有 `[target-test] ... PASS`） |
| `--part-menu-test` | 调试用：飞行视图部件右键自检（投影各部件中心→`PickPartAtScreen` 反查应命中自身、面板含模块字段与贮箱液氢/液氧进度条数据、渲染高亮下标与选中一致，配 `--orbit --craft saves/tulsat-1.craft --frames 40`，日志 `[part-menu-test] pick/menu/highlight PASS`） |
| `--fleet-close <米>` | 调试用：把 Tunar Relay 放到 Tulsat-1 径向偏开指定距离的同轨道上（两船同屏可见；场景自动按轨道起步） |
| `--collision-test` | 调试用：按真实船体轴向长度留 8 m 间隙、以 6 m/s 轴向接近（逐零件复合碰撞体），日志 `[collision] begin/impact/release` 与 `[collision-test] impact PASS` / `after PASS`（配 `--frames 240`；配 `--craft <文件>` 时 Tunar Relay 复用同一装配体） |
| `--collision-test-side` | 调试用：两船沿船体侧向（侧挂助推器方向）错开到外侧零件刚好接触、芯级留空，以 3 m/s 横向靠拢，验证侧挂零件各自碰撞箱（配 `--craft` + `--frames 300`） |
| `--multi-test` | 调试用：多航天器自检（两船初始化 / Tunar 轨道探针 / 地图标记命中 / Control 切换 / 往返切回，配 `--frames 120`，日志应有 `[multi-test] ... PASS`） |
| `--fleet-craft <文件>` | 把场景里**两艘船**（Tulsat-1 与 Tunar Relay）的初始载具都换成该 craft 存档；同时给 `--craft` 时主船用 `--craft`、Tunar Relay 用 `--fleet-craft` |
| `--craft <文件>` | 启动时加载 craft 文件（VAB `SAVE` 生成的 `saves/*.craft`）作为飞行载具；与 `--vab` / `--vab-launch-test` 同用时会先把该 craft 载入 VAB（用来复现多部件保存→发射） |
| `--time <秒>` | 调试用：初始游戏时刻（如 `21600` = 6 小时后，目检自转相位/落点） |
| `--speed-orbit` | 调试用：速度读数启动即 ORBIT 口径（默认 SURFACE，点击可切） |

运行中按键：`Space` 触发下一分级（启动该级发动机 / 触发该级分离环；此前空格无绑定）；`ESC` 打开暂停菜单（继续 / 设置 / 退出，打开即暂停）；`/` 暂停/恢复时间（不呼出菜单，暂停时冻结姿态、油门、发动机、SAS/RCS 等飞船操纵，仍可切镜头/视图）；地图视图 `F` 切换镜头跟踪航天器；
轨道上的 Pe / Ap 标记与 SOI 进/出界点（`Enter SOI` / `Exit SOI`）**仅地图视图显示**；`AN / DN` 标记默认关闭，
可在设置页 `AN / DN markers` 单独打开（Ap/Pe 始终显示）；悬停显示数值（AN/DN 额外显示轨道倾角 `inc`），
左键常驻（再点取消）；标记的字符会被行星/天体遮挡，也会被左侧信息栏与导航球等 UI 覆盖；
高度/速度与导航球在地图视图也显示。
分级 HUD 在飞行与地图视图都位于**右侧**、导航球与速度读数的正上方（与速度列同轴居中，底边贴着速度数值上方），最下面一张是下一次 SPACE 触发的级。

VAB（`ESC → ENTER VAB`）：车间是 96 m × 72 m × 135 m 的无贴图空间，左侧竖栏列出 `data/parts/*.cfg` 定义的全部零件
（当前 9 个，随 `data/parts/*.cfg` 自动增加）。载具是一棵以**首件为根**的树：
- 空场景点竖栏部件 → 根部件悬浮在车间半空；再点竖栏部件进入携带，鼠标指向已放部件：
  - 指向**顶/底端**（端帽或上下两端）→ 吸附到堆叠节点（顶部/底部，被占用自动改试另一节点）；
  - 指向**中段侧壁** → 侧贴到该部件侧面（径向偏开、保持竖直）。
  点击确认放置；右键 / `ESC` 取消。没指向部件时只是自由预览，不能确认。
- **点击已放部件会连同它的整棵子树一起拿起**，移动时子部件跟着动；取消会整棵树放回原位。
- 右上角 `LOAD` / `SAVE` / `LAUNCH` / `EXIT VAB`：`SAVE` 写入 `saves/tulsat-1.craft`，`LOAD` 读回，
  `LAUNCH` 保存后把当前装配直接投入飞行（母星阳面地面开局）。也可以用 `--craft <文件>` 在启动时加载 craft。
- 拖动空白处绕中心竖轴旋转、滚轮上下移动、`Shift+滚轮` 缩放。竖栏图标直接用零件 3D 模型渲染。

多航天器：场景默认同时存在两艘——母星轨道的 `Tulsat-1` 与 Tunar 120 km 圆轨道的 `Tunar Relay`。
同一时刻只有一艘受控（键盘、油门、SAS、时间加速只作用于当前受控船；其余船按同一游戏时间推进解析轨道）。
地图视图中每艘船都有标签与标记，左键或右键点击标记在鼠标旁弹出菜单，菜单内 `Control` 切换受控船、`Set Target / Clear Target`
设定或清除目标；右键点击星球弹出天体菜单（`Set Target / Clear Target`、`Focus`）；点击空白处或 `Close` 关闭。
**飞行视图右键点单个部件**：该部件高亮为亮黄色，鼠标旁弹出部件信息面板——基础信息（干质量、直径、长度、中心高度、
侧贴偏移、父部件、级号）与各模块信息（`[ENGINE]` 推力/比冲/排气速度/流量/喷口/面积比/羽流长度/是否激活，
`[TANK]` 容量与**液氢/液氧资源进度条**（条上写 `LH2 214.3 / 214.3 kg`、`LOX 1285.7 / 1285.7 kg`，燃烧后实时下降），
`[COMMAND]` 是否载人，`[REACTION WHEEL]` 力矩/动量/功耗，`[BATTERY]` 电能进度条 `EC 500.0 / 500.0`，
`[DECOUPLER]` 弹射力/是否已触发，`[THERMAL]` 吸收率/发射率/热容/耐温/烧蚀参数等）。
面板**可拖动**（拖标题行）、**可固定**（`Pin`：点外面不关闭，再点 `Unpin` 或 `Close` 解除）、
默认**收起细节**（`Details` 存位置/偏移/父件/级号，各模块 `parameters` 存性能参数；发动机 `Active`/`Fueled`、
分离环 `Fired` 等运行态与资源进度条常驻）。右键另一个部件切换选中；未固定时右键空白或左键点菜单外关闭。

资源系统：贮箱装 **液氢 + 液氧**（质量比 1:6，`tank.cfg` 的 `liquidHydrogen` / `liquidOxygen` 显式声明容量，
未写时按 1:6 拆 `capacity`）；`VesselResources` 按部件/资源记录容量与存量，初始按总加注量均匀填充、
消耗时按混合比并从各贮箱按存量比例抽取；发动机/RCS 的推进剂总质量 `PropellantMass` 等于各资源之和，
物理性能与旧单一标量口径一致。
**分离器隔离**：带 `decoupler` 模块的部件把零件树切成互不相通的资源段（分离环本身不属于任何段）；发动机只能抽取
所在段的推进剂（该段没油时这台发动机不产生推力/羽流，其它段照常），分离时两半按各自资源段的**实际存量**带走推进剂。
**电能（EC）**：控制模块内置 `battery`（500 EC），电池部件 3600 EC；`VesselResources` 按部件记录容量与存量（初始加满、
不计入船质量 `PropellantMass`），部件菜单 `[BATTERY]` 下显示黄色 EC 进度条与 `EC 500.0 / 500.0` 数值。
**反作用轮动作时极少量扣电**：按施加力矩占最大力矩的比例 × `reaction-wheel` 模块 `powerDraw` ×
`Vessel.ReactionWheelEcPerWattSecond = 1e-4` 扣 EC（满力矩 400 W ≈ 0.04 EC/s，不动不耗）；目前 EC 只记账/显示，耗尽不会禁用轮子。
设定目标后 HUD 速度读数可点击切到 **TARGET** 口径（相对目标的绝对速度差，导航球速度标记同步），地图上目标标 `[T]`。

VAB 车间（`--vab` / 暂停菜单 ENTER VAB）建造工具：
- **对称建造**：顶栏 `- SYM N +` 选 1–10 份（`VabCraft.SymmetryCount`）；侧贴（或非轴线位置）放置时整棵子树围绕对称轴每 2π/N 复制一份，
  这些副本属于**同一个对称组**并保持联动：点击任一副本拿起时整组（含各自子树）一起离开场景，重新放下时整组按新位置同步生成，
  取消则整组还原、拖到删除区整组删除；在对称部件上再加子部件时，父组有多少份就同步生成多少份子部件（对齐到每个父副本）；
  移动/旋转、资源装填、分级调整也都整组同步。对称轴默认取根部件轴线（`CENTER ROOT`），点 `PICK` 再点任一已放部件可把轴设到它的轴线（`CENTER PART`）。
- **侧贴角度吸附**：`ANGLE` 按钮循环 免费(0) / 5° / 15°（默认）/ 30° / 45°，绕目标轴按步长取整。
- **零件右键资源菜单**：右键已放部件弹出面板（`[Tank] LH2/LOX`、电池/控制舱 `EC` 进度条），按住进度条左右拖动即可设定该部件携带量
  （0..容量，对称组同步）；菜单可关闭；改动随 craft 的 `lh2/lox/ec` 键保存并用于发射（`VesselResources` 按部件装填；EC 不计推进剂质量）。
- **平移/旋转三轴手柄**：`MOVE` / `ROTATE` 后先点击部件选中（选中对称组时整组高亮），选中处出现 **X/Y/Z 三轴手柄**：
  移动是三根带箭头的轴（拖哪根就只沿哪根世界轴平移），旋转是三个彩色轴环（拖哪个环绕对应轴旋转）；
  部件不再"拿在手上直接拖"。**平移箭头与旋转轴环都画在选中部件自身的几何中心**；旋转是绕该中心**真正改变部件姿态**
  （部件会倾斜，不再一直竖直）：`WITH PARTS / SINGLE` 决定子树是否一起刚性绕该中心转（子件位置与姿态同步）。
  **对称组按"保持对称"方式变换**：平移把位移换算到选中副本的径向/切向/竖直局部坐标，再按各副本方位角旋转到各自坐标系
  （沿径向拖四份一起张开、沿切向拖整圈同步绕轴挪、沿 Y 拖一起升降），不会所有副本朝同一世界方向把环打歪；旋转用共轭映射
  `R_y(δ)·旋转·R_y(−δ)` 作用在各副本姿态上（四份各自绕自身中心倾斜、姿态仍保持环绕对称），对称中心始终留在对称轴上。
  部件姿态随 craft 存为 `rot = x y z w` 并在重新载入 VAB 时恢复；**飞行期与 VAB 一致**：`PartInstance.Orientation` 一路传到
  飞行渲染（glTF 用逐件局部矩阵、程序化网格按姿态旋转）、发动机推力方向（`EngineMount.ThrustAxis` 沿安装轴，倾斜发动机斜着推）、
  喷口位置与尾焰方向、碰撞体（Bepu 复合体各件带姿态）、惯量张量（自身惯量按姿态旋转）、着陆接触环与分离重建（保留姿态）。
  携带对称组时不再画全不透明的副本幽灵预览（曾表现为平移时"重影"）。
  对称组会随 craft 保存（`symGroup/symIndex/symCount`）并在载入后恢复联动；旧存档没有这些字段时按几何环自动重建分组。
  尾焰上限 `Scene.MaxPlumes = 50`（原来 8→16，按需求提到 50，多发动机不再截断尾焰）。
  **工具与转视角互斥**：只有左键按在空白画布才拖相机绕视角，按在 UI 面板/三轴手柄/已放部件/携带中都不会转视角；
  工具模式下拖动空白处转视角不会清掉当前选中。`ESC` 退出工具。
- **拖动删除**：点起已放部件拖到右下角 `DROP TO DELETE` 区域松手，删除该部件及其子树（对称组整组删除；右键/`ESC` 仍是取消并还原）。
- **灯光/预览**：整体打光均匀——环境光抬高到统一的中等亮度（天花板不再被顶灯贴脸打爆），主光挪到房间中段并压低，
  建造区周围再围 4 盏小范围工作灯给零件塑形，墙面/顶部/底部明暗一致且不再整体发暗；
  零件栏/信息框的 3D 预览用 **Unlit 预览材质**（固定相机空间棚灯，忽略房间灯/环境光），镜头怎么转图标打光都不变；
  VAB 内放置件使用低金属度材质副本避免背光面全黑。VAB 镜头俯仰范围扩大到约 −72°…+77°（拖动空白处上下看向上/向下看），
可以直接从下往上看到火箭底部；注视点贴近地板/天花板时俯仰角会自动收窄以保持相机不出房间。

VAB 装配用**连接节点**：每个零件有顶/底两个带方向（外法线）的节点，只有外法线相对的两个节点能接（竖直件默认底接顶；
同向的顶-顶要把其中一件翻 180° 才接得上），夹角超过 45° 拒绝；接上后新零件顺着被接件倾斜而不是保持竖直。
头锥没有顶部节点（只能底接），其余部件顶/底都有节点。拿取零件时所有已放部件的空闲节点和拿取件自身节点都会显示
（圆环+法线短线，吸附中的变黄）；交互是**点击拿起 → 跟随光标 → 再点一下放置**（**场景为空时第一个零件点击后直接放在房间中心**，
不跟随光标；没吸附也能自由放在边上，不连主装配体、
不入 craft；**悬空自由放置不会生成对称副本**，只有接上主装配体时对称数量才生效）；删除零件改为携带时点击右下删除区即可
（根部件也能删）；**按住 Alt 左键点击部件**可复制该部件及全部子部件（原件留在原地，复制件进入携带再放置）。旋转工具的支点：
头锥绕底面中心、发动机绕顶面中心、其余绕自身中心；零件栏底部 `ANGLE` 步长（0/5/15/30/45°）同时用于侧贴角度吸附与
旋转工具旋转吸附，左键正向循环、右键反向。**零件栏**是 3 个一行的正方形 3D 预览框（可滚轮滚动，`--vab-scroll-test`
重复零件测滚动），右键零件弹出信息框（更大 3D 预览、名称、几何/质量、简介、模块参数）；**对称与角度工具**
（SYM -/+、CENTER ROOT/PART、PICK、ANGLE）在零件栏底部，顶部工具条只留 MOVE [1] / ROTATE [2] / WITH PARTS
（快捷键 `1` = MOVE、`2` = ROTATE，再按一次关闭）。零件目录含全部 9 个零件：**侧向分离器没有顶/底节点
（`stackNodes=false`）只能侧贴**；所有零件侧贴时统一**局部 -X 面贴着被贴件、局部 +X 朝外**（带杆件的一侧如侧向分离器
始终朝外，贮箱等各方位也是同一面朝外）。

船与船之间有碰撞：**每个零件各自有碰撞体**（圆柱/扁圆柱/截锥凸包，与地面 Bepu 接触共用 `PartCompoundShape`，不做整船胶囊/包围盒近似）。
两船接近时由逐零件包围球宽相触发 `VesselCollisionWorld`（Bepu 刚体），两船暂停解析轨道、由刚体求解器逐 tick 演化，
接触结束后再按最终状态重新拟合解析轨道；进入碰撞域期间时间加速压到 1x。只处理解析滑行阶段的船；地面接触仍走 Bepu。

分级（KSP 风格）：
- 每个部件可有分级动作：`engine` 模块 → 发动机启动，`decoupler` 模块 → 分离环启动（三个分离环 cfg 已挂 `decoupler`）。
  默认级号按树自动推导：底部/后面级先触发，分离环与它上面那一级共享一级（如两级串联：stage 1 仅下发动机，
  stage 2 分离环 + 上发动机；侧挂助推器：stage 1 助推发动机，stage 2 侧分离器 + 芯级发动机）。
- 分离环触发时真正拆成两个航天器：**分离环上方**（堆叠分离环）或外侧挂载（侧分离器）的部件脱出成为新船，分离环本体与
  下方/芯级留在原船；两半继承分离瞬间的质心位置、速度、姿态与分级状态（已点火发动机保持点火，已触发分离环不重复），
  推进剂按各自贮箱容量比例分配，沿分离方向获得等动量冲量（`ejectionForce × 0.25 s`）。控制权**优先给带控制模块的那一半**
  （两边都有/都没有时留在原船一半）；新船会出现在舰队与地图标记里，可随时切换控制。切换受控船的瞬间飞行镜头会从旧视角
  平滑滑到新船（0.65 s smoothstep，不硬切）。
- **级间段罩**：凡是发动机正下方紧贴分离环（堆叠接触面），会自动生成一个内部空心的薄壁圆柱罩：外径与上级/分离环齐平
  （3 m 件就是 Ø3.00 m，不凸出台阶），内径 = 发动机喷口半径 + 2 cm（3 m 件 Ø2.44 m，留 2.8 环厚），轴向从分离环顶面罩到
  发动机顶面（上级底面）把两级衔接起来。罩子零干质量、只负责外形与碰撞（一圈切向盒子组成的空心环碰撞体，Bepu 地面接触与
  船-船碰撞共用），VAB 车间与飞行视图都显示；分离时罩子归属分离环，跟着分离环留在原船那一半。
- VAB 右侧 `STAGING` 面板列出各级（`STAGE 1` 在最下面，最先触发；`FIRST` 标记），每条动作旁 `^` / `v` 调整它到相邻
  更后 / 更早的级；空级自动删除并重排。首次调整会把自动分级物化成显式级号并随 `SAVE` 写入 craft 的 `stage = n`
  （旧 craft 无该字段则仍自动推导）。
- 飞行/地图视图左下（面板右侧）显示剩余分级：最下面高亮 `NEXT [SPACE]` 的是下一次按空格触发的级；未激活级的发动机
  不产生推力/尾流，压油门也不会点火；按空格激活该级后即可用 `Z`/`X`/`Shift`/`Ctrl` 控制油门。

部件数据驱动：几何/质量与每个功能（`engine`/`gimbal`/`tank`/`command`/`reaction-wheel`/`rcs`/`thermal`/`battery`/`decoupler`）
都写在 `data/parts/*.cfg` 的 `PART { ... MODULE { ... } }` 里；测试发动机比冲为 **1630 s**。

轨道预测按 KSP 的 patched conics 风格绘制：Tulth 转移到 Tunar 时，Tunar 的飞掠双曲线贴在 **Tunar 当前所在位置**，
并标出进入/离开 Tunar SOI 的两个点与时间（悬停/常驻可看）。

天体自转：Tulth 24 h、Tunar 潮汐锁定（= 公转周期）、Tolar 25.4 天；地图球体与飞行视图地形随自转转动。
HUD 速度读数点击在 **SURFACE（相对自转地面 v−Ω×r；贴地静止为 0）**、**ORBIT（相对天体中心惯性速度）** 与
**TARGET（相对目标航天器/天体的绝对速度差；未设目标时自动跳过）** 之间切换，
导航球的速度标记与 **SAS 六个方向模式（Prograde/Retrograde/Normal/AntiNormal/RadialOut/RadialIn）** 都跟随所选口径
（SURFACE 用相对地面速度 v−Ω×r，ORBIT 用相对轨道/中心惯性速度，TARGET 用相对目标速度；三者同步切换，机动节点跟踪仍用轨道系）。
SAS 另有 **Target（朝向目标）** 与 **Anti-Target（目标反向）** 两个选项（需先在地图右键菜单设定目标；未设目标时按钮禁用）。

截图验收只认 `--shot` 的回读结果（不依赖窗口是否被遮挡），统一落在 `artifacts/screenshots/`；
`tools/TSP.Shot` 可以裁剪放大，`TSP.Shot --diff a.png b.png` 给出变化像素占比与差异图。

## 验证

```powershell
scripts\run-tests.cmd                      # xunit + 渲染冒烟，一次跑完
dotnet build TSP.slnx                      # 只构建
dotnet run --project tests/TSP.Render.Smoke  # 只跑渲染冒烟（含尾焰全高度段回归）
```

渲染器冒烟覆盖相机相对提取、图元拓扑与绕序、相机矩阵、点光阴影面映射、透明排序、BRDF LUT、
尾焰点火/曲线/模板/激波站位与“海平面到真空的形状有限性与有序性”回归；不需要显卡。

## 素材与网络

- 地表细节贴图（`data/terrain/detail/`）和指纹已入库，clone 下来直接能跑。
- 高度图与彩色图（`data/terrain/<body>/`）不入库，首次启动按固定种子现生成，4096×2048 要算几秒；
  生成 `terrain.meta` 之后走缓存。
- NuGet 拉不到包时，复制 `NuGet.Config.example` 为 `NuGet.Config` 按需改代理或镜像。
