using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DecompObserver.Models;
using DecompObserver.Services;

namespace DecompObserver.Views;

public partial class HomeWorkspaceView : UserControl
{
    private const string TableColumns = "*,112,104,196,232";

    public const string SubTabAll = "all";
    public const string SubTabDecomps = "decomps";
    public const string SubTabPcPorts = "pcports";

    private readonly List<(string PlatformId, GameCanvasSnapshot Snap)> _allProjects = [];
    private readonly List<CommunityPortEntry> _communityPorts = [];
    private readonly List<string> _renderedTitles = [];
    private readonly ToolchainManagerService _toolchain = new();
    private WorkspaceRegistryService? _registry;
    private IReadOnlyList<ReferenceLibraryEntry> _referenceEntries = [];
    private IReadOnlyList<ResolvedProjectRecord> _resolvedProjects = [];
    private string _subTab = SubTabDecomps;
    private string _hubRoot = "";
    private Action<string, string, string>? _onGameSelected;
    private Action<string>? _onOpenToolchain;
    private Action? _onOpenWorkspace;
    private Action<GameCanvasSnapshot>? _onReconnectRom;
    private Action<GameCanvasSnapshot>? _onDeleteRom;
    private Action<GameCanvasSnapshot>? _onViewInExplorer;
    private Action<GameCanvasSnapshot>? _onPrepareMod;
    private Action? _onCommunityPortsChanged;
    private Action<CommunityPortEntry>? _onCreateModFromCommunityPort;
    private CommunityPortInspection? _pendingCommunityInspection;
    private string _missingDepsTargetScope = "shared";
    private (string TargetScope, IReadOnlyList<ToolchainToolDef> Missing)? _cachedMissingDeps;
    private bool _downloadToolsAsNeeded = true;
    private string? _lastMissingDepsSignature;
    private string? _lastRenderSignature;
    private string _sortMode = "alphabet";
    private bool _sortAscending = true;
    private bool _overlayOnlyMode;

    public event Action? CommunityPortModalClosed;

    public string ActiveSubTab => _subTab;
    public string SortMode => _sortMode;
    public bool SortAscending => _sortAscending;
    public bool IsMissingDepsBannerVisible => MissingDepsBannerBtn.IsVisible;
    public bool IsEmptyStateVisible => EmptyStateBorder.IsVisible;
    public bool IsProjectsTableVisible => ProjectsTableBorder.IsVisible;
    public bool IsCardsViewVisible => CardsScrollViewer.IsVisible;
    public string MissingDepsTargetScope => _missingDepsTargetScope;

    public HomeWorkspaceView()
    {
        InitializeComponent();
    }

    public void Bind(
        IReadOnlyDictionary<string, IReadOnlyList<GameCanvasSnapshot>> gamesByPlatform,
        string? subTab,
        string hubRoot,
        Action<string, string, string> onGameSelected,
        Action<string>? onOpenToolchain = null,
        Action? onOpenWorkspace = null,
        Action<GameCanvasSnapshot>? onReconnectRom = null,
        (string TargetScope, IReadOnlyList<ToolchainToolDef> Missing)? precomputedMissingDeps = null,
        Action<GameCanvasSnapshot>? onDeleteRom = null,
        Action<GameCanvasSnapshot>? onViewInExplorer = null,
        Action<GameCanvasSnapshot>? onPrepareMod = null,
        bool downloadToolsAsNeeded = true,
        WorkspaceRegistryService? registry = null,
        IReadOnlyList<ReferenceLibraryEntry>? referenceEntries = null,
        IReadOnlyList<ResolvedProjectRecord>? resolvedProjects = null,
        Action? onCommunityPortsChanged = null,
        Action<CommunityPortEntry>? onCreateModFromCommunityPort = null)
    {
        _subTab = NormalizeSubTab(subTab);
        _hubRoot = hubRoot;
        _onGameSelected = onGameSelected;
        _onOpenToolchain = onOpenToolchain;
        _onOpenWorkspace = onOpenWorkspace;
        _onReconnectRom = onReconnectRom;
        _onDeleteRom = onDeleteRom;
        _onViewInExplorer = onViewInExplorer;
        _onPrepareMod = onPrepareMod;
        _cachedMissingDeps = precomputedMissingDeps;
        _downloadToolsAsNeeded = downloadToolsAsNeeded;
        _registry = registry;
        _referenceEntries = referenceEntries ?? [];
        _resolvedProjects = resolvedProjects ?? [];
        _onCommunityPortsChanged = onCommunityPortsChanged;
        _onCreateModFromCommunityPort = onCreateModFromCommunityPort;
        _allProjects.Clear();
        _communityPorts.Clear();

        if (_registry is not null)
        {
            _communityPorts.AddRange(CommunityPortService.GetCommunityPorts(_registry));
        }

        foreach (string plat in PlatformIds.All)
        {
            if (!gamesByPlatform.TryGetValue(plat, out var list)) continue;
            foreach (GameCanvasSnapshot snap in list)
            {
                _allProjects.Add((plat, snap));
            }
        }

        RenderActiveSubTab();
    }

    public static string NormalizeSubTab(string? raw)
        => (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "pcports" or "pc_ports" or "ports" or "projects:pcports" => SubTabPcPorts,
            _ => SubTabDecomps
        };

    public static bool IsDecompComplete(GameCanvasSnapshot snap)
        => GetDecompReadyInfo(snap).Percent >= 99.95;

    public static bool IsDecompStarted(GameCanvasSnapshot snap)
        => !IsDecompComplete(snap)
            && (GetDecompReadyInfo(snap).Percent > 0.0 || GetCleanCInfo(snap).Percent > 0.0);

    public static bool IsPcPortComplete(string platId, GameCanvasSnapshot snap)
    {
        var info = GetPcPortInfo(platId, snap);
        return !info.IsNativePc && info.Percent >= 99.95;
    }

    public static bool IsPcPortStarted(string platId, GameCanvasSnapshot snap)
    {
        var info = GetPcPortInfo(platId, snap);
        return !info.IsNativePc && info.Percent > 0.0 && info.Percent < 99.95;
    }

    public static bool IsLaunchableNativePc(string platId, GameCanvasSnapshot snap)
        => string.Equals(platId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase)
            && !snap.IsRomDisconnected
            && PortWorkspaceView.ResolveLaunchableExePath(snap) is not null;

    public static bool IsInPcPortsList(string platId, GameCanvasSnapshot snap)
        => IsPcPortComplete(platId, snap)
            || string.Equals(platId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase)
            || IsPcPortStarted(platId, snap);

    public void SetSortMode(string mode, bool? ascending = null)
    {
        string norm = NormalizeSortMode(mode);
        _sortMode = norm;
        _sortAscending = ascending ?? GetDefaultAscendingForMode(norm);
        RenderActiveSubTab();
    }

    public void ToggleSortMode(string mode)
    {
        string norm = NormalizeSortMode(mode);

        if (string.Equals(_sortMode, norm, StringComparison.OrdinalIgnoreCase))
        {
            _sortAscending = !_sortAscending;
        }
        else
        {
            _sortMode = norm;
            _sortAscending = GetDefaultAscendingForMode(norm);
        }

        RenderActiveSubTab();
    }

    public IReadOnlyList<string> GetRenderedTitles() => _renderedTitles;

