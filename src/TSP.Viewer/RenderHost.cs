using System;
using System.IO;
using Brutal;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.VulkanApi;
using ProjectTurtle.Render;

namespace TSP.Viewer;

/// <summary>
///     The thin host the viewer sits on: it owns the GLFW window and the <see cref="VulkanRenderer" />, and it
///     feeds the ImGui frame into the renderer's presentation-image pass.
///     <para>
///         Nothing here creates a swapchain, a pipeline or a buffer: those belong to the renderer. The host's job is
///         the settlement between three parties that must agree on shapes the viewer cannot see — the window owns
///         the Vulkan surface, the renderer owns the swapchain and the UI render pass, and the ImGui Vulkan backend
///         needs both of them plus the swapchain's format and image count.
///     </para>
///     <para>
///         The window stays non-resizable on purpose (as it has always been), which keeps the ImGui backend's
///         per-image framebuffers valid for the life of the process. The out-of-date path below exists so a surface
///         the driver invalidates for another reason (monitor change, driver reset) does not leave a black window
///         forever.
///     </para>
/// </summary>
internal sealed class RenderHost : IFrameUi, IDisposable
{
    private readonly GlfwWindow _window;

    private readonly VulkanRenderer _renderer;

    private readonly GlfwBackend _glfwBackend;

    private VulkanBackend _vulkanBackend;

    private ImDrawDataPtr _drawData;

    private bool _disposed;

    /// <param name="title">Window title.</param>
    /// <param name="size">Framebuffer size in pixels. The window is not resizable.</param>
    /// <param name="keyLightDirection">
    ///     Direction the key light travels, used once to bake the IBL sky so the sun disc sits where the sun is.
    /// </param>
    public RenderHost(string title, int2 size, float3 keyLightDirection)
    {
        // The window hints have to be set before the window exists; GLFW_NO_API because Vulkan owns the surface.
        Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);
        Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_FALSE);

        _window = Glfw.CreateWindow(new GlfwWindow.CreateInfo { Title = title, Size = size });

        // The renderer creates its own instance, device, swapchain and presentation pass, and from here on it owns
        // the frame. An empty texture table is deliberate: the viewer authors its colours into vertex colours.
        _renderer = new VulkanRenderer(_window, [], keyLightDirection);

        // The ImGui context must exist before either backend is built.
        ImGui.CreateContext();
        ImGui.GetIO().IniFilename = null;

        _glfwBackend = new GlfwBackend(_window, GlfwBackend.ClientApi.Vulkan);
        _vulkanBackend = CreateVulkanBackend();
    }

    /// <summary>The window the viewer polls and subscribes its input callbacks to.</summary>
    public GlfwWindow Window => _window;

    /// <summary>The renderer that owns the frame. Exposed for the mesh registration calls.</summary>
    public VulkanRenderer Renderer => _renderer;

    /// <summary>Current swapchain width in pixels, which is what the HUD lays out against.</summary>
    public int Width => _renderer.Width;

    /// <summary>Current swapchain height in pixels.</summary>
    public int Height => _renderer.Height;

    /// <summary>
    ///     Builds the ImGui Vulkan backend against the renderer's own handles: its presentation pass, colour format,
    ///     image count and minimum image count. The pass is single sampled, which is why the sample count is fixed
    ///     at 1 even when the scene renders with MSAA.
    /// </summary>
    private VulkanBackend CreateVulkanBackend() => new(
        new VulkanBackend.CreateInfo
        {
            Device = _renderer.Device,
            GraphicsQueue = _renderer.GraphicsQueue,
            RenderPass = _renderer.UiRenderPass,
            SubPass = 0,
            MinImageCount = _renderer.SwapchainMinImageCount,
            ImageCount = _renderer.SwapchainImageCount,
            SampleCount = VkSampleCountFlags._1Bit,
            DescriptorPoolSize = 64,
            MinAllocationSize = new ByteSize64(1024 * 1024),
        }
    );

    /// <summary>Starts an ImGui frame. The panel, HUD and nav ball draw between this and <see cref="EndUiFrame" />.</summary>
    public void BeginUiFrame()
    {
        _glfwBackend.NewFrame();
        ImGui.NewFrame();

        // The formatted-string arena is only valid for one frame.
        ImString.SharedStorage.Reset();
    }

    /// <summary>Ends the ImGui frame and captures its draw data for the overlay pass.</summary>
    public void EndUiFrame()
    {
        ImGui.Render();
        _drawData = ImGui.GetDrawData();
    }

    /// <summary>Draws one frame and presents it, with the recorded ImGui draw data on top.</summary>
    public void Draw(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        int2 framebuffer = _window.FramebufferSize;

        if (_renderer.SwapchainOutOfDate || framebuffer.X != _renderer.Width || framebuffer.Y != _renderer.Height)
            RebuildSwapchain(framebuffer);

        _renderer.DrawFrame(scene, this);
    }

    /// <summary>
    ///     Rebuilds the swapchain and the UI layer that points into it. Order matters: the ImGui backend's
    ///     framebuffers reference the image views and the render pass the renderer is about to retire, so the
    ///     backend goes first and comes back after the renderer has recreated both.
    /// </summary>
    private void RebuildSwapchain(int2 framebuffer)
    {
        bool extentChanged = framebuffer.X != _renderer.Width || framebuffer.Y != _renderer.Height;

        if (!extentChanged)
        {
            // Out of date without a size change. Renderer.Resize is a no-op for an unchanged extent (it also owns
            // clearing the out-of-date flag), so this branch only asks it to rebuild and logs the event. A fixed
            // size window should not reach here at all; if it ever does, the renderer has to grow a "rebuild the
            // surface in place" entry point.
            Log.Warn($"[render] swapchain out of date at {framebuffer.X}x{framebuffer.Y}");
            _renderer.Resize(framebuffer.X, framebuffer.Y);
            return;
        }

        Log.Warn($"[render] swapchain resized to {framebuffer.X}x{framebuffer.Y}, rebuilding the UI layer");

        _vulkanBackend.Dispose();
        _renderer.Resize(framebuffer.X, framebuffer.Y);
        _vulkanBackend = CreateVulkanBackend();
    }

    /// <summary>
    ///     Records the ImGui draw data into the renderer's presentation pass. Called by the renderer with the pass
    ///     already active, so this only issues the draws.
    /// </summary>
    public void Record(VkCommandBuffer commandBuffer, int imageIndex)
    {
        // The pass hands over a raw handle; the ImGui backend wants the wrapper, which needs the device for its
        // function table. imageIndex is unused: the backend keeps one vertex/index buffer per swapchain image.
        var commands = new CommandBuffer(_renderer.Device, commandBuffer);

        _vulkanBackend.RenderDrawData(_drawData, commands);
    }

    /// <summary>
    ///     Reads the last presented frame back and writes it as a PNG, returning the path that was actually
    ///     written. The renderer only produces PNG, so a caller that asked for another extension gets the PNG
    ///     next to it and must report this return value rather than its own request.
    /// </summary>
    public string SaveLastFrame(string requestedPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(requestedPath);

        string path = Path.ChangeExtension(requestedPath, ".png");
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));

        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _renderer.SaveLastFrame(path);

        return path;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        // Reverse creation order: the ImGui backend holds device objects, the renderer holds the device.
        _vulkanBackend.Dispose();
        _glfwBackend.Dispose();
        _renderer.Dispose();
        _window.Dispose();
    }
}
