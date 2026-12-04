using System;
using System.Collections.Generic;
using Brutal;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using TSP.Core.Numerics;
using TSP.Core.Orbital;
using TSP.Core.World;

// ─────────────────────────────────────────────────────────────
// TSP Viewer · 星系线框视图
//
// 把 TSP.Core 的层级轨道系统画出来：恒星、行星、卫星各画球体线框，
// 每条轨道按父天体位置偏移后绘制。相机可绕任意天体旋转，支持时间推进。
//
// 快捷键：
//   1 / 2 / 3    聚焦 Aster / Chelonia / Testudo
//   Space        暂停 / 继续
//   - / =        时间倍率减半 / 加倍
//   左键拖动      旋转
//   滚轮          缩放
//   ESC           退出
// ─────────────────────────────────────────────────────────────

const int MaxVertices = 1 << 16;
const double TwoPi = Math.PI * 2.0;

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
    Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);
    Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_FALSE);

    using var window = Glfw.CreateWindow(
        new GlfwWindow.CreateInfo { Title = "TSP Viewer — Aster System", Size = new int2(1100, 720) }
    );

    // 窗口创建后主动抢焦点：否则键盘事件会全部落到别的窗口上，
    // 表现为"按什么都没反应"，而鼠标点击一次之后又诡异地恢复正常。
    Glfw.PInvoke.FocusWindow(window);

    // ── 星系与视角状态 ────────────────────────────────────────
    StarSystem system = AsterSystem.Create();
    CelestialBody focus = system.Require("chelonia");

    // 轨道面现在位于 XZ 平面（法线 +Y），所以这里用常规的斜俯视即可：
    // pitch 是相机在水平面之上的仰角，0.45 rad ≈ 26°，既能看到轨道的透视，又不至于压成一条线。
    double yaw = 0.6;
    double pitch = 0.45;
    double distance = SuggestedViewDistance(focus, system);

    double simTime = 0.0;
    double timeScale = 6.0 * 3600.0;   // 现实 1 秒 = 模拟 6 小时
    bool paused = false;
    double lastTime = Glfw.Time;
    double nextTitleUpdate = 0.0;
    string lastKey = "-";

    bool dragging = false;
    double lastX = 0.0, lastY = 0.0;

    void FocusOn(CelestialBody body)
    {
        focus = body;
        distance = SuggestedViewDistance(body, system);
    }

    window.OnKey += (handle, key, _, action, _) =>
    {
        if (action != GlfwKeyAction.Press) return;

        lastKey = key.ToString();

        switch (key)
        {
            case GlfwKey.Escape:
                handle.ShouldClose = true;
                break;
            case GlfwKey.Space:
                paused = !paused;
                break;
            case GlfwKey.Number1:
                FocusOn(system.Root);
                break;
            case GlfwKey.Number2:
                FocusOn(system.Require("chelonia"));
                break;
            case GlfwKey.Number3:
                FocusOn(system.Require("testudo"));
                break;
            case GlfwKey.Minus:
                timeScale = Math.Max(1.0, timeScale * 0.5);
                break;
            case GlfwKey.Equal:
                timeScale = Math.Min(3.0e8, timeScale * 2.0);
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
        if (dragging)
        {
            yaw -= (pos.X - lastX) * 0.006;
            pitch = Math.Clamp(pitch + (pos.Y - lastY) * 0.006, -1.45, 1.45);
        }
        lastX = pos.X;
        lastY = pos.Y;
    };

    window.OnScroll += (_, offset) =>
    {
        distance = Math.Clamp(distance * Math.Pow(1.15, -offset.Y), 1.0e5, 3.0e12);
    };

    // ── 预计算：轨道折线与球体线框 ────────────────────────────
    var orbitLines = new List<(CelestialBody Body, OrbitPolyline Line, float3 Color)>();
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
        orbitLines.Add((body, OrbitPolyline.FromOrbit(orbit, segments: 360), palette[paletteIndex % palette.Length]));
        paletteIndex++;
    }

    var sphereSegments = BuildSphereWireframe(meridians: 10, parallels: 6, segments: 18);

    // 星空：单位球上的随机方向。渲染时放在相机前方极远处，
    // 于是它只随相机旋转、不随相机平移，得到"无穷远"的观感。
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
    var vulkan13Features = new VkPhysicalDeviceVulkan13Features { DynamicRendering = true };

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
            Next = &vulkan13Features,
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
    var rendering = new VkPipelineRenderingCreateInfo { ColorAttachmentCount = 1, ColorAttachmentFormats = &format };

    var pipelineLayout = device.CreatePipelineLayout([], [], null);
    var pipeline = device.CreateGraphicsPipeline(
        VkPipelineCache.NullHandle,
        new VkGraphicsPipelineCreateInfo
        {
            Next = &rendering,
            StageCount = shaderStages.Count,
            Stages = shaderStages,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.LineList,
            ViewportState = &viewportState,
            RasterizationState = Presets.Rasterization.Fill.CullNone,
            MultisampleState = Presets.Multisample.None,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = pipelineLayout,
        },
        null
    );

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

    void TransitionImage(
        VkImage image,
        VkImageLayout from,
        VkImageLayout to,
        VkPipelineStageFlags srcStage,
        VkPipelineStageFlags dstStage,
        VkAccessFlags srcAccess,
        VkAccessFlags dstAccess
    )
    {
        commandBuffer.PipelineBarrier(
            srcStage, dstStage, VkDependencyFlags.None, [], [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = srcAccess,
                    DstAccessMask = dstAccess,
                    OldLayout = from,
                    NewLayout = to,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = image,
                    SubresourceRange = colorRange,
                },
            ]
        );
    }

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

        // 标题栏兼作调试读数：能直接看到时间、焦点、倍率，以及最近一次按键是否被收到。
        // 键盘没有反馈时，这一行是判断"事件到底有没有进来"最快的手段。
        if (now >= nextTitleUpdate)
        {
            nextTitleUpdate = now + 0.2;
            window.Title =
                $"TSP | t={simTime / 86400.0:F1}d | focus={focus.Id} | x{timeScale / 3600.0:F1}h"
                + (paused ? " | PAUSED" : string.Empty)
                + $" | key={lastKey}";
        }

        Double3 focusPosition = focus.AbsolutePositionAt(simTime);
        var camera = Camera.FromOrbit(focusPosition, yaw, pitch, distance, fovY);
        int count = 0;

        void EmitSegment(Double3 a, Double3 b, float3 color)
        {
            if (count + 1 >= MaxVertices) return;
            if (!Project(a, camera, aspect, out var pa)) return;
            if (!Project(b, camera, aspect, out var pb)) return;
            scratch[count++] = new Vertex(pa, color);
            scratch[count++] = new Vertex(pb, color);
        }

        void EmitNdc(float x, float y, float3 color)
        {
            if (count >= MaxVertices) return;
            scratch[count++] = new Vertex(new float2(x, y), color);
        }

        /// <summary>
        /// 屏幕空间的圆形标记 + 十字。用于"球体投影后小于 5 像素"的天体，
        /// 直接画十字会看不出是个球，加一圈轮廓就和地图模式里的行星图标接近了。
        /// </summary>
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

        // 星空
        double skyDistance = distance * 200.0;
        foreach (var (starA, starB) in stars)
            EmitSegment(camera.Eye + starA * skyDistance, camera.Eye + starB * skyDistance, new float3(0.42f, 0.45f, 0.55f));

        // 天体：屏幕半径足够大就画球体线框，否则退化为固定尺寸十字。
        // 没有这一步，焦点切到行星时球只有一两个像素，"看不见球"和"看不见卫星轨道"只能二选一。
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

        // 轨道：相对父天体的点列 + 父天体绝对位置
        foreach (var (body, line, color) in orbitLines)
        {
            Double3 offset = body.Parent!.AbsolutePositionAt(simTime);
            Double3[] points = line.Points;

            for (int i = 0; i < points.Length - 1; i++)
                EmitSegment(offset + points[i], offset + points[i + 1], color);
        }

        if (count > 0)
        {
            fixed (Vertex* src = scratch)
            {
                Buffer.MemoryCopy(src, mappedVertices, vertexCapacityBytes, (long)count * Vertex.SizeInBytes);
            }
        }

        device.WaitForFence(frameFence, -1);
        device.ResetFences([frameFence]);

        device.AcquireNextImageKHR(swapchain, -1, imageAvailable, VkFence.NullHandle, out var imageIndex);
        var image = images[imageIndex];

        commandBuffer.Reset();
        commandBuffer.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);

        TransitionImage(
            image,
            VkImageLayout.Undefined,
            VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkAccessFlags.None,
            VkAccessFlags.ColorAttachmentWriteBit
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = imageViews[imageIndex],
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0.015f, 0.02f, 0.045f, 1.0f) },
        };

        commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(extent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
            }
        );

        if (count > 0)
        {
            commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
            commandBuffer.BindVertexBuffers(0, [vertexBuffer], [new ByteSize64(0)]);
            commandBuffer.Draw(count, 1, 0, 0);
        }

        commandBuffer.EndRendering();

        TransitionImage(
            image,
            VkImageLayout.ColorAttachmentOptimal,
            VkImageLayout.PresentSrcKHR,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.BottomOfPipeBit,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkAccessFlags.None
        );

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
    foreach (var imageView in imageViews)
        device.DestroyImageView(imageView, null);
    device.DestroySwapchainKHR(swapchain, null);
    instance.DestroySurfaceKHR(surface, null);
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

/// <summary>单位球上的经纬线框，返回成对的单位方向向量，渲染时再乘半径。</summary>
static (Double3 A, Double3 B)[] BuildSphereWireframe(int meridians, int parallels, int segments)
{
    var list = new List<(Double3, Double3)>();

    // 经线：从南极到北极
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

    // 纬线：避开两极，那里所有经线重合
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
        // 球面均匀采样：z 均匀 + 方位角均匀，避免两极堆积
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
