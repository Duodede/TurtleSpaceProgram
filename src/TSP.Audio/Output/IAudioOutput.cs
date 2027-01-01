namespace TSP.Audio.Output;

/// <summary>Where mixed 48 kHz stereo float blocks go. Only the audio thread calls <see cref="Submit" />.</summary>
public interface IAudioOutput : IDisposable
{
    string Description { get; }

    /// <summary>Hands one block (interleaved stereo, 48 kHz) to the device. Blocks until a buffer is free.</summary>
    void Submit(float[] samples, int frames);
}

/// <summary>Pacing-only sink: discards audio in real time (no device touched). Used for --no-audio and when no device is available.</summary>
public sealed class NullOutput : IAudioOutput
{
    public string Description => "null";

    public void Submit(float[] samples, int frames)
    {
        int ms = (int)MathF.Round(frames * 1000f / AudioFormat.SampleRate);
        Thread.Sleep(Math.Max(1, ms));
    }

    public void Dispose()
    {
    }
}
