using System.Globalization;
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

public partial class LibraryHomeWorkspaceView : UserControl
{
    private const double CardWidth = 172;
    private const double CoverWidth = 170;
    private const double CoverHeight = 255; // Exact 2:3 aspect ratio

    private sealed class ConsoleFilterOption
    {
        public string Label { get; init; } = "";
        public string Value { get; init; } = "";
        public override string ToString() => Label;
    }

    private List<UnifiedGameEntry> _catalog = [];
    private List<string> _renderedTitles = [];
    private GameMetadataService? _metadataService;
    private string _searchQuery = "";
    private string _sortMode = "progress";
    private bool _sortAscending = false;
    private bool _hideFinishedGames;
    private string _consoleFilter = "";
    private bool _updatingConsoleCombo;
    private List<ConsoleFilterOption> _consoleChoices = [];
    private string _missingDepsTargetScope = "shared";
    private string? _lastRenderSignature;
    private CancellationTokenSource? _coverLoadCts;
    private bool _synchronousImageDecode;
    private readonly List<(string Path, Image Img, Control Fallback)> _pendingCoverDecodes = [];

    public event Action<UnifiedGameEntry, string>? GameOpened;
    public event Action<string>? OpenToolchainRequested;
    public event Action? ConnectGameRequested;
    public event Action<UnifiedGameEntry>? ScrapeSingleRequested;
    public event Action<UnifiedGameEntry, string>? CustomCoverUploaded;
    public event Action<UnifiedGameEntry>? OpenLocationRequested;
    public event Action<UnifiedGameEntry, bool>? SetFinishedRequested;
    public event Action<UnifiedGameEntry, string?>? CustomCardLabelChanged;

    public int TotalCatalogCount => _catalog.Count;
    public int RenderedCardCount => GameCardsWrapPanel?.Children.Count ?? 0;
    public bool IsEmptyStateVisible => EmptyStateBorder?.IsVisible == true;
    public string ActiveSortMode => _sortMode;
    public bool IsSortAscending => _sortAscending;
    public bool IsHideFinishedGamesEnabled => _hideFinishedGames;
    public string ActiveConsoleFilter => _consoleFilter;
    public IReadOnlyList<string> GetRenderedTitles() => _renderedTitles;

    public LibraryHomeWorkspaceView()
    {
        InitializeComponent();
        RefreshConsoleFilterOptions();
        UpdateSortButtonVisuals();
    }

    public Control? TakeTopbarToolbar()
    {
        if (HomeToolbarPanel is null || HomeToolbarPlaceholder is null) return null;
        HomeToolbarPlaceholder.Children.Remove(HomeToolbarPanel);
        HomeToolbarPlaceholder.IsVisible = false;
        HomeToolbarPanel.Margin = new Thickness(0);
        return HomeToolbarPanel;
    }

    public void Bind(
        IReadOnlyList<UnifiedGameEntry> catalog,
        GameMetadataService metadataService,
        (string TargetScope, IReadOnlyList<ToolchainToolDef> Missing)? precomputedMissingDeps = null,
        bool downloadToolsAsNeeded = true,
        bool forceRebuild = false,
        bool synchronousImageDecode = false,
        bool hideFinishedGames = false)
    {
        _catalog = catalog.ToList();
        _metadataService = metadataService;
        _synchronousImageDecode = synchronousImageDecode;
        _hideFinishedGames = hideFinishedGames;

        RefreshConsoleFilterOptions();
        UpdateMissingDepsBanner(precomputedMissingDeps, downloadToolsAsNeeded);
        UpdateSortButtonVisuals();

        string sig = BuildRenderSignature();
        if (!forceRebuild && string.Equals(sig, _lastRenderSignature, StringComparison.Ordinal))
        {
            return;
        }
        _lastRenderSignature = sig;
        RenderCards();
    }

    public void ForceRefreshCards()
    {
        _lastRenderSignature = null;
        RenderCards();
    }

    public void SetHideFinishedGames(bool hide)
    {
        _hideFinishedGames = hide;
        _lastRenderSignature = null;
        RenderCards();
    }

    public void SetSearchQuery(string? query)
    {
        _searchQuery = query ?? "";
        if (SearchBox is not null && !string.Equals(SearchBox.Text, _searchQuery, StringComparison.Ordinal))
        {
            SearchBox.Text = _searchQuery;
        }
        UpdateSortButtonVisuals();
        _lastRenderSignature = null;
        RenderCards();
    }

    public void SetConsoleFilter(string? platform)
    {
        string norm = (platform ?? "").Trim().ToLowerInvariant();
        if (norm is "all" or "all consoles") norm = "";
        _consoleFilter = norm;
        SyncConsoleFilterComboSelection();
        UpdateSortButtonVisuals();
        _lastRenderSignature = null;
        RenderCards();
    }

    public void ResetFilters()
    {
        _searchQuery = "";
        if (SearchBox is not null && !string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.Text = "";
        }
        _consoleFilter = "";
        SyncConsoleFilterComboSelection();
        _sortMode = "progress";
        _sortAscending = false;
        UpdateSortButtonVisuals();
        _lastRenderSignature = null;
        RenderCards();
    }

