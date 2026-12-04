using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// 开发工具：截取屏幕（可裁剪 + 放大）到 PNG。
// 用途：改完渲染后自动留档、目检画面，别靠"我觉得应该画出来了"。
//
// 用法：
//   dotnet run --project tools/TSP.Shot -- <输出路径.png>
//   dotnet run --project tools/TSP.Shot -- <输出路径.png> <x> <y> <w> <h> [放大倍数]
//
// 放大用最近邻之外的插值都行——这里用 HighQualityBicubic，
// 目的是让面板里的小字号能被看清楚。

if (args.Length < 1)
{
    Console.Error.WriteLine("用法: TSP.Shot <输出路径.png> [x y w h [缩放]]");
    return 1;
}

int width = GetSystemMetrics(SM_CXSCREEN);
int height = GetSystemMetrics(SM_CYSCREEN);

if (width <= 0 || height <= 0)
{
    Console.Error.WriteLine($"无法获取屏幕尺寸: {width}x{height}");
    return 2;
}

using var screen = new Bitmap(width, height, PixelFormat.Format32bppArgb);
using (var graphics = Graphics.FromImage(screen))
{
    graphics.CopyFromScreen(0, 0, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
}

Bitmap output = screen;
Bitmap? scaled = null;

if (args.Length >= 5)
{
    var rect = new Rectangle(
        int.Parse(args[1]),
        int.Parse(args[2]),
        int.Parse(args[3]),
        int.Parse(args[4]));

    rect.Intersect(new Rectangle(0, 0, width, height));

    int factor = args.Length >= 6 ? Math.Max(1, int.Parse(args[5])) : 1;

    scaled = new Bitmap(rect.Width * factor, rect.Height * factor, PixelFormat.Format32bppArgb);

    using (var graphics = Graphics.FromImage(scaled))
    {
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.DrawImage(screen, new Rectangle(0, 0, scaled.Width, scaled.Height), rect, GraphicsUnit.Pixel);
    }

    output = scaled;
}

string path = Path.GetFullPath(args[0]);
Directory.CreateDirectory(Path.GetDirectoryName(path)!);

int outputWidth = output.Width;
int outputHeight = output.Height;

output.Save(path, ImageFormat.Png);

scaled?.Dispose();

Console.WriteLine($"saved {path} {outputWidth}x{outputHeight}");
return 0;

[DllImport("user32.dll")]
static extern int GetSystemMetrics(int nIndex);

partial class Program
{
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
}
