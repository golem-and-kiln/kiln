using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Golem.Sync;

public sealed record SaveLocationInfo(string MemcardDir, string StagingDir, string BackupDir, string RevisionStatePath, string GameTitle, string Platform);

public sealed record BugBundleReceiveRequest(string GameId, string GameTitle, string FileName, Stream Body);

public sealed class GolemSyncServer : IAsyncDisposable, IDisposable
{
    private readonly string _role;
    private readonly int _port;
    private int _boundPort;
    private readonly Func<PeerAnnouncement> _infoFactory;
    private readonly HandheldStorageManager? _playStorage;
    private readonly Func<string, SaveLocationInfo?>? _buildSaveResolver;
    private readonly Func<BugBundleReceiveRequest, CancellationToken, Task<BugBundleUploadResult>>? _buildBugHandler;
    private readonly Func<List<CatalogGameItem>>? _buildCatalogProvider;
    private readonly Func<string, string, string?>? _buildArtworkResolver;
    private readonly Func<string, CancellationToken, Task<string?>>? _buildRcZipProvider;
    private readonly Func<string, ReleaseFileIndex?, CancellationToken, Task<string?>>? _buildRcDeltaZipProvider;
    private readonly Func<string, (string Path, string FileName, string Platform, string Sha256)?>? _buildRomResolver;
    private readonly Func<PlayUpdateManifest?>? _buildPlayUpdateManifestProvider;
    private readonly Func<string, string?>? _buildPlayUpdatePackageResolver;
    private readonly Func<bool, PlayUpdateManifest?>? _buildPlayUpdateManifestResolver;
    private readonly Func<string, bool, string?>? _buildPlayUpdatePackageResolverEx;
    private readonly Func<HttpContext, bool>? _authValidator;
    private readonly Func<PairConfirmRequest, PairConfirmResponse>? _buildPairHandler;
    private readonly Func<DeviceLinkRequest, DeviceLinkResponse>? _playLinkHandler;
    private sealed record ActiveTransferEntry(
        string? AuthToken,
        string RemoteIp,
        CancellationTokenSource Cts,
        HttpContext HttpContext);

    private readonly ConcurrentDictionary<Guid, ActiveTransferEntry> _activeTransfers = new();
    private WebApplication? _app;
    private bool _disposed;

