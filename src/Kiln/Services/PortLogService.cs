using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace DecompObserver.Services;

public sealed class PortLogSnapshot
{
    public bool Exists { get; set; }
    public string? FilePath { get; set; }
    public long SizeBytes { get; set; }
    public string SizeLabel { get; set; } = "0 B";
    public int LineCount { get; set; }
    public bool Truncated { get; set; }
    public string Content { get; set; } = "";
    public string LastModifiedLocal { get; set; } = "";
}

public static class PortLogService
{
    private static readonly ConcurrentDictionary<string, object> PathLocks = new(StringComparer.OrdinalIgnoreCase);

    public static event Action<string>? LogUpdated;

    public static string? ResolveLogPath(string? portDir)
    {
        if (string.IsNullOrWhiteSpace(portDir))
        {
            return null;
        }
        return Path.Combine(portDir, "userdata", "port.log");
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.00} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
    }

    public static PortLogSnapshot ReadLog(string? logPath, int maxTailBytes = 256 * 1024)
    {
        if (string.IsNullOrWhiteSpace(logPath))
        {
            return new PortLogSnapshot
            {
                Exists = false,
                FilePath = null,
                SizeBytes = 0,
                SizeLabel = "0 B",
                LineCount = 0,
                Content = ""
            };
        }

        string fullPath = Path.GetFullPath(logPath);
        if (!File.Exists(fullPath))
        {
            return new PortLogSnapshot
            {
                Exists = false,
                FilePath = fullPath,
                SizeBytes = 0,
                SizeLabel = "0 B",
                LineCount = 0,
                Content = ""
            };
        }

        object gate = GetLock(fullPath);
        lock (gate)
        {
            var fi = new FileInfo(fullPath);
            long size = fi.Length;
            string sizeLabel = FormatByteSize(size);
            string modified = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            if (size == 0)
            {
                return new PortLogSnapshot
                {
                    Exists = true,
                    FilePath = fullPath,
                    SizeBytes = 0,
                    SizeLabel = "0 B",
                    LineCount = 0,
                    Content = "",
                    LastModifiedLocal = modified
                };
            }

            bool truncated = false;
            string text;
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (size > maxTailBytes && maxTailBytes > 0)
                {
                    truncated = true;
                    long startOffset = Math.Max(0, size - maxTailBytes);
                    fs.Seek(startOffset, SeekOrigin.Begin);
                    byte[] tailBytes = new byte[(int)(size - startOffset)];
                    int totalRead = 0;
                    while (totalRead < tailBytes.Length)
                    {
                        int read = fs.Read(tailBytes, totalRead, tailBytes.Length - totalRead);
                        if (read <= 0) break;
                        totalRead += read;
                    }
                    string rawTail = Encoding.UTF8.GetString(tailBytes, 0, totalRead);
                    int nl = rawTail.IndexOf('\n');
                    if (nl >= 0 && nl + 1 < rawTail.Length)
                    {
                        rawTail = rawTail[(nl + 1)..];
                    }
                    string header = $"[Showing latest {FormatByteSize(maxTailBytes)} of {sizeLabel} — click Reset Log to clear or Open File to inspect the full log]\n\n";
                    text = header + rawTail;
                }
                else
                {
                    using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    text = sr.ReadToEnd();
                }
            }

            int lineCount = CountLines(text);
            return new PortLogSnapshot
            {
                Exists = true,
                FilePath = fullPath,
                SizeBytes = size,
                SizeLabel = sizeLabel,
                LineCount = lineCount,
                Truncated = truncated,
                Content = text.Replace("\r\n", "\n"),
                LastModifiedLocal = modified
            };
        }
    }

    public static bool ResetLog(string? logPath)
    {
        if (string.IsNullOrWhiteSpace(logPath))
        {
            return false;
        }

        string fullPath = Path.GetFullPath(logPath);
        object gate = GetLock(fullPath);
        lock (gate)
        {
            if (!File.Exists(fullPath))
            {
                return true;
            }

            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.SetLength(0);
        }

        LogUpdated?.Invoke(fullPath);
        return true;
    }

    public static void AppendLine(string logPath, string text)
    {
        if (string.IsNullOrWhiteSpace(logPath))
        {
            return;
        }

        string fullPath = Path.GetFullPath(logPath);
        object gate = GetLock(fullPath);
        lock (gate)
        {
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string normalized = (text ?? "").Replace("\r\n", "\n").TrimEnd('\n');
            byte[] bytes = Encoding.UTF8.GetBytes(normalized + Environment.NewLine);
            using var fs = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.Write(bytes, 0, bytes.Length);
        }
    }

    public static bool LaunchWithLogging(
        string exePath,
        string arguments,
        string workingDirectory,
        string gameTitle,
        string? logPath)
    {
        PreparedExecutableLaunch launch = PlatformShell.PrepareExecutableLaunch(exePath, arguments ?? "", workingDirectory);
        if (string.IsNullOrWhiteSpace(logPath))
        {
            try
            {
                var directPsi = new ProcessStartInfo
                {
                    FileName = launch.FileName,
                    Arguments = launch.Arguments,
                    WorkingDirectory = launch.WorkingDirectory,
                    UseShellExecute = OperatingSystem.IsWindows()
                };
                if (launch.ExtraEnv is not null && !directPsi.UseShellExecute)
                {
                    foreach ((string k, string v) in launch.ExtraEnv) directPsi.Environment[k] = v;
                }
                Process.Start(directPsi);
                return true;
            }
            catch
            {
                return false;
            }
        }

        string fullLogPath = Path.GetFullPath(logPath);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        AppendLine(fullLogPath, "========================================================================");
        AppendLine(fullLogPath, $"[{stamp}] SESSION START: {gameTitle}");
        AppendLine(fullLogPath, $"Executable: {exePath}");
        if (!string.IsNullOrWhiteSpace(launch.RunnerDescription))
        {
            AppendLine(fullLogPath, $"Runner: {launch.RunnerDescription}");
        }
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            AppendLine(fullLogPath, $"Arguments: {arguments}");
        }
        AppendLine(fullLogPath, "========================================================================");
        LogUpdated?.Invoke(fullLogPath);

        var sw = Stopwatch.StartNew();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = launch.FileName,
                Arguments = launch.Arguments,
                WorkingDirectory = launch.WorkingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["GOLEM_BUG_REPORT_ENABLED"] = "1";
            if (launch.ExtraEnv is not null)
            {
                foreach ((string k, string v) in launch.ExtraEnv) psi.Environment[k] = v;
            }

            var proc = new Process
            {
                StartInfo = psi,
                EnableRaisingEvents = true
            };

            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                string ts = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                AppendLine(fullLogPath, $"[{ts}] {e.Data}");
            };

            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                string ts = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                string line = e.Data;
                bool alreadyTagged = line.StartsWith("[CRASH]", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("[FATAL]", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("[ERROR]", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("[WARN]", StringComparison.OrdinalIgnoreCase);
                AppendLine(fullLogPath, alreadyTagged ? $"[{ts}] {line}" : $"[{ts}] [ERR] {line}");
            };

            proc.Exited += (_, _) =>
            {
                int exitCode = 0;
                try { exitCode = proc.ExitCode; } catch { }
                sw.Stop();
                string endStamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                string duration = $"{sw.Elapsed.TotalSeconds:0.1}s";
                if (exitCode == 0)
                {
                    AppendLine(fullLogPath, $"[{endStamp}] SESSION END: exited cleanly (code 0, {duration})");
                }
                else
                {
                    AppendLine(fullLogPath, $"[{endStamp}] [CRASH/EXIT] Process exited abnormally with code {exitCode} (0x{unchecked((uint)exitCode):X8}) after {duration}");
                }
                LogUpdated?.Invoke(fullLogPath);
                try { proc.Dispose(); } catch { }
            };

            if (!proc.Start())
            {
                proc.Dispose();
                return false;
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            return true;
        }
        catch (Win32Exception ex)
        {
            string errStamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            AppendLine(fullLogPath, $"[{errStamp}] [WARN] Direct log-captured launch unavailable ({ex.Message}); falling back to shell launch.");
            LogUpdated?.Invoke(fullLogPath);
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = launch.FileName,
                    Arguments = launch.Arguments,
                    WorkingDirectory = launch.WorkingDirectory,
                    UseShellExecute = OperatingSystem.IsWindows()
                });
                return true;
            }
            catch (Exception fallbackEx)
            {
                AppendLine(fullLogPath, $"[{errStamp}] [ERROR] Shell launch fallback failed: {fallbackEx.Message}");
                LogUpdated?.Invoke(fullLogPath);
                return false;
            }
        }
        catch (Exception ex)
        {
            string errStamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            AppendLine(fullLogPath, $"[{errStamp}] [ERROR] Failed to launch executable: {ex.Message}");
            LogUpdated?.Invoke(fullLogPath);
            return false;
        }
    }

    public static void RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_port_log_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string? resolved = ResolveLogPath(tempRoot);
            if (string.IsNullOrWhiteSpace(resolved)
                || !resolved.EndsWith(Path.Combine("userdata", "port.log"), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("PortLogService ResolveLogPath failed.");
            }

            PortLogSnapshot emptySnap = ReadLog(resolved);
            if (emptySnap.Exists || emptySnap.SizeBytes != 0 || emptySnap.SizeLabel != "0 B")
            {
                throw new InvalidOperationException("PortLogService empty log check failed.");
            }

            AppendLine(resolved, "[12:00:00] Boot OK");
            AppendLine(resolved, "[12:00:01] [WARN] Sample diagnostic warning");

            PortLogSnapshot readSnap = ReadLog(resolved);
            if (!readSnap.Exists
                || readSnap.SizeBytes <= 0
                || readSnap.LineCount != 2
                || !readSnap.Content.Contains("Sample diagnostic warning", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("PortLogService AppendLine / ReadLog check failed.");
            }

            for (int i = 0; i < 64; i++)
            {
                AppendLine(resolved, $"[12:00:02] Trace line {i:D2} — telemetry payload padding 0123456789ABCDEF");
            }

            PortLogSnapshot tailSnap = ReadLog(resolved, maxTailBytes: 512);
            if (!tailSnap.Truncated || !tailSnap.Content.Contains("Showing latest", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("PortLogService tail truncation check failed.");
            }

            if (!ResetLog(resolved))
            {
                throw new InvalidOperationException("PortLogService ResetLog returned false.");
            }

            PortLogSnapshot resetSnap = ReadLog(resolved);
            if (!resetSnap.Exists || resetSnap.SizeBytes != 0 || resetSnap.SizeLabel != "0 B" || !string.IsNullOrEmpty(resetSnap.Content))
            {
                throw new InvalidOperationException("PortLogService post-reset check failed.");
            }
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static object GetLock(string fullPath)
        => PathLocks.GetOrAdd(fullPath, static _ => new object());

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int lines = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') lines++;
        }
        if (text.EndsWith('\n')) lines = Math.Max(1, lines - 1);
        return lines;
    }
}
