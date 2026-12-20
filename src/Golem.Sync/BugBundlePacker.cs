using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Golem.Sync;

public sealed class PendingBugReportRecord
{
    public string GameId { get; set; } = "";
    public string GameTitle { get; set; } = "";
    public string ZipPath { get; set; } = "";
    public string CreatedUtc { get; set; } = "";
}

public sealed class ActiveLaunchSessionRecord
{
    public string GameId { get; set; } = "";
    public string GameTitle { get; set; } = "";
    public string Platform { get; set; } = "";
    public string ActiveVersion { get; set; } = "";
    public string LaunchMode { get; set; } = "";
    public string ReleaseDir { get; set; } = "";
    public string ExeDir { get; set; } = "";
    public string StartedUtc { get; set; } = "";
    public string? HostShutdownReason { get; set; }
    public string? HostShutdownUtc { get; set; }
    public double? SessionDurationSeconds { get; set; }
    public long? LogStartOffset { get; set; }
}

public static class BugBundlePacker
{
    private const string PendingQueueFileName = "pending_auto_reports.json";
    private const string ActiveSessionFileName = "active_session.json";
    private static readonly object _pendingLock = new();
    public static async Task<string> CreateHandheldBugBundleAsync(
        HandheldStorageManager storage,
        InstalledGameState game,
        string userNote,
        bool includeMemcardSnapshot,
        CancellationToken ct = default)
    {
        string bundleDir = storage.GetGameBugBundleDir(game.GameId);
        string slug = SyncPathHelper.SlugifyGameId(game.GameTitle).Replace("-", "_");
        string digits = (Random.Shared.Next(10000, 99999)).ToString();
        string zipName = $"golem_br-{slug}-{digits}.zip";
        string zipPath = Path.Combine(bundleDir, zipName);

        if (File.Exists(zipPath))
        {
            File.Delete(zipPath);
        }

        string logPath = storage.GetGameLogPath(game.GameId);
        string settingsPath = storage.GetGameSettingsFile(game.GameId);
        string memcardDir = storage.GetGameMemcardDir(game.GameId);

        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        string noteText = string.IsNullOrWhiteSpace(userNote)
            ? $"Handheld Developer Mode report for {game.GameTitle} ({game.ActiveVersion})."
            : userNote.Trim();
        await WriteTextEntryAsync(zip, "note.txt", noteText, ct).ConfigureAwait(false);

        var sysSb = new StringBuilder();
        sysSb.AppendLine($"Game: {game.GameTitle}");
        sysSb.AppendLine($"GameId: {game.GameId}");
        sysSb.AppendLine($"Platform: {game.Platform}");
        sysSb.AppendLine($"RC Version: {game.ActiveVersion}");
        sysSb.AppendLine($"Device Alias: {storage.Settings.DeviceAlias}");
        sysSb.AppendLine($"Host OS: {Environment.OSVersion}");
        sysSb.AppendLine($"Last Launch Mode: {game.LastLaunchMode ?? "unknown"}");
        sysSb.AppendLine($"Last Exit Code: {(game.LastExitCode.HasValue ? game.LastExitCode.Value.ToString() : "n/a")}");
        sysSb.AppendLine($"Last Launch UTC: {game.LastLaunchUtc ?? "n/a"}");
        AppendHostDiagnostics(sysSb, storage, game);
        await WriteTextEntryAsync(zip, "system.txt", sysSb.ToString(), ct).ConfigureAwait(false);

        var stateObj = new
        {
            origin = "player",
            source = "golem_play",
            device_alias = storage.Settings.DeviceAlias,
            game_id = game.GameId,
            game_title = game.GameTitle,
            platform = game.Platform,
            rc_version = game.ActiveVersion,
            launch_mode = game.LastLaunchMode ?? "unknown",
            exit_code = game.LastExitCode,
            timestamp_utc = DateTime.UtcNow.ToString("O")
        };
        await WriteTextEntryAsync(zip, "state.json", JsonSerializer.Serialize(stateObj, GolemSyncDefaults.JsonOptions), ct).ConfigureAwait(false);

        if (File.Exists(settingsPath))
        {
            await WriteFileEntryAsync(zip, settingsPath, "settings.json", ct).ConfigureAwait(false);
        }
        else
        {
            await WriteTextEntryAsync(zip, "settings.json", "{}", ct).ConfigureAwait(false);
        }

        if (File.Exists(logPath))
        {
            string logTail = ReadTail(logPath, 512 * 1024);
            await WriteTextEntryAsync(zip, "port.log", logTail, ct).ConfigureAwait(false);
        }

        if (includeMemcardSnapshot && Directory.Exists(memcardDir))
        {
            foreach (string file in Directory.EnumerateFiles(memcardDir, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                string rel = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(memcardDir, file));
                await WriteFileEntryAsync(zip, file, $"memcard/{rel}", ct).ConfigureAwait(false);
            }
        }

        return zipPath;
    }

