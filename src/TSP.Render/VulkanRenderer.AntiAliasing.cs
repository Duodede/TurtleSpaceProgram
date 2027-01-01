using Brutal;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

namespace TSP.Render;

/// <summary>
///     SMAA 1x post-processing anti-aliasing (see <see cref="AntiAliasingMode" />).
///     <para>
///         The composite pass writes the tone-mapped, gamma-encoded image either straight to the swapchain
///         (<see cref="AntiAliasingMode.Off" />) or into <c>_ldrImage</c>. When AA is on, three full-screen passes
///         follow: luma edge detection into <c>_smaaEdgesImage</c> (RG8), blending weight calculation into
///         <c>_smaaWeightsImage</c> (RGBA8, using the SMAA area/search tables), and neighbourhood blending that
///         writes the presentation image. The ImGui overlay is recorded afterwards exactly as before.
///     </para>
///     <para>
///         Everything here is sized to the swapchain except the lookup tables and pipelines: the three render
///         targets are rebuilt by <c>CreateSwapchainResources</c> and the descriptor set is re-pointed by
///         <see cref="UpdateSmaaDescriptors" /> on resize.
///     </para>
/// </summary>
public sealed partial class VulkanRenderer
{
    /// <summary>Push constant block of the SMAA passes: (1/w, 1/h, w, h), 16 bytes.</summary>
    private struct SmaaConstants
    {
        public float4 RtMetrics;
    }

    private const int SmaaBindingSourceColor = 0;
    private const int SmaaBindingEdges = 1;
    private const int SmaaBindingWeights = 2;
    private const int SmaaBindingArea = 3;
    private const int SmaaBindingSearch = 4;
    private const int SmaaDescriptorCount = 5;

    // Swapchain-sized LDR targets, recreated on resize.
    private ImageEx _ldrImage;
    private ImageViewEx _ldrView;
    private ImageEx _smaaEdgesImage;
    private ImageViewEx _smaaEdgesView;
    private ImageEx _smaaWeightsImage;
    private ImageViewEx _smaaWeightsView;

    // Lookup tables (160x560 RG8 + 64x16 R8), uploaded once.
    private GpuTexture _smaaAreaTex;
    private GpuTexture _smaaSearchTex;

    private VkDescriptorSetLayout _smaaSetLayout;
    private DescriptorPoolEx? _smaaDescriptorPool;
    private VkDescriptorSet _smaaSet;
    private VkPipelineLayout _smaaPipelineLayout;
    private VkPipeline _smaaEdgePipeline;
    private VkPipeline _smaaWeightPipeline;
    private VkPipeline _smaaBlendPipeline;
    private ShaderStages? _smaaEdgeStages;
    private ShaderStages? _smaaWeightStages;
    private ShaderStages? _smaaBlendStages;
    private bool _smaaReady;

