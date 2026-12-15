namespace ProjectTurtle.Render;

/// <summary>
///     Orders alpha-blended draws back to front. A handful of transparent objects per scene makes insertion
///     sort the right tool: it is stable, allocation free, and works on the index/distance arrays the renderer
///     already fills while it walks the scene.
/// </summary>
public static class TransparentOrder
{
    /// <summary>
    ///     Sorts <c>indices[0..count)</c> by descending <c>distances</c>, keeping both arrays in step, so the
    ///     farthest object is drawn first. Distances are view-space lengths; equal distances keep scene order.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count" /> exceeds either array.</exception>
    public static void SortBackToFront(Span<int> indices, Span<float> distances, int count)
    {
        if (count < 0 || count > indices.Length || count > distances.Length)
            throw new ArgumentOutOfRangeException(nameof(count), count, "Count exceeds the supplied arrays");

        for (var i = 1; i < count; i++)
        {
            var index = indices[i];
            var distance = distances[i];
            var j = i - 1;

            while (j >= 0 && distances[j] < distance)
            {
                indices[j + 1] = indices[j];
                distances[j + 1] = distances[j];
                j--;
            }

            indices[j + 1] = index;
            distances[j + 1] = distance;
        }
    }
}
