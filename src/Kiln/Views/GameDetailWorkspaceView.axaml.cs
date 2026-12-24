using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DecompObserver.Models;
using DecompObserver.Services;

namespace DecompObserver.Views;

public enum GameHeaderActionKind
{
    None,
    GenerateDecompPrompt,
    GeneratePcPort,
    LaunchGame
}

public partial class GameDetailWorkspaceView : UserControl
{
    public const string TabInfo = "info";
    public const string TabDecomp = "decomp";
    public const string TabPcPort = "pcport";
    public const string TabMods = "mods";

    private UnifiedGameEntry? _game;
    private WorkspaceRegistryService _registry = new();
    private GameMetadataService? _metadataService;
    private string _activeTab = TabInfo;
    private string? _activeModId;
    private GameHeaderActionKind _headerActionKind = GameHeaderActionKind.None;
    private List<SteamGridDbGameCandidate> _pickerCandidates = [];
    private CancellationTokenSource? _pickerCts;
    private bool _loadingPicker;
    private int _heroLoadGen;
    private string? _displayedHeroPath;
    private long _displayedHeroWriteTicks;
    private int _codeSizeLoadGen;
    private readonly Dictionary<string, (long TargetBytes, long LiftedBytes, bool ShowProgressRatio, long QuarantinedBytes, long FullBinaryBytes, bool IsEstimated, string TooltipText)> _blackBoxCodeCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _boundSourceLeakRoot;
    private string? _sourceLeakCurrentDir;
    private string? _sourceLeakSelectedFile;
    private bool _suppressSourceSearchEvent;
    private readonly DispatcherTimer _saveClearTimer;
    private readonly DispatcherTimer _headerActionFeedbackTimer;
    private bool _suppressTabNotifications;

