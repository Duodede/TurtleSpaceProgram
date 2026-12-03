using Brutal;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace ProjectTurtle.Render;

/// <summary>
///     Bootstrap Vulkan renderer: instance, device, swapchain and a single dynamic-rendering pass that clears
///     the window and draws one triangle. Fixed-size window, one frame in flight, no swapchain rebuilds.
///     <para>
///         Everything here mirrors the proven flow in <c>Engine/BRUTAL/samples/Demo/DemoVulkan.cs</c>; keep the
///         calls in the same order when extending it, they are order-sensitive.
///     </para>
/// </summary>
public sealed class VulkanRenderer : IDisposable
{
    private readonly VmaAllocator _allocator;
    private readonly CommandBuffer _commandBuffer;
    private readonly VkCommandPool _commandPool;
    private readonly VkImageSubresourceRange _colorRange;
    private readonly DeviceEx _device;
    private readonly VkExtent2D _extent;
    private readonly VkFence _frameFence;
    private readonly VkFormat _format;
    private readonly VkSemaphore _imageAvailable;
    private readonly VkImage[] _images;
    private readonly VkImageView[] _imageViews;
    private readonly Instance _instance;
    private readonly VkPipeline _pipeline;
    private readonly VkPipelineLayout _pipelineLayout;
    private readonly Queue _queue;
    private readonly VkSemaphore[] _renderFinished;
    private readonly ShaderStages _shaderStages;
    private readonly VkSurfaceKHR _surface;
    private readonly VkSwapchainKHR _swapchain;
    private readonly VmaAllocation _vertexAllocation;
    private readonly VkBuffer _vertexBuffer;
    private bool _disposed;

    /// <summary>What was actually created, for the startup line. Cheaper than a debugger when something looks off.</summary>
    public string Summary { get; }

