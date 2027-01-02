using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace TSP.Render;

/// <summary>
///     Aurora pass (see docs/aurora/0001-aurora-system-plan.md). Owns the aurora volume storage buffer, the
///     reduced-resolution emission target and the two pipelines (march into the target, additive composite over
///     the working HDR target). The recording entry point is <see cref="RecordAuroraPass" />, called for layer 0
///     right after the atmosphere pass (before ocean/cloud: the camera is under the cloud deck) and for layer 1
///     right after the cloud pass (the camera is above the clouds, so the aurora sits in front of them).
/// </summary>
public sealed partial class VulkanRenderer
{
    private VkPipeline _auroraPipeline;
    private VkPipeline _auroraCompositePipeline;
    private ShaderStages _auroraStages;
    private ShaderStages _auroraCompositeStages;

    private VkBuffer _auroraBuffer;
    private VmaAllocation _auroraBufferAllocation;
    private unsafe void* _auroraMapped;

    // Reduced-resolution RGBA16F emission target, recreated with the swapchain; the composite pass adds it
    // onto the working HDR target.
    private ImageEx _auroraImage;
    private ImageViewEx _auroraView;
    private VkExtent2D _auroraExtent;

    /// <summary>Resolution scale of the aurora march target relative to the swapchain.</summary>
    private float AuroraScale => _quality == RenderQuality.Low ? 0.4f : 0.5f;

    /// <summary>Per-draw aurora push block; matches the <c>AuroraPush</c> block in the aurora shader (16 bytes).</summary>
    private struct AuroraConstants
    {
        public float4 Params; // x: volume index, y: 1 / target scale (pixel angle), zw: reserved
    }

    /// <summary>
    ///     One aurora shell in the std430 storage buffer; matches <c>AuroraVolumeGpu</c> in ShaderSources.Aurora.cs
    ///     byte for byte (12 vec4 = 192 bytes; locked by the smoke test).
    /// </summary>
    private struct AuroraVolumeGpu
    {
        public float4 CenterRadius;       // xyz: camera -> centre unit, w: reference radius R
        public float4 UpAltitude;         // xyz: centre -> camera unit, w: camera altitude a0
        public float4 MagNorthBottom;     // xyz: body-fixed magnetic north, w: shell bottom altitude
        public float4 MagEastTop;         // xyz: body-fixed magnetic east, w: shell top altitude
        public float4 MagFwdPhase;        // xyz: body-fixed magnetic forward, w: slow animation phase
        public float4 OvalSeed;           // x: oval latitude, y: oval half width, z: fold strength, w: seed
        public float4 ColorLowActivity;   // rgb: low colour, w: activity
        public float4 ColorMidBrightness; // rgb: mid colour, w: brightness
        public float4 ColorHighDaylight;  // rgb: high colour, w: daylight fade
        public float4 Arcs;               // x: arc2 fade, y: arc3 fade, z: width variance, w: top spread
        public float4 Rays;               // x: ray scale, y: ray threshold, z: ray gain, w: ray taper
        public float4 Flow;               // x: fast phase, y: height variance, z: bottom softness, w: body rotation
    }

