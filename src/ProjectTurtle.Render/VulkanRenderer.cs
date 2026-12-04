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
///     Forward renderer: a shadow pass into a depth map, then a metallic-roughness PBR pass with depth
///     testing, both through dynamic rendering. Fixed-size window, one frame in flight, no swapchain rebuilds.
///     <para>
///         The Vulkan call order mirrors <c>Engine/BRUTAL/samples/Demo/DemoVulkan.cs</c>; that order is
///         load-bearing, so extend this file by copying its patterns rather than inventing new ones.
///     </para>
/// </summary>
public sealed class VulkanRenderer : IDisposable
{
    private const int ShadowMapSize = 2048;

    /// <summary>Fixed size of the material texture descriptor array; -1 in a material means "no map".</summary>
    public const int MaxTextures = 16;

    private readonly VmaAllocator _allocator;
    private readonly CommandBuffer _commandBuffer;
    private readonly VkCommandPool _commandPool;
    private readonly VkImageSubresourceRange _colorRange;
    private readonly ImageEx _depthImage;
    private readonly ImageViewEx _depthView;
    private readonly DeviceEx _device;
    private readonly DescriptorPoolEx _descriptorPool;
    private readonly VkDescriptorSet _descriptorSet;
    private readonly VkExtent2D _extent;
    private readonly VkFence _frameFence;
    private readonly VmaAllocation _frameUniformAllocation;
    private readonly VkBuffer _frameUniformBuffer;
    private readonly VkFormat _format;
    private readonly VkSemaphore _imageAvailable;
    private readonly VkImage[] _images;
    private readonly VkImageView[] _imageViews;
    private readonly Instance _instance;
    private readonly GpuMesh[] _meshes;
    private readonly VkPipeline _pbrPipeline;
    private readonly VkPipelineLayout _pipelineLayout;
    private readonly Queue _queue;
    private readonly VkSemaphore[] _renderFinished;
    private readonly VkDescriptorSetLayout _setLayout;
    private readonly ImageEx _shadowImage;
    private readonly VkSampler _shadowSampler;
    private readonly ImageViewEx _shadowView;
    private readonly VkPipeline _shadowPipeline;
    private readonly GpuTexture[] _textures;
    private readonly int _textureCount;
    private readonly int _queueFamily;
    private readonly bool _supportsAnisotropy;
    private readonly GpuTexture _brdfLut;
    private readonly GpuTexture _irradianceMap;
    private readonly GpuTexture _prefilteredMap;
    private readonly ShaderStages _pbrStages;
    private readonly ShaderStages _shadowStages;
    private readonly VkSurfaceKHR _surface;
    private readonly VkSwapchainKHR _swapchain;
    private bool _disposed;

    /// <summary>What was actually created, printed at startup. Cheaper than a debugger when something looks off.</summary>
    public string Summary { get; }

