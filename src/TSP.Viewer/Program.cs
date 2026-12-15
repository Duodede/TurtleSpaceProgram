using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Brutal;
using Brutal.GlfwApi;
using Brutal.Memory;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using TSP.Core.Maneuvers;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Rendering;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.World;
using TSP.Viewer;

// ─────────────────────────────────────────────────────────────
// TSP Viewer · 星系视图 + 工程面板
//
// 把 TSP.Core 的层级轨道系统画出来，并用 ImGui 显示数值。
// 键位对齐 KSP：
//   ,  .     时间加速降档 / 升档
//   /        暂停
//   Tab      循环切换焦点天体
//   1 2 3    直接选中 Tolar / Tulth / Tunar
//   左键拖动  旋转
//   滚轮      缩放
//   ESC       退出
// ─────────────────────────────────────────────────────────────

const int MaxVertices = 1 << 16;

/// <summary>实体网格顶点上限。单位球（24×48）约 6.9k 顶点，三个星球 + 飞船零件远低于这个数。</summary>
// 静态网格缓冲的顶点预算。
//
// 注意 UploadMesh 是**按索引展开**写入的（非索引绘制），所以一个球占的顶点数
// 是 rings×segments×6，而不是 (rings+1)×(segments+1)。
// 三颗天体各占 96×192×6 ≈ 11 万，加上飞船零件，1<<19 才够；
// 早先 1<<17 是按单色球（48×96）算的，换成分辨率更高的贴图球立刻越界。
const int MaxMeshVertices = 1 << 21;

/// <summary>
/// 地形顶点上限。地形每帧重写，与静态网格分开。
/// 一个 8 段 patch 展开后 576 个顶点（主体 384 + 裙边 192），
/// 1M 顶点（36 MB）能放下约 1800 个 patch——实际每帧通常只有几百个。
/// </summary>
// 地形顶点预算（索引数）。每个 patch 是 1920 个索引，1<<21 可容纳约 1090 块。
// 原来 1<<20 只够 546 块——低空贴地时 leaves 会到 570+，每帧都截断并刷警告。
// 缓冲是映射式顶点缓冲，2M × 36 B ≈ 75 MB，对 8 GB 显存无压力。
const int MaxTerrainVertices = 1 << 21;

const double TwoPi = Math.PI * 2.0;
const double SecondsPerDay = 86_400.0;
const double StandardGravity = 9.80665;

/// <summary>
/// 临时测试用比冲 100000 s（ve ≈ 980 km/s）。
/// 推进剂几乎烧不完，可以反复试机动；推力不变，所以加速度与点火时长仍然真实。
/// </summary>
const double TestExhaustVelocity = 100_000.0 * StandardGravity;

/// <summary>Tunar 的轨道倾角，与 TolarSystem 中的定义一致。飞船发射进这个平面。</summary>
const double TunarInclination = 0.0895;

// 日志必须最先打开：窗口崩溃时 cmd 会跟着消失，控制台里的堆栈等于没写。
// 这里之后的任何一步（包括 GLFW 初始化）出问题都要有落盘记录。
Log.Open(args);

// --trace-panel：面板每次数字格式化前先落盘。崩溃发生在格式化内部，
// 所以"日志最后一行"就是凶手。
Program.TracePanel = Environment.GetCommandLineArgs().Contains("--trace-panel");


if (!Glfw.Init())
{
    var errorCode = Glfw.GetError(out var errorMessage);
    var failure = new InvalidOperationException($"Failed to initialize GLFW: {errorCode}, {errorMessage}");
    Log.Error(failure.ToString());
    throw failure;
}

// GLFW 找不到 Brutal 自带的 Vulkan loader，先碰一下 Vulkan 让加载器就位。
_ = Vulkan.GetInstanceProcAddr;

// 崩溃诊断。原生崩溃（Vulkan 驱动、ImGui）绕不过这个，
// 但托管异常（越界、NaN 传进 ImGui、轨道求解失败）会走这里。
// 没有它的话窗口直接消失，什么线索都没有；这也是用户报告"崩溃"时
// 我们唯一能拿到的东西。
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    Log.Error("[fatal] unhandled exception:");
    Log.Error(e.ExceptionObject?.ToString() ?? "(null)");
};

try
{
    Run();
}
catch (Exception exception)
{
    Log.Error("[fatal] Run() threw:");
    Log.Error(exception.ToString());
    throw;
}
finally
{
    Glfw.Terminate();
    Log.Close();
}

