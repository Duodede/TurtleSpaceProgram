# ProjectTurtle

一只乌龟的航天模拟游戏。C# / .NET 10 + [BRUTAL](https://github.com/ahwootech/BRUTAL) 框架，引擎层自建。

## 状态

脚手架阶段：窗口能开、固定步长模拟能跑、相机相对坐标管线打通。尚无渲染器、资产、玩法。

## 环境

- .NET 10 SDK（运行时装的是 10.0.15，SDK 11 也能编 net10.0）
- Vulkan 1.3 显卡 + 新驱动（后续渲染需要；当前只用 GLFW 开窗）
- Windows x64

## 取框架源码

游戏仓库**不包含** BRUTAL 源码（`Engine/` 已 gitignore）。首次 clone 后：

```sh
git clone https://github.com/ahwootech/BRUTAL.git Engine/BRUTAL
```

游戏通过 NuGet 引用框架，`Engine/BRUTAL` 只用于查源码与样例。

## 构建与运行

```sh
dotnet build ProjectTurtle.sln
dotnet run --project src/ProjectTurtle                 # 开窗，Esc 退出
dotnet run --project src/ProjectTurtle -- --frames 600 # 跑 600 帧后自动关，冒烟用
dotnet run --project src/ProjectTurtle -- --headless   # 不开窗，纯模拟
dotnet run --project tests/ProjectTurtle.Smoke         # 冒烟检查，退出码 0 = 全过
```

或 `pwsh build/build.ps1`（构建 + 冒烟）。

## 结构

见 [AGENTS.md](AGENTS.md) §3。要点：`src/` 分模拟层与渲染层，模拟层 headless 且不引用图形包；`Engine/` 只读；临时产物只进 `_scratch/`。

## 许可

游戏代码未定。使用 BRUTAL 需遵守 BRUTAL License v1.0（Credits + 启动 logo + NOTICE.txt），见 [AGENTS.md](AGENTS.md) §7。
