using System.Runtime.InteropServices;
using Brutal;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace TSP.Render;

/// <summary>
///     Forward renderer: shadow passes into depth maps, a metallic-roughness PBR pass plus additive particles
///     into a linear HDR target, and a tone mapping composite to the swapchain.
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
    public const int MaxTextures = 128;

    /// <summary>
    ///     Fixed particle capacity of the per-frame storage buffer. Scenes with more live particles than this
    ///     are truncated; the demo emitters stay far below it.
    /// </summary>
    public const int MaxParticles = 4096;

    /// <summary>Water-surface disturbance sources fed to the mesh-ocean fragment shader (splash rings, wakes).</summary>
    public const int MaxWaterDisturbances = Scene.MaxWaterDisturbances;

    private const int WaterDisturbanceStride = 32;

    /// <summary>Bytes per <see cref="ParticleInstance" />: two vec4s, matching the shader's Particle block.</summary>
    private const int ParticleStride = 32;

    /// <summary>Half-resolution levels in the bloom chain; level 0 is half the window size.</summary>
    private const int BloomLevels = 5;

    /// <summary>Upper bound on sorted alpha-blended draws per frame; scenes beyond this fall back to scene order.</summary>
    private const int MaxTransparentObjects = 256;

    /// <summary>Reflection probe face size: six faces of this resolution capture the local scene.</summary>
    private const int ProbeSize = 256;

    /// <summary>Probe mip levels: level 0 is the capture, deeper levels are blitted for roughness blur.</summary>
    private const int ProbeLevels = 3;

    /// <summary>Near plane of the probe faces; the range comes from the scene.</summary>
    private const float ProbeNearPlane = 0.05f;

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
    // Swapchain/output extent: presentation image, composite output, SMAA targets and the UI overlay.
    private VkExtent2D _extent;
    // Internal HDR render extent: output extent * supersample scale (>= 1, capped at 8192). All scene / HDR /
    // fullscreen-effect targets and passes render here; the composite resolves down to _extent with 4 taps.
    private VkExtent2D _renderExtent;
    private readonly float _supersampleScale;
    private readonly VkFence _frameFence;
    private readonly VmaAllocation _frameUniformAllocation;
    private readonly VkBuffer _frameUniformBuffer;
    private readonly VmaAllocation _mirrorUniformAllocation;
    private readonly VkBuffer _mirrorUniformBuffer;
    private readonly VkDescriptorSet _mirrorDescriptorSet;
    private readonly VmaAllocation _probeUniformAllocation;
    private readonly VkBuffer _probeUniformBuffer;
    private readonly VkDescriptorSet _probeDescriptorSet;
    private readonly VkPipeline _probeSkyPipeline;
    private readonly ShaderStages _probeSkyStages;
    private readonly VkPipeline _ssrPipeline;
    private readonly ShaderStages _ssrStages;
    private readonly VkPipeline _plumeGlowPipeline;
    private readonly ShaderStages _plumeGlowStages;
    private readonly VkPipeline _plumeDistortionPipeline;
    private readonly ShaderStages _plumeDistortionStages;
    private VkFormat _format;
    private readonly VkSemaphore _imageAvailable;
    // Assigned by CreateSwapchainResources; empty until the first call, which the constructor makes.
    private VkImage[] _images = [];
    private VkImageView[] _imageViews = [];
    private readonly Instance _instance;
    private readonly List<GpuMesh?> _meshes = [];

    /// <summary>
    ///     Meshes the caller asked to drop. They are freed at the top of the next frame, once the fence proves the
    ///     GPU is done with them, instead of mid-frame while the previous submission may still read the buffers.
    /// </summary>
    private readonly List<GpuMesh> _pendingMeshFree = [];
    private readonly VkPipeline _pbrPipeline;
    private readonly VkPipeline _pbrNoCullPipeline;
    private readonly VkPipeline _pbrMaskedPipeline;
    private readonly VkPipeline _pbrMaskedNoCullPipeline;
    private readonly ShaderStages? _pbrMaskedStages;
    private readonly VkPipeline _pbrBlendPipeline;
    private readonly VkPipeline _pbrMirrorPipeline;
    private readonly VkPipeline _skyReflectionPipeline;
    private readonly VkPipelineLayout _pipelineLayout;
    private readonly Queue _queue;
    private VkSemaphore[] _renderFinished = [];
    private readonly VkDescriptorSetLayout _setLayout;
    private readonly ImageEx _shadowImage;
    private readonly VkSampler _shadowSampler;
    private readonly ImageViewEx[] _shadowCascadeViews;
    private readonly ImageViewEx _shadowArrayView;
    private readonly VkPipeline _shadowPipeline;
    private readonly VkPipeline _shadowFarPipeline;
    private readonly VkPipeline _shadowMaskedPipeline;
    private readonly VkPipeline _shadowMaskedFarPipeline;
    private readonly ShaderStages _shadowMaskedStages;
    private readonly GpuTexture[] _textures;
    private readonly int _textureCount;
    private readonly int _queueFamily;
    private readonly bool _supportsAnisotropy;
    private readonly ImageEx _pointShadowImage;
    private readonly ImageViewEx _pointShadowArrayView;
    private readonly ImageViewEx[] _pointShadowFaceViews;
    private readonly VkSampler _pointShadowSampler;
    private readonly GpuTexture _brdfLut;

    // The blackbody chromaticity table and the procedural noise tile the volume shader looks colour and detail
    // up in. The field itself is the runtime solver's volume, bound per engine at set 1.
    private readonly GpuTexture _plumeSpectrumTexture;
    private readonly GpuTexture _plumeNoiseTexture;

    // Per-frame light list: the scene's own lights, nothing else. Kept as a field so gathering costs no allocation
    // on the hot path.
    private readonly Light[] _lightsScratch = new Light[Scene.MaxLights];
    private int _sceneLightCount;
    private int _lightCountScratch;
    private GpuTexture _irradianceMap;
    private GpuTexture _prefilteredMap;
    private GpuTexture _skyMap;
    private readonly VkPipeline _pointShadowPipeline;
    private readonly VkPipeline _skyPipeline;
    private readonly VkPipeline _particlePipeline;
    private readonly VkPipeline _plasmaMeshPipeline;
    private readonly ShaderStages _plasmaMeshStages;

    /// <summary>Firefly GlowPass: same glow shaders, premultiplied alpha blend instead of additive.</summary>
    private readonly VkPipeline _plasmaGlowPipeline;

    private readonly VkPipeline _plasmaStreakPipeline;
    private readonly ShaderStages _plasmaStreakStages;
    private readonly VkPipeline _airstreamPipeline;
    private readonly ShaderStages _airstreamStages;

    // Firefly-style airstream occlusion maps: R32F flow depth (nearest hull surface along the wind), one layer
    // per plasma instance, plus their own depth attachments for the orthographic flow-aligned pass. Created once,
    // not resize-dependent.
    private ImageEx _airstreamImage;
    private ImageViewEx _airstreamView;
    private ImageViewEx[] _airstreamLayerViews = [];
    private ImageEx _airstreamDepthImage;
    private ImageViewEx[] _airstreamDepthLayerViews = [];
    private VkSampler _airstreamSampler;
    private readonly RenderQuality _quality;
    private readonly AntiAliasingMode _startupAntiAliasing;
    private readonly VkPipeline _atmospherePipeline;
    private readonly ShaderStages _atmosphereStages;
    private readonly VkPipeline _oceanPipeline;
    private readonly ShaderStages _oceanStages;
    private readonly VkPipeline _oceanMeshPipeline;
    private readonly ShaderStages _oceanMeshStages;
    private readonly VkPipeline _compositePipeline;
    private readonly VkPipeline _bloomPrefilterPipeline;
    private readonly VkPipeline _bloomDownPipeline;
    private readonly VkPipeline _bloomUpPipeline;
    private readonly VkSampleCountFlags _sampleCount;
    private readonly ShaderStages _skyStages;
    private readonly ShaderStages _pbrStages;
    private readonly ShaderStages _shadowStages;
    private readonly ShaderStages _pointShadowStages;
    private readonly ShaderStages _particleStages;
    private readonly ShaderStages _compositeStages;
    private readonly ShaderStages _bloomPrefilterStages;
    private readonly ShaderStages _bloomDownStages;
    private readonly ShaderStages _bloomUpStages;
    private readonly VkSurfaceKHR _surface;
    private readonly VkFormat _hdrFormat;
    private readonly string _deviceName = "unknown Vulkan device";
    private readonly VkSampler _hdrSampler;
    private readonly VkSampler _depthSampler;
    private VkSampler _probeSampler;
    private readonly VmaAllocation _particleAllocation;
    private readonly VkBuffer _particleBuffer;
    private readonly VkBuffer _waterDisturbanceBuffer;
    private readonly VmaAllocation _waterDisturbanceAllocation;

    // Bloom chain: one sampler-only descriptor set per pass source (prefilter, each downsample, each
    // upsample, and the composite), because a descriptor set is what pins the source texture.
    private readonly ImageEx[] _bloomImages = new ImageEx[BloomLevels];
    private readonly ImageViewEx[] _bloomViews = new ImageViewEx[BloomLevels];
    private readonly VkDescriptorSetLayout _bloomSetLayout;
    private readonly DescriptorPoolEx _bloomDescriptorPool;
    private readonly VkDescriptorSet _bloomPrefilterSet;
    private readonly VkDescriptorSet[] _bloomDownSets = new VkDescriptorSet[BloomLevels - 1];
    private readonly VkDescriptorSet[] _bloomUpSets = new VkDescriptorSet[BloomLevels - 1];
    private readonly VkDescriptorSet _bloomCompositeSet;
    private bool _bloomSetsReady;
    private ImageEx _hdrColorImage;
    private ImageViewEx _hdrColorView;
    private ImageEx _hdrResolveImage;
    private ImageViewEx _hdrResolveView;

    // Half-resolution mirror pass target and its depth buffer, recreated with the swapchain.
    private ImageEx _reflectionImage;
    private ImageViewEx _reflectionView;
    private ImageEx _reflectionDepthImage;
    private ImageViewEx _reflectionDepthView;

    // Screen-space reflection output, full resolution, recreated with the swapchain.
    private ImageEx _ssrImage;
    private ImageViewEx _ssrView;

    // Transparent layer rendered after the opaque pass: MSAA colour plus its resolve, composited in the
    // composite pass. Blended surfaces refract the resolved scene, so they cannot live in the scene pass.
    private ImageEx _transparentColorImage;
    private ImageViewEx _transparentColorView;
    private ImageEx _transparentResolveImage;
    private ImageViewEx _transparentResolveView;

    // Six-face reflection probe, fixed size, captured every frame when the scene asks for it. One image with
    // six array layers, the same layout the point shadow pass already proved: per-face views for the capture,
    // one 2D-array view for sampling.
    private ImageEx _probeImage;
    private ImageViewEx _probeArrayView;
    private readonly ImageViewEx[] _probeFaceViews = new ImageViewEx[6];
    private ImageEx _probeDepthImage;
    private ImageViewEx _probeDepthView;
    private bool _descriptorsReady;
    private int _lastImageIndex = -1;

    /// <summary>
    ///     True when the most recent frame was actually submitted. A frame that dies while recording must not
    ///     leave the fence unsignalled, otherwise the next <c>WaitForFence</c> blocks the whole app forever.
    ///     It starts true because the fence is created signalled, and submitting a signalled fence is invalid.
    /// </summary>
    private bool _frameInFlight = true;
    private VkSwapchainKHR _swapchain;
    private bool _disposed;

    /// <summary>What was actually created, printed at startup. Cheaper than a debugger when something looks off.</summary>
    public string Summary { get; }

    public unsafe VulkanRenderer(
        GlfwWindow window,
        TextureSource[] textures,
        float3 keyLightDirection,
        RenderQuality quality = RenderQuality.High,
        AntiAliasingMode antiAliasing = AntiAliasingMode.Smaa1x,
        float supersampleScale = 1.0f
    )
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

        // 选卡：默认优先独显（DiscreteGpu > IntegratedGpu），不能按枚举顺序取第一个——
        // 混合显卡笔记本上 Vulkan 通常把 Intel/AMD 核显排在前面，取首个会直接跑在核显上，
        // 8K 星球贴图 + 4x MSAA + 27 张细节贴图会变成个位数帧率、启动上传也要十几秒。
        // 可用环境变量 TSP_GPU=<枚举下标> 或名称子串（如 NVIDIA/Intel）强制指定。
        var devices = _instance.PhysicalDevices;
        PhysicalDevice? physicalDevice = null;
        var queueFamily = -1;
        var bestScore = int.MinValue;
        string requestedGpu = Environment.GetEnvironmentVariable("TSP_GPU") ?? "";
        for (var deviceIndex = 0; deviceIndex < devices.Length; deviceIndex++)
        {
            var candidate = devices[deviceIndex];
            var families = new VkQueueFamilyProperties[candidate.GetQueueFamilyProperties_Count()];
            candidate.GetQueueFamilyProperties_Write(families);

            var family = -1;
            for (var i = 0; i < families.Length; i++)
            {
                if ((families[i].QueueFlags & VkQueueFlags.GraphicsBit) != 0 &&
                    candidate.GetSurfaceSupportKHR(i, _surface))
                {
                    family = i;
                    break;
                }
            }

            if (family < 0) continue;

            var candidateProperties = candidate.GetProperties();
            string candidateName = Marshal.PtrToStringUTF8((nint)candidateProperties.DeviceName) ?? "";
            int score = candidateProperties.DeviceType switch
            {
                VkPhysicalDeviceType.DiscreteGpu => 3,
                VkPhysicalDeviceType.IntegratedGpu => 2,
                VkPhysicalDeviceType.VirtualGpu => 1,
                _ => 0,
            };

            if (requestedGpu.Length > 0)
            {
                bool match = int.TryParse(requestedGpu, out int requestedIndex)
                    ? requestedIndex == deviceIndex
                    : candidateName.Contains(requestedGpu, StringComparison.OrdinalIgnoreCase);
                if (match) score += 100;
            }

            if (score <= bestScore) continue;

            bestScore = score;
            physicalDevice = candidate;
            queueFamily = family;
            _deviceName = candidateName.Length > 0 ? candidateName : "unknown Vulkan device";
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

        // HDR target format. Both candidates are filtered linearly so the composite and the IBL maps behave
        // like ordinary colour textures; without that the scene would have to fall back to 8 bits, which
        // defeats the point of the pipeline.
        ReadOnlySpan<VkFormat> hdrCandidates = [VkFormat.R16G16B16A16SFloat, VkFormat.R32G32B32A32SFloat];
        _hdrFormat = physicalDevice.FindSupportedFormat(
            hdrCandidates,
            VkImageTiling.Optimal,
            VkFormatFeatureFlags.ColorAttachmentBit
            | VkFormatFeatureFlags.SampledImageBit
            | VkFormatFeatureFlags.SampledImageFilterLinearBit
        );

        if (_hdrFormat == VkFormat.Undefined)
            throw new InvalidOperationException(
                "This device has no floating point colour format usable as a sampled, linearly filtered "
                + "render target; the HDR pipeline needs one (R16G16B16A16_SFLOAT is the baseline)"
            );

        var limits = physicalDevice.GetProperties().Limits;
        var supportedSamples = limits.FramebufferColorSampleCounts & limits.FramebufferDepthSampleCounts;

        // MSAA has to be legal for the HDR format itself, not just for the device: ask for the sample counts
        // the format accepts and intersect.
        var hdrFormatInfo = new VkImageFormatProperties();
        physicalDevice.GetImageFormatProperties(
            _hdrFormat,
            VkImageType._2D,
            VkImageTiling.Optimal,
            VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
            VkImageCreateFlags.None,
            ref hdrFormatInfo
        );
        supportedSamples &= hdrFormatInfo.SampleCounts;

        _quality = quality;
        _startupAntiAliasing = antiAliasing;
        // Supersampling (SSAA): the whole HDR pipeline renders at output * scale and the composite resolves it
        // down with four tone-mapped taps. This is the only AA path that helps sub-pixel / distant geometry and
        // cloud edges against the analytically generated sky. Clamped to 1..2 (2x = 4x pixels).
        _supersampleScale = float.IsFinite(supersampleScale) ? Math.Clamp(supersampleScale, 1.0f, 2.0f) : 1.0f;

        // Post-process AA and MSAA are alternatives here: SMAA 1x expects a single-sample image (its edge
        // patterns assume one-pixel steps; a 4x-resolved ramp breaks them into dotted outlines). MSAA therefore
        // only stays on for the legacy path -- High with AA Off -- and Low is single-sample either way.
        var allowMsaa = quality != RenderQuality.Low && antiAliasing == AntiAliasingMode.Off;
        _sampleCount = allowMsaa && (supportedSamples & VkSampleCountFlags._4Bit) != 0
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

        // Sun shadow cascades: one D32F 2D array, one 2048² layer per cascade (near -> far). Every layer is
        // rendered through its own 2D view and sampled through the array view at binding 1.
        _shadowImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "shadow-cascades",
                ImageType = VkImageType._2D,
                ImageFormat = VkFormat.D32SFloat,
                ImageExtent = new VkExtent3D(ShadowMapSize, ShadowMapSize, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = Scene.MaxShadowCascades,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _shadowCascadeViews = new ImageViewEx[Scene.MaxShadowCascades];
        for (var cascade = 0; cascade < Scene.MaxShadowCascades; cascade++)
        {
            _shadowCascadeViews[cascade] = _shadowImage.CreateImageView(
                VkImageViewType._2D,
                new VkImageSubresourceRange
                {
                    AspectMask = VkImageAspectFlags.DepthBit,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = cascade,
                    LayerCount = 1,
                },
                null
            );
        }

        _shadowArrayView = _shadowImage.CreateImageView(
            VkImageViewType._2DArray,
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

        // 1:1 tap from the composite pass, so linear or nearest are equivalent; linear avoids surprises when
        // the render area and the swapchain extent disagree by a pixel during a resize.
        _hdrSampler = _device.CreateSampler(
            new VkSamplerCreateInfo
            {
                MagFilter = VkFilter.Linear,
                MinFilter = VkFilter.Linear,
                MipmapMode = VkSamplerMipmapMode.Nearest,
                AddressModeU = VkSamplerAddressMode.ClampToEdge,
                AddressModeV = VkSamplerAddressMode.ClampToEdge,
                AddressModeW = VkSamplerAddressMode.ClampToEdge,
                MaxLod = 1,
            },
            null
        );

        _depthSampler = _device.CreateSampler(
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
                _textures[i] = UploadPixels(textures[i]);
        }

        // IBL: the BRDF LUT is a small CPU table, while the sky, irradiance chain and prefiltered chain are
        // baked on the GPU once the pipelines exist (see VulkanRenderer.Ibl.cs).
        _brdfLut = UploadPixels(IblMaps.CreateBrdfLut());
        CreateIblTextures();

        _plumeSpectrumTexture = UploadLevels(
            [new MipLevel(PlumeSpectrum.LutTexels(), PlumeSpectrum.TableSize, 1)],
            VkFormat.R16G16B16A16SFloat,
            "plume-spectrum",
            TextureSampler.Clamped
        );
        _plumeNoiseTexture = UploadPixels(
            PlumeNoise.Tiles(),
            PlumeNoise.Size,
            PlumeNoise.Size,
            VkFormat.R8G8B8A8UNorm,
            "plume-noise",
            TextureSampler.Default
        );

        CreateProbeResources();
        CreateAirstreamResources();
        CreateCloudResources();
        CreateAuroraResources();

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

        // Second copy of the frame constants for the mirror pass, which only differs by its camera.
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
            out _mirrorUniformBuffer,
            out _mirrorUniformAllocation,
            out var mirrorAllocationInfo
        );
        _mirrorUniformMapped = mirrorAllocationInfo.PMappedData;

        // Third frame-constant copy for the reflection probe capture (one view per cube face).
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
            out _probeUniformBuffer,
            out _probeUniformAllocation,
            out var probeAllocationInfo
        );
        _probeUniformMapped = probeAllocationInfo.PMappedData;

        // Particle instances: a host-visible storage buffer rewritten every frame and read by the vertex
        // shader, so no per-particle vertex data is uploaded.
        _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of(MaxParticles * ParticleStride),
                Usage = VkBufferUsageFlags.StorageBufferBit,
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out _particleBuffer,
            out _particleAllocation,
            out var particleAllocationInfo
        );
        _particleMapped = particleAllocationInfo.PMappedData;

        // Water foam disturbances: two vec4s per source, rewritten every frame and read by the ocean fragment shader.
        _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of(MaxWaterDisturbances * WaterDisturbanceStride),
                Usage = VkBufferUsageFlags.StorageBufferBit,
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out _waterDisturbanceBuffer,
            out _waterDisturbanceAllocation,
            out var disturbanceAllocationInfo
        );
        _waterDisturbanceMapped = disturbanceAllocationInfo.PMappedData;

        // Meshes are registered by the frame loop through AddMesh, so the constructor does not need a static list.

        // Descriptors: frame uniforms, shadow cascades, material textures, IBL, the resolved HDR colour, the
        // per-frame particle buffer, the scene depth (soft particles), the mirror output, the reflection probe
        // and the screen-space reflection result, plus the Firefly-style airstream occlusion map.
        var bindings = new VkDescriptorSetLayoutBinding[26];
        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = VkDescriptorType.UniformBuffer,
            DescriptorCount = 1,
            // GeometryBit: the Firefly streak geometry shader reads frame.viewProj / cameraPosition.
            StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit | VkShaderStageFlags.GeometryBit,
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
            // VertexBit: the mesh ocean vertex shader samples the terrain height map to damp waves near shore.
            StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
        };

        for (var i = 3; i < 9; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit,
            };
        }

        bindings[9] = new VkDescriptorSetLayoutBinding
        {
            Binding = 9,
            DescriptorType = VkDescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.VertexBit,
        };

        bindings[10] = new VkDescriptorSetLayoutBinding
        {
            Binding = 10,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        bindings[11] = new VkDescriptorSetLayoutBinding
        {
            Binding = 11,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        bindings[12] = new VkDescriptorSetLayoutBinding
        {
            Binding = 12,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        bindings[13] = new VkDescriptorSetLayoutBinding
        {
            Binding = 13,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        bindings[14] = new VkDescriptorSetLayoutBinding
        {
            Binding = 14,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        bindings[15] = new VkDescriptorSetLayoutBinding
        {
            Binding = 15,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        bindings[16] = new VkDescriptorSetLayoutBinding
        {
            Binding = 16,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        // Airstream occlusion map: sampled in the plasma vertex shader (visibility at the base vertex) and in
        // the streak geometry shader (Firefly's mid-point discard), so vertex / geometry / fragment see it.
        bindings[17] = new VkDescriptorSetLayoutBinding
        {
            Binding = 17,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.GeometryBit | VkShaderStageFlags.FragmentBit,
        };

        // Water-surface foam disturbances (ocean mesh fragment shader).
        bindings[18] = new VkDescriptorSetLayoutBinding
        {
            Binding = 18,
            DescriptorType = VkDescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        // Cloud volume parameters (std430 array of Scene.MaxCloudVolumes entries, rewritten every frame).
        bindings[19] = new VkDescriptorSetLayoutBinding
        {
            Binding = 19,
            DescriptorType = VkDescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        // Cloud 3D noise volumes (shape 64³, detail 32³).
        bindings[20] = new VkDescriptorSetLayoutBinding
        {
            Binding = 20,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };
        bindings[21] = new VkDescriptorSetLayoutBinding
        {
            Binding = 21,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        // Half-resolution cloud march result, sampled by the cloud composite pass.
        bindings[22] = new VkDescriptorSetLayoutBinding
        {
            Binding = 22,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        // Aurora volume parameters (std430 array of Scene.MaxAuroraVolumes entries, rewritten every frame).
        bindings[23] = new VkDescriptorSetLayoutBinding
        {
            Binding = 23,
            DescriptorType = VkDescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        // Reduced-resolution aurora emission buffer, sampled by the aurora composite pass.
        bindings[24] = new VkDescriptorSetLayoutBinding
        {
            Binding = 24,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        // Half-resolution cloud hit distance (R32F, 1e30 = no cloud), sampled by the cloud composite pass for
        // the full-resolution foreground cut.
        bindings[25] = new VkDescriptorSetLayoutBinding
        {
            Binding = 25,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
        };

        var setLayoutEx = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = bindings },
            null
        );
        _setLayout = setLayoutEx.Handle;

        // Three sets share this pool: the frame set, the mirror-pass copy and the probe capture copy.
        Span<VkDescriptorPoolSize> poolSizes =
        [
            new() { Type = VkDescriptorType.UniformBuffer, DescriptorCount = 3 },
            new() { Type = VkDescriptorType.CombinedImageSampler, DescriptorCount = 3 * (20 + MaxTextures) },
            new() { Type = VkDescriptorType.StorageBuffer, DescriptorCount = 12 },
        ];
        _descriptorPool = _device.CreateDescriptorPool(
            new DescriptorPoolEx.CreateInfo { MaxSets = 3, PoolSizes = poolSizes },
            null
        );
        _descriptorSet = _device.AllocateDescriptorSet(_descriptorPool, setLayoutEx);

        // Bloom source sets: set 1 holds exactly one sampled texture, and each bloom stage (plus the composite)
        // gets its own set pointing at the level it reads. Views are patched on resize by UpdateBloomSourceSets.
        var bloomBindings = new VkDescriptorSetLayoutBinding[]
        {
            new()
            {
                Binding = 0,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit,
            },
        };
        var bloomSetLayoutEx = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = bloomBindings },
            null
        );
        _bloomSetLayout = bloomSetLayoutEx.Handle;

        Span<VkDescriptorPoolSize> bloomPoolSizes =
        [
            new() { Type = VkDescriptorType.CombinedImageSampler, DescriptorCount = 2 * BloomLevels },
        ];
        _bloomDescriptorPool = _device.CreateDescriptorPool(
            new DescriptorPoolEx.CreateInfo { MaxSets = 2 * BloomLevels, PoolSizes = bloomPoolSizes },
            null
        );

        _bloomPrefilterSet = AllocateBloomSourceSet(bloomSetLayoutEx, _hdrResolveView);
        for (var level = 0; level < BloomLevels - 1; level++)
            _bloomDownSets[level] = AllocateBloomSourceSet(bloomSetLayoutEx, _bloomViews[level]);
        for (var level = 1; level < BloomLevels; level++)
            _bloomUpSets[level - 1] = AllocateBloomSourceSet(bloomSetLayoutEx, _bloomViews[level]);
        _bloomCompositeSet = AllocateBloomSourceSet(bloomSetLayoutEx, _bloomViews[0]);
        _bloomSetsReady = true;

        var bufferInfo = new VkDescriptorBufferInfo
        {
            Buffer = _frameUniformBuffer,
            Offset = new ByteSize64(0),
            Range = ByteSize.Of<FrameUniforms>(),
        };
        var imageInfo = new VkDescriptorImageInfo
        {
            Sampler = _shadowSampler,
            ImageView = _shadowArrayView.VkImageView,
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

        var hdrSceneInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _hdrResolveView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        // Sampled by the particle pass while the image is bound as a read-only depth attachment.
        var depthInfo = new VkDescriptorImageInfo
        {
            Sampler = _depthSampler,
            ImageView = _depthView.VkImageView,
            ImageLayout = VkImageLayout.DepthReadOnlyOptimal,
        };

        var reflectionInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _reflectionView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var probeInfo = new VkDescriptorImageInfo
        {
            Sampler = _probeSampler,
            ImageView = _probeArrayView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var ssrInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _ssrView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var transparentInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _transparentResolveView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var plumeSpectrumInfo = new VkDescriptorImageInfo
        {
            Sampler = _plumeSpectrumTexture.Sampler,
            ImageView = _plumeSpectrumTexture.View.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var plumeNoiseInfo = new VkDescriptorImageInfo
        {
            Sampler = _plumeNoiseTexture.Sampler,
            ImageView = _plumeNoiseTexture.View.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var airstreamInfo = new VkDescriptorImageInfo
        {
            Sampler = _airstreamSampler,
            ImageView = _airstreamView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var particleBufferInfo = new VkDescriptorBufferInfo
        {
            Buffer = _particleBuffer,
            Offset = new ByteSize64(0),
            Range = ByteSize.Of(MaxParticles * ParticleStride),
        };

        var waterDisturbanceInfo = new VkDescriptorBufferInfo
        {
            Buffer = _waterDisturbanceBuffer,
            Offset = new ByteSize64(0),
            Range = ByteSize.Of(MaxWaterDisturbances * WaterDisturbanceStride),
        };

        var cloudVolumeInfo = new VkDescriptorBufferInfo
        {
            Buffer = _cloudVolumeBuffer,
            Offset = new ByteSize64(0),
            Range = ByteSize.Of<CloudVolumeGpu>() * Scene.MaxCloudVolumes,
        };

        var cloudShapeInfo = new VkDescriptorImageInfo
        {
            Sampler = _cloudShapeTexture.Sampler,
            ImageView = _cloudShapeTexture.View.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var cloudDetailInfo = new VkDescriptorImageInfo
        {
            Sampler = _cloudDetailTexture.Sampler,
            ImageView = _cloudDetailTexture.View.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var cloudMapInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _cloudView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var cloudDistInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _cloudDepthView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var auroraBufferInfo = new VkDescriptorBufferInfo
        {
            Buffer = _auroraBuffer,
            Offset = new ByteSize64(0),
            Range = ByteSize.Of<AuroraVolumeGpu>() * Scene.MaxAuroraVolumes,
        };

        var auroraMapInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _auroraView.VkImageView,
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
            default,
            default,
            default,
            default,
            default, // reflection probe
            default, // screen-space reflections
            default, // transparent layer
            default, // plume colour table
            default, // plume noise
            default, // airstream occlusion map
            default, // water disturbances
            default, // cloud volumes
            default, // cloud shape noise
            default, // cloud detail noise
            default, // cloud map (half-res march target)
            default, // aurora volumes
            default, // aurora map (reduced-res march target)
            default, // cloud hit distance (half-res R32F)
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

            writes[6] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 6,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&skyInfo,
            };

            writes[7] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 7,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&pointShadowInfo,
            };

            writes[8] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 8,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&hdrSceneInfo,
            };

            writes[9] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 9,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageBuffer,
                BufferInfo = (VkDescriptorBufferInfo*)&particleBufferInfo,
            };

            writes[10] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 10,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&depthInfo,
            };

            writes[11] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 11,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&reflectionInfo,
            };

            writes[12] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 12,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&probeInfo,
            };

            writes[13] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 13,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&ssrInfo,
            };

            writes[14] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 14,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&transparentInfo,
            };

            writes[15] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 15,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&plumeSpectrumInfo,
            };

            writes[16] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 16,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&plumeNoiseInfo,
            };

            writes[17] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 17,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&airstreamInfo,
            };

            writes[18] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 18,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageBuffer,
                BufferInfo = (VkDescriptorBufferInfo*)&waterDisturbanceInfo,
            };

            writes[19] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 19,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageBuffer,
                BufferInfo = (VkDescriptorBufferInfo*)&cloudVolumeInfo,
            };

            writes[20] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 20,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&cloudShapeInfo,
            };

            writes[21] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 21,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&cloudDetailInfo,
            };

            writes[22] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 22,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&cloudMapInfo,
            };

            writes[23] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 23,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageBuffer,
                BufferInfo = (VkDescriptorBufferInfo*)&auroraBufferInfo,
            };

            writes[24] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 24,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&auroraMapInfo,
            };

            writes[25] = new VkWriteDescriptorSet
            {
                DstSet = _descriptorSet,
                DstBinding = 25,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&cloudDistInfo,
            };

            _device.UpdateDescriptorSets(writes, []);
        }

        // Mirror pass set: a copy of the frame set with its own uniform buffer, so the reflection pass can use
        // a different camera without duplicating every binding by hand.
        _mirrorDescriptorSet = _device.AllocateDescriptorSet(_descriptorPool, setLayoutEx);

        var descriptorCopies = new VkCopyDescriptorSet[26];
        for (var binding = 0; binding < descriptorCopies.Length; binding++)
        {
            descriptorCopies[binding] = new VkCopyDescriptorSet
            {
                SrcSet = _descriptorSet,
                SrcBinding = binding,
                SrcArrayElement = 0,
                DstSet = _mirrorDescriptorSet,
                DstBinding = binding,
                DstArrayElement = 0,
                DescriptorCount = binding == 2 ? MaxTextures : 1,
            };
        }

        var mirrorBufferInfo = new VkDescriptorBufferInfo
        {
            Buffer = _mirrorUniformBuffer,
            Offset = new ByteSize64(0),
            Range = ByteSize.Of<FrameUniforms>(),
        };

        Span<VkWriteDescriptorSet> mirrorWrites =
        [
            new()
            {
                DstSet = _mirrorDescriptorSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.UniformBuffer,
                BufferInfo = (VkDescriptorBufferInfo*)&mirrorBufferInfo,
            },
        ];

        _device.UpdateDescriptorSets(mirrorWrites, descriptorCopies);

        // Probe capture set: another copy of the frame set, backed by the probe's own uniform buffer.
        _probeDescriptorSet = _device.AllocateDescriptorSet(_descriptorPool, setLayoutEx);

        var probeCopies = new VkCopyDescriptorSet[26];
        for (var binding = 0; binding < probeCopies.Length; binding++)
        {
            probeCopies[binding] = new VkCopyDescriptorSet
            {
                SrcSet = _descriptorSet,
                SrcBinding = binding,
                SrcArrayElement = 0,
                DstSet = _probeDescriptorSet,
                DstBinding = binding,
                DstArrayElement = 0,
                DescriptorCount = binding == 2 ? MaxTextures : 1,
            };
        }

        var probeBufferInfo = new VkDescriptorBufferInfo
        {
            Buffer = _probeUniformBuffer,
            Offset = new ByteSize64(0),
            Range = ByteSize.Of<FrameUniforms>(),
        };

        Span<VkWriteDescriptorSet> probeWrites =
        [
            new()
            {
                DstSet = _probeDescriptorSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.UniformBuffer,
                BufferInfo = (VkDescriptorBufferInfo*)&probeBufferInfo,
            },
        ];

        _device.UpdateDescriptorSets(probeWrites, probeCopies);

        _descriptorsReady = true;

        // The plume solver owns its own layouts and compute pipelines, and the plume draw pipelines below need the
        // per-engine volume set, so it has to exist before them.
        CreatePlumeSolver();

        // The Waterfall path shares set 0 with everything else, so it only needs its own pipeline layout, mesh and
        // 160-byte push range; building it here keeps the two plume renderers side by side.
        CreateWaterfallPlume();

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
                Presets.ShaderStage.Fragment(
                    Compile(
                        ShaderSources.PbrFragment(_sampleCount != VkSampleCountFlags._1Bit),
                        ShaderKind.FragmentShader
                    )
                ),
            ],
            null
        );

        // Masked-material variant for MSAA: alpha-to-coverage needs the fragment shader to write a coverage
        // fraction instead of discarding (see PbrFragment). Only built when the scene target is multisampled;
        // single-sample quality keeps the plain discard path.
        ShaderStages? pbrMaskedStages = null;
        if (_sampleCount != VkSampleCountFlags._1Bit)
        {
            pbrMaskedStages = new ShaderStages(
                _device,
                [
                    Presets.ShaderStage.Vertex(Compile(ShaderSources.PbrVertex, ShaderKind.VertexShader)),
                    Presets.ShaderStage.Fragment(Compile(ShaderSources.PbrMaskedFragment(true), ShaderKind.FragmentShader)),
                ],
                null
            );
        }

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

        _shadowMaskedStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.ShadowMaskedVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.ShadowMaskedFragment, ShaderKind.FragmentShader)),
            ],
            null
        );

        // One pipeline layout for every pass: same descriptors, same push constants.
        var objectPushBytes = (int)ByteSize.Of<ObjectConstants>().Bytes;
        var maxPushConstants = (int)_physicalDevice.GetProperties().Limits.MaxPushConstantsSize;
        if (maxPushConstants < objectPushBytes)
        {
            throw new InvalidOperationException(
                $"This device allows {maxPushConstants} bytes of push constants but scene passes need {objectPushBytes} "
                + "(includes the double-single spherical texture origin for precision-free ground detail).");
        }

        var pushRange = new VkPushConstantRange
        {
            // GeometryBit: the Firefly streak pass reads the plasma constants in its geometry stage.
            StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit | VkShaderStageFlags.GeometryBit,
            Offset = new ByteSize32(0),
            Size = new ByteSize32((uint)objectPushBytes),
        };
        var setLayoutHandle = _setLayout;
        var bloomSetLayoutHandle = _bloomSetLayout;
        _pipelineLayout = _device.CreatePipelineLayout(
            [setLayoutHandle, bloomSetLayoutHandle],
            [pushRange],
            null
        );

        var vertexInput = new VertexInput(1, 6).AddBindingWithAttributes<MeshVertex>(0, 0, VkVertexInputRate.Vertex);

        var viewport = new VkViewport { Width = _renderExtent.Width, Height = _renderExtent.Height, MaxDepth = 1 };
        var scissor = new VkRect2D(_renderExtent);
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor,
        };

        // The scene pass targets the HDR image, not the swapchain: the composite pass does the conversion.
        var colorFormat = _hdrFormat;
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

        // Main scene depth is reversed-Z (see Camera.ProjectionReversed): nearer fragments hold larger values,
        // and the scene clears depth to 0 instead of 1. Shadow / mirror / probe targets keep the standard
        // projection and depthState above; only the pipelines that render into the main depth image use this.
        var sceneDepthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = true,
            DepthWriteEnable = true,
            DepthCompareOp = VkCompareOp.GreaterOrEqual,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };

        // Transparent surfaces are depth tested against the opaque pass but must not occlude each other.
        var pbrBlendDepthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = true,
            DepthWriteEnable = false,
            DepthCompareOp = VkCompareOp.GreaterOrEqual,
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

        // Procedural game meshes are wound inconsistently (cylinder caps, landing legs, thin panels), so materials
        // can opt out of back-face culling without paying for it on the whole scene.
        var noCullRaster = mainRaster;
        noCullRaster.CullMode = VkCullModeFlags.None;

        // Shadow cascades: front-face culling plus a constant bias keeps the acne off the near cascade's
        // receivers; the terrain cascades swap to back-face culling (see shadowFarRaster below).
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

        // Terrain cascades: terrain is single-sided heightfield geometry, so front-face culling would remove
        // it from the depth map and there would be no terrain shadows. Render its outward faces instead; the
        // shader's world-scaled normal offset + bias keep the heightfield's own slopes from self-shadowing.
        var shadowFarRaster = shadowRaster;
        shadowFarRaster.CullMode = VkCullModeFlags.BackBit;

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
        var pbrNoCullPipeline = VkPipeline.NullHandle;
        var pbrMaskedPipeline = VkPipeline.NullHandle;
        var pbrMaskedNoCullPipeline = VkPipeline.NullHandle;
        var pbrBlendPipeline = VkPipeline.NullHandle;
        var pbrMirrorPipeline = VkPipeline.NullHandle;
        var skyReflectionPipeline = VkPipeline.NullHandle;
        var probeSkyPipeline = VkPipeline.NullHandle;
        var ssrPipeline = VkPipeline.NullHandle;
        var plumeGlowPipeline = VkPipeline.NullHandle;
        var plumeDistortionPipeline = VkPipeline.NullHandle;
        var shadowPipeline = VkPipeline.NullHandle;
        var shadowFarPipeline = VkPipeline.NullHandle;
        var shadowMaskedPipeline = VkPipeline.NullHandle;
        var shadowMaskedFarPipeline = VkPipeline.NullHandle;
        var pointShadowPipeline = VkPipeline.NullHandle;
        var skyPipeline = VkPipeline.NullHandle;
        var particlePipeline = VkPipeline.NullHandle;
        var plasmaGlowPipeline = VkPipeline.NullHandle;
        var plasmaMeshPipeline = VkPipeline.NullHandle;
        var plasmaStreakPipeline = VkPipeline.NullHandle;
        var airstreamPipeline = VkPipeline.NullHandle;
        var compositePipeline = VkPipeline.NullHandle;
        var atmospherePipeline = VkPipeline.NullHandle;
        var oceanPipeline = VkPipeline.NullHandle;
        var oceanMeshPipeline = VkPipeline.NullHandle;
        var bloomPrefilterPipeline = VkPipeline.NullHandle;
        var bloomDownPipeline = VkPipeline.NullHandle;
        var bloomUpPipeline = VkPipeline.NullHandle;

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
            DepthStencilState = &sceneDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = _pipelineLayout,
        };
        pbrPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, pbrInfo, null);

        var pbrNoCullInfo = pbrInfo;
        pbrNoCullInfo.RasterizationState = &noCullRaster;
        pbrNoCullPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, pbrNoCullInfo, null);

        // Alpha-to-coverage variants for masked materials drawn into the MSAA scene target. The fragment shader
        // writes the coverage fraction (alpha through the cutoff over roughly a pixel) as the output alpha and
        // the hardware turns it into per-sample coverage, so cut-out edges get the same 4x MSAA resolve as
        // geometry. Opaque surfaces must never use these pipelines: their alpha channel is the SSR opt-in mask.
        if (pbrMaskedStages is not null)
        {
            var alphaToCoverageMultisampleState = multisampleState;
            alphaToCoverageMultisampleState.AlphaToCoverageEnable = true;

            var pbrMaskedInfo = pbrInfo;
            pbrMaskedInfo.StageCount = pbrMaskedStages.Count;
            pbrMaskedInfo.Stages = pbrMaskedStages;
            pbrMaskedInfo.MultisampleState = &alphaToCoverageMultisampleState;
            pbrMaskedPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, pbrMaskedInfo, null);

            var pbrMaskedNoCullInfo = pbrMaskedInfo;
            pbrMaskedNoCullInfo.RasterizationState = &noCullRaster;
            pbrMaskedNoCullPipeline = _device.CreateGraphicsPipeline(
                VkPipelineCache.NullHandle,
                pbrMaskedNoCullInfo,
                null
            );
        }

        // Blend-mode variant: same shaders and depth test, but alpha blending and no depth writes. It renders
        // into the separate transparent target, whose alpha accumulates coverage for the composite.
        var transparentBlendAttachment = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.SrcAlpha,
            DstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask =
                VkColorComponentFlags.RBit
                | VkColorComponentFlags.GBit
                | VkColorComponentFlags.BBit
                | VkColorComponentFlags.ABit,
        };
        var transparentBlend = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &transparentBlendAttachment,
        };

        var pbrBlendInfo = pbrInfo;
        pbrBlendInfo.ColorBlendState = &transparentBlend;
        pbrBlendInfo.DepthStencilState = &pbrBlendDepthState;
        pbrBlendPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, pbrBlendInfo, null);

        // Mirror pass variants: same shaders, single-sample target, no culling. The reflected camera sees
        // surfaces from the other side, where winding is not a reliable occlusion test.
        var reflectionFormat = _hdrFormat;
        var reflectionRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &reflectionFormat,
            DepthAttachmentFormat = VkFormat.D32SFloat,
        };

        var mirrorRaster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1,
        };

        var pbrMirrorInfo = pbrInfo;
        pbrMirrorInfo.Next = &reflectionRendering;
        pbrMirrorInfo.RasterizationState = &mirrorRaster;
        pbrMirrorInfo.MultisampleState = Presets.Multisample.None;
        // Mirror / probe targets keep the standard projection and depth range.
        pbrMirrorInfo.DepthStencilState = &depthState;
        pbrMirrorPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, pbrMirrorInfo, null);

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

        var shadowFarPipelineInfo = shadowInfo;
        shadowFarPipelineInfo.RasterizationState = &shadowFarRaster;
        shadowFarPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, shadowFarPipelineInfo, null);

        // Masked casters get the same depth state and bias, plus a fragment stage that discards cut-out texels.
        var shadowMaskedInfo = shadowInfo;
        shadowMaskedInfo.StageCount = _shadowMaskedStages.Count;
        shadowMaskedInfo.Stages = _shadowMaskedStages;
        shadowMaskedPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, shadowMaskedInfo, null);

        var shadowMaskedFarInfo = shadowMaskedInfo;
        shadowMaskedFarInfo.RasterizationState = &shadowFarRaster;
        shadowMaskedFarPipeline = _device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            shadowMaskedFarInfo,
            null
        );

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

        _probeSkyStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.ProbeSkyFragment, ShaderKind.FragmentShader)),
            ],
            null
        );

        _ssrStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(
                        ShaderSources.SsReflectionFragment(_sampleCount != VkSampleCountFlags._1Bit),
                        ShaderKind.FragmentShader
                    )
                ),
            ],
            null
        );

        var multisampledDepth = _sampleCount != VkSampleCountFlags._1Bit;

        _plumeGlowStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.PlumeVolumeVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(ShaderSources.PlumeGlowFragment(multisampledDepth), ShaderKind.FragmentShader)
                ),
            ],
            null
        );

        _plumeDistortionStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.PlumeVolumeVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(ShaderSources.PlumeDistortionFragment(multisampledDepth), ShaderKind.FragmentShader)
                ),
            ],
            null
        );

        _particleStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.ParticleVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(
                        ShaderSources.ParticleFragment(_sampleCount != VkSampleCountFlags._1Bit),
                        ShaderKind.FragmentShader
                    )
                ),
            ],
            null
        );

        _plasmaMeshStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.PlasmaMeshVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.PlasmaMeshFragment, ShaderKind.FragmentShader)),
            ],
            null
        );

        _airstreamStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.AirstreamVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.AirstreamFragment, ShaderKind.FragmentShader)),
            ],
            null
        );

        // Firefly MainPass port: vertex -> geometry (ribbon extrusion) -> fragment.
        _plasmaStreakStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.PlasmaStreakVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Geometry(Compile(ShaderSources.PlasmaStreakGeometry, ShaderKind.GeometryShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.PlasmaStreakFragment, ShaderKind.FragmentShader)),
            ],
            null
        );

        _atmosphereStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(ShaderSources.AtmosphereFragment(multisampledDepth), ShaderKind.FragmentShader)
                ),
            ],
            null
        );

        _compositeStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(
                        ShaderSources.CompositeFragment(_sampleCount != VkSampleCountFlags._1Bit),
                        ShaderKind.FragmentShader
                    )
                ),
            ],
            null
        );

        _oceanStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(
                        ShaderSources.OceanFragment(multisampledDepth, quality == RenderQuality.Low),
                        ShaderKind.FragmentShader
                    )
                ),
            ],
            null
        );

        _oceanMeshStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.OceanMeshVertex(), ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(
                        ShaderSources.OceanMeshFragment(multisampledDepth, quality == RenderQuality.Low),
                        ShaderKind.FragmentShader
                    )
                ),
            ],
            null
        );

        _cloudStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(
                        ShaderSources.CloudFragment(multisampledDepth, quality == RenderQuality.Low),
                        ShaderKind.FragmentShader
                    )
                ),
            ],
            null
        );

        _cloudCompositeStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(
                        ShaderSources.CloudCompositeFragment(multisampledDepth),
                        ShaderKind.FragmentShader
                    )
                ),
            ],
            null
        );

        _auroraStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(
                        ShaderSources.AuroraFragment(multisampledDepth, quality == RenderQuality.Low),
                        ShaderKind.FragmentShader
                    )
                ),
            ],
            null
        );

        _auroraCompositeStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    Compile(ShaderSources.AuroraCompositeFragment, ShaderKind.FragmentShader)
                ),
            ],
            null
        );

        // Bloom chain stages: threshold, downsample, upsample. They share the full-screen vertex shader.
        _bloomPrefilterStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.BloomPrefilterFragment, ShaderKind.FragmentShader)),
            ],
            null
        );

        _bloomDownStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.BloomDownFragment, ShaderKind.FragmentShader)),
            ],
            null
        );

        _bloomUpStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.BloomUpFragment, ShaderKind.FragmentShader)),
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

        // The mirror pass needs a single-sample sky pipeline as well: the reflection target is half resolution
        // and single sample, and pipeline sample counts must match their attachments.
        var skyReflectionInfo = skyPipelineInfo;
        skyReflectionInfo.Next = &reflectionRendering;
        skyReflectionInfo.RasterizationState = &mirrorRaster;
        skyReflectionInfo.MultisampleState = Presets.Multisample.None;
        skyReflectionPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, skyReflectionInfo, null);

        var probeSkyInfo = skyReflectionInfo;
        probeSkyInfo.StageCount = _probeSkyStages.Count;
        probeSkyInfo.Stages = _probeSkyStages;
        probeSkyPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, probeSkyInfo, null);

        // Screen-space reflection pass: full-screen, no depth attachment, samples the resolved colour and depth.
        var ssrRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &colorFormat,
            DepthAttachmentFormat = VkFormat.Undefined,
        };

        var ssrPipelineInfo = new VkGraphicsPipelineCreateInfo
        {
            DynamicState = &dynamicState,
            Next = &ssrRendering,
            StageCount = _ssrStages.Count,
            Stages = _ssrStages,
            VertexInputState = default,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = &skyRaster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &skyDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = _pipelineLayout,
        };
        ssrPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, ssrPipelineInfo, null);


        // Particles: additive, depth tested but not written, so embers are occluded by geometry without
        // carving holes into the depth buffer. Additive blending needs no sorting.
        var particleDepthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = true,
            DepthWriteEnable = false,
            DepthCompareOp = VkCompareOp.GreaterOrEqual,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };

        var particleBlendAttachment = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.One,
            DstColorBlendFactor = VkBlendFactor.One,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.Zero,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask =
                VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit,
        };
        var particleBlend = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &particleBlendAttachment,
        };

        var particleRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &colorFormat,
            DepthAttachmentFormat = VkFormat.D32SFloat,
        };

        var particlePipelineInfo = new VkGraphicsPipelineCreateInfo
        {
            DynamicState = &dynamicState,
            Next = &particleRendering,
            StageCount = _particleStages.Count,
            Stages = _particleStages,
            VertexInputState = default,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = &skyRaster,
            MultisampleState = &multisampleState,
            DepthStencilState = &particleDepthState,
            ColorBlendState = &particleBlend,
            Layout = _pipelineLayout,
        };
        particlePipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, particlePipelineInfo, null);

        // Firefly-style reentry plasma passes: the vessel's own meshes redrawn additively (depth-tested against the
