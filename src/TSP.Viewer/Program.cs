using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.VulkanApi;
using TSP.Core.Editor;
using TSP.Core.Clouds;
using TSP.Core.Maneuvers;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Rendering;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.Water;
using TSP.Core.World;
using TSP.Viewer;
using VerificationLayer = TSP.Render.VerificationLayer;
using VerificationLayers = TSP.Render.VerificationLayers;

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
//
// 渲染由 TSP.Render 拥有（窗口、交换链、管线、缓冲都在那边）；
// 本文件只剩三件事：把 Core 的状态提取成 Scene、喂时间、画 ImGui。
//   RenderHost     → 窗口 + VulkanRenderer + ImGui 后端（IPlatformBackend / IFrameUi）
//   RenderExtract  → 世界坐标 → 相机相对坐标的唯一转换点，网格注册与地形 patch 句柄
//   LineOverlay    → 轨道线 / 星空 / 标记 → SceneLine
// ─────────────────────────────────────────────────────────────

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
    long bootTick = Environment.TickCount64;

    // 禁用本线程的输入法。
    // 中文 IME 处于激活状态时会先把字母/数字键吃掉用于组字，不产生 WM_KEYDOWN，
    // 于是 GLFW 的 key callback 完全收不到这些键——表现就是"开着中文输入法时按键全无反应"。
    // 必须在创建窗口之前调用。
    Program.ImmDisableIME(0);

    // 验证层清单：不开窗、不初始化 Vulkan，供 scripts\verify.cmd 和 AI 在构建后直接查询。
    if (Environment.GetCommandLineArgs().Contains("--list-layers"))
    {
        bool json = Environment.GetCommandLineArgs().Contains("--json");
        Console.WriteLine(json ? VerificationLayers.DescribeCatalogJson() : VerificationLayers.DescribeCatalog());
        return;
    }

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

    // 画质档：`--quality low`（或环境变量 TSP_QUALITY=low）给开发迭代用——启动路径上最重的几项
    // 同时降档：4K 皮肤（8K 的 1/4 解码与显存）、256² 细节远层、8 分辨率地形 patch、关 MSAA。
    // 着色模型和 pass 顺序不变，观感接近高画质；默认 high 完全不变。
    bool lowQuality = false;
    {
        string[] argv = Environment.GetCommandLineArgs();
        string requested = "";
        int qualityIndex = Array.IndexOf(argv, "--quality");
        if (qualityIndex >= 0 && qualityIndex + 1 < argv.Length)
            requested = argv[qualityIndex + 1];
        if (requested.Length == 0)
            requested = Environment.GetEnvironmentVariable("TSP_QUALITY") ?? "";

        if (requested.Equals("low", StringComparison.OrdinalIgnoreCase))
            lowQuality = true;
        else if (requested.Length > 0 && !requested.Equals("high", StringComparison.OrdinalIgnoreCase))
            Log.Warn($"[quality] 未知画质“{requested}”，按 high 处理（可选 low / high）");

        Log.Info(lowQuality
            ? "[quality] low：皮肤 4K + 细节远层 256² + 地形 patch 8 + 无 MSAA（启动快）"
            : "[quality] high：默认画质");
    }

    // 抗锯齿：`--aa off|smaa`（默认 smaa）。逐帧写进 Scene.AntiAliasing，运行期可在 ESC → SETTINGS 里即时切换。
    TSP.Render.AntiAliasingMode antiAliasing = TSP.Render.AntiAliasingMode.Smaa1x;
    {
        string[] argv = Environment.GetCommandLineArgs();
        int aaIndex = Array.IndexOf(argv, "--aa");
        if (aaIndex >= 0 && aaIndex + 1 < argv.Length)
        {
            string requested = argv[aaIndex + 1];
            if (requested.Equals("off", StringComparison.OrdinalIgnoreCase))
                antiAliasing = TSP.Render.AntiAliasingMode.Off;
            else if (requested.Equals("smaa", StringComparison.OrdinalIgnoreCase))
                antiAliasing = TSP.Render.AntiAliasingMode.Smaa1x;
            else
                Log.Warn($"[aa] 未知抗锯齿模式“{requested}”，按 smaa 处理（可选 off / smaa）");
        }

        Log.Info(antiAliasing == TSP.Render.AntiAliasingMode.Off
            ? "[aa] off：无后处理抗锯齿"
            : "[aa] smaa：SMAA 1x（合成之后、UI 之前）");
    }

    // 超采样（SSAA）：`--ssaa <1..2>`，HDR 场景按输出分辨率 × 倍率渲染，再在合成 pass 里 4 抽头色调映射下采样。
    // 默认 1×（关闭）：实测 1080p 下 1.5× 像素量 2.25 倍，RTX 2060 SUPER 上地面/看天视角 GPU 帧从 ~15 ms 涨到
    // ~33–35 ms（26 fps 左右），代价过高；GPU 有余量时用 `--ssaa 1.25` 或 `--ssaa 1.5` 开。
    float supersampleScale = 1.0f;
    {
        string[] argv = Environment.GetCommandLineArgs();
        int ssaaIndex = Array.IndexOf(argv, "--ssaa");
        if (ssaaIndex >= 0 && ssaaIndex + 1 < argv.Length)
        {
            if (float.TryParse(argv[ssaaIndex + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                && parsed >= 1.0f && parsed <= 2.0f)
            {
                supersampleScale = parsed;
            }
            else
            {
                Log.Warn($"[ssaa] 无效倍率“{argv[ssaaIndex + 1]}”，按 {supersampleScale:0.##} 处理（可选 1..2）");
            }
        }

        Log.Info(supersampleScale > 1.0f
            ? $"[ssaa] {supersampleScale:0.##}x 超采样（HDR 内部渲染 + 合成下采样）"
            : "[ssaa] 关闭（1x）");
    }

    // 零件模型：`--no-models` 退回程序化圆柱（A/B 与离线对照用）。manifest 入库，glTF 由
    // scripts\fetch-models.cmd 从 GitHub Releases 拉到 data/models；模型贴图必须在构造渲染器之前并入纹理表。
    bool useModels = !Environment.GetCommandLineArgs().Contains("--no-models");
    // --no-clouds：A/B 目检与排查用——不生成天气图、不注册云天体（云 pass 零开销，相当于没有云系统）。
    bool useClouds = !Environment.GetCommandLineArgs().Contains("--no-clouds");
    bool useWater = !Environment.GetCommandLineArgs().Contains("--no-water");

    // 窗口由 RenderHost 创建（连同 VulkanRenderer 与 ImGui 后端），
    // 因为这三样必须一起装配：渲染器要窗口的 Vulkan 表面，ImGui 后端要渲染器的
    // 呈现通道与交换链格式。窗口仍然不可缩放（GLFW_FALSE）。

    // ── 帧内截图 ──
    // `--shot <路径>`：在第 N 帧把**渲染结果本身**读回来存成 PNG，然后退出。
    // 渲染器只写 PNG，所以传 .bmp 也会写成同名 .png——日志里报的是真实落盘路径。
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

    // ── 分层验证截图 ──
    // `--verify-out <目录> --verify-layers "a;b"` 由 scripts\verify.cmd 传入：一次冻结帧只拍明确列出的表达式。
    // 低层入口 `--layer <表达式> --shot <路径>` 只拍一张；普通 `--shot` 仍是整帧兼容入口。
    string? verifyOutDir = null;
    bool verifyTemporary = false;
    var layerExpressions = new List<string>();
    var layerMasks = new List<VerificationLayer>();
    {
        string[] argv = Environment.GetCommandLineArgs();
        int outIndex = Array.IndexOf(argv, "--verify-out");
        if (outIndex >= 0 && outIndex + 1 < argv.Length)
            verifyOutDir = argv[outIndex + 1];
        verifyTemporary = argv.Contains("--verify-temp");

        int listIndex = Array.IndexOf(argv, "--verify-layers");
        bool fromVerifyArg = listIndex >= 0;
        string? rawLayers = null;
        if (fromVerifyArg && listIndex + 1 < argv.Length)
            rawLayers = argv[listIndex + 1];
        else
        {
            int layerIndex = Array.LastIndexOf(argv, "--layer");
            if (layerIndex >= 0 && layerIndex + 1 < argv.Length)
                rawLayers = argv[layerIndex + 1];
        }

        if (rawLayers is not null)
        {
            char separator = fromVerifyArg ? ';' : ',';
            foreach (string part in rawLayers.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!VerificationLayers.TryParseExpression(part, out VerificationLayer mask, out string layerError))
                {
                    string message = $"[verify] invalid --layer '{part}': {layerError}";
                    Console.Error.WriteLine(message);
                    Log.Error(message);
                    Environment.ExitCode = 2;
                    return;
                }
                layerExpressions.Add(part);
                layerMasks.Add(mask);
            }
        }

        if (verifyOutDir is not null && layerExpressions.Count == 0)
        {
            const string message = "[verify] --verify-out requires --verify-layers (no implicit all shot)";
            Console.Error.WriteLine(message);
            Log.Error(message);
            Environment.ExitCode = 2;
            return;
        }

        if (verifyOutDir is null && screenshotRequest is not null && layerExpressions.Count > 1)
        {
            const string message = "[verify] multiple --layer expressions need scripts\\verify.cmd (or --verify-out)";
            Console.Error.WriteLine(message);
            Log.Error(message);
            Environment.ExitCode = 2;
            return;
        }
    }

    // `--cam-*`：自由相机，独立于玩法镜头；解析在空间/时间状态就绪后进行，规格错误在开窗前就拒绝。
    if (!CameraShot.TryParse(Environment.GetCommandLineArgs(), out CameraShot? cameraShot, out string cameraError))
    {
        string message = $"[verify] invalid camera spec: {cameraError}";
        Console.Error.WriteLine(message);
        Log.Error(message);
        Environment.ExitCode = 2;
        return;
    }

    bool layerShotRequested = layerMasks.Count > 0;

    // --burn <秒>：启动后自动满油门燃烧指定时长（无人值守的点火验证）。
    double burnSeconds = -1.0;
    int shotFrame = 40;

    // --frames <n>：开窗跑 n 帧后自动关闭（无人值守的开窗冒烟；0 = 一直跑）。
    // 与 --shot 的区别：不读回像素、不需要写文件，只验证窗口/渲染能正常出帧。
    int framesToRun = 0;

    // 窗口默认 1920×1080（2560×1440 在多数笔记本/显示器上太占屏），可用 --size WxH 覆盖。
    // 窗口可缩放，UI 按高度等比例缩放。
    int windowWidth = 1920;
    int windowHeight = 1080;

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

        int runFramesIndex = Array.IndexOf(argv, "--frames");
        if (runFramesIndex >= 0 && runFramesIndex + 1 < argv.Length)
            framesToRun = int.Parse(argv[runFramesIndex + 1], CultureInfo.InvariantCulture);

        // --size 1920x1080：窗口初始尺寸（也是截图尺寸）。
        int sizeIndex = Array.IndexOf(argv, "--size");
        if (sizeIndex >= 0 && sizeIndex + 1 < argv.Length)
        {
            string[] dimensions = argv[sizeIndex + 1].Split('x', 'X');
            if (dimensions.Length == 2
                && int.TryParse(dimensions[0], CultureInfo.InvariantCulture, out int width)
                && int.TryParse(dimensions[1], CultureInfo.InvariantCulture, out int height)
                && width > 0
                && height > 0)
            {
                windowWidth = width;
                windowHeight = height;
            }
        }
    }

    // --character-demo：在 Tulth 地面（航天中心锚点）生成角色演示实例；--anim-clip <名> 选择动作；
    // --anim-time <秒> 把播放头冻结在指定时间（确定性截图用）；--character-count <n> 生成多个（间距 1.8 m）。
    // --character-control：第三人称操控模式（scripts\play-astronaut.cmd）——WASD 相对镜头行走、Shift 奔跑、
    // 空格跳跃、鼠标拖动环绕、滚轮缩放；自带 Idle / Walk / Jump 动画切换，启动后直接站在航天中心锚点上。
    bool characterControl = false;
    bool characterDemo = false;
    string? characterClip = null;
    float? characterFixedTime = null;
    int characterCount = 1;
    float characterHeight = 1.5f;
    {
        string[] argv = Environment.GetCommandLineArgs();
        characterControl = argv.Contains("--character-control");
        characterDemo = argv.Contains("--character-demo") || characterControl;
        int clipIndex = Array.LastIndexOf(argv, "--anim-clip");
        if (clipIndex >= 0 && clipIndex + 1 < argv.Length)
            characterClip = argv[clipIndex + 1];
        int timeIndex = Array.LastIndexOf(argv, "--anim-time");
        if (timeIndex >= 0 && timeIndex + 1 < argv.Length &&
            double.TryParse(argv[timeIndex + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedAnimTime))
            characterFixedTime = (float)parsedAnimTime;
        int countIndex = Array.LastIndexOf(argv, "--character-count");
        if (countIndex >= 0 && countIndex + 1 < argv.Length &&
            int.TryParse(argv[countIndex + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCharacterCount) &&
            parsedCharacterCount > 0)
            characterCount = Math.Min(parsedCharacterCount, 16);
        int heightIndex = Array.LastIndexOf(argv, "--character-height");
        if (heightIndex >= 0 && heightIndex + 1 < argv.Length &&
            float.TryParse(argv[heightIndex + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedCharacterHeight) &&
            parsedCharacterHeight > 0.1f)
            characterHeight = parsedCharacterHeight;
    }

    // --audio-render <wav> [--audio-render-seconds <秒>]：离线渲染程序化发动机自检脚本（不开窗、不碰声卡）。
    {
        string[] argv = Environment.GetCommandLineArgs();
        int renderIndex = Array.IndexOf(argv, "--audio-render");
        if (renderIndex >= 0 && renderIndex + 1 < argv.Length)
        {
            float seconds = 8f;
            int secIndex = Array.IndexOf(argv, "--audio-render-seconds");
            if (secIndex >= 0 && secIndex + 1 < argv.Length &&
                float.TryParse(argv[secIndex + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
                seconds = parsed;
            GameAudio.RenderOfflineScript(argv[renderIndex + 1], seconds, Log.Info);
            return;
        }
    }

    bool shotTaken = false;

    // ── 星系与视角状态 ────────────────────────────────────────
    StarSystem system = TolarSystem.Create();
    if (cameraShot?.BodyId is { } freeBodyId && system.Find(freeBodyId) is null)
    {
        string message = $"[verify] unknown camera frame body '{freeBodyId}'";
        Console.Error.WriteLine(message);
        Log.Error(message);
        Environment.ExitCode = 2;
        return;
    }
    CelestialBody focus = system.Require("tulth");

    // ── 地表数据 ──────────────────────────────────────────
    // 三颗天体的地表全部生成/加载。
    //
    // 地图视图要用彩色图给每颗球贴图，飞船切 SOI 后碰撞也要换成新天体的高度场——
    // 只做母星的话，飞到 Tunar 头顶看到的是一颗灰球、落地却按平均半径判定，
    // 视觉与碰撞两套数。
    //
    // 参数统一走 TerrainPresets：生成器、地图视图、近地面地形、碰撞必须同一份。
    //
    // 皮肤贴图（albedo / normal / ORM）要在 RenderHost 建渲染器之前就准备好，因为纹理表在
    // VulkanRenderer 构造时一次性上传；所以这一段从渲染宿主之后提前到了这里。
    var terrainSurfaces = new Dictionary<string, TerrainSurface>(StringComparer.Ordinal);
    var textureSources = new List<TSP.Render.TextureSource>();
    var bodyTextureIndices = new Dictionary<string, BodyTextureIndices>(StringComparer.Ordinal);
    var cloudWeatherTextures = new Dictionary<string, int>(StringComparer.Ordinal);
    // 天气图原始像素（--aurora-view ground 选晴朗夜空落点用；不提交渲染时为空）。
    var cloudWeatherForSite = new Dictionary<string, CloudWeatherTexture>(StringComparer.Ordinal);

    // 低画质把互相独立的加载摊到线程池上：三颗天体的高度图并行；细节贴图读取 + 多级生成
    // 与高度图/皮肤解码没有依赖，也提前起任务（合计省约 0.6 s）。高画质保持原来的顺序加载。
    var cellBodies = new List<CelestialBody>();
    foreach (CelestialBody b in system.All)
        cellBodies.Add(b);

    TerrainSurface[] preloadedSurfaces = new TerrainSurface[cellBodies.Count];
    bool[] preloadedGenerated = new bool[cellBodies.Count];
    if (lowQuality && cellBodies.Count > 1)
    {
        var surfaceTasks = new Task[cellBodies.Count];
        for (int i = 0; i < cellBodies.Count; i++)
        {
            int index = i;
            CelestialBody taskBody = cellBodies[index];
            TerrainSettings taskSettings = TerrainPresets.For(taskBody.Id, taskBody.Radius);
            string taskDirectory = Path.Combine("data", "terrain", taskBody.Id);
            surfaceTasks[index] = Task.Run(() =>
                preloadedSurfaces[index] = TerrainAssets.LoadOrCreate(
                    taskDirectory, taskSettings, out preloadedGenerated[index]));
        }

        Task.WaitAll(surfaceTasks);
    }

    Task<(TerrainDetailPbrSet Set, TerrainDetailLodSet Levels)>? detailTask = lowQuality
        ? Task.Run(() =>
        {
            TerrainDetailPbrSet set = TerrainDetailPbrAssets.Load(Path.Combine("data", "terrain", "detail"));
            TerrainDetailLodSet levels = TerrainDetailLodAssets.Build(
                set, TerrainDetailLodAssets.LowTextureSize, TerrainDetailLodAssets.LowTextureSize);
            return (set, levels);
        })
        : null;

    for (int bodyIndex = 0; bodyIndex < cellBodies.Count; bodyIndex++)
    {
        CelestialBody body = cellBodies[bodyIndex];
        TerrainSettings bodySettings = TerrainPresets.For(body.Id, body.Radius);
        string bodyDirectory = Path.Combine("data", "terrain", body.Id);

        TerrainSurface loaded;
        bool bodyGenerated;
        if (lowQuality && cellBodies.Count > 1)
        {
            loaded = preloadedSurfaces[bodyIndex];
            bodyGenerated = preloadedGenerated[bodyIndex];
        }
        else
        {
            loaded = TerrainAssets.LoadOrCreate(bodyDirectory, bodySettings, out bodyGenerated);
        }

        terrainSurfaces[body.Id] = loaded;

        Log.Info($"[terrain] {body.Id}（{bodySettings.Style}）" +
                 $"高度图 {loaded.HeightMap.Width}×{loaded.HeightMap.Height}，" +
                 $"{(bodyGenerated ? "新生成并已写盘" : "从磁盘加载")}；" +
                 $"半径 {loaded.MeanRadius / 1000.0:N0} km，起伏 {loaded.MaxElevation:N0} m");

        // 母星 Tulth 的球面皮肤：真实感无缝贴图组（albedo / tangent normal / ORM）+ 多级细节贴图。其他天体
        // 仍用顶点色，只有这里按天体 id 生成并上传；纹理表上限 32 个槽，皮肤 3 张 + 细节 24 张 = 27 个。
        if (body.Id == "tulth")
        {
            TerrainTextureSet set = TerrainTextureAssets.LoadOrCreate(
                bodyDirectory, bodySettings, loaded,
                lowQuality ? TerrainTextureAssets.LowMaxWidth : TerrainTextureAssets.MaxWidth,
                out bool texturesGenerated);

            Log.Info($"[terrain] {body.Id} 皮肤贴图 {set.Albedo.Width}×{set.Albedo.Height} " +
                     $"albedo/normal/ORM，{(texturesGenerated ? "新生成并已写盘" : "从磁盘加载")}" +
                     $"{(lowQuality ? "（低画质缓存）" : "")}");

            int albedoIndex = textureSources.Count;
            textureSources.Add(new TSP.Render.TextureSource(
                "tulth-albedo", set.Albedo.Width, set.Albedo.Height, set.Albedo.Rgba,
                TSP.Render.TextureSampler.Equirectangular, srgb: true));

            int normalIndex = textureSources.Count;
            textureSources.Add(new TSP.Render.TextureSource(
                "tulth-normal", set.Normal.Width, set.Normal.Height, set.Normal.Rgba,
                TSP.Render.TextureSampler.Equirectangular, srgb: false));

            int surfaceIndex = textureSources.Count;
            textureSources.Add(new TSP.Render.TextureSource(
                "tulth-surface", set.Surface.Width, set.Surface.Height, set.Surface.Rgba,
                TSP.Render.TextureSampler.Equirectangular, srgb: false));

            // Raw height map (R = raw 0..1) for the ocean pass: the coastline test samples the same bilinear
            // height field the terrain mesh is built from, so water/land and the shallow depth are a static
            // planet-space field — no depth-buffer compare, no shimmering waterline as the camera moves.
            int heightIndex = textureSources.Count;
            textureSources.Add(new TSP.Render.TextureSource(
                "tulth-height", loaded.HeightMap.Width, loaded.HeightMap.Height, loaded.HeightMap.Rgba,
                TSP.Render.TextureSampler.Equirectangular, srgb: false));

            // 近地面真实 PBR 细节：四套 CC0 实拍材质（草/岩/沙/雪），每套 1024² albedo + normal+roughness。
            // 远处用单张连续的大区域 PBR 贴图替代成片小瓦片：L1 512² 覆盖 16×16 个近景瓦片区域（~310 m
            // 周期）、L2 512² 覆盖 64×64（~1.24 km 周期），由 TerrainDetailLodAssets 按各 biome 实测统计
            // 程序化生成（不是马赛克拼贴）。每级 8 张连续槽位（albedo 基址 4 张 + normal 基址 4 张），
            // 三级共 24 张 + 皮肤 3 张 = 27 槽，落在 32 槽纹理表内；着色器按 biome 权重三平面采样，
            // 按屏幕足迹在三级之间平滑过渡，L1/L2 每级单次采样。
            TerrainDetailPbrSet details;
            TerrainDetailLodSet detailLevels;
            if (detailTask is not null)
            {
                (details, detailLevels) = detailTask.GetAwaiter().GetResult();
            }
            else
            {
                details = TerrainDetailPbrAssets.Load(Path.Combine("data", "terrain", "detail"));
                detailLevels = TerrainDetailLodAssets.Build(details);
            }
            var detailAlbedoBases = new int[TerrainDetailLodAssets.LevelCount];
            var detailNormalBases = new int[TerrainDetailLodAssets.LevelCount];

            for (int level = 0; level < TerrainDetailLodAssets.LevelCount; level++)
            {
                TerrainDetailLevel lod = detailLevels.Levels[level];
                detailAlbedoBases[level] = textureSources.Count;
                for (int layer = 0; layer < TerrainDetailPbrAssets.LayerCount; layer++)
                {
                    PngImage image = lod.Albedo[layer];
                    textureSources.Add(new TSP.Render.TextureSource(
                        $"detail-l{level}-{TerrainDetailPbrAssets.MaterialNames[layer]}-albedo",
                        lod.TextureSize, lod.TextureSize, image.Rgba,
                        TSP.Render.TextureSampler.Default, srgb: true));
                }

                detailNormalBases[level] = textureSources.Count;
                for (int layer = 0; layer < TerrainDetailPbrAssets.LayerCount; layer++)
                {
                    PngImage image = lod.NormalRoughness[layer];
                    textureSources.Add(new TSP.Render.TextureSource(
                        $"detail-l{level}-{TerrainDetailPbrAssets.MaterialNames[layer]}-normal",
                        lod.TextureSize, lod.TextureSize, image.Rgba,
                        TSP.Render.TextureSampler.Default, srgb: false));
                }
            }

            Log.Info($"[terrain] 细节 PBR 多级：L0 {detailLevels.Levels[0].TextureSize}²×4（1×1 瓦片）、" +
                     $"L1 {detailLevels.Levels[1].TextureSize}²×4（{TerrainDetailLodAssets.LargeTileScale}×{TerrainDetailLodAssets.LargeTileScale} 瓦片）、" +
                     $"L2 {detailLevels.Levels[2].TextureSize}²×4（{TerrainDetailLodAssets.FarTileScale}×{TerrainDetailLodAssets.FarTileScale} 瓦片），" +
                     $"纹理槽 {detailAlbedoBases[0]}..{textureSources.Count - 1}/{TSP.Render.VulkanRenderer.MaxTextures}");

            bodyTextureIndices[body.Id] = new BodyTextureIndices(
                albedoIndex, normalIndex, surfaceIndex, heightIndex,
                detailAlbedoBases[0], detailNormalBases[0],
                detailAlbedoBases[1], detailNormalBases[1],
                detailAlbedoBases[2], detailNormalBases[2]);
        }

        // 体积云天气图：按天体的 CloudProfile 程序生成 + 指纹缓存（data/clouds/<id>/weather*.png）。
        // 无云天体（CloudProfile.None）不生成、不占纹理槽；每颗云行星只占 1 个 2D 槽位（不新增 MaxTextures）。
        if (useClouds && body.Clouds.Enabled)
        {
            string cloudDirectory = Path.Combine("data", "clouds", body.Id);
            int weatherWidth = lowQuality ? CloudTextureAssets.LowWidth : body.Clouds.WeatherWidth;
            CloudWeatherTexture weather = CloudTextureAssets.LoadOrCreate(
                cloudDirectory, body.Clouds, weatherWidth, out bool cloudGenerated);
            int cloudIndex = textureSources.Count;
            textureSources.Add(new TSP.Render.TextureSource(
                $"{body.Id}-cloud-weather", weather.Width, weather.Height, weather.Rgba,
                TSP.Render.TextureSampler.Equirectangular, srgb: false));
            cloudWeatherTextures[body.Id] = cloudIndex;
            cloudWeatherForSite[body.Id] = weather;
            Log.Info($"[clouds] {body.Id} 天气图 {weather.Width}×{weather.Height} " +
                     $"{(cloudGenerated ? "新生成并已写盘" : "从磁盘加载")}，" +
                     $"槽位 {cloudIndex}/{TSP.Render.VulkanRenderer.MaxTextures}，" +
                     $"云层 {body.Clouds.BottomAltitude:N0}–{body.Clouds.TopAltitude:N0} m");
        }
    }

    // ── 渲染宿主 ────────────────────────────────────────────
    // 窗口、Vulkan 设备、交换链、管线、缓冲与 ImGui 后端全部由 RenderHost / TSP.Render
    // 拥有。启动时的 IBL 烘焙在规范 +Y-up 帧里用高太阳烤物理天空（见 VulkanRenderer.Ibl.cs）：
    // 默认起步在阳面，这样环境光与地表、飞船拿到的是白天蓝天而不是晨昏线下的暗天。
    // 光的方向仍以"传播方向"（从恒星指向母星）计算，与 Light.Direction 的约定一致。
    Double3 sunTravelAtStart = (focus.AbsolutePositionAt(0.0) - system.Root.AbsolutePositionAt(0.0)).Normalized;
    var keyLightDirection = new float3(
        (float)sunTravelAtStart.X,
        (float)sunTravelAtStart.Y,
        (float)sunTravelAtStart.Z);

    IReadOnlyDictionary<string, PartModel>? partModels = null;
    TSP.Render.GltfContent? vabInterior = null;
    Dictionary<string, TSP.Render.GltfContent>? spaceCenterModules = null;
    TSP.Core.Physics.SpaceCenterColliderSet? spaceCenterColliders = null;
    // 零件 / VAB / 航天中心 / 角色共用同一张纹理槽查找表：同一 (路径, 采样器) 只占一个槽。
    var assetSlots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    if (useModels)
    {
        partModels = PartModelCatalog.Load(PartModelCatalog.ManifestPath, Environment.CurrentDirectory, textureSources);
        Log.Info($"[models] 已加载 {partModels.Count} 个零件模型，纹理表 {textureSources.Count}/{TSP.Render.VulkanRenderer.MaxTextures}");

        // VAB 室内场景模型（本地资产生成物，不入库）：地面划线/墙板/看台/楼梯/龙门吊/旗帜等。
        // 缺失时 VAB 退回原来的无贴图白盒房间；纹理槽由 LoadShared 追加进共享纹理表（表格上限会统一检查）。
        string vabInteriorPath = Path.Combine(Environment.CurrentDirectory, "data", "models", "vab-interior", "vab-interior.gltf");
        if (File.Exists(vabInteriorPath))
        {
            vabInterior = TSP.Render.GltfImporter.LoadShared(vabInteriorPath, textureSources, assetSlots);
            Log.Info(
                $"[vab] 室内模型已加载：{vabInterior.Objects.Length} 个绘制对象，纹理表 {textureSources.Count}/{TSP.Render.VulkanRenderer.MaxTextures}");
        }
        else
        {
            Log.Info($"[vab] 未找到室内模型 '{vabInteriorPath}'，VAB 使用无贴图白盒房间（tools/blender/vab_interior.py 可重建）");
        }

        // 航天中心（室外）：4 套综合设施 + 共用通讯站/指挥中心/路网，每个模块一个 glTF（tools/blender/space_center.py）。
        // 缺任意模块就整体跳过（场地不显示，不报错）；全部在位才注册。
        string spaceCenterDir = Path.Combine(Environment.CurrentDirectory, "data", "models", "space-center");
        var loadedModules = new Dictionary<string, TSP.Render.GltfContent>(StringComparer.Ordinal);
        int spaceCenterObjects = 0;
        bool spaceCenterComplete = true;
        foreach (string moduleName in TSP.Core.World.SpaceCenterSite.ModuleNames)
        {
            string modulePath = Path.Combine(spaceCenterDir, moduleName + ".gltf");
            if (!File.Exists(modulePath))
            {
                spaceCenterComplete = false;
                Log.Info($"[space-center] 缺少模块 '{modulePath}'，航天中心场地不加载（tools/blender/space_center.py 可重建）");
                break;
            }

            TSP.Render.GltfContent content = TSP.Render.GltfImporter.LoadShared(modulePath, textureSources, assetSlots);
            loadedModules[moduleName] = content;
            spaceCenterObjects += content.Objects.Length;
        }

        if (spaceCenterComplete)
        {
            spaceCenterModules = loadedModules;
            Log.Info(
                $"[space-center] 场模型已加载：{loadedModules.Count} 个模块、{spaceCenterObjects} 个绘制对象，纹理表 {textureSources.Count}/{TSP.Render.VulkanRenderer.MaxTextures}");

            // 建筑碰撞网格（与 glTF 同目录的 colliders.bin）：缺失时只退回地形碰撞，不阻止场景渲染。
            string colliderPath = Path.Combine(spaceCenterDir, "colliders.bin");
            spaceCenterColliders = TSP.Core.Physics.SpaceCenterColliderSet.TryLoad(colliderPath, msg => Log.Info(msg));
            if (spaceCenterColliders is not null)
            {
                Log.Info(
                    $"[space-center] 碰撞网格已加载：{spaceCenterColliders.ModuleCount} 个模块、{spaceCenterColliders.LocalTriangleCount} 个本地三角、摆位后 {spaceCenterColliders.PlacedTriangleCount} 个静态三角");
            }
        }
    }
    else
    {
        Log.Info("[models] --no-models：零件保持程序化圆柱");
    }

    // ── 角色目录（--character-demo 时才加载；纹理必须在 VulkanRenderer 构造前进入共享表）──
    IReadOnlyDictionary<string, CharacterModelAsset>? characterModels = null;
    if (characterDemo)
    {
        characterModels = CharacterModelCatalog.Load(
            CharacterModelCatalog.ManifestPath,
            Environment.CurrentDirectory,
            textureSources,
            assetSlots
        );
        Log.Info($"[characters] 已加载 {characterModels.Count} 个角色模型，纹理表 {textureSources.Count}/{TSP.Render.VulkanRenderer.MaxTextures}");
    }

    Log.Stage("renderer init");
    using var host = new RenderHost(
        "TSP Viewer — Tolar System",
        new int2(windowWidth, windowHeight),
        keyLightDirection,
        textureSources.ToArray(),
        lowQuality ? TSP.Render.RenderQuality.Low : TSP.Render.RenderQuality.High,
        antiAliasing,
        supersampleScale);
    Log.Info($"[gpu] {host.Renderer.Summary}");

    Glfw.PInvoke.FocusWindow(host.Window);

    // ── 音频（TSP.Audio）：BGM / SFX / Ambience / Voice 四层 + 程序化合成；--no-audio / --mute / --audio-log / --audio-test ──
    string[] audioArgs = Environment.GetCommandLineArgs();
    using var gameAudio = new GameAudio(audioArgs, Log.Info);
    Program.UiClickHook = gameAudio.PlayUiClick;
    if (audioArgs.Contains("--audio-test"))
        gameAudio.RunSelfTest();

    // 地图视图相机锁在北侧（世界 +Y 一侧）：
    //   · `ViewerCamera.FromOrbit` 的 up 取 +Y 在屏幕上的投影 → 北极始终朝屏幕上方；
    //   · pitch 必须 > 0（相机在轨道面/赤道面北侧上方俯视）→ 顺行（自西向东，h=+Y）
    //     在屏幕上是逆时针（近侧左→右）。旧下限 −1.45 能拖到南侧，从南看顺行是顺时针，
    //     结合"标记总在最前"会看成朝左飞/东西颠倒。下界留一点仰角，避免正侧视时 right 退化。
    const double MapPitchMin = 0.06;
    const double MapPitchMax = 1.45;
    double yaw = 0.6;
    double pitch = 0.45;
    double distance = SuggestedViewDistance(focus, system);

    // --map-yaw <弧度> / --map-pitch <弧度>：地图视图初始机位（无人值守目检标记遮挡用）。
    {
        string[] argv = Environment.GetCommandLineArgs();
        int mapYawIndex = Array.IndexOf(argv, "--map-yaw");
        if (mapYawIndex >= 0 && mapYawIndex + 1 < argv.Length)
            yaw = double.Parse(argv[mapYawIndex + 1], CultureInfo.InvariantCulture);
        int mapPitchIndex = Array.IndexOf(argv, "--map-pitch");
        if (mapPitchIndex >= 0 && mapPitchIndex + 1 < argv.Length)
            pitch = Math.Clamp(double.Parse(argv[mapPitchIndex + 1], CultureInfo.InvariantCulture),
                MapPitchMin, MapPitchMax);
        // --map-distance <米>：地图视图缩放距离（无人值守目检地图视角的星球/海面/云用；对应鼠标滚轮缩放）。
        int mapDistanceIndex = Array.IndexOf(argv, "--map-distance");
        if (mapDistanceIndex >= 0 && mapDistanceIndex + 1 < argv.Length &&
            double.TryParse(argv[mapDistanceIndex + 1], CultureInfo.InvariantCulture, out double parsedMapDistance) &&
            parsedMapDistance > 0.0)
            distance = parsedMapDistance;
    }

    // HUD 显示口径。跨帧保留：总师点一下切换，之后一直用这个口径。
    bool altitudeAgl = true;   // true = AGL（离地净空），false = ASL（离平均半径）
    int speedFrame = Environment.GetCommandLineArgs().Contains("--speed-orbit") ? 1 : 0;
    // 0 = SURFACE（相对自转地面 v−Ω×r），1 = ORBIT（相对天体中心惯性速度）。--speed-orbit 启动即 ORBIT（截图用）。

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

    // 地图视图镜头跟踪航天器：F 键或面板按钮切换；开启时相机绕飞船位置转，而不是绕焦点天体。
    // --track 方便无人值守截图复现跟踪机位。
    bool trackVessel = Environment.GetCommandLineArgs().Contains("--track");
    bool trackVesselWasActive = false;

    // --coast：只做转移点火，然后一路滑行（不捕获），用来复刻用户报告的崩溃场景：
    // 飞行视图里执行完 Tunar 转移变轨后，warp 拉到 1e4 继续滑行。
    bool coast = Environment.GetCommandLineArgs().Contains("--coast");

    // --minimize-test：第 60 帧最小化、第 150 帧恢复，配 --frames 240 做无人值守回归，
    // 验证最小化期间不提交 0×0 交换链、恢复后能正常重建出帧。
    bool minimizeTest = Environment.GetCommandLineArgs().Contains("--minimize-test");

    // --pause-test：第 20 帧开 SAS（保持对姿态的持续力矩需求），第 30 帧按 `/` 暂停并快照，
    // 第 40 帧起模拟按 W/Shift/Z/T/R/G，第 90 帧比对状态——暂停期间姿态、油门、发动机、
    // SAS/RCS 都必须保持不变。配 --frames 120 做无人值守回归（需要 --orbit，避免地面接触干扰）。
    bool pauseTest = Environment.GetCommandLineArgs().Contains("--pause-test");
    Quat pauseTestOrientation = Quat.Identity;
    Double3 pauseTestAngularVelocity = Double3.Zero;
    double pauseTestSimTime = 0.0;
    double pauseTestThrottle = 0.0;
    double pauseTestControlThrottle = 0.0;
    double pauseTestControlPitch = 0.0;
    bool pauseTestBurning = false;
    bool pauseTestRcs = false;
    SasMode pauseTestSas = SasMode.Manual;

    // --multi-test：多航天器自检（舰队成员、Tunar 轨道高度、菜单弹出、切换受控船）。
    bool multiTest = Environment.GetCommandLineArgs().Contains("--multi-test");
    int multiTestStage = 0;

    // --stage-test：分级自检（空格触发前无推力；触发后发动机激活并点火耗推进剂）。
    bool stageTest = Environment.GetCommandLineArgs().Contains("--stage-test");
    int stageTestPhase = 0;
    double stageTestInitialProp = 0.0;
    bool stageTestBeforeActive = false;

    // --sep-test：分离环自检（配合 --orbit --craft <两级 craft>）：触发含分离环的分级后
    // 应拆成两个航天器，优先控制带控制模块的一半，两半按分离冲量逐渐远离。
    bool sepTest = Environment.GetCommandLineArgs().Contains("--sep-test");
    // --sep-test-wait-collision：等宽相触发碰撞域（两船已挨在一起）后再按空格，验证分离后两半不会被碰撞"焊住"。
    bool sepTestWaitCollision = Environment.GetCommandLineArgs().Contains("--sep-test-wait-collision");
    int sepTestPhase = 0;
    long sepTestPhaseFrame = 0;
    double sepTestDistance = 0.0;

    // --target-test：目标参考系与地图右键菜单自检（设定目标 / TARGET 相对速度 / 天体屏幕拾取）。
    bool targetTest = Environment.GetCommandLineArgs().Contains("--target-test");
    int targetTestPhase = 0;

    // --part-menu-test：飞行视图部件右键自检（屏幕像素反投影拾取部件 / 信息面板模块字段 / 高亮）。
    bool partMenuTest = Environment.GetCommandLineArgs().Contains("--part-menu-test");
    int partMenuTestPhase = 0;

    // --fleet-close <米>：把 Tunar Relay 放到 Tulsat-1 旁边（目检两艘船同屏可见）。
    // --collision-test：把 Tunar Relay 放到 Tulsat-1 正后方 20 m、以 6 m/s 相对速度撞上来，
    // 验证碰撞检测/冲量/分离；日志 [collision] 与 [collision-test] PASS。
    bool collisionTestSide = Environment.GetCommandLineArgs().Contains("--collision-test-side");
    bool collisionTest = Environment.GetCommandLineArgs().Contains("--collision-test") || collisionTestSide;
    double? fleetCloseDistance = null;
    {
        string[] argv = Environment.GetCommandLineArgs();
        int closeIndex = Array.IndexOf(argv, "--fleet-close");
        if (closeIndex >= 0 && closeIndex + 1 < argv.Length &&
            double.TryParse(argv[closeIndex + 1], CultureInfo.InvariantCulture, out double parsedClose) &&
            parsedClose > 0.0)
        {
            fleetCloseDistance = parsedClose;
        }
    }

    int collisionTestPhase = 0;
    double collisionImpactTime = 0.0;
    double lastCollisionLogTime = -1.0;
    long collisionLoggedFrame = -1;
    Double3 collisionInitialVelocityA = default;
    Double3 collisionInitialVelocityB = default;
    double collisionInitialRelativeSpeed = 0.0;

    // 开局是否直接把船放在母星地表（船轴朝天顶、静止）。
    //
    // 默认**是**：地面接触（Bepu）是当前开发的主战场，直接开窗就该看到飞船坐在地上，
    // 而不是先给一段轨道、再让玩家按 G。
    //   --orbit     回到"轨道起步"（合并前的主分支行为）
    //   --ground    显式指定（保留，脚本里写惯了）
    // 运行中按 G 仍然可以随时重新放置。
    // --reentry：直接从 76 km 高空、5.0 km/s、-8° 航迹角俯冲再入的调试场景。
    // 用来目检再入热模型、红热表面、烧蚀粒子与激波/等离子体层；不落地放置。
    bool reentryMode = Environment.GetCommandLineArgs().Contains("--reentry");
    bool splashTest = Environment.GetCommandLineArgs().Contains("--splash-test");
    bool startOnGround = !Environment.GetCommandLineArgs().Contains("--orbit") && !reentryMode && !splashTest
        && !collisionTest && fleetCloseDistance is null;
    // --seaside：地面开场的落点改为"海边"（向阳、低海拔平缓陆地、旁边就是开阔海面），
    // 配合 scripts\play-seaside.cmd 让新海面系统一进游戏就在眼前。
    bool seasideStart = Environment.GetCommandLineArgs().Contains("--seaside");

    // --aurora-view ground|orbit|limb：极光目检的固定机位（不带火箭、不走飞船环绕相机）。
    //   地面：夜侧高磁纬陆地仰视极光卵；轨道：夜侧俯视极光卵环；临边：高空看夜侧地平线上的帘幕高度。
    //   预设默认强制风暴强度 0.85（可用 --aurora-activity 覆盖）让截图里极光一直可见、可复现。
    // --no-aurora：A/B 与回归用，不提交任何极光体（渲染路径零改动被触发）。
    // --aurora-activity <0..1>：强制风暴强度（绕过确定性风暴调度）。
    string? auroraView = null;
    bool useAurora = !Environment.GetCommandLineArgs().Contains("--no-aurora");
    double? auroraActivityOverride = null;
    // --aurora-view ground 的落点（体固连方向）在开场算一次，落地与固定机位共用同一个点。
    Double3 auroraGroundSiteBody = default;
    bool auroraGroundSiteValid = false;
    // --aurora-view 固定机位把极光动画相位冻结在这个时刻：落点选择（CPU 噪声镜像）与 shader 看到同一相位，
    // 同一条命令每次出同一张图（否则落点随进程墙钟漂，偶尔会正好落在亮帘幕正下方的散斑区）。
    const double AuroraViewPhaseSeconds = 40.0;
    {
        string[] auroraArgs = Environment.GetCommandLineArgs();
        int viewIndex = Array.IndexOf(auroraArgs, "--aurora-view");
        if (viewIndex >= 0 && viewIndex + 1 < auroraArgs.Length)
        {
            string requested = auroraArgs[viewIndex + 1].Trim().ToLowerInvariant();
            if (requested is "ground" or "orbit" or "limb")
                auroraView = requested;
            else
                Log.Warn($"[aurora] 未知 --aurora-view '{auroraArgs[viewIndex + 1]}'（可选 ground|orbit|limb），已忽略");
        }

        int activityIndex = Array.IndexOf(auroraArgs, "--aurora-activity");
        if (activityIndex >= 0 && activityIndex + 1 < auroraArgs.Length &&
            double.TryParse(auroraArgs[activityIndex + 1], CultureInfo.InvariantCulture, out double requestedActivity))
            auroraActivityOverride = Math.Clamp(requestedActivity, 0.0, 1.0);

        if (auroraView is not null && auroraActivityOverride is null)
            auroraActivityOverride = 0.85;
        if (auroraView is not null)
            flightView = true;
        if (!useAurora)
            Log.Info("[aurora] --no-aurora：不提交任何极光体");
    }

    // 旧的地面接触求解器已并入 PhysicsScheduler 的局部物理世界（不再有共享的单船 bepuWorld）。

    // 是否允许用 Bepu（--no-bepu 回退到自研弹簧-阻尼，两条路径都有测试守着）。
    bool useBepu = !Environment.GetCommandLineArgs().Contains("--no-bepu");

    // --stress：相机与视图压力测试，用于逼出崩溃
    bool stress = Environment.GetCommandLineArgs().Contains("--stress");
    double flightYaw = 0.65;
    double flightPitch = 0.18;
    double flightDistance = 24.0;

    // 分离 / 切换受控船时让视角平滑滑到新船：记录上一帧相机相对新船的偏移与朝向，
    // 主循环里用 smoothstep 在 CameraGlideDuration 内从旧视角过渡到正常环绕视角。
    const double CameraGlideDuration = 0.65;
    bool cameraGlideActive = false;
    double cameraGlideStart = 0.0;
    Double3 cameraGlideEyeOffset = default;
    Double3 cameraGlideForward = Double3.UnitZ;
    Double3 cameraGlideUp = Double3.UnitY;
    ViewerCamera lastFrameCamera = default;
    Double3 lastFrameVesselWorld = default;
    bool hasLastFrameCamera = false;

    // --distance <米>：目检用的相机视距。飞行视图里覆盖环绕半径；--inspect 里覆盖到天体的距离。
    bool distanceOverridden = false;
    {
        string[] argv = Environment.GetCommandLineArgs();
        int distanceIndex = Array.IndexOf(argv, "--distance");
        if (distanceIndex >= 0 && distanceIndex + 1 < argv.Length &&
            double.TryParse(argv[distanceIndex + 1], CultureInfo.InvariantCulture, out double parsedDistance))
        {
            flightDistance = parsedDistance;
            distanceOverridden = true;
        }
    }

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
    bool pitchOverridden = false;
    {
        int pitchIndex = Array.IndexOf(Environment.GetCommandLineArgs(), "--pitch");
        if (pitchIndex >= 0 && pitchIndex + 1 < Environment.GetCommandLineArgs().Length)
        {
            flightPitch = double.Parse(Environment.GetCommandLineArgs()[pitchIndex + 1], CultureInfo.InvariantCulture);
            pitchOverridden = true;
        }
    }

    // --yaw <弧度>：绕当地垂线转相机，目检沿箭体轴（尾焰正前/正后）的视角用。
    bool yawOverridden = false;
    {
        int yawIndex = Array.IndexOf(Environment.GetCommandLineArgs(), "--yaw");
        if (yawIndex >= 0 && yawIndex + 1 < Environment.GetCommandLineArgs().Length)
        {
            flightYaw = double.Parse(Environment.GetCommandLineArgs()[yawIndex + 1], CultureInfo.InvariantCulture);
            yawOverridden = true;
        }
    }

    double simTime = 0.0;

    // --time <秒>：无人值守目检用，直接从指定的游戏时刻开始（例如 21600 = 6 小时后看天体自转相位）。
    {
        int timeIndex = Array.IndexOf(Environment.GetCommandLineArgs(), "--time");
        if (timeIndex >= 0 && timeIndex + 1 < Environment.GetCommandLineArgs().Length)
            simTime = double.Parse(Environment.GetCommandLineArgs()[timeIndex + 1], CultureInfo.InvariantCulture);
    }

    // 时间加速档位，键位对齐 KSP：, 降档 / . 升档 / / 暂停。
    // 默认 1x（正常速度），玩家自己按 . 提升。
    // 5x 单独占一挡：发动机开启时最高只允许 5x（见 EngineWarpCapIndex），
    // 旧表是 [1,10,100,...]，1x 的下一挡就是 10x，调不到 5x。
    double[] warpRates = [1.0, 5.0, 10.0, 100.0, 1.0e3, 1.0e4, 1.0e5, 1.0e6, 1.0e7];

    // 发动机开启（节点点火 / 手动推力）时允许的最高档位：warpRates 里 5x 的下标。
    // 其它硬编码挡位别写裸数字（加 5x 时全表右移过一次）。
    int engineWarpMaxIndex = EngineWarpCapIndex(warpRates);
    int warpIndex = 0;
    double timeScale = warpRates[warpIndex];

    // --warp <档位>：启动即进入指定时间加速（0=1x、1=5x … 8=1e7x）。
    // 无人值守复现"高轨道 + 时间加速"下的画面与性能问题。
    {
        string[] argv = Environment.GetCommandLineArgs();
        int warpArgIndex = Array.IndexOf(argv, "--warp");

        if (warpArgIndex >= 0 && warpArgIndex + 1 < argv.Length &&
            int.TryParse(argv[warpArgIndex + 1], CultureInfo.InvariantCulture, out int requestedWarp))
        {
            warpIndex = Math.Clamp(requestedWarp, 0, warpRates.Length - 1);
            timeScale = warpRates[warpIndex];
        }
    }

    // 预测轨道段数（含当前段）：设置页可调，默认 4；--predict <n> 方便无人值守验证。
    int predictedOrbitCount = 4;
    {
        string[] argv = Environment.GetCommandLineArgs();
        int predictIndex = Array.IndexOf(argv, "--predict");
        if (predictIndex >= 0 && predictIndex + 1 < argv.Length &&
            int.TryParse(argv[predictIndex + 1], CultureInfo.InvariantCulture, out int requestedPredict))
        {
            predictedOrbitCount = Math.Clamp(requestedPredict, 1, 8);
        }
    }

    // 升交点/降交点（AN/DN）标记开关：只控制这两个点，Ap/Pe 不受影响；默认关闭（减少低轨图上的拥挤）。
    // 设置页可开；--node-markers 为无人值守截图强制打开。
    bool showNodeMarkers = Environment.GetCommandLineArgs().Contains("--node-markers");

    bool paused = false;
    // ESC 菜单：menuOpen 期间整个仿真暂停、隐藏 HUD/面板、屏蔽游戏键位；settingsOpen 是菜单里的设置页。
    // --menu / --settings 用于无人值守截图目检（正常游玩用 ESC 打开，设置页从菜单进入）。
    string[] launchArgs = Environment.GetCommandLineArgs();
    bool menuOpen = launchArgs.Contains("--menu") || launchArgs.Contains("--settings");
    bool settingsOpen = launchArgs.Contains("--settings");
    bool settingsAudioPage = launchArgs.Contains("--settings-audio");

    // VAB（载具装配车间）：从 ESC 菜单进入，进入后冻结游戏仿真并渲染独立的 96×72×135 m 车间。
    // --vab 启动即进车间（截图/调试）；--vab-demo 预放各部件供目检；--vab-test 无人值守自检。
    bool vabDemo = launchArgs.Contains("--vab-demo");
    bool vabTest = launchArgs.Contains("--vab-test");
    bool vabMenuStart = launchArgs.Contains("--vab-menu");
    // --vab-launch-test：放好整船 → 保存 craft → 走 LAUNCH 流程切到飞行视图（无人值守验证）。
    bool vabLaunchTest = launchArgs.Contains("--vab-launch-test");
    bool vabSideDemo = launchArgs.Contains("--vab-side-demo");
    bool vabToolsTest = launchArgs.Contains("--vab-tools-test");
    // --vab-node-test：节点连接自检（倾斜 30° 节点吸附 + 子件顺着倾斜 + 节点标记截图）。
    bool vabNodeTest = launchArgs.Contains("--vab-node-test");
    // --vab-scroll-test：零件栏滚动/信息框自检（把零件列表重复几遍制造多屏，验证滚动与三列方格）。
    bool vabScrollTest = launchArgs.Contains("--vab-scroll-test");
    bool vabActive = launchArgs.Contains("--vab") || vabDemo || vabTest || vabMenuStart || vabLaunchTest || vabSideDemo
        || vabToolsTest || vabNodeTest || vabScrollTest;
    var vab = new VabSession { MenuOpen = vabMenuStart };
    // --vab-view <yaw>,<pitch>,<distance>,<focusY>：调试/截图用固定 VAB 机位（弧度/米，同 VabOrbitCamera.SetView）。
    {
        string[] vabViewArgv = Environment.GetCommandLineArgs();
        int vabViewIndex = Array.IndexOf(vabViewArgv, "--vab-view");
        if (vabViewIndex >= 0 && vabViewIndex + 1 < vabViewArgv.Length)
        {
            string[] parts = vabViewArgv[vabViewIndex + 1].Split(',');
            if (parts.Length == 4
                && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double vabYaw)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double vabPitch)
                && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double vabDistance)
                && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double vabFocusY))
            {
                vab.Camera.SetView(vabYaw, vabPitch, vabDistance, vabFocusY);
            }
        }
    }
    const string VabCraftPath = "saves/tulsat-1.craft";

    // VAB 零件栏：取零件目录全部零件（含侧向分离器）；--vab-scroll-test 时重复几遍测试滚动。
    var vabSidebarParts = new List<PartDefinition>(PartCatalog.All());
    if (vabScrollTest)
    {
        IReadOnlyList<PartDefinition> baseParts = PartCatalog.All();
        for (int repeat = 0; repeat < 2; repeat++)
            vabSidebarParts.AddRange(baseParts);
    }
    IReadOnlyList<PartDefinition> vabParts = vabSidebarParts;

    // 相机、线投影与 VAB 拾取共用的纵向视场角（弧度）。
    const double fovY = 1.0;

    ViewerCamera VabCameraNow() => ViewerCamera.FromOrbit(
        new Double3(0.0, vab.Camera.FocusY, 0.0),
        vab.Camera.Yaw, vab.Camera.Pitch, vab.Camera.Distance, fovY);

    // 鼠标是否点在已放置的部件上（VAB）：点中部件是"拿起来"，不能同时触发相机拖拽旋转。
    bool VabPointerHitsPart(double mx, double my)
    {
        if (vab.Craft.IsEmpty || vab.Craft.IsCarrying) return false;
        ViewerCamera cam = VabCameraNow();
        return TryVabMouseRay(new float2((float)mx, (float)my), cam, host.Width, host.Height, out Double3 dir)
            && vab.Craft.Raycast(cam.Eye, dir, out _, out _);
    }

    // VAB 里鼠标是否压在任何界面面板上（竖栏 / 顶栏按钮 / 建造工具条 / 分级面板 / 删除区 / 资源菜单）：
    // 在这些地方按下左键只走 UI 点击，绝不能同时拖相机。
    bool VabPointerOverUi(double mx, double my)
    {
        var pointer = new float2((float)mx, (float)my);
        float scale = host.UiScale;
        if (VabUi.IsOverSidebar(pointer.X, pointer.Y, host.Height, scale)) return true;
        if (VabUi.IsOverTopButtons(pointer, host.Width, scale)) return true;
        if (VabUi.IsOverToolbar(pointer, host.Width, host.Height, scale)) return true;
        if (VabUi.IsOverStaging(pointer, host.Width, scale, vab.Craft.GetStageGroups())) return true;
        if (vab.Craft.IsCarrying && VabUi.IsOverDeleteZone(pointer, host.Width, host.Height, scale)) return true;
        if (vab.SidebarInfoIndex >= 0 && vab.SidebarInfoIndex < vabParts.Count)
        {
            VabUi.VabPartInfoLayout info = VabUi.BuildPartInfo(
                vabParts[vab.SidebarInfoIndex], vab.SidebarInfoPos, host.Width, host.Height, scale);
            if (info.Panel.Contains(pointer)) return true;
        }

        if (vab.PartMenuIndex >= 0 && vab.PartMenuIndex < vab.Craft.Count)
        {
            VabUi.VabPartMenuLayout menu = VabUi.BuildPartMenu(
                vab.Craft, vab.PartMenuIndex, vab.PartMenuPos, host.Width, host.Height, scale);
            if (menu.Panel.Contains(pointer)) return true;
        }

        return false;
    }

    // VAB 里鼠标是否压在三轴手柄上：按下时交给手柄拖拽，相机不参与。
    bool VabPointerHitsGizmo(double mx, double my)
    {
        if (vab.Tool == VabToolMode.None || vab.Craft.IsCarrying) return false;
        ViewerCamera cam = VabCameraNow();
        return TryBuildVabGizmo(vab, vab.Craft, cam, host.Width, host.Height, out _, out _, out VabGizmoView gizmo)
            && HitVabGizmo(gizmo, new float2((float)mx, (float)my), host.UiScale) >= 0;
    }

    double lastTime = Glfw.Time;
    int lastGroundState = -1;
    bool lastInWater = false;
    bool solverIsWaterborne = false;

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
    bool stageRequested = false;
    bool shiftDown = false;
    // 宇航员操控模式（--character-control）的按键状态与控制器（首次进入飞行视图且地形就绪时创建）。
    bool charForward = false, charBack = false, charLeft = false, charRight = false, charJumpRequested = false;
    CharacterController? characterController = null;
    long characterControlLogFrame = -1;

    void ClearHeldInput()
    {
        keyPitchUp = keyPitchDown = keyYawLeft = keyYawRight = false;
        keyRollLeft = keyRollRight = keyThrottleUp = keyThrottleDown = false;
        toggleSasRequested = false;
        toggleRcsRequested = false;
        placeOnGroundRequested = false;
        stageRequested = false;
        shiftDown = false;
        charForward = charBack = charLeft = charRight = charJumpRequested = false;
    }

    void HandleKey(GlfwKey key, GlfwKeyAction action)
    {
        // 轴类按键（WASD/QE/Shift/Ctrl）要区分按下与松开；
        // **按住时 GLFW 会发 Repeat**：Repeat 必须继续视为"按住"，否则超过系统重复延迟（约 0.5 s）
        // 键状态会被置 false——SAS 稳定模式里按住方向键转一小会儿力矩突然掉光就是这个原因。
        // 其余按键只在真正的 Press 边沿触发一次，Repeat 不能重复触发开关（否则 T/M 会连发）。
        bool down = action is GlfwKeyAction.Press or GlfwKeyAction.Repeat;
        bool pressed = action == GlfwKeyAction.Press;
        bool released = action == GlfwKeyAction.Release;

        if (key is GlfwKey.LeftShift or GlfwKey.RightShift)
            shiftDown = down;

        // VAB 模式只响应 ESC（依次退出：定中心拾取 → 工具 → 携带 → VAB 菜单）；其它键不驱动飞行器。
        if (vabActive)
        {
            if (pressed && key == GlfwKey.Escape)
            {
                if (vab.SidebarInfoIndex >= 0)
                {
                    vab.CloseSidebarInfo();
                }
                else if (vab.PickCenterMode)
                {
                    vab.PickCenterMode = false;
                    vab.Status = "Center pick cancelled";
                }
                else if (vab.Craft.IsCarrying)
                {
                    vab.CancelCarry();
                    vab.ClosePartMenu();
                    Log.Info("[vab] carry cancelled");
                }
                else if (vab.Tool != VabToolMode.None)
                {
                    vab.Tool = VabToolMode.None;
                    vab.GizmoAxis = -1;
                    vab.GizmoHasPivot = false;
                    vab.Craft.ClearSelection();
                }
                else
                {
                    vab.MenuOpen = !vab.MenuOpen;
                    vab.CancelCarry();
                    vab.ClosePartMenu();
                    Log.Info(vab.MenuOpen ? "[vab] menu open" : "[vab] menu closed");
                }
            }
            else if (pressed && !vab.MenuOpen && !vab.Craft.IsCarrying
                && key is GlfwKey.Number1 or GlfwKey.Number2)
            {
                // 快捷键：1 = MOVE 工具，2 = ROTATE 工具（再按一次同键关闭，与点按钮一致）。
                VabToolMode desired = key == GlfwKey.Number1 ? VabToolMode.Move : VabToolMode.Rotate;
                vab.Tool = vab.Tool == desired ? VabToolMode.None : desired;
                vab.GizmoAxis = -1;
                vab.GizmoHasPivot = false;
                vab.Craft.ClearSelection();
                vab.ClosePartMenu();
                vab.CloseSidebarInfo();
                vab.Status = $"Tool: {vab.Tool}";
                Log.Info($"[vab] hotkey {key} tool={vab.Tool}");
            }

            return;
        }

        // ESC 是菜单键，不再直接退出游戏：菜单/设置页里返回上一层，主界面里呼出暂停菜单。
        if (pressed && key == GlfwKey.Escape)
        {
            if (menuOpen && settingsOpen)
            {
                settingsOpen = false;
            }
            else if (menuOpen)
            {
                menuOpen = false;
                settingsOpen = false;
                paused = false;
                Log.Info("[menu] closed -> resume");
            }
            else
            {
                menuOpen = true;
                settingsOpen = false;
                ClearHeldInput();
                Log.Info("[menu] open -> paused");
            }

            return;
        }

        // `/` 暂停时间（不呼出菜单）：暂停时冻结姿态、油门/发动机、SAS/RCS 等全部飞船操纵，
        // 并且屏蔽游戏键位（WASD/Shift/Ctrl/Z/X/T/R/G），只保留镜头/视图切换。
        if (pressed && key == GlfwKey.Slash)
        {
            paused = !paused;
            if (paused) ClearHeldInput();
            Log.Info(paused ? "[pause] paused" : "[pause] resumed");
            return;
        }

        // 菜单打开时屏蔽所有游戏内输入，避免在暂停界面里误触快捷键/操作飞船。
        if (menuOpen) return;

        // `/` 暂停期间只允许切换镜头/视图/焦点/时间挡位；飞船操纵键全部丢弃。
        // 姿态由主循环的 StepAttitude 门控，这里还要挡住油门、SAS/RCS 开关和放置键，
        // 否则暂停时仍能改 Control.Throttle → SyncTo 会直接点着发动机。
        if (paused)
        {
            if (pressed)
            {
                switch (key)
                {
                    case GlfwKey.F:
                        if (!flightView) trackVessel = !trackVessel;
                        break;
                    case GlfwKey.M:
                        flightView = !flightView;
                        break;
                    case GlfwKey.C:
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
                    case GlfwKey.Comma:
                        warpIndex = Math.Max(0, warpIndex - 1);
                        timeScale = warpRates[warpIndex];
                        break;
                    case GlfwKey.Period:
                        warpIndex = Math.Min(warpRates.Length - 1, warpIndex + 1);
                        timeScale = warpRates[warpIndex];
                        break;
                }
            }

            return;
        }

        // 宇航员操控模式：WASD 驱动角色行走（不再操舵飞船），空格触发跳跃，Shift 奔跑（shiftDown 已在上面更新）。
        if (characterControl)
        {
            switch (key)
            {
                case GlfwKey.W: charForward = down; return;
                case GlfwKey.S: charBack = down; return;
                case GlfwKey.A: charLeft = down; return;
                case GlfwKey.D: charRight = down; return;
                case GlfwKey.Space:
                    if (pressed) charJumpRequested = true;
                    return;
            }
        }

        switch (key)
        {
            // 俯仰键位与飞行习惯一致：W（推杆）= 低头（Control.Pitch = −1，朝腹部 −Z 转）；
            // S（拉杆）= 抬头（+1，朝背部 +Z 转）。
            // 之前把 W 写成 +Pitch：从发射台竖直姿态按 W 会朝背部倒扣过去，水平时背朝下/腹朝上
            // （导航球蓝在下橙在上），与飞机"推杆低头后腹下背上"相反。
            case GlfwKey.W: keyPitchDown = down; return;
            case GlfwKey.S: keyPitchUp = down; return;
            case GlfwKey.A: keyYawLeft = down; return;
            case GlfwKey.D: keyYawRight = down; return;
            case GlfwKey.Q: keyRollLeft = down; return;
            case GlfwKey.E: keyRollRight = down; return;
            case GlfwKey.LeftShift: keyThrottleUp = down; return;
            case GlfwKey.LeftControl: keyThrottleDown = down; return;
        }

        if (released) return;
        if (!pressed) return;

        switch (key)
        {
            case GlfwKey.Comma:
                warpIndex = Math.Max(0, warpIndex - 1);
                timeScale = warpRates[warpIndex];
                break;

            case GlfwKey.Period:
                warpIndex = Math.Min(warpRates.Length - 1, warpIndex + 1);
                timeScale = warpRates[warpIndex];
                break;

            case GlfwKey.F:
                // 地图视图镜头跟踪航天器（飞行视图本来就绕飞船，由 C 切自由/追尾）。
                if (!flightView)
                    trackVessel = !trackVessel;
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

            case GlfwKey.Space:
                // KSP 同款：空格触发下一分级（发动机启动 / 分离环启动）。之前空格没有绑定。
                stageRequested = true;
                break;
        }
    }

    host.Window.OnKey += (_, key, _, action, _) => HandleKey(key, action);

    host.Window.OnMouseButton += (_, button, action, _) =>
    {
        if (vabActive)
        {
            if (button == GlfwMouseButton.Left)
            {
                if (action == GlfwButtonAction.Press)
                {
                    // 只有按在空白画布上才开始拖相机：UI 面板、三轴手柄、已放部件、携带中、菜单打开都不转视角。
                    dragging = !vab.MenuOpen && !vab.Craft.IsCarrying
                        && !VabPointerOverUi(lastX, lastY)
                        && !VabPointerHitsGizmo(lastX, lastY)
                        && !VabPointerHitsPart(lastX, lastY);
                }
                else if (action == GlfwButtonAction.Release)
                {
                    dragging = false;
                }
            }

            return;
        }

        if (menuOpen)
        {
            dragging = false;
            return;
        }

        if (button == GlfwMouseButton.Left)
            dragging = action == GlfwButtonAction.Press;
    };

    host.Window.OnCursorPos += (_, pos) =>
    {
        if (vabActive)
        {
            // VAB：拖动空白处绕房间中心竖轴旋转；拿着部件、拖三轴手柄、菜单打开时不转镜头。
            if (dragging && !vab.MenuOpen && !vab.Craft.IsCarrying && vab.GizmoAxis < 0)
                vab.Camera.Orbit(pos.X - lastX, pos.Y - lastY);

            lastX = pos.X;
            lastY = pos.Y;
            return;
        }

        if (menuOpen)
        {
            lastX = pos.X;
            lastY = pos.Y;
            return;
        }

        // ImGui 捕获鼠标时（拖面板、拉滚动条）不要同时转相机
        if (dragging && !ImGui.GetIO().WantCaptureMouse)
        {
            if (characterControl && characterController is not null)
            {
                characterController.Orbit(pos.X - lastX, pos.Y - lastY);
            }
            else if (flightView)
            {
                flightYaw -= (pos.X - lastX) * 0.006;
                flightPitch = Math.Clamp(flightPitch + (pos.Y - lastY) * 0.006, -1.45, 1.45);
            }
            else
            {
                yaw -= (pos.X - lastX) * 0.006;
                pitch = Math.Clamp(pitch + (pos.Y - lastY) * 0.006, MapPitchMin, MapPitchMax);
            }
        }
        lastX = pos.X;
        lastY = pos.Y;
    };

    host.Window.OnScroll += (_, offset) =>
    {
        if (vabActive)
        {
            // VAB：滚轮上下移动镜头；Shift+滚轮拉近/拉远；在零件栏上滚动则滚动零件列表（3 个一行）。
            if (vab.MenuOpen) return;
            if (VabUi.IsOverSidebar((float)lastX, (float)lastY, host.Height, host.UiScale))
            {
                int delta = offset.Y > 0 ? -1 : offset.Y < 0 ? 1 : 0;
                if (delta != 0)
                {
                    vab.SidebarScrollRow = VabUi.ClampSidebarScroll(
                        vab.SidebarScrollRow + delta, vabParts.Count, host.Height, host.UiScale);
                }

                return;
            }

            if (shiftDown)
                vab.Camera.Zoom(offset.Y);
            else
                vab.Camera.Elevate(offset.Y);

            return;
        }

        if (menuOpen || ImGui.GetIO().WantCaptureMouse) return;

        if (characterControl && characterController is not null)
        {
            characterController.Zoom(offset.Y);
        }
        else if (flightView)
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
    // 默认停在日照面：当前世界轴下日下方向约在 +Z 侧，平近点角 270° 的径向与太阳夹角约 14°
    // （180° 是夜面：天空会按真实散射给出星空与晨昏线，不是缺省展示的白天视角）。
    double orbitMeanAnomaly = 1.5 * Math.PI;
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
    VesselAssembly? fleetCraftAssembly = null;
    {
        string[] argv = Environment.GetCommandLineArgs();
        bool craftProvided = false;
        int craftIndex = Array.IndexOf(argv, "--craft");
        if (craftIndex >= 0 && craftIndex + 1 < argv.Length)
        {
            string craftPath = argv[craftIndex + 1];
            assembly = VesselCraftFile.LoadAssembly(craftPath);
            craftProvided = true;
            Console.WriteLine($"[craft] 已加载 {craftPath}：{assembly.Parts.Count} 个部件，干重 {assembly.DryMass:F0} kg");
            Log.Info($"[craft] loaded {craftPath} parts={assembly.Parts.Count} mass={assembly.DryMass:F0}kg");
        }

        // --fleet-craft <文件>：把场景里的航天器初始载具改为保存的 craft。
        //   只给 --fleet-craft：两艘船（Tulsat-1 与 Tunar Relay）都用该存档；
        //   同时给 --craft 与 --fleet-craft：主船用 --craft、Tunar Relay 用 --fleet-craft（不同载具）。
        int fleetCraftIndex = Array.IndexOf(argv, "--fleet-craft");
        if (fleetCraftIndex >= 0 && fleetCraftIndex + 1 < argv.Length)
        {
            string fleetCraftPath = argv[fleetCraftIndex + 1];
            fleetCraftAssembly = VesselCraftFile.LoadAssembly(fleetCraftPath);
            if (!craftProvided)
                assembly = fleetCraftAssembly;
            Console.WriteLine($"[craft] 舰队已加载 {fleetCraftPath}：{fleetCraftAssembly.Parts.Count} 个部件，干重 {fleetCraftAssembly.DryMass:F0} kg");
            Log.Info($"[craft] fleet loaded {fleetCraftPath} parts={fleetCraftAssembly.Parts.Count} mass={fleetCraftAssembly.DryMass:F0}kg");
        }
    }

    var vessel = new Vessel(
        id: "tulsat-1",
        displayName: "Tulsat-1",
        body: homeBody,
        orbit: new Orbit(
            new OrbitalElements(homeBody.Radius + orbitAltitude, 0.0, orbitInclination, 0.0, 0.0, orbitMeanAnomaly),
            homeBody.GravitationalParameter),
        assembly: assembly,
        propellantMass: assembly.PropellantCapacity,
        staging: VesselStaging.FromAssembly(assembly));

    var ui = new ViewerState();

    // ── 姿态物理 ────────────────────────────────────────────
    // 默认开启；--no-attitude 回到"推力直接沿节点方向"的旧行为（排查用）。
    vessel.AttitudePhysicsEnabled = !Environment.GetCommandLineArgs().Contains("--no-attitude");
    vessel.Control.RcsEnabled = true;
    // 按火箭外形计算升力/阻力/压心力矩（FAR 风格轴对称体模型）；真空中自动零力。
    vessel.Aerodynamics = ShapeAerodynamics.Instance;

    // 初始姿态：船头朝当前速度方向（背朝天顶，导航球地平线水平）。
    // 不这么做的话，第一次点火前要先转 90°，玩家一上来就看见火箭横着飞。
    vessel.AlignThrustAxis(vessel.Orbit.StateAt(simTime).Velocity.Normalized);

    // ── 多航天器（分级的前置）──
    // 场景里同时存在多艘船：全部按同一 simTime 推进轨道，但**同一时刻只有一艘受控**
    // （键盘/油门/SAS/时间加速只作用于 activeMember 的船）。第二艘放在 Tunar 120 km 圆轨道上，
    // 地图视图可点击它的标记弹出菜单并选择 Control 切换受控船。
    CelestialBody tunarBody = system.Require("tunar");
    // Tunar Relay 的初始装配体：--fleet-craft 指定时用该存档；
    // 否则在接近/碰撞调试场景下复用主船装配体（配 --craft 即可测复杂侧贴载具互撞）；
    // 其余情况用默认 4 件载具。
    VesselAssembly tunarAssembly = fleetCraftAssembly
        ?? ((collisionTest || fleetCloseDistance is not null) ? assembly : VesselAssembly.Default());
    double tunarProbeAltitude = 120_000.0;
    var tunarProbeOrbit = new Orbit(
        new OrbitalElements(
            tunarBody.Radius + tunarProbeAltitude,
            0.0,
            0.25,
            0.4,
            0.0,
            0.6),
        tunarBody.GravitationalParameter);
    var tunarProbe = new Vessel(
        id: "tunar-1",
        displayName: "Tunar Relay",
        body: tunarBody,
        orbit: tunarProbeOrbit,
        assembly: tunarAssembly,
        propellantMass: tunarAssembly.PropellantCapacity,
        staging: VesselStaging.FromAssembly(tunarAssembly));
    tunarProbe.AttitudePhysicsEnabled = !Environment.GetCommandLineArgs().Contains("--no-attitude");
    tunarProbe.Control.RcsEnabled = true;
    tunarProbe.Aerodynamics = ShapeAerodynamics.Instance;
    tunarProbe.AlignThrustAxis(tunarProbeOrbit.StateAt(simTime).Velocity.Normalized);

    var fleet = new List<FleetMember>
    {
        new("tulsat-1", vessel, assembly),
        new("tunar-1", tunarProbe, tunarAssembly),
    };
    FleetMember activeMember = fleet[0];

    // 统一物理调度器（docs/physics/0002）：物理气泡内的船都放进同一个 Bepu 多刚体世界自由碰撞，
    // 气泡外的船按解析轨道/冻结位姿零成本待着；进入靠预测（接触之前就物化），不靠"碰到才启动"。
    PhysicsScheduler physics = new PhysicsScheduler(
        system,
        body => terrainSurfaces.TryGetValue(body.Id, out TerrainSurface? registeredSurface) ? registeredSurface : null,
        spaceCenterColliders,
        log: message => Log.Info(message));
    foreach (FleetMember registered in fleet)
        physics.Register(registered.Vessel);
    physics.SetActive(vessel);
    Log.Info($"[fleet] vessels={fleet.Count} active={activeMember.Id} " +
             $"parts={assembly.Parts.Count}/{tunarAssembly.Parts.Count} " +
             $"tunar-1 body={tunarProbe.Body.Id} altitude={tunarProbe.SurfaceAltitudeAt(simTime) / 1000.0:F1}km " +
             $"a={tunarProbe.Orbit.Elements.SemiMajorAxis / 1000.0:F1}km");

    // 接近/碰撞场景：把 Tunar Relay 摆到 Tulsat-1 附近的同一轨道上。
    //   --fleet-close <米>：径向偏开指定距离、同速度（保持相对静止，目检两船同屏渲染）；
    //   --collision-test ：正后方 20 m、多 6 m/s 顺行速度，约 1.1 s 后以船头/船尾相撞。
    if (collisionTest || fleetCloseDistance is not null)
    {
        OrbitState baseState = vessel.Orbit.StateAt(simTime);
        Double3 prograde = baseState.Velocity.Normalized;
        Double3 radial = baseState.Position.Normalized;
        Double3 offset;
        Double3 velocity;

        if (collisionTestSide)
        {
            // 侧向接近：沿船体 +X（侧贴助推器所在的径向）平移到一个"只有外侧侧挂件会碰到、
            // 芯级之间仍有明显间隙"的距离，以 3 m/s 横向靠拢。
            // 逐零件碰撞箱会只在侧挂储箱/发动机处产生接触，而不是整船包络先撞上。
            Quat orientation = vessel.Attitude.Orientation;
            Double3 lateral = orientation.Rotate(Double3.UnitX);
            double maxRadial = 0.0;
            Double3 com = vessel.CenterOfMassLocal;
            foreach (PartInstance instance in assembly.Parts)
            {
                PartDefinition definition = instance.Definition;
                double dx = instance.OffsetX - com.X;
                double dz = instance.OffsetZ - com.Z;
                double partRadius = Math.Max(definition.Diameter, definition.TopDiameter) * 0.5;
                maxRadial = Math.Max(maxRadial, Math.Sqrt((dx * dx) + (dz * dz)) + partRadius);
            }

            double lateralOffset = (2.0 * maxRadial) + 2.0;
            offset = lateral * lateralOffset;
            velocity = baseState.Velocity + (-lateral * 3.0);
        }
        else if (collisionTest)
        {
            // 轴向接近：按装配体真实轴向长度留出 8 m 间隙，避免长载具一开始就深穿透。
            double minBottom = double.PositiveInfinity;
            double maxTop = double.NegativeInfinity;
            foreach (PartInstance instance in assembly.Parts)
            {
                minBottom = Math.Min(minBottom, instance.BaseOffset);
                maxTop = Math.Max(maxTop, instance.BaseOffset + instance.Definition.Length);
            }

            double comY = vessel.CenterOfMassLocal.Y;
            double probeComY = tunarProbe.CenterOfMassLocal.Y;
            double axialDistance = (comY - minBottom) + (maxTop - probeComY) + 8.0;
            offset = -prograde * axialDistance;
            velocity = baseState.Velocity + prograde * 6.0;
        }
        else
        {
            offset = radial * (fleetCloseDistance ?? 40.0);
            velocity = baseState.Velocity;
        }

        tunarProbe.SetOrbitStateForTest(homeBody, simTime, baseState.Position + offset, velocity);
        tunarProbe.AlignThrustAxis(prograde);
        collisionInitialVelocityA = vessel.VelocityAt(simTime);
        collisionInitialVelocityB = tunarProbe.VelocityAt(simTime);
        collisionInitialRelativeSpeed = (collisionInitialVelocityB - collisionInitialVelocityA).Length;
        double scenarioGap = VesselCollisionProximity.PartGap(vessel, tunarProbe, simTime);
        double contactCenterDistance = (vessel.WorldPositionAt(simTime) - tunarProbe.WorldPositionAt(simTime)).Length;
        Log.Info($"[fleet] scenario={(collisionTest ? "collision" : "close")} " +
                 $"probeBody={tunarProbe.Body.Id} parts={tunarAssembly.Parts.Count} offset={offset.Length:F1}m " +
                 $"centerDist={contactCenterDistance:F2}m broadGap={scenarioGap:F2}m " +
                 $"relSpeed={(tunarProbe.VelocityAt(simTime) - vessel.VelocityAt(simTime)).Length:F2}m/s");
    }

    // 发动机工作期间（节点点火 / 手动推力）最高 5x，并**把选择的挡位本身写回 5x**：
    // 只做局部限速会让 timeScale 停在旧高挡（例如 1e5x），屏幕显示 1e5x、实际按 1x 跑；
    // 发动机一关，局部限速撤掉，瞬间跳到 1e5x，把后续滑行/测试直接冲过去。
    // 写回之后：显示 = 实际 = 关机后停住的值（5x），不会再弹回旧高挡。
    // 幂等；每帧推进前后各调一次——点火可能就在 SyncTo 里开始，只调帧首会有一帧显示没收紧。
    void ClampEngineWarp()
    {
        if (vessel.IsBurning && warpIndex > engineWarpMaxIndex)
        {
            warpIndex = engineWarpMaxIndex;
            timeScale = warpRates[warpIndex];
        }
    }

    // ── 命令行自检 ──────────────────────────────────────────
    // --demo：启动即规划一次 Tulth → Tunar 转移并执行点火。
    // 存在的理由不是"演示"，是"能无人值守地验证交互链路"——
    // 面板按钮我点不了，但规划、点火、跨 SOI、捕获这一串必须有办法自动跑一遍。
    bool demo = Environment.GetCommandLineArgs().Contains("--demo");
    double nextDemoLog = 0.0;
    double nextReentryLog = 0.0;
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
            warpIndex = 6;   // 1e5x：飞到节点前 2 分钟，由限挡逻辑降到对准挡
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

    // ── 渲染宿主已就位 ──────────────────────────────────────
    // 旧的 Vulkan 初始化（instance / device / VMA / 交换链 / 渲染通道 / 五条管线 / 描述符集 /
    // 顶点与地形缓冲 / 截图回读缓冲）整段删掉了。那些现在全部由 TSP.Render 拥有，
    // RenderHost 只负责把窗口、渲染器与 ImGui 后端装到一起。
    // 这里往下只剩"把 Core 的状态提取成 Scene"所需的数据准备。

    // ── 地表数据已在渲染宿主之前加载 ──────────────────────
    // 当前渲染/碰撞用的天体。启动时就是飞船所在天体，之后随 SOI 切换更新（见主循环）。
    CelestialBody terrainBody = vessel.Body;
    TerrainSurface terrainSurface = terrainSurfaces[terrainBody.Id];

    vessel.AttachSurface(terrainSurface);

    if (reentryMode)
    {
        // 从默认阳面轨道位置取一个径向，构造 76 km 高度、5.0 km/s、-8° 航迹角的下坠初态。
        Double3 radial = vessel.Orbit.StateAt(simTime).Position.Normalized;
        Double3 tangent = Double3.Cross(new Double3(0.0, 1.0, 0.0), radial).Normalized;
        // Tulth 半径仅 2914 km、环绕速度约 3.5 km/s、逃逸速度约 5.1 km/s：
        // 76 km / 5.0 km/s（月球返回量级）/ -8° 航迹角能完整走一遍再入又不会一步跳过加热段。
        double entryAltitude = 76_000.0;
        double entrySpeed = 5_000.0;
        double flightPath = -8.0 * Math.PI / 180.0;
        // --reentry-fpa <度>：进入大气的航迹角（负数 = 下坠；-3 浅再入、-8 默认、-20 陡再入），用于按角度测特效。
        if (Environment.GetCommandLineArgs().Contains("--reentry-fpa"))
        {
            string[] fpaArgs = Environment.GetCommandLineArgs();
            int fpaIndex = Array.IndexOf(fpaArgs, "--reentry-fpa");
            if (fpaIndex >= 0 && fpaIndex + 1 < fpaArgs.Length &&
                double.TryParse(fpaArgs[fpaIndex + 1], CultureInfo.InvariantCulture, out double fpaDegrees))
                flightPath = fpaDegrees * Math.PI / 180.0;
        }
        Double3 position = radial * (homeBody.Radius + entryAltitude);
        Double3 velocity = ((tangent * Math.Cos(flightPath)) + (radial * Math.Sin(flightPath))) * entrySpeed;
        Double3 noseDir = velocity.Normalized;
        Double3 rightDir = Double3.Cross(radial, noseDir).Normalized;
        // --reentry-tilt <度>：初始姿态相对速度方向仰/偏转一个攻角（配合 --no-attitude 验证激波场随姿态旋转）。
        if (Environment.GetCommandLineArgs().Contains("--reentry-tilt"))
        {
            string[] reentryArgs = Environment.GetCommandLineArgs();
            int tiltIndex = Array.IndexOf(reentryArgs, "--reentry-tilt");
            if (tiltIndex >= 0 && tiltIndex + 1 < reentryArgs.Length &&
                double.TryParse(reentryArgs[tiltIndex + 1], CultureInfo.InvariantCulture, out double tiltDegrees))
            {
                double tilt = tiltDegrees * Math.PI / 180.0;
                noseDir = (noseDir * Math.Cos(tilt)) + (rightDir * Math.Sin(tilt));
                rightDir = (rightDir - (noseDir * Double3.Dot(rightDir, noseDir))).Normalized;
            }
        }
        vessel.SetStateForTest(position, velocity, AttitudeState.PointingAlong(noseDir, rightDir).Orientation);
        Log.Info($"[reentry] init alt={entryAltitude / 1000.0:F1}km speed={entrySpeed:F0}m/s fpa={flightPath * 180.0 / Math.PI:F1}deg");
    }

    // （旧的 RebuildSolverInBodyFrame 已删除：体固连系的换算现在由 PhysicsScheduler / LocalPhysicsWorld 负责。）

    if (startOnGround)
    {
        // 放到"阳面"：从 Tulth 指向太阳的方向就是当地正午点。
        // 再从正午点向外螺旋搜索陆地——正午点可能正好是海面，
        // 那样飞船会停在水下地形上，看起来像穿模。
        Double3 towardSun = (system.Root.AbsolutePositionAt(simTime) - terrainBody.AbsolutePositionAt(simTime)).Normalized;
        // 地形在体固连系里：把太阳方向转进去找"体固连地表上的阳面陆地"，再转回世界方向放置。
        Double3 towardSunBody = terrainBody.DirectionToBody(towardSun, simTime);
        Double3 seaTangentBody = default;
        Double3 landingSpotBody;
        bool spawnOnSpaceCenterPad = false;
        if (seasideStart)
        {
            landingSpotBody = FindSeasideLandingSpot(terrainSurface, towardSunBody, out seaTangentBody);
        }
        else if (auroraView == "ground")
        {
            double spotNow = AuroraViewPhaseSeconds;
            double spotActivity = auroraActivityOverride ?? AuroraActivity.Evaluate(spotNow, terrainBody.Aurora);
            landingSpotBody = FindAuroraGroundSpot(
                terrainSurface, towardSunBody, terrainBody.Aurora,
                cloudWeatherForSite.TryGetValue(terrainBody.Id, out CloudWeatherTexture? siteWeather) ? siteWeather : null,
                spotNow, spotActivity);
            auroraGroundSiteBody = landingSpotBody;
            auroraGroundSiteValid = true;
        }
        else if (useBepu && terrainBody.Id == TSP.Core.World.SpaceCenterSite.BodyId && spaceCenterModules is not null)
        {
            // 默认出生点改到航天中心 0 号发射台的发射台中心（场地原点 = 台心，台面比地形高 10 m + 台座 1.5 m）。
            landingSpotBody = TSP.Core.World.SpaceCenterSite.AnchorDirection;
            spawnOnSpaceCenterPad = true;
        }
        else
        {
            landingSpotBody = FindSunlitLandingSpot(terrainSurface, towardSunBody);
        }
        Double3 landingDirection = terrainBody.DirectionToWorld(landingSpotBody, simTime);

        if (seasideStart && !yawOverridden)
        {
            // 开场机位：相机站到海的对侧（陆地上），朝火箭看过去，海在船后面——一进游戏就看到海岸线。
            // 与飞行视图的 yaw 约定一致（自由环绕：reference = +Z 投影到水平面，side = up × reference，
            // 相机偏移方向 = reference·cos(yaw) + side·sin(yaw)）。
            Double3 seaWorld = terrainBody.DirectionToWorld(seaTangentBody, simTime);
            Double3 upAxis = landingDirection.Normalized;
            Double3 reference = Double3.UnitZ - upAxis * Double3.Dot(Double3.UnitZ, upAxis);
            if (reference.LengthSquared < 1e-12)
                reference = Double3.UnitX - upAxis * Double3.Dot(Double3.UnitX, upAxis);
            reference = reference.Normalized;
            Double3 side = Double3.Cross(upAxis, reference).Normalized;
            Double3 awayFromSea = -seaWorld;
            awayFromSea = awayFromSea - upAxis * Double3.Dot(awayFromSea, upAxis);
            if (awayFromSea.LengthSquared > 1e-12)
            {
                awayFromSea = awayFromSea.Normalized;
                // 略偏一点：海岸线斜着穿过画面，海在船的一侧而不是正对镜头一条横线。
                flightYaw = Math.Atan2(Double3.Dot(awayFromSea, side), Double3.Dot(awayFromSea, reference)) + 0.45;
                // 火箭只有 13 m 高、沙滩离海面不到 1 m：默认 24 m / 0.18 的贴地机位里海面只在地平线附近占很窄。
                // 把机位抬高拉远一点，海面/海岸线才进得了画面（--pitch / --distance 仍可覆盖）。
                if (!pitchOverridden)
                    flightPitch = 0.42;
                if (!distanceOverridden)
                    flightDistance = 85.0;
                Log.Info($"[ground] 海边落点：elev={terrainSurface.ElevationFromHeight(terrainSurface.RawHeightAt(landingSpotBody)):F1} m " +
                         $"yaw={flightYaw:F2} pitch={flightPitch:F2} distance={flightDistance:F0} m");
            }
        }

        vessel.PlaceOnSurface(terrainSurface, landingDirection, simTime);

        if (spawnOnSpaceCenterPad)
        {
            double lift = TSP.Core.World.SpaceCenterSite.DefaultSpawnLiftMeters;
            vessel.RaiseOnSurface(landingDirection, lift);
            Log.Info($"[ground] 航天中心发射台出生：0 号发射台中心，抬高 {lift:F1} m（台面 10 + 洞口罩栅 0.08）站上发射台栅格");
        }

        if (double.IsFinite(sideVelocity) && Math.Abs(sideVelocity) > 0.0)
        {
            // 沿地表切向给初速。方向取"径向 × +Y"，极点处退化时换 +Z。
            Double3 tangent = Double3.Cross(landingDirection, Double3.UnitY);
            if (tangent.LengthSquared < 1e-8)
                tangent = Double3.Cross(landingDirection, Double3.UnitZ);

            vessel.SetSurfaceVelocity(tangent.Normalized * sideVelocity);
        }

        Log.Info($"[ground] 已放置（{(seasideStart ? "海边" : "阳面")}）：alt={vessel.SurfaceAltitude:F2} m " +
                 $"body={vessel.Body.Id} landed={vessel.IsOnSurface} " +
                 $"sunAngle={Math.Acos(Math.Clamp(Double3.Dot(landingDirection, towardSun), -1.0, 1.0)) * 180.0 / Math.PI:F1}°");

        // ── 地面物理交给统一的局部物理世界 ──
        // 出生点在物理气泡内：立刻物化成刚体（发射台/地面本来就是建筑/地形碰撞体的一部分，
        // 不靠假锁位姿，接触由世界里的真实碰撞体给出）。
        if (useBepu)
        {
            bool promoted = physics.PromoteNow(vessel, simTime);
            LocalPhysicsWorld? world = physics.WorldOf(vessel);
            Log.Info($"[ground] 物理世界：{(promoted ? "已物化" : "物化失败")}（" +
                     $"{(vessel.InPhysicsWorld ? "逐零件复合凸体" : "未入世界")}，" +
                     $"湿质心 {vessel.CenterOfMassHeight:F2} m，" +
                     $"地形瓦片 {world?.ActiveTileCount ?? 0} 块 / 建筑静态体 {world?.ActiveStructureCount ?? 0}）");
        }
        else
        {
            Log.Info("[ground] 接触求解器：自研弹簧-阻尼（--no-bepu）");
        }
    }

    if (splashTest)
    {
        // Diagnostic drop: start the default rocket 25 m above open ocean, co-rotating with the planet, so
        // the splashdown / buoyancy path can be inspected with --shot / --shot-frame.
        Double3 oceanBody = default;
        double bestRaw = 1.0;
        Double3 towardSunForTest = (system.Root.AbsolutePositionAt(simTime) - terrainBody.AbsolutePositionAt(simTime)).Normalized;
        Double3 towardSunBodyForTest = terrainBody.DirectionToBody(towardSunForTest, simTime);
        for (int iy = 1; iy < 48; iy++)
        {
            for (int ix = 1; ix < 96; ix++)
            {
                double u = (double)ix / 96.0;
                double v = (double)iy / 48.0;
                Double3 d = TerrainSurface.FromUv(u, v);
                if (Math.Abs(d.Y) > 0.7) continue;
                if (Double3.Dot(d, towardSunBodyForTest) < 0.35) continue;
                double raw = terrainSurface.HeightMap.SampleGray((float)u, (float)v);
                if (raw < bestRaw)
                {
                    bestRaw = raw;
                    oceanBody = d;
                }
            }
        }
        if (bestRaw < terrainSurface.SeaLevel)
        {
            Double3 oceanWorld = terrainBody.DirectionToWorld(oceanBody, simTime);
            Double3 dropPos = oceanWorld * (terrainSurface.MeanRadius + 25.0);
            Quat dropOrientation = Quat.FromToRotation(Double3.UnitY, oceanWorld);
            vessel.AttachSurface(terrainSurface);
            vessel.SetStateForTest(dropPos, vessel.Body.SurfaceVelocityAt(dropPos), dropOrientation);
            Log.Info($"[water-test] drop above ocean raw={bestRaw:F3} alt=25m");
        }
    }

    // ── 极光目检固定机位（--aurora-view ground|orbit|limb）：不跟飞船、不带火箭，相机随天体体固连固定在预设位置 ──
    // （机位在每帧按当前 simTime 的体固连方向重建：行星自转时镜头贴着同一块地面/同一条夜侧子午线，不会漂走。）
    bool auroraViewActive = auroraView is not null && useAurora;
    if (auroraViewActive)
    {
        CloudWeatherTexture? siteWeather = cloudWeatherForSite.TryGetValue(terrainBody.Id, out CloudWeatherTexture? foundWeather) ? foundWeather : null;
        if (auroraView == "ground" && !auroraGroundSiteValid)
        {
            double spotNow = AuroraViewPhaseSeconds;
            double spotActivity = auroraActivityOverride ?? AuroraActivity.Evaluate(spotNow, terrainBody.Aurora);
            Double3 towardSunNow = (system.Root.AbsolutePositionAt(simTime) - terrainBody.AbsolutePositionAt(simTime)).Normalized;
            auroraGroundSiteBody = FindAuroraGroundSpot(
                terrainSurface, terrainBody.DirectionToBody(towardSunNow, simTime), terrainBody.Aurora, siteWeather, spotNow, spotActivity);
            auroraGroundSiteValid = true;
        }
        ViewerCamera preview = ComputeAuroraCamera(auroraView!, system, terrainBody, terrainSurface, simTime, fovY, siteWeather, auroraGroundSiteBody);
        double cameraAltitude = (preview.Eye - terrainBody.AbsolutePositionAt(simTime)).Length - terrainSurface.MeanRadius;
        Log.Info($"[aurora] view={auroraView} 固定机位：alt={cameraAltitude / 1000.0:F1} km, " +
                 $"activityOverride={auroraActivityOverride:0.00}（火箭不渲染）");
    }

    var terrainLodSettings = new TerrainLodSettings
    {
        // 14：向 KSP PQS 看齐——贴近观察者的地形细分得更密。9 级（8.9 km 块、559 m 顶点间距）时俯视海岸是折线尖角；
        // 12 级（1.1 km 块、70 m）圆滑但仍粗；14 级顶点间距 ~17.5 m，海岸线、浅滩剖面直接由高度图双线性等值线切成细曲线。
        // 高处仍由 SplitRatio=0.35 控制，只有相机附近 1–2 圈细分到 13–14 级（贴地 leaves≈978 / 35 万顶点，select≈19 ms；16 级会到 30–40 ms）。
        MaxDepth = 14,
        // 0.35：低轨 200 km 时细分到约 2 km 的三角形。
        // 1.5 是"轨道视角够用"，但贴地看是一块平板。
        SplitRatio = 0.35,
        // 低画质每块 8 段（顶点数约 1/3），贴地时三角形约粗一倍，换来首帧与移动视角更轻的 patch 生成/上传。
        PatchResolution = lowQuality ? 8 : 16,
        SkirtFraction = 0.03,   // 上限；实际按每块的矢高收窄，见 TerrainPatchMesh
        MaxLeaves = 2048,

        // 地平线剔除多留 2.9°：贴边界的 patch 不会因为一帧的视点变化整块消失，
        // 这是"少量闪烁"的另一个来源。
        HorizonMargin = 0.05,
    };

    // 每个 patch 的连接方式都一样：索引表由 RenderExtract 按分辨率建一次并常驻。
    // 这里只留顶点数，用来预分配暂存区——缓存命中时把缓存里的顶点拷进来。
    int terrainPatchVertexCount = TerrainPatchMesh.VertexCount(terrainLodSettings.PatchResolution);

    // 顶点暂存区与 LOD 结果都放在循环外：
    // 每帧几百个 patch 各要一份暂存区，在循环里分配就是每帧几十万次托管分配，
    // GC 会把帧时间拉成锯齿。
    var terrainScratch = new MeshVertex[terrainPatchVertexCount];
    var terrainLeaves = new List<TerrainQuad>(1024);
    // 叶子集合的空间索引：邻居查询从 O(叶子数) 降到 O(深度)，每帧选完后重建一次。
    var terrainLeafIndex = new TerrainLeafIndex();
    // 上一次真正跑 LOD 选择的观察者位置与输入引用：贴地静止/慢走时复用上一帧叶子，
    // 不必每帧重走四叉树 + 平衡（地面视角的 CPU 瓶颈之一）。
    Double3 terrainSelectObserver = default;
    bool terrainSelectValid = false;
    TerrainLodState? terrainSelectState = null;
    TerrainSurface? terrainSelectSurface = null;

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

    // patch 网格缓存：镜头缓慢移动时绝大多数叶子两帧间没变，直接复用上一帧的采样结果。
    // 200 km 下 355 patch、68 万顶点，全量重算是 80–100 ms；命中后只剩一次数组拷贝。
    //
    // 缓存按天体分开，而且**键里不含天体**——所以绝不能共用：
    // 同样 (面,深度,u,v) 在 Tunar 和 Tulth 上是不同的山，共用会直接画出别人的地形。
    // 容量 3072/天体：贴地快速转视角时旧叶子会短暂堆积（实测撞过 3072 上限）。
    //
    // 句柄本身由 RenderExtract 按 patch key 缓存：这里只决定"这一帧画哪些块、哪块要重建"，
    // GPU 缓冲与句柄生命期都不再属于本文件。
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

    // 远距简化状态（带迟滞）：
    // 相机离地表超过 1.5×天体半径时，地形起伏在屏幕上只剩约 2 px（Tulth 的 15 km
    // 在 1440p 下），却还要为整颗星球跑地形 LOD/缓存/generation；而且天体尺度下
    // 统一深度缓冲的分辨率跟不上，多层地形/背面会互相抢深度而闪。
    // 远距直接改画**启动时烘好顶点色的天体球**（单位球 + 半径 scale）：
    // 简洁、稳定、没有 LOD 切换；落回 1.3×半径内再恢复地形 patch 壳（迟滞防边界抖动）。
    const double TerrainSimplifyEnterMultiple = 1.5;
    const double TerrainSimplifyExitMultiple = 1.3;
    bool terrainFarSimplified = false;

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

    // ── 渲染资源（一次性注册）──────────────────────────────
    // 以前这里是"把顶点按索引展开写进映射缓冲 + push constant 里带缩放"，现在每份几何都是一个
    // 渲染器网格句柄：天体球与飞船零件各注册一次，之后每帧只往 Scene 里塞变换。
    var extract = new RenderExtract(host.Renderer, terrainLodSettings.PatchResolution, bodyTextureIndices, lowQuality);
    if (characterModels is not null)
        extract.RegisterCharacters(characterModels);
    var orbitMarkers = new OrbitMarkerSet();

    // 统一的截图入口：飞行/地图与 VAB 两个整帧循环都走这里，保证按层截图、自由相机和清单逻辑只有一份。
    bool CaptureRequestedFrame(
        string viewMode,
        string? sceneLabel,
        in ViewerCamera captureCamera,
        double simTimeNow,
        double nearNow,
        double farNow,
        double fovNow,
        bool uiPresent)
    {
        if (shotTaken)
            return false;

        if (verifyOutDir is not null)
        {
            shotTaken = true;
            host.Window.ShouldClose = true;
            VerificationCapture.Capture(
                host,
                extract.Scene,
                layerExpressions,
                layerMasks,
                verifyOutDir,
                verifyTemporary,
                viewMode,
                sceneLabel,
                Log.Frame,
                simTimeNow,
                captureCamera,
                nearNow,
                farNow,
                fovNow,
                Environment.GetCommandLineArgs()
            );
            Log.Info($"[verify] captured {layerExpressions.Count} requested shot(s) into {Path.GetFullPath(verifyOutDir)}");
            host.Window.ShouldClose = true;
            return true;
        }

        if (screenshotRequest is null)
            return false;

        shotTaken = true;
        host.Window.ShouldClose = true;
        if (layerMasks.Count == 1)
        {
            extract.Scene.VerificationMask = layerMasks[0];
            host.Draw(extract.Scene);
            Log.Info($"[verify] direct shot layer='{layerExpressions[0]}' ({VerificationLayers.FormatMask(layerMasks[0])})");
        }
        else
        {
            Log.Info("[shot] full composite capture; use scripts\\verify.cmd --layer <expr> for layer-isolated shots");
        }

        string written = host.SaveLastFrame(screenshotRequest);
        Log.Info($"[shot] 已保存 {written}（{host.Width}x{host.Height}）");
        host.Window.ShouldClose = true;
        return true;
    }

    // 地图视图的航天器点击菜单状态（跨帧保留）。
    FleetMember? vesselMenuMember = null;
    float2 vesselMenuPos = default;
    FleetMember? pendingVesselSwitch = null;
    var vesselMapMarkers = new List<VesselMapMarker>(8);

    // 飞行视图右键菜单：右键某部件打开信息面板并高亮该部件（只对当前受控船生效）。
    // 面板可拖动（ImGui 记住窗口位置，partMenuNeedsPos 只在刚打开时把窗口搬到鼠标旁）、
    // 可固定（pinned：点外面不关闭）；细节字段用可折叠标题，默认收起。
    int partMenuIndex = -1;
    float2 partMenuPos = default;
    string? partMenuVesselId = null;
    bool partMenuPinned = false;
    bool partMenuNeedsPos = false;

    // 目标（TARGET 相对坐标系 + 地图右键菜单）：同一时刻最多一个目标——航天器或天体。
    FleetMember? targetMember = null;
    CelestialBody? targetBody = null;
    CelestialBody? bodyMenuBody = null;
    float2 bodyMenuPos = default;

    bool HasTarget() => targetMember is not null || targetBody is not null;

    Double3 TargetWorldPosition(double time) => targetMember is not null
        ? targetMember.Vessel.WorldPositionAt(time)
        : targetBody?.AbsolutePositionAt(time) ?? default;

    Double3 TargetWorldVelocity(double time) => targetMember is not null
        ? targetMember.Vessel.WorldVelocityAt(time)
        : targetBody?.AbsoluteVelocityAt(time) ?? default;

    // 切换当前受控航天器：只把输入/相机/地形/求解器上下文切到目标船，其余船保持各自的轨道。
    void ActivateVessel(FleetMember target)
    {
        if (ReferenceEquals(target, activeMember))
            return;

        if (ReferenceEquals(targetMember, target))
            targetMember = null;

        partMenuIndex = -1;
        partMenuVesselId = null;
        partMenuPinned = false;
        partMenuNeedsPos = false;

        // 分离或切换受控船时记录当前镜头：接下来 0.65 s 内从旧视角平滑滑到新船（别硬切）。
        if (flightView && hasLastFrameCamera)
        {
            // 偏移要相对"旧船"取：直接拿上一帧相机减新船当前位置会把轨道在帧间隔里
            // 跑过的几十米（几 km/s × dt）也算进去，镜头会先被甩远再滑回来。
            cameraGlideEyeOffset = lastFrameCamera.Eye - lastFrameVesselWorld;
            cameraGlideForward = lastFrameCamera.Forward;
            cameraGlideUp = lastFrameCamera.Up;
            cameraGlideStart = Glfw.Time;
            cameraGlideActive = true;
            Log.Info($"[camera] glide -> {target.Id} offset={cameraGlideEyeOffset.Length:F2}m");
        }

        // 切换受控船只换活动引用：两艘船都可以留在同一个物理世界里，不释放任何求解器。
        vessel.Control.Throttle = 0.0;

        activeMember = target;
        vessel = target.Vessel;
        physics.SetActive(vessel);
        assembly = target.Assembly;
        throttle = 0.0;
        vessel.Control.Throttle = 0.0;
        ClearHeldInput();
        dragging = false;

        terrainBody = vessel.Body;
        terrainSurface = terrainSurfaces[terrainBody.Id];
        terrainLodState = LodStateFor(terrainBody.Id);
        terrainPatchCache = CacheFor(terrainBody.Id);
        terrainFarSimplified = false;
        vessel.AttachSurface(terrainSurface);

        focus = vessel.Body;
        flightDistance = 24.0;
        trackVessel = false;
        trackVesselWasActive = false;
        lastGroundState = -1;
        solverIsWaterborne = false;
        ui.Plan = null;
        ui.Say($"control {vessel.DisplayName}", simTime);
        Log.Info($"[fleet] control -> {vessel.Id} ({vessel.DisplayName}) body={vessel.Body.Id} " +
                 $"alt={vessel.SurfaceAltitudeAt(simTime) / 1000.0:F1}km");
    }

    extract.RegisterBodies(system, terrainSurfaces, cloudWeatherTextures);
    foreach (FleetMember member in fleet)
        extract.RegisterVessel(member.Id, member.Assembly, partModels);

    // VAB 零件栏：直接取零件目录（全部 cfg，含侧向分离器），新增零件自动出现在栏里。
    extract.RegisterVabParts(vabParts, partModels);
    if (vabInterior is not null)
        extract.RegisterVabInterior(vabInterior);
    if (spaceCenterModules is not null)
        extract.RegisterSpaceCenter(spaceCenterModules);
    // 可见零件图标槽 + 1 个信息框大预览槽。
    var vabIconSlots = new RenderExtract.VabIconSlot[vabParts.Count + 1];

    // 从 VAB 的 LAUNCH 按钮（或 --vab-launch-test）把当前装配好的树状载具投入飞行：
    // 用同一份布局生成新的 VesselAssembly，重新注册渲染网格，放到母星阳面地面并重建 Bepu 求解器。
    // 游戏时间、时间倍率、暂停/菜单、输入状态全部重置为地面开局。
    void LaunchVabCraft()
    {
        List<CraftPart> layout = vab.Craft.ExportLayout();
        VesselAssembly launched = VesselAssembly.FromLayout("Tulsat-1", layout);

        // VAB 发射会替换 tulsat-1 这条舰队记录：旧船先从调度器/物理世界摘掉。
        physics.Unregister(vessel);
        vessel.Control.Throttle = 0.0;

        var launchedVessel = new Vessel(
            id: "tulsat-1",
            displayName: launched.Name,
            body: homeBody,
            orbit: new Orbit(
                new OrbitalElements(homeBody.Radius + 200_000.0, 0.0, 0.0, 0.0, 0.0, 0.0),
                homeBody.GravitationalParameter),
            assembly: launched,
            propellantMass: launched.PropellantCapacity,
            staging: VesselStaging.FromAssembly(launched));

        launchedVessel.AttitudePhysicsEnabled = !Environment.GetCommandLineArgs().Contains("--no-attitude");
        launchedVessel.Control.RcsEnabled = true;
        launchedVessel.Aerodynamics = ShapeAerodynamics.Instance;

        FleetMember? launchedMember = null;
        foreach (FleetMember member in fleet)
        {
            if (member.Id == "tulsat-1")
            {
                launchedMember = member;
                break;
            }
        }

        if (launchedMember is null)
        {
            launchedMember = new FleetMember("tulsat-1", launchedVessel, launched);
            fleet.Add(launchedMember);
        }
        else
        {
            launchedMember.Vessel = launchedVessel;
            launchedMember.Assembly = launched;
        }

        activeMember = launchedMember;
        vessel = launchedVessel;
        assembly = launched;

        extract.RegisterVessel("tulsat-1", launched, partModels);

        simTime = 0.0;
        warpIndex = 0;
        timeScale = warpRates[warpIndex];
        paused = false;
        menuOpen = false;
        settingsOpen = false;
        flightView = true;
        chaseCamera = false;
        trackVessel = false;
        throttle = 0.0;
        vessel.Control.Throttle = 0.0;
        ClearHeldInput();
        dragging = false;

        focus = homeBody;
        terrainBody = homeBody;
        terrainSurface = terrainSurfaces[homeBody.Id];
        terrainLodState = LodStateFor(terrainBody.Id);
        terrainPatchCache = CacheFor(terrainBody.Id);
        terrainFarSimplified = false;
        vessel.AttachSurface(terrainSurface);

        Double3 launchTowardSun = (system.Root.AbsolutePositionAt(simTime) - terrainBody.AbsolutePositionAt(simTime)).Normalized;
        Double3 launchSunBody = terrainBody.DirectionToBody(launchTowardSun, simTime);
        Double3 launchDirection = terrainBody.DirectionToWorld(
            FindSunlitLandingSpot(terrainSurface, launchSunBody), simTime);
        vessel.PlaceOnSurface(terrainSurface, launchDirection, simTime);

        // 新船登记进调度器并立刻物化（出生在地面/航天中心落点）。
        physics.Reset(simTime);
        foreach (FleetMember member in fleet)
        {
            if (!ReferenceEquals(member.Vessel, vessel))
                physics.Register(member.Vessel);
        }
        physics.Register(vessel);
        physics.SetActive(vessel);
        if (useBepu)
            physics.PromoteNow(vessel, simTime);

        lastGroundState = -1;
        solverIsWaterborne = false;
        lastTime = Glfw.Time;
        ui.Plan = null;
        ui.Say("launched from VAB", simTime);
        Log.Info($"[vab-launch] launched parts={launched.Parts.Count} mass={vessel.TotalMass:F0}kg " +
                 $"thrust={launched.Thrust:F0}N length={launched.Length:F1}m landed={vessel.IsOnSurface}");
    }

    // ── 分离环：把一艘船从分离环处拆成两半 ──
    int separationCounter = 0;

    // 分离免疫已改由 PhysicsScheduler.IgnorePair 管理（世界里的限时 pair 过滤）。

    // 触发分离环后调用：把对应航天器在分离环处拆成两个舰队成员——
    //   · 留在原船的（含分离环本体与下方/内侧部件）沿用原成员与 Id；
    //   · 脱出的（分离环上方 / 外侧挂载的子树）新建成员与唯一 Id；
    // 两半各自继承分离瞬间的质心位置、速度、姿态、角速度与分级状态（已点火发动机/已触发分离环），
    // 并沿分离方向获得动量守恒的弹射冲量；控制权优先给带控制模块的那一半。
    void SeparateFiredDecouplers(IReadOnlyList<StageAction> fired, double time)
    {
        if (fired.Count == 0) return;

        // 同一次分级里可能同时触发多个分离环：分离后部件下标会重排，用"当前下标 → 原始下标"
        // 追踪每一半，保证后续分离环还能定位到正确的成员与部件。
        var lineage = new Dictionary<FleetMember, int[]>();
        if (activeMember.Assembly is { } activeAssembly)
        {
            int[] identity = new int[activeAssembly.Parts.Count];
            for (int i = 0; i < identity.Length; i++) identity[i] = i;
            lineage[activeMember] = identity;
        }

        foreach (StageAction action in fired)
        {
            if (action.Kind != StageActionKind.Decoupler) continue;

            FleetMember? target = null;
            int currentIndex = -1;
            int[]? targetLineage = null;
            foreach (KeyValuePair<FleetMember, int[]> entry in lineage)
            {
                int index = Array.IndexOf(entry.Value, action.PartIndex);
                if (index < 0) continue;
                target = entry.Key;
                currentIndex = index;
                targetLineage = entry.Value;
                break;
            }

            if (target is null || targetLineage is null || target.Vessel.Assembly is null)
                continue;

            Vessel oldVessel = target.Vessel;
            VesselAssembly oldAssembly = target.Assembly;
            SeparationResult? split = VesselSeparation.Split(oldAssembly, oldVessel.PropellantMass, currentIndex, oldVessel.Resources);
            if (split is null)
                continue;

            gameAudio.PlayDecouple();

            // 旧船从物理世界里摘掉：两半各自按分离瞬间的状态重建刚体。
            bool oldWasInWorld = oldVessel.InPhysicsWorld;
            bool oldWasGrounded = oldVessel.IsOnGround;
            physics.Unregister(oldVessel);

            OrbitState state = oldVessel.StateAt(time);
            AttitudeState attitude = oldVessel.Attitude;
            Double3 oldCenterOfMass = oldVessel.CenterOfMassLocal;
            Double3 axisWorld = attitude.Orientation.Rotate(split.SeparationAxisLocal);
            double dvRemaining = split.RemainingMass > 0.0 ? split.EjectionImpulse / split.RemainingMass : 0.0;
            double dvDetached = split.DetachedMass > 0.0 ? split.EjectionImpulse / split.DetachedMass : 0.0;
            Double3 velocityRemaining = state.Velocity - axisWorld * dvRemaining;
            Double3 velocityDetached = state.Velocity + axisWorld * dvDetached;
            Double3 positionRemaining = state.Position
                + attitude.Orientation.Rotate(split.RemainingCenterOfMassOldLocal - oldCenterOfMass);
            Double3 positionDetached = state.Position
                + attitude.Orientation.Rotate(split.DetachedCenterOfMassOldLocal - oldCenterOfMass);

            VesselStaging BuildHalfStaging(VesselAssembly half, int[] oldIndices)
            {
                var engines = new bool[half.Parts.Count];
                var decouplers = new bool[half.Parts.Count];
                for (int i = 0; i < half.Parts.Count; i++)
                {
                    engines[i] = oldVessel.IsEngineActive(oldIndices[i]);
                    decouplers[i] = oldVessel.IsDecouplerFired(oldIndices[i]);
                }

                return VesselStaging.FromAssembly(half, engines, decouplers);
            }

            Vessel MakeHalf(
                string id,
                string displayName,
                VesselAssembly halfAssembly,
                double propellantMass,
                VesselStaging staging,
                Double3 position,
                Double3 velocity)
            {
                var halfVessel = new Vessel(
                    id: id,
                    displayName: displayName,
                    body: oldVessel.Body,
                    orbit: oldVessel.Orbit,
                    assembly: halfAssembly,
                    propellantMass: propellantMass,
                    staging: staging);
                halfVessel.AttitudePhysicsEnabled = oldVessel.AttitudePhysicsEnabled;
                halfVessel.Control.RcsEnabled = oldVessel.Control.RcsEnabled;
                halfVessel.Aerodynamics = oldVessel.Aerodynamics;
                if (oldVessel.HasTerrainForCurrentBody && oldVessel.Surface is { } surface)
                    halfVessel.AttachSurface(surface);
                halfVessel.SetFlightState(time, position, velocity, attitude.Orientation, attitude.AngularVelocity);
                return halfVessel;
            }

            Vessel remainingVessel = MakeHalf(
                target.Id,
                oldVessel.DisplayName,
                split.Remaining,
                split.RemainingPropellantMass,
                BuildHalfStaging(split.Remaining, split.RemainingOldIndices),
                positionRemaining,
                velocityRemaining);

            separationCounter++;
            string detachedId = $"{target.Id}-sep{separationCounter}";
            string detachedName = $"{oldVessel.DisplayName} Stage {separationCounter}";
            Vessel detachedVessel = MakeHalf(
                detachedId,
                detachedName,
                split.Detached,
                split.DetachedPropellantMass,
                BuildHalfStaging(split.Detached, split.DetachedOldIndices),
                positionDetached,
                velocityDetached);

            // 更新原成员（留在原船的一半）并重新注册两半的渲染网格。
            target.Vessel = remainingVessel;
            target.Assembly = split.Remaining;
            extract.RegisterVessel(target.Id, split.Remaining, partModels);

            var detachedMember = new FleetMember(detachedId, detachedVessel, split.Detached);
            fleet.Add(detachedMember);
            extract.RegisterVessel(detachedId, split.Detached, partModels);

            // 两半都登记进调度器；分离瞬间的碰撞体还嵌在一起 → 限时/限间隙忽略彼此接触。
            physics.Register(remainingVessel);
            physics.Register(detachedVessel);
            if ((oldWasGrounded || oldWasInWorld) && useBepu)
            {
                physics.PromoteNow(remainingVessel, time);
                physics.PromoteNow(detachedVessel, time);
            }
            physics.IgnorePair(remainingVessel, detachedVessel, time);
            if (ReferenceEquals(target, activeMember))
                physics.SetActive(remainingVessel);

            var remainingLineage = new int[split.Remaining.Parts.Count];
            for (int i = 0; i < remainingLineage.Length; i++)
                remainingLineage[i] = targetLineage[split.RemainingOldIndices[i]];
            var detachedLineage = new int[split.Detached.Parts.Count];
            for (int i = 0; i < detachedLineage.Length; i++)
                detachedLineage[i] = targetLineage[split.DetachedOldIndices[i]];
            lineage[target] = remainingLineage;
            lineage[detachedMember] = detachedLineage;

            bool wasActive = ReferenceEquals(target, activeMember);
            bool controlDetached = split.PreferDetachedForControl;

            Log.Info($"[sep] decoupler={action.PartId} old={oldVessel.Id} " +
                     $"remaining={target.Id} parts={split.Remaining.Parts.Count} mass={split.RemainingMass:F0}kg prop={split.RemainingPropellantMass:F0}kg cmd={split.Remaining.IsCommandable} | " +
                     $"detached={detachedId} parts={split.Detached.Parts.Count} mass={split.DetachedMass:F0}kg prop={split.DetachedPropellantMass:F0}kg cmd={split.Detached.IsCommandable} | " +
                     $"dv={split.RelativeSpeed:F2}m/s axis=({split.SeparationAxisLocal.X:F2},{split.SeparationAxisLocal.Y:F2},{split.SeparationAxisLocal.Z:F2}) " +
                     $"control={(controlDetached ? detachedId : target.Id)}");

            if (wasActive)
            {
                vessel = remainingVessel;
                assembly = split.Remaining;

                if (controlDetached)
                    ActivateVessel(detachedMember);
                else
                    remainingVessel.Control.Throttle = throttle;
            }
        }
    }

    // 带 --craft <file> 进 VAB（含 --vab / --vab-launch-test）时直接把存档载入车间，用来复现/验证
    // "多部件 craft 保存→发射" 这条链路；未给 --craft 时按下面的演示栈布置。
    string vabCraftPreviewPath = string.Empty;
    {
        string[] argv = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(argv, "--craft");
        if (vabActive && index >= 0 && index + 1 < argv.Length)
        {
            vabCraftPreviewPath = argv[index + 1];
            try
            {
                vab.Craft.LoadCraft(vabCraftPreviewPath);
                Log.Info($"[vab] loaded craft from --craft parts={vab.Craft.Count} path={vabCraftPreviewPath}");
            }
            catch (Exception exception)
            {
                Log.Warn($"[vab] --craft load failed: {exception.Message}");
                vabCraftPreviewPath = string.Empty;
            }
        }
    }

    if (vabCraftPreviewPath.Length == 0 && (vabDemo || vabLaunchTest || vabSideDemo))
    {
        // 无人值守目检：把目录零件按真实节点顺序堆成一枚火箭悬在车间半空（发动机→贮箱→控制舱→头锥）。
        vab.Craft.ClickSidebarPart(vabParts[0].Id);
        for (int i = 1; i < vabParts.Count; i++)
            vab.Craft.PlaceAttached(vabParts[i].Id, i - 1, onTop: true);
        Log.Info($"[vab] demo stacked {vab.Craft.Count} parts");

        if (vabSideDemo)
        {
            // 侧贴演示：再拿一个贮箱，射线指向主贮箱（索引 1）中段侧壁，吸到 +Z 侧。
            VabPartPlacement mainTank = vab.Craft.Parts[1];
            PartDefinition mainDef = PartCatalog.Require(mainTank.PartId);
            double midY = mainTank.CenterY(mainDef);
            vab.Craft.ClickSidebarPart("tsp-tank-3m");
            bool snapped = vab.Craft.TrySnapCarryByRay(
                new Double3(0.0, midY, 30.0), new Double3(0.0, 0.0, -1.0), out int sideHit);
            VabPartPlacement? sidePlaced = snapped ? vab.Craft.ConfirmCarry() : null;
            Log.Info($"[vab] side demo snapped={snapped} hit={sideHit} placed={sidePlaced is not null} " +
                     $"count={vab.Craft.Count}");
        }
    }

    bool vabTestDone = false;
    bool vabToolsTestDone = false;

    // ── 主循环 ──────────────────────────────────────────────
    // aspect 与 fovY 是相机、线投影与 ImGui HUD 共用的两个量；aspect 每帧按当前交换链尺寸重算，
    // 这样窗口缩放后画面不会被横向拉伸。HUD 的像素常量按 1440 高度等比缩放。
    // （fovY 在 VAB 输入回调之前已声明，供拾取与相机共用。）

    int consecutiveErrors = 0;
    string lastStateSignature = string.Empty;
    double nextSnapshot = 0.0;

    // Wall clock at loop start; --frames reports the achieved frame rate on close.
    double runStartTime = Glfw.Time;

    // 实际生效的时间倍率（含发动机限挡、对准降挡、地面 1x 等局部限速）。
    // 面板与状态日志都显示它，不再让"选择的挡位"冒充实际速度。
    double effectiveScaleNow = timeScale;

    // 上一帧窗口是否处于最小化（跳过渲染）；恢复时用它在下一帧强制重建交换链。
    bool wasMinimized = false;

    // 旧的 TryActivateCollisionWorld 已删除：船-船/船-地形/船-建筑的进入统一由 PhysicsScheduler 预测式物化。

    while (!host.Window.ShouldClose)
    {
        try
        {
            Log.Frame++;

            // 窗口随时可能被拖动缩放：这两项都必须跟随当前交换链尺寸，不能在循环外冻结。
            float aspect = host.Width / (float)host.Height;
            float uiScale = host.UiScale;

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

            // 地图菜单里点了 Control：在帧首真正切换受控船（保证本帧所有上下文一致）。
            if (pendingVesselSwitch is { } switchTarget)
            {
                pendingVesselSwitch = null;
                ActivateVessel(switchTarget);
            }

            double now = Glfw.Time;
            double frameSeconds = Math.Max(0.0, now - lastTime);
            lastTime = now;

            if (stageTest)
            {
                if (stageTestPhase == 0 && Log.Frame >= 12)
                {
                    stageTestPhase = 1;
                    stageTestInitialProp = vessel.PropellantMass;
                    stageTestBeforeActive = vessel.Thrust > 0.0;
                    int stages = vessel.Staging?.StageCount ?? -1;
                    int next = vessel.Staging?.NextStageIndex ?? -1;
                    // 模拟按下空格 + 推满油门：走与真实按键相同的 stageRequested 路径。
                    stageRequested = true;
                    throttle = 1.0;
                    Log.Info($"[stage-test] before stages={stages} next={next} thrust={vessel.Thrust:F0} " +
                             $"rated={vessel.RatedThrust:F0} active={stageTestBeforeActive}");
                }
                else if (stageTestPhase == 1 && Log.Frame >= 55)
                {
                    stageTestPhase = 2;
                    bool pass = !stageTestBeforeActive
                        && vessel.Thrust > 0.0
                        && vessel.PropellantMass < stageTestInitialProp - 0.1
                        && vessel.BurnPhase == BurnPhase.Burning;
                    Log.Info($"[stage-test] {(pass ? "PASS" : "FAIL")} thrust={vessel.Thrust:F0} " +
                             $"burn={vessel.BurnPhase} prop={vessel.PropellantMass:F1} " +
                             $"next={vessel.Staging?.NextStageIndex}/{vessel.Staging?.StageCount}");
                }
            }

            if (sepTest)
            {
                if (sepTestPhase == 0 && Log.Frame >= 12 && (!sepTestWaitCollision || fleet[0].Vessel.InPhysicsWorld))
                {
                    sepTestPhase = 1;
                    sepTestPhaseFrame = Log.Frame;
                    Log.Info($"[sep-test] before fleet={fleet.Count} active={activeMember.Id} " +
                             $"collision={(fleet[0].Vessel.InPhysicsWorld)} " +
                             $"stages={vessel.Staging?.StageCount ?? -1} next={vessel.Staging?.NextStageIndex ?? -1} " +
                             $"parts={vessel.Assembly?.Parts.Count ?? 0} cmd={vessel.Assembly?.IsCommandable}");
                    // 第一级：下发动机点火（走与空格相同的 stageRequested 路径）。
                    stageRequested = true;
                }
                else if (sepTestPhase == 1 && Log.Frame >= sepTestPhaseFrame + 16)
                {
                    sepTestPhase = 2;
                    sepTestPhaseFrame = Log.Frame;
                    // 第二级：分离环触发（stage-demo 里分离环与上发动机同在一级）。
                    stageRequested = true;
                }
                else if (sepTestPhase == 2 && Log.Frame >= sepTestPhaseFrame + 8)
                {
                    sepTestPhase = 3;
                    sepTestPhaseFrame = Log.Frame;
                    FleetMember? detached = null;
                    foreach (FleetMember member in fleet)
                    {
                        if (member.Id.Contains("-sep", StringComparison.Ordinal))
                        {
                            detached = member;
                            break;
                        }
                    }

                    Vessel original = fleet[0].Vessel;
                    bool pass = fleet.Count == 3
                        && detached is not null
                        && ReferenceEquals(activeMember, detached)
                        && (detached.Vessel.Assembly?.IsCommandable ?? false)
                        && !(original.Assembly?.IsCommandable ?? true)
                        && (original.HasValidOrbit || original.CollisionPhysicsActive)
                        && (detached.Vessel.HasValidOrbit || detached.Vessel.CollisionPhysicsActive)
                        && detached.Vessel.PropellantMass > 0.0
                        && original.PropellantMass > 0.0;
                    sepTestDistance = detached is null
                        ? 0.0
                        : (detached.Vessel.WorldPositionAt(simTime) - original.WorldPositionAt(simTime)).Length;
                    Log.Info($"[sep-test] split {(pass ? "PASS" : "FAIL")} fleet={fleet.Count} " +
                             $"active={activeMember.Id} cmd={vessel.Assembly?.IsCommandable} " +
                             $"detached={detached?.Id ?? "none"} remaining={original.Id} " +
                             $"dist={sepTestDistance:F2}m " +
                             $"prop={(detached is null ? 0.0 : detached.Vessel.PropellantMass):F0}/{original.PropellantMass:F0}kg");
                }
                else if (sepTestPhase == 3 && Log.Frame >= sepTestPhaseFrame + 30)
                {
                    sepTestPhase = 4;
                    FleetMember? detached = null;
                    foreach (FleetMember member in fleet)
                    {
                        if (member.Id.Contains("-sep", StringComparison.Ordinal))
                        {
                            detached = member;
                            break;
                        }
                    }

                    Vessel original = fleet[0].Vessel;
                    double distanceNow = detached is null
                        ? 0.0
                        : (detached.Vessel.WorldPositionAt(simTime) - original.WorldPositionAt(simTime)).Length;
                    bool pass = detached is not null && distanceNow > sepTestDistance + 0.05;
                    Log.Info($"[sep-test] drift {(pass ? "PASS" : "FAIL")} " +
                             $"dist={sepTestDistance:F2}->{distanceNow:F2}m " +
                             $"remainingAlt={original.SurfaceAltitudeAt(simTime) / 1000.0:F1}km " +
                             $"detachedAlt={(detached is null ? 0.0 : detached.Vessel.SurfaceAltitudeAt(simTime) / 1000.0):F1}km");
                }
            }

            if (targetTest)
            {
                if (targetTestPhase == 0 && Log.Frame >= 12)
                {
                    targetTestPhase = 1;
                    flightView = false;
                    focus = system.Require("tulth");
                    distance = 1.6e7;
                    targetMember = fleet[1];
                    targetBody = null;
                    speedFrame = 2;
                    vessel.Sas = SasMode.Target;
                    Log.Info($"[target-test] set member target={targetMember.Vessel.DisplayName} speedFrame={speedFrame}");
                }
                else if (targetTestPhase == 1 && Log.Frame >= 22)
                {
                    targetTestPhase = 2;
                    Double3 vesselWorldVelocity = vessel.Body.AbsoluteVelocityAt(simTime) + vessel.VelocityAt(simTime);
                    double relative = (vesselWorldVelocity - TargetWorldVelocity(simTime)).Length;
                    Double3 expectedAim = (TargetWorldPosition(simTime) - vessel.WorldPositionAt(simTime)).Normalized;
                    double aimDot = Double3.Dot(vessel.SasTargetDirection, expectedAim);
                    // 目标速度口径下 SAS 参考系必须同步为 Target（不能用 Orbit 冒充）；目标模式方向应指向目标。
                    bool pass = HasTarget() && speedFrame == 2 && relative > 500.0
                        && vessel.SasFrame == SasReferenceFrame.Target
                        && vessel.Sas == SasMode.Target && aimDot > 0.999;
                    Log.Info($"[target-test] member-relative {(pass ? "PASS" : "FAIL")} target={targetMember?.Vessel.DisplayName} " +
                             $"speed={relative / 1000.0:F2}km/s sasFrame={vessel.SasFrame} aimDot={aimDot:F4}");
                    // 地图右键天体菜单截图用：弹出 Tunar 的菜单。
                    bodyMenuBody = system.Require("tunar");
                    bodyMenuPos = new float2(host.Width * 0.52f, host.Height * 0.48f);
                }
                else if (targetTestPhase == 2 && Log.Frame >= 34)
                {
                    targetTestPhase = 3;
                    targetBody = system.Require("tulth");
                    targetMember = null;
                    bodyMenuBody = null;
                    Double3 vesselWorldVelocity = vessel.Body.AbsoluteVelocityAt(simTime) + vessel.VelocityAt(simTime);
                    double relative = (vesselWorldVelocity - TargetWorldVelocity(simTime)).Length;
                    bool pass = ReferenceEquals(targetBody, system.Require("tulth")) && relative > 1000.0
                        && vessel.SasFrame == SasReferenceFrame.Target;
                    Log.Info($"[target-test] body-relative {(pass ? "PASS" : "FAIL")} target={targetBody.DisplayName} " +
                             $"speed={relative / 1000.0:F2}km/s sasFrame={vessel.SasFrame}");
                }
                else if (targetTestPhase == 3 && Log.Frame >= 44)
                {
                    targetTestPhase = 4;
                    targetBody = null;
                    targetMember = null;
                    speedFrame = 2; // 没目标时应由 HUD 自动回退到 ORBIT
                    Log.Info($"[target-test] clear PASS hasTarget={HasTarget()} speedFrame={speedFrame}");
                }
                else if (targetTestPhase == 4 && Log.Frame >= 50)
                {
                    targetTestPhase = 5;
                    bool fallback = !HasTarget() && speedFrame == 1 && vessel.SasFrame == SasReferenceFrame.Orbit;
                    Log.Info($"[target-test] fallback {(fallback ? "PASS" : "FAIL")} speedFrame={speedFrame} sasFrame={vessel.SasFrame}");
                }
            }

            if (multiTest)
            {
                if (multiTestStage == 0 && Log.Frame >= 15)
                {
                    multiTestStage = 1;
                    flightView = false;
                    focus = tunarBody;
                    distance = 2.4e7;
                    double probeAlt = tunarProbe.SurfaceAltitudeAt(simTime) / 1000.0;
                    bool pass = fleet.Count == 2
                        && ReferenceEquals(activeMember, fleet[0])
                        && tunarProbe.Body.Id == "tunar"
                        && probeAlt > 100.0 && probeAlt < 140.0
                        && Math.Abs(tunarProbe.Orbit.Elements.SemiMajorAxis - (tunarBody.Radius + tunarProbeAltitude)) < 1000.0;
                    Log.Info($"[multi-test] init {(pass ? "PASS" : "FAIL")} fleet={fleet.Count} " +
                             $"active={activeMember.Id} probeBody={tunarProbe.Body.Id} probeAlt={probeAlt:F1}km " +
                             $"probeA={tunarProbe.Orbit.Elements.SemiMajorAxis / 1000.0:F1}km");

                    // 地图视图弹出 Tunar Relay 的菜单（菜单渲染自检，截图用）。
                    vesselMenuMember = fleet[1];
                    vesselMenuPos = new float2(host.Width * 0.52f, host.Height * 0.50f);
                }
                else if (multiTestStage == 1 && Log.Frame >= 30)
                {
                    multiTestStage = 2;
                    // 标记命中测试：用探针标记自己的屏幕坐标去点击必须命中它。
                    bool found = false;
                    float2 probeScreen = default;
                    for (int i = 0; i < vesselMapMarkers.Count; i++)
                    {
                        if (ReferenceEquals(vesselMapMarkers[i].Member, fleet[1]))
                        {
                            found = true;
                            probeScreen = vesselMapMarkers[i].Screen;
                            break;
                        }
                    }

                    int picked = found ? FindVesselMarker(vesselMapMarkers, probeScreen, uiScale) : -1;
                    bool pickPass = picked >= 0 && ReferenceEquals(vesselMapMarkers[picked].Member, fleet[1]);
                    Log.Info($"[multi-test] pick {(pickPass ? "PASS" : "FAIL")} markers={vesselMapMarkers.Count} " +
                             $"probeMarker={(found ? $"{probeScreen.X:F0},{probeScreen.Y:F0}" : "missing")} picked={picked}");
                }
                else if (multiTestStage == 2 && Log.Frame >= 45)
                {
                    multiTestStage = 3;
                    // 等价于在菜单里点 Control：走与按钮相同的 pendingVesselSwitch 路径。
                    pendingVesselSwitch = fleet[1];
                    vesselMenuMember = null;
                }
                else if (multiTestStage == 3 && Log.Frame >= 55)
                {
                    multiTestStage = 4;
                    bool pass = activeMember.Vessel.Id == "tunar-1"
                        && vessel.Id == "tunar-1"
                        && vessel.Body.Id == "tunar"
                        && terrainBody.Id == "tunar"
                        && vessel.Control.Throttle == 0.0
                        && ReferenceEquals(assembly, fleet[1].Assembly)
                        && fleet[0].Vessel.Body.Id == "tulth";
                    Log.Info($"[multi-test] switch {(pass ? "PASS" : "FAIL")} active={activeMember.Vessel.Id} " +
                             $"body={vessel.Body.Id} terrain={terrainBody.Id} alt={vessel.SurfaceAltitudeAt(simTime) / 1000.0:F1}km " +
                             $"warp={FormatWarp(timeScale)}x");
                    // 切到飞行视图目检新受控船（Tunar 轨道）。
                    flightView = true;
                    flightDistance = 60.0;
                }
                else if (multiTestStage == 4 && Log.Frame >= 80)
                {
                    multiTestStage = 5;
                    // 让时间跑一小段，确认非受控的首船仍在 Tulth 轨道、受控探针仍在 Tunar 轨道。
                    Log.Info($"[multi-test] after active={activeMember.Vessel.Id} " +
                             $"probeBody={tunarProbe.Body.Id} probeAlt={tunarProbe.SurfaceAltitudeAt(simTime) / 1000.0:F1}km " +
                             $"tulsatBody={fleet[0].Vessel.Body.Id} tulsatAlt={fleet[0].Vessel.SurfaceAltitudeAt(simTime) / 1000.0:F1}km");
                }
                else if (multiTestStage == 5 && Log.Frame >= 90)
                {
                    multiTestStage = 6;
                    // 切回首船：验证往返切换（包括回到地面/母星地形与求解器）。
                    pendingVesselSwitch = fleet[0];
                }
                else if (multiTestStage == 6 && Log.Frame >= 108)
                {
                    multiTestStage = 7;
                    bool pass = activeMember.Vessel.Id == "tulsat-1"
                        && vessel.Body.Id == "tulth"
                        && terrainBody.Id == "tulth"
                        && ReferenceEquals(assembly, fleet[0].Assembly)
                        && (!vessel.IsOnSurface || vessel.ContactSolver is not null);
                    Log.Info($"[multi-test] switch-back {(pass ? "PASS" : "FAIL")} active={activeMember.Vessel.Id} " +
                             $"body={vessel.Body.Id} terrain={terrainBody.Id} landed={vessel.IsOnSurface} " +
                             $"solver={(vessel.ContactSolver is not null)} probeBody={tunarProbe.Body.Id}");
                }
            }

            if (pauseTest)
            {
                if (Log.Frame == 20)
                {
                    // 故意把船摆到与顺行垂直的方向，再给姿态控制器一个持续力矩需求：
                    // 暂停若不冻结 StepAttitude，它会继续转动（dOrient/dOmega 会变）。
                    vessel.AlignThrustAxis(Double3.UnitY);
                    vessel.Sas = SasMode.Prograde;
                }
                else if (Log.Frame == 30)
                {
                    HandleKey(GlfwKey.Slash, GlfwKeyAction.Press);
                    pauseTestOrientation = vessel.Attitude.Orientation;
                    pauseTestAngularVelocity = vessel.Attitude.AngularVelocity;
                    pauseTestSimTime = simTime;
                    pauseTestThrottle = throttle;
                    pauseTestControlThrottle = vessel.Control.Throttle;
                    pauseTestControlPitch = vessel.Control.Pitch;
                    pauseTestBurning = vessel.IsBurning;
                    pauseTestRcs = vessel.Control.RcsEnabled;
                    pauseTestSas = vessel.Sas;
                    Log.Info($"[pause-test] paused={paused} sas={FormatSasMode(vessel.Sas)} " +
                             $"thr={vessel.Control.Throttle:F2} w={vessel.Attitude.AngularVelocity.Length:F3}");
                }
                else if (Log.Frame >= 40 && Log.Frame <= 45)
                {
                    // 暂停期间尝试操作：姿态、油门、SAS、RCS、放地面——全部必须被丢弃。
                    switch (Log.Frame)
                    {
                        case 40: HandleKey(GlfwKey.W, GlfwKeyAction.Press); break;
                        case 41: HandleKey(GlfwKey.LeftShift, GlfwKeyAction.Press); break;
                        case 42: HandleKey(GlfwKey.Z, GlfwKeyAction.Press); break;
                        case 43: HandleKey(GlfwKey.T, GlfwKeyAction.Press); break;
                        case 44: HandleKey(GlfwKey.R, GlfwKeyAction.Press); break;
                        case 45: HandleKey(GlfwKey.G, GlfwKeyAction.Press); break;
                    }
                }
                else if (Log.Frame == 90)
                {
                    double orientationDelta = (pauseTestOrientation.Conjugate * vessel.Attitude.Orientation)
                        .ToRotationVector().Length;
                    double omegaDelta = (vessel.Attitude.AngularVelocity - pauseTestAngularVelocity).Length;
                    bool pass = paused
                        && orientationDelta < 1e-12
                        && omegaDelta < 1e-12
                        && simTime == pauseTestSimTime
                        && throttle == pauseTestThrottle
                        && vessel.Control.Throttle == pauseTestControlThrottle
                        && vessel.Control.Pitch == pauseTestControlPitch
                        && vessel.IsBurning == pauseTestBurning
                        && vessel.Control.RcsEnabled == pauseTestRcs
                        && vessel.Sas == pauseTestSas;

                    Log.Info($"[pause-test] {(pass ? "PASS" : "FAIL")} paused={paused} " +
                             $"dOrient={orientationDelta:E2} dOmega={omegaDelta:E2} dTime={simTime - pauseTestSimTime:F3} " +
                             $"throttle={throttle:F2}/{pauseTestThrottle:F2} " +
                             $"ctlThrottle={vessel.Control.Throttle:F2}/{pauseTestControlThrottle:F2} " +
                             $"pitch={vessel.Control.Pitch:F2}/{pauseTestControlPitch:F2} " +
                             $"burning={vessel.IsBurning}/{pauseTestBurning} " +
                             $"rcs={vessel.Control.RcsEnabled}/{pauseTestRcs} " +
                             $"sas={FormatSasMode(vessel.Sas)}/{FormatSasMode(pauseTestSas)}");

                    HandleKey(GlfwKey.Slash, GlfwKeyAction.Press);
                    Log.Info($"[pause-test] resumed paused={paused}");
                }
            }

            // 窗口最小化时 GLFW 报 0×0 帧缓冲。Vulkan 交换链不能是 0 尺寸：继续用旧交换链提交
            // 会把设备打丢（实测 VK_ERROR_DEVICE_LOST，随后恢复窗口即崩）。
            // 这里整帧跳过：不推进仿真、不 NewFrame/Render、不提交 GPU；恢复窗口后请求重建交换链。
            if (minimizeTest)
            {
                if (Log.Frame == 60)
                    host.Window.Iconify();
                else if (Log.Frame == 150)
                    host.Window.Restore();
            }

            int2 framebufferNow = host.Window.FramebufferSize;
            if (host.Window.IsIconified || framebufferNow.X <= 0 || framebufferNow.Y <= 0)
            {
                wasMinimized = true;
                Log.Stage("minimized");
                System.Threading.Thread.Sleep(16);
                continue;
            }

            if (wasMinimized)
            {
                wasMinimized = false;
                host.NotifyWindowRestored();
                Log.Info($"[render] 窗口从最小化恢复（{framebufferNow.X}x{framebufferNow.Y}），下一帧重建交换链");
            }

            // ── VAB（载具装配车间）整帧分支 ──
            // 独立场景：96×72×135 m 无贴图车间 + 左侧部件竖栏 + 放置/携带部件；冻结游戏时间与飞行器状态。
            if (vabActive)
            {
                Log.Stage("vab");
                gameAudio.UpdateVabFrame();
                host.BeginUiFrame();

                float2 mouse = ImGui.GetIO().MousePos;
                bool clicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left);
                bool mouseDown = ImGui.IsMouseDown(ImGuiMouseButton.Left);
                bool rightClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Right);
                bool altDown = ImGui.GetIO().KeyAlt;

                bool requestExit = false;
                bool launchRequested = false;

                bool SaveVabCraft()
                {
                    if (vab.Craft.IsEmpty)
                    {
                        vab.Status = "Nothing to save";
                        return false;
                    }

                    if (vab.Craft.IsCarrying)
                    {
                        vab.Status = "Finish carry first";
                        return false;
                    }

                    try
                    {
                        vab.Craft.SaveCraft(VabCraftPath, "Tulsat-1");
                        vab.Status = $"Saved {VabCraftPath}";
                        Log.Info($"[vab] saved parts={vab.Craft.Count} path={VabCraftPath}");
                        return true;
                    }
                    catch (Exception exception)
                    {
                        vab.Status = "Save failed";
                        Log.Warn($"[vab] save failed: {exception.Message}");
                        return false;
                    }
                }

                // ANGLE 步长循环：左键正向（0→5→15→30→45→0），右键反向；侧贴与旋转工具共用。
                void CycleAngleSnap(int direction)
                {
                    double current = vab.Craft.SurfaceAngleSnapDegrees;
                    double[] options = { 0.0, 5.0, 15.0, 30.0, 45.0 };
                    int index = 0;
                    for (int i = 0; i < options.Length; i++)
                    {
                        if (Math.Abs(options[i] - current) < 0.01)
                        {
                            index = i;
                            break;
                        }
                    }

                    int next = ((index + direction) % options.Length + options.Length) % options.Length;
                    vab.Craft.SetSurfaceAngleSnapDegrees(options[next]);
                    vab.Status = vab.Craft.SurfaceAngleSnapDegrees <= 0.0
                        ? "Angle snap: free"
                        : $"Angle snap: {vab.Craft.SurfaceAngleSnapDegrees:0} deg";
                }

                if (vabTest && !vabTestDone)
                {
                    if (Log.Frame == 10)
                    {
                        // 首件：空场景点击零件栏 → 直接悬浮放在房间中心（不进入跟随光标的携带，不落地）。
                        bool placedDirectly = vab.OnSidebarPartPressed(vabParts[0]);
                        VabPartPlacement? firstPlaced = vab.Craft.Count == 1 ? vab.Craft.Parts[0] : null;
                        bool floating = placedDirectly && !vab.Craft.IsCarrying
                            && firstPlaced.HasValue
                            && firstPlaced.Value.BaseY > 1.0
                            && Math.Abs(firstPlaced.Value.CenterY(vabParts[0]) - (VabRoom.Height * 0.5)) < 1e-6;
                        Log.Info($"[vab-test] frame10 floating={floating} direct={placedDirectly} " +
                                 $"carrying={vab.Craft.IsCarrying} baseY={(firstPlaced?.BaseY ?? 0):F2} count={vab.Craft.Count}");
                    }
                    else if (Log.Frame == 20)
                    {
                        // 第二件：点竖栏 → 携带；吸附到首件顶部节点。
                        vab.OnSidebarPartPressed(vabParts[1]);
                        PartDefinition secondDef = vabParts[1];
                        bool carrying = vab.Craft.IsCarrying && vab.Craft.CarriedPartId == secondDef.Id;
                        bool snapped = vab.Craft.TrySnapCarryTo(0, preferAbove: true);
                        VabPartPlacement first = vab.Craft.Parts[0];
                        bool aligned = snapped && vab.Craft.CarrySnapped
                            && Math.Abs(vab.Craft.CarryBaseY - (first.BaseY + vabParts[0].Length)) < 1e-9
                            && Math.Abs(vab.Craft.CarryX - first.X) < 1e-9
                            && Math.Abs(vab.Craft.CarryZ - first.Z) < 1e-9;
                        Log.Info($"[vab-test] frame20 carrying={carrying} snapped={snapped} alignedAbove={aligned} carried={vab.Craft.CarriedPartId}");
                    }
                    else if (Log.Frame == 30)
                    {
                        // 帧间 UI 循环会把未指向部件的携带状态清成自由预览，这里重新吸附一次再确认。
                        bool placedSecond = vab.Craft.TrySnapCarryTo(0, preferAbove: true)
                            && vab.Craft.ConfirmCarry() is not null
                            && vab.Craft.Count == 2 && !vab.Craft.IsCarrying;

                        // 点击已放部件拿起 → 改接到下方 → 确认；再拿起一次并取消，验证还原到原位。
                        VabPartPlacement originalSecond = vab.Craft.Parts[1];
                        PartDefinition secondDef = vabParts[1];
                        VabPartPlacement first = vab.Craft.Parts[0];

                        bool pickedUp = vab.Craft.TryPickUpPart(1) && vab.Craft.IsCarrying && vab.Craft.Count == 1;
                        bool snappedBelow = vab.Craft.TrySnapCarryTo(0, preferAbove: false);
                        bool reattachedBelow = snappedBelow
                            && Math.Abs(vab.Craft.CarryBaseY - (first.BaseY - secondDef.Length)) < 1e-9;
                        bool confirmedBelow = vab.Craft.ConfirmCarry() is not null && vab.Craft.Count == 2;
                        VabPartPlacement moved = vab.Craft.Parts[1];

                        bool pickedCancelRestore;
                        if (vab.Craft.TryPickUpPart(1))
                        {
                            int beforeCancel = vab.Craft.Count;
                            vab.Craft.CancelCarry();
                            VabPartPlacement restored = vab.Craft.Parts[^1];
                            pickedCancelRestore = beforeCancel == 1 && !vab.Craft.IsCarrying && vab.Craft.Count == 2
                                && restored == moved;
                        }
                        else
                        {
                            pickedCancelRestore = false;
                        }

                        double yawBefore = vab.Camera.Yaw;
                        double focusBefore = vab.Camera.FocusY;
                        double distanceBefore = vab.Camera.Distance;
                        vab.Camera.Orbit(80.0, 0.0);
                        bool yawChanged = Math.Abs(vab.Camera.Yaw - yawBefore) > 1e-6;
                        vab.Camera.Elevate(1.0);
                        bool elevated = vab.Camera.FocusY > focusBefore;
                        vab.Camera.Zoom(1.0);
                        bool zoomed = vab.Camera.Distance < distanceBefore;
                        bool cameraInside = Math.Abs(vab.Camera.EyeX) <= VabRoom.HalfWidth
                            && Math.Abs(vab.Camera.EyeZ) <= VabRoom.HalfDepth
                            && vab.Camera.EyeY > 0.0 && vab.Camera.EyeY < VabRoom.Height;

                        bool pass = placedSecond && pickedUp && reattachedBelow && confirmedBelow
                            && pickedCancelRestore && yawChanged && elevated && zoomed && cameraInside;
                        Log.Info($"[vab-test] {(pass ? "PASS" : "FAIL")} placedSecond={placedSecond} " +
                                 $"pickedUp={pickedUp} reattachedBelow={reattachedBelow} confirmedBelow={confirmedBelow} " +
                                 $"pickedCancelRestore={pickedCancelRestore} yawChanged={yawChanged} elevated={elevated} " +
                                 $"zoomed={zoomed} cameraInside={cameraInside} count={vab.Craft.Count}");
                        vabTestDone = true;
                    }
                }

                if (vabToolsTest && !vabToolsTestDone && Log.Frame == 12)
                {
                    vabToolsTestDone = true;
                    vab.Craft.Clear();
                    vab.ClosePartMenu();
                    vab.Craft.SetSymmetryCount(4);
                    vab.Craft.SetSurfaceAngleSnapDegrees(15.0);

                    PartDefinition tankDef = PartCatalog.Require("tsp-tank-3m");
                    PartDefinition engineDef = PartCatalog.Require("tsp-engine-3m");
                    vab.OnSidebarPartPressed(tankDef);
                    // 空场景第一个零件直接放中心：不进入携带，数量直接 +1。
                    bool rootPlaced = vab.Craft.Count == 1 && !vab.Craft.IsCarrying
                        && Math.Abs(vab.Craft.Parts[0].CenterY(tankDef) - (VabRoom.Height * 0.5)) < 1e-6;
                    vab.OnSidebarPartPressed(engineDef);
                    bool snapped = vab.Craft.TrySnapCarryByRay(
                        new Double3(10.0, VabRoom.Height * 0.5, 0.0), new Double3(-1.0, 0.0, 0.0), out int hitIndex);
                    bool placed = snapped && vab.Craft.ConfirmCarry() is not null;
                    double radius = 1.5 + 1.5 + 0.02;
                    bool symmetric = vab.Craft.Count == 5;
                    if (symmetric)
                    {
                        for (int i = 1; i <= 4 && symmetric; i++)
                        {
                            VabPartPlacement p = vab.Craft.Parts[i];
                            double r = Math.Sqrt((p.X * p.X) + (p.Z * p.Z));
                            if (Math.Abs(r - radius) > 0.02) symmetric = false;
                        }
                    }

                    bool resourceEdited = vab.Craft.SetPartResource(0, ResourceType.LiquidHydrogen, 100.0)
                        && vab.Craft.SetPartResource(0, ResourceType.LiquidOxygen, 500.0);
                    vab.PartMenuIndex = 0;
                    vab.PartMenuPos = new float2(340f, 110f);
                    vab.Tool = VabToolMode.Move;
                    vab.IncludeConnected = true;
                    vab.Craft.SelectPart(1);

                    // 对称组联动：四个副本同组；平移选中副本（在 +Z 径向）时四份一起沿各自径向外移 0.5 m
                    // （对称性保持：四份半径都 +0.5、角间距仍 90°），再挪回去。
                    bool groupSynced = vab.Craft.GetSymmetryGroup(1).Count == 4
                        && vab.Craft.IsSymmetricPart(4);
                    vab.Craft.SelectPart(2);
                    bool movedAll = vab.Craft.TranslateSelected(0.0, 0.0, 0.5, includeConnected: true);
                    for (int i = 0; i < 4; i++)
                    {
                        VabPartPlacement movedPart = vab.Craft.Parts[i + 1];
                        double movedRadius = Math.Sqrt((movedPart.X * movedPart.X) + (movedPart.Z * movedPart.Z));
                        movedAll &= Math.Abs(movedRadius - radius - 0.5) < 1e-4;
                    }

                    vab.Craft.TranslateSelected(0.0, 0.0, -0.5, includeConnected: true);
                    vab.Craft.SelectPart(1);

                    // 三轴手柄：选中后能投影出 X/Y/Z 三根轴（移动）或三个环（旋转）。
                    ViewerCamera gizmoCamera = VabCameraNow();
                    bool gizmoBuilt = TryBuildVabGizmo(vab, vab.Craft, gizmoCamera, host.Width, host.Height,
                        out _, out _, out VabGizmoView gizmoCheck) && gizmoCheck.Visible
                        && gizmoCheck.AxisValid[0] && gizmoCheck.AxisValid[1] && gizmoCheck.AxisValid[2];

                    bool pass = rootPlaced && snapped && hitIndex == 0 && placed && symmetric && resourceEdited
                        && vab.Craft.SymmetryCount == 4 && vab.Craft.SelectedPart == 1
                        && groupSynced && movedAll && gizmoBuilt;
                    Log.Info($"[vab-tools-test] {(pass ? "PASS" : "FAIL")} rootPlaced={rootPlaced} snapped={snapped} placed={placed} " +
                             $"parts={vab.Craft.Count} symmetric={symmetric} resourceEdited={resourceEdited} " +
                             $"menu={vab.PartMenuIndex} tool={vab.Tool} selected={vab.Craft.SelectedPart} " +
                             $"groupSynced={groupSynced} movedAll={movedAll} gizmoBuilt={gizmoBuilt}");
                }
                else if (vabToolsTest && vabToolsTestDone && Log.Frame == 16 && vab.Tool == VabToolMode.Move)
                {
                    // 截图用：切到 ROTATE 并收起资源菜单，展示旋转三轴环（对准选中件中心）与仅选中件高亮。
                    vab.Tool = VabToolMode.Rotate;
                    vab.GizmoAxis = -1;
                    vab.GizmoHasPivot = false;
                    vab.ClosePartMenu();
                    vab.Craft.SelectPart(1);
                }
                else if (vabToolsTest && vabToolsTestDone && Log.Frame == 18 && vab.Tool == VabToolMode.Rotate)
                {
                    // 自检：绕 Z 轴旋转选中件，验证姿态真的改变（部件倾斜，而不是保持竖直）。
                    bool tilted = vab.Craft.RotateSelected(VabAxis.Z, 0.6, includeConnected: false);
                    Log.Info($"[vab-tools-test] tilt {tilted} q={vab.Craft.Parts[1].EffectiveRotation}");
                }

                if (vabLaunchTest && Log.Frame == 30)
                {
                    // 无人值守：保存 craft 并走 LAUNCH 流程切到飞行（后续帧截图/日志验证在飞船上）。
                    if (SaveVabCraft()) launchRequested = true;
                    Log.Info($"[vab-launch-test] frame30 saved={vab.Status} launch={launchRequested} parts={vab.Craft.Count}");
                }

                VabGizmoView? vabGizmo = null;
                if (vab.MenuOpen)
                {
                    if (clicked)
                    {
                        if (VabUi.HitMenuButton(0, mouse, host.Width, host.Height, uiScale))
                        {
                            vab.MenuOpen = false;
                            Program.UiClickHook?.Invoke();
                        }
                        else if (VabUi.HitMenuButton(1, mouse, host.Width, host.Height, uiScale))
                        {
                            Program.UiClickHook?.Invoke();
                            requestExit = true;
                        }
                    }
                }
                else
                {
                    if (vab.PartMenuIndex >= vab.Craft.Count)
                        vab.ClosePartMenu();
                    if (vab.ResourceDragPart >= 0 && !mouseDown)
                        vab.ResourceDragPart = -1;

                    VabUi.VabToolbarLayout toolbar = VabUi.BuildToolbar(host.Width, host.Height, uiScale);
                    bool overSidebar = VabUi.IsOverSidebar(mouse.X, mouse.Y, host.Height, uiScale);
                    bool overButtons = VabUi.IsOverTopButtons(mouse, host.Width, uiScale);
                    bool overExit = VabUi.HitExitButton(mouse, host.Width, uiScale);
                    bool overToolbar = VabUi.IsOverToolbar(mouse, host.Width, host.Height, uiScale);
                    IReadOnlyList<VabStageGroup> vabStageGroups = vab.Craft.GetStageGroups();
                    bool overStaging = VabUi.IsOverStaging(mouse, host.Width, uiScale, vabStageGroups);
                    VabUi.VabPartMenuLayout? partMenu = vab.PartMenuIndex >= 0 && vab.PartMenuIndex < vab.Craft.Count
                        ? VabUi.BuildPartMenu(vab.Craft, vab.PartMenuIndex, vab.PartMenuPos, host.Width, host.Height, uiScale)
                        : null;
                    bool overPartMenu = partMenu is not null && partMenu.Panel.Contains(mouse);
                    bool overDeleteZone = vab.Craft.IsCarrying
                        && VabUi.IsOverDeleteZone(mouse, host.Width, host.Height, uiScale);
                    VabUi.VabPartInfoLayout? infoLayout = vab.SidebarInfoIndex >= 0 && vab.SidebarInfoIndex < vabParts.Count
                        ? VabUi.BuildPartInfo(vabParts[vab.SidebarInfoIndex], vab.SidebarInfoPos,
                            host.Width, host.Height, uiScale)
                        : null;
                    bool overInfo = infoLayout is not null && infoLayout.Panel.Contains(mouse);
                    bool overCanvas = !overSidebar && !overButtons && !overStaging && !overToolbar
                        && !overPartMenu && !overDeleteZone && !overInfo;

                    if (clicked && vab.SidebarInfoIndex >= 0 && !overInfo)
                        vab.CloseSidebarInfo();

                    if (clicked && overInfo)
                    {
                        if (infoLayout!.Close.Contains(mouse))
                            vab.CloseSidebarInfo();
                    }
                    else if (clicked && overDeleteZone && vab.Craft.IsCarrying)
                    {
                        // 携带模式不再按住拖动：光标移到删除区点一下即可删除（根部件也走这条路）。
                        bool fromScene = vab.Craft.CarriedFromScene;
                        vab.Craft.DeleteCarried();
                        vab.ClosePartMenu();
                        vab.Status = fromScene ? "Part deleted" : "Part discarded";
                        Log.Info($"[vab] delete carried fromScene={fromScene} remaining={vab.Craft.Count}");
                    }
                    else if (clicked && overExit)
                    {
                        Program.UiClickHook?.Invoke();
                        requestExit = true;
                    }
                    else if (clicked && VabUi.HitLoadButton(mouse, host.Width, uiScale))
                    {
                        Program.UiClickHook?.Invoke();
                        if (File.Exists(VabCraftPath))
                        {
                            try
                            {
                                vab.Craft.LoadCraft(VabCraftPath);
                                vab.ClosePartMenu();
                                vab.PickCenterMode = false;
                                vab.Tool = VabToolMode.None;
                                vab.GizmoAxis = -1;
                                vab.GizmoHasPivot = false;
                                vab.Status = $"Loaded {VabCraftPath}";
                                Log.Info($"[vab] loaded parts={vab.Craft.Count} path={VabCraftPath}");
                            }
                            catch (Exception exception)
                            {
                                vab.Status = "Load failed";
                                Log.Warn($"[vab] load failed: {exception.Message}");
                            }
                        }
                        else
                        {
                            vab.Status = "No saved craft";
                        }
                    }
                    else if (clicked && VabUi.HitSaveButton(mouse, host.Width, uiScale))
                    {
                        Program.UiClickHook?.Invoke();
                        SaveVabCraft();
                    }
                    else if (clicked && VabUi.HitLaunchButton(mouse, host.Width, uiScale))
                    {
                        Program.UiClickHook?.Invoke();
                        if (SaveVabCraft()) launchRequested = true;
                    }
                    else if (clicked && overStaging)
                    {
                        if (VabUi.HitStagingButton(mouse, host.Width, uiScale, vabStageGroups,
                                out int stagePart, out int stageDir)
                            && vab.Craft.MovePartStage(stagePart, stageDir))
                        {
                            Program.UiClickHook?.Invoke();
                            vab.Status = $"Stage moved (part {stagePart})";
                            Log.Info($"[vab] stage moved part={stagePart} dir={stageDir} " +
                                     $"groups={vab.Craft.GetStageGroups().Count}");
                        }
                    }
                    else if (clicked && overToolbar && !vab.Craft.IsCarrying)
                    {
                        if (toolbar.Move.Contains(mouse))
                        {
                            Program.UiClickHook?.Invoke();
                            vab.Tool = vab.Tool == VabToolMode.Move ? VabToolMode.None : VabToolMode.Move;
                            vab.GizmoAxis = -1;
                            vab.GizmoHasPivot = false;
                            vab.Craft.ClearSelection();
                            vab.Status = $"Tool: {vab.Tool}";
                        }
                        else if (toolbar.Rotate.Contains(mouse))
                        {
                            Program.UiClickHook?.Invoke();
                            vab.Tool = vab.Tool == VabToolMode.Rotate ? VabToolMode.None : VabToolMode.Rotate;
                            vab.GizmoAxis = -1;
                            vab.GizmoHasPivot = false;
                            vab.Craft.ClearSelection();
                            vab.Status = $"Tool: {vab.Tool}";
                        }
                        else if (toolbar.WithConnected.Contains(mouse))
                        {
                            Program.UiClickHook?.Invoke();
                            vab.IncludeConnected = !vab.IncludeConnected;
                            vab.Status = vab.IncludeConnected ? "Move/rotate: with attached parts" : "Move/rotate: single part";
                        }
                    }
                    else if (clicked && overSidebar)
                    {
                        VabUi.VabSidebarToolsLayout sbTools = VabUi.BuildSidebarTools(host.Height, uiScale);
                        vab.CloseSidebarInfo();
                        if (sbTools.SymMinus.Contains(mouse))
                        {
                            vab.Craft.SetSymmetryCount(vab.Craft.SymmetryCount - 1);
                            vab.Status = $"Symmetry x{vab.Craft.SymmetryCount}";
                        }
                        else if (sbTools.SymPlus.Contains(mouse))
                        {
                            vab.Craft.SetSymmetryCount(vab.Craft.SymmetryCount + 1);
                            vab.Status = $"Symmetry x{vab.Craft.SymmetryCount}";
                        }
                        else if (sbTools.Center.Contains(mouse))
                        {
                            vab.Craft.SetSymmetryCenterToRoot();
                            vab.PickCenterMode = false;
                            vab.Status = "Symmetry axis: root";
                        }
                        else if (sbTools.Pick.Contains(mouse))
                        {
                            vab.PickCenterMode = !vab.PickCenterMode;
                            if (vab.PickCenterMode)
                            {
                                vab.Tool = VabToolMode.None;
                                vab.GizmoAxis = -1;
                                vab.GizmoHasPivot = false;
                                vab.Craft.ClearSelection();
                            }
                        }
                        else if (sbTools.Angle.Contains(mouse))
                        {
                            CycleAngleSnap(1);
                        }
                        else if (!vab.Craft.IsCarrying)
                        {
                            int item = VabUi.HitSidebarItem(mouse, vabParts.Count, host.Height,
                                vab.SidebarScrollRow, uiScale);
                            if (item >= 0)
                            {
                                vab.ClosePartMenu();
                                vab.ResourceDragPart = -1;
                                vab.PickCenterMode = false;
                                vab.Tool = VabToolMode.None;
                                vab.GizmoAxis = -1;
                                vab.GizmoHasPivot = false;
                                vab.Craft.ClearSelection();
                                bool placedFirst = vab.OnSidebarPartPressed(vabParts[item]);
                                if (placedFirst)
                                {
                                    vab.Status = "First part placed at center";
                                    Log.Info($"[vab] first part placed at center id={vabParts[item].Id} parts={vab.Craft.Count}");
                                    gameAudio.PlayVabSnap();
                                }
                                else if (vab.Craft.IsCarrying)
                                {
                                    gameAudio.PlayVabPick();
                                }
                            }
                        }
                    }

                    if (!requestExit && !launchRequested)
                    {
                        ViewerCamera pickCamera = VabCameraNow();
                        bool hasRay = TryVabMouseRay(mouse, pickCamera, host.Width, host.Height, out Double3 rayDir);

                        // ── 三轴手柄：选中部件的 X/Y/Z 箭头（移动）或轴环（旋转）──
                        Double3 gizmoPivot = default;
                        double gizmoSize = 0.0;
                        VabGizmoView? gizmoForHit = null;
                        if (TryBuildVabGizmo(vab, vab.Craft, pickCamera, host.Width, host.Height,
                                out gizmoPivot, out gizmoSize, out VabGizmoView builtGizmo))
                        {
                            gizmoForHit = builtGizmo;
                        }

                        int gizmoHover = -1;
                        if (gizmoForHit is not null && vab.GizmoAxis < 0 && overCanvas && !vab.Craft.IsCarrying)
                            gizmoHover = HitVabGizmo(gizmoForHit, mouse, uiScale);

                        // 部件右键菜单：拖资源条改装填量；点面板外关闭菜单（并照常处理画布点击）。
                        if (partMenu is not null)
                        {
                            if (vab.ResourceDragPart == vab.PartMenuIndex && vab.ResourceDragPart >= 0 && mouseDown)
                            {
                                foreach ((ResourceType type, VabUi.VabRect bar, _, double capacity) in partMenu.Rows)
                                {
                                    if (type != vab.ResourceDragType || bar.Width <= 0f) continue;
                                    float fraction = Math.Clamp((mouse.X - bar.Min.X) / bar.Width, 0f, 1f);
                                    vab.Craft.SetPartResource(vab.ResourceDragPart, type, fraction * capacity);
                                    break;
                                }
                            }

                            if (clicked)
                            {
                                if (partMenu.Close.Contains(mouse))
                                {
                                    Program.UiClickHook?.Invoke();
                                    vab.ClosePartMenu();
                                }
                                else if (overPartMenu)
                                {
                                    foreach ((ResourceType type, VabUi.VabRect bar, _, double capacity) in partMenu.Rows)
                                    {
                                        if (!bar.Contains(mouse) || bar.Width <= 0f) continue;
                                        vab.ResourceDragPart = vab.PartMenuIndex;
                                        vab.ResourceDragType = type;
                                        float fraction = Math.Clamp((mouse.X - bar.Min.X) / bar.Width, 0f, 1f);
                                        vab.Craft.SetPartResource(vab.PartMenuIndex, type, fraction * capacity);
                                        break;
                                    }
                                }
                                else
                                {
                                    vab.ClosePartMenu();
                                }
                            }
                        }

                        // 携带中：鼠标射线指向已放部件 → 吸附到它的顶部/底部节点；没指到 → 自由预览跟随鼠标。
                        if (vab.Craft.IsCarrying && overCanvas && hasRay)
                        {
                            if (!vab.Craft.TrySnapCarryByRay(pickCamera.Eye, rayDir, out _))
                            {
                                Double3 planePoint = new(0.0, vab.Camera.FocusY, 0.0);
                                if (TryVabPlaneHit(pickCamera, rayDir, planePoint, out Double3 freeHit))
                                    vab.Craft.MoveCarryFree(freeHit.X, freeHit.Y, freeHit.Z);
                            }
                        }

                        // 画布左键
                        if (clicked && overCanvas)
                        {
                            if (vab.PickCenterMode)
                            {
                                if (hasRay && vab.Craft.Raycast(pickCamera.Eye, rayDir, out int centerHit, out _)
                                    && vab.Craft.SetSymmetryCenterToPart(centerHit))
                                {
                                    vab.PickCenterMode = false;
                                    vab.Status = $"Symmetry axis: part {centerHit + 1}";
                                    Log.Info($"[vab] symmetry center = part {centerHit}");
                                }
                            }
                            else if (vab.Craft.IsCarrying)
                            {
                                // 点击放置：吸附到节点就按节点接上，没吸附就自由放在光标位置。
                                if (vab.Craft.ConfirmCarry() is not null)
                                {
                                    gameAudio.PlayVabSnap();
                                    vab.Status = "Part placed";
                                }
                            }
                            else if (altDown && hasRay
                                && vab.Craft.Raycast(pickCamera.Eye, rayDir, out int copyHit, out _))
                            {
                                // Alt+左键：复制该部件及全部子部件进入携带（原件留在原地），再点击画面放置。
                                vab.ClosePartMenu();
                                if (vab.TryPickUpCopy(copyHit))
                                {
                                    vab.Status = "Copied part - click to place";
                                    Log.Info($"[vab] copy part part={copyHit} parts={vab.Craft.Count} carried={vab.Craft.CarriedParts.Count}");
                                    gameAudio.PlayVabPick();
                                }
                            }
                            else if (vab.Tool != VabToolMode.None && gizmoHover >= 0)
                            {
                                // 点在手柄上：开始拖这根轴（不是直接拿起部件）。只有能求出起始参数/角度才进入拖拽，
                                // 轴与视线近乎平行时直接忽略这次按下，避免下一帧算出巨大的跳变。
                                Double3 axisDir = gizmoHover switch
                                {
                                    0 => Double3.UnitX,
                                    1 => Double3.UnitY,
                                    _ => Double3.UnitZ,
                                };
                                bool gizmoRotate = vab.Tool == VabToolMode.Rotate;
                                bool started = false;
                                if (hasRay)
                                {
                                    if (gizmoRotate)
                                    {
                                        if (TryVabAxisAngle(pickCamera, rayDir, gizmoPivot, gizmoHover, out double startAngle))
                                        {
                                            vab.GizmoRotate = true;
                                            vab.GizmoLastValue = startAngle;
                                            vab.GizmoRotationRaw = 0.0;
                                            vab.GizmoAppliedAngle = 0.0;
                                            started = true;
                                        }
                                    }
                                    else if (TryVabAxisParam(pickCamera, rayDir, gizmoPivot, axisDir, out double startParam))
                                    {
                                        vab.GizmoRotate = false;
                                        vab.GizmoLastValue = startParam;
                                        started = true;
                                    }
                                }

                                if (started)
                                {
                                    vab.GizmoAxis = gizmoHover;
                                    // MOVE 拖动固定抓取轴心：按下这一帧的部件中心。之后每帧都用它算参数，
                                    // 不能每帧拿移动后的部件中心重算（否则部件会在抓点两侧来回跳）。
                                    vab.GizmoPivotX = gizmoPivot.X;
                                    vab.GizmoPivotY = gizmoPivot.Y;
                                    vab.GizmoPivotZ = gizmoPivot.Z;
                                    vab.GizmoSize = gizmoSize;
                                    vab.GizmoStartParam = vab.GizmoLastValue;
                                    // 已施加的位移从 0 开始（之前错填成 startParam：按下帧就立刻把部件往反方向
                                    // 跳了 startParam，抓着箭头尖端起步就是 4~5 m 的平移，手柄永远偏一大截）。
                                    vab.GizmoAppliedParam = 0.0;
                                    vab.GizmoHasPivot = true;
                                    vab.Status = $"Gizmo {vab.GizmoAxis} axis";
                                }
                            }
                            else if (vab.Tool != VabToolMode.None)
                            {
                                // 工具模式下点部件只切换选中；点空白保持当前选中（左键拖空白是转视角，不能顺手把选中清掉）。
                                if (hasRay && vab.Craft.Raycast(pickCamera.Eye, rayDir, out int selectHit, out _))
                                {
                                    vab.Craft.SelectPart(selectHit);
                                    vab.Status = $"Selected part {selectHit + 1}";
                                }
                            }
                            else if (hasRay && vab.Craft.Raycast(pickCamera.Eye, rayDir, out int hitIndex, out _))
                            {
                                vab.ClosePartMenu();
                                if (vab.TryPickUp(hitIndex))
                                    gameAudio.PlayVabPick();
                            }
                        }

                        // 三轴手柄拖动：沿轴线平移 / 绕轴环旋转（松开即结束）。
                        if (vab.GizmoAxis >= 0)
                        {
                            if (!mouseDown || vab.Craft.IsCarrying || vab.Craft.SelectedPart < 0)
                            {
                                vab.GizmoAxis = -1;
                                vab.GizmoHasPivot = false;
                            }
                            else if (hasRay && TryBuildVabGizmo(vab, vab.Craft, pickCamera, host.Width, host.Height,
                                         out Double3 dragPivotCurrent, out _, out _,
                                         vab.GizmoHasPivot ? vab.GizmoSize : 0.0))
                            {
                                // MOVE 用按下时固定的轴心；ROTATE 仍用部件中心（旋转是原地姿态变化，中心不动）。
                                Double3 dragPivot = vab.GizmoHasPivot
                                    ? new Double3(vab.GizmoPivotX, vab.GizmoPivotY, vab.GizmoPivotZ)
                                    : dragPivotCurrent;
                                int axis = vab.GizmoAxis;
                                if (vab.GizmoRotate)
                                {
                                    if (TryVabAxisAngle(pickCamera, rayDir, dragPivot, axis, out double angle))
                                    {
                                        // 累计原始角度，再按 ANGLE 步长吸附：旋转工具也遵守角度限制（0=不吸附）。
                                        double deltaRaw = NormalizeVabAngle(angle - vab.GizmoLastValue);
                                        vab.GizmoRotationRaw += deltaRaw;
                                        vab.GizmoLastValue = angle;
                                        double target = VabCraft.SnapRotationAngle(
                                            vab.GizmoRotationRaw, vab.Craft.SurfaceAngleSnapDegrees);
                                        double delta = target - vab.GizmoAppliedAngle;
                                        if (Math.Abs(delta) > 1e-6)
                                        {
                                            if (vab.Craft.RotateSelected((VabAxis)axis, delta, vab.IncludeConnected))
                                                vab.GizmoAppliedAngle = target;
                                        }
                                    }
                                }
                                else
                                {
                                    Double3 axisDir = axis switch
                                    {
                                        0 => Double3.UnitX,
                                        1 => Double3.UnitY,
                                        _ => Double3.UnitZ,
                                    };
                                    if (TryVabAxisParam(pickCamera, rayDir, dragPivot, axisDir, out double param))
                                    {
                                        // 累计位移：当前参数相对按下时参数的差；再减去已施加的量，只挪增量。
                                        double target = param - vab.GizmoStartParam;
                                        double delta = target - vab.GizmoAppliedParam;
                                        if (Math.Abs(delta) > 1e-7)
                                        {
                                            if (vab.Craft.TranslateSelected(axisDir.X * delta, axisDir.Y * delta,
                                                    axisDir.Z * delta, vab.IncludeConnected))
                                            {
                                                vab.GizmoAppliedParam = target;
                                                vab.GizmoLastValue = param;
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        // 右键：携带中取消携带；零件栏上打开零件信息框；画布上对部件打开资源菜单。
                        if (rightClicked)
                        {
                            if (vab.Craft.IsCarrying)
                            {
                                vab.CancelCarry();
                                gameAudio.PlayVabCancel();
                                vab.ClosePartMenu();
                                vab.CloseSidebarInfo();
                            }
                            else if (overSidebar && VabUi.BuildSidebarTools(host.Height, uiScale).Angle.Contains(mouse))
                            {
                                CycleAngleSnap(-1);
                                vab.CloseSidebarInfo();
                            }
                            else if (overSidebar)
                            {
                                int infoItem = VabUi.HitSidebarItem(mouse, vabParts.Count, host.Height,
                                    vab.SidebarScrollRow, uiScale);
                                if (infoItem >= 0)
                                {
                                    vab.ClosePartMenu();
                                    vab.ResourceDragPart = -1;
                                    vab.SidebarInfoIndex = infoItem;
                                    vab.SidebarInfoPos = mouse;
                                }
                                else
                                {
                                    vab.CloseSidebarInfo();
                                }
                            }
                            else if (overInfo)
                            {
                                // 信息框内部右键不处理。
                            }
                            else if (hasRay && overCanvas)
                            {
                                vab.CloseSidebarInfo();
                                if (vab.Craft.Raycast(pickCamera.Eye, rayDir, out int menuHit, out _))
                                {
                                    vab.PartMenuIndex = menuHit;
                                    vab.PartMenuPos = mouse;
                                    vab.ResourceDragPart = -1;
                                }
                                else
                                {
                                    vab.ClosePartMenu();
                                }
                            }
                            else if (!overPartMenu)
                            {
                                vab.ClosePartMenu();
                                vab.CloseSidebarInfo();
                            }
                        }
                    }
                }

                if (vabScrollTest && Log.Frame == 10)
                {
                    vab.Craft.Clear();
                    vab.Tool = VabToolMode.None;
                    vab.ClosePartMenu();
                    vab.CloseSidebarInfo();

                    int count = vabParts.Count;
                    int totalRows = (count + 2) / 3;
                    int visibleRows = VabUi.SidebarVisibleRows(host.Height, uiScale);
                    int maxScroll = VabUi.MaxSidebarScrollRow(count, host.Height, uiScale);
                    int clamped = VabUi.ClampSidebarScroll(999, count, host.Height, uiScale);
                    int probeIndex = clamped * 3 + 1;
                    (float2 pMin, float2 pMax) = VabUi.ItemRect(probeIndex, clamped, uiScale);
                    var probeMouse = new float2((pMin.X + pMax.X) * 0.5f, (pMin.Y + pMax.Y) * 0.5f);
                    int hit = VabUi.HitSidebarItem(probeMouse, count, host.Height, clamped, uiScale);

                    int sepIndex = -1;
                    for (int i = 0; i < count; i++)
                    {
                        if (vabParts[i].Id == "tsp-side-separator-3m")
                        {
                            sepIndex = i;
                            break;
                        }
                    }

                    bool sideSeparatorPresent = sepIndex >= 0;
                    bool sideSeparatorModel = partModels is not null && partModels.ContainsKey("tsp-side-separator-3m");
                    VabUi.VabPartInfoLayout? info = null;
                    bool infoBuilt = false;
                    if (sepIndex >= 0)
                    {
                        info = VabUi.BuildPartInfo(vabParts[sepIndex], new float2(120f, 240f),
                            host.Width, host.Height, uiScale);
                        infoBuilt = info.Preview.Width > 40f * uiScale
                            && info.DescriptionLines.Count > 0
                            && info.Modules.Count == vabParts[sepIndex].Modules.Count
                            && info.Panel.Max.Y <= host.Height;
                    }

                    int scrollTo = sepIndex >= 0
                        ? Math.Clamp((sepIndex / 3) - 1, 0, maxScroll)
                        : 0;
                    int slotCount = VabUi.FillIconSlots(vabParts, host.Height, scrollTo, uiScale, vabIconSlots);
                    int expectedSlots = Math.Min(visibleRows * 3, count - (scrollTo * 3));
                    bool pass = count >= 18 && totalRows > visibleRows && maxScroll > 0
                        && clamped == maxScroll && hit == probeIndex
                        && slotCount == expectedSlots
                        && sideSeparatorPresent && sideSeparatorModel && infoBuilt;
                    Log.Info($"[vab-scroll-test] {(pass ? "PASS" : "FAIL")} count={count} rows={totalRows} " +
                             $"visibleRows={visibleRows} maxScroll={maxScroll} clamped={clamped} hit={hit} " +
                             $"slotCount={slotCount}/{expectedSlots} sep={sepIndex} sepModel={sideSeparatorModel} " +
                             $"info={infoBuilt}");

                    vab.SidebarScrollRow = scrollTo;
                    if (sepIndex >= 0)
                    {
                        vab.SidebarInfoIndex = sepIndex;
                        vab.SidebarInfoPos = new float2(120f, 260f);
                    }
                }

                if (vabNodeTest && Log.Frame == 10)
                {
                    vab.Craft.Clear();
                    vab.Craft.SetSymmetryCount(1);
                    vab.Tool = VabToolMode.None;
                    vab.ClosePartMenu();

                    // 根贮箱倾斜 30°；再拿一个贮箱接到它的顶部节点 → 子件应顺着倾斜 30°。
                    vab.Craft.BeginCarry("tsp-tank-3m");
                    vab.Craft.MoveCarryFree(0.0, VabRoom.Height * 0.5, 0.0);
                    bool rootPlaced = vab.Craft.ConfirmCarry() is not null;
                    vab.Craft.SelectPart(0);
                    bool tilted = vab.Craft.RotateSelected(VabAxis.Z, 30.0 * Math.PI / 180.0, includeConnected: false);
                    vab.Craft.BeginCarry("tsp-tank-3m");
                    bool childSnapped = vab.Craft.TrySnapCarryTo(0, preferAbove: true);
                    VabPartPlacement? childPlaced = childSnapped ? vab.Craft.ConfirmCarry() : null;
                    bool tiltedWithChild = false;
                    if (childPlaced is not null)
                    {
                        Quat rootR = vab.Craft.Parts[0].EffectiveRotation;
                        Quat childR = vab.Craft.Parts[1].EffectiveRotation;
                        Double3 a = rootR.Rotate(Double3.UnitY);
                        Double3 b = childR.Rotate(Double3.UnitY);
                        tiltedWithChild = Math.Abs(a.X - b.X) < 1e-5 && Math.Abs(a.Y - b.Y) < 1e-5
                            && Math.Abs(a.Z - b.Z) < 1e-5;
                    }

                    // 再拿一个头锥吸附到倾斜贮箱的顶部节点并保持携带，供截图看节点标记。
                    vab.Craft.BeginCarry("tsp-nose-3m");
                    bool noseSnapped = vab.Craft.TrySnapCarryTo(1, preferAbove: true);
                    IReadOnlyList<VabConnectionNode> nodes = vab.Craft.GetCarryNodes();
                    // 根贮箱底（空闲）、子贮箱顶（目标节点高亮）、拿取头锥仅底部节点（头锥无顶部节点，吸附高亮）。
                    bool nodesShown = nodes.Count == 3
                        && nodes.Any(n => !n.IsCarried && !n.IsSnapped)
                        && nodes.Any(n => n.IsCarried && n.IsSnapped)
                        && nodes.Where(n => n.IsCarried).All(n => n.Side == VabNodeSide.Bottom);

                    bool pass = rootPlaced && tilted && childSnapped && childPlaced is not null
                        && tiltedWithChild && noseSnapped && nodesShown;
                    Log.Info($"[vab-node-test] {(pass ? "PASS" : "FAIL")} rootPlaced={rootPlaced} tilted={tilted} " +
                             $"childSnapped={childSnapped} tiltedWithChild={tiltedWithChild} noseSnapped={noseSnapped} " +
                             $"nodes={nodes.Count} nodesShown={nodesShown}");
                }

                ViewerCamera vabCamera = VabCameraNow();

                // 最终绘制用的三轴手柄（拖动后部件位置已更新，重新投影一次让箭头跟着走）。
                if (!vab.MenuOpen && TryBuildVabGizmo(vab, vab.Craft, vabCamera, host.Width, host.Height,
                        out _, out _, out VabGizmoView drawGizmo,
                        vab.GizmoHasPivot ? vab.GizmoSize : 0.0))
                {
                    drawGizmo.ActiveAxis = vab.GizmoAxis;
                    drawGizmo.HoverAxis = vab.GizmoAxis >= 0
                        ? vab.GizmoAxis
                        : (vab.Craft.IsCarrying ? -1 : HitVabGizmo(drawGizmo, ImGui.GetIO().MousePos, uiScale));
                    vabGizmo = drawGizmo;
                }

                // 拿取部件时显示连接节点：已放部件的每个空闲节点 + 拿取件根节点的两个节点。
                List<VabNodeMarkerView>? vabNodeMarkers = null;
                if (!vab.MenuOpen && vab.Craft.IsCarrying)
                {
                    vabNodeMarkers = new List<VabNodeMarkerView>();
                    foreach (VabConnectionNode node in vab.Craft.GetCarryNodes())
                    {
                        var position = new Double3(node.X, node.Y, node.Z);
                        var tip = position + (new Double3(node.NormalX, node.NormalY, node.NormalZ) * 0.45);
                        if (TryProjectVabPoint(vabCamera, position, host.Width, host.Height, out float2 nodePx)
                            && TryProjectVabPoint(vabCamera, tip, host.Width, host.Height, out float2 tipPx))
                        {
                            vabNodeMarkers.Add(new VabNodeMarkerView(nodePx, tipPx, node.IsCarried, node.IsSnapped));
                        }
                    }
                }

                VabUi.Draw(host.Width, host.Height, uiScale, vab, vabParts, vabGizmo, vabNodeMarkers);

                extract.BeginVabFrame(vabCamera, fovY, near: 0.05, far: 300.0);
                extract.AddVabRoom(vabCamera.Eye);

                for (int placedIndex = 0; placedIndex < vab.Craft.Count; placedIndex++)
                {
                    VabPartPlacement placed = vab.Craft.Parts[placedIndex];
                    bool highlighted = (vab.Tool != VabToolMode.None && vab.Craft.IsSelectedGroupMember(placedIndex))
                                       || vab.PartMenuIndex == placedIndex;
                    PartDefinition placedDefinition = PartCatalog.Require(placed.PartId);
                    extract.AddVabPart(placed.PartId, placed.BottomPoint(placedDefinition),
                        vabCamera.Eye, highlighted, placed.EffectiveRotation);
                }

                // 自动级间段罩（套在"正下方是分离环"的发动机外面）：与飞行装配体同一套生成规则。
                foreach (VabInterstagePlacement shroud in vab.Craft.GetInterstages())
                {
                    extract.AddVabInterstage(
                        new Double3(shroud.X, shroud.BaseY, shroud.Z),
                        shroud.OuterRadius, shroud.InnerRadius, shroud.Length, vabCamera.Eye);
                }

                if (vab.Craft.IsCarrying)
                {
                    foreach (VabPartPlacement carried in vab.Craft.CarriedParts)
                    {
                        PartDefinition carriedDefinition = PartCatalog.Require(carried.PartId);
                        extract.AddVabPart(carried.PartId, carried.BottomPoint(carriedDefinition), vabCamera.Eye,
                            false, carried.EffectiveRotation);
                    }

                }

                if (!vab.MenuOpen)
                {
                    // 零件栏/信息框的 3D 预览：屏幕位置落在 VabUi 留出的正方形透明框里。
                    int iconSlotCount = VabUi.FillIconSlots(vabParts, host.Height, vab.SidebarScrollRow,
                        uiScale, vabIconSlots);
                    if (vab.SidebarInfoIndex >= 0 && vab.SidebarInfoIndex < vabParts.Count)
                    {
                        VabUi.VabPartInfoLayout info = VabUi.BuildPartInfo(
                            vabParts[vab.SidebarInfoIndex], vab.SidebarInfoPos, host.Width, host.Height, uiScale);
                        vabIconSlots[iconSlotCount++] = new RenderExtract.VabIconSlot(
                            vabParts[vab.SidebarInfoIndex].Id,
                            (info.Preview.Min.X + info.Preview.Max.X) * 0.5f,
                            (info.Preview.Min.Y + info.Preview.Max.Y) * 0.5f,
                            info.Preview.Max.X - info.Preview.Min.X,
                            info.Preview.Max.Y - info.Preview.Min.Y);
                    }

                    extract.AddVabSidebarIcons(vabCamera, fovY, host.Width, host.Height,
                        vabIconSlots.AsSpan(0, iconSlotCount));
                }

                extract.EndFrame();

                Log.Stage("imgui render");
                host.EndUiFrame();
                Log.Stage("draw");
                host.Draw(extract.Scene);
                Log.Stage("present");

                if (Log.Frame == 1)
                    Log.Info($"[boot] 首帧提交于启动后 {(Environment.TickCount64 - bootTick) / 1000.0:F2}s（{(lowQuality ? "low" : "high")} 画质）");

                if (Log.Frame >= shotFrame
                    && CaptureRequestedFrame("vab", "vab", vabCamera, simTime, 0.05, 300.0, fovY, uiPresent: true))
                    continue;

                if (framesToRun > 0 && Log.Frame >= framesToRun)
                {
                    double elapsed = now - runStartTime;
                    double fps = elapsed > 1e-6 ? framesToRun / elapsed : 0.0;
                    Log.Info($"[frames] reached {framesToRun} frames in {elapsed:F1}s ({fps:F1} fps), closing");
                    host.Window.ShouldClose = true;
                }

                if (launchRequested)
                {
                    vabActive = false;
                    vab.MenuOpen = false;
                    if (vab.Craft.IsCarrying) vab.CancelCarry();
                    ClearHeldInput();
                    dragging = false;
                    LaunchVabCraft();
                    Log.Info("[vab] launch -> flight");
                }
                else if (requestExit)
                {
                    vabActive = false;
                    vab.MenuOpen = false;
                    vab.CancelCarry();
                    menuOpen = true;
                    settingsOpen = false;
                    paused = true;
                    ClearHeldInput();
                    dragging = false;
                    Log.Info("[vab] exit -> pause menu");
                }

                consecutiveErrors = 0;
                continue;
            }

            // --stress：每帧把两套相机推到边界，并在两种视图与两种飞行相机之间来回切。
            // 存在的意义是把"某些相机/轨道组合下崩溃"这类问题逼出来——
            // 手动拖动很难恰好撞上那个组合。
            if (stress)
            {
                flightYaw = now * 3.0;
                flightPitch = Math.Sin(now * 2.0) * 1.45;
                flightDistance = 10.0 + 49_990.0 * (0.5 + 0.5 * Math.Sin(now * 1.3));

                yaw = now * 2.0;
                // 地图 pitch 仍在合法区间内来回扫，但不越过赤道面（见 MapPitchMin/Max）。
                pitch = MapPitchMin + ((Math.Sin(now * 1.7) * 0.5) + 0.5) * (MapPitchMax - MapPitchMin);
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

            // 点火期间把时间加速压到 5x 并写回挡位（见下）。
            // 理由：有限推力积分是步进的，warp 到 1e5 意味着一帧要积 1600 秒，
            // 既算不动也没有意义（燃烧本身只有几分钟）。5x 是"带发动机的物理加速档"，
            // 既看得清远点一点点抬起来，又不让显示挡位和实际速率脱节。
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

            // 发动机工作期间最高 5x（写回挡位，含义见 ClampEngineWarp）。
            ClampEngineWarp();
            if (vessel.IsBurning)
                effectiveScale = Math.Min(effectiveScale, warpRates[engineWarpMaxIndex]);

            // 物理时段锁 1x：活动船贴地/接触，或物理世界里还有清醒刚体（固定 tick 接触不能跨帧跳过）。
            // 不再有"两船接近到 120 m 就锁 1x"的粗判：接近事件由调度器预测，到接触之前自动物化。
            if (vessel.IsOnGround || (useBepu && physics.RequiresRealtime))
                effectiveScale = Math.Min(effectiveScale, 1.0);

            // 大气内再入（LocalFlight 且空气有效）限 10x：热平衡与粒子/壳层都以可观察的速度推进。
            if (vessel.Regime == PhysicsRegime.LocalFlight && vessel.AirData.Valid)
                effectiveScale = Math.Min(effectiveScale, 10.0);

            effectiveScaleNow = effectiveScale;

            // ── 不越过节点 ──
            // 高 warp 下一步就能跨过整个转移（1e5 × 0.1 s = 1e4 s 游戏时间），
            // 于是"设了节点却没烧"——捕获点火尤其明显。
            // 这里把步长钳到"节点前 2 分钟"落到一帧上，之后交给上面的降速规则去对准。
            if (!paused && !menuOpen)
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

            // 暂停（`/` 或 ESC 菜单）时冻结全部飞船操纵：既不消费油门/SAS/RCS/放置/自动对准，
            // 也不写 vessel.Control —— 否则按住 Shift/Ctrl 或 Z/X 会改 Control.Throttle，
            // SyncTo 在暂停的同一 simTime 上仍会触发 TryBeginManualThrust，发动机在暂停中开关。
            if (!paused && !menuOpen)
            {
                if (keyThrottleUp) throttle = Math.Min(1.0, throttle + frameSecondsForControl);
                if (keyThrottleDown) throttle = Math.Max(0.0, throttle - frameSecondsForControl);

                if (toggleSasRequested)
                {
                    toggleSasRequested = false;

                    // T：SAS 总开关（任意模式按 T 都关掉；关着时按 T 进入稳定模式并按当前姿态锁住）。
                    if (vessel.Sas == SasMode.Manual)
                    {
                        vessel.EngageHold();
                        ui.Say("sas hold", simTime);
                    }
                    else
                    {
                        vessel.Sas = SasMode.Manual;
                        ui.Say("sas off", simTime);
                    }
                }

                if (toggleRcsRequested)
                {
                    toggleRcsRequested = false;
                    // 当前零件目录没有 RCS 喷口：开关 RCS 不改变任何力矩，也就不提供假开关。
                    if ((vessel.Assembly?.RcsTorque ?? 0.0) > 0.0)
                    {
                        vessel.Control.RcsEnabled = !vessel.Control.RcsEnabled;
                        ui.Say(vessel.Control.RcsEnabled ? "rcs on" : "rcs off", simTime);
                    }
                    else
                    {
                        ui.Say("no rcs thrusters", simTime);
                    }
                }

                // 姿态控制（KSP 语义，见 AttitudeControl.cs 的体轴约定）：
                //   W/S 低头/抬头（W = 朝腹部 −Z 转；S = 朝背部 +Z 转），A/D 朝左/右偏航，
                //   Q/E 从尾部朝前看逆时针/顺时针滚转（E = 绕体 +Y 正向）。
                if (stageRequested)
                {
                    stageRequested = false;
                    IReadOnlyList<StageAction> fired = vessel.ActivateNextStage();
                    var stageSummary = new System.Text.StringBuilder();
                    foreach (StageAction action in fired)
                    {
                        if (stageSummary.Length > 0) stageSummary.Append(' ');
                        stageSummary.Append(action.Kind == StageActionKind.Engine ? "ENG:" : "SEP:").Append(action.PartId);
                    }

                    if (fired.Count > 0)
                    {
                        Log.Info($"[stage] fired stage={vessel.Staging!.NextStageIndex}/{vessel.Staging.StageCount} " +
                                 $"actions=[{stageSummary}] activeThrust={vessel.Thrust:F0}N");
                        SeparateFiredDecouplers(fired, simTime);
                        gameAudio.PlayStage();
                        ui.Say($"stage {stageSummary}", simTime);
                    }
                    else
                    {
                        ui.Say("no more stages", simTime);
                        Log.Info("[stage] no more stages");
                    }
                }

                vessel.Control.Pitch = (keyPitchUp ? 1.0 : 0.0) - (keyPitchDown ? 1.0 : 0.0);
                vessel.Control.Yaw = (keyYawLeft ? 1.0 : 0.0) - (keyYawRight ? 1.0 : 0.0);
                vessel.Control.Roll = (keyRollRight ? 1.0 : 0.0) - (keyRollLeft ? 1.0 : 0.0);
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

                // 有节点时自动对准：把船头指向点火方向（节点点火必须对准才会触发）。
                // 只在 SAS 关闭或已经在跟踪节点时接管——玩家手动选了 Prograde 等方向模式就尊重玩家选择，
                // 否则每帧都会被强行改回 TrackDirection（按下 V 切模式像没反应）。
                if (vessel.Node is { IsEmpty: false } burnNode)
                {
                    if (vessel.Sas is SasMode.Manual or SasMode.TrackDirection)
                    {
                        // 用 PendingBurnDirection（当前时刻的节点方向），
                        // 不是 DeltaVVector（历元时刻的向量）——见 Vessel 里的注释。
                        vessel.SasTargetDirection = vessel.PendingBurnDirection();
                        vessel.Sas = SasMode.TrackDirection;
                    }
                }
                else if (vessel.Sas == SasMode.TrackDirection)
                {
                    vessel.Sas = SasMode.Manual;
                }

                // --burn：无人值守点火。超过燃烧时长后收油门（物理会自然接管）。
                // 调试参数没有空格按键，自动把分级推到有发动机的级（正式玩法按空格）。
                if (burnSeconds >= 0.0)
                {
                    while (simTime < burnSeconds && vessel.Thrust <= 0.0 && vessel.HasNextStage)
                    {
                        IReadOnlyList<StageAction> autoFired = vessel.ActivateNextStage();
                        SeparateFiredDecouplers(autoFired, simTime);
                    }
                    vessel.Control.Throttle = simTime < burnSeconds ? 1.0 : 0.0;
                }
            }

            // SAS 方向模式跟随 HUD 的速度口径：SURFACE = 相对地面速度（v−Ω×r），ORBIT = 轨道速度，
            // TARGET = 相对目标速度（与 HUD TARGET 读数/导航球标记同一口径；漏同步就会变成"读数一个参考系、
            // SAS 另一个参考系"——之前踩过一次，这里必须一起切换）。
            bool hasTargetNow = HasTarget();
            if (speedFrame == 2 && !hasTargetNow)
                speedFrame = 1;
            if (!hasTargetNow && (vessel.Sas is SasMode.Target or SasMode.AntiTarget))
                vessel.Sas = SasMode.Hold;

            if (speedFrame == 2 && hasTargetNow)
            {
                vessel.SasFrame = SasReferenceFrame.Target;
                vessel.SasTargetRelativeVelocity = (vessel.Body.AbsoluteVelocityAt(simTime) + vessel.VelocityAt(simTime))
                    - TargetWorldVelocity(simTime);
            }
            else
            {
                vessel.SasFrame = speedFrame == 0 ? SasReferenceFrame.Surface : SasReferenceFrame.Orbit;
            }

            // 朝向目标 / 目标反向：每帧把"本船 → 目标"的世界方向写给 SAS（目标可能正在移动）。
            if (hasTargetNow && (vessel.Sas is SasMode.Target or SasMode.AntiTarget))
            {
                Double3 toTarget = TargetWorldPosition(simTime) - vessel.WorldPositionAt(simTime);
                vessel.SasTargetDirection = toTarget.LengthSquared > 1e-12 ? toTarget.Normalized : Double3.Zero;
            }

            // Water waves animate on wall time in the renderer; keep buoyancy on the same clock.
            vessel.WaterTimeOffset = now - simTime;
            foreach (FleetMember member in fleet)
                member.Vessel.WaterTimeOffset = now - simTime;

            // 唯一的时间入口：统一物理调度器（docs/physics/0002）。
            //   · 物理气泡内的船：由 LocalPhysicsWorld 整世界固定 tick 推进（船-地形/建筑/船-船自由碰撞）；
            //   · 气泡外的船：解析轨道 / 自身局部飞行（Vessel.SyncTo），零物理成本；
            //   · 即将接触（地表/水面/其它船）的船：在接触之前的 tick 被预测物化进世界。
            Log.Stage("sim sync");
            if (useBepu)
            {
                physics.SetActive(vessel);
                physics.AdvanceTo(system, simTime);

                // 显著撞击通知 → 音效 / 碰撞测试日志（取代旧的 collisionWorld 触发块）。
                foreach (VesselContactNotice notice in physics.RecentContacts)
                {
                    if (notice.OtherTag == StaticColliderTag.Vessel || notice.ApproachSpeed > 2.0)
                    {
                        ui.Say("collision", simTime);
                        gameAudio.PlayImpact(Math.Clamp(notice.ApproachSpeed / 10.0, 0.2, 1.0));
                    }

                    if (now - lastCollisionLogTime > 0.2 || collisionLoggedFrame != Log.Frame)
                    {
                        lastCollisionLogTime = now;
                        collisionLoggedFrame = Log.Frame;
                        Log.Info($"[physics] contact self={notice.Self.Id} " +
                                 $"other={notice.Other?.Id ?? notice.OtherTag.ToString()} " +
                                 $"approach={notice.ApproachSpeed:F2}m/s restitution={notice.RestitutionApplied}");
                    }

                    if (collisionTest && collisionTestPhase == 0 && notice.OtherTag == StaticColliderTag.Vessel)
                    {
                        collisionTestPhase = 1;
                        collisionImpactTime = simTime;
                        Log.Info($"[collision-test] impact PASS t={simTime:F2}s side={collisionTestSide} " +
                                 $"approach={notice.ApproachSpeed:F2} " +
                                 $"vA={fleet[0].Vessel.VelocityAt(simTime).Length:F2} " +
                                 $"vB={fleet[1].Vessel.VelocityAt(simTime).Length:F2}");
                    }
                }
            }
            else
            {
                // --no-bepu：旧的逐船同步（自研弹簧接触路径）。
                vessel.SyncTo(system, simTime);
                foreach (FleetMember member in fleet)
                {
                    if (ReferenceEquals(member, activeMember))
                        continue;

                    Vessel other = member.Vessel;
                    if (other.IsOnSurface || other.ContactSolver is not null)
                        continue;

                    other.SyncTo(system, simTime);
                }
            }

            if (collisionTest && collisionTestPhase == 1 && simTime >= collisionImpactTime + (collisionTestSide ? 1.0 : 0.4))
            {
                collisionTestPhase = 3;
                Vessel collidedA = fleet[0].Vessel;
                Vessel collidedB = fleet[1].Vessel;
                double centerDistance = (collidedA.WorldPositionAt(simTime) - collidedB.WorldPositionAt(simTime)).Length;
                double relSpeedAfter = (collidedB.WorldVelocityAt(simTime) - collidedA.WorldVelocityAt(simTime)).Length;
                bool pass = collisionInitialRelativeSpeed - relSpeedAfter > 0.5;
                Log.Info($"[collision-test] after {(pass ? "PASS" : "FAIL")} t={simTime:F2}s side={collisionTestSide} " +
                         $"centerDist={centerDistance:F2}m relSpeedBefore={collisionInitialRelativeSpeed:F2} " +
                         $"relSpeedAfter={relSpeedAfter:F2} " +
                         $"inWorld={collidedA.InPhysicsWorld}/{collidedB.InPhysicsWorld}");
            }

            // 点火可能就在 SyncTo 里开始：马上把挡位和"实际倍率"都收紧，后面的状态日志/面板同一帧就一致。
            ClampEngineWarp();
            if (vessel.IsBurning)
                effectiveScaleNow = Math.Min(effectiveScaleNow, warpRates[engineWarpMaxIndex]);

            // 姿态积分用**真实时间**（不是游戏时间）：转两秒就是转两秒，
            // 与时间加速无关。这不是偷懒——KSP 在高时间加速下直接禁止姿控，
            // 我们的自动驾驶需要在节点前把船对准，所以改成"一直可转"，
            // 但转速仍受真实作动力矩限制，不会因为 warp 1e5 就瞬间转头。
            // `/` 暂停与 ESC 菜单都冻结整个仿真（包括姿态），否则暂停时 SAS/手动输入还会继续转；
            // 有接触求解器或正在点火时姿态由物理步内部推进，主循环不再重复积分。
            if (!paused && !menuOpen && vessel.ContactSolver is null && !vessel.IsBurning
                && !vessel.CollisionPhysicsActive)
                vessel.StepAttitude(frameSecondsForControl);

            // 非受控船也要积分姿态（碰撞给它们的角速度、残余滚转要能转出来）；吃不到输入，默认 Manual 无力矩。
            if (!paused && !menuOpen)
            {
                foreach (FleetMember member in fleet)
                {
                    if (ReferenceEquals(member, activeMember)) continue;
                    Vessel other = member.Vessel;
                    if (other.ContactSolver is not null || other.IsBurning || other.IsOnGround
                        || other.CollisionPhysicsActive) continue;
                    other.StepAttitude(frameSecondsForControl);
                }
            }

            // 地面状态转换只打一行：落地/起飞是否真的发生，比看画面可靠。
            // 接管不再在这里发生——进世界由调度器预测式物化（接触之前就已在世界里），
            // 这里只读状态、打日志、放触地音效。
            int groundState = vessel.IsOnSurface ? 1 : 0;
            if (groundState != lastGroundState)
            {
                Log.Info($"[ground] landed={groundState == 1} " +
                         $"alt={vessel.SurfaceAltitude:F2}m " +
                         $"vel={vessel.StateAt(simTime).Velocity.Length:F2}m/s " +
                         $"validOrbit={vessel.HasValidOrbit} inWorld={vessel.InPhysicsWorld}");

                lastGroundState = groundState;
                if (groundState == 1)
                    gameAudio.PlayTouchdown(1.0);
            }

            // 航空中心低空/落水不再单独"挂求解器"：建筑碰撞体由世界按模块 AABB 逐块裁剪，
            // 船的进入/退出全部由 PhysicsScheduler 的气泡与预测规则统一决定。
            // 音频：落水边沿状态跟踪（水花声在 ConsumeWaterEntry 处按冲击速度触发）。
            if (vessel.IsInWater != lastInWater)
                lastInWater = vessel.IsInWater;

            // ── 落水水花与海面泡沫环 ──
            if (vessel.ConsumeWaterEntry(out WaterEntryInfo waterEntry))
            {
                double waterGravity = vessel.Body.GravitationalParameter
                                      / Math.Max(vessel.PositionAt(simTime).LengthSquared, 1.0);
                if (flightView)
                {
                    // Effect state lives in the planet's rotating frame so the spray and foam stay with the sea.
                    Double3 entryBody = vessel.Body.WorldToBody(waterEntry.Position, simTime);
                    Double3 normalBody = vessel.Body.WorldToBody(waterEntry.Normal, simTime).Normalized;
                    Double3 relativeVelocity = waterEntry.Velocity - vessel.Body.SurfaceVelocityAt(waterEntry.Position);
                    Double3 velocityBody = vessel.Body.WorldToBody(relativeVelocity, simTime);
                    extract.EmitWaterSplash(entryBody, normalBody, velocityBody,
                        waterEntry.ImpactSpeed, waterEntry.HullRadius, waterGravity);
                }

                gameAudio.PlaySplash(waterEntry.ImpactSpeed, waterEntry.HullRadius);
                Log.Info($"[water] splashdown impact={waterEntry.ImpactSpeed:F1}m/s hullR={waterEntry.HullRadius:F2}m");
            }

            // 状态变化立刻落盘。崩溃前最后一条状态记录就是最有力的线索：
            // "进 Tunar SOI 之后下一帧崩了"比"某处崩了"有用得多。
            string signature =
                $"body={vessel.Body.Id} burn={vessel.BurnPhase} " +
                $"node={(vessel.Node is null ? "no" : "yes")} " +
                $"view={(flightView ? "flight" : "map")} cam={(chaseCamera ? "chase" : "free")} " +
                $"warp={warpIndex} scale={FormatWarp(effectiveScaleNow)}x" +
                $"{(paused ? " paused" : "")}{(menuOpen ? " menu=open" : "")}";

            if (signature != lastStateSignature)
            {
                lastStateSignature = signature;
                Log.Info($"state  {signature}");
            }

            // --reentry：每 2 秒游戏时间一条热状态日志（无人值守核对物理量用）。
            if (reentryMode && simTime >= nextReentryLog)
            {
                nextReentryLog = simTime + 2.0;
                ReentryThermalState thermal = vessel.Thermal;
                AirData air = vessel.AirData;
                Log.Info(
                    $"[reentry] t={simTime:F1}s alt={vessel.SurfaceAltitudeAt(simTime) / 1000.0:F1}km " +
                    $"v={air.RelativeAirVelocity.Length:F0}m/s M={air.Mach:F1} rho={air.Density:E2} " +
                    $"q={air.DynamicPressure / 1000.0:F2}kPa Tmax={thermal.MaxTemperatureK:F0}K " +
                    $"shock={thermal.ShockTemperatureK:F0}K plasma={thermal.PlasmaStrength:F2} " +
                    $"entry={thermal.EntryStrength:F2} fx={thermal.FxState:F2} aoa={thermal.AngleOfAttackDeg:F0} " +
                    $"ablate={thermal.TotalAblationRateKgPerS:F2}kg/s " +
                    $"parts=[{string.Join(",", thermal.TemperatureK.Select(t => $"{t:F0}"))}] " +
                    $"abl=[{string.Join(",", thermal.AblatorKg.Select(a => $"{a:F1}"))}]");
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

                LocalPhysicsWorld? diagWorld = useBepu ? physics.WorldOf(vessel) : null;
                Log.Info(
                    $"phys   t={simTime:F1}s inWorld={vessel.InPhysicsWorld} alt={vessel.SurfaceAltitude:F2}m " +
                    $"bodies={diagWorld?.VesselCount ?? 0} awake={diagWorld?.AwakeVesselCount ?? 0} " +
                    $"tiles={diagWorld?.ActiveTileCount ?? 0} statics={diagWorld?.ActiveStructureCount ?? 0} " +
                    $"contacts={diagWorld?.LastContactCount ?? 0} promoted={physics.PromoteCount} demoted={physics.DemoteCount}");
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
                    $"sas={FormatSasMode(vessel.Sas)} w={vessel.Attitude.AngularVelocity.Length:F4} " +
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
                    warpIndex = coast ? 5 : 6;   // 1e4x / 1e5x（下标：0=1,1=5,2=10,3=100,4=1e3,5=1e4,6=1e5…）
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
                        warpIndex = 6;   // 1e5x 飞到捕获节点；进入对准/点火后由限挡逻辑降回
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
                terrainFarSimplified = false;

                vessel.AttachSurface(terrainSurface);

                // 每个天体的局部物理世界由 PhysicsScheduler 按天体分别持有（切换 SOI 后自然换到新天体的世界）。

                Log.Info($"[terrain] 地形天体切换为 {terrainBody.Id}（渲染 / LOD / 缓存 / 碰撞同步）");
            }

            Double3 terrainCenterNow = terrainBody.AbsolutePositionAt(simTime);
            Double3 velocityNow = vessel.Orbit.StateAt(simTime).Velocity.Normalized;

            bool inspectMode = inspectBodyId is not null;
            double inspectDistance = 0.0;
            CelestialBody? inspectBody = null;

            // 刚打开跟踪时给一个能同时看到飞船与当前天体/轨道的视距（之后滚轮仍可自由缩放）。
            if (trackVessel && !trackVesselWasActive)
                distance = SuggestedTrackDistance(vessel);
            trackVesselWasActive = trackVessel;

            ViewerCamera camera;
            double cameraFovY = fovY;
            Double3 freeTarget = default;
            double freeShotDistance = 0.0;
            bool freeCameraActive = cameraShot is not null;

            if (flightView)
            {
                // 自由环绕：yaw 的零点固定在"北"（世界 +Z 投影到水平面），视点稳定。
                // 追尾：yaw 的零点跟着速度反方向走，飞船始终在画面里朝前飞。
                Double3 reference = chaseCamera
                    ? -velocityNow
                    : Double3.UnitZ - radialNow * Double3.Dot(Double3.UnitZ, radialNow);

                camera = ViewerCamera.FromOrbitAround(
                    vesselWorld, radialNow, reference, flightYaw, flightPitch, flightDistance, fovY);
            }
            else
            {
                // 地图视图默认绕焦点天体转；开启 F 跟踪后绕飞船转，飞船移动时镜头跟着走。
                Double3 mapTarget = trackVessel ? vesselWorld : focusPosition;
                camera = ViewerCamera.FromOrbit(mapTarget, yaw, pitch, distance, fovY);
            }

            // ── 宇航员操控模式（--character-control）：更新角色并按体固连帧环绕跟随 ──
            bool characterControlled = false;
            Double3 controlledCharBase = default;
            Double3 controlledCharUp = default;
            Double3 controlledCharFacing = default;
            CharacterMotionState controlledCharMotion = default;

            if (characterControl && flightView
                && terrainSurfaces.TryGetValue(TSP.Core.World.SpaceCenterSite.BodyId, out TerrainSurface? controlledSurface))
            {
                CelestialBody controlledBody = system.Require(TSP.Core.World.SpaceCenterSite.BodyId);
                if (characterController is null)
                {
                    Double3 startUp = TSP.Core.World.SpaceCenterSite.AnchorDirection;
                    (Double3 startEast, _) = TerrainSurface.TangentBasis(startUp);
                    characterController = new CharacterController(startUp, startEast, controlledSurface);
                    Log.Info("[character] 操控模式启动：WASD 行走（相对镜头），Shift 奔跑，空格跳跃，鼠标左键拖动环绕，滚轮缩放，ESC 菜单");
                }

                controlledCharMotion = characterController.Update(
                    (float)Math.Min(frameSeconds, 0.1),
                    charForward, charBack, charLeft, charRight, shiftDown, charJumpRequested, controlledSurface
                );
                charJumpRequested = false;

                double controlBodyAngle = controlledBody.RotationAngleAt(simTime);
                double controlCos = Math.Cos(controlBodyAngle);
                double controlSin = Math.Sin(controlBodyAngle);
                Double3 SpinControlledBody(Double3 v) => new(
                    (controlCos * v.X) + (controlSin * v.Z),
                    v.Y,
                    (-controlSin * v.X) + (controlCos * v.Z)
                );

                Double3 controlCenter = controlledBody.AbsolutePositionAt(simTime);
                controlledCharUp = SpinControlledBody(characterController.BodyUp);
                controlledCharBase = controlCenter + SpinControlledBody(characterController.BodyPosition);
                controlledCharFacing = SpinControlledBody(characterController.BodyFacing);

                (Double3 controlEastBody, _) = TerrainSurface.TangentBasis(characterController.BodyUp);
                Double3 controlReference = SpinControlledBody(controlEastBody);
                Double3 controlTarget = controlledCharBase + (controlledCharUp * (characterHeight * 0.62));
                camera = ViewerCamera.FromOrbitAround(
                    controlTarget, controlledCharUp, controlReference,
                    characterController.CameraYaw, characterController.CameraPitch, characterController.CameraDistance, fovY
                );
                characterControlled = true;

                if (Log.Frame == 1 || (Log.Frame % 30 == 0 && characterControlLogFrame != Log.Frame))
                {
                    characterControlLogFrame = Log.Frame;
                    string state = characterController.IsAirborne ? "air"
                        : characterController.IsJumping ? "jump"
                        : controlledCharMotion.Moving ? "walk" : "idle";
                    Log.Info(
                        $"[character] 状态={state} speed={controlledCharMotion.PlanarSpeed:F2}m/s h={characterController.JumpHeight:F2}m " +
                        $"yaw={characterController.CameraYaw:F2} dist={characterController.CameraDistance:F1}m"
                    );
                }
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

                camera = ViewerCamera.FromOrbit(
                    inspectedPosition, 0.6, 0.35, inspectDistance, fovY);
            }

            // 极光目检固定机位（--aurora-view）：直接覆盖任何环绕相机（每帧按体固连方向重建，随自转贴住同一地点）。
            if (auroraViewActive)
            {
                CloudWeatherTexture? siteWeather = cloudWeatherForSite.TryGetValue(terrainBody.Id, out CloudWeatherTexture? foundWeather) ? foundWeather : null;
                camera = ComputeAuroraCamera(auroraView!, system, terrainBody, terrainSurface, simTime, fovY, siteWeather, auroraGroundSiteBody);
            }

            // 自由验证相机（--cam-*）：覆盖所有玩法机位，后面的跟随/滑行逻辑全部跳过。
            if (cameraShot is not null)
            {
                camera = cameraShot.Resolve(
                    system,
                    simTime,
                    vessel.Attitude.Orientation,
                    vesselWorld,
                    fovY,
                    out cameraFovY,
                    out freeTarget,
                    out string resolvedFrame
                );
                freeShotDistance = Math.Max(1.0, camera.Eye.DistanceTo(freeTarget));
                if (Log.Frame == shotFrame)
                {
                    Log.Info(
                        $"[verify] free camera frame={resolvedFrame} eye=({camera.Eye.X:R},{camera.Eye.Y:R},{camera.Eye.Z:R}) "
                        + $"target=({freeTarget.X:R},{freeTarget.Y:R},{freeTarget.Z:R}) fov={cameraFovY * 180.0 / Math.PI:F1}deg"
                    );
                }
            }

            // 切换受控船（分离 / 地图菜单）：把旧视角锚定到新船位置上再平滑滑向正常环绕视角。
            if (flightView && !inspectMode && !auroraViewActive && !freeCameraActive && cameraGlideActive)
            {
                double glideT = Math.Clamp((now - cameraGlideStart) / CameraGlideDuration, 0.0, 1.0);
                if (glideT >= 1.0)
                {
                    cameraGlideActive = false;
                }
                else
                {
                    double smooth = glideT * glideT * (3.0 - 2.0 * glideT);
                    Double3 fromEye = vesselWorld + cameraGlideEyeOffset;
                    camera = ViewerCamera.Interpolate(fromEye, cameraGlideForward, cameraGlideUp, camera, smooth);
                }
            }

            hasLastFrameCamera = flightView && !inspectMode && !auroraViewActive && !freeCameraActive;
            if (hasLastFrameCamera)
            {
                lastFrameCamera = camera;
                lastFrameVesselWorld = vesselWorld;
            }

            // 屏幕空间天体拾取自检：用焦点天体投影到屏幕的像素点反查，应命中同一颗星球。
            if (targetTest && Log.Frame == 28)
            {
                CelestialBody expectedBody = system.Require("tulth");
                if (LineOverlay.Project(expectedBody.AbsolutePositionAt(simTime), camera, aspect, out float2 bodyNdc))
                {
                    float sx = ((bodyNdc.X * 0.5f) + 0.5f) * host.Width;
                    float sy = ((bodyNdc.Y * 0.5f) + 0.5f) * host.Height;
                    CelestialBody? picked = PickBodyAtScreen(
                        system, camera, aspect, new float2(sx, sy), host.Width, host.Height, simTime);
                    bool pickPass = ReferenceEquals(picked, expectedBody);
                    Log.Info($"[target-test] body-pick {(pickPass ? "PASS" : "FAIL")} picked={picked?.Id ?? "none"} at={sx:F0},{sy:F0}");
                }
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

            if (freeCameraActive)
            {
                double shotDistance = Math.Max(freeShotDistance, 1.0);
                double sceneFar = shotDistance * 100.0;
                double nearestSurface = double.MaxValue;
                foreach (CelestialBody body in system.All)
                {
                    // Like the map view, never let the distant root star set the far plane: it would destroy
                    // reversed-Z precision for close-up free-camera shots.
                    if (body.IsRoot)
                        continue;
                    double centreDistance = (body.AbsolutePositionAt(simTime) - camera.Eye).Length;
                    sceneFar = Math.Max(sceneFar, centreDistance + body.Radius);
                    double surfaceDistance = centreDistance - body.Radius;
                    if (surfaceDistance > 0.0)
                        nearestSurface = Math.Min(nearestSurface, surfaceDistance);
                }
                if (nearestSurface == double.MaxValue)
                    nearestSurface = shotDistance;
                double autoNear = Math.Max(0.01, Math.Min(shotDistance * 1e-3, nearestSurface * 0.1));
                double autoFar = Math.Max(shotDistance * 100.0, sceneFar * 1.05);
                near = (float)(cameraShot!.NearMeters ?? autoNear);
                far = (float)(cameraShot.FarMeters ?? autoFar);
            }
            else if (flightView && !inspectMode && auroraViewActive)
            {
                // 极光固定机位：以相机高度与星球尺度定近远平面（地面 5 cm 近平面 / 轨道按高度略放）。
                double planetFar = Math.Max(
                    (planetCenterNow - camera.Eye).Length + vessel.Body.Radius,
                    (terrainCenterNow - camera.Eye).Length + terrainSurface.MeanRadius);
                double cameraAltitude = Math.Max((planetCenterNow - camera.Eye).Length - terrainSurface.MeanRadius, 0.0);
                near = auroraView == "ground" ? 0.05f : (float)Math.Max(1.0, cameraAltitude * 0.002);
                far = (float)(planetFar * 1.5);
            }
            else if (flightView && !inspectMode)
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
                sceneFar = Math.Max(
                    sceneFar,
                    (vessel.Body.AbsolutePositionAt(simTime) - camera.Eye).Length + vessel.Body.Radius);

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

            double viewDistance = freeCameraActive ? freeShotDistance : flightView ? flightDistance : distance;

            // ── 提取：相机、背景与太阳 ──
            // 相机交给渲染器时位置恒为原点：进 GPU 的一切都已经是相机相对坐标。
            // 视图模式决定背景——地图视图是旧的纯色清屏，飞行视图是黑底 + 星空线层。
            Log.Stage("extract begin");
            // 飞行视图把渲染空间定在当前地形天体的**体固连系**（体固连 → 渲染帧 = Ry(-θ)）：
            // 相机站在地面上不动时，地形 patch、飞船、相机基、阴影中心的 double 输入全部恒定，
            // float 模型/视图矩阵不再随自转每帧重新舍入（否则近地高精度细节贴图会被放大成持续微抖）。
            double renderFrameRotation = flightView ? terrainBody.RotationAngleAt(simTime) : 0.0;
            extract.BeginFrame(camera, cameraFovY, near, far, flightView, renderFrameRotation);

            // 大气散射按相机高度与天体表面密度连续积分，不再有"多少公里以下算大气"的开关：
            // 上升时空气柱随密度指数变薄，蓝天渐暗、星光渐显，进入太空只是密度趋零的极限。
            //
            // 地图视图同样要喂这套参数（背景仍是 SkyMode.None 的纯色图表底）：否则大气 pass 的密度为 0，
            // 海面/云的气透视与天空反射也全拿不到——地图视角里星球没有蓝色大气光晕、海洋发黑、云没有边界柔化。
            // 大气归属相机正在看的天体：--inspect 看它指定的天体；地图视图默认绕焦点天体、F 跟踪时绕飞船
            // （用飞船只所在天体）；其余飞行视图用飞船所属天体。
            CelestialBody skyBody = inspectBody ?? (!flightView && !trackVessel ? focus : vessel.Body);
            if (cameraShot?.BodyId is { } shotBodyId && system.Find(shotBodyId) is { } shotBody)
                skyBody = shotBody;
            Double3 skyCenter = skyBody.AbsolutePositionAt(simTime);
            //
            // 高度取**相机相对参考球面**的距离（|相机 − 天体中心| − 平均半径），不是 vessel.SurfaceAltitude：
            // 后者是船底接触点相对**当地地形**的净空，绕行时山（15 km）与海面之间来回跳。8 km 标高的指数下
            // 这是十几倍的密度变化，高空看天会随脚下地形明暗闪烁。参考球面与几何遮挡用的是同一个平均半径。
            double skyRadius = terrainSurfaces.TryGetValue(skyBody.Id, out TerrainSurface? skySurface)
                ? skySurface.MeanRadius
                : skyBody.Radius;
            // 地表大气密度：Tulth 为 1，无大气天体（Tunar 等）为 0。天空散射与尾焰环境气压共用这一个值，
            // 不能让无大气天体上的尾焰仅凭低海拔就读到 exp(-h/8km) 的收缩/扩张曲线。
            float atmosphereDensity = (float)skyBody.Atmosphere.SurfaceDensityScale;
            {
                Double3 skyOffset = camera.Eye - skyCenter;
                extract.SetSkyFromAltitude(skyOffset.Length - skyRadius, skyRadius, atmosphereDensity);
                // 天空的"上"是当地地垂线，不是世界 +Y：世界是行星中心的，+Y 只在极点朝上。
                extract.SetSkyUp(skyOffset);
                // 行星本影：夜面/阴影里的飞船、云、海面和物体不能继续被直射阳光照亮。
                extract.SetEclipseOccluder(skyCenter, skyRadius, camera.Eye);
            }

            // 太阳方向每帧算一次，用飞船位置：飞船与它周围天体到恒星的距离差可以忽略。
            // 恒星视半径同样按真实半径 / 距离算（Tolar 在 Tulth 处约 0.266°），天空里的日面按它画，
            // 而不是一个固定角宽的大糊块。
            Double3 sunOrigin = freeCameraActive ? camera.Eye : vesselWorld;
            Double3 toSunNow = (system.Root.AbsolutePositionAt(simTime) - sunOrigin).Normalized;
            double distanceToStar = (system.Root.AbsolutePositionAt(simTime) - sunOrigin).Length;
            double sunAngularRadius = distanceToStar > 1.0
                ? Math.Asin(Math.Clamp(system.Root.Radius / distanceToStar, 0.0, 1.0))
                : 0.00465;
            extract.SetSun(toSunNow, sunAngularRadius);

            Log.Stage("build lines");
            LineOverlay lines = extract.Lines;

            void EmitSegment(Double3 a, Double3 b, float3 color) =>
                lines.Segment(a, b, camera, aspect, near, far, color);

    // depth 默认 1（reversed-Z 近平面 = 1，钉在最近处）：小到只剩几个像素的天体标记不能被前面任何东西挡住。
    // 代表真实世界位置的标记（飞船、机动节点）传世界深度，让星球背面那半圈被正常遮住——
    // 否则背面那半圈顺行会画在星球盘面上自右向左滑，看着像"朝左/逆行飞"（总师反馈）。
    void EmitScreenMarker(float2 center, float radiusPixels, float3 color, bool withCross, float depth = 1f) =>
        lines.Marker(center, radiusPixels * uiScale, host.Width, host.Height, color, withCross, depth);

            // 星空是"无限远"的背景。飞行视图的天空由渲染器的星空 pass 负责（大气随高度变薄后露出来的就是它），
            // 所以这里只在**地图视图**画线层星空——那张图上没有真正的天空，只有清屏色。
            if (!flightView)
                lines.Stars(stars, camera.Eye, viewDistance * 200.0, StarColor, camera, aspect, near, far);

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

                if (!LineOverlay.Project(center, camera, aspect, out var centerNdc)) continue;

                double distanceToCamera = (center - camera.Eye).Length;
                double screenRadiusPixels = body.Radius / distanceToCamera * camera.Focal * (host.Height * 0.5);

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
                double soiCoverage = soiAngle / (cameraFovY * 0.5);   // 1.0 = SOI 恰好撑满半个视野
                double alpha = 1.0 - SmoothStep(1.0, 2.5, soiCoverage);

                if (alpha < 0.02) continue;

                float3 faded = FadeToBackground(color, alpha);

                for (int i = 0; i < points.Length - 1; i++)
                    EmitSegment(offset + points[i], offset + points[i + 1], faded);
            }

            // ── 飞船与计划轨道（patched conics 拼接）──
            // 轨道每帧重算：点火期间密切轨道一直在变，节点预览也会随编辑立刻更新。
            // 每段在 SOI 边界切到下一段（离开母体 SOI → 父天体；进入子体 SOI → 卫星），
            // 段数由设置页/--predict 决定（默认 4）。
            Double3 vesselParent = vessel.Body.AbsolutePositionAt(simTime);
            orbitMarkers.Reset();
            vesselMapMarkers.Clear();
            // 事件标记是地图视图的轨道辅助显示：飞行视图不登记也不画（切回地图自动恢复）。
            // AN/DN 另受设置页开关控制；Ap/Pe 始终显示。
            bool mapMarkersVisible = !flightView;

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
                    try
                    {
                        PatchedConicTrajectory trajectory = PatchedConicTrajectory.Predict(
                            system, vessel.Body, vessel.Orbit, simTime, predictedOrbitCount, segmentsPerPatch: 256);
                        EmitPatchedTrajectory(
                            trajectory, vesselParent, simTime, vesselOrbitColor, keyPrefix: 1, orbitMarkers,
                            mapMarkersVisible, showNodeMarkers, lines, camera, aspect, near, far,
                            host.Width, host.Height, uiScale);
                    }
                    catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                    {
                        // 极端轨道（近抛物线、退化根数）拼不出 patched 链：退回单段显示，且仍按 SOI 截断。
                        double soi = vessel.Body.SphereOfInfluence;
                        OrbitPolyline fallback = OrbitPolyline.FromOrbit(
                            vessel.Orbit, segments: 320, hyperbolicCutoff: 20.0,
                            maxRadius: double.IsFinite(soi) ? soi : double.PositiveInfinity);
                        lines.Polyline(fallback.Points, vesselParent, camera, aspect, near, far, vesselOrbitColor);
                    }
                }
                else
                {
                    Double3[] ballistic = vessel.PredictBallistic(seconds: 900.0, segments: 160);

                    lines.Polyline(ballistic, vesselParent, camera, aspect, near, far, new float3(0.95f, 0.80f, 0.45f));
                }
            }

            // 机动节点：预测 patched 轨道链 + 节点标记 + Δv 箭头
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
                        PatchedConicTrajectory predictedTrajectory = PatchedConicTrajectory.Predict(
                            system, vessel.Body, predicted, node.Time, predictedOrbitCount, segmentsPerPatch: 224);
                        EmitPatchedTrajectory(
                            predictedTrajectory, vesselParent, simTime, nodeColor, keyPrefix: 2, orbitMarkers,
                            mapMarkersVisible, showNodeMarkers, lines, camera, aspect, near, far,
                            host.Width, host.Height, uiScale);
                    }
                    catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                    {
                        // 极端节点（把速度减到接近零、或恰好变成近抛物线）造不出轨道，
                        // 画不出预览就跳过，不能因此让整个程序崩掉
                    }
                }

                Double3 nodeLocal = vessel.Orbit.StateAt(node.Time).Position;
                Double3 nodeWorld = vesselParent + nodeLocal;

                if (LineOverlay.Project(nodeWorld, camera, aspect, out var nodeNdc))
                    EmitScreenMarker(nodeNdc, node.DeltaV > 1e-9 ? 7.0f : 5.0f, nodeColor, withCross: true,
                        depth: LineOverlay.DepthAt(nodeWorld, camera, near, far));

                // Δv 箭头：方向真实，长度按轨道尺度缩放，否则 3000 m/s 会画到屏幕外
                Double3 deltaV = node.DeltaVVector(vessel.Orbit);
                if (deltaV.Length > 1e-6)
                {
                    double scale = nodeLocal.Length * 0.12 / Math.Max(deltaV.Length, 1.0);
                    EmitSegment(nodeWorld, nodeWorld + deltaV * scale, nodeColor);
                }
            }

            // 其它（非受控）航天器：各自画当前轨道与标记；地图视图可点击标记打开菜单切换控制。
            for (int fleetIndex = 0; fleetIndex < fleet.Count; fleetIndex++)
            {
                FleetMember member = fleet[fleetIndex];
                if (ReferenceEquals(member, activeMember)) continue;

                Vessel other = member.Vessel;
                Double3 otherWorld = other.WorldPositionAt(simTime);
                Double3 otherParent = other.Body.AbsolutePositionAt(simTime);
                float3 otherOrbitColor = new float3(0.50f, 0.72f, 0.98f);

                if (!other.IsOnGround)
                {
                    if (other.HasValidOrbit)
                    {
                        try
                        {
                            PatchedConicTrajectory otherTrajectory = PatchedConicTrajectory.Predict(
                                system, other.Body, other.Orbit, simTime, predictedOrbitCount, segmentsPerPatch: 160);
                            EmitPatchedTrajectory(
                                otherTrajectory, otherParent, simTime, otherOrbitColor,
                                keyPrefix: 8 + (fleetIndex * 4), orbitMarkers,
                                mapMarkersVisible, showNodeMarkers, lines, camera, aspect, near, far,
                                host.Width, host.Height, uiScale);
                        }
                        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                        {
                            double soi = other.Body.SphereOfInfluence;
                            OrbitPolyline fallback = OrbitPolyline.FromOrbit(
                                other.Orbit, segments: 240, hyperbolicCutoff: 20.0,
                                maxRadius: double.IsFinite(soi) ? soi : double.PositiveInfinity);
                            lines.Polyline(fallback.Points, otherParent, camera, aspect, near, far, otherOrbitColor);
                        }
                    }
                    else
                    {
                        Double3[] ballistic = other.PredictBallistic(seconds: 900.0, segments: 120);
                        lines.Polyline(ballistic, otherParent, camera, aspect, near, far, new float3(0.85f, 0.72f, 0.42f));
                    }
                }

                if (LineOverlay.Project(otherWorld, camera, aspect, out var otherNdc))
                {
                    bool otherBurning = other.IsBurning;
                    EmitScreenMarker(
                        otherNdc,
                        otherBurning ? 8.0f : 5.0f,
                        otherBurning ? new float3(1.0f, 0.65f, 0.25f) : new float3(0.55f, 0.78f, 1.0f),
                        withCross: true,
                        depth: LineOverlay.DepthAt(otherWorld, camera, near, far));

                    if (!flightView)
                    {
                        float sx = ((otherNdc.X * 0.5f) + 0.5f) * host.Width;
                        float sy = ((otherNdc.Y * 0.5f) + 0.5f) * host.Height;
                        if (sx >= -8f && sx <= host.Width + 8f && sy >= -8f && sy <= host.Height + 8f)
                        {
                            vesselMapMarkers.Add(new VesselMapMarker
                            {
                                Member = member,
                                Screen = new float2(sx, sy),
                                World = otherWorld,
                                Occluded = IsOrbitMarkerOccluded(system, camera.Eye, otherWorld, simTime),
                            });
                        }
                    }
                }
            }

            if (LineOverlay.Project(vesselWorld, camera, aspect, out var vesselNdc))
            {
                // 点火中把标记画大一点、换成橙色，一眼能看出"在烧"
                bool burning = vessel.IsBurning;
                EmitScreenMarker(
                    vesselNdc,
                    burning ? 9.0f : 6.0f,
                    burning ? new float3(1.0f, 0.65f, 0.25f) : new float3(1.0f, 1.0f, 1.0f),
                    withCross: true,
                    depth: LineOverlay.DepthAt(vesselWorld, camera, near, far));

                if (!flightView)
                {
                    float sx = ((vesselNdc.X * 0.5f) + 0.5f) * host.Width;
                    float sy = ((vesselNdc.Y * 0.5f) + 0.5f) * host.Height;
                    if (sx >= -8f && sx <= host.Width + 8f && sy >= -8f && sy <= host.Height + 8f)
                    {
                        vesselMapMarkers.Add(new VesselMapMarker
                        {
                            Member = activeMember,
                            Screen = new float2(sx, sy),
                            World = vesselWorld,
                            Occluded = IsOrbitMarkerOccluded(system, camera.Eye, vesselWorld, simTime),
                        });
                    }
                }
            }
            }

            // ── 天体与飞船 ──
            Log.Stage("build objects");

            // 飞船当前的轴：点火时是推力方向，滑行时是速度方向。
            // 让"船头"始终朝着它在去的地方——这是太空里唯一说得通的朝向。
            // 船体朝向：姿态物理开启时用真实姿态（船头 = 体 +Y，滚转参考 = 体 +Z）；
            // 关闭时退回"朝推力方向/速度方向"的旧行为。
            // 再入模式即使关掉姿态物理（--no-attitude，为了不让气动力矩把初始攻角立刻掰回顺气流），
            // 渲染也必须用真实姿态：否则船永远画成顺速度方向，--reentry-tilt 的攻角在画面上完全看不见。
            bool useAttitude = vessel.AttitudePhysicsEnabled || reentryMode;

            // 渲染姿态与渲染位置用同一个展示时刻（外推到 simTime，见 Vessel.PresentationAttitudeAt），
            // 不能一个在 tick 边界、一个外推一个 tick，否则行星自转下船体与落点/地形相位差一帧。
            AttitudeState displayAttitude = vessel.PresentationAttitudeAt(simTime);

            Double3 shipAxis = useAttitude
                ? displayAttitude.ThrustAxisWorld
                : vessel.ActiveThrustDirection;

            if (shipAxis.LengthSquared < 0.5)
                shipAxis = vessel.Orbit.StateAt(simTime).Velocity.Normalized;

            Double3 shipRollAxis = useAttitude
                ? displayAttitude.ToWorld(Double3.UnitZ)
                : radialNow;

            // 天体球：两种视图都画，全部天体都画（不只是当前这个）——从 Tulth 轨道上能看到
            // Tunar 升起，那是飞行视图最有说服力的画面。
            // 不再需要"从远到近"排序：渲染器的不透明 pass 有深度测试，绘制顺序不影响遮挡。
            //
            // 只有飞行视图才跳过当前地形天体：地形壳由六个立方球面完整覆盖，
            // 底球会在它边缘多露出一圈（球越小，地平线越远）。
            // 地图视图不画地形壳，必须保留底球，否则"看自己的星球"是一片空白。
            // 远距简化判定：相机离地表超过 2×半径 → 不再生成地形 patch，改画预烘焙贴图球。
            // 落回 1.8×半径内恢复（迟滞），避免在阈值附近来回切换。
            bool terrainFarNow = false;

            if (flightView)
            {
                double cameraAltitude = (camera.Eye - terrainCenterNow).Length - terrainSurface.MeanRadius;
                double radius = terrainSurface.MeanRadius;
                bool wasFar = terrainFarSimplified;

                terrainFarSimplified = terrainFarSimplified
                    ? cameraAltitude > radius * TerrainSimplifyExitMultiple
                    : cameraAltitude > radius * TerrainSimplifyEnterMultiple;

                terrainFarNow = terrainFarSimplified;

                if (wasFar != terrainFarSimplified)
                {
                    Log.Info(terrainFarSimplified
                        ? $"[terrain] 远距简化：alt={cameraAltitude / 1000.0:F0}km（{cameraAltitude / radius:F1}×半径），改画预烘焙贴图球"
                        : $"[terrain] 恢复地形壳：alt={cameraAltitude / 1000.0:F0}km（{cameraAltitude / radius:F1}×半径）");
                }
            }

            // 天体球：两种视图都画，全部天体都画（不只是当前这个）——从 Tulth 轨道上能看到
            // Tunar 升起，那是飞行视图最有说服力的画面。
            // 不再需要"从远到近"排序：渲染器的不透明 pass 有深度测试，绘制顺序不影响遮挡。
            //
            // 只有飞行视图**近距**才跳过当前地形天体：地形壳由六个立方球面完整覆盖，
            // 底球会在它边缘多露出一圈。远距简化时反过来：不画地形壳，只画这个贴图球。
            // 地图视图不画地形壳，必须保留底球，否则"看自己的星球"是一片空白。
            foreach (CelestialBody body in system.All)
            {
                if (flightView && !terrainFarNow && ReferenceEquals(body, terrainBody))
                    continue;

                extract.AddBody(body.Id, body.AbsolutePositionAt(simTime), camera.Eye,
                    body.RotationAngleAt(simTime));
            }

            // ── 海面（独立球面，半径 = 海平面 = 地形 MeanRadius）──
            // 近距飞行视图：地形壳已经画出海床并写深度，海面按深度裁出海岸线；
            // 远距简化 / 地图视图画的是膨胀 1.002 的贴图底球（比海平面高约 5.8 km），深度比较挡不住海面，
            // 改用贴图 B 通道的海洋掩码裁剪陆地与海冰。波面动画用墙钟时间（与尾焰同一个 now）。
            if (useWater)
            foreach (CelestialBody body in system.All)
            {
                bool waterUseMask = !(flightView && ReferenceEquals(body, terrainBody) && !terrainFarNow);
                extract.AddWaterSurface(
                    body.Id, body.AbsolutePositionAt(simTime), camera.Eye, body.RotationAngleAt(simTime), waterUseMask, (float)now);
            }

            // ── 体积云（按天体 CloudProfile；无云/无大气天体静默跳过）──
            // 风漂移与径向演化相位都用墙钟 now 在 double 里算好并取模；体固连旋转 = 天体自转角 − 渲染帧旋转。
            foreach (CelestialBody body in system.All)
            {
                extract.AddCloudVolume(
                    body.Id, body.AbsolutePositionAt(simTime), camera.Eye,
                    renderFrameRotation, body.RotationAngleAt(simTime), now, flightView);
            }

            // ── 极光（按天体 AuroraProfile；无大气/未配天体静默跳过）──
            // 风暴调度与动画相位用墙钟 now；体固连地磁基由 Core 给出、shader 用 BodyRotation 转到体固连系；
            // Layer 按相机高度与云顶关系算（相机在云下 → 云前合成被云衰减；云上/无云 → 云后合成）。
            if (useAurora)
            foreach (CelestialBody body in system.All)
            {
                extract.AddAuroraVolume(
                    body.Id, body.AbsolutePositionAt(simTime), camera.Eye,
                    renderFrameRotation, body.RotationAngleAt(simTime), auroraViewActive ? AuroraViewPhaseSeconds : now, flightView, auroraActivityOverride);
            }

            if (flightView)
            {
                // ── 地形 patch ──
                //
                // LOD 选择与缓存判定一如既往，区别只在出口：以前是把顶点写进映射缓冲再记一段
                // 偏移，现在把顶点交给渲染器、拿回一个网格句柄。句柄按 patch key 存在
                // RenderExtract 里，缓存命中时只重挂 draw，不重传几何。
                //
                // 远距简化时不跑这一段：既不选 LOD、也不传 mesh，直接交给上面的贴图球。
                int terrainPatchCount = 0;
                int terrainVertexCount = 0;
                if (!terrainFarNow)
                {
                    Double3 observerRelative = camera.Eye - terrainCenterNow;
                    // 地形网格存的是体固连坐标，LOD 选择/诊断方向也要在体固连系里做；
                    // 渲染帧就是该体固连系，所以 patch 的模型矩阵旋转角为 terrainRotation - renderFrameRotation = 0。
                    double terrainRotation = terrainBody.RotationAngleAt(simTime);
                    Double3 observerBody = terrainBody.WorldToBody(observerRelative, simTime);

                    // 观察者位移超过阈值才重选 LOD：阈值随高度放大（地面 1 m，88 km 轨道约 880 m），
                    // 远小于该高度下的块尺寸，不会让 LOD 变化迟到；静止站立时选择阶段直接零开销。
                    double observerAltitude = Math.Max(0.0, observerRelative.Length - terrainSurface.MeanRadius);
                    double selectThreshold = Math.Max(1.0, observerAltitude * 0.01);
                    bool needSelect = !terrainSelectValid
                        || !ReferenceEquals(terrainSelectState, terrainLodState)
                        || !ReferenceEquals(terrainSelectSurface, terrainSurface)
                        || (observerBody - terrainSelectObserver).Length > selectThreshold;
                    if (needSelect)
                    {
                        terrainSelectWatch.Restart();
                        terrainLodState.Select(terrainSurface, observerBody, terrainLodSettings, terrainLeaves);
                        terrainSelectWatch.Stop();
                        terrainSelectTotalMs += terrainSelectWatch.Elapsed.TotalMilliseconds;
                        terrainSelectObserver = observerBody;
                        terrainSelectState = terrainLodState;
                        terrainSelectSurface = terrainSurface;
                        terrainSelectValid = true;
                    }

                    terrainLeafIndex.Build(terrainLeaves);

                    int terrainDroppedPatches = 0;

                    terrainPatchCache.BeginFrame();
                    terrainPrepareWatch.Restart();

                    foreach (TerrainQuad leaf in terrainLeaves)
                    {
                        // 预算不够时整帧只记一次"少画多少块"，由循环后按 120 帧限流提示。
                        // 在循环里逐帧 Warn 会在贴地时每秒刷几十条，把真正有用的日志淹掉。
                        if (terrainPatchCount >= RenderExtract.MaxTerrainPatches)
                        {
                            terrainDroppedPatches = terrainLeaves.Count - terrainPatchCount;
                            break;
                        }

                        // 命中只校验缓存（索引版邻居签名），不拷贝顶点；未命中才真正采样地形并重建。
                        // 顶点位置以块锚点（double）为原点写成 float32 相对米：绝对米在 2.9e6 量级只有
                        // 0.25 m 分辨率，贴地时顶点会带 ±0.125 m 噪点（海滩被抬出/埋进海面 → 海面裁岸线出同心圆）。
                        // 缓存命中的块不重算锚点（AddTerrainPatch 沿用槽里记录的锚点）。
                        bool rebuild = !terrainCacheEnabled
                            || !extract.HasTerrainPatch(terrainBody.Id, leaf)
                            || !terrainPatchCache.TryMatch(terrainSurface, leaf, terrainLeafIndex);
                        Double3 terrainPatchAnchor = default;

                        if (rebuild)
                        {
                            terrainPatchAnchor = TerrainPatchMesh.AnchorFor(terrainSurface, leaf);
                            TerrainPatchMesh.WriteVertices(
                                terrainSurface,
                                leaf,
                                terrainLodSettings.PatchResolution,
                                terrainLodSettings.SkirtFraction,
                                terrainScratch,
                                terrainLeaves,
                                terrainPatchAnchor);

                            if (terrainCacheEnabled)
                                terrainPatchCache.Store(terrainSurface, leaf, terrainLeafIndex, terrainScratch);
                        }

                        // 位置在提取层被缩成"半径比"（≈1.0），真正的半径由 model 矩阵的 scale 乘回来。
                        // 直接存米的话，6.4e6 量级的 float 只有 0.5 m 分辨率：
                        // 相邻顶点会抖动、patch 之间会裂开。这与星球用单位球 + scale 是同一个道理。
                        extract.AddTerrainPatch(
                            terrainBody.Id,
                            leaf,
                            terrainSurface,
                            terrainCenterNow,
                            camera.Eye,
                            terrainScratch,
                            rebuild,
                            terrainRotation,
                            terrainPatchAnchor);

                        terrainVertexCount += terrainPatchVertexCount;
                        terrainPatchCount++;
                    }

                    terrainPatchCache.Trim();
                    terrainPrepareWatch.Stop();

                    if (terrainDroppedPatches > 0 && Log.Frame % 120 == 0)
                        Log.Warn($"[terrain] 预算不足：{terrainLeaves.Count} 块里少画 {terrainDroppedPatches} 块" +
                                 $"（上限 patches={RenderExtract.MaxTerrainPatches}）");

                    terrainPrepareTotalMs += terrainPrepareWatch.Elapsed.TotalMilliseconds;
                    terrainPrepareFrames++;

                    // ── 一次性诊断：按下方的 uv / 高度 / 颜色 ──
                    // 画面上"地表是纯色"时，这三个数能立刻分清是采样错了
                    // （uv 落在雪区）、高度映射错了（elev 为 0）、还是颜色贴图没加载。
                    if (Log.Frame == 1)
                    {
                        Double3 down = observerBody.Normalized;
                        TerrainSurface.ToUv(down, out float downU, out float downV);

                        Float3 downColor = terrainSurface.ColorAt(down);
                        double downElevation = terrainSurface.ElevationFromHeight(terrainSurface.RawHeightAt(down));

                        Log.Info($"[terrain] down uv=({downU:F3},{downV:F3}) raw={terrainSurface.RawHeightAt(down):F3} " +
                                 $"elev={downElevation:N0}m color=({downColor.X:F3},{downColor.Y:F3},{downColor.Z:F3}) " +
                                 $"hasColorMap={terrainSurface.ColorMap is not null}");
                    }

                    // LOD 体检：patch 数与顶点数是"有没有真的细分"的唯一硬证据。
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
                                 $"verts={terrainVertexCount} deepest={deepest} " +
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

                // 航天中心（Tulth 体固连固定场地）：只在飞行视图、当地形天体是 Tulth 时提交；
                // 相机离场地 45 km 以外（轨道/地图）由 AddSpaceCenter 自行剔除。
                if (flightView && ReferenceEquals(terrainBody, homeBody) && terrainBody.Id == TSP.Core.World.SpaceCenterSite.BodyId)
                {
                    double spaceCenterRadius = terrainSurface.MeanRadius +
                        terrainSurface.ElevationFromHeight(terrainSurface.RawHeightAt(TSP.Core.World.SpaceCenterSite.AnchorDirection));
                    extract.AddSpaceCenter(terrainCenterNow, camera.Eye, spaceCenterRadius);
                }

                // ── 宇航员操控模式（--character-control）：单个受控角色，Idle/Walk/Jump 由控制器驱动 ──
                // 实测模型视觉正面与传入的 forward 同向，直接传 facing 让角色面朝移动方向。
                if (characterControlled)
                {
                    extract.AddCharacter(
                        "turman",
                        0,
                        controlledCharBase,
                        controlledCharUp,
                        controlledCharFacing,
                        camera.Eye,
                        (float)Math.Min(frameSeconds, 0.1),
                        characterHeight,
                        clipName: "Idle",
                        fixedTime: null,
                        motion: controlledCharMotion
                    );
                }
                // ── 角色演示（--character-demo）：站在航天中心锚点地面上，沿当地东向排开 ──
                else if (characterDemo && characterModels is not null
                    && terrainSurfaces.TryGetValue(TSP.Core.World.SpaceCenterSite.BodyId, out TerrainSurface? characterSurface))
                {
                    CelestialBody characterBody = system.Require(TSP.Core.World.SpaceCenterSite.BodyId);
                    Double3 anchorUp = TSP.Core.World.SpaceCenterSite.AnchorDirection;
                    (Double3 anchorEast, _) = TerrainSurface.TangentBasis(anchorUp);
                    double anchorRadius = characterSurface.MeanRadius +
                        characterSurface.ElevationFromHeight(characterSurface.RawHeightAt(anchorUp));
                    double bodyAngle = characterBody.RotationAngleAt(simTime);
                    double bodyCos = Math.Cos(bodyAngle);
                    double bodySin = Math.Sin(bodyAngle);
                    Double3 SpinBody(Double3 v) => new(
                        (bodyCos * v.X) + (bodySin * v.Z),
                        v.Y,
                        (-bodySin * v.X) + (bodyCos * v.Z)
                    );
                    Double3 characterCenter = characterBody.AbsolutePositionAt(simTime);
                    Double3 characterUp = SpinBody(anchorUp);
                    Double3 characterForward = SpinBody(anchorEast);
                    for (int characterIndex = 0; characterIndex < characterCount; characterIndex++)
                    {
                        Double3 baseBody = (anchorUp * anchorRadius) + (anchorEast * (characterIndex * 1.8));
                        Double3 baseWorld = characterCenter + SpinBody(baseBody);
                        extract.AddCharacter(
                            "turman",
                            characterIndex,
                            baseWorld,
                            characterUp,
                            characterForward,
                            camera.Eye,
                            (float)Math.Min(frameSeconds, 0.1),
                            characterHeight,
                            characterClip,
                            characterFixedTime
                        );
                    }
                }

                extract.SetReentryWind(vessel.AirData.RelativeAirVelocity);

                // 舰队全体：受控船用本帧算好的 shipAxis/rollAxis；其余船按各自状态（姿态物理或速度方向）
                // 绘制，阴影级联只跟随受控船（primary），羽流/喷口发光各用各的 VesselVisual。
                foreach (FleetMember member in fleet)
                {
                    // 极光目检固定机位：不画火箭（也不提交尾焰/等离子），避免遮挡画面。
                    if (auroraViewActive)
                        continue;
                    Vessel memberVessel = member.Vessel;
                    bool isActive = ReferenceEquals(member, activeMember);

                    Double3 memberWorld = isActive ? vesselWorld : memberVessel.WorldPositionAt(simTime);
                    bool memberUseAttitude = memberVessel.AttitudePhysicsEnabled || (isActive && reentryMode);
                    AttitudeState memberAttitude = memberVessel.PresentationAttitudeAt(simTime);
                    Double3 memberAxis = isActive
                        ? shipAxis
                        : memberUseAttitude
                            ? memberAttitude.ThrustAxisWorld
                            : memberVessel.ActiveThrustDirection;
                    if (memberAxis.LengthSquared < 0.5)
                        memberAxis = memberVessel.Orbit.StateAt(simTime).Velocity.Normalized;

                    Double3 memberPlanetCenter = memberVessel.Body.AbsolutePositionAt(simTime);
                    Double3 memberRadial = (memberWorld - memberPlanetCenter).Normalized;
                    Double3 memberRoll = isActive
                        ? shipRollAxis
                        : memberUseAttitude
                            ? memberAttitude.ToWorld(Double3.UnitZ)
                            : memberRadial;

                    // 装配体原点是船体底面中心，把湿质心（含侧贴 X/Z 偏移）对齐到轨道位置。
                    Double3 memberBase = memberWorld
                        - memberVessel.Attitude.Orientation.Rotate(memberVessel.CenterOfMassLocal);

                    int highlightedPart = flightView && isActive && partMenuVesselId == member.Id
                        && partMenuIndex >= 0 && partMenuIndex < member.Assembly.Parts.Count
                        ? partMenuIndex
                        : -1;

                    // Plasma group must be assigned before AddVessel so every vessel is drawn against its own
                    // airstream map layer and envelope size (inactive wreck reentering gets its own plasma too).
                    extract.SetReentryPlasma(memberVessel, memberBase, memberAxis, memberRoll, camera.Eye);

                    extract.AddVessel(member.Id, memberBase, camera.Eye, memberAxis, memberRoll,
                        memberVessel.Thermal.TemperatureK, primary: isActive, highlightedPart: highlightedPart);

                    // 尾焰环境气压按该船所在天体的参考球面高度与其表面大气密度（Tunar 无大气恒为 0）。
                    double memberRadius = ReferenceEquals(memberVessel.Body, terrainBody)
                        ? terrainSurface.MeanRadius
                        : memberVessel.Body.Radius;
                    double memberAltitude = (memberWorld - memberPlanetCenter).Length - memberRadius;
                    float memberAtm = (float)memberVessel.Body.Atmosphere.SurfaceDensityScale;
                    extract.SetVesselPlume(memberVessel, member.Assembly, memberWorld, memberAxis,
                        camera.Eye, (float)now, memberAltitude, memberAtm);

                    // 音频：每台已激活且在燃烧的发动机一个循环声部（程序化火箭噪音，随油门/气压连续变化）。
                    gameAudio.UpdateMemberEngines(member.Id, memberVessel, member.Assembly, memberBase,
                        memberVessel.Attitude.Orientation, camera.Eye, memberAltitude, memberAtm);

                    if (isActive)
                    {
                        extract.StepReentryParticles(memberVessel, memberBase, memberAxis, memberRoll,
                            camera.Eye, (float)Math.Min(frameSeconds, 0.1));
                    }
                }
            }

            // Splash spray and impact foam patches (advanced even when the vessel is out of the water so they fade).
            Double3 splashBodyCenterWorld = vessel.Body.AbsolutePositionAt(simTime);
            extract.StepWaterEffects((float)Math.Min(frameSeconds, 0.1), camera.Eye, splashBodyCenterWorld);

            // 音频：飞行暂停（`/` 暂停或 ESC 暂停菜单）时全部声音停止；恢复后音乐与发动机/风声循环重新起。
            gameAudio.SetPaused(paused || menuOpen);

            // 音频：监听者朝向、环境床权重（海面/海岸浪声）、暂停菜单 duck、音乐上下文（状态算完、UI 之前）。
            gameAudio.UpdateFrame((camera.Eye - skyBody.AbsolutePositionAt(simTime)).Length - skyRadius,
                atmosphereDensity, vessel.Thermal.EntryStrength, camera, menuOpen, skySurface, skyBody, simTime);

            extract.EndFrame();

            // ── ImGui 帧 ──
            Log.Stage("imgui panel");
            host.BeginUiFrame();

            if (partMenuTest)
            {
                VesselAssembly? testAssembly = activeMember.Assembly;
                if (partMenuTestPhase == 0 && Log.Frame >= 12 && flightView && testAssembly is not null)
                {
                    partMenuTestPhase = 1;
                    Double3 baseWorld = vesselWorld - vessel.Attitude.Orientation.Rotate(vessel.CenterOfMassLocal);
                    Double3 y = shipAxis.LengthSquared > 1e-12 ? shipAxis.Normalized : Double3.UnitY;
                    Double3 z = shipRollAxis - (y * Double3.Dot(shipRollAxis, y));
                    z = z.LengthSquared > 1e-12 ? z.Normalized : y;
                    Double3 x = Double3.Cross(y, z);

                    int matched = 0;
                    int tested = 0;
                    int chosen = -1;
                    float2 chosenScreen = default;
                    int chosenModules = 0;
                    for (int i = 0; i < testAssembly.Parts.Count; i++)
                    {
                        PartInstance instance = testAssembly.Parts[i];
                        Double3 centerWorld = baseWorld
                            + (x * instance.Position.X) + (y * instance.Position.Y) + (z * instance.Position.Z);
                        if (!LineOverlay.Project(centerWorld, camera, aspect, out float2 ndc))
                            continue;

                        float2 screen = new(
                            ((ndc.X * 0.5f) + 0.5f) * host.Width,
                            ((ndc.Y * 0.5f) + 0.5f) * host.Height);
                        if (screen.X < 0f || screen.X >= host.Width || screen.Y < 0f || screen.Y >= host.Height)
                            continue;

                        tested++;
                        int picked = PickPartAtScreen(testAssembly, camera, aspect, screen, host.Width, host.Height,
                            baseWorld, shipAxis, shipRollAxis, out _);
                        bool same = picked == i;
                        if (same)
                        {
                            matched++;
                            PartInspection inspection = PartInspector.Inspect(testAssembly, i, vessel);
                            if (chosen < 0 || (chosenModules == 0 && inspection.Modules.Count > 0))
                            {
                                chosen = i;
                                chosenScreen = screen;
                                chosenModules = inspection.Modules.Count;
                            }
                        }

                        if (Log.Frame == 12 || tested <= 3)
                            Log.Info($"[part-menu-test] part[{i}] {instance.Definition.Id} at=({screen.X:F0},{screen.Y:F0}) " +
                                     $"picked={picked} {(same ? "ok" : "other-part")}");
                    }

                    bool pickPass = tested > 0 && matched > 0 && chosen >= 0;
                    Log.Info($"[part-menu-test] pick {(pickPass ? "PASS" : "FAIL")} matched={matched}/{tested} " +
                             $"chosen={chosen}:{(chosen >= 0 ? testAssembly.Parts[chosen].Definition.DisplayName : "none")} " +
                             $"modules={chosenModules}");
                    if (pickPass)
                    {
                        partMenuIndex = chosen;
                        partMenuVesselId = activeMember.Id;
                        partMenuPos = chosenScreen;
                        partMenuNeedsPos = true;
                    }
                }
                else if (partMenuTestPhase == 1 && Log.Frame >= 20)
                {
                    partMenuTestPhase = 2;
                    bool open = partMenuIndex >= 0 && partMenuVesselId == activeMember.Id;
                    PartInspection? inspection = open && testAssembly is not null
                        ? PartInspector.Inspect(testAssembly, partMenuIndex, vessel)
                        : null;
                    bool hasTank = inspection?.Modules.Any(m => m.Title == PartInspector.TankTitle) == true;
                    bool resourcesOk = !hasTank || (inspection!.Resources.Count == 2
                        && inspection.Resources.Sum(r => r.Amount) <= vessel.PropellantMass + 1e-3
                        && inspection.Resources.All(r => r.Capacity > 0.0
                            && r.Amount > 0.0 && r.Amount <= r.Capacity + 1e-6));
                    bool pass = open && inspection is not null && inspection.Modules.Count > 0 && resourcesOk;
                    string resourceText = inspection is null
                        ? "none"
                        : string.Join(",", inspection.Resources.Select(r =>
                            $"{ResourceCatalog.Get(r.Type).Symbol}={Num(r.Amount, "F1")}/{Num(r.Capacity, "F1")}kg"));
                    Log.Info($"[part-menu-test] menu {(pass ? "PASS" : "FAIL")} open={open} part={partMenuIndex} " +
                             $"name={inspection?.DisplayName ?? "none"} modules={inspection?.Modules.Count ?? 0} " +
                             $"title={inspection?.Modules[0].Title ?? "none"} resources=[{resourceText}]");
                }
                else if (partMenuTestPhase == 2 && Log.Frame >= 30)
                {
                    bool highlighted = partMenuIndex >= 0 && partMenuVesselId == activeMember.Id
                                       && extract.LastHighlightedPart == partMenuIndex;
                    Log.Info($"[part-menu-test] highlight {(highlighted ? "PASS" : "FAIL")} " +
                             $"selected={partMenuIndex} extract={extract.LastHighlightedPart}");

                    // 再切到带电能资源的部件（控制舱 / 电池），验证 EC 进度条数据路径。
                    int ecPart = -1;
                    if (testAssembly is not null)
                    {
                        for (int i = 0; i < testAssembly.Parts.Count; i++)
                        {
                            PartInspection candidate = PartInspector.Inspect(testAssembly, i, vessel);
                            if (candidate.Resources.Any(r => r.Type == ResourceType.ElectricCharge && r.Capacity > 0.0))
                            {
                                ecPart = i;
                                break;
                            }
                        }
                    }

                    if (ecPart >= 0)
                    {
                        partMenuIndex = ecPart;
                        partMenuVesselId = activeMember.Id;
                        partMenuTestPhase = 3;
                    }
                    else
                    {
                        partMenuTestPhase = 4;
                        Log.Info("[part-menu-test] ec FAIL no part with electric charge");
                        partMenuIndex = -1;
                        partMenuVesselId = null;
                    }
                }
                else if (partMenuTestPhase == 3 && Log.Frame >= 36)
                {
                    partMenuTestPhase = 4;
                    PartInspection? ecInfo = testAssembly is not null && partMenuIndex >= 0
                        ? PartInspector.Inspect(testAssembly, partMenuIndex, vessel)
                        : null;
                    PartResourceState? ec = ecInfo?.Resources.FirstOrDefault(r => r.Type == ResourceType.ElectricCharge);
                    bool ecPass = ecInfo is not null && ecInfo.Resources.Any(r => r.Type == ResourceType.ElectricCharge
                        && r.Capacity > 0.0 && r.Amount > 0.0);
                    Log.Info($"[part-menu-test] ec {(ecPass ? "PASS" : "FAIL")} part={partMenuIndex} " +
                             $"name={ecInfo?.DisplayName ?? "none"} " +
                             $"ec={(ec is { } state ? $"{Num(state.Amount, "F1")}/{Num(state.Capacity, "F1")}" : "none")}");
                    partMenuIndex = -1;
                    partMenuVesselId = null;
                }
            }

            if (menuOpen)
            {
                vesselMenuMember = null;
                partMenuIndex = -1;
                partMenuVesselId = null;
                partMenuPinned = false;
                partMenuNeedsPos = false;
                // ESC 菜单：暂停界面取代面板/HUD/导航球（HUD 用 foreground draw list，不隐藏会盖住菜单）。
                Log.Stage("pause menu");
                bool enterVab = false;
                if (DrawPauseMenu(ref menuOpen, ref settingsOpen, ref paused, ref predictedOrbitCount,
                        ref showNodeMarkers, ref antiAliasing, host.Renderer.SupportsSmaa, ref enterVab,
                        gameAudio, ref settingsAudioPage,
                        host.Width, host.Height, uiScale))
                {
                    host.Window.ShouldClose = true;
                }

                if (enterVab)
                {
                    vabActive = true;
                    vab.MenuOpen = false;
                    vab.CancelCarry();
                    menuOpen = false;
                    settingsOpen = false;
                    paused = true;
                    ClearHeldInput();
                    dragging = false;
                    Log.Info("[vab] enter from pause menu");
                }
            }
            else if (!auroraViewActive)
            {
                DrawPanel(system, ref focus, vessel, ui, ref simTime, ref warpIndex, ref timeScale, effectiveScaleNow,
                    paused, warpRates, flightView, chaseCamera, ref trackVessel, uiScale);
                DrawStagingHud(vessel, host.Width, host.Height, uiScale);

                // 地图视图：航天器标记的悬停/点击弹出菜单（菜单内 Control 切换受控船）。
                if (!flightView)
                {
                    partMenuIndex = -1;
                    partMenuVesselId = null;
                    partMenuPinned = false;
                    partMenuNeedsPos = false;
                    bool clickedVesselMarker = false;
                    FleetMember? controlRequest = DrawVesselMapOverlay(
                        vesselMapMarkers, activeMember, host.Width, host.Height, uiScale,
                        ref vesselMenuMember, ref vesselMenuPos, ref targetMember, ref targetBody,
                        ref clickedVesselMarker);

                    if (clickedVesselMarker)
                    {
                        dragging = false;
                        bodyMenuBody = null;
                    }

                    if (controlRequest is not null)
                    {
                        pendingVesselSwitch = controlRequest;
                        vesselMenuMember = null;
                    }

                    bool clickedBodyMenu = false;
                    DrawBodyMapOverlay(
                        system, camera, aspect, simTime, host.Width, host.Height, uiScale,
                        !clickedVesselMarker, ref bodyMenuBody, ref bodyMenuPos,
                        ref targetMember, ref targetBody, ref focus, ref distance, ref clickedBodyMenu);
                    if (clickedBodyMenu)
                    {
                        dragging = false;
                        vesselMenuMember = null;
                    }
                }
                else
                {
                    vesselMenuMember = null;
                    bodyMenuBody = null;

                    // 飞行视图右键部件菜单：右键拾取当前受控船的单个部件，打开信息面板并在渲染里高亮该部件。
                    VesselAssembly? activeAssembly = activeMember.Assembly;
                    if (activeAssembly is null || partMenuVesselId != activeMember.Id
                        || partMenuIndex >= activeAssembly.Parts.Count)
                    {
                        partMenuIndex = -1;
                        partMenuVesselId = null;
                    }

                    float2 mousePos = ImGui.GetIO().MousePos;
                    bool mouseFreeNow = !ImGui.GetIO().WantCaptureMouse;
                    if (activeAssembly is not null && mouseFreeNow)
                    {
                        if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                        {
                            Double3 pickBase = vesselWorld - vessel.Attitude.Orientation.Rotate(vessel.CenterOfMassLocal);
                            int picked = PickPartAtScreen(activeAssembly, camera, aspect, mousePos,
                                host.Width, host.Height, pickBase, shipAxis, shipRollAxis, out _);
                            if (picked >= 0)
                            {
                                partMenuIndex = picked;
                                partMenuVesselId = activeMember.Id;
                                if (!partMenuPinned)
                                {
                                    partMenuPos = mousePos;
                                    partMenuNeedsPos = true;
                                }
                            }
                            else if (!partMenuPinned)
                            {
                                partMenuIndex = -1;
                                partMenuVesselId = null;
                                partMenuNeedsPos = false;
                            }
                        }
                        else if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && partMenuIndex >= 0 && !partMenuPinned)
                        {
                            // 左键点菜单外空白（点菜单窗口本身会被 ImGui 捕获 → mouseFreeNow = false）关闭面板；
                            // 固定（pinned）状态下点外面不关闭，只有 Close / 切船 / 切视图 / 暂停才关。
                            partMenuIndex = -1;
                            partMenuVesselId = null;
                            partMenuNeedsPos = false;
                        }
                    }

                    if (partMenuIndex >= 0 && activeAssembly is not null && partMenuVesselId == activeMember.Id)
                    {
                        if (DrawPartMenu(activeAssembly, vessel, partMenuIndex, ref partMenuPos, ref partMenuPinned,
                                partMenuNeedsPos, host.Width, host.Height, uiScale))
                        {
                            partMenuIndex = -1;
                            partMenuVesselId = null;
                            partMenuPinned = false;
                            partMenuNeedsPos = false;
                        }
                        partMenuNeedsPos = false;
                    }
                }

                // 高度/速度读数与导航球在飞行视图和地图视图都显示：地图上也要看姿态与速度。
                Double3? nodeDirection = vessel.Node is { } activeNode && !vessel.IsBurning
                    ? activeNode.DeltaVVector(vessel.Orbit)
                    : vessel.IsBurning
                        ? vessel.ActiveThrustDirection
                        : null;

                // TARGET 相对坐标系：绝对世界速度差（航天器目标 = 对方船体速度，天体目标 = 天体公转速度）。
                Double3? targetRelativeVelocity = HasTarget()
                    ? (vessel.Body.AbsoluteVelocityAt(simTime) + vessel.VelocityAt(simTime)) - TargetWorldVelocity(simTime)
                    : null;

                Log.Stage("hud");
                DrawHud(vessel, simTime, ref altitudeAgl, ref speedFrame, host.Width, host.Height, uiScale,
                    targetRelativeVelocity);

                Log.Stage("navball");
                // 速度传真实状态（地面接触/点火时解析轨道已经不可信）；导航球内部按 5 cm/s 判静止。
                NavBallRenderer.Draw(
                    shipAxis,
                    shipRollAxis,
                    radialNow,
                    // 速度标记跟随速度口径：SURFACE 用相对自转地面的速度（落地时归零，标记不画），
                    // ORBIT 用相对天体中心的惯性速度；TARGET 用相对目标的绝对速度差。
                    speedFrame == 0
                        ? vessel.GroundVelocityAt(simTime)
                        : speedFrame == 2 && targetRelativeVelocity is { } targetRelative
                            ? targetRelative
                            : vessel.VelocityAt(simTime),
                    nodeDirection,
                    // 自转轴：所有天体绕世界 +Y 自西向东自转。
                    Double3.UnitY,
                    host.Width,
                    host.Height,
                    uiScale);

                // 导航球旁的八个独立 SAS 模式按钮（稳定、节点 + 六个方向）。
                DrawSasButtons(vessel, host.Width, host.Height, uiScale, HasTarget());

                // 轨道事件标记（Ap/Pe/AN/DN）：悬停看数值，左键常驻，再点取消。仅地图视图显示，
                // 飞行视图里折线点与标签都不画（切过去不会残留字母）。
                if (!flightView)
                    DrawOrbitMarkerOverlay(orbitMarkers, system, camera.Eye, simTime,
                        host.Width, host.Height, uiScale);
            }

            Log.Stage("imgui render");
            host.EndUiFrame();

            // ── 提交 GPU ──
            // 这一帧的全部绘制（阴影、场景、粒子/尾焰、线 overlay、透明、SSR、bloom、合成、
            // ImGui overlay）由渲染器一次录完并 present。窗口尺寸变化也由 RenderHost 处理。
            Log.Stage("draw");
            extract.Scene.AntiAliasing = antiAliasing;
            host.Draw(extract.Scene);
            Log.Stage("present");

            // 启动耗时的客观口径：从进入 Run() 到首帧提交（含加载、上传、管线与首帧录制）。
            if (Log.Frame == 1)
                Log.Info($"[boot] 首帧提交于启动后 {(Environment.TickCount64 - bootTick) / 1000.0:F2}s（{(lowQuality ? "low" : "high")} 画质）");

            // ── 帧内截图：在第 N 帧把渲染结果本身回读存 PNG ──
            // 渲染器只写 PNG；传 .bmp 时实际落盘的是同名 .png，日志报真实路径。
            if (Log.Frame >= shotFrame)
            {
                CaptureRequestedFrame(
                    flightView ? "flight" : "map",
                    cameraShot is not null ? "free-camera" : null,
                    camera,
                    simTime,
                    near,
                    far,
                    cameraFovY,
                    uiPresent: true
                );
            }

            // --frames：开窗冒烟，跑够帧数就自己关。
            if (framesToRun > 0 && Log.Frame >= framesToRun)
            {
                double elapsed = now - runStartTime;
                double fps = elapsed > 1e-6 ? framesToRun / elapsed : 0.0;
                Log.Info($"[frames] reached {framesToRun} frames in {elapsed:F1}s ({fps:F1} fps), closing");
                host.Window.ShouldClose = true;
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

    // ── 收尾 ──
    // GPU 资源（交换链、管线、网格缓冲、VMA 分配器）全部归渲染器所有，RenderHost 的 Dispose
    // 按"ImGui 后端 → 渲染器 → 窗口"的顺序释放，所以这里不再手写任何 vkDestroy*。
    //
    // 收尾：释放统一物理调度器持有的所有局部物理世界（缓冲池/仿真/瓦片形状）。
    physics.Dispose();
}

/// <summary>
/// 左上角面板：时间控制 + 天体列表 + 焦点天体 + 飞船 + 机动节点 + 转移规划。
/// 文字用英文——ImGui 默认字体只有 ASCII 字形，中文会渲染成方块。
/// </summary>
/// <summary>飞行/地图视图右下角的分级 HUD：最下面 = 下一次按空格触发的级（KSP 风格），叠在速度读数正上方。</summary>
static void DrawStagingHud(Vessel vessel, int width, int height, float scale)
{
    if (vessel.Staging is not { } staging || staging.StageCount == 0)
        return;

    // 前景 drawlist：放在屏幕右侧、与导航球/速度读数同一列居中，底边贴着速度数值上方
    // （宽 216 + 右边距 16 = 2·(球半径 84 + 球边距 40)，中心正好落在导航球中轴线上）。
    ImDrawListPtr dl = ImGui.GetForegroundDrawList();
    ImFontPtr font = ImGui.GetFont();
    float navRadius = NavBallRenderer.BallRadius * scale;
    float navCenterX = width - navRadius - (NavBallRenderer.BallMargin * scale);
    float navCenterY = height - navRadius - (NavBallRenderer.BallMargin * scale);
    float speedY = navCenterY - navRadius - (50f * scale);
    float panelWidth = 216f * scale;
    float x0 = navCenterX - (panelWidth * 0.5f);
    float y = speedY - (8f * scale);

    // 只显示尚未触发的级；最下面 = 下一次按空格的级（与 VAB 面板同序）。
    for (int i = staging.NextStageIndex; i < staging.Stages.Count; i++)
    {
        StageGroup group = staging.Stages[i];
        bool next = i == staging.NextStageIndex;
        float cardH = (22f + (group.Actions.Count * 17f) + 6f) * scale;
        y -= cardH;

        ImColor8 bg = next ? new ImColor8(28, 44, 66, 232) : new ImColor8(15, 21, 32, 218);
        ImColor8 border = next ? new ImColor8(255, 196, 96, 255) : new ImColor8(56, 76, 106, 230);
        dl.AddRectFilled(new float2(x0, y), new float2(x0 + panelWidth, y + cardH), bg);
        dl.AddRect(new float2(x0, y), new float2(x0 + panelWidth, y + cardH), border, 3f * scale);

        string header = $"STAGE {i + 1}" + (next ? "  NEXT [SPACE]" : string.Empty);
        ImColor8 headerColor = next ? new ImColor8(255, 216, 150, 255) : new ImColor8(220, 232, 248, 255);
        dl.AddText(font, 12f * scale, new float2(x0 + (9f * scale), y + (4f * scale)), headerColor, header);

        float rowY = y + (22f * scale);
        foreach (StageAction action in group.Actions)
        {
            bool engine = action.Kind == StageActionKind.Engine;
            ImColor8 tag = engine ? new ImColor8(255, 190, 110, 255) : new ImColor8(126, 214, 240, 255);
            string line = (engine ? "ENG  " : "SEP  ") + VabUi.ShortStageName(action.DisplayName);
            dl.AddText(font, 11f * scale, new float2(x0 + (12f * scale), rowY), tag, line);
            rowY += 17f * scale;
        }

        y -= 5f * scale;
    }

    y -= (18f * scale);
    dl.AddText(font, 12f * scale, new float2(x0 + (2f * scale), y),
        new ImColor8(190, 206, 230, 235), "STAGING   SPACE: next stage");
}

static void DrawPanel(
    StarSystem system,
    ref CelestialBody focus,
    Vessel vessel,
    ViewerState ui,
    ref double simTime,
    ref int warpIndex,
    ref double timeScale,
    double effectiveScale,
    bool paused,
    double[] warpRates,
    bool flightView,
    bool chaseCamera,
    ref bool trackVessel,
    float uiScale)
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

    ImGui.SetNextWindowPos(new float2(12f * uiScale, 12f * uiScale), ImGuiCond.FirstUseEver);
    ImGui.SetNextWindowSize(new float2(404f * uiScale, 870f * uiScale), ImGuiCond.FirstUseEver);

    if (ImGui.Begin("TSP"u8))
    {
        ImGui.Text($"T+ {Num(simTime / SecondsPerDay, "F3"),10} d");
        // 显示**实际生效**的倍率；选了更高挡但被局部限速（发动机 5x / 对准 1x / 地面 1x）时，
        // 把选择的挡位放括号里，避免"显示 1e5x 其实只跑 1x"这种与实际不符的读数。
        string warpLine = Math.Abs(effectiveScale - timeScale) < 1e-9
            ? $"warp  {FormatWarp(timeScale)}x  [{warpIndex + 1}/{warpRates.Length}]"
            : $"warp  {FormatWarp(effectiveScale)}x (set {FormatWarp(timeScale)})  [{warpIndex + 1}/{warpRates.Length}]";
        ImGui.Text($"{warpLine}{(paused ? "  PAUSED" : "")}");
        ImGui.Text($"view  {(flightView ? "Flight" : "Map")}    (M to toggle)");

        if (flightView)
        {
            ImGui.Text($"cam   {(chaseCamera ? "Chase" : "Free orbit")}  (C to toggle)");
        }
        else
        {
            ImGui.Text($"cam   {(trackVessel ? "Track vessel" : "Free orbit")}  (F to toggle)");
            if (UiButton(trackVessel ? "Untrack vessel"u8 : "Track vessel"u8))
                trackVessel = !trackVessel;
        }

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
            OrbitalElements vesselElements = vessel.Orbit.Elements;
            double inclinationDeg = vesselElements.Inclination * 180.0 / Math.PI;
            double periapsisAlt = vesselElements.PeriapsisRadius - vessel.Body.Radius;
            double apoapsisRadius = vesselElements.ApoapsisRadius;
            bool elliptic = vesselElements.IsElliptic;

            ImGui.Text($"  a         {Num(vesselElements.SemiMajorAxis / 1000.0, "N0"),12} km");
            ImGui.Text($"  e         {Num(vesselElements.Eccentricity, "F5"),12}");
            ImGui.Text($"  inc       {Num(inclinationDeg, "F2"),12} deg");
            if (elliptic)
                ImGui.Text($"  period    {FormatDuration(vessel.Orbit.Period),12}");
            else
                ImGui.Text("  period    hyperbolic");

            ImGui.Text($"  periapsis {FormatDistance(periapsisAlt),12} alt");
            if (elliptic && double.IsFinite(apoapsisRadius))
                ImGui.Text($"  apoapsis  {FormatDistance(apoapsisRadius - vessel.Body.Radius),12} alt");
            else
                ImGui.Text("  apoapsis  -");
        }

        // ── 再入热状态（--reentry 或已经热起来时显示） ──
        if (Environment.GetCommandLineArgs().Contains("--reentry") || vessel.Thermal.MaxTemperatureK > 330.0)
        {
            ReentryThermalState thermal = vessel.Thermal;
            AirData airNow = vessel.AirData;
            ImGui.Separator();
            ImGui.Text($"reentry  Tmax {thermal.MaxTemperatureK,5:F0} K  shock {thermal.ShockTemperatureK,5:F0} K");
            ImGui.Text($"  air     M {airNow.Mach,5:F2}  q {Num(airNow.DynamicPressure / 1000.0, "F2"),6} kPa");
            ImGui.Text($"  plasma  {thermal.PlasmaStrength,4:F2}  entry {thermal.EntryStrength,4:F2}  fx {thermal.FxState,4:F2}  aoa {thermal.AngleOfAttackDeg,3:F0}");
            if (vessel.Assembly is { } thermalAssembly)
            {
                int count = Math.Min(thermal.PartCount, thermalAssembly.Parts.Count);
                for (int i = 0; i < count; i++)
                {
                    string id = thermalAssembly.Parts[i].Definition.Id;
                    ImGui.Text(
                        $"  {id,-15} {thermal.TemperatureK[i],5:F0} K  abl {thermal.AblatorKg[i],4:F1} kg  {thermal.AblationRateKgPerS[i],4:F2} kg/s");
                }
            }
        }

        if (paused) ImGui.BeginDisabled();
        if (UiButton("Place on ground"u8))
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
        if (paused) ImGui.EndDisabled();

        ImGui.TextDisabled("G place on ground / land by impact");

        // ── 姿态 ──
        // 这几个数是"手感"的唯一客观依据：轮子力矩上限、当前合力矩、对准误差。
        // 反作用轮不再随累计动量饱和（当前没有 RCS/矢量可卸载），所以这里显示可用力矩而不是百分比。
        if (vessel.AttitudePhysicsEnabled)
        {
            double wheelMax = vessel.Assembly?.ReactionWheelTorque ?? 0.0;

            double error = vessel.BurnAlignmentError() * 180.0 / Math.PI;
            double gimbalRange = vessel.Assembly?.GimbalRange ?? 0.0;
            bool hasRcs = (vessel.Assembly?.RcsTorque ?? 0.0) > 0.0;

            ImGui.Separator();
            ImGui.Text($"att  w {vessel.Attitude.AngularVelocity.Length,7:F3} rad/s");
            ImGui.Text($"wheel {wheelMax,6:F0} N.m   tq {vessel.LastAttitudeTorque,7:F0} N.m");
            if (gimbalRange > 0.0)
            {
                double gimbal = vessel.Gimbal.Deflection.Length * 180.0 / Math.PI;
                ImGui.Text($"gim  {gimbal,6:F1} deg   aim {error,5:F1} deg");
            }
            else
            {
                ImGui.Text($"aim {error,5:F1} deg");
            }

            string rcsText = hasRcs ? $"   rcs {(vessel.Control.RcsEnabled ? "ON" : "OFF")}" : string.Empty;
            ImGui.Text($"sas  {FormatSasMode(vessel.Sas)}{rcsText}");
            ImGui.TextDisabled("T sas on/off / mode buttons left of navball");

            // 油门的显示要把"真的在烧"和"只是把杆推上去了"分开：
            // 没有这个区分，玩家看到 100% 却不动，会以为是 bug（那确实是）。
            string engine = vessel.IsManualThrusting ? "MANUAL" : vessel.BurnPhase.ToString();
            ImGui.Text($"thr  {vessel.Control.Throttle * 100.0,6:F0}%   {engine}");
            ImGui.TextDisabled("Z full / X cut / Shift,Ctrl ramp");
        }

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

            if (paused) ImGui.BeginDisabled();
            if (UiButton("Abort burn"u8))
                vessel.AbortBurn();
            if (paused) ImGui.EndDisabled();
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

            if (UiButton("Execute"u8) && !paused)
            {
                // 这里要写 ref 参数，不能用 lambda，只能显式 try/catch。
                try
                {
                    // 直接跳到点火起点：点火会自动触发，warp 同时抬到发动机允许的最高档 5x，
                    // 否则 182 秒的燃烧在 1x 下要看三分钟；也别想更快（点火期间限挡 5x）。
                    simTime = Math.Max(simTime, node.Time - burnDuration * 0.5);
                    warpIndex = Math.Max(warpIndex, EngineWarpCapIndex(warpRates));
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
            if (UiButton("Clear"u8))
                Guarded("clear", vessel.ClearManeuverNode);

            if (!hasDeltaV)
                ImGui.TextColored(new float4(0.85f, 0.75f, 0.35f, 1.0f), "  draft: use +/- to add dv"u8);
        }
        else
        {
            ImGui.Text("  (no node)"u8);

            if (UiButton("Node @ periapsis"u8))
                Guarded("draft pe", () => ui.Say(
                    $"draft node at {FormatDuration(vessel.PlaceDraftNode(currentTime, atApoapsis: false).Time - currentTime)}",
                    currentTime));

            ImGui.SameLine();
            if (UiButton("Node @ apoapsis"u8))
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

            if (UiButton($"Plan to {target.DisplayName}"))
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
            if (UiButton("Circularize @ periapsis"u8))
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
        ImGui.Text("F    track vessel (map)   ESC  menu"u8);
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
    int width,
    int height,
    float scale,
    Double3? targetRelativeVelocity = null)
{
    ImDrawListPtr list = ImGui.GetForegroundDrawList();
    ImFontPtr font = ImGui.GetFont();

    var valueColor = new ImColor8(240, 246, 255, 255);
    var modeColor = new ImColor8(130, 165, 210, 255);
    var hoverColor = new ImColor8(255, 210, 90, 255);

    Double3 position = vessel.PositionAt(simTime);
    Double3 velocity = vessel.VelocityAt(simTime);

    float centerX = width * 0.5f;
    float modeFontSize = 15f * scale;

    // ── 高度（顶部中心）──
    // 按当前 simTime 求位置：解析滑行时 _position 停在最后一次点火，直接读
    // SurfaceAltitude 会让高轨道读数一直卡在点火结束高度。
    double altitude = altitudeAgl
        ? vessel.SurfaceAltitudeAt(simTime)
        : position.Length - vessel.Body.Radius;

    string altitudeText = FormatDistance(altitude);
    string altitudeMode = altitudeAgl ? "AGL" : "ASL";

    float altitudeFontSize = 52f * scale;
    float altitudeY = 8f * scale;

    float2 altitudeExtent = font.CalcTextSizeA(altitudeFontSize, float.MaxValue, 0f, altitudeText);
    float2 altitudeModeExtent = font.CalcTextSizeA(modeFontSize, float.MaxValue, 0f, altitudeMode);

    float altitudeX = centerX - altitudeExtent.X * 0.5f;
    var altitudeRectMin = new float2(altitudeX - (16f * scale), altitudeY - (4f * scale));
    var altitudeRectMax = new float2(
        altitudeX + altitudeExtent.X + (16f * scale),
        altitudeY + altitudeExtent.Y + altitudeModeExtent.Y + (8f * scale));

    bool altitudeHovered = IsMouseInside(altitudeRectMin, altitudeRectMax);

    list.AddText(font, altitudeFontSize, new float2(altitudeX, altitudeY),
        altitudeHovered ? hoverColor : valueColor, altitudeText);
    list.AddText(font, modeFontSize,
        new float2(centerX - altitudeModeExtent.X * 0.5f, altitudeY + altitudeExtent.Y + (2f * scale)),
        altitudeHovered ? hoverColor : modeColor, altitudeMode);

    if (altitudeHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
    {
        Program.UiClickHook?.Invoke();
        altitudeAgl = !altitudeAgl;
    }

    // ── 速度（导航球正上方）──
    // 位置/半径与 NavBallRenderer 共用常量：速度读数压在导航球正上方，不能两处各写一份。
    float navRadius = NavBallRenderer.BallRadius * scale;
    var navCenter = new float2(
        width - navRadius - (NavBallRenderer.BallMargin * scale),
        height - navRadius - (NavBallRenderer.BallMargin * scale));

    // 三种口径（天体已接入自转，SURFACE 是随转参考系）：
    //   SURFACE = 相对地面：v − Ω×r（Ω 沿 +Y，r 相对当前天体中心）。贴地静止时为零；
    //             轨道上等于惯性速度减去天体表面自转速度（赤道低轨约差 465~530 m/s）。
    //   ORBIT   = 相对轨道 / 相对天体中心的惯性速度（开普勒轨道用的就是它）。
    //   TARGET  = 相对目标（航天器或天体）的绝对世界速度差；没设目标时自动跳过。
    bool hasTargetFrame = targetRelativeVelocity is not null;
    if (speedFrame == 2 && !hasTargetFrame)
        speedFrame = 1;

    double speed;
    string speedMode;
    if (speedFrame == 2 && targetRelativeVelocity is { } relativeVelocity)
    {
        speed = relativeVelocity.Length;
        speedMode = "TARGET";
    }
    else if (speedFrame == 0)
    {
        speed = vessel.GroundVelocityAt(simTime).Length;
        speedMode = "SURFACE";
    }
    else
    {
        speed = velocity.Length;
        speedMode = "ORBIT";
    }

    string speedText = FormatSpeed(speed);

    float speedFontSize = 32f * scale;
    float speedY = navCenter.Y - navRadius - (50f * scale);

    float2 speedExtent = font.CalcTextSizeA(speedFontSize, float.MaxValue, 0f, speedText);
    float2 speedModeExtent = font.CalcTextSizeA(modeFontSize, float.MaxValue, 0f, speedMode);

    var speedRectMin = new float2(navCenter.X - speedExtent.X * 0.5f - (16f * scale), speedY - (4f * scale));
    var speedRectMax = new float2(
        navCenter.X + speedExtent.X * 0.5f + (16f * scale),
        speedY + speedExtent.Y + speedModeExtent.Y + (6f * scale));

    bool speedHovered = IsMouseInside(speedRectMin, speedRectMax);

    list.AddText(font, speedFontSize,
        new float2(navCenter.X - speedExtent.X * 0.5f, speedY),
        speedHovered ? hoverColor : valueColor, speedText);
    list.AddText(font, modeFontSize,
        new float2(navCenter.X - speedModeExtent.X * 0.5f, speedY + speedExtent.Y + 1f),
        speedHovered ? hoverColor : modeColor, speedMode);

    if (speedHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
    {
        Program.UiClickHook?.Invoke();
        speedFrame = (speedFrame + 1) % (hasTargetFrame ? 3 : 2);
    }
}

/// <summary>
/// 在向阳半球里找一个陆地落点：先看正午点，不是陆地就螺旋向外找。
///
/// 为什么不能直接放在正午点：那颗星球 58% 是海，正午点很可能在水下。
/// </summary>
/// <summary>Cloud weather-map R channel (coverage) at a body-fixed direction; 0 when no weather map is loaded.</summary>
static double AuroraSkyCoverage(CloudWeatherTexture? weather, Double3 bodyDir)
{
    if (weather is null)
        return 0.0;
    double u = (Math.Atan2(bodyDir.Z, bodyDir.X) / (Math.PI * 2.0)) + 0.5;
    double v = 0.5 - (Math.Asin(Math.Clamp(bodyDir.Y, -1.0, 1.0)) / Math.PI);
    int x = Math.Clamp((int)(u * weather.Width), 0, weather.Width - 1);
    int y = Math.Clamp((int)(v * weather.Height), 0, weather.Height - 1);
    return weather.Rgba[((y * weather.Width) + x) * 4] / 255.0;
}

static Double3 RotateAroundAxis(Double3 v, Double3 axis, double angle)
{
    axis = axis.Normalized;
    double c = Math.Cos(angle);
    double s = Math.Sin(angle);
    return ((v * c) + (Double3.Cross(axis, v) * s) + (axis * (Double3.Dot(axis, v) * (1.0 - c)))).Normalized;
}

/// <summary>Nearest land (raw height above sea level) around <paramref name="dir" />, still on the night side.</summary>
static Double3 FindAuroraLandNear(TerrainSurface surface, Double3 dir, Double3 antiSun)
{
    if (surface.RawHeightAt(dir) > surface.SeaLevel)
        return dir;
    Double3 a = Double3.Cross(dir, Double3.UnitY);
    if (a.LengthSquared < 1e-8)
        a = Double3.Cross(dir, Double3.UnitZ);
    a = a.Normalized;
    Double3 b = Double3.Cross(dir, a);
    for (double offset = 0.015; offset < 0.30; offset += 0.015)
    {
        for (int step = 0; step < 24; step++)
        {
            double angle = step * Math.PI / 12.0;
            Double3 candidate = (dir + (a * (Math.Cos(angle) * offset)) + (b * (Math.Sin(angle) * offset))).Normalized;
            if (Double3.Dot(candidate, antiSun) <= 0.1)
                continue;
            if (surface.RawHeightAt(candidate) > surface.SeaLevel)
                return candidate;
        }
    }
    return default;
}

// ── 极光场噪声的 CPU 移植（只给 --aurora-view ground 选机位/落点用，必须与 ShaderSources.Aurora.cs 同式） ──
// 与 shader 一样是梯度（Perlin）噪声：哈希、12 个方向表、五次插值与 GLSL 的 AuroraCellHash/AURORA_GRADS 完全一致。
static uint AuroraCellHash(int cx, int cy, int cz)
{
    unchecked
    {
        uint h = ((uint)cx * 73856093u) ^ ((uint)cy * 19349663u) ^ ((uint)cz * 83492791u);
        h ^= h >> 13;
        h *= 1597334677u;
        h ^= h >> 15;
        return h;
    }
}

static (int X, int Y, int Z) AuroraGrad(int index) => index switch
{
    0 => (1, 1, 0),
    1 => (-1, 1, 0),
    2 => (1, -1, 0),
    3 => (-1, -1, 0),
    4 => (1, 0, 1),
    5 => (-1, 0, 1),
    6 => (1, 0, -1),
    7 => (-1, 0, -1),
    8 => (0, 1, 1),
    9 => (0, -1, 1),
    10 => (0, 1, -1),
    _ => (0, -1, -1),
};

static float AuroraPerlinCpu(float x, float y, float z)
{
    int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y), iz = (int)MathF.Floor(z);
    float fx = x - ix, fy = y - iy, fz = z - iz;
    float ux = fx * fx * fx * ((fx * ((fx * 6f) - 15f)) + 10f);
    float uy = fy * fy * fy * ((fy * ((fy * 6f) - 15f)) + 10f);
    float uz = fz * fz * fz * ((fz * ((fz * 6f) - 15f)) + 10f);

    float Corner(int ox, int oy, int oz, float dx, float dy, float dz)
    {
        (int X, int Y, int Z) g = AuroraGrad((int)(AuroraCellHash(ix + ox, iy + oy, iz + oz) % 12u));
        return (g.X * dx) + (g.Y * dy) + (g.Z * dz);
    }

    float n000 = Corner(0, 0, 0, fx, fy, fz);
    float n100 = Corner(1, 0, 0, fx - 1f, fy, fz);
    float n010 = Corner(0, 1, 0, fx, fy - 1f, fz);
    float n110 = Corner(1, 1, 0, fx - 1f, fy - 1f, fz);
    float n001 = Corner(0, 0, 1, fx, fy, fz - 1f);
    float n101 = Corner(1, 0, 1, fx - 1f, fy, fz - 1f);
    float n011 = Corner(0, 1, 1, fx, fy - 1f, fz - 1f);
    float n111 = Corner(1, 1, 1, fx - 1f, fy - 1f, fz - 1f);
    float a = n000 + ((n100 - n000) * ux);
    float b = n010 + ((n110 - n010) * ux);
    float c = n001 + ((n101 - n001) * ux);
    float d = n011 + ((n111 - n011) * ux);
    float e = a + ((b - a) * uy);
    float f = c + ((d - c) * uy);
    return e + ((f - e) * uz);
}

static float AuroraNoise3Cpu(float x, float y, float z) => (AuroraPerlinCpu(x, y, z) * 0.5f) + 0.5f;

static float AuroraNoise2Cpu(float x, float y) => AuroraNoise3Cpu(x, y, 0f);

static float AuroraMixCpu(float a, float b, float t) => a + ((b - a) * Math.Clamp(t, 0f, 1f));

static float AuroraSmoothStepCpu(float e0, float e1, float x)
{
    float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
    return t * t * (3f - (2f * t));
}

static float AuroraCircleCpu(float lon, float freq, float ox, float oy) =>
    AuroraNoise2Cpu((MathF.Cos(lon) * freq) + ox, (MathF.Sin(lon) * freq) + oy);

static float AuroraCircleFbmCpu(float lon, float freq, float ox, float oy, int octaves)
{
    float sum = 0f, amp = 0.5f, total = 0f;
    for (int i = 0; i < octaves; i++)
    {
        sum += amp * AuroraCircleCpu(lon, freq, ox, oy);
        total += amp;
        freq *= 2.03f;
        ox += 17.3f;
        oy += 5.1f;
        amp *= 0.5f;
    }
    return sum / MathF.Max(total, 1.0e-4f);
}

/// <summary>
///     CPU mirror of the shader's main-ribbon centre offset at a body-fixed direction (slow warp + meander +
///     three-octave fold, all gradient noise) and the local torn/effective half width plus the clump noise that
///     decides whether the ribbon is present or broken by a gap there. Used only to place the fixed
///     --aurora-view ground camera under a bright, continuous part of the actual animated ribbon.
/// </summary>
static float AuroraBandOffsetCpu(
    Double3 dirBody, AuroraProfile profile, double now, out float halfWidth, out float clump)
{
    (Double3 north, Double3 east, Double3 forward) = AuroraGeometry.MagneticBasisBody(profile);
    float bx = (float)dirBody.X, by = (float)dirBody.Y, bz = (float)dirBody.Z;
    float lon = MathF.Atan2((float)Double3.Dot(dirBody, forward), (float)Double3.Dot(dirBody, east));
    float seed = profile.Seed;
    float phase = (float)(now * profile.AnimSpeed);
    float foldStrength = (float)profile.FoldStrength;

    float warpSlow = AuroraCircleCpu(lon, 1.9f, (seed * 2.7f) + (phase * 0.18f), (seed * 11.3f) - (phase * 0.14f)) - 0.5f;
    float lonW = lon + (warpSlow * 0.55f);

    float meanderA = AuroraCircleFbmCpu(
        lon, 2.2f, (phase * 0.30f) + (seed * 13.1f), (seed * 7.7f) - (phase * 0.24f), 2) - 0.5f;
    float shiftMain = meanderA * 0.95f * foldStrength;

    float f1 = AuroraNoise3Cpu(
        (bx * 5.2f) + (phase * 0.20f) + (seed * 5.1f), (by * 5.2f) + (seed * 3.7f), (bz * 5.2f) + (phase * 0.16f) - (seed * 2.9f)) - 0.5f;
    float f2 = AuroraNoise3Cpu(
        (bx * 12.7f) + (seed * 1.9f), (by * 12.7f) + (phase * 0.20f) + (seed * 8.1f), (bz * 12.7f) + (seed * 6.3f)) - 0.5f;
    float f3 = AuroraNoise3Cpu(
        (bx * 27.0f) + (phase * 0.12f) + (seed * 4.4f), (by * 27.0f) + (seed * 9.2f), (bz * 27.0f) + (phase * 0.10f)) - 0.5f;
    float foldMain = ((f1 * 0.95f) + (0.62f * f2) + (0.34f * f3)) * foldStrength;

    float wNoise = AuroraCircleCpu(lonW, 4.6f, (seed * 3.3f) + (phase * 0.20f), (seed * 19.1f) - (phase * 0.20f));
    float wBroad = AuroraCircleFbmCpu(lonW, 3.1f, (seed * 8.8f) + (phase * 0.12f), (seed * 5.5f) - (phase * 0.14f), 2);
    float widthFluc = AuroraMixCpu(0.55f, 1.45f, AuroraSmoothStepCpu(0.30f, 0.70f, wBroad)) * (0.72f + (0.56f * wNoise));
    clump = AuroraCircleFbmCpu(lonW, 4.1f, (seed * 14.7f) + (phase * 0.16f), (seed * 6.9f) - (phase * 0.15f), 2);
    float edgeN = AuroraCircleCpu(lonW, 8.5f, (seed * 11.5f) + (phase * 0.30f), (seed * 2.4f) - (phase * 0.26f));
    float edgeTear = AuroraMixCpu(0.68f, 1.14f, edgeN);
    float wBase = MathF.Max((float)profile.OvalHalfWidth * (1f + ((float)profile.WidthVariance * ((wNoise * 2f) - 1f))), 0.006f);
    halfWidth = wBase * widthFluc * edgeTear;
    return shiftMain + foldMain;
}

static Double3 LatDirBody(Double3 north, Double3 eq, double latNorm)
{
    double a = Math.Clamp(latNorm, -1.0, 1.0) * (Math.PI * 0.5);
    return ((north * Math.Sin(a)) + (eq * Math.Cos(a))).Normalized;
}

/// <summary>
///     --aurora-view ground 的落点：在夜侧一圈磁子午线上找陆地，并按 shader 同式的 ribbon 偏移把落点放在
///     "风暴后卵形带中心向赤道偏一个半宽 + 视线在 100 km 高度跨越的纬距"处，使 26° 仰角的固定机位正好从帘幕底（绿）
///     穿过中段（蓝紫）看到顶（粉红）；同时优先选天气图 coverage 最低（晴空）的方向。返回体固连单位方向。
/// </summary>
static Double3 FindAuroraGroundSpot(
    TerrainSurface surface, Double3 towardSunBody, AuroraProfile profile, CloudWeatherTexture? weather,
    double now, double activity)
{
    (Double3 north, Double3 east, _) = AuroraGeometry.MagneticBasisBody(profile);
    Double3 antiSun = (-towardSunBody).Normalized;
    Double3 eq = antiSun - (north * Double3.Dot(antiSun, north));
    if (eq.LengthSquared < 1e-8)
        eq = east;
    eq = eq.Normalized;

    double ovalCenterStorm = profile.OvalLatitude - (profile.StormEquatorwardShift * activity);
    const double lookElevation = 26.0 * Math.PI / 180.0;
    // Normalised latitude gained by the 26° look ray between the shell bottom (100 km) and the ground.
    double latGain100Km = ((100_000.0 / Math.Tan(lookElevation)) / surface.MeanRadius) * (2.0 / Math.PI);

    Double3 best = default;
    double bestScore = double.MaxValue;
    bool found = false;
    for (int step = -20; step <= 20; step++)
    {
        double phi = step * 4.5 * Math.PI / 180.0;
        Double3 eqPhi = RotateAroundAxis(eq, north, phi);
        Double3 probeDir = LatDirBody(north, eqPhi, ovalCenterStorm - 0.04);
        if (Double3.Dot(probeDir, antiSun) < 0.15)
            continue;
        float ribbon = AuroraBandOffsetCpu(probeDir, profile, now, out float halfWidth, out float clump);
        // Skip meridians where the ribbon is broken by a gap or torn down to a hairline (the shader's clump gate
        // opens above ~0.44; the site must sit under solid curtain, not inside a dark breakup hole).
        if (clump < 0.42f || halfWidth < 0.022f)
            continue;
        double siteLat = Math.Clamp(ovalCenterStorm + ribbon - halfWidth - latGain100Km, 0.10, 0.88);
        Double3 candDir = LatDirBody(north, eqPhi, siteLat);
        if (Double3.Dot(candDir, antiSun) < 0.15)
            continue;
        Double3 land = FindAuroraLandNear(surface, candDir, antiSun);
        if (land.LengthSquared < 0.5)
            continue;
        Double3 northT = north - (land * Double3.Dot(north, land));
        if (northT.LengthSquared < 1e-8)
            continue;
        northT = northT.Normalized;
        // Penalise meridians where the wavy ribbon drifts out of the frame sideways: sample the shader-equivalent
        // ribbon offset a little east and west of the view axis (at the altitude band) and require it to stay near 0.
        Double3 eastT = Double3.Cross(northT, land);
        if (eastT.LengthSquared < 1e-8)
            continue;
        eastT = eastT.Normalized;
        float lateralShift = 0f;
        float lateralGap = 0f;
        for (int k = -1; k <= 1; k += 2)
        {
            Double3 side = (land + (eastT * (0.10 * k)) + (northT * 0.06)).Normalized;
            lateralShift += MathF.Abs(AuroraBandOffsetCpu(side, profile, now, out _, out float sideClump));
            lateralGap += MathF.Max(0f, 0.42f - sideClump);
        }
        double score = AuroraSkyCoverage(weather, land)
            + (0.8 * AuroraSkyCoverage(weather, (land + (northT * 0.06)).Normalized))
            + (0.6 * AuroraSkyCoverage(weather, (land + (northT * 0.13)).Normalized))
            + (4.0 * lateralShift)
            + (8.0 * lateralGap);
        if (!found || score < bestScore)
        {
            best = land;
            bestScore = score;
            found = true;
        }
    }
    if (found)
        return best;
    // Fallback: nominal storm oval centre, a little equatorward.
    return LatDirBody(north, eq, ovalCenterStorm - 0.08);
}

/// <summary>
///     Builds the fixed --aurora-view camera rigs (no vessel involved):
///     ground = night-side high geomagnetic latitude on clear land looking poleward and up at the oval;
///     orbit = 1900 km over the night side looking down at the geomagnetic pole (the oval ring around it);
///     limb = 1300 km over the night side aimed just inside the horizon so the curtains rise over the limb.
/// </summary>
static ViewerCamera ComputeAuroraCamera(
    string view, StarSystem system, CelestialBody body, TerrainSurface surface, double simTime, double fovY,
    CloudWeatherTexture? weather, Double3 groundSiteBody)
{
    Double3 bodyCenter = body.AbsolutePositionAt(simTime);
    Double3 towardSun = (system.Root.AbsolutePositionAt(simTime) - bodyCenter).Normalized;
    Double3 towardSunBody = body.DirectionToBody(towardSun, simTime);
    AuroraProfile profile = body.Aurora;
    (Double3 north, Double3 east, _) = AuroraGeometry.MagneticBasisBody(profile);
    Double3 antiSun = (-towardSunBody).Normalized;
    Double3 eq = antiSun - (north * Double3.Dot(antiSun, north));
    if (eq.LengthSquared < 1e-8)
        eq = east;
    eq = eq.Normalized;

    static Double3 LatDir(Double3 northAxis, Double3 eqDir, double latNorm)
    {
        double a = Math.Clamp(latNorm, -1.0, 1.0) * (Math.PI * 0.5);
        return ((northAxis * Math.Sin(a)) + (eqDir * Math.Cos(a))).Normalized;
    }

    static Double3 RotateToward(Double3 from, Double3 toward, double angle)
    {
        Double3 axis = Double3.Cross(from, toward);
        if (axis.LengthSquared < 1e-12)
            return from;
        return RotateAroundAxis(from, axis, angle);
    }

    switch (view)
    {
        case "orbit":
        {
            const double altitude = 1_700_000.0;
            Double3 eyeDirBody = LatDir(north, eq, 0.32);
            Double3 targetDirBody = LatDir(north, eq, 0.82);
            Double3 eyeDirW = body.DirectionToWorld(eyeDirBody, simTime);
            Double3 targetDirW = body.DirectionToWorld(targetDirBody, simTime);
            Double3 eye = bodyCenter + (eyeDirW * (surface.MeanRadius + altitude));
            Double3 target = bodyCenter + (targetDirW * surface.MeanRadius);
            Double3 upHint = body.DirectionToWorld(north, simTime);
            return ViewerCamera.LookAt(eye, target - eye, upHint, fovY, altitude * 1e-4);
        }
        case "limb":
        {
            const double altitude = 1_300_000.0;
            Double3 eyeDirBody = LatDir(north, eq, 0.18);
            Double3 eyeDirW = body.DirectionToWorld(eyeDirBody, simTime);
            double ratio = surface.MeanRadius / (surface.MeanRadius + altitude);
            double horizon = Math.Acos(Math.Clamp(ratio, -1.0, 1.0));
            Double3 targetDirBody = RotateToward(eyeDirBody, north, horizon * 0.92);
            Double3 targetDirW = body.DirectionToWorld(targetDirBody, simTime);
            Double3 eye = bodyCenter + (eyeDirW * (surface.MeanRadius + altitude));
            Double3 target = bodyCenter + (targetDirW * surface.MeanRadius);
            return ViewerCamera.LookAt(eye, target - eye, eyeDirW, fovY, altitude * 1e-4);
        }
        default:
        {
            // "ground": eye 2 m above the chosen land site. The site (picked once from the shader-equivalent ribbon
            // model in FindAuroraGroundSpot) sits one half-width + the 100 km look-ray latitude gain equatorward of
            // the ribbon centre, so the 26° look ray enters the curtain at its green base (~100 km) and leaves it
            // near the pink top (~300 km) — all three colour segments read in one frame, horizon at the bottom.
            Double3 up = body.DirectionToWorld(groundSiteBody, simTime);
            double radius = surface.RadiusAt(groundSiteBody) + 2.0;
            Double3 eye = bodyCenter + (up * radius);
            Double3 northWorld = body.DirectionToWorld(north, simTime);
            Double3 northT = northWorld - (up * Double3.Dot(northWorld, up));
            if (northT.LengthSquared < 1e-8)
                northT = Double3.Cross(up, Double3.UnitY);
            northT = northT.Normalized;
            const double elevation = 26.0 * Math.PI / 180.0;
            Double3 look = ((northT * Math.Cos(elevation)) + (up * Math.Sin(elevation))).Normalized;
            return ViewerCamera.LookAt(eye, look, up, fovY, 0.05);
        }
    }
}

/// <summary>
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

/// <summary>
/// 在向阳半球里找一个"海边"落点（用于 `--seaside` / scripts\play-seaside.cmd）。
///
/// 直接扫高度图纹素（一个纹素 ≈ 4.5 km）而不是在方向上螺旋采样：这颗星的海陆边界在高度图上是一条
/// 1 个纹素宽的窄带——贴着海的陆地纹素几乎都是 raw≈0.50（滩，海拔不到 1 m），而海拔 2 m 以上的陆地
/// 离海已经有几十公里。方向螺旋采样几乎采不到岸线；扫纹素就能准确落在滩上。
/// 条件：落点本身是低海拔陆地（≤40 m）、1 纹素内有海、沿该方向连续 6 纹素（≈27 km）都是海
/// （开阔海面，不是水塘；海冰已被高度场抬成陆地，不算海）。按向阳程度（太阳高度）、开阔程度、
/// 海方向是否集中打分，取最高分。
/// `seaTangent` 返回从落点累加出来的切向单位向量（指向开阔海面，体固连系）。
/// </summary>
static Double3 FindSeasideLandingSpot(TerrainSurface surface, Double3 towardSun, out Double3 seaTangent)
{
    Double3 sun = towardSun.Normalized;
    seaTangent = default;

    if (!surface.HasSea || surface.HeightMap is not { } heightMap)
        return FindSunlitLandingSpot(surface, towardSun);

    int width = heightMap.Width;
    int height = heightMap.Height;
    byte[] rgba = heightMap.Rgba;
    double seaLevel = surface.SeaLevel;

    // 滨海低地的高度上限：40 m。raw → m 是 pow(...,1.8)·MaxElevation，反推 raw 上限。
    double maxNormalized = Math.Pow(Math.Min(40.0, surface.MaxElevation * 0.25) / surface.MaxElevation, 1.0 / 1.8);
    double maxRaw = seaLevel + maxNormalized * (1.0 - seaLevel);

    double Texel(int x, int y)
    {
        y = Math.Clamp(y, 0, height - 1);
        x = ((x % width) + width) % width;
        return rgba[(y * width + x) * 4] / 255.0;
    }

    int[] dirX = { 1, 1, 0, -1, -1, -1, 0, 1 };
    int[] dirY = { 0, 1, 1, 1, 0, -1, -1, -1 };

    Double3 best = default;
    Double3 bestSea = default;
    double bestScore = double.NegativeInfinity;
    double bestElevation = 0.0;
    double bestSunDot = 0.0;
    int bestX = 0, bestY = 0;

    for (int y = 0; y < height; y++)
    {
        double v = (y + 0.5) / height;

        for (int x = 0; x < width; x++)
        {
            double raw = rgba[(y * width + x) * 4] / 255.0;
            if (raw <= seaLevel || raw > maxRaw)
                continue;

            Double3 candidate = TerrainSurface.FromUv((x + 0.5) / width, v);
            double sunDot = Double3.Dot(candidate, sun);
            if (sunDot < 0.55)
                continue;

            int seaNeighbors = 0;
            for (int k = 0; k < 8; k++)
            {
                if (Texel(x + dirX[k], y + dirY[k]) < seaLevel)
                    seaNeighbors++;
            }

            if (seaNeighbors == 0 || seaNeighbors >= 8)
                continue;

            // 必须是"大陆海岸"而不是量化小岛：高度图是 8-bit，海陆阈值正好落在 127/128 两个灰度之间，
            // 海上常出现 2×2 纹素的 128 小凸起（四周 127 其实是 -23 m 深海），落在那儿四周都是海蚀灰底、
            // 海岸覆盖率≈0（贴图整片灰海底 + 岸线全是悬崖），看着又灰又暗。要求 2 纹素环至少一半是陆地、
            // 4 纹素环至少 5/8 是陆地，落点才在真正的陆地海岸上。
            int landRing2 = 0;
            int landRing4 = 0;
            for (int k = 0; k < 8; k++)
            {
                if (Texel(x + dirX[k] * 2, y + dirY[k] * 2) >= seaLevel)
                    landRing2++;
                if (Texel(x + dirX[k] * 4, y + dirY[k] * 4) >= seaLevel)
                    landRing4++;
            }

            if (landRing2 < 4 || landRing4 < 5)
                continue;

            // 开阔海：沿 1 纹素是海的方向，2..6 纹素都还是海。
            int openRun = 0;
            for (int k = 0; k < 8; k++)
            {
                if (Texel(x + dirX[k], y + dirY[k]) >= seaLevel)
                    continue;

                bool run = true;
                for (int r = 2; r <= 6 && run; r++)
                {
                    if (Texel(x + dirX[k] * r, y + dirY[k] * r) >= seaLevel)
                        run = false;
                }

                if (run)
                    openRun++;
            }

            if (openRun == 0)
                continue;

            // 16 个方位里 4.4 km 与 11.7 km 外都是海的方向累加出海方向；方向要集中（孤岛四周都是海不算）。
            (Double3 east, Double3 north) = TerrainSurface.TangentBasis(candidate);
            Double3 seaSum = default;
            int seaBearings = 0;
            for (int k = 0; k < 16; k++)
            {
                double bearing = k * Math.PI / 8.0;
                Double3 radial = ((east * Math.Cos(bearing)) + (north * Math.Sin(bearing))).Normalized;
                if (surface.RawHeightAt((candidate + radial * 0.0015).Normalized) < seaLevel &&
                    surface.RawHeightAt((candidate + radial * 0.0040).Normalized) < seaLevel)
                {
                    seaSum += radial;
                    seaBearings++;
                }
            }

            if (seaBearings == 0)
                continue;

            double coherence = seaSum.Length / seaBearings;
            if (coherence < 0.35)
                continue;

            double elevation = surface.ElevationFromHeight(raw);
            double score = sunDot * 3.0 + openRun * 0.4 + seaBearings * 0.12 + coherence * 0.5
                           - (raw - seaLevel) / (maxRaw - seaLevel) * 1.2 - Math.Abs(seaNeighbors - 4) * 0.08;

            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
                bestSea = seaSum;
                bestElevation = elevation;
                bestSunDot = sunDot;
                bestX = x;
                bestY = y;
            }
        }
    }

    if (bestScore == double.NegativeInfinity)
    {
        Log.Info("[ground] 海边选点失败（向阳半球里没找到开阔海岸低地），回退阳面陆地");
        return FindSunlitLandingSpot(surface, towardSun);
    }

    Double3 tangent = bestSea - best * Double3.Dot(bestSea, best);
    if (tangent.LengthSquared > 1e-12)
        seaTangent = tangent.Normalized;

    // 往海边挪到几乎贴着水线的沙滩：一个纹素 4.5 km，滩的坡度只有万分之几——纹素中心离水线还有约 1.9 km，
    // 站在那儿海面在画面里只剩地平线下一条缝。沿朝海方向二分到海拔约 0.05 m 的位置（水线再过去几百米），
    // 开场镜头里海面才占得住画面。
    double beachElevation = Math.Min(0.05, surface.MaxElevation * 0.02);
    double beachDelta = (1.0 - seaLevel) * Math.Pow(beachElevation / surface.MaxElevation, 1.0 / 1.8);
    double shoreline = 0.0;
    if (seaTangent.LengthSquared > 0.5)
    {
        double seawardLimit = 0.0;
        for (double a = 0.000005; a < 0.004; a += 0.000005)
        {
            if (surface.RawHeightAt((best + seaTangent * a).Normalized) < seaLevel)
            {
                seawardLimit = a;
                break;
            }
        }

        if (seawardLimit > 0.0)
        {
            double lo = 0.0, hi = seawardLimit;
            for (int i = 0; i < 24; i++)
            {
                double mid = (lo + hi) * 0.5;
                if (surface.RawHeightAt((best + seaTangent * mid).Normalized) > seaLevel + beachDelta)
                    lo = mid;
                else
                    hi = mid;
            }

            best = (best + seaTangent * lo).Normalized;
            tangent = bestSea - best * Double3.Dot(bestSea, best);
            if (tangent.LengthSquared > 1e-12)
                seaTangent = tangent.Normalized;

            shoreline = (seawardLimit - lo) * surface.MeanRadius;
            bestElevation = surface.ElevationFromHeight(surface.RawHeightAt(best));
        }
    }

    Log.Info($"[ground] 海边选点：texel=({bestX},{bestY}) elev={bestElevation:F2} m sunDot={bestSunDot:F2} " +
             $"score={bestScore:F2} 离水线={shoreline:F0} m");
    return best;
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

/// <summary>SAS 模式的面板/日志显示名（英文，ImGui 默认字体没有中文字形）。</summary>
static string FormatSasMode(SasMode mode) => mode switch
{
    SasMode.Manual => "OFF",
    SasMode.Hold => "HOLD",
    SasMode.TrackDirection => "NODE",
    SasMode.Prograde => "PROGRADE",
    SasMode.Retrograde => "RETROGRADE",
    SasMode.Normal => "NORMAL+",
    SasMode.AntiNormal => "NORMAL-",
    SasMode.RadialOut => "RADIAL OUT",
    SasMode.RadialIn => "RADIAL IN",
    SasMode.Target => "TARGET",
    SasMode.AntiTarget => "ANTI-TARGET",
    _ => mode.ToString().ToUpperInvariant(),
};

/// <summary>
/// 导航球左侧的八个 SAS 模式按钮：稳定(Hold)、节点(TrackDirection) + 六个方向模式。
/// 每个按钮独立直达该模式（不再用 V 循环，方便逐个点击测试）；当前生效模式高亮。
/// </summary>
static void DrawSasButtons(Vessel vessel, int width, int height, float scale, bool hasTarget)
{
    const float ButtonWidth = 108f;
    const float ButtonHeight = 24f;
    const float ButtonGap = 4f;
    const float WindowPad = 16f;
    const float BallGap = 10f;

    float radius = NavBallRenderer.BallRadius * scale;
    float margin = NavBallRenderer.BallMargin * scale;
    float centerY = height - radius - margin;
    float ballLeft = width - (2f * radius) - margin;

    float buttonW = ButtonWidth * scale;
    float buttonH = ButtonHeight * scale;
    float gap = ButtonGap * scale;
    float panelW = (2f * buttonW) + gap + (WindowPad * scale);
    float panelH = (5f * buttonH) + (4f * gap) + (WindowPad * scale);

    float x = MathF.Max(0f, ballLeft - (BallGap * scale) - panelW);
    float y = Math.Clamp(centerY - (panelH * 0.5f), 0f, MathF.Max(0f, height - panelH));

    ImGui.SetNextWindowPos(new float2(x, y), ImGuiCond.Always);
    ImGui.SetNextWindowBgAlpha(0.78f);

    var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize;

    if (!ImGui.Begin("##SasModes"u8, flags))
    {
        ImGui.End();
        return;
    }

    var size = new float2(buttonW, buttonH);

    SasButton(vessel, SasMode.Hold, "Stability", size);
    ImGui.SameLine(0f, gap);
    SasButton(vessel, SasMode.TrackDirection, "Node", size);

    SasButton(vessel, SasMode.Prograde, "Prograde", size);
    ImGui.SameLine(0f, gap);
    SasButton(vessel, SasMode.Retrograde, "Retrograde", size);

    SasButton(vessel, SasMode.Normal, "Normal +", size);
    ImGui.SameLine(0f, gap);
    SasButton(vessel, SasMode.AntiNormal, "Normal -", size);

    SasButton(vessel, SasMode.RadialOut, "Radial Out", size);
    ImGui.SameLine(0f, gap);
    SasButton(vessel, SasMode.RadialIn, "Radial In", size);

    // 朝向目标 / 目标反向：没设目标时按钮禁用（不能对准一个不存在的目标）。
    SasButton(vessel, SasMode.Target, "Target", size, hasTarget);
    ImGui.SameLine(0f, gap);
    SasButton(vessel, SasMode.AntiTarget, "Anti-Target", size, hasTarget);

    ImGui.End();
}

/// <summary>单个 SAS 模式按钮：点击直接设置模式；当前模式用高亮 + 前缀标记。</summary>
static void SasButton(Vessel vessel, SasMode mode, string label, float2 size, bool enabled = true)
{
    bool active = vessel.Sas == mode;

    if (active)
        ImGui.PushStyleColor(ImGuiCol.Button, new ImColor8(36, 110, 190, 255));

    string text = active ? $"> {label}" : $"  {label}";

    if (UiButton(text, size) && enabled)
    {
        // 点"节点"时立即取当前节点方向，避免点下去那一帧目标还是旧值/零。
        if (mode == SasMode.TrackDirection && vessel.Node is { IsEmpty: false })
            vessel.SasTargetDirection = vessel.PendingBurnDirection();

        vessel.Sas = mode;
    }

    if (active)
        ImGui.PopStyleColor(1);
}

// ─────────────────────────────────────────────────────────
// 轨道事件标记（Ap / Pe / AN / DN）+ SOI 进/出界点 + patched conic 轨迹绘制
// ─────────────────────────────────────────────────────────

static float3 OrbitMarkerColor(OrbitMarkerKind kind) => kind switch
{
    OrbitMarkerKind.Periapsis => new float3(0.48f, 0.90f, 1.00f),
    OrbitMarkerKind.Apoapsis => new float3(0.72f, 0.82f, 1.00f),
    OrbitMarkerKind.AscendingNode => new float3(0.55f, 1.00f, 0.62f),
    OrbitMarkerKind.DescendingNode => new float3(1.00f, 0.58f, 0.70f),
    OrbitMarkerKind.SoiEntry => new float3(0.98f, 0.92f, 0.46f),
    OrbitMarkerKind.SoiExit => new float3(1.00f, 0.64f, 0.34f),
    _ => new float3(1.0f),
};

static string OrbitMarkerShortLabel(OrbitMarkerKind kind) => kind switch
{
    OrbitMarkerKind.Periapsis => "Pe",
    OrbitMarkerKind.Apoapsis => "Ap",
    OrbitMarkerKind.AscendingNode => "AN",
    OrbitMarkerKind.DescendingNode => "DN",
    OrbitMarkerKind.SoiEntry => "Enter SOI",
    OrbitMarkerKind.SoiExit => "Exit SOI",
    _ => "?",
};

static string OrbitMarkerLongLabel(OrbitMarkerKind kind, string? subject)
{
    string body = string.IsNullOrEmpty(subject) ? string.Empty : " " + subject;
    return kind switch
    {
        OrbitMarkerKind.Periapsis => "Periapsis",
        OrbitMarkerKind.Apoapsis => "Apoapsis",
        OrbitMarkerKind.AscendingNode => "Ascending node",
        OrbitMarkerKind.DescendingNode => "Descending node",
        OrbitMarkerKind.SoiEntry => $"Enter{body} SOI",
        OrbitMarkerKind.SoiExit => $"Exit{body} SOI",
        _ => "Orbit event",
    };
}

static string OrbitBodyDisplayName(CelestialBody body) =>
    string.IsNullOrEmpty(body.Id)
        ? "body"
        : char.ToUpperInvariant(body.Id[0]) + body.Id[1..];

static ImColor8 DisplayColor(float3 color, byte alpha = 255) => new(
    (byte)Math.Clamp((int)MathF.Round(color.X * 255f), 0, 255),
    (byte)Math.Clamp((int)MathF.Round(color.Y * 255f), 0, 255),
    (byte)Math.Clamp((int)MathF.Round(color.Z * 255f), 0, 255),
    alpha);

/// <summary>
/// 画一条 patched conic 轨迹并在各段上登记 Ap/Pe/AN/DN 事件。
/// 每段用“上一段末点 == 本段首点”的锚定方式摆放（不按真实世界时间累加天体位移），
/// 这样不同长度的段在 SOI 边界上视觉连续；事件位置与数值仍取自各段自己的开普勒轨道。
/// </summary>
static bool IsSameOrDescendant(CelestialBody body, CelestialBody ancestor)
{
    for (CelestialBody? current = body; current is not null; current = current.Parent)
        if (ReferenceEquals(current, ancestor))
            return true;

    return false;
}

/// <summary>body 相对其祖先 anchor 在 time 时刻的位置（按层级逐级相加）。</summary>
static Double3 RelativePositionUnderAnchor(CelestialBody anchor, CelestialBody body, double time)
{
    Double3 sum = Double3.Zero;
    for (CelestialBody? current = body; current is not null && !ReferenceEquals(current, anchor); current = current.Parent)
        sum += current.RelativePositionAt(time);

    return sum;
}

static void EmitPatchedTrajectory(
    PatchedConicTrajectory trajectory,
    Double3 initialOrigin,
    double simTime,
    float3 color,
    int keyPrefix,
    OrbitMarkerSet markers,
    bool showMarkers,
    bool showNodes,
    LineOverlay lines,
    in ViewerCamera camera,
    float aspect,
    double near,
    double far,
    int width,
    int height,
    float uiScale)
{
    IReadOnlyList<TrajectorySegment> segments = trajectory.Segments;
    if (segments.Count == 0) return;

    // 显示位置（KSP 风格）：每一段都叠在**它所属中心天体的当前显示位置**上：
    //   · 中心是锚点本身 → 偏移 0（Tulth 椭圆焦点严格在 Tulth 上）；
    //   · 中心是锚点后代 → 用 simTime 时刻的相对位移（Tunar 的飞掠双曲线就贴在当前 Tunar 所在位置，
    //     而不是遭遇时刻的未来位置——玩家在图上能直接看出这条弧绕的是哪颗星）；
    //   · 向上越过祖先 SOI（如 Tulth→Tolar）才把锚点切到该祖先的当前位置。
    CelestialBody anchorBody = segments[0].Center;
    Double3 anchorOrigin = initialOrigin;
    // 本地函数不能捕获 in 参数（camera），拷一份按值用。
    ViewerCamera cameraLocal = camera;

    void AddBoundaryMarker(
        OrbitMarkerKind kind, Double3 localPoint, Double3 centerOffset, double time,
        double radius, double centerRadius, string? subject, int segmentIndex, int slot)
    {
        Double3 world = anchorOrigin + centerOffset + localPoint;
        if (!LineOverlay.Project(world, cameraLocal, aspect, out float2 ndc)) return;

        float px = ((ndc.X * 0.5f) + 0.5f) * width;
        float py = ((ndc.Y * 0.5f) + 0.5f) * height;
        if (px < -16f || px > width + 16f || py < -16f || py > height + 16f) return;

        float3 markerColor = OrbitMarkerColor(kind);
        lines.Marker(ndc, 4.5f * uiScale, width, height, markerColor, withCross: false,
            depth: LineOverlay.DepthAt(world, cameraLocal, near, far));

        markers.Add(new OrbitMarkerInfo
        {
            Key = (keyPrefix << 12) | (segmentIndex << 4) | slot,
            Kind = kind,
            Screen = new float2(px, py),
            Time = time,
            Radius = radius,
            CenterRadius = centerRadius,
            Inclination = 0.0,
            World = world,
            Subject = subject,
            Color = markerColor,
        });
    }

    for (int s = 0; s < segments.Count; s++)
    {
        TrajectorySegment segment = segments[s];

        if (!IsSameOrDescendant(segment.Center, anchorBody))
        {
            anchorBody = segment.Center;
            anchorOrigin = segment.Center.AbsolutePositionAt(simTime);
        }

        bool centerIsAnchor = ReferenceEquals(segment.Center, anchorBody);
        Double3 centerOffset = centerIsAnchor
            ? Double3.Zero
            : RelativePositionUnderAnchor(anchorBody, segment.Center, simTime);

        Double3 previousWorld = default;
        for (int i = 0; i < segment.Points.Length; i++)
        {
            Double3 world = anchorOrigin + centerOffset + segment.Points[i];

            if (i > 0)
                lines.Segment(previousWorld, world, camera, aspect, near, far, color);

            previousWorld = world;
        }

        if (!showMarkers) continue;

        // ── SOI 进/出界点（KSP 的 Enter SOI / Exit SOI）──
        // 只有本段中心有有限 SOI、且折线确实被截在 SOI 半径上时才存在边界点。
        double soi = segment.Center.SphereOfInfluence;
        bool hasSoi = double.IsFinite(soi) && double.IsFinite(segment.ClipRadius) &&
                      Math.Abs(segment.ClipRadius - soi) <= (soi * 1e-6) + 1e-3;

        if (hasSoi && segment.Points.Length > 0)
        {
            double firstRadius = segment.Points[0].Length;
            bool startsOnSoi = Math.Abs(firstRadius - soi) <= (soi * 1e-4) + 1e-3;
            bool prevEnteredChild = s > 0 && segments[s - 1].EntersChild &&
                                    ReferenceEquals(segments[s - 1].NextBody, segment.Center);

            // 段起点就是进入本中心 SOI 的点：上一段切进来的新段（入界点），
            // 或首段本身是绕本天体的双曲线（Points[0] 是真实的入界点，时间在过去）。
            // 首段若只是越界椭圆（从内部出发的逃逸弧），它的"入界点"是外推出来的、并非真实进入，不标。
            bool initialHyperbolicEntry = s == 0 && segment.Orbit.Elements.IsHyperbolic &&
                                          !segment.IsClosed && startsOnSoi;
            if (prevEnteredChild || initialHyperbolicEntry)
            {
                AddBoundaryMarker(
                    OrbitMarkerKind.SoiEntry, segment.Points[0], centerOffset,
                    prevEnteredChild ? segment.StartTime : double.NaN,
                    soi, segment.Center.Radius, OrbitBodyDisplayName(segment.Center), s, 4);
            }

            // 段末点是离开本天体 SOI 的点（离开子天体回父天体 / 逃离本天体 / 越界）。
            if (segment.EndsAtSoiExit)
            {
                double lastRadius = segment.Points[^1].Length;
                if (Math.Abs(lastRadius - soi) <= (soi * 1e-4) + 1e-3)
                {
                    AddBoundaryMarker(
                        OrbitMarkerKind.SoiExit, segment.Points[^1], centerOffset,
                        segment.EndTime, soi, segment.Center.Radius,
                        OrbitBodyDisplayName(segment.Center), s, 5);
                }
            }

            // 预测被段数上限截断在入界点：没有下一段承接入口，就在本段末点补一个进入子天体 SOI 的标记。
            if (segment.EntersChild && segment.NextBody is { } nextBody && s + 1 >= segments.Count &&
                double.IsFinite(nextBody.SphereOfInfluence))
            {
                AddBoundaryMarker(
                    OrbitMarkerKind.SoiEntry, segment.Points[^1], centerOffset,
                    segment.EndTime, nextBody.SphereOfInfluence, nextBody.Radius,
                    OrbitBodyDisplayName(nextBody), s, 4);
            }
        }

        for (int k = 0; k < 4; k++)
        {
            OrbitEventKind kind = (OrbitEventKind)k;
            // 设置页的开关只管升/降交点（AN/DN）；Ap/Pe 不受影响。
            if (!showNodes && kind is OrbitEventKind.AscendingNode or OrbitEventKind.DescendingNode) continue;
            if (kind == OrbitEventKind.Apoapsis && !segment.Orbit.Elements.IsElliptic) continue;
            if (!OrbitEvents.TryGet(segment.Orbit, kind, segment.StartTime, out OrbitEvent ev)) continue;
            if (!(ev.Radius > 0.0) || !double.IsFinite(ev.Radius)) continue;
            if (ev.Radius > segment.ClipRadius * (1.0 + 1e-6)) continue;

            // 非首段只显示落在本段有效时间窗内的事件（双曲线只有一次，可能已经过去）。
            if (!segment.IsInitial)
            {
                if (ev.Time < segment.StartTime - 1e-3 || ev.Time > segment.EndTime + 1e-3) continue;
            }

            Double3 world = anchorOrigin + centerOffset + ev.Position;
            if (!LineOverlay.Project(world, camera, aspect, out float2 ndc)) continue;

            float px = ((ndc.X * 0.5f) + 0.5f) * width;
            float py = ((ndc.Y * 0.5f) + 0.5f) * height;
            if (px < -16f || px > width + 16f || py < -16f || py > height + 16f) continue;

            OrbitMarkerKind markerKind = (OrbitMarkerKind)(int)kind;
            float3 eventColor = OrbitMarkerColor(markerKind);
            lines.Marker(ndc, 4.5f * uiScale, width, height, eventColor, withCross: false,
                depth: LineOverlay.DepthAt(world, camera, near, far));

            markers.Add(new OrbitMarkerInfo
            {
                Key = (keyPrefix << 12) | (s << 4) | k,
                Kind = markerKind,
                Screen = new float2(px, py),
                Time = ev.Time,
                Radius = ev.Radius,
                CenterRadius = segment.Center.Radius,
                Inclination = segment.Orbit.Elements.Inclination,
                World = world,
                Subject = null,
                Color = eventColor,
            });
        }
    }
}

/// <summary>
/// 轨道事件标记的悬停信息与常驻显示：
///   · 悬停：显示名称、高度与到达时间；
///   · 左键点击：常驻/取消常驻（pinned 集合跨帧保留）。
/// </summary>
/// <summary>
/// 相机 → 标记点的射线是否被某个天体球挡住。ImGui 文字没有深度测试，只能这样近似场景遮挡：
/// 只考虑球体（地图视图的星球就是预烘焙贴图球，半径 = body.Radius）。
/// 相机在球内、或点本身在球内时不把该球算作遮挡。
/// </summary>
static bool IsOrbitMarkerOccluded(StarSystem system, Double3 eye, Double3 world, double simTime)
{
    Double3 d = world - eye;
    double a = d.LengthSquared;
    if (a <= 1e-12) return false;

    foreach (CelestialBody body in system.All)
    {
        Double3 center = body.AbsolutePositionAt(simTime);
        double rSq = body.Radius * body.Radius;
        Double3 oc = center - eye;
        double c = oc.LengthSquared - rSq;
        if (c <= 0.0) continue;   // 相机在该球内
        if ((world - center).LengthSquared <= rSq) continue;   // 标记点本身在球内

        double b = Double3.Dot(oc, d);
        double discriminant = (b * b) - (a * c);
        if (discriminant <= 0.0) continue;

        double t0 = (b - Math.Sqrt(discriminant)) / a;
        if (t0 > 1e-4 && t0 < 1.0)
            return true;
    }

    return false;
}

static void DrawOrbitMarkerOverlay(
    OrbitMarkerSet markers,
    StarSystem system,
    Double3 eye,
    double simTime,
    int width,
    int height,
    float scale)
{
    if (markers.Count == 0) return;

    // 标签/悬停框画在**背景** draw list 上：左侧信息栏（ImGui 窗口）与导航球/ HUD（前景 draw list）都排在它上面，
    // 能自然遮住落进 UI 区域的字符。场景里的星球不是 ImGui 层，需要下面的射线遮挡判定单独处理。
    ImDrawListPtr list = ImGui.GetBackgroundDrawList();
    ImFontPtr font = ImGui.GetFont();
    float2 mouse = ImGui.GetIO().MousePos;
    bool mouseFree = !ImGui.GetIO().WantCaptureMouse;
    float radius = 11f * scale;
    float radiusSq = radius * radius;

    for (int i = 0; i < markers.Count; i++)
    {
        OrbitMarkerInfo m = markers.Items[i];
        markers.Occluded[i] = IsOrbitMarkerOccluded(system, eye, m.World, simTime);
    }

    int hoveredIndex = -1;
    float bestDistSq = float.MaxValue;
    if (mouseFree)
    {
        for (int i = 0; i < markers.Count; i++)
        {
            if (markers.Occluded[i]) continue;
            OrbitMarkerInfo m = markers.Items[i];
            float dx = mouse.X - m.Screen.X;
            float dy = mouse.Y - m.Screen.Y;
            float d2 = (dx * dx) + (dy * dy);
            if (d2 <= radiusSq && d2 < bestDistSq)
            {
                bestDistSq = d2;
                hoveredIndex = i;
            }
        }
    }

    if (hoveredIndex >= 0 && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
    {
        Program.UiClickHook?.Invoke();
        int key = markers.Items[hoveredIndex].Key;
        if (!markers.Pinned.Remove(key))
            markers.Pinned.Add(key);
    }

    float labelSize = 14f * scale;
    float infoSize = 14f * scale;

    for (int i = 0; i < markers.Count; i++)
    {
        // 被星球（或其他天体）挡住的标记：短标签、悬停框都不画，也不响应悬停。
        // pinned 集合保留，等标记重新露出时恢复显示。
        if (markers.Occluded[i]) continue;

        OrbitMarkerInfo m = markers.Items[i];
        bool hovered = i == hoveredIndex;
        bool pinned = markers.Pinned.Contains(m.Key);
        ImColor8 color = DisplayColor(m.Color);
        ImColor8 textColor = new(240, 246, 255, 255);
        ImColor8 dimColor = new(160, 196, 236, 255);

        string shortLabel = OrbitMarkerShortLabel(m.Kind);
        // 近圆/近赤道/同位置事件会叠在一起：短标签按种类分到四角，避免叠成一团。
        float2 labelPos = m.Kind switch
        {
            OrbitMarkerKind.Periapsis => new float2(m.Screen.X - (24f * scale), m.Screen.Y - (18f * scale)),
            OrbitMarkerKind.Apoapsis => new float2(m.Screen.X + (7f * scale), m.Screen.Y - (18f * scale)),
            OrbitMarkerKind.AscendingNode => new float2(m.Screen.X - (24f * scale), m.Screen.Y + (5f * scale)),
            OrbitMarkerKind.DescendingNode => new float2(m.Screen.X + (7f * scale), m.Screen.Y + (5f * scale)),
            OrbitMarkerKind.SoiEntry => new float2(m.Screen.X - (68f * scale), m.Screen.Y - (20f * scale)),
            OrbitMarkerKind.SoiExit => new float2(m.Screen.X + (8f * scale), m.Screen.Y + (3f * scale)),
            _ => new float2(m.Screen.X + (7f * scale), m.Screen.Y - (18f * scale)),
        };
        list.AddText(font, labelSize, labelPos, color, shortLabel);

        if (!hovered && !pinned)
            continue;

        string altitude = FormatDistance(m.Radius - m.CenterRadius);
        string longLabel = OrbitMarkerLongLabel(m.Kind, m.Subject);
        string line1 = $"{longLabel}  alt {altitude}";
        double delta = m.Time - simTime;
        string timeLabel = double.IsFinite(delta) && delta > -1.0
            ? $"in {FormatDuration(Math.Max(0.0, delta))}"
            : "already passed";
        // 升/降交点额外给出轨道倾角（相对参考平面），这是选这两个点时最常和高度一起看的值。
        string line2 = m.Kind is OrbitMarkerKind.AscendingNode or OrbitMarkerKind.DescendingNode
            ? $"inc {m.Inclination * (180.0 / Math.PI):F2} deg  |  {timeLabel}"
            : timeLabel;

        float2 line1Size = font.CalcTextSizeA(infoSize, float.MaxValue, 0f, line1);
        float2 line2Size = font.CalcTextSizeA(infoSize, float.MaxValue, 0f, line2);
        float pad = 8f * scale;
        float boxW = MathF.Max(line1Size.X, line2Size.X) + (pad * 2f);
        float boxH = line1Size.Y + line2Size.Y + (pad * 2f) + (2f * scale);

        float2 boxMin = new(m.Screen.X + (12f * scale), m.Screen.Y + (10f * scale));
        boxMin.X = Math.Clamp(boxMin.X, 4f, MathF.Max(4f, width - boxW - 4f));
        boxMin.Y = Math.Clamp(boxMin.Y, 4f, MathF.Max(4f, height - boxH - 4f));
        float2 boxMax = new(boxMin.X + boxW, boxMin.Y + boxH);

        ImColor8 boxFill = pinned
            ? new ImColor8(12, 22, 40, 230)
            : new ImColor8(8, 14, 26, 205);
        list.AddRectFilled(boxMin, boxMax, boxFill, 4f * scale);
        list.AddRect(boxMin, boxMax, pinned ? color : new ImColor8(100, 140, 190, 200), 4f * scale);

        list.AddText(font, infoSize, new float2(boxMin.X + pad, boxMin.Y + pad - (2f * scale)),
            textColor, line1);
        list.AddText(font, infoSize, new float2(boxMin.X + pad, boxMin.Y + pad + line1Size.Y),
            dimColor, line2);
    }
}

/// <summary>
/// ESC 暂停菜单与设置页。返回 true 表示玩家点击了 QUIT。
/// 全程只用 ImGui 默认字体（ASCII），中文标签会渲染成方块，所以界面文字用英文。
/// </summary>
/// <summary>在屏幕标记里找离鼠标最近的一个（被天体遮挡的不可点）。返回下标，-1 = 没点中。</summary>
static int FindVesselMarker(IReadOnlyList<VesselMapMarker> markers, float2 mouse, float scale)
{
    float hitRadius = 14f * scale;
    float hitRadiusSq = hitRadius * hitRadius;
    int best = -1;
    float bestDistSq = float.MaxValue;
    for (int i = 0; i < markers.Count; i++)
    {
        VesselMapMarker m = markers[i];
        if (m.Occluded) continue;
        float dx = mouse.X - m.Screen.X;
        float dy = mouse.Y - m.Screen.Y;
        float d2 = (dx * dx) + (dy * dy);
        if (d2 <= hitRadiusSq && d2 < bestDistSq)
        {
            bestDistSq = d2;
            best = i;
        }
    }

    return best;
}

/// <summary>
/// 地图视图的航天器标记交互：画名字、命中检测，左键或右键点击标记都在鼠标旁弹菜单，
/// 菜单里 Control 切换受控船、Set Target / Clear Target 设定或清除目标（目标用于 TARGET 相对坐标系）。
/// </summary>
static FleetMember? DrawVesselMapOverlay(
    IReadOnlyList<VesselMapMarker> markers,
    FleetMember activeMember,
    int width,
    int height,
    float scale,
    ref FleetMember? menuMember,
    ref float2 menuPos,
    ref FleetMember? targetMember,
    ref CelestialBody? targetBody,
    ref bool clickedMarker)
{
    clickedMarker = false;
    FleetMember? controlRequested = null;
    if (markers.Count == 0)
    {
        menuMember = null;
        return null;
    }

    ImDrawListPtr list = ImGui.GetBackgroundDrawList();
    ImFontPtr font = ImGui.GetFont();
    float2 mouse = ImGui.GetIO().MousePos;
    bool mouseFree = !ImGui.GetIO().WantCaptureMouse;
    bool leftClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left);
    bool rightClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Right);
    int hoveredIndex = mouseFree ? FindVesselMarker(markers, mouse, scale) : -1;

    if (leftClicked && mouseFree)
    {
        if (hoveredIndex >= 0)
        {
            menuMember = markers[hoveredIndex].Member;
            menuPos = mouse;
            clickedMarker = true;
        }
        else if (menuMember is not null)
        {
            menuMember = null;
        }
    }

    if (rightClicked && mouseFree)
    {
        if (hoveredIndex >= 0)
        {
            menuMember = markers[hoveredIndex].Member;
            menuPos = mouse;
            clickedMarker = true;
        }
        else if (menuMember is not null)
        {
            menuMember = null;
        }
    }

    for (int i = 0; i < markers.Count; i++)
    {
        VesselMapMarker m = markers[i];
        if (m.Occluded) continue;

        bool active = ReferenceEquals(m.Member, activeMember);
        bool isTarget = ReferenceEquals(m.Member, targetMember);
        bool hovered = i == hoveredIndex;
        ImColor8 color = hovered
            ? new ImColor8(255, 240, 170, 255)
            : isTarget
                ? new ImColor8(255, 180, 80, 245)
                : active
                    ? new ImColor8(255, 255, 255, 240)
                    : new ImColor8(160, 205, 255, 225);

        float2 pos = new(
            Math.Clamp(m.Screen.X + (10f * scale), 4f, MathF.Max(4f, width - (120f * scale))),
            Math.Clamp(m.Screen.Y - (18f * scale), 4f, MathF.Max(4f, height - (20f * scale))));
        string label = isTarget ? $"[T] {m.Member.Vessel.DisplayName}" : m.Member.Vessel.DisplayName;
        list.AddText(font, 13f * scale, pos, color, label);
    }

    if (menuMember is not null)
    {
        Vessel vessel = menuMember.Vessel;
        float2 popupPos = new(
            Math.Clamp(menuPos.X + (14f * scale), 4f, MathF.Max(4f, width - (230f * scale))),
            Math.Clamp(menuPos.Y + (14f * scale), 4f, MathF.Max(4f, height - (190f * scale))));

        ImGui.SetNextWindowPos(popupPos, ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0.94f);
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize;

        if (ImGui.Begin("##vessel_menu"u8, flags))
        {
            ImGui.Text(vessel.DisplayName);
            ImGui.Text($"body {vessel.Body.DisplayName}");
            string state = vessel.IsOnSurface ? "landed" : vessel.IsInWater ? "floating" : vessel.IsBurning ? "burning" : "in orbit";
            ImGui.Text(state);
            ImGui.Separator();

            if (ReferenceEquals(menuMember, activeMember))
            {
                ImGui.Text("Active vessel"u8);
            }
            else
            {
                if (UiButton("Control"u8))
                    controlRequested = menuMember;
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Take control of this vessel"u8);
            }

            bool isTarget = ReferenceEquals(menuMember, targetMember);
            if (UiButton(isTarget ? "Clear Target"u8 : "Set Target"u8))
            {
                if (isTarget)
                {
                    targetMember = null;
                }
                else
                {
                    targetMember = menuMember;
                    targetBody = null;
                }

                menuMember = null;
            }

            if (UiButton("Close"u8))
                menuMember = null;
        }

        ImGui.End();
    }

    return controlRequested;
}

/// <summary>部件菜单里的资源进度条：暗色槽 + 按比例填充 + 条上居中数值（LH2 214.3 / 214.3 kg）。</summary>
static void DrawResourceBar(PartResourceState resource, float width, float height, float scale)
{
    ImDrawListPtr list = ImGui.GetWindowDrawList();
    ImFontPtr font = ImGui.GetFont();
    float2 min = ImGui.GetCursorScreenPos();
    float2 max = new(min.X + width, min.Y + height);
    float fraction = resource.Capacity > 0.0
        ? (float)Math.Clamp(resource.Amount / resource.Capacity, 0.0, 1.0)
        : 0f;

    list.AddRectFilled(min, max, new ImColor8(20, 28, 42, 235), 3f * scale);
    if (fraction > 0f)
    {
        ImColor8 fill = resource.Type switch
        {
            ResourceType.LiquidHydrogen => new ImColor8(80, 170, 240, 255),
            ResourceType.LiquidOxygen => new ImColor8(70, 110, 225, 255),
            ResourceType.ElectricCharge => new ImColor8(235, 196, 70, 255),
            _ => new ImColor8(120, 200, 160, 255),
        };
        list.AddRectFilled(min, new float2(min.X + (width * fraction), max.Y), fill, 3f * scale);
    }

    list.AddRect(min, max, new ImColor8(96, 124, 160, 230), 3f * scale);

    ResourceDefinition definition = ResourceCatalog.Get(resource.Type);
    string unit = ResourceCatalog.IsPropellant(resource.Type) ? " kg" : "";
    string text = $"{definition.Symbol}   {Num(resource.Amount, "F1")} / {Num(resource.Capacity, "F1")}{unit}";
    float fontSize = 11.5f * scale;
    float2 extent = font.CalcTextSizeA(fontSize, float.MaxValue, 0f, text);
    list.AddText(
        font,
        fontSize,
        new float2(min.X + ((width - extent.X) * 0.5f), min.Y + ((height - extent.Y) * 0.5f)),
        new ImColor8(246, 250, 255, 255),
        text);

    ImGui.Dummy(new float2(width, height + (3f * scale)));
}

/// <summary>
/// 鼠标射线在船体局部坐标里拾取单个部件（与渲染用同一套姿态轴构造：y = shipAxis，
/// z = 去除了 y 分量的 rollAxis，x = y × z）。返回命中的部件下标，没命中 -1。
/// </summary>
static int PickPartAtScreen(
    VesselAssembly assembly,
    in ViewerCamera camera,
    float aspect,
    float2 mouse,
    int width,
    int height,
    Double3 baseWorld,
    Double3 shipAxis,
    Double3 shipRollAxis,
    out double distance)
{
    distance = double.PositiveInfinity;
    if (width <= 0 || height <= 0) return -1;

    double nx = ((mouse.X / width) * 2.0) - 1.0;
    double ny = ((mouse.Y / height) * 2.0) - 1.0;
    Double3 dir = (camera.Forward
        + camera.Right * (nx * aspect / camera.Focal)
        + camera.Up * (-ny / camera.Focal)).Normalized;

    Double3 y = shipAxis;
    y = y.LengthSquared > 1e-12 ? y.Normalized : Double3.UnitY;
    Double3 z = rollAxisMinus(shipRollAxis, y);
    Double3 x = Double3.Cross(y, z);

    Double3 relative = camera.Eye - baseWorld;
    var originLocal = new Double3(
        Double3.Dot(relative, x),
        Double3.Dot(relative, y),
        Double3.Dot(relative, z));
    var directionLocal = new Double3(
        Double3.Dot(dir, x),
        Double3.Dot(dir, y),
        Double3.Dot(dir, z));

    return PartPicker.Pick(assembly, originLocal, directionLocal, out distance);

    static Double3 rollAxisMinus(Double3 roll, Double3 up)
    {
        Double3 projected = roll - (up * Double3.Dot(roll, up));
        if (projected.LengthSquared > 1e-12)
            return projected.Normalized;
        Double3 reference = Math.Abs(up.Y) > 0.9 ? Double3.UnitX : Double3.UnitY;
        Double3 fallback = reference - (up * Double3.Dot(reference, up));
        return fallback.Normalized;
    }
}

/// <summary>
/// 飞行视图的部件右键信息面板：可拖动（ImGui 记住窗口位置，刚打开时 placeAtMenuPos 把窗口放到鼠标旁）、
/// 可固定（pinned 时点外面不关闭）；基础几何与模块细节用可折叠标题，默认收起，资源进度条与关键状态常驻。
/// 返回 true 表示玩家点了 Close（调用方关闭面板）。
/// </summary>
static bool DrawPartMenu(VesselAssembly assembly, Vessel vessel, int partIndex, ref float2 menuPos, ref bool pinned,
    bool placeAtMenuPos, int width, int height, float scale)
{
    PartInspection info = PartInspector.Inspect(assembly, partIndex, vessel);
    if (placeAtMenuPos)
    {
        float2 popupPos = new(
            Math.Clamp(menuPos.X + (14f * scale), 4f, MathF.Max(4f, width - (360f * scale))),
            Math.Clamp(menuPos.Y + (14f * scale), 4f, MathF.Max(4f, height - (440f * scale))));
        ImGui.SetNextWindowPos(popupPos, ImGuiCond.Always);
    }

    ImGui.SetNextWindowBgAlpha(0.95f);
    // 不加 NoMove：窗口本体可拖动（标题栏隐藏后 ImGui 允许拖空白区）。
    var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize |
                ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize;

    bool close = false;
    if (ImGui.Begin("##part_menu"u8, flags))
    {
        menuPos = ImGui.GetWindowPos();

        // 拖动条：整行标题作为拖动手柄（NoMove 时靠它手动搬窗口），拖完位置留在 menuPos。
        float2 dragOrigin = ImGui.GetCursorScreenPos();
        float2 available = ImGui.GetContentRegionAvail();
        float2 dragSize = new(MathF.Max(available.X, 200f * scale), 24f * scale);
        ImGui.InvisibleButton("##part_drag"u8, dragSize);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Drag to move"u8);
        if (ImGui.IsItemActive())
        {
            float2 delta = ImGui.GetIO().MouseDelta;
            if (Math.Abs(delta.X) > 0f || Math.Abs(delta.Y) > 0f)
            {
                menuPos += delta;
                ImGui.SetWindowPos(menuPos, ImGuiCond.Always);
            }
        }

        ImFontPtr titleFontRef = ImGui.GetFont();
        string titleText = pinned ? $"{info.DisplayName}   (pinned)" : info.DisplayName;
        float titleFontSize = 15f * scale;
        float2 titleExtent = titleFontRef.CalcTextSizeA(titleFontSize, float.MaxValue, 0f, titleText);
        ImGui.GetWindowDrawList().AddText(
            titleFontRef,
            titleFontSize,
            new float2(dragOrigin.X + (4f * scale), dragOrigin.Y + ((dragSize.Y - titleExtent.Y) * 0.5f)),
            new ImColor8(244, 248, 255, 255),
            titleText);

        ImGui.Text($"part {partIndex + 1}/{assembly.Parts.Count}  {info.ShapeName}  [{info.PartId}]");
        ImGui.Separator();

        ImGui.Text($"Dry mass   {Num(info.DryMass, "F0")} kg");
        if (Math.Abs(info.TopDiameter - info.Diameter) < 1e-6)
            ImGui.Text($"Diameter   {Num(info.Diameter, "F2")} m");
        else
            ImGui.Text($"Diameter   {Num(info.Diameter, "F2")} / {Num(info.TopDiameter, "F2")} m");
        ImGui.Text($"Length     {Num(info.Length, "F2")} m");

        // 不太重要的位置/层级/装配细节默认收起。
        if (ImGui.CollapsingHeader("Details"u8))
        {
            if (info.InnerDiameter > 0.0)
                ImGui.Text($"Inner dia  {Num(info.InnerDiameter, "F2")} m");
            ImGui.Text($"Center Y   {Num(info.CenterHeight, "F2")} m");
            if (Math.Abs(info.OffsetX) > 1e-9 || Math.Abs(info.OffsetZ) > 1e-9)
                ImGui.Text($"Offset X/Z {Num(info.OffsetX, "F2")} / {Num(info.OffsetZ, "F2")} m");
            ImGui.Text($"Parent     {(info.ParentIndex >= 0 ? $"#{info.ParentIndex + 1}" : "root")}");
            ImGui.Text($"Stage      {(info.Stage >= 0 ? info.Stage.ToString(CultureInfo.InvariantCulture) : "-")}");
        }

        if (info.Modules.Count == 0)
        {
            ImGui.Separator();
            ImGui.Text("(no modules)");
        }

        for (int moduleIndex = 0; moduleIndex < info.Modules.Count; moduleIndex++)
        {
            PartModuleDescription module = info.Modules[moduleIndex];
            ImGui.Separator();
            ImGui.Text($"[{module.Title}]");

            // 关键运行态直接显示（发动机是否激活/供油、分离环是否已触发）。
            bool hasDetails = false;
            foreach (PartModuleField field in module.Fields)
            {
                if (IsPartStatusField(field.Label))
                    ImGui.Text($"{field.Label}: {field.Value}");
                else
                    hasDetails = true;
            }

            // 贮箱（液氢/液氧）与电池/控制舱（电能）：按资源画进度条（条上写当前值 / 容量）。
            if (info.Resources.Count > 0)
            {
                bool propellantModule = module.Title == PartInspector.TankTitle;
                bool batteryModule = module.Title == PartInspector.BatteryTitle;
                if (propellantModule || batteryModule)
                {
                    foreach (PartResourceState resource in info.Resources)
                    {
                        bool isPropellant = ResourceCatalog.IsPropellant(resource.Type);
                        if (propellantModule != isPropellant) continue;
                        DrawResourceBar(resource, 300f * scale, 15f * scale, scale);
                    }
                }
            }

            if (!hasDetails)
                continue;

            // 参数细节默认收起，点标题展开（按模块类型记展开状态，切部件时同类型模块保持一致）。
            ImGui.PushID(module.Title.GetHashCode(StringComparison.Ordinal));
            if (ImGui.CollapsingHeader("parameters"u8))
            {
                foreach (PartModuleField field in module.Fields)
                {
                    if (IsPartStatusField(field.Label)) continue;
                    ImGui.Text($"{field.Label}: {field.Value}");
                }
            }

            ImGui.PopID();
        }

        ImGui.Separator();
        if (UiButton(pinned ? "Unpin"u8 : "Pin"u8))
            pinned = !pinned;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Keep this panel open when clicking outside"u8);
        ImGui.SameLine();
        if (UiButton("Close"u8))
            close = true;
    }

    ImGui.End();
    return close;
}

/// <summary>部件菜单里常驻显示的关键运行态字段（其余参数折叠在 parameters 下）。</summary>
static bool IsPartStatusField(string label) =>
    label is "Active" or "Fueled (this stage)" or "Fired";

/// <summary>把屏幕像素位置反投影成相机射线，返回射线击中的最近天体（屏幕空间球面命中）。</summary>
static CelestialBody? PickBodyAtScreen(
    StarSystem system,
    in ViewerCamera camera,
    float aspect,
    float2 mouse,
    int width,
    int height,
    double simTime)
{
    if (width <= 0 || height <= 0) return null;

    double nx = ((mouse.X / width) * 2.0) - 1.0;
    double ny = ((mouse.Y / height) * 2.0) - 1.0;
    Double3 dir = (camera.Forward
        + camera.Right * (nx * aspect / camera.Focal)
        + camera.Up * (-ny / camera.Focal)).Normalized;

    CelestialBody? best = null;
    double bestDistance = double.PositiveInfinity;
    foreach (CelestialBody body in system.All)
    {
        Double3 oc = body.AbsolutePositionAt(simTime) - camera.Eye;
        double projection = Double3.Dot(oc, dir);
        double discriminant = (projection * projection) - (oc.LengthSquared - (body.Radius * body.Radius));
        if (discriminant < 0.0) continue;

        double t = projection - Math.Sqrt(discriminant);
        if (t <= 0.0) t = projection + Math.Sqrt(discriminant);
        if (t <= 0.0) continue;

        if (t < bestDistance)
        {
            bestDistance = t;
            best = body;
        }
    }

    return best;
}

/// <summary>
/// 地图视图的天体右键菜单：右键点中星球弹出 Set Target / Focus 菜单；目标天体高亮显示 [T] 标签。
/// </summary>
static void DrawBodyMapOverlay(
    StarSystem system,
    in ViewerCamera camera,
    float aspect,
    double simTime,
    int width,
    int height,
    float scale,
    bool allowOpen,
    ref CelestialBody? menuBody,
    ref float2 menuPos,
    ref FleetMember? targetMember,
    ref CelestialBody? targetBody,
    ref CelestialBody focus,
    ref double distance,
    ref bool clickedMenu)
{
    clickedMenu = false;
    float2 mouse = ImGui.GetIO().MousePos;
    bool mouseFree = !ImGui.GetIO().WantCaptureMouse;
    bool rightClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Right);
    bool leftClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left);

    CelestialBody? hovered = mouseFree
        ? PickBodyAtScreen(system, camera, aspect, mouse, width, height, simTime)
        : null;

    if (allowOpen && mouseFree && rightClicked)
    {
        if (hovered is not null)
        {
            menuBody = hovered;
            menuPos = mouse;
            clickedMenu = true;
        }
        else if (menuBody is not null)
        {
            menuBody = null;
        }
    }
    else if (leftClicked && menuBody is not null && mouseFree)
    {
        menuBody = null;
    }

    // 目标天体的地图标签（右击菜单设为目标后一直显示）。
    if (targetBody is not null)
    {
        if (LineOverlay.Project(targetBody.AbsolutePositionAt(simTime), camera, aspect, out float2 ndc))
        {
            float sx = ((ndc.X * 0.5f) + 0.5f) * width;
            float sy = ((ndc.Y * 0.5f) + 0.5f) * height;
            float2 labelPos = new(
                Math.Clamp(sx + (12f * scale), 4f, MathF.Max(4f, width - (200f * scale))),
                Math.Clamp(sy - (22f * scale), 4f, MathF.Max(4f, height - (22f * scale))));
            ImGui.GetBackgroundDrawList().AddText(
                ImGui.GetFont(), 13f * scale, labelPos,
                new ImColor8(255, 180, 80, 245), $"[T] {targetBody.DisplayName}");
        }
    }

    if (menuBody is not null)
    {
        CelestialBody body = menuBody;
        float2 popupPos = new(
            Math.Clamp(menuPos.X + (14f * scale), 4f, MathF.Max(4f, width - (240f * scale))),
            Math.Clamp(menuPos.Y + (14f * scale), 4f, MathF.Max(4f, height - (170f * scale))));

        ImGui.SetNextWindowPos(popupPos, ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0.94f);
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize;

        if (ImGui.Begin("##body_menu"u8, flags))
        {
            ImGui.Text(body.DisplayName);
            ImGui.Text($"radius {body.Radius / 1000.0:N0} km");
            ImGui.Separator();

            bool isTarget = ReferenceEquals(body, targetBody);
            if (UiButton(isTarget ? "Clear Target"u8 : "Set Target"u8))
            {
                if (isTarget)
                {
                    targetBody = null;
                }
                else
                {
                    targetBody = body;
                    targetMember = null;
                }

                menuBody = null;
            }

            if (UiButton("Focus"u8))
            {
                focus = body;
                distance = SuggestedViewDistance(body, system);
                menuBody = null;
            }

            if (UiButton("Close"u8))
                menuBody = null;
        }

        ImGui.End();
    }
}

/// <summary>ImGui 按钮 + 点按音效（ui.click）：飞行视图/地图面板里的所有真实按钮都走这个入口。</summary>
static bool UiButton(ImString label, float2? size = null)
{
    bool clicked = size is { } s ? ImGui.Button(label, s) : ImGui.Button(label);
    if (clicked)
        Program.UiClickHook?.Invoke();
    return clicked;
}

/// <summary>静止菜单按钮：默认字体在 46px 按钮里太小，标签用前景 draw list 按目标字号居中重绘。</summary>
static bool PauseMenuButton(string label, string id, float2 size, float fontSize)
{
    float2 screenPos = ImGui.GetCursorScreenPos();
    bool clicked = ImGui.Button(id, size);
    if (clicked)
        Program.UiClickHook?.Invoke();

    ImFontPtr font = ImGui.GetFont();
    float2 extent = font.CalcTextSizeA(fontSize, float.MaxValue, 0f, label);
    ImGui.GetForegroundDrawList().AddText(
        font,
        fontSize,
        new float2(screenPos.X + ((size.X - extent.X) * 0.5f), screenPos.Y + ((size.Y - extent.Y) * 0.5f)),
        new ImColor8(238, 244, 255, 255),
        label);

    return clicked;
}

static bool DrawPauseMenu(
    ref bool menuOpen,
    ref bool settingsOpen,
    ref bool paused,
    ref int predictedOrbitCount,
    ref bool showNodeMarkers,
    ref TSP.Render.AntiAliasingMode antiAliasing,
    bool smaaAvailable,
    ref bool enterVab,
    GameAudio audio,
    ref bool settingsAudioPage,
    int width,
    int height,
    float scale)
{
    enterVab = false;
    // 半透明暗幕直接画在背景 draw list 上（不遮住接下来要画的菜单窗口）。
    ImGui.GetBackgroundDrawList().AddRectFilled(
        new float2(0f, 0f),
        new float2(width, height),
        new ImColor8(3, 6, 14, 170));

    float panelW = 380f * scale;
    float panelH = 520f * scale;
    float panelX = (width - panelW) * 0.5f;
    float panelY = (height - panelH) * 0.5f;

    ImGui.SetNextWindowPos(new float2(panelX, panelY), ImGuiCond.Always);
    ImGui.SetNextWindowSize(new float2(panelW, panelH), ImGuiCond.Always);
    ImGui.SetNextWindowBgAlpha(0.94f);

    var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings |
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;

    bool quit = false;
    if (ImGui.Begin("##pause_menu"u8, flags))
    {
        float buttonW = 300f * scale;
        float buttonH = 46f * scale;
        float buttonX = (panelW - buttonW) * 0.5f;
        float buttonFont = 21f * scale;
        float cursorY = 92f * scale;

        if (!settingsOpen)
        {
            ImGui.SetCursorPos(new float2(buttonX, cursorY));
            if (PauseMenuButton("RESUME", "##pause_resume", new float2(buttonW, buttonH), buttonFont))
            {
                menuOpen = false;
                settingsOpen = false;
                paused = false;
            }

            cursorY += buttonH + (14f * scale);
            ImGui.SetCursorPos(new float2(buttonX, cursorY));
            if (PauseMenuButton("ENTER VAB", "##pause_vab", new float2(buttonW, buttonH), buttonFont))
            {
                enterVab = true;
                menuOpen = false;
                settingsOpen = false;
            }

            cursorY += buttonH + (14f * scale);
            ImGui.SetCursorPos(new float2(buttonX, cursorY));
            if (PauseMenuButton("SETTINGS", "##pause_settings", new float2(buttonW, buttonH), buttonFont))
                settingsOpen = true;

            cursorY += buttonH + (14f * scale);
            ImGui.SetCursorPos(new float2(buttonX, cursorY));
            if (PauseMenuButton("QUIT", "##pause_quit", new float2(buttonW, buttonH), buttonFont))
                quit = true;
        }
        else
        {
            if (!settingsAudioPage)
            {
                ImGui.SetCursorPos(new float2(40f * scale, cursorY));
                ImGui.Text("Predicted orbit segments"u8);

            cursorY += 34f * scale;
            float stepButtonW = 44f * scale;
            float stepButtonH = 34f * scale;
            float rowWidth = (stepButtonW * 2f) + (56f * scale);
            float rowX = (panelW - rowWidth) * 0.5f;
            ImGui.SetCursorPos(new float2(rowX, cursorY));
            if (PauseMenuButton("-", "##predict_minus", new float2(stepButtonW, stepButtonH), 20f * scale))
                predictedOrbitCount = Math.Clamp(predictedOrbitCount - 1, 1, 8);

            ImGui.SameLine(0f, 8f * scale);
            ImGui.SetCursorPosY(cursorY + (7f * scale));
            ImGui.Text($"{predictedOrbitCount}");

            ImGui.SameLine(0f, 8f * scale);
            ImGui.SetCursorPosY(cursorY);
            if (PauseMenuButton("+", "##predict_plus", new float2(stepButtonW, stepButtonH), 20f * scale))
                predictedOrbitCount = Math.Clamp(predictedOrbitCount + 1, 1, 8);

            ImGui.SetCursorPos(new float2(40f * scale, cursorY + (48f * scale)));
            ImGui.TextDisabled("1 - 8 patches, default 4"u8);

            // 升交点/降交点（AN/DN）标记开关：只控制这两点，Ap/Pe 始终显示；标记仅地图视图可见。
            ImGui.SetCursorPos(new float2(40f * scale, cursorY + (98f * scale)));
            ImGui.Text("AN / DN markers"u8);

            float toggleW = 132f * scale;
            float toggleH = 36f * scale;
            ImGui.SetCursorPos(new float2((panelW - toggleW) * 0.5f, cursorY + (124f * scale)));
            if (PauseMenuButton(showNodeMarkers ? "ON" : "OFF", "##node_markers_toggle",
                    new float2(toggleW, toggleH), 18f * scale))
                showNodeMarkers = !showNodeMarkers;

            ImGui.SetCursorPos(new float2(40f * scale, cursorY + (170f * scale)));
            ImGui.TextDisabled("ascending / descending nodes only"u8);

            // 后处理抗锯齿：OFF = 合成直写交换链；SMAA = SMAA 1x（合成之后、UI 之前），即时切换。
            // 启动时用 `--aa off` 停在 4× MSAA 场景（高画质）时，场景不是单采样，SMAA 不可用（按钮只读显示 MSAA）。
            ImGui.SetCursorPos(new float2(40f * scale, cursorY + (232f * scale)));
            ImGui.Text("Anti-aliasing"u8);

            ImGui.SetCursorPos(new float2((panelW - toggleW) * 0.5f, cursorY + (258f * scale)));
            string aaLabel = smaaAvailable
                ? antiAliasing == TSP.Render.AntiAliasingMode.Off ? "OFF" : "SMAA"
                : "MSAA";
            if (PauseMenuButton(aaLabel, "##anti_aliasing_toggle", new float2(toggleW, toggleH), 18f * scale)
                && smaaAvailable)
                antiAliasing = antiAliasing == TSP.Render.AntiAliasingMode.Off
                    ? TSP.Render.AntiAliasingMode.Smaa1x
                    : TSP.Render.AntiAliasingMode.Off;

            if (!smaaAvailable)
            {
                ImGui.SetCursorPos(new float2(40f * scale, cursorY + (298f * scale)));
                ImGui.TextDisabled("restart with --aa smaa"u8);
            }

            }
            else
            {
                // AUDIO 页：5 条音量（- 10% +）与静音开关；改动即时生效并写回 saves/settings.cfg。
                void VolumeRow(string label, string id, ref float value, float rowY)
                {
                    ImGui.SetCursorPos(new float2(40f * scale, rowY));
                    ImGui.Text(label);
                    float stepW = 40f * scale;
                    float stepH = 30f * scale;
                    float rowWidth = (stepW * 2f) + (68f * scale);
                    float rowX = (panelW - rowWidth) * 0.5f;
                    ImGui.SetCursorPos(new float2(rowX, rowY + (20f * scale)));
                    if (PauseMenuButton("-", id + "_minus", new float2(stepW, stepH), 18f * scale))
                    {
                        value = Math.Clamp(MathF.Round((value - 0.1f) * 10f) / 10f, 0f, 1f);
                        audio.ApplySettings();
                        audio.SaveSettings();
                    }

                    ImGui.SameLine(0f, 8f * scale);
                    ImGui.SetCursorPosY(rowY + (26f * scale));
                    ImGui.Text($"{MathF.Round(value * 100f):0}%");

                    ImGui.SameLine(0f, 8f * scale);
                    ImGui.SetCursorPosY(rowY + (20f * scale));
                    if (PauseMenuButton("+", id + "_plus", new float2(stepW, stepH), 18f * scale))
                    {
                        value = Math.Clamp(MathF.Round((value + 0.1f) * 10f) / 10f, 0f, 1f);
                        audio.ApplySettings();
                        audio.SaveSettings();
                    }
                }

                float rowY0 = 92f * scale;
                VolumeRow("Master volume", "##vol_master", ref audio.Settings.Master, rowY0);
                VolumeRow("Music", "##vol_music", ref audio.Settings.Music, rowY0 + (62f * scale));
                VolumeRow("Sfx", "##vol_sfx", ref audio.Settings.Sfx, rowY0 + (124f * scale));
                VolumeRow("Ambience", "##vol_ambience", ref audio.Settings.Ambience, rowY0 + (186f * scale));
                VolumeRow("Dialogue", "##vol_voice", ref audio.Settings.Voice, rowY0 + (248f * scale));

                ImGui.SetCursorPos(new float2(40f * scale, rowY0 + (316f * scale)));
                ImGui.Text("Mute"u8);
                ImGui.SetCursorPos(new float2((panelW - (132f * scale)) * 0.5f, rowY0 + (338f * scale)));
                if (PauseMenuButton(audio.Settings.Muted ? "ON" : "OFF", "##audio_mute",
                        new float2(132f * scale, 34f * scale), 18f * scale))
                {
                    audio.Settings.Muted = !audio.Settings.Muted;
                    audio.ApplySettings();
                    audio.SaveSettings();
                }
            }

            // 底部导航：BACK（左）+ GAMEPLAY/AUDIO 翻页（右）
            float navW = 150f * scale;
            float navH = 38f * scale;
            float navY = panelH - (52f * scale);
            ImGui.SetCursorPos(new float2(36f * scale, navY));
            if (PauseMenuButton("BACK", "##settings_back", new float2(navW, navH), 18f * scale))
            {
                settingsOpen = false;
                audio.SaveSettings();
            }

            ImGui.SetCursorPos(new float2(panelW - (36f * scale) - navW, navY));
            if (PauseMenuButton(settingsAudioPage ? "GAMEPLAY" : "AUDIO", "##settings_page",
                    new float2(navW, navH), 18f * scale))
                settingsAudioPage = !settingsAudioPage;
        }
    }

    ImGui.End();

    // 标题画在 foreground draw list 上（比窗口里默认 13px 字体大得多）。
    string title = settingsOpen ? "SETTINGS" : "PAUSED";
    float titleSize = 32f * scale;
    ImFontPtr titleFont = ImGui.GetFont();
    float2 titleExtent = titleFont.CalcTextSizeA(titleSize, float.MaxValue, 0f, title);
    ImGui.GetForegroundDrawList().AddText(
        titleFont,
        titleSize,
        new float2((width - titleExtent.X) * 0.5f, panelY + (28f * scale)),
        new ImColor8(235, 242, 255, 255),
        title);

    return quit;
}

/// <summary>打开“镜头跟踪飞船”时的默认视距：同时看得清飞船附近和当前天体的轨道范围。</summary>
static double SuggestedTrackDistance(Vessel vessel)
{
    double bodyRadius = vessel.Body.Radius;
    double r = bodyRadius;
    if (vessel.HasValidOrbit)
    {
        double periapsis = vessel.Orbit.PeriapsisRadius;
        r = Math.Max(r, periapsis);
        if (vessel.Orbit.Elements.IsElliptic)
        {
            double apoapsis = vessel.Orbit.ApoapsisRadius;
            if (double.IsFinite(apoapsis)) r = Math.Max(r, apoapsis);
        }
    }

    double soi = vessel.Body.SphereOfInfluence;
    if (double.IsFinite(soi)) r = Math.Min(r, soi);
    if (!double.IsFinite(r) || r <= 0.0) r = bodyRadius;
    return Math.Clamp(r * 2.5, bodyRadius * 3.0, 3.0e12);
}

/// <summary>把时间倍率格式化成 1x / 100x / 1M 这样的短标签。</summary>
// 发动机开启时的最高挡位：warpRates 中 5x 的下标（v1 表 [1,5,10,...] 时是 1）。
static int EngineWarpCapIndex(double[] warpRates) => Array.IndexOf(warpRates, 5.0);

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
/// VAB 鼠标拾取：把屏幕像素转成一条世界射线（未归一化，t 沿射线单调）。
/// 射线随后交给 VabCraft 做部件圆柱拾取/节点吸附，或与相机朝向的平面求交做自由预览。
/// </summary>
static bool TryVabMouseRay(float2 mouse, in ViewerCamera camera, int width, int height, out Double3 direction)
{
    direction = default;
    if (width <= 0 || height <= 0 || camera.Focal <= 0.0)
        return false;

    double ndcX = ((mouse.X / width) * 2.0) - 1.0;
    double ndcY = ((mouse.Y / height) * 2.0) - 1.0;
    double aspect = width / (double)height;

    direction = camera.Forward
                + (camera.Right * (ndcX * aspect / camera.Focal))
                - (camera.Up * (ndcY / camera.Focal));
    return direction.LengthSquared > 1e-18;
}

/// <summary>把鼠标射线打到过 <paramref name="planePoint"/> 且垂直于相机朝向的平面上（自由携带预览用）。</summary>
static bool TryVabPlaneHit(in ViewerCamera camera, in Double3 direction, Double3 planePoint, out Double3 hit)
{
    hit = default;
    double denominator = Double3.Dot(direction, camera.Forward);
    if (Math.Abs(denominator) < 1e-9)
        return false;

    double t = Double3.Dot(planePoint - camera.Eye, camera.Forward) / denominator;
    if (t <= 0.0)
        return false;

    hit = camera.Eye + (direction * t);
    return true;
}

/// <summary>把 VAB 世界坐标投影到屏幕像素（左上为原点）。</summary>
static bool TryProjectVabPoint(in ViewerCamera camera, Double3 world, int width, int height, out float2 screen)
{
    screen = default;
    if (width <= 0 || height <= 0) return false;
    float aspect = width / (float)height;
    if (!LineOverlay.Project(world, camera, aspect, out float2 ndc)) return false;
    screen = new float2(((ndc.X * 0.5f) + 0.5f) * width, ((ndc.Y * 0.5f) + 0.5f) * height);
    return true;
}

/// <summary>
/// 构建选中部件的三轴手柄（屏幕坐标）：移动 = 三根带箭头的轴（长度随距离缩放保持屏幕尺寸稳定）；
/// 旋转 = 绕 X/Y/Z 轴的三个圆环。没有选中部件或没开工具时返回 false。
/// </summary>
static bool TryBuildVabGizmo(
    VabSession session,
    VabCraft craft,
    in ViewerCamera camera,
    int width,
    int height,
    out Double3 pivot,
    out double size,
    out VabGizmoView view,
    double fixedSize = 0.0)
{
    pivot = default;
    size = 0.0;
    view = new VabGizmoView();
    if (session.Tool == VabToolMode.None || craft.IsCarrying) return false;
    int selected = craft.SelectedPart;
    if (selected < 0 || selected >= craft.Count) return false;

    VabPartPlacement placement = craft.Parts[selected];
    PartDefinition definition = PartCatalog.Require(placement.PartId);
    var center = new Double3(placement.X, placement.BaseY + (definition.Length * 0.5), placement.Z);
    // MOVE 箭头画在部件几何中心；ROTATE 轴环画在旋转支点（头锥=底面中心、发动机=顶面中心，其余=自身中心）。
    Double3 pivotPoint = session.Tool == VabToolMode.Rotate
        ? VabCraft.RotationPivotPoint(placement, definition)
        : center;

    double distance = (pivotPoint - camera.Eye).Length;
    if (distance < 1e-3) return false;
    // 拖动期间用按下时冻结的尺寸（fixedSize）：尺寸随距离变化会让箭头抓点漂离光标。
    size = fixedSize > 1e-3 ? fixedSize : Math.Clamp(distance * 0.16, 1.0, 24.0);
    if (!TryProjectVabPoint(camera, pivotPoint, width, height, out float2 origin)) return false;

    view.Visible = true;
    view.Rotate = session.Tool == VabToolMode.Rotate;
    view.Origin = origin;

    if (view.Rotate)
    {
        const int segments = 44;
        for (int axis = 0; axis < 3; axis++)
        {
            Double3 u = axis == 0 ? Double3.UnitY : Double3.UnitX;
            Double3 w = axis == 2 ? Double3.UnitY : Double3.UnitZ;
            var points = new float2[segments + 1];
            bool ok = true;
            for (int i = 0; i <= segments; i++)
            {
                double angle = (2.0 * Math.PI * i) / segments;
                Double3 p = pivotPoint + (((u * Math.Cos(angle)) + (w * Math.Sin(angle))) * size);
                if (!TryProjectVabPoint(camera, p, width, height, out points[i]))
                {
                    ok = false;
                    break;
                }
            }

            view.Rings[axis] = ok ? points : null!;
        }
    }
    else
    {
        Double3[] axes = { Double3.UnitX, Double3.UnitY, Double3.UnitZ };
        for (int axis = 0; axis < 3; axis++)
        {
            if (TryProjectVabPoint(camera, pivotPoint + (axes[axis] * (size * 1.15)), width, height,
                    out float2 end))
            {
                view.AxisEnds[axis] = end;
                view.AxisValid[axis] = true;
            }
        }
    }

    pivot = pivotPoint;
    return true;
}

static float VabPointSegmentDistance(float2 p, float2 a, float2 b)
{
    float2 ab = b - a;
    float len2 = (ab.X * ab.X) + (ab.Y * ab.Y);
    float t = len2 > 1e-12f
        ? Math.Clamp((((p.X - a.X) * ab.X) + ((p.Y - a.Y) * ab.Y)) / len2, 0f, 1f)
        : 0f;
    float2 q = a + (ab * t);
    float dx = p.X - q.X;
    float dy = p.Y - q.Y;
    return MathF.Sqrt((dx * dx) + (dy * dy));
}

static int HitVabGizmo(VabGizmoView view, float2 mouse, float scale)
{
    if (!view.Visible) return -1;
    int best = -1;
    float bestDistance = float.MaxValue;

    if (view.Rotate)
    {
        float threshold = 8.5f * scale;
        for (int axis = 0; axis < 3; axis++)
        {
            float2[]? ring = view.Rings[axis];
            if (ring is null) continue;
            for (int i = 0; i < ring.Length - 1; i++)
            {
                float d = VabPointSegmentDistance(mouse, ring[i], ring[i + 1]);
                if (d < threshold && d < bestDistance)
                {
                    bestDistance = d;
                    best = axis;
                }
            }
        }
    }
    else
    {
        float threshold = 11f * scale;
        for (int axis = 0; axis < 3; axis++)
        {
            if (!view.AxisValid[axis]) continue;
            float d = VabPointSegmentDistance(mouse, view.Origin, view.AxisEnds[axis]);
            if (d < threshold && d < bestDistance)
            {
                bestDistance = d;
                best = axis;
            }
        }
    }

    return best;
}

/// <summary>鼠标射线与过 pivot 的轴线的最近点参数（沿 axisDir 的距离）。</summary>
static bool TryVabAxisParam(in ViewerCamera camera, Double3 rayDir, Double3 pivot, Double3 axisDir, out double param)
{
    param = 0.0;
    Double3 w0 = camera.Eye - pivot;
    double a = Double3.Dot(rayDir, rayDir);
    double b = Double3.Dot(rayDir, axisDir);
    double d = Double3.Dot(rayDir, w0);
    double e = Double3.Dot(axisDir, w0);
    double denom = a - (b * b);
    // 视线近乎平行于轴线时（sin²θ 很小）参数极不稳定，直接判失败让调用方忽略这次拖拽。
    if (denom < 0.03 * a) return false;
    param = ((a * e) - (b * d)) / denom;
    return true;
}

static bool TryVabRayPlane(in ViewerCamera camera, Double3 rayDir, Double3 point, Double3 normal, out Double3 hit)
{
    hit = default;
    double denom = Double3.Dot(rayDir, normal);
    if (Math.Abs(denom) < 1e-9) return false;
    double t = Double3.Dot(point - camera.Eye, normal) / denom;
    if (t <= 0.0) return false;
    hit = camera.Eye + (rayDir * t);
    return true;
}

/// <summary>鼠标射线与过 pivot、垂直于指定轴的平面的交点，在该平面内的角度（与 VabCraft 旋转公式同向）。</summary>
static bool TryVabAxisAngle(in ViewerCamera camera, Double3 rayDir, Double3 pivot, int axis, out double angle)
{
    angle = 0.0;
    Double3 normal = axis switch { 0 => Double3.UnitX, 1 => Double3.UnitY, _ => Double3.UnitZ };
    if (!TryVabRayPlane(camera, rayDir, pivot, normal, out Double3 hit)) return false;
    Double3 u = axis == 0 ? Double3.UnitY : Double3.UnitX;
    Double3 w = axis == 2 ? Double3.UnitY : Double3.UnitZ;
    Double3 v = hit - pivot;
    double x = Double3.Dot(v, u);
    double y = Double3.Dot(v, w);
    if ((x * x) + (y * y) < 1e-12) return false;
    angle = Math.Atan2(y, x);
    return true;
}

static double NormalizeVabAngle(double angle)
{
    while (angle > Math.PI) angle -= 2.0 * Math.PI;
    while (angle < -Math.PI) angle += 2.0 * Math.PI;
    return angle;
}

readonly struct ViewerCamera
{
    public readonly Double3 Eye;
    public readonly Double3 Right;
    public readonly Double3 Up;
    public readonly Double3 Forward;
    public readonly double Focal;
    public readonly double Near;

    private ViewerCamera(Double3 eye, Double3 right, Double3 up, Double3 forward, double focal, double near)
    {
        Eye = eye;
        Right = right;
        Up = up;
        Forward = forward;
        Focal = focal;
        Near = near;
    }

    public static ViewerCamera Interpolate(
        Double3 fromEye,
        Double3 fromForward,
        Double3 fromUp,
        in ViewerCamera to,
        double t)
    {
        Double3 eye = fromEye + (to.Eye - fromEye) * t;
        Double3 forward = (fromForward + (to.Forward - fromForward) * t).Normalized;
        Double3 up = (fromUp + (to.Up - fromUp) * t).Normalized;
        Double3 right = Double3.Cross(forward, up).Normalized;
        up = Double3.Cross(right, forward).Normalized;
        return new ViewerCamera(eye, right, up, forward, to.Focal, to.Near);
    }

    /// <summary>Builds a camera from an explicit eye / forward / up (used by the fixed --aurora-view rigs).</summary>
    public static ViewerCamera LookAt(Double3 eye, Double3 forward, Double3 upHint, double fovY, double near)
    {
        Double3 f = forward.Normalized;
        Double3 u = upHint - (f * Double3.Dot(upHint, f));
        if (u.LengthSquared < 1e-12)
        {
            Double3 fallback = Math.Abs(f.Y) > 0.9 ? Double3.UnitZ : Double3.UnitY;
            u = fallback - (f * Double3.Dot(fallback, f));
        }
        u = u.Normalized;
        Double3 r = Double3.Cross(f, u).Normalized;
        return new ViewerCamera(eye, r, u, f, 1.0 / Math.Tan(fovY * 0.5), Math.Max(near, 0.01));
    }

    public static ViewerCamera FromOrbit(Double3 target, double yaw, double pitch, double distance, double fovY)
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

        return new ViewerCamera(eye, right, up, forward, 1.0 / Math.Tan(fovY * 0.5), distance * 1e-4);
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
    public static ViewerCamera FromOrbitAround(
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

        return new ViewerCamera(eye, cameraRight, cameraUp, forward, 1.0 / Math.Tan(fovY * 0.5), distance * 1e-3);
    }
}

partial class Program
{
    /// <summary>面板数字格式化跟踪开关（--trace-panel）。</summary>
    internal static bool TracePanel;

    /// <summary>暂停菜单/SETTINGS 按钮点击时的音频钩子（在创建 GameAudio 之后赋值）。</summary>
    internal static Action? UiClickHook;

    /// <summary>
    /// 星空线段的颜色。显示参考值——写进 <see cref="LineOverlay" /> 时会被平方成线性，
    /// 因为渲染器在 HDR 里着色、最后由 ACES 合成，而不是直接写进 UNORM 交换链。
    /// </summary>
    internal static readonly float3 StarColor = new(0.42f, 0.45f, 0.55f);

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

/// <summary>舰队里的一艘航天器：飞行状态 + 它使用的装配体（渲染注册也按 Id 找）。</summary>
sealed class FleetMember
{
    public FleetMember(string id, Vessel vessel, VesselAssembly assembly)
    {
        Id = id;
        Vessel = vessel;
        Assembly = assembly;
    }

    public string Id { get; }
    public Vessel Vessel { get; set; }
    public VesselAssembly Assembly { get; set; }
}

/// <summary>地图视图里一艘航天器的屏幕标记（像素坐标 + 世界位置 + 是否被天体遮挡）。</summary>
struct VesselMapMarker
{
    public FleetMember Member;
    public float2 Screen;
    public Double3 World;
    public bool Occluded;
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

/// <summary>地图上可悬停/可常驻的标记种类：四个轨道事件 + SOI 进/出界点（KSP 的 Enter/Exit SOI）。</summary>
/// <remarks>值 0..3 与 <see cref="OrbitEventKind" /> 一一对应（事件循环用 (int) 转换）。</remarks>
enum OrbitMarkerKind
{
    Periapsis,
    Apoapsis,
    AscendingNode,
    DescendingNode,
    SoiEntry,
    SoiExit,
}

/// <summary>一帧里可悬停/可常驻的轨道事件标记（屏幕像素位置 + 数值来源）。</summary>
struct OrbitMarkerInfo
{
    public int Key;
    public OrbitMarkerKind Kind;
    public float2 Screen;
    public double Time;
    public double Radius;
    public double CenterRadius;
    public double Inclination;
    public Double3 World;
    /// <summary>SOI 边界标记的天体显示名（如 "Tunar"）；Pe/Ap/AN/DN 为 null。</summary>
    public string? Subject;
    public float3 Color;
}

/// <summary>轨道事件标记缓冲 + 常驻集合（跨帧保留，Key 编码轨迹前缀/段号/事件种类）。</summary>
sealed class OrbitMarkerSet
{
    public const int Capacity = 96;

    public readonly OrbitMarkerInfo[] Items = new OrbitMarkerInfo[Capacity];
    /// <summary>本帧每个标记是否被天体球遮挡（按同一下标；由 DrawOrbitMarkerOverlay 填写）。</summary>
    public readonly bool[] Occluded = new bool[Capacity];
    public int Count;
    public readonly HashSet<int> Pinned = new();

    public void Reset() => Count = 0;

    public void Add(in OrbitMarkerInfo marker)
    {
        if (Count < Capacity)
            Items[Count++] = marker;
    }
}
