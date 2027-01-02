using System;
using System.IO;
using Brutal;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.VulkanApi;
using TSP.Render;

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

    private GlfwBackend _glfwBackend;

    private VulkanBackend _vulkanBackend;

    private ImDrawDataPtr _drawData;

    private bool _disposed;

    /// <summary>UI scale already applied to the ImGui style, so <c>ScaleAllSizes</c> is called with a delta only.</summary>
    private float _appliedUiScale = 1.0f;

    /// <summary>True while <see cref="_drawData" /> belongs to the live ImGui context and backend.</summary>
    private bool _uiFrameValid;

    /// <summary>Overlay-pass revision and image count the current ImGui backend was built against.</summary>
    private int _backendUiPassRevision = -1;

    private int _backendImageCount = -1;

    /// <param name="title">Window title.</param>
    /// <param name="size">Framebuffer size in pixels. The window is user-resizable and the UI scales with it.</param>
    /// <param name="keyLightDirection">
    ///     Direction the key light travels. The physical sky IBL is baked in its canonical +Y-up frame with a
    ///     high sun (see VulkanRenderer.Ibl.cs); the viewer still hands the direction through the host API.
    /// </param>
    /// <param name="textures">The texture table scene materials index into (planet skins + PBR detail sets).</param>
    /// <param name="quality">High keeps the full asset/detail budget; Low drops to the development preset.</param>
    /// <param name="antiAliasing">
    ///     Startup AA mode. SMAA 1x (default) keeps the scene single-sample and filters after the composite;
    ///     Off keeps the legacy MSAA scene target on High quality.
    /// </param>
    /// <param name="supersampleScale">
    ///     Internal HDR render scale (1..2, 1 = off). The composite pass resolves the supersampled scene down
    ///     with four tone-mapped taps before SMAA / UI, which is the only AA path that resolves sub-pixel and
    ///     distant geometry.
    /// </param>
    public RenderHost(
        string title,
        int2 size,
        float3 keyLightDirection,
        TextureSource[]? textures = null,
        RenderQuality quality = RenderQuality.High,
        TSP.Render.AntiAliasingMode antiAliasing = TSP.Render.AntiAliasingMode.Smaa1x,
        float supersampleScale = 1.0f
    )
    {
        // The window hints have to be set before the window exists; GLFW_NO_API because Vulkan owns the surface.
        Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);
        Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_TRUE);

        _window = Glfw.CreateWindow(new GlfwWindow.CreateInfo { Title = title, Size = size });

        // The renderer creates its own instance, device, swapchain and presentation pass, and from here on it owns
        // the frame. An empty texture table seeds one white texel so material index -1 still behaves; textured
        // bodies and terrain fill their slots from the table the viewer prepared.
        _renderer = new VulkanRenderer(
            _window,
            textures ?? [],
            keyLightDirection,
            quality,
            antiAliasing,
            supersampleScale
        );

        // The ImGui context must exist before either backend is built.
        ImGui.CreateContext();
        ImGui.GetIO().IniFilename = null;

        _glfwBackend = new GlfwBackend(_window, GlfwBackend.ClientApi.Vulkan);
        _vulkanBackend = CreateVulkanBackend();
        _backendUiPassRevision = _renderer.UiPassRevision;
        _backendImageCount = _renderer.SwapchainImageCount;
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
    ///     UI scale relative to the 1320×900 design size the HUD and panel were authored at. HUD geometry
    ///     multiplies its pixel constants by this, and ImGui text/padding are scaled with it, so a 2560×1440
    ///     window shows the same proportions instead of a HUD that shrinks with the frame.
    /// </summary>
    public float UiScale => Height <= 0 ? 1.0f : Height / 900.0f;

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
        // Window changes are handled here, before any UI is recorded: a swapchain rebuild can recreate the overlay
        // render pass, which forces the ImGui context to be rebuilt, and that must not happen after a draw list has
        // been captured (its texture ids would be stale).
        int2 framebuffer = _window.FramebufferSize;
        if (_renderer.SwapchainOutOfDate || framebuffer.X != _renderer.Width || framebuffer.Y != _renderer.Height)
            RebuildSwapchain(framebuffer);

        _glfwBackend.NewFrame();

        // Text and paddings scale with the window so the panel stays readable at 2560x1440 and on any resize.
        // FontScaleMain is the ImGui 1.92 global factor; style sizes are scaled incrementally so they are not
        // multiplied twice. Must happen before NewFrame.
        float scale = UiScale;
        ImGuiStylePtr style = ImGui.GetStyle();
        style.FontScaleMain = scale;

        if (MathF.Abs(scale - _appliedUiScale) > 0.005f)
        {
            style.ScaleAllSizes(scale / _appliedUiScale);
            _appliedUiScale = scale;
        }

        ImGui.NewFrame();

        // The formatted-string arena is only valid for one frame.
        ImString.SharedStorage.Reset();
    }

    /// <summary>Ends the ImGui frame and captures its draw data for the overlay pass.</summary>
    public void EndUiFrame()
    {
        ImGui.Render();
        _drawData = ImGui.GetDrawData();
        _uiFrameValid = true;
    }

    /// <summary>Draws one frame and presents it, with the recorded ImGui draw data on top.</summary>
    public void Draw(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        _renderer.DrawFrame(scene, this);
    }

    /// <summary>
    ///     Called once when the window comes back from minimized. Frames are skipped while minimized (a 0×0
    ///     framebuffer has no valid swapchain), so force a rebuild on the next UI frame rather than submit the
    ///     pre-minimize swapchain and risk a device loss.
    /// </summary>
    public void NotifyWindowRestored() => _renderer.MarkSwapchainOutOfDate();

    /// <summary>
    ///     Rebuilds the swapchain and, only when the overlay pass or the image count actually changed, the ImGui
    ///     backends. Recreating the backends resets the ImGui context because every texture id it handed out
    ///     (the font atlas included) is registered with the old backend and would otherwise crash the first draw.
    /// </summary>
    private void RebuildSwapchain(int2 framebuffer)
    {
        // A minimized window reports 0×0; Vulkan has no zero-sized swapchain. The loop skips frames while
        // minimized anyway — this guard keeps every caller from rebuilding/rebuilding-logging on 0×0.
        if (framebuffer.X <= 0 || framebuffer.Y <= 0)
            return;

        bool extentChanged = framebuffer.X != _renderer.Width || framebuffer.Y != _renderer.Height;

        Log.Warn(
            extentChanged
                ? $"[render] swapchain resized to {framebuffer.X}x{framebuffer.Y}, rebuilding the UI layer"
                : $"[render] swapchain out of date at {framebuffer.X}x{framebuffer.Y}, rebuilding in place"
        );

        _renderer.Resize(framebuffer.X, framebuffer.Y);

        bool backendStale = _renderer.UiPassRevision != _backendUiPassRevision
            || _renderer.SwapchainImageCount != _backendImageCount;

        if (backendStale)
            RebuildUiBackends();
    }

    /// <summary>Destroys the ImGui context and both of its backends, then rebuilds them against the current pass.</summary>
    private void RebuildUiBackends()
    {
        _vulkanBackend.Dispose();
        _glfwBackend.Dispose();
        ImGui.DestroyContext();

        ImGui.CreateContext();
        ImGui.GetIO().IniFilename = null;

        _glfwBackend = new GlfwBackend(_window, GlfwBackend.ClientApi.Vulkan);
        _vulkanBackend = CreateVulkanBackend();
        _backendUiPassRevision = _renderer.UiPassRevision;
        _backendImageCount = _renderer.SwapchainImageCount;
        _uiFrameValid = false;
        _appliedUiScale = 1.0f;
    }

    /// <summary>
    ///     Records the ImGui draw data into the renderer's presentation pass. Called by the renderer with the pass
    ///     already active, so this only issues the draws.
    /// </summary>
    public void Record(VkCommandBuffer commandBuffer, int imageIndex)
    {
        // No UI frame was captured for this presentation (the context was rebuilt after it); an empty overlay is
        // better than a draw list whose texture ids belong to a destroyed backend.
        if (!_uiFrameValid || _drawData.CmdListsCount == 0)
            return;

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

        // The last frame may still be executing. Its draws reference the ImGui backend's per-image vertex/index
        // buffers, so freeing those first would lose the device; drain the GPU before touching either backend.
        _renderer.WaitIdle();

        // Reverse creation order: the ImGui backend holds device objects, the renderer holds the device.
        _vulkanBackend.Dispose();
        _glfwBackend.Dispose();
        _renderer.Dispose();
        _window.Dispose();
    }
}
