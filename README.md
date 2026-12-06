# ProjectTurtle

一只乌龟的航天模拟游戏。C# / .NET 10 + [BRUTAL](https://github.com/ahwootech/BRUTAL) 框架，引擎层自建�?
## 状�?
脚手架阶段：Vulkan 前向渲染器已出画面——程序化几何（立方体/�?平面）、金属度-粗糙�?PBR（Cook-Torrance）、PNG 纹理（baseColor / metallicRoughness�?6 槽描述符数组）�?*HDR 管线（RGBA16F + 4× MSAA，独立合�?pass �?Exposure �?ACES �?sRGB �?抖动�?*�?*半分辨率 5 �?bloom**�?*透明材质（Opaque / Mask / Blend，按距离排序的混�?pass，镂空材质连太阳阴影一起镂空）**、天空盒背景 + HDR IBL（程序化天空、GPU 端烘焙的辐照度与预过滤链、split-sum BRDF LUT）�?*平面反射（地面）与带 mip 的六面反射探针（金属�?*�?*加�?billboard 粒子系统（Sim 层确定性模拟，SSBO + 实例化，软粒子深度淡出）**、切线空间法线贴图�?× MSAA、最�?8 盏光源（定向 + 点光，窗口化反平方衰减）、定向光阴影�?048² 深度�?+ 5×5 PCF）、点光阴影（第一盏点光，6×512² 六面深度 array，线性距�?+ 5×5 PCF）、glTF 2.0 静态导入（网格/材质/节点层级/贴图/alphaMode）、CPU mip �?+ 每贴图采样器（wrap/过滤�?× 各向异性）、`--screenshot` 精确帧回读；固定步长模拟与相机相对坐标管线打通�?*金属掠射黑边已修**（split-sum 环境 BRDF 用了 IBL 参数化的 Smith 可见性）。尚无骨骼动画、玩法�?
跑起来会打印实际创建的交换链与后处理目标：`vulkan: 1280x720, 2 swapchain images, B8G8R8A8UNorm, HDR RGBA16F scene target + ACES tonemap + 5-level bloom, PBR + 2048px shadow map + 6x512px point shadow + particles, 8x anisotropic sampling, 4x MSAA, dynamic rendering`�?
## 环境

- .NET 10 SDK（运行时装的�?10.0.15，SDK 11 也能�?net10.0�?- Vulkan 1.3 显卡 + 新驱动（后续渲染需要；当前只用 GLFW 开窗）
- Windows x64

## 取框架源�?
游戏仓库**不包�?* BRUTAL 源码（`Engine/` �?gitignore）。首�?clone 后：

```sh
git clone https://github.com/ahwootech/BRUTAL.git Engine/BRUTAL
```

游戏通过 NuGet 引用框架，`Engine/BRUTAL` 只用于查源码与样例�?
## 构建与运�?
一条命令跑完全部验收（构建 + 冒烟 + headless + 开�?240 帧自关）�?
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build\verify.ps1
```

分步做：

```powershell
dotnet build ProjectTurtle.sln
dotnet run --project src/ProjectTurtle                 # 开窗，Esc 退�?dotnet run --project src/ProjectTurtle -- --frames 600 # �?600 帧后自动关，冒烟�?dotnet run --project src/ProjectTurtle -- --orbit     # 轨道演示：行�?+ 卫星，floating origin 实测
# 窗口可自由缩放；WASD + 右键拖动飞行，R 复位，Esc 退�?# 视觉对比�?-static-camera 冻结相机（两张截图才可比），--point-shadow 给场景打开点光阴影
# 查点光阴影：--point-shadow-debug 把阴影项画成灰阶（白=受光、黑=遮挡、灰=超出光源 range�?# 粒子 A/B�?-no-particles 关掉示例场景的余烬发射器�?-no-soft-particles 关掉深度淡出
# 调画面：--bloom <0..n> �?bloom 强度�?-no-bloom 关掉�?-exposure <n> 改曝�?# 反射 A/B�?-no-reflection 关掉地面平面反射�?-no-probe 关掉反射探针（金属球�?# 验收截图�?-screenshot out.png（回读最后一帧写 PNG，不依赖窗口状态）
dotnet run --project src/ProjectTurtle -- --headless   # 不开窗，纯模�?dotnet run --project tests/ProjectTurtle.Smoke         # 冒烟检查，退出码 0 = 全过
```

本机�?Windows PowerShell 5.1（没�?`pwsh`）、执行策�?Restricted，所以脚本要�?`-ExecutionPolicy Bypass`�?完整输出同时写到 `_scratch/verify.log`（已 gitignore），失败时把这个文件发出来即可�?
## 结构

�?[AGENTS.md](AGENTS.md) §3。要点：`src/` 分模拟层与渲染层，模拟层 headless 且不引用图形包；`Engine/` 只读；临时产物只�?`_scratch/`�?
## 许可

游戏代码未定。使�?BRUTAL 需遵守 BRUTAL License v1.0（Credits + 启动 logo + NOTICE.txt），�?[AGENTS.md](AGENTS.md) §7�

