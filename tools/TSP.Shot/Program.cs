using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// 开发工具：截图 / 裁剪 / 放大到 PNG。
//
// 两种输入：
//   1. 屏幕（默认）——CopyFromScreen 抓桌面。
//   2. 文件（--from <路径>）——读帧内截图（--shot 存下来的 BMP）。
//
// 为什么要有第 2 种：外部抓桌面会被息屏、遮挡、窗口漂移毁掉证据，
// 而程序自己读回来的渲染结果才是"它到底画了什么"。
// 但整屏 BMP 有 3.5 MB，直接看会被压缩得看不清摩尔纹，必须能裁剪 + 放大。
//
// 用法：
//   TSP.Shot <输出.png>
//   TSP.Shot <输出.png> <x> <y> <w> <h> [放大倍数]
//   TSP.Shot --from <输入.bmp> <输出.png> [<x> <y> <w> <h> [放大倍数]]
//
// 放大用最近邻（NearestNeighbor）而不是双三次：目检摩尔纹时，
// 插值会把条纹抹平——我们要看的就是原始像素。判读"画歪了"同理。

// ── 两张图求差 ──
//
// 判"改了没有"不能靠肉眼描述：导航球是对称图案，转 35° 和没转在缩略图上很像。
// 但**平均绝对差**也不可靠：画面绝大部分是背景，只有几条 2 px 的线在动，
// 平均值会被稀释到 4/255，看起来"没变"。所以要同时给：
//   · 变化像素占比（|Δ| > 16 / > 48）；
//   · 一张放大 4 倍的差异图 —— 变化发生在哪里一目了然。
if (args[0] == "--diff")
{
    if (args.Length < 3) { Console.Error.WriteLine("用法: TSP.Shot --diff <a> <b> [差异图.png]"); return 1; }

    using var a = new Bitmap(Path.GetFullPath(args[1]));
    using var b = new Bitmap(Path.GetFullPath(args[2]));

    if (a.Width != b.Width || a.Height != b.Height)
    {
        Console.Error.WriteLine($"尺寸不同: {a.Width}x{a.Height} vs {b.Width}x{b.Height}");
        return 2;
    }

    int w = a.Width, h = a.Height;
    var da = a.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    var db = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    var pa = new byte[da.Stride * h];
    var pb = new byte[db.Stride * h];
    Marshal.Copy(da.Scan0, pa, 0, pa.Length);
    Marshal.Copy(db.Scan0, pb, 0, pb.Length);
    a.UnlockBits(da);
    b.UnlockBits(db);

    double Diff(int ax, int ay, int bx, int by)
    {
        int ia = ay * da.Stride + ax * 4;
        int ib = by * db.Stride + bx * 4;
        return (Math.Abs(pa[ia] - pb[ib]) + Math.Abs(pa[ia + 1] - pb[ib + 1]) + Math.Abs(pa[ia + 2] - pb[ib + 2])) / 3.0;
    }

    double sum = 0; double max = 0; long over16 = 0, over48 = 0;
    var diffBmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);

    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            double d = Diff(x, y, x, y);
            sum += d;
            if (d > max) max = d;
            if (d > 16) over16++;
            if (d > 48) over48++;

            byte v = (byte)Math.Clamp(d * 4.0, 0.0, 255.0);
            diffBmp.SetPixel(x, y, Color.FromArgb(255, v, (byte)(v / 2), (byte)Math.Min(255, v * 2)));
        }

    long n = (long)w * h;
    Console.WriteLine($"mean abs diff = {sum / n:F3}   max = {max:F1}");
    Console.WriteLine($"changed pixels  >16: {over16 * 100.0 / n:F2}%   >48: {over48 * 100.0 / n:F2}%");

    if (args.Length >= 4)
    {
        string outPath = Path.GetFullPath(args[3]);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        diffBmp.Save(outPath, ImageFormat.Png);
        Console.WriteLine($"diff image -> {outPath}");
    }

    diffBmp.Dispose();
    return 0;
}

// ── 取点：打印若干像素的 RGB，用来反推着色器里的量 ──
if (args[0] == "--probe")
{
    if (args.Length < 4) { Console.Error.WriteLine("用法: TSP.Shot --probe <图像> <x> <y> [x y ...]"); return 1; }

    using var img = new Bitmap(Path.GetFullPath(args[1]));

    for (int i = 2; i + 1 < args.Length; i += 2)
    {
        int x = int.Parse(args[i]);
        int y = int.Parse(args[i + 1]);
        Color c = img.GetPixel(x, y);
        Console.WriteLine($"({x},{y}) = ({c.R},{c.G},{c.B})");
    }

    return 0;
}

