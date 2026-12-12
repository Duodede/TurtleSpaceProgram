# TurtleSpaceProgram (TSP)

KSP 风格的围绕龟龟展开的 3D 航天模拟游戏，使用VibeCoding开发。

技术选型、设计边界与已否决方案见 [`docs/decision-log.md`](docs/decision-log.md)。

## 怎么跑起来

需要：**.NET 10 SDK**、Vulkan 1.3 驱动。

```
双击 run-viewer.bat
```

它自己会 `dotnet build` 再启动。`run-tests.bat` 跑全量单元测试。

常用开关（接在 `run-viewer.bat` 后面）：

| 开关 | 作用 |
| --- | --- |
| （默认） | 开局把船放在母星阳面地表，地面接触由 Bepu 解算 |
| `--orbit` | 回到轨道起步（合并前的主分支行为） |
| `--no-bepu` | 地面接触退回自研弹簧-阻尼模型 |
| `--no-attitude` | 关闭姿态物理 |

关于素材：

- 地表细节贴图（`data/terrain/detail/`）和指纹已入库，clone 下来直接能跑。
- 高度图与彩色图（`data/terrain/<body>/`）不入库，首次启动按固定种子现生成，
  4096×2048 要算几秒；生成了 `terrain.meta` 之后就走缓存。
- NuGet 拉不到包时，复制 `NuGet.Config.example` 为 `NuGet.Config` 按需改代理或镜像。

