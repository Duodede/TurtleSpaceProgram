namespace TSP.Audio;

/// <summary>
///     Decoded audio resident in memory: interleaved stereo float32 at <see cref="AudioFormat.SampleRate" />.
///     Immutable after load; the audio thread only reads it.
/// </summary>
public sealed class PcmClip
{
    public PcmClip(string name, float[] samples)
    {
        Name = name;
        Samples = samples;
        FrameCount = samples.Length / AudioFormat.Channels;
    }

    public string Name { get; }

    /// <summary>Interleaved L,R,L,R… at 48 kHz.</summary>
    public float[] Samples { get; }

    public int FrameCount { get; }

    public double Seconds => FrameCount / (double)AudioFormat.SampleRate;
}
