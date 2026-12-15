using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Golem.Sync;

public sealed class GolemSyncClient : IDisposable
{
    private readonly HttpClient _http;

    public string? AuthToken { get; set; }

    public GolemSyncClient()
    {
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
    }

    private void ApplyAuth(HttpRequestMessage req, string? authTokenOverride = null)
    {
        string? token = !string.IsNullOrWhiteSpace(authTokenOverride) ? authTokenOverride : AuthToken;
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.TryAddWithoutValidation("X-Golem-Pair-Token", token.Trim());
        }
    }

    private static string BuildBaseUrl(string host, int port)
    {
        string trimmed = host.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.TrimEnd('/');
        }
        return $"http://{trimmed}:{port}";
    }

    public async Task<PeerAnnouncement?> ProbePeerAsync(string host, int port, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
        string url = $"{BuildBaseUrl(host, port)}/api/info";
        using HttpResponseMessage resp = await _http.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using Stream stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        PeerAnnouncement? info = await JsonSerializer.DeserializeAsync<PeerAnnouncement>(stream, GolemSyncDefaults.JsonOptions, timeoutCts.Token).ConfigureAwait(false);
        if (info is not null && string.IsNullOrWhiteSpace(info.HostIp))
        {
            info.HostIp = host;
        }
        return info;
    }

    public async Task<List<InstalledGameState>> GetRemoteGamesAsync(string host, int port, CancellationToken ct = default, string? authToken = null)
    {
        string url = $"{BuildBaseUrl(host, port)}/api/games";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req, authToken);
        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<List<InstalledGameState>>(stream, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false) ?? [];
    }

    public async Task<ReleaseFileIndex?> GetRemoteGameFileIndexAsync(
        string host,
        int port,
        string gameId,
        CancellationToken ct = default,
        string? authToken = null)
    {
        (ReleaseFileIndex? index, _) = await GetRemoteGameFileIndexDetailedAsync(host, port, gameId, ct, authToken).ConfigureAwait(false);
        return index;
    }

    public async Task<(ReleaseFileIndex? Index, string Reason)> GetRemoteGameFileIndexDetailedAsync(
        string host,
        int port,
        string gameId,
        CancellationToken ct = default,
        string? authToken = null)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return (null, "empty_game_id");
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));
            string url = $"{BuildBaseUrl(host, port)}/api/games/{Uri.EscapeDataString(gameId)}/file-index";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuth(req, authToken);
            using HttpResponseMessage resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string reason = resp.StatusCode == HttpStatusCode.NotFound
                    ? "not_installed_or_old_play (HTTP 404)"
                    : $"http_{(int)resp.StatusCode}";
                return (null, reason);
            }
            await using Stream stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            ReleaseFileIndex? idx = await JsonSerializer.DeserializeAsync<ReleaseFileIndex>(stream, GolemSyncDefaults.JsonOptions, timeoutCts.Token).ConfigureAwait(false);
            return idx is { Files.Count: > 0 } ? (idx, "ok") : (null, "empty_index");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (null, "timeout");
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    public async Task<(bool Exists, string Sha256, long SizeBytes)> CheckRomExistsAsync(
        string host,
        int port,
        string romPath,
        string platform,
        string? gameId = null,
        string? precomputedSha256 = null,
        CancellationToken ct = default,
        string? authToken = null)
    {
        if (!File.Exists(romPath))
            throw new FileNotFoundException("ROM file not found.", romPath);

        string fileName = Path.GetFileName(romPath);
        long size = new FileInfo(romPath).Length;
        string sha256 = !string.IsNullOrWhiteSpace(precomputedSha256)
            ? precomputedSha256
            : await SyncPathHelper.ComputeSha256Async(romPath, ct).ConfigureAwait(false);

        string checkUrl = $"{BuildBaseUrl(host, port)}/api/roms/check";
        var checkReq = new RomCheckRequest
        {
            GameId = gameId ?? "",
            Platform = platform,
            FileName = fileName,
            Sha256 = sha256,
            SizeBytes = size
        };
        using var checkHttpReq = new HttpRequestMessage(HttpMethod.Post, checkUrl);
        ApplyAuth(checkHttpReq, authToken);
        checkHttpReq.Content = new StringContent(JsonSerializer.Serialize(checkReq, GolemSyncDefaults.JsonOptions), Encoding.UTF8, "application/json");
        using HttpResponseMessage checkResp = await _http.SendAsync(checkHttpReq, ct).ConfigureAwait(false);
        checkResp.EnsureSuccessStatusCode();
        await using Stream cs = await checkResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        RomCheckResponse? result = await JsonSerializer.DeserializeAsync<RomCheckResponse>(cs, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
        return (result?.Exists == true, sha256, size);
    }

    public async Task<(bool SkippedAlreadyExists, RomVaultEntry? Uploaded)> PushRomAsync(
        string host,
        int port,
        string romPath,
        string platform,
        IProgress<TransferProgress>? progress = null,
        string? gameId = null,
        CancellationToken ct = default,
        string? authToken = null,
        string? precomputedSha256 = null,
        bool skipExistsCheck = false,
        TransferPauseGate? pauseGate = null)
    {
        if (!File.Exists(romPath))
            throw new FileNotFoundException("ROM file not found.", romPath);

        string fileName = Path.GetFileName(romPath);
        long size = new FileInfo(romPath).Length;
        string sha256;
        if (!string.IsNullOrWhiteSpace(precomputedSha256))
        {
            sha256 = precomputedSha256;
        }
        else
        {
            progress?.Report(new TransferProgress { Operation = "Hashing ROM", FileName = fileName, BytesTransferred = 0, TotalBytes = size });
            sha256 = await SyncPathHelper.ComputeSha256Async(romPath, ct).ConfigureAwait(false);
        }

        if (!skipExistsCheck)
        {
            (bool exists, _, _) = await CheckRomExistsAsync(host, port, romPath, platform, gameId, sha256, ct, authToken).ConfigureAwait(false);
            if (exists)
            {
                progress?.Report(new TransferProgress { Operation = "ROM already on handheld", FileName = fileName, BytesTransferred = size, TotalBytes = size });
                return (true, null);
            }
        }

        string pushUrl = $"{BuildBaseUrl(host, port)}/api/roms";
        using var req = new HttpRequestMessage(HttpMethod.Post, pushUrl);
        ApplyAuth(req, authToken);
        req.Headers.Add("X-Golem-Filename", WebUtility.UrlEncode(fileName));
        req.Headers.Add("X-Golem-Sha256", sha256);
        req.Headers.Add("X-Golem-Platform", platform);
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            req.Headers.Add("X-Golem-Game-Id", gameId);
        }

        await using var fs = new FileStream(romPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 256, useAsync: true);
        req.Content = new ProgressStreamContent(fs, "Uploading ROM", fileName, size, progress, pauseGate, ct);

        using HttpResponseMessage pushResp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        pushResp.EnsureSuccessStatusCode();
        await using Stream rs = await pushResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        RomVaultEntry? uploaded = await JsonSerializer.DeserializeAsync<RomVaultEntry>(rs, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
        return (false, uploaded);
    }

    public async Task<ReleaseManifest?> PushReleaseAsync(
        string host,
        int port,
        string rcZipPath,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default,
        string? authToken = null,
        TransferPauseGate? pauseGate = null)
    {
        string fileName = Path.GetFileName(rcZipPath);
        long size = new FileInfo(rcZipPath).Length;
        string url = $"{BuildBaseUrl(host, port)}/api/releases";

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        ApplyAuth(req, authToken);
        await using var fs = new FileStream(rcZipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 128, useAsync: true);
        req.Content = new ProgressStreamContent(fs, "Uploading RC Build", fileName, size, progress, pauseGate, ct);

        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string errBody = "";
            try
            {
                errBody = (await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
                if (errBody.Length > 400) errBody = errBody[..400];
            }
            catch
            {
            }
            string detail = string.IsNullOrWhiteSpace(errBody)
                ? $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})"
                : $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}): {errBody}";
            throw new HttpRequestException(detail, null, resp.StatusCode);
        }
        await using Stream rs = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<ReleaseManifest>(rs, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
    }

    public async Task PushAppUpdatePackageAsync(
        string host,
        int port,
        string packagePath,
        string rid,
        string requestId,
        string? expectedSha256 = null,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default,
        string? authToken = null,
        TransferPauseGate? pauseGate = null)
    {
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("Update package not found.", packagePath);

        string fileName = Path.GetFileName(packagePath);
        long size = new FileInfo(packagePath).Length;
        string url = $"{BuildBaseUrl(host, port)}/api/app-update/package";

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        ApplyAuth(req, authToken);
        req.Headers.Add("X-Golem-FileName", WebUtility.UrlEncode(fileName));
        req.Headers.Add("X-Golem-Rid", rid);
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            req.Headers.Add("X-Golem-Request-Id", requestId);
        }
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            req.Headers.Add("X-Golem-Sha256", expectedSha256.Trim());
        }

        await using var fs = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 128, useAsync: true);
        req.Content = new ProgressStreamContent(fs, "Sending Golem Update", fileName, size, progress, pauseGate, ct);

        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<SaveSyncResponse?> PushSavesAsync(
        string host,
        int port,
        string gameId,
        string saveZipPath,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default,
        string? authToken = null,
        bool forceOverwrite = false)
    {
        string fileName = Path.GetFileName(saveZipPath);
        long size = new FileInfo(saveZipPath).Length;
        string url = $"{BuildBaseUrl(host, port)}/api/saves/{Uri.EscapeDataString(gameId)}{(forceOverwrite ? "?force=1" : "")}";

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        ApplyAuth(req, authToken);
        await using var fs = new FileStream(saveZipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
        req.Content = new ProgressStreamContent(fs, "Syncing Saves", fileName, size, progress);

        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using Stream rs = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<SaveSyncResponse>(rs, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
    }

    public async Task<string> PullSavesAsync(
        string host,
        int port,
        string gameId,
        string destZipPath,
        CancellationToken ct = default,
        string? authToken = null)
    {
        string url = $"{BuildBaseUrl(host, port)}/api/saves/{Uri.EscapeDataString(gameId)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req, authToken);
        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        string? parent = Path.GetDirectoryName(destZipPath);
        if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);

        await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fs = new FileStream(destZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        await src.CopyToAsync(fs, ct).ConfigureAwait(false);
        return destZipPath;
    }

    public async Task<string> PullBugBundleAsync(
        string host,
        int port,
        string gameId,
        string fileName,
        string destZipPath,
        CancellationToken ct = default,
        string? authToken = null)
    {
        string url = $"{BuildBaseUrl(host, port)}/api/bug-bundles/{Uri.EscapeDataString(gameId)}/{Uri.EscapeDataString(fileName)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req, authToken);
        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        string? parent = Path.GetDirectoryName(destZipPath);
        if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);

        await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fs = new FileStream(destZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        await src.CopyToAsync(fs, ct).ConfigureAwait(false);
        return destZipPath;
    }

    public async Task<List<CatalogGameItem>> GetBuildCatalogAsync(string host, int port, CancellationToken ct = default, string? authToken = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        string url = $"{BuildBaseUrl(host, port)}/api/catalog";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req, authToken);
        using HttpResponseMessage resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using Stream stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<List<CatalogGameItem>>(stream, GolemSyncDefaults.JsonOptions, timeoutCts.Token).ConfigureAwait(false) ?? [];
    }

    public async Task<(byte[] Bytes, string Ext)?> DownloadArtworkAsync(string host, int port, string gameId, string kind, CancellationToken ct = default, string? authToken = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        string url = $"{BuildBaseUrl(host, port)}/api/artwork/{Uri.EscapeDataString(gameId)}/{Uri.EscapeDataString(kind)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req, authToken);
        using HttpResponseMessage resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        string? mediaType = resp.Content.Headers.ContentType?.MediaType;
        string ext = mediaType switch
        {
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            _ => ".png"
        };
        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
        return bytes.Length > 0 ? (bytes, ext) : null;
    }

    public async Task<string> DownloadRcZipAsync(
        string host,
        int port,
        string gameId,
        string destZipPath,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default,
        string? authToken = null,
        ReleaseFileIndex? baseFileIndex = null,
        TransferPauseGate? pauseGate = null)
    {
        string url = $"{BuildBaseUrl(host, port)}/api/download/rc/{Uri.EscapeDataString(gameId)}";

        async Task<HttpResponseMessage> SendRcRequestAsync(bool usePost)
        {
            using var req = new HttpRequestMessage(usePost ? HttpMethod.Post : HttpMethod.Get, url);
            ApplyAuth(req, authToken);
            if (usePost && baseFileIndex is not null)
            {
                string json = JsonSerializer.Serialize(baseFileIndex, GolemSyncDefaults.CompactJsonOptions);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }

        bool tryDeltaPost = baseFileIndex is { Files.Count: > 0 };
        HttpResponseMessage resp = await SendRcRequestAsync(tryDeltaPost).ConfigureAwait(false);
        try
        {
            if (tryDeltaPost && (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.MethodNotAllowed))
            {
                resp.Dispose();
                resp = await SendRcRequestAsync(usePost: false).ConfigureAwait(false);
            }

            resp.EnsureSuccessStatusCode();

            long total = resp.Content.Headers.ContentLength ?? 0;
            string? parent = Path.GetDirectoryName(destZipPath);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);

            await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var fs = new FileStream(destZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, useAsync: true);
            await CopyWithProgressAsync(src, fs, total, "Downloading RC Build", $"{gameId}.zip", progress, ct, pauseGate).ConfigureAwait(false);
            return destZipPath;
        }
        finally
        {
            resp.Dispose();
        }
    }

    public async Task<(string FilePath, string FileName, string Platform, string? Sha256)> DownloadRomAsync(
        string host,
        int port,
        string gameId,
        string destDir,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default,
        string? authToken = null,
        TransferPauseGate? pauseGate = null)
    {
        string url = $"{BuildBaseUrl(host, port)}/api/download/rom/{Uri.EscapeDataString(gameId)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req, authToken);
        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        string fileName = WebUtility.UrlDecode(resp.Headers.TryGetValues("X-Golem-Filename", out var fVals) ? fVals.FirstOrDefault() ?? $"{gameId}.bin" : $"{gameId}.bin");
        string platform = resp.Headers.TryGetValues("X-Golem-Platform", out var pVals) ? pVals.FirstOrDefault() ?? "other" : "other";
        string? sha = resp.Headers.TryGetValues("X-Golem-Sha256", out var sVals) ? sVals.FirstOrDefault() : null;
        long total = resp.Content.Headers.ContentLength ?? 0;

        Directory.CreateDirectory(destDir);
        string destPath = Path.Combine(destDir, SyncPathHelper.SanitizeSegment(fileName, $"{gameId}.bin"));

        await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 256, useAsync: true);
        await CopyWithProgressAsync(src, fs, total, "Downloading ROM", fileName, progress, ct, pauseGate).ConfigureAwait(false);
        return (destPath, fileName, platform, sha);
    }

    private static async Task CopyWithProgressAsync(
        Stream src,
        Stream dst,
        long totalBytes,
        string operation,
        string fileName,
        IProgress<TransferProgress>? progress,
        CancellationToken ct,
        TransferPauseGate? pauseGate = null)
    {
        byte[] buffer = new byte[128 * 1024];
        long done = 0;
        int read;
        while (true)
        {
            if (pauseGate is not null)
            {
                await pauseGate.WaitIfPausedAsync(ct).ConfigureAwait(false);
            }
            read = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            done += read;
            progress?.Report(new TransferProgress
            {
                Operation = operation,
                FileName = fileName,
                BytesTransferred = done,
                TotalBytes = totalBytes
            });
        }
        await dst.FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task<BugBundleUploadResult?> SendBugBundleAsync(
        string host,
        int port,
        string gameId,
        string gameTitle,
        string zipPath,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default,
        string? authToken = null)
    {
        string fileName = Path.GetFileName(zipPath);
        long size = new FileInfo(zipPath).Length;
        string url = $"{BuildBaseUrl(host, port)}/api/bug-bundles";

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        ApplyAuth(req, authToken);
        req.Headers.Add("X-Golem-Game-Id", gameId);
        req.Headers.Add("X-Golem-Game-Title", WebUtility.UrlEncode(gameTitle));
        req.Headers.Add("X-Golem-FileName", WebUtility.UrlEncode(fileName));

        await using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
        req.Content = new ProgressStreamContent(fs, "Sending Bug Bundle", fileName, size, progress);

        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using Stream rs = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<BugBundleUploadResult>(rs, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
    }

    public async Task PushCatalogAsync(string host, int port, CatalogPushEnvelope envelope, CancellationToken ct = default, string? authToken = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        string url = $"{BuildBaseUrl(host, port)}/api/catalog-push";
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        ApplyAuth(req, authToken);
        req.Content = new StringContent(JsonSerializer.Serialize(envelope, GolemSyncDefaults.CompactJsonOptions), Encoding.UTF8, "application/json");
        using HttpResponseMessage resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task PushArtworkAsync(string host, int port, string gameId, string kind, string filePath, CancellationToken ct = default, string? authToken = null)
    {
        if (!File.Exists(filePath)) return;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        string url = $"{BuildBaseUrl(host, port)}/api/artwork/{Uri.EscapeDataString(gameId)}/{Uri.EscapeDataString(kind)}";
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
        string mediaType = ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "image/png"
        };

        byte[] bytes = await File.ReadAllBytesAsync(filePath, timeoutCts.Token).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        ApplyAuth(req, authToken);
        req.Headers.Add("X-Golem-Ext", ext);
        req.Content = new ByteArrayContent(bytes);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        using HttpResponseMessage resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<List<HandheldPendingRequest>> GetPendingRequestsAsync(string host, int port, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
        string url = $"{BuildBaseUrl(host, port)}/api/pending-requests";
        using HttpResponseMessage resp = await _http.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using Stream stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<List<HandheldPendingRequest>>(stream, GolemSyncDefaults.JsonOptions, timeoutCts.Token).ConfigureAwait(false) ?? [];
    }

    public async Task SendTransferStatusAsync(string host, int port, HandheldTransferStatusUpdate update, CancellationToken ct = default, string? authToken = null)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            string url = $"{BuildBaseUrl(host, port)}/api/transfer-status";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            ApplyAuth(req, authToken);
            req.Content = new StringContent(JsonSerializer.Serialize(update, GolemSyncDefaults.CompactJsonOptions), Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async Task<PairConfirmResponse> PairWithBuildAsync(string host, int port, PairConfirmRequest request, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        string url = $"{BuildBaseUrl(host, port)}/api/pair";
        using var content = new StringContent(JsonSerializer.Serialize(request, GolemSyncDefaults.JsonOptions), Encoding.UTF8, "application/json");
        using HttpResponseMessage resp = await _http.PostAsync(url, content, timeoutCts.Token).ConfigureAwait(false);
        string json = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                PairConfirmResponse? parsed = JsonSerializer.Deserialize<PairConfirmResponse>(json, GolemSyncDefaults.JsonOptions);
                if (parsed is not null) return parsed;
            }
            catch
            {
            }
        }
        resp.EnsureSuccessStatusCode();
        return new PairConfirmResponse { Success = false, Message = "Empty pairing response." };
    }

    public async Task<DeviceLinkResponse> LinkPlayDeviceAsync(string host, int port, DeviceLinkRequest request, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        string url = $"{BuildBaseUrl(host, port)}/api/pair-complete";
        using var content = new StringContent(JsonSerializer.Serialize(request, GolemSyncDefaults.JsonOptions), Encoding.UTF8, "application/json");
        using HttpResponseMessage resp = await _http.PostAsync(url, content, timeoutCts.Token).ConfigureAwait(false);
        string json = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                DeviceLinkResponse? parsed = JsonSerializer.Deserialize<DeviceLinkResponse>(json, GolemSyncDefaults.JsonOptions);
                if (parsed is not null) return parsed;
            }
            catch
            {
            }
        }
        resp.EnsureSuccessStatusCode();
        return new DeviceLinkResponse { Success = false, Message = "Empty device link response." };
    }

    public async Task SendPairResultAsync(string host, int port, PairConfirmResponse response, CancellationToken ct = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
            string url = $"{BuildBaseUrl(host, port)}/api/pair-result";
            using var content = new StringContent(JsonSerializer.Serialize(response, GolemSyncDefaults.CompactJsonOptions), Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _http.PostAsync(url, content, timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed class ProgressStreamContent : HttpContent
    {
        private readonly Stream _source;
        private readonly string _operation;
        private readonly string _fileName;
        private readonly long _totalBytes;
        private readonly IProgress<TransferProgress>? _progress;
        private readonly TransferPauseGate? _pauseGate;
        private readonly CancellationToken _ct;

        public ProgressStreamContent(
            Stream source,
            string operation,
            string fileName,
            long totalBytes,
            IProgress<TransferProgress>? progress,
            TransferPauseGate? pauseGate = null,
            CancellationToken ct = default)
        {
            _source = source;
            _operation = operation;
            _fileName = fileName;
            _totalBytes = totalBytes;
            _progress = progress;
            _pauseGate = pauseGate;
            _ct = ct;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            Headers.ContentLength = totalBytes;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, _ct);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            using var linkedCts = _ct.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ct)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            CancellationToken effectiveCt = linkedCts.Token;

            byte[] buffer = new byte[128 * 1024];
            long sent = 0;
            while (true)
            {
                if (_pauseGate is not null)
                {
                    await _pauseGate.WaitIfPausedAsync(effectiveCt).ConfigureAwait(false);
                }
                int read = await _source.ReadAsync(buffer, effectiveCt).ConfigureAwait(false);
                if (read <= 0) break;
                await stream.WriteAsync(buffer.AsMemory(0, read), effectiveCt).ConfigureAwait(false);
                sent += read;
                _progress?.Report(new TransferProgress
                {
                    Operation = _operation,
                    FileName = _fileName,
                    BytesTransferred = sent,
                    TotalBytes = _totalBytes
                });
            }
            await stream.FlushAsync(effectiveCt).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _totalBytes;
            return true;
        }
    }
}