    /// <summary>
    ///     Builds the SMAA lookup textures, descriptor set, pipeline layout and the three pipelines. Called once
    ///     from the constructor; <paramref name="compile" /> is the constructor's GLSL-to-SPIR-V helper.
    /// </summary>
    private unsafe void CreateSmaa(Func<string, ShaderKind, VkShaderModule> compile)
    {
        // Single-level LUT uploads: the generic UploadPixels path box-filters an RGBA mip chain, which would
        // read past the end of an RG8 / R8 table, so go straight to UploadLevels like the plume spectrum table.
        _smaaAreaTex = UploadLevels(
            [new MipLevel(Smaa.AreaTexels, Smaa.AreaWidth, Smaa.AreaHeight)],
            VkFormat.R8G8UNorm,
            "smaa-area",
            TextureSampler.Clamped
        );
        _smaaSearchTex = UploadLevels(
            [new MipLevel(Smaa.SearchTexels, Smaa.SearchWidth, Smaa.SearchHeight)],
            VkFormat.R8UNorm,
            "smaa-search",
            TextureSampler.Clamped
        );

        // One descriptor set shared by all three passes: source colour, edges, weights, area table, search table.
        var bindings = new VkDescriptorSetLayoutBinding[SmaaDescriptorCount];
        for (var i = 0; i < bindings.Length; i++)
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
        _smaaSetLayout = setLayoutEx.Handle;

        Span<VkDescriptorPoolSize> poolSizes =
        [
            new() { Type = VkDescriptorType.CombinedImageSampler, DescriptorCount = SmaaDescriptorCount },
        ];
        _smaaDescriptorPool = _device.CreateDescriptorPool(
            new DescriptorPoolEx.CreateInfo { MaxSets = 1, PoolSizes = poolSizes },
            null
        );
        _smaaSet = _device.AllocateDescriptorSet(_smaaDescriptorPool, setLayoutEx);

        var pushRange = new VkPushConstantRange
        {
            StageFlags = VkShaderStageFlags.FragmentBit,
            Offset = new ByteSize32(0),
            Size = new ByteSize32((uint)ByteSize.Of<SmaaConstants>().Bytes),
        };
        _smaaPipelineLayout = _device.CreatePipelineLayout([_smaaSetLayout], [pushRange], null);

        var edgeStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(compile(ShaderSources.SmaaEdgeFragment, ShaderKind.FragmentShader)),
            ],
            null
        );
        var weightStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(compile(ShaderSources.SmaaWeightFragment, ShaderKind.FragmentShader)),
            ],
            null
        );
        var blendStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(compile(ShaderSources.FullscreenVertex, ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(compile(ShaderSources.SmaaBlendFragment, ShaderKind.FragmentShader)),
            ],
            null
        );
        _smaaEdgeStages = edgeStages;
        _smaaWeightStages = weightStages;
        _smaaBlendStages = blendStages;

        var dynamicStateArray = new[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        var viewport = new VkViewport { Width = _extent.Width, Height = _extent.Height, MaxDepth = 1 };
        var scissor = new VkRect2D(_extent);
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor,
        };

        fixed (VkDynamicState* dynamicStatesPtr = dynamicStateArray)
        {
            var dynamicState = new VkPipelineDynamicStateCreateInfo
            {
                DynamicStateCount = dynamicStateArray.Length,
                DynamicStates = dynamicStatesPtr,
            };

            _smaaEdgePipeline = CreateSmaaPipeline(edgeStages, VkFormat.R8G8UNorm, &dynamicState, &viewportState);
            _smaaWeightPipeline = CreateSmaaPipeline(
                weightStages,
                VkFormat.R8G8B8A8UNorm,
                &dynamicState,
                &viewportState
            );
            _smaaBlendPipeline = CreateSmaaPipeline(blendStages, _format, &dynamicState, &viewportState);
        }

        _smaaReady = true;
        UpdateSmaaDescriptors();
    }

    private unsafe VkPipeline CreateSmaaPipeline(
        ShaderStages stages,
        VkFormat colorFormat,
        VkPipelineDynamicStateCreateInfo* dynamicState,
        VkPipelineViewportStateCreateInfo* viewportState
    )
    {
        var targetFormat = colorFormat;
        var rendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &targetFormat,
            DepthAttachmentFormat = VkFormat.Undefined,
        };

        var raster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1,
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

        var info = new VkGraphicsPipelineCreateInfo
        {
            DynamicState = dynamicState,
            Next = &rendering,
            StageCount = stages.Count,
            Stages = stages,
            VertexInputState = default,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = viewportState,
            RasterizationState = &raster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &depthState,
            ColorBlendState = Presets.BlendState.BlendNone,
            Layout = _smaaPipelineLayout,
        };

        return _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, info, null);
    }

    /// <summary>Copies the current SMAA texture tables and swapchain-sized views into the SMAA descriptor set.</summary>
    private unsafe void UpdateSmaaDescriptors()
    {
        if (!_smaaReady)
            return;

        var sourceInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _ldrView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };
        var edgesInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _smaaEdgesView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };
        var weightsInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = _smaaWeightsView.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };
        var areaInfo = new VkDescriptorImageInfo
        {
            Sampler = _smaaAreaTex.Sampler,
            ImageView = _smaaAreaTex.View.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };
        var searchInfo = new VkDescriptorImageInfo
        {
            Sampler = _smaaSearchTex.Sampler,
            ImageView = _smaaSearchTex.View.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        Span<VkWriteDescriptorSet> writes =
        [
            new()
            {
                DstSet = _smaaSet,
                DstBinding = SmaaBindingSourceColor,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&sourceInfo,
            },
            new()
            {
                DstSet = _smaaSet,
                DstBinding = SmaaBindingEdges,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&edgesInfo,
            },
            new()
            {
                DstSet = _smaaSet,
                DstBinding = SmaaBindingWeights,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&weightsInfo,
            },
            new()
            {
                DstSet = _smaaSet,
                DstBinding = SmaaBindingArea,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&areaInfo,
            },
            new()
            {
                DstSet = _smaaSet,
                DstBinding = SmaaBindingSearch,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&searchInfo,
            },
        ];

        _device.UpdateDescriptorSets(writes, []);
    }

    /// <summary>
    ///     Runs the three SMAA passes: LDR colour -> edges -> weights -> presentation image. Called right after the
    ///     composite pass wrote <c>_ldrImage</c> (already transitioned to ShaderReadOnlyOptimal). The final pass
    ///     leaves the swapchain in PresentSrcKHR, the same hand-off the composite used to do for the UI overlay.
    /// </summary>
    private unsafe void RecordSmaaPasses(VkImage swapchainImage, int imageIndex)
    {
        var extent = _extent;
        var width = (float)extent.Width;
        var height = (float)extent.Height;
        var constants = new SmaaConstants { RtMetrics = new float4(1.0f / width, 1.0f / height, width, height) };

        // 1. Luma edge detection -> RG8 edges (cleared to zero; non-edge pixels discard).
        TransitionColorImage(
            _smaaEdgesImage.VkImage,
            VkImageLayout.Undefined,
            VkImageLayout.ColorAttachmentOptimal,
            VkAccessFlags.None,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkPipelineStageFlags.TopOfPipeBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit
        );
        DrawSmaaPass(_smaaEdgesView.VkImageView, _smaaEdgePipeline, constants, extent);
        TransitionColorImage(
            _smaaEdgesImage.VkImage,
            VkImageLayout.ColorAttachmentOptimal,
            VkImageLayout.ShaderReadOnlyOptimal,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkAccessFlags.ShaderReadBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.FragmentShaderBit
        );

        // 2. Blending weight calculation (edges + area/search tables) -> RGBA8 weights.
        TransitionColorImage(
            _smaaWeightsImage.VkImage,
            VkImageLayout.Undefined,
            VkImageLayout.ColorAttachmentOptimal,
            VkAccessFlags.None,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkPipelineStageFlags.TopOfPipeBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit
        );
        DrawSmaaPass(_smaaWeightsView.VkImageView, _smaaWeightPipeline, constants, extent);
        TransitionColorImage(
            _smaaWeightsImage.VkImage,
            VkImageLayout.ColorAttachmentOptimal,
            VkImageLayout.ShaderReadOnlyOptimal,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkAccessFlags.ShaderReadBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.FragmentShaderBit
        );

        // 3. Neighbourhood blending: LDR colour + weights -> the presentation image.
        TransitionColorImage(
            swapchainImage,
            VkImageLayout.Undefined,
            VkImageLayout.ColorAttachmentOptimal,
            VkAccessFlags.None,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit
        );
        DrawSmaaPass(_imageViews[imageIndex], _smaaBlendPipeline, constants, extent);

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

    /// <summary>Records one SMAA full-screen pass into <paramref name="targetView" />, clearing it first.</summary>
    private unsafe void DrawSmaaPass(VkImageView targetView, VkPipeline pipeline, SmaaConstants constants, VkExtent2D extent)
    {
        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = targetView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 0) },
        };

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(extent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
            }
        );

        _commandBuffer.SetViewport(0, [new VkViewport { Width = extent.Width, Height = extent.Height, MaxDepth = 1 }]);
        _commandBuffer.SetScissor(0, [new VkRect2D(extent)]);

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _smaaPipelineLayout, 0, _smaaSet, []);
        _commandBuffer.PushConstants(_smaaPipelineLayout, VkShaderStageFlags.FragmentBit, new ByteSize(0), constants);
        _commandBuffer.Draw(3, 1, 0, 0);

        _commandBuffer.EndRendering();
    }

    /// <summary>Creates the three swapchain-sized SMAA targets (called from CreateSwapchainResources).</summary>
    private void CreateSmaaTargets()
    {
        _ldrImage = CreateSizedColorImage("ldr-composite", _format);
        _ldrView = _ldrImage.CreateImageView(
            VkImageViewType._2D,
            _ldrImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        _smaaEdgesImage = CreateSizedColorImage("smaa-edges", VkFormat.R8G8UNorm);
        _smaaEdgesView = _smaaEdgesImage.CreateImageView(
            VkImageViewType._2D,
            _smaaEdgesImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        _smaaWeightsImage = CreateSizedColorImage("smaa-weights", VkFormat.R8G8B8A8UNorm);
        _smaaWeightsView = _smaaWeightsImage.CreateImageView(
            VkImageViewType._2D,
            _smaaWeightsImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );
    }

    private ImageEx CreateSizedColorImage(string name, VkFormat format) =>
        _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = name,
                ImageType = VkImageType._2D,
                ImageFormat = format,
                ImageExtent = new VkExtent3D(_extent.Width, _extent.Height, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );

    private void DestroySmaaTargets()
    {
        _ldrView.Dispose();
        _ldrImage.Dispose();
        _smaaEdgesView.Dispose();
        _smaaEdgesImage.Dispose();
        _smaaWeightsView.Dispose();
        _smaaWeightsImage.Dispose();
    }

    private void DisposeSmaa()
    {
        if (_smaaEdgeStages is null)
            return; // CreateSmaa never ran (constructor failed earlier).

        _device.DestroyPipeline(_smaaEdgePipeline, null);
        _device.DestroyPipeline(_smaaWeightPipeline, null);
        _device.DestroyPipeline(_smaaBlendPipeline, null);

        _smaaEdgeStages.Dispose();
        _smaaWeightStages?.Dispose();
        _smaaBlendStages?.Dispose();

        _device.DestroyPipelineLayout(_smaaPipelineLayout, null);
        _smaaDescriptorPool?.Dispose();

        if (!_smaaAreaTex.Image.IsNull())
        {
            _device.DestroySampler(_smaaAreaTex.Sampler, null);
            _smaaAreaTex.View.Dispose();
            _smaaAreaTex.Image.Dispose();
        }
        if (!_smaaSearchTex.Image.IsNull())
        {
            _device.DestroySampler(_smaaSearchTex.Sampler, null);
            _smaaSearchTex.View.Dispose();
            _smaaSearchTex.Image.Dispose();
        }
    }
}