    public int ListenPort => _boundPort > 0 ? _boundPort : _port;
    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }
    public TransferPauseGate? IncomingDownloadPauseGate { get; set; }

    public event Action<string>? ActivityLog;
    public event Action? LibraryChanged;
    public event Action<SaveSyncResponse>? SaveSynced;
    public event Action<BugBundleUploadResult>? BugBundleReceived;
    public event Action<CatalogPushEnvelope>? CatalogPushed;
    public event Action<string, string>? ArtworkReceived;
    public event Action<HandheldTransferStatusUpdate>? TransferStatusReceived;
    public event Action<PairConfirmResponse>? PairResultReceived;
    public event Action<ReleaseManifest>? ReleaseReceived;
    public event Action<string>? RcBundleDownloaded;
    public event Action<string, string>? AppUpdatePackageReceived;
    public Func<List<HandheldPendingRequest>>? PendingRequestsProvider { get; set; }

    public static GolemSyncServer CreatePlayServer(
        int port,
        Func<PeerAnnouncement> infoFactory,
        HandheldStorageManager playStorage,
        Func<HttpContext, bool>? authValidator = null,
        Func<DeviceLinkRequest, DeviceLinkResponse>? playLinkHandler = null)
        => new("play", port, infoFactory, playStorage, null, null, null, null, null, null, null, null, authValidator, null, playLinkHandler);

    public static GolemSyncServer CreateBuildServer(
        int port,
        Func<PeerAnnouncement> infoFactory,
        Func<string, SaveLocationInfo?> buildSaveResolver,
        Func<BugBundleReceiveRequest, CancellationToken, Task<BugBundleUploadResult>> buildBugHandler,
        Func<List<CatalogGameItem>>? buildCatalogProvider = null,
        Func<string, string, string?>? buildArtworkResolver = null,
        Func<string, CancellationToken, Task<string?>>? buildRcZipProvider = null,
        Func<string, (string Path, string FileName, string Platform, string Sha256)?>? buildRomResolver = null,
        Func<PlayUpdateManifest?>? buildPlayUpdateManifestProvider = null,
        Func<string, string?>? buildPlayUpdatePackageResolver = null,
        Func<HttpContext, bool>? authValidator = null,
        Func<PairConfirmRequest, PairConfirmResponse>? buildPairHandler = null,
        Func<string, ReleaseFileIndex?, CancellationToken, Task<string?>>? buildRcDeltaZipProvider = null,
        Func<bool, PlayUpdateManifest?>? buildPlayUpdateManifestResolver = null,
        Func<string, bool, string?>? buildPlayUpdatePackageResolverEx = null)
        => new("build", port, infoFactory, null, buildSaveResolver, buildBugHandler, buildCatalogProvider, buildArtworkResolver, buildRcZipProvider, buildRomResolver, buildPlayUpdateManifestProvider, buildPlayUpdatePackageResolver, authValidator, buildPairHandler, null, buildRcDeltaZipProvider, buildPlayUpdateManifestResolver, buildPlayUpdatePackageResolverEx);

    private GolemSyncServer(
        string role,
        int port,
        Func<PeerAnnouncement> infoFactory,
        HandheldStorageManager? playStorage,
        Func<string, SaveLocationInfo?>? buildSaveResolver,
        Func<BugBundleReceiveRequest, CancellationToken, Task<BugBundleUploadResult>>? buildBugHandler,
        Func<List<CatalogGameItem>>? buildCatalogProvider,
        Func<string, string, string?>? buildArtworkResolver,
        Func<string, CancellationToken, Task<string?>>? buildRcZipProvider,
        Func<string, (string Path, string FileName, string Platform, string Sha256)?>? buildRomResolver,
        Func<PlayUpdateManifest?>? buildPlayUpdateManifestProvider,
        Func<string, string?>? buildPlayUpdatePackageResolver,
        Func<HttpContext, bool>? authValidator,
        Func<PairConfirmRequest, PairConfirmResponse>? buildPairHandler,
        Func<DeviceLinkRequest, DeviceLinkResponse>? playLinkHandler,
        Func<string, ReleaseFileIndex?, CancellationToken, Task<string?>>? buildRcDeltaZipProvider = null,
        Func<bool, PlayUpdateManifest?>? buildPlayUpdateManifestResolver = null,
        Func<string, bool, string?>? buildPlayUpdatePackageResolverEx = null)
    {
        _role = role;
        _port = port;
        _boundPort = port;
        _infoFactory = infoFactory;
        _playStorage = playStorage;
        _buildSaveResolver = buildSaveResolver;
        _buildBugHandler = buildBugHandler;
        _buildCatalogProvider = buildCatalogProvider;
        _buildArtworkResolver = buildArtworkResolver;
        _buildRcZipProvider = buildRcZipProvider;
        _buildRcDeltaZipProvider = buildRcDeltaZipProvider;
        _buildRomResolver = buildRomResolver;
        _buildPlayUpdateManifestProvider = buildPlayUpdateManifestProvider;
        _buildPlayUpdatePackageResolver = buildPlayUpdatePackageResolver;
        _buildPlayUpdateManifestResolver = buildPlayUpdateManifestResolver;
        _buildPlayUpdatePackageResolverEx = buildPlayUpdatePackageResolverEx;
        _authValidator = authValidator;
        _buildPairHandler = buildPairHandler;
        _playLinkHandler = playLinkHandler;
    }

    private bool IsAuthorized(HttpContext ctx)
        => _authValidator is null || _authValidator(ctx);

    private static string NormalizeRemoteIp(IPAddress? addr)
    {
        if (addr is null) return "";
        return (addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr).ToString();
    }

    private (Guid TransferId, CancellationToken Token) RegisterActiveTransfer(HttpContext ctx, CancellationToken requestCt)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        var id = Guid.NewGuid();
        string? token = ctx.Request.Headers["X-Golem-Pair-Token"].FirstOrDefault();
        string remoteIp = NormalizeRemoteIp(ctx.Connection.RemoteIpAddress);
        _activeTransfers[id] = new ActiveTransferEntry(token, remoteIp, linked, ctx);
        return (id, linked.Token);
    }

    private void UnregisterActiveTransfer(Guid transferId)
    {
        if (_activeTransfers.TryRemove(transferId, out ActiveTransferEntry? entry))
        {
            try { entry.Cts.Dispose(); } catch { }
        }
    }

    public int AbortTransfersForClient(string? authToken, string? remoteIp)
    {
        string cleanToken = (authToken ?? "").Trim();
        string cleanIp = (remoteIp ?? "").Trim();
        if (string.IsNullOrEmpty(cleanToken) && string.IsNullOrEmpty(cleanIp)) return 0;

        int aborted = 0;
        foreach (KeyValuePair<Guid, ActiveTransferEntry> kv in _activeTransfers)
        {
            ActiveTransferEntry entry = kv.Value;
            bool matchToken = !string.IsNullOrEmpty(cleanToken)
                && string.Equals(entry.AuthToken, cleanToken, StringComparison.OrdinalIgnoreCase);
            bool matchIp = !string.IsNullOrEmpty(cleanIp)
                && string.Equals(entry.RemoteIp, cleanIp, StringComparison.OrdinalIgnoreCase);
            if (!matchToken && !matchIp) continue;

            aborted++;
            try { entry.Cts.Cancel(); } catch { }
            try { entry.HttpContext.Abort(); } catch { }
        }
        return aborted;
    }

    public int AbortAllActiveTransfers()
    {
        int aborted = 0;
        foreach (KeyValuePair<Guid, ActiveTransferEntry> kv in _activeTransfers)
        {
            aborted++;
            try { kv.Value.Cts.Cancel(); } catch { }
            try { kv.Value.HttpContext.Abort(); } catch { }
        }
        return aborted;
    }

    private static IResult UnauthorizedPairResult()
        => Results.Json(
            new { error = "Linking required. Press Link Catalog Now on Golem and link it from Kiln." },
            GolemSyncDefaults.JsonOptions,
            statusCode: StatusCodes.Status401Unauthorized);

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (IsRunning || _disposed) return;

        Environment.SetEnvironmentVariable("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", "false");

        var candidatePorts = new List<int> { _port, _port, _port, _port, _port };
        if (_role == "play")
        {
            for (int p = _port + 2; p <= _port + 12; p++)
            {
                if (p == GolemSyncDefaults.DefaultBuildPort) continue;
                candidatePorts.Add(p);
            }
        }

        Exception? lastEx = null;
        for (int i = 0; i < candidatePorts.Count; i++)
        {
            if (_disposed || ct.IsCancellationRequested) break;
            int candidatePort = candidatePorts[i];
            WebApplication? app = null;
            try
            {
                WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
                {
                    ContentRootPath = AppContext.BaseDirectory
                });
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(options =>
                {
                    options.Limits.MaxRequestBodySize = null;
                    options.Limits.MinRequestBodyDataRate = null;
                    options.Limits.MinResponseDataRate = null;
                    options.Listen(IPAddress.Any, candidatePort);
                });

                app = builder.Build();
                ConfigureRoutes(app);
                await app.StartAsync(ct).ConfigureAwait(false);
                _app = app;
                _boundPort = candidatePort;
                IsRunning = true;
                LastError = null;
                ActivityLog?.Invoke($"Receiver ready (:{_boundPort})");
                return;
            }
            catch (Exception ex)
            {
                lastEx = ex;
                LastError = ex.Message;
                if (app is not null)
                {
                    try { await app.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (candidatePort == _port && i < 4)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
            }
        }

        LastError = lastEx?.Message ?? $"Failed to bind HTTP listener on port {_port}.";
        ActivityLog?.Invoke($"Receiver failed on :{_port}: {LastError}");
    }

    private void ConfigureRoutes(WebApplication app)
    {
        app.MapGet("/api/info", () =>
        {
            PeerAnnouncement info = _infoFactory();
            info.Protocol = GolemSyncDefaults.ProtocolId;
            info.Role = _role;
            info.HttpPort = ListenPort;
            if (string.IsNullOrWhiteSpace(info.HostIp))
            {
                info.HostIp = LanDiscoveryService.GetPrimaryLocalIp();
            }
            info.Platform = OperatingSystem.IsLinux() ? "linux-x64" : OperatingSystem.IsWindows() ? "win-x64" : "other";
            info.LastSeenUtc = DateTime.UtcNow;
            return Results.Json(info, GolemSyncDefaults.JsonOptions);
        });

        if (_role == "play" && _playStorage is not null)
        {
            ConfigurePlayRoutes(app, _playStorage);
        }
        else if (_role == "build")
        {
            ConfigureBuildRoutes(app);
        }
    }

    private void ConfigurePlayRoutes(WebApplication app, HandheldStorageManager storage)
    {
        app.MapGet("/api/games", (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            List<InstalledGameState> games = storage.GetInstalledGames();
            return Results.Json(games, GolemSyncDefaults.JsonOptions);
        });

        app.MapGet("/api/games/{gameId}/file-index", async (HttpContext ctx, string gameId, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            ReleaseFileIndex? index = await storage.GetInstalledFileIndexAsync(gameId, ct).ConfigureAwait(false);
            if (index is null)
            {
                return Results.NotFound(new { error = $"No installed release found for '{gameId}'." });
            }
            return Results.Json(index, GolemSyncDefaults.JsonOptions);
        });

        app.MapPost("/api/roms/check", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            RomCheckRequest? check = await JsonSerializer.DeserializeAsync<RomCheckRequest>(ctx.Request.Body, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
            if (check is null)
            {
                return Results.BadRequest(new { error = "Invalid JSON payload." });
            }
            RomCheckResponse res = storage.CheckRom(check);
            return Results.Json(res, GolemSyncDefaults.JsonOptions);
        });

        app.MapPost("/api/roms", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            DisableRequestBodyLimit(ctx);
            string fileName = WebUtility.UrlDecode(ctx.Request.Headers["X-Golem-Filename"].FirstOrDefault() ?? "");
            string sha256 = ctx.Request.Headers["X-Golem-Sha256"].FirstOrDefault() ?? "";
            string platform = ctx.Request.Headers["X-Golem-Platform"].FirstOrDefault() ?? "other";
            string gameId = ctx.Request.Headers["X-Golem-Game-Id"].FirstOrDefault() ?? "";

            if (string.IsNullOrWhiteSpace(fileName))
            {
                return Results.BadRequest(new { error = "Missing X-Golem-Filename header." });
            }

            (Guid txId, CancellationToken txCt) = RegisterActiveTransfer(ctx, ct);
            try
            {
                RomVaultEntry entry = await storage.ReceiveRomStreamAsync(ctx.Request.Body, platform, fileName, sha256, gameId, txCt, IncomingDownloadPauseGate).ConfigureAwait(false);
                ActivityLog?.Invoke($"ROM stored: {entry.FileName}");
                LibraryChanged?.Invoke();
                return Results.Json(entry, GolemSyncDefaults.JsonOptions);
            }
            catch (OperationCanceledException)
            {
                return Results.StatusCode(499);
            }
            finally
            {
                UnregisterActiveTransfer(txId);
            }
        });

        app.MapPost("/api/releases", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            DisableRequestBodyLimit(ctx);
            (Guid txId, CancellationToken txCt) = RegisterActiveTransfer(ctx, ct);
            try
            {
                ReleaseManifest manifest = await storage.ReceiveReleaseZipAsync(ctx.Request.Body, txCt, IncomingDownloadPauseGate).ConfigureAwait(false);
                ActivityLog?.Invoke($"Installed {manifest.GameTitle} ({manifest.Version})");
                ReleaseReceived?.Invoke(manifest);
                LibraryChanged?.Invoke();
                return Results.Json(manifest, GolemSyncDefaults.JsonOptions);
            }
            catch (OperationCanceledException)
            {
                return Results.StatusCode(499);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or FileNotFoundException or DirectoryNotFoundException)
            {
                return Results.Json(
                    new { error = ex.Message },
                    GolemSyncDefaults.JsonOptions,
                    statusCode: StatusCodes.Status409Conflict);
            }
            finally
            {
                UnregisterActiveTransfer(txId);
            }
        });

        app.MapPost("/api/saves/{gameId}", async (HttpContext ctx, string gameId, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            DisableRequestBodyLimit(ctx);
            string safeId = SyncPathHelper.SanitizeSegment(gameId);
            string tmpZip = Path.Combine(storage.SavesStagingDir, $".incoming_{Guid.NewGuid():N}.zip");
            try
            {
                await using (var fs = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    await ctx.Request.Body.CopyToAsync(fs, ct).ConfigureAwait(false);
                }

                bool forceOverwrite = string.Equals(ctx.Request.Query["force"].FirstOrDefault(), "1", StringComparison.Ordinal);
                SaveRevisionState localRev = storage.RefreshSaveRevision(safeId, "Golem");
                SaveSyncResponse response = await SaveStagingManager.StageAndEvaluateIncomingSaveZipAsync(
                    tmpZip,
                    storage.GetGameMemcardDir(safeId),
                    storage.GetGameStagingDir(safeId),
                    storage.GetGameBackupDir(safeId),
                    safeId,
                    localRevisionState: localRev,
                    localRevisionStatePath: storage.GetSaveRevisionPath(safeId),
                    incomingOrigin: "Kiln",
                    ct: ct,
                    forceOverwrite: forceOverwrite).ConfigureAwait(false);

                if (response.Status == SaveSyncStatus.AutoPromoted)
                {
                    storage.MarkAllCurrentSavesOrigin(safeId, "Kiln");
                }

                ActivityLog?.Invoke(FormatShortSaveLog(safeId, response.Status));
                SaveSynced?.Invoke(response);
                LibraryChanged?.Invoke();
                return Results.Json(response, GolemSyncDefaults.JsonOptions);
            }
            finally
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            }
        });

        app.MapGet("/api/saves/{gameId}", async (HttpContext ctx, string gameId, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            string safeId = SyncPathHelper.SanitizeSegment(gameId);
            InstalledGameState? game = storage.GetInstalledGames()
                .FirstOrDefault(g => string.Equals(g.GameId, safeId, StringComparison.OrdinalIgnoreCase));
            string memcardDir = storage.GetGameMemcardDir(safeId);
            SaveRevisionState revState = storage.RefreshSaveRevision(safeId, "Golem");
            string tmpZip = Path.Combine(storage.SavesStagingDir, $".outgoing_{Guid.NewGuid():N}.zip");
            await SaveStagingManager.CreateSaveZipAsync(
                memcardDir,
                safeId,
                game?.GameTitle ?? safeId,
                game?.Platform ?? "",
                storage.Settings.DeviceAlias,
                tmpZip,
                revState.Revision,
                revState.LastSyncedRevision,
                ct,
                revState.LastSyncedCompositeSha256).ConfigureAwait(false);

            byte[] bytes = await File.ReadAllBytesAsync(tmpZip, ct).ConfigureAwait(false);
            try { File.Delete(tmpZip); } catch { }
            return Results.File(bytes, "application/zip", $"{safeId}_saves.zip");
        });

        app.MapPost("/api/catalog-push", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            CatalogPushEnvelope? env = await JsonSerializer.DeserializeAsync<CatalogPushEnvelope>(ctx.Request.Body, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
            if (env is null)
            {
                return Results.BadRequest(new { error = "Invalid catalog push payload." });
            }
            CatalogPushed?.Invoke(env);
            return Results.Json(new { accepted = true, count = env.Items.Count }, GolemSyncDefaults.JsonOptions);
        });

        app.MapPost("/api/artwork/{gameId}/{kind}", async (HttpContext ctx, string gameId, string kind, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            DisableRequestBodyLimit(ctx);
            string safeId = SyncPathHelper.SanitizeSegment(gameId);
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ct).ConfigureAwait(false);
            byte[] bytes = ms.ToArray();
            if (bytes.Length == 0)
            {
                return Results.BadRequest(new { error = "Empty artwork payload." });
            }

            string? headerExt = ctx.Request.Headers["X-Golem-Ext"].FirstOrDefault();
            string ext = !string.IsNullOrWhiteSpace(headerExt)
                ? headerExt.Trim()
                : ctx.Request.ContentType switch
                {
                    "image/jpeg" => ".jpg",
                    "image/webp" => ".webp",
                    _ => ".png"
                };

            storage.SaveArtwork(safeId, kind, ext, bytes);
            ArtworkReceived?.Invoke(safeId, kind);
            return Results.Ok();
        });

        app.MapGet("/api/bug-bundles/{gameId}/{fileName}", (HttpContext ctx, string gameId, string fileName) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            string safeId = SyncPathHelper.SanitizeSegment(gameId);
            string safeFile = SyncPathHelper.SanitizeSegment(Path.GetFileName(WebUtility.UrlDecode(fileName)), "");
            if (string.IsNullOrWhiteSpace(safeFile))
            {
                return Results.BadRequest(new { error = "Invalid file name." });
            }

            string[] candidates =
            [
                Path.Combine(storage.GetGameBugBundleDir(safeId), safeFile),
                Path.Combine(storage.GetGameInGameReportsDir(safeId), safeFile)
            ];
            string? found = candidates.FirstOrDefault(File.Exists);
            if (string.IsNullOrWhiteSpace(found))
            {
                return Results.NotFound(new { error = $"Bug bundle '{safeFile}' not found for '{safeId}'." });
            }

            return Results.File(found, "application/zip", safeFile);
        });

        app.MapGet("/api/pending-requests", () =>
        {
            List<HandheldPendingRequest> list = PendingRequestsProvider?.Invoke() ?? [];
            return Results.Json(list, GolemSyncDefaults.JsonOptions);
        });

        app.MapPost("/api/transfer-status", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            HandheldTransferStatusUpdate? update = await JsonSerializer.DeserializeAsync<HandheldTransferStatusUpdate>(ctx.Request.Body, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
            if (update is null)
            {
                return Results.BadRequest(new { error = "Invalid transfer status payload." });
            }
            TransferStatusReceived?.Invoke(update);
            return Results.Ok();
        });

        app.MapPost("/api/pair-result", async (HttpRequest req, CancellationToken ct) =>
        {
            PairConfirmResponse? resp = await JsonSerializer.DeserializeAsync<PairConfirmResponse>(req.Body, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
            if (resp is null)
            {
                return Results.BadRequest(new { error = "Invalid pair result payload." });
            }
            PairResultReceived?.Invoke(resp);
            return Results.Ok();
        });

        app.MapPost("/api/pair-complete", async (HttpRequest req, CancellationToken ct) =>
        {
            DeviceLinkRequest? linkReq = await JsonSerializer.DeserializeAsync<DeviceLinkRequest>(req.Body, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
            if (linkReq is null)
            {
                return Results.BadRequest(new DeviceLinkResponse { Success = false, Message = "Invalid device link payload." });
            }
            if (_playLinkHandler is null)
            {
                return Results.Json(
                    new DeviceLinkResponse { Success = false, Message = "Device linking handler unavailable." },
                    GolemSyncDefaults.JsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            DeviceLinkResponse resp = _playLinkHandler(linkReq);
            return Results.Json(
                resp,
                GolemSyncDefaults.JsonOptions,
                statusCode: resp.Success ? StatusCodes.Status200OK : StatusCodes.Status401Unauthorized);
        });

        app.MapPost("/api/app-update/package", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            DisableRequestBodyLimit(ctx);
            string rawName = WebUtility.UrlDecode(ctx.Request.Headers["X-Golem-FileName"].FirstOrDefault() ?? "");
            string rid = ctx.Request.Headers["X-Golem-Rid"].FirstOrDefault() ?? "";
            string requestId = ctx.Request.Headers["X-Golem-Request-Id"].FirstOrDefault() ?? "";
            string defaultName = rid.Contains("win", StringComparison.OrdinalIgnoreCase) ? "Golem-update.zip" : "Golem-update.tar.gz";
            string safeFileName = SyncPathHelper.SanitizeSegment(Path.GetFileName(rawName), defaultName);

            Directory.CreateDirectory(storage.UpdatesDir);
            string destPath = Path.Combine(storage.UpdatesDir, $"pushed_{Guid.NewGuid():N}_{safeFileName}");
            (Guid txId, CancellationToken txCt) = RegisterActiveTransfer(ctx, ct);
            try
            {
                await using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, useAsync: true))
                {
                    await ctx.Request.Body.CopyToAsync(fs, txCt).ConfigureAwait(false);
                }

                long len = new FileInfo(destPath).Length;
                if (len <= 0)
                {
                    try { File.Delete(destPath); } catch { }
                    return Results.BadRequest(new { error = "Empty app update payload." });
                }

                AppUpdatePackageReceived?.Invoke(requestId, destPath);
                ActivityLog?.Invoke($"Received Golem update package ({SyncPathHelper.FormatBytes(len)})");
                return Results.Json(new { accepted = true, path = destPath, sizeBytes = len }, GolemSyncDefaults.JsonOptions);
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                return Results.StatusCode(499);
            }
            catch
            {
                try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                throw;
            }
            finally
            {
                UnregisterActiveTransfer(txId);
            }
        });
    }

    private void ConfigureBuildRoutes(WebApplication app)
    {
        app.MapPost("/api/pair", async (HttpRequest req, CancellationToken ct) =>
        {
            PairConfirmRequest? pairReq = await JsonSerializer.DeserializeAsync<PairConfirmRequest>(req.Body, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
            if (pairReq is null)
            {
                return Results.BadRequest(new PairConfirmResponse { Success = false, Message = "Invalid pairing payload." });
            }
            if (_buildPairHandler is null)
            {
                return Results.Json(new PairConfirmResponse { Success = false, Message = "Pairing handler unavailable." }, GolemSyncDefaults.JsonOptions, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            PairConfirmResponse resp = _buildPairHandler(pairReq);
            return Results.Json(resp, GolemSyncDefaults.JsonOptions, statusCode: resp.Success ? StatusCodes.Status200OK : StatusCodes.Status401Unauthorized);
        });

        app.MapGet("/api/catalog", (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            try
            {
                List<CatalogGameItem> items = _buildCatalogProvider?.Invoke() ?? [];
                return Results.Json(items, GolemSyncDefaults.JsonOptions);
            }
            catch (Exception ex)
            {
                ActivityLog?.Invoke($"Catalog generation error: {ex.Message}");
                return Results.Json(new { error = $"Catalog build failed: {ex.Message}" }, GolemSyncDefaults.JsonOptions, statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        app.MapGet("/api/artwork/{gameId}/{kind}", (HttpContext ctx, string gameId, string kind) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            string? filePath = _buildArtworkResolver?.Invoke(gameId, kind);
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return Results.NotFound();
            }
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            string contentType = ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                _ => "image/png"
            };
            return Results.File(filePath, contentType);
        });

        app.MapGet("/api/download/rc/{gameId}", async (HttpContext ctx, string gameId, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            (Guid txId, CancellationToken txCt) = RegisterActiveTransfer(ctx, ct);
            try
            {
                string? zipPath = _buildRcDeltaZipProvider is not null
                    ? await _buildRcDeltaZipProvider(gameId, null, txCt).ConfigureAwait(false)
                    : _buildRcZipProvider is not null
                        ? await _buildRcZipProvider(gameId, txCt).ConfigureAwait(false)
                        : null;
                return await StreamRcZipAsync(ctx, gameId, zipPath, txCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Results.StatusCode(499);
            }
            finally
            {
                UnregisterActiveTransfer(txId);
            }
        });

        app.MapPost("/api/download/rc/{gameId}", async (HttpContext ctx, string gameId, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            (Guid txId, CancellationToken txCt) = RegisterActiveTransfer(ctx, ct);
            try
            {
                ReleaseFileIndex? baseIndex = null;
                if (ctx.Request.ContentLength is null or > 0)
                {
                    try
                    {
                        baseIndex = await JsonSerializer.DeserializeAsync<ReleaseFileIndex>(
                            ctx.Request.Body,
                            GolemSyncDefaults.JsonOptions,
                            txCt).ConfigureAwait(false);
                    }
                    catch (JsonException)
                    {
                        baseIndex = null;
                    }
                }

                string? zipPath = _buildRcDeltaZipProvider is not null
                    ? await _buildRcDeltaZipProvider(gameId, baseIndex, txCt).ConfigureAwait(false)
                    : _buildRcZipProvider is not null
                        ? await _buildRcZipProvider(gameId, txCt).ConfigureAwait(false)
                        : null;
                return await StreamRcZipAsync(ctx, gameId, zipPath, txCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Results.StatusCode(499);
            }
            finally
            {
                UnregisterActiveTransfer(txId);
            }
        });

        app.MapGet("/api/download/rom/{gameId}", async (HttpContext ctx, string gameId, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            (string Path, string FileName, string Platform, string Sha256)? rom = _buildRomResolver?.Invoke(gameId);
            if (rom is null || !File.Exists(rom.Value.Path))
            {
                return Results.NotFound(new { error = $"No ROM available for '{gameId}'." });
            }

            (Guid txId, CancellationToken txCt) = RegisterActiveTransfer(ctx, ct);
            try
            {
                ctx.Response.Headers["X-Golem-Filename"] = WebUtility.UrlEncode(rom.Value.FileName);
                ctx.Response.Headers["X-Golem-Platform"] = rom.Value.Platform;
                ctx.Response.Headers["X-Golem-Sha256"] = rom.Value.Sha256;
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength = new FileInfo(rom.Value.Path).Length;
                await using var fs = new FileStream(rom.Value.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 256, useAsync: true);
                await fs.CopyToAsync(ctx.Response.Body, txCt).ConfigureAwait(false);
                return Results.Empty;
            }
            catch (OperationCanceledException)
            {
                return Results.StatusCode(499);
            }
            finally
            {
                UnregisterActiveTransfer(txId);
            }
        });

        app.MapGet("/api/saves/{gameId}", async (HttpContext ctx, string gameId, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            SaveLocationInfo? loc = _buildSaveResolver?.Invoke(gameId);
            if (loc is null)
            {
                return Results.NotFound(new { error = $"No matching PC port project found for '{gameId}'." });
            }

            Directory.CreateDirectory(loc.StagingDir);
            SaveRevisionState revState = SaveRevisionTracker.RefreshAndGetState(loc.MemcardDir, loc.RevisionStatePath, gameId, "Kiln");
            string tmpZip = Path.Combine(loc.StagingDir, $".outgoing_{Guid.NewGuid():N}.zip");
            try
            {
                await SaveStagingManager.CreateSaveZipAsync(
                    loc.MemcardDir,
                    gameId,
                    loc.GameTitle,
                    loc.Platform,
                    _infoFactory().Alias,
                    tmpZip,
                    revState.Revision,
                    revState.LastSyncedRevision,
                    ct,
                    revState.LastSyncedCompositeSha256).ConfigureAwait(false);

                byte[] bytes = await File.ReadAllBytesAsync(tmpZip, ct).ConfigureAwait(false);
                return Results.File(bytes, "application/zip", $"{gameId}_saves.zip");
            }
            finally
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            }
        });

        app.MapPost("/api/saves/{gameId}", async (HttpContext ctx, string gameId, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            DisableRequestBodyLimit(ctx);
            SaveLocationInfo? loc = _buildSaveResolver?.Invoke(gameId);
            if (loc is null)
            {
                return Results.NotFound(new { error = $"No matching PC port project found for '{gameId}'." });
            }

            Directory.CreateDirectory(loc.StagingDir);
            string tmpZip = Path.Combine(loc.StagingDir, $".incoming_{Guid.NewGuid():N}.zip");
            try
            {
                await using (var fs = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    await ctx.Request.Body.CopyToAsync(fs, ct).ConfigureAwait(false);
                }

                SaveRevisionState localRev = SaveRevisionTracker.RefreshAndGetState(loc.MemcardDir, loc.RevisionStatePath, gameId, "Kiln");
                SaveSyncResponse response = await SaveStagingManager.StageAndEvaluateIncomingSaveZipAsync(
                    tmpZip,
                    loc.MemcardDir,
                    loc.StagingDir,
                    loc.BackupDir,
                    gameId,
                    loc.GameTitle,
                    loc.Platform,
                    localRev,
                    loc.RevisionStatePath,
                    "Golem",
                    ct).ConfigureAwait(false);

                ActivityLog?.Invoke(FormatShortSaveLog(loc.GameTitle, response.Status));
                SaveSynced?.Invoke(response);
                return Results.Json(response, GolemSyncDefaults.JsonOptions);
            }
            finally
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            }
        });

        app.MapPost("/api/bug-bundles", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!IsAuthorized(ctx)) return UnauthorizedPairResult();
            DisableRequestBodyLimit(ctx);
            if (_buildBugHandler is null)
            {
                return Results.StatusCode(503);
            }

            string gameId = ctx.Request.Headers["X-Golem-Game-Id"].FirstOrDefault() ?? "";
            string gameTitle = WebUtility.UrlDecode(ctx.Request.Headers["X-Golem-Game-Title"].FirstOrDefault() ?? "");
            string fileName = WebUtility.UrlDecode(ctx.Request.Headers["X-Golem-FileName"].FirstOrDefault() ?? "golem_br-handheld-00001.zip");

            BugBundleUploadResult res = await _buildBugHandler(
                new BugBundleReceiveRequest(gameId, gameTitle, fileName, ctx.Request.Body),
                ct).ConfigureAwait(false);

            ActivityLog?.Invoke($"Bug report: {res.GameTitle}");
            BugBundleReceived?.Invoke(res);
            return Results.Json(res, GolemSyncDefaults.JsonOptions);
        });

        IResult HandleManifestRequest(HttpContext ctx, bool legacyRoute)
        {
            bool preferLegacyBridge = legacyRoute && IsLegacyGolemPlayUpdater(ctx);
            PlayUpdateManifest? manifest = _buildPlayUpdateManifestResolver is not null
                ? _buildPlayUpdateManifestResolver(preferLegacyBridge)
                : _buildPlayUpdateManifestProvider?.Invoke();
            return manifest is null
                ? Results.NotFound(new { error = "No Golem update manifest published on this Kiln PC." })
                : Results.Json(manifest, GolemSyncDefaults.JsonOptions);
        }

        async Task<IResult> HandlePackageRequestAsync(HttpContext ctx, string rid, bool legacyRoute, CancellationToken ct)
        {
            bool preferLegacyBridge = legacyRoute && IsLegacyGolemPlayUpdater(ctx);
            string? pkgPath = _buildPlayUpdatePackageResolverEx is not null
                ? _buildPlayUpdatePackageResolverEx(rid, preferLegacyBridge)
                : _buildPlayUpdatePackageResolver?.Invoke(rid);
            if (string.IsNullOrWhiteSpace(pkgPath) || !File.Exists(pkgPath))
            {
                return Results.NotFound(new { error = $"No Golem package available for '{rid}'." });
            }

            ctx.Response.ContentType = pkgPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? "application/zip"
                : "application/gzip";
            ctx.Response.ContentLength = new FileInfo(pkgPath).Length;
            await using var fs = new FileStream(pkgPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, useAsync: true);
            await fs.CopyToAsync(ctx.Response.Body, ct).ConfigureAwait(false);
            return Results.Empty;
        }

        app.MapGet("/api/golem/manifest", (HttpContext ctx) => HandleManifestRequest(ctx, legacyRoute: false));
        app.MapGet("/api/golem-play/manifest", (HttpContext ctx) => HandleManifestRequest(ctx, legacyRoute: true));
        app.MapGet("/api/golem/package/{rid}", (HttpContext ctx, string rid, CancellationToken ct) => HandlePackageRequestAsync(ctx, rid, legacyRoute: false, ct));
        app.MapGet("/api/golem-play/package/{rid}", (HttpContext ctx, string rid, CancellationToken ct) => HandlePackageRequestAsync(ctx, rid, legacyRoute: true, ct));
    }

    private static bool IsLegacyGolemPlayUpdater(HttpContext ctx)
    {
        string ua = ctx.Request.Headers.UserAgent.ToString();
        return ua.StartsWith("GolemPlay-Updater/", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IResult> StreamRcZipAsync(HttpContext ctx, string gameId, string? zipPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return Results.NotFound(new { error = $"No downloadable RC bundle for '{gameId}'." });
        }

        try
        {
            ctx.Response.ContentType = "application/zip";
            ctx.Response.ContentLength = new FileInfo(zipPath).Length;
            await using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, useAsync: true);
            await fs.CopyToAsync(ctx.Response.Body, ct).ConfigureAwait(false);
            RcBundleDownloaded?.Invoke(gameId);
            return Results.Empty;
        }
        finally
        {
            try { File.Delete(zipPath); } catch { }
        }
    }

    private static string FormatShortSaveLog(string gameLabel, SaveSyncStatus status)
        => status switch
        {
            SaveSyncStatus.AutoPromoted => $"Saves synced ← {gameLabel}",
            SaveSyncStatus.Identical => $"Saves up to date: {gameLabel}",
            SaveSyncStatus.ConflictHeld => $"Save conflict: {gameLabel}",
            _ => $"Save sync failed: {gameLabel}"
        };

    private static void DisableRequestBodyLimit(HttpContext ctx)
    {
        IHttpMaxRequestBodySizeFeature? feature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is not null && !feature.IsReadOnly)
        {
            feature.MaxRequestBodySize = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        IsRunning = false;
        if (_app is not null)
        {
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                await _app.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch { }
            try { await _app.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    public void Dispose()
    {
        try
        {
            Task.Run(() => DisposeAsync().AsTask()).Wait(TimeSpan.FromMilliseconds(600));
        }
        catch
        {
        }
    }
}
