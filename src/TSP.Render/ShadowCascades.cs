namespace TSP.Render;

/// <summary>
///     Cascade split for the sun shadow maps. Pure math so the layout stays testable without a device:
///     half-extents grow geometrically from near to far, so neighbouring cascades differ by the same factor
///     (and therefore by the same texel-size step) instead of one huge jump from the ship box to the terrain.
/// </summary>
public static class ShadowCascades
{
    /// <summary>
    ///     Fills <paramref name="radii" /> with the enabled cascade half-extents, nearest first, and returns how
    ///     many entries are live. A near radius &lt;= 0 disables the sun shadow (returns 0); a far radius at or
    ///     below the near radius leaves a single cascade. The first and last radii are exact: the geometric
    ///     progression never drifts off the authored endpoints.
    /// </summary>
    public static int ComputeRadii(float nearRadius, float farRadius, int cascadeCount, Span<float> radii)
    {
        radii.Clear();
        if (nearRadius <= 0.0f || radii.Length == 0)
            return 0;

        var capacity = Math.Min(Scene.MaxShadowCascades, radii.Length);
        var count = Math.Clamp(cascadeCount, 1, capacity);
        if (farRadius <= nearRadius)
            count = 1;

        if (count == 1)
        {
            radii[0] = nearRadius;
            return 1;
        }

        var ratio = MathF.Pow(farRadius / nearRadius, 1.0f / (count - 1));
        var radius = nearRadius;
        for (var i = 0; i < count; i++)
        {
            radii[i] = i == count - 1 ? farRadius : radius;
            radius *= ratio;
        }

        return count;
    }
}
