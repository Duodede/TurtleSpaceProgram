using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

namespace TSP.Render;

/// <summary>
///     A 2D overlay recorded into the presentation image after the scene has been composited. The renderer owns
///     the legacy render pass this needs (the ImGui Vulkan backend only accepts a traditional pass, not dynamic
///     rendering), so an implementation only has to issue its draws while the pass is active.
/// </summary>
public interface IFrameUi
{
    /// <summary>Record the overlay draws. The colour attachment is the presentation image, single sampled.</summary>
    void Record(VkCommandBuffer commandBuffer, int imageIndex);
}

/// <summary>
///     The presentation-image pass: a legacy single-attachment render pass that loads the composited image and
///     hands the command buffer to <see cref="IFrameUi" />. Kept in its own file because it is the only place in
///     this renderer that uses a VkRenderPass instead of dynamic rendering.
/// </summary>
public sealed partial class VulkanRenderer
{
    private VkRenderPass _uiPass;

    private VkFramebuffer[] _uiFramebuffers = [];

    private int _swapchainMinImageCount;

    private bool _uiPassCreated;

    /// <summary>Swapchain format the overlay pass was built against; a format change needs a new pass.</summary>
    private VkFormat _uiPassFormat;

    /// <summary>
    ///     Bumped whenever the overlay render pass object is recreated. The host watches this because its ImGui
    ///     backend bakes the pass (and its textures) into device objects and cannot survive a new pass.
    /// </summary>
    public int UiPassRevision { get; private set; }

    /// <summary>The Vulkan device this renderer created; the UI layer builds its pipelines against it.</summary>
    public DeviceEx Device => _device;

    /// <summary>The graphics and present queue this renderer submits on.</summary>
    public Queue GraphicsQueue => _queue;

    /// <summary>Render pass the overlay must be compatible with; recreated together with the swapchain.</summary>
    public VkRenderPass UiRenderPass => _uiPass;

    /// <summary>Swapchain image count the overlay's own per-image resources must match.</summary>
    public int SwapchainImageCount => _imageViews.Length;

    /// <summary>Minimum image count reported by the surface, as the ImGui backend wants it.</summary>
    public int SwapchainMinImageCount => _swapchainMinImageCount;

    /// <summary>Swapchain colour format, so the overlay can create its pipelines with the same one.</summary>
    public VkFormat SwapchainFormat => _format;

    private unsafe void CreateUiPass()
    {
        // Recreating the pass (format change) must retire the old one first; framebuffers are rebuilt below.
        DestroyUiPass();

        var colorAttachment = new VkAttachmentDescription
        {
            Format = _format,
            Samples = VkSampleCountFlags._1Bit,
            LoadOp = VkAttachmentLoadOp.Load,
            StoreOp = VkAttachmentStoreOp.Store,
            StencilLoadOp = VkAttachmentLoadOp.DontCare,
            StencilStoreOp = VkAttachmentStoreOp.DontCare,
            InitialLayout = VkImageLayout.ColorAttachmentOptimal,
            FinalLayout = VkImageLayout.PresentSrcKHR,
        };

        var colorReference = new VkAttachmentReference
        {
            Attachment = 0,
            Layout = VkImageLayout.ColorAttachmentOptimal,
        };

        var subpass = new VkSubpassDescription
        {
            PipelineBindPoint = VkPipelineBindPoint.Graphics,
            ColorAttachmentCount = 1,
            ColorAttachments = &colorReference,
        };

        // The composite pass wrote the image as a colour attachment; the overlay writes it again, so both sides
        // of the dependency are colour attachment output.
        var dependency = new VkSubpassDependency
        {
            SrcSubpass = VK.SUBPASS_EXTERNAL,
            DstSubpass = 0,
            SrcStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit,
            DstStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit,
            SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
            DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit | VkAccessFlags.ColorAttachmentReadBit,
        };

        var renderPassInfo = new VkRenderPassCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &colorAttachment,
            SubpassCount = 1,
            Subpasses = &subpass,
            DependencyCount = 1,
            Dependencies = &dependency,
        };

        _uiPass = _device.CreateRenderPass(renderPassInfo, null);
        _uiPassCreated = true;
        _uiPassFormat = _format;
        UiPassRevision++;

        CreateUiFramebuffers();
    }

    private unsafe void CreateUiFramebuffers()
    {
        _uiFramebuffers = new VkFramebuffer[_imageViews.Length];
        for (var i = 0; i < _imageViews.Length; i++)
        {
            var attachment = _imageViews[i];

            var framebufferInfo = new VkFramebufferCreateInfo
            {
                RenderPass = _uiPass,
                AttachmentCount = 1,
                Attachments = &attachment,
                Width = _extent.Width,
                Height = _extent.Height,
                Layers = 1,
            };

            _uiFramebuffers[i] = _device.CreateFramebuffer(framebufferInfo, null);
        }
    }

    private void DestroyUiFramebuffers()
    {
        foreach (var framebuffer in _uiFramebuffers)
            _device.DestroyFramebuffer(framebuffer, null);

        _uiFramebuffers = [];
    }

    private void DestroyUiPass()
    {
        DestroyUiFramebuffers();

        if (_uiPassCreated)
        {
            _device.DestroyRenderPass(_uiPass, null);
            _uiPass = VkRenderPass.NullHandle;
            _uiPassCreated = false;
        }
    }

    private unsafe void RecordUiPass(IFrameUi ui, int imageIndex)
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
                    SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit | VkAccessFlags.ColorAttachmentReadBit,
                    OldLayout = VkImageLayout.PresentSrcKHR,
                    NewLayout = VkImageLayout.ColorAttachmentOptimal,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = _images[imageIndex],
                    SubresourceRange = _colorRange,
                },
            ]
        );

        _commandBuffer.BeginRenderPass(
            new VkRenderPassBeginInfo
            {
                RenderPass = _uiPass,
                Framebuffer = _uiFramebuffers[imageIndex],
                RenderArea = new VkRect2D(_extent),
                ClearValueCount = 0,
                ClearValues = null,
            },
            VkSubpassContents.Inline
        );

        ui.Record(_commandBuffer, imageIndex);

        _commandBuffer.EndRenderPass();
    }
}
