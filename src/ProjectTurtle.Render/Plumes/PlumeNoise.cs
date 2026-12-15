namespace ProjectTurtle.Render;

/// <summary>
///     Tileable noise for plume turbulence. Four channels carry the same lattice at different frequencies, so the
///     volume shader can combine two octaves with two texture fetches instead of a stack of hashes: the old
///     implementation evaluated about a hundred and twenty hashes per sample and the generated field still had no
///     large-scale structure, only grain.
///     <para>
///         Deterministic: the lattice is filled from a fixed xorshift sequence, so the texture is identical on
///         every run and every machine.
///     </para>
/// </summary>
public static class PlumeNoise
{
    /// <summary>Edge length of the texture, in texels.</summary>
    public const int Size = 256;

    /// <summary>Lattice frequency of each channel.</summary>
    private static readonly int[] Frequencies = [4, 8, 16, 32];

    private static byte[]? _cached;

    /// <summary>RGBA8 tileable noise, four octaves in four channels.</summary>
    public static byte[] Tiles()
    {
        if (_cached is not null)
            return _cached;

        var pixels = new byte[Size * Size * 4];
        var state = 0x9E3779B9u;

        for (var channel = 0; channel < 4; channel++)
        {
            var frequency = Frequencies[channel];
            var lattice = new float[frequency * frequency];
            for (var i = 0; i < lattice.Length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                lattice[i] = (state & 0xFFFFFF) / (float)0x1000000;
            }

            for (var y = 0; y < Size; y++)
            {
                var v = y * frequency / (float)Size;
                var v0 = (int)v;
                var fv = Smooth(v - v0);
                var v1 = (v0 + 1) % frequency;

                for (var x = 0; x < Size; x++)
                {
                    var u = x * frequency / (float)Size;
                    var u0 = (int)u;
                    var fu = Smooth(u - u0);
                    var u1 = (u0 + 1) % frequency;

                    var a = lattice[(v0 * frequency) + u0];
                    var b = lattice[(v0 * frequency) + u1];
                    var c = lattice[(v1 * frequency) + u0];
                    var d = lattice[(v1 * frequency) + u1];

                    var top = a + ((b - a) * fu);
                    var bottom = c + ((d - c) * fu);
                    var value = top + ((bottom - top) * fv);

                    pixels[((y * Size) + x) * 4 + channel] = (byte)(Math.Clamp(value, 0.0f, 1.0f) * 255.0f);
                }
            }
        }

        _cached = pixels;
        return pixels;
    }

    /// <summary>Smoothstep easing of the lattice interpolation, so the tiles stay free of visible cell edges.</summary>
    private static float Smooth(float t) => t * t * (3.0f - (2.0f * t));
}