// ── 扫描一行：列出亮线段的位置 ──
if (args[0] == "--scan")
{
    if (args.Length < 3) { Console.Error.WriteLine("用法: TSP.Shot --scan <图像> <y> [阈值=180]"); return 1; }

    using var img = new Bitmap(Path.GetFullPath(args[1]));
    int y = int.Parse(args[2]);
    int threshold = args.Length >= 4 ? int.Parse(args[3]) : 180;

    var runs = new List<(int start, int end)>();
    int runStart = -1;

    for (int x = 0; x < img.Width; x++)
    {
        Color c = img.GetPixel(x, y);
        bool bright = (c.R + c.G + c.B) / 3.0 >= threshold;

        if (bright && runStart < 0) runStart = x;
        if (!bright && runStart >= 0) { runs.Add((runStart, x - 1)); runStart = -1; }
    }
    if (runStart >= 0) runs.Add((runStart, img.Width - 1));

    Console.WriteLine($"{Path.GetFileName(args[1])} y={y} threshold={threshold} runs={runs.Count}");
    foreach (var r in runs) Console.WriteLine($"  {r.start}..{r.end} (center {(r.start + r.end) / 2.0:F1}, width {r.end - r.start + 1})");

    return 0;
}

if (args.Length < 1)
{
    Console.Error.WriteLine("用法: TSP.Shot [--from <输入>] <输出.png> [x y w h [缩放]]");
    Console.Error.WriteLine("      TSP.Shot --analyze <输入.bmp|png>");
    return 1;
}

// ── 量化分析 ──
//
// 目检摩尔纹/硬边不可靠：视觉模型会说"看起来正常"，而人眼在大图上会漏掉 1 px 的线。
// 这里直接算数：
//   · 竖直硬边 —— 逐列平均色的最大跳变（等距圆柱网格的接缝、色块边界会顶到最高）；
//   · 高频能量 —— 8×8 分块内的二阶差分，摩尔纹/条纹会把某一块的分数顶出正常水面；
//   · 周期性 —— 自相关在 2~8 px 上的峰值，规则条纹有明显周期峰，噪声没有。
if (args[0] == "--analyze")
{
    if (args.Length < 2) { Console.Error.WriteLine("用法: TSP.Shot --analyze <图像>"); return 1; }

    using var img = new Bitmap(Path.GetFullPath(args[1]));

    // 可选区域：--analyze <img> <x> <y> <w> <h>
    // 必须能排除 UI 面板：ImGui 的分隔线和文字会把"最强竖直边"全部占掉，
    // 上一轮就是这样把面板边框误判成地形接缝的。
    Rectangle region = args.Length >= 6
        ? new Rectangle(int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), int.Parse(args[5]))
        : new Rectangle(0, 0, img.Width, img.Height);
    region.Intersect(new Rectangle(0, 0, img.Width, img.Height));

    int w = region.Width, h = region.Height;

    var data = img.LockBits(region, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    var pixels = new byte[data.Stride * h];
    Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
    img.UnlockBits(data);

    double Lum(int x, int y)
    {
        int i = y * data.Stride + x * 4;
        return 0.299 * pixels[i + 2] + 0.587 * pixels[i + 1] + 0.114 * pixels[i];
    }

    Console.WriteLine($"image {w}x{h} (region {region.X},{region.Y})");

    // 1) 逐列 / 逐行平均亮度，找最大跳变
    var colMean = new double[w];
    var rowMean = new double[h];

    for (int x = 0; x < w; x++)
    {
        double s = 0;
        for (int y = 0; y < h; y++) s += Lum(x, y);
        colMean[x] = s / h;
    }

    for (int y = 0; y < h; y++)
    {
        double s = 0;
        for (int x = 0; x < w; x++) s += Lum(x, y);
        rowMean[y] = s / w;
    }

    (double dx, int at) BestJump(double[] v)
    {
        double best = 0; int idx = -1;
        for (int i = 1; i < v.Length; i++)
        {
            double d = Math.Abs(v[i] - v[i - 1]);
            if (d > best) { best = d; idx = i; }
        }
        return (best, idx);
    }

    var vj = BestJump(colMean);
    var hj = BestJump(rowMean);
    Console.WriteLine($"strongest vertical edge:   x={vj.at} jump={vj.dx:F2}");
    Console.WriteLine($"strongest horizontal edge: y={hj.at} jump={hj.dx:F2}");

    // 2) 8×8 分块的高频能量（拉普拉斯绝对值均值）
    int bw = 8, bh = 8;
    var blocks = new List<(double energy, int x, int y)>();

    for (int by = 0; by + bh < h; by += bh)
    {
        for (int bx = 0; bx + bw < w; bx += bw)
        {
            double sum = 0;
            for (int y = by + 1; y < by + bh - 1; y++)
            {
                for (int x = bx + 1; x < bx + bw - 1; x++)
                {
                    double lap = 4 * Lum(x, y) - Lum(x - 1, y) - Lum(x + 1, y) - Lum(x, y - 1) - Lum(x, y + 1);
                    sum += Math.Abs(lap);
                }
            }
            blocks.Add((sum / ((bw - 2) * (bh - 2)), bx, by));
        }
    }

    blocks.Sort((a, b) => b.energy.CompareTo(a.energy));
    Console.WriteLine($"blocks={blocks.Count} energy: median={blocks[blocks.Count / 2].energy:F2} max={blocks[0].energy:F2}");
    Console.WriteLine("top noisy blocks (energy, x, y):");
    foreach (var b in blocks.Take(8)) Console.WriteLine($"  {b.energy,7:F2}  {b.x,4} {b.y,4}");

    // 3) 中央区域的自相关：规则条纹会在某个落后有明显峰
    int cx = w / 2, cy = h / 2, rw = Math.Min(200, w / 3), rh = Math.Min(160, h / 4);
    var lag = new double[9];

    for (int d = 1; d <= 8; d++)
    {
        double s = 0; int n = 0;
        for (int y = cy - rh; y < cy + rh; y++)
        {
            for (int x = cx - rw; x < cx + rw - d; x++)
            {
                s += (Lum(x, y) - Lum(x + d, y)) * (Lum(x, y) - Lum(x + d, y));
                n++;
            }
        }
        lag[d] = n > 0 ? s / n : 0;
    }

    Console.WriteLine("horizontal autocorrelation by lag (1..8 px):");
    Console.WriteLine("  " + string.Join("  ", Enumerable.Range(1, 8).Select(d => $"{d}:{lag[d]:F1}")));

    return 0;
}

