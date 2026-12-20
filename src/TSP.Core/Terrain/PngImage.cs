using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace TSP.Core.Terrain;

/// <summary>
/// 最小 PNG 编解码器，只实现"地形数据需要的那部分"。
///
/// 解码支持：灰度 / RGB / 调色板 / 灰度+alpha / RGBA，位深 8 或 16，非隔行。
/// 编码固定为 RGBA8、filter 0（体积不重要，地形图只在生成素材时写一次）。
///
/// 为什么自己写、不引图像库：
///   · Core 必须零包依赖，否则全部单元测试就不能脱离显卡与平台跑；
///   · System.Drawing.Common 只支持 Windows，还会把 GDI+ 拖进来；
///   · 地形只需要"读像素"，不需要缩放、旋转、色彩管理这些真正的图像功能。
///
/// 内部统一输出 RGBA8：16 位**取高字节**（低字节对高度只有 1/65536 的贡献，
/// 存成 float 也是噪声级别），调色板展开成 RGB。这样调用方只面对一种格式。
///
/// 明确不支持（遇到直接抛异常并说明原因，绝不悄悄画错）：
///   · 隔行扫描（Adam7）——地形图没有理由用它，支持它要写七遍重排逻辑；
///   · 位深 1/2/4 的灰度——高度精度不足，用了只会误导。
/// </summary>
public sealed class PngImage
{
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>像素宽度。</summary>
    public int Width { get; }

    /// <summary>像素高度。</summary>
    public int Height { get; }

    /// <summary>RGBA8 像素，行主序（自上而下），长度 = Width × Height × 4。</summary>
    public byte[] Rgba { get; }

    public PngImage(int width, int height, byte[] rgba)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        ArgumentNullException.ThrowIfNull(rgba);

        if (rgba.Length != width * height * 4)
            throw new ArgumentException($"像素数据长度应为 {width * height * 4}，实际 {rgba.Length}。", nameof(rgba));

