using System;
using Brutal;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace TSP.Render;

/// <summary>
///     The Waterfall-style plume path: one shared unit cone, one additive pipeline and a per-layer push-constant
///     block. The shape, colour and atmospheric response all come from authored curves
///     (<see cref="WaterfallPlume" /> / <see cref="WaterfallTemplates" />), so this path has no solver state at all -
///     no 3D volume, no compute dispatch and no ladder. When <see cref="Scene.Plume" /> selects
///     <see cref="PlumeStyle.Waterfall" /> the renderer skips the whole plume compute chain and only records a
///     handful of cone draws per engine into the particle pass.
/// </summary>
public sealed partial class VulkanRenderer
{
    /// <summary>Pipeline layout for the cone draws: the shared scene set 0 and the 160-byte plume block.</summary>
    private VkPipelineLayout _waterfallPipelineLayout;

    private VkPipeline _waterfallPlumePipeline;

    /// <summary>Shaders are owned by this object so <see cref="DisposeWaterfallPlume" /> can destroy the modules.</summary>
    private ShaderStages _waterfallPlumeStages = null!;

    /// <summary>The shared unit cone, uploaded once through the same path as the scene meshes.</summary>
    private GpuMesh _waterfallPlumeMesh;

    /// <summary>
    ///     Push-constant scratch for one engine's layers. BuildDraws overwrites it every frame and nothing outside
    ///     the recording loop reads it, so the frame path allocates nothing.
    /// </summary>
    private readonly WaterfallPlumeConstants[] _waterfallPushScratch =
        new WaterfallPlumeConstants[WaterfallPlume.MaxDrawsPerPlume];

    /// <summary>One-shot latch so a broken engine logs once instead of flooding the frame log.</summary>
    private bool _plumeShapeErrorLogged;

    /// <summary>Last plume style logged, so the start-up line prints once per actual switch instead of every frame.</summary>
    private PlumeStyle? _loggedPlumeStyle;

