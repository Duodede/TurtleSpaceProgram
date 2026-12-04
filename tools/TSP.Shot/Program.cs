using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// 开发工具：截取整个主屏幕到 PNG。
// 用途：改完渲染后自动留档、目检画面，别靠"我觉得应该画出来了"。
//
// 用法：dotnet run --project tools/TSP.Shot -- <输出路径.png>

if (args.Length < 1)
{
    Console.Error.WriteLine("用法: TSP.Shot <输出路径.png>");
    return 1;
}

int width = GetSystemMetrics(SM_CXSCREEN);
int height = GetSystemMetrics(SM_CYSCREEN);

if (width <= 0 || height <= 0)
{
    Console.Error.WriteLine($"无法获取屏幕尺寸: {width}x{height}");
    return 2;
}

using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
using (var graphics = Graphics.FromImage(bitmap))
{
    graphics.CopyFromScreen(0, 0, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
}

string path = Path.GetFullPath(args[0]);
Directory.CreateDirectory(Path.GetDirectoryName(path)!);
bitmap.Save(path, ImageFormat.Png);

Console.WriteLine($"saved {path} {width}x{height}");
return 0;

[DllImport("user32.dll")]
static extern int GetSystemMetrics(int nIndex);

partial class Program
{
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
}
