using Brutal;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace ProjectTurtle.Render;

/// <summary>Pass recording, resource upload and teardown. Split from the main file to keep each under the tooling size limit.</summary>
public sealed partial class VulkanRenderer
{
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

        _commandBuffer.SetViewport(
            0,
            [new VkViewport { Width = ShadowMapSize, Height = ShadowMapSize, MaxDepth = 1 }]
        );
        _commandBuffer.SetScissor(0, [new VkRect2D(new VkExtent2D(ShadowMapSize, ShadowMapSize))]);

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
                NormalTexture = sceneObject.Material.NormalTexture,
                NormalScale = sceneObject.Material.NormalScale,
                ShadowMatrixIndex = -1,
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
                _commandBuffer.DrawIndexed(_meshes[sceneObject.MeshIndex].IndexCount, 1, 0, 0, 0);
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

    private unsafe void RecordPbrPass(Scene scene, VkImage swapchainImage, int imageIndex)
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
                    Image = swapchainImage,
                    SubresourceRange = _colorRange,
                },
            ]
        );

        if (multisampled)
        {
            var msaaImage = _msaaColorImage.VkImage;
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
                        Image = msaaImage,
                        SubresourceRange = _colorRange,
                    },
                ]
            );
        }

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
            ImageView = multisampled ? _msaaColorView.VkImageView : _imageViews[imageIndex],
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0.04f, 0.06f, 0.10f, 1.0f) },
            ResolveMode = VkResolveModeFlags.AverageBit,
            ResolveImageView = _imageViews[imageIndex],
            ResolveImageLayout = VkImageLayout.ColorAttachmentOptimal,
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

        _commandBuffer.SetViewport(0, [new VkViewport { Width = _extent.Width, Height = _extent.Height, MaxDepth = 1 }]);
        _commandBuffer.SetScissor(0, [new VkRect2D(_extent)]);

        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);

        // Background first: no depth test and no depth write, so geometry always wins.
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _skyPipeline);
        _commandBuffer.Draw(3, 1, 0, 0);

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _pbrPipeline);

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
                NormalTexture = sceneObject.Material.NormalTexture,
                NormalScale = sceneObject.Material.NormalScale,
                ShadowMatrixIndex = -1,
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

        _device.DestroySampler(_pointShadowSampler, null);
        foreach (var faceView in _pointShadowFaceViews)
            faceView.Dispose();
        _pointShadowArrayView.Dispose();
        _pointShadowImage.Dispose();

        if (_sampleCount != VkSampleCountFlags._1Bit)
        {
            _msaaColorView.Dispose();
            _msaaColorImage.Dispose();
        }

        _depthView.Dispose();
        _depthImage.Dispose();
        _descriptorPool.Dispose();
        _device.DestroyPipeline(_shadowPipeline, null);
        _device.DestroyPipeline(_pointShadowPipeline, null);
        _device.DestroyPipeline(_skyPipeline, null);
        _device.DestroyPipeline(_pbrPipeline, null);
        _device.DestroyPipelineLayout(_pipelineLayout, null);
        _shadowStages.Dispose();
        _pointShadowStages.Dispose();
        _skyStages.Dispose();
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
        public float4 CameraForward;
        public float4 CameraRight;
        public float4 CameraUp;

        // Eight lights, twelve floats each: positionAndType, directionAndRange, colorAndIntensity.
        public fixed float Lights[Scene.MaxLights * 12];

        // Six cube-face view-projections for the point-light shadow pass.
        public fixed float PointShadowMatrices[96];

        // x: shadow-casting point light index (-1 when none), y: its range, z: debug selector.
        public float4 PointShadowParams;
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
        public int NormalTexture;
        public float NormalScale;
        public int ShadowMatrixIndex;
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