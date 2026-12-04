using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.GlfwApi;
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
using TSP.Core.Rendering;
using TSP.Core.Vessels;
using TSP.Core.World;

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
const int MaxMeshVertices = 1 << 17;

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

if (!Glfw.Init())
{
    var errorCode = Glfw.GetError(out var errorMessage);
    throw new InvalidOperationException($"Failed to initialize GLFW: {errorCode}, {errorMessage}");
}

// GLFW 找不到 Brutal 自带的 Vulkan loader，先碰一下 Vulkan 让加载器就位。
_ = Vulkan.GetInstanceProcAddr;

try
{
    Run();
}
finally
{
    Glfw.Terminate();
}

static unsafe void Run()
{
    // 禁用本线程的输入法。
    // 中文 IME 处于激活状态时会先把字母/数字键吃掉用于组字，不产生 WM_KEYDOWN，
    // 于是 GLFW 的 key callback 完全收不到这些键——表现就是"开着中文输入法时按键全无反应"。
    // 必须在创建窗口之前调用。
    Program.ImmDisableIME(0);

    Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);
    Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_FALSE);

    using var window = Glfw.CreateWindow(
        new GlfwWindow.CreateInfo { Title = "TSP Viewer — Tolar System", Size = new int2(1320, 900) }
    );

    Glfw.PInvoke.FocusWindow(window);

    // ── 星系与视角状态 ────────────────────────────────────────
    StarSystem system = TolarSystem.Create();
    CelestialBody focus = system.Require("tulth");

    double yaw = 0.6;
    double pitch = 0.45;
    double distance = SuggestedViewDistance(focus, system);

    // 真实视图（KSP 里叫 Flight View，轨道视图是 Map View）。
    // 两套相机状态分开存，切换视图时各自的取景不会被对方覆盖。
    // --flight 让程序直接从真实视图启动，用于无人值守截图检查。
    bool flightView = Environment.GetCommandLineArgs().Contains("--flight");
    double flightYaw = 0.65;
    double flightPitch = 0.18;
    double flightDistance = 24.0;

    double simTime = 0.0;

    // 时间加速档位，键位对齐 KSP：, 降档 / . 升档 / / 暂停。
    // 默认 1x（正常速度），玩家自己按 . 提升。
    double[] warpRates = [1.0, 10.0, 100.0, 1.0e3, 1.0e4, 1.0e5, 1.0e6, 1.0e7];
    int warpIndex = 0;
    double timeScale = warpRates[warpIndex];

    bool paused = false;
    double lastTime = Glfw.Time;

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

    window.OnKey += (handle, key, _, action, _) =>
    {
        if (action != GlfwKeyAction.Press) return;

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

    VesselAssembly assembly = VesselAssembly.Default();

    var vessel = new Vessel(
        id: "tulsat-1",
        displayName: "Tulsat-1",
        body: homeBody,
        orbit: new Orbit(
            new OrbitalElements(6_371_000.0 + 200_000.0, 0.0, TunarInclination, 0.0, 0.0, 0.0),
            homeBody.GravitationalParameter),
        assembly: assembly,
        propellantMass: assembly.PropellantCapacity);

    var ui = new ViewerState();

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
        TransferPlan? demoPlan = TransferPlanner.Plan(vessel.Orbit, homeBody, demoTarget, 0.0);

        if (demoPlan is { } p)
        {
            vessel.SetManeuverNode(p.ToManeuverNode(vessel.Orbit));
            simTime = Math.Max(0.0, p.DepartureTime - 120.0);
            warpIndex = 5;
            timeScale = warpRates[warpIndex];
            ui.Plan = p;
            ui.PlanTime = simTime;

            Console.WriteLine(
                $"[demo] plan dv1={p.DeltaV1:F1} dv2={p.DeltaV2:F1} " +
                $"transit={p.TransferTime / SecondsPerDay:F2}d miss={p.MissDistance / 1000.0:F0}km " +
                $"node={p.DepartureTime:F0}s");
        }

        // --hold：只规划不动手，停在节点上一次画面，用来目检节点标记与预测轨道
        if (Environment.GetCommandLineArgs().Contains("--hold"))
        {
            paused = true;
            warpIndex = 0;
            timeScale = warpRates[0];
            Console.WriteLine("[demo] holding at node");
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

    var sphereSegments = BuildSphereWireframe(meridians: 10, parallels: 6, segments: 18);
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

    // 天体：单位球，半径靠 scale。颜色写进顶点，所以每个天体单独占一段。
    var bodySpans = new Dictionary<string, GpuMesh>(StringComparer.Ordinal);
    foreach (CelestialBody body in system.All)
    {
        Float3 tint = body.IsRoot
            ? new Float3(1.00f, 0.80f, 0.36f)     // 恒星：暖黄
            : body.Id == "tunar"
                ? new Float3(0.62f, 0.60f, 0.57f) // 卫星：灰褐
                : new Float3(0.30f, 0.52f, 0.80f); // 母星：海蓝

        MeshData sphere = ProceduralMesh.Sphere(1f, rings: 48, segments: 96, tint);
        bodySpans[body.Id] = UploadMesh(sphere, (float)body.Radius);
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
    using var depthImage = allocator.CreateImage(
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
    for (var i = 0; i < imageViews.Length; i++)
    {
        var colorView = imageViews[i];
        var framebufferAttachments = stackalloc VkImageView[2];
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
                    layout(location = 0) out vec3 color;
                    void main()
                    {
                        gl_Position = vec4(position, 0.0, 1.0);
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

    var vertexInput = new VertexInput(1, 2).AddBindingWithAttributes<Vertex>(0, 0, VkVertexInputRate.Vertex);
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

    // 线框管线不带深度：轨道线互相重叠时不该互相遮挡，而且地图视图里
    // 相机的 near/far 跨越九个数量级，开深度只会得到一堆 z-fighting。
    var lineDepthState = new VkPipelineDepthStencilStateCreateInfo
    {
        DepthTestEnable = false,
        DepthWriteEnable = false,
        DepthCompareOp = VkCompareOp.Always,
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

    // ── 实体网格管线（真实视图）────────────────────────────
    // 顶点着色器把"物体局部坐标"乘上模型矩阵搬到相机相对空间，再乘投影。
    // 相机相对坐标是刻意的：飞船在星球表面 6.4e6 m 处，直接用世界坐标的 float
    // 会只剩 0.5 m 精度，3 m 直径的贮箱会被量化得坑坑洼洼。
    using var meshStages = new ShaderStages(
        device,
        [
            Presets.ShaderStage.Vertex(
                CompileShader(
                    """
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

                    void main()
                    {
                        gl_Position = push.viewProj * (push.model * vec4(position, 1.0));
                        vNormal = normal;
                        vColor = inColor;
                    }
                    """u8,
                    ShaderKind.VertexShader
                )
            ),
            Presets.ShaderStage.Fragment(
                CompileShader(
                    """
                    #version 450
                    layout(location = 0) in vec3 vNormal;
                    layout(location = 1) in vec3 vColor;
                    layout(location = 0) out vec4 outColor;

                    void main()
                    {
                        // 光方向写死在这里。太阳的方向随飞船位置变化，但这是
                        // "半兰伯特 + 环境光"的简易着色，方向不准看不出来；
                        // 真要做日照与昼夜线时，再把它换成正经的 uniform。
                        vec3 lightDir = normalize(vec3(0.45, 0.72, -0.52));

                        float n = dot(normalize(vNormal), lightDir);
                        float diffuse = clamp(n * 0.5 + 0.5, 0.0, 1.0);
                        float shade = 0.16 + 0.84 * diffuse * diffuse;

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

    var meshPipelineLayout = device.CreatePipelineLayout([], [meshPushRange], null);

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
            StageCount = meshStages.Count,
            Stages = meshStages,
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

    while (!window.ShouldClose)
    {
        Glfw.PollEvents();

        double now = Glfw.Time;
        double frameSeconds = Math.Max(0.0, now - lastTime);
        lastTime = now;

        // 点火期间把时间加速压到 60x。
        // 理由：有限推力积分是步进的，warp 到 1e5 意味着一帧要积 1600 秒，
        // 既算不动也没有意义（燃烧本身只有几分钟）。60x 下 182 秒的点火约 3 秒真实时间，
        // 刚好能看清"远点一点点抬起来"的过程。
        double effectiveScale = vessel.IsBurning ? Math.Min(timeScale, 60.0) : timeScale;
        if (!paused) simTime += Math.Min(frameSeconds, 0.1) * effectiveScale;

        // 唯一的时间入口：滑行解析求值、点火 RK4 积分、结束时检查 SOI。
        vessel.SyncTo(system, simTime);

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
                Console.WriteLine("[demo] burn complete -> warp reset to 1x");
            else
                ui.Say("burn complete: warp reset to 1x", simTime);
        }

        if (demo && now >= nextDemoLog)
        {
            nextDemoLog = now + 1.0;
            Console.WriteLine(
                $"[demo] t={simTime:F0} body={vessel.Body.Id} " +
                $"a={vessel.Orbit.Elements.SemiMajorAxis:E3} e={vessel.Orbit.Elements.Eccentricity:F4} " +
                $"r={vessel.PositionAt(simTime).Length / 1000.0:F0}km " +
                $"burn={vessel.BurnPhase} rem={vessel.BurnRemainingDeltaV:F0} " +
                $"prop={vessel.PropellantMass:F1}");
        }

        // 自检状态机：转移点火 → 进 SOI → 设捕获节点 → 捕获完成
        if (demo)
        {
            if (demoStage == 0 && vessel.BurnPhase == BurnPhase.Finished)
            {
                demoStage = 1;

                // 上一步的通用逻辑已经把 warp 拉回 1x 了；自检要跑完整任务，
                // 这里自己再提速（真实玩家此时会按 . 手动加速）。
                warpIndex = 5;
                timeScale = warpRates[warpIndex];

                Console.WriteLine("[demo] transfer burn finished");
            }
            else if (demoStage == 1 && vessel.Body.Id == "tunar")
            {
                Console.WriteLine("[demo] entered Tunar SOI");

                if (ManeuverPlanner.CircularizeAtPeriapsis(vessel.Orbit, simTime) is { } capture)
                {
                    vessel.SetManeuverNode(capture);
                    demoStage = 2;
                    warpIndex = 5;
                    timeScale = warpRates[warpIndex];
                    Console.WriteLine($"[demo] capture node dv={capture.Prograde:F0} at t={capture.Time:F0}");
                }
            }
            else if (demoStage == 2 && vessel.BurnPhase == BurnPhase.Finished)
            {
                demoStage = 3;
                paused = true;

                // 捕获完成后把镜头交给新天体，否则画面还停在 Tulth 那一帧，看不出发生了什么
                focus = vessel.Body;
                distance = Math.Max(
                    SuggestedViewDistance(vessel.Body, system),
                    vessel.Orbit.ApoapsisRadius * 3.0);

                Console.WriteLine(
                    $"[demo] CAPTURED body={vessel.Body.Id} " +
                    $"a={vessel.Orbit.Elements.SemiMajorAxis / 1000.0:F1}km " +
                    $"e={vessel.Orbit.Elements.Eccentricity:F4} " +
                    $"pe={vessel.Orbit.PeriapsisRadius / 1000.0:F0}km " +
                    $"ap={vessel.Orbit.ApoapsisRadius / 1000.0:F0}km " +
                    $"prop={vessel.PropellantMass:F1}kg");
            }
        }

        // ── 相机与顶点 ──
        // 地图视图绕焦点天体转；真实视图绕飞船转，而且距离是米级而不是十万公里级。
        Double3 focusPosition = focus.AbsolutePositionAt(simTime);
        Double3 vesselWorld = vessel.WorldPositionAt(simTime);

        var camera = flightView
            ? Camera.FromOrbit(vesselWorld, flightYaw, flightPitch, flightDistance, fovY)
            : Camera.FromOrbit(focusPosition, yaw, pitch, distance, fovY);

        double viewDistance = flightView ? flightDistance : distance;
        int count = 0;

        void EmitSegment(Double3 a, Double3 b, float3 color)
        {
            if (count + 1 >= MaxVertices) return;
            if (!ClipSegment(a, b, camera, aspect, out var pa, out var pb)) return;
            scratch[count++] = new Vertex(pa, color);
            scratch[count++] = new Vertex(pb, color);
        }

        void EmitNdc(float x, float y, float3 color)
        {
            if (count >= MaxVertices) return;
            scratch[count++] = new Vertex(new float2(x, y), color);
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

            if (screenRadiusPixels < 5.0)
            {
                EmitScreenMarker(centerNdc, isFocus ? 9.0f : 5.0f, color, withCross: isFocus);
            }
            else
            {
                foreach (var (unitA, unitB) in sphereSegments)
                    EmitSegment(center + unitA * body.Radius, center + unitB * body.Radius, color);
            }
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
        var vesselLine = OrbitPolyline.FromOrbit(vessel.Orbit, segments: 320);
        var vesselOrbitColor = new float3(0.85f, 1.00f, 1.00f);

        for (int i = 0; i < vesselLine.Points.Length - 1; i++)
            EmitSegment(vesselParent + vesselLine.Points[i], vesselParent + vesselLine.Points[i + 1], vesselOrbitColor);

        // 机动节点：预测轨道 + 节点标记 + Δv 箭头
        if (vessel.Node is { } node && !vessel.IsBurning)
        {
            var nodeColor = new float3(0.95f, 0.55f, 1.00f);

            // 零 Δv 的草稿节点不画预测轨道——它会和现有轨道完全重合，
            // 只会让那条线看起来突然变粗，反而看不出"这里有个节点"。
            if (node.DeltaV > 1e-9)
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
                catch (ArgumentException)
                {
                    // 极端节点（比如把速度减到接近零）会造出退化轨道，画不出来就跳过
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
        int drawCount = 0;
        var draws = new MeshDraw[1 + partSpans.Length];
        float4x4 viewProjection = default;

        if (flightView)
        {
            // 投影：near 随相机距离缩放，否则拉远之后飞船会被 z-fighting 撕碎；
            // far 必须覆盖到星球远侧，因为星球用的是同一个投影矩阵。
            Double3 planetCenter = vessel.Body.AbsolutePositionAt(simTime);
            double planetFar = (planetCenter - camera.Eye).Length + vessel.Body.Radius;
            float near = (float)Math.Max(0.05, camera.Eye.DistanceTo(vesselWorld) * 0.01);
            float far = (float)Math.Max(camera.Eye.DistanceTo(vesselWorld) * 100.0, planetFar * 1.5);

            var view = float4x4.CreateLookAt(
                new float3(0f, 0f, 0f),
                new float3(
                    (float)(vesselWorld.X - camera.Eye.X),
                    (float)(vesselWorld.Y - camera.Eye.Y),
                    (float)(vesselWorld.Z - camera.Eye.Z)),
                new float3(0f, 1f, 0f));

            viewProjection = view * PerspectiveVulkan((float)fovY, aspect, near, far);

            // 飞船的"上"取径向向外：低轨时看起来就是竖直向上的火箭
            Double3 radial = (vesselWorld - planetCenter).Normalized;
            var up = new Float3((float)radial.X, (float)radial.Y, (float)radial.Z);

            Double3 velocity = vessel.WorldVelocityAt(simTime);
            var forward = new Float3((float)velocity.X, (float)velocity.Y, (float)velocity.Z).Normalized;

            // 星球：凸体，正面三角形互不遮挡，所以绘制时关掉深度写入，
            // 只让飞船参与深度测试。这避开了"飞船 10 m / 星球 10⁷ m"的深度精度冲突。
            if (bodySpans.TryGetValue(vessel.Body.Id, out var planetSpan))
                draws[drawCount++] = new MeshDraw(planetSpan, planetCenter, Float3.UnitY, Float3.UnitZ);

            // 飞船零件：装配体的原点是船体最底部，所以整体下移半个质心高度，
            // 让飞船的质心与轨道位置重合——否则旋转时飞船会绕着屁股转。
            Double3 baseWorld = vesselWorld - radial * (assembly.CenterOfMassHeight - assembly.Length * 0.5);

            foreach (GpuMesh span in partSpans)
                draws[drawCount++] = new MeshDraw(span, baseWorld, up, forward);
        }

        if (count > 0)
        {
            fixed (Vertex* src = scratch)
            {
                Buffer.MemoryCopy(src, mappedVertices, vertexCapacityBytes, (long)count * Vertex.SizeInBytes);
            }
        }

        // ── ImGui 帧 ──
        glfwBackend.NewFrame();
        ImGui.NewFrame();
        ImString.SharedStorage.Reset();

        DrawPanel(system, ref focus, vessel, ui, ref simTime, ref warpIndex, ref timeScale, paused, warpRates, flightView);

        ImGui.Render();
        var drawData = ImGui.GetDrawData();

        // ── 提交 GPU ──
        device.WaitForFence(frameFence, -1);
        device.ResetFences([frameFence]);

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
        var clearValues = stackalloc VkClearValue[2];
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

        // 先画线（星空）。线框管线关掉了深度，所以它不会挡住后面的实体，
        // 但会被后画的星球与飞船盖住——这正是"星空在最后面"的效果。
        if (count > 0)
        {
            commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
            commandBuffer.BindVertexBuffers(0, [vertexBuffer], [new ByteSize64(0)]);
            commandBuffer.Draw(count, 1, 0, 0);
        }

        // 再画实体：星球在前、飞船在后，靠深度测试保证遮挡关系。
        if (drawCount > 0)
        {
            commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, meshPipeline);
            commandBuffer.BindVertexBuffers(0, [meshBuffer], [new ByteSize64(0)]);

            Span<float> pushConstants = stackalloc float[32];
            Span<byte> pushBytes = MemoryMarshal.AsBytes(pushConstants);

            for (int i = 0; i < drawCount; i++)
            {
                MeshDraw draw = draws[i];

                var translation = new float3(
                    (float)(draw.Origin.X - camera.Eye.X),
                    (float)(draw.Origin.Y - camera.Eye.Y),
                    (float)(draw.Origin.Z - camera.Eye.Z));

                float4x4 model = ModelMatrix(translation, draw.Mesh.Scale, draw.Up, draw.Forward);

                MemoryMarshal.Write(pushBytes, in viewProjection);
                MemoryMarshal.Write(pushBytes[64..], in model);

                commandBuffer.PushConstants(
                    meshPipelineLayout,
                    VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                    0,
                    pushBytes);

                commandBuffer.Draw(draw.Mesh.VertexCount, 1, draw.Mesh.FirstVertex, 0);
            }
        }

        vulkanBackend.RenderDrawData(drawData, commandBuffer);

        commandBuffer.EndRenderPass();
        commandBuffer.End();

        var signalSemaphore = renderFinished[imageIndex];
        queue.Submit(
            [imageAvailable],
            [VkPipelineStageFlags.ColorAttachmentOutputBit],
            [commandBuffer],
            [signalSemaphore],
            frameFence
        );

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
    }

    device.WaitIdle();

    allocator.DestroyBuffer(vertexBuffer, vertexAllocation);
    allocator.DestroyBuffer(meshBuffer, meshAllocation);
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
    bool flightView)
{
    ImGui.SetNextWindowPos(new float2(12, 12), ImGuiCond.FirstUseEver);
    ImGui.SetNextWindowSize(new float2(404, 870), ImGuiCond.FirstUseEver);

    if (ImGui.Begin("TSP"u8))
    {
        ImGui.Text($"T+ {simTime / SecondsPerDay,10:F3} d");
        ImGui.Text($"warp  {FormatWarp(timeScale)}x  [{warpIndex + 1}/{warpRates.Length}]{(paused ? "  PAUSED" : "")}");
        ImGui.Text($"view  {(flightView ? "Flight" : "Map")}    (M to toggle)");

        ImGui.Separator();

        ImGui.Text("Bodies"u8);
        foreach (CelestialBody body in system.All)
        {
            bool selected = ReferenceEquals(body, focus);
            if (ImGui.Selectable($"{body.DisplayName}##{body.Id}", selected))
                focus = body;
        }

        ImGui.Separator();

        ImGui.Text($"Radius    {focus.Radius / 1000.0,12:N0} km");
        ImGui.Text($"mu        {focus.GravitationalParameter,12:G5}");

        if (!focus.IsRoot)
            ImGui.Text($"SOI       {focus.SphereOfInfluence / 1000.0,12:N0} km");

        if (focus.OrbitAroundParent is { } orbit)
        {
            OrbitalElements elements = orbit.Elements;
            ImGui.Separator();
            ImGui.Text($"a         {elements.SemiMajorAxis / 1000.0,12:N0} km");
            ImGui.Text($"e         {elements.Eccentricity,12:F5}");
            ImGui.Text($"i         {elements.Inclination * 180.0 / Math.PI,12:F2} deg");
            ImGui.Text($"period    {orbit.Period / SecondsPerDay,12:F3} d");
            ImGui.Text($"periapsis {elements.PeriapsisRadius / 1000.0,12:N0} km");
            ImGui.Text($"apoapsis  {elements.ApoapsisRadius / 1000.0,12:N0} km");
        }

        // ── 飞船 ──
        ImGui.Separator();
        ImGui.Text($"Vessel  {vessel.DisplayName}");
        ImGui.Text($"  SOI       {vessel.Body.DisplayName}");
        ImGui.Text($"  mass      {vessel.TotalMass,12:N0} kg");
        ImGui.Text($"  prop      {vessel.PropellantMass,12:N0} kg");
        ImGui.Text($"  dv        {FormatDeltaV(vessel.DeltaVRemaining),12}");
        ImGui.Text($"  a         {vessel.Orbit.Elements.SemiMajorAxis / 1000.0,12:N0} km");
        ImGui.Text($"  e         {vessel.Orbit.Elements.Eccentricity,12:F5}");

        if (vessel.Orbit.ApoapsisRadius is double apo && double.IsFinite(apo))
            ImGui.Text($"  apoapsis  {apo / 1000.0,12:N0} km");

        // 零件清单。这一批之后，飞船的重量与推力从这个列表里算出来，
        // 所以它不只是"好看"，是这艘船的物理来源。
        if (vessel.Assembly is { } parts && ImGui.CollapsingHeader("Parts"u8))
        {
            foreach (PartInstance instance in parts.Parts)
            {
                PartDefinition part = instance.Definition;
                ImGui.Text($"  {part.DisplayName}");
                ImGui.Text($"    {part.DryMass,8:N0} kg   {part.Diameter:F1} x {part.Length:F1} m");
            }

            ImGui.Text($"  thrust    {parts.Thrust / 1000.0,10:F1} kN");
            ImGui.Text($"  torque    {parts.Torque,10:N0} Nm");
        }

        // ── 机动节点 / 点火 ──
        ImGui.Separator();
        ImGui.Text("Maneuver"u8);

        if (vessel.IsBurning)
        {
            ImGui.Text($"  burning   {vessel.BurnRemainingDeltaV,10:N0} / {vessel.BurnTotalDeltaV:N0} m/s");
            ImGui.ProgressBar((float)vessel.BurnProgress, new float2(-1.0f, 9.0f));
            ImGui.Text($"  elapsed   {vessel.BurnElapsedTime,10:F1} s");
            ImGui.Text($"  accel     {vessel.ThrustAcceleration,10:F2} m/s2");

            if (ImGui.Button("Abort burn"u8))
                vessel.AbortBurn();
        }
        else if (vessel.Node is { } node)
        {
            double untilNode = node.Time - simTime;
            double burnDuration = node.BurnDuration(vessel.TotalMass, vessel.Thrust, vessel.ExhaustVelocity);

            ImGui.Text($"  node in   {FormatDuration(untilNode),12}");
            ImGui.Text($"  dv        {node.DeltaV,10:N0} m/s");

            // +0.0 把 -0.0 规范成 0.0：面内转移会算出负零，面板上显示 "-0" 很刺眼
            ImGui.Text($"  prograde  {ZeroIfTiny(node.Prograde),10:N0}");
            ImGui.Text($"  normal    {ZeroIfTiny(node.Normal),10:N0}");
            ImGui.Text($"  radial    {ZeroIfTiny(node.Radial),10:N0}");
            ImGui.Text($"  burn      {burnDuration,10:F1} s");

            ManeuverNode? edited = null;

            if (ImGui.SmallButton("-100"u8)) edited = node.Offset(-100.0, 0.0, 0.0);
            ImGui.SameLine();
            if (ImGui.SmallButton("-10"u8)) edited = node.Offset(-10.0, 0.0, 0.0);
            ImGui.SameLine();
            if (ImGui.SmallButton("+10"u8)) edited = node.Offset(10.0, 0.0, 0.0);
            ImGui.SameLine();
            if (ImGui.SmallButton("+100"u8)) edited = node.Offset(100.0, 0.0, 0.0);

            if (ImGui.SmallButton("nrm-10"u8)) edited = node.Offset(0.0, -10.0, 0.0);
            ImGui.SameLine();
            if (ImGui.SmallButton("nrm+10"u8)) edited = node.Offset(0.0, 10.0, 0.0);
            ImGui.SameLine();
            if (ImGui.SmallButton("rad-10"u8)) edited = node.Offset(0.0, 0.0, -10.0);
            ImGui.SameLine();
            if (ImGui.SmallButton("rad+10"u8)) edited = node.Offset(0.0, 0.0, 10.0);

            if (edited is { } change)
                vessel.SetManeuverNode(change);

            // 节点时刻微调 + 吸附。
            // 没有这几个按钮，"手动建节点"等于只能建在近点或远点上；
            // 有了它就能把点火放在任意相位，这是 KSP 里最基本的一件事。
            if (ImGui.SmallButton("t-1m"u8)) vessel.SetManeuverNode(ShiftNode(node, -60.0));
            ImGui.SameLine();
            if (ImGui.SmallButton("t+1m"u8)) vessel.SetManeuverNode(ShiftNode(node, 60.0));
            ImGui.SameLine();
            if (ImGui.SmallButton("t+10m"u8)) vessel.SetManeuverNode(ShiftNode(node, 600.0));
            ImGui.SameLine();
            if (ImGui.SmallButton("pe"u8))
                vessel.SetManeuverNode(ShiftNode(node, vessel.Orbit.TimeToPeriapsis(simTime)));
            ImGui.SameLine();
            if (ImGui.SmallButton("ap"u8))
                vessel.SetManeuverNode(ShiftNode(node, vessel.Orbit.TimeToApoapsis(simTime)));

            // 零 Δv 的草稿节点不能执行——点了也只会跳过时间，什么都不会发生
            bool hasDeltaV = node.DeltaV > 1e-9;
            if (!hasDeltaV) ImGui.BeginDisabled();

            if (ImGui.Button("Execute"u8))
            {
                // 直接跳到点火起点：点火会自动触发，warp 同时抬到 100x，
                // 否则 182 秒的燃烧在 1x 下要看三分钟。
                simTime = Math.Max(simTime, node.Time - burnDuration * 0.5);
                warpIndex = Math.Max(warpIndex, 2);
                timeScale = warpRates[warpIndex];
                ui.Say("burn started", simTime);
            }

            if (!hasDeltaV) ImGui.EndDisabled();

            ImGui.SameLine();
            if (ImGui.Button("Clear"u8))
                vessel.ClearManeuverNode();

            if (!hasDeltaV)
                ImGui.TextColored(new float4(0.85f, 0.75f, 0.35f, 1.0f), "  draft: use +/- to add dv"u8);
        }
        else
        {
            ImGui.Text("  (no node)"u8);

            if (ImGui.Button("Node @ periapsis"u8))
            {
                ManeuverNode draft = vessel.PlaceDraftNode(simTime, atApoapsis: false);
                ui.Say($"draft node at {FormatDuration(draft.Time - simTime)}", simTime);
            }

            ImGui.SameLine();
            if (ImGui.Button("Node @ apoapsis"u8))
            {
                ManeuverNode draft = vessel.PlaceDraftNode(simTime, atApoapsis: true);
                ui.Say($"draft node at {FormatDuration(draft.Time - simTime)}", simTime);
            }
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
                TransferPlan? plan = TransferPlanner.Plan(vessel.Orbit, vessel.Body, target, simTime);

                if (plan is { } p)
                {
                    ui.Plan = p;
                    ui.PlanTime = simTime;
                    vessel.SetManeuverNode(p.ToManeuverNode(vessel.Orbit));
                    ui.Say($"node set, miss {p.MissDistance / 1000.0:F0} km", simTime);
                }
                else
                {
                    ui.Say("no transfer window", simTime);
                }
            }

            if (ui.Plan is { } shown)
            {
                double age = simTime - ui.PlanTime;

                ImGui.Text($"  depart    {FormatDuration(shown.DepartureTime - simTime),12}");
                ImGui.Text($"  dv1       {shown.DeltaV1,10:N0} m/s");
                ImGui.Text($"  dv2       {shown.DeltaV2,10:N0} m/s");
                ImGui.Text($"  transit   {FormatDuration(shown.TransferTime),12}");
                ImGui.Text($"  miss      {shown.MissDistance / 1000.0,10:N0} km");

                if (shown.NeedsPlaneChange)
                {
                    ImGui.TextColored(
                        new float4(1.00f, 0.65f, 0.25f, 1.0f),
                        $"  plane off {shown.PlaneMismatch * 180.0 / Math.PI,9:F2} deg");
                }
                else
                {
                    ImGui.Text($"  plane off {shown.PlaneMismatch * 180.0 / Math.PI,9:F2} deg");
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
                ManeuverNode? capture = ManeuverPlanner.CircularizeAtPeriapsis(vessel.Orbit, simTime);

                if (capture is { } c)
                {
                    vessel.SetManeuverNode(c);
                    ui.Say($"capture dv {c.Prograde:F0} m/s", simTime);
                }
                else
                {
                    ui.Say("already circular", simTime);
                }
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

/// <summary>平移节点时刻，Δv 三分量保持不变。</summary>
static ManeuverNode ShiftNode(in ManeuverNode node, double seconds) =>
    node.ShiftedTo(node.Time + seconds);

/// <summary>Δv 超过 10 km/s 时改用 km/s，否则面板会被六位数撑爆。</summary>
static string FormatDeltaV(double metersPerSecond) => metersPerSecond >= 10_000.0
    ? $"{metersPerSecond / 1000.0:N1} km/s"
    : $"{metersPerSecond:N0} m/s";

/// <summary>
/// Vulkan 风格的透视投影（右手系，-Z 为前方，深度映射到 [0, 1]）。
/// System.Numerics 的 CreatePerspectiveFieldOfView 给的是 OpenGL 的 [-1, 1]，
/// 直接用会让深度测试和远平面裁剪都不对，所以自己写一个。
/// </summary>
static float4x4 PerspectiveVulkan(float fovY, float aspect, float near, float far)
{
    float f = 1.0f / MathF.Tan(fovY * 0.5f);

    return new float4x4(
        f / aspect, 0f, 0f, 0f,
        0f, f, 0f, 0f,
        0f, 0f, far / (near - far), -1f,
        0f, 0f, near * far / (near - far), 0f);
}

/// <summary>
/// 构造"局部 → 相机相对"的模型矩阵：先缩放，再旋转（局部 +Y 对齐 up，+Z 对齐 forward），
/// 最后平移。行向量约定，与 viewProj 一致。
/// </summary>
static float4x4 ModelMatrix(float3 translation, float scale, Float3 up, Float3 forward)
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
        x.X * scale, x.Y * scale, x.Z * scale, 0f,
        y.X * scale, y.Y * scale, y.Z * scale, 0f,
        z.X * scale, z.Y * scale, z.Z * scale, 0f,
        translation.X, translation.Y, translation.Z, 1f);
}

/// <summary>背景色。轨道的淡出是把颜色往这个值上插值实现的，所以两边必须一致。</summary>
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
static string FormatWarp(double rate) => rate switch
{
    >= 1.0e6 => $"{rate / 1.0e6:0.#}M",
    >= 1.0e3 => $"{rate / 1.0e3:0.#}k",
    _ => $"{rate:0}",
};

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

/// <summary>单位球上的经纬线框，返回成对的单位方向向量，渲染时再乘半径。</summary>
static (Double3 A, Double3 B)[] BuildSphereWireframe(int meridians, int parallels, int segments)
{
    var list = new List<(Double3, Double3)>();

    for (int m = 0; m < meridians; m++)
    {
        double lon = TwoPi * m / meridians;
        for (int s = 0; s < segments; s++)
        {
            double lat1 = -Math.PI / 2 + Math.PI * s / segments;
            double lat2 = -Math.PI / 2 + Math.PI * (s + 1) / segments;
            list.Add((SpherePoint(lat1, lon), SpherePoint(lat2, lon)));
        }
    }

    for (int p = 1; p < parallels; p++)
    {
        double lat = -Math.PI / 2 + Math.PI * p / parallels;
        int ring = segments * 2;
        for (int s = 0; s < ring; s++)
        {
            double lon1 = TwoPi * s / ring;
            double lon2 = TwoPi * (s + 1) / ring;
            list.Add((SpherePoint(lat, lon1), SpherePoint(lat, lon2)));
        }
    }

    return list.ToArray();
}

static Double3 SpherePoint(double latitude, double longitude) => new(
    Math.Cos(latitude) * Math.Cos(longitude),
    Math.Sin(latitude),
    Math.Cos(latitude) * Math.Sin(longitude)
);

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
static bool ClipSegment(Double3 a, Double3 b, in Camera camera, float aspect, out float2 pa, out float2 pb)
{
    double za = Double3.Dot(a - camera.Eye, camera.Forward);
    double zb = Double3.Dot(b - camera.Eye, camera.Forward);
    double near = camera.Near;

    if (za <= near && zb <= near)
    {
        pa = default;
        pb = default;
        return false;
    }

    if (za <= near)
    {
        double t = (near - za) / (zb - za);
        a += (b - a) * t;
    }
    else if (zb <= near)
    {
        double t = (near - zb) / (za - zb);
        b += (a - b) * t;
    }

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
}

struct Vertex(float2 position, float3 color)
{
    public float2 Position = position;
    public float3 Color = color;

    public const int SizeInBytes = sizeof(float) * 5;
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
    /// <summary>禁用调用线程的输入法（idThread = 0 表示当前线程）。</summary>
    [DllImport("imm32.dll", SetLastError = true)]
    internal static extern bool ImmDisableIME(int idThread);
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
