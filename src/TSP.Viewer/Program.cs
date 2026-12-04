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
using TSP.Core.Numerics;
using TSP.Core.Orbital;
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
const double TwoPi = Math.PI * 2.0;
const double SecondsPerDay = 86_400.0;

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
        new GlfwWindow.CreateInfo { Title = "TSP Viewer — Tolar System", Size = new int2(1200, 760) }
    );

    Glfw.PInvoke.FocusWindow(window);

    // ── 星系与视角状态 ────────────────────────────────────────
    StarSystem system = TolarSystem.Create();
    CelestialBody focus = system.Require("tulth");

    double yaw = 0.6;
    double pitch = 0.45;
    double distance = SuggestedViewDistance(focus, system);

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
            yaw -= (pos.X - lastX) * 0.006;
            pitch = Math.Clamp(pitch + (pos.Y - lastY) * 0.006, -1.45, 1.45);
        }
        lastX = pos.X;
        lastY = pos.Y;
    };

    window.OnScroll += (_, offset) =>
    {
        if (ImGui.GetIO().WantCaptureMouse) return;
        distance = Math.Clamp(distance * Math.Pow(1.15, -offset.Y), 1.0e5, 3.0e12);
    };

    // ── 飞船（数据占位符）──────────────────────────────────
    // 200 km 圆轨道，干重 2 t、推进剂 1.5 t、60 kN 推力、ve = 3200 m/s。
    // Δv ≈ 1791 m/s，够从近地轨道爬到同步轨道再回来一次。
    CelestialBody homeBody = system.Require("tulth");

    var vessel = new Vessel(
        id: "tulsat-1",
        displayName: "Tulsat-1",
        body: homeBody,
        orbit: new Orbit(
            new OrbitalElements(6_371_000.0 + 200_000.0, 0.0, 0.0, 0.0, 0.0, 0.0),
            homeBody.GravitationalParameter),
        dryMass: 2_000.0,
        propellantMass: 1_500.0,
        thrust: 60_000.0,
        exhaustVelocity: 3_200.0);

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

    // ── Render pass 与 framebuffer ──────────────────────────
    // 不用 dynamic rendering 的原因：BRUTAL 的 ImGui Vulkan 后端只接受传统 render pass。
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

    var colorReference = new VkAttachmentReference
    {
        Attachment = 0,
        Layout = VkImageLayout.ColorAttachmentOptimal,
    };

    var subpass = new VkSubpassDescription
    {
        PipelineBindPoint = VkPipelineBindPoint.Graphics,
        ColorAttachmentCount = 1,
        ColorAttachments = &colorReference,
    };

    var dependency = new VkSubpassDependency
    {
        SrcSubpass = VK.SUBPASS_EXTERNAL,
        DstSubpass = 0,
        SrcStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit,
        DstStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit,
        SrcAccessMask = VkAccessFlags.None,
        DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
    };

    var renderPass = device.CreateRenderPass(
        new VkRenderPassCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &attachment,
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
        var view = imageViews[i];
        framebuffers[i] = device.CreateFramebuffer(
            new VkFramebufferCreateInfo
            {
                RenderPass = renderPass,
                AttachmentCount = 1,
                Attachments = &view,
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
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = pipelineLayout,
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
        if (!paused) simTime += Math.Min(frameSeconds, 0.1) * timeScale;

        // ── 顶点 ──
        Double3 focusPosition = focus.AbsolutePositionAt(simTime);
        var camera = Camera.FromOrbit(focusPosition, yaw, pitch, distance, fovY);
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

        double skyDistance = distance * 200.0;
        foreach (var (starA, starB) in stars)
            EmitSegment(camera.Eye + starA * skyDistance, camera.Eye + starB * skyDistance, new float3(0.42f, 0.45f, 0.55f));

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

        // 飞船（数据占位符）：轨道每帧重算，因为玩家可能随时点按钮做机动；
        // 同时每帧检查一次 SOI —— 跨过边界时参考系会在同一时刻重算，位置不跳。
        vessel.UpdateSoi(system, simTime);

        Double3 vesselParent = vessel.Body.AbsolutePositionAt(simTime);
        var vesselLine = OrbitPolyline.FromOrbit(vessel.Orbit, segments: 240);
        var vesselOrbitColor = new float3(0.85f, 1.00f, 1.00f);

        for (int i = 0; i < vesselLine.Points.Length - 1; i++)
            EmitSegment(vesselParent + vesselLine.Points[i], vesselParent + vesselLine.Points[i + 1], vesselOrbitColor);

        Double3 vesselWorld = vessel.WorldPositionAt(simTime);
        if (Project(vesselWorld, camera, aspect, out var vesselNdc))
            EmitScreenMarker(vesselNdc, 6.0f, new float3(1.0f, 1.0f, 1.0f), withCross: true);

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

        DrawPanel(system, ref focus, vessel, simTime, timeScale, paused, warpIndex, warpRates);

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
        commandBuffer.BeginRenderPass(
            new VkRenderPassBeginInfo
            {
                RenderPass = renderPass,
                Framebuffer = framebuffers[imageIndex],
                RenderArea = new VkRect2D(extent),
                ClearValueCount = 1,
                ClearValues = &clearValue,
            },
            VkSubpassContents.Inline
        );

        if (count > 0)
        {
            commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
            commandBuffer.BindVertexBuffers(0, [vertexBuffer], [new ByteSize64(0)]);
            commandBuffer.Draw(count, 1, 0, 0);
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
/// 左上角面板：时间控制 + 天体列表 + 焦点天体的轨道要素。
/// 文字用英文——ImGui 默认字体只有 ASCII 字形，中文会渲染成方块。
/// </summary>
static void DrawPanel(
    StarSystem system,
    ref CelestialBody focus,
    Vessel vessel,
    double simTime,
    double timeScale,
    bool paused,
    int warpIndex,
    double[] warpRates)
{
    ImGui.SetNextWindowPos(new float2(12, 12), ImGuiCond.FirstUseEver);
    ImGui.SetNextWindowSize(new float2(350, 600), ImGuiCond.FirstUseEver);

    if (ImGui.Begin("TSP"u8))
    {
        ImGui.Text($"T+ {simTime / SecondsPerDay,10:F3} d");
        ImGui.Text($"warp  {FormatWarp(timeScale)}x  [{warpIndex + 1}/{warpRates.Length}]{(paused ? "  PAUSED" : "")}");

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
        ImGui.Text("Vessel"u8);
        ImGui.Text($"  {vessel.DisplayName}");
        ImGui.Text($"  SOI       {vessel.Body.DisplayName}");
        ImGui.Text($"  mass      {vessel.TotalMass,12:N0} kg");
        ImGui.Text($"  prop      {vessel.PropellantMass,12:N0} kg");
        ImGui.Text($"  dv        {vessel.DeltaVRemaining,12:N0} m/s");
        ImGui.Text($"  a         {vessel.Orbit.Elements.SemiMajorAxis / 1000.0,12:N0} km");
        ImGui.Text($"  e         {vessel.Orbit.Elements.Eccentricity,12:F5}");

        if (ImGui.Button("+100 m/s"u8))
        {
            try { vessel.DeltaVAlongPrograde(simTime, 100.0); }
            catch (InvalidOperationException) { /* 推进剂不足 */ }
        }
        ImGui.SameLine();
        if (ImGui.Button("-100 m/s"u8))
        {
            try { vessel.DeltaVAlongPrograde(simTime, -100.0); }
            catch (InvalidOperationException) { /* 推进剂不足 */ }
        }

        ImGui.Separator();
        ImGui.Text(", .  warp    /  pause"u8);
        ImGui.Text("Tab  cycle   drag  orbit"u8);
    }

    ImGui.End();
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

partial class Program
{
    /// <summary>禁用调用线程的输入法（idThread = 0 表示当前线程）。</summary>
    [DllImport("imm32.dll", SetLastError = true)]
    internal static extern bool ImmDisableIME(int idThread);
}
