using Brutal;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

namespace TSP.Render;

/// <summary>
///     Pass recording. Split from the frame setup and the resource lifetimes so each file stays small enough
///     to edit reliably; the three partials share every field.
/// </summary>
public sealed partial class VulkanRenderer
{
    /// <summary>Pushes one object's constants and draws its indexed mesh with the currently bound pipeline.</summary>
    /// <param name="shadowMatrixIndex">
    ///     -1 for the normal camera, 0..5 to use one of the face matrices in the frame block (probe capture).
    /// </param>
    private void DrawObject(in SceneObject sceneObject, int shadowMatrixIndex = -1)
    {
        var material = sceneObject.Material;
        var push = new ObjectConstants
        {
            Model = sceneObject.Model,
            BaseColor = material.BaseColor,
            DetailOriginHi = new float4(sceneObject.DetailOriginHi, 0f),
            DetailOriginLo = new float4(sceneObject.DetailOriginLo, 0f),
            Heat = new float4(sceneObject.SurfaceTemperatureK, 0f, 0f, 0f),
            Emissive = material.Emissive,
            Metallic = material.Metallic,
            Roughness = material.Roughness,
            BaseColorTexture = material.BaseColorTexture,
            MetallicRoughnessTexture = material.MetallicRoughnessTexture,
            NormalTexture = material.NormalTexture,
            NormalScale = material.NormalScale,
            ShadowMatrixIndex = shadowMatrixIndex,
            MaterialFlags = (int)material.AlphaMode
                | (material.PlanarReflection ? 4 : 0)
                | (material.ReflectionProbe ? 8 : 0)
                | (material.ScreenSpaceReflection ? 16 : 0)
                | (material.SphericalMapping ? 32 : 0)
                | (material.Unlit ? 64 : 0),
            AlphaCutoff = material.AlphaCutoff,
            DetailTexture = material.DetailTexture,
            DetailScale = material.DetailScale,
            DetailStrength = material.DetailStrength,
            DetailNormalTexture = material.DetailNormalTexture,
            DetailNormalStrength = material.DetailNormalStrength,
            DetailTextureLevel1 = material.DetailTextureLevel1,
            DetailNormalTextureLevel1 = material.DetailNormalTextureLevel1,
            DetailTextureLevel2 = material.DetailTextureLevel2,
            DetailNormalTextureLevel2 = material.DetailNormalTextureLevel2,
        };

        _commandBuffer.PushConstants(
            _pipelineLayout,
            VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            new ByteSize(0),
            push
        );

        BindMesh(sceneObject.MeshIndex);
        _commandBuffer.DrawIndexed(MeshIndexCount(sceneObject.MeshIndex), 1, 0, 0, 0);
    }

