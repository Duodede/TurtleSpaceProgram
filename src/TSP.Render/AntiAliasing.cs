namespace TSP.Render;

/// <summary>
///     Post-processing anti-aliasing mode applied to the final display-referred (tone-mapped, gamma-encoded)
///     image, after the composite pass and before the UI overlay.
///     <para>
///         <see cref="Smaa1x" /> is the default: a single-frame morphological filter (edge detection, blending
///         weight calculation, neighbourhood blending). It needs no motion vectors or history, so it is safe for
///         fast camera moves and transparent / additive effects, but it does not add temporal stability. The
///         enum reserves room for cheaper or temporal modes to be added behind the same entry point.
///     </para>
/// </summary>
public enum AntiAliasingMode
{
    /// <summary>No post-process AA: the composite writes the swapchain directly (the pre-AA path).</summary>
    Off = 0,

    /// <summary>SMAA 1x (High preset: luma edges, 16 search steps, 8 diagonal steps, corner rounding 25).</summary>
    Smaa1x = 1,
}