string? sourcePath = null;
int offset = 0;

if (args[0] == "--from")
{
    if (args.Length < 3)
    {
        Console.Error.WriteLine("用法: TSP.Shot --from <输入> <输出.png> [x y w h [缩放]]");
        return 1;
    }

    sourcePath = args[1];
    offset = 2;
}

string outputPath = Path.GetFullPath(args[offset]);
Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

Bitmap? source = null;

try
{
    if (sourcePath is not null)
    {
        source = new Bitmap(Path.GetFullPath(sourcePath));
    }
    else
    {
        int width = GetSystemMetrics(SM_CXSCREEN);
        int height = GetSystemMetrics(SM_CYSCREEN);

        if (width <= 0 || height <= 0)
        {
            Console.Error.WriteLine($"无法获取屏幕尺寸: {width}x{height}");
            return 2;
        }

        source = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(source);
        graphics.CopyFromScreen(0, 0, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
    }

    Bitmap output = source;
    Bitmap? scaled = null;

    if (args.Length >= offset + 5)
    {
        var rect = new Rectangle(
            int.Parse(args[offset + 1]),
            int.Parse(args[offset + 2]),
            int.Parse(args[offset + 3]),
            int.Parse(args[offset + 4]));

        rect.Intersect(new Rectangle(0, 0, source.Width, source.Height));

        if (rect.Width <= 0 || rect.Height <= 0)
        {
            Console.Error.WriteLine($"裁剪区域落在图像外: {source.Width}x{source.Height}");
            return 3;
        }

        int factor = args.Length >= offset + 6 ? Math.Max(1, int.Parse(args[offset + 5])) : 1;

        scaled = new Bitmap(rect.Width * factor, rect.Height * factor, PixelFormat.Format32bppArgb);

        using (var graphics = Graphics.FromImage(scaled))
        {
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.DrawImage(source, new Rectangle(0, 0, scaled.Width, scaled.Height), rect, GraphicsUnit.Pixel);
        }

        output = scaled;
    }

    output.Save(outputPath, ImageFormat.Png);

    Console.WriteLine($"saved {outputPath} {output.Width}x{output.Height} (from {source.Width}x{source.Height})");
    scaled?.Dispose();

    return 0;
}
finally
{
    source?.Dispose();
}

[DllImport("user32.dll")]
static extern int GetSystemMetrics(int nIndex);

partial class Program
{
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
}
