using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Golem.Play.Services;

public sealed record SingleInstanceAcquireResult(bool Acquired, IDisposable? Handle, string Reason);

/// <summary>
/// Prevents duplicate concurrent Golem Play launches (including rapid double-taps in Steam Big Picture /
/// Gaming Mode) while safely replacing stale lingering instances so port 53318 remains pinned.
/// </summary>
public static class SingleInstanceService
{
    public const string LockFileName = "golem_play.lock";
    public const string InstanceMetaFileName = "golem_play.instance";
    public static readonly TimeSpan DefaultDoubleTapWindow = TimeSpan.FromSeconds(2.5);

    private sealed class InstanceMeta
    {
        public int Pid { get; set; }
        public string StartedUtc { get; set; } = "";
    }

    private sealed class LockHandle : IDisposable
    {
        private readonly FileStream _stream;
        private readonly string _metaPath;
        private readonly int _ownerPid;
        private int _disposed;

        public LockHandle(FileStream stream, string metaPath, int ownerPid)
        {
            _stream = stream;
            _metaPath = metaPath;
            _ownerPid = ownerPid;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (File.Exists(_metaPath))
                {
                    var meta = JsonSerializer.Deserialize<InstanceMeta>(File.ReadAllText(_metaPath));
                    if (meta is not null && meta.Pid == _ownerPid)
                    {
                        File.Delete(_metaPath);
                    }
                }
            }
            catch
            {
            }

            try
            {
                _stream.Dispose();
            }
            catch
            {
            }
        }
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "kill")]
    private static extern int PosixKill(int pid, int sig);

    public static bool IsDoubleTapDuplicate(DateTime existingStartedUtc, DateTime nowUtc, TimeSpan window)
    {
        TimeSpan age = nowUtc - existingStartedUtc;
        return age >= TimeSpan.FromSeconds(-2) && age < window;
    }

    public static SingleInstanceAcquireResult AcquireOrReplace(
        string dataDir,
        TimeSpan? doubleTapWindow = null,
        bool replaceEvenIfRecent = false)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return new SingleInstanceAcquireResult(true, null, "no-data-dir");
        }

        Directory.CreateDirectory(dataDir);
        string lockPath = Path.Combine(dataDir, LockFileName);
        string metaPath = Path.Combine(dataDir, InstanceMetaFileName);
        TimeSpan window = doubleTapWindow ?? DefaultDoubleTapWindow;

        if (TryOpenExclusiveLock(lockPath, metaPath, out IDisposable? firstHandle))
        {
            return new SingleInstanceAcquireResult(true, firstHandle, "acquired");
        }

        InstanceMeta? existing = TryReadMeta(metaPath);
        if (existing is not null && existing.Pid > 0 && existing.Pid != Environment.ProcessId)
        {
            bool alive = IsGolemPlayProcessAlive(existing.Pid);
            if (alive
                && !replaceEvenIfRecent
                && DateTime.TryParse(existing.StartedUtc, out DateTime startedUtc))
            {
                DateTime utc = startedUtc.ToUniversalTime();
                if (IsDoubleTapDuplicate(utc, DateTime.UtcNow, window))
                {
                    return new SingleInstanceAcquireResult(false, null, "duplicate-recent-launch");
                }
            }

            if (alive)
            {
                TerminateStaleProcess(existing.Pid);
            }
        }
        else if (!replaceEvenIfRecent && File.Exists(metaPath))
        {
            // Lock held by an instance still initializing its metadata file
            try
            {
                DateTime mtime = File.GetLastWriteTimeUtc(metaPath);
                if (IsDoubleTapDuplicate(mtime, DateTime.UtcNow, window))
                {
                    return new SingleInstanceAcquireResult(false, null, "duplicate-initializing");
                }
            }
            catch
            {
            }
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (TryOpenExclusiveLock(lockPath, metaPath, out IDisposable? retryHandle))
            {
                return new SingleInstanceAcquireResult(true, retryHandle, "replaced-stale");
            }
            Thread.Sleep(100);
        }

        return new SingleInstanceAcquireResult(false, null, "locked");
    }

    private static bool TryOpenExclusiveLock(string lockPath, string metaPath, out IDisposable? handle)
    {
        handle = null;
        try
        {
            var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                var meta = new InstanceMeta
                {
                    Pid = Environment.ProcessId,
                    StartedUtc = DateTime.UtcNow.ToString("O")
                };
                File.WriteAllText(metaPath, JsonSerializer.Serialize(meta));
            }
            catch
            {
            }
            handle = new LockHandle(fs, metaPath, Environment.ProcessId);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static InstanceMeta? TryReadMeta(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath)) return null;
            return JsonSerializer.Deserialize<InstanceMeta>(File.ReadAllText(metaPath));
        }
        catch
        {
            return null;
        }
    }

    private static bool IsGolemPlayProcessAlive(int pid)
    {
        try
        {
            using Process proc = Process.GetProcessById(pid);
            if (proc.HasExited) return false;
            string name = proc.ProcessName ?? "";
            if (string.Equals(name, "Golem", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Golem.Play", StringComparison.OrdinalIgnoreCase)
                || name.Contains("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (OperatingSystem.IsLinux())
            {
                string cmdlinePath = $"/proc/{pid}/cmdline";
                if (File.Exists(cmdlinePath))
                {
                    string cmd = File.ReadAllText(cmdlinePath).Replace('\0', ' ');
                    return cmd.Contains("Golem.Play", StringComparison.OrdinalIgnoreCase)
                        || cmd.Contains("/Golem ", StringComparison.OrdinalIgnoreCase)
                        || cmd.EndsWith("/Golem", StringComparison.OrdinalIgnoreCase);
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void TerminateStaleProcess(int pid)
    {
        try
        {
            using Process proc = Process.GetProcessById(pid);
            if (proc.HasExited) return;

            if (!OperatingSystem.IsWindows())
            {
                try { PosixKill(pid, 15); } catch { }
            }
            else
            {
                try { proc.CloseMainWindow(); } catch { }
            }

            for (int i = 0; i < 12; i++)
            {
                Thread.Sleep(100);
                try
                {
                    if (proc.HasExited) return;
                }
                catch
                {
                    return;
                }
            }

            if (!OperatingSystem.IsWindows())
            {
                try { PosixKill(pid, 9); } catch { }
            }
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { proc.WaitForExit(400); } catch { }
        }
        catch
        {
        }
    }
}
