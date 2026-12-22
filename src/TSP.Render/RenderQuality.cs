namespace TSP.Render;

/// <summary>
///     Renderer quality presets. <see cref="High" /> is the default look; <see cref="Low" /> keeps the same
///     shading model and passes but drops 4× MSAA, so the scene target and depth resolve are single-sampled.
///     That cuts scene bandwidth roughly in half and removes the MSAA target memory, which is the renderer-side
///     half of the low-quality startup budget (the other half is the 4K planet skin chosen by the viewer).
/// </summary>
public enum RenderQuality
{
    High,

    Low,
}
