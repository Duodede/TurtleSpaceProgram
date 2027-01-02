using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace TSP.Render;

/// <summary>
///     Volumetric cloud pass (see docs/clouds/0001-volumetric-cloud-plan.md). Owns the cloud volume storage
///     buffer, the two 3D noise volumes, the half-resolution march target and the cloud pipelines; the recording
///     entry point is <see cref="RecordCloudPass" />, called right after the ocean pass.
/// </summary>
public sealed partial class VulkanRenderer
{
    private VkPipeline _cloudPipeline;
    private VkPipeline _cloudCompositePipeline;
    private ShaderStages _cloudStages;
    private ShaderStages _cloudCompositeStages;

    private VkBuffer _cloudVolumeBuffer;
    private VmaAllocation _cloudVolumeAllocation;
    private unsafe void* _cloudVolumeMapped;
    private GpuVolumeTexture _cloudShapeTexture;
    private GpuVolumeTexture _cloudDetailTexture;

    // Half-resolution premultiplied cloud target, recreated with the swapchain (the composite pass upsamples it).
    private ImageEx _cloudImage;
    private ImageViewEx _cloudView;
    // Half-resolution cloud hit distance in the R channel of an HDR-format target (distance / 16, 65000 = no
    // cloud; blended with MIN across decks), written alongside the march target; lets the full-resolution
    // composite cut the cloud against the opaque silhouette (binding 25).
    private ImageEx _cloudDepthImage;
    private ImageViewEx _cloudDepthView;
    private VkExtent2D _cloudExtent;

    /// <summary>Per-draw cloud push block; matches the <c>CloudPush</c> block in the cloud shader (16 bytes).</summary>
    private struct CloudConstants
    {
        public float4 Params; // x: volume index, yzw: reserved
    }

    /// <summary>
    ///     One cloud volume in the std430 storage buffer; matches <c>CloudVolumeGpu</c> in ShaderSources.Clouds.cs
    ///     byte for byte (12 vec4 = 192 bytes; locked by the smoke test).
    /// </summary>
    private struct CloudVolumeGpu
    {
        public float4 CenterRadius;     // xyz: camera -> centre unit, w: reference radius R
        public float4 UpAltitude;       // xyz: centre -> camera unit, w: camera altitude a0
        public float4 RotationOccluder; // x: body rotation, y: occluder radius, z: bottom alt, w: top alt
        public float4 Weather;          // x: weather texture slot, y: coverage, z: erosion, w: anvil bias
        public float4 Offsets;          // xyz: shape offset (tiles), w: weather offset u
        public float4 Offsets2;         // xyz: detail offset (tiles), w: weather offset v
        public float4 Albedo;           // rgb: albedo, w: density (1/m)
        public float4 Ambient;          // rgb: ambient tint, w: multi-scatter weight
        public float4 Tiling;           // x: shape tiling, y: detail tiling, z: forward g, w: back g
        public float4 March;            // x: max march distance, y: far altitude, z: mode, w: fade
        public float4 Evolution;        // x: shape radial scroll phase, y: detail radial scroll phase
        public float4 Reserved;
    }

    /// <summary>3D noise texture: image + 3D view + repeat/linear sampler.</summary>
    private readonly struct GpuVolumeTexture(ImageEx image, ImageViewEx view, VkSampler sampler)
    {
        public readonly ImageEx Image = image;
        public readonly ImageViewEx View = view;
        public readonly VkSampler Sampler = sampler;
    }

    /// <summary>
    ///     Fixed cloud resources created once at startup: the host-visible volume storage buffer and the two
    ///     deterministic 3D noise volumes (shape 64³, detail 32³, mip chains authored on the CPU).
    /// </summary>
    private unsafe void CreateCloudResources()
    {
        _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of<CloudVolumeGpu>() * Scene.MaxCloudVolumes,
                Usage = VkBufferUsageFlags.StorageBufferBit,
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out _cloudVolumeBuffer,
            out _cloudVolumeAllocation,
            out var volumeAllocationInfo
        );
        _cloudVolumeMapped = volumeAllocationInfo.PMappedData;

