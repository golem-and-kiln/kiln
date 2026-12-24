using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DecompObserver.Models;
using Microsoft.Win32.SafeHandles;

namespace DecompObserver.Services;

public sealed class ToolchainManagerService
{
    public const string ManifestFileName = "golem_tool_manifest.json";
    public const string LatestCacheFileName = "latest_versions.json";
    public const string ExternalLinksFileName = "golem_toolchain_links.json";
    public const string ToolchainCacheFileName = "golem_toolchain_cache.json";
    private const int ToolchainCacheSchemaVersion = 1;

    private static readonly JsonSerializerOptions CompactCacheJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private sealed class ToolchainDiskCache
    {
        public int SchemaVersion { get; set; } = ToolchainCacheSchemaVersion;
        public Dictionary<string, ScopeDiskUsageCacheEntry> ScopeUsage { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ToolInspectCacheEntry> Tools { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class ScopeDiskUsageCacheEntry
    {
        public string Signature { get; set; } = "";
        public long TotalBytes { get; set; }
    }

    private sealed class ToolInspectCacheEntry
    {
        public string Signature { get; set; } = "";
        public ToolchainStatus Status { get; set; }
        public string? ResolvedPath { get; set; }
        public string? VersionLabel { get; set; }
        public string? Note { get; set; }
    }

    private readonly object _toolchainCacheLock = new();
    private ToolchainDiskCache? _toolchainCache;

    private static readonly Regex GitShortShaInParenRegex = new(@"\(([0-9a-fA-F]{7,40})\)", RegexOptions.Compiled);
    private static readonly Regex BareGitShaRegex = new(@"^[0-9a-fA-F]{7,40}$", RegexOptions.Compiled);

    public bool HasCachedUpdateAvailable(ToolchainToolDef tool, ToolchainScanResult scan)
    {
        if (scan.Status != ToolchainStatus.Installed) return false;
        ToolchainLatestInfo? cached = TryGetCachedLatestInfo(tool.Id);
        if (cached is null || string.IsNullOrWhiteSpace(cached.LatestVersion)) return false;
        return !IsVersionUpToDate(scan.VersionLabel, cached.LatestVersion);
    }

    public static bool IsVersionUpToDate(string? installedVersion, string? latestVersion)
    {
        string inst = (installedVersion ?? "").Trim();
        string lat = (latestVersion ?? "").Trim();
        if (string.IsNullOrEmpty(inst) || string.IsNullOrEmpty(lat)) return false;
        if (string.Equals(inst, lat, StringComparison.OrdinalIgnoreCase)) return true;

        string? instSha = ExtractCommitHash(inst);
        string? latSha = ExtractCommitHash(lat);
        if (instSha is not null && latSha is not null)
        {
            return instSha.StartsWith(latSha, StringComparison.OrdinalIgnoreCase)
                || latSha.StartsWith(instSha, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static string? ExtractCommitHash(string versionText)
    {
        Match m = GitShortShaInParenRegex.Match(versionText);
        if (m.Success) return m.Groups[1].Value;
        return BareGitShaRegex.IsMatch(versionText) ? versionText : null;
    }

    private static string? TryReadGitShortCommit(string repoDir)
    {
        try
        {
            string gitPath = Path.Combine(repoDir, ".git");
            string? gitDir = null;
            if (Directory.Exists(gitPath))
            {
                gitDir = gitPath;
            }
            else if (File.Exists(gitPath))
            {
                string line = File.ReadLines(gitPath).FirstOrDefault()?.Trim() ?? "";
                if (line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    string raw = line["gitdir:".Length..].Trim();
                    gitDir = Path.IsPathRooted(raw) ? raw : Path.GetFullPath(Path.Combine(repoDir, raw));
                }
            }
            if (string.IsNullOrEmpty(gitDir)) return null;

            string headPath = Path.Combine(gitDir, "HEAD");
            if (!File.Exists(headPath)) return null;
            string head = File.ReadAllText(headPath).Trim();
            string sha = "";
            if (head.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
            {
                string refRel = head["ref:".Length..].Trim().Replace('/', Path.DirectorySeparatorChar);
                string refFile = Path.Combine(gitDir, refRel);
                if (File.Exists(refFile))
                {
                    sha = File.ReadAllText(refFile).Trim();
                }
                else
                {
                    string packedRefs = Path.Combine(gitDir, "packed-refs");
                    string refUnix = head["ref:".Length..].Trim();
                    if (File.Exists(packedRefs))
                    {
                        foreach (string ln in File.ReadLines(packedRefs))
                        {
                            if (ln.StartsWith("#") || ln.StartsWith("^")) continue;
                            string[] parts = ln.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 2 && string.Equals(parts[1], refUnix, StringComparison.Ordinal))
                            {
                                sha = parts[0].Trim();
                                break;
                            }
                        }
                    }
                }
            }
            else
            {
                sha = head;
            }

            if (sha.Length >= 7 && BareGitShaRegex.IsMatch(sha))
            {
                return sha[..7].ToLowerInvariant();
            }
        }
        catch { }
        return null;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly HttpClient DownloadHttp = CreateDownloadHttpClient();

    public string GolemRoot { get; }
    public string ToolchainRoot => Path.Combine(GolemRoot, "toolchain");
    public string ToolchainCachePath => Path.Combine(GolemRoot, "userdata", $"golem_toolchain_cache.{CrossOsPath.OsTag}.json");

    public IReadOnlyList<ToolchainScopeInfo> Scopes { get; } =
    [
        new("shared", "Baseline", "#F59E0B", "Required core tools for every platform — LLVM-MinGW, CMake, Ninja, uv, Python RE — plus optional SDL2, MinGit, and m2c."),
        new("pc", "PC", "#22C55E", "Ghidra + OpenJDK headless lifting, plus optional Win32 hooking (MinHook), DXVK, and QuickBMS."),
        new("n64", "N64", "#EF4444", "Nintendo 64 ROM splitters and N64Recomp oracle, plus optional N64ModernRuntime and RT64 port renderer."),
        new("ps1", "PS1", "#A855F7", "PlayStation 1 disc extractors and intake codex, plus optional PsyCross native PC port HAL."),
        new("ps2", "PS2", "#3B82F6", "PlayStation 2 static recompiler, CHD utilities, and macro/peripherals pipeline."),
        new("psp", "PSP", "#06B6D4", "PlayStation Portable UMD/CSO intake and decompression, plus optional MIPS Allegrex static recompilers (PortableKit, The 3rd Birthday Recomp, Nakagawa) and PPSSPP."),
        new("psvita", "PS Vita", "#EC4899", "PlayStation Vita ZIP/VPK/SELF package intake, plus optional ARMv7 static recompilers (Project Nativ, vita-recomp-kit) and Vita3K."),
        new("wiiu", "Wii U", "#0EA5E9", "Wii U RPX/RPL intake and ZArchive (.wua) extractor, plus optional dt_recomp PowerPC Espresso static recompiler and Cemu."),
        new("misc", "Modding / Misc", "#EC4899", "Optional 3rd-party modding utilities — MCP for Blender, x64dbg, 7-Zip, and ImHex — downloadable directly into Golem.")
    ];

    public IReadOnlyList<ToolchainToolDef> Tools { get; } = BuildCatalog();

    public ToolchainManagerService(string? golemRootOverride = null)
    {
        GolemRoot = string.IsNullOrWhiteSpace(golemRootOverride)
            ? ResolveGolemRoot()
            : Path.GetFullPath(golemRootOverride);
    }

    public static string ResolveGolemRoot()
    {
        string baseDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (string.IsNullOrEmpty(baseDir))
        {
            baseDir = Directory.GetCurrentDirectory();
        }

        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 10 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Kiln", "Kiln.csproj"))
                || File.Exists(Path.Combine(dir.FullName, "src", "Golem.Build", "Golem.Build.csproj"))
                || File.Exists(Path.Combine(dir.FullName, "src", "Golem.csproj"))
                || (File.Exists(Path.Combine(dir.FullName, "golem_workspace.json"))
                    && File.Exists(Path.Combine(dir.FullName, "FOR_AGENTS.md"))))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        return baseDir;
    }

    public string GetScopeDir(string scopeId) => Path.Combine(ToolchainRoot, scopeId);

    public string GetToolInstallDir(ToolchainToolDef tool)
        => tool.IsOsSpecific && !OperatingSystem.IsWindows()
            ? Path.Combine(ToolchainRoot, CrossOsPath.OsTag, tool.Scope, tool.Id)
            : Path.Combine(ToolchainRoot, tool.Scope, tool.Id);

    public IReadOnlyList<ToolchainToolDef> GetToolsForScope(string scopeId)
        => Tools.Where(t => string.Equals(t.Scope, scopeId, StringComparison.OrdinalIgnoreCase)).ToList();

    public (int ReadyCount, int TotalCount) GetScopeCounts(string scopeId, string hubRoot)
    {
        IReadOnlyList<ToolchainToolDef> scoped = GetToolsForScope(scopeId);
        int ready = scoped.Count(t => InspectTool(t, hubRoot).Status != ToolchainStatus.NotInstalled);
        return (ready, scoped.Count);
    }

    public int GetMissingRequiredCount(string scopeId, string hubRoot)
        => GetToolsForScope(scopeId)
            .Count(t => !t.IsOptional && InspectTool(t, hubRoot).Status == ToolchainStatus.NotInstalled);

    public (string TargetScope, IReadOnlyList<ToolchainToolDef> MissingRequired) GetMissingRequiredForPlatform(
        string? platformFilter,
        string hubRoot)
    {
        var missing = new List<ToolchainToolDef>();
        if (!string.IsNullOrWhiteSpace(platformFilter))
        {
            string norm = platformFilter.Trim().ToLowerInvariant();
            var platMissing = GetToolsForScope(norm)
                .Where(t => !t.IsOptional && InspectTool(t, hubRoot).Status == ToolchainStatus.NotInstalled)
                .ToList();
            var sharedMissing = GetToolsForScope("shared")
                .Where(t => !t.IsOptional && InspectTool(t, hubRoot).Status == ToolchainStatus.NotInstalled)
                .ToList();

            missing.AddRange(platMissing);
            missing.AddRange(sharedMissing);
            string targetScope = platMissing.Count > 0 ? norm : "shared";
            return (targetScope, missing);
        }

        string? firstScopeWithMissing = null;
        foreach (string scope in new[] { "shared", "pc", "n64", "ps1", "ps2", "psp", "psvita", "wiiu" })
        {
            var scopeMissing = GetToolsForScope(scope)
                .Where(t => !t.IsOptional && InspectTool(t, hubRoot).Status == ToolchainStatus.NotInstalled)
                .ToList();
            if (scopeMissing.Count > 0)
            {
                firstScopeWithMissing ??= scope;
                missing.AddRange(scopeMissing);
            }
        }

        return (firstScopeWithMissing ?? "shared", missing);
    }

    public ToolchainScanResult InspectTool(ToolchainToolDef tool, string hubRoot)
    {
        string normHub = NormalizeHubRootForCache(hubRoot);
        string cacheKey = $"{tool.Id}|{normHub}";
        string sig = ComputeToolCacheSignature(tool, normHub);

        lock (_toolchainCacheLock)
        {
            ToolchainDiskCache cache = EnsureToolchainCacheLoadedUnsafe();
            if (cache.Tools.TryGetValue(cacheKey, out ToolInspectCacheEntry? hit)
                && string.Equals(hit.Signature, sig, StringComparison.Ordinal)
                && IsToolCacheEntryStillValid(hit, tool))
            {
                return new ToolchainScanResult(hit.Status, hit.ResolvedPath, hit.VersionLabel, hit.Note);
            }
        }

        ToolchainScanResult result = InspectToolUncached(tool, hubRoot);

        lock (_toolchainCacheLock)
        {
            ToolchainDiskCache cache = EnsureToolchainCacheLoadedUnsafe();
            cache.Tools[cacheKey] = new ToolInspectCacheEntry
            {
                Signature = sig,
                Status = result.Status,
                ResolvedPath = result.ResolvedPath,
                VersionLabel = result.VersionLabel,
                Note = result.Note
            };
            SaveToolchainCacheUnsafe(cache);
        }

        return result;
    }

    private ToolchainScanResult InspectToolUncached(ToolchainToolDef tool, string hubRoot)
    {
        string installDir = GetToolInstallDir(tool);
        if (Directory.Exists(installDir))
        {
            ToolchainManifest? manifest = TryReadManifest(installDir);
            string? marker = FindFirstMarker(installDir, tool.ExpectedMarkerFiles, maxDepth: 4);
            if (marker is not null || (manifest is not null && tool.ExpectedMarkerFiles.Length == 0))
            {
                string? versionLabel = !string.IsNullOrWhiteSpace(manifest?.VersionTag)
                    ? manifest.VersionTag
                    : TryReadGitShortCommit(installDir);
                return new ToolchainScanResult(
                    ToolchainStatus.Installed,
                    installDir,
                    versionLabel,
                    manifest is not null ? $"Installed in toolchain ({manifest.Source})" : "Installed in toolchain");
            }
        }

        string? linkedPath = GetLinkedExternalPath(tool.Id);
        if (!string.IsNullOrWhiteSpace(linkedPath) && (File.Exists(linkedPath) || Directory.Exists(linkedPath)))
        {
            return new ToolchainScanResult(
                ToolchainStatus.DetectedExternal,
                linkedPath,
                "External",
                "Linked external dependency");
        }

        string? sysPath = FindInSystemPath(tool);
        if (!string.IsNullOrWhiteSpace(sysPath))
        {
            return new ToolchainScanResult(
                ToolchainStatus.DetectedExternal,
                sysPath,
                "System",
                "Detected on system PATH");
        }

        if (tool.InstallKind == ToolchainInstallKind.Bundled)
        {
            string localBundled = Path.Combine(ToolchainRoot, "bundled", tool.Id);
            if (Directory.Exists(localBundled))
            {
                if (tool.ExpectedMarkerFiles.Length == 0
                    || FindFirstMarker(localBundled, tool.ExpectedMarkerFiles, maxDepth: 3) is not null)
                {
                    return new ToolchainScanResult(ToolchainStatus.BundledReady, localBundled, "Built-in", "Bundled with Golem");
                }
            }

            string? bundledPath = FindInHubFallbacks(tool, hubRoot);
            if (bundledPath is not null)
            {
                return new ToolchainScanResult(ToolchainStatus.BundledReady, bundledPath, "Built-in", "Bundled with Golem hub");
            }
            return new ToolchainScanResult(ToolchainStatus.NotInstalled, null, null, "Bundled scripts not found");
        }

        return new ToolchainScanResult(ToolchainStatus.NotInstalled, null, null, "Not installed");
    }

    public static bool IsAutoDownloadable(ToolchainToolDef tool)
        => tool.InstallKind is ToolchainInstallKind.GitHubRelease
            or ToolchainInstallKind.DirectUrl
            or ToolchainInstallKind.PipPackageGroup;

    public static List<ToolchainToolDef> SortToolsForInstall(IEnumerable<ToolchainToolDef> tools)
    {
        var deduped = new Dictionary<string, ToolchainToolDef>(StringComparer.OrdinalIgnoreCase);
        foreach (ToolchainToolDef tool in tools)
        {
            if (tool is not null && !string.IsNullOrWhiteSpace(tool.Id))
            {
                deduped.TryAdd(tool.Id, tool);
            }
        }

        static int GetPriority(ToolchainToolDef t)
        {
            if (string.Equals(t.Id, "uv", StringComparison.OrdinalIgnoreCase)) return 0;
            if (string.Equals(t.Id, "jdk", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(t.Scope, "shared", StringComparison.OrdinalIgnoreCase))
            {
                return t.InstallKind == ToolchainInstallKind.PipPackageGroup ? 3 : 2;
            }
            if (string.Equals(t.Scope, "misc", StringComparison.OrdinalIgnoreCase)) return 6;
            return t.InstallKind == ToolchainInstallKind.PipPackageGroup ? 5 : 4;
        }

        return deduped.Values
            .OrderBy(GetPriority)
            .ThenBy(t => t.Scope, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<ToolchainEnsureResult> EnsureToolchainForPlatformAsync(
        string? platformOrScope,
        string hubRoot,
        IProgress<ToolchainProgress>? progress,
        CancellationToken ct,
        IEnumerable<string>? explicitToolIds = null,
        bool includeOptional = false)
    {
        var requested = new List<ToolchainToolDef>();
        string targetScope;

        List<string> explicitList = explicitToolIds?
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .ToList() ?? [];

        if (explicitList.Count > 0)
        {
            targetScope = "explicit";
            foreach (string rawId in explicitList)
            {
                ToolchainToolDef? match = Tools.FirstOrDefault(t => string.Equals(t.Id, rawId, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    throw new InvalidOperationException($"Unknown toolchain id '{rawId}'.");
                }
                requested.Add(match);
            }

            if (requested.Any(t => t.InstallKind == ToolchainInstallKind.PipPackageGroup))
            {
                ToolchainToolDef? uvTool = Tools.FirstOrDefault(t => string.Equals(t.Id, "uv", StringComparison.OrdinalIgnoreCase));
                if (uvTool is not null && InspectTool(uvTool, hubRoot).Status == ToolchainStatus.NotInstalled)
                {
                    requested.Add(uvTool);
                }
            }
        }
        else
        {
            string norm = (platformOrScope ?? "").Trim().ToLowerInvariant();
            string[] scopesToCheck;
            switch (norm)
            {
                case "" or "shared":
                    targetScope = "shared";
                    scopesToCheck = ["shared"];
                    break;
                case "all":
                    targetScope = "all";
                    scopesToCheck = ["shared", "pc", "n64", "ps1", "ps2", "psp", "psvita", "wiiu"];
                    break;
                case "n64" or "ps1" or "ps2" or "psp" or "psvita" or "pc" or "wiiu":
                    targetScope = norm;
                    scopesToCheck = ["shared", norm];
                    break;
                case "misc":
                    targetScope = "misc";
                    scopesToCheck = ["misc"];
                    includeOptional = true;
                    break;
                default:
                    throw new InvalidOperationException($"Unknown toolchain scope/platform '{platformOrScope}'.");
            }

            foreach (string scope in scopesToCheck)
            {
                foreach (ToolchainToolDef t in GetToolsForScope(scope))
                {
                    if (!t.IsOptional || includeOptional)
                    {
                        requested.Add(t);
                    }
                }
            }

            if (!includeOptional && norm is "n64" or "ps1" or "ps2" or "psp" or "all")
            {
                ToolchainToolDef? m2cTool = Tools.FirstOrDefault(t => string.Equals(t.Id, "m2c", StringComparison.OrdinalIgnoreCase));
                if (m2cTool is not null)
                {
                    requested.Add(m2cTool);
                }
            }
        }

        List<ToolchainToolDef> candidates = SortToolsForInstall(requested);
        var alreadyReady = new List<ToolchainToolInstallOutcome>();
        var toInstall = new List<ToolchainToolDef>();
        var manualRequired = new List<ToolchainToolDef>();

        foreach (ToolchainToolDef tool in candidates)
        {
            ToolchainScanResult scan = InspectTool(tool, hubRoot);
            if (scan.Status != ToolchainStatus.NotInstalled)
            {
                alreadyReady.Add(new ToolchainToolInstallOutcome(
                    tool.Id,
                    tool.Scope,
                    tool.Name,
                    true,
                    scan.Status.ToString(),
                    scan.ResolvedPath,
                    scan.VersionLabel,
                    null));
            }
            else if (IsAutoDownloadable(tool))
            {
                toInstall.Add(tool);
            }
            else
            {
                manualRequired.Add(tool);
            }
        }

        toInstall = SortToolsForInstall(toInstall);
        var installed = new List<ToolchainToolInstallOutcome>();
        var failed = new List<ToolchainToolInstallOutcome>();

        for (int i = 0; i < toInstall.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            ToolchainToolDef tool = toInstall[i];
            int idx = i;
            var toolProgress = new Progress<ToolchainProgress>(p =>
            {
                double overallPct = Math.Clamp((idx * 100.0 + Math.Clamp(p.Percent, 0.0, 100.0)) / Math.Max(1, toInstall.Count), 0.0, 100.0);
                progress?.Report(new ToolchainProgress(overallPct, $"[{idx + 1}/{toInstall.Count}] {tool.Name}: {p.Message}", p.IsIndeterminate));
            });

            try
            {
                ToolchainScanResult res = await DownloadAndInstallAsync(tool, hubRoot, toolProgress, ct).ConfigureAwait(false);
                bool ok = res.Status != ToolchainStatus.NotInstalled;
                var outcome = new ToolchainToolInstallOutcome(
                    tool.Id,
                    tool.Scope,
                    tool.Name,
                    ok,
                    res.Status.ToString(),
                    res.ResolvedPath,
                    res.VersionLabel,
                    ok ? null : (res.Note ?? "Tool installed but marker file was not detected."));
                if (ok)
                {
                    installed.Add(outcome);
                }
                else
                {
                    failed.Add(outcome);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed.Add(new ToolchainToolInstallOutcome(
                    tool.Id,
                    tool.Scope,
                    tool.Name,
                    false,
                    "Failed",
                    null,
                    null,
                    ex.Message));
            }
        }

        bool IsOptionalById(string id)
            => Tools.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase))?.IsOptional == true;

        bool allRequiredReady = !failed.Any(f => !IsOptionalById(f.ToolId))
            && !manualRequired.Any(m => !m.IsOptional);

        progress?.Report(new ToolchainProgress(
            100,
            failed.Count == 0
                ? $"Toolchain '{targetScope}' ready ({installed.Count} installed, {alreadyReady.Count} already ready)."
                : $"Toolchain '{targetScope}' finished with {failed.Count} error(s)."));

        return new ToolchainEnsureResult(
            targetScope,
            installed,
            alreadyReady,
            failed,
            manualRequired,
            allRequiredReady);
    }

    public async Task<ToolchainScanResult> DownloadAndInstallAsync(
        ToolchainToolDef tool,
        string hubRoot,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        if (tool.InstallKind == ToolchainInstallKind.PipPackageGroup)
        {
            return await InstallPipPackagesAsync(tool, hubRoot, progress, ct).ConfigureAwait(false);
        }

        string downloadUrl;
        string fileName;
        string versionTag = "upstream";

        if (tool.InstallKind is ToolchainInstallKind.GitHubRelease or ToolchainInstallKind.DirectUrl)
        {
            string msg = tool.InstallKind == ToolchainInstallKind.GitHubRelease
                ? $"Querying GitHub latest release for {tool.GitHubRepo}..."
                : $"Resolving latest {tool.Name}...";
            progress.Report(new ToolchainProgress(5, msg, IsIndeterminate: true));
            (downloadUrl, fileName, versionTag, long assetSize) = await ResolveUpstreamVersionAsync(tool, ct).ConfigureAwait(false);
            SaveSingleLatestCache(tool.Id, versionTag, assetSize);
        }
        else
        {
            throw new InvalidOperationException($"{tool.Name} uses manual Site + Import.");
        }

        string tmpRoot = Path.Combine(ToolchainRoot, ".tmp");
        Directory.CreateDirectory(tmpRoot);
        string tmpFile = Path.Combine(tmpRoot, $"{tool.Id}_{Guid.NewGuid():N}_{SanitizeFileName(fileName)}");

        try
        {
            await DownloadFileAsync(downloadUrl, tmpFile, progress, ct, tool.MirrorUrls).ConfigureAwait(false);
            string sourceLabel = tool.InstallKind == ToolchainInstallKind.GitHubRelease ? "github" : "direct";
            await InstallDownloadedPayloadAsync(tool, tmpFile, fileName, sourceLabel, versionTag, 75, progress, ct).ConfigureAwait(false);
            progress.Report(new ToolchainProgress(100, $"Installed {tool.Name} ({versionTag})."));
            return InspectTool(tool, hubRoot);
        }
        finally
        {
            TryDeleteFile(tmpFile);
        }
    }

    public async Task<ToolchainScanResult> ImportSmartPathAsync(
        ToolchainToolDef tool,
        string selectedPath,
        string hubRoot,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        string full = Path.GetFullPath(selectedPath);
        if (Directory.Exists(full))
        {
            return await ImportFolderAsync(tool, full, hubRoot, progress, ct).ConfigureAwait(false);
        }

        if (!File.Exists(full))
        {
            throw new FileNotFoundException("Selected file or folder does not exist.", full);
        }

        string fileName = Path.GetFileName(full);
        string lower = fileName.ToLowerInvariant();
        if (lower.EndsWith(".zip", StringComparison.Ordinal)
            || lower.EndsWith(".tar.gz", StringComparison.Ordinal)
            || lower.EndsWith(".tar.xz", StringComparison.Ordinal)
            || lower.EndsWith(".txz", StringComparison.Ordinal)
            || lower.EndsWith(".tgz", StringComparison.Ordinal)
            || lower.EndsWith(".7z", StringComparison.Ordinal))
        {
            return await ImportFileAsync(tool, full, hubRoot, progress, ct).ConfigureAwait(false);
        }

        string? parentDir = Path.GetDirectoryName(full);
        if (string.IsNullOrWhiteSpace(parentDir) || IsSharedUserDirectory(parentDir, hubRoot))
        {
            return await ImportFileAsync(tool, full, hubRoot, progress, ct).ConfigureAwait(false);
        }

        string folderToImport = parentDir;
        string parentName = Path.GetFileName(parentDir);
        if (parentName.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || parentName.Equals("build", StringComparison.OrdinalIgnoreCase)
            || parentName.Equals("include", StringComparison.OrdinalIgnoreCase)
            || parentName.Equals("lib", StringComparison.OrdinalIgnoreCase)
            || parentName.Equals("x64", StringComparison.OrdinalIgnoreCase)
            || parentName.Equals("x86", StringComparison.OrdinalIgnoreCase))
        {
            string? grandParent = Path.GetDirectoryName(parentDir);
            if (!string.IsNullOrWhiteSpace(grandParent)
                && !IsSharedUserDirectory(grandParent, hubRoot)
                && HasSiblingToolStructure(grandParent, tool.ExpectedMarkerFiles))
            {
                folderToImport = grandParent;
            }
        }

        return await ImportFolderAsync(tool, folderToImport, hubRoot, progress, ct).ConfigureAwait(false);
    }

    public async Task<ToolchainScanResult> ImportFileAsync(
        ToolchainToolDef tool,
        string sourceFilePath,
        string hubRoot,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("Selected file does not exist.", sourceFilePath);
        }

        string fileName = Path.GetFileName(sourceFilePath);
        await InstallDownloadedPayloadAsync(tool, sourceFilePath, fileName, "imported-file", fileName, 10, progress, ct).ConfigureAwait(false);
        progress.Report(new ToolchainProgress(100, $"Imported {fileName} into {tool.Scope}/{tool.Id}."));
        return InspectTool(tool, hubRoot);
    }

    public async Task<ToolchainScanResult> ImportFolderAsync(
        ToolchainToolDef tool,
        string sourceFolder,
        string hubRoot,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        string fullSrc = Path.GetFullPath(sourceFolder);
        if (!Directory.Exists(fullSrc))
        {
            throw new DirectoryNotFoundException($"Selected folder does not exist: {fullSrc}");
        }

        string fullToolchain = Path.GetFullPath(ToolchainRoot);
        string fullTarget = Path.GetFullPath(GetToolInstallDir(tool));
        if (IsSameOrSubPath(fullSrc, fullToolchain) || IsSameOrSubPath(fullToolchain, fullSrc) || IsSameOrSubPath(fullTarget, fullSrc))
        {
            throw new InvalidOperationException("Cannot import the toolchain directory itself or an ancestor containing it.");
        }

        string stagingDir = CreateStagingDir(tool.Id);
        try
        {
            await Task.Run(() =>
            {
                List<string> files = Directory.GetFiles(fullSrc, "*", SearchOption.AllDirectories).ToList();
                int total = Math.Max(1, files.Count);
                for (int i = 0; i < files.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string srcFile = files[i];
                    string rel = Path.GetRelativePath(fullSrc, srcFile);
                    string dstFile = Path.Combine(stagingDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                    File.Copy(srcFile, dstFile, overwrite: true);

                    if (i % 15 == 0 || i == files.Count - 1)
                    {
                        double pct = 10.0 + 80.0 * (i + 1) / total;
                        progress.Report(new ToolchainProgress(pct, $"Copying files ({i + 1}/{files.Count})..."));
                    }
                }
            }, ct).ConfigureAwait(false);

            progress.Report(new ToolchainProgress(94, "Finalizing folder import..."));
            ct.ThrowIfCancellationRequested();
            CommitStagingToInstallDir(tool, stagingDir, "imported-folder", Path.GetFileName(fullSrc));
            progress.Report(new ToolchainProgress(100, $"Imported folder into {tool.Scope}/{tool.Id}."));
            return InspectTool(tool, hubRoot);
        }
        finally
        {
            TryDeleteDir(stagingDir);
        }
    }

    public void RemoveInstalledTool(ToolchainToolDef tool)
    {
        string fullToolchain = Path.GetFullPath(ToolchainRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string fullTarget = Path.GetFullPath(GetToolInstallDir(tool));
        if (!fullTarget.StartsWith(fullToolchain, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refusing to delete path outside toolchain root: {fullTarget}");
        }
        if (Directory.Exists(fullTarget))
        {
            Directory.Delete(fullTarget, recursive: true);
        }
        InvalidateToolchainCache();
    }

    public string ExternalLinksFilePath => Path.Combine(GolemRoot, ExternalLinksFileName);

    public Dictionary<string, string> LoadExternalLinks()
    {
        if (!File.Exists(ExternalLinksFilePath))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ExternalLinksFilePath));
            return dict is not null
                ? new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void SaveExternalLinks(Dictionary<string, string> links)
    {
        Directory.CreateDirectory(GolemRoot);
        var ordered = links
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        string tmp = ExternalLinksFilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(ordered, JsonOptions) + "\n");
        File.Move(tmp, ExternalLinksFilePath, overwrite: true);
        InvalidateToolchainCache();
    }

    public string? GetLinkedExternalPath(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return null;
        if (LoadExternalLinks().TryGetValue(toolId, out string? path) && !string.IsNullOrWhiteSpace(path))
        {
            return CrossOsPath.TranslateForCurrentOs(path, GolemRoot) ?? path;
        }
        return null;
    }

    public ToolchainScanResult LinkExternalTool(ToolchainToolDef tool, string selectedPath, string hubRoot)
    {
        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            throw new ArgumentException("Selected path cannot be empty.", nameof(selectedPath));
        }

        string full = Path.GetFullPath(selectedPath.Trim().Trim('"'));
        if (!File.Exists(full) && !Directory.Exists(full))
        {
            throw new FileNotFoundException("Selected file or folder does not exist.", full);
        }

        Dictionary<string, string> links = LoadExternalLinks();
        links[tool.Id] = full;
        SaveExternalLinks(links);
        return InspectTool(tool, hubRoot);
    }

    public void UnlinkExternalTool(ToolchainToolDef tool)
    {
        Dictionary<string, string> links = LoadExternalLinks();
        if (links.Remove(tool.Id))
        {
            SaveExternalLinks(links);
        }
    }

    public static void RunSelfTestExternalLinkRoundTrip()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_extlink_test_{Guid.NewGuid():N}");
        string extDir = Path.Combine(tempRoot, "external_ghidra");
        Directory.CreateDirectory(extDir);
        try
        {
            string markerExe = Path.Combine(extDir, "ghidraRun.bat");
            File.WriteAllText(markerExe, "@echo off\n");

            var svc = new ToolchainManagerService(tempRoot);
            ToolchainToolDef ghidra = svc.Tools.First(t => string.Equals(t.Id, "ghidra", StringComparison.OrdinalIgnoreCase));

            var (beforeReady, total) = svc.GetScopeCounts(ghidra.Scope, tempRoot);
            ToolchainScanResult before = svc.InspectTool(ghidra, tempRoot);
            if (before.Status != ToolchainStatus.NotInstalled)
            {
                throw new InvalidOperationException($"Expected initial external link test tool status NotInstalled, got {before.Status}.");
            }

            ToolchainScanResult linked = svc.LinkExternalTool(ghidra, extDir, tempRoot);
            var (afterReady, afterTotal) = svc.GetScopeCounts(ghidra.Scope, tempRoot);
            if (linked.Status != ToolchainStatus.DetectedExternal
                || !string.Equals(linked.ResolvedPath, Path.GetFullPath(extDir), StringComparison.OrdinalIgnoreCase)
                || afterTotal != total
                || afterReady != beforeReady + 1)
            {
                throw new InvalidOperationException("External tool link round-trip verification failed.");
            }

            svc.UnlinkExternalTool(ghidra);
            ToolchainScanResult unlinked = svc.InspectTool(ghidra, tempRoot);
            if (unlinked.Status != ToolchainStatus.NotInstalled)
            {
                throw new InvalidOperationException($"Expected status NotInstalled after UnlinkExternalTool, got {unlinked.Status}.");
            }
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    public static void RunSelfTestImportRoundTrip()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_tc_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var svc = new ToolchainManagerService(tempRoot);
            ToolchainToolDef dummyTool = new()
            {
                Id = "dummy-tool",
                Scope = "n64",
                Name = "Dummy Tool",
                Description = "Self-test",
                CategoryTag = "TEST",
                InstallKind = ToolchainInstallKind.VisitAndImport,
                ExpectedMarkerFiles = ["tool.exe"]
            };

            string zipPath = Path.Combine(tempRoot, "dummy_release.zip");
            using (ZipArchive arc = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                ZipArchiveEntry e = arc.CreateEntry("dummy-release-v1.2/bin/tool.exe");
                using var w = new StreamWriter(e.Open());
                w.Write("MZ");
            }

            ToolchainScanResult res = svc.ImportSmartPathAsync(
                dummyTool,
                zipPath,
                tempRoot,
                new Progress<ToolchainProgress>(),
                CancellationToken.None).GetAwaiter().GetResult();

            string expectedExe = Path.Combine(svc.GetToolInstallDir(dummyTool), "bin", "tool.exe");
            string expectedManifest = Path.Combine(svc.GetToolInstallDir(dummyTool), ManifestFileName);
            if (res.Status != ToolchainStatus.Installed || !File.Exists(expectedExe) || !File.Exists(expectedManifest))
            {
                throw new InvalidOperationException("Toolchain smart ZIP import round-trip self-test failed.");
            }

            svc.RemoveInstalledTool(dummyTool);
            if (Directory.Exists(svc.GetToolInstallDir(dummyTool)))
            {
                throw new InvalidOperationException("Toolchain RemoveInstalledTool self-test failed.");
            }

            // Also verify smart folder promotion when selecting a file inside extracted_tool/bin/tool.exe
            string extractedRoot = Path.Combine(tempRoot, "extracted_tool");
            string extractedBin = Path.Combine(extractedRoot, "bin");
            string extractedLib = Path.Combine(extractedRoot, "lib");
            Directory.CreateDirectory(extractedBin);
            Directory.CreateDirectory(extractedLib);
            string binExe = Path.Combine(extractedBin, "tool.exe");
            File.WriteAllText(binExe, "MZ");
            File.WriteAllText(Path.Combine(extractedLib, "helper.dll"), "DLL");

            ToolchainScanResult smartFolderRes = svc.ImportSmartPathAsync(
                dummyTool,
                binExe,
                tempRoot,
                new Progress<ToolchainProgress>(),
                CancellationToken.None).GetAwaiter().GetResult();

            string importedHelper = Path.Combine(svc.GetToolInstallDir(dummyTool), "lib", "helper.dll");
            if (smartFolderRes.Status != ToolchainStatus.Installed
                || !File.Exists(expectedExe)
                || !File.Exists(importedHelper))
            {
                throw new InvalidOperationException("Toolchain smart subfolder import self-test failed.");
            }

            svc.RemoveInstalledTool(dummyTool);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    public static void RunSelfTestMultiSegmentDownload()
    {
        const int payloadBytes = 5 * 1024 * 1024;
        byte[] payload = new byte[payloadBytes];
        for (int i = 0; i < payloadBytes; i++)
        {
            payload[i] = (byte)((i * 31 + (i >> 8)) & 0xFF);
        }
        byte[] expectedHash = SHA256.HashData(payload);

        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_dl_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();
        int droppedOnce = 0;

        Task serverLoop = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            using NetworkStream ns = client.GetStream();
                            byte[] hdrBuf = new byte[8192];
                            int hdrLen = 0;
                            string rawReq = "";
                            while (hdrLen < hdrBuf.Length)
                            {
                                int n = await ns.ReadAsync(hdrBuf.AsMemory(hdrLen, hdrBuf.Length - hdrLen), serverCts.Token).ConfigureAwait(false);
                                if (n <= 0) break;
                                hdrLen += n;
                                rawReq = Encoding.ASCII.GetString(hdrBuf, 0, hdrLen);
                                if (rawReq.Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                            }

                            string[] lines = rawReq.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                            if (lines.Length == 0) return;
                            string[] reqLine = lines[0].Split(' ');
                            string method = reqLine.Length > 0 ? reqLine[0] : "GET";
                            string reqPath = reqLine.Length > 1 ? reqLine[1] : "/";

                            long? rangeStart = null;
                            long? rangeEnd = null;
                            foreach (string ln in lines.Skip(1))
                            {
                                if (ln.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                                {
                                    Match rm = Regex.Match(ln, @"bytes=(\d+)-(\d*)");
                                    if (rm.Success)
                                    {
                                        rangeStart = long.Parse(rm.Groups[1].Value);
                                        rangeEnd = rm.Groups[2].Length > 0 ? long.Parse(rm.Groups[2].Value) : payloadBytes - 1;
                                    }
                                }
                            }

                            if (reqPath == "/single.bin")
                            {
                                string hdr = $"HTTP/1.1 200 OK\r\nContent-Length: {payloadBytes}\r\nConnection: close\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), serverCts.Token).ConfigureAwait(false);
                                if (!string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
                                {
                                    await ns.WriteAsync(payload, serverCts.Token).ConfigureAwait(false);
                                }
                                await ns.FlushAsync(serverCts.Token).ConfigureAwait(false);
                                return;
                            }

                            if (string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
                            {
                                string hdr = $"HTTP/1.1 200 OK\r\nContent-Length: {payloadBytes}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), serverCts.Token).ConfigureAwait(false);
                                await ns.FlushAsync(serverCts.Token).ConfigureAwait(false);
                                return;
                            }

                            if (rangeStart.HasValue)
                            {
                                long s = rangeStart.Value;
                                long e = Math.Min(payloadBytes - 1, rangeEnd ?? (payloadBytes - 1));
                                int len = (int)(e - s + 1);
                                string hdr = $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {s}-{e}/{payloadBytes}\r\nContent-Length: {len}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), serverCts.Token).ConfigureAwait(false);
                                if (s > 0 && len > 65536 && Interlocked.CompareExchange(ref droppedOnce, 1, 0) == 0)
                                {
                                    await ns.WriteAsync(payload.AsMemory((int)s, len / 2), serverCts.Token).ConfigureAwait(false);
                                    await ns.FlushAsync(serverCts.Token).ConfigureAwait(false);
                                    return; // Abruptly drop socket to exercise mid-segment resume
                                }
                                await ns.WriteAsync(payload.AsMemory((int)s, len), serverCts.Token).ConfigureAwait(false);
                                await ns.FlushAsync(serverCts.Token).ConfigureAwait(false);
                            }
                            else
                            {
                                string hdr = $"HTTP/1.1 200 OK\r\nContent-Length: {payloadBytes}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), serverCts.Token).ConfigureAwait(false);
                                await ns.WriteAsync(payload, serverCts.Token).ConfigureAwait(false);
                                await ns.FlushAsync(serverCts.Token).ConfigureAwait(false);
                            }
                        }
                        catch { }
                    }
                });
            }
        });

        try
        {
            var messages = new List<string>();
            IProgress<ToolchainProgress> progress = new SyncProgress(p =>
            {
                lock (messages)
                {
                    messages.Add(p.Message);
                }
            });

            string multiOut = Path.Combine(tempRoot, "range_out.bin");
            DownloadFileAsync($"http://127.0.0.1:{port}/range.bin", multiOut, progress, CancellationToken.None)
                .GetAwaiter().GetResult();

            byte[] multiHash = SHA256.HashData(File.ReadAllBytes(multiOut));
            if (!multiHash.SequenceEqual(expectedHash))
            {
                throw new InvalidOperationException("Multi-segment Range download SHA-256 verification failed.");
            }
            if (droppedOnce != 1)
            {
                throw new InvalidOperationException("Multi-segment Range self-test did not exercise socket drop + resume.");
            }
            bool sawMultiStreams;
            lock (messages)
            {
                sawMultiStreams = messages.Any(m => m.Contains("streams", StringComparison.OrdinalIgnoreCase));
            }
            if (!sawMultiStreams)
            {
                throw new InvalidOperationException("Multi-segment Range download did not report multi-stream progress.");
            }

            string singleOut = Path.Combine(tempRoot, "single_out.bin");
            DownloadFileAsync($"http://127.0.0.1:{port}/single.bin", singleOut, new Progress<ToolchainProgress>(), CancellationToken.None)
                .GetAwaiter().GetResult();
            byte[] singleHash = SHA256.HashData(File.ReadAllBytes(singleOut));
            if (!singleHash.SequenceEqual(expectedHash))
            {
                throw new InvalidOperationException("Single-stream fallback download SHA-256 verification failed.");
            }
        }
        finally
        {
            serverCts.Cancel();
            try { listener.Stop(); } catch { }
            try { serverLoop.Wait(1000); } catch { }
            TryDeleteDir(tempRoot);
        }
    }

    public long GetCurrentToolchainSizeBytes()
    {
        if (!Directory.Exists(ToolchainRoot))
        {
            return 0;
        }

        return SumDirectoryBytes(ToolchainRoot, excludeTmp: true);
    }

    public long GetScopeDiskUsageBytes(string scopeId)
    {
        string scopeDir = GetScopeDir(scopeId);
        string? osScopeDir = OperatingSystem.IsWindows()
            ? null
            : Path.Combine(ToolchainRoot, CrossOsPath.OsTag, scopeId);
        bool hasBase = Directory.Exists(scopeDir);
        bool hasOs = !string.IsNullOrEmpty(osScopeDir) && Directory.Exists(osScopeDir);
        if (!hasBase && !hasOs)
        {
            return 0;
        }

        string sig = osScopeDir is null
            ? ComputeScopeSignature(scopeDir)
            : ComputeScopeSignature(scopeDir) + "||" + ComputeScopeSignature(osScopeDir);
        lock (_toolchainCacheLock)
        {
            ToolchainDiskCache cache = EnsureToolchainCacheLoadedUnsafe();
            if (cache.ScopeUsage.TryGetValue(scopeId, out ScopeDiskUsageCacheEntry? hit)
                && string.Equals(hit.Signature, sig, StringComparison.Ordinal))
            {
                return hit.TotalBytes;
            }
        }

        long bytes = (hasBase ? SumDirectoryBytes(scopeDir, excludeTmp: false) : 0)
            + (hasOs ? SumDirectoryBytes(osScopeDir!, excludeTmp: false) : 0);

        lock (_toolchainCacheLock)
        {
            ToolchainDiskCache cache = EnsureToolchainCacheLoadedUnsafe();
            cache.ScopeUsage[scopeId] = new ScopeDiskUsageCacheEntry
            {
                Signature = sig,
                TotalBytes = bytes
            };
            SaveToolchainCacheUnsafe(cache);
        }

        return bytes;
    }

    public void InvalidateToolchainCache()
    {
        lock (_toolchainCacheLock)
        {
            _toolchainCache = null;
            TryDeleteFile(ToolchainCachePath);
        }
    }

    private ToolchainDiskCache EnsureToolchainCacheLoadedUnsafe()
    {
        if (_toolchainCache is not null)
        {
            return _toolchainCache;
        }

        ToolchainDiskCache? loaded = null;
        try
        {
            if (File.Exists(ToolchainCachePath))
            {
                string json = File.ReadAllText(ToolchainCachePath, Encoding.UTF8);
                ToolchainDiskCache? parsed = JsonSerializer.Deserialize<ToolchainDiskCache>(json, CompactCacheJsonOptions);
                if (parsed is not null && parsed.SchemaVersion == ToolchainCacheSchemaVersion)
                {
                    parsed.ScopeUsage = parsed.ScopeUsage is not null
                        ? new Dictionary<string, ScopeDiskUsageCacheEntry>(parsed.ScopeUsage, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, ScopeDiskUsageCacheEntry>(StringComparer.OrdinalIgnoreCase);
                    parsed.Tools = parsed.Tools is not null
                        ? new Dictionary<string, ToolInspectCacheEntry>(parsed.Tools, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, ToolInspectCacheEntry>(StringComparer.OrdinalIgnoreCase);
                    loaded = parsed;
                }
            }
        }
        catch
        {
        }

        _toolchainCache = loaded ?? new ToolchainDiskCache();
        return _toolchainCache;
    }

    private void SaveToolchainCacheUnsafe(ToolchainDiskCache cache)
    {
        try
        {
            string? dir = Path.GetDirectoryName(ToolchainCachePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = ToolchainCachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cache, CompactCacheJsonOptions), Encoding.UTF8);
            File.Move(tmp, ToolchainCachePath, overwrite: true);
        }
        catch
        {
        }
    }

    private static string NormalizeHubRootForCache(string hubRoot)
    {
        if (string.IsNullOrWhiteSpace(hubRoot)) return "";
        try { return Path.GetFullPath(hubRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return hubRoot.Trim(); }
    }

    private static string ComputeScopeSignature(string scopeDir)
    {
        try
        {
            if (!Directory.Exists(scopeDir)) return "missing";
            var sb = new StringBuilder(256);
            sb.Append(Directory.GetLastWriteTimeUtc(scopeDir).Ticks);
            foreach (string sub in Directory.GetDirectories(scopeDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append('|').Append(Path.GetFileName(sub)).Append(':').Append(Directory.GetLastWriteTimeUtc(sub).Ticks);
            }
            string[] topFiles = Directory.GetFiles(scopeDir);
            sb.Append("#f=").Append(topFiles.Length);
            return sb.ToString();
        }
        catch
        {
            return Guid.NewGuid().ToString("N");
        }
    }

    private string ComputeToolCacheSignature(ToolchainToolDef tool, string normHub)
    {
        var sb = new StringBuilder(192);
        string installDir = GetToolInstallDir(tool);
        if (Directory.Exists(installDir))
        {
            sb.Append("I:").Append(Directory.GetLastWriteTimeUtc(installDir).Ticks);
            string manifestPath = Path.Combine(installDir, ManifestFileName);
            if (File.Exists(manifestPath))
            {
                var fi = new FileInfo(manifestPath);
                sb.Append("|M:").Append(fi.LastWriteTimeUtc.Ticks).Append(':').Append(fi.Length);
            }
            else
            {
                sb.Append("|M:0");
            }
        }
        else
        {
            sb.Append("I:0");
        }

        if (File.Exists(ExternalLinksFilePath))
        {
            var lfi = new FileInfo(ExternalLinksFilePath);
            sb.Append("|L:").Append(lfi.LastWriteTimeUtc.Ticks).Append(':').Append(lfi.Length);
        }
        else
        {
            sb.Append("|L:0");
        }

        if (tool.InstallKind == ToolchainInstallKind.Bundled)
        {
            string localBundled = Path.Combine(ToolchainRoot, "bundled", tool.Id);
            sb.Append(Directory.Exists(localBundled)
                ? $"|B:{Directory.GetLastWriteTimeUtc(localBundled).Ticks}"
                : "|B:0");
            sb.Append("|H:").Append(normHub);
        }

        if (tool.ExpectedMarkerFiles.Length > 0)
        {
            sb.Append("|K:").Append(string.Join(',', tool.ExpectedMarkerFiles));
        }

        return sb.ToString();
    }

    private bool IsToolCacheEntryStillValid(ToolInspectCacheEntry hit, ToolchainToolDef tool)
    {
        return hit.Status switch
        {
            ToolchainStatus.Installed => Directory.Exists(GetToolInstallDir(tool)),
            ToolchainStatus.DetectedExternal => !string.IsNullOrWhiteSpace(hit.ResolvedPath)
                && (File.Exists(hit.ResolvedPath) || Directory.Exists(hit.ResolvedPath)),
            ToolchainStatus.BundledReady => !string.IsNullOrWhiteSpace(hit.ResolvedPath)
                && (File.Exists(hit.ResolvedPath) || Directory.Exists(hit.ResolvedPath)),
            _ => true
        };
    }

    public static void RunSelfTestToolchainCache()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_tccache_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var svc = new ToolchainManagerService(tempRoot);
            ToolchainToolDef dummyTool = new()
            {
                Id = "cache-probe",
                Scope = "shared",
                Name = "Cache Probe",
                Description = "Test",
                CategoryTag = "Test",
                InstallKind = ToolchainInstallKind.DirectUrl,
                ExpectedMarkerFiles = ["probe.exe"]
            };

            string installDir = svc.GetToolInstallDir(dummyTool);
            Directory.CreateDirectory(installDir);
            File.WriteAllBytes(Path.Combine(installDir, "probe.exe"), new byte[256]);
            File.WriteAllText(
                Path.Combine(installDir, ManifestFileName),
                JsonSerializer.Serialize(new ToolchainManifest
                {
                    ToolId = dummyTool.Id,
                    Scope = dummyTool.Scope,
                    Source = "test",
                    VersionTag = "1.0.0"
                }, JsonOptions));

            ToolchainScanResult first = svc.InspectTool(dummyTool, tempRoot);
            long firstBytes = svc.GetScopeDiskUsageBytes("shared");
            if (first.Status != ToolchainStatus.Installed || first.VersionLabel != "1.0.0" || firstBytes < 256)
            {
                throw new InvalidOperationException("Toolchain cache self-test initial scan failed.");
            }
            if (!File.Exists(svc.ToolchainCachePath))
            {
                throw new InvalidOperationException("Expected golem_toolchain_cache.json to be created.");
            }

            // Fresh instance must load cached size/inspection from disk
            var svc2 = new ToolchainManagerService(tempRoot);
            ToolchainScanResult second = svc2.InspectTool(dummyTool, tempRoot);
            long secondBytes = svc2.GetScopeDiskUsageBytes("shared");
            if (second.Status != ToolchainStatus.Installed || second.VersionLabel != "1.0.0" || secondBytes != firstBytes)
            {
                throw new InvalidOperationException("Toolchain cache self-test warm reload mismatch.");
            }

            // Removing tool must invalidate cache and reflect NotInstalled + 0 bytes
            svc2.RemoveInstalledTool(dummyTool);
            if (File.Exists(svc2.ToolchainCachePath))
            {
                throw new InvalidOperationException("Expected RemoveInstalledTool to invalidate toolchain cache file.");
            }
            ToolchainScanResult afterRemove = svc2.InspectTool(dummyTool, tempRoot);
            long bytesAfterRemove = svc2.GetScopeDiskUsageBytes("shared");
            if (afterRemove.Status != ToolchainStatus.NotInstalled || bytesAfterRemove != 0)
            {
                throw new InvalidOperationException("Toolchain cache self-test post-remove check failed.");
            }
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    private static long SumDirectoryBytes(string rootDir, bool excludeTmp)
    {
        long total = 0;
        try
        {
            string tmpPrefix = Path.GetFullPath(Path.Combine(rootDir, ".tmp")).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (string file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
            {
                if (excludeTmp && Path.GetFullPath(file).StartsWith(tmpPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    public ToolchainLatestInfo? TryGetCachedLatestInfo(string toolId)
    {
        Dictionary<string, ToolchainLatestInfo> cache = LoadLatestVersionsCache();
        return cache.TryGetValue(toolId, out ToolchainLatestInfo? info) ? info : null;
    }

    public async Task<ToolchainCheckResult> CheckForLatestVersionsAsync(
        string hubRoot,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        List<ToolchainToolDef> checkable = Tools
            .Where(t => t.InstallKind is ToolchainInstallKind.GitHubRelease or ToolchainInstallKind.DirectUrl)
            .ToList();

        Dictionary<string, ToolchainLatestInfo> cache = LoadLatestVersionsCache();
        var updates = new List<ToolchainUpdateCandidate>();
        int checkedCount = 0;
        int errorCount = 0;
        string? lastError = null;

        for (int i = 0; i < checkable.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            ToolchainToolDef tool = checkable[i];
            double pct = 5.0 + 90.0 * i / Math.Max(1, checkable.Count);
            progress.Report(new ToolchainProgress(pct, $"Checking {tool.Name} ({i + 1}/{checkable.Count})..."));

            try
            {
                (_, _, string latestVer, long assetSize) = await ResolveUpstreamVersionAsync(tool, ct).ConfigureAwait(false);
                checkedCount++;

                cache[tool.Id] = new ToolchainLatestInfo
                {
                    ToolId = tool.Id,
                    LatestVersion = latestVer,
                    AssetSizeBytes = assetSize,
                    CheckedAtUtc = DateTime.UtcNow.ToString("O")
                };

                ToolchainScanResult scan = InspectTool(tool, hubRoot);
                if (scan.Status == ToolchainStatus.Installed)
                {
                    string currentVer = (scan.VersionLabel ?? "").Trim();
                    if (!IsVersionUpToDate(currentVer, latestVer))
                    {
                        long estBytes = tool.EstimatedInstalledBytes > 0 ? tool.EstimatedInstalledBytes : assetSize;
                        updates.Add(new ToolchainUpdateCandidate(
                            tool,
                            string.IsNullOrWhiteSpace(currentVer) ? "unknown" : currentVer,
                            latestVer,
                            estBytes));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                errorCount++;
                lastError = $"{tool.Name}: {ex.Message}";
            }
        }

        SaveLatestVersionsCache(cache);
        progress.Report(new ToolchainProgress(100, $"Checked {checkedCount} tools."));
        return new ToolchainCheckResult(updates, checkedCount, errorCount, lastError);
    }

    private async Task<(string Url, string FileName, string VersionTag, long AssetSizeBytes)> ResolveUpstreamVersionAsync(
        ToolchainToolDef tool,
        CancellationToken ct)
    {
        if (tool.InstallKind == ToolchainInstallKind.GitHubRelease)
        {
            return await ResolveGitHubAssetAsync(tool, ct).ConfigureAwait(false);
        }

        if (string.Equals(tool.Id, "jdk", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var headReq = new HttpRequestMessage(HttpMethod.Head, tool.DirectDownloadUrl);
                using var headCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headCts.CancelAfter(TimeSpan.FromSeconds(15));
                using HttpResponseMessage headResp = await DownloadHttp
                    .SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, headCts.Token)
                    .ConfigureAwait(false);
                if (headResp.IsSuccessStatusCode)
                {
                    string finalUrl = headResp.RequestMessage?.RequestUri?.AbsoluteUri ?? tool.DirectDownloadUrl;
                    Match verMatch = Regex.Match(finalUrl, @"/resources/([0-9]+(?:\.[0-9]+)+)/");
                    string verTag = verMatch.Success ? $"jdk-{verMatch.Groups[1].Value}" : "jdk-25-latest";
                    string pkgName = Path.GetFileName(new Uri(finalUrl).AbsolutePath);
                    if (string.IsNullOrWhiteSpace(pkgName))
                    {
                        pkgName = tool.DirectFileName;
                    }
                    long size = headResp.Content.Headers.ContentLength ?? tool.EstimatedInstalledBytes;
                    return (finalUrl, pkgName, verTag, size);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }

            try
            {
                const string adoptiumMeta = "https://api.adoptium.net/v3/assets/latest/25/hotspot?architecture=x64&image_type=jdk&os=windows&vendor=eclipse";
                using HttpResponseMessage resp = await Http.GetAsync(adoptiumMeta, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    {
                        JsonElement first = doc.RootElement[0];
                        string relName = first.TryGetProperty("release_name", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String
                            ? rEl.GetString() ?? "jdk-25"
                            : "jdk-25";
                        if (first.TryGetProperty("binary", out JsonElement binEl)
                            && binEl.TryGetProperty("package", out JsonElement pkgEl))
                        {
                            string link = pkgEl.TryGetProperty("link", out JsonElement lEl) ? lEl.GetString() ?? tool.DirectDownloadUrl : tool.DirectDownloadUrl;
                            string pkgName = pkgEl.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() ?? tool.DirectFileName : tool.DirectFileName;
                            long size = pkgEl.TryGetProperty("size", out JsonElement sEl) && sEl.TryGetInt64(out long sVal) ? sVal : 0;
                            return (link, pkgName, relName, size);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }

            return (tool.DirectDownloadUrl, string.IsNullOrWhiteSpace(tool.DirectFileName) ? "amazon-corretto-25-x64-windows-jdk.zip" : tool.DirectFileName, "jdk-25-latest", tool.EstimatedInstalledBytes);
        }

        if (string.Equals(tool.Id, "sdl2", StringComparison.OrdinalIgnoreCase))
        {
            const string fallbackVer = "release-2.32.10";
            try
            {
                const string tagsUrl = "https://api.github.com/repos/libsdl-org/SDL/tags?per_page=100";
                using JsonDocument tagsDoc = await FetchGitHubJsonAsync(tagsUrl, ct).ConfigureAwait(false);
                if (tagsDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement tagItem in tagsDoc.RootElement.EnumerateArray())
                    {
                        string? tagName = tagItem.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                            ? nEl.GetString()
                            : null;
                        if (string.IsNullOrWhiteSpace(tagName)
                            || !tagName.StartsWith("release-2.", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string relUrl = $"https://api.github.com/repos/libsdl-org/SDL/releases/tags/{tagName}";
                        using JsonDocument relDoc = await FetchGitHubJsonAsync(relUrl, ct).ConfigureAwait(false);
                        var sdl2Rx = new Regex(@"SDL2-devel-.*-mingw\.zip$", RegexOptions.IgnoreCase);
                        if (TryMatchReleaseAssets(relDoc.RootElement, sdl2Rx, out var matched, out _))
                        {
                            return matched;
                        }
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            return (
                tool.DirectDownloadUrl ?? "",
                string.IsNullOrWhiteSpace(tool.DirectFileName) ? "SDL2-devel-2.32.10-mingw.zip" : tool.DirectFileName,
                fallbackVer,
                tool.EstimatedInstalledBytes);
        }

        Match ghArchiveMatch = Regex.Match(
            tool.DirectDownloadUrl ?? "",
            @"^https://github\.com/([^/]+/[^/]+)/archive/refs/heads/([^/.]+)\.zip$",
            RegexOptions.IgnoreCase);
        if (ghArchiveMatch.Success)
        {
            string ownerRepo = ghArchiveMatch.Groups[1].Value;
            string branch = ghArchiveMatch.Groups[2].Value;
            string ver = branch;
            try
            {
                string commitUrl = $"https://api.github.com/repos/{ownerRepo}/commits/{branch}";
                using JsonDocument doc = await FetchGitHubJsonAsync(commitUrl, ct).ConfigureAwait(false);
                JsonElement root = doc.RootElement;
                string sha = root.TryGetProperty("sha", out JsonElement shaEl) && shaEl.ValueKind == JsonValueKind.String
                    ? shaEl.GetString() ?? ""
                    : "";
                string date = "";
                if (root.TryGetProperty("commit", out JsonElement cEl)
                    && cEl.TryGetProperty("committer", out JsonElement cmEl)
                    && cmEl.TryGetProperty("date", out JsonElement dEl)
                    && dEl.ValueKind == JsonValueKind.String)
                {
                    string rawDate = dEl.GetString() ?? "";
                    if (rawDate.Length >= 10) date = rawDate[..10];
                }
                if (sha.Length >= 7)
                {
                    ver = string.IsNullOrEmpty(date) ? sha[..7] : $"{date} ({sha[..7]})";
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            return (
                tool.DirectDownloadUrl ?? "",
                string.IsNullOrWhiteSpace(tool.DirectFileName) ? $"{tool.Id}-{branch}.zip" : tool.DirectFileName,
                ver,
                tool.EstimatedInstalledBytes);
        }

        return (
            tool.DirectDownloadUrl ?? "",
            string.IsNullOrWhiteSpace(tool.DirectFileName) ? $"{tool.Id}.zip" : tool.DirectFileName,
            "upstream",
            tool.EstimatedInstalledBytes);
    }

    private Dictionary<string, ToolchainLatestInfo> LoadLatestVersionsCache()
    {
        string path = Path.Combine(ToolchainRoot, LatestCacheFileName);
        if (!File.Exists(path)) return new Dictionary<string, ToolchainLatestInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var list = JsonSerializer.Deserialize<List<ToolchainLatestInfo>>(File.ReadAllText(path));
            var dict = new Dictionary<string, ToolchainLatestInfo>(StringComparer.OrdinalIgnoreCase);
            if (list is not null)
            {
                foreach (ToolchainLatestInfo item in list)
                {
                    if (!string.IsNullOrWhiteSpace(item.ToolId))
                    {
                        dict[item.ToolId] = item;
                    }
                }
            }
            return dict;
        }
        catch
        {
            return new Dictionary<string, ToolchainLatestInfo>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveLatestVersionsCache(Dictionary<string, ToolchainLatestInfo> cache)
    {
        try
        {
            Directory.CreateDirectory(ToolchainRoot);
            string path = Path.Combine(ToolchainRoot, LatestCacheFileName);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cache.Values.OrderBy(x => x.ToolId).ToList(), JsonOptions) + "\n");
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    private void SaveSingleLatestCache(string toolId, string versionTag, long assetSizeBytes)
    {
        Dictionary<string, ToolchainLatestInfo> cache = LoadLatestVersionsCache();
        cache[toolId] = new ToolchainLatestInfo
        {
            ToolId = toolId,
            LatestVersion = versionTag,
            AssetSizeBytes = assetSizeBytes,
            CheckedAtUtc = DateTime.UtcNow.ToString("O")
        };
        SaveLatestVersionsCache(cache);
    }

    private async Task<(string Url, string FileName, string VersionTag, long AssetSizeBytes)> ResolveGitHubAssetAsync(
        ToolchainToolDef tool,
        CancellationToken ct)
    {
        Regex? pattern = !string.IsNullOrWhiteSpace(tool.AssetRegex)
            ? new Regex(tool.AssetRegex, RegexOptions.IgnoreCase | RegexOptions.Compiled)
            : null;

        string latestUrl = $"https://api.github.com/repos/{tool.GitHubRepo}/releases/latest";
        using JsonDocument latestDoc = await FetchGitHubJsonAsync(latestUrl, ct).ConfigureAwait(false);
        JsonElement latestRoot = latestDoc.RootElement;

        if (TryMatchReleaseAssets(latestRoot, pattern, out var matched, out var fallback))
        {
            return matched;
        }

        if (pattern is not null)
        {
            string listUrl = $"https://api.github.com/repos/{tool.GitHubRepo}/releases?per_page=30";
            using JsonDocument listDoc = await FetchGitHubJsonAsync(listUrl, ct).ConfigureAwait(false);
            if (listDoc.RootElement.ValueKind == JsonValueKind.Array)
            {
                (string Url, string FileName, string VersionTag, long AssetSizeBytes)? prereleaseMatch = null;
                foreach (JsonElement rel in listDoc.RootElement.EnumerateArray())
                {
                    bool isDraft = rel.TryGetProperty("draft", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.True;
                    if (isDraft) continue;
                    bool isPre = rel.TryGetProperty("prerelease", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.True;

                    if (TryMatchReleaseAssets(rel, pattern, out var relMatch, out _))
                    {
                        if (!isPre) return relMatch;
                        prereleaseMatch ??= relMatch;
                    }
                }
                if (prereleaseMatch.HasValue)
                {
                    return prereleaseMatch.Value;
                }
            }
        }

        if (fallback.HasValue)
        {
            return fallback.Value;
        }

        throw new InvalidOperationException("No matching Windows archive found in upstream releases.");
    }

    private static async Task<JsonDocument> FetchGitHubJsonAsync(string apiUrl, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using HttpResponseMessage resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException(
                "GitHub API rate limit reached. Click 'Site ↗', download the Windows archive, and use 'Import'.");
        }
        resp.EnsureSuccessStatusCode();

        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private static bool TryMatchReleaseAssets(
        JsonElement releaseRoot,
        Regex? pattern,
        out (string Url, string FileName, string VersionTag, long AssetSizeBytes) matched,
        out (string Url, string FileName, string VersionTag, long AssetSizeBytes)? fallback)
    {
        matched = default;
        fallback = null;

        string tag = releaseRoot.TryGetProperty("tag_name", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String
            ? tagEl.GetString() ?? "latest"
            : "latest";

        if (string.Equals(tag, "latest", StringComparison.OrdinalIgnoreCase)
            && releaseRoot.TryGetProperty("published_at", out JsonElement pubEl)
            && pubEl.ValueKind == JsonValueKind.String)
        {
            string pub = pubEl.GetString() ?? "";
            if (pub.Length >= 10)
            {
                tag = $"latest-{pub[..10]}";
            }
        }

        if (!releaseRoot.TryGetProperty("assets", out JsonElement assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement asset in assetsEl.EnumerateArray())
        {
            string? name = asset.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() : null;
            string? url = asset.TryGetProperty("browser_download_url", out JsonElement uEl) ? uEl.GetString() : null;
            long size = asset.TryGetProperty("size", out JsonElement sEl) && sEl.TryGetInt64(out long sVal) ? sVal : 0;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            if (pattern is not null && pattern.IsMatch(name))
            {
                matched = (url, name, tag, size);
                return true;
            }

            if (fallback is null
                && (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                && (name.Contains("win", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("x64", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("x86_64", StringComparison.OrdinalIgnoreCase)))
            {
                fallback = (url, name, tag, size);
            }
        }

        return false;
    }

    private sealed class SyncProgress(Action<ToolchainProgress> handler) : IProgress<ToolchainProgress>
    {
        public void Report(ToolchainProgress value) => handler(value);
    }

    private sealed class RangeNotSupportedException : Exception;

    private readonly record struct DownloadProbeResult(
        string FinalUrl,
        long? TotalBytes,
        bool SupportsRanges);

    internal static async Task DownloadFileAsync(
        string url,
        string destPath,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct,
        IReadOnlyList<string>? fallbackUrls = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(url))
        {
            candidates.Add(url.Trim());
        }
        if (fallbackUrls is not null)
        {
            foreach (string mirror in fallbackUrls)
            {
                if (!string.IsNullOrWhiteSpace(mirror)
                    && !candidates.Contains(mirror.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(mirror.Trim());
                }
            }
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("No download URL provided.");
        }

        Exception? lastErr = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string candidate = candidates[i];
            if (i > 0)
            {
                progress.Report(new ToolchainProgress(5, "Primary source failed, switching to fallback mirror...", IsIndeterminate: true));
            }

            try
            {
                DownloadProbeResult probe = await ProbeDownloadAsync(candidate, ct).ConfigureAwait(false);
                if (probe.SupportsRanges && probe.TotalBytes is >= 4L * 1024 * 1024)
                {
                    try
                    {
                        await DownloadSegmentedAsync(probe.FinalUrl, probe.TotalBytes.Value, destPath, progress, ct).ConfigureAwait(false);
                        return;
                    }
                    catch (RangeNotSupportedException)
                    {
                        TryDeleteFile(destPath);
                    }
                }

                await DownloadSingleStreamAsync(probe.FinalUrl, probe.TotalBytes, destPath, progress, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDeleteFile(destPath);
                throw;
            }
            catch (Exception ex) when (i + 1 < candidates.Count)
            {
                lastErr = ex;
                TryDeleteFile(destPath);
            }
        }

        if (lastErr is not null)
        {
            throw lastErr;
        }
    }

    private static async Task<DownloadProbeResult> ProbeDownloadAsync(string url, CancellationToken ct)
    {
        string finalUrl = url;
        long? totalBytes = null;
        bool supportsRanges = false;

        try
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
            using var headCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headCts.CancelAfter(TimeSpan.FromSeconds(25));
            using HttpResponseMessage headResp = await DownloadHttp
                .SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, headCts.Token)
                .ConfigureAwait(false);

            if (headResp.IsSuccessStatusCode)
            {
                finalUrl = headResp.RequestMessage?.RequestUri?.AbsoluteUri ?? finalUrl;
                totalBytes = headResp.Content.Headers.ContentLength;
                supportsRanges = headResp.Headers.AcceptRanges.Any(
                    r => string.Equals(r, "bytes", StringComparison.OrdinalIgnoreCase));
                if (supportsRanges && totalBytes is > 0)
                {
                    return new DownloadProbeResult(finalUrl, totalBytes, true);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall through to 1-byte Range probe (some CDNs reject or omit headers on HEAD)
        }

        try
        {
            using var probeReq = new HttpRequestMessage(HttpMethod.Get, finalUrl);
            probeReq.Headers.Range = new RangeHeaderValue(0, 0);
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(25));
            using HttpResponseMessage probeResp = await DownloadHttp
                .SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token)
                .ConfigureAwait(false);

            finalUrl = probeResp.RequestMessage?.RequestUri?.AbsoluteUri ?? finalUrl;
            if (probeResp.StatusCode == HttpStatusCode.PartialContent)
            {
                long? crLen = probeResp.Content.Headers.ContentRange?.Length;
                if (crLen is > 0)
                {
                    totalBytes = crLen;
                }
                supportsRanges = totalBytes is > 0;
            }
            else if (probeResp.IsSuccessStatusCode)
            {
                totalBytes ??= probeResp.Content.Headers.ContentLength;
                supportsRanges = false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Let DownloadSingleStreamAsync attempt and surface any terminal error
        }

        return new DownloadProbeResult(finalUrl, totalBytes, supportsRanges);
    }

    private static async Task DownloadSegmentedAsync(
        string url,
        long totalBytes,
        string destPath,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        const int bufferSize = 262144;
        const int maxRetriesPerSegment = 4;
        int segmentCount = Math.Clamp((int)(totalBytes / (4L * 1024 * 1024)), 2, 8);
        long chunkSize = (totalBytes + segmentCount - 1) / segmentCount;

        var sw = Stopwatch.StartNew();
        long downloadedTotal = 0;
        long lastReportTicks = 0;

        progress.Report(new ToolchainProgress(5, $"Starting {segmentCount}-stream download ({FormatBytes(totalBytes)})..."));

        using SafeFileHandle handle = File.OpenHandle(
            destPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            FileOptions.Asynchronous,
            preallocationSize: totalBytes);
        RandomAccess.SetLength(handle, totalBytes);

        using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = new List<Task>(segmentCount);

        for (int s = 0; s < segmentCount; s++)
        {
            long segStart = s * chunkSize;
            if (segStart >= totalBytes)
            {
                break;
            }
            long segEnd = Math.Min(totalBytes - 1, segStart + chunkSize - 1);
            long segLength = segEnd - segStart + 1;

            tasks.Add(Task.Run(async () =>
            {
                byte[] buffer = new byte[bufferSize];
                long segWritten = 0;

                for (int attempt = 0; ; attempt++)
                {
                    abortCts.Token.ThrowIfCancellationRequested();
                    long reqStart = segStart + segWritten;
                    if (reqStart > segEnd)
                    {
                        break;
                    }

                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.Range = new RangeHeaderValue(reqStart, segEnd);

                        using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(abortCts.Token);
                        hdrCts.CancelAfter(TimeSpan.FromSeconds(30));
                        using HttpResponseMessage resp = await DownloadHttp
                            .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token)
                            .ConfigureAwait(false);

                        if (resp.StatusCode == HttpStatusCode.OK && segStart == 0 && segWritten == 0)
                        {
                            throw new RangeNotSupportedException();
                        }
                        if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests)
                        {
                            throw new InvalidOperationException("Download blocked or rate-limited by upstream host. Try again later or place the tool folder directly inside Golem's toolchain directory.");
                        }
                        if (resp.StatusCode != HttpStatusCode.PartialContent)
                        {
                            resp.EnsureSuccessStatusCode();
                            throw new RangeNotSupportedException();
                        }

                        await using Stream src = await resp.Content.ReadAsStreamAsync(abortCts.Token).ConfigureAwait(false);
                        while (segWritten < segLength)
                        {
                            int maxRead = (int)Math.Min(buffer.Length, segLength - segWritten);
                            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(abortCts.Token);
                            readCts.CancelAfter(TimeSpan.FromSeconds(45));
                            int read = await src.ReadAsync(buffer.AsMemory(0, maxRead), readCts.Token).ConfigureAwait(false);
                            if (read <= 0)
                            {
                                break;
                            }

                            await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), segStart + segWritten, abortCts.Token).ConfigureAwait(false);
                            segWritten += read;
                            long totalNow = Interlocked.Add(ref downloadedTotal, read);

                            long nowTicks = sw.ElapsedMilliseconds;
                            long prevTicks = Interlocked.Read(ref lastReportTicks);
                            if ((nowTicks - prevTicks >= 150 || totalNow >= totalBytes)
                                && Interlocked.CompareExchange(ref lastReportTicks, nowTicks, prevTicks) == prevTicks)
                            {
                                double pct = 5.0 + 70.0 * totalNow / totalBytes;
                                double secs = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                                double speedBps = totalNow / secs;
                                progress.Report(new ToolchainProgress(
                                    pct,
                                    $"Downloading {FormatBytes(totalNow)} / {FormatBytes(totalBytes)} ({FormatSpeed(speedBps)} · {segmentCount} streams)..."));
                            }
                        }

                        if (segWritten >= segLength)
                        {
                            break;
                        }

                        throw new IOException($"Segment truncated early ({segWritten}/{segLength} bytes).");
                    }
                    catch (RangeNotSupportedException)
                    {
                        abortCts.Cancel();
                        throw;
                    }
                    catch (InvalidOperationException)
                    {
                        abortCts.Cancel();
                        throw;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch when (attempt < maxRetriesPerSegment)
                    {
                        int delayMs = 1000 * (1 << Math.Min(attempt, 3));
                        await Task.Delay(delayMs, abortCts.Token).ConfigureAwait(false);
                    }
                }
            }, abortCts.Token));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        long finalTotal = Interlocked.Read(ref downloadedTotal);
        if (finalTotal != totalBytes)
        {
            throw new IOException($"Downloaded size mismatch ({finalTotal} of {totalBytes} bytes).");
        }

        double totalSecs = Math.Max(0.1, sw.Elapsed.TotalSeconds);
        progress.Report(new ToolchainProgress(
            75,
            $"Downloaded {FormatBytes(totalBytes)} ({FormatSpeed(totalBytes / totalSecs)} · {segmentCount} streams)."));
    }

    private static async Task DownloadSingleStreamAsync(
        string url,
        long? knownTotalBytes,
        string destPath,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        const int bufferSize = 262144;
        const int maxRetries = 3;
        byte[] buffer = new byte[bufferSize];

        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hdrCts.CancelAfter(TimeSpan.FromSeconds(30));
                using HttpResponseMessage resp = await DownloadHttp
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token)
                    .ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    throw new InvalidOperationException("Download blocked or rate-limited by upstream host. Try again later or place the tool folder directly inside Golem's toolchain directory.");
                }
                resp.EnsureSuccessStatusCode();

                long? totalBytes = resp.Content.Headers.ContentLength ?? knownTotalBytes;
                await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using FileStream dst = new(destPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);

                var sw = Stopwatch.StartNew();
                long readTotal = 0;
                long lastReportMs = 0;
                int read;
                while (true)
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(TimeSpan.FromSeconds(45));
                    read = await src.ReadAsync(buffer.AsMemory(), readCts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    readTotal += read;

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= 150 || (totalBytes.HasValue && readTotal == totalBytes.Value))
                    {
                        lastReportMs = nowMs;
                        double speedBps = readTotal / Math.Max(0.1, sw.Elapsed.TotalSeconds);
                        if (totalBytes is > 0)
                        {
                            double pct = 5.0 + 70.0 * readTotal / totalBytes.Value;
                            progress.Report(new ToolchainProgress(pct, $"Downloading {FormatBytes(readTotal)} / {FormatBytes(totalBytes.Value)} ({FormatSpeed(speedBps)})..."));
                        }
                        else
                        {
                            progress.Report(new ToolchainProgress(35, $"Downloading {FormatBytes(readTotal)} ({FormatSpeed(speedBps)})...", IsIndeterminate: true));
                        }
                    }
                }

                if (totalBytes is > 0 && readTotal != totalBytes.Value)
                {
                    throw new IOException($"Download truncated early ({readTotal}/{totalBytes.Value} bytes).");
                }
                return;
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch when (attempt < maxRetries)
            {
                TryDeleteFile(destPath);
                int delayMs = 1000 * (1 << attempt);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024.0 * 1024.0) return $"{bytesPerSecond / (1024.0 * 1024.0):F2} MB/s";
        if (bytesPerSecond >= 1024.0) return $"{bytesPerSecond / 1024.0:F0} KB/s";
        return $"{bytesPerSecond:F0} B/s";
    }

    private async Task InstallDownloadedPayloadAsync(
        ToolchainToolDef tool,
        string payloadPath,
        string displayFileName,
        string sourceLabel,
        string versionTag,
        double startPct,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        string stagingDir = CreateStagingDir(tool.Id);
        string lower = displayFileName.ToLowerInvariant();
        try
        {
            if (lower.EndsWith(".zip", StringComparison.Ordinal) || lower.EndsWith(".nupkg", StringComparison.Ordinal))
            {
                await Task.Run(() => ExtractZipSafe(payloadPath, stagingDir, startPct, 94.0, progress, ct), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                UnwrapSingleSubdirectory(stagingDir);
            }
            else if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
            {
                await Task.Run(() => ExtractTarGzSafe(payloadPath, stagingDir, startPct, 94.0, progress, ct), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                UnwrapSingleSubdirectory(stagingDir);
            }
            else if (lower.EndsWith(".tar.xz", StringComparison.Ordinal) || lower.EndsWith(".txz", StringComparison.Ordinal))
            {
                await ExtractTarWithSystemAsync(payloadPath, stagingDir, progress, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                UnwrapSingleSubdirectory(stagingDir);
            }
            else if (lower.EndsWith(".7z", StringComparison.Ordinal))
            {
                await ExtractSevenZipAsync(payloadPath, stagingDir, progress, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                UnwrapSingleSubdirectory(stagingDir);
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                progress.Report(new ToolchainProgress(85, $"Installing {displayFileName}..."));
                Directory.CreateDirectory(stagingDir);
                string dstFile = Path.Combine(stagingDir, displayFileName);
                File.Copy(payloadPath, dstFile, overwrite: true);
                PlatformShell.TryEnsureExecutableBit(dstFile);
            }

            ct.ThrowIfCancellationRequested();
            progress.Report(new ToolchainProgress(96, "Writing manifest..."));
            CommitStagingToInstallDir(tool, stagingDir, sourceLabel, versionTag);
        }
        finally
        {
            TryDeleteDir(stagingDir);
        }
    }

    private async Task<ToolchainScanResult> InstallPipPackagesAsync(
        ToolchainToolDef tool,
        string hubRoot,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        ToolchainToolDef? uvTool = Tools.FirstOrDefault(t => string.Equals(t.Id, "uv", StringComparison.OrdinalIgnoreCase));
        string uvRoot = uvTool is not null ? GetToolInstallDir(uvTool) : Path.Combine(ToolchainRoot, "shared", "uv");
        string? uvExe = Directory.Exists(uvRoot)
            ? FindFirstMarker(uvRoot, OperatingSystem.IsWindows() ? ["uv.exe"] : ["uv", "uv.exe"], maxDepth: 3)
            : null;
        if (uvExe is null && !OperatingSystem.IsWindows())
        {
            uvExe = PlatformShell.FindSystemExecutable("uv");
        }
        string? pythonExe = uvExe is null ? FindPythonExecutable(hubRoot) : null;

        if (uvExe is null && pythonExe is null)
        {
            throw new InvalidOperationException(
                "Install 'uv (Portable Python & Pip)' in Baseline first (or install Python 3 on PATH).");
        }

        string stagingDir = CreateStagingDir(tool.Id);
        try
        {
            static async Task RunCommandAsync(
                ProcessStartInfo psi,
                double reportPct,
                string failPrefix,
                IProgress<ToolchainProgress> prog,
                CancellationToken token)
            {
                using var proc = Process.Start(psi)
                    ?? throw new InvalidOperationException($"Failed to launch {failPrefix}.");

                using CancellationTokenRegistration reg = token.Register(() =>
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                });

                string lastErr = "";
                Task outTask = Task.Run(async () =>
                {
                    while (await proc.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            prog.Report(new ToolchainProgress(reportPct, Truncate(line.Trim(), 82), IsIndeterminate: true));
                        }
                    }
                }, token);
                Task errTask = Task.Run(async () =>
                {
                    while (await proc.StandardError.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            lastErr = line.Trim();
                        }
                    }
                }, token);

                await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(token)).ConfigureAwait(false);
                if (proc.ExitCode != 0)
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(lastErr)
                        ? $"{failPrefix} exited with code {proc.ExitCode}."
                        : $"{failPrefix} failed: {Truncate(lastErr, 140)}");
                }
            }

            string sourceLabel;
            if (uvExe is not null)
            {
                string uvPythonDir = Path.Combine(uvRoot, "python");
                string uvCacheDir = Path.Combine(ToolchainRoot, ".tmp", "uv-cache");
                Directory.CreateDirectory(uvPythonDir);
                Directory.CreateDirectory(uvCacheDir);

                ProcessStartInfo MakeUvPsi(params string[] args)
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = uvExe,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    psi.Environment["UV_PYTHON_INSTALL_DIR"] = uvPythonDir;
                    psi.Environment["UV_CACHE_DIR"] = uvCacheDir;
                    foreach (string a in args) psi.ArgumentList.Add(a);
                    return psi;
                }

                progress.Report(new ToolchainProgress(10, "Preparing portable Python 3.12 via uv...", IsIndeterminate: true));
                await RunCommandAsync(
                    MakeUvPsi("python", "install", "3.12"),
                    reportPct: 22,
                    failPrefix: "uv python install",
                    progress,
                    ct).ConfigureAwait(false);

                progress.Report(new ToolchainProgress(35, $"Installing {tool.PipPackages.Length} Python packages via uv...", IsIndeterminate: true));
                var pipArgs = new List<string> { "pip", "install", "--python", "3.12", "--target", stagingDir };
                pipArgs.AddRange(tool.PipPackages);
                await RunCommandAsync(
                    MakeUvPsi([.. pipArgs]),
                    reportPct: 65,
                    failPrefix: "uv pip install",
                    progress,
                    ct).ConfigureAwait(false);

                sourceLabel = "uv";
            }
            else
            {
                progress.Report(new ToolchainProgress(15, $"Installing {tool.PipPackages.Length} Python packages via pip...", IsIndeterminate: true));
                var psi = new ProcessStartInfo
                {
                    FileName = pythonExe!,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-m");
                psi.ArgumentList.Add("pip");
                psi.ArgumentList.Add("install");
                psi.ArgumentList.Add("--upgrade");
                psi.ArgumentList.Add("--no-warn-script-location");
                psi.ArgumentList.Add("--target");
                psi.ArgumentList.Add(stagingDir);
                foreach (string pkg in tool.PipPackages)
                {
                    psi.ArgumentList.Add(pkg);
                }

                await RunCommandAsync(psi, reportPct: 55, failPrefix: "pip", progress, ct).ConfigureAwait(false);
                sourceLabel = "pip";
            }

            CommitStagingToInstallDir(tool, stagingDir, sourceLabel, string.Join(" ", tool.PipPackages));
            progress.Report(new ToolchainProgress(100, $"Installed {tool.Name}."));
            return InspectTool(tool, hubRoot);
        }
        finally
        {
            TryDeleteDir(stagingDir);
        }
    }

    private static async Task ExtractTarWithSystemAsync(
        string archivePath,
        string stagingDir,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        string? tarExe = PlatformShell.FindSystemExecutable("tar");
        if (tarExe is null)
        {
            throw new InvalidOperationException("Extracting .tar.xz archives requires 'tar' on PATH.");
        }
        progress.Report(new ToolchainProgress(45, "Extracting .tar.xz archive...", IsIndeterminate: true));
        Directory.CreateDirectory(stagingDir);
        var psi = new ProcessStartInfo
        {
            FileName = tarExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-xf");
        psi.ArgumentList.Add(archivePath);
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(stagingDir);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch tar.");
        using CancellationTokenRegistration reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"tar exited with code {proc.ExitCode}.");
        }
    }

    private async Task ExtractSevenZipAsync(
        string archivePath,
        string stagingDir,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        string? sevenZip = FindSevenZipExecutable();
        if (sevenZip is null)
        {
            throw new InvalidOperationException(
                "7z archive support needs 7za.exe. Extract the .7z manually and click 'Import Folder'.");
        }

        progress.Report(new ToolchainProgress(45, "Extracting .7z archive...", IsIndeterminate: true));
        Directory.CreateDirectory(stagingDir);

        var psi = new ProcessStartInfo
        {
            FileName = sevenZip,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("x");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add($"-o{stagingDir}");
        psi.ArgumentList.Add(archivePath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch 7za.exe.");
        using CancellationTokenRegistration reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"7za.exe exited with code {proc.ExitCode}.");
        }
    }

    private static void ExtractZipSafe(
        string zipPath,
        string destDir,
        double startPct,
        double endPct,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);
        string destFull = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        int total = Math.Max(1, archive.Entries.Count);

        for (int i = 0; i < archive.Entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            ZipArchiveEntry entry = archive.Entries[i];
            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            string targetPath = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
            if (!targetPath.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Blocked unsafe archive entry path: {entry.FullName}");
            }

            if (entry.FullName.EndsWith("/", StringComparison.Ordinal) || entry.FullName.EndsWith("\\", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(targetPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                entry.ExtractToFile(targetPath, overwrite: true);
            }

            if (i % 20 == 0 || i == archive.Entries.Count - 1)
            {
                double pct = startPct + (endPct - startPct) * (i + 1) / total;
                progress.Report(new ToolchainProgress(pct, $"Extracting ({i + 1}/{archive.Entries.Count})..."));
            }
        }
    }

    private static void ExtractTarGzSafe(
        string tarGzPath,
        string destDir,
        double startPct,
        double endPct,
        IProgress<ToolchainProgress> progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);
        string destFull = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        progress.Report(new ToolchainProgress(startPct, "Extracting .tar.gz archive...", IsIndeterminate: true));

        using FileStream fs = File.OpenRead(tarGzPath);
        using GZipStream gz = new(fs, CompressionMode.Decompress);
        using TarReader reader = new(gz);

        int count = 0;
        while (reader.GetNextEntry() is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                continue;
            }

            string targetPath = Path.GetFullPath(Path.Combine(destDir, entry.Name));
            if (!targetPath.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Blocked unsafe tar entry path: {entry.Name}");
            }

            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(targetPath);
            }
            else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                entry.ExtractToFile(targetPath, overwrite: true);
                count++;
                if (count % 20 == 0)
                {
                    progress.Report(new ToolchainProgress((startPct + endPct) * 0.5, $"Extracted {count} files...", IsIndeterminate: true));
                }
            }
        }
    }

    private static void UnwrapSingleSubdirectory(string stagingDir)
    {
        string[] topFiles = Directory.GetFiles(stagingDir);
        string[] topDirs = Directory.GetDirectories(stagingDir);
        if (topFiles.Length != 0 || topDirs.Length != 1)
        {
            return;
        }

        string innerDir = topDirs[0];
        foreach (string dir in Directory.GetDirectories(innerDir))
        {
            string dst = Path.Combine(stagingDir, Path.GetFileName(dir));
            if (!Directory.Exists(dst))
            {
                Directory.Move(dir, dst);
            }
        }
        foreach (string file in Directory.GetFiles(innerDir))
        {
            string dst = Path.Combine(stagingDir, Path.GetFileName(file));
            if (!File.Exists(dst))
            {
                File.Move(file, dst);
            }
        }
        TryDeleteDir(innerDir);
    }

    private void CommitStagingToInstallDir(ToolchainToolDef tool, string stagingDir, string sourceLabel, string versionTag)
    {
        string installDir = GetToolInstallDir(tool);
        Directory.CreateDirectory(Path.GetDirectoryName(installDir)!);
        if (Directory.Exists(installDir))
        {
            Directory.Delete(installDir, recursive: true);
        }

        try
        {
            Directory.Move(stagingDir, installDir);
        }
        catch
        {
            CopyDirectoryRecursive(stagingDir, installDir);
            TryDeleteDir(stagingDir);
        }

        string? marker = FindFirstMarker(installDir, tool.ExpectedMarkerFiles, maxDepth: 4);
        var manifest = new ToolchainManifest
        {
            ToolId = tool.Id,
            Scope = tool.Scope,
            Source = sourceLabel,
            VersionTag = versionTag,
            InstalledAtUtc = DateTime.UtcNow.ToString("O"),
            ResolvedMarker = marker
        };
        File.WriteAllText(
            Path.Combine(installDir, ManifestFileName),
            JsonSerializer.Serialize(manifest, JsonOptions) + "\n");
        InvalidateToolchainCache();
    }

    private string CreateStagingDir(string toolId)
    {
        string dir = Path.Combine(ToolchainRoot, ".tmp", $"stage_{toolId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string? FindInHubFallbacks(ToolchainToolDef tool, string hubRoot)
    {
        if (string.IsNullOrWhiteSpace(hubRoot) || !Directory.Exists(hubRoot))
        {
            return null;
        }

        foreach (string rel in tool.HubFallbackSubpaths)
        {
            string candidate = Path.Combine(hubRoot, CrossOsPath.NormalizeSeparators(rel));
            if (File.Exists(candidate))
            {
                return candidate;
            }
            if (Directory.Exists(candidate))
            {
                if (tool.ExpectedMarkerFiles.Length == 0)
                {
                    return candidate;
                }
                string? found = FindFirstMarker(candidate, tool.ExpectedMarkerFiles, maxDepth: 3);
                if (found is not null)
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    private static string? FindInSystemPath(ToolchainToolDef tool)
    {
        if (tool.SystemPathCommands.Length == 0)
        {
            return null;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = dir.Trim().Trim('"');
                if (string.IsNullOrEmpty(trimmed) || !Directory.Exists(trimmed)) continue;
                foreach (string cmd in tool.SystemPathCommands)
                {
                    if (OperatingSystem.IsWindows())
                    {
                        string exe = Path.Combine(trimmed, cmd.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? cmd : cmd + ".exe");
                        if (File.Exists(exe)) return exe;
                        string bare = Path.Combine(trimmed, cmd);
                        if (File.Exists(bare)) return bare;
                    }
                    else
                    {
                        string bare = Path.Combine(trimmed, cmd);
                        if (File.Exists(bare)) return bare;
                    }
                }
            }
        }

        if (OperatingSystem.IsWindows() && tool.SystemPathCommands.Contains("clang", StringComparer.OrdinalIgnoreCase))
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string wingetPkgs = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetPkgs))
            {
                foreach (string pkgDir in Directory.GetDirectories(wingetPkgs, "*WinLibs*"))
                {
                    string clang = Path.Combine(pkgDir, "mingw64", "bin", "clang.exe");
                    if (File.Exists(clang)) return clang;
                }
            }
            string llvm = @"C:\Program Files\LLVM\bin\clang.exe";
            if (File.Exists(llvm)) return llvm;
        }

        return null;
    }

    private string? FindPythonExecutable(string hubRoot)
    {
        var candidates = new List<string>();

        string? localPy = null;
        if (!OperatingSystem.IsWindows())
        {
            localPy = FindFirstMarker(Path.Combine(ToolchainRoot, CrossOsPath.OsTag, "shared"), ["python3", "python"], maxDepth: 3);
        }
        localPy ??= FindFirstMarker(Path.Combine(ToolchainRoot, "shared"), OperatingSystem.IsWindows() ? ["python.exe"] : ["python3", "python"], maxDepth: 3);
        if (localPy is not null) candidates.Add(localPy);

        string? pathPy = FindInSystemPath(new ToolchainToolDef
        {
            Id = "py-probe",
            Scope = "shared",
            Name = "Python",
            Description = "",
            CategoryTag = "",
            InstallKind = ToolchainInstallKind.Bundled,
            SystemPathCommands = OperatingSystem.IsWindows() ? ["python", "python3"] : ["python3", "python"]
        });
        if (pathPy is not null) candidates.Add(pathPy);

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pyPrograms = Path.Combine(localAppData, "Programs", "Python");
        if (Directory.Exists(pyPrograms))
        {
            foreach (string pyDir in Directory.GetDirectories(pyPrograms, "Python3*").OrderByDescending(x => x))
            {
                candidates.Add(Path.Combine(pyDir, "python.exe"));
            }
        }

        string hubPy = Path.Combine(hubRoot, "PC Games", "utilities", "python_env", "Scripts", "python.exe");
        candidates.Add(hubPy);

        foreach (string cand in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsWorkingPython(cand))
            {
                return cand;
            }
        }
        return null;
    }

    private static bool IsWorkingPython(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return false;
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--version");
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            if (!proc.WaitForExit(2500))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private string? FindSevenZipExecutable()
    {
        string? local = FindFirstMarker(ToolchainRoot, OperatingSystem.IsWindows() ? ["7zr.exe", "7za.exe", "7z.exe"] : ["7z", "7za", "7zz", "7zr.exe", "7za.exe", "7z.exe"], maxDepth: 4);
        if (local is not null) return local;

        string hub7za = Path.Combine(GolemRoot, "..", "PC Games", "utilities", "bin", "cryengine_tools", "7za.exe");
        if (File.Exists(hub7za)) return Path.GetFullPath(hub7za);

        return FindInSystemPath(new ToolchainToolDef
        {
            Id = "7z-probe",
            Scope = "shared",
            Name = "7z",
            Description = "",
            CategoryTag = "",
            InstallKind = ToolchainInstallKind.Bundled,
            SystemPathCommands = ["7zz", "7za", "7z"]
        });
    }

    private static string? FindFirstMarker(string rootDir, string[] markerNames, int maxDepth)
    {
        if (!Directory.Exists(rootDir) || markerNames.Length == 0)
        {
            return null;
        }

        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDir, 0));
        while (queue.Count > 0)
        {
            (string dir, int depth) = queue.Dequeue();
            foreach (string m in markerNames)
            {
                if (m.Contains('*') || m.Contains('?'))
                {
                    try
                    {
                        string? wild = Directory.EnumerateFiles(dir, m, SearchOption.TopDirectoryOnly).FirstOrDefault();
                        if (wild is not null)
                        {
                            return wild;
                        }
                    }
                    catch { }
                    continue;
                }
                string fileCand = Path.Combine(dir, m);
                if (File.Exists(fileCand) || Directory.Exists(fileCand))
                {
                    return fileCand;
                }
                if (!OperatingSystem.IsWindows()
                    && (m.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        || m.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
                {
                    string unixName = Path.GetFileNameWithoutExtension(m);
                    string unixCand = Path.Combine(dir, unixName);
                    if (File.Exists(unixCand) || Directory.Exists(unixCand))
                    {
                        return unixCand;
                    }
                }
            }
            if (depth >= maxDepth) continue;
            try
            {
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (name.StartsWith(".", StringComparison.Ordinal) || name == "__pycache__") continue;
                    queue.Enqueue((sub, depth + 1));
                }
            }
            catch { }
        }
        return null;
    }

    private static ToolchainManifest? TryReadManifest(string installDir)
    {
        string path = Path.Combine(installDir, ManifestFileName);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<ToolchainManifest>(File.ReadAllText(path)); }
        catch { return null; }
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
        {
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (string sub in Directory.GetDirectories(srcDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
        }
    }

    private bool IsSharedUserDirectory(string dir, string hubRoot)
    {
        string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
        if (Path.GetDirectoryName(full) is null)
        {
            return true;
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] shared =
        [
            userProfile,
            Path.Combine(userProfile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.GetTempPath(),
            GolemRoot,
            ToolchainRoot,
            hubRoot
        ];

        foreach (string s in shared)
        {
            if (string.IsNullOrWhiteSpace(s)) continue;
            string norm = Path.GetFullPath(s).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(full, norm, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return IsSameOrSubPath(ToolchainRoot, full);
    }

    private static bool HasSiblingToolStructure(string grandParent, string[] markerFiles)
    {
        try
        {
            if (Directory.GetDirectories(grandParent).Length > 1)
            {
                return true;
            }
            if (File.Exists(Path.Combine(grandParent, "CMakeLists.txt"))
                || File.Exists(Path.Combine(grandParent, "README.md")))
            {
                return true;
            }
            foreach (string marker in markerFiles)
            {
                if (File.Exists(Path.Combine(grandParent, marker))
                    || Directory.Exists(Path.Combine(grandParent, marker)))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool IsSameOrSubPath(string candidate, string baseDir)
    {
        string a = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string b = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }
        return name;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..Math.Max(1, max - 1)] + "…";

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Golem-Toolchain-Manager/1.0");
        return client;
    }

    private static HttpClient CreateDownloadHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = 16,
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(25),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Golem-Toolchain-Manager/1.0");
        return client;
    }

    private static IReadOnlyList<ToolchainToolDef> BuildCatalog() =>
    [
        // === SHARED ===
        new()
        {
            Id = "llvm-mingw",
            Scope = "shared",
            Name = "LLVM-MinGW (Clang C99/C++)",
            Description = "Portable Clang / LLD / MinGW-w64 toolchain for strict C99 verification and native PC ports.",
            CategoryTag = "COMPILER",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/mstorsjo/llvm-mingw/releases",
            GitHubRepo = "mstorsjo/llvm-mingw",
            AssetRegex = OperatingSystem.IsLinux() ? @"llvm-mingw-.*-ucrt-ubuntu-.*-x86_64\.tar\.xz$" : @"llvm-mingw-.*-ucrt-x86_64\.zip$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["clang", "clang++"] : ["clang.exe", "clang++.exe"],
            SystemPathCommands = ["clang"],
            EstimatedInstalledBytes = 680L * 1024 * 1024
        },
        new()
        {
            Id = "cmake",
            Scope = "shared",
            Name = "CMake (Build Generator)",
            Description = "Portable CMake build system generator for compiling native PC ports and static recompilers.",
            CategoryTag = "BUILD",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/Kitware/CMake/releases",
            GitHubRepo = "Kitware/CMake",
            AssetRegex = OperatingSystem.IsLinux() ? @"cmake-.*-linux-x86_64\.tar\.gz$" : @"cmake-.*-windows-x86_64\.zip$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["cmake"] : ["cmake.exe"],
            SystemPathCommands = ["cmake"],
            EstimatedInstalledBytes = 120L * 1024 * 1024
        },
        new()
        {
            Id = "ninja",
            Scope = "shared",
            Name = "Ninja (Parallel Build Tool)",
            Description = "Fast single-binary parallel build runner paired with CMake and LLVM-MinGW.",
            CategoryTag = "BUILD",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/ninja-build/ninja/releases",
            GitHubRepo = "ninja-build/ninja",
            AssetRegex = OperatingSystem.IsLinux() ? @"ninja-linux\.zip$" : @"ninja-win\.zip$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["ninja"] : ["ninja.exe"],
            SystemPathCommands = ["ninja"],
            EstimatedInstalledBytes = 1L * 1024 * 1024
        },
        new()
        {
            Id = "uv",
            Scope = "shared",
            Name = "uv (Portable Python & Pip)",
            Description = "Fast standalone Python & package manager — provisions portable Python 3.12 inside Golem with zero system Python setup.",
            CategoryTag = "PYTHON",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/astral-sh/uv/releases",
            GitHubRepo = "astral-sh/uv",
            AssetRegex = OperatingSystem.IsLinux() ? @"uv-x86_64-unknown-linux-gnu\.tar\.gz$" : @"uv-x86_64-pc-windows-msvc\.zip$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["uv"] : ["uv.exe"],
            SystemPathCommands = ["uv"],
            EstimatedInstalledBytes = 40L * 1024 * 1024
        },
        new()
        {
            Id = "python-re",
            Scope = "shared",
            Name = "Python RE Packages",
            Description = "Installs capstone, keystone-engine, pefile, pyelftools, pycparser, psutil, toml, colorama, pyyaml.",
            CategoryTag = "PYTHON",
            InstallKind = ToolchainInstallKind.PipPackageGroup,
            IsOsSpecific = true,
            WebsiteUrl = "https://www.python.org/downloads/",
            PipPackages = ["capstone", "keystone-engine", "pefile", "pyelftools", "pycparser", "psutil", "toml", "colorama", "pyyaml"],
            ExpectedMarkerFiles = ["capstone", "pefile.py"],
            EstimatedInstalledBytes = 45L * 1024 * 1024
        },
        new()
        {
            Id = "golem-semantic-scripts",
            Scope = "shared",
            Name = "Kiln Semantic Suite",
            Description = "Bundled semantic_verify.py, semantic_bridge_gen.py, fnpack.py, and namepack.py scripts.",
            CategoryTag = "BUNDLED",
            InstallKind = ToolchainInstallKind.Bundled,
            ExpectedMarkerFiles = ["semantic_verify.py"],
            HubFallbackSubpaths = [@"utilities\decomp_tools\scripts"]
        },
        new()
        {
            Id = "sdl2",
            Scope = "shared",
            Name = "SDL2 Dev Libraries",
            Description = "Optional cross-platform windowing, input, and audio development headers/libs for native PC ports across N64, PS1, PS2, and PC.",
            CategoryTag = "PORT SDK",
            InstallKind = ToolchainInstallKind.DirectUrl,
            IsOptional = true,
            WebsiteUrl = "https://github.com/libsdl-org/SDL/releases/tag/release-2.32.10",
            DirectDownloadUrl = "https://github.com/libsdl-org/SDL/releases/download/release-2.32.10/SDL2-devel-2.32.10-mingw.zip",
            DirectFileName = "SDL2-devel-2.32.10-mingw.zip",
            ExpectedMarkerFiles = ["SDL.h"],
            EstimatedInstalledBytes = 45L * 1024 * 1024
        },
        new()
        {
            Id = "git",
            Scope = "shared",
            Name = "MinGit (Portable Git)",
            Description = "Optional portable Git CLI if system Git is unavailable when recursively cloning submodules or exporting repos.",
            CategoryTag = "VCS",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://gitforwindows.org/",
            GitHubRepo = "git-for-windows/git",
            AssetRegex = @"^MinGit-.*-64-bit\.zip$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["git"] : ["git.exe"],
            SystemPathCommands = ["git"],
            EstimatedInstalledBytes = 90L * 1024 * 1024
        },
        new()
        {
            Id = "m2c",
            Scope = "shared",
            Name = "m2c (MIPS/EE Assembly → C)",
            Description = "Optional on PC; translates splat/MIPS R3000A, VR4300, and EE R5900 assembly functions into C drafts on N64/PS1/PS2.",
            CategoryTag = "LIFTER",
            InstallKind = ToolchainInstallKind.DirectUrl,
            IsOptional = true,
            WebsiteUrl = "https://github.com/matt-kempster/m2c",
            DirectDownloadUrl = "https://github.com/matt-kempster/m2c/archive/refs/heads/master.zip",
            DirectFileName = "m2c-master.zip",
            ExpectedMarkerFiles = ["m2c.py"],
            EstimatedInstalledBytes = 8L * 1024 * 1024
        },
        new()
        {
            Id = "engine-quarantine-suite",
            Scope = "shared",
            Name = "7th-Gen C++ & Engine Quarantine Suite",
            Description = "Bundled engine_quarantine.py, cpp_class_rebuilder.py, and ppc_fnpack.py — separates studio gameplay from UE3/PhysX/Scaleform/Wwise/Bink, rebuilds C++ class maps, and generates PowerPC lifting packs + DT_HOOK stubs.",
            CategoryTag = "BUNDLED",
            InstallKind = ToolchainInstallKind.Bundled,
            ExpectedMarkerFiles = ["engine_quarantine.py", "cpp_class_rebuilder.py", "ppc_fnpack.py"]
        },

        // === PC ===
        new()
        {
            Id = "ghidra",
            Scope = "pc",
            Name = "Ghidra",
            Description = "NSA reverse-engineering suite for headless PE/DLL disassembly, type recovery, and Win32 lifting.",
            CategoryTag = "RE SUITE",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            WebsiteUrl = "https://github.com/NationalSecurityAgency/ghidra/releases",
            GitHubRepo = "NationalSecurityAgency/ghidra",
            AssetRegex = @"ghidra_.*_PUBLIC_.*\.zip$",
            ExpectedMarkerFiles = ["analyzeHeadless.bat", "ghidraRun.bat"],
            EstimatedInstalledBytes = 1100L * 1024 * 1024
        },
        new()
        {
            Id = "jdk",
            Scope = "pc",
            Name = "OpenJDK 25 LTS",
            Description = "Portable 64-bit Java 25 runtime required by Ghidra 12.2+ headless and GUI sessions (Amazon Corretto CDN with Adoptium Temurin fallback).",
            CategoryTag = "RUNTIME",
            InstallKind = ToolchainInstallKind.DirectUrl,
            IsOsSpecific = true,
            WebsiteUrl = "https://aws.amazon.com/corretto/",
            DirectDownloadUrl = OperatingSystem.IsLinux()
                ? "https://corretto.aws/downloads/latest/amazon-corretto-25-x64-linux-jdk.tar.gz"
                : "https://corretto.aws/downloads/latest/amazon-corretto-25-x64-windows-jdk.zip",
            DirectFileName = OperatingSystem.IsLinux()
                ? "amazon-corretto-25-x64-linux-jdk.tar.gz"
                : "amazon-corretto-25-x64-windows-jdk.zip",
            MirrorUrls = OperatingSystem.IsLinux()
                ? ["https://api.adoptium.net/v3/binary/latest/25/ga/linux/x64/jdk/hotspot/normal/eclipse?project=jdk"]
                : ["https://api.adoptium.net/v3/binary/latest/25/ga/windows/x64/jdk/hotspot/normal/eclipse?project=jdk"],
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["java"] : ["java.exe"],
            SystemPathCommands = ["java"],
            EstimatedInstalledBytes = 420L * 1024 * 1024
        },
        new()
        {
            Id = "pc-pipeline-scripts",
            Scope = "pc",
            Name = "PC Decomp Pipeline",
            Description = "Bundled ghidra_headless_analyze.py, macro_decompiler.py, and mod_readiness_builder.py.",
            CategoryTag = "BUNDLED",
            InstallKind = ToolchainInstallKind.Bundled,
            ExpectedMarkerFiles = ["macro_decompiler.py"],
            HubFallbackSubpaths = [@"PC Games\pipeline\scripts"]
        },
        new()
        {
            Id = "minhook",
            Scope = "pc",
            Name = "MinHook (x86/x64 Hooking)",
            Description = "Optional minimalist API hooking library for non-destructive proxy DLLs and runtime patches.",
            CategoryTag = "HOOKING",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            WebsiteUrl = "https://github.com/TsudaKageyu/minhook/releases",
            GitHubRepo = "TsudaKageyu/minhook",
            AssetRegex = @"MinHook_.*_lib\.zip$",
            ExpectedMarkerFiles = ["MinHook.h"],
            EstimatedInstalledBytes = 2L * 1024 * 1024
        },
        new()
        {
            Id = "dxvk",
            Scope = "pc",
            Name = "DXVK (D3D9 → Vulkan)",
            Description = "Optional drop-in Direct3D 9-to-Vulkan translation DLLs for per-game compatibility and GPU capture.",
            CategoryTag = "GRAPHICS",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            WebsiteUrl = "https://github.com/doitsujin/dxvk/releases",
            GitHubRepo = "doitsujin/dxvk",
            AssetRegex = @"dxvk-.*\.tar\.gz$",
            ExpectedMarkerFiles = ["d3d9.dll"],
            EstimatedInstalledBytes = 35L * 1024 * 1024
        },
        new()
        {
            Id = "quickbms",
            Scope = "pc",
            Name = "QuickBMS (Archive Unpacker)",
            Description = "Optional scriptable GPLv2 game archive extractor supporting 470+ .pak/.dat/.wad/.wrs containers.",
            CategoryTag = "ARCHIVE",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            WebsiteUrl = "https://github.com/LittleBigBug/QuickBMS/releases",
            GitHubRepo = "LittleBigBug/QuickBMS",
            AssetRegex = @"quickbms_win\.zip$",
            ExpectedMarkerFiles = ["quickbms.exe"],
            EstimatedInstalledBytes = 15L * 1024 * 1024
        },

        // === N64 ===
        new()
        {
            Id = "n64-python",
            Scope = "n64",
            Name = "N64 Splitters (splat64 + rabbitizer)",
            Description = "Installs splat64[mips], spimdisasm, rabbitizer, n64img, pygfxd, and crunch64 via pip.",
            CategoryTag = "PYTHON",
            InstallKind = ToolchainInstallKind.PipPackageGroup,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/ethteck/splat",
            PipPackages = ["splat64[mips]", "spimdisasm", "rabbitizer", "n64img", "pygfxd", "crunch64"],
            ExpectedMarkerFiles = ["splat", "rabbitizer"],
            EstimatedInstalledBytes = 60L * 1024 * 1024
        },
        new()
        {
            Id = "n64recomp",
            Scope = "n64",
            Name = "N64Recomp + RSPRecomp",
            Description = "Static N64 VR4300 & RSP microcode recompilers (builds N64Recomp.exe & RSPRecomp.exe) for semantic oracles and playable PC ports.",
            CategoryTag = "RECOMPILER",
            InstallKind = ToolchainInstallKind.DirectUrl,
            WebsiteUrl = "https://github.com/N64Recomp/N64Recomp",
            DirectDownloadUrl = "https://github.com/N64Recomp/N64Recomp/archive/refs/heads/main.zip",
            DirectFileName = "N64Recomp-main.zip",
            ExpectedMarkerFiles = ["N64Recomp.exe", "RSPRecomp.exe", "CMakeLists.txt"],
            EstimatedInstalledBytes = 45L * 1024 * 1024
        },
        new()
        {
            Id = "n64-intake",
            Scope = "n64",
            Name = "N64 Intake & Bootstrap",
            Description = "Bundled n64_rom_inspector.py and n64_semantic_bootstrap.py S0 tools.",
            CategoryTag = "BUNDLED",
            InstallKind = ToolchainInstallKind.Bundled,
            ExpectedMarkerFiles = ["n64_rom_inspector.py"],
            HubFallbackSubpaths = [@"Nintedo 64\utilities\N64_Intake"]
        },
        new()
        {
            Id = "n64modernruntime",
            Scope = "n64",
            Name = "N64ModernRuntime (ultramodern + librecomp)",
            Description = "Optional modern N64 libultra OS, PI/VI/AI/SI/SP/DP runtime and overlay manager for building N64 PC ports.",
            CategoryTag = "PORT RUNTIME",
            InstallKind = ToolchainInstallKind.DirectUrl,
            IsOptional = true,
            WebsiteUrl = "https://github.com/N64Recomp/N64ModernRuntime",
            DirectDownloadUrl = "https://github.com/N64Recomp/N64ModernRuntime/archive/refs/heads/main.zip",
            DirectFileName = "N64ModernRuntime-main.zip",
            ExpectedMarkerFiles = ["libultramodern.a", "liblibrecomp.a", "ultramodern.hpp", "recomp.h"],
            EstimatedInstalledBytes = 65L * 1024 * 1024
        },
        new()
        {
            Id = "rt64",
            Scope = "n64",
            Name = "RT64 (Modern RDP/RSP Renderer)",
            Description = "Optional Vulkan/D3D12 N64 RDP/RSP renderer (with plume, re-spirv, zstd, and SPIR-V shaders) for native N64 PC ports.",
            CategoryTag = "PORT RENDERER",
            InstallKind = ToolchainInstallKind.DirectUrl,
            IsOptional = true,
            WebsiteUrl = "https://github.com/rt64/rt64",
            DirectDownloadUrl = "https://github.com/rt64/rt64/archive/refs/heads/main.zip",
            DirectFileName = "rt64-main.zip",
            ExpectedMarkerFiles = ["rt64.a", "rt64.h", "CMakeLists.txt"],
            EstimatedInstalledBytes = 380L * 1024 * 1024
        },

        // === PS1 ===
        new()
        {
            Id = "psxiso",
            Scope = "ps1",
            Name = "mkpsxiso / dumpsxiso",
            Description = "Extracts and rebuilds Mode 2 Form 1/2 PS1 .bin/.cue disc images with LBA preservation.",
            CategoryTag = "DISC",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            WebsiteUrl = "https://github.com/Lameguy64/mkpsxiso/releases",
            GitHubRepo = "Lameguy64/mkpsxiso",
            AssetRegex = @"mkpsxiso-.*-win64\.zip$",
            ExpectedMarkerFiles = ["dumpsxiso.exe", "mkpsxiso.exe"],
            EstimatedInstalledBytes = 6L * 1024 * 1024
        },
        new()
        {
            Id = "ps1-intake-codex",
            Scope = "ps1",
            Name = "PS1 Intake & Codex",
            Description = "Bundled ps1_exe_inspector.py, ps1_semantic_bootstrap.py, and ps1_codex.py.",
            CategoryTag = "BUNDLED",
            InstallKind = ToolchainInstallKind.Bundled,
            ExpectedMarkerFiles = ["ps1_exe_inspector.py"],
            HubFallbackSubpaths = [@"PlayStation 1\utilities\PS1_Intake"]
        },
        new()
        {
            Id = "psycross",
            Scope = "ps1",
            Name = "PsyCross (Native PS1 HAL)",
            Description = "Optional open-source Psy-Q hardware abstraction layer (GPU, audio, input) for native PS1 PC ports.",
            CategoryTag = "PORT HAL",
            InstallKind = ToolchainInstallKind.DirectUrl,
            IsOptional = true,
            WebsiteUrl = "https://github.com/OpenDriver2/PsyCross",
            DirectDownloadUrl = "https://github.com/OpenDriver2/PsyCross/archive/refs/heads/master.zip",
            DirectFileName = "PsyCross-master.zip",
            ExpectedMarkerFiles = ["CMakeLists.txt"],
            EstimatedInstalledBytes = 25L * 1024 * 1024
        },

        // === PS2 ===
        new()
        {
            Id = "ps2recomp",
            Scope = "ps2",
            Name = "PS2Recomp (Recompiler & Runtime)",
            Description = "Static EE R5900 recompiler, SDK analyzer, IOP interpreter, and C++ port runtime.",
            CategoryTag = "RECOMPILER",
            InstallKind = ToolchainInstallKind.DirectUrl,
            WebsiteUrl = "https://github.com/ran-j/PS2Recomp",
            DirectDownloadUrl = "https://github.com/ran-j/PS2Recomp/archive/refs/heads/main.zip",
            DirectFileName = "PS2Recomp-main.zip",
            ExpectedMarkerFiles = ["ps2_recomp.exe", "ps2_analyzer.exe", "CMakeLists.txt"],
            EstimatedInstalledBytes = 35L * 1024 * 1024
        },
        new()
        {
            Id = "ps2-chd",
            Scope = "ps2",
            Name = "PS2 CHD Tools (chd2iso / libchdr)",
            Description = "Bundled chd2iso.exe and chd_iso_peek.exe for lossless .chd/.iso disc inspection.",
            CategoryTag = "BUNDLED",
            InstallKind = ToolchainInstallKind.Bundled,
            ExpectedMarkerFiles = ["chd2iso.exe"],
            HubFallbackSubpaths = [@"PlayStation 2\utilities\PS2_CHD"]
        },
        new()
        {
            Id = "ps2-intake-macro",
            Scope = "ps2",
            Name = "PS2 Intake, Macro & Peripherals",
            Description = "Bundled ps2_decomp_bootstrap.py, ps2_macro_decompiler.py, and PS2_Peripherals.",
            CategoryTag = "BUNDLED",
            InstallKind = ToolchainInstallKind.Bundled,
            ExpectedMarkerFiles = ["ps2_decomp_bootstrap.py"],
            HubFallbackSubpaths = [@"PlayStation 2\utilities\PS2_Intake"]
        },

        // === PLAYSTATION PORTABLE (MIPS Allegrex UMD / .cso / .iso) ===
        new()
        {
            Id = "psp-intake",
            Scope = "psp",
            Name = "PSP UMD/CSO Intake & Inspector",
            Description = "Bundled psp_umd_inspector.py for non-destructive PSP .cso/.iso inspection, PARAM.SFO parsing, ~PSP/ELF classification, and clean CSO-to-ISO expansion.",
            CategoryTag = "BUNDLED",
            InstallKind = ToolchainInstallKind.Bundled,
            ExpectedMarkerFiles = ["psp_umd_inspector.py"]
        },
        new()
        {
            Id = "maxcso",
            Scope = "psp",
            Name = "MaxCSO (.cso / .zso Compressor & Extractor)",
            Description = "unknownbrackets/maxcso utility for fast lossless conversion between compressed .cso/.zso images and raw .iso UMDs.",
            CategoryTag = "ARCHIVE / .CSO",
            InstallKind = OperatingSystem.IsLinux() ? ToolchainInstallKind.DirectUrl : ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/unknownbrackets/maxcso",
            GitHubRepo = OperatingSystem.IsLinux() ? "" : "unknownbrackets/maxcso",
            AssetRegex = OperatingSystem.IsLinux() ? "" : @"^maxcso_.*_windows\.7z$",
            DirectDownloadUrl = OperatingSystem.IsLinux() ? "https://github.com/unknownbrackets/maxcso/archive/refs/heads/master.zip" : "",
            DirectFileName = OperatingSystem.IsLinux() ? "maxcso-master.zip" : "",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["Makefile"] : ["maxcso.exe"],
            SystemPathCommands = OperatingSystem.IsLinux() ? ["maxcso"] : ["maxcso.exe"],
            EstimatedInstalledBytes = OperatingSystem.IsLinux() ? 1_000_000 : 1_500_000
        },
        new()
        {
            Id = "portablekit",
            Scope = "psp",
            Name = "PortableKit (PSP Static Recompiler & Runtime)",
            Description = "TeamGDB/PortableKit static recompiler and SDL3/Vulkan runtime framework for turning PSP MIPS Allegrex titles into native PC executables.",
            CategoryTag = "STATIC RECOMPILER",
            InstallKind = ToolchainInstallKind.DirectUrl,
            IsOptional = true,
            WebsiteUrl = "https://github.com/TeamGDB/PortableKit",
            DirectDownloadUrl = "https://github.com/TeamGDB/PortableKit/archive/refs/heads/main.zip",
            DirectFileName = "PortableKit-main.zip",
            ExpectedMarkerFiles = ["CMakeLists.txt", "README.md"],
            EstimatedInstalledBytes = 12_000_000
        },
        new()
        {
            Id = "the-3rd-birthday-recomp",
            Scope = "psp",
            Name = "The 3rd Birthday Recomp (PSP Native Port)",
            Description = "BasedYuki/the-3rd-birthday-recomp static recompilation runtime and build kit targeting ULUS10567 with Vulkan rendering, mouse/right-stick aim, and 60+ FPS.",
            CategoryTag = "STATIC RECOMPILER",
            InstallKind = OperatingSystem.IsLinux() ? ToolchainInstallKind.DirectUrl : ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/BasedYuki/the-3rd-birthday-recomp",
            GitHubRepo = OperatingSystem.IsLinux() ? "" : "BasedYuki/the-3rd-birthday-recomp",
            AssetRegex = OperatingSystem.IsLinux() ? "" : @"^The3rdBirthday-.*\.zip$",
            DirectDownloadUrl = OperatingSystem.IsLinux() ? "https://github.com/BasedYuki/the-3rd-birthday-recomp/archive/refs/heads/main.zip" : "",
            DirectFileName = OperatingSystem.IsLinux() ? "the-3rd-birthday-recomp-main.zip" : "",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["CMakeLists.txt", "README.md"] : ["*.exe", "README.md"],
            EstimatedInstalledBytes = OperatingSystem.IsLinux() ? 20_000_000 : 80_000_000
        },
        new()
        {
            Id = "nakagawa-recomp",
            Scope = "psp",
            Name = "Nakagawa Recomp (PSP Static Recompiler)",
            Description = "Jstar269/Nakagawa-Recomp general PSP static recompilation platform for widescreen, high-resolution, and 60 FPS native builds.",
            CategoryTag = "STATIC RECOMPILER",
            InstallKind = OperatingSystem.IsLinux() ? ToolchainInstallKind.DirectUrl : ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/Jstar269/Nakagawa-Recomp",
            GitHubRepo = OperatingSystem.IsLinux() ? "" : "Jstar269/Nakagawa-Recomp",
            AssetRegex = OperatingSystem.IsLinux() ? "" : @"^nakagawa-recomp-.*-windows-x64\.zip$",
            DirectDownloadUrl = OperatingSystem.IsLinux() ? "https://github.com/Jstar269/Nakagawa-Recomp/archive/refs/heads/main.zip" : "",
            DirectFileName = OperatingSystem.IsLinux() ? "Nakagawa-Recomp-main.zip" : "",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["CMakeLists.txt", "README.md"] : ["*.exe", "README.md"],
            EstimatedInstalledBytes = 40_000_000
        },
        new()
        {
            Id = "ppsspp",
            Scope = "psp",
            Name = "PPSSPP (PSP Reference Emulator & Debugger)",
            Description = "Official PPSSPP emulator — decrypts/verifies PSP UMD behavior, manages saves, and acts as a live reference oracle and debugger.",
            CategoryTag = "REFERENCE EMULATOR",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://www.ppsspp.org",
            GitHubRepo = "hrydgard/ppsspp",
            AssetRegex = OperatingSystem.IsLinux() ? @"^PPSSPP-.*-anylinux-x86_64\.AppImage$" : @"^PPSSPP-.*-Windows-x64\.zip$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["*.AppImage", "PPSSPPSDL"] : ["PPSSPPWindows64.exe", "PPSSPPWindows.exe"],
            SystemPathCommands = OperatingSystem.IsLinux() ? ["PPSSPPSDL", "ppsspp", "ppsspp-sdl"] : ["PPSSPPWindows64.exe"],
            EstimatedInstalledBytes = 95_000_000
        },

        // === PLAYSTATION VITA (ARMv7 Cortex-A9 ZIP / VPK / SELF) ===
        new()
        {
            Id = "psvita-intake",
            Scope = "psvita",
            Name = "PS Vita Package & SELF Inspector",
            Description = "Bundled psvita_pkg_inspector.py for non-destructive PS Vita .zip/.vpk/folder inspection, PARAM.SFO/DLC listing, NoNpDrm detection, and SELF/ELF classification.",
            CategoryTag = "BUNDLED",
            InstallKind = ToolchainInstallKind.Bundled,
            ExpectedMarkerFiles = ["psvita_pkg_inspector.py"]
        },
        new()
        {
            Id = "project-nativ",
            Scope = "psvita",
            Name = "Project Nativ (PS Vita Native Recomp Runner)",
            Description = "TheLostPantheon/nativ native PS Vita recompilation runner turning user-supplied Vita titles and firmware into desktop executables.",
            CategoryTag = "STATIC RECOMPILER",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/TheLostPantheon/nativ",
            GitHubRepo = "TheLostPantheon/nativ",
            AssetRegex = OperatingSystem.IsLinux() ? @"^ProjectNativ-.*-linux\.AppImage$" : @"^ProjectNativ-.*-windows\.zip$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["*.AppImage"] : ["*.exe"],
            EstimatedInstalledBytes = 110_000_000
        },
        new()
        {
            Id = "vita-recomp-kit",
            Scope = "psvita",
            Name = "vita-recomp-kit (PS Vita ARMv7 Static Recompiler)",
            Description = "vita-recomps/vita-recomp-kit shared toolchain for ahead-of-time ARMv7-to-C++ static recompilation of PS Vita titles.",
            CategoryTag = "STATIC RECOMPILER",
            InstallKind = ToolchainInstallKind.DirectUrl,
            IsOptional = true,
            WebsiteUrl = "https://github.com/vita-recomps/vita-recomp-kit",
            DirectDownloadUrl = "https://github.com/vita-recomps/vita-recomp-kit/archive/refs/heads/main.zip",
            DirectFileName = "vita-recomp-kit-main.zip",
            ExpectedMarkerFiles = ["CMakeLists.txt", "README.md"],
            EstimatedInstalledBytes = 15_000_000
        },
        new()
        {
            Id = "vita3k",
            Scope = "psvita",
            Name = "Vita3K (PS Vita Reference Emulator)",
            Description = "Official Vita3K PlayStation Vita emulator — decrypts/verifies NoNpDrm/VPK packages and acts as a live reference oracle.",
            CategoryTag = "REFERENCE EMULATOR",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://vita3k.org",
            GitHubRepo = "Vita3K/Vita3K",
            AssetRegex = OperatingSystem.IsLinux() ? @"^ubuntu-latest\.zip$" : @"^windows-latest\.zip$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["Vita3K", "*.AppImage"] : ["Vita3K.exe"],
            SystemPathCommands = OperatingSystem.IsLinux() ? ["Vita3K", "vita3k"] : ["Vita3K.exe"],
            EstimatedInstalledBytes = 140_000_000
        },

        // === WII U (PowerPC Espresso RPX / .wua) ===
        new()
        {
            Id = "wiiu-intake",
            Scope = "wiiu",
            Name = "Wii U RPX Intake & Inspector",
            Description = "Bundled wiiu_rpx_inspector.py for non-destructive Wii U RPX/RPL inspection, zlib section decompression, Cafe OS import listing, and symbol recovery.",
            CategoryTag = "BUNDLED",
            InstallKind = ToolchainInstallKind.Bundled,
            ExpectedMarkerFiles = ["wiiu_rpx_inspector.py"]
        },
        new()
        {
            Id = "zarchive",
            Scope = "wiiu",
            Name = "ZArchive (.wua Extractor & Reader)",
            Description = "Exzap's ZArchive tool & library for validating and extracting compressed Wii U (.wua) archives cleanly read-only.",
            CategoryTag = "ARCHIVE / .WUA",
            InstallKind = OperatingSystem.IsLinux() ? ToolchainInstallKind.DirectUrl : ToolchainInstallKind.GitHubRelease,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/Exzap/ZArchive",
            GitHubRepo = OperatingSystem.IsLinux() ? "" : "Exzap/ZArchive",
            AssetRegex = OperatingSystem.IsLinux() ? "" : @"^zarchive\.exe$",
            DirectDownloadUrl = OperatingSystem.IsLinux() ? "https://github.com/Exzap/ZArchive/archive/refs/heads/master.zip" : "",
            DirectFileName = OperatingSystem.IsLinux() ? "ZArchive-master.zip" : "",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["CMakeLists.txt"] : ["zarchive.exe"],
            EstimatedInstalledBytes = OperatingSystem.IsLinux() ? 2_000_000 : 1_500_000
        },
        new()
        {
            Id = "devils-third-recomp",
            Scope = "wiiu",
            Name = "dt-port / dt_recomp (Wii U PPC Recomp)",
            Description = "PowerPC Espresso static recompiler (dt_recomp), DevilsThirdSetup (.wua extractor), and Vulkan/SDL3 runtime from SideKickSpam/devils-third-recomp.",
            CategoryTag = "STATIC RECOMPILER",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/SideKickSpam/devils-third-recomp",
            GitHubRepo = "SideKickSpam/devils-third-recomp",
            AssetRegex = OperatingSystem.IsLinux() ? @"^dt-port-.*-linux-x64\.tar\.gz$" : @"^dt-port-.*-windows-x64\.zip$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["dt_port", "DevilsThirdSetup"] : ["dt_port.exe", "DevilsThirdSetup.exe"],
            EstimatedInstalledBytes = OperatingSystem.IsLinux() ? 180_000_000 : 120_000_000
        },
        new()
        {
            Id = "cemu",
            Scope = "wiiu",
            Name = "Cemu (Wii U Emulator & .wua Converter)",
            Description = "Official Cemu Wii U emulator — converts Wii U title dumps to .wua archives, manages saves/updates, and acts as a live reference oracle.",
            CategoryTag = "REFERENCE EMULATOR",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://cemu.info",
            GitHubRepo = "cemu-project/Cemu",
            AssetRegex = OperatingSystem.IsLinux() ? @"^cemu-.*-ubuntu-.*-x64\.zip$" : @"^cemu-.*-windows-x64\.zip$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["Cemu", "Cemu_release", "cemu"] : ["Cemu.exe"],
            SystemPathCommands = OperatingSystem.IsLinux() ? ["cemu", "Cemu"] : ["Cemu.exe"],
            EstimatedInstalledBytes = 85_000_000
        },
        new()
        {
            Id = "decomp-toolkit",
            Scope = "wiiu",
            Name = "decomp-toolkit (dtk — PowerPC Analyzer)",
            Description = "encounter/decomp-toolkit (dtk) single-binary PowerPC ELF/DOL/REL disassembler, symbol splitter, and section analyzer.",
            CategoryTag = "PPC ANALYZER",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/encounter/decomp-toolkit",
            GitHubRepo = "encounter/decomp-toolkit",
            AssetRegex = OperatingSystem.IsLinux() ? @"^dtk-linux-x86_64$" : @"^dtk-windows-x86_64\.exe$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["dtk-linux-x86_64"] : ["dtk-windows-x86_64.exe"],
            EstimatedInstalledBytes = 12_000_000
        },
        new()
        {
            Id = "xenonrecomp",
            Scope = "wiiu",
            Name = "XenonRecomp (PowerPC Static Recompiler)",
            Description = "hedge-dev/XenonRecomp PowerPC-to-C++ static recompiler (upstream parent of dt_recomp for Xbox 360 & PowerPC Espresso/Xenon workflows).",
            CategoryTag = "STATIC RECOMPILER",
            InstallKind = ToolchainInstallKind.DirectUrl,
            IsOptional = true,
            WebsiteUrl = "https://github.com/hedge-dev/XenonRecomp",
            DirectDownloadUrl = "https://github.com/hedge-dev/XenonRecomp/archive/refs/heads/main.zip",
            DirectFileName = "XenonRecomp-main.zip",
            ExpectedMarkerFiles = ["CMakeLists.txt"],
            EstimatedInstalledBytes = 15_000_000
        },

        // === MODDING / MISC (Optional Modding Utilities) ===
        new()
        {
            Id = "blender-mcp",
            Scope = "misc",
            Name = "MCP for Blender (AI Bridge)",
            Description = "Optional Model Context Protocol bridge (ahujasid/mcp-for-blender) letting AI agents connect to your existing Blender workflow to inspect scenes, edit meshes, and run scripts.",
            CategoryTag = "MCP / 3D",
            InstallKind = ToolchainInstallKind.PipPackageGroup,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/ahujasid/mcp-for-blender",
            PipPackages = ["mcp-for-blender"],
            ExpectedMarkerFiles = ["blender_mcp", "mcp_for_blender", "addon.py"],
            EstimatedInstalledBytes = 15L * 1024 * 1024
        },
        new()
        {
            Id = "x64dbg",
            Scope = "misc",
            Name = "x64dbg / x32dbg (Live Debugger)",
            Description = "Optional Win32/x64 runtime debugger for inspecting live registers, hooks, and game memory.",
            CategoryTag = "DEBUGGER",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            WebsiteUrl = "https://github.com/x64dbg/x64dbg/releases",
            GitHubRepo = "x64dbg/x64dbg",
            AssetRegex = @"^snapshot_.*\.zip$",
            ExpectedMarkerFiles = ["x32dbg.exe", "x64dbg.exe", "x96dbg.exe"],
            EstimatedInstalledBytes = 85L * 1024 * 1024
        },
        new()
        {
            Id = "sevenzip",
            Scope = "misc",
            Name = "7-Zip (Archive CLI)",
            Description = "Optional standalone 7-Zip CLI (7zr.exe) for inspecting and packing large game containers and mod archives.",
            CategoryTag = "ARCHIVE",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            IsOsSpecific = true,
            WebsiteUrl = "https://github.com/ip7z/7zip/releases",
            GitHubRepo = "ip7z/7zip",
            AssetRegex = OperatingSystem.IsLinux() ? @"^7z.*-linux-x64\.tar\.xz$" : @"^7zr\.exe$",
            ExpectedMarkerFiles = OperatingSystem.IsLinux() ? ["7zz", "7z"] : ["7zr.exe", "7z.exe", "7zG.exe"],
            SystemPathCommands = ["7zz", "7za", "7z"],
            EstimatedInstalledBytes = 1L * 1024 * 1024
        },
        new()
        {
            Id = "imhex",
            Scope = "misc",
            Name = "ImHex (Pattern Hex Editor)",
            Description = "Optional hex editor with Pattern Language for decoding proprietary binary asset formats.",
            CategoryTag = "HEX / FORMATS",
            InstallKind = ToolchainInstallKind.GitHubRelease,
            IsOptional = true,
            WebsiteUrl = "https://github.com/WerWolv/ImHex/releases",
            GitHubRepo = "WerWolv/ImHex",
            AssetRegex = @"^imhex-.*-Windows-Portable-x86_64\.zip$",
            ExpectedMarkerFiles = ["imhex.exe", "imhex-gui.exe"],
            EstimatedInstalledBytes = 75L * 1024 * 1024
        }
    ];
}
