namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Minimal PNG encoder: 8-bit RGBA with a stored (uncompressed) zlib stream.  The tool deliberately
///     carries no image library — it must run offline with no package restore — and the previews are written
///     to <c>_scratch/</c>, where a few hundred kilobytes per file cost nothing.  Output is deterministic.
/// </summary>
internal static class PngWriter
{
    /// <summary>Largest payload one stored deflate block can carry.</summary>
    private const int MaximumStoredBlock = 65535;

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>Writes an RGBA image.  <paramref name="rgba" /> is row-major, top row first, four bytes per pixel.</summary>
    public static void Write(string path, int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException($"image size {width}x{height} must be positive");
        }

        int stride = width * 4;
        if (rgba.Length != stride * height)
        {
            throw new InvalidOperationException($"image buffer holds {rgba.Length} bytes, expected {stride * height}");
        }

        // Each scanline is prefixed with filter type 0 ("none"); the stored deflate stream carries them as-is.
        var raw = new byte[(stride + 1) * height];
        for (int y = 0; y < height; y++)
        {
            int destination = y * (stride + 1);
            raw[destination] = 0;
            rgba.Slice(y * stride, stride).CopyTo(raw.AsSpan(destination + 1, stride));
        }

        byte[] compressed = ZlibStore(raw);

        using var stream = new MemoryStream(Signature.Length + 13 + compressed.Length + 32);
        stream.Write(Signature);

        Span<byte> header = stackalloc byte[13];
        WriteBigEndian(header[..4], (uint)width);
        WriteBigEndian(header.Slice(4, 4), (uint)height);
        header[8] = 8; // bit depth
        header[9] = 6; // colour type: truecolour with alpha
        header[10] = 0; // deflate
        header[11] = 0; // adaptive filtering
        header[12] = 0; // no interlace
        WriteChunk(stream, "IHDR", header);

        WriteChunk(stream, "IDAT", compressed);
        WriteChunk(stream, "IEND", ReadOnlySpan<byte>.Empty);

        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(path, stream.ToArray());
    }

    private static byte[] ZlibStore(ReadOnlySpan<byte> raw)
    {
        int blocks = Math.Max(1, (raw.Length + MaximumStoredBlock - 1) / MaximumStoredBlock);
        var output = new byte[2 + (blocks * 5) + raw.Length + 4];

        // CMF 0x78 (deflate, 32K window), FLG 0x01 (no dictionary, fastest level, check bits valid).
        output[0] = 0x78;
        output[1] = 0x01;

        int offset = 2;
        int position = 0;
        for (int block = 0; block < blocks; block++)
        {
            int length = Math.Min(MaximumStoredBlock, raw.Length - position);
            bool last = block == blocks - 1;

            output[offset++] = (byte)(last ? 1 : 0); // BFINAL, BTYPE = 00 (stored)
            output[offset++] = (byte)(length & 0xFF);
            output[offset++] = (byte)((length >> 8) & 0xFF);
            int inverse = ~length & 0xFFFF;
            output[offset++] = (byte)(inverse & 0xFF);
            output[offset++] = (byte)((inverse >> 8) & 0xFF);

            raw.Slice(position, length).CopyTo(output.AsSpan(offset, length));
            offset += length;
            position += length;
        }

        WriteBigEndian(output.AsSpan(offset, 4), Adler32(raw));
        return output;
    }

    private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        WriteBigEndian(length, (uint)data.Length);
        stream.Write(length);

        Span<byte> tag = stackalloc byte[4];
        for (int i = 0; i < 4; i++)
        {
            tag[i] = (byte)type[i];
        }

        stream.Write(tag);
        stream.Write(data);

        uint crc = 0xFFFFFFFFu;
        foreach (byte value in tag)
        {
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        foreach (byte value in data)
        {
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        Span<byte> checksum = stackalloc byte[4];
        WriteBigEndian(checksum, crc ^ 0xFFFFFFFFu);
        stream.Write(checksum);
    }

    private static void WriteBigEndian(Span<byte> destination, uint value)
    {
        destination[0] = (byte)(value >> 24);
        destination[1] = (byte)(value >> 16);
        destination[2] = (byte)(value >> 8);
        destination[3] = (byte)value;
    }

    private static uint Adler32(ReadOnlySpan<byte> data)
    {
        const uint Modulus = 65521;
        uint a = 1;
        uint b = 0;
        foreach (byte value in data)
        {
            a = (a + value) % Modulus;
            b = (b + a) % Modulus;
        }

        return (b << 16) | a;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }
}
