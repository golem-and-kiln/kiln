using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using DecompObserver.Models;
using DecompObserver.Platforms;
using DecompObserver.Services;
using Golem.Sync;

namespace DecompObserver;

public static class Program
{
    private static readonly string DesktopSuffix = GetSafeDesktopSuffix();
    private static readonly string MutexName = $@"Local\GolemAppSingleInstance_v1_{DesktopSuffix}";
    private static readonly string PipeName = $"GolemAppPipe_v1_{DesktopSuffix}";

    private static MainWindow? _runningWindow;
    private static CancellationTokenSource? _pipeCts;

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);

    private static string GetSafeDesktopSuffix()
    {
        if (!OperatingSystem.IsWindows())
            return "default";
        try
        {
            IntPtr hDesk = GetThreadDesktop(GetCurrentThreadId());
            var sb = new StringBuilder(128);
            if (GetUserObjectInformationW(hDesk, 2, sb, sb.Capacity * 2, out _) && sb.Length > 0)
            {
                string raw = sb.ToString();
                var clean = new StringBuilder(raw.Length);
                foreach (char c in raw)
                    clean.Append(char.IsLetterOrDigit(c) ? c : '_');
                return clean.ToString();
            }
        }
        catch { }
        return "Default";
    }

    [STAThread]
    public static int Main(string[] args)
    {
        string? platformArg = null;
        string? gameArg = null;
        string? hubRootArg = null;
        string? viewArg = null;
        string? renderPngArg = null;
        string? renderPortPngArg = null;
        int? stepArg = null;
        bool focusArg = false;
        bool selfTestArg = false;
        bool statusJsonArg = false;
        string? connectGameArg = null;
        string? connectPcGameArg = null;
        string? exeArg = null;
        string? addRootArg = null;
        string? linkToolIdArg = null;
        string? linkToolPathArg = null;
        string? exportDecompArg = null;
        string? packReleaseArg = null;
        string? titleArg = null;
        string? outFileArg = null;
        bool noManifestArg = false;
        bool modStatusArg = false;
        string? modStatusFilterArg = null;
        string? modSnapshotArg = null;
        string? modConsolidateArg = null;
        string? modExportArg = null;
        string? modNameArg = null;
        string? modNoteArg = null;
        bool ensureToolchainRequested = false;
        string? ensureToolchainArg = null;
        string? installToolArg = null;
        bool includeOptionalArg = false;
        bool forceArg = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "status" when i == 0:
                    statusJsonArg = true;
                    break;
                case "--json":
                    statusJsonArg = true;
                    break;
                case "--status-json":
                    statusJsonArg = true;
                    break;
                case "--mod-status":
                    modStatusArg = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        modStatusFilterArg = args[++i];
                    }
                    break;
                case "--mod-snapshot" when i + 1 < args.Length:
                    modSnapshotArg = args[++i];
                    break;
                case "--mod-consolidate" when i + 1 < args.Length:
                    modConsolidateArg = args[++i];
                    break;
                case "--mod-export" when i + 1 < args.Length:
                    modExportArg = args[++i];
                    break;
                case "--name" when i + 1 < args.Length:
                    modNameArg = args[++i];
                    break;
                case "--note" when i + 1 < args.Length:
                    modNoteArg = args[++i];
                    break;
                case "--ensure-toolchain":
                    ensureToolchainRequested = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        ensureToolchainArg = args[++i];
                    }
                    break;
                case "--install-tool" when i + 1 < args.Length:
                    installToolArg = args[++i];
                    break;
                case "--include-optional":
                    includeOptionalArg = true;
                    break;
                case "--force":
                    forceArg = true;
                    break;
                case "--connect-game" when i + 1 < args.Length:
                    connectGameArg = args[++i];
                    break;
                case "--connect-pc-game" when i + 1 < args.Length:
                    connectPcGameArg = args[++i];
                    break;
                case "--exe" when i + 1 < args.Length:
                    exeArg = args[++i];
                    break;
                case "--add-root" when i + 1 < args.Length:
                    addRootArg = args[++i];
                    break;
                case "--link-tool" when i + 2 < args.Length:
                    linkToolIdArg = args[++i];
                    linkToolPathArg = args[++i];
                    break;
                case "--export-decomp" when i + 1 < args.Length:
                    exportDecompArg = args[++i];
                    break;
                case "--pack-release" when i + 1 < args.Length:
                    packReleaseArg = args[++i];
                    break;
                case "--title" when i + 1 < args.Length:
                    titleArg = args[++i];
                    break;
                case "--out" when i + 1 < args.Length:
                    outFileArg = args[++i];
                    break;
                case "--no-manifest":
                    noManifestArg = true;
                    break;
                case "--platform" when i + 1 < args.Length:
                    platformArg = args[++i];
                    break;
                case "--game" when i + 1 < args.Length:
                    gameArg = args[++i];
                    break;
                case "--view" when i + 1 < args.Length:
                    viewArg = args[++i];
                    break;
                case "--hub-root" when i + 1 < args.Length:
                    hubRootArg = args[++i];
                    break;
                case "--repo-root" when i + 1 < args.Length:
                    hubRootArg ??= args[++i];
                    break;
                case "--step" when i + 1 < args.Length:
                    if (int.TryParse(args[++i], out int parsedStep))
                    {
                        stepArg = parsedStep;
                    }
                    break;
                case "--tab" when i + 1 < args.Length:
                    _ = args[++i]; // Legacy compatibility no-op
                    break;
                case "--layer" when i + 1 < args.Length:
                    _ = args[++i]; // Legacy compatibility no-op
                    break;
                case "--render-png" when i + 1 < args.Length:
                    renderPngArg = args[++i];
                    break;
                case "--render-port-png" when i + 1 < args.Length:
                    renderPortPngArg = args[++i];
                    break;
                case "--focus":
                    focusArg = true;
                    break;
                case "--pin" or "--topmost":
                    break; // Legacy compatibility no-op
                case "--self-test":
                    selfTestArg = true;
                    break;
            }
        }

        if (statusJsonArg
            || !string.IsNullOrWhiteSpace(connectGameArg)
            || !string.IsNullOrWhiteSpace(connectPcGameArg)
            || !string.IsNullOrWhiteSpace(addRootArg)
            || !string.IsNullOrWhiteSpace(linkToolIdArg)
            || !string.IsNullOrWhiteSpace(exportDecompArg)
            || !string.IsNullOrWhiteSpace(packReleaseArg)
            || ensureToolchainRequested
            || !string.IsNullOrWhiteSpace(installToolArg)
            || modStatusArg
            || !string.IsNullOrWhiteSpace(modSnapshotArg)
            || !string.IsNullOrWhiteSpace(modConsolidateArg)
            || !string.IsNullOrWhiteSpace(modExportArg))
        {
            return RunHeadlessCliCommand(
                hubRootArg,
                statusJsonArg,
                connectGameArg,
                addRootArg,
                linkToolIdArg,
                linkToolPathArg,
                exportDecompArg,
                platformArg,
                titleArg,
                noManifestArg,
                outFileArg,
                modStatusArg,
                modStatusFilterArg,
                modSnapshotArg,
                modConsolidateArg,
                modExportArg,
                modNameArg,
                modNoteArg,
                ensureToolchainRequested,
                ensureToolchainArg,
                installToolArg,
                includeOptionalArg,
                forceArg,
                packReleaseArg,
                connectPcGameArg,
                exeArg);
        }

        if (!string.IsNullOrWhiteSpace(renderPngArg) || !string.IsNullOrWhiteSpace(renderPortPngArg) || selfTestArg)
        {
            App.InitialPlatformArg = platformArg;
            App.InitialGameArg = gameArg;
            App.InitialViewArg = viewArg;
            App.ExplicitHubRootArg = hubRootArg;
            App.InitialStepArg = stepArg;
            App.RenderPngPathArg = renderPngArg;
            App.RenderPortPngPathArg = renderPortPngArg;
            App.SelfTestArg = selfTestArg;
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        Mutex? winMutex = null;
        FileStream? posixLock = null;
        bool acquiredInstance;
        if (OperatingSystem.IsWindows())
        {
            winMutex = new Mutex(true, MutexName, out acquiredInstance);
        }
        else
        {
            string lockPath = Path.Combine(Path.GetTempPath(), $"kiln_single_instance_{Environment.UserName}_{DesktopSuffix}.lock");
            try
            {
                posixLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                acquiredInstance = true;
                // Clean up stale Unix domain socket created by .NET NamedPipeServerStream
                string pipeSocket = Path.Combine(Path.GetTempPath(), $"CoreFxPipe_{PipeName}");
                if (File.Exists(pipeSocket))
                {
                    try { File.Delete(pipeSocket); } catch { }
                }
            }
            catch (IOException)
            {
                acquiredInstance = false;
            }
            catch
            {
                acquiredInstance = true;
            }
        }

        if (!acquiredInstance)
        {
            winMutex?.Dispose();
            TrySendSummonToExistingInstance(platformArg, gameArg, focusArg, viewArg);
            return 0;
        }

        App.InitialPlatformArg = platformArg;
        App.InitialGameArg = gameArg;
        App.InitialViewArg = viewArg;
        App.ExplicitHubRootArg = hubRootArg;
        App.InitialStepArg = stepArg;

        _pipeCts = new CancellationTokenSource();
        _ = RunNamedPipeServerAsync(_pipeCts.Token);

        int exitCode;
        try
        {
            exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            try { _pipeCts.Cancel(); } catch { }
            if (winMutex is not null)
            {
                try { winMutex.ReleaseMutex(); } catch { }
                winMutex.Dispose();
            }
            if (posixLock is not null)
            {
                try { posixLock.Dispose(); } catch { }
            }
        }
        Environment.Exit(exitCode);
        return exitCode;
    }

    public static void RegisterRunningWindow(MainWindow win) => _runningWindow = win;

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static void TrySendSummonToExistingInstance(string? platformArg, string? gameArg, bool focus, string? viewArg)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(350);
            string msg = $"SWITCH|{platformArg ?? ""}|{gameArg ?? ""}|{(focus ? "1" : "0")}|{viewArg ?? ""}\n";
            byte[] bytes = Encoding.UTF8.GetBytes(msg);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
        }
        catch { }
    }

    private static async Task RunNamedPipeServerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(server, Encoding.UTF8);
                string? line = await reader.ReadLineAsync(ct);
                if (!string.IsNullOrWhiteSpace(line) && line.StartsWith("SWITCH|", StringComparison.Ordinal))
                {
                    string[] parts = line.Split('|');
                    string? plat = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1] : null;
                    string? game = parts.Length > 2 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2] : null;
                    bool focus = parts.Length > 3 && parts[3] == "1";
                    string? view = parts.Length > 4 && !string.IsNullOrWhiteSpace(parts[4]) ? parts[4] : null;
                    _runningWindow?.HandleExternalSummon(plat, game, focus, view);
                }
            }
            catch (OperationCanceledException) { break; }
            catch { await Task.Delay(200, ct).ConfigureAwait(false); }
        }
    }

    private static int RunHeadlessCliCommand(
        string? explicitHubRoot,
        bool statusJson,
        string? connectGamePath,
        string? addRootPath,
        string? linkToolId,
        string? linkToolPath,
        string? exportDecompGame,
        string? platformArg,
        string? titleArg,
        bool noManifest,
        string? outFile,
        bool modStatus = false,
        string? modStatusFilter = null,
        string? modSnapshotTarget = null,
        string? modConsolidateTarget = null,
        string? modExportTarget = null,
        string? modName = null,
        string? modNote = null,
        bool ensureToolchainRequested = false,
        string? ensureToolchainArg = null,
        string? installToolArg = null,
        bool includeOptional = false,
        bool force = false,
        string? packReleaseGame = null,
        string? connectPcGamePath = null,
        string? exeArg = null)
    {
        var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
        try
        {
            string hubRoot = PlatformRegistry.ResolveHubRoot(explicitHubRoot);
            var registry = new WorkspaceRegistryService();
            var toolchain = new ToolchainManagerService();
            IReadOnlyList<IPlatformProvider> providers = PlatformRegistry.CreateDefaultProviders();

            object? payload = null;
            int exitCode = 0;

            if (!string.IsNullOrWhiteSpace(connectPcGamePath))
            {
                SmartGameIntakePlan basePlan = SmartGameIntakeService.Extrapolate(connectPcGamePath, registry);
                PcGameScanResult pcScan = basePlan.Kind == SmartGameIntakeKind.SinglePcGame && basePlan.PcGameScan is not null
                    ? basePlan.PcGameScan
                    : PcGameDeployService.ScanPcGameFolder(connectPcGamePath, titleArg);
                if (pcScan.CandidateExes.Count == 0)
                {
                    throw new InvalidOperationException($"No PC executables found in '{connectPcGamePath}'.");
                }
                var plan = new SmartGameIntakePlan
                {
                    Kind = SmartGameIntakeKind.SinglePcGame,
                    ResolvedFolder = pcScan.InstallDir,
                    PickedFile = basePlan.PickedFile,
                    SuggestedTitle = !string.IsNullOrWhiteSpace(titleArg) ? titleArg.Trim() : (string.IsNullOrWhiteSpace(basePlan.SuggestedTitle) ? pcScan.SuggestedTitle : basePlan.SuggestedTitle),
                    DetectedPlatform = PlatformIds.Pc,
                    KindBadgeLabel = "PC Game",
                    PcGameScan = pcScan,
                    PreferredExeRelative = !string.IsNullOrWhiteSpace(exeArg) ? exeArg.Trim() : basePlan.PreferredExeRelative
                };
                SmartGameIntakeOutcome outcome = SmartGameIntakeService.ApplySinglePlan(registry, plan);
                var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                registry.WriteAiContextSnapshot(hubRoot, toolchain, records, PlatformIds.Pc, outcome.Title, "workspace");
                payload = new
                {
                    ok = true,
                    action = "connect-pc-game",
                    title = outcome.Title,
                    platform = outcome.Platform,
                    game_key = outcome.GameKey,
                    context_path = registry.ContextFilePath
                };
            }
            else if (!string.IsNullOrWhiteSpace(connectGamePath))
            {
                if (string.Equals(WorkspaceRegistryService.NormalizePlatformId(platformArg), PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
                {
                    SmartGameIntakePlan basePcPlan = SmartGameIntakeService.Extrapolate(connectGamePath, registry);
                    if (basePcPlan.Kind == SmartGameIntakeKind.SinglePcGame && basePcPlan.PcGameScan is not null)
                    {
                        var pcPlan = new SmartGameIntakePlan
                        {
                            Kind = SmartGameIntakeKind.SinglePcGame,
                            ResolvedFolder = basePcPlan.ResolvedFolder,
                            PickedFile = basePcPlan.PickedFile,
                            SuggestedTitle = !string.IsNullOrWhiteSpace(titleArg) ? titleArg.Trim() : basePcPlan.SuggestedTitle,
                            DetectedPlatform = PlatformIds.Pc,
                            KindBadgeLabel = basePcPlan.KindBadgeLabel,
                            PcGameScan = basePcPlan.PcGameScan,
                            PreferredExeRelative = !string.IsNullOrWhiteSpace(exeArg) ? exeArg.Trim() : basePcPlan.PreferredExeRelative
                        };
                        SmartGameIntakeOutcome pcOutcome = SmartGameIntakeService.ApplySinglePlan(registry, pcPlan);
                        var (_, pcRecords) = registry.ResolveAllProjects(hubRoot, providers);
                        registry.WriteAiContextSnapshot(hubRoot, toolchain, pcRecords, PlatformIds.Pc, pcOutcome.Title, "workspace");
                        payload = new { ok = true, action = "connect-game", project = pcOutcome, context_path = registry.ContextFilePath };
                        string pcJson = JsonSerializer.Serialize(payload, jsonOpts) + "\n";
                        if (!string.IsNullOrWhiteSpace(outFile))
                        {
                            string fullOutPc = Path.GetFullPath(outFile);
                            Directory.CreateDirectory(Path.GetDirectoryName(fullOutPc)!);
                            File.WriteAllText(fullOutPc, pcJson);
                        }
                        Console.WriteLine(pcJson);
                        return 0;
                    }
                }
                FolderInspectionResult inspected = WorkspaceRegistryService.InspectFolder(connectGamePath);
                string resolvedPlat = WorkspaceRegistryService.NormalizePlatformId(platformArg) ?? inspected.DetectedPlatform;
                ConnectedProjectEntry entry = registry.ConnectProject(new ConnectedProjectEntry
                {
                    Title = string.IsNullOrWhiteSpace(titleArg) ? inspected.SuggestedTitle : titleArg.Trim(),
                    Platform = resolvedPlat,
                    RootPath = inspected.RootPath,
                    Mode = inspected.SuggestedMode,
                    WriteLocalManifest = !noManifest,
                    Slots = inspected.DetectedSlots
                });
                var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                registry.WriteAiContextSnapshot(hubRoot, toolchain, records, resolvedPlat, entry.Title, "workspace");
                payload = new { ok = true, action = "connect-game", project = entry, context_path = registry.ContextFilePath };
            }
            else if (!string.IsNullOrWhiteSpace(addRootPath))
            {
                WatchedRootEntry root = registry.AddWatchedRoot(addRootPath, titleArg);
                var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                registry.WriteAiContextSnapshot(hubRoot, toolchain, records, PlatformIds.Ps2, null, "workspace");
                payload = new { ok = true, action = "add-root", watched_root = root, total_projects = records.Count, context_path = registry.ContextFilePath };
            }
            else if (!string.IsNullOrWhiteSpace(linkToolId))
            {
                ToolchainToolDef? tool = toolchain.Tools.FirstOrDefault(t => string.Equals(t.Id, linkToolId, StringComparison.OrdinalIgnoreCase));
                if (tool is null)
                {
                    throw new InvalidOperationException($"Unknown toolchain id '{linkToolId}'.");
                }
                ToolchainScanResult scan = toolchain.LinkExternalTool(tool, linkToolPath ?? "", hubRoot);
                var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                registry.WriteAiContextSnapshot(hubRoot, toolchain, records, PlatformIds.Ps2, null, "toolchain");
                payload = new { ok = true, action = "link-tool", tool_id = tool.Id, scan, context_path = registry.ContextFilePath };
            }
            else if (ensureToolchainRequested)
            {
                string targetScope = !string.IsNullOrWhiteSpace(ensureToolchainArg)
                    ? ensureToolchainArg.Trim()
                    : (string.IsNullOrWhiteSpace(platformArg) ? "shared" : platformArg.Trim());
                bool autoAllowed = registry.GetDownloadToolsAsNeeded();

                bool blockedBySetting = false;
                if (!autoAllowed && !force)
                {
                    string? platFilter = string.Equals(targetScope, "all", StringComparison.OrdinalIgnoreCase)
                        ? null
                        : targetScope;
                    var (_, missingReq) = string.Equals(targetScope, "misc", StringComparison.OrdinalIgnoreCase)
                        ? ("misc", (IReadOnlyList<ToolchainToolDef>)Array.Empty<ToolchainToolDef>())
                        : toolchain.GetMissingRequiredForPlatform(platFilter, hubRoot);
                    var missingAuto = missingReq.Where(ToolchainManagerService.IsAutoDownloadable).ToList();
                    if (missingAuto.Count > 0)
                    {
                        blockedBySetting = true;
                        exitCode = 2;
                        payload = new
                        {
                            ok = false,
                            action = "ensure-toolchain",
                            platform = targetScope,
                            download_tools_as_needed = false,
                            missing = missingAuto.Select(t => new { id = t.Id, scope = t.Scope, name = t.Name }).ToList(),
                            error = "Download tools as needed is disabled in Golem Settings. Enable it in Settings -> Toolchain, install via Toolchain tab, or pass --force."
                        };
                    }
                }

                if (!blockedBySetting)
                {
                    var stderrProgress = new Progress<ToolchainProgress>(p =>
                        Console.Error.WriteLine($"[{p.Percent:0}%] {p.Message}"));
                    ToolchainEnsureResult res = toolchain.EnsureToolchainForPlatformAsync(
                        targetScope,
                        hubRoot,
                        stderrProgress,
                        CancellationToken.None,
                        includeOptional: includeOptional).GetAwaiter().GetResult();
                    var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                    string ctxPlat = res.TargetScope is "n64" or "ps1" or "ps2" or "saturn" or "psp" or "psvita" or "wiiu" or "pc" ? res.TargetScope : PlatformIds.Ps2;
                    registry.WriteAiContextSnapshot(hubRoot, toolchain, records, ctxPlat, null, "toolchain");
                    if (res.Failed.Count > 0) exitCode = 1;
                    payload = new
                    {
                        ok = res.Failed.Count == 0,
                        action = "ensure-toolchain",
                        platform = res.TargetScope,
                        download_tools_as_needed = autoAllowed,
                        installed = res.Installed,
                        already_ready = res.AlreadyReady,
                        failed = res.Failed,
                        manual_required = res.ManualRequired.Select(t => new
                        {
                            id = t.Id,
                            scope = t.Scope,
                            name = t.Name,
                            install_kind = t.InstallKind.ToString(),
                            website_url = t.WebsiteUrl
                        }).ToList(),
                        all_required_ready = res.AllRequiredReady,
                        context_path = registry.ContextFilePath
                    };
                }
            }
            else if (!string.IsNullOrWhiteSpace(installToolArg))
            {
                string[] ids = installToolArg.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var stderrProgress = new Progress<ToolchainProgress>(p =>
                    Console.Error.WriteLine($"[{p.Percent:0}%] {p.Message}"));
                ToolchainEnsureResult res = toolchain.EnsureToolchainForPlatformAsync(
                    null,
                    hubRoot,
                    stderrProgress,
                    CancellationToken.None,
                    explicitToolIds: ids).GetAwaiter().GetResult();
                var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                registry.WriteAiContextSnapshot(hubRoot, toolchain, records, PlatformIds.Ps2, null, "toolchain");
                if (res.Failed.Count > 0) exitCode = 1;
                payload = new
                {
                    ok = res.Failed.Count == 0,
                    action = "install-tool",
                    installed = res.Installed,
                    already_ready = res.AlreadyReady,
                    failed = res.Failed,
                    manual_required = res.ManualRequired.Select(t => new
                    {
                        id = t.Id,
                        scope = t.Scope,
                        name = t.Name,
                        install_kind = t.InstallKind.ToString(),
                        website_url = t.WebsiteUrl
                    }).ToList(),
                    all_required_ready = res.AllRequiredReady,
                    context_path = registry.ContextFilePath
                };
            }
            else if (!string.IsNullOrWhiteSpace(exportDecompGame))
            {
                var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                ResolvedProjectRecord? targetRec = records.FirstOrDefault(r =>
                    string.Equals(r.Snapshot.Title, exportDecompGame, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(PublishSanitizerService.GetGameSlug(r.Snapshot.Title), PublishSanitizerService.GetGameSlug(exportDecompGame), StringComparison.OrdinalIgnoreCase));
                string? decompDir = targetRec?.Slots.Decomp;
                if ((string.IsNullOrWhiteSpace(decompDir) || !Directory.Exists(decompDir))
                    && !string.IsNullOrWhiteSpace(targetRec?.SemanticDir))
                {
                    string cand = Path.Combine(targetRec.SemanticDir, "decomp");
                    if (Directory.Exists(cand)) decompDir = cand;
                }
                if (targetRec is null || string.IsNullOrWhiteSpace(decompDir) || !Directory.Exists(decompDir))
                {
                    throw new InvalidOperationException($"Decomp project not found for '{exportDecompGame}'.");
                }
                string exportRoot = !string.IsNullOrWhiteSpace(explicitHubRoot)
                    ? hubRoot
                    : (!string.IsNullOrWhiteSpace(targetRec.SemanticDir)
                        && string.Equals(Directory.GetParent(targetRec.SemanticDir)?.Name, "semantic", StringComparison.OrdinalIgnoreCase)
                        && Directory.GetParent(targetRec.SemanticDir)?.Parent is DirectoryInfo gParent
                            ? gParent.FullName
                            : registry.GolemRoot);
                var exportResult = PublishSanitizerService.PrepareCleanGitExportAsync(
                    new SanitizeExportOptions(
                        exportRoot,
                        targetRec.Snapshot.Title,
                        targetRec.Platform,
                        decompDir,
                        null,
                        IncludeBridge: true),
                    msg => Console.WriteLine(msg)).GetAwaiter().GetResult();
                if (!exportResult.Success)
                {
                    throw new InvalidOperationException(exportResult.Error ?? "Sanitized export failed.");
                }
                payload = new
                {
                    ok = true,
                    action = "export-decomp",
                    game = targetRec.Snapshot.Title,
                    export_dir = exportResult.ExportDir,
                    file_count = exportResult.Audit.FileCount,
                    redacted_paths = exportResult.RedactedPaths,
                    audit_passed = exportResult.Audit.Passed
                };
            }
            else if (!string.IsNullOrWhiteSpace(packReleaseGame))
            {
                var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                string wantedSlug = PublishSanitizerService.GetGameSlug(packReleaseGame);
                ResolvedProjectRecord? targetRec = records.FirstOrDefault(r =>
                    string.Equals(r.Snapshot.Title, packReleaseGame, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(PublishSanitizerService.GetGameSlug(r.Snapshot.Title), wantedSlug, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(GameLibraryService.BuildGameKey(r.Snapshot.Title), packReleaseGame, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(GameLibraryService.BuildGameKey(r.Snapshot.Title), wantedSlug, StringComparison.OrdinalIgnoreCase));
                if (targetRec is null)
                {
                    throw new InvalidOperationException($"Project not found for '{packReleaseGame}'.");
                }

                string? portDir = targetRec.Slots.Port;
                if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
                {
                    string candPort = Path.Combine(hubRoot, "pc port", targetRec.Snapshot.Title);
                    if (Directory.Exists(candPort)) portDir = candPort;
                }
                if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
                {
                    throw new InvalidOperationException($"PC port folder not found for '{targetRec.Snapshot.Title}'.");
                }

                PortTargetDiscovery targets = ReleaseBundlePacker.DiscoverPortTargets(portDir);
                if (!targets.HasAnyBinary)
                {
                    throw new InvalidOperationException($"No runnable Windows or Linux build found in '{portDir}'.");
                }

                PortVersionInfo portVer = PortVersionService.EnsureAutoVersioned(portDir, targets);
                string version = PortVersionService.FormatDisplay(portVer.Version);
                string gameKey = GameLibraryService.BuildGameKey(targetRec.Snapshot.Title);
                var metaService = new GameMetadataService(registry);
                GameMetadataRecord? metaRec = metaService.Get(gameKey);
                GameMetadataPayload? metaPayload = metaRec is null
                    ? null
                    : new GameMetadataPayload
                    {
                        DisplayTitle = metaRec.DisplayTitle ?? GameLibraryService.CleanDisplayTitle(targetRec.Snapshot.Title),
                        PlatformLabel = metaRec.PlatformLabel ?? targetRec.Platform.ToUpperInvariant(),
                        ReleaseDate = metaRec.ReleaseDate,
                        ReleaseYear = metaRec.ReleaseYear,
                        Developer = metaRec.Developer,
                        Publisher = metaRec.Publisher,
                        Genre = metaRec.Genre,
                        Summary = metaRec.Summary,
                        Notes = metaRec.Notes
                    };
                string? coverPath = metaService.ResolveMediaPath(metaRec?.CoverFileName);
                string? heroPath = metaService.ResolveMediaPath(metaRec?.HeroFileName);
                bool isNativePc = string.Equals(targetRec.Platform, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase);
                string? romPath = !isNativePc ? targetRec.Slots.RetailMedia : null;

                string destZip = !string.IsNullOrWhiteSpace(outFile)
                    ? Path.GetFullPath(outFile)
                    : Path.Combine(portDir, "releases", $"{SyncPathHelper.SlugifyGameId(targetRec.Snapshot.Title)}-{version}-win-x64.zip");

                (_, ReleaseManifest packedManifest) = ReleaseBundlePacker.PackRcBundleAsync(
                    targetRec.Snapshot.Title,
                    targetRec.Platform,
                    portDir,
                    romPath,
                    version,
                    Environment.MachineName,
                    destZip,
                    includeMods: true,
                    metadata: metaPayload,
                    coverImagePath: coverPath,
                    heroImagePath: heroPath,
                    nativeExePath: targets.WindowsExePath,
                    portVersion: portVer.Version,
                    versionNotes: portVer.Notes,
                    nativeGameRoot: targets.NativeGameRoot).GetAwaiter().GetResult();

                long sizeBytes = File.Exists(destZip) ? new FileInfo(destZip).Length : 0;
                payload = new
                {
                    ok = true,
                    action = "pack-release",
                    game = targetRec.Snapshot.Title,
                    platform = targetRec.Platform,
                    version,
                    port_version = portVer.Version,
                    zip_path = destZip,
                    has_windows = !string.IsNullOrWhiteSpace(packedManifest.WindowsRelativeExe),
                    has_linux = !string.IsNullOrWhiteSpace(packedManifest.LinuxRelativeExe),
                    file_count = packedManifest.TotalFileCount,
                    size_bytes = sizeBytes
                };
            }
            else if (modStatus)
            {
                GolemWorkspaceConfig cfg = registry.LoadConfig();
                var matches = cfg.ModProjects
                    .Where(m => string.IsNullOrWhiteSpace(modStatusFilter)
                        || string.Equals(m.Title, modStatusFilter, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(m.Id, modStatusFilter, StringComparison.OrdinalIgnoreCase))
                    .Select(m =>
                    {
                        ModDiffSummary diff = ModWorkspaceService.ComputeLiveDiff(m);
                        ModSnapshotStoreStats store = ModWorkspaceService.GetSnapshotStoreStats(m);
                        return new
                        {
                            id = m.Id,
                            title = m.Title,
                            origin = m.Origin,
                            status = m.Status,
                            hold_note = m.HoldNote,
                            tags = m.Tags,
                            workspace_root = m.WorkspaceRoot,
                            vanilla_path = m.VanillaPath,
                            modded_path = m.ModdedPath,
                            workshop_path = m.WorkshopPath,
                            decomp_path = m.DecompPath,
                            use_hardlinks = m.UseHardlinks,
                            changed_files = diff.TotalChangedCount,
                            added = diff.AddedCount,
                            modified = diff.ModifiedCount,
                            deleted = diff.DeletedCount,
                            snapshot_count = store.SnapshotCount,
                            objects_bytes = store.ObjectsBytes,
                            last_snapshot_utc = m.LastSnapshotUtc
                        };
                    })
                    .ToList();
                payload = new { ok = true, action = "mod-status", count = matches.Count, mods = matches };
            }
            else if (!string.IsNullOrWhiteSpace(modSnapshotTarget))
            {
                ModProjectEntry mod = FindModProjectOrThrow(registry, modSnapshotTarget);
                ModSnapshotManifest snap = ModWorkspaceService.CreateSnapshot(
                    registry,
                    mod,
                    string.IsNullOrWhiteSpace(modName) ? "CLI Snapshot" : modName,
                    modNote);
                var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                registry.WriteAiContextSnapshot(hubRoot, toolchain, records, PlatformIds.Pc, mod.Title, "mods");
                payload = new { ok = true, action = "mod-snapshot", game = mod.Title, snapshot = snap };
            }
            else if (!string.IsNullOrWhiteSpace(modConsolidateTarget))
            {
                ModProjectEntry mod = FindModProjectOrThrow(registry, modConsolidateTarget);
                ModSnapshotConsolidateResult res = ModWorkspaceService.ConsolidateSnapshots(
                    registry,
                    mod,
                    modName,
                    modNote);
                var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                registry.WriteAiContextSnapshot(hubRoot, toolchain, records, PlatformIds.Pc, mod.Title, "mods");
                payload = new { ok = true, action = "mod-consolidate", game = mod.Title, result = res };
            }
            else if (!string.IsNullOrWhiteSpace(modExportTarget))
            {
                ModProjectEntry mod = FindModProjectOrThrow(registry, modExportTarget);
                string defaultZip = Path.Combine(
                    mod.WorkshopPath,
                    "exports",
                    $"{PublishSanitizerService.GetGameSlug(mod.Title)}_mod.zip");
                string targetZip = string.IsNullOrWhiteSpace(outFile) ? defaultZip : Path.GetFullPath(outFile);
                (int fileCount, long zipBytes, string writtenPath) = ModWorkspaceService.ExportCleanModZip(mod, targetZip);
                payload = new
                {
                    ok = true,
                    action = "mod-export",
                    game = mod.Title,
                    output_zip = writtenPath,
                    file_count = fileCount,
                    zip_bytes = zipBytes
                };
            }
            else if (statusJson)
            {
                var (_, records) = registry.ResolveAllProjects(hubRoot, providers);
                GolemAiContextSnapshot ctx = registry.BuildAiContext(hubRoot, toolchain, records, PlatformIds.Ps2, null, "home");
                registry.WriteAiContextSnapshot(hubRoot, toolchain, records, PlatformIds.Ps2, null, "home");
                payload = ctx;
            }

            string json = JsonSerializer.Serialize(payload, jsonOpts) + "\n";
            if (!string.IsNullOrWhiteSpace(outFile) && string.IsNullOrWhiteSpace(packReleaseGame))
            {
                string fullOut = Path.GetFullPath(outFile);
                Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
                File.WriteAllText(fullOut, json);
            }
            Console.WriteLine(json);
            return exitCode;
        }
        catch (Exception ex)
        {
            string errJson = JsonSerializer.Serialize(new { ok = false, error = ex.Message }, jsonOpts) + "\n";
            if (!string.IsNullOrWhiteSpace(outFile) && string.IsNullOrWhiteSpace(packReleaseGame))
            {
                try
                {
                    string fullOut = Path.GetFullPath(outFile);
                    Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
                    File.WriteAllText(fullOut, errJson);
                }
                catch { }
            }
            Console.Error.WriteLine(errJson);
            return 1;
        }
    }

    private static ModProjectEntry FindModProjectOrThrow(WorkspaceRegistryService registry, string query)
    {
        GolemWorkspaceConfig cfg = registry.LoadConfig();
        ModProjectEntry? match = cfg.ModProjects.FirstOrDefault(m =>
            string.Equals(m.Title, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Id, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(PublishSanitizerService.GetGameSlug(m.Title), PublishSanitizerService.GetGameSlug(query), StringComparison.OrdinalIgnoreCase));
        return match ?? throw new InvalidOperationException($"Mod project not found for '{query}'.");
    }
}