    /// <summary>
    ///     Builds the cone mesh and the additive pipeline. Called from the renderer constructor right after
    ///     <c>CreatePlumeSolver</c>: the two paths share the scene descriptor set and the frame uniform buffer, so
    ///     only the pipeline state and the push-constant layout differ.
    /// </summary>
    private unsafe void CreateWaterfallPlume()
    {
        // 208 bytes exceeds the 128 the spec guarantees, exactly like the solver plume's block. The device has
        // already been checked for that block, but this layout is built from a different constant struct, so the
        // check is repeated rather than assumed: silently truncating would drop the tint, outline and shock stations.
        var pushLimit = _physicalDevice.GetProperties().Limits.MaxPushConstantsSize;
        if (pushLimit < WaterfallPlumeConstants.SizeOf)
        {
            throw new InvalidOperationException(
                $"This device allows {pushLimit} bytes of push constants but the Waterfall plume pass needs "
                + $"{WaterfallPlumeConstants.SizeOf} (thirteen vec4s); packing them into a uniform buffer is the fallback"
            );
        }

        // 48 rings: the Gerstner trough is deliberately sharp, and 24 rings diced it into a visible polyline; 64x48
        // keeps the crest round and the trough clean. 3 136 vertices / 6 144 triangles per layer, four layers per
        // engine.
        _waterfallPlumeMesh = CreateMesh(WaterfallMesh.Create(64, 48));

        Span<VkPushConstantRange> waterfallPush =
        [
            new()
            {
                StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                Offset = new ByteSize32(0),
                Size = new ByteSize32((uint)WaterfallPlumeConstants.SizeOf),
            },
        ];

        // Only set 0 is used: the frame block, the depth image and the plume noise tile all live there. The
        // per-engine solver volume at set 1 belongs to the old path and is not declared by this pipeline.
        _waterfallPipelineLayout = _device.CreatePipelineLayout([_setLayout], waterfallPush, null);

        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        var multisampledDepth = _sampleCount != VkSampleCountFlags._1Bit;

        VkShaderModule Compile(string glsl, ShaderKind kind)
        {
            using var spirv = compiler.Compile(Utf8.GetBytes(glsl), kind, "waterfall"u8, "main"u8, options);
            return ShaderModuleExtensions.FromSpirv(
                _device,
                new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
                null
            );
        }

        _waterfallPlumeStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(
                    Compile(ShaderSourcesWaterfallPlume.Vertex(multisampledDepth), ShaderKind.VertexShader)
                ),
                Presets.ShaderStage.Fragment(
                    Compile(ShaderSourcesWaterfallPlume.Fragment(multisampledDepth), ShaderKind.FragmentShader)
                ),
            ],
            null
        );

        // The cone mesh carries the standard MeshVertex layout (position, normal, uv, tangent). The shader skips
        // the normal attribute and rebuilds the surface normal analytically, but the binding stays identical to
        // every other mesh in the renderer.
        var vertexInput = new VertexInput(1, 6).AddBindingWithAttributes<MeshVertex>(
            0,
            0,
            VkVertexInputRate.Vertex
        );

        var viewport = new VkViewport { Width = _extent.Width, Height = _extent.Height, MaxDepth = 1 };
        var scissor = new VkRect2D(_extent);
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor,
        };

        var colorFormat = _hdrFormat;
        var rendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &colorFormat,
            DepthAttachmentFormat = VkFormat.D32SFloat,
        };

        // Rendered in the particle pass against the main (reversed-Z) depth buffer.
        var depthState = new VkPipelineDepthStencilStateCreateInfo
        {
            DepthTestEnable = true,
            DepthWriteEnable = false,
            DepthCompareOp = VkCompareOp.GreaterOrEqual,
            StencilTestEnable = false,
            MinDepthBounds = 0,
            MaxDepthBounds = 1,
        };

        // No culling. The cone is an open shell, so a single cull mode always throws away half of what the eye
        // should see through, and which half it throws away depends on where the camera is: with front faces
        // culled, a plume whose axis points away from the eye lost the near wall, and a plume whose axis points
        // *at* the eye (the machine coming at the camera, or a nose-on chase view) had every triangle classified
        // as front-facing, so the flame vanished outright. Both shells shade identically - the planarised Fresnel,
        // the radial attenuation and the axial profile are all symmetric in the sign of the surface normal - so
        // drawing both and halving the emission (WaterfallShellGain in the fragment stage) is the version that
        // looks the same from every angle.
        var raster = new VkPipelineRasterizationStateCreateInfo
        {
            DepthClampEnable = false,
            RasterizerDiscardEnable = false,
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.CounterClockwise,
            DepthBiasEnable = false,
            LineWidth = 1,
        };

        var blendAttachment = new VkPipelineColorBlendAttachmentState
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
        var blendState = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &blendAttachment,
        };

        var multisampleState = new VkPipelineMultisampleStateCreateInfo
        {
            RasterizationSamples = _sampleCount,
            SampleShadingEnable = false,
            MinSampleShading = 1,
        };

        var dynamicStateArray = new[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        fixed (VkDynamicState* dynamicStatesPtr = dynamicStateArray)
        {
            var dynamicState = new VkPipelineDynamicStateCreateInfo
            {
                DynamicStateCount = dynamicStateArray.Length,
                DynamicStates = dynamicStatesPtr,
            };

            var pipelineInfo = new VkGraphicsPipelineCreateInfo
            {
                DynamicState = &dynamicState,
                Next = &rendering,
                StageCount = _waterfallPlumeStages.Count,
                Stages = _waterfallPlumeStages,
                VertexInputState = vertexInput,
                InputAssemblyState = Presets.InputAssembly.TriangleList,
                ViewportState = &viewportState,
                RasterizationState = &raster,
                MultisampleState = &multisampleState,
                DepthStencilState = &depthState,
                ColorBlendState = &blendState,
                Layout = _waterfallPipelineLayout,
            };

            _waterfallPlumePipeline = _device.CreateGraphicsPipeline(
                VkPipelineCache.NullHandle,
                pipelineInfo,
                null
            );
        }
    }

    /// <summary>
    ///     Records the layered cone draws for every live engine into the particle pass. One pipeline bind, one
    ///     vertex/index bind for the shared mesh, then a push + indexed draw per layer; all state is recomputed from
    ///     the scene each frame, so there is nothing to update while the plume is not being solved. The builder
    ///     returns 3 to <see cref="WaterfallPlume.MaxDrawsPerPlume" /> draws per engine depending on how many layers
    ///     are actually emitting at the current ambient pressure.
    /// </summary>
    private void RecordWaterfallPlumePass(Scene scene)
    {
        var limit = Math.Min(scene.PlumeCount, Scene.MaxPlumes);
        if (limit <= 0)
            return;

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _waterfallPlumePipeline);
        _commandBuffer.BindDescriptorSet(
            VkPipelineBindPoint.Graphics,
            _waterfallPipelineLayout,
            0,
            _descriptorSet,
            []
        );
        _commandBuffer.BindVertexBuffers(0, [_waterfallPlumeMesh.VertexBuffer], [new ByteSize64(0)]);
        _commandBuffer.BindIndexBuffer(
            _waterfallPlumeMesh.IndexBuffer,
            new ByteSize64(0),
            VkIndexType.UInt32
        );

        var scratch = _waterfallPushScratch.AsSpan();
        var cameraPosition = scene.Camera.Position;

        for (var i = 0; i < limit; i++)
        {
            var plume = scene.Plumes[i];
            if (plume.EffectiveThrottle <= 0.001f)
                continue;

            PlumeShape shape;
            int draws;

            // The plume maths is the only CPU-side code on the frame path that can hand the GPU a bad value if
            // an edge case slips through; a malformed engine must cost that engine's flame, not the frame.
            try
            {
                shape = RocketPlume.ComputeShape(plume);
                draws = WaterfallPlume.BuildDraws(
                    plume,
                    shape,
                    scene.PlumeTime,
                    scene.ParticleSoftDistance,
                    cameraPosition,
                    scratch
                );
            }
            catch (Exception error)
            {
                if (!_plumeShapeErrorLogged)
                {
                    _plumeShapeErrorLogged = true;
                    Console.Error.WriteLine(
                        $"[plume] engine {i} skipped ({error.GetType().Name}: {error.Message}); "
                        + "the rest of the frame continues"
                    );
                }

                continue;
            }

            for (var draw = 0; draw < draws; draw++)
            {
                _commandBuffer.PushConstants(
                    _waterfallPipelineLayout,
                    VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                    new ByteSize(0),
                    scratch[draw]
                );

                _commandBuffer.DrawIndexed(_waterfallPlumeMesh.IndexCount, 1, 0, 0, 0);
            }
        }
    }

    /// <summary>
    ///     Prints which plume renderer is live once per switch. The solvers cost compute every frame and the
    ///     Waterfall path costs none, so this line is the quickest answer to "why is the frame time different".
    /// </summary>
    private void LogPlumeStyle(Scene scene)
    {
        if (_loggedPlumeStyle == scene.Plume)
            return;

        _loggedPlumeStyle = scene.Plume;

        Console.WriteLine(
            scene.Plume == PlumeStyle.Waterfall
                ? $"plume style: waterfall ({WaterfallPlume.MaxDrawsPerPlume} draws/engine max, no compute)"
                : "plume style: solver (runtime volume solve + volume integration)"
        );
    }

    /// <summary>Releases the Waterfall mesh, pipeline and shader modules, mirroring the other GPU resources.</summary>
    private void DisposeWaterfallPlume()
    {
        _waterfallPlumeStages.Dispose();
        _device.DestroyPipeline(_waterfallPlumePipeline, null);
        _device.DestroyPipelineLayout(_waterfallPipelineLayout, null);
        _allocator.DestroyBuffer(_waterfallPlumeMesh.VertexBuffer, _waterfallPlumeMesh.VertexAllocation);
        _allocator.DestroyBuffer(_waterfallPlumeMesh.IndexBuffer, _waterfallPlumeMesh.IndexAllocation);
    }
}
