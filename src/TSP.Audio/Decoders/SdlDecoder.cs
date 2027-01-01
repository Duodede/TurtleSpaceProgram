using Brutal.SdlApi;
using Brutal.SdlApi.Mixer;

namespace TSP.Audio.Decoders;

/// <summary>
///     Decodes OGG Vorbis / MP3 / FLAC (anything SDL3_mixer ships a decoder for) to 48 kHz stereo float32
///     through SDL3_mixer's audio decoder API. WAV goes through the managed <see cref="WavDecoder" /> instead.
/// </summary>
public static class SdlDecoder
{
    private static readonly object Gate = new();
    private static bool _initialized;

    public static PcmClip Decode(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (Gate)
        {
            if (!_initialized)
            {
                SdlMixer.Init(); // throws on failure
                _initialized = true;
            }
        }

        string fullPath = Path.GetFullPath(path);
        using MixAudioDecoder decoder = SdlMixer.CreateAudioDecoder(fullPath, 0);
        if (decoder.IsNull())
            throw new InvalidDataException($"'{path}': SDL3_mixer could not open the file");

        SdlAudioSpec request = new SdlAudioSpec
        {
            format = SdlAudioFormat.F32le,
            channels = 2,
            freq = AudioFormat.SampleRate,
        };

        const int ChunkFloats = 48000 * 2;
        float[] chunk = new float[ChunkFloats];
        List<float> chunks = new(ChunkFloats * 4);
        int channels = 2;
        int rate = AudioFormat.SampleRate;
        bool first = true;

        unsafe
        {
            fixed (float* p = chunk)
            {
                while (true)
                {
                    SdlAudioSpec outSpec = request;
                    int bytes = decoder.DecodeAudio(p, ChunkFloats * sizeof(float), &outSpec);
                    if (bytes < 0)
                        throw new InvalidDataException($"'{path}': SDL3_mixer decode error");
                    if (bytes == 0)
                        break;

                    if (first)
                    {
                        first = false;
                        if (outSpec.format != SdlAudioFormat.F32le || outSpec.channels is not (1 or 2))
                            throw new NotSupportedException(
                                $"'{path}': decoder produced {outSpec.format}/{outSpec.channels}ch");
                        channels = outSpec.channels;
                        if (outSpec.freq > 0)
                            rate = outSpec.freq;
                    }

                    int floats = bytes / sizeof(float);
                    for (int i = 0; i < floats; i++)
                        chunks.Add(chunk[i]);
                }
            }
        }

        string name = Path.GetFileNameWithoutExtension(path);
        float[] raw = chunks.ToArray();
        if (channels == 2 && rate == AudioFormat.SampleRate)
            return new PcmClip(name, raw);
        return new PcmClip(name, Resampler.ToStereo48k(raw, channels, rate));
    }
}
