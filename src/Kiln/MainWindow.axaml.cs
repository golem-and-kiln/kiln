using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DecompObserver.Models;
using DecompObserver.Platforms;
using DecompObserver.Services;
using Golem.Sync;

namespace DecompObserver;

public partial class MainWindow : Window
{
    public const string ViewHome = "home";
    public const string ViewGameDetail = "gamedetail";
    public const string ViewReferenceLibrary = "reference";
    public const string ViewReferenceDetail = "referencedetail";
    public const string ViewBlueprints = "blueprints";
    public const string ViewObserver = "observer";
    public const string ViewPcPort = "pcport";
    public const string ViewBugReports = "bugreports";
    public const string ViewHandheld = "handheld";
    public const string ViewMods = "mods";
    public const string ViewModDetail = "moddetail";
    public const string ViewWorkspace = "workspace";
    public const string ViewToolchain = "toolchain";
    public const string ViewSettings = "settings";
    public const string ViewGdds = "gdds";
    public const string ViewHelp = "help";

    private static readonly JsonSerializerOptions MemoryJsonOptions = new() { WriteIndented = true };
    private readonly string _hubRoot;
    private readonly string _stateFilePath;
    private readonly string _uiMemoryFilePath;
    private readonly bool _isHeadlessOrTest;
    private readonly WorkspaceRegistryService _workspaceRegistry;
    private readonly GameMetadataService _metadataService;
    private readonly ToolchainManagerService _toolchainService;
    private readonly GolemBuildSyncService? _buildSyncService;
    private readonly IReadOnlyList<IPlatformProvider> _providers;
    private List<ResolvedProjectRecord> _resolvedProjects = [];
    private List<ReferenceLibraryEntry> _referenceEntries = [];
    private List<UnifiedGameEntry> _unifiedGames = [];
    private (string TargetScope, IReadOnlyList<ToolchainToolDef> Missing)? _cachedMissingDeps;
    private List<PortBugReportItem>? _cachedBugReports;
    private List<BlueprintItem>? _cachedBlueprints;
    private readonly Dictionary<string, Control> _platformViews = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<GameCanvasSnapshot>> _gamesByPlatform = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _lastGameByPlatform = new(StringComparer.OrdinalIgnoreCase);

    private readonly Stack<NavEntry> _navHistory = new();
    private string _activePlatformId = PlatformIds.Ps2;
    private string _activeViewId = ViewHome;
    private string _lastNonSettingsViewId = ViewHome;
    private string? _selectedGameTitle;
    private string? _initialRequestedGameTitle;
    private GameCanvasSnapshot? _activeSnapshot;
    private ReferenceLibraryEntry? _selectedReferenceEntry;
    private ModProjectEntry? _selectedModProject;
    private UnifiedGameEntry? _selectedUnifiedGame;
    private string _gameDetailTab = Views.GameDetailWorkspaceView.TabInfo;
    private readonly MenuFlyout _gameMoreOptionsFlyout = new() { Placement = PlacementMode.BottomEdgeAlignedRight };
    private ContentControl PlatformViewHost => GameDetailWorkspaceHost.PlatformViewHostControl;
    private Views.PortWorkspaceView PortWorkspaceHost => GameDetailWorkspaceHost.PortWorkspaceHostControl;
    private Views.ModDetailWorkspaceView ModDetailWorkspaceHost => GameDetailWorkspaceHost.ModDetailWorkspaceHostControl;
    private string _projectsSubTab = Views.HomeWorkspaceView.SubTabDecomps;
    private string _referenceSubTab = Views.ReferenceLibraryWorkspaceView.SubTabAll;
    private string _lastSyncText = "· Synced --:--:--";
    private int _lastBlueprintCount;
    private int _lastCommunityPortCount;
    private int _lastModCount;
    private string _lastBackgroundSnapshotKey = "";
    private bool _sidebarCollapsed;
    private bool _refreshInFlight;
    private long _scanGeneration;
    private bool _isNavigatingBack;
    private bool _isInitialized;
    private PixelPoint? _lastNormalPosition;
    private Size? _lastNormalSize;
    private DateTime _lastStateStamp;
    private FileSystemWatcher? _stateWatcher;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _autoRunPromptResetTimer;
    private Control? _homeTopbarToolbar;
    private Control? _blueprintsTopbarToolbar;
    private Control? _bugReportsTopbarToolbar;
    private Control? _gddsTopbarToolbar;

    public MainWindow() : this(null, null, null) { }

    public MainWindow(string? initialPlatform, string? initialGame, string? explicitHubRoot)
    {
        InitializeComponent();
        LinuxFramelessWindowHelper.Apply(this, WindowRootPanel, WindowOuterBorder);
        MountWorkspaceTopbarToolbars();
        TryLoadWindowIcon();
        _gameMoreOptionsFlyout.Opening += OnMoreOptionsFlyoutOpening;
        GameMoreOptionsBtn.Flyout = _gameMoreOptionsFlyout;

        _hubRoot = PlatformRegistry.ResolveHubRoot(explicitHubRoot);
        string exeDir = System.IO.Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (string.IsNullOrEmpty(exeDir)) exeDir = _hubRoot;
        string pipelineDir = System.IO.Path.Combine(_hubRoot, "PC Games", "pipeline");
        _stateFilePath = Directory.Exists(pipelineDir)
            ? System.IO.Path.Combine(pipelineDir, "observer_state.json")
            : System.IO.Path.Combine(exeDir, "golem_state.json");
        _uiMemoryFilePath = System.IO.Path.Combine(exeDir, "golem_ui_state.json");
        _isHeadlessOrTest = !string.IsNullOrWhiteSpace(App.RenderPngPathArg)
            || !string.IsNullOrWhiteSpace(App.RenderPortPngPathArg)
            || App.SelfTestArg;
        _workspaceRegistry = new WorkspaceRegistryService();
        _metadataService = new GameMetadataService(_workspaceRegistry);
        if (!_isHeadlessOrTest)
        {
            _workspaceRegistry.EnsureWorkingEnvironmentDirs();
        }
        _toolchainService = new ToolchainManagerService();
        if (!_isHeadlessOrTest)
        {
            _buildSyncService = new GolemBuildSyncService(_workspaceRegistry, _metadataService);
        }
        _providers = PlatformRegistry.CreateDefaultProviders();

        foreach (IPlatformProvider p in _providers)
        {
            _platformViews[p.Id] = p.CreatePlatformView(HandlePlatformAction);
        }

        WireWorkspaceEvents();
        SettingsWorkspaceHost.Bind(_hubRoot, _workspaceRegistry, _toolchainService, renderNow: false);
        AppSettingsWorkspaceHost.Bind(_workspaceRegistry);

        ObserverUiMemory? savedMemory = _isHeadlessOrTest ? null : TryLoadUiMemory(_uiMemoryFilePath);
        if (savedMemory is not null)
        {
            foreach (var kv in savedMemory.LastGameByPlatform)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    _lastGameByPlatform[kv.Key] = kv.Value;
                }
            }

