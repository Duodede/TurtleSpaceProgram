namespace TSP.Render;

/// <summary>
///     Renderer quality presets. <see cref="High" /> is the default look; <see cref="Low" /> keeps the same
///     shading model and passes but drops the heavy asset/detail budgets (4K planet skin, 256² detail far layer,
///     8-segment terrain patches) and keeps scene targets single-sampled.
///     <para>
///         Anti-aliasing is chosen separately: the default SMAA 1x post pass runs on a single-sample scene for
///         either preset. The 4× MSAA scene target is only used for the legacy path (High with the startup
///         anti-aliasing mode Off) — SMAA 1x is not run on an MSAA-resolved image because its edge patterns
///         assume hard one-pixel steps (see VulkanRenderer.SupportsSmaa).
///     </para>
/// </summary>
public enum RenderQuality
{
    High,

    Low,
}
