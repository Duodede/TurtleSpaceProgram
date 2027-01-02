namespace TSP.Render;

/// <summary>
///     Cascade split for the sun shadow maps. Pure math so the layout stays testable without a device:
///     half-extents grow from near to far along a power-shaped curve, biased towards fine near steps.
///     A plain geometric progression looks balanced for a 12 m .. 1 km ship box, but once the far end is the
///     3.6 km space-centre box the middle cascades are already 8-52 cm per texel, so ground shadows a few
///     tens of metres from the focus fall back to "far terrain" quality. The power shape keeps the first
///     steps tight (12 / 36 / 268 / 3600 m instead of 12 / 80 / 538 / 3600 m) while still reaching the
///     authored far endpoint; near and far radii stay exact.
/// </summary>
public static class ShadowCascades
{
    /// <summary>
    ///     Exponent applied to the normalized cascade position before interpolating in log-radius space.
    ///     1.0 is the old geometric split; 1.5 concentrates resolution in the near/mid cascades.
    /// </summary>
    private const float NearDetailExponent = 1.5f;

    /// <summary>
    ///     Fills <paramref name="radii" /> with the enabled cascade half-extents, nearest first, and returns how
    ///     many entries are live. A near radius &lt;= 0 disables the sun shadow (returns 0); a far radius at or
    ///     below the near radius leaves a single cascade. The first and last radii are exact.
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

        var ratio = farRadius / nearRadius;
        var last = count - 1;
        for (var i = 0; i < count; i++)
        {
            if (i == 0)
            {
                radii[i] = nearRadius;
            }
            else if (i == last)
            {
                radii[i] = farRadius;
            }
            else
            {
                var t = i / (float)last;
                radii[i] = nearRadius * MathF.Pow(ratio, MathF.Pow(t, NearDetailExponent));
            }
        }

        return count;
    }
}