            if (savedMemory.WindowWidth is double w && !double.IsNaN(w) && w >= MinWidth && w <= 3840)
            {
                Width = Math.Clamp(w, MinWidth, 3840);
            }
            if (savedMemory.WindowHeight is double h && !double.IsNaN(h) && h >= MinHeight && h <= 2160)
            {
                Height = Math.Clamp(h, MinHeight, 2160);
            }
            if (savedMemory.WindowX is int wx && savedMemory.WindowY is int wy && IsWindowPointVisible(wx, wy))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = new PixelPoint(wx, wy);
                _lastNormalPosition = Position;
            }
            _lastNormalSize = new Size(Width, Height);
            _sidebarCollapsed = savedMemory.SidebarCollapsed;
        }

        SetSidebarCollapsed(_sidebarCollapsed, persist: false);

        string? startPlatform = NormalizePlatformId(initialPlatform);
        string? startGame = string.IsNullOrWhiteSpace(initialGame) ? null : initialGame;
        if (startPlatform is null && startGame is null)
        {
            if (savedMemory is not null && NormalizePlatformId(savedMemory.ActivePlatform) is string memPlat)
            {
                startPlatform = memPlat;
                startGame = string.IsNullOrWhiteSpace(savedMemory.ActiveGame) ? null : savedMemory.ActiveGame;
            }
            else if (File.Exists(_stateFilePath))
            {
                TryReadStateFile(out startPlatform, out startGame, out _);
            }
        }
        if (startPlatform is not null && startGame is null && _lastGameByPlatform.TryGetValue(startPlatform, out string? rememberedGame))
        {
            startGame = rememberedGame;
        }

        if (!string.IsNullOrWhiteSpace(startGame) && startPlatform is null)
        {
            // Preserve explicit --game when --platform wasn't specified so cross-platform matching resolves it after scan.
            _initialRequestedGameTitle = startGame;
        }
        _activePlatformId = startPlatform ?? PlatformIds.Ps2;
        _selectedGameTitle = startGame;

        string? startView = NormalizeViewId(App.InitialViewArg);
        _activeViewId = startView ?? ViewHome;
        if (_activeViewId == ViewGameDetail && !string.IsNullOrWhiteSpace(App.InitialViewArg))
        {
            _gameDetailTab = InferGameDetailTabFromViewArg(App.InitialViewArg);
        }
        _projectsSubTab = NormalizeProjectsSubTab(
            startView == ViewHome && !string.IsNullOrWhiteSpace(App.InitialViewArg)
                ? App.InitialViewArg
                : savedMemory?.ActiveProjectsSubTab);
        _referenceSubTab = Views.ReferenceLibraryWorkspaceView.SubTabAll;
        if (_activeViewId != ViewSettings)
        {
            _lastNonSettingsViewId = _activeViewId;
        }

        if (_isHeadlessOrTest)
        {
            ScanAndRenderAll(followStateFile: false);
            SelectWorkspaceView(_activeViewId, persist: false);
            ApplyInitialNavigationArgs();
            _isInitialized = true;
        }
        else
        {
            GolemStartupCache? startupCache = StartupCacheService.TryLoad(_workspaceRegistry.GolemRoot, _hubRoot);
            if (startupCache is not null)
            {
                var cachedByPlat = StartupCacheService.BuildByPlatformMap(_providers, startupCache.Records);
                ApplyScannedGames(
                    cachedByPlat,
                    startupCache.Records,
                    startupCache.ReferenceEntries,
                    ("", []),
                    startupCache.BugReports,
                    followStateFile: false,
                    isBackgroundPoll: false,
                    skipAiContextWrite: true,
                    precomputedBlueprintCount: startupCache.BlueprintCount,
                    deferHiddenViews: true);
                SetStartupSplashVisible(false);
                TopbarSyncPill.IsVisible = true;
            }
            else
            {
                SetStartupSplashVisible(true);
                TopbarSyncPill.IsVisible = false;
            }

            ModsWorkspaceHost.SetOverlayOnlyMode(true);
            ModsWorkspaceHost.Bind(
                _workspaceRegistry,
                entry => OpenGameDetailForMod(entry),
                () =>
                {
                    _lastModCount = _workspaceRegistry.LoadConfigReadOnly().ModProjects.Count;
                    RebuildUnifiedCatalog(forceCardRebuild: true);
                    WriteAiContextIfInteractive();
                },
                reloadMetrics: false,
                onOpenModScope: entry => OpenGameDetailForMod(entry, initialSubTab: Views.ModDetailWorkspaceView.SubTabScope));
            _lastModCount = _workspaceRegistry.LoadConfigReadOnly().ModProjects.Count;
            SelectWorkspaceView(_activeViewId, persist: false);

            _isInitialized = true;
            PositionChanged += OnWindowPositionChanged;
            Resized += OnWindowResized;
            Closing += OnWindowClosing;

            bool initialLoadStarted = false;
            Opened += (_, _) =>
            {
                if (initialLoadStarted) return;
                initialLoadStarted = true;
                StartWatchers();
                if (_buildSyncService is not null)
                {
                    _ = _buildSyncService.StartAsync();
                }
                _ = RunInitialInteractiveLoadAsync();
            };
        }
    }

    private async Task RunInitialInteractiveLoadAsync()
    {
        await RefreshAsync(followState: false, forcePortRebind: true);
        ApplyInitialNavigationArgs();
        _ = RunStartupCodeSizeBackfillAsync();
    }

    private async Task RunStartupCodeSizeBackfillAsync()
    {
        try
        {
            int updated = await _workspaceRegistry.BackfillMissingCodeSizeEstimatesAsync().ConfigureAwait(false);
            if (updated > 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ScanAndRenderAll(followStateFile: false);
                });
            }
        }
        catch
        {
        }
    }

    private void SetStartupSplashVisible(bool visible)
    {
        StartupSplashOverlay.IsVisible = visible;
        StartupSplashProgressBar.IsIndeterminate = visible;
    }

    private void ApplyInitialNavigationArgs()
    {
        if (!string.IsNullOrWhiteSpace(_initialRequestedGameTitle))
        {
            UnifiedGameEntry? crossPlatMatch = FindUnifiedGameByTitleOrPlatform(null, _initialRequestedGameTitle);
            if (crossPlatMatch is not null)
            {
                _selectedUnifiedGame = crossPlatMatch;
                _activePlatformId = crossPlatMatch.Platform;
                _selectedGameTitle = crossPlatMatch.Snapshot?.Title ?? crossPlatMatch.RawTitle;
                _activeSnapshot = crossPlatMatch.Snapshot;
            }
            _initialRequestedGameTitle = null;
        }
        if (_activeViewId == ViewGameDetail && _selectedUnifiedGame is not null)
        {
            OpenGameDetail(_selectedUnifiedGame, _gameDetailTab, pushHistory: false);
        }
        else if (_activeViewId == ViewGameDetail && _unifiedGames.Count > 0)
        {
            OpenGameDetailForTitleOrSnapshot(_activePlatformId, _selectedGameTitle, _gameDetailTab, pushHistory: false);
        }

        if (!string.IsNullOrWhiteSpace(App.InitialViewArg)
            && App.InitialViewArg.Trim().StartsWith("help:", StringComparison.OrdinalIgnoreCase))
        {
            HelpWorkspaceHost.SelectTopic(App.InitialViewArg.Trim()[5..]);
        }
        else if (!string.IsNullOrWhiteSpace(App.InitialViewArg)
            && TryExtractRefDetailQuery(App.InitialViewArg, out string? refQuery))
        {
            ReferenceLibraryEntry? match = FindReferenceEntryByQuery(refQuery);
            if (match is not null)
            {
                OpenReferenceDetail(match, pushHistory: false);
            }
            else
            {
                SelectWorkspaceView(ViewReferenceLibrary, persist: false);
            }
        }
        else if (!string.IsNullOrWhiteSpace(App.InitialViewArg))
        {
            string trimmedView = App.InitialViewArg.Trim();
            int colonIdx = trimmedView.IndexOf(':');
            if (colonIdx > 0
                && (trimmedView.StartsWith("port:", StringComparison.OrdinalIgnoreCase)
                    || trimmedView.StartsWith("pcport:", StringComparison.OrdinalIgnoreCase))
                && int.TryParse(trimmedView[(colonIdx + 1)..], out int portTabIdx))
            {
                PortWorkspaceHost.SelectTab(portTabIdx);
            }
            else if (colonIdx > 0 && trimmedView.StartsWith("toolchain:", StringComparison.OrdinalIgnoreCase))
            {
                SettingsWorkspaceHost.SelectScope(trimmedView[(colonIdx + 1)..]);
            }
        }

        if (App.InitialStepArg.HasValue && GetActiveCanvas() is Views.KfCanvasView initialCanvas)
        {
            initialCanvas.SelectStep(App.InitialStepArg.Value, userInitiated: true);
        }
    }

    private void OnTopNewGameClicked(object? sender, RoutedEventArgs e)
        => _ = TriggerNewGameSmartIntakeAsync();

    private async Task TriggerNewGameSmartIntakeAsync()
    {
        SmartPickedPath? picked = await SmartPathPicker.PickFolderOrFileAsync(
            this,
            "New Game — Select a Game Folder or Any File Inside It");
        if (picked is null || string.IsNullOrWhiteSpace(picked.FullPath))
        {
            return;
        }

        try
        {
            SmartGameIntakePlan plan = await Task.Run(() =>
                SmartGameIntakeService.Extrapolate(picked.FullPath, _workspaceRegistry, _referenceEntries, _resolvedProjects));

            if (plan.Kind == SmartGameIntakeKind.Collection && plan.CollectionScan is not null)
            {
                WorkspaceWorkspaceHost.ShowSmartCollectionScanResult(plan.CollectionScan);
                return;
            }

            if (plan.Kind == SmartGameIntakeKind.Unrecognized)
            {
                WorkspaceWorkspaceHost.ShowExternalNotice("No Game Detected", plan.SummaryNote);
                return;
            }

            SmartGameIntakeOutcome outcome = await Task.Run(() =>
                SmartGameIntakeService.ApplySinglePlan(_workspaceRegistry, plan));

            ScanAndRenderAll(followStateFile: false);
            RebuildUnifiedCatalog(forceCardRebuild: true);

            UnifiedGameEntry? added = _unifiedGames.FirstOrDefault(g =>
                string.Equals(g.GameKey, outcome.GameKey, StringComparison.OrdinalIgnoreCase))
                ?? FindUnifiedGameByTitleOrPlatform(outcome.Platform, outcome.Title);

            if (added is not null)
            {
                OpenGameDetail(added, Views.GameDetailWorkspaceView.TabInfo);
                GameDetailWorkspaceHost.ShowHeaderActionFeedback($"Added as {outcome.KindLabel} ✓ — edit info anytime");
                _ = AutoScrapeImportedGameAsync(added);
            }
        }
        catch (Exception ex)
        {
            WorkspaceWorkspaceHost.ShowExternalNotice("Could Not Add Game", ex.Message);
        }
    }

    private void OpenCommunityPortModalOverlay()
    {
        HomeWorkspaceHost.BindForCommunityPortModal(
            _workspaceRegistry,
            _referenceEntries,
            _resolvedProjects,
            () => ScanAndRenderAll(followStateFile: false));
        HomeWorkspaceHost.SetOverlayOnlyMode(true);
        _ = HomeWorkspaceHost.TriggerConnectCommunityPortAsync();
    }

    private async Task OpenModsModalOverlayAsync(Func<Task> openAction)
    {
        ModsWorkspaceHost.SetOverlayOnlyMode(true);
        ModsWorkspaceHost.Bind(
            _workspaceRegistry,
            entry => OpenGameDetailForMod(entry),
            () =>
            {
                _lastModCount = _workspaceRegistry.LoadConfigReadOnly().ModProjects.Count;
                RebuildUnifiedCatalog(forceCardRebuild: true);
                WriteAiContextIfInteractive();
            },
            skipIfModalOpen: true,
            reloadMetrics: false,
            onOpenModScope: entry => OpenGameDetailForMod(entry, initialSubTab: Views.ModDetailWorkspaceView.SubTabScope));
        await openAction();
    }

    private async Task<BulkScrapeSummary> ScrapeMissingLibraryAsync(
        IProgress<GameScrapeProgress> progress,
        CancellationToken ct)
    {
        string apiKey = _workspaceRegistry.GetSteamGridDbApiKey();
        BulkScrapeSummary summary = await SteamGridDbService.ScrapeMissingAsync(
            _unifiedGames,
            _metadataService,
            apiKey,
            progress,
            onGameUpdated: _ => Dispatcher.UIThread.Post(() => RebuildUnifiedCatalog(forceCardRebuild: true)),
            ct);
        RebuildUnifiedCatalog(forceCardRebuild: true);
        return summary;
    }

    private async Task ScrapeSingleUnifiedGameAsync(UnifiedGameEntry entry)
    {
        try
        {
            string apiKey = _workspaceRegistry.GetSteamGridDbApiKey();
            await SteamGridDbService.ScrapeSingleGameAsync(entry, _metadataService, apiKey, manualScrape: true);
            RebuildUnifiedCatalog(forceCardRebuild: true);
        }
        catch
        {
        }
    }

    private async Task AutoScrapeImportedGameAsync(UnifiedGameEntry entry)
    {
        if (_isHeadlessOrTest) return;
        if (!entry.NeedsCoverScrape && !entry.NeedsMetadataScrape) return;
        try
        {
            string apiKey = _workspaceRegistry.GetSteamGridDbApiKey();
            await SteamGridDbService.ScrapeSingleGameAsync(entry, _metadataService, apiKey, manualScrape: false);
            await Dispatcher.UIThread.InvokeAsync(() => RebuildUnifiedCatalog(forceCardRebuild: true));
        }
        catch
        {
        }
    }

    private void TryLoadWindowIcon()
    {
        try
        {
            using Stream s = AssetLoader.Open(new Uri("avares://Kiln/Assets/kiln.ico"));
            Icon = new WindowIcon(s);
        }
        catch { }
    }

    private void WireWorkspaceEvents()
    {
        PortWorkspaceHost.SettingsSaved += () => _ = RefreshAsync(followState: false, forcePortRebind: false);
        PortWorkspaceHost.GeneratePromptRequested += async snap =>
        {
            string? notes = null;
            try { notes = _workspaceRegistry.GetLlmNotes(); } catch { }
            bool downloadAsNeeded = _workspaceRegistry.GetDownloadToolsAsNeeded();
            string prompt = FullRunPromptService.BuildPcPortPrompt(snap, _hubRoot, _toolchainService, notes, downloadAsNeeded);
            try
            {
                if (Clipboard is not null)
                {
                    await Clipboard.SetTextAsync(prompt);
                    PortWorkspaceHost.ShowActionFeedback("Copied PC Port prompt ✓");
                    ShowPromptCopiedFeedback("Copied PC Port prompt ✓");
                }
            }
            catch { }
        };
        foreach (Control view in _platformViews.Values)
        {
            if (view is Views.ICanvasHost host)
            {
                host.CanvasView.OpenDecompRequested += snap =>
                {
                    string? dir = ResolveDecompExplorerDir(snap);
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        OpenExistingFolderInExplorer(dir);
                    }
                    else
                    {
                        host.CanvasView.ShowActionFeedback("Decomp folder not found");
                    }
                };
                host.CanvasView.ActionFeedbackRequested += msg => GameDetailWorkspaceHost.ShowHeaderActionFeedback(msg);
                host.CanvasView.GeneratePromptRequested += async snap =>
                {
                    string? notes = null;
                    try { notes = _workspaceRegistry.GetLlmNotes(); } catch { }
                    bool downloadAsNeeded = _workspaceRegistry.GetDownloadToolsAsNeeded();
                    string prompt = FullRunPromptService.BuildDecompPrompt(snap, _hubRoot, _toolchainService, notes, downloadAsNeeded);
                    try
                    {
                        if (Clipboard is not null)
                        {
                            await Clipboard.SetTextAsync(prompt);
                            host.CanvasView.ShowActionFeedback("Copied Decomp prompt ✓");
                            ShowPromptCopiedFeedback("Copied Decomp prompt ✓");
                        }
                    }
                    catch { }
                };
            }
        }
        PortWorkspaceHost.OpenModdedRequested += snap =>
        {
            ModProjectEntry? linkedMod = FindLinkedModForSnapshot(snap);
            if (linkedMod is not null)
            {
                if (_activeViewId == ViewGameDetail)
                {
                    PushNavHistory();
                    GameDetailWorkspaceHost.SelectTab(Views.GameDetailWorkspaceView.TabMods);
                }
                else
                {
                    OpenGameDetailForMod(linkedMod);
                }
            }
            else
            {
                OpenPrepareModForProject(snap);
            }
        };
        ModDetailWorkspaceHost.OpenVanillaRequested += mod =>
        {
            if (_activeViewId == ViewGameDetail)
            {
                PushNavHistory();
                GameDetailWorkspaceHost.SelectTab(Views.GameDetailWorkspaceView.TabPcPort);
                return;
            }
            ResolvedProjectRecord? target = FindLinkedProjectForMod(mod);
            if (target is not null)
            {
                OpenGameDetailForTitleOrSnapshot(target.Platform, target.Title, Views.GameDetailWorkspaceView.TabPcPort);
            }
        };
        BugReportsWorkspaceHost.ReportsChanged += () =>
        {
            ScanAndRenderAll(followStateFile: false);
            AppSettingsWorkspaceHost.RefreshBugArchiveUi();
        };
        BugReportsWorkspaceHost.OpenGameRequested += (platId, title) =>
        {
            OpenGameDetailForTitleOrSnapshot(platId, title, Views.GameDetailWorkspaceView.TabPcPort);
        };
        HelpWorkspaceHost.BeforeTopicNavigate += PushNavHistory;
        WorkspaceWorkspaceHost.WorkspaceChanged += () =>
        {
            ScanAndRenderAll(followStateFile: false);
            WriteAiContextIfInteractive();
        };
        WorkspaceWorkspaceHost.OpenGameRequested += (platId, title) =>
        {
            OpenGameDetailForTitleOrSnapshot(platId, title, Views.GameDetailWorkspaceView.TabDecomp);
        };
        WorkspaceWorkspaceHost.OpenSettingsRequested += () =>
        {
            PushNavHistory();
            SelectWorkspaceView(ViewSettings, persist: true);
        };
        SettingsWorkspaceHost.ToolchainChanged += () =>
        {
            _cachedMissingDeps = null;
            BindActiveWorkspace();
            WriteAiContextIfInteractive();
        };
        AppSettingsWorkspaceHost.SettingsChanged += () =>
        {
            LibraryHomeWorkspaceHost.SetHideFinishedGames(_workspaceRegistry.GetHideFinishedGames());
            BindActiveWorkspace();
            WriteAiContextIfInteractive();
        };
        AppSettingsWorkspaceHost.OpenToolchainRequested += () =>
        {
            PushNavHistory();
            SelectWorkspaceView(ViewToolchain, persist: true);
        };
        AppSettingsWorkspaceHost.ScrapeMissingRequested += ScrapeMissingLibraryAsync;
        AppSettingsWorkspaceHost.ResolveBugArchiveStats = () => PortBugReportService.GetArchiveStats(_resolvedProjects);
        AppSettingsWorkspaceHost.ClearBugArchiveRequested = () =>
        {
            var res = PortBugReportService.ClearAllArchives(_resolvedProjects);
            ScanAndRenderAll(followStateFile: false);
            return res;
        };
        AppSettingsWorkspaceHost.ResolveSendTargets = () => _buildSyncService?.GetAvailableSendTargets() ?? [];
        AppSettingsWorkspaceHost.SendAllSavesRequested += async (peerId, progress, ct) =>
        {
            if (_buildSyncService is null)
            {
                throw new InvalidOperationException("Kiln sync service is unavailable.");
            }
            List<HandheldSendTarget> targets = _buildSyncService.GetAvailableSendTargets();
            HandheldSendTarget? target = !string.IsNullOrWhiteSpace(peerId)
                ? targets.FirstOrDefault(t => string.Equals(t.PeerId, peerId, StringComparison.OrdinalIgnoreCase))
                : targets.FirstOrDefault();
            if (target is null)
            {
                throw new InvalidOperationException("No linked handheld device found. Link a handheld first in the Handheld tab.");
            }
            return await _buildSyncService.SendAllSavesToTargetAsync(_resolvedProjects, target, progress, ct);
        };
        AppSettingsWorkspaceHost.RefreshGolemPlayPairingUi();

        LibraryHomeWorkspaceHost.GameOpened += (entry, tab) => OpenGameDetail(entry, tab);
        LibraryHomeWorkspaceHost.OpenToolchainRequested += targetScope =>
        {
            PushNavHistory();
            SettingsWorkspaceHost.SelectScope(targetScope);
            SelectWorkspaceView(ViewToolchain, persist: true);
        };
        LibraryHomeWorkspaceHost.ConnectGameRequested += () => _ = TriggerNewGameSmartIntakeAsync();
        LibraryHomeWorkspaceHost.ScrapeSingleRequested += entry => _ = ScrapeSingleUnifiedGameAsync(entry);
        LibraryHomeWorkspaceHost.CustomCoverUploaded += (entry, path) =>
        {
            try
            {
                _metadataService.ImportCustomCover(entry.GameKey, path);
                RebuildUnifiedCatalog(forceCardRebuild: true);
            }
            catch { }
        };
        LibraryHomeWorkspaceHost.OpenLocationRequested += entry =>
        {
            if (entry.Snapshot is not null)
            {
                OpenProjectLocationInExplorer(entry.Snapshot);
            }
            else if (entry.CommunityPort is not null && Directory.Exists(entry.CommunityPort.InstallPath))
            {
                OpenExistingFolderInExplorer(entry.CommunityPort.InstallPath);
            }
            else if (entry.Mods.Count > 0 && Directory.Exists(entry.Mods[0].WorkspaceRoot))
            {
                OpenExistingFolderInExplorer(entry.Mods[0].WorkspaceRoot);
            }
        };
        LibraryHomeWorkspaceHost.SetFinishedRequested += (entry, isFinished) =>
        {
            if (isFinished && Views.LibraryHomeWorkspaceView.IsCustomPlayableLabel(entry.CustomCardLabel))
            {
                GameMetadataRecord rec = _metadataService.GetOrCreate(entry.GameKey);
                rec.CustomCardLabel = null;
                _metadataService.SaveRecord(rec);
                entry.Metadata = rec;
            }
            if (PublishedWorkspaceService.SetPublishedFinished(entry.PublishedRepo, isFinished))
            {
                PublishedWorkspaceService.RefreshPublishedStatusBadges(entry);
                if (!App.SelfTestArg)
                {
                    _ = PublishedWorkspaceService.SyncGitHubRepoChannelTopicsAsync(
                        entry.PublishedRepo,
                        entry.PublishedRepo?.BadgePlayable == true || isFinished,
                        isFinished);
                }
                LibraryHomeWorkspaceHost.ForceRefreshCards();
            }
        };
        LibraryHomeWorkspaceHost.CustomCardLabelChanged += (entry, label) =>
        {
            GameMetadataRecord rec = _metadataService.GetOrCreate(entry.GameKey);
            rec.CustomCardLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
            _metadataService.SaveRecord(rec);
            entry.Metadata = rec;
            if (PublishedWorkspaceService.IsUnifiedDecompPortRepo(entry.PublishedRepo))
            {
                bool isPlayable = Views.LibraryHomeWorkspaceView.IsCustomPlayableLabel(rec.CustomCardLabel)
                    || entry.IsPlayableOnGitHub;
                PublishedWorkspaceService.SetPublishedBadgeFlags(
                    entry.PublishedRepo,
                    playable: isPlayable,
                    finished: null,
                    decompPercent: entry.DecompPercent,
                    pcPortPercent: entry.PcPortPercent);
                if (!App.SelfTestArg)
                {
                    _ = PublishedWorkspaceService.SyncGitHubRepoChannelTopicsAsync(
                        entry.PublishedRepo,
                        isPlayable,
                        entry.PublishedRepo?.BadgeFinished == true || entry.IsPlayableOnGitHub);
                }
            }
            LibraryHomeWorkspaceHost.ForceRefreshCards();
        };

        GameDetailWorkspaceHost.ActiveTabChanged += tab =>
        {
            _gameDetailTab = tab;
            UpdateTopbarHeader();
        };
        GameDetailWorkspaceHost.MetadataChanged += () => RebuildUnifiedCatalog(forceCardRebuild: true, refreshDetailHost: false);
        GameDetailWorkspaceHost.ConnectGameRequested += () => _ = WorkspaceWorkspaceHost.TriggerConnectGamesAsync();
        GameDetailWorkspaceHost.RegisterCommunityPortRequested += OpenCommunityPortModalOverlay;
        GameDetailWorkspaceHost.PrepareModRequested += snap =>
        {
            if (snap is not null)
            {
                OpenPrepareModForProject(snap);
            }
        };
        GameDetailWorkspaceHost.ConnectModRequested += entry =>
        {
            _ = OpenModsModalOverlayAsync(async () =>
            {
                await ModsWorkspaceHost.TriggerConnectGameModalAsync();
            });
        };
        GameDetailWorkspaceHost.SpawnModFromCommunityPortRequested += cp => OpenCreateModFromCommunityPort(cp);
        GameDetailWorkspaceHost.GenerateDecompPromptRequested += async snap =>
        {
            string? notes = null;
            try { notes = _workspaceRegistry.GetLlmNotes(); } catch { }
            bool downloadAsNeeded = _workspaceRegistry.GetDownloadToolsAsNeeded();
            string prompt = FullRunPromptService.BuildDecompPrompt(snap, _hubRoot, _toolchainService, notes, downloadAsNeeded);
            try
            {
                if (Clipboard is not null)
                {
                    await Clipboard.SetTextAsync(prompt);
                    GameDetailWorkspaceHost.ShowHeaderActionFeedback("Copied Decomp Prompt ✓");
                    ShowPromptCopiedFeedback("Copied Decomp Prompt ✓");
                }
            }
            catch { }
        };
        GameDetailWorkspaceHost.GeneratePcPortPromptRequested += async snap =>
        {
            string? notes = null;
            try { notes = _workspaceRegistry.GetLlmNotes(); } catch { }
            bool downloadAsNeeded = _workspaceRegistry.GetDownloadToolsAsNeeded();
            string prompt = FullRunPromptService.BuildPcPortPrompt(snap, _hubRoot, _toolchainService, notes, downloadAsNeeded);
            try
            {
                if (Clipboard is not null)
                {
                    await Clipboard.SetTextAsync(prompt);
                    GameDetailWorkspaceHost.ShowHeaderActionFeedback("Copied PC Port Prompt ✓");
                    ShowPromptCopiedFeedback("Copied PC Port Prompt ✓");
                }
            }
            catch { }
        };
        GameDetailWorkspaceHost.OpenReferenceRequested += entry => OpenReferenceDetail(entry);

        HomeWorkspaceHost.CommunityPortModalClosed += () => RebuildUnifiedCatalog(forceCardRebuild: true);
        ModsWorkspaceHost.OverlayModalClosed += () => RebuildUnifiedCatalog(forceCardRebuild: true);

        ModDetailWorkspaceHost.ProjectChanged += () =>
        {
            RebuildUnifiedCatalog(forceCardRebuild: true);
            UpdateSidebarVisuals();
            WriteAiContextIfInteractive();
        };
        BlueprintsWorkspaceHost.BlueprintsChanged += () =>
        {
            NavBlueprintsCountText.Text = BlueprintsWorkspaceHost.BlueprintCount.ToString();
            WriteAiContextIfInteractive();
        };
        PortWorkspaceHost.PushToHandheldRequested += snap =>
        {
            PushNavHistory();
            HandheldWorkspaceHost.Bind(_workspaceRegistry, _buildSyncService, _resolvedProjects, snap.Title);
            SelectWorkspaceView(ViewHandheld, persist: true);
        };
        PortWorkspaceHost.ResolveHandheldTargets = () => (_buildSyncService?.GetAvailableSendTargets() ?? [])
            .Select(t => (t.PeerId, (t.IsPrimary ? "★ " : "") + (t.IsOnline ? $"{t.Alias} (Online)" : $"{t.Alias} (Paired)")))
            .ToList();
        PortWorkspaceHost.SendSavesToHandheldRequested += async (snap, peerId) =>
        {
            if (_buildSyncService is null)
            {
                return "Handheld sync service is unavailable.";
            }
            List<HandheldSendTarget> targets = _buildSyncService.GetAvailableSendTargets();
            HandheldSendTarget? target = !string.IsNullOrWhiteSpace(peerId)
                ? targets.FirstOrDefault(t => string.Equals(t.PeerId, peerId, StringComparison.OrdinalIgnoreCase))
                : targets.FirstOrDefault();
            if (target is null)
            {
                return "No linked handheld found — link a device in the Handheld tab.";
            }
            ResolvedProjectRecord? proj = _resolvedProjects.FirstOrDefault(p =>
                string.Equals(p.Snapshot.Title, snap.Title, StringComparison.OrdinalIgnoreCase));
            if (proj is null)
            {
                return "Project not found in workspace.";
            }
            SaveSendGameResult res = await _buildSyncService.SendSavesToTargetAsync(proj, target);
            if (res.SkippedEmpty) return res.Message;
            if (res.Status == SaveSyncStatus.ConflictHeld)
            {
                return $"Staged as conflict on {target.Alias} — open Saves on handheld to Accept or Keep Local.";
            }
            if (res.Status == SaveSyncStatus.Identical)
            {
                return $"Saves already match on {target.Alias} ✓";
            }
            if (res.Success)
            {
                return $"Sent saves to {target.Alias} ✓";
            }
            return $"Send failed ({target.Alias}): {res.Message}";
        };
        HandheldWorkspaceHost.ProjectsRefreshRequested += () => ScanAndRenderAll(followStateFile: false);
        HandheldWorkspaceHost.DetailViewStateChanged += UpdateBackButtonState;
        if (_buildSyncService is not null)
        {
            _buildSyncService.PeersChanged += () => Dispatcher.UIThread.Post(() =>
            {
                UpdateHandheldPeerBadge();
                AppSettingsWorkspaceHost.RefreshGolemPlayPairingUi();
            });
            _buildSyncService.PairingChanged += () => Dispatcher.UIThread.Post(() =>
            {
                UpdateHandheldPeerBadge();
                AppSettingsWorkspaceHost.RefreshGolemPlayPairingUi();
            });
            _buildSyncService.BugBundleReceived += _ => Dispatcher.UIThread.Post(() =>
            {
                ScanAndRenderAll(followStateFile: false);
            });
        }
    }

    public void HandleExternalSummon(string? platform, string? game, bool focus, string? view = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            string? norm = NormalizePlatformId(platform);
            if (norm is not null)
            {
                _activePlatformId = norm;
            }
            if (!string.IsNullOrWhiteSpace(game))
            {
                _selectedGameTitle = game;
            }
            string? normView = NormalizeViewId(view);
            if (normView is not null)
            {
                _activeViewId = normView;
                if (normView == ViewGameDetail && !string.IsNullOrWhiteSpace(view))
                {
                    _gameDetailTab = InferGameDetailTabFromViewArg(view);
                }
                if (normView == ViewReferenceLibrary)
                {
                    _referenceSubTab = Views.ReferenceLibraryWorkspaceView.SubTabAll;
                }
                if (normView != ViewSettings)
                {
                    _lastNonSettingsViewId = normView;
                }
            }

            ScanAndRenderAll(followStateFile: norm is null && string.IsNullOrWhiteSpace(game));
            if (_activeViewId == ViewGameDetail && _unifiedGames.Count > 0)
            {
                OpenGameDetailForTitleOrSnapshot(_activePlatformId, _selectedGameTitle, _gameDetailTab, pushHistory: false);
            }
            else
            {
                SelectWorkspaceView(_activeViewId, persist: true);
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            if (focus)
            {
                Activate();
            }
        });
    }

    private (Dictionary<string, IReadOnlyList<GameCanvasSnapshot>> ByPlatform, List<ResolvedProjectRecord> AllRecords) ScanProvidersSnapshot()
        => _workspaceRegistry.ResolveAllProjects(_hubRoot, _providers);

    private void ScanAndRenderAll(bool followStateFile)
    {
        Interlocked.Increment(ref _scanGeneration);
        var (byPlat, records) = ScanProvidersSnapshot();
        List<ReferenceLibraryEntry> refEntries = _workspaceRegistry.ScanReferenceLibrary();
        var missingDeps = _toolchainService.GetMissingRequiredForPlatform(null, _hubRoot);
        List<PortBugReportItem> bugReports = PortBugReportService.ScanAllProjects(records);
        ApplyScannedGames(
            byPlat,
            records,
            refEntries,
            missingDeps,
            bugReports,
            followStateFile,
            isBackgroundPoll: false,
            skipAiContextWrite: false);
    }

    private void ApplyScannedGames(
        Dictionary<string, IReadOnlyList<GameCanvasSnapshot>> scanned,
        List<ResolvedProjectRecord> records,
        List<ReferenceLibraryEntry> referenceEntries,
        (string TargetScope, IReadOnlyList<ToolchainToolDef> Missing) missingDeps,
        List<PortBugReportItem> bugReports,
        bool followStateFile,
        bool isBackgroundPoll,
        bool skipAiContextWrite,
        int? precomputedBlueprintCount = null,
        List<BlueprintItem>? preScannedBlueprints = null,
        int? precomputedCommunityPortCount = null,
        int? precomputedModCount = null,
        bool deferHiddenViews = false,
        bool? forceCardRebuild = null)
    {
        _resolvedProjects = records;
        _referenceEntries = referenceEntries;
        _cachedMissingDeps = missingDeps;
        _cachedBugReports = bugReports;
        if (preScannedBlueprints is not null)
        {
            _cachedBlueprints = preScannedBlueprints;
        }
        if (followStateFile && TryReadStateFile(out string? stPlatform, out string? stGame, out _))
        {
            if (stPlatform is not null) _activePlatformId = stPlatform;
            if (!string.IsNullOrWhiteSpace(stGame)) _selectedGameTitle = stGame;
        }

        int totalCount = 0;
        int pcPortsListCount = 0;
        foreach (IPlatformProvider p in _providers)
        {
            IReadOnlyList<GameCanvasSnapshot> list = scanned.GetValueOrDefault(p.Id, []);
            _gamesByPlatform[p.Id] = list;
            totalCount += list.Count;
            foreach (GameCanvasSnapshot snap in list)
            {
                if (Views.HomeWorkspaceView.IsInPcPortsList(p.Id, snap))
                {
                    pcPortsListCount++;
                }
            }
        }

        int communityPortCount = precomputedCommunityPortCount ?? CommunityPortService.GetCommunityPorts(_workspaceRegistry).Count;
        int bpCount = precomputedBlueprintCount ?? preScannedBlueprints?.Count ?? BlueprintService.ScanBlueprints(_workspaceRegistry.BlueprintsRoot).Count;
        int modCount = precomputedModCount ?? _workspaceRegistry.LoadConfigReadOnly().ModProjects.Count;
        _lastBlueprintCount = bpCount;
        _lastCommunityPortCount = communityPortCount;
        _lastModCount = modCount;
        NavReferenceCountText.Text = _referenceEntries.Count.ToString();
        NavBlueprintsCountText.Text = bpCount.ToString();

        if (!_gamesByPlatform.ContainsKey(_activePlatformId))
        {
            _activePlatformId = _providers[0].Id;
        }

        RebuildUnifiedCatalog(forceCardRebuild: forceCardRebuild ?? !isBackgroundPoll, refreshDetailHost: false);
        UpdateSidebarVisuals();
        SyncActiveGame(isBackgroundPoll: isBackgroundPoll, skipUnifiedCatalog: true, deferHiddenViews: deferHiddenViews);
        if (!skipAiContextWrite)
        {
            WriteAiContextIfInteractive();
        }
        _lastSyncText = $"· Synced {DateTime.Now:HH:mm:ss}";
        SettingsWorkspaceHost.UpdateSyncStatus(_lastSyncText);
    }

    private void RebuildUnifiedCatalog(bool forceCardRebuild = false, bool refreshDetailHost = true)
    {
        GolemWorkspaceConfig cfg = _workspaceRegistry.LoadConfigReadOnly();
        _unifiedGames = GameLibraryService.BuildUnifiedCatalog(
            _resolvedProjects,
            cfg.CommunityPorts,
            cfg.ModProjects,
            _metadataService,
            _referenceEntries);
        PublishedWorkspaceService.AttachPublishedRepos(_workspaceRegistry.GolemRoot, _unifiedGames);
        _lastCommunityPortCount = cfg.CommunityPorts.Count;
        _lastModCount = cfg.ModProjects.Count;
        NavHomeCountText.Text = _unifiedGames.Count.ToString();

        LibraryHomeWorkspaceHost.Bind(
            _unifiedGames,
            _metadataService,
            _cachedMissingDeps,
            cfg.DownloadToolsAsNeeded,
            forceRebuild: forceCardRebuild,
            synchronousImageDecode: _isHeadlessOrTest,
            hideFinishedGames: cfg.HideFinishedGames);

        if (refreshDetailHost && _selectedUnifiedGame is not null)
        {
            UnifiedGameEntry? refreshed = _unifiedGames.FirstOrDefault(g =>
                string.Equals(g.GameKey, _selectedUnifiedGame.GameKey, StringComparison.OrdinalIgnoreCase));
            if (refreshed is not null)
            {
                _selectedUnifiedGame = refreshed;
                if (_activeViewId == ViewGameDetail)
                {
                    Control? platView = _platformViews.GetValueOrDefault(refreshed.Platform);
                    GameDetailWorkspaceHost.Bind(
                        refreshed,
                        _workspaceRegistry,
                        _metadataService,
                        platView,
                        preferredTab: null,
                        preserveActiveMod: true);
                }
            }
        }
    }

    private void WriteAiContextIfInteractive()
    {
        if (_isHeadlessOrTest) return;
        try
        {
            StartupCacheService.Save(
                _workspaceRegistry.GolemRoot,
                _hubRoot,
                _resolvedProjects,
                _referenceEntries,
                _cachedBugReports ?? [],
                _lastBlueprintCount);
            _workspaceRegistry.WriteAiContextSnapshot(
                _hubRoot,
                _toolchainService,
                _resolvedProjects,
                _activePlatformId,
                _selectedGameTitle,
                _activeViewId,
                precomputedReferences: _referenceEntries,
                computeLiveModDiffs: false);
        }
        catch { }
    }

    private void SyncActiveGame(bool isBackgroundPoll = false, bool skipUnifiedCatalog = false, bool deferHiddenViews = false)
    {
        IPlatformProvider provider = _providers.First(p => string.Equals(p.Id, _activePlatformId, StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<GameCanvasSnapshot> games = _gamesByPlatform.GetValueOrDefault(_activePlatformId, []);

        int selIndex = 0;
        if (!string.IsNullOrWhiteSpace(_selectedGameTitle))
        {
            for (int i = 0; i < games.Count; i++)
            {
                if (games[i].Title.Contains(_selectedGameTitle, StringComparison.OrdinalIgnoreCase)
                    || _selectedGameTitle.Contains(games[i].Title, StringComparison.OrdinalIgnoreCase))
                {
                    selIndex = i;
                    break;
                }
            }
        }
        else if (_activePlatformId == PlatformIds.Ps2)
        {
            int erIdx = -1;
            for (int i = 0; i < games.Count; i++)
            {
                if (games[i].Title.Contains("Eternal Ring", StringComparison.OrdinalIgnoreCase))
                {
                    erIdx = i;
                    break;
                }
            }
            if (erIdx >= 0) selIndex = erIdx;
        }

        BindGameContent(provider, games, selIndex, isBackgroundPoll, skipUnifiedCatalog, deferHiddenViews);
    }

    private void BindGameContent(
        IPlatformProvider provider,
        IReadOnlyList<GameCanvasSnapshot> games,
        int selIndex,
        bool isBackgroundPoll = false,
        bool skipUnifiedCatalog = false,
        bool deferHiddenViews = false)
    {
        Control platformView = _platformViews[provider.Id];
        if (!ReferenceEquals(PlatformViewHost.Content, platformView))
        {
            PlatformViewHost.Content = platformView;
        }

        if (games.Count == 0 || selIndex < 0 || selIndex >= games.Count)
        {
            _activeSnapshot = null;
            UpdateTopbarHeader();
            BindActiveWorkspace(isBackgroundPoll, skipUnifiedCatalog, deferHiddenViews);
            return;
        }

        GameCanvasSnapshot active = games[selIndex];
        _activeSnapshot = active;
        _selectedGameTitle = active.Title;
        _lastGameByPlatform[provider.Id] = active.Title;

        if ((!isBackgroundPoll && !deferHiddenViews) || _activeViewId == ViewGameDetail)
        {
            provider.BindSnapshot(platformView, active);
        }
        UpdateTopbarHeader();
        BindActiveWorkspace(isBackgroundPoll, skipUnifiedCatalog, deferHiddenViews);
    }

    private void BindActiveWorkspace(
        bool isBackgroundPoll = false,
        bool skipUnifiedCatalog = false,
        bool deferHiddenViews = false,
        bool resetBugReportSelection = false)
    {
        if (!skipUnifiedCatalog && (!isBackgroundPoll || _activeViewId == ViewHome || _activeViewId == ViewGameDetail))
        {
            RebuildUnifiedCatalog(forceCardRebuild: !isBackgroundPoll, refreshDetailHost: !isBackgroundPoll);
        }
        if ((!isBackgroundPoll && !deferHiddenViews) || _activeViewId == ViewReferenceLibrary)
        {
            ReferenceLibraryWorkspaceHost.Bind(
                _referenceEntries,
                _referenceSubTab,
                () => OpenFolderInExplorer(_workspaceRegistry.ReferenceLibraryRoot),
                () => _ = AddReferenceFolderInteractiveAsync(),
                path =>
                {
                    if (_workspaceRegistry.RemoveReferenceFolder(path))
                    {
                        ScanAndRenderAll(followStateFile: false);
                    }
                },
                entry => OpenReferenceDetail(entry));
        }
        if (_selectedReferenceEntry is not null)
        {
            ReferenceLibraryEntry? refreshed = _referenceEntries.FirstOrDefault(r =>
                string.Equals(r.Path, _selectedReferenceEntry.Path, StringComparison.OrdinalIgnoreCase));
            if (refreshed is not null)
            {
                _selectedReferenceEntry = refreshed;
            }
        }
        WorkspaceWorkspaceHost.Bind(_hubRoot, _workspaceRegistry, _resolvedProjects, skipIfUnchanged: isBackgroundPoll);
        if (_activeViewId != ViewGameDetail && !deferHiddenViews && !isBackgroundPoll)
        {
            PortWorkspaceHost.Bind(_activeSnapshot);
        }
        if ((!isBackgroundPoll && !deferHiddenViews) || _activeViewId == ViewBugReports)
        {
            if (resetBugReportSelection && _isInitialized && _resolvedProjects.Count > 0)
            {
                _cachedBugReports = PortBugReportService.ScanAllProjects(_resolvedProjects);
            }
            BugReportsWorkspaceHost.Bind(
                _resolvedProjects,
                _cachedBugReports,
                skipIfUnchanged: isBackgroundPoll && !resetBugReportSelection,
                selectNewest: resetBugReportSelection);
        }
        else if (_cachedBugReports is not null)
        {
            BugReportsWorkspaceHost.UpdateOpenCountOnly(_cachedBugReports);
        }
        UpdateBugReportsNavBadge(BugReportsWorkspaceHost.OpenReportCount);
        if ((!isBackgroundPoll && !deferHiddenViews) || _activeViewId == ViewBlueprints)
        {
            BlueprintsWorkspaceHost.Bind(
                _workspaceRegistry.GolemRoot,
                _workspaceRegistry.BlueprintsRoot,
                _toolchainService,
                _resolvedProjects.Select(r => r.Snapshot).ToList(),
                _activePlatformId,
                _selectedGameTitle,
                () => _workspaceRegistry.GetLlmNotes(),
                () => _workspaceRegistry.GetDownloadToolsAsNeeded(),
                skipIfUnchanged: isBackgroundPoll,
                preScannedBlueprints: _cachedBlueprints);
            _lastBlueprintCount = BlueprintsWorkspaceHost.BlueprintCount;
            NavBlueprintsCountText.Text = _lastBlueprintCount.ToString();
        }
        _buildSyncService?.UpdateProjects(_resolvedProjects, _unifiedGames);
        if ((!isBackgroundPoll && !deferHiddenViews) || _activeViewId == ViewHandheld)
        {
            HandheldWorkspaceHost.Bind(_workspaceRegistry, _buildSyncService, _resolvedProjects);
        }
        UpdateHandheldPeerBadge();
        SettingsWorkspaceHost.UpdateSyncStatus(_lastSyncText);
        SettingsWorkspaceHost.SetActiveGameSnapshot(_activeSnapshot);
    }

    private void UpdateHandheldPeerBadge()
    {
        int count = _workspaceRegistry.GetPairedPlayDevices().Count;
        NavHandheldPeerBadge.IsVisible = count > 0;
        NavHandheldPeerText.Text = count.ToString();
    }

    private void UpdateBugReportsNavBadge(int openCount)
    {
        NavBugCountBadge.IsVisible = openCount > 0;
        NavBugCountText.Text = openCount.ToString();
    }

    private void SelectWorkspaceView(string viewId, bool persist)
    {
        string norm = NormalizeViewId(viewId) ?? ViewHome;
        _activeViewId = norm;
        if (norm != ViewSettings)
        {
            _lastNonSettingsViewId = norm;
        }

        LibraryHomeWorkspaceHost.IsVisible = norm == ViewHome;
        GameDetailWorkspaceHost.IsVisible = norm == ViewGameDetail;
        HomeWorkspaceHost.IsVisible = false;
        ModsWorkspaceHost.IsVisible = false;
        ReferenceLibraryWorkspaceHost.IsVisible = norm == ViewReferenceLibrary;
        ReferenceDetailWorkspaceHost.IsVisible = norm == ViewReferenceDetail;
        BlueprintsWorkspaceHost.IsVisible = norm == ViewBlueprints;
        BugReportsWorkspaceHost.IsVisible = norm == ViewBugReports;
        HandheldWorkspaceHost.IsVisible = norm == ViewHandheld;
        SettingsWorkspaceHost.IsVisible = norm == ViewToolchain;
        AppSettingsWorkspaceHost.IsVisible = norm == ViewSettings;
        GddsWorkspaceHost.IsVisible = norm == ViewGdds;
        HelpWorkspaceHost.IsVisible = norm == ViewHelp;

        if (norm == ViewGameDetail)
        {
            if (_selectedUnifiedGame is null && _unifiedGames.Count > 0)
            {
                _selectedUnifiedGame = FindUnifiedGameByTitleOrPlatform(_activePlatformId, _selectedGameTitle) ?? _unifiedGames[0];
            }
            if (_selectedUnifiedGame is not null)
            {
                _workspaceRegistry.TryHydrateSnapshotUnits(_selectedUnifiedGame.Snapshot);
                Control? platView = _platformViews.GetValueOrDefault(_selectedUnifiedGame.Platform);
                if (_selectedUnifiedGame.Snapshot is not null
                    && _providers.FirstOrDefault(p => string.Equals(p.Id, _selectedUnifiedGame.Platform, StringComparison.OrdinalIgnoreCase)) is IPlatformProvider activeProv
                    && platView is not null)
                {
                    activeProv.BindSnapshot(platView, _selectedUnifiedGame.Snapshot);
                }
                GameDetailWorkspaceHost.Bind(
                    _selectedUnifiedGame,
                    _workspaceRegistry,
                    _metadataService,
                    platView,
                    preferredTab: _gameDetailTab,
                    preserveActiveMod: true);
            }
        }

        if (norm == ViewToolchain)
        {
            SettingsWorkspaceHost.RefreshToolchainStatus();
        }
        else if (norm == ViewSettings)
        {
            AppSettingsWorkspaceHost.Bind(_workspaceRegistry);
        }
        else if (norm == ViewGdds)
        {
            GddsWorkspaceHost.Bind(_workspaceRegistry.GolemRoot, skipIfUnchanged: true);
        }

        BindActiveWorkspace(isBackgroundPoll: true, resetBugReportSelection: norm == ViewBugReports);
        UpdateSidebarVisuals();
        UpdateBackButtonState();
        if (persist)
        {
            SaveUiMemory();
        }
    }

    private void SetSidebarCollapsed(bool collapsed, bool persist)
    {
        _sidebarCollapsed = collapsed;
        SidebarPanel.Width = collapsed ? 64 : 176;
        SidebarBrandWordmark.IsVisible = !collapsed;
        ExpandedNavPanel.IsVisible = !collapsed;
        MiniNavPanel.IsVisible = collapsed;
        SidebarCollapseText.IsVisible = !collapsed;
        SidebarToggleIcon.Data = Geometry.Parse(collapsed
            ? "M10 6L8.59 7.41 13.17 12l-4.58 4.59L10 18l6-6-6-6z"
            : "M15.41 7.41L14 6l-6 6 6 6 1.41-1.41L10.83 12z");

        if (persist)
        {
            SaveUiMemory();
        }
    }

    private void UpdateSidebarVisuals()
    {
        var activeBg = ParseBrush("#232632", "#232632");
        var activeBorder = ParseBrush("#353A4B", "#353A4B");
        var activeFg = ParseBrush("#FFFFFF", "#FFFFFF");
        var idleFg = ParseBrush("#D4D4D8", "#D4D4D8");
        var miniIdleFg = ParseBrush("#A1A1AA", "#A1A1AA");

        void StyleWorkspaceBtn(Button btn, string id, bool isMini)
        {
            bool active = string.Equals(_activeViewId, id, StringComparison.OrdinalIgnoreCase);
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.BorderBrush = active ? activeBorder : Brushes.Transparent;
            btn.Foreground = active ? activeFg : (isMini ? miniIdleFg : idleFg);
        }

        UpdateGameMoreOptionsButtonState(_activeViewId == ViewGameDetail && _selectedUnifiedGame is not null);

        StyleWorkspaceBtn(NavBugReportsBtn, ViewBugReports, false);
        StyleWorkspaceBtn(NavHandheldBtn, ViewHandheld, false);
        StyleWorkspaceBtn(NavSettingsBtn, ViewToolchain, false);
        StyleWorkspaceBtn(NavAppSettingsBtn, ViewSettings, false);
        StyleWorkspaceBtn(NavGddsBtn, ViewGdds, false);
        StyleWorkspaceBtn(NavHelpBtn, ViewHelp, false);
        StyleWorkspaceBtn(MiniBugReportsBtn, ViewBugReports, true);
        StyleWorkspaceBtn(MiniHandheldBtn, ViewHandheld, true);
        StyleWorkspaceBtn(MiniSettingsBtn, ViewToolchain, true);
        StyleWorkspaceBtn(MiniAppSettingsBtn, ViewSettings, true);
        StyleWorkspaceBtn(MiniGddsBtn, ViewGdds, true);
        StyleWorkspaceBtn(MiniHelpBtn, ViewHelp, true);

        HomeTopActionsPanel.IsVisible = _activeViewId == ViewHome;
        ReferenceTopActionsPanel.IsVisible = _activeViewId == ViewReferenceLibrary;
        BlueprintsTopActionsPanel.IsVisible = _activeViewId == ViewBlueprints;
        BugReportsTopActionsPanel.IsVisible = _activeViewId == ViewBugReports;
        if (_homeTopbarToolbar is not null) _homeTopbarToolbar.IsVisible = _activeViewId == ViewHome;
        if (_blueprintsTopbarToolbar is not null) _blueprintsTopbarToolbar.IsVisible = _activeViewId == ViewBlueprints;
        if (_bugReportsTopbarToolbar is not null) _bugReportsTopbarToolbar.IsVisible = _activeViewId == ViewBugReports;
        if (_gddsTopbarToolbar is not null) _gddsTopbarToolbar.IsVisible = _activeViewId == ViewGdds;

        bool homeActive = _activeViewId is ViewHome or ViewGameDetail;
        bool referenceActive = _activeViewId is ViewReferenceLibrary or ViewReferenceDetail;

        IBrush homeAccent = ParseBrush("#3B82F6", "#3B82F6");
        NavHomeBtn.Background = homeActive ? activeBg : Brushes.Transparent;
        NavHomeBtn.BorderBrush = homeActive ? homeAccent : Brushes.Transparent;
        NavHomeBtn.Foreground = homeActive ? activeFg : idleFg;
        NavHomeCountText.Foreground = homeActive ? ParseBrush("#60A5FA", "#60A5FA") : ParseBrush("#71717A", "#71717A");

        MiniHomeBtn.Background = homeActive ? activeBg : Brushes.Transparent;
        MiniHomeBtn.BorderBrush = homeActive ? homeAccent : Brushes.Transparent;
        MiniHomeBtn.Foreground = homeActive ? activeFg : miniIdleFg;

        IBrush referenceAccent = ParseBrush("#A855F7", "#A855F7");
        NavReferenceBtn.Background = referenceActive ? activeBg : Brushes.Transparent;
        NavReferenceBtn.BorderBrush = referenceActive ? referenceAccent : Brushes.Transparent;
        NavReferenceBtn.Foreground = referenceActive ? activeFg : idleFg;
        NavReferenceCountText.Foreground = referenceActive ? ParseBrush("#C084FC", "#C084FC") : ParseBrush("#71717A", "#71717A");

        MiniReferenceBtn.Background = referenceActive ? activeBg : Brushes.Transparent;
        MiniReferenceBtn.BorderBrush = referenceActive ? referenceAccent : Brushes.Transparent;
        MiniReferenceBtn.Foreground = referenceActive ? activeFg : miniIdleFg;

        bool blueprintsActive = _activeViewId == ViewBlueprints;
        IBrush blueprintsAccent = ParseBrush("#06B6D4", "#06B6D4");
        NavBlueprintsBtn.Background = blueprintsActive ? activeBg : Brushes.Transparent;
        NavBlueprintsBtn.BorderBrush = blueprintsActive ? blueprintsAccent : Brushes.Transparent;
        NavBlueprintsBtn.Foreground = blueprintsActive ? activeFg : idleFg;
        NavBlueprintsCountText.Foreground = blueprintsActive ? ParseBrush("#22D3EE", "#22D3EE") : ParseBrush("#71717A", "#71717A");

        MiniBlueprintsBtn.Background = blueprintsActive ? activeBg : Brushes.Transparent;
        MiniBlueprintsBtn.BorderBrush = blueprintsActive ? blueprintsAccent : Brushes.Transparent;
        MiniBlueprintsBtn.Foreground = blueprintsActive ? activeFg : miniIdleFg;

        UpdateTopbarHeader();
    }

    private void UpdateTopbarHeader()
    {
        UpdateGameMoreOptionsButtonState(_activeViewId == ViewGameDetail && _selectedUnifiedGame is not null);
        TopbarTitleText.Text = "";
    }

    private void OpenCreateModFromCommunityPort(CommunityPortEntry port)
    {
        _ = OpenModsModalOverlayAsync(() =>
        {
            ModsWorkspaceHost.OpenConnectModalForCommunityPort(port, _referenceEntries, _resolvedProjects);
            return Task.CompletedTask;
        });
    }

    private void OnTopRefLinkFolderClicked(object? sender, RoutedEventArgs e)
        => _ = AddReferenceFolderInteractiveAsync();

    private void MountWorkspaceTopbarToolbars()
    {
        Control? Mount(Control? bar)
        {
            if (bar is null) return null;
            bar.IsVisible = false;
            TopbarCenterHost.Children.Add(bar);
            return bar;
        }

        _homeTopbarToolbar = Mount(LibraryHomeWorkspaceHost.TakeTopbarToolbar());
        _blueprintsTopbarToolbar = Mount(BlueprintsWorkspaceHost.TakeTopbarToolbar());
        _bugReportsTopbarToolbar = Mount(BugReportsWorkspaceHost.TakeTopbarToolbar());
        _gddsTopbarToolbar = Mount(GddsWorkspaceHost.TakeTopbarToolbar());
    }

    private void OnTopBlueprintsNewClicked(object? sender, RoutedEventArgs e)
        => BlueprintsWorkspaceHost.OpenNewBlueprintModal();

    private void OnTopBugReportsFolderClicked(object? sender, RoutedEventArgs e)
        => BugReportsWorkspaceHost.OpenReportsFolder();

    public void OpenGameDetail(
        UnifiedGameEntry entry,
        string initialTab = Views.GameDetailWorkspaceView.TabInfo,
        bool pushHistory = true)
    {
        if (pushHistory)
        {
            PushNavHistory();
        }
        _selectedUnifiedGame = entry;
        _gameDetailTab = Views.GameDetailWorkspaceView.NormalizeTabId(initialTab);
        if (!string.IsNullOrWhiteSpace(_selectedGameTitle))
        {
            _lastGameByPlatform[_activePlatformId] = _selectedGameTitle;
        }
        _activePlatformId = entry.Platform;
        _selectedGameTitle = entry.Snapshot?.Title ?? entry.RawTitle;
        _lastGameByPlatform[entry.Platform] = _selectedGameTitle;
        _activeSnapshot = entry.Snapshot;
        _selectedModProject = entry.Mods.FirstOrDefault();
        _workspaceRegistry.TryHydrateSnapshotUnits(entry.Snapshot);

        Control? platView = _platformViews.GetValueOrDefault(entry.Platform);
        if (entry.Snapshot is not null
            && _providers.FirstOrDefault(p => string.Equals(p.Id, entry.Platform, StringComparison.OrdinalIgnoreCase)) is IPlatformProvider prov
            && platView is not null)
        {
            prov.BindSnapshot(platView, entry.Snapshot);
        }

        GameDetailWorkspaceHost.Bind(
            entry,
            _workspaceRegistry,
            _metadataService,
            platView,
            preferredTab: _gameDetailTab,
            preserveActiveMod: false);
        SelectWorkspaceView(ViewGameDetail, persist: false);
    }

    private UnifiedGameEntry? FindUnifiedGameByTitleOrPlatform(string? platformId, string? title)
    {
        if (_unifiedGames.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(title))
        {
            string slug = GameLibraryService.BuildGameKey(title);
            UnifiedGameEntry? match = _unifiedGames.FirstOrDefault(g =>
                string.Equals(g.GameKey, slug, StringComparison.OrdinalIgnoreCase)
                || string.Equals(g.RawTitle, title, StringComparison.OrdinalIgnoreCase)
                || string.Equals(g.DisplayTitle, title, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;

            match = _unifiedGames.FirstOrDefault(g =>
                g.RawTitle.Contains(title, StringComparison.OrdinalIgnoreCase)
                || title.Contains(g.RawTitle, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        if (!string.IsNullOrWhiteSpace(platformId))
        {
            UnifiedGameEntry? platMatch = _unifiedGames.FirstOrDefault(g =>
                string.Equals(g.Platform, platformId, StringComparison.OrdinalIgnoreCase));
            if (platMatch is not null) return platMatch;
        }
        return null;
    }

    private void OpenGameDetailForTitleOrSnapshot(
        string? platformId,
        string? title,
        string initialTab,
        bool pushHistory = true)
    {
        UnifiedGameEntry? match = FindUnifiedGameByTitleOrPlatform(platformId, title) ?? _unifiedGames.FirstOrDefault();
        if (match is not null)
        {
            OpenGameDetail(match, initialTab, pushHistory);
        }
        else
        {
            SelectWorkspaceView(ViewHome, persist: false);
        }
    }

    public void OpenGameDetailForMod(ModProjectEntry entry, bool pushHistory = true, string? initialSubTab = null)
    {
        UnifiedGameEntry? match = _unifiedGames.FirstOrDefault(g =>
            g.Mods.Any(m => string.Equals(m.Id, entry.Id, StringComparison.OrdinalIgnoreCase)));
        if (match is null)
        {
            match = new UnifiedGameEntry
            {
                GameKey = GameLibraryService.BuildGameKey(entry.SourceProjectTitle ?? entry.Title),
                RawTitle = entry.SourceProjectTitle ?? entry.Title,
                Platform = string.IsNullOrWhiteSpace(entry.Platform) ? PlatformIds.Pc : entry.Platform,
                Mods = [entry]
            };
        }
        OpenGameDetail(match, Views.GameDetailWorkspaceView.TabMods, pushHistory);
        if (!string.IsNullOrWhiteSpace(initialSubTab))
        {
            ModDetailWorkspaceHost.SelectSubTab(initialSubTab);
        }
    }

    public void OpenModDetail(ModProjectEntry entry, bool pushHistory = true, string? initialSubTab = null)
        => OpenGameDetailForMod(entry, pushHistory, initialSubTab);

    private void OpenPrepareModForProject(GameCanvasSnapshot snap)
    {
        _ = OpenModsModalOverlayAsync(() =>
        {
            ModsWorkspaceHost.OpenPrepareModalForProject(snap);
            return Task.CompletedTask;
        });
    }

    private void HandlePlatformAction(string actionTag, GameCanvasSnapshot snapshot)
    {
        if (string.Equals(actionTag, "open_port_options", StringComparison.Ordinal))
        {
            PushNavHistory();
            if (_activeViewId == ViewGameDetail)
            {
                GameDetailWorkspaceHost.SelectTab(Views.GameDetailWorkspaceView.TabPcPort);
            }
            else
            {
                OpenGameDetailForTitleOrSnapshot(snapshot.PlatformId, snapshot.Title, Views.GameDetailWorkspaceView.TabPcPort);
            }
        }
    }

    public Views.PortSettingsWindow? CreatePortOptionsWindowForCurrentGame()
        => _activeSnapshot is not null ? new Views.PortSettingsWindow(_activeSnapshot) : null;

    private string? _lastPromptFeedbackViewId;

    private string GetGamePromptMenuHeader()
    {
        string tab = GameDetailWorkspaceHost.ActiveTab;
        if (string.Equals(tab, Views.GameDetailWorkspaceView.TabMods, StringComparison.OrdinalIgnoreCase))
        {
            return "Generate Mod Prompt";
        }
        if (string.Equals(tab, Views.GameDetailWorkspaceView.TabPcPort, StringComparison.OrdinalIgnoreCase))
        {
            return "Generate PC Port Prompt";
        }
        return "Generate Decomp Prompt";
    }

    private MenuItem BuildGeneratePromptMenuItem()
    {
        string tab = GameDetailWorkspaceHost.ActiveTab;
        bool isModTab = string.Equals(tab, Views.GameDetailWorkspaceView.TabMods, StringComparison.OrdinalIgnoreCase);
        bool isPortTab = string.Equals(tab, Views.GameDetailWorkspaceView.TabPcPort, StringComparison.OrdinalIgnoreCase);

        string tip = isModTab
            ? "Copy a focused modding mission prompt pointing at this game's Vanilla/, Modded/, workshop/, and CLI hooks"
            : (isPortTab
                ? "Copy an autonomous PC Port prompt with mandatory first-30-seconds live smoke-testing & auto-fix verification"
                : "Copy an autonomous zero-cheat Stages 0–5 semantic decompilation prompt for this game");

        string accentHex = isModTab ? "#D8B4FE" : (isPortTab ? "#60A5FA" : "#34D399");

        var item = new MenuItem
        {
            Header = GetGamePromptMenuHeader(),
            Foreground = ParseBrush(accentHex, accentHex)
        };
        ToolTip.SetTip(item, tip);
        item.Click += OnCopyGamePromptClicked;
        return item;
    }

    private async void OnCopyGamePromptClicked(object? sender, RoutedEventArgs e)
    {
        UnifiedGameEntry? game = _selectedUnifiedGame;
        if (game is null) return;

        string tab = GameDetailWorkspaceHost.ActiveTab;
        bool isModTab = string.Equals(tab, Views.GameDetailWorkspaceView.TabMods, StringComparison.OrdinalIgnoreCase);
        bool isPortTab = string.Equals(tab, Views.GameDetailWorkspaceView.TabPcPort, StringComparison.OrdinalIgnoreCase);

        ModProjectEntry? activeMod = GameDetailWorkspaceHost.GetActiveModProject();
        GameCanvasSnapshot? snap = game.Snapshot ?? _activeSnapshot;
        if (isModTab && activeMod is null) return;
        if (!isModTab && snap is null) return;

        string? notes = null;
        try
        {
            notes = _workspaceRegistry.GetLlmNotes();
        }
        catch
        {
        }

        string prompt;
        if (isModTab && activeMod is not null)
        {
            ModDiffSummary diff = ModWorkspaceService.ComputeLiveDiff(activeMod);
            prompt = FullRunPromptService.BuildModPrompt(activeMod, diff, _hubRoot, _toolchainService, notes);
        }
        else
        {
            bool downloadAsNeeded = _workspaceRegistry.GetDownloadToolsAsNeeded();
            prompt = isPortTab
                ? FullRunPromptService.BuildPcPortPrompt(snap!, _hubRoot, _toolchainService, notes, downloadAsNeeded)
                : FullRunPromptService.BuildDecompPrompt(snap!, _hubRoot, _toolchainService, notes, downloadAsNeeded);
        }
        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is null)
            {
                return;
            }
            await top.Clipboard.SetTextAsync(prompt);
        }
        catch
        {
            return;
        }

        string badgeText = isModTab
            ? "Copied Mod Prompt ✓"
            : (isPortTab ? "Copied PC Port Prompt ✓" : "Copied Decomp Prompt ✓");
        ShowPromptCopiedFeedback(badgeText);
    }

    private void ShowPromptCopiedFeedback(string label)
    {
        _lastPromptFeedbackViewId = _activeViewId;
        GameMoreOptionsText.Text = label;
        GameMoreOptionsBtn.Background = ParseBrush("#064E3B", "#064E3B");
        GameMoreOptionsBtn.BorderBrush = ParseBrush("#10B981", "#10B981");
        GameMoreOptionsBtn.Foreground = ParseBrush("#D1FAE5", "#D1FAE5");

        _autoRunPromptResetTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2000) };
        _autoRunPromptResetTimer.Tick -= OnGamePromptResetTick;
        _autoRunPromptResetTimer.Tick += OnGamePromptResetTick;
        _autoRunPromptResetTimer.Stop();
        _autoRunPromptResetTimer.Start();
    }

    private void OnGamePromptResetTick(object? sender, EventArgs e)
    {
        _autoRunPromptResetTimer?.Stop();
        _lastPromptFeedbackViewId = null;
        ResetMoreOptionsButtonAppearance();
    }

    private void ResetMoreOptionsButtonAppearance()
    {
        GameMoreOptionsBtn.ClearValue(Button.BackgroundProperty);
        GameMoreOptionsBtn.ClearValue(Button.BorderBrushProperty);
        GameMoreOptionsBtn.ClearValue(Button.ForegroundProperty);
        GameMoreOptionsText.Text = "More Options";
    }

    private void UpdateGameMoreOptionsButtonState(bool visible)
    {
        GameMoreOptionsBtn.IsVisible = visible;
        if (!visible)
        {
            _autoRunPromptResetTimer?.Stop();
            _lastPromptFeedbackViewId = null;
            ResetMoreOptionsButtonAppearance();
            return;
        }

        if (_autoRunPromptResetTimer?.IsEnabled == true
            && !string.Equals(_lastPromptFeedbackViewId, _activeViewId, StringComparison.Ordinal))
        {
            _autoRunPromptResetTimer.Stop();
            _lastPromptFeedbackViewId = null;
            ResetMoreOptionsButtonAppearance();
        }
        else if (_autoRunPromptResetTimer?.IsEnabled != true)
        {
            ResetMoreOptionsButtonAppearance();
        }

        PopulateMoreOptionsFlyout();
    }

    private void OnMoreOptionsFlyoutOpening(object? sender, EventArgs e)
    {
        PopulateMoreOptionsFlyout();
    }

    private void PopulateMoreOptionsFlyout()
    {
        _gameMoreOptionsFlyout.Items.Clear();
        UnifiedGameEntry? game = _selectedUnifiedGame;
        if (game is null) return;

        string activeTab = GameDetailWorkspaceHost.ActiveTab;
        ModProjectEntry? activeMod = GameDetailWorkspaceHost.GetActiveModProject();
        GameCanvasSnapshot? snap = game.Snapshot;

        bool canBuildPrompt = activeTab == Views.GameDetailWorkspaceView.TabMods
            ? activeMod is not null
            : snap is not null;
        if (canBuildPrompt)
        {
            _gameMoreOptionsFlyout.Items.Add(BuildGeneratePromptMenuItem());
            if (activeTab == Views.GameDetailWorkspaceView.TabMods
                && activeMod is not null
                && string.Equals(activeMod.Origin, ModOriginIds.CommunitySdkMod, StringComparison.OrdinalIgnoreCase))
            {
                ModProjectEntry sdkMod = activeMod;
                var appraiseItem = new MenuItem
                {
                    Header = "Copy Appraise Port SDK Prompt",
                    Foreground = ParseBrush("#5EEAD4", "#5EEAD4")
                };
                appraiseItem.Click += async (_, _) =>
                {
                    string? notes = null;
                    try { notes = _workspaceRegistry.GetLlmNotes(); } catch { }
                    string sdkPrompt = FullRunPromptService.BuildAppraisePortSdkPrompt(sdkMod, _hubRoot, notes);
                    try
                    {
                        TopLevel? top = TopLevel.GetTopLevel(this);
                        if (top?.Clipboard is not null)
                        {
                            await top.Clipboard.SetTextAsync(sdkPrompt);
                            ShowPromptCopiedFeedback("Copied Appraise SDK ✓");
                        }
                    }
                    catch { }
                };
                _gameMoreOptionsFlyout.Items.Add(appraiseItem);
            }
            if (activeTab == Views.GameDetailWorkspaceView.TabPcPort && !game.IsNativePc)
            {
                var verifyPortItem = new MenuItem
                {
                    Header = "Verify Port",
                    IsEnabled = PortWorkspaceHost.CanVerifyPort
                };
                verifyPortItem.Click += (_, _) => PortWorkspaceHost.TriggerVerifyPort();
                _gameMoreOptionsFlyout.Items.Add(verifyPortItem);

                var pushHandheldItem = new MenuItem
                {
                    Header = "Push to Handheld"
                };
                pushHandheldItem.Click += (_, _) => PortWorkspaceHost.TriggerPushToHandheld();
                _gameMoreOptionsFlyout.Items.Add(pushHandheldItem);
            }
            _gameMoreOptionsFlyout.Items.Add(new Separator());
        }

        MenuItem MakeTabItem(string header, string tabId)
        {
            var mi = new MenuItem
            {
                Header = header,
                IsEnabled = !string.Equals(activeTab, tabId, StringComparison.OrdinalIgnoreCase)
            };
            mi.Click += (_, _) => GameDetailWorkspaceHost.SelectTab(tabId);
            return mi;
        }

        _gameMoreOptionsFlyout.Items.Add(MakeTabItem("View Info", Views.GameDetailWorkspaceView.TabInfo));
        _gameMoreOptionsFlyout.Items.Add(MakeTabItem("View Decomp", Views.GameDetailWorkspaceView.TabDecomp));
        _gameMoreOptionsFlyout.Items.Add(MakeTabItem("View PC Port", Views.GameDetailWorkspaceView.TabPcPort));
        _gameMoreOptionsFlyout.Items.Add(MakeTabItem("View Mods", Views.GameDetailWorkspaceView.TabMods));
        _gameMoreOptionsFlyout.Items.Add(new Separator());

        if (snap is not null)
        {
            _gameMoreOptionsFlyout.Items.Add(BuildExplorerMenuItem("View Decomp in Explorer", ResolveDecompExplorerDir(snap)));
            _gameMoreOptionsFlyout.Items.Add(BuildExplorerMenuItem("View PC Port in Explorer", ResolvePcPortExplorerDir(snap)));
            var openLocItem = new MenuItem { Header = "Open Project Location in Explorer" };
            openLocItem.Click += (_, _) => OpenProjectLocationInExplorer(snap);
            _gameMoreOptionsFlyout.Items.Add(openLocItem);
        }
        if (activeMod is not null)
        {
            _gameMoreOptionsFlyout.Items.Add(BuildExplorerMenuItem("View Mod Folder in Explorer", activeMod.WorkspaceRoot));
            _gameMoreOptionsFlyout.Items.Add(BuildExplorerMenuItem("View Vanilla in Explorer", activeMod.VanillaPath));
            _gameMoreOptionsFlyout.Items.Add(BuildExplorerMenuItem("View Modded in Explorer", activeMod.ModdedPath));
            _gameMoreOptionsFlyout.Items.Add(BuildExplorerMenuItem("View Workshop in Explorer", activeMod.WorkshopPath));
        }

        _gameMoreOptionsFlyout.Items.Add(new Separator());

        if (snap is not null && game.Mods.Count == 0)
        {
            var prepareModItem = new MenuItem
            {
                Header = "Prepare Mod Version…",
                Foreground = ParseBrush("#D8B4FE", "#D8B4FE")
            };
            prepareModItem.Click += (_, _) => OpenPrepareModForProject(snap);
            _gameMoreOptionsFlyout.Items.Add(prepareModItem);
        }

        if (activeMod is not null)
        {
            ModProjectEntry modToUnlink = activeMod;
            var unlinkItem = new MenuItem
            {
                Header = "Unlink Mod from Kiln",
                Foreground = ParseBrush("#F87171", "#F87171")
            };
            unlinkItem.Click += (_, _) =>
            {
                ModWorkspaceService.RemoveModProject(_workspaceRegistry, modToUnlink.Id);
                _selectedModProject = null;
                RebuildUnifiedCatalog(forceCardRebuild: true);
                WriteAiContextIfInteractive();
                if (_selectedUnifiedGame is not null && _selectedUnifiedGame.Snapshot is null && _selectedUnifiedGame.Mods.Count == 0 && _selectedUnifiedGame.CommunityPort is null)
                {
                    _selectedUnifiedGame = null;
                    SelectWorkspaceView(ViewHome, persist: true);
                }
            };
            _gameMoreOptionsFlyout.Items.Add(unlinkItem);
        }

        if (snap is not null)
        {
            var deleteItem = new MenuItem
            {
                Header = "Delete Project",
                Foreground = ParseBrush("#F87171", "#F87171")
            };
            deleteItem.Click += (_, _) => _ = ConfirmAndDeleteProjectAsync(snap);
            _gameMoreOptionsFlyout.Items.Add(deleteItem);
        }
    }

    private MenuItem BuildExplorerMenuItem(string header, string? dir)
    {
        bool exists = !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir);
        var item = new MenuItem
        {
            Header = header,
            IsEnabled = exists
        };
        if (exists)
        {
            string target = dir!;
            item.Click += (_, _) => OpenExistingFolderInExplorer(target);
        }
        return item;
    }

    private ResolvedProjectRecord? FindLinkedProjectForMod(ModProjectEntry mod)
    {
        string? candidate = !string.IsNullOrWhiteSpace(mod.SourceProjectTitle)
            ? mod.SourceProjectTitle
            : mod.Title;
        return _resolvedProjects.FirstOrDefault(r =>
            string.Equals(r.Title, candidate, StringComparison.OrdinalIgnoreCase)
            || string.Equals(PublishSanitizerService.GetGameSlug(r.Title), PublishSanitizerService.GetGameSlug(candidate), StringComparison.OrdinalIgnoreCase));
    }

    private ModProjectEntry? FindLinkedModForSnapshot(GameCanvasSnapshot snap)
    {
        List<ModProjectEntry> mods = _workspaceRegistry.LoadConfigReadOnly().ModProjects;
        return mods.FirstOrDefault(m =>
            string.Equals(m.SourceProjectTitle, snap.Title, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Title, snap.Title, StringComparison.OrdinalIgnoreCase)
            || string.Equals(PublishSanitizerService.GetGameSlug(m.Title), PublishSanitizerService.GetGameSlug(snap.Title), StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveDecompExplorerDir(GameCanvasSnapshot? snap)
    {
        if (snap is null) return null;
        foreach (string? candidate in new[] { snap.DecompDir, snap.SemanticDir, snap.GameDir })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private string? ResolvePcPortExplorerDir(GameCanvasSnapshot? snap)
    {
        if (snap is null) return null;
        ResolvedProjectRecord? match = _resolvedProjects.FirstOrDefault(p =>
            string.Equals(p.Title, snap.Title, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.Platform, snap.PlatformId, StringComparison.OrdinalIgnoreCase));
        foreach (string? candidate in new[] { snap.PortReport?.PortDir, snap.PcPortDir, match?.PcPortDir, match?.Slots.Port })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private void OpenProjectLocationInExplorer(GameCanvasSnapshot snap)
    {
        string? romDir = !string.IsNullOrWhiteSpace(snap.RomFilePath)
            ? System.IO.Path.GetDirectoryName(snap.RomFilePath)
            : null;
        (string? TargetPath, bool SelectFile) resolved = (null, false);

        if (!string.IsNullOrWhiteSpace(snap.RomFilePath) && File.Exists(snap.RomFilePath))
        {
            resolved = (snap.RomFilePath, true);
        }
        else
        {
            foreach (string? dir in new[] { snap.PcInstallDir, snap.RomSourceFolder, romDir, snap.SemanticDir, snap.GameDir, snap.PcPortDir })
            {
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    resolved = (dir, false);
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(resolved.TargetPath))
        {
            return;
        }

        if (resolved.SelectFile)
        {
            PlatformShell.RevealFile(resolved.TargetPath);
        }
        else
        {
            OpenExistingFolderInExplorer(resolved.TargetPath);
        }
    }

    private void StartWatchers()
    {
        string? dir = System.IO.Path.GetDirectoryName(_stateFilePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            _stateWatcher = new FileSystemWatcher(dir, System.IO.Path.GetFileName(_stateFilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size
            };
            _stateWatcher.Changed += OnStateFileChanged;
            _stateWatcher.Created += OnStateFileChanged;
            _stateWatcher.EnableRaisingEvents = true;
        }

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _pollTimer.Tick += (_, _) => _ = RefreshAsync(followState: false);
        _pollTimer.Start();
    }

    private void OnStateFileChanged(object sender, FileSystemEventArgs e)
    {
        _ = RefreshAsync(followState: true);
    }

    private static string BuildBackgroundSnapshotKey(
        IReadOnlyList<ResolvedProjectRecord> records,
        IReadOnlyList<ReferenceLibraryEntry> refEntries,
        IReadOnlyList<PortBugReportItem> bugReports,
        IReadOnlyList<BlueprintItem> blueprints,
        int communityPortCount,
        int modCount,
        string activePlatform,
        string? activeGame,
        string activeView)
    {
        var sb = new System.Text.StringBuilder(512);
        sb.Append(activePlatform).Append('|')
          .Append(activeGame ?? "").Append('|')
          .Append(activeView).Append('|')
          .Append(communityPortCount).Append('|')
          .Append(modCount).Append('|')
          .Append(refEntries.Count).Append('|')
          .Append(records.Count);
        foreach (ResolvedProjectRecord r in records)
        {
            sb.Append(';').Append(r.Id).Append('|')
              .Append(r.IsRomDisconnected ? '1' : '0').Append('|')
              .Append(r.Snapshot.PrimaryPctLabel).Append('|')
              .Append(r.Snapshot.SecondaryPctLabel).Append('|')
              .Append(r.Snapshot.StatusBadge);
        }
        foreach (PortBugReportItem b in bugReports)
        {
            sb.Append('#').Append(b.Id).Append('|').Append(b.Status);
        }
        foreach (BlueprintItem bp in blueprints)
        {
            sb.Append('$').Append(bp.Id).Append('|').Append(bp.UpdatedAtUtc).Append('|').Append(bp.RawMarkdown.Length);
        }
        return sb.ToString();
    }

    private async Task RefreshAsync(bool followState, bool forcePortRebind = false)
    {
        if (_refreshInFlight) return;
        _refreshInFlight = true;
        try
        {
            if (followState && File.Exists(_stateFilePath))
            {
                DateTime mtime = File.GetLastWriteTimeUtc(_stateFilePath);
                if (mtime <= _lastStateStamp) return;
                _lastStateStamp = mtime;
            }

            string platSnap = _activePlatformId;
            string? gameSnap = _selectedGameTitle;
            string viewSnap = _activeViewId;
            bool isHeadless = _isHeadlessOrTest;
            long myGen = Volatile.Read(ref _scanGeneration);

            var providersTask = Task.Run(() => ScanProvidersSnapshot());
            var refsTask = Task.Run(() => _workspaceRegistry.ScanReferenceLibrary());
            var depsTask = Task.Run(() => _toolchainService.GetMissingRequiredForPlatform(null, _hubRoot));
            var bpTask = Task.Run(() => BlueprintService.ScanBlueprints(_workspaceRegistry.BlueprintsRoot));
            var cfgTask = Task.Run(() => _workspaceRegistry.LoadConfigReadOnly());
            await Task.WhenAll(providersTask, refsTask, depsTask, bpTask, cfgTask).ConfigureAwait(false);

            var (scanned, records) = providersTask.Result;
            List<ReferenceLibraryEntry> refEntries = refsTask.Result;
            var missingDeps = depsTask.Result;
            List<BlueprintItem> blueprints = bpTask.Result;
            GolemWorkspaceConfig wsCfg = cfgTask.Result;
            int bpCount = blueprints.Count;
            int communityPortCount = wsCfg.CommunityPorts.Count;
            int modCount = wsCfg.ModProjects.Count;
            List<PortBugReportItem> bugReports = await Task.Run(() => PortBugReportService.ScanAllProjects(records)).ConfigureAwait(false);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _scanGeneration) != myGen) return;
                ApplyScannedGames(
                    scanned,
                    records,
                    refEntries,
                    missingDeps,
                    bugReports,
                    followState,
                    isBackgroundPoll: !forcePortRebind,
                    skipAiContextWrite: true,
                    precomputedBlueprintCount: bpCount,
                    preScannedBlueprints: blueprints,
                    precomputedCommunityPortCount: communityPortCount,
                    precomputedModCount: modCount,
                    forceCardRebuild: false);
                SetStartupSplashVisible(false);
                TopbarSyncPill.IsVisible = false;
            });

            string snapshotKey = BuildBackgroundSnapshotKey(
                records, refEntries, bugReports, blueprints,
                communityPortCount, modCount, platSnap, gameSnap, viewSnap);
            bool snapshotChanged = forcePortRebind
                || !string.Equals(snapshotKey, _lastBackgroundSnapshotKey, StringComparison.Ordinal);

            if (!isHeadless && snapshotChanged && Volatile.Read(ref _scanGeneration) == myGen)
            {
                _lastBackgroundSnapshotKey = snapshotKey;
                _ = Task.Run(() =>
                {
                    if (Volatile.Read(ref _scanGeneration) != myGen) return;
                    StartupCacheService.Save(_workspaceRegistry.GolemRoot, _hubRoot, records, refEntries, bugReports, bpCount);
                    try
                    {
                        _workspaceRegistry.WriteAiContextSnapshot(
                            _hubRoot,
                            _toolchainService,
                            records,
                            platSnap,
                            gameSnap,
                            viewSnap,
                            precomputedReferences: refEntries,
                            computeLiveModDiffs: false);
                    }
                    catch { }
                });
            }
        }
        finally
        {
            _refreshInFlight = false;
            if (StartupSplashOverlay.IsVisible || StartupSplashProgressBar.IsIndeterminate || TopbarSyncPill.IsVisible)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    SetStartupSplashVisible(false);
                    TopbarSyncPill.IsVisible = false;
                });
            }
        }
    }

    private bool TryReadStateFile(out string? platform, out string? game, out string? liveStatus)
    {
        platform = null;
        game = null;
        liveStatus = null;
        if (!File.Exists(_stateFilePath)) return false;
        try
        {
            ObserverStateFile? st = JsonSerializer.Deserialize<ObserverStateFile>(File.ReadAllText(_stateFilePath));
            if (st is null) return false;
            platform = NormalizePlatformId(st.activePlatform);
            game = st.activeGame;
            liveStatus = st.liveStatus;
            return true;
        }
        catch { return false; }
    }

    private static string? NormalizePlatformId(string? raw)
        => WorkspaceRegistryService.NormalizePlatformId(raw);

    private static string? NormalizeViewId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string t = raw.Trim().ToLowerInvariant();
        if (t.StartsWith("help:", StringComparison.Ordinal)) return ViewHelp;
        if (t.StartsWith("port:", StringComparison.Ordinal)
            || t.StartsWith("pcport:", StringComparison.Ordinal)
            || t.StartsWith("game:", StringComparison.Ordinal))
        {
            return ViewGameDetail;
        }
        if (t.StartsWith("refdetail:", StringComparison.Ordinal) || t.StartsWith("reference_detail:", StringComparison.Ordinal)) return ViewReferenceDetail;
        if (t.StartsWith("toolchain:", StringComparison.Ordinal)) return ViewToolchain;
        return t switch
        {
            "home" or "projects" or "decomps" or "pcports" or "pc_ports" or "ports"
                or "projects:all" or "projects:decomps" or "projects:pcports"
                or "mods" or "mod"
                or "workspace" or "library" or "connect" or "games" => ViewHome,
            "gamedetail" or "game" or "info"
                or "observer" or "obs" or "decomp"
                or "pcport" or "pc_port" or "port"
                or "moddetail" or "mod_detail" => ViewGameDetail,
            "reference" or "reference_library" or "ref" or "refs" or "projects:reference"
                or "reference:all" or "reference:decomps" or "reference:pcports" or "ref:decomps" or "ref:pcports" => ViewReferenceLibrary,
            "referencedetail" or "refdetail" or "reference_detail" => ViewReferenceDetail,
            "blueprints" or "blueprint" or "templates" or "template" or "boilerplate" => ViewBlueprints,
            "bugreports" or "bug_reports" or "bugs" or "reports" => ViewBugReports,
            "handheld" or "golemplay" or "steamos" => ViewHandheld,
            "toolchain" or "toolkit" or "tools" => ViewToolchain,
            "settings" or "config" or "preferences" or "appsettings" => ViewSettings,
            "gdds" or "codex" => ViewGdds,
            "help" or "docs" or "guide" => ViewHelp,
            _ => null
        };
    }

    private static string InferGameDetailTabFromViewArg(string? raw)
    {
        string t = (raw ?? "").Trim().ToLowerInvariant();
        if (t is "observer" or "obs" or "decomp") return Views.GameDetailWorkspaceView.TabDecomp;
        if (t is "pcport" or "pc_port" or "port" || t.StartsWith("port:", StringComparison.Ordinal) || t.StartsWith("pcport:", StringComparison.Ordinal))
        {
            return Views.GameDetailWorkspaceView.TabPcPort;
        }
        if (t is "moddetail" or "mod_detail") return Views.GameDetailWorkspaceView.TabMods;
        return Views.GameDetailWorkspaceView.TabInfo;
    }

    private static string NormalizeProjectsSubTab(string? raw)
        => Views.HomeWorkspaceView.NormalizeSubTab(raw);

    private static string NormalizeReferenceSubTab(string? raw)
        => Views.ReferenceLibraryWorkspaceView.NormalizeSubTab(raw);

    private void SelectPlatformTab(string platId)
    {
        if (string.Equals(platId, _activePlatformId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (!string.IsNullOrWhiteSpace(_selectedGameTitle))
        {
            _lastGameByPlatform[_activePlatformId] = _selectedGameTitle;
        }
        _activePlatformId = platId;
        _selectedGameTitle = _lastGameByPlatform.TryGetValue(platId, out string? prevGame) ? prevGame : null;
        UpdateSidebarVisuals();
        SyncActiveGame();
        SaveUiMemory();
    }

    public void SelectGame(string platformId, string gameTitle)
    {
        if (!string.Equals(platformId, _activePlatformId, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(_selectedGameTitle))
        {
            _lastGameByPlatform[_activePlatformId] = _selectedGameTitle;
        }
        _activePlatformId = platformId;
        _selectedGameTitle = gameTitle;
        _lastGameByPlatform[platformId] = gameTitle;
        SyncActiveGame();
        UpdateSidebarVisuals();
    }

    private void OnWorkspaceNavClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string viewId })
        {
            string? nextNorm = NormalizeViewId(viewId);
            bool resetHelpChapter = string.Equals(nextNorm, ViewHelp, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_activeViewId, ViewHelp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(HelpWorkspaceHost.ActiveTopic, "index", StringComparison.OrdinalIgnoreCase);
            bool resetHandheldDetail = string.Equals(nextNorm, ViewHandheld, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_activeViewId, ViewHandheld, StringComparison.OrdinalIgnoreCase)
                && HandheldWorkspaceHost.IsDeviceDetailOpen;

            if (nextNorm is not null
                && (!string.Equals(nextNorm, _activeViewId, StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(nextNorm, ViewHome, StringComparison.OrdinalIgnoreCase) && _projectsSubTab != Views.HomeWorkspaceView.SubTabDecomps)
                    || (string.Equals(nextNorm, ViewReferenceLibrary, StringComparison.OrdinalIgnoreCase) && _referenceSubTab != Views.ReferenceLibraryWorkspaceView.SubTabAll)
                    || resetHelpChapter
                    || resetHandheldDetail))
            {
                PushNavHistory();
            }
            if (string.Equals(nextNorm, ViewHome, StringComparison.OrdinalIgnoreCase))
            {
                _projectsSubTab = Views.HomeWorkspaceView.SubTabDecomps;
            }
            if (string.Equals(nextNorm, ViewReferenceLibrary, StringComparison.OrdinalIgnoreCase))
            {
                _referenceSubTab = Views.ReferenceLibraryWorkspaceView.SubTabAll;
            }
            if (resetHelpChapter)
            {
                HelpWorkspaceHost.SelectTopic("index");
            }
            if (resetHandheldDetail)
            {
                HandheldWorkspaceHost.CloseDeviceDetail();
            }
            SelectWorkspaceView(viewId, persist: true);
        }
    }

    private void OnHomeTabClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeViewId != ViewHome)
        {
            PushNavHistory();
        }
        SelectWorkspaceView(ViewHome, persist: true);
    }

    private void OnReferenceTabClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeViewId != ViewReferenceLibrary)
        {
            PushNavHistory();
        }
        _referenceSubTab = Views.ReferenceLibraryWorkspaceView.SubTabAll;
        SelectWorkspaceView(ViewReferenceLibrary, persist: true);
    }

    private void OnTopbarBackClicked(object? sender, RoutedEventArgs e) => NavigateBack();

    public void NavigateBack()
    {
        if (string.Equals(_activeViewId, ViewHandheld, StringComparison.OrdinalIgnoreCase)
            && HandheldWorkspaceHost.IsDeviceDetailOpen)
        {
            HandheldWorkspaceHost.CloseDeviceDetail();
            UpdateBackButtonState();
            return;
        }

        if (_navHistory.Count > 0)
        {
            NavEntry prev = _navHistory.Pop();
            _isNavigatingBack = true;
            try
            {
                _projectsSubTab = prev.ProjectsSubTab;
                _referenceSubTab = prev.ReferenceSubTab;
                _activePlatformId = prev.PlatformId;
                _selectedGameTitle = prev.GameTitle;
                SyncActiveGame();
                if (!string.IsNullOrWhiteSpace(prev.ReferencePath))
                {
                    ReferenceLibraryEntry? refMatch = _referenceEntries.FirstOrDefault(r =>
                        string.Equals(r.Path, prev.ReferencePath, StringComparison.OrdinalIgnoreCase));
                    if (refMatch is not null)
                    {
                        _selectedReferenceEntry = refMatch;
                        if (string.Equals(prev.ViewId, ViewReferenceDetail, StringComparison.OrdinalIgnoreCase))
                        {
                            ReferenceDetailWorkspaceHost.Bind(refMatch, OpenExistingFolderInExplorer, CopyTextToClipboardAsync);
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(prev.ModId))
                {
                    ModProjectEntry? modMatch = _workspaceRegistry.LoadConfigReadOnly().ModProjects.FirstOrDefault(m =>
                        string.Equals(m.Id, prev.ModId, StringComparison.OrdinalIgnoreCase));
                    if (modMatch is not null)
                    {
                        _selectedModProject = modMatch;
                    }
                }
                if (!string.IsNullOrWhiteSpace(prev.GameKey))
                {
                    UnifiedGameEntry? gameMatch = _unifiedGames.FirstOrDefault(g =>
                        string.Equals(g.GameKey, prev.GameKey, StringComparison.OrdinalIgnoreCase));
                    if (gameMatch is not null)
                    {
                        _selectedUnifiedGame = gameMatch;
                    }
                }
                _gameDetailTab = prev.GameDetailTab;
                if (string.Equals(prev.ViewId, ViewHelp, StringComparison.OrdinalIgnoreCase))
                {
                    HelpWorkspaceHost.SelectTopic(prev.HelpTopic);
                }
                SelectWorkspaceView(prev.ViewId, persist: true);
            }
            finally
            {
                _isNavigatingBack = false;
                UpdateBackButtonState();
            }
            return;
        }

        if (string.Equals(_activeViewId, ViewGameDetail, StringComparison.OrdinalIgnoreCase))
        {
            SelectWorkspaceView(ViewHome, persist: true);
            UpdateBackButtonState();
            return;
        }

        if (string.Equals(_activeViewId, ViewReferenceDetail, StringComparison.OrdinalIgnoreCase))
        {
            SelectWorkspaceView(ViewReferenceLibrary, persist: true);
            UpdateBackButtonState();
            return;
        }

        if (string.Equals(_activeViewId, ViewHelp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(HelpWorkspaceHost.ActiveTopic, "index", StringComparison.OrdinalIgnoreCase))
        {
            HelpWorkspaceHost.SelectTopic("index");
            UpdateBackButtonState();
            return;
        }

        if (!string.Equals(_activeViewId, ViewHome, StringComparison.OrdinalIgnoreCase))
        {
            SelectWorkspaceView(ViewHome, persist: true);
        }
        UpdateBackButtonState();
    }

    private void PushNavHistory()
    {
        if (!_isInitialized || _isNavigatingBack) return;
        var current = new NavEntry(
            _activeViewId,
            _activePlatformId,
            _selectedGameTitle,
            _projectsSubTab,
            _referenceSubTab,
            HelpWorkspaceHost.ActiveTopic,
            _selectedReferenceEntry?.Path,
            _selectedModProject?.Id,
            _selectedUnifiedGame?.GameKey,
            GameDetailWorkspaceHost.ActiveTab);
        if (_navHistory.TryPeek(out var top) && top == current) return;
        if (_navHistory.Count >= 50)
        {
            var kept = _navHistory.Take(49).Reverse().ToList();
            _navHistory.Clear();
            foreach (var item in kept) _navHistory.Push(item);
        }
        _navHistory.Push(current);
        UpdateBackButtonState();
    }

    public void OpenReferenceDetail(ReferenceLibraryEntry entry, bool pushHistory = true)
    {
        if (pushHistory)
        {
            PushNavHistory();
        }
        _selectedReferenceEntry = entry;
        ReferenceDetailWorkspaceHost.Bind(entry, OpenExistingFolderInExplorer, CopyTextToClipboardAsync);
        SelectWorkspaceView(ViewReferenceDetail, persist: false);
    }

    private static bool TryExtractRefDetailQuery(string raw, out string? query)
    {
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("refdetail:", StringComparison.OrdinalIgnoreCase))
        {
            query = trimmed[10..].Trim();
            return true;
        }
        if (trimmed.StartsWith("reference_detail:", StringComparison.OrdinalIgnoreCase))
        {
            query = trimmed[17..].Trim();
            return true;
        }
        query = null;
        return false;
    }

    private ReferenceLibraryEntry? FindReferenceEntryByQuery(string? query)
    {
        if (_referenceEntries.Count == 0) return null;
        if (string.IsNullOrWhiteSpace(query)) return _referenceEntries[0];
        return _referenceEntries.FirstOrDefault(e =>
                string.Equals(e.Title, query, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.RawFolderName, query, StringComparison.OrdinalIgnoreCase))
            ?? _referenceEntries.FirstOrDefault(e =>
                e.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || e.RawFolderName.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateBackButtonState()
    {
        bool canGoBack = _navHistory.Count > 0 || !string.Equals(_activeViewId, ViewHome, StringComparison.OrdinalIgnoreCase);
        TopbarBackBtn.IsEnabled = canGoBack;
        TopbarBackBtn.Opacity = canGoBack ? 1.0 : 0.35;
    }

    private void OnSidebarToggleClicked(object? sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(!_sidebarCollapsed, persist: true);
    }

    public void RunInteractionSelfTest()
    {
        if (OperatingSystem.IsLinux() && (SystemDecorations != SystemDecorations.None || ExtendClientAreaToDecorationsHint))
        {
            throw new InvalidOperationException("Linux MainWindow must disable native window decorations to avoid duplicate top bars.");
        }
        SelectWorkspaceView(ViewObserver, persist: false);
        foreach (IPlatformProvider p in _providers)
        {
            SelectPlatformTab(p.Id);
            IReadOnlyList<GameCanvasSnapshot> games = _gamesByPlatform.GetValueOrDefault(p.Id, []);
            for (int i = 0; i < games.Count; i++)
            {
                SelectGame(p.Id, games[i].Title);
                UpdateLayout();
                if (_activeSnapshot is null
                    || !string.Equals(_activeSnapshot.Title, games[i].Title, StringComparison.Ordinal)
                    || !string.IsNullOrEmpty(TopbarTitleText.Text)
                    || TopbarTitleText.IsVisible)
                {
                    throw new InvalidOperationException(
                        $"Expected '{games[i].Title}' on platform '{p.Id}', got '{_activeSnapshot?.Title}' / '{TopbarTitleText.Text}'.");
                }
                bool isPcIntake = string.Equals(p.Id, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase)
                    && (games[i].DataSourceNote?.StartsWith("Intake snapshot:", StringComparison.OrdinalIgnoreCase) == true);
                bool kpiValid = isPcIntake
                    ? (games[i].PipelineSteps.Count == 4
                        && games[i].HeroCards.Count == 3
                        && string.Equals(games[i].HeroCards[0].Title, "Binary Intake", StringComparison.OrdinalIgnoreCase)
                        && games[i].HeroCards[1].Title.Contains("Clean Code", StringComparison.OrdinalIgnoreCase)
                        && games[i].Categories.Count == 0)
                    : (games[i].PipelineSteps.Count == 6
                        && games[i].HeroCards.Count == 3
                        && games[i].HeroCards[0].Title.StartsWith("Symbols", StringComparison.OrdinalIgnoreCase)
                        && games[i].HeroCards[1].Title.Contains("Decomp", StringComparison.OrdinalIgnoreCase)
                        && games[i].Categories.Count == 0);
                if (!kpiValid)
                {
                    throw new InvalidOperationException(
                        $"Invalid KPI layout for '{games[i].Title}' on '{p.Id}': pipelineSteps={games[i].PipelineSteps.Count}, heroCards={games[i].HeroCards.Count}.");
                }
                Console.WriteLine($"[self-test] {p.Id} -> {games[i].Title} (OK)");
            }
        }

        // Verify platform accent updates (N64 red, PC bright green)
        IPlatformProvider n64Prov = _providers.First(x => x.Id == PlatformIds.N64);
        IPlatformProvider pcProv = _providers.First(x => x.Id == PlatformIds.Pc);
        if (!string.Equals(n64Prov.AccentHex, "#EF4444", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(pcProv.AccentHex, "#22C55E", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Platform accent colors mismatch: N64={n64Prov.AccentHex}, PC={pcProv.AccentHex}.");
        }
        Console.WriteLine("[self-test] Platform colors N64=#EF4444 / PC=#22C55E (OK)");

        // Test sidebar collapse / expand + workspace switching
        SetSidebarCollapsed(true, persist: false);
        UpdateLayout();
        if (Math.Abs(SidebarPanel.Width - 64) > 0.5 || !MiniNavPanel.IsVisible || ExpandedNavPanel.IsVisible)
        {
            throw new InvalidOperationException($"Collapsed sidebar invalid width={SidebarPanel.Width}.");
        }
        SetSidebarCollapsed(false, persist: false);
        UpdateLayout();
        if (Math.Abs(SidebarPanel.Width - 176) > 0.5 || MiniNavPanel.IsVisible || !ExpandedNavPanel.IsVisible)
        {
            throw new InvalidOperationException($"Expanded sidebar invalid width={SidebarPanel.Width}.");
        }
        Console.WriteLine("[self-test] Sidebar collapse/expand 176 <-> 64 (OK)");

        // Verify exact flat sidebar 3-lane structure: [Home, Blueprints, Reference, Bug Reports] | [Handheld] | [Toolchain, Settings, GDDS, Help]
        if (ExpandedNavPanel.Children.Count != 11
            || ExpandedNavPanel.Children[0] != NavHomeBtn
            || ExpandedNavPanel.Children[1] != NavBlueprintsBtn
            || ExpandedNavPanel.Children[2] != NavReferenceBtn
            || ExpandedNavPanel.Children[3] != NavBugReportsBtn
            || ExpandedNavPanel.Children[4] is not Border
            || ExpandedNavPanel.Children[5] != NavHandheldBtn
            || ExpandedNavPanel.Children[6] is not Border
            || ExpandedNavPanel.Children[7] != NavSettingsBtn
            || ExpandedNavPanel.Children[8] != NavAppSettingsBtn
            || ExpandedNavPanel.Children[9] != NavGddsBtn
            || ExpandedNavPanel.Children[10] != NavHelpBtn)
        {
            throw new InvalidOperationException("ExpandedNavPanel must contain [Home, Blueprints, Reference, Bug Reports], divider, [Handheld], divider, [Toolchain, Settings, GDDS, Help].");
        }

        SteamGridDbService.RunSelfTest();
        DecompProgressEstimator.RunSelfTest();
        DecompPaceTrackerService.RunSelfTest();
        TransferPhaseBudget.RunSelfTest();
        SmartGameIntakeService.RunSelfTest();

        string jfgBoxUrl = Golem.Sync.BoxArtScraperService.BuildLibretroBoxartUrl("Nintendo_-_Nintendo_64", "Jet Force Gemini (USA)");
        if (!string.Equals(jfgBoxUrl, "https://raw.githubusercontent.com/libretro-thumbnails/Nintendo_-_Nintendo_64/master/Named_Boxarts/Jet%20Force%20Gemini%20%28USA%29.png", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected Libretro box-art URL: {jfgBoxUrl}");
        }
        List<string> armorinesCands = Golem.Sync.BoxArtScraperService.BuildLibretroNameCandidates("Armorines: Project S.W.A.R.M.", "Armorines - Project S.W.A.R.M. (U) [!]", "Armorines - Project S.W.A.R.M. (USA)");
        if (armorinesCands.Count == 0 || !string.Equals(armorinesCands[0], "Armorines - Project S.W.A.R.M. (USA)", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("BoxArtScraperService should prioritize explicit Libretro name candidate first.");
        }

        SelectWorkspaceView(ViewHome, persist: false);
        UpdateLayout();
        if (!LibraryHomeWorkspaceHost.IsVisible
            || !HomeTopActionsPanel.IsVisible
            || !TopAddGameBtn.IsVisible
            || !Equals(TopAddGameBtn.Content, "New Game")
            || TopAddGameBtn.Flyout is not null
            || NavHomeBtn.BorderBrush == Brushes.Transparent
            || GameMoreOptionsBtn.IsVisible
            || !string.IsNullOrEmpty(TopbarTitleText.Text))
        {
            throw new InvalidOperationException("Home view should show cover-art LibraryHomeWorkspaceHost, 'New Game' button (no flyout), and highlight Home.");
        }
        if (_unifiedGames.Count > 0 && LibraryHomeWorkspaceHost.RenderedCardCount == 0)
        {
            throw new InvalidOperationException("LibraryHomeWorkspaceHost did not render any 2:3 game cover cards.");
        }
        if (_unifiedGames.Count > 0)
        {
            int allRendered = LibraryHomeWorkspaceHost.RenderedCardCount;
            LibraryHomeWorkspaceHost.SetSearchQuery("007");
            UpdateLayout();
            int search007Count = LibraryHomeWorkspaceHost.RenderedCardCount;
            LibraryHomeWorkspaceHost.SetSearchQuery("");
            UpdateLayout();

            if (LibraryHomeWorkspaceHost.ActiveSortMode != "progress" || LibraryHomeWorkspaceHost.IsSortAscending)
            {
                throw new InvalidOperationException($"LibraryHomeWorkspaceHost should default to Progress ↓ ('progress', ascending=false), got mode='{LibraryHomeWorkspaceHost.ActiveSortMode}', asc={LibraryHomeWorkspaceHost.IsSortAscending}.");
            }

            StackPanel? toolbarPanel = TopbarCenterHost.GetVisualDescendants().OfType<StackPanel>().FirstOrDefault(p => string.Equals(p.Name, "HomeToolbarPanel", StringComparison.Ordinal));
            ComboBox? consoleCombo = TopbarCenterHost.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(c => string.Equals(c.Name, "ConsoleFilterCombo", StringComparison.Ordinal));
            Button? resetBtn = TopbarCenterHost.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => string.Equals(b.Name, "ResetFiltersBtn", StringComparison.Ordinal));
            if (toolbarPanel is null
                || !toolbarPanel.IsVisible
                || toolbarPanel.HorizontalAlignment != Avalonia.Layout.HorizontalAlignment.Center
                || consoleCombo is null
                || resetBtn is null
                || LibraryHomeWorkspaceHost.GetVisualDescendants().OfType<StackPanel>().Any(p => string.Equals(p.Name, "HomeToolbarPanel", StringComparison.Ordinal))
                || LibraryHomeWorkspaceHost.GetVisualDescendants().OfType<TextBlock>().Any(tb => string.Equals(tb.Name, "LibraryCountText", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("HomeToolbarPanel should be mounted & centered in TopbarCenterHost with ConsoleFilterCombo, ResetFiltersBtn, and no LibraryCountText.");
            }
            if (_blueprintsTopbarToolbar is null || !TopbarCenterHost.Children.Contains(_blueprintsTopbarToolbar)
                || _bugReportsTopbarToolbar is null || !TopbarCenterHost.Children.Contains(_bugReportsTopbarToolbar)
                || _gddsTopbarToolbar is null || !TopbarCenterHost.Children.Contains(_gddsTopbarToolbar))
            {
                throw new InvalidOperationException("Blueprints, Bug Reports, and GDDS toolbars must be mounted in TopbarCenterHost.");
            }

            LibraryHomeWorkspaceHost.ToggleSortMode("title");
            if (LibraryHomeWorkspaceHost.ActiveSortMode != "title" || !LibraryHomeWorkspaceHost.IsSortAscending)
            {
                throw new InvalidOperationException("LibraryHomeWorkspaceHost title sort first click should switch to ascending.");
            }
            string? firstAsc = LibraryHomeWorkspaceHost.GetRenderedTitles().FirstOrDefault();
            LibraryHomeWorkspaceHost.ToggleSortMode("title");
            if (LibraryHomeWorkspaceHost.ActiveSortMode != "title"
                || LibraryHomeWorkspaceHost.IsSortAscending
                || (allRendered > 1 && string.Equals(LibraryHomeWorkspaceHost.GetRenderedTitles().FirstOrDefault(), firstAsc, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("LibraryHomeWorkspaceHost title sort toggle did not reverse direction.");
            }

            LibraryHomeWorkspaceHost.ToggleSortMode("progress");
            UpdateLayout();
            if (LibraryHomeWorkspaceHost.ActiveSortMode != "progress" || LibraryHomeWorkspaceHost.IsSortAscending)
                throw new InvalidOperationException("LibraryHomeWorkspaceHost progress sort should default descending.");

            // Verify Progress descending order: Finished ★ (5) -> Playable (4) -> Mod Ready (3) -> Decomp 100% (2) -> Partial (1) -> 0% (0)
            var progressOrderedEntries = LibraryHomeWorkspaceHost.GetRenderedTitles()
                .Select(t => _unifiedGames.First(g => string.Equals(g.DisplayTitle, t, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            int lastPlayableIdx = progressOrderedEntries.FindLastIndex(g => !g.IsPlayableOnGitHub && Views.LibraryHomeWorkspaceView.IsCustomPlayableLabel(g.CustomCardLabel));
            int firstModReadyIdx = progressOrderedEntries.FindIndex(g => !g.IsPlayableOnGitHub && !g.HasCustomCardLabel && Views.LibraryHomeWorkspaceView.IsModReadyCard(g));
            if (lastPlayableIdx >= 0 && firstModReadyIdx >= 0 && lastPlayableIdx > firstModReadyIdx)
            {
                throw new InvalidOperationException(
                    $"Expected all Playable cards before Mod Ready cards under default Progress ↓ (lastPlayable={lastPlayableIdx}, firstModReady={firstModReadyIdx}).");
            }
            int maxTierSeen = int.MaxValue;
            double prevProgressScore = double.MaxValue;
            foreach (UnifiedGameEntry entry in progressOrderedEntries)
            {
                int tier = Views.LibraryHomeWorkspaceView.GetProgressSortTier(entry);
                double score = Views.LibraryHomeWorkspaceView.GetProgressSortScore(entry);
                if (tier > maxTierSeen)
                {
                    throw new InvalidOperationException(
                        $"Progress descending sort tier order violated at '{entry.DisplayTitle}' (tier {tier} after tier {maxTierSeen}).");
                }
                if (tier < maxTierSeen)
                {
                    maxTierSeen = tier;
                    prevProgressScore = double.MaxValue;
                }
                if (score > prevProgressScore + 0.01)
                {
                    throw new InvalidOperationException(
                        $"Progress descending score order violated at '{entry.DisplayTitle}' ({score:0.0} after {prevProgressScore:0.0}).");
                }
                prevProgressScore = score;
            }

            // Verify "Kiln Complete" label renders on 100% Kiln decomp cards and no "0%" bar labels appear
            var barPercentLabels = LibraryHomeWorkspaceHost.GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(tb => string.Equals(tb.Name, "BarPercentText", StringComparison.Ordinal))
                .Select(tb => tb.Text ?? "")
                .ToList();
            if (barPercentLabels.Any(txt => string.Equals(txt, "0%", StringComparison.Ordinal) || string.Equals(txt, "0.0%", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Empty 0% progress bars must not display a '0%' label.");
            }
            var trackWidths = LibraryHomeWorkspaceHost.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => string.Equals(b.Name, "ProgressBarTrack", StringComparison.Ordinal) && b.Bounds.Width > 0.5)
                .Select(b => b.Bounds.Width)
                .ToList();
            if (trackWidths.Count >= 2 && trackWidths.Max() - trackWidths.Min() > 0.5)
            {
                throw new InvalidOperationException($"All percentage progress bars must share identical track width (min={trackWidths.Min():F1}, max={trackWidths.Max():F1}).");
            }
            var footerWithTitle = LibraryHomeWorkspaceHost.GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("gameCoverCardBtn"))
                .FirstOrDefault(b =>
                    b.Tag is string cardTitle
                    && b.Content is Panel p
                    && p.Children.Count > 0
                    && p.Children[0] is Border surf
                    && surf.Child is StackPanel cardContent
                    && cardContent.Children.Count >= 2
                    && cardContent.Children[1] is StackPanel footer
                    && footer.GetVisualDescendants().OfType<TextBlock>().Any(tb => string.Equals(tb.Text, cardTitle, StringComparison.OrdinalIgnoreCase)));
            if (footerWithTitle is not null)
            {
                throw new InvalidOperationException($"Home card '{footerWithTitle.Tag}' should not render a footer title under the cover.");
            }
            if (_unifiedGames.Any(g => Views.LibraryHomeWorkspaceView.IsKilnCompleteDecomp(g) && !Views.LibraryHomeWorkspaceView.IsModReadyCard(g))
                && !LibraryHomeWorkspaceHost.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(tb => string.Equals(tb.Name, "KilnCompleteLabel", StringComparison.Ordinal)
                               && string.Equals(tb.Text, "Kiln Complete", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Expected 'Kiln Complete' label on non-ModReady 100% Kiln decomp cover cards.");
            }
            if (_unifiedGames.Any(g => g.IsPlayableOnGitHub)
                && !LibraryHomeWorkspaceHost.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(tb => string.Equals(tb.Name, "FinishedLabel", StringComparison.Ordinal)
                               && string.Equals(tb.Text, "Finished", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Expected gold 'Finished' label on Finished ★ cover cards.");
            }
            if (_unifiedGames.Any(g => !g.IsPlayableOnGitHub && Views.LibraryHomeWorkspaceView.IsModReadyCard(g) && !g.HasCustomCardLabel)
                && !LibraryHomeWorkspaceHost.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(tb => string.Equals(tb.Name, "ModReadyLabel", StringComparison.Ordinal)
                               && string.Equals(tb.Text, "Mod Ready", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Expected yellow 'Mod Ready' label on Kiln Complete + 100% PC Ported cover cards.");
            }

            LibraryHomeWorkspaceHost.ToggleSortMode("progress");
            if (!LibraryHomeWorkspaceHost.IsSortAscending)
                throw new InvalidOperationException("LibraryHomeWorkspaceHost progress sort second click should reverse to ascending.");
            TextBlock? progressArrowTb = TopbarCenterHost.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(tb => string.Equals(tb.Name, "SortProgressArrow", StringComparison.Ordinal));
            if (!string.Equals(progressArrowTb?.Text, "↑", StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected Progress sort arrow '↑' when ascending, got '{progressArrowTb?.Text}'.");

            LibraryHomeWorkspaceHost.SetConsoleFilter("n64");
            UpdateLayout();
            var n64Titles = LibraryHomeWorkspaceHost.GetRenderedTitles();
            int expectedN64Count = _unifiedGames.Count(g => string.Equals(g.Platform, PlatformIds.N64, StringComparison.OrdinalIgnoreCase));
            if (n64Titles.Count != expectedN64Count
                || n64Titles.Any(t => !string.Equals(_unifiedGames.First(g => string.Equals(g.DisplayTitle, t, StringComparison.OrdinalIgnoreCase)).Platform, PlatformIds.N64, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Console filter 'n64' mismatch (got {n64Titles.Count}, expected {expectedN64Count}).");
            }
            LibraryHomeWorkspaceHost.SetSearchQuery("007");
            UpdateLayout();
            if (LibraryHomeWorkspaceHost.RenderedCardCount != 1)
            {
                throw new InvalidOperationException($"Expected N64 + '007' to yield 1 card, got {LibraryHomeWorkspaceHost.RenderedCardCount}.");
            }
            LibraryHomeWorkspaceHost.ResetFilters();
            UpdateLayout();
            if (!string.IsNullOrEmpty(LibraryHomeWorkspaceHost.ActiveConsoleFilter)
                || LibraryHomeWorkspaceHost.ActiveSortMode != "progress"
                || LibraryHomeWorkspaceHost.IsSortAscending
                || LibraryHomeWorkspaceHost.RenderedCardCount != allRendered
                || search007Count < 1)
            {
                throw new InvalidOperationException($"LibraryHomeWorkspaceHost ResetFilters check failed (all={allRendered}, restored={LibraryHomeWorkspaceHost.RenderedCardCount}, console='{LibraryHomeWorkspaceHost.ActiveConsoleFilter}', sort='{LibraryHomeWorkspaceHost.ActiveSortMode}', asc={LibraryHomeWorkspaceHost.IsSortAscending}).");
            }
            if (LibraryHomeWorkspaceHost.GetVisualDescendants().OfType<Button>().Any(b => string.Equals(b.Name, "HomeScrapeMissingBtn", StringComparison.Ordinal) || string.Equals(b.Content?.ToString(), "Scrape Missing", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("LibraryHomeWorkspaceHost should not show 'Scrape Missing' button.");
            }
            List<string> cardOverlayTexts = LibraryHomeWorkspaceHost
                .GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("gameCoverCardBtn"))
                .SelectMany(b => b.GetVisualDescendants().OfType<Border>().Where(bd => bd.CornerRadius == new CornerRadius(5)))
                .SelectMany(bd => bd.GetVisualDescendants().OfType<TextBlock>())
                .Select(tb => tb.Text ?? "")
                .ToList();
            if (cardOverlayTexts.Any(t => t is "N64" or "PS1" or "PS2" or "PC" || (t.Length == 4 && int.TryParse(t, out int yr) && yr >= 1970 && yr <= 2100)))
            {
                throw new InvalidOperationException($"Game cover cards should not render console or year badges on covers: [{string.Join(", ", cardOverlayTexts)}].");
            }
            if (LibraryHomeWorkspaceHost.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("gameCoverCardBtn")).Any(b => ToolTip.GetTip(b) is not null))
            {
                throw new InvalidOperationException("Home game cover cards should not attach hover tooltips.");
            }
            Console.WriteLine($"[self-test] Home 2:3 cover grid ({allRendered} unified games, centered Title + Progress + Console dropdown + Reset, clean covers) (OK)");

            if (_unifiedGames.Any(g => string.Equals(g.GameKey, "far-cry", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("Far Cry must be removed and must not appear in unified games.");
            }
            if (_unifiedGames.Any(g => g.HasSourceLeakReference && !string.Equals(g.SourceLeakReference?.MaterialType, "Leaked source code", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("Unexpected SourceLeakReference attached to unrelated game.");
            }
            Console.WriteLine("[self-test] Far Cry removed from unified games & SourceLeakReference guard (OK)");

            // Smart ROM title filtering verification
            var cleanTitleExpectations = new (string Raw, string Expected)[]
            {
                ("Armorines - Project S.W.A.R.M. (U) [!]", "Armorines - Project S.W.A.R.M."),
                ("Michigan - Report from Hell (Europe) (En,Fr,Es,It)", "Michigan - Report from Hell"),
                ("Hungry Ghosts (J, En-Translation)", "Hungry Ghosts"),
                ("Shadow Tower Abyss (Japan) (T-En by Mord of Swoonlight v1.0)", "Shadow Tower Abyss"),
                ("Midgard (English v1.0)", "Midgard"),
                ("Darkwatch (USA)", "Darkwatch"),
                ("Resident Evil 2 (1998)", "Resident Evil 2 (1998)"),
                ("STALKER Shadow of Chornobyl - EE", "STALKER Shadow of Chornobyl - EE")
            };
            foreach (var (rawTitle, expectedTitle) in cleanTitleExpectations)
            {
                string actualClean = GameLibraryService.CleanDisplayTitle(rawTitle);
                if (!string.Equals(actualClean, expectedTitle, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"CleanDisplayTitle('{rawTitle}') returned '{actualClean}', expected '{expectedTitle}'.");
                }
            }

            string[] forbiddenRomMarkers = ["(U)", "[!]", "(USA)", "(Europe)", "(En,Fr,Es,It)", "(J, En-Translation)"];
            foreach (string renderedTitle in LibraryHomeWorkspaceHost.GetRenderedTitles())
            {
                if (forbiddenRomMarkers.Any(m => renderedTitle.Contains(m, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException($"Rendered Home card title still contains ROM metadata tag: '{renderedTitle}'.");
                }
            }
            Console.WriteLine("[self-test] Smart ROM title filtering on Home cards & helper cases (OK)");

            var homeCardButtons = LibraryHomeWorkspaceHost
                .GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("gameCoverCardBtn"))
                .ToList();
            Button? FindHomeCardBtn(string title) =>
                homeCardButtons.FirstOrDefault(b => string.Equals(b.Tag as string, title, StringComparison.OrdinalIgnoreCase));
            static List<string> GetHomeCardTexts(Button? b) => b is null
                ? []
                : b.GetVisualDescendants().OfType<TextBlock>().Select(tb => tb.Text ?? "").Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

            UnifiedGameEntry? kf4Entry = _unifiedGames.FirstOrDefault(g =>
                string.Equals(g.GameKey, "king-s-field-iv", StringComparison.OrdinalIgnoreCase)
                && string.Equals(g.Platform, PlatformIds.Ps2, StringComparison.OrdinalIgnoreCase));
            if (kf4Entry is not null)
            {
                if (!kf4Entry.HasByteMatchReference
                    || string.IsNullOrWhiteSpace(kf4Entry.ExternalPcPortName)
                    || !kf4Entry.ExternalPcPortName.Contains("holyland", StringComparison.OrdinalIgnoreCase)
                    || Math.Abs(kf4Entry.DecompPercent - 100.0) > 0.01
                    || Math.Abs(kf4Entry.PcPortPercent - 100.0) > 0.01)
                {
                    throw new InvalidOperationException(
                        $"King's Field IV expected byte-match + holyland 100%, got byteMatch={kf4Entry.HasByteMatchReference}, port='{kf4Entry.ExternalPcPortName}', decomp={kf4Entry.DecompPercent}, pcPort={kf4Entry.PcPortPercent}.");
                }
                List<string> kf4Card = GetHomeCardTexts(FindHomeCardBtn(kf4Entry.DisplayTitle));
                string expectedKf4Label = kf4Entry.IsPlayableOnGitHub ? "Finished" : (kf4Entry.CustomCardLabel ?? "Mod Ready");
                if (!kf4Card.Contains(expectedKf4Label, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException($"King's Field IV Home card missing '{expectedKf4Label}' label: [{string.Join(", ", kf4Card)}].");
                }
            }

            foreach (UnifiedGameEntry finishedEntry in _unifiedGames.Where(g => g.IsPlayableOnGitHub))
            {
                Button? finishedBtn = FindHomeCardBtn(finishedEntry.DisplayTitle);
                List<string> finishedTexts = GetHomeCardTexts(finishedBtn);
                bool hasFinishedTextBlock = finishedBtn is not null && finishedBtn
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(tb => string.Equals(tb.Name, "FinishedLabel", StringComparison.Ordinal)
                               && string.Equals(tb.Text, "Finished", StringComparison.Ordinal));
                if (!hasFinishedTextBlock || finishedTexts.Contains("Mod Ready", StringComparer.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Home card '{finishedEntry.DisplayTitle}' expected gold 'Finished' label without 'Mod Ready': [{string.Join(", ", finishedTexts)}].");
                }
            }

            foreach (string playableKey in new[] { "007-the-world-is-not-enough", "castlevania-legacy-of-darkness-u", "king-s-field-iv" })
            {
                UnifiedGameEntry? playableEntry = _unifiedGames.FirstOrDefault(g =>
                    string.Equals(g.GameKey, playableKey, StringComparison.OrdinalIgnoreCase));
                if (playableEntry is null || playableEntry.IsPlayableOnGitHub || !Views.LibraryHomeWorkspaceView.IsCustomPlayableLabel(playableEntry.CustomCardLabel))
                {
                    continue;
                }
                Button? playableBtn = FindHomeCardBtn(playableEntry.DisplayTitle);
                List<string> playableTexts = GetHomeCardTexts(playableBtn);
                bool hasCustomTextBlock = playableBtn is not null && playableBtn
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(tb => string.Equals(tb.Name, "CustomCardLabelText", StringComparison.Ordinal)
                               && string.Equals(tb.Text, "Playable", StringComparison.Ordinal));
                if (!hasCustomTextBlock || playableTexts.Contains("Mod Ready", StringComparer.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Home card '{playableEntry.DisplayTitle}' expected custom 'Playable' label without 'Mod Ready': [{string.Join(", ", playableTexts)}].");
                }
            }

            foreach (string snapshotTitle in new[] { "Castlevania - Legacy of Darkness", "Jet Force Gemini", "Evergrace" })
            {
                UnifiedGameEntry? snapEntry = _unifiedGames.FirstOrDefault(g =>
                    string.Equals(g.DisplayTitle, snapshotTitle, StringComparison.OrdinalIgnoreCase)
                    && g.Snapshot is not null);
                if (snapEntry is null) continue;
                List<string> snapCard = GetHomeCardTexts(FindHomeCardBtn(snapEntry.DisplayTitle));
                if (snapCard.Contains("byte-match", StringComparer.Ordinal))
                {
                    throw new InvalidOperationException($"Snapshot-backed game '{snapshotTitle}' should not render 'byte-match' label on Home card.");
                }
            }
            Console.WriteLine("[self-test] Reference-backed byte-match & PC port card labels (King's Field IV / Snapshot guard) (OK)");

            var publishedEntries = _unifiedGames.Where(g => g.IsPublishedOnGitHub).ToList();
            string publishedRoot = PublishedWorkspaceService.GetPublishedRoot(_workspaceRegistry.GolemRoot);
            bool hasPublishedRepoDirs = Directory.Exists(publishedRoot)
                && Directory.EnumerateDirectories(publishedRoot, "*", SearchOption.TopDirectoryOnly)
                    .Any(d => !System.IO.Path.GetFileName(d).StartsWith('.'));
            if (hasPublishedRepoDirs && publishedEntries.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Published directory '{publishedRoot}' contains repo folder(s) but 0 entries matched in unified catalog.");
            }
            if (hasPublishedRepoDirs && publishedEntries.Count > 0)
            {
                foreach (UnifiedGameEntry pubEntry in publishedEntries)
                {
                    Button? pubBtn = FindHomeCardBtn(pubEntry.DisplayTitle);
                    List<string> pubCardTexts = GetHomeCardTexts(pubBtn);
                    if (pubCardTexts.Contains("published on github", StringComparer.Ordinal))
                    {
                        throw new InvalidOperationException($"Published game '{pubEntry.DisplayTitle}' should no longer show bottom 'published on github' text.");
                    }

                    Grid? starBadge = pubBtn?.GetVisualDescendants().OfType<Grid>().FirstOrDefault(g => string.Equals(g.Name, "PublishedStarBadge", StringComparison.Ordinal));
                    var starPath = starBadge?.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().FirstOrDefault(p => string.Equals(p.Name, "PublishedStarIcon", StringComparison.Ordinal));
                    if (starBadge is null
                        || starPath is null
                        || starBadge.HorizontalAlignment != Avalonia.Layout.HorizontalAlignment.Left
                        || starBadge.VerticalAlignment != Avalonia.Layout.VerticalAlignment.Top
                        || !Equals(starBadge.Tag, pubEntry.IsPlayableOnGitHub ? "solid-gold-star" : "github-logo"))
                    {
                        throw new InvalidOperationException($"Published game '{pubEntry.DisplayTitle}' missing top-left GitHub/star indicator.");
                    }
                    if (!pubEntry.IsPlayableOnGitHub && (starPath.Fill is null || ReferenceEquals(starPath.Fill, Brushes.Transparent)))
                    {
                        throw new InvalidOperationException($"Non-playable published game '{pubEntry.DisplayTitle}' should render filled GitHub logo.");
                    }
                }

                if (kf4Entry is not null
                    && (Directory.Exists(System.IO.Path.Combine(publishedRoot, "PS2-kings-field-iv"))
                        || Directory.Exists(System.IO.Path.Combine(publishedRoot, "kf4ps2"))
                        || Directory.Exists(System.IO.Path.Combine(publishedRoot, "kf4ps2-golem")))
                    && !kf4Entry.IsPublishedOnGitHub)
                {
                    throw new InvalidOperationException("King's Field IV should match Published/kf4ps2.");
                }

                // Verify solid gold star transitions cleanly + Progress ↓/↑ ordering when IsPlayable is enabled
                bool prevPlayable = publishedEntries[0].PublishedRepo!.IsPlayable;
                try
                {
                    publishedEntries[0].PublishedRepo!.IsPlayable = true;
                    LibraryHomeWorkspaceHost.SetSortMode("progress", ascending: false);
                    UpdateLayout();
                    var finishedTitles = LibraryHomeWorkspaceHost.GetRenderedTitles();
                    if (!string.Equals(finishedTitles[0], publishedEntries[0].DisplayTitle, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Progress descending sort should place declared-Finished '{publishedEntries[0].DisplayTitle}' first, got '{finishedTitles[0]}'.");
                    }

                    LibraryHomeWorkspaceHost.SetSortMode("progress", ascending: true);
                    UpdateLayout();
                    var ascendingTitles = LibraryHomeWorkspaceHost.GetRenderedTitles();
                    int finishedIdx = ascendingTitles.ToList().FindIndex(t => string.Equals(t, publishedEntries[0].DisplayTitle, StringComparison.OrdinalIgnoreCase));
                    if (finishedIdx < ascendingTitles.Count - publishedEntries.Count)
                    {
                        throw new InvalidOperationException($"Progress ascending sort placed declared-Finished game too early at index {finishedIdx} of {ascendingTitles.Count}.");
                    }

                    Button? toggledBtn = LibraryHomeWorkspaceHost
                        .GetVisualDescendants()
                        .OfType<Button>()
                        .Where(b => b.Classes.Contains("gameCoverCardBtn"))
                        .FirstOrDefault(b => string.Equals(b.Tag as string, publishedEntries[0].DisplayTitle, StringComparison.OrdinalIgnoreCase));
                    Grid? solidBadge = toggledBtn?.GetVisualDescendants().OfType<Grid>().FirstOrDefault(g => string.Equals(g.Name, "PublishedStarBadge", StringComparison.Ordinal));
                    var solidPath = solidBadge?.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().FirstOrDefault(p => string.Equals(p.Name, "PublishedStarIcon", StringComparison.Ordinal));
                    if (solidBadge is null || solidPath is null || !Equals(solidBadge.Tag, "solid-gold-star") || ReferenceEquals(solidPath.Fill, Brushes.Transparent))
                    {
                        throw new InvalidOperationException($"Playable published game '{publishedEntries[0].DisplayTitle}' did not render solid gold star.");
                    }
                }
                finally
                {
                    publishedEntries[0].PublishedRepo!.IsPlayable = prevPlayable;
                    LibraryHomeWorkspaceHost.ResetFilters();
                    UpdateLayout();
                }

                // Verify SetPublishedFinished persists isPlayable to .golem-published.json in an isolated temp folder
                string tempPubDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"golem_pub_finish_{Guid.NewGuid():N}");
                try
                {
                    Directory.CreateDirectory(tempPubDir);
                    var tempRepo = new Models.PublishedRepoInfo
                    {
                        GameKey = "selftest-game",
                        RepoName = "selftest-golem",
                        RepoUrl = "https://github.com/Golem-and-Kiln/selftest-golem",
                        LocalPublishedDir = tempPubDir,
                        IsPlayable = false
                    };
                    if (!PublishedWorkspaceService.SetPublishedFinished(tempRepo, true) || !tempRepo.IsPlayable)
                    {
                        throw new InvalidOperationException("SetPublishedFinished(true) failed in isolated folder.");
                    }
                    string persistedJson = File.ReadAllText(System.IO.Path.Combine(tempPubDir, PublishedWorkspaceService.ManifestFileName));
                    if (!persistedJson.Contains("\"isPlayable\": true", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"SetPublishedFinished did not persist isPlayable=true: {persistedJson}");
                    }
                    if (!PublishedWorkspaceService.SetPublishedFinished(tempRepo, false) || tempRepo.IsPlayable)
                    {
                        throw new InvalidOperationException("SetPublishedFinished(false) failed to revert in isolated folder.");
                    }
                }
                finally
                {
                    try { Directory.Delete(tempPubDir, recursive: true); } catch { }
                }

                OpenGameDetail(publishedEntries[0], Views.GameDetailWorkspaceView.TabInfo, pushHistory: false);
                UpdateLayout();
                if (!GameDetailWorkspaceHost.IsPublishedBadgeVisible)
                {
                    throw new InvalidOperationException($"GameDetail header missing 'Published on GitHub' badge for '{publishedEntries[0].DisplayTitle}'.");
                }
                if (!GameDetailWorkspaceHost.IsHeaderGitHubButtonVisible
                    || !string.Equals(GameDetailWorkspaceHost.HeaderGitHubButtonLabel, "GitHub ↗", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"GameDetail header missing 'GitHub ↗' button for '{publishedEntries[0].DisplayTitle}' (visible={GameDetailWorkspaceHost.IsHeaderGitHubButtonVisible}, label='{GameDetailWorkspaceHost.HeaderGitHubButtonLabel}').");
                }
                if (GameDetailWorkspaceHost.GetVisualDescendants().OfType<TextBlock>().Any(tb => string.Equals(tb.Text, "PUBLISHED ON GITHUB (UNIFIED WORKSPACE)", StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException("PUBLISHED ON GITHUB (UNIFIED WORKSPACE) card should be removed from GameDetailWorkspaceView.");
                }
                SelectWorkspaceView(ViewHome, persist: false);
                UpdateLayout();
                Console.WriteLine($"[self-test] Top-left GitHub logo / solid gold star & unified Published/ workspace ({publishedEntries.Count} repo(s)) (OK)");
            }
        }

        _referenceSubTab = Views.ReferenceLibraryWorkspaceView.SubTabAll;
        SelectWorkspaceView(ViewReferenceLibrary, persist: false);
        UpdateLayout();
        if (!ReferenceLibraryWorkspaceHost.IsVisible
            || !ReferenceLibraryWorkspaceHost.IsReferenceTableVisible
            || ReferenceLibraryWorkspaceHost.IsCardsViewVisible
            || !ReferenceTopActionsPanel.IsVisible
            || !Equals(TopRefLinkFolderBtn.Content, "New Reference")
            || LibraryHomeWorkspaceHost.IsVisible
            || NavHomeBtn.BorderBrush != Brushes.Transparent
            || NavReferenceBtn.BorderBrush == Brushes.Transparent
            || GameMoreOptionsBtn.IsVisible
            || !string.IsNullOrEmpty(TopbarTitleText.Text))
        {
            throw new InvalidOperationException("Reference tab should show list table view, show ReferenceTopActionsPanel, and highlight Reference.");
        }
        IReadOnlyList<string> refTitles = ReferenceLibraryWorkspaceHost.GetRenderedTitles();
        if (!refTitles.Any(t => string.Equals(t, "ICO", StringComparison.OrdinalIgnoreCase))
            || !refTitles.Any(t => string.Equals(t, "King's Field IV", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Expected ICO and King's Field IV in Reference, got: {string.Join(", ", refTitles)}");
        }

        List<string> refListTexts = ReferenceLibraryWorkspaceHost
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .Select(tb => tb.Text ?? "")
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();
        if (!refListTexts.Any(t => string.Equals(t, "Byte-matching decompilation", StringComparison.Ordinal))
            || refListTexts.Any(t => t.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
            || refListTexts.Any(t => t.Contains("Open Folder →", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Reference list rows should display material type (Byte-matching decompilation) instead of GitHub URLs or 'Open Folder →'.");
        }

        ReferenceLibraryWorkspaceHost.SetSortMode("alphabet", ascending: true);
        IReadOnlyList<string> refAlphaAsc = ReferenceLibraryWorkspaceHost.GetRenderedTitles().ToList();
        if (!refAlphaAsc.SequenceEqual(refAlphaAsc.OrderBy(t => t, StringComparer.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Reference alphabet ascending sort check failed.");
        }
        ReferenceLibraryWorkspaceHost.ToggleSortMode("alphabet");
        IReadOnlyList<string> refAlphaDesc = ReferenceLibraryWorkspaceHost.GetRenderedTitles().ToList();
        if (ReferenceLibraryWorkspaceHost.SortAscending
            || !refAlphaDesc.SequenceEqual(refAlphaAsc.OrderByDescending(t => t, StringComparer.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Reference alphabet descending toggle check failed.");
        }
        foreach (string sortMode in new[] { "console", "size", "type", "source", "alphabet" })
        {
            ReferenceLibraryWorkspaceHost.SetSortMode(sortMode);
            if (ReferenceLibraryWorkspaceHost.GetRenderedTitles().Count != refAlphaAsc.Count)
            {
                throw new InvalidOperationException($"Reference sort mode '{sortMode}' changed rendered count.");
            }
        }
        ReferenceLibraryWorkspaceHost.SetSortMode("alphabet", ascending: true);

        ReferenceLibraryEntry icoRef = _referenceEntries.First(r => string.Equals(r.Title, "ICO", StringComparison.OrdinalIgnoreCase));
        ReferenceLibraryEntry kfivRef = _referenceEntries.First(r => string.Equals(r.Title, "King's Field IV", StringComparison.OrdinalIgnoreCase));
        if (!string.Equals(icoRef.MaterialType, "Byte-matching decompilation", StringComparison.Ordinal)
            || !string.Equals(kfivRef.MaterialType, "Byte-matching decompilation", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected Byte-matching decompilation material types, got '{icoRef.MaterialType}' and '{kfivRef.MaterialType}'.");
        }

        _navHistory.Clear();
        OpenReferenceDetail(icoRef);
        UpdateLayout();
        if (!ReferenceDetailWorkspaceHost.IsVisible
            || ReferenceLibraryWorkspaceHost.IsVisible
            || GameMoreOptionsBtn.IsVisible
            || !string.IsNullOrEmpty(TopbarTitleText.Text)
            || ReferenceDetailWorkspaceHost.CurrentReport is null
            || !ReferenceDetailWorkspaceHost.CurrentReport.HasProgressData
            || (ReferenceDetailWorkspaceHost.CurrentReport.MatchedFunctions ?? 0) <= 0
            || ReferenceDetailWorkspaceHost.CurrentReport.TopDirectories.Count == 0)
        {
            throw new InvalidOperationException("Reference detail appraisal view check failed for ICO.");
        }

        OpenReferenceDetail(kfivRef);
        UpdateLayout();
        if (!ReferenceDetailWorkspaceHost.IsVisible
            || !string.IsNullOrEmpty(TopbarTitleText.Text)
            || ReferenceDetailWorkspaceHost.CurrentReport is null
            || !ReferenceDetailWorkspaceHost.CurrentReport.HasProgressData
            || (ReferenceDetailWorkspaceHost.CurrentReport.MatchedFunctions ?? 0) <= 0
            || ReferenceDetailWorkspaceHost.CurrentReport.TopDirectories.Count == 0)
        {
            throw new InvalidOperationException("Reference detail appraisal view check failed for King's Field IV.");
        }

        NavigateBack();
        UpdateLayout();
        if (!ReferenceDetailWorkspaceHost.IsVisible || !string.IsNullOrEmpty(TopbarTitleText.Text))
        {
            throw new InvalidOperationException("Back from King's Field IV reference detail should return to ICO reference detail.");
        }
        NavigateBack();
        UpdateLayout();
        if (!ReferenceLibraryWorkspaceHost.IsVisible || ReferenceDetailWorkspaceHost.IsVisible)
        {
            throw new InvalidOperationException("Back from ICO reference detail should return to Reference list.");
        }

        // Verify PC port reference appraisal & rendering in an isolated temp folder (never touching reference_library/).
        string tempPortDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"golem_ref_port_test_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(System.IO.Path.Combine(tempPortDir, "src", "renderer"));
            File.WriteAllText(System.IO.Path.Combine(tempPortDir, "README.md"), "# Sample Native Port\n\nA native PC port powered by SDL2, Vulkan, and Dear ImGui.\n");
            File.WriteAllText(System.IO.Path.Combine(tempPortDir, "CMakeLists.txt"), "cmake_minimum_required(VERSION 3.20)\nproject(sample_port)\nfind_package(SDL2 REQUIRED)\nfind_package(Vulkan REQUIRED)\nadd_executable(sample_port src/main.cpp)\n");
            File.WriteAllText(System.IO.Path.Combine(tempPortDir, "src", "main.cpp"), "int main() { return 0; }\n");
            File.WriteAllText(System.IO.Path.Combine(tempPortDir, "src", "renderer", "vk_present.cpp"), "void present_vk() {}\n");

            ReferenceLibraryEntry syntheticPort = WorkspaceRegistryService.InspectReferenceFolder(tempPortDir, labelOverride: "Sample Port", categoryHint: "pc_port", platformOverride: PlatformIds.Ps2);
            ReferenceAppraisalReport syntheticReport = ReferenceAppraisalService.Appraise(syntheticPort);
            if (!string.Equals(syntheticPort.MaterialType, "Native PC port", StringComparison.Ordinal)
                || syntheticReport.PortArchitectureHighlights.Count == 0)
            {
                throw new InvalidOperationException("PC port reference appraisal did not detect Native PC port architecture highlights.");
            }
            ReferenceDetailWorkspaceHost.Bind(syntheticPort, null, null);
            UpdateLayout();
            Console.WriteLine("[self-test] Reference appraisal (Decomp + PC Port) (OK)");
        }
        finally
        {
            try { if (Directory.Exists(tempPortDir)) Directory.Delete(tempPortDir, recursive: true); } catch { }
        }
        _navHistory.Clear();
        _referenceSubTab = Views.ReferenceLibraryWorkspaceView.SubTabAll;
        SelectWorkspaceView(ViewReferenceLibrary, persist: false);
        UpdateLayout();
        if (!ReferenceTopActionsPanel.IsVisible)
        {
            throw new InvalidOperationException("Reference view should show ReferenceTopActionsPanel in the topbar.");
        }

        foreach (string v in new[] { ViewToolchain, ViewSettings, ViewBugReports, ViewGdds, ViewHelp, ViewHome })
        {
            SelectWorkspaceView(v, persist: false);
            UpdateLayout();
        }

        // Verify empty state in LibraryHomeWorkspaceHost when 0 games exist
        LibraryHomeWorkspaceHost.Bind([], _metadataService);
        UpdateLayout();
        if (!LibraryHomeWorkspaceHost.IsEmptyStateVisible)
        {
            throw new InvalidOperationException("LibraryHomeWorkspaceHost empty state did not show when 0 games were bound.");
        }
        RebuildUnifiedCatalog(forceCardRebuild: true);
        UpdateLayout();
        if (_unifiedGames.Count > 0 && LibraryHomeWorkspaceHost.IsEmptyStateVisible)
        {
            throw new InvalidOperationException("LibraryHomeWorkspaceHost empty state remained visible with games present.");
        }
        Console.WriteLine("[self-test] Home empty state toggle (OK)");

        foreach (string topic in new[] { "glossary", "pcport", "publish", "process", "pcgames", "ecosystem", "index" })
        {
            HelpWorkspaceHost.SelectTopic(topic);
            if (!string.Equals(HelpWorkspaceHost.ActiveTopic, topic, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Help topic '{topic}' failed.");
            }
        }
        Console.WriteLine("[self-test] Help workspace index + 6 chapters (OK)");

        foreach (string scope in new[] { "shared", "pc", "n64", "ps1", "ps2", "psp", "psvita", "wiiu", "misc", "agents" })
        {
            SettingsWorkspaceHost.SelectScope(scope);
            if (!string.Equals(SettingsWorkspaceHost.ActiveScopeId, scope, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Settings toolchain scope '{scope}' failed.");
            }
        }
        if (!SettingsWorkspaceHost.IsAgentsPanelVisible || SettingsWorkspaceHost.IsToolchainCardsPanelVisible)
        {
            throw new InvalidOperationException("Toolchain Agents tab should display AI Agent Guide & Live Context panel without tool cards.");
        }
        if (SettingsWorkspaceHost.AgentDocsCardCount < 10 || SettingsWorkspaceHost.AgentPromptsCardCount < 6)
        {
            throw new InvalidOperationException($"Toolchain Agents tab should list all agent docs (>=10) and prompt generators (>=6), got docs={SettingsWorkspaceHost.AgentDocsCardCount}, prompts={SettingsWorkspaceHost.AgentPromptsCardCount}.");
        }

        bool origPinCustom = _workspaceRegistry.GetPinCustomToolchainFirst();
        string? tempCustomId = null;
        try
        {
            SettingsWorkspaceHost.SetPinCustomToolchainFirst(false);
            SettingsWorkspaceHost.SelectScope(Views.SettingsWorkspaceView.ScopeCustom);
            if (!SettingsWorkspaceHost.IsCustomPanelVisible
                || SettingsWorkspaceHost.IsAgentsPanelVisible
                || SettingsWorkspaceHost.IsToolchainCardsPanelVisible)
            {
                throw new InvalidOperationException("Toolchain Custom tab should display CustomPanel without AgentsPanel or built-in tool cards.");
            }

            IReadOnlyList<string> unpinnedTabs = SettingsWorkspaceHost.GetRenderedScopeTabLabels();
            if (unpinnedTabs.Count < 8
                || !string.Equals(unpinnedTabs[^2], "Agents", StringComparison.Ordinal)
                || !string.Equals(unpinnedTabs[^1], "Custom", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unpinned Custom tab should sit immediately to the right of Agents, got: [{string.Join(", ", unpinnedTabs)}].");
            }

            SettingsWorkspaceHost.SetPinCustomToolchainFirst(true);
            if (!_workspaceRegistry.GetPinCustomToolchainFirst() || !SettingsWorkspaceHost.IsCustomPinnedFirst)
            {
                throw new InvalidOperationException("PinCustomToolchainFirst did not persist when enabled.");
            }

            IReadOnlyList<string> pinnedTabs = SettingsWorkspaceHost.GetRenderedScopeTabLabels();
            if (pinnedTabs.Count < 8
                || !string.Equals(pinnedTabs[0], "Custom", StringComparison.Ordinal)
                || !string.Equals(pinnedTabs[1], "Baseline", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Pinned Custom tab should sit immediately to the left of Baseline, got: [{string.Join(", ", pinnedTabs)}].");
            }

            int beforeCount = SettingsWorkspaceHost.CustomToolCardCount;
            CustomToolchainItem addedCustom = _workspaceRegistry.SaveCustomToolchainItem(new CustomToolchainItem
            {
                Name = "SelfTest Custom Utility",
                Description = "Synthetic test entry",
                SourceKind = "local",
                LocalPath = Environment.ProcessPath ?? System.IO.Path.Combine(_hubRoot, "Kiln.exe")
            });
            tempCustomId = addedCustom.Id;
            SettingsWorkspaceHost.RefreshToolchainStatus();
            if (SettingsWorkspaceHost.CustomToolCardCount != beforeCount + 1)
            {
                throw new InvalidOperationException($"Expected CustomToolCardCount={beforeCount + 1}, got {SettingsWorkspaceHost.CustomToolCardCount}.");
            }

            GolemAiContextSnapshot customCtx = _workspaceRegistry.BuildAiContext(
                _hubRoot, _toolchainService, _resolvedProjects, _activePlatformId, _selectedGameTitle, _activeViewId, _referenceEntries, computeLiveModDiffs: false);
            if (!customCtx.Toolchain.Any(t => string.Equals(t.Id, tempCustomId, StringComparison.Ordinal) && string.Equals(t.Scope, "custom", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Custom toolchain item was not exported into golem_context.json snapshot.");
            }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(tempCustomId))
            {
                _workspaceRegistry.RemoveCustomToolchainItem(tempCustomId);
            }
            SettingsWorkspaceHost.SetPinCustomToolchainFirst(origPinCustom);
            SettingsWorkspaceHost.RefreshToolchainStatus();
        }
        Console.WriteLine("[self-test] Toolchain Custom tab + Pin to front of line + AI context export (OK)");

        SettingsWorkspaceHost.SelectScope("shared");
        ToolchainManagerService.RunSelfTestImportRoundTrip();
        ToolchainManagerService.RunSelfTestExternalLinkRoundTrip();
        ToolchainManagerService.RunSelfTestMultiSegmentDownload();
        ToolchainManagerService.RunSelfTestToolchainCache();
        WorkspaceRegistryService.RunSelfTest();
        CrossOsPath.RunSelfTest(_workspaceRegistry.GolemRoot);
        PcGameDeployService.RunSelfTest();
        ModWorkspaceService.RunSelfTest();
        BinaryCodeEstimatorService.RunSelfTest();
        _ = new ToolchainManagerService().GetMissingRequiredForPlatform(PlatformIds.N64, _hubRoot);
        _ = new ToolchainManagerService().GetMissingRequiredForPlatform(PlatformIds.Psp, _hubRoot);
        _ = new ToolchainManagerService().GetMissingRequiredForPlatform(PlatformIds.PsVita, _hubRoot);
        _ = new ToolchainManagerService().GetMissingRequiredForPlatform(PlatformIds.WiiU, _hubRoot);
        Console.WriteLine("[self-test] BinaryCodeEstimatorService (PE/PS2/PS1/N64) (OK)");
        Console.WriteLine("[self-test] Toolchain 9 scopes + Agents tab + ZIP import + External link + Workspace registry + PC Deploy + ModWorkspaceService (OK)");

        // Verify Home empty state & disconnected context menu on legacy HomeWorkspaceHost unit test
        var emptyMap = _providers.ToDictionary(p => p.Id, _ => (IReadOnlyList<GameCanvasSnapshot>)Array.Empty<GameCanvasSnapshot>());
        HomeWorkspaceHost.Bind(emptyMap, Views.HomeWorkspaceView.SubTabDecomps, _hubRoot, (_, _, _) => { });
        if (!HomeWorkspaceHost.IsEmptyStateVisible)
        {
            throw new InvalidOperationException("HomeWorkspaceView empty state did not show when 0 games were bound.");
        }
        HomeWorkspaceHost.SetOverlayOnlyMode(true);
        HomeWorkspaceHost.IsVisible = false;

        if (NormalizeViewId("settings") != ViewSettings
            || NormalizeViewId("toolchain") != ViewToolchain
            || NormalizeViewId("toolkit") != ViewToolchain
            || NormalizeViewId("workspace") != ViewHome
            || NormalizeViewId("gamedetail") != ViewGameDetail
            || NormalizeViewId("observer") != ViewGameDetail
            || NormalizeViewId("pcport") != ViewGameDetail
            || NormalizeViewId("mods") != ViewHome)
        {
            throw new InvalidOperationException("View alias normalization failed for settings/toolchain/home/gamedetail.");
        }

        // Verify Settings view, Library & Metadata (SteamGridDB key + Scrape button), SearchFoldersRecursively, DownloadToolsAsNeeded, and sorted install order
        if (new GolemWorkspaceConfig().SearchFoldersRecursively)
        {
            throw new InvalidOperationException("GolemWorkspaceConfig.SearchFoldersRecursively should default to false.");
        }
        if (!new GolemWorkspaceConfig().DownloadToolsAsNeeded)
        {
            throw new InvalidOperationException("GolemWorkspaceConfig.DownloadToolsAsNeeded should default to true.");
        }
        bool origRecSearch = _workspaceRegistry.GetSearchFoldersRecursively();
        bool origDownloadAsNeeded = _workspaceRegistry.GetDownloadToolsAsNeeded();
        string origSgdbKey = _workspaceRegistry.GetSteamGridDbApiKey();
        try
        {
            SelectWorkspaceView(ViewSettings, persist: false);
            UpdateLayout();
            if (!AppSettingsWorkspaceHost.IsVisible || SettingsWorkspaceHost.IsVisible || !string.IsNullOrEmpty(TopbarTitleText.Text))
            {
                throw new InvalidOperationException("Settings view visibility/title check failed.");
            }
            if (!AppSettingsWorkspaceHost.IsScrapeMissingButtonVisible)
            {
                throw new InvalidOperationException("Settings Library & Metadata Scrape Missing Art & Metadata button was not visible.");
            }
            AppSettingsWorkspaceHost.SelectSection(Views.AppSettingsWorkspaceView.SectionLibrary);
            if (!string.Equals(AppSettingsWorkspaceHost.ActiveSectionId, Views.AppSettingsWorkspaceView.SectionLibrary, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Settings TOC section switch to 'library' failed.");
            }
            AppSettingsWorkspaceHost.SetSteamGridDbApiKey("selftest_sgdb_dummy_key");
            if (!AppSettingsWorkspaceHost.HasSteamGridDbApiKey || !string.Equals(_workspaceRegistry.GetSteamGridDbApiKey(), "selftest_sgdb_dummy_key", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Settings SteamGridDB API key persistence check failed.");
            }
            AppSettingsWorkspaceHost.SetSteamGridDbApiKey(origSgdbKey);
            bool hasInPageBackBtn = AppSettingsWorkspaceHost
                .GetVisualDescendants()
                .OfType<Button>()
                .Any(b => (b.Content?.ToString() ?? "").Contains("Back", StringComparison.OrdinalIgnoreCase)
                    || b.GetVisualDescendants().OfType<TextBlock>().Any(tb => (tb.Text ?? "").Contains("Back", StringComparison.OrdinalIgnoreCase)));
            if (hasInPageBackBtn)
            {
                throw new InvalidOperationException("Settings view should rely on Golem's universal topbar back button with no in-page back button.");
            }

            AppSettingsWorkspaceHost.SetDownloadToolsAsNeeded(false);
            UpdateLayout();
            if (AppSettingsWorkspaceHost.IsDownloadToolsAsNeededEnabled || _workspaceRegistry.GetDownloadToolsAsNeeded())
            {
                throw new InvalidOperationException("Settings DownloadToolsAsNeeded checkbox did not persist false.");
            }
            AppSettingsWorkspaceHost.SetDownloadToolsAsNeeded(true);
            UpdateLayout();
            if (!AppSettingsWorkspaceHost.IsDownloadToolsAsNeededEnabled || !_workspaceRegistry.GetDownloadToolsAsNeeded())
            {
                throw new InvalidOperationException("Settings DownloadToolsAsNeeded checkbox did not persist true.");
            }

            bool origHideFinished = _workspaceRegistry.GetHideFinishedGames();
            try
            {
                AppSettingsWorkspaceHost.SetHideFinishedGames(true);
                UpdateLayout();
                if (!AppSettingsWorkspaceHost.IsHideFinishedGamesEnabled || !_workspaceRegistry.GetHideFinishedGames())
                {
                    throw new InvalidOperationException("Settings HideFinishedGames checkbox did not persist true.");
                }
                int expectedVisible = _unifiedGames.Count(g => !g.IsPlayableOnGitHub);
                if (LibraryHomeWorkspaceHost.RenderedCardCount != expectedVisible)
                {
                    throw new InvalidOperationException($"HideFinishedGames=true should render {expectedVisible} non-finished card(s), got {LibraryHomeWorkspaceHost.RenderedCardCount}.");
                }
                AppSettingsWorkspaceHost.SetHideFinishedGames(false);
                UpdateLayout();
                if (AppSettingsWorkspaceHost.IsHideFinishedGamesEnabled || _workspaceRegistry.GetHideFinishedGames())
                {
                    throw new InvalidOperationException("Settings HideFinishedGames checkbox did not persist false.");
                }
                if (LibraryHomeWorkspaceHost.RenderedCardCount != _unifiedGames.Count)
                {
                    throw new InvalidOperationException($"HideFinishedGames=false should render {_unifiedGames.Count} card(s), got {LibraryHomeWorkspaceHost.RenderedCardCount}.");
                }
            }
            finally
            {
                AppSettingsWorkspaceHost.SetHideFinishedGames(origHideFinished);
            }

            // Verify GameMetadataService hot-reloads external edits and falls back across image extensions
            string tempMetaRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"kiln_meta_hotreload_{Guid.NewGuid():N}");
            try
            {
                string tempUserData = System.IO.Path.Combine(tempMetaRoot, "userdata");
                string tempMedia = System.IO.Path.Combine(tempUserData, "media");
                Directory.CreateDirectory(tempMedia);
                var tempMetaSvc = new GameMetadataService(tempMetaRoot);
                File.WriteAllText(
                    tempMetaSvc.MetadataFilePath,
                    """{"SchemaVersion":1,"Games":{"test-game":{"GameKey":"test-game","HeroFileName":"test-game_hero.png"}}}""");
                GameMetadataRecord? firstMeta = tempMetaSvc.Get("test-game");
                if (!string.Equals(firstMeta?.HeroFileName, "test-game_hero.png", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("GameMetadataService initial load failed.");
                }
                string fallbackHeroPath = System.IO.Path.Combine(tempMedia, "test-game_hero.jpg");
                File.WriteAllBytes(fallbackHeroPath, [0xFF, 0xD8, 0xFF, 0xE0]);
                if (!string.Equals(tempMetaSvc.ResolveMediaPath("test-game_hero.png"), fallbackHeroPath, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("GameMetadataService ResolveMediaPath sibling extension fallback failed.");
                }
                System.Threading.Thread.Sleep(25);
                File.WriteAllText(
                    tempMetaSvc.MetadataFilePath,
                    """{"SchemaVersion":1,"Games":{"test-game":{"GameKey":"test-game","HeroFileName":"test-game_hero.jpg"}}}""");
                File.SetLastWriteTimeUtc(tempMetaSvc.MetadataFilePath, DateTime.UtcNow.AddSeconds(2));
                GameMetadataRecord? reloadedMeta = tempMetaSvc.Get("test-game");
                if (!string.Equals(reloadedMeta?.HeroFileName, "test-game_hero.jpg", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("GameMetadataService did not hot-reload external game_metadata.json edit.");
                }
            }
            finally
            {
                try { if (Directory.Exists(tempMetaRoot)) Directory.Delete(tempMetaRoot, recursive: true); } catch { }
            }

            AppSettingsWorkspaceHost.SelectSection(Views.AppSettingsWorkspaceView.SectionScanning);
            if (!string.Equals(AppSettingsWorkspaceHost.ActiveSectionId, Views.AppSettingsWorkspaceView.SectionScanning, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Settings TOC section switch to 'scanning' failed.");
            }
            AppSettingsWorkspaceHost.SelectSection(Views.AppSettingsWorkspaceView.SectionBugReports);
            if (!string.Equals(AppSettingsWorkspaceHost.ActiveSectionId, Views.AppSettingsWorkspaceView.SectionBugReports, StringComparison.Ordinal)
                || !AppSettingsWorkspaceHost.IsClearBugArchiveButtonVisible
                || string.IsNullOrWhiteSpace(AppSettingsWorkspaceHost.BugArchiveSizeLabel))
            {
                throw new InvalidOperationException("Settings Bug Reports section / Clear Archive button + size check failed.");
            }
            AppSettingsWorkspaceHost.SelectSection(Views.AppSettingsWorkspaceView.SectionGolemPlay);
            if (!string.Equals(AppSettingsWorkspaceHost.ActiveSectionId, Views.AppSettingsWorkspaceView.SectionGolemPlay, StringComparison.Ordinal)
                || !AppSettingsWorkspaceHost.IsSendAllSavesButtonVisible)
            {
                throw new InvalidOperationException("Settings Golem section / Send All Save Files button check failed.");
            }
            AppSettingsWorkspaceHost.SelectSection(Views.AppSettingsWorkspaceView.SectionAbout);
            if (!string.Equals(AppSettingsWorkspaceHost.ActiveSectionId, Views.AppSettingsWorkspaceView.SectionAbout, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Settings TOC section switch to 'about' failed.");
            }
            AppSettingsWorkspaceHost.SelectSection(Views.AppSettingsWorkspaceView.SectionToolchain);

            AppSettingsWorkspaceHost.SetRecursiveSearch(true);
            UpdateLayout();
            if (!AppSettingsWorkspaceHost.IsRecursiveSearchEnabled || !_workspaceRegistry.GetSearchFoldersRecursively())
            {
                throw new InvalidOperationException("Settings recursive folder toggle did not persist true.");
            }
            AppSettingsWorkspaceHost.SetRecursiveSearch(false);
            UpdateLayout();
            if (AppSettingsWorkspaceHost.IsRecursiveSearchEnabled || _workspaceRegistry.GetSearchFoldersRecursively())
            {
                throw new InvalidOperationException("Settings recursive folder toggle did not persist false.");
            }

            var unsorted = _toolchainService.GetToolsForScope("n64")
                .Concat(_toolchainService.GetToolsForScope("pc"))
                .Concat(_toolchainService.GetToolsForScope("shared"))
                .ToList();
            var sorted = ToolchainManagerService.SortToolsForInstall(unsorted);
            int uvIdx = sorted.FindIndex(t => t.Id == "uv");
            int jdkIdx = sorted.FindIndex(t => t.Id == "jdk");
            int ghidraIdx = sorted.FindIndex(t => t.Id == "ghidra");
            int pyReIdx = sorted.FindIndex(t => t.Id == "python-re");
            int n64PyIdx = sorted.FindIndex(t => t.Id == "n64-python");
            if (uvIdx < 0 || jdkIdx < 0 || ghidraIdx < 0 || pyReIdx < 0 || n64PyIdx < 0
                || !(uvIdx < pyReIdx && uvIdx < n64PyIdx && jdkIdx < ghidraIdx && pyReIdx < n64PyIdx))
            {
                throw new InvalidOperationException("ToolchainManagerService.SortToolsForInstall dependency order check failed.");
            }

            bool HasTool(string scope, string id, bool isOptional)
                => _toolchainService.GetToolsForScope(scope).Any(t => t.Id == id && t.IsOptional == isOptional);
            if (!HasTool("pc", "ghidra", false)
                || !HasTool("pc", "jdk", false)
                || _toolchainService.GetToolsForScope("shared").Any(t => t.Id is "ghidra" or "jdk")
                || !HasTool("shared", "sdl2", true)
                || !HasTool("shared", "git", true)
                || !HasTool("shared", "m2c", true)
                || !HasTool("pc", "minhook", true)
                || !HasTool("pc", "dxvk", true)
                || !HasTool("pc", "quickbms", true)
                || !HasTool("n64", "n64modernruntime", true)
                || !HasTool("n64", "rt64", true)
                || !HasTool("ps1", "psycross", true))
            {
                throw new InvalidOperationException("Toolchain scope/optionality layout check failed.");
            }

            var miscTools = _toolchainService.GetToolsForScope("misc").ToList();
            string[] expectedMiscIds = ["blender-mcp", "x64dbg", "sevenzip", "imhex"];
            if (miscTools.Count != expectedMiscIds.Length
                || !expectedMiscIds.All(id => miscTools.Any(t => t.Id == id && t.IsOptional && ToolchainManagerService.IsAutoDownloadable(t)))
                || miscTools.Any(t => t.Id is "blender" or "xdelta3"))
            {
                throw new InvalidOperationException("Misc scope must contain only downloadable optional tools [blender-mcp, x64dbg, sevenzip, imhex] without blender or xdelta3.");
            }

            SelectWorkspaceView(ViewToolchain, persist: false);
            foreach (string optScope in new[] { "shared", "pc", "n64", "ps1", "misc" })
            {
                SettingsWorkspaceHost.SelectScope(optScope);
                UpdateLayout();
                List<string> headers = SettingsWorkspaceHost
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Select(tb => tb.Text ?? "")
                    .Where(t => t.StartsWith("NOT INSTALLED", StringComparison.Ordinal)
                        || t.StartsWith("INSTALLED", StringComparison.Ordinal)
                        || t.StartsWith("OPTIONAL", StringComparison.Ordinal))
                    .ToList();
                if (headers.Count == 0 || !headers[^1].StartsWith("OPTIONAL · ", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Toolchain scope '{optScope}' did not render OPTIONAL as the bottom section (headers: {string.Join(", ", headers)}).");
                }
                if (optScope == "misc"
                    && SettingsWorkspaceHost.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Link Existing")))
                {
                    throw new InvalidOperationException("Modding / Misc should render Download buttons cleanly without Link Existing.");
                }
            }
            SettingsWorkspaceHost.SelectScope("shared");

            Console.WriteLine("[self-test] Settings view (sheesh.gg TOC, no back btn, DownloadToolsAsNeeded default true, SortToolsForInstall) (OK)");
        }
        finally
        {
            _workspaceRegistry.SetSteamGridDbApiKey(origSgdbKey);
            _workspaceRegistry.SetSearchFoldersRecursively(origRecSearch);
            _workspaceRegistry.SetDownloadToolsAsNeeded(origDownloadAsNeeded);
            AppSettingsWorkspaceHost.Bind(_workspaceRegistry);
        }

        foreach (string v in new[] { ViewHome, ViewReferenceLibrary, ViewBlueprints, ViewBugReports, ViewToolchain, ViewSettings, ViewGdds, ViewHelp, ViewGameDetail })
        {
            SelectWorkspaceView(v, persist: false);
            UpdateLayout();
        }
        if (!GameDetailWorkspaceHost.IsVisible || LibraryHomeWorkspaceHost.IsVisible || HomeWorkspaceHost.IsVisible || ReferenceLibraryWorkspaceHost.IsVisible || BlueprintsWorkspaceHost.IsVisible || BugReportsWorkspaceHost.IsVisible || ModsWorkspaceHost.IsVisible || SettingsWorkspaceHost.IsVisible || AppSettingsWorkspaceHost.IsVisible || GddsWorkspaceHost.IsVisible || HelpWorkspaceHost.IsVisible || HomeTopActionsPanel.IsVisible || ReferenceTopActionsPanel.IsVisible || BlueprintsTopActionsPanel.IsVisible)
        {
            throw new InvalidOperationException("Workspace view visibility switch failed.");
        }
        Console.WriteLine("[self-test] Workspace views Home/GameDetail/Reference/Blueprints/BugReports/Toolchain/Settings/GDDS/Help (OK)");

        // Verify Bug Reports always starts on the newest loaded report on open (ignoring stale/pinned/archived selection)
        try
        {
            DateTime nowUtc = DateTime.UtcNow;
            var syntheticReports = new List<PortBugReportItem>
            {
                new()
                {
                    Id = "pinned_old",
                    GameTitle = "TestGame",
                    Platform = "ps2",
                    PcPortDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "test_bug_port"),
                    Status = "pinned",
                    Timestamp = nowUtc.AddDays(-2).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    PlayerNote = "Old pinned ticket",
                    NotePreview = "Old pinned ticket",
                    SortUtc = nowUtc.AddDays(-2)
                },
                new()
                {
                    Id = "open_older",
                    GameTitle = "TestGame",
                    Platform = "ps2",
                    PcPortDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "test_bug_port"),
                    Status = "open",
                    Timestamp = nowUtc.AddHours(-3).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    PlayerNote = "Older open ticket",
                    NotePreview = "Older open ticket",
                    SortUtc = nowUtc.AddHours(-3)
                },
                new()
                {
                    Id = "open_newest",
                    GameTitle = "TestGame",
                    Platform = "ps2",
                    PcPortDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "test_bug_port"),
                    Status = "open",
                    Timestamp = nowUtc.AddMinutes(-1).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    PlayerNote = "Newest open ticket",
                    NotePreview = "Newest open ticket",
                    SortUtc = nowUtc.AddMinutes(-1)
                },
                new()
                {
                    Id = "archived_newer",
                    GameTitle = "TestGame",
                    Platform = "ps2",
                    PcPortDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "test_bug_port"),
                    Status = "archived",
                    Timestamp = nowUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    PlayerNote = "Archived ticket",
                    NotePreview = "Archived ticket",
                    SortUtc = nowUtc
                }
            };

            BugReportsWorkspaceHost.Bind([], syntheticReports, skipIfUnchanged: false, selectNewest: true);
            if (!string.Equals(BugReportsWorkspaceHost.SelectedReportId, "open_newest", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"BugReports initial selection expected 'open_newest', got '{BugReportsWorkspaceHost.SelectedReportId}'.");
            }

            if (!BugReportsWorkspaceHost.SelectReportForTest("open_older")
                || !string.Equals(BugReportsWorkspaceHost.SelectedReportId, "open_older", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("BugReports failed to select 'open_older' via click.");
            }

            BugReportsWorkspaceHost.Bind([], syntheticReports, skipIfUnchanged: true, selectNewest: false);
            if (!string.Equals(BugReportsWorkspaceHost.SelectedReportId, "open_older", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"BugReports background poll yanked explicit selection; expected 'open_older', got '{BugReportsWorkspaceHost.SelectedReportId}'.");
            }

            BugReportsWorkspaceHost.Bind([], syntheticReports, skipIfUnchanged: true, selectNewest: true);
            if (!string.Equals(BugReportsWorkspaceHost.SelectedReportId, "open_newest", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"BugReports reopen expected 'open_newest', got '{BugReportsWorkspaceHost.SelectedReportId}'.");
            }

            var updatedReports = new List<PortBugReportItem>(syntheticReports)
            {
                new()
                {
                    Id = "open_brand_new",
                    GameTitle = "TestGame",
                    Platform = "ps2",
                    PcPortDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "test_bug_port"),
                    Status = "open",
                    Timestamp = nowUtc.AddSeconds(10).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    PlayerNote = "Brand new report arriving",
                    NotePreview = "Brand new report arriving",
                    SortUtc = nowUtc.AddSeconds(10)
                }
            };
            BugReportsWorkspaceHost.Bind([], updatedReports, skipIfUnchanged: true, selectNewest: false);
            if (!string.Equals(BugReportsWorkspaceHost.SelectedReportId, "open_brand_new", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"BugReports expected newly arrived report 'open_brand_new' before user click, got '{BugReportsWorkspaceHost.SelectedReportId}'.");
            }

            Console.WriteLine("[self-test] BugReports always starts on newest loaded report (OK)");
        }
        finally
        {
            BugReportsWorkspaceHost.Bind(_resolvedProjects, _cachedBugReports, skipIfUnchanged: false, selectNewest: true);
        }

        // Verify Handheld Devices Hub Grid & dotted "Add New Device" card + PIN modal
        SelectWorkspaceView(ViewHandheld, persist: false);
        UpdateLayout();
        if (!HandheldWorkspaceHost.IsVisible || HandheldWorkspaceHost.IsDeviceDetailOpen)
        {
            throw new InvalidOperationException("Handheld view should land on Devices Hub Grid (IsDeviceDetailOpen=false).");
        }
        Grid? devicesHubGrid = HandheldWorkspaceHost.FindControl<Grid>("DevicesHubGrid");
        Grid? deviceDetailGrid = HandheldWorkspaceHost.FindControl<Grid>("DeviceDetailGrid");
        WrapPanel? deviceWrap = HandheldWorkspaceHost.FindControl<WrapPanel>("DeviceCardsWrapPanel");
        if (devicesHubGrid?.IsVisible != true || deviceDetailGrid?.IsVisible != false || deviceWrap is null)
        {
            throw new InvalidOperationException("Handheld DevicesHubGrid/DeviceDetailGrid visibility check failed.");
        }
        Button? addDeviceCardBtn = deviceWrap.Children.OfType<Button>().FirstOrDefault(b => b.Classes.Contains("addDeviceCardBtn"));
        Avalonia.Controls.Shapes.Rectangle? dashedRect = addDeviceCardBtn?
            .GetVisualDescendants()
            .OfType<Avalonia.Controls.Shapes.Rectangle>()
            .FirstOrDefault(r => r.StrokeDashArray is { Count: > 0 });
        List<string> addCardTexts = addDeviceCardBtn?
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .Select(tb => tb.Text ?? "")
            .ToList() ?? [];
        if (addDeviceCardBtn is null || dashedRect is null || !addCardTexts.Contains("Add New Device", StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Handheld DevicesHubGrid missing dotted-border 'Add New Device' card.");
        }
        List<string> visibleHandheldTexts = devicesHubGrid
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(tb => tb.IsVisible)
            .Select(tb => tb.Text ?? "")
            .ToList();
        if (visibleHandheldTexts.Any(t => t.Contains("CONSOLE PC PORTS", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("PIN:", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Handheld DevicesHubGrid should not display old CONSOLE PC PORTS or PC-generated PIN banner.");
        }
        HandheldWorkspaceHost.OpenAddDeviceModal();
        UpdateLayout();
        TextBox? pinNameBox = HandheldWorkspaceHost.FindControl<TextBox>("LinkDeviceNameBox");
        TextBox? pinCodeBox = HandheldWorkspaceHost.FindControl<TextBox>("LinkDevicePinBox");
        if (!HandheldWorkspaceHost.IsAddDeviceModalVisible || pinNameBox is null || pinCodeBox is null)
        {
            throw new InvalidOperationException("Handheld Add New Device modal failed to open with 6-digit PIN + Device Name inputs.");
        }
        if (HandheldWorkspaceHost.FindControl<TextBox>("LinkDeviceManualIpBox") is not null)
        {
            throw new InvalidOperationException("Add New Device modal should no longer contain LinkDeviceManualIpBox.");
        }
        if (AppSettingsWorkspaceHost.FindControl<TextBox>("BackupDeviceIpBox") is null)
        {
            throw new InvalidOperationException("Settings -> Golem missing BackupDeviceIpBox.");
        }
        Point? pinOrigin = pinCodeBox.TranslatePoint(new Point(0, 0), HandheldWorkspaceHost);
        Point? nameOrigin = pinNameBox.TranslatePoint(new Point(0, 0), HandheldWorkspaceHost);
        if (!pinOrigin.HasValue || !nameOrigin.HasValue || pinOrigin.Value.Y >= nameOrigin.Value.Y)
        {
            throw new InvalidOperationException($"Add New Device modal must place 6-digit PIN above Device Name (pinY={pinOrigin?.Y}, nameY={nameOrigin?.Y}).");
        }

        // Simulate real keystroke-by-keystroke typing of "236125" (catches caret doubling back to "236 251")
        pinCodeBox.Text = "";
        pinCodeBox.CaretIndex = 0;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        foreach (char ch in "236125")
        {
            pinCodeBox.RaiseEvent(new Avalonia.Input.TextInputEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.TextInputEvent,
                Source = pinCodeBox,
                Text = ch.ToString()
            });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        if (!string.Equals(pinCodeBox.Text, "236 125", StringComparison.Ordinal) || pinCodeBox.CaretIndex != 7)
        {
            throw new InvalidOperationException($"Keystroke PIN typing '236125' regression: text='{pinCodeBox.Text}', caret={pinCodeBox.CaretIndex}.");
        }

        // Simulate manual space after 3 digits: "236 125"
        pinCodeBox.Text = "";
        pinCodeBox.CaretIndex = 0;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        foreach (char ch in "236 125")
        {
            pinCodeBox.RaiseEvent(new Avalonia.Input.TextInputEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.TextInputEvent,
                Source = pinCodeBox,
                Text = ch.ToString()
            });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        if (!string.Equals(pinCodeBox.Text, "236 125", StringComparison.Ordinal) || pinCodeBox.CaretIndex != 7)
        {
            throw new InvalidOperationException($"Keystroke PIN typing '236 125' failed: text='{pinCodeBox.Text}', caret={pinCodeBox.CaretIndex}.");
        }

        // Direct set/paste check
        pinCodeBox.Text = "499289";
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        UpdateLayout();
        if (!string.Equals(pinCodeBox.Text, "499 289", StringComparison.Ordinal)
            || pinCodeBox.MaxLength != 7
            || !string.Equals(pinCodeBox.Watermark, "000 000", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Add New Device PIN spacing check failed: text='{pinCodeBox.Text}', maxLen={pinCodeBox.MaxLength}, watermark='{pinCodeBox.Watermark}'.");
        }
        HandheldWorkspaceHost.CloseAddDeviceModal();
        UpdateLayout();
        if (HandheldWorkspaceHost.IsAddDeviceModalVisible)
        {
            throw new InvalidOperationException("Handheld Add New Device modal did not close.");
        }

        if (!Golem.Sync.LanDiscoveryService.IsLinkLocalIpv4("169.254.12.34")
            || Golem.Sync.LanDiscoveryService.IsLinkLocalIpv4("10.0.2.144")
            || Golem.Sync.LanDiscoveryService.IsLinkLocalIpv4("169.254.0.0")
            || Golem.Sync.LanDiscoveryService.IsLinkLocalIpv4("169.254.255.255"))
        {
            throw new InvalidOperationException("LanDiscoveryService.IsLinkLocalIpv4 classification check failed.");
        }
        _ = Golem.Sync.LanDiscoveryService.GetWiredNeighborIps();

        if (_buildSyncService is not null)
        {
            const string testWiredPeerId = "selftest_wired_lgo";
            try
            {
                _buildSyncService.InjectSyntheticPeerForTest(new Golem.Sync.PeerAnnouncement
                {
                    PeerId = testWiredPeerId,
                    Alias = "SelfTest Wired Handheld",
                    Role = "play",
                    HostIp = "169.254.42.10",
                    HttpPort = Golem.Sync.GolemSyncDefaults.DefaultPlayPort,
                    Transport = "wired",
                    FreeSpaceBytes = 128L * 1024 * 1024 * 1024
                });
                HandheldWorkspaceHost.Bind(_workspaceRegistry, _buildSyncService, _resolvedProjects);
                UpdateHandheldPeerBadge();
                UpdateLayout();

                bool hasPairedDevices = _workspaceRegistry.GetPairedPlayDevices().Count > 0;
                if (NavHandheldPeerBadge.IsVisible != hasPairedDevices)
                {
                    throw new InvalidOperationException($"Handheld sidebar badge should reflect only added/paired devices (paired={hasPairedDevices}, badgeVisible={NavHandheldPeerBadge.IsVisible}, text='{NavHandheldPeerText.Text}').");
                }

                Button? wiredCardBtn = deviceWrap.Children
                    .OfType<Button>()
                    .FirstOrDefault(b => b.Classes.Contains("gameCoverCardBtn")
                        && b.GetVisualDescendants().OfType<TextBlock>().Any(tb => string.Equals(tb.Text, "WIRED", StringComparison.Ordinal)));
                if (wiredCardBtn is null
                    || Math.Abs(wiredCardBtn.Height - 257) > 0.1
                    || Math.Abs(addDeviceCardBtn.Height - 257) > 0.1)
                {
                    throw new InvalidOperationException($"Device card height check failed: wired={wiredCardBtn?.Height}, add={addDeviceCardBtn.Height}.");
                }

                List<TextBlock> wiredCardTextBlocks = wiredCardBtn
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .ToList();
                TextBlock? titleTb = wiredCardTextBlocks.FirstOrDefault(tb => string.Equals(tb.Text, "SelfTest Wired Handheld", StringComparison.Ordinal));
                if (titleTb is null || titleTb.TextAlignment != TextAlignment.Center)
                {
                    throw new InvalidOperationException($"Device card centered title check failed (alignment={titleTb?.TextAlignment}).");
                }
                if (wiredCardTextBlocks.Any(tb => (tb.Text ?? "").Contains("169.254.42.10", StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException("Device card should display the device title centered inside the card instead of the IP address.");
                }

                List<string> hubWithWiredTexts = deviceWrap
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Select(tb => tb.Text ?? "")
                    .ToList();
                if (!hubWithWiredTexts.Contains("SelfTest Wired Handheld", StringComparer.Ordinal)
                    || !hubWithWiredTexts.Contains("WIRED", StringComparer.Ordinal)
                    || !hubWithWiredTexts.Contains("Add New Device", StringComparer.Ordinal))
                {
                    throw new InvalidOperationException($"Wired peer card check failed: [{string.Join(", ", hubWithWiredTexts)}].");
                }

                HandheldWorkspaceHost.OpenDeviceDetail(testWiredPeerId);
                UpdateLayout();
                TextBlock? detailStatusTb = HandheldWorkspaceHost.FindControl<TextBlock>("DetailDeviceStatusText");
                Button? unlinkBtn = HandheldWorkspaceHost.FindControl<Button>("UnlinkDeviceBtn");
                if (!HandheldWorkspaceHost.IsDeviceDetailOpen
                    || !string.Equals(detailStatusTb?.Text, "WIRED", StringComparison.Ordinal)
                    || unlinkBtn?.IsVisible != false)
                {
                    throw new InvalidOperationException($"Wired device detail check failed (open={HandheldWorkspaceHost.IsDeviceDetailOpen}, status='{detailStatusTb?.Text}', unlinkVisible={unlinkBtn?.IsVisible}).");
                }
            }
            finally
            {
                _buildSyncService.RemovePeerById(testWiredPeerId);
                HandheldWorkspaceHost.Bind(_workspaceRegistry, _buildSyncService, _resolvedProjects);
                UpdateHandheldPeerBadge();
                UpdateLayout();

                bool hasPairedDevices = _workspaceRegistry.GetPairedPlayDevices().Count > 0;
                if (NavHandheldPeerBadge.IsVisible != hasPairedDevices)
                {
                    throw new InvalidOperationException($"Handheld sidebar badge should reflect only added/paired devices (paired={hasPairedDevices}, badgeVisible={NavHandheldPeerBadge.IsVisible}, text='{NavHandheldPeerText.Text}').");
                }
            }

            List<string> hubAfterUnplugTexts = deviceWrap
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(tb => tb.Text ?? "")
                .ToList();
            if (HandheldWorkspaceHost.IsDeviceDetailOpen
                || hubAfterUnplugTexts.Contains("SelfTest Wired Handheld", StringComparer.Ordinal))
            {
                throw new InvalidOperationException("Unplugging ephemeral wired peer did not remove card and close detail view.");
            }
        }

        if (HandheldWorkspaceHost.FindControl<Button>("MarkPrimaryDeviceBtn") is null)
        {
            throw new InvalidOperationException("Handheld DeviceDetailGrid missing MarkPrimaryDeviceBtn.");
        }

        string tempPrimaryDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"golem_primary_test_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempPrimaryDir);
            var tempReg = new WorkspaceRegistryService(tempPrimaryDir);
            tempReg.AddOrUpdatePairedPlayDevice("peer_a", "My Deck", "192.168.1.10");
            tempReg.AddOrUpdatePairedPlayDevice("peer_b", "GF Deck", "192.168.1.11");
            if (!tempReg.SetPrimaryPlayDevice("peer_a")
                || !string.Equals(tempReg.GetPrimaryPlayDevice()?.PeerId, "peer_a", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("SetPrimaryPlayDevice('peer_a') failed.");
            }
            if (!tempReg.SetPrimaryPlayDevice("peer_b")
                || !string.Equals(tempReg.GetPrimaryPlayDevice()?.PeerId, "peer_b", StringComparison.Ordinal)
                || tempReg.GetPairedPlayDevice("peer_a")?.IsPrimary != false)
            {
                throw new InvalidOperationException("SetPrimaryPlayDevice('peer_b') did not exclusively clear peer_a.");
            }
            if (tempReg.SetPrimaryPlayDevice(null) || tempReg.GetPrimaryPlayDevice() is not null)
            {
                throw new InvalidOperationException("SetPrimaryPlayDevice(null) did not clear primary device.");
            }
        }
        finally
        {
            try { Directory.Delete(tempPrimaryDir, recursive: true); } catch { }
        }

        SelectWorkspaceView(ViewHome, persist: false);
        UpdateLayout();
        Console.WriteLine($"[self-test] Handheld Devices Hub Grid + dotted Add New Device card + ephemeral WIRED lifecycle ({HandheldWorkspaceHost.PresyncedDeviceCardCount} paired) (OK)");

        SelectPlatformTab(PlatformIds.Ps2);
        IReadOnlyList<GameCanvasSnapshot> ps2Games = _gamesByPlatform[PlatformIds.Ps2];
        if (ps2Games.Count > 0)
        {
            int FindPs2(string name)
            {
                for (int i = 0; i < ps2Games.Count; i++)
                    if (ps2Games[i].Title.Contains(name, StringComparison.OrdinalIgnoreCase))
                        return i;
                throw new InvalidOperationException($"Missing PS2 game '{name}'");
            }

            if (ps2Games.Any(g => g.Title.Contains("King's Field 4", StringComparison.OrdinalIgnoreCase))
                && ps2Games.Any(g => g.Title.Contains("Eternal Ring", StringComparison.OrdinalIgnoreCase))
                && ps2Games.Any(g => g.Title.Contains("Shadow Tower Abyss", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (string target in new[] { "Eternal Ring", "King's Field 4", "Shadow Tower Abyss", "King's Field 4" })
                {
                    int idx = FindPs2(target);
                    SelectGame(PlatformIds.Ps2, ps2Games[idx].Title);
                    UpdateLayout();
                    if (!string.Equals(_activeSnapshot?.Title, ps2Games[idx].Title, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Switch to '{target}' failed: title was '{_activeSnapshot?.Title}'.");
                    }
                }

                ScanAndRenderAll(followStateFile: false);
                UpdateLayout();
                if (_activeSnapshot?.Title?.Contains("King's Field 4", StringComparison.OrdinalIgnoreCase) != true)
                {
                    throw new InvalidOperationException($"Refresh lost active game '{_activeSnapshot?.Title}'.");
                }
                Console.WriteLine($"[self-test] Refresh preserved '{_activeSnapshot.Title}' (OK)");

                // Verify per-platform last-game recall (PS2 King's Field 4 -> PC Kabus 22 -> PS2 restores King's Field 4)
                SelectPlatformTab(PlatformIds.Pc);
                IReadOnlyList<GameCanvasSnapshot> pcGames = _gamesByPlatform[PlatformIds.Pc];
                GameCanvasSnapshot? kabus = pcGames.FirstOrDefault(g => g.Title.Contains("Kabus 22", StringComparison.OrdinalIgnoreCase));
                if (kabus is not null)
                {
                    SelectGame(PlatformIds.Pc, kabus.Title);
                    UpdateLayout();
                }
                SelectPlatformTab(PlatformIds.Ps2);
                UpdateLayout();
                if (!string.Equals(_activeSnapshot?.Title, "King's Field 4", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Expected per-platform recall 'King's Field 4', got '{_activeSnapshot?.Title}'.");
                }
                Console.WriteLine($"[self-test] Per-platform recall -> {_activeSnapshot?.Title} (OK)");
            }

            // Verify clicking steps 0..4 swaps the detail workspace properly when legacy games are present
            foreach (string stepGame in new[] { "Evergrace", "Eternal Ring" })
            {
                if (!ps2Games.Any(g => g.Title.Contains(stepGame, StringComparison.OrdinalIgnoreCase))) continue;
                int idx = FindPs2(stepGame);
                SelectGame(PlatformIds.Ps2, ps2Games[idx].Title);
                SelectWorkspaceView(ViewObserver, persist: false);
                UpdateLayout();
                Views.KfCanvasView canvas = GetActiveCanvas()
                    ?? throw new InvalidOperationException("Active platform view does not expose KfCanvasView.");

                bool[] expectUnits = [false, true, false, true, true];
                for (int s = 0; s < 5; s++)
                {
                    canvas.SelectStep(s, userInitiated: true);
                    UpdateLayout();
                    if (canvas.ActiveStepIndex != s || canvas.IsUnitsTableVisible != expectUnits[s] || canvas.IsPortCapsVisible)
                    {
                        throw new InvalidOperationException($"Step {s} drilldown failed on '{stepGame}': active={canvas.ActiveStepIndex}, units={canvas.IsUnitsTableVisible}, portCaps={canvas.IsPortCapsVisible}, title='{_activeSnapshot?.Title}', detailKind='{canvas.ActiveDetailKind}'.");
                    }
                }
                Console.WriteLine($"[self-test] Step 0..4 drilldown '{stepGame}' (OK)");
            }
        }

        // Verify atomic SaveUiMemory / TryLoadUiMemory round-trip using temp file
        string tmpMemPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"golem_memtest_{Guid.NewGuid():N}.json");
        try
        {
            bool origColl = _sidebarCollapsed;
            string origView = _activeViewId;
            string origPlat = _activePlatformId;
            string? origGame = _selectedGameTitle;
            _sidebarCollapsed = true;
            _activeViewId = ViewPcPort;
            _activePlatformId = PlatformIds.Ps2;
            _selectedGameTitle = "MemoryTestGame";
            SaveUiMemory(tmpMemPath);
            _sidebarCollapsed = origColl;
            _activeViewId = origView;
            _activePlatformId = origPlat;
            _selectedGameTitle = origGame;

            ObserverUiMemory? loaded = TryLoadUiMemory(tmpMemPath);
            if (loaded is null
                || !string.Equals(loaded.ActivePlatform, PlatformIds.Ps2, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(loaded.ActiveGame, "MemoryTestGame", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(loaded.ActiveView, ViewPcPort, StringComparison.OrdinalIgnoreCase)
                || !loaded.SidebarCollapsed)
            {
                throw new InvalidOperationException("SaveUiMemory / TryLoadUiMemory round-trip verification failed.");
            }
            Console.WriteLine("[self-test] UI memory round-trip (OK)");
        }
        finally
        {
            try { if (File.Exists(tmpMemPath)) File.Delete(tmpMemPath); } catch { }
        }

        // Verify contextual topbar GameMoreOptionsBtn & More Options dropdown prompt across GameDetail (Info/Decomp/PC Port/Mods) and Home views
        UnifiedGameEntry? testEntry = _unifiedGames.FirstOrDefault(g => !g.IsNativePc && g.Snapshot is not null && g.Mods.Count > 0)
            ?? _unifiedGames.FirstOrDefault(g => !g.IsNativePc && g.Snapshot is not null)
            ?? _unifiedGames.FirstOrDefault(g => g.Snapshot is not null);
        if (testEntry is not null)
        {
            OpenGameDetail(testEntry, Views.GameDetailWorkspaceView.TabInfo, pushHistory: false);
            UpdateLayout();
            if (!GameDetailWorkspaceHost.IsVisible || !GameMoreOptionsBtn.IsVisible)
            {
                throw new InvalidOperationException("GameDetailWorkspaceHost or GameMoreOptionsBtn was not visible.");
            }
            if (GameDetailWorkspaceHost.IsHeaderProgressStripVisible)
            {
                throw new InvalidOperationException("HeaderProgressStrip should be hidden on Info tab.");
            }

            // Verify strict tab order: Info (left of Decomp) | Decomp | PC Port
            List<string> tabTags = GameDetailWorkspaceHost
                .GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("gameDetailTabBtn"))
                .Select(b => b.Tag?.ToString() ?? "")
                .ToList();
            if (!tabTags.SequenceEqual(new[] { "info", "decomp", "pcport" }))
            {
                throw new InvalidOperationException($"Expected GameDetail tab order [info, decomp, pcport], got [{string.Join(", ", tabTags)}].");
            }

            GameDetailWorkspaceHost.SelectTab(Views.GameDetailWorkspaceView.TabDecomp);
            UpdateLayout();
            if (!GameDetailWorkspaceHost.IsHeaderProgressStripVisible
                || !string.Equals(GameDetailWorkspaceHost.HeaderProgressLabel, "SEMANTIC DECOMPILATION PROGRESS", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Expected Decomp header progress strip, got visible={GameDetailWorkspaceHost.IsHeaderProgressStripVisible}, label='{GameDetailWorkspaceHost.HeaderProgressLabel}'.");
            }
            if (!string.Equals(GameMoreOptionsText.Text, "More Options", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Expected 'More Options' label, got '{GameMoreOptionsText.Text}'.");
            }
            var flyoutHeaders = _gameMoreOptionsFlyout.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
            if (!flyoutHeaders.Contains("Generate Decomp Prompt")
                || !flyoutHeaders.Contains("View Info")
                || !flyoutHeaders.Contains("View Decomp")
                || !flyoutHeaders.Contains("View PC Port")
                || !flyoutHeaders.Contains("View Mods"))
            {
                throw new InvalidOperationException($"More Options flyout in Decomp tab missing expected items: {string.Join(", ", flyoutHeaders)}");
            }

            GameDetailWorkspaceHost.SelectTab(Views.GameDetailWorkspaceView.TabPcPort);
            UpdateLayout();
            if (!GameDetailWorkspaceHost.IsHeaderProgressStripVisible
                || !string.Equals(GameDetailWorkspaceHost.HeaderProgressLabel, "PC PORT CODEBASE WIRING", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Expected PC Port header progress strip, got visible={GameDetailWorkspaceHost.IsHeaderProgressStripVisible}, label='{GameDetailWorkspaceHost.HeaderProgressLabel}'.");
            }
            List<string> portTabHeaders = PortWorkspaceHost
                .GetVisualDescendants()
                .OfType<TabControl>()
                .FirstOrDefault()?
                .Items
                .OfType<TabItem>()
                .Select(t => t.Header?.ToString() ?? "")
                .ToList() ?? [];
            int logIdx = portTabHeaders.IndexOf("Log");
            int modsIdx = portTabHeaders.IndexOf("Mods");
            if (!PortWorkspaceHost.HasModsTab || logIdx < 0 || modsIdx != logIdx + 1)
            {
                throw new InvalidOperationException($"Expected Mods tab immediately to the right of Log in PortWorkspaceView, got [{string.Join(", ", portTabHeaders)}].");
            }
            var pcPortFlyoutHeaders = _gameMoreOptionsFlyout.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
            if (!pcPortFlyoutHeaders.Contains("Generate PC Port Prompt"))
            {
                throw new InvalidOperationException($"More Options flyout in PC Port tab missing 'Generate PC Port Prompt': {string.Join(", ", pcPortFlyoutHeaders)}");
            }

            if (GameDetailWorkspaceHost.GetVisualDescendants().OfType<TextBlock>().Any(tb => string.Equals(tb.Text, "MOD WORKSPACES:", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Legacy MOD WORKSPACES bar should be removed from GameDetailWorkspaceView.");
            }
            if (!GameDetailWorkspaceHost.IsHeaderPrimaryActionVisible || string.IsNullOrWhiteSpace(GameDetailWorkspaceHost.HeaderPrimaryActionLabel))
            {
                throw new InvalidOperationException("HeaderPrimaryActionBtn should be visible with a non-empty label in GameDetail.");
            }
            if (testEntry.Snapshot?.TotalCodeBytes > 0
                && (!GameDetailWorkspaceHost.IsBlackBoxCodeVisible || string.IsNullOrWhiteSpace(GameDetailWorkspaceHost.BlackBoxCodeLabel)))
            {
                throw new InvalidOperationException("BlackBoxCodePanel should be visible with a formatted code size when TotalCodeBytes > 0.");
            }
        }
        {
            static UnifiedGameEntry MakeSynthGame(string platform, bool decompDone, bool portDone)
            {
                var snap = new GameCanvasSnapshot
                {
                    PlatformId = platform,
                    Title = "Synth",
                    PipelineSteps =
                    [
                        new PipelineStep
                        {
                            DetailKind = "publish",
                            Percent = decompDone ? 100.0 : 40.0,
                            Value = decompDone ? "100%" : "40%"
                        },
                        new PipelineStep
                        {
                            DetailKind = "port",
                            Percent = portDone ? 100.0 : 0.0,
                            Value = portDone ? "100%" : "0%"
                        }
                    ]
                };
                return new UnifiedGameEntry { Platform = platform, RawTitle = "Synth", Snapshot = snap };
            }

            if (Views.GameDetailWorkspaceView.ResolveHeaderAction(MakeSynthGame(PlatformIds.N64, decompDone: false, portDone: false)) != Views.GameHeaderActionKind.GenerateDecompPrompt
                || Views.GameDetailWorkspaceView.ResolveHeaderAction(MakeSynthGame(PlatformIds.N64, decompDone: false, portDone: true)) != Views.GameHeaderActionKind.GenerateDecompPrompt
                || !Views.GameDetailWorkspaceView.HasLaunchablePreDecompPcPort(MakeSynthGame(PlatformIds.N64, decompDone: false, portDone: true))
                || Views.GameDetailWorkspaceView.ResolveHeaderAction(MakeSynthGame(PlatformIds.WiiU, decompDone: false, portDone: true)) != Views.GameHeaderActionKind.GenerateDecompPrompt
                || !Views.GameDetailWorkspaceView.HasLaunchablePreDecompPcPort(MakeSynthGame(PlatformIds.WiiU, decompDone: false, portDone: true))
                || Views.GameDetailWorkspaceView.HasLaunchablePreDecompPcPort(MakeSynthGame(PlatformIds.N64, decompDone: true, portDone: true))
                || Views.GameDetailWorkspaceView.HasLaunchablePreDecompPcPort(MakeSynthGame(PlatformIds.N64, decompDone: false, portDone: false))
                || Views.GameDetailWorkspaceView.ResolveHeaderAction(MakeSynthGame(PlatformIds.N64, decompDone: true, portDone: false)) != Views.GameHeaderActionKind.GeneratePcPort
                || Views.GameDetailWorkspaceView.ResolveHeaderAction(MakeSynthGame(PlatformIds.N64, decompDone: true, portDone: true)) != Views.GameHeaderActionKind.LaunchGame
                || Views.GameDetailWorkspaceView.ResolveHeaderAction(MakeSynthGame(PlatformIds.Pc, decompDone: false, portDone: false)) != Views.GameHeaderActionKind.GenerateDecompPrompt
                || Views.GameDetailWorkspaceView.ResolveHeaderAction(MakeSynthGame(PlatformIds.Pc, decompDone: true, portDone: false)) != Views.GameHeaderActionKind.LaunchGame)
            {
                throw new InvalidOperationException("GameDetailWorkspaceView.ResolveHeaderAction contextual mapping check failed.");
            }
        }
        FullRunPromptService.RunSelfTest(_hubRoot, _toolchainService);
        Console.WriteLine("[self-test] FullRunPromptService & GameDetail 4-tab More Options prompt dropdown (OK)");
        SelectWorkspaceView(ViewHome, persist: false);
        UpdateLayout();
        if (GameMoreOptionsBtn.IsVisible)
        {
            throw new InvalidOperationException("GameMoreOptionsBtn should be hidden in Home view.");
        }
        Console.WriteLine("[self-test] Topbar GameMoreOptionsBtn visibility & context switch (OK)");

        // Verify ModDetail inside GameDetail Mods tab & prompt generation
        string mockModRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"golem_ui_mock_{Guid.NewGuid():N}");
        Directory.CreateDirectory(mockModRoot);
        var mockMod = new ModProjectEntry
        {
            Id = "selftest_mock_mod",
            Title = "SelfTest Mod",
            Origin = ModOriginIds.Pc,
            ModOverview = "Widescreen FOV and custom texture fixes.",
            BlueprintIds = ["modern-movement"],
            CustomScopeNotes = ["Custom FOV slider"],
            WorkspaceRoot = mockModRoot,
            VanillaPath = mockModRoot,
            ModdedPath = mockModRoot,
            WorkshopPath = System.IO.Path.Combine(mockModRoot, "workshop")
        };
        ModProjectEntry? prevMod = _selectedModProject;
        UnifiedGameEntry? prevUnified = _selectedUnifiedGame;
        try
        {
            OpenGameDetailForMod(mockMod, pushHistory: false);
            UpdateLayout();
            ModDetailWorkspaceHost.SelectSubTab(Views.ModDetailWorkspaceView.SubTabScope);
            UpdateLayout();
            if (!string.Equals(ModDetailWorkspaceHost.ActiveSubTab, Views.ModDetailWorkspaceView.SubTabScope, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("ModDetailWorkspaceHost failed to switch to Blueprints & Scope tab.");
            }
            var modFlyoutHeaders = _gameMoreOptionsFlyout.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
            if (!GameDetailWorkspaceHost.IsVisible
                || !ModDetailWorkspaceHost.IsVisible
                || !GameMoreOptionsBtn.IsVisible
                || !string.Equals(GameMoreOptionsText.Text, "More Options", StringComparison.Ordinal)
                || !modFlyoutHeaders.Contains("Generate Mod Prompt"))
            {
                throw new InvalidOperationException("GameDetail Mods tab visibility/topbar More Options prompt check failed.");
            }
            string modPrompt = FullRunPromptService.BuildModPrompt(mockMod, new ModDiffSummary(), _hubRoot, _toolchainService, "Focus on FOV");
            if (!modPrompt.Contains("SelfTest Mod", StringComparison.Ordinal)
                || !modPrompt.Contains("Focus on FOV", StringComparison.Ordinal)
                || !modPrompt.Contains("Mod Scope — Blueprints vs Custom", StringComparison.Ordinal)
                || !modPrompt.Contains("Modern Movement", StringComparison.Ordinal)
                || !modPrompt.Contains("Custom FOV slider", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("BuildModPrompt check failed.");
            }

            CommunityPortService.RunSelfTest();
            var sdkModMock = new ModProjectEntry
            {
                Id = "selftest_sdk_mod",
                Title = "Holyland Test Mod",
                Origin = ModOriginIds.CommunitySdkMod,
                ModApproach = ModApproachIds.SdkNative,
                UpstreamPortUrl = "https://github.com/Voicedrew11/holyland",
                WorkspaceRoot = mockModRoot,
                VanillaPath = mockModRoot,
                ModdedPath = mockModRoot,
                WorkshopPath = System.IO.Path.Combine(mockModRoot, "workshop")
            };
            CommunityPortService.EnsureSdkWorkspaceFiles(
                sdkModMock,
                CommunityPortService.CreateDefaultContractForMod("Holyland Test Mod", "Holyland", "https://github.com/Voicedrew11/holyland"));
            string sdkModPrompt = FullRunPromptService.BuildModPrompt(sdkModMock, new ModDiffSummary(), _hubRoot, _toolchainService);
            string appraisePrompt = FullRunPromptService.BuildAppraisePortSdkPrompt(sdkModMock, _hubRoot);
            if (!sdkModPrompt.Contains("mod_contract.json", StringComparison.Ordinal)
                || !sdkModPrompt.Contains(".hlmod", StringComparison.Ordinal)
                || !appraisePrompt.Contains("https://github.com/Voicedrew11/holyland", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Community SDK prompt generation check failed.");
            }
            var recompModMock = new ModProjectEntry
            {
                Id = "selftest_recomp_mod",
                Title = "Mercenaries HUD Tweaks",
                Origin = ModOriginIds.CommunityRecompMod,
                ModApproach = ModApproachIds.SourceFork,
                UpstreamPortUrl = "https://github.com/KraftMacAndChee/Mercenaries-Recompiled",
                WorkspaceRoot = mockModRoot,
                VanillaPath = mockModRoot,
                ModdedPath = mockModRoot,
                WorkshopPath = System.IO.Path.Combine(mockModRoot, "workshop")
            };
            string recompModPrompt = FullRunPromptService.BuildModPrompt(recompModMock, new ModDiffSummary(), _hubRoot, _toolchainService);
            if (!recompModPrompt.Contains("Targeted RE", StringComparison.Ordinal)
                || !recompModPrompt.Contains("source_fork", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Community Recomp prompt generation check failed.");
            }
        }
        finally
        {
            _selectedModProject = prevMod;
            _selectedUnifiedGame = prevUnified;
            SelectWorkspaceView(ViewHome, persist: false);
            UpdateLayout();
            try { if (Directory.Exists(mockModRoot)) Directory.Delete(mockModRoot, recursive: true); } catch { }
        }
        Console.WriteLine("[self-test] GameDetail Mods tab + ModDetailWorkspaceView + More Options Mod Prompt (OK)");

        // Verify native PC games open in GameDetail PC Port tab with 'VANILLA' minimal launcher view
        GameCanvasSnapshot? pcGameSnap = _gamesByPlatform.GetValueOrDefault(PlatformIds.Pc, [])
            .FirstOrDefault(g => string.Equals(g.Title, "Kabus 22", StringComparison.OrdinalIgnoreCase))
            ?? _gamesByPlatform.GetValueOrDefault(PlatformIds.Pc, []).FirstOrDefault();
        if (pcGameSnap is not null)
        {
            string origPlatAfterPc = _activePlatformId;
            string? origGameAfterPc = _selectedGameTitle;
            try
            {
                OpenGameDetailForTitleOrSnapshot(PlatformIds.Pc, pcGameSnap.Title, Views.GameDetailWorkspaceView.TabPcPort, pushHistory: false);
                UpdateLayout();
                string? resolvedPcExe = Views.PortWorkspaceView.ResolveLaunchableExePath(pcGameSnap);
                bool hasExe = resolvedPcExe is not null;
                if (string.Equals(pcGameSnap.Title, "Kabus 22", StringComparison.OrdinalIgnoreCase)
                    && (resolvedPcExe is null || !resolvedPcExe.EndsWith("Kabus22.exe", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException($"Expected Kabus 22 launch executable to resolve to Kabus22.exe, got '{resolvedPcExe ?? "null"}'.");
                }
                if (!string.Equals(PortWorkspaceHost.PortBadgeText, "VANILLA", StringComparison.Ordinal)
                    || PortWorkspaceHost.AreConsolePortTabsVisible
                    || !PortWorkspaceHost.IsModsTabVisible
                    || PortWorkspaceHost.IsPcDeployPanelVisible
                    || (hasExe && !PortWorkspaceHost.CanLaunchPort))
                {
                    throw new InvalidOperationException(
                        $"PC game PortWorkspaceView check failed for '{pcGameSnap.Title}': badge='{PortWorkspaceHost.PortBadgeText}', consoleTabsVisible={PortWorkspaceHost.AreConsolePortTabsVisible}, modsTabVisible={PortWorkspaceHost.IsModsTabVisible}, deployVisible={PortWorkspaceHost.IsPcDeployPanelVisible}, canLaunch={PortWorkspaceHost.CanLaunchPort}.");
                }
                Console.WriteLine($"[self-test] Native PC game in GameDetail PC Port ('{pcGameSnap.Title}', Vanilla Launcher Minimal View) (OK)");
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(origGameAfterPc))
                {
                    SelectGame(origPlatAfterPc, origGameAfterPc);
                }
                else
                {
                    SelectPlatformTab(origPlatAfterPc);
                }
                SelectWorkspaceView(ViewHome, persist: false);
                UpdateLayout();
            }
        }

        // Verify per-game port settings isolation and dynamic Game Settings tab (007 The World Is Not Enough)
        GameCanvasSnapshot? snap007 = _gamesByPlatform.GetValueOrDefault(PlatformIds.N64, [])
            .FirstOrDefault(g => g.Title.Contains("007", StringComparison.OrdinalIgnoreCase));
        if (snap007 is not null)
        {
            PortWorkspaceHost.Bind(snap007);
            UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            if (PortWorkspaceHost.IsAutoSavePending)
            {
                throw new InvalidOperationException(
                    $"PortWorkspaceHost scheduled spurious auto-save right after binding '{snap007.Title}'.");
            }
            if (!PortWorkspaceHost.IsSendSavesButtonVisible)
            {
                throw new InvalidOperationException("PortWorkspaceHost Send Saves button must be visible for N64 PC port.");
            }
            PortWorkspaceHost.SelectTab(2);
            UpdateLayout();
            if (!PortWorkspaceHost.IsUpdateControlsButtonVisible || PortWorkspaceHost.HasUnsavedControlChanges)
            {
                throw new InvalidOperationException("PortWorkspaceHost Update Controls bar check failed.");
            }
            string tempControlsPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"golem_def_ctrl_{Guid.NewGuid():N}.json");
            try
            {
                Golem.Sync.GameControlsConfig sampleCfg = Golem.Sync.PortControlsTranslator.BuildDefaultConfig("007 The World Is Not Enough", PlatformIds.N64);
                sampleCfg.Bindings[0].KbmBinding = "Z";
                Golem.Sync.PortControlsTranslator.SaveDefaultControlsFile(tempControlsPath, sampleCfg);
                Golem.Sync.GameControlsConfig? loadedCfg = Golem.Sync.PortControlsTranslator.LoadDefaultControlsFile(tempControlsPath, "007 The World Is Not Enough", PlatformIds.N64);
                if (loadedCfg is null || !string.Equals(loadedCfg.Bindings[0].DefaultKbm, "Z", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Canonical default_controls.json round-trip check failed.");
                }
            }
            finally
            {
                try { if (File.Exists(tempControlsPath)) File.Delete(tempControlsPath); } catch { }
            }
            PortWorkspaceHost.SelectTab(3);
            if (!PortWorkspaceHost.ActiveSettingsJsonPath.EndsWith(
                    System.IO.Path.Combine("007 The World Is Not Enough", "userdata", "settings.json"),
                    StringComparison.OrdinalIgnoreCase)
                || PortWorkspaceHost.GameSpecificSettingsCount <= 0)
            {
                throw new InvalidOperationException(
                    $"Per-game Port settings check failed for 007: path='{PortWorkspaceHost.ActiveSettingsJsonPath}', gameSpecificCount={PortWorkspaceHost.GameSpecificSettingsCount}.");
            }
            PortWorkspaceHost.SelectTab(5);
            UpdateLayout();
            if (!PortWorkspaceHost.HasLogTab || string.IsNullOrWhiteSpace(PortWorkspaceHost.PortLogMeta))
            {
                throw new InvalidOperationException("PortWorkspaceHost Log tab check failed.");
            }
            PortWorkspaceHost.SelectTab(0);
            Console.WriteLine($"[self-test] Per-game PC Port settings, Update Controls & Log tab ('{snap007.Title}', {PortWorkspaceHost.GameSpecificSettingsCount} game-specific keys, log='{PortWorkspaceHost.PortLogMeta}') (OK)");
        }

        // Verify honest progress metrics when legacy hub games are present
        GameCanvasSnapshot? bh = _gamesByPlatform.GetValueOrDefault(PlatformIds.N64, [])
            .FirstOrDefault(g => g.Title.Contains("Body Harvest", StringComparison.OrdinalIgnoreCase));
        bool bhHasDecompSummary = bh is not null
            && !string.IsNullOrWhiteSpace(bh.DecompDir)
            && File.Exists(System.IO.Path.Combine(bh.DecompDir, "docs", "progress", "summary.json"));
        if (bh is not null
            && !bhHasDecompSummary
            && (bh.PipelineSteps[2].Percent >= 5.0
                || bh.PipelineSteps[3].Percent >= 5.0
                || bh.PipelineSteps[4].Percent >= 5.0
                || bh.PipelineSteps[5].Percent >= 5.0))
        {
            throw new InvalidOperationException(
                $"Honest N64 Body Harvest check failed: step2={bh.PipelineSteps[2].Percent}, step3={bh.PipelineSteps[3].Percent}, step4={bh.PipelineSteps[4].Percent}, step5={bh.PipelineSteps[5].Percent}.");
        }
        GameCanvasSnapshot? dw = _gamesByPlatform.GetValueOrDefault(PlatformIds.Ps2, [])
            .FirstOrDefault(g => g.Title.Contains("Darkwatch", StringComparison.OrdinalIgnoreCase));
        bool dwHasDecompProgress = dw is not null
            && !string.IsNullOrWhiteSpace(dw.DecompDir)
            && (File.Exists(System.IO.Path.Combine(dw.DecompDir, "docs", "progress", "summary.json"))
                || File.Exists(System.IO.Path.Combine(dw.DecompDir, "build", "readability.json")));
        if (dw is not null
            && ((!dwHasDecompProgress
                    && (dw.PipelineSteps[3].Percent >= 5.0
                        || dw.PipelineSteps[4].Percent >= 5.0
                        || dw.PipelineSteps[5].Percent >= 5.0))
                || (dw.PortReport?.PortPercent ?? 0.0) != 0.0))
        {
            throw new InvalidOperationException(
                $"Honest PS2 Darkwatch check failed: step3={dw.PipelineSteps[3].Percent}, step4={dw.PipelineSteps[4].Percent}, step5={dw.PipelineSteps[5].Percent}, port={dw.PortReport?.PortPercent ?? 0.0}.");
        }
        GameCanvasSnapshot? ico = _gamesByPlatform.GetValueOrDefault(PlatformIds.Ps2, [])
            .FirstOrDefault(g => string.Equals(g.Title, "ICO", StringComparison.OrdinalIgnoreCase));
        if (ico is not null && ico.PipelineSteps[4].Percent < 99.9)
        {
            throw new InvalidOperationException($"ICO ref check failed: step4={ico.PipelineSteps[4].Percent}.");
        }
        GameCanvasSnapshot? sta = _gamesByPlatform.GetValueOrDefault(PlatformIds.Ps2, [])
            .FirstOrDefault(g => string.Equals(g.Title, "Shadow Tower Abyss", StringComparison.OrdinalIgnoreCase));
        bool staHasPortDir = sta is not null
            && !string.IsNullOrWhiteSpace(sta.PcPortDir)
            && Directory.Exists(sta.PcPortDir);
        if (sta is not null
            && !staHasPortDir
            && ((sta.PortReport?.PortPercent ?? 0.0) != 0.0 || !string.IsNullOrEmpty(sta.PortReport?.ExePath)))
        {
            throw new InvalidOperationException(
                $"Honest PS2 Shadow Tower Abyss check failed: port={sta.PortReport?.PortPercent ?? 0.0}, exe={sta.PortReport?.ExePath ?? "null"}.");
        }
        GameCanvasSnapshot? er = _gamesByPlatform.GetValueOrDefault(PlatformIds.Ps2, [])
            .FirstOrDefault(g => string.Equals(g.Title, "Eternal Ring", StringComparison.OrdinalIgnoreCase));
        if (er is not null)
        {
            double erDecompReadyPct = Views.HomeWorkspaceView.GetDecompReadyInfo(er).Percent;
            double erPortPct = er.PortReport?.PortPercent ?? 0.0;
            if (erDecompReadyPct < 10.0 || erPortPct < 80.0)
            {
                throw new InvalidOperationException(
                    $"Eternal Ring progress check failed: decompReady={erDecompReadyPct}, port={erPortPct}.");
            }
        }
        foreach (var (_, list) in _gamesByPlatform)
        {
            foreach (GameCanvasSnapshot snap in list)
            {
                if (snap.Appraisal is { GameFunctions: > 0 } ap)
                {
                    long totalKnownFuncs = ap.GameFunctions + ap.SdkFunctions;
                    if (ap.NamedFunctions > totalKnownFuncs)
                    {
                        throw new InvalidOperationException(
                            $"NamedFunctions exceeds total functions (Game+SDK) for {snap.PlatformId}/{snap.Title}: {ap.NamedFunctions} > {totalKnownFuncs}.");
                    }
                    if (ap.LiftedFunctions > totalKnownFuncs)
                    {
                        throw new InvalidOperationException(
                            $"LiftedFunctions exceeds total functions (Game+SDK) for {snap.PlatformId}/{snap.Title}: {ap.LiftedFunctions} > {totalKnownFuncs}.");
                    }
                }
                PipelineStep? anySymStep = snap.PipelineSteps.FirstOrDefault(s => string.Equals(s.DetailKind, "symbols", StringComparison.OrdinalIgnoreCase));
                if (anySymStep is not null && !string.IsNullOrWhiteSpace(anySymStep.Detail))
                {
                    var symMatch = System.Text.RegularExpressions.Regex.Match(anySymStep.Detail.Trim(), @"^([\d,]+)/([\d,]+)");
                    if (symMatch.Success
                        && long.TryParse(symMatch.Groups[1].Value.Replace(",", ""), out long symNum)
                        && long.TryParse(symMatch.Groups[2].Value.Replace(",", ""), out long symDen)
                        && symDen > 0
                        && symNum > symDen)
                    {
                        throw new InvalidOperationException(
                            $"Step 1 Symbols & SDK numerator exceeds denominator for {snap.PlatformId}/{snap.Title}: {anySymStep.Detail}");
                    }
                }
            }
        }
        GameCanvasSnapshot? dtSnap = _gamesByPlatform.GetValueOrDefault(PlatformIds.WiiU, [])
            .FirstOrDefault(g => g.Title.Contains("Devil's Third", StringComparison.OrdinalIgnoreCase));
        if (dtSnap is not null)
        {
            PipelineStep? symStep = dtSnap.PipelineSteps.FirstOrDefault(s => string.Equals(s.DetailKind, "symbols", StringComparison.OrdinalIgnoreCase));
            if (symStep is not null && symStep.Detail.Contains("93,055/88,842", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Devil's Third Step 1 still shows mismatched totals: {symStep.Detail}");
            }
            if (symStep is not null && !symStep.Detail.StartsWith("93,055/93,055", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Expected Devil's Third Step 1 to start with '93,055/93,055', got '{symStep.Detail}'.");
            }

            UnifiedGameEntry? dtEntry = _unifiedGames.FirstOrDefault(g =>
                string.Equals(g.Platform, PlatformIds.WiiU, StringComparison.OrdinalIgnoreCase)
                && g.RawTitle.Contains("Devil's Third", StringComparison.OrdinalIgnoreCase));
            if (dtEntry is not null)
            {
                OpenGameDetail(dtEntry, initialTab: Views.GameDetailWorkspaceView.TabDecomp, pushHistory: false);
                UpdateLayout();
                if (!GameDetailWorkspaceHost.BlackBoxCodeLabel.Contains("/", StringComparison.Ordinal)
                    || GameDetailWorkspaceHost.BlackBoxCodeLabel.Contains("42.4 MB", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Devil's Third BlackBoxCodeLabel should show '<lifted> / <studio target>', got '{GameDetailWorkspaceHost.BlackBoxCodeLabel}'.");
                }
                if (!GameDetailWorkspaceHost.BlackBoxCodeTotalLabel.Contains("total", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Devil's Third BlackBoxCodeTotalLabel should show total binary size, got '{GameDetailWorkspaceHost.BlackBoxCodeTotalLabel}'.");
                }
                if (!GameDetailWorkspaceHost.IsBlackBoxQuarantinedPillVisible)
                {
                    throw new InvalidOperationException("Devil's Third quarantined pill button should be visible.");
                }
                if (GameDetailWorkspaceHost.PlatformViewHostControl.Content is Views.KfCanvasView dtKf)
                {
                    dtKf.SelectStep(1, userInitiated: true);
                    UpdateLayout();
                    if (!dtKf.IsQuarantineBreakdownVisible || !dtKf.QuarantineBreakdownHeadline.Contains("studio target", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Devil's Third Stage 1 quarantine breakdown card should be visible, got headline='{dtKf.QuarantineBreakdownHeadline}'.");
                    }
                    Console.WriteLine($"[self-test] Devil's Third scope readout ('{GameDetailWorkspaceHost.BlackBoxCodeLabel}' {GameDetailWorkspaceHost.BlackBoxCodeTotalLabel} [{GameDetailWorkspaceHost.BlackBoxQuarantinedPillLabel}]) + Stage 1 card (OK)");
                }
                SelectWorkspaceView(ViewHome, persist: false);
            }
        }
        Console.WriteLine("[self-test] Honest progress bounds check (OK)");

        GolemBuildSyncService catalogSvc = _buildSyncService ?? new GolemBuildSyncService(_workspaceRegistry, _metadataService);
        try
        {
            if (_buildSyncService is null)
            {
                catalogSvc.UpdateProjects(_resolvedProjects, _unifiedGames);
            }

            List<Golem.Sync.CatalogGameItem> syncCatalog = catalogSvc.BuildCatalog();
            bool staPortComplete = sta is not null && Views.HomeWorkspaceView.IsPcPortComplete(PlatformIds.Ps2, sta);
            if (!staPortComplete
                && syncCatalog.Any(c => c.Title.Contains("Shadow Tower Abyss", StringComparison.OrdinalIgnoreCase)
                    || (c.DisplayTitle?.Contains("Shadow Tower Abyss", StringComparison.OrdinalIgnoreCase) ?? false)))
            {
                throw new InvalidOperationException("LAN catalog should exclude Shadow Tower Abyss while its PC port is not 100% complete.");
            }

            foreach (Golem.Sync.CatalogGameItem catItem in syncCatalog)
            {
                if (catItem.IsNativePc) continue;
                Models.UnifiedGameEntry? matchUnified = _unifiedGames.FirstOrDefault(u =>
                    string.Equals(u.GameKey, catItem.GameKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(u.RawTitle, catItem.Title, StringComparison.OrdinalIgnoreCase));
                Models.ResolvedProjectRecord? matchProj = matchUnified?.Project ?? _resolvedProjects.FirstOrDefault(p =>
                    string.Equals(p.Snapshot.Title, catItem.Title, StringComparison.OrdinalIgnoreCase));
                bool isComplete = matchUnified?.PcPortComplete == true
                    || (matchProj is not null && Views.HomeWorkspaceView.IsPcPortComplete(matchProj.Snapshot.PlatformId, matchProj.Snapshot));
                if (!isComplete)
                {
                    double pct = matchUnified?.PcPortPercent ?? (matchProj is not null ? Views.HomeWorkspaceView.GetPcPortInfo(matchProj.Snapshot.PlatformId, matchProj.Snapshot).Percent : 0.0);
                    throw new InvalidOperationException(
                        $"LAN catalog included incomplete non-native port '{catItem.Title}' ({pct:0.0}%).");
                }
            }

            foreach (string expectedExtTitle in new[] { "King's Field IV" })
            {
                Models.UnifiedGameEntry? extUnified = _unifiedGames.FirstOrDefault(u =>
                    string.Equals(u.RawTitle, expectedExtTitle, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(u.DisplayTitle, expectedExtTitle, StringComparison.OrdinalIgnoreCase));
                if (extUnified is null || !extUnified.PcPortComplete) continue;

                Golem.Sync.PortTargetDiscovery extTargets = GolemBuildSyncService.DiscoverEffectivePortTargets(
                    extUnified.Project,
                    extUnified,
                    GolemBuildSyncService.ResolveEffectivePortDir(extUnified.Project, extUnified),
                    extUnified.Platform);
                if (!extTargets.HasAnyBinary) continue;

                Golem.Sync.CatalogGameItem? extCat = syncCatalog.FirstOrDefault(c =>
                    string.Equals(c.Title, extUnified.RawTitle, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.DisplayTitle, extUnified.DisplayTitle, StringComparison.OrdinalIgnoreCase));
                if (extCat is null || !extCat.HasWindowsBinary || !extCat.HasRom)
                {
                    throw new InvalidOperationException(
                        $"LAN catalog check failed for completed external port '{expectedExtTitle}': found={extCat is not null}, winBin={extCat?.HasWindowsBinary}, rom={extCat?.HasRom}.");
                }
            }

            Console.WriteLine($"[self-test] LAN catalog 100% PC port gate check (OK, {syncCatalog.Count} games: {string.Join(", ", syncCatalog.Select(c => $"{c.DisplayTitle} [{c.Platform}]"))})");
        }
        finally
        {
            if (_buildSyncService is null)
            {
                catalogSvc.Dispose();
            }
        }

        // Verify topbar Back button navigation stack (Home -> GameDetail -> Settings -> Back -> Back)
        _navHistory.Clear();
        bool origInit = _isInitialized;
        _isInitialized = true;
        try
        {
            SelectWorkspaceView(ViewHome, persist: false);
            PushNavHistory();
            SelectWorkspaceView(ViewGameDetail, persist: false);
            PushNavHistory();
            SelectWorkspaceView(ViewSettings, persist: false);
            NavigateBack();
            if (_activeViewId != ViewGameDetail)
            {
                throw new InvalidOperationException($"First Back expected '{ViewGameDetail}', got '{_activeViewId}'.");
            }
            NavigateBack();
            if (_activeViewId != ViewHome)
            {
                throw new InvalidOperationException($"Second Back expected '{ViewHome}', got '{_activeViewId}'.");
            }
            SelectWorkspaceView(ViewHelp, persist: false);
            HelpWorkspaceHost.SelectTopic("index");
            PushNavHistory();
            HelpWorkspaceHost.SelectTopic("process");
            NavigateBack();
            if (_activeViewId != ViewHelp || !string.Equals(HelpWorkspaceHost.ActiveTopic, "index", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Help Back expected '{ViewHelp}:index', got '{_activeViewId}:{HelpWorkspaceHost.ActiveTopic}'.");
            }
            Console.WriteLine("[self-test] Topbar Back navigation stack Home -> GameDetail -> Settings & Help chapter back (OK)");
        }
        finally
        {
            _isInitialized = origInit;
            _navHistory.Clear();
        }

        // Verify Blueprints tab, Modern Movement loading, Apply prompt generation, and AI context export
        BlueprintService.RunSelfTest();
        if (NormalizeViewId("blueprints") != ViewBlueprints || NormalizeViewId("templates") != ViewBlueprints)
        {
            throw new InvalidOperationException("View alias normalization failed for blueprints/templates.");
        }
        SelectWorkspaceView(ViewBlueprints, persist: false);
        UpdateLayout();
        if (!BlueprintsWorkspaceHost.IsVisible
            || !BlueprintsTopActionsPanel.IsVisible
            || _blueprintsTopbarToolbar is not { IsVisible: true }
            || !Equals(TopBlueprintsNewBtn.Content, "New Blueprint")
            || !string.IsNullOrEmpty(TopbarTitleText.Text)
            || NavBlueprintsBtn.BorderBrush == Brushes.Transparent
            || BlueprintsWorkspaceHost.BlueprintCount < 1)
        {
            throw new InvalidOperationException(
                $"Blueprints view activation check failed (visible={BlueprintsWorkspaceHost.IsVisible}, topActions={BlueprintsTopActionsPanel.IsVisible}, title='{TopbarTitleText.Text}', count={BlueprintsWorkspaceHost.BlueprintCount}).");
        }
        BlueprintsWorkspaceHost.SelectPlatformFilter("n64");
        BlueprintsWorkspaceHost.SelectBlueprintById("modern-movement");
        UpdateLayout();
        if (!string.Equals(BlueprintsWorkspaceHost.SelectedBlueprintId, "modern-movement", StringComparison.Ordinal)
            || BlueprintsWorkspaceHost.ChecklistItemCount <= 0)
        {
            throw new InvalidOperationException($"Expected selected blueprint 'modern-movement' with checklist items, got '{BlueprintsWorkspaceHost.SelectedBlueprintId}' (items={BlueprintsWorkspaceHost.ChecklistItemCount}).");
        }
        BlueprintsWorkspaceHost.OpenNewBlueprintModal();
        if (!BlueprintsWorkspaceHost.IsNewModalOpen || BlueprintsWorkspaceHost.IsEditMode)
        {
            throw new InvalidOperationException("BlueprintsWorkspaceHost New Blueprint modal did not open in create mode.");
        }
        BlueprintsWorkspaceHost.CloseNewBlueprintModal();
        if (BlueprintsWorkspaceHost.IsNewModalOpen)
        {
            throw new InvalidOperationException("BlueprintsWorkspaceHost New Blueprint modal did not close.");
        }
        BlueprintsWorkspaceHost.OpenEditSelectedBlueprintModal();
        if (!BlueprintsWorkspaceHost.IsNewModalOpen || !BlueprintsWorkspaceHost.IsEditMode)
        {
            throw new InvalidOperationException("BlueprintsWorkspaceHost Edit Blueprint modal did not open in edit mode.");
        }
        BlueprintsWorkspaceHost.CloseNewBlueprintModal();
        if (BlueprintsWorkspaceHost.IsNewModalOpen || BlueprintsWorkspaceHost.IsEditMode)
        {
            throw new InvalidOperationException("BlueprintsWorkspaceHost Edit Blueprint modal did not close cleanly.");
        }
        BlueprintsWorkspaceHost.SelectPlatformFilter("all");
        BlueprintsWorkspaceHost.SelectTypeFilter("Prerequisite");
        if (BlueprintsWorkspaceHost.VisibleBlueprintCount < 4
            || BlueprintsWorkspaceHost.VisibleBlueprintCount >= BlueprintsWorkspaceHost.BlueprintCount
            || string.Equals(BlueprintsWorkspaceHost.SelectedBlueprintId, "modern-movement", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("BlueprintsWorkspaceHost SelectTypeFilter('Prerequisite') check failed.");
        }
        BlueprintsWorkspaceHost.SelectBlueprintById("universal-menu-mouse-ux");
        if (!string.Equals(BlueprintsWorkspaceHost.SelectedBlueprintId, "universal-menu-mouse-ux", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("BlueprintsWorkspaceHost failed to select 'universal-menu-mouse-ux' under Prerequisite filter.");
        }
        BlueprintsWorkspaceHost.SelectBlueprintById("n64-controller-rumble-pak");
        if (!string.Equals(BlueprintsWorkspaceHost.SelectedBlueprintId, "n64-controller-rumble-pak", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("BlueprintsWorkspaceHost failed to select 'n64-controller-rumble-pak'.");
        }
        string n64PortPrompt = FullRunPromptService.BuildPcPortPrompt(
            new GameCanvasSnapshot { Title = "Test N64 Game", PlatformId = PlatformIds.N64 },
            _hubRoot,
            _toolchainService,
            null,
            downloadToolsAsNeeded: true);
        if (!n64PortPrompt.Contains("Phase 3", StringComparison.Ordinal)
            || !n64PortPrompt.Contains("universal-menu-mouse-ux.md", StringComparison.Ordinal)
            || !n64PortPrompt.Contains("golem-f1-overlay.md", StringComparison.Ordinal)
            || !n64PortPrompt.Contains("n64-controller-rumble-pak.md", StringComparison.Ordinal)
            || n64PortPrompt.Contains("pc-full-portability.md", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("BuildPcPortPrompt N64 Prerequisite phase verification failed.");
        }
        string ps2PortPrompt = FullRunPromptService.BuildPcPortPrompt(
            new GameCanvasSnapshot { Title = "Test PS2 Game", PlatformId = PlatformIds.Ps2 },
            _hubRoot,
            _toolchainService,
            null,
            downloadToolsAsNeeded: true);
        if (!ps2PortPrompt.Contains("Phase 3", StringComparison.Ordinal)
            || !ps2PortPrompt.Contains("universal-menu-mouse-ux.md", StringComparison.Ordinal)
            || !ps2PortPrompt.Contains("golem-f1-overlay.md", StringComparison.Ordinal)
            || ps2PortPrompt.Contains("n64-controller-rumble-pak.md", StringComparison.Ordinal)
            || ps2PortPrompt.Contains("pc-full-portability.md", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("BuildPcPortPrompt PS2 Prerequisite phase verification failed.");
        }
        BlueprintsWorkspaceHost.SelectTypeFilter("all");
        BlueprintsWorkspaceHost.SelectBlueprintById("universal-menu-mouse-ux");
        BlueprintsWorkspaceHost.Bind(
            _workspaceRegistry.GolemRoot,
            _workspaceRegistry.BlueprintsRoot,
            _toolchainService,
            _resolvedProjects.Select(r => r.Snapshot).ToList(),
            _activePlatformId,
            _selectedGameTitle,
            () => _workspaceRegistry.GetLlmNotes(),
            () => _workspaceRegistry.GetDownloadToolsAsNeeded(),
            skipIfUnchanged: true);
        if (!string.Equals(BlueprintsWorkspaceHost.SelectedBlueprintId, "universal-menu-mouse-ux", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Blueprints selection did not persist across skipIfUnchanged Bind.");
        }
        BlueprintsWorkspaceHost.SelectBlueprintById("modern-movement");
        GolemAiContextSnapshot bpCtx = _workspaceRegistry.BuildAiContext(
            _hubRoot, _toolchainService, _resolvedProjects, _activePlatformId, _selectedGameTitle, _activeViewId, _referenceEntries, computeLiveModDiffs: false);
        if (string.IsNullOrWhiteSpace(bpCtx.BlueprintsRoot)
            || !bpCtx.Blueprints.Any(b => string.Equals(b.Id, "modern-movement", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("golem_context.json snapshot missing blueprints_root or modern-movement.");
        }
        SelectWorkspaceView(ViewObserver, persist: false);
        UpdateLayout();
        Console.WriteLine($"[self-test] Blueprints tab ({BlueprintsWorkspaceHost.BlueprintCount} loaded, modern-movement + Apply prompt + golem_context) (OK)");

        // Verify GDDS navigator tab
        GddsService.RunSelfTest(_workspaceRegistry.GolemRoot);
        if (NormalizeViewId("gdds") != ViewGdds || NormalizeViewId("codex") != ViewGdds)
        {
            throw new InvalidOperationException("View alias normalization failed for gdds/codex.");
        }
        SelectWorkspaceView(ViewBugReports, persist: false);
        UpdateLayout();
        if (!BugReportsWorkspaceHost.IsVisible
            || !BugReportsTopActionsPanel.IsVisible
            || _bugReportsTopbarToolbar is not { IsVisible: true })
        {
            throw new InvalidOperationException("BugReports view should show BugReportsTopActionsPanel and BugReportsToolbarPanel in topbar.");
        }
        SelectWorkspaceView(ViewGdds, persist: false);
        UpdateLayout();
        if (!GddsWorkspaceHost.IsVisible
            || _gddsTopbarToolbar is not { IsVisible: true }
            || !string.IsNullOrEmpty(TopbarTitleText.Text)
            || NavGddsBtn.BorderBrush == Brushes.Transparent
            || GddsWorkspaceHost.BookCount < 10)
        {
            throw new InvalidOperationException(
                $"GDDS view activation check failed (visible={GddsWorkspaceHost.IsVisible}, title='{TopbarTitleText.Text}', count={GddsWorkspaceHost.BookCount}).");
        }
        GddsWorkspaceHost.SelectPlatformFilter("n64");
        GddsWorkspaceHost.SelectShelfFilter("300");
        GddsWorkspaceHost.SetSearchQuery("Point-to-Select");
        GddsWorkspaceHost.SelectBookById("303");
        if (!string.Equals(GddsWorkspaceHost.SelectedBookId, "extras/codex/n64/300_microcodes_and_porting/303_golem_menu_mouse_ux_standard", StringComparison.OrdinalIgnoreCase)
            || GddsWorkspaceHost.VisibleBookCount < 1)
        {
            throw new InvalidOperationException($"GDDS filter/select check failed (selected='{GddsWorkspaceHost.SelectedBookId}', visible={GddsWorkspaceHost.VisibleBookCount}).");
        }
        GddsWorkspaceHost.SetSearchQuery("");
        GddsWorkspaceHost.SelectShelfFilter("all");
        GddsWorkspaceHost.SelectPlatformFilter("all");
        GddsWorkspaceHost.SelectBookById("gdds");
        SelectWorkspaceView(ViewObserver, persist: false);
        UpdateLayout();
        Console.WriteLine($"[self-test] GDDS navigator ({GddsWorkspaceHost.BookCount} books, filter + search + 303 + master GDDS) (OK)");

        StartupCacheService.RunSelfTest();
        if (StartupSplashOverlay.IsVisible || StartupSplashProgressBar.IsIndeterminate || TopbarSyncPill.IsVisible)
        {
            throw new InvalidOperationException("StartupSplashOverlay, splash progress bar animation, and TopbarSyncPill must remain hidden/idle after hydration/self-test.");
        }
        List<ReferenceLibraryEntry> refPass1 = _workspaceRegistry.ScanReferenceLibrary();
        List<ReferenceLibraryEntry> refPass2 = _workspaceRegistry.ScanReferenceLibrary();
        if (refPass1.Count != refPass2.Count
            || !refPass1.Select(r => r.Path).SequenceEqual(refPass2.Select(r => r.Path), StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("ScanReferenceLibrary cache pass returned inconsistent entries.");
        }
        Console.WriteLine($"[self-test] StartupCacheService + ReferenceCache ({refPass2.Count} refs, splash hidden) (OK)");

        // Verify Play Channel GitHub topic builder & URL parsing
        if (!PublishedWorkspaceService.TryParseGitHubOwnerRepo("https://github.com/Golem-and-Kiln/N64-007-the-world-is-not-enough.git", out string ghOwner, out string ghRepo)
            || ghOwner != "Golem-and-Kiln"
            || ghRepo != "N64-007-the-world-is-not-enough")
        {
            throw new InvalidOperationException("TryParseGitHubOwnerRepo failed on standard GitHub URL.");
        }
        List<string> playTopics = PublishedWorkspaceService.BuildChannelTopics(["n64", "golem-finished"], isPlayable: true, isFinished: false);
        if (!playTopics.SequenceEqual(["golem-playable", "n64"], StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected Playable channel topics: {string.Join(", ", playTopics)}");
        }
        List<string> finTopics = PublishedWorkspaceService.BuildChannelTopics(["n64", "playable"], isPlayable: false, isFinished: true);
        if (!finTopics.SequenceEqual(["golem-finished", "golem-playable", "n64"], StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected Finished channel topics: {string.Join(", ", finTopics)}");
        }
        Console.WriteLine("[self-test] GitHub Play Channel topic sync helpers (OK)");
    }

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (WindowState == WindowState.Normal && e.Point.X > -10000 && e.Point.Y > -10000)
        {
            _lastNormalPosition = e.Point;
        }
    }

    private void OnWindowResized(object? sender, WindowResizedEventArgs e)
    {
        if (WindowState == WindowState.Normal && e.ClientSize.Width >= MinWidth && e.ClientSize.Height >= MinHeight)
        {
            double w = !double.IsNaN(Width) && Width >= MinWidth ? Width : e.ClientSize.Width;
            double h = !double.IsNaN(Height) && Height >= MinHeight ? Height : e.ClientSize.Height;
            _lastNormalSize = new Size(w, h);
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (WindowState == WindowState.Normal)
        {
            if (Position.X > -10000 && Position.Y > -10000)
            {
                _lastNormalPosition = Position;
            }
            if (!double.IsNaN(Width) && !double.IsNaN(Height) && Width >= MinWidth && Height >= MinHeight)
            {
                _lastNormalSize = new Size(Width, Height);
            }
        }
        SaveUiMemory();
        try { _pollTimer?.Stop(); } catch { }
        try
        {
            if (_stateWatcher is not null)
            {
                _stateWatcher.EnableRaisingEvents = false;
                _stateWatcher.Dispose();
            }
        }
        catch { }
        try { _buildSyncService?.Dispose(); } catch { }
    }

    private bool IsWindowPointVisible(int x, int y)
    {
        var probe = new PixelPoint(x + 80, y + 20);
        try
        {
            foreach (var screen in Screens.All)
            {
                if (screen.WorkingArea.Contains(probe))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static ObserverUiMemory? TryLoadUiMemory(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<ObserverUiMemory>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private void SaveUiMemory(string? overridePath = null)
    {
        if (overridePath is null && (_isHeadlessOrTest || !_isInitialized))
        {
            return;
        }

        string targetPath = overridePath ?? _uiMemoryFilePath;
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (!string.IsNullOrWhiteSpace(_selectedGameTitle))
            {
                _lastGameByPlatform[_activePlatformId] = _selectedGameTitle;
            }

            string persistedView = _activeViewId switch
            {
                ViewReferenceDetail => ViewReferenceLibrary,
                ViewGameDetail => ViewHome,
                _ => _activeViewId
            };
            var memory = new ObserverUiMemory
            {
                ActivePlatform = _activePlatformId,
                ActiveGame = _selectedGameTitle,
                ActiveView = persistedView,
                ActiveProjectsSubTab = _projectsSubTab,
                ActiveReferenceSubTab = _referenceSubTab,
                SidebarCollapsed = _sidebarCollapsed,
                LastGameByPlatform = new Dictionary<string, string>(_lastGameByPlatform, StringComparer.OrdinalIgnoreCase),
                WindowX = _lastNormalPosition?.X,
                WindowY = _lastNormalPosition?.Y,
                WindowWidth = _lastNormalSize?.Width,
                WindowHeight = _lastNormalSize?.Height,
                SavedAtUtc = DateTime.UtcNow.ToString("O")
            };

            string tmpPath = targetPath + ".tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(memory, MemoryJsonOptions) + "\n");
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch { }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || IsInteractiveTitleBarTarget(e.Source)) return;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            if (e.ClickCount == 2)
            {
                OnMaximizeRestoreClicked(sender, e);
                return;
            }
            BeginMoveDrag(e);
        }
    }

    private bool IsInteractiveTitleBarTarget(object? source)
    {
        if (source is not Visual v) return false;
        for (Visual? cur = v; cur is not null; cur = cur.GetVisualParent())
        {
            if (cur is Button or TextBox or ComboBox or ComboBoxItem or ScrollViewer or Avalonia.Controls.Primitives.SelectingItemsControl)
            {
                return true;
            }
            if (cur is StyledElement { TemplatedParent: Button or TextBox or ComboBox or Avalonia.Controls.Primitives.SelectingItemsControl })
            {
                return true;
            }
            if (cur is Control { Parent: Button or TextBox or ComboBox })
            {
                return true;
            }
        }
        return false;
    }

    private void OnMinimizeClicked(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClicked(object? sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    private Views.KfCanvasView? GetActiveCanvas()
        => PlatformViewHost.Content switch
        {
            Views.ICanvasHost host => host.CanvasView,
            Views.KfCanvasView canvas => canvas,
            _ => null
        };

    private async Task AddReferenceFolderInteractiveAsync()
    {
        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is null) return;
            IStorageFolder? suggested = Directory.Exists(_workspaceRegistry.ReferenceLibraryRoot)
                ? await top.StorageProvider.TryGetFolderFromPathAsync(_workspaceRegistry.ReferenceLibraryRoot)
                : null;
            IReadOnlyList<IStorageFolder> picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Link Vanilla Decomp or PC Port Folder (Read-Only)",
                AllowMultiple = false,
                SuggestedStartLocation = suggested
            });
            if (picked.Count == 0) return;
            string? folder = picked[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(folder)) return;
            _workspaceRegistry.AddReferenceFolder(folder);
            ScanAndRenderAll(followStateFile: false);
        }
        catch { }
    }

    private async Task ConfirmAndDeleteProjectAsync(GameCanvasSnapshot snap)
    {
        string heading = "Delete Project?";
        string msg = snap.IsRomDisconnected
            ? $"Are you sure you want to delete \"{snap.Title}\" from Kiln? This removes the disconnected entry from your workspace list without deleting any files on disk."
            : $"Are you sure you want to delete \"{snap.Title}\" from Kiln? This removes the project entry from your workspace list without deleting any files on disk.";
        bool confirmDelete = await ShowConfirmDialogAsync("Delete Project?", heading, msg, "Cancel", "Yes, Delete");
        if (!confirmDelete)
        {
            return;
        }

        ResolvedProjectRecord? match = _resolvedProjects.FirstOrDefault(p =>
            string.Equals(p.Title, snap.Title, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.Platform, snap.PlatformId, StringComparison.OrdinalIgnoreCase));

        bool removed = false;
        if (!string.IsNullOrWhiteSpace(match?.Id))
        {
            removed = _workspaceRegistry.RemoveConnectedRom(match.Id, deleteCopiedRomFile: false);
        }
        if (!removed && !string.IsNullOrWhiteSpace(snap.RomFilePath))
        {
            removed = _workspaceRegistry.RemoveConnectedRom(snap.RomFilePath, deleteCopiedRomFile: false);
        }
        if (!removed)
        {
            string? rootPath = !string.IsNullOrWhiteSpace(match?.RootPath) ? match.RootPath : snap.GameDir;
            if (!string.IsNullOrWhiteSpace(rootPath))
            {
                removed = _workspaceRegistry.DisconnectProject(rootPath);
            }
        }

        if (removed)
        {
            ScanAndRenderAll(followStateFile: false);
            if (_activeViewId == ViewGameDetail && _selectedUnifiedGame is not null)
            {
                UnifiedGameEntry? remaining = _unifiedGames.FirstOrDefault(g =>
                    string.Equals(g.GameKey, _selectedUnifiedGame.GameKey, StringComparison.OrdinalIgnoreCase));
                if (remaining is null)
                {
                    _selectedUnifiedGame = null;
                    SelectWorkspaceView(ViewHome, persist: true);
                }
                else
                {
                    OpenGameDetail(remaining, GameDetailWorkspaceHost.ActiveTab, pushHistory: false);
                }
            }
        }
    }

    private async Task<bool> ShowConfirmDialogAsync(
        string windowTitle,
        string heading,
        string message,
        string cancelText,
        string confirmText)
    {
        bool result = false;
        var dlg = new Window
        {
            Title = windowTitle,
            Width = 430,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ParseBrush("#0F1117", "#0F1117"),
            SystemDecorations = SystemDecorations.BorderOnly
        };

        var keepBtn = new Button
        {
            Content = cancelText,
            Background = ParseBrush("#1E222D", "#1E222D"),
            BorderBrush = ParseBrush("#334155", "#334155"),
            BorderThickness = new Thickness(1),
            Foreground = ParseBrush("#E2E8F0", "#E2E8F0"),
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(5)
        };
        var deleteBtn = new Button
        {
            Content = confirmText,
            Background = ParseBrush("#7F1D1D", "#7F1D1D"),
            BorderBrush = ParseBrush("#EF4444", "#EF4444"),
            BorderThickness = new Thickness(1),
            Foreground = ParseBrush("#FEE2E2", "#FEE2E2"),
            FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(5)
        };

        keepBtn.Click += (_, _) =>
        {
            result = false;
            dlg.Close(false);
        };
        deleteBtn.Click += (_, _) =>
        {
            result = true;
            dlg.Close(true);
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
            Children = { keepBtn, deleteBtn }
        };

        var body = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = heading,
                    FontSize = 14,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush("#F8FAFC", "#F8FAFC")
                },
                new TextBlock
                {
                    Text = message,
                    FontSize = 12,
                    Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 18
                },
                buttons
            }
        };

        dlg.Content = new Border
        {
            Background = ParseBrush("#13151D", "#13151D"),
            BorderBrush = ParseBrush("#252834", "#252834"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(18, 16),
            Child = body
        };

        try
        {
            await dlg.ShowDialog<bool>(this);
        }
        catch
        {
            return false;
        }
        return result;
    }

    private static void OpenFolderInExplorer(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            PlatformShell.OpenFolder(dir);
        }
        catch { }
    }

    private static void OpenExistingFolderInExplorer(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                PlatformShell.OpenFolder(dir);
            }
        }
        catch { }
    }

    private async Task<bool> CopyTextToClipboardAsync(string text)
    {
        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is null || string.IsNullOrEmpty(text)) return false;
            await top.Clipboard.SetTextAsync(text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IBrush ParseBrush(string hex, string fallback)
    {
        try { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse(fallback)); }
    }

    private sealed record NavEntry(
        string ViewId,
        string PlatformId,
        string? GameTitle,
        string ProjectsSubTab,
        string ReferenceSubTab,
        string HelpTopic,
        string? ReferencePath = null,
        string? ModId = null,
        string? GameKey = null,
        string GameDetailTab = Views.GameDetailWorkspaceView.TabInfo);
}
