# TurtleSpaceProgram (TSP)

KSP 风格的围绕龟龟展开的 3D 航天模拟游戏，使用VibeCoding开发。

技术选型、设计边界与已否决方案见 [`docs/decision-log.md`](docs/decision-log.md)；
渲染器合并进本仓库的决策与回滚点见 [`docs/adr/0012-render-merge.md`](docs/adr/0012-render-merge.md)。

## 仓库长什么样

| 路径 | 内容 |
| --- | --- |
| `src/TSP.Core` | 玩法与物理层：轨道、机动节点、转移规划、零件、Bepu 地面接触、程序化地形（headless，不引图形包） |
| `src/TSP.Viewer` | 可执行程序：窗口、帧循环、ImGui 面板（正在移植到新渲染器） |
| `src/ProjectTurtle.Render` | HDR 前向 PBR 渲染器：阴影、IBL、反射、SSR、bloom、尾焰与运行期求解器 |
| `tests/TSP.Core.Tests` | 单元测试（xunit） |
| `tools/TSP.*` | CLI：数值体检、地形素材重生成、截图裁剪 |
| `data/terrain/` | 地形素材 |

## 怎么跑起来

需要：**.NET 10 SDK**、Vulkan 1.3 驱动。

```
双击 run-viewer.bat
```

它自己会 `dotnet build`（Release）再启动；退出后打印日志尾部与最后到达的阶段，不会一闪而过。

等价的分步命令：

```powershell
dotnet build TSP.slnx                  # 解决方案：3 个 src + 1 个 tests + 2 个 tools 工程
dotnet test TSP.slnx                   # 单元测试，headless，不需要显卡
dotnet run --project src/TSP.Viewer    # 直接跑 viewer（开关原样透传）
dotnet run --project tests/ProjectTurtle.Render.Smoke   # 渲染器 headless 冒烟，退出码 0 = 全过
```

`run-tests.bat` 跑全量单元测试；`open-log.bat` 打开最新一份 `logs/viewer-*.log`。

常用开关（接在 `run-viewer.bat` 后面，或接在 `dotnet run --project src/TSP.Viewer --` 后面）：

| 开关 | 作用 |
| --- | --- |
| （默认） | 地面起步：船放在母星阳面地表，地面接触由 Bepu 解算；相机是飞行视图 |
| `--orbit` | 回到轨道起步（合并前的主分支行为） |
| `--map` | 地图视图（星系全景、轨道规划）。飞行视图是默认，不需要额外开关 |
| `--shot <路径>（写 PNG）` | 在第 40 帧把**渲染结果本身**回读成 24 位 PNG 后退出；配合 `--shot-frame <n>` 换帧号 |
| `--burn <秒>` | 启动后满油门燃烧指定时长（无人值守的点火验证） |
| `--demo` / `--demo --hold` | 自动规划并执行 Tulth→Tunar 转移；`--hold` 停在节点上目检 |
| `--alt <km>` / `--ma <度>` / `--inc <度>` | 初始轨道高度 / 平近点角 / 倾角（目检地形与极轨） |
| `--inspect <天体>` / `--distance <米>` | 把相机搬到指定天体旁目检，`--distance` 覆盖视距 |
| `--side-velocity <m/s>` / `--coast` / `--stress` / `--spin <度/秒>` | 贴地横飞 / 只点火滑行 / 压力测试 / 绕焦点匀速转 |
| `--no-bepu` | 地面接触退回自研弹簧-阻尼模型 |
| `--no-attitude` | 关闭姿态物理 |
| `--no-terrain-cache` | 关掉地形 patch 缓存（A/B 基线，帧率会明显下降） |

截图验收只认 `--shot` 的回读结果（不依赖窗口是否被遮挡）；`tools/TSP.Shot` 可以裁剪放大，
`TSP.Shot --diff a.bmp b.bmp` 给出变化像素占比与差异图。

渲染器的 headless 冒烟检查在 `tests/ProjectTurtle.Render.Smoke`：普通可执行程序，退出码 0 表示全过，
非 0 会打印失败项与原因；它只引用 `ProjectTurtle.Render`，不需要显卡。
这个工程**还没加进 `TSP.slnx`**，所以 `dotnet build TSP.slnx` 不覆盖它，要单独 `dotnet run`。
动态画面的回归手段仍是开窗 + 多视角 `--shot` 目检 + 差异图对比。

关于素材：

- 地表细节贴图（`data/terrain/detail/`）和指纹已入库，clone 下来直接能跑。
- 高度图与彩色图（`data/terrain/<body>/`）不入库，首次启动按固定种子现生成，
  4096×2048 要算几秒；生成了 `terrain.meta` 之后就走缓存。
- NuGet 拉不到包时，复制 `NuGet.Config.example` 为 `NuGet.Config` 按需改代理或镜像。