    private void OnHeaderSortClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode })
        {
            ToggleSortMode(mode);
        }
    }

    private static string NormalizeSortMode(string? mode)
    {
        string norm = (mode ?? "").Trim().ToLowerInvariant();
        return norm switch
        {
            "alphabet" or "name" or "project" or "title" => "alphabet",
            "console" or "platform" => "console",
            "size" => "size",
            "completion" or "decomp" or "decomp_ready" => "completion",
            "port" or "pcport" or "pc_port" or "pc_ported" => "port",
            _ => "alphabet"
        };
    }

    private static bool GetDefaultAscendingForMode(string norm)
        => norm is "alphabet" or "console";

    private void UpdateSortHeaderVisuals()
    {
        IBrush activeText = ParseBrush("#F8FAFC", "#F8FAFC");
        IBrush idleText = ParseBrush("#8E9AB0", "#8E9AB0");
        IBrush activeAccent = ParseBrush("#3B82F6", "#3B82F6");
        string arrow = _sortAscending ? "↑" : "↓";

        void ApplyHeader(string mode, TextBlock labelTb, TextBlock arrowTb, Border accentBorder)
        {
            bool active = string.Equals(_sortMode, mode, StringComparison.OrdinalIgnoreCase);
            labelTb.Foreground = active ? activeText : idleText;
            arrowTb.Text = active ? arrow : "";
            accentBorder.Background = active ? activeAccent : Brushes.Transparent;
        }

        ApplyHeader("alphabet", HeaderSortProjectText, HeaderSortProjectArrow, HeaderSortProjectAccent);
        ApplyHeader("console", HeaderSortConsoleText, HeaderSortConsoleArrow, HeaderSortConsoleAccent);
        ApplyHeader("size", HeaderSortSizeText, HeaderSortSizeArrow, HeaderSortSizeAccent);
        ApplyHeader("completion", HeaderSortDecompText, HeaderSortDecompArrow, HeaderSortDecompAccent);
        ApplyHeader("port", HeaderSortPortText, HeaderSortPortArrow, HeaderSortPortAccent);
    }

    private void RenderActiveSubTab()
    {
        UpdateMissingDependenciesBanner();

        string renderSig = BuildRenderSignature();
        if (string.Equals(renderSig, _lastRenderSignature, StringComparison.Ordinal))
        {
            return;
        }
        _lastRenderSignature = renderSig;

        CardsScrollViewer.IsVisible = false;
        RenderProjectRows();
    }

    private string BuildRenderSignature()
    {
        var sb = new System.Text.StringBuilder(1024);
        sb.Append(_subTab).Append('|')
          .Append(_sortMode).Append('|')
          .Append(_sortAscending ? '1' : '0').Append('|');

        sb.Append(_allProjects.Count);
        foreach ((string platId, GameCanvasSnapshot snap) in _allProjects)
        {
            (double decompPct, string decompVal, string decompHex) = GetDecompReadyInfo(snap);
            (double cleanPct, string cleanVal, string cleanHex) = GetCleanCInfo(snap);
            (bool isNativePc, _, double portPct, string portVal, string portHex, string? portMeta) = GetPcPortInfo(platId, snap);
            long sizeBytes = GetSizeBytes(snap);

            sb.Append('\n')
              .Append(platId).Append('|')
              .Append(snap.Title).Append('|')
              .Append(snap.IsRomDisconnected ? '1' : '0').Append('|')
              .Append(sizeBytes).Append('|')
              .Append(snap.IsCodeSizeEstimated ? '1' : '0').Append('|')
              .Append(decompPct.ToString("0.###")).Append('|').Append(decompVal).Append('|').Append(decompHex).Append('|')
              .Append(cleanPct.ToString("0.###")).Append('|').Append(cleanVal).Append('|').Append(cleanHex).Append('|')
              .Append(isNativePc ? '1' : '0').Append('|')
              .Append(portPct.ToString("0.###")).Append('|').Append(portVal).Append('|').Append(portHex).Append('|')
              .Append(portMeta ?? "").Append('|')
              .Append(PortWorkspaceView.ResolveLaunchableExePath(snap) ?? "").Append('|')
              .Append(snap.StatusBadge);
        }
        if (_subTab == SubTabPcPorts)
        {
            sb.Append("\nCP:").Append(_communityPorts.Count);
            foreach (CommunityPortEntry cp in _communityPorts)
            {
                sb.Append('\n')
                  .Append(cp.Id).Append('|')
                  .Append(cp.Title).Append('|')
                  .Append(cp.Platform).Append('|')
                  .Append(cp.PortTier).Append('|')
                  .Append(cp.AttachedDecompPath ?? "");
            }
        }
        return sb.ToString();
    }

    private void RenderProjectRows()
    {
        UpdateSortHeaderVisuals();
        ProjectsRowsPanel.Children.Clear();
        _renderedTitles.Clear();

        bool showCommunityRows = _subTab == SubTabPcPorts && _communityPorts.Count > 0;
        IEnumerable<(string PlatformId, GameCanvasSnapshot Snap)> scopedProjects = _subTab == SubTabPcPorts
            ? _allProjects.Where(x => IsInPcPortsList(x.PlatformId, x.Snap))
            : _allProjects;

        List<(string PlatformId, GameCanvasSnapshot Snap)> filtered = SortProjects(scopedProjects).ToList();
        foreach (var item in filtered)
        {
            _renderedTitles.Add(item.Snap.Title);
        }

        if (filtered.Count == 0 && !showCommunityRows)
        {
            EmptyStateTitleText.Text = _subTab == SubTabPcPorts
                ? "No PC ports started or connected yet"
                : "No games connected yet";
            EmptyStateBorder.IsVisible = true;
            ProjectsTableBorder.IsVisible = false;
            CardsScrollViewer.IsVisible = false;
            return;
        }

        EmptyStateBorder.IsVisible = false;
        CardsScrollViewer.IsVisible = false;
        ProjectsTableBorder.IsVisible = true;

        IBrush cellDividerBrush = ParseBrush("#1E2230", "#1E2230");
        IBrush rowDividerBrush = ParseBrush("#1D202C", "#1D202C");
        IBrush titleBrush = ParseBrush("#F8FAFC", "#F8FAFC");
        IBrush sizeBrush = ParseBrush("#CBD5E1", "#CBD5E1");
        IBrush mutedBrush = ParseBrush("#64748B", "#64748B");
        IBrush emptyDashBrush = ParseBrush("#475569", "#475569");

        for (int i = 0; i < filtered.Count; i++)
        {
            (string platId, GameCanvasSnapshot snap) = filtered[i];
            string capturedPlat = platId;
            string capturedTitle = snap.Title;

            string platLabel = GameLibraryService.FormatPlatformShortBadge(platId);
            string platHex = platId switch
            {
                PlatformIds.N64 => "#EF4444",
                PlatformIds.Ps2 => "#3B82F6",
                PlatformIds.Ps1 => "#A855F7",
                PlatformIds.Saturn => "#F59E0B",
                PlatformIds.Psp => "#06B6D4",
                PlatformIds.PsVita => "#EC4899",
                PlatformIds.WiiU => "#0EA5E9",
                PlatformIds.Pc => "#22C55E",
                _ => "#94A3B8"
            };
            string platBadgeBgHex = platId switch
            {
                PlatformIds.N64 => "#DC2626",
                PlatformIds.Ps2 => "#2563EB",
                PlatformIds.Ps1 => "#9333EA",
                PlatformIds.Saturn => "#D97706",
                PlatformIds.Psp => "#0891B2",
                PlatformIds.PsVita => "#DB2777",
                PlatformIds.WiiU => "#0284C7",
                PlatformIds.Pc => "#16A34A",
                _ => "#475569"
            };

            long sizeBytes = GetSizeBytes(snap);
            (double cleanPct, string cleanVal, string cleanHex) = GetDecompReadyInfo(snap);
            (bool isNativePc, _, double portPct, string portVal, string resolvedPortHex, string? portMeta) =
                GetPcPortInfo(platId, snap);

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions(TableColumns),
                MinHeight = 46
            };

            // Col 0: Project (platform accent bar + game title)
            var projectInner = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var accentStrip = new Border
            {
                Width = 3,
                Height = 20,
                CornerRadius = new CornerRadius(1.5),
                Background = ParseBrush(snap.IsRomDisconnected ? "#DC2626" : platHex, "#3B82F6"),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var titleTb = new TextBlock
            {
                Text = GameLibraryService.CleanDisplayTitle(snap.Title),
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Foreground = titleBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(accentStrip, 0);
            Grid.SetColumn(titleTb, 1);
            projectInner.Children.Add(accentStrip);
            projectInner.Children.Add(titleTb);

            var projectCell = new Border
            {
                BorderBrush = cellDividerBrush,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(14, 8, 12, 8),
                Child = projectInner
            };
            Grid.SetColumn(projectCell, 0);
            rowGrid.Children.Add(projectCell);

            // Col 1: Console pill
            var consolePill = new Border
            {
                Background = ParseBrush(platBadgeBgHex, "#2563EB"),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(9, 2.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = platLabel,
                    FontSize = 10.5,
                    FontWeight = FontWeight.ExtraBold,
                    Foreground = ParseBrush("#FFFFFF", "#FFFFFF"),
                    LetterSpacing = 0.4
                }
            };
            var consoleCell = new Border
            {
                BorderBrush = cellDividerBrush,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(10, 8),
                Child = consolePill
            };
            Grid.SetColumn(consoleCell, 1);
            rowGrid.Children.Add(consoleCell);

            // Col 2: Size
            string sizeLabel = sizeBytes > 0
                ? (snap.IsCodeSizeEstimated ? $"~{FormatBytes(sizeBytes)}" : FormatBytes(sizeBytes))
                : "—";
            var sizeTb = new TextBlock
            {
                Text = sizeLabel,
                FontSize = 12,
                FontWeight = FontWeight.Medium,
                Foreground = sizeBytes > 0 ? sizeBrush : emptyDashBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (snap.IsCodeSizeEstimated && sizeBytes > 0)
            {
                ToolTip.SetTip(sizeTb, $"Estimated game code size ({snap.CodeSizeEstimateNote ?? "binary scan"}) — updates to exact measured size once decomp begins");
            }
            var sizeCell = new Border
            {
                BorderBrush = cellDividerBrush,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(12, 8),
                Child = sizeTb
            };
            Grid.SetColumn(sizeCell, 2);
            rowGrid.Children.Add(sizeCell);

            if (snap.IsRomDisconnected)
            {
                var discText = new TextBlock
                {
                    Text = "Disconnected",
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ParseBrush("#FCA5A5", "#FCA5A5"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                };

                var reconnectBtn = new Button
                {
                    Classes = { "secondaryPillBtn" },
                    Content = "Reconnect?",
                    Background = ParseBrush("#36200D", "#36200D"),
                    BorderBrush = ParseBrush("#D97706", "#D97706"),
                    Foreground = ParseBrush("#FCD34D", "#FCD34D"),
                    MinHeight = 26,
                    Padding = new Thickness(10, 2),
                    FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                GameCanvasSnapshot capturedSnap = snap;
                reconnectBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    _onReconnectRom?.Invoke(capturedSnap);
                };

                var discRow = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(discText, 0);
                Grid.SetColumn(reconnectBtn, 1);
                discRow.Children.Add(discText);
                discRow.Children.Add(reconnectBtn);

                var discCell = new Border
                {
                    Padding = new Thickness(12, 6),
                    Child = discRow
                };
                Grid.SetColumn(discCell, 3);
                Grid.SetColumnSpan(discCell, 2);
                rowGrid.Children.Add(discCell);
            }
            else
            {
                // Col 3: Decomp Ready
                Control decompContent = BuildProgressSegment(cleanPct, cleanVal, cleanHex, null);
                var decompCell = new Border
                {
                    BorderBrush = cellDividerBrush,
                    BorderThickness = new Thickness(0, 0, 1, 0),
                    Padding = new Thickness(12, 8),
                    Child = decompContent
                };
                Grid.SetColumn(decompCell, 3);
                rowGrid.Children.Add(decompCell);

                // Col 4: PC Ported
                Control portContent = isNativePc
                    ? new Border
                    {
                        Background = ParseBrush("#0F2419", "#0F2419"),
                        BorderBrush = ParseBrush("#166534", "#166534"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(9, 3),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = "Native PC",
                            FontSize = 11,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = ParseBrush("#4ADE80", "#4ADE80")
                        }
                    }
                    : BuildProgressSegment(portPct, portVal, resolvedPortHex, portMeta);

                var portCellBtn = new Button
                {
                    Classes = { "projectPortCellBtn" },
                    Content = portContent
                };
                ToolTip.SetTip(portCellBtn, isNativePc
                    ? $"Open {snap.Title} ({platLabel}) in PC Mod / Port"
                    : $"Open {snap.Title} ({platLabel}) in PC Port");
                portCellBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    _onGameSelected?.Invoke(capturedPlat, capturedTitle, MainWindow.ViewPcPort);
                };

                if (_subTab == SubTabPcPorts && isNativePc && !snap.IsRomDisconnected)
                {
                    string? exePath = PortWorkspaceView.ResolveLaunchableExePath(snap);
                    GameCanvasSnapshot capturedSnap = snap;
                    var launchBtn = new Button
                    {
                        Classes = { "primaryPillBtn" },
                        Content = "Launch Vanilla",
                        Background = ParseBrush("#065F46", "#065F46"),
                        BorderBrush = ParseBrush("#10B981", "#10B981"),
                        Foreground = ParseBrush("#6EE7B7", "#6EE7B7"),
                        MinHeight = 24,
                        Padding = new Thickness(9, 2),
                        FontSize = 11,
                        IsEnabled = exePath is not null,
                        Opacity = exePath is not null ? 1.0 : 0.45,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    ToolTip.SetTip(launchBtn, exePath is not null
                        ? $"Launch Vanilla ({exePath})"
                        : "No launchable executable found for this PC game");
                    launchBtn.Click += (_, ev) =>
                    {
                        ev.Handled = true;
                        PortWorkspaceView.TryLaunchGameExecutable(capturedSnap);
                    };

                    var nativeCell = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("Auto,8,Auto"),
                        Margin = new Thickness(12, 8),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    portCellBtn.Padding = new Thickness(0);
                    Grid.SetColumn(portCellBtn, 0);
                    Grid.SetColumn(launchBtn, 2);
                    nativeCell.Children.Add(portCellBtn);
                    nativeCell.Children.Add(launchBtn);
                    Grid.SetColumn(nativeCell, 4);
                    rowGrid.Children.Add(nativeCell);
                }
                else
                {
                    Grid.SetColumn(portCellBtn, 4);
                    rowGrid.Children.Add(portCellBtn);
                }
            }

            var rowSurface = new Border
            {
                Classes = { "projectRowSurface" },
                BorderBrush = rowDividerBrush,
                BorderThickness = (i == filtered.Count - 1 && !showCommunityRows) ? new Thickness(0) : new Thickness(0, 0, 0, 1),
                Child = rowGrid
            };
            if (snap.IsRomDisconnected)
            {
                rowSurface.Classes.Add("disconnected");
            }
            else if (i % 2 == 1)
            {
                rowSurface.Classes.Add("alt");
            }

            var btn = new Button
            {
                Classes = { "projectRowBtn" },
                Content = rowSurface,
                ContextMenu = BuildProjectContextMenu(platId, snap)
            };
            bool isPcPortsTab = _subTab == SubTabPcPorts;
            ToolTip.SetTip(btn, isPcPortsTab
                ? $"Open {snap.Title} ({platLabel}) PC Port"
                : $"Open {snap.Title} ({platLabel}) Decomp");
            btn.Click += (_, _) => _onGameSelected?.Invoke(
                capturedPlat,
                capturedTitle,
                isPcPortsTab ? MainWindow.ViewPcPort : MainWindow.ViewObserver);
            ProjectsRowsPanel.Children.Add(btn);
        }

        if (showCommunityRows)
        {
            List<CommunityPortEntry> sortedCommunity = _communityPorts
                .OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
            for (int c = 0; c < sortedCommunity.Count; c++)
            {
                CommunityPortEntry cp = sortedCommunity[c];
                _renderedTitles.Add(cp.Title);
                bool isAlt = (filtered.Count + c) % 2 == 1;
                bool isLast = c == sortedCommunity.Count - 1;
                ProjectsRowsPanel.Children.Add(BuildCommunityPortRow(cp, isAlt, isLast));
            }
        }
    }

    private Button BuildCommunityPortRow(CommunityPortEntry port, bool isAlt, bool isLast)
    {
        IBrush cellDividerBrush = ParseBrush("#1E2230", "#1E2230");
        IBrush rowDividerBrush = ParseBrush("#1D202C", "#1D202C");
        IBrush titleBrush = ParseBrush("#F8FAFC", "#F8FAFC");
        IBrush mutedBrush = ParseBrush("#64748B", "#64748B");

        var rowGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(TableColumns),
            MinHeight = 46
        };

        bool isSdk = string.Equals(port.PortTier, CommunityPortTierIds.OfficialSdk, StringComparison.OrdinalIgnoreCase);
        string plat = (port.Platform ?? PlatformIds.Pc).ToUpperInvariant();
        string badgeBg = port.Platform?.ToLowerInvariant() switch
        {
            PlatformIds.N64 => "#DC2626",
            PlatformIds.Ps2 => "#2563EB",
            PlatformIds.Ps1 => "#9333EA",
            PlatformIds.Saturn => "#D97706",
            PlatformIds.Psp => "#0891B2",
            PlatformIds.PsVita => "#DB2777",
            PlatformIds.WiiU => "#0284C7",
            "xbox" => "#059669",
            PlatformIds.Pc => "#16A34A",
            _ => "#475569"
        };

        // Col 0: Title + Official Mod SDK / Bare Recomp badge
        var leftStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        leftStack.Children.Add(new TextBlock
        {
            Text = port.Title,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = titleBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        leftStack.Children.Add(new Border
        {
            Background = ParseBrush(isSdk ? "#0D2B2A" : "#2E1F0B", "#0D2B2A"),
            BorderBrush = ParseBrush(isSdk ? "#14B8A6" : "#F59E0B", "#14B8A6"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = isSdk ? "Mod SDK" : "Bare Recomp",
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush(isSdk ? "#2DD4BF" : "#FBBF24", "#2DD4BF")
            }
        });

        var titleInner = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), VerticalAlignment = VerticalAlignment.Center };
        var strip = new Border
        {
            Width = 3,
            Height = 20,
            CornerRadius = new CornerRadius(1.5),
            Background = ParseBrush(isSdk ? "#14B8A6" : "#F59E0B", "#14B8A6"),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(leftStack, 1);
        titleInner.Children.Add(strip);
        titleInner.Children.Add(leftStack);

        var titleCell = new Border
        {
            BorderBrush = cellDividerBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(14, 8, 12, 8),
            Child = titleInner
        };
        Grid.SetColumn(titleCell, 0);
        rowGrid.Children.Add(titleCell);

        // Col 1: Console
        var consoleCell = new Border
        {
            BorderBrush = cellDividerBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(10, 8),
            Child = new Border
            {
                Background = ParseBrush(badgeBg, "#475569"),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(9, 2.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = plat,
                    FontSize = 10.5,
                    FontWeight = FontWeight.ExtraBold,
                    Foreground = ParseBrush("#FFFFFF", "#FFFFFF"),
                    LetterSpacing = 0.4
                }
            }
        };
        Grid.SetColumn(consoleCell, 1);
        rowGrid.Children.Add(consoleCell);

        // Col 2: Size / Origin
        var sizeCell = new Border
        {
            BorderBrush = cellDividerBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(12, 8),
            Child = new TextBlock
            {
                Text = "Community",
                FontSize = 11.5,
                FontWeight = FontWeight.Medium,
                Foreground = mutedBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(sizeCell, 2);
        rowGrid.Children.Add(sizeCell);

        // Col 3: Attached Decomp / Reference SDK
        string sdkText = !string.IsNullOrWhiteSpace(port.AttachedDecompPath)
            ? $"SDK: {System.IO.Path.GetFileName(port.AttachedDecompPath.TrimEnd(System.IO.Path.DirectorySeparatorChar))}"
            : "No SDK attached";
        var decompCell = new Border
        {
            BorderBrush = cellDividerBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(12, 8),
            Child = new TextBlock
            {
                Text = sdkText,
                FontSize = 11.5,
                FontWeight = FontWeight.Medium,
                Foreground = !string.IsNullOrWhiteSpace(port.AttachedDecompPath)
                    ? ParseBrush("#60A5FA", "#60A5FA")
                    : mutedBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(decompCell, 3);
        rowGrid.Children.Add(decompCell);

        // Col 4: Community badge + '+ Mod' spawn button
        CommunityPortEntry capturedPort = port;
        var communityPill = new Border
        {
            Background = ParseBrush("#0F2419", "#0F2419"),
            BorderBrush = ParseBrush("#166534", "#166534"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(9, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "Community",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = ParseBrush("#4ADE80", "#4ADE80")
            }
        };

        var createModBtn = new Button
        {
            Classes = { "primaryPillBtn" },
            Background = ParseBrush("#6D28D9", "#6D28D9"),
            BorderBrush = ParseBrush("#A855F7", "#A855F7"),
            Content = "+ Mod",
            MinHeight = 24,
            Padding = new Thickness(10, 2),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(createModBtn, $"Create a new mod workspace targeting {port.Title}");
        createModBtn.Click += (_, ev) =>
        {
            ev.Handled = true;
            _onCreateModFromCommunityPort?.Invoke(capturedPort);
        };

        var portCell = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,8,Auto"),
            Margin = new Thickness(12, 8),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(communityPill, 0);
        Grid.SetColumn(createModBtn, 2);
        portCell.Children.Add(communityPill);
        portCell.Children.Add(createModBtn);
        Grid.SetColumn(portCell, 4);
        rowGrid.Children.Add(portCell);

        var rowSurface = new Border
        {
            Classes = { "projectRowSurface" },
            BorderBrush = rowDividerBrush,
            BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            Child = rowGrid
        };
        if (isAlt) rowSurface.Classes.Add("alt");

        var menuItems = new List<MenuItem>();
        var modItem = new MenuItem { Header = "Create New Mod…" };
        modItem.Click += (_, _) => _onCreateModFromCommunityPort?.Invoke(capturedPort);
        menuItems.Add(modItem);

        var launchItem = new MenuItem { Header = "Launch Port (Vanilla)" };
        launchItem.Click += (_, _) => LaunchCommunityPort(capturedPort);
        menuItems.Add(launchItem);

        var openFolderItem = new MenuItem { Header = "Open Port Folder" };
        openFolderItem.Click += (_, _) => OpenFolderSafe(capturedPort.InstallPath);
        menuItems.Add(openFolderItem);

        if (!string.IsNullOrWhiteSpace(capturedPort.UpstreamUrl))
        {
            var upstreamItem = new MenuItem { Header = "Open Upstream GitHub" };
            upstreamItem.Click += (_, _) => OpenUrlSafe(capturedPort.UpstreamUrl!);
            menuItems.Add(upstreamItem);
        }

        menuItems.Add(new MenuItem { Header = "-" });
        var removeItem = new MenuItem { Header = "Remove Community Port" };
        removeItem.Click += (_, _) =>
        {
            if (_registry is not null && CommunityPortService.RemoveCommunityPort(_registry, capturedPort.Id))
            {
                _onCommunityPortsChanged?.Invoke();
            }
        };
        menuItems.Add(removeItem);

        var rowBtn = new Button
        {
            Classes = { "projectRowBtn" },
            Content = rowSurface,
            ContextMenu = new ContextMenu { ItemsSource = menuItems }
        };
        ToolTip.SetTip(rowBtn, $"{port.Title} ({(isSdk ? "Official Mod SDK" : "Bare-Bones Recomp")}) — click to create a Mod");
        rowBtn.Click += (_, _) => _onCreateModFromCommunityPort?.Invoke(capturedPort);
        return rowBtn;
    }

    public void SetOverlayOnlyMode(bool overlayOnly)
    {
        _overlayOnlyMode = overlayOnly;
        if (overlayOnly)
        {
            MissingDepsBannerBtn.IsVisible = false;
            EmptyStateBorder.IsVisible = false;
            ProjectsTableBorder.IsVisible = false;
            CardsScrollViewer.IsVisible = false;
        }
    }

    public void BindForCommunityPortModal(
        WorkspaceRegistryService registry,
        IReadOnlyList<ReferenceLibraryEntry> referenceEntries,
        IReadOnlyList<ResolvedProjectRecord> resolvedProjects,
        Action onCommunityPortsChanged)
    {
        _registry = registry;
        _referenceEntries = referenceEntries;
        _resolvedProjects = resolvedProjects;
        _onCommunityPortsChanged = onCommunityPortsChanged;
    }

    public async Task TriggerConnectCommunityPortAsync()
    {
        string? folder = await PickFolderAsync("Select Community Port or Recomp Folder");
        if (string.IsNullOrWhiteSpace(folder) && _overlayOnlyMode)
        {
            IsVisible = false;
            CommunityPortModalClosed?.Invoke();
            return;
        }
        OpenCommunityPortModal(folder);
    }

    private void OpenCommunityPortModal(string? folderPath)
    {
        CommunityPortErrorText.IsVisible = false;
        CommunityPortErrorText.Text = "";
        _pendingCommunityInspection = null;

        if (!string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath))
        {
            CommunityPortInspection insp = CommunityPortService.InspectPortFolder(folderPath, _referenceEntries, _resolvedProjects);
            _pendingCommunityInspection = insp;
            CommunityPortPathBox.Text = insp.RootPath;
            CommunityPortTitleBox.Text = insp.SuggestedTitle;
            CommunityPortPlatformCombo.SelectedIndex = insp.SuggestedPlatform switch
            {
                PlatformIds.N64 => 1,
                PlatformIds.Ps1 => 2,
                "xbox" => 3,
                PlatformIds.Pc => 4,
                _ => 0
            };
            CommunityPortTierCombo.SelectedIndex = insp.SuggestedTier == CommunityPortTierIds.OfficialSdk ? 0 : 1;
            CommunityPortModDirBox.Text = insp.DetectedModLoadDir ?? "";
            CommunityPortUpstreamBox.Text = insp.DetectedUpstreamUrl ?? "";
            CommunityPortSourceBox.Text = insp.DetectedSourceRepoPath ?? "";
            CommunityPortSdkBox.Text = insp.MatchedDecompPath ?? "";
            CommunityPortInspectText.Text = insp.Notes.Count > 0
                ? string.Join(" · ", insp.Notes)
                : "Folder inspected — adjust details if needed.";
        }
        else
        {
            CommunityPortPathBox.Text = folderPath ?? "";
            CommunityPortTitleBox.Text = "";
            CommunityPortPlatformCombo.SelectedIndex = 0;
            CommunityPortTierCombo.SelectedIndex = 0;
            CommunityPortModDirBox.Text = "";
            CommunityPortUpstreamBox.Text = "";
            CommunityPortSourceBox.Text = "";
            CommunityPortSdkBox.Text = "";
            CommunityPortInspectText.Text = "Select the compiled port release folder or recomp directory.";
        }

        if (_overlayOnlyMode)
        {
            IsVisible = true;
            SetOverlayOnlyMode(true);
        }
        CommunityPortModalOverlay.IsVisible = true;
    }

    private async void OnBrowseCommunityPortFolderClicked(object? sender, RoutedEventArgs e)
    {
        string? folder = await PickFolderAsync("Select Community Port / Recomp Folder");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            OpenCommunityPortModal(folder);
        }
    }

    private async void OnBrowseCommunityPortSourceClicked(object? sender, RoutedEventArgs e)
    {
        string? folder = await PickFolderAsync("Select Community Port Source Repo");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            CommunityPortSourceBox.Text = folder;
        }
    }

    private async void OnBrowseCommunityPortSdkClicked(object? sender, RoutedEventArgs e)
    {
        string? folder = await PickFolderAsync("Select Matching Decomp or Reference Folder");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            CommunityPortSdkBox.Text = folder;
        }
    }

    private void OnCommunityPortCancelClicked(object? sender, RoutedEventArgs e)
    {
        CommunityPortModalOverlay.IsVisible = false;
        if (_overlayOnlyMode)
        {
            IsVisible = false;
        }
        CommunityPortModalClosed?.Invoke();
    }

    private void OnCommunityPortSaveClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_registry is null)
            {
                throw new InvalidOperationException("Workspace registry is not initialized.");
            }
            string path = (CommunityPortPathBox.Text ?? "").Trim();
            string title = (CommunityPortTitleBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                throw new InvalidOperationException("Please choose an existing port or recomp folder.");
            }
            if (string.IsNullOrWhiteSpace(title))
            {
                throw new InvalidOperationException("Please enter a title for the community port.");
            }

            CommunityPortInspection insp = _pendingCommunityInspection is not null
                && string.Equals(_pendingCommunityInspection.RootPath, System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
                ? _pendingCommunityInspection
                : CommunityPortService.InspectPortFolder(path, _referenceEntries, _resolvedProjects);

            string plat = (CommunityPortPlatformCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? insp.SuggestedPlatform;
            string tier = (CommunityPortTierCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? insp.SuggestedTier;
            string upstream = (CommunityPortUpstreamBox.Text ?? "").Trim();
            string modLoadDir = (CommunityPortModDirBox.Text ?? "").Trim();
            string srcRepo = (CommunityPortSourceBox.Text ?? "").Trim();
            string sdkPath = (CommunityPortSdkBox.Text ?? "").Trim();

            ModSdkContract? contract = tier == CommunityPortTierIds.OfficialSdk
                ? (insp.DefaultContract ?? CommunityPortService.CreateDefaultContractForMod(title, title, upstream, modLoadDir))
                : null;
            if (contract is not null)
            {
                contract.PortName = title;
                if (!string.IsNullOrWhiteSpace(upstream)) contract.UpstreamUrl = upstream;
                if (!string.IsNullOrWhiteSpace(modLoadDir))
                {
                    contract.ModRootInGame = $"{modLoadDir.Trim('/', '\\')}/{{mod_id}}";
                }
            }

            var entry = new CommunityPortEntry
            {
                Title = title,
                Platform = plat,
                InstallPath = path,
                SourceRepoPath = string.IsNullOrWhiteSpace(srcRepo) ? null : srcRepo,
                UpstreamUrl = string.IsNullOrWhiteSpace(upstream) ? null : upstream,
                ExeRelativePath = insp.DetectedExeRelative,
                PortTier = tier,
                RecompEngine = insp.DetectedEngine,
                ModLoadDirectory = string.IsNullOrWhiteSpace(modLoadDir) ? insp.DetectedModLoadDir : modLoadDir,
                AttachedDecompPath = string.IsNullOrWhiteSpace(sdkPath) ? null : sdkPath,
                DefaultContract = contract
            };

            CommunityPortService.SaveCommunityPort(_registry, entry);
            CommunityPortModalOverlay.IsVisible = false;
            if (_overlayOnlyMode)
            {
                IsVisible = false;
            }
            _onCommunityPortsChanged?.Invoke();
            CommunityPortModalClosed?.Invoke();
        }
        catch (Exception ex)
        {
            CommunityPortErrorText.Text = ex.Message;
            CommunityPortErrorText.IsVisible = true;
        }
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is null) return null;
        IReadOnlyList<IStorageFolder> picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        return picked.FirstOrDefault()?.TryGetLocalPath();
    }

    private static void LaunchCommunityPort(CommunityPortEntry port)
    {
        try
        {
            string? exeRel = port.ExeRelativePath ?? ModWorkspaceService.TryFindRecommendedExeRelative(port.InstallPath, port.Title);
            if (string.IsNullOrWhiteSpace(exeRel)) return;
            string full = System.IO.Path.Combine(port.InstallPath, exeRel.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (!File.Exists(full)) return;
            PreparedExecutableLaunch launch = PlatformShell.PrepareExecutableLaunch(
                full,
                "",
                System.IO.Path.GetDirectoryName(full) ?? port.InstallPath);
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

    private static void OpenFolderSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        PlatformShell.OpenFolder(path);
    }

    private static void OpenUrlSafe(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        PlatformShell.OpenUrl(url);
    }

    private void RenderDecompsCardView()
    {
        ProjectsTableBorder.IsVisible = false;
        EmptyStateBorder.IsVisible = false;
        CardsScrollViewer.IsVisible = true;
        CardsSectionsPanel.Children.Clear();
        _renderedTitles.Clear();

        List<(string PlatformId, GameCanvasSnapshot Snap)> completed = _allProjects
            .Where(x => IsDecompComplete(x.Snap))
            .OrderBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<(string PlatformId, GameCanvasSnapshot Snap)> started = _allProjects
            .Where(x => IsDecompStarted(x.Snap))
            .OrderByDescending(x => Math.Max(GetDecompReadyInfo(x.Snap).Percent, GetCleanCInfo(x.Snap).Percent))
            .ThenBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var x in completed) _renderedTitles.Add(x.Snap.Title);
        foreach (var x in started) _renderedTitles.Add(x.Snap.Title);

        CardsSectionsPanel.Children.Add(BuildCardSection(
            "100% Complete",
            "#10B981",
            completed.Select(x => BuildDecompCard(x.PlatformId, x.Snap, isComplete: true)),
            "No 100% Decomp Ready projects yet."));

        CardsSectionsPanel.Children.Add(BuildCardSection(
            "In Progress",
            "#38BDF8",
            started.Select(x => BuildDecompCard(x.PlatformId, x.Snap, isComplete: false)),
            "No started decomps in progress."));
    }

    private void RenderPcPortsCardView()
    {
        ProjectsTableBorder.IsVisible = false;
        EmptyStateBorder.IsVisible = false;
        CardsScrollViewer.IsVisible = true;
        CardsSectionsPanel.Children.Clear();
        _renderedTitles.Clear();

        List<(string PlatformId, GameCanvasSnapshot Snap)> completed = _allProjects
            .Where(x => IsPcPortComplete(x.PlatformId, x.Snap))
            .OrderBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<(string PlatformId, GameCanvasSnapshot Snap)> nativePc = _allProjects
            .Where(x => string.Equals(x.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<(string PlatformId, GameCanvasSnapshot Snap)> started = _allProjects
            .Where(x => IsPcPortStarted(x.PlatformId, x.Snap))
            .OrderByDescending(x => GetPcPortInfo(x.PlatformId, x.Snap).Percent)
            .ThenBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var x in completed) _renderedTitles.Add(x.Snap.Title);
        foreach (var x in nativePc) _renderedTitles.Add(x.Snap.Title);
        foreach (var x in started) _renderedTitles.Add(x.Snap.Title);

        CardsSectionsPanel.Children.Add(BuildCardSection(
            "100% Complete",
            "#10B981",
            completed.Select(x => BuildPcPortCard(x.PlatformId, x.Snap, isComplete: true)),
            "No 100% complete PC ports yet."));

        if (nativePc.Count > 0)
        {
            CardsSectionsPanel.Children.Add(BuildCardSection(
                "Native PC Games",
                "#22C55E",
                nativePc.Select(x => BuildNativePcPortCard(x.PlatformId, x.Snap)),
                "No native PC games connected yet."));
        }

        CardsSectionsPanel.Children.Add(BuildCardSection(
            "In Progress",
            "#3B82F6",
            started.Select(x => BuildPcPortCard(x.PlatformId, x.Snap, isComplete: false)),
            "No started PC ports in progress."));
    }

    private static StackPanel BuildCardSection(
        string title,
        string dotHex,
        IEnumerable<Control> cards,
        string emptyText)
    {
        var section = new StackPanel { Spacing = 10 };

        var headerLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        headerLeft.Children.Add(new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = ParseBrush(dotHex, "#10B981"),
            VerticalAlignment = VerticalAlignment.Center
        });
        headerLeft.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            VerticalAlignment = VerticalAlignment.Center
        });

        section.Children.Add(headerLeft);

        var wrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2, 0, 0)
        };
        int added = 0;
        foreach (Control card in cards)
        {
            wrap.Children.Add(card);
            added++;
        }

        if (added == 0)
        {
            section.Children.Add(new Border
            {
                Background = ParseBrush("#11131B", "#11131B"),
                BorderBrush = ParseBrush("#202432", "#202432"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(16, 14),
                Child = new TextBlock
                {
                    Text = emptyText,
                    FontSize = 12,
                    Foreground = ParseBrush("#64748B", "#64748B")
                }
            });
        }
        else
        {
            section.Children.Add(wrap);
        }

        return section;
    }

    private Control BuildDecompCard(string platId, GameCanvasSnapshot snap, bool isComplete)
    {
        (double readyPct, _, _) = GetDecompReadyInfo(snap);
        (double cleanPct, _, _) = GetCleanCInfo(snap);

        bool pendingExport = !isComplete && cleanPct >= 99.95;
        string accentHex = isComplete ? "#10B981" : (pendingExport ? "#F59E0B" : "#38BDF8");
        string pillBgHex = isComplete ? "#0B291E" : (pendingExport ? "#2B1E0A" : "#0F2233");
        string pillBorderHex = isComplete ? "#065F46" : (pendingExport ? "#B45309" : "#1D4E78");
        string pillFgHex = isComplete ? "#34D399" : (pendingExport ? "#FBBF24" : "#38BDF8");
        string pillText = isComplete ? "100% Ready" : (pendingExport ? "Pending Export" : $"Clean C {cleanPct:0.0}%");

        double barPct = isComplete ? 100.0 : (cleanPct > 0.0 ? cleanPct : readyPct);

        return BuildProjectCard(
            platId,
            snap,
            accentHex,
            pillBgHex,
            pillBorderHex,
            pillFgHex,
            pillText,
            detailLine: null,
            barPct,
            isComplete ? "completed-decomp" : "inprogress",
            MainWindow.ViewObserver);
    }

    private Control BuildPcPortCard(string platId, GameCanvasSnapshot snap, bool isComplete)
    {
        (_, _, double portPct, _, _, _) = GetPcPortInfo(platId, snap);
        int wired = snap.PortReport?.WiredCount ?? 0;
        int total = snap.PortReport?.TotalCount ?? PortBoilerplateAuditor.Ps2StandardCapabilityCount;
        bool hasExe = !string.IsNullOrWhiteSpace(snap.PortReport?.ExePath) && File.Exists(snap.PortReport.ExePath);

        string accentHex = isComplete ? "#10B981" : "#3B82F6";
        string pillBgHex = isComplete ? "#0B291E" : "#13213D";
        string pillBorderHex = isComplete ? "#065F46" : "#1E40AF";
        string pillFgHex = isComplete ? "#34D399" : "#60A5FA";
        string pillText = isComplete ? "100%" : $"{portPct:0.0}%";

        string detailLine = isComplete
            ? (hasExe ? $"{wired}/{total} capabilities wired · Executable ready" : $"{wired}/{total} capabilities wired")
            : $"{wired} of {total} capabilities wired";

        return BuildProjectCard(
            platId,
            snap,
            accentHex,
            pillBgHex,
            pillBorderHex,
            pillFgHex,
            pillText,
            detailLine,
            isComplete ? 100.0 : portPct,
            isComplete ? "completed-port" : "inprogress",
            MainWindow.ViewPcPort);
    }

    private Control BuildNativePcPortCard(string platId, GameCanvasSnapshot snap)
    {
        string? exePath = PortWorkspaceView.ResolveLaunchableExePath(snap);

        string detailLine = exePath is not null
            ? $"{System.IO.Path.GetFileName(exePath)} · Ready to launch"
            : "Executable not found";

        Control? extraFooter = null;
        if (!snap.IsRomDisconnected)
        {
            GameCanvasSnapshot capturedSnap = snap;
            var launchBtn = new Button
            {
                Classes = { "primaryPillBtn" },
                Content = "Launch Vanilla",
                Background = ParseBrush("#065F46", "#065F46"),
                BorderBrush = ParseBrush("#10B981", "#10B981"),
                Foreground = ParseBrush("#6EE7B7", "#6EE7B7"),
                MinHeight = 26,
                Padding = new Thickness(11, 3),
                FontSize = 11,
                IsEnabled = exePath is not null,
                Opacity = exePath is not null ? 1.0 : 0.45,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(launchBtn, exePath is not null
                ? $"Launch Vanilla ({exePath})"
                : "No launchable executable found for this PC game");
            launchBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                PortWorkspaceView.TryLaunchGameExecutable(capturedSnap);
            };

            var openHint = new TextBlock
            {
                Text = "Open →",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = ParseBrush("#64748B", "#64748B"),
                VerticalAlignment = VerticalAlignment.Center
            };

            var actionRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(launchBtn, 0);
            Grid.SetColumn(openHint, 2);
            actionRow.Children.Add(launchBtn);
            actionRow.Children.Add(openHint);
            extraFooter = actionRow;
        }

        return BuildProjectCard(
            platId,
            snap,
            topAccentHex: "#22C55E",
            pillBgHex: "#0F2419",
            pillBorderHex: "#166534",
            pillFgHex: "#4ADE80",
            statusPillText: "Vanilla",
            detailLine: detailLine,
            progressPct: exePath is not null ? 100.0 : 0.0,
            surfaceClass: "completed-port",
            targetView: MainWindow.ViewPcPort,
            extraFooter: extraFooter,
            showProgressBar: false);
    }

    private Button BuildProjectCard(
        string platId,
        GameCanvasSnapshot snap,
        string topAccentHex,
        string pillBgHex,
        string pillBorderHex,
        string pillFgHex,
        string statusPillText,
        string? detailLine,
        double progressPct,
        string surfaceClass,
        string targetView,
        Control? extraFooter = null,
        bool showProgressBar = true)
    {
        (string platLabel, _, string platBadgeBgHex) = GetPlatformColors(platId);
        long sizeBytes = GetSizeBytes(snap);

        var cardGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto") };

        var topStrip = new Border
        {
            Height = 3,
            Background = ParseBrush(snap.IsRomDisconnected ? "#DC2626" : topAccentHex, "#3B82F6")
        };
        Grid.SetRow(topStrip, 0);
        cardGrid.Children.Add(topStrip);

        var body = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(14, 12, 14, 12)
        };

        // Top row: console badge + size on left, status pill on right
        var metaRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto") };
        var consolePill = new Border
        {
            Background = ParseBrush(platBadgeBgHex, "#2563EB"),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = platLabel,
                FontSize = 10,
                FontWeight = FontWeight.ExtraBold,
                Foreground = ParseBrush("#FFFFFF", "#FFFFFF"),
                LetterSpacing = 0.4
            }
        };
        Grid.SetColumn(consolePill, 0);
        metaRow.Children.Add(consolePill);

        if (sizeBytes > 0)
        {
            var sizeTb = new TextBlock
            {
                Text = snap.IsCodeSizeEstimated ? $"~{FormatBytes(sizeBytes)}" : FormatBytes(sizeBytes),
                FontSize = 11,
                FontWeight = FontWeight.Medium,
                Foreground = ParseBrush("#64748B", "#64748B"),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            if (snap.IsCodeSizeEstimated)
            {
                ToolTip.SetTip(sizeTb, $"Estimated game code size ({snap.CodeSizeEstimateNote ?? "binary scan"}) — updates to exact measured size once decomp begins");
            }
            Grid.SetColumn(sizeTb, 1);
            metaRow.Children.Add(sizeTb);
        }

        var statusPill = new Border
        {
            Background = ParseBrush(pillBgHex, "#13213D"),
            BorderBrush = ParseBrush(pillBorderHex, "#1E40AF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = statusPillText,
                FontSize = 10.5,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush(pillFgHex, "#60A5FA")
            }
        };
        Grid.SetColumn(statusPill, 3);
        metaRow.Children.Add(statusPill);
        body.Children.Add(metaRow);

        // Title + optional detail
        var titleBlock = new StackPanel { Spacing = 3 };
        titleBlock.Children.Add(new TextBlock
        {
            Text = GameLibraryService.CleanDisplayTitle(snap.Title),
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1
        });
        if (!string.IsNullOrWhiteSpace(detailLine))
        {
            titleBlock.Children.Add(new TextBlock
            {
                Text = detailLine,
                FontSize = 11.5,
                Foreground = ParseBrush("#94A3B8", "#94A3B8"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                MaxLines = 1
            });
        }
        body.Children.Add(titleBlock);

        if (showProgressBar)
        {
            body.Children.Add(BuildCardProgressBar(progressPct, topAccentHex));
        }

        if (extraFooter is not null)
        {
            body.Children.Add(extraFooter);
        }

        // Disconnected status pill and actions (when ROM is disconnected)
        if (snap.IsRomDisconnected)
        {
            var discPill = new Border
            {
                Background = ParseBrush("#3B1219", "#3B1219"),
                BorderBrush = ParseBrush("#EF4444", "#EF4444"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "Disconnected",
                    FontSize = 10,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush("#FCA5A5", "#FCA5A5")
                }
            };

            GameCanvasSnapshot capturedCardSnap = snap;
            var cardReconnectBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = "Reconnect?",
                Background = ParseBrush("#36200D", "#36200D"),
                BorderBrush = ParseBrush("#D97706", "#D97706"),
                Foreground = ParseBrush("#FCD34D", "#FCD34D"),
                MinHeight = 22,
                Padding = new Thickness(8, 1),
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                VerticalAlignment = VerticalAlignment.Center
            };
            cardReconnectBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                _onReconnectRom?.Invoke(capturedCardSnap);
            };

            var cardDiscRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(discPill, 0);
            Grid.SetColumn(cardReconnectBtn, 1);
            cardDiscRow.Children.Add(discPill);
            cardDiscRow.Children.Add(cardReconnectBtn);
            body.Children.Add(cardDiscRow);
        }

        Grid.SetRow(body, 1);
        cardGrid.Children.Add(body);

        var surface = new Border
        {
            Classes = { "projectCardSurface", surfaceClass },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = cardGrid
        };

        var btn = new Button
        {
            Classes = { "projectCardBtn" },
            Width = 296,
            Margin = new Thickness(0, 0, 12, 12),
            Content = surface,
            ContextMenu = BuildProjectContextMenu(platId, snap)
        };
        ToolTip.SetTip(btn, $"Open {snap.Title} ({platLabel})");
        string capturedPlat = platId;
        string capturedTitle = snap.Title;
        string capturedView = targetView;
        btn.Click += (_, _) => _onGameSelected?.Invoke(capturedPlat, capturedTitle, capturedView);
        return btn;
    }

    private ContextMenu BuildProjectContextMenu(string platId, GameCanvasSnapshot snap)
    {
        GameCanvasSnapshot capturedSnap = snap;

        var prepareModItem = new MenuItem
        {
            Header = "Prepare Mod Version…",
            Foreground = ParseBrush("#D8B4FE", "#D8B4FE")
        };
        prepareModItem.Click += (_, _) => _onPrepareMod?.Invoke(capturedSnap);

        var explorerItem = new MenuItem { Header = "View in Explorer" };
        explorerItem.Click += (_, _) => _onViewInExplorer?.Invoke(capturedSnap);

        var deleteItem = new MenuItem
        {
            Header = "Delete",
            Foreground = ParseBrush("#F87171", "#F87171")
        };
        deleteItem.Click += (_, _) => _onDeleteRom?.Invoke(capturedSnap);

        var menuItems = new List<object>();
        if (!snap.IsRomDisconnected && PortWorkspaceView.ResolveLaunchableExePath(snap) is not null)
        {
            var launchItem = new MenuItem
            {
                Header = string.Equals(platId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase) ? "Launch Vanilla" : "Launch Game",
                Foreground = ParseBrush("#6EE7B7", "#6EE7B7")
            };
            launchItem.Click += (_, _) => PortWorkspaceView.TryLaunchGameExecutable(capturedSnap);
            menuItems.Add(launchItem);
        }
        menuItems.Add(prepareModItem);
        menuItems.Add(new Separator());
        menuItems.Add(explorerItem);
        menuItems.Add(new Separator());
        menuItems.Add(deleteItem);

        return new ContextMenu
        {
            ItemsSource = menuItems
        };
    }

    private static Border BuildCardProgressBar(double percent, string accentHex)
    {
        var track = new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = ParseBrush("#1A1E2B", "#1A1E2B"),
            ClipToBounds = true
        };
        if (percent <= 0.0) return track;

        IBrush fillBrush = ParseBrush(accentHex, "#38BDF8");
        double visualPct = Math.Max(Math.Clamp(percent, 0.0, 100.0), 4.0);
        if (visualPct >= 100.0)
        {
            track.Child = new Border
            {
                Background = fillBrush,
                CornerRadius = new CornerRadius(2.5)
            };
        }
        else
        {
            var fillGrid = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(visualPct, GridUnitType.Star),
                    new ColumnDefinition(Math.Max(0.001, 100.0 - visualPct), GridUnitType.Star)
                }
            };
            var fillBar = new Border
            {
                Background = fillBrush,
                CornerRadius = new CornerRadius(2.5)
            };
            Grid.SetColumn(fillBar, 0);
            fillGrid.Children.Add(fillBar);
            track.Child = fillGrid;
        }
        return track;
    }

    private static (string Label, string AccentHex, string BadgeBgHex) GetPlatformColors(string platId)
        => platId switch
        {
            PlatformIds.N64 => ("N64", "#EF4444", "#DC2626"),
            PlatformIds.Ps2 => ("PS2", "#3B82F6", "#2563EB"),
            PlatformIds.Ps1 => ("PS1", "#A855F7", "#9333EA"),
            PlatformIds.Saturn => ("SATURN", "#F59E0B", "#D97706"),
            PlatformIds.Psp => ("PSP", "#06B6D4", "#0891B2"),
            PlatformIds.PsVita => ("PS VITA", "#EC4899", "#DB2777"),
            PlatformIds.WiiU => ("WII U", "#0EA5E9", "#0284C7"),
            PlatformIds.Pc => ("PC", "#22C55E", "#16A34A"),
            _ => (platId.ToUpperInvariant(), "#94A3B8", "#475569")
        };

    private void UpdateMissingDependenciesBanner()
    {
        (string targetScope, IReadOnlyList<ToolchainToolDef> missing) =
            _cachedMissingDeps ?? _toolchain.GetMissingRequiredForPlatform(null, _hubRoot);
        _cachedMissingDeps ??= (targetScope, missing);

        string sig = _downloadToolsAsNeeded
            ? "auto"
            : (missing.Count == 0
                ? "none"
                : $"{targetScope}|{string.Join(",", missing.Select(t => t.Id))}");
        if (string.Equals(sig, _lastMissingDepsSignature, StringComparison.Ordinal))
        {
            return;
        }
        _lastMissingDepsSignature = sig;

        if (_downloadToolsAsNeeded || missing.Count == 0)
        {
            MissingDepsBannerBtn.IsVisible = false;
            return;
        }

        _missingDepsTargetScope = targetScope;
        MissingDepsTitleText.Text = "You're missing dependencies for one or more systems — click here to visit your toolchain now";
        MissingDepsCtaText.Text = "Open Toolchain →";

        string preview = string.Join(", ", missing.Take(3).Select(t => t.Name));
        if (missing.Count > 3)
        {
            preview += $" (+{missing.Count - 3} more)";
        }
        MissingDepsDetailText.Text = $"Missing: {preview}";
        MissingDepsBannerBtn.IsVisible = true;
    }

    private void OnMissingDepsBannerClicked(object? sender, RoutedEventArgs e)
        => _onOpenToolchain?.Invoke(_missingDepsTargetScope);

    private void OnEmptyConnectGamesClicked(object? sender, RoutedEventArgs e)
        => _onOpenWorkspace?.Invoke();

    private void OnEmptyOpenToolchainClicked(object? sender, RoutedEventArgs e)
        => _onOpenToolchain?.Invoke("shared");

    private IEnumerable<(string PlatformId, GameCanvasSnapshot Snap)> SortProjects(
        IEnumerable<(string PlatformId, GameCanvasSnapshot Snap)> source)
    {
        return (_sortMode, _sortAscending) switch
        {
            ("alphabet", true) => source.OrderBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase),
            ("alphabet", false) => source.OrderByDescending(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase),

            ("console", true) => source
                .OrderBy(x => x.PlatformId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase),
            ("console", false) => source
                .OrderByDescending(x => x.PlatformId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase),

            ("size", true) => source
                .OrderBy(x => GetSizeBytes(x.Snap))
                .ThenBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase),
            ("size", false) => source
                .OrderByDescending(x => GetSizeBytes(x.Snap))
                .ThenBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase),

            ("completion", true) => source
                .OrderBy(x => GetDecompReadyInfo(x.Snap).Percent)
                .ThenBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase),
            ("completion", false) => source
                .OrderByDescending(x => GetDecompReadyInfo(x.Snap).Percent)
                .ThenBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase),

            ("port", true) => source
                .OrderBy(x => GetPcPortInfo(x.PlatformId, x.Snap).SortKey)
                .ThenBy(x => GetDecompReadyInfo(x.Snap).Percent)
                .ThenBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase),
            ("port", false) => source
                .OrderByDescending(x => GetPcPortInfo(x.PlatformId, x.Snap).SortKey)
                .ThenByDescending(x => GetDecompReadyInfo(x.Snap).Percent)
                .ThenBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase),

            _ => source.OrderBy(x => x.Snap.Title, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static (double Percent, string ValueText, string AccentHex) GetCleanCInfo(GameCanvasSnapshot snap)
    {
        double decompPct = GetCompletionPct(snap, out string decompVal);
        PipelineStep? cleanStep = snap.PipelineSteps.FirstOrDefault(s => string.Equals(s.DetailKind, "clean_c", StringComparison.OrdinalIgnoreCase));

        double cleanPct = cleanStep?.Percent ?? decompPct;
        string cleanVal = !string.IsNullOrWhiteSpace(cleanStep?.Value) ? cleanStep.Value : decompVal;
        if (string.IsNullOrWhiteSpace(cleanVal))
        {
            cleanVal = $"{cleanPct:0.0}%";
        }
        string cleanHex = !string.IsNullOrWhiteSpace(cleanStep?.AccentHex) ? cleanStep.AccentHex : snap.PrimaryPctHex;
        return (cleanPct, cleanVal, cleanHex);
    }

    internal static (double Percent, string ValueText, string AccentHex) GetDecompReadyInfo(GameCanvasSnapshot snap)
    {
        if (snap.PipelineSteps.Count > 0)
        {
            DecompTimeProgress prog = DecompProgressEstimator.Compute(snap);
            string hex = prog.Percent >= 99.95
                ? "#10B981"
                : (prog.Percent >= 50.0 ? "#38BDF8" : (prog.Percent > 0.0 ? "#F59E0B" : "#64748B"));
            return (prog.Percent, $"{prog.Percent:0.0}%", hex);
        }

        double decompPct = GetCompletionPct(snap, out _);
        if (decompPct > 0.0)
        {
            double cappedPct = Math.Min(decompPct, 80.0);
            string hex = decompPct >= 99.95 ? "#F59E0B" : "#38BDF8";
            return (cappedPct, $"{cappedPct:0.0}%", hex);
        }

        return (0.0, "0.0%", "#64748B");
    }

    internal static (bool IsNativePc, double SortKey, double Percent, string ValueText, string AccentHex, string? MetaText)
        GetPcPortInfo(string platId, GameCanvasSnapshot snap)
    {
        if (string.Equals(platId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
        {
            return (true, -1.0, 0.0, "Native PC", "#22C55E", null);
        }

        PipelineStep? portStep = snap.PipelineSteps.FirstOrDefault(s => string.Equals(s.DetailKind, "port", StringComparison.OrdinalIgnoreCase));
        int portWired = snap.PortReport?.WiredCount ?? 0;
        int portTotal = snap.PortReport?.TotalCount ?? 0;
        double portFallbackPct = snap.PortReport?.PortPercent ?? 0.0;
        double portPct = portStep?.Percent ?? portFallbackPct;
        string portVal = !string.IsNullOrWhiteSpace(portStep?.Value) ? portStep.Value : $"{portFallbackPct:0.0}%";
        string resolvedPortHex = portPct > 0.0 && (string.IsNullOrWhiteSpace(portStep?.AccentHex)
            || string.Equals(portStep.AccentHex, "#64748B", StringComparison.OrdinalIgnoreCase))
            ? "#3B82F6"
            : (!string.IsNullOrWhiteSpace(portStep?.AccentHex) ? portStep.AccentHex : "#64748B");
        string? portMeta = portWired > 0 && portTotal > 0 ? $"{portWired}/{portTotal}" : null;

        return (false, portPct, portPct, portVal, resolvedPortHex, portMeta);
    }

    private static double GetCompletionPct(GameCanvasSnapshot snap, out string label)
    {
        MetricCard? decompCard = snap.HeroCards.FirstOrDefault(c => c.Title.Contains("Decomp", StringComparison.OrdinalIgnoreCase));
        label = decompCard?.Value ?? snap.PrimaryPctLabel;
        return decompCard?.Percent ?? 0.0;
    }

    private static long GetSizeBytes(GameCanvasSnapshot snap)
    {
        if (snap.TotalCodeBytes > 0) return snap.TotalCodeBytes;
        return snap.Units.Where(u => !string.Equals(u.Category, "recomp", StringComparison.OrdinalIgnoreCase)).Sum(u => u.SizeBytes);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }

    private static Grid BuildProgressSegment(
        double percent,
        string valueText,
        string accentHex,
        string? rightMeta)
    {
        bool isActive = percent > 0.0;
        IBrush mutedBrush = ParseBrush("#64748B", "#64748B");
        IBrush accentBrush = ParseBrush(accentHex, "#38BDF8");
        string valueTextHex = string.Equals(accentHex, "#3B82F6", StringComparison.OrdinalIgnoreCase)
            ? "#60A5FA"
            : accentHex;
        IBrush valueBrush = isActive ? ParseBrush(valueTextHex, "#38BDF8") : mutedBrush;

        var leftStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            MinWidth = 58,
            VerticalAlignment = VerticalAlignment.Center
        };
        leftStack.Children.Add(new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = isActive ? accentBrush : mutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        leftStack.Children.Add(new TextBlock
        {
            Text = valueText,
            FontSize = 12.5,
            FontWeight = FontWeight.Bold,
            Foreground = valueBrush,
            VerticalAlignment = VerticalAlignment.Center
        });

        var trackBorder = new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = ParseBrush("#1A1E2B", "#1A1E2B"),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, string.IsNullOrWhiteSpace(rightMeta) ? 0 : 8, 0)
        };
        if (isActive)
        {
            double clamped = Math.Clamp(percent, 0.0, 100.0);
            double visualPct = Math.Max(clamped, 4.0);
            if (visualPct >= 100.0)
            {
                trackBorder.Child = new Border
                {
                    Background = accentBrush,
                    CornerRadius = new CornerRadius(2.5)
                };
            }
            else
            {
                var fillGrid = new Grid
                {
                    ColumnDefinitions =
                    {
                        new ColumnDefinition(visualPct, GridUnitType.Star),
                        new ColumnDefinition(Math.Max(0.001, 100.0 - visualPct), GridUnitType.Star)
                    }
                };
                var fillBar = new Border
                {
                    Background = accentBrush,
                    CornerRadius = new CornerRadius(2.5)
                };
                Grid.SetColumn(fillBar, 0);
                fillGrid.Children.Add(fillBar);
                trackBorder.Child = fillGrid;
            }
        }

        var segGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(leftStack, 0);
        Grid.SetColumn(trackBorder, 1);
        segGrid.Children.Add(leftStack);
        segGrid.Children.Add(trackBorder);

        if (!string.IsNullOrWhiteSpace(rightMeta))
        {
            var metaTb = new TextBlock
            {
                Text = rightMeta,
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = mutedBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(metaTb, 2);
            segGrid.Children.Add(metaTb);
        }

        return segGrid;
    }

    private static IBrush ParseBrush(string hex, string fallback)
    {
        try { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse(fallback)); }
    }
}
