using System.Text;
using System.Text.Json;
using DecompObserver.Models;
using Golem.Sync;

namespace DecompObserver.Services;

public sealed class PublishedManifestMetadata
{
    public string GameKey { get; set; } = "";
    public string RawTitle { get; set; } = "";
    public string DisplayTitle { get; set; } = "";
    public string Platform { get; set; } = "";
    public string RepoName { get; set; } = "";
    public string RepoUrl { get; set; } = "";
    public bool IsFork { get; set; }
    public bool IsPlayable { get; set; }
    public string? UpstreamUrl { get; set; }
    public string LastSyncedUtc { get; set; } = "";
}

public sealed class PublishedStageResult
{
    public bool Success { get; init; }
    public string PublishedDir { get; init; } = "";
    public int DecompFilesCopied { get; init; }
    public int PcPortFilesCopied { get; init; }
    public SanitizeAuditReport Audit { get; init; } = new();
    public List<string> Logs { get; init; } = [];
    public string? Error { get; init; }
}

public static class PublishedWorkspaceService
{
    public const string ManifestFileName = ".golem-published.json";

    private static readonly Dictionary<string, string[]> KnownRepoAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["evergrace-golem"] = ["evergrace"],
        ["jfg64-golem"] = ["jet-force-gemini", "jet-force-gemini-u"],
        ["twine64-golem"] = ["007-the-world-is-not-enough"],
        ["armorines64-golem"] = ["armorines-project-s-w-a-r-m", "armorines-project-s-w-a-r-m-u"],
        ["bodyharvest64-golem"] = ["body-harvest", "body-harvest-u"],
        ["cvlod64-golem"] = ["castlevania-legacy-of-darkness", "castlevania-legacy-of-darkness-u"],
        ["kabus22-golem"] = ["kabus-22", "kabus22"],
        ["kf4ps2-golem"] = ["king-s-field-iv", "kings-field-iv", "king-s-field-4", "kings-field-4", "king-s-field-the-ancient-city"],
        ["mrfhps2-golem"] = ["michigan-report-from-hell", "michigan-report-from-hell-europe-en-fr-es-it"],
        ["midgard98-golem"] = ["midgard", "midgard-english-v1-0"],
        ["sh1ps1-golem"] = ["silent-hill", "silent-hill-usa"]
    };

    private static readonly HashSet<string> PcPortSkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", "bin", "obj", "build", "out", "deploy", "releases", "userdata", "roms", "__pycache__",
        "recomp", "asm", "baserom", "dataset", "assets"
    };

    private static readonly HashSet<string> PcPortAllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".h", ".cpp", ".hpp", ".cc", ".cxx", ".ixx",
        ".cmake", ".txt", ".md", ".json", ".toml", ".yaml", ".yml",
        ".ini", ".cfg", ".rc", ".def", ".sh", ".ps1", ".py", ".bat", ".gitignore"
    };

    public static string GetPublishedRoot(string hubRoot)
    {
        if (!string.IsNullOrWhiteSpace(hubRoot))
        {
            string? parentDir = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(hubRoot));
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                string sharedPublished = Path.Combine(parentDir, "Shared", "Published");
                if (Directory.Exists(sharedPublished))
                {
                    return sharedPublished;
                }
            }
        }
        return Path.Combine(hubRoot, "Published");
    }

    public static List<PublishedRepoInfo> ScanPublishedRepos(string hubRoot)
    {
        var results = new List<PublishedRepoInfo>();
        if (string.IsNullOrWhiteSpace(hubRoot)) return results;

        string root = GetPublishedRoot(hubRoot);
        if (!Directory.Exists(root)) return results;

        foreach (string dir in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
        {
            string folderName = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(folderName) || folderName.StartsWith('.')) continue;

            PublishedManifestMetadata? meta = TryLoadManifest(dir);
            string? remote = !string.IsNullOrWhiteSpace(meta?.RepoUrl)
                ? meta!.RepoUrl.Trim()
                : PublishSanitizerService.TryReadOriginRemote(dir);

            if (string.IsNullOrWhiteSpace(remote) && meta is null)
            {
                continue;
            }

            string repoName = !string.IsNullOrWhiteSpace(meta?.RepoName) ? meta!.RepoName.Trim() : folderName;
            string repoUrl = NormalizeGitHubWebUrl(remote ?? "");

            bool hasDecomp = Directory.Exists(Path.Combine(dir, "decomp"))
                || Directory.Exists(Path.Combine(dir, "src", "game"))
                || Directory.Exists(Path.Combine(dir, "config"));
            bool hasPcPort = Directory.Exists(Path.Combine(dir, "pc-port"));

            results.Add(new PublishedRepoInfo
            {
                GameKey = !string.IsNullOrWhiteSpace(meta?.GameKey)
                    ? meta!.GameKey.Trim()
                    : DeriveGameKeyFromRepoName(repoName),
                RawTitle = meta?.RawTitle ?? "",
                DisplayTitle = meta?.DisplayTitle ?? "",
                Platform = meta?.Platform ?? "",
                RepoName = repoName,
                RepoUrl = repoUrl,
                LocalPublishedDir = dir,
                HasDecompFolder = hasDecomp,
                HasPcPortFolder = hasPcPort,
                IsFork = meta?.IsFork == true,
                IsPlayable = meta?.IsPlayable == true,
                UpstreamUrl = meta?.UpstreamUrl,
                LastSyncedUtc = meta?.LastSyncedUtc ?? ""
            });
        }

        return results;
    }

    public static void AttachPublishedRepos(string hubRoot, IList<UnifiedGameEntry> entries)
    {
        if (entries.Count == 0) return;
        List<PublishedRepoInfo> repos = ScanPublishedRepos(hubRoot);
        if (repos.Count == 0) return;

        foreach (UnifiedGameEntry entry in entries)
        {
            entry.PublishedRepo = MatchEntry(entry, repos);
        }
    }

    public static PublishedRepoInfo? MatchEntry(UnifiedGameEntry entry, IReadOnlyList<PublishedRepoInfo> repos)
    {
        if (repos.Count == 0) return null;
        string cleanSlug = PublishSanitizerService.GetGameSlug(entry.DisplayTitle);
        string rawSlug = PublishSanitizerService.GetGameSlug(entry.RawTitle);

        foreach (PublishedRepoInfo repo in repos)
        {
            if (!string.IsNullOrWhiteSpace(repo.GameKey)
                && (string.Equals(repo.GameKey, entry.GameKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(repo.GameKey, cleanSlug, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(repo.GameKey, rawSlug, StringComparison.OrdinalIgnoreCase)))
            {
                return repo;
            }

            if (KnownRepoAliases.TryGetValue(repo.RepoName, out string[]? aliases))
            {
                if (aliases.Any(a =>
                    string.Equals(a, entry.GameKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(a, cleanSlug, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(a, rawSlug, StringComparison.OrdinalIgnoreCase)))
                {
                    return repo;
                }
            }

            string repoSlug = repo.RepoName.EndsWith("-golem", StringComparison.OrdinalIgnoreCase)
                ? repo.RepoName[..^"-golem".Length]
                : repo.RepoName;
            if (!string.IsNullOrWhiteSpace(repoSlug)
                && (string.Equals(repoSlug, entry.GameKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(repoSlug, cleanSlug, StringComparison.OrdinalIgnoreCase)))
            {
                return repo;
            }
        }

        return null;
    }

    public static async Task<PublishedStageResult> StageUnifiedWorkspaceAsync(
        string hubRoot,
        UnifiedGameEntry game,
        string repoName,
        string repoUrl,
        bool isFork = false,
        string? upstreamUrl = null,
        Action<string>? logCallback = null)
    {
        var logs = new List<string>();
        void Log(string msg)
        {
            logs.Add(msg);
            logCallback?.Invoke(msg);
        }

        string safeRepoName = PublishSanitizerService.GetGameSlug(repoName);
        string pubDir = Path.Combine(GetPublishedRoot(hubRoot), safeRepoName);

        try
        {
            Directory.CreateDirectory(pubDir);

            // Stage clean semantic decomp folders at repo root if repo already uses root layout,
            // or under decomp/ if repo already uses split decomp/ + pc-port/ layout.
            int decompCopied = 0;
            string? decompDir = game.Snapshot?.DecompDir;
            if (!string.IsNullOrWhiteSpace(decompDir) && Directory.Exists(decompDir))
            {
                bool skipForeignKf4 = !game.DisplayTitle.Contains("King's Field", StringComparison.OrdinalIgnoreCase)
                    && !game.DisplayTitle.Contains("kf4", StringComparison.OrdinalIgnoreCase);
                bool useSplitDecompDir = Directory.Exists(Path.Combine(pubDir, "decomp"));
                string destDecomp = useSplitDecompDir ? Path.Combine(pubDir, "decomp") : pubDir;
                if (useSplitDecompDir)
                {
                    CleanDirectoryContents(destDecomp);
                }

                foreach (string sub in new[] { "src", "include", "config", "docs", "bridge" })
                {
                    string destSub = Path.Combine(destDecomp, sub);
                    if (!useSplitDecompDir)
                    {
                        CleanDirectoryContents(destSub);
                    }
                    string srcSub = Path.Combine(decompDir, sub);
                    if (Directory.Exists(srcSub))
                    {
                        decompCopied += PublishSanitizerService.CopyFilteredDirectory(
                            srcSub,
                            destSub,
                            skipGlue: sub == "src",
                            skipForeignKf4);
                    }
                }
                string relLabel = useSplitDecompDir ? $"Published/{safeRepoName}/decomp/" : $"Published/{safeRepoName}/";
                Log($"[published] Staged {decompCopied} clean semantic decomp file(s) -> {relLabel}");
            }

            int pcPortCopied = 0;
            string? pcPortDir = game.Snapshot?.PcPortDir;
            if (string.IsNullOrWhiteSpace(pcPortDir) || !Directory.Exists(pcPortDir))
            {
                string fallbackPort = Path.Combine(hubRoot, "pc port", game.RawTitle);
                if (Directory.Exists(fallbackPort)) pcPortDir = fallbackPort;
            }

            if (!string.IsNullOrWhiteSpace(pcPortDir) && Directory.Exists(pcPortDir))
            {
                string destPort = Path.Combine(pubDir, "pc-port");
                CleanDirectoryContents(destPort);
                pcPortCopied = CopyCleanPcPortDirectory(pcPortDir, destPort);
                Log($"[published] Staged {pcPortCopied} clean PC port & mod file(s) -> Published/{safeRepoName}/pc-port/");
            }

            int redacted = PublishSanitizerService.RedactLocalPathsInExport(pubDir, Log);
            if (redacted > 0)
            {
                Log($"[published] Redacted {redacted} local path(s).");
            }

            string gitIgnorePath = Path.Combine(pubDir, ".gitignore");
            if (!File.Exists(gitIgnorePath))
            {
                await File.WriteAllTextAsync(gitIgnorePath, BuildUnifiedGitIgnore(), new UTF8Encoding(false));
            }

            string rootLicense = Path.Combine(hubRoot, "LICENSE");
            string pubLicense = Path.Combine(pubDir, "LICENSE");
            if (!File.Exists(pubLicense) && !File.Exists(Path.Combine(pubDir, "LICENSE.md")) && File.Exists(rootLicense))
            {
                File.Copy(rootLicense, pubLicense, overwrite: false);
            }

            PublishedManifestMetadata? existingMeta = TryLoadManifest(pubDir);
            var meta = new PublishedManifestMetadata
            {
                GameKey = game.GameKey,
                RawTitle = game.RawTitle,
                DisplayTitle = game.DisplayTitle,
                Platform = game.Platform,
                RepoName = safeRepoName,
                RepoUrl = NormalizeGitHubWebUrl(repoUrl),
                IsFork = isFork,
                IsPlayable = existingMeta?.IsPlayable == true,
                UpstreamUrl = string.IsNullOrWhiteSpace(upstreamUrl) ? null : upstreamUrl.Trim(),
                LastSyncedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
            };
            await File.WriteAllTextAsync(
                Path.Combine(pubDir, ManifestFileName),
                JsonSerializer.Serialize(meta, GolemSyncDefaults.JsonOptions),
                new UTF8Encoding(false));

            string? gitExe = PublishSanitizerService.FindGitExe();
            if (gitExe is not null && !string.IsNullOrWhiteSpace(repoUrl))
            {
                if (!Directory.Exists(Path.Combine(pubDir, ".git")))
                {
                    await PublishSanitizerService.RunGitAsync(gitExe, pubDir, "init", "-b", "main");
                }
                string gitRemote = NormalizeGitRemoteUrl(repoUrl);
                var (rcGet, _, _) = await PublishSanitizerService.RunGitAsync(gitExe, pubDir, "remote", "get-url", "origin");
                await PublishSanitizerService.RunGitAsync(
                    gitExe,
                    pubDir,
                    "remote",
                    rcGet == 0 ? "set-url" : "add",
                    "origin",
                    gitRemote);
            }

            SanitizeAuditReport audit = await PublishSanitizerService.AuditExportAsync(pubDir);
            return new PublishedStageResult
            {
                Success = audit.Passed,
                PublishedDir = pubDir,
                DecompFilesCopied = decompCopied,
                PcPortFilesCopied = pcPortCopied,
                Audit = audit,
                Logs = logs,
                Error = audit.Passed ? null : "Sanitization audit flagged restricted content."
            };
        }
        catch (Exception ex)
        {
            return new PublishedStageResult
            {
                Success = false,
                PublishedDir = pubDir,
                Logs = logs,
                Error = ex.Message
            };
        }
    }

    private static int CopyCleanPcPortDirectory(string srcDir, string dstDir)
    {
        int copied = 0;
        Directory.CreateDirectory(dstDir);

        foreach (string subDir in Directory.EnumerateDirectories(srcDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(subDir);
            if (PcPortSkippedDirs.Contains(name)) continue;
            copied += CopyCleanPcPortDirectory(subDir, Path.Combine(dstDir, name));
        }

        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (PublishSanitizerService.IsBlockedFile(name)) continue;
            string ext = Path.GetExtension(name);
            bool allowed = PcPortAllowedExtensions.Contains(ext)
                || string.Equals(name, "CMakeLists.txt", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "LICENSE", StringComparison.OrdinalIgnoreCase);
            if (!allowed) continue;
            File.Copy(file, Path.Combine(dstDir, name), overwrite: true);
            copied++;
        }

        return copied;
    }

    private static void CleanDirectoryContents(string dir)
    {
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            return;
        }
        Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
    }

    public static bool SetPublishedFinished(PublishedRepoInfo? repo, bool isFinished)
    {
        if (repo is null || string.IsNullOrWhiteSpace(repo.LocalPublishedDir))
        {
            return false;
        }

        string dir = repo.LocalPublishedDir;
        if (!Directory.Exists(dir))
        {
            return false;
        }

        PublishedManifestMetadata meta = TryLoadManifest(dir) ?? new PublishedManifestMetadata
        {
            GameKey = repo.GameKey,
            RawTitle = repo.RawTitle,
            DisplayTitle = repo.DisplayTitle,
            Platform = repo.Platform,
            RepoName = repo.RepoName,
            RepoUrl = NormalizeGitHubWebUrl(repo.RepoUrl),
            IsFork = repo.IsFork,
            UpstreamUrl = repo.UpstreamUrl,
            LastSyncedUtc = repo.LastSyncedUtc
        };
        meta.IsPlayable = isFinished;

        string json = JsonSerializer.Serialize(meta, GolemSyncDefaults.JsonOptions);
        File.WriteAllText(Path.Combine(dir, ManifestFileName), json, new UTF8Encoding(false));
        repo.IsPlayable = isFinished;
        return true;
    }

    private static PublishedManifestMetadata? TryLoadManifest(string dir)
    {
        try
        {
            string path = Path.Combine(dir, ManifestFileName);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<PublishedManifestMetadata>(
                File.ReadAllText(path),
                GolemSyncDefaults.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static string DeriveGameKeyFromRepoName(string repoName)
    {
        if (KnownRepoAliases.TryGetValue(repoName, out string[]? aliases) && aliases.Length > 0)
        {
            return aliases[0];
        }
        return repoName.EndsWith("-golem", StringComparison.OrdinalIgnoreCase)
            ? repoName[..^"-golem".Length]
            : repoName;
    }

    public static string NormalizeGitHubWebUrl(string url)
    {
        string trimmed = (url ?? "").Trim();
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }
        return trimmed;
    }

    private static string NormalizeGitRemoteUrl(string url)
    {
        string trimmed = NormalizeGitHubWebUrl(url);
        return string.IsNullOrEmpty(trimmed) ? "" : $"{trimmed}.git";
    }

    private static string BuildUnifiedGitIgnore()
        => "# Local Golem workspace link\n"
         + ".golem-published.json\n\n"
         + "# Retail ROMs, disc images, and build artifacts (never commit)\n"
         + "*.z64\n*.v64\n*.n64\n*.iso\n*.bin\n*.cue\n*.chd\n*.rom\n*.elf\n"
         + "*.exe\n*.dll\n*.pdb\n*.obj\n*.o\n*.a\n*.lib\n*.pyc\n"
         + "build/\nout/\ndist/\nrecomp/\nuserdata/\nroms/\nasm/\ndataset/\nbaserom/\n";
}
