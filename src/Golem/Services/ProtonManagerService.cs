using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Golem.Sync;

namespace Golem.Play.Services;

public sealed class ProtonReleaseOption
{
    public string TagName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string AssetName { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public long SizeBytes { get; set; }
    public string? Sha512Url { get; set; }
    public bool IsLatest { get; set; }

    public override string ToString() => DisplayName;
}

public sealed class InstalledProtonRuntime
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string ProtonScriptPath { get; set; } = "";
    public bool IsManaged { get; set; }
    public bool IsSystemSteam { get; set; }

    public override string ToString() => DisplayName;
}

public sealed class ProtonManagerService : IDisposable
{
    private const string GeProtonReleasesApi = "https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases?per_page=15";
    private readonly HttpClient _http;

    public ProtonManagerService()
    {
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("GolemPlay/1.0");
    }

    public async Task<List<ProtonReleaseOption>> FetchAvailableVersionsAsync(CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        using var req = new HttpRequestMessage(HttpMethod.Get, GeProtonReleasesApi);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");

        using HttpResponseMessage resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using Stream s = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using JsonDocument doc = await JsonDocument.ParseAsync(s, cancellationToken: timeoutCts.Token).ConfigureAwait(false);

        var options = new List<ProtonReleaseOption>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return options;
        }

        int index = 0;
        foreach (JsonElement rel in doc.RootElement.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True) continue;
            if (rel.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True) continue;

