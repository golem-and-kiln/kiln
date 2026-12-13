using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DecompObserver.Views;
using Golem.Play.Services;
using Golem.Sync;
using Microsoft.AspNetCore.Http;

namespace Golem.Play;

public partial class MainWindow : Window
{
    private const int PageLibrary = 0;
    private const int PageSettings = 1;
    private const int PageDetail = 2;
    private const int PageCatalog = 3;

    private static bool IsBrowsePage(int page) => page is PageLibrary or PageCatalog;

    private const string SettingsSecDeveloper = "developer";
    private const string SettingsSecScraping = "scraping";
    private const string SettingsSecGeneral = "general";
    private const string SettingsSecUpdates = "updates";

    private enum PendingUpdatePromptKind
    {
        None,
        AppUpdate,
        GameUpdates,
        Proton,
        DownloadConfirm,
        SteamShortcutFirstRun,
        PlayUpdateFirst
    }

    private readonly HandheldStorageManager _storage;
    private readonly GolemSyncClient _client;
    private readonly GolemPlayUpdaterService _updater;
    private readonly GitHubCatalogService _gitHubCatalog;
    private readonly ProtonManagerService _protonManager;
    private readonly LocalBuildInfo _currentBuild;
    private readonly GamepadInputService? _gamepad;
    private readonly GameLauncherService? _launcher;
    private readonly GolemSyncServer? _server;
    private readonly LanDiscoveryService? _discovery;
    private readonly TranslateTransform _updateBannerTranslate = new();
    private readonly ScaleTransform _rootUiScaleTransform = new(1, 1);
    private readonly bool _headlessRender;

    private List<InstalledGameState> _games = [];
    private List<CatalogGameItem> _catalog = [];
    private InstalledGameState? _selectedGame;
    private UpdateCheckResult? _pendingAppUpdate;
    private List<(InstalledGameState Game, CatalogGameItem Catalog)> _pendingGameUpdates = [];
    private PendingUpdatePromptKind _activePromptKind;
    private PendingUpdatePromptKind _bannerUpdateKind;
    private CatalogGameItem? _selectedGameCatalogUpdate;
    private ProtonReleaseOption? _pendingProtonUpdate;
    private bool _checkingProtonUpdate;
    private ProtonReleaseOption? _pendingProtonPromptOption;
    private (InstalledGameState Game, bool ForceProton)? _pendingLaunchAfterProtonPrompt;
    private (InstalledGameState Game, bool ForceProton)? _relaunchGameAfterCompleteOk;
    private CatalogGameItem? _pendingDownloadConfirmItem;
    private CatalogGameItem? _selectedCatalogItem;
    private (InstalledGameState Game, CatalogGameItem Catalog, bool ForceProton)? _pendingPlayUpdatePrompt;
    private readonly Queue<Action> _queuedPromptModals = new();
    private sealed class SavedPageFocus
    {
        public WeakReference<Control>? ControlRef { get; set; }
        public string? ControlName { get; set; }
        public string? CardGameId { get; set; }
        public int CardIndex { get; set; } = -1;
        public string? DetailGameId { get; set; }
    }

    private WeakReference<Control>? _lastGamepadFocusedControl;
    private Control? _highlightedGamepadControl;
    private readonly Dictionary<int, SavedPageFocus> _savedPageFocus = new();
    private Vector _savedSettingsScrollOffset;
    private bool _gamepadNavActive;
    private bool _suppressNativeBringIntoView;
    private DateTime _lastGamepadNavActionUtc = DateTime.MinValue;
    private GamepadNavAction? _lastGamepadNavAction;
    private bool _downloadingProton;
    private int _activePage = PageLibrary; // Library opens first thing on load
    private string _librarySortMode = "title";
    private bool _librarySortAscending = true;
    private string _activeSettingsSection = SettingsSecUpdates;
    private bool _suppressSettingsScrollSpy;
    private GameControlsConfig? _controlsConfig;
    private ControlBindingEntry? _capturingEntry;
    private bool _capturingIsController;
    private Button? _capturingButton;
    private bool _captureReadyForPointer;
    private int _captureSecondsRemaining;
    private readonly DispatcherTimer _captureCountdownTimer;
    private CancellationTokenSource? _controllerCaptureCts;
    private bool _kbmCaptureHandlersAttached;
    private bool _pausedGamepadForCapture;
    private bool _loadingUi;
    private bool _launching;
    private bool _downloading;
    private CancellationTokenSource? _activeDownloadCts;
    private TransferPauseGate? _activeDownloadPauseGate;
    private string? _activeDownloadGameId;
    private string? _activeReverseRequestId;
    private bool _activeDownloadUserCancelled;
    private bool _cancelBatchUpdates;
    private string? _lastDownloadError;
    private bool _syncingCatalog;
    private bool _checkingAppUpdates;
    private bool _checkingGameUpdates;
    private bool _checkingSelectedGameUpdate;
    private bool _installingUpdate;
    private bool _sendingAllSaves;
    private bool _retriedUpdateOnLanPeer;
    private Task<bool>? _activeCatalogTask;
    private bool _catalogLoadedOnce;
    private bool _catalogNeedsLink;
    private string? _catalogStatusError;
    private string? _manualPeerAlias;
    private bool _manualPeerRequiresPin;
    private string? _probedManualHost;
    private readonly object _linkPinLock = new();
    private string? _activePairingPin;
    private (string Host, int Port, string Label)? _lastWorkingBuildTarget;
    private (string Host, int Port, string Alias)? _wiredPushBuildTarget;
    private DateTime _lastWiredPushUtc;
    private bool _catalogViaReversePush;
    private readonly Stack<int> _pageHistory = new();
    private Vector _savedLibraryScrollOffset = Vector.Zero;
    private Vector _savedCatalogScrollOffset = Vector.Zero;
    private const double CardBorderHorizontalPx = 3.0;
    private int _cardCols = 5;
    private double _cardWidth = 200;
    private double _cardPosterHeight = 296;
    private double _cardGap = 16;
    private double _outerPad = 12;
    private readonly object _pendingReqLock = new();
    private readonly List<HandheldPendingRequest> _pendingRequests = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource<HandheldTransferStatusUpdate>> _pendingTransferWaiters = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _pendingBugFlushLock = new(1, 1);
    private TaskCompletionSource<bool>? _catalogPushWaiter;
    private Action<HandheldTransferStatusUpdate>? _activeTransferProgressCallback;
    private readonly CancellationTokenSource _wiredMonitorCts = new();
    private CancellationTokenSource? _postUpdateBannerDismissCts;
    private CancellationTokenSource? _smoothScrollCts;
    private CancellationTokenSource? _catalogLoadCts;
    private List<CatalogGameItem> _defaultGitHubCatalog = [];
    private readonly ConcurrentDictionary<string, byte> _attemptedCoverUpgradeIds = new(StringComparer.OrdinalIgnoreCase);
    private List<AppraisedRomFile> _appraisedRoms = [];
    private Dictionary<string, RomPairingResult> _pairedRomByGameId = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _romsWatcher;
    private CancellationTokenSource? _romsRescanDebounceCts;
    private string _lastStatusMessage = "Ready.";
    private bool _enablingWiredLink;
    private bool _runningSelfTest;
    private bool _shuttingDown;
    private bool? _isPrimaryFromPush;

    private bool IsDevMode => _storage.Settings.DeveloperMode;
    private bool IsWiredMode => string.Equals(_storage.Settings.DeveloperConnectionMode, "wired", StringComparison.OrdinalIgnoreCase);
    private bool IsWirelessMode => !IsWiredMode;
    private bool IsWiredLinkConfigured => _storage.Settings.WiredLinkEnabled;
    private bool HasActiveDevPcConnection => IsDevMode && ((IsWiredMode && IsWiredLinkConfigured && IsWiredConnected) || (IsWirelessMode && IsLatchedToBuild));
    private bool IsPrimaryHandheld
    {
        get
        {
            if (!IsDevMode || !HasActiveDevPcConnection) return false;
            string myPeerId = _storage.Settings.DevicePeerId.Trim();
            if (_discovery is not null && !string.IsNullOrEmpty(myPeerId))
            {
                PeerAnnouncement? activeBuild = IsWiredMode
                    ? _discovery.GetPeers().FirstOrDefault(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase) && p.IsDirectWired)
                    : _discovery.GetPeers().FirstOrDefault(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase)
                        && !p.IsDirectWired
                        && (!IsLatchedToBuild || string.Equals(p.PeerId, _storage.Settings.PairedBuildPeerId.Trim(), StringComparison.OrdinalIgnoreCase)));
                if (activeBuild is not null)
                {
                    return !string.IsNullOrWhiteSpace(activeBuild.PrimaryPlayPeerId)
                        && string.Equals(activeBuild.PrimaryPlayPeerId.Trim(), myPeerId, StringComparison.OrdinalIgnoreCase);
                }
            }
            return _isPrimaryFromPush == true;
        }
    }

    public MainWindow() : this(null, null, false) { }

    public MainWindow(string? explicitDataDir, int? explicitPort, bool headlessRender = false)
    {
        InitializeComponent();
        if (!headlessRender && !Program.SelfTestArg && SteamShortcutService.IsRunningInsideGamingMode())
        {
            WindowState = WindowState.FullScreen;
        }
        UpdateBanner.RenderTransform = _updateBannerTranslate;
        if (RootScaleHost is not null) RootScaleHost.LayoutTransform = _rootUiScaleTransform;
        _headlessRender = headlessRender;
        UpdateLibrarySortButtonVisuals();

        _captureCountdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _captureCountdownTimer.Tick += OnCaptureCountdownTick;

        _storage = new HandheldStorageManager(explicitDataDir);
        if (explicitPort is int p && p > 0)
        {
            _storage.Settings.HttpPort = p;
        }

        _client = new GolemSyncClient
        {
            AuthToken = _storage.Settings.PairedAuthToken
        };
        _updater = new GolemPlayUpdaterService();
        _gitHubCatalog = new GitHubCatalogService();
        _protonManager = new ProtonManagerService();
        _currentBuild = AppVersionInfo.LoadCurrent();
        if (!headlessRender)
        {
            _gamepad = new GamepadInputService();
            _launcher = new GameLauncherService(_storage, _gamepad);

            _server = GolemSyncServer.CreatePlayServer(
                _storage.Settings.HttpPort,
                BuildAnnouncement,
                _storage,
                ValidateIncomingPlayAuth,
                HandleIncomingDeviceLink);
            _server.IncomingDownloadPauseGate = new TransferPauseGate();

            _discovery = new LanDiscoveryService(BuildAnnouncement, _storage.Settings.DevicePeerId);

            _server.ActivityLog += msg => Dispatcher.UIThread.Post(() => SetStatus(msg));
            _server.LibraryChanged += () => Dispatcher.UIThread.Post(() =>
            {
                RefreshLibrary();
                _ = SyncMissingArtAndMetaFromBuildAsync();
            });
            _server.SaveSynced += resp => Dispatcher.UIThread.Post(() =>
            {
                SetStatus(resp.Message);
                RefreshLibrary();
                if (_activePage == PageDetail)
                {
                    RenderDetailSaves();
                }
            });
            _server.PendingRequestsProvider = DrainPendingRequests;
            _server.CatalogPushed += env => Dispatcher.UIThread.Post(() => HandleCatalogPushed(env));
            _server.ArtworkReceived += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (_shuttingDown) return;
                RefreshLibrary();
            });
            _server.TransferStatusReceived += update => Dispatcher.UIThread.Post(() => HandleTransferStatusUpdate(update));
            _server.ReleaseReceived += manifest => Dispatcher.UIThread.Post(() => HandleIncomingReleaseInstalled(manifest));

            _discovery.PeersChanged += () => Dispatcher.UIThread.Post(() =>
            {
                if (IsDevMode && IsWirelessMode && IsLatchedToBuild && _discovery is not null)
                {
                    string pairedPeerId = _storage.Settings.PairedBuildPeerId.Trim();
                    PeerAnnouncement? livePaired = _discovery.GetPeers().FirstOrDefault(p =>
                        string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase)
                        && !p.IsDirectWired
                        && string.Equals(p.PeerId, pairedPeerId, StringComparison.OrdinalIgnoreCase));
                    if (livePaired is not null && !string.IsNullOrWhiteSpace(livePaired.HostIp))
                    {
                        int livePort = livePaired.HttpPort > 0 ? livePaired.HttpPort : GolemSyncDefaults.DefaultBuildPort;
                        if (!string.Equals(_storage.Settings.PairedBuildHost, livePaired.HostIp.Trim(), StringComparison.OrdinalIgnoreCase)
                            || _storage.Settings.PairedBuildPort != livePort)
                        {
                            _storage.Settings.PairedBuildHost = livePaired.HostIp.Trim();
                            _storage.Settings.PairedBuildPort = livePort;
                            _storage.SaveSettings(_storage.Settings);
                        }
                    }
                }
                UpdatePeersUi();
                UpdateLanStatusBadge();
                if (_activePage == PageDetail && IsDevMode)
                {
                    UpdateDevModeUi();
                }
                if (HasActiveDevPcConnection)
                {
                    _ = SyncMissingArtAndMetaFromBuildAsync();
                    _ = TryFlushPendingBugReportsAsync();
                    if (_lastWorkingBuildTarget is null && !_catalogViaReversePush)
                    {
                        _ = LoadCatalogAsync(forceRefresh: true);
                    }
                }
                else
                {
                    RenderDownloadsCards();
                }
                if (_activePage == PageDetail)
                {
                    RenderDetailSaves();
                }
                if (!_retriedUpdateOnLanPeer && _storage.Settings.AutoUpdateOnLaunch && !Program.SkipAutoUpdateArg && !Program.PostUpdateArg)
                {
                    _retriedUpdateOnLanPeer = true;
                    if (_pendingAppUpdate is null)
                    {
                        _ = RunAppUpdateCheckAsync(isStartupAuto: true);
                    }
                }
            });
            _gamepad.ActionTriggered += action => Dispatcher.UIThread.Post(() => HandleGamepadAction(action));
            _gamepad.RightStickScroll += dy => Dispatcher.UIThread.Post(() => HandleRightStickScroll(dy));
            _gamepad.GlyphStyleChanged += _ => Dispatcher.UIThread.Post(() =>
            {
                if (!_shuttingDown && DetailView.IsVisible)
                {
                    RenderDetailControls();
                }
            });
            _ = Task.Run(() => WiredMonitorLoopAsync(_wiredMonitorCts.Token));
        }

        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
        Activated += (_, _) =>
        {
            if (!_headlessRender && !_shuttingDown)
            {
                _ = ReappraiseRomsAsync();
            }
        };
        SizeChanged += (_, _) =>
        {
            ApplyUiScale();
            ApplyResponsiveLayout();
            UpdateGamepadFocusRingPosition();
        };
        ScalingChanged += (_, _) =>
        {
            ApplyUiScale();
            UpdateGamepadFocusRingPosition();
        };
        LayoutUpdated += (_, _) =>
        {
            if (_gamepadNavActive)
            {
                UpdateGamepadFocusRingPosition();
            }
        };
        PointerPressed += (_, _) =>
        {
            CancelSmoothScroll();
            if (!_runningSelfTest && _gamepadNavActive)
            {
                ClearGamepadVisualHighlight();
            }
        };
        if (DetailView is not null)
        {
            SuppressNativeBringIntoViewInScrollViewer(DetailView);
            DetailView.ScrollChanged += (_, _) =>
            {
                if (_gamepadNavActive) UpdateGamepadFocusRingPosition();
            };
        }
        if (SettingsScrollViewer is not null)
        {
            SuppressNativeBringIntoViewInScrollViewer(SettingsScrollViewer);
            SettingsScrollViewer.ScrollChanged += (_, _) =>
            {
                if (_gamepadNavActive) UpdateGamepadFocusRingPosition();
            };
        }
        if (BrowseScrollViewer is not null)
        {
            SuppressNativeBringIntoViewInScrollViewer(BrowseScrollViewer);
            BrowseScrollViewer.SizeChanged += (_, _) => ApplyResponsiveLayout();
            BrowseScrollViewer.ScrollChanged += (_, _) =>
            {
                if (_gamepadNavActive) UpdateGamepadFocusRingPosition();
            };
            BrowseScrollViewer.PropertyChanged += (_, ev) =>
            {
                if (ev.Property == ScrollViewer.ViewportProperty)
                {
                    ApplyResponsiveLayout();
                }
            };
        }
        KeyDown += OnWindowKeyDown;
    }

    private bool ValidateIncomingPlayAuth(HttpContext ctx)
    {
        System.Net.IPAddress? remoteIp = ctx.Connection.RemoteIpAddress;
        if (LanDiscoveryService.IsLinkLocalIpv4(remoteIp) || LanDiscoveryService.IsOnDirectWiredSubnet(remoteIp))
        {
            return true;
        }
        if (remoteIp is not null)
        {
            string remoteStr = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4().ToString() : remoteIp.ToString();
            if (GetActiveWiredBuildPeer() is { } wired && string.Equals(wired.Host, remoteStr, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        if (string.IsNullOrWhiteSpace(_storage.Settings.PairedBuildPeerId)
            || string.IsNullOrWhiteSpace(_storage.Settings.PairedAuthToken))
        {
            return true;
        }
        string? token = ctx.Request.Headers["X-Golem-Pair-Token"].FirstOrDefault();
        return !string.IsNullOrWhiteSpace(token)
            && string.Equals(token.Trim(), _storage.Settings.PairedAuthToken, StringComparison.Ordinal);
    }

    private (string Host, int Port, string Alias)? GetActiveWiredBuildPeer()
    {
        if (!IsDevMode || !IsWiredMode || !IsWiredLinkConfigured)
        {
            return null;
        }

        PeerAnnouncement? wiredDisc = _discovery?.GetPeers()
            .FirstOrDefault(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase) && p.IsDirectWired);
        if (wiredDisc is not null && !string.IsNullOrWhiteSpace(wiredDisc.HostIp))
        {
            int port = wiredDisc.HttpPort > 0 ? wiredDisc.HttpPort : GolemSyncDefaults.DefaultBuildPort;
            string alias = string.IsNullOrWhiteSpace(wiredDisc.Alias) ? "Kiln PC" : wiredDisc.Alias.Trim();
            return (wiredDisc.HostIp.Trim(), port, alias);
        }

        if (_wiredPushBuildTarget is { } pushed && (DateTime.UtcNow - _lastWiredPushUtc) < TimeSpan.FromSeconds(35))
        {
            return pushed;
        }

        return null;
    }

    private bool IsWiredConnected => GetActiveWiredBuildPeer() is not null;

    private async Task ProbeWiredPeersOnceAsync(CancellationToken ct)
    {
        List<string> candidates = LanDiscoveryService.GetWiredNeighborIps();
        if (candidates.Count == 0) return;

        await Task.WhenAll(candidates.Select(async ip =>
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromMilliseconds(1000));
                PeerAnnouncement? info = await _client.ProbePeerAsync(ip, GolemSyncDefaults.DefaultBuildPort, probeCts.Token).ConfigureAwait(false);
                if (info is not null && string.Equals(info.Role, "build", StringComparison.OrdinalIgnoreCase))
                {
                    info.HostIp = ip;
                    if (info.HttpPort <= 0) info.HttpPort = GolemSyncDefaults.DefaultBuildPort;
                    info.Transport = "wired";
                    info.LastSeenUtc = DateTime.UtcNow;
                    _discovery?.InjectOrRefreshPeer(info);
                }
            }
            catch
            {
            }
        })).ConfigureAwait(false);
    }

    private async Task WiredMonitorLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                bool wiredAllowed = IsDevMode && IsWiredMode && IsWiredLinkConfigured;
                if (wiredAllowed)
                {
                    if (OperatingSystem.IsLinux())
                    {
                        bool newlyConfigured = await WiredLinkSetupService.EnsureLinuxEthernetLinkLocalAsync(immediate: false, ct).ConfigureAwait(false);
                        if (newlyConfigured)
                        {
                            _ = _discovery?.SendImmediateAnnounceAsync(requestReplies: true);
                        }
                    }
                    await ProbeWiredPeersOnceAsync(ct).ConfigureAwait(false);
                }

                bool pushExpired = _wiredPushBuildTarget is not null && (DateTime.UtcNow - _lastWiredPushUtc) >= TimeSpan.FromSeconds(35);
                if (_wiredPushBuildTarget is not null && (!wiredAllowed || pushExpired))
                {
                    bool hasDiscWired = wiredAllowed && _discovery?.GetPeers().Any(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase) && p.IsDirectWired) == true;
                    if (!hasDiscWired)
                    {
                        _wiredPushBuildTarget = null;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (_shuttingDown) return;
                            if (_catalogViaReversePush)
                            {
                                _catalog = _defaultGitHubCatalog.ToList();
                                _catalogViaReversePush = false;
                                _lastWorkingBuildTarget = null;
                                _pendingGameUpdates.Clear();
                                _selectedGameCatalogUpdate = null;
                                _catalogNeedsLink = IsDevMode && !HasActiveDevPcConnection;
                            }
                            UpdatePeersUi();
                            UpdateLanStatusBadge();
                            RenderLibraryCards();
                            RenderDownloadsCards();
                        });
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private bool IsLatchedToBuild => !string.IsNullOrWhiteSpace(_storage.Settings.PairedBuildPeerId);

    private string? GetActivePairingPin()
    {
        lock (_linkPinLock)
        {
            return _activePairingPin;
        }
    }

    private PeerAnnouncement BuildAnnouncement() => new()
    {
        Alias = _storage.Settings.DeviceAlias,
        Role = "play",
        HttpPort = _server?.IsRunning == true ? _server.ListenPort : _storage.Settings.HttpPort,
        DeveloperMode = _storage.Settings.DeveloperMode,
        AwaitingPair = !string.IsNullOrEmpty(GetActivePairingPin()),
        FreeSpaceBytes = _storage.GetFreeSpaceBytes()
    };

    private DeviceLinkResponse HandleIncomingDeviceLink(DeviceLinkRequest req)
    {
        string cleanPin = new string((req.Pin ?? "").Where(char.IsDigit).ToArray());
        lock (_linkPinLock)
        {
            if (string.IsNullOrEmpty(_activePairingPin)
                || !string.Equals(cleanPin, _activePairingPin, StringComparison.Ordinal))
            {
                return new DeviceLinkResponse
                {
                    Success = false,
                    Message = "Incorrect 6-digit PIN or Link Catalog popup is not open on Golem."
                };
            }
            _activePairingPin = null;
        }

        string buildAlias = string.IsNullOrWhiteSpace(req.BuildAlias) ? "Kiln PC" : req.BuildAlias.Trim();
        string buildHost = (req.BuildHost ?? "").Trim();
        int buildPort = req.BuildPort > 0 ? req.BuildPort : GolemSyncDefaults.DefaultBuildPort;
        string assignedName = (req.AssignedDeviceName ?? "").Trim();

        _storage.Settings.PairedBuildPeerId = (req.BuildPeerId ?? "").Trim();
        _storage.Settings.PairedBuildAlias = buildAlias;
        _storage.Settings.PairedBuildHost = buildHost;
        _storage.Settings.PairedBuildPort = buildPort;
        _storage.Settings.PairedAuthToken = (req.AuthToken ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(assignedName))
        {
            _storage.Settings.DeviceAlias = assignedName;
        }
        _storage.SaveSettings(_storage.Settings);
        _client.AuthToken = _storage.Settings.PairedAuthToken;

        string localIp = LanDiscoveryService.GetPrimaryLocalIp();
        int localPort = _server?.IsRunning == true ? _server.ListenPort : _storage.Settings.HttpPort;

        Dispatcher.UIThread.Post(() =>
        {
            _catalogNeedsLink = false;
            _catalogStatusError = null;
            LinkPinOverlay.IsVisible = false;
        RestoreFocusAfterModalClosed();
            PairStatusText.Foreground = Brush.Parse("#6EE7B7");
            PairStatusText.Text = $"Linked to {buildAlias} ({buildHost}:{buildPort}).";
            PairStatusText.IsVisible = true;
            SetStatus($"Linked to {buildAlias}. Loading catalog...");
            UpdatePeersUi();
            RenderDownloadsCards();
            _ = _discovery?.SendImmediateAnnounceAsync(requestReplies: true);
            _ = LoadCatalogAsync(forceRefresh: true);
            _ = SyncMissingArtAndMetaFromBuildAsync();
        });

        return new DeviceLinkResponse
        {
            Success = true,
            Message = $"Linked to {_storage.Settings.DeviceAlias}.",
            DevicePeerId = _storage.Settings.DevicePeerId,
            DeviceAlias = _storage.Settings.DeviceAlias,
            DeviceHost = localIp,
            DevicePort = localPort
        };
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        if (!_headlessRender && !_runningSelfTest)
        {
            if (SteamShortcutService.IsRunningInsideGamingMode() && WindowState != WindowState.FullScreen)
            {
                WindowState = WindowState.FullScreen;
            }
            try
            {
                var screen = Screens?.ScreenFromWindow(this) ?? Screens?.Primary;
                if (screen is not null)
                {
                    double osScale = screen.Scaling > 0.1 ? screen.Scaling : 1.0;
                    double maxLogicalW = Math.Floor(screen.Bounds.Width / osScale);
                    double maxLogicalH = Math.Floor(screen.Bounds.Height / osScale);
                    if (maxLogicalW > 100 && Width > maxLogicalW) Width = maxLogicalW;
                    if (maxLogicalH > 100 && Height > maxLogicalH) Height = maxLogicalH;
                }
            }
            catch { }
        }
        LoadSettingsUi();
        ApplyUiScale();
        ApplyResponsiveLayout(forcePanelWidthUpdate: true);
        RefreshLibrary();
        if (!_headlessRender && !_runningSelfTest)
        {
            _gamepadNavActive = true;
        }
        SwitchPage(PageLibrary); // Always open on Library first
        if (!_headlessRender && !_runningSelfTest)
        {
            ActivateInitialLaunchHighlight();
            Dispatcher.UIThread.Post(() => ActivateInitialLaunchHighlight(), DispatcherPriority.Loaded);
        }

        if (_headlessRender)
        {
            LanStatusBadge.Background = Brush.Parse("#132A1F");
            LanStatusBadge.BorderBrush = Brush.Parse("#16A34A");
            LanStatusBadgeText.Foreground = Brush.Parse("#86EFAC");
            LanStatusBadgeText.Text = $"LAN Ready (port {_storage.Settings.HttpPort})";
            SetStatus($"HTTP listener active (port {_storage.Settings.HttpPort}).");
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            _ = Task.Run(() =>
            {
                LinuxDesktopIntegrationService.EnsureRegistered(createDesktopShortcut: false);
                if (!_storage.Settings.SteamShortcutPromptHandled && !_runningSelfTest && !_headlessRender && !_shuttingDown)
                {
                    if (SteamShortcutService.IsRunningInsideGamingMode() || SteamShortcutService.IsRegisteredInSteam())
                    {
                        _storage.Settings.SteamShortcutPromptHandled = true;
                        _storage.SaveSettings(_storage.Settings);
                    }
                    else if (SteamShortcutService.HasSteamInstallation())
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!_shuttingDown && !_storage.Settings.SteamShortcutPromptHandled)
                            {
                                EnqueueOrShowPromptModal(ShowSteamShortcutFirstRunModal);
                            }
                        });
                    }
                }
            });
            if (IsDevMode && IsWiredMode && IsWiredLinkConfigured)
            {
                _ = Task.Run(async () =>
                {
                    if (WiredLinkSetupService.IsHelperInstalledOnLinux() && !WiredLinkSetupService.IsGadgetActiveOnLinux())
                    {
                        WiredLinkSetupResult res = await WiredLinkSetupService.EnableWiredLinkAsync().ConfigureAwait(false);
                        if (res.Success && !_shuttingDown)
                        {
                            Dispatcher.UIThread.Post(() =>
                            {
                                UpdatePeersUi();
                                UpdateLanStatusBadge();
                                RefreshWiredLinkUi();
                            });
                        }
                    }
                });
            }
        }

        if (_server is not null)
        {
            await _server.StartAsync();
        }
        _discovery?.Start();

        if (IsDevMode && IsWirelessMode && IsLatchedToBuild && _discovery is not null && !string.IsNullOrWhiteSpace(_storage.Settings.PairedBuildHost))
        {
            string pairedHost = _storage.Settings.PairedBuildHost.Trim();
            int pairedPort = _storage.Settings.PairedBuildPort > 0 ? _storage.Settings.PairedBuildPort : GolemSyncDefaults.DefaultBuildPort;
            LanDiscoveryService disc = _discovery;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var probeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                    PeerAnnouncement? info = await _client.ProbePeerAsync(pairedHost, pairedPort, probeCts.Token).ConfigureAwait(false);
                    if (info is not null && string.Equals(info.Role, "build", StringComparison.OrdinalIgnoreCase) && !_shuttingDown)
                    {
                        info.HostIp = pairedHost;
                        if (info.HttpPort <= 0) info.HttpPort = pairedPort;
                        if (string.IsNullOrWhiteSpace(info.Transport)) info.Transport = "lan";
                        info.LastSeenUtc = DateTime.UtcNow;
                        disc.InjectOrRefreshPeer(info);
                    }
                }
                catch
                {
                }
            });
        }

        UpdateLanStatusBadge();
        SetStatus(_server?.IsRunning == true
            ? $"HTTP listener active (port {_server.ListenPort})."
            : $"HTTP listener error: {_server?.LastError}");

        UpdatePeersUi();
        StartRomsFolderWatcher();
        _ = ReappraiseRomsAsync();
        _ = RecoverUncleanLaunchSessionAsync();
        _ = SyncMissingArtAndMetaFromBuildAsync();
        _ = LoadCatalogAsync();

        UpdateStateRecord postUpdateState = _storage.LoadUpdateState();
        bool matchesPendingBuild = !string.IsNullOrWhiteSpace(postUpdateState.PendingPostUpdateBuildId)
            && string.Equals(postUpdateState.PendingPostUpdateBuildId, _currentBuild.BuildId, StringComparison.OrdinalIgnoreCase);

        if (Program.PostUpdateArg || matchesPendingBuild)
        {
            ShowPostUpdateBanner();
        }
        else if (!Program.SkipAutoUpdateArg)
        {
            _ = RunStartupAutoUpdateAsync();
        }

        if (_gamepad?.IsConnected == true && !_headlessRender && !_runningSelfTest && !IsAnyPromptOrTransferModalOpen())
        {
            _gamepadNavActive = true;
            FocusDefaultGamepadControl(force: true);
        }
    }

    public void ApplyCliViewArgs(string? viewArg, string? gameIdArg, string? detailTabArg)
    {
        if (Program.PostUpdateArg)
        {
            ShowPostUpdateBanner();
        }
        RefreshLibrary();
        string v = (viewArg ?? "").Trim().ToLowerInvariant();
        if (v is "downloads" or "catalog")
        {
            SwitchPage(PageCatalog);
            if (Program.ShowLinkPinArg)
            {
                OnLinkCatalogNowClicked(this, new RoutedEventArgs());
            }
            return;
        }
        if (v == "settings")
        {
            SwitchPage(PageSettings);
            if (!string.IsNullOrWhiteSpace(detailTabArg))
            {
                UpdateLayout();
                SelectSettingsSection(detailTabArg);
                UpdateLayout();
            }
            if (Program.ShowLinkPinArg)
            {
                OnLinkCatalogNowClicked(this, new RoutedEventArgs());
            }
            return;
        }
        if (v == "detail" && _games.Count > 0)
        {
            InstalledGameState? target = !string.IsNullOrWhiteSpace(gameIdArg)
                ? _games.FirstOrDefault(g => string.Equals(g.GameId, gameIdArg, StringComparison.OrdinalIgnoreCase))
                : _games[0];
            if (target is not null)
            {
                OpenGameDetail(target, detailTabArg);
                string sec = (detailTabArg ?? "").Trim().ToLowerInvariant();
                if (sec is "saves" or "controls")
                {
                    UpdateLayout();
                    if (sec == "saves")
                        DetailSavesPanel.BringIntoView();
                    else if (sec == "controls")
                        DetailControlsPanel.BringIntoView();
                    UpdateLayout();
                }
                return;
            }
        }
        SwitchPage(PageLibrary);
        if (Program.ShowLinkPinArg)
        {
            OnLinkCatalogNowClicked(this, new RoutedEventArgs());
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _shuttingDown = true;
        Services.GameLauncherService.TerminateActiveGameIfRunning();
        CancelPostUpdateBannerAutoDismiss();
        CancelSmoothScroll();
        try { _romsRescanDebounceCts?.Cancel(); } catch { }
        try { _romsWatcher?.Dispose(); } catch { }
        try { _wiredMonitorCts.Cancel(); } catch { }
        _wiredMonitorCts.Dispose();
        try { _catalogLoadCts?.Cancel(); } catch { }
        try { _catalogLoadCts?.Dispose(); } catch { }
        CancelActiveCapture();
        _gamepad?.Dispose();
        _discovery?.Dispose();
        _server?.Dispose();
        _client.Dispose();
        _updater.Dispose();
        _gitHubCatalog.Dispose();
        _protonManager.Dispose();

        if (!_headlessRender && !_runningSelfTest && string.IsNullOrWhiteSpace(Program.PendingLinuxExecPath))
        {
            var exitWatchdog = new Thread(() =>
            {
                Thread.Sleep(1500);
                Program.ReleaseSingleInstanceLock();
                Environment.Exit(0);
            })
            {
                IsBackground = true,
                Name = "GolemPlayCloseWatchdog"
            };
            exitWatchdog.Start();
        }
    }

    private void RefreshLibrary()
    {
        if (_shuttingDown) return;
        if (!_runningSelfTest)
        {
            _games = _storage.GetInstalledGames();
        }
        if (_selectedGame is not null)
        {
            _selectedGame = _games.FirstOrDefault(g => string.Equals(g.GameId, _selectedGame.GameId, StringComparison.OrdinalIgnoreCase));
        }

        RenderLibraryCards();
        RenderDownloadsCards();
        UpdateUpdateAllButtonUi();
        if (_activePage == PageDetail && _selectedGame is not null)
        {
            RenderDetailHeader(_selectedGame);
            RenderDetailSections(includeControls: _capturingEntry is null);
        }
        UpdateDevModeUi();
    }

    private void OnLibrarySortButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string rawMode }) return;
        string mode = rawMode.Trim().ToLowerInvariant();
        if (string.Equals(_librarySortMode, mode, StringComparison.OrdinalIgnoreCase))
        {
            _librarySortAscending = !_librarySortAscending;
        }
        else
        {
            _librarySortMode = mode;
            _librarySortAscending = mode is "title" or "console";
        }

        UpdateLibrarySortButtonVisuals();
        RenderLibraryCards();
        RenderDownloadsCards();
    }

    private void UpdateLibrarySortButtonVisuals()
    {
        if (SortTitleBtn is null) return;

        IBrush activeBg = Brush.Parse("#1E293B");
        IBrush activeBorder = Brush.Parse("#3B82F6");
        IBrush activeLabel = Brush.Parse("#F8FAFC");
        IBrush activeArrow = Brush.Parse("#60A5FA");

        IBrush idleBg = Brush.Parse("#13151D");
        IBrush idleBorder = Brush.Parse("#252834");
        IBrush idleLabel = Brush.Parse("#94A3B8");
        IBrush idleArrow = Brush.Parse("#475569");

        string dirArrow = _librarySortAscending ? "↑" : "↓";

        void ApplyButton(string mode, Button btn, TextBlock labelTb, TextBlock arrowTb)
        {
            bool active = string.Equals(_librarySortMode, mode, StringComparison.OrdinalIgnoreCase);
            btn.Background = active ? activeBg : idleBg;
            btn.BorderBrush = active ? activeBorder : idleBorder;
            labelTb.Foreground = active ? activeLabel : idleLabel;
            arrowTb.Text = active ? dirArrow : "↕";
            arrowTb.Foreground = active ? activeArrow : idleArrow;
            arrowTb.FontWeight = active ? FontWeight.Bold : FontWeight.SemiBold;
        }

        ApplyButton("title", SortTitleBtn, SortTitleText, SortTitleArrow);
        ApplyButton("console", SortConsoleBtn, SortConsoleText, SortConsoleArrow);
    }

    private static string GetDisplayTitle(InstalledGameState game)
        => !string.IsNullOrWhiteSpace(game.Metadata?.DisplayTitle) ? game.Metadata!.DisplayTitle! : game.GameTitle;

    private static string GetEffectivePortVersion(InstalledGameState game)
        => !string.IsNullOrWhiteSpace(game.PortVersion) ? game.PortVersion : game.ActiveVersion;

    private static long ParseLaunchTicks(string? utc)
        => DateTimeOffset.TryParse(utc, out DateTimeOffset dt) ? dt.UtcTicks : 0L;

    private List<InstalledGameState> SortInstalledGames(IEnumerable<InstalledGameState> items)
    {
        var catalogById = _catalog.ToDictionary(c => c.GameId, StringComparer.OrdinalIgnoreCase);
        List<InstalledGameState> list = items.ToList();
        list.Sort((a, b) =>
        {
            int cmp = 0;
            if (_librarySortMode == "console")
            {
                cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Platform, b.Platform);
            }
            else if (_librarySortMode == "recent")
            {
                cmp = ParseLaunchTicks(a.LastLaunchUtc).CompareTo(ParseLaunchTicks(b.LastLaunchUtc));
            }
            else if (_librarySortMode == "version")
            {
                bool aUpd = FindCatalogMatch(a) is { } ac && IsGameUpdateAvailable(a, ac);
                bool bUpd = FindCatalogMatch(b) is { } bc && IsGameUpdateAvailable(b, bc);
                cmp = aUpd.CompareTo(bUpd);
                if (cmp == 0)
                {
                    cmp = PortVersionService.CompareVersions(GetEffectivePortVersion(a), GetEffectivePortVersion(b));
                }
            }

            if (cmp == 0)
            {
                cmp = StringComparer.OrdinalIgnoreCase.Compare(GetDisplayTitle(a), GetDisplayTitle(b));
            }

            return _librarySortAscending ? cmp : -cmp;
        });
        return list;
    }

    private List<CatalogGameItem> SortCatalogGames(IEnumerable<CatalogGameItem> items)
    {
        var installedById = _games.ToDictionary(g => g.GameId, StringComparer.OrdinalIgnoreCase);
        List<CatalogGameItem> list = items.ToList();
        list.Sort((a, b) =>
        {
            int cmp = 0;
            if (_librarySortMode == "console")
            {
                cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Platform, b.Platform);
            }
            else if (_librarySortMode == "recent")
            {
                bool aInst = installedById.TryGetValue(a.GameId, out var ag);
                bool bInst = installedById.TryGetValue(b.GameId, out var bg);
                int aRank = aInst ? (IsGameUpdateAvailable(ag!, a) ? 2 : 1) : 0;
                int bRank = bInst ? (IsGameUpdateAvailable(bg!, b) ? 2 : 1) : 0;
                cmp = aRank.CompareTo(bRank);
            }
            else if (_librarySortMode == "version")
            {
                cmp = PortVersionService.CompareVersions(a.PortVersion, b.PortVersion);
            }

            if (cmp == 0)
            {
                cmp = StringComparer.OrdinalIgnoreCase.Compare(a.DisplayTitle, b.DisplayTitle);
            }

            return _librarySortAscending ? cmp : -cmp;
        });
        return list;
    }

    private (int Cols, double CardWidth, double PosterHeight, double Gap, double OuterPad) ComputeResponsiveCardMetrics(
        double viewportWidth,
        bool viewportAlreadyExcludesScrollbar = false)
    {
        double w = viewportWidth > 100 ? viewportWidth : (Bounds.Width > 100 ? Bounds.Width : Width);
        double outerPad = Math.Clamp(Math.Round(w * 0.010), 8, 16);
        double gap = Math.Clamp(Math.Round(w * 0.011 / 2.0) * 2.0, 12, 20);
        double scrollReserve = viewportAlreadyExcludesScrollbar ? 4.0 : 24.0;
        double usableW = Math.Max(320, w - scrollReserve - (outerPad * 2.0));
        const double idealCardW = 192.0;
        const double minCardW = 164.0;
        const double maxCardW = 236.0;

        int cols = Math.Max(2, (int)Math.Round(usableW / (idealCardW + gap)));
        double cardW = Math.Floor((usableW - 4.0) / cols) - gap - 3.0;
        while (cols > 2 && cardW < minCardW)
        {
            cols--;
            cardW = Math.Floor((usableW - 4.0) / cols) - gap - 3.0;
        }
        while (cols < 12 && cardW > maxCardW)
        {
            cols++;
            cardW = Math.Floor((usableW - 4.0) / cols) - gap - 3.0;
        }
        cardW = Math.Clamp(cardW, minCardW, maxCardW);
        double posterW = Math.Max(1.0, cardW - CardBorderHorizontalPx);
        double posterH = Math.Round(posterW * 1.5);
        return (cols, cardW, posterH, gap, outerPad);
    }

    private void ApplyResponsiveLayout(bool forcePanelWidthUpdate = false)
    {
        if (BrowseScrollViewer is null || BrowseToolbarGrid is null || BrowseContentStack is null) return;

        double scale = Math.Max(0.25, _rootUiScaleTransform.ScaleX);
        bool excludesScrollbar = BrowseScrollViewer.Viewport.Width > 100;
        double viewportW = excludesScrollbar
            ? BrowseScrollViewer.Viewport.Width
            : (BrowseScrollViewer.Bounds.Width > 100
                ? BrowseScrollViewer.Bounds.Width
                : (Bounds.Width > 100 ? Bounds.Width / scale : Width / scale));
        if (viewportW <= 100) return;

        var (cols, cardW, posterH, gap, outerPad) = ComputeResponsiveCardMetrics(viewportW, excludesScrollbar);
        bool metricsChanged = forcePanelWidthUpdate
            || cols != _cardCols
            || Math.Abs(cardW - _cardWidth) > 0.5
            || Math.Abs(gap - _cardGap) > 0.5
            || Math.Abs(outerPad - _outerPad) > 0.5;

        _cardCols = cols;
        _cardWidth = cardW;
        _cardPosterHeight = posterH;
        _cardGap = gap;
        _outerPad = outerPad;

        double toolbarSidePad = outerPad + (gap / 2.0);
        BrowseToolbarGrid.Margin = new Thickness(toolbarSidePad, 14, toolbarSidePad, 8);
        BrowseContentStack.Margin = new Thickness(outerPad, 8, outerPad, 28);

        double toolbarContainerW = BrowseScrollViewer.Bounds.Width > 100
            ? BrowseScrollViewer.Bounds.Width
            : (Bounds.Width > 100 ? Bounds.Width / scale : Width / scale);
        double innerW = Math.Max(600, toolbarContainerW - (toolbarSidePad * 2.0));
        double sortW = SortButtonsStack?.Bounds.Width > 50 ? SortButtonsStack.Bounds.Width : 156.0;
        double sideW = (innerW - sortW) / 2.0;
        if (LibrarySearchBox is not null)
        {
            LibrarySearchBox.Width = Math.Clamp(Math.Floor(sideW - 16.0), 140.0, 340.0);
        }

        if (metricsChanged)
        {
            ApplyCardMetricsToWrap(LibraryCardsWrap);
            ApplyCardMetricsToWrap(DownloadsCardsWrap);
        }
    }

    private void ApplyCardMetricsToWrap(WrapPanel? wrap)
    {
        if (wrap is null) return;
        double halfGap = _cardGap / 2.0;

        foreach (Control child in wrap.Children)
        {
            child.Width = _cardWidth;
            child.Margin = new Thickness(halfGap);
            if (child is ContentControl { Content: StackPanel root } && root.Children.Count > 0 && root.Children[0] is Border posterBox)
            {
                posterBox.Width = Math.Max(1.0, _cardWidth - CardBorderHorizontalPx);
                posterBox.Height = _cardPosterHeight;
            }
        }

        int count = wrap.Children.Count;
        int rowCols = count > 0 ? Math.Min(count, _cardCols) : _cardCols;
        wrap.Width = Math.Ceiling(rowCols * (_cardWidth + _cardGap + 3.0));
    }

    private void RenderLibraryCards()
    {
        bool hadCardFocus = _highlightedGamepadControl is not null && _highlightedGamepadControl.Parent == LibraryCardsWrap;
        string? prevCardId = hadCardFocus ? (_highlightedGamepadControl?.Tag as string) : null;
        int prevCardIdx = hadCardFocus && _highlightedGamepadControl is not null
            ? LibraryCardsWrap.Children.IndexOf(_highlightedGamepadControl)
            : -1;
        if (!hadCardFocus && FocusManager?.GetFocusedElement() is Control focusedEl && focusedEl.Parent == LibraryCardsWrap)
        {
            hadCardFocus = true;
            prevCardId = focusedEl.Tag as string;
            prevCardIdx = LibraryCardsWrap.Children.IndexOf(focusedEl);
        }

        LibraryCardsWrap.Children.Clear();
        string query = (LibrarySearchBox.Text ?? "").Trim();

        var filtered = SortInstalledGames(_games
            .Where(g => string.IsNullOrEmpty(query)
                || g.GameTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (g.Metadata?.DisplayTitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                || g.Platform.Contains(query, StringComparison.OrdinalIgnoreCase)));

        bool hasLibraryGames = _games.Count > 0;
        LibraryEmptyState.IsVisible = !hasLibraryGames;
        LibraryFilterEmptyText.IsVisible = hasLibraryGames && filtered.Count == 0;

        foreach (InstalledGameState game in filtered)
        {
            LibraryCardsWrap.Children.Add(BuildLibraryCard(game));
        }

        ApplyCardMetricsToWrap(LibraryCardsWrap);

        _savedPageFocus.TryGetValue(PageLibrary, out SavedPageFocus? savedPageFocus);
        string? savedCardId = savedPageFocus?.CardGameId;
        int savedCardIdx = savedPageFocus?.CardIndex ?? -1;
        bool hadNonToolbarFocus = _highlightedGamepadControl is null
            || _highlightedGamepadControl.Parent == LibraryCardsWrap
            || !IsControlInsideBrowseToolbar(_highlightedGamepadControl);
        bool shouldRestore = _activePage == PageLibrary
            && LibraryCardsWrap.Children.Count > 0
            && (hadCardFocus
                || (_gamepadNavActive
                    && hadNonToolbarFocus
                    && !IsAnyPromptOrTransferModalOpen()
                    && (_highlightedGamepadControl is null
                        || _highlightedGamepadControl.Parent != LibraryCardsWrap
                        || !ReferenceEquals(GetCurrentGamepadFocusedControl(), _highlightedGamepadControl))));
        if (shouldRestore)
        {
            string? targetId = prevCardId ?? savedCardId;
            Button? restored = !string.IsNullOrWhiteSpace(targetId)
                ? LibraryCardsWrap.Children.OfType<Button>().FirstOrDefault(b => string.Equals(b.Tag as string, targetId, StringComparison.OrdinalIgnoreCase))
                : null;
            int idxFallback = prevCardIdx >= 0 ? prevCardIdx : savedCardIdx;
            if (restored is null && idxFallback >= 0)
            {
                restored = LibraryCardsWrap.Children[Math.Clamp(idxFallback, 0, LibraryCardsWrap.Children.Count - 1)] as Button;
            }
            restored ??= LibraryCardsWrap.Children.OfType<Button>().FirstOrDefault();
            if (restored is not null)
            {
                SetGamepadFocus(restored, bringIntoView: false, activateVisual: _gamepadNavActive);
            }
        }
    }

    private Button BuildLibraryCard(InstalledGameState game)
    {
        string displayTitle = !string.IsNullOrWhiteSpace(game.Metadata?.DisplayTitle)
            ? game.Metadata!.DisplayTitle!
            : game.GameTitle;

        double halfGap = _cardGap / 2.0;
        var cardBtn = new Button
        {
            Classes = { "gameCardBtn" },
            Width = _cardWidth,
            Padding = new Thickness(0),
            Margin = new Thickness(halfGap),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            CornerRadius = new CornerRadius(10),
            Background = Brush.Parse("#141722"),
            BorderBrush = Brush.Parse(game.PendingConflictCount > 0 ? "#F97316" : "#262B3B"),
            BorderThickness = new Thickness(1.5),
            ClipToBounds = true,
            Tag = game.GameId
        };

        var rootStack = new StackPanel();

        // 2:3 Cover Poster Container
        var posterBox = new Border
        {
            Width = Math.Max(1.0, _cardWidth - CardBorderHorizontalPx),
            Height = _cardPosterHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = Brush.Parse("#181C28"),
            CornerRadius = new CornerRadius(8.5),
            ClipToBounds = true
        };

        var posterPanel = new Panel();

        Bitmap? coverBmp = TryLoadBitmap(game.CoverImagePath);
        if (coverBmp is not null)
        {
            posterPanel.Children.Add(BuildCenteredCoverLayer(coverBmp));
        }
        else
        {
            posterPanel.Children.Add(new TextBlock
            {
                Text = displayTitle,
                FontSize = 14,
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse("#64748B"),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(14),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        CatalogGameItem? catUpdate = FindCatalogMatch(game);
        bool hasUpdateBadge = catUpdate is not null && IsGameUpdateAvailable(game, catUpdate);
        if (hasUpdateBadge || game.PendingConflictCount > 0)
        {
            string badgeText = game.PendingConflictCount > 0
                ? "SAVE CONFLICT"
                : $"UPDATE {PortVersionService.FormatDisplay(catUpdate!.PortVersion)}";
            string bgHex = game.PendingConflictCount > 0 ? "#9A3412" : "#0E7490";
            string fgHex = game.PendingConflictCount > 0 ? "#FED7AA" : "#ECFEFF";
            posterPanel.Children.Add(new Border
            {
                Background = Brush.Parse(bgHex),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2),
                Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 9.5,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse(fgHex)
                }
            });
        }

        posterBox.Child = posterPanel;
        rootStack.Children.Add(posterBox);
        ToolTip.SetTip(cardBtn, displayTitle);

        cardBtn.Content = rootStack;
        cardBtn.Click += (_, _) => OpenGameDetail(game);
        return cardBtn;
    }

    private void OpenGameDetail(InstalledGameState game, string? scrollToSection = null)
    {
        if (IsBrowsePage(_activePage))
        {
            SaveBrowseCardFocus(_activePage, game.GameId);
        }
        CancelActiveCapture();
        _selectedCatalogItem = null;
        _selectedGame = game;
        DetailSavesPanel.IsVisible = true;
        DetailControlsPanel.IsVisible = true;
        PlayPrimaryBtn.IsEnabled = true;
        RenderDetailHeader(game);
        RenderDetailSections();
        SwitchPage(PageDetail);
        DetailView.Offset = Vector.Zero;

        if (!_headlessRender && !_runningSelfTest && IsDevMode)
        {
            if (IsWiredMode || _catalogViaReversePush)
            {
                EnqueuePendingRequest("refresh_catalog");
            }
            _ = LoadCatalogAsync(forceRefresh: true);
        }

        string section = (scrollToSection ?? "").Trim().ToLowerInvariant();
        if (section is "saves" or "controls")
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_activePage != PageDetail || !ReferenceEquals(_selectedGame, game)) return;
                if (section == "saves")
                    DetailSavesPanel.BringIntoView();
                else if (section == "controls")
                    DetailControlsPanel.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
    }

    private void OpenCatalogGameDetail(CatalogGameItem item)
    {
        if (IsBrowsePage(_activePage))
        {
            SaveBrowseCardFocus(_activePage, item.GameId);
        }
        CancelActiveCapture();
        _selectedGame = null;
        _selectedCatalogItem = item;
        _selectedGameCatalogUpdate = null;

        bool isGitHubRepoOnly = string.Equals(item.SourceKind, "GitHub", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(item.ReleaseDownloadApiUrl);
        bool canDownloadFromBuild = !isGitHubRepoOnly || CanReachAnyBuildPeer();

        string verDisplay = isGitHubRepoOnly
            ? "Source Repo (no release binary uploaded)"
            : $"Latest Release {PortVersionService.FormatDisplay(item.PortVersion)}";

        DetailTitleText.Text = item.DisplayTitle;
        DetailPlatformText.Text = string.IsNullOrWhiteSpace(item.Platform) ? "PORT" : item.Platform.ToUpperInvariant();
        DetailVersionText.Text = verDisplay;
        DetailVersionText.Foreground = Brush.Parse("#CBD5E1");

        UpdateGameBtn.IsVisible = false;
        PlayPrimaryBtn.Content = canDownloadFromBuild ? "Download" : "No Release Yet";
        PlayPrimaryBtn.IsEnabled = canDownloadFromBuild;

        string? coverPath = _storage.GetArtworkPath(item.GameId, "cover");
        Bitmap? coverBmp = TryLoadBitmap(coverPath);
        DetailCoverImage.Source = coverBmp;
        DetailCoverImage.IsVisible = coverBmp is not null;
        DetailCoverFallbackText.IsVisible = coverBmp is null;
        DetailCoverFallbackText.Text = item.DisplayTitle;

        string? heroPath = _storage.GetArtworkPath(item.GameId, "hero") ?? coverPath;
        Bitmap? heroBmp = TryLoadBitmap(heroPath);
        DetailHeroBgImage.Source = heroBmp;
        DetailHeroBgImage.IsVisible = heroBmp is not null;

        GameMetadataPayload? meta = item.Metadata ?? _storage.LoadGameMetadata(item.GameId);
        InfoDeveloperText.Text = !string.IsNullOrWhiteSpace(meta?.Developer) ? meta.Developer : "—";
        InfoPublisherText.Text = !string.IsNullOrWhiteSpace(meta?.Publisher) ? meta.Publisher : "—";
        string rel = !string.IsNullOrWhiteSpace(meta?.ReleaseDate)
            ? meta!.ReleaseDate!
            : (!string.IsNullOrWhiteSpace(meta?.ReleaseYear) ? meta!.ReleaseYear! : "—");
        InfoReleaseText.Text = rel;
        InfoGenreText.Text = !string.IsNullOrWhiteSpace(meta?.Genre) ? meta.Genre : "—";
        InfoPlatformRomText.Text = !string.IsNullOrWhiteSpace(meta?.PlatformLabel)
            ? meta.PlatformLabel!
            : (string.IsNullOrWhiteSpace(item.Platform) ? "PC" : item.Platform.ToUpperInvariant());
        InfoModsText.Text = "Available after download";
        InfoSummaryText.Text = !string.IsNullOrWhiteSpace(meta?.Summary)
            ? meta.Summary
            : "Click Download to install the latest release of this Golem PC port.";
        bool hasNotes = !string.IsNullOrWhiteSpace(meta?.Notes);
        InfoNotesSection.IsVisible = hasNotes;
        if (hasNotes)
        {
            InfoNotesText.Text = meta!.Notes!;
        }

        _pairedRomByGameId.TryGetValue(item.GameId, out RomPairingResult? pairedRom);
        var syntheticForRom = new InstalledGameState
        {
            GameId = item.GameId,
            GameTitle = item.DisplayTitle,
            Platform = item.Platform,
            RomFileName = item.RomFileName,
            ResolvedRomPath = pairedRom?.Rom.FullPath
        };
        RenderDetailYouBring(syntheticForRom);

        DetailInfoPanel.IsVisible = true;
        DetailSavesPanel.IsVisible = false;
        DetailControlsPanel.IsVisible = false;
        DetailDevPanel.IsVisible = false;

        SwitchPage(PageDetail);
        DetailView.Offset = Vector.Zero;
    }

    private void RefreshDetailPageAfterInstall(string gameId)
    {
        if (_activePage != PageDetail) return;
        InstalledGameState? installed = _games.FirstOrDefault(g => string.Equals(g.GameId, gameId, StringComparison.OrdinalIgnoreCase));
        if (installed is null) return;

        _selectedCatalogItem = null;
        _selectedGame = installed;
        DetailSavesPanel.IsVisible = true;
        DetailControlsPanel.IsVisible = true;
        PlayPrimaryBtn.IsEnabled = true;
        RenderDetailHeader(installed);
        RenderDetailSections();
    }

    private void RefreshActiveDetailHeader()
    {
        if (_activePage != PageDetail || _selectedGame is null) return;
        InstalledGameState? fresh = _games.FirstOrDefault(g => string.Equals(g.GameId, _selectedGame.GameId, StringComparison.OrdinalIgnoreCase));
        if (fresh is not null)
        {
            _selectedGame = fresh;
        }
        RenderDetailHeader(_selectedGame);
    }

    private void RenderDetailHeader(InstalledGameState game)
    {
        string displayTitle = !string.IsNullOrWhiteSpace(game.Metadata?.DisplayTitle)
            ? game.Metadata!.DisplayTitle!
            : game.GameTitle;

        string verDisplay = PortVersionService.FormatDisplay(!string.IsNullOrWhiteSpace(game.PortVersion) ? game.PortVersion : game.ActiveVersion);
        DetailTitleText.Text = displayTitle;
        DetailPlatformText.Text = string.IsNullOrWhiteSpace(game.Platform) ? "PORT" : game.Platform.ToUpperInvariant();

        CatalogGameItem? catMatch = FindCatalogMatch(game);
        bool canUpdateGame = catMatch is not null && IsGameUpdateAvailable(game, catMatch);
        _selectedGameCatalogUpdate = canUpdateGame ? catMatch : null;
        UpdateGameBtn.IsVisible = true;
        if (canUpdateGame && catMatch is not null)
        {
            string nextVer = PortVersionService.FormatDisplay(catMatch.PortVersion);
            DetailVersionText.Text = $"Version {verDisplay}  ·  {nextVer} available";
            DetailVersionText.Foreground = Brush.Parse("#67E8F9");
            if (!_checkingSelectedGameUpdate)
            {
                UpdateGameBtn.Content = $"Update to {nextVer}";
                UpdateGameBtn.Background = Brush.Parse("#0E7490");
                UpdateGameBtn.BorderBrush = Brush.Parse("#06B6D4");
                UpdateGameBtn.Foreground = Brush.Parse("#ECFEFF");
            }
        }
        else
        {
            DetailVersionText.Text = $"Version {verDisplay}";
            DetailVersionText.Foreground = Brush.Parse("#CBD5E1");
            if (!_checkingSelectedGameUpdate)
            {
                UpdateGameBtn.Content = "Check for Updates";
                UpdateGameBtn.Background = Brush.Parse("#1E2436");
                UpdateGameBtn.BorderBrush = Brush.Parse("#3B4563");
                UpdateGameBtn.Foreground = Brush.Parse("#F8FAFC");
            }
        }

        Bitmap? coverBmp = TryLoadBitmap(game.CoverImagePath);
        DetailCoverImage.Source = coverBmp;
        DetailCoverImage.IsVisible = coverBmp is not null;
        DetailCoverFallbackText.IsVisible = coverBmp is null;
        DetailCoverFallbackText.Text = displayTitle;

        Bitmap? heroBmp = TryLoadBitmap(game.HeroImagePath) ?? coverBmp;
        DetailHeroBgImage.Source = heroBmp;
        DetailHeroBgImage.IsVisible = heroBmp is not null;

        PlayPrimaryBtn.Content = "Play";

        UpdateDevModeUi();
    }

    private void RenderDetailSections(bool includeControls = true)
    {
        if (_selectedGame is null) return;
        RenderDetailInfo();
        RenderDetailSaves();
        if (includeControls && _capturingEntry is null)
        {
            RenderDetailControls();
        }
    }

    private void RenderDetailInfo()
    {
        if (_selectedGame is null) return;
        GameMetadataPayload? meta = _selectedGame.Metadata ?? _storage.LoadGameMetadata(_selectedGame.GameId);

        InfoDeveloperText.Text = !string.IsNullOrWhiteSpace(meta?.Developer) ? meta.Developer : "—";
        InfoPublisherText.Text = !string.IsNullOrWhiteSpace(meta?.Publisher) ? meta.Publisher : "—";

        string rel = !string.IsNullOrWhiteSpace(meta?.ReleaseDate)
            ? meta!.ReleaseDate!
            : (!string.IsNullOrWhiteSpace(meta?.ReleaseYear) ? meta!.ReleaseYear! : "—");
        InfoReleaseText.Text = rel;
        InfoGenreText.Text = !string.IsNullOrWhiteSpace(meta?.Genre) ? meta.Genre : "—";

        string platLabel = !string.IsNullOrWhiteSpace(meta?.PlatformLabel)
            ? meta.PlatformLabel!
            : _selectedGame.Platform.ToUpperInvariant();
        InfoPlatformRomText.Text = platLabel;

        RenderDetailYouBring(_selectedGame);

        InfoModsText.Text = _selectedGame.ModCount > 0
            ? $"{_selectedGame.ModCount} mod(s): {string.Join(", ", _selectedGame.ModFolders)}"
            : "None";

        InfoSummaryText.Text = !string.IsNullOrWhiteSpace(meta?.Summary)
            ? meta.Summary
            : "No summary provided by Kiln yet.";

        bool hasNotes = !string.IsNullOrWhiteSpace(meta?.Notes);
        InfoNotesSection.IsVisible = hasNotes;
        if (hasNotes)
        {
            InfoNotesText.Text = meta!.Notes!;
        }
    }

    private void RenderDetailYouBring(InstalledGameState game)
    {
        if (InfoYouBringCard is null) return;

        string platform = (game.Platform ?? "").Trim().ToLowerInvariant();
        CatalogGameItem? catMatch = FindCatalogMatch(game);
        string? expectedRomFileName = !string.IsNullOrWhiteSpace(game.RomFileName)
            ? game.RomFileName
            : (!string.IsNullOrWhiteSpace(game.Manifest?.RomFileName)
                ? game.Manifest!.RomFileName
                : catMatch?.RomFileName);

        bool requiresRom = !string.Equals(platform, "pc", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(expectedRomFileName);

        _pairedRomByGameId.TryGetValue(game.GameId, out RomPairingResult? paired);
        string? matchedPath = !string.IsNullOrWhiteSpace(game.ResolvedRomPath)
            ? game.ResolvedRomPath
            : paired?.Rom.FullPath;
        bool isReady = !string.IsNullOrWhiteSpace(matchedPath);

        if (!requiresRom)
        {
            InfoYouBringStatusText.Text = "NONE NEEDED";
            InfoYouBringStatusText.Foreground = Brush.Parse("#86EFAC");
            InfoYouBringStatusBadge.Background = Brush.Parse("#132A1F");
            InfoYouBringStatusBadge.BorderBrush = Brush.Parse("#16A34A");
            InfoYouBringPrimaryText.Text = "No retail ROM or disc image required.";
            InfoYouBringDetailText.Text = "This is a native PC port — ready to launch straight from Golem.";
            InfoYouBringActionsPanel.IsVisible = false;
            return;
        }

        InfoYouBringPrimaryText.Text = BuildYouBringRequirementText(platform, game.GameId, expectedRomFileName);
        InfoYouBringActionsPanel.IsVisible = true;
        InfoYouBringOpenRomsBtn.IsVisible = true;

        if (isReady)
        {
            InfoYouBringStatusText.Text = "READY";
            InfoYouBringStatusText.Foreground = Brush.Parse("#86EFAC");
            InfoYouBringStatusBadge.Background = Brush.Parse("#132A1F");
            InfoYouBringStatusBadge.BorderBrush = Brush.Parse("#16A34A");

            string matchedName = Path.GetFileName(matchedPath!);
            string reasonSuffix = paired is not null && !string.IsNullOrWhiteSpace(paired.MatchReason)
                ? $" ({paired.MatchReason})"
                : "";
            InfoYouBringDetailText.Text = $"Matched in ROMs folder: {matchedName}{reasonSuffix}. Read-only — nothing is copied or extracted.";

            InfoYouBringRescanBtn.IsVisible = false;
            InfoYouBringOpenRomsBtn.Classes.Set("primaryPillBtn", false);
            InfoYouBringOpenRomsBtn.Classes.Set("secondaryPillBtn", true);
        }
        else
        {
            InfoYouBringStatusText.Text = "NEEDED";
            InfoYouBringStatusText.Foreground = Brush.Parse("#FCD34D");
            InfoYouBringStatusBadge.Background = Brush.Parse("#2A1E0E");
            InfoYouBringStatusBadge.BorderBrush = Brush.Parse("#D97706");

            string romsHint = Path.Combine("GolemData", "ROMs") + Path.DirectorySeparatorChar;
            InfoYouBringDetailText.Text = $"Drop your legally owned copy into {romsHint} — Golem appraises it read-only and pairs it automatically (nothing is dumped or extracted).";

            InfoYouBringRescanBtn.IsVisible = true;
            InfoYouBringOpenRomsBtn.Classes.Set("secondaryPillBtn", false);
            InfoYouBringOpenRomsBtn.Classes.Set("primaryPillBtn", true);
        }
    }

    private static string BuildYouBringRequirementText(string platform, string gameId, string? expectedRomFileName)
    {
        var (n64Prefixes, discSerials) = RomAppraisalService.GetKnownIdentifiersForGame(gameId);

        string baseText = platform switch
        {
            "n64" => "Your retail Nintendo 64 ROM (.z64, .v64, or .n64)",
            "ps1" => "Your retail PlayStation 1 disc image (.cue/.bin, .chd, .iso, or .img)",
            "ps2" => "Your retail PlayStation 2 disc image (.iso or .chd)",
            "pc" => !string.IsNullOrWhiteSpace(expectedRomFileName)
                ? $"Your retail file: {Path.GetFileName(expectedRomFileName)}"
                : "Your retail PC game files",
            _ => "Your retail game ROM or disc image"
        };

        var parts = new List<string> { baseText };
        if (string.Equals(platform, "n64", StringComparison.OrdinalIgnoreCase) && n64Prefixes.Count > 0)
        {
            parts.Add($"Cart ID {string.Join("/", n64Prefixes.Select(p => p + "*"))}");
        }
        else if (platform is "ps1" or "ps2" && discSerials.Count > 0)
        {
            parts.Add($"Serials: {string.Join(", ", discSerials)}");
        }

        if (!string.Equals(platform, "pc", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(expectedRomFileName))
        {
            parts.Add($"Expected: {Path.GetFileName(expectedRomFileName)}");
        }

        return string.Join(" · ", parts);
    }

    private void RenderDetailControls()
    {
        ControlsRowsStack.Children.Clear();
        if (_selectedGame is null) return;

        _controlsConfig = _storage.LoadOrCreateControls(
            _selectedGame.GameId,
            _selectedGame.Platform,
            _selectedGame.GameTitle,
            _selectedGame.Manifest?.DefaultControls);

        if (_controlsConfig.Bindings.Count == 0)
        {
            ControlsRowsStack.Children.Add(new TextBlock
            {
                Text = "No action controls defined for this game yet.",
                FontSize = 12,
                Foreground = Brush.Parse("#64748B"),
                Margin = new Thickness(4, 6)
            });
            return;
        }

        foreach (ControlBindingEntry entry in _controlsConfig.Bindings)
        {
            var rowBorder = new Border
            {
                Background = Brush.Parse("#131620"),
                BorderBrush = Brush.Parse("#222634"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(12, 6)
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,190,190") };

            var nameText = new TextBlock
            {
                Text = entry.DisplayName,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse("#F8FAFC"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(nameText, 0);
            grid.Children.Add(nameText);

            bool capturingKbm = ReferenceEquals(_capturingEntry, entry) && !_capturingIsController;
            var kbmBtn = new Button
            {
                Classes = { "bindingBtn" },
                Margin = new Thickness(8, 0, 0, 0),
                Content = capturingKbm
                    ? BuildCapturingLabel(_captureSecondsRemaining)
                    : XboxGlyphBuilder.BuildKbmBadge(entry.KbmBinding)
            };
            if (capturingKbm) kbmBtn.Classes.Add("capturing");
            ToolTip.SetTip(kbmBtn, "Click to bind key or mouse");
            kbmBtn.Click += (_, _) =>
            {
                if (ReferenceEquals(_capturingEntry, entry) && !_capturingIsController)
                {
                    CancelActiveCapture();
                    return;
                }
                if (_capturingEntry is not null)
                {
                    CancelActiveCapture();
                }
                BeginCaptureBinding(entry, isController: false, kbmBtn);
            };
            Grid.SetColumn(kbmBtn, 1);
            grid.Children.Add(kbmBtn);

            bool capturingCtrl = ReferenceEquals(_capturingEntry, entry) && _capturingIsController;
            var ctrlBtn = new Button
            {
                Classes = { "bindingBtn" },
                Margin = new Thickness(8, 0, 0, 0),
                Content = capturingCtrl
                    ? BuildCapturingLabel(_captureSecondsRemaining)
                    : XboxGlyphBuilder.BuildControllerBadge(
                        entry.ControllerBinding,
                        _gamepad?.ActiveGlyphStyle ?? ControllerGlyphStyle.Xbox)
            };
            if (capturingCtrl) ctrlBtn.Classes.Add("capturing");
            ToolTip.SetTip(ctrlBtn, "Click to bind controller input");
            ctrlBtn.Click += (_, _) =>
            {
                if (ReferenceEquals(_capturingEntry, entry) && _capturingIsController)
                {
                    CancelActiveCapture();
                    return;
                }
                if (_capturingEntry is not null)
                {
                    CancelActiveCapture();
                }
                BeginCaptureBinding(entry, isController: true, ctrlBtn);
            };
            Grid.SetColumn(ctrlBtn, 2);
            grid.Children.Add(ctrlBtn);

            rowBorder.Child = grid;
            ControlsRowsStack.Children.Add(rowBorder);
        }
    }

    private static TextBlock BuildCapturingLabel(int secondsRemaining) => new()
    {
        Text = $"... {Math.Max(1, secondsRemaining)}s",
        FontSize = 12.5,
        FontWeight = FontWeight.Bold,
        Foreground = Brush.Parse("#93C5FD"),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };

    private void BeginCaptureBinding(ControlBindingEntry entry, bool isController, Button btn)
    {
        if (_capturingEntry is not null) return;

        _capturingEntry = entry;
        _capturingIsController = isController;
        _capturingButton = btn;
        _captureReadyForPointer = false;
        _captureSecondsRemaining = 5;

        if (!btn.Classes.Contains("capturing"))
        {
            btn.Classes.Add("capturing");
        }
        btn.Content = BuildCapturingLabel(_captureSecondsRemaining);

        _captureCountdownTimer.Stop();
        _captureCountdownTimer.Start();

        if (isController)
        {
            if (_gamepad is not null)
            {
                _gamepad.Pause();
                _pausedGamepadForCapture = true;
            }
            _controllerCaptureCts?.Cancel();
            _controllerCaptureCts?.Dispose();
            _controllerCaptureCts = new CancellationTokenSource();
            _ = RunControllerCaptureAsync(_controllerCaptureCts.Token);
        }
        else
        {
            if (!_kbmCaptureHandlersAttached)
            {
                AddHandler(InputElement.KeyDownEvent, OnCaptureKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
                AddHandler(InputElement.PointerPressedEvent, OnCapturePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
                AddHandler(InputElement.PointerWheelChangedEvent, OnCapturePointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
                _kbmCaptureHandlersAttached = true;
            }
            Dispatcher.UIThread.Post(() => _captureReadyForPointer = true, DispatcherPriority.Input);
        }
    }

    private void OnCaptureCountdownTick(object? sender, EventArgs e)
    {
        if (_capturingEntry is null)
        {
            _captureCountdownTimer.Stop();
            return;
        }

        _captureSecondsRemaining--;
        if (_captureSecondsRemaining <= 0)
        {
            CancelActiveCapture();
            return;
        }

        if (_capturingButton is not null)
        {
            _capturingButton.Content = BuildCapturingLabel(_captureSecondsRemaining);
        }
    }

    private async Task RunControllerCaptureAsync(CancellationToken ct)
    {
        string? matched = await GamepadInputService.CaptureNextBindingAsync(ct);
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(matched))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!ct.IsCancellationRequested && _capturingEntry is not null && _capturingIsController)
            {
                CommitCapturedBinding(matched);
            }
        });
    }

    private void OnCaptureKeyDown(object? sender, KeyEventArgs e)
    {
        if (_capturingEntry is null || _capturingIsController) return;
        string? mapped = MapAvaloniaKeyToBinding(e.Key);
        if (mapped is null) return;
        e.Handled = true;
        CommitCapturedBinding(mapped);
    }

    private void OnCapturePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_capturingEntry is null || _capturingIsController || !_captureReadyForPointer) return;
        string? mapped = e.GetCurrentPoint(null).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => "Mouse Left",
            PointerUpdateKind.RightButtonPressed => "Mouse Right",
            PointerUpdateKind.MiddleButtonPressed => "Mouse Middle",
            PointerUpdateKind.XButton1Pressed => "Mouse 4",
            PointerUpdateKind.XButton2Pressed => "Mouse 5",
            _ => null
        };
        if (mapped is null) return;
        e.Handled = true;
        CommitCapturedBinding(mapped);
    }

    private void OnCapturePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_capturingEntry is null || _capturingIsController || !_captureReadyForPointer) return;
        if (Math.Abs(e.Delta.Y) < 0.05) return;
        e.Handled = true;
        CommitCapturedBinding(e.Delta.Y > 0 ? "Scroll Up" : "Scroll Down");
    }

    private void CommitCapturedBinding(string boundValue)
    {
        if (_capturingEntry is null) return;
        ControlBindingEntry entry = _capturingEntry;
        bool isController = _capturingIsController;

        if (isController)
        {
            entry.ControllerBinding = boundValue;
            entry.DefaultController = boundValue;
        }
        else
        {
            entry.KbmBinding = boundValue;
            entry.DefaultKbm = boundValue;
        }

        if (_controlsConfig is not null)
        {
            _controlsConfig.Customized = true;
            _storage.SaveControls(_controlsConfig);
            SetStatus($"Saved {entry.DisplayName} ({(isController ? "Controller" : "KB/Mouse")} → {boundValue}) into settings.json.");
        }

        StopCaptureOnly();
        RenderDetailControls();
    }

    private void CancelActiveCapture()
    {
        if (_capturingEntry is null) return;
        StopCaptureOnly();
        if (_activePage == PageDetail && _selectedGame is not null)
        {
            RenderDetailControls();
        }
    }

    private void StopCaptureOnly()
    {
        _captureCountdownTimer.Stop();

        if (_controllerCaptureCts is not null)
        {
            try { _controllerCaptureCts.Cancel(); } catch { }
            _controllerCaptureCts.Dispose();
            _controllerCaptureCts = null;
        }

        if (_kbmCaptureHandlersAttached)
        {
            RemoveHandler(InputElement.KeyDownEvent, OnCaptureKeyDown);
            RemoveHandler(InputElement.PointerPressedEvent, OnCapturePointerPressed);
            RemoveHandler(InputElement.PointerWheelChangedEvent, OnCapturePointerWheelChanged);
            _kbmCaptureHandlersAttached = false;
        }

        if (_pausedGamepadForCapture)
        {
            _gamepad?.Resume();
            _pausedGamepadForCapture = false;
        }

        if (_capturingButton is not null)
        {
            _capturingButton.Classes.Remove("capturing");
        }

        _capturingEntry = null;
        _capturingButton = null;
        _captureReadyForPointer = false;
        _captureSecondsRemaining = 0;
    }

    private static string? MapAvaloniaKeyToBinding(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            return ((char)('A' + (key - Key.A))).ToString();
        }
        if (key is >= Key.D0 and <= Key.D9)
        {
            return ((char)('0' + (key - Key.D0))).ToString();
        }
        if (key is >= Key.F1 and <= Key.F12)
        {
            return $"F{(int)(key - Key.F1) + 1}";
        }
        return key switch
        {
            Key.Space => "Space",
            Key.LeftShift => "Left Shift",
            Key.RightShift => "Right Shift",
            Key.LeftCtrl => "Left Ctrl",
            Key.RightCtrl => "Right Ctrl",
            Key.LeftAlt => "Left Alt",
            Key.RightAlt => "Right Alt",
            Key.Tab => "Tab",
            Key.Enter or Key.Return => "Enter",
            Key.Escape => "Escape",
            Key.Back => "Backspace",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            _ => null
        };
    }

    private void RenderDetailSaves()
    {
        DetailConflictsStack.Children.Clear();
        SavesRowsStack.Children.Clear();
        if (_selectedGame is null) return;

        List<SaveConflictRecord> conflicts = SaveStagingManager.ListPendingConflicts(_storage.GetGameStagingDir(_selectedGame.GameId));
        if (HasActiveDevPcConnection)
        {
            bool primary = IsPrimaryHandheld;
            SavesRowsStack.Children.Add(new Border
            {
                Background = Brush.Parse(primary ? "#261B07" : "#151822"),
                BorderBrush = Brush.Parse(primary ? "#CA8A04" : "#272A35"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(12, 8),
                Margin = new Thickness(0, 0, 0, 4),
                Child = new TextBlock
                {
                    Text = primary
                        ? "★ Primary Device — saves auto-sync with Kiln before launch & after exit."
                        : "Beta / Secondary Device — saves stay local unless manually sent (Mark as Primary in Kiln to auto-sync).",
                    FontSize = 12,
                    FontWeight = primary ? FontWeight.SemiBold : FontWeight.Normal,
                    Foreground = Brush.Parse(primary ? "#FEF08A" : "#94A3B8"),
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }
        foreach (SaveConflictRecord c in conflicts)
        {
            var card = new Border
            {
                Background = Brush.Parse("#2B1A12"),
                BorderBrush = Brush.Parse("#F97316"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14)
            };
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(new TextBlock
            {
                Text = $"Save Conflict Held in saves_staging/ (From {c.SourceDevice})",
                FontSize = 13.5,
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse("#FED7AA")
            });
            stack.Children.Add(new TextBlock
            {
                Text = c.Summary,
                FontSize = 12,
                Foreground = Brush.Parse("#FDBA74"),
                TextWrapping = TextWrapping.Wrap
            });

            var btnRow = new WrapPanel { Orientation = Orientation.Horizontal };
            var keepBtn = new Button { Classes = { "secondaryActionBtn" }, Content = "Keep Local", Margin = new Thickness(0, 2, 8, 0) };
            var useBtn = new Button { Classes = { "primaryActionBtn" }, Content = "Use Incoming (Golem)", Margin = new Thickness(0, 2, 8, 0) };
            var bothBtn = new Button { Classes = { "secondaryActionBtn" }, Content = "Keep Both", Margin = new Thickness(0, 2, 0, 0) };

            string gameId = _selectedGame.GameId;
            keepBtn.Click += (_, _) => ResolveConflict(gameId, c, SaveConflictResolution.KeepLocal);
            useBtn.Click += (_, _) => ResolveConflict(gameId, c, SaveConflictResolution.UseIncoming);
            bothBtn.Click += (_, _) => ResolveConflict(gameId, c, SaveConflictResolution.KeepBoth);

            btnRow.Children.Add(keepBtn);
            btnRow.Children.Add(useBtn);
            btnRow.Children.Add(bothBtn);
            stack.Children.Add(btnRow);
            card.Child = stack;
            DetailConflictsStack.Children.Add(card);
        }

        List<SaveFileViewItem> saves = _storage.GetSaveEntriesWithOrigin(_selectedGame.GameId);
        if (saves.Count == 0)
        {
            SavesRowsStack.Children.Add(new TextBlock
            {
                Text = "No memcard saves yet for this game.",
                FontSize = 13,
                Foreground = Brush.Parse("#64748B"),
                Margin = new Thickness(6)
            });
            return;
        }

        foreach (SaveFileViewItem s in saves)
        {
            bool fromGolem = string.Equals(s.Origin, "Golem", StringComparison.OrdinalIgnoreCase);
            var row = new Border
            {
                Background = Brush.Parse("#151822"),
                BorderBrush = Brush.Parse("#242838"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(14, 9)
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,180,90,130") };
            var nameTb = new TextBlock
            {
                Text = s.RelativePath,
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse("#F8FAFC"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(nameTb, 0);
            grid.Children.Add(nameTb);

            var timeTb = new TextBlock
            {
                Text = s.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                FontSize = 12,
                Foreground = Brush.Parse("#CBD5E1"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(timeTb, 1);
            grid.Children.Add(timeTb);

            var sizeTb = new TextBlock
            {
                Text = SyncPathHelper.FormatBytes(s.SizeBytes),
                FontSize = 12,
                Foreground = Brush.Parse("#94A3B8"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(sizeTb, 2);
            grid.Children.Add(sizeTb);

            var originPill = new Border
            {
                Background = Brush.Parse(fromGolem ? "#172554" : "#064E3B"),
                BorderBrush = Brush.Parse(fromGolem ? "#3B82F6" : "#10B981"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(10, 2),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = s.Origin,
                    FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse(fromGolem ? "#93C5FD" : "#6EE7B7")
                }
            };
            Grid.SetColumn(originPill, 3);
            grid.Children.Add(originPill);

            row.Child = grid;
            SavesRowsStack.Children.Add(row);
        }
    }

    private void ResolveConflict(string gameId, SaveConflictRecord c, SaveConflictResolution res)
    {
        SaveStagingManager.ResolveConflict(
            c.StagingDir,
            _storage.GetGameMemcardDir(gameId),
            _storage.GetGameBackupDir(gameId),
            res);
        if (res == SaveConflictResolution.UseIncoming)
        {
            _storage.MarkAllCurrentSavesOrigin(gameId, "Golem");
        }
        else if (res == SaveConflictResolution.KeepBoth)
        {
            _storage.ScanAndMarkLocalPlaySaves(gameId);
        }
        SetStatus($"Resolved save conflict ({res}).");
        RefreshLibrary();
    }

    private void ResetCatalogForConnectionChange(bool reloadCatalog = true)
    {
        try { _catalogLoadCts?.Cancel(); } catch { }
        try { _catalogLoadCts?.Dispose(); } catch { }
        _catalogLoadCts = null;
        _activeCatalogTask = null;

        _catalog.Clear();
        _pendingGameUpdates.Clear();
        _selectedGameCatalogUpdate = null;
        _lastWorkingBuildTarget = null;
        _catalogViaReversePush = false;
        _isPrimaryFromPush = null;
        _catalogStatusError = null;
        _catalogNeedsLink = false;
        _catalogLoadedOnce = false;

        RenderLibraryCards();
        if (_activePage == PageDetail && _selectedGame is not null)
        {
            RenderDetailHeader(_selectedGame);
        }
        RenderDownloadsCards();

        if (reloadCatalog && !_headlessRender && !_runningSelfTest && !_shuttingDown)
        {
            _ = LoadCatalogAsync(forceRefresh: true);
        }
    }

    private Task<bool> LoadCatalogAsync(bool forceRefresh = false)
    {
        if (_headlessRender || _shuttingDown) return Task.FromResult(false);
        if (!forceRefresh && _activeCatalogTask is { IsCompleted: false } existing)
        {
            return existing;
        }
        if (forceRefresh)
        {
            try { _catalogLoadCts?.Cancel(); } catch { }
            try { _catalogLoadCts?.Dispose(); } catch { }
            _catalogLoadCts = null;
        }
        var cts = new CancellationTokenSource();
        _catalogLoadCts = cts;
        Task<bool> t = LoadCatalogCoreAsync(cts.Token);
        _activeCatalogTask = t;
        return t;
    }

    private async Task<bool> LoadCatalogCoreAsync(CancellationToken ct)
    {
        try
        {
            bool devMode = IsDevMode;
            bool wiredMode = IsWiredMode;
            const string org = GitHubCatalogService.DefaultOrg;

            SetStatus(devMode
                ? (wiredMode
                    ? $"Syncing Golem catalog ({org} + USB-to-Ethernet PC)..."
                    : $"Syncing Golem catalog ({org} + Wireless LAN PC)...")
                : $"Syncing default Golem catalog (github.com/orgs/{org})...");

            Task<(List<CatalogGameItem> Items, string? Note)> ghTask =
                _gitHubCatalog.FetchOrgCatalogAsync(org, ct);

            List<(string Host, int Port, string Label)> candidates = devMode ? ResolveBuildCandidates() : [];
            List<CatalogGameItem>? lanFetched = null;
            (string Host, int Port, string Label) workingTarget = ("", 0, "");
            var attemptErrors = new List<string>();
            bool sawUnauthorized = false;

            if (candidates.Count > 0)
            {
                var candResults = await Task.WhenAll(candidates.Select(async cand =>
                {
                    try
                    {
                        using var directCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        directCts.CancelAfter(TimeSpan.FromMilliseconds(5000));
                        List<CatalogGameItem> items = await _client.GetBuildCatalogAsync(cand.Host, cand.Port, directCts.Token);
                        return (Cand: cand, Items: (List<CatalogGameItem>?)items, Unauthorized: false, Err: (string?)null);
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized
                        || ex.Message.Contains("401", StringComparison.OrdinalIgnoreCase)
                        || ex.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
                    {
                        return (Cand: cand, Items: (List<CatalogGameItem>?)null, Unauthorized: true, Err: (string?)null);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return (Cand: cand, Items: (List<CatalogGameItem>?)null, Unauthorized: false, Err: (string?)null);
                    }
                    catch (OperationCanceledException)
                    {
                        return (Cand: cand, Items: (List<CatalogGameItem>?)null, Unauthorized: false, Err: $"{cand.Host}:{cand.Port} (timed out)");
                    }
                    catch (Exception ex)
                    {
                        return (Cand: cand, Items: (List<CatalogGameItem>?)null, Unauthorized: false, Err: $"{cand.Host}:{cand.Port} ({ShortCatalogError(ex)})");
                    }
                }));

                if (_shuttingDown || ct.IsCancellationRequested) return false;

                foreach (var res in candResults)
                {
                    if (res.Items is not null)
                    {
                        lanFetched = res.Items;
                        workingTarget = res.Cand;
                        break;
                    }
                    if (res.Unauthorized) sawUnauthorized = true;
                    if (!string.IsNullOrWhiteSpace(res.Err)) attemptErrors.Add(res.Err);
                }
            }

            // Render local LAN/Wired catalog immediately without waiting for GitHub API
            bool artStartedForLan = false;
            if (lanFetched is not null)
            {
                if (IsLatchedToBuild
                    && !LanDiscoveryService.IsLinkLocalIpv4(workingTarget.Host)
                    && (!string.Equals(_storage.Settings.PairedBuildHost, workingTarget.Host, StringComparison.OrdinalIgnoreCase)
                        || _storage.Settings.PairedBuildPort != workingTarget.Port))
                {
                    _storage.Settings.PairedBuildHost = workingTarget.Host;
                    _storage.Settings.PairedBuildPort = workingTarget.Port;
                    _storage.SaveSettings(_storage.Settings);
                }

                _lastWorkingBuildTarget = workingTarget;
                _catalog = MergeCatalogItems(_defaultGitHubCatalog, lanFetched);
                _catalogNeedsLink = false;
                _catalogStatusError = null;
                _catalogLoadedOnce = true;
                _catalogViaReversePush = false;

                foreach (CatalogGameItem item in _catalog)
                {
                    if (item.Metadata is not null)
                    {
                        _storage.SaveGameMetadata(item.GameId, item.Metadata);
                    }
                }

                SetStatus($"Catalog ready ({_catalog.Count} available from {workingTarget.Label}).");
                UpdateLanStatusBadge();
                RenderLibraryCards();
                RefreshActiveDetailHeader();
                RenderDownloadsCards();
                _ = ReappraiseRomsAsync();
                artStartedForLan = true;
                _ = FetchMissingArtworkAsync(workingTarget, _catalog.ToList());
            }

            var (ghItems, ghNote) = await ghTask;
            if (_shuttingDown || ct.IsCancellationRequested) return false;

            _defaultGitHubCatalog = ghItems.ToList();

            bool usedReversePushFallback = false;
            if (devMode && lanFetched is null && !sawUnauthorized && _catalogViaReversePush && HasActiveDevPcConnection && _catalog.Count > 0)
            {
                lanFetched = _catalog.Where(c => !string.Equals(c.SourceKind, "GitHub", StringComparison.OrdinalIgnoreCase)).ToList();
                usedReversePushFallback = lanFetched.Count > 0;
            }

            List<CatalogGameItem> merged = MergeCatalogItems(ghItems, lanFetched);

            if (merged.Count == 0)
            {
                _catalog.Clear();
                _pendingGameUpdates.Clear();
                _selectedGameCatalogUpdate = null;
                _lastWorkingBuildTarget = null;
                _catalogViaReversePush = false;
                _catalogLoadedOnce = true;
                _catalogNeedsLink = devMode && !HasActiveDevPcConnection && (candidates.Count == 0 || sawUnauthorized);
                _catalogStatusError = !string.IsNullOrWhiteSpace(ghNote)
                    ? ghNote
                    : (attemptErrors.Count > 0 ? $"Tried {string.Join("; ", attemptErrors.Distinct(StringComparer.Ordinal))}" : null);

                string msg = devMode && !HasActiveDevPcConnection
                    ? (wiredMode
                        ? $"No public catalog repos in {org} — enable USB-to-Ethernet or check connection."
                        : $"No public catalog repos in {org} — link your PC wirelessly or check connection.")
                    : (_catalogStatusError ?? $"No catalog games available in {org}.");
                SetStatus(msg);
                RenderLibraryCards();
                if (_activePage == PageDetail && _selectedGame is not null)
                {
                    RenderDetailHeader(_selectedGame);
                }
                RenderDownloadsCards();
                return false;
            }

            if (usedReversePushFallback)
            {
                _lastWorkingBuildTarget ??= _wiredPushBuildTarget;
                _catalogViaReversePush = true;
            }
            else
            {
                _lastWorkingBuildTarget = lanFetched is not null ? workingTarget : null;
                _catalogViaReversePush = false;
            }
            _catalog = merged;
            _catalogNeedsLink = false;
            _catalogStatusError = null;
            _catalogLoadedOnce = true;

            foreach (CatalogGameItem item in _catalog)
            {
                if (item.Metadata is not null)
                {
                    _storage.SaveGameMetadata(item.GameId, item.Metadata);
                }
            }

            string ghSourceLabel = $"github.com/orgs/{org}";
            string sourceSummary = usedReversePushFallback
                ? $"{ghSourceLabel} + {(!string.IsNullOrWhiteSpace(_lastWorkingBuildTarget?.Label) ? _lastWorkingBuildTarget.Value.Label : "Kiln PC")}"
                : (lanFetched is not null
                    ? $"{ghSourceLabel} + {workingTarget.Label}"
                    : ghSourceLabel);
            SetStatus($"Catalog ready ({_catalog.Count} available from {sourceSummary}).");
            UpdateLanStatusBadge();
            RenderLibraryCards();
            RefreshActiveDetailHeader();
            RenderDownloadsCards();
            _ = ReappraiseRomsAsync();

            if (!usedReversePushFallback && lanFetched is not null && !artStartedForLan)
            {
                _ = FetchMissingArtworkAsync(workingTarget, _catalog.ToList());
            }
            _ = AutoScrapeMissingCatalogCoversAsync(_catalog.ToList());
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return false;
            _catalog.Clear();
            _pendingGameUpdates.Clear();
            _selectedGameCatalogUpdate = null;
            _lastWorkingBuildTarget = null;
            _catalogViaReversePush = false;
            _catalogLoadedOnce = true;
            _catalogStatusError = ex.Message;
            SetStatus("Connecting to catalog... Library games remain ready.");
            RenderLibraryCards();
            RenderDownloadsCards();
            return false;
        }
    }

    private static string CanonicalCatalogKey(CatalogGameItem c)
    {
        string plat = (c.Platform ?? "").Trim().ToLowerInvariant();
        string rawSlug = !string.IsNullOrWhiteSpace(c.GameKey)
            ? c.GameKey.Trim().ToLowerInvariant()
            : (!string.IsNullOrWhiteSpace(c.GameId)
                ? c.GameId.Trim().ToLowerInvariant()
                : SyncPathHelper.SlugifyGameId(c.DisplayTitle));

        if (!string.IsNullOrEmpty(plat) && rawSlug.StartsWith(plat + "-", StringComparison.OrdinalIgnoreCase))
        {
            rawSlug = rawSlug[(plat.Length + 1)..];
        }
        if (string.IsNullOrWhiteSpace(rawSlug))
        {
            rawSlug = SyncPathHelper.SlugifyGameId(c.DisplayTitle);
        }
        return $"{plat}:{rawSlug}";
    }

    private static string CanonicalInstalledKey(InstalledGameState g)
    {
        string plat = (g.Platform ?? "").Trim().ToLowerInvariant();
        string rawSlug = !string.IsNullOrWhiteSpace(g.GameId)
            ? g.GameId.Trim().ToLowerInvariant()
            : SyncPathHelper.SlugifyGameId(g.GameTitle);

        if (!string.IsNullOrEmpty(plat) && rawSlug.StartsWith(plat + "-", StringComparison.OrdinalIgnoreCase))
        {
            rawSlug = rawSlug[(plat.Length + 1)..];
        }
        if (string.IsNullOrWhiteSpace(rawSlug))
        {
            rawSlug = SyncPathHelper.SlugifyGameId(g.GameTitle);
        }
        return $"{plat}:{rawSlug}";
    }

    private CatalogGameItem? FindCatalogMatch(InstalledGameState game)
    {
        CatalogGameItem? exact = _catalog.FirstOrDefault(c => string.Equals(c.GameId, game.GameId, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        string targetKey = CanonicalInstalledKey(game);
        return _catalog.FirstOrDefault(c => string.Equals(CanonicalCatalogKey(c), targetKey, StringComparison.OrdinalIgnoreCase));
    }

    private static GameMetadataPayload? MergeCatalogMetadata(GameMetadataPayload? primary, GameMetadataPayload? fallback)
    {
        if (primary is null && fallback is null) return null;
        if (primary is null) return fallback;
        if (fallback is null) return primary;

        return new GameMetadataPayload
        {
            DisplayTitle = !string.IsNullOrWhiteSpace(primary.DisplayTitle) ? primary.DisplayTitle : fallback.DisplayTitle,
            PlatformLabel = !string.IsNullOrWhiteSpace(primary.PlatformLabel) ? primary.PlatformLabel : fallback.PlatformLabel,
            ReleaseDate = !string.IsNullOrWhiteSpace(primary.ReleaseDate) ? primary.ReleaseDate : fallback.ReleaseDate,
            ReleaseYear = !string.IsNullOrWhiteSpace(primary.ReleaseYear) ? primary.ReleaseYear : fallback.ReleaseYear,
            Developer = !string.IsNullOrWhiteSpace(primary.Developer) ? primary.Developer : fallback.Developer,
            Publisher = !string.IsNullOrWhiteSpace(primary.Publisher) ? primary.Publisher : fallback.Publisher,
            Genre = !string.IsNullOrWhiteSpace(primary.Genre) ? primary.Genre : fallback.Genre,
            Summary = !string.IsNullOrWhiteSpace(primary.Summary) ? primary.Summary : fallback.Summary,
            Notes = !string.IsNullOrWhiteSpace(primary.Notes) ? primary.Notes : fallback.Notes,
            WikipediaUrl = !string.IsNullOrWhiteSpace(primary.WikipediaUrl) ? primary.WikipediaUrl : fallback.WikipediaUrl,
            LibretroSystem = !string.IsNullOrWhiteSpace(primary.LibretroSystem) ? primary.LibretroSystem : fallback.LibretroSystem,
            LibretroName = !string.IsNullOrWhiteSpace(primary.LibretroName) ? primary.LibretroName : fallback.LibretroName,
            WikipediaSlug = !string.IsNullOrWhiteSpace(primary.WikipediaSlug) ? primary.WikipediaSlug : fallback.WikipediaSlug,
            SteamGridDbGameId = primary.SteamGridDbGameId is int pId && pId > 0 ? pId : fallback.SteamGridDbGameId,
            CoverUrl = !string.IsNullOrWhiteSpace(primary.CoverUrl) ? primary.CoverUrl : fallback.CoverUrl
        };
    }

    private static List<CatalogGameItem> MergeCatalogItems(
        IReadOnlyList<CatalogGameItem> gitHubItems,
        IReadOnlyList<CatalogGameItem>? lanItems)
    {
        var merged = new List<CatalogGameItem>();
        var byKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (CatalogGameItem gh in gitHubItems)
        {
            string k = CanonicalCatalogKey(gh);
            if (byKey.ContainsKey(k)) continue;
            byKey[k] = merged.Count;
            merged.Add(gh);
        }

        if (lanItems is not null)
        {
            foreach (CatalogGameItem lan in lanItems)
            {
                string k = CanonicalCatalogKey(lan);
                if (byKey.TryGetValue(k, out int idx))
                {
                    CatalogGameItem gh = merged[idx];
                    bool preferLan = string.IsNullOrWhiteSpace(gh.ReleaseDownloadApiUrl)
                        || PortVersionService.CompareVersions(lan.PortVersion, gh.PortVersion) >= 0;
                    if (preferLan)
                    {
                        lan.GitHubRepoFullName ??= gh.GitHubRepoFullName;
                        lan.GitHubRepoUrl ??= gh.GitHubRepoUrl;
                        lan.IsPrivateRepo |= gh.IsPrivateRepo;
                        lan.Metadata = MergeCatalogMetadata(lan.Metadata, gh.Metadata);
                        merged[idx] = lan;
                    }
                    else
                    {
                        gh.HasRom |= lan.HasRom;
                        gh.RomFileName ??= lan.RomFileName;
                        if (gh.RomSizeBytes <= 0) gh.RomSizeBytes = lan.RomSizeBytes;
                        gh.HasCoverArt |= lan.HasCoverArt;
                        gh.HasHeroArt |= lan.HasHeroArt;
                        gh.Metadata = MergeCatalogMetadata(gh.Metadata, lan.Metadata);
                    }
                    continue;
                }
                byKey[k] = merged.Count;
                merged.Add(lan);
            }
        }

        return merged
            .OrderBy(c => c.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ShortCatalogError(Exception ex)
    {
        string msg = ex.InnerException?.Message ?? ex.Message;
        if (string.IsNullOrWhiteSpace(msg)) return ex.GetType().Name;
        if (msg.Contains("refused", StringComparison.OrdinalIgnoreCase)) return "connection refused";
        if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase) || msg.Contains("canceled", StringComparison.OrdinalIgnoreCase)) return "timed out";
        return msg.Length > 80 ? msg[..80] + "..." : msg;
    }

    private List<HandheldPendingRequest> DrainPendingRequests()
    {
        lock (_pendingReqLock)
        {
            if (_pendingRequests.Count == 0) return [];
            var copy = _pendingRequests.ToList();
            _pendingRequests.Clear();
            return copy;
        }
    }

    private string EnqueuePendingRequest(
        string kind,
        string gameId = "",
        string pin = "",
        string peerId = "",
        string peerAlias = "",
        string fileName = "",
        string gameTitle = "")
    {
        string reqId = Guid.NewGuid().ToString("N");
        lock (_pendingReqLock)
        {
            _pendingRequests.RemoveAll(r =>
                string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.GameId, gameId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.FileName, fileName, StringComparison.OrdinalIgnoreCase));
            _pendingRequests.Add(new HandheldPendingRequest
            {
                RequestId = reqId,
                Kind = kind,
                GameId = gameId,
                GameTitle = gameTitle,
                FileName = fileName,
                Pin = pin,
                PeerId = peerId,
                PeerAlias = peerAlias,
                CreatedUtc = DateTime.UtcNow
            });
        }
        return reqId;
    }

    private async Task<HandheldTransferStatusUpdate> SendReverseRequestAndWaitAsync(
        string kind,
        string gameId,
        Action<HandheldTransferStatusUpdate>? onProgress,
        TimeSpan timeout,
        string fileName = "",
        string gameTitle = "",
        TimeSpan? initialAckTimeout = null,
        CancellationToken ct = default)
    {
        string reqId = EnqueuePendingRequest(kind, gameId, fileName: fileName, gameTitle: gameTitle);
        _activeReverseRequestId = reqId;
        var tcs = new TaskCompletionSource<HandheldTransferStatusUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool ackReceived = false;
        Action<HandheldTransferStatusUpdate> wrappedProgress = upd =>
        {
            if (string.Equals(upd.RequestId, reqId, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(upd.RequestId))
            {
                ackReceived = true;
            }
            onProgress?.Invoke(upd);
        };
        _pendingTransferWaiters[reqId] = tcs;
        _activeTransferProgressCallback = wrappedProgress;

        if (_discovery is not null)
        {
            _ = _discovery.SendImmediateAnnounceAsync(requestReplies: true);
        }

        using CancellationTokenRegistration ctReg = ct.Register(() => tcs.TrySetCanceled(ct));
        try
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan remaining = timeout;
            if (initialAckTimeout is { } ackSpan && ackSpan > TimeSpan.Zero && ackSpan < timeout)
            {
                Task initialDone = await Task.WhenAny(tcs.Task, Task.Delay(ackSpan, ct));
                if (initialDone != tcs.Task && !ackReceived)
                {
                    throw new TimeoutException($"No response from Kiln PC for '{kind}' (verify Kiln is open and USB/LAN link is active).");
                }
                remaining = timeout - ackSpan;
            }

            if (!tcs.Task.IsCompleted)
            {
                Task completed = await Task.WhenAny(tcs.Task, Task.Delay(remaining, ct));
                if (completed != tcs.Task)
                {
                    throw new TimeoutException($"Timed out waiting for PC to complete '{kind}'.");
                }
            }
            return await tcs.Task;
        }
        finally
        {
            if (string.Equals(_activeReverseRequestId, reqId, StringComparison.Ordinal))
            {
                _activeReverseRequestId = null;
            }
            _pendingTransferWaiters.TryRemove(reqId, out _);
            if (_activeTransferProgressCallback == wrappedProgress)
            {
                _activeTransferProgressCallback = null;
            }
        }
    }

    private void HandleCatalogPushed(CatalogPushEnvelope env)
    {
        if (_shuttingDown || !IsDevMode) return;
        if (IsWiredMode && (!IsWiredLinkConfigured || !env.IsDirectWired)) return;
        if (IsWirelessMode && env.IsDirectWired) return;

        string label = string.IsNullOrWhiteSpace(env.SourceAlias) ? "Kiln PC" : env.SourceAlias.Trim();
        if (env.IsDirectWired && !string.IsNullOrWhiteSpace(env.SourceHost))
        {
            int port = env.SourcePort > 0 ? env.SourcePort : GolemSyncDefaults.DefaultBuildPort;
            _wiredPushBuildTarget = (env.SourceHost.Trim(), port, label);
            _lastWiredPushUtc = DateTime.UtcNow;
        }
        _lastWorkingBuildTarget = (env.SourceHost, env.SourcePort, label);
        _isPrimaryFromPush = env.IsPrimaryDevice;
        _catalog = MergeCatalogItems(_defaultGitHubCatalog, env.Items ?? []);
        _catalogStatusError = null;
        _catalogNeedsLink = false;
        _catalogLoadedOnce = true;
        _catalogViaReversePush = true;

        foreach (CatalogGameItem item in _catalog)
        {
            if (item.Metadata is not null)
            {
                _storage.SaveGameMetadata(item.GameId, item.Metadata);
            }
        }

        UpdatePeersUi();
        UpdateLanStatusBadge();
        SetStatus($"Catalog ready ({_catalog.Count} pushed by {label}).");
        RenderLibraryCards();
        RenderDownloadsCards();
        RefreshActiveDetailHeader();
        if (_activePage == PageDetail)
        {
            RenderDetailSaves();
        }
        _catalogPushWaiter?.TrySetResult(true);
        _ = AutoScrapeMissingCatalogCoversAsync(_catalog.ToList());
        _ = TryFlushPendingBugReportsAsync();
    }

    private void HandleTransferStatusUpdate(HandheldTransferStatusUpdate update)
    {
        if (_shuttingDown) return;
        _activeTransferProgressCallback?.Invoke(update);
        if (update.Phase is "completed" or "failed")
        {
            if (_pendingTransferWaiters.TryRemove(update.RequestId, out var tcs))
            {
                tcs.TrySetResult(update);
            }
        }
    }

    private static string StripPlatformPrefix(string? id)
    {
        string trimmed = (id ?? "").Trim();
        foreach (string prefix in new[] { "n64-", "ps1-", "ps2-", "pc-" })
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && trimmed.Length > prefix.Length)
            {
                return trimmed[prefix.Length..];
            }
        }
        return trimmed;
    }

    private void HandleIncomingReleaseInstalled(ReleaseManifest manifest)
    {
        if (_shuttingDown) return;
        string? reqId = _activeReverseRequestId;
        string? activeGameId = _activeDownloadGameId;
        if (string.IsNullOrWhiteSpace(reqId) || string.IsNullOrWhiteSpace(activeGameId))
        {
            return;
        }

        string incomingClean = StripPlatformPrefix(manifest.GameId);
        string activeClean = StripPlatformPrefix(activeGameId);
        if (!string.Equals(manifest.GameId, activeGameId, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(incomingClean, activeClean, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_pendingTransferWaiters.TryRemove(reqId, out var tcs))
        {
            tcs.TrySetResult(new HandheldTransferStatusUpdate
            {
                RequestId = reqId,
                GameId = manifest.GameId,
                Phase = "completed",
                Message = $"Installed {manifest.GameTitle} {manifest.Version}".Trim(),
                Percentage = 100.0
            });
        }
    }

    private async Task FetchMissingArtworkAsync((string Host, int Port, string Label) target, List<CatalogGameItem> itemsSnapshot)
    {
        try
        {
            var jobs = new List<(string GameId, string Kind, (bool Exists, bool IsNearTwoByThree, double Score) Existing)>();
            foreach (CatalogGameItem item in itemsSnapshot)
            {
                if (item.HasCoverArt)
                {
                    string? coverPath = _storage.GetArtworkPath(item.GameId, "cover");
                    var coverInfo = InspectCachedCover(coverPath);
                    if (!coverInfo.Exists || !coverInfo.IsNearTwoByThree)
                    {
                        jobs.Add((item.GameId, "cover", coverInfo));
                    }
                }
                if (item.HasHeroArt && _storage.GetArtworkPath(item.GameId, "hero") is null)
                    jobs.Add((item.GameId, "hero", (false, false, double.NegativeInfinity)));
            }
            if (jobs.Count == 0 || _shuttingDown) return;

            int savedCount = 0;
            using var gate = new SemaphoreSlim(4, 4);
            var tasks = jobs.Select(async job =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_shuttingDown) return;
                    var art = await _client.DownloadArtworkAsync(target.Host, target.Port, job.GameId, job.Kind).ConfigureAwait(false);
                    if (art is not null)
                    {
                        if (string.Equals(job.Kind, "cover", StringComparison.Ordinal) && job.Existing.Exists)
                        {
                            bool newNear = BoxArtScraperService.TryReadImageDimensions(art.Value.Bytes, out int nw, out int nh)
                                && BoxArtScraperService.IsPortraitNearTwoByThree(nw, nh);
                            double newScore = nw > 0 && nh > 0
                                ? BoxArtScraperService.ScoreCoverCandidate(nw, nh)
                                : 0.0;
                            if (!newNear && newScore <= job.Existing.Score + 5.0)
                            {
                                return;
                            }
                        }
                        _storage.SaveArtwork(job.GameId, job.Kind, art.Value.Ext, art.Value.Bytes);
                        Interlocked.Increment(ref savedCount);
                    }
                }
                catch { }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (savedCount > 0 && !_shuttingDown)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_shuttingDown) return;
                    RenderLibraryCards();
                    RenderDownloadsCards();
                });
            }
        }
        catch { }
    }

    private void RenderDownloadsCards()
    {
        bool hadCardFocus = _highlightedGamepadControl is not null && _highlightedGamepadControl.Parent == DownloadsCardsWrap;
        string? prevCardId = hadCardFocus ? (_highlightedGamepadControl?.Tag as string) : null;
        int prevCardIdx = hadCardFocus && _highlightedGamepadControl is not null
            ? DownloadsCardsWrap.Children.IndexOf(_highlightedGamepadControl)
            : -1;
        if (!hadCardFocus && FocusManager?.GetFocusedElement() is Control focusedEl && focusedEl.Parent == DownloadsCardsWrap)
        {
            hadCardFocus = true;
            prevCardId = focusedEl.Tag as string;
            prevCardIdx = DownloadsCardsWrap.Children.IndexOf(focusedEl);
        }

        DownloadsCardsWrap.Children.Clear();
        UpdateUpdateAllButtonUi();
        string query = (LibrarySearchBox.Text ?? "").Trim();

        var filtered = SortCatalogGames(_catalog
            .Where(c => string.IsNullOrEmpty(query)
                || c.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                || c.Platform.Contains(query, StringComparison.OrdinalIgnoreCase)));

        if (_catalog.Count == 0)
        {
            DownloadsEmptyState.IsVisible = true;
            bool devMode = IsDevMode;
            bool wiredMode = IsWiredMode;
            bool needsLink = devMode && ((wiredMode && !IsWiredLinkConfigured) || (!wiredMode && (_catalogNeedsLink || !IsLatchedToBuild)));
            LinkCatalogNowBtn.IsVisible = devMode && needsLink && !IsLatchedToBuild;
            EnableWiredCatalogBtn.IsVisible = devMode && needsLink && !IsWiredLinkConfigured;
            OpenDevModeCatalogBtn.IsVisible = devMode && !needsLink && !_runningSelfTest;

            if (devMode && wiredMode && IsWiredConnected)
            {
                string wiredName = GetActiveWiredBuildPeer()?.Alias ?? "Kiln PC";
                DownloadsRetryBtn.IsVisible = false;
                DownloadsEmptyTitleText.Text = $"Plugged into {wiredName} (USB-to-Ethernet)";
                DownloadsEmptyHintText.Text = "Connected directly via USB-to-Ethernet — loading catalog from Kiln...";
                DownloadsEmptyHintText.IsVisible = true;
                EnqueuePendingRequest("refresh_catalog");
            }
            else if (needsLink)
            {
                DownloadsRetryBtn.IsVisible = false;
                DownloadsEmptyTitleText.Text = "Link Your Catalog";
                DownloadsEmptyHintText.IsVisible = false;
            }
            else if (!string.IsNullOrWhiteSpace(_catalogStatusError))
            {
                DownloadsRetryBtn.IsVisible = true;
                DownloadsEmptyTitleText.Text = "Connecting...";
                DownloadsEmptyHintText.Text = devMode
                    ? (wiredMode
                        ? "Waiting for Kiln over USB-to-Ethernet — your installed Library games still work normally."
                        : "Waiting for Kiln on your local network — your installed Library games still work normally.")
                    : "Waiting for the Golem catalog — your installed Library games still work normally.";
                DownloadsEmptyHintText.IsVisible = true;
            }
            else if (devMode && ResolveBuildTarget() is null)
            {
                DownloadsRetryBtn.IsVisible = true;
                DownloadsEmptyTitleText.Text = wiredMode ? "Waiting for USB-to-Ethernet PC" : "No Kiln PC Connected";
                DownloadsEmptyHintText.Text = wiredMode
                    ? "Plug in your USB-to-Ethernet adapter or USB-C cable with Golem open on your PC."
                    : "Open Golem on your Windows PC, or configure Developer settings.";
                DownloadsEmptyHintText.IsVisible = true;
            }
            else if (!_catalogLoadedOnce || _activeCatalogTask is { IsCompleted: false })
            {
                DownloadsRetryBtn.IsVisible = false;
                DownloadsEmptyTitleText.Text = "Connecting...";
                DownloadsEmptyHintText.Text = devMode ? "Looking for Golem on GitHub / local PC..." : "Checking released projects...";
                DownloadsEmptyHintText.IsVisible = true;
            }
            else
            {
                DownloadsRetryBtn.IsVisible = true;
                DownloadsEmptyTitleText.Text = "No catalog games available";
                DownloadsEmptyHintText.Text = devMode
                    ? "Build a PC port (or connect a native PC game) in Golem on your PC and it will appear here."
                    : "Released games from Golem will appear here automatically.";
                DownloadsEmptyHintText.IsVisible = true;
            }
            return;
        }

        LinkCatalogNowBtn.IsVisible = false;
        EnableWiredCatalogBtn.IsVisible = false;
        DownloadsRetryBtn.IsVisible = false;
        OpenDevModeCatalogBtn.IsVisible = false;
        if (filtered.Count == 0)
        {
            DownloadsEmptyState.IsVisible = true;
            DownloadsEmptyTitleText.Text = "No matching catalog games";
            DownloadsEmptyHintText.Text = "Try clearing your search filter.";
            DownloadsEmptyHintText.IsVisible = true;
            return;
        }

        DownloadsEmptyState.IsVisible = false;

        var installedById = _games.ToDictionary(g => g.GameId, StringComparer.OrdinalIgnoreCase);
        double halfGap = _cardGap / 2.0;

        foreach (CatalogGameItem item in filtered)
        {
            installedById.TryGetValue(item.GameId, out InstalledGameState? installedGame);
            bool installed = installedGame is not null;
            bool updateAvail = installedGame is not null && IsGameUpdateAvailable(game: installedGame, item);
            string? coverPath = _storage.GetArtworkPath(item.GameId, "cover");
            Bitmap? coverBmp = TryLoadBitmap(coverPath);

            var cardBtn = new Button
            {
                Classes = { "gameCardBtn" },
                Width = _cardWidth,
                Background = Brush.Parse("#141722"),
                BorderBrush = Brush.Parse(updateAvail ? "#06B6D4" : (installed ? "#16A34A" : "#262B3B")),
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(0),
                Margin = new Thickness(halfGap),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                ClipToBounds = true,
                Tag = item.GameId
            };

            var stack = new StackPanel();

            var posterBox = new Border
            {
                Width = Math.Max(1.0, _cardWidth - CardBorderHorizontalPx),
                Height = _cardPosterHeight,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = Brush.Parse("#181C28"),
                CornerRadius = new CornerRadius(8.5),
                ClipToBounds = true
            };
            var posterPanel = new Panel();
            if (coverBmp is not null)
            {
                posterPanel.Children.Add(BuildCenteredCoverLayer(coverBmp));
            }
            else
            {
                posterPanel.Children.Add(new TextBlock
                {
                    Text = item.DisplayTitle,
                    FontSize = 14,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse("#64748B"),
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    Margin = new Thickness(14),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            if (updateAvail)
            {
                posterPanel.Children.Add(new Border
                {
                    Background = Brush.Parse("#0E7490"),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(7, 2),
                    Margin = new Thickness(8),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock
                    {
                        Text = $"UPDATE {PortVersionService.FormatDisplay(item.PortVersion)}",
                        FontSize = 9.5,
                        FontWeight = FontWeight.Bold,
                        Foreground = Brush.Parse("#ECFEFF")
                    }
                });
            }
            else if (!installed && _pairedRomByGameId.TryGetValue(item.GameId, out RomPairingResult? pairedRomBadge))
            {
                posterPanel.Children.Add(new Border
                {
                    Background = Brush.Parse("#132A1F"),
                    BorderBrush = Brush.Parse("#16A34A"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(7, 2),
                    Margin = new Thickness(8),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock { Text = "ROM READY", FontSize = 9.5, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#86EFAC") }
                });
                ToolTip.SetTip(cardBtn, $"{item.DisplayTitle} — Paired ROM: {pairedRomBadge.Rom.FileName} ({pairedRomBadge.MatchReason})");
            }
            else
            {
                ToolTip.SetTip(cardBtn, item.DisplayTitle);
            }

            posterBox.Child = posterPanel;
            stack.Children.Add(posterBox);
            cardBtn.Content = stack;
            if (installedGame is not null)
            {
                InstalledGameState detailTarget = installedGame;
                cardBtn.Click += (_, _) => OpenGameDetail(detailTarget);
            }
            else
            {
                CatalogGameItem dlTarget = item;
                cardBtn.Click += (_, _) => OpenCatalogGameDetail(dlTarget);
            }
            DownloadsCardsWrap.Children.Add(cardBtn);
        }

        ApplyCardMetricsToWrap(DownloadsCardsWrap);

        _savedPageFocus.TryGetValue(PageCatalog, out SavedPageFocus? savedCatFocus);
        string? savedCatId = savedCatFocus?.CardGameId;
        int savedCatIdx = savedCatFocus?.CardIndex ?? -1;
        bool hadNonToolbarFocus = _highlightedGamepadControl is null
            || _highlightedGamepadControl.Parent == DownloadsCardsWrap
            || !IsControlInsideBrowseToolbar(_highlightedGamepadControl);
        bool shouldRestore = _activePage == PageCatalog
            && DownloadsCardsWrap.Children.Count > 0
            && (hadCardFocus
                || (_gamepadNavActive
                    && hadNonToolbarFocus
                    && !IsAnyPromptOrTransferModalOpen()
                    && (_highlightedGamepadControl is null
                        || _highlightedGamepadControl.Parent != DownloadsCardsWrap
                        || !ReferenceEquals(GetCurrentGamepadFocusedControl(), _highlightedGamepadControl))));
        if (shouldRestore)
        {
            string? targetId = prevCardId ?? savedCatId;
            Button? restored = !string.IsNullOrWhiteSpace(targetId)
                ? DownloadsCardsWrap.Children.OfType<Button>().FirstOrDefault(b => string.Equals(b.Tag as string, targetId, StringComparison.OrdinalIgnoreCase))
                : null;
            int idxFallback = prevCardIdx >= 0 ? prevCardIdx : savedCatIdx;
            if (restored is null && idxFallback >= 0)
            {
                restored = DownloadsCardsWrap.Children[Math.Clamp(idxFallback, 0, DownloadsCardsWrap.Children.Count - 1)] as Button;
            }
            restored ??= DownloadsCardsWrap.Children.OfType<Button>().FirstOrDefault();
            if (restored is not null)
            {
                SetGamepadFocus(restored, bringIntoView: false, activateVisual: _gamepadNavActive);
            }
        }
    }

    private bool IsGameInstalledOnDisk(string gameId)
    {
        if (_games.Any(g => string.Equals(g.GameId, gameId, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        string manifestPath = Path.Combine(_storage.ReleasesDir, SyncPathHelper.SanitizeSegment(gameId), "release_manifest.json");
        return File.Exists(manifestPath);
    }

    private string? SnapshotExistingRomPath(CatalogGameItem item)
    {
        try
        {
            return _storage.ResolveRomPath(new ReleaseManifest
            {
                GameId = item.GameId,
                Platform = item.Platform,
                GameTitle = item.DisplayTitle
            });
        }
        catch
        {
            return null;
        }
    }

    private void CleanupCancelledDownloadArtifacts(
        CatalogGameItem item,
        bool wasAlreadyInstalled,
        string? preExistingRomPath,
        params string?[] tempFiles)
    {
        foreach (string? tempFile in tempFiles)
        {
            if (string.IsNullOrWhiteSpace(tempFile)) continue;
            try
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
            catch { }
        }

        // Only remove newly-downloaded ROM if this was a brand-new install (never touch an existing game or update's ROM).
        if (!wasAlreadyInstalled && string.IsNullOrWhiteSpace(preExistingRomPath))
        {
            try
            {
                string? newRomPath = _storage.ResolveRomPath(new ReleaseManifest
                {
                    GameId = item.GameId,
                    Platform = item.Platform,
                    GameTitle = item.DisplayTitle
                });
                if (!string.IsNullOrWhiteSpace(newRomPath) && File.Exists(newRomPath))
                {
                    File.Delete(newRomPath);
                }
            }
            catch { }
        }
    }

    private static bool IsUnauthorizedException(Exception ex)
    {
        if (ex is HttpRequestException hre && hre.StatusCode == HttpStatusCode.Unauthorized)
        {
            return true;
        }
        if (ex.InnerException is HttpRequestException innerHre && innerHre.StatusCode == HttpStatusCode.Unauthorized)
        {
            return true;
        }
        return ex.Message.Contains("401", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("unlinked", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> CheckPeerUnlinkedAsync(string host, int port)
    {
        try
        {
            using var checkCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1800));
            _ = await _client.GetBuildCatalogAsync(host, port, checkCts.Token).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex) when (IsUnauthorizedException(ex))
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ClearActiveDownloadState()
    {
        _server?.IncomingDownloadPauseGate?.Resume();
        _activeDownloadPauseGate?.Resume();
        _activeDownloadCts = null;
        _activeDownloadPauseGate = null;
        _activeDownloadGameId = null;
        _activeReverseRequestId = null;
    }

    private async Task<bool> DownloadCatalogItemAsync(
        CatalogGameItem item,
        bool showCompletionPopup = true,
        int stepIndex = 1,
        int totalSteps = 1,
        bool showProgressOverlay = true)
    {
        if (_downloading)
        {
            _lastDownloadError = "Another download is already in progress.";
            return false;
        }
        _lastDownloadError = null;
        _activeDownloadUserCancelled = false;

        bool wasAlreadyInstalled = IsGameInstalledOnDisk(item.GameId);
        string? preExistingRomPath = SnapshotExistingRomPath(item);

        bool isGitHubItem = string.Equals(item.SourceKind, "GitHub", StringComparison.OrdinalIgnoreCase);
        if (isGitHubItem && !string.IsNullOrWhiteSpace(item.ReleaseDownloadApiUrl))
        {
            _downloading = true;
            TransferProgressBar.IsVisible = true;
            TransferProgressBar.Value = 0;
            string ghVer = PortVersionService.FormatDisplay(item.PortVersion);
            if (showProgressOverlay)
            {
                ShowProgressOverlay($"Downloading {item.DisplayTitle}", $"Fetching {ghVer} from {item.GitHubRepoFullName}...", 0, showDownloadControls: true);
            }
            string dlFile = Path.Combine(_storage.ReleasesDir, $".ghdl_{Guid.NewGuid():N}_{SyncPathHelper.SanitizeSegment(item.ReleaseAssetName ?? "release.zip")}");
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            var pauseGate = new TransferPauseGate();
            _activeDownloadCts = cts;
            _activeDownloadPauseGate = pauseGate;
            _activeDownloadGameId = item.GameId;
            try
            {
                var ghProg = new Progress<TransferProgress>(p =>
                {
                    double pct = Math.Clamp(p.Percentage * 0.85, 0, 85);
                    TransferProgressBar.Value = pct;
                    UpdateProgressOverlayState($"Downloading {item.DisplayTitle} {ghVer} ({p.Percentage:0}%)...", pct);
                    SetStatus($"Downloading {item.DisplayTitle} {ghVer} ({p.Percentage:0}%)");
                });
                await _gitHubCatalog.DownloadReleaseAssetAsync(
                    item.ReleaseDownloadApiUrl,
                    dlFile,
                    item.ReleaseAssetSizeBytes,
                    item.ReleaseAssetName ?? item.DisplayTitle,
                    ghProg,
                    cts.Token,
                    pauseGate);

                if (dlFile.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    UpdateProgressOverlayState($"Extracting {item.DisplayTitle} ({ghVer})...", 90);
                    await using var rs = File.OpenRead(dlFile);
                    await _storage.ReceiveReleaseZipAsync(rs, cts.Token, pauseGate);
                }
                else
                {
                    throw new InvalidOperationException($"Unsupported release archive format '{Path.GetExtension(dlFile)}' (expected .zip).");
                }

                if (item.Metadata is not null)
                {
                    _storage.SaveGameMetadata(item.GameId, item.Metadata);
                }

                UpdateProgressOverlayState($"Installed {item.DisplayTitle} ({ghVer}).", 100);
                SetStatus($"Installed {item.DisplayTitle} ({ghVer}) from GitHub!");
                RefreshLibrary();
                RenderDownloadsCards();
                RefreshDetailPageAfterInstall(item.GameId);
                if (showProgressOverlay)
                {
                    HideProgressOverlay();
                }
                if (showCompletionPopup)
                {
                    ShowUpdateCompletePopup("Download Complete", $"• {item.DisplayTitle}: installed {ghVer} from GitHub");
                }
                return true;
            }
            catch (OperationCanceledException) when (_activeDownloadUserCancelled)
            {
                CleanupCancelledDownloadArtifacts(item, wasAlreadyInstalled, preExistingRomPath, dlFile);
                _lastDownloadError = "Cancelled by user.";
                SetStatus($"Download cancelled for {item.DisplayTitle}.");
                if (showProgressOverlay)
                {
                    HideProgressOverlay();
                }
                if (showCompletionPopup || showProgressOverlay)
                {
                    ShowCancelledPopup("Download Cancelled", $"• {item.DisplayTitle}: download cancelled (existing files and saves preserved).");
                }
                return false;
            }
            catch (Exception ex)
            {
                CleanupCancelledDownloadArtifacts(item, wasAlreadyInstalled, preExistingRomPath, dlFile);
                _lastDownloadError = ex.Message;
                SetStatus($"GitHub download failed: {ex.Message}");
                if (showProgressOverlay)
                {
                    HideProgressOverlay();
                }
                if (showCompletionPopup || showProgressOverlay)
                {
                    ShowPopupModal("DOWNLOAD FAILED", "Download Failed", ex.Message, isError: true);
                }
                return false;
            }
            finally
            {
                TransferProgressBar.IsVisible = false;
                _downloading = false;
                ClearActiveDownloadState();
                try { if (File.Exists(dlFile)) File.Delete(dlFile); } catch { }
            }
        }

        (string Host, int Port)? target = ResolveBuildTarget();
        bool canUseReversePush = HasActiveDevPcConnection;
        if (target is null && !canUseReversePush)
        {
            string msg = isGitHubItem
                ? $"No GitHub Release binary is uploaded for {item.DisplayTitle} ({item.GitHubRepoFullName}) yet, and no Kiln PC is connected."
                : "No Kiln PC connected.";
            _lastDownloadError = msg;
            SetStatus(msg);
            if (showCompletionPopup && isGitHubItem)
            {
                ShowPopupModal("NOT RELEASED YET", "Release Not Uploaded Yet", msg, PopupModalTone.Neutral);
            }
            return false;
        }

        _downloading = true;
        TransferProgressBar.IsVisible = true;
        TransferProgressBar.Value = 0;

        int safeSteps = Math.Max(1, totalSteps);
        double stepStartPct = ((stepIndex - 1) * 100.0) / safeSteps;
        double stepSpanPct = 100.0 / safeSteps;
        double ToOverallPct(double localPct) => stepStartPct + (Math.Clamp(localPct, 0.0, 100.0) / 100.0) * stepSpanPct;

        if (showProgressOverlay)
        {
            ShowProgressOverlay($"Downloading {item.DisplayTitle}", $"Preparing {PortVersionService.FormatDisplay(item.PortVersion)}...", 0, showDownloadControls: true);
        }

        string tmpZip = Path.Combine(_storage.ReleasesDir, $".dl_{Guid.NewGuid():N}.zip");
        string? dlRomPath = null;
        using var dlTimeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var transferPauseGate = new TransferPauseGate();
        _activeDownloadCts = dlTimeoutCts;
        _activeDownloadPauseGate = transferPauseGate;
        _activeDownloadGameId = item.GameId;
        _server?.IncomingDownloadPauseGate?.Resume();

        try
        {
            if (target is null)
            {
                return await RequestReverseInstallAsync(
                    item,
                    showCompletionPopup,
                    showProgressOverlay,
                    ToOverallPct,
                    wasAlreadyInstalled,
                    preExistingRomPath,
                    dlTimeoutCts.Token);
            }

            bool directReachable = false;
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(dlTimeoutCts.Token);
                probeCts.CancelAfter(TimeSpan.FromMilliseconds(2000));
                PeerAnnouncement? probe = await _client.ProbePeerAsync(target.Value.Host, target.Value.Port, probeCts.Token);
                directReachable = probe is not null;
            }
            catch (OperationCanceledException) when (_activeDownloadUserCancelled)
            {
                throw;
            }
            catch
            {
                directReachable = false;
            }

            if (!directReachable)
            {
                return await RequestReverseInstallAsync(
                    item,
                    showCompletionPopup,
                    showProgressOverlay,
                    ToOverallPct,
                    wasAlreadyInstalled,
                    preExistingRomPath,
                    dlTimeoutCts.Token);
            }

            bool needsRom = false;
            if (item.HasRom && !string.IsNullOrWhiteSpace(item.RomFileName))
            {
                RomCheckResponse chk = _storage.CheckRom(new RomCheckRequest
                {
                    GameId = item.GameId,
                    Platform = item.Platform,
                    FileName = item.RomFileName
                });
                needsRom = !chk.Exists;
            }

            if (needsRom && !string.IsNullOrWhiteSpace(item.RomFileName))
            {
                var romProgress = new Progress<TransferProgress>(p =>
                {
                    double localPct = p.Percentage * 0.45;
                    TransferProgressBar.Value = localPct;
                    UpdateProgressOverlayState($"Downloading ROM ({p.Percentage:0}%)...", ToOverallPct(localPct));
                    SetStatus($"Downloading ROM '{p.FileName}' ({p.Percentage:0}%)");
                });
                UpdateProgressOverlayState($"Downloading ROM '{item.RomFileName}'...", ToOverallPct(1));
                SetStatus($"Downloading ROM '{item.RomFileName}'...");
                var (dlPath, fileName, plat, sha) = await _client.DownloadRomAsync(
                    target.Value.Host, target.Value.Port, item.GameId, _storage.SavesStagingDir, romProgress, dlTimeoutCts.Token, pauseGate: transferPauseGate);
                dlRomPath = dlPath;
                await using var romStream = File.OpenRead(dlPath);
                await _storage.ReceiveRomStreamAsync(romStream, plat, fileName, sha, item.GameId, dlTimeoutCts.Token, transferPauseGate);
                try { File.Delete(dlPath); } catch { }
                dlRomPath = null;
            }

            string verDisp = PortVersionService.FormatDisplay(item.PortVersion);
            double dlStart = needsRom ? 45.0 : 0.0;
            double dlSpan = needsRom ? 40.0 : 85.0;
            ReleaseFileIndex? baseIndex = await _storage.GetInstalledFileIndexAsync(item.GameId, dlTimeoutCts.Token);
            string dlVerb = baseIndex is not null ? "Downloading update for" : "Downloading";

            var rcProgress = new Progress<TransferProgress>(p =>
            {
                double localPct = dlStart + (p.Percentage / 100.0) * dlSpan;
                TransferProgressBar.Value = localPct;
                UpdateProgressOverlayState($"{dlVerb} {item.DisplayTitle} {verDisp} ({p.Percentage:0}%)...", ToOverallPct(localPct));
                SetStatus($"{dlVerb} {item.DisplayTitle} {verDisp} ({p.Percentage:0}%)");
            });

            UpdateProgressOverlayState($"{dlVerb} {item.DisplayTitle} ({verDisp})...", ToOverallPct(dlStart));
            SetStatus($"{dlVerb} {item.DisplayTitle} {verDisp}...");
            await _client.DownloadRcZipAsync(target.Value.Host, target.Value.Port, item.GameId, tmpZip, rcProgress, dlTimeoutCts.Token, baseFileIndex: baseIndex, pauseGate: transferPauseGate);

            UpdateProgressOverlayState($"Applying {item.DisplayTitle} ({verDisp})...", ToOverallPct(88));
            SetStatus($"Applying {item.DisplayTitle} ({verDisp})...");
            try
            {
                await using var rcStream = File.OpenRead(tmpZip);
                await _storage.ReceiveReleaseZipAsync(rcStream, dlTimeoutCts.Token, transferPauseGate);
            }
            catch (Exception applyEx) when (baseIndex is not null
                && !_activeDownloadUserCancelled
                && applyEx is InvalidDataException or IOException or FileNotFoundException or DirectoryNotFoundException)
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                dlVerb = "Downloading full";
                UpdateProgressOverlayState($"Delta mismatch — downloading full {item.DisplayTitle} ({verDisp})...", ToOverallPct(dlStart));
                SetStatus($"Delta mismatch — downloading full {item.DisplayTitle} ({verDisp})...");
                await _client.DownloadRcZipAsync(target.Value.Host, target.Value.Port, item.GameId, tmpZip, rcProgress, dlTimeoutCts.Token, baseFileIndex: null, pauseGate: transferPauseGate);

                UpdateProgressOverlayState($"Extracting {item.DisplayTitle} ({verDisp})...", ToOverallPct(88));
                SetStatus($"Extracting {item.DisplayTitle} ({verDisp})...");
                await using var fullStream = File.OpenRead(tmpZip);
                await _storage.ReceiveReleaseZipAsync(fullStream, dlTimeoutCts.Token, transferPauseGate);
            }

            if (item.Metadata is not null)
            {
                _storage.SaveGameMetadata(item.GameId, item.Metadata);
            }

            UpdateProgressOverlayState($"Installed {item.DisplayTitle} ({verDisp}).", ToOverallPct(100));
            SetStatus($"Installed {item.DisplayTitle} ({verDisp})!");
            RefreshLibrary();
            RenderDownloadsCards();
            RefreshDetailPageAfterInstall(item.GameId);

            if (showProgressOverlay)
            {
                HideProgressOverlay();
            }
            if (showCompletionPopup)
            {
                ShowUpdateCompletePopup("Update Complete", $"• {item.DisplayTitle}: installed {verDisp}");
            }
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException)
        {
            if (_activeDownloadUserCancelled)
            {
                CleanupCancelledDownloadArtifacts(item, wasAlreadyInstalled, preExistingRomPath, tmpZip, dlRomPath);
                _lastDownloadError = "Cancelled by user.";
                SetStatus($"Download cancelled for {item.DisplayTitle}.");
                if (showProgressOverlay) HideProgressOverlay();
                if (showCompletionPopup || showProgressOverlay)
                {
                    ShowCancelledPopup("Download Cancelled", $"• {item.DisplayTitle}: download cancelled (existing files and saves preserved).");
                }
                return false;
            }

            bool unlinked = IsUnauthorizedException(ex);
            if (!unlinked && target is not null)
            {
                unlinked = await CheckPeerUnlinkedAsync(target.Value.Host, target.Value.Port);
            }
            if (unlinked)
            {
                CleanupCancelledDownloadArtifacts(item, wasAlreadyInstalled, preExistingRomPath, tmpZip, dlRomPath);
                _lastDownloadError = "Download severed: this device was unlinked from Kiln.";
                SetStatus(_lastDownloadError);
                if (showProgressOverlay) HideProgressOverlay();
                if (showCompletionPopup || showProgressOverlay)
                {
                    ShowPopupModal("DISCONNECTED", "Device Unlinked", _lastDownloadError, isError: true);
                }
                return false;
            }

            if (canUseReversePush)
            {
                try
                {
                    return await RequestReverseInstallAsync(
                        item,
                        showCompletionPopup,
                        showProgressOverlay,
                        ToOverallPct,
                        wasAlreadyInstalled,
                        preExistingRomPath,
                        dlTimeoutCts.Token);
                }
                catch (OperationCanceledException) when (_activeDownloadUserCancelled)
                {
                    CleanupCancelledDownloadArtifacts(item, wasAlreadyInstalled, preExistingRomPath, tmpZip, dlRomPath);
                    _lastDownloadError = "Cancelled by user.";
                    SetStatus($"Download cancelled for {item.DisplayTitle}.");
                    if (showProgressOverlay) HideProgressOverlay();
                    if (showCompletionPopup || showProgressOverlay)
                    {
                        ShowCancelledPopup("Download Cancelled", $"• {item.DisplayTitle}: download cancelled (existing files and saves preserved).");
                    }
                    return false;
                }
                catch (Exception revEx)
                {
                    CleanupCancelledDownloadArtifacts(item, wasAlreadyInstalled, preExistingRomPath, tmpZip, dlRomPath);
                    _lastDownloadError = revEx.Message;
                    SetStatus($"Download failed: {revEx.Message}");
                    if (showProgressOverlay) HideProgressOverlay();
                    if (showCompletionPopup || showProgressOverlay)
                    {
                        ShowPopupModal("DOWNLOAD FAILED", "Download Failed", revEx.Message, isError: true);
                    }
                    return false;
                }
            }
            CleanupCancelledDownloadArtifacts(item, wasAlreadyInstalled, preExistingRomPath, tmpZip, dlRomPath);
            _lastDownloadError = ex.Message;
            SetStatus($"Download failed: {ex.Message}");
            if (showProgressOverlay) HideProgressOverlay();
            if (showCompletionPopup || showProgressOverlay)
            {
                ShowPopupModal("DOWNLOAD FAILED", "Download Failed", ex.Message, isError: true);
            }
            return false;
        }
        catch (Exception ex)
        {
            CleanupCancelledDownloadArtifacts(item, wasAlreadyInstalled, preExistingRomPath, tmpZip, dlRomPath);
            _lastDownloadError = ex.Message;
            SetStatus($"Download failed: {ex.Message}");
            if (showProgressOverlay) HideProgressOverlay();
            if (showCompletionPopup || showProgressOverlay)
            {
                ShowPopupModal("DOWNLOAD FAILED", "Download Failed", ex.Message, isError: true);
            }
            return false;
        }
        finally
        {
            TransferProgressBar.IsVisible = false;
            _downloading = false;
            ClearActiveDownloadState();
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            try { if (!string.IsNullOrWhiteSpace(dlRomPath) && File.Exists(dlRomPath)) File.Delete(dlRomPath); } catch { }
        }
    }

    private async Task<bool> RequestReverseInstallAsync(
        CatalogGameItem item,
        bool showCompletionPopup,
        bool showProgressOverlay,
        Func<double, double> toOverallPct,
        bool wasAlreadyInstalled,
        string? preExistingRomPath,
        CancellationToken ct = default)
    {
        string verDisp = PortVersionService.FormatDisplay(item.PortVersion);
        UpdateProgressOverlayState($"Requesting {item.DisplayTitle} ({verDisp}) from PC...", toOverallPct(2));
        SetStatus($"Waiting for PC to push {item.DisplayTitle} ({verDisp})...");

        HandheldTransferStatusUpdate result = await SendReverseRequestAndWaitAsync(
            "install_game",
            item.GameId,
            upd =>
            {
                double clamped = Math.Clamp(upd.Percentage, 0.0, 100.0);
                TransferProgressBar.Value = clamped;
                UpdateProgressOverlayState(string.IsNullOrWhiteSpace(upd.Message) ? $"Transferring {item.DisplayTitle}..." : upd.Message, toOverallPct(clamped));
                if (!string.IsNullOrWhiteSpace(upd.Message)) SetStatus(upd.Message);
            },
            TimeSpan.FromMinutes(15),
            initialAckTimeout: TimeSpan.FromSeconds(25),
            ct: ct);

        if (_activeDownloadUserCancelled)
        {
            throw new OperationCanceledException();
        }

        if (!string.Equals(result.Phase, "completed", StringComparison.OrdinalIgnoreCase))
        {
            CleanupCancelledDownloadArtifacts(item, wasAlreadyInstalled, preExistingRomPath);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Message) ? "PC reverse push failed." : result.Message);
        }

        if (item.Metadata is not null)
        {
            _storage.SaveGameMetadata(item.GameId, item.Metadata);
        }

        UpdateProgressOverlayState($"Installed {item.DisplayTitle} ({verDisp}).", toOverallPct(100));
        SetStatus($"Installed {item.DisplayTitle} ({verDisp})!");
        RefreshLibrary();
        RenderDownloadsCards();
        RefreshDetailPageAfterInstall(item.GameId);

        if (showProgressOverlay)
        {
            HideProgressOverlay();
        }
        if (showCompletionPopup)
        {
            ShowUpdateCompletePopup("Update Complete", $"• {item.DisplayTitle}: installed {verDisp}");
        }
        return true;
    }

    private async Task SyncMissingArtAndMetaFromBuildAsync()
    {
        if (_syncingCatalog || _shuttingDown || _headlessRender) return;
        (string Host, int Port)? target = ResolveBuildTarget();
        if (target is null || _games.Count == 0) return;

        bool needsAny = _games.Any(g => g.CoverImagePath is null || g.Metadata is null);
        if (!needsAny) return;

        _syncingCatalog = true;
        try
        {
            List<CatalogGameItem> cat = await _client.GetBuildCatalogAsync(target.Value.Host, target.Value.Port);
            bool updated = false;
            foreach (InstalledGameState g in _games)
            {
                CatalogGameItem? match = cat.FirstOrDefault(c => string.Equals(c.GameId, g.GameId, StringComparison.OrdinalIgnoreCase));
                if (match is null) continue;

                if (g.Metadata is null && match.Metadata is not null)
                {
                    _storage.SaveGameMetadata(g.GameId, match.Metadata);
                    updated = true;
                }
                if (g.CoverImagePath is null && match.HasCoverArt)
                {
                    var art = await _client.DownloadArtworkAsync(target.Value.Host, target.Value.Port, g.GameId, "cover");
                    if (art is not null)
                    {
                        _storage.SaveArtwork(g.GameId, "cover", art.Value.Ext, art.Value.Bytes);
                        updated = true;
                    }
                }
                if (g.HeroImagePath is null && match.HasHeroArt)
                {
                    var hero = await _client.DownloadArtworkAsync(target.Value.Host, target.Value.Port, g.GameId, "hero");
                    if (hero is not null)
                    {
                        _storage.SaveArtwork(g.GameId, "hero", hero.Value.Ext, hero.Value.Bytes);
                        updated = true;
                    }
                }
            }
            if (updated)
            {
                Dispatcher.UIThread.Post(RefreshLibrary);
            }
        }
        catch
        {
        }
        finally
        {
            _syncingCatalog = false;
        }
    }

    private void SaveCurrentBrowseScrollOffset()
    {
        if (BrowseScrollViewer is null) return;
        if (_activePage == PageLibrary)
        {
            _savedLibraryScrollOffset = BrowseScrollViewer.Offset;
        }
        else if (_activePage == PageCatalog)
        {
            _savedCatalogScrollOffset = BrowseScrollViewer.Offset;
        }
    }

    private void SwitchPage(int page, bool pushHistory = true)
    {
        CancelSmoothScroll();
        int leavingPage = _activePage;
        if (leavingPage != page && GetActiveGamepadFocusRoot() is null)
        {
            SavePageFocus(leavingPage, _highlightedGamepadControl);
        }
        if (leavingPage == PageDetail && page != PageDetail)
        {
            CancelActiveCapture();
        }

        if (IsBrowsePage(leavingPage) && leavingPage != page)
        {
            SaveCurrentBrowseScrollOffset();
        }
        else if (leavingPage == PageSettings && leavingPage != page && SettingsScrollViewer is not null)
        {
            _savedSettingsScrollOffset = SettingsScrollViewer.Offset;
        }

        if (IsBrowsePage(page))
        {
            _pageHistory.Clear();
        }
        else if (pushHistory && _activePage != page)
        {
            _pageHistory.Push(_activePage);
        }

        _activePage = page;
        LibraryView.IsVisible = IsBrowsePage(page);
        LibrarySection.IsVisible = page == PageLibrary;
        DownloadsSection.IsVisible = page == PageCatalog;
        SettingsView.IsVisible = page == PageSettings;
        DetailView.IsVisible = page == PageDetail;
        UniversalBackBtn.IsVisible = !IsBrowsePage(page);

        if (SwitchViewBtn is not null)
        {
            SwitchViewBtn.Content = page == PageCatalog ? "Switch to Library" : "Switch to Catalog";
        }

        if (IsBrowsePage(page))
        {
            ApplyResponsiveLayout(forcePanelWidthUpdate: true);
            Vector restoreOffset = page == PageCatalog ? _savedCatalogScrollOffset : _savedLibraryScrollOffset;
            if (BrowseScrollViewer is not null)
            {
                BrowseScrollViewer.Offset = restoreOffset;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_activePage == page && BrowseScrollViewer is not null)
                    {
                        BrowseScrollViewer.Offset = restoreOffset;
                    }
                }, DispatcherPriority.Loaded);
            }
        }
        else if (page == PageSettings && SettingsScrollViewer is not null)
        {
            Vector restoreSettings = _savedSettingsScrollOffset;
            SettingsScrollViewer.Offset = restoreSettings;
            Dispatcher.UIThread.Post(() =>
            {
                if (_activePage == PageSettings && SettingsScrollViewer is not null)
                {
                    SettingsScrollViewer.Offset = restoreSettings;
                }
            }, DispatcherPriority.Loaded);
        }

        if ((!_headlessRender || _runningSelfTest) && !_shuttingDown && !IsAnyPromptOrTransferModalOpen())
        {
            FocusDefaultGamepadControl(force: true);
            if (!_runningSelfTest)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_activePage == page && !_shuttingDown && !IsAnyPromptOrTransferModalOpen())
                    {
                        FocusDefaultGamepadControl(force: true);
                    }
                }, DispatcherPriority.Loaded);
            }
        }
    }

    private void NavigateBack()
    {
        int target = _pageHistory.Count > 0 ? _pageHistory.Pop() : PageLibrary;
        if (IsBrowsePage(target))
        {
            RefreshLibrary();
        }
        SwitchPage(target, pushHistory: false);
    }

    private void OnSwitchViewClicked(object? sender, RoutedEventArgs e)
    {
        if (_activePage == PageCatalog)
        {
            SwitchPage(PageLibrary);
        }
        else
        {
            SwitchPage(PageCatalog);
            if (_catalog.Count == 0 && !_headlessRender)
            {
                _ = LoadCatalogAsync();
            }
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_capturingEntry is not null) return;
        if (FocusManager?.GetFocusedElement() is TextBox)
        {
            if (e.Key == Key.Escape)
            {
                FocusDefaultGamepadControl(force: true);
                e.Handled = true;
            }
            return;
        }

        GamepadNavAction? keyAction = e.Key switch
        {
            Key.Up => GamepadNavAction.Up,
            Key.Down => GamepadNavAction.Down,
            Key.Left => GamepadNavAction.Left,
            Key.Right => GamepadNavAction.Right,
            Key.Enter => GamepadNavAction.Confirm,
            _ => null
        };
        if (keyAction is GamepadNavAction act)
        {
            if (_lastGamepadNavAction == act && (DateTime.UtcNow - _lastGamepadNavActionUtc).TotalMilliseconds < 60)
            {
                e.Handled = true;
                return;
            }
            HandleGamepadAction(act, fromKeyboard: true);
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Escape or Key.BrowserBack)
        {
            if (UpdateProgressOverlay.IsVisible)
            {
                if (DownloadControlButtonsPanel.IsVisible && CancelDownloadBtn.IsEnabled)
                {
                    OnCancelDownloadClicked(this, new RoutedEventArgs());
                }
                e.Handled = true;
                return;
            }

            if (UpdateCompleteOverlay.IsVisible)
            {
                OnUpdateCompleteOkClicked(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (LinkPinOverlay.IsVisible)
            {
                OnCancelLinkPinClicked(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (UsbSudoPasswordOverlay.IsVisible)
            {
                OnCancelUsbSudoClicked(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (UpdatePromptOverlay.IsVisible)
            {
                OnPromptCancelClicked(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (!IsBrowsePage(_activePage))
            {
                NavigateBack();
                e.Handled = true;
            }
        }
    }

    private void OnUniversalBackClicked(object? sender, RoutedEventArgs e)
        => NavigateBack();

    private void OnTabLibraryClicked(object? sender, RoutedEventArgs e)
    {
        RefreshLibrary();
        SwitchPage(PageLibrary);
        if (_catalog.Count == 0)
        {
            _ = LoadCatalogAsync();
        }
    }

    private void OnTabSettingsClicked(object? sender, RoutedEventArgs e)
    {
        UpdateLanStatusBadge();
        UpdatePeersUi();
        SwitchPage(PageSettings);
        SelectSettingsSection(_activeSettingsSection);
    }

    private void OnSettingsTocClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string secId })
        {
            SelectSettingsSection(secId);
        }
    }

    private void SelectSettingsSection(string sectionId)
    {
        string norm = (sectionId ?? "").Trim().ToLowerInvariant() switch
        {
            "about" or "device" or SettingsSecGeneral => SettingsSecGeneral,
            SettingsSecScraping => SettingsSecScraping,
            "connection" or SettingsSecDeveloper => SettingsSecDeveloper,
            "proton" => SettingsSecUpdates,
            _ => SettingsSecUpdates
        };

        SetActiveSettingsTocButton(norm);
        Control? target = norm switch
        {
            SettingsSecGeneral => GeneralSection,
            SettingsSecScraping => ScrapingSection,
            SettingsSecDeveloper => DeveloperSection,
            _ => UpdatesSection
        };
        if (target is null || SettingsScrollViewer is null || SettingsContentStack is null) return;

        Point? pos = target.TranslatePoint(new Point(0, 0), SettingsContentStack);
        if (pos.HasValue)
        {
            _suppressSettingsScrollSpy = true;
            double maxOffsetY = Math.Max(0, SettingsScrollViewer.Extent.Height - SettingsScrollViewer.Viewport.Height);
            double targetY = Math.Clamp(pos.Value.Y - 6, 0, maxOffsetY);
            SettingsScrollViewer.Offset = new Vector(0, targetY);
            Dispatcher.UIThread.Post(() => _suppressSettingsScrollSpy = false, DispatcherPriority.Background);
        }
    }

    private void SetActiveSettingsTocButton(string sectionId)
    {
        _activeSettingsSection = sectionId;
        UpdateSettingsTocButton(TocUpdatesBtn, TocUpdatesIcon, sectionId == SettingsSecUpdates);
        UpdateSettingsTocButton(TocGeneralBtn, TocGeneralIcon, sectionId == SettingsSecGeneral);
        UpdateSettingsTocButton(TocScrapingBtn, TocScrapingIcon, sectionId == SettingsSecScraping);
        UpdateSettingsTocButton(TocDeveloperBtn, TocDeveloperIcon, sectionId == SettingsSecDeveloper);
    }

    private static void UpdateSettingsTocButton(Button? btn, PathIcon? icon, bool active)
    {
        if (btn is not null)
        {
            btn.Classes.Set("active", active);
        }
        if (icon is not null)
        {
            icon.Foreground = Brush.Parse(active ? "#3B82F6" : "#71717A");
        }
    }

    private void OnSettingsScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_suppressSettingsScrollSpy || SettingsScrollViewer is null || SettingsContentStack is null) return;

        double maxOffsetY = Math.Max(0, SettingsScrollViewer.Extent.Height - SettingsScrollViewer.Viewport.Height);
        if (maxOffsetY <= 1) return;

        double offsetY = SettingsScrollViewer.Offset.Y;
        if (offsetY >= maxOffsetY - 4)
        {
            SetActiveSettingsTocButton(SettingsSecDeveloper);
            return;
        }

        double threshold = offsetY + 80;
        string current = SettingsSecUpdates;
        foreach ((string id, Control? sec) in new (string, Control?)[]
                 {
                     (SettingsSecUpdates, UpdatesSection),
                     (SettingsSecGeneral, GeneralSection),
                     (SettingsSecScraping, ScrapingSection),
                     (SettingsSecDeveloper, DeveloperSection)
                 })
        {
            Point? pos = sec?.TranslatePoint(new Point(0, 0), SettingsContentStack);
            if (pos.HasValue && pos.Value.Y <= threshold)
            {
                current = id;
            }
        }
        SetActiveSettingsTocButton(current);
    }

    private void OnBackToLibraryClicked(object? sender, RoutedEventArgs e)
        => NavigateBack();

    private async void OnRefreshClicked(object? sender, RoutedEventArgs e)
    {
        if (_server is not null && !_server.IsRunning && !_headlessRender)
        {
            await _server.StartAsync();
            UpdateLanStatusBadge();
            if (_discovery is not null)
            {
                _ = _discovery.SendImmediateAnnounceAsync(requestReplies: true);
            }
        }
        RefreshLibrary();
        _ = ReappraiseRomsAsync(forceRefreshUi: true);
        _ = SyncMissingArtAndMetaFromBuildAsync();
        _ = LoadCatalogAsync(forceRefresh: true);
    }

    private void OnLibraryFilterChanged(object? sender, TextChangedEventArgs e)
    {
        RenderLibraryCards();
        RenderDownloadsCards();
    }

    private void OnResetControlsClicked(object? sender, RoutedEventArgs e)
    {
        if (_selectedGame is null) return;
        CancelActiveCapture();
        GameControlsConfig fresh = PortControlsTranslator.BuildDefaultConfig(
            _selectedGame.GameTitle,
            _selectedGame.Platform,
            _selectedGame.Manifest?.DefaultControls);
        fresh.GameId = _selectedGame.GameId;
        _storage.SaveControls(fresh);
        RenderDetailControls();
        SetStatus($"Reset controls for {_selectedGame.GameTitle} to defaults.");
    }

    private async void OnPlayPrimaryClicked(object? sender, RoutedEventArgs e)
    {
        if (_selectedGame is null && _selectedCatalogItem is not null)
        {
            ShowDownloadConfirmModal(_selectedCatalogItem);
            return;
        }
        if (_selectedGame is null) return;

        bool forceProton = OperatingSystem.IsLinux() && _selectedGame.HasWindowsBinary;
        CatalogGameItem? catMatch = FindCatalogMatch(_selectedGame);
        if (catMatch is not null && IsGameUpdateAvailable(_selectedGame, catMatch))
        {
            ShowPlayUpdatePromptModal(_selectedGame, catMatch, forceProton);
            return;
        }

        await LaunchSelectedAsync(forceProton);
    }

    private async void OnUpdateSelectedGameClicked(object? sender, RoutedEventArgs e)
    {
        if (_selectedGame is null || _checkingSelectedGameUpdate || _installingUpdate) return;

        if (_selectedGameCatalogUpdate is not null)
        {
            await DownloadCatalogItemAsync(_selectedGameCatalogUpdate, showCompletionPopup: true);
            RefreshActiveDetailHeader();
            return;
        }

        InstalledGameState targetGame = _selectedGame;
        string title = GetDisplayTitle(targetGame);
        _checkingSelectedGameUpdate = true;
        UpdateGameBtn.IsEnabled = false;
        UpdateGameBtn.Content = "Checking...";
        SetStatus($"Checking for updates to {title}...");

        TaskCompletionSource<bool>? pushTcs = null;
        if (IsDevMode)
        {
            pushTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _catalogPushWaiter = pushTcs;
            EnqueuePendingRequest("refresh_catalog");
            if (_discovery is not null)
            {
                _ = _discovery.SendImmediateAnnounceAsync(requestReplies: true);
            }
        }

        bool ok = false;
        try
        {
            ok = await LoadCatalogAsync(forceRefresh: true);
            if (_shuttingDown) return;

            if (pushTcs is not null && !pushTcs.Task.IsCompleted && _selectedGame is not null && IsDevMode && HasActiveDevPcConnection)
            {
                CatalogGameItem? preCheck = FindCatalogMatch(_selectedGame);
                if (preCheck is null || !IsGameUpdateAvailable(_selectedGame, preCheck))
                {
                    await Task.WhenAny(pushTcs.Task, Task.Delay(2500));
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_catalogPushWaiter, pushTcs))
            {
                _catalogPushWaiter = null;
            }
            _checkingSelectedGameUpdate = false;
            UpdateGameBtn.IsEnabled = true;
        }

        if (_shuttingDown) return;

        InstalledGameState currentGame = _games.FirstOrDefault(g => string.Equals(g.GameId, targetGame.GameId, StringComparison.OrdinalIgnoreCase)) ?? targetGame;
        if (_selectedGame is not null && string.Equals(_selectedGame.GameId, currentGame.GameId, StringComparison.OrdinalIgnoreCase))
        {
            _selectedGame = currentGame;
            RenderDetailHeader(currentGame);
        }

        CatalogGameItem? catMatch = FindCatalogMatch(currentGame);
        if (catMatch is not null && IsGameUpdateAvailable(currentGame, catMatch))
        {
            _selectedGameCatalogUpdate = catMatch;
            SetStatus($"Update {PortVersionService.FormatDisplay(catMatch.PortVersion)} found for {title} — downloading...");
            await DownloadCatalogItemAsync(catMatch, showCompletionPopup: true);
            RefreshActiveDetailHeader();
        }
        else
        {
            string verDisplay = PortVersionService.FormatDisplay(GetEffectivePortVersion(currentGame));
            if (!ok && IsDevMode && !HasActiveDevPcConnection)
            {
                SetStatus($"Not connected to Kiln — could not check updates ({verDisplay} installed).");
                ShowPopupModal(
                    "UNAVAILABLE",
                    "Could Not Check for Updates",
                    $"Not connected to Kiln — could not check updates for {title} ({verDisplay} installed).",
                    isError: true);
            }
            else
            {
                SetStatus($"{title} is up to date ({verDisplay}).");
                ShowNoUpdatesPopup("No Updates Available", $"{title} is already up to date ({verDisplay}).");
            }
        }
    }

    internal static bool ShouldHideLauncherWindowOnGameLaunch(bool isLinux, bool isGamingMode)
        => false;

    private async Task LaunchSelectedAsync(bool forceProton)
    {
        if (_launching || _downloadingProton || _selectedGame is null || _launcher is null) return;
        InstalledGameState launchedGame = _selectedGame;

        if (GameLauncherService.RequiresProton(launchedGame, forceProton)
            && ProtonManagerService.ResolveProtonForLaunch(_storage) is null)
        {
            await PromptFirstLaunchProtonAsync(launchedGame, forceProton);
            return;
        }

        _launching = true;
        PlayPrimaryBtn.IsEnabled = false;
        string prevPlayText = PlayPrimaryBtn.Content?.ToString() ?? "Play";
        PlayPrimaryBtn.Content = "Running...";
        SetStatus($"Starting {launchedGame.GameTitle}...");

        string memcardDirPreLaunch = _storage.GetGameMemcardDir(launchedGame.GameId);
        bool hasLocalSaves = Directory.Exists(memcardDirPreLaunch)
            && Directory.EnumerateFiles(memcardDirPreLaunch, "*", SearchOption.AllDirectories).Any();
        if ((IsPrimaryHandheld || !hasLocalSaves) && CanReachAnyBuildPeer())
        {
            await TryAutoPullPrimarySavesBeforeLaunchAsync(launchedGame);
        }

        bool bugReportingEnabled = IsBugReportingEnabledForLaunch;
        WindowState prevWindowState = WindowState;
        bool hidForGame = false;
        bool windowRestored = false;
        nint golemXid = 0;
        CancellationTokenSource? focusHandoffCts = null;

        void RestoreLauncherWindow()
        {
            if (windowRestored || _headlessRender || _runningSelfTest) return;
            windowRestored = true;
            try { focusHandoffCts?.Cancel(); } catch { }
            try
            {
                if (hidForGame)
                {
                    Show();
                }
                bool isLinuxGamingMode = OperatingSystem.IsLinux() && SteamShortcutService.IsRunningInsideGamingMode();
                WindowState = isLinuxGamingMode
                    ? WindowState.FullScreen
                    : (prevWindowState == WindowState.Minimized ? WindowState.Normal : prevWindowState);
                if (isLinuxGamingMode)
                {
                    LinuxX11WindowHelper.RaiseAndFocusWindow(golemXid);
                }
                Activate();
                Focus();
                Dispatcher.UIThread.Post(() =>
                {
                    PlayPrimaryBtn.Focus();
                    if (_gamepadNavActive) UpdateGamepadFocusRingPosition();
                }, DispatcherPriority.Background);
            }
            catch
            {
            }
        }

        try
        {
            if (!_headlessRender && !_runningSelfTest)
            {
                bool isLinuxGamingMode = OperatingSystem.IsLinux() && SteamShortcutService.IsRunningInsideGamingMode();
                if (isLinuxGamingMode)
                {
                    if (ShouldHideLauncherWindowOnGameLaunch(isLinux: true, isGamingMode: true))
                    {
                        Hide();
                        hidForGame = true;
                    }
                    else
                    {
                        golemXid = LinuxX11WindowHelper.TryGetX11WindowId(this);
                        HashSet<nint> preLaunchX11Windows = LinuxX11WindowHelper.SnapshotMappedTopLevelWindows(golemXid);
                        if (WindowState == WindowState.FullScreen)
                        {
                            WindowState = WindowState.Normal;
                        }
                        LinuxX11WindowHelper.LowerWindow(golemXid);
                        focusHandoffCts = new CancellationTokenSource();
                        _ = LinuxX11WindowHelper.HandOffFocusToNewGameWindowAsync(
                            golemXid,
                            preLaunchX11Windows,
                            focusHandoffCts.Token);
                    }
                    await Task.Delay(80);
                }
                else if (WindowState != WindowState.Minimized)
                {
                    WindowState = WindowState.Minimized;
                }
            }

            LaunchResult res = await _launcher.LaunchGameAsync(
                launchedGame,
                forceProton,
                _storage.Settings.DeveloperMode,
                msg => Dispatcher.UIThread.Post(() => SetStatus(msg)),
                enableBugReporting: bugReportingEnabled);

            RestoreLauncherWindow();
            SetStatus(res.Message);
            RefreshLibrary();

            if (res.NeedsProtonDownload)
            {
                await PromptFirstLaunchProtonAsync(launchedGame, forceProton);
                return;
            }

            if (bugReportingEnabled && res.NewInGameReports.Count > 0)
            {
                if (CanReachAnyBuildPeer())
                {
                    int syncedReports = 0;
                    string lastReportMsg = "";
                    foreach (string reportPath in res.NewInGameReports)
                    {
                        var (ok, msg) = await UploadBugBundleWithReverseFallbackAsync(launchedGame.GameId, launchedGame.GameTitle, reportPath);
                        if (ok)
                        {
                            syncedReports++;
                            lastReportMsg = msg;
                        }
                        else
                        {
                            BugBundlePacker.EnqueuePendingBugReport(_storage, launchedGame.GameId, launchedGame.GameTitle, reportPath);
                        }
                    }
                    if (syncedReports > 0)
                    {
                        SetStatus(syncedReports == 1 ? lastReportMsg : $"Synced {syncedReports} in-game bug report(s) to Kiln.");
                    }
                }
                else
                {
                    foreach (string reportPath in res.NewInGameReports)
                    {
                        BugBundlePacker.EnqueuePendingBugReport(_storage, launchedGame.GameId, launchedGame.GameTitle, reportPath);
                    }
                }
            }

            if (!res.Success)
            {
                string failureSummary = res.Message;
                if (bugReportingEnabled && !res.NeedsProtonDownload && res.ProcessAttempted)
                {
                    string autoReportStatus = await ReportLaunchFailureAsync(
                        launchedGame,
                        res.LaunchMode,
                        res.ExitCode,
                        res.Message,
                        res.ExtraCrashLogPaths,
                        res.DiagnosticsReport);
                    if (!string.IsNullOrWhiteSpace(autoReportStatus))
                    {
                        failureSummary = $"{failureSummary}\n\n{autoReportStatus}";
                    }
                }

                ShowPopupModal(
                    badge: "LAUNCH FAILED",
                    title: $"Could Not Launch {launchedGame.GameTitle}",
                    summary: failureSummary,
                    isError: true);
            }
            else
            {
                if (IsPrimaryHandheld && CanReachAnyBuildPeer())
                {
                    await SendGameSavesCoreAsync(launchedGame, ResolveBuildTarget(), silentIfEmpty: true);
                }
            }
        }
        catch (Exception ex)
        {
            RestoreLauncherWindow();
            SetStatus($"Launch error: {ex.Message}");
            string autoReportStatus = bugReportingEnabled
                ? await ReportLaunchFailureAsync(
                    launchedGame,
                    "unknown",
                    -1,
                    ex.Message,
                    null)
                : "";
            string summary = string.IsNullOrWhiteSpace(autoReportStatus)
                ? ex.Message
                : $"{ex.Message}\n\n{autoReportStatus}";
            ShowPopupModal("LAUNCH FAILED", $"Could Not Launch {launchedGame.GameTitle}", summary, isError: true);
        }
        finally
        {
            RestoreLauncherWindow();
            try { focusHandoffCts?.Dispose(); } catch { }
            _launching = false;
            PlayPrimaryBtn.Content = prevPlayText;
            PlayPrimaryBtn.IsEnabled = true;
        }
    }

    private async Task PromptFirstLaunchProtonAsync(InstalledGameState game, bool forceProton)
    {
        SetStatus("Proton runtime required. Checking available GE-Proton versions...");
        try
        {
            ProtonReleaseOption? latest = await _protonManager.FetchLatestVersionAsync();
            if (latest is null)
            {
                ShowPopupModal(
                    "PROTON UNAVAILABLE",
                    "Proton Download Unavailable",
                    "Could not fetch GE-Proton releases from GitHub. Check your internet connection.",
                    isError: true);
                return;
            }

            _pendingProtonPromptOption = latest;
            _pendingLaunchAfterProtonPrompt = (game, forceProton);
            _activePromptKind = PendingUpdatePromptKind.Proton;

            UpdatePromptBadgeText.Text = "PROTON REQUIRED";
            UpdatePromptTitleText.Text = "Download proton-latest?";
            UpdatePromptSubtitleText.Text = $"{game.GameTitle} is a Windows build and requires Proton to run on Linux/SteamOS.";
            UpdatePromptListText.Text = $"• {latest.DisplayName}\n• Installs to: {_storage.ProtonRuntimesDir}\n• Sacred ROMs, Saves & Controls remain untouched.";
            UpdatePromptInstallBtn.Content = "Download proton-latest";
            UpdatePromptCancelBtn.Content = "Not Now";
            UpdatePromptOverlay.IsVisible = true;
            SyncGamepadFocusForOpenModal(UpdatePromptInstallBtn);
        }
        catch (Exception ex)
        {
            ShowPopupModal(
                "PROTON CHECK FAILED",
                "Could Not Check Proton",
                $"Failed to reach GE-Proton releases on GitHub: {ex.Message}",
                isError: true);
        }
    }

    private async void OnPushSavesClicked(object? sender, RoutedEventArgs e)
    {
        if (_selectedGame is null) return;
        (string Host, int Port)? target = ResolveBuildTarget();
        if (target is null && !CanReachAnyBuildPeer())
        {
            SetStatus("No Kiln PC found on LAN. Enter PC IP in Settings.");
            return;
        }

        await SendGameSavesCoreAsync(_selectedGame, target, silentIfEmpty: false);
    }

    private async Task<bool> PushSavesCoreAsync(InstalledGameState game, (string Host, int Port) target, bool silentIfEmpty)
    {
        var (sent, _, _) = await SendGameSavesCoreAsync(game, target, silentIfEmpty);
        return sent;
    }

    private async Task<(bool Sent, SaveSyncStatus? Status, string Message)> SendGameSavesCoreAsync(
        InstalledGameState game,
        (string Host, int Port)? target,
        bool silentIfEmpty)
    {
        string memcardDir = _storage.GetGameMemcardDir(game.GameId);
        bool hasFiles = Directory.Exists(memcardDir) && Directory.EnumerateFiles(memcardDir, "*", SearchOption.AllDirectories).Any();
        if (!hasFiles)
        {
            if (!silentIfEmpty)
            {
                string emptyMsg = $"No local save files found for {game.GameTitle}.";
                SetStatus(emptyMsg);
                return (false, null, emptyMsg);
            }
            return (false, null, "No local save files.");
        }

        string tmpZip = Path.Combine(_storage.SavesStagingDir, $".push_{Guid.NewGuid():N}.zip");
        try
        {
            if (_catalogViaReversePush || target is null)
            {
                if (!CanReachAnyBuildPeer())
                {
                    string noPeer = "No Kiln PC found on LAN. Enter PC IP in Settings.";
                    SetStatus(noPeer);
                    return (false, null, noPeer);
                }
                SetStatus($"Requesting PC to pull saves for {game.GameTitle}...");
                var res = await SendReverseRequestAndWaitAsync("push_saves", game.GameId, null, TimeSpan.FromSeconds(60));
                if (!string.Equals(res.Phase, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(res.Message);
                }
                SetStatus($"PC Save Send: {res.Message}");
                RefreshLibrary();
                return ParseReverseSaveSendResult(res.Message);
            }

            SaveRevisionState rev = _storage.RefreshSaveRevision(game.GameId, "Golem");
            SetStatus($"Packing & sending saves (r{rev.Revision}) for {game.GameTitle}...");
            await SaveStagingManager.CreateSaveZipAsync(
                memcardDir,
                game.GameId,
                game.GameTitle,
                game.Platform,
                _storage.Settings.DeviceAlias,
                tmpZip,
                rev.Revision,
                rev.LastSyncedRevision);

            SaveSyncResponse? resp = await _client.PushSavesAsync(target.Value.Host, target.Value.Port, game.GameId, tmpZip);
            if (resp is not null && resp.Status is SaveSyncStatus.AutoPromoted or SaveSyncStatus.Identical)
            {
                _storage.RecordSyncedSaveRevision(game.GameId, Math.Max(1, rev.Revision), "Golem");
            }
            string statusMsg = resp is null ? "Saves sent to PC." : $"PC Save Send: {resp.Status} — {resp.Message}";
            SetStatus(statusMsg);
            RefreshLibrary();
            bool ok = resp is null || resp.Status is SaveSyncStatus.AutoPromoted or SaveSyncStatus.Identical;
            return (ok, resp?.Status ?? SaveSyncStatus.AutoPromoted, resp?.Message ?? "Saves sent.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException)
        {
            if (!_catalogViaReversePush && CanReachAnyBuildPeer())
            {
                try
                {
                    _catalogViaReversePush = true;
                    SetStatus($"Requesting PC to pull saves for {game.GameTitle}...");
                    var res = await SendReverseRequestAndWaitAsync("push_saves", game.GameId, null, TimeSpan.FromSeconds(60));
                    if (!string.Equals(res.Phase, "completed", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(res.Message);
                    }
                    SetStatus($"PC Save Send: {res.Message}");
                    RefreshLibrary();
                    return ParseReverseSaveSendResult(res.Message);
                }
                catch (Exception revEx)
                {
                    SetStatus($"Send saves failed: {revEx.Message}");
                    return (false, null, revEx.Message);
                }
            }
            SetStatus($"Send saves failed: {ex.Message}");
            return (false, null, ex.Message);
        }
        catch (Exception ex)
        {
            SetStatus($"Send saves failed: {ex.Message}");
            return (false, null, ex.Message);
        }
        finally
        {
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
        }
    }

    private static (bool Sent, SaveSyncStatus? Status, string Message) ParseReverseSaveSendResult(string message)
    {
        bool revIdentical = message.Contains("already match", StringComparison.OrdinalIgnoreCase)
            || message.Contains("identical", StringComparison.OrdinalIgnoreCase);
        bool revConflict = message.Contains("conflict", StringComparison.OrdinalIgnoreCase)
            || message.Contains("confirmation", StringComparison.OrdinalIgnoreCase);
        SaveSyncStatus revStatus = revConflict
            ? SaveSyncStatus.ConflictHeld
            : revIdentical
                ? SaveSyncStatus.Identical
                : SaveSyncStatus.AutoPromoted;
        return (!revConflict, revStatus, message);
    }

    private async void OnSendAllSavesClicked(object? sender, RoutedEventArgs e)
    {
        if (_sendingAllSaves) return;

        (string Host, int Port)? target = ResolveBuildTarget();
        if (target is null && !CanReachAnyBuildPeer())
        {
            const string msg = "No Kiln PC connected on LAN. Link your PC first.";
            SendAllSavesStatusText.Foreground = Brush.Parse("#F87171");
            SendAllSavesStatusText.Text = msg;
            SetStatus(msg);
            return;
        }

        List<InstalledGameState> withSaves = _games
            .Where(g =>
            {
                string dir = _storage.GetGameMemcardDir(g.GameId);
                return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any();
            })
            .ToList();

        if (withSaves.Count == 0)
        {
            const string emptyMsg = "No local save files found to send.";
            SendAllSavesStatusText.Foreground = Brush.Parse("#94A3B8");
            SendAllSavesStatusText.Text = emptyMsg;
            SetStatus(emptyMsg);
            return;
        }

        _sendingAllSaves = true;
        SendAllSavesBtn.IsEnabled = false;
        SendAllSavesBtn.Content = "Sending...";
        SendAllSavesStatusText.Foreground = Brush.Parse("#CBD5E1");

        int sentCount = 0;
        int identicalCount = 0;
        int conflictCount = 0;
        int failedCount = 0;
        string? firstErr = null;

        try
        {
            for (int i = 0; i < withSaves.Count; i++)
            {
                InstalledGameState g = withSaves[i];
                SendAllSavesStatusText.Text = $"Sending ({i + 1}/{withSaves.Count}): {g.GameTitle}...";
                var (sent, status, msg) = await SendGameSavesCoreAsync(g, target, silentIfEmpty: true);
                if (!sent)
                {
                    if (status == SaveSyncStatus.ConflictHeld)
                    {
                        conflictCount++;
                    }
                    else
                    {
                        failedCount++;
                        firstErr ??= msg;
                    }
                }
                else if (status == SaveSyncStatus.Identical)
                {
                    identicalCount++;
                }
                else
                {
                    sentCount++;
                }
            }

            var parts = new List<string>();
            if (sentCount > 0) parts.Add($"{sentCount} sent");
            if (identicalCount > 0) parts.Add($"{identicalCount} already matched");
            if (conflictCount > 0) parts.Add($"{conflictCount} staged as conflict on PC");
            if (failedCount > 0) parts.Add($"{failedCount} failed");

            string summary = parts.Count > 0
                ? $"Finished: {string.Join(", ", parts)}."
                : "No saves transferred.";
            if (!string.IsNullOrWhiteSpace(firstErr) && failedCount > 0)
            {
                summary += $" ({firstErr})";
            }

            SendAllSavesStatusText.Foreground = Brush.Parse(
                failedCount > 0 && sentCount == 0 && identicalCount == 0
                    ? "#F87171"
                    : conflictCount > 0 || failedCount > 0
                        ? "#FCD34D"
                        : "#6EE7B7");
            SendAllSavesStatusText.Text = summary;
            SetStatus($"Send All Saves: {summary}");
        }
        finally
        {
            _sendingAllSaves = false;
            SendAllSavesBtn.Content = "Send All Save Files";
            SendAllSavesBtn.IsEnabled = true;
        }
    }

    private async void OnPullSavesClicked(object? sender, RoutedEventArgs e)
    {
        if (_selectedGame is null) return;
        (string Host, int Port)? target = ResolveBuildTarget();
        if (target is null)
        {
            SetStatus("No Kiln PC found on LAN. Enter PC IP in Settings.");
            return;
        }

        await PullSavesCoreAsync(_selectedGame, target.Value);
    }

    private async Task TryAutoPullPrimarySavesBeforeLaunchAsync(InstalledGameState game)
    {
        try
        {
            CatalogGameItem? cat = _catalog.FirstOrDefault(c =>
                string.Equals(c.GameId, game.GameId, StringComparison.OrdinalIgnoreCase));
            if (cat is not null && !string.IsNullOrEmpty(cat.SaveCompositeSha256))
            {
                SaveRevisionState localRev = _storage.RefreshSaveRevision(game.GameId, "Golem");
                if (string.Equals(localRev.CompositeSha256, cat.SaveCompositeSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                bool localStrictlyAhead = localRev.Revision > cat.SaveRevision
                    && cat.SaveRevision <= localRev.LastSyncedRevision;
                if (localStrictlyAhead)
                {
                    return;
                }
            }

            (string Host, int Port)? target = ResolveBuildTarget();
            if (_catalogViaReversePush || target is null)
            {
                if (!CanReachAnyBuildPeer()) return;
                SetStatus($"Syncing latest saves for {game.GameTitle} before launch...");
                var revRes = await SendReverseRequestAndWaitAsync("pull_saves", game.GameId, null, TimeSpan.FromSeconds(15));
                if (string.Equals(revRes.Phase, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    RefreshLibrary();
                    SetStatus($"Pre-launch save sync: {revRes.Message}");
                }
                return;
            }

            SetStatus($"Syncing latest saves for {game.GameTitle} before launch...");
            string tmpZip = Path.Combine(_storage.SavesStagingDir, $".prelaunch_{Guid.NewGuid():N}.zip");
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(3000));
                await _client.PullSavesAsync(target.Value.Host, target.Value.Port, game.GameId, tmpZip, cts.Token);

                SaveRevisionState localRev = _storage.RefreshSaveRevision(game.GameId, "Golem");
                SaveSyncResponse resp = await SaveStagingManager.StageAndEvaluateIncomingSaveZipAsync(
                    tmpZip,
                    _storage.GetGameMemcardDir(game.GameId),
                    _storage.GetGameStagingDir(game.GameId),
                    _storage.GetGameBackupDir(game.GameId),
                    game.GameId,
                    game.GameTitle,
                    game.Platform,
                    localRev,
                    _storage.GetSaveRevisionPath(game.GameId),
                    "Golem");
                if (resp.Status == SaveSyncStatus.AutoPromoted)
                {
                    _storage.MarkAllCurrentSavesOrigin(game.GameId, "Golem");
                    RefreshLibrary();
                    SetStatus($"Pre-launch save sync: loaded latest {game.GameTitle} saves from Kiln.");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException)
            {
                if (CanReachAnyBuildPeer())
                {
                    _catalogViaReversePush = true;
                    var revRes = await SendReverseRequestAndWaitAsync("pull_saves", game.GameId, null, TimeSpan.FromSeconds(15));
                    if (string.Equals(revRes.Phase, "completed", StringComparison.OrdinalIgnoreCase))
                    {
                        RefreshLibrary();
                        SetStatus($"Pre-launch save sync: {revRes.Message}");
                    }
                }
            }
            finally
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            }
        }
        catch
        {
        }
    }

    private async Task<bool> PullSavesCoreAsync(InstalledGameState game, (string Host, int Port) target)
    {
        string tmpZip = Path.Combine(_storage.SavesStagingDir, $".pull_{Guid.NewGuid():N}.zip");
        try
        {
            if (_catalogViaReversePush)
            {
                SetStatus($"Requesting PC to push saves for {game.GameTitle}...");
                var res = await SendReverseRequestAndWaitAsync("pull_saves", game.GameId, null, TimeSpan.FromSeconds(60));
                if (!string.Equals(res.Phase, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(res.Message);
                }
                SetStatus($"Save Pull: {res.Message}");
                RefreshLibrary();
                return true;
            }

            SetStatus($"Pulling saves for {game.GameTitle} from Kiln...");
            await _client.PullSavesAsync(target.Host, target.Port, game.GameId, tmpZip);

            SaveRevisionState localRev = _storage.RefreshSaveRevision(game.GameId, "Golem");
            SaveSyncResponse resp = await SaveStagingManager.StageAndEvaluateIncomingSaveZipAsync(
                tmpZip,
                _storage.GetGameMemcardDir(game.GameId),
                _storage.GetGameStagingDir(game.GameId),
                _storage.GetGameBackupDir(game.GameId),
                game.GameId,
                game.GameTitle,
                game.Platform,
                localRev,
                _storage.GetSaveRevisionPath(game.GameId),
                "Golem");

            if (resp.Status == SaveSyncStatus.AutoPromoted)
            {
                _storage.MarkAllCurrentSavesOrigin(game.GameId, "Golem");
            }
            SetStatus($"Save Pull: {resp.Status} — {resp.Message}");
            RefreshLibrary();
            return resp.Status == SaveSyncStatus.AutoPromoted;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException)
        {
            if (!_catalogViaReversePush)
            {
                try
                {
                    _catalogViaReversePush = true;
                    SetStatus($"Requesting PC to push saves for {game.GameTitle}...");
                    var res = await SendReverseRequestAndWaitAsync("pull_saves", game.GameId, null, TimeSpan.FromSeconds(60));
                    if (!string.Equals(res.Phase, "completed", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(res.Message);
                    }
                    SetStatus($"Save Pull: {res.Message}");
                    RefreshLibrary();
                    return true;
                }
                catch (Exception revEx)
                {
                    SetStatus($"Pull saves failed: {revEx.Message}");
                    return false;
                }
            }
            SetStatus($"Pull saves failed: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            SetStatus($"Pull saves failed: {ex.Message}");
            return false;
        }
        finally
        {
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
        }
    }

    private bool CanReachAnyBuildPeer()
    {
        if (!IsDevMode) return false;
        if (IsWiredMode)
        {
            return IsWiredLinkConfigured && IsWiredConnected;
        }
        if (ResolveBuildTarget() is not null || IsLatchedToBuild) return true;
        return _discovery?.GetPeers().Any(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase) && !p.IsDirectWired) == true;
    }

    private bool IsBugReportingEnabledForLaunch => IsDevMode && (HasActiveDevPcConnection || CanReachAnyBuildPeer());

    private async Task RecoverUncleanLaunchSessionAsync()
    {
        try
        {
            ActiveLaunchSessionRecord? rec = BugBundlePacker.ReadActiveLaunchSession(_storage);
            if (rec is null) return;
            BugBundlePacker.ClearActiveLaunchSession(_storage);
            if (!IsBugReportingEnabledForLaunch) return;

            DateTime startedUtc = DateTime.TryParse(rec.StartedUtc, out DateTime parsed)
                ? parsed.ToUniversalTime()
                : DateTime.UtcNow.AddMinutes(-15);

            InstalledGameState game = _games.FirstOrDefault(g =>
                string.Equals(g.GameId, rec.GameId, StringComparison.OrdinalIgnoreCase))
                ?? new InstalledGameState
                {
                    GameId = rec.GameId,
                    GameTitle = rec.GameTitle,
                    Platform = rec.Platform,
                    ActiveVersion = rec.ActiveVersion,
                    LastLaunchMode = rec.LaunchMode
                };

            List<string> logs = GameLauncherService.CollectSessionCrashLogs(rec.ReleaseDir, rec.ExeDir, startedUtc);
            string summary = "[AUTO HANG / FORCE-QUIT REPORT] Previous session did not exit cleanly (game hung or was force-quit).";
            string hangDiag = $"Unclean prior session recovered\nReleaseDir: {rec.ReleaseDir}\nExeDir: {rec.ExeDir}\nStartedUtc: {rec.StartedUtc}\nLaunchMode: {rec.LaunchMode}\nExtraLogsFound: {(logs.Count > 0 ? string.Join(", ", logs.Select(Path.GetFileName)) : "<none>")}";
            string crashZip = await BugBundlePacker.CreateLaunchFailureBugBundleAsync(
                _storage,
                game,
                string.IsNullOrWhiteSpace(rec.LaunchMode) ? "unknown" : rec.LaunchMode,
                -9,
                summary,
                logs,
                launchDiagnostics: hangDiag);

            BugBundlePacker.EnqueuePendingBugReport(_storage, rec.GameId, rec.GameTitle, crashZip);
            SetStatus($"Recovered crash/hang report from previous {rec.GameTitle} session.");
            await TryFlushPendingBugReportsAsync();
        }
        catch
        {
        }
    }

    private async Task<string> ReportLaunchFailureAsync(
        InstalledGameState game,
        string launchMode,
        int exitCode,
        string failureSummary,
        IEnumerable<string>? extraLogPaths,
        string? launchDiagnostics = null)
    {
        if (!IsBugReportingEnabledForLaunch) return "";
        try
        {
            string crashZip = await BugBundlePacker.CreateLaunchFailureBugBundleAsync(
                _storage,
                game,
                launchMode,
                exitCode,
                failureSummary,
                extraLogPaths,
                launchDiagnostics: launchDiagnostics);

            if (CanReachAnyBuildPeer())
            {
                var (ok, _) = await UploadBugBundleWithReverseFallbackAsync(game.GameId, game.GameTitle, crashZip);
                if (ok)
                {
                    return "Crash bug report automatically sent to Kiln.";
                }
            }

            BugBundlePacker.EnqueuePendingBugReport(_storage, game.GameId, game.GameTitle, crashZip);
            return "Crash bug report saved locally and queued to sync when Kiln is reachable.";
        }
        catch
        {
            return "";
        }
    }

    private async Task TryFlushPendingBugReportsAsync()
    {
        if (_shuttingDown || !IsBugReportingEnabledForLaunch || !CanReachAnyBuildPeer()) return;
        if (!await _pendingBugFlushLock.WaitAsync(0)) return;
        try
        {
            List<PendingBugReportRecord> pending = BugBundlePacker.ListPendingBugReports(_storage);
            if (pending.Count == 0) return;

            int sent = 0;
            foreach (PendingBugReportRecord item in pending)
            {
                if (!CanReachAnyBuildPeer()) break;
                var (ok, _) = await UploadBugBundleWithReverseFallbackAsync(item.GameId, item.GameTitle, item.ZipPath);
                if (ok)
                {
                    BugBundlePacker.RemovePendingBugReport(_storage, item.ZipPath);
                    sent++;
                }
            }

            if (sent > 0)
            {
                SetStatus($"Synced {sent} queued crash bug report(s) to Kiln.");
            }
        }
        catch
        {
        }
        finally
        {
            _pendingBugFlushLock.Release();
        }
    }

    private async Task<(bool Ok, string Message)> UploadBugBundleWithReverseFallbackAsync(
        string gameId,
        string gameTitle,
        string zipPath)
    {
        if (!File.Exists(zipPath))
        {
            return (false, $"Bug bundle not found: {Path.GetFileName(zipPath)}");
        }

        string fileName = Path.GetFileName(zipPath);
        (string Host, int Port)? target = ResolveBuildTarget();
        bool tryReverse = target is null || _catalogViaReversePush;

        if (!tryReverse && target is not null)
        {
            try
            {
                using var directCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                BugBundleUploadResult? directRes = await _client.SendBugBundleAsync(
                    target.Value.Host,
                    target.Value.Port,
                    gameId,
                    gameTitle,
                    zipPath,
                    ct: directCts.Token);
                return (true, directRes?.Message ?? $"Uploaded {fileName} to Kiln.");
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException)
            {
                tryReverse = true;
            }
        }

        if (tryReverse && CanReachAnyBuildPeer())
        {
            SetStatus($"Requesting PC to pull bug bundle '{fileName}'...");
            HandheldTransferStatusUpdate rev = await SendReverseRequestAndWaitAsync(
                "push_bug_bundle",
                gameId,
                null,
                TimeSpan.FromSeconds(30),
                fileName: fileName,
                gameTitle: gameTitle);
            if (!string.Equals(rev.Phase, "completed", StringComparison.OrdinalIgnoreCase))
            {
                return (false, string.IsNullOrWhiteSpace(rev.Message) ? $"PC failed to pull {fileName}." : rev.Message);
            }
            return (true, string.IsNullOrWhiteSpace(rev.Message) ? $"Synced {fileName} via wireless reverse pull." : rev.Message);
        }

        return (false, "No Kiln PC found on LAN.");
    }

    private async void OnSendBugBundleClicked(object? sender, RoutedEventArgs e)
    {
        if (_selectedGame is null) return;
        if (!IsBugReportingEnabledForLaunch || !CanReachAnyBuildPeer())
        {
            SetStatus("Connect to Kiln (Wireless or Wired) in Developer Mode to send bug bundles.");
            return;
        }

        SendBugBundleBtn.IsEnabled = false;
        try
        {
            SetStatus($"Packaging bug bundle for {_selectedGame.GameTitle}...");
            string bundlePath = await BugBundlePacker.CreateHandheldBugBundleAsync(
                _storage,
                _selectedGame,
                DevNoteBox.Text ?? "",
                DevIncludeMemcardBox.IsChecked == true);

            var (ok, msg) = await UploadBugBundleWithReverseFallbackAsync(_selectedGame.GameId, _selectedGame.GameTitle, bundlePath);
            if (!ok)
            {
                SetStatus($"Bug bundle upload failed: {msg}");
                return;
            }

            foreach (string inGameZip in BugBundlePacker.ListInGameBugReports(_storage, _selectedGame.GameId))
            {
                await UploadBugBundleWithReverseFallbackAsync(_selectedGame.GameId, _selectedGame.GameTitle, inGameZip);
            }

            SetStatus(msg);
            DevNoteBox.Text = "";
        }
        catch (Exception ex)
        {
            SetStatus($"Bug bundle upload failed: {ex.Message}");
        }
        finally
        {
            SendBugBundleBtn.IsEnabled = true;
        }
    }

    private void LoadSettingsUi()
    {
        _loadingUi = true;
        DevModeToggle.IsChecked = _storage.Settings.DeveloperMode;
        ManualBuildHostBox.Text = _storage.Settings.ManualBuildHost;
        ManualBuildPortBox.Text = _storage.Settings.ManualBuildPort.ToString();
        AutoUpdateToggle.IsChecked = _storage.Settings.AutoUpdateOnLaunch;
        if (UiScaleCombo is not null)
        {
            string mode = (_storage.Settings.UiScaleMode ?? "auto").Trim().ToLowerInvariant();
            int sel = mode switch
            {
                "100" => 1,
                "115" => 2,
                "125" => 2,
                "140" => 3,
                "150" => 3,
                "175" => 4,
                "188" => 5,
                "200" => 6,
                _ => 0
            };
            UiScaleCombo.SelectedIndex = sel;
        }
        _loadingUi = false;

        LoadProtonSettingsUi();
        LinuxDesktopRegPanel.IsVisible = OperatingSystem.IsLinux();
        StoragePathsText.Text = $"{_storage.RootDir} ({SyncPathHelper.FormatBytes(_storage.GetFreeSpaceBytes())} free)";
        UpdateRomsFolderStatusText();
        AppUpdateVersionText.Text = $"Installed Version: {AppVersionInfo.FormatDisplay(_currentBuild.Version)}";
        SettingsVersionFooterText.Text = $"Golem {AppVersionInfo.FormatDisplay(_currentBuild.Version)}";
        RefreshDevSgdbKeyUi();
        RefreshPairingUi();
        UpdateDevModeUi();
    }

    internal static double ComputeTargetTotalUiScale(string? mode, int physicalWidth, int physicalHeight)
    {
        string normalized = (mode ?? "auto").Trim().ToLowerInvariant();
        if (normalized == "100") return 1.0;
        if (normalized == "115") return 1.15;
        if (normalized == "125") return 1.25;
        if (normalized == "140") return 1.40;
        if (normalized == "150") return 1.50;
        if (normalized == "175") return 1.75;
        if (normalized == "188") return 1.875;
        if (normalized == "200") return 2.00;

        if (physicalWidth <= 0 || physicalHeight <= 0) return 1.0;
        double raw = Math.Min(physicalWidth / 1024.0, physicalHeight / 640.0);
        double quantized = Math.Round(raw * 16.0) / 16.0;
        return Math.Clamp(quantized, 1.0, 3.0);
    }

    internal static double ComputeUiScaleFactor(
        string? mode,
        int physicalWidth,
        int physicalHeight,
        double osScaling,
        double windowLogicalWidth,
        double windowLogicalHeight,
        bool isFullscreenOrMaximized = true)
    {
        double safeOsScale = osScaling > 0.1 ? osScaling : 1.0;
        int effPhysW;
        int effPhysH;
        if (isFullscreenOrMaximized && physicalWidth > 0 && physicalHeight > 0)
        {
            if (windowLogicalWidth > 100 && windowLogicalHeight > 100)
            {
                int winPhysW = (int)Math.Round(windowLogicalWidth * safeOsScale);
                int winPhysH = (int)Math.Round(windowLogicalHeight * safeOsScale);
                effPhysW = Math.Min(physicalWidth, winPhysW);
                effPhysH = Math.Min(physicalHeight, winPhysH);
            }
            else
            {
                effPhysW = physicalWidth;
                effPhysH = physicalHeight;
            }
        }
        else
        {
            effPhysW = (int)Math.Round((windowLogicalWidth > 0 ? windowLogicalWidth : physicalWidth / safeOsScale) * safeOsScale);
            effPhysH = (int)Math.Round((windowLogicalHeight > 0 ? windowLogicalHeight : physicalHeight / safeOsScale) * safeOsScale);
        }

        double targetTotal = ComputeTargetTotalUiScale(mode, effPhysW, effPhysH);
        double layoutFactor = targetTotal / safeOsScale;
        if (Math.Abs(layoutFactor - 1.0) < 0.025)
        {
            return 1.0;
        }
        return Math.Clamp(layoutFactor, 0.5, 3.0);
    }

    private void ApplyUiScale()
    {
        if (_rootUiScaleTransform is null) return;

        if (_runningSelfTest || _headlessRender)
        {
            _rootUiScaleTransform.ScaleX = 1.0;
            _rootUiScaleTransform.ScaleY = 1.0;
            return;
        }

        int physW = 0;
        int physH = 0;
        double osScale = 1.0;
        try
        {
            var screen = Screens?.ScreenFromWindow(this) ?? Screens?.Primary;
            if (screen is not null)
            {
                physW = screen.Bounds.Width;
                physH = screen.Bounds.Height;
                osScale = screen.Scaling > 0.1 ? screen.Scaling : 1.0;
            }
        }
        catch { }

        double winW = Bounds.Width > 100 ? Bounds.Width : Width;
        double winH = Bounds.Height > 100 ? Bounds.Height : Height;
        bool isFullOrMax = WindowState is WindowState.FullScreen or WindowState.Maximized
            || SteamShortcutService.IsRunningInsideGamingMode();
        double factor = ComputeUiScaleFactor(
            _storage.Settings.UiScaleMode,
            physW,
            physH,
            osScale,
            winW,
            winH,
            isFullOrMax);

        bool changed = Math.Abs(_rootUiScaleTransform.ScaleX - factor) > 0.005
            || Math.Abs(_rootUiScaleTransform.ScaleY - factor) > 0.005;
        _rootUiScaleTransform.ScaleX = factor;
        _rootUiScaleTransform.ScaleY = factor;

        if (UiScaleStatusText is not null)
        {
            int pct = (int)Math.Round(osScale * factor * 100.0);
            string mode = (_storage.Settings.UiScaleMode ?? "auto").Trim().ToLowerInvariant();
            string resInfo = physW > 0 && physH > 0 ? $" on {physW}×{physH} display" : "";
            string nativeNote = Math.Abs(factor - 1.0) < 0.01 && osScale > 1.05 ? " (native DPI)" : "";
            UiScaleStatusText.Text = mode == "auto"
                ? $"Auto-scales every screen to match Steam Deck proportions (1024×640 logical). Active: {pct}%{nativeNote}{resInfo}."
                : $"Manual UI scale active: {pct}%{nativeNote}{resInfo}.";
        }

        if (changed)
        {
            Dispatcher.UIThread.Post(() => ApplyResponsiveLayout(forcePanelWidthUpdate: true), DispatcherPriority.Background);
        }
    }

    private void OnUiScaleChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || UiScaleCombo is null) return;
        string mode = (UiScaleCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        _storage.Settings.UiScaleMode = mode;
        _storage.SaveSettings(_storage.Settings);
        ApplyUiScale();
        SetStatus($"UI scale set to {(mode == "auto" ? "Auto" : mode + "%")}.");
    }

    private void UpdateRomsFolderStatusText()
    {
        if (RomsFolderStatusText is null) return;
        int total = _appraisedRoms.Count;
        int paired = _pairedRomByGameId.Count;
        RomsFolderStatusText.Text = total > 0
            ? $"{_storage.RomsDir} — {total} ROM(s) found, {paired} paired with catalog/library projects (read-only; nothing is dumped or extracted)."
            : $"{_storage.RomsDir} — Drop your retail ROMs/ISOs here and Golem automatically pairs them with matching catalog projects (read-only; nothing is dumped or extracted).";
    }

    private List<RomProjectCandidate> CollectRomProjectCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<RomProjectCandidate>();

        foreach (CatalogGameItem item in _catalog)
        {
            if (string.IsNullOrWhiteSpace(item.GameId) || !seen.Add(item.GameId)) continue;
            candidates.Add(new RomProjectCandidate
            {
                GameId = item.GameId,
                GameKey = item.GameKey,
                Title = item.Title,
                DisplayTitle = item.DisplayTitle,
                Platform = item.Platform,
                RomFileName = item.RomFileName,
                RomSha256 = null
            });
        }

        foreach (InstalledGameState g in _games)
        {
            if (string.IsNullOrWhiteSpace(g.GameId) || !seen.Add(g.GameId)) continue;
            candidates.Add(new RomProjectCandidate
            {
                GameId = g.GameId,
                GameKey = "",
                Title = g.GameTitle,
                DisplayTitle = g.Metadata?.DisplayTitle ?? g.GameTitle,
                Platform = g.Platform,
                RomFileName = g.RomFileName,
                RomSha256 = g.RomSha256
            });
        }

        return candidates;
    }

    private void StartRomsFolderWatcher()
    {
        if (_headlessRender || _romsWatcher is not null) return;
        try
        {
            Directory.CreateDirectory(_storage.RomsDir);
            var watcher = new FileSystemWatcher(_storage.RomsDir)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
            };
            FileSystemEventHandler onChanged = (_, ev) =>
            {
                if (_shuttingDown) return;
                if (ev.Name is not null && ev.Name.Contains("roms_index.json", StringComparison.OrdinalIgnoreCase)) return;
                ScheduleDebouncedRomReappraisal();
            };
            RenamedEventHandler onRenamed = (_, _) =>
            {
                if (_shuttingDown) return;
                ScheduleDebouncedRomReappraisal();
            };
            watcher.Created += onChanged;
            watcher.Deleted += onChanged;
            watcher.Changed += onChanged;
            watcher.Renamed += onRenamed;
            watcher.EnableRaisingEvents = true;
            _romsWatcher = watcher;
        }
        catch
        {
        }
    }

    private void ScheduleDebouncedRomReappraisal()
    {
        try { _romsRescanDebounceCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _romsRescanDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(600, cts.Token).ConfigureAwait(false);
                if (!cts.IsCancellationRequested && !_shuttingDown)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => ReappraiseRomsAsync());
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private async Task ReappraiseRomsAsync(bool forceRefreshUi = false)
    {
        if (_shuttingDown) return;
        List<RomProjectCandidate> candidates = CollectRomProjectCandidates();
        var (scanned, paired) = await Task.Run(
            () => RomAppraisalService.PairProjectsWithRoms(_storage.RomsDir, candidates))
            .ConfigureAwait(false);

        if (_shuttingDown) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_shuttingDown) return;
            bool changed = forceRefreshUi
                || scanned.Count != _appraisedRoms.Count
                || paired.Count != _pairedRomByGameId.Count
                || paired.Any(kvp => !_pairedRomByGameId.TryGetValue(kvp.Key, out var old)
                    || !string.Equals(old.Rom.FullPath, kvp.Value.Rom.FullPath, StringComparison.OrdinalIgnoreCase));

            _appraisedRoms = scanned;
            _pairedRomByGameId = paired;
            UpdateRomsFolderStatusText();

            if (changed)
            {
                RefreshLibrary();
                if (_activePage == PageDetail && _selectedGame is not null)
                {
                    RenderDetailInfo();
                }
            }
        });
    }

    private void OnOpenRomsFolderClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_storage.RomsDir);
            if (OperatingSystem.IsWindows())
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = _storage.RomsDir,
                    UseShellExecute = true
                });
            }
            else if (OperatingSystem.IsMacOS())
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("open", _storage.RomsDir) { UseShellExecute = false });
            }
            else
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("xdg-open", _storage.RomsDir) { UseShellExecute = false });
            }
            SetStatus($"Opened ROMs folder: {_storage.RomsDir}");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not open ROMs folder: {ex.Message}");
        }
    }

    private async void OnRescanRomsClicked(object? sender, RoutedEventArgs e)
    {
        if (ScanRomsFolderBtn is not null) ScanRomsFolderBtn.IsEnabled = false;
        if (InfoYouBringRescanBtn is not null) InfoYouBringRescanBtn.IsEnabled = false;
        try
        {
            await ReappraiseRomsAsync(forceRefreshUi: true);
            SetStatus($"Appraised {_appraisedRoms.Count} ROM(s); paired {_pairedRomByGameId.Count} project(s).");
        }
        finally
        {
            if (ScanRomsFolderBtn is not null) ScanRomsFolderBtn.IsEnabled = true;
            if (InfoYouBringRescanBtn is not null) InfoYouBringRescanBtn.IsEnabled = true;
        }
    }

    private async void OnRegisterLinuxAppClicked(object? sender, RoutedEventArgs e)
        => await AddSteamShortcutAsync(showResultPopup: true);

    private async Task AddSteamShortcutAsync(bool showResultPopup)
    {
        if (RegisterLinuxAppBtn is not null)
        {
            RegisterLinuxAppBtn.IsEnabled = false;
            RegisterLinuxAppBtn.Content = "Adding...";
        }

        if (showResultPopup)
        {
            ShowProgressOverlay("Adding Steam Shortcut", "Updating Steam Non-Steam Games library...", 40, showDownloadControls: false);
        }

        try
        {
            SteamShortcutResult result = await Task.Run(() => SteamShortcutService.AddGolemPlayToSteamAsync());
            if (showResultPopup)
            {
                HideProgressOverlay();
            }

            if (LinuxDesktopStatusText is not null)
            {
                LinuxDesktopStatusText.Text = result.Message;
            }
            SetStatus(result.Message);

            if (result.Success)
            {
                _storage.Settings.SteamShortcutPromptHandled = true;
                _storage.SaveSettings(_storage.Settings);
            }

            if (showResultPopup)
            {
                ShowPopupModal(
                    result.Success ? "STEAM SHORTCUT" : "SHORTCUT ERROR",
                    result.Success ? "Steam Shortcut Ready" : "Could Not Add Steam Shortcut",
                    result.Message,
                    isError: !result.Success);
            }
        }
        catch (Exception ex)
        {
            if (showResultPopup)
            {
                HideProgressOverlay();
                ShowPopupModal("SHORTCUT ERROR", "Could Not Add Steam Shortcut", ex.Message, isError: true);
            }
            if (LinuxDesktopStatusText is not null)
            {
                LinuxDesktopStatusText.Text = $"Add Steam Shortcut failed: {ex.Message}";
            }
            SetStatus($"Add Steam Shortcut failed: {ex.Message}");
        }
        finally
        {
            if (RegisterLinuxAppBtn is not null)
            {
                RegisterLinuxAppBtn.IsEnabled = true;
                RegisterLinuxAppBtn.Content = "Add Steam Shortcut";
            }
        }
    }

    private void ShowSteamShortcutFirstRunModal()
    {
        _pendingProtonPromptOption = null;
        _pendingLaunchAfterProtonPrompt = null;
        _pendingDownloadConfirmItem = null;
        _activePromptKind = PendingUpdatePromptKind.SteamShortcutFirstRun;

        UpdatePromptBadgeText.Text = "STEAM SHORTCUT";
        UpdatePromptTitleText.Text = "Do you want to add as non-steam game?";
        UpdatePromptSubtitleText.Text = "Add Golem to your Steam Library so you can launch it directly from SteamOS Gaming Mode.";
        UpdatePromptListText.Text =
            "• Adds Golem and its cover artwork directly to Steam Non-Steam Games.\n" +
            "• In Desktop Mode, Steam may briefly restart in the background so Gaming Mode picks up the new shortcut.\n" +
            "• Note: If you choose No, you can still add it anytime later from Settings → General → Add Steam Shortcut.";
        UpdatePromptInstallBtn.Content = "Yes, Add Shortcut";
        UpdatePromptCancelBtn.Content = "No";
        UpdatePromptOverlay.IsVisible = true;
        SyncGamepadFocusForOpenModal(UpdatePromptInstallBtn);
    }

    private void LoadProtonSettingsUi()
    {
        string? installedTag = ProtonManagerService.GetInstalledManagedTag(_storage);
        bool installedIsBroken = ProtonManagerService.IsKnownBrokenProtonTag(installedTag);
        ProtonVersionText.Text = !string.IsNullOrWhiteSpace(installedTag)
            ? (installedIsBroken
                ? $"Installed Version: {installedTag} (known broken upstream — update recommended)"
                : $"Installed Version: {installedTag}")
            : OperatingSystem.IsLinux()
                ? "Installed Version: Not downloaded yet (auto-downloads latest on first Windows port launch)"
                : "Installed Version: None (Windows uses native executables)";

        bool hasNewerPending = _pendingProtonUpdate is not null
            && (installedIsBroken
                || !string.Equals(
                    ProtonManagerService.NormalizeProtonTag(_pendingProtonUpdate.TagName),
                    ProtonManagerService.NormalizeProtonTag(installedTag),
                    StringComparison.OrdinalIgnoreCase));
        InstallProtonUpdateBtn.IsVisible = hasNewerPending;
        if (!hasNewerPending)
        {
            ProtonUpdateStatusText.Text = installedIsBroken
                ? "This GE-Proton build has known upstream regressions. Click 'Check for Latest' to replace it (Valve Steam Proton is used as fallback until updated)."
                : !string.IsNullOrWhiteSpace(installedTag)
                    ? "Keeps a single latest GE-Proton runtime — downloads new, deletes old, and locks in the latest."
                    : "Checks GloriousEggroll GE-Proton releases and installs only the latest runtime.";
        }
    }

    private async void OnCheckProtonUpdateClicked(object? sender, RoutedEventArgs e)
    {
        if (_checkingProtonUpdate || _downloadingProton || _shuttingDown) return;
        _checkingProtonUpdate = true;
        CheckProtonUpdateBtn.IsEnabled = false;
        CheckProtonUpdateBtn.Content = "Checking...";
        ProtonUpdateStatusText.Text = "Checking GloriousEggroll GE-Proton releases for latest version...";

        try
        {
            ProtonReleaseOption? latest = await _protonManager.FetchLatestVersionAsync();
            if (latest is null)
            {
                InstallProtonUpdateBtn.IsVisible = false;
                ProtonUpdateStatusText.Text = "No x86_64 GE-Proton releases returned by GitHub.";
                return;
            }

            string? installedTag = ProtonManagerService.GetInstalledManagedTag(_storage);
            bool installedIsBroken = ProtonManagerService.IsKnownBrokenProtonTag(installedTag);
            if (!string.IsNullOrWhiteSpace(installedTag)
                && !installedIsBroken
                && string.Equals(
                    ProtonManagerService.NormalizeProtonTag(installedTag),
                    ProtonManagerService.NormalizeProtonTag(latest.TagName),
                    StringComparison.OrdinalIgnoreCase))
            {
                _pendingProtonUpdate = null;
                InstallProtonUpdateBtn.IsVisible = false;
                ProtonUpdateStatusText.Text = $"Up to date ({latest.TagName}).";
                SetStatus($"Proton is up to date ({latest.TagName}).");
                ShowNoUpdatesPopup("No Updates Available", $"GE-Proton is already up to date ({latest.TagName}).");
                return;
            }

            _pendingProtonUpdate = latest;
            InstallProtonUpdateBtn.Content = string.IsNullOrWhiteSpace(installedTag)
                ? "Download Latest"
                : "Update Proton";
            InstallProtonUpdateBtn.IsVisible = true;
            ProtonUpdateStatusText.Text = string.IsNullOrWhiteSpace(installedTag)
                ? $"Latest available: {latest.TagName} ({SyncPathHelper.FormatBytes(latest.SizeBytes)})."
                : $"Update available: {installedTag} → {latest.TagName} ({SyncPathHelper.FormatBytes(latest.SizeBytes)}). Old runtime will be deleted.";
            SetStatus($"GE-Proton {latest.TagName} available.");
        }
        catch (Exception ex)
        {
            InstallProtonUpdateBtn.IsVisible = false;
            ProtonUpdateStatusText.Text = $"Proton update check failed: {ex.Message}";
            SetStatus($"Proton check failed: {ex.Message}");
        }
        finally
        {
            _checkingProtonUpdate = false;
            CheckProtonUpdateBtn.Content = "Check for Latest";
            CheckProtonUpdateBtn.IsEnabled = true;
        }
    }

    private async void OnInstallProtonUpdateClicked(object? sender, RoutedEventArgs e)
    {
        if (_downloadingProton) return;
        if (_pendingProtonUpdate is null)
        {
            OnCheckProtonUpdateClicked(sender, e);
            return;
        }
        await InstallProtonReleaseAsync(_pendingProtonUpdate, launchAfter: null);
    }

    private async Task InstallProtonReleaseAsync(
        ProtonReleaseOption option,
        (InstalledGameState Game, bool ForceProton)? launchAfter)
    {
        if (_downloadingProton || _shuttingDown) return;
        _downloadingProton = true;
        CheckProtonUpdateBtn.IsEnabled = false;
        InstallProtonUpdateBtn.IsEnabled = false;

        ShowProgressOverlay(
            $"Installing {option.TagName}",
            $"Downloading {option.AssetName}...",
            0);

        try
        {
            var progress = new Progress<TransferProgress>(p =>
            {
                UpdateProgressOverlayState($"{p.Operation}: {p.FileName} ({p.Percentage:0.0}%)", p.Percentage);
                TransferProgressBar.IsVisible = true;
                TransferProgressBar.Value = p.Percentage;
                SetStatus($"{p.Operation}: {p.FileName} ({p.Percentage:0.0}%)");
            });

            InstalledProtonRuntime installed = await _protonManager.DownloadAndInstallAsync(
                option,
                _storage,
                setAsActive: true,
                progress,
                msg => Dispatcher.UIThread.Post(() =>
                {
                    UpdateProgressOverlayState(msg, UpdateModalProgressBar.Value);
                    ProtonUpdateStatusText.Text = msg;
                    SetStatus(msg);
                }));

            _pendingProtonUpdate = null;
            LoadProtonSettingsUi();
            HideProgressOverlay();
            ProtonUpdateStatusText.Text = $"Locked in latest runtime: {installed.Id}. Previous Proton versions removed.";

            if (launchAfter is not null)
            {
                _relaunchGameAfterCompleteOk = launchAfter;
                ShowUpdateCompletePopup(
                    "Proton Installed",
                    $"• Downloaded & verified {option.TagName}\n• Previous Proton versions cleared; locked in {installed.Id}\n• Ready to launch {launchAfter.Value.Game.GameTitle}\n\nClick Okay to start the game.");
            }
            else
            {
                ShowUpdateCompletePopup(
                    "Proton Updated",
                    $"• Installed & locked in {installed.Id}\n• Older Proton versions removed\n• Path: {installed.ProtonScriptPath}");
            }
        }
        catch (Exception ex)
        {
            HideProgressOverlay();
            ProtonUpdateStatusText.Text = $"Proton update failed: {ex.Message}";
            ShowPopupModal("PROTON FAILED", "Proton Update Failed", ex.Message, isError: true);
        }
        finally
        {
            TransferProgressBar.IsVisible = false;
            _downloadingProton = false;
            CheckProtonUpdateBtn.IsEnabled = true;
            InstallProtonUpdateBtn.IsEnabled = true;
        }
    }

    private void UpdateDevModeUi()
    {
        bool on = _storage.Settings.DeveloperMode;
        if (DevModeOptionsPanel is not null)
        {
            DevModeOptionsPanel.IsVisible = on;
            if (on)
            {
                UpdateDevConnectionModeUi();
                RefreshDevSgdbKeyUi();
                RefreshPairingUi();
                RefreshWiredLinkUi();
            }
        }
        DetailDevPanel.IsVisible = on && _selectedGame is not null && _activePage == PageDetail;
        if (DetailDevPanel.IsVisible && _selectedGame is not null)
        {
            bool canReport = IsBugReportingEnabledForLaunch;
            SendBugBundleBtn.IsVisible = canReport;
            DevNoteBox.IsVisible = canReport;
            DevIncludeMemcardBox.IsVisible = canReport;
            DevLastRunText.Text = _selectedGame.LastExitCode.HasValue
                ? $"Last run: {_selectedGame.LastLaunchMode} · ExitCode={_selectedGame.LastExitCode} ({_selectedGame.LastLaunchUtc})"
                : "Last run: none recorded yet";
            string logPath = _storage.GetGameLogPath(_selectedGame.GameId);
            DevLogPreviewText.Text = File.Exists(logPath)
                ? ReadTailText(logPath, 8192)
                : "(port.log has no output yet)";
        }
    }

    private void UpdateDevConnectionModeUi()
    {
        if (DevWirelessPanel is null || DevWiredPanel is null) return;
        bool wired = IsWiredMode;
        DevWirelessPanel.IsVisible = !wired;
        DevWiredPanel.IsVisible = wired;

        if (DevModeWirelessBtn is not null)
        {
            DevModeWirelessBtn.Background = Brush.Parse(!wired ? "#172544" : "#181B24");
            DevModeWirelessBtn.BorderBrush = Brush.Parse(!wired ? "#3B82F6" : "#2C303D");
            DevModeWirelessBtn.Foreground = Brush.Parse(!wired ? "#F8FAFC" : "#94A3B8");
        }
        if (DevModeWiredBtn is not null)
        {
            DevModeWiredBtn.Background = Brush.Parse(wired ? "#0E4F5C" : "#181B24");
            DevModeWiredBtn.BorderBrush = Brush.Parse(wired ? "#06B6D4" : "#2C303D");
            DevModeWiredBtn.Foreground = Brush.Parse(wired ? "#ECFEFF" : "#94A3B8");
        }
    }

    private void RefreshDevSgdbKeyUi()
    {
        if (DevSgdbKeyBadgeText is null) return;
        var (sgdbKey, sourceLabel, isManaged) = DeveloperEnvTokenService.GetSteamGridDbKeyInfo();
        bool hasKey = !string.IsNullOrWhiteSpace(sgdbKey);

        DevSgdbKeyBadge.Background = Brush.Parse(hasKey ? "#132A1F" : "#172033");
        DevSgdbKeyBadge.BorderBrush = Brush.Parse(hasKey ? "#16A34A" : "#334155");
        DevSgdbKeyBadgeText.Foreground = Brush.Parse(hasKey ? "#86EFAC" : "#94A3B8");
        DevSgdbKeyBadgeText.Text = hasKey ? "SGDB SET" : "KEYLESS DEFAULT";
        DevSgdbKeySourceText.Text = hasKey
            ? $"Active optional key: {sourceLabel}. Catalog uses exact-ID 2:3 SteamGridDB posters with keyless fallback."
            : "Covers auto-fetch via keyless Libretro Thumbnails + Wikipedia by default. Add an optional SteamGridDB key for exact-ID 2:3 vertical grids.";
        DevClearSgdbKeyBtn.IsVisible = isManaged;
    }

    private async void OnSaveDevSgdbKeyClicked(object? sender, RoutedEventArgs e)
    {
        string raw = DevSgdbTokenBox.Text ?? "";
        DevSgdbTokenBox.Text = "";
        var (ok, msg) = await DeveloperEnvTokenService.SaveSteamGridDbKeyToOsEnvAsync(raw);
        RefreshDevSgdbKeyUi();
        DevSgdbKeyFeedbackText.IsVisible = true;
        DevSgdbKeyFeedbackText.Foreground = Brush.Parse(ok ? "#86EFAC" : "#F87171");
        DevSgdbKeyFeedbackText.Text = msg;
        SetStatus(msg);
        if (ok && _catalog.Count > 0)
        {
            _ = AutoScrapeMissingCatalogCoversAsync(_catalog.ToList(), overwriteExisting: true);
        }
    }

    private async void OnClearDevSgdbKeyClicked(object? sender, RoutedEventArgs e)
    {
        DevSgdbTokenBox.Text = "";
        var (ok, msg) = await DeveloperEnvTokenService.ClearSteamGridDbKeyFromOsEnvAsync();
        RefreshDevSgdbKeyUi();
        DevSgdbKeyFeedbackText.IsVisible = true;
        DevSgdbKeyFeedbackText.Foreground = Brush.Parse(ok ? "#CBD5E1" : "#F87171");
        DevSgdbKeyFeedbackText.Text = msg;
        SetStatus(msg);
    }

    private static Control BuildCenteredCoverLayer(Bitmap coverBmp)
    {
        var img = new Image
        {
            Source = coverBmp,
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
        return img;
    }

    private static (bool Exists, bool IsNearTwoByThree, double Score) InspectCachedCover(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return (false, false, double.NegativeInfinity);
        }
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (BoxArtScraperService.TryReadImageDimensions(bytes, out int w, out int h))
            {
                return (true, BoxArtScraperService.IsPortraitNearTwoByThree(w, h), BoxArtScraperService.ScoreCoverCandidate(w, h));
            }
            return (true, false, 0.0);
        }
        catch
        {
            return (true, true, 0.0);
        }
    }

    private async Task AutoScrapeMissingCatalogCoversAsync(
        IReadOnlyList<CatalogGameItem> items,
        bool overwriteExisting = false)
    {
        if (_headlessRender || _shuttingDown || items.Count == 0) return;

        var targets = new List<(CatalogGameItem Item, (bool Exists, bool IsNearTwoByThree, double Score) Existing)>();
        foreach (CatalogGameItem item in items)
        {
            string? existingPath = _storage.GetArtworkPath(item.GameId, "cover");
            var info = InspectCachedCover(existingPath);
            if (overwriteExisting || !info.Exists)
            {
                targets.Add((item, info));
            }
            else if (!info.IsNearTwoByThree && _attemptedCoverUpgradeIds.TryAdd(item.GameId, 0))
            {
                targets.Add((item, info));
            }
        }
        if (targets.Count == 0) return;

        string? sgdbKey = DeveloperEnvTokenService.GetSteamGridDbKeyInfo().Key;
        int downloaded = 0;

        try
        {
            await Parallel.ForEachAsync(
                targets,
                new ParallelOptions { MaxDegreeOfParallelism = 3 },
                async (target, ct) =>
                {
                    if (_shuttingDown) return;
                    CatalogGameItem item = target.Item;
                    var fetched = await BoxArtScraperService.TryFetchCoverAsync(
                        item.Platform,
                        item.DisplayTitle,
                        rawTitle: item.Title,
                        libretroSystem: item.Metadata?.LibretroSystem,
                        libretroName: item.Metadata?.LibretroName,
                        wikipediaSlug: item.Metadata?.WikipediaSlug,
                        steamGridDbGameId: item.Metadata?.SteamGridDbGameId,
                        steamGridDbApiKey: sgdbKey,
                        releaseYear: item.Metadata?.ReleaseYear,
                        explicitCoverUrl: item.Metadata?.CoverUrl,
                        ct: ct).ConfigureAwait(false);
                    if (fetched is null) return;

                    if (!overwriteExisting && target.Existing.Exists)
                    {
                        double newScore = BoxArtScraperService.TryReadImageDimensions(fetched.Value.Bytes, out int nw, out int nh)
                            ? BoxArtScraperService.ScoreCoverCandidate(nw, nh)
                            : 0.0;
                        if (newScore <= target.Existing.Score + 5.0)
                        {
                            return;
                        }
                    }

                    _storage.SaveArtwork(item.GameId, "cover", fetched.Value.Extension, fetched.Value.Bytes);
                    Interlocked.Increment(ref downloaded);
                }).ConfigureAwait(false);

            if (downloaded > 0 && !_shuttingDown)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    RefreshLibrary();
                    RenderDownloadsCards();
                    SetStatus($"Auto-scraped covers for {downloaded} game(s).");
                });
            }
        }
        catch
        {
        }
    }

    private void OnOpenDevModeCatalogClicked(object? sender, RoutedEventArgs e)
    {
        SwitchPage(PageSettings);
        SelectSettingsSection(SettingsSecDeveloper);
    }

    private void SetStatus(string message)
    {
        _lastStatusMessage = string.IsNullOrWhiteSpace(message) ? "Ready." : message;
    }

    private void UpdateLanStatusBadge()
    {
        bool ok = _server?.IsRunning == true;
        int port = _server is not null ? _server.ListenPort : _storage.Settings.HttpPort;
        if (IsDevMode && IsWiredMode)
        {
            bool wiredActive = IsWiredConnected;
            LanStatusBadge.Background = Brush.Parse(wiredActive ? "#0E4F5C" : (ok ? "#132A1F" : "#3B1219"));
            LanStatusBadge.BorderBrush = Brush.Parse(wiredActive ? "#22D3EE" : (ok ? "#16A34A" : "#EF4444"));
            LanStatusBadgeText.Foreground = Brush.Parse(wiredActive ? "#A5F3FC" : (ok ? "#86EFAC" : "#FCA5A5"));
            LanStatusBadgeText.Text = wiredActive
                ? $"USB-to-Ethernet Ready (port {port})"
                : (ok ? $"Listener Ready (port {port})" : "Listener Offline");
            return;
        }
        LanStatusBadge.Background = Brush.Parse(ok ? "#132A1F" : "#3B1219");
        LanStatusBadge.BorderBrush = Brush.Parse(ok ? "#16A34A" : "#EF4444");
        LanStatusBadgeText.Foreground = Brush.Parse(ok ? "#86EFAC" : "#FCA5A5");
        LanStatusBadgeText.Text = ok ? $"LAN Ready (port {port})" : "LAN Offline";
    }

    private void RefreshPairingUi()
    {
        bool latched = IsLatchedToBuild;
        UnpairPcBtn.IsVisible = latched;
        SettingsLinkCatalogBtn.Content = latched ? "Re-Link Wireless (PIN)" : "Wireless (PIN)";
    }

    private void RefreshWiredLinkUi()
    {
        if (WiredEnabledBadge is null || WiredLinkStatusText is null) return;
        bool configured = IsWiredLinkConfigured;
        bool active = IsWiredConnected;

        WiredEnabledBadge.IsVisible = configured;
        WiredEnabledBadgeText.Text = active ? "CONNECTED" : "ENABLED";
        EnableWiredSettingsBtn.IsVisible = !configured;
        ReapplyWiredSettingsBtn.IsVisible = configured;
        if (DisableWiredSettingsBtn is not null)
        {
            DisableWiredSettingsBtn.IsVisible = configured;
        }

        if (active && GetActiveWiredBuildPeer() is { } w)
        {
            WiredLinkStatusText.Text = $"Connected directly to {w.Alias} ({w.Host}:{w.Port}) via USB-to-Ethernet — no work Wi-Fi needed.";
            WiredLinkStatusText.Foreground = Brush.Parse("#67E8F9");
        }
        else if (configured)
        {
            WiredLinkStatusText.Text = "Enabled — plug in your USB-to-Ethernet adapter or USB-A to USB-C data cable to sync with Kiln.";
            WiredLinkStatusText.Foreground = Brush.Parse("#6EE7B7");
        }
        else
        {
            WiredLinkStatusText.Text = "Connect directly to your Windows PC with a USB-to-Ethernet adapter or USB-A to USB-C data cable — no work Wi-Fi needed.";
            WiredLinkStatusText.Foreground = Brush.Parse("#94A3B8");
        }
    }

    private void ApplyWiredLinkEnabled(string summary, bool showPopup = false, bool triggerDiscovery = true, string? details = null)
    {
        if (!_storage.Settings.WiredLinkEnabled)
        {
            _storage.Settings.WiredLinkEnabled = true;
            _storage.SaveSettings(_storage.Settings);
        }

        UpdateDevConnectionModeUi();
        RefreshWiredLinkUi();
        UpdateLanStatusBadge();
        UpdatePeersUi();
        RenderDownloadsCards();
        SetStatus(summary);

        if (triggerDiscovery && !_headlessRender && !_runningSelfTest)
        {
            _ = _discovery?.SendImmediateAnnounceAsync(requestReplies: true);
            _ = LoadCatalogAsync(forceRefresh: true);
        }

        if (showPopup && !_headlessRender && !_runningSelfTest)
        {
            string body = string.IsNullOrWhiteSpace(details) ? summary : $"{summary}\n\n{details}";
            ShowUpdateCompletePopup("USB-to-Ethernet Enabled", body);
        }
    }

    private void ShowWiredSetupFailure(WiredLinkSetupResult result)
    {
        string errText = string.IsNullOrWhiteSpace(result.Details) ? result.Summary : $"{result.Summary} {result.Details}";
        WiredLinkStatusText.Text = errText;
        WiredLinkStatusText.Foreground = Brush.Parse("#FCD34D");
        SetStatus(result.Summary);
        if (DownloadsEmptyState.IsVisible && _catalog.Count == 0)
        {
            DownloadsEmptyHintText.Text = errText;
            DownloadsEmptyHintText.IsVisible = true;
        }
    }

    private async void OnEnableWiredConnectionClicked(object? sender, RoutedEventArgs e)
    {
        if (_enablingWiredLink) return;
        if (!IsWiredMode)
        {
            _storage.Settings.DeveloperConnectionMode = "wired";
            _storage.SaveSettings(_storage.Settings);
            UpdateDevConnectionModeUi();
        }

        _enablingWiredLink = true;
        SetWiredActionButtonsEnabled(false);
        SetStatus("Configuring USB-to-Ethernet Direct Link...");

        try
        {
            WiredLinkSetupResult result = await WiredLinkSetupService.EnableWiredLinkAsync();
            if (result.Status == WiredLinkSetupStatus.NeedsPassword)
            {
                OpenUsbSudoPasswordModal();
                SetStatus("Enter your SteamOS password once to install the USB-to-Ethernet helper.");
            }
            else if (result.Success)
            {
                ApplyWiredLinkEnabled(result.Summary, showPopup: true, triggerDiscovery: true, details: result.Details);
            }
            else
            {
                ShowWiredSetupFailure(result);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"USB-to-Ethernet setup error: {ex.Message}");
        }
        finally
        {
            _enablingWiredLink = false;
            SetWiredActionButtonsEnabled(true);
        }
    }

    private async void OnDisableWiredConnectionClicked(object? sender, RoutedEventArgs e)
    {
        if (_enablingWiredLink) return;
        _enablingWiredLink = true;
        SetWiredActionButtonsEnabled(false);
        SetStatus("Turning off USB-to-Ethernet mode...");

        try
        {
            WiredLinkSetupResult result = await WiredLinkSetupService.DisableWiredLinkAsync();
            _storage.Settings.WiredLinkEnabled = false;
            _storage.SaveSettings(_storage.Settings);
            _wiredPushBuildTarget = null;

            if (_discovery is not null)
            {
                foreach (PeerAnnouncement wiredPeer in _discovery.GetPeers()
                    .Where(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase) && p.IsDirectWired)
                    .ToList())
                {
                    _discovery.RemovePeer(wiredPeer.PeerId);
                }
            }

            RefreshWiredLinkUi();
            UpdatePeersUi();
            UpdateLanStatusBadge();
            ResetCatalogForConnectionChange(reloadCatalog: true);

            if (result.Success)
            {
                SetStatus("USB-to-Ethernet disabled — local PC catalog options removed.");
            }
            else
            {
                ShowWiredSetupFailure(result);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Disable USB-to-Ethernet failed: {ex.Message}");
        }
        finally
        {
            _enablingWiredLink = false;
            SetWiredActionButtonsEnabled(true);
        }
    }

    private void SetWiredActionButtonsEnabled(bool enabled)
    {
        if (EnableWiredCatalogBtn is not null) EnableWiredCatalogBtn.IsEnabled = enabled;
        if (EnableWiredSettingsBtn is not null) EnableWiredSettingsBtn.IsEnabled = enabled;
        if (ReapplyWiredSettingsBtn is not null) ReapplyWiredSettingsBtn.IsEnabled = enabled;
        if (DisableWiredSettingsBtn is not null) DisableWiredSettingsBtn.IsEnabled = enabled;
    }

    private void OpenUsbSudoPasswordModal()
    {
        UsbSudoPasswordBox.Text = "";
        UsbSudoErrorText.Text = "";
        UsbSudoErrorText.IsVisible = false;
        CancelUsbSudoBtn.IsEnabled = true;
        ConfirmUsbSudoBtn.IsEnabled = true;
        UsbSudoPasswordOverlay.IsVisible = true;
        SyncGamepadFocusForOpenModal(UsbSudoPasswordBox);
    }

    private void OnCancelUsbSudoClicked(object? sender, RoutedEventArgs e)
    {
        UsbSudoPasswordBox.Text = "";
        UsbSudoErrorText.Text = "";
        UsbSudoErrorText.IsVisible = false;
        UsbSudoPasswordOverlay.IsVisible = false;
        RestoreFocusAfterModalClosed();
    }

    private void OnUsbSudoPasswordKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnConfirmUsbSudoClicked(sender, new RoutedEventArgs());
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            OnCancelUsbSudoClicked(sender, new RoutedEventArgs());
        }
    }

    private async void OnConfirmUsbSudoClicked(object? sender, RoutedEventArgs e)
    {
        if (_enablingWiredLink) return;
        string password = UsbSudoPasswordBox.Text ?? "";
        UsbSudoPasswordBox.Text = "";
        UsbSudoErrorText.IsVisible = false;

        _enablingWiredLink = true;
        CancelUsbSudoBtn.IsEnabled = false;
        ConfirmUsbSudoBtn.IsEnabled = false;
        SetWiredActionButtonsEnabled(false);

        try
        {
            WiredLinkSetupResult result = await WiredLinkSetupService.EnableWiredLinkAsync(password);
            if (result.Success)
            {
                UsbSudoPasswordOverlay.IsVisible = false;
                ApplyWiredLinkEnabled(result.Summary, showPopup: true, triggerDiscovery: true, details: result.Details);
            }
            else
            {
                UsbSudoErrorText.Text = string.IsNullOrWhiteSpace(result.Details)
                    ? result.Summary
                    : $"{result.Summary}\n{result.Details}";
                UsbSudoErrorText.IsVisible = true;
                ShowWiredSetupFailure(result);
                if (result.Status == WiredLinkSetupStatus.WrongPassword)
                {
                    Dispatcher.UIThread.Post(() => UsbSudoPasswordBox.Focus(), DispatcherPriority.Loaded);
                }
            }
        }
        catch (Exception ex)
        {
            UsbSudoErrorText.Text = $"USB link setup error: {ex.Message}";
            UsbSudoErrorText.IsVisible = true;
        }
        finally
        {
            _enablingWiredLink = false;
            CancelUsbSudoBtn.IsEnabled = true;
            ConfirmUsbSudoBtn.IsEnabled = true;
            SetWiredActionButtonsEnabled(true);
        }
    }

    private void UpdatePeersUi()
    {
        if (!IsDevMode)
        {
            PcPeerBadge.Background = Brush.Parse("#1E1B24");
            PcPeerBadge.BorderBrush = Brush.Parse("#475569");
            PcPeerBadgeText.Foreground = Brush.Parse("#CBD5E1");
            PcPeerBadgeText.Text = "PC: Developer Mode Off";
            RefreshPairingUi();
            return;
        }

        if (IsWiredMode)
        {
            if (GetActiveWiredBuildPeer() is { } wired)
            {
                PcPeerBadge.Background = Brush.Parse("#0E4F5C");
                PcPeerBadge.BorderBrush = Brush.Parse("#22D3EE");
                PcPeerBadgeText.Foreground = Brush.Parse("#A5F3FC");
                PcPeerBadgeText.Text = $"WIRED: {wired.Alias}";
            }
            else if (IsWiredLinkConfigured)
            {
                PcPeerBadge.Background = Brush.Parse("#1E293B");
                PcPeerBadge.BorderBrush = Brush.Parse("#06B6D4");
                PcPeerBadgeText.Foreground = Brush.Parse("#67E8F9");
                PcPeerBadgeText.Text = "PC: Waiting for USB-to-Ethernet...";
            }
            else
            {
                PcPeerBadge.Background = Brush.Parse("#1E1B24");
                PcPeerBadge.BorderBrush = Brush.Parse("#475569");
                PcPeerBadgeText.Foreground = Brush.Parse("#CBD5E1");
                PcPeerBadgeText.Text = "PC: USB-to-Ethernet Off";
            }

            RefreshPairingUi();
            RefreshWiredLinkUi();
            return;
        }

        List<PeerAnnouncement> buildPeers = _discovery?.GetPeers()
            .Where(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase) && !p.IsDirectWired)
            .ToList() ?? [];

        if (IsLatchedToBuild)
        {
            PeerAnnouncement? latchedLive = buildPeers.FirstOrDefault(p =>
                string.Equals(p.PeerId, _storage.Settings.PairedBuildPeerId, StringComparison.OrdinalIgnoreCase));
            string latchedAlias = !string.IsNullOrWhiteSpace(latchedLive?.Alias)
                ? latchedLive!.Alias.Trim()
                : (!string.IsNullOrWhiteSpace(_storage.Settings.PairedBuildAlias) ? _storage.Settings.PairedBuildAlias : "Kiln PC");

            if (latchedLive is not null)
            {
                PcPeerBadge.Background = Brush.Parse("#132A1F");
                PcPeerBadge.BorderBrush = Brush.Parse("#16A34A");
                PcPeerBadgeText.Foreground = Brush.Parse("#86EFAC");
                PcPeerBadgeText.Text = $"PC: {latchedAlias} (Paired)";
            }
            else
            {
                PcPeerBadge.Background = Brush.Parse("#1E293B");
                PcPeerBadge.BorderBrush = Brush.Parse("#3B82F6");
                PcPeerBadgeText.Foreground = Brush.Parse("#93C5FD");
                PcPeerBadgeText.Text = $"PC: {latchedAlias} (Offline)";
            }
        }
        else if (buildPeers.Count > 0)
        {
            PeerAnnouncement p = buildPeers[0];
            string alias = string.IsNullOrWhiteSpace(p.Alias) ? "Kiln PC" : p.Alias.Trim();
            bool needsPin = p.RequiresPin;
            PcPeerBadge.Background = Brush.Parse(needsPin ? "#2B1F0E" : "#132A1F");
            PcPeerBadge.BorderBrush = Brush.Parse(needsPin ? "#F59E0B" : "#16A34A");
            PcPeerBadgeText.Foreground = Brush.Parse(needsPin ? "#FCD34D" : "#86EFAC");
            PcPeerBadgeText.Text = needsPin ? $"PC: {alias} (PIN Needed)" : $"PC: {alias}";
        }
        else if (!string.IsNullOrWhiteSpace(_storage.Settings.ManualBuildHost))
        {
            string manualHost = _storage.Settings.ManualBuildHost.Trim();
            if (!string.Equals(_probedManualHost, manualHost, StringComparison.OrdinalIgnoreCase))
            {
                _probedManualHost = manualHost;
                _manualPeerAlias = null;
                _manualPeerRequiresPin = false;
                _ = ProbeManualPeerAliasAsync(manualHost, _storage.Settings.ManualBuildPort);
            }

            PcPeerBadge.Background = Brush.Parse(_manualPeerRequiresPin ? "#2B1F0E" : "#1E293B");
            PcPeerBadge.BorderBrush = Brush.Parse(_manualPeerRequiresPin ? "#F59E0B" : "#3B82F6");
            PcPeerBadgeText.Foreground = Brush.Parse(_manualPeerRequiresPin ? "#FCD34D" : "#93C5FD");
            PcPeerBadgeText.Text = _manualPeerRequiresPin
                ? $"PC: {_manualPeerAlias ?? "Manual PC"} (PIN Needed)"
                : $"PC: {_manualPeerAlias ?? "Connected"}";
        }
        else
        {
            PcPeerBadge.Background = Brush.Parse("#1E1B24");
            PcPeerBadge.BorderBrush = Brush.Parse("#475569");
            PcPeerBadgeText.Foreground = Brush.Parse("#CBD5E1");
            PcPeerBadgeText.Text = "PC: Searching LAN...";
        }

        RefreshPairingUi();
    }

    private async Task ProbeManualPeerAliasAsync(string host, int port)
    {
        try
        {
            PeerAnnouncement? info = await _client.ProbePeerAsync(host, port);
            if (info is not null)
            {
                if (!string.IsNullOrWhiteSpace(info.Alias))
                {
                    _manualPeerAlias = info.Alias.Trim();
                }
                _manualPeerRequiresPin = info.RequiresPin;
                Dispatcher.UIThread.Post(() =>
                {
                    UpdatePeersUi();
                    RenderDownloadsCards();
                });
            }
        }
        catch
        {
        }
    }

    private List<(string Host, int Port, string Label)> ResolveBuildCandidates()
    {
        if (!IsDevMode) return [];

        var list = new List<(string Host, int Port, string Label)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (IsWiredMode)
        {
            if (IsWiredLinkConfigured && GetActiveWiredBuildPeer() is { } wired)
            {
                string key = $"{wired.Host}:{wired.Port}";
                if (seen.Add(key))
                {
                    list.Add((wired.Host, wired.Port, wired.Alias));
                }
            }
            return list;
        }

        if (IsLatchedToBuild)
        {
            string pairedPeerId = _storage.Settings.PairedBuildPeerId.Trim();
            if (_discovery is not null)
            {
                foreach (PeerAnnouncement p in _discovery.GetPeers()
                    .Where(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase)
                        && !p.IsDirectWired
                        && string.Equals(p.PeerId, pairedPeerId, StringComparison.OrdinalIgnoreCase)))
                {
                    if (string.IsNullOrWhiteSpace(p.HostIp)) continue;
                    string key = $"{p.HostIp}:{p.HttpPort}";
                    if (seen.Add(key))
                    {
                        string alias = string.IsNullOrWhiteSpace(p.Alias) ? _storage.Settings.PairedBuildAlias : p.Alias.Trim();
                        list.Add((p.HostIp, p.HttpPort, string.IsNullOrWhiteSpace(alias) ? "Kiln PC" : alias));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(_storage.Settings.PairedBuildHost))
            {
                string host = _storage.Settings.PairedBuildHost.Trim();
                int port = _storage.Settings.PairedBuildPort > 0 ? _storage.Settings.PairedBuildPort : GolemSyncDefaults.DefaultBuildPort;
                string key = $"{host}:{port}";
                if (seen.Add(key))
                {
                    string alias = string.IsNullOrWhiteSpace(_storage.Settings.PairedBuildAlias) ? "Kiln PC" : _storage.Settings.PairedBuildAlias;
                    list.Add((host, port, alias));
                }
            }

            if (!string.IsNullOrWhiteSpace(_storage.Settings.ManualBuildHost))
            {
                string host = _storage.Settings.ManualBuildHost.Trim();
                int port = _storage.Settings.ManualBuildPort > 0 ? _storage.Settings.ManualBuildPort : GolemSyncDefaults.DefaultBuildPort;
                string key = $"{host}:{port}";
                if (seen.Add(key))
                {
                    list.Add((host, port, _manualPeerAlias ?? _storage.Settings.PairedBuildAlias ?? "Kiln PC"));
                }
            }

            return list;
        }

        if (_lastWorkingBuildTarget is { } last && !string.IsNullOrWhiteSpace(last.Host) && !LanDiscoveryService.IsLinkLocalIpv4(last.Host))
        {
            string lastKey = $"{last.Host}:{last.Port}";
            if (seen.Add(lastKey))
            {
                list.Add(last);
            }
        }

        if (_discovery is not null)
        {
            foreach (PeerAnnouncement p in _discovery.GetPeers()
                .Where(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase) && !p.IsDirectWired && !p.RequiresPin))
            {
                if (string.IsNullOrWhiteSpace(p.HostIp)) continue;
                string key = $"{p.HostIp}:{p.HttpPort}";
                if (seen.Add(key))
                {
                    string alias = string.IsNullOrWhiteSpace(p.Alias) ? "Kiln PC" : p.Alias.Trim();
                    list.Add((p.HostIp, p.HttpPort, alias));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(_storage.Settings.ManualBuildHost) && !_manualPeerRequiresPin)
        {
            string host = _storage.Settings.ManualBuildHost.Trim();
            int port = _storage.Settings.ManualBuildPort > 0 ? _storage.Settings.ManualBuildPort : GolemSyncDefaults.DefaultBuildPort;
            string key = $"{host}:{port}";
            if (seen.Add(key))
            {
                list.Add((host, port, _manualPeerAlias ?? "Kiln PC"));
            }
        }

        return list;
    }

    private void OnLinkCatalogNowClicked(object? sender, RoutedEventArgs e)
    {
        if (IsWiredMode)
        {
            _storage.Settings.DeveloperConnectionMode = "wireless";
            _storage.SaveSettings(_storage.Settings);
            UpdateDevConnectionModeUi();
        }

        string pin = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        lock (_linkPinLock)
        {
            _activePairingPin = pin;
        }

        string localIp = LanDiscoveryService.GetPrimaryLocalIp();
        int port = _server?.IsRunning == true ? _server.ListenPort : _storage.Settings.HttpPort;
        LinkPinDisplayText.Text = $"{pin[..3]} {pin[3..]}";
        LinkPinStatusText.Text = $"Waiting for Kiln to connect... (Handheld IP: {localIp}:{port})";
        LinkPinOverlay.IsVisible = true;
        SyncGamepadFocusForOpenModal(CancelLinkPinBtn);
        _ = _discovery?.SendImmediateAnnounceAsync(requestReplies: true);
    }

    private void OnCancelLinkPinClicked(object? sender, RoutedEventArgs e)
    {
        lock (_linkPinLock)
        {
            _activePairingPin = null;
        }
        LinkPinOverlay.IsVisible = false;
        RestoreFocusAfterModalClosed();
        _ = _discovery?.SendImmediateAnnounceAsync(requestReplies: false);
        RestoreFocusAfterModalClosed();
    }

    private void OnUnpairPcClicked(object? sender, RoutedEventArgs e)
    {
        _storage.Settings.PairedBuildPeerId = "";
        _storage.Settings.PairedBuildAlias = "";
        _storage.Settings.PairedBuildHost = "";
        _storage.Settings.PairedBuildPort = GolemSyncDefaults.DefaultBuildPort;
        _storage.Settings.PairedAuthToken = "";
        _storage.SaveSettings(_storage.Settings);

        _client.AuthToken = null;

        PairStatusText.Foreground = Brush.Parse("#CBD5E1");
        PairStatusText.Text = "Unlinked from previous Kiln PC.";
        PairStatusText.IsVisible = true;
        SetStatus("Unlinked from Kiln PC.");

        UpdatePeersUi();
        ResetCatalogForConnectionChange(reloadCatalog: true);
    }

    private (string Host, int Port)? ResolveBuildTarget()
    {
        List<(string Host, int Port, string Label)> cands = ResolveBuildCandidates();
        return cands.Count > 0 ? (cands[0].Host, cands[0].Port) : null;
    }

    private (string Host, int Port)? ResolveBuildTargetForAppUpdate()
    {
        if (!IsDevMode) return null;

        (string Host, int Port)? primary = ResolveBuildTarget();
        if (primary is not null) return primary;

        if (_discovery is not null)
        {
            bool wiredOnly = IsWiredMode;
            if (!wiredOnly || IsWiredLinkConfigured)
            {
                PeerAnnouncement? anyBuild = _discovery.GetPeers()
                    .FirstOrDefault(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase)
                        && (wiredOnly ? p.IsDirectWired : !p.IsDirectWired)
                        && !string.IsNullOrWhiteSpace(p.HostIp)
                        && p.HttpPort > 0);
                if (anyBuild is not null)
                {
                    return (anyBuild.HostIp.Trim(), anyBuild.HttpPort);
                }
            }
        }

        if (IsWirelessMode && !string.IsNullOrWhiteSpace(_storage.Settings.ManualBuildHost))
        {
            string host = _storage.Settings.ManualBuildHost.Trim();
            int port = _storage.Settings.ManualBuildPort > 0 ? _storage.Settings.ManualBuildPort : GolemSyncDefaults.DefaultBuildPort;
            return (host, port);
        }

        return null;
    }

    private void OnDevModeToggled(object? sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        bool devMode = DevModeToggle.IsChecked == true;
        _storage.Settings.DeveloperMode = devMode;
        _storage.SaveSettings(_storage.Settings);

        if (!devMode)
        {
            _wiredPushBuildTarget = null;
            lock (_linkPinLock) { _activePairingPin = null; }
            if (LinkPinOverlay is not null) LinkPinOverlay.IsVisible = false;
            if (UsbSudoPasswordOverlay is not null) UsbSudoPasswordOverlay.IsVisible = false;

            if (_discovery is not null)
            {
                foreach (PeerAnnouncement wiredPeer in _discovery.GetPeers()
                    .Where(p => string.Equals(p.Role, "build", StringComparison.OrdinalIgnoreCase) && p.IsDirectWired)
                    .ToList())
                {
                    _discovery.RemovePeer(wiredPeer.PeerId);
                }
            }

            if (OperatingSystem.IsLinux() && !_headlessRender && !_runningSelfTest)
            {
                _ = Task.Run(async () =>
                {
                    if (WiredLinkSetupService.IsGadgetActiveOnLinux())
                    {
                        await WiredLinkSetupService.DisableWiredLinkAsync().ConfigureAwait(false);
                    }
                });
            }
        }
        else if (OperatingSystem.IsLinux() && IsWiredMode && IsWiredLinkConfigured && !_headlessRender && !_runningSelfTest)
        {
            _ = Task.Run(async () =>
            {
                if (WiredLinkSetupService.IsHelperInstalledOnLinux() && !WiredLinkSetupService.IsGadgetActiveOnLinux())
                {
                    WiredLinkSetupResult res = await WiredLinkSetupService.EnableWiredLinkAsync().ConfigureAwait(false);
                    if (res.Success && !_shuttingDown)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            UpdatePeersUi();
                            UpdateLanStatusBadge();
                            RefreshWiredLinkUi();
                        });
                    }
                }
            });
        }

        UpdateDevModeUi();
        UpdatePeersUi();
        UpdateLanStatusBadge();
        ResetCatalogForConnectionChange(reloadCatalog: true);

        SetStatus(devMode
            ? (IsWiredMode
                ? "Developer Mode enabled (Wired USB-to-Ethernet) — syncing catalog..."
                : "Developer Mode enabled (Wireless) — syncing catalog...")
            : "Developer Mode disabled — settings saved; restoring default Golem catalog...");
        _ = _discovery?.SendImmediateAnnounceAsync(requestReplies: false);
    }

    private void OnSelectWirelessModeClicked(object? sender, RoutedEventArgs e)
    {
        if (IsWirelessMode)
        {
            UpdateDevConnectionModeUi();
            return;
        }

        _storage.Settings.DeveloperConnectionMode = "wireless";
        _storage.SaveSettings(_storage.Settings);
        _wiredPushBuildTarget = null;

        if (UsbSudoPasswordOverlay is not null) UsbSudoPasswordOverlay.IsVisible = false;

        if (OperatingSystem.IsLinux() && !_headlessRender && !_runningSelfTest)
        {
            _ = Task.Run(async () =>
            {
                if (WiredLinkSetupService.IsGadgetActiveOnLinux())
                {
                    await WiredLinkSetupService.DisableWiredLinkAsync().ConfigureAwait(false);
                }
            });
        }

        UpdateDevConnectionModeUi();
        RefreshWiredLinkUi();
        UpdatePeersUi();
        UpdateLanStatusBadge();
        ResetCatalogForConnectionChange(reloadCatalog: true);
        SetStatus("Switched to Wireless mode (Wired settings preserved).");
        _ = _discovery?.SendImmediateAnnounceAsync(requestReplies: true);
    }

    private void OnSelectWiredModeClicked(object? sender, RoutedEventArgs e)
    {
        if (IsWiredMode)
        {
            UpdateDevConnectionModeUi();
            return;
        }

        _storage.Settings.DeveloperConnectionMode = "wired";
        _storage.SaveSettings(_storage.Settings);

        lock (_linkPinLock) { _activePairingPin = null; }
        if (LinkPinOverlay is not null) LinkPinOverlay.IsVisible = false;

        if (OperatingSystem.IsLinux() && IsWiredLinkConfigured && !_headlessRender && !_runningSelfTest)
        {
            _ = Task.Run(async () =>
            {
                if (WiredLinkSetupService.IsHelperInstalledOnLinux() && !WiredLinkSetupService.IsGadgetActiveOnLinux())
                {
                    WiredLinkSetupResult res = await WiredLinkSetupService.EnableWiredLinkAsync().ConfigureAwait(false);
                    if (res.Success && !_shuttingDown)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            UpdatePeersUi();
                            UpdateLanStatusBadge();
                            RefreshWiredLinkUi();
                        });
                    }
                }
            });
        }

        UpdateDevConnectionModeUi();
        RefreshWiredLinkUi();
        UpdatePeersUi();
        UpdateLanStatusBadge();
        ResetCatalogForConnectionChange(reloadCatalog: true);
        SetStatus("Switched to Wired (USB-to-Ethernet) mode (Wireless settings preserved).");
    }

    private void OnSaveSettingsClicked(object? sender, RoutedEventArgs e)
    {
        _storage.Settings.DeveloperMode = DevModeToggle.IsChecked == true;
        _storage.Settings.ManualBuildHost = (ManualBuildHostBox.Text ?? "").Trim();
        if (int.TryParse(ManualBuildPortBox.Text, out int bp) && bp > 0 && bp <= 65535)
            _storage.Settings.ManualBuildPort = bp;
        _storage.Settings.AutoUpdateOnLaunch = AutoUpdateToggle.IsChecked == true;

        _storage.SaveSettings(_storage.Settings);
        UpdateDevModeUi();
        UpdatePeersUi();
        LoadSettingsUi();
        _ = LoadCatalogAsync();
        SetStatus("Settings saved.");
    }

    private void OnAutoUpdateToggled(object? sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _storage.Settings.AutoUpdateOnLaunch = AutoUpdateToggle.IsChecked == true;
        _storage.SaveSettings(_storage.Settings);
        SetStatus(_storage.Settings.AutoUpdateOnLaunch
            ? "Check for updates on launch enabled (YES)."
            : "Check for updates on launch disabled (NO).");
    }

    private async void OnCheckAppUpdatesClicked(object? sender, RoutedEventArgs e)
        => await RunAppUpdateCheckAsync(isStartupAuto: false);

    private async void OnInstallAppUpdateClicked(object? sender, RoutedEventArgs e)
    {
        if (_pendingAppUpdate is null)
        {
            await RunAppUpdateCheckAsync(isStartupAuto: false);
            if (_pendingAppUpdate is null) return;
        }
        await ExecuteAppUpdateAsync();
    }

    private async void OnInstallUpdateClicked(object? sender, RoutedEventArgs e)
    {
        if (_bannerUpdateKind == PendingUpdatePromptKind.AppUpdate)
        {
            await ExecuteAppUpdateAsync();
        }
        else if (_bannerUpdateKind == PendingUpdatePromptKind.GameUpdates)
        {
            await ExecuteGameUpdatesAsync();
        }
    }

    private async void OnPromptInstallClicked(object? sender, RoutedEventArgs e)
    {
        UpdatePromptOverlay.IsVisible = false;
        PendingUpdatePromptKind kind = _activePromptKind;
        _activePromptKind = PendingUpdatePromptKind.None;

        if (kind == PendingUpdatePromptKind.SteamShortcutFirstRun)
        {
            _storage.Settings.SteamShortcutPromptHandled = true;
            _storage.SaveSettings(_storage.Settings);
            await AddSteamShortcutAsync(showResultPopup: true);
            TryShowNextQueuedPrompt();
            return;
        }

        if (kind == PendingUpdatePromptKind.PlayUpdateFirst)
        {
            var pending = _pendingPlayUpdatePrompt;
            _pendingPlayUpdatePrompt = null;
            if (pending is not null)
            {
                bool ok = await DownloadCatalogItemAsync(pending.Value.Catalog, showCompletionPopup: false, showProgressOverlay: true);
                HideProgressOverlay();
                InstalledGameState? refreshed = _games.FirstOrDefault(g => string.Equals(g.GameId, pending.Value.Game.GameId, StringComparison.OrdinalIgnoreCase)) ?? _selectedGame ?? pending.Value.Game;
                _selectedGame = refreshed;
                if (_activePage == PageDetail)
                {
                    RefreshActiveDetailHeader();
                }
                if (ok && !_activeDownloadUserCancelled && !_shuttingDown)
                {
                    await LaunchSelectedAsync(pending.Value.ForceProton);
                }
            }
            TryShowNextQueuedPrompt();
            return;
        }

        if (kind == PendingUpdatePromptKind.DownloadConfirm)
        {
            CatalogGameItem? dlItem = _pendingDownloadConfirmItem;
            _pendingDownloadConfirmItem = null;
            if (dlItem is not null)
            {
                await DownloadCatalogItemAsync(dlItem, showCompletionPopup: true);
            }
            TryShowNextQueuedPrompt();
            return;
        }

        if (kind == PendingUpdatePromptKind.Proton || _pendingProtonPromptOption is not null)
        {
            ProtonReleaseOption? opt = _pendingProtonPromptOption;
            var launchAfter = _pendingLaunchAfterProtonPrompt;
            _pendingProtonPromptOption = null;
            _pendingLaunchAfterProtonPrompt = null;
            if (opt is not null)
            {
                await InstallProtonReleaseAsync(opt, launchAfter);
            }
            TryShowNextQueuedPrompt();
            return;
        }

        if (kind == PendingUpdatePromptKind.AppUpdate)
        {
            await ExecuteAppUpdateAsync();
        }
        else if (kind == PendingUpdatePromptKind.GameUpdates)
        {
            await ExecuteGameUpdatesAsync();
        }
        TryShowNextQueuedPrompt();
    }

    private void OnPromptCancelClicked(object? sender, RoutedEventArgs e)
    {
        UpdatePromptOverlay.IsVisible = false;
        PendingUpdatePromptKind kind = _activePromptKind;
        _activePromptKind = PendingUpdatePromptKind.None;

        if (kind == PendingUpdatePromptKind.SteamShortcutFirstRun)
        {
            _storage.Settings.SteamShortcutPromptHandled = true;
            _storage.SaveSettings(_storage.Settings);
            SetStatus("Skipped Steam shortcut. Note: You can still add it later in Settings → General → Add Steam Shortcut.");
            TryShowNextQueuedPrompt();
            return;
        }

        if (kind == PendingUpdatePromptKind.PlayUpdateFirst)
        {
            var pending = _pendingPlayUpdatePrompt;
            _pendingPlayUpdatePrompt = null;
            if (pending is not null && !_shuttingDown)
            {
                _selectedGame = pending.Value.Game;
                _ = LaunchSelectedAsync(pending.Value.ForceProton);
            }
            TryShowNextQueuedPrompt();
            return;
        }

        if (kind == PendingUpdatePromptKind.DownloadConfirm)
        {
            string? cancelledTitle = _pendingDownloadConfirmItem?.DisplayTitle;
            _pendingDownloadConfirmItem = null;
            SetStatus(string.IsNullOrWhiteSpace(cancelledTitle)
                ? "Download cancelled."
                : $"Cancelled download of {cancelledTitle}.");
            TryShowNextQueuedPrompt();
            return;
        }

        if (kind == PendingUpdatePromptKind.Proton || _pendingProtonPromptOption is not null)
        {
            _pendingProtonPromptOption = null;
            _pendingLaunchAfterProtonPrompt = null;
            SetStatus("Proton download cancelled. Download proton-latest in Settings or try again.");
            TryShowNextQueuedPrompt();
            return;
        }
        SetStatus(kind == PendingUpdatePromptKind.AppUpdate
            ? "App update postponed. Click Install App Update anytime in Settings → Updates."
            : "Game updates postponed. Click Install Game Updates anytime in Settings → Updates.");
        TryShowNextQueuedPrompt();
    }

    private bool IsAnyPromptOrTransferModalOpen()
        => UpdatePromptOverlay.IsVisible
            || UpdateProgressOverlay.IsVisible
            || UpdateCompleteOverlay.IsVisible
            || LinkPinOverlay.IsVisible
            || UsbSudoPasswordOverlay.IsVisible;

    private void EnqueueOrShowPromptModal(Action showAction)
    {
        if (IsAnyPromptOrTransferModalOpen())
        {
            _queuedPromptModals.Enqueue(showAction);
            return;
        }
        showAction();
    }

    private void TryShowNextQueuedPrompt()
    {
        if (IsAnyPromptOrTransferModalOpen()) return;
        if (_queuedPromptModals.Count > 0)
        {
            Action next = _queuedPromptModals.Dequeue();
            next();
            return;
        }
        if (_gamepadNavActive || (!_runningSelfTest && !_headlessRender && !_shuttingDown))
        {
            RestoreFocusAfterModalClosed();
        }
    }

    private void ShowPlayUpdatePromptModal(InstalledGameState game, CatalogGameItem catalogItem, bool forceProton)
    {
        EnqueueOrShowPromptModal(() =>
        {
            _pendingProtonPromptOption = null;
            _pendingLaunchAfterProtonPrompt = null;
            _pendingDownloadConfirmItem = null;
            _pendingPlayUpdatePrompt = (game, catalogItem, forceProton);
            _activePromptKind = PendingUpdatePromptKind.PlayUpdateFirst;

            string title = GetDisplayTitle(game);
            string fromVer = PortVersionService.FormatDisplay(GetEffectivePortVersion(game));
            string toVer = PortVersionService.FormatDisplay(catalogItem.PortVersion);
            string notes = !string.IsNullOrWhiteSpace(catalogItem.PortVersionNotes)
                ? $"\nNotes: {catalogItem.PortVersionNotes}"
                : "";

            UpdatePromptBadgeText.Text = "GAME UPDATE AVAILABLE";
            UpdatePromptTitleText.Text = $"Update {title} before playing?";
            UpdatePromptSubtitleText.Text = "A newer version is available. Would you like to download the update first?";
            UpdatePromptInstallBtn.Content = "Yes, Download Update";
            UpdatePromptCancelBtn.Content = "No, Play Now";
            UpdatePromptListText.Text = $"• Installed: {fromVer} → Latest: {toVer}{notes}\n• Your saves and custom controls remain intact.";
            UpdatePromptOverlay.IsVisible = true;
            SyncGamepadFocusForOpenModal(UpdatePromptInstallBtn);
        });
    }

    private void ShowDownloadConfirmModal(CatalogGameItem item)
    {
        EnqueueOrShowPromptModal(() =>
        {
            _pendingProtonPromptOption = null;
            _pendingLaunchAfterProtonPrompt = null;
            _pendingPlayUpdatePrompt = null;
            _pendingDownloadConfirmItem = item;
            _activePromptKind = PendingUpdatePromptKind.DownloadConfirm;

            string verDisp = PortVersionService.FormatDisplay(item.PortVersion);
            string platLabel = item.Platform.ToUpperInvariant();
            string sourceLabel = string.Equals(item.SourceKind, "GitHub", StringComparison.OrdinalIgnoreCase)
                ? $"GitHub ({item.GitHubRepoFullName})"
                : "Connected Kiln PC";
            string sizeText = item.ReleaseAssetSizeBytes > 0
                ? $"\nSize: {SyncPathHelper.FormatBytes(item.ReleaseAssetSizeBytes)}"
                : "";
            string romNote = !item.HasRom || string.IsNullOrWhiteSpace(item.RomFileName)
                ? "Standalone PC port package."
                : $"Includes / pairs ROM: {item.RomFileName}";

            UpdatePromptBadgeText.Text = "CONFIRM DOWNLOAD";
            UpdatePromptTitleText.Text = $"Are you sure you want to download {item.DisplayTitle}?";
            UpdatePromptSubtitleText.Text = $"{platLabel} • {verDisp}";
            UpdatePromptInstallBtn.Content = "Download";
            UpdatePromptCancelBtn.Content = "Cancel";
            UpdatePromptListText.Text = $"Source: {sourceLabel}{sizeText}\n{romNote}";
            UpdatePromptOverlay.IsVisible = true;
            SyncGamepadFocusForOpenModal(UpdatePromptInstallBtn);
        });
    }

    private void UpdateDownloadPauseBadgeUi(bool paused)
    {
        if (paused)
        {
            UpdateProgressBadgePill.Background = Brush.Parse("#92400E");
            UpdateProgressBadgeText.Text = "PAUSED";
            PauseDownloadBtn.Content = "Resume";
        }
        else
        {
            UpdateProgressBadgePill.Background = Brush.Parse("#1E3A8A");
            UpdateProgressBadgeText.Text = "UPDATING";
            PauseDownloadBtn.Content = "Pause";
        }
    }

    private void OnPauseDownloadClicked(object? sender, RoutedEventArgs e)
    {
        if (!_downloading) return;
        TransferPauseGate? gate = _activeDownloadPauseGate;
        bool willPause = gate is not null ? !gate.IsPaused : !(_server?.IncomingDownloadPauseGate?.IsPaused ?? false);

        if (willPause)
        {
            gate?.Pause();
            _server?.IncomingDownloadPauseGate?.Pause();
            UpdateDownloadPauseBadgeUi(paused: true);
            if (!string.IsNullOrWhiteSpace(_activeReverseRequestId))
            {
                EnqueuePendingRequest("pause_transfer", _activeDownloadGameId ?? "", fileName: _activeReverseRequestId);
                _ = _discovery?.SendImmediateAnnounceAsync(requestReplies: true);
            }
            SetStatus("Download paused.");
        }
        else
        {
            gate?.Resume();
            _server?.IncomingDownloadPauseGate?.Resume();
            UpdateDownloadPauseBadgeUi(paused: false);
            if (!string.IsNullOrWhiteSpace(_activeReverseRequestId))
            {
                EnqueuePendingRequest("resume_transfer", _activeDownloadGameId ?? "", fileName: _activeReverseRequestId);
                _ = _discovery?.SendImmediateAnnounceAsync(requestReplies: true);
            }
            SetStatus("Download resumed.");
        }
    }

    private void OnCancelDownloadClicked(object? sender, RoutedEventArgs e)
    {
        _activeDownloadUserCancelled = true;
        _cancelBatchUpdates = true;
        PauseDownloadBtn.IsEnabled = false;
        CancelDownloadBtn.IsEnabled = false;
        UpdateProgressDetailText.Text = "Cancelling download and cleaning up...";
        SetStatus("Cancelling download...");

        _activeDownloadPauseGate?.Resume();
        _server?.IncomingDownloadPauseGate?.Resume();

        if (!string.IsNullOrWhiteSpace(_activeReverseRequestId))
        {
            EnqueuePendingRequest("cancel_transfer", _activeDownloadGameId ?? "", fileName: _activeReverseRequestId);
            _ = _discovery?.SendImmediateAnnounceAsync(requestReplies: true);
        }

        _server?.AbortAllActiveTransfers();
        try { _activeDownloadCts?.Cancel(); } catch { }
    }

    private async void OnUpdateCompleteOkClicked(object? sender, RoutedEventArgs e)
    {
        UpdateCompleteOverlay.IsVisible = false;
        SetStatus("Ready.");
        if (UpdateBanner.IsVisible && string.Equals(UpdateBannerBadgeText.Text, "UPDATED", StringComparison.Ordinal))
        {
            SchedulePostUpdateBannerAutoDismiss(2500);
        }
        if (_relaunchGameAfterCompleteOk is not null)
        {
            var pending = _relaunchGameAfterCompleteOk.Value;
            _relaunchGameAfterCompleteOk = null;
            _selectedGame = pending.Game;
            await LaunchSelectedAsync(pending.ForceProton);
        }
        TryShowNextQueuedPrompt();
    }

    private async void OnDismissUpdateBannerClicked(object? sender, RoutedEventArgs e)
    {
        CancelPostUpdateBannerAutoDismiss();
        var cts = new CancellationTokenSource();
        _postUpdateBannerDismissCts = cts;
        await AnimateUpdateBannerDismissUpAsync(cts.Token, _runningSelfTest ? 140 : 300);
    }

    private void ResetUpdateBannerAnimationState()
    {
        UpdateBannerHost.MaxHeight = double.PositiveInfinity;
        _updateBannerTranslate.Y = 0;
        UpdateBanner.Opacity = 1.0;
    }

    private async Task AnimateUpdateBannerDismissUpAsync(CancellationToken ct, int durationMs = 300)
    {
        if (!UpdateBanner.IsVisible || _shuttingDown) return;

        double startHeight = UpdateBanner.Bounds.Height > 1 ? UpdateBanner.Bounds.Height : 44.0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        while (!ct.IsCancellationRequested && !_shuttingDown && UpdateBanner.IsVisible)
        {
            double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / Math.Max(1, durationMs), 0.0, 1.0);
            double ease = 1.0 - Math.Pow(1.0 - t, 3.0);

            UpdateBannerHost.MaxHeight = Math.Max(0.0, startHeight * (1.0 - ease));
            _updateBannerTranslate.Y = -startHeight * ease;
            UpdateBanner.Opacity = 1.0 - (0.25 * ease);

            if (t >= 1.0)
            {
                break;
            }

            try
            {
                await Task.Delay(16, ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (ct.IsCancellationRequested || _shuttingDown) return;

        UpdateBanner.IsVisible = false;
        ResetUpdateBannerAnimationState();
    }

    private void CancelPostUpdateBannerAutoDismiss()
    {
        try
        {
            _postUpdateBannerDismissCts?.Cancel();
            _postUpdateBannerDismissCts?.Dispose();
        }
        catch
        {
        }
        _postUpdateBannerDismissCts = null;
        ResetUpdateBannerAnimationState();
    }

    private void SchedulePostUpdateBannerAutoDismiss(int delayMs = 3500)
    {
        CancelPostUpdateBannerAutoDismiss();
        if (_headlessRender && !_runningSelfTest) return;

        var cts = new CancellationTokenSource();
        _postUpdateBannerDismissCts = cts;
        CancellationToken ct = cts.Token;
        int animMs = _runningSelfTest ? 140 : 300;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || _shuttingDown) return;
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (ct.IsCancellationRequested || _shuttingDown) return;
                    if (UpdateBanner.IsVisible
                        && !UpdateCompleteOverlay.IsVisible
                        && string.Equals(UpdateBannerBadgeText.Text, "UPDATED", StringComparison.Ordinal))
                    {
                        await AnimateUpdateBannerDismissUpAsync(ct, animMs);
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private void ShowPostUpdateBanner()
    {
        UpdateStateRecord state = _storage.LoadUpdateState();
        var items = new List<string>();
        bool stateDirty = false;
        if (!string.IsNullOrWhiteSpace(state.PendingPostUpdateBuildId))
        {
            state.PendingPostUpdateBuildId = "";
            stateDirty = true;
        }
        if (state.PendingCompleteItems is { Count: > 0 })
        {
            items.AddRange(state.PendingCompleteItems);
            state.PendingCompleteItems.Clear();
            stateDirty = true;
        }
        if (stateDirty)
        {
            _storage.SaveUpdateState(state);
        }
        string verDisplay = AppVersionInfo.FormatDisplay(_currentBuild.Version);
        items.Add($"Golem: updated to {verDisplay}");

        ResetUpdateBannerAnimationState();
        UpdateBanner.Background = Brush.Parse("#064E3B");
        UpdateBanner.BorderBrush = Brush.Parse("#10B981");
        UpdateBannerPill.Background = Brush.Parse("#059669");
        UpdateBannerBadgeText.Text = "UPDATED";
        UpdateBannerText.Text = $"Golem updated to {verDisplay}. ROMs, Saves & Controls preserved.";
        UpdateBannerProgress.IsVisible = false;
        BannerInstallUpdateBtn.IsVisible = false;
        UpdateBanner.IsVisible = true;
        AppUpdateStatusText.Text = $"Updated to {verDisplay}.";

        ShowUpdateCompletePopup(
            items.Count > 1 ? "Updates Complete" : "Update Complete",
            string.Join("\n", items.Select(x => $"• {x}")));

        SchedulePostUpdateBannerAutoDismiss(3500);
    }

    private async Task RunStartupAutoUpdateAsync()
    {
        await Task.Delay(800).ConfigureAwait(false);
        if (_shuttingDown || _headlessRender || !_storage.Settings.AutoUpdateOnLaunch) return;
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            // Startup automatically checks Golem software updates only; game updates prompt when hitting Play.
            await RunAppUpdateCheckAsync(isStartupAuto: true);
        });
    }

    private static bool IsGameUpdateAvailable(InstalledGameState game, CatalogGameItem cat)
    {
        string localVer = !string.IsNullOrWhiteSpace(game.PortVersion) ? game.PortVersion : game.ActiveVersion;
        int cmp = PortVersionService.CompareVersions(cat.PortVersion, localVer);
        if (cmp > 0) return true;
        if (cmp == 0
            && !string.IsNullOrWhiteSpace(cat.PortBinaryHash)
            && !string.IsNullOrWhiteSpace(game.BinaryHash)
            && !string.Equals(cat.PortBinaryHash, game.BinaryHash, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private async Task RunAppUpdateCheckAsync(bool isStartupAuto)
    {
        if (_checkingAppUpdates || _installingUpdate || _shuttingDown || _headlessRender) return;
        _checkingAppUpdates = true;
        CheckAppUpdatesBtn.IsEnabled = false;
        CheckAppUpdatesBtn.Content = "Checking...";
        AppUpdateStatusText.Text = "Checking for Golem app updates...";
        SetStatus("Checking for Golem app updates...");

        try
        {
            (string Host, int Port)? buildTarget = ResolveBuildTargetForAppUpdate();
            UpdateCheckResult appRes = await _updater.CheckForUpdateAsync(
                _storage.Settings,
                buildTarget,
                _currentBuild,
                lanAuthToken: _storage.Settings.PairedAuthToken);
            if (_shuttingDown) return;

            UpdateStateRecord state = _storage.LoadUpdateState();
            state.LastCheckUtc = DateTime.UtcNow.ToString("O");
            _storage.SaveUpdateState(state);

            bool appUpdateEligible = appRes.UpdateAvailable && appRes.Manifest is not null;
            _pendingAppUpdate = appUpdateEligible ? appRes : null;
            InstallAppUpdateBtn.IsVisible = appUpdateEligible;

            string curVer = AppVersionInfo.FormatDisplay(_currentBuild.Version);
            if (!appUpdateEligible)
            {
                AppUpdateStatusText.Text = appRes.Message;
                SetStatus($"Golem is up to date ({curVer}).");
                if (!isStartupAuto)
                {
                    string summary = appRes.Message.StartsWith("Up to date", StringComparison.OrdinalIgnoreCase)
                        ? $"Golem is already up to date ({curVer})."
                        : $"No updates were found ({curVer}).\n\n{appRes.Message}";
                    ShowNoUpdatesPopup("No Updates Available", summary);
                }
                return;
            }

            string nextVer = AppVersionInfo.FormatDisplay(_pendingAppUpdate.Manifest!.Version);
            string line = $"• Golem ({_pendingAppUpdate!.Source}): {curVer} → {nextVer}";
            AppUpdateStatusText.Text = $"Update available: {nextVer} ({_pendingAppUpdate.Source}).";
            SetStatus("Golem app update available.");

            ShowUpdatePromptModal(
                PendingUpdatePromptKind.AppUpdate,
                "App Update Available",
                "A new version of Golem is available. Would you like to download and install it?",
                "Install App Update",
                [line]);
        }
        catch (Exception ex)
        {
            AppUpdateStatusText.Text = $"App update check error: {ex.Message}";
            SetStatus($"App update check failed: {ex.Message}");
        }
        finally
        {
            _checkingAppUpdates = false;
            CheckAppUpdatesBtn.Content = "Check App Updates";
            CheckAppUpdatesBtn.IsEnabled = true;
        }
    }

    private List<(InstalledGameState Game, CatalogGameItem Catalog)> GetAvailableGameUpdates()
    {
        var list = new List<(InstalledGameState Game, CatalogGameItem Catalog)>();
        foreach (InstalledGameState g in _games)
        {
            CatalogGameItem? match = FindCatalogMatch(g);
            if (match is not null && IsGameUpdateAvailable(g, match))
            {
                list.Add((g, match));
            }
        }
        return list;
    }

    private void UpdateUpdateAllButtonUi()
    {
        if (UpdateAllGamesBtn is null) return;
        int updateCount = GetAvailableGameUpdates().Count;
        UpdateAllGamesBtn.Content = updateCount > 0 ? $"Update All ({updateCount})" : "Update All";
        UpdateAllGamesBtn.IsEnabled = !_installingUpdate && !_checkingGameUpdates;
        if (updateCount > 0)
        {
            UpdateAllGamesBtn.Background = Brush.Parse("#14532D");
            UpdateAllGamesBtn.BorderBrush = Brush.Parse("#22C55E");
            UpdateAllGamesBtn.Foreground = Brush.Parse("#DCFCE7");
        }
        else
        {
            UpdateAllGamesBtn.ClearValue(BackgroundProperty);
            UpdateAllGamesBtn.ClearValue(BorderBrushProperty);
            UpdateAllGamesBtn.ClearValue(ForegroundProperty);
        }
    }

    private async void OnUpdateAllGamesClicked(object? sender, RoutedEventArgs e)
    {
        if (_checkingGameUpdates || _installingUpdate || _shuttingDown) return;

        _checkingGameUpdates = true;
        UpdateUpdateAllButtonUi();
        SetStatus("Checking for updates across all installed games...");
        try
        {
            bool hasFreshReversePushCatalog = _catalogViaReversePush && HasActiveDevPcConnection && _catalog.Count > 0;
            if (!hasFreshReversePushCatalog)
            {
                await LoadCatalogAsync(forceRefresh: true);
            }
            if (_shuttingDown) return;
            RefreshLibrary();
        }
        catch (Exception ex)
        {
            SetStatus($"Game update check failed: {ex.Message}");
            ShowPopupModal("UPDATE CHECK FAILED", "Could Not Check Updates", ex.Message, isError: true);
            return;
        }
        finally
        {
            _checkingGameUpdates = false;
            UpdateUpdateAllButtonUi();
        }

        List<(InstalledGameState Game, CatalogGameItem Catalog)> updates = GetAvailableGameUpdates();
        if (updates.Count == 0)
        {
            SetStatus("All installed games are up to date.");
            ShowPopupModal(
                badge: "UP TO DATE",
                title: "All Games Up to Date",
                summary: "Every installed game in your library is already on the latest version.",
                isError: false);
            return;
        }

        _pendingGameUpdates = updates;
        await ExecuteGameUpdatesAsync(isStartupAuto: false);
    }

    private async Task RunGameUpdateCheckAsync(bool isStartupAuto)
    {
        if (_checkingGameUpdates || _installingUpdate || _shuttingDown || _headlessRender) return;
        _checkingGameUpdates = true;
        SetStatus("Checking wirelessly linked Kiln PC for game updates...");

        try
        {
            (string Host, int Port)? buildTarget = ResolveBuildTarget();
            if (buildTarget is null)
            {
                _pendingGameUpdates.Clear();
                return;
            }

            bool hasFreshReversePushCatalog = _catalogViaReversePush && HasActiveDevPcConnection && _catalog.Count > 0;
            bool catalogOk = hasFreshReversePushCatalog || await LoadCatalogAsync(forceRefresh: true);
            if (_shuttingDown) return;

            if (!catalogOk)
            {
                _pendingGameUpdates.Clear();
                return;
            }

            var gameUpdates = new List<(InstalledGameState Game, CatalogGameItem Catalog)>();

            foreach (InstalledGameState g in _games)
            {
                CatalogGameItem? match = FindCatalogMatch(g);
                if (match is null) continue;

                if (IsGameUpdateAvailable(g, match))
                {
                    gameUpdates.Add((g, match));
                }
            }

            RefreshLibrary();

            _pendingGameUpdates = gameUpdates;

            if (gameUpdates.Count == 0)
            {
                if (!isStartupAuto) SetStatus("All installed games are up to date.");
                return;
            }

            var summaryLines = new List<string>();
            foreach (var (g, c) in gameUpdates)
            {
                string fromVer = PortVersionService.FormatDisplay(!string.IsNullOrWhiteSpace(g.PortVersion) ? g.PortVersion : g.ActiveVersion);
                string toVer = PortVersionService.FormatDisplay(c.PortVersion);
                string note = !string.IsNullOrWhiteSpace(c.PortVersionNotes) ? $" — {c.PortVersionNotes}" : "";
                summaryLines.Add($"• {g.GameTitle} (PC Port): {fromVer} → {toVer}{note}");
            }

            SetStatus($"{summaryLines.Count} game update(s) available.");

            if (isStartupAuto)
            {
                UpdateUpdateAllButtonUi();
            }
            else
            {
                ShowUpdatePromptModal(
                    PendingUpdatePromptKind.GameUpdates,
                    "Game Updates Available",
                    "Updates from your connected Kiln PC are ready. Would you like to download and install them? Your save files will not be touched.",
                    "Install Game Updates",
                    summaryLines);
            }
        }
        catch (Exception ex)
        {
            _pendingGameUpdates.Clear();
            SetStatus($"Game update check failed: {ex.Message}");
        }
        finally
        {
            _checkingGameUpdates = false;
        }
    }

    private void ShowUpdatePromptModal(
        PendingUpdatePromptKind kind,
        string title,
        string subtitle,
        string installBtnText,
        List<string> summaryLines)
    {
        _bannerUpdateKind = kind;
        EnqueueOrShowPromptModal(() =>
        {
            _pendingProtonPromptOption = null;
            _pendingLaunchAfterProtonPrompt = null;
            _pendingDownloadConfirmItem = null;
            _pendingPlayUpdatePrompt = null;
            _activePromptKind = kind;

            UpdatePromptBadgeText.Text = "UPDATE AVAILABLE";
            UpdatePromptTitleText.Text = title;
            UpdatePromptSubtitleText.Text = subtitle;
            UpdatePromptInstallBtn.Content = installBtnText;
            UpdatePromptCancelBtn.Content = "Not Now";
            UpdatePromptListText.Text = string.Join("\n", summaryLines);
            UpdatePromptOverlay.IsVisible = true;
            SyncGamepadFocusForOpenModal(UpdatePromptInstallBtn);
        });

        CancelPostUpdateBannerAutoDismiss();
        ResetUpdateBannerAnimationState();
        UpdateBanner.Background = Brush.Parse("#172554");
        UpdateBanner.BorderBrush = Brush.Parse("#3B82F6");
        UpdateBannerPill.Background = Brush.Parse("#1D4ED8");
        UpdateBannerBadgeText.Text = "UPDATE AVAILABLE";
        UpdateBannerText.Text = subtitle;
        UpdateBannerProgress.IsVisible = false;
        BannerInstallUpdateBtn.Content = installBtnText;
        BannerInstallUpdateBtn.IsVisible = true;
        UpdateBanner.IsVisible = true;
    }

    private async Task ExecuteAppUpdateAsync()
    {
        if (_installingUpdate || _shuttingDown || _pendingAppUpdate?.Manifest is null) return;
        _installingUpdate = true;
        CheckAppUpdatesBtn.IsEnabled = false;
        InstallAppUpdateBtn.IsEnabled = false;
        BannerInstallUpdateBtn.IsVisible = false;
        UpdatePromptOverlay.IsVisible = false;

        UpdateCheckResult appUpdate = _pendingAppUpdate;
        ShowProgressOverlay("Updating Golem", $"Downloading v{appUpdate.Manifest.Version} ({appUpdate.Source})...", 0);

        try
        {
            var progress = new Progress<TransferProgress>(p =>
            {
                TransferProgressBar.IsVisible = true;
                TransferProgressBar.Value = p.Percentage;
            });

            InstallUpdateResult installRes = await _updater.DownloadAndInstallAsync(
                appUpdate,
                _storage,
                Program.ExplicitDataDir,
                progress,
                msg => Dispatcher.UIThread.Post(() =>
                {
                    UpdateBannerText.Text = msg;
                    AppUpdateStatusText.Text = msg;
                    SetStatus(msg);
                }),
                (phaseMsg, phasePct) => Dispatcher.UIThread.Post(() =>
                {
                    UpdateProgressOverlayState(phaseMsg, phasePct);
                    UpdateBannerProgress.IsVisible = true;
                    UpdateBannerProgress.Value = phasePct;
                    TransferProgressBar.IsVisible = true;
                    TransferProgressBar.Value = phasePct;
                    SetStatus(phaseMsg);
                }),
                lanAuthToken: _storage.Settings.PairedAuthToken);

            if (installRes.ShouldExitForSwap)
            {
                _shuttingDown = true;
                Services.GameLauncherService.TerminateActiveGameIfRunning();
                try { _gamepad?.Dispose(); } catch { }
                try { _discovery?.Dispose(); } catch { }
                if (_server is not null)
                {
                    try
                    {
                        await Task.WhenAny(_server.DisposeAsync().AsTask(), Task.Delay(1000)).ConfigureAwait(true);
                    }
                    catch { }
                }
                Program.PendingLinuxExecPath = installRes.LinuxExecPath;
                Program.PendingLinuxExecArgs = installRes.LinuxExecArgs;
                _pendingAppUpdate = null;
                Program.ReleaseSingleInstanceLock();

                var restartWatchdog = new Thread(() =>
                {
                    Thread.Sleep(1500);
                    if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(Program.PendingLinuxExecPath))
                    {
                        Program.ExecutePendingLinuxRestartNow();
                    }
                    Environment.Exit(0);
                })
                {
                    IsBackground = true,
                    Name = "GolemPlayUpdateRestartWatchdog"
                };
                restartWatchdog.Start();

                try { Close(); } catch { }
                try { Program.RequestShutdownCallback?.Invoke(); } catch { }
                return;
            }

            _pendingAppUpdate = null;
            InstallAppUpdateBtn.IsVisible = false;
            UpdateBanner.IsVisible = false;
            HideProgressOverlay();
            ShowUpdateCompletePopup("Update Complete", $"• Golem: updated to v{appUpdate.Manifest.Version}");
        }
        catch (Exception ex)
        {
            CancelPostUpdateBannerAutoDismiss();
            HideProgressOverlay();
            UpdateBannerProgress.IsVisible = false;
            TransferProgressBar.IsVisible = false;
            BannerInstallUpdateBtn.IsVisible = true;
            UpdateBannerBadgeText.Text = "UPDATE FAILED";
            UpdateBanner.Background = Brush.Parse("#3B1219");
            UpdateBanner.BorderBrush = Brush.Parse("#EF4444");
            UpdateBannerText.Text = $"App update failed: {ex.Message}";
            AppUpdateStatusText.Text = $"App update failed: {ex.Message}";
            SetStatus($"App update failed: {ex.Message}");
        }
        finally
        {
            TransferProgressBar.IsVisible = false;
            _installingUpdate = false;
            CheckAppUpdatesBtn.IsEnabled = true;
            InstallAppUpdateBtn.IsEnabled = true;
        }
    }

    private async Task ExecuteGameUpdatesAsync(bool isStartupAuto = false)
    {
        if (_installingUpdate || _shuttingDown) return;
        _installingUpdate = true;
        UpdateUpdateAllButtonUi();
        BannerInstallUpdateBtn.IsVisible = false;
        UpdatePromptOverlay.IsVisible = false;

        var gamesToUpdate = _pendingGameUpdates.ToList();

        int totalSteps = gamesToUpdate.Count;
        if (totalSteps == 0)
        {
            _installingUpdate = false;
            return;
        }

        _cancelBatchUpdates = false;
        int stepIdx = 0;
        var completed = new List<string>();
        var failed = new List<string>();

        ShowProgressOverlay(
            totalSteps == 1 ? "Updating Game..." : $"Installing Game Updates (0 of {totalSteps})",
            "Starting updates...",
            0,
            showDownloadControls: true);

        try
        {
            foreach (var (game, cat) in gamesToUpdate)
            {
                if (_cancelBatchUpdates || _shuttingDown) break;
                stepIdx++;
                int capturedStep = stepIdx;
                UpdateProgressTitleText.Text = $"Updating {game.GameTitle} ({capturedStep} of {totalSteps})";
                UpdateProgressOverlayState($"Downloading {PortVersionService.FormatDisplay(cat.PortVersion)}...", ((capturedStep - 1) * 100.0) / totalSteps);

                bool ok = await DownloadCatalogItemAsync(cat, showCompletionPopup: false, capturedStep, totalSteps, showProgressOverlay: false);
                if (!ok && !_cancelBatchUpdates && isStartupAuto && !_shuttingDown)
                {
                    UpdateProgressOverlayState($"Retrying {game.GameTitle}...", ((capturedStep - 1) * 100.0) / totalSteps);
                    if (_discovery is not null)
                    {
                        _ = _discovery.SendImmediateAnnounceAsync(requestReplies: true);
                    }
                    await Task.Delay(1500);
                    if (!_shuttingDown && !_cancelBatchUpdates)
                    {
                        ok = await DownloadCatalogItemAsync(cat, showCompletionPopup: false, capturedStep, totalSteps, showProgressOverlay: false);
                    }
                }
                if (ok)
                {
                    completed.Add($"{game.GameTitle}: updated to {PortVersionService.FormatDisplay(cat.PortVersion)}");
                }
                else if (_cancelBatchUpdates)
                {
                    break;
                }
                else
                {
                    string reason = string.IsNullOrWhiteSpace(_lastDownloadError) ? "port update failed" : _lastDownloadError;
                    failed.Add($"{game.GameTitle}: {reason}");
                }
            }

            if (_cancelBatchUpdates)
            {
                HideProgressOverlay();
                RefreshLibrary();
                UpdateUpdateAllButtonUi();
                var cancelLines = completed.Select(x => $"• {x}").ToList();
                cancelLines.Add("• Update cancelled (existing installed games and saves preserved).");
                ShowCancelledPopup("Update Cancelled", string.Join("\n", cancelLines));
                SetStatus("Game update cancelled.");
                return;
            }

            _pendingGameUpdates.Clear();
            UpdateBanner.IsVisible = false;
            UpdateProgressOverlayState("Finished!", 100);
            HideProgressOverlay();

            var lines = new List<string>();
            lines.AddRange(completed.Select(x => $"• {x}"));
            lines.AddRange(failed.Select(x => $"• {x}"));
            if (lines.Count == 0)
            {
                lines.Add("• All checked games are already up to date.");
            }

            string title;
            if (completed.Count == 0 && failed.Count > 0)
            {
                title = failed.Count > 1 ? "Game Updates Failed" : "Game Update Failed";
                SetStatus(failed[0]);
                ShowPopupModal("UPDATE FAILED", title, string.Join("\n", lines), PopupModalTone.Error);
            }
            else
            {
                title = lines.Count > 1 ? "Game Updates Complete" : "Game Update Complete";
                SetStatus($"{completed.Count} game/save update(s) completed.");
                ShowUpdateCompletePopup(title, string.Join("\n", lines));
            }
            RefreshLibrary();
        }
        catch (Exception ex)
        {
            CancelPostUpdateBannerAutoDismiss();
            HideProgressOverlay();
            UpdateBannerProgress.IsVisible = false;
            TransferProgressBar.IsVisible = false;
            BannerInstallUpdateBtn.IsVisible = true;
            UpdateBannerBadgeText.Text = "UPDATE FAILED";
            UpdateBanner.Background = Brush.Parse("#3B1219");
            UpdateBanner.BorderBrush = Brush.Parse("#EF4444");
            UpdateBannerText.Text = $"Game update failed: {ex.Message}";
            SetStatus($"Game update failed: {ex.Message}");
        }
        finally
        {
            TransferProgressBar.IsVisible = false;
            _installingUpdate = false;
            UpdateUpdateAllButtonUi();
        }
    }

    private void ShowProgressOverlay(string title, string detail, double pct, bool showDownloadControls = false)
    {
        UpdateProgressTitleText.Text = title;
        UpdateProgressDetailText.Text = detail;
        double clamped = Math.Clamp(pct, 0, 100);
        UpdateModalProgressBar.Value = clamped;
        UpdateProgressPercentText.Text = $"{clamped:0}%";
        UpdateProgressBadgePill.Background = Brush.Parse("#1E3A8A");
        UpdateProgressBadgeText.Text = "UPDATING";
        PauseDownloadBtn.Content = "Pause";
        PauseDownloadBtn.IsEnabled = true;
        CancelDownloadBtn.IsEnabled = true;
        DownloadControlButtonsPanel.IsVisible = showDownloadControls;
        UpdateProgressOverlay.IsVisible = true;
        SyncGamepadFocusForOpenModal(showDownloadControls ? CancelDownloadBtn : null);
    }

    private void UpdateProgressOverlayState(string detail, double pct)
    {
        if (!UpdateProgressOverlay.IsVisible) return;
        UpdateProgressDetailText.Text = detail;
        double clamped = Math.Clamp(pct, 0, 100);
        UpdateModalProgressBar.Value = clamped;
        UpdateProgressPercentText.Text = $"{clamped:0}%";
    }

    private void HideProgressOverlay()
    {
        DownloadControlButtonsPanel.IsVisible = false;
        UpdateProgressOverlay.IsVisible = false;
        RestoreFocusAfterModalClosed();
    }

    private void RestoreFocusAfterModalClosed()
    {
        if (!_shuttingDown && !IsAnyPromptOrTransferModalOpen())
        {
            FocusDefaultGamepadControl(force: true);
        }
    }

    private enum PopupModalTone
    {
        Success,
        Neutral,
        Error
    }

    private void ShowUpdateCompletePopup(string title, string summary)
        => ShowPopupModal("COMPLETE", title, summary, PopupModalTone.Success);

    private void ShowNoUpdatesPopup(string title, string summary)
        => ShowPopupModal("UP TO DATE", title, summary, PopupModalTone.Success);

    private void ShowCancelledPopup(string title, string summary)
        => ShowPopupModal("CANCELLED", title, summary, PopupModalTone.Neutral);

    private void ShowPopupModal(string badge, string title, string summary, bool isError)
        => ShowPopupModal(badge, title, summary, isError ? PopupModalTone.Error : PopupModalTone.Success);

    private void ShowPopupModal(string badge, string title, string summary, PopupModalTone tone)
    {
        string borderHex = tone switch
        {
            PopupModalTone.Error => "#EF4444",
            PopupModalTone.Neutral => "#3B82F6",
            _ => "#10B981"
        };
        string pillBgHex = tone switch
        {
            PopupModalTone.Error => "#B91C1C",
            PopupModalTone.Neutral => "#1D4ED8",
            _ => "#059669"
        };
        string badgeFgHex = tone switch
        {
            PopupModalTone.Error => "#FEE2E2",
            PopupModalTone.Neutral => "#EFF6FF",
            _ => "#ECFDF5"
        };
        string okBgHex = tone switch
        {
            PopupModalTone.Error => "#DC2626",
            PopupModalTone.Neutral => "#2563EB",
            _ => "#059669"
        };

        UpdateCompleteBox.BorderBrush = Brush.Parse(borderHex);
        UpdateCompletePill.Background = Brush.Parse(pillBgHex);
        UpdateCompleteBadgeText.Text = badge;
        UpdateCompleteBadgeText.Foreground = Brush.Parse(badgeFgHex);
        UpdateCompleteOkBtn.Background = Brush.Parse(okBgHex);
        UpdateCompleteOkBtn.BorderBrush = Brush.Parse(borderHex);
        UpdateCompleteTitleText.Text = title;
        UpdateCompleteSummaryText.Text = summary;
        UpdateCompleteOverlay.IsVisible = true;
        SyncGamepadFocusForOpenModal(UpdateCompleteOkBtn);
    }

    private async void OnTestPcLinkClicked(object? sender, RoutedEventArgs e)
    {
        string host = (ManualBuildHostBox.Text ?? "").Trim();
        int port = int.TryParse(ManualBuildPortBox.Text, out int p) && p > 0 ? p : GolemSyncDefaults.DefaultBuildPort;
        if (string.IsNullOrWhiteSpace(host))
        {
            SetStatus("Enter a PC IP address or hostname first.");
            return;
        }

        try
        {
            PeerAnnouncement? peer = await _client.ProbePeerAsync(host, port);
            if (peer is not null)
            {
                _probedManualHost = host;
                _manualPeerAlias = string.IsNullOrWhiteSpace(peer.Alias) ? "Kiln PC" : peer.Alias.Trim();
                _manualPeerRequiresPin = peer.RequiresPin;
                SetStatus(peer.RequiresPin && !IsLatchedToBuild
                    ? $"Found {_manualPeerAlias} — enter its 6-digit Connection PIN above to pair."
                    : $"Connected to {_manualPeerAlias}.");
                _storage.Settings.ManualBuildHost = host;
                _storage.Settings.ManualBuildPort = port;
                _storage.SaveSettings(_storage.Settings);
                UpdatePeersUi();
                if (IsLatchedToBuild || !peer.RequiresPin)
                {
                    _ = SyncMissingArtAndMetaFromBuildAsync();
                    _ = LoadCatalogAsync(forceRefresh: true);
                }
                else
                {
                    RenderDownloadsCards();
                }
                if (_activePage == PageDetail)
                {
                    RenderDetailSaves();
                }
            }
            else
            {
                SetStatus("No response from peer.");
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Probe failed: {ex.Message}");
        }
    }

    private Control? GetActiveGamepadFocusRoot()
    {
        if (UpdateCompleteOverlay.IsVisible) return UpdateCompleteOverlay;
        if (UpdatePromptOverlay.IsVisible) return UpdatePromptOverlay;
        if (LinkPinOverlay.IsVisible) return LinkPinOverlay;
        if (UsbSudoPasswordOverlay.IsVisible) return UsbSudoPasswordOverlay;
        if (UpdateProgressOverlay.IsVisible) return UpdateProgressOverlay;
        return null;
    }

    private IEnumerable<Control> GetActivePageFocusRoots()
    {
        if (UpdateBanner.IsVisible) yield return UpdateBanner;
        if (UniversalBackBtn.IsVisible) yield return UniversalBackBtn;
        if (_activePage == PageDetail && DetailView.IsVisible) yield return DetailView;
        else if (_activePage == PageSettings && SettingsView.IsVisible) yield return SettingsView;
        else if (LibraryView.IsVisible) yield return LibraryView;
    }

    private static bool IsGamepadInteractiveControl(Control c)
    {
        if (!c.Focusable || !c.IsEffectivelyEnabled || !c.IsEffectivelyVisible)
        {
            return false;
        }
        if (c.Bounds.Width < 8 || c.Bounds.Height < 8)
        {
            return false;
        }
        if (c is not (Button or ToggleSwitch or CheckBox or ComboBox or TextBox))
        {
            return false;
        }
        if (c.FindAncestorOfType<ScrollBar>() is not null)
        {
            return false;
        }
        if (c is not ComboBox && c.FindAncestorOfType<ComboBox>() is not null)
        {
            return false;
        }
        if (c is not ToggleSwitch && c.FindAncestorOfType<ToggleSwitch>() is not null)
        {
            return false;
        }
        return true;
    }

    private bool IsControlInsideBrowseToolbar(Control c)
    {
        if (BrowseToolbarGrid is null) return false;
        Visual? cur = c;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, BrowseToolbarGrid)) return true;
            cur = cur.GetVisualParent();
        }
        return false;
    }

    private static bool IsControlVisibleInScrollViewport(Control c)
    {
        ScrollViewer? sv = c.FindAncestorOfType<ScrollViewer>();
        if (sv is null || sv.Viewport.Height <= 4) return true;
        Point? topLeft = c.TranslatePoint(new Point(0, 0), sv);
        if (topLeft is null) return true;
        double top = topLeft.Value.Y;
        double bottom = top + c.Bounds.Height;
        return bottom > 2 && top < sv.Viewport.Height - 2;
    }

    private List<Control> CollectActiveGamepadFocusables()
    {
        Control? modalRoot = GetActiveGamepadFocusRoot();
        bool enforceBrowseToolbarTopGate = modalRoot is null
            && IsBrowsePage(_activePage)
            && BrowseScrollViewer is not null
            && BrowseScrollViewer.Offset.Y > 8.0;

        IEnumerable<Control> roots = modalRoot is not null
            ? [modalRoot]
            : GetActivePageFocusRoots();

        return roots
            .SelectMany(r => r.GetVisualDescendants().OfType<Control>().Prepend(r))
            .Where(c => IsGamepadInteractiveControl(c) && (!enforceBrowseToolbarTopGate || !IsControlInsideBrowseToolbar(c)))
            .Distinct()
            .ToList();
    }

    private Control? GetDefaultGamepadFocusControl()
    {
        if (UpdateCompleteOverlay.IsVisible) return UpdateCompleteOkBtn;
        if (UpdatePromptOverlay.IsVisible) return UpdatePromptInstallBtn;
        if (LinkPinOverlay.IsVisible) return CancelLinkPinBtn;
        if (UsbSudoPasswordOverlay.IsVisible) return ConfirmUsbSudoBtn.IsEnabled ? ConfirmUsbSudoBtn : CancelUsbSudoBtn;
        if (UpdateProgressOverlay.IsVisible)
        {
            if (DownloadControlButtonsPanel.IsVisible)
            {
                return PauseDownloadBtn.IsEnabled ? PauseDownloadBtn : CancelDownloadBtn;
            }
            return null;
        }

        if (_activePage == PageDetail)
        {
            if (PlayPrimaryBtn.IsEffectivelyVisible && PlayPrimaryBtn.IsEffectivelyEnabled) return PlayPrimaryBtn;
            if (UpdateGameBtn.IsEffectivelyVisible && UpdateGameBtn.IsEffectivelyEnabled) return UpdateGameBtn;
            return UniversalBackBtn;
        }

        if (_activePage == PageLibrary)
        {
            if (LibraryCardsWrap.Children.FirstOrDefault(c => c is Button b && IsCardInteractiveOrPendingLayout(b)) is Control firstCard)
            {
                return firstCard;
            }
            return SwitchViewBtn;
        }

        if (_activePage == PageCatalog)
        {
            if (DownloadsCardsWrap.Children.FirstOrDefault(c => c is Button b && IsCardInteractiveOrPendingLayout(b)) is Control firstCatCard)
            {
                return firstCatCard;
            }
            return SwitchViewBtn;
        }

        if (_activePage == PageSettings)
        {
            return TocUpdatesBtn;
        }

        return CollectActiveGamepadFocusables().FirstOrDefault();
    }

    private void ClearGamepadVisualHighlight()
    {
        _gamepadNavActive = false;
        _highlightedGamepadControl?.Classes.Set("gpSelected", false);
        _highlightedGamepadControl = null;
        if (GamepadFocusRing is not null) GamepadFocusRing.IsVisible = false;
    }

    private void UpdateGamepadFocusRingPosition()
    {
        if (GamepadFocusRing is null || GamepadFocusLayer is null) return;
        if (!_gamepadNavActive || _highlightedGamepadControl is null)
        {
            GamepadFocusRing.IsVisible = false;
            return;
        }

        Control c = _highlightedGamepadControl;
        if (!c.IsEffectivelyVisible || !c.IsEffectivelyEnabled || c.Bounds.Width < 8 || c.Bounds.Height < 8)
        {
            GamepadFocusRing.IsVisible = false;
            return;
        }

        Control? modalRoot = GetActiveGamepadFocusRoot();
        if (modalRoot is not null && !modalRoot.IsVisualAncestorOf(c))
        {
            GamepadFocusRing.IsVisible = false;
            return;
        }
        if (modalRoot is null && !IsControlVisibleInScrollViewport(c))
        {
            GamepadFocusRing.IsVisible = false;
            return;
        }

        Point? topLeft = c.TranslatePoint(new Point(0, 0), GamepadFocusLayer);
        if (topLeft is null)
        {
            GamepadFocusRing.IsVisible = false;
            return;
        }

        Canvas.SetLeft(GamepadFocusRing, Math.Round(topLeft.Value.X - 3.0));
        Canvas.SetTop(GamepadFocusRing, Math.Round(topLeft.Value.Y - 3.0));
        GamepadFocusRing.Width = Math.Ceiling(c.Bounds.Width + 6.0);
        GamepadFocusRing.Height = Math.Ceiling(c.Bounds.Height + 6.0);
        GamepadFocusRing.IsVisible = true;
    }

    private void SetGamepadFocus(Control? c, bool bringIntoView = false, bool activateVisual = true)
    {
        if (c is null) return;
        _highlightedGamepadControl?.Classes.Set("gpSelected", false);
        _highlightedGamepadControl = c;
        c.Classes.Set("gpSelected", true);
        _lastGamepadFocusedControl = new WeakReference<Control>(c);
        if (GetActiveGamepadFocusRoot() is null)
        {
            SavePageFocus(_activePage, c);
        }
        if (c is TextBox)
        {
            // Keep TextBox visually highlighted without opening OSK or trapping directional keys until Confirm (A) is pressed
            if (FocusManager?.GetFocusedElement() is Control focusedCtrl && focusedCtrl is not Window)
            {
                Focus(NavigationMethod.Directional);
            }
        }
        else
        {
            _suppressNativeBringIntoView = true;
            try
            {
                c.Focus(NavigationMethod.Directional);
            }
            finally
            {
                _suppressNativeBringIntoView = false;
            }
        }
        if (bringIntoView)
        {
            SmoothScrollControlIntoView(c);
        }
        if (activateVisual)
        {
            _gamepadNavActive = true;
            UpdateGamepadFocusRingPosition();
            Dispatcher.UIThread.Post(UpdateGamepadFocusRingPosition, DispatcherPriority.Render);
        }
    }

    private Control? GetCurrentGamepadFocusedControl(List<Control>? activeFocusables = null)
    {
        List<Control> valid = activeFocusables ?? CollectActiveGamepadFocusables();
        if (_highlightedGamepadControl is not null && valid.Contains(_highlightedGamepadControl))
        {
            return _highlightedGamepadControl;
        }
        if (FocusManager?.GetFocusedElement() is Control cur && valid.Contains(cur))
        {
            return cur;
        }
        if (_lastGamepadFocusedControl is not null
            && _lastGamepadFocusedControl.TryGetTarget(out Control? cached)
            && valid.Contains(cached))
        {
            return cached;
        }
        return null;
    }

    private void SaveBrowseCardFocus(int page, string? gameId)
    {
        if (!IsBrowsePage(page) || string.IsNullOrWhiteSpace(gameId)) return;
        WrapPanel wrap = page == PageCatalog ? DownloadsCardsWrap : LibraryCardsWrap;
        Button? card = wrap.Children.OfType<Button>()
            .FirstOrDefault(b => string.Equals(b.Tag as string, gameId, StringComparison.OrdinalIgnoreCase));
        int idx = card is not null ? wrap.Children.IndexOf(card) : -1;
        _savedPageFocus[page] = new SavedPageFocus
        {
            ControlRef = card is not null ? new WeakReference<Control>(card) : null,
            CardGameId = gameId,
            CardIndex = idx
        };
    }

    private void SavePageFocus(int page, Control? c)
    {
        if (c is null) return;
        if (page == PageLibrary && c.Parent == DownloadsCardsWrap) return;
        if (page == PageCatalog && c.Parent == LibraryCardsWrap) return;

        bool isBrowseCard = (c.Parent == LibraryCardsWrap || c.Parent == DownloadsCardsWrap)
            && c.Tag is string cardGid
            && !string.IsNullOrWhiteSpace(cardGid);
        if (isBrowseCard)
        {
            WrapPanel wrap = (WrapPanel)c.Parent!;
            _savedPageFocus[page] = new SavedPageFocus
            {
                ControlRef = new WeakReference<Control>(c),
                CardGameId = c.Tag as string,
                CardIndex = wrap.Children.IndexOf(c)
            };
            return;
        }

        _savedPageFocus[page] = new SavedPageFocus
        {
            ControlRef = new WeakReference<Control>(c),
            ControlName = c.Name,
            DetailGameId = page == PageDetail ? (_selectedGame?.GameId ?? _selectedCatalogItem?.GameId) : null
        };
    }

    private static bool IsCardInteractiveOrPendingLayout(Button b)
        => b.Focusable && b.IsEffectivelyEnabled && b.IsEffectivelyVisible;

    private Control? ResolveSavedPageFocusControl(int page)
    {
        if (!_savedPageFocus.TryGetValue(page, out SavedPageFocus? saved)) return null;

        if (IsBrowsePage(page))
        {
            WrapPanel wrap = page == PageCatalog ? DownloadsCardsWrap : LibraryCardsWrap;
            if (!string.IsNullOrWhiteSpace(saved.CardGameId))
            {
                Button? card = wrap.Children.OfType<Button>()
                    .FirstOrDefault(b => string.Equals(b.Tag as string, saved.CardGameId, StringComparison.OrdinalIgnoreCase)
                                         && IsCardInteractiveOrPendingLayout(b));
                if (card is not null) return card;
                if (saved.CardIndex >= 0 && wrap.Children.Count > 0)
                {
                    int clamped = Math.Clamp(saved.CardIndex, 0, wrap.Children.Count - 1);
                    if (wrap.Children[clamped] is Button fallbackCard && IsCardInteractiveOrPendingLayout(fallbackCard))
                    {
                        return fallbackCard;
                    }
                }
                return null;
            }
        }

        if (page == PageDetail)
        {
            string? activeDetailId = _selectedGame?.GameId ?? _selectedCatalogItem?.GameId;
            if (!string.Equals(saved.DetailGameId, activeDetailId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        if (saved.ControlRef is not null
            && saved.ControlRef.TryGetTarget(out Control? target)
            && target.Focusable
            && target.IsEffectivelyEnabled
            && target.IsEffectivelyVisible)
        {
            return target;
        }

        return null;
    }

    private void SyncGamepadFocusForOpenModal(Control? preferredControl = null)
    {
        if (_gamepadNavActive)
        {
            Control? target = preferredControl is not null
                && preferredControl.IsEffectivelyVisible
                && preferredControl.IsEffectivelyEnabled
                ? preferredControl
                : GetDefaultGamepadFocusControl();

            if (target is not null)
            {
                SetGamepadFocus(target, bringIntoView: false, activateVisual: true);
            }
            else if (GamepadFocusRing is not null)
            {
                GamepadFocusRing.IsVisible = false;
            }
            Dispatcher.UIThread.Post(UpdateGamepadFocusRingPosition, DispatcherPriority.Render);
        }
        else if (preferredControl is not null)
        {
            preferredControl.Focus(NavigationMethod.Directional);
        }
    }

    private void ActivateInitialLaunchHighlight(bool bypassSelfTestGuard = false)
    {
        if (_shuttingDown || (!bypassSelfTestGuard && (_headlessRender || _runningSelfTest))) return;
        if (GetActiveGamepadFocusRoot() is not null)
        {
            SyncGamepadFocusForOpenModal(GetDefaultGamepadFocusControl());
            return;
        }
        _gamepadNavActive = true;
        FocusDefaultGamepadControl(force: true);
        UpdateGamepadFocusRingPosition();
        if (!bypassSelfTestGuard)
        {
            Dispatcher.UIThread.Post(UpdateGamepadFocusRingPosition, DispatcherPriority.Render);
        }
    }

    private void FocusDefaultGamepadControl(bool force = false)
    {
        if (GetActiveGamepadFocusRoot() is not null)
        {
            Control? modalDef = GetDefaultGamepadFocusControl();
            if (modalDef is not null)
            {
                SetGamepadFocus(modalDef, bringIntoView: false, activateVisual: _gamepadNavActive);
            }
            return;
        }

        if (!force && FocusManager?.GetFocusedElement() is Control cur && IsGamepadInteractiveControl(cur))
        {
            if (cur is TextBox) return;
            List<Control> active = CollectActiveGamepadFocusables();
            if (active.Contains(cur))
            {
                SetGamepadFocus(cur, bringIntoView: false, activateVisual: _gamepadNavActive);
                return;
            }
        }

        Control? saved = ResolveSavedPageFocusControl(_activePage);
        if (saved is not null)
        {
            bool ensureVisible = !IsBrowsePage(_activePage) && !IsControlVisibleInScrollViewport(saved);
            SetGamepadFocus(saved, bringIntoView: ensureVisible, activateVisual: _gamepadNavActive);
            return;
        }

        Control? def = GetDefaultGamepadFocusControl();
        SetGamepadFocus(def, bringIntoView: false, activateVisual: _gamepadNavActive);
    }

    private ScrollViewer? GetActiveRightStickScrollViewer()
    {
        if (UpdatePromptOverlay.IsVisible)
        {
            return UpdatePromptListText.FindAncestorOfType<ScrollViewer>();
        }
        if (IsAnyPromptOrTransferModalOpen())
        {
            return null;
        }
        if (_activePage == PageDetail && DetailView.IsVisible) return DetailView;
        if (_activePage == PageSettings && SettingsScrollViewer.IsVisible) return SettingsScrollViewer;
        if (IsBrowsePage(_activePage) && BrowseScrollViewer.IsVisible) return BrowseScrollViewer;
        return null;
    }

    private void SuppressNativeBringIntoViewInScrollViewer(ScrollViewer? sv)
    {
        if (sv?.Content is Control contentCtrl)
        {
            contentCtrl.AddHandler(RequestBringIntoViewEvent, (_, ev) =>
            {
                if (_suppressNativeBringIntoView || (_gamepadNavActive && !_runningSelfTest && !_headlessRender))
                {
                    ev.Handled = true;
                }
            }, RoutingStrategies.Bubble);
        }
    }

    private void CancelSmoothScroll()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _smoothScrollCts, null);
        if (prev is null) return;
        try { prev.Cancel(); } catch { }
        try { prev.Dispose(); } catch { }
    }

    internal static double? ComputeTargetScrollYForControl(ScrollViewer? sv, Control? c)
    {
        if (sv is null || c is null) return null;
        double viewH = sv.Viewport.Height;
        if (viewH <= 4.0) return null;
        Point? topLeft = c.TranslatePoint(new Point(0, 0), sv);
        if (topLeft is null) return null;

        double currentY = sv.Offset.Y;
        double maxY = Math.Max(0.0, Math.Max(sv.ScrollBarMaximum.Y, sv.Extent.Height - viewH));
        double topRel = topLeft.Value.Y;
        double bottomRel = topRel + c.Bounds.Height;
        double margin = Math.Min(28.0, viewH * 0.10);

        if (topRel >= margin && bottomRel <= viewH - margin)
        {
            return null;
        }

        double rawTarget = (topRel < margin || c.Bounds.Height > viewH - margin * 2.0)
            ? currentY + topRel - margin
            : currentY + (bottomRel + margin - viewH);
        double clamped = Math.Clamp(rawTarget, 0.0, maxY);
        return Math.Abs(clamped - currentY) < 0.75 ? null : clamped;
    }

    private void SmoothScrollControlIntoView(Control c, double durationMs = 180.0)
    {
        ScrollViewer? sv = c.FindAncestorOfType<ScrollViewer>();
        double? targetY = ComputeTargetScrollYForControl(sv, c);
        if (sv is not null && targetY.HasValue)
        {
            SmoothScrollViewerToY(sv, targetY.Value, durationMs);
        }
    }

    private void SmoothScrollViewerToY(ScrollViewer sv, double targetY, double durationMs = 180.0)
    {
        CancelSmoothScroll();
        double maxY = Math.Max(0.0, Math.Max(sv.ScrollBarMaximum.Y, sv.Extent.Height - sv.Viewport.Height));
        double clampedTarget = Math.Clamp(targetY, 0.0, maxY);
        double startY = sv.Offset.Y;

        if (_runningSelfTest || _headlessRender || durationMs <= 0.0 || Math.Abs(clampedTarget - startY) < 0.75)
        {
            sv.Offset = new Vector(sv.Offset.X, clampedTarget);
            UpdateGamepadFocusRingPosition();
            return;
        }

        var cts = new CancellationTokenSource();
        CancellationTokenSource? old = Interlocked.Exchange(ref _smoothScrollCts, cts);
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }

        _ = AnimateSmoothScrollAsync(sv, startY, clampedTarget, durationMs, cts);
    }

    private async Task AnimateSmoothScrollAsync(
        ScrollViewer sv,
        double startY,
        double targetY,
        double durationMs,
        CancellationTokenSource cts)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            while (!cts.Token.IsCancellationRequested && !_shuttingDown)
            {
                double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
                double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
                double nextY = startY + (targetY - startY) * eased;

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (cts.Token.IsCancellationRequested || _shuttingDown) return;
                    sv.Offset = new Vector(sv.Offset.X, nextY);
                    UpdateGamepadFocusRingPosition();
                }, DispatcherPriority.Render);

                if (t >= 1.0) break;
                await Task.Delay(14, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            if (ReferenceEquals(_smoothScrollCts, cts))
            {
                Interlocked.CompareExchange(ref _smoothScrollCts, null, cts);
            }
            try { cts.Dispose(); } catch { }
        }
    }

    private void HandleRightStickScroll(double deltaY)
    {
        if (_capturingEntry is not null) return;
        ScrollViewer? scroller = GetActiveRightStickScrollViewer();
        if (scroller is null) return;

        CancelSmoothScroll();
        _gamepadNavActive = true;

        double maxY = Math.Max(0.0, scroller.Extent.Height - scroller.Viewport.Height);
        if (scroller.ScrollBarMaximum.Y > maxY) maxY = scroller.ScrollBarMaximum.Y;
        double nextY = Math.Clamp(scroller.Offset.Y + deltaY, 0.0, maxY);
        scroller.Offset = new Vector(scroller.Offset.X, nextY);
        UpdateGamepadFocusRingPosition();
    }

    private static bool ActivateGamepadFocusedControl(Control? focused)
    {
        switch (focused)
        {
            case ToggleSwitch ts when ts.IsEffectivelyEnabled && ts.IsEffectivelyVisible:
                ts.IsChecked = !(ts.IsChecked == true);
                return true;
            case CheckBox chk when chk.IsEffectivelyEnabled && chk.IsEffectivelyVisible:
                chk.IsChecked = !(chk.IsChecked == true);
                return true;
            case Button btn when btn.IsEffectivelyEnabled && btn.IsEffectivelyVisible:
                btn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return true;
            case ComboBox cb when cb.IsEffectivelyEnabled && cb.IsEffectivelyVisible:
                cb.IsDropDownOpen = false;
                if (cb.ItemCount > 0)
                {
                    int nextIdx = (cb.SelectedIndex + 1 + cb.ItemCount) % cb.ItemCount;
                    cb.SelectedIndex = nextIdx;
                }
                return true;
            case TextBox tb when tb.IsEffectivelyEnabled && tb.IsEffectivelyVisible:
                tb.Focus(NavigationMethod.Pointer);
                return true;
            default:
                return false;
        }
    }

    private void HandleGamepadAction(GamepadNavAction action, bool fromKeyboard = false)
    {
        if (_capturingEntry is not null)
        {
            return;
        }

        if (!fromKeyboard)
        {
            _lastGamepadNavAction = action;
            _lastGamepadNavActionUtc = DateTime.UtcNow;
        }

        if (UpdateProgressOverlay.IsVisible)
        {
            if (DownloadControlButtonsPanel.IsVisible)
            {
                if (action is GamepadNavAction.Left or GamepadNavAction.Right or GamepadNavAction.Up or GamepadNavAction.Down)
                {
                    MoveGamepadFocus(action);
                }
                else if (action == GamepadNavAction.Confirm)
                {
                    if (!ActivateGamepadFocusedControl(GetCurrentGamepadFocusedControl()))
                    {
                        OnPauseDownloadClicked(this, new RoutedEventArgs());
                    }
                }
                else if (action == GamepadNavAction.Back && CancelDownloadBtn.IsEnabled)
                {
                    OnCancelDownloadClicked(this, new RoutedEventArgs());
                }
            }
            return;
        }

        if (UpdateCompleteOverlay.IsVisible)
        {
            if (action is GamepadNavAction.Confirm or GamepadNavAction.Back)
            {
                OnUpdateCompleteOkClicked(this, new RoutedEventArgs());
            }
            return;
        }

        if (LinkPinOverlay.IsVisible)
        {
            if (action is GamepadNavAction.Left or GamepadNavAction.Right or GamepadNavAction.Up or GamepadNavAction.Down)
            {
                MoveGamepadFocus(action);
            }
            else if (action == GamepadNavAction.Confirm)
            {
                if (!ActivateGamepadFocusedControl(GetCurrentGamepadFocusedControl()))
                {
                    OnCancelLinkPinClicked(this, new RoutedEventArgs());
                }
            }
            else if (action == GamepadNavAction.Back)
            {
                OnCancelLinkPinClicked(this, new RoutedEventArgs());
            }
            return;
        }

        if (UsbSudoPasswordOverlay.IsVisible)
        {
            if (action is GamepadNavAction.Left or GamepadNavAction.Right or GamepadNavAction.Up or GamepadNavAction.Down)
            {
                MoveGamepadFocus(action);
            }
            else if (action == GamepadNavAction.Confirm)
            {
                if (!ActivateGamepadFocusedControl(GetCurrentGamepadFocusedControl()) && ConfirmUsbSudoBtn.IsEnabled)
                {
                    OnConfirmUsbSudoClicked(this, new RoutedEventArgs());
                }
            }
            else if (action == GamepadNavAction.Back)
            {
                OnCancelUsbSudoClicked(this, new RoutedEventArgs());
            }
            return;
        }

        if (UpdatePromptOverlay.IsVisible)
        {
            if (action is GamepadNavAction.Left or GamepadNavAction.Right or GamepadNavAction.Up or GamepadNavAction.Down)
            {
                MoveGamepadFocus(action);
            }
            else if (action == GamepadNavAction.Confirm)
            {
                if (!ActivateGamepadFocusedControl(GetCurrentGamepadFocusedControl()))
                {
                    OnPromptInstallClicked(this, new RoutedEventArgs());
                }
            }
            else if (action == GamepadNavAction.Back)
            {
                OnPromptCancelClicked(this, new RoutedEventArgs());
            }
            return;
        }

        switch (action)
        {
            case GamepadNavAction.PrevTab:
            case GamepadNavAction.NextTab:
                if (IsBrowsePage(_activePage))
                {
                    int targetPage = _activePage == PageCatalog ? PageLibrary : PageCatalog;
                    SwitchPage(targetPage);
                    if (targetPage == PageCatalog && _catalog.Count == 0 && !_headlessRender) _ = LoadCatalogAsync();
                }
                return;
            case GamepadNavAction.Back:
                if (FocusManager?.GetFocusedElement() is TextBox)
                {
                    FocusDefaultGamepadControl(force: true);
                }
                else if (!IsBrowsePage(_activePage))
                {
                    NavigateBack();
                }
                else if (_activePage == PageCatalog)
                {
                    SwitchPage(PageLibrary);
                }
                return;
            case GamepadNavAction.Confirm:
                if (!ActivateGamepadFocusedControl(GetCurrentGamepadFocusedControl()))
                {
                    FocusDefaultGamepadControl(force: true);
                }
                return;
            case GamepadNavAction.Up:
            case GamepadNavAction.Down:
            case GamepadNavAction.Left:
            case GamepadNavAction.Right:
                MoveGamepadFocus(action);
                return;
        }
    }

    private void MoveGamepadFocus(GamepadNavAction dir)
    {
        _gamepadNavActive = true;

        List<Control> focusables = CollectActiveGamepadFocusables();
        if (focusables.Count == 0) return;

        Control? current = GetCurrentGamepadFocusedControl(focusables);
        if (current is null)
        {
            Control? initial = GetDefaultGamepadFocusControl();
            if (initial is null || !focusables.Contains(initial) || initial is TextBox)
            {
                IEnumerable<Control> pool = IsBrowsePage(_activePage)
                    ? focusables.Where(c => IsControlVisibleInScrollViewport(c) && !IsControlInsideBrowseToolbar(c) && c is not TextBox)
                    : Enumerable.Empty<Control>();
                initial = pool.FirstOrDefault()
                    ?? focusables.FirstOrDefault(c => IsControlVisibleInScrollViewport(c) && c is not TextBox)
                    ?? focusables.FirstOrDefault(c => c is not TextBox)
                    ?? focusables[0];
            }
            SetGamepadFocus(initial, bringIntoView: true);
            return;
        }

        if (GetActiveGamepadFocusRoot() is null && !IsControlVisibleInScrollViewport(current))
        {
            // When user scrolled the camera away with Right Stick and starts moving again,
            // smoothly slide back to where focus is supposed to be instead of snapping or jumping elsewhere.
            SetGamepadFocus(current, bringIntoView: true);
            return;
        }

        Point? curCenter = current.TranslatePoint(new Point(current.Bounds.Width / 2.0, current.Bounds.Height / 2.0), this);
        if (curCenter is null) return;

        Control? FindBestCandidate(IEnumerable<Control> pool, bool requireSameRowBand)
        {
            Control? bestHit = null;
            double bestScore = double.MaxValue;
            foreach (Control cand in pool)
            {
                if (ReferenceEquals(cand, current)) continue;
                Point? cCenter = cand.TranslatePoint(new Point(cand.Bounds.Width / 2.0, cand.Bounds.Height / 2.0), this);
                if (cCenter is null) continue;

                double dx = cCenter.Value.X - curCenter.Value.X;
                double dy = cCenter.Value.Y - curCenter.Value.Y;

                bool matches = dir switch
                {
                    GamepadNavAction.Up => dy < -6,
                    GamepadNavAction.Down => dy > 6,
                    GamepadNavAction.Left => dx < -6,
                    GamepadNavAction.Right => dx > 6,
                    _ => false
                };
                if (!matches) continue;

                if (dir is GamepadNavAction.Left or GamepadNavAction.Right)
                {
                    double sameRowTolerance = Math.Max(current.Bounds.Height, cand.Bounds.Height) * 0.65;
                    if (requireSameRowBand && Math.Abs(dy) > sameRowTolerance) continue;
                    if (!requireSameRowBand && Math.Abs(dy) > Math.Abs(dx) * 1.1) continue;
                }

                double primary = dir is GamepadNavAction.Up or GamepadNavAction.Down ? Math.Abs(dy) : Math.Abs(dx);
                double secondary = dir is GamepadNavAction.Up or GamepadNavAction.Down ? Math.Abs(dx) : Math.Abs(dy);
                double score = primary + secondary * 2.2;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestHit = cand;
                }
            }
            return bestHit;
        }

        Control? best = null;
        bool isBrowseCard = current.Parent == LibraryCardsWrap || current.Parent == DownloadsCardsWrap;
        bool inBrowseToolbar = IsControlInsideBrowseToolbar(current);

        if (GetActiveGamepadFocusRoot() is null && dir is GamepadNavAction.Left or GamepadNavAction.Right)
        {
            if (isBrowseCard)
            {
                best = FindBestCandidate(focusables.Where(c => !IsControlInsideBrowseToolbar(c)), requireSameRowBand: true);
                if (best is not null) SetGamepadFocus(best, bringIntoView: true);
                return;
            }
            if (inBrowseToolbar)
            {
                best = FindBestCandidate(focusables.Where(IsControlInsideBrowseToolbar), requireSameRowBand: true);
                if (best is not null) SetGamepadFocus(best, bringIntoView: true);
                return;
            }
        }

        if (GetActiveGamepadFocusRoot() is null && isBrowseCard && dir == GamepadNavAction.Down)
        {
            best = FindBestCandidate(focusables.Where(c => !IsControlInsideBrowseToolbar(c)), requireSameRowBand: false);
        }
        else if (GetActiveGamepadFocusRoot() is null && IsBrowsePage(_activePage) && dir == GamepadNavAction.Up && !inBrowseToolbar)
        {
            best = FindBestCandidate(focusables.Where(c => !IsControlInsideBrowseToolbar(c)), requireSameRowBand: false);
            if (best is null && BrowseScrollViewer is not null && BrowseScrollViewer.Offset.Y > 8.0)
            {
                SmoothScrollViewerToY(BrowseScrollViewer, 0);
                return;
            }
        }

        if (best is null && isBrowseCard && dir == GamepadNavAction.Down)
        {
            // Pressing Down from a browse card never falls back to toolbar controls
        }
        else if (best is null && dir is GamepadNavAction.Left or GamepadNavAction.Right)
        {
            best = FindBestCandidate(focusables, requireSameRowBand: true)
                ?? FindBestCandidate(focusables, requireSameRowBand: false);
        }
        else
        {
            best ??= FindBestCandidate(focusables, requireSameRowBand: false);
        }

        if (best is not null)
        {
            SetGamepadFocus(best, bringIntoView: true);
            return;
        }

        // Scroll edge support so long Detail / Settings pages remain browsable with only stick/D-pad
        if (GetActiveGamepadFocusRoot() is null && dir is GamepadNavAction.Up or GamepadNavAction.Down)
        {
            ScrollViewer? scroller = _activePage == PageDetail
                ? DetailView
                : (_activePage == PageSettings ? SettingsScrollViewer : BrowseScrollViewer);
            if (scroller is not null)
            {
                double delta = dir == GamepadNavAction.Up ? -240 : 240;
                double nextY = Math.Clamp(scroller.Offset.Y + delta, 0, Math.Max(0, scroller.ScrollBarMaximum.Y));
                SmoothScrollViewerToY(scroller, nextY);
            }
        }
    }

    public bool RunUiSelfTest(int width, int height, string? previewBasePath = null)
    {
        _runningSelfTest = true;
        try
        {
            static void Assert(bool cond, string msg)
            {
                if (!cond) throw new InvalidOperationException("Self-test assertion failed: " + msg);
            }

            // Verify responsive grid column scaling across target aspect ratios (especially 16:10 / 1200p)
            var m1920 = ComputeResponsiveCardMetrics(1920);
            var m1536 = ComputeResponsiveCardMetrics(1536);
            var m1280 = ComputeResponsiveCardMetrics(1280);
            var m1180 = ComputeResponsiveCardMetrics(1180);
            var m920 = ComputeResponsiveCardMetrics(920);
            Assert(m1920.Cols >= 7 && m1920.Cols > m1536.Cols && m1536.Cols >= m1280.Cols && m1280.Cols >= m1180.Cols && m1180.Cols > m920.Cols && m1180.Cols >= 6,
                $"Expected monotonic column counts with >=6 cols at 1180px, got 1920={m1920.Cols}, 1536={m1536.Cols}, 1280={m1280.Cols}, 1180={m1180.Cols}, 920={m920.Cols}");
            Assert(m1920.Gap > m1280.Gap && m1280.Gap >= m920.Gap,
                $"Expected gap to scale with width, got 1920={m1920.Gap}, 1280={m1280.Gap}, 920={m920.Gap}");
            Console.WriteLine($"[self-test] Responsive 16:10 grid cols 1920={m1920.Cols}({m1920.CardWidth}px,gap={m1920.Gap}) / 1280={m1280.Cols} / 920={m920.Cols} (OK)");

            // Seed synthetic installed games + 30 catalog items (spanning 4 rows at 1920x1200 for scroll tests)
            var synthGames = new List<InstalledGameState>();
            var synthCatalog = new List<CatalogGameItem>();
            string[] plats = ["N64", "PS2", "PS1", "PC"];
            for (int i = 1; i <= 45; i++)
            {
                string plat = plats[(i - 1) % plats.Length];
                string gid = $"selftest_game_{i:D2}";
                string title = $"Test Title {i:D2}";
                bool isInstalled = i <= 6;
                bool hasUpdate = i == 2;
                if (isInstalled)
                {
                    synthGames.Add(new InstalledGameState
                    {
                        GameId = gid,
                        GameTitle = title,
                        Platform = plat,
                        PortVersion = "1.0.0",
                        ActiveVersion = "1.0.0",
                        HasWindowsBinary = true,
                        HasLinuxBinary = true,
                        Metadata = new GameMetadataPayload
                        {
                            DisplayTitle = title,
                            PlatformLabel = plat,
                            Developer = "Golem Test Studio",
                            Summary = "Self-test synthetic entry."
                        }
                    });
                }

                synthCatalog.Add(new CatalogGameItem
                {
                    GameId = gid,
                    GameKey = gid,
                    Title = title,
                    DisplayTitle = title,
                    Platform = plat,
                    PortVersion = hasUpdate ? "1.2.0" : "1.0.0",
                    HasRom = plat != "PC",
                    RomSizeBytes = 16L * 1024L * 1024L,
                    Metadata = new GameMetadataPayload
                    {
                        DisplayTitle = title,
                        PlatformLabel = plat
                    }
                });
            }

            _games = synthGames;
            _catalog = synthCatalog.ToList();

            // Seed real 2:3 synthetic artwork bitmaps for first 2 cards to verify centered cover rendering
            var synthArtDirs = new List<string>();
            if (!string.IsNullOrWhiteSpace(previewBasePath))
            {
                for (int artIdx = 1; artIdx <= 2; artIdx++)
                {
                    string gid = $"selftest_game_{artIdx:D2}";
                    string artBorderBg = artIdx == 1 ? "#1E3A8A" : "#7C2D12";
                    string artAccent = artIdx == 1 ? "#60A5FA" : "#FB923C";
                    var artBadge = new Border
                    {
                        Width = 240,
                        Height = 360,
                        Background = Brush.Parse(artBorderBg),
                        BorderBrush = Brush.Parse(artAccent),
                        BorderThickness = new Thickness(6),
                        Child = new Border
                        {
                            Margin = new Thickness(24),
                            BorderBrush = Brush.Parse("#F8FAFC"),
                            BorderThickness = new Thickness(3),
                            CornerRadius = new CornerRadius(12),
                            Child = new TextBlock
                            {
                                Text = $"2:3 POSTER\n0{artIdx}",
                                FontSize = 26,
                                FontWeight = FontWeight.ExtraBold,
                                Foreground = Brush.Parse("#FFFFFF"),
                                TextAlignment = TextAlignment.Center,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center
                            }
                        }
                    };
                    artBadge.Measure(new Size(240, 360));
                    artBadge.Arrange(new Rect(0, 0, 240, 360));
                    using var artRtb = new RenderTargetBitmap(new PixelSize(240, 360), new Vector(96, 96));
                    artRtb.Render(artBadge);
                    using var artMs = new MemoryStream();
                    artRtb.Save(artMs);
                    string savedPath = _storage.SaveArtwork(gid, "cover", ".png", artMs.ToArray());
                    string? parentDir = Path.GetDirectoryName(savedPath);
                    if (!string.IsNullOrWhiteSpace(parentDir)) synthArtDirs.Add(parentDir);
                    synthGames[artIdx - 1].CoverImagePath = savedPath;
                }
            }

            ApplyResponsiveLayout(forcePanelWidthUpdate: true);
            RenderLibraryCards();
            RenderDownloadsCards();
            SwitchPage(PageLibrary);
            UpdateLayout();

            // Clean up temporary synthetic cover directories after rendering previews later
            void CleanupSynthArt()
            {
                foreach (string d in synthArtDirs)
                {
                    try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
                }
                synthArtDirs.Clear();
            }

            // 1. Library View assertions + SwitchActionStack (SwitchViewBtn + UpdateAllGamesBtn) centering
            Assert(_activePage == PageLibrary, "Initial active page must be PageLibrary");
            Assert(LibrarySection.IsVisible && !DownloadsSection.IsVisible, "Library must show only MY LIBRARY");
            Assert(!UniversalBackBtn.IsVisible, "Back button hidden on root Library view");
            Assert(Equals(SwitchViewBtn.Content?.ToString(), "Switch to Catalog"), $"SwitchViewBtn text on Library={SwitchViewBtn.Content}");
            Assert(UpdateAllGamesBtn.IsVisible && Equals(UpdateAllGamesBtn.Content?.ToString(), "Update All (1)"),
                $"UpdateAllGamesBtn must be visible with 'Update All (1)', got IsVisible={UpdateAllGamesBtn.IsVisible}, Content={UpdateAllGamesBtn.Content}");

            static (Rect Group, Rect SwitchBtn, Rect UpdateBtn, double LeftGap, double RightGap) MeasureSwitchGroup(
                Window win, Control group, Button sw, Button upd, Button leftNeighbor, Button rightNeighbor)
            {
                Point grpPos = group.TranslatePoint(new Point(0, 0), win) ?? throw new InvalidOperationException("No group transform");
                Point swPos = sw.TranslatePoint(new Point(0, 0), win) ?? throw new InvalidOperationException("No sw transform");
                Point updPos = upd.TranslatePoint(new Point(0, 0), win) ?? throw new InvalidOperationException("No upd transform");
                Point leftPos = leftNeighbor.TranslatePoint(new Point(0, 0), win) ?? throw new InvalidOperationException("No left transform");
                Point rightPos = rightNeighbor.TranslatePoint(new Point(0, 0), win) ?? throw new InvalidOperationException("No right transform");
                var grpRect = new Rect(grpPos, group.Bounds.Size);
                var swRect = new Rect(swPos, sw.Bounds.Size);
                var updRect = new Rect(updPos, upd.Bounds.Size);
                double leftEdge = leftPos.X + leftNeighbor.Bounds.Width;
                double rightEdge = rightPos.X;
                return (grpRect, swRect, updRect, grpRect.X - leftEdge, rightEdge - (grpRect.X + grpRect.Width));
            }

            var libMeas = MeasureSwitchGroup(this, SwitchActionStack, SwitchViewBtn, UpdateAllGamesBtn, SortConsoleBtn, RefreshLibraryBtn);
            Assert(Math.Abs(libMeas.LeftGap - libMeas.RightGap) <= 2.0,
                $"SwitchActionStack not centered on Library: leftGap={libMeas.LeftGap:F2}, rightGap={libMeas.RightGap:F2}");
            Assert(libMeas.UpdateBtn.X > libMeas.SwitchBtn.X + libMeas.SwitchBtn.Width,
                $"UpdateAllGamesBtn must sit to the right of SwitchViewBtn: sw={libMeas.SwitchBtn}, upd={libMeas.UpdateBtn}");

            // Cards wraps centered check
            Assert(LibraryCardsWrap.HorizontalAlignment == HorizontalAlignment.Center, "Library wrap must be centered");
            Assert(DownloadsCardsWrap.HorizontalAlignment == HorizontalAlignment.Center, "Catalog wrap must be centered");

            if (!string.IsNullOrWhiteSpace(previewBasePath))
            {
                string libPng = Path.GetFullPath(previewBasePath + "_library.png");
                Directory.CreateDirectory(Path.GetDirectoryName(libPng)!);
                using var rtbLib = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
                rtbLib.Render(this);
                rtbLib.Save(libPng);
            }

            // 2. Click Switch to Catalog -> verify both buttons stay in exact same spot & size
            SwitchViewBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();

            Assert(_activePage == PageCatalog, "Clicking SwitchViewBtn must switch to PageCatalog");
            Assert(!LibrarySection.IsVisible && DownloadsSection.IsVisible, "Catalog must show only CATALOG");
            Assert(!UniversalBackBtn.IsVisible, "Back button hidden on root Catalog view");
            Assert(Equals(SwitchViewBtn.Content?.ToString(), "Switch to Library"), $"SwitchViewBtn text on Catalog={SwitchViewBtn.Content}");

            var catMeas = MeasureSwitchGroup(this, SwitchActionStack, SwitchViewBtn, UpdateAllGamesBtn, SortConsoleBtn, RefreshLibraryBtn);
            Assert(Math.Abs(libMeas.SwitchBtn.X - catMeas.SwitchBtn.X) < 0.5
                && Math.Abs(libMeas.SwitchBtn.Y - catMeas.SwitchBtn.Y) < 0.5
                && Math.Abs(libMeas.SwitchBtn.Width - catMeas.SwitchBtn.Width) < 0.5
                && Math.Abs(libMeas.SwitchBtn.Height - catMeas.SwitchBtn.Height) < 0.5,
                $"SwitchViewBtn shifted or resized between views: lib={libMeas.SwitchBtn} vs cat={catMeas.SwitchBtn}");
            Assert(Math.Abs(libMeas.UpdateBtn.X - catMeas.UpdateBtn.X) < 0.5
                && Math.Abs(libMeas.UpdateBtn.Y - catMeas.UpdateBtn.Y) < 0.5
                && Math.Abs(libMeas.UpdateBtn.Width - catMeas.UpdateBtn.Width) < 0.5
                && Math.Abs(libMeas.UpdateBtn.Height - catMeas.UpdateBtn.Height) < 0.5,
                $"UpdateAllGamesBtn shifted or resized between views: lib={libMeas.UpdateBtn} vs cat={catMeas.UpdateBtn}");
            Assert(Math.Abs(catMeas.LeftGap - catMeas.RightGap) <= 2.0,
                $"SwitchActionStack not centered on Catalog: leftGap={catMeas.LeftGap:F2}, rightGap={catMeas.RightGap:F2}");
            Console.WriteLine($"[self-test] SwitchViewBtn + UpdateAllGamesBtn fixed (sw={catMeas.SwitchBtn.Width:F0}x{catMeas.SwitchBtn.Height:F0}, upd={catMeas.UpdateBtn.Width:F0}x{catMeas.UpdateBtn.Height:F0}, leftGap={catMeas.LeftGap:F1}, rightGap={catMeas.RightGap:F1}) (OK)");

            if (DownloadsCardsWrap.Children.Count >= _cardCols && _cardCols > 1)
            {
                Point firstPos = DownloadsCardsWrap.Children[0].TranslatePoint(new Point(0, 0), this)
                    ?? throw new InvalidOperationException("No first catalog card transform");
                for (int col = 1; col < _cardCols; col++)
                {
                    Point pos = DownloadsCardsWrap.Children[col].TranslatePoint(new Point(0, 0), this)
                        ?? throw new InvalidOperationException($"No catalog card[{col}] transform");
                    Assert(Math.Abs(pos.Y - firstPos.Y) <= 1.0,
                        $"Catalog row 1 wrapped early at column {col + 1}/{_cardCols}: firstY={firstPos.Y:F1}, cardY={pos.Y:F1}");
                }
            }

            if (!string.IsNullOrWhiteSpace(previewBasePath))
            {
                string catPng = Path.GetFullPath(previewBasePath + "_catalog.png");
                Directory.CreateDirectory(Path.GetDirectoryName(catPng)!);
                using var rtbCat = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
                rtbCat.Render(this);
                rtbCat.Save(catPng);
            }
            CleanupSynthArt();

            // 3. Scroll down in Catalog, click an installed Catalog card -> opens Library Detail -> Back restores Catalog + scroll
            BrowseScrollViewer.Offset = new Vector(0, 120);
            UpdateLayout();
            double appliedScroll = BrowseScrollViewer.Offset.Y;
            Assert(appliedScroll >= 100, $"Expected Catalog scroll offset >= 100 at {width}x{height}, got {appliedScroll} (extent={BrowseScrollViewer.Extent.Height}, viewport={BrowseScrollViewer.Viewport.Height})");

            Button? installedCatalogCard = DownloadsCardsWrap.Children
                .OfType<Button>()
                .FirstOrDefault(b => Equals(b.Tag?.ToString(), "selftest_game_02"));
            Assert(installedCatalogCard is not null, "Installed catalog card selftest_game_02 not found");
            var catalogTexts = installedCatalogCard!
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(t => t.Text ?? "")
                .ToList();
            Assert(!catalogTexts.Any(t => string.Equals(t, "INSTALLED", StringComparison.OrdinalIgnoreCase)),
                $"Installed catalog card must not render INSTALLED pill: [{string.Join(", ", catalogTexts)}]");
            Assert(!catalogTexts.Any(t => t.Contains(" MB", StringComparison.OrdinalIgnoreCase) || t.Contains(" KB", StringComparison.OrdinalIgnoreCase)),
                $"Catalog card must not render file size: [{string.Join(", ", catalogTexts)}]");

            installedCatalogCard!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();
            Assert(_activePage == PageDetail, "Clicking installed Catalog card must open PageDetail");
            Assert(string.Equals(_selectedGame?.GameId, "selftest_game_02", StringComparison.OrdinalIgnoreCase),
                $"Expected selected game selftest_game_02, got {_selectedGame?.GameId}");
            Assert(UniversalBackBtn.IsVisible, "Back button visible on Detail view");
            Assert(Math.Abs(_savedCatalogScrollOffset.Y - appliedScroll) < 0.5,
                $"Saved catalog scroll offset mismatch: {_savedCatalogScrollOffset.Y} vs {appliedScroll}");

            // Verify Detail hero action layout (Update/Check to left of Play in lower-right corner)
            Assert(DetailHeroActionsPanel.HorizontalAlignment == HorizontalAlignment.Right
                && DetailHeroActionsPanel.VerticalAlignment == VerticalAlignment.Bottom,
                $"DetailHeroActionsPanel must be aligned Right/Bottom, got {DetailHeroActionsPanel.HorizontalAlignment}/{DetailHeroActionsPanel.VerticalAlignment}");
            Assert(DetailHeroActionsPanel.Children.IndexOf(UpdateGameBtn) < DetailHeroActionsPanel.Children.IndexOf(PlayPrimaryBtn),
                "UpdateGameBtn must precede PlayPrimaryBtn in DetailHeroActionsPanel");

            // Verify Detail Info YOU BRING states (NEEDED / READY / NONE NEEDED)
            string origGamePlatform = _selectedGame!.Platform;
            string? origGameRomFileName = _selectedGame.RomFileName;
            string? origGameResolvedRomPath = _selectedGame.ResolvedRomPath;
            string? origManifestRomFileName = _selectedGame.Manifest?.RomFileName;
            try
            {
                Assert(InfoYouBringCard.IsVisible, "InfoYouBringCard must be visible in Detail Info section");

                // 1) Missing console ROM -> NEEDED
                _selectedGame.Platform = "n64";
                _selectedGame.RomFileName = null;
                _selectedGame.ResolvedRomPath = null;
                if (_selectedGame.Manifest is not null) _selectedGame.Manifest.RomFileName = null;
                RenderDetailInfo();
                UpdateLayout();
                Assert(string.Equals(InfoYouBringStatusText.Text, "NEEDED", StringComparison.Ordinal),
                    $"Expected YOU BRING status NEEDED for missing N64 ROM, got '{InfoYouBringStatusText.Text}'");
                Assert(InfoYouBringPrimaryText.Text?.Contains("Nintendo 64 ROM", StringComparison.Ordinal) ?? false,
                    $"Expected Nintendo 64 ROM requirement text, got '{InfoYouBringPrimaryText.Text}'");
                Assert(InfoYouBringActionsPanel.IsVisible && InfoYouBringRescanBtn.IsVisible && InfoYouBringOpenRomsBtn.IsVisible,
                    "NEEDED state must show Rescan and Open ROMs Folder actions");

                // 2) Ready console ROM -> READY
                _selectedGame.ResolvedRomPath = @"C:\fake\Body Harvest (USA).z64";
                RenderDetailInfo();
                UpdateLayout();
                Assert(string.Equals(InfoYouBringStatusText.Text, "READY", StringComparison.Ordinal),
                    $"Expected YOU BRING status READY for matched ROM, got '{InfoYouBringStatusText.Text}'");
                Assert(InfoYouBringDetailText.Text?.Contains("Body Harvest (USA).z64", StringComparison.Ordinal) ?? false,
                    $"Expected matched filename in READY detail text, got '{InfoYouBringDetailText.Text}'");
                Assert(InfoYouBringActionsPanel.IsVisible && !InfoYouBringRescanBtn.IsVisible && InfoYouBringOpenRomsBtn.IsVisible,
                    "READY state must hide Rescan and keep Open ROMs Folder visible");

                // 3) Native PC port -> NONE NEEDED
                _selectedGame.Platform = "pc";
                _selectedGame.RomFileName = null;
                _selectedGame.ResolvedRomPath = null;
                if (_selectedGame.Manifest is not null) _selectedGame.Manifest.RomFileName = null;
                RenderDetailInfo();
                UpdateLayout();
                Assert(string.Equals(InfoYouBringStatusText.Text, "NONE NEEDED", StringComparison.Ordinal),
                    $"Expected YOU BRING status NONE NEEDED for native PC port, got '{InfoYouBringStatusText.Text}'");
                Assert(!InfoYouBringActionsPanel.IsVisible,
                    "NONE NEEDED state must hide ROM folder action buttons");

                Console.WriteLine("[self-test] Detail Info YOU BRING states (NEEDED / READY / NONE NEEDED) (OK)");
            }
            finally
            {
                _selectedGame.Platform = origGamePlatform;
                _selectedGame.RomFileName = origGameRomFileName;
                _selectedGame.ResolvedRomPath = origGameResolvedRomPath;
                if (_selectedGame.Manifest is not null) _selectedGame.Manifest.RomFileName = origManifestRomFileName;
                RenderDetailInfo();
                UpdateLayout();
            }

            CatalogGameItem? selftestCat = FindCatalogMatch(_selectedGame!);
            Assert(selftestCat is not null, "selftest_game_02 catalog item must exist");
            string origCatVer = selftestCat!.PortVersion;

            // Update-available state
            Assert(UpdateGameBtn.IsVisible
                && (UpdateGameBtn.Content?.ToString()?.StartsWith("Update to ", StringComparison.Ordinal) ?? false)
                && (DetailVersionText.Text?.Contains("available", StringComparison.Ordinal) ?? false),
                $"Higher catalog version must update Detail header: visible={UpdateGameBtn.IsVisible}, btn='{UpdateGameBtn.Content}', verText='{DetailVersionText.Text}'");
            Point updPos = UpdateGameBtn.TranslatePoint(new Point(0, 0), this)
                ?? throw new InvalidOperationException("No UpdateGameBtn transform");
            Point playPos = PlayPrimaryBtn.TranslatePoint(new Point(0, 0), this)
                ?? throw new InvalidOperationException("No PlayPrimaryBtn transform");
            Assert(updPos.X < playPos.X && playPos.X > width * 0.5,
                $"UpdateGameBtn must sit left of lower-right PlayPrimaryBtn: updX={updPos.X:F1}, playX={playPos.X:F1}, winW={width}");

            // Up-to-date state -> UpdateGameBtn stays visible as "Check for Updates"
            selftestCat.PortVersion = GetEffectivePortVersion(_selectedGame!);
            RenderDetailHeader(_selectedGame!);
            UpdateLayout();
            Assert(UpdateGameBtn.IsVisible && Equals(UpdateGameBtn.Content?.ToString(), "Check for Updates"),
                $"UpdateGameBtn must remain visible with 'Check for Updates' when up-to-date, got visible={UpdateGameBtn.IsVisible} content='{UpdateGameBtn.Content}'");
            Assert(!(DetailVersionText.Text?.Contains("available", StringComparison.OrdinalIgnoreCase) ?? false),
                $"DetailVersionText must not show 'available' when up-to-date, got '{DetailVersionText.Text}'");

            ShowNoUpdatesPopup("No Updates Available", "Test Game is already up to date (v1.0.0).");
            UpdateLayout();
            Assert(UpdateCompleteOverlay.IsVisible, "No Updates popup must be visible after manual check");
            Assert(string.Equals(UpdateCompleteBadgeText.Text, "UP TO DATE", StringComparison.Ordinal),
                $"No Updates popup badge must be 'UP TO DATE', got '{UpdateCompleteBadgeText.Text}'");
            Assert(string.Equals(UpdateCompleteTitleText.Text, "No Updates Available", StringComparison.Ordinal),
                $"No Updates popup title mismatch, got '{UpdateCompleteTitleText.Text}'");
            Assert(string.Equals(UpdateCompleteOkBtn.Content?.ToString(), "Okay", StringComparison.Ordinal),
                $"No Updates popup button must be 'Okay', got '{UpdateCompleteOkBtn.Content}'");
            UpdateCompleteOkBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();
            Assert(!UpdateCompleteOverlay.IsVisible, "No Updates popup must close when 'Okay' is clicked");

            selftestCat.PortVersion = origCatVer;
            RenderDetailHeader(_selectedGame!);
            UpdateLayout();

            UniversalBackBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();
            Assert(_activePage == PageCatalog, $"Back from Detail must return to PageCatalog, got {_activePage}");
            Assert(DownloadsSection.IsVisible && !LibrarySection.IsVisible, "Catalog must be visible after Back from Catalog->Detail");
            Assert(Math.Abs(BrowseScrollViewer.Offset.Y - appliedScroll) < 1.0,
                $"Catalog scroll not restored after Back: got {BrowseScrollViewer.Offset.Y}, expected {appliedScroll}");
            Console.WriteLine($"[self-test] Catalog->Detail->Back navigation + scroll restoration ({appliedScroll:F0}px) (OK)");

            // 4. Developer-gated Link Catalog, Wireless vs Wired (USB-to-Ethernet) modes, settings preservation & catalog purge
            string savedPairedPeer = _storage.Settings.PairedBuildPeerId;
            string savedConnMode = _storage.Settings.DeveloperConnectionMode;
            bool savedWiredEnabled = _storage.Settings.WiredLinkEnabled;
            bool savedPromptHandled = _storage.Settings.SteamShortcutPromptHandled;
            bool savedDevMode = _storage.Settings.DeveloperMode;
            try
            {
                _catalog.Clear();
                _storage.Settings.PairedBuildPeerId = "";
                _storage.Settings.DeveloperConnectionMode = "wireless";
                _storage.Settings.WiredLinkEnabled = false;
                _catalogNeedsLink = true;
                _loadingUi = true;
                DevModeToggle.IsChecked = false;
                _loadingUi = false;
                _storage.Settings.DeveloperMode = false;
                UpdateDevModeUi();
                SwitchPage(PageCatalog);
                RenderDownloadsCards();
                UpdateLayout();

                Assert(DownloadsEmptyState.IsVisible, "DownloadsEmptyState must be visible when catalog is empty");
                Assert(!LinkCatalogNowBtn.IsVisible, "LinkCatalogNowBtn must remain hidden on blank Catalog when Developer Mode is OFF");
                Assert(!EnableWiredCatalogBtn.IsVisible, "EnableWiredCatalogBtn must remain hidden on blank Catalog when Developer Mode is OFF");
                Assert(!OpenDevModeCatalogBtn.IsVisible, "OpenDevModeCatalogBtn must remain hidden when Developer Mode is OFF");

                SwitchPage(PageSettings);
                UpdateLayout();
                SelectSettingsSection(SettingsSecUpdates);
                UpdateLayout();

                Assert(!DevModeOptionsPanel.IsVisible, "DevModeOptionsPanel (and gated Connection controls) must stay hidden when Developer Mode is OFF");

                // Ensure incoming LAN catalog pushes do not replace the default catalog while Developer Mode is OFF
                int countBeforePush = _catalog.Count;
                HandleCatalogPushed(new CatalogPushEnvelope
                {
                    SourceAlias = "TestBuild",
                    SourceHost = "127.0.0.1",
                    SourcePort = 53319,
                    Items = [new CatalogGameItem { GameId = "n64-push-guard", Title = "Push Guard", DisplayTitle = "Push Guard", Platform = "n64" }]
                });
                Assert(_catalog.Count == countBeforePush, "HandleCatalogPushed must not overwrite catalog while Developer Mode is OFF");
                Assert(TocGeneralBtn.IsVisible && GeneralSection.IsVisible, "Settings General TOC & section must be visible");
                Assert(RomsFolderRow.IsVisible && OpenRomsFolderBtn.IsVisible && ScanRomsFolderBtn.IsVisible && RomsFolderStatusText.IsVisible,
                    "ROMs Folder row and Open ROMs Folder / Rescan controls must be visible in General settings");
                Assert(SendAllSavesRow.IsVisible && SendAllSavesBtn.IsVisible && SendAllSavesStatusText.IsVisible,
                    "Send All Save Files row and button must be visible in General settings");
                if (StoragePathsText.Parent?.Parent is StackPanel generalInnerStack)
                {
                    int idxStorage = generalInnerStack.Children.IndexOf((Control)StoragePathsText.Parent);
                    int idxRomsRow = generalInnerStack.Children.IndexOf(RomsFolderRow);
                    int idxSteamRow = generalInnerStack.Children.IndexOf(LinuxDesktopRegPanel);
                    Assert(idxStorage >= 0 && idxRomsRow > idxStorage && idxSteamRow > idxRomsRow,
                        $"ROMs Folder row must appear between Golem Storage and Steam App Shortcut (got {idxStorage}, {idxRomsRow}, {idxSteamRow})");
                }
                Assert(TocScrapingBtn.IsVisible && ScrapingSection.IsVisible, "Settings Scraping TOC & section must be visible");
                Assert(CheckProtonUpdateBtn.IsVisible, "Proton Updates Check for Latest button must be visible");
                Assert(!AppUpdateVersionText.Text!.Contains("build ", StringComparison.OrdinalIgnoreCase),
                    $"AppUpdateVersionText must not contain build numbers, got '{AppUpdateVersionText.Text}'");
                int idxUpdates = SettingsContentStack.Children.IndexOf(UpdatesSection);
                int idxGeneral = SettingsContentStack.Children.IndexOf(GeneralSection);
                int idxScraping = SettingsContentStack.Children.IndexOf(ScrapingSection);
                int idxDev = SettingsContentStack.Children.IndexOf(DeveloperSection);
                Assert(idxUpdates >= 0 && idxGeneral == idxUpdates + 1 && idxScraping == idxGeneral + 1 && idxDev == idxScraping + 1,
                    $"Settings stack must be strictly Updates -> General -> Scraping -> Developer (got {idxUpdates},{idxGeneral},{idxScraping},{idxDev})");
                Assert(ConnectionSection is StackPanel, "Developer ConnectionSection must be a flat StackPanel (no nested card bubble)");

                // Verify strict single-version Proton prune deletes old version and keeps latest only
                Directory.CreateDirectory(_storage.ProtonRuntimesDir);
                string fakeOldProton = Path.Combine(_storage.ProtonRuntimesDir, "GE-Proton9-99-selftest");
                string fakeNewProton = Path.Combine(_storage.ProtonRuntimesDir, "GE-Proton10-99-selftest");
                Directory.CreateDirectory(fakeOldProton);
                Directory.CreateDirectory(fakeNewProton);
                File.WriteAllText(Path.Combine(fakeOldProton, "proton"), "#!/bin/sh\n");
                File.WriteAllText(Path.Combine(fakeNewProton, "proton"), "#!/bin/sh\n");
                try
                {
                    int pruned = ProtonManagerService.PruneOlderManagedRuntimes(_storage, "GE-Proton10-99-selftest");
                    Assert(pruned >= 1 && !Directory.Exists(fakeOldProton) && Directory.Exists(fakeNewProton),
                        $"PruneOlderManagedRuntimes must delete older GE-Proton9-99-selftest and keep only GE-Proton10-99-selftest (pruned={pruned})");
                    Assert(string.Equals(ProtonManagerService.GetInstalledManagedTag(_storage), "GE-Proton10-99-selftest", StringComparison.Ordinal),
                        "GetInstalledManagedTag must return the locked-in single runtime");
                }
                finally
                {
                    try { if (Directory.Exists(fakeOldProton)) Directory.Delete(fakeOldProton, true); } catch { }
                    try { if (Directory.Exists(fakeNewProton)) Directory.Delete(fakeNewProton, true); } catch { }
                }

                if (!string.IsNullOrWhiteSpace(previewBasePath))
                {
                    string devOffPng = Path.GetFullPath(previewBasePath + "_settings_dev_off.png");
                    Directory.CreateDirectory(Path.GetDirectoryName(devOffPng)!);
                    using var rtbOff = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
                    rtbOff.Render(this);
                    rtbOff.Save(devOffPng);
                }

                // Developer Mode ON — Wireless mode
                _loadingUi = true;
                DevModeToggle.IsChecked = true;
                _loadingUi = false;
                _storage.Settings.DeveloperMode = true;
                _storage.Settings.DeveloperConnectionMode = "wireless";
                UpdateDevModeUi();
                SwitchPage(PageCatalog);
                RenderDownloadsCards();
                UpdateLayout();

                Assert(DownloadsEmptyState.IsVisible && Equals(DownloadsEmptyTitleText.Text, "Link Your Catalog"),
                    $"Expected 'Link Your Catalog' when Dev Mode ON, got '{DownloadsEmptyTitleText.Text}'");
                Assert(LinkCatalogNowBtn.IsVisible && Equals(LinkCatalogNowBtn.Content?.ToString(), "Wireless"),
                    $"Expected visible 'Wireless' button when Dev Mode ON, got IsVisible={LinkCatalogNowBtn.IsVisible}, Content={LinkCatalogNowBtn.Content}");
                Assert(EnableWiredCatalogBtn.IsVisible,
                    "Expected visible 'Wired (USB-to-Ethernet)' button on Link Your Catalog empty state");

                if (!string.IsNullOrWhiteSpace(previewBasePath))
                {
                    string linkPng = Path.GetFullPath(previewBasePath + "_link_catalog.png");
                    Directory.CreateDirectory(Path.GetDirectoryName(linkPng)!);
                    using var rtbLink = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
                    rtbLink.Render(this);
                    rtbLink.Save(linkPng);
                }

                SwitchPage(PageSettings);
                UpdateDevModeUi();
                UpdateLayout();
                SelectSettingsSection(SettingsSecDeveloper);
                UpdateLayout();

                Assert(TocDeveloperBtn.IsVisible && DeveloperSection.IsVisible, "Settings Developer TOC & section must be visible");
                Assert(DevModeOptionsPanel.IsVisible && ConnectionSection.IsVisible, "DevModeOptionsPanel and ConnectionSection must be visible when Developer Mode is ON");
                Assert(DevModeWirelessBtn.IsVisible && DevModeWiredBtn.IsVisible, "Wireless and Wired mode buttons must be visible");
                Assert(DevWirelessPanel.IsVisible && !DevWiredPanel.IsVisible, "Wireless mode must show DevWirelessPanel and hide DevWiredPanel");
                Assert(UsbSudoPasswordOverlay is not null && !UsbSudoPasswordOverlay.IsVisible, "UsbSudoPasswordOverlay must exist and start hidden");

                if (!string.IsNullOrWhiteSpace(previewBasePath))
                {
                    string wirelessPng = Path.GetFullPath(previewBasePath + "_settings_dev_wireless.png");
                    Directory.CreateDirectory(Path.GetDirectoryName(wirelessPng)!);
                    using var rtbWireless = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
                    rtbWireless.Render(this);
                    rtbWireless.Save(wirelessPng);
                }

                // Verify Primary vs Secondary device designation gating auto save sync
                _storage.Settings.PairedBuildPeerId = "selftest_build_primary";
                _storage.Settings.DeveloperConnectionMode = "wireless";
                HandleCatalogPushed(new CatalogPushEnvelope
                {
                    SourceAlias = "TestBuild",
                    SourceHost = "127.0.0.1",
                    SourcePort = 53319,
                    IsPrimaryDevice = true,
                    Items = []
                });
                Assert(IsPrimaryHandheld, "IsPrimaryHandheld must be true when active Kiln PC designates this device as Primary");
                HandleCatalogPushed(new CatalogPushEnvelope
                {
                    SourceAlias = "TestBuild",
                    SourceHost = "127.0.0.1",
                    SourcePort = 53319,
                    IsPrimaryDevice = false,
                    Items = []
                });
                Assert(!IsPrimaryHandheld, "IsPrimaryHandheld must be false when device is not designated as Primary");
                _storage.Settings.PairedBuildPeerId = "";

                // Developer Mode ON — Switch to Wired (USB-to-Ethernet) mode
                OnSelectWiredModeClicked(DevModeWiredBtn, new RoutedEventArgs());
                UpdateLayout();
                Assert(DevWiredPanel.IsVisible && !DevWirelessPanel.IsVisible, "Wired mode must show DevWiredPanel and hide DevWirelessPanel");
                Assert(EnableWiredSettingsBtn.IsVisible && !WiredEnabledBadge.IsVisible && !ReapplyWiredSettingsBtn.IsVisible && !DisableWiredSettingsBtn.IsVisible,
                    "Wired panel must show Enable USB-to-Ethernet before enabling");

                WiredLinkSetupService.RunSelfTest();
                ApplyWiredLinkEnabled("Self-test USB-to-Ethernet enabled.", showPopup: false, triggerDiscovery: false);
                UpdateLayout();
                Assert(WiredEnabledBadge.IsVisible && !EnableWiredSettingsBtn.IsVisible && ReapplyWiredSettingsBtn.IsVisible && DisableWiredSettingsBtn.IsVisible,
                    "Wired panel must show ENABLED badge, Activate USB Link, and Turn Off USB Mode after enabling");

                if (!string.IsNullOrWhiteSpace(previewBasePath))
                {
                    string wiredPng = Path.GetFullPath(previewBasePath + "_settings_dev_wired.png");
                    Directory.CreateDirectory(Path.GetDirectoryName(wiredPng)!);
                    using var rtbWired = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
                    rtbWired.Render(this);
                    rtbWired.Save(wiredPng);
                }

                // Settings persistence & catalog purge when turning Developer Mode OFF
                _storage.Settings.PairedBuildPeerId = "selftest_peer_id";
                _storage.Settings.DeveloperConnectionMode = "wired";
                _storage.Settings.WiredLinkEnabled = true;
                _catalog = synthCatalog.ToList();
                int gamesCountBeforeOff = _games.Count;
                _loadingUi = true;
                DevModeToggle.IsChecked = false;
                _loadingUi = false;
                OnDevModeToggled(DevModeToggle, new RoutedEventArgs());
                UpdateLayout();

                Assert(_catalog.Count == 0, $"Turning Developer Mode OFF must purge all non-default catalog options immediately (got {_catalog.Count})");
                Assert(_games.Count == gamesCountBeforeOff && gamesCountBeforeOff > 0, "Installed games in My Library must remain untouched when Developer Mode is turned OFF");
                Assert(string.Equals(_storage.Settings.DeveloperConnectionMode, "wired", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(_storage.Settings.PairedBuildPeerId, "selftest_peer_id", StringComparison.Ordinal)
                    && _storage.Settings.WiredLinkEnabled,
                    "Turning Developer Mode OFF must preserve saved Wireless and Wired settings");

                // Verify 2:3 inner poster aspect ratio and rounded top clipping on card metrics & rendered cards
                var (_, metricCardW, metricPosterH, _, _) = ComputeResponsiveCardMetrics(1280);
                double innerPosterRatio = (metricCardW - CardBorderHorizontalPx) / metricPosterH;
                Assert(Math.Abs(innerPosterRatio - (2.0 / 3.0)) < 0.015,
                    $"Inner poster ratio must match 2:3 (got {innerPosterRatio:0.0000} from {metricCardW - CardBorderHorizontalPx}x{metricPosterH})");
                foreach (Control cardChild in LibraryCardsWrap.Children.Concat(DownloadsCardsWrap.Children))
                {
                    if (cardChild is ContentControl { Content: StackPanel cardStack }
                        && cardStack.Children.Count > 0
                        && cardStack.Children[0] is Border pb)
                    {
                        Assert(cardStack.Children.Count == 1,
                            $"Pure cover-art cards must have no title/version/console footer under cover (children={cardStack.Children.Count})");
                        Assert(pb.ClipToBounds
                            && pb.CornerRadius.TopLeft >= 8.0
                            && pb.CornerRadius.TopRight >= 8.0
                            && pb.CornerRadius.BottomLeft >= 8.0
                            && pb.CornerRadius.BottomRight >= 8.0,
                            $"Card posterBox must clip cleanly with 4 rounded corners >= 8px (got {pb.CornerRadius}, ClipToBounds={pb.ClipToBounds})");
                    }
                }

                // MergeCatalogItems deduplication between GitHub org repo and LAN build item
                var ghDupTest = new List<CatalogGameItem>
                {
                    new()
                    {
                        GameId = "ps2-evergrace",
                        GameKey = "evergrace",
                        Title = "Evergrace",
                        DisplayTitle = "Evergrace",
                        Platform = "ps2",
                        PortVersion = "Repo",
                        SourceKind = "GitHub",
                        Metadata = new GameMetadataPayload
                        {
                            DisplayTitle = "Evergrace",
                            LibretroName = "Evergrace (USA)",
                            SteamGridDbGameId = 99999,
                            CoverUrl = "https://example.invalid/evergrace-2x3.jpg"
                        }
                    }
                };
                var lanDupTest = new List<CatalogGameItem>
                {
                    new()
                    {
                        GameId = "evergrace",
                        GameKey = "evergrace",
                        Title = "Evergrace",
                        DisplayTitle = "Evergrace",
                        Platform = "ps2",
                        PortVersion = "1.0.0",
                        SourceKind = "LAN",
                        Metadata = new GameMetadataPayload
                        {
                            DisplayTitle = "Evergrace",
                            Summary = "LAN summary"
                        }
                    }
                };
                List<CatalogGameItem> deduped = MergeCatalogItems(ghDupTest, lanDupTest);
                Assert(deduped.Count == 1 && string.Equals(deduped[0].SourceKind, "LAN", StringComparison.OrdinalIgnoreCase),
                    $"MergeCatalogItems must deduplicate GitHub + LAN entries for same game into 1 item (got {deduped.Count})");
                Assert(string.Equals(deduped[0].Metadata?.Summary, "LAN summary", StringComparison.Ordinal)
                    && string.Equals(deduped[0].Metadata?.CoverUrl, "https://example.invalid/evergrace-2x3.jpg", StringComparison.Ordinal)
                    && deduped[0].Metadata?.SteamGridDbGameId == 99999
                    && string.Equals(deduped[0].Metadata?.LibretroName, "Evergrace (USA)", StringComparison.Ordinal),
                    "MergeCatalogItems must preserve GitHub cover metadata fields when merging with LAN metadata");

                // Verify GitHub org catalog exclusion & parsing (strictly Golem-and-Kiln + *-golem)
                Assert(GitHubCatalogService.IsExcludedRepo("FarCry-Sheesh-Mod")
                    && GitHubCatalogService.IsExcludedRepo("farcry-sheesh-mod")
                    && GitHubCatalogService.IsExcludedRepo(".github")
                    && GitHubCatalogService.IsExcludedRepo("golem")
                    && GitHubCatalogService.IsExcludedRepo("kiln")
                    && GitHubCatalogService.IsExcludedRepo("KILN")
                    && GitHubCatalogService.IsExcludedRepo("random-util"),
                    "GitHubCatalogService must exclude farcry-sheesh-mod, .github, golem, kiln, and non-golem repos");
                Assert(!GitHubCatalogService.IsExcludedRepo("evergrace-golem")
                    && !GitHubCatalogService.IsExcludedRepo("midgard98-golem"),
                    "GitHubCatalogService must include -golem game repos");
                Assert(!GitHubCatalogService.IsGolemGameRepo("evergrace-golem", "sheeshfr/evergrace-golem", "sheeshfr")
                    && !GitHubCatalogService.IsGolemGameRepo("foo-golem", "sheeshfr-utilities/foo-golem", "sheeshfr-utilities")
                    && GitHubCatalogService.IsGolemGameRepo("evergrace-golem", "Golem-and-Kiln/evergrace-golem", "Golem-and-Kiln"),
                    "GitHubCatalogService.IsGolemGameRepo must strictly require Golem-and-Kiln org");

                // Verify legacy sheeshfr-mods PlaySettings auto-migration preserves zero-breakage upgrades
                string migrateTempDir = Path.Combine(Path.GetTempPath(), $"golem_migrate_test_{Guid.NewGuid():N}");
                Directory.CreateDirectory(migrateTempDir);
                try
                {
                    File.WriteAllText(Path.Combine(migrateTempDir, "play_settings.json"),
                        "{\"UpdateGitHubRepo\":\"sheeshfr-mods/golem\",\"UpdateReleaseTag\":\"golem-play-v0.1.0-beta\",\"CatalogGitHubOrg\":\"sheeshfr-mods\"}");
                    var migratedStorage = new HandheldStorageManager(migrateTempDir);
                    Assert(string.Equals(migratedStorage.Settings.UpdateGitHubRepo, "Golem-and-Kiln/golem", StringComparison.Ordinal)
                        && string.Equals(migratedStorage.Settings.UpdateReleaseTag, "golem-v0.1.0-beta", StringComparison.Ordinal)
                        && string.Equals(migratedStorage.Settings.CatalogGitHubOrg, "Golem-and-Kiln", StringComparison.Ordinal),
                        "HandheldStorageManager must auto-migrate legacy sheeshfr-mods settings to Golem-and-Kiln");
                }
                finally
                {
                    try { Directory.Delete(migrateTempDir, recursive: true); } catch { }
                }

                const string sampleOrgJson = "["
                    + "{\"name\":\"FarCry-Sheesh-Mod\",\"full_name\":\"Golem-and-Kiln/FarCry-Sheesh-Mod\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"mod\"},"
                    + "{\"name\":\".github\",\"full_name\":\"Golem-and-Kiln/.github\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"\"},"
                    + "{\"name\":\"golem\",\"full_name\":\"Golem-and-Kiln/golem\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"frontend\"},"
                    + "{\"name\":\"kiln\",\"full_name\":\"Golem-and-Kiln/kiln\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"workbench\"},"
                    + "{\"name\":\"random-util\",\"full_name\":\"Golem-and-Kiln/random-util\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"utility\"},"
                    + "{\"name\":\"other-user-golem\",\"full_name\":\"sheeshfr/other-user-golem\",\"owner\":{\"login\":\"sheeshfr\"},\"private\":false,\"archived\":false,\"description\":\"Not Golem-and-Kiln\"},"
                    + "{\"name\":\"other-org-golem\",\"full_name\":\"sheeshfr-utilities/other-org-golem\",\"owner\":{\"login\":\"sheeshfr-utilities\"},\"private\":false,\"archived\":false,\"description\":\"Not Golem-and-Kiln\"},"
                    + "{\"name\":\"evergrace-golem\",\"full_name\":\"Golem-and-Kiln/evergrace-golem\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"Evergrace\"},"
                    + "{\"name\":\"jfg64-golem\",\"full_name\":\"Golem-and-Kiln/jfg64-golem\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"JFG\"},"
                    + "{\"name\":\"twine64-golem\",\"full_name\":\"Golem-and-Kiln/twine64-golem\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"TWINE\"},"
                    + "{\"name\":\"armorines64-golem\",\"full_name\":\"Golem-and-Kiln/armorines64-golem\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"Armorines\"},"
                    + "{\"name\":\"bodyharvest64-golem\",\"full_name\":\"Golem-and-Kiln/bodyharvest64-golem\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"Body Harvest\"},"
                    + "{\"name\":\"cvlod64-golem\",\"full_name\":\"Golem-and-Kiln/cvlod64-golem\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"CVLoD\"},"
                    + "{\"name\":\"kabus22-golem\",\"full_name\":\"Golem-and-Kiln/kabus22-golem\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"Kabus 22\"},"
                    + "{\"name\":\"mrfhps2-golem\",\"full_name\":\"Golem-and-Kiln/mrfhps2-golem\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"Michigan\"},"
                    + "{\"name\":\"midgard98-golem\",\"full_name\":\"Golem-and-Kiln/midgard98-golem\",\"owner\":{\"login\":\"Golem-and-Kiln\"},\"private\":false,\"archived\":false,\"description\":\"Midgard\"}"
                    + "]";
                List<CatalogGameItem> parsedOrg = GitHubCatalogService.ParseOrgReposJson(sampleOrgJson);
                Assert(parsedOrg.Count == 9 && parsedOrg.All(i => i.GitHubRepoFullName!.StartsWith("Golem-and-Kiln/", StringComparison.OrdinalIgnoreCase)),
                    $"Expected 9 Golem-and-Kiln -golem repos after filtering, got {parsedOrg.Count}");

                // Verify BoxArtScraperService dimension parsing, 2:3 aspect scoring, and Lutris/IGDB matching
                byte[] synthPng = new byte[24];
                synthPng[0] = 0x89; synthPng[1] = (byte)'P'; synthPng[2] = (byte)'N'; synthPng[3] = (byte)'G';
                synthPng[4] = 0x0D; synthPng[5] = 0x0A; synthPng[6] = 0x1A; synthPng[7] = 0x0A;
                synthPng[18] = 0x02; synthPng[19] = 0x58; // width = 600
                synthPng[22] = 0x03; synthPng[23] = 0x84; // height = 900
                Assert(BoxArtScraperService.TryReadImageDimensions(synthPng, out int pngW, out int pngH) && pngW == 600 && pngH == 900,
                    $"TryReadImageDimensions failed on synthetic 600x900 PNG (got {pngW}x{pngH})");
                Assert(BoxArtScraperService.ScoreCoverCandidate(600, 900) > BoxArtScraperService.ScoreCoverCandidate(512, 512)
                    && BoxArtScraperService.ScoreCoverCandidate(528, 704) > BoxArtScraperService.ScoreCoverCandidate(512, 357)
                    && BoxArtScraperService.ScoreCoverCandidate(528, 704) > BoxArtScraperService.ScoreCoverCandidate(512, 512),
                    "BoxArtScraperService.ScoreCoverCandidate must strictly prefer ~2:3 vertical posters over square/landscape");

                const string sampleLutrisJson = "{\"results\":["
                    + "{\"name\":\"Dead by Daylight: Silent Hill Edition\",\"year\":null,\"platforms\":[],\"coverart\":\"https://lutris.net/media/igdb/cover_big/co44qp.jpg\"},"
                    + "{\"name\":\"Silent Hill\",\"year\":1999,\"platforms\":[{\"name\":\"Sony PlayStation\"}],\"coverart\":\"https://lutris.net/media/igdb/cover_big/co2vye.jpg\"}"
                    + "]}";
                string? pickedLutrisUrl = BoxArtScraperService.PickBestLutrisCoverUrl(sampleLutrisJson, "Silent Hill", "ps1", "1999");
                Assert(string.Equals(pickedLutrisUrl, "https://images.igdb.com/igdb/image/upload/t_cover_big_2x/co2vye.jpg", StringComparison.Ordinal),
                    $"PickBestLutrisCoverUrl must pick Silent Hill (1999, PS1) and upgrade to IGDB 2x, got '{pickedLutrisUrl}'");

                // Verify golem_catalog.json hydration & keyless Libretro URL generation
                var hydratedItem = parsedOrg.First(i => string.Equals(i.GameKey, "jet-force-gemini-u", StringComparison.OrdinalIgnoreCase));
                GitHubCatalogService.ApplyCatalogManifest(hydratedItem, new CatalogMetadataManifest
                {
                    GameId = "n64-jet-force-gemini-u",
                    GameKey = "jet-force-gemini-u",
                    DisplayTitle = "Jet Force Gemini",
                    Platform = "n64",
                    LibretroSystem = "Nintendo_-_Nintendo_64",
                    LibretroName = "Jet Force Gemini (USA)",
                    SteamGridDbGameId = 12854
                });
                Assert(hydratedItem.Metadata?.SteamGridDbGameId == 12854
                    && string.Equals(hydratedItem.Metadata?.LibretroName, "Jet Force Gemini (USA)", StringComparison.Ordinal),
                    "CatalogMetadataManifest must hydrate LibretroName and SteamGridDbGameId cleanly");
                string expectedJfgUrl = "https://raw.githubusercontent.com/libretro-thumbnails/Nintendo_-_Nintendo_64/master/Named_Boxarts/Jet%20Force%20Gemini%20%28USA%29.png";
                Assert(string.Equals(
                    BoxArtScraperService.BuildLibretroBoxartUrl(hydratedItem.Metadata!.LibretroSystem!, hydratedItem.Metadata!.LibretroName!),
                    expectedJfgUrl,
                    StringComparison.Ordinal),
                    "Libretro boxart URL builder must produce exact deterministic URL");

                // Read-only ROM appraisal self-test: drop a random-named byte-swapped .v64 (NO7E) and a PS2 ISO directly in ROMs/
                Directory.CreateDirectory(_storage.RomsDir);
                string synthN64Rom = Path.Combine(_storage.RomsDir, "my_random_bond.v64");
                string synthPs2Iso = Path.Combine(_storage.RomsDir, "Evergrace (USA).iso");
                int romDirEntriesBefore = Directory.GetFileSystemEntries(_storage.RomsDir).Length;
                try
                {
                    byte[] z64Hdr = new byte[64];
                    z64Hdr[0] = 0x80; z64Hdr[1] = 0x37; z64Hdr[2] = 0x12; z64Hdr[3] = 0x40;
                    System.Text.Encoding.ASCII.GetBytes("NO7E").CopyTo(z64Hdr, 0x3B);
                    byte[] v64Hdr = new byte[64];
                    for (int i = 0; i < 64; i += 2)
                    {
                        v64Hdr[i] = z64Hdr[i + 1];
                        v64Hdr[i + 1] = z64Hdr[i];
                    }
                    File.WriteAllBytes(synthN64Rom, v64Hdr);
                    File.WriteAllBytes(synthPs2Iso, new byte[128]);

                    var appraisalCandidates = new List<RomProjectCandidate>
                    {
                        new() { GameId = "n64-007-the-world-is-not-enough", GameKey = "007-the-world-is-not-enough", Title = "007: The World Is Not Enough", DisplayTitle = "007: The World Is Not Enough", Platform = "n64" },
                        new() { GameId = "ps2-evergrace", GameKey = "evergrace", Title = "Evergrace", DisplayTitle = "Evergrace", Platform = "ps2" }
                    };
                    var (_, pairedMap) = RomAppraisalService.PairProjectsWithRoms(_storage.RomsDir, appraisalCandidates);
                    Assert(pairedMap.TryGetValue("n64-007-the-world-is-not-enough", out var n64Pair)
                        && string.Equals(Path.GetFileName(n64Pair.Rom.FullPath), "my_random_bond.v64", StringComparison.OrdinalIgnoreCase)
                        && n64Pair.MatchReason.Contains("NO7E", StringComparison.OrdinalIgnoreCase),
                        $"Expected my_random_bond.v64 to pair with n64-007-the-world-is-not-enough via NO7E header, got '{n64Pair?.Rom.FileName}' ({n64Pair?.MatchReason})");
                    Assert(pairedMap.TryGetValue("ps2-evergrace", out var ps2Pair)
                        && string.Equals(Path.GetFileName(ps2Pair.Rom.FullPath), "Evergrace (USA).iso", StringComparison.OrdinalIgnoreCase),
                        $"Expected Evergrace (USA).iso to pair with ps2-evergrace, got '{ps2Pair?.Rom.FileName}'");

                    string? resolvedBond = _storage.ResolveRomPath(new ReleaseManifest
                    {
                        GameId = "n64-007-the-world-is-not-enough",
                        GameTitle = "007: The World Is Not Enough",
                        Platform = "n64"
                    });
                    Assert(string.Equals(resolvedBond, synthN64Rom, StringComparison.OrdinalIgnoreCase),
                        $"Expected ResolveRomPath to resolve dropped .v64 without copying, got '{resolvedBond}'");

                    int romDirEntriesAfter = Directory.GetFileSystemEntries(_storage.RomsDir).Length;
                    Assert(romDirEntriesAfter == romDirEntriesBefore + 2,
                        $"ROM appraisal must never dump or create extra files in ROMs/ (expected {romDirEntriesBefore + 2}, got {romDirEntriesAfter})");
                    Console.WriteLine("[self-test] Read-only ROM appraisal + N64 NO7E header & PS2 Evergrace auto-pairing (OK)");
                }
                finally
                {
                    try { if (File.Exists(synthN64Rom)) File.Delete(synthN64Rom); } catch { }
                    try { if (File.Exists(synthPs2Iso)) File.Delete(synthPs2Iso); } catch { }
                }

                Console.WriteLine("[self-test] Dev Wireless/Wired modes + catalog purge + settings persistence + deduplication (OK)");

                // 5. Green UPDATED banner smooth upward auto-dismiss + clean version-only text test
                ShowPostUpdateBanner();
                Assert(UpdateBanner.IsVisible && Equals(UpdateBannerBadgeText.Text, "UPDATED"), "Post-update banner must be visible with UPDATED pill");
                Assert(!UpdateBannerText.Text!.Contains("build ", StringComparison.OrdinalIgnoreCase),
                    $"UpdateBannerText must not contain build numbers, got '{UpdateBannerText.Text}'");
                UpdateCompleteOverlay.IsVisible = false;
                SchedulePostUpdateBannerAutoDismiss(120);
                var bannerFrame = new DispatcherFrame();
                var waitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(480) };
                waitTimer.Tick += (_, _) =>
                {
                    waitTimer.Stop();
                    bannerFrame.Continue = false;
                };
                waitTimer.Start();
                Dispatcher.UIThread.PushFrame(bannerFrame);
                Assert(!UpdateBanner.IsVisible, "Green UPDATED banner must auto-dismiss after delay + upward slide animation");
                Assert(Math.Abs(_updateBannerTranslate.Y) < 0.01 && double.IsPositiveInfinity(UpdateBannerHost.MaxHeight),
                    "Post-update banner transform/height must reset after hiding");

                UpdateBannerBadgeText.Text = "UPDATE AVAILABLE";
                ResetUpdateBannerAnimationState();
                UpdateBanner.IsVisible = true;
                SchedulePostUpdateBannerAutoDismiss(80);
                var stayFrame = new DispatcherFrame();
                var stayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
                stayTimer.Tick += (_, _) =>
                {
                    stayTimer.Stop();
                    stayFrame.Continue = false;
                };
                stayTimer.Start();
                Dispatcher.UIThread.PushFrame(stayFrame);
                Assert(UpdateBanner.IsVisible, "Non-UPDATED banner must not be auto-dismissed");
                CancelPostUpdateBannerAutoDismiss();
                UpdateBanner.IsVisible = false;
                Console.WriteLine("[self-test] Green UPDATED banner smooth slide-up auto-dismiss (OK)");

                // 6. Xbox & PlayStation glyph purity + Sony controller recognition tests
                Assert(GamepadInputService.IsPlayStationDevice("DualSense Wireless Controller", "054c"),
                    "DualSense (054c) must be recognized as PlayStation");
                Assert(!GamepadInputService.IsPlayStationDevice("Xbox 360 Controller", "045e"),
                    "Xbox 360 controller must remain Xbox glyph style");
                Assert(GamepadInputService.IsIgnoredLinuxGamepadName("DualSense Wireless Controller Motion Sensors"),
                    "Motion sensor sub-devices must be ignored");

                foreach (string noWordBinding in new[] { "A", "Start", "Back / View", "D-Pad Up", "Left Stick", "Left Stick Up", "Right Stick Right" })
                {
                    Control xboxGlyph = XboxGlyphBuilder.BuildControllerBadge(noWordBinding, ControllerGlyphStyle.Xbox);
                    Control psGlyph = XboxGlyphBuilder.BuildControllerBadge(noWordBinding, ControllerGlyphStyle.PlayStation);
                    Assert(xboxGlyph is not StackPanel, $"Xbox badge for '{noWordBinding}' must be pure glyph without text label");
                    Assert(psGlyph is not StackPanel, $"PlayStation badge for '{noWordBinding}' must be pure glyph without text label");
                }

                Control xboxClick = XboxGlyphBuilder.BuildControllerBadge("LS Click", ControllerGlyphStyle.Xbox);
                Control psClick = XboxGlyphBuilder.BuildControllerBadge("RS Click", ControllerGlyphStyle.PlayStation);
                Assert(xboxClick is StackPanel xsp && xsp.Children.Count == 2 && xsp.Children[1] is TextBlock xtb && xtb.Text == "Click",
                    "Xbox stick click must show circle glyph + 'Click'");
                Assert(psClick is StackPanel psp && psp.Children.Count == 2 && psp.Children[1] is TextBlock ptb && ptb.Text == "Click",
                    "PlayStation stick click must show L3/R3 circle glyph + 'Click'");
                Console.WriteLine("[self-test] Pure Xbox & PlayStation glyphs + Sony controller recognition (OK)");

                // 7. Universal Steam Deck (1024x640 logical) UI Scaling tests (800p + 1200p + native DPI + manual overrides)
                Assert(Math.Abs(ComputeUiScaleFactor("auto", 1280, 800, 1.0, 1280, 800, true) - 1.25) < 0.01,
                    "Steam Deck 1280x800 @ 1.0x OS scale must auto-scale to 1.25x (1024x640)");
                Assert(Math.Abs(ComputeUiScaleFactor("auto", 1920, 1200, 1.0, 1920, 1200, true) - 1.875) < 0.01,
                    "Legion Go S 1920x1200 @ 1.0x OS scale must auto-scale to 1.875x (1024x640)");
                Assert(Math.Abs(ComputeUiScaleFactor("auto", 1920, 1200, 1.875, 1024, 640, true) - 1.0) < 0.01,
                    "Auto scale must stay 1.0x when native DPI (1.875x) already matches Steam Deck target");
                Assert(Math.Abs(ComputeUiScaleFactor("auto", 1280, 800, 1.25, 1024, 640, true) - 1.0) < 0.01,
                    "Auto scale must stay 1.0x when native DPI (1.25x) already matches Steam Deck target");
                Assert(Math.Abs(ComputeUiScaleFactor("100", 1920, 1200, 1.0, 1920, 1200, true) - 1.0) < 0.01,
                    "Manual 100% UI scale override must return 1.0x");
                Assert(Math.Abs(ComputeUiScaleFactor("150", 1920, 1200, 1.0, 1920, 1200, true) - 1.50) < 0.01,
                    "Manual 150% UI scale override must return 1.50x");
                Console.WriteLine("[self-test] Universal Steam Deck UI scale (800p 1.25x / 1200p 1.875x / native DPI 1.0x / manual overrides) (OK)");

                // 8. Download confirmation modal + single-click Pause/Resume & Cancel UI controls
                var confirmCatItem = new CatalogGameItem
                {
                    GameId = "n64-confirm-test",
                    DisplayTitle = "Test Adventure",
                    Platform = "n64",
                    PortVersion = "0.1.0",
                    SourceKind = "GitHub",
                    GitHubRepoFullName = "Golem-and-Kiln/test-golem"
                };
                ShowDownloadConfirmModal(confirmCatItem);
                Assert(UpdatePromptOverlay.IsVisible && UpdatePromptBadgeText.Text == "CONFIRM DOWNLOAD",
                    "Clicking catalog download must open CONFIRM DOWNLOAD modal");
                Assert(UpdatePromptTitleText.Text!.Contains("Are you sure you want to download Test Adventure", StringComparison.Ordinal),
                    $"Confirm modal title must ask before downloading game, got '{UpdatePromptTitleText.Text}'");
                Assert(!UpdateBanner.IsVisible, "Confirm download modal must not show UPDATE AVAILABLE top banner");
                OnPromptCancelClicked(this, new RoutedEventArgs());
                Assert(!UpdatePromptOverlay.IsVisible && _pendingDownloadConfirmItem is null,
                    "Cancelling download confirmation modal must close modal cleanly");

                var testGate = new TransferPauseGate();
                _downloading = true;
                _activeDownloadPauseGate = testGate;
                ShowProgressOverlay("Downloading Test Adventure", "Downloading 40%...", 40, showDownloadControls: true);
                Assert(DownloadControlButtonsPanel.IsVisible && Equals(PauseDownloadBtn.Content, "Pause"),
                    "Download progress modal must show Pause and Cancel buttons");
                OnPauseDownloadClicked(this, new RoutedEventArgs());
                Assert(testGate.IsPaused && Equals(PauseDownloadBtn.Content, "Resume") && UpdateProgressBadgeText.Text == "PAUSED",
                    "Single click on Pause must pause gate and toggle button to Resume + PAUSED badge");
                OnPauseDownloadClicked(this, new RoutedEventArgs());
                Assert(!testGate.IsPaused && Equals(PauseDownloadBtn.Content, "Pause") && UpdateProgressBadgeText.Text == "UPDATING",
                    "Second click on Resume must resume gate and restore Pause + UPDATING badge");
                _downloading = false;
                ClearActiveDownloadState();
                HideProgressOverlay();
                Console.WriteLine("[self-test] Download confirmation prompt + single-click Pause/Resume/Cancel UI (OK)");

                // 9. Add Steam Shortcut button text, shortcuts.vdf binary round-trip, and first-run popup
                Assert(Equals(RegisterLinuxAppBtn.Content, "Add Steam Shortcut"),
                    $"Settings Steam button must be 'Add Steam Shortcut', got '{RegisterLinuxAppBtn.Content}'");

                string tempSteamRoot = Path.Combine(Path.GetTempPath(), $"golem_vdf_test_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempSteamRoot);
                try
                {
                    string vdfPath = Path.Combine(tempSteamRoot, "shortcuts.vdf");
                    string iconFile = Path.Combine(tempSteamRoot, "golem-play.png");
                    File.WriteAllBytes(iconFile, [0x89, 0x50, 0x4E, 0x47]);

                    // Create a realistic existing Non-Steam shortcut first to ensure we preserve existing games + tags
                    var initialOtherEntry = new SteamShortcutService.VdfMap();
                    initialOtherEntry.Set("appid", SteamShortcutService.VdfNode.FromInt32(unchecked((int)0x81234567u)));
                    initialOtherEntry.Set("AppName", SteamShortcutService.VdfNode.FromString("Existing Game"));
                    initialOtherEntry.Set("Exe", SteamShortcutService.VdfNode.FromString("\"/home/deck/existing.sh\""));
                    initialOtherEntry.Set("StartDir", SteamShortcutService.VdfNode.FromString("\"/home/deck\""));
                    var otherTags = new SteamShortcutService.VdfMap();
                    otherTags.Set("0", SteamShortcutService.VdfNode.FromString("favorite"));
                    initialOtherEntry.Set("tags", SteamShortcutService.VdfNode.FromMap(otherTags));
                    var initialShortcuts = new SteamShortcutService.VdfMap();
                    initialShortcuts.Set("0", SteamShortcutService.VdfNode.FromMap(initialOtherEntry));
                    var initialRoot = new SteamShortcutService.VdfMap();
                    initialRoot.Set("shortcuts", SteamShortcutService.VdfNode.FromMap(initialShortcuts));
                    File.WriteAllBytes(vdfPath, SteamShortcutService.SerializeVdfRoot(initialRoot));

                    var firstInsert = SteamShortcutService.UpsertShortcutInVdfFile(
                        vdfPath,
                        SteamShortcutService.ShortcutAppName,
                        "/home/deck/GolemPlayApp/launch_golem_play.sh",
                        "/home/deck/GolemPlayApp",
                        iconFile);
                    Assert(!firstInsert.AlreadyExisted && firstInsert.TotalShortcuts == 2 && (firstInsert.AppId & 0x80000000u) != 0,
                        $"Expected new shortcut insert at index 2 with valid high-bit appid, got existed={firstInsert.AlreadyExisted} count={firstInsert.TotalShortcuts}");

                    var secondInsert = SteamShortcutService.UpsertShortcutInVdfFile(
                        vdfPath,
                        SteamShortcutService.ShortcutAppName,
                        "/home/deck/GolemPlayApp/launch_golem_play.sh",
                        "/home/deck/GolemPlayApp",
                        iconFile);
                    Assert(secondInsert.AlreadyExisted && secondInsert.TotalShortcuts == 2 && secondInsert.AppId == firstInsert.AppId,
                        "Re-running UpsertShortcutInVdfFile must update in place without duplicating entries");

                    SteamShortcutService.VdfMap parsedBack = SteamShortcutService.ParseShortcutsFile(vdfPath);
                    Assert(parsedBack.TryGetMap("shortcuts", out var parsedMap) && parsedMap is not null && parsedMap.Count == 2,
                        "shortcuts.vdf round-trip must preserve 2 shortcut entries");
                    Assert(parsedMap!.TryGetMap("0", out var preservedEntry) && preservedEntry?.GetString("AppName") == "Existing Game"
                        && preservedEntry.TryGetMap("tags", out var preservedTags) && preservedTags?.GetString("0") == "favorite",
                        "Existing Non-Steam shortcut and its tags must remain intact");
                    Assert(parsedMap.TryGetMap("1", out var golemEntry) && golemEntry?.GetString("AppName") == "Golem"
                        && golemEntry.GetString("Exe") == "\"/home/deck/GolemPlayApp/launch_golem_play.sh\"",
                        "Inserted Golem shortcut must serialize AppName and quoted Exe cleanly");
                    string expectedGrid = Path.Combine(tempSteamRoot, "grid", $"{firstInsert.AppId}p.png");
                    Assert(File.Exists(expectedGrid), "Grid portrait artwork must be populated for Gaming Mode");
                }
                finally
                {
                    try { Directory.Delete(tempSteamRoot, recursive: true); } catch { }
                }

                _storage.Settings.SteamShortcutPromptHandled = false;
                ShowSteamShortcutFirstRunModal();
                Assert(UpdatePromptOverlay.IsVisible && UpdatePromptBadgeText.Text == "STEAM SHORTCUT",
                    "First-run Steam shortcut modal must open with STEAM SHORTCUT badge");
                Assert(Equals(UpdatePromptInstallBtn.Content, "Yes, Add Shortcut") && Equals(UpdatePromptCancelBtn.Content, "No"),
                    "First-run modal must show Yes/No buttons");
                Assert(UpdatePromptListText.Text!.Contains("Settings", StringComparison.OrdinalIgnoreCase),
                    "First-run modal must note that choosing No still allows adding from Settings");
                OnPromptCancelClicked(this, new RoutedEventArgs());
                Assert(!UpdatePromptOverlay.IsVisible && _storage.Settings.SteamShortcutPromptHandled,
                    "Declining first-run Steam shortcut prompt must dismiss modal and persist handled flag");
                Console.WriteLine("[self-test] Add Steam Shortcut button, binary shortcuts.vdf round-trip & first-run popup (OK)");

                // 10. Clean Catalog cards (no bottom Download pill) -> Detail Download flow, Play update Yes/No, prompt queue, & full stick/D-pad A/B navigation
                var unownedCatItem = new CatalogGameItem
                {
                    GameId = "n64-unowned-detail-test",
                    Title = "Unowned Catalog Port",
                    DisplayTitle = "Unowned Catalog Port",
                    Platform = "n64",
                    PortVersion = "2.1.0",
                    SourceKind = "GitHub",
                    GitHubRepoFullName = "Golem-and-Kiln/unowned-golem",
                    ReleaseDownloadApiUrl = "https://api.github.com/repos/Golem-and-Kiln/unowned-golem/releases/assets/1"
                };
                _catalog.Insert(0, unownedCatItem);
                SwitchPage(PageCatalog);
                RenderDownloadsCards();
                UpdateLayout();

                Button? unownedCardBtn = DownloadsCardsWrap.Children
                    .OfType<Button>()
                    .FirstOrDefault(b => string.Equals(b.Tag as string, unownedCatItem.GameId, StringComparison.OrdinalIgnoreCase));
                Assert(unownedCardBtn is not null, "Unowned catalog card must render in DownloadsCardsWrap");
                bool hasDownloadPill = unownedCardBtn!.GetVisualDescendants().OfType<TextBlock>()
                    .Any(tb => tb.Text is "Download" or "View & Update" or "In Library" or "No Release Yet");
                Assert(!hasDownloadPill, "Catalog cards must not display Download/action pill underneath covers");

                unownedCardBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                UpdateLayout();
                Assert(_activePage == PageDetail && ReferenceEquals(_selectedCatalogItem, unownedCatItem) && _selectedGame is null,
                    "Clicking unowned catalog card must open its Detail page instead of starting download");
                Assert(!UpdatePromptOverlay.IsVisible, "Opening catalog detail page must not pop download confirmation immediately");
                Assert(Equals(PlayPrimaryBtn.Content, "Download") && PlayPrimaryBtn.IsEnabled && !UpdateGameBtn.IsVisible,
                    "Catalog detail page must replace Play with Download and hide UpdateGameBtn");
                Assert(!DetailSavesPanel.IsVisible && !DetailControlsPanel.IsVisible,
                    "Unowned catalog detail page must hide Saves and Controls panels");

                HandleGamepadAction(GamepadNavAction.Confirm); // Press A on default PlayPrimaryBtn ("Download") or open prompt
                if (!UpdatePromptOverlay.IsVisible)
                {
                    PlayPrimaryBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                Assert(UpdatePromptOverlay.IsVisible && UpdatePromptBadgeText.Text == "CONFIRM DOWNLOAD",
                    "Clicking Download on catalog Detail page must ask confirmation for latest release");
                HandleGamepadAction(GamepadNavAction.Back); // B cancels modal
                Assert(!UpdatePromptOverlay.IsVisible, "Gamepad Back (B) must cancel active prompt modal");

                HandleGamepadAction(GamepadNavAction.Back); // B goes back from Detail -> Catalog
                UpdateLayout();
                Assert(_activePage == PageCatalog, $"Gamepad Back from catalog Detail must return to PageCatalog, got {_activePage}");
                HandleGamepadAction(GamepadNavAction.Back); // B on Catalog goes back to Library
                UpdateLayout();
                Assert(_activePage == PageLibrary, $"Gamepad Back from PageCatalog must return to PageLibrary, got {_activePage}");

                // Verify Play-time update prompt (Yes/No) + Modal Prompt Queue (no dual-popup flipping)
                var installedForPlayPrompt = _games.First();
                var updateForPlay = FindCatalogMatch(installedForPlayPrompt) ?? new CatalogGameItem
                {
                    GameId = installedForPlayPrompt.GameId,
                    DisplayTitle = installedForPlayPrompt.GameTitle,
                    Platform = installedForPlayPrompt.Platform,
                    PortVersion = "99.0.0"
                };
                string origPlayVer = updateForPlay.PortVersion;
                try
                {
                    updateForPlay.PortVersion = "99.0.0";
                    if (!_catalog.Contains(updateForPlay)) _catalog.Add(updateForPlay);
                    OpenGameDetail(installedForPlayPrompt);
                    UpdateLayout();

                    ShowPlayUpdatePromptModal(installedForPlayPrompt, updateForPlay, forceProton: false);
                    Assert(UpdatePromptOverlay.IsVisible && UpdatePromptBadgeText.Text == "GAME UPDATE AVAILABLE",
                        "Play with newer catalog version must open GAME UPDATE AVAILABLE prompt");
                    Assert(Equals(UpdatePromptInstallBtn.Content, "Yes, Download Update") && Equals(UpdatePromptCancelBtn.Content, "No, Play Now"),
                        "Play update prompt must show Yes/No choices");

                    // Queue a second modal while first is visible -> must NOT overwrite the active modal!
                    ShowDownloadConfirmModal(unownedCatItem);
                    Assert(UpdatePromptBadgeText.Text == "GAME UPDATE AVAILABLE" && _queuedPromptModals.Count == 1,
                        "Second concurrent popup must queue behind active modal instead of flipping/overwriting");

                    // Dismiss first via Gamepad Back only on non-launch modal cleanup: clear pending PlayUpdateFirst so self-test doesn't spawn external process
                    _pendingPlayUpdatePrompt = null;
                    OnPromptCancelClicked(this, new RoutedEventArgs());
                    Assert(UpdatePromptOverlay.IsVisible && UpdatePromptBadgeText.Text == "CONFIRM DOWNLOAD",
                        "Closing first queued popup must reveal the queued second popup cleanly");
                    OnPromptCancelClicked(this, new RoutedEventArgs());
                    Assert(!UpdatePromptOverlay.IsVisible && _queuedPromptModals.Count == 0,
                        "Closing second popup must leave prompt queue empty");

                    // Verify full stick/D-pad A/B controls inside Settings (ToggleSwitch + ComboBox cycle)
                    SwitchPage(PageSettings);
                    UpdateLayout();
                    int savedScaleIdx = UiScaleCombo.SelectedIndex;
                    bool savedAuto = AutoUpdateToggle.IsChecked == true;
                    try
                    {
                        SetGamepadFocus(AutoUpdateToggle, bringIntoView: true);
                        UpdateLayout();
                        HandleGamepadAction(GamepadNavAction.Confirm);
                        Assert(AutoUpdateToggle.IsChecked != savedAuto,
                            $"Gamepad A (Confirm) must toggle ToggleSwitch in Settings (vis={AutoUpdateToggle.IsEffectivelyVisible}, en={AutoUpdateToggle.IsEffectivelyEnabled}, foc={AutoUpdateToggle.Focusable}, w={AutoUpdateToggle.Bounds.Width:F1}, cur={GetCurrentGamepadFocusedControl()?.Name ?? GetCurrentGamepadFocusedControl()?.GetType().Name ?? "null"})");

                        SetGamepadFocus(UiScaleCombo, bringIntoView: true);
                        UpdateLayout();
                        HandleGamepadAction(GamepadNavAction.Confirm);
                        Assert(UiScaleCombo.SelectedIndex != savedScaleIdx, "Gamepad A (Confirm) must cycle ComboBox selection");
                    }
                    finally
                    {
                        _loadingUi = true;
                        AutoUpdateToggle.IsChecked = savedAuto;
                        _storage.Settings.AutoUpdateOnLaunch = savedAuto;
                        UiScaleCombo.SelectedIndex = savedScaleIdx;
                        _loadingUi = false;
                    }
                }
                finally
                {
                    updateForPlay.PortVersion = origPlayVer;
                    _queuedPromptModals.Clear();
                    _pendingPlayUpdatePrompt = null;
                    _pendingDownloadConfirmItem = null;
                    _selectedCatalogItem = null;
                    _catalog.Remove(unownedCatItem);
                    SwitchPage(PageLibrary);
                }
                Console.WriteLine("[self-test] Clean Catalog->Detail Download, Play update Yes/No, prompt queue, & stick/D-pad A/B nav (OK)");

                // 11. Pure cover-art cards, Right-Stick scrolling, scroll-to-top toolbar gate, visible GamepadFocusRing & curated BuiltInGameMetadataCatalog
                Assert(BuiltInGameMetadataCatalog.TryGet("pc-far-cry", out var fcMeta) && fcMeta?.Publisher == "Ubisoft",
                    $"BuiltInGameMetadataCatalog far-cry publisher must be Ubisoft, got '{fcMeta?.Publisher}'");
                Assert(BuiltInGameMetadataCatalog.TryGet("hungry-ghosts-j-en-translation", out var hgMeta) && hgMeta?.Developer == "Deep Space",
                    $"BuiltInGameMetadataCatalog hungry-ghosts developer must be Deep Space, got '{hgMeta?.Developer}'");
                Assert(BuiltInGameMetadataCatalog.TryGet("pc-kabus-22", out var kbMeta) && kbMeta?.Developer == "Son Işık (Motion Blur)",
                    $"BuiltInGameMetadataCatalog kabus-22 UTF-8 developer mismatch, got '{kbMeta?.Developer}'");

                SwitchPage(PageLibrary);
                RenderLibraryCards();
                UpdateLayout();
                Assert(IsControlInsideBrowseToolbar(SwitchViewBtn) && IsControlInsideBrowseToolbar(LibrarySearchBox),
                    "BrowseToolbarGrid must contain SwitchViewBtn and LibrarySearchBox");
                Assert(BrowseToolbarGrid.FindAncestorOfType<ScrollViewer>() == BrowseScrollViewer,
                    "BrowseToolbarGrid must live inside BrowseScrollViewer so user must scroll to top to access it");

                Button? firstLibCard = LibraryCardsWrap.Children.OfType<Button>().FirstOrDefault();
                Assert(firstLibCard is not null
                    && firstLibCard.Content is StackPanel firstLibStack
                    && firstLibStack.Children.Count == 1
                    && firstLibCard.GetVisualDescendants().OfType<TextBlock>().All(t => t.Text is not ("N64" or "PS2" or "PS1" or "PC") && !(t.Text?.StartsWith("v", StringComparison.Ordinal) ?? false)),
                    "Library cover-art cards must not show footer title, console badge, or version under cover");

                // Right stick scrolls down & locks out toolbar controls until scrolled all the way up
                _catalog = synthCatalog.ToList();
                LibrarySearchBox.Text = "";
                SwitchPage(PageCatalog);
                RenderDownloadsCards();
                BrowseScrollViewer.Offset = Vector.Zero;
                UpdateLayout();
                HandleRightStickScroll(300);
                UpdateLayout();
                Assert(BrowseScrollViewer.Offset.Y > 8.0, $"Right stick scroll must scroll BrowseScrollViewer down (got {BrowseScrollViewer.Offset.Y})");
                var scrolledDownFocusables = CollectActiveGamepadFocusables();
                Assert(!scrolledDownFocusables.Contains(LibrarySearchBox) && !scrolledDownFocusables.Contains(SortTitleBtn) && !scrolledDownFocusables.Contains(SwitchViewBtn),
                    "Browse toolbar filters/search/buttons must not be selectable while scrolled down");

                HandleRightStickScroll(-1000);
                UpdateLayout();
                Assert(BrowseScrollViewer.Offset.Y <= 0.1, $"Right stick up must scroll back to top 0 (got {BrowseScrollViewer.Offset.Y})");
                var topFocusables = CollectActiveGamepadFocusables();
                Assert(topFocusables.Contains(LibrarySearchBox) && topFocusables.Contains(SwitchViewBtn),
                    "Browse toolbar controls must become focusable once scrolled all the way to the top");

                SwitchPage(PageLibrary);
                UpdateLayout();

                // Gamepad navigation must show unmistakable high-contrast FocusRing + active pill
                HandleGamepadAction(GamepadNavAction.Down);
                UpdateLayout();
                UpdateGamepadFocusRingPosition();
                Assert(_gamepadNavActive && GamepadFocusRing.IsVisible && GamepadFocusRing.Width > 20 && GamepadFocusRing.Height > 20,
                    $"GamepadFocusRing must be visible and sized over focused control (vis={GamepadFocusRing.IsVisible}, w={GamepadFocusRing.Width}, h={GamepadFocusRing.Height})");
                ClearGamepadVisualHighlight();

                // L1 (PrevTab) and R1 (NextTab) both toggle cleanly between Library and Catalog (no Settings jump, no Detail yank)
                SwitchPage(PageLibrary);
                HandleGamepadAction(GamepadNavAction.NextTab);
                Assert(_activePage == PageCatalog, $"R1 from Library must switch to Catalog (got {_activePage})");
                HandleGamepadAction(GamepadNavAction.NextTab);
                Assert(_activePage == PageLibrary, $"R1 from Catalog must switch back to Library (got {_activePage})");
                HandleGamepadAction(GamepadNavAction.PrevTab);
                Assert(_activePage == PageCatalog, $"L1 from Library must switch to Catalog (got {_activePage})");
                HandleGamepadAction(GamepadNavAction.PrevTab);
                Assert(_activePage == PageLibrary, $"L1 from Catalog must switch back to Library (got {_activePage})");

                SwitchPage(PageDetail);
                HandleGamepadAction(GamepadNavAction.PrevTab);
                Assert(_activePage == PageDetail, $"L1 must stay on Detail page (got {_activePage})");
                HandleGamepadAction(GamepadNavAction.NextTab);
                Assert(_activePage == PageDetail, $"R1 must stay on Detail page (got {_activePage})");

                SwitchPage(PageSettings);
                HandleGamepadAction(GamepadNavAction.PrevTab);
                Assert(_activePage == PageSettings, $"L1 must stay on Settings page (got {_activePage})");
                HandleGamepadAction(GamepadNavAction.NextTab);
                Assert(_activePage == PageSettings, $"R1 must stay on Settings page (got {_activePage})");

                SwitchPage(PageLibrary);
                Console.WriteLine("[self-test] Pure cover cards, Right-Stick scroll, top-toolbar gate, L1/R1 Library<->Catalog toggle & visible FocusRing (OK)");

                // 12. Gamepad deduplication, stick filter (dominant-axis lock, hysteresis, snapback guard), R-stick curve, & same-row edge lock
                var rawLinuxPads = new List<LinuxJsDeviceInfo>
                {
                    new("/dev/input/js0", "Valve Software Steam Deck Controller", "28de", "1205", false),
                    new("/dev/input/js1", "Valve Software Steam Deck Controller Motion Sensors", "28de", "1205", false),
                    new("/dev/input/js2", "Steam Virtual Gamepad", "28de", "11ff", false),
                    new("/dev/input/js3", "Lenovo Legion Controller Touchpad", "17ef", "6182", false)
                };
                var selectedPads = GamepadInputService.SelectPreferredLinuxGamepads(rawLinuxPads, isGamingMode: true);
                Assert(selectedPads.Count == 1 && selectedPads[0].Path == "/dev/input/js2",
                    $"Expected only Steam Virtual Gamepad js2 to be selected, got [{string.Join(",", selectedPads.Select(p => p.Path))}]");

                var filter = new GamepadStickFilter();
                DateTime t0 = new(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
                Assert(filter.UpdateLeftStick(26000, 19500, t0) == GamepadNavAction.Right,
                    "Dominant X axis on diagonal tilt must emit ONLY Right");
                Assert(filter.UpdateLeftStick(14000, 0, t0.AddMilliseconds(16)) == GamepadNavAction.Right,
                    "Hysteresis must hold Right above ReleaseThreshold (10500)");
                Assert(filter.UpdateLeftStick(0, 0, t0.AddMilliseconds(32)) is null,
                    "Returning to neutral must release stick");
                Assert(filter.UpdateLeftStick(-22000, 0, t0.AddMilliseconds(62)) is null,
                    "Snapback guard must suppress immediate opposite bounce within 75ms");
                Assert(filter.UpdateLeftStick(-22000, 0, t0.AddMilliseconds(132)) == GamepadNavAction.Left,
                    "Opposite direction after SnapbackGuardMs (75ms) must engage Left");
                Assert(Math.Abs(GamepadStickFilter.ComputeRightStickScrollDelta(3000)) < 0.001,
                    "Right stick inside deadzone must return 0 scroll delta");
                Assert(GamepadStickFilter.ComputeRightStickScrollDelta(26000) > 10.0,
                    "Positive Right stick Y must produce smooth downward scroll delta");

                SwitchPage(PageLibrary);
                BrowseScrollViewer.Offset = Vector.Zero;
                UpdateLayout();
                Button? firstFocusCard = LibraryCardsWrap.Children.OfType<Button>().FirstOrDefault();
                Assert(firstFocusCard is not null && firstFocusCard.Tag is string, "Library must have cards for focus survival test");
                string focusedTag = (string)firstFocusCard!.Tag!;
                SetGamepadFocus(firstFocusCard, bringIntoView: false);
                RenderLibraryCards();
                UpdateLayout();
                Assert(_highlightedGamepadControl is Button rebuiltCard
                    && rebuiltCard.Parent == LibraryCardsWrap
                    && Equals(rebuiltCard.Tag, focusedTag),
                    "Background RenderLibraryCards() must preserve focus on matching card instead of detaching/snapping to SearchBox");
                HandleGamepadAction(GamepadNavAction.Right);
                HandleGamepadAction(GamepadNavAction.Down);
                Assert(_highlightedGamepadControl != LibrarySearchBox,
                    "Moving across Library cards must never auto-snap onto LibrarySearchBox");

                Button? lastRowCard = LibraryCardsWrap.Children.OfType<Button>().LastOrDefault();
                Assert(lastRowCard is not null, "Library must have rightmost card for same-row lock test");
                SetGamepadFocus(lastRowCard!, bringIntoView: false);
                HandleGamepadAction(GamepadNavAction.Right);
                Assert(ReferenceEquals(_highlightedGamepadControl, lastRowCard),
                    $"Pressing Right at the end of a Browse card row must stay on the edge card (must not jump to toolbar) [last={lastRowCard?.Tag}, cur={_highlightedGamepadControl?.Name ?? _highlightedGamepadControl?.Tag}, offY={BrowseScrollViewer?.Offset.Y:F1}, count={LibraryCardsWrap.Children.Count}]");

                ShowCancelledPopup("Update Cancelled", "• Update cancelled (existing files preserved).");
                Assert(UpdateCompleteOverlay.IsVisible
                    && UpdateCompleteBadgeText.Text == "CANCELLED"
                    && UpdateCompleteBox.BorderBrush is ISolidColorBrush cancelBr
                    && cancelBr.Color == Color.Parse("#3B82F6"),
                    $"Cancelled popup must show CANCELLED badge with blue (#3B82F6) border, got badge='{UpdateCompleteBadgeText.Text}', border={UpdateCompleteBox.BorderBrush}");
                OnUpdateCompleteOkClicked(this, new RoutedEventArgs());

                // Right-stick scroll away -> directional move must smoothly return camera to focused card without snapping/jumping away
                SwitchPage(PageCatalog);
                RenderDownloadsCards();
                BrowseScrollViewer.Offset = Vector.Zero;
                UpdateLayout();
                Button? firstCatCardForSlide = DownloadsCardsWrap.Children.OfType<Button>().FirstOrDefault();
                Assert(firstCatCardForSlide is not null, "Catalog must have cards for smooth camera return self-test");
                SetGamepadFocus(firstCatCardForSlide!, bringIntoView: false);
                HandleRightStickScroll(450);
                UpdateLayout();
                Assert(!IsControlVisibleInScrollViewport(firstCatCardForSlide!),
                    "Right-stick scroll down must move first catalog card out of viewport");
                double? slideTargetY = ComputeTargetScrollYForControl(BrowseScrollViewer, firstCatCardForSlide!);
                Assert(slideTargetY.HasValue && slideTargetY.Value < BrowseScrollViewer.Offset.Y,
                    $"ComputeTargetScrollYForControl must compute upward return target (offset={BrowseScrollViewer.Offset.Y}, target={slideTargetY})");
                HandleGamepadAction(GamepadNavAction.Down);
                UpdateLayout();
                Assert(ReferenceEquals(_highlightedGamepadControl, firstCatCardForSlide)
                    && IsControlVisibleInScrollViewport(firstCatCardForSlide!),
                    "Starting to move again after right-stick scroll-away must return camera cleanly to focused card");

                ClearGamepadVisualHighlight();
                Console.WriteLine("[self-test] Gamepad dedup, dominant-axis/snapback stick filter, R-stick curve, slide-return & same-row edge lock (OK)");

                // 13. Proton launcher environment isolation, broken-release filtering & LD_PRELOAD overlay stripping
                Assert(ProtonManagerService.IsKnownBrokenProtonTag("GE-Proton11-18-x86_64")
                    && ProtonManagerService.IsKnownBrokenProtonTag("GE-Proton11-15")
                    && !ProtonManagerService.IsKnownBrokenProtonTag("GE-Proton10-25"),
                    "ProtonManagerService must flag known-broken GE-Proton11-18/15 releases and allow healthy releases");
                Assert(ProtonManagerService.IsReleaseMarkedDoNotUse("BUG: broken overlay. Do not use.")
                    && !ProtonManagerService.IsReleaseMarkedDoNotUse("Updated Wine and DXVK"),
                    "ProtonManagerService must filter releases marked 'do not use' upstream");

                string cleanedPreload = GameLauncherService.FilterLdPreloadForProton("/home/deck/.local/share/Steam/steamrt32/gameoverlayrenderer.so:/usr/lib/libfoo.so");
                Assert(cleanedPreload == "/usr/lib/libfoo.so", $"Expected 32-bit gameoverlayrenderer.so stripped from LD_PRELOAD, got '{cleanedPreload}'");
                var pEnv = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["LD_PRELOAD"] = "/home/deck/.local/share/Steam/steamrt32/gameoverlayrenderer.so",
                    ["LD_LIBRARY_PATH"] = "/tmp/bad_host_libs",
                    ["PYTHONHOME"] = "/tmp/bad_python",
                    ["AVALONIA_GLOBAL_SCALE_FACTOR"] = "1.875",
                    ["PRESSURE_VESSEL_APP_ID"] = "2787362241",
                    ["PRESSURE_VESSEL_FILESYSTEMS_RW"] = "/tmp",
                    ["SRT_LAUNCHER_SERVICE_ALR_FD"] = "42",
                    ["SRT_DEBUG"] = "1"
                };
                GameLauncherService.ConfigureProtonEnvironment(
                    pEnv,
                    _storage.RootDir,
                    _storage.RootDir,
                    "/home/deck/GolemPlay/proton/GE-Proton10-25-x86_64/proton",
                    "/home/deck/.steam/steam/steamapps/common/SteamLinuxRuntime_sniper/_v2-entry-point",
                    Path.Combine(_storage.RootDir, "pfx"),
                    "/home/deck/.local/share/Steam",
                    "2787362241",
                    null,
                    null,
                    "",
                    _storage.RootDir,
                    _storage.RootDir,
                    Path.Combine(_storage.RootDir, "logs"),
                    developerMode: true,
                    enableProtonLogFile: true);
                Assert(!pEnv.ContainsKey("LD_PRELOAD")
                    && !pEnv.ContainsKey("LD_LIBRARY_PATH")
                    && !pEnv.ContainsKey("PYTHONHOME")
                    && !pEnv.ContainsKey("AVALONIA_GLOBAL_SCALE_FACTOR")
                    && !pEnv.ContainsKey("PRESSURE_VESSEL_APP_ID")
                    && !pEnv.ContainsKey("PRESSURE_VESSEL_FILESYSTEMS_RW")
                    && !pEnv.ContainsKey("SRT_LAUNCHER_SERVICE_ALR_FD")
                    && !pEnv.ContainsKey("SRT_DEBUG"),
                    "ConfigureProtonEnvironment must strip overlay LD_PRELOAD, PYTHONHOME, LD_LIBRARY_PATH, Avalonia scale & all PRESSURE_VESSEL_*/SRT_* vars");
                Assert(pEnv["STEAM_COMPAT_INSTALL_PATH"] == _storage.RootDir
                    && (pEnv["STEAM_COMPAT_TOOL_PATHS"]?.Contains("GE-Proton10-25-x86_64", StringComparison.Ordinal) ?? false)
                    && pEnv["PROTON_LOG"] == "1"
                    && pEnv.ContainsKey("STEAM_COMPAT_MOUNTS"),
                    "ConfigureProtonEnvironment must populate STEAM_COMPAT_INSTALL_PATH, TOOL_PATHS, MOUNTS, and PROTON_LOG=1 when diagnostic capture enabled");

                var diagGame = new InstalledGameState
                {
                    GameId = "n64-self-test-diag",
                    GameTitle = "Diag Test Game",
                    Platform = "n64",
                    ActiveVersion = "v1.0.99"
                };
                string? createdDiagZip = null;
                try
                {
                    createdDiagZip = BugBundlePacker.CreateLaunchFailureBugBundleAsync(
                        _storage,
                        diagGame,
                        "win-x64 (Proton)",
                        1,
                        "Diag Test Game exited with code 1 (win-x64 (Proton)).",
                        extraLogPaths: null,
                        launchDiagnostics: "[Attempt: Primary]\nRunner: /usr/bin/python3\nResult: ExitCode=1 | Elapsed=1.20s\n").GetAwaiter().GetResult();
                    Assert(File.Exists(createdDiagZip), "CreateLaunchFailureBugBundleAsync must create a zip archive");
                    using var z = System.IO.Compression.ZipFile.OpenRead(createdDiagZip);
                    Assert(z.GetEntry("launch_diagnostics.txt") is not null, "Crash zip must contain launch_diagnostics.txt");
                    string noteContent;
                    using (var sr = new StreamReader(z.GetEntry("note.txt")!.Open())) noteContent = sr.ReadToEnd();
                    string sysContent;
                    using (var sr = new StreamReader(z.GetEntry("system.txt")!.Open())) sysContent = sr.ReadToEnd();
                    Assert(noteContent.Contains("--- Launch Diagnostics Summary ---", StringComparison.Ordinal)
                        && noteContent.Contains("[Attempt: Primary]", StringComparison.Ordinal),
                        "Crash zip note.txt must inline Launch Diagnostics Summary");
                    Assert(sysContent.Contains("Golem Version:", StringComparison.Ordinal)
                        && sysContent.Contains("OS Description:", StringComparison.Ordinal),
                        "Crash zip system.txt must include Golem Version and OS Description");
                }
                finally
                {
                    try { if (!string.IsNullOrWhiteSpace(createdDiagZip) && File.Exists(createdDiagZip)) File.Delete(createdDiagZip); } catch { }
                    try { string bDir = _storage.GetGameBugBundleDir(diagGame.GameId); if (Directory.Exists(bDir) && !Directory.EnumerateFileSystemEntries(bDir).Any()) Directory.Delete(bDir); } catch { }
                }

                Console.WriteLine("[self-test] Proton Sniper environment isolation, broken-release filter & verbose bug bundle (OK)");

                // 14. Save sync blank GPK1 regression guard, BaseRevision=0 protection, manual forceOverwrite, and CopyMissingFilesOnly
                string saveTestRoot = Path.Combine(Path.GetTempPath(), $"golem_save_test_{Guid.NewGuid():N}");
                try
                {
                    string liveDir = Path.Combine(saveTestRoot, "live");
                    string stageDir = Path.Combine(saveTestRoot, "stage");
                    string bakDir = Path.Combine(saveTestRoot, "bak");
                    string revFile = Path.Combine(saveTestRoot, "save_revision.json");
                    string remoteDir = Path.Combine(saveTestRoot, "remote");
                    string zipBlank = Path.Combine(saveTestRoot, "blank.zip");
                    string zipReal = Path.Combine(saveTestRoot, "real.zip");
                    Directory.CreateDirectory(liveDir);
                    Directory.CreateDirectory(remoteDir);

                    byte[] populatedPak = new byte[0x200];
                    populatedPak[0] = (byte)'G'; populatedPak[1] = (byte)'P'; populatedPak[2] = (byte)'K'; populatedPak[3] = (byte)'1';
                    populatedPak[0x70] = 0x42; populatedPak[0x71] = 0x99;
                    string livePak = Path.Combine(liveDir, "controller_pak_p1.pak");
                    File.WriteAllBytes(livePak, populatedPak);
                    File.SetLastWriteTimeUtc(livePak, DateTime.UtcNow.AddMinutes(-10));
                    SaveRevisionState seededRev = SaveRevisionTracker.RecordSyncedState(liveDir, revFile, "cvl-test", 2, "Golem");

                    byte[] blankPak = new byte[0x200];
                    blankPak[0] = (byte)'G'; blankPak[1] = (byte)'P'; blankPak[2] = (byte)'K'; blankPak[3] = (byte)'1';
                    string remotePak = Path.Combine(remoteDir, "controller_pak_p1.pak");
                    File.WriteAllBytes(remotePak, blankPak);
                    File.SetLastWriteTimeUtc(remotePak, DateTime.UtcNow);

                    Task.Run(() => SaveStagingManager.CreateSaveZipAsync(remoteDir, "cvl-test", "Castlevania", "n64", "Deck", zipBlank, saveRevision: 3, baseRevision: 0))
                        .GetAwaiter().GetResult();
                    SaveSyncResponse autoBlankResp = Task.Run(() => SaveStagingManager.StageAndEvaluateIncomingSaveZipAsync(
                        zipBlank, liveDir, stageDir, bakDir, "cvl-test", "Castlevania", "n64", seededRev, revFile, "Golem", forceOverwrite: false))
                        .GetAwaiter().GetResult();
                    Assert(autoBlankResp.Status == SaveSyncStatus.ConflictHeld,
                        $"Auto-sync with blank GPK1 / BaseRevision=0 must hold conflict instead of overwriting populated save, got {autoBlankResp.Status}");
                    Assert(File.ReadAllBytes(livePak)[0x70] == 0x42,
                        "Populated local controller_pak_p1.pak must remain intact after ConflictHeld");

                    // Manual force push of older real save over newer blank local save
                    File.WriteAllBytes(livePak, blankPak);
                    File.SetLastWriteTimeUtc(livePak, DateTime.UtcNow);
                    SaveRevisionState blankRev = SaveRevisionTracker.RefreshAndGetState(liveDir, revFile, "cvl-test", "Golem");
                    File.WriteAllBytes(remotePak, populatedPak);
                    File.SetLastWriteTimeUtc(remotePak, DateTime.UtcNow.AddHours(-2));
                    Task.Run(() => SaveStagingManager.CreateSaveZipAsync(remoteDir, "cvl-test", "Castlevania", "n64", "PC", zipReal, saveRevision: 1, baseRevision: 0))
                        .GetAwaiter().GetResult();
                    SaveSyncResponse forceResp = Task.Run(() => SaveStagingManager.StageAndEvaluateIncomingSaveZipAsync(
                        zipReal, liveDir, stageDir, bakDir, "cvl-test", "Castlevania", "n64", blankRev, revFile, "Golem", forceOverwrite: true))
                        .GetAwaiter().GetResult();
                    Assert(forceResp.Status == SaveSyncStatus.AutoPromoted && File.ReadAllBytes(livePak)[0x70] == 0x42,
                        $"Manual forceOverwrite push must promote real save over newer blank local pak, got {forceResp.Status}");
                    Assert(SaveStagingManager.ListPendingConflicts(stageDir).Count == 0,
                        "Manual forceOverwrite push must clear stale pending save conflicts");

                    // Non-overwriting migration check for CopyMissingFilesOnly
                    string migSrc = Path.Combine(saveTestRoot, "mig_src");
                    string migDst = Path.Combine(saveTestRoot, "mig_dst");
                    Directory.CreateDirectory(migSrc);
                    Directory.CreateDirectory(migDst);
                    File.WriteAllBytes(Path.Combine(migDst, "controller_pak_p1.pak"), populatedPak);
                    File.WriteAllBytes(Path.Combine(migSrc, "controller_pak_p1.pak"), blankPak);
                    File.WriteAllText(Path.Combine(migSrc, "extra.txt"), "kept");
                    GameLauncherService.CopyMissingFilesOnly(migSrc, migDst);
                    Assert(File.ReadAllBytes(Path.Combine(migDst, "controller_pak_p1.pak"))[0x70] == 0x42
                        && File.Exists(Path.Combine(migDst, "extra.txt")),
                        "CopyMissingFilesOnly must never overwrite existing sacred saves while migrating missing files");
                    Console.WriteLine("[self-test] Save sync GPK1 guard, manual force-overwrite push & non-overwriting symlink migration (OK)");
                }
                finally
                {
                    try { if (Directory.Exists(saveTestRoot)) Directory.Delete(saveTestRoot, recursive: true); } catch { }
                }

                // 15. Single-instance lock / double-tap prevention & Linux launcher script guard
                string lockTestDir = Path.Combine(Path.GetTempPath(), $"golem_lock_test_{Guid.NewGuid():N}");
                try
                {
                    Assert(Services.SingleInstanceService.IsDoubleTapDuplicate(DateTime.UtcNow.AddMilliseconds(-500), DateTime.UtcNow, TimeSpan.FromSeconds(2.5))
                        && !Services.SingleInstanceService.IsDoubleTapDuplicate(DateTime.UtcNow.AddSeconds(-5), DateTime.UtcNow, TimeSpan.FromSeconds(2.5)),
                        "IsDoubleTapDuplicate must treat <2.5s overlap as double-tap and >=5s as stale");

                    var firstLock = Services.SingleInstanceService.AcquireOrReplace(lockTestDir, TimeSpan.FromSeconds(10));
                    Assert(firstLock.Acquired && firstLock.Handle is not null
                        && File.Exists(Path.Combine(lockTestDir, Services.SingleInstanceService.InstanceMetaFileName)),
                        $"First SingleInstanceService acquisition must succeed and write instance metadata ({firstLock.Reason})");

                    var dupLock = Services.SingleInstanceService.AcquireOrReplace(lockTestDir, TimeSpan.FromSeconds(10));
                    Assert(!dupLock.Acquired,
                        $"Second immediate SingleInstanceService acquisition must be rejected cleanly ({dupLock.Reason})");

                    firstLock.Handle!.Dispose();
                    var reacquiredLock = Services.SingleInstanceService.AcquireOrReplace(lockTestDir, TimeSpan.FromSeconds(10));
                    Assert(reacquiredLock.Acquired && reacquiredLock.Handle is not null,
                        $"SingleInstanceService must reacquire cleanly after Dispose() ({reacquiredLock.Reason})");
                    reacquiredLock.Handle!.Dispose();

                    string? launchScript = new[]
                    {
                        Path.Combine(AppContext.BaseDirectory, "LinuxAssets", "launch_golem.sh"),
                        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "LinuxAssets", "launch_golem.sh"))
                    }.FirstOrDefault(File.Exists);
                    Assert(!string.IsNullOrWhiteSpace(launchScript), "launch_golem.sh must exist in LinuxAssets");
                    string launchRaw = File.ReadAllText(launchScript!);
                    Assert(!launchRaw.Contains('\r')
                        && launchRaw.Contains("exec \"$DIR/Golem\"", StringComparison.Ordinal)
                        && launchRaw.Contains("pgrep", StringComparison.Ordinal),
                        "launch_golem.sh must stay LF-only and enforce single-instance guard before exec");
                    Assert(launchRaw.Contains("_KILLED_ANY", StringComparison.Ordinal),
                        "launch_golem.sh must wait briefly for freed sockets after replacing an existing instance");
                    Console.WriteLine("[self-test] Single-instance lock, double-tap rejection & launch_golem.sh guard (OK)");
                }
                finally
                {
                    try { if (Directory.Exists(lockTestDir)) Directory.Delete(lockTestDir, recursive: true); } catch { }
                }

                // 16. Initial visible launch highlight + cross-menu highlight position persistence
                _savedPageFocus.Clear();
                ClearGamepadVisualHighlight();
                SwitchPage(PageLibrary);
                RenderLibraryCards();
                BrowseScrollViewer.Offset = Vector.Zero;
                UpdateLayout();
                ActivateInitialLaunchHighlight(bypassSelfTestGuard: true);
                UpdateLayout();
                UpdateGamepadFocusRingPosition();
                Button? libFirstCard = LibraryCardsWrap.Children.OfType<Button>().FirstOrDefault();
                Button? libSecondCard = LibraryCardsWrap.Children.OfType<Button>().Skip(1).FirstOrDefault();
                Assert(libFirstCard is not null && libSecondCard is not null,
                    "Need at least 2 Library cards for initial highlight and focus memory self-test");
                Assert(_gamepadNavActive
                    && ReferenceEquals(_highlightedGamepadControl, libFirstCard)
                    && GamepadFocusRing.IsVisible,
                    $"App launch must visibly highlight first Library card immediately (active={_gamepadNavActive}, vis={GamepadFocusRing.IsVisible})");

                HandleGamepadAction(GamepadNavAction.Right);
                UpdateLayout();
                Assert(ReferenceEquals(_highlightedGamepadControl, libSecondCard),
                    "Pressing Right from visible initial highlight must advance to 2nd Library card");

                InstalledGameState? libSecondGame = _games.FirstOrDefault(g =>
                    string.Equals(g.GameId, libSecondCard!.Tag as string, StringComparison.OrdinalIgnoreCase));
                Assert(libSecondGame is not null, "Second Library card must map to InstalledGameState");
                OpenGameDetail(libSecondGame!);
                UpdateLayout();
                Assert(_activePage == PageDetail && ReferenceEquals(_highlightedGamepadControl, PlayPrimaryBtn),
                    "Entering Detail page must transition highlight onto PlayPrimaryBtn");

                NavigateBack();
                UpdateLayout();
                UpdateGamepadFocusRingPosition();
                Assert(_activePage == PageLibrary
                    && _highlightedGamepadControl is Button backLibBtn
                    && backLibBtn.Parent == LibraryCardsWrap
                    && Equals(backLibBtn.Tag, libSecondCard!.Tag)
                    && GamepadFocusRing.IsVisible,
                    "Going Back from Detail to Library must restore visible highlight onto 2nd Library card");

                SwitchPage(PageCatalog);
                RenderDownloadsCards();
                BrowseScrollViewer.Offset = Vector.Zero;
                UpdateLayout();
                Button? catSecondCard = DownloadsCardsWrap.Children.OfType<Button>().Skip(1).FirstOrDefault();
                Assert(catSecondCard is not null, "Need at least 2 Catalog cards for Catalog focus memory self-test");
                HandleGamepadAction(GamepadNavAction.Right);
                UpdateLayout();
                Assert(ReferenceEquals(_highlightedGamepadControl, catSecondCard),
                    "Pressing Right in Catalog must advance to 2nd Catalog card");

                SwitchPage(PageSettings);
                UpdateLayout();
                SetGamepadFocus(AutoUpdateToggle, bringIntoView: false);
                UpdateLayout();
                Assert(ReferenceEquals(_highlightedGamepadControl, AutoUpdateToggle),
                    "Settings focus must highlight AutoUpdateToggle");

                SwitchPage(PageCatalog);
                UpdateLayout();
                Assert(_highlightedGamepadControl is Button restoredCatBtn
                    && restoredCatBtn.Parent == DownloadsCardsWrap
                    && Equals(restoredCatBtn.Tag, catSecondCard!.Tag)
                    && GamepadFocusRing.IsVisible,
                    "Returning to Catalog must restore visible highlight onto 2nd Catalog card");

                SwitchPage(PageLibrary);
                UpdateLayout();
                Assert(_highlightedGamepadControl is Button restoredLibBtn
                    && restoredLibBtn.Parent == LibraryCardsWrap
                    && Equals(restoredLibBtn.Tag, libSecondCard!.Tag)
                    && GamepadFocusRing.IsVisible,
                    "Switching back to Library must still keep saved 2nd Library card highlighted");

                SwitchPage(PageSettings);
                UpdateLayout();
                Assert(ReferenceEquals(_highlightedGamepadControl, AutoUpdateToggle) && GamepadFocusRing.IsVisible,
                    "Returning to Settings must restore visible highlight onto AutoUpdateToggle");

                ClearGamepadVisualHighlight();
                _savedPageFocus.Clear();
                Console.WriteLine("[self-test] Initial visible first-card highlight & cross-menu highlight persistence (OK)");

                // 17. Gaming Mode 1024x640 right-edge fit, modal focus ring isolation, & update downgrade guard
                double origTestW = Width;
                double origTestH = Height;
                bool origBannerVis = UpdateBanner.IsVisible;
                bool origBannerInstallVis = BannerInstallUpdateBtn.IsVisible;
                try
                {
                    Width = 1024;
                    Height = 640;
                    SwitchPage(PageLibrary);
                    UpdateBannerBadgeText.Text = "UPDATE AVAILABLE";
                    UpdateBannerText.Text = "A new version of Golem is available. Would you like to download and install it?";
                    BannerInstallUpdateBtn.Content = "Install App Update";
                    BannerInstallUpdateBtn.IsVisible = true;
                    UpdateBanner.IsVisible = true;
                    UpdateUpdateAllButtonUi();
                    RootScaleHost.Measure(new Size(1024, 640));
                    RootScaleHost.Arrange(new Rect(0, 0, 1024, 640));
                    ApplyResponsiveLayout(forcePanelWidthUpdate: true);
                    RootScaleHost.Measure(new Size(1024, 640));
                    RootScaleHost.Arrange(new Rect(0, 0, 1024, 640));

                    Point gearPos = SettingsGearBtn.TranslatePoint(new Point(0, 0), RootScaleHost)
                        ?? throw new InvalidOperationException("No SettingsGearBtn transform");
                    Point refreshPos = RefreshLibraryBtn.TranslatePoint(new Point(0, 0), RootScaleHost)
                        ?? throw new InvalidOperationException("No RefreshLibraryBtn transform");
                    Point dismissPos = BannerDismissBtn.TranslatePoint(new Point(0, 0), RootScaleHost)
                        ?? throw new InvalidOperationException("No BannerDismissBtn transform");

                    Assert(gearPos.X + SettingsGearBtn.Bounds.Width <= 1024.5 && refreshPos.X + RefreshLibraryBtn.Bounds.Width <= 1024.5,
                        $"Toolbar buttons overflowed 1024px right edge: refreshRight={refreshPos.X + RefreshLibraryBtn.Bounds.Width:F1}, gearRight={gearPos.X + SettingsGearBtn.Bounds.Width:F1}");
                    Assert(dismissPos.X + BannerDismissBtn.Bounds.Width <= 1024.5,
                        $"UpdateBanner dismiss button overflowed 1024px right edge: right={dismissPos.X + BannerDismissBtn.Bounds.Width:F1}");
                }
                finally
                {
                    UpdateBanner.IsVisible = origBannerVis;
                    BannerInstallUpdateBtn.IsVisible = origBannerInstallVis;
                    Width = origTestW;
                    Height = origTestH;
                    RootScaleHost.Measure(new Size(origTestW, origTestH));
                    RootScaleHost.Arrange(new Rect(0, 0, origTestW, origTestH));
                    ApplyResponsiveLayout(forcePanelWidthUpdate: true);
                    UpdateLayout();
                }

                // Gamescope smaller logical viewport guard
                Assert(Math.Abs(ComputeUiScaleFactor("auto", 1920, 1200, 1.0, 1280, 800, true) - 1.25) < 0.01,
                    "Gamescope smaller logical viewport (1280x800 on 1920x1200 panel) must scale to 1.25x, not 1.875x");

                // Modal focus ring isolation check
                _savedPageFocus.Clear();
                SwitchPage(PageLibrary);
                BrowseScrollViewer.Offset = Vector.Zero;
                UpdateLayout();
                ActivateInitialLaunchHighlight(bypassSelfTestGuard: true);
                UpdateLayout();
                Button? modalBgCard = LibraryCardsWrap.Children.OfType<Button>().FirstOrDefault();
                Assert(modalBgCard is not null && ReferenceEquals(_highlightedGamepadControl, modalBgCard),
                    "Background Library card must be highlighted before modal opens");

                ShowDownloadConfirmModal(new CatalogGameItem
                {
                    GameId = "n64-modal-focus-test",
                    DisplayTitle = "Modal Isolation Test",
                    Platform = "n64",
                    PortVersion = "1.0.0",
                    SourceKind = "GitHub",
                    GitHubRepoFullName = "Golem-and-Kiln/test-golem"
                });
                UpdateLayout();
                UpdateGamepadFocusRingPosition();
                Assert(UpdatePromptOverlay.IsVisible && ReferenceEquals(_highlightedGamepadControl, UpdatePromptInstallBtn) && GamepadFocusRing.IsVisible,
                    "Opening prompt modal while gamepad nav is active must move GamepadFocusRing onto UpdatePromptInstallBtn");

                // Even if background card was lingering as _highlightedGamepadControl, UpdateGamepadFocusRingPosition must hide ring while modal is open
                _highlightedGamepadControl = modalBgCard;
                UpdateGamepadFocusRingPosition();
                Assert(!GamepadFocusRing.IsVisible,
                    "UpdateGamepadFocusRingPosition must hide ring if highlighted control is behind an active modal");
                _highlightedGamepadControl = UpdatePromptInstallBtn;

                OnPromptCancelClicked(this, new RoutedEventArgs());
                UpdateLayout();
                UpdateGamepadFocusRingPosition();
                Assert(!UpdatePromptOverlay.IsVisible
                    && _highlightedGamepadControl is Button afterModalCard
                    && afterModalCard.Parent == LibraryCardsWrap
                    && Equals(afterModalCard.Tag, modalBgCard!.Tag)
                    && GamepadFocusRing.IsVisible,
                    "Closing prompt modal must restore visible GamepadFocusRing back to background Library card");

                // Version downgrade guard check
                var vCur = new LocalBuildInfo { Version = "0.1.50", BuildId = "20261213-010000", BuildUtc = "2026-12-13T01:00:00Z" };
                var vOlderVerNewerDate = new PlayUpdateManifest { Version = "0.1.24", BuildId = "20261213-062421", BuildUtc = "2026-12-13T06:24:21Z" };
                var vNewerVer = new PlayUpdateManifest { Version = "0.1.52", BuildId = "20261213-064000", BuildUtc = "2026-12-13T06:40:00Z" };
                var vSameCur = new LocalBuildInfo { Version = "0.1.52", BuildId = "20261213-064000", BuildUtc = "2026-12-13T06:40:00Z" };
                var vSameNewerBuild = new PlayUpdateManifest { Version = "0.1.52", BuildId = "20261213-070000", BuildUtc = "2026-12-13T07:00:00Z" };
                Assert(!GolemPlayUpdaterService.IsNewerBuild(vOlderVerNewerDate, vCur),
                    "IsNewerBuild must never downgrade v0.1.50 -> v0.1.24 even with newer BuildUtc");
                Assert(GolemPlayUpdaterService.IsNewerBuild(vNewerVer, vCur),
                    "IsNewerBuild must accept upgrade v0.1.50 -> v0.1.52");
                Assert(GolemPlayUpdaterService.IsNewerBuild(vSameNewerBuild, vSameCur),
                    "IsNewerBuild must accept newer build of same version");

                ClearGamepadVisualHighlight();
                _savedPageFocus.Clear();
                Console.WriteLine("[self-test] 1024x640 right-edge fit, modal focus ring isolation & update downgrade guard (OK)");

                // 18. SteamOS Gaming Mode window-switcher preservation & X11 focus handoff selection
                Assert(!ShouldHideLauncherWindowOnGameLaunch(isLinux: true, isGamingMode: true),
                    "Golem must remain mapped in Gaming Mode so both Golem and the game appear in SteamOS window switcher");

                var preLaunchSet = new HashSet<nint> { (nint)0x2001 };
                nint selectedGameWin = LinuxX11WindowHelper.SelectNewGameWindow(
                    new (nint, int, int, bool)[]
                    {
                        ((nint)0x1001, 1920, 1200, true),  // Golem itself (must ignore)
                        ((nint)0x2001, 1920, 1200, true),  // Pre-existing window (must ignore)
                        ((nint)0x3001, 1, 1, true),        // Tiny 1x1 helper window (must ignore)
                        ((nint)0x3002, 1280, 720, false),  // Unmapped Wine staging window (must ignore)
                        ((nint)0x4001, 640, 480, true),    // Smaller new splash window
                        ((nint)0x4002, 1920, 1080, true)   // Largest newly mapped game window
                    },
                    golemWindowId: (nint)0x1001,
                    preLaunchWindows: preLaunchSet);
                Assert(selectedGameWin == (nint)0x4002,
                    $"Expected largest newly mapped game window 0x4002, got 0x{selectedGameWin:X}");

                nint noneWhenOnlyBackground = LinuxX11WindowHelper.SelectNewGameWindow(
                    new (nint, int, int, bool)[]
                    {
                        ((nint)0x1001, 1920, 1200, true),
                        ((nint)0x2001, 1920, 1200, true),
                        ((nint)0x3001, 32, 32, true)
                    },
                    golemWindowId: (nint)0x1001,
                    preLaunchWindows: preLaunchSet);
                Assert(noneWhenOnlyBackground == 0,
                    $"Expected 0 when no new game window is mapped yet, got 0x{noneWhenOnlyBackground:X}");
                Console.WriteLine("[self-test] SteamOS Gaming Mode window-switcher mapping & X11 focus handoff (OK)");
            }
            finally
            {
                _storage.Settings.SteamShortcutPromptHandled = savedPromptHandled;
                _storage.Settings.PairedBuildPeerId = savedPairedPeer;
                _storage.Settings.DeveloperConnectionMode = savedConnMode;
                _storage.Settings.WiredLinkEnabled = savedWiredEnabled;
                _loadingUi = true;
                DevModeToggle.IsChecked = savedDevMode;
                _loadingUi = false;
                _storage.Settings.DeveloperMode = savedDevMode;
                UpdateDevModeUi();
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[self-test] FAILED: {ex.Message}");
            return false;
        }
        finally
        {
            _runningSelfTest = false;
        }
    }

    private static Bitmap? TryLoadBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var fs = File.OpenRead(path);
            return new Bitmap(fs);
        }
        catch
        {
            return null;
        }
    }

    private static string ReadTailText(string path, int maxBytes)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length <= maxBytes) return File.ReadAllText(path);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(fi.Length - maxBytes, SeekOrigin.Begin);
            byte[] buf = new byte[maxBytes];
            int read = fs.Read(buf, 0, buf.Length);
            return Encoding.UTF8.GetString(buf, 0, read);
        }
        catch
        {
            return "";
        }
    }
}
