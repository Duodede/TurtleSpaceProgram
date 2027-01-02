namespace TSP.Render;

/// <summary>
///     Distance ladder for rocket part models. A part draws LOD0 (full detail) while the camera is within
///     <see cref="Lod1Distance" /> of its centre, LOD1 between the two switch distances, and LOD2 beyond
///     <see cref="Lod2Distance" />. The bands overlap by <see cref="Hysteresis" /> so a camera hovering around
///     a boundary does not alternate between two meshes every frame.
/// </summary>
public static class PartLodPolicy
{
    /// <summary>Levels a part model is authored with (LOD0 / LOD1 / LOD2).</summary>
    public const int MaxLevels = 3;

    /// <summary>Camera distance (metres) where a part switches from LOD0 to LOD1.</summary>
    public const float Lod1Distance = 36.0f;

    /// <summary>Camera distance (metres) where a part switches from LOD1 to LOD2.</summary>
    public const float Lod2Distance = 120.0f;

    /// <summary>
    ///     Fraction of a switch distance kept as a dead band on either side: switching coarser needs
    ///     <c>d · (1 + h)</c>, switching finer needs <c>d · (1 − h)</c>.
    /// </summary>
    public const float Hysteresis = 0.12f;

    /// <summary>Distance boundary between <paramref name="fromLevel" /> and the next coarser level.</summary>
    public static float SwitchDistance(int fromLevel) => fromLevel <= 0 ? Lod1Distance : Lod2Distance;

    /// <summary>
    ///     Picks the LOD level for one part this frame.
    /// </summary>
    /// <param name="currentLevel">The level drawn last frame, or a negative value on the first frame.</param>
    /// <param name="distance">Camera distance to the part centre, metres.</param>
    /// <param name="availableLevels">How many LOD contents the part actually has loaded (1..3).</param>
    public static int Select(int currentLevel, float distance, int availableLevels) =>
        Select(currentLevel, distance, availableLevels, Lod1Distance, Lod2Distance, Hysteresis);

    /// <summary>
    ///     Picks a LOD level with explicit switch distances. Characters use this overload with shorter bands
    ///     (their bounding size is a couple of metres, not a 13 m rocket stack); passing the defaults is exactly
    ///     equivalent to the three-argument overload.
    /// </summary>
    public static int Select(
        int currentLevel,
        float distance,
        int availableLevels,
        float lod1Distance,
        float lod2Distance,
        float hysteresis
    )
    {
        if (availableLevels <= 1)
            return 0;

        int maxLevel = Math.Min(availableLevels, MaxLevels) - 1;
        if (float.IsNaN(distance))
            return Math.Clamp(currentLevel < 0 ? 0 : currentLevel, 0, maxLevel);

        if (currentLevel < 0)
            return distance > lod2Distance ? Math.Min(2, maxLevel)
                : distance > lod1Distance ? Math.Min(1, maxLevel)
                : 0;

        int level = Math.Clamp(currentLevel, 0, maxLevel);

        while (level < maxLevel && distance > SwitchDistance(level) * (1f + hysteresis))
            level++;

        while (level > 0 && distance < SwitchDistance(level - 1) * (1f - hysteresis))
            level--;

        return level;

        float SwitchDistance(int fromLevel) => fromLevel <= 0 ? lod1Distance : lod2Distance;
    }
}