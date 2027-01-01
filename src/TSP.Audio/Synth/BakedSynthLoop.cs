namespace TSP.Audio.Synth;

/// <summary>
///     Bakes a procedural recipe into a seamless looping clip at load time. The generated tail is equal-power
///     crossfaded back into the head so the loop point is continuous.
/// </summary>
public static class BakedSynthLoop
{
    public static PcmClip Bake(SynthRecipe recipe, float seconds, uint seed, float pitch, NoiseColour noise,
        SynthFilterType filter, float cutoff, float q, string name)
    {
        if (recipe == SynthRecipe.None)
            throw new ArgumentException("cannot bake an empty recipe", nameof(recipe));

        int frames = Math.Max(AudioFormat.BlockFrames, (int)MathF.Round(seconds * AudioFormat.SampleRate));
        int fade = Math.Min(frames / 4, AudioFormat.SampleRate / 2);
        int total = frames + fade;

        SynthState state = new();
        state.Init(recipe, seed, pitch, noise, filter, cutoff, q);

        float[] mono = new float[total];
        const int Chunk = AudioFormat.BlockFrames;
        for (int done = 0; done < total; done += Chunk)
        {
            int n = Math.Min(Chunk, total - done);
            float[] block = new float[n];
            state.RenderMono(block, 0, n, 1f, 1f, 1f);
            Array.Copy(block, 0, mono, done, n);
        }

        float[] stereo = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            float s = mono[i];
            if (i < fade)
            {
                // Equal-power blend of the loop tail (coming back around) into the head.
                float t = i / (float)fade;
                float head = MathF.Cos(t * MathF.PI * 0.5f);
                float tail = MathF.Sin(t * MathF.PI * 0.5f);
                s = (mono[i] * head) + (mono[frames + i] * tail);
            }

            stereo[i * 2] = s;
            stereo[(i * 2) + 1] = s;
        }

        return new PcmClip(name, stereo);
    }
}