static unsafe void Run()
{
    // 禁用本线程的输入法。
    // 中文 IME 处于激活状态时会先把字母/数字键吃掉用于组字，不产生 WM_KEYDOWN，
    // 于是 GLFW 的 key callback 完全收不到这些键——表现就是"开着中文输入法时按键全无反应"。
    // 必须在创建窗口之前调用。
    Program.ImmDisableIME(0);

    // 自毁开关：用来验证崩溃取证链路真的能工作。
    // 不先证明它有效，就不能指望它在真实崩溃时给出证据。
    if (Environment.GetCommandLineArgs().Contains("--crash-test"))
    {
        Log.Warn("crash test: native memset on null pointer");
        Program.CrashByNullWrite();
        Log.Warn("crash test: survived?! the filter did not terminate the process");
    }

    if (Environment.GetCommandLineArgs().Contains("--crash-test-overflow"))
    {
        Log.Warn("crash test: managed stack overflow");
        Program.OverflowStack(0);
    }

    Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);
    Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_FALSE);

    using var window = Glfw.CreateWindow(
        new GlfwWindow.CreateInfo { Title = "TSP Viewer — Tolar System", Size = new int2(1320, 900) }
    );

    Glfw.PInvoke.FocusWindow(window);

    // ── 帧内截图 ──
    // `--shot <路径>`：在第 40 帧把**渲染结果本身**读回来存成 BMP，然后退出。
    //
    // 为什么必须在程序内截：外部工具截的是桌面，窗口被压住、息屏、位置漂移
    // 都会毁掉证据。程序自己知道哪张图是它画的。
    string? screenshotRequest = null;
    {
        string[] argv = Environment.GetCommandLineArgs();
        int shotIndex = Array.IndexOf(argv, "--shot");

        if (shotIndex >= 0 && shotIndex + 1 < argv.Length)
            screenshotRequest = argv[shotIndex + 1];
    }

    // --burn <秒>：启动后自动满油门燃烧指定时长（无人值守的点火验证）。
    double burnSeconds = -1.0;
    int shotFrame = 40;

    double sideVelocity = double.NaN;

    {
        string[] argv = Environment.GetCommandLineArgs();

        int burnIndex = Array.IndexOf(argv, "--burn");
        if (burnIndex >= 0 && burnIndex + 1 < argv.Length)
            burnSeconds = double.Parse(argv[burnIndex + 1], CultureInfo.InvariantCulture);

        // --side-velocity <m/s>：落地后给一个横向初速。
        // 用来复现"贴地横飞"和检查地图上的弹道线，正常玩法不需要。
        int sideIndex = Array.IndexOf(argv, "--side-velocity");
        if (sideIndex >= 0 && sideIndex + 1 < argv.Length)
            sideVelocity = double.Parse(argv[sideIndex + 1], CultureInfo.InvariantCulture);

        int frameIndex = Array.IndexOf(argv, "--shot-frame");
        if (frameIndex >= 0 && frameIndex + 1 < argv.Length)
            shotFrame = int.Parse(argv[frameIndex + 1], CultureInfo.InvariantCulture);
    }

    bool shotTaken = false;
    bool capturePending = false;

    // ── 星系与视角状态 ────────────────────────────────────────
    StarSystem system = TolarSystem.Create();
    CelestialBody focus = system.Require("tulth");

    double yaw = 0.6;
    double pitch = 0.45;
    double distance = SuggestedViewDistance(focus, system);

    // HUD 显示口径。跨帧保留：总师点一下切换，之后一直用这个口径。
    bool altitudeAgl = true;   // true = AGL（离地净空），false = ASL（离平均半径）
    int speedFrame = 0;        // 0 = SURFACE（相对地表），1 = INERTIAL（世界惯性）

    // 真实视图（KSP 里叫 Flight View，轨道视图是 Map View）。
    // 两套相机状态分开存，切换视图时各自的取景不会被对方覆盖。
    // --flight 让程序直接从真实视图启动，用于无人值守截图检查。
    // 默认飞行视图：落地起步的飞船只有在这个视图里才看得到。
    // --map 回到星系全景（轨道规划用）。
    bool flightView = !Environment.GetCommandLineArgs().Contains("--map");

    // 目检用：把相机搬到指定天体旁边（飞船仍在 Tulth 轨道上）。
    // 用法：--inspect tunar / --inspect tolar
    string? inspectBodyId = null;
    {
        string[] argv = Environment.GetCommandLineArgs();
        int inspectIndex = Array.IndexOf(argv, "--inspect");

        if (inspectIndex >= 0 && inspectIndex + 1 < argv.Length)
            inspectBodyId = argv[inspectIndex + 1];
    }

    // 飞行视图的两种相机：
    //   自由环绕（默认）—— 视点固定在空间里，绕着飞船转
    //   追尾（Chase）—— 视点跟着速度方向走，飞船始终在画面里朝前
    // C 键切换。KSP 的相机有 Auto/Free/Orbital/Chase/Locked 五种，我们先做最常用的两种。
    bool chaseCamera = false;

    // --coast：只做转移点火，然后一路滑行（不捕获），用来复刻用户报告的崩溃场景：
    // 飞行视图里执行完 Tunar 转移变轨后，warp 拉到 1e4 继续滑行。
    bool coast = Environment.GetCommandLineArgs().Contains("--coast");

    // 开局是否直接把船放在母星地表（船轴朝天顶、静止）。
    //
    // 默认**是**：地面接触（Bepu）是当前开发的主战场，直接开窗就该看到飞船坐在地上，
    // 而不是先给一段轨道、再让玩家按 G。
    //   --orbit     回到"轨道起步"（合并前的主分支行为）
    //   --ground    显式指定（保留，脚本里写惯了）
    // 运行中按 G 仍然可以随时重新放置。
    bool startOnGround = !Environment.GetCommandLineArgs().Contains("--orbit");

    // 地面模式的接触求解器。
    // 不只在 --ground 时创建：飞船从空中撞地时也必须挂上，否则走的是旧弹簧模型
    // （姿势会被弹簧"顶正"，与分支里的手感不一致）。创建时机见主循环的 groundState 跳变检测。
    BepuContactWorld? bepuWorld = null;

    // 是否允许用 Bepu（--no-bepu 回退到自研弹簧-阻尼，两条路径都有测试守着）。
    bool useBepu = !Environment.GetCommandLineArgs().Contains("--no-bepu");

    // --stress：相机与视图压力测试，用于逼出崩溃
    bool stress = Environment.GetCommandLineArgs().Contains("--stress");
    double flightYaw = 0.65;
    double flightPitch = 0.18;
    double flightDistance = 24.0;

    // --spin <度/秒>：飞行视图绕焦点匀速转。
    // 静止截图只能证明"不动时缓存有效"，真实使用一直在动——
    // 这个开关用来实测"镜头移动时"的命中率与单帧耗时。
    double flightSpinRate = 0.0;
    {
        string[] argv = Environment.GetCommandLineArgs();
        int spinIndex = Array.IndexOf(argv, "--spin");

        if (spinIndex >= 0 && spinIndex + 1 < argv.Length)
            flightSpinRate = double.Parse(argv[spinIndex + 1], CultureInfo.InvariantCulture);
    }

    double flightSpinStart = flightYaw;
    double flightSpinStartTime = -1.0;

    // --pitch <弧度>：把相机压向地面，目检地形起伏用。
    {
        int pitchIndex = Array.IndexOf(Environment.GetCommandLineArgs(), "--pitch");
        if (pitchIndex >= 0 && pitchIndex + 1 < Environment.GetCommandLineArgs().Length)
            flightPitch = double.Parse(Environment.GetCommandLineArgs()[pitchIndex + 1], CultureInfo.InvariantCulture);
    }

    double simTime = 0.0;

    // 时间加速档位，键位对齐 KSP：, 降档 / . 升档 / / 暂停。
    // 默认 1x（正常速度），玩家自己按 . 提升。
    double[] warpRates = [1.0, 10.0, 100.0, 1.0e3, 1.0e4, 1.0e5, 1.0e6, 1.0e7];
    int warpIndex = 0;
    double timeScale = warpRates[warpIndex];

    bool paused = false;
    double lastTime = Glfw.Time;
    int lastGroundState = -1;

    bool dragging = false;
    double lastX = 0.0, lastY = 0.0;

    void FocusOn(CelestialBody body)
    {
        focus = body;
        distance = SuggestedViewDistance(body, system);
    }

    void CycleFocus()
    {
        int index = 0;
        for (int i = 0; i < system.All.Count; i++)
            if (ReferenceEquals(system.All[i], focus)) { index = i; break; }

        FocusOn(system.All[(index + 1) % system.All.Count]);
    }

    // ── 输入状态 ────────────────────────────────────────────
    // 处理器只记录"意图"，不直接改飞船：输入层与仿真层解耦，
    // 以后接手柄/触屏只需要把事件映射到这些量。
    bool keyPitchUp = false, keyPitchDown = false;
    bool keyYawLeft = false, keyYawRight = false;
    bool keyRollLeft = false, keyRollRight = false;
    bool keyThrottleUp = false, keyThrottleDown = false;
    double throttle = 0.0;
    bool toggleSasRequested = false;
    bool toggleRcsRequested = false;
    bool placeOnGroundRequested = false;

    window.OnKey += (handle, key, _, action, _) =>
    {
        // 轴类按键（WASD/QE/Shift/Ctrl）要区分按下与松开；
        // 其余按键只在 Press 时触发一次，否则会连发。
        bool pressed = action == GlfwKeyAction.Press;
        bool released = action == GlfwKeyAction.Release;

        switch (key)
        {
            case GlfwKey.W: keyPitchUp = pressed; return;
            case GlfwKey.S: keyPitchDown = pressed; return;
            case GlfwKey.A: keyYawLeft = pressed; return;
            case GlfwKey.D: keyYawRight = pressed; return;
            case GlfwKey.Q: keyRollLeft = pressed; return;
            case GlfwKey.E: keyRollRight = pressed; return;
            case GlfwKey.LeftShift: keyThrottleUp = pressed; return;
            case GlfwKey.LeftControl: keyThrottleDown = pressed; return;
        }

        if (released) return;
        if (!pressed) return;

        switch (key)
        {
            case GlfwKey.Escape:
                handle.ShouldClose = true;
                break;

            case GlfwKey.Comma:
                warpIndex = Math.Max(0, warpIndex - 1);
                timeScale = warpRates[warpIndex];
                break;

            case GlfwKey.Period:
                warpIndex = Math.Min(warpRates.Length - 1, warpIndex + 1);
                timeScale = warpRates[warpIndex];
                break;

            case GlfwKey.Slash:
                paused = !paused;
                break;

            case GlfwKey.M:
                // KSP 同款：M 在地图视图与飞行视图之间切换
                flightView = !flightView;
                break;

            case GlfwKey.C:
                // 飞行相机：自由环绕 <-> 追尾
                chaseCamera = !chaseCamera;
                break;

            case GlfwKey.Tab:
                CycleFocus();
                break;

            case GlfwKey.Number1:
                FocusOn(system.Root);
                break;

            case GlfwKey.Number2:
                FocusOn(system.Require("tulth"));
                break;

            case GlfwKey.Number3:
                FocusOn(system.Require("tunar"));
                break;

            case GlfwKey.T:
                toggleSasRequested = true;
                break;

            case GlfwKey.R:
                toggleRcsRequested = true;
                break;

            case GlfwKey.Z:
                throttle = 1.0;
                break;

            case GlfwKey.X:
                throttle = 0.0;
                break;

            case GlfwKey.G:
                // 直接把船放到当前星下点地表，用于目检接触求解。
                // 真正飞行时的着陆不需要这个键——撞地会自动进入接触模式。
                placeOnGroundRequested = true;
                break;
        }
    };

    window.OnMouseButton += (_, button, action, _) =>
    {
        if (button == GlfwMouseButton.Left)
            dragging = action == GlfwButtonAction.Press;
    };

    window.OnCursorPos += (_, pos) =>
    {
        // ImGui 捕获鼠标时（拖面板、拉滚动条）不要同时转相机
        if (dragging && !ImGui.GetIO().WantCaptureMouse)
        {
            if (flightView)
            {
                flightYaw -= (pos.X - lastX) * 0.006;
                flightPitch = Math.Clamp(flightPitch + (pos.Y - lastY) * 0.006, -1.45, 1.45);
            }
            else
            {
                yaw -= (pos.X - lastX) * 0.006;
                pitch = Math.Clamp(pitch + (pos.Y - lastY) * 0.006, -1.45, 1.45);
            }
        }
        lastX = pos.X;
        lastY = pos.Y;
    };

    window.OnScroll += (_, offset) =>
    {
        if (ImGui.GetIO().WantCaptureMouse) return;

        if (flightView)
        {
            // 真实视图：10 m 到 50 km。再远飞船就只剩一个像素，没有意义。
            flightDistance = Math.Clamp(flightDistance * Math.Pow(1.15, -offset.Y), 10.0, 50_000.0);
        }
        else
        {
            distance = Math.Clamp(distance * Math.Pow(1.15, -offset.Y), 1.0e5, 3.0e12);
        }
    };

    // ── 飞船 ────────────────────────────────────────────────
    // 从零件目录装配：发动机 + 贮箱 + 控制模块，从下往上叠。
    // 干重、推力、比冲全部由模块汇总出来，不再手填数字。
    //
    // 轨道参数与上一批保持一致（200 km、倾角 0.0895），推进剂加满，
    // 所以换成零件装配之后飞行表现逐位不变——否则"只是重构了一下，
    // 结果轨道全变了"这种偏差没法排查。
    CelestialBody homeBody = system.Require("tulth");

    // --alt <km>：把飞船放到指定高度的圆轨道上。目检地形时必须能换高度——
    // 30 km 看 LOD 细不细、2000 km 看整个星球有没有裂缝，两者都要看。
    double orbitAltitude = 200_000.0;
    // 默认停在日照面：Tulth 在 +X、太阳在 −X，平近点角 180° 才看得到白天那一侧。
    // 从夜面起步会让人第一眼以为"星球太暗"。
    double orbitMeanAnomaly = Math.PI;
    double orbitInclination = TunarInclination;
    {
        string[] argv = Environment.GetCommandLineArgs();
        int altIndex = Array.IndexOf(argv, "--alt");

        if (altIndex >= 0 && altIndex + 1 < argv.Length)
            orbitAltitude = double.Parse(argv[altIndex + 1], CultureInfo.InvariantCulture) * 1000.0;

        // --ma <度>：初始平近点角。目检地形时用来把飞船挪到某块大陆上空，
        // 否则默认位置可能正好在海上，看不到山。
        int maIndex = Array.IndexOf(argv, "--ma");
        if (maIndex >= 0 && maIndex + 1 < argv.Length)
            orbitMeanAnomaly = double.Parse(argv[maIndex + 1], CultureInfo.InvariantCulture) * Math.PI / 180.0;

        // --inc <度>：轨道倾角。目检两极地形时用 90° 极轨。
        int incIndex = Array.IndexOf(argv, "--inc");
        if (incIndex >= 0 && incIndex + 1 < argv.Length)
            orbitInclination = double.Parse(argv[incIndex + 1], CultureInfo.InvariantCulture) * Math.PI / 180.0;
    }

    VesselAssembly assembly = VesselAssembly.Default();

    var vessel = new Vessel(
        id: "tulsat-1",
        displayName: "Tulsat-1",
        body: homeBody,
        orbit: new Orbit(
            new OrbitalElements(homeBody.Radius + orbitAltitude, 0.0, orbitInclination, 0.0, 0.0, orbitMeanAnomaly),
            homeBody.GravitationalParameter),
        assembly: assembly,
        propellantMass: assembly.PropellantCapacity);

    var ui = new ViewerState();

    // ── 姿态物理 ────────────────────────────────────────────
    // 默认开启；--no-attitude 回到"推力直接沿节点方向"的旧行为（排查用）。
    vessel.AttitudePhysicsEnabled = !Environment.GetCommandLineArgs().Contains("--no-attitude");
    vessel.Control.RcsEnabled = true;

    // 初始姿态：船头朝当前速度方向。不这么做的话，第一次点火前要先转 90°，
    // 玩家一上来就看见火箭横着飞。
    vessel.AlignThrustAxis(vessel.Orbit.StateAt(simTime).Velocity.Normalized);

    // ── 命令行自检 ──────────────────────────────────────────
    // --demo：启动即规划一次 Tulth → Tunar 转移并执行点火。
    // 存在的理由不是"演示"，是"能无人值守地验证交互链路"——
    // 面板按钮我点不了，但规划、点火、跨 SOI、捕获这一串必须有办法自动跑一遍。
    bool demo = Environment.GetCommandLineArgs().Contains("--demo");
    double nextDemoLog = 0.0;
    int demoStage = 0;

    if (demo)
    {
        CelestialBody demoTarget = system.Require("tunar");
        TransferPlan? demoPlan = TransferPlanner.Plan(
            vessel.Orbit, homeBody, demoTarget, 0.0,
            targetPeriapsis: demoTarget.Radius + TransferPlanner.DefaultArrivalAltitude,
            burn: vessel.BurnProfile);

        if (demoPlan is { } p)
        {
            vessel.SetManeuverNode(p.ToManeuverNode(vessel.Orbit));
            simTime = Math.Max(0.0, p.DepartureTime - 120.0);
            warpIndex = 5;
            timeScale = warpRates[warpIndex];
            ui.Plan = p;
            ui.PlanTime = simTime;

            Log.Info(
                $"[demo] plan dv1={p.DeltaV1:F1} dv2={p.DeltaV2:F1} " +
                $"transit={p.TransferTime / SecondsPerDay:F2}d miss={p.MissDistance / 1000.0:F0}km " +
                $"node={p.DepartureTime:F0}s " +
                $"periapsis={p.TargetPeriapsis / 1000.0:F0}km aim={p.AimOffset / 1000.0:F0}km");
        }

        // --hold：只规划不动手，停在节点上一次画面，用来目检节点标记与预测轨道
        if (Environment.GetCommandLineArgs().Contains("--hold"))
        {
            paused = true;
            warpIndex = 0;
            timeScale = warpRates[0];
            Log.Info("[demo] holding at node");
        }
    }

    // ── 预计算 ──────────────────────────────────────────────
    var orbitLines = new List<(CelestialBody Body, OrbitPolyline Line, float3 Color, double SoiRadius)>();
    var palette = new[]
    {
        new float3(0.35f, 0.85f, 1.00f),
        new float3(1.00f, 0.62f, 0.28f),
        new float3(0.62f, 1.00f, 0.55f),
        new float3(0.95f, 0.45f, 0.75f),
    };

    int paletteIndex = 0;
    foreach (CelestialBody body in system.All)
    {
        if (body.OrbitAroundParent is not { } orbit) continue;
        orbitLines.Add((
            body,
            OrbitPolyline.FromOrbit(orbit, segments: 360),
            palette[paletteIndex % palette.Length],
            body.SphereOfInfluence));
        paletteIndex++;
    }

    var stars = BuildStarField(count: 1400, seed: 20261204);

    // ── Vulkan 初始化 ────────────────────────────────────────
    var instanceExtensions = new HashSet<string>();
    VulkanHelpers.AddPlatformRequiredExtensions(instanceExtensions);
    var glfwExtensions = Glfw.GetRequiredInstanceExtensions(out var glfwExtensionCount);
    for (var i = 0; i < glfwExtensionCount; i++)
        instanceExtensions.Add(Utf8.GetString(glfwExtensions[i]));

    using var instance = Vulkan.CreateInstance(
        new Instance.CreateInfo
        {
            AppInfo = new VkApplicationInfo { ApiVersion = (int)VulkanHelpers.Api.VERSION_1_3 },
            Flags = VulkanHelpers.GetPlatformRequiredInstanceCreateFlags(),
            EnabledExtensions = instanceExtensions,
            EnabledLayers = [],
        }
    );

    if (Glfw.CreateWindowSurface(instance.VkHandle, window, out var surfaceHandle) != (int)VkResult.Success)
        throw new InvalidOperationException("Failed to create a Vulkan surface for the window");
    var surface = new VkSurfaceKHR((nint)surfaceHandle);

    PhysicalDevice? physicalDevice = null;
    var queueFamily = -1;
    foreach (var candidate in instance.PhysicalDevices)
    {
        var families = new VkQueueFamilyProperties[candidate.GetQueueFamilyProperties_Count()];
        candidate.GetQueueFamilyProperties_Write(families);

        for (var i = 0; i < families.Length && physicalDevice is null; i++)
        {
            if ((families[i].QueueFlags & VkQueueFlags.GraphicsBit) != 0 && candidate.GetSurfaceSupportKHR(i, surface))
                (physicalDevice, queueFamily) = (candidate, i);
        }
    }

    if (physicalDevice is null)
        throw new InvalidOperationException("No Vulkan device can both draw and present to this window");

    var deviceExtensions = new HashSet<string>();
    VulkanHelpers.AddSwapchainExtensions(deviceExtensions);
    VulkanHelpers.AddMandatoryIfSupportedDeviceExtensions(deviceExtensions, physicalDevice);

    var priority = 1.0f;

    using var device = physicalDevice.CreateDevice(
        new DeviceEx.CreateInfo
        {
            Extensions = deviceExtensions,
            QueueCreateInfos =
            [
                new VkDeviceQueueCreateInfo
                {
                    QueueFamilyIndex = queueFamily,
                    QueueCount = 1,
                    QueuePriorities = &priority,
                },
            ],
        }
    );

    var queue = device.GetQueue(queueFamily, 0);

    var allocator = device.CreateVmaAllocator(
        new VmaAllocatorCreateInfo
        {
            Instance = instance,
            PhysicalDevice = physicalDevice,
            Device = device,
            VulkanApiVersion = (uint)VulkanHelpers.Api.VERSION_1_3,
        }
    );

    var vertexCapacityBytes = (long)MaxVertices * Vertex.SizeInBytes;
    allocator.CreateBuffer(
        new VkBufferCreateInfo { Size = new ByteSize64((ulong)vertexCapacityBytes), Usage = VkBufferUsageFlags.VertexBufferBit },
        new VmaAllocationCreateInfo
        {
            Usage = VmaMemoryUsage.Auto,
            Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
        },
        out var vertexBuffer,
        out var vertexAllocation,
        out var vertexAllocationInfo
    );

    void* mappedVertices = vertexAllocationInfo.PMappedData;

    // 实体网格的顶点缓冲。整块一次性写好、之后只读——所有物体（天体、飞船零件）
    // 的几何都静态地放在这里，每帧只改 push constant 里的平移，不再上传顶点。
    var meshCapacityBytes = (long)MaxMeshVertices * MeshVertexGpu.SizeInBytes;
    allocator.CreateBuffer(
        new VkBufferCreateInfo { Size = new ByteSize64((ulong)meshCapacityBytes), Usage = VkBufferUsageFlags.VertexBufferBit },
        new VmaAllocationCreateInfo
        {
            Usage = VmaMemoryUsage.Auto,
            Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
        },
        out var meshBuffer,
        out var meshAllocation,
        out var meshAllocationInfo
    );

    void* mappedMeshVertices = meshAllocationInfo.PMappedData;

    // ── 地形顶点缓冲（每帧重写）────────────────────────────
    // 必须与静态网格分开。静态网格（天体球、飞船零件）在启动时写一次，
    // 之后每帧只改 push constant；地形每帧按 LOD 重写，写入游标每帧归零。
    // 混在同一块缓冲里的话，归零就会把飞船零件的几何一起覆盖掉——
    // 表现是"飞船消失"或"飞船变成一堆碎三角形"。
    var terrainCapacityBytes = (long)MaxTerrainVertices * MeshVertexGpu.SizeInBytes;
    allocator.CreateBuffer(
        new VkBufferCreateInfo { Size = new ByteSize64((ulong)terrainCapacityBytes), Usage = VkBufferUsageFlags.VertexBufferBit },
        new VmaAllocationCreateInfo
        {
            Usage = VmaMemoryUsage.Auto,
            Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
        },
        out var terrainBuffer,
        out var terrainAllocation,
        out var terrainAllocationInfo
    );

    var terrainVertices = (MeshVertexGpu*)terrainAllocationInfo.PMappedData;

    // ── 场景网格（一次性上传）──────────────────────────────
    // 顶点放到"物体局部坐标"里，之后再也不动。每帧只改 push constant 里的
    // 平移与缩放——星球半径 6.4e6 m，飞船零件 3 m，用同一套 float 顶点是可行的，
    // 因为真正的精度压力在"相机相对平移"上，而那是每帧用 double 算出来再转 float 的。
    var meshVertices = (MeshVertexGpu*)mappedMeshVertices;
    int meshCursor = 0;

    GpuMesh UploadMesh(MeshData mesh, float scale)
    {
        int start = meshCursor;

        foreach (int index in mesh.Indices)
        {
            MeshVertex vertex = mesh.Vertices[index];
            meshVertices[meshCursor++] = new MeshVertexGpu(
                new float3(vertex.Position.X, vertex.Position.Y, vertex.Position.Z),
                new float3(vertex.Normal.X, vertex.Normal.Y, vertex.Normal.Z),
                new float3(vertex.Color.X, vertex.Color.Y, vertex.Color.Z));
        }

        return new GpuMesh(start, mesh.Indices.Length, scale);
    }

    // ── 地表数据 ──────────────────────────────────────────
    // 三颗天体的地表全部生成/加载。
    //
    // 地图视图要用彩色图给每颗球贴图，飞船切 SOI 后碰撞也要换成新天体的高度场——
    // 只做母星的话，飞到 Tunar 头顶看到的是一颗灰球、落地却按平均半径判定，
    // 视觉与碰撞两套数。
    //
    // 参数统一走 TerrainPresets：生成器、地图视图、近地面地形、碰撞必须同一份。
    var terrainSurfaces = new Dictionary<string, TerrainSurface>(StringComparer.Ordinal);

    foreach (CelestialBody body in system.All)
    {
        TerrainSettings bodySettings = TerrainPresets.For(body.Id, body.Radius);
        string bodyDirectory = Path.Combine("data", "terrain", body.Id);

        TerrainSurface loaded = TerrainAssets.LoadOrCreate(bodyDirectory, bodySettings, out bool bodyGenerated);
        terrainSurfaces[body.Id] = loaded;

        Log.Info($"[terrain] {body.Id}（{bodySettings.Style}）" +
                 $"高度图 {loaded.HeightMap.Width}×{loaded.HeightMap.Height}，" +
                 $"{(bodyGenerated ? "新生成并已写盘" : "从磁盘加载")}；" +
                 $"半径 {loaded.MeanRadius / 1000.0:N0} km，起伏 {loaded.MaxElevation:N0} m");
    }

    // 当前渲染/碰撞用的天体。启动时就是飞船所在天体，之后随 SOI 切换更新（见主循环）。
    CelestialBody terrainBody = vessel.Body;
    TerrainSurface terrainSurface = terrainSurfaces[terrainBody.Id];

    vessel.AttachSurface(terrainSurface);

    if (startOnGround)
    {
        // 放到"阳面"：从 Tulth 指向太阳的方向就是当地正午点。
        // 再从正午点向外螺旋搜索陆地——正午点可能正好是海面，
        // 那样飞船会停在水下地形上，看起来像穿模。
        Double3 towardSun = (system.Root.AbsolutePositionAt(simTime) - terrainBody.AbsolutePositionAt(simTime)).Normalized;
        Double3 landingDirection = FindSunlitLandingSpot(terrainSurface, towardSun);

        vessel.PlaceOnSurface(terrainSurface, landingDirection, simTime);

        if (double.IsFinite(sideVelocity) && Math.Abs(sideVelocity) > 0.0)
        {
            // 沿地表切向给初速。方向取"径向 × +Y"，极点处退化时换 +Z。
            Double3 tangent = Double3.Cross(landingDirection, Double3.UnitY);
            if (tangent.LengthSquared < 1e-8)
                tangent = Double3.Cross(landingDirection, Double3.UnitZ);

            vessel.SetSurfaceVelocity(tangent.Normalized * sideVelocity);
        }

        Log.Info($"[ground] 已放置（阳面）：alt={vessel.SurfaceAltitude:F2} m " +
                 $"body={vessel.Body.Id} landed={vessel.IsOnSurface} " +
                 $"sunAngle={Math.Acos(Math.Clamp(Double3.Dot(landingDirection, towardSun), -1.0, 1.0)) * 180.0 / Math.PI:F1}°");

        // ── 地面物理交给 Bepu ──
        // 碰撞盒半高取"质心到最低接触点"的距离，盒底才与真实船底对齐；
        // 用 CenterOfMassHeight 会把船垫高一米多（踩过）。
        if (useBepu)
        {
            bepuWorld = new BepuContactWorld(
                terrainSurface,
                hullWidth: 2.4,
                hullHalfHeight: Math.Max(0.5, -vessel.LowestContactOffset));

            bepuWorld.Rebuild(
                landingDirection,
                vessel.TotalMass,
                vessel.PositionAt(simTime),
                vessel.Attitude.Orientation,
                vessel.StateAt(simTime).Velocity);
            vessel.ContactSolver = bepuWorld;

            Log.Info($"[ground] 接触求解器：Bepu（半高 {-vessel.LowestContactOffset:F2} m，" +
                     $"网格 {(int)bepuWorld.Extent * 2} m / {bepuWorld.Cells}² 格）");
        }
        else
        {
            Log.Info("[ground] 接触求解器：自研弹簧-阻尼（--no-bepu）");
        }
    }

    var terrainLodSettings = new TerrainLodSettings
    {
        MaxDepth = 9,
        // 0.35：低轨 200 km 时细分到约 2 km 的三角形。
        // 1.5 是"轨道视角够用"，但贴地看是一块平板。
        SplitRatio = 0.35,
        PatchResolution = 16,
        SkirtFraction = 0.03,   // 上限；实际按每块的矢高收窄，见 TerrainPatchMesh
        MaxLeaves = 2048,

        // 地平线剔除多留 2.9°：贴边界的 patch 不会因为一帧的视点变化整块消失，
        // 这是"少量闪烁"的另一个来源。
        HorizonMargin = 0.05,
    };

    // 每个 patch 的连接方式都一样，索引表只建一次。
    int[] terrainPatchIndices = TerrainPatchMesh.BuildIndices(terrainLodSettings.PatchResolution);
    int terrainPatchVertexCount = TerrainPatchMesh.VertexCount(terrainLodSettings.PatchResolution);

    // 顶点暂存区与 LOD 结果都放在循环外：
    // 每帧几百个 patch 各要一份暂存区，在循环里分配就是每帧几十万次托管分配，
    // GC 会把帧时间拉成锯齿。
    var terrainScratch = new MeshVertex[terrainPatchVertexCount];
    var terrainLeaves = new List<TerrainQuad>(1024);

    // 持久化 LOD 状态：临界深度的方块靠迟滞维持现状，不会逐帧翻转（闪烁的来源）。
    // 1.8 比默认 1.3 更"粘"：展开后要明显不需要了才收缩，代价是少量多余顶点。
    //
    // 每个天体一份：LOD 的四叉树节点带历史（迟滞），两颗星的树不能共用——
    // 共用会让切到新天体时沿用上一颗的细分状态，首帧出现错误的块。
    var terrainLodStates = new Dictionary<string, TerrainLodState>(StringComparer.Ordinal);

    TerrainLodState LodStateFor(string bodyId)
    {
        if (!terrainLodStates.TryGetValue(bodyId, out TerrainLodState? state))
        {
            state = new TerrainLodState { CollapseHysteresis = 1.8 };
            terrainLodStates[bodyId] = state;
        }

        return state;
    }

    var terrainLodState = LodStateFor(terrainBody.Id);

    // 每帧的 patch 记录。与 terrainLeaves 同容量，超了就说明 LOD 参数配错。
    const int MaxTerrainPatches = 2048;
    var terrainPatchDistances = new double[MaxTerrainPatches];
    var terrainPatchFirsts = new int[MaxTerrainPatches];
    var terrainPatchOrder = new int[MaxTerrainPatches];

    // patch 网格缓存：镜头缓慢移动时绝大多数叶子两帧间没变，直接复用上一帧的采样结果。
    // 200 km 下 355 patch、68 万顶点，全量重算是 80–100 ms；命中后只剩一次数组拷贝。
    //
    // 缓存按天体分开，而且**键里不含天体**——所以绝不能共用：
    // 同样 (面,深度,u,v) 在 Tunar 和 Tulth 上是不同的山，共用会直接画出别人的地形。
    // 容量 3072/天体：贴地快速转视角时旧叶子会短暂堆积（实测撞过 3072 上限）。
    var terrainPatchCaches = new Dictionary<string, TerrainPatchCache>(StringComparer.Ordinal);

    TerrainPatchCache CacheFor(string bodyId)
    {
        if (!terrainPatchCaches.TryGetValue(bodyId, out TerrainPatchCache? cache))
        {
            cache = new TerrainPatchCache(
                terrainLodSettings.PatchResolution,
                capacity: 3072,
                staleFrames: 120);

            terrainPatchCaches[bodyId] = cache;
        }

        return cache;
    }

    var terrainPatchCache = CacheFor(terrainBody.Id);

    // 地形准备段（LOD 选择 + 缓存判定 + 顶点转换）的耗时统计。
    // 缓存有没有用，只看帧率会被垂直同步与别的阶段掩盖，必须单独计时。
    var terrainPrepareWatch = System.Diagnostics.Stopwatch.StartNew();
    double terrainPrepareTotalMs = 0.0;
    int terrainPrepareFrames = 0;

    // 把 LOD 选择单独计时：缓存的收益只覆盖"网格生成"，
    // 若准备段仍然慢，下一步该优化的是四叉树选择（Balance 里的邻居查找）。
    var terrainSelectWatch = System.Diagnostics.Stopwatch.StartNew();
    double terrainSelectTotalMs = 0.0;

    // --no-terrain-cache：关掉缓存，用于 A/B 对比"每帧全量重建"的基线。
    bool terrainCacheEnabled = !Environment.GetCommandLineArgs().Contains("--no-terrain-cache");

    // 96×192 在球直径 ~100 px 时每段约 1 px，光栅化规则会漏掉亚像素三角形，
    // 表现是被撕成规则网格（Tolar 的暖黄配黑底最明显）。
    // 192×384 把每段压到 0.5 px 以下，缝隙消失；每球展开 44 万顶点，
    // 三颗合计 133 万，预算 1<<21。顶点色是线性插值，分辨率只影响内存，不改变色带边界。
    var bodySpans = new Dictionary<string, GpuMesh>(StringComparer.Ordinal);
    foreach (CelestialBody body in system.All)
    {
        if (!terrainSurfaces.TryGetValue(body.Id, out TerrainSurface? bodySurface)) continue;

        MeshData sphere = ProceduralMesh.Sphere(
            1f,
            rings: 192,
            segments: 384,
            direction => bodySurface.ColorAt(direction));

        // 1.002 是"防缝膨胀"：让相邻三角形在深度上略微重叠，配合高分辨率
        // 把残余的亚像素缝隙也盖住，视觉尺寸没有可感变化。
        bodySpans[body.Id] = UploadMesh(sphere, (float)(body.Radius * 1.002));
    }

    // 飞船零件：装配体已经按"底部为原点、沿 +Y 堆叠"生成好了
    MeshData[] partMeshes = assembly.BuildMeshes(segments: 28);
    var partSpans = new GpuMesh[partMeshes.Length];
    for (int i = 0; i < partMeshes.Length; i++)
        partSpans[i] = UploadMesh(partMeshes[i], 1f);

    // 把场景铺满整个顶点缓冲的话会越界，这里留一道保险
    if (meshCursor > MaxMeshVertices)
        throw new InvalidOperationException($"网格顶点超出预算：{meshCursor} > {MaxMeshVertices}");

    // ── 交换链 ──────────────────────────────────────────────
    var capabilities = physicalDevice.GetSurfaceCapabilitiesKHR(surface);
    var extent = capabilities.CurrentExtent;
    if (extent.Width == -1 && extent.Height == -1)
        extent = new VkExtent2D(
            Math.Clamp(window.FramebufferSize.X, capabilities.MinImageExtent.Width, capabilities.MaxImageExtent.Width),
            Math.Clamp(window.FramebufferSize.Y, capabilities.MinImageExtent.Height, capabilities.MaxImageExtent.Height)
        );

    var imageCount = Math.Max(capabilities.MinImageCount, 2);
    if (capabilities.MaxImageCount > 0)
        imageCount = Math.Min(imageCount, capabilities.MaxImageCount);

    VkCompositeAlphaFlagsKHR[] alphaModes =
    [
        VkCompositeAlphaFlagsKHR.OpaqueBitKHR,
        VkCompositeAlphaFlagsKHR.PreMultipliedBitKHR,
        VkCompositeAlphaFlagsKHR.PostMultipliedBitKHR,
        VkCompositeAlphaFlagsKHR.InheritBitKHR,
    ];
    var compositeAlpha = alphaModes.First(mode => (capabilities.SupportedCompositeAlpha & mode) != 0);

    Span<VkSurfaceFormatKHR> surfaceFormats =
        stackalloc VkSurfaceFormatKHR[physicalDevice.GetSurfaceFormatsKHR_Count(surface)];
    physicalDevice.GetSurfaceFormatsKHR_Write(surface, surfaceFormats);
    var format = surfaceFormats[0].Format;
    Log.Info($"[gpu] surface format = {format}, colorSpace = {surfaceFormats[0].ColorSpace}");

    var swapchain = device.CreateSwapchainKHR(
        new VkSwapchainCreateInfoKHR
        {
            Surface = surface,
            MinImageCount = imageCount,
            ImageFormat = format,
            ImageColorSpace = surfaceFormats[0].ColorSpace,
            ImageExtent = extent,
            ImageArrayLayers = 1,
            ImageUsage = VkImageUsageFlags.ColorAttachmentBit,
            ImageSharingMode = VkSharingMode.Exclusive,
            PreTransform = capabilities.CurrentTransform,
            CompositeAlpha = compositeAlpha,
            PresentMode = VkPresentModeKHR.FifoKHR,
            Clipped = true,
        },
        null
    );

    var images = new VkImage[device.GetSwapchainImagesKHR_Count(swapchain)];
    device.GetSwapchainImagesKHR_Write(swapchain, images);

    var colorRange = new VkImageSubresourceRange
    {
        AspectMask = VkImageAspectFlags.ColorBit,
        LevelCount = 1,
        LayerCount = 1,
    };

    var imageViews = new VkImageView[images.Length];
    for (var i = 0; i < images.Length; i++)
        imageViews[i] = device.CreateImageView(
            new VkImageViewCreateInfo
            {
                Image = images[i],
                ViewType = VkImageViewType._2D,
                Format = format,
                SubresourceRange = colorRange,
            },
            null
        );

    // ── 深度缓冲 ────────────────────────────────────────────
    // 线框视图不需要深度（线之间重叠无所谓），但真实视图必须有：
    // 飞船的圆柱侧面、端盖、零件之间会大量互相遮挡。
    //
    // 用 D32_SFLOAT 而不是 D24S8：我们没有模板需求，而 32 位浮点在
    // 近处（飞船 10 m 尺度）能给出亚毫米精度，正是最需要的地方。
    var depthImage = allocator.CreateImage(
        new ImageEx.CreateInfo
        {
            Name = "depth",
            ImageType = VkImageType._2D,
            ImageFormat = VkFormat.D32SFloat,
            ImageExtent = new VkExtent3D { Width = extent.Width, Height = extent.Height, Depth = 1 },
            ImageMipLevels = 1,
            ImageArrayLayers = 1,
            ImageSamples = VkSampleCountFlags._1Bit,
            ImageTiling = VkImageTiling.Optimal,
            ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit,
            ImageSharingMode = VkSharingMode.Exclusive,
            ImageInitialLayout = VkImageLayout.Undefined,
        }
    );

    var depthView = device.CreateImageView(
        new VkImageViewCreateInfo
        {
            Image = depthImage.VkImage,
            ViewType = VkImageViewType._2D,
            Format = VkFormat.D32SFloat,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.DepthBit,
                LevelCount = 1,
                LayerCount = 1,
            },
        },
        null
    );

    // ── 地表细节贴图 ────────────────────────────────────────
    //
    // 近地面时顶点色只能说明"这一片是草地"，给不出草丛的颗粒。
    // 四张可平铺灰度图（草/岩/沙/雪）拼成一个 2D array：片元按海拔与坡度选层，
    // 用 triplanar 采样——不需要顶点 UV，陡坡上也不会拉伸。
    //
    // 用灰度而不是彩色：地表颜色分带由顶点色决定，贴图只做亮度调制。
    // 彩色贴图铺到另一种底色上会立刻显脏（岩石图落到雪地上就是一片脏斑）。
    const int detailTextureSize = TerrainDetailAssets.TextureSize;
    const int detailLayerCount = TerrainDetailAssets.LayerCount;

    // 缺图或指纹不符时现生成并写盘，所以新 clone 下来的仓库第一次运行也不会崩。
    byte[] detailPixels = TerrainDetailAssets.LoadOrCreate(
        Path.Combine("data", "terrain", "detail"), out bool detailCreated);

    if (detailCreated)
        Log.Info($"[terrain] 细节贴图缺失或版本不符，已重新生成到 data/terrain/detail（{detailLayerCount} 层）。");

    var detailImage = allocator.CreateImage(
        new ImageEx.CreateInfo
        {
            Name = "terrain-detail",
            ImageType = VkImageType._2D,
            ImageFormat = VkFormat.R8G8B8A8UNorm,
            ImageExtent = new VkExtent3D { Width = detailTextureSize, Height = detailTextureSize, Depth = 1 },
            ImageMipLevels = 1,
            ImageArrayLayers = detailLayerCount,
            ImageSamples = VkSampleCountFlags._1Bit,
            ImageTiling = VkImageTiling.Optimal,
            ImageUsage = VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit,
            ImageSharingMode = VkSharingMode.Exclusive,
            ImageInitialLayout = VkImageLayout.Undefined,
        }
    );

    // Optimal tiling 的图像不能直接映射写，必须过 staging buffer。
    allocator.CreateBuffer(
        new VkBufferCreateInfo
        {
            Size = new ByteSize64((ulong)detailPixels.Length),
            Usage = VkBufferUsageFlags.TransferSrcBit,
        },
        new VmaAllocationCreateInfo
        {
            Usage = VmaMemoryUsage.Auto,
            Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
        },
        out var detailStaging,
        out var detailStagingAllocation,
        out var detailStagingInfo
    );

    fixed (byte* detailSource = detailPixels)
    {
        Buffer.MemoryCopy(detailSource, detailStagingInfo.PMappedData, detailPixels.Length, detailPixels.Length);
    }

    // ── Render pass 与 framebuffer ──────────────────────────
    // 不用 dynamic rendering 的原因：BRUTAL 的 ImGui Vulkan 后端只接受传统 render pass。
    //
    // 深度附件只用于真实视图。线框管线与 ImGui 都显式关掉深度测试，
    // 所以同一个 pass 能同时服务两种视图，不需要两套 render pass。
    var attachment = new VkAttachmentDescription
    {
        Format = format,
        Samples = VkSampleCountFlags._1Bit,
        LoadOp = VkAttachmentLoadOp.Clear,
        StoreOp = VkAttachmentStoreOp.Store,
        StencilLoadOp = VkAttachmentLoadOp.DontCare,
        StencilStoreOp = VkAttachmentStoreOp.DontCare,
        InitialLayout = VkImageLayout.Undefined,
        FinalLayout = VkImageLayout.PresentSrcKHR,
    };

    var depthAttachment = new VkAttachmentDescription
    {
        Format = VkFormat.D32SFloat,
        Samples = VkSampleCountFlags._1Bit,
        LoadOp = VkAttachmentLoadOp.Clear,
        StoreOp = VkAttachmentStoreOp.DontCare,
        StencilLoadOp = VkAttachmentLoadOp.DontCare,
        StencilStoreOp = VkAttachmentStoreOp.DontCare,
        InitialLayout = VkImageLayout.Undefined,
        FinalLayout = VkImageLayout.DepthStencilAttachmentOptimal,
    };

    var colorReference = new VkAttachmentReference
    {
        Attachment = 0,
        Layout = VkImageLayout.ColorAttachmentOptimal,
    };

    var depthReference = new VkAttachmentReference
    {
        Attachment = 1,
        Layout = VkImageLayout.DepthStencilAttachmentOptimal,
    };

    var subpass = new VkSubpassDescription
    {
        PipelineBindPoint = VkPipelineBindPoint.Graphics,
        ColorAttachmentCount = 1,
        ColorAttachments = &colorReference,
        DepthStencilAttachment = &depthReference,
    };

    var dependency = new VkSubpassDependency
    {
        SrcSubpass = VK.SUBPASS_EXTERNAL,
        DstSubpass = 0,
        SrcStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit | VkPipelineStageFlags.EarlyFragmentTestsBit,
        DstStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit | VkPipelineStageFlags.EarlyFragmentTestsBit,
        SrcAccessMask = VkAccessFlags.None,
        DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit | VkAccessFlags.DepthStencilAttachmentWriteBit,
    };

    var attachments = stackalloc VkAttachmentDescription[2];
    attachments[0] = attachment;
    attachments[1] = depthAttachment;

    var renderPass = device.CreateRenderPass(
        new VkRenderPassCreateInfo
        {
            AttachmentCount = 2,
            Attachments = attachments,
            SubpassCount = 1,
            Subpasses = &subpass,
            DependencyCount = 1,
            Dependencies = &dependency,
        },
        null
    );

    var framebuffers = new VkFramebuffer[imageViews.Length];

    // 缓冲提到循环外：stackalloc 在当前栈帧里直到方法返回才释放，
    // 放进循环会每轮叠加一块（项目铁律，CA2014）。
    var framebufferAttachments = stackalloc VkImageView[2];

    for (var i = 0; i < imageViews.Length; i++)
    {
        var colorView = imageViews[i];
        framebufferAttachments[0] = colorView;
        framebufferAttachments[1] = depthView;

        framebuffers[i] = device.CreateFramebuffer(
            new VkFramebufferCreateInfo
            {
                RenderPass = renderPass,
                AttachmentCount = 2,
                Attachments = framebufferAttachments,
                Width = extent.Width,
                Height = extent.Height,
                Layers = 1,
            },
            null
        );
    }

    // ── 着色器与管线 ────────────────────────────────────────
    using var compiler = ShaderC.CreateCompiler();
    using var options = ShaderC.CreateCompilerOptions();

    VkShaderModule CompileShader(ReadOnlySpan<byte> glsl, ShaderKind kind)
    {
        using var spirv = compiler.Compile(glsl, kind, "shader"u8, "main"u8, options);
        return ShaderModuleExtensions.FromSpirv(
            device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null
        );
    }

    using var shaderStages = new ShaderStages(
        device,
        [
            Presets.ShaderStage.Vertex(
                CompileShader(
                    """
                    #version 450
                    layout(location = 0) in vec2 position;
                    layout(location = 1) in vec3 inColor;
                    layout(location = 2) in float inDepth;
                    layout(location = 0) out vec3 color;
                    void main()
                    {
                        // inDepth 是**直接的深度缓冲值**（0..1，越大越远）。
                        // Vulkan 的 NDC z 也是 0..1，所以不需要再换算。
                        //
                        // 早先这里写死 0.0：所有线段都在最前面，星球一画就把整条轨道盖住
                        // ——包括挡在星球**前面**的那一段，看上去像轨道被剪断了。
                        gl_Position = vec4(position, inDepth, 1.0);
                        color = inColor;
                    }
                    """u8,
                    ShaderKind.VertexShader
                )
            ),
            Presets.ShaderStage.Fragment(
                CompileShader(
                    """
                    #version 450
                    layout(location = 0) in vec3 color;
                    layout(location = 0) out vec4 outColor;
                    void main()
                    {
                        outColor = vec4(color, 1.0);
                    }
                    """u8,
                    ShaderKind.FragmentShader
                )
            ),
        ],
        null
    );

    // 3 个属性：位置、颜色、深度（见 Vertex 的注释）。
    var vertexInput = new VertexInput(1, 3).AddBindingWithAttributes<Vertex>(0, 0, VkVertexInputRate.Vertex);
    var viewport = new VkViewport { Width = extent.Width, Height = extent.Height, MaxDepth = 1 };
    var scissor = new VkRect2D(extent);
    var viewportState = new VkPipelineViewportStateCreateInfo
    {
        ViewportCount = 1,
        Viewports = &viewport,
        ScissorCount = 1,
        Scissors = &scissor,
    };

    var pipelineLayout = device.CreatePipelineLayout([], [], null);

    // 线框管线：读深度、不写深度。
    //
    // 只有"读"才能让星球挡住它后面的轨道段，而挡住星球**前面**那段是错误的——
    // 这就是"星球把整条轨道剪断"的来源。但线的深度精度远不如实体：
    // 地图视图的 near/far 跨九个数量级，再参与深度**写**只会和实体互相 z-fighting，
    // 所以 DepthWriteEnable = false，线的顺序仍然由绘制顺序决定。
    // 线框管线：读深度、不写深度。
    //
    // 只有"读"才能让星球挡住它后面的轨道段，而挡住星球**前面**那段是错误的——
    // 这就是"星球把整条轨道剪断"的来源。但线的深度精度远不如实体：
    // 地图视图的 near/far 跨七个数量级，再参与深度**写**只会和实体互相 z-fighting，
    // 所以 DepthWriteEnable = false，线之间的顺序仍由绘制顺序决定。
    var lineDepthState = new VkPipelineDepthStencilStateCreateInfo
    {
        DepthTestEnable = true,
        DepthWriteEnable = false,
        DepthCompareOp = VkCompareOp.LessOrEqual,
    };

    var pipeline = device.CreateGraphicsPipeline(
        VkPipelineCache.NullHandle,
        new VkGraphicsPipelineCreateInfo
        {
            StageCount = shaderStages.Count,
            Stages = shaderStages,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.LineList,
            ViewportState = &viewportState,
            RasterizationState = Presets.Rasterization.Fill.CullNone,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &lineDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = pipelineLayout,
            RenderPass = renderPass,
            Subpass = 0,
        },
        null
    );

    // 星空专用：永远画在最底层，不参与深度。
    //
    // 星空是"无限远背景"，不该与实体的深度做任何比较。
    // 所有线共用一套深度公式（线顶点是屏幕空间的 2D + 深度）时，
    // 深空星点会被量化成接近 1 的值，和距离稍远的星球/地形深度撞上，
    // 表现为星星浮在星球和地形上——所以星空独立成一条管线：
    // 在实体之前画（不测不写深度），后面的实体自然覆盖它。
    var skyDepthState = new VkPipelineDepthStencilStateCreateInfo
    {
        DepthTestEnable = false,
        DepthWriteEnable = false,
        DepthCompareOp = VkCompareOp.Always,
    };

    var skyPipeline = device.CreateGraphicsPipeline(
        VkPipelineCache.NullHandle,
        new VkGraphicsPipelineCreateInfo
        {
            StageCount = shaderStages.Count,
            Stages = shaderStages,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.LineList,
            ViewportState = &viewportState,
            RasterizationState = Presets.Rasterization.Fill.CullNone,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &skyDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = pipelineLayout,
            RenderPass = renderPass,
            Subpass = 0,
        },
        null
    );

    // ── 实体网格管线（真实视图）────────────────────────────
    // 顶点着色器把"物体局部坐标"乘上模型矩阵搬到相机相对空间，再乘投影。
    // 相机相对坐标是刻意的：飞船在星球表面 6.4e6 m 处，直接用世界坐标的 float
    // 会只剩 0.5 m 精度，3 m 直径的贮箱会被量化得坑坑洼洼。
    // 顶点着色器由地形与普通天体/飞船共用；只有片元不同：
    // 地形要细节噪声，天体与飞船只要干净的兰伯特。
    const string MeshVertexShaderText = """
        #version 450
        layout(location = 0) in vec3 position;
        layout(location = 1) in vec3 normal;
        layout(location = 2) in vec3 inColor;

        layout(push_constant) uniform Push {
            mat4 viewProj;
            mat4 model;
        } push;

        layout(location = 0) out vec3 vNormal;
        layout(location = 1) out vec3 vColor;
        layout(location = 2) out vec3 vLight;
        layout(location = 3) out vec3 vWorld;
        layout(location = 4) out float vRadius;

        void main()
        {
            // model 矩阵前三行的第 4 个分量在仿射变换里恒为 0，
            // 这里借来放"指向太阳的单位向量"。push constant 的 128 字节
            // 已经被两个 mat4 占满，腾不出地方；用完后必须清零，
            // 否则它会参与 dot(model[i], vec4(p, 1)) 把位置算错。
            mat4 model = push.model;
            vLight = vec3(model[0].w, model[1].w, model[2].w);
            model[0].w = 0.0;
            model[1].w = 0.0;
            model[2].w = 0.0;

            vec4 worldPos = model * vec4(position, 1.0);
            gl_Position = push.viewProj * worldPos;
            vNormal = normal;
            vColor = inColor;

            // 细节噪声必须用**行星局部坐标**（米），不能用相机相对坐标：
            // 后者随相机移动，噪声图案会跟着镜头滑，看起来就是画面在闪。
            float modelScale = length(model[0].xyz);
            vWorld = position * modelScale;

        }
        """;

    byte[] meshVertexShader = Encoding.UTF8.GetBytes(MeshVertexShaderText);

    using var terrainStages = new ShaderStages(
        device,
        [
            Presets.ShaderStage.Vertex(
                CompileShader(
                    meshVertexShader,
                    ShaderKind.VertexShader
                )
            ),
            Presets.ShaderStage.Fragment(
                CompileShader(
                    """
                    #version 450
                    layout(location = 0) in vec3 vNormal;
                    layout(location = 1) in vec3 vColor;
                    layout(location = 2) in vec3 vLight;
                    layout(location = 3) in vec3 vWorld;
                    layout(location = 4) in float vRadius;
                    layout(location = 0) out vec4 outColor;

                    // 四层灰度细节：0 草 / 1 岩 / 2 沙 / 3 雪。
                    layout(set = 0, binding = 0) uniform sampler2DArray detailTextures;

                    // 像素级细节噪声。贴图在 200 km 高空会放大到 4–5 km/texel，
                    // 再怎么加分辨率也糊；细节必须由着色器按世界坐标现算。
                    float hash13(vec3 p)
                    {
                        p = fract(p * 0.1031);
                        p += dot(p, p.yzx + 33.33);
                        return fract((p.x + p.y) * p.z);
                    }

                    float vnoise(vec3 p)
                    {
                        vec3 i = floor(p);
                        vec3 f = fract(p);
                        f = f * f * (3.0 - 2.0 * f);

                        return mix(
                            mix(mix(hash13(i + vec3(0, 0, 0)), hash13(i + vec3(1, 0, 0)), f.x),
                                mix(hash13(i + vec3(0, 1, 0)), hash13(i + vec3(1, 1, 0)), f.x), f.y),
                            mix(mix(hash13(i + vec3(0, 0, 1)), hash13(i + vec3(1, 0, 1)), f.x),
                                mix(hash13(i + vec3(0, 1, 1)), hash13(i + vec3(1, 1, 1)), f.x), f.y),
                            f.z);
                    }

                    // 三平面采样：按法线加权三个轴向投影。
                    // 不用 UV 属性——那要改顶点格式，而且球面 UV 在极点会挤成一团；
                    // triplanar 在任何朝向下密度都均匀，陡坡也不会被拉成条纹。
                    float sampleDetailTriplanar(vec3 p, vec3 n, float layer)
                    {
                        vec3 blend = pow(abs(normalize(n)), vec3(8.0));
                        blend /= max(blend.x + blend.y + blend.z, 1e-4);

                        vec3 q = p * 0.10;   // 约 10 m 一张图，近地面看上去是细碎颗粒

                        float x = texture(detailTextures, vec3(q.yz, layer)).r;
                        float y = texture(detailTextures, vec3(q.xz, layer)).r;
                        float z = texture(detailTextures, vec3(q.xy, layer)).r;

                        return x * blend.x + y * blend.y + z * blend.z;
                    }

                    void main()
                    {
                        // 标准兰伯特 + 环境光。半兰伯特会把缓坡的明暗压成一条平线，
                        // 山脉看起来像贴图上的色块；标准兰伯特才有立体感。
                        float n = dot(normalize(vNormal), normalize(vLight));
                        float diffuse = max(n, 0.0);
                        // 交换链是 UNORM，颜色不做 sRGB 转换；直射系数大于 1，
                        // 被太阳照到的那一侧才真正亮得起来（超出 1 会被钳位）。
                        float shade = 0.30 + 1.00 * diffuse;

                        // 三个尺度的细节：8 km / 2.5 km / 1.2 km。
                        // 最细的一层按距离淡出，否则 200 km 高空会因采样不足而闪烁。
                        // gl_FragCoord.w = 1/w_clip，也就是到相机的视深。
                        // 不能用 length(vWorld)：那是行星局部坐标，恒等于星球半径。
                        float distanceMeters = 1.0 / max(gl_FragCoord.w, 1e-6);
                        float fineFade = clamp(1.0 - distanceMeters / 120000.0, 0.0, 1.0);

                        float detail = vnoise(vWorld * 0.000125) * 0.50
                                     + vnoise(vWorld * 0.00040) * 0.32
                                     + vnoise(vWorld * 0.00085) * 0.18 * fineFade;

                        float textureShade = 0.84 + 0.32 * detail;

                        // ── 近地面：换成贴图颗粒 ──
                        // 4 km 内逐渐从程序噪声过渡到贴图。远处必须淡出：
                        // 一个像素跨几十个 tile 时，贴图会变成高频闪烁的噪点。
                        float nearFade = clamp(1.0 - distanceMeters / 4000.0, 0.0, 1.0);

                        if (nearFade > 0.002)
                        {
                            float slope = 1.0 - clamp(dot(normalize(vNormal), normalize(vWorld)), 0.0, 1.0);

                            // 分带直接读顶点色：颜色本来就按海拔与湿度分好了（草/沙/岩/雪），
                            // 再传一次海拔进来只会多一条可能出错的链路。
                            //   · 雪：三通道都很亮；
                            //   · 沙：红显著高于蓝，且整体偏亮；
                            //   · 岩：坡度陡。
                            float whiteness = min(vColor.r, min(vColor.g, vColor.b));
                            float snowMask = smoothstep(0.72, 0.88, whiteness);
                            float warmth = clamp((vColor.r - vColor.b) * 3.2, 0.0, 1.0);
                            float sandMask = warmth * smoothstep(0.45, 0.66, vColor.r);
                            float rockMask = smoothstep(0.30, 0.55, slope);

                            float texel = sampleDetailTriplanar(vWorld, vNormal, 0.0);
                            texel = mix(texel, sampleDetailTriplanar(vWorld, vNormal, 1.0), rockMask);
                            texel = mix(texel, sampleDetailTriplanar(vWorld, vNormal, 2.0), sandMask);
                            texel = mix(texel, sampleDetailTriplanar(vWorld, vNormal, 3.0), snowMask);

                            // 0.50 + 0.90 × 灰度：贴图均值 0.75 时乘数≈1.18，
                            // 岩石（暗）压下去、雪（亮）提上来，对比足够看得出来。
                            textureShade = mix(textureShade, 0.30 + 1.25 * texel, nearFade);
                        }

                        // UNORM 交换链没有 sRGB 转换，线性直出会整体偏暗。
                        //
                        // 先做软钳位再做 0.86 的 gamma：直射面（vColor 0.8 × 光照 1.5）
                        // 线性值会到 1.3，硬钳位后是一片纯白，贴图颗粒和坡面明暗全被吃掉。
                        // Reinhard 把高光压回来，再乘 1.55 把中间调拉回原来的亮度。
                        vec3 lit = max(vColor * shade * textureShade, 0.0);
                        lit = lit / (1.0 + lit);
                        outColor = vec4(pow(clamp(lit * 1.55, 0.0, 1.0), vec3(0.86)), 1.0);
                    }
                    """u8,
                    ShaderKind.FragmentShader
                )
            ),
        ],
        null
    );

    // 天体/飞船用的干净片元：没有地形细节噪声，也没有地形的 gamma 提亮。
    // 之前所有球体共用地形着色器，结果 Tunar/Tolar 表面也被套上了地表的斑驳感。
    using var bodyStages = new ShaderStages(
        device,
        [
            Presets.ShaderStage.Vertex(
                CompileShader(
                    meshVertexShader,
                    ShaderKind.VertexShader
                )
            ),
            Presets.ShaderStage.Fragment(
                CompileShader(
                    """
                    #version 450
                    layout(location = 0) in vec3 vNormal;
                    layout(location = 1) in vec3 vColor;
                    layout(location = 2) in vec3 vLight;
                    layout(location = 0) out vec4 outColor;

                    void main()
                    {
                        float n = dot(normalize(vNormal), normalize(vLight));
                        float diffuse = max(n, 0.0);
                        float shade = 0.38 + 0.78 * diffuse;
                        outColor = vec4(vColor * shade, 1.0);
                    }
                    """u8,
                    ShaderKind.FragmentShader
                )
            ),
        ],
        null
    );

    var meshPushRange = new VkPushConstantRange
    {
        StageFlags = VkShaderStageFlags.VertexBit,
        Offset = ByteSize.Zero,
        Size = ByteSize.Of<float>(32),   // 两个 mat4 = 128 字节
    };

    var detailView = device.CreateImageView(
        new VkImageViewCreateInfo
        {
            Image = detailImage.VkImage,
            ViewType = VkImageViewType._2DArray,
            Format = VkFormat.R8G8B8A8UNorm,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                LevelCount = 1,
                LayerCount = detailLayerCount,
            },
        },
        null
    );

    var detailSampler = device.CreateSampler(
        new VkSamplerCreateInfo
        {
            MagFilter = VkFilter.Linear,
            MinFilter = VkFilter.Linear,
            MipmapMode = VkSamplerMipmapMode.Nearest,
            AddressModeU = VkSamplerAddressMode.Repeat,
            AddressModeV = VkSamplerAddressMode.Repeat,
            AddressModeW = VkSamplerAddressMode.Repeat,
            MaxLod = 0f,
        },
        null
    );

    var detailBinding = new VkDescriptorSetLayoutBinding
    {
        Binding = 0,
        DescriptorType = VkDescriptorType.CombinedImageSampler,
        DescriptorCount = 1,
        StageFlags = VkShaderStageFlags.FragmentBit,
    };

    var detailSetLayout = device.CreateDescriptorSetLayout(
        new VkDescriptorSetLayoutCreateInfo { BindingCount = 1, Bindings = &detailBinding },
        null
    );

    var detailPoolSize = new VkDescriptorPoolSize
    {
        Type = VkDescriptorType.CombinedImageSampler,
        DescriptorCount = 1,
    };

    var detailPool = device.CreateDescriptorPool(
        new VkDescriptorPoolCreateInfo
        {
            MaxSets = 1,
            PoolSizeCount = 1,
            PoolSizes = &detailPoolSize,
        },
        null
    );

    // 初始化阶段的一次性分配，不在主循环里，stackalloc 安全。
    Span<VkDescriptorSet> detailSets = stackalloc VkDescriptorSet[1];

    device.AllocateDescriptorSets(
        new VkDescriptorSetAllocateInfo
        {
            DescriptorPool = detailPool,
            DescriptorSetCount = 1,
            SetLayouts = &detailSetLayout,
        },
        detailSets
    );

    var detailSet = detailSets[0];

    var detailImageInfo = new VkDescriptorImageInfo
    {
        Sampler = detailSampler,
        ImageView = detailView,
        ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
    };

    var detailWrite = new VkWriteDescriptorSet
    {
        DstSet = detailSet,
        DstBinding = 0,
        DescriptorCount = 1,
        DescriptorType = VkDescriptorType.CombinedImageSampler,
        ImageInfo = &detailImageInfo,
    };

    device.UpdateDescriptorSets([detailWrite], []);

    var meshPipelineLayout = device.CreatePipelineLayout([], [meshPushRange], null);

    // 只有地形管线需要描述符集；其余管线继续用空布局。
    var terrainPipelineLayout = device.CreatePipelineLayout([detailSetLayout], [meshPushRange], null);

    var meshDepthState = new VkPipelineDepthStencilStateCreateInfo
    {
        DepthTestEnable = true,
        DepthWriteEnable = true,
        DepthCompareOp = VkCompareOp.LessOrEqual,
    };

    // 不剔除背面：球面与圆柱的绕序各写各的，靠深度测试解决遮挡更省心，
    // 而且我们的三角形数量少到剔除带来的收益可以忽略。
    var meshVertexInput = new VertexInput(1, 3).AddBindingWithAttributes<MeshVertexGpu>(
        0,
        0,
        VkVertexInputRate.Vertex
    );

    var meshPipeline = device.CreateGraphicsPipeline(
        VkPipelineCache.NullHandle,
        new VkGraphicsPipelineCreateInfo
        {
            StageCount = bodyStages.Count,
            Stages = bodyStages,
            VertexInputState = meshVertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = Presets.Rasterization.Fill.CullNone,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &meshDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = meshPipelineLayout,
            RenderPass = renderPass,
            Subpass = 0,
        },
        null
    );

    // 星球专用的"无深度 + 背面剔除"变体。
    //
    // 两件事必须一起做：
    //
    // ① 关深度。星球半径 6.4e6 m，飞船 10 m，差六个数量级。同一个投影下深度缓冲
    //    在星球那一侧几乎无法分辨相邻三角形（32 位浮点在 z_ndc≈1 附近精度是 6e-8，
    //    换算到 10⁷ m 的距离就是"要差一千万米才分得开"），于是星球表面闪烁、破面，
    //    飞船离得越远越明显。先画星球（不写深度）再画飞船（写深度），飞船自然盖在上面。
    //
    // ② 背面剔除。关了深度之后，背面三角形会毫无阻拦地盖住正面。
    //    星球是凸体，剔掉背面就完全正确，不需要深度。
    //
    // ProceduralMesh.Sphere 的绕序是"从外看逆时针"，而 Vulkan 默认正面是顺时针，
    // 所以这里要显式把 FrontFace 设成 CounterClockwise，否则会把正面剔掉。
    var planetRasterState = new PtrOwner<VkPipelineRasterizationStateCreateInfo>(
        new VkPipelineRasterizationStateCreateInfo
        {
            CullMode = VkCullModeFlags.BackBit,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1.0f,
        }
    );

    // 星球与地形也开深度。
    // 之前靠"远→近排序 + 无深度"来遮挡，相邻 patch 的距离几乎相等时，
    // 排序结果会在帧间互换，画面上就是成片的色块闪烁（无深度下谁后画谁赢）。
    // 开深度后绘制顺序不再影响结果，闪烁从根上消失。
    var planetDepthState = new VkPipelineDepthStencilStateCreateInfo
    {
        DepthTestEnable = true,
        DepthWriteEnable = true,
        DepthCompareOp = VkCompareOp.LessOrEqual,
    };

    // 天体球的剔除状态：只留朝外的一面。
    //
    // 不剔除时前后两层三角形都参与深度测试，球越大、深度精度越差
    // （Tolar 半径 3.18e8 m，相机在 10 倍半径外），相邻三角形在深度上分不开，
    // 表现是一整颗球被撕成规则网格、只剩零星像素——Tunar 半径小所以看不出来。
    // 凸球只要剔掉背面就完全正确，也不需要靠深度解决自遮挡。
    // 天体球的剔除状态：保持不剔除。
    //
    // 试过三种组合（Back+CCW、Back+CW、Front+CCW）都会把整颗球剔没——
    // 说明 ProceduralMesh.Sphere 的环绕方向与这里的 frontFace 约定对不上，
    // 而球体数量很少，交给深度测试足够。Tolar 的破面另由近平面精度解决（见相机段）。
    var bodyRasterState = new PtrOwner<VkPipelineRasterizationStateCreateInfo>(
        new VkPipelineRasterizationStateCreateInfo
        {
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1.0f,
        }
    );

    var planetPipeline = device.CreateGraphicsPipeline(
        VkPipelineCache.NullHandle,
        new VkGraphicsPipelineCreateInfo
        {
            StageCount = terrainStages.Count,
            Stages = terrainStages,
            VertexInputState = meshVertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = planetRasterState,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &planetDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = terrainPipelineLayout,
            RenderPass = renderPass,
            Subpass = 0,
        },
        null
    );

    // 其他天体（恒星、卫星）走 bodyPipeline，用 bodyRasterState 剔除背面。
    var bodyPipeline = device.CreateGraphicsPipeline(
        VkPipelineCache.NullHandle,
        new VkGraphicsPipelineCreateInfo
        {
            StageCount = bodyStages.Count,
            Stages = bodyStages,
            VertexInputState = meshVertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = bodyRasterState,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &planetDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = meshPipelineLayout,
            RenderPass = renderPass,
            Subpass = 0,
        },
        null
    );

    // ── 命令与同步 ──────────────────────────────────────────
    var commandPool = device.CreateCommandPool(
        new VkCommandPoolCreateInfo
        {
            QueueFamilyIndex = queueFamily,
            Flags = VkCommandPoolCreateFlags.ResetCommandBufferBit,
        },
        null
    );
    var commandBuffer = device.AllocateCommandBuffer(
        new VkCommandBufferAllocateInfo { CommandPool = commandPool, Level = VkCommandBufferLevel.Primary }
    );

    var imageAvailable = device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
    var renderFinished = images.Select(_ => device.CreateSemaphore(new VkSemaphoreCreateInfo(), null)).ToArray();
    var frameFence = device.CreateFence(VkFenceCreateFlags.SignaledBit, null);

    // ── 上传细节贴图（一次性命令）──────────────────────────
    // 四层共用一段 barrier：undefined → TransferDst → ShaderReadOnly。
    // 图像创建时声明为 Undefined 布局，所以这里必须显式转换，否则采样结果是黑的。
    {
        commandBuffer.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);

        var detailRange = new VkImageSubresourceRange
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            LevelCount = 1,
            LayerCount = detailLayerCount,
        };

        var toTransfer = new VkImageMemoryBarrier
        {
            SrcAccessMask = 0,
            DstAccessMask = VkAccessFlags.TransferWriteBit,
            OldLayout = VkImageLayout.Undefined,
            NewLayout = VkImageLayout.TransferDstOptimal,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Image = detailImage.VkImage,
            SubresourceRange = detailRange,
        };

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TopOfPipeBit,
            VkPipelineStageFlags.TransferBit,
            0,
            [],
            [],
            [toTransfer]);

        for (int layer = 0; layer < detailLayerCount; layer++)
        {
            commandBuffer.CopyBufferToImage(
                detailStaging,
                detailImage.VkImage,
                VkImageLayout.TransferDstOptimal,
                [
                    new VkBufferImageCopy
                    {
                        BufferOffset = new ByteSize64((ulong)(layer * detailTextureSize * detailTextureSize * 4)),
                        ImageSubresource = new VkImageSubresourceLayers
                        {
                            AspectMask = VkImageAspectFlags.ColorBit,
                            MipLevel = 0,
                            BaseArrayLayer = layer,
                            LayerCount = 1,
                        },
                        ImageExtent = new VkExtent3D
                        {
                            Width = detailTextureSize,
                            Height = detailTextureSize,
                            Depth = 1,
                        },
                    },
                ]);
        }

        var toShaderRead = toTransfer;
        toShaderRead.SrcAccessMask = VkAccessFlags.TransferWriteBit;
        toShaderRead.DstAccessMask = VkAccessFlags.ShaderReadBit;
        toShaderRead.OldLayout = VkImageLayout.TransferDstOptimal;
        toShaderRead.NewLayout = VkImageLayout.ShaderReadOnlyOptimal;

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.FragmentShaderBit,
            0,
            [],
            [],
            [toShaderRead]);

        commandBuffer.End();

        var uploadFence = device.CreateFence(default, null);
        queue.Submit([], [], [commandBuffer], [], uploadFence);
        device.WaitForFence(uploadFence, -1);
        device.DestroyFence(uploadFence, null);
    }

    // ── ImGui ──────────────────────────────────────────────
    var imguiContext = ImGui.CreateContext();
    ImGui.GetIO().IniFilename = null;

    using var glfwBackend = new GlfwBackend(window, GlfwBackend.ClientApi.Vulkan);
    using var vulkanBackend = new VulkanBackend(
        new VulkanBackend.CreateInfo
        {
            Device = device,
            GraphicsQueue = queue,
            RenderPass = renderPass,
            SubPass = 0,
            MinImageCount = imageCount,
            ImageCount = imageViews.Length,
            SampleCount = VkSampleCountFlags._1Bit,
            DescriptorPoolSize = 64,
            MinAllocationSize = new ByteSize64(1024 * 1024),
        }
    );

    // ── 主循环 ──────────────────────────────────────────────
    var scratch = new Vertex[MaxVertices];
    var aspect = extent.Width / (float)extent.Height;
    const double fovY = 1.0;

    int consecutiveErrors = 0;
    string lastStateSignature = string.Empty;
    double nextSnapshot = 0.0;

    // ── 截图用的一次性资源 ──
    // 图像拷贝目标必须是"可映射 + TransferDst"，而且只在第一次截图时创建。
    var captureBarrier = new VkImageMemoryBarrier[1];
    var captureRegion = new VkBufferImageCopy[1];
    bool captureBufferReady = false;
    VkBuffer captureBuffer = default;
    VmaAllocation captureAllocation = default;
    void* captureMapped = null;
    long captureBytes = 0;

    void EnsureCaptureBuffer(int width, int height)
    {
        if (captureBufferReady) return;

        captureBytes = (long)width * height * 4;

        allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = new ByteSize64((ulong)captureBytes),
                Usage = VkBufferUsageFlags.TransferDstBit,
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out captureBuffer,
            out captureAllocation,
            out var info);

        captureMapped = info.PMappedData;

        captureRegion[0] = new VkBufferImageCopy
        {
            BufferOffset = new ByteSize64(0),
            BufferRowLength = 0,
            BufferImageHeight = 0,
            ImageSubresource = new VkImageSubresourceLayers
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
            ImageOffset = new VkOffset3D { X = 0, Y = 0, Z = 0 },
            ImageExtent = new VkExtent3D { Width = width, Height = height, Depth = 1 },
        };

        captureBufferReady = true;
    }

    static VkImageMemoryBarrier CaptureBarrier(VkImageLayout from, VkImageLayout to)
    {
        return new VkImageMemoryBarrier
        {
            SrcAccessMask = from == VkImageLayout.PresentSrcKHR
                ? VkAccessFlags.MemoryReadBit
                : VkAccessFlags.TransferReadBit,
            DstAccessMask = to == VkImageLayout.PresentSrcKHR
                ? VkAccessFlags.MemoryReadBit
                : VkAccessFlags.TransferWriteBit,
            OldLayout = from,
            NewLayout = to,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Image = default,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
        };
    }

    // ── 每帧复用的栈缓冲，必须声明在循环外 ──
    //
    // 这是本项目最贵的一个坑：stackalloc 写在循环体里时，**每次迭代都会在当前栈帧上
    // 再占一块，直到方法返回才释放**。主循环每帧跑一次，于是每帧泄漏 160 字节栈
    // （VkClearValue[2] 32 字节 + float[32] 128 字节）。
    //
    // 后果是跑满约 9000 帧后 1.5 MB 的线程栈被吃光，然后**任何**需要栈的调用都会
    // 栈溢出——不可捕获，进程当场消失。实测崩溃点是 `0.0167.ToString("F5")`
    // （.NET 的 Dragon4 → BigInteger.Pow10 要栈上缓冲区），但那只是最后一根稻草，
    // 与数值无关：换成别的数字照样崩。
    //
    // 所以：凡是要每帧用的栈缓冲，一律提到循环外；需要更大缓冲时用堆数组。
    VkClearValue* clearValues = stackalloc VkClearValue[2];
    Span<float> pushConstants = stackalloc float[32];
    Span<byte> pushBytes = MemoryMarshal.AsBytes(pushConstants);

    while (!window.ShouldClose)
    {
        try
        {
            Log.Frame++;

            // 栈水位看门狗：每 600 帧量一次剩余栈。
            // 栈泄漏不会立刻暴露（要跑几千帧才崩），但它有明确的特征——剩余栈单调下降。
            // 提前告警比"跑了十分钟后在一个无关的数字格式化里崩掉"好得多。
            if (Log.Frame % 600 == 0)
            {
                long remaining = Program.RemainingStackBytes();

                if (remaining < 512 * 1024)
                    Log.Warn($"stack low: {remaining} bytes left at frame {Log.Frame}");
            }

            Log.Stage("poll events");
            Glfw.PollEvents();

            double now = Glfw.Time;
            double frameSeconds = Math.Max(0.0, now - lastTime);
            lastTime = now;

            // --stress：每帧把两套相机推到边界，并在两种视图与两种飞行相机之间来回切。
            // 存在的意义是把"某些相机/轨道组合下崩溃"这类问题逼出来——
            // 手动拖动很难恰好撞上那个组合。
            if (stress)
            {
                flightYaw = now * 3.0;
                flightPitch = Math.Sin(now * 2.0) * 1.45;
                flightDistance = 10.0 + 49_990.0 * (0.5 + 0.5 * Math.Sin(now * 1.3));

                yaw = now * 2.0;
                pitch = Math.Sin(now * 1.7) * 1.45;
                distance = 1.0e5 + (3.0e12 - 1.0e5) * (0.5 + 0.5 * Math.Sin(now * 0.7));

                flightView = ((int)(now * 2.0) & 1) == 0;
                chaseCamera = ((int)(now * 3.0) & 1) == 0;
            }
            else if (flightSpinRate != 0.0)
            {
                // 匀速绕行。用"首次生效的时刻"做零点：启动加载的几秒不算进角度里。
                if (flightSpinStartTime < 0.0) flightSpinStartTime = now;

                flightYaw = flightSpinStart +
                    (now - flightSpinStartTime) * flightSpinRate * (Math.PI / 180.0);
            }

            // 点火期间把时间加速压到 60x。
            // 理由：有限推力积分是步进的，warp 到 1e5 意味着一帧要积 1600 秒，
            // 既算不动也没有意义（燃烧本身只有几分钟）。60x 下 182 秒的点火约 3 秒真实时间，
            // 刚好能看清"远点一点点抬起来"的过程。
            // 接近节点时把 warp 压下来。
            // 理由：姿态用真实时间积分，warp 1e5 下"120 秒后点火"只有 1 毫秒真实时间，
            // 飞船根本来不及转过去——点火方向就歪了。KSP 玩家本来也是提前降速对准的，
            // 这里把它做成自动的，避免每次转移都要手动算提前量。
            // 注意这里是**局部**限速，不能写回 timeScale：
            // 写回去的话，对准结束后 1x 会一直留着，182 秒的点火要烧三分钟真实时间。
            // （这个 bug 真的出现过——自检里点火烧了 74 秒才烧掉四分之一。）
            double effectiveScale = timeScale;

            if (vessel.Node is { IsEmpty: false } pendingNode)
            {
                double untilIgnition = pendingNode.Time - simTime;

                if (untilIgnition is > -120.0 and < 600.0)
                    effectiveScale = Math.Min(effectiveScale, 10.0);

                // 对准本身要花真实时间。10x 下"转 110°"要 100 秒游戏时间，
                // 于是飞船越过节点还在转 —— 点火点偏了 6°，四天后就是两万公里。
                // 所以误差大时直接降到 1x：对准是几秒钟的事，值得等。
                if (vessel.BurnAlignmentError() > 2.0 * Math.PI / 180.0)
                    effectiveScale = Math.Min(effectiveScale, 1.0);
            }

            if (vessel.IsBurning)
                effectiveScale = Math.Min(effectiveScale, 60.0);

            // 手动油门点火只准 1x。理由不是性能，是**操作**：
            // 手动飞行是"看着高度速度一点点动、随时修"的活，
            // 时间一加速就变成盲飞。KSP 也是推油门就禁 warp。
            if (vessel.IsManualThrusting)
                effectiveScale = 1.0;

            // 物理模式锁 1x：接触求解是固定步长的，高 warp 下一帧跨过几十秒
            // 会让“落地/弹起”直接跳过整个接触过程。
            //
            // 判据是"求解器还挂着"而不只是"贴着地"：撞地弹起后 IsOnSurface 会变 false，
            // 但船仍在物理气泡里（求解器继续推进），这时也必须锁 1x，
            // 否则一帧几百步会把弹起过程整段糊掉。
            if (vessel.IsOnGround)
                effectiveScale = Math.Min(effectiveScale, 1.0);

            // ── 不越过节点 ──
            // 高 warp 下一步就能跨过整个转移（1e5 × 0.1 s = 1e4 s 游戏时间），
            // 于是"设了节点却没烧"——捕获点火尤其明显。
            // 这里把步长钳到"节点前 2 分钟"落到一帧上，之后交给上面的降速规则去对准。
            if (!paused)
            {
                double advance = Math.Min(frameSeconds, 0.1) * effectiveScale;

                if (vessel.Node is { IsEmpty: false } nextNode)
                {
                    double stopAt = nextNode.Time - 120.0;
                    double remaining = stopAt - simTime;

                    if (remaining > 0.0 && advance > remaining)
                        advance = remaining;
                }

                simTime += advance;
            }

            // ── 手动控制输入 ──
            // 输入是语义量（-1..1），键位只在这里映射一次；以后接手柄/触屏只改这一段。
            double frameSecondsForControl = Math.Min(frameSeconds, 0.1);

            if (keyThrottleUp) throttle = Math.Min(1.0, throttle + frameSecondsForControl);
            if (keyThrottleDown) throttle = Math.Max(0.0, throttle - frameSecondsForControl);

            if (toggleSasRequested)
            {
                toggleSasRequested = false;

                if (vessel.Sas == SasMode.Hold)
                {
                    vessel.Sas = SasMode.Manual;
                    ui.Say("sas off", simTime);
                }
                else
                {
                    vessel.EngageHold();
                    ui.Say("sas hold", simTime);
                }
            }

            if (toggleRcsRequested)
            {
                toggleRcsRequested = false;
                vessel.Control.RcsEnabled = !vessel.Control.RcsEnabled;
                ui.Say(vessel.Control.RcsEnabled ? "rcs on" : "rcs off", simTime);
            }

            // 姿态控制：W/S 俯仰，A/D 偏航，Q/E 滚转。
            vessel.Control.Pitch = (keyPitchUp ? 1.0 : 0.0) - (keyPitchDown ? 1.0 : 0.0);
            vessel.Control.Yaw = (keyYawLeft ? 1.0 : 0.0) - (keyYawRight ? 1.0 : 0.0);
            vessel.Control.Roll = (keyRollLeft ? 1.0 : 0.0) - (keyRollRight ? 1.0 : 0.0);
            vessel.Control.Throttle = throttle;

            if (placeOnGroundRequested)
            {
                placeOnGroundRequested = false;

                // 放在当前星下点：方向取飞船相对天体的单位向量。
                // 放在卫星旁边时也成立，地形会按当前天体自动退化成球面。
                Double3 up = vessel.PositionAt(simTime).Normalized;

                if (vessel.HasTerrainForCurrentBody)
                    vessel.PlaceOnSurface(terrainSurface, up, simTime);
                else
                    vessel.PlaceOnSurface(up, simTime);

                throttle = 0.0;
                warpIndex = 0;
                timeScale = warpRates[warpIndex];
                ui.Say("placed on ground", simTime);
            }

            // 有节点时自动对准：把船头指向点火方向。
            // 这不是"辅助作弊"，是 KSP 里 SAS 的 hold-target 行为；
            // 没有它，每次转移点火都得手动把船转到位，碎片时间玩不动。
            if (vessel.Node is { IsEmpty: false } burnNode)
            {
                // 用 PendingBurnDirection（当前时刻的节点方向），
                // 不是 DeltaVVector（历元时刻的向量）——见 Vessel 里的注释。
                vessel.SasTargetDirection = vessel.PendingBurnDirection();
                vessel.Sas = SasMode.TrackDirection;
            }
            else if (vessel.Sas == SasMode.TrackDirection)
            {
                vessel.Sas = SasMode.Manual;
            }

            // 唯一的时间入口：滑行解析求值、点火 RK4 积分、结束时检查 SOI。
            Log.Stage("sim sync");
            // --burn：无人值守点火。超过燃烧时长后收油门（物理会自然接管）。
            if (burnSeconds >= 0.0)
                vessel.Control.Throttle = simTime < burnSeconds ? 1.0 : 0.0;

            vessel.SyncTo(system, simTime);

            // 姿态积分用**真实时间**（不是游戏时间）：转两秒就是转两秒，
            // 与时间加速无关。这不是偷懒——KSP 在高时间加速下直接禁止姿控，
            // 我们的自动驾驶需要在节点前把船对准，所以改成"一直可转"，
            // 但转速仍受真实作动力矩限制，不会因为 warp 1e5 就瞬间转头。
            vessel.StepAttitude(frameSecondsForControl);

            // 地面状态转换只打一行：落地/起飞是否真的发生，比看画面可靠。
            int groundState = vessel.IsOnSurface ? 1 : 0;
            if (groundState != lastGroundState)
            {
                Log.Info($"[ground] landed={groundState == 1} " +
                         $"alt={vessel.SurfaceAltitude:F2}m " +
                         $"vel={vessel.StateAt(simTime).Velocity.Length:F2}m/s " +
                         $"validOrbit={vessel.HasValidOrbit}");

                // ── 撞地时把接触求解器挂上 ──
                // 之前这里只有 --ground 启动时创建的求解器，空中落地的船永远拿不到它，
                // 一路走旧弹簧-阻尼模型。那条路径下姿态积分会被 StepAttitude 分流掉
                // （"贴地且无求解器"时直接返回 0），倾斜的船冻在原地不动，
                // 看起来就像落地那一下被摆正了。Bepu 按真实接触点解力与力矩，
                // 60° 该翻就翻、10° 该站就站。
                //
                // 只在"刚落地"这一刻创建：此时姿态是撞击瞬间的真实姿态，
                // 必须原样传给刚体，不能让它用默认单位四元数重新摆正。
                if (groundState == 1 && useBepu && vessel.ContactSolver is null)
                {
                    // 地形在本次运行内不变，求解器建一次就复用；只有还没建过才创建。
                    bepuWorld ??= new BepuContactWorld(
                        terrainSurface,
                        hullWidth: 2.4,
                        hullHalfHeight: Math.Max(0.5, -vessel.LowestContactOffset));

                    Double3 contactUp = vessel.PositionAt(simTime).Normalized;

                    bepuWorld.Rebuild(
                        contactUp,
                        vessel.TotalMass,
                        vessel.PositionAt(simTime),
                        vessel.Attitude.Orientation,
                        vessel.StateAt(simTime).Velocity);

                    vessel.ContactSolver = bepuWorld;

                    double tiltDegrees = Math.Acos(Math.Clamp(
                        Double3.Dot(vessel.Attitude.ThrustAxisWorld, contactUp), -1.0, 1.0)) * 180.0 / Math.PI;

                    Log.Info($"[ground] 撞地接管：Bepu 求解器已挂上（姿态倾斜 {tiltDegrees:F1}°）");
                }

                lastGroundState = groundState;
            }

            // ── 飞离地面后释放求解器 ──
            // 物理模式由"有没有求解器"决定（见 Vessel.SyncTo），所以只要还挂着，
            // 弹起、翻滚、再落地都在同一套物理里连续演化——这正是需要的。
            // 但求解器是固定步长的，真飞远了必须交回解析轨道，否则 warp 下会白算。
            //
            // 阈值 2000 m：碰撞网格是 6000 m 见方（±3000），2 km 仍在物理气泡内，
            // 也远超任何着陆弹跳（撞 30 m/s 才弹 1 m 量级）。
            // 换句话说：只要还可能碰到地面，就交给 Bepu 算。
            if (vessel.ContactSolver is not null && !vessel.IsOnSurface && vessel.SurfaceAltitude > 2000.0)
            {
                vessel.ContactSolver = null;

                Log.Info($"[ground] 已离地 {vessel.SurfaceAltitude / 1000.0:F1} km，交回轨道积分");
            }

            // 状态变化立刻落盘。崩溃前最后一条状态记录就是最有力的线索：
            // "进 Tunar SOI 之后下一帧崩了"比"某处崩了"有用得多。
            string signature =
                $"body={vessel.Body.Id} burn={vessel.BurnPhase} " +
                $"node={(vessel.Node is null ? "no" : "yes")} " +
                $"view={(flightView ? "flight" : "map")} cam={(chaseCamera ? "chase" : "free")} " +
                $"warp={warpIndex}{(paused ? " paused" : "")}";

            if (signature != lastStateSignature)
            {
                lastStateSignature = signature;
                Log.Info($"state  {signature}");
            }

            // 每 5 秒一条快照：崩溃时能看到"最后正常的数值是什么"。
            if (now >= nextSnapshot)
            {
                nextSnapshot = now + 5.0;
                OrbitalElements snapshot = vessel.Orbit.Elements;

                Log.Info(
                    $"snap   t={simTime:F0}s r={vessel.PositionAt(simTime).Length / 1000.0:F0}km " +
                    $"a={snapshot.SemiMajorAxis:E4} e={snapshot.Eccentricity:F5} " +
                    $"prop={vessel.PropellantMass:F1}kg rem={vessel.BurnRemainingDeltaV:F0}m/s");
            }

            // 点火一结束就把时间加速交还给 1x。
            //
            // Execute 会把 warp 抬到 100x（否则 182 秒的燃烧要看三分钟），
            // 但烧完之后如果还停在 100x，飞船会在几秒内冲过整个转移轨道，
            // 玩家根本没机会看清"现在飞到哪了"。原地停住、由玩家自己决定什么时候再加速，
            // 才是 KSP 的节奏。
            if (vessel.ConsumeBurnCompletion())
            {
                warpIndex = 0;
                timeScale = warpRates[0];

                if (demo)
                    Log.Info("[demo] burn complete -> warp reset to 1x");
                else
                    ui.Say("burn complete: warp reset to 1x", simTime);
            }

            if (demo && now >= nextDemoLog)
            {
                nextDemoLog = now + 1.0;
                Log.Info(
                    $"[demo] t={simTime:F0} body={vessel.Body.Id} " +
                    $"a={vessel.Orbit.Elements.SemiMajorAxis:E3} e={vessel.Orbit.Elements.Eccentricity:F4} " +
                    $"r={vessel.PositionAt(simTime).Length / 1000.0:F0}km " +
                    $"burn={vessel.BurnPhase} rem={vessel.BurnRemainingDeltaV:F0} " +
                    $"prop={vessel.PropellantMass:F1} " +
                    $"aim={vessel.BurnAlignmentError() * 180.0 / Math.PI:F2}deg " +
                    $"sas={vessel.Sas} w={vessel.Attitude.AngularVelocity.Length:F4} " +
                    $"gim={vessel.Gimbal.Deflection.Length * 180.0 / Math.PI:F2}deg " +
                    $"tq={vessel.LastAttitudeTorque:F0}");
            }

            // 自检状态机：转移点火 → 进 SOI → 设捕获节点 → 捕获完成
            if (demo)
            {
                if (demoStage == 0 && vessel.BurnPhase == BurnPhase.Finished)
                {
                    demoStage = 1;

                    // 上一步的通用逻辑已经把 warp 拉回 1x 了；自检要跑完整任务，
                    // 这里自己再提速（真实玩家此时会按 . 手动加速）。
                    warpIndex = coast ? 4 : 5;
                    timeScale = warpRates[warpIndex];

                    Log.Info(coast
                        ? "[demo] transfer burn finished -> coasting at 1e4"
                        : "[demo] transfer burn finished");

                    // ── 转移精度自检 ──
                    // "计划扔了 7,901 km、实际到了 20,922 km"这种偏差必须能定位到
                    // 是**时刻**错还是**方向**错，否则只能瞎调参数。
                    // 到达点对时刻极敏感：Tunar 走 1018 m/s，晚到 1 小时位置就差 3,700 km。
                    if (ui.Plan is { } planned)
                    {
                        OrbitalElements actual = vessel.Orbit.Elements;
                        double apActual = actual.ApoapsisRadius;
                        double apPlanned = planned.TransferOrbit.ApoapsisRadius;
                        double arrivalShift =
                            simTime + vessel.Orbit.TimeToApoapsis(simTime) - planned.ArrivalTime;

                        Log.Info(
                            $"[demo] xfer apo actual={apActual / 1000.0:F0}km " +
                            $"planned={apPlanned / 1000.0:F0}km " +
                            $"Δ={(apActual - apPlanned) / 1000.0:F0}km " +
                            $"arrivalShift={arrivalShift:F0}s " +
                            $"dv={vessel.BurnTotalDeltaV:F1}/{planned.DeltaV1:F1} " +
                            $"plane={planned.PlaneMismatch * 180.0 / Math.PI:F2}deg");
                    }
                }
                else if (demoStage == 1 && coast)
                {
                    // 只滑行，不做捕获：保持在崩溃发生的那个状态区间里
                }
                else if (demoStage == 1 && vessel.Body.Id == "tunar")
                {
                    // 进 SOI 的那一刻，相对 Tunar 的双曲线近点就是"真正到达近点"。
                    // 和计划值一比，就知道转移精度到底修好了没有。
                    Log.Info(
                        $"[demo] entered Tunar SOI  periapsis={vessel.Orbit.PeriapsisRadius / 1000.0:F0}km" +
                        (ui.Plan is { } planned
                            ? $" planned={planned.TargetPeriapsis / 1000.0:F0}km " +
                              $"Δ={(vessel.Orbit.PeriapsisRadius - planned.TargetPeriapsis) / 1000.0:+0;-0}km"
                            : string.Empty));

                    if (ManeuverPlanner.CircularizeAtPeriapsis(vessel.Orbit, simTime) is { } capture)
                    {
                        vessel.SetManeuverNode(capture);
                        demoStage = 2;
                        warpIndex = 5;
                        timeScale = warpRates[warpIndex];
                        Log.Info($"[demo] capture node dv={capture.Prograde:F0} at t={capture.Time:F0}");
                    }
                }
                else if (demoStage == 2 && vessel.BurnPhase == BurnPhase.Finished)
                {
                    demoStage = 3;
                    paused = true;

                    // 捕获完成后把镜头交给新天体，否则画面还停在 Tulth 那一帧，看不出发生了什么。
                    // 同时切到飞行视图：这时飞船已经远离 Tulth、Tunar 就在面前，
                    // 正好用来检查"离得远时星球渲染对不对"。
                    flightView = true;
                    focus = vessel.Body;

                    // 7900 km 高度上 Tunar 在正下方 77° 之外，水平视角根本看不到它。
                    // 这里把俯仰拉大，顺便验证"离星球远时渲染是否正确"。
                    flightPitch = 1.15;
                    flightYaw = 0.0;
                    distance = Math.Max(
                        SuggestedViewDistance(vessel.Body, system),
                        vessel.Orbit.ApoapsisRadius * 3.0);

                    Log.Info(
                        $"[demo] CAPTURED body={vessel.Body.Id} " +
                        $"a={vessel.Orbit.Elements.SemiMajorAxis / 1000.0:F1}km " +
                        $"e={vessel.Orbit.Elements.Eccentricity:F4} " +
                        $"pe={vessel.Orbit.PeriapsisRadius / 1000.0:F0}km " +
                        $"ap={vessel.Orbit.ApoapsisRadius / 1000.0:F0}km " +
                        $"prop={vessel.PropellantMass:F1}kg");
                }
            }

            // ── 相机与顶点 ──
            // 地图视图绕焦点天体转，up 用世界 +Y。
            // 真实视图绕飞船转，up 用地表径向——这样"下"就是地面，地平线才是水平的。
            Double3 focusPosition = focus.AbsolutePositionAt(simTime);
            Double3 vesselWorld = vessel.WorldPositionAt(simTime);

            // 飞船当前所在天体：飞船的"下"方向、SOI、轨道都跟它走。
            Double3 planetCenterNow = vessel.Body.AbsolutePositionAt(simTime);
            Double3 radialNow = (vesselWorld - planetCenterNow).Normalized;

            // 地形跟随飞船所在天体：切换 SOI 之后，渲染、LOD 历史、patch 缓存、
            // 碰撞高度场必须**一起**换。少换任何一样，都会出现"看着在新星球上、
            // 物理还按旧星球算"的错位（这类错位在低轨几乎看不出来，一落地就穿模）。
            if (!ReferenceEquals(terrainBody, vessel.Body) && terrainSurfaces.ContainsKey(vessel.Body.Id))
            {
                terrainBody = vessel.Body;
                terrainSurface = terrainSurfaces[terrainBody.Id];
                terrainLodState = LodStateFor(terrainBody.Id);
                terrainPatchCache = CacheFor(terrainBody.Id);

                vessel.AttachSurface(terrainSurface);

                // Bepu 求解器绑着上一颗星的地形网格，换星必须重建，否则脚下是旧地面。
                if (bepuWorld is not null)
                {
                    bepuWorld.Dispose();
                    bepuWorld = null;
                    vessel.ContactSolver = null;
                }

                Log.Info($"[terrain] 地形天体切换为 {terrainBody.Id}（渲染 / LOD / 缓存 / 碰撞同步）");
            }

            Double3 terrainCenterNow = terrainBody.AbsolutePositionAt(simTime);
            Double3 velocityNow = vessel.Orbit.StateAt(simTime).Velocity.Normalized;

            bool inspectMode = inspectBodyId is not null;
            double inspectDistance = 0.0;
            CelestialBody? inspectBody = null;

            Camera camera;

            if (flightView)
            {
                // 自由环绕：yaw 的零点固定在"北"（世界 +Z 投影到水平面），视点稳定。
                // 追尾：yaw 的零点跟着速度反方向走，飞船始终在画面里朝前飞。
                Double3 reference = chaseCamera
                    ? -velocityNow
                    : Double3.UnitZ - radialNow * Double3.Dot(Double3.UnitZ, radialNow);

                camera = Camera.FromOrbitAround(
                    vesselWorld, radialNow, reference, flightYaw, flightPitch, flightDistance, fovY);
            }
            else
            {
                camera = Camera.FromOrbit(focusPosition, yaw, pitch, distance, fovY);
            }

            if (inspectBodyId is not null)
            {
                inspectBody = system.Require(inspectBodyId);
                Double3 inspectedPosition = inspectBody.AbsolutePositionAt(simTime);

                // --distance <米>：目检"镜头拉近星球是否被截断"用，默认 10 倍半径。
                inspectDistance = inspectBody.Radius * 10.0;

                string[] inspectArgs = Environment.GetCommandLineArgs();
                int distanceIndex = Array.IndexOf(inspectArgs, "--distance");

                if (distanceIndex >= 0 && distanceIndex + 1 < inspectArgs.Length &&
                    double.TryParse(inspectArgs[distanceIndex + 1], CultureInfo.InvariantCulture, out double parsedDistance))
                {
                    inspectDistance = parsedDistance;
                }

                camera = Camera.FromOrbit(
                    inspectedPosition, 0.6, 0.35, inspectDistance, fovY);
            }

            // ── 近远平面：飞行视图与地图视图**各算各的** ──
            //
            // 不能共用一套公式。上一版把两边统一成"按视距 + 场景尺度"，
            // 结果飞行视图也套了地图公式：飞行视图 sceneFar 是行星半径（~3e6 m），
            // near 被抬到 3e6×1e-5 = 30 m，而飞船只有 10 m 级、离相机几十米，
            // 整艘船和近处地形都被近平面切掉，画面只剩一块被切过的地形。
            // 两套视图的尺度差几个数量级，必须分开。
            float near;
            float far;

            if (flightView && !inspectMode)
            {
                // 飞行视图：以**飞船**为尺度。
                // near 随飞船距离缩放，拉远后飞船才不会被 z-fighting 撕碎；
                // far 要覆盖当前天体与地形（星球远侧也在同一投影里）。
                double vesselDistance = camera.Eye.DistanceTo(vesselWorld);
                double planetFar = Math.Max(
                    (planetCenterNow - camera.Eye).Length + vessel.Body.Radius,
                    (terrainCenterNow - camera.Eye).Length + terrainSurface.MeanRadius);

                near = (float)Math.Max(0.05, vesselDistance * 0.01);
                far = (float)Math.Max(vesselDistance * 100.0, planetFar * 1.5);
            }
            else
            {
                // 地图视图（含 inspect）：以**焦点天体 / 视距**为尺度。
                // near 按视距取千分之一，且不超过最近天体表面距离的十分之一——
                // 这样镜头贴到星球表面也不会被近平面切。
                // far 只包住焦点天体与当前地形，**不算远处的恒星**：
                // Tolar 在 7e10 m 外，算进去深度精度只剩几万公里，星球会从画面里消失。
                double mapDistance = inspectMode ? inspectDistance : distance;

                double sceneFar = Math.Max(
                    (focusPosition - camera.Eye).Length + focus.Radius,
                    (terrainCenterNow - camera.Eye).Length + terrainSurface.MeanRadius);

                sceneFar = Math.Max(sceneFar, (vesselWorld - camera.Eye).Length + 1_000.0);

                if (inspectBody is not null)
                {
                    sceneFar = Math.Max(
                        sceneFar,
                        (inspectBody.AbsolutePositionAt(simTime) - camera.Eye).Length + inspectBody.Radius);
                }

                double nearestObject = double.MaxValue;

                foreach (CelestialBody body in system.All)
                {
                    double surfaceDistance = (body.AbsolutePositionAt(simTime) - camera.Eye).Length - body.Radius;
                    if (surfaceDistance > 0.0) nearestObject = Math.Min(nearestObject, surfaceDistance);
                }

                if (nearestObject == double.MaxValue) nearestObject = mapDistance;

                near = (float)Math.Max(0.01, Math.Min(mapDistance * 1e-3, nearestObject * 0.1));
                far = (float)(sceneFar * 1.05);
            }

            double viewDistance = flightView ? flightDistance : distance;
            int count = 0;
            int skyVertexCount = 0;
            Log.Stage("build lines");

            void EmitSegment(Double3 a, Double3 b, float3 color)
            {
                if (count + 1 >= MaxVertices) return;

                if (!ClipSegment(a, b, camera, aspect, near, far, out var pa, out var pb,
                        out float da, out float db))
                    return;

                // NaN 会一路传进顶点缓冲和 ImGui 的 draw list，轻则画不出来，
                // 重则在 ImGui 内部做分段计算时越界崩溃。宁可少画一条线。
                if (!float.IsFinite(pa.X) || !float.IsFinite(pa.Y) || !float.IsFinite(da) ||
                    !float.IsFinite(pb.X) || !float.IsFinite(pb.Y) || !float.IsFinite(db))
                    return;

                scratch[count++] = new Vertex(pa, color, da);
                scratch[count++] = new Vertex(pb, color, db);
            }

            void EmitNdc(float x, float y, float3 color)
            {
                if (count >= MaxVertices) return;
                if (!float.IsFinite(x) || !float.IsFinite(y)) return;

                // 屏幕空间的标记没有"真实距离"，压到最前面：
                // 体积极小的天体和飞船标记不该被任意天体挡住。
                scratch[count++] = new Vertex(new float2(x, y), color, 0.0f);
            }

            void EmitScreenMarker(float2 center, float radiusPixels, float3 color, bool withCross)
            {
                float rx = 2.0f * radiusPixels / extent.Width;
                float ry = 2.0f * radiusPixels / extent.Height;

                const int segments = 14;
                for (int i = 0; i < segments; i++)
                {
                    float a1 = MathF.Tau * i / segments;
                    float a2 = MathF.Tau * (i + 1) / segments;
                    EmitNdc(center.X + MathF.Cos(a1) * rx, center.Y + MathF.Sin(a1) * ry, color);
                    EmitNdc(center.X + MathF.Cos(a2) * rx, center.Y + MathF.Sin(a2) * ry, color);
                }

                if (!withCross) return;

                float cx = rx * 1.8f;
                float cy = ry * 1.8f;
                EmitNdc(center.X - cx, center.Y, color);
                EmitNdc(center.X + cx, center.Y, color);
                EmitNdc(center.X, center.Y - cy, color);
                EmitNdc(center.X, center.Y + cy, color);
            }

            double skyDistance = viewDistance * 200.0;
            foreach (var (starA, starB) in stars)
                EmitSegment(camera.Eye + starA * skyDistance, camera.Eye + starB * skyDistance, new float3(0.42f, 0.45f, 0.55f));

            // 星空到这里的顶点单独走 skyPipeline（画在实体之前、不测深度）。
            skyVertexCount = count;

            // 真实视图里天体与轨道交给实体网格和专门的绘制，这里只保留星空。
            if (!flightView)
            {
                foreach (CelestialBody body in system.All)
                {
                Double3 center = body.AbsolutePositionAt(simTime);
                bool isFocus = ReferenceEquals(body, focus);

                float3 color = body.IsRoot
                    ? new float3(1.00f, 0.82f, 0.35f)
                    : isFocus
                        ? new float3(0.45f, 1.00f, 0.85f)
                        : new float3(0.58f, 0.62f, 0.70f);

                if (!Project(center, camera, aspect, out var centerNdc)) continue;

                double distanceToCamera = (center - camera.Eye).Length;
                double screenRadiusPixels = body.Radius / distanceToCamera * camera.Focal * (extent.Height * 0.5);

                // 只有"小到看不清"时才画标记；大天体交给实体贴图球（见 build meshes 段）。
                // 早先这里对任何可见天体都画线框球——地图上看到的是经纬网格，
                // 而不是地表。
                if (screenRadiusPixels < 5.0)
                    EmitScreenMarker(centerNdc, isFocus ? 9.0f : 5.0f, color, withCross: isFocus);
            }

            foreach (var (body, line, color, soiRadius) in orbitLines)
            {
                Double3 offset = body.Parent!.AbsolutePositionAt(simTime);
                Double3[] points = line.Points;

                // 淡出判据用"SOI 在画面里占多大"，而不是"相机距离 / 轨道半径"。
                //
                // 理由：玩家关心的不是轨道多大，而是"我是不是已经贴在这个天体上了"。
                // 当 SOI 撑满视野时，绕父天体的公转轨道本来就画不出有意义的东西，该退场；
                // 当 SOI 只占画面一小块时，公转轨道必须完整可见。
                // 用轨道半径做判据会错得很明显：距离只有轨道半径 0.6 倍时就开始淡，
                // 而那时 SOI 可能才占画面 2%。
                double soiAngle = Math.Atan(soiRadius / Math.Max(distance, 1.0));
                double soiCoverage = soiAngle / (fovY * 0.5);   // 1.0 = SOI 恰好撑满半个视野
                double alpha = 1.0 - SmoothStep(1.0, 2.5, soiCoverage);

                if (alpha < 0.02) continue;

                float3 faded = FadeToBackground(color, alpha);

                for (int i = 0; i < points.Length - 1; i++)
                    EmitSegment(offset + points[i], offset + points[i + 1], faded);
            }

            // 飞船与它的计划轨道。
            // 轨道每帧重算：点火期间密切轨道一直在变，节点预览也会随编辑立刻更新。
            Double3 vesselParent = vessel.Body.AbsolutePositionAt(simTime);

            // 地面：Orbit 还停在落地前那条解析轨道上，画出来会穿过地表，不画。
            // 空中：优先画解析轨道；垂直起飞/下落时 e≈1、根数无定义（HasValidOrbit
            // 为 false），退化成弹道外推——否则"离地反而没线"，看着像坏了。
            //
            // 判据必须与落地判定一致（IsOnSurface **或** 求解器还挂着）：
            // 撞地弹起后 / Bepu 求解器接管期间 IsOnSurface 会变 false，
            // 只判 IsOnSurface 会让横躺在地面静止的船又露出一条解析轨道线
            // （那条线是落地前的轨道，会穿到地表下面）。
            bool vesselOnGround = vessel.IsOnGround;

            if (!vesselOnGround)
            {
                var vesselOrbitColor = new float3(0.85f, 1.00f, 1.00f);

                if (vessel.HasValidOrbit)
                {
                    var vesselLine = OrbitPolyline.FromOrbit(vessel.Orbit, segments: 320);

                    for (int i = 0; i < vesselLine.Points.Length - 1; i++)
                        EmitSegment(vesselParent + vesselLine.Points[i], vesselParent + vesselLine.Points[i + 1], vesselOrbitColor);
                }
                else
                {
                    Double3[] ballistic = vessel.PredictBallistic(seconds: 900.0, segments: 160);

                    for (int i = 0; i < ballistic.Length - 1; i++)
                        EmitSegment(vesselParent + ballistic[i], vesselParent + ballistic[i + 1],
                            new float3(0.95f, 0.80f, 0.45f));
                }
            }

            // 机动节点：预测轨道 + 节点标记 + Δv 箭头
            if (vessel.Node is { } node && !vessel.IsBurning)
            {
                var nodeColor = new float3(0.95f, 0.55f, 1.00f);

                // 零 Δv 的草稿节点不画预测轨道——它会和现有轨道完全重合，
                // 只会让那条线看起来突然变粗，反而看不出"这里有个节点"。
                // 落地时也不画：预测轨道基于落地前的解析轨道，同样会穿地表。
                if (node.DeltaV > 1e-9 && !vesselOnGround)
                {
                    try
                    {
                        Orbit predicted = node.PredictResult(vessel.Orbit);
                        var predictedLine = OrbitPolyline.FromOrbit(predicted, segments: 320);

                        for (int i = 0; i < predictedLine.Points.Length - 1; i++)
                            EmitSegment(
                                vesselParent + predictedLine.Points[i],
                                vesselParent + predictedLine.Points[i + 1],
                                nodeColor);
                    }
                    catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                    {
                        // 极端节点（把速度减到接近零、或恰好变成近抛物线）造不出轨道，
                        // 画不出预览就跳过，不能因此让整个程序崩掉
                    }
                }

                Double3 nodeLocal = vessel.Orbit.StateAt(node.Time).Position;
                Double3 nodeWorld = vesselParent + nodeLocal;

                if (Project(nodeWorld, camera, aspect, out var nodeNdc))
                    EmitScreenMarker(nodeNdc, node.DeltaV > 1e-9 ? 7.0f : 5.0f, nodeColor, withCross: true);

                // Δv 箭头：方向真实，长度按轨道尺度缩放，否则 3000 m/s 会画到屏幕外
                Double3 deltaV = node.DeltaVVector(vessel.Orbit);
                if (deltaV.Length > 1e-6)
                {
                    double scale = nodeLocal.Length * 0.12 / Math.Max(deltaV.Length, 1.0);
                    EmitSegment(nodeWorld, nodeWorld + deltaV * scale, nodeColor);
                }
            }

            if (Project(vesselWorld, camera, aspect, out var vesselNdc))
            {
                // 点火中把标记画大一点、换成橙色，一眼能看出"在烧"
                bool burning = vessel.IsBurning;
                EmitScreenMarker(
                    vesselNdc,
                    burning ? 9.0f : 6.0f,
                    burning ? new float3(1.0f, 0.65f, 0.25f) : new float3(1.0f, 1.0f, 1.0f),
                    withCross: true);
            }
            }

            // ── 真实视图的实体网格 ──
            Log.Stage("build meshes");
            int drawCount = 0;
            int planetDrawCount = 0;

            // 天体（球体）的 draw 数量。它之后、planetDrawCount 之前那一段是地形 patch，
            // 两者在不同顶点缓冲里，绘制时要按这个分界切换。
            int bodyDrawCount = 0;
            var draws = new MeshDraw[system.All.Count + partSpans.Length + MaxTerrainPatches];
            var bodyOrder = new CelestialBody[system.All.Count];
            var bodyDistances = new double[system.All.Count];
            float4x4 viewProjection = default;

            // 飞船当前的轴：点火时是推力方向，滑行时是速度方向。
            // 让"船头"始终朝着它在去的地方——这是太空里唯一说得通的朝向。
            // 船体朝向：姿态物理开启时用真实姿态（船头 = 体 +Y，滚转参考 = 体 +Z）；
            // 关闭时退回"朝推力方向/速度方向"的旧行为。
            bool useAttitude = vessel.AttitudePhysicsEnabled;

            Double3 shipAxis = useAttitude
                ? vessel.Attitude.ThrustAxisWorld
                : vessel.ActiveThrustDirection;

            if (shipAxis.LengthSquared < 0.5)
                shipAxis = vessel.Orbit.StateAt(simTime).Velocity.Normalized;

            Double3 shipRollAxis = useAttitude
                ? vessel.Attitude.ToWorld(Double3.UnitZ)
                : radialNow;

            // ── 投影：两种视图共用 ──
            // near/far 与轨道线共用同一对平面（见上面 EmitSegment 之前的计算），
            // 否则线的深度和实体的深度不在同一个空间，遮挡判定会全错。
            var view = float4x4.CreateLookAt(
                new float3(0f, 0f, 0f),
                new float3(
                    (float)camera.Forward.X,
                    (float)camera.Forward.Y,
                    (float)camera.Forward.Z),
                new float3(
                    (float)camera.Up.X,
                    (float)camera.Up.Y,
                    (float)camera.Up.Z));

            viewProjection = view * PerspectiveVulkan((float)fovY, aspect, near, far);

            // ── 天体球：两种视图都画 ──
            // 地图视图过去用 sphereSegments 画线框球，只标位置与大小；
            // 现在统一成实体贴图球，地图上才能看到大陆、月海、米粒组织。
            //
            // 全部天体都画（不只是当前这个）——从 Tulth 轨道上能看到 Tunar 升起，
            // 那是飞行视图最有说服力的画面。
            // 球体本身不剔除、靠深度与"从远到近"排序遮挡，所以先排序。
            int bodyCount = 0;
            foreach (CelestialBody body in system.All)
            {
                bodyOrder[bodyCount] = body;
                bodyDistances[bodyCount] = (body.AbsolutePositionAt(simTime) - camera.Eye).LengthSquared;
                bodyCount++;
            }

            for (int i = 0; i < bodyCount - 1; i++)
            {
                for (int j = i + 1; j < bodyCount; j++)
                {
                    if (bodyDistances[j] <= bodyDistances[i]) continue;

                    (bodyOrder[i], bodyOrder[j]) = (bodyOrder[j], bodyOrder[i]);
                    (bodyDistances[i], bodyDistances[j]) = (bodyDistances[j], bodyDistances[i]);
                }
            }

            for (int i = 0; i < bodyCount; i++)
            {
                CelestialBody body = bodyOrder[i];
                if (!bodySpans.TryGetValue(body.Id, out var span)) continue;

                // 只有飞行视图才跳过当前地形天体：地形壳由六个立方球面完整覆盖，
                // 底球会在它边缘多露出一圈（球越小，地平线越远）。
                // 地图视图不画地形壳，必须保留底球，否则"看自己的星球"是一片空白。
                if (flightView && ReferenceEquals(body, terrainBody)) continue;

                draws[drawCount++] = new MeshDraw(
                    span,
                    body.AbsolutePositionAt(simTime),
                    Float3.UnitY,
                    Float3.UnitZ);
            }

            // 天体球体的 draw 到此为止。
            bodyDrawCount = drawCount;

            if (flightView)
            {
                var shipUp = new Float3((float)shipAxis.X, (float)shipAxis.Y, (float)shipAxis.Z);
                var shipRoll = new Float3((float)shipRollAxis.X, (float)shipRollAxis.Y, (float)shipRollAxis.Z);

                // ── 地形 patch ──
                //
                // 顺序必须是：星球球体（填充底）→ 地形（盖在上面）→ 飞船。
                // 球体走无深度管线，遮挡完全靠绘制顺序；地形后画才能压住球体。
                // 地形内部也要"远→近"排，否则山脊会盖住它前面的山谷。
                int terrainPatchCount = 0;
                {
                    Double3 observerRelative = camera.Eye - terrainCenterNow;
                    terrainSelectWatch.Restart();
                    terrainLodState.Select(terrainSurface, observerRelative, terrainLodSettings, terrainLeaves);
                    terrainSelectWatch.Stop();
                    terrainSelectTotalMs += terrainSelectWatch.Elapsed.TotalMilliseconds;

                    double inverseRadius = 1.0 / terrainSurface.MeanRadius;
                    int terrainCursor = 0;
                    int terrainDroppedPatches = 0;

                    terrainPatchCache.BeginFrame();
                    terrainPrepareWatch.Restart();

                    foreach (TerrainQuad leaf in terrainLeaves)
                    {
                        // 预算不够时整帧只记一次"少画多少块"，由循环后按 120 帧限流提示。
                        // 在循环里逐帧 Warn 会在贴地时每秒刷几十条，把真正有用的日志淹掉。
                        if (terrainPatchCount >= MaxTerrainPatches ||
                            terrainCursor + terrainPatchIndices.Length > MaxTerrainVertices)
                        {
                            terrainDroppedPatches = terrainLeaves.Count - terrainPatchCount;
                            break;
                        }

                        // 命中就直接用缓存里的顶点；未命中才真正采样地形并重建。
                        // 失效条件由 cache 自己判定（方块换了，或四条边的粗邻居深度变了）。
                        if (!terrainCacheEnabled ||
                            !terrainPatchCache.TryCopy(terrainSurface, leaf, terrainLeaves, terrainScratch))
                        {
                            TerrainPatchMesh.WriteVertices(
                                terrainSurface,
                                leaf,
                                terrainLodSettings.PatchResolution,
                                terrainLodSettings.SkirtFraction,
                                terrainScratch,
                                terrainLeaves);

                            if (terrainCacheEnabled)
                                terrainPatchCache.Store(terrainSurface, leaf, terrainLeaves, terrainScratch);
                        }

                        int first = terrainCursor;

                        foreach (int index in terrainPatchIndices)
                        {
                            MeshVertex vertex = terrainScratch[index];

                            // 位置存成"半径比"（≈1.0），真正的半径由 model 矩阵的 scale 乘回来。
                            // 直接存米的话，6.4e6 量级的 float 只有 0.5 m 分辨率：
                            // 相邻顶点会抖动、patch 之间会裂开。这与星球用单位球 + scale 是同一个道理。
                            terrainVertices[terrainCursor++] = new MeshVertexGpu(
                                new float3(
                                    (float)(vertex.Position.X * inverseRadius),
                                    (float)(vertex.Position.Y * inverseRadius),
                                    (float)(vertex.Position.Z * inverseRadius)),
                                new float3(vertex.Normal.X, vertex.Normal.Y, vertex.Normal.Z),
                                new float3(vertex.Color.X, vertex.Color.Y, vertex.Color.Z));
                        }

                        Double3 centerDirection = leaf.CenterDirection;
                        Double3 centerWorld = terrainCenterNow + centerDirection * terrainSurface.RadiusAt(centerDirection);

                        terrainPatchDistances[terrainPatchCount] = (centerWorld - camera.Eye).LengthSquared;
                        terrainPatchFirsts[terrainPatchCount] = first;
                        terrainPatchCount++;
                    }

                    terrainPatchCache.Trim();
                    terrainPrepareWatch.Stop();

                    if (terrainDroppedPatches > 0 && Log.Frame % 120 == 0)
                        Log.Warn($"[terrain] 预算不足：{terrainLeaves.Count} 块里少画 {terrainDroppedPatches} 块" +
                                 $"（上限 patches={MaxTerrainPatches} indices={MaxTerrainVertices}）");
                    terrainPrepareTotalMs += terrainPrepareWatch.Elapsed.TotalMilliseconds;
                    terrainPrepareFrames++;

                    // ── 一次性诊断：按下方的 uv / 高度 / 颜色 ──
                    // 画面上"地表是纯色"时，这三个数能立刻分清是采样错了
                    // （uv 落在雪区）、高度映射错了（elev 为 0）、还是颜色贴图没加载。
                    if (Log.Frame == 1)
                    {
                        Double3 down = (camera.Eye - terrainCenterNow).Normalized;
                        TerrainSurface.ToUv(down, out float downU, out float downV);

                        Float3 downColor = terrainSurface.ColorAt(down);
                        double downElevation = terrainSurface.ElevationFromHeight(terrainSurface.RawHeightAt(down));

                        Log.Info($"[terrain] down uv=({downU:F3},{downV:F3}) raw={terrainSurface.RawHeightAt(down):F3} " +
                                 $"elev={downElevation:N0}m color=({downColor.X:F3},{downColor.Y:F3},{downColor.Z:F3}) " +
                                 $"hasColorMap={terrainSurface.ColorMap is not null}");
                    }

                    // LOD 体检：patch 数与写入顶点数是"有没有真的细分"的唯一硬证据。
                    // 只看画面会被骗——平坦的球面在低 LOD 和高 LOD 下几乎一样。
                    // 每 120 帧一条：贴地时帧时间长，20 帧一条会变成每秒数条噪声。
                    // 开头 60 帧仍按 20 帧间隔打——截图模式（第 20/40 帧）要能看到。
                    if (Log.Frame <= 60 ? Log.Frame % 20 == 0 : Log.Frame % 120 == 0)
                    {
                        int deepest = 0;
                        foreach (TerrainQuad leaf in terrainLeaves)
                            if (leaf.Depth > deepest) deepest = leaf.Depth;

                        int total = terrainPatchCache.Hits + terrainPatchCache.Misses;
                        double hitRate = total > 0 ? 100.0 * terrainPatchCache.Hits / total : 0.0;
                        double prepareMs = terrainPrepareFrames > 0
                            ? terrainPrepareTotalMs / terrainPrepareFrames
                            : 0.0;
                        double selectMs = terrainPrepareFrames > 0
                            ? terrainSelectTotalMs / terrainPrepareFrames
                            : 0.0;

                        Log.Info($"[terrain] leaves={terrainLeaves.Count} patches={terrainPatchCount} " +
                                 $"verts={terrainCursor} deepest={deepest} " +
                                 $"alt={(observerRelative.Length - terrainSurface.MeanRadius) / 1000.0:F1}km " +
                                 $"cache={hitRate:F0}% ({terrainPatchCache.Hits}/{total}) " +
                                 $"prep={prepareMs:F1}ms select={selectMs:F1}ms entries={terrainPatchCache.Count}");

                        // 命中率与耗时按区间看：累计值跑久了会被历史稀释，看不出"现在省了多少"。
                        terrainPatchCache.ResetStats();
                        terrainPrepareTotalMs = 0.0;
                        terrainSelectTotalMs = 0.0;
                        terrainPrepareFrames = 0;
                    }
                }

                // 按距离降序（远→近）。用插入排序而不是 Array.Sort：
                // 几百个元素，稳定比快更重要——相邻 patch 的距离常常几乎相等，
                // 不稳定的排序会让它们在帧间互换顺序，在无深度绘制下表现为"山脊边缘闪烁"。
                for (int i = 0; i < terrainPatchCount; i++) terrainPatchOrder[i] = i;

                for (int i = 1; i < terrainPatchCount; i++)
                {
                    int current = terrainPatchOrder[i];
                    int j = i - 1;

                    while (j >= 0 && terrainPatchDistances[terrainPatchOrder[j]] < terrainPatchDistances[current])
                    {
                        terrainPatchOrder[j + 1] = terrainPatchOrder[j];
                        j--;
                    }

                    terrainPatchOrder[j + 1] = current;
                }

                for (int i = 0; i < terrainPatchCount; i++)
                {
                    int patch = terrainPatchOrder[i];

                    draws[drawCount++] = new MeshDraw(
                        new GpuMesh(terrainPatchFirsts[patch], terrainPatchIndices.Length, (float)terrainSurface.MeanRadius),
                        terrainCenterNow,
                        Float3.UnitY,
                        Float3.UnitZ);
                }

                planetDrawCount = drawCount;

                // 飞船零件：装配体原点是船体最底部，把质心对齐到轨道位置——
                // 否则飞船会绕着屁股转，点火时看起来像在翻跟头。
                Double3 baseWorld = vesselWorld - shipAxis * assembly.CenterOfMassHeight;

                foreach (GpuMesh span in partSpans)
                    draws[drawCount++] = new MeshDraw(span, baseWorld, shipUp, shipRoll);
            }

            if (count > 0)
            {
                fixed (Vertex* src = scratch)
                {
                    Buffer.MemoryCopy(src, mappedVertices, vertexCapacityBytes, (long)count * Vertex.SizeInBytes);
                }
            }

            // ── ImGui 帧 ──
            Log.Stage("imgui panel");
            glfwBackend.NewFrame();
            ImGui.NewFrame();
            ImString.SharedStorage.Reset();

            DrawPanel(system, ref focus, vessel, ui, ref simTime, ref warpIndex, ref timeScale, paused, warpRates, flightView, chaseCamera);

            // 导航球只在飞行视图里出现——地图视图已经有轨道线提供方位信息了。
            // 它显示飞船自身的姿态，与相机无关，所以拖动视角不会让它转动。
            if (flightView)
            {
                Double3? nodeDirection = vessel.Node is { } activeNode && !vessel.IsBurning
                    ? activeNode.DeltaVVector(vessel.Orbit)
                    : vessel.IsBurning
                        ? vessel.ActiveThrustDirection
                        : null;

                Log.Stage("hud");
                DrawHud(vessel, simTime, ref altitudeAgl, ref speedFrame, extent);

                Log.Stage("navball");
                DrawNavBall(shipAxis, shipRollAxis, radialNow, velocityNow, nodeDirection, extent);
            }

            Log.Stage("imgui render");
            ImGui.Render();
            var drawData = ImGui.GetDrawData();

            // ── 提交 GPU ──
            Log.Stage("gpu wait fence");
            device.WaitForFence(frameFence, -1);
            device.ResetFences([frameFence]);

            Log.Stage("gpu acquire");
            device.AcquireNextImageKHR(swapchain, -1, imageAvailable, VkFence.NullHandle, out var imageIndex);

            commandBuffer.Reset();
            commandBuffer.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);

            var clearColor = BackgroundColor();
            var clearValue = new VkClearValue
            {
                Color = new VkClearColorValue
                {
                    Float32 = new float4(clearColor.X, clearColor.Y, clearColor.Z, 1.0f),
                },
            };

            // 深度清成 1.0（Vulkan 的"最远"）。两个清空值必须一起传，顺序与附件顺序一致。
            // 缓冲本身在循环外分配（见上面关于 stackalloc 泄漏的说明）。
            clearValues[0] = clearValue;
            clearValues[1] = new VkClearValue { DepthStencil = new VkClearDepthStencilValue { Depth = 1.0f, Stencil = 0 } };

            commandBuffer.BeginRenderPass(
                new VkRenderPassBeginInfo
                {
                    RenderPass = renderPass,
                    Framebuffer = framebuffers[imageIndex],
                    RenderArea = new VkRect2D(extent),
                    ClearValueCount = 2,
                    ClearValues = clearValues,
                },
                VkSubpassContents.Inline
            );

            Log.Stage("gpu sky");

            // 星空画在最底层：专用管线关掉深度测试，后面的实体自然覆盖它。
            // 不能跟轨道线共用带深度的管线——星空是"无限远"，和实体的深度
            // 没有可比性，混在一起会出现星星浮在地形/星球表面。
            if (skyVertexCount > 0)
            {
                commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, skyPipeline);
                commandBuffer.BindVertexBuffers(0, [vertexBuffer], [new ByteSize64(0)]);
                commandBuffer.Draw(skyVertexCount, 1, 0, 0);
            }

            Log.Stage("gpu meshes");

            // 画实体：天体球铺底、地形 patch、飞船。
            if (drawCount > 0)
            {
                // 缓冲分两段：天体与飞船用启动时写好的静态缓冲，
                // 地形片段用每帧重写的缓冲。切换成本可忽略（整帧只会切 3 次）。
                int boundBuffer = -1;

                // 指向太阳的单位向量。光方向用飞船所在的位置算一次即可——
                // 飞船与它周围的天体距离远小于到恒星的距离，误差可以忽略。
                Double3 toSun = (system.Root.AbsolutePositionAt(simTime) - vesselWorld).Normalized;
                var lightDir = new float3((float)toSun.X, (float)toSun.Y, (float)toSun.Z);

                // pushConstants / pushBytes 在循环外分配（见上面关于 stackalloc 泄漏的说明）。
                int boundPipeline = -1;

                for (int i = 0; i < drawCount; i++)
                {
                    bool terrainSegment = i >= bodyDrawCount && i < planetDrawCount;

                    if ((terrainSegment ? 1 : 0) != boundBuffer)
                    {
                        var activeBuffer = terrainSegment ? terrainBuffer : meshBuffer;
                        commandBuffer.BindVertexBuffers(0, [activeBuffer], [new ByteSize64(0)]);

                        boundBuffer = terrainSegment ? 1 : 0;
                    }

                    // 0 = 其他天体（干净片元），1 = 母星地形（细节噪声），2 = 飞船。
                    int wanted = i < bodyDrawCount ? 0 : i < planetDrawCount ? 1 : 2;

                    if (wanted != boundPipeline)
                    {
                        commandBuffer.BindPipeline(
                            VkPipelineBindPoint.Graphics,
                            wanted switch
                            {
                                0 => bodyPipeline,
                                1 => planetPipeline,
                                _ => meshPipeline,
                            });

                        // 地形管线带一个贴图描述符；其余管线没有描述符集。
                        if (wanted == 1)
                        {
                            commandBuffer.BindDescriptorSets(
                                VkPipelineBindPoint.Graphics,
                                terrainPipelineLayout,
                                0,
                                [detailSet],
                                Span<ByteSize32>.Empty);
                        }

                        boundPipeline = wanted;
                    }

                    MeshDraw draw = draws[i];

                    var translation = new float3(
                        (float)(draw.Origin.X - camera.Eye.X),
                        (float)(draw.Origin.Y - camera.Eye.Y),
                        (float)(draw.Origin.Z - camera.Eye.Z));

                    float4x4 model = ModelMatrix(
                        translation, draw.Mesh.Scale, draw.Up, draw.Forward, lightDir);

                    MemoryMarshal.Write(pushBytes, in viewProjection);
                    MemoryMarshal.Write(pushBytes[64..], in model);

                    // push constant 的范围与布局必须与当前管线绑定的一致：
                    // 地形管线用自己的布局（多一个描述符集），其余用 meshPipelineLayout。
                    commandBuffer.PushConstants(
                        wanted == 1 ? terrainPipelineLayout : meshPipelineLayout,
                        VkShaderStageFlags.VertexBit,
                        0,
                        pushBytes);

                    commandBuffer.Draw(draw.Mesh.VertexCount, 1, draw.Mesh.FirstVertex, 0);
                }
            }

            // ── 画线：轨道、标记（不含星空，星空已在实体之前画完）──
            //
            // 必须放在实体**之后**：线管线的深度**测试开、写入关**，
            // 靠实体已经写好的深度做遮挡判定——挡在星球**前面**的那段轨道仍可见，
            // 被星球挡住的段才消失。
            if (count > skyVertexCount)
            {
                Log.Stage("gpu lines");
                commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
                commandBuffer.BindVertexBuffers(0, [vertexBuffer], [new ByteSize64(0)]);
                commandBuffer.Draw(count - skyVertexCount, 1, skyVertexCount, 0);
            }

            vulkanBackend.RenderDrawData(drawData, commandBuffer);

            commandBuffer.EndRenderPass();

            // ── 帧内截图：把渲染结果拷到可映射的缓冲 ──
            //
            // 位置有两个硬约束：
            //   1. 必须在 EndRenderPass **之后**：拷贝命令不能出现在渲染通道里；
            //   2. 此时图像处于 PresentSrcKHR（渲染通道的 FinalLayout）。
            // 并且**不能**用 stackalloc —— 主循环里 stackalloc 每帧泄漏栈，
            // 所以数组一律在循环外预分配。
            bool captureThisFrame = !shotTaken && screenshotRequest is not null && Log.Frame >= shotFrame;

            if (captureThisFrame)
            {
                shotTaken = true;
                capturePending = true;

                EnsureCaptureBuffer(extent.Width, extent.Height);

                captureBarrier[0] = CaptureBarrier(VkImageLayout.PresentSrcKHR, VkImageLayout.TransferSrcOptimal);
                captureBarrier[0].Image = images[imageIndex];

                commandBuffer.PipelineBarrier(
                    VkPipelineStageFlags.ColorAttachmentOutputBit,
                    VkPipelineStageFlags.TransferBit,
                    VkDependencyFlags.None,
                    default,
                    default,
                    captureBarrier.AsSpan());

                commandBuffer.CopyImageToBuffer(
                    images[imageIndex],
                    VkImageLayout.TransferSrcOptimal,
                    captureBuffer,
                    captureRegion.AsSpan());

                captureBarrier[0] = CaptureBarrier(VkImageLayout.TransferSrcOptimal, VkImageLayout.PresentSrcKHR);
                captureBarrier[0].Image = images[imageIndex];

                commandBuffer.PipelineBarrier(
                    VkPipelineStageFlags.TransferBit,
                    VkPipelineStageFlags.ColorAttachmentOutputBit,
                    VkDependencyFlags.None,
                    default,
                    default,
                    captureBarrier.AsSpan());
            }

            commandBuffer.End();

            var signalSemaphore = renderFinished[imageIndex];
            queue.Submit(
                [imageAvailable],
                [VkPipelineStageFlags.ColorAttachmentOutputBit],
                [commandBuffer],
                [signalSemaphore],
                frameFence
            );

            Log.Stage("gpu present");
            queue.PresentKHR(
                new VkPresentInfoKHR
                {
                    WaitSemaphoreCount = 1,
                    WaitSemaphores = &signalSemaphore,
                    SwapchainCount = 1,
                    Swapchains = &swapchain,
                    ImageIndices = &imageIndex,
                }
            );

            // 截图：等 GPU 真的干完，再把映射内存读成 BMP。
            if (capturePending)
            {
                capturePending = false;
                device.WaitIdle();

                bool bgra = format is VkFormat.B8G8R8A8UNorm or VkFormat.B8G8R8A8SRGB;

                Directory.CreateDirectory(Path.GetDirectoryName(screenshotRequest!) ?? ".");

                WriteBmp((byte*)captureMapped, extent.Width, extent.Height, bgra, screenshotRequest!);
                Log.Info($"[shot] 已保存 {screenshotRequest}（{extent.Width}x{extent.Height}）");

                window.ShouldClose = true;
            }

            // 一帧完整走完，之前的失败是偶发的，清零。
            consecutiveErrors = 0;
        }
        catch (Exception exception)
        {
            // 单帧失败通常是一时的数值边界问题：某一步恰好落在近抛物线上、
            // 某条轨道恰好退化。下一帧位置变了多半就恢复正常。
            // 所以这里只记录、不退出——窗口直接消失的话玩家什么线索都拿不到。
            consecutiveErrors++;
            Log.Error($"[error] frame failed ({consecutiveErrors} in a row), last stage = {Log.LastStage}:");
            Log.Error(exception.ToString());

            if (consecutiveErrors >= 30)
            {
                Log.Error("[fatal] too many consecutive failures, giving up");
                break;
            }
        }
    }

    device.WaitIdle();

    allocator.DestroyBuffer(vertexBuffer, vertexAllocation);
    allocator.DestroyBuffer(meshBuffer, meshAllocation);
    allocator.DestroyBuffer(terrainBuffer, terrainAllocation);

    // 深度图像必须**在 VMA 分配器之前**释放：它是 allocator.CreateImage 建的，
    // 析构时会调 vmaDestroyImage。先销毁分配器再析构图像 = 访问违例。
    // 这个顺序错误原来一直存在（靠 using 的逆序也是先销毁分配器），
    // 表现是**每次关闭程序都在退出阶段崩一次**——"关闭卡一下"就是它。
    depthImage.Dispose();

    if (captureBufferReady)
        allocator.DestroyBuffer(captureBuffer, captureAllocation);

    // 求解器持有 VMA、BufferPool 与 Simulation，必须在销毁 allocator 之前释放。
    vessel.ContactSolver = null;
    bepuWorld?.Dispose();

    device.DestroyPipeline(meshPipeline, null);
    device.DestroyPipelineLayout(meshPipelineLayout, null);
    device.DestroyImageView(depthView, null);
    device.DestroyVmaAllocator(allocator);
    device.DestroyFence(frameFence, null);
    device.DestroySemaphore(imageAvailable, null);
    foreach (var semaphore in renderFinished)
        device.DestroySemaphore(semaphore, null);
    device.DestroyCommandPool(commandPool, null);
    device.DestroyPipeline(pipeline, null);
    device.DestroyPipelineLayout(pipelineLayout, null);
    foreach (var framebuffer in framebuffers)
        device.DestroyFramebuffer(framebuffer, null);
    device.DestroyRenderPass(renderPass, null);
    foreach (var imageView in imageViews)
        device.DestroyImageView(imageView, null);
    device.DestroySwapchainKHR(swapchain, null);
    instance.DestroySurfaceKHR(surface, null);
}

