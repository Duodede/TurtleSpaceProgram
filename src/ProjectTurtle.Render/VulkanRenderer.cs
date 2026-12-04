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
public sealed partial class VulkanRenderer : IDisposable
{
    private const int ShadowMapSize = 2048;

    /// <summary>Point shadow map face size: six faces of this resolution, one per array layer.</summary>
    private const int PointShadowSize = 512;

    /// <summary>
    ///     Near plane of the point shadow faces. Only clipping depends on it: the pass writes distance/range
    ///     itself, so a small value keeps casters close to the light from being clipped away.
    /// </summary>
    private const float PointShadowNearPlane = 0.05f;

    /// <summary>Fixed size of the material texture descriptor array; -1 in a material means "no map".</summary>
    public const int MaxTextures = 16;

    private readonly VmaAllocator _allocator;
    private readonly CommandBuffer _commandBuffer;
    private readonly VkCommandPool _commandPool;
    private VkImageSubresourceRange _colorRange;
    private ImageEx _depthImage;
    private ImageViewEx _depthView;
    private readonly DeviceEx _device;
    private readonly PhysicalDevice _physicalDevice;
    private readonly DescriptorPoolEx _descriptorPool;
    private readonly VkDescriptorSet _descriptorSet;
    private VkExtent2D _extent;
    private readonly VkFence _frameFence;
    private readonly VmaAllocation _frameUniformAllocation;
    private readonly VkBuffer _frameUniformBuffer;
    private VkFormat _format;
    private readonly VkSemaphore _imageAvailable;
    // Assigned by CreateSwapchainResources; empty until the first call, which the constructor makes.
    private VkImage[] _images = [];
    private VkImageView[] _imageViews = [];
    private readonly Instance _instance;
    private readonly GpuMesh[] _meshes;
    private readonly VkPipeline _pbrPipeline;
    private readonly VkPipelineLayout _pipelineLayout;
    private readonly Queue _queue;
    private VkSemaphore[] _renderFinished = [];
    private readonly VkDescriptorSetLayout _setLayout;
    private readonly ImageEx _shadowImage;
    private readonly VkSampler _shadowSampler;
    private readonly ImageViewEx _shadowView;
    private readonly VkPipeline _shadowPipeline;
    private readonly GpuTexture[] _textures;
    private readonly int _textureCount;
    private readonly int _queueFamily;
    private readonly bool _supportsAnisotropy;
    private readonly ImageEx _pointShadowImage;
    private readonly ImageViewEx _pointShadowArrayView;
    private readonly ImageViewEx[] _pointShadowFaceViews;
    private readonly VkSampler _pointShadowSampler;
    private readonly GpuTexture _brdfLut;
    private readonly GpuTexture _irradianceMap;
    private readonly GpuTexture _prefilteredMap;
    private readonly GpuTexture _skyMap;
    private readonly VkPipeline _pointShadowPipeline;
    private readonly VkPipeline _skyPipeline;
    private ImageEx _msaaColorImage;
    private ImageViewEx _msaaColorView;
    private readonly VkSampleCountFlags _sampleCount;
    private readonly ShaderStages _skyStages;
    private readonly ShaderStages _pbrStages;
    private readonly ShaderStages _shadowStages;
    private readonly ShaderStages _pointShadowStages;
    private readonly VkSurfaceKHR _surface;
    private VkSwapchainKHR _swapchain;
    private bool _disposed;

    /// <summary>What was actually created, printed at startup. Cheaper than a debugger when something looks off.</summary>
    public string Summary { get; }

    public unsafe VulkanRenderer(GlfwWindow window, MeshData[] meshes, TextureSource[] textures, float3 keyLightDirection)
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
        enabledFeatures.ImageCubeArray = supportedFeatures.ImageCubeArray;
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

        var limits = physicalDevice.GetProperties().Limits;
        var supportedSamples = limits.FramebufferColorSampleCounts & limits.FramebufferDepthSampleCounts;
        _sampleCount = (supportedSamples & VkSampleCountFlags._4Bit) != 0
            ? VkSampleCountFlags._4Bit
            : VkSampleCountFlags._1Bit;

        _physicalDevice = physicalDevice;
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

        // Swapchain-backed resources are rebuilt on resize; the ctor just does the first pass.
        CreateSwapchainResources(window.FramebufferSize.X, window.FramebufferSize.Y);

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

