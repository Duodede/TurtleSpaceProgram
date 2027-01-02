using Brutal;
using Brutal.Numerics;
using Brutal.StbApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace TSP.Render;

/// <summary>
///     Everything that owns GPU memory or is sized to the swapchain: swapchain images and their views, the
///     depth/MSAA/HDR targets, mesh and texture uploads, teardown, and the structs shared with the shaders.
///     Split from the frame code and the pass recording so each file stays small enough to edit reliably.
/// </summary>
public sealed partial class VulkanRenderer
{
    /// <summary>
    ///     Creates everything sized to the swapchain: the swapchain itself, per-image views, the depth, MSAA and
    ///     HDR targets, the composite source image, and the per-image render-finished semaphores. Called once by
    ///     the constructor and again on every resize, which is why these fields are not readonly.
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

        // Internal HDR render extent: swapchain extent * supersample scale (capped at 8192 to stay inside every
        // target device's image limit). Every scene / HDR / effect target renders here; the composite resolves
        // down to _extent and SMAA / UI still run at presentation resolution.
        var renderWidth = Math.Max(extent.Width, (int)MathF.Round(extent.Width * _supersampleScale));
        var renderHeight = Math.Max(extent.Height, (int)MathF.Round(extent.Height * _supersampleScale));
        _renderExtent = new VkExtent2D(Math.Min(renderWidth, 8192), Math.Min(renderHeight, 8192));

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
                ImageExtent = new VkExtent3D(_renderExtent.Width, _renderExtent.Height, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = _sampleCount,
                ImageTiling = VkImageTiling.Optimal,
                // Sampled as well: the soft-particle and screen-space reflection passes read it back.
                ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _depthView = _depthImage.CreateImageView(
            VkImageViewType._2D,
            _depthImage.GetFullRange(VkImageAspectFlags.DepthBit),
            null
        );

        // The working HDR target (always present, sample count follows the quality preset): the opaque scene
        // is rendered here, then overwritten by the atmosphere-composited image, then additive particles,
        // plume and plasma are drawn on top before resolving into _hdrResolveImage.
        _hdrColorImage = CreateHdrImage("hdr-working", _sampleCount);
        _hdrColorView = _hdrColorImage.CreateImageView(
            VkImageViewType._2D,
            _hdrColorImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        // Single sample, always present: holds the opaque scene for the atmosphere pass, then the final
        // post-atmosphere, post-additive HDR image that bloom, lines, transparent, SSR and composite sample.
        _hdrResolveImage = CreateHdrImage("hdr-resolve", VkSampleCountFlags._1Bit);
        _hdrResolveView = _hdrResolveImage.CreateImageView(
            VkImageViewType._2D,
            _hdrResolveImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        // SMAA targets: the composite's display-space output, the edge table (RG8) and the blending weights
        // (RGBA8). Rebuilt on every resize together with the swapchain.
        CreateSmaaTargets();

        // Bloom chain: progressively smaller single-sample HDR targets, level 0 at half the window size.
        for (var level = 0; level < BloomLevels; level++)
        {
            var levelWidth = Math.Max(1, _renderExtent.Width >> (level + 1));
            var levelHeight = Math.Max(1, _renderExtent.Height >> (level + 1));
            _bloomImages[level] = CreateBloomImage($"bloom-{level}", levelWidth, levelHeight);
            _bloomViews[level] = _bloomImages[level].CreateImageView(
                VkImageViewType._2D,
                _bloomImages[level].GetFullRange(VkImageAspectFlags.ColorBit),
                null
            );
        }

        // Planar reflection: half resolution, single sample, with its own depth so the mirrored scene occludes
        // correctly instead of relying on draw order.
        var reflectionWidth = Math.Max(1, _renderExtent.Width / 2);
        var reflectionHeight = Math.Max(1, _renderExtent.Height / 2);

        _reflectionImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "planar-reflection",
                ImageType = VkImageType._2D,
                ImageFormat = _hdrFormat,
                ImageExtent = new VkExtent3D(reflectionWidth, reflectionHeight, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _reflectionView = _reflectionImage.CreateImageView(
            VkImageViewType._2D,
            _reflectionImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        _reflectionDepthImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "planar-reflection-depth",
                ImageType = VkImageType._2D,
                ImageFormat = VkFormat.D32SFloat,
                ImageExtent = new VkExtent3D(reflectionWidth, reflectionHeight, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _reflectionDepthView = _reflectionDepthImage.CreateImageView(
            VkImageViewType._2D,
            _reflectionDepthImage.GetFullRange(VkImageAspectFlags.DepthBit),
            null
        );

        // Screen-space reflection target: full resolution, written by the SSR pass and read by the composite.
        _ssrImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "ssr",
                ImageType = VkImageType._2D,
                ImageFormat = _hdrFormat,
                ImageExtent = new VkExtent3D(_renderExtent.Width, _renderExtent.Height, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _ssrView = _ssrImage.CreateImageView(
            VkImageViewType._2D,
            _ssrImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        // Cloud march target: half resolution RGBA16F, single sample. The cloud pass renders premultiplied
        // coverage here and the cloud composite pass upsamples it over the working HDR target.
        int cloudWidth = Math.Max(1, _renderExtent.Width / 2);
        int cloudHeight = Math.Max(1, _renderExtent.Height / 2);
        _cloudExtent = new VkExtent2D(cloudWidth, cloudHeight);
        _cloudImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "cloud-march",
                ImageType = VkImageType._2D,
                ImageFormat = _hdrFormat,
                ImageExtent = new VkExtent3D(cloudWidth, cloudHeight, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _cloudView = _cloudImage.CreateImageView(
            VkImageViewType._2D,
            _cloudImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        // Cloud hit distance at the same half resolution: the device HDR format (RGBA16F, blendable) holding the
        // distance to the first dense cloud sample scaled by 1/16 in R (0.5 % relative margin is far coarser than
        // half-float precision; sentinel 65000 = no cloud). The full-res composite cuts the cloud with it.
        _cloudDepthImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "cloud-march-distance",
                ImageType = VkImageType._2D,
                ImageFormat = _hdrFormat,
                ImageExtent = new VkExtent3D(cloudWidth, cloudHeight, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _cloudDepthView = _cloudDepthImage.CreateImageView(
            VkImageViewType._2D,
            _cloudDepthImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        // Aurora march target: reduced resolution RGBA16F, single sample (0.5x High / 0.4x Low). The aurora pass
        // overwrites it with the accumulated emission and the aurora composite adds it over the working HDR target.
        int auroraWidth = Math.Max(8, (int)MathF.Round(_renderExtent.Width * AuroraScale));
        int auroraHeight = Math.Max(8, (int)MathF.Round(_renderExtent.Height * AuroraScale));
        _auroraExtent = new VkExtent2D(auroraWidth, auroraHeight);
        _auroraImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "aurora-march",
                ImageType = VkImageType._2D,
                ImageFormat = _hdrFormat,
                ImageExtent = new VkExtent3D(auroraWidth, auroraHeight, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _auroraView = _auroraImage.CreateImageView(
            VkImageViewType._2D,
            _auroraImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        // Transparent layer: same MSAA count as the scene so it can share the depth attachment.
        if (_sampleCount != VkSampleCountFlags._1Bit)
        {
            _transparentColorImage = CreateHdrImage("transparent-msaa", _sampleCount);
            _transparentColorView = _transparentColorImage.CreateImageView(
                VkImageViewType._2D,
                _transparentColorImage.GetFullRange(VkImageAspectFlags.ColorBit),
                null
            );
        }

        _transparentResolveImage = CreateHdrImage("transparent-resolve", VkSampleCountFlags._1Bit);
        _transparentResolveView = _transparentResolveImage.CreateImageView(
            VkImageViewType._2D,
            _transparentResolveImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        // One semaphore per swapchain image, so presenting image N never waits on image N-1.
        _renderFinished = new VkSemaphore[_images.Length];
        for (var i = 0; i < _renderFinished.Length; i++)
        {
            _renderFinished[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
        }

        _swapchainMinImageCount = capabilities.MinImageCount;

        // The overlay pass only depends on the colour format, so a resize keeps the same pass object and the host
        // keeps its ImGui backend; only the framebuffers point at the new image views. ImGui 1.92 textures are
        // baked into the backend, so recreating it on every resize would invalidate every texture id.
        if (!_uiPassCreated || _uiPassFormat != _format)
            CreateUiPass();
        else
            CreateUiFramebuffers();
    }

    private ImageEx CreateBloomImage(string name, int width, int height) =>
        _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = name,
                ImageType = VkImageType._2D,
                ImageFormat = _hdrFormat,
                ImageExtent = new VkExtent3D(width, height, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );

    /// <summary>
    ///     Creates the reflection probe: one six-layer HDR target (per-face views for the capture, one array
    ///     view for sampling) plus a single depth buffer reused by every face.
    /// </summary>
    private void CreateProbeResources()
    {
        _probeImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "reflection-probe",
                ImageType = VkImageType._2D,
                ImageFormat = _hdrFormat,
                ImageExtent = new VkExtent3D(ProbeSize, ProbeSize, 1),
                ImageMipLevels = ProbeLevels,
                ImageArrayLayers = 6,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );

        for (var face = 0; face < 6; face++)
        {
            _probeFaceViews[face] = _probeImage.CreateImageView(
                VkImageViewType._2D,
                new VkImageSubresourceRange
                {
                    AspectMask = VkImageAspectFlags.ColorBit,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = face,
                    LayerCount = 1,
                },
                null
            );
        }

        _probeArrayView = _probeImage.CreateImageView(
            VkImageViewType._2DArray,
            _probeImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        _probeDepthImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "reflection-probe-depth",
                ImageType = VkImageType._2D,
                ImageFormat = VkFormat.D32SFloat,
                ImageExtent = new VkExtent3D(ProbeSize, ProbeSize, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _probeDepthView = _probeDepthImage.CreateImageView(
            VkImageViewType._2D,
            _probeDepthImage.GetFullRange(VkImageAspectFlags.DepthBit),
            null
        );

        // Linear filtering with mip interpolation, so the probe can be sampled by roughness.
        _probeSampler = CreateSampler(TextureSampler.Clamped);
    }

    /// <summary>
    ///     Creates the Firefly-style airstream occlusion map: an R32F image holding the normalised flow depth of
    ///     the nearest hull surface seen straight down the relative wind, with its own depth attachment. Fixed
    ///     size (does not follow the swapchain), sampled through descriptor binding 17.
    /// </summary>
    private void CreateAirstreamResources()
    {
        const int size = ShaderSources.AirstreamMapSize;
        const int layers = Scene.MaxPlasmas;
        _airstreamImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "airstream-depth",
                ImageType = VkImageType._2D,
                ImageFormat = VkFormat.R32SFloat,
                ImageExtent = new VkExtent3D(size, size, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = layers,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _airstreamView = _airstreamImage.CreateImageView(
            VkImageViewType._2DArray,
            _airstreamImage.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );
        _airstreamLayerViews = new ImageViewEx[layers];
        for (var layer = 0; layer < layers; layer++)
        {
            _airstreamLayerViews[layer] = _airstreamImage.CreateImageView(
                VkImageViewType._2D,
                new VkImageSubresourceRange
                {
                    AspectMask = VkImageAspectFlags.ColorBit,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = layer,
                    LayerCount = 1,
                },
                null
            );
        }

        _airstreamDepthImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "airstream-depth-zbuffer",
                ImageType = VkImageType._2D,
                ImageFormat = VkFormat.D32SFloat,
                ImageExtent = new VkExtent3D(size, size, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = layers,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );
        _airstreamDepthLayerViews = new ImageViewEx[layers];
        for (var layer = 0; layer < layers; layer++)
        {
            _airstreamDepthLayerViews[layer] = _airstreamDepthImage.CreateImageView(
                VkImageViewType._2D,
                new VkImageSubresourceRange
                {
                    AspectMask = VkImageAspectFlags.DepthBit,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = layer,
                    LayerCount = 1,
                },
                null
            );
        }

        _airstreamSampler = CreateSampler(TextureSampler.Clamped);
    }

    /// <summary>Allocates one bloom source set and points it at <paramref name="view" />.</summary>
    private unsafe VkDescriptorSet AllocateBloomSourceSet(DescriptorSetLayoutEx layout, ImageViewEx view)
    {
        var set = _device.AllocateDescriptorSet(_bloomDescriptorPool, layout);
        WriteBloomSource(set, view);
        return set;
    }

    /// <summary>Rewrites the single sampled texture in a bloom source set.</summary>
    private unsafe void WriteBloomSource(VkDescriptorSet set, ImageViewEx view)
    {
        var imageInfo = new VkDescriptorImageInfo
        {
            Sampler = _hdrSampler,
            ImageView = view.VkImageView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        Span<VkWriteDescriptorSet> writes =
        [
            new()
            {
                DstSet = set,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = (VkDescriptorImageInfo*)&imageInfo,
            },
        ];

        _device.UpdateDescriptorSets(writes, []);
    }

    private ImageEx CreateHdrImage(string name, VkSampleCountFlags samples) =>
        _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = name,
                ImageType = VkImageType._2D,
                ImageFormat = _hdrFormat,
                ImageExtent = new VkExtent3D(_renderExtent.Width, _renderExtent.Height, 1),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = samples,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit
                    | VkImageUsageFlags.TransferSrcBit | VkImageUsageFlags.TransferDstBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );

    private void BindMesh(int meshIndex)
    {
        if (meshIndex < 0 || meshIndex >= _meshes.Count || _meshes[meshIndex] is not { } mesh)
            return;

        _commandBuffer.BindVertexBuffers(0, [mesh.VertexBuffer], [new ByteSize64(0)]);
        _commandBuffer.BindIndexBuffer(mesh.IndexBuffer, new ByteSize64(0), VkIndexType.UInt32);
    }

    private int MeshIndexCount(int meshIndex) =>
        meshIndex >= 0 && meshIndex < _meshes.Count && _meshes[meshIndex] is { } mesh ? mesh.IndexCount : 0;

    /// <summary>
    ///     Dynamic meshes (CPU-skinned characters) map their vertex buffer once and rewrite it in place every
    ///     frame. Keyed by the same stable handle space as <c>_meshes</c>; absent for static meshes.
    /// </summary>
    private readonly Dictionary<int, DynamicMeshUpload> _dynamicUploads = [];

    /// <summary>Uploads a CPU mesh and returns the stable handle a <see cref="SceneObject" /> refers to.</summary>
    public int AddMesh(MeshData mesh)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _meshes.Add(CreateMesh(mesh));

        return _meshes.Count - 1;
    }

    /// <summary>
    ///     Creates a mesh whose vertex buffer is kept persistently mapped so <see cref="UpdateDynamicMesh" /> can
    ///     overwrite the vertices in place each frame without destroying or reallocating anything. Used for
    ///     CPU-skinned character primitives; index buffer and material are fixed at creation.
    /// </summary>
    public int AddDynamicMesh(MeshData template)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(template);

        if (template.Vertices.Length == 0)
            throw new ArgumentException("Dynamic mesh needs at least one vertex", nameof(template));

        GpuMesh mesh = CreateMeshCore(template, out nint mappedVertexPointer);
        int handle = _meshes.Count;
        _meshes.Add(mesh);
        _dynamicUploads[handle] = new DynamicMeshUpload(
            mappedVertexPointer,
            mesh.VertexAllocation,
            ByteSize.Of(template.Vertices),
            (MeshVertex[])template.Vertices.Clone()
        );

        return handle;
    }

    /// <summary>
    ///     Stages this frame's deformed vertices for a dynamic mesh. Only copies into managed staging memory and
    ///     marks the slot dirty; the actual mapped-memory write + flush happens in <see cref="FlushDirtyDynamicMeshes" />
    ///     after the frame fence has been waited, so the GPU is never reading a buffer the CPU is rewriting.
    /// </summary>
    public void UpdateDynamicMesh(int handle, ReadOnlySpan<MeshVertex> vertices)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_dynamicUploads.TryGetValue(handle, out DynamicMeshUpload? upload))
            throw new ArgumentOutOfRangeException(nameof(handle), handle, "Unknown dynamic mesh handle");

        if (vertices.Length != upload.Staging.Length)
            throw new ArgumentException(
                $"Dynamic mesh {handle} expects {upload.Staging.Length} vertices, got {vertices.Length}",
                nameof(vertices)
            );

        vertices.CopyTo(upload.Staging);
        upload.Dirty = true;
    }

    /// <summary>Writes every dirty dynamic mesh's staging array into its persistently mapped vertex buffer.</summary>
    private unsafe void FlushDirtyDynamicMeshes()
    {
        foreach (DynamicMeshUpload upload in _dynamicUploads.Values)
        {
            if (!upload.Dirty)
                continue;

            upload.Staging.AsSpan().CopyTo(new Span<MeshVertex>((void*)upload.MappedPointer, upload.Staging.Length));
            _allocator.FlushAllocation(upload.Allocation, ByteSize.Zero, upload.VertexBytes);
            upload.Dirty = false;
        }
    }

    /// <summary>
    ///     Replaces the contents of an existing handle in place. Terrain patches are rebuilt when the LOD changes;
    ///     destroying and recreating the handle would force the frame loop to rebuild every draw reference.
    /// </summary>
    public void UpdateMesh(int handle, MeshData mesh)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (handle < 0 || handle >= _meshes.Count)
            throw new ArgumentOutOfRangeException(nameof(handle), handle, "Unknown mesh handle");

        if (_meshes[handle] is { } old)
            _pendingMeshFree.Add(old);

        _meshes[handle] = CreateMesh(mesh);
    }

    /// <summary>
    ///     Releases a mesh handle. The buffers are freed at the next frame boundary, after the frame fence, so the
    ///     caller may drop geometry it no longer draws without stalling on the GPU.
    /// </summary>
    public void RemoveMesh(int handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (handle < 0 || handle >= _meshes.Count)
            throw new ArgumentOutOfRangeException(nameof(handle), handle, "Unknown mesh handle");

        if (_meshes[handle] is not { } old)
            return;

        _pendingMeshFree.Add(old);
        _dynamicUploads.Remove(handle);
        _meshes[handle] = null;
    }

    /// <summary>Frees buffers the caller retired since the last frame. Called after the frame fence is waited.</summary>
    private void FlushPendingMeshFree()
    {
        foreach (var mesh in _pendingMeshFree)
        {
            _allocator.DestroyBuffer(mesh.VertexBuffer, mesh.VertexAllocation);
            _allocator.DestroyBuffer(mesh.IndexBuffer, mesh.IndexAllocation);
        }

        _pendingMeshFree.Clear();
    }

    private unsafe GpuMesh CreateMesh(MeshData data) => CreateMeshCore(data, out _);

    private unsafe GpuMesh CreateMeshCore(MeshData data, out nint mappedVertexPointer)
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

        mappedVertexPointer = (nint)(void*)vertexInfo.PMappedData;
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

    private sealed class DynamicMeshUpload(
        nint mappedPointer,
        VmaAllocation allocation,
        ByteSize vertexBytes,
        MeshVertex[] staging
    )
    {
        public readonly nint MappedPointer = mappedPointer;
        public readonly VmaAllocation Allocation = allocation;
        public readonly ByteSize VertexBytes = vertexBytes;
        public readonly MeshVertex[] Staging = staging;
        public bool Dirty;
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
    private unsafe GpuTexture UploadPixels(TextureSource source) =>
        UploadLevels(
            BuildLevels(source),
            source.IsFloat
                ? VkFormat.R16G16B16A16SFloat
                : source.Srgb
                    ? VkFormat.R8G8B8A8SRGB
                    : VkFormat.R8G8B8A8UNorm,
            source.Name,
            source.Sampler
        );

    private static MipLevel[] BuildLevels(TextureSource source)
    {
        if (source.IsFloat)
        {
            var pixels = source.RgbaFloat!;
            if (source.MipsFloat is not { Length: > 0 } floatMips)
                return BuildMipChain(pixels, source.Width, source.Height);

            var floatLevels = new MipLevel[floatMips.Length + 1];
            floatLevels[0] = new MipLevel(pixels, source.Width, source.Height);
            for (var i = 0; i < floatMips.Length; i++)
                floatLevels[i + 1] = new MipLevel(floatMips[i].Rgba, floatMips[i].Width, floatMips[i].Height);

            return floatLevels;
        }

        var bytes = source.Rgba!;
        if (source.Mips is not { Length: > 0 } mips)
            return BuildMipChain(bytes, source.Width, source.Height);

        var levels = new MipLevel[mips.Length + 1];
        levels[0] = new MipLevel(bytes, source.Width, source.Height);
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
            totalBytes += level.ByteLength;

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
            levels[i].CopyTo(staging[offset..]);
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

            offset += levels[i].ByteLength;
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

    /// <summary>
    ///     Creates a mipmapped 3D (RGBA8) image, uploads every cubic level through one staging buffer and leaves
    ///     it shader-readable with a repeat/linear sampler. Used by the cloud shape (64³) and detail (32³) noise.
    /// </summary>
    private unsafe GpuVolumeTexture UploadVolume(byte[][] levels, int size, string name)
    {
        var gpuImage = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = name,
                ImageType = VkImageType._3D,
                ImageFormat = VkFormat.R8G8B8A8UNorm,
                ImageExtent = new VkExtent3D(size, size, size),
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
            totalBytes += level.Length;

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
        var levelSize = size;
        for (var i = 0; i < levels.Length; i++)
        {
            levels[i].CopyTo(staging[offset..]);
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
                ImageExtent = new VkExtent3D(levelSize, levelSize, levelSize),
            };

            offset += levels[i].Length;
            levelSize = Math.Max(1, levelSize / 2);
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

        var view = gpuImage.CreateImageView(VkImageViewType._3D, fullRange, null);
        return new GpuVolumeTexture(gpuImage, view, CreateSampler(TextureSampler.Default));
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

    /// <summary>Box-filters an 8-bit mip chain. Filtering happens on encoded values, which is the usual approximation.</summary>
    private static MipLevel[] BuildMipChain(ReadOnlySpan<byte> pixels, int width, int height)
    {
        var levels = new List<MipLevel> { new(pixels.ToArray(), width, height) };
        var source = levels[0].Bytes!;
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

    /// <summary>Box-filters a floating point mip chain; averaging linear radiance is exactly what HDR wants.</summary>
    private static MipLevel[] BuildMipChain(ReadOnlySpan<float> pixels, int width, int height)
    {
        var levels = new List<MipLevel> { new(pixels.ToArray(), width, height) };
        var source = levels[0].Floats!;
        var sourceWidth = width;
        var sourceHeight = height;

        while (sourceWidth > 1 || sourceHeight > 1)
        {
            var nextWidth = Math.Max(1, sourceWidth / 2);
            var nextHeight = Math.Max(1, sourceHeight / 2);
            var next = new float[nextWidth * nextHeight * 4];

            for (var y = 0; y < nextHeight; y++)
            for (var x = 0; x < nextWidth; x++)
            {
                var x0 = Math.Min(sourceWidth - 1, x * 2);
                var x1 = Math.Min(sourceWidth - 1, (x * 2) + 1);
                var y0 = Math.Min(sourceHeight - 1, y * 2);
                var y1 = Math.Min(sourceHeight - 1, (y * 2) + 1);

                for (var c = 0; c < 4; c++)
                {
                    next[(((y * nextWidth) + x) * 4) + c] = 0.25f
                        * (source[(((y0 * sourceWidth) + x0) * 4) + c]
                           + source[(((y0 * sourceWidth) + x1) * 4) + c]
                           + source[(((y1 * sourceWidth) + x0) * 4) + c]
                           + source[(((y1 * sourceWidth) + x1) * 4) + c]);
                }
            }

            levels.Add(new MipLevel(next, nextWidth, nextHeight));
            source = next;
            sourceWidth = nextWidth;
            sourceHeight = nextHeight;
        }

        return levels.ToArray();
    }

    /// <summary>
    ///     Reads the last presented swapchain image back to the CPU and writes it as a PNG. Meant for verification
    ///     and bug reports: it is exact pixels, unlike a desktop screenshot, and it does not depend on window
    ///     state. Idles the device, so call it between frames.
    /// </summary>
    public unsafe void SaveLastFrame(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_lastImageIndex < 0)
            throw new InvalidOperationException("No frame has been presented yet, so there is nothing to save");

        _device.WaitIdle();

        var width = _extent.Width;
        var height = _extent.Height;
        var byteSize = ByteSize.Of(width * height * 4);

        _allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = byteSize, Usage = VkBufferUsageFlags.TransferDstBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out var readbackBuffer,
            out var readbackAllocation,
            out var readbackInfo
        );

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

        // The image was left in PresentSrcKHR by the present call; park it in TransferSrc for the copy.
        commands.PipelineBarrier(
            VkPipelineStageFlags.BottomOfPipeBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.None,
                    DstAccessMask = VkAccessFlags.TransferReadBit,
                    OldLayout = VkImageLayout.PresentSrcKHR,
                    NewLayout = VkImageLayout.TransferSrcOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _images[_lastImageIndex],
                    SubresourceRange = _colorRange,
                },
            ]
        );

        commands.CopyImageToBuffer(
            _images[_lastImageIndex],
            VkImageLayout.TransferSrcOptimal,
            readbackBuffer,
            [
                new VkBufferImageCopy
                {
                    BufferOffset = new ByteSize64(0),
                    ImageSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = VkImageAspectFlags.ColorBit,
                        MipLevel = 0,
                        BaseArrayLayer = 0,
                        LayerCount = 1,
                    },
                    ImageOffset = new VkOffset3D(0, 0, 0),
                    ImageExtent = new VkExtent3D(width, height, 1),
                },
            ]
        );

        commands.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.BottomOfPipeBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.TransferReadBit,
                    DstAccessMask = VkAccessFlags.None,
                    OldLayout = VkImageLayout.TransferSrcOptimal,
                    NewLayout = VkImageLayout.PresentSrcKHR,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _images[_lastImageIndex],
                    SubresourceRange = _colorRange,
                },
            ]
        );

        commands.End();
        _queue.Submit([], [], [commands], [], VkFence.NullHandle);
        _device.WaitIdle();
        _device.DestroyCommandPool(pool, null);

        // The swapchain is B8G8R8A8 on this machine; PNG wants RGBA.
        var source = new ReadOnlySpan<byte>((void*)readbackInfo.PMappedData, width * height * 4);
        var swapRedBlue = _format is VkFormat.B8G8R8A8UNorm or VkFormat.B8G8R8A8SRGB;
        var pixels = new byte[width * height * 4];

        for (var i = 0; i < width * height; i++)
        {
            var offset = i * 4;
            pixels[offset + 0] = swapRedBlue ? source[offset + 2] : source[offset + 0];
            pixels[offset + 1] = source[offset + 1];
            pixels[offset + 2] = swapRedBlue ? source[offset + 0] : source[offset + 2];
            pixels[offset + 3] = 255;
        }

        if (!Stb.WritePng(path, width, height, 4, pixels))
            throw new IOException($"Failed to write screenshot '{path}'");

        _allocator.DestroyBuffer(readbackBuffer, readbackAllocation);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _device.WaitIdle();

        foreach (var mesh in _meshes)
        {
            if (mesh is not { } gpu)
                continue;

            _allocator.DestroyBuffer(gpu.VertexBuffer, gpu.VertexAllocation);
            _allocator.DestroyBuffer(gpu.IndexBuffer, gpu.IndexAllocation);
        }

        _allocator.DestroyBuffer(_frameUniformBuffer, _frameUniformAllocation);
        _allocator.DestroyBuffer(_mirrorUniformBuffer, _mirrorUniformAllocation);
        _allocator.DestroyBuffer(_probeUniformBuffer, _probeUniformAllocation);
        _allocator.DestroyBuffer(_particleBuffer, _particleAllocation);
        _allocator.DestroyBuffer(_waterDisturbanceBuffer, _waterDisturbanceAllocation);
        for (var i = 0; i < _textureCount; i++)
        {
            _textures[i].View.Dispose();
            _textures[i].Image.Dispose();
        }

        for (var i = 0; i < _textureCount; i++)
            _device.DestroySampler(_textures[i].Sampler, null);

        _device.DestroySampler(_brdfLut.Sampler, null);
        _brdfLut.View.Dispose();
        _brdfLut.Image.Dispose();

        DisposeIbl();

        _device.DestroySampler(_shadowSampler, null);
        foreach (var cascadeView in _shadowCascadeViews)
            cascadeView.Dispose();
        _shadowArrayView.Dispose();
        _shadowImage.Dispose();

        _device.DestroySampler(_pointShadowSampler, null);
        foreach (var faceView in _pointShadowFaceViews)
            faceView.Dispose();
        _pointShadowArrayView.Dispose();
        _pointShadowImage.Dispose();

        _hdrColorView.Dispose();
        _hdrColorImage.Dispose();

        _hdrResolveView.Dispose();
        _hdrResolveImage.Dispose();
        _device.DestroySampler(_hdrSampler, null);
        _device.DestroySampler(_depthSampler, null);

        foreach (var bloomView in _bloomViews)
            bloomView.Dispose();
        foreach (var bloomImage in _bloomImages)
            bloomImage.Dispose();
        _bloomDescriptorPool.Dispose();

        _reflectionView.Dispose();
        _reflectionImage.Dispose();
        _reflectionDepthView.Dispose();
        _reflectionDepthImage.Dispose();

        foreach (var probeView in _probeFaceViews)
            probeView.Dispose();
        _probeArrayView.Dispose();
        _probeImage.Dispose();
        _probeDepthView.Dispose();
        _probeDepthImage.Dispose();
        _device.DestroySampler(_probeSampler, null);

        _airstreamView.Dispose();
        foreach (ImageViewEx layerView in _airstreamLayerViews)
            layerView.Dispose();
        _airstreamImage.Dispose();
        foreach (ImageViewEx layerView in _airstreamDepthLayerViews)
            layerView.Dispose();
        _airstreamDepthImage.Dispose();
        _device.DestroySampler(_airstreamSampler, null);

        _ssrView.Dispose();
        _ssrImage.Dispose();

        _cloudView.Dispose();
        _cloudImage.Dispose();
        _cloudDepthView.Dispose();
        _cloudDepthImage.Dispose();

        _auroraView.Dispose();
        _auroraImage.Dispose();

        DisposePlumeSolver();
        DisposeWaterfallPlume();
        DisposeCloudResources();
        DisposeAuroraResources();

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
        DisposeSmaa();
        _descriptorPool.Dispose();
        _device.DestroyPipeline(_shadowPipeline, null);
        _device.DestroyPipeline(_shadowFarPipeline, null);
        _device.DestroyPipeline(_shadowMaskedPipeline, null);
        _device.DestroyPipeline(_shadowMaskedFarPipeline, null);
        _shadowMaskedStages.Dispose();
        _device.DestroyPipeline(_pointShadowPipeline, null);
        _device.DestroyPipeline(_skyPipeline, null);
        _device.DestroyPipeline(_pbrPipeline, null);
        _device.DestroyPipeline(_pbrNoCullPipeline, null);
        if (_pbrMaskedStages is not null)
        {
            _device.DestroyPipeline(_pbrMaskedPipeline, null);
            _device.DestroyPipeline(_pbrMaskedNoCullPipeline, null);
            _pbrMaskedStages.Dispose();
        }
        _device.DestroyPipeline(_pbrBlendPipeline, null);
        _device.DestroyPipeline(_pbrMirrorPipeline, null);
        _device.DestroyPipeline(_skyReflectionPipeline, null);
        _device.DestroyPipeline(_probeSkyPipeline, null);
        _device.DestroyPipeline(_ssrPipeline, null);
        _device.DestroyPipeline(_plumeGlowPipeline, null);
        _device.DestroyPipeline(_plumeDistortionPipeline, null);
        _plumeGlowStages.Dispose();
        _plumeDistortionStages.Dispose();
        _device.DestroyPipeline(_particlePipeline, null);
        _device.DestroyPipeline(_plasmaMeshPipeline, null);
        _device.DestroyPipeline(_plasmaGlowPipeline, null);
        _plasmaMeshStages.Dispose();
        _device.DestroyPipeline(_plasmaStreakPipeline, null);
        _plasmaStreakStages.Dispose();
        _device.DestroyPipeline(_airstreamPipeline, null);
        _airstreamStages.Dispose();
        _device.DestroyPipeline(_atmospherePipeline, null);
        _atmosphereStages.Dispose();
        _device.DestroyPipeline(_oceanPipeline, null);
        _oceanStages.Dispose();
        _device.DestroyPipeline(_oceanMeshPipeline, null);
        _oceanMeshStages.Dispose();
        DestroyOceanGrid();
        _device.DestroyPipeline(_cloudPipeline, null);
        _cloudStages.Dispose();
        _device.DestroyPipeline(_cloudCompositePipeline, null);
        _cloudCompositeStages.Dispose();
        _device.DestroyPipeline(_auroraPipeline, null);
        _auroraStages.Dispose();
        _device.DestroyPipeline(_auroraCompositePipeline, null);
        _auroraCompositeStages.Dispose();
        _device.DestroyPipeline(_compositePipeline, null);
        _device.DestroyPipeline(_bloomPrefilterPipeline, null);
        _device.DestroyPipeline(_bloomDownPipeline, null);
        _device.DestroyPipeline(_bloomUpPipeline, null);
        _device.DestroyPipelineLayout(_pipelineLayout, null);
        _shadowStages.Dispose();
        _pointShadowStages.Dispose();
        _skyStages.Dispose();
        _pbrStages.Dispose();
        _particleStages.Dispose();
        _compositeStages.Dispose();
        _bloomPrefilterStages.Dispose();
        _bloomDownStages.Dispose();
        _bloomUpStages.Dispose();
        _probeSkyStages.Dispose();
        _ssrStages.Dispose();
        _device.DestroyFence(_frameFence, null);
        _device.DestroySemaphore(_imageAvailable, null);
        foreach (var semaphore in _renderFinished)
            _device.DestroySemaphore(semaphore, null);
        _device.DestroyCommandPool(_commandPool, null);
        DestroyLinePass();
        DestroyUiPass();
        foreach (var imageView in _imageViews)
            _device.DestroyImageView(imageView, null);
        _device.DestroySwapchainKHR(_swapchain, null);
        _instance.DestroySurfaceKHR(_surface, null);

        // The allocator goes last: every mesh, uniform and overlay buffer above still lives in it.
        _device.DestroyVmaAllocator(_allocator);

        _device.Dispose();
        _instance.Dispose();
    }

    /// <summary>Frame-wide constants; matches the <c>Frame</c> block in the shaders byte for byte.</summary>
    private unsafe struct FrameUniforms
    {
        public float4x4 ViewProjection;

        // One view-projection per sun-shadow cascade (near -> far); matches mat4 shadowViewProj[4] in GLSL.
        public fixed float ShadowViewProjections[Scene.MaxShadowCascades * 16];

        public float4 CameraPosition;

        // x: 1/shadowMapSize, y: strength, z: cascade count, w: unused.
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

        // x: exposure applied by the tone mapping pass, y: 1/width, z: 1/height, w: sun disc angular radius (rad).
        public float4 PostParams;

        // x: bloom threshold, y: soft knee, z: bloom intensity, w: unused.
        public float4 BloomParams;

        // Clip space to world, for the soft-particle depth reconstruction.
        public float4x4 InvViewProj;

        // x: soft-particle fade distance in metres, y: SSR strength, z: 1 when SSR is enabled, w: reserved.
        public float4 EffectParams;

        // View-projection of the camera mirrored across the planar reflection plane.
        public float4x4 MirrorViewProjection;

        // x: plane height, y: 1 while rendering the mirror pass (clips below the plane),
        // z: reflection strength, w: reserved.
        public float4 MirrorParams;

        // x: probe strength, y: 1 when a probe capture is available, z: probe range, w: reserved.
        public float4 ProbeParams;

        // x: sky draw enable (1/0), y/z/w: local vertical vector for the atmosphere geometry.
        public float4 SkyParams;

        // x: planet radius (m), y: camera altitude above the reference sphere (m), z: surface atmosphere density
        // scale (0 = airless / Space / None), w: largest depth-buffer distance the atmosphere integration trusts.
        public float4 AtmosphereParams;

        // Planet occluder for the sun: xyz sphere centre in render space, w radius (m, <= 0 disables).
        public float4 EclipseSphere;

        // x..w: orthographic half-extent (m) of each sun-shadow cascade, near -> far (unused slots stay 0).
        public float4 ShadowCascadeRadii;

        // xyz: unit relative-airflow direction in render space (w reserved).
        public float4 ReentryWind;

        // Reserved legacy airstream fields (per-instance bounds now travel in the plasma push constants).
        public float4 AirstreamOriginExtent;
        public float4 AirstreamRange;

        // Up to MaxPlasmas entries, five float4 each: originExtent, windStrength, shapeState, params, axis.
        public fixed float PlasmaData[Scene.MaxPlasmas * 20];
    }

    /// <summary>
    ///     Push block of the Firefly-style plasma mesh passes: 208 bytes (13 vec4) — mat4 model, vessel
    ///     origin/extent, mode + signals, wind/speed, shape, time/seed, palette and airstream lookup params.
    /// </summary>
    private struct PlasmaMeshConstants
    {
        public float4x4 Model;         // 0..64
        public float4 OriginExtent;    // 64..80   xyz: bound centre, w: airstream half-extent
        public float4 ModeParams;      // 80..96   x: mode, y: entry strength, z: fx state, w: shock temperature
        public float4 FlowParams;      // 96..112  xyz: wind, w: speed (m/s)
        public float4 ShapeParams;     // 112..128 x: radius, y: half length, z: Mach, w: AoA (deg)
        public float4 TimeSeed;        // 128..144 x: time, y: seed
        public float4 ColorGlow;       // 144..160
        public float4 ColorHot;        // 160..176
        public float4 ColorBlue;       // 176..192
        public float4 AirstreamParams; // 192..208 x: reach, y: layer index, z: valid, w reserved
    }

    /// <summary>Push block of the airstream depth pass: model plus this layer's bounds and wind.</summary>
    private struct AirstreamConstants
    {
        public float4x4 Model;
        public float4 OriginExtent; // xyz: bound centre in render space, w: ortho half-extent (m)
        public float4 WindReach;    // xyz: unit wind, w: flow-axis half-depth (m)
    }

    /// <summary>Push block of the ocean pass; matches the <c>OceanPush</c> block in the ocean shader byte for byte.</summary>
    private struct OceanConstants
    {
        public float4 CenterRadius;  // xyz: sea-level sphere centre (render space, float32 high part), w: radius (m)
        public float4 CenterRadiusLo; // xyz: residual of the sphere centre (double-single low part), w: radius of the viewer's opaque body sphere (m, 0 = none)
        public float4 Wave;          // x: dominant wavelength (m), y: steepness, z: speed scale, w: time (s)
        public float4 WindMask;      // xy: wind direction (east, north), z: 1 = mask trim, w: mask texture index
        public float4 DeepColor;     // rgb: water body scatter colour, w: foam strength
        public float4 Absorption;    // rgb: per-metre absorption, w: refraction strength
        public float4 TerrainParams; // x: sea level raw (0..1), y: metres per raw below sea level, z: height texture index, w: 1 when valid
        public float4 Anchor;        // xyz: sea-level point radially below the eye (camera-relative render space), w: body rotation (rad, render -> body frame)
        public float4 GroundHi;      // xy: body-fixed wave anchor x/z (hi part, only feeds slow noise fields), zw: unused
        public float4 GroundLo;      // xy: residual of GroundHi (lo part), zw: unused
        public float4 WavePhase0;    // x/y/z/w: absolute base phases of waves 0..3 (rad, computed in double on the CPU)
        public float4 WavePhase1;    // x/y/z/w: absolute base phases of waves 4..7
        public float4 WaveNoisePhase; // x/y/z/w: anchored phases of the four smooth noise plane waves
    }

    private struct ObjectConstants
    {
        public float4x4 Model;
        public float4 BaseColor;

        // Kept as float4/vec4 right after BaseColor: offset 80 and 96 are 16-byte aligned in both std430 and
        // sequential C#, so the following vec3 Emissive starts at 112 (also 16-aligned) and the struct ends at 196.
        public float4 DetailOriginHi;
        public float4 DetailOriginLo;

        // Reentry surface heat inserted at a 16-byte boundary: x = skin temperature (K), yzw reserved.
        // Emissive moves from 112 to 128; the block grows 196 -> 212 bytes.
        public float4 Heat;

        public float3 Emissive;
        public float Metallic;
        public float Roughness;
        public int BaseColorTexture;
        public int MetallicRoughnessTexture;
        public int NormalTexture;
        public float NormalScale;
        public int ShadowMatrixIndex;

        /// <summary>
        ///     Bit 0-1: <see cref="AlphaMode" />; bit 2: planar reflection; bit 3: reflection probe;
        ///     bit 4: screen-space reflection; bit 5: terrain detail enabled; bit 6: unlit preview shading;
        ///     bits 8-11: detail texture base slot.
        /// </summary>
        public int MaterialFlags;

        public float AlphaCutoff;

        public int DetailTexture;

        public float DetailScale;

        public float DetailStrength;

        public int DetailNormalTexture;

        public float DetailNormalStrength;

        public int DetailTextureLevel1;

        public int DetailNormalTextureLevel1;

        public int DetailTextureLevel2;

        public int DetailNormalTextureLevel2;
    }

    /// <summary>
    ///     One upload source level. Exactly one array is set; HDR sources carry linear floats, everything loaded
    ///     from an image file carries 8-bit encoded bytes.
    ///     <para>
    ///         Float levels are packed to half precision on the way out: every floating point texture this
    ///         renderer uploads is <c>R16G16B16A16_SFLOAT</c> (8 bytes per texel), which is the format every
    ///         Vulkan 1.3 desktop device is guaranteed to filter. Uploading the 32-bit array as-is made the
    ///         driver read two texels' worth of bits as one texel, which showed up as garbage colours.
    ///     </para>
    /// </summary>
    private readonly struct MipLevel
    {
        public readonly byte[]? Bytes;
        public readonly float[]? Floats;
        public readonly int Width;
        public readonly int Height;

        public MipLevel(byte[] pixels, int width, int height)
        {
            Bytes = pixels;
            Floats = null;
            Width = width;
            Height = height;
        }

        public MipLevel(float[] pixels, int width, int height)
        {
            Bytes = null;
            Floats = pixels;
            Width = width;
            Height = height;
        }

        public int ByteLength => Bytes?.Length ?? Floats!.Length * sizeof(ushort);

        public void CopyTo(Span<byte> destination)
        {
            if (Bytes is not null)
            {
                Bytes.CopyTo(destination);
                return;
            }

            var floats = Floats!;
            for (var i = 0; i < floats.Length; i++)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(
                    destination[(i * sizeof(ushort))..],
                    BitConverter.HalfToUInt16Bits((Half)floats[i])
                );
            }
        }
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