/// <summary>
/// 左上角面板：时间控制 + 天体列表 + 焦点天体 + 飞船 + 机动节点 + 转移规划。
/// 文字用英文——ImGui 默认字体只有 ASCII 字形，中文会渲染成方块。
/// </summary>
static void DrawPanel(
    StarSystem system,
    ref CelestialBody focus,
    Vessel vessel,
    ViewerState ui,
    ref double simTime,
    ref int warpIndex,
    ref double timeScale,
    bool paused,
    double[] warpRates,
    bool flightView,
    bool chaseCamera)
{
    // 面板上的每个按钮都可能踩到数值边界（轨道恰好退化、拱点时刻算出来是 NaN）。
    // 异常从 ImGui 回调里直接冒泡会杀死整个循环，所以统一兜一层，
    // 把错误显示在状态行而不是让窗口消失。
    //
    // 注意 lambda 里不能碰 ref 参数（simTime / warpIndex / timeScale），
    // 所以只读的场合用 currentTime 这个副本，要写的地方用显式 try/catch。
    double currentTime = simTime;

    void Guarded(string action, Action body)
    {
        try
        {
            body();
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or InvalidOperationException)
        {
            ui.Say($"{action}: {exception.Message}", currentTime);
        }
    }

    if (Program.TracePanel)
        Log.Info($"[panel] enter stack={Program.RemainingStackBytes()}");

    ImGui.SetNextWindowPos(new float2(12, 12), ImGuiCond.FirstUseEver);
    ImGui.SetNextWindowSize(new float2(404, 870), ImGuiCond.FirstUseEver);

    if (ImGui.Begin("TSP"u8))
    {
        ImGui.Text($"T+ {Num(simTime / SecondsPerDay, "F3"),10} d");
        ImGui.Text($"warp  {FormatWarp(timeScale)}x  [{warpIndex + 1}/{warpRates.Length}]{(paused ? "  PAUSED" : "")}");
        ImGui.Text($"view  {(flightView ? "Flight" : "Map")}    (M to toggle)");

        if (flightView)
            ImGui.Text($"cam   {(chaseCamera ? "Chase" : "Free orbit")}  (C to toggle)");

        ImGui.Separator();

        ImGui.Text("Bodies"u8);
        foreach (CelestialBody body in system.All)
        {
            bool selected = ReferenceEquals(body, focus);
            if (ImGui.Selectable($"{body.DisplayName}##{body.Id}", selected))
                focus = body;
        }

        ImGui.Separator();

        ImGui.Text($"Radius    {Num(focus.Radius / 1000.0, "N0"),12} km");
        ImGui.Text($"mu        {Num(focus.GravitationalParameter, "G5"),12}");

        if (!focus.IsRoot)
            ImGui.Text($"SOI       {Num(focus.SphereOfInfluence / 1000.0, "N0"),12} km");

        if (focus.OrbitAroundParent is { } orbit)
        {
            OrbitalElements elements = orbit.Elements;
            ImGui.Separator();
            ImGui.Text($"a         {Num(elements.SemiMajorAxis / 1000.0, "N0"),12} km");
            ImGui.Text($"e         {Num(elements.Eccentricity, "F5"),12}");
            ImGui.Text($"i         {Num(elements.Inclination * 180.0 / Math.PI, "F2"),12} deg");
            ImGui.Text($"period    {Num(orbit.Period / SecondsPerDay, "F3"),12} d");
            ImGui.Text($"periapsis {Num(elements.PeriapsisRadius / 1000.0, "N0"),12} km");
            ImGui.Text($"apoapsis  {Num(elements.ApoapsisRadius / 1000.0, "N0"),12} km");
        }

        // ── 飞船 ──
        ImGui.Separator();
        ImGui.Text($"Vessel  {vessel.DisplayName}");
        ImGui.Text($"  SOI       {vessel.Body.DisplayName}");
        ImGui.Text($"  mass      {Num(vessel.TotalMass, "N0"),12} kg");
        ImGui.Text($"  prop      {Num(vessel.PropellantMass, "N0"),12} kg");
        ImGui.Text($"  dv        {FormatDeltaV(vessel.DeltaVRemaining),12}");

        if (vessel.IsOnSurface)
        {
            ImGui.Text($"  landed    {vessel.SurfaceAltitude,10:F2} m");
            ImGui.Text($"  contacts  {vessel.SurfaceContactCount,10}");
        }
        else if (!vessel.HasValidOrbit)
        {
            ImGui.Text($"  suborbital  {vessel.SurfaceAltitude,10:F1} m");
        }
        else
        {
            ImGui.Text($"  a         {Num(vessel.Orbit.Elements.SemiMajorAxis / 1000.0, "N0"),12} km");
            ImGui.Text($"  e         {Num(vessel.Orbit.Elements.Eccentricity, "F5"),12}");
        }

        if (ImGui.Button("Place on ground"u8))
        {
            Guarded("place on ground", () =>
            {
                Double3 up = vessel.PositionAt(currentTime).Normalized;

                if (vessel.HasTerrainForCurrentBody && vessel.Surface is { } surface)
                    vessel.PlaceOnSurface(surface, up, currentTime);
                else
                    vessel.PlaceOnSurface(up, currentTime);
            });
        }

        ImGui.TextDisabled("G place on ground / land by impact");

        // ── 姿态 ──
        // 这几个数是"手感"的唯一客观依据：轮子饱和了就转不动，矢量偏到头就没了，
        // 对准误差决定点火会不会打偏。
        if (vessel.AttitudePhysicsEnabled)
        {
            double wheelCapacity = vessel.Assembly?.ReactionWheelMomentum ?? 0.0;
            double wheelUsed = wheelCapacity > 0.0
                ? vessel.ReactionWheels.Momentum.Length / wheelCapacity
                : 0.0;

            double error = vessel.BurnAlignmentError() * 180.0 / Math.PI;
            double gimbal = vessel.Gimbal.Deflection.Length * 180.0 / Math.PI;

            ImGui.Separator();
            ImGui.Text($"att  w {vessel.Attitude.AngularVelocity.Length,7:F3} rad/s");
            ImGui.Text($"wheel {wheelUsed * 100.0,6:F0}%   tq {vessel.LastAttitudeTorque,7:F0} N.m");
            ImGui.Text($"gim  {gimbal,6:F1} deg   aim {error,5:F1} deg");
            ImGui.Text($"sas  {vessel.Sas}   rcs {(vessel.Control.RcsEnabled ? "ON" : "OFF")}");

            // 油门的显示要把"真的在烧"和"只是把杆推上去了"分开：
            // 没有这个区分，玩家看到 100% 却不动，会以为是 bug（那确实是）。
            string engine = vessel.IsManualThrusting ? "MANUAL" : vessel.BurnPhase.ToString();
            ImGui.Text($"thr  {vessel.Control.Throttle * 100.0,6:F0}%   {engine}");
            ImGui.TextDisabled("Z full / X cut / Shift,Ctrl ramp");
        }

        if (!vessel.IsOnSurface && vessel.HasValidOrbit &&
            vessel.Orbit.ApoapsisRadius is double apo && double.IsFinite(apo))
            ImGui.Text($"  apoapsis  {Num(apo / 1000.0, "N0"),12} km");

        // 零件清单。这一批之后，飞船的重量与推力从这个列表里算出来，
        // 所以它不只是"好看"，是这艘船的物理来源。
        if (vessel.Assembly is { } parts && ImGui.CollapsingHeader("Parts"u8))
        {
            foreach (PartInstance instance in parts.Parts)
            {
                PartDefinition part = instance.Definition;
                ImGui.Text($"  {part.DisplayName}");
                ImGui.Text($"    {Num(part.DryMass, "N0"),8} kg   {Num(part.Diameter, "F1")} x {Num(part.Length, "F1")} m");
            }

            ImGui.Text($"  thrust    {Num(parts.Thrust / 1000.0, "F1"),10} kN");
            ImGui.Text($"  torque    {Num(parts.Torque, "N0"),10} Nm");
        }

        // ── 机动节点 / 点火 ──
        ImGui.Separator();
        ImGui.Text("Maneuver"u8);

        if (vessel.IsBurning)
        {
            ImGui.Text($"  burning   {Num(vessel.BurnRemainingDeltaV, "N0"),10} / {Num(vessel.BurnTotalDeltaV, "N0")} m/s");
            ImGui.ProgressBar((float)vessel.BurnProgress, new float2(-1.0f, 9.0f));
            ImGui.Text($"  elapsed   {Num(vessel.BurnElapsedTime, "F1"),10} s");
            ImGui.Text($"  accel     {Num(vessel.ThrustAcceleration, "F2"),10} m/s2");

            if (ImGui.Button("Abort burn"u8))
                vessel.AbortBurn();
        }
        else if (vessel.Node is { } node)
        {
            double untilNode = node.Time - simTime;
            double burnDuration = node.BurnDuration(vessel.TotalMass, vessel.Thrust, vessel.ExhaustVelocity);

            ImGui.Text($"  node in   {FormatDuration(untilNode),12}");
            ImGui.Text($"  dv        {Num(node.DeltaV, "N0"),10} m/s");

            // +0.0 把 -0.0 规范成 0.0：面内转移会算出负零，面板上显示 "-0" 很刺眼
            ImGui.Text($"  prograde  {Num(ZeroIfTiny(node.Prograde), "N0"),10}");
            ImGui.Text($"  normal    {Num(ZeroIfTiny(node.Normal), "N0"),10}");
            ImGui.Text($"  radial    {Num(ZeroIfTiny(node.Radial), "N0"),10}");
            ImGui.Text($"  burn      {Num(burnDuration, "F1"),10} s");

            if (ImGui.SmallButton("-100"u8)) Guarded("node", () => vessel.SetManeuverNode(node.Offset(-100.0, 0.0, 0.0)));
            ImGui.SameLine();
            if (ImGui.SmallButton("-10"u8)) Guarded("node", () => vessel.SetManeuverNode(node.Offset(-10.0, 0.0, 0.0)));
            ImGui.SameLine();
            if (ImGui.SmallButton("+10"u8)) Guarded("node", () => vessel.SetManeuverNode(node.Offset(10.0, 0.0, 0.0)));
            ImGui.SameLine();
            if (ImGui.SmallButton("+100"u8)) Guarded("node", () => vessel.SetManeuverNode(node.Offset(100.0, 0.0, 0.0)));

            if (ImGui.SmallButton("nrm-10"u8)) Guarded("node", () => vessel.SetManeuverNode(node.Offset(0.0, -10.0, 0.0)));
            ImGui.SameLine();
            if (ImGui.SmallButton("nrm+10"u8)) Guarded("node", () => vessel.SetManeuverNode(node.Offset(0.0, 10.0, 0.0)));
            ImGui.SameLine();
            if (ImGui.SmallButton("rad-10"u8)) Guarded("node", () => vessel.SetManeuverNode(node.Offset(0.0, 0.0, -10.0)));
            ImGui.SameLine();
            if (ImGui.SmallButton("rad+10"u8)) Guarded("node", () => vessel.SetManeuverNode(node.Offset(0.0, 0.0, 10.0)));

            // 节点时刻微调 + 吸附。
            // 没有这几个按钮，"手动建节点"等于只能建在近点或远点上；
            // 有了它就能把点火放在任意相位，这是 KSP 里最基本的一件事。
            if (ImGui.SmallButton("t-1m"u8)) Guarded("shift", () => vessel.SetManeuverNode(ShiftNode(node, -60.0)));
            ImGui.SameLine();
            if (ImGui.SmallButton("t+1m"u8)) Guarded("shift", () => vessel.SetManeuverNode(ShiftNode(node, 60.0)));
            ImGui.SameLine();
            if (ImGui.SmallButton("t+10m"u8)) Guarded("shift", () => vessel.SetManeuverNode(ShiftNode(node, 600.0)));
            ImGui.SameLine();
            if (ImGui.SmallButton("pe"u8)) Guarded("snap pe", () => vessel.SetManeuverNode(ShiftNode(node, vessel.Orbit.TimeToPeriapsis(currentTime))));
            ImGui.SameLine();
            if (ImGui.SmallButton("ap"u8)) Guarded("snap ap", () => vessel.SetManeuverNode(ShiftNode(node, vessel.Orbit.TimeToApoapsis(currentTime))));

            // 零 Δv 的草稿节点不能执行——点了也只会跳过时间，什么都不会发生
            bool hasDeltaV = node.DeltaV > 1e-9;
            if (!hasDeltaV) ImGui.BeginDisabled();

            if (ImGui.Button("Execute"u8))
            {
                // 这里要写 ref 参数，不能用 lambda，只能显式 try/catch。
                try
                {
                    // 直接跳到点火起点：点火会自动触发，warp 同时抬到 100x，
                    // 否则 182 秒的燃烧在 1x 下要看三分钟。
                    simTime = Math.Max(simTime, node.Time - burnDuration * 0.5);
                    warpIndex = Math.Max(warpIndex, 2);
                    timeScale = warpRates[warpIndex];
                    ui.Say("burn started", simTime);
                }
                catch (Exception exception) when (
                    exception is ArgumentException or NotSupportedException or InvalidOperationException)
                {
                    ui.Say($"execute: {exception.Message}", simTime);
                }
            }

            if (!hasDeltaV) ImGui.EndDisabled();

            ImGui.SameLine();
            if (ImGui.Button("Clear"u8))
                Guarded("clear", vessel.ClearManeuverNode);

            if (!hasDeltaV)
                ImGui.TextColored(new float4(0.85f, 0.75f, 0.35f, 1.0f), "  draft: use +/- to add dv"u8);
        }
        else
        {
            ImGui.Text("  (no node)"u8);

            if (ImGui.Button("Node @ periapsis"u8))
                Guarded("draft pe", () => ui.Say(
                    $"draft node at {FormatDuration(vessel.PlaceDraftNode(currentTime, atApoapsis: false).Time - currentTime)}",
                    currentTime));

            ImGui.SameLine();
            if (ImGui.Button("Node @ apoapsis"u8))
                Guarded("draft ap", () => ui.Say(
                    $"draft node at {FormatDuration(vessel.PlaceDraftNode(currentTime, atApoapsis: true).Time - currentTime)}",
                    currentTime));
        }

        // ── 转移规划 ──
        CelestialBody? target = null;
        foreach (CelestialBody child in system.ChildrenOf(vessel.Body))
        {
            target = child;
            break;
        }

        if (target is not null)
        {
            ImGui.Separator();
            ImGui.Text($"Transfer  {vessel.Body.DisplayName} -> {target.DisplayName}");

            if (ImGui.Button($"Plan to {target.DisplayName}"))
            {
                Guarded("plan", () =>
                {
                    // 一定要把发动机参数交进去：规划器不知道这一发要烧多久，
                    // 就只能按脉冲算，近抛物线转移上远点会差 6%（实测 -22,934 km）。
                    TransferPlan? plan = TransferPlanner.Plan(
                        vessel.Orbit, vessel.Body, target, currentTime,
                        targetPeriapsis: target.Radius + TransferPlanner.DefaultArrivalAltitude,
                        burn: vessel.BurnProfile);

                    if (plan is { } p)
                    {
                        ui.Plan = p;
                        ui.PlanTime = currentTime;
                        vessel.SetManeuverNode(p.ToManeuverNode(vessel.Orbit));
                        ui.Say($"node set, aim miss {p.MissDistance / 1000.0:F0} km", currentTime);
                    }
                    else
                    {
                        ui.Say("no transfer window", currentTime);
                    }
                });
            }

            if (ui.Plan is { } shown)
            {
                double age = simTime - ui.PlanTime;

                ImGui.Text($"  depart    {FormatDuration(shown.DepartureTime - simTime),12}");
                ImGui.Text($"  dv1       {Num(shown.DeltaV1, "N0"),10} m/s");
                ImGui.Text($"  dv2       {Num(shown.DeltaV2, "N0"),10} m/s");
                ImGui.Text($"  transit   {FormatDuration(shown.TransferTime),12}");
                ImGui.Text($"  periapsis {Num(shown.TargetPeriapsis / 1000.0, "N0"),10} km");
                ImGui.Text($"  aim miss  {Num(shown.MissDistance / 1000.0, "N0"),10} km");

                if (shown.NeedsPlaneChange)
                {
                    ImGui.TextColored(
                        new float4(1.00f, 0.65f, 0.25f, 1.0f),
                        $"  plane off {shown.PlaneMismatch * 180.0 / Math.PI,9:F2} deg");
                }
                else
                {
                    ImGui.Text($"  plane off {Num(shown.PlaneMismatch * 180.0 / Math.PI, "F2"),9} deg");
                }

                if (shown.IsIntercept)
                    ImGui.TextColored(new float4(0.55f, 1.00f, 0.55f, 1.0f), "  intercept OK"u8);
                else
                    ImGui.TextColored(new float4(1.00f, 0.45f, 0.45f, 1.0f), "  miss exceeds SOI"u8);

                if (age > 120.0)
                    ImGui.TextColored(new float4(0.85f, 0.75f, 0.35f, 1.0f), "  (stale, re-plan)"u8);
            }
        }

        // ── 近点圆化 ──
        if (!vessel.Body.IsRoot && vessel.Orbit.Elements.Eccentricity > 0.01 && !vessel.IsBurning)
        {
            if (ImGui.Button("Circularize @ periapsis"u8))
            {
                Guarded("circularize", () =>
                {
                    ManeuverNode? capture = ManeuverPlanner.CircularizeAtPeriapsis(vessel.Orbit, currentTime);

                    if (capture is { } c)
                    {
                        vessel.SetManeuverNode(c);
                        ui.Say($"capture dv {c.Prograde:F0} m/s", currentTime);
                    }
                    else
                    {
                        ui.Say("already circular", currentTime);
                    }
                });
            }
        }

        // ── 状态行 ──
        if (simTime - ui.StatusTime < 8.0 && ui.Status.Length > 0)
        {
            ImGui.Separator();
            ImGui.TextColored(new float4(0.70f, 0.85f, 1.00f, 1.0f), ui.Status);
        }

        ImGui.Separator();
        ImGui.Text(", .  warp    /  pause"u8);
        ImGui.Text("Tab  cycle   drag  orbit"u8);
    }

    ImGui.End();
}

