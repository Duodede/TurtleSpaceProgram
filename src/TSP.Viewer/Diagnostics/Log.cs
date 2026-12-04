using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace TSP.Viewer;

/// <summary>
/// 落盘日志 + 崩溃现场记录。
///
/// 存在的唯一理由：窗口崩溃时 cmd 会跟着消失，控制台里的堆栈等于没写。
///
/// 三条通道：
///  1. <c>logs/viewer-&lt;时间戳&gt;.log</c> —— 主日志，每行立刻 flush。
///  2. <c>logs/last-stage.txt</c> —— "最后执行到哪一步"，**帧级精确**。
///  3. <c>logs/crash.txt</c> —— 原生崩溃记录（异常码 / 出错地址 / 所在模块）。
///
/// 为什么需要 2 和 3：托管异常能被 try/catch 抓住写进主日志，但
/// 原生崩溃（Vulkan 驱动、ImGui 内部越界）与 StackOverflow 绕不过任何托管钩子，
/// 进程会直接消失。那时 2 能区分"崩在提交 GPU"还是"崩在画导航球"，
/// 3 能区分"访问违例在 vulkan-1.dll"还是"栈溢出"。
///
/// 性能：阶段记录每帧要写 8~10 次，所以用固定长度的覆盖写（offset 0）
/// 且不做 flush —— 进程死掉时数据已经在内核缓冲里，不会丢。
/// 主日志只有低频事件，稳态下几乎不写。
/// </summary>
internal static class Log
{
    private const int KeepLogFiles = 20;

    /// <summary>阶段记录的固定长度（字节）。定长覆盖写最省事。</summary>
    private const int StageRecordBytes = 192;

    private static readonly object Gate = new();
    private static StreamWriter? _writer;
    private static FileStream? _stageStream;
    private static FileStream? _crashStream;
    private static string _stagePath = string.Empty;
    private static string _crashPath = string.Empty;
    private static string _lastStage = "(none)";
    private static readonly byte[] StageBuffer = new byte[StageRecordBytes];

    /// <summary>当前帧号。阶段记录带上它，崩溃时能看出"卡在第几帧的哪一步"。</summary>
    public static long Frame { get; set; }

    /// <summary>最近一次记录的阶段名。帧内 catch 用它说明"崩在哪一步之前"。</summary>
    public static string LastStage => _lastStage;

    /// <summary>当前日志文件的完整路径。启动后立即可用。</summary>
    public static string FilePath { get; private set; } = string.Empty;

    /// <summary>日志目录。</summary>
    public static string Directory { get; private set; } = string.Empty;

    /// <summary>
    /// 打开日志并安装原生崩溃过滤器。
    /// 必须在做任何可能崩溃的事之前调用（GLFW 初始化之前）。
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
            _crashPath = Path.Combine(Directory, "crash.txt");

