using Brutal.StbApi;

namespace TSP.Render;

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

/// <summary>One authored 8-bit mip level. Supplying these replaces the auto-generated box chain.</summary>
public readonly struct TextureMip(int width, int height, byte[] rgba)
{
    public readonly int Width = width;
    public readonly int Height = height;
    public readonly byte[] Rgba = rgba;
}

/// <summary>One authored floating point mip level, used by the HDR image based lighting chain.</summary>
public readonly struct TextureMipFloat(int width, int height, float[] rgba)
{
    public readonly int Width = width;
    public readonly int Height = height;
    public readonly float[] Rgba = rgba;
}

/// <summary>
///     Decoded pixels plus sampler state, ready for the GPU. The importer produces these from files, and the
///     IBL generator produces its own prefiltered chains.
///     <para>
///         Exactly one of <see cref="Rgba" /> and <see cref="RgbaFloat" /> is set. HDR sources (the procedural
///         sky, irradiance and prefiltered environment) are stored as <see cref="float" /> so values above 1
///         survive; authored images and the BRDF LUT stay 8-bit.
///     </para>
/// </summary>
public readonly struct TextureSource
{
    public readonly string Name;
    public readonly int Width;
    public readonly int Height;

    /// <summary>8-bit RGBA pixels, or null for a floating point source.</summary>
    public readonly byte[]? Rgba;

    /// <summary>Linear floating point RGBA pixels, or null for an 8-bit source.</summary>
    public readonly float[]? RgbaFloat;

    public readonly TextureSampler Sampler;

    /// <summary>True for colour maps (hardware converts on sample), false for data like the BRDF LUT.</summary>
    public readonly bool Srgb;

    /// <summary>Authored 8-bit mip levels beyond level 0, or null to box-filter at upload.</summary>
    public readonly TextureMip[]? Mips;

    /// <summary>Authored floating point mip levels beyond level 0.</summary>
    public readonly TextureMipFloat[]? MipsFloat;

    public TextureSource(
        string name,
        int width,
        int height,
        byte[] rgba,
        TextureSampler sampler,
        bool srgb = true,
        TextureMip[]? mips = null
    )
    {
        Name = name;
        Width = width;
        Height = height;
        Rgba = rgba;
        RgbaFloat = null;
        Sampler = sampler;
        Srgb = srgb;
        Mips = mips;
        MipsFloat = null;
    }

    /// <summary>Creates a linear HDR source. The pixels are already linear; no transfer function is applied.</summary>
    public TextureSource(
        string name,
        int width,
        int height,
        float[] rgbaFloat,
        TextureSampler sampler,
        TextureMipFloat[]? mips = null
    )
    {
        Name = name;
        Width = width;
        Height = height;
        Rgba = null;
        RgbaFloat = rgbaFloat;
        Sampler = sampler;
        Srgb = false;
        Mips = null;
        MipsFloat = mips;
    }

    public bool IsFloat => RgbaFloat is not null;

    public static unsafe TextureSource FromFile(string path, TextureSampler? sampler = null, bool srgb = true)
    {
        using var image = Stb.Load(path, 4);
        if (image.IsNull())
            throw new InvalidOperationException($"Failed to decode image '{path}'");

        var bytes = new byte[image.Width * image.Height * 4];
        new ReadOnlySpan<byte>(image.Data, bytes.Length).CopyTo(bytes);

        return new TextureSource(
            Path.GetFileName(path),
            image.Width,
            image.Height,
            bytes,
            sampler ?? TextureSampler.Default,
            srgb
        );
    }

    /// <summary>Decodes an encoded PNG/JPEG held in memory, which is how glTF stores images.</summary>
    public static unsafe TextureSource FromEncoded(
        string name,
        ReadOnlySpan<byte> encoded,
        TextureSampler? sampler = null,
        bool srgb = true
    )
    {
        using var image = Stb.LoadFromMemory(encoded, 4);
        if (image.IsNull())
            throw new InvalidOperationException($"Failed to decode embedded image '{name}'");

        var bytes = new byte[image.Width * image.Height * 4];
        new ReadOnlySpan<byte>(image.Data, bytes.Length).CopyTo(bytes);

        return new TextureSource(
            name,
            image.Width,
            image.Height,
            bytes,
            sampler ?? TextureSampler.Default,
            srgb
        );
    }
}
