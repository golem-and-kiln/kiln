using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Golem.Play.Services;
using Golem.Sync;

namespace Golem.Play;

public static class Program
{
    public static string? ExplicitDataDir { get; private set; }
    public static int? ExplicitPort { get; private set; }
    public static string? InitialViewArg { get; private set; }
    public static string? InitialGameIdArg { get; private set; }
    public static string? InitialDetailTabArg { get; private set; }
    public static string? RenderPngPathArg { get; private set; }
    public static int? RenderWidthArg { get; private set; }
    public static int? RenderHeightArg { get; private set; }
    public static bool SelfTestArg { get; private set; }
    public static bool SkipAutoUpdateArg { get; private set; }
    public static bool PostUpdateArg { get; private set; }
    public static bool ShowLinkPinArg { get; private set; }
    public static string? PendingLinuxExecPath { get; set; }
    public static string[]? PendingLinuxExecArgs { get; set; }
    public static Action? RequestShutdownCallback { get; set; }

    private static IDisposable? _singleInstanceLock;
    private static int _terminationRequested;
    private static int _linuxRestartExecuted;

    public static void ReleaseSingleInstanceLock()
    {
        IDisposable? handle = Interlocked.Exchange(ref _singleInstanceLock, null);
        try { handle?.Dispose(); } catch { }
    }

    public static void ExecutePendingLinuxRestartNow()
    {
        if (Interlocked.Exchange(ref _linuxRestartExecuted, 1) != 0)
        {
            return;
        }

        string? execPath = PendingLinuxExecPath;
        string[] execArgs = PendingLinuxExecArgs ?? [];
        PendingLinuxExecPath = null;
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(execPath))
        {
            return;
        }

        ReleaseSingleInstanceLock();
        try
        {
            Environment.SetEnvironmentVariable("AVALONIA_GLOBAL_SCALE_FACTOR", null);
            Environment.SetEnvironmentVariable("AVALONIA_SCREEN_SCALE_FACTORS", null);
        }
        catch
        {
        }
        TryEnsureExecutable(execPath);
        Thread.Sleep(150);
        TryExecReplaceOnLinux(execPath, execArgs);
        Environment.Exit(0);
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "execv")]
    private static extern int PosixExecv(IntPtr path, IntPtr[] argv);

    [STAThread]
    public static int Main(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--data-dir" && i + 1 < args.Length)
            {
                ExplicitDataDir = args[++i];
            }
            else if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedPort) && parsedPort > 0)
            {
                ExplicitPort = parsedPort;
                i++;
            }
            else if (args[i] == "--view" && i + 1 < args.Length)
            {
                InitialViewArg = args[++i];
            }
            else if (args[i] == "--game" && i + 1 < args.Length)
            {
                InitialGameIdArg = args[++i];
            }
            else if (args[i] == "--detail-tab" && i + 1 < args.Length)
            {
                InitialDetailTabArg = args[++i];
            }
            else if (args[i] == "--render-png" && i + 1 < args.Length)
            {
                RenderPngPathArg = args[++i];
            }
            else if (args[i] == "--width" && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedW) && parsedW > 0)
            {
                RenderWidthArg = parsedW;
                i++;
            }
            else if (args[i] == "--height" && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedH) && parsedH > 0)
            {
                RenderHeightArg = parsedH;
                i++;
            }
            else if (args[i] == "--self-test")
            {
                SelfTestArg = true;
            }
            else if (args[i] == "--skip-auto-update")
            {
                SkipAutoUpdateArg = true;
            }
            else if (args[i] == "--post-update")
            {
                PostUpdateArg = true;
            }
            else if (args[i] == "--show-link-pin")
            {
                ShowLinkPinArg = true;
            }
        }

        if (!SelfTestArg && string.IsNullOrWhiteSpace(RenderPngPathArg) && string.IsNullOrWhiteSpace(ExplicitDataDir))
        {
            string defaultRoot = HandheldStorageManager.ResolveRootDir(null);
            SingleInstanceAcquireResult acq = SingleInstanceService.AcquireOrReplace(
                defaultRoot,
                replaceEvenIfRecent: PostUpdateArg);
            if (!acq.Acquired)
            {
                return 0;
            }
            _singleInstanceLock = acq.Handle;
        }

        IDisposable? sigTermReg = null;
        IDisposable? sigIntReg = null;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                sigTermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnTerminationSignal);
                sigIntReg = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnTerminationSignal);
            }
            catch
            {
            }
        }

        int exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        try { sigTermReg?.Dispose(); } catch { }
        try { sigIntReg?.Dispose(); } catch { }
        ReleaseSingleInstanceLock();

        if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(PendingLinuxExecPath))
        {
            ExecutePendingLinuxRestartNow();
        }
        Environment.Exit(exitCode);
        return exitCode;
    }

    private static void OnTerminationSignal(PosixSignalContext ctx)
    {
        ctx.Cancel = true;
        if (Interlocked.Exchange(ref _terminationRequested, 1) != 0)
        {
            return;
        }

        PendingLinuxExecPath = null;
        GameLauncherService.TerminateActiveGameIfRunning();

        var watchdog = new Thread(() =>
        {
            Thread.Sleep(1200);
            ReleaseSingleInstanceLock();
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "GolemPlaySigExitWatchdog"
        };
        watchdog.Start();

        try
        {
            RequestShutdownCallback?.Invoke();
        }
        catch
        {
            ReleaseSingleInstanceLock();
            Environment.Exit(0);
        }
    }

    private static void TryEnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            UnixFileMode mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
        catch
        {
        }
    }

    private static void TryExecReplaceOnLinux(string execPath, string[] extraArgs)
    {
        var allArgs = new List<string>(1 + extraArgs.Length) { execPath };
        allArgs.AddRange(extraArgs);

        IntPtr pathPtr = IntPtr.Zero;
        var argv = new IntPtr[allArgs.Count + 1];
        try
        {
            pathPtr = AllocUtf8(execPath);
            for (int i = 0; i < allArgs.Count; i++)
            {
                argv[i] = AllocUtf8(allArgs[i]);
            }
            argv[allArgs.Count] = IntPtr.Zero;
            PosixExecv(pathPtr, argv);
        }
        catch
        {
        }
        finally
        {
            if (pathPtr != IntPtr.Zero) Marshal.FreeHGlobal(pathPtr);
            for (int i = 0; i < argv.Length; i++)
            {
                if (argv[i] != IntPtr.Zero) Marshal.FreeHGlobal(argv[i]);
            }
        }

        // Fallback if execv failed (stay in Steam's process group so Steam can still reap on Exit Game)
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = execPath,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string a in extraArgs)
            {
                psi.ArgumentList.Add(a);
            }
            Process.Start(psi);
        }
        catch
        {
        }
    }

    private static IntPtr AllocUtf8(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
