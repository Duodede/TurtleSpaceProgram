using Brutal;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

namespace TSP.Render;

/// <summary>
///     GPU image based lighting bake. The BRDF LUT stays a small CPU table (see <see cref="IblMaps" />), but the
///     sky, the irradiance map and the roughness-prefiltered specular chain are rendered at startup: three
///     full-screen passes over the same procedural sky function, with no descriptor sets at all (the parameters
///     travel in push constants). This replaced a CPU bake that took about a second.
/// </summary>
public sealed partial class VulkanRenderer
{
    private const int SkyWidth = 1024;
    private const int SkyHeight = 512;
    private const int IrradianceWidth = 32;
    private const int IrradianceHeight = 16;
    private const int PrefilteredWidth = 512;
    private const int PrefilteredHeight = 256;
    private const int PrefilteredLevels = 8;

    /// <summary>Sample counts of the bake stages: cosine hemisphere for irradiance, GGX for each prefilter mip.</summary>
    private const int IrradianceSamples = 256;

    private const int PrefilterSamples = 64;

    private ImageEx _iblSkyImage;
    private ImageViewEx _iblSkyView;
    private VkSampler _iblSkySampler;
    private ImageEx _iblIrradianceImage;
    private ImageViewEx _iblIrradianceView;
    private VkSampler _iblIrradianceSampler;
    private ImageEx _iblPrefilteredImage;
    private ImageViewEx _iblPrefilteredView;
    private VkSampler _iblPrefilteredSampler;
    private readonly ImageViewEx[] _iblPrefilteredLevelViews = new ImageViewEx[PrefilteredLevels];
    private VkPipelineLayout _iblBakeLayout;
    private VkPipeline _iblSkyPipeline;
    private VkPipeline _iblIrradiancePipeline;
    private VkPipeline _iblPrefilterPipeline;
    // Assigned by CreateIblPipelines, which the constructor calls before baking.
    private ShaderStages _iblSkyStages = null!;
    private ShaderStages _iblIrradianceStages = null!;
    private ShaderStages _iblPrefilterStages = null!;

    /// <summary>Push constants of the bake stages; matches the <c>Bake</c> block in <see cref="ShaderSources" />.</summary>
    private struct BakeConstants
    {
        public float4 SunDirection;
        public float4 Params;
    }

    /// <summary>Creates the empty HDR IBL targets. Their contents come from <see cref="BakeIbl" />.</summary>
    private void CreateIblTextures()
    {
        _iblSkyImage = CreateIblImage("ibl-sky", SkyWidth, SkyHeight, 1);
        _iblSkyView = _iblSkyImage.CreateImageView(
            VkImageViewType._2D,
            _iblSkyImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );
        _iblSkySampler = CreateSampler(TextureSampler.Equirectangular);
        _skyMap = new GpuTexture(_iblSkyImage, _iblSkyView, _iblSkySampler);

        _iblIrradianceImage = CreateIblImage("ibl-irradiance", IrradianceWidth, IrradianceHeight, 1);
        _iblIrradianceView = _iblIrradianceImage.CreateImageView(
            VkImageViewType._2D,
            _iblIrradianceImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );
        _iblIrradianceSampler = CreateSampler(TextureSampler.Equirectangular);
        _irradianceMap = new GpuTexture(_iblIrradianceImage, _iblIrradianceView, _iblIrradianceSampler);

        _iblPrefilteredImage = CreateIblImage(
            "ibl-prefiltered",
            PrefilteredWidth,
            PrefilteredHeight,
            PrefilteredLevels
        );
        _iblPrefilteredView = _iblPrefilteredImage.CreateImageView(
            VkImageViewType._2D,
            _iblPrefilteredImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );
        _iblPrefilteredSampler = CreateSampler(TextureSampler.Equirectangular);
        _prefilteredMap = new GpuTexture(_iblPrefilteredImage, _iblPrefilteredView, _iblPrefilteredSampler);

        for (var level = 0; level < PrefilteredLevels; level++)
        {
            _iblPrefilteredLevelViews[level] = _iblPrefilteredImage.CreateImageView(
                VkImageViewType._2D,
                new VkImageSubresourceRange
                {
                    AspectMask = VkImageAspectFlags.ColorBit,
                    BaseMipLevel = level,
                    LevelCount = 1,
                    BaseArrayLayer = 0,
                    LayerCount = 1,
                },
                null
            );
        }
    }

