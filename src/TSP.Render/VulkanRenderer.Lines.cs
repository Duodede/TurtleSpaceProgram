using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace TSP.Render;

/// <summary>
///     Screen-space line overlay: orbit charts, transfer arcs, star layers and markers. Lines are projected on
///     the CPU, so this pass owns no camera and no scene graph; it only compares the caller's depth against the
///     scene depth buffer and drops the hidden ones.
/// </summary>
public sealed partial class VulkanRenderer
{
    /// <summary>Line vertex capacity per frame; overflow is dropped rather than reallocating mid-frame.</summary>
    public const int MaxLines = 65536;

    private VkBuffer _lineBuffer;

    private VmaAllocation _lineAllocation;

    private unsafe void* _lineMapped;

    private VkPipeline _linePipeline;

    private VkPipelineLayout _linePipelineLayout;

    private ShaderStages? _lineStages;

    private int _lineDrawCount;

    private bool _linePassCreated;

    private unsafe void CreateLinePass(Func<string, VkShaderModule> vertex, Func<string, VkShaderModule> fragment)
    {
        var stages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(vertex(ShaderSources.LineVertexSource)),
                Presets.ShaderStage.Fragment(
                    fragment(ShaderSources.LineFragment(_sampleCount != VkSampleCountFlags._1Bit))
                ),
            ],
            null
        );

        _lineStages = stages;
        _linePipelineLayout = _device.CreatePipelineLayout([_setLayout], [], null);

        var vertexInput = new VertexInput(1, 3).AddBindingWithAttributes<SceneLine>(
            0,
            0,
            VkVertexInputRate.Vertex
        );

        var viewport = new VkViewport { Width = _renderExtent.Width, Height = _renderExtent.Height, MaxDepth = 1 };
        var scissor = new VkRect2D(_renderExtent);
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor,
        };

        var raster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            LineWidth = 1,
        };

        var multisample = new VkPipelineMultisampleStateCreateInfo
        {
            RasterizationSamples = VkSampleCountFlags._1Bit,
            MinSampleShading = 1,
        };

        // The overlay draws into the resolved single-sample HDR image, so no depth attachment: the depth test
        // happens in the fragment shader against the sampled depth image.
        var colorFormat = _hdrFormat;
        var rendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &colorFormat,
            DepthAttachmentFormat = VkFormat.Undefined,
        };

        var dynamicStateArray = new[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        fixed (VkDynamicState* dynamicStatesPtr = dynamicStateArray)
        {
            var dynamicState = new VkPipelineDynamicStateCreateInfo
            {
                DynamicStateCount = dynamicStateArray.Length,
                DynamicStates = dynamicStatesPtr,
            };

            var info = new VkGraphicsPipelineCreateInfo
            {
                DynamicState = &dynamicState,
                Next = &rendering,
                StageCount = stages.Count,
                Stages = stages,
                VertexInputState = vertexInput,
                InputAssemblyState = Presets.InputAssembly.LineList,
                ViewportState = &viewportState,
                RasterizationState = &raster,
                MultisampleState = &multisample,
                ColorBlendState = Presets.BlendState.BlendNone,
                Layout = _linePipelineLayout,
            };

            _linePipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, info, null);
            _linePassCreated = true;
        }

        _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of<SceneLine>() * MaxLines,
                Usage = VkBufferUsageFlags.VertexBufferBit,
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out _lineBuffer,
            out _lineAllocation,
            out var allocationInfo
        );

        _lineMapped = allocationInfo.PMappedData;
    }

    private unsafe void UploadLines(SceneLine[] lines, int count)
    {
        _lineDrawCount = Math.Min(count, Math.Min(MaxLines, lines.Length));

        if (_lineDrawCount <= 0)
            return;

        new ReadOnlySpan<SceneLine>(lines, 0, _lineDrawCount)
            .CopyTo(new Span<SceneLine>(_lineMapped, MaxLines));

        _allocator.FlushAllocation(
            _lineAllocation,
            ByteSize.Zero,
            ByteSize.Of<SceneLine>() * _lineDrawCount
        );
    }

    /// <summary>
    ///     Draws <see cref="Scene.Lines" /> over the resolved scene colour. Runs after the particle pass (which
    ///     resolves the colour and leaves the depth image readable) and before the transparent pass, so blended
    ///     surfaces still composite on top of the chart.
    /// </summary>
    private unsafe void RecordLinePass()
    {
        if (_lineDrawCount <= 0)
            return;

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.FragmentShaderBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ShaderReadBit,
                    DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    OldLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    NewLayout = VkImageLayout.ColorAttachmentOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _hdrResolveImage.VkImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _hdrResolveView.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Load,
            StoreOp = VkAttachmentStoreOp.Store,
        };

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(_renderExtent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
            }
        );

        _commandBuffer.SetViewport(0, [new VkViewport { Width = _renderExtent.Width, Height = _renderExtent.Height, MaxDepth = 1 }]);
        _commandBuffer.SetScissor(0, [new VkRect2D(_renderExtent)]);

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _linePipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _linePipelineLayout, 0, _descriptorSet, []);
        _commandBuffer.BindVertexBuffers(0, [_lineBuffer], [new ByteSize64(0)]);
        _commandBuffer.Draw(_lineDrawCount, 1, 0, 0);

        _commandBuffer.EndRendering();

        _commandBuffer.PipelineBarrier(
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
                    Image = _hdrResolveImage.VkImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );

        _lineDrawCount = 0;
    }

    private void DestroyLinePass()
    {
        _lineStages?.Dispose();

        if (_linePassCreated)
        {
            _device.DestroyPipeline(_linePipeline, null);
            _device.DestroyPipelineLayout(_linePipelineLayout, null);
            _allocator.DestroyBuffer(_lineBuffer, _lineAllocation);
            _linePassCreated = false;
        }
    }
}
