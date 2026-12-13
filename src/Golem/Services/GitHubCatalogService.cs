using System.Net;
using System.Text.Json;
using Golem.Sync;

namespace Golem.Play.Services;

/// <summary>
/// Loads Golem's default public game catalog directly from the <c>Golem-and-Kiln</c> GitHub
/// organization repositories (excluding <c>farcry-sheesh-mod</c>, <c>.github</c>, <c>golem</c>, and <c>kiln</c>),
/// with automatic fallback to <c>sheeshfr-mods</c> during org rename transition.
/// </summary>
public sealed class GitHubCatalogService : IDisposable
{
    public const string DefaultOrg = "Golem-and-Kiln";
    public const string LegacyOrg = "sheeshfr-mods";

    private static readonly HashSet<string> ExcludedRepos = new(StringComparer.OrdinalIgnoreCase)
    {
        "farcry-sheesh-mod",
        ".github",
        "golem",
        "kiln"
    };

    private static readonly Dictionary<string, (string GameId, string Title, string Platform)> KnownGolemRepos =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["evergrace-golem"] = ("ps2-evergrace", "Evergrace", "ps2"),
            ["twine64-golem"] = ("n64-007-the-world-is-not-enough", "007: The World Is Not Enough", "n64"),
            ["jfg64-golem"] = ("n64-jet-force-gemini-u", "Jet Force Gemini", "n64"),
            ["armorines64-golem"] = ("n64-armorines-project-s-w-a-r-m-u", "Armorines: Project S.W.A.R.M.", "n64"),
            ["bodyharvest64-golem"] = ("n64-body-harvest-u", "Body Harvest", "n64"),
            ["cvlod64-golem"] = ("n64-castlevania-legacy-of-darkness-u", "Castlevania: Legacy of Darkness", "n64"),
            ["kabus22-golem"] = ("pc-kabus-22", "Kabus 22", "pc"),
            ["mrfhps2-golem"] = ("ps2-michigan-report-from-hell-europe-en-fr-es-it", "Michigan: Report from Hell", "ps2"),
            ["midgard98-golem"] = ("pc-midgard-english-v1-0", "Midgard", "pc"),
            ["kf4ps2-golem"] = ("ps2-kings-field-iv", "King's Field: The Ancient City", "ps2"),
            ["sh1ps1-golem"] = ("ps1-silent-hill", "Silent Hill", "ps1"),
        };

    private readonly HttpClient _apiHttp;
    private readonly HttpClient _plainHttp;
    private readonly HttpClient _noRedirectAuthHttp;

    public GitHubCatalogService()
    {
        _apiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        _apiHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Golem-Catalog/1.0");
        _apiHttp.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        _plainHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        _plainHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Golem-Catalog/1.0");

        var noRedirectHandler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        };
        _noRedirectAuthHttp = new HttpClient(noRedirectHandler) { Timeout = TimeSpan.FromMinutes(5) };
        _noRedirectAuthHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Golem-Catalog/1.0");
    }

    public static bool IsGolemGameRepo(
        string? repoName,
        string? fullName = null,
        string? ownerLogin = null,
        string requiredOrg = DefaultOrg)
    {
        if (string.IsNullOrWhiteSpace(repoName)) return false;
        string trimmed = repoName.Trim();
        if (ExcludedRepos.Contains(trimmed)) return false;
        if (!trimmed.EndsWith("-golem", StringComparison.OrdinalIgnoreCase) || trimmed.Length <= "-golem".Length)
        {
            return false;
        }

        string cleanOrg = string.IsNullOrWhiteSpace(requiredOrg) ? DefaultOrg : requiredOrg.Trim();
        if (!string.IsNullOrWhiteSpace(ownerLogin)
            && !string.Equals(ownerLogin.Trim(), cleanOrg, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(fullName))
        {
            int slashIdx = fullName.IndexOf('/', StringComparison.Ordinal);
            if (slashIdx > 0
                && !string.Equals(fullName[..slashIdx].Trim(), cleanOrg, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    public static bool IsExcludedRepo(string? repoName)
        => !IsGolemGameRepo(repoName);

    public static List<CatalogGameItem> ParseOrgReposJson(string json, string org = DefaultOrg)
    {
        var items = new List<CatalogGameItem>();
        if (string.IsNullOrWhiteSpace(json)) return items;

        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return items;

        string cleanOrg = string.IsNullOrWhiteSpace(org) ? DefaultOrg : org.Trim();
        foreach (JsonElement repo in doc.RootElement.EnumerateArray())
        {
            string name = repo.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
            string fullName = repo.TryGetProperty("full_name", out var fnEl)
                ? (fnEl.GetString() ?? $"{cleanOrg}/{name}")
                : $"{cleanOrg}/{name}";
            string ownerLogin = repo.TryGetProperty("owner", out var owEl)
                && owEl.ValueKind == JsonValueKind.Object
                && owEl.TryGetProperty("login", out var olEl)
                ? (olEl.GetString() ?? "")
                : "";

            bool archived = repo.TryGetProperty("archived", out var aEl) && aEl.ValueKind == JsonValueKind.True;
            bool disabled = repo.TryGetProperty("disabled", out var disEl) && disEl.ValueKind == JsonValueKind.True;
            if (archived || disabled) continue;

            if (!IsGolemGameRepo(name, fullName, ownerLogin, cleanOrg)) continue;

            string htmlUrl = repo.TryGetProperty("html_url", out var urlEl)
                ? (urlEl.GetString() ?? $"https://github.com/{fullName}")
                : $"https://github.com/{fullName}";
            string desc = repo.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
            bool isPrivate = repo.TryGetProperty("private", out var pEl) && pEl.ValueKind == JsonValueKind.True;

            var (gameId, displayTitle, platform) = ResolveRepoIdentity(name, desc);
            string gameKey = gameId.StartsWith($"{platform}-", StringComparison.OrdinalIgnoreCase)
                ? gameId[(platform.Length + 1)..]
                : gameId;

            var item = new CatalogGameItem
            {
                GameId = gameId,
                GameKey = gameKey,
                Title = displayTitle,
                DisplayTitle = displayTitle,
                Platform = platform,
                PortVersion = "Repo",
                PortVersionNotes = string.IsNullOrWhiteSpace(desc) ? null : desc,
                SourceKind = "GitHub",
                GitHubRepoFullName = fullName,
                GitHubRepoUrl = htmlUrl,
                IsPrivateRepo = isPrivate,
                Metadata = new GameMetadataPayload
                {
                    DisplayTitle = displayTitle,
                    PlatformLabel = platform.ToUpperInvariant(),
                    Summary = string.IsNullOrWhiteSpace(desc) ? $"Golem GitHub repository ({fullName})." : desc
                }
            };
            if (BuiltInGameMetadataCatalog.TryGet(gameId, out CatalogMetadataManifest? baseline) && baseline is not null)
            {
                ApplyCatalogManifest(item, baseline);
            }
            items.Add(item);
        }

        return items
            .OrderBy(i => i.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<(List<CatalogGameItem> Items, string? Note)> FetchOrgCatalogAsync(
        string? org = null,
        CancellationToken ct = default)
    {
        string primaryOrg = string.IsNullOrWhiteSpace(org) ? DefaultOrg : org.Trim();
        var orgCandidates = string.Equals(primaryOrg, LegacyOrg, StringComparison.OrdinalIgnoreCase)
            ? new[] { primaryOrg }
            : new[] { primaryOrg, LegacyOrg };

        string cleanOrg = primaryOrg;
        try
        {
            HttpResponseMessage? resp = null;
            foreach (string candidateOrg in orgCandidates)
            {
                cleanOrg = candidateOrg;
                using var req = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"https://api.github.com/orgs/{Uri.EscapeDataString(cleanOrg)}/repos?per_page=100&type=public&sort=updated");
                HttpResponseMessage attemptResp = await _apiHttp.SendAsync(req, ct).ConfigureAwait(false);
                if (attemptResp.StatusCode == HttpStatusCode.NotFound && candidateOrg != orgCandidates[^1])
                {
                    attemptResp.Dispose();
                    continue;
                }
                resp = attemptResp;
                break;
            }

            if (resp is null)
            {
                return ([], $"GitHub org '{primaryOrg}' returned HTTP 404.");
            }

            using (resp)
            {
                if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                {
                    return ([], $"GitHub org '{cleanOrg}' returned HTTP {(int)resp.StatusCode}.");
                }
                if (!resp.IsSuccessStatusCode)
                {
                    return ([], $"GitHub catalog returned HTTP {(int)resp.StatusCode}.");
                }

                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                List<CatalogGameItem> items = ParseOrgReposJson(body, cleanOrg);

                if (items.Count > 0)
                {
                    await Parallel.ForEachAsync(
                        items,
                        new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                        async (item, tokenCt) =>
                        {
                            await Task.WhenAll(
                                PopulateLatestReleaseAsync(item, tokenCt),
                                PopulateCatalogManifestAsync(item, tokenCt)).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                }

                string? note = items.Count == 0
                    ? $"No public game repos visible in {cleanOrg}."
                    : null;
                return (items, note);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ([], $"GitHub org '{cleanOrg}' lookup timed out.");
        }
        catch (Exception ex)
        {
            return ([], $"GitHub catalog error: {ex.Message}");
        }
    }

    private async Task PopulateCatalogManifestAsync(CatalogGameItem item, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item.GitHubRepoFullName)) return;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.github.com/repos/{item.GitHubRepoFullName}/contents/golem_catalog.json");
            req.Headers.Accept.Clear();
            req.Headers.Accept.ParseAdd("application/vnd.github.raw+json");

            using HttpResponseMessage resp = await _apiHttp.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return;

            string rawJson = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            CatalogMetadataManifest? manifest = JsonSerializer.Deserialize<CatalogMetadataManifest>(
                rawJson,
                GolemSyncDefaults.JsonOptions);
            if (manifest is not null)
            {
                ApplyCatalogManifest(item, manifest);
            }
        }
        catch
        {
        }
    }

    public static void ApplyCatalogManifest(CatalogGameItem item, CatalogMetadataManifest manifest)
    {
        if (!string.IsNullOrWhiteSpace(manifest.GameId)) item.GameId = manifest.GameId.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.GameKey)) item.GameKey = manifest.GameKey.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.DisplayTitle))
        {
            item.DisplayTitle = manifest.DisplayTitle.Trim();
            item.Title = item.DisplayTitle;
        }
        if (!string.IsNullOrWhiteSpace(manifest.Platform)) item.Platform = manifest.Platform.Trim().ToLowerInvariant();

        item.Metadata ??= new GameMetadataPayload();
        if (!string.IsNullOrWhiteSpace(manifest.DisplayTitle)) item.Metadata.DisplayTitle = manifest.DisplayTitle.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.PlatformLabel)) item.Metadata.PlatformLabel = manifest.PlatformLabel.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.ReleaseDate)) item.Metadata.ReleaseDate = manifest.ReleaseDate.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.ReleaseYear)) item.Metadata.ReleaseYear = manifest.ReleaseYear.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.Developer)) item.Metadata.Developer = manifest.Developer.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.Publisher)) item.Metadata.Publisher = manifest.Publisher.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.Genre)) item.Metadata.Genre = manifest.Genre.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.Summary)) item.Metadata.Summary = manifest.Summary.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.LibretroSystem)) item.Metadata.LibretroSystem = manifest.LibretroSystem.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.LibretroName)) item.Metadata.LibretroName = manifest.LibretroName.Trim();
        if (!string.IsNullOrWhiteSpace(manifest.WikipediaSlug)) item.Metadata.WikipediaSlug = manifest.WikipediaSlug.Trim();
        if (manifest.SteamGridDbGameId is int sgdbId && sgdbId > 0) item.Metadata.SteamGridDbGameId = sgdbId;
        if (!string.IsNullOrWhiteSpace(manifest.CoverUrl)) item.Metadata.CoverUrl = manifest.CoverUrl.Trim();
    }

    private async Task PopulateLatestReleaseAsync(CatalogGameItem item, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item.GitHubRepoFullName)) return;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.github.com/repos/{item.GitHubRepoFullName}/releases?per_page=3");

            using HttpResponseMessage resp = await _apiHttp.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return;

            await using Stream s = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using JsonDocument doc = await JsonDocument.ParseAsync(s, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

            bool isWin = OperatingSystem.IsWindows();
            string preferSuffix = isWin ? "-win-x64.zip" : "-linux-x64.tar.gz";

            foreach (JsonElement rel in doc.RootElement.EnumerateArray())
            {
                bool isDraft = rel.TryGetProperty("draft", out var drEl) && drEl.ValueKind == JsonValueKind.True;
                if (isDraft) continue;

                string tag = rel.TryGetProperty("tag_name", out var tEl) ? tEl.GetString() ?? "" : "";
                if (!rel.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array) continue;

                JsonElement? bestAsset = null;
                bool hasWin = false;
                bool hasLin = false;
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string aName = asset.TryGetProperty("name", out var anEl) ? anEl.GetString() ?? "" : "";
                    if (aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !aName.Contains("linux", StringComparison.OrdinalIgnoreCase))
                    {
                        hasWin = true;
                    }
                    if (aName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || aName.Contains("linux", StringComparison.OrdinalIgnoreCase))
                    {
                        hasLin = true;
                    }
                    if (aName.EndsWith(preferSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        bestAsset = asset;
                    }
                    else if (bestAsset is null && (aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || aName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)))
                    {
                        bestAsset = asset;
                    }
                }

                if (bestAsset is JsonElement matched)
                {
                    item.HasWindowsBinary = hasWin;
                    item.HasLinuxBinary = hasLin;
                    item.ReleaseTag = tag;
                    item.PortVersion = string.IsNullOrWhiteSpace(tag) ? "Release" : tag.TrimStart('v', 'V');
                    item.ReleaseAssetName = matched.TryGetProperty("name", out var mnEl) ? mnEl.GetString() : null;
                    item.ReleaseDownloadApiUrl = matched.TryGetProperty("url", out var muEl) ? muEl.GetString() : null;
                    item.ReleaseAssetSizeBytes = matched.TryGetProperty("size", out var msEl) ? msEl.GetInt64() : 0;
                    return;
                }
            }
        }
        catch
        {
        }
    }

    public async Task DownloadReleaseAssetAsync(
        string apiAssetUrl,
        string destPath,
        long expectedSize,
        string displayName,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default,
        TransferPauseGate? pauseGate = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, apiAssetUrl);
        req.Headers.Accept.ParseAdd("application/octet-stream");

        HttpResponseMessage? initialResp = null;
        HttpResponseMessage? finalResp = null;
        string tempPath = destPath + ".ghdl_" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            initialResp = await _noRedirectAuthHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (initialResp.StatusCode is HttpStatusCode.MovedPermanently
                or HttpStatusCode.Found
                or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect
                && initialResp.Headers.Location is Uri redirectUri)
            {
                string resolved = redirectUri.IsAbsoluteUri
                    ? redirectUri.ToString()
                    : new Uri(new Uri(apiAssetUrl), redirectUri).ToString();
                initialResp.Dispose();
                initialResp = null;
                finalResp = await _plainHttp.GetAsync(resolved, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            else
            {
                finalResp = initialResp;
                initialResp = null;
            }

            using (finalResp)
            {
                finalResp.EnsureSuccessStatusCode();
                long total = finalResp.Content.Headers.ContentLength ?? expectedSize;
                string? parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);

                await using Stream src = await finalResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, useAsync: true))
                {
                    byte[] buffer = new byte[128 * 1024];
                    long done = 0;
                    while (true)
                    {
                        if (pauseGate is not null)
                        {
                            await pauseGate.WaitIfPausedAsync(ct).ConfigureAwait(false);
                        }
                        int read = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read <= 0) break;
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        done += read;
                        progress?.Report(new TransferProgress
                        {
                            Operation = "Downloading Release",
                            FileName = displayName,
                            BytesTransferred = done,
                            TotalBytes = total > 0 ? total : Math.Max(done + 256 * 1024, 4L * 1024 * 1024)
                        });
                    }
                    if (done > 0)
                    {
                        progress?.Report(new TransferProgress
                        {
                            Operation = "Downloading Release",
                            FileName = displayName,
                            BytesTransferred = done,
                            TotalBytes = total > 0 ? total : done
                        });
                    }
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }

                if (File.Exists(destPath)) File.Delete(destPath);
                File.Move(tempPath, destPath);
            }
        }
        finally
        {
            initialResp?.Dispose();
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static (string GameId, string DisplayTitle, string Platform) ResolveRepoIdentity(string repoName, string description)
    {
        if (KnownGolemRepos.TryGetValue(repoName, out var known))
        {
            return known;
        }

        string lower = repoName.Trim().ToLowerInvariant();
        string slug = lower.EndsWith("-golem", StringComparison.Ordinal) ? lower[..^"-golem".Length] : lower;
        string platform = "pc";
        if (descContains(description, "N64") || slug.EndsWith("64", StringComparison.Ordinal))
        {
            platform = "n64";
        }
        else if (descContains(description, "PS2") || descContains(description, "SLUS") || descContains(description, "SLES") || slug.EndsWith("ps2", StringComparison.Ordinal))
        {
            platform = "ps2";
        }
        else if (descContains(description, "PS1") || descContains(description, "PSX") || slug.EndsWith("ps1", StringComparison.Ordinal))
        {
            platform = "ps1";
        }

        string titleFromDesc = "";
        if (!string.IsNullOrWhiteSpace(description))
        {
            int idx = description.IndexOf('(', StringComparison.Ordinal);
            if (idx > 1) titleFromDesc = description[..idx].Trim();
        }
        string displayTitle = !string.IsNullOrWhiteSpace(titleFromDesc)
            ? titleFromDesc
            : string.Join(' ', slug.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries)
                .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
        return ($"{platform}-{slug}", displayTitle, platform);
    }

    private static bool descContains(string text, string token)
        => !string.IsNullOrWhiteSpace(text) && text.Contains(token, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        _apiHttp.Dispose();
        _plainHttp.Dispose();
        _noRedirectAuthHttp.Dispose();
    }
}