    /// <summary>Fixed aurora resources created once at startup: the host-visible volume storage buffer.</summary>
    private unsafe void CreateAuroraResources()
    {
        _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of<AuroraVolumeGpu>() * Scene.MaxAuroraVolumes,
                Usage = VkBufferUsageFlags.StorageBufferBit,
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out _auroraBuffer,
            out _auroraBufferAllocation,
            out var allocationInfo
        );
        _auroraMapped = allocationInfo.PMappedData;
    }

    private void DisposeAuroraResources()
    {
        _allocator.DestroyBuffer(_auroraBuffer, _auroraBufferAllocation);
    }

    /// <summary>Writes this frame's <see cref="Scene.AuroraVolumes" /> into the GPU storage buffer (unused slots zeroed).</summary>
    private unsafe void FillAuroraVolumes(Scene scene)
    {
        int count = Math.Clamp(scene.AuroraVolumeCount, 0, Math.Min(Scene.MaxAuroraVolumes, scene.AuroraVolumes.Length));
        var slots = (AuroraVolumeGpu*)_auroraMapped;
        for (int i = 0; i < Scene.MaxAuroraVolumes; i++)
        {
            if (i < count)
            {
                AuroraVolume a = scene.AuroraVolumes[i];
                slots[i] = new AuroraVolumeGpu
                {
                    CenterRadius = new float4(a.CenterDir, a.Radius),
                    UpAltitude = new float4(a.PlanetUp, a.Altitude),
                    MagNorthBottom = new float4(a.MagNorth, a.BottomAltitude),
                    MagEastTop = new float4(a.MagEast, a.TopAltitude),
                    MagFwdPhase = new float4(a.MagForward, a.AnimPhase),
                    OvalSeed = new float4(a.OvalLatitude, a.OvalHalfWidth, a.FoldStrength, a.Seed),
                    ColorLowActivity = new float4(a.ColorLow, a.Activity),
                    ColorMidBrightness = new float4(a.ColorMid, a.Brightness),
                    ColorHighDaylight = new float4(a.ColorHigh, a.DaylightFade),
                    Arcs = new float4(a.Arc2Fade, a.Arc3Fade, a.WidthVariance, a.TopSpread),
                    Rays = new float4(a.RayScale, a.RayThreshold, a.RayGain, a.RayTaper),
                    Flow = new float4(a.FastPhase, a.HeightVariance, a.BottomSoftness, a.BodyRotation),
                };
            }
            else
            {
                slots[i] = default;
            }
        }

        _allocator.FlushAllocation(
            _auroraBufferAllocation,
            ByteSize.Zero,
            ByteSize.Of<AuroraVolumeGpu>() * Scene.MaxAuroraVolumes
        );
    }

    /// <summary>
    ///     Draws every visible <see cref="Scene.AuroraVolumes" /> entry whose <see cref="AuroraVolume.Layer" /> matches
    ///     <paramref name="layer" />: first the reduced-resolution march into <c>_auroraImage</c> (cleared, overwritten),
    ///     then an additive full-screen composite (ONE / ONE) over the working HDR target (Loaded). Layer 0 is recorded
    ///     right after the atmosphere pass and before the ocean/cloud passes; layer 1 right after the cloud pass.
    ///     Returns without touching anything when no matching volume is visible (zero cost, no stale buffer).
    /// </summary>
    private unsafe void RecordAuroraPass(Scene scene, int layer)
    {
        int count = Math.Min(scene.AuroraVolumeCount, Math.Min(scene.AuroraVolumes.Length, Scene.MaxAuroraVolumes));
        if (count <= 0)
            return;

        Span<int> visibleIndices = stackalloc int[Scene.MaxAuroraVolumes];
        int visibleCount = 0;
        float aspect = _extent.Height > 0 ? _extent.Width / (float)_extent.Height : 1.0f;
        for (int i = 0; i < count; i++)
        {
            AuroraVolume volume = scene.AuroraVolumes[i];
            if (volume.Layer == layer && volume.Brightness > 0.0f && volume.TopAltitude > volume.BottomAltitude
                && AuroraVolumeInView(scene.Camera, aspect, volume))
                visibleIndices[visibleCount++] = i;
        }

        if (visibleCount == 0)
            return;

        // 1) March into the reduced-resolution aurora target (single sample, cleared; empty pixels stay zero).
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
                    Image = _auroraImage.VkImage,
                    SubresourceRange = _auroraImage.GetFullRange(VkImageAspectFlags.ColorBit),
                },
            ]
        );

        var auroraAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _auroraView.VkImageView,
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 0) },
        };

        _commandBuffer.BeginRendering(
            new VkRenderingInfo
            {
                RenderArea = new VkRect2D(_auroraExtent),
                LayerCount = 1,
                ColorAttachmentCount = 1,
                ColorAttachments = &auroraAttachment,
            }
        );
        _commandBuffer.SetViewport(0, [new VkViewport { Width = _auroraExtent.Width, Height = _auroraExtent.Height, MaxDepth = 1 }]);
        _commandBuffer.SetScissor(0, [new VkRect2D(_auroraExtent)]);
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _auroraPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);

        float invScale = 1.0f / AuroraScale;
        for (int v = 0; v < visibleCount; v++)
        {
            int i = visibleIndices[v];
            var push = new AuroraConstants { Params = new float4(i, invScale, 0f, 0f) };
            _commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                new ByteSize(0),
                push
            );
            _commandBuffer.Draw(3, 1, 0, 0);
        }

        _commandBuffer.EndRendering();

        // 2) Add the emission buffer onto the working HDR target (ONE / ONE additive, LoadOp.Load).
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
                    Image = _auroraImage.VkImage,
                    SubresourceRange = _auroraImage.GetFullRange(VkImageAspectFlags.ColorBit),
                },
            ]
        );

        // The previous pass wrote the working HDR target as an attachment; make it visible to the Load/blend composite.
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
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _auroraCompositePipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, _descriptorSet, []);
        _commandBuffer.Draw(3, 1, 0, 0);
        _commandBuffer.EndRendering();
    }

    /// <summary>
    ///     Camera-view frustum cull for one aurora shell (bounding sphere centred on the planet centre with radius
    ///     R + top, inflated 1%). A camera inside the sphere is never culled; outside it a shell that misses every
    ///     frustum plane contributes no pixel and is skipped on the CPU.
    /// </summary>
    private static bool AuroraVolumeInView(in Camera camera, float aspect, in AuroraVolume volume)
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