    private void RefreshConsoleFilterOptions()
    {
        if (ConsoleFilterCombo is null) return;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new List<ConsoleFilterOption>
        {
            new() { Label = "All Consoles", Value = "" }
        };

        void AddPlatform(string? plat)
        {
            string norm = (plat ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(norm) || !seen.Add(norm)) return;
            options.Add(new ConsoleFilterOption
            {
                Label = GameLibraryService.FormatPlatformShortBadge(norm),
                Value = norm
            });
        }

        foreach (string canonical in new[] { PlatformIds.N64, PlatformIds.Ps1, PlatformIds.Ps2, PlatformIds.Pc })
        {
            AddPlatform(canonical);
        }
        foreach (string extra in _catalog.Select(g => g.Platform).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            AddPlatform(extra);
        }

        bool unchanged = _consoleChoices.Count == options.Count
            && _consoleChoices.Zip(options, (a, b) =>
                string.Equals(a.Value, b.Value, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Label, b.Label, StringComparison.Ordinal)).All(x => x);

        _consoleChoices = options;
        if (unchanged && ConsoleFilterCombo.ItemsSource is not null)
        {
            SyncConsoleFilterComboSelection();
            return;
        }

        _updatingConsoleCombo = true;
        try
        {
            ConsoleFilterCombo.ItemsSource = _consoleChoices;
            SyncConsoleFilterComboSelectionLocked();
        }
        finally
        {
            _updatingConsoleCombo = false;
        }
    }

    private void SyncConsoleFilterComboSelection()
    {
        if (ConsoleFilterCombo is null) return;
        _updatingConsoleCombo = true;
        try
        {
            SyncConsoleFilterComboSelectionLocked();
        }
        finally
        {
            _updatingConsoleCombo = false;
        }
    }