        _cloudShapeTexture = UploadVolume(
            CloudNoiseVolume.GenerateShapeMips(),
            CloudNoiseVolume.ShapeSize,
            "cloud-shape-noise"
        );
        _cloudDetailTexture = UploadVolume(
            CloudNoiseVolume.GenerateDetailMips(),
            CloudNoiseVolume.DetailSize,
            "cloud-detail-noise"
        );
    }

    private void DisposeCloudResources()
    {
        _allocator.DestroyBuffer(_cloudVolumeBuffer, _cloudVolumeAllocation);
        _device.DestroySampler(_cloudShapeTexture.Sampler, null);
        _device.DestroySampler(_cloudDetailTexture.Sampler, null);
        _cloudShapeTexture.View.Dispose();
        _cloudDetailTexture.View.Dispose();
        _cloudShapeTexture.Image.Dispose();
        _cloudDetailTexture.Image.Dispose();
    }

    /// <summary>Writes this frame's <see cref="Scene.CloudVolumes" /> into the GPU storage buffer (unused slots zeroed).</summary>
    private unsafe void FillCloudVolumes(Scene scene)
    {
        int count = Math.Clamp(scene.CloudVolumeCount, 0, Math.Min(Scene.MaxCloudVolumes, scene.CloudVolumes.Length));
        var slots = (CloudVolumeGpu*)_cloudVolumeMapped;
        for (int i = 0; i < Scene.MaxCloudVolumes; i++)
        {
            if (i < count)
            {
                CloudVolume c = scene.CloudVolumes[i];
                slots[i] = new CloudVolumeGpu
                {
                    CenterRadius = new float4(c.CenterDir, c.Radius),
                    UpAltitude = new float4(c.PlanetUp, c.Altitude),
                    RotationOccluder = new float4(c.BodyRotation, c.OccluderRadius, c.BottomAltitude, c.TopAltitude),
                    Weather = new float4(c.WeatherTexture, c.Coverage, c.Erosion, c.AnvilBias),
                    Offsets = new float4(c.ShapeOffset, c.WeatherOffset.X),
                    Offsets2 = new float4(c.DetailOffset, c.WeatherOffset.Y),
                    Albedo = new float4(c.Albedo, c.Density),
                    Ambient = new float4(c.AmbientTint, c.MultiScatter),
                    Tiling = new float4(c.ShapeTiling, c.DetailTiling, c.ForwardScatter, c.BackScatter),
                    March = new float4(c.MaxMarchDistance, c.FarAltitude, c.Mode, c.Fade),
                    Evolution = new float4(c.ShapeEvolution, c.DetailEvolution, 0f, 0f),
                    Reserved = default,
                };
            }
            else
            {
                slots[i] = default;
            }
        }

        _allocator.FlushAllocation(
            _cloudVolumeAllocation,
            ByteSize.Zero,
            ByteSize.Of<CloudVolumeGpu>() * Scene.MaxCloudVolumes
        );
    }

    /// <summary>
    ///     Draws every live <see cref="Scene.CloudVolumes" /> entry: first the march pass renders premultiplied
    ///     coverage into the half-resolution cloud target (Loaded and blended across volumes), then the composite
    ///     pass upsamples it over the working HDR target with the same premultiplied blend the sea pass uses.
    ///     Runs right after <c>RecordOceanPass</c> and before <c>RecordParticlePass</c>.
    /// </summary>
    private unsafe void RecordCloudPass(Scene scene)
    {
        int count = Math.Min(scene.CloudVolumeCount, Math.Min(scene.CloudVolumes.Length, Scene.MaxCloudVolumes));
        if (count <= 0)
            return;

        // Camera-view cull: skip whole decks whose outer shell sphere lies outside the view frustum (e.g.
        // looking away from the planet into space). The per-pixel shader still does the exact ray/shell test
        // and the opaque-depth occlusion test; this only removes the full-screen pass cost for off-screen decks.
        Span<int> visibleIndices = stackalloc int[Math.Min(count, Scene.MaxCloudVolumes)];
        int visibleCount = 0;
        float aspect = _extent.Height > 0 ? _extent.Width / (float)_extent.Height : 1.0f;
        for (int i = 0; i < count; i++)
        {
            CloudVolume volume = scene.CloudVolumes[i];
            if (volume.WeatherTexture >= 0 && volume.Coverage > 0.0f && volume.Mode >= 0
                && CloudVolumeInView(scene.Camera, aspect, volume))
                visibleIndices[visibleCount++] = i;
        }

        if (visibleCount == 0)
            return;

        // 1) March into the half-resolution cloud target (single sample, cleared once per frame).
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
                    Image = _cloudImage.VkImage,
                    SubresourceRange = _cloudImage.GetFullRange(VkImageAspectFlags.ColorBit),
                },
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.None,
                    DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    OldLayout = VkImageLayout.Undefined,
                    NewLayout = VkImageLayout.ColorAttachmentOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _cloudDepthImage.VkImage,
                    SubresourceRange = _cloudDepthImage.GetFullRange(VkImageAspectFlags.ColorBit),
                },
            ]
        );

        var cloudAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _cloudView.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 0) },
        };
        var cloudDepthAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _cloudDepthView.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            // 65000 = no cloud (half-float safe); real distances are stored scaled by 1/16 and blended with MIN.
            ClearValue = new VkClearColorValue { Float32 = new float4(65000f, 0, 0, 0) },
        };
        VkRenderingAttachmentInfo* cloudAttachments = stackalloc VkRenderingAttachmentInfo[2];
        cloudAttachments[0] = cloudAttachment;
        cloudAttachments[1] = cloudDepthAttachment;

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(_cloudExtent),
                LayerCount = 1,
                ColorAttachmentCount = 2,
                ColorAttachments = cloudAttachments,
            }
        );
        _commandBuffer.SetViewport(0, [new VkViewport { Width = _cloudExtent.Width, Height = _cloudExtent.Height, MaxDepth = 1 }]);
        _commandBuffer.SetScissor(0, [new VkRect2D(_cloudExtent)]);
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _cloudPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);

        for (int v = 0; v < visibleCount; v++)
        {
            int i = visibleIndices[v];
            var push = new CloudConstants { Params = new float4(i, 0, 0, 0) };
            _commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                new ByteSize(0),
                push
            );
            _commandBuffer.Draw(3, 1, 0, 0);
        }

        _commandBuffer.EndRendering();

        // 2) Composite the upsampled cloud buffer over the working HDR target (premultiplied blend, LoadOp.Load).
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
                    Image = _cloudImage.VkImage,
                    SubresourceRange = _cloudImage.GetFullRange(VkImageAspectFlags.ColorBit),
                },
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.ColorAttachmentOptimal,
                    NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _cloudDepthImage.VkImage,
                    SubresourceRange = _cloudDepthImage.GetFullRange(VkImageAspectFlags.ColorBit),
                },
            ]
        );

        // The ocean pass wrote this colour target as an attachment; make it visible to the Load/blend composite.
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
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _cloudCompositePipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);
        _commandBuffer.Draw(3, 1, 0, 0);
        _commandBuffer.EndRendering();
    }

    /// <summary>
    ///     Camera-view frustum cull for one cloud deck. Clouds live inside the outer shell sphere (centre at
    ///     camera→planet centre × (R + camera altitude), radius R + top altitude, with a small safety margin).
    ///     When the camera is inside that sphere (in the atmosphere / inside the deck) the deck can surround the
    ///     view, so it is never culled here. Outside it, a deck whose bounding sphere misses the view frustum
    ///     (behind the eye, past the far plane or outside the side planes) contributes no visible pixel.
    /// </summary>
    private static bool CloudVolumeInView(in Camera camera, float aspect, in CloudVolume volume)
    {
        float outerRadius = (volume.Radius + volume.TopAltitude) * 1.01f;
        float centreDistance = volume.Radius + volume.Altitude;
        if (centreDistance <= outerRadius)
            return true;

        float3 forwardVec = camera.Target - camera.Position;
        if (float3.Dot(forwardVec, forwardVec) < 1.0e-12f)
            return true;
        float3 forward = float3.Normalize(forwardVec);
        float3 rightVec = float3.Cross(forward, camera.Up);
        if (float3.Dot(rightVec, rightVec) < 1.0e-12f)
            return true;
        float3 right = float3.Normalize(rightVec);
        float3 up = float3.Cross(right, forward);

        float3 toCentre = (volume.CenterDir * centreDistance) - camera.Position;
        float x = float3.Dot(toCentre, right);
        float y = float3.Dot(toCentre, up);
        float z = float3.Dot(toCentre, forward);

        if (z + outerRadius < camera.Near)
            return false;
        if (z - outerRadius > camera.Far)
            return false;

        float tanY = MathF.Tan(camera.FieldOfView * 0.5f);
        float tanX = tanY * aspect;
        float radiusX = outerRadius * MathF.Sqrt(1.0f + (tanX * tanX));
        if ((x - (z * tanX)) > radiusX || ((-x) - (z * tanX)) > radiusX)
            return false;
        float radiusY = outerRadius * MathF.Sqrt(1.0f + (tanY * tanY));
        if ((y - (z * tanY)) > radiusY || ((-y) - (z * tanY)) > radiusY)
            return false;
        return true;
    }
}