            var stream = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true,
            };

            // bufferSize: 1 —— 不让 FileStream 在托管侧攒缓冲，
            // 否则进程被原生崩溃干掉时最后几次写入会跟着一起消失。
            _stageStream = new FileStream(_stagePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, bufferSize: 1);
            _crashStream = new FileStream(_crashPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, bufferSize: 1);

            NativeCrashGuard.Install(_crashStream);
            string redirect = NativeStdio.RedirectStandardError(Directory, stamp);

            Prune();

            Info("----------------------------------------------");
            Info($"TSP Viewer  pid={Environment.ProcessId}");
            Info($"args        {string.Join(' ', args)}");
            Info($"log         {FilePath}");
            Info($"stage       {_stagePath}");
            Info($"crash       {_crashPath}");
            Info($"stderr      {redirect}");
            Info($"baseDir     {AppContext.BaseDirectory}");
            Info($"os          {Environment.OSVersion}");
            Info($"framework   {Environment.Version}");
            Info("----------------------------------------------");
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[log] 无法打开日志文件：{exception.Message}");
            _writer = null;
            _stageStream = null;
            _crashStream = null;
        }
    }

    public static void Info(string message) => Write("info", message);

    public static void Warn(string message) => Write("warn", message);

    public static void Error(string message) => Write("ERROR", message);

    /// <summary>
    /// 记录"当前执行到哪个阶段"。每帧调用多次，所以必须便宜：
    /// 定长覆盖写、不 flush、不进主日志。
    /// </summary>
    public static void Stage(string stage)
    {
        _lastStage = stage;

        FileStream? stream = _stageStream;
        if (stream is null) return;

        try
        {
            string text = $"{DateTime.Now:HH:mm:ss.fff}  frame {Frame}  {stage}";
            byte[] bytes = Encoding.UTF8.GetBytes(text);

            int length = Math.Min(bytes.Length, StageRecordBytes - 2);
            Array.Copy(bytes, StageBuffer, length);
            StageBuffer[length] = (byte)'\n';

            // 尾部填空格，保证记录定长：覆盖写不会留下上一条的长尾巴。
            for (int i = length + 1; i < StageRecordBytes; i++)
                StageBuffer[i] = (byte)' ';

            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(StageBuffer, 0, StageRecordBytes);
        }
        catch
        {
            // 阶段记录写失败不值得让程序崩
        }
    }

    /// <summary>关闭日志。正常退出时调用。</summary>
    public static void Close()
    {
        lock (Gate)
        {
            try
            {
                _writer?.WriteLine($"{Stamp()} info  -- viewer exited normally --");
                _writer?.Flush();
                _writer?.Dispose();
            }
            catch
            {
                // 关闭失败无所谓
            }

            _writer = null;

            try
            {
                _stageStream?.Dispose();
                _crashStream?.Dispose();
            }
            catch
            {
                // 同上
            }

            _stageStream = null;
            _crashStream = null;
        }
    }

    private static void Write(string level, string message)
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

        // 一律写 stdout：原生 stderr 已经被重定向到文件，
        // 走 Console.Error 的话 cmd 里就看不到我们的错误行了。
        try
        {
            Console.Out.WriteLine(line);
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

/// <summary>
/// 原生崩溃过滤器。
///
/// 托管的 <c>UnhandledException</c> 钩子抓不到原生崩溃：
/// Vulkan 驱动里的访问违例、ImGui 内部越界、栈溢出，都会让进程直接消失。
/// 这里装一个 SEH 级别的过滤器，把异常码、出错地址和所在模块写进 crash.txt，
/// 然后照常让进程死掉——我们只要证据，不要续命。
///
/// 注意：它只能记录，不能修复。修复要看地址落在哪个模块里。
/// </summary>
internal static class NativeCrashGuard
{
    private const uint ExceptionExecuteHandler = 1;

    private static FileStream? _stream;
    private static UnhandledExceptionFilter? _filter;
    private static IntPtr _previousFilter;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint UnhandledExceptionFilter(IntPtr exceptionPointers);

    [DllImport("kernel32.dll")]
    private static extern IntPtr SetUnhandledExceptionFilter(UnhandledExceptionFilter filter);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetModuleHandleExW(uint flags, IntPtr address, out IntPtr module);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(IntPtr module, [Out] char[] buffer, uint size);

    /// <summary>安装过滤器。必须在打开崩溃文件之后调用。</summary>
    public static void Install(FileStream crashStream)
    {
        _stream = crashStream;

        // 委托必须保活：被 GC 回收后回调会跳进已释放的存根，直接二次崩溃。
        _filter = OnUnhandledException;
        _previousFilter = SetUnhandledExceptionFilter(_filter);
    }

    private static uint OnUnhandledException(IntPtr exceptionPointers)
    {
        try
        {
            // EXCEPTION_POINTERS { EXCEPTION_RECORD* record; CONTEXT* context; }
            IntPtr record = Marshal.ReadIntPtr(exceptionPointers, 0);

            // EXCEPTION_RECORD {
            //   DWORD ExceptionCode;        offset 0
            //   DWORD ExceptionFlags;       offset 4
            //   EXCEPTION_RECORD* Record;   offset 8
            //   PVOID ExceptionAddress;     offset 16
            //   ...
            // }
            uint code = unchecked((uint)Marshal.ReadInt32(record, 0));
            IntPtr address = Marshal.ReadIntPtr(record, 16);

            var text = new StringBuilder(1024);
            text.AppendLine("========== NATIVE CRASH ==========");
            text.AppendLine($"time        {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
            text.AppendLine($"frame       {Log.Frame}");
            text.AppendLine($"last stage  {Log.LastStage}");
            text.AppendLine($"code        0x{code:X8}  ({DescribeCode(code)})");
            text.AppendLine($"address     0x{address.ToInt64():X}");

            string module = ResolveModule(address, out long offset);
            text.AppendLine($"module      {module}");
            text.AppendLine($"offset      +0x{offset:X}");
            text.AppendLine("==================================");

            Write(text.ToString());
        }
        catch
        {
            // 崩溃处理里再抛异常没有意义
        }

        // 让进程照常终止：我们的目的只是留证据，不是把崩溃吞掉。
        return ExceptionExecuteHandler;
    }

    private static void Write(string text)
    {
        FileStream? stream = _stream;
        if (stream is null) return;

        byte[] bytes = Encoding.UTF8.GetBytes(text);
        stream.Seek(0, SeekOrigin.End);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    private static string ResolveModule(IntPtr address, out long offset)
    {
        offset = 0;

        // GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT
        if (!GetModuleHandleExW(0x00000004 | 0x00000002, address, out IntPtr module) || module == IntPtr.Zero)
            return "(unknown module)";

        var buffer = new char[512];
        uint length = GetModuleFileNameW(module, buffer, (uint)buffer.Length);

        string name = length > 0 ? new string(buffer, 0, (int)length) : "(unnamed module)";
        offset = address.ToInt64() - module.ToInt64();
        return name;
    }

    private static string DescribeCode(uint code) => code switch
    {
        0xC0000005 => "ACCESS_VIOLATION 访问违例",
        0xC00000FD => "STACK_OVERFLOW 栈溢出",
        0xC0000409 => "STACK_BUFFER_OVERRUN / __fastfail",
        0xC0000374 => "HEAP_CORRUPTION 堆损坏",
        0xC000001D => "ILLEGAL_INSTRUCTION 非法指令",
        0xC0000094 => "INTEGER_DIVIDE_BY_ZERO",
        0xE0434352 => "CLR managed exception 未被处理",
        0xE0434F4D => "CLR managed exception 未被处理",
        _ => "unknown",
    };
}

/// <summary>
/// 把**原生** stderr 重定向到文件。
///
/// 为什么需要：.NET Core 遇到 P/Invoke 里的访问违例会直接 FailFast，
/// 打印 "Fatal error. 0xC0000005 at ..." 然后杀掉进程——
///
///  1. 这条信息绕过所有托管钩子（UnhandledException 事件、SEH 过滤器都抓不到，
///     实测 crash.txt 是空的）；
///  2. 它写到原生 fd 2，而不是 Console.Error，所以托管重定向也没用；
///  3. 但它确实经过 stderr —— 换掉 fd 2 或进程标准句柄就能落盘。
///
/// 两条路都试（CRT 的 freopen 与 Win32 的 SetStdHandle），
/// 因为不同 Windows 版本 / 不同宿主（cmd、终端、重定向管道）下只有一条会生效。
/// </summary>
internal static class NativeStdio
{
    private const int StdErrorHandle = -12;
    private const uint GenericWrite = 0x40000000;
    private const uint ShareReadWrite = 0x00000001 | 0x00000002;
    private const uint CreateAlways = 2;
    private const uint FileAttributeNormal = 0x00000080;

    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr __acrt_iob_func(uint fd);

    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern IntPtr freopen(string path, string mode, IntPtr stream);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetStdHandle(int stdHandle, IntPtr handle);

    /// <summary>返回人类可读的结果，方便写进日志确认哪条路生效了。</summary>
    public static string RedirectStandardError(string directory, string stamp)
    {
        string path = Path.Combine(directory, $"stderr-{stamp}.txt");
        var attempts = new StringBuilder();

        // 方案 A：换掉 CRT 的 fd 2
        try
        {
            IntPtr stderr = __acrt_iob_func(2);

            if (stderr == IntPtr.Zero)
            {
                attempts.Append("crt:no-stream ");
            }
            else if (freopen(path, "w", stderr) == IntPtr.Zero)
            {
                attempts.Append("crt:freopen-failed ");
            }
            else
            {
                attempts.Append("crt:ok ");
            }
        }
        catch (Exception exception)
        {
            attempts.Append($"crt:{exception.GetType().Name} ");
        }

        // 方案 B：换掉进程的标准错误句柄
        try
        {
            IntPtr file = CreateFileW(
                path, GenericWrite, ShareReadWrite, IntPtr.Zero,
                CreateAlways, FileAttributeNormal, IntPtr.Zero);

            if (file == IntPtr.Zero || file == new IntPtr(-1))
            {
                attempts.Append("handle:create-failed ");
            }
            else if (!SetStdHandle(StdErrorHandle, file))
            {
                attempts.Append("handle:set-failed ");
            }
            else
            {
                attempts.Append("handle:ok ");
            }
        }
        catch (Exception exception)
        {
            attempts.Append($"handle:{exception.GetType().Name} ");
        }

        attempts.Append($"-> {path}");
        return attempts.ToString();
    }
}