/// <summary>把秒数格式化成 "4.82 d" / "3h 12m" / "45s"。</summary>
static string FormatDuration(double seconds)
{
    if (Program.TracePanel) Log.Info($"[dur] {seconds:R}");

    if (!double.IsFinite(seconds)) return "inf";
    if (seconds < 0.0) return "-" + FormatDuration(-seconds);

    if (seconds >= SecondsPerDay * 2.0) return $"{seconds / SecondsPerDay:F2} d";
    if (seconds >= 3_600.0) return $"{(int)(seconds / 3_600.0)}h {(int)(seconds % 3_600.0 / 60.0)}m";
    if (seconds >= 60.0) return $"{(int)(seconds / 60.0)}m {(int)(seconds % 60.0)}s";
    return $"{seconds:F0}s";
}

/// <summary>
/// 把 |v| &lt; 0.5 的分量归零。面内转移投影出来的法向分量是 1e-11 量级，
/// 直接按 N0 格式会显示成 "-0"，看着像出了错。
/// </summary>
static double ZeroIfTiny(double value) => Math.Abs(value) < 0.5 ? 0.0 : value;

/// <summary>
/// 把 double 格式化成字符串，再交给 ImGui。
///
/// 两条理由，都不是"性能"：
///
/// 1. **非有限值可控**。轨道退化时 a / e / 拱点会出现 NaN 或 Infinity，
///    直接插值进 ImGui 会显示成 "NaN"，而这里统一成 nan / +inf / -inf。
/// 2. **不依赖 BRUTAL 的插值格式化路径**。`ImString.AppendFormatted&lt;double&gt;`
///    会把格式串转成 String16 并分配在共享 arena 里，与被格式化的内容共用一块缓冲。
///    这条路径本身没错，但它让"格式化"这件事跨了两个子系统的状态。
///    自己先转成字符串，ImGui 那边就只剩一次纯字节追加。
///
/// ⚠️ 排查记录：最初的崩溃曾被误判成"格式串在 arena 里被复用成垃圾"。
/// 真正的根因是**主循环里的 stackalloc 每帧泄漏 160 字节栈**（见 Run 里
/// "每帧复用的栈缓冲"那段注释）——栈耗尽后任何需要栈的调用都会爆，
/// 数字格式化只是恰好排在最后。这个函数保留，但别把它的注释当成根因。
/// </summary>
static string Num(double value, string format)
{
    // 跟踪：崩溃发生在格式化内部，所以必须先落盘再格式化。
    // 顺带记下剩余栈空间——如果它在崩溃前一路走低，说明有别的东西在吃栈。
    if (Program.TracePanel)
        Log.Info($"[num] {value:R} '{format}' stack={Program.RemainingStackBytes()}");

    if (double.IsNaN(value)) return "nan";
    if (double.IsPositiveInfinity(value)) return "+inf";
    if (double.IsNegativeInfinity(value)) return "-inf";

    return value.ToString(format, CultureInfo.InvariantCulture);
}

