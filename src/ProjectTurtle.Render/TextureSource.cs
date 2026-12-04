using Brutal.StbApi;

namespace ProjectTurtle.Render;

/// <summary>
///     Decoded 8-bit RGBA pixels, ready for the GPU. The importer produces these from files or from images
///     embedded in a glTF buffer, so the renderer never needs to know where pixels came from.
/// </summary>
public readonly struct TextureSource(string name, int width, int height, byte[] rgba)
{
    public readonly string Name = name;
    public readonly int Width = width;
    public readonly int Height = height;
    public readonly byte[] Rgba = rgba;

    public static unsafe TextureSource FromFile(string path)
    {
        using var image = Stb.Load(path, 4);
        if (image.IsNull())
            throw new InvalidOperationException($"Failed to decode image '{path}'");

        var bytes = new byte[image.Width * image.Height * 4];
        new ReadOnlySpan<byte>(image.Data, bytes.Length).CopyTo(bytes);

        return new TextureSource(Path.GetFileName(path), image.Width, image.Height, bytes);
    }

    /// <summary>Decodes an encoded PNG/JPEG held in memory, which is how glTF stores images.</summary>
    public static unsafe TextureSource FromEncoded(string name, ReadOnlySpan<byte> encoded)
    {
        using var image = Stb.LoadFromMemory(encoded, 4);
        if (image.IsNull())
            throw new InvalidOperationException($"Failed to decode embedded image '{name}'");

        var bytes = new byte[image.Width * image.Height * 4];
        new ReadOnlySpan<byte>(image.Data, bytes.Length).CopyTo(bytes);

        return new TextureSource(name, image.Width, image.Height, bytes);
    }
}