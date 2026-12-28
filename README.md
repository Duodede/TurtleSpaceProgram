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
| `scripts/` | 启动脚本（见下） |
| `data/terrain/` | 地形素材（高度/颜色图首次启动现生成，细节贴图入库） |
| `data/models/` | 零件模型清单 `manifest.json` 入库；glTF 资产走 GitHub Releases，由 `scripts\fetch-models.cmd` 拉取校验 |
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
| `--time <秒>` | 调试用：初始游戏时刻（如 `21600` = 6 小时后，目检自转相位/落点） |
| `--speed-orbit` | 调试用：速度读数启动即 ORBIT 口径（默认 SURFACE，点击可切） |

运行中按键：`ESC` 打开暂停菜单（继续 / 设置 / 退出，打开即暂停）；`/` 暂停/恢复时间（不呼出菜单，暂停时冻结姿态、油门、发动机、SAS/RCS 等飞船操纵，仍可切镜头/视图）；地图视图 `F` 切换镜头跟踪航天器；
轨道上的 Pe / Ap 标记与 SOI 进/出界点（`Enter SOI` / `Exit SOI`）**仅地图视图显示**；`AN / DN` 标记默认关闭，
可在设置页 `AN / DN markers` 单独打开（Ap/Pe 始终显示）；悬停显示数值（AN/DN 额外显示轨道倾角 `inc`），
左键常驻（再点取消）；标记的字符会被行星/天体遮挡，也会被左侧信息栏与导航球等 UI 覆盖；
高度/速度与导航球在地图视图也显示。

轨道预测按 KSP 的 patched conics 风格绘制：Tulth 转移到 Tunar 时，Tunar 的飞掠双曲线贴在 **Tunar 当前所在位置**，
并标出进入/离开 Tunar SOI 的两个点与时间（悬停/常驻可看）。

天体自转：Tulth 24 h、Tunar 潮汐锁定（= 公转周期）、Tolar 25.4 天；地图球体与飞行视图地形随自转转动。
HUD 速度读数点击在 **SURFACE（相对自转地面 v−Ω×r；贴地静止为 0）** 与 **ORBIT（相对天体中心惯性速度）** 之间切换，
导航球的速度标记与 **SAS 六个方向模式（Prograde/Retrograde/Normal/AntiNormal/RadialOut/RadialIn）** 都跟随所选口径
（SURFACE 用相对地面速度 v−Ω×r，ORBIT 用相对轨道/中心惯性速度；机动节点跟踪仍用轨道系）。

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