        Width = width;
        Height = height;
        Rgba = rgba;
    }

    // ─────────────────────────────────────────────────────────
    // 解码
    // ─────────────────────────────────────────────────────────

    public static PngImage Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"读不到 PNG：{path}", exception);
        }

        try
        {
            return Load(bytes);
        }
        catch (InvalidDataException exception)
        {
            // 把文件名补进消息里：调用方拿到的异常必须能直接指出是哪张图坏了。
            throw new InvalidDataException($"{path}：{exception.Message}", exception);
        }
    }

    public static PngImage Load(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);

        if (png.Length < 8 || !png.AsSpan(0, 8).SequenceEqual(Signature))
            throw new InvalidDataException("不是 PNG（签名不匹配）。");

        int width = 0, height = 0, bitDepth = 0, colorType = -1, interlace = 0;
        byte[]? palette = null;
        bool sawHeader = false;

        using var idat = new MemoryStream();

        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            long length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos, 4));
            if (length > int.MaxValue) throw new InvalidDataException("chunk 长度异常。");

            string type = Encoding.ASCII.GetString(png, pos + 4, 4);
            int dataStart = pos + 8;
            int dataLength = (int)length;

            if (dataStart + dataLength + 4 > png.Length)
                throw new InvalidDataException($"chunk {type} 越界（文件被截断）。");

            // CRC 覆盖"类型 + 数据"，不含长度字段。校验它能把"文件被截断/损坏"
            // 变成一条明确的异常，而不是后面解压缩时冒出的莫名报错。
            uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(dataStart + dataLength, 4));
            uint computedCrc = Crc32(png.AsSpan(pos + 4, dataLength + 4));
            if (storedCrc != computedCrc)
                throw new InvalidDataException($"chunk {type} 的 CRC 校验失败（文件损坏）。");

            switch (type)
            {
                case "IHDR":
                    if (dataLength != 13) throw new InvalidDataException("IHDR 长度应为 13。");
                    width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(dataStart, 4));
                    height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(dataStart + 4, 4));
                    bitDepth = png[dataStart + 8];
                    colorType = png[dataStart + 9];
                    interlace = png[dataStart + 12];
                    sawHeader = true;
                    break;

                case "PLTE":
                    palette = png.AsSpan(dataStart, dataLength).ToArray();
                    break;

                case "IDAT":
                    idat.Write(png, dataStart, dataLength);
                    break;

                case "IEND":
                    pos = png.Length;
                    continue;

                default:
                    // 未知 chunk 按 PNG 规范应当跳过；tEXt/iCCP/gAMA 之类不影响像素。
                    break;
            }

            pos = dataStart + dataLength + 4;
        }

        if (!sawHeader) throw new InvalidDataException("缺少 IHDR。");
        if (width <= 0 || height <= 0) throw new InvalidDataException($"尺寸非法：{width}×{height}。");

        if (interlace != 0)
            throw new InvalidDataException("不支持隔行扫描（Adam7）PNG，请导出为非隔行。");

        if (bitDepth != 8 && bitDepth != 16)
            throw new InvalidDataException($"不支持位深 {bitDepth}，请导出 8 位或 16 位。");

        int channels = colorType switch
        {
            0 => 1, // 灰度
            2 => 3, // RGB
            3 => 1, // 调色板索引
            4 => 2, // 灰度 + alpha
            6 => 4, // RGBA
            _ => throw new InvalidDataException($"不支持的颜色类型 {colorType}。"),
        };

        if (colorType == 3 && palette is null)
            throw new InvalidDataException("调色板图缺少 PLTE。");

        if (idat.Length == 0) throw new InvalidDataException("缺少 IDAT（没有像素数据）。");

        int bitsPerPixel = channels * bitDepth;
        int rowBytes = (width * bitsPerPixel + 7) / 8;
        int expected = (rowBytes + 1) * height;

        byte[] raw = Inflate(idat.ToArray(), expected);

        // 每行前面有一个 filter 字节，必须逐行还原后才能取像素。
        byte[] pixels = Unfilter(raw, width, height, rowBytes, Math.Max(1, bitsPerPixel / 8));

        return new PngImage(width, height, ToRgba(pixels, width, height, rowBytes, channels, bitDepth, colorType, palette));
    }

    /// <summary>解压 IDAT 数据。PNG 的 IDAT 是 zlib 包装，正好对上 ZLibStream。</summary>
    private static byte[] Inflate(byte[] compressed, int expected)
    {
        var result = new byte[expected];

        using var input = new MemoryStream(compressed);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);

        int read = 0;
        while (read < expected)
        {
            int n = zlib.Read(result, read, expected - read);
            if (n <= 0) break;
            read += n;
        }

        if (read != expected)
            throw new InvalidDataException($"像素数据不足：期望 {expected} 字节，解出 {read} 字节。");

        return result;
    }

    /// <summary>逐行反 filter。五种类型按 PNG 规范实现，Paeth 是其中最常用的。</summary>
    private static byte[] Unfilter(byte[] raw, int width, int height, int rowBytes, int bytesPerPixel)
    {
        var pixels = new byte[rowBytes * height];

        for (int y = 0; y < height; y++)
        {
            int src = y * (rowBytes + 1);
            byte filter = raw[src];
            int dst = y * rowBytes;

            for (int x = 0; x < rowBytes; x++)
            {
                int value = raw[src + 1 + x];

                int left = x >= bytesPerPixel ? pixels[dst + x - bytesPerPixel] : 0;
                int up = y > 0 ? pixels[dst - rowBytes + x] : 0;
                int upLeft = (y > 0 && x >= bytesPerPixel) ? pixels[dst - rowBytes + x - bytesPerPixel] : 0;

                value += filter switch
                {
                    0 => 0,
                    1 => left,
                    2 => up,
                    3 => (left + up) >> 1,
                    4 => Paeth(left, up, upLeft),
                    _ => throw new InvalidDataException($"第 {y} 行的 filter 类型非法：{filter}。"),
                };

                pixels[dst + x] = (byte)(value & 0xFF);
            }
        }

        return pixels;
    }

    /// <summary>Paeth 预测器：取最接近 a+b−c 的邻居。</summary>
    private static int Paeth(int left, int up, int upLeft)
    {
        int estimate = left + up - upLeft;
        int distanceLeft = Math.Abs(estimate - left);
        int distanceUp = Math.Abs(estimate - up);
        int distanceUpLeft = Math.Abs(estimate - upLeft);

        if (distanceLeft <= distanceUp && distanceLeft <= distanceUpLeft) return left;
        return distanceUp <= distanceUpLeft ? up : upLeft;
    }

    /// <summary>把原始像素展开成统一的 RGBA8。</summary>
    private static byte[] ToRgba(byte[] pixels, int width, int height, int rowBytes, int channels, int bitDepth, int colorType, byte[]? palette)
    {
        var rgba = new byte[width * height * 4];
        int step = bitDepth / 8;

        for (int y = 0; y < height; y++)
        {
            int rowStart = y * rowBytes;

            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;

                // 取第 channel 个分量。16 位取高字节：低位对高度只有 1/65536 的贡献。
                // 注意不能写成捕获 pixel 的局部函数——ReadOnlySpan 是 ref struct，
                // 不允许被 lambda 或局部函数捕获（CS8175）。
                int pixelStart = rowStart + x * channels * step;
                byte Sample(int channel) => pixels[pixelStart + channel * step];

                switch (colorType)
                {
                    case 0: // 灰度
                    {
                        byte gray = Sample(0);
                        rgba[o] = gray;
                        rgba[o + 1] = gray;
                        rgba[o + 2] = gray;
                        rgba[o + 3] = 255;
                        break;
                    }

                    case 4: // 灰度 + alpha
                    {
                        byte gray = Sample(0);
                        rgba[o] = gray;
                        rgba[o + 1] = gray;
                        rgba[o + 2] = gray;
                        rgba[o + 3] = Sample(1);
                        break;
                    }

                    case 2: // RGB
                    {
                        rgba[o] = Sample(0);
                        rgba[o + 1] = Sample(1);
                        rgba[o + 2] = Sample(2);
                        rgba[o + 3] = 255;
                        break;
                    }

                    case 6: // RGBA
                    {
                        rgba[o] = Sample(0);
                        rgba[o + 1] = Sample(1);
                        rgba[o + 2] = Sample(2);
                        rgba[o + 3] = Sample(3);
                        break;
                    }

                    case 3: // 调色板索引
                    {
                        int index = Sample(0);
                        int entry = index * 3;

                        if (palette is null || entry + 2 >= palette.Length)
                            throw new InvalidDataException($"调色板索引越界：{index}。");

                        rgba[o] = palette[entry];
                        rgba[o + 1] = palette[entry + 1];
                        rgba[o + 2] = palette[entry + 2];
                        rgba[o + 3] = 255;
                        break;
                    }
                }
            }
        }

        return rgba;
    }

    // ─────────────────────────────────────────────────────────
    // 采样
    // ─────────────────────────────────────────────────────────

    /// <summary>
    /// 双线性采样，输出 0..1 的浮点颜色。
    /// <paramref name="u"/> **环绕**（经度方向：u = 1 与 u = 0 是同一条经线），
    /// <paramref name="v"/> 夹紧（纬度方向：越过极点没有意义）。
    /// </summary>
    public void SampleBilinear(float u, float v, out float r, out float g, out float b)
    {
        float fx = u * Width - 0.5f;
        float fy = v * Height - 0.5f;

        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        float tx = fx - x0;
        float ty = fy - y0;

        int x1 = WrapX(x0 + 1);
        x0 = WrapX(x0);

        int y1 = Clamp(y0 + 1, 0, Height - 1);
        y0 = Clamp(y0, 0, Height - 1);

        LerpChannel(x0, y0, x1, y1, tx, ty, 0, out r);
        LerpChannel(x0, y0, x1, y1, tx, ty, 1, out g);
        LerpChannel(x0, y0, x1, y1, tx, ty, 2, out b);
    }

    private void LerpChannel(int x0, int y0, int x1, int y1, float tx, float ty, int channel, out float value)
    {
        float v00 = Rgba[(y0 * Width + x0) * 4 + channel] / 255f;
        float v10 = Rgba[(y0 * Width + x1) * 4 + channel] / 255f;
        float v01 = Rgba[(y1 * Width + x0) * 4 + channel] / 255f;
        float v11 = Rgba[(y1 * Width + x1) * 4 + channel] / 255f;

        value = (v00 * (1f - tx) + v10 * tx) * (1f - ty) + (v01 * (1f - tx) + v11 * tx) * ty;
    }

    /// <summary>
    /// 双线性采样的灰度（0..1）。三通道取平均——灰度图的三个通道本来就相同，
    /// 彩色图取平均等价于用亮度做高度，是"拿彩色贴图当高度图"时最合理的行为。
    /// </summary>
    public float SampleGray(float u, float v)
    {
        SampleBilinear(u, v, out float r, out float g, out float b);
        return (r + g + b) / 3f;
    }

    // ─────────────────────────────────────────────────────────
    // 带足迹的灰度采样（高度图 LOD 预滤波）
    // ─────────────────────────────────────────────────────────

    // 单通道盒式金字塔（2× 逐级平均，X 环绕、Y 夹紧）。第 0 级不存，直接用 SampleGray。
    private byte[][]? _grayMips;
    private readonly object _grayMipLock = new();

    /// <summary>
    /// 按足迹宽度预滤波后的灰度（0..1）。<paramref name="footprintTexels"/> 是一个采样点在源图里的
    /// 覆盖宽度（texel 数）：0..1 等价于原来的双线性点采样；越大越接近该尺度上的区域平均。
    /// 相邻级之间线性混合，所以顶点间距变化时高度不会跳档。
    /// <para>
    /// 为什么要它：高度图一像素在母星上约 4.5 km，而远处地形 patch 的顶点间距可达几十公里。
    /// 按顶点直接点采样会把这几十公里内的山峰随机采成"有的顶点高 15 km、相邻的低 0 km"——
    /// 星球边缘和山脉轮廓因此变成随机锯齿。先用与顶点间距同尺度的区域平均把高频削掉，粗网格才平滑。
    /// </para>
    /// </summary>
    public float SampleGrayFiltered(float u, float v, float footprintTexels)
    {
        float level = MathF.Log2(MathF.Max(footprintTexels, 1.0f));
        if (level <= 1.0e-4f)
            return SampleGray(u, v);

        byte[][] mips = EnsureGrayMips();
        int maxLevel = mips.Length;

        float clamped = MathF.Min(level, maxLevel);
        int lo = (int)MathF.Floor(clamped);
        int hi = Math.Min(lo + 1, maxLevel);
        float t = clamped - lo;

        float a = lo == 0 ? SampleGray(u, v) : SampleGrayLevel(mips[lo - 1], GrayMipSize(lo), u, v);
        if (hi == lo)
            return a;

        float b = SampleGrayLevel(mips[hi - 1], GrayMipSize(hi), u, v);
        return a + ((b - a) * t);
    }

    /// <summary>第 <paramref name="level"/> 级（≥1）单通道灰度金字塔；首次调用时构建。</summary>
    private byte[][] EnsureGrayMips()
    {
        byte[][]? ready = _grayMips;
        if (ready is not null)
            return ready;

        lock (_grayMipLock)
        {
            if (_grayMips is not null)
                return _grayMips;

            int levels = 0;
            for (int w = Width, h = Height; w > 1 || h > 1;)
            {
                w = Math.Max(1, w / 2);
                h = Math.Max(1, h / 2);
                levels++;
            }

            var mips = new byte[levels][];

            for (int level = 1; level <= levels; level++)
            {
                (int srcW, int srcH) = GrayMipSize(level - 1);
                (int dstW, int dstH) = GrayMipSize(level);
                byte[]? previous = level > 1 ? mips[level - 2] : null;
                var target = new byte[dstW * dstH];

                for (int y = 0; y < dstH; y++)
                {
                    int y0 = Math.Min(y * 2, srcH - 1);
                    int y1 = Math.Min((y * 2) + 1, srcH - 1);

                    for (int x = 0; x < dstW; x++)
                    {
                        int x0 = (x * 2) % srcW;
                        int x1 = ((x * 2) + 1) % srcW;

                        if (previous is not null)
                        {
                            int sum = previous[(y0 * srcW) + x0] + previous[(y0 * srcW) + x1]
                                + previous[(y1 * srcW) + x0] + previous[(y1 * srcW) + x1];
                            target[(y * dstW) + x] = (byte)((sum + 2) / 4);
                        }
                        else
                        {
                            int sum = GrayTexel(x0, y0) + GrayTexel(x1, y0) + GrayTexel(x0, y1) + GrayTexel(x1, y1);
                            target[(y * dstW) + x] = (byte)((sum + 6) / 12);
                        }
                    }
                }

                mips[level - 1] = target;
            }

            _grayMips = mips;
            return mips;
        }
    }

    /// <summary>源图某 texel 的灰度（0..765，四次平均前用整数累加）。</summary>
    private int GrayTexel(int x, int y)
    {
        int offset = ((y * Width) + x) * 4;
        return Rgba[offset] + Rgba[offset + 1] + Rgba[offset + 2];
    }

    private (int Width, int Height) GrayMipSize(int level)
    {
        int w = Width;
        int h = Height;
        for (int i = 0; i < level; i++)
        {
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
        }

        return (w, h);
    }

    private static float SampleGrayLevel(byte[] data, (int Width, int Height) size, float u, float v)
    {
        int w = size.Width;
        int h = size.Height;
        float fx = (u * w) - 0.5f;
        float fy = (v * h) - 0.5f;
        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        float tx = fx - x0;
        float ty = fy - y0;

        int x1 = x0 + 1;
        int y1 = y0 + 1;

        x0 = ((x0 % w) + w) % w;
        x1 = ((x1 % w) + w) % w;
        y0 = Clamp(y0, 0, h - 1);
        y1 = Clamp(y1, 0, h - 1);

        float top = (data[(y0 * w) + x0] * (1f - tx)) + (data[(y0 * w) + x1] * tx);
        float bottom = (data[(y1 * w) + x0] * (1f - tx)) + (data[(y1 * w) + x1] * tx);
        return ((top * (1f - ty)) + (bottom * ty)) / 255f;
    }

    private int WrapX(int x)
    {
        int wrapped = x % Width;
        return wrapped < 0 ? wrapped + Width : wrapped;
    }

    private static int Clamp(int value, int min, int max) => value < min ? min : (value > max ? max : value);

    // ─────────────────────────────────────────────────────────
    // 编码
    // ─────────────────────────────────────────────────────────

    /// <summary>写成 RGBA8 PNG。用于生成默认地形素材与测试往返。</summary>
    public void Save(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        using FileStream file = File.Create(path);
        file.Write(Signature);

        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], Height);
        header[8] = 8;  // 位深
        header[9] = 6;  // RGBA
        header[10] = 0; // 压缩方式：仅 deflate
        header[11] = 0; // filter 方式：仅自适应
        header[12] = 0; // 非隔行
        WriteChunk(file, "IHDR", header);

        // 未压缩的扫描线：每行一个 filter 字节（0 = None）加原始像素。
        // 用 filter 0 是因为体积无所谓——这些图只在生成素材时写一次，
        // 而带 filter 的编码器要实现五种预测器，出错时很难查。
        int rowBytes = Width * 4;
        var scanlines = new byte[(rowBytes + 1) * Height];

        for (int y = 0; y < Height; y++)
        {
            int dst = y * (rowBytes + 1);
            scanlines[dst] = 0;
            Buffer.BlockCopy(Rgba, y * rowBytes, scanlines, dst + 1, rowBytes);
        }

        byte[] compressed;
        using (var memory = new MemoryStream())
        {
            using (var zlib = new ZLibStream(memory, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(scanlines);

            compressed = memory.ToArray();
        }

        WriteChunk(file, "IDAT", compressed);
        WriteChunk(file, "IEND", ReadOnlySpan<byte>.Empty);
    }

    private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);

        Span<byte> typeBytes = stackalloc byte[4];
        Encoding.ASCII.GetBytes(type, typeBytes);
        stream.Write(typeBytes);

        stream.Write(data);

        uint crc = 0xFFFF_FFFFu;
        crc = Crc32Update(crc, typeBytes);
        crc = Crc32Update(crc, data);

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc ^ 0xFFFF_FFFFu);
        stream.Write(crcBytes);
    }

    // ─────────────────────────────────────────────────────────
    // CRC32（PNG 用的是标准多项式 0xEDB88320，初值全 1，结果取反）
    // ─────────────────────────────────────────────────────────

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];

        for (uint i = 0; i < 256; i++)
        {
            uint value = i;

            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB8_8320u ^ (value >> 1) : value >> 1;

            table[i] = value;
        }

        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> data) => Crc32Update(0xFFFF_FFFFu, data) ^ 0xFFFF_FFFFu;

    private static uint Crc32Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);

        return crc;
    }
}