// reversed-Z main depth so holes and the far side stay occluded). Glow/trails/bow-shock/wrap are selected by
// the push-constant mode; the airstream depth map (binding 17) drives visibility.
        var plasmaDepthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = true,
            DepthWriteEnable = false,
            DepthCompareOp = VkCompareOp.GreaterOrEqual,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };
        var plasmaRaster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1,
        };
        var plasmaPipelineInfo = particlePipelineInfo;
        plasmaPipelineInfo.StageCount = _plasmaMeshStages.Count;
        plasmaPipelineInfo.Stages = _plasmaMeshStages;
        plasmaPipelineInfo.VertexInputState = vertexInput;
        plasmaPipelineInfo.RasterizationState = &plasmaRaster;
        plasmaPipelineInfo.DepthStencilState = &plasmaDepthState;
        plasmaMeshPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, plasmaPipelineInfo, null);

        // Firefly GlowPass blends with alpha (premultiplied: One / OneMinusSrcAlpha) so the windward skin is
        // covered by glowing plasma rather than tinted on top of the hull colour.
        var plasmaGlowBlendAttachment = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.One,
            DstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask =
                VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit,
        };
        var plasmaGlowBlend = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &plasmaGlowBlendAttachment,
        };
        var plasmaGlowPipelineInfo = plasmaPipelineInfo;
        plasmaGlowPipelineInfo.ColorBlendState = &plasmaGlowBlend;
        plasmaGlowPipeline = _device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            plasmaGlowPipelineInfo,
            null
        );

        // Firefly MainPass port: same raster/depth/blend state, vertex + geometry + fragment stages.
        var plasmaStreakInfo = plasmaPipelineInfo;
        plasmaStreakInfo.StageCount = _plasmaStreakStages.Count;
        plasmaStreakInfo.Stages = _plasmaStreakStages;
        plasmaStreakPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, plasmaStreakInfo, null);

        // Airstream occlusion map pass: orthographic view straight down the wind, R32F flow depth + own depth
        // buffer (standard near=0 compare, clear 1), no blending, no culling so thin panels still occlude.
        var airstreamFormat = VkFormat.R32SFloat;
        var airstreamRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &airstreamFormat,
            DepthAttachmentFormat = VkFormat.D32SFloat,
        };
        var airstreamViewport = new VkViewport
        {
            Width = ShaderSources.AirstreamMapSize,
            Height = ShaderSources.AirstreamMapSize,
            MaxDepth = 1,
        };
        var airstreamScissor = new VkRect2D(new VkExtent2D(ShaderSources.AirstreamMapSize, ShaderSources.AirstreamMapSize));
        var airstreamViewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &airstreamViewport,
            ScissorCount = 1,
            Scissors = &airstreamScissor,
        };
        var airstreamDepthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = true,
            DepthWriteEnable = true,
            DepthCompareOp = VkCompareOp.LessOrEqual,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };
        var airstreamRaster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1,
        };
        var airstreamPipelineInfo = new VkGraphicsPipelineCreateInfo
        {
            DynamicState = &dynamicState,
            Next = &airstreamRendering,
            StageCount = _airstreamStages.Count,
            Stages = _airstreamStages,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &airstreamViewportState,
            RasterizationState = &airstreamRaster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &airstreamDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = _pipelineLayout,
        };
        airstreamPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, airstreamPipelineInfo, null);


        // Rocket plumes: the glow is additive emission drawn in the particle pass (before the resolve); the
        // distortion is drawn with the transparent surfaces, because it refracts the resolved scene.
        var plumeRaster = new VkPipelineRasterizationStateCreateInfo
        {
            DepthClampEnable = false,
            RasterizerDiscardEnable = false,
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            DepthBiasEnable = false,
            LineWidth = 1,
        };

        var plumeDepthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = true,
            DepthWriteEnable = false,
            DepthCompareOp = VkCompareOp.GreaterOrEqual,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };

        var plumeGlowBlendAttachment = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.One,
            DstColorBlendFactor = VkBlendFactor.One,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.Zero,
            DstAlphaBlendFactor = VkBlendFactor.One,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit,
        };
        var plumeGlowBlend = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &plumeGlowBlendAttachment,
        };

        var plumeDistortionBlendAttachment = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.SrcAlpha,
            DstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask =
                VkColorComponentFlags.RBit
                | VkColorComponentFlags.GBit
                | VkColorComponentFlags.BBit
                | VkColorComponentFlags.ABit,
        };
        var plumeDistortionBlend = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &plumeDistortionBlendAttachment,
        };

        var plumeGlowInfo = new VkGraphicsPipelineCreateInfo
        {
            DynamicState = &dynamicState,
            Next = &particleRendering,
            StageCount = _plumeGlowStages.Count,
            Stages = _plumeGlowStages,
            VertexInputState = default,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = &plumeRaster,
            MultisampleState = &multisampleState,
            DepthStencilState = &plumeDepthState,
            ColorBlendState = &plumeGlowBlend,
            Layout = _plumePipelineLayout,
        };
        plumeGlowPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, plumeGlowInfo, null);

        var plumeDistortionInfo = plumeGlowInfo;
        plumeDistortionInfo.StageCount = _plumeDistortionStages.Count;
        plumeDistortionInfo.Stages = _plumeDistortionStages;
        plumeDistortionInfo.ColorBlendState = &plumeDistortionBlend;
        plumeDistortionPipeline = _device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            plumeDistortionInfo,
            null
        );
        // Composite: samples the resolved HDR image, applies exposure, ACES and the sRGB transfer, and writes
        // the swapchain image. Single sample, no depth attachment.
        var compositeFormat = _format;
        var compositeRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &compositeFormat,
            DepthAttachmentFormat = VkFormat.Undefined,
        };

        var compositeDepthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = false,
            DepthWriteEnable = false,
            DepthCompareOp = VkCompareOp.Always,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };

        var compositePipelineInfo = new VkGraphicsPipelineCreateInfo
        {
            DynamicState = &dynamicState,
            Next = &compositeRendering,
            StageCount = _compositeStages.Count,
            Stages = _compositeStages,
            VertexInputState = default,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = &skyRaster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &compositeDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = _pipelineLayout,
        };
        compositePipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, compositePipelineInfo, null);

        // Atmosphere pass: fullscreen scattering applied to the opaque scene BEFORE additive FX draws, into the
        // working HDR target (sample count follows the quality preset like the scene target).
        var atmosphereRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &colorFormat,
            DepthAttachmentFormat = VkFormat.Undefined,
        };
        var atmospherePipelineInfo = compositePipelineInfo;
        atmospherePipelineInfo.Next = &atmosphereRendering;
        atmospherePipelineInfo.StageCount = _atmosphereStages.Count;
        atmospherePipelineInfo.Stages = _atmosphereStages;
        atmospherePipelineInfo.MultisampleState = &multisampleState;
        atmospherePipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, atmospherePipelineInfo, null);

        // Ocean pass: fullscreen analytic sea surface drawn after the atmosphere pass into the working HDR
        // target. Premultiplied coverage blend so the analytic sphere silhouette and the waterline fade over
        // one pixel; single-sample state matches the atmosphere pass (it writes the same target).
        var oceanBlendAttachment = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.One,
            DstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask =
                VkColorComponentFlags.RBit
                | VkColorComponentFlags.GBit
                | VkColorComponentFlags.BBit
                | VkColorComponentFlags.ABit,
        };
        var oceanBlend = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &oceanBlendAttachment,
        };
        var oceanPipelineInfo = atmospherePipelineInfo;
        oceanPipelineInfo.StageCount = _oceanStages.Count;
        oceanPipelineInfo.Stages = _oceanStages;
        oceanPipelineInfo.ColorBlendState = &oceanBlend;
        oceanPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, oceanPipelineInfo, null);

        // Mesh ocean pipeline: same blend/pass state, but draws the polar grid with a 2-float vertex input.
        var oceanMeshVertexInput = new VertexInput(1, 2).AddBindingWithAttributes<OceanGridVertex>(0, 0, VkVertexInputRate.Vertex);
        var oceanMeshPipelineInfo = oceanPipelineInfo;
        oceanMeshPipelineInfo.StageCount = _oceanMeshStages.Count;
        oceanMeshPipelineInfo.Stages = _oceanMeshStages;
        oceanMeshPipelineInfo.VertexInputState = oceanMeshVertexInput;
        oceanMeshPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, oceanMeshPipelineInfo, null);

        // Cloud pass: half-resolution march into the single-sample cloud targets (the device HDR format, RGBA16F,
        // which is guaranteed blendable here): premultiplied colour + hit distance scaled by 1/16 in the red
        // channel (MIN blend so stacked decks keep the nearest cloud). The composite pass upsamples both.
        VkFormat* cloudFormats = stackalloc VkFormat[2];
        cloudFormats[0] = _hdrFormat;
        cloudFormats[1] = _hdrFormat;
        VkPipelineColorBlendAttachmentState* cloudBlendAttachments =
            stackalloc VkPipelineColorBlendAttachmentState[2];
        cloudBlendAttachments[0] = oceanBlendAttachment;
        cloudBlendAttachments[1] = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.One,
            DstColorBlendFactor = VkBlendFactor.One,
            ColorBlendOp = VkBlendOp.Min,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.One,
            AlphaBlendOp = VkBlendOp.Min,
            ColorWriteMask = VkColorComponentFlags.RBit,
        };
        var cloudBlend = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 2,
            Attachments = cloudBlendAttachments,
        };
        var cloudRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 2,
            ColorAttachmentFormats = cloudFormats,
            DepthAttachmentFormat = VkFormat.Undefined,
        };
        var cloudPipelineInfo = compositePipelineInfo;
        cloudPipelineInfo.Next = &cloudRendering;
        cloudPipelineInfo.StageCount = _cloudStages.Count;
        cloudPipelineInfo.Stages = _cloudStages;
        cloudPipelineInfo.MultisampleState = Presets.Multisample.None;
        cloudPipelineInfo.ColorBlendState = &cloudBlend;
        _cloudPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, cloudPipelineInfo, null);

        var cloudCompositeInfo = oceanPipelineInfo;
        cloudCompositeInfo.StageCount = _cloudCompositeStages.Count;
        cloudCompositeInfo.Stages = _cloudCompositeStages;
        _cloudCompositePipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, cloudCompositeInfo, null);

        // Aurora pass: reduced-resolution march into a single-sample RGBA16F emission target (no blend; empty
        // pixels stay cleared), then an additive (ONE / ONE) fullscreen composite over the working HDR target
        // with the same MSAA-matching state as the cloud composite. Alpha is left untouched (RGB write mask).
        var auroraRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &colorFormat,
            DepthAttachmentFormat = VkFormat.Undefined,
        };
        var auroraPipelineInfo = compositePipelineInfo;
        auroraPipelineInfo.Next = &auroraRendering;
        auroraPipelineInfo.StageCount = _auroraStages.Count;
        auroraPipelineInfo.Stages = _auroraStages;
        auroraPipelineInfo.MultisampleState = Presets.Multisample.None;
        auroraPipelineInfo.ColorBlendState = Presets.BlendState.BlendNone;
        _auroraPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, auroraPipelineInfo, null);

        var auroraBlendAttachment = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.One,
            DstColorBlendFactor = VkBlendFactor.One,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.Zero,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit,
        };
        var auroraBlend = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &auroraBlendAttachment,
        };
        var auroraCompositeInfo = oceanPipelineInfo;
        auroraCompositeInfo.StageCount = _auroraCompositeStages.Count;
        auroraCompositeInfo.Stages = _auroraCompositeStages;
        auroraCompositeInfo.ColorBlendState = &auroraBlend;
        _auroraCompositePipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, auroraCompositeInfo, null);

        // Bloom chain: prefilter and downsample overwrite their target, upsample adds into the level below.
        var bloomRendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &colorFormat,
            DepthAttachmentFormat = VkFormat.Undefined,
        };

        var bloomDepthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = false,
            DepthWriteEnable = false,
            DepthCompareOp = VkCompareOp.Always,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };

        var bloomUpBlendAttachment = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.One,
            DstColorBlendFactor = VkBlendFactor.One,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.Zero,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit,
        };
        var bloomUpBlend = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &bloomUpBlendAttachment,
        };

        var bloomPrefilterInfo = new VkGraphicsPipelineCreateInfo
        {
            DynamicState = &dynamicState,
            Next = &bloomRendering,
            StageCount = _bloomPrefilterStages.Count,
            Stages = _bloomPrefilterStages,
            VertexInputState = default,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            RasterizationState = &skyRaster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &bloomDepthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = _pipelineLayout,
        };
        bloomPrefilterPipeline = _device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            bloomPrefilterInfo,
            null
        );

        var bloomDownInfo = bloomPrefilterInfo;
        bloomDownInfo.StageCount = _bloomDownStages.Count;
        bloomDownInfo.Stages = _bloomDownStages;
        bloomDownPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, bloomDownInfo, null);

        var bloomUpInfo = bloomPrefilterInfo;
        bloomUpInfo.StageCount = _bloomUpStages.Count;
        bloomUpInfo.Stages = _bloomUpStages;
        bloomUpInfo.ColorBlendState = &bloomUpBlend;
        bloomUpPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, bloomUpInfo, null);
        }

        _pbrPipeline = pbrPipeline;
        _pbrNoCullPipeline = pbrNoCullPipeline;
        _pbrMaskedPipeline = pbrMaskedPipeline;
        _pbrMaskedNoCullPipeline = pbrMaskedNoCullPipeline;
        _pbrMaskedStages = pbrMaskedStages;
        _pbrBlendPipeline = pbrBlendPipeline;
        _pbrMirrorPipeline = pbrMirrorPipeline;
        _skyReflectionPipeline = skyReflectionPipeline;
        _probeSkyPipeline = probeSkyPipeline;
        _ssrPipeline = ssrPipeline;
        _plumeGlowPipeline = plumeGlowPipeline;
        _plumeDistortionPipeline = plumeDistortionPipeline;
        _shadowPipeline = shadowPipeline;
        _shadowFarPipeline = shadowFarPipeline;
        _shadowMaskedPipeline = shadowMaskedPipeline;
        _shadowMaskedFarPipeline = shadowMaskedFarPipeline;
        _pointShadowPipeline = pointShadowPipeline;
        _skyPipeline = skyPipeline;
        _particlePipeline = particlePipeline;
        _plasmaMeshPipeline = plasmaMeshPipeline;
        _plasmaGlowPipeline = plasmaGlowPipeline;
        _plasmaStreakPipeline = plasmaStreakPipeline;
        _airstreamPipeline = airstreamPipeline;
        _atmospherePipeline = atmospherePipeline;
        _oceanPipeline = oceanPipeline;
        _oceanMeshPipeline = oceanMeshPipeline;
        CreateOceanGrid();
        _compositePipeline = compositePipeline;
        _bloomPrefilterPipeline = bloomPrefilterPipeline;
        _bloomDownPipeline = bloomDownPipeline;
        _bloomUpPipeline = bloomUpPipeline;

        // SMAA 1x post-process targets/pipelines/lookup tables. Built after the samplers and descriptor machinery
        // exist; the swapchain-sized targets themselves were created in CreateSwapchainResources.
        CreateSmaa((glsl, kind) => Compile(glsl, kind));

        // Screen-space overlay lines: orbit charts, transfer arcs, stars and markers. Projected on the CPU, so the
        // pass only needs the vertex stream and the scene depth image.
        CreateLinePass(
            glsl => Compile(glsl, ShaderKind.VertexShader),
            glsl => Compile(glsl, ShaderKind.FragmentShader)
        );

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

        // IBL bake last: it needs the compiled bake pipelines, and everything it writes is already bound by the
        // descriptor set written above.
        CreateIblPipelines();
        BakeIbl(keyLightDirection);

        var sampleText = quality == RenderQuality.Low
            ? "low quality (no MSAA)"
            : _sampleCount == VkSampleCountFlags._4Bit
                ? "4x MSAA"
                : "no MSAA";
        var antiAliasingText = SupportsSmaa
            ? _startupAntiAliasing == AntiAliasingMode.Smaa1x ? "SMAA 1x post AA" : "SMAA 1x post AA available"
            : "post AA off (MSAA scene)";

        var supersampleText = _renderExtent.Width > _extent.Width
            ? $"SSAA {_renderExtent.Width}x{_renderExtent.Height} -> {_extent.Width}x{_extent.Height}, "
            : "";
        Summary =
            $"{_deviceName} | "
            + $"{_extent.Width}x{_extent.Height}, {_images.Length} swapchain images, {_format}, "
            + supersampleText
            + $"HDR {FormatName(_hdrFormat)} scene target + ACES tonemap + {BloomLevels}-level bloom, "
            + $"PBR + {Scene.MaxShadowCascades}x{ShadowMapSize}px sun shadow cascades + 6x{PointShadowSize}px point shadow + particles, "
            + (_supportsAnisotropy ? "8x anisotropic sampling" : "no anisotropic sampling")
            + ", "
            + sampleText
            + ", "
            + antiAliasingText
            + ", dynamic rendering";
    }

    /// <summary>
    ///     True when the scene targets are single-sampled, which is what the SMAA 1x passes require. False for
    ///     the legacy MSAA path (High + AA Off); requesting <see cref="AntiAliasingMode.Smaa1x" /> there is
    ///     ignored and the composite writes the presentation image directly.
    /// </summary>
    public bool SupportsSmaa => _sampleCount == VkSampleCountFlags._1Bit;

    /// <summary>Short label for the HDR target format, so the startup line says which one was picked.</summary>
    private static string FormatName(VkFormat format) => format switch
    {
        VkFormat.R16G16B16A16SFloat => "RGBA16F",
        VkFormat.R32G32B32A32SFloat => "RGBA32F",
        _ => format.ToString(),
    };

    /// <summary>
    ///     Blocks until the GPU is idle. The host calls this before destroying its own ImGui objects: the last
    ///     submitted frame may still be reading them, and freeing in-flight resources can lose the device.
    /// </summary>
    public void WaitIdle()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _device.WaitIdle();
    }

    /// <summary>
    ///     Rebuilds the swapchain and everything sized to it. No-op when the size did not change unless the
    ///     surface asked for a rebuild (a failed frame or a driver-reported out-of-date), in which case the
    ///     images, semaphores and overlay pass are recreated at the current extent.
    /// </summary>
    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (width <= 0 || height <= 0)
            return;

        var forced = SwapchainOutOfDate;
        if (!forced && width == _extent.Width && height == _extent.Height)
            return;

        _device.WaitIdle();
        SwapchainOutOfDate = false;
        // WaitIdle leaves the submit fence signalled. Clear it before dropping the in-flight flag: the next
        // DrawFrame skips WaitForFence when _frameInFlight is false, and submitting with a signalled fence
        // lets the frame after that overlap (reset/reuse the command buffer while it is still executing),
        // which is exactly what a maximize/fullscreen resize hit: 1-2 frames later VK_ERROR_DEVICE_LOST.
        _device.ResetFences([_frameFence]);
        _frameInFlight = false;

        // The overlay's framebuffers point at the image views being retired, so they go first. The render pass
        // itself survives a same-format resize, which keeps the host's ImGui backend (and its textures) alive.
        DestroyUiFramebuffers();

        foreach (var semaphore in _renderFinished)
            _device.DestroySemaphore(semaphore, null);

        if (_sampleCount != VkSampleCountFlags._1Bit)
        {
            _hdrColorView.Dispose();
            _hdrColorImage.Dispose();
        }

        _hdrResolveView.Dispose();
        _hdrResolveImage.Dispose();

        foreach (var bloomView in _bloomViews)
            bloomView.Dispose();
        foreach (var bloomImage in _bloomImages)
            bloomImage.Dispose();

        _reflectionView.Dispose();
        _reflectionImage.Dispose();
        _reflectionDepthView.Dispose();
        _reflectionDepthImage.Dispose();

        _ssrView.Dispose();
        _ssrImage.Dispose();

        _cloudView.Dispose();
        _cloudImage.Dispose();
        _cloudDepthView.Dispose();
        _cloudDepthImage.Dispose();

        _auroraView.Dispose();
        _auroraImage.Dispose();

        if (_sampleCount != VkSampleCountFlags._1Bit)
        {
            _transparentColorView.Dispose();
            _transparentColorImage.Dispose();
        }

        _transparentResolveView.Dispose();
        _transparentResolveImage.Dispose();

        _depthView.Dispose();
        _depthImage.Dispose();

        DestroySmaaTargets();

        foreach (var imageView in _imageViews)
            _device.DestroyImageView(imageView, null);

        _device.DestroySwapchainKHR(_swapchain, null);

        CreateSwapchainResources(width, height);
        UpdateHdrSceneDescriptor();
        UpdateBloomSourceSets();
        UpdateSmaaDescriptors();
    }

    /// <summary>Re-points every bloom stage at the views that were just recreated. Called after a resize.</summary>
    private void UpdateBloomSourceSets()
    {
        if (!_bloomSetsReady)
            return;

        WriteBloomSource(_bloomPrefilterSet, _hdrResolveView);
        for (var level = 0; level < BloomLevels - 1; level++)
            WriteBloomSource(_bloomDownSets[level], _bloomViews[level]);
        for (var level = 1; level < BloomLevels; level++)
            WriteBloomSource(_bloomUpSets[level - 1], _bloomViews[level]);
        WriteBloomSource(_bloomCompositeSet, _bloomViews[0]);
    }

    /// <summary>Points the composite, particle and mirror passes at the views that were just recreated.</summary>
    private unsafe void UpdateHdrSceneDescriptor()
    {
        if (!_descriptorsReady)
            return;

        var hdrSceneInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _hdrResolveView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var depthInfo = new VkDescriptorImageInfo
        {
            Sampler = _depthSampler,
            ImageView = _depthView.VkImageView,
            ImageLayout = VkImageLayout.DepthReadOnlyOptimal,
        };

        var reflectionInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _reflectionView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var ssrInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _ssrView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var transparentInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _transparentResolveView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var cloudMapInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _cloudView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var cloudDistInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _cloudDepthView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var auroraMapInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _auroraView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        Span<VkWriteDescriptorSet> mainWrites =
        [
            new()
            {
                DstSet = _descriptorSet,
                DstBinding = 8,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&hdrSceneInfo,
            },
            new()
            {
                DstSet = _descriptorSet,
                DstBinding = 10,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&depthInfo,
            },
            new()
            {
                DstSet = _descriptorSet,
                DstBinding = 11,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&reflectionInfo,
            },
            new()
            {
                DstSet = _descriptorSet,
                DstBinding = 13,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&ssrInfo,
            },
            new()
            {
                DstSet = _descriptorSet,
                DstBinding = 14,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&transparentInfo,
            },
            new()
            {
                DstSet = _descriptorSet,
                DstBinding = 22,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&cloudMapInfo,
            },
            new()
            {
                DstSet = _descriptorSet,
                DstBinding = 24,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&auroraMapInfo,
            },
            new()
            {
                DstSet = _descriptorSet,
                DstBinding = 25,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&cloudDistInfo,
            },
        ];

        _device.UpdateDescriptorSets(mainWrites, []);

        // The mirror set was created as a copy, so the same three bindings have to follow the new views.
        Span<VkWriteDescriptorSet> mirrorWrites =
        [
            new()
            {
                DstSet = _mirrorDescriptorSet,
                DstBinding = 8,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&hdrSceneInfo,
            },
            new()
            {
                DstSet = _mirrorDescriptorSet,
                DstBinding = 10,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&depthInfo,
            },
            new()
            {
                DstSet = _mirrorDescriptorSet,
                DstBinding = 11,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&reflectionInfo,
            },
            new()
            {
                DstSet = _mirrorDescriptorSet,
                DstBinding = 13,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&ssrInfo,
            },
            new()
            {
                DstSet = _mirrorDescriptorSet,
                DstBinding = 14,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&transparentInfo,
            },
            new()
            {
                DstSet = _mirrorDescriptorSet,
                DstBinding = 22,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&cloudMapInfo,
            },
            new()
            {
                DstSet = _mirrorDescriptorSet,
                DstBinding = 24,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&auroraMapInfo,
            },
            new()
            {
                DstSet = _mirrorDescriptorSet,
                DstBinding = 25,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&cloudDistInfo,
            },
        ];

        _device.UpdateDescriptorSets(mirrorWrites, []);

        // The probe set was copied too; keep its bindings pointing at live views.
        Span<VkWriteDescriptorSet> probeWrites =
        [
            new()
            {
                DstSet = _probeDescriptorSet,
                DstBinding = 8,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&hdrSceneInfo,
            },
            new()
            {
                DstSet = _probeDescriptorSet,
                DstBinding = 10,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&depthInfo,
            },
            new()
            {
                DstSet = _probeDescriptorSet,
                DstBinding = 11,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&reflectionInfo,
            },
            new()
            {
                DstSet = _probeDescriptorSet,
                DstBinding = 13,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&ssrInfo,
            },
            new()
            {
                DstSet = _probeDescriptorSet,
                DstBinding = 14,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&transparentInfo,
            },
            new()
            {
                DstSet = _probeDescriptorSet,
                DstBinding = 22,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&cloudMapInfo,
            },
            new()
            {
                DstSet = _probeDescriptorSet,
                DstBinding = 24,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&auroraMapInfo,
            },
            new()
            {
                DstSet = _probeDescriptorSet,
                DstBinding = 25,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&cloudDistInfo,
            },
        ];

        _device.UpdateDescriptorSets(probeWrites, []);
    }

    /// <summary>Current swapchain width in pixels, so the app can decide when to resize.</summary>
    public int Width => _extent.Width;

    /// <summary>Current swapchain height in pixels.</summary>
    public int Height => _extent.Height;

    // Preallocated so the frame loop stays allocation free.
    private readonly float4x4[] _pointShadowMatrices = new float4x4[PointShadow.FaceCount];
    private readonly float4x4[] _shadowCascadeMatrices = new float4x4[Scene.MaxShadowCascades];
    private readonly float4x4[] _probeMatrices = new float4x4[6];

    // Blend-mode draw order, filled and insertion-sorted every frame (see TransparentOrder).
    private readonly int[] _transparentIndices = new int[MaxTransparentObjects];
    private readonly float[] _transparentDistances = new float[MaxTransparentObjects];

    private unsafe void* _frameUniformMapped;
    private unsafe void* _mirrorUniformMapped;
    private unsafe void* _probeUniformMapped;
    private unsafe void* _particleMapped;
    private unsafe void* _waterDisturbanceMapped;

    /// <summary>Set when the surface rejected a frame because the window changed; the app rebuilds on the next tick.</summary>
    public bool SwapchainOutOfDate { get; private set; }

    /// <summary>
    ///     Forces a swapchain rebuild on the next frame even when the extent is unchanged. Used when the window
    ///     comes back from minimized: the surface may have been invalidated under the same pixel size, and
    ///     the next acquire/present would otherwise fail (VK_ERROR_OUT_OF_DATE_KHR / suboptimal).
    /// </summary>
    public void MarkSwapchainOutOfDate() => SwapchainOutOfDate = true;

    /// <summary>
    ///     Draws one frame of <paramref name="scene" />, runs the optional 2D overlay and presents it.
    /// </summary>
    public unsafe void DrawFrame(Scene scene, IFrameUi? ui = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (SwapchainOutOfDate)
            return;

        LogPlumeStyle(scene);
        LayerFramePlan verificationPlan = LayerFramePlan.Build(scene, ui is not null);

        var aspect = (float)_extent.Width / _extent.Height;

        // Shadow caster: the first directional light, or none. Cascades are centred on ShadowCenter, share
        // the light direction and grow geometrically from ShadowRadius to ShadowRadiusFar (see ShadowCascades);
        // a far radius at or below the near radius leaves a single cascade.
        var caster = scene.ShadowCaster;
        var cascadeCount = 0;
        var shadowStrength = 0.0f;
        Span<float> cascadeRadii = stackalloc float[Scene.MaxShadowCascades];
        cascadeRadii.Clear();

        if (caster is { } shadowLight)
        {
            cascadeCount = ShadowCascades.ComputeRadii(
                scene.ShadowRadius,
                scene.ShadowRadiusFar,
                scene.ShadowCascadeCount,
                cascadeRadii
            );

            if (cascadeCount > 0)
            {
                var lightDirection = float3.Normalize(shadowLight.Direction);
                shadowStrength = scene.ShadowStrength;
                // A zenith sun is parallel to (0,1,0); any other up would make CreateLookTo degenerate.
                var lightUp = MathF.Abs(lightDirection.Y) > 0.99f
                    ? new float3(1, 0, 0)
                    : new float3(0, 1, 0);

                // Quantise the shared centre to the nearest cascade's texel grid in world space: a lattice
                // that follows the receiver would make every shadow edge crawl as the ship moves. All
                // cascades use the same snapped centre so their boxes stay nested and the blend bands line up.
                var center = scene.ShadowCenter;
                var nearView = float4x4.CreateLookTo(
                    center - (lightDirection * (cascadeRadii[0] * 2.0f)),
                    lightDirection,
                    lightUp
                );
                float4x4.Invert(nearView, out var invNearView);
                var rightWorld = new float4(1, 0, 0, 0) * invNearView;
                var upWorld = new float4(0, 1, 0, 0) * invNearView;
                var lightRight = new float3(rightWorld.X, rightWorld.Y, rightWorld.Z);
                var lightUpAxis = new float3(upWorld.X, upWorld.Y, upWorld.Z);
                var texelWorld = cascadeRadii[0] * 2.0f / ShadowMapSize;
                var centerRight = float3.Dot(center, lightRight);
                var centerUp = float3.Dot(center, lightUpAxis);
                var snappedCenter = center
                    + (lightRight * ((MathF.Round(centerRight / texelWorld) * texelWorld) - centerRight))
                    + (lightUpAxis * ((MathF.Round(centerUp / texelWorld) * texelWorld) - centerUp));

                for (var cascade = 0; cascade < Scene.MaxShadowCascades; cascade++)
                {
                    if (cascade >= cascadeCount)
                    {
                        _shadowCascadeMatrices[cascade] = float4x4.Identity;
                        continue;
                    }

                    var radius = cascadeRadii[cascade];
                    var eye = snappedCenter - (lightDirection * (radius * 2.0f));
                    var lightView = float4x4.CreateLookTo(eye, lightDirection, lightUp);
                    var lightProjection = float4x4.CreateOrthographicOffCenter(
                        -radius,
                        radius,
                        -radius,
                        radius,
                        0.1f,
                        radius * 4.0f
                    );

                    _shadowCascadeMatrices[cascade] = lightView * lightProjection;
                }
            }
        }

        var camera = scene.Camera;
        var forward = float3.Normalize(camera.Target - camera.Position);
        var right = float3.Normalize(float3.Cross(forward, camera.Up));
        var up = float3.Cross(right, forward);

        // Soft particles rebuild world positions from the depth buffer, so the inverse is uploaded alongside.
        // The main scene is reversed-Z (near = 1, far = 0) so distant terrain keeps metre-level depth precision.
        var viewProjection = camera.ViewProjectionReversed(aspect);
        float4x4.Invert(viewProjection, out var invViewProjection);

        // Planar reflection camera: mirror position and target across the plane, keep the projection. The
        // mirrored basis is what the sky pass uses to rebuild view rays for the reflection.
        var planarReflection = scene.PlanarReflectionEnabled;
        var planeHeight = scene.PlanarReflectionHeight;
        var mirrorPosition = new float3(camera.Position.X, (2.0f * planeHeight) - camera.Position.Y, camera.Position.Z);
        var mirrorTarget = new float3(camera.Target.X, (2.0f * planeHeight) - camera.Target.Y, camera.Target.Z);
        var mirrorUp = camera.Up;
        var mirrorForward = float3.Normalize(mirrorTarget - mirrorPosition);
        var mirrorRight = float3.Normalize(float3.Cross(mirrorForward, mirrorUp));
        var mirrorUpCorrected = float3.Cross(mirrorRight, mirrorForward);
        var mirrorViewProjection = float4x4.Identity;

        if (planarReflection)
        {
            var mirrorView = float4x4.CreateLookTo(mirrorPosition, mirrorForward, mirrorUpCorrected);
            mirrorViewProjection = mirrorView * camera.Projection(aspect);
        }

        // A flame is the brightest thing in a launch scene and it moves, so a scene author cannot place a light for
        // it. This is the `engineLight` idea from Waterfall: the plume contributes a point light of its own.
        _lightCountScratch = GatherLights(scene);

        var uniforms = new FrameUniforms
        {
            ViewProjection = viewProjection,
            CameraPosition = new float4(scene.Camera.Position, 1),
            ShadowParams = new float4(1.0f / ShadowMapSize, shadowStrength, cascadeCount, 0),
            Ambient = new float4(scene.Ambient, 0),
            LightCount = new float4(_lightCountScratch, 0, 0, 0),
            CameraForward = new float4(forward, MathF.Tan(camera.FieldOfView * 0.5f)),
            CameraRight = new float4(right, aspect),
            CameraUp = new float4(up, 0),
            PostParams = new float4(
                scene.Exposure,
                1.0f / _renderExtent.Width,
                1.0f / _renderExtent.Height,
                Math.Clamp(scene.SkySunAngularRadius, 1.0e-5f, 0.5f)
            ),
            BloomParams = new float4(
                MathF.Max(scene.BloomThreshold, 0),
                MathF.Max(scene.BloomKnee, 0),
                MathF.Max(scene.BloomIntensity, 0),
                0
            ),
            InvViewProj = invViewProjection,
            EffectParams = new float4(
                MathF.Max(scene.ParticleSoftDistance, 0),
                Math.Clamp(scene.ScreenSpaceReflectionStrength, 0, 1),
                scene.ScreenSpaceReflectionEnabled ? 1 : 0,
                MathF.Max(scene.TransparentRefraction, 0)
            ),
            MirrorViewProjection = mirrorViewProjection,
            MirrorParams = new float4(
                planeHeight,
                0,
                Math.Clamp(scene.PlanarReflectionStrength, 0, 1),
                planarReflection ? 1 : 0
            ),
            ProbeParams = new float4(
                Math.Clamp(scene.ReflectionProbeStrength, 0, 1),
                scene.ReflectionProbeEnabled ? 1 : 0,
                MathF.Max(scene.ReflectionProbeRange, 1),
                ProbeLevels - 1
            ),
            // The sky pass draws the star field and sun disc; the atmosphere pass integrates the atmosphere along
            // each pixel's ray from these scene-wide values. The density is independent of the background mode:
            // the map view keeps its flat chart background (SkyMode.None) but still wants the planet's air (and
            // the ocean / cloud passes read the same params for their aerial perspective). Frames that have no
            // atmosphere (VAB, airless bodies, unfed scenes) leave SkyDensityScale at 0.
            SkyParams = new float4(
                scene.Sky == SkyMode.None ? 0.0f : 1.0f,
                scene.SkyUp.X,
                scene.SkyUp.Y,
                scene.SkyUp.Z
            ),
            AtmosphereParams = new float4(
                MathF.Max(scene.SkyPlanetRadius, 1.0f),
                MathF.Max(scene.SkyAltitude, 0.0f),
                Math.Clamp(scene.SkyDensityScale, 0.0f, 1.0f),
                SkyModel.DepthTrustDistance(scene.Camera.Near)
            ),
            EclipseSphere = scene.EclipseSphere,
            ShadowCascadeRadii = new float4(cascadeRadii[0], cascadeRadii[1], cascadeRadii[2], cascadeRadii[3]),
            ReentryWind = new float4(scene.ReentryWind, 0),
        };

        // Firefly-style plasma instances travel in the frame block (stride 5 vec4 each) so the mesh passes and
        // the airstream depth pass read them without spending push-constant space per instance. The airstream
        // map covers instance 0 (the player vessel); its ortho half-extent must enclose the whole hull.
        {
            int plasmaCount = Math.Min(scene.PlasmaCount, Math.Min(scene.Plasmas.Length, Scene.MaxPlasmas));
            bool airstream = plasmaCount > 0 && scene.Plasmas[0].EntryStrength > 0.004f;
            // `uniforms` is a fixed local struct, so its fixed buffer is already pinned.
            float* plasmaData = uniforms.PlasmaData;
            {
                for (int pi = 0; pi < plasmaCount; pi++)
                {
                    PlasmaInstance plasma = scene.Plasmas[pi];
                    float extent = plasma.AirstreamExtent;
                    int b = pi * 20;
                    plasmaData[b + 0] = plasma.Position.X;
                    plasmaData[b + 1] = plasma.Position.Y;
                    plasmaData[b + 2] = plasma.Position.Z;
                    plasmaData[b + 3] = extent;
                    plasmaData[b + 4] = plasma.Wind.X;
                    plasmaData[b + 5] = plasma.Wind.Y;
                    plasmaData[b + 6] = plasma.Wind.Z;
                    plasmaData[b + 7] = plasma.EntryStrength;
                    plasmaData[b + 8] = plasma.ShipRadius;
                    plasmaData[b + 9] = plasma.ShipHalfLength;
                    plasmaData[b + 10] = plasma.FxState;
                    plasmaData[b + 11] = plasma.Mach;
                    plasmaData[b + 12] = plasma.ShockTemperatureK;
                    plasmaData[b + 13] = scene.PlumeTime;
                    plasmaData[b + 14] = plasma.Seed;
                    plasmaData[b + 15] = plasma.Speed;
                    plasmaData[b + 16] = plasma.ShipAxis.X;
                    plasmaData[b + 17] = plasma.ShipAxis.Y;
                    plasmaData[b + 18] = plasma.ShipAxis.Z;
                    plasmaData[b + 19] = plasma.AngleOfAttackDeg;
                }
            }

            if (airstream)
            {
                PlasmaInstance first = scene.Plasmas[0];
                float reach = MathF.Max(first.AirstreamReach, 0.05f);
                uniforms.AirstreamOriginExtent = new float4(first.Position, first.AirstreamExtent);
                uniforms.AirstreamRange = new float4(-reach, reach, 1.0f / ShaderSources.AirstreamMapSize, 1f);
            }
            else
            {
                uniforms.AirstreamOriginExtent = new float4(0f, 0f, 0f, 1f);
                uniforms.AirstreamRange = new float4(-1f, 1f, 1.0f / ShaderSources.AirstreamMapSize, 0f);
            }
        }

        // The uniforms live on the stack, so the fixed buffer is already pinned.
        var shadowMatrixDestination = uniforms.ShadowViewProjections;
        for (var cascade = 0; cascade < Scene.MaxShadowCascades; cascade++)
            *(float4x4*)(shadowMatrixDestination + (cascade * 16)) = cascade < cascadeCount
                ? _shadowCascadeMatrices[cascade]
                : float4x4.Identity;

        // First point light owns the cube shadow map; the pass below renders it before the main pass.
        var pointLightIndex = -1;
        if (scene.PointShadowEnabled)
        {
            for (var i = 0; i < _sceneLightCount; i++)
            {
                if (_lightsScratch[i].Type == LightType.Point)
                {
                    pointLightIndex = i;
                    break;
                }
            }
        }

        uniforms.PointShadowParams = new float4(
            pointLightIndex,
            pointLightIndex >= 0 ? _lightsScratch[pointLightIndex].Range : 0,
            scene.PointShadowDebug && pointLightIndex >= 0 ? 1 : 0,
            0
        );

        if (pointLightIndex >= 0)
        {
            var pointLight = _lightsScratch[pointLightIndex];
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

        var lightCount = _lightCountScratch;
        for (var i = 0; i < lightCount; i++)
        {
            var light = _lightsScratch[i];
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

        var particleCount = Math.Min(scene.ParticleCount, Math.Min(scene.Particles.Length, MaxParticles));

        if (_frameInFlight)
        {
            _device.WaitForFence(_frameFence, -1);
            _device.ResetFences([_frameFence]);
            _frameInFlight = false;
        }

        // The previous submission (if any) is finished, so meshes the caller retired are safe to free.
        FlushPendingMeshFree();

        // CPU-skinned dynamic meshes stage their vertices during the frame; the mapped buffers are only touched
        // once the fence proves the previous submission is done reading them.
        FlushDirtyDynamicMeshes();

        UploadLines(scene.Lines, scene.LineCount);

        // Upload only after the previous frame's fence has been waited on: the buffers are still in use before
        // that point, and both are persistently mapped host-visible memory.
        *((FrameUniforms*)_frameUniformMapped) = uniforms;
        _allocator.FlushAllocation(_frameUniformAllocation, ByteSize.Zero, ByteSize.Of<FrameUniforms>());

        if (planarReflection)
        {
            // Same constants, mirrored camera: the reflection pass only needs a different view-projection and
            // camera basis, plus the flag that clips geometry below the plane inside the mirror.
            var mirrorUniforms = uniforms;
            mirrorUniforms.ViewProjection = mirrorViewProjection;
            float4x4.Invert(mirrorViewProjection, out var invMirrorViewProjection);
            mirrorUniforms.InvViewProj = invMirrorViewProjection;
            mirrorUniforms.CameraPosition = new float4(mirrorPosition, 1);
            mirrorUniforms.CameraForward = new float4(mirrorForward, MathF.Tan(camera.FieldOfView * 0.5f));
            mirrorUniforms.CameraRight = new float4(mirrorRight, aspect);
            mirrorUniforms.CameraUp = new float4(mirrorUpCorrected, 0);
            mirrorUniforms.MirrorParams = new float4(planeHeight, 1, scene.PlanarReflectionStrength, 0);

            *((FrameUniforms*)_mirrorUniformMapped) = mirrorUniforms;
            _allocator.FlushAllocation(
                _mirrorUniformAllocation,
                ByteSize.Zero,
                ByteSize.Of<FrameUniforms>()
            );
        }

        var probeEnabled = scene.ReflectionProbeEnabled;

        if (probeEnabled)
        {
            PointShadow.BuildMatrices(
                scene.ReflectionProbePosition,
                ProbeNearPlane,
                MathF.Max(scene.ReflectionProbeRange, 1.0f),
                _probeMatrices
            );

            // Same constants, probe camera: face matrices travel in the array the shadow pass already uses,
            // and probe sampling is off during the capture so the probe never reads itself.
            var probeUniforms = uniforms;
            probeUniforms.CameraPosition = new float4(scene.ReflectionProbePosition, 1);
            probeUniforms.ProbeParams = new float4(
                Math.Clamp(scene.ReflectionProbeStrength, 0, 1),
                0,
                MathF.Max(scene.ReflectionProbeRange, 1),
                0
            );

            var probeMatricesDestination = probeUniforms.PointShadowMatrices;
            for (var face = 0; face < 6; face++)
                *(float4x4*)(probeMatricesDestination + (face * 16)) = _probeMatrices[face];

            *((FrameUniforms*)_probeUniformMapped) = probeUniforms;
            _allocator.FlushAllocation(
                _probeUniformAllocation,
                ByteSize.Zero,
                ByteSize.Of<FrameUniforms>()
            );
        }

        if (particleCount > 0)
        {
            scene.Particles.AsSpan(0, particleCount)
                .CopyTo(new Span<ParticleInstance>((void*)_particleMapped, MaxParticles));
            _allocator.FlushAllocation(
                _particleAllocation,
                ByteSize.Zero,
                ByteSize.Of(particleCount * ParticleStride)
            );
        }

        // Water foam sources: 2 vec4s each (center+radius, strength+width+fill). Unused slots are zeroed so
        // the shader can test strength > 0 without a separate count.
        {
            var disturbanceCount = Math.Clamp(scene.WaterDisturbanceCount, 0, MaxWaterDisturbances);
            var disturbanceSlots = (float*)_waterDisturbanceMapped;
            for (var i = 0; i < MaxWaterDisturbances; i++)
            {
                int o = i * 8;
                if (i < disturbanceCount)
                {
                    WaterDisturbance d = scene.WaterDisturbances[i];
                    disturbanceSlots[o + 0] = d.Center.X;
                    disturbanceSlots[o + 1] = d.Center.Y;
                    disturbanceSlots[o + 2] = d.Center.Z;
                    disturbanceSlots[o + 3] = d.Radius;
                    disturbanceSlots[o + 4] = d.Strength;
                    disturbanceSlots[o + 5] = d.Width;
                    disturbanceSlots[o + 6] = d.Fill;
                    disturbanceSlots[o + 7] = d.Seed;
                }
                else
                {
                    for (int k = 0; k < 8; k++)
                        disturbanceSlots[o + k] = 0f;
                }
            }
            _allocator.FlushAllocation(
                _waterDisturbanceAllocation,
                ByteSize.Zero,
                ByteSize.Of(MaxWaterDisturbances * WaterDisturbanceStride)
            );
        }

        // Cloud decks: fixed-size std430 array, rewritten every frame (unused entries zeroed).
        FillCloudVolumes(scene);
        // Aurora shells: same fixed-size SSBO scheme (unused entries zeroed).
        FillAuroraVolumes(scene);

        var imageIndex = -1;

        try
        {
            _device.AcquireNextImageKHR(_swapchain, -1, _imageAvailable, VkFence.NullHandle, out imageIndex);
            _lastImageIndex = imageIndex;

            var swapchainImage = _images[imageIndex];
            _commandBuffer.Reset();
            _commandBuffer.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);

            // The solver runs first: the plume pass later in the frame samples the volumes it just published. The
            // Waterfall path owns no volume and no compute work at all, so the whole chain is skipped for it.
            if (scene.Plume == PlumeStyle.Solver && verificationPlan.DrawPlume)
                RecordPlumeLadder(scene);

            if (verificationPlan.NeedsShadows)
            {
                for (var cascade = 0; cascade < cascadeCount; cascade++)
                    RecordShadowPass(scene, cascade);
            }
            // Firefly-style airstream occlusion map: the plasma passes later in the frame read it.
            if (verificationPlan.NeedsAirstream)
                RecordAirstreamPass(scene);
            if (verificationPlan.NeedsPointShadows)
                RecordPointShadowPass(scene, pointLightIndex);
            if (probeEnabled && verificationPlan.NeedsProbeCapture)
                RecordProbeCapturePass(scene);
            if (planarReflection && verificationPlan.NeedsPlanarReflection)
                RecordReflectionPass(scene);
            RecordScenePass(scene, imageIndex, verificationPlan);
            // The atmosphere pass doubles as the scene -> working HDR copy when scattering is hidden; the particle
            // stage always runs its empty form to resolve the working HDR back for the composite.
            RecordAtmospherePass(scene, verificationPlan.DrawAtmosphere);
            // Aurora shells whose composite sits under the cloud deck (layer 0: camera below the cloud top) are
            // added before the sea/cloud passes so clouds attenuate them with their premultiplied coverage.
            if (verificationPlan.DrawAurora)
                RecordAuroraPass(scene, 0);
            if (verificationPlan.DrawOcean)
                RecordOceanPass(scene);
            if (verificationPlan.DrawClouds)
                RecordCloudPass(scene);
            // Layer 1 (camera above the clouds / bodies without clouds): the aurora is in front of the deck.
            if (verificationPlan.DrawAurora)
                RecordAuroraPass(scene, 1);
            RecordParticlePass(scene, particleCount, verificationPlan);
            if (verificationPlan.DrawLines)
                RecordLinePass();
            // Always run transparent so its target is cleared even when the transparent layer is hidden; the
            // composite unconditionally samples that target.
            RecordTransparentPass(scene, verificationPlan);
            if (scene.ScreenSpaceReflectionEnabled)
                RecordSsReflectionPass();
            if (verificationPlan.DrawBloom)
                RecordBloomPass();
            // SMAA only runs on a single-sample scene (see SupportsSmaa); the legacy MSAA scene ignores it.
            if (scene.AntiAliasing != AntiAliasingMode.Smaa1x || !SupportsSmaa)
            {
                // No post AA: the composite writes the presentation image directly, as before.
                RecordCompositePass(swapchainImage, _imageViews[imageIndex], VkImageLayout.PresentSrcKHR, verificationPlan.DrawBloom);
            }
            else
            {
                // Composite into the off-screen LDR target, then SMAA writes the presentation image.
                RecordCompositePass(_ldrImage.VkImage, _ldrView.VkImageView, VkImageLayout.ShaderReadOnlyOptimal, verificationPlan.DrawBloom);
                RecordSmaaPasses(swapchainImage, imageIndex);
            }
            if (ui is not null && verificationPlan.DrawUi)
                RecordUiPass(ui, imageIndex);

            _commandBuffer.End();

            var signalSemaphore = _renderFinished[imageIndex];
            _queue.Submit(
                [_imageAvailable],
                [VkPipelineStageFlags.ColorAttachmentOutputBit],
                [_commandBuffer],
                [signalSemaphore],
                _frameFence
            );

            _frameInFlight = true;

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
        catch (Exception)
        {
            // A frame that fails while recording was never submitted: the acquired image and its semaphore are
            // still live and the frame fence is unsignalled. Idle, drop the in-flight state and ask for a fresh
            // swapchain; the caller rethrows to its own crash-tolerant loop.
            // Keep the original failure visible: if the device is already lost, WaitIdle throws its own
            // VkResultError here and would otherwise mask what actually went wrong on this frame.
            try
            {
                _device.WaitIdle();
            }
            catch (Exception)
            {
                // Device loss: nothing left to synchronise, and the original exception is the useful one.
            }

            _frameInFlight = false;
            SwapchainOutOfDate = true;

            try
            {
                _device.ResetFences([_frameFence]);
            }
            catch (Exception)
            {
                // Fence reset needs a live device; handled by the next swapchain rebuild after a lost device.
            }

            try
            {
                _commandBuffer.Reset();
            }
            catch (Exception)
            {
                // The buffer may be mid-recording; the swapchain rebuild recreates the sync state anyway.
            }

            throw;
        }
    }

}