/// <summary>平移节点时刻，Δv 三分量保持不变。</summary>
static ManeuverNode ShiftNode(in ManeuverNode node, double seconds) =>
    node.ShiftedTo(node.Time + seconds);

/// <summary>Δv 超过 10 km/s 时改用 km/s，否则面板会被六位数撑爆。</summary>
static string FormatDeltaV(double metersPerSecond)
{
    if (Program.TracePanel) Log.Info($"[dv] {metersPerSecond:R}");

    return metersPerSecond >= 10_000.0
        ? $"{metersPerSecond / 1000.0:N1} km/s"
        : $"{metersPerSecond:N0} m/s";
}

/// <summary>
/// 把一个方向投影到导航球的圆盘上。返回 false 表示这个方向在船头后方
/// （此时它被钉在圆周上，告诉你"它在那边，但看不到"）。
/// </summary>
static bool ProjectToNavBall(
    Double3 direction,
    Double3 right,
    Double3 up,
    Double3 forward,
    float radius,
    out float2 offset)
{
    double x = Double3.Dot(direction, right);
    double y = Double3.Dot(direction, up);
    double z = Double3.Dot(direction, forward);

    double planar = Math.Sqrt(x * x + y * y);

    if (planar < 1e-6)
    {
        // 方向正好沿着船头轴：正前方就是圆盘正中心，正后方钉到圆周底部。
        // （注意不能一律钉到底部——滑行时船头本来就等于 prograde，
        //   那样会把前进方向标记画到最下面去。）
        if (z >= 0.0)
        {
            offset = new float2(0f, 0f);
            return true;
        }

        offset = new float2(0f, radius);
        return false;
    }

    if (z >= 0.0)
    {
        offset = new float2((float)(x * radius), (float)(-y * radius));
        return true;
    }

    double scale = radius / planar;
    offset = new float2((float)(x * scale), (float)(-y * scale));
    return false;
}

