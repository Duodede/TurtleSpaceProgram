namespace TSP.Audio.Decoders;

/// <summary>Linear-interpolation sample-rate conversion to 48 kHz stereo, and mono-to-stereo upmix.</summary>
public static class Resampler
{
    /// <summary>
    ///     Converts interleaved PCM (float, <paramref name="channels" /> channels, <paramref name="sourceRate" />)
    ///     into interleaved stereo float at <see cref="AudioFormat.SampleRate" />.
    /// </summary>
    public static float[] ToStereo48k(float[] source, int channels, int sourceRate)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (channels is not (1 or 2))
            throw new NotSupportedException($"only mono/stereo sources are supported (got {channels} channels)");
        if (sourceRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceRate));

        int sourceFrames = source.Length / channels;
        if (sourceFrames == 0)
            return [];

        int targetFrames = Math.Max(1, (int)Math.Round(sourceFrames * (double)AudioFormat.SampleRate / sourceRate));
        float[] result = new float[targetFrames * 2];
        double step = sourceRate / (double)AudioFormat.SampleRate;

        for (int i = 0; i < targetFrames; i++)
        {
            double pos = i * step;
            int i0 = (int)pos;
            if (i0 >= sourceFrames)
                i0 = sourceFrames - 1;
            int i1 = Math.Min(i0 + 1, sourceFrames - 1);
            float frac = (float)(pos - i0);

            float l0 = source[i0 * channels];
            float l1 = source[i1 * channels];
            float l = l0 + ((l1 - l0) * frac);

            float r;
            if (channels == 2)
            {
                float r0 = source[(i0 * 2) + 1];
                float r1 = source[(i1 * 2) + 1];
                r = r0 + ((r1 - r0) * frac);
            }
            else
            {
                r = l;
            }

            result[i * 2] = l;
            result[(i * 2) + 1] = r;
        }

        return result;
    }
}