    private ImageEx CreateIblImage(string name, int width, int height, int mipLevels) =>
        _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = name,
                ImageType = VkImageType._2D,
                ImageFormat = VkFormat.R16G16B16A16SFloat,
                ImageExtent = new VkExtent3D(width, height, 1),
                ImageMipLevels = mipLevels,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );

    /// <summary>Builds the three bake pipelines. They share the push-constant-only layout.</summary>
    private unsafe void CreateIblPipelines()
    {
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

        _iblSkyStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.IblBakeSky, ShaderKind.FragmentShader)),
            ],
            null
        );

        _iblIrradianceStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.IblBakeIrradiance, ShaderKind.FragmentShader)),
            ],
            null
        );

        _iblPrefilterStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(Compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(Compile(ShaderSources.IblBakePrefilter, ShaderKind.FragmentShader)),
            ],
            null
        );

        var pushRange = new VkPushConstantRange
        {
            StageFlags = VkShaderStageFlags.FragmentBit,
            Offset = new ByteSize32(0),
            Size = new ByteSize32((uint)ByteSize.Of<BakeConstants>().Bytes),
        };
        _iblBakeLayout = _device.CreatePipelineLayout([], [pushRange], null);

        var format = VkFormat.R16G16B16A16SFloat;
        var rendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &format,
            DepthAttachmentFormat = VkFormat.Undefined,
        };

        var viewport = new VkViewport { Width = 1, Height = 1, MaxDepth = 1 };
        var scissor = new VkRect2D(new VkExtent2D(1, 1));
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor,
        };

        var depthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = false,
            DepthWriteEnable = false,
            DepthCompareOp = VkCompareOp.Always,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };

        var raster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1,
        };

        var dynamicStateArray = new[] { VkDynamicState.Viewport, VkDynamicState.Scissor };

        fixed (VkDynamicState* dynamicStatesPtr = dynamicStateArray)
        {
            var dynamicState = new VkPipelineDynamicStateCreateInfo
            {
                DynamicStateCount = dynamicStateArray.Length,
                DynamicStates = dynamicStatesPtr,
            };

            var createInfo = new VkGraphicsPipelineCreateInfo
            {
                DynamicState = &dynamicState,
                Next = &rendering,
                StageCount = _iblSkyStages.Count,
                Stages = _iblSkyStages,
                VertexInputState = default,
                InputAssemblyState = Presets.InputAssembly.TriangleList,
                ViewportState = &viewportState,
                RasterizationState = &raster,
                MultisampleState = Presets.Multisample.None,
                DepthStencilState = &depthState,
                ColorBlendState = Presets.BlendState.BlendNone,
                Layout = _iblBakeLayout,
            };

            _iblSkyPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, createInfo, null);

            createInfo.StageCount = _iblIrradianceStages.Count;
            createInfo.Stages = _iblIrradianceStages;
            _iblIrradiancePipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, createInfo, null);

            createInfo.StageCount = _iblPrefilterStages.Count;
            createInfo.Stages = _iblPrefilterStages;
            _iblPrefilterPipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, createInfo, null);
        }
    }

    /// <summary>Renders the sky, the irradiance map and every prefiltered level in one submitted batch.</summary>
    private unsafe void BakeIbl(float3 lightDirection)
    {
        // The IBL is baked once in the canonical +Y-up frame and is never re-oriented to the local vertical.
        // Putting the canonical sun at the horizon made the whole environment a dim twilight (the physical
        // scattering model integrates the sun elevation), which blacked out ambient light on the planet and the
        // ship. Start-up views sit near the subsolar point, so bake with a high sun instead; the light direction
        // still reaches the CPU-side helpers for anything that needs the key direction itself.
        _ = lightDirection;
        var sunDirection = float3.Normalize(new float3(0.20f, 0.90f, 0.38f));

        var pool = _device.CreateCommandPool(
            new VkCommandPoolCreateInfo
            {
                QueueFamilyIndex = _queueFamily,
                Flags = VkCommandPoolCreateFlags.TransientBit,
            },
            null
        );
        var commands = _device.AllocateCommandBuffer(
            new VkCommandBufferAllocateInfo { CommandPool = pool, Level = VkCommandBufferLevel.Primary }
        );

        commands.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);

        BakeStage(commands, _iblSkyImage, _iblSkyView, 0, SkyWidth, SkyHeight, _iblSkyPipeline, sunDirection, 0, 1);
        BakeStage(
            commands,
            _iblIrradianceImage,
            _iblIrradianceView,
            0,
            IrradianceWidth,
            IrradianceHeight,
            _iblIrradiancePipeline,
            sunDirection,
            0,
            IrradianceSamples
        );

        for (var level = 0; level < PrefilteredLevels; level++)
        {
            var width = Math.Max(1, PrefilteredWidth >> level);
            var height = Math.Max(1, PrefilteredHeight >> level);
            var roughness = PrefilteredLevels == 1 ? 0.0f : (float)level / (PrefilteredLevels - 1);

            BakeStage(
                commands,
                _iblPrefilteredImage,
                _iblPrefilteredLevelViews[level],
                level,
                width,
                height,
                _iblPrefilterPipeline,
                sunDirection,
                roughness,
                PrefilterSamples
            );
        }

        commands.End();

        _queue.Submit([], [], [commands], [], VkFence.NullHandle);
        _device.WaitIdle();
        _device.DestroyCommandPool(pool, null);
    }

    private unsafe void BakeStage(
        CommandBuffer commands,
        ImageEx image,
        ImageViewEx view,
        int mipLevel,
        int width,
        int height,
        VkPipeline pipeline,
        float3 sunDirection,
        float roughness,
        int sampleCount
    )
    {
        var range = new VkImageSubresourceRange
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            BaseMipLevel = mipLevel,
            LevelCount = 1,
            BaseArrayLayer = 0,
            LayerCount = 1,
        };

        commands.PipelineBarrier(
            VkPipelineStageFlags.TopOfPipeBit,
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
                    Image = image.VkImage,
                    SubresourceRange = range,
                },
            ]
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = view.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 1) },
        };

        var extent = new VkExtent2D(width, height);

        commands.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(extent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
            }
        );

        commands.SetViewport(0, [new VkViewport { Width = width, Height = height, MaxDepth = 1 }]);
        commands.SetScissor(0, [new VkRect2D(extent)]);

        commands.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
        commands.PushConstants(
            _iblBakeLayout,
            VkShaderStageFlags.FragmentBit,
            new ByteSize(0),
            new BakeConstants
            {
                SunDirection = new float4(sunDirection, 0),
                Params = new float4(roughness, sampleCount, width, height),
            }
        );
        commands.Draw(3, 1, 0, 0);

        commands.EndRendering();

        commands.PipelineBarrier(
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.ColorAttachmentOptimal,
                    NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = image.VkImage,
                    SubresourceRange = range,
                },
            ]
        );
    }

    private void DisposeIbl()
    {
        foreach (var levelView in _iblPrefilteredLevelViews)
            levelView.Dispose();

        _device.DestroySampler(_iblSkySampler, null);
        _iblSkyView.Dispose();
        _iblSkyImage.Dispose();

        _device.DestroySampler(_iblIrradianceSampler, null);
        _iblIrradianceView.Dispose();
        _iblIrradianceImage.Dispose();

        _device.DestroySampler(_iblPrefilteredSampler, null);
        _iblPrefilteredView.Dispose();
        _iblPrefilteredImage.Dispose();

        _device.DestroyPipeline(_iblSkyPipeline, null);
        _device.DestroyPipeline(_iblIrradiancePipeline, null);
        _device.DestroyPipeline(_iblPrefilterPipeline, null);
        _device.DestroyPipelineLayout(_iblBakeLayout, null);
        _iblSkyStages.Dispose();
        _iblIrradianceStages.Dispose();
        _iblPrefilterStages.Dispose();
    }
}