        // Cube shadow map for the first point light: six faces, each 256x256.
        _pointShadowImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "point-shadow",
                ImageType = VkImageType._2D,
                ImageFormat = VkFormat.D32SFloat,
                ImageExtent = new VkExtent3D(PointShadowSize, PointShadowSize, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 6,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );

        _pointShadowFaceViews = new ImageViewEx[6];
        for (var face = 0; face < 6; face++)
        {
            _pointShadowFaceViews[face] = _pointShadowImage.CreateImageView(
                VkImageViewType._2D,
                new VkImageSubresourceRange
                {
                    AspectMask = VkImageAspectFlags.DepthBit,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = face,
                    LayerCount = 1,
                },
                null
            );
        }

        // Sampled as a 2D array: writing depth into cube views produced nothing on this machine, while a
        // plain 2D target accepts the same draws.
        _pointShadowArrayView = _pointShadowImage.CreateImageView(
            VkImageViewType._2DArray,
            _pointShadowImage.GetFullRange(VkImageAspectFlags.DepthBit),
            null
        );

        _pointShadowSampler = _device.CreateSampler(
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

        var ibl = IblMaps.Create(keyLightDirection);
        _irradianceMap = UploadPixels(ibl.Irradiance, VkFormat.R8G8B8A8SRGB);
        _prefilteredMap = UploadPixels(ibl.Prefiltered, VkFormat.R8G8B8A8SRGB);
        _brdfLut = UploadPixels(ibl.BrdfLut, VkFormat.R8G8B8A8UNorm);
        _skyMap = UploadPixels(ibl.Sky, VkFormat.R8G8B8A8SRGB);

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
        var bindings = new VkDescriptorSetLayoutBinding[8];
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

        for (var i = 3; i < 8; i++)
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
            new() { Type = VkDescriptorType.CombinedImageSampler, DescriptorCount = 6 + MaxTextures },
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

        var pointShadowInfo = new VkDescriptorImageInfo
        {
            Sampler = _pointShadowSampler,
            ImageView = _pointShadowArrayView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var skyInfo = new VkDescriptorImageInfo
        {
            Sampler = _skyMap.Sampler,
            ImageView = _skyMap.View.VkImageView,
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

            writes[7] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 7,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&pointShadowInfo,
            };

            writes[6] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 6,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&skyInfo,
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

        // The directional shadow pass is depth-only: no fragment shader, so the rasteriser keeps early depth
        // tests and its polygon offset. The point pass needs one to write a linear distance.
        _shadowStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.ShadowVertex, ShaderKind.VertexShader)),
            ],
            null
        );

        _pointShadowStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.ShadowVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.PointShadowFragment, ShaderKind.FragmentShader)),
            ],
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

        var vertexInput = new VertexInput(1, 4).AddBindingWithAttributes<MeshVertex>(0, 0, VkVertexInputRate.Vertex);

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

        // The point pass also feeds single-sided receivers (a ground plane), which FrontBit culling would skip.
        // Its shader writes gl_FragDepth, so the rasteriser's polygon offset is ignored; the bias lives in
        // ShaderSources.SamplePointShadow instead. Leaving DepthBiasEnable on would only imply otherwise.
        var pointShadowRaster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1,
        };

        var multisampleState = new VkPipelineMultisampleStateCreateInfo
        {
            RasterizationSamples = _sampleCount,
            SampleShadingEnable = false,
            MinSampleShading = 1,
        };

        // Viewport and scissor are dynamic state, so a window resize only rebuilds the swapchain, not pipelines.
        var dynamicStateArray = new[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        VkPipelineDynamicStateCreateInfo dynamicState;
        var pbrPipeline = VkPipeline.NullHandle;
        var shadowPipeline = VkPipeline.NullHandle;
        var pointShadowPipeline = VkPipeline.NullHandle;
        var skyPipeline = VkPipeline.NullHandle;

        fixed (VkDynamicState* dynamicStatesPtr = dynamicStateArray)
        {
            dynamicState = new VkPipelineDynamicStateCreateInfo
            {
                DynamicStateCount = dynamicStateArray.Length,
                DynamicStates = dynamicStatesPtr,
            };

        var pbrInfo = new VkGraphicsPipelineCreateInfo
        {
            DynamicState = &dynamicState,
            Next = &pbrRendering,
            StageCount = _pbrStages.Count,
            Stages = _pbrStages,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = &mainRaster,
            MultisampleState = &multisampleState,
            DepthStencilState = &depthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = _pipelineLayout,
        };
        pbrPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, pbrInfo, null);

        var shadowInfo = new VkGraphicsPipelineCreateInfo
        {
            DynamicState = &dynamicState,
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
        shadowPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, shadowInfo, null);

        var cubeShadowInfo = shadowInfo;
        // StageCount is a separate field from Stages: copying the create info leaves it at the sun
        // pipeline's single vertex stage, and the fragment shader that writes gl_FragDepth never runs.
        cubeShadowInfo.StageCount = _pointShadowStages.Count;
        cubeShadowInfo.Stages = _pointShadowStages;
        cubeShadowInfo.RasterizationState = &pointShadowRaster;
        pointShadowPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, cubeShadowInfo, null);

        _skyStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.SkyVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.SkyFragment, ShaderKind.FragmentShader)),
            ],
            null
        );

        var skyDepthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = false,
            DepthWriteEnable = false,
            DepthCompareOp = VkCompareOp.Always,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };

        var skyRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &colorFormat,
            DepthAttachmentFormat = VkFormat.D32SFloat,
        };

        // The full-screen triangle's winding in framebuffer space is clockwise, so culling must be off.
        var skyRaster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1,
        };

        var skyPipelineInfo = new VkGraphicsPipelineCreateInfo
        {
            DynamicState = &dynamicState,
            Next = &skyRendering,
            StageCount = _skyStages.Count,
            Stages = _skyStages,
            VertexInputState = default,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = &skyRaster,
            MultisampleState = &multisampleState,
            DepthStencilState = &skyDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = _pipelineLayout,
        };
        skyPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, skyPipelineInfo, null);
        }

        _pbrPipeline = pbrPipeline;
        _shadowPipeline = shadowPipeline;
        _pointShadowPipeline = pointShadowPipeline;
        _skyPipeline = skyPipeline;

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

        _frameFence = _device.CreateFence(VkFenceCreateFlags.SignaledBit, null);

        var sampleText = _sampleCount == VkSampleCountFlags._4Bit ? "4x MSAA" : "no MSAA";

        Summary =
            $"{_extent.Width}x{_extent.Height}, {_images.Length} swapchain images, {_format}, "
            + $"PBR + {ShadowMapSize}px shadow map + 6x{PointShadowSize}px point shadow, "
            + (_supportsAnisotropy ? "8x anisotropic sampling" : "no anisotropic sampling")
            + ", "
            + sampleText
            + ", dynamic rendering";
    }

    /// <summary>
    ///     Creates everything sized to the swapchain: the swapchain itself, per-image views, the depth and MSAA
    ///     targets, and the per-image render-finished semaphores. Called once by the constructor and again on
    ///     every resize, which is why these fields are not readonly.
    /// </summary>
    private void CreateSwapchainResources(int requestedWidth, int requestedHeight)
    {
        var capabilities = _physicalDevice.GetSurfaceCapabilitiesKHR(_surface);
        var extent = capabilities.CurrentExtent;

        if (extent.Width == -1 && extent.Height == -1)
        {
            extent = new VkExtent2D(
                Math.Clamp(requestedWidth, capabilities.MinImageExtent.Width, capabilities.MaxImageExtent.Width),
                Math.Clamp(requestedHeight, capabilities.MinImageExtent.Height, capabilities.MaxImageExtent.Height)
            );
        }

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
            stackalloc VkSurfaceFormatKHR[_physicalDevice.GetSurfaceFormatsKHR_Count(_surface)];
        _physicalDevice.GetSurfaceFormatsKHR_Write(_surface, surfaceFormats);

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

        _depthImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "main-depth",
                ImageType = VkImageType._2D,
                ImageFormat = VkFormat.D32SFloat,
                ImageExtent = new VkExtent3D(_extent.Width, _extent.Height, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = _sampleCount,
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

        if (_sampleCount != VkSampleCountFlags._1Bit)
        {
            _msaaColorImage = _device.CreateImage(
                new ImageEx.CreateInfo
                {
                    Name = "msaa-colour",
                    ImageType = VkImageType._2D,
                    ImageFormat = _format,
                    ImageExtent = new VkExtent3D(_extent.Width, _extent.Height, 1),
                    ImageMipLevels = 1,
                    ImageArrayLayers = 1,
                    ImageSamples = _sampleCount,
                    ImageTiling = VkImageTiling.Optimal,
                    ImageUsage = VkImageUsageFlags.ColorAttachmentBit,
                    ImageSharingMode = VkSharingMode.Exclusive,
                    ImageInitialLayout = VkImageLayout.Undefined,
                }
            );
            _msaaColorView = _msaaColorImage.CreateImageView(
                VkImageViewType._2D,
                _msaaColorImage.GetFullRange(VkImageAspectFlags.ColorBit),
                null
            );
        }

        // One semaphore per swapchain image, so presenting image N never waits on image N-1.
        _renderFinished = new VkSemaphore[_images.Length];
        for (var i = 0; i < _renderFinished.Length; i++)
        {
            _renderFinished[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
        }
    }

    /// <summary>Rebuilds the swapchain and everything sized to it. No-op when the size did not change.</summary>
    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (width <= 0 || height <= 0 || (width == _extent.Width && height == _extent.Height))
            return;

        _device.WaitIdle();
        SwapchainOutOfDate = false;

        foreach (var semaphore in _renderFinished)
            _device.DestroySemaphore(semaphore, null);

        if (_sampleCount != VkSampleCountFlags._1Bit)
        {
            _msaaColorView.Dispose();
            _msaaColorImage.Dispose();
        }

        _depthView.Dispose();
        _depthImage.Dispose();

        foreach (var imageView in _imageViews)
            _device.DestroyImageView(imageView, null);

        _device.DestroySwapchainKHR(_swapchain, null);

        CreateSwapchainResources(width, height);
    }

    /// <summary>Current swapchain width in pixels, so the app can decide when to resize.</summary>
    public int Width => _extent.Width;

    /// <summary>Current swapchain height in pixels.</summary>
    public int Height => _extent.Height;

    // Preallocated so the frame loop stays allocation free.
    private readonly float4x4[] _pointShadowMatrices = new float4x4[PointShadow.FaceCount];

    private unsafe void* _frameUniformMapped;

    /// <summary>Set when the surface rejected a frame because the window changed; the app rebuilds on the next tick.</summary>
    public bool SwapchainOutOfDate { get; private set; }

    /// <summary>Draws one frame of <paramref name="scene" /> and presents it.</summary>
    public unsafe void DrawFrame(Scene scene)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (SwapchainOutOfDate)
            return;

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

        var camera = scene.Camera;
        var forward = float3.Normalize(camera.Target - camera.Position);
        var right = float3.Normalize(float3.Cross(forward, camera.Up));
        var up = float3.Cross(right, forward);

        var uniforms = new FrameUniforms
        {
            ViewProjection = camera.ViewProjection(aspect),
            LightViewProjection = lightViewProjection,
            CameraPosition = new float4(scene.Camera.Position, 1),
            ShadowParams = new float4(1.0f / ShadowMapSize, shadowStrength, 0.0008f, scene.Exposure),
            Ambient = new float4(scene.Ambient, 0),
            LightCount = new float4(Math.Min(scene.Lights.Length, Scene.MaxLights), 0, 0, 0),
            CameraForward = new float4(forward, MathF.Tan(camera.FieldOfView * 0.5f)),
            CameraRight = new float4(right, aspect),
            CameraUp = new float4(up, 0),
        };

        // First point light owns the cube shadow map; the pass below renders it before the main pass.
        var pointLightIndex = -1;
        if (scene.PointShadowEnabled)
        {
            for (var i = 0; i < scene.Lights.Length && i < Scene.MaxLights; i++)
            {
                if (scene.Lights[i].Type == LightType.Point)
                {
                    pointLightIndex = i;
                    break;
                }
            }
        }

        uniforms.PointShadowParams = new float4(
            pointLightIndex,
            pointLightIndex >= 0 ? scene.Lights[pointLightIndex].Range : 0,
            scene.PointShadowDebug && pointLightIndex >= 0 ? 1 : 0,
            0
        );

        if (pointLightIndex >= 0)
        {
            var pointLight = scene.Lights[pointLightIndex];
            PointShadow.BuildMatrices(
                pointLight.Position,
                PointShadowNearPlane,
                MathF.Max(pointLight.Range, 1.0f),
                _pointShadowMatrices
            );

            // The uniforms live on the stack, so the fixed buffer is already pinned.
            var destination = uniforms.PointShadowMatrices;
            for (var face = 0; face < 6; face++)
                *(float4x4*)(destination + (face * 16)) = _pointShadowMatrices[face];
        }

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
        RecordPointShadowPass(scene, pointLightIndex);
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
        try
        {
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
        catch (VkResultError error) when (error.Result == VkResult.ErrorOutOfDateKHR)
        {
            // The window changed size between acquire and present; rebuild next tick instead of crashing.
            SwapchainOutOfDate = true;
        }
    }

}