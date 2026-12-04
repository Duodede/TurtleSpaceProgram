using Brutal.StbApi;

namespace ProjectTurtle.Render;

/// <summary>How a texture behaves outside the 0..1 range.</summary>
public enum TextureWrap
{
    Repeat,
    MirroredRepeat,
    ClampToEdge,
}

/// <summary>Minification/magnification/mip filtering for a texture.</summary>
public enum TextureFilter
{
    Nearest,
    Linear,
}

/// <summary>Sampler state that travels with the pixels, so glTF's per-texture settings survive import.</summary>
public readonly struct TextureSampler(
    TextureWrap wrapU,
    TextureWrap wrapV,
    TextureFilter minFilter,
    TextureFilter magFilter,
    TextureFilter mipFilter
)
{
    public readonly TextureWrap WrapU = wrapU;
    public readonly TextureWrap WrapV = wrapV;
    public readonly TextureFilter MinFilter = minFilter;
    public readonly TextureFilter MagFilter = magFilter;
    public readonly TextureFilter MipFilter = mipFilter;

    public static TextureSampler Default { get; } = new(
        TextureWrap.Repeat,
        TextureWrap.Repeat,
        TextureFilter.Linear,
        TextureFilter.Linear,
        TextureFilter.Linear
    );

    public static TextureSampler Clamped { get; } = new(
        TextureWrap.ClampToEdge,
        TextureWrap.ClampToEdge,
        TextureFilter.Linear,
        TextureFilter.Linear,
        TextureFilter.Linear
    );

    /// <summary>Equirectangular maps: wrap around the seam in U, clamp at the poles in V.</summary>
    public static TextureSampler Equirectangular { get; } = new(
        TextureWrap.Repeat,
        TextureWrap.ClampToEdge,
        TextureFilter.Linear,
        TextureFilter.Linear,
        TextureFilter.Linear
    );
}

/// <summary>One authored mip level. Supplying these replaces the auto-generated box chain.</summary>
public readonly struct TextureMip(int width, int height, byte[] rgba)
{
    public readonly int Width = width;
    public readonly int Height = height;
    public readonly byte[] Rgba = rgba;
}

/// <summary>
///     Decoded 8-bit RGBA pixels plus sampler state, ready for the GPU. The importer produces these from
///     files or embedded glTF images; the IBL generator produces its own prefiltered chains.
/// </summary>
public readonly struct TextureSource(
    string name,
    int width,
    int height,
    byte[] rgba,
    TextureSampler sampler,
    bool srgb = true,
    TextureMip[]? mips = null
)
{
    public readonly string Name = name;
    public readonly int Width = width;
    public readonly int Height = height;
    public readonly byte[] Rgba = rgba;
    public readonly TextureSampler Sampler = sampler;

    /// <summary>True for colour maps (hardware converts on sample), false for data like the BRDF LUT.</summary>
    public readonly bool Srgb = srgb;

    /// <summary>Authored mip levels beyond level 0, or null to box-filter at upload.</summary>
    public readonly TextureMip[]? Mips = mips;

    public static unsafe TextureSource FromFile(string path, TextureSampler? sampler = null)
    {
        using var image = Stb.Load(path, 4);
        if (image.IsNull())
            throw new InvalidOperationException($"Failed to decode image '{path}'");

        var bytes = new byte[image.Width * image.Height * 4];
        new ReadOnlySpan<byte>(image.Data, bytes.Length).CopyTo(bytes);

        return new TextureSource(Path.GetFileName(path), image.Width, image.Height, bytes, sampler ?? TextureSampler.Default);
    }

    /// <summary>Decodes an encoded PNG/JPEG held in memory, which is how glTF stores images.</summary>
    public static unsafe TextureSource FromEncoded(
        string name,
        ReadOnlySpan<byte> encoded,
        TextureSampler? sampler = null
    )
    {
        using var image = Stb.LoadFromMemory(encoded, 4);
        if (image.IsNull())
            throw new InvalidOperationException($"Failed to decode embedded image '{name}'");

        var bytes = new byte[image.Width * image.Height * 4];
        new ReadOnlySpan<byte>(image.Data, bytes.Length).CopyTo(bytes);

        return new TextureSource(name, image.Width, image.Height, bytes, sampler ?? TextureSampler.Default);
    }
}