    private void SyncConsoleFilterComboSelectionLocked()
    {
        if (ConsoleFilterCombo is null || _consoleChoices.Count == 0) return;
        int idx = _consoleChoices.FindIndex(o => string.Equals(o.Value, _consoleFilter, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            _consoleFilter = "";
            idx = 0;
        }
        if (ConsoleFilterCombo.SelectedIndex != idx)
        {
            ConsoleFilterCombo.SelectedIndex = idx;
        }
    }

    public void SetSortMode(string sortMode, bool? ascending = null)
    {
        string norm = NormalizeSortMode(sortMode);
        _sortMode = norm;
        _sortAscending = ascending ?? GetDefaultAscendingForMode(norm);
        UpdateSortButtonVisuals();
        _lastRenderSignature = null;
        RenderCards();
    }

    public void ToggleSortMode(string sortMode)
    {
        string norm = NormalizeSortMode(sortMode);
        if (string.Equals(_sortMode, norm, StringComparison.OrdinalIgnoreCase))
        {
            _sortAscending = !_sortAscending;
        }
        else
        {
            _sortMode = norm;
            _sortAscending = GetDefaultAscendingForMode(norm);
        }

        UpdateSortButtonVisuals();
        _lastRenderSignature = null;
        RenderCards();
    }

    private string BuildRenderSignature()
    {
        var sb = new System.Text.StringBuilder(512);
        sb.Append(_searchQuery).Append('|').Append(_consoleFilter).Append('|').Append(_sortMode).Append('|').Append(_sortAscending ? '1' : '0').Append('|').Append(_hideFinishedGames ? '1' : '0').Append('|').Append(_catalog.Count);
        foreach (UnifiedGameEntry g in _catalog)
        {
            long coverTicks = g.HasCoverImage && !string.IsNullOrWhiteSpace(g.CoverImagePath)
                ? File.GetLastWriteTimeUtc(g.CoverImagePath).Ticks
                : 0;
            sb.Append(';').Append(g.GameKey)
              .Append('|').Append(g.DisplayTitle)
              .Append('|').Append(g.Platform)
              .Append('|').Append(coverTicks)
              .Append('|').Append(g.DecompPercent.ToString("0.0", CultureInfo.InvariantCulture))
              .Append('|').Append(g.DecompComplete ? '1' : '0')
              .Append('|').Append(g.PcPortPercent.ToString("0.0", CultureInfo.InvariantCulture))
              .Append('|').Append(g.PcPortComplete ? '1' : '0')
              .Append('|').Append(g.Mods.Count)
              .Append('|').Append(g.IsRomDisconnected ? '1' : '0')
              .Append('|').Append(g.HasSourceLeakReference ? '1' : '0')
              .Append('|').Append(g.HasByteMatchReference ? '1' : '0')
              .Append('|').Append(g.IsPublishedOnGitHub ? '1' : '0')
              .Append('|').Append(g.IsPlayableOnGitHub ? '1' : '0')
              .Append('|').Append(g.PublishedRepo?.RepoName ?? "")
              .Append('|').Append(g.ExternalPcPortName ?? "")
              .Append('|').Append(g.CustomCardLabel ?? "");
        }
        return sb.ToString();
    }

    private void UpdateMissingDepsBanner(
        (string TargetScope, IReadOnlyList<ToolchainToolDef> Missing)? precomputedMissingDeps,
        bool downloadToolsAsNeeded)
    {
        if (MissingDepsBannerBtn is null) return;
        if (downloadToolsAsNeeded || precomputedMissingDeps is null || precomputedMissingDeps.Value.Missing.Count == 0)
        {
            MissingDepsBannerBtn.IsVisible = false;
            return;
        }

        _missingDepsTargetScope = precomputedMissingDeps.Value.TargetScope;
        IReadOnlyList<ToolchainToolDef> missing = precomputedMissingDeps.Value.Missing;
        string names = string.Join(", ", missing.Take(4).Select(t => t.Name));
        if (missing.Count > 4) names += $" (+{missing.Count - 4} more)";
        MissingDepsDetailText.Text = $"Missing {missing.Count} tool(s): {names}";
        MissingDepsBannerBtn.IsVisible = true;
    }

    private static string NormalizeSortMode(string? mode)
    {
        string norm = (mode ?? "").Trim().ToLowerInvariant();
        return norm switch
        {
            "title" or "alphabet" or "name" => "title",
            "progress" or "status" or "working" or "finished" or "decomp" or "port" or "pcport" or "pc_port" or "completion" => "progress",
            _ => "progress"
        };
    }

    private static bool GetDefaultAscendingForMode(string norm)
        => string.Equals(norm, "title", StringComparison.Ordinal);

    private void UpdateSortButtonVisuals()
    {
        if (SortTitleBtn is null) return;

        IBrush activeBg = ParseBrush("#1E293B", "#1E293B");
        IBrush activeBorder = ParseBrush("#3B82F6", "#3B82F6");
        IBrush activeLabel = ParseBrush("#F8FAFC", "#F8FAFC");
        IBrush activeArrow = ParseBrush("#60A5FA", "#60A5FA");

        IBrush idleBg = ParseBrush("#13151D", "#13151D");
        IBrush idleBorder = ParseBrush("#252834", "#252834");
        IBrush idleLabel = ParseBrush("#94A3B8", "#94A3B8");
        IBrush idleArrow = ParseBrush("#475569", "#475569");

        string dirArrow = _sortAscending ? "↑" : "↓";

        void ApplyButton(string mode, Button btn, TextBlock labelTb, TextBlock arrowTb)
        {
            bool active = string.Equals(_sortMode, mode, StringComparison.OrdinalIgnoreCase);
            btn.Background = active ? activeBg : idleBg;
            btn.BorderBrush = active ? activeBorder : idleBorder;
            labelTb.Foreground = active ? activeLabel : idleLabel;
            arrowTb.Text = active ? dirArrow : "↕";
            arrowTb.Foreground = active ? activeArrow : idleArrow;
            arrowTb.FontWeight = active ? FontWeight.Bold : FontWeight.SemiBold;
        }

        ApplyButton("title", SortTitleBtn, SortTitleText, SortTitleArrow);
        if (SortProgressBtn is not null && SortProgressText is not null && SortProgressArrow is not null)
        {
            ApplyButton("progress", SortProgressBtn, SortProgressText, SortProgressArrow);
        }

        if (ResetFiltersBtn is not null && ResetFiltersText is not null)
        {
            bool dirty = !string.IsNullOrWhiteSpace(_searchQuery)
                || !string.IsNullOrWhiteSpace(_consoleFilter)
                || !string.Equals(_sortMode, "progress", StringComparison.OrdinalIgnoreCase)
                || _sortAscending;
            ResetFiltersBtn.Background = dirty ? activeBg : idleBg;
            ResetFiltersBtn.BorderBrush = dirty ? activeBorder : idleBorder;
            ResetFiltersText.Foreground = dirty ? activeLabel : idleLabel;
        }
    }

    private void RenderCards()
    {
        if (GameCardsWrapPanel is null || EmptyStateBorder is null || LibraryGridScroll is null) return;
        _coverLoadCts?.Cancel();
        _coverLoadCts?.Dispose();
        _coverLoadCts = new CancellationTokenSource();
        CancellationToken coverCt = _coverLoadCts.Token;
        _pendingCoverDecodes.Clear();
        GameCardsWrapPanel.Children.Clear();
        _renderedTitles.Clear();

        if (_catalog.Count == 0)
        {
            EmptyStateBorder.IsVisible = true;
            LibraryGridScroll.IsVisible = false;
            return;
        }

        EmptyStateBorder.IsVisible = false;
        LibraryGridScroll.IsVisible = true;

        IEnumerable<UnifiedGameEntry> filtered = _catalog;
        if (_hideFinishedGames)
        {
            filtered = filtered.Where(g => !g.IsPlayableOnGitHub);
        }
        if (!string.IsNullOrWhiteSpace(_consoleFilter))
        {
            filtered = filtered.Where(g => string.Equals(g.Platform, _consoleFilter, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            string q = _searchQuery.Trim();
            filtered = filtered.Where(g =>
                g.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                || g.RawTitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (g.Metadata?.Developer?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
                || (g.Metadata?.Genre?.Contains(q, StringComparison.OrdinalIgnoreCase) == true));
        }

        List<UnifiedGameEntry> sorted = SortEntries(filtered).ToList();
        _renderedTitles = sorted.Select(g => g.DisplayTitle).ToList();

        if (sorted.Count == 0)
        {
            GameCardsWrapPanel.Children.Add(new Border
            {
                Background = ParseBrush("#13151D", "#13151D"),
                BorderBrush = ParseBrush("#252834", "#252834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(22, 18),
                Margin = new Thickness(0, 12, 0, 0),
                Child = new TextBlock
                {
                    Text = "No games match the current search or filter.",
                    FontSize = 13,
                    Foreground = ParseBrush("#94A3B8", "#94A3B8")
                }
            });
            return;
        }

        foreach (UnifiedGameEntry entry in sorted)
        {
            GameCardsWrapPanel.Children.Add(BuildGameCard(entry));
        }

        if (_pendingCoverDecodes.Count > 0 && _metadataService is not null)
        {
            var batch = _pendingCoverDecodes.ToList();
            _pendingCoverDecodes.Clear();
            _ = LoadPendingCoversAsync(batch, _metadataService, coverCt);
        }
    }

    private static async Task LoadPendingCoversAsync(
        List<(string Path, Image Img, Control Fallback)> items,
        GameMetadataService metadataService,
        CancellationToken ct)
    {
        try
        {
            await Parallel.ForEachAsync(
                items,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = ct
                },
                async (item, token) =>
                {
                    if (token.IsCancellationRequested) return;
                    Bitmap? bmp = await metadataService.LoadCachedBitmapAsync(item.Path, decodeWidth: 340, token).ConfigureAwait(false);
                    if (bmp is null || token.IsCancellationRequested) return;

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        item.Img.Source = bmp;
                        item.Img.IsVisible = true;
                        item.Fallback.IsVisible = false;
                    }, DispatcherPriority.Background);
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private IEnumerable<UnifiedGameEntry> SortEntries(IEnumerable<UnifiedGameEntry> source)
        => _sortMode switch
        {
            "title" => _sortAscending
                ? source.OrderBy(g => g.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                : source.OrderByDescending(g => g.DisplayTitle, StringComparer.OrdinalIgnoreCase),
            _ => _sortAscending
                ? source.OrderBy(GetProgressSortTier)
                    .ThenBy(GetProgressSortScore)
                    .ThenBy(g => g.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                : source.OrderByDescending(GetProgressSortTier)
                    .ThenByDescending(GetProgressSortScore)
                    .ThenBy(g => g.DisplayTitle, StringComparer.OrdinalIgnoreCase)
        };

    internal static int GetProgressSortTier(UnifiedGameEntry entry)
    {
        if (entry.IsPlayableOnGitHub) return 5;
        if (IsCustomPlayableLabel(entry.CustomCardLabel)) return 4;
        if (IsModReadyCard(entry) || entry.HasCustomCardLabel) return 3;
        if (IsDecompFinishedForCard(entry) || entry.IsPublishedOnGitHub) return 2;
        if (entry.DecompPercent > 0.0 || entry.PcPortPercent > 0.0) return 1;
        return 0;
    }

    internal static double GetProgressSortScore(UnifiedGameEntry entry)
        => entry.DecompPercent + entry.PcPortPercent;

    internal static bool HasCustomDecompLabel(UnifiedGameEntry entry)
        => entry.HasSourceLeakReference || (entry.HasByteMatchReference && entry.Snapshot is null);

    internal static bool IsKilnCompleteDecomp(UnifiedGameEntry entry)
        => !HasCustomDecompLabel(entry) && entry.DecompComplete;

    internal static bool IsDecompFinishedForCard(UnifiedGameEntry entry)
        => HasCustomDecompLabel(entry) || entry.DecompComplete;

    internal static bool IsPcPortFinishedForCard(UnifiedGameEntry entry)
        => entry.IsNativePc
            || (entry.Snapshot is null && entry.HasExternalPcPort)
            || entry.PcPortComplete
            || entry.PcPortPercent >= 99.95;

    internal static bool IsModReadyCard(UnifiedGameEntry entry)
        => IsDecompFinishedForCard(entry) && IsPcPortFinishedForCard(entry);

    internal static bool IsCustomPlayableLabel(string? label)
        => !string.IsNullOrWhiteSpace(label)
            && (string.Equals(label.Trim(), "Playable", StringComparison.OrdinalIgnoreCase)
                || string.Equals(label.Trim(), "In-Progress", StringComparison.OrdinalIgnoreCase));

    // Descending order of operations:
    // 3 = Kiln Complete (100% Kiln decompiled)
    // 2 = Custom text (source leak, byte-match, etc.)
    // 1 = In-progress bar (> 0%)
    // 0 = Empty bar (0%)
    internal static int GetDecompSortTier(UnifiedGameEntry entry)
    {
        if (IsKilnCompleteDecomp(entry)) return 3;
        if (HasCustomDecompLabel(entry)) return 2;
        return entry.DecompPercent > 0.0 ? 1 : 0;
    }

    internal static double GetDecompSortPercent(UnifiedGameEntry entry)
        => GetDecompSortTier(entry) == 1 ? entry.DecompPercent : 0.0;

    private static int GetStatusSortRank(GameWorkStatus status, bool workingFirst)
        => status switch
        {
            GameWorkStatus.Untouched => 2,
            GameWorkStatus.Working => workingFirst ? 0 : 1,
            GameWorkStatus.Finished => workingFirst ? 1 : 0,
            _ => 2
        };

    private Control BuildGameCard(UnifiedGameEntry entry)
    {
        string accentHex = GameLibraryService.GetPlatformAccentHex(entry.Platform);

        Control coverVisual = BuildCoverVisual(entry, accentHex);

        Control statusArea;
        if (entry.IsPlayableOnGitHub)
        {
            var finishedSlot = new Grid
            {
                Width = 150.0,
                Height = 24.0,
                Margin = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            finishedSlot.Children.Add(new TextBlock
            {
                Name = "FinishedLabel",
                Text = "Finished",
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                LetterSpacing = 0.6,
                LineHeight = 18,
                Foreground = ParseBrush("#FACC15", "#FACC15"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            statusArea = finishedSlot;
        }
        else if (entry.HasCustomCardLabel)
        {
            bool isPlayableLabel = IsCustomPlayableLabel(entry.CustomCardLabel);
            string labelText = isPlayableLabel ? "Playable" : entry.CustomCardLabel!;
            string labelHex = isPlayableLabel ? "#FB923C" : "#38BDF8";
            var customLabelSlot = new Grid
            {
                Width = 150.0,
                Height = 24.0,
                Margin = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            customLabelSlot.Children.Add(new TextBlock
            {
                Name = "CustomCardLabelText",
                Text = labelText,
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                LetterSpacing = 0.6,
                LineHeight = 18,
                Foreground = ParseBrush(labelHex, labelHex),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            statusArea = customLabelSlot;
        }
        else if (IsModReadyCard(entry))
        {
            var modReadySlot = new Grid
            {
                Width = 150.0,
                Height = 24.0,
                Margin = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            modReadySlot.Children.Add(new TextBlock
            {
                Name = "ModReadyLabel",
                Text = "Mod Ready",
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                LetterSpacing = 0.6,
                LineHeight = 18,
                Foreground = ParseBrush("#FACC15", "#FACC15"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            statusArea = modReadySlot;
        }
        else
        {
            var decompSlot = new Grid
            {
                Width = 150.0,
                Height = 11.0,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            if (entry.HasSourceLeakReference)
            {
                decompSlot.Children.Add(new TextBlock
                {
                    Text = "source leak",
                    FontSize = 9,
                    FontWeight = FontWeight.Light,
                    LetterSpacing = 0.8,
                    LineHeight = 11,
                    Foreground = ParseBrush("#64B89A", "#64B89A"),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }
            else if (entry.HasByteMatchReference && entry.Snapshot is null)
            {
                decompSlot.Children.Add(new TextBlock
                {
                    Text = "byte-match",
                    FontSize = 9,
                    FontWeight = FontWeight.Light,
                    LetterSpacing = 0.8,
                    LineHeight = 11,
                    Foreground = ParseBrush("#64B89A", "#64B89A"),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }
            else if (entry.DecompComplete)
            {
                decompSlot.Children.Add(new TextBlock
                {
                    Name = "KilnCompleteLabel",
                    Text = "Kiln Complete",
                    FontSize = 9,
                    FontWeight = FontWeight.Light,
                    LetterSpacing = 0.8,
                    LineHeight = 11,
                    Foreground = ParseBrush("#64B89A", "#64B89A"),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }
            else
            {
                Control decompBar = BuildProgressBar(entry.DecompPercent, "#10B981", "#64B89A");
                decompBar.VerticalAlignment = VerticalAlignment.Center;
                decompSlot.Children.Add(decompBar);
            }

            var pcPortSlot = new Grid
            {
                Width = 150.0,
                Height = 11.0,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            if (entry.IsNativePc)
            {
                pcPortSlot.Children.Add(new TextBlock
                {
                    Text = "native",
                    FontSize = 9,
                    FontWeight = FontWeight.Light,
                    LetterSpacing = 0.8,
                    LineHeight = 11,
                    Foreground = ParseBrush("#7899C2", "#7899C2"),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }
            else if (entry.Snapshot is null && entry.HasExternalPcPort)
            {
                string portLabel = entry.ExternalPcPortName!.Trim().ToLowerInvariant();
                pcPortSlot.Children.Add(new TextBlock
                {
                    Text = portLabel,
                    FontSize = 9,
                    FontWeight = FontWeight.Light,
                    LetterSpacing = 0.8,
                    LineHeight = 11,
                    Foreground = ParseBrush("#7899C2", "#7899C2"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }
            else
            {
                Control pcPortBar = BuildProgressBar(entry.PcPortPercent, "#3B82F6", "#7899C2");
                pcPortBar.VerticalAlignment = VerticalAlignment.Center;
                pcPortSlot.Children.Add(pcPortBar);
            }

            statusArea = new StackPanel
            {
                Spacing = 2,
                Margin = new Thickness(0),
                Children =
                {
                    decompSlot,
                    pcPortSlot
                }
            };
        }

        var footerChildren = new StackPanel
        {
            Spacing = 0,
            Margin = new Thickness(10, 7, 10, 8),
            Children = { statusArea }
        };

        var cardContent = new StackPanel
        {
            Spacing = 0,
            Children =
            {
                coverVisual,
                footerChildren
            }
        };

        var surface = new Border
        {
            Classes = { "gameCoverSurface" },
            Margin = new Thickness(1),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(9),
            ClipToBounds = true,
            Child = cardContent
        };

        var frame = new Border
        {
            Classes = { "gameCoverFrame" },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            IsHitTestVisible = false
        };

        if (entry.IsRomDisconnected)
        {
            surface.Classes.Add("disconnected");
            frame.Classes.Add("disconnected");
        }

        var btn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            Tag = entry.DisplayTitle,
            Width = CardWidth,
            Margin = new Thickness(0, 0, 14, 16),
            Content = new Panel { Children = { surface, frame } },
            ContextMenu = BuildCardContextMenu(entry)
        };
        btn.Click += (_, _) => GameOpened?.Invoke(entry, GameDetailWorkspaceView.TabInfo);
        return btn;
    }

    private Control BuildCoverVisual(UnifiedGameEntry entry, string accentHex)
    {
        var container = new Grid
        {
            Width = CoverWidth,
            Height = CoverHeight,
            ClipToBounds = true,
            Background = ParseBrush("#0D1018", "#0D1018")
        };

        Bitmap? bmp = null;
        if (entry.HasCoverImage && _metadataService is not null)
        {
            bmp = _synchronousImageDecode
                ? _metadataService.LoadCachedBitmap(entry.CoverImagePath, decodeWidth: 340)
                : _metadataService.TryGetMemoryCachedBitmap(entry.CoverImagePath, decodeWidth: 340);
        }

        if (bmp is not null)
        {
            var img = new Image
            {
                Source = bmp,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
            container.Children.Add(img);
        }
        else
        {
            Color accentColor = Color.TryParse(accentHex, out Color parsed) ? parsed : Color.Parse("#38BDF8");
            var grad = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(65, accentColor.R, accentColor.G, accentColor.B), 0),
                    new GradientStop(Color.Parse("#121521"), 0.55),
                    new GradientStop(Color.Parse("#0B0D14"), 1.0)
                }
            };

            string initials = BuildMonogram(entry.DisplayTitle);
            var fallbackGrid = new Grid
            {
                Background = grad,
                Children =
                {
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(14, 24, 14, 14),
                        Spacing = 8,
                        Children =
                        {
                            new Border
                            {
                                Width = 52,
                                Height = 52,
                                CornerRadius = new CornerRadius(12),
                                Background = new SolidColorBrush(Color.FromArgb(40, accentColor.R, accentColor.G, accentColor.B)),
                                BorderBrush = new SolidColorBrush(Color.FromArgb(110, accentColor.R, accentColor.G, accentColor.B)),
                                BorderThickness = new Thickness(1),
                                HorizontalAlignment = HorizontalAlignment.Center,
                                Child = new TextBlock
                                {
                                    Text = initials,
                                    FontSize = 18,
                                    FontWeight = FontWeight.ExtraBold,
                                    Foreground = ParseBrush("#E2E8F0", "#E2E8F0"),
                                    HorizontalAlignment = HorizontalAlignment.Center,
                                    VerticalAlignment = VerticalAlignment.Center
                                }
                            },
                            new TextBlock
                            {
                                Text = entry.DisplayTitle,
                                FontSize = 12,
                                FontWeight = FontWeight.Bold,
                                Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                                TextAlignment = TextAlignment.Center,
                                TextWrapping = TextWrapping.Wrap,
                                MaxLines = 3,
                                TextTrimming = TextTrimming.CharacterEllipsis
                            }
                        }
                    }
                }
            };
            container.Children.Add(fallbackGrid);

            if (entry.HasCoverImage
                && !string.IsNullOrWhiteSpace(entry.CoverImagePath)
                && _metadataService is not null
                && !_synchronousImageDecode)
            {
                var asyncImg = new Image
                {
                    IsVisible = false,
                    Stretch = Stretch.UniformToFill,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapInterpolationMode(asyncImg, BitmapInterpolationMode.HighQuality);
                container.Children.Add(asyncImg);
                _pendingCoverDecodes.Add((entry.CoverImagePath, asyncImg, fallbackGrid));
            }
        }

        if (entry.IsPublishedOnGitHub)
        {
            bool playable = entry.IsPlayableOnGitHub;
            Control badgeIcon;
            if (playable)
            {
                badgeIcon = new Avalonia.Controls.Shapes.Path
                {
                    Name = "PublishedStarIcon",
                    Width = 18,
                    Height = 18,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    StrokeJoin = PenLineJoin.Round,
                    Fill = ParseBrush("#FACC15", "#FACC15"),
                    Stroke = ParseBrush("#FEF08A", "#FEF08A"),
                    StrokeThickness = 1.2,
                    Data = Geometry.Parse("M 12,2 L 15.09,8.26 L 22,9.27 L 17,14.14 L 18.18,21.02 L 12,17.77 L 5.82,21.02 L 7,14.14 L 2,9.27 L 8.91,8.26 Z"),
                    Effect = new DropShadowEffect
                    {
                        BlurRadius = 5,
                        Opacity = 0.9,
                        Color = Colors.Black,
                        OffsetX = 0,
                        OffsetY = 1
                    }
                };
            }
            else
            {
                badgeIcon = new Border
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(10),
                    Background = ParseBrush("#CC0D1117", "#CC0D1117"),
                    BorderBrush = ParseBrush("#475569", "#475569"),
                    BorderThickness = new Thickness(0.75),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Effect = new DropShadowEffect
                    {
                        BlurRadius = 5,
                        Opacity = 0.9,
                        Color = Colors.Black,
                        OffsetX = 0,
                        OffsetY = 1
                    },
                    Child = new Avalonia.Controls.Shapes.Path
                    {
                        Name = "PublishedStarIcon",
                        Width = 16,
                        Height = 16,
                        Stretch = Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Fill = ParseBrush("#F8FAFC", "#F8FAFC"),
                        Data = Geometry.Parse("M12 0.297c-6.63 0-12 5.373-12 12 0 5.303 3.438 9.8 8.205 11.385.6.113.82-.258.82-.577 0-.285-.01-1.04-.015-2.04-3.338.724-4.042-1.61-4.042-1.61C4.422 18.07 3.633 17.7 3.633 17.7c-1.087-.744.084-.729.084-.729 1.205.084 1.838 1.236 1.838 1.236 1.07 1.835 2.809 1.305 3.495.998.108-.776.417-1.305.76-1.605-2.665-.3-5.466-1.332-5.466-5.93 0-1.31.465-2.38 1.235-3.22-.135-.303-.54-1.523.105-3.176 0 0 1.005-.322 3.3 1.23.96-.267 1.98-.399 3-.405 1.02.006 2.04.138 3 .405 2.28-1.552 3.285-1.23 3.285-1.23.645 1.653.24 2.873.12 3.176.765.84 1.23 1.91 1.23 3.22 0 4.61-2.805 5.625-5.475 5.92.42.36.81 1.096.81 2.22 0 1.606-.015 2.896-.015 3.286 0 .315.21.69.825.57C20.565 22.092 24 17.592 24 12.297c0-6.627-5.373-12-12-12")
                    }
                };
            }

            var starBadge = new Grid
            {
                Name = "PublishedStarBadge",
                Tag = playable ? "solid-gold-star" : "github-logo",
                Width = 20,
                Height = 20,
                Margin = new Thickness(7, 7, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = Brushes.Transparent,
                Children = { badgeIcon }
            };
            ToolTip.SetTip(
                starBadge,
                playable
                    ? $"Finished · Published on GitHub\n{entry.PublishedRepo!.RepoUrl}\nRight-click card or open Info to mark Working"
                    : $"Working · Published on GitHub\n{entry.PublishedRepo!.RepoUrl}\nRight-click card or open Info to declare Finished");
            container.Children.Add(starBadge);
        }

        if (entry.IsRomDisconnected)
        {
            var discPill = new Border
            {
                Background = ParseBrush("#DC7F1D1D", "#DC7F1D1D"),
                BorderBrush = ParseBrush("#EF4444", "#EF4444"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(0, 8, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = "MISSING",
                    FontSize = 9,
                    FontWeight = FontWeight.ExtraBold,
                    Foreground = ParseBrush("#FEE2E2", "#FEE2E2")
                }
            };
            container.Children.Add(discPill);
        }

        return container;
    }

    private ContextMenu BuildCardContextMenu(UnifiedGameEntry entry)
    {
        var menu = new ContextMenu();

        MenuItem MakeNavItem(string header, string tab)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => GameOpened?.Invoke(entry, tab);
            return mi;
        }

        menu.Items.Add(MakeNavItem("Open Info", GameDetailWorkspaceView.TabInfo));
        menu.Items.Add(MakeNavItem("Open Decomp", GameDetailWorkspaceView.TabDecomp));
        menu.Items.Add(MakeNavItem("Open PC Port", GameDetailWorkspaceView.TabPcPort));
        menu.Items.Add(MakeNavItem("Open Mods", GameDetailWorkspaceView.TabMods));
        menu.Items.Add(new Separator());

        if (entry.IsPublishedOnGitHub)
        {
            bool targetFinished = !entry.IsPlayableOnGitHub;
            var statusToggleItem = new MenuItem
            {
                Header = entry.IsPlayableOnGitHub ? "Mark as Working" : "★ Declare Finished"
            };
            statusToggleItem.Click += (_, _) => SetFinishedRequested?.Invoke(entry, targetFinished);
            menu.Items.Add(statusToggleItem);
            menu.Items.Add(new Separator());
        }

        if (IsCustomPlayableLabel(entry.CustomCardLabel))
        {
            var clearPlayableItem = new MenuItem { Header = "Clear 'Playable' Label" };
            clearPlayableItem.Click += (_, _) => CustomCardLabelChanged?.Invoke(entry, null);
            menu.Items.Add(clearPlayableItem);
        }
        else
        {
            var setPlayableItem = new MenuItem { Header = "Set Label: Playable" };
            setPlayableItem.Click += (_, _) => CustomCardLabelChanged?.Invoke(entry, "Playable");
            menu.Items.Add(setPlayableItem);
            if (entry.HasCustomCardLabel)
            {
                var clearCustomItem = new MenuItem { Header = "Clear Custom Label" };
                clearCustomItem.Click += (_, _) => CustomCardLabelChanged?.Invoke(entry, null);
                menu.Items.Add(clearCustomItem);
            }
        }
        menu.Items.Add(new Separator());

        var scrapeItem = new MenuItem { Header = "Scrape Art & Info" };
        scrapeItem.Click += (_, _) => ScrapeSingleRequested?.Invoke(entry);
        menu.Items.Add(scrapeItem);

        var uploadItem = new MenuItem { Header = "Upload Custom Cover…" };
        uploadItem.Click += (_, _) => _ = UploadCustomCoverInteractiveAsync(entry);
        menu.Items.Add(uploadItem);

        if (entry.Snapshot is not null || entry.Mods.Count > 0 || entry.CommunityPort is not null)
        {
            var openLocItem = new MenuItem { Header = "Open Folder in Explorer" };
            openLocItem.Click += (_, _) => OpenLocationRequested?.Invoke(entry);
            menu.Items.Add(openLocItem);
        }

        return menu;
    }

    private async Task UploadCustomCoverInteractiveAsync(UnifiedGameEntry entry)
    {
        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is null) return;

            IReadOnlyList<IStorageFile> picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Choose Cover Image for {entry.DisplayTitle} (2:3 recommended)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Image Files") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"] }
                ]
            });
            if (picked.Count == 0) return;

            string? path = picked[0].TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                CustomCoverUploaded?.Invoke(entry, path);
            }
        }
        catch
        {
        }
    }

    private static Control BuildProgressBar(double percent, string fillHex, string labelHex, string? tooltip = null)
    {
        const double slotWidth = 150.0;
        double clamped = Math.Clamp(percent, 0.0, 100.0);

        if (clamped <= 0.0)
        {
            var emptyTrack = new Border
            {
                Width = slotWidth,
                Height = 4.5,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = ParseBrush("#1E2332", "#1E2332"),
                CornerRadius = new CornerRadius(2.25),
                ClipToBounds = true
            };
            if (!string.IsNullOrWhiteSpace(tooltip))
            {
                ToolTip.SetTip(emptyTrack, tooltip);
            }
            return emptyTrack;
        }

        double visualPct = Math.Max(clamped, 3.0);
        var track = new Border
        {
            Name = "ProgressBarTrack",
            Height = 4.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Background = ParseBrush("#1E2332", "#1E2332"),
            CornerRadius = new CornerRadius(2.25),
            ClipToBounds = true
        };

        IBrush fillBrush = ParseBrush(fillHex, fillHex);
        if (visualPct >= 99.95)
        {
            track.Child = new Border
            {
                Background = fillBrush,
                CornerRadius = new CornerRadius(2.25)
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
                CornerRadius = new CornerRadius(2.25)
            };
            Grid.SetColumn(fillBar, 0);
            fillGrid.Children.Add(fillBar);
            track.Child = fillGrid;
        }

        var pctText = new TextBlock
        {
            Name = "BarPercentText",
            Text = FormatBarPercent(clamped),
            FontSize = 8.5,
            FontWeight = FontWeight.SemiBold,
            LineHeight = 11,
            Foreground = ParseBrush(labelHex, fillHex),
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var rowGrid = new Grid
        {
            Width = slotWidth,
            Height = 11.0,
            ColumnDefinitions = new ColumnDefinitions("*,28"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(track, 0);
        Grid.SetColumn(pctText, 1);
        rowGrid.Children.Add(track);
        rowGrid.Children.Add(pctText);
        if (!string.IsNullOrWhiteSpace(tooltip))
        {
            ToolTip.SetTip(rowGrid, tooltip);
        }
        return rowGrid;
    }

    private static string FormatBarPercent(double clamped)
    {
        if (clamped >= 99.95) return "100%";
        if (clamped >= 1.0) return $"{Math.Min(99, (int)Math.Round(clamped))}%";
        return $"{clamped:0.0}%";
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
            return words[0].Length >= 2
                ? words[0][..2].ToUpperInvariant()
                : words[0].ToUpperInvariant();
        }
        return string.Concat(words.Take(2).Select(w => char.ToUpperInvariant(w[0])));
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        _searchQuery = SearchBox?.Text ?? "";
        UpdateSortButtonVisuals();
        _lastRenderSignature = null;
        RenderCards();
    }

    private void OnConsoleFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingConsoleCombo || ConsoleFilterCombo is null) return;
        string selected = ConsoleFilterCombo.SelectedItem is ConsoleFilterOption opt ? opt.Value : "";
        if (!string.Equals(_consoleFilter, selected, StringComparison.OrdinalIgnoreCase))
        {
            _consoleFilter = selected;
            UpdateSortButtonVisuals();
            _lastRenderSignature = null;
            RenderCards();
        }
    }

    private void OnResetFiltersClicked(object? sender, RoutedEventArgs e)
        => ResetFilters();

    private void OnSortButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode })
        {
            ToggleSortMode(mode);
        }
    }

    private void OnMissingDepsBannerClicked(object? sender, RoutedEventArgs e)
        => OpenToolchainRequested?.Invoke(_missingDepsTargetScope);

    private void OnEmptyConnectGamesClicked(object? sender, RoutedEventArgs e)
        => ConnectGameRequested?.Invoke();

    private void OnEmptyOpenToolchainClicked(object? sender, RoutedEventArgs e)
        => OpenToolchainRequested?.Invoke("shared");

    private static IBrush ParseBrush(string hex, string fallback)
    {
        try { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse(fallback)); }
    }
}
