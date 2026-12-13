using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Golem.Sync;
using Microsoft.Win32.SafeHandles;

namespace Golem.Play.Services;

public sealed class UpdateCheckResult
{
    public bool UpdateAvailable { get; set; }
    public PlayUpdateManifest? Manifest { get; set; }
    public string Source { get; set; } = ""; // "GitHub" or "LAN"
    public string DownloadUrl { get; set; } = "";
    public string AssetName { get; set; } = "";
    public bool RequiresGitHubAuth { get; set; }
    public string ExpectedSha256 { get; set; } = "";
    public long ExpectedSizeBytes { get; set; }
    public string Message { get; set; } = "";
}

public sealed class InstallUpdateResult
{
    public bool ShouldExitForSwap { get; set; }
    public string? LinuxExecPath { get; set; }
    public string[] LinuxExecArgs { get; set; } = [];
}

public sealed class GolemPlayUpdaterService : IDisposable
{
    private readonly HttpClient _apiHttp;
    private readonly HttpClient _plainHttp;
    private readonly HttpClient _noRedirectAuthHttp;
    private readonly HttpClient _rangeHttp;

    public GolemPlayUpdaterService()
    {
        _apiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        _apiHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Golem-Updater/1.0");
        _apiHttp.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        var plainHandler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.All
        };
        _plainHttp = new HttpClient(plainHandler) { Timeout = TimeSpan.FromMinutes(15) };
        _plainHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Golem-Updater/1.0");

