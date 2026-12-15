using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ProjectTurtle.Render;

/// <summary>One reference-density field of a baked plume ladder.</summary>
public sealed class PlumeLadderRung
{
    public float Density;
    public float AmbientDensity;
    public float Length;
    public float HalfWidth;
    public float AxialClustering;
    public int GridX;
    public int GridY;
    public int GridZ;

    /// <summary>Raw RGBA16F volume, (z, y, x) order, eight bytes per cell.</summary>
    public byte[] Volume = [];
}

/// <summary>
///     A baked ladder for one engine: five reference fields solved at fixed ambient pressures, keys with the engine
///     and solver configuration that produced them. Written by <c>tools/PlumeLadder</c>, read here at start-up.
/// </summary>
public sealed class PlumeLadder
{
    public const int FormatVersion = 1;
    private static ReadOnlySpan<byte> Magic => "PTLADDER"u8;

    public ulong Key;
    public int Engine;
    public int Fuel;
    public float ExitRadius;
    public int Steps;
    public readonly List<PlumeLadderRung> Rungs = [];

    /// <summary>Reads only the magic, the version and the key, so a directory scan does not decompress every file.</summary>
    public static bool TryReadKey(string path, out ulong key)
    {
        key = 0;
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.ASCII);
            if (!reader.ReadBytes(8).AsSpan().SequenceEqual(Magic))
                return false;

            if (reader.ReadInt32() != FormatVersion)
                return false;

            key = reader.ReadUInt64();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Reads one file; null when the magic, the version or the record layout does not match.</summary>
    public static PlumeLadder? TryRead(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.ASCII);

            if (!reader.ReadBytes(8).AsSpan().SequenceEqual(Magic))
                return null;

            if (reader.ReadInt32() != FormatVersion)
                return null;

            var ladder = new PlumeLadder
            {
                Key = reader.ReadUInt64(),
                Engine = reader.ReadInt32(),
                Fuel = reader.ReadInt32(),
                ExitRadius = reader.ReadSingle(),
            };

            _ = reader.ReadInt32(); // grid x
            _ = reader.ReadInt32(); // grid y
            _ = reader.ReadInt32(); // grid z
            ladder.Steps = reader.ReadInt32();

            var count = reader.ReadInt32();
            if (count <= 0 || count > 32)
                return null;

            for (var i = 0; i < count; i++)
            {
                var rung = new PlumeLadderRung
                {
                    Density = reader.ReadSingle(),
                    AmbientDensity = reader.ReadSingle(),
                    Length = reader.ReadSingle(),
                    HalfWidth = reader.ReadSingle(),
                    AxialClustering = reader.ReadSingle(),
                    GridX = reader.ReadInt32(),
                    GridY = reader.ReadInt32(),
                    GridZ = reader.ReadInt32(),
                };

                var rawBytes = reader.ReadInt32();
                var compressedBytes = reader.ReadInt32();
                if (rawBytes <= 0 || compressedBytes <= 0)
                    return null;

                var compressed = reader.ReadBytes(compressedBytes);
                if (compressed.Length != compressedBytes)
                    return null;

                rung.Volume = Inflate(compressed, rawBytes);
                if (rung.Volume.LongLength != (long)rung.GridX * rung.GridY * rung.GridZ * 8L)
                    return null;

                ladder.Rungs.Add(rung);
            }

            return ladder;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static byte[] Inflate(byte[] compressed, int rawBytes)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(rawBytes);
        zlib.CopyTo(output);
        return output.ToArray();
    }
}