    public static async Task<string> CreateLaunchFailureBugBundleAsync(
        HandheldStorageManager storage,
        InstalledGameState game,
        string launchMode,
        int exitCode,
        string failureSummary,
        IEnumerable<string>? extraLogPaths = null,
        CancellationToken ct = default,
        string? launchDiagnostics = null)
    {
        string bundleDir = storage.GetGameBugBundleDir(game.GameId);
        string slug = SyncPathHelper.SlugifyGameId(game.GameTitle).Replace("-", "_");
        string digits = (Random.Shared.Next(10000, 99999)).ToString();
        string zipName = $"golem_br-{slug}-crash-{digits}.zip";
        string zipPath = Path.Combine(bundleDir, zipName);

        if (File.Exists(zipPath))
        {
            File.Delete(zipPath);
        }

        string logPath = storage.GetGameLogPath(game.GameId);
        string settingsPath = storage.GetGameSettingsFile(game.GameId);
        string logTail = File.Exists(logPath) ? ReadTail(logPath, 512 * 1024) : "";
        string[] meaningfulLogTail = ExtractMeaningfulTailLines(logTail, 30);

        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        var writtenExtraLogs = new List<string>();
        if (extraLogPaths is not null)
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string extraPath in extraLogPaths)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(extraPath) || !File.Exists(extraPath)) continue;
                string tail = ReadTail(extraPath, 512 * 1024);
                if (string.IsNullOrEmpty(tail)) continue;
                string baseName = Path.GetFileName(extraPath);
                string entryName = baseName;
                int suffix = 2;
                while (!usedNames.Add(entryName))
                {
                    string stem = Path.GetFileNameWithoutExtension(baseName);
                    string ext = Path.GetExtension(baseName);
                    entryName = $"{stem}_{suffix}{ext}";
                    suffix++;
                }
                string archiveEntry = $"crash_logs/{entryName}";
                await WriteTextEntryAsync(zip, archiveEntry, tail, ct).ConfigureAwait(false);
                writtenExtraLogs.Add(archiveEntry);
            }
        }

        string summaryText = string.IsNullOrWhiteSpace(failureSummary)
            ? $"Process exited with code {exitCode}."
            : failureSummary.Trim();

        var noteSb = new StringBuilder();
        noteSb.AppendLine($"[AUTO LAUNCH FAILURE REPORT] {game.GameTitle} ({game.ActiveVersion}) failed on {launchMode} (ExitCode={exitCode}).");
        noteSb.AppendLine();
        noteSb.AppendLine(summaryText);
        if (!string.IsNullOrWhiteSpace(launchDiagnostics))
        {
            string[] diagLines = launchDiagnostics
                .Replace("\r\n", "\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Take(45)
                .ToArray();
            if (diagLines.Length > 0)
            {
                noteSb.AppendLine();
                noteSb.AppendLine("--- Launch Diagnostics Summary ---");
                foreach (string dl in diagLines) noteSb.AppendLine(dl);
            }
        }
        if (meaningfulLogTail.Length > 0)
        {
            noteSb.AppendLine();
            noteSb.AppendLine("--- port.log Tail ---");
            foreach (string ll in meaningfulLogTail) noteSb.AppendLine(ll);
        }
        await WriteTextEntryAsync(zip, "note.txt", noteSb.ToString().TrimEnd() + "\n", ct).ConfigureAwait(false);

        var sysSb = new StringBuilder();
        sysSb.AppendLine($"Game: {game.GameTitle}");
        sysSb.AppendLine($"GameId: {game.GameId}");
        sysSb.AppendLine($"Platform: {game.Platform}");
        sysSb.AppendLine($"RC Version: {game.ActiveVersion}");
        sysSb.AppendLine($"Device Alias: {storage.Settings.DeviceAlias}");
        sysSb.AppendLine($"Host OS: {Environment.OSVersion}");
        sysSb.AppendLine($"Launch Mode: {launchMode}");
        sysSb.AppendLine($"Exit Code: {exitCode}");
        sysSb.AppendLine($"Captured UTC: {DateTime.UtcNow:O}");
        AppendHostDiagnostics(sysSb, storage, game);
        await WriteTextEntryAsync(zip, "system.txt", sysSb.ToString(), ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(launchDiagnostics))
        {
            await WriteTextEntryAsync(zip, "launch_diagnostics.txt", launchDiagnostics, ct).ConfigureAwait(false);
        }

        var stateObj = new
        {
            origin = "player",
            source = "golem_play_auto_crash",
            launch_failed = true,
            device_alias = storage.Settings.DeviceAlias,
            game_id = game.GameId,
            game_title = game.GameTitle,
            platform = game.Platform,
            rc_version = game.ActiveVersion,
            launch_mode = launchMode,
            exit_code = exitCode,
            failure_summary = summaryText,
            has_launch_diagnostics = !string.IsNullOrWhiteSpace(launchDiagnostics),
            extra_log_files = writtenExtraLogs,
            port_log_tail = meaningfulLogTail,
            timestamp_utc = DateTime.UtcNow.ToString("O")
        };
        await WriteTextEntryAsync(zip, "state.json", JsonSerializer.Serialize(stateObj, GolemSyncDefaults.JsonOptions), ct).ConfigureAwait(false);

        if (File.Exists(settingsPath))
        {
            await WriteFileEntryAsync(zip, settingsPath, "settings.json", ct).ConfigureAwait(false);
        }
        else
        {
            await WriteTextEntryAsync(zip, "settings.json", "{}", ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(logTail))
        {
            await WriteTextEntryAsync(zip, "port.log", logTail, ct).ConfigureAwait(false);
        }

        return zipPath;
    }

    private static string[] ExtractMeaningfulTailLines(string rawLog, int maxLines)
    {
        if (string.IsNullOrWhiteSpace(rawLog)) return [];
        return rawLog
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => !string.IsNullOrWhiteSpace(l)
                     && !l.Contains("gameoverlayrenderer.so", StringComparison.OrdinalIgnoreCase)
                     && !l.Contains("ld.so: object", StringComparison.OrdinalIgnoreCase))
            .TakeLast(maxLines)
            .ToArray();
    }

    private static void AppendHostDiagnostics(StringBuilder sysSb, HandheldStorageManager storage, InstalledGameState game)
    {
        try
        {
            Assembly? entryAsm = Assembly.GetEntryAssembly();
            string? playVer = entryAsm?
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => string.Equals(a.Key, "GolemVersion", StringComparison.Ordinal))?
                .Value
                ?? entryAsm?
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => string.Equals(a.Key, "GolemPlayVersion", StringComparison.Ordinal))?
                .Value;
            if (string.IsNullOrWhiteSpace(playVer))
            {
                playVer = entryAsm?.GetName().Version?.ToString() ?? "unknown";
            }
            sysSb.AppendLine($"Golem Version: {playVer}");
            sysSb.AppendLine($"OS Description: {RuntimeInformation.OSDescription}");
            sysSb.AppendLine($"Architecture: {RuntimeInformation.OSArchitecture} / Process={RuntimeInformation.ProcessArchitecture}");

            if (OperatingSystem.IsLinux())
            {
                try
                {
                    if (File.Exists("/etc/os-release"))
                    {
                        string[] osRel = File.ReadAllLines("/etc/os-release");
                        string? pretty = osRel.FirstOrDefault(l => l.StartsWith("PRETTY_NAME=", StringComparison.Ordinal));
                        string? verId = osRel.FirstOrDefault(l => l.StartsWith("VERSION_ID=", StringComparison.Ordinal));
                        if (!string.IsNullOrWhiteSpace(pretty)) sysSb.AppendLine($"Linux Distro: {pretty["PRETTY_NAME=".Length..].Trim('"')}");
                        if (!string.IsNullOrWhiteSpace(verId)) sysSb.AppendLine($"Linux Version ID: {verId["VERSION_ID=".Length..].Trim('"')}");
                    }
                    if (File.Exists("/proc/version"))
                    {
                        string kver = File.ReadLines("/proc/version").FirstOrDefault() ?? "";
                        if (!string.IsNullOrWhiteSpace(kver)) sysSb.AppendLine($"Kernel: {kver}");
                    }
                }
                catch { }

                string[] sessionVars = ["SteamDeck", "STEAM_GAMEPADUI", "GAMESCOPE_WAYLAND_DISPLAY", "XDG_SESSION_TYPE", "WAYLAND_DISPLAY", "DISPLAY"];
                var present = new List<string>();
                foreach (string k in sessionVars)
                {
                    string? v = Environment.GetEnvironmentVariable(k);
                    if (!string.IsNullOrWhiteSpace(v)) present.Add($"{k}={v}");
                }
                sysSb.AppendLine($"Linux Session Env: {(present.Count > 0 ? string.Join("; ", present) : "<none>")}");
            }

            sysSb.AppendLine($"Proton Selected Setting: {storage.Settings.SelectedProtonVersion}");
            sysSb.AppendLine($"Proton Tracked Latest Tag: {(string.IsNullOrWhiteSpace(storage.Settings.InstalledProtonLatestTag) ? "<none>" : storage.Settings.InstalledProtonLatestTag)}");
            if (Directory.Exists(storage.ProtonRuntimesDir))
            {
                string[] protonDirs = Directory.EnumerateDirectories(storage.ProtonRuntimesDir)
                    .Select(Path.GetFileName)
                    .Where(n => !string.IsNullOrWhiteSpace(n) && !n.StartsWith('.'))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToArray()!;
                sysSb.AppendLine($"Managed Proton Runtimes: {(protonDirs.Length > 0 ? string.Join(", ", protonDirs) : "<none>")}");
            }

            if (!string.IsNullOrWhiteSpace(game.ActiveReleaseDir))
            {
                sysSb.AppendLine($"ActiveReleaseDir: {game.ActiveReleaseDir} (Exists={Directory.Exists(game.ActiveReleaseDir)})");
                if (Directory.Exists(game.ActiveReleaseDir))
                {
                    var interestingExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ".exe", ".dll", ".so", ".conf", ".json", ".ini"
                    };
                    var files = Directory.EnumerateFiles(game.ActiveReleaseDir, "*", SearchOption.AllDirectories)
                        .Where(f => interestingExts.Contains(Path.GetExtension(f)))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .Take(40)
                        .ToList();
                    if (files.Count > 0)
                    {
                        sysSb.AppendLine("Release Binary/Config Inventory:");
                        foreach (string f in files)
                        {
                            try
                            {
                                var fi = new FileInfo(f);
                                string rel = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(game.ActiveReleaseDir, f));
                                sysSb.AppendLine($"  - {rel} ({fi.Length} bytes)");
                            }
                            catch { }
                        }
                    }
                }
            }

            try
            {
                string? pairedRom = game.Manifest is not null ? storage.ResolveRomPath(game.Manifest) : null;
                if (!string.IsNullOrWhiteSpace(pairedRom) && File.Exists(pairedRom))
                {
                    var rfi = new FileInfo(pairedRom);
                    sysSb.AppendLine($"Paired ROM: {Path.GetFileName(pairedRom)} ({rfi.Length} bytes)");
                }
                else if (game.Manifest is not null && !string.Equals(game.Manifest.Platform, "pc", StringComparison.OrdinalIgnoreCase))
                {
                    sysSb.AppendLine($"Paired ROM: <missing> (Expected={game.Manifest.RomFileName ?? "unknown"})");
                }
            }
            catch { }
        }
        catch
        {
        }
    }

    public static void EnqueuePendingBugReport(HandheldStorageManager storage, string gameId, string gameTitle, string zipPath)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath)) return;
        string queueFile = Path.Combine(storage.BugBundlesDir, PendingQueueFileName);
        lock (_pendingLock)
        {
            List<PendingBugReportRecord> list = LoadPendingQueueNoLock(queueFile)
                .Where(r => !string.IsNullOrWhiteSpace(r.ZipPath) && File.Exists(r.ZipPath))
                .ToList();
            if (!list.Any(r => string.Equals(r.ZipPath, zipPath, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(new PendingBugReportRecord
                {
                    GameId = gameId,
                    GameTitle = gameTitle,
                    ZipPath = zipPath,
                    CreatedUtc = DateTime.UtcNow.ToString("O")
                });
                SavePendingQueueNoLock(queueFile, list);
            }
        }
    }

    public static List<PendingBugReportRecord> ListPendingBugReports(HandheldStorageManager storage)
    {
        string queueFile = Path.Combine(storage.BugBundlesDir, PendingQueueFileName);
        lock (_pendingLock)
        {
            List<PendingBugReportRecord> list = LoadPendingQueueNoLock(queueFile);
            List<PendingBugReportRecord> existing = list
                .Where(r => !string.IsNullOrWhiteSpace(r.ZipPath) && File.Exists(r.ZipPath))
                .ToList();
            if (existing.Count != list.Count)
            {
                SavePendingQueueNoLock(queueFile, existing);
            }
            return existing;
        }
    }

    public static void RemovePendingBugReport(HandheldStorageManager storage, string zipPath)
    {
        if (string.IsNullOrWhiteSpace(zipPath)) return;
        string queueFile = Path.Combine(storage.BugBundlesDir, PendingQueueFileName);
        lock (_pendingLock)
        {
            List<PendingBugReportRecord> list = LoadPendingQueueNoLock(queueFile);
            int removed = list.RemoveAll(r => string.Equals(r.ZipPath, zipPath, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SavePendingQueueNoLock(queueFile, list);
            }
        }
    }

    private static List<PendingBugReportRecord> LoadPendingQueueNoLock(string queueFile)
    {
        try
        {
            if (!File.Exists(queueFile)) return [];
            return JsonSerializer.Deserialize<List<PendingBugReportRecord>>(File.ReadAllText(queueFile), GolemSyncDefaults.JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void SavePendingQueueNoLock(string queueFile, List<PendingBugReportRecord> items)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(queueFile)!);
            string tmp = $"{queueFile}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(items, GolemSyncDefaults.JsonOptions), Encoding.UTF8);
            File.Move(tmp, queueFile, overwrite: true);
        }
        catch
        {
        }
    }

    public static void WriteActiveLaunchSession(HandheldStorageManager storage, ActiveLaunchSessionRecord session)
    {
        string path = Path.Combine(storage.BugBundlesDir, ActiveSessionFileName);
        lock (_pendingLock)
        {
            try
            {
                Directory.CreateDirectory(storage.BugBundlesDir);
                string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(session, GolemSyncDefaults.JsonOptions), Encoding.UTF8);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
            }
        }
    }

    public static ActiveLaunchSessionRecord? ReadActiveLaunchSession(HandheldStorageManager storage)
    {
        string path = Path.Combine(storage.BugBundlesDir, ActiveSessionFileName);
        lock (_pendingLock)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<ActiveLaunchSessionRecord>(File.ReadAllText(path), GolemSyncDefaults.JsonOptions);
            }
            catch
            {
                return null;
            }
        }
    }

    public static void ClearActiveLaunchSession(HandheldStorageManager storage)
    {
        string path = Path.Combine(storage.BugBundlesDir, ActiveSessionFileName);
        lock (_pendingLock)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
            }
        }
    }

    public static void MarkActiveLaunchSessionHostShutdown(HandheldStorageManager storage, string reason, DateTime shutdownUtc)
    {
        string path = Path.Combine(storage.BugBundlesDir, ActiveSessionFileName);
        lock (_pendingLock)
        {
            try
            {
                if (!File.Exists(path)) return;
                ActiveLaunchSessionRecord? rec = JsonSerializer.Deserialize<ActiveLaunchSessionRecord>(File.ReadAllText(path), GolemSyncDefaults.JsonOptions);
                if (rec is null) return;

                DateTime utcNow = shutdownUtc.Kind == DateTimeKind.Utc ? shutdownUtc : shutdownUtc.ToUniversalTime();
                rec.HostShutdownReason = reason;
                rec.HostShutdownUtc = utcNow.ToString("O");
                if (DateTime.TryParse(rec.StartedUtc, out DateTime parsed))
                {
                    rec.SessionDurationSeconds = Math.Max(0, (utcNow - parsed.ToUniversalTime()).TotalSeconds);
                }

                string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(rec, GolemSyncDefaults.JsonOptions), Encoding.UTF8);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
            }
        }
    }

    public static bool HasHardCrashArtifact(IEnumerable<string>? logPaths)
    {
        if (logPaths is null) return false;
        foreach (string p in logPaths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            string name = Path.GetFileName(p);
            if (string.IsNullOrEmpty(name)) continue;
            if (name.Contains("crash", StringComparison.OrdinalIgnoreCase)
                || name.Contains("backtrace", StringComparison.OrdinalIgnoreCase)
                || name.Contains("hs_err", StringComparison.OrdinalIgnoreCase)
                || name.Contains("exception", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".mdmp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool HasFatalLogSignature(string? logTail)
    {
        if (string.IsNullOrWhiteSpace(logTail)) return false;

        string[] fatalMarkers =
        [
            "[FATAL]",
            "SIGSEGV",
            "SIGABRT",
            "SIGBUS",
            "SIGILL",
            "SIGFPE",
            "Segmentation fault",
            "Access violation",
            "0xC0000005",
            "c0000005",
            "Unhandled exception",
            "unhandled page fault",
            "Assertion failed",
            "Fatal error",
            "stack overflow",
            "0xC00000FD",
            "wine: Unhandled"
        ];

        string[] ignoredNoisePrefixes =
        [
            "err:hid:",
            "err:ole:",
            "err:openxr:",
            "err:winediag:",
            "fixme:",
            "ATTENTION: default value of option"
        ];

        foreach (string rawLine in logTail.Replace("\r\n", "\n").Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            bool isNoise = false;
            foreach (string noise in ignoredNoisePrefixes)
            {
                if (line.Contains(noise, StringComparison.OrdinalIgnoreCase))
                {
                    isNoise = true;
                    break;
                }
            }
            if (isNoise) continue;

            foreach (string marker in fatalMarkers)
            {
                if (line.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public static bool ShouldAutoReportUncleanSession(
        ActiveLaunchSessionRecord rec,
        bool hasHardCrashArtifact,
        bool hasFatalLogSignature)
    {
        if (string.Equals(rec.HostShutdownReason, "app_update_restart", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return hasHardCrashArtifact || hasFatalLogSignature;
    }

    public static string ExtractSessionLogSlice(string? rawLog, DateTime? sessionStartedUtc = null)
    {
        if (string.IsNullOrEmpty(rawLog)) return "";
        string normalized = rawLog.Replace("\r\n", "\n");
        string[] lines = normalized.Split('\n');

        int lastStartIdx = -1;
        int matchedStartIdx = -1;
        DateTime? cutoffUtc = sessionStartedUtc?.ToUniversalTime().AddSeconds(-5);

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (!line.StartsWith("=== Session Start ", StringComparison.Ordinal)) continue;
            lastStartIdx = i;

            if (cutoffUtc.HasValue)
            {
                const string prefix = "=== Session Start ";
                int restStart = prefix.Length;
                int pipeIdx = line.IndexOf('|', restStart);
                string tsPart = (pipeIdx > restStart ? line[restStart..pipeIdx] : line[restStart..]).Trim();
                if (DateTime.TryParse(
                        tsPart,
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                        out DateTime parsedTs)
                    && parsedTs >= cutoffUtc.Value)
                {
                    matchedStartIdx = i;
                }
            }
        }

        if (cutoffUtc.HasValue)
        {
            if (matchedStartIdx >= 0)
            {
                return string.Join('\n', lines[matchedStartIdx..]);
            }
            // All session markers found were older than this session — never bleed prior-session crashes forward.
            if (lastStartIdx >= 0)
            {
                return "";
            }
            return normalized;
        }

        if (lastStartIdx >= 0)
        {
            return string.Join('\n', lines[lastStartIdx..]);
        }
        return normalized;
    }

    public static string ReadLogTailForSession(
        HandheldStorageManager storage,
        string gameId,
        int maxBytes = 64 * 1024,
        long? sessionStartOffset = null,
        DateTime? sessionStartedUtc = null)
    {
        try
        {
            string logPath = storage.GetGameLogPath(gameId);
            if (!File.Exists(logPath)) return "";

            string raw;
            if (sessionStartOffset.HasValue && sessionStartOffset.Value >= 0)
            {
                var fi = new FileInfo(logPath);
                if (fi.Length <= sessionStartOffset.Value)
                {
                    return "";
                }
                long seekPos = Math.Max(sessionStartOffset.Value, fi.Length - maxBytes);
                int toRead = (int)Math.Min(fi.Length - seekPos, maxBytes);
                using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fs.Seek(seekPos, SeekOrigin.Begin);
                byte[] buf = new byte[toRead];
                int read = fs.Read(buf, 0, buf.Length);
                raw = Encoding.UTF8.GetString(buf, 0, read);
            }
            else
            {
                raw = ReadTail(logPath, maxBytes);
            }

            return ExtractSessionLogSlice(raw, sessionStartedUtc);
        }
        catch
        {
            return "";
        }
    }

    public static List<string> ListInGameBugReports(HandheldStorageManager storage, string gameId)
    {
        string dir = storage.GetGameInGameReportsDir(gameId);
        if (!Directory.Exists(dir)) return [];
        return Directory.EnumerateFiles(dir, "*.zip", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();
    }

    private static string ReadTail(string path, int maxBytes)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length <= maxBytes) return File.ReadAllText(path);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(fi.Length - maxBytes, SeekOrigin.Begin);
            byte[] buf = new byte[maxBytes];
            int read = fs.Read(buf, 0, buf.Length);
            return Encoding.UTF8.GetString(buf, 0, read);
        }
        catch
        {
            return "";
        }
    }

    private static async Task WriteTextEntryAsync(ZipArchive zip, string entryName, string content, CancellationToken ct)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using Stream s = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        await s.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static async Task WriteFileEntryAsync(ZipArchive zip, string sourcePath, string entryName, CancellationToken ct)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using Stream es = entry.Open();
        await using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
        await fs.CopyToAsync(es, ct).ConfigureAwait(false);
    }
}
