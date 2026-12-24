using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DecompObserver.Models;
using DecompObserver.Services;

namespace DecompObserver.Views;

public partial class ModsWorkspaceView : UserControl
{
    private const string TableColumns = "*,98,112";

    private WorkspaceRegistryService _registry = new();
    private List<ModProjectEntry> _projects = [];
    private readonly Dictionary<string, (ModDiffSummary Diff, ModSnapshotStoreStats Store)> _metricsById = new(StringComparer.OrdinalIgnoreCase);

    private Action<ModProjectEntry>? _onOpenMod;
    private Action<ModProjectEntry>? _onOpenModScope;
    private Action? _onModsChanged;

    private string _sortMode = "alphabet";
    private bool _sortAscending = true;
    private string? _pendingDecompPath;
    private string? _pendingSourceTitle;
    private string? _pendingExeRelative;
    private string? _pendingCommunityPortId;
    private string? _pendingPlatform;
    private string? _pendingModLoadDir;
    private ModSdkContract? _pendingContract;
    private bool _isConnecting;
    private long _reloadGen;
    private readonly List<(ModScanCandidate Candidate, CheckBox Box)> _scanCheckboxes = [];
    private bool _overlayOnlyMode;

    public event Action? OverlayModalClosed;

    public bool IsEmptyStateVisible => EmptyStateBorder.IsVisible;
    public bool IsModsTableVisible => ModsTableBorder.IsVisible;

    public ModsWorkspaceView()
    {
        InitializeComponent();
    }

    public void Bind(
        WorkspaceRegistryService registry,
        Action<ModProjectEntry> onOpenMod,
        Action? onModsChanged = null,
        bool skipIfModalOpen = false,
        bool reloadMetrics = true,
        Action<ModProjectEntry>? onOpenModScope = null)
    {
        _registry = registry;
        _onOpenMod = onOpenMod;
        _onOpenModScope = onOpenModScope;
        _onModsChanged = onModsChanged;

        if (!reloadMetrics || (skipIfModalOpen && (ConnectModalOverlay.IsVisible || ScanModalOverlay.IsVisible)))
        {
            return;
        }

        ReloadFromConfig();
    }

    public void ReloadFromConfig()
    {
        Interlocked.Increment(ref _reloadGen);
        GolemWorkspaceConfig cfg = _registry.LoadConfig();
        _projects = cfg.ModProjects.ToList();
        _metricsById.Clear();
        foreach (ModProjectEntry p in _projects)
        {
            ModDiffSummary diff = ModWorkspaceService.ComputeLiveDiff(p);
            ModSnapshotStoreStats store = ModWorkspaceService.GetSnapshotStoreStats(p);
            _metricsById[p.Id] = (diff, store);
        }
        RenderFiltersAndTable();
    }

