using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace TSP.Viewer;

/// <summary>
/// 落盘日志。
///
/// 存在的唯一理由：窗口崩溃时 cmd 会跟着消失，控制台里的堆栈等于没写。
/// 这个类把每一行都立刻刷进文件，并且额外维护一个
/// <c>logs/last-stage.txt</c>——记录"最后执行到哪一步"。
///
/// 为什么需要 last-stage：托管异常能被 try/catch 抓住并写进日志，
/// 但原生崩溃（Vulkan 驱动、ImGui 内部越界、访问违例）绕不过任何托管钩子，
/// 进程会直接消失。那时唯一能拿到的证据就是 last-stage 里那一行：
/// 它告诉你崩在"提交 GPU"还是"画导航球"。
///
/// 写入策略：每行 flush（崩溃时不能丢最后一行）；breadcrumb 只在阶段变化时写，
/// 所以稳态下每帧零 IO。
/// </summary>
internal static class Log
{
    private const int KeepLogFiles = 20;

    /// <summary>阶段文件的最小写入间隔。稳态下每帧 8 次阶段变化，不能每次都落盘。</summary>
    private static readonly TimeSpan StageThrottle = TimeSpan.FromMilliseconds(50);

    private static readonly object Gate = new();
    private static StreamWriter? _writer;
    private static string _stagePath = string.Empty;
    private static string _lastStage = string.Empty;
    private static DateTime _lastStageWrite = DateTime.MinValue;

    /// <summary>最近一次记录的阶段名。帧内 catch 用它说明"崩在哪一步之前"。</summary>
    public static string LastStage => _lastStage;

    /// <summary>当前日志文件的完整路径。启动后立即可用。</summary>
    public static string FilePath { get; private set; } = string.Empty;

    /// <summary>日志目录。</summary>
    public static string Directory { get; private set; } = string.Empty;

    /// <summary>
    /// 打开日志。必须在做任何可能崩溃的事之前调用（GLFW 初始化之前）。
    /// 失败时退化为纯控制台输出——日志写不了不该让程序起不来。
    /// </summary>
    public static void Open(string[] args)
    {
        try
        {
            Directory = ResolveLogDirectory();
            System.IO.Directory.CreateDirectory(Directory);

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            FilePath = Path.Combine(Directory, $"viewer-{stamp}.log");
            _stagePath = Path.Combine(Directory, "last-stage.txt");

            var stream = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true,
            };

            Prune();

            Info("──────────────────────────────────────────────");
            Info($"TSP Viewer  pid={Environment.ProcessId}");
            Info($"args        {string.Join(' ', args)}");
            Info($"log         {FilePath}");
            Info($"baseDir     {AppContext.BaseDirectory}");
            Info($"os          {Environment.OSVersion}");
            Info($"framework   {Environment.Version}");
            Info("──────────────────────────────────────────────");
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[log] 无法打开日志文件：{exception.Message}");
            _writer = null;
        }
    }

    public static void Info(string message) => Write("info", message, Console.Out);

    public static void Warn(string message) => Write("warn", message, Console.Out);

    public static void Error(string message) => Write("ERROR", message, Console.Error);

    /// <summary>
    /// 记录"当前执行到哪个阶段"。
    ///
    /// 只写 <c>last-stage.txt</c>，不进主日志：阶段每帧都要变 8 次，
    /// 全写进主日志会把磁盘写爆（实测 16 秒 559 KB）。
    /// 节流到 50 ms 一次，代价是原生崩溃时这一行最多"落后一帧"，
    /// 换来的是稳态下几乎没有 IO。
    /// </summary>
    public static void Stage(string stage)
    {
        _lastStage = stage;

        var now = DateTime.UtcNow;
        if (now - _lastStageWrite < StageThrottle) return;
        _lastStageWrite = now;

        try
        {
            // 独立的小文件：即使主日志在崩溃瞬间没刷完，这一行也已经落盘。
            File.WriteAllText(
                _stagePath,
                $"{DateTime.Now:HH:mm:ss.fff}  {stage}\n{FilePath}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // breadcrumb 写失败不值得让程序崩
        }
    }

    /// <summary>关闭日志。正常退出时调用。</summary>
    public static void Close()
    {
        lock (Gate)
        {
            try
            {
                _writer?.WriteLine($"{Stamp()} info  ── viewer exited normally ──");
                _writer?.Flush();
                _writer?.Dispose();
            }
            catch
            {
                // 关闭失败无所谓
            }

            _writer = null;
        }
    }

    private static void Write(string level, string message, TextWriter console)
    {
        string line = $"{Stamp()} {level,-5} {message}";

        lock (Gate)
        {
            try
            {
                _writer?.WriteLine(line);
            }
            catch
            {
                // 日志写不进去时至少保证控制台还有输出
            }
        }

        try
        {
            console.WriteLine(line);
        }
        catch
        {
            // 控制台已经关掉了（cmd 退出）时忽略
        }
    }

    private static string Stamp() =>
        DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>
    /// 日志目录优先放在仓库根的 <c>logs/</c>，这样用户好找；
    /// 找不到仓库根（发布后的独立目录）就退回可执行文件旁边。
    /// </summary>
    private static string ResolveLogDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        for (int depth = 0; depth < 8 && dir is not null; depth++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TSP.slnx")))
                return Path.Combine(dir.FullName, "logs");

            dir = dir.Parent;
        }

        return Path.Combine(AppContext.BaseDirectory, "logs");
    }

    /// <summary>只保留最近若干份日志，避免把磁盘塞满。</summary>
    private static void Prune()
    {
        try
        {
            List<FileInfo> files = System.IO.Directory
                .EnumerateFiles(Directory, "viewer-*.log")
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToList();

            foreach (FileInfo stale in files.Skip(KeepLogFiles))
                stale.Delete();
        }
        catch
        {
            // 清理失败不影响运行
        }
    }
}