    private static readonly HashSet<string> SourceLeakSkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "__pycache__", "node_modules"
    };

    private static readonly HashSet<string> BinaryPreviewExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".lib", ".obj", ".pdb", ".ilk", ".exp", ".idb", ".ncb", ".suo", ".aps", ".res",
        ".png", ".jpg", ".jpeg", ".bmp", ".tga", ".dds", ".ico", ".cur", ".gif", ".webp",
        ".pak", ".zip", ".7z", ".rar", ".cab", ".wav", ".mp3", ".ogg", ".bik", ".cgf", ".cal", ".caf",
        ".scc"
    };

    public event Action<string>? ActiveTabChanged;
    public event Action? MetadataChanged;
    public event Action? ConnectGameRequested;
    public event Action? RegisterCommunityPortRequested;
    public event Action<GameCanvasSnapshot?>? PrepareModRequested;
    public event Action<UnifiedGameEntry>? ConnectModRequested;
    public event Action<CommunityPortEntry>? SpawnModFromCommunityPortRequested;
    public event Action<GameCanvasSnapshot>? GenerateDecompPromptRequested;
    public event Action<GameCanvasSnapshot>? GeneratePcPortPromptRequested;
    public event Action<ReferenceLibraryEntry>? OpenReferenceRequested;

    public bool IsModsActive
        => _activeTab == TabPcPort
            && PortWorkspaceHost.IsVisible
            && PortWorkspaceHost.IsModsTabSelected
            && (PortWorkspaceHost.AreConsolePortTabsVisible || _game?.Mods.Count > 0);
    public string ActiveTab => IsModsActive ? TabMods : _activeTab;
    public UnifiedGameEntry? ActiveGame => _game;
    public GameHeaderActionKind CurrentHeaderActionKind => _headerActionKind;
    public string HeaderPrimaryActionLabel => HeaderPrimaryActionBtn?.Content?.ToString() ?? "";
    public bool IsHeaderPrimaryActionVisible => HeaderPrimaryActionBtn?.IsVisible == true;
    public bool IsHeaderLaunchPcPortVisible => HeaderLaunchPcPortBtn?.IsVisible == true;
    public string HeaderLaunchPcPortLabel => HeaderLaunchPcPortBtn?.Content?.ToString() ?? "";
    public bool IsHeaderGitHubButtonVisible => OpenPublishedGitHubBtn?.IsVisible == true;
    public string HeaderGitHubButtonLabel => OpenPublishedGitHubBtn?.Content?.ToString() ?? "";
    public bool IsPublishedBadgeVisible => PublishedGithubBadge?.IsVisible == true;
    public bool IsHeaderProgressStripVisible => HeaderProgressStrip?.IsVisible == true;
    public string HeaderProgressLabel => HeaderProgressLabelText?.Text ?? "";
    public bool IsBlackBoxCodeVisible => BlackBoxCodePanel?.IsVisible == true;
    public string BlackBoxCodeLabel => BlackBoxCodeSizeText?.Text ?? "";
    public string BlackBoxCodeTotalLabel => BlackBoxCodeTotalText?.Text ?? "";
    public bool IsBlackBoxQuarantinedPillVisible => BlackBoxQuarantinedPillBtn?.IsVisible == true;
    public string BlackBoxQuarantinedPillLabel => BlackBoxQuarantinedPillText?.Text ?? "";
    public bool IsSourceLeakPanelVisible => SourceLeakPanel?.IsVisible == true;
    public int SourceLeakVisibleItemCount => SourceLeakListPanel?.Children.Count ?? 0;
    public ContentControl PlatformViewHostControl => PlatformViewHost;
    public PortWorkspaceView PortWorkspaceHostControl => PortWorkspaceHost;
    public ModDetailWorkspaceView ModDetailWorkspaceHostControl => PortWorkspaceHost.ModDetailWorkspaceHostControl;

    public GameDetailWorkspaceView()
    {
        InitializeComponent();

        _saveClearTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _saveClearTimer.Tick += (_, _) =>
        {
            _saveClearTimer.Stop();
            if (MetadataSaveStatusText is not null)
            {
                MetadataSaveStatusText.Text = "";
            }
        };

        _headerActionFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _headerActionFeedbackTimer.Tick += (_, _) =>
        {
            _headerActionFeedbackTimer.Stop();
            if (HeaderQuickStatusText is not null)
            {
                HeaderQuickStatusText.Text = "";
            }
        };

        PortWorkspaceHost.ActiveTabChanged += () =>
        {
            if (!_suppressTabNotifications && _activeTab == TabPcPort)
            {
                ActiveTabChanged?.Invoke(ActiveTab);
            }
        };
        PortWorkspaceHost.ActionFeedbackRequested += ShowHeaderActionFeedback;
        PortWorkspaceHost.HeaderProgressChanged += UpdateHeaderProgressStrip;
        PortWorkspaceHost.ModsPrepareRequested += () => PrepareModRequested?.Invoke(_game?.Snapshot);
        PortWorkspaceHost.ModsConnectRequested += () =>
        {
            if (_game is not null)
            {
                ConnectModRequested?.Invoke(_game);
            }
        };
    }

    public void Bind(
        UnifiedGameEntry game,
        WorkspaceRegistryService registry,
        GameMetadataService metadataService,
        Control? platformView,
        string? preferredTab = null,
        bool preserveActiveMod = true)
    {
        bool sameGame = _game is not null && string.Equals(_game.GameKey, game.GameKey, StringComparison.OrdinalIgnoreCase);
        _game = game;
        _registry = registry;
        _metadataService = metadataService;

        if (!sameGame || !preserveActiveMod)
        {
            _activeModId = game.Mods.FirstOrDefault()?.Id;
            CoverPickerOverlay.IsVisible = false;
            InfoScrapeStatusText.IsVisible = false;
        }
        else if (_activeModId is null || !game.Mods.Any(m => string.Equals(m.Id, _activeModId, StringComparison.OrdinalIgnoreCase)))
        {
            _activeModId = game.Mods.FirstOrDefault()?.Id;
        }

        _suppressTabNotifications = true;
        try
        {
            RenderHeader();
            PopulateInfoTab(sameGame);
            BindDecompTab(platformView);
            BindPcPortTab(sameGame);

            if (!string.IsNullOrWhiteSpace(preferredTab))
            {
                SelectTab(preferredTab, notify: false);
            }
            else if (!sameGame)
            {
                SelectTab(TabInfo, notify: false);
            }
            else
            {
                UpdateTabVisuals();
            }
        }
        finally
        {
            _suppressTabNotifications = false;
        }
    }

    public void SelectTab(string tabId, bool notify = true)
    {
        string norm = NormalizeTabId(tabId);
        bool openMods = norm == TabMods;
        _activeTab = openMods ? TabPcPort : norm;

        InfoTabPanel.IsVisible = _activeTab == TabInfo;
        DecompTabPanel.IsVisible = _activeTab == TabDecomp;
        PcPortTabPanel.IsVisible = _activeTab == TabPcPort;

        bool prevSuppress = _suppressTabNotifications;
        _suppressTabNotifications = true;
        try
        {
            if (openMods)
            {
                PortWorkspaceHost.SelectModsTab();
            }
            else if (_activeTab == TabPcPort
                && PortWorkspaceHost.AreConsolePortTabsVisible
                && PortWorkspaceHost.IsModsTabSelected)
            {
                PortWorkspaceHost.SelectDefaultPortTab();
            }
        }
        finally
        {
            _suppressTabNotifications = prevSuppress;
        }

        UpdateTabVisuals();
        if (notify)
        {
            ActiveTabChanged?.Invoke(ActiveTab);
        }
    }

    public static string NormalizeTabId(string? raw)
        => (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "decomp" or "observer" => TabDecomp,
            "pcport" or "pc_port" or "port" => TabPcPort,
            "mods" or "mod" or "moddetail" => TabMods,
            _ => TabInfo
        };

    public ModProjectEntry? GetActiveModProject()
    {
        if (_game is null || _game.Mods.Count == 0) return null;
        return _game.Mods.FirstOrDefault(m => string.Equals(m.Id, _activeModId, StringComparison.OrdinalIgnoreCase))
            ?? _game.Mods[0];
    }

    private ModProjectEntry? GetLaunchablePcModProject()
    {
        if (_game is null || !_game.IsNativePc) return null;
        ModProjectEntry? mod = GetActiveModProject();
        if (mod is null || string.IsNullOrWhiteSpace(mod.ModdedPath) || !Directory.Exists(mod.ModdedPath))
        {
            return null;
        }
        return mod;
    }

    private void RenderHeader()
    {
        if (_game is null) return;

        GameTitleText.Text = _game.DisplayTitle;
        string accentHex = GameLibraryService.GetPlatformAccentHex(_game.Platform);
        PlatformBadgeText.Text = GameLibraryService.FormatPlatformShortBadge(_game.Platform);
        PlatformBadgeBorder.BorderBrush = ParseBrush(accentHex, accentHex);
        if (PublishedGithubBadge is not null)
        {
            PublishedGithubBadge.IsVisible = _game.IsPublishedOnGitHub;
            if (_game.IsPublishedOnGitHub)
            {
                bool finished = _game.IsPlayableOnGitHub;
                PublishedGithubBadge.Background = ParseBrush(finished ? "#422006" : "#064E3B", "#064E3B");
                PublishedGithubBadge.BorderBrush = ParseBrush(finished ? "#FACC15" : "#10B981", "#10B981");
                if (PublishedGithubBadgeText is not null)
                {
                    PublishedGithubBadgeText.Text = finished ? "★ Finished on GitHub" : "Working on GitHub";
                    PublishedGithubBadgeText.Foreground = ParseBrush(finished ? "#FEF08A" : "#6EE7B7", "#6EE7B7");
                }
            }
        }

        var subParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(_game.Metadata?.ReleaseYear))
        {
            subParts.Add(_game.Metadata.ReleaseYear);
        }
        if (!string.IsNullOrWhiteSpace(_game.Metadata?.Developer))
        {
            subParts.Add(_game.Metadata.Developer);
        }
        if (!string.IsNullOrWhiteSpace(_game.Metadata?.Genre))
        {
            subParts.Add(_game.Metadata.Genre);
        }
        if (subParts.Count == 0)
        {
            subParts.Add(GameLibraryService.FormatPlatformDisplayName(_game.Platform));
        }
        HeaderMetaSubtitleText.Text = string.Join(" · ", subParts);

        // Mini 2:3 cover thumbnail + optional Hero backdrop
        Bitmap? miniCover = _game.HasCoverImage && _metadataService is not null
            ? _metadataService.LoadCachedBitmap(_game.CoverImagePath, decodeWidth: 120)
            : null;
        if (miniCover is not null)
        {
            MiniCoverImage.Source = miniCover;
            MiniCoverImage.IsVisible = true;
            MiniCoverFallback.IsVisible = false;
        }
        else
        {
            MiniCoverImage.Source = null;
            MiniCoverImage.IsVisible = false;
            MiniCoverFallback.IsVisible = true;
            MiniCoverFallbackText.Text = BuildMonogram(_game.DisplayTitle);
        }

        string? heroPath = _game.HasHeroImage ? _game.HeroImagePath : null;
        long heroTicks = 0;
        if (!string.IsNullOrWhiteSpace(heroPath))
        {
            try { heroTicks = File.GetLastWriteTimeUtc(heroPath).Ticks; } catch { }
        }

        bool sameDisplayedHero = !string.IsNullOrWhiteSpace(heroPath)
            && HeroBannerImage.Source is not null
            && HeroBannerBackdrop.IsVisible
            && string.Equals(_displayedHeroPath, heroPath, StringComparison.OrdinalIgnoreCase)
            && _displayedHeroWriteTicks == heroTicks;

        if (!sameDisplayedHero)
        {
            int heroGen = ++_heroLoadGen;
            Bitmap? heroBmp = !string.IsNullOrWhiteSpace(heroPath) && _metadataService is not null
                ? _metadataService.TryGetMemoryCachedBitmap(heroPath, decodeWidth: 1920)
                : null;
            if (heroBmp is not null)
            {
                ApplyHeroBannerBitmap(heroBmp, heroPath, heroTicks);
            }
            else
            {
                ApplyHeroBannerBitmap(null);
                if (!string.IsNullOrWhiteSpace(heroPath) && _metadataService is not null)
                {
                    _ = LoadHeroBannerAsync(heroPath, heroTicks, _metadataService, heroGen);
                }
            }
        }

        // Tab badges
        if (_game.HasDecomp)
        {
            TabDecompBadge.IsVisible = true;
            TabDecompBadgeText.Text = _game.HasSourceLeakReference
                ? "SRC"
                : (_game.HasByteMatchReference && _game.Snapshot is null
                    ? "MATCH"
                    : (_game.DecompComplete ? "100%" : $"{_game.DecompPercent:0}%"));
        }
        else
        {
            TabDecompBadge.IsVisible = false;
        }

        if (_game.HasPcPort)
        {
            TabPcPortBadge.IsVisible = true;
            TabPcPortBadgeText.Text = _game.IsNativePc
                ? "PC"
                : (_game.CommunityPort is not null || (_game.Snapshot is null && _game.HasExternalPcPort)
                    ? "PORT"
                    : $"{_game.PcPortPercent:0}%");
        }
        else
        {
            TabPcPortBadge.IsVisible = false;
        }

        UpdateHeaderPrimaryActionButton();
        if (OpenPublishedGitHubBtn is not null)
        {
            string? repoUrl = _game.PublishedRepo?.RepoUrl;
            bool hasRepoUrl = !string.IsNullOrWhiteSpace(repoUrl);
            OpenPublishedGitHubBtn.IsVisible = hasRepoUrl;
            ToolTip.SetTip(OpenPublishedGitHubBtn, hasRepoUrl ? repoUrl : null);
        }
        UpdateBlackBoxCodeDisplay();
        UpdateHeaderProgressStrip();
    }

    public static string? ResolveCommunityPortExePath(CommunityPortEntry? cp)
    {
        if (cp is null || string.IsNullOrWhiteSpace(cp.InstallPath) || !Directory.Exists(cp.InstallPath))
        {
            return null;
        }
        if (!string.IsNullOrWhiteSpace(cp.ExeRelativePath))
        {
            string cand = Path.GetFullPath(Path.Combine(cp.InstallPath, cp.ExeRelativePath));
            if (File.Exists(cand))
            {
                return cand;
            }
        }
        return null;
    }

    public static bool HasLaunchablePreDecompPcPort(UnifiedGameEntry? game)
    {
        if (game is null || game.IsNativePc || game.Snapshot is null || game.DecompComplete)
        {
            return false;
        }

        return PortWorkspaceView.ResolveLaunchableExePath(game.Snapshot) is not null
            || game.PcPortComplete
            || ResolveCommunityPortExePath(game.CommunityPort) is not null;
    }

    public static GameHeaderActionKind ResolveHeaderAction(UnifiedGameEntry? game)
    {
        if (game is null) return GameHeaderActionKind.None;

        if (game.Snapshot is not null)
        {
            if (game.IsNativePc)
            {
                return (game.DecompComplete || game.HasSourceLeakReference)
                    ? GameHeaderActionKind.LaunchGame
                    : GameHeaderActionKind.GenerateDecompPrompt;
            }

            if (!game.DecompComplete)
            {
                return GameHeaderActionKind.GenerateDecompPrompt;
            }

            bool hasBuiltPcPort = PortWorkspaceView.ResolveLaunchableExePath(game.Snapshot) is not null
                || game.PcPortComplete
                || ResolveCommunityPortExePath(game.CommunityPort) is not null;
            return hasBuiltPcPort
                ? GameHeaderActionKind.LaunchGame
                : GameHeaderActionKind.GeneratePcPort;
        }

        if (ResolveCommunityPortExePath(game.CommunityPort) is not null)
        {
            return GameHeaderActionKind.LaunchGame;
        }

        if (game.Mods.Count > 0)
        {
            return GameHeaderActionKind.LaunchGame;
        }

        return GameHeaderActionKind.None;
    }

    private void UpdateHeaderPrimaryActionButton()
    {
        _headerActionKind = ResolveHeaderAction(_game);
        if (HeaderLaunchPcPortBtn is not null)
        {
            bool showLaunchPcPort = HasLaunchablePreDecompPcPort(_game);
            HeaderLaunchPcPortBtn.IsVisible = showLaunchPcPort;
            if (showLaunchPcPort)
            {
                string? exe = (_game?.Snapshot is not null
                        ? PortWorkspaceView.ResolveLaunchableExePath(_game.Snapshot)
                        : null)
                    ?? ResolveCommunityPortExePath(_game?.CommunityPort);
                bool canLaunchPreDecomp = !string.IsNullOrWhiteSpace(exe);
                HeaderLaunchPcPortBtn.IsEnabled = canLaunchPreDecomp;
                HeaderLaunchPcPortBtn.Content = "Launch PC Port";
                HeaderLaunchPcPortBtn.Background = ParseBrush("#1E3A8A", "#1E3A8A");
                HeaderLaunchPcPortBtn.BorderBrush = ParseBrush("#3B82F6", "#3B82F6");
                HeaderLaunchPcPortBtn.Foreground = ParseBrush("#DBEAFE", "#DBEAFE");
                ToolTip.SetTip(
                    HeaderLaunchPcPortBtn,
                    canLaunchPreDecomp
                        ? $"Launch PC port ({Path.GetFileName(exe)})"
                        : "Executable not found — configure path in PC Port tab");
            }
        }
        if (HeaderPrimaryActionBtn is null) return;

        switch (_headerActionKind)
        {
            case GameHeaderActionKind.GenerateDecompPrompt:
                HeaderPrimaryActionBtn.IsVisible = true;
                HeaderPrimaryActionBtn.IsEnabled = _game?.Snapshot is not null;
                HeaderPrimaryActionBtn.Content = "Generate Decomp Prompt";
                HeaderPrimaryActionBtn.Background = ParseBrush("#064E3B", "#064E3B");
                HeaderPrimaryActionBtn.BorderBrush = ParseBrush("#10B981", "#10B981");
                HeaderPrimaryActionBtn.Foreground = ParseBrush("#D1FAE5", "#D1FAE5");
                ToolTip.SetTip(HeaderPrimaryActionBtn, "Copy an autonomous zero-cheat semantic decompilation prompt for this game");
                break;

            case GameHeaderActionKind.GeneratePcPort:
                HeaderPrimaryActionBtn.IsVisible = true;
                HeaderPrimaryActionBtn.IsEnabled = _game?.Snapshot is not null;
                HeaderPrimaryActionBtn.Content = "Generate PC Port";
                HeaderPrimaryActionBtn.Background = ParseBrush("#1E3A8A", "#1E3A8A");
                HeaderPrimaryActionBtn.BorderBrush = ParseBrush("#3B82F6", "#3B82F6");
                HeaderPrimaryActionBtn.Foreground = ParseBrush("#DBEAFE", "#DBEAFE");
                ToolTip.SetTip(HeaderPrimaryActionBtn, "Copy an autonomous PC Port prompt for this game");
                break;

            case GameHeaderActionKind.LaunchGame:
                ModProjectEntry? pcMod = GetLaunchablePcModProject();
                bool canLaunch = _game is not null && (
                    pcMod is not null
                    || (_game.Snapshot is not null && PortWorkspaceView.ResolveLaunchableExePath(_game.Snapshot) is not null)
                    || ResolveCommunityPortExePath(_game.CommunityPort) is not null
                    || (_game.Snapshot is null && _game.Mods.Count > 0));
                HeaderPrimaryActionBtn.IsVisible = true;
                HeaderPrimaryActionBtn.IsEnabled = canLaunch;
                HeaderPrimaryActionBtn.Content = "Launch Game";
                HeaderPrimaryActionBtn.Background = ParseBrush("#065F46", "#065F46");
                HeaderPrimaryActionBtn.BorderBrush = ParseBrush("#10B981", "#10B981");
                HeaderPrimaryActionBtn.Foreground = ParseBrush("#ECFDF5", "#ECFDF5");
                ToolTip.SetTip(
                    HeaderPrimaryActionBtn,
                    pcMod is not null
                        ? $"Launch modded game ({pcMod.ModdedPath})"
                        : (canLaunch
                            ? "Launch the game executable"
                            : "Executable not found — configure path in PC Port tab"));
                break;

            default:
                HeaderPrimaryActionBtn.IsVisible = false;
                break;
        }
    }

    public void ShowHeaderActionFeedback(string message)
    {
        if (HeaderQuickStatusText is null) return;
        HeaderQuickStatusText.Text = message;
        _headerActionFeedbackTimer.Stop();
        _headerActionFeedbackTimer.Start();
    }

    private void OnHeaderLaunchPcPortClicked(object? sender, RoutedEventArgs e)
    {
        if (_game is null) return;

        if (_game.Snapshot is not null && PortWorkspaceView.ResolveLaunchableExePath(_game.Snapshot) is not null)
        {
            if (!PortWorkspaceView.TryLaunchGameExecutable(_game.Snapshot))
            {
                ShowHeaderActionFeedback("Launch failed");
            }
        }
        else if (ResolveCommunityPortExePath(_game.CommunityPort) is { } cpExe)
        {
            try
            {
                PreparedExecutableLaunch launch = PlatformShell.PrepareExecutableLaunch(
                    cpExe,
                    "",
                    Path.GetDirectoryName(cpExe) ?? _game.CommunityPort!.InstallPath);
                var psi = new ProcessStartInfo
                {
                    FileName = launch.FileName,
                    Arguments = launch.Arguments,
                    WorkingDirectory = launch.WorkingDirectory,
                    UseShellExecute = OperatingSystem.IsWindows()
                };
                if (launch.ExtraEnv is not null && !psi.UseShellExecute)
                {
                    foreach ((string k, string v) in launch.ExtraEnv) psi.Environment[k] = v;
                }
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                ShowHeaderActionFeedback($"Launch failed: {ex.Message}");
            }
        }
    }

    private void OnHeaderPrimaryActionClicked(object? sender, RoutedEventArgs e)
    {
        if (_game is null) return;

        switch (_headerActionKind)
        {
            case GameHeaderActionKind.GenerateDecompPrompt:
                if (_game.Snapshot is not null)
                {
                    GenerateDecompPromptRequested?.Invoke(_game.Snapshot);
                }
                break;

            case GameHeaderActionKind.GeneratePcPort:
                if (_game.Snapshot is not null)
                {
                    GeneratePcPortPromptRequested?.Invoke(_game.Snapshot);
                }
                break;

            case GameHeaderActionKind.LaunchGame:
                if (GetLaunchablePcModProject() is { } pcMod)
                {
                    try
                    {
                        ModWorkspaceService.LaunchGame(pcMod, modded: true);
                    }
                    catch (Exception ex)
                    {
                        ShowHeaderActionFeedback($"Launch failed: {ex.Message}");
                    }
                }
                else if (_game.Snapshot is not null)
                {
                    if (!PortWorkspaceView.TryLaunchGameExecutable(_game.Snapshot)
                        && ResolveCommunityPortExePath(_game.CommunityPort) is { } fallbackCpExe)
                    {
                        try
                        {
                            PreparedExecutableLaunch launch = PlatformShell.PrepareExecutableLaunch(
                                fallbackCpExe,
                                "",
                                Path.GetDirectoryName(fallbackCpExe) ?? _game.CommunityPort!.InstallPath);
                            var psi = new ProcessStartInfo
                            {
                                FileName = launch.FileName,
                                Arguments = launch.Arguments,
                                WorkingDirectory = launch.WorkingDirectory,
                                UseShellExecute = OperatingSystem.IsWindows()
                            };
                            if (launch.ExtraEnv is not null && !psi.UseShellExecute)
                            {
                                foreach ((string k, string v) in launch.ExtraEnv) psi.Environment[k] = v;
                            }
                            Process.Start(psi);
                        }
                        catch (Exception ex)
                        {
                            ShowHeaderActionFeedback($"Launch failed: {ex.Message}");
                        }
                    }
                }
                else if (ResolveCommunityPortExePath(_game.CommunityPort) is { } cpExe)
                {
                    try
                    {
                        PreparedExecutableLaunch launch = PlatformShell.PrepareExecutableLaunch(
                            cpExe,
                            "",
                            Path.GetDirectoryName(cpExe) ?? _game.CommunityPort!.InstallPath);
                        var psi = new ProcessStartInfo
                        {
                            FileName = launch.FileName,
                            Arguments = launch.Arguments,
                            WorkingDirectory = launch.WorkingDirectory,
                            UseShellExecute = OperatingSystem.IsWindows()
                        };
                        if (launch.ExtraEnv is not null && !psi.UseShellExecute)
                        {
                            foreach ((string k, string v) in launch.ExtraEnv) psi.Environment[k] = v;
                        }
                        Process.Start(psi);
                    }
                    catch { }
                }
                else if (GetActiveModProject() is { } mod)
                {
                    try { ModWorkspaceService.LaunchGame(mod, modded: true); } catch { }
                }
                break;
        }
    }

    private void ApplyHeroBannerBitmap(Bitmap? bmp, string? path = null, long writeTicks = 0)
    {
        if (HeroBannerBackdrop is null || HeroBannerImage is null) return;
        if (bmp is not null)
        {
            HeroBannerImage.Source = bmp;
            HeroBannerBackdrop.IsVisible = true;
            _displayedHeroPath = path;
            _displayedHeroWriteTicks = writeTicks;
        }
        else
        {
            HeroBannerImage.Source = null;
            HeroBannerBackdrop.IsVisible = false;
            _displayedHeroPath = null;
            _displayedHeroWriteTicks = 0;
        }
    }

    private async Task LoadHeroBannerAsync(string heroPath, long heroTicks, GameMetadataService metadataService, int gen)
    {
        try
        {
            Bitmap? bmp = await metadataService.LoadCachedBitmapAsync(heroPath, decodeWidth: 1920).ConfigureAwait(false);
            if (bmp is null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_heroLoadGen != gen) return;
                ApplyHeroBannerBitmap(bmp, heroPath, heroTicks);
            }, DispatcherPriority.Background);
        }
        catch
        {
        }
    }

    private void PopulateInfoTab(bool sameGame)
    {
        if (_game is null) return;

        // 2:3 Cover Preview
        Bitmap? largeCover = _game.HasCoverImage && _metadataService is not null
            ? _metadataService.LoadCachedBitmap(_game.CoverImagePath, decodeWidth: 440)
            : null;
        if (largeCover is not null)
        {
            InfoCoverImage.Source = largeCover;
            InfoCoverImage.IsVisible = true;
            InfoCoverFallback.IsVisible = false;
        }
        else
        {
            InfoCoverImage.Source = null;
            InfoCoverImage.IsVisible = false;
            InfoCoverFallback.IsVisible = true;
            InfoCoverFallbackText.Text = _game.DisplayTitle;
        }
        InfoCustomCoverBadge.IsVisible = _game.Metadata?.CoverIsCustom == true && _game.HasCoverImage;

        // Form fields (always sync on game switch or when metadata is updated)
        GameMetadataRecord? meta = _game.Metadata;
        MetaDisplayTitleBox.Text = _game.DisplayTitle;
        MetaReleaseDateBox.Text = !string.IsNullOrWhiteSpace(meta?.ReleaseDate)
            ? meta.ReleaseDate
            : (meta?.ReleaseYear ?? "");
        MetaPlatformBox.Text = !string.IsNullOrWhiteSpace(meta?.PlatformLabel)
            ? meta.PlatformLabel
            : GameLibraryService.FormatPlatformDisplayName(_game.Platform);
        MetaDeveloperBox.Text = meta?.Developer ?? "";
        MetaPublisherBox.Text = meta?.Publisher ?? "";
        MetaGenreBox.Text = meta?.Genre ?? "";
        MetaCardLabelBox.Text = meta?.CustomCardLabel ?? "";
        MetaSummaryBox.Text = meta?.Summary ?? "";
        if (!sameGame)
        {
            MetadataSaveStatusText.Text = "";
        }
        OpenWikipediaBtn.IsVisible = !string.IsNullOrWhiteSpace(meta?.WikipediaUrl);
    }

    private void OnOpenPublishedGitHubClicked(object? sender, RoutedEventArgs e)
    {
        string? url = _game?.PublishedRepo?.RepoUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        PlatformShell.OpenUrl(url);
    }

    private void BindDecompTab(Control? platformView)
    {
        if (_game is null) return;

        if (_game.HasSourceLeakReference
            && _game.SourceLeakReference is ReferenceLibraryEntry leakRef
            && !leakRef.IsMissing
            && Directory.Exists(leakRef.Path))
        {
            PlatformViewHost.IsVisible = false;
            DecompEmptyStateBorder.IsVisible = false;
            SourceLeakPanel.IsVisible = true;
            BindSourceLeakExplorer(leakRef);
            UpdateHeaderProgressStrip();
            return;
        }

        SourceLeakPanel.IsVisible = false;

        if (_game.Snapshot is not null && platformView is not null)
        {
            if (!ReferenceEquals(PlatformViewHost.Content, platformView))
            {
                PlatformViewHost.Content = platformView;
            }
            PlatformViewHost.IsVisible = true;
            DecompEmptyStateBorder.IsVisible = false;
        }
        else
        {
            PlatformViewHost.IsVisible = false;
            DecompEmptyStateBorder.IsVisible = true;

            string? externalDecomp = _game.CommunityPort?.AttachedDecompPath
                ?? _game.Mods.Select(m => m.DecompPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p));
            DecompEmptyOpenFolderBtn.IsVisible = !string.IsNullOrWhiteSpace(externalDecomp) && Directory.Exists(externalDecomp);
            DecompEmptyOpenFolderBtn.Tag = externalDecomp;
            DecompEmptyDescText.Text = !string.IsNullOrWhiteSpace(externalDecomp)
                ? $"This game references an external decomp folder ({externalDecomp}) rather than a Kiln semantic/ decomp project."
                : "This entry does not have a Kiln semantic/ decomp workspace yet.";
        }
        UpdateHeaderProgressStrip();
    }

    private void BindSourceLeakExplorer(ReferenceLibraryEntry leakRef)
    {
        string normRoot = Path.GetFullPath(leakRef.Path);
        SourceLeakTitleText.Text = leakRef.Title;
        SourceLeakSummaryText.Text = $"{leakRef.SourceFileCount:N0} source files · {FormatCompactBytes(leakRef.SizeBytes)} · Full reference source already available — no decompilation needed.";
        SourceLeakPathText.Text = normRoot;

        bool rootChanged = !string.Equals(_boundSourceLeakRoot, normRoot, StringComparison.OrdinalIgnoreCase);
        if (rootChanged)
        {
            _boundSourceLeakRoot = normRoot;
            _sourceLeakCurrentDir = normRoot;
            _sourceLeakSelectedFile = null;
            _suppressSourceSearchEvent = true;
            try { SourceLeakSearchBox.Text = ""; }
            finally { _suppressSourceSearchEvent = false; }
        }
        else if (string.IsNullOrWhiteSpace(_sourceLeakCurrentDir) || !Directory.Exists(_sourceLeakCurrentDir))
        {
            _sourceLeakCurrentDir = normRoot;
        }

        PopulateSourceLeakList();

        if (!string.IsNullOrWhiteSpace(_sourceLeakSelectedFile) && File.Exists(_sourceLeakSelectedFile))
        {
            PreviewSourceFile(_sourceLeakSelectedFile);
        }
        else
        {
            string? initialFile = FindDefaultPreviewFile(normRoot);
            if (initialFile is not null)
            {
                PreviewSourceFile(initialFile);
                PopulateSourceLeakList();
            }
            else
            {
                ClearSourcePreview();
            }
        }
    }

    private static string? FindDefaultPreviewFile(string rootDir)
    {
        string[] preferredNames = ["README.txt", "README.md", "ReadMe.txt", "Game01.sln"];
        foreach (string name in preferredNames)
        {
            string cand = Path.Combine(rootDir, name);
            if (File.Exists(cand)) return cand;
        }

        try
        {
            return Directory.EnumerateFiles(rootDir)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(f => !BinaryPreviewExts.Contains(Path.GetExtension(f)));
        }
        catch
        {
            return null;
        }
    }

    private void PopulateSourceLeakList()
    {
        if (SourceLeakListPanel is null || string.IsNullOrWhiteSpace(_boundSourceLeakRoot)) return;
        string currentDir = !string.IsNullOrWhiteSpace(_sourceLeakCurrentDir) && Directory.Exists(_sourceLeakCurrentDir)
            ? _sourceLeakCurrentDir
            : _boundSourceLeakRoot;

        bool atRoot = string.Equals(
            Path.TrimEndingDirectorySeparator(currentDir),
            Path.TrimEndingDirectorySeparator(_boundSourceLeakRoot),
            StringComparison.OrdinalIgnoreCase);

        SourceLeakUpBtn.IsEnabled = !atRoot;
        string relDir = atRoot
            ? "/"
            : "/" + Path.GetRelativePath(_boundSourceLeakRoot, currentDir).Replace('\\', '/');
        SourceLeakCurrentRelText.Text = relDir;

        SourceLeakListPanel.Children.Clear();
        string query = (SourceLeakSearchBox.Text ?? "").Trim();

        try
        {
            if (query.Length >= 2)
            {
                var matchedDirs = new List<string>();
                var matchedFiles = new List<string>();
                SearchSourceTreeReadOnly(currentDir, query, matchedDirs, matchedFiles, maxResults: 150);

                foreach (string dir in matchedDirs)
                {
                    string rel = Path.GetRelativePath(currentDir, dir).Replace('\\', '/');
                    SourceLeakListPanel.Children.Add(BuildSourceDirectoryRow(dir, rel));
                }

                foreach (string file in matchedFiles)
                {
                    string rel = Path.GetRelativePath(currentDir, file).Replace('\\', '/');
                    SourceLeakListPanel.Children.Add(BuildSourceFileRow(file, rel));
                }

                if (matchedDirs.Count == 0 && matchedFiles.Count == 0)
                {
                    SourceLeakListPanel.Children.Add(new TextBlock
                    {
                        Text = $"No matches for \"{query}\" in {relDir}.",
                        FontSize = 11.5,
                        Foreground = ParseBrush("#64748B", "#64748B"),
                        Margin = new Thickness(6, 10)
                    });
                }
            }
            else
            {
                IEnumerable<string> dirs = Directory.EnumerateDirectories(currentDir)
                    .Where(d => !SourceLeakSkipDirs.Contains(Path.GetFileName(d)))
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

                IEnumerable<string> files = Directory.EnumerateFiles(currentDir)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

                if (query.Length == 1)
                {
                    dirs = dirs.Where(d => Path.GetFileName(d).Contains(query, StringComparison.OrdinalIgnoreCase));
                    files = files.Where(f => Path.GetFileName(f).Contains(query, StringComparison.OrdinalIgnoreCase));
                }

                foreach (string dir in dirs)
                {
                    SourceLeakListPanel.Children.Add(BuildSourceDirectoryRow(dir, Path.GetFileName(dir)));
                }

                foreach (string file in files)
                {
                    SourceLeakListPanel.Children.Add(BuildSourceFileRow(file, Path.GetFileName(file)));
                }

                if (SourceLeakListPanel.Children.Count == 0)
                {
                    SourceLeakListPanel.Children.Add(new TextBlock
                    {
                        Text = "Folder is empty.",
                        FontSize = 11.5,
                        Foreground = ParseBrush("#64748B", "#64748B"),
                        Margin = new Thickness(6, 10)
                    });
                }
            }
        }
        catch (Exception ex)
        {
            SourceLeakListPanel.Children.Add(new TextBlock
            {
                Text = $"Unable to read folder: {ex.Message}",
                FontSize = 11.5,
                Foreground = ParseBrush("#F87171", "#F87171"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 10)
            });
        }
    }

    private static void SearchSourceTreeReadOnly(
        string rootDir,
        string query,
        List<string> matchedDirs,
        List<string> matchedFiles,
        int maxResults)
    {
        var queue = new Queue<string>();
        queue.Enqueue(rootDir);

        while (queue.Count > 0 && (matchedDirs.Count + matchedFiles.Count) < maxResults)
        {
            string dir = queue.Dequeue();
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(dir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(sub);
                    if (SourceLeakSkipDirs.Contains(name)) continue;
                    if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedDirs.Add(sub);
                        if (matchedDirs.Count + matchedFiles.Count >= maxResults) return;
                    }
                    queue.Enqueue(sub);
                }

                foreach (string file in Directory.EnumerateFiles(dir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    if (Path.GetFileName(file).Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedFiles.Add(file);
                        if (matchedDirs.Count + matchedFiles.Count >= maxResults) return;
                    }
                }
            }
            catch
            {
            }
        }
    }

    private Control BuildSourceDirectoryRow(string fullDir, string label)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        row.Children.Add(new Border
        {
            Background = ParseBrush("#2A1F0D", "#2A1F0D"),
            BorderBrush = ParseBrush("#92400E", "#92400E"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "DIR",
                FontSize = 9,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush("#FCD34D", "#FCD34D")
            },
            [Grid.ColumnProperty] = 0
        });
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = 1
        });
        row.Children.Add(new TextBlock
        {
            Text = "›",
            FontSize = 13,
            Foreground = ParseBrush("#64748B", "#64748B"),
            Margin = new Thickness(6, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = 2
        });

        var btn = new Button
        {
            Background = ParseBrush("#0F131C", "#0F131C"),
            BorderBrush = ParseBrush("#1E2433", "#1E2433"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = row
        };
        btn.Click += (_, _) =>
        {
            _sourceLeakCurrentDir = fullDir;
            _suppressSourceSearchEvent = true;
            try { SourceLeakSearchBox.Text = ""; }
            finally { _suppressSourceSearchEvent = false; }
            PopulateSourceLeakList();
        };
        return btn;
    }

    private Control BuildSourceFileRow(string fullFile, string label)
    {
        bool selected = string.Equals(_sourceLeakSelectedFile, fullFile, StringComparison.OrdinalIgnoreCase);
        string ext = Path.GetExtension(fullFile).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(ext)) ext = "FILE";
        if (ext.Length > 5) ext = ext[..5];

        (string bgHex, string fgHex) = ext switch
        {
            "C" or "CPP" or "CC" or "CXX" => ("#064E3B", "#6EE7B7"),
            "H" or "HPP" or "HXX" or "INL" => ("#1E3A8A", "#93C5FD"),
            "SLN" or "VCPRO" or "CMAKE" => ("#241738", "#D8B4FE"),
            _ => ("#1E2230", "#94A3B8")
        };

        long sizeBytes = 0;
        try { sizeBytes = new FileInfo(fullFile).Length; } catch { }

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        row.Children.Add(new Border
        {
            Background = ParseBrush(bgHex, "#1E2230"),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1),
            Margin = new Thickness(0, 0, 8, 0),
            MinWidth = 34,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = ext,
                FontSize = 8.5,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush(fgHex, "#94A3B8"),
                HorizontalAlignment = HorizontalAlignment.Center
            },
            [Grid.ColumnProperty] = 0
        });
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
            FontSize = 11.5,
            Foreground = ParseBrush(selected ? "#FFFFFF" : "#E2E8F0", "#E2E8F0"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = 1
        });
        row.Children.Add(new TextBlock
        {
            Text = FormatCompactBytes(sizeBytes),
            FontSize = 10,
            Foreground = ParseBrush("#64748B", "#64748B"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = 2
        });

        var btn = new Button
        {
            Background = selected ? ParseBrush("#172554", "#172554") : Brushes.Transparent,
            BorderBrush = selected ? ParseBrush("#3B82F6", "#3B82F6") : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = row
        };
        btn.Click += (_, _) =>
        {
            PreviewSourceFile(fullFile);
            PopulateSourceLeakList();
        };
        return btn;
    }

    private void ClearSourcePreview()
    {
        _sourceLeakSelectedFile = null;
        SourcePreviewFileText.Text = "Select a source file to preview";
        SourcePreviewMetaText.Text = "Read-only preview · double-click or use 'Open in Editor ↗' for external tools";
        SourcePreviewNoticeBorder.IsVisible = false;
        SourcePreviewTextBox.Text = "";
        SourcePreviewOpenEditorBtn.IsEnabled = false;
        SourcePreviewRevealBtn.IsEnabled = false;
        SourcePreviewCopyBtn.IsEnabled = false;
    }

    private void PreviewSourceFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            ClearSourcePreview();
            return;
        }

        _sourceLeakSelectedFile = filePath;
        SourcePreviewOpenEditorBtn.IsEnabled = true;
        SourcePreviewRevealBtn.IsEnabled = true;
        SourcePreviewCopyBtn.IsEnabled = true;

        string rel = !string.IsNullOrWhiteSpace(_boundSourceLeakRoot)
            ? Path.GetRelativePath(_boundSourceLeakRoot, filePath).Replace('\\', '/')
            : Path.GetFileName(filePath);
        SourcePreviewFileText.Text = rel;

        long fileSize = 0;
        try { fileSize = new FileInfo(filePath).Length; } catch { }

        string ext = Path.GetExtension(filePath);
        if (BinaryPreviewExts.Contains(ext))
        {
            SourcePreviewMetaText.Text = $"{FormatCompactBytes(fileSize)} · Binary asset";
            SourcePreviewNoticeBorder.IsVisible = true;
            SourcePreviewNoticeText.Text = "Binary file — click 'Open in Editor ↗' or 'Reveal' to inspect externally.";
            SourcePreviewTextBox.Text = "";
            return;
        }

        const int maxPreviewBytes = 256 * 1024;
        try
        {
            byte[] buffer;
            int bytesRead;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int toRead = (int)Math.Min(maxPreviewBytes, fs.Length);
                buffer = new byte[toRead];
                bytesRead = fs.Read(buffer, 0, toRead);
            }

            int probeLen = Math.Min(bytesRead, 4096);
            bool looksBinary = false;
            for (int i = 0; i < probeLen; i++)
            {
                if (buffer[i] == 0)
                {
                    looksBinary = true;
                    break;
                }
            }

            if (looksBinary)
            {
                SourcePreviewMetaText.Text = $"{FormatCompactBytes(fileSize)} · Binary file";
                SourcePreviewNoticeBorder.IsVisible = true;
                SourcePreviewNoticeText.Text = "Binary file — click 'Open in Editor ↗' or 'Reveal' to inspect externally.";
                SourcePreviewTextBox.Text = "";
                return;
            }

            string text = DecodeTextBuffer(buffer, bytesRead).Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = text.Split('\n');
            int lineDigits = Math.Max(3, lines.Length.ToString(CultureInfo.InvariantCulture).Length);
            var formatted = new StringBuilder(text.Length + lines.Length * (lineDigits + 4));
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0) formatted.Append('\n');
                formatted.Append((i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(lineDigits));
                formatted.Append(" │ ");
                formatted.Append(lines[i]);
            }

            bool truncated = fileSize > maxPreviewBytes;
            SourcePreviewMetaText.Text = truncated
                ? $"{FormatCompactBytes(fileSize)} · showing first {lines.Length:N0} lines (256 KB cap)"
                : $"{FormatCompactBytes(fileSize)} · {lines.Length:N0} line(s)";
            SourcePreviewNoticeBorder.IsVisible = truncated;
            if (truncated)
            {
                SourcePreviewNoticeText.Text = "Large file truncated at 256 KB — click 'Open in Editor ↗' to view the full file.";
            }
            SourcePreviewTextBox.Text = formatted.ToString();
        }
        catch (Exception ex)
        {
            SourcePreviewMetaText.Text = FormatCompactBytes(fileSize);
            SourcePreviewNoticeBorder.IsVisible = true;
            SourcePreviewNoticeText.Text = $"Unable to read file: {ex.Message}";
            SourcePreviewTextBox.Text = "";
        }
    }

    private static string DecodeTextBuffer(byte[] buffer, int length)
    {
        if (length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(buffer, 3, length - 3);
        }
        if (length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(buffer, 2, length - 2);
        }
        if (length >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(buffer, 2, length - 2);
        }
        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    private static string FormatCompactBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.0} GB";
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes} B";
    }

    private void OnSourceLeakUpClicked(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_boundSourceLeakRoot) || string.IsNullOrWhiteSpace(_sourceLeakCurrentDir)) return;
        string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_sourceLeakCurrentDir));
        if (string.IsNullOrWhiteSpace(parent)) return;

        string normRoot = Path.GetFullPath(_boundSourceLeakRoot).TrimEnd(Path.DirectorySeparatorChar);
        string normParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar);
        if (normParent.Length < normRoot.Length)
        {
            _sourceLeakCurrentDir = _boundSourceLeakRoot;
        }
        else
        {
            _sourceLeakCurrentDir = parent;
        }
        PopulateSourceLeakList();
    }

    private void OnSourceLeakSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressSourceSearchEvent) return;
        PopulateSourceLeakList();
    }

    private void OnSourceLeakOpenExplorerClicked(object? sender, RoutedEventArgs e)
    {
        if (_game?.SourceLeakReference is { Path: string p })
        {
            OpenFolderInExplorer(p);
        }
    }

    private void OnSourceLeakOpenReferenceClicked(object? sender, RoutedEventArgs e)
    {
        if (_game?.SourceLeakReference is { } refEntry)
        {
            OpenReferenceRequested?.Invoke(refEntry);
        }
    }

    private async void OnSourceLeakCopyPathClicked(object? sender, RoutedEventArgs e)
    {
        if (_game?.SourceLeakReference is not { Path: string p } || string.IsNullOrWhiteSpace(p)) return;
        if (await CopyPathToClipboardAsync(p))
        {
            ShowHeaderActionFeedback("Copied source folder path ✓");
        }
    }

    private async void OnSourcePreviewCopyPathClicked(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_sourceLeakSelectedFile)) return;
        if (await CopyPathToClipboardAsync(_sourceLeakSelectedFile))
        {
            ShowHeaderActionFeedback("Copied file path ✓");
        }
    }

    private void OnSourcePreviewRevealClicked(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_sourceLeakSelectedFile) || !File.Exists(_sourceLeakSelectedFile)) return;
        PlatformShell.RevealFile(_sourceLeakSelectedFile);
    }

    private void OnSourcePreviewOpenEditorClicked(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_sourceLeakSelectedFile) || !File.Exists(_sourceLeakSelectedFile)) return;
        PlatformShell.OpenFile(_sourceLeakSelectedFile);
    }

    private async Task<bool> CopyPathToClipboardAsync(string text)
    {
        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is null) return false;
            await top.Clipboard.SetTextAsync(text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void BindPcPortTab(bool sameGame)
    {
        if (_game is null) return;

        if (_game.Snapshot is not null)
        {
            PortWorkspaceHost.IsVisible = true;
            PcPortEmptyStateBorder.IsVisible = false;
            PortWorkspaceHost.Bind(_game.Snapshot, preserveSubTab: sameGame);
            PortWorkspaceHost.BindMods(_registry, GetActiveModProject(), hasVanillaPage: true, canPrepareMod: true);
        }
        else if (_game.Mods.Count > 0)
        {
            PortWorkspaceHost.IsVisible = true;
            PcPortEmptyStateBorder.IsVisible = false;
            PortWorkspaceHost.BindModsOnly(_registry, GetActiveModProject()!);
        }
        else
        {
            PortWorkspaceHost.IsVisible = false;
            PcPortEmptyStateBorder.IsVisible = true;
            PcPortEmptyActionsPanel.Children.Clear();

            if (_game.CommunityPort is CommunityPortEntry cp)
            {
                PcPortEmptyTitleText.Text = $"Community Port: {cp.Title}";
                string tierLabel = string.Equals(cp.PortTier, CommunityPortTierIds.OfficialSdk, StringComparison.OrdinalIgnoreCase)
                    ? "Official Mod SDK"
                    : "Bare-Bones Recomp";
                PcPortEmptyDescText.Text = $"{tierLabel} · {cp.InstallPath}";

                if (Directory.Exists(cp.InstallPath))
                {
                    var openBtn = new Button
                    {
                        Classes = { "secondaryPillBtn" },
                        Content = "Open Port Folder"
                    };
                    openBtn.Click += (_, _) => OpenFolderInExplorer(cp.InstallPath);
                    PcPortEmptyActionsPanel.Children.Add(openBtn);
                }

                var spawnBtn = new Button
                {
                    Classes = { "primaryPillBtn" },
                    Content = "Spawn Mod from Port…"
                };
                spawnBtn.Click += (_, _) => SpawnModFromCommunityPortRequested?.Invoke(cp);
                PcPortEmptyActionsPanel.Children.Add(spawnBtn);
            }
            else
            {
                PcPortEmptyTitleText.Text = "No Kiln PC Port linked";
                PcPortEmptyDescText.Text = "This game is currently tracked through its Mod workspace. You can register a community port/recomp or connect its base game.";

                var regBtn = new Button
                {
                    Classes = { "secondaryPillBtn" },
                    Content = "Register Community Port…"
                };
                regBtn.Click += (_, _) => RegisterCommunityPortRequested?.Invoke();
                PcPortEmptyActionsPanel.Children.Add(regBtn);

                var connectBtn = new Button
                {
                    Classes = { "primaryPillBtn" },
                    Content = "Connect Game / ROM…"
                };
                connectBtn.Click += (_, _) => ConnectGameRequested?.Invoke();
                PcPortEmptyActionsPanel.Children.Add(connectBtn);
            }
        }
        UpdateHeaderProgressStrip();
    }

    private void UpdateTabVisuals()
    {
        SetTabButtonState(TabInfoBtn, _activeTab == TabInfo, "#38BDF8");
        SetTabButtonState(TabDecompBtn, _activeTab == TabDecomp, "#10B981");
        SetTabButtonState(TabPcPortBtn, _activeTab == TabPcPort, "#3B82F6");
        UpdateHeaderProgressStrip();
    }

    private void UpdateHeaderProgressStrip()
    {
        if (HeaderProgressStrip is null
            || HeaderProgressLabelText is null
            || HeaderProgressValueText is null
            || HeaderProgressBarHost is null)
        {
            return;
        }

        if (_activeTab == TabDecomp && _game?.Snapshot is not null && !IsSourceLeakPanelVisible)
        {
            string? hubRoot = _registry?.GolemRoot;
            DecompPaceTrackerService.RecordSample(hubRoot, _game.Snapshot);
            DecompPaceStats? livePace = DecompPaceTrackerService.ComputeLivePace(hubRoot, _game.Snapshot);
            DecompTimeProgress prog = DecompProgressEstimator.Compute(_game.Snapshot, livePace);
            double overallPct = prog.Percent;
            string colorHex = overallPct >= 90.0 ? "#10B981" : (overallPct >= 50.0 ? "#38BDF8" : "#F59E0B");
            IBrush pctBrush = ParseBrush(colorHex, "#38BDF8");
            HeaderProgressLabelText.Text = "SEMANTIC DECOMPILATION PROGRESS";
            HeaderProgressValueText.Text = prog.IsComplete
                ? $"{overallPct:0.0}% ({prog.CompleteStages} of {prog.TotalStages} stages complete)"
                : (overallPct <= 0.0
                    ? $"0.0% (~{DecompProgressEstimator.FormatDuration(prog.TotalMinutes)} est. · 0/{prog.TotalStages} stages)"
                    : $"{overallPct:0.0}% (~{DecompProgressEstimator.FormatDuration(prog.EarnedMinutes)} / ~{DecompProgressEstimator.FormatDuration(prog.TotalMinutes)} est. · {prog.CompleteStages}/{prog.TotalStages} stages)");
            HeaderProgressValueText.Foreground = pctBrush;
            ToolTip.SetTip(HeaderProgressStrip, string.IsNullOrWhiteSpace(prog.BreakdownSummary) ? null : prog.BreakdownSummary);
            HeaderProgressBarHost.Children.Clear();
            HeaderProgressBarHost.Children.Add(BuildHeaderProgressBar(overallPct, pctBrush, 7));
            HeaderProgressStrip.IsVisible = true;
            return;
        }

        if (_activeTab == TabPcPort && _game?.Snapshot is not null && PortWorkspaceHost.IsVisible)
        {
            var summary = PortWorkspaceHost.GetHeaderProgressSummary();
            if (summary.Visible)
            {
                IBrush brush = ParseBrush(summary.ColorHex, "#38BDF8");
                HeaderProgressLabelText.Text = summary.Label;
                HeaderProgressValueText.Text = summary.Value;
                HeaderProgressValueText.Foreground = brush;
                HeaderProgressBarHost.Children.Clear();
                HeaderProgressBarHost.Children.Add(BuildHeaderProgressBar(summary.Percent, brush, 7));
                HeaderProgressStrip.IsVisible = true;
                return;
            }
        }

        HeaderProgressStrip.IsVisible = false;
    }

    private static Border BuildHeaderProgressBar(double pct, IBrush fill, double height)
    {
        double clamped = Math.Clamp(pct, 0.0, 100.0);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions($"{clamped:0.##}*,{Math.Max(0, 100.0 - clamped):0.##}*")
        };
        if (clamped > 0.0)
        {
            var fillBorder = new Border
            {
                Background = fill,
                CornerRadius = new CornerRadius(height / 2.0)
            };
            Grid.SetColumn(fillBorder, 0);
            grid.Children.Add(fillBorder);
        }

        return new Border
        {
            Background = ParseBrush("#252834", "#252834"),
            CornerRadius = new CornerRadius(height / 2.0),
            Height = height,
            ClipToBounds = true,
            Child = grid
        };
    }

    private static void SetTabButtonState(Button? btn, bool active, string accentHex)
    {
        if (btn is null) return;
        btn.Classes.Set("active", active);
        btn.BorderBrush = active ? ParseBrush(accentHex, accentHex) : Brushes.Transparent;
        btn.Foreground = active ? ParseBrush("#FFFFFF", "#FFFFFF") : ParseBrush("#94A3B8", "#94A3B8");
    }

    public void ApplyMetadataFromForm()
    {
        if (_game is null || _metadataService is null) return;

        GameMetadataRecord rec = _metadataService.GetOrCreate(_game.GameKey);
        string titleInput = (MetaDisplayTitleBox.Text ?? "").Trim();
        string cleanedRaw = GameLibraryService.CleanDisplayTitle(_game.RawTitle);
        rec.DisplayTitle = string.IsNullOrWhiteSpace(titleInput)
            || string.Equals(titleInput, _game.RawTitle, StringComparison.Ordinal)
            || string.Equals(titleInput, cleanedRaw, StringComparison.Ordinal)
            ? null
            : titleInput;

        string relInput = (MetaReleaseDateBox.Text ?? "").Trim();
        rec.ReleaseDate = string.IsNullOrWhiteSpace(relInput) ? null : relInput;
        rec.ReleaseYear = ExtractYearFromDateString(relInput);

        string platInput = (MetaPlatformBox.Text ?? "").Trim();
        rec.PlatformLabel = string.IsNullOrWhiteSpace(platInput) ? null : platInput;

        rec.Developer = NullIfBlank(MetaDeveloperBox.Text);
        rec.Publisher = NullIfBlank(MetaPublisherBox.Text);
        rec.Genre = NullIfBlank(MetaGenreBox.Text);
        rec.CustomCardLabel = NullIfBlank(MetaCardLabelBox.Text);
        rec.Summary = NullIfBlank(MetaSummaryBox.Text);
        rec.MetadataIsCustom = true;

        _metadataService.SaveRecord(rec);
        _game.Metadata = rec;

        RenderHeader();
        MetadataSaveStatusText.Foreground = ParseBrush("#6EE7B7", "#6EE7B7");
        MetadataSaveStatusText.Text = "Saved ✓";
        _saveClearTimer.Stop();
        _saveClearTimer.Start();

        MetadataChanged?.Invoke();
    }

    private static string? ExtractYearFromDateString(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(input, @"\b(19\d{2}|20\d{2})\b");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string? NullIfBlank(string? s)
        => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private void OnGameTabClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tabId })
        {
            SelectTab(tabId);
        }
    }

    private void OnSaveMetadataClicked(object? sender, RoutedEventArgs e)
        => ApplyMetadataFromForm();

    private async void OnUploadCustomCoverClicked(object? sender, RoutedEventArgs e)
    {
        if (_game is null || _metadataService is null) return;
        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is null) return;

            IReadOnlyList<IStorageFile> picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Upload Custom Cover for {_game.DisplayTitle} (2:3 recommended)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Image Files") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"] }
                ]
            });
            if (picked.Count == 0) return;

            string? path = picked[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;

            GameMetadataRecord updated = _metadataService.ImportCustomCover(_game.GameKey, path);
            _game.Metadata = updated;
            _game.CoverImagePath = _metadataService.ResolveMediaPath(updated.CoverFileName);

            InfoScrapeStatusText.IsVisible = true;
            InfoScrapeStatusText.Foreground = ParseBrush("#6EE7B7", "#6EE7B7");
            InfoScrapeStatusText.Text = "Custom cover applied ✓";

            RenderHeader();
            PopulateInfoTab(sameGame: true);
            MetadataChanged?.Invoke();
        }
        catch (Exception ex)
        {
            InfoScrapeStatusText.IsVisible = true;
            InfoScrapeStatusText.Foreground = ParseBrush("#F87171", "#F87171");
            InfoScrapeStatusText.Text = ex.Message;
        }
    }

    private void OnClearInfoClicked(object? sender, RoutedEventArgs e)
    {
        if (_game is null || _metadataService is null) return;
        GameMetadataRecord rec = _metadataService.ClearGameInfo(_game.GameKey);
        _game.Metadata = rec;
        _game.CoverImagePath = null;
        _game.HeroImagePath = null;
        InfoScrapeStatusText.IsVisible = true;
        InfoScrapeStatusText.Foreground = ParseBrush("#CBD5E1", "#CBD5E1");
        InfoScrapeStatusText.Text = "Info & cover cleared. Won't auto-scrape unless you run a manual scrape.";
        RenderHeader();
        PopulateInfoTab(sameGame: false);
        MetadataChanged?.Invoke();
    }

    private void OnOpenWikipediaClicked(object? sender, RoutedEventArgs e)
    {
        string? url = _game?.Metadata?.WikipediaUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        PlatformShell.OpenUrl(url);
    }

    private void OnOpenCoverPickerClicked(object? sender, RoutedEventArgs e)
    {
        if (_game is null) return;
        CoverPickerOverlay.IsVisible = true;
        CoverPickerSearchBox.Text = SteamGridDbService.CleanTitleForSearch(_game.DisplayTitle);
        CoverPickerGridPanel.Children.Clear();
        _pickerCandidates.Clear();
        CoverPickerMatchCombo.Items.Clear();

        if (string.IsNullOrWhiteSpace(_registry.GetSteamGridDbApiKey()))
        {
            CoverPickerStatusText.Foreground = ParseBrush("#FCD34D", "#FCD34D");
            CoverPickerStatusText.Text = "Add your free SteamGridDB API key in Settings → Library & Metadata first.";
            return;
        }

        _ = SearchCoverPickerAsync(CoverPickerSearchBox.Text ?? "");
    }

    private void OnCloseCoverPickerClicked(object? sender, RoutedEventArgs e)
    {
        _pickerCts?.Cancel();
        CoverPickerOverlay.IsVisible = false;
    }

    private void OnCoverPickerSearchClicked(object? sender, RoutedEventArgs e)
    {
        string q = (CoverPickerSearchBox.Text ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(q))
        {
            _ = SearchCoverPickerAsync(q);
        }
    }

    private async Task SearchCoverPickerAsync(string query)
    {
        string apiKey = _registry.GetSteamGridDbApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            CoverPickerStatusText.Foreground = ParseBrush("#FCD34D", "#FCD34D");
            CoverPickerStatusText.Text = "SteamGridDB API key is not configured in Settings.";
            return;
        }

        _pickerCts?.Cancel();
        _pickerCts?.Dispose();
        _pickerCts = new CancellationTokenSource();
        CancellationToken ct = _pickerCts.Token;

        CoverPickerStatusText.Foreground = ParseBrush("#CBD5E1", "#CBD5E1");
        CoverPickerStatusText.Text = $"Searching SteamGridDB for \"{query}\"…";
        CoverPickerGridPanel.Children.Clear();

        try
        {
            _pickerCandidates = await SteamGridDbService.SearchGamesAsync(apiKey, query, ct);
            _loadingPicker = true;
            try
            {
                CoverPickerMatchCombo.Items.Clear();
                foreach (SteamGridDbGameCandidate c in _pickerCandidates)
                {
                    CoverPickerMatchCombo.Items.Add(new ComboBoxItem
                    {
                        Tag = c.Id,
                        Content = $"{c.Name} (#{c.Id})"
                    });
                }
                if (_pickerCandidates.Count > 0)
                {
                    CoverPickerMatchCombo.SelectedIndex = 0;
                }
            }
            finally
            {
                _loadingPicker = false;
            }

            if (_pickerCandidates.Count == 0)
            {
                CoverPickerStatusText.Foreground = ParseBrush("#FCD34D", "#FCD34D");
                CoverPickerStatusText.Text = $"No games found on SteamGridDB matching \"{query}\". Try editing the search query.";
                return;
            }

            await LoadPickerGridsForGameAsync(_pickerCandidates[0].Id, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            CoverPickerStatusText.Foreground = ParseBrush("#F87171", "#F87171");
            CoverPickerStatusText.Text = ex.Message;
        }
    }

    private void OnCoverPickerMatchChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingPicker) return;
        if (CoverPickerMatchCombo?.SelectedItem is ComboBoxItem { Tag: int gameId })
        {
            _pickerCts?.Cancel();
            _pickerCts?.Dispose();
            _pickerCts = new CancellationTokenSource();
            _ = LoadPickerGridsForGameAsync(gameId, _pickerCts.Token);
        }
    }

    private async Task LoadPickerGridsForGameAsync(int gameId, CancellationToken ct)
    {
        string apiKey = _registry.GetSteamGridDbApiKey();
        if (string.IsNullOrWhiteSpace(apiKey)) return;

        CoverPickerGridPanel.Children.Clear();
        CoverPickerStatusText.Foreground = ParseBrush("#CBD5E1", "#CBD5E1");
        CoverPickerStatusText.Text = "Loading 2:3 covers…";

        try
        {
            List<SteamGridDbArtworkItem> grids = await SteamGridDbService.GetGridsForGameAsync(apiKey, gameId, ct);
            if (grids.Count == 0)
            {
                CoverPickerStatusText.Foreground = ParseBrush("#FCD34D", "#FCD34D");
                CoverPickerStatusText.Text = "No grids found for this SteamGridDB game.";
                return;
            }

            CoverPickerStatusText.Foreground = ParseBrush("#94A3B8", "#94A3B8");
            CoverPickerStatusText.Text = $"Showing {Math.Min(18, grids.Count)} cover(s). Click any cover to apply.";

            foreach (SteamGridDbArtworkItem item in grids.Take(18))
            {
                if (ct.IsCancellationRequested) break;
                Control placeholder = CreatePickerThumbCard(gameId, item, ct);
                CoverPickerGridPanel.Children.Add(placeholder);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            CoverPickerStatusText.Foreground = ParseBrush("#F87171", "#F87171");
            CoverPickerStatusText.Text = ex.Message;
        }
    }

    private Control CreatePickerThumbCard(int sgdbGameId, SteamGridDbArtworkItem item, CancellationToken ct)
    {
        var img = new Image
        {
            Width = 112,
            Height = 168, // Exact 2:3 thumbnail
            Stretch = Stretch.UniformToFill
        };
        RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);

        var thumbContainer = new Grid
        {
            Width = 112,
            Height = 168,
            Background = ParseBrush("#161A26", "#161A26"),
            ClipToBounds = true,
            Children = { img }
        };

        var card = new Border
        {
            Classes = { "gameCoverSurface" },
            Margin = new Thickness(1),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = new StackPanel
            {
                Children =
                {
                    thumbContainer,
                    new TextBlock
                    {
                        Text = $"{item.Width}×{item.Height}",
                        FontSize = 10,
                        Foreground = ParseBrush("#94A3B8", "#94A3B8"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(4, 4)
                    }
                }
            }
        };

        var frame = new Border
        {
            Classes = { "gameCoverFrame" },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            IsHitTestVisible = false
        };

        var btn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            Margin = new Thickness(0, 0, 10, 10),
            Content = new Panel { Children = { card, frame } }
        };
        btn.Click += async (_, _) =>
        {
            if (_game is null || _metadataService is null) return;
            try
            {
                CoverPickerStatusText.Foreground = ParseBrush("#CBD5E1", "#CBD5E1");
                CoverPickerStatusText.Text = "Downloading full-resolution cover…";
                (byte[] bytes, string ext) = await SteamGridDbService.DownloadImageBytesAsync(item.Url, CancellationToken.None);
                GameMetadataRecord rec = _metadataService.SaveScrapedCoverBytes(_game.GameKey, bytes, ext, markAsCustom: true);
                rec.SteamGridDbGameId = sgdbGameId;
                _metadataService.SaveRecord(rec);
                _game.Metadata = rec;
                _game.CoverImagePath = _metadataService.ResolveMediaPath(rec.CoverFileName);

                CoverPickerOverlay.IsVisible = false;
                InfoScrapeStatusText.IsVisible = true;
                InfoScrapeStatusText.Foreground = ParseBrush("#6EE7B7", "#6EE7B7");
                InfoScrapeStatusText.Text = "Cover applied from SteamGridDB ✓";

                RenderHeader();
                PopulateInfoTab(sameGame: true);
                MetadataChanged?.Invoke();
            }
            catch (Exception ex)
            {
                CoverPickerStatusText.Foreground = ParseBrush("#F87171", "#F87171");
                CoverPickerStatusText.Text = ex.Message;
            }
        };

        _ = Task.Run(async () =>
        {
            try
            {
                string thumbUrl = !string.IsNullOrWhiteSpace(item.ThumbUrl) ? item.ThumbUrl : item.Url;
                (byte[] bytes, _) = await SteamGridDbService.DownloadImageBytesAsync(thumbUrl, ct).ConfigureAwait(false);
                using var ms = new MemoryStream(bytes, writable: false);
                Bitmap bmp = Bitmap.DecodeToWidth(ms, 224);
                await Dispatcher.UIThread.InvokeAsync(() => img.Source = bmp);
            }
            catch
            {
            }
        }, ct);

        return btn;
    }

    private void OnDecompEmptyOpenFolderClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string dir })
        {
            OpenFolderInExplorer(dir);
        }
    }

    private void OnDecompEmptyConnectGameClicked(object? sender, RoutedEventArgs e)
        => ConnectGameRequested?.Invoke();

    private static void OpenFolderInExplorer(string dir)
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

    private void OnBlackBoxQuarantinedPillClicked(object? sender, RoutedEventArgs e)
    {
        if (_game is null || _game.Snapshot is null || _game.HasSourceLeakReference)
        {
            return;
        }
        SelectTab(TabDecomp);
        if (PlatformViewHost.Content is KfCanvasView kf)
        {
            kf.SelectStep(1, userInitiated: true);
        }
        else if (PlatformViewHost.Content is ICanvasHost host)
        {
            host.CanvasView.SelectStep(1, userInitiated: true);
        }
    }

    private void UpdateBlackBoxCodeDisplay()
    {
        if (BlackBoxCodePanel is null || BlackBoxCodeSizeText is null || _game is null)
        {
            return;
        }

        int gen = ++_codeSizeLoadGen;
        UnifiedGameEntry game = _game;
        GameCanvasSnapshot? snap = game.Snapshot;

        if (snap is { TotalCodeBytes: > 0, IsCodeSizeEstimated: false })
        {
            bool showRatio = snap.Appraisal is { IsExamined: true };
            long liftedBytes = showRatio ? Math.Clamp(snap.Appraisal!.LiftedCodeBytes, 0, snap.TotalCodeBytes) : 0;
            long quarantinedBytes = snap.Appraisal?.SdkCodeBytes > 0 ? snap.Appraisal.SdkCodeBytes : 0;
            long fullBytes = ComputeFullBinaryBytesForDisplay(snap.TotalCodeBytes, snap.Appraisal);
            string tip = BuildRichBlackBoxTooltip(snap.TotalCodeBytes, liftedBytes, showRatio, isEstimated: false, snap.CodeSizeEstimateNote ?? "Measured from decomp", snap.Appraisal);
            SetBlackBoxCodeDisplay(snap.TotalCodeBytes, liftedBytes, showRatio, isEstimated: false, tip, quarantinedBytes, fullBytes);
            return;
        }

        if (_blackBoxCodeCache.TryGetValue(game.GameKey, out var cached))
        {
            SetBlackBoxCodeDisplay(cached.TargetBytes, cached.LiftedBytes, cached.ShowProgressRatio, cached.IsEstimated, cached.TooltipText, cached.QuarantinedBytes, cached.FullBinaryBytes);
            return;
        }

        if (game.ByteMatchReference is { IsMissing: false } bmRef)
        {
            (long Bytes, string SourceLabel)? refBytes = ReferenceAppraisalService.TryGetQuickCodeBytes(bmRef.Path);
            if (refBytes is { Bytes: > 0 } rb)
            {
                bool showRatio = snap?.Appraisal is { IsExamined: true };
                long liftedBytes = showRatio ? Math.Clamp(snap!.Appraisal!.LiftedCodeBytes, 0, rb.Bytes) : 0;
                long quarantinedBytes = snap?.Appraisal?.SdkCodeBytes > 0 ? snap.Appraisal.SdkCodeBytes : 0;
                long fullBytes = ComputeFullBinaryBytesForDisplay(rb.Bytes, snap?.Appraisal);
                string tip = BuildRichBlackBoxTooltip(rb.Bytes, liftedBytes, showRatio, isEstimated: false, rb.SourceLabel, snap?.Appraisal);
                _blackBoxCodeCache[game.GameKey] = (rb.Bytes, liftedBytes, showRatio, quarantinedBytes, fullBytes, false, tip);
                SetBlackBoxCodeDisplay(rb.Bytes, liftedBytes, showRatio, isEstimated: false, tip, quarantinedBytes, fullBytes);
                return;
            }
        }

        if (snap is { TotalCodeBytes: > 0 })
        {
            bool showRatio = snap.Appraisal is { IsExamined: true };
            long liftedBytes = showRatio ? Math.Clamp(snap.Appraisal!.LiftedCodeBytes, 0, snap.TotalCodeBytes) : 0;
            long quarantinedBytes = snap.Appraisal?.SdkCodeBytes > 0 ? snap.Appraisal.SdkCodeBytes : 0;
            long fullBytes = ComputeFullBinaryBytesForDisplay(snap.TotalCodeBytes, snap.Appraisal);
            string tip = BuildRichBlackBoxTooltip(snap.TotalCodeBytes, liftedBytes, showRatio, isEstimated: true, snap.CodeSizeEstimateNote ?? "Binary scan estimate", snap.Appraisal);
            SetBlackBoxCodeDisplay(snap.TotalCodeBytes, liftedBytes, showRatio, isEstimated: true, tip, quarantinedBytes, fullBytes);
            return;
        }

        BlackBoxCodePanel.IsVisible = false;
        BlackBoxCodeSizeText.Text = "";
        if (BlackBoxCodeTotalText is not null)
        {
            BlackBoxCodeTotalText.Text = "";
        }
        if (BlackBoxCodeTotalBadge is not null)
        {
            BlackBoxCodeTotalBadge.IsVisible = false;
        }
        if (BlackBoxQuarantinedPillBtn is not null)
        {
            BlackBoxQuarantinedPillBtn.IsVisible = false;
            ToolTip.SetTip(BlackBoxQuarantinedPillBtn, null);
        }
        ToolTip.SetTip(BlackBoxCodePanel, null);

        string gameKey = game.GameKey;
        string platform = game.Platform;
        string? romPath = snap?.RomFilePath;
        List<ModProjectEntry> mods = game.Mods.ToList();
        CommunityPortEntry? communityPort = game.CommunityPort;

        _ = Task.Run(() =>
        {
            CodeSizeEstimate? est = null;
            if (!string.IsNullOrWhiteSpace(romPath) && File.Exists(romPath))
            {
                est = BinaryCodeEstimatorService.EstimateForRom(platform, romPath);
            }
            if (est is null && mods.Count > 0)
            {
                foreach (ModProjectEntry mod in mods)
                {
                    string? exePath = ResolveModExePath(mod);
                    if (string.IsNullOrWhiteSpace(exePath)) continue;
                    if (string.Equals(mod.Platform, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(platform, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
                    {
                        est = EstimateExeWithSiblingDlls(exePath);
                    }
                    else
                    {
                        est = BinaryCodeEstimatorService.EstimateForRom(platform, exePath);
                    }
                    if (est is { EstimatedCodeBytes: > 0 }) break;
                }
            }
            if (est is null && communityPort is not null)
            {
                string? cpExe = ResolveCommunityPortExePath(communityPort);
                if (!string.IsNullOrWhiteSpace(cpExe))
                {
                    est = EstimateExeWithSiblingDlls(cpExe);
                }
            }

            if (est is not { EstimatedCodeBytes: > 0 }) return;
            var estAppraisal = new DecompAppraisalMetrics
            {
                IsExamined = false,
                GameCodeBytes = est.EstimatedCodeBytes,
                SdkCodeBytes = est.EstimatedSdkBytes,
                GameFunctions = est.EstimatedFunctionCount,
                MiddlewareTags = est.DetectedMiddleware?.ToList() ?? []
            };
            long quarantinedBytes = est.EstimatedSdkBytes > 0 ? est.EstimatedSdkBytes : 0;
            long fullEstBytes = ComputeFullBinaryBytesForDisplay(est.EstimatedCodeBytes, estAppraisal);
            string richTip = BuildRichBlackBoxTooltip(est.EstimatedCodeBytes, liftedBytes: 0, showProgressRatio: false, isEstimated: true, est.SourceLabel, estAppraisal);
            var result = (TargetBytes: est.EstimatedCodeBytes, LiftedBytes: 0L, ShowProgressRatio: false, QuarantinedBytes: quarantinedBytes, FullBinaryBytes: fullEstBytes, IsEstimated: true, TooltipText: richTip);
            Dispatcher.UIThread.Post(() =>
            {
                _blackBoxCodeCache[gameKey] = result;
                if (_codeSizeLoadGen == gen && _game is not null && string.Equals(_game.GameKey, gameKey, StringComparison.OrdinalIgnoreCase))
                {
                    SetBlackBoxCodeDisplay(result.TargetBytes, result.LiftedBytes, result.ShowProgressRatio, isEstimated: true, result.TooltipText, result.QuarantinedBytes, result.FullBinaryBytes);
                }
            });
        });
    }

    private static long ComputeFullBinaryBytesForDisplay(long studioBytes, DecompAppraisalMetrics? ap)
    {
        if (studioBytes <= 0 || ap is not { SdkCodeBytes: > 0 })
        {
            return 0;
        }
        return studioBytes + ap.SdkCodeBytes;
    }

    private static string FormatProgressBytes(long bytes)
        => bytes <= 0 ? "0 B" : FormatCodeSize(bytes, isEstimated: false);

    private void SetBlackBoxCodeDisplay(
        long targetBytes,
        long liftedBytes,
        bool showProgressRatio,
        bool isEstimated,
        string tooltipText,
        long quarantinedBytes = 0,
        long fullBinaryBytes = 0)
    {
        if (BlackBoxCodePanel is null || BlackBoxCodeSizeText is null || targetBytes <= 0)
        {
            return;
        }

        if (showProgressRatio)
        {
            long clampedLifted = Math.Clamp(liftedBytes, 0, targetBytes);
            BlackBoxCodeSizeText.Text = $"{FormatProgressBytes(clampedLifted)} / {FormatCodeSize(targetBytes, isEstimated: false)}";
        }
        else
        {
            BlackBoxCodeSizeText.Text = FormatCodeSize(targetBytes, isEstimated);
        }

        if (BlackBoxCodeTotalText is not null && BlackBoxCodeTotalBadge is not null)
        {
            if (quarantinedBytes > 0 && fullBinaryBytes > targetBytes)
            {
                BlackBoxCodeTotalText.Text = $"{FormatCodeSize(fullBinaryBytes, isEstimated: false)} total";
                BlackBoxCodeTotalBadge.IsVisible = true;
            }
            else
            {
                BlackBoxCodeTotalText.Text = "";
                BlackBoxCodeTotalBadge.IsVisible = false;
            }
        }

        if (BlackBoxQuarantinedPillBtn is not null && BlackBoxQuarantinedPillText is not null)
        {
            if (quarantinedBytes > 0 && _game?.Snapshot is not null && !_game.HasSourceLeakReference)
            {
                string qFmt = FormatCodeSize(quarantinedBytes, isEstimated: false);
                BlackBoxQuarantinedPillText.Text = $"{qFmt} quarantined";
                BlackBoxQuarantinedPillBtn.IsVisible = true;
                ToolTip.SetTip(
                    BlackBoxQuarantinedPillBtn,
                    $"Click to inspect why {qFmt} was quarantined in Decomp → Stage 1 (Symbols & SDK).");
            }
            else
            {
                BlackBoxQuarantinedPillText.Text = "";
                BlackBoxQuarantinedPillBtn.IsVisible = false;
                ToolTip.SetTip(BlackBoxQuarantinedPillBtn, null);
            }
        }

        BlackBoxCodePanel.IsVisible = true;
        ToolTip.SetTip(BlackBoxCodePanel, tooltipText);
    }

    private static string BuildRichBlackBoxTooltip(
        long bytes,
        long liftedBytes,
        bool showProgressRatio,
        bool isEstimated,
        string sourceNote,
        DecompAppraisalMetrics? ap)
    {
        string formatted = FormatCodeSize(bytes, isEstimated);
        long fullBytes = ComputeFullBinaryBytesForDisplay(bytes, ap);
        var parts = new List<string>();
        if (showProgressRatio)
        {
            string liftedFmt = FormatProgressBytes(Math.Clamp(liftedBytes, 0, bytes));
            parts.Add(fullBytes > bytes
                ? $"Lifted: {liftedFmt} / {formatted} studio target ({FormatCodeSize(fullBytes, isEstimated: false)} total binary)"
                : $"Lifted: {liftedFmt} / {formatted} target ({bytes:N0} B)");
        }
        else
        {
            parts.Add(fullBytes > bytes
                ? (isEstimated
                    ? $"Estimated studio code: {formatted} ({FormatCodeSize(fullBytes, isEstimated: false)} total binary)"
                    : $"Studio game code: {formatted} ({FormatCodeSize(fullBytes, isEstimated: false)} total binary)")
                : (isEstimated
                    ? $"Estimated game code: {formatted} ({bytes:N0} B)"
                    : $"Measured game code: {formatted} ({bytes:N0} B)"));
        }

        if (ap is not null)
        {
            if (ap.IsExamined && ap.GameFunctions > 0)
            {
                double avg = (double)bytes / ap.GameFunctions;
                parts.Add($"{ap.GameFunctions:N0} game fns (avg {avg:0} B/fn)");
            }
            else if (ap.GameFunctions > 0)
            {
                parts.Add($"~{ap.GameFunctions:N0} fns est.");
            }

            if (ap.IsExamined && (ap.SdkFunctions > 0 || ap.SdkCodeBytes > 0))
            {
                string qLabel = fullBytes > bytes && ap.SdkCodeBytes >= 1024L * 1024L
                    ? "engine/middleware/SDK quarantined"
                    : "SDK quarantined";
                string sdkText = ap.SdkCodeBytes > 0
                    ? $"{ap.SdkFunctions:N0} {qLabel} ({FormatCodeSize(ap.SdkCodeBytes, isEstimated: false)})"
                    : $"{ap.SdkFunctions:N0} {qLabel}";
                parts.Add(sdkText);
            }
            else if (!ap.IsExamined && ap.SdkCodeBytes > 0)
            {
                parts.Add($"~{FormatCodeSize(ap.SdkCodeBytes, isEstimated: false)} SDK/middleware deducted");
            }

            if (ap.MiddlewareTags.Count > 0)
            {
                parts.Add($"Middleware: {string.Join(", ", ap.MiddlewareTags)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(sourceNote))
        {
            parts.Add(sourceNote);
        }

        return string.Join(" · ", parts);
    }

    private static string? ResolveModExePath(ModProjectEntry mod)
    {
        if (string.IsNullOrWhiteSpace(mod.ExeRelativePath)) return null;
        string rel = mod.ExeRelativePath.Trim().Replace('/', Path.DirectorySeparatorChar);
        foreach (string? baseDir in new[] { mod.VanillaPath, mod.ModdedPath, mod.WorkspaceRoot })
        {
            if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir)) continue;
            string cand = Path.GetFullPath(Path.Combine(baseDir, rel));
            if (File.Exists(cand)) return cand;
        }
        return null;
    }

    private static CodeSizeEstimate? EstimateExeWithSiblingDlls(string mainExePath)
    {
        string? dir = Path.GetDirectoryName(mainExePath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
        var paths = new List<string> { mainExePath };
        try
        {
            paths.AddRange(Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly));
        }
        catch { }
        return BinaryCodeEstimatorService.EstimatePcBinaries(dir, paths);
    }

    private static string FormatCodeSize(long bytes, bool isEstimated)
    {
        string s = bytes >= 1024L * 1024L * 1024L
            ? $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
            : bytes >= 10L * 1024L * 1024L
                ? $"{bytes / (1024.0 * 1024.0):F1} MB"
                : bytes >= 1024L * 1024L
                    ? $"{bytes / (1024.0 * 1024.0):F2} MB"
                    : bytes >= 1024L
                        ? $"{bytes / 1024.0:F0} KB"
                        : $"{bytes} B";
        return isEstimated ? $"~{s}" : s;
    }

    private static string BuildMonogram(string title)
    {
        string clean = SteamGridDbService.CleanTitleForSearch(title);
        if (string.IsNullOrWhiteSpace(clean)) clean = title;
        if (string.IsNullOrWhiteSpace(clean)) return "G";
        string[] words = clean.Split([' ', '-', ':', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetterOrDigit).ToArray()))
            .Where(w => w.Length > 0)
            .ToArray();
        if (words.Length == 0) return "G";
        if (words.Length == 1)
        {
            return words[0].Length >= 2 ? words[0][..2].ToUpperInvariant() : words[0].ToUpperInvariant();
        }
        return string.Concat(words.Take(2).Select(w => char.ToUpperInvariant(w[0])));
    }

    private static IBrush ParseBrush(string hex, string fallback)
    {
        try { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse(fallback)); }
    }
}