// ─────────────────────────────────────────────────────────
// HUD：高度与速度
// ─────────────────────────────────────────────────────────

/// <summary>
/// 顶部中心的高度读数，以及导航球上方的速度读数。两者都可点击切换口径。
///
/// 为什么用 draw list 自绘而不是 ImGui 窗口：需要 40~50 px 的大字，
/// 而 ImGui 默认字体只有 13 px。用 <c>CalcTextSizeA</c> 按目标字号直接排版，
/// 既不用再加载一套大字体，也不会被窗口布局的自动换行挤歪。
/// </summary>
static void DrawHud(
    Vessel vessel,
    double simTime,
    ref bool altitudeAgl,
    ref int speedFrame,
    VkExtent2D extent)
{
    ImDrawListPtr list = ImGui.GetForegroundDrawList();
    ImFontPtr font = ImGui.GetFont();

    var valueColor = new ImColor8(240, 246, 255, 255);
    var modeColor = new ImColor8(130, 165, 210, 255);
    var hoverColor = new ImColor8(255, 210, 90, 255);

    Double3 position = vessel.PositionAt(simTime);
    Double3 velocity = vessel.VelocityAt(simTime);

    float centerX = extent.Width * 0.5f;
    const float modeFontSize = 15f;

    // ── 高度（顶部中心）──
    double altitude = altitudeAgl
        ? vessel.SurfaceAltitude
        : position.Length - vessel.Body.Radius;

    string altitudeText = FormatDistance(altitude);
    string altitudeMode = altitudeAgl ? "AGL" : "ASL";

    const float altitudeFontSize = 52f;
    const float altitudeY = 8f;

    float2 altitudeExtent = font.CalcTextSizeA(altitudeFontSize, float.MaxValue, 0f, altitudeText);
    float2 altitudeModeExtent = font.CalcTextSizeA(modeFontSize, float.MaxValue, 0f, altitudeMode);

    float altitudeX = centerX - altitudeExtent.X * 0.5f;
    var altitudeRectMin = new float2(altitudeX - 16f, altitudeY - 4f);
    var altitudeRectMax = new float2(
        altitudeX + altitudeExtent.X + 16f,
        altitudeY + altitudeExtent.Y + altitudeModeExtent.Y + 8f);

    bool altitudeHovered = IsMouseInside(altitudeRectMin, altitudeRectMax);

    list.AddText(font, altitudeFontSize, new float2(altitudeX, altitudeY),
        altitudeHovered ? hoverColor : valueColor, altitudeText);
    list.AddText(font, modeFontSize,
        new float2(centerX - altitudeModeExtent.X * 0.5f, altitudeY + altitudeExtent.Y + 2f),
        altitudeHovered ? hoverColor : modeColor, altitudeMode);

    if (altitudeHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        altitudeAgl = !altitudeAgl;

    // ── 速度（导航球正上方）──
    // 与 DrawNavBall 用同一组常量；改一处必须改另一处。
    const float navRadius = 84f;
    var navCenter = new float2(extent.Width - navRadius - 40f, extent.Height - navRadius - 40f);

    // 两种口径：
    //   SURFACE  = 相对地表（地形坐标系）。地形当前不自转，所以它就等于相对天体中心；
    //              等天体自转进物理后，这里会自然变成 v − ω×r，落地静止才是 0。
    //   INERTIAL = 世界惯性系，含 Tulth 绕 Tolar 的公转（约 30 km/s）。
    // 把 INERTIAL 而不是"Orbit"放进来：没有自转时 Orbit 与 SURFACE 完全相等，
    // 切换会看起来像没生效；这两个则是真实存在差异的两个参考系。
    double speed = speedFrame == 0
        ? velocity.Length
        : vessel.WorldVelocityAt(simTime).Length;

    string speedText = FormatSpeed(speed);
    string speedMode = speedFrame == 0 ? "SURFACE" : "INERTIAL";

    const float speedFontSize = 32f;
    float speedY = navCenter.Y - navRadius - 50f;

    float2 speedExtent = font.CalcTextSizeA(speedFontSize, float.MaxValue, 0f, speedText);
    float2 speedModeExtent = font.CalcTextSizeA(modeFontSize, float.MaxValue, 0f, speedMode);

    var speedRectMin = new float2(navCenter.X - speedExtent.X * 0.5f - 16f, speedY - 4f);
    var speedRectMax = new float2(
        navCenter.X + speedExtent.X * 0.5f + 16f,
        speedY + speedExtent.Y + speedModeExtent.Y + 6f);

    bool speedHovered = IsMouseInside(speedRectMin, speedRectMax);

    list.AddText(font, speedFontSize,
        new float2(navCenter.X - speedExtent.X * 0.5f, speedY),
        speedHovered ? hoverColor : valueColor, speedText);
    list.AddText(font, modeFontSize,
        new float2(navCenter.X - speedModeExtent.X * 0.5f, speedY + speedExtent.Y + 1f),
        speedHovered ? hoverColor : modeColor, speedMode);

    if (speedHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        speedFrame = 1 - speedFrame;
}

/// <summary>
/// 在向阳半球里找一个陆地落点：先看正午点，不是陆地就螺旋向外找。
///
/// 为什么不能直接放在正午点：那颗星球 58% 是海，正午点很可能在水下。
/// 飞船落到海底地形上会显得像穿模，而这不是渲染 bug。
/// </summary>
static Double3 FindSunlitLandingSpot(TerrainSurface surface, Double3 towardSun)
{
    Double3 direction = towardSun.Normalized;

    if (surface.RawHeightAt(direction) > surface.SeaLevel)
        return direction;

    // 在垂直于阳光方向的平面里建一组基，用来做螺旋偏移。
    Double3 basisA = Double3.Cross(direction, Double3.UnitY);

    if (basisA.LengthSquared < 1e-8)
        basisA = Double3.Cross(direction, Double3.UnitZ);

    basisA = basisA.Normalized;
    Double3 basisB = Double3.Cross(direction, basisA);

    for (double offset = 0.05; offset < 1.4; offset += 0.05)
    {
        for (int step = 0; step < 24; step++)
        {
            double angle = step * Math.PI / 12.0;

            Double3 candidate = (direction
                + basisA * (Math.Cos(angle) * offset)
                + basisB * (Math.Sin(angle) * offset)).Normalized;

            // 仍在向阳半球内，否则太阳角超过 90°，画面会是夜景。
            if (Double3.Dot(candidate, direction) <= 0.15) continue;

            if (surface.RawHeightAt(candidate) > surface.SeaLevel)
                return candidate;
        }
    }

    return direction;
}

static bool IsMouseInside(in float2 min, in float2 max)
{
    float2 mouse = ImGui.GetIO().MousePos;

    return mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
}

/// <summary>距离读数：100 km 以上不带小数，1 km 以上一位小数，其余按米。</summary>
static string FormatDistance(double meters)
{
    double magnitude = Math.Abs(meters);

    // 净空在地面接触时会在 ±0.005 m 附近抖，直接格式化会显示成 "-0 m"。
    if (magnitude < 0.5)
        return "0 m";

    if (magnitude >= 1_000_000.0)
        return (meters / 1000.0).ToString("N0", CultureInfo.InvariantCulture) + " km";

    if (magnitude >= 1000.0)
        return (meters / 1000.0).ToString("F1", CultureInfo.InvariantCulture) + " km";

    return meters.ToString("F0", CultureInfo.InvariantCulture) + " m";
}

/// <summary>速度读数：10 km/s 以上换单位，否则按 m/s 取整。</summary>
static string FormatSpeed(double metersPerSecond)
{
    if (Math.Abs(metersPerSecond) >= 10_000.0)
        return (metersPerSecond / 1000.0).ToString("F1", CultureInfo.InvariantCulture) + " km/s";

    return metersPerSecond.ToString("F0", CultureInfo.InvariantCulture) + " m/s";
}

/// <summary>
/// 导航球（KSP 的核心 HUD）。
///
/// **它是固定仪表，显示的是飞船自身的姿态，与相机无关。** 拖动视角、
/// 切到追尾相机都不该让它动——它回答的是"我的船头相对地面、前进方向、
/// 节点方向偏了多少"，这个问题和观察者站在哪没关系。
/// 上一版用相机的朝向做投影，结果拖动视角时整个球跟着转，那是错的。
///
/// 投影基：
///   forward = 船头方向（圆盘正中心）
///   up      = 飞船的滚转参考（径向在垂直于船头的平面上的投影）
///   right   = forward × up
/// </summary>
static void DrawNavBall(
    Double3 shipAxis,
    Double3 rollAxis,
    Double3 radial,
    Double3 prograde,
    Double3? nodeDirection,
    VkExtent2D extent)
{
    const float radius = 84f;
    var center = new float2(extent.Width - radius - 40f, extent.Height - radius - 40f);

    Double3 forward = shipAxis.Normalized;
    if (forward.LengthSquared < 1e-12) forward = Double3.UnitY;

    // up = 飞船自己的滚转参考（体 +Z）去掉船头分量。
    // 这比用"地面径向"正确：导航球是仪表，显示的是飞船姿态，
    // 飞船滚转时球上的地平线应当跟着转，用径向就永远不转。
    Double3 up = rollAxis - forward * Double3.Dot(rollAxis, forward);
    if (up.LengthSquared < 1e-8)
    {
        Double3 fallback = Math.Abs(forward.Y) > 0.9 ? Double3.UnitZ : Double3.UnitY;
        up = fallback - forward * Double3.Dot(fallback, forward);
    }

    up = up.Normalized;
    Double3 right = Double3.Cross(forward, up);

    ImDrawListPtr list = ImGui.GetForegroundDrawList();

    var ring = new ImColor8(150, 165, 190, 255);
    var sky = new ImColor8(22, 34, 64, 230);
    var horizon = new ImColor8(235, 240, 250, 255);
    var groundMark = new ImColor8(196, 150, 96, 255);
    var progradeColor = new ImColor8(90, 235, 120, 255);
    var nodeColor = new ImColor8(245, 120, 250, 255);
    var shipColor = new ImColor8(250, 205, 70, 255);

    list.AddCircleFilled(center, radius, sky, 48);
    list.AddCircle(center, radius, ring, 48, 1.5f);

    // ── 地平线：把"地面方向"投影出来，地平线就是垂直于它的那条线 ──
    bool downVisible = ProjectToNavBall(-radial, right, up, forward, radius, out var downOffset);
    double downPlanar = Math.Sqrt(downOffset.X * downOffset.X + downOffset.Y * downOffset.Y) / radius;

    if (downPlanar > 0.06)
    {
        float perpX = -downOffset.Y;
        float perpY = downOffset.X;
        float perpLength = MathF.Sqrt(perpX * perpX + perpY * perpY);

        if (perpLength > 1e-6f)
        {
            float ux = perpX / perpLength * radius;
            float uy = perpY / perpLength * radius;

            list.AddLine(
                new float2(center.X - ux, center.Y - uy),
                new float2(center.X + ux, center.Y + uy),
                horizon,
                1.5f);
        }
    }
    else
    {
        list.AddText(
            new float2(center.X - 22f, center.Y - 6f),
            groundMark,
            downVisible ? "DOWN"u8 : "UP"u8);
    }

    if (downVisible)
    {
        var downPoint = new float2(center.X + downOffset.X * 0.86f, center.Y + downOffset.Y * 0.86f);
        list.AddCircleFilled(downPoint, 4.5f, groundMark, 12);
    }

    // ── 前进方向；船头已经在中心，所以在背后时画成叉并钉到圆周 ──
    bool progradeVisible = ProjectToNavBall(prograde, right, up, forward, radius, out var progradeOffset);
    var progradePoint = new float2(center.X + progradeOffset.X, center.Y + progradeOffset.Y);

    if (progradeVisible)
    {
        list.AddCircle(progradePoint, 7.5f, progradeColor, 20, 1.8f);
        list.AddCircleFilled(progradePoint, 1.8f, progradeColor, 8);
    }
    else
    {
        list.AddCircle(progradePoint, 6f, progradeColor, 20, 1.5f);
        list.AddLine(
            new float2(progradePoint.X - 4f, progradePoint.Y - 4f),
            new float2(progradePoint.X + 4f, progradePoint.Y + 4f),
            progradeColor,
            1.5f);
        list.AddLine(
            new float2(progradePoint.X - 4f, progradePoint.Y + 4f),
            new float2(progradePoint.X + 4f, progradePoint.Y - 4f),
            progradeColor,
            1.5f);
    }

    // ── 节点方向：点火前把船头对准它，点火期间它会一直停在正中心 ──
    if (nodeDirection is { } node && node.LengthSquared > 1e-12)
    {
        bool nodeVisible = ProjectToNavBall(node.Normalized, right, up, forward, radius, out var nodeOffset);
        var nodePoint = new float2(center.X + nodeOffset.X, center.Y + nodeOffset.Y);

        if (nodeVisible)
        {
            list.AddCircle(nodePoint, 5.5f, nodeColor, 4, 2.0f);
            list.AddCircleFilled(nodePoint, 1.6f, nodeColor, 8);
        }
        else
        {
            list.AddCircle(nodePoint, 5f, nodeColor, 4, 1.6f);
        }
    }

    // ── 船头：圆盘正中心固定不动 ──
    list.AddCircleFilled(center, 3.2f, shipColor, 12);
    list.AddLine(new float2(center.X - 9f, center.Y), new float2(center.X + 9f, center.Y), shipColor, 1.2f);
    list.AddLine(new float2(center.X, center.Y - 9f), new float2(center.X, center.Y + 9f), shipColor, 1.2f);

    list.AddText(new float2(center.X - 26f, center.Y + radius + 6f), ring, "NAVBALL"u8);
}

/// <summary>
/// Vulkan 风格的透视投影（右手系，-Z 为前方，深度映射到 [0, 1]）。
///
/// 两处不能照抄 OpenGL：
///   1. 深度范围是 [0, 1] 而不是 [-1, 1]——直接用 System.Numerics 的
///      CreatePerspectiveFieldOfView 会让深度测试和远平面裁剪都不对。
///   2. NDC 的 +Y 指向**屏幕下方**。所以 y 那一行要取负，
///      否则整个画面上下颠倒（地平线会跑到屏幕上面）。线框管线在 CPU 投影时
///      已经显式翻过 y，矩阵这条路径也得翻，否则两种渲染对不上。
/// </summary>
static float4x4 PerspectiveVulkan(float fovY, float aspect, float near, float far)
{
    float f = 1.0f / MathF.Tan(fovY * 0.5f);

    return new float4x4(
        f / aspect, 0f, 0f, 0f,
        0f, -f, 0f, 0f,
        0f, 0f, far / (near - far), -1f,
        0f, 0f, near * far / (near - far), 0f);
}

/// <summary>
/// 构造"局部 → 相机相对"的模型矩阵：先缩放，再旋转（局部 +Y 对齐 up，+Z 对齐 forward），
/// 最后平移。行向量约定，与 viewProj 一致。
///
/// <paramref name="lightDir"/> 不参与变换，它被写进前三行的第 4 个分量——
/// 那三个位置在仿射矩阵里恒为 0，是 push constant 里唯一还能利用的空位。
/// 着色器读走之后会把它清零再参与乘法。
/// </summary>
static float4x4 ModelMatrix(float3 translation, float scale, Float3 up, Float3 forward, float3 lightDir)
{
    Float3 y = up.Normalized;
    if (y.LengthSquared < 1e-12f) y = Float3.UnitY;

    // forward 只用来确定滚转，先正交化到 up 的垂直平面
    Float3 z = forward - y * Float3.Dot(forward, y);
    if (z.LengthSquared < 1e-8f)
    {
        Float3 reference = MathF.Abs(y.Y) > 0.9f ? Float3.UnitX : Float3.UnitY;
        z = reference - y * Float3.Dot(reference, y);
    }

    z = z.Normalized;
    Float3 x = Float3.Cross(y, z);

    return new float4x4(
        x.X * scale, x.Y * scale, x.Z * scale, lightDir.X,
        y.X * scale, y.Y * scale, y.Z * scale, lightDir.Y,
        z.X * scale, z.Y * scale, z.Z * scale, lightDir.Z,
        translation.X, translation.Y, translation.Z, 1f);
}

/// <summary>背景色。轨道的淡出是把颜色往这个值上插值实现的，所以两边必须一致。</summary>
/// <summary>
/// 把交换链图像的像素写成 24 位 BMP。
///
/// 为什么是 BMP 而不是 PNG：这是调试产物，零依赖、无压缩、随手能开。
/// 转 PNG 交给 tools/TSP.Shot（它负责裁剪、放大、求差、分析）。
/// </summary>
static unsafe void WriteBmp(byte* pixels, int width, int height, bool bgra, string path)
{
    int rowBytes = width * 3;
    int padding = (4 - rowBytes % 4) % 4;
    int imageBytes = (rowBytes + padding) * height;
    int fileBytes = 54 + imageBytes;

    using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
    using var writer = new BinaryWriter(stream);

    // BITMAPFILEHEADER
    writer.Write((byte)'B');
    writer.Write((byte)'M');
    writer.Write(fileBytes);
    writer.Write(0);
    writer.Write(54);

    // BITMAPINFOHEADER
    writer.Write(40);
    writer.Write(width);
    writer.Write(height);
    writer.Write((short)1);
    writer.Write((short)24);
    writer.Write(0);
    writer.Write(imageBytes);
    writer.Write(2835);
    writer.Write(2835);
    writer.Write(0);
    writer.Write(0);

    var row = new byte[rowBytes + padding];

    for (int y = height - 1; y >= 0; y--)
    {
        byte* source = pixels + (long)y * width * 4;
        Array.Clear(row);

        for (int x = 0; x < width; x++)
        {
            byte* pixel = source + x * 4;

            // BMP 的像素顺序是 B, G, R
            row[x * 3 + 0] = bgra ? pixel[0] : pixel[2];
            row[x * 3 + 1] = pixel[1];
            row[x * 3 + 2] = bgra ? pixel[2] : pixel[0];
        }

        writer.Write(row);
    }
}

static float3 BackgroundColor() => new(0.015f, 0.02f, 0.045f);

/// <summary>平滑阶跃：x 从 edge0 到 edge1 时返回值从 0 平滑过渡到 1。</summary>
static double SmoothStep(double edge0, double edge1, double x)
{
    double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
    return t * t * (3.0 - 2.0 * t);
}

/// <summary>
/// 把颜色按 alpha 混向背景色。
/// 用混背景代替真正的 alpha 混合：背景是纯色，视觉等价，
/// 而且不必给顶点加 alpha 通道、改管线混合状态。
/// </summary>
static float3 FadeToBackground(float3 color, double alpha)
{
    float a = (float)Math.Clamp(alpha, 0.0, 1.0);
    float3 bg = BackgroundColor();
    return new float3(
        color.X * a + bg.X * (1.0f - a),
        color.Y * a + bg.Y * (1.0f - a),
        color.Z * a + bg.Z * (1.0f - a));
}

/// <summary>把时间倍率格式化成 1x / 100x / 1M 这样的短标签。</summary>
static string FormatWarp(double rate)
{
    if (Program.TracePanel) Log.Info($"[warp] {rate:R}");

    return rate switch
    {
        >= 1.0e6 => $"{rate / 1.0e6:0.#}M",
        >= 1.0e3 => $"{rate / 1.0e3:0.#}k",
        _ => $"{rate:0}",
    };
}

/// <summary>
/// 该天体的建议观察距离：能同时看见它的球体和它的子天体轨道。
/// 只按半径算会看不见卫星轨道，只按父轨道算会把球缩成一个点。
/// </summary>
static double SuggestedViewDistance(CelestialBody body, StarSystem system)
{
    double distance = body.Radius * 8.0;

    foreach (CelestialBody child in system.All)
    {
        if (!ReferenceEquals(child.Parent, body)) continue;
        if (child.OrbitAroundParent is { } orbit)
            distance = Math.Max(distance, orbit.Elements.ApoapsisRadius * 2.2);
    }

    return distance;
}

/// <summary>
/// 均匀分布的星空方向。返回成对的方向向量：两点相差约 0.0025 弧度，
/// 在 720p 下投影出来约 1.5 像素，正好是一条可见的短线。
/// </summary>
static (Double3 A, Double3 B)[] BuildStarField(int count, int seed)
{
    var random = new Random(seed);
    var field = new (Double3 A, Double3 B)[count];

    for (int i = 0; i < count; i++)
    {
        double z = random.NextDouble() * 2.0 - 1.0;
        double phi = random.NextDouble() * TwoPi;
        double ring = Math.Sqrt(Math.Max(0.0, 1.0 - z * z));

        var direction = new Double3(ring * Math.Cos(phi), z, ring * Math.Sin(phi));
        Double3 reference = Math.Abs(z) < 0.9 ? Double3.UnitY : Double3.UnitX;
        Double3 tangent = Double3.Cross(direction, reference).Normalized;

        field[i] = (direction, (direction + tangent * 0.0025).Normalized);
    }

    return field;
}

/// <summary>
/// 把线段裁到近平面再投影。
///
/// 不能"任一端点在相机背后就丢弃整段"——那样相机一大，轨道会整段整段地
/// 忽隐忽现（闪烁）。正确做法是把跨越近平面的线段截断到近平面，
/// 保留仍在视野里的那一半。这是 3D 渲染器的标准做法，缺了它就会看到闪烁。
/// </summary>
/// <summary>
/// 屏幕空间裁剪（near 平面）并投影，同时给出两个端点的深度缓冲值。
///
/// 深度取**相机距离到 0..1 线性映射**（near → 0，far → 1），而不是投影矩阵的
/// 非线性深度：轨道线动不动跨几个数量级（近月点几千公里、远月点几万公里），
/// 非线性映射下几乎所有线都挤在 1.0 附近，和天体的深度分不开。
/// 线只做深度**测试**、不写深度，所以不需要与实体的深度完全一致，只要能分前后。
/// </summary>
static bool ClipSegment(
    Double3 a,
    Double3 b,
    in Camera camera,
    float aspect,
    double near,
    double far,
    out float2 pa,
    out float2 pb,
    out float da,
    out float db)
{
    double za = Double3.Dot(a - camera.Eye, camera.Forward);
    double zb = Double3.Dot(b - camera.Eye, camera.Forward);

    if (za <= near && zb <= near)
    {
        pa = default;
        pb = default;
        da = db = 0f;
        return false;
    }

    if (za <= near)
    {
        double t = (near - za) / (zb - za);
        a += (b - a) * t;
        za = near;
    }
    else if (zb <= near)
    {
        double t = (near - zb) / (za - zb);
        b += (a - b) * t;
        zb = near;
    }

    // Vulkan 深度比较是"越小越近"。这里必须和实体的投影深度**同一个公式**
    // （透视除法后的 0..1，随距离非线性增长），不能按距离线性映射：
    // 线性标尺下近处地形（非线性深度约 0.998）反而比远处轨道（线性 0.5）更"远"，
    // 轨道线就会浮到地形/星球上——星星浮在星球上就是这么来的。
    double span = Math.Max(far - near, 1.0);
    double depthA = (far / span) * (1.0 - near / Math.Max(za, near));
    double depthB = (far / span) * (1.0 - near / Math.Max(zb, near));
    da = (float)Math.Clamp(depthA, 0.0, 0.999);
    db = (float)Math.Clamp(depthB, 0.0, 0.999);

    bool okA = Project(a, camera, aspect, out pa);
    bool okB = Project(b, camera, aspect, out pb);
    return okA && okB;
}

/// <summary>世界坐标 → NDC。返回 false 表示点在相机背后。</summary>
static bool Project(Double3 world, in Camera camera, float aspect, out float2 ndc)
{
    var v = world - camera.Eye;
    double x = Double3.Dot(v, camera.Right);
    double y = Double3.Dot(v, camera.Up);
    double z = Double3.Dot(v, camera.Forward);

    if (z <= camera.Near)
    {
        ndc = default;
        return false;
    }

    double inv = camera.Focal / z;
    ndc = new float2((float)(x * inv / aspect), (float)(-y * inv));
    return true;
}

readonly struct Camera
{
    public readonly Double3 Eye;
    public readonly Double3 Right;
    public readonly Double3 Up;
    public readonly Double3 Forward;
    public readonly double Focal;
    public readonly double Near;

    private Camera(Double3 eye, Double3 right, Double3 up, Double3 forward, double focal, double near)
    {
        Eye = eye;
        Right = right;
        Up = up;
        Forward = forward;
        Focal = focal;
        Near = near;
    }

    public static Camera FromOrbit(Double3 target, double yaw, double pitch, double distance, double fovY)
    {
        double cp = Math.Cos(pitch);
        double sp = Math.Sin(pitch);
        double cy = Math.Cos(yaw);
        double sy = Math.Sin(yaw);

        Double3 offset = new(distance * cp * sy, distance * sp, distance * cp * cy);
        Double3 eye = target + offset;
        Double3 forward = (-offset).Normalized;
        Double3 right = Double3.Cross(forward, Double3.UnitY).Normalized;
        Double3 up = Double3.Cross(right, forward);

        return new Camera(eye, right, up, forward, 1.0 / Math.Tan(fovY * 0.5), distance * 1e-4);
    }

    /// <summary>
    /// 以给定的"上"（真实视图里是地表径向）建立环绕相机。
    ///
    /// 地图视图可以直接用世界 +Y 当上，但飞行视图不行：飞船在轨道上，
    /// 真正的"下"是地心方向。用世界 +Y 的话，地平线在画面里是斜的甚至竖的，
    /// 拖动时方向感也会错乱——这正是"飞行视图视角难受"的根因。
    ///
    /// <paramref name="referenceDir"/> 只决定 yaw = 0 时相机在哪一侧：
    /// 自由环绕用固定的水平方向（视点稳定），追尾视角用速度反方向。
    /// </summary>
    public static Camera FromOrbitAround(
        Double3 target,
        Double3 upAxis,
        Double3 referenceDir,
        double yaw,
        double pitch,
        double distance,
        double fovY)
    {
        Double3 up = upAxis.Normalized;

        Double3 reference = referenceDir - up * Double3.Dot(referenceDir, up);
        if (reference.LengthSquared < 1e-12)
        {
            // referenceDir 恰好与 up 共线（例如速度方向正好是径向）。
            // 换个必然不共线的参考轴。
            Double3 fallback = Math.Abs(up.Y) > 0.9 ? Double3.UnitX : Double3.UnitY;
            reference = fallback - up * Double3.Dot(fallback, up);
        }

        reference = reference.Normalized;

        // 手性：以 up 为轴，reference 顺时针转 90° 得到"右"
        Double3 side = Double3.Cross(up, reference).Normalized;

        double cp = Math.Cos(pitch);
        double sp = Math.Sin(pitch);
        double cy = Math.Cos(yaw);
        double sy = Math.Sin(yaw);

        Double3 offset = (reference * (cp * cy) + side * (cp * sy) + up * sp) * distance;
        Double3 eye = target + offset;
        Double3 forward = (-offset).Normalized;

        // 把 up 正交化到 forward 上。俯仰接近 ±90° 时会退化，此时退回"世界 +Y"。
        Double3 cameraUp = up - forward * Double3.Dot(up, forward);
        if (cameraUp.LengthSquared < 1e-9)
        {
            Double3 fallback = Math.Abs(forward.Y) > 0.9 ? Double3.UnitZ : Double3.UnitY;
            cameraUp = fallback - forward * Double3.Dot(fallback, forward);
        }

        cameraUp = cameraUp.Normalized;
        Double3 cameraRight = Double3.Cross(forward, cameraUp).Normalized;

        return new Camera(eye, cameraRight, cameraUp, forward, 1.0 / Math.Tan(fovY * 0.5), distance * 1e-3);
    }
}

struct Vertex(float2 position, float3 color, float depth)
{
    public float2 Position = position;
    public float3 Color = color;

    /// <summary>深度缓冲值（0 = 最近，1 = 最远）。线的管线只测试不写入。</summary>
    public float Depth = depth;

    public const int SizeInBytes = sizeof(float) * 6;
}

/// <summary>实体网格顶点。必须与 mesh 着色器的 location 0/1/2 一一对应。</summary>
struct MeshVertexGpu(float3 position, float3 normal, float3 color)
{
    public float3 Position = position;
    public float3 Normal = normal;
    public float3 Color = color;

    public const int SizeInBytes = sizeof(float) * 9;
}

/// <summary>顶点缓冲里的一段，以及它的缩放（星球用单位球，缩放填半径）。</summary>
readonly struct GpuMesh(int firstVertex, int vertexCount, float scale)
{
    public readonly int FirstVertex = firstVertex;
    public readonly int VertexCount = vertexCount;
    public readonly float Scale = scale;
}

/// <summary>一次网格绘制：哪一段顶点、放在哪、朝哪。</summary>
readonly struct MeshDraw(GpuMesh mesh, Double3 origin, Float3 up, Float3 forward)
{
    public readonly GpuMesh Mesh = mesh;
    public readonly Double3 Origin = origin;
    public readonly Float3 Up = up;
    public readonly Float3 Forward = forward;
}


partial class Program
{
    /// <summary>面板数字格式化跟踪开关（--trace-panel）。</summary>
    internal static bool TracePanel;

    [DllImport("kernel32.dll")]
    private static extern void GetCurrentThreadStackLimits(out IntPtr lowLimit, out IntPtr highLimit);

    /// <summary>
    /// 当前线程还剩多少栈（字节）。
    ///
    /// 存在的理由：.NET 的数字格式化（Dragon4 / BigInteger.Pow10 / ValueListBuilder）
    /// 会在栈上分配缓冲区。栈宽裕时这毫无问题，但如果我们的帧本身就把栈吃得差不多了，
    /// 一次普通的 `0.0167.ToString("F5")` 就能把进程干掉——而且栈溢出不可捕获。
    /// 所以必须能量出"还剩多少"，否则只能靠猜。
    /// </summary>
    internal static unsafe long RemainingStackBytes()
    {
        byte marker;
        GetCurrentThreadStackLimits(out IntPtr low, out _);
        return (long)(&marker - (byte*)low);
    }

    /// <summary>禁用调用线程的输入法（idThread = 0 表示当前线程）。</summary>
    [DllImport("imm32.dll", SetLastError = true)]
    internal static extern bool ImmDisableIME(int idThread);

    [DllImport("msvcrt.dll", EntryPoint = "memset")]
    private static extern IntPtr NativeMemset(IntPtr destination, int value, IntPtr count);

    /// <summary>
    /// 在原生代码里对空指针写入，制造一次真正的访问违例。
    /// 托管的 <c>NullReferenceException</c> 走 try/catch，验证不了原生崩溃过滤器。
    /// </summary>
    internal static void CrashByNullWrite() => NativeMemset(IntPtr.Zero, 0x41, (IntPtr)64);

    /// <summary>无限递归制造栈溢出（不可捕获，用来验证过滤器能不能记录它）。</summary>
    internal static int OverflowStack(int depth)
    {
        Span<byte> padding = stackalloc byte[1024];
        padding[0] = (byte)depth;
        return OverflowStack(depth + 1) + padding[0];
    }
}

/// <summary>界面里要跨帧保存的东西：上一次的转移方案、提示文字。</summary>
sealed class ViewerState
{
    public TransferPlan? Plan;
    public double PlanTime;
    public string Status = string.Empty;
    public double StatusTime = double.NegativeInfinity;

    public void Say(string message, double time)
    {
        Status = message;
        StatusTime = time;
    }
}
