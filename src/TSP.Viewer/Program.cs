using System;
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

// ─────────────────────────────────────────────────────────────
// TSP Viewer · 3D 线框轨道视图
//
// 目的：把 TSP.Core 算出来的轨道画出来，确认"数学 → 画面"这条链路通。
// 形态：一个窗口 + 一套最小 Vulkan 管线（line list），相机用 CPU 侧投影。
//
// 这不是渲染器，只是一根探针。等确认能画线，再往上加行星球体、飞船、ImGui。
// ─────────────────────────────────────────────────────────────

const double EarthMu = 3.986004418e14;
const int MaxVertices = 1 << 16;

if (!Glfw.Init())
{
    var errorCode = Glfw.GetError(out var errorMessage);
    throw new InvalidOperationException($"Failed to initialize GLFW: {errorCode}, {errorMessage}");
}

// GLFW 找不到 Brutal 自带的 Vulkan loader（libVulkanEx），先碰一下 Vulkan 让加载器就位。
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
        new GlfwWindow.CreateInfo { Title = "TSP Viewer — Orbit Wireframe", Size = new int2(960, 640) }
    );

    // ── 相机状态 ────────────────────────────────────────────
    double yaw = 0.7;
    double pitch = 0.45;
    double distance = 4.2e7;

    bool dragging = false;
    double lastX = 0.0, lastY = 0.0;

    window.OnKey += (handle, key, _, _, _) =>
    {
        if (key == GlfwKey.Escape) handle.ShouldClose = true;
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
            yaw -= (pos.X - lastX) * 0.008;
            pitch = Math.Clamp(pitch + (pos.Y - lastY) * 0.008, -1.4, 1.4);
        }
        lastX = pos.X;
        lastY = pos.Y;
    };

    window.OnScroll += (_, offset) =>
    {
        distance = Math.Clamp(distance * Math.Pow(1.12, -offset.Y), 1.0e6, 6.0e8);
    };

    // ── Vulkan 初始化（骨架取自 BRUTAL 的 DemoVulkan）──────────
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

    // ── 动态顶点缓冲：足够装下几条轨道 ──────────────────────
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

    // ── 着色器 ──────────────────────────────────────────────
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

    // ── 轨道数据 ────────────────────────────────────────────
    // 两条轨道，验证椭圆与双曲都能画出来。
    var elliptical = OrbitPolyline.FromOrbit(
        new Orbit(new OrbitalElements(1.2e7, 0.35, 0.30, 0.5, 0.8, 0.0), EarthMu),
        segments: 360
    );

    var hyperbolic = OrbitPolyline.FromOrbit(
        new Orbit(new OrbitalElements(-8.0e6, 1.4, 1.0, 2.2, 0.4, 0.0), EarthMu),
        segments: 240,
        hyperbolicCutoff: 8.0
    );

    // ── 主循环 ──────────────────────────────────────────────
    var scratch = new Vertex[MaxVertices];
    var aspect = extent.Width / (float)extent.Height;
    const double fovY = 1.0; // 约 57°

    while (!window.ShouldClose)
    {
        Glfw.PollEvents();

        // CPU 侧投影：世界坐标（米）→ NDC
        var camera = Camera.FromOrbit(yaw, pitch, distance, fovY);
        int count = 0;

        void EmitPolyline(OrbitPolyline line, float3 color)
        {
            var pts = line.Points;
            for (int i = 0; i < pts.Length - 1 && count + 1 < MaxVertices; i++)
            {
                if (!Project(pts[i], camera, aspect, out var a)) continue;
                if (!Project(pts[i + 1], camera, aspect, out var b)) continue;
                scratch[count++] = new Vertex(a, color);
                scratch[count++] = new Vertex(b, color);
            }
        }

        EmitPolyline(elliptical, new float3(0.35f, 0.85f, 1.0f));
        EmitPolyline(hyperbolic, new float3(1.0f, 0.55f, 0.20f));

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
            ClearValue = new VkClearColorValue { Float32 = new float4(0.02f, 0.03f, 0.06f, 1.0f) },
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
    // Vulkan 的 NDC y 轴朝下，所以这里取负。
    ndc = new float2((float)(x * inv / aspect), (float)(-y * inv));
    return true;
}

/// <summary>绕原点看中心天体的轨道相机。</summary>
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

    public static Camera FromOrbit(double yaw, double pitch, double distance, double fovY)
    {
        double cp = Math.Cos(pitch);
        double sp = Math.Sin(pitch);
        double cy = Math.Cos(yaw);
        double sy = Math.Sin(yaw);

        var eye = new Double3(distance * cp * sy, distance * sp, distance * cp * cy);
        var forward = (-eye).Normalized;
        var right = Double3.Cross(forward, Double3.UnitY).Normalized;
        var up = Double3.Cross(right, forward);

        return new Camera(eye, right, up, forward, 1.0 / Math.Tan(fovY * 0.5), distance * 1e-5);
    }
}

/// <summary>顶点：NDC 位置 + 颜色。字段顺序必须与着色器的 location 一致。</summary>
struct Vertex(float2 position, float3 color)
{
    public float2 Position = position;
    public float3 Color = color;

    public const int SizeInBytes = sizeof(float) * 5;
}