    public unsafe VulkanRenderer(GlfwWindow window, MeshData[] meshes, TextureSource[] textures)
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
                AppInfo = new VkApplicationInfo { ApiVersion = (int)VulkanHelpers.Api.VERSION_1_3 },
                Flags = VulkanHelpers.GetPlatformRequiredInstanceCreateFlags(),
                EnabledExtensions = instanceExtensions,
                EnabledLayers = [],
            }
        );

        if (Glfw.CreateWindowSurface(_instance.VkHandle, window, out var surfaceHandle) != (int)VkResult.Success)
            throw new InvalidOperationException("Failed to create a Vulkan surface for the window");

        _surface = new VkSurfaceKHR((nint)surfaceHandle);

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

        var supportedFeatures = physicalDevice.GetFeatures();
        var enabledFeatures = supportedFeatures;
        enabledFeatures.SamplerAnisotropy = supportedFeatures.SamplerAnisotropy;
        _supportsAnisotropy = supportedFeatures.SamplerAnisotropy;

        var priority = 1.0f;
        var vulkan13Features = new VkPhysicalDeviceVulkan13Features { DynamicRendering = true };

        _device = physicalDevice.CreateDevice(
            new DeviceEx.CreateInfo
            {
                Extensions = deviceExtensions,
                Features = &enabledFeatures,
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

        _queueFamily = queueFamily;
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

        // Swapchain.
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

        // Depth attachment for the main pass, and the shadow map the PBR shader samples.
        _depthImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "main-depth",
                ImageType = VkImageType._2D,
                ImageFormat = VkFormat.D32SFloat,
                ImageExtent = new VkExtent3D(_extent.Width, _extent.Height, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _depthView = _depthImage.CreateImageView(
            VkImageViewType._2D,
            _depthImage.GetFullRange(VkImageAspectFlags.DepthBit),
            null
        );

        _shadowImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "shadow-map",
                ImageType = VkImageType._2D,
                ImageFormat = VkFormat.D32SFloat,
                ImageExtent = new VkExtent3D(ShadowMapSize, ShadowMapSize, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _shadowView = _shadowImage.CreateImageView(
            VkImageViewType._2D,
            _shadowImage.GetFullRange(VkImageAspectFlags.DepthBit),
            null
        );

        _shadowSampler = _device.CreateSampler(
            new VkSamplerCreateInfo
            {
                MagFilter = VkFilter.Nearest,
                MinFilter = VkFilter.Nearest,
                MipmapMode = VkSamplerMipmapMode.Nearest,
                AddressModeU = VkSamplerAddressMode.ClampToEdge,
                AddressModeV = VkSamplerAddressMode.ClampToEdge,
                AddressModeW = VkSamplerAddressMode.ClampToEdge,
                MaxLod = 1,
            },
            null
        );

        _textures = new GpuTexture[MaxTextures];
        if (textures.Length == 0)
        {
            // The descriptor array must be fully populated, so seed an empty table with white.
            _textures[0] = CreateSolidTexture(new byte[] { 255, 255, 255, 255 });
        }
        else
        {
            for (var i = 0; i < MaxTextures && i < textures.Length; i++)
                _textures[i] = UploadPixels(
                    textures[i],
                    textures[i].Srgb ? VkFormat.R8G8B8A8SRGB : VkFormat.R8G8B8A8UNorm
                );
        }

        var ibl = IblMaps.Create();
        _irradianceMap = UploadPixels(ibl.Irradiance, VkFormat.R8G8B8A8SRGB);
        _prefilteredMap = UploadPixels(ibl.Prefiltered, VkFormat.R8G8B8A8SRGB);
        _brdfLut = UploadPixels(ibl.BrdfLut, VkFormat.R8G8B8A8UNorm);

        // Unused slots alias the first texture so the array is fully populated; only dispose the originals.
        _textureCount = Math.Min(Math.Max(textures.Length, 1), MaxTextures);
        for (var i = _textureCount; i < MaxTextures; i++)
            _textures[i] = _textures[0];

        // Frame uniforms: a small host-visible buffer that is rewritten every frame.
        _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of<FrameUniforms>(),
                Usage = VkBufferUsageFlags.UniformBufferBit,
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out _frameUniformBuffer,
            out _frameUniformAllocation,
            out var frameAllocationInfo
        );
        _frameUniformMapped = frameAllocationInfo.PMappedData;

        // Meshes.
        _meshes = new GpuMesh[meshes.Length];
        for (var i = 0; i < meshes.Length; i++)
            _meshes[i] = CreateMesh(meshes[i]);

        // Descriptors: frame uniforms + shadow map.
        var bindings = new VkDescriptorSetLayoutBinding[6];
        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = VkDescriptorType.UniformBuffer,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
        };
        bindings[1] = new VkDescriptorSetLayoutBinding
        {
            Binding = 1,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        bindings[2] = new VkDescriptorSetLayoutBinding
        {
            Binding = 2,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = MaxTextures,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        for (var i = 3; i < 6; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit,
            };
        }

        var setLayoutEx = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = bindings },
            null
        );
        _setLayout = setLayoutEx.Handle;

        Span<VkDescriptorPoolSize> poolSizes =
        [
            new() { Type = VkDescriptorType.UniformBuffer, DescriptorCount = 1 },
            new() { Type = VkDescriptorType.CombinedImageSampler, DescriptorCount = 4 + MaxTextures },
        ];
        _descriptorPool = _device.CreateDescriptorPool(
            new DescriptorPoolEx.CreateInfo { MaxSets = 1, PoolSizes = poolSizes },
            null
        );
        _descriptorSet = _device.AllocateDescriptorSet(_descriptorPool, setLayoutEx);

        var bufferInfo = new VkDescriptorBufferInfo
        {
            Buffer = _frameUniformBuffer,
            Offset = new ByteSize64(0),
            Range = ByteSize.Of<FrameUniforms>(),
        };
        var imageInfo = new VkDescriptorImageInfo
        {
            Sampler = _shadowSampler,
            ImageView = _shadowView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var textureInfos = new VkDescriptorImageInfo[MaxTextures];
        for (var i = 0; i < MaxTextures; i++)
            textureInfos[i] = new VkDescriptorImageInfo
            {
                Sampler = _textures[i].Sampler,
                ImageView = _textures[i].View.VkImageView,
                ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
            };

        var irradianceInfo = new VkDescriptorImageInfo
        {
            Sampler = _irradianceMap.Sampler,
            ImageView = _irradianceMap.View.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };
        var prefilteredInfo = new VkDescriptorImageInfo
        {
            Sampler = _prefilteredMap.Sampler,
            ImageView = _prefilteredMap.View.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };
        var brdfInfo = new VkDescriptorImageInfo
        {
            Sampler = _brdfLut.Sampler,
            ImageView = _brdfLut.View.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        Span<VkWriteDescriptorSet> writes =
        [
            new()
            {
                DstSet = _descriptorSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.UniformBuffer,
                BufferInfo = (VkDescriptorBufferInfo*)&bufferInfo,
            },
            new()
            {
                DstSet = _descriptorSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&imageInfo,
            },
            default, // filled below, once the texture array is pinned
            default,
            default,
            default,
        ];

        fixed (VkDescriptorImageInfo* textureInfoPtr = textureInfos)
        {
            writes[2] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 2,
                DescriptorCount = MaxTextures,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = textureInfoPtr,
            };

            writes[3] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 3,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&irradianceInfo,
            };

            writes[4] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 4,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&prefilteredInfo,
            };

            writes[5] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 5,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&brdfInfo,
            };

            _device.UpdateDescriptorSets(writes, []);
        }

        // Shaders.
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkShaderModule Compile(string glsl, ShaderKind kind)
        {
            using var spirv = compiler.Compile(Utf8.GetBytes(glsl), kind, "shader"u8, "main"u8, options);
            return ShaderModuleExtensions.FromSpirv(
                _device,
                new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
                null
            );
        }

        _pbrStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.PbrVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.PbrFragment, ShaderKind.FragmentShader)),
            ],
            null
        );

        _shadowStages = new ShaderStages(
            _device,
            [Presets.ShaderStage.Vertex(Compile(ShaderSources.ShadowVertex, ShaderKind.VertexShader))],
            null
        );

        // One pipeline layout for both passes: same descriptors, same push constants.
        var pushRange = new VkPushConstantRange
        {
            StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            Offset = new ByteSize32(0),
            Size = new ByteSize32((uint)ByteSize.Of<ObjectConstants>().Bytes),
        };
        var setLayoutHandle = _setLayout;
        _pipelineLayout = _device.CreatePipelineLayout([setLayoutHandle], [pushRange], null);

        var vertexInput = new VertexInput(1, 3).AddBindingWithAttributes<MeshVertex>(0, 0, VkVertexInputRate.Vertex);

        var viewport = new VkViewport { Width = _extent.Width, Height = _extent.Height, MaxDepth = 1 };
        var scissor = new VkRect2D(_extent);
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor,
        };

        var colorFormat = _format;
        var pbrRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &colorFormat,
            DepthAttachmentFormat = VkFormat.D32SFloat,
        };
        var shadowViewport = new VkViewport { Width = ShadowMapSize, Height = ShadowMapSize, MaxDepth = 1 };
        var shadowScissor = new VkRect2D(new VkExtent2D(ShadowMapSize, ShadowMapSize));
        var shadowViewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &shadowViewport,
            ScissorCount = 1,
            Scissors = &shadowScissor,
        };

        var shadowRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 0,
            DepthAttachmentFormat = VkFormat.D32SFloat,
        };

        var depthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = true,
            DepthWriteEnable = true,
            DepthCompareOp = VkCompareOp.LessOrEqual,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };

        var mainRaster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.BackBit,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1,
        };

        // Shadow pass: front-face culling plus a constant bias keeps the acne off the receiver.
        var shadowRaster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.FrontBit,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1,
            DepthBiasEnable = true,
            DepthBiasConstantFactor = 1.25f,
            DepthBiasSlopeFactor = 1.75f,
        };

        var pbrInfo = new VkGraphicsPipelineCreateInfo
        {
            Next = &pbrRendering,
            StageCount = _pbrStages.Count,
            Stages = _pbrStages,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = &mainRaster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &depthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = _pipelineLayout,
        };
        _pbrPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, pbrInfo, null);

        var shadowInfo = new VkGraphicsPipelineCreateInfo
        {
            Next = &shadowRendering,
            StageCount = _shadowStages.Count,
            Stages = _shadowStages,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &shadowViewportState,
            RasterizationState = &shadowRaster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &depthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = _pipelineLayout,
        };
        _shadowPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, shadowInfo, null);

        // Commands and synchronisation.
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

        Summary =
            $"{_extent.Width}x{_extent.Height}, {_images.Length} swapchain images, {_format}, "
            + $"PBR + {ShadowMapSize}px shadow map, "
            + (_supportsAnisotropy ? "8x anisotropic sampling" : "no anisotropic sampling")
            + ", dynamic rendering";
    }

    private unsafe void* _frameUniformMapped;

    /// <summary>Draws one frame of <paramref name="scene" /> and presents it.</summary>
    public unsafe void DrawFrame(Scene scene)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var aspect = (float)_extent.Width / _extent.Height;

        // Shadow caster: the first directional light, or none. Its frustum is an orthographic box around the origin.
        var caster = scene.ShadowCaster;
        var radius = scene.ShadowRadius;
        var lightViewProjection = float4x4.Identity;
        var shadowStrength = 0.0f;

        if (caster is { } shadowLight)
        {
            var lightDirection = float3.Normalize(shadowLight.Direction);
            var eye = -(lightDirection * (radius * 2.0f));
            var lightView = float4x4.CreateLookTo(eye, lightDirection, new float3(0, 1, 0));
            var lightProjection = float4x4.CreateOrthographicOffCenter(
                -radius,
                radius,
                -radius,
                radius,
                0.1f,
                radius * 4.0f
            );

            lightViewProjection = lightView * lightProjection;
            shadowStrength = scene.ShadowStrength;
        }

        var uniforms = new FrameUniforms
        {
            ViewProjection = scene.Camera.ViewProjection(aspect),
            LightViewProjection = lightViewProjection,
            CameraPosition = new float4(scene.Camera.Position, 1),
            ShadowParams = new float4(1.0f / ShadowMapSize, shadowStrength, 0.0008f, 0),
            Ambient = new float4(scene.Ambient, 0),
            LightCount = new float4(Math.Min(scene.Lights.Length, Scene.MaxLights), 0, 0, 0),
        };

        var lightCount = Math.Min(scene.Lights.Length, Scene.MaxLights);
        for (var i = 0; i < lightCount; i++)
        {
            var light = scene.Lights[i];
            uniforms.Lights[(i * 12) + 0] = light.Position.X;
            uniforms.Lights[(i * 12) + 1] = light.Position.Y;
            uniforms.Lights[(i * 12) + 2] = light.Position.Z;
            uniforms.Lights[(i * 12) + 3] = (float)light.Type;
            uniforms.Lights[(i * 12) + 4] = light.Direction.X;
            uniforms.Lights[(i * 12) + 5] = light.Direction.Y;
            uniforms.Lights[(i * 12) + 6] = light.Direction.Z;
            uniforms.Lights[(i * 12) + 7] = light.Range;
            uniforms.Lights[(i * 12) + 8] = light.Color.X;
            uniforms.Lights[(i * 12) + 9] = light.Color.Y;
            uniforms.Lights[(i * 12) + 10] = light.Color.Z;
            uniforms.Lights[(i * 12) + 11] = light.Intensity;
        }
        *((FrameUniforms*)_frameUniformMapped) = uniforms;
        _allocator.FlushAllocation(_frameUniformAllocation, ByteSize.Zero, ByteSize.Of<FrameUniforms>());

        _device.WaitForFence(_frameFence, -1);
        _device.ResetFences([_frameFence]);
        _device.AcquireNextImageKHR(_swapchain, -1, _imageAvailable, VkFence.NullHandle, out var imageIndex);

        var swapchainImage = _images[imageIndex];
        _commandBuffer.Reset();
        _commandBuffer.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);

        RecordShadowPass(scene);
        RecordPbrPass(scene, swapchainImage, imageIndex);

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
    }

    private unsafe void RecordShadowPass(Scene scene)
    {
        var shadowImage = _shadowImage.VkImage;
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.EarlyFragmentTestsBit,
            VkPipelineStageFlags.EarlyFragmentTestsBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.None,
                    DstAccessMask = VkAccessFlags.DepthStencilAttachmentWriteBit,
                    OldLayout = VkImageLayout.Undefined,
                    NewLayout = VkImageLayout.DepthAttachmentOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = shadowImage,
                    SubresourceRange = _shadowImage.GetFullRange(VkImageAspectFlags.DepthBit),
                },
            ]
        );

        var depthAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _shadowView.VkImageView,
            ImageLayout = VkImageLayout.DepthAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearDepthStencilValue { Depth = 1.0f },
        };

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(new VkExtent2D(ShadowMapSize, ShadowMapSize)),
                LayerCount = 1,
                ColorAttachmentCount = 0,
                DepthAttachment = &depthAttachment,
            }
        );

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _shadowPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);

        foreach (var sceneObject in scene.Objects)
        {
            var push = new ObjectConstants
            {
                Model = sceneObject.Model,
                BaseColor = sceneObject.Material.BaseColor,
                Emissive = sceneObject.Material.Emissive,
                Metallic = sceneObject.Material.Metallic,
                Roughness = sceneObject.Material.Roughness,
                BaseColorTexture = sceneObject.Material.BaseColorTexture,
                MetallicRoughnessTexture = sceneObject.Material.MetallicRoughnessTexture,
            };

            _commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.VertexBit,
                new ByteSize(0),
                push
            );

            BindMesh(sceneObject.MeshIndex);
            _commandBuffer.DrawIndexed(_meshes[sceneObject.MeshIndex].IndexCount, 1, 0, 0, 0);
        }

        _commandBuffer.EndRendering();

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.EarlyFragmentTestsBit,
            VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.DepthStencilAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.DepthAttachmentOptimal,
                    NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = shadowImage,
                    SubresourceRange = _shadowImage.GetFullRange(VkImageAspectFlags.DepthBit),
                },
            ]
        );
    }

    private unsafe void RecordPbrPass(Scene scene, VkImage swapchainImage, int imageIndex)
    {
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.None,
                    DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    OldLayout = VkImageLayout.Undefined,
                    NewLayout = VkImageLayout.ColorAttachmentOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = swapchainImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );

        var depthImage = _depthImage.VkImage;
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.EarlyFragmentTestsBit,
            VkPipelineStageFlags.EarlyFragmentTestsBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.None,
                    DstAccessMask = VkAccessFlags.DepthStencilAttachmentWriteBit,
                    OldLayout = VkImageLayout.Undefined,
                    NewLayout = VkImageLayout.DepthAttachmentOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = depthImage,
                    SubresourceRange = _depthImage.GetFullRange(VkImageAspectFlags.DepthBit),
                },
            ]
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _imageViews[imageIndex],
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0.04f, 0.06f, 0.10f, 1.0f) },
        };

        var depthAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _depthView.VkImageView,
            ImageLayout = VkImageLayout.DepthAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.DontCare,
            ClearValue = new VkClearDepthStencilValue { Depth = 1.0f },
        };

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(_extent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
                DepthAttachment = &depthAttachment,
            }
        );

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _pbrPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);

        foreach (var sceneObject in scene.Objects)
        {
            var push = new ObjectConstants
            {
                Model = sceneObject.Model,
                BaseColor = sceneObject.Material.BaseColor,
                Emissive = sceneObject.Material.Emissive,
                Metallic = sceneObject.Material.Metallic,
                Roughness = sceneObject.Material.Roughness,
                BaseColorTexture = sceneObject.Material.BaseColorTexture,
                MetallicRoughnessTexture = sceneObject.Material.MetallicRoughnessTexture,
            };

            _commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                new ByteSize(0),
                push
            );

            BindMesh(sceneObject.MeshIndex);
            _commandBuffer.DrawIndexed(_meshes[sceneObject.MeshIndex].IndexCount, 1, 0, 0, 0);
        }

        _commandBuffer.EndRendering();

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.BottomOfPipeBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.None,
                    OldLayout = VkImageLayout.ColorAttachmentOptimal,
                    NewLayout = VkImageLayout.PresentSrcKHR,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = swapchainImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );
    }

    private void BindMesh(int meshIndex)
    {
        var mesh = _meshes[meshIndex];
        _commandBuffer.BindVertexBuffers(0, [mesh.VertexBuffer], [new ByteSize64(0)]);
        _commandBuffer.BindIndexBuffer(mesh.IndexBuffer, new ByteSize64(0), VkIndexType.UInt32);
    }

    private unsafe GpuMesh CreateMesh(MeshData data)
    {
        var vertexBytes = ByteSize.Of(data.Vertices);
        var indexBytes = ByteSize.Of(data.Indices);

        _allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = vertexBytes, Usage = VkBufferUsageFlags.VertexBufferBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out var vertexBuffer,
            out var vertexAllocation,
            out var vertexInfo
        );

        data.Vertices.AsSpan().CopyTo(new Span<MeshVertex>((void*)vertexInfo.PMappedData, data.Vertices.Length));
        _allocator.FlushAllocation(vertexAllocation, ByteSize.Zero, vertexBytes);

        _allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = indexBytes, Usage = VkBufferUsageFlags.IndexBufferBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out var indexBuffer,
            out var indexAllocation,
            out var indexInfo
        );

        data.Indices.AsSpan().CopyTo(new Span<uint>((void*)indexInfo.PMappedData, data.Indices.Length));
        _allocator.FlushAllocation(indexAllocation, ByteSize.Zero, indexBytes);

        return new GpuMesh(vertexBuffer, vertexAllocation, indexBuffer, indexAllocation, data.Indices.Length);
    }

    private GpuTexture CreateSolidTexture(byte[] rgba, bool srgb = true) =>
        UploadPixels(
            rgba,
            1,
            1,
            srgb ? VkFormat.R8G8B8A8SRGB : VkFormat.R8G8B8A8UNorm,
            "solid",
            TextureSampler.Default
        );

    /// <summary>
    ///     Creates a mipmapped image, uploads every level through one staging buffer, and leaves it
    ///     shader-readable. Mips are box-filtered on the CPU: simple, deterministic, and good enough until
    ///     textures get large enough that the load cost matters.
    /// </summary>
    private unsafe GpuTexture UploadPixels(TextureSource source, VkFormat format) =>
        UploadLevels(BuildLevels(source), format, source.Name, source.Sampler);

    private static MipLevel[] BuildLevels(TextureSource source)
    {
        if (source.Mips is not { Length: > 0 } mips)
            return BuildMipChain(source.Rgba, source.Width, source.Height);

        var levels = new MipLevel[mips.Length + 1];
        levels[0] = new MipLevel(source.Rgba, source.Width, source.Height);
        for (var i = 0; i < mips.Length; i++)
            levels[i + 1] = new MipLevel(mips[i].Rgba, mips[i].Width, mips[i].Height);

        return levels;
    }

    private unsafe GpuTexture UploadPixels(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        VkFormat format,
        string name,
        in TextureSampler sampler
    ) => UploadLevels(BuildMipChain(pixels, width, height), format, name, sampler);

    private unsafe GpuTexture UploadLevels(MipLevel[] levels, VkFormat format, string name, in TextureSampler sampler)
    {
        var gpuImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = name,
                ImageType = VkImageType._2D,
                ImageFormat = format,
                ImageExtent = new VkExtent3D(levels[0].Width, levels[0].Height, 1),
                ImageMipLevels = levels.Length,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.SampledBit | VkImageUsageFlags.TransferDstBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );

        var totalBytes = 0;
        foreach (var level in levels)
            totalBytes += level.Pixels.Length;

        var byteSize = ByteSize.Of(totalBytes);
        _allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = byteSize, Usage = VkBufferUsageFlags.TransferSrcBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out var stagingBuffer,
            out var stagingAllocation,
            out var stagingInfo
        );

        var staging = new Span<byte>((void*)stagingInfo.PMappedData, totalBytes);
        var regions = new VkBufferImageCopy[levels.Length];
        var offset = 0;
        for (var i = 0; i < levels.Length; i++)
        {
            levels[i].Pixels.CopyTo(staging[offset..]);
            regions[i] = new VkBufferImageCopy
            {
                BufferOffset = new ByteSize64((ulong)offset),
                ImageSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = VkImageAspectFlags.ColorBit,
                    MipLevel = i,
                    BaseArrayLayer = 0,
                    LayerCount = 1,
                },
                ImageOffset = new VkOffset3D(0, 0, 0),
                ImageExtent = new VkExtent3D(levels[i].Width, levels[i].Height, 1),
            };

            offset += levels[i].Pixels.Length;
        }

        _allocator.FlushAllocation(stagingAllocation, ByteSize.Zero, byteSize);

        var pool = _device.CreateCommandPool(
            new VkCommandPoolCreateInfo { QueueFamilyIndex = _queueFamily, Flags = VkCommandPoolCreateFlags.TransientBit },
            null
        );
        var commands = _device.AllocateCommandBuffer(
            new VkCommandBufferAllocateInfo { CommandPool = pool, Level = VkCommandBufferLevel.Primary }
        );

        commands.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);

        var fullRange = gpuImage.GetFullRange(VkImageAspectFlags.ColorBit);
        commands.PipelineBarrier(
            VkPipelineStageFlags.TopOfPipeBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.None,
                    DstAccessMask = VkAccessFlags.TransferWriteBit,
                    OldLayout = VkImageLayout.Undefined,
                    NewLayout = VkImageLayout.TransferDstOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = gpuImage.VkImage,
                    SubresourceRange = fullRange,
                },
            ]
        );

        commands.CopyBufferToImage(stagingBuffer, gpuImage.VkImage, VkImageLayout.TransferDstOptimal, regions);

        commands.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.TransferWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.TransferDstOptimal,
                    NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = gpuImage.VkImage,
                    SubresourceRange = fullRange,
                },
            ]
        );

        commands.End();

        _queue.Submit([], [], [commands], [], VkFence.NullHandle);
        _device.WaitIdle();

        _device.DestroyCommandPool(pool, null);
        _allocator.DestroyBuffer(stagingBuffer, stagingAllocation);

        var view = gpuImage.CreateImageView(VkImageViewType._2D, fullRange, null);
        return new GpuTexture(gpuImage, view, CreateSampler(sampler));
    }

    private VkSampler CreateSampler(in TextureSampler sampler) =>
        _device.CreateSampler(
            new VkSamplerCreateInfo
            {
                MagFilter = sampler.MagFilter == TextureFilter.Nearest ? VkFilter.Nearest : VkFilter.Linear,
                MinFilter = sampler.MinFilter == TextureFilter.Nearest ? VkFilter.Nearest : VkFilter.Linear,
                MipmapMode = sampler.MipFilter == TextureFilter.Nearest
                    ? VkSamplerMipmapMode.Nearest
                    : VkSamplerMipmapMode.Linear,
                AddressModeU = ToAddressMode(sampler.WrapU),
                AddressModeV = ToAddressMode(sampler.WrapV),
                AddressModeW = ToAddressMode(sampler.WrapU),
                AnisotropyEnable = _supportsAnisotropy,
                MaxAnisotropy = _supportsAnisotropy ? 8.0f : 1.0f,
                MaxLod = 32.0f,
            },
            null
        );

    private static VkSamplerAddressMode ToAddressMode(TextureWrap wrap) => wrap switch
    {
        TextureWrap.ClampToEdge => VkSamplerAddressMode.ClampToEdge,
        TextureWrap.MirroredRepeat => VkSamplerAddressMode.MirroredRepeat,
        _ => VkSamplerAddressMode.Repeat,
    };

    /// <summary>Box-filters a mip chain. Filtering happens on encoded values, which is the usual approximation.</summary>
    private static MipLevel[] BuildMipChain(ReadOnlySpan<byte> pixels, int width, int height)
    {
        var levels = new List<MipLevel> { new(pixels.ToArray(), width, height) };
        var source = levels[0].Pixels;
        var sourceWidth = width;
        var sourceHeight = height;

        while (sourceWidth > 1 || sourceHeight > 1)
        {
            var nextWidth = Math.Max(1, sourceWidth / 2);
            var nextHeight = Math.Max(1, sourceHeight / 2);
            var next = new byte[nextWidth * nextHeight * 4];

            for (var y = 0; y < nextHeight; y++)
            for (var x = 0; x < nextWidth; x++)
            {
                var x0 = Math.Min(sourceWidth - 1, x * 2);
                var x1 = Math.Min(sourceWidth - 1, (x * 2) + 1);
                var y0 = Math.Min(sourceHeight - 1, y * 2);
                var y1 = Math.Min(sourceHeight - 1, (y * 2) + 1);

                for (var c = 0; c < 4; c++)
                {
                    var sum = source[(((y0 * sourceWidth) + x0) * 4) + c]
                        + source[(((y0 * sourceWidth) + x1) * 4) + c]
                        + source[(((y1 * sourceWidth) + x0) * 4) + c]
                        + source[(((y1 * sourceWidth) + x1) * 4) + c];

                    next[(((y * nextWidth) + x) * 4) + c] = (byte)(sum / 4);
                }
            }

            levels.Add(new MipLevel(next, nextWidth, nextHeight));
            source = next;
            sourceWidth = nextWidth;
            sourceHeight = nextHeight;
        }

        return levels.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _device.WaitIdle();

        foreach (var mesh in _meshes)
        {
            _allocator.DestroyBuffer(mesh.VertexBuffer, mesh.VertexAllocation);
            _allocator.DestroyBuffer(mesh.IndexBuffer, mesh.IndexAllocation);
        }

        _allocator.DestroyBuffer(_frameUniformBuffer, _frameUniformAllocation);
        for (var i = 0; i < _textureCount; i++)
        {
            _textures[i].View.Dispose();
            _textures[i].Image.Dispose();
        }

        for (var i = 0; i < _textureCount; i++)
            _device.DestroySampler(_textures[i].Sampler, null);

        foreach (var ibl in new[] { _irradianceMap, _prefilteredMap, _brdfLut })
        {
            _device.DestroySampler(ibl.Sampler, null);
            ibl.View.Dispose();
            ibl.Image.Dispose();
        }

        _device.DestroySampler(_shadowSampler, null);
        _shadowView.Dispose();
        _shadowImage.Dispose();
        _depthView.Dispose();
        _depthImage.Dispose();
        _descriptorPool.Dispose();
        _device.DestroyPipeline(_shadowPipeline, null);
        _device.DestroyPipeline(_pbrPipeline, null);
        _device.DestroyPipelineLayout(_pipelineLayout, null);
        _shadowStages.Dispose();
        _pbrStages.Dispose();
        _device.DestroyVmaAllocator(_allocator);
        _device.DestroyFence(_frameFence, null);
        _device.DestroySemaphore(_imageAvailable, null);
        foreach (var semaphore in _renderFinished)
            _device.DestroySemaphore(semaphore, null);
        _device.DestroyCommandPool(_commandPool, null);
        foreach (var imageView in _imageViews)
            _device.DestroyImageView(imageView, null);
        _device.DestroySwapchainKHR(_swapchain, null);
        _instance.DestroySurfaceKHR(_surface, null);

        _device.Dispose();
        _instance.Dispose();
    }

    /// <summary>Frame-wide constants; matches the <c>Frame</c> block in the shaders byte for byte.</summary>
    private unsafe struct FrameUniforms
    {
        public float4x4 ViewProjection;
        public float4x4 LightViewProjection;
        public float4 CameraPosition;
        public float4 ShadowParams;
        public float4 Ambient;
        public float4 LightCount;

        // Eight lights, twelve floats each: positionAndType, directionAndRange, colorAndIntensity.
        public fixed float Lights[Scene.MaxLights * 12];
    }

    /// <summary>Per-draw constants; matches the <c>Push</c> block in the shaders byte for byte.</summary>
    private struct ObjectConstants
    {
        public float4x4 Model;
        public float4 BaseColor;
        public float3 Emissive;
        public float Metallic;
        public float Roughness;
        public int BaseColorTexture;
        public int MetallicRoughnessTexture;
    }

    private readonly struct MipLevel(byte[] pixels, int width, int height)
    {
        public readonly byte[] Pixels = pixels;
        public readonly int Width = width;
        public readonly int Height = height;
    }

    private readonly struct GpuTexture(ImageEx image, ImageViewEx view, VkSampler sampler)
    {
        public readonly ImageEx Image = image;
        public readonly ImageViewEx View = view;
        public readonly VkSampler Sampler = sampler;
    }

    private readonly struct GpuMesh(
        VkBuffer vertexBuffer,
        VmaAllocation vertexAllocation,
        VkBuffer indexBuffer,
        VmaAllocation indexAllocation,
        int indexCount
    )
    {
        public readonly VkBuffer VertexBuffer = vertexBuffer;
        public readonly VmaAllocation VertexAllocation = vertexAllocation;
        public readonly VkBuffer IndexBuffer = indexBuffer;
        public readonly VmaAllocation IndexAllocation = indexAllocation;
        public readonly int IndexCount = indexCount;
    }
}
