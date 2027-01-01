using System.Buffers.Binary;
using System.Text;

namespace TSP.Audio.Output;

/// <summary>Minimal 16-bit PCM stereo WAV writer (offline renders, smoke-test fixtures, --audio-render).</summary>
public static class WavWriter
{
    public static void Write(string path, ReadOnlySpan<float> interleavedStereo, int sampleRate = AudioFormat.SampleRate)
    {
        int channels = AudioFormat.Channels;
        int bytesPerSample = 2;
        int dataBytes = interleavedStereo.Length * bytesPerSample;

        using FileStream stream = File.Create(path);
        using BinaryWriter writer = new(stream);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * bytesPerSample);
        writer.Write((short)(channels * bytesPerSample));
        writer.Write((short)(bytesPerSample * 8));
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);

        byte[] buffer = new byte[4096];
        int used = 0;
        for (int i = 0; i < interleavedStereo.Length; i++)
        {
            float v = Math.Clamp(interleavedStereo[i], -1f, 1f);
            short s = (short)MathF.Round(v * 32767f);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(used, 2), s);
            used += 2;
            if (used >= buffer.Length)
            {
                writer.Write(buffer, 0, used);
                used = 0;
            }
        }

        if (used > 0)
            writer.Write(buffer, 0, used);
    }
}
