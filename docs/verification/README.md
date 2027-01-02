# 画面分层验证手册（AI 与人工共用）

做任何画面、渲染层、材质、特效或相机相关改动时使用这套工具。它只拍你明确点名的层，默认不落项目产物目录，收尾一条命令清理。

> 层 ID 的完整清单只有一份：运行 `scripts\verify.cmd --list`。本文只给少量示例，避免文档过期。

## 1. 三条硬语义

1. **只拍请求的层**：`--layer` 必填。要整体合成必须自己写 `--layer all`；脚本不会偷偷补拍。
2. **严格隔离**：没选的层不遮挡、不投影、不进反射/折射。想验证两层交互就写联合层，例如 `terrain+atmosphere`、`plume+bloom`。
3. **隔离图不可相加**：遮挡、混合、色调映射发生在合成之后；整体效果永远以显式拍的 `all`（或 `all` 减去若干层）为准。

支撑 pass（阴影、探针、平面反射、气流深度图、尾焰求解器）不需要 AI 选：由 `LayerFramePlan` 按选中层自动决定，并只使用同样被选中的对象。
曝光、ACES、当前抗锯齿设置始终生效。

## 2. 快速开始

```bat
scripts\verify.cmd --list
scripts\verify.cmd --help

rem 只拍尾焰
scripts\verify.cmd --quality low --size 960x540 --burn 8 --distance 18 --shot-frame 35 --no-audio --layer plume

rem 同一帧里分别拍 terrain、terrain+atmosphere、all（逗号 = 多张，按需显式写）
scripts\verify.cmd --quality low --map --inspect tulth --distance 5500000 --shot-frame 20 --no-audio --layer terrain,terrain+atmosphere,all

rem 自由相机拍星球，不带火箭、HUD 和轨道线
scripts\verify.cmd --quality low --size 960x540 --time 21600 --shot-frame 20 --no-audio --cam-frame body:tulth --cam-target geo:20,110,0 --cam-orbit 30,25,5500000 --layer all-vessel-ui-lines

rem 任务收尾清理当前会话
scripts\verify.cmd --done
```

其余参数（`--quality`、`--map`、`--inspect`、`--burn`、`--reentry`、`--aurora-view`、`--vab-demo`、`--shot-frame`、`--size` 等）原样交给 Viewer。
脚本自己管理截图输出路径，**不要再传 `--shot`**。

## 3. 层表达式

- 逗号 `,`：同一冻结帧里拍多张，每一段是一张独立图。只写一段就是一张图。
- `+`：联合进同一张图。例：`terrain+atmosphere`、`plume+bloom`。
- `-`：从左边排除。例：`all-vessel-ui-lines`（不要船、HUD、屏幕线）。
- `all`：全部可见层。必须显式写；工具不会自动追加。

未知 ID、空表达式、多余运算符直接退出码 2 并打印合法 ID，不会回退成 `all`。

效果层可能需要源层才有内容：`bloom` 单独拍可能全黑；`atmosphere` 单独拍只是散射场，要看它如何作用于地形请拍 `terrain+atmosphere`。manifest 和终端会给出 warning，但不会替你加层。

## 4. 自由相机

相机与层是两个独立维度：相机决定“从哪里看”，层决定“画面上留下什么”。自由相机不跟船，也不要求船入镜。

**坐标帧** `--cam-frame`（默认 `world`）：

| 值 | 原点与轴向 |
| --- | --- |
| `world` | 模拟世界坐标，单位米，`double` |
| `body:<天体ID>` | 天体中心为原点、体固连轴；相机随天体自转贴住同一地点 |
| `vessel` | 当前活动飞船中心为原点、飞船局部轴；只有显式用它才跟船 |

**取景**（二选一）：

- 直接给：`--cam-eye <坐标> --cam-target <坐标>`
- 环绕给：`--cam-target <坐标> --cam-orbit <方位角>,<仰角>,<距离>`
  - 角度为度，距离为米；方位角从帧的 +X 起绕 +Y，仰角向上。
  - 相机位置 = 目标点 + 球坐标偏移。

**坐标写法**：

- 直角坐标：`x,y,z`（米）。
- 地理坐标：`geo:纬度,经度,海拔`（度、度、相对天体平均半径的米数），只在 `body:<id>` 帧合法。

**其它参数**：`--cam-roll <度>`、`--cam-fov <度>`（5–120，默认沿用游戏视野）、`--cam-near <米>`、`--cam-far <米>`（默认按目标距离和天体尺度自动算）。
默认上方向按目标点的当地径向（body 帧）、世界 +Y（world 帧）或飞船局部上方（vessel 帧）；视线与上方向重合时自动换备用轴。
VAB 室内仍用 VAB 相机，自由相机对飞行/世界视图生效；极光固定机位等旧机位会被自由相机覆盖并在日志里留一行。

**常用配方**：

```bat
rem 看飞船：以飞船局部坐标 target=(0,6,0)，从侧面 35 m、仰角 15°
scripts\verify.cmd --quality low --size 960x540 --shot-frame 35 --no-audio --cam-frame vessel --cam-target 0,6,0 --cam-orbit 90,15,35 --layer all

rem 看星球：Tulth 体固连坐标 (20°N, 110°E) 地表上方 5500 km 处回看
scripts\verify.cmd --quality low --size 960x540 --time 21600 --shot-frame 20 --no-audio --cam-frame body:tulth --cam-target geo:20,110,0 --cam-orbit 30,25,5500000 --layer terrain+ocean+clouds+sky+atmosphere

rem 直角坐标直拍
scripts\verify.cmd --shot-frame 20 --no-audio --cam-frame body:tulth --cam-eye 0,8000000,0 --cam-target 0,0,0 --cam-fov 35 --layer terrain
```

