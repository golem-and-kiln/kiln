using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DecompObserver.Services;

public sealed record SanitizeExportOptions(
    string HubRoot,
    string GameTitle,
    string PlatformId,
    string DecompDir,
    string? RemoteUrl,
    bool IncludeBridge = true);

public sealed class SanitizeAuditReport
{
    public int FileCount { get; init; }
    public long TotalBytes { get; init; }
    public Dictionary<string, (int Count, long Bytes)> ByDirectory { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> BinaryFiles { get; init; } = [];
    public List<string> ForbiddenFiles { get; init; } = [];
    public List<(string File, string Match)> LocalPathHits { get; init; } = [];
    public List<(string File, string Match)> UsernameHits { get; init; } = [];
    public List<(string File, string Match)> EmailHits { get; init; } = [];
    public List<(string File, string Match)> SecretHits { get; init; } = [];

    public bool Passed =>
        BinaryFiles.Count == 0
        && ForbiddenFiles.Count == 0
        && LocalPathHits.Count == 0
        && UsernameHits.Count == 0
        && EmailHits.Count == 0
        && SecretHits.Count == 0;
}

public sealed class SanitizeExportResult
{
    public string ExportDir { get; init; } = "";
    public int RedactedPaths { get; init; }
    public bool GitInitialized { get; init; }
    public string? RemoteUrl { get; init; }
    public SanitizeAuditReport Audit { get; init; } = new();
    public List<string> Logs { get; init; } = [];
    public bool Success { get; init; }
    public string? Error { get; init; }
}

public sealed class GitPushResult
{
    public bool Success { get; init; }
    public bool Committed { get; init; }
    public string? CommitHash { get; init; }
    public string Output { get; init; } = "";
    public string? Error { get; init; }
    public SanitizeAuditReport? Audit { get; init; }
}

public static partial class PublishSanitizerService
{
    private static readonly HashSet<string> BlockedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "baserom", "asm", "assets", "dataset", "build", "recomp", "releases", "intake", "_golem_vanilla_backup", ".git", "__pycache__", ".vs", ".vscode", "bin", "obj"
    };

    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".iso", ".bin", ".cue", ".rom", ".elf", ".irx", ".img", ".chd",
        ".z64", ".v64", ".n64",
        ".s", ".jsonl",
        ".exe", ".dll", ".pdb", ".o", ".obj", ".a", ".lib", ".ld", ".pyc"
    };

    private static readonly string[] BlockedFilePrefixes =
    [
        "SLUS_", "SCUS_", "SLES_", "SLPS_", "SLPM_"
    ];

    private static readonly HashSet<string> SkippedRecompGlueFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "game_mod_overrides.cpp", "sdk_auto_bindings.cpp", "sdk_indirect_entries.cpp"
    };

    private static readonly HashSet<string> SkippedExportClutterFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "include_asm.h", "labels.inc", "macro.inc",
        "undefined_funcs_auto.txt", "undefined_syms_auto.txt"
    };

    private static readonly Dictionary<string, string> SubsystemDescriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["actor"] = "Actor allocation, movement weights, hit effects, and entity spawning",
        ["ai"] = "Enemy/NPC behavior states, pathing, and encounter drops",
        ["anim"] = "Animation command streams, HUD/text layout tasks, and timing",
        ["audio"] = "Sound banks, SPU2 channels, voice streams, and music playback",
        ["boot"] = "Main loop, GS/VIF1 DMA setup, display buffers, and scene submission",
        ["camera"] = "Camera projection, target tracking, and viewport math",
        ["combat"] = "Action timelines, hit detection, and combat prompt flow",
        ["core"] = "Core engine tasks, draw slots, overlays, and mesh submission",
        ["equip"] = "Weapons, armor, Palmira/equipment stats, and attachment visuals",
        ["field"] = "Field exploration, player movement, and area interactions",
        ["input"] = "Controller polling, pad remapping, and input state",
        ["items"] = "Inventory items, pickups, and equipment tables",
        ["math"] = "Vector, matrix, interpolation, and VU0 math helpers",
        ["memcard"] = "Memory card directory scanning, save slots, and load/save flows",
        ["menu"] = "Pause menus, inventory UI, status screens, and dialog panels",
        ["movie"] = "FMV / video playback and frame packet streaming",
        ["player"] = "Player state machine, actions, and movement physics",
        ["render"] = "Scene rendering, particle emitters, lighting, and draw queues",
        ["save"] = "Save state serialization and memory card integration",
        ["script"] = "Event scripts, stage triggers, and object state controllers",
        ["stage"] = "Stage/level loading, fog, ambient lighting, and area setup",
        ["ui"] = "HUD elements, text rendering, and screen transitions",
        ["util"] = "Shared helpers, memory card utilities, audio RPC, and VU0 helpers",
        ["world"] = "World state, sound bank/save tasks, pad polling, and channel management"
    };

    [GeneratedRegex(@"^(?!\s*static\b)[A-Za-z_][\w\s\*]*?\b([A-Za-z_]\w*)\s*\([^;{]*\)\s*\{", RegexOptions.Multiline)]
    private static partial Regex GuidePublicFuncRegex();

    private static readonly HashSet<string> RedactableTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".json", ".yaml", ".yml", ".c", ".h", ".inc"
    };

    private static readonly HashSet<string> GenericUsernames = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "admin", "root", "test", "guest", "system", "owner", "default"
    };

    [GeneratedRegex(@"`((?<![A-Za-z0-9_:/])[A-Za-z]:[\\/][^`\r\n]+)`")]
    private static partial Regex BacktickDrivePathRegex();

    [GeneratedRegex(@"`(/(?:Users|home)/[^`\r\n]+)`")]
    private static partial Regex BacktickUnixHomeRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_:/])[A-Za-z]:[\\/][^\s""'<>|`;\)\]]+")]
    private static partial Regex BareDrivePathRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])/(?:Users|home)/[^\s""'<>|`;\)\]]+")]
    private static partial Regex BareUnixHomeRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?:ghp_[A-Za-z0-9]{10,}|github_pat_[A-Za-z0-9_]{10,}|sk-[A-Za-z0-9]{16,}|AKIA[0-9A-Z]{16})")]
    private static partial Regex SecretTokenRegex();

    [GeneratedRegex(@"^(?:https://github\.com/|git@github\.com:)([^/]+)/([^/.\s]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubOwnerRepoRegex();

    public static string GetGameSlug(string gameTitle)
    {
        if (string.IsNullOrWhiteSpace(gameTitle)) return "game";
        StringBuilder sb = new(gameTitle.Length);
        bool prevDash = false;
        foreach (char ch in gameTitle.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
        }
        string slug = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(slug) ? "game" : slug;
    }

    public static string GetExportDir(string hubRoot, string gameTitle)
        => Path.Combine(hubRoot, "exports", $"{GetGameSlug(gameTitle)}-decomp");

    public static string GetReleasesDir(string hubRoot, string gameTitle)
        => Path.Combine(hubRoot, "exports", $"{GetGameSlug(gameTitle)}-releases");

    public static string? FindGitExe()
    {
        List<string> candidates = [];

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                candidates.Add(Path.Combine(dir.Trim(), "git.exe"));
            }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "Programs", "Git", "cmd", "git.exe"));
        }

        candidates.Add(Path.Combine(ToolchainManagerService.ResolveGolemRoot(), "toolchain", "shared", "git", "cmd", "git.exe"));
        candidates.Add(@"R:\.application\Antigravity\Data\AppData\Local\Programs\Git\cmd\git.exe");
        candidates.Add(@"C:\Program Files\Git\cmd\git.exe");
        candidates.Add(@"C:\Program Files (x86)\Git\cmd\git.exe");

        if (!string.IsNullOrEmpty(localAppData))
        {
            string ghDesktop = Path.Combine(localAppData, "GitHubDesktop");
            if (Directory.Exists(ghDesktop))
            {
                foreach (string appDir in Directory.EnumerateDirectories(ghDesktop, "app-*"))
                {
                    candidates.Add(Path.Combine(appDir, "resources", "app", "git", "cmd", "git.exe"));
                }
            }
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? TryReadOriginRemote(string exportDir)
    {
        if (string.IsNullOrWhiteSpace(exportDir) || !Directory.Exists(exportDir)) return null;

        string gitConfig = Path.Combine(exportDir, ".git", "config");
        if (File.Exists(gitConfig))
        {
            try
            {
                bool inOrigin = false;
                foreach (string rawLine in File.ReadLines(gitConfig))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith('[') && line.EndsWith(']'))
                    {
                        inOrigin = string.Equals(line, "[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    if (inOrigin && line.StartsWith("url", StringComparison.OrdinalIgnoreCase))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0)
                        {
                            string url = line[(eq + 1)..].Trim();
                            if (!string.IsNullOrWhiteSpace(url)) return url;
                        }
                    }
                }
            }
            catch { }
        }

        string? gitExe = FindGitExe();
        if (gitExe is null || !Directory.Exists(Path.Combine(exportDir, ".git"))) return null;

        var (code, stdout, _) = RunGitSync(gitExe, exportDir, "remote", "get-url", "origin");
        return code == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : null;
    }

    public static async Task<SanitizeExportResult> PrepareCleanGitExportAsync(
        SanitizeExportOptions opts,
        Action<string>? logCallback = null)
    {
        List<string> logs = [];
        void Log(string msg)
        {
            logs.Add(msg);
            logCallback?.Invoke(msg);
        }

        string exportDir = GetExportDir(opts.HubRoot, opts.GameTitle);

        try
        {
            if (string.IsNullOrWhiteSpace(opts.DecompDir) || !Directory.Exists(opts.DecompDir))
            {
                return new SanitizeExportResult
                {
                    ExportDir = exportDir,
                    Logs = logs,
                    Success = false,
                    Error = $"Decomp directory not found: {opts.DecompDir}"
                };
            }

            // Safety guard: never allow exportDir to collide with DecompDir or anything under semantic/
            string normExport = Path.GetFullPath(exportDir).TrimEnd(Path.DirectorySeparatorChar);
            string normDecomp = Path.GetFullPath(opts.DecompDir).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(normExport, normDecomp, StringComparison.OrdinalIgnoreCase)
                || normExport.StartsWith(normDecomp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return new SanitizeExportResult
                {
                    ExportDir = exportDir,
                    Logs = logs,
                    Success = false,
                    Error = "Refusing to export inside the canonical semantic decomp directory."
                };
            }

            Log($"[export] Target: {exportDir}");
            Log($"[export] Source (read-only): {opts.DecompDir}");

            List<string> preservedCreditLines = ExtractPreservedCreditLines(Path.Combine(exportDir, "README.md"));
            bool skipForeignKf4 = !opts.GameTitle.Contains("King's Field", StringComparison.OrdinalIgnoreCase)
                && !opts.GameTitle.Contains("kf4", StringComparison.OrdinalIgnoreCase);

            PrepareEmptyExportTreePreservingGit(exportDir);

            int copiedCount = 0;

            // 1. Copy src/game (preferred) or src/ excluding Golem recomp-glue .cpp files
            string srcGameDir = Path.Combine(opts.DecompDir, "src", "game");
            if (Directory.Exists(srcGameDir))
            {
                copiedCount += CopyFilteredDirectory(srcGameDir, Path.Combine(exportDir, "src", "game"), skipGlue: false, skipForeignKf4);
            }
            else
            {
                string srcDir = Path.Combine(opts.DecompDir, "src");
                if (Directory.Exists(srcDir))
                {
                    copiedCount += CopyFilteredDirectory(srcDir, Path.Combine(exportDir, "src"), skipGlue: true, skipForeignKf4);
                }
            }

            // 2. Copy include/, config/, docs/, and optional bridge/
            foreach (string sub in new[] { "include", "config", "docs" })
            {
                string srcSub = Path.Combine(opts.DecompDir, sub);
                if (Directory.Exists(srcSub))
                {
                    copiedCount += CopyFilteredDirectory(srcSub, Path.Combine(exportDir, sub), skipGlue: false, skipForeignKf4);
                }
            }

            if (opts.IncludeBridge)
            {
                string bridgeDir = Path.Combine(opts.DecompDir, "bridge");
                if (Directory.Exists(bridgeDir))
                {
                    copiedCount += CopyFilteredDirectory(bridgeDir, Path.Combine(exportDir, "bridge"), skipGlue: false, skipForeignKf4);
                }
            }

            // 3. Copy whitelisted root files (omit stale Day-0 bootstrap snapshots)
            foreach (string rootFile in new[] { "LICENSE", "LICENSE.md" })
            {
                string srcFile = Path.Combine(opts.DecompDir, rootFile);
                if (File.Exists(srcFile) && !IsBlockedFile(rootFile))
                {
                    File.Copy(srcFile, Path.Combine(exportDir, rootFile), overwrite: true);
                    copiedCount++;
                }
            }

            Log($"[export] Copied {copiedCount} whitelisted file(s) (excluded baserom, asm, dataset, build, recomp glue, and template clutter).");

            // 4. Redact local paths ONLY in the exported copy
            int redactedPaths = RedactLocalPathsInExport(exportDir, Log);

            // 5. Write strict .gitignore, human-readable docs/GUIDE.md, and clean README.md
            await File.WriteAllTextAsync(Path.Combine(exportDir, ".gitignore"), BuildGitIgnoreContent(), new UTF8Encoding(false));
            string docsDir = Path.Combine(exportDir, "docs");
            Directory.CreateDirectory(docsDir);
            await File.WriteAllTextAsync(Path.Combine(docsDir, "GUIDE.md"), BuildHumanGuide(opts, exportDir), new UTF8Encoding(false));
            string readme = BuildCleanReadme(opts, exportDir, preservedCreditLines);
            await File.WriteAllTextAsync(Path.Combine(exportDir, "README.md"), readme, new UTF8Encoding(false));
            Log("[export] Generated strict .gitignore, docs/GUIDE.md, and clean-room README.md.");

            // 6. Initialize / stage with git
            bool gitInitialized = false;
            string? resolvedRemote = string.IsNullOrWhiteSpace(opts.RemoteUrl) ? null : opts.RemoteUrl.Trim();
            string? gitExe = FindGitExe();

            if (gitExe is not null)
            {
                if (!Directory.Exists(Path.Combine(exportDir, ".git")))
                {
                    var (rcInit, outInit, errInit) = await RunGitAsync(gitExe, exportDir, "init", "-b", "main");
                    if (rcInit == 0)
                    {
                        gitInitialized = true;
                        Log("[git] Initialized git repository on branch 'main'.");
                    }
                    else
                    {
                        Log($"[git] init failed (rc={rcInit}): {errInit.Trim()} {outInit.Trim()}".Trim());
                    }
                }
                else
                {
                    gitInitialized = true;
                    Log("[git] Using existing git repository.");
                }

                if (gitInitialized && !string.IsNullOrWhiteSpace(resolvedRemote))
                {
                    var (rcGet, _, _) = await RunGitAsync(gitExe, exportDir, "remote", "get-url", "origin");
                    var (rcRem, _, errRem) = rcGet == 0
                        ? await RunGitAsync(gitExe, exportDir, "remote", "set-url", "origin", resolvedRemote)
                        : await RunGitAsync(gitExe, exportDir, "remote", "add", "origin", resolvedRemote);
                    if (rcRem == 0)
                    {
                        Log($"[git] Remote 'origin' -> {resolvedRemote}");
                    }
                    else
                    {
                        Log($"[git] Warning setting remote: {errRem.Trim()}");
                    }
                }
                else if (gitInitialized)
                {
                    resolvedRemote = TryReadOriginRemote(exportDir);
                }

                if (gitInitialized)
                {
                    var (rcAdd, _, errAdd) = await RunGitAsync(gitExe, exportDir, "add", "-A");
                    if (rcAdd == 0)
                    {
                        Log("[git] Staged all clean exported files (git add -A).");
                    }
                    else
                    {
                        Log($"[git] git add -A failed (rc={rcAdd}): {errAdd.Trim()}");
                    }
                }
            }
            else
            {
                Log("[git] Git binary not found — files exported & sanitized without git staging.");
            }

            // 7. Run post-export sanitization audit
            SanitizeAuditReport audit = await AuditExportAsync(exportDir);
            LogAuditSummary(audit, Log);

            return new SanitizeExportResult
            {
                ExportDir = exportDir,
                RedactedPaths = redactedPaths,
                GitInitialized = gitInitialized,
                RemoteUrl = resolvedRemote,
                Audit = audit,
                Logs = logs,
                Success = audit.Passed,
                Error = audit.Passed ? null : "Sanitization audit flagged one or more issues. Review output before pushing."
            };
        }
        catch (Exception ex)
        {
            Log($"[error] {ex.Message}");
            return new SanitizeExportResult
            {
                ExportDir = exportDir,
                Logs = logs,
                Success = false,
                Error = ex.Message
            };
        }
    }

    public static async Task<SanitizeAuditReport> AuditExportAsync(string exportDir)
    {
        if (!Directory.Exists(exportDir))
        {
            return new SanitizeAuditReport();
        }

        List<string> relFiles = [];
        string? gitExe = FindGitExe();
        if (gitExe is not null && Directory.Exists(Path.Combine(exportDir, ".git")))
        {
            var (rc, stdout, _) = await RunGitAsync(gitExe, exportDir, "ls-files", "--cached");
            if (rc == 0)
            {
                relFiles = stdout
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => s.Length > 0)
                    .ToList();
            }
        }

        if (relFiles.Count == 0)
        {
            foreach (string full in Directory.EnumerateFiles(exportDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(exportDir, full).Replace('\\', '/');
                if (rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || rel.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    continue;
                relFiles.Add(rel);
            }
        }

        Dictionary<string, (int Count, long Bytes)> byDir = new(StringComparer.OrdinalIgnoreCase);
        List<string> binaryFiles = [];
        List<string> forbiddenFiles = [];
        List<(string File, string Match)> localPathHits = [];
        List<(string File, string Match)> usernameHits = [];
        List<(string File, string Match)> emailHits = [];
        List<(string File, string Match)> secretHits = [];
        long totalBytes = 0;

        string osUser = Environment.UserName ?? "";
        bool checkUser = osUser.Length >= 4 && !GenericUsernames.Contains(osUser);
        Regex? userRegex = checkUser
            ? new Regex(@"(?<![A-Za-z0-9_])" + Regex.Escape(osUser) + @"(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)
            : null;

        foreach (string rel in relFiles)
        {
            string diskPath = Path.Combine(exportDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(diskPath)) continue;

            string[] parts = rel.Split('/');
            string top = parts.Length > 1 ? parts[0] : "(root)";
            long sz = new FileInfo(diskPath).Length;
            totalBytes += sz;
            byDir[top] = byDir.TryGetValue(top, out var cur) ? (cur.Count + 1, cur.Bytes + sz) : (1, sz);

            if (parts.Take(Math.Max(0, parts.Length - 1)).Any(p => BlockedDirectories.Contains(p)) || IsBlockedFile(Path.GetFileName(rel)))
            {
                forbiddenFiles.Add(rel);
            }

            byte[] raw = await File.ReadAllBytesAsync(diskPath);
            if (Array.IndexOf(raw, (byte)0) >= 0)
            {
                binaryFiles.Add(rel);
                continue;
            }

            string text = Encoding.UTF8.GetString(raw);

            foreach (Match m in BareDrivePathRegex().Matches(text))
            {
                localPathHits.Add((rel, Truncate(m.Value, 100)));
            }
            foreach (Match m in BareUnixHomeRegex().Matches(text))
            {
                localPathHits.Add((rel, Truncate(m.Value, 100)));
            }

            if (userRegex is not null)
            {
                foreach (Match m in userRegex.Matches(text))
                {
                    usernameHits.Add((rel, m.Value));
                }
            }

            foreach (Match m in EmailRegex().Matches(text))
            {
                string email = m.Value;
                if (email.EndsWith("@users.noreply.github.com", StringComparison.OrdinalIgnoreCase)
                    || email.EndsWith("@example.com", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                emailHits.Add((rel, email));
            }

            foreach (Match m in SecretTokenRegex().Matches(text))
            {
                secretHits.Add((rel, Truncate(m.Value, 20) + "..."));
            }
        }

        return new SanitizeAuditReport
        {
            FileCount = relFiles.Count,
            TotalBytes = totalBytes,
            ByDirectory = byDir,
            BinaryFiles = binaryFiles,
            ForbiddenFiles = forbiddenFiles,
            LocalPathHits = localPathHits,
            UsernameHits = usernameHits,
            EmailHits = emailHits,
            SecretHits = secretHits
        };
    }

    public static async Task<GitPushResult> CommitAndPushAsync(
        string exportDir,
        string remoteUrl,
        string gameTitle,
        string? commitMessage = null,
        Action<string>? logCallback = null)
    {
        StringBuilder logBuf = new();
        void Log(string msg)
        {
            logBuf.AppendLine(msg);
            logCallback?.Invoke(msg);
        }

        if (string.IsNullOrWhiteSpace(exportDir) || !Directory.Exists(exportDir))
        {
            return new GitPushResult { Success = false, Error = "Export folder does not exist yet. Run 'Clean, Sanitize & Stage' first." };
        }

        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return new GitPushResult { Success = false, Error = "Enter a GitHub repository URL before pushing." };
        }

        string? gitExe = FindGitExe();
        if (gitExe is null)
        {
            return new GitPushResult { Success = false, Error = "Git executable was not found on this machine." };
        }

        SanitizeAuditReport audit = await AuditExportAsync(exportDir);
        LogAuditSummary(audit, Log);
        if (!audit.Passed)
        {
            return new GitPushResult
            {
                Success = false,
                Audit = audit,
                Output = logBuf.ToString().TrimEnd(),
                Error = "Sanitization audit failed — push aborted before committing."
            };
        }

        string trimmedRemote = remoteUrl.Trim();
        var (rcGet, _, _) = await RunGitAsync(gitExe, exportDir, "remote", "get-url", "origin");
        var (rcRem, _, errRem) = rcGet == 0
            ? await RunGitAsync(gitExe, exportDir, "remote", "set-url", "origin", trimmedRemote)
            : await RunGitAsync(gitExe, exportDir, "remote", "add", "origin", trimmedRemote);
        if (rcRem != 0)
        {
            return new GitPushResult
            {
                Success = false,
                Audit = audit,
                Output = logBuf.ToString().TrimEnd(),
                Error = $"Failed to set git remote 'origin': {errRem.Trim()}"
            };
        }

        // Set clean repo-local commit author from GitHub owner when local identity is not yet configured
        Match ghMatch = GitHubOwnerRepoRegex().Match(trimmedRemote);
        if (ghMatch.Success)
        {
            string owner = ghMatch.Groups[1].Value;
            var (rcName, outName, _) = await RunGitAsync(gitExe, exportDir, "config", "--local", "user.name");
            var (rcEmail, outEmail, _) = await RunGitAsync(gitExe, exportDir, "config", "--local", "user.email");
            if (rcName != 0 || string.IsNullOrWhiteSpace(outName))
            {
                await RunGitAsync(gitExe, exportDir, "config", "--local", "user.name", owner);
            }
            if (rcEmail != 0 || string.IsNullOrWhiteSpace(outEmail))
            {
                await RunGitAsync(gitExe, exportDir, "config", "--local", "user.email", $"{owner}@users.noreply.github.com");
            }
        }

        await RunGitAsync(gitExe, exportDir, "add", "-A");
        var (_, statusOut, _) = await RunGitAsync(gitExe, exportDir, "status", "--porcelain");
        bool committed = false;

        if (!string.IsNullOrWhiteSpace(statusOut))
        {
            string msg = string.IsNullOrWhiteSpace(commitMessage)
                ? $"Clean-room semantic C99 decompilation for {gameTitle}"
                : commitMessage.Trim();
            var (rcCommit, outCommit, errCommit) = await RunGitAsync(gitExe, exportDir, "commit", "-m", msg);
            if (!string.IsNullOrWhiteSpace(outCommit)) Log(outCommit.TrimEnd());
            if (!string.IsNullOrWhiteSpace(errCommit)) Log(errCommit.TrimEnd());
            if (rcCommit != 0)
            {
                return new GitPushResult
                {
                    Success = false,
                    Audit = audit,
                    Output = logBuf.ToString().TrimEnd(),
                    Error = $"git commit failed (rc={rcCommit})."
                };
            }
            committed = true;
        }
        else
        {
            Log("[git] Working tree already committed cleanly; pushing existing branch.");
        }

        var (rcPush, outPush, errPush) = await RunGitAsync(gitExe, exportDir, "push", "-u", "origin", "main");
        if (!string.IsNullOrWhiteSpace(outPush)) Log(outPush.TrimEnd());
        if (!string.IsNullOrWhiteSpace(errPush)) Log(errPush.TrimEnd());

        var (_, headHash, _) = await RunGitAsync(gitExe, exportDir, "rev-parse", "--short", "HEAD");
        string? shortHash = string.IsNullOrWhiteSpace(headHash) ? null : headHash.Trim();

        if (rcPush != 0)
        {
            return new GitPushResult
            {
                Success = false,
                Committed = committed,
                CommitHash = shortHash,
                Audit = audit,
                Output = logBuf.ToString().TrimEnd(),
                Error = $"git push failed (rc={rcPush})."
            };
        }

        Log($"[git] Push complete ({shortHash ?? "main"} -> {trimmedRemote}).");
        return new GitPushResult
        {
            Success = true,
            Committed = committed,
            CommitHash = shortHash,
            Audit = audit,
            Output = logBuf.ToString().TrimEnd()
        };
    }

    internal static void PrepareEmptyExportTreePreservingGit(string exportDir)
    {
        if (!Directory.Exists(exportDir))
        {
            Directory.CreateDirectory(exportDir);
            return;
        }

        foreach (string file in Directory.EnumerateFiles(exportDir, "*", SearchOption.TopDirectoryOnly))
        {
            File.Delete(file);
        }

        foreach (string dir in Directory.EnumerateDirectories(exportDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(dir);
            if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)) continue;
            Directory.Delete(dir, recursive: true);
        }
    }

    internal static int CopyFilteredDirectory(string srcDir, string dstDir, bool skipGlue, bool skipForeignKf4)
    {
        int count = 0;
        Directory.CreateDirectory(dstDir);

        foreach (string subDir in Directory.EnumerateDirectories(srcDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(subDir);
            if (BlockedDirectories.Contains(name)) continue;
            if (skipForeignKf4 && string.Equals(name, "kf4", StringComparison.OrdinalIgnoreCase)) continue;
            count += CopyFilteredDirectory(subDir, Path.Combine(dstDir, name), skipGlue, skipForeignKf4);
        }

        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (IsBlockedFile(name)) continue;
            if (SkippedExportClutterFiles.Contains(name)) continue;
            if (skipForeignKf4 && name.StartsWith("kf4_", StringComparison.OrdinalIgnoreCase)) continue;
            if (skipGlue && SkippedRecompGlueFiles.Contains(name)) continue;
            File.Copy(file, Path.Combine(dstDir, name), overwrite: true);
            count++;
        }

        return count;
    }

    internal static bool IsBlockedFile(string fileName)
    {
        string ext = Path.GetExtension(fileName);
        if (BlockedExtensions.Contains(ext)) return true;
        foreach (string prefix in BlockedFilePrefixes)
        {
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static int RedactLocalPathsInExport(string exportDir, Action<string> log)
    {
        int totalRedactions = 0;

        foreach (string file in Directory.EnumerateFiles(exportDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(exportDir, file).Replace('\\', '/');
            if (rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!RedactableTextExtensions.Contains(Path.GetExtension(file))) continue;

            string original = File.ReadAllText(file);
            int fileCount = 0;

            string updated = BacktickDrivePathRegex().Replace(original, m =>
            {
                fileCount++;
                return "`" + FormatRedactedPath(m.Groups[1].Value) + "`";
            });

            updated = BacktickUnixHomeRegex().Replace(updated, m =>
            {
                fileCount++;
                return "`" + FormatRedactedPath(m.Groups[1].Value) + "`";
            });

            updated = BareDrivePathRegex().Replace(updated, m =>
            {
                fileCount++;
                return FormatRedactedPath(m.Value);
            });

            updated = BareUnixHomeRegex().Replace(updated, m =>
            {
                fileCount++;
                return FormatRedactedPath(m.Value);
            });

            if (fileCount > 0 && updated != original)
            {
                File.WriteAllText(file, updated, new UTF8Encoding(false));
                totalRedactions += fileCount;
                log($"[sanitize] Redacted {fileCount} local path(s) in {rel}");
            }
        }

        if (totalRedactions == 0)
        {
            log("[sanitize] 0 local paths needed redaction.");
        }

        return totalRedactions;
    }

    private static string FormatRedactedPath(string rawPath)
    {
        string trimmed = rawPath.TrimEnd('/', '\\');
        int lastSep = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        string tail = lastSep >= 0 && lastSep + 1 < trimmed.Length ? trimmed[(lastSep + 1)..] : "";
        return string.IsNullOrWhiteSpace(tail) ? "<local-path>" : $"<path/to/{tail}>";
    }

    private static string BuildGitIgnoreContent() => """
        # Retail binaries & disc images
        baserom/
        *.iso
        *.bin
        *.cue
        *.rom
        *.elf
        *.irx
        *.img
        *.chd
        *.z64
        *.v64
        *.n64
        SLUS_*
        SCUS_*
        SLES_*
        SLPS_*
        SLPM_*

        # Raw disassemblies & datasets
        asm/
        *.s
        dataset/
        *.jsonl

        # Recomp & build outputs
        recomp/
        build/
        *.o
        *.obj
        *.a
        *.lib
        *.exe
        *.dll
        *.pdb
        *.ld

        # Local OS / Python / IDE files
        .DS_Store
        Thumbs.db
        __pycache__/
        *.pyc
        .vscode/
        .idea/
        """.Replace("\r\n", "\n");

    private sealed record SubsystemEntry(string Name, int FileCount, string Description, List<string> SampleFunctions);

    private static List<string> ExtractPreservedCreditLines(string readmePath)
    {
        var preserved = new List<string>();
        if (!File.Exists(readmePath)) return preserved;
        try
        {
            foreach (string rawLine in File.ReadLines(readmePath))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Contains("Vibe Coded by", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("Vibe coded by", StringComparison.OrdinalIgnoreCase))
                {
                    preserved.Add(trimmed);
                }
            }
        }
        catch { }
        return preserved;
    }

    private static List<SubsystemEntry> ScanSubsystemsForDocs(string exportDir)
    {
        var entries = new List<SubsystemEntry>();
        string srcGame = Path.Combine(exportDir, "src", "game");
        string srcRoot = Directory.Exists(srcGame) ? srcGame : Path.Combine(exportDir, "src");
        if (!Directory.Exists(srcRoot)) return entries;

        foreach (string dir in Directory.EnumerateDirectories(srcRoot, "*", SearchOption.TopDirectoryOnly)
                     .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(dir);
            List<string> cFiles = Directory.EnumerateFiles(dir, "*.c", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (cFiles.Count == 0) continue;

            var samples = new List<string>();
            foreach (string cf in cFiles.Take(6))
            {
                try
                {
                    string txt = File.ReadAllText(cf);
                    foreach (Match m in GuidePublicFuncRegex().Matches(txt))
                    {
                        string fn = m.Groups[1].Value;
                        if (fn is "if" or "while" or "for" or "switch" or "else" or "return" or "sizeof") continue;
                        if (!samples.Contains(fn, StringComparer.Ordinal))
                        {
                            samples.Add(fn);
                            if (samples.Count >= 3) break;
                        }
                    }
                }
                catch { }
                if (samples.Count >= 3) break;
            }

            string desc = SubsystemDescriptions.TryGetValue(name, out string? known)
                ? known
                : $"{char.ToUpperInvariant(name[0])}{name[1..]} subsystem routines and state";
            entries.Add(new SubsystemEntry(name, cFiles.Count, desc, samples));
        }

        return entries;
    }

    private static string BuildHumanGuide(SanitizeExportOptions opts, string exportDir)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {opts.GameTitle} — Explorer's Guide");
        sb.AppendLine();
        sb.AppendLine($"A plain-English map of the **{opts.GameTitle}** semantic C99 codebase for researchers, modders, and contributors.");
        sb.AppendLine();

        string summaryPath = Path.Combine(exportDir, "docs", "progress", "summary.json");
        if (File.Exists(summaryPath))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
                JsonElement root = doc.RootElement;
                sb.AppendLine("## Quick Stats");
                sb.AppendLine();
                if (root.TryGetProperty("authored_c", out JsonElement ac))
                {
                    int files = ac.TryGetProperty("files", out var v1) ? v1.GetInt32() : 0;
                    int lines = ac.TryGetProperty("lines", out var v2) ? v2.GetInt32() : 0;
                    int lint = ac.TryGetProperty("lint_findings", out var v3) ? v3.GetInt32() : 0;
                    sb.AppendLine($"- **Source Units:** `{files}` C99 files (`{lines:N0}` lines, `{lint}` readability lint findings)");
                }
                if (root.TryGetProperty("measures", out JsonElement meas))
                {
                    int matchedFns = meas.TryGetProperty("matched_functions", out var m1) ? m1.GetInt32() : 0;
                    int namedFns = meas.TryGetProperty("named_functions", out var m2) ? m2.GetInt32() : 0;
                    sb.AppendLine($"- **Functions & Symbols:** `{matchedFns:N0}` lifted functions / `{namedFns:N0}` named symbols");
                }
                if (root.TryGetProperty("readability", out JsonElement read))
                {
                    int structs = read.TryGetProperty("recovered_structs", out var r1) ? r1.GetInt32() : 0;
                    int fields = read.TryGetProperty("named_fields", out var r2) ? r2.GetInt32() : 0;
                    int globals = read.TryGetProperty("named_globals", out var r3) ? r3.GetInt32() : 0;
                    sb.AppendLine($"- **Recovered Types:** `{structs:N0}` structs, `{fields:N0}` named fields, `{globals:N0}` named globals");
                }
                sb.AppendLine();
            }
            catch { }
        }

        List<SubsystemEntry> subsystems = ScanSubsystemsForDocs(exportDir);
        if (subsystems.Count > 0)
        {
            sb.AppendLine("## Where to Find Things (`src/game/`)");
            sb.AppendLine();
            sb.AppendLine("| Subsystem | Files | What It Controls | Example Entry Points |");
            sb.AppendLine("|---|---:|---|---|");
            foreach (SubsystemEntry s in subsystems)
            {
                string ex = s.SampleFunctions.Count > 0
                    ? string.Join(", ", s.SampleFunctions.Select(f => $"`{f}`"))
                    : "—";
                sb.AppendLine($"| [`{s.Name}/`](../src/game/{s.Name}/) | {s.FileCount} | {s.Description} | {ex} |");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Repository Layout Explained");
        sb.AppendLine();
        sb.AppendLine("- **`src/game/`** — The readable C99 game code, organized by subsystem folder. Every file is standard C99 with named functions, structs, and fields.");
        sb.AppendLine("- **`include/`** — Header files (`*.h`) defining recovered game structs, constants, and function prototypes, mirroring `src/game/`.");
        sb.AppendLine("- **`config/symbol_addrs.txt`** — Master address-to-name map (`Symbol = 0xADDR;`) for every function and global variable. Ideal for importing into Ghidra or Binary Ninja.");
        if (Directory.Exists(Path.Combine(exportDir, "bridge")))
        {
            sb.AppendLine("- **`bridge/`** — Auto-generated ABI glue (`semantic_bridge.c` / `.h`) that connects these C99 functions to a local static recompiler. You do **not** need to read or edit these files to understand the game.");
        }
        sb.AppendLine("- **`docs/`** — Progress telemetry (`progress/`), hardware/memory documentation, and this guide.");
        sb.AppendLine();

        sb.AppendLine("## Browsing & Local Syntax Check");
        sb.AppendLine();
        sb.AppendLine("- **Search a function or global address:** look up any name in `config/symbol_addrs.txt` (or `config/functions_catalog.json`).");
        sb.AppendLine("- **Compile-check any C file locally** (requires Clang):");
        sb.AppendLine();
        sb.AppendLine("```sh");
        sb.AppendLine("clang -std=gnu99 -fsyntax-only -Wall -Wextra -Werror -Iinclude -Isrc/game src/game/<subsystem>/<file>.c");
        sb.AppendLine("```");
        sb.AppendLine();

        return sb.ToString().Replace("\r\n", "\n");
    }

    private static int MeasureBadgeSegmentWidth(string text)
    {
        if (string.IsNullOrEmpty(text)) return 28;
        double sum = 0.0;
        foreach (char ch in text)
        {
            if ("iIl1.,:;|!'".Contains(ch))
                sum += 4.0;
            else if ("mwMW@%".Contains(ch))
                sum += 9.5;
            else if (char.IsUpper(ch))
                sum += 7.5;
            else
                sum += 6.5;
        }
        return Math.Max(28, (int)Math.Ceiling(sum) + 12);
    }

    private static string EscapeXml(string text)
        => text
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);

    private static string BuildBadgeSvg(string label, string value, string hexColor)
    {
        int lw = MeasureBadgeSegmentWidth(label);
        int vw = MeasureBadgeSegmentWidth(value);
        int totalW = lw + vw;
        string lx = (lw / 2.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        string vx = (lw + (vw / 2.0)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        string safeLabel = EscapeXml(label);
        string safeValue = EscapeXml(value);
        string safeColor = EscapeXml(hexColor);
        string title = $"{safeLabel}: {safeValue}";

        return $"""
            <svg xmlns="http://www.w3.org/2000/svg" width="{totalW}" height="20" role="img" aria-label="{title}">
              <title>{title}</title>
              <linearGradient id="s" x2="0" y2="100%">
                <stop offset="0" stop-color="#bbb" stop-opacity=".1"/>
                <stop offset="1" stop-opacity=".1"/>
              </linearGradient>
              <clipPath id="r">
                <rect width="{totalW}" height="20" rx="3" fill="#fff"/>
              </clipPath>
              <g clip-path="url(#r)">
                <rect width="{lw}" height="20" fill="#555"/>
                <rect x="{lw}" width="{vw}" height="20" fill="{safeColor}"/>
                <rect width="{totalW}" height="20" fill="url(#s)"/>
              </g>
              <g fill="#fff" text-anchor="middle" font-family="Verdana,Geneva,DejaVu Sans,sans-serif" font-size="11">
                <text x="{lx}" y="15" fill="#010101" fill-opacity=".3">{safeLabel}</text>
                <text x="{lx}" y="14">{safeLabel}</text>
                <text x="{vx}" y="15" fill="#010101" fill-opacity=".3">{safeValue}</text>
                <text x="{vx}" y="14">{safeValue}</text>
              </g>
            </svg>
            """.Replace("\r\n", "\n") + "\n";
    }

    private static string BuildCleanReadme(
        SanitizeExportOptions opts,
        string exportDir,
        IReadOnlyList<string>? preservedCreditLines = null)
    {
        StringBuilder sb = new();
        sb.AppendLine($"# {opts.GameTitle} ({opts.PlatformId.ToUpperInvariant()}) — Semantic C99 Decompilation");
        sb.AppendLine();

        string summaryPath = Path.Combine(exportDir, "docs", "progress", "summary.json");
        int files = 0, lines = 0, lint = 0, matchedFns = 0, namedFns = 0, structs = 0, fields = 0, globals = 0;
        double codePct = 0.0;
        bool hasSummary = false;

        if (File.Exists(summaryPath))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
                JsonElement root = doc.RootElement;
                hasSummary = true;
                if (root.TryGetProperty("authored_c", out JsonElement ac))
                {
                    files = ac.TryGetProperty("files", out var v1) ? v1.GetInt32() : 0;
                    lines = ac.TryGetProperty("lines", out var v2) ? v2.GetInt32() : 0;
                    lint = ac.TryGetProperty("lint_findings", out var v3) ? v3.GetInt32() : 0;
                }
                if (root.TryGetProperty("measures", out JsonElement meas))
                {
                    matchedFns = meas.TryGetProperty("matched_functions", out var m1) ? m1.GetInt32() : 0;
                    namedFns = meas.TryGetProperty("named_functions", out var m2) ? m2.GetInt32() : 0;
                    codePct = meas.TryGetProperty("complete_code_percent", out var m3)
                        ? Math.Clamp(m3.GetDouble(), 0.0, 100.0)
                        : 0.0;
                }
                if (root.TryGetProperty("readability", out JsonElement read))
                {
                    structs = read.TryGetProperty("recovered_structs", out var r1) ? r1.GetInt32() : 0;
                    fields = read.TryGetProperty("named_fields", out var r2) ? r2.GetInt32() : 0;
                    globals = read.TryGetProperty("named_globals", out var r3) ? r3.GetInt32() : 0;
                }
            }
            catch { }
        }

        if (hasSummary)
        {
            string progressDir = Path.Combine(exportDir, "docs", "progress");
            Directory.CreateDirectory(progressDir);
            UTF8Encoding utf8NoBom = new(false);

            string pctText = $"{codePct:0.#}%";
            string progHex = codePct >= 100.0 ? "#4c1" : (codePct > 0 ? "#007ec6" : "#9f9f9f");
            File.WriteAllText(
                Path.Combine(progressDir, "badge-progress.svg"),
                BuildBadgeSvg("Progress Status", pctText, progHex),
                utf8NoBom);
            sb.AppendLine("![Progress Status](docs/progress/badge-progress.svg)");

            if (namedFns > 0)
            {
                File.WriteAllText(
                    Path.Combine(progressDir, "badge-named.svg"),
                    BuildBadgeSvg("Named Symbols", "100%", "#4c1"),
                    utf8NoBom);
                sb.AppendLine("![Named Symbols](docs/progress/badge-named.svg)");
            }
            if (structs > 0)
            {
                File.WriteAllText(
                    Path.Combine(progressDir, "badge-structs.svg"),
                    BuildBadgeSvg("Structs", "100%", "#4c1"),
                    utf8NoBom);
                sb.AppendLine("![Structs](docs/progress/badge-structs.svg)");
            }
        }
        if (preservedCreditLines is not null)
        {
            foreach (string line in preservedCreditLines.Where(l => l.StartsWith("![", StringComparison.Ordinal)))
            {
                sb.AppendLine(line);
            }
        }
        sb.AppendLine();

        if (preservedCreditLines is not null)
        {
            var proseCredits = preservedCreditLines.Where(l => !l.StartsWith("![", StringComparison.Ordinal)).ToList();
            if (proseCredits.Count > 0)
            {
                foreach (string line in proseCredits) sb.AppendLine(line);
                sb.AppendLine();
            }
        }

        sb.AppendLine($"Clean-room semantic C99 decompilation, recovered type definitions, symbol maps, and hardware documentation for **{opts.GameTitle}**.");
        sb.AppendLine();
        sb.AppendLine("> **Start Here:** New to this codebase? Read the plain-English **[Explorer's Guide (`docs/GUIDE.md`)](docs/GUIDE.md)** to jump straight to gameplay, combat, menu, audio, or save code.");
        sb.AppendLine();

        if (hasSummary)
        {
            sb.AppendLine("## Current Progress");
            sb.AppendLine();
            sb.AppendLine($"- **C99 Source Units:** `{files}` clean files (`{lines:N0}` lines, `{lint}` lint findings)");
            sb.AppendLine($"- **Functions & Symbols:** `{matchedFns:N0}` semantic C99 functions / `{namedFns:N0}` named symbols");
            sb.AppendLine($"- **Recovered Types:** `{structs:N0}` structs / `{fields:N0}` named fields / `{globals:N0}` named globals");
            sb.AppendLine();
        }

        List<SubsystemEntry> subsystems = ScanSubsystemsForDocs(exportDir);
        if (subsystems.Count > 0)
        {
            sb.AppendLine("## Subsystem Map (`src/game/`)");
            sb.AppendLine();
            sb.AppendLine("| Folder | Files | Purpose |");
            sb.AppendLine("|---|---:|---|");
            foreach (SubsystemEntry s in subsystems)
            {
                sb.AppendLine($"| [`src/game/{s.Name}/`](src/game/{s.Name}/) | {s.FileCount} | {s.Description} |");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Repository Structure");
        sb.AppendLine();
        if (Directory.Exists(Path.Combine(exportDir, "src", "game")))
            sb.AppendLine("- `src/game/` — Clean-room semantic C99 source units organized by subsystem");
        else if (Directory.Exists(Path.Combine(exportDir, "src")))
            sb.AppendLine("- `src/` — Clean-room semantic C99 source units");
        if (Directory.Exists(Path.Combine(exportDir, "include")))
            sb.AppendLine("- `include/` — Game, engine, and subsystem header files");
        if (Directory.Exists(Path.Combine(exportDir, "config")))
            sb.AppendLine("- `config/` — Symbol tables (`symbol_addrs.txt`), function catalogs, and override manifests");
        if (Directory.Exists(Path.Combine(exportDir, "docs")))
            sb.AppendLine("- `docs/` — Explorer's Guide (`GUIDE.md`), architecture notes, hardware atlases, and progress badges");
        if (Directory.Exists(Path.Combine(exportDir, "bridge")))
            sb.AppendLine("- `bridge/` — Auto-generated ABI glue connecting C99 units to a local recompiler (no manual editing needed)");
        sb.AppendLine();

        sb.AppendLine("## Legal & Clean-Room Notice");
        sb.AppendLine();
        sb.AppendLine("This repository contains **no copyrighted game assets, retail binaries, raw disassembly, static recompilation output, or console SDK files**.");

        string? baseromFile = FindPrimaryBaseromFile(opts.DecompDir);
        if (baseromFile is not null)
        {
            var (size, sha1, sha256) = ComputeHashes(baseromFile);
            string fileName = Path.GetFileName(baseromFile);
            sb.AppendLine();
            sb.AppendLine($"To verify or build locally, supply your own legally dumped copy of **{opts.GameTitle}** (`{fileName}`):");
            sb.AppendLine();
            sb.AppendLine($"- **Size:** `{size:N0}` bytes");
            sb.AppendLine($"- **SHA-1:** `{sha1}`");
            sb.AppendLine($"- **SHA-256:** `{sha256}`");
        }

        return sb.ToString().Replace("\r\n", "\n");
    }

    private static string? FindPrimaryBaseromFile(string decompDir)
    {
        string baseromDir = Path.Combine(decompDir, "baserom");
        if (!Directory.Exists(baseromDir)) return null;

        List<string> files = Directory.EnumerateFiles(baseromDir, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count == 0) return null;

        foreach (string f in files)
        {
            string name = Path.GetFileName(f);
            if (BlockedFilePrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                return f;
        }

        string? nonRom = files.FirstOrDefault(f => !Path.GetExtension(f).Equals(".rom", StringComparison.OrdinalIgnoreCase));
        return nonRom ?? files[0];
    }

    private static (long Size, string Sha1, string Sha256) ComputeHashes(string filePath)
    {
        long size = new FileInfo(filePath).Length;
        using FileStream fs = File.OpenRead(filePath);
        using SHA1 sha1 = SHA1.Create();
        using SHA256 sha256 = SHA256.Create();

        byte[] buf = new byte[81920];
        int read;
        while ((read = fs.Read(buf, 0, buf.Length)) > 0)
        {
            sha1.TransformBlock(buf, 0, read, null, 0);
            sha256.TransformBlock(buf, 0, read, null, 0);
        }
        sha1.TransformFinalBlock([], 0, 0);
        sha256.TransformFinalBlock([], 0, 0);

        return (
            size,
            Convert.ToHexString(sha1.Hash!).ToLowerInvariant(),
            Convert.ToHexString(sha256.Hash!).ToLowerInvariant());
    }

    private static void LogAuditSummary(SanitizeAuditReport audit, Action<string> log)
    {
        double mib = audit.TotalBytes / (1024.0 * 1024.0);
        log($"[audit] Files: {audit.FileCount} ({mib:F2} MiB)");
        foreach (var kv in audit.ByDirectory.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            log($"[audit]   {kv.Key,-10}: {kv.Value.Count,4} file(s) ({kv.Value.Bytes / 1024.0:F1} KiB)");
        }
        log($"[audit] Checks -> binary={audit.BinaryFiles.Count}, forbidden={audit.ForbiddenFiles.Count}, paths={audit.LocalPathHits.Count}, user={audit.UsernameHits.Count}, emails={audit.EmailHits.Count}, secrets={audit.SecretHits.Count}");

        foreach (string f in audit.BinaryFiles.Take(5)) log($"[audit][FAIL] Binary file (NUL byte): {f}");
        foreach (string f in audit.ForbiddenFiles.Take(5)) log($"[audit][FAIL] Forbidden item: {f}");
        foreach (var (f, m) in audit.LocalPathHits.Take(5)) log($"[audit][FAIL] Local path in {f}: {m}");
        foreach (var (f, m) in audit.UsernameHits.Take(5)) log($"[audit][FAIL] Username in {f}: {m}");
        foreach (var (f, m) in audit.EmailHits.Take(5)) log($"[audit][FAIL] Email in {f}: {m}");
        foreach (var (f, m) in audit.SecretHits.Take(5)) log($"[audit][FAIL] Secret in {f}: {m}");
        log(audit.Passed ? "[audit] PASS — Clean & ready to push." : "[audit] BLOCKED — Fix flagged items before pushing.");
    }

    private static (int ExitCode, string StdOut, string StdErr) RunGitSync(string gitExe, string workDir, params string[] args)
    {
        var psi = CreateGitStartInfo(gitExe, workDir, args);
        using var proc = Process.Start(psi);
        if (proc is null) return (-1, "", "Failed to launch git.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }

    internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(string gitExe, string workDir, params string[] args)
    {
        var psi = CreateGitStartInfo(gitExe, workDir, args);
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await outTask, await errTask);
    }

    private static ProcessStartInfo CreateGitStartInfo(string gitExe, string workDir, string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = gitExe,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string arg in args) psi.ArgumentList.Add(arg);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        return psi;
    }

    private static string Truncate(string s, int maxLen) => s.Length <= maxLen ? s : s[..maxLen] + "...";
}