    public unsafe VulkanRenderer(GlfwWindow window)
    {
        // GLFW looks for a system Vulkan loader; Brutal ships its own (libVulkanEx), so touch it first.
        _ = Vulkan.GetInstanceProcAddr;

        var instanceExtensions = new HashSet<string>();
        VulkanHelpers.AddPlatformRequiredExtensions(instanceExtensions);
        var glfwExtensions = Glfw.GetRequiredInstanceExtensions(out var glfwExtensionCount);
        for (var i = 0; i < glfwExtensionCount; i++)
            instanceExtensions.Add(Utf8.GetString(glfwExtensions[i]));

        _instance = Vulkan.CreateInstance(
            new Instance.CreateInfo
            {
                // Dynamic rendering needs 1.3.
                AppInfo = new VkApplicationInfo { ApiVersion = (int)VulkanHelpers.Api.VERSION_1_3 },
                Flags = VulkanHelpers.GetPlatformRequiredInstanceCreateFlags(),
                EnabledExtensions = instanceExtensions,
                EnabledLayers = [],
            }
        );

        if (Glfw.CreateWindowSurface(_instance.VkHandle, window, out var surfaceHandle) != (int)VkResult.Success)
            throw new InvalidOperationException("Failed to create a Vulkan surface for the window");

        _surface = new VkSurfaceKHR((nint)surfaceHandle);

        // One queue draws and presents, so the device must have a family that does both.
        PhysicalDevice? physicalDevice = null;
        var queueFamily = -1;
        foreach (var candidate in _instance.PhysicalDevices)
        {
            var families = new VkQueueFamilyProperties[candidate.GetQueueFamilyProperties_Count()];
            candidate.GetQueueFamilyProperties_Write(families);

            for (var i = 0; i < families.Length && physicalDevice is null; i++)
            {
                if ((families[i].QueueFlags & VkQueueFlags.GraphicsBit) != 0 &&
                    candidate.GetSurfaceSupportKHR(i, _surface))
                {
                    physicalDevice = candidate;
                    queueFamily = i;
                }
            }
        }

        if (physicalDevice is null)
            throw new InvalidOperationException(
                "No Vulkan device has a queue family that can both draw and present to this window");

        var deviceExtensions = new HashSet<string>();
        VulkanHelpers.AddSwapchainExtensions(deviceExtensions);
        VulkanHelpers.AddMandatoryIfSupportedDeviceExtensions(deviceExtensions, physicalDevice);

        var priority = 1.0f;
        var vulkan13Features = new VkPhysicalDeviceVulkan13Features { DynamicRendering = true };

        _device = physicalDevice.CreateDevice(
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

        _queue = _device.GetQueue(queueFamily, 0);

        _allocator = _device.CreateVmaAllocator(
            new VmaAllocatorCreateInfo
            {
                Instance = _instance,
                PhysicalDevice = physicalDevice,
                Device = _device,
                VulkanApiVersion = (uint)VulkanHelpers.Api.VERSION_1_3,
            }
        );

        ReadOnlySpan<Vertex2D> vertices =
        [
            new(new float2(0.0f, -0.4f), new float3(0.9f, 0.5f, 0.2f)),
            new(new float2(0.4f, 0.4f), new float3(0.3f, 0.7f, 0.4f)),
            new(new float2(-0.4f, 0.4f), new float3(0.2f, 0.5f, 0.9f)),
        ];
        var verticesSize = ByteSize.Of(vertices);

        _allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = verticesSize, Usage = VkBufferUsageFlags.VertexBufferBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out _vertexBuffer,
            out _vertexAllocation,
            out var vertexAllocationInfo
        );

        vertices.CopyTo(new Span<Vertex2D>((void*)vertexAllocationInfo.PMappedData, vertices.Length));
        _allocator.FlushAllocation(_vertexAllocation, ByteSize.Zero, verticesSize);

        var capabilities = physicalDevice.GetSurfaceCapabilitiesKHR(_surface);
        var extent = capabilities.CurrentExtent;
        if (extent.Width == -1 && extent.Height == -1)
            extent = new VkExtent2D(
                Math.Clamp(window.FramebufferSize.X, capabilities.MinImageExtent.Width, capabilities.MaxImageExtent.Width),
                Math.Clamp(window.FramebufferSize.Y, capabilities.MinImageExtent.Height, capabilities.MaxImageExtent.Height)
            );

        _extent = extent;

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
            stackalloc VkSurfaceFormatKHR[physicalDevice.GetSurfaceFormatsKHR_Count(_surface)];
        physicalDevice.GetSurfaceFormatsKHR_Write(_surface, surfaceFormats);

        _format = surfaceFormats[0].Format;

        _swapchain = _device.CreateSwapchainKHR(
            new VkSwapchainCreateInfoKHR
            {
                Surface = _surface,
                MinImageCount = imageCount,
                ImageFormat = _format,
                ImageColorSpace = surfaceFormats[0].ColorSpace,
                ImageExtent = _extent,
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

        _images = new VkImage[_device.GetSwapchainImagesKHR_Count(_swapchain)];
        _device.GetSwapchainImagesKHR_Write(_swapchain, _images);

        _colorRange = new VkImageSubresourceRange
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            LevelCount = 1,
            LayerCount = 1,
        };

        _imageViews = new VkImageView[_images.Length];
        for (var i = 0; i < _images.Length; i++)
            _imageViews[i] = _device.CreateImageView(
                new VkImageViewCreateInfo
                {
                    Image = _images[i],
                    ViewType = VkImageViewType._2D,
                    Format = _format,
                    SubresourceRange = _colorRange,
                },
                null
            );

        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkShaderModule CompileShader(string glsl, ShaderKind kind)
        {
            using var spirv = compiler.Compile(Utf8.GetBytes(glsl), kind, "shader"u8, "main"u8, options);
            return ShaderModuleExtensions.FromSpirv(
                _device,
                new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
                null
            );
        }

        _shaderStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(CompileShader(ShaderSources.TriangleVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(CompileShader(ShaderSources.TriangleFragment, ShaderKind.FragmentShader)),
            ],
            null
        );

        var vertexInput = new VertexInput(1, 2).AddBindingWithAttributes<Vertex2D>(0, 0, VkVertexInputRate.Vertex);
        var viewport = new VkViewport
        {
            Width = _extent.Width,
            Height = _extent.Height,
            MaxDepth = 1,
        };
        var scissor = new VkRect2D(_extent);
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor,
        };
        var format = _format;
        var rendering = new VkPipelineRenderingCreateInfo { ColorAttachmentCount = 1, ColorAttachmentFormats = &format };

        _pipelineLayout = _device.CreatePipelineLayout([], [], null);
        _pipeline = _device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            new VkGraphicsPipelineCreateInfo
            {
                Next = &rendering,
                StageCount = _shaderStages.Count,
                Stages = _shaderStages,
                VertexInputState = vertexInput,
                InputAssemblyState = Presets.InputAssembly.TriangleList,
                ViewportState = &viewportState,
                RasterizationState = Presets.Rasterization.Fill.CullNone,
                MultisampleState = Presets.Multisample.None,
                ColorBlendState = Presets.BlendState.BlendNone,
                Layout = _pipelineLayout,
            },
            null
        );