    /// <summary>
    ///     Firefly-style airstream occlusion map: renders the vessel's meshes (PlasmaGroup == 1) from an
    ///     orthographic view looking straight down the relative airflow, storing the normalised flow depth of
    ///     the nearest hull surface in the R32F map (binding 17). Points behind that surface along the flow are
    ///     occluded for the plasma passes, so only the windward shell glows and extrudes plasma streaks.
    ///     Runs before the opaque scene pass; the plasma passes later in the frame read the map.
    /// </summary>
    private unsafe void RecordAirstreamPass(Scene scene)
    {
        int plasmaCount = Math.Min(scene.PlasmaCount, Math.Min(scene.Plasmas.Length, Scene.MaxPlasmas));
        if (plasmaCount <= 0)
            return;

        const int size = ShaderSources.AirstreamMapSize;
        for (var pi = 0; pi < plasmaCount; pi++)
        {
            PlasmaInstance plasma = scene.Plasmas[pi];
            if (plasma.EntryStrength <= 0.004f)
                continue;

            int layer = pi;
            var colorRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = layer,
                LayerCount = 1,
            };
            var depthRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.DepthBit,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = layer,
                LayerCount = 1,
            };
            _commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ColorAttachmentOutputBit | VkPipelineStageFlags.EarlyFragmentTestsBit,
                VkPipelineStageFlags.ColorAttachmentOutputBit | VkPipelineStageFlags.EarlyFragmentTestsBit,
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
                        Image = _airstreamImage.VkImage,
                        SubresourceRange = colorRange,
                    },
                    new VkImageMemoryBarrier
                    {
                        SrcAccessMask = VkAccessFlags.None,
                        DstAccessMask = VkAccessFlags.DepthStencilAttachmentWriteBit,
                        OldLayout = VkImageLayout.Undefined,
                        NewLayout = VkImageLayout.DepthAttachmentOptimal,
                        SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        Image = _airstreamDepthImage.VkImage,
                        SubresourceRange = depthRange,
                    },
                ]
            );

            var colorAttachment = new VkRenderingAttachmentInfo
            {
                ImageView = _airstreamLayerViews[layer].VkImageView,
                ImageLayout = VkImageLayout.ColorAttachmentOptimal,
                LoadOp = VkAttachmentLoadOp.Clear,
                StoreOp = VkAttachmentStoreOp.Store,
                ClearValue = new VkClearColorValue { Float32 = new float4(1f, 1f, 1f, 1f) },
            };
            var depthAttachment = new VkRenderingAttachmentInfo
            {
                ImageView = _airstreamDepthLayerViews[layer].VkImageView,
                ImageLayout = VkImageLayout.DepthAttachmentOptimal,
                LoadOp = VkAttachmentLoadOp.Clear,
                StoreOp = VkAttachmentStoreOp.DontCare,
                ClearValue = new VkClearDepthStencilValue { Depth = 1.0f },
            };

            _commandBuffer.BeginRendering(
                new VkRenderingInfo
                {
                    RenderArea = new VkRect2D(new VkExtent2D(size, size)),
                    LayerCount = 1,
                    ColorAttachmentCount = 1,
                    ColorAttachments = &colorAttachment,
                    DepthAttachment = &depthAttachment,
                }
            );

            _commandBuffer.SetViewport(0, [new VkViewport { Width = size, Height = size, MaxDepth = 1 }]);
            _commandBuffer.SetScissor(0, [new VkRect2D(new VkExtent2D(size, size))]);
            _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _airstreamPipeline);
            _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);

            float extent = MathF.Max(plasma.AirstreamExtent, 0.05f);
            float reach = MathF.Max(plasma.AirstreamReach, 0.05f);
            for (var i = 0; i < scene.EffectiveObjectCount; i++)
            {
                SceneObject sceneObject = scene.Objects[i];
                if (sceneObject.PlasmaGroup != layer + 1 || sceneObject.PlasmaProxy)
                    continue;

                var push = new AirstreamConstants
                {
                    Model = sceneObject.Model,
                    OriginExtent = new float4(plasma.Position, extent),
                    WindReach = new float4(plasma.Wind, reach),
                };
                _commandBuffer.PushConstants(_pipelineLayout, VkShaderStageFlags.VertexBit, new ByteSize(0), push);
                BindMesh(sceneObject.MeshIndex);
                _commandBuffer.DrawIndexed(MeshIndexCount(sceneObject.MeshIndex), 1, 0, 0, 0);
            }

            _commandBuffer.EndRendering();

            _commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ColorAttachmentOutputBit,
                VkPipelineStageFlags.VertexShaderBit | VkPipelineStageFlags.GeometryShaderBit | VkPipelineStageFlags.FragmentShaderBit,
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
                        Image = _airstreamImage.VkImage,
                        SubresourceRange = colorRange,
                    },
                ]
            );
        }
    }
    /// <summary>
    ///     Renders one sun-shadow cascade layer. Layer 0 is the near box around the ship (front-face culling
    ///     keeps the ship's self-shadowing crisp); the outer layers cover terrain and use back-face culling
    ///     so the single-sided heightfield stays in the depth map. The vertex shader selects
    ///     frame.shadowViewProj[-shadowMatrixIndex - 1] for negative indices.
    /// </summary>
    private unsafe void RecordShadowPass(Scene scene, int cascadeIndex)
    {
        var shadowImage = _shadowImage.VkImage;
        var shadowView = _shadowCascadeViews[cascadeIndex];
        var shadowMatrixIndex = -(cascadeIndex + 1);
        var terrainCascade = cascadeIndex > 0;
        var solidPipeline = terrainCascade ? _shadowFarPipeline : _shadowPipeline;
        var maskedPipeline = terrainCascade ? _shadowMaskedFarPipeline : _shadowMaskedPipeline;
        // Only this layer changes layout: each cascade is rendered and parked in ShaderReadOnly on its own.
        var shadowLayerRange = new VkImageSubresourceRange
        {
            AspectMask = VkImageAspectFlags.DepthBit,
            BaseMipLevel = 0,
            LevelCount = 1,
            BaseArrayLayer = cascadeIndex,
            LayerCount = 1,
        };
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
                    SubresourceRange = shadowLayerRange,
                },
            ]
        );

        var depthAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = shadowView.VkImageView,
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

        _commandBuffer.SetViewport(
            0,
            [new VkViewport { Width = ShadowMapSize, Height = ShadowMapSize, MaxDepth = 1 }]
        );
        _commandBuffer.SetScissor(0, [new VkRect2D(new VkExtent2D(ShadowMapSize, ShadowMapSize))]);

        _commandBuffer.BindPipeline(
            VkPipelineBindPoint.Graphics,
            solidPipeline
        );
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);

        // Solid casters use the vertex-only pipeline, which keeps the rasteriser's early depth and polygon
        // offset. Transparent surfaces cast no opaque shadow.
        for (var i = 0; i < scene.EffectiveObjectCount; i++)
        {
            var sceneObject = scene.Objects[i];
            if (sceneObject.Material.AlphaMode != AlphaMode.Opaque || sceneObject.PlasmaProxy)
                continue;
            if (!LayerFramePlan.ObjectVisible(scene, sceneObject))
                continue;

            var push = new ObjectConstants
            {
                Model = sceneObject.Model,
                BaseColor = sceneObject.Material.BaseColor,
                Emissive = sceneObject.Material.Emissive,
                Metallic = sceneObject.Material.Metallic,
                Roughness = sceneObject.Material.Roughness,
                BaseColorTexture = sceneObject.Material.BaseColorTexture,
                MetallicRoughnessTexture = sceneObject.Material.MetallicRoughnessTexture,
                NormalTexture = sceneObject.Material.NormalTexture,
                NormalScale = sceneObject.Material.NormalScale,
                ShadowMatrixIndex = shadowMatrixIndex,
            };

            _commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.VertexBit,
                new ByteSize(0),
                push
            );

            BindMesh(sceneObject.MeshIndex);
            _commandBuffer.DrawIndexed(MeshIndexCount(sceneObject.MeshIndex), 1, 0, 0, 0);
        }

        // Masked casters: the alpha-test fragment stage needs the material texture and cutoff.
        var maskedPipelineBound = false;
        for (var i = 0; i < scene.EffectiveObjectCount; i++)
        {
            var sceneObject = scene.Objects[i];
            if (sceneObject.Material.AlphaMode != AlphaMode.Mask || sceneObject.PlasmaProxy)
                continue;
            if (!LayerFramePlan.ObjectVisible(scene, sceneObject))
                continue;

            if (!maskedPipelineBound)
            {
                _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, maskedPipeline);
                maskedPipelineBound = true;
            }

            var push = new ObjectConstants
            {
                Model = sceneObject.Model,
                BaseColor = sceneObject.Material.BaseColor,
                Emissive = sceneObject.Material.Emissive,
                Metallic = sceneObject.Material.Metallic,
                Roughness = sceneObject.Material.Roughness,
                BaseColorTexture = sceneObject.Material.BaseColorTexture,
                MetallicRoughnessTexture = sceneObject.Material.MetallicRoughnessTexture,
                NormalTexture = sceneObject.Material.NormalTexture,
                NormalScale = sceneObject.Material.NormalScale,
                ShadowMatrixIndex = shadowMatrixIndex,
                MaterialFlags = (int)AlphaMode.Mask,
                AlphaCutoff = sceneObject.Material.AlphaCutoff,
            };

            _commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                new ByteSize(0),
                push
            );

            BindMesh(sceneObject.MeshIndex);
            _commandBuffer.DrawIndexed(MeshIndexCount(sceneObject.MeshIndex), 1, 0, 0, 0);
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
                    SubresourceRange = shadowLayerRange,
                },
            ]
        );
    }

    /// <summary>
    ///     Renders the six faces of the first point light's shadow array, one 2D layer at a time. The vertex
    ///     shader is shared with the directional pass; the fragment shader writes distance/range as the
    ///     fragment's depth, which is what the PBR pass compares against when it samples.
    /// </summary>
    private unsafe void RecordPointShadowPass(Scene scene, int lightIndex)
    {
        if (lightIndex < 0)
            return;

        var pointShadowImage = _pointShadowImage.VkImage;

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.EarlyFragmentTestsBit,
            VkPipelineStageFlags.EarlyFragmentTestsBit | VkPipelineStageFlags.LateFragmentTestsBit,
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
                    Image = pointShadowImage,
                    SubresourceRange = _pointShadowImage.GetFullRange(VkImageAspectFlags.DepthBit),
                },
            ]
        );

        for (var face = 0; face < 6; face++)
        {
            var depthAttachment = new VkRenderingAttachmentInfo
            {
                ImageView = _pointShadowFaceViews[face].VkImageView,
                ImageLayout = VkImageLayout.DepthAttachmentOptimal,
                LoadOp = VkAttachmentLoadOp.Clear,
                StoreOp = VkAttachmentStoreOp.Store,
                ClearValue = new VkClearDepthStencilValue { Depth = 1.0f },
            };

            _commandBuffer.BeginRendering(
                new VkRenderingInfo
                {
                    RenderArea = new VkRect2D(new VkExtent2D(PointShadowSize, PointShadowSize)),
                    LayerCount = 1,
                    ColorAttachmentCount = 0,
                    DepthAttachment = &depthAttachment,
                }
            );

            _commandBuffer.SetViewport(
                0,
                [new VkViewport { Width = PointShadowSize, Height = PointShadowSize, MaxDepth = 1 }]
            );
            _commandBuffer.SetScissor(0, [new VkRect2D(new VkExtent2D(PointShadowSize, PointShadowSize))]);

            _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _pointShadowPipeline);
            _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);

            foreach (var sceneObject in scene.Objects)
            {
                if (sceneObject.Material.AlphaMode == AlphaMode.Blend || sceneObject.PlasmaProxy)
                    continue;
                if (!LayerFramePlan.ObjectVisible(scene, sceneObject))
                    continue;

                var push = new ObjectConstants
                {
                    Model = sceneObject.Model,
                    BaseColor = sceneObject.Material.BaseColor,
                    Emissive = sceneObject.Material.Emissive,
                    Metallic = sceneObject.Material.Metallic,
                    Roughness = sceneObject.Material.Roughness,
                    BaseColorTexture = sceneObject.Material.BaseColorTexture,
                    MetallicRoughnessTexture = sceneObject.Material.MetallicRoughnessTexture,
                    NormalTexture = sceneObject.Material.NormalTexture,
                    NormalScale = sceneObject.Material.NormalScale,
                    ShadowMatrixIndex = face,
                };

                _commandBuffer.PushConstants(
                    _pipelineLayout,
                    VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                    new ByteSize(0),
                    push
                );

                BindMesh(sceneObject.MeshIndex);
                _commandBuffer.DrawIndexed(MeshIndexCount(sceneObject.MeshIndex), 1, 0, 0, 0);
            }

            _commandBuffer.EndRendering();
        }

        // The pass writes depth from the fragment shader, so the write happens in the late tests stage;
        // a barrier that only waits on early tests does not order these writes against the sampling below.
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.LateFragmentTestsBit,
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
                    Image = pointShadowImage,
                    SubresourceRange = _pointShadowImage.GetFullRange(VkImageAspectFlags.DepthBit),
                },
            ]
        );
    }

    /// <summary>
    ///     Draws the sky and the opaque PBR geometry into the linear HDR target. With MSAA the scene is resolved
    ///     at the end of this pass into <c>_hdrResolve</c> so the atmosphere pass can sample it; the particle pass
    ///     then loads the atmosphere-composited working target and resolves it over <c>_hdrResolve</c>.
    /// </summary>
    private unsafe void RecordScenePass(Scene scene, int imageIndex, LayerFramePlan plan)
    {
        var multisampled = _sampleCount != VkSampleCountFlags._1Bit;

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
                    Image = _hdrResolveImage.VkImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );

        if (multisampled)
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
                        Image = _hdrColorImage.VkImage,
                        SubresourceRange = _colorRange,
                    },
                ]
            );
        }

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
                    Image = _depthImage.VkImage,
                    SubresourceRange = _depthImage.GetFullRange(VkImageAspectFlags.DepthBit),
                },
            ]
        );

        var clearColor = !plan.DrawSky
            ? new float4(0, 0, 0, 1)
            : scene.Sky == SkyMode.Atmosphere
                ? new float4(0, 0, 0, 1)
                : new float4(scene.Background.X, scene.Background.Y, scene.Background.Z, 1);

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = multisampled ? _hdrColorView.VkImageView : _hdrResolveView.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = clearColor },
            ResolveMode = multisampled ? VkResolveModeFlags.AverageBit : VkResolveModeFlags.None,
            ResolveImageView = multisampled ? _hdrResolveView.VkImageView : default,
            ResolveImageLayout = VkImageLayout.ColorAttachmentOptimal,
        };

        var depthAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _depthView.VkImageView,
            ImageLayout = VkImageLayout.DepthAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            // 必须 Store：后续的粒子 / 线 overlay / 透明 / SSR 全都要采样这张深度图（软粒子、折射、轨道线遮挡）。
            // 之前写 DontCare，规范允许驱动在结束渲染时丢弃深度内容——实测地图视图里读回来是清屏值。
            StoreOp = VkAttachmentStoreOp.Store,
            // Reversed-Z: clear to the far plane (0); nearer fragments test GreaterOrEqual.
            ClearValue = new VkClearDepthStencilValue { Depth = 0.0f },
        };

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(_renderExtent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
                DepthAttachment = &depthAttachment,
            }
        );

        _commandBuffer.SetViewport(0, [new VkViewport { Width = _renderExtent.Width, Height = _renderExtent.Height, MaxDepth = 1 }]);
        _commandBuffer.SetScissor(0, [new VkRect2D(_renderExtent)]);

        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);

        // Background first: no depth test and no depth write, so geometry always wins. Both sky modes draw the
        // same full-screen pass; Space is the star field with no atmosphere in front of it, which is what the
        // frame constants already encode (SkyMode.Space forces the atmosphere weight to zero). Only the flat
        // SkyMode.None view keeps the clear colour.
        if (plan.DrawSky && scene.Sky != SkyMode.None)
        {
            _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _skyPipeline);
            _commandBuffer.Draw(3, 1, 0, 0);
        }

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _pbrPipeline);
        // Bit 0: double-sided (no cull). Bit 1: masked + MSAA alpha-to-coverage pipeline. Starts at the plain
        // pipeline bound above.
        var boundVariant = 0;

        // Opaque and masked only: blended surfaces live in their own pass, after the scene colour has been
        // resolved, because they refract it.
        for (var i = 0; i < scene.EffectiveObjectCount; i++)
        {
            var sceneObject = scene.Objects[i];
            if (sceneObject.Material.AlphaMode == AlphaMode.Blend || sceneObject.PlasmaProxy)
                continue;
            if (!LayerFramePlan.ObjectVisible(scene, sceneObject))
                continue;

            var variant = 0;
            if (sceneObject.Material.DoubleSided)
                variant |= 1;
            if (multisampled && sceneObject.Material.AlphaMode == AlphaMode.Mask && _pbrMaskedStages is not null)
                variant |= 2;

            if (variant != boundVariant)
            {
                boundVariant = variant;
                _commandBuffer.BindPipeline(
                    VkPipelineBindPoint.Graphics,
                    variant switch
                    {
                        0 => _pbrPipeline,
                        1 => _pbrNoCullPipeline,
                        2 => _pbrMaskedPipeline,
                        _ => _pbrMaskedNoCullPipeline,
                    }
                );
            }

            DrawObject(sceneObject);
        }

        // Particles are not drawn here: they need the depth buffer readable, which the attachment layout does
        // not allow inside the pass that writes it. The atmosphere pass runs next, then the particle pass.
        _commandBuffer.EndRendering();

        // The opaque scene (with sky) is now in _hdrResolve (directly at 1x, via resolve at MSAA); make it and
        // the depth buffer readable for the fullscreen atmosphere pass.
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

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.EarlyFragmentTestsBit | VkPipelineStageFlags.LateFragmentTestsBit,
            VkPipelineStageFlags.EarlyFragmentTestsBit | VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.DepthStencilAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.DepthStencilAttachmentReadBit | VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.DepthAttachmentOptimal,
                    NewLayout = VkImageLayout.DepthReadOnlyOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _depthImage.VkImage,
                    SubresourceRange = _depthImage.GetFullRange(VkImageAspectFlags.DepthBit),
                },
            ]
        );
    }

    /// <summary>
    ///     Applies atmospheric scattering (aerial perspective + planet limb halo) to the opaque scene + sky
    ///     right after the scene pass, writing the result into the working HDR target. Because this runs BEFORE
    ///     the additive particle / plume / plasma passes, emissive effects sit on top of the atmosphere rather
    ///     than being attenuated or washed out by it. Frames with SkyDensityScale = 0 (airless bodies, the VAB)
    ///     copy the scene through; the map view keeps SkyMode.None for its background yet still scatters here.
    /// </summary>
    private unsafe void RecordAtmospherePass(Scene scene, bool scatterEnabled)
    {
        // Working target is fully overwritten by the fullscreen pass; discard whatever the scene pass left.
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TopOfPipeBit | VkPipelineStageFlags.ColorAttachmentOutputBit,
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
                    Image = _hdrColorImage.VkImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _hdrColorView.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 0) },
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

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _atmospherePipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);
        // Layer isolation: false copies the opaque scene straight into the working HDR target (no scattering).
        _commandBuffer.PushConstants(
            _pipelineLayout,
            VkShaderStageFlags.FragmentBit,
            new ByteSize(0),
            scatterEnabled ? 1.0f : 0.0f
        );
        _commandBuffer.Draw(3, 1, 0, 0);

        _commandBuffer.EndRendering();
    }

    /// <summary>
    ///     Draws the sea surfaces (see <see cref="Scene.WaterSurfaces" />): one full-screen analytic sphere per
    ///     entry, drawn over the working HDR target right after the atmosphere pass and before the additive
    ///     particle / plume passes. The target is loaded (not cleared) and the pass blends premultiplied
    ///     coverage, so pixels without water keep the atmosphere pass's result and the analytic silhouette /
    ///     waterline fade over one pixel. Pixels that are sea sample the already resolved opaque scene
    ///     (<c>_hdrResolve</c>, pre-atmosphere) for refraction and apply their own aerial perspective.
    /// </summary>
    private unsafe void RecordOceanPass(Scene scene)
    {
        int count = Math.Min(
            scene.WaterSurfaceCount,
            Math.Min(scene.WaterSurfaces.Length, Scene.MaxWaterSurfaces)
        );
        if (count <= 0)
            return;

        // The atmosphere pass wrote this colour target as an attachment; make those writes visible to the
        // load/blend this pass performs on the same layout (same sync the particle pass does).
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.ColorAttachmentReadBit | VkAccessFlags.ColorAttachmentWriteBit,
                    OldLayout = VkImageLayout.ColorAttachmentOptimal,
                    NewLayout = VkImageLayout.ColorAttachmentOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _hdrColorImage.VkImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _hdrColorView.VkImageView,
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

        for (var i = 0; i < count; i++)
        {
            WaterSurface water = scene.WaterSurfaces[i];
            if (water.Radius <= 0.0f)
                continue;

            Span<float> phases = stackalloc float[OceanWaveField.WaveCount];
            Span<float> noisePhases = stackalloc float[OceanWaveField.NoiseWaveCount];
            double anchorX = (double)water.GroundHi.X + water.GroundLo.X;
            double anchorZ = (double)water.GroundHi.Y + water.GroundLo.Y;
            OceanWaveField.ComputeBasePhases(
                anchorX,
                anchorZ,
                water.WaveScale,
                water.WindDirection.X,
                water.WindDirection.Y,
                phases
            );
            OceanWaveField.ComputeNoisePhases(anchorX, anchorZ, noisePhases);

            var push = new OceanConstants
            {
                CenterRadius = new float4(water.Center, water.Radius),
                CenterRadiusLo = new float4(water.CenterLo, water.OccluderRadius),
                Wave = new float4(water.WaveScale, water.WaveAmplitude, water.WaveSpeed, scene.WaterTime),
                WindMask = new float4(water.WindDirection.X, water.WindDirection.Y, water.UseMask, water.MaskTexture),
                DeepColor = new float4(water.DeepColor, water.FoamStrength),
                Absorption = new float4(water.Absorption, scene.TransparentRefraction),
                TerrainParams = new float4(water.SeaLevel, water.MetresPerRaw, water.HeightTexture, water.HeightTexture >= 0 ? 1f : 0f),
                Anchor = new float4(water.Anchor, water.BodyRotation),
                GroundHi = new float4(water.GroundHi, 0f),
                GroundLo = new float4(water.GroundLo, 0f),
                WavePhase0 = new float4(phases[0], phases[1], phases[2], phases[3]),
                WavePhase1 = new float4(phases[4], phases[5], phases[6], phases[7]),
                WaveNoisePhase = new float4(noisePhases[0], noisePhases[1], noisePhases[2], noisePhases[3]),
            };

            _commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                new ByteSize(0),
                push
            );

            // Near view: mesh ocean (polar grid around the camera, Gerstner + noise vertex displacement).
            // Far / map view: the old full-screen analytic sphere (the inflated body sphere hides the sea there).
            if (water.UseMask < 0.5f && _oceanGridIndexCount > 0)
            {
                _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _oceanMeshPipeline);
                _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);
                _commandBuffer.BindVertexBuffers(0, [_oceanGridViewBuffer], [new ByteSize64(0)]);
                _commandBuffer.BindIndexBuffer(_oceanGridIndexBuffer, new ByteSize64(0), VkIndexType.UInt32);
                _commandBuffer.DrawIndexed(_oceanGridIndexCount, 1, 0, 0, 0);
            }
            else
            {
                _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _oceanPipeline);
                _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);
                _commandBuffer.Draw(3, 1, 0, 0);
            }
        }

        _commandBuffer.EndRendering();
    }

    /// <summary>
    ///     Draws the additive particles and resolves the scene colour. This is a second dynamic-rendering pass
    ///     over the same multisampled colour target (loaded, not cleared) because the particle shader samples
    ///     the depth buffer, and a depth image cannot be read while it is a writable attachment. The depth is
    ///     transitioned to <c>DepthReadOnlyOptimal</c> first; the colour is resolved at the end of this pass,
    ///     which is the last pass to touch it.
    /// </summary>
    /// <summary>
    ///     Fills the volume push constants: the jet geometry derived from the nozzle physics (exit Mach, exit
    ///     pressure, shock-cell spacing), the gas optics and the current time for the turbulence scroll.
    /// </summary>
    /// <summary>
    ///     Builds this frame's light list from the scene's own <see cref="Scene.Lights" />, clamped to
    ///     <see cref="Scene.MaxLights" />. Nothing is synthesised here: the first point light among them owns the
    ///     cube shadow map, and the plume only draws, it does not light.
    /// </summary>
    private int GatherLights(Scene scene)
    {
        var count = Math.Min(scene.Lights.Length, Scene.MaxLights);
        for (var i = 0; i < count; i++)
            _lightsScratch[i] = scene.Lights[i];

        _sceneLightCount = count;

        return count;
    }

    private PlumeConstants? BuildPlumeConstants(Scene scene, in PlumeInstance plume, int plumeIndex)
    {
        var slot = plumeIndex >= 0 && plumeIndex < _displaySlots.Length ? _displaySlots[plumeIndex] : null;
        if (slot is null)
        {
            // The ladder fills a display slot for every live engine at the top of the frame; without one there is no
            // field to integrate, so the draw would only sample the fallback texel. Skipping it is the honest answer.
            return null;
        }

        var terrain = RocketPlume.ComputeTerrain(plume, scene.GroundPlaneHeight, scene.GroundPlaneEnabled);
        var soft = MathF.Max(scene.ParticleSoftDistance, 0.05f);

        // Fade a freshly built display in over a fraction of a second of wall time instead of popping: the reference
        // fields already look like a jet, so this is about not flashing the volume on, not about waiting for a solve.
        var progress = slot.Age / SimWarmupSeconds;
        // The display follows the smoothed pressure the box is built on, not the raw key value: the box moves over a
        // fraction of a second and the visible envelope has to move with it, continuously and with no step.
        var displayPlume = plume;
        displayPlume.AtmosphericPressure = slot.FieldPressure;
        return RocketPlume.BuildSolvedConstants(
            displayPlume,
            soft,
            scene.PlumeTime,
            slot.Domain,
            slot.FieldPressure,
            terrain,
            Math.Clamp(progress, 0.0f, 1.0f)
        );
    }
    /// <summary>
    ///     Draws the plume emission additively into the scene target. The draw is a camera-facing quad per
    ///     plume; the fragment shader ray-marches the jet volume, so the plume has real thickness and is
    ///     integrated correctly instead of being a thin shell.
    /// </summary>
    private void RecordPlumeGlowPass(Scene scene)
    {
        if (scene.PlumeCount <= 0)
            return;

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _plumeGlowPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _plumePipelineLayout, 0, _descriptorSet, []);

        for (var i = 0; i < scene.PlumeCount && i < Scene.MaxPlumes; i++)
        {
            var plume = scene.Plumes[i];
            if (plume.EffectiveThrottle <= 0.001f)
                continue;

            var constants = BuildPlumeConstants(scene, plume, i);
            if (constants is not { } push)
                continue;

            // Set 1 is this engine's own solved volume.
            _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _plumePipelineLayout, 1, SimDisplaySet(i), []);

            _commandBuffer.PushConstants(
                _plumePipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                new ByteSize(0),
                push
            );

            _commandBuffer.Draw(6, 1, 0, 0);
        }
    }
    /// <summary>
    ///     Draws the heat haze of the same plumes into the transparent target. It marches the same density field
    ///     and shifts the resolved scene by an amount proportional to the optical depth, so thick gas shimmers
    ///     more than the thin tip.
    /// </summary>
    private void RecordPlumeDistortionPass(Scene scene)
    {
        // The haze marches the solver's volume, which the Waterfall path does not have (and does not solve), so
        // there is nothing to refract in that mode.
        if (scene.Plume != PlumeStyle.Solver)
            return;

        if (scene.PlumeCount <= 0)
            return;

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _plumeDistortionPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _plumePipelineLayout, 0, _descriptorSet, []);

        for (var i = 0; i < scene.PlumeCount && i < Scene.MaxPlumes; i++)
        {
            var plume = scene.Plumes[i];
            if (plume.EffectiveThrottle <= 0.001f || plume.Distortion <= 0.001f)
                continue;

            var constants = BuildPlumeConstants(scene, plume, i);
            if (constants is not { } push)
                continue;

            _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _plumePipelineLayout, 1, SimDisplaySet(i), []);

            _commandBuffer.PushConstants(
                _plumePipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                new ByteSize(0),
                push
            );

            _commandBuffer.Draw(6, 1, 0, 0);
        }
    }

    private unsafe void RecordParticlePass(Scene scene, int particleCount, LayerFramePlan plan)
    {
        var multisampled = _sampleCount != VkSampleCountFlags._1Bit;

        // The particle pass loads the atmosphere-composited working target the atmosphere pass just wrote.
        // (The depth buffer was already transitioned to DepthReadOnly by RecordScenePass.)
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.ColorAttachmentReadBit | VkAccessFlags.ColorAttachmentWriteBit,
                    OldLayout = VkImageLayout.ColorAttachmentOptimal,
                    NewLayout = VkImageLayout.ColorAttachmentOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _hdrColorImage.VkImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _hdrColorView.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Load,
            StoreOp = VkAttachmentStoreOp.Store,
            ResolveMode = multisampled ? VkResolveModeFlags.AverageBit : VkResolveModeFlags.None,
            ResolveImageView = multisampled ? _hdrResolveView.VkImageView : default,
            ResolveImageLayout = VkImageLayout.ColorAttachmentOptimal,
        };

        var depthAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _depthView.VkImageView,
            ImageLayout = VkImageLayout.DepthReadOnlyOptimal,
            LoadOp = VkAttachmentLoadOp.Load,
            StoreOp = VkAttachmentStoreOp.DontCare,
        };

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(_renderExtent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
                DepthAttachment = &depthAttachment,
            }
        );

        _commandBuffer.SetViewport(0, [new VkViewport { Width = _renderExtent.Width, Height = _renderExtent.Height, MaxDepth = 1 }]);
        _commandBuffer.SetScissor(0, [new VkRect2D(_renderExtent)]);

        if (particleCount > 0 && plan.DrawParticles)
        {
            _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _particlePipeline);
            _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);
            _commandBuffer.Draw(6, particleCount, 0, 0);
        }

        if (plan.DrawPlasma)
            RecordPlasmaPass(scene);

        // Plume emission shares the pass: additive, depth tested, written before the resolve so bloom sees it.
        // The two plume renderers are mutually exclusive, so the style picks exactly one of them.
        if (plan.DrawPlume)
        {
            if (scene.Plume == PlumeStyle.Solver)
                RecordPlumeGlowPass(scene);
            else
                RecordWaterfallPlumePass(scene);
        }

        _commandBuffer.EndRendering();

        if (multisampled)
        {
            // Resolve image is written as the resolve destination; lines, transparent, SSR, bloom and composite sample it.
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
            return;
        }

        // Single-sample: copy the working target back into _hdrResolve (the image every downstream pass reads).
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ColorAttachmentOutputBit | VkPipelineStageFlags.FragmentShaderBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.TransferReadBit,
                    OldLayout = VkImageLayout.ColorAttachmentOptimal,
                    NewLayout = VkImageLayout.TransferSrcOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _hdrColorImage.VkImage,
                    SubresourceRange = _colorRange,
                },
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ShaderReadBit,
                    DstAccessMask = VkAccessFlags.TransferWriteBit,
                    OldLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    NewLayout = VkImageLayout.TransferDstOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _hdrResolveImage.VkImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );

        var copyRegion = new VkImageCopy
        {
            SrcSubresource = new VkImageSubresourceLayers
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
            DstSubresource = new VkImageSubresourceLayers
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
            SrcOffset = new VkOffset3D(0, 0, 0),
            DstOffset = new VkOffset3D(0, 0, 0),
            Extent = new VkExtent3D(_renderExtent.Width, _renderExtent.Height, 1),
        };

        _commandBuffer.CopyImage(
            _hdrColorImage.VkImage,
            VkImageLayout.TransferSrcOptimal,
            _hdrResolveImage.VkImage,
            VkImageLayout.TransferDstOptimal,
            [copyRegion]
        );

        _commandBuffer.PipelineBarrier(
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
                    Image = _hdrResolveImage.VkImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );
    }

    /// <summary>
    ///     Draws the Firefly-style reentry plasma passes on the vessel's own meshes: windward glow, bow-shock
    ///     bowl, flow-extruded streaks and the wrap layer. Additive, depth-tested against the reversed-Z main
    ///     depth, inside the particle pass so the glow is bloomed and sits under the transparent pass. Visibility
    ///     comes from the airstream depth map rendered earlier this frame.
    /// </summary>
    private unsafe void RecordPlasmaPass(Scene scene)
    {
        int count = Math.Min(scene.PlasmaCount, Math.Min(scene.Plasmas.Length, Scene.MaxPlasmas));
        if (count <= 0)
            return;

        var pipe = _pipelineLayout;
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, pipe, 0, _descriptorSet, []);

        for (var pi = 0; pi < count; pi++)
        {
            PlasmaInstance plasma = scene.Plasmas[pi];
            float entry = plasma.EntryStrength;
            if (entry <= 0.004f)
                continue;

            float extent = MathF.Max(plasma.AirstreamExtent, 0.05f);
            float reach = MathF.Max(plasma.AirstreamReach, 0.05f);

            void DrawObjects(float mode, bool proxyOnly)
            {
                for (var i = 0; i < scene.EffectiveObjectCount; i++)
                {
                    SceneObject sceneObject = scene.Objects[i];
                    if (sceneObject.PlasmaGroup != pi + 1 || sceneObject.PlasmaProxy != proxyOnly)
                        continue;

                    var push = new PlasmaMeshConstants
                    {
                        Model = sceneObject.Model,
                        OriginExtent = new float4(plasma.Position, extent),
                        ModeParams = new float4(mode, entry, plasma.FxState, sceneObject.SurfaceTemperatureK),
                        FlowParams = new float4(plasma.Wind, plasma.Speed),
                        ShapeParams = new float4(
                            plasma.ShipRadius,
                            plasma.ShipHalfLength,
                            plasma.Mach,
                            plasma.AngleOfAttackDeg
                        ),
                        TimeSeed = new float4(scene.PlumeTime, plasma.Seed, 0f, 0f),
                        ColorGlow = ReentryPalette.Glow,
                        ColorHot = ReentryPalette.Hot,
                        ColorBlue = ReentryPalette.Blue,
                        AirstreamParams = new float4(reach, pi, 1f, 0f),
                    };

                    _commandBuffer.PushConstants(
                        pipe,
                        VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit | VkShaderStageFlags.GeometryBit,
                        new ByteSize(0),
                        push
                    );

                    BindMesh(sceneObject.MeshIndex);
                    _commandBuffer.DrawIndexed(MeshIndexCount(sceneObject.MeshIndex), 1, 0, 0, 0);
                }
            }

            // 1) Firefly GlowPass on the real hull meshes (premultiplied alpha, covers the windward skin).
            _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _plasmaGlowPipeline);
            DrawObjects(0f, proxyOnly: false);

            // 2) Shape-conforming plasma sheath on the per-part proxy (mode 5, additive): inflated along the
            //    proxy normals with local-thickness weights so it wraps every part / side booster individually.
            _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _plasmaMeshPipeline);
            DrawObjects(5f, proxyOnly: true);

            // 3) Firefly MainPass port (geometry shader): flow-extruded streak ribbons from visible rim edges.
            _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _plasmaStreakPipeline);
            DrawObjects(4f, proxyOnly: true);
        }
    }
    /// <summary>
    ///     Draws the alpha-blended surfaces into their own premultiplied target, back to front. They run after the
    ///     opaque pass has been resolved because they refract the scene colour behind them; the depth buffer is
    ///     read-only here, so glass is still occluded by opaque geometry. The composite pass merges the layer.
    /// </summary>
    private unsafe void RecordTransparentPass(Scene scene, LayerFramePlan plan)
    {
        var multisampled = _sampleCount != VkSampleCountFlags._1Bit;

        TransitionColorImage(
            multisampled ? _transparentColorImage.VkImage : _transparentResolveImage.VkImage,
            VkImageLayout.Undefined,
            VkImageLayout.ColorAttachmentOptimal,
            VkAccessFlags.None,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkPipelineStageFlags.TopOfPipeBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = multisampled ? _transparentColorView.VkImageView : _transparentResolveView.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 0) },
            ResolveMode = multisampled ? VkResolveModeFlags.AverageBit : VkResolveModeFlags.None,
            ResolveImageView = multisampled ? _transparentResolveView.VkImageView : default,
            ResolveImageLayout = VkImageLayout.ColorAttachmentOptimal,
        };

        var depthAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _depthView.VkImageView,
            ImageLayout = VkImageLayout.DepthReadOnlyOptimal,
            LoadOp = VkAttachmentLoadOp.Load,
            StoreOp = VkAttachmentStoreOp.DontCare,
        };

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(_renderExtent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
                DepthAttachment = &depthAttachment,
            }
        );

        _commandBuffer.SetViewport(0, [new VkViewport { Width = _renderExtent.Width, Height = _renderExtent.Height, MaxDepth = 1 }]);
        _commandBuffer.SetScissor(0, [new VkRect2D(_renderExtent)]);

        // Back to front, depth tested against the opaque pass, depth writes off.
        var blendCount = 0;
        for (var i = 0; i < scene.EffectiveObjectCount && plan.DrawTransparent && blendCount < MaxTransparentObjects; i++)
        {
            var sceneObject = scene.Objects[i];
            if (sceneObject.Material.AlphaMode != AlphaMode.Blend)
                continue;

            // Row-vector matrices keep the translation in the last row.
            var origin = sceneObject.Model.W;
            var toCamera = new float3(origin.X, origin.Y, origin.Z) - scene.Camera.Position;

            _transparentIndices[blendCount] = i;
            _transparentDistances[blendCount] = toCamera.Length();
            blendCount++;
        }

        if (blendCount > 0)
        {
            TransparentOrder.SortBackToFront(_transparentIndices, _transparentDistances, blendCount);
            _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _pbrBlendPipeline);
            _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);

            for (var i = 0; i < blendCount; i++)
                DrawObject(scene.Objects[_transparentIndices[i]]);
        }

        // The plume's heat haze is a refractive layer too, so it composites with the transparent surfaces.
        if ((plan.DrawTransparent && blendCount > 0) || (plan.DrawPlume && scene.PlumeCount > 0))
            RecordPlumeDistortionPass(scene);

        _commandBuffer.EndRendering();

        TransitionColorImage(
            _transparentResolveImage.VkImage,
            VkImageLayout.ColorAttachmentOptimal,
            VkImageLayout.ShaderReadOnlyOptimal,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkAccessFlags.ShaderReadBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.FragmentShaderBit
        );
    }

    /// <summary>
    ///     Ray-marches the resolved colour and depth for reflective pixels and writes the result (colour in rgb,
    ///     confidence in alpha) into the full-resolution SSR target, which the composite mixes in. Runs after the
    ///     particle pass: that is the point where the scene colour and depth are final and shader readable.
    /// </summary>
    private unsafe void RecordSsReflectionPass()
    {
        TransitionColorImage(
            _ssrImage.VkImage,
            VkImageLayout.Undefined,
            VkImageLayout.ColorAttachmentOptimal,
            VkAccessFlags.None,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkPipelineStageFlags.TopOfPipeBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _ssrView.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 0) },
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

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _ssrPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);
        _commandBuffer.Draw(3, 1, 0, 0);

        _commandBuffer.EndRendering();

        TransitionColorImage(
            _ssrImage.VkImage,
            VkImageLayout.ColorAttachmentOptimal,
            VkImageLayout.ShaderReadOnlyOptimal,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkAccessFlags.ShaderReadBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.FragmentShaderBit
        );
    }

    /// <summary>
    ///     Converts the linear HDR scene image to display space: exposure, ACES, the sRGB transfer and a code
    ///     unit of dither. Without post AA it writes the presentation image directly (<paramref name="finalLayout" />
    ///     = PresentSrcKHR); with SMAA it writes the off-screen LDR target (<paramref name="finalLayout" /> =
    ///     ShaderReadOnlyOptimal) that the anti-aliasing passes filter afterwards.
    /// </summary>
    private unsafe void RecordCompositePass(VkImage targetImage, VkImageView targetView, VkImageLayout finalLayout, bool bloomEnabled)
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
                    Image = targetImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = targetView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 1) },
        };

        // The composite writes the presentation-resolution target (swapchain or _ldrImage); it resolves the
        // supersampled HDR scene down to _extent, so its render area / viewport stay at the output extent.
        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(_extent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
            }
        );

        _commandBuffer.SetViewport(0, [new VkViewport { Width = _extent.Width, Height = _extent.Height, MaxDepth = 1 }]);
        _commandBuffer.SetScissor(0, [new VkRect2D(_extent)]);

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _compositePipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 1, _bloomCompositeSet, []);
        // x: bloom enabled, y: supersampling resolve (HDR rendered above output resolution), z/w: 1 / output size.
        bool supersampled = _renderExtent.Width != _extent.Width || _renderExtent.Height != _extent.Height;
        _commandBuffer.PushConstants(
            _pipelineLayout,
            VkShaderStageFlags.FragmentBit,
            new ByteSize(0),
            new float4(
                bloomEnabled ? 1.0f : 0.0f,
                supersampled ? 1.0f : 0.0f,
                1.0f / _extent.Width,
                1.0f / _extent.Height
            )
        );
        _commandBuffer.Draw(3, 1, 0, 0);

        _commandBuffer.EndRendering();

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            finalLayout == VkImageLayout.PresentSrcKHR ? VkPipelineStageFlags.BottomOfPipeBit : VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    DstAccessMask = finalLayout == VkImageLayout.PresentSrcKHR ? VkAccessFlags.None : VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.ColorAttachmentOptimal,
                    NewLayout = finalLayout,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = targetImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );
    }

    /// <summary>
    ///     Renders the scene from the camera mirrored across the planar reflection plane into a half-resolution
    ///     target, so flat reflective surfaces can sample real geometry instead of only the procedural sky.
    ///     Blend objects and particles are skipped: the mirror is meant to be read as a specular environment.
    /// </summary>
    private unsafe void RecordReflectionPass(Scene scene)
    {
        var extent = new VkExtent2D(Math.Max(1, _renderExtent.Width / 2), Math.Max(1, _renderExtent.Height / 2));

        TransitionColorImage(
            _reflectionImage.VkImage,
            VkImageLayout.Undefined,
            VkImageLayout.ColorAttachmentOptimal,
            VkAccessFlags.None,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkPipelineStageFlags.TopOfPipeBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit
        );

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
                    Image = _reflectionDepthImage.VkImage,
                    SubresourceRange = _reflectionDepthImage.GetFullRange(VkImageAspectFlags.DepthBit),
                },
            ]
        );

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _reflectionView.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 1) },
        };

        var depthAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _reflectionDepthView.VkImageView,
            ImageLayout = VkImageLayout.DepthAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.DontCare,
            ClearValue = new VkClearDepthStencilValue { Depth = 1.0f },
        };

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(extent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &colorAttachment,
                DepthAttachment = &depthAttachment,
            }
        );

        _commandBuffer.SetViewport(0, [new VkViewport { Width = extent.Width, Height = extent.Height, MaxDepth = 1 }]);
        _commandBuffer.SetScissor(0, [new VkRect2D(extent)]);

        // The mirror set carries the reflected camera; every other binding is the same as the main pass.
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _mirrorDescriptorSet, []);

        // Sky first: a smooth floor mostly reflects the sky.
        if ((scene.VerificationMask & VerificationLayer.Sky) != 0)
        {
            _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _skyReflectionPipeline);
            _commandBuffer.Draw(3, 1, 0, 0);
        }

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _pbrMirrorPipeline);

        for (var i = 0; i < scene.EffectiveObjectCount; i++)
        {
            var sceneObject = scene.Objects[i];
            if (sceneObject.Material.AlphaMode == AlphaMode.Blend || sceneObject.PlasmaProxy)
                continue;
            if (!LayerFramePlan.ObjectVisible(scene, sceneObject))
                continue;

            DrawObject(sceneObject);
        }

        _commandBuffer.EndRendering();

        TransitionColorImage(
            _reflectionImage.VkImage,
            VkImageLayout.ColorAttachmentOptimal,
            VkImageLayout.ShaderReadOnlyOptimal,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkAccessFlags.ShaderReadBit,
            VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkPipelineStageFlags.FragmentShaderBit
        );
    }

    /// <summary>
    ///     Captures the local scene into the six faces of the reflection probe. Each face is a small 1x pass with
    ///     its own depth slice; the PBR shader selects the face matrix through the push constant, and the probe
    ///     sky shader fills the empty directions with the procedural sky.
    /// </summary>
    private unsafe void RecordProbeCapturePass(Scene scene)
    {
        var extent = new VkExtent2D(ProbeSize, ProbeSize);

        for (var face = 0; face < 6; face++)
        {
            var layerRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = face,
                LayerCount = 1,
            };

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
                        Image = _probeImage.VkImage,
                        SubresourceRange = layerRange,
                    },
                ]
            );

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
                        Image = _probeDepthImage.VkImage,
                        SubresourceRange = _probeDepthImage.GetFullRange(VkImageAspectFlags.DepthBit),
                    },
                ]
            );

            var colorAttachment = new VkRenderingAttachmentInfo
            {
                ImageView = _probeFaceViews[face].VkImageView,
                ImageLayout = VkImageLayout.ColorAttachmentOptimal,
                LoadOp = VkAttachmentLoadOp.Clear,
                StoreOp = VkAttachmentStoreOp.Store,
                ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 1) },
            };

            var depthAttachment = new VkRenderingAttachmentInfo
            {
                ImageView = _probeDepthView.VkImageView,
                ImageLayout = VkImageLayout.DepthAttachmentOptimal,
                LoadOp = VkAttachmentLoadOp.Clear,
                StoreOp = VkAttachmentStoreOp.DontCare,
                ClearValue = new VkClearDepthStencilValue { Depth = 1.0f },
            };

            _commandBuffer.BeginRendering(
                new VkRenderingInfo
                {
                    RenderArea = new VkRect2D(extent),
                    LayerCount = 1,
                    ColorAttachmentCount = 1,
                    ColorAttachments = &colorAttachment,
                    DepthAttachment = &depthAttachment,
                }
            );

            _commandBuffer.SetViewport(0, [new VkViewport { Width = extent.Width, Height = extent.Height, MaxDepth = 1 }]);
            _commandBuffer.SetScissor(0, [new VkRect2D(extent)]);

            _commandBuffer.BindDescriptorSet(
                VkPipelineBindPoint.Graphics,
                _pipelineLayout,
                0,
                _probeDescriptorSet,
                []
            );

            // Sky first: directions with no geometry become the procedural sky, not black.
            if ((scene.VerificationMask & VerificationLayer.Sky) != 0)
            {
                _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _probeSkyPipeline);
                _commandBuffer.PushConstants(
                    _pipelineLayout,
                    VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                    new ByteSize(0),
                    new ObjectConstants { ShadowMatrixIndex = face, AlphaCutoff = 0.5f }
                );
                _commandBuffer.Draw(3, 1, 0, 0);
            }

            _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _pbrMirrorPipeline);

            for (var i = 0; i < scene.EffectiveObjectCount; i++)
            {
                var sceneObject = scene.Objects[i];
                if (sceneObject.Material.AlphaMode == AlphaMode.Blend || sceneObject.PlasmaProxy)
                    continue;
                if (!LayerFramePlan.ObjectVisible(scene, sceneObject))
                    continue;

                DrawObject(sceneObject, face);
            }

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
                        Image = _probeImage.VkImage,
                        SubresourceRange = layerRange,
                    },
                ]
            );
        }

        // Blit the capture down its mip chain (all six layers at once) so roughness can sample a blurred probe.
        var wholeImage = _probeImage.GetFullRange(VkImageAspectFlags.ColorBit);
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ColorAttachmentOutputBit | VkPipelineStageFlags.FragmentShaderBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit | VkAccessFlags.ShaderReadBit,
                    DstAccessMask = VkAccessFlags.TransferReadBit | VkAccessFlags.TransferWriteBit,
                    OldLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    NewLayout = VkImageLayout.General,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _probeImage.VkImage,
                    SubresourceRange = wholeImage,
                },
            ]
        );

        for (var level = 0; level < ProbeLevels - 1; level++)
        {
            var sourceSize = Math.Max(1, ProbeSize >> level);
            var destinationSize = Math.Max(1, ProbeSize >> (level + 1));

            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = VkImageAspectFlags.ColorBit,
                    MipLevel = level,
                    BaseArrayLayer = 0,
                    LayerCount = 6,
                },
                DstSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = VkImageAspectFlags.ColorBit,
                    MipLevel = level + 1,
                    BaseArrayLayer = 0,
                    LayerCount = 6,
                },
            };
            blit.SrcOffsets[0] = new VkOffset3D(0, 0, 0);
            blit.SrcOffsets[1] = new VkOffset3D(sourceSize, sourceSize, 1);
            blit.DstOffsets[0] = new VkOffset3D(0, 0, 0);
            blit.DstOffsets[1] = new VkOffset3D(destinationSize, destinationSize, 1);

            _commandBuffer.BlitImage(
                _probeImage.VkImage,
                VkImageLayout.General,
                _probeImage.VkImage,
                VkImageLayout.General,
                [blit],
                VkFilter.Linear
            );

            // The next level reads what this blit just wrote, so order the write before it.
            _commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                [],
                [
                    new VkImageMemoryBarrier
                    {
                        SrcAccessMask = VkAccessFlags.TransferWriteBit,
                        DstAccessMask = VkAccessFlags.TransferReadBit,
                        OldLayout = VkImageLayout.General,
                        NewLayout = VkImageLayout.General,
                        SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        Image = _probeImage.VkImage,
                        SubresourceRange = wholeImage,
                    },
                ]
            );
        }

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.TransferReadBit | VkAccessFlags.TransferWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.General,
                    NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _probeImage.VkImage,
                    SubresourceRange = wholeImage,
                },
            ]
        );
    }

    /// <summary>Transitions a colour image between attachment and sampled layouts.</summary>
    private unsafe void TransitionColorImage(
        VkImage image,
        VkImageLayout oldLayout,
        VkImageLayout newLayout,
        VkAccessFlags srcAccess,
        VkAccessFlags dstAccess,
        VkPipelineStageFlags srcStage,
        VkPipelineStageFlags dstStage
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
                    OldLayout = oldLayout,
                    NewLayout = newLayout,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = image,
                    SubresourceRange = _colorRange,
                },
            ]
        );
    }

    /// <summary>Draws one bloom stage: the full-screen triangle with the stage's pipeline and source set.</summary>
    private unsafe void DrawBloomStage(
        ImageViewEx target,
        VkExtent2D extent,
        VkPipeline pipeline,
        VkDescriptorSet sourceSet,
        bool loadExisting
    )
    {
        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = target.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = loadExisting ? VkAttachmentLoadOp.Load : VkAttachmentLoadOp.DontCare,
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
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 1, sourceSet, []);
        _commandBuffer.Draw(3, 1, 0, 0);

        _commandBuffer.EndRendering();
    }

    /// <summary>
    ///     Builds the bloom chain from the resolved HDR scene: threshold into level 0, downsample to the
    ///     smallest level, then upsample back additively so every level widens the same highlights. Level 0 is
    ///     what the composite pass adds before the tone curve.
    /// </summary>
    private unsafe void RecordBloomPass()
    {
        const VkPipelineStageFlags ColorStage = VkPipelineStageFlags.ColorAttachmentOutputBit;
        const VkPipelineStageFlags SampleStage = VkPipelineStageFlags.FragmentShaderBit;

        // Prefilter: the HDR resolve is already shader-readable when the scene pass hands it over.
        TransitionColorImage(
            _bloomImages[0].VkImage,
            VkImageLayout.Undefined,
            VkImageLayout.ColorAttachmentOptimal,
            VkAccessFlags.None,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkPipelineStageFlags.TopOfPipeBit,
            ColorStage
        );
        DrawBloomStage(_bloomViews[0], BloomExtent(0), _bloomPrefilterPipeline, _bloomPrefilterSet, false);
        TransitionColorImage(
            _bloomImages[0].VkImage,
            VkImageLayout.ColorAttachmentOptimal,
            VkImageLayout.ShaderReadOnlyOptimal,
            VkAccessFlags.ColorAttachmentWriteBit,
            VkAccessFlags.ShaderReadBit,
            ColorStage,
            SampleStage
        );

        // Downsample: each level reads the previous one.
        for (var level = 1; level < BloomLevels; level++)
        {
            TransitionColorImage(
                _bloomImages[level].VkImage,
                VkImageLayout.Undefined,
                VkImageLayout.ColorAttachmentOptimal,
                VkAccessFlags.None,
                VkAccessFlags.ColorAttachmentWriteBit,
                VkPipelineStageFlags.TopOfPipeBit,
                ColorStage
            );
            DrawBloomStage(
                _bloomViews[level],
                BloomExtent(level),
                _bloomDownPipeline,
                _bloomDownSets[level - 1],
                false
            );
            TransitionColorImage(
                _bloomImages[level].VkImage,
                VkImageLayout.ColorAttachmentOptimal,
                VkImageLayout.ShaderReadOnlyOptimal,
                VkAccessFlags.ColorAttachmentWriteBit,
                VkAccessFlags.ShaderReadBit,
                ColorStage,
                SampleStage
            );
        }

        // Upsample: add each level into the one above it; the destination keeps its downsample content.
        for (var level = BloomLevels - 1; level >= 1; level--)
        {
            TransitionColorImage(
                _bloomImages[level - 1].VkImage,
                VkImageLayout.ShaderReadOnlyOptimal,
                VkImageLayout.ColorAttachmentOptimal,
                VkAccessFlags.ShaderReadBit,
                VkAccessFlags.ColorAttachmentWriteBit,
                SampleStage,
                ColorStage
            );
            DrawBloomStage(
                _bloomViews[level - 1],
                BloomExtent(level - 1),
                _bloomUpPipeline,
                _bloomUpSets[level - 1],
                true
            );
            TransitionColorImage(
                _bloomImages[level - 1].VkImage,
                VkImageLayout.ColorAttachmentOptimal,
                VkImageLayout.ShaderReadOnlyOptimal,
                VkAccessFlags.ColorAttachmentWriteBit,
                VkAccessFlags.ShaderReadBit,
                ColorStage,
                SampleStage
            );
        }
    }

    private VkExtent2D BloomExtent(int level) =>
        new(
            Math.Max(1, _renderExtent.Width >> (level + 1)),
            Math.Max(1, _renderExtent.Height >> (level + 1))
        );
}