            string tag = rel.TryGetProperty("tag_name", out var tEl) ? tEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(tag) || IsKnownBrokenProtonTag(tag)) continue;

            string relBody = rel.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String
                ? bodyEl.GetString() ?? ""
                : "";
            if (IsReleaseMarkedDoNotUse(relBody)) continue;

            if (!rel.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array) continue;

            JsonElement? x64Asset = null;
            JsonElement? genericTarAsset = null;
            var shaAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (JsonElement asset in assetsEl.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                string dlUrl = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dlUrl)) continue;

                if (name.EndsWith(".sha512sum", StringComparison.OrdinalIgnoreCase))
                {
                    shaAssets[name] = dlUrl;
                    continue;
                }

                if (name.Contains("aarch64", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("arm64", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (name.EndsWith("-x86_64.tar.gz", StringComparison.OrdinalIgnoreCase))
                {
                    x64Asset = asset;
                }
                else if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
                {
                    genericTarAsset ??= asset;
                }
            }

            JsonElement? chosen = x64Asset ?? genericTarAsset;
            if (chosen is null) continue;

            string tarName = chosen.Value.GetProperty("name").GetString() ?? "";
            string tarUrl = chosen.Value.GetProperty("browser_download_url").GetString() ?? "";
            long tarSize = chosen.Value.TryGetProperty("size", out var szEl) ? szEl.GetInt64() : 0;

            string expectedShaName = tarName.Replace(".tar.gz", ".sha512sum", StringComparison.OrdinalIgnoreCase);
            string? shaUrl = shaAssets.TryGetValue(expectedShaName, out string? exactSha)
                ? exactSha
                : shaAssets.FirstOrDefault(kv => !kv.Key.Contains("aarch64", StringComparison.OrdinalIgnoreCase) && !kv.Key.Contains("arm64", StringComparison.OrdinalIgnoreCase)).Value;

            bool isLatest = index == 0;
            options.Add(new ProtonReleaseOption
            {
                TagName = tag,
                DisplayName = isLatest
                    ? $"proton-latest ({tag} · {SyncPathHelper.FormatBytes(tarSize)})"
                    : $"{tag} ({SyncPathHelper.FormatBytes(tarSize)})",
                AssetName = tarName,
                DownloadUrl = tarUrl,
                SizeBytes = tarSize,
                Sha512Url = shaUrl,
                IsLatest = isLatest
            });
            index++;
        }

        return options;
    }

    public static List<InstalledProtonRuntime> ListInstalledRuntimes(HandheldStorageManager storage)
    {
        var list = new List<InstalledProtonRuntime>();
        var seenScripts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(storage.ProtonRuntimesDir))
        {
            foreach (string dir in Directory.EnumerateDirectories(storage.ProtonRuntimesDir)
                         .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string folder = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(folder) || folder.StartsWith('.')) continue;

                string script = Path.Combine(dir, "proton");
                if (!File.Exists(script) || !seenScripts.Add(script)) continue;

                bool isTrackedLatest = !string.IsNullOrWhiteSpace(storage.Settings.InstalledProtonLatestTag)
                    && string.Equals(folder, storage.Settings.InstalledProtonLatestTag, StringComparison.OrdinalIgnoreCase);

                list.Add(new InstalledProtonRuntime
                {
                    Id = folder,
                    DisplayName = isTrackedLatest ? $"proton-latest ({folder}) [Managed]" : $"{folder} [Managed]",
                    ProtonScriptPath = script,
                    IsManaged = true
                });
            }
        }

        if (OperatingSystem.IsLinux())
        {
            foreach (string steamRoot in EnumerateSteamRoots())
            {
                string commonDir = Path.Combine(steamRoot, "steamapps", "common");
                if (Directory.Exists(commonDir))
                {
                    foreach (string dir in Directory.EnumerateDirectories(commonDir, "Proton*")
                                 .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                    {
                        string script = Path.Combine(dir, "proton");
                        if (!File.Exists(script) || !seenScripts.Add(script)) continue;
                        string name = Path.GetFileName(dir);
                        list.Add(new InstalledProtonRuntime
                        {
                            Id = $"steam:{name}",
                            DisplayName = $"{name} (Steam)",
                            ProtonScriptPath = script,
                            IsSystemSteam = true
                        });
                    }
                }

                string compatDir = Path.Combine(steamRoot, "compatibilitytools.d");
                if (Directory.Exists(compatDir))
                {
                    foreach (string dir in Directory.EnumerateDirectories(compatDir)
                                 .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                    {
                        string script = Path.Combine(dir, "proton");
                        if (!File.Exists(script) || !seenScripts.Add(script)) continue;
                        string name = Path.GetFileName(dir);
                        list.Add(new InstalledProtonRuntime
                        {
                            Id = $"compat:{name}",
                            DisplayName = $"{name} (Steam Compat)",
                            ProtonScriptPath = script,
                            IsSystemSteam = true
                        });
                    }
                }
            }
        }

        return list;
    }

    public async Task<ProtonReleaseOption?> FetchLatestVersionAsync(CancellationToken ct = default)
    {
        List<ProtonReleaseOption> versions = await FetchAvailableVersionsAsync(ct).ConfigureAwait(false);
        return versions.FirstOrDefault();
    }

    public static string? GetInstalledManagedTag(HandheldStorageManager storage)
    {
        if (!Directory.Exists(storage.ProtonRuntimesDir)) return null;
        string tracked = (storage.Settings.InstalledProtonLatestTag ?? "").Trim();
        List<string> validDirs = Directory.EnumerateDirectories(storage.ProtonRuntimesDir)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrWhiteSpace(name)
                           && !name.StartsWith('.')
                           && File.Exists(Path.Combine(storage.ProtonRuntimesDir, name, "proton")))
            .OrderByDescending(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList()!;
        if (validDirs.Count == 0) return null;
        if (!string.IsNullOrEmpty(tracked))
        {
            string? match = validDirs.FirstOrDefault(d => string.Equals(d, tracked, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return validDirs[0];
    }

    public static int PruneOlderManagedRuntimes(HandheldStorageManager storage, string keepFolderName)
    {
        if (!Directory.Exists(storage.ProtonRuntimesDir)) return 0;
        int removed = 0;
        foreach (string dir in Directory.EnumerateDirectories(storage.ProtonRuntimesDir))
        {
            string name = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.')) continue;
            if (string.Equals(name, keepFolderName, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                Directory.Delete(dir, recursive: true);
                removed++;
            }
            catch
            {
            }
        }
        return removed;
    }

    public sealed class ProtonLaunchCandidate
    {
        public string Name { get; set; } = "";
        public string ProtonScriptPath { get; set; } = "";
        public bool IsManaged { get; set; }
        public bool IsKnownBroken { get; set; }
    }

    private static readonly HashSet<string> s_knownBrokenProtonTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "GE-Proton11-18",
        "GE-Proton11-15"
    };

    public static string NormalizeProtonTag(string? tag)
    {
        string trimmed = (tag ?? "").Trim();
        if (trimmed.EndsWith("-x86_64", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^7];
        }
        else if (trimmed.EndsWith("_x86_64", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^7];
        }
        return trimmed;
    }

    public static bool IsKnownBrokenProtonTag(string? tag)
    {
        string normalized = NormalizeProtonTag(tag);
        return !string.IsNullOrWhiteSpace(normalized) && s_knownBrokenProtonTags.Contains(normalized);
    }

    public static bool IsReleaseMarkedDoNotUse(string? releaseBody)
    {
        if (string.IsNullOrWhiteSpace(releaseBody)) return false;
        return releaseBody.Contains("do not use", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Orders usable Proton runtimes for game launch:
    /// 1) Healthy managed GE-Proton under ~/GolemPlay/proton/
    /// 2) Healthy Valve Steam Proton builds (common/Proton*) and Steam compatibilitytools.d
    /// 3) Known-broken managed GE-Proton only as last resort if nothing else exists on disk.
    /// </summary>
    public static List<ProtonLaunchCandidate> ResolveProtonCandidatesForLaunch(HandheldStorageManager storage)
    {
        var healthyManaged = new List<ProtonLaunchCandidate>();
        var brokenManaged = new List<ProtonLaunchCandidate>();
        var steamRuntimes = new List<ProtonLaunchCandidate>();
        var compatRuntimes = new List<ProtonLaunchCandidate>();
        var seenScripts = new HashSet<string>(StringComparer.Ordinal);

        if (Directory.Exists(storage.ProtonRuntimesDir))
        {
            string? tracked = GetInstalledManagedTag(storage);
            var managedNames = Directory.EnumerateDirectories(storage.ProtonRuntimesDir)
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name) && !name.StartsWith('.'))
                .OrderByDescending(name => string.Equals(name, tracked, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList()!;

            foreach (string name in managedNames)
            {
                string script = Path.Combine(storage.ProtonRuntimesDir, name, "proton");
                if (!File.Exists(script) || !seenScripts.Add(script)) continue;
                bool broken = IsKnownBrokenProtonTag(name);
                var cand = new ProtonLaunchCandidate
                {
                    Name = name,
                    ProtonScriptPath = script,
                    IsManaged = true,
                    IsKnownBroken = broken
                };
                if (broken) brokenManaged.Add(cand);
                else healthyManaged.Add(cand);
            }
        }

        if (OperatingSystem.IsLinux())
        {
            foreach (string steamRoot in EnumerateSteamRoots())
            {
                string commonDir = Path.Combine(steamRoot, "steamapps", "common");
                if (Directory.Exists(commonDir))
                {
                    foreach (string dir in Directory.EnumerateDirectories(commonDir, "Proton*")
                                 .OrderByDescending(d =>
                                 {
                                     string n = Path.GetFileName(d);
                                     if (n.Contains("Experimental", StringComparison.OrdinalIgnoreCase)) return "ZZ_Exp";
                                     if (n.Contains("Hotfix", StringComparison.OrdinalIgnoreCase)) return "ZY_Hotfix";
                                     return n;
                                 }, StringComparer.OrdinalIgnoreCase))
                    {
                        string name = Path.GetFileName(dir);
                        if (name.Contains("Runtime", StringComparison.OrdinalIgnoreCase)) continue;
                        string script = Path.Combine(dir, "proton");
                        if (!File.Exists(script) || !seenScripts.Add(script)) continue;
                        steamRuntimes.Add(new ProtonLaunchCandidate
                        {
                            Name = name,
                            ProtonScriptPath = script,
                            IsManaged = false,
                            IsKnownBroken = false
                        });
                    }
                }

                string compatDir = Path.Combine(steamRoot, "compatibilitytools.d");
                if (Directory.Exists(compatDir))
                {
                    foreach (string dir in Directory.EnumerateDirectories(compatDir)
                                 .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                    {
                        string name = Path.GetFileName(dir);
                        if (IsKnownBrokenProtonTag(name)) continue;
                        string script = Path.Combine(dir, "proton");
                        if (!File.Exists(script) || !seenScripts.Add(script)) continue;
                        compatRuntimes.Add(new ProtonLaunchCandidate
                        {
                            Name = name,
                            ProtonScriptPath = script,
                            IsManaged = false,
                            IsKnownBroken = false
                        });
                    }
                }
            }
        }

        var ordered = new List<ProtonLaunchCandidate>(healthyManaged.Count + steamRuntimes.Count + compatRuntimes.Count + brokenManaged.Count);
        ordered.AddRange(healthyManaged);
        ordered.AddRange(steamRuntimes);
        ordered.AddRange(compatRuntimes);
        ordered.AddRange(brokenManaged);
        return ordered;
    }

    /// <summary>
    /// Resolves the best Proton runtime script for launching a Windows PC port on Linux/SteamOS.
    /// Prefers healthy managed GE-Proton, falling back to Valve Steam Proton if the managed build is missing or known-broken.
    /// </summary>
    public static string? ResolveProtonForLaunch(HandheldStorageManager storage)
    {
        return ResolveProtonCandidatesForLaunch(storage).FirstOrDefault()?.ProtonScriptPath;
    }

    public static string? DiscoverSteamLinuxRuntimeSniper()
    {
        if (!OperatingSystem.IsLinux()) return null;
        foreach (string steamRoot in EnumerateSteamRoots())
        {
            string sniperEntry = Path.Combine(steamRoot, "steamapps", "common", "SteamLinuxRuntime_sniper", "_v2-entry-point");
            if (File.Exists(sniperEntry))
            {
                return sniperEntry;
            }
        }
        return null;
    }

    public static string DiscoverSteamClientRoot()
    {
        foreach (string root in EnumerateSteamRoots())
        {
            if (Directory.Exists(root)) return root;
        }
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".local", "share", "Steam");
    }

    private static IEnumerable<string> EnumerateSteamRoots()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string>
        {
            Path.Combine(home, ".steam", "steam"),
            Path.Combine(home, ".local", "share", "Steam"),
            Path.Combine(home, ".steam", "root")
        };

        try
        {
            if (Directory.Exists("/run/media"))
            {
                foreach (string userDir in Directory.EnumerateDirectories("/run/media"))
                {
                    foreach (string mountDir in Directory.EnumerateDirectories(userDir))
                    {
                        string steamLib = Path.Combine(mountDir, "SteamLibrary");
                        if (Directory.Exists(steamLib)) roots.Add(steamLib);
                        if (Directory.Exists(Path.Combine(mountDir, "steamapps"))) roots.Add(mountDir);
                    }
                }
            }
        }
        catch
        {
        }

        return roots.Distinct(StringComparer.Ordinal);
    }

    public async Task<InstalledProtonRuntime> DownloadAndInstallAsync(
        ProtonReleaseOption option,
        HandheldStorageManager storage,
        bool setAsActive,
        IProgress<TransferProgress>? progress = null,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(storage.ProtonRuntimesDir);
        string stageDir = Path.Combine(storage.UpdatesDir, $"proton_dl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        string safeName = SyncPathHelper.SanitizeSegment(
            string.IsNullOrWhiteSpace(option.AssetName) ? $"{option.TagName}-x86_64.tar.gz" : option.AssetName);
        string archivePath = Path.Combine(stageDir, safeName);

        try
        {
            string? expectedSha512 = null;
            if (!string.IsNullOrWhiteSpace(option.Sha512Url))
            {
                onStatus?.Invoke($"Fetching checksum for {option.TagName}...");
                try
                {
                    string sumText = await _http.GetStringAsync(option.Sha512Url, ct).ConfigureAwait(false);
                    string[] parts = sumText.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0 && parts[0].Length == 128)
                    {
                        expectedSha512 = parts[0].Trim();
                    }
                }
                catch
                {
                }
            }

            onStatus?.Invoke($"Downloading {option.TagName}...");
            using (HttpResponseMessage resp = await _http.GetAsync(option.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? option.SizeBytes;
                await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, useAsync: true);
                byte[] buffer = new byte[128 * 1024];
                long done = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    progress?.Report(new TransferProgress
                    {
                        Operation = "Downloading Proton",
                        FileName = safeName,
                        BytesTransferred = done,
                        TotalBytes = total
                    });
                }
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(expectedSha512))
            {
                onStatus?.Invoke($"Verifying SHA-512 checksum for {option.TagName}...");
                await using var verifyFs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 256, useAsync: true);
                using var sha512 = SHA512.Create();
                byte[] hash = await sha512.ComputeHashAsync(verifyFs, ct).ConfigureAwait(false);
                string actual = Convert.ToHexString(hash).ToLowerInvariant();
                if (!string.Equals(actual, expectedSha512, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Proton SHA-512 mismatch for {safeName}.");
                }
            }

            onStatus?.Invoke($"Extracting {option.TagName} (this can take a moment)...");
            string extractRoot = Path.Combine(stageDir, "extract");
            Directory.CreateDirectory(extractRoot);

            var tarPsi = new ProcessStartInfo
            {
                FileName = "tar",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            tarPsi.ArgumentList.Add("-xzf");
            tarPsi.ArgumentList.Add(archivePath);
            tarPsi.ArgumentList.Add("-C");
            tarPsi.ArgumentList.Add(extractRoot);

            using var tarProc = Process.Start(tarPsi) ?? throw new InvalidOperationException("Failed to start tar for Proton extraction.");
            string tarErr = await tarProc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await tarProc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (tarProc.ExitCode != 0)
            {
                throw new InvalidOperationException($"Failed to extract {safeName} (tar exit {tarProc.ExitCode}): {tarErr}");
            }

            string? extractedDir = Directory.EnumerateDirectories(extractRoot)
                .FirstOrDefault(d => File.Exists(Path.Combine(d, "proton")));

            if (string.IsNullOrWhiteSpace(extractedDir))
            {
                throw new InvalidDataException($"Extracted {safeName}, but could not find a 'proton' entry script inside {extractRoot}.");
            }

            string folderName = Path.GetFileName(extractedDir);
            string destDir = Path.Combine(storage.ProtonRuntimesDir, folderName);
            if (Directory.Exists(destDir))
            {
                Directory.Delete(destDir, recursive: true);
            }
            Directory.Move(extractedDir, destDir);

            string protonScript = Path.Combine(destDir, "proton");
            if (OperatingSystem.IsLinux())
            {
                try
                {
                    File.SetUnixFileMode(protonScript,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
                catch
                {
                }
            }

            // Enforce single Proton runtime: delete old version(s) after new version is safely in place, then lock in the new tag.
            onStatus?.Invoke($"Removing previous Proton versions and locking in {folderName}...");
            PruneOlderManagedRuntimes(storage, folderName);

            storage.Settings.InstalledProtonLatestTag = folderName;
            storage.Settings.SelectedProtonVersion = "proton-latest";
            storage.Settings.CustomProtonPath = "";
            storage.SaveSettings(storage.Settings);

            return new InstalledProtonRuntime
            {
                Id = folderName,
                DisplayName = $"{folderName} (Latest)",
                ProtonScriptPath = protonScript,
                IsManaged = true
            };
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    public void Dispose() => _http.Dispose();
}