        _commandPool = _device.CreateCommandPool(
            new VkCommandPoolCreateInfo
            {
                QueueFamilyIndex = queueFamily,
                Flags = VkCommandPoolCreateFlags.ResetCommandBufferBit,
            },
            null
        );

        _commandBuffer = _device.AllocateCommandBuffer(
            new VkCommandBufferAllocateInfo { CommandPool = _commandPool, Level = VkCommandBufferLevel.Primary }
        );

        _imageAvailable = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
        _renderFinished = new VkSemaphore[_images.Length];
        for (var i = 0; i < _renderFinished.Length; i++)
            _renderFinished[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);

        _frameFence = _device.CreateFence(VkFenceCreateFlags.SignaledBit, null);

        Summary = $"{_extent.Width}x{_extent.Height}, {_images.Length} swapchain images, {_format}, dynamic rendering";
    }

    /// <summary>Presents one frame. Returns the swapchain image index that was drawn.</summary>
    public unsafe int DrawFrame(in float4 clearColor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _device.WaitForFence(_frameFence, -1);
        _device.ResetFences([_frameFence]);

        // Fixed-size window: an out-of-date swapchain is a programming error here, not something to rebuild.
        _device.AcquireNextImageKHR(_swapchain, -1, _imageAvailable, VkFence.NullHandle, out var imageIndex);
        var image = _images[imageIndex];

        _commandBuffer.Reset();
        _commandBuffer.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);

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
            ImageView = _imageViews[imageIndex],
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = clearColor },
        };

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(_extent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
            }
        );

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _pipeline);
        _commandBuffer.BindVertexBuffers(0, [_vertexBuffer], [new ByteSize64(0)]);
        _commandBuffer.Draw(3, 1, 0, 0);
        _commandBuffer.EndRendering();

        TransitionImage(
            image,
            VkImageLayout.ColorAttachmentOptimal,
            VkImageLayout.PresentSrcKHR,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.BottomOfPipeBit,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkAccessFlags.None
        );

        _commandBuffer.End();

        var signalSemaphore = _renderFinished[imageIndex];
        _queue.Submit(
            [_imageAvailable],
            [VkPipelineStageFlags.ColorAttachmentOutputBit],
            [_commandBuffer],
            [signalSemaphore],
            _frameFence
        );

        var swapchain = _swapchain;
        _queue.PresentKHR(
            new VkPresentInfoKHR
            {
                WaitSemaphoreCount = 1,
                WaitSemaphores = &signalSemaphore,
                SwapchainCount = 1,
                Swapchains = &swapchain,
                ImageIndices = &imageIndex,
            }
        );

        return imageIndex;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        // Nothing above is IDisposable, so tear down once the GPU is idle, newest first.
        _device.WaitIdle();

        _allocator.DestroyBuffer(_vertexBuffer, _vertexAllocation);
        _device.DestroyVmaAllocator(_allocator);
        _device.DestroyFence(_frameFence, null);
        _device.DestroySemaphore(_imageAvailable, null);
        foreach (var semaphore in _renderFinished)
            _device.DestroySemaphore(semaphore, null);
        _device.DestroyCommandPool(_commandPool, null);
        _device.DestroyPipeline(_pipeline, null);
        _device.DestroyPipelineLayout(_pipelineLayout, null);
        foreach (var imageView in _imageViews)
            _device.DestroyImageView(imageView, null);
        _device.DestroySwapchainKHR(_swapchain, null);
        _instance.DestroySurfaceKHR(_surface, null);

        _shaderStages.Dispose();
        _device.Dispose();
        _instance.Dispose();
    }

    private unsafe void TransitionImage(
        VkImage image,
        VkImageLayout from,
        VkImageLayout to,
        VkPipelineStageFlags srcStage,
        VkPipelineStageFlags dstStage,
        VkAccessFlags srcAccess,
        VkAccessFlags dstAccess
    )
    {
        _commandBuffer.PipelineBarrier(
            srcStage,
            dstStage,
            VkDependencyFlags.None,
            [],
            [],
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
                    SubresourceRange = _colorRange,
                },
            ]
        );
    }
}