## 5. 产物、临时文件与清理

- 默认输出在 `logs\verify\<session>\runs\<timestamp>-<pid>\`（`logs/` 已 gitignore，Viewer 子进程在受限环境也能写）。
- 每张图命名 `NN-<表达式>.png`，旁边是 `manifest.json`；终端打印 `SHOT=` 和 `MANIFEST=` 绝对路径。
- **收尾必须执行** `scripts\verify.cmd --done`：删除当前会话的全部临时图、manifest 和目录。
- 每次调用自动保留当前会话最近 20 次运行，并回收 `logs\verify\` 下 24 小时未更新的其它会话；失败的临时运行立即删除。
- `TSP_VERIFY_SESSION=<名字>` 可指定会话名（字母数字及 `. _ -`）。并行任务用不同会话名，避免互相清理。
- `--save <目录>` 是唯一会长期保留的导出方式；只有用户要求保留证据或交付时才用，不参与自动清理。

`manifest.json` 记录：catalog 版本、原始命令行、视图、帧号、模拟时间、分辨率、是否为临时文件、请求是否同帧、解析后的相机（eye/forward/up/right、FOV、近远平面），以及每张图的表达式、实际层、文件、warning、实际执行的可见/支撑 pass。

## 6. AI 标准工作流

1. 不确定层 ID 或语法：`scripts\verify.cmd --list` / `--help`。
2. 需要哪层拍哪层：`scripts\verify.cmd <原场景参数> --layer <层表达式>`；整体验收再显式拍 `--layer all`，不要自动拍一堆。
3. 机位不合适加 `--cam-*`：想不带船/不跟船就用 `world` 或 `body:<id>`，再用层表达式排除 `vessel / ui / lines`。
4. 看隔离图定位问题，再对照 `all` 验证合成；不要相加隔离图。用 `tools/TSP.Shot --diff a.png b.png` 比改动前后或隔离层与整帧。
5. 结束前 `scripts\verify.cmd --done`；汇报写清场景参数、帧号、层表达式、自由相机规格和 manifest 路径。

**不要**再新增 `--no-clouds` / `--no-aurora` 式的分层截图开关，也不要另写截图脚本。现有 `--no-*` 是各模块自己的 A/B 开关，不是分层验证入口；`--shot` 只保留作整帧/人工兼容截图。

## 7. 典型场景配方

```bat
rem 地面整体
scripts\verify.cmd --quality low --size 1280x720 --shot-frame 40 --no-audio --layer all

rem 再入：整体 + 等离子单独
scripts\verify.cmd --quality low --size 1280x720 --reentry --distance 24 --yaw 1.9 --pitch 0.2 --shot-frame 380 --no-audio --layer plasma,all

rem 极光固定机位：只拍极光 + 整体（按需分开）
scripts\verify.cmd --quality low --size 1280x720 --aurora-view orbit --shot-frame 50 --no-audio --layer aurora
scripts\verify.cmd --quality low --size 1280x720 --aurora-view orbit --shot-frame 50 --no-audio --layer all-vessel-ui

rem 体积云：只拍云，再拍天空+云+大气
scripts\verify.cmd --quality low --size 1280x720 --map --inspect tulth --distance 5500000 --shot-frame 50 --no-audio --layer clouds
scripts\verify.cmd --quality low --size 1280x720 --map --inspect tulth --distance 5500000 --shot-frame 50 --no-audio --layer sky+clouds+atmosphere+ocean+terrain

rem VAB：船体与场景几何、UI 分开看
scripts\verify.cmd --quality low --size 1280x720 --vab-demo --shot-frame 20 --no-audio --layer vessel,ui,all
```

对应模块的旧参数、必须回归的场景仍以各模块技术结论为准；这里的命令只是决定“拍哪层、从哪看”。

## 8. 已知限制

- 阴影、IBL、SSR、探针/平面反射不是独立可见层；它们是 PBR 着色或支撑 pass。需要查阴影/反射问题时，用 `vessel` / `terrain` / `transparent` 等载体层并联合相关层。
- `plasma` 不带 `vessel` 时会以加色效果悬空绘制（没有船体遮挡与载体），通常应拍 `vessel+plasma` 或整体。
- VAB 相机不支持 `--cam-*`；VAB 仍可用选层、同帧显式多拍和清理。
- 自由相机在 `body:<id>` 帧会按该天体计算天空/大气归属；但地形流式与云/海面仍以当前场景主天体（Tulth）为主，拍其它天体的近景地形不在首版保证范围。
- `--layer all` 与普通 `--shot` 走同一条 `DrawFrame`，`All` 时每个旧开关保持原值；没有单独为验证改一条渲染分支。

## 9. 如何新增一个可见层

1. 在 `src/TSP.Render/VerificationLayers.cs` 的枚举和 `Catalog` 里加一位（ID、名称、分组、说明、是否需要源层）。
2. 在 `LayerFramePlan.cs` 加该层的门/支撑依赖，并在 `VulkanRenderer` 对应 pass 或对象过滤处使用计划，不要在 pass 里零散写位测试。
3. 对象型层给 `RenderExtract.AddObject(..., layer: ...)` 打标；新场景对象不要留 `None` 除非它确实属于 `vessel`。
4. 在 `tests/TSP.Render.Smoke/Program.cs` 补目录/计划检查，并用 `scripts\verify.cmd --layer <新层>` 与 `--layer all` 实拍一次。
5. 不改本手册的完整层表（它不存在）；`--list` 自动是本手册的清单。
