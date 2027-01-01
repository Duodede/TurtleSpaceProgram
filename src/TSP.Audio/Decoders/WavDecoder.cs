using System.Buffers.Binary;
using System.Text;

namespace TSP.Audio.Decoders;

/// <summary>
///     Managed RIFF/WAVE decoder (PCM 8/16/24/32-bit and IEEE float 32/64-bit, mono or stereo). No native
///     dependency, so the headless smoke tests can exercise the whole load path anywhere.
/// </summary>
public static class WavDecoder
{
    public static PcmClip Decode(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        return Decode(bytes, Path.GetFileNameWithoutExtension(path));
    }

    public static PcmClip Decode(byte[] data, string name)
    {
        if (data.Length < 12 || !Tag(data, 0, "RIFF") || !Tag(data, 8, "WAVE"))
            throw new InvalidDataException($"'{name}': not a RIFF/WAVE file");

        int formatTag = 0, channels = 0, sampleRate = 0, bitsPerSample = 0, blockAlign = 0;
        int dataOffset = -1, dataLength = 0;
        bool haveFormat = false;

        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            string id = Encoding.ASCII.GetString(data, pos, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4, 4));
            int body = pos + 8;
            if (size < 0 || body + size > data.Length)
            {
                if (id == "data")
                    size = data.Length - body;
                else
                    break;
            }

            if (id == "fmt ")
            {
                if (size < 16)
                    throw new InvalidDataException($"'{name}': fmt chunk too small");
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(body, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(body + 2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(body + 4, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(body + 12, 2));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(body + 14, 2));
                if (formatTag == 0xFFFE && size >= 40)
                {
                    // WAVE_FORMAT_EXTENSIBLE: the real format tag sits in the GUID's first two bytes.
                    formatTag = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(body + 24, 2));
                }

                haveFormat = true;
            }
            else if (id == "data")
            {
                dataOffset = body;
                dataLength = size;
                break;
            }

            pos = body + size + (size & 1);
        }

        if (!haveFormat || dataOffset < 0)
            throw new InvalidDataException($"'{name}': missing fmt or data chunk");
        if (channels is not (1 or 2))
            throw new NotSupportedException($"'{name}': {channels} channels (only mono/stereo)");
        if (sampleRate <= 0)
            throw new InvalidDataException($"'{name}': invalid sample rate {sampleRate}");
        if (blockAlign <= 0)
            blockAlign = channels * (bitsPerSample / 8);

        bool pcm = formatTag == 1;
        bool ieeeFloat = formatTag == 3 || formatTag == 0x0003 /* 32-bit float alias */;
        if (!pcm && !ieeeFloat)
            throw new NotSupportedException($"'{name}': unsupported WAV format tag 0x{formatTag:X4}");

        int bytesPerSample = bitsPerSample / 8;
        if (blockAlign <= 0 || bytesPerSample <= 0)
            throw new InvalidDataException($"'{name}': invalid block layout");
        int frames = dataLength / blockAlign;
        float[] samples = new float[frames * channels];
        ReadOnlySpan<byte> span = data.AsSpan(dataOffset, frames * blockAlign);

        for (int i = 0; i < samples.Length; i++)
        {
            ReadOnlySpan<byte> s = span.Slice(i * bytesPerSample, bytesPerSample);
            float value;
            if (ieeeFloat)
            {
                value = bitsPerSample switch
                {
                    32 => BinaryPrimitives.ReadSingleLittleEndian(s),
                    64 => (float)BinaryPrimitives.ReadDoubleLittleEndian(s),
                    _ => throw new NotSupportedException($"'{name}': {bitsPerSample}-bit float WAV"),
                };
            }
            else
            {
                value = bitsPerSample switch
                {
                    8 => (s[0] - 128) / 128f,
                    16 => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
                    24 => ((s[0] | (s[1] << 8) | ((sbyte)s[2] << 16))) / 8388608f,
                    32 => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
                    _ => throw new NotSupportedException($"'{name}': {bitsPerSample}-bit PCM WAV"),
                };
            }

            samples[i] = value;
        }

        float[] stereo = Resampler.ToStereo48k(samples, channels, sampleRate);
        return new PcmClip(name, stereo);
    }

    private static bool Tag(byte[] data, int offset, string tag) =>
        data[offset] == tag[0] && data[offset + 1] == tag[1] && data[offset + 2] == tag[2] && data[offset + 3] == tag[3];
}
