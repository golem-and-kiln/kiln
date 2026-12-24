using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DecompObserver.Models;
using DecompObserver.Views;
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
    public bool? BadgePlayable { get; set; }
    public bool? BadgeFinished { get; set; }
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
    public const string DecompFolderName = "kiln_decomp";
    public const string PcPortFolderName = "golem_pc_port";
    public const string TopicFinished = "golem-finished";
    public const string TopicPlayable = "golem-playable";

    public static List<string> BuildChannelTopics(
        IEnumerable<string>? existingTopics,
        bool isPlayable,
        bool isFinished)
    {
        var kept = new HashSet<string>(StringComparer.Ordinal);
        if (existingTopics is not null)
        {
            foreach (string raw in existingTopics)
            {
                string t = (raw ?? "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(t)) continue;
                if (t is TopicFinished or TopicPlayable or "finished" or "playable") continue;
                kept.Add(t);
            }
        }
        if (isPlayable || isFinished) kept.Add(TopicPlayable);
        if (isFinished) kept.Add(TopicFinished);
        return kept.OrderBy(t => t, StringComparer.Ordinal).ToList();
    }

    public static bool TryParseGitHubOwnerRepo(string? repoUrl, out string owner, out string repoName)
    {
        owner = "";
        repoName = "";
        string clean = NormalizeGitHubWebUrl(repoUrl ?? "").TrimEnd('/');
        if (string.IsNullOrWhiteSpace(clean)) return false;
        if (!Uri.TryCreate(clean, UriKind.Absolute, out Uri? uri)) return false;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)) return false;
        string[] parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        owner = parts[0].Trim();
        repoName = parts[1].Trim();
        return !string.IsNullOrEmpty(owner) && !string.IsNullOrEmpty(repoName);
    }

    public static void UpdateLocalCatalogChannelFlags(string pubDir, bool isPlayable, bool isFinished)
    {
        try
        {
            string catalogPath = Path.Combine(pubDir, "golem_catalog.json");
            if (!File.Exists(catalogPath)) return;
            if (JsonNode.Parse(File.ReadAllText(catalogPath)) is not JsonObject obj) return;
            obj["isPlayable"] = isPlayable || isFinished;
            obj["isFinished"] = isFinished;
            File.WriteAllText(
                catalogPath,
                obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch
        {
        }
    }

    private static string? TryReadLinuxGitHubToken()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) return null;

            string golemEnv = Path.Combine(home, ".config", "golem", "env");
            if (File.Exists(golemEnv))
            {
                foreach (string rawLine in File.ReadLines(golemEnv))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith('#') || !line.Contains('=')) continue;
                    if (line.StartsWith("export ", StringComparison.Ordinal))
                    {
                        line = line["export ".Length..].Trim();
                    }
                    int eq = line.IndexOf('=');
                    string k = line[..eq].Trim();
                    string v = line[(eq + 1)..].Trim().Trim('"', '\'');
                    if ((string.Equals(k, "GH_TOKEN", StringComparison.Ordinal) || string.Equals(k, "GITHUB_TOKEN", StringComparison.Ordinal))
                        && !string.IsNullOrWhiteSpace(v))
                    {
                        return v;
                    }
                }
            }

            string ghHosts = Path.Combine(home, ".config", "gh", "hosts.yml");
            if (File.Exists(ghHosts))
            {
                foreach (string rawLine in File.ReadLines(ghHosts))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith("oauth_token:", StringComparison.Ordinal))
                    {
                        string val = line["oauth_token:".Length..].Trim().Trim('"', '\'');
                        if (!string.IsNullOrWhiteSpace(val)) return val;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    public static async Task<bool> SyncGitHubRepoChannelTopicsAsync(
        PublishedRepoInfo? repo,
        bool isPlayable,
        bool isFinished,
        CancellationToken ct = default)
    {
        if (repo is null || !TryParseGitHubOwnerRepo(repo.RepoUrl, out string owner, out string repoName))
        {
            return false;
        }

        string? token = Environment.GetEnvironmentVariable("GH_TOKEN")
            ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (string.IsNullOrWhiteSpace(token) && OperatingSystem.IsWindows())
        {
            try
            {
                token = Environment.GetEnvironmentVariable("GH_TOKEN", EnvironmentVariableTarget.User)
                    ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN", EnvironmentVariableTarget.User);
            }
            catch
            {
            }
        }
        if (string.IsNullOrWhiteSpace(token) && !OperatingSystem.IsWindows())
        {
            token = TryReadLinuxGitHubToken();
        }
        if (string.IsNullOrWhiteSpace(token)) return false;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Kiln-ChannelSync/1.0");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());

            string topicsUrl = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repoName)}/topics";
            var existing = new List<string>();
            using (HttpResponseMessage getResp = await http.GetAsync(topicsUrl, timeoutCts.Token).ConfigureAwait(false))
            {
                if (getResp.IsSuccessStatusCode)
                {
                    using JsonDocument doc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false));
                    if (doc.RootElement.TryGetProperty("names", out JsonElement namesEl) && namesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement n in namesEl.EnumerateArray())
                        {
                            if (n.ValueKind == JsonValueKind.String && n.GetString() is string s)
                            {
                                existing.Add(s);
                            }
                        }
                    }
                }
            }

            List<string> merged = BuildChannelTopics(existing, isPlayable, isFinished);
            string payload = JsonSerializer.Serialize(new { names = merged });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using HttpResponseMessage putResp = await http.PutAsync(topicsUrl, content, timeoutCts.Token).ConfigureAwait(false);
            return putResp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static readonly Regex PlatformPrefixRegex = new(
        @"^(?:n64|ps1|ps2|ps3|psp|dc|gc|wii|gba|gbc|gb|nds|nes|snes|sat|gen|xbox|pc)-",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ValidRepoNameRegex = new(
        @"^[A-Za-z0-9._-]+$",
        RegexOptions.Compiled);

    private static readonly Dictionary<string, string[]> KnownRepoAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["N64-007-the-world-is-not-enough"] = ["007-the-world-is-not-enough"],
        ["N64-armorines-project-swarm"] = ["armorines-project-s-w-a-r-m", "armorines-project-s-w-a-r-m-u"],
        ["N64-body-harvest"] = ["body-harvest", "body-harvest-u"],
        ["N64-castlevania-legacy-of-darkness"] = ["castlevania-legacy-of-darkness", "castlevania-legacy-of-darkness-u"],
        ["N64-jet-force-gemini"] = ["jet-force-gemini", "jet-force-gemini-u"],
        ["PS2-echo-night-beyond"] = ["echo-night-beyond", "echo-night-beyond-u"],
        ["PS2-eternal-ring"] = ["eternal-ring"],
        ["PS2-evergrace"] = ["evergrace"],
        ["PS2-kings-field-iv"] = ["king-s-field-iv", "kings-field-iv", "king-s-field-4", "kings-field-4", "king-s-field-the-ancient-city"],
        ["PS2-michigan-report-from-hell"] = ["michigan-report-from-hell", "michigan-report-from-hell-europe-en-fr-es-it"],
        ["PS2-shadow-tower-abyss"] = ["shadow-tower-abyss"],
        ["PC-kabus-22"] = ["kabus-22", "kabus22"],
        ["PC-midgard"] = ["midgard", "midgard-english-v1-0"],
        ["armorines64"] = ["armorines-project-s-w-a-r-m", "armorines-project-s-w-a-r-m-u"],
        ["bodyharvest64"] = ["body-harvest", "body-harvest-u"],
        ["cvlod64"] = ["castlevania-legacy-of-darkness", "castlevania-legacy-of-darkness-u"],
        ["enbps2"] = ["echo-night-beyond", "echo-night-beyond-u"],
        ["evergraceps2"] = ["evergrace"],
        ["jfg64"] = ["jet-force-gemini", "jet-force-gemini-u"],
        ["kabus22pc"] = ["kabus-22", "kabus22"],
        ["kf4ps2"] = ["king-s-field-iv", "kings-field-iv", "king-s-field-4", "kings-field-4", "king-s-field-the-ancient-city"],
        ["midgard98"] = ["midgard", "midgard-english-v1-0"],
        ["mrfhps2"] = ["michigan-report-from-hell", "michigan-report-from-hell-europe-en-fr-es-it"],
        ["twine64"] = ["007-the-world-is-not-enough"],
        ["evergraceps2-golem"] = ["evergrace"],
        ["evergrace-golem"] = ["evergrace"],
        ["jfg64-golem"] = ["jet-force-gemini", "jet-force-gemini-u"],
        ["twine64-golem"] = ["007-the-world-is-not-enough"],
        ["armorines64-golem"] = ["armorines-project-s-w-a-r-m", "armorines-project-s-w-a-r-m-u"],
        ["bodyharvest64-golem"] = ["body-harvest", "body-harvest-u"],
        ["cvlod64-golem"] = ["castlevania-legacy-of-darkness", "castlevania-legacy-of-darkness-u"],
        ["kabus22pc-golem"] = ["kabus-22", "kabus22"],
        ["kabus22-golem"] = ["kabus-22", "kabus22"],
        ["kf4ps2-golem"] = ["king-s-field-iv", "kings-field-iv", "king-s-field-4", "kings-field-4", "king-s-field-the-ancient-city"],
        ["mrfhps2-golem"] = ["michigan-report-from-hell", "michigan-report-from-hell-europe-en-fr-es-it"],
        ["midgard98-golem"] = ["midgard", "midgard-english-v1-0"]
    };

    private static readonly HashSet<string> PcPortSkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", "bin", "obj", "build", "out", "deploy", "releases", "userdata", "roms", "__pycache__",
        "recomp", "recomp_src", "decomp", "parallel-gs", "asm", "baserom", "dataset", "assets"
    };

    private static readonly HashSet<string> PcPortAllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".h", ".cpp", ".hpp", ".cc", ".cxx", ".ixx", ".cs", ".csproj", ".sln",
        ".cmake", ".txt", ".md", ".json", ".toml", ".yaml", ".yml",
        ".ini", ".cfg", ".conf", ".rc", ".def", ".sh", ".ps1", ".py", ".bat", ".cmd", ".gitignore"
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

            bool hasDecomp = Directory.Exists(Path.Combine(dir, DecompFolderName))
                || Directory.Exists(Path.Combine(dir, "Kiln Decomp"))
                || Directory.Exists(Path.Combine(dir, "decomp"))
                || Directory.Exists(Path.Combine(dir, "src", "game"))
                || Directory.Exists(Path.Combine(dir, "config"));
            bool hasPcPort = Directory.Exists(Path.Combine(dir, PcPortFolderName))
                || Directory.Exists(Path.Combine(dir, "Golem PC Port"))
                || Directory.Exists(Path.Combine(dir, "Modded PC Port"))
                || Directory.Exists(Path.Combine(dir, "pc-port"))
                || Directory.Exists(Path.Combine(dir, "pc_port"));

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
                BadgePlayable = meta?.BadgePlayable,
                BadgeFinished = meta?.BadgeFinished,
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
            string strippedRepoSlug = StripLeadingPlatformPrefix(repoSlug);
            if (!string.IsNullOrWhiteSpace(repoSlug)
                && (string.Equals(repoSlug, entry.GameKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(repoSlug, cleanSlug, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(strippedRepoSlug, entry.GameKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(strippedRepoSlug, cleanSlug, StringComparison.OrdinalIgnoreCase)))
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

        string safeRepoName = SanitizeRepoFolderName(repoName);
        string pubDir = Path.Combine(GetPublishedRoot(hubRoot), safeRepoName);

        try
        {
            Directory.CreateDirectory(pubDir);

            // Stage clean semantic decomp under kiln_decomp/ and clean PC port & mods under golem_pc_port/.
            int decompCopied = 0;
            string? decompDir = game.Snapshot?.DecompDir;
            if (!string.IsNullOrWhiteSpace(decompDir) && Directory.Exists(decompDir))
            {
                bool skipForeignKf4 = !game.DisplayTitle.Contains("King's Field", StringComparison.OrdinalIgnoreCase)
                    && !game.DisplayTitle.Contains("kf4", StringComparison.OrdinalIgnoreCase);
                string destDecomp = Path.Combine(pubDir, DecompFolderName);
                CleanDirectoryContents(destDecomp);

                foreach (string legacyDir in new[] { "Kiln Decomp", "src", "include", "config", "docs", "bridge", "decomp" })
                {
                    string legacyPath = Path.Combine(pubDir, legacyDir);
                    if (Directory.Exists(legacyPath))
                    {
                        Directory.Delete(legacyPath, recursive: true);
                    }
                }

                foreach (string sub in new[] { "src", "include", "config", "docs", "bridge" })
                {
                    string destSub = Path.Combine(destDecomp, sub);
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
                Log($"[published] Staged {decompCopied} clean semantic decomp file(s) -> Published/{safeRepoName}/{DecompFolderName}/");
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
                foreach (string legacyPortDir in new[] { "Golem PC Port", "Modded PC Port", "pc-port", "pc_port", "qol-patch" })
                {
                    string legacyPortPath = Path.Combine(pubDir, legacyPortDir);
                    if (Directory.Exists(legacyPortPath))
                    {
                        Directory.Delete(legacyPortPath, recursive: true);
                    }
                }

                string destPort = Path.Combine(pubDir, PcPortFolderName);
                CleanDirectoryContents(destPort);
                pcPortCopied = CopyCleanPcPortDirectory(pcPortDir, destPort);
                Log($"[published] Staged {pcPortCopied} clean PC port & mod file(s) -> Published/{safeRepoName}/{PcPortFolderName}/");
            }

            if (pcPortCopied == 0 && game.IsNativePc && game.Mods.Count > 0)
            {
                ModProjectEntry? activeMod = game.Mods
                    .OrderByDescending(m => string.Equals(m.Status, "active", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.WorkshopPath) && Directory.Exists(m.WorkshopPath));
                if (activeMod is not null)
                {
                    string destPort = Path.Combine(pubDir, PcPortFolderName);
                    CleanDirectoryContents(destPort);
                    pcPortCopied = CopyCleanWorkshopModDirectory(activeMod.WorkshopPath, destPort);
                    Log($"[published] Staged {pcPortCopied} clean PC mod/patcher source file(s) -> Published/{safeRepoName}/{PcPortFolderName}/");
                }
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
                BadgePlayable = existingMeta?.BadgePlayable,
                BadgeFinished = existingMeta?.BadgeFinished,
                UpstreamUrl = string.IsNullOrWhiteSpace(upstreamUrl) ? null : upstreamUrl.Trim(),
                LastSyncedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
            };
            await File.WriteAllTextAsync(
                Path.Combine(pubDir, ManifestFileName),
                JsonSerializer.Serialize(meta, GolemSyncDefaults.JsonOptions),
                new UTF8Encoding(false));

            if (!isFork
                && Directory.Exists(Path.Combine(pubDir, DecompFolderName))
                && Directory.Exists(Path.Combine(pubDir, PcPortFolderName)))
            {
                bool badgeFinished = meta.BadgeFinished ?? meta.IsPlayable;
                bool badgePlayable = meta.BadgePlayable
                    ?? (LibraryHomeWorkspaceView.IsCustomPlayableLabel(game.CustomCardLabel) || badgeFinished);
                WriteRepoStatusBadges(
                    pubDir,
                    game.DecompPercent,
                    game.PcPortPercent,
                    badgePlayable,
                    badgeFinished);
            }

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

    private static readonly HashSet<string> WorkshopSkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", "bin", "obj", "build", "out", "dist", "payload", "sources", "releases", "__pycache__"
    };

    private static int CopyCleanWorkshopModDirectory(string srcDir, string dstDir)
    {
        int copied = 0;
        Directory.CreateDirectory(dstDir);

        foreach (string subDir in Directory.EnumerateDirectories(srcDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(subDir);
            if (WorkshopSkippedDirs.Contains(name)) continue;
            copied += CopyCleanWorkshopModDirectory(subDir, Path.Combine(dstDir, name));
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

    public static bool IsUnifiedDecompPortRepo(PublishedRepoInfo? repo)
        => repo is not null
            && !repo.IsFork
            && repo.HasDecompFolder
            && repo.HasPcPortFolder;

    public static void WriteRepoStatusBadges(
        string pubDir,
        double decompPercent,
        double pcPortPercent,
        bool isPlayable,
        bool isFinished)
    {
        if (string.IsNullOrWhiteSpace(pubDir) || !Directory.Exists(pubDir)) return;

        string badgesDir = Path.Combine(pubDir, ".github", "badges");
        Directory.CreateDirectory(badgesDir);
        UTF8Encoding utf8NoBom = new(false);

        static (string Text, string Color) FormatPct(double pct)
        {
            double clamped = Math.Clamp(pct, 0.0, 100.0);
            if (clamped >= 99.95) return ("100%", "#4c1");
            if (clamped > 0.0) return ($"{clamped.ToString("0.#", CultureInfo.InvariantCulture)}%", "#007ec6");
            return ("0%", "#9f9f9f");
        }

        var (decompText, decompColor) = FormatPct(decompPercent);
        var (portText, portColor) = FormatPct(pcPortPercent);

        File.WriteAllText(
            Path.Combine(badgesDir, "badge-decomp.svg"),
            PublishSanitizerService.BuildBadgeSvg("Decomp Status", decompText, decompColor),
            utf8NoBom);
        File.WriteAllText(
            Path.Combine(badgesDir, "badge-pc-port.svg"),
            PublishSanitizerService.BuildBadgeSvg("PC Port Status", portText, portColor),
            utf8NoBom);
        File.WriteAllText(
            Path.Combine(badgesDir, "badge-playable.svg"),
            PublishSanitizerService.BuildBadgeSvg("Playable", isPlayable ? "Yes" : "No", isPlayable ? "#4c1" : "#e05d44"),
            utf8NoBom);
        File.WriteAllText(
            Path.Combine(badgesDir, "badge-finished.svg"),
            PublishSanitizerService.BuildBadgeSvg("Finished", isFinished ? "Yes" : "No", isFinished ? "#4c1" : "#e05d44"),
            utf8NoBom);
    }

    public static bool SetPublishedBadgeFlags(
        PublishedRepoInfo? repo,
        bool? playable = null,
        bool? finished = null,
        double decompPercent = 100.0,
        double pcPortPercent = 100.0)
    {
        if (!IsUnifiedDecompPortRepo(repo) || string.IsNullOrWhiteSpace(repo!.LocalPublishedDir))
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
            IsPlayable = repo.IsPlayable,
            BadgePlayable = repo.BadgePlayable,
            BadgeFinished = repo.BadgeFinished,
            UpstreamUrl = repo.UpstreamUrl,
            LastSyncedUtc = repo.LastSyncedUtc
        };

        bool nextPlayable = playable ?? meta.BadgePlayable ?? meta.IsPlayable;
        bool nextFinished = finished ?? meta.BadgeFinished ?? meta.IsPlayable;
        meta.BadgePlayable = nextPlayable;
        meta.BadgeFinished = nextFinished;

        string json = JsonSerializer.Serialize(meta, GolemSyncDefaults.JsonOptions);
        File.WriteAllText(Path.Combine(dir, ManifestFileName), json, new UTF8Encoding(false));
        repo.BadgePlayable = nextPlayable;
        repo.BadgeFinished = nextFinished;

        UpdateLocalCatalogChannelFlags(dir, nextPlayable, nextFinished);
        WriteRepoStatusBadges(dir, decompPercent, pcPortPercent, nextPlayable, nextFinished);
        return true;
    }

    public static void RefreshPublishedStatusBadges(UnifiedGameEntry? entry)
    {
        if (entry?.PublishedRepo is not { } repo || !IsUnifiedDecompPortRepo(repo))
        {
            return;
        }

        bool finished = repo.IsPlayable;
        bool playable = repo.BadgePlayable
            ?? (LibraryHomeWorkspaceView.IsCustomPlayableLabel(entry.CustomCardLabel) || finished);
        SetPublishedBadgeFlags(repo, playable, finished, entry.DecompPercent, entry.PcPortPercent);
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
            BadgePlayable = repo.BadgePlayable,
            BadgeFinished = repo.BadgeFinished,
            UpstreamUrl = repo.UpstreamUrl,
            LastSyncedUtc = repo.LastSyncedUtc
        };
        meta.IsPlayable = isFinished;
        if (IsUnifiedDecompPortRepo(repo))
        {
            meta.BadgeFinished = isFinished;
        }

        string json = JsonSerializer.Serialize(meta, GolemSyncDefaults.JsonOptions);
        File.WriteAllText(Path.Combine(dir, ManifestFileName), json, new UTF8Encoding(false));
        repo.IsPlayable = isFinished;
        if (IsUnifiedDecompPortRepo(repo))
        {
            repo.BadgeFinished = isFinished;
        }
        UpdateLocalCatalogChannelFlags(dir, repo.BadgePlayable == true || isFinished, isFinished);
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

    private static string SanitizeRepoFolderName(string repoName)
    {
        string trimmed = (repoName ?? "").Trim();
        return ValidRepoNameRegex.IsMatch(trimmed)
            ? trimmed
            : PublishSanitizerService.GetGameSlug(trimmed);
    }

    private static string StripLeadingPlatformPrefix(string slug)
        => string.IsNullOrWhiteSpace(slug) ? "" : PlatformPrefixRegex.Replace(slug.Trim(), "");

    private static string DeriveGameKeyFromRepoName(string repoName)
    {
        if (KnownRepoAliases.TryGetValue(repoName, out string[]? aliases) && aliases.Length > 0)
        {
            return aliases[0];
        }
        string trimmed = repoName.EndsWith("-golem", StringComparison.OrdinalIgnoreCase)
            ? repoName[..^"-golem".Length]
            : repoName;
        return StripLeadingPlatformPrefix(trimmed);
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
        => "# Local Kiln / Golem workspace link\n"
         + ".golem-published.json\n\n"
         + "# Retail ROMs, disc images, and build artifacts (never commit)\n"
         + "*.z64\n*.v64\n*.n64\n*.iso\n*.bin\n*.cue\n*.chd\n*.rom\n*.elf\n"
         + "*.exe\n*.dll\n*.pdb\n*.obj\n*.o\n*.a\n*.lib\n*.pyc\n"
         + "build/\nout/\ndist/\nrecomp/\nrecomp_src/\nuserdata/\nroms/\nasm/\ndataset/\nbaserom/\n";
}