        var noRedirectHandler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        };
        _noRedirectAuthHttp = new HttpClient(noRedirectHandler) { Timeout = TimeSpan.FromMinutes(5) };
        _noRedirectAuthHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Golem-Updater/1.0");

        var rangeHandler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true
        };
        _rangeHttp = new HttpClient(rangeHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        _rangeHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Golem-Updater/1.0");
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        PlaySettings settings,
        (string Host, int Port)? lanBuildTarget,
        LocalBuildInfo current,
        CancellationToken ct = default,
        string? lanAuthToken = null)
    {
        var candidates = new List<UpdateCheckResult>();
        string? gitHubNote = null;

        using var ghCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<UpdateCheckResult?>? lanTask = lanBuildTarget is not null
            ? TryCheckLanBuildAsync(lanBuildTarget.Value.Host, lanBuildTarget.Value.Port, ct, lanAuthToken)
            : null;
        Task<(UpdateCheckResult? Candidate, string? Error)> ghTask = TryCheckGitHubAsync(settings, ghCts.Token);

        UpdateCheckResult? lanResult = null;
        if (lanTask is not null)
        {
            lanResult = await lanTask.ConfigureAwait(false);
            if (lanResult is not null)
            {
                candidates.Add(lanResult);
                if (lanResult.Manifest is not null && IsNewerBuild(lanResult.Manifest, current))
                {
                    if (!ghTask.IsCompleted)
                    {
                        await Task.WhenAny(ghTask, Task.Delay(350, ct)).ConfigureAwait(false);
                    }
                    if (!ghTask.IsCompleted)
                    {
                        try { ghCts.Cancel(); } catch { }
                    }
                }
            }
        }

        if (ghTask.IsCompletedSuccessfully)
        {
            var (ghCandidate, ghError) = ghTask.Result;
            if (ghCandidate is not null) candidates.Add(ghCandidate);
            else if (!string.IsNullOrWhiteSpace(ghError)) gitHubNote = ghError;
        }
        else if (!ghTask.IsCompleted || (!ghCts.IsCancellationRequested && lanResult is null))
        {
            try
            {
                var (ghCandidate, ghError) = await ghTask.ConfigureAwait(false);
                if (ghCandidate is not null) candidates.Add(ghCandidate);
                else if (!string.IsNullOrWhiteSpace(ghError)) gitHubNote = ghError;
            }
            catch (OperationCanceledException) when (ghCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
            }
        }

        var newer = candidates
            .Where(c => c.Manifest is not null && IsNewerBuild(c.Manifest, current))
            .OrderByDescending(c => ParseUtcOrMin(c.Manifest!.BuildUtc))
            .ThenBy(c => string.Equals(c.Source, "LAN", StringComparison.OrdinalIgnoreCase) ? 0 : 1) // prefer fast LAN if identical build
            .FirstOrDefault();

        if (newer is not null)
        {
            newer.UpdateAvailable = true;
            newer.Message = $"Update available via {newer.Source}: {AppVersionInfo.FormatDisplay(newer.Manifest!.Version)}";
            return newer;
        }

        if (candidates.Count == 0 && !string.IsNullOrWhiteSpace(gitHubNote))
        {
            return new UpdateCheckResult
            {
                UpdateAvailable = false,
                Message = gitHubNote
            };
        }

        return new UpdateCheckResult
        {
            UpdateAvailable = false,
            Message = $"Up to date ({AppVersionInfo.FormatDisplay(current.Version)})."
        };
    }

    private async Task<UpdateCheckResult?> TryCheckLanBuildAsync(string host, int port, CancellationToken ct, string? lanAuthToken = null)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

            string baseUrl = $"http://{host.Trim()}:{port}";
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/golem-play/manifest");
            if (!string.IsNullOrWhiteSpace(lanAuthToken))
            {
                req.Headers.TryAddWithoutValidation("X-Golem-Pair-Token", lanAuthToken.Trim());
            }
            using HttpResponseMessage resp = await _plainHttp.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            await using Stream s = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            PlayUpdateManifest? manifest = await JsonSerializer.DeserializeAsync<PlayUpdateManifest>(s, GolemSyncDefaults.JsonOptions, timeoutCts.Token).ConfigureAwait(false);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.BuildId)) return null;

            bool isWin = OperatingSystem.IsWindows();
            string rid = isWin ? "win-x64" : "linux-x64";
            string assetName = isWin ? manifest.WindowsAssetName : manifest.LinuxAssetName;
            string expectedSha = isWin ? manifest.WindowsSha256 : manifest.LinuxSha256;
            long expectedSize = isWin ? manifest.WindowsSizeBytes : manifest.LinuxSizeBytes;
            if (string.IsNullOrWhiteSpace(assetName))
            {
                assetName = isWin ? "Golem-win-x64.zip" : "Golem-linux-x64.tar.gz";
            }

            return new UpdateCheckResult
            {
                Manifest = manifest,
                Source = "LAN",
                DownloadUrl = $"{baseUrl}/api/golem-play/package/{rid}",
                AssetName = assetName,
                RequiresGitHubAuth = false,
                ExpectedSha256 = expectedSha,
                ExpectedSizeBytes = expectedSize
            };
        }
        catch
        {
            return null;
        }
    }

    private async Task<(UpdateCheckResult? Candidate, string? Error)> TryCheckGitHubAsync(PlaySettings settings, CancellationToken ct)
    {
        string primaryRepo = string.IsNullOrWhiteSpace(settings.UpdateGitHubRepo) ? "Golem-and-Kiln/golem" : settings.UpdateGitHubRepo.Trim();
        string primaryTag = string.IsNullOrWhiteSpace(settings.UpdateReleaseTag) ? "golem-v0.1.0-beta" : settings.UpdateReleaseTag.Trim();

        var repoCandidates = new List<string> { primaryRepo };
        if (!string.Equals(primaryRepo, "sheeshfr-mods/golem", StringComparison.OrdinalIgnoreCase))
        {
            repoCandidates.Add("sheeshfr-mods/golem");
        }

        var tagCandidates = new List<string> { primaryTag };
        if (!string.Equals(primaryTag, "golem-v0.1.0-beta", StringComparison.OrdinalIgnoreCase))
        {
            tagCandidates.Add("golem-v0.1.0-beta");
        }
        if (!string.Equals(primaryTag, "golem-play-v0.1.0-beta", StringComparison.OrdinalIgnoreCase))
        {
            tagCandidates.Add("golem-play-v0.1.0-beta");
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            bool isWin = OperatingSystem.IsWindows();
            foreach (string repo in repoCandidates)
            {
                foreach (string tag in tagCandidates)
                {
                    string escapedTag = Uri.EscapeDataString(tag);
                    UpdateCheckResult? directPublic = await TryFetchPublicManifestDirectAsync(repo, tag, escapedTag, isWin, timeoutCts.Token).ConfigureAwait(false);
                    if (directPublic is not null)
                    {
                        return (directPublic, null);
                    }
                }
            }

            JsonDocument? releaseDoc = null;
            HttpStatusCode? tagStatus = null;
            string resolvedRepo = primaryRepo;
            string resolvedTag = primaryTag;

            foreach (string repo in repoCandidates)
            {
                foreach (string tag in tagCandidates)
                {
                    string escapedTag = Uri.EscapeDataString(tag);
                    var (doc, status) = await FetchGitHubJsonWithStatusAsync(
                        $"https://api.github.com/repos/{repo}/releases/tags/{escapedTag}",
                        timeoutCts.Token).ConfigureAwait(false);
                    tagStatus = status;
                    if (doc is not null)
                    {
                        releaseDoc = doc;
                        resolvedRepo = repo;
                        resolvedTag = tag;
                        break;
                    }
                    if (status != HttpStatusCode.NotFound) break;
                }
                if (releaseDoc is not null) break;
            }

            if (releaseDoc is null && tagStatus == HttpStatusCode.NotFound)
            {
                foreach (string repo in repoCandidates)
                {
                    var (listDoc, _) = await FetchGitHubJsonWithStatusAsync(
                        $"https://api.github.com/repos/{repo}/releases?per_page=10",
                        timeoutCts.Token).ConfigureAwait(false);
                    if (listDoc is not null && listDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement rel in listDoc.RootElement.EnumerateArray())
                        {
                            string relTag = rel.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
                            if (relTag.Contains("golem", StringComparison.OrdinalIgnoreCase))
                            {
                                releaseDoc = JsonDocument.Parse(rel.GetRawText());
                                resolvedRepo = repo;
                                resolvedTag = relTag;
                                break;
                            }
                        }
                        listDoc.Dispose();
                    }
                    if (releaseDoc is not null) break;
                }
            }

            if (releaseDoc is null)
            {
                string hint = (tagStatus == HttpStatusCode.Unauthorized || tagStatus == HttpStatusCode.Forbidden)
                    ? "GitHub release unreachable (check internet connection or GitHub rate limit)."
                    : "GitHub release not found.";
                return (null, hint);
            }

            using (releaseDoc)
            {
                JsonElement root = releaseDoc.RootElement;
                string relTagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? resolvedTag : resolvedTag;
                if (!root.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                {
                    return (null, "GitHub release has no attached assets.");
                }

                string? manifestApiUrl = null;
                PlayUpdateManifest? manifest = null;

                foreach (string manifestName in new[] { "golem-manifest.json", "golem-play-manifest.json" })
                {
                    foreach (JsonElement asset in assetsEl.EnumerateArray())
                    {
                        string name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        if (string.Equals(name, manifestName, StringComparison.OrdinalIgnoreCase))
                        {
                            manifestApiUrl = asset.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                            break;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(manifestApiUrl)) break;
                }

                if (!string.IsNullOrWhiteSpace(manifestApiUrl))
                {
                    byte[]? manifestBytes = await DownloadGitHubAssetBytesAsync(manifestApiUrl, timeoutCts.Token).ConfigureAwait(false);
                    if (manifestBytes is not null && manifestBytes.Length > 0)
                    {
                        manifest = JsonSerializer.Deserialize<PlayUpdateManifest>(manifestBytes, GolemSyncDefaults.JsonOptions);
                    }
                }

                string? targetNameHint = isWin ? manifest?.WindowsAssetName : manifest?.LinuxAssetName;
                string suffix = isWin ? "-win-x64.zip" : "-linux-x64.tar.gz";

                JsonElement? matchedAsset = null;
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(targetNameHint)
                        && string.Equals(name, targetNameHint, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedAsset = asset;
                        break;
                    }
                    if (matchedAsset is null && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedAsset = asset;
                    }
                }

                if (matchedAsset is null)
                {
                    return (null, $"GitHub release '{relTagName}' does not contain a {(isWin ? "win-x64" : "linux-x64")} package.");
                }

                JsonElement pkg = matchedAsset.Value;
                string pkgName = pkg.TryGetProperty("name", out var pnEl) ? pnEl.GetString() ?? "" : "";
                string pkgApiUrl = pkg.TryGetProperty("url", out var puEl) ? puEl.GetString() ?? "" : "";
                long pkgSize = pkg.TryGetProperty("size", out var psEl) ? psEl.GetInt64() : 0;
                string updatedAt = pkg.TryGetProperty("updated_at", out var puaEl) ? puaEl.GetString() ?? "" : "";
                long assetId = pkg.TryGetProperty("id", out var pidEl) ? pidEl.GetInt64() : 0;

                if (string.IsNullOrWhiteSpace(pkgApiUrl))
                {
                    return (null, "GitHub release asset is missing download URL.");
                }

                if (manifest is null || string.IsNullOrWhiteSpace(manifest.BuildId))
                {
                    manifest = new PlayUpdateManifest
                    {
                        Version = relTagName.Replace("golem-play-", "", StringComparison.OrdinalIgnoreCase).Replace("golem-", "", StringComparison.OrdinalIgnoreCase).TrimStart('v'),
                        BuildId = $"gh-{assetId}",
                        BuildUtc = updatedAt,
                        Tag = relTagName,
                        LinuxAssetName = !isWin ? pkgName : "",
                        WindowsAssetName = isWin ? pkgName : "",
                        LinuxSizeBytes = !isWin ? pkgSize : 0,
                        WindowsSizeBytes = isWin ? pkgSize : 0
                    };
                }

                string expectedSha = isWin ? manifest.WindowsSha256 : manifest.LinuxSha256;
                long expectedSize = (isWin ? manifest.WindowsSizeBytes : manifest.LinuxSizeBytes) > 0
                    ? (isWin ? manifest.WindowsSizeBytes : manifest.LinuxSizeBytes)
                    : pkgSize;

                return (new UpdateCheckResult
                {
                    Manifest = manifest,
                    Source = "GitHub",
                    DownloadUrl = pkgApiUrl,
                    AssetName = pkgName,
                    RequiresGitHubAuth = true,
                    ExpectedSha256 = expectedSha,
                    ExpectedSizeBytes = expectedSize
                }, null);
            }
        }
        catch (Exception ex)
        {
            return (null, $"GitHub update check failed: {ex.Message}");
        }
    }

    private async Task<UpdateCheckResult?> TryFetchPublicManifestDirectAsync(
        string repo,
        string tag,
        string escapedTag,
        bool isWin,
        CancellationToken ct)
    {
        try
        {
            using var directCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            directCts.CancelAfter(TimeSpan.FromSeconds(3.5));

            PlayUpdateManifest? manifest = null;
            foreach (string manifestName in new[] { "golem-manifest.json", "golem-play-manifest.json" })
            {
                string manifestUrl = $"https://github.com/{repo}/releases/download/{escapedTag}/{manifestName}";
                using HttpResponseMessage resp = await _plainHttp.GetAsync(manifestUrl, directCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;

                await using Stream s = await resp.Content.ReadAsStreamAsync(directCts.Token).ConfigureAwait(false);
                manifest = await JsonSerializer.DeserializeAsync<PlayUpdateManifest>(s, GolemSyncDefaults.JsonOptions, directCts.Token).ConfigureAwait(false);
                if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.BuildId))
                {
                    break;
                }
                manifest = null;
            }
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.BuildId)) return null;

            string effectiveTag = !string.IsNullOrWhiteSpace(manifest.Tag) ? Uri.EscapeDataString(manifest.Tag.Trim()) : escapedTag;
            string assetName = isWin ? manifest.WindowsAssetName : manifest.LinuxAssetName;
            if (string.IsNullOrWhiteSpace(assetName))
            {
                assetName = isWin ? "Golem-v0.1.0-beta-win-x64.zip" : "Golem-v0.1.0-beta-linux-x64.tar.gz";
            }

            string expectedSha = isWin ? manifest.WindowsSha256 : manifest.LinuxSha256;
            long expectedSize = isWin ? manifest.WindowsSizeBytes : manifest.LinuxSizeBytes;

            return new UpdateCheckResult
            {
                Manifest = manifest,
                Source = "GitHub",
                DownloadUrl = $"https://github.com/{repo}/releases/download/{effectiveTag}/{Uri.EscapeDataString(assetName)}",
                AssetName = assetName,
                RequiresGitHubAuth = false,
                ExpectedSha256 = expectedSha,
                ExpectedSizeBytes = expectedSize
            };
        }
        catch
        {
            return null;
        }
    }

    private async Task<(JsonDocument? Doc, HttpStatusCode? StatusCode)> FetchGitHubJsonWithStatusAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage resp = await _apiHttp.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return (null, resp.StatusCode);
        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return (await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false), resp.StatusCode);
    }

    /// <summary>
    /// GitHub release API asset URLs respond with 302 Location to a CDN/S3 URL.
    /// Follow the redirect cleanly with the plain HTTP client.
    /// </summary>
    private async Task<byte[]?> DownloadGitHubAssetBytesAsync(string assetApiUrl, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, assetApiUrl);
        req.Headers.Accept.ParseAdd("application/octet-stream");
        using HttpResponseMessage resp = await _noRedirectAuthHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (IsRedirectStatus(resp.StatusCode) && resp.Headers.Location is Uri redirectUri)
        {
            string resolved = redirectUri.IsAbsoluteUri ? redirectUri.ToString() : new Uri(new Uri(assetApiUrl), redirectUri).ToString();
            using HttpResponseMessage cdnResp = await _plainHttp.GetAsync(resolved, ct).ConfigureAwait(false);
            if (!cdnResp.IsSuccessStatusCode) return null;
            return await cdnResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }

        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    private async Task DownloadAssetToFileAsync(
        string url,
        bool requiresGitHubAuth,
        bool isLanSource,
        string destPath,
        string displayName,
        long expectedSize,
        IProgress<TransferProgress>? progress,
        Action<TransferProgress, double>? onThrottledProgress,
        CancellationToken ct,
        string? lanAuthToken = null)
    {
        string? parent = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);

        if (!isLanSource)
        {
            bool parallelOk = await TryDownloadParallelRangesAsync(
                url,
                requiresGitHubAuth,
                destPath,
                displayName,
                expectedSize,
                progress,
                onThrottledProgress,
                ct).ConfigureAwait(false);
            if (parallelOk)
            {
                return;
            }
        }

        HttpResponseMessage? initialResp = null;
        HttpResponseMessage finalResp;

        if (requiresGitHubAuth)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.ParseAdd("application/octet-stream");
            initialResp = await _noRedirectAuthHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRedirectStatus(initialResp.StatusCode) && initialResp.Headers.Location is Uri redirectUri)
            {
                string resolved = redirectUri.IsAbsoluteUri ? redirectUri.ToString() : new Uri(new Uri(url), redirectUri).ToString();
                initialResp.Dispose();
                initialResp = null;
                finalResp = await _plainHttp.GetAsync(resolved, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            else
            {
                finalResp = initialResp;
                initialResp = null;
            }
        }
        else
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (isLanSource && !string.IsNullOrWhiteSpace(lanAuthToken))
            {
                req.Headers.TryAddWithoutValidation("X-Golem-Pair-Token", lanAuthToken.Trim());
            }
            finalResp = await _plainHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }

        using (finalResp)
        {
            finalResp.EnsureSuccessStatusCode();
            long total = finalResp.Content.Headers.ContentLength ?? expectedSize;

            await using Stream src = await finalResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, useAsync: true);
            byte[] buffer = new byte[128 * 1024];
            long done = 0;
            var sw = Stopwatch.StartNew();
            long lastReportMs = -150;
            long lastReportBytes = 0;
            double smoothedBps = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastReportMs >= 150)
                {
                    double dtSec = Math.Max(0.001, (nowMs - lastReportMs) / 1000.0);
                    double instBps = lastReportMs < 0
                        ? (done / Math.Max(0.05, sw.Elapsed.TotalSeconds))
                        : ((done - lastReportBytes) / dtSec);
                    smoothedBps = smoothedBps <= 0 ? instBps : (smoothedBps * 0.65 + instBps * 0.35);
                    lastReportMs = nowMs;
                    lastReportBytes = done;

                    long reportedTotal = total > 0 ? total : Math.Max(done + (512 * 1024), 60L * 1024 * 1024);
                    var tp = new TransferProgress
                    {
                        Operation = "Downloading Update",
                        FileName = displayName,
                        BytesTransferred = done,
                        TotalBytes = reportedTotal
                    };
                    progress?.Report(tp);
                    onThrottledProgress?.Invoke(tp, smoothedBps);
                }
            }
            if (done > 0)
            {
                double avgBps = done / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                var finalTp = new TransferProgress
                {
                    Operation = "Downloading Update",
                    FileName = displayName,
                    BytesTransferred = done,
                    TotalBytes = total > 0 ? total : done
                };
                progress?.Report(finalTp);
                onThrottledProgress?.Invoke(finalTp, smoothedBps > 0 ? smoothedBps : avgBps);
            }
            await fs.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<(string? CdnUrl, long TotalLength)> ResolveRangeEndpointAsync(
        string url,
        bool requiresGitHubAuth,
        long expectedSize,
        CancellationToken ct)
    {
        string targetUrl = url;
        if (requiresGitHubAuth)
        {
            using var authReq = new HttpRequestMessage(HttpMethod.Get, url);
            authReq.Headers.Accept.ParseAdd("application/octet-stream");
            using HttpResponseMessage authResp = await _noRedirectAuthHttp.SendAsync(authReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRedirectStatus(authResp.StatusCode) && authResp.Headers.Location is Uri redirectUri)
            {
                targetUrl = redirectUri.IsAbsoluteUri ? redirectUri.ToString() : new Uri(new Uri(url), redirectUri).ToString();
            }
        }

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(TimeSpan.FromSeconds(15));

        using var probeReq = new HttpRequestMessage(HttpMethod.Get, targetUrl)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        probeReq.Headers.Range = new RangeHeaderValue(0, 0);

        using HttpResponseMessage probeResp = await _rangeHttp.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
        string resolvedUrl = probeResp.RequestMessage?.RequestUri?.AbsoluteUri ?? targetUrl;

        if (probeResp.StatusCode != HttpStatusCode.PartialContent && !string.Equals(resolvedUrl, targetUrl, StringComparison.OrdinalIgnoreCase))
        {
            using var reProbeReq = new HttpRequestMessage(HttpMethod.Get, resolvedUrl)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            reProbeReq.Headers.Range = new RangeHeaderValue(0, 0);
            using HttpResponseMessage reProbeResp = await _rangeHttp.SendAsync(reProbeReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
            if (reProbeResp.StatusCode != HttpStatusCode.PartialContent)
            {
                return (null, 0);
            }
            long len2 = reProbeResp.Content.Headers.ContentRange?.Length ?? expectedSize;
            return (reProbeResp.RequestMessage?.RequestUri?.AbsoluteUri ?? resolvedUrl, len2);
        }

        if (probeResp.StatusCode != HttpStatusCode.PartialContent)
        {
            return (null, 0);
        }

        long totalLength = probeResp.Content.Headers.ContentRange?.Length ?? expectedSize;
        return (resolvedUrl, totalLength);
    }

    private async Task<bool> TryDownloadParallelRangesAsync(
        string url,
        bool requiresGitHubAuth,
        string destPath,
        string displayName,
        long expectedSize,
        IProgress<TransferProgress>? progress,
        Action<TransferProgress, double>? onThrottledProgress,
        CancellationToken ct)
    {
        const long minParallelBytes = 4L * 1024 * 1024;
        const long chunkSize = 2L * 1024 * 1024;
        const int maxWorkers = 8;

        try
        {
            var (cdnUrl, totalLength) = await ResolveRangeEndpointAsync(url, requiresGitHubAuth, expectedSize, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(cdnUrl) || totalLength < minParallelBytes)
            {
                return false;
            }

            var queue = new ConcurrentQueue<(long Start, long End)>();
            for (long start = 0; start < totalLength; start += chunkSize)
            {
                long end = Math.Min(totalLength - 1, start + chunkSize - 1);
                queue.Enqueue((start, end));
            }

            int workerCount = Math.Min(maxWorkers, queue.Count);
            long totalDone = 0;
            var sw = Stopwatch.StartNew();
            object reportLock = new();
            long lastReportMs = -150;
            long lastReportBytes = 0;
            double smoothedBps = 0;
            string activeCdnUrl = cdnUrl;

            void MaybeReport(bool force = false)
            {
                long doneSnapshot = Interlocked.Read(ref totalDone);
                lock (reportLock)
                {
                    long nowMs = sw.ElapsedMilliseconds;
                    if (!force && (nowMs - lastReportMs) < 150)
                    {
                        return;
                    }
                    double dtSec = Math.Max(0.001, (nowMs - lastReportMs) / 1000.0);
                    double instBps = lastReportMs < 0
                        ? (doneSnapshot / Math.Max(0.05, sw.Elapsed.TotalSeconds))
                        : Math.Max(0.0, (doneSnapshot - lastReportBytes) / dtSec);
                    smoothedBps = smoothedBps <= 0 ? instBps : (smoothedBps * 0.65 + instBps * 0.35);
                    lastReportMs = nowMs;
                    lastReportBytes = doneSnapshot;

                    var tp = new TransferProgress
                    {
                        Operation = "Downloading Update",
                        FileName = displayName,
                        BytesTransferred = Math.Clamp(doneSnapshot, 0, totalLength),
                        TotalBytes = totalLength
                    };
                    progress?.Report(tp);
                    onThrottledProgress?.Invoke(tp, smoothedBps);
                }
            }

            using SafeFileHandle fileHandle = File.OpenHandle(
                destPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                FileOptions.Asynchronous,
                preallocationSize: totalLength);
            RandomAccess.SetLength(fileHandle, totalLength);

            Task[] workers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
            {
                byte[] buffer = new byte[64 * 1024];
                while (queue.TryDequeue(out var range))
                {
                    long expectedBytes = (range.End - range.Start) + 1;
                    Exception? lastErr = null;
                    bool chunkDone = false;

                    for (int attempt = 1; attempt <= 3 && !chunkDone; attempt++)
                    {
                        ct.ThrowIfCancellationRequested();
                        long chunkWritten = 0;
                        try
                        {
                            using var chunkReq = new HttpRequestMessage(HttpMethod.Get, activeCdnUrl)
                            {
                                Version = HttpVersion.Version11,
                                VersionPolicy = HttpVersionPolicy.RequestVersionExact
                            };
                            chunkReq.Headers.Range = new RangeHeaderValue(range.Start, range.End);

                            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            connectCts.CancelAfter(TimeSpan.FromSeconds(25));
                            using HttpResponseMessage resp = await _rangeHttp.SendAsync(chunkReq, HttpCompletionOption.ResponseHeadersRead, connectCts.Token).ConfigureAwait(false);

                            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                            {
                                var (refreshedUrl, refreshedLen) = await ResolveRangeEndpointAsync(url, requiresGitHubAuth, expectedSize, ct).ConfigureAwait(false);
                                if (!string.IsNullOrWhiteSpace(refreshedUrl) && refreshedLen == totalLength)
                                {
                                    activeCdnUrl = refreshedUrl;
                                }
                                throw new HttpRequestException($"Signed CDN URL expired (HTTP {(int)resp.StatusCode}).");
                            }

                            if (resp.StatusCode != HttpStatusCode.PartialContent)
                            {
                                throw new HttpRequestException($"Expected HTTP 206 Partial Content for range {range.Start}-{range.End}, got HTTP {(int)resp.StatusCode}.");
                            }

                            await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                            long offset = range.Start;
                            while (chunkWritten < expectedBytes)
                            {
                                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                readCts.CancelAfter(TimeSpan.FromSeconds(30));
                                int read = await stream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                                if (read == 0)
                                {
                                    break;
                                }
                                int toWrite = (int)Math.Min(read, expectedBytes - chunkWritten);
                                await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, toWrite), offset, ct).ConfigureAwait(false);
                                offset += toWrite;
                                chunkWritten += toWrite;
                                Interlocked.Add(ref totalDone, toWrite);
                                MaybeReport();
                            }

                            if (chunkWritten != expectedBytes)
                            {
                                throw new IOException($"Short read on range {range.Start}-{range.End}: {chunkWritten}/{expectedBytes} bytes.");
                            }

                            chunkDone = true;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            if (chunkWritten > 0)
                            {
                                Interlocked.Add(ref totalDone, -chunkWritten);
                            }
                            lastErr = ex;
                            if (attempt < 3)
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct).ConfigureAwait(false);
                            }
                        }
                    }

                    if (!chunkDone)
                    {
                        throw lastErr ?? new IOException($"Failed to download range {range.Start}-{range.End}.");
                    }
                }
            }, ct)).ToArray();

            await Task.WhenAll(workers).ConfigureAwait(false);
            MaybeReport(force: true);
            return Interlocked.Read(ref totalDone) == totalLength;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
            throw;
        }
        catch
        {
            try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
            return false;
        }
    }

    public async Task<InstallUpdateResult> DownloadAndInstallAsync(
        UpdateCheckResult candidate,
        HandheldStorageManager storage,
        string? explicitDataDir,
        IProgress<TransferProgress>? progress = null,
        Action<string>? onStatus = null,
        Action<string, double>? onPhaseProgress = null,
        CancellationToken ct = default,
        string? lanAuthToken = null)
    {
        if (candidate.Manifest is null || string.IsNullOrWhiteSpace(candidate.DownloadUrl))
        {
            throw new InvalidOperationException("No update package metadata available.");
        }

        string appDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string stageDir = Path.Combine(storage.UpdatesDir, $"stage_{Guid.NewGuid():N}");
        string extractDir = Path.Combine(stageDir, "extracted");
        Directory.CreateDirectory(extractDir);

        string safeAsset = SyncPathHelper.SanitizeSegment(
            string.IsNullOrWhiteSpace(candidate.AssetName)
                ? (OperatingSystem.IsWindows() ? "Golem-win-x64.zip" : "Golem-linux-x64.tar.gz")
                : candidate.AssetName);
        string archivePath = Path.Combine(stageDir, safeAsset);

        UpdateStateRecord state = storage.LoadUpdateState();
        state.LastAttemptedBuildId = candidate.Manifest.BuildId;
        state.LastAttemptUtc = DateTime.UtcNow.ToString("O");
        state.LastSource = candidate.Source;
        storage.SaveUpdateState(state);

        try
        {
            string dlMsg = $"Downloading Golem v{candidate.Manifest.Version} ({candidate.Source})...";
            onStatus?.Invoke(dlMsg);
            onPhaseProgress?.Invoke(dlMsg, 2.0);

            bool isLanSource = string.Equals(candidate.Source, "LAN", StringComparison.OrdinalIgnoreCase);
            await DownloadAssetToFileAsync(
                candidate.DownloadUrl,
                candidate.RequiresGitHubAuth,
                isLanSource,
                archivePath,
                safeAsset,
                candidate.ExpectedSizeBytes,
                progress,
                (p, bytesPerSec) =>
                {
                    double pct = Math.Clamp(p.Percentage * 0.75, 0.0, 75.0);
                    string speedSuffix = bytesPerSec > 1024 ? $" ({FormatSpeed(bytesPerSec)})" : "";
                    onPhaseProgress?.Invoke($"Downloading v{candidate.Manifest.Version}: {p.Percentage:0}%{speedSuffix}", pct);
                },
                ct,
                lanAuthToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(candidate.ExpectedSha256))
            {
                onStatus?.Invoke("Verifying SHA-256 checksum...");
                onPhaseProgress?.Invoke("Verifying SHA-256 checksum...", 78.0);
                string actualSha = await SyncPathHelper.ComputeSha256Async(archivePath, ct).ConfigureAwait(false);
                if (!string.Equals(actualSha, candidate.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Update SHA-256 mismatch: expected {candidate.ExpectedSha256}, got {actualSha}.");
                }
            }
            onPhaseProgress?.Invoke("Checksum verified.", 82.0);

            onStatus?.Invoke("Extracting update package...");
            onPhaseProgress?.Invoke("Extracting update package...", 83.0);
            string payloadDir = await ExtractAndLocatePayloadAsync(
                archivePath,
                extractDir,
                pct => onPhaseProgress?.Invoke($"Extracting update package ({pct:0}%)...", 82.0 + (pct / 100.0) * 13.0),
                ct).ConfigureAwait(false);
            onPhaseProgress?.Invoke("Finalizing update package...", 96.0);

            // Ensure build_info.json exists in payload so the restarted process knows its exact BuildId
            string payloadBuildInfo = Path.Combine(payloadDir, "build_info.json");
            if (!File.Exists(payloadBuildInfo))
            {
                var info = new LocalBuildInfo
                {
                    Version = candidate.Manifest.Version,
                    BuildId = candidate.Manifest.BuildId,
                    BuildUtc = candidate.Manifest.BuildUtc,
                    Tag = candidate.Manifest.Tag
                };
                await File.WriteAllTextAsync(payloadBuildInfo, JsonSerializer.Serialize(info, GolemSyncDefaults.JsonOptions), ct).ConfigureAwait(false);
            }

            state.LastInstalledBuildId = candidate.Manifest.BuildId;
            state.PendingPostUpdateBuildId = candidate.Manifest.BuildId;
            storage.SaveUpdateState(state);

            if (!OperatingSystem.IsWindows())
            {
                onStatus?.Invoke("Applying Linux update atomically in-process...");
                onPhaseProgress?.Invoke("Applying update files atomically...", 98.0);
                ApplyLinuxPayloadAtomically(payloadDir, appDir);
                try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
                try { LinuxDesktopIntegrationService.EnsureRegistered(createDesktopShortcut: false); } catch { }

                string launchSh = File.Exists(Path.Combine(appDir, "launch_golem.sh"))
                    ? Path.Combine(appDir, "launch_golem.sh")
                    : Path.Combine(appDir, "launch_golem_play.sh");
                string launchExe = File.Exists(Path.Combine(appDir, "Golem"))
                    ? Path.Combine(appDir, "Golem")
                    : Path.Combine(appDir, "Golem.Play");
                string launchCmd = File.Exists(launchSh) ? launchSh : launchExe;
                var execArgs = new List<string> { "--post-update" };
                if (!string.IsNullOrWhiteSpace(explicitDataDir))
                {
                    execArgs.Add("--data-dir");
                    execArgs.Add(explicitDataDir);
                }

                onStatus?.Invoke("Restarting Golem...");
                onPhaseProgress?.Invoke("Restarting Golem...", 100.0);
                return new InstallUpdateResult
                {
                    ShouldExitForSwap = true,
                    LinuxExecPath = launchCmd,
                    LinuxExecArgs = execArgs.ToArray()
                };
            }

            onStatus?.Invoke("Applying update and restarting Golem...");
            onPhaseProgress?.Invoke("Applying update and restarting Golem...", 100.0);
            SpawnDetachedSwapper(payloadDir, appDir, stageDir, explicitDataDir);
            return new InstallUpdateResult { ShouldExitForSwap = true };
        }
        catch
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
            throw;
        }
    }

    private static async Task<string> ExtractAndLocatePayloadAsync(
        string archivePath,
        string extractDir,
        Action<double>? onExtractPercent,
        CancellationToken ct)
    {
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            int totalEntries = Math.Max(1, archive.Entries.Count);
            int done = 0;
            string fullExtractDir = Path.GetFullPath(extractDir);
            string rootWithSep = fullExtractDir.EndsWith(Path.DirectorySeparatorChar)
                ? fullExtractDir
                : fullExtractDir + Path.DirectorySeparatorChar;

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string destPath = Path.GetFullPath(Path.Combine(fullExtractDir, entry.FullName));
                if (!destPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(destPath, fullExtractDir, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Zip entry escapes destination directory: {entry.FullName}");
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destPath);
                }
                else
                {
                    string? dir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                    entry.ExtractToFile(destPath, overwrite: true);
                }

                done++;
                if (done % 4 == 0 || done == totalEntries)
                {
                    onExtractPercent?.Invoke(done * 100.0 / totalEntries);
                }
            }
        }
        else if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            onExtractPercent?.Invoke(15.0);
            var psi = new ProcessStartInfo
            {
                FileName = "tar",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-xzf");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(extractDir);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch tar for update extraction.");
            string err = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"Failed to extract update archive (tar exit {proc.ExitCode}): {err}");
            }
            onExtractPercent?.Invoke(100.0);
        }
        else
        {
            throw new InvalidDataException($"Unsupported update archive format: {Path.GetFileName(archivePath)}");
        }

        string[] exeCandidates = OperatingSystem.IsWindows()
            ? ["Golem.exe", "Golem.Play.exe"]
            : ["Golem", "Golem.Play"];
        foreach (string exeCandidate in exeCandidates)
        {
            if (File.Exists(Path.Combine(extractDir, exeCandidate)))
            {
                return extractDir;
            }
        }

        foreach (string sub in Directory.EnumerateDirectories(extractDir))
        {
            foreach (string exeCandidate in exeCandidates)
            {
                if (File.Exists(Path.Combine(sub, exeCandidate)))
                {
                    return sub;
                }
            }
        }

        throw new InvalidDataException($"Update archive did not contain expected binary '{exeCandidates[0]}'.");
    }

    private static void ApplyLinuxPayloadAtomically(string payloadDir, string appDir)
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (string srcFile in Directory.EnumerateFiles(payloadDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(payloadDir, srcFile);
            string destPath = SyncPathHelper.GetSafeSubPath(appDir, rel);
            string? destParent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(destParent))
            {
                Directory.CreateDirectory(destParent);
            }

            string tmpDest = $"{destPath}.upd_tmp.{Guid.NewGuid():N}";
            try
            {
                File.Copy(srcFile, tmpDest, overwrite: true);
                string fileName = Path.GetFileName(destPath);
                bool shouldBeExecutable = string.Equals(fileName, "Golem", StringComparison.Ordinal)
                    || string.Equals(fileName, "Golem.Play", StringComparison.Ordinal)
                    || fileName.EndsWith(".sh", StringComparison.OrdinalIgnoreCase)
                    || SyncPathHelper.IsElfBinary(tmpDest);
                if (shouldBeExecutable)
                {
                    try
                    {
                        File.SetUnixFileMode(tmpDest,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    }
                    catch
                    {
                    }
                }
                File.Move(tmpDest, destPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpDest)) File.Delete(tmpDest); } catch { }
                throw;
            }
        }
    }

    private static void SpawnDetachedSwapper(string payloadDir, string appDir, string stageDir, string? explicitDataDir)
    {
        int pid = Environment.ProcessId;
        if (OperatingSystem.IsWindows())
        {
            string scriptPath = Path.Combine(stageDir, "apply_update.ps1");
            string dataArgBlock = !string.IsNullOrWhiteSpace(explicitDataDir)
                ? $"$argList += '--data-dir'; $argList += '{EscapePsSingleQuoted(explicitDataDir)}'"
                : "";

            string psContent = $@"param()
$ErrorActionPreference = 'SilentlyContinue'
$TargetPid = {pid}
$SrcDir = '{EscapePsSingleQuoted(payloadDir)}'
$AppDir = '{EscapePsSingleQuoted(appDir)}'
$StageDir = '{EscapePsSingleQuoted(stageDir)}'

for ($i = 0; $i -lt 20; $i++) {{
    $p = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue
    if (-not $p) {{ break }}
    Start-Sleep -Milliseconds 250
}}
if (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue) {{
    Stop-Process -Id $TargetPid -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}}
Start-Sleep -Milliseconds 300

for ($attempt = 0; $attempt -lt 6; $attempt++) {{
    try {{
        Get-ChildItem -Path $SrcDir -Force | ForEach-Object {{
            Copy-Item -Path $_.FullName -Destination $AppDir -Recurse -Force -ErrorAction Stop
        }}
        break
    }} catch {{
        Start-Sleep -Milliseconds 500
    }}
}}

$exe = Join-Path $AppDir 'Golem.exe'
if (-not (Test-Path $exe)) {{ $exe = Join-Path $AppDir 'Golem.Play.exe' }}
$argList = @('--post-update')
{dataArgBlock}
if (Test-Path $exe) {{
    Start-Process -FilePath $exe -ArgumentList $argList -WorkingDirectory $AppDir
}}
Start-Sleep -Milliseconds 300
Remove-Item -Path $StageDir -Recurse -Force -ErrorAction SilentlyContinue
";
            File.WriteAllText(scriptPath, psContent, Encoding.UTF8);

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath()
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            Process.Start(psi);
            return;
        }

        // Linux / SteamOS self-swapper (LF-only)
        string shPath = Path.Combine(stageDir, "apply_update.sh");
        string escapedDataArg = !string.IsNullOrWhiteSpace(explicitDataDir)
            ? $" --data-dir '{EscapeShSingleQuoted(explicitDataDir)}'"
            : "";

        string shContent = string.Join("\n", new[]
        {
            "#!/usr/bin/env bash",
            "set +e",
            $"TARGET_PID={pid}",
            $"SRC_DIR='{EscapeShSingleQuoted(payloadDir)}'",
            $"APP_DIR='{EscapeShSingleQuoted(appDir)}'",
            $"STAGE_DIR='{EscapeShSingleQuoted(stageDir)}'",
            "for i in $(seq 1 60); do",
            "  if ! kill -0 \"$TARGET_PID\" 2>/dev/null; then break; fi",
            "  sleep 0.25",
            "done",
            "sleep 0.4",
            "cp -a \"$SRC_DIR/.\" \"$APP_DIR/\"",
            "chmod +x \"$APP_DIR/Golem\" \"$APP_DIR/Golem.Play\" \"$APP_DIR/install_golem.sh\" \"$APP_DIR/install_golem_play.sh\" 2>/dev/null || true",
            "if [ -f \"$APP_DIR/launch_golem.sh\" ]; then",
            "  chmod +x \"$APP_DIR/launch_golem.sh\" 2>/dev/null || true",
            "  LAUNCH_CMD=\"$APP_DIR/launch_golem.sh\"",
            "elif [ -f \"$APP_DIR/launch_golem_play.sh\" ]; then",
            "  chmod +x \"$APP_DIR/launch_golem_play.sh\" 2>/dev/null || true",
            "  LAUNCH_CMD=\"$APP_DIR/launch_golem_play.sh\"",
            "elif [ -f \"$APP_DIR/Golem\" ]; then",
            "  LAUNCH_CMD=\"$APP_DIR/Golem\"",
            "else",
            "  LAUNCH_CMD=\"$APP_DIR/Golem.Play\"",
            "fi",
            "rm -rf \"$STAGE_DIR\" 2>/dev/null || true",
            $"nohup \"$LAUNCH_CMD\" --post-update{escapedDataArg} >/dev/null 2>&1 &",
            ""
        });
        File.WriteAllText(shPath, shContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        try
        {
            File.SetUnixFileMode(shPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch
        {
        }

        var shPsi = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath()
        };
        shPsi.ArgumentList.Add("-c");
        shPsi.ArgumentList.Add($"nohup '{EscapeShSingleQuoted(shPath)}' >/dev/null 2>&1 &");
        Process.Start(shPsi);
    }

    public static bool IsNewerBuild(PlayUpdateManifest candidate, LocalBuildInfo current)
    {
        if (string.IsNullOrWhiteSpace(candidate.BuildId)) return false;

        if (!string.IsNullOrWhiteSpace(candidate.Version) && !string.IsNullOrWhiteSpace(current.Version))
        {
            int verCmp = PortVersionService.CompareVersions(candidate.Version, current.Version);
            if (verCmp < 0)
            {
                return false;
            }
            if (verCmp > 0)
            {
                return true;
            }
        }

        if (string.Equals(candidate.BuildId, current.BuildId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (DateTimeOffset.TryParse(candidate.BuildUtc, out DateTimeOffset candTime)
            && DateTimeOffset.TryParse(current.BuildUtc, out DateTimeOffset curTime))
        {
            return candTime > curTime;
        }

        return true;
    }

    private static DateTimeOffset ParseUtcOrMin(string raw)
        => DateTimeOffset.TryParse(raw, out var dto) ? dto : DateTimeOffset.MinValue;

    private static bool IsRedirectStatus(HttpStatusCode code)
        => code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static string EscapePsSingleQuoted(string value) => value.Replace("'", "''");
    private static string EscapeShSingleQuoted(string value) => value.Replace("'", "'\"'\"'");

    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1024.0 * 1024.0)
        {
            return $"{bytesPerSec / (1024.0 * 1024.0):0.0} MB/s";
        }
        if (bytesPerSec >= 1024.0)
        {
            return $"{bytesPerSec / 1024.0:0} KB/s";
        }
        return $"{bytesPerSec:0} B/s";
    }

    public void Dispose()
    {
        _apiHttp.Dispose();
        _plainHttp.Dispose();
        _noRedirectAuthHttp.Dispose();
        _rangeHttp.Dispose();
    }
}