    public void ReloadFromConfigAsync()
    {
        long myGen = Interlocked.Increment(ref _reloadGen);
        GolemWorkspaceConfig cfg = _registry.LoadConfig();
        List<ModProjectEntry> projects = cfg.ModProjects.ToList();
        _projects = projects;
        _metricsById.Clear();
        foreach (ModProjectEntry p in projects)
        {
            ModDiffSummary diff = ModWorkspaceService.TryGetCachedLiveDiff(p) ?? new ModDiffSummary();
            ModSnapshotStoreStats store = ModWorkspaceService.GetSnapshotStoreStats(p);
            _metricsById[p.Id] = (diff, store);
        }
        RenderFiltersAndTable();

        _ = Task.Run(() =>
        {
            var computed = new List<(string Id, ModDiffSummary Diff, ModSnapshotStoreStats Store)>(projects.Count);
            foreach (ModProjectEntry p in projects)
            {
                if (Volatile.Read(ref _reloadGen) != myGen) return;
                try
                {
                    ModDiffSummary diff = ModWorkspaceService.ComputeLiveDiff(p);
                    ModSnapshotStoreStats store = ModWorkspaceService.GetSnapshotStoreStats(p);
                    computed.Add((p.Id, diff, store));
                }
                catch { }
            }

            if (Volatile.Read(ref _reloadGen) != myGen) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _reloadGen) != myGen) return;
                foreach ((string id, ModDiffSummary diff, ModSnapshotStoreStats store) in computed)
                {
                    _metricsById[id] = (diff, store);
                }
                RenderFiltersAndTable();
            });
        });
    }

    public void SetOverlayOnlyMode(bool overlayOnly)
    {
        _overlayOnlyMode = overlayOnly;
        if (overlayOnly)
        {
            EmptyStateBorder.IsVisible = false;
            ModsTableBorder.IsVisible = false;
        }
    }

    public async Task TriggerConnectGameModalAsync()
    {
        string? folder = await PickFolderAsync("Select Game or Mod Folder", _registry.LoadConfig().LastModParentFolder);
        if (string.IsNullOrWhiteSpace(folder) && _overlayOnlyMode)
        {
            IsVisible = false;
            OverlayModalClosed?.Invoke();
            return;
        }
        OpenConnectModal(folder);
    }

    public async Task TriggerScanFolderModalAsync()
    {
        string? folder = await PickFolderAsync("Scan Folder for Existing Mod / Game Projects", _registry.LoadConfig().LastModParentFolder);
        if (string.IsNullOrWhiteSpace(folder))
        {
            if (_overlayOnlyMode)
            {
                IsVisible = false;
                OverlayModalClosed?.Invoke();
            }
            return;
        }
        OpenScanModal(folder);
    }

    public void OpenPrepareModalForProject(GameCanvasSnapshot snap)
    {
        _pendingDecompPath = !string.IsNullOrWhiteSpace(snap.DecompDir)
            ? snap.DecompDir
            : (!string.IsNullOrWhiteSpace(snap.SemanticDir) && Directory.Exists(Path.Combine(snap.SemanticDir, "decomp"))
                ? Path.Combine(snap.SemanticDir, "decomp")
                : null);
        _pendingSourceTitle = snap.Title;

        bool isPc = string.Equals(snap.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase);
        if (isPc)
        {
            string? semanticDir = snap.SemanticDir ?? snap.GameDir;
            string? intakeLaunch = !string.IsNullOrWhiteSpace(semanticDir)
                ? PcGameDeployService.TryReadIntakeManifest(semanticDir)?.LaunchExeRelative
                : null;
            if (!string.IsNullOrWhiteSpace(intakeLaunch))
            {
                _pendingExeRelative = intakeLaunch;
            }
            else
            {
                string? resolvedExe = PortWorkspaceView.ResolveLaunchableExePath(snap);
                _pendingExeRelative = !string.IsNullOrWhiteSpace(resolvedExe) ? Path.GetFileName(resolvedExe) : null;
            }
        }
        else
        {
            _pendingExeRelative = null;
        }

        string? sourceDir = isPc
            ? snap.PcInstallDir
            : (!string.IsNullOrWhiteSpace(snap.PortReport?.ExePath)
                ? Path.GetDirectoryName(snap.PortReport.ExePath)
                : snap.PcPortDir);

        OpenConnectModal(sourceDir, snap.Title, isPc ? ModOriginIds.Pc : ModOriginIds.ConsolePort);
    }

    public void OpenConnectModalForCommunityPort(
        CommunityPortEntry port,
        IReadOnlyList<ReferenceLibraryEntry>? references = null,
        IReadOnlyList<ResolvedProjectRecord>? decomps = null)
    {
        bool isSdk = string.Equals(port.PortTier, CommunityPortTierIds.OfficialSdk, StringComparison.OrdinalIgnoreCase);
        _pendingCommunityPortId = port.Id;
        _pendingPlatform = port.Platform;
        _pendingSourceTitle = port.Title;
        _pendingExeRelative = port.ExeRelativePath;
        _pendingModLoadDir = port.ModLoadDirectory;
        _pendingDecompPath = port.AttachedDecompPath;
        _pendingContract = port.DefaultContract;

        if (string.IsNullOrWhiteSpace(_pendingDecompPath) && Directory.Exists(port.InstallPath))
        {
            CommunityPortInspection insp = CommunityPortService.InspectPortFolder(port.InstallPath, references, decomps);
            _pendingDecompPath = insp.MatchedDecompPath;
            _pendingContract ??= insp.DefaultContract;
        }

        string origin = isSdk ? ModOriginIds.CommunitySdkMod : ModOriginIds.CommunityRecompMod;
        string suggestedModTitle = $"{port.Title} Mod";
        OpenConnectModal(port.InstallPath, suggestedModTitle, origin, isCommunityPortSpawn: true);

        ConnectUpstreamUrlBox.Text = port.UpstreamUrl ?? "";
        ConnectPortSourceBox.Text = port.SourceRepoPath ?? "";
        ConnectDecompSdkBox.Text = _pendingDecompPath ?? "";
        if (!string.IsNullOrWhiteSpace(port.SourceRepoPath) && !isSdk)
        {
            ConnectApproachCombo.SelectedIndex = 1; // Source Fork + Targeted RE
        }
        else
        {
            ConnectApproachCombo.SelectedIndex = isSdk ? 0 : 2;
        }
        ConnectInspectSummaryText.Text =
            $"Spawning independent Mod from registered port '{port.Title}' ({(isSdk ? "Official Mod SDK" : "Bare-Bones Recomp")}). Vanilla port stays untouched.";
        UpdateCommunityOptionsVisibility();
    }

    private void OpenConnectModal(
        string? sourceFolder,
        string? titleOverride = null,
        string? originOverride = null,
        bool isCommunityPortSpawn = false)
    {
        _isConnecting = false;
        if (!isCommunityPortSpawn)
        {
            _pendingCommunityPortId = null;
            _pendingPlatform = null;
            _pendingModLoadDir = null;
            _pendingContract = null;
        }

        SetConnectModalBusy(false);
        ConnectProgressPanel.IsVisible = false;
        ConnectProgressBar.Value = 0;
        ConnectProgressPercentText.Text = "0%";
        ConnectErrorText.IsVisible = false;
        ConnectErrorText.Text = "";
        ConnectSourceBox.Text = sourceFolder ?? "";
        ConnectHoldNoteBox.Text = "";
        ConnectTagsBox.Text = "";
        ConnectUpstreamUrlBox.Text = "";
        ConnectPortSourceBox.Text = "";
        ConnectDecompSdkBox.Text = _pendingDecompPath ?? "";
        ConnectStatusCombo.SelectedIndex = 0;

        GolemWorkspaceConfig cfg = _registry.LoadConfig();
        string defaultParent = !string.IsNullOrWhiteSpace(cfg.LastModParentFolder)
            ? cfg.LastModParentFolder
            : (_registry.GolemRoot);

        if (!string.IsNullOrWhiteSpace(sourceFolder) && Directory.Exists(sourceFolder))
        {
            ModFolderInspection insp = ModWorkspaceService.InspectModFolder(sourceFolder);
            ConnectTitleBox.Text = string.IsNullOrWhiteSpace(titleOverride) ? insp.SuggestedTitle : titleOverride;
            string effOrigin = originOverride ?? insp.SuggestedOrigin;
            ConnectOriginCombo.SelectedIndex = effOrigin switch
            {
                ModOriginIds.ConsolePort => 1,
                ModOriginIds.CommunitySdkMod => 2,
                ModOriginIds.CommunityRecompMod => 3,
                ModOriginIds.Patcher => 4,
                ModOriginIds.Collection => 5,
                _ => 0
            };

            ConnectInspectSummaryText.Text = string.Join(" · ", insp.Notes);
            RadioHardlinks.IsEnabled = insp.IsNtfsSameVolumeCapable;
            if (!insp.IsNtfsSameVolumeCapable)
            {
                RadioFullCopy.IsChecked = true;
            }

            if (isCommunityPortSpawn
                || effOrigin is ModOriginIds.ConsolePort or ModOriginIds.CommunitySdkMod or ModOriginIds.CommunityRecompMod)
            {
                ConnectSetupModeCombo.SelectedIndex = 1; // Separate workspace
                ConnectDestBox.Text = Path.Combine(defaultParent, ConnectTitleBox.Text);
            }
            else if (insp.LayoutKind is ModFolderLayoutKind.GolemManifest or ModFolderLayoutKind.StructuredExisting)
            {
                ConnectSetupModeCombo.SelectedIndex = 0; // Adopt
                ConnectDestBox.Text = sourceFolder;
            }
            else if (insp.LayoutKind is ModFolderLayoutKind.PatcherFolder or ModFolderLayoutKind.CollectionParent)
            {
                ConnectSetupModeCombo.SelectedIndex = 3; // Standalone
                ConnectDestBox.Text = sourceFolder;
            }
            else
            {
                ConnectSetupModeCombo.SelectedIndex = 2; // Wrap in place
                ConnectDestBox.Text = Path.Combine(defaultParent, ConnectTitleBox.Text);
            }
        }
        else
        {
            ConnectTitleBox.Text = titleOverride ?? "";
            ConnectOriginCombo.SelectedIndex = originOverride switch
            {
                ModOriginIds.ConsolePort => 1,
                ModOriginIds.CommunitySdkMod => 2,
                ModOriginIds.CommunityRecompMod => 3,
                _ => 0
            };
            ConnectSetupModeCombo.SelectedIndex = originOverride is ModOriginIds.ConsolePort or ModOriginIds.CommunitySdkMod or ModOriginIds.CommunityRecompMod ? 1 : 0;
            ConnectDestBox.Text = string.IsNullOrWhiteSpace(titleOverride) ? "" : Path.Combine(defaultParent, titleOverride);
            ConnectInspectSummaryText.Text = "Pick any PC game folder, community port, existing Vanilla/Modded directory, or patcher folder.";
        }

        ConnectApproachCombo.SelectedIndex = originOverride == ModOriginIds.CommunityRecompMod ? 1 : 0;
        UpdateConnectModeVisibility();
        UpdateCommunityOptionsVisibility();
        if (_overlayOnlyMode)
        {
            IsVisible = true;
            SetOverlayOnlyMode(true);
        }
        ConnectModalOverlay.IsVisible = true;
    }

    private void SetConnectModalBusy(bool busy)
    {
        ConnectFormFieldsPanel.IsEnabled = !busy;
        ConnectCancelBtn.IsEnabled = !busy;
        ConnectConfirmBtn.IsEnabled = !busy;
        ConnectConfirmBtn.Content = busy ? "Connecting…" : "Connect & Prepare";
    }

    private void UpdateConnectModeVisibility()
    {
        if (ConnectSetupModeCombo is null || ConnectDestPanel is null || CopyModePanel is null) return;
        int idx = ConnectSetupModeCombo.SelectedIndex;
        ConnectDestPanel.IsVisible = idx == 1; // Separate workspace
        CopyModePanel.IsVisible = idx is 1 or 2;
    }

    private void OpenScanModal(string folder)
    {
        List<ModScanCandidate> candidates = ModWorkspaceService.ScanFolderForModCandidates(folder, _projects);
        ScanCandidatesPanel.Children.Clear();
        _scanCheckboxes.Clear();

        if (candidates.Count == 0)
        {
            ScanSummaryText.Text = $"No structured games, raw PC installs, collections, or patchers detected under '{folder}'.";
        }
        else
        {
            ScanSummaryText.Text = $"Found {candidates.Count} candidate(s) under '{folder}'. Already-connected entries are unchecked.";
            foreach (ModScanCandidate c in candidates)
            {
                var cb = new CheckBox
                {
                    IsChecked = !c.AlreadyConnected,
                    IsEnabled = !c.AlreadyConnected,
                    Content = $"{c.Title}  [{c.Origin}] — {string.Join(" · ", c.Inspection.Notes)}",
                    FontSize = 11.5,
                    Foreground = ParseBrush(c.AlreadyConnected ? "#64748B" : "#E2E8F0", "#E2E8F0")
                };
                _scanCheckboxes.Add((c, cb));
                ScanCandidatesPanel.Children.Add(new Border
                {
                    Background = ParseBrush("#0D0F14", "#0D0F14"),
                    BorderBrush = ParseBrush("#202432", "#202432"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 6),
                    Child = cb
                });
            }
        }

        if (_overlayOnlyMode)
        {
            IsVisible = true;
            SetOverlayOnlyMode(true);
        }
        ScanModalOverlay.IsVisible = true;
    }

    private void RenderFiltersAndTable()
    {
        if (_overlayOnlyMode)
        {
            EmptyStateBorder.IsVisible = false;
            ModsTableBorder.IsVisible = false;
            return;
        }
        bool anyMods = _projects.Count > 0;
        EmptyStateBorder.IsVisible = !anyMods;
        ModsTableBorder.IsVisible = anyMods;
        if (!anyMods) return;

        UpdateSortHeaderVisuals();
        RenderRows();
    }

    private void UpdateSortHeaderVisuals()
    {
        IBrush activeText = ParseBrush("#F8FAFC", "#F8FAFC");
        IBrush idleText = ParseBrush("#8E9AB0", "#8E9AB0");
        IBrush activeAccent = ParseBrush("#A855F7", "#A855F7");
        string arrow = _sortAscending ? "↑" : "↓";

        void Apply(string mode, TextBlock labelTb, TextBlock arrowTb, Border accent)
        {
            bool active = string.Equals(_sortMode, mode, StringComparison.OrdinalIgnoreCase);
            labelTb.Foreground = active ? activeText : idleText;
            arrowTb.Text = active ? arrow : "";
            accent.Background = active ? activeAccent : Brushes.Transparent;
        }

        Apply("alphabet", HeaderSortModText, HeaderSortModArrow, HeaderSortModAccent);
        Apply("kind", HeaderSortKindText, HeaderSortKindArrow, HeaderSortKindAccent);
        Apply("snapshots", HeaderSortSnapshotsText, HeaderSortSnapshotsArrow, HeaderSortSnapshotsAccent);
    }

    private void RenderRows()
    {
        ModsRowsPanel.Children.Clear();

        List<ModProjectEntry> sorted = SortProjects(_projects).ToList();
        if (sorted.Count == 0)
        {
            return;
        }

        IBrush cellDivider = ParseBrush("#1E2230", "#1E2230");
        IBrush rowDivider = ParseBrush("#1D202C", "#1D202C");

        for (int i = 0; i < sorted.Count; i++)
        {
            ModProjectEntry p = sorted[i];
            ModProjectEntry captured = p;
            (_, ModSnapshotStoreStats store) = _metricsById.GetValueOrDefault(p.Id, (new ModDiffSummary(), new ModSnapshotStoreStats()));

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions(TableColumns),
                MinHeight = 44
            };

            // Col 0: Title & Tags (Console -> PC Port -> Genre)
            var titleRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new TextBlock
            {
                Text = p.Title,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 8, 1),
                VerticalAlignment = VerticalAlignment.Center
            });
            foreach (string tag in BuildRowDisplayTags(p))
            {
                titleRow.Children.Add(new Border
                {
                    Background = ParseBrush("#181C28", "#181C28"),
                    BorderBrush = ParseBrush("#2A3044", "#2A3044"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1),
                    Margin = new Thickness(0, 1, 5, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = tag,
                        FontSize = 10,
                        Foreground = ParseBrush("#94A3B8", "#94A3B8")
                    }
                });
            }

            var leftInner = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                VerticalAlignment = VerticalAlignment.Center
            };
            leftInner.Children.Add(new Border
            {
                Width = 3,
                Height = 20,
                CornerRadius = new CornerRadius(1.5),
                Background = ParseBrush(GetStatusColor(p.Status).AccentHex, "#A855F7"),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(titleRow, 1);
            leftInner.Children.Add(titleRow);

            var titleCell = new Border
            {
                BorderBrush = cellDivider,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(14, 8, 12, 8),
                ClipToBounds = true,
                Child = leftInner
            };
            Grid.SetColumn(titleCell, 0);
            rowGrid.Children.Add(titleCell);

            // Col 1: Kind
            (string kindLabel, string kindBg, string kindFg) = p.Origin switch
            {
                ModOriginIds.ConsolePort => ("PC PORT", "#172554", "#93C5FD"),
                ModOriginIds.CommunitySdkMod => ("MOD SDK", "#0D2B2A", "#2DD4BF"),
                ModOriginIds.CommunityRecompMod => ("RECOMP FORK", "#2E1F0B", "#FBBF24"),
                ModOriginIds.Patcher => ("PATCHER", "#2B1E0A", "#FCD34D"),
                ModOriginIds.Collection => ("COLLECTION", "#241738", "#D8B4FE"),
                _ => ("PC GAME", "#0B291E", "#6EE7B7")
            };
            var kindCell = new Border
            {
                BorderBrush = cellDivider,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(10, 8),
                Child = new Border
                {
                    Background = ParseBrush(kindBg, "#241738"),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 2.5),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = kindLabel,
                        FontSize = 10,
                        FontWeight = FontWeight.ExtraBold,
                        Foreground = ParseBrush(kindFg, "#D8B4FE")
                    }
                }
            };
            Grid.SetColumn(kindCell, 1);
            rowGrid.Children.Add(kindCell);

            // Col 2: Snapshots
            string snapText = store.SnapshotCount > 0
                ? $"{store.SnapshotCount} ({ToolchainManagerService.FormatBytes(store.ObjectsBytes)})"
                : "0";
            var snapCell = new Border
            {
                Padding = new Thickness(12, 8, 14, 8),
                Child = new TextBlock
                {
                    Text = snapText,
                    FontSize = 12,
                    FontWeight = FontWeight.Medium,
                    Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(snapCell, 2);
            rowGrid.Children.Add(snapCell);

            var surface = new Border
            {
                Classes = { "projectRowSurface" },
                BorderBrush = rowDivider,
                BorderThickness = i == sorted.Count - 1 ? new Thickness(0) : new Thickness(0, 0, 0, 1),
                Child = rowGrid
            };
            if (i % 2 == 1) surface.Classes.Add("alt");

            var rowBtn = new Button
            {
                Classes = { "projectRowBtn" },
                Content = surface,
                ContextMenu = BuildRowContextMenu(captured)
            };
            rowBtn.Click += (_, _) => _onOpenMod?.Invoke(captured);
            ModsRowsPanel.Children.Add(rowBtn);
        }
    }

    private ContextMenu BuildRowContextMenu(ModProjectEntry entry)
    {
        var openItem = new MenuItem { Header = "Open Workbench" };
        openItem.Click += (_, _) => _onOpenMod?.Invoke(entry);

        var scopeItem = new MenuItem { Header = "Blueprints & Custom Scope…" };
        scopeItem.Click += (_, _) => (_onOpenModScope ?? _onOpenMod)?.Invoke(entry);

        var launchModded = new MenuItem { Header = "Launch Modded" };
        launchModded.Click += (_, _) =>
        {
            try { ModWorkspaceService.LaunchGame(entry, modded: true); } catch { }
        };

        var launchVanilla = new MenuItem { Header = "Launch Vanilla" };
        launchVanilla.Click += (_, _) =>
        {
            try { ModWorkspaceService.LaunchGame(entry, modded: false); } catch { }
        };

        var snapItem = new MenuItem { Header = "Log Quick Snapshot" };
        snapItem.Click += (_, _) =>
        {
            try
            {
                ModWorkspaceService.CreateSnapshot(_registry, entry, "Quick Snapshot");
                ReloadFromConfig();
                _onModsChanged?.Invoke();
            }
            catch { }
        };

        var explorerItem = new MenuItem { Header = "View in Explorer" };
        explorerItem.Click += (_, _) =>
        {
            PlatformShell.OpenFolder(entry.WorkspaceRoot);
        };

        var unlinkItem = new MenuItem
        {
            Header = "Unlink from Golem",
            Foreground = ParseBrush("#F87171", "#F87171")
        };
        unlinkItem.Click += (_, _) =>
        {
            ModWorkspaceService.RemoveModProject(_registry, entry.Id);
            ReloadFromConfig();
            _onModsChanged?.Invoke();
        };

        var launchGame = new MenuItem { Header = "Launch Game" };
        launchGame.Click += (_, _) =>
        {
            try { ModWorkspaceService.LaunchGame(entry, modded: true); } catch { }
        };

        if (string.Equals(entry.Origin, ModOriginIds.ConsolePort, StringComparison.OrdinalIgnoreCase))
        {
            return new ContextMenu
            {
                ItemsSource = new object[]
                {
                    openItem,
                    scopeItem,
                    launchGame,
                    snapItem,
                    explorerItem,
                    new Separator(),
                    unlinkItem
                }
            };
        }

        return new ContextMenu
        {
            ItemsSource = new object[]
            {
                openItem,
                scopeItem,
                launchModded,
                launchVanilla,
                snapItem,
                explorerItem,
                new Separator(),
                unlinkItem
            }
        };
    }

    private IEnumerable<ModProjectEntry> SortProjects(IEnumerable<ModProjectEntry> source)
    {
        IOrderedEnumerable<ModProjectEntry> ordered = _sortMode switch
        {
            "kind" => _sortAscending
                ? source.OrderBy(p => p.Origin, StringComparer.OrdinalIgnoreCase)
                : source.OrderByDescending(p => p.Origin, StringComparer.OrdinalIgnoreCase),
            "snapshots" => _sortAscending
                ? source.OrderBy(p => _metricsById.GetValueOrDefault(p.Id).Store?.SnapshotCount ?? 0)
                : source.OrderByDescending(p => _metricsById.GetValueOrDefault(p.Id).Store?.SnapshotCount ?? 0),
            _ => _sortAscending
                ? source.OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
                : source.OrderByDescending(p => p.Title, StringComparer.OrdinalIgnoreCase)
        };
        return ordered.ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase);
    }

    #region Event Handlers

    private void OnConnectGameClicked(object? sender, RoutedEventArgs e) => _ = TriggerConnectGameModalAsync();
    private void OnScanFolderClicked(object? sender, RoutedEventArgs e) => _ = TriggerScanFolderModalAsync();

    private void OnHeaderSortClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode })
        {
            if (string.Equals(_sortMode, mode, StringComparison.OrdinalIgnoreCase))
            {
                _sortAscending = !_sortAscending;
            }
            else
            {
                _sortMode = mode;
                _sortAscending = mode is "alphabet" or "kind";
            }
            UpdateSortHeaderVisuals();
            RenderRows();
        }
    }

    private void OnSetupModeSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateConnectModeVisibility();

    private void OnOriginSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateCommunityOptionsVisibility();
        string? origin = (ConnectOriginCombo?.SelectedItem as ComboBoxItem)?.Tag as string;
        if (origin == ModOriginIds.CommunitySdkMod && ConnectApproachCombo is not null)
        {
            ConnectApproachCombo.SelectedIndex = 0;
        }
        else if (origin == ModOriginIds.CommunityRecompMod && ConnectApproachCombo is not null && ConnectApproachCombo.SelectedIndex == 0)
        {
            ConnectApproachCombo.SelectedIndex = 1;
        }
    }

    private void OnApproachSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateCommunityOptionsVisibility();

    private void UpdateCommunityOptionsVisibility()
    {
        if (ConnectOriginCombo is null || CommunityOptionsPanel is null || ConnectApproachCombo is null || ConnectPortSourcePanel is null)
        {
            return;
        }
        string? origin = (ConnectOriginCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        bool isCommunity = origin is ModOriginIds.CommunitySdkMod or ModOriginIds.CommunityRecompMod;
        CommunityOptionsPanel.IsVisible = isCommunity;
        string? approach = (ConnectApproachCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        ConnectPortSourcePanel.IsVisible = isCommunity && approach == ModApproachIds.SourceFork;
    }

    private async void OnBrowsePortSourceClicked(object? sender, RoutedEventArgs e)
    {
        string? folder = await PickFolderAsync("Select Local Port Source Repo Folder", ConnectPortSourceBox.Text);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            ConnectPortSourceBox.Text = folder;
        }
    }

    private async void OnBrowseDecompSdkClicked(object? sender, RoutedEventArgs e)
    {
        string? folder = await PickFolderAsync("Select Attached Decomp or Reference SDK Folder", ConnectDecompSdkBox.Text);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            ConnectDecompSdkBox.Text = folder;
        }
    }

    private async void OnBrowseSourceFolderClicked(object? sender, RoutedEventArgs e)
    {
        string? folder = await PickFolderAsync("Select Game or Source Folder", ConnectSourceBox.Text);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            OpenConnectModal(folder, _pendingSourceTitle);
        }
    }

    private async void OnBrowseDestFolderClicked(object? sender, RoutedEventArgs e)
    {
        string? folder = await PickFolderAsync("Select Destination Mod Workspace Folder", ConnectDestBox.Text);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            ConnectDestBox.Text = folder;
        }
    }

    private void OnConnectModalCancelClicked(object? sender, RoutedEventArgs e)
    {
        if (_isConnecting) return;
        ConnectModalOverlay.IsVisible = false;
        _pendingDecompPath = null;
        _pendingSourceTitle = null;
        _pendingExeRelative = null;
        _pendingCommunityPortId = null;
        _pendingPlatform = null;
        _pendingModLoadDir = null;
        _pendingContract = null;
        if (_overlayOnlyMode)
        {
            IsVisible = false;
        }
        OverlayModalClosed?.Invoke();
    }

    private async void OnConnectModalConfirmClicked(object? sender, RoutedEventArgs e)
    {
        if (_isConnecting) return;

        try
        {
            string src = (ConnectSourceBox.Text ?? "").Trim();
            string title = (ConnectTitleBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                throw new InvalidOperationException("Please enter a project title.");
            }

            ModSetupMode mode = ConnectSetupModeCombo.SelectedIndex switch
            {
                1 => ModSetupMode.SeparateWorkspaceExternalVanilla,
                2 => ModSetupMode.WrapInPlace,
                3 => ModSetupMode.RegisterStandalone,
                _ => ModSetupMode.AdoptExisting
            };

            string dest = mode == ModSetupMode.SeparateWorkspaceExternalVanilla
                ? (ConnectDestBox.Text ?? "").Trim()
                : src;

            if (string.IsNullOrWhiteSpace(dest))
            {
                throw new InvalidOperationException("Please choose a workspace folder.");
            }

            string origin = (ConnectOriginCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? ModOriginIds.Pc;
            string status = (ConnectStatusCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? ModStatusIds.Active;
            bool isCommunity = origin is ModOriginIds.CommunitySdkMod or ModOriginIds.CommunityRecompMod;
            string? approach = isCommunity
                ? ((ConnectApproachCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? ModApproachIds.Standard)
                : ModApproachIds.Standard;
            string? upstreamUrl = isCommunity && !string.IsNullOrWhiteSpace(ConnectUpstreamUrlBox.Text)
                ? ConnectUpstreamUrlBox.Text.Trim()
                : null;
            string? portSourcePath = isCommunity && !string.IsNullOrWhiteSpace(ConnectPortSourceBox.Text)
                ? ConnectPortSourceBox.Text.Trim()
                : null;
            string? refSdkPath = isCommunity && !string.IsNullOrWhiteSpace(ConnectDecompSdkBox.Text)
                ? ConnectDecompSdkBox.Text.Trim()
                : _pendingDecompPath;

            ModSdkContract? initialContract = null;
            if (origin == ModOriginIds.CommunitySdkMod || approach == ModApproachIds.SdkNative)
            {
                string modSlug = PublishSanitizerService.GetGameSlug(title);
                if (_pendingContract is not null)
                {
                    initialContract = new ModSdkContract
                    {
                        SchemaVersion = 1,
                        PortName = _pendingContract.PortName,
                        UpstreamUrl = upstreamUrl ?? _pendingContract.UpstreamUrl,
                        ModId = modSlug,
                        ModRootInGame = (_pendingContract.ModRootInGame ?? $"mods/{modSlug}").Replace("{mod_id}", modSlug, StringComparison.OrdinalIgnoreCase),
                        PackageFormat = _pendingContract.PackageFormat,
                        PackageExtension = _pendingContract.PackageExtension,
                        IncludeModRootFolder = _pendingContract.IncludeModRootFolder,
                        RequiredFiles = [.. _pendingContract.RequiredFiles],
                        AllowedExtensions = [.. _pendingContract.AllowedExtensions],
                        BuildCommand = _pendingContract.BuildCommand,
                        SdkDocsPaths = [.. _pendingContract.SdkDocsPaths],
                        Notes = _pendingContract.Notes
                    };
                }
                else
                {
                    initialContract = CommunityPortService.CreateDefaultContractForMod(
                        title,
                        _pendingSourceTitle ?? title,
                        upstreamUrl,
                        _pendingModLoadDir);
                }
            }

            List<string> tags = (ConnectTagsBox.Text ?? "")
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();

            var request = new ModPrepareRequest
            {
                SourceFolderPath = src,
                DestinationWorkspaceRoot = dest,
                Title = title,
                Origin = origin,
                Platform = _pendingPlatform ?? PlatformIds.Pc,
                Status = status,
                HoldNote = ConnectHoldNoteBox.Text,
                Tags = tags,
                SetupMode = mode,
                UseHardlinks = RadioHardlinks.IsChecked == true,
                ExeRelativeOverride = _pendingExeRelative,
                DecompPathOverride = refSdkPath,
                SourceProjectTitle = _pendingSourceTitle,
                CommunityPortId = _pendingCommunityPortId,
                ModApproach = approach,
                UpstreamPortUrl = upstreamUrl,
                PortSourcePath = portSourcePath,
                ReferenceSdkPath = refSdkPath,
                InitialContract = initialContract
            };

            _isConnecting = true;
            ConnectErrorText.IsVisible = false;
            ConnectErrorText.Text = "";
            ConnectProgressBar.Value = 0;
            ConnectProgressPercentText.Text = "0%";
            ConnectProgressPanel.IsVisible = true;
            SetConnectModalBusy(true);

            int lastShownPct = 0;
            object progressGate = new();
            void UpdateProgressUi(double pct)
            {
                int clamped = (int)Math.Clamp(Math.Round(pct), 0, 100);
                lock (progressGate)
                {
                    if (clamped <= lastShownPct) return;
                    lastShownPct = clamped;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    ConnectProgressBar.Value = clamped;
                    ConnectProgressPercentText.Text = $"{clamped}%";
                });
            }

            (ModProjectEntry created, List<ModProjectEntry> projects, Dictionary<string, (ModDiffSummary Diff, ModSnapshotStoreStats Store)> metrics) =
                await Task.Run(() =>
                {
                    ModProjectEntry entry = ModWorkspaceService.ConnectOrPrepareModProject(
                        _registry,
                        request,
                        p => UpdateProgressUi(p * 0.94));

                    GolemWorkspaceConfig cfg = _registry.LoadConfig();
                    List<ModProjectEntry> loaded = cfg.ModProjects.ToList();
                    var computed = new Dictionary<string, (ModDiffSummary Diff, ModSnapshotStoreStats Store)>(StringComparer.OrdinalIgnoreCase);
                    int total = Math.Max(1, loaded.Count);
                    for (int i = 0; i < loaded.Count; i++)
                    {
                        ModProjectEntry proj = loaded[i];
                        ModDiffSummary diff = ModWorkspaceService.ComputeLiveDiff(proj);
                        ModSnapshotStoreStats store = ModWorkspaceService.GetSnapshotStoreStats(proj);
                        computed[proj.Id] = (diff, store);
                        UpdateProgressUi(94.0 + 5.0 * ((i + 1.0) / total));
                    }

                    UpdateProgressUi(100.0);
                    return (entry, loaded, computed);
                });

            ConnectProgressBar.Value = 100;
            ConnectProgressPercentText.Text = "100%";
            await Task.Delay(120);

            ConnectModalOverlay.IsVisible = false;
            ConnectProgressPanel.IsVisible = false;
            _pendingDecompPath = null;
            _pendingSourceTitle = null;
            _pendingExeRelative = null;
            _pendingCommunityPortId = null;
            _pendingPlatform = null;
            _pendingModLoadDir = null;
            _pendingContract = null;

            _projects = projects;
            _metricsById.Clear();
            foreach (var kv in metrics)
            {
                _metricsById[kv.Key] = kv.Value;
            }
            RenderFiltersAndTable();
            if (_overlayOnlyMode)
            {
                IsVisible = false;
            }
            _onModsChanged?.Invoke();
            _onOpenMod?.Invoke(created);
            OverlayModalClosed?.Invoke();
        }
        catch (Exception ex)
        {
            ConnectProgressPanel.IsVisible = false;
            ConnectErrorText.Text = ex.Message;
            ConnectErrorText.IsVisible = true;
        }
        finally
        {
            _isConnecting = false;
            SetConnectModalBusy(false);
        }
    }

    private void OnScanModalCancelClicked(object? sender, RoutedEventArgs e)
    {
        ScanModalOverlay.IsVisible = false;
        if (_overlayOnlyMode)
        {
            IsVisible = false;
        }
        OverlayModalClosed?.Invoke();
    }

    private void OnScanModalImportClicked(object? sender, RoutedEventArgs e)
    {
        foreach ((ModScanCandidate cand, CheckBox cb) in _scanCheckboxes)
        {
            if (cb.IsChecked != true || cand.AlreadyConnected) continue;
            ModSetupMode mode = cand.Inspection.LayoutKind switch
            {
                ModFolderLayoutKind.GolemManifest or ModFolderLayoutKind.StructuredExisting => ModSetupMode.AdoptExisting,
                ModFolderLayoutKind.CollectionParent or ModFolderLayoutKind.PatcherFolder => ModSetupMode.RegisterStandalone,
                _ => ModSetupMode.AdoptExisting
            };
            ModWorkspaceService.ConnectOrPrepareModProject(_registry, new ModPrepareRequest
            {
                SourceFolderPath = cand.FolderPath,
                DestinationWorkspaceRoot = cand.FolderPath,
                Title = cand.Title,
                Origin = cand.Origin,
                Platform = cand.Inspection.SuggestedPlatform,
                SetupMode = mode,
                CreateWorkshopDirs = false
            });
        }

        ScanModalOverlay.IsVisible = false;
        if (_overlayOnlyMode)
        {
            IsVisible = false;
        }
        ReloadFromConfig();
        _onModsChanged?.Invoke();
        OverlayModalClosed?.Invoke();
    }

    #endregion

    #region Helpers

    private static readonly HashSet<string> KnownGenres = new(StringComparer.OrdinalIgnoreCase)
    {
        "FPS", "TPS", "RPG", "Action RPG", "JRPG", "Horror", "Survival Horror",
        "Action", "Adventure", "Platformer", "Racing", "Stealth", "Strategy",
        "Shooter", "Fighting", "Puzzle", "Sim", "Simulation", "Sports",
        "Metroidvania", "Tactical"
    };

    private static List<string> BuildRowDisplayTags(ModProjectEntry p)
    {
        var tags = new List<string>(3);

        // 1. Console / Platform
        string? consoleTag = (p.Platform ?? "").Trim().ToLowerInvariant() switch
        {
            PlatformIds.N64 => "N64",
            PlatformIds.Ps2 => "PS2",
            PlatformIds.Ps1 => "PS1",
            PlatformIds.Saturn => "SATURN",
            PlatformIds.Psp => "PSP",
            PlatformIds.PsVita => "PS VITA",
            PlatformIds.WiiU => "WII U",
            PlatformIds.Pc => "PC",
            var other when !string.IsNullOrWhiteSpace(other) => other.ToUpperInvariant(),
            _ => p.Tags.FirstOrDefault(t =>
                t.Equals("N64", StringComparison.OrdinalIgnoreCase)
                || t.Equals("PS2", StringComparison.OrdinalIgnoreCase)
                || t.Equals("PS1", StringComparison.OrdinalIgnoreCase)
                || t.Equals("SATURN", StringComparison.OrdinalIgnoreCase)
                || t.Equals("PSP", StringComparison.OrdinalIgnoreCase)
                || t.Equals("PS VITA", StringComparison.OrdinalIgnoreCase)
                || t.Equals("WII U", StringComparison.OrdinalIgnoreCase)
                || t.Equals("PC", StringComparison.OrdinalIgnoreCase))
        };
        if (!string.IsNullOrWhiteSpace(consoleTag))
        {
            tags.Add(consoleTag);
        }

        // 2. PC Port (when console port / SDK mod / recomp fork or tagged PC Port)
        bool isPcPort = p.Origin is ModOriginIds.ConsolePort or ModOriginIds.CommunitySdkMod or ModOriginIds.CommunityRecompMod
            || p.Tags.Any(t => t.Equals("PC Port", StringComparison.OrdinalIgnoreCase));
        if (isPcPort)
        {
            tags.Add("PC Port");
        }

        // 3. Genre (first recognized genre tag)
        string? genreTag = p.Tags.FirstOrDefault(t => KnownGenres.Contains(t.Trim()));
        if (!string.IsNullOrWhiteSpace(genreTag))
        {
            tags.Add(genreTag.Trim());
        }

        return tags;
    }

    private static (string Label, string AccentHex, string BgHex) GetStatusColor(string status) => status switch
    {
        ModStatusIds.OnHold => ("On Hold", "#F59E0B", "#2B1E0A"),
        ModStatusIds.Shipped => ("Shipped", "#38BDF8", "#0F2233"),
        ModStatusIds.Archived => ("Archived", "#71717A", "#18181B"),
        _ => ("Active", "#10B981", "#0B291E")
    };

    private async Task<string?> PickFolderAsync(string title, string? startPath)
    {
        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is null) return null;

        IStorageFolder? suggested = null;
        if (!string.IsNullOrWhiteSpace(startPath) && Directory.Exists(startPath))
        {
            suggested = await top.StorageProvider.TryGetFolderFromPathAsync(startPath);
        }

        IReadOnlyList<IStorageFolder> picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = suggested
        });
        return picked.FirstOrDefault()?.TryGetLocalPath();
    }

    private static IBrush ParseBrush(string hex, string fallbackHex)
    {
        if (Color.TryParse(hex, out Color c)) return new SolidColorBrush(c);
        return new SolidColorBrush(Color.Parse(fallbackHex));
    }

    #endregion
}
