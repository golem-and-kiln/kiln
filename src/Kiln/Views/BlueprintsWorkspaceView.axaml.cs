using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DecompObserver.Models;
using DecompObserver.Services;

namespace DecompObserver.Views;

public partial class BlueprintsWorkspaceView : UserControl
{
    private sealed class FilterOption
    {
        public string Label { get; init; } = "";
        public string Value { get; init; } = "";
        public override string ToString() => Label;
    }

    private static readonly List<FilterOption> ConsoleChoices =
    [
        new() { Label = "All", Value = "all" },
        new() { Label = "N64", Value = "n64" },
        new() { Label = "PS2", Value = "ps2" },
        new() { Label = "PS1", Value = "ps1" },
        new() { Label = "PC",  Value = "pc"  }
    ];

    private static readonly IBrush SelectedCardBg = ParseBrush("#0D202A");
    private static readonly IBrush IdleCardBg = ParseBrush("#0D1017");
    private static readonly IBrush SelectedCardBorder = ParseBrush("#06B6D4");
    private static readonly IBrush HoverCardBorder = ParseBrush("#38BDF8");
    private static readonly IBrush IdleCardBorder = ParseBrush("#252834");
    private static readonly IBrush SelectedTitleFg = ParseBrush("#ECFEFF");
    private static readonly IBrush IdleTitleFg = ParseBrush("#F8FAFC");
    private static readonly IBrush TextSelectionBrush = ParseBrush("#2563EB");
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private string _hubRoot = "";
    private string _blueprintsRoot = "";
    private ToolchainManagerService _toolchain = new();
    private string? _activePlatformHint;

    private List<BlueprintItem> _allBlueprints = [];
    private List<BlueprintItem> _visibleBlueprints = [];
    private List<FilterOption> _typeChoices = [new() { Label = "All", Value = "all" }];
    private readonly List<string> _customModalTypes = [];
    private readonly List<(string Id, Border Surface, TextBlock TitleText)> _renderedCards = [];
    private string _platformFilter = "all";
    private string _typeFilter = "all";
    private string _searchQuery = "";
    private string? _selectedBlueprintId;
    private string _lastBindSignature = "";
    private bool _updatingUi;
    private bool _updatingModalChecks;
    private BlueprintItem? _editingBlueprint;
    private readonly DispatcherTimer _toastTimer;

    public int BlueprintCount => _allBlueprints.Count;
    public int VisibleBlueprintCount => _visibleBlueprints.Count;
    public string? SelectedBlueprintId => _selectedBlueprintId;
    public int ChecklistItemCount => GetSelectedBlueprint()?.Checklist.Count ?? 0;
    public bool IsNewModalOpen => NewBlueprintModalOverlay.IsVisible;
    public bool IsEditMode => _editingBlueprint is not null;

    public event Action? BlueprintsChanged;

    public BlueprintsWorkspaceView()
    {
        InitializeComponent();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            StatusToastText.Text = "";
            StatusToastText.IsVisible = false;
        };

        _updatingUi = true;
        ConsoleFilterCombo.ItemsSource = ConsoleChoices;
        ConsoleFilterCombo.SelectedIndex = 0;
        TypeFilterCombo.ItemsSource = _typeChoices;
        TypeFilterCombo.SelectedIndex = 0;
        _updatingUi = false;
    }

    public Control? TakeTopbarToolbar()
    {
        if (BlueprintsToolbarPanel is null || BlueprintsToolbarPlaceholder is null) return null;
        BlueprintsToolbarPlaceholder.Children.Remove(BlueprintsToolbarPanel);
        BlueprintsToolbarPlaceholder.IsVisible = false;
        return BlueprintsToolbarPanel;
    }

    public void Bind(
        string golemRoot,
        string blueprintsRoot,
        ToolchainManagerService toolchain,
        IReadOnlyList<GameCanvasSnapshot> projects,
        string? activePlatformHint = null,
        string? activeGameHint = null,
        Func<string>? getUserLlmNotes = null,
        Func<bool>? getDownloadToolsAsNeeded = null,
        bool skipIfUnchanged = false,
        IReadOnlyList<BlueprintItem>? preScannedBlueprints = null)
    {
        string resolvedRoot = string.IsNullOrWhiteSpace(blueprintsRoot)
            ? BlueprintService.ResolveBlueprintsRoot(golemRoot)
            : blueprintsRoot;

        _hubRoot = golemRoot;
        _blueprintsRoot = resolvedRoot;
        _toolchain = toolchain;
        _activePlatformHint = activePlatformHint;
        _ = activeGameHint;
        _ = getUserLlmNotes;
        _ = getDownloadToolsAsNeeded;
        _ = projects;

        string sig = ComputeBindSignature(resolvedRoot, preScannedBlueprints);
        if (skipIfUnchanged
            && _allBlueprints.Count > 0
            && (NewBlueprintModalOverlay.IsVisible
                || string.Equals(sig, _lastBindSignature, StringComparison.Ordinal)))
        {
            return;
        }

        _lastBindSignature = sig;
        ReloadBlueprints(preserveSelection: true, preScannedBlueprints: preScannedBlueprints);
    }

    private static string ComputeBindSignature(
        string blueprintsRoot,
        IReadOnlyList<BlueprintItem>? preScannedBlueprints = null)
    {
        var fileParts = new List<string>();
        if (preScannedBlueprints is not null)
        {
            foreach (BlueprintItem bp in preScannedBlueprints.OrderBy(b => b.FileName, StringComparer.OrdinalIgnoreCase))
            {
                fileParts.Add($"{bp.Id}|{bp.UpdatedAtUtc}|{bp.RawMarkdown.Length}");
            }
        }
        else if (!string.IsNullOrWhiteSpace(blueprintsRoot) && Directory.Exists(blueprintsRoot))
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(blueprintsRoot, "*.md", SearchOption.TopDirectoryOnly)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(file);
                    if (string.Equals(name, "README.md", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var fi = new FileInfo(file);
                    fileParts.Add($"{name}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}");
                }
            }
            catch { }
        }

        return $"{blueprintsRoot}#{string.Join(",", fileParts)}";
    }

    public void ReloadBlueprints(bool preserveSelection = true, IReadOnlyList<BlueprintItem>? preScannedBlueprints = null)
    {
        if (string.IsNullOrWhiteSpace(_blueprintsRoot) && preScannedBlueprints is null)
        {
            _allBlueprints = [];
            RefreshTypeFilterChoices();
            ApplyFiltersAndRender(preserveSelection: false);
            return;
        }

        _allBlueprints = preScannedBlueprints is not null
            ? preScannedBlueprints.ToList()
            : BlueprintService.ScanBlueprints(_blueprintsRoot);
        RefreshTypeFilterChoices();
        ApplyFiltersAndRender(preserveSelection);
    }

    public void SelectPlatformFilter(string platformId)
    {
        _platformFilter = string.IsNullOrWhiteSpace(platformId) ? "all" : platformId.Trim().ToLowerInvariant();
        SyncConsoleFilterCombo();
        ApplyFiltersAndRender(preserveSelection: true);
    }

    public void SelectTypeFilter(string typeFilter)
    {
        _typeFilter = string.IsNullOrWhiteSpace(typeFilter) ? "all" : typeFilter.Trim();
        SyncTypeFilterCombo();
        ApplyFiltersAndRender(preserveSelection: true);
    }

    public void SelectBlueprintById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        BlueprintItem? match = _visibleBlueprints.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? _allBlueprints.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));
        if (match is null) return;

        if (!_visibleBlueprints.Any(b => string.Equals(b.Id, match.Id, StringComparison.OrdinalIgnoreCase)))
        {
            _platformFilter = "all";
            _typeFilter = "all";
            _searchQuery = "";
            _updatingUi = true;
            SearchBox.Text = "";
            _updatingUi = false;
            SyncConsoleFilterCombo();
            SyncTypeFilterCombo();
            _selectedBlueprintId = match.Id;
            ApplyFiltersAndRender(preserveSelection: true);
            return;
        }

        _selectedBlueprintId = match.Id;
        UpdateListSelectionVisuals();
        RenderDetail();
    }

    public void OpenNewBlueprintModal()
    {
        _editingBlueprint = null;
        BlueprintModalTitleText.Text = "Create New Blueprint";
        BlueprintModalSubmitBtn.Content = "Create Blueprint";

        NewTitleBox.Text = "";
        SetModalPlatforms(
            all: false,
            n64: string.Equals(_activePlatformHint, "n64", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(_activePlatformHint),
            ps2: string.Equals(_activePlatformHint, "ps2", StringComparison.OrdinalIgnoreCase),
            ps1: string.Equals(_activePlatformHint, "ps1", StringComparison.OrdinalIgnoreCase),
            pc: string.Equals(_activePlatformHint, "pc", StringComparison.OrdinalIgnoreCase));

        RefreshModalTypeChoices(selectType: "Gameplay");
        AddNewTypePanel.IsVisible = false;
        NewCustomTypeBox.Text = "";
        NewSummaryBox.Text = "";
        NewNotesBox.Text = "";
        NewModalErrorText.IsVisible = false;
        NewModalErrorText.Text = "";
        NewBlueprintModalOverlay.IsVisible = true;
    }

    public void OpenEditSelectedBlueprintModal()
    {
        BlueprintItem? bp = GetSelectedBlueprint();
        if (bp is not null)
        {
            OpenEditBlueprintModal(bp);
        }
    }

    private void OpenEditBlueprintModal(BlueprintItem bp)
    {
        _editingBlueprint = bp;
        BlueprintModalTitleText.Text = "Edit Blueprint";
        BlueprintModalSubmitBtn.Content = "Save Changes";

        NewTitleBox.Text = bp.Title;
        bool isAll = string.Equals(bp.PlatformsLabel, "All", StringComparison.OrdinalIgnoreCase);
        SetModalPlatforms(
            all: isAll,
            n64: !isAll && bp.Platforms.Any(p => string.Equals(p, "n64", StringComparison.OrdinalIgnoreCase)),
            ps2: !isAll && bp.Platforms.Any(p => string.Equals(p, "ps2", StringComparison.OrdinalIgnoreCase)),
            ps1: !isAll && bp.Platforms.Any(p => string.Equals(p, "ps1", StringComparison.OrdinalIgnoreCase)),
            pc: !isAll && bp.Platforms.Any(p => string.Equals(p, "pc", StringComparison.OrdinalIgnoreCase)));

        RefreshModalTypeChoices(selectType: bp.Genre);
        AddNewTypePanel.IsVisible = false;
        NewCustomTypeBox.Text = "";
        NewSummaryBox.Text = bp.Summary;
        NewNotesBox.Text = bp.IsCustom
            ? (string.IsNullOrWhiteSpace(bp.PromptText) ? bp.BodyMarkdown : bp.PromptText)
            : bp.BodyMarkdown;
        NewModalErrorText.IsVisible = false;
        NewModalErrorText.Text = "";
        NewBlueprintModalOverlay.IsVisible = true;
    }

    public void CloseNewBlueprintModal()
    {
        _editingBlueprint = null;
        NewBlueprintModalOverlay.IsVisible = false;
    }

    private BlueprintItem? GetSelectedBlueprint()
        => _visibleBlueprints.FirstOrDefault(b => string.Equals(b.Id, _selectedBlueprintId, StringComparison.OrdinalIgnoreCase));

    private void ApplyFiltersAndRender(bool preserveSelection)
    {
        string prevId = preserveSelection ? (_selectedBlueprintId ?? "") : "";
        string q = (_searchQuery ?? "").Trim();

        _visibleBlueprints = _allBlueprints
            .Where(b => BlueprintService.MatchesPlatform(b, _platformFilter))
            .Where(b => string.IsNullOrWhiteSpace(_typeFilter)
                || string.Equals(_typeFilter, "all", StringComparison.OrdinalIgnoreCase)
                || string.Equals(b.Genre, _typeFilter, StringComparison.OrdinalIgnoreCase))
            .Where(b => string.IsNullOrWhiteSpace(q)
                || b.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.Genre.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.Summary.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (!string.IsNullOrWhiteSpace(prevId) && _visibleBlueprints.Any(b => string.Equals(b.Id, prevId, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedBlueprintId = prevId;
        }
        else
        {
            _selectedBlueprintId = _visibleBlueprints.FirstOrDefault()?.Id;
        }

        RenderList();
        RenderDetail();
    }

    private void RefreshTypeFilterChoices()
    {
        var choices = new List<FilterOption> { new() { Label = "All", Value = "all" } };
        foreach (string genre in _allBlueprints
            .Select(b => (b.Genre ?? "").Trim())
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.OrdinalIgnoreCase))
        {
            choices.Add(new FilterOption { Label = genre, Value = genre });
        }

        _typeChoices = choices;
        if (!choices.Any(c => string.Equals(c.Value, _typeFilter, StringComparison.OrdinalIgnoreCase)))
        {
            _typeFilter = "all";
        }

        _updatingUi = true;
        TypeFilterCombo.ItemsSource = _typeChoices;
        SyncTypeFilterCombo();
        _updatingUi = false;
    }

    private void RefreshModalTypeChoices(string? selectType = null)
    {
        var types = new List<string> { "Gameplay", "Prerequisite", "QoL" };
        types.AddRange(_allBlueprints
            .Select(b => (b.Genre ?? "").Trim())
            .Where(g => !string.IsNullOrWhiteSpace(g)));
        types.AddRange(_customModalTypes);

        string cleanSelect = (selectType ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(cleanSelect))
        {
            types.Add(cleanSelect);
        }

        List<string> distinctTypes = types
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        NewTypeCombo.ItemsSource = distinctTypes;
        if (!string.IsNullOrWhiteSpace(cleanSelect))
        {
            int idx = distinctTypes.FindIndex(t => string.Equals(t, cleanSelect, StringComparison.OrdinalIgnoreCase));
            NewTypeCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
        else if (distinctTypes.Count > 0)
        {
            NewTypeCombo.SelectedIndex = 0;
        }
    }

    private void SetModalPlatforms(bool all, bool n64, bool ps2, bool ps1, bool pc)
    {
        _updatingModalChecks = true;
        NewPlatAllCheck.IsChecked = all;
        NewPlatN64Check.IsChecked = !all && n64;
        NewPlatPs2Check.IsChecked = !all && ps2;
        NewPlatPs1Check.IsChecked = !all && ps1;
        NewPlatPcCheck.IsChecked = !all && pc;
        _updatingModalChecks = false;
    }

    private void SyncConsoleFilterCombo()
    {
        bool prev = _updatingUi;
        _updatingUi = true;
        int idx = ConsoleChoices.FindIndex(c => string.Equals(c.Value, _platformFilter, StringComparison.OrdinalIgnoreCase));
        ConsoleFilterCombo.SelectedIndex = idx >= 0 ? idx : 0;
        _updatingUi = prev;
    }

    private void SyncTypeFilterCombo()
    {
        bool prev = _updatingUi;
        _updatingUi = true;
        int idx = _typeChoices.FindIndex(c => string.Equals(c.Value, _typeFilter, StringComparison.OrdinalIgnoreCase));
        TypeFilterCombo.SelectedIndex = idx >= 0 ? idx : 0;
        _updatingUi = prev;
    }

    private void RenderList()
    {
        BlueprintListPanel.Children.Clear();
        _renderedCards.Clear();
        if (_visibleBlueprints.Count == 0)
        {
            BlueprintListPanel.Children.Add(new TextBlock
            {
                Text = _allBlueprints.Count == 0
                    ? "No blueprints in blueprints/ yet."
                    : "No blueprints match this filter.",
                FontSize = 12,
                Foreground = ParseBrush("#64748B"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4)
            });
            return;
        }

        foreach (BlueprintItem bp in _visibleBlueprints)
        {
            bool selected = string.Equals(bp.Id, _selectedBlueprintId, StringComparison.OrdinalIgnoreCase);
            var surface = new Border
            {
                Background = selected ? SelectedCardBg : IdleCardBg,
                BorderBrush = selected ? SelectedCardBorder : IdleCardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(11, 9),
                Cursor = HandCursor
            };

            var stack = new StackPanel { Spacing = 5 };

            var titleText = new TextBlock
            {
                Text = bp.Title,
                FontSize = 12.5,
                FontWeight = FontWeight.Bold,
                Foreground = selected ? SelectedTitleFg : IdleTitleFg,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2
            };
            stack.Children.Add(titleText);

            var badgeRow = new WrapPanel { Orientation = Orientation.Horizontal };
            (string cBg, string cBorder, string cFg) = GetConsoleBadgeColors(bp);
            badgeRow.Children.Add(MakePill(bp.PlatformsLabel, cBg, cBorder, cFg));
            if (!string.IsNullOrWhiteSpace(bp.Genre))
            {
                badgeRow.Children.Add(MakePill(bp.Genre, "#161924", "#272A35", "#CBD5E1"));
            }
            stack.Children.Add(badgeRow);

            string cardPreview = !string.IsNullOrWhiteSpace(bp.Summary) ? bp.Summary : bp.PromptText;
            if (!string.IsNullOrWhiteSpace(cardPreview))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = cardPreview,
                    FontSize = 11,
                    Foreground = ParseBrush("#94A3B8"),
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }

            surface.Child = stack;

            string bpId = bp.Id;
            surface.PointerEntered += (_, _) =>
            {
                if (!string.Equals(_selectedBlueprintId, bpId, StringComparison.OrdinalIgnoreCase))
                {
                    surface.BorderBrush = HoverCardBorder;
                }
            };
            surface.PointerExited += (_, _) =>
            {
                if (!string.Equals(_selectedBlueprintId, bpId, StringComparison.OrdinalIgnoreCase))
                {
                    surface.BorderBrush = IdleCardBorder;
                }
            };
            surface.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed)
                {
                    return;
                }
                e.Handled = true;
                if (string.Equals(_selectedBlueprintId, bpId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _selectedBlueprintId = bpId;
                UpdateListSelectionVisuals();
                RenderDetail();
            };

            _renderedCards.Add((bpId, surface, titleText));
            BlueprintListPanel.Children.Add(surface);
        }
    }

    private void UpdateListSelectionVisuals()
    {
        foreach (var (id, surface, titleText) in _renderedCards)
        {
            bool selected = string.Equals(id, _selectedBlueprintId, StringComparison.OrdinalIgnoreCase);
            surface.Background = selected ? SelectedCardBg : IdleCardBg;
            surface.BorderBrush = selected ? SelectedCardBorder : IdleCardBorder;
            titleText.Foreground = selected ? SelectedTitleFg : IdleTitleFg;
        }
    }

    private void RenderDetail()
    {
        BlueprintItem? bp = GetSelectedBlueprint();
        if (bp is null)
        {
            EmptyDetailText.IsVisible = true;
            BlueprintDetailPanel.IsVisible = false;
            DetailPreviewOverlayBtn.IsVisible = false;
            return;
        }

        EmptyDetailText.IsVisible = false;
        BlueprintDetailPanel.IsVisible = true;
        DetailPreviewOverlayBtn.IsVisible = string.Equals(bp.Id, "golem-f1-overlay", StringComparison.OrdinalIgnoreCase);

        DetailTitleText.Text = bp.Title;
        (string pBg, string pBorder, string pFg) = GetConsoleBadgeColors(bp);
        DetailPlatformBadge.Background = ParseBrush(pBg);
        DetailPlatformBadge.BorderBrush = ParseBrush(pBorder);
        DetailPlatformText.Foreground = ParseBrush(pFg);
        DetailPlatformText.Text = bp.PlatformsLabel;
        DetailGenreBadge.IsVisible = !string.IsNullOrWhiteSpace(bp.Genre);
        DetailGenreText.Text = bp.Genre;

        ChecklistPanel.Children.Clear();
        bool showChecklist = !bp.IsCustom && bp.Checklist.Count > 0;
        if (showChecklist)
        {
            ChecklistSection.IsVisible = true;
            PromptSection.IsVisible = false;
            foreach (string item in bp.Checklist)
            {
                var row = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                    Margin = new Thickness(0, 1)
                };
                var bullet = new TextBlock
                {
                    Text = "•",
                    FontSize = 14,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush("#38BDF8"),
                    Margin = new Thickness(0, 0, 9, 0),
                    VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetColumn(bullet, 0);

                var label = new SelectableTextBlock
                {
                    FontSize = 12.5,
                    LineHeight = 19,
                    Foreground = ParseBrush("#CBD5E1"),
                    SelectionBrush = TextSelectionBrush,
                    TextWrapping = TextWrapping.Wrap
                };
                AppendFormattedChecklistInlines(label, item);
                Grid.SetColumn(label, 1);

                row.Children.Add(bullet);
                row.Children.Add(label);
                ChecklistPanel.Children.Add(row);
            }
        }
        else
        {
            ChecklistSection.IsVisible = false;
            PromptSection.IsVisible = true;
            DetailPromptText.Text = string.IsNullOrWhiteSpace(bp.PromptText)
                ? bp.BodyMarkdown
                : bp.PromptText;
        }
    }

    private static void AppendFormattedChecklistInlines(TextBlock target, string rawItem)
    {
        string clean = (rawItem ?? "").Replace("`", "");
        if (clean.StartsWith("**", StringComparison.Ordinal))
        {
            int endBold = clean.IndexOf("**", 2, StringComparison.Ordinal);
            if (endBold > 2)
            {
                string boldPart = clean[2..endBold];
                string restPart = clean[(endBold + 2)..];
                target.Inlines ??= new InlineCollection();
                target.Inlines.Add(new Run(boldPart)
                {
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ParseBrush("#F8FAFC")
                });
                target.Inlines.Add(new Run(restPart.Replace("**", ""))
                {
                    Foreground = ParseBrush("#CBD5E1")
                });
                return;
            }
        }
        target.Text = clean.Replace("**", "");
    }

    private void OnConsoleFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (ConsoleFilterCombo.SelectedItem is FilterOption opt)
        {
            SelectPlatformFilter(opt.Value);
        }
    }

    private void OnTypeFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (TypeFilterCombo.SelectedItem is FilterOption opt)
        {
            SelectTypeFilter(opt.Value);
        }
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_updatingUi) return;
        _searchQuery = SearchBox.Text ?? "";
        ApplyFiltersAndRender(preserveSelection: true);
    }

    private void OnEditBlueprintClicked(object? sender, RoutedEventArgs e)
        => OpenEditSelectedBlueprintModal();

    private void OnPreviewGolemOverlayClicked(object? sender, RoutedEventArgs e)
    {
        string baseRoot = !string.IsNullOrWhiteSpace(_hubRoot) ? _hubRoot : AppContext.BaseDirectory;
        string exePath = Path.Combine(baseRoot, "toolchain", "bundled", "golem-overlay", "out", "GolemOverlayPreview.exe");
        if (!File.Exists(exePath))
        {
            ShowToast("GolemOverlayPreview.exe not found (rebuild toolchain/bundled/golem-overlay)");
            return;
        }

        try
        {
            PreparedExecutableLaunch launch = PlatformShell.PrepareExecutableLaunch(
                exePath,
                "",
                Path.GetDirectoryName(exePath) ?? baseRoot);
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
            ShowToast("Launched Golem Menu Preview ✓");
        }
        catch (Exception ex)
        {
            ShowToast($"Preview launch failed: {ex.Message}");
        }
    }

    private void OnCloseNewModalClicked(object? sender, RoutedEventArgs e)
        => CloseNewBlueprintModal();

    private void OnNewPlatformCheckChanged(object? sender, RoutedEventArgs e)
    {
        if (_updatingModalChecks) return;
        _updatingModalChecks = true;
        try
        {
            if (ReferenceEquals(sender, NewPlatAllCheck) && NewPlatAllCheck.IsChecked == true)
            {
                NewPlatN64Check.IsChecked = false;
                NewPlatPs2Check.IsChecked = false;
                NewPlatPs1Check.IsChecked = false;
                NewPlatPcCheck.IsChecked = false;
            }
            else if (!ReferenceEquals(sender, NewPlatAllCheck)
                && NewPlatN64Check.IsChecked == true
                && NewPlatPs2Check.IsChecked == true
                && NewPlatPs1Check.IsChecked == true
                && NewPlatPcCheck.IsChecked == true)
            {
                NewPlatAllCheck.IsChecked = true;
                NewPlatN64Check.IsChecked = false;
                NewPlatPs2Check.IsChecked = false;
                NewPlatPs1Check.IsChecked = false;
                NewPlatPcCheck.IsChecked = false;
            }
        }
        finally
        {
            _updatingModalChecks = false;
        }
    }

    private void OnToggleAddNewTypeClicked(object? sender, RoutedEventArgs e)
    {
        AddNewTypePanel.IsVisible = !AddNewTypePanel.IsVisible;
        if (AddNewTypePanel.IsVisible)
        {
            NewCustomTypeBox.Focus();
        }
    }

    private void OnNewCustomTypeBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitNewCustomType();
        }
    }

    private void OnConfirmAddNewTypeClicked(object? sender, RoutedEventArgs e)
        => CommitNewCustomType();

    private void CommitNewCustomType()
    {
        string newType = (NewCustomTypeBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(newType))
        {
            AddNewTypePanel.IsVisible = false;
            return;
        }

        if (!_customModalTypes.Any(t => string.Equals(t, newType, StringComparison.OrdinalIgnoreCase)))
        {
            _customModalTypes.Add(newType);
        }

        RefreshModalTypeChoices(selectType: newType);
        NewCustomTypeBox.Text = "";
        AddNewTypePanel.IsVisible = false;
    }

    private void OnCreateBlueprintConfirmedClicked(object? sender, RoutedEventArgs e)
    {
        string title = (NewTitleBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            NewModalErrorText.Text = "Please enter a blueprint title.";
            NewModalErrorText.IsVisible = true;
            return;
        }

        bool useAllConsoles = NewPlatAllCheck.IsChecked == true
            || (NewPlatN64Check.IsChecked == true
                && NewPlatPs2Check.IsChecked == true
                && NewPlatPs1Check.IsChecked == true
                && NewPlatPcCheck.IsChecked == true);

        var plats = new List<string>();
        if (useAllConsoles)
        {
            plats.Add("all");
        }
        else
        {
            if (NewPlatN64Check.IsChecked == true) plats.Add("n64");
            if (NewPlatPs2Check.IsChecked == true) plats.Add("ps2");
            if (NewPlatPs1Check.IsChecked == true) plats.Add("ps1");
            if (NewPlatPcCheck.IsChecked == true) plats.Add("pc");
            if (plats.Count == 0)
            {
                plats.Add("all");
            }
        }

        string selectedType = (NewTypeCombo.SelectedItem as string ?? "General").Trim();

        try
        {
            BlueprintItem saved;
            bool wasEdit = _editingBlueprint is not null;
            if (_editingBlueprint is not null)
            {
                saved = BlueprintService.UpdateBlueprint(
                    _editingBlueprint.FilePath,
                    title,
                    plats,
                    selectedType,
                    NewSummaryBox.Text ?? "",
                    NewNotesBox.Text ?? "");
            }
            else
            {
                string root = string.IsNullOrWhiteSpace(_blueprintsRoot)
                    ? BlueprintService.ResolveBlueprintsRoot(_hubRoot)
                    : _blueprintsRoot;
                saved = BlueprintService.CreateBlueprint(
                    root,
                    title,
                    plats,
                    selectedType,
                    "",
                    "",
                    NewSummaryBox.Text ?? "",
                    NewNotesBox.Text ?? "");
            }

            CloseNewBlueprintModal();
            ReloadBlueprints(preserveSelection: false);
            SelectBlueprintById(saved.Id);
            ShowToast(wasEdit ? $"Saved {saved.FileName} ✓" : $"Created {saved.FileName} ✓");
            BlueprintsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            NewModalErrorText.Text = ex.Message;
            NewModalErrorText.IsVisible = true;
        }
    }

    private void ShowToast(string message)
    {
        StatusToastText.Text = message;
        StatusToastText.IsVisible = !string.IsNullOrWhiteSpace(message);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static Border MakePill(string text, string bgHex, string borderHex, string fgHex) => new()
    {
        Background = ParseBrush(bgHex),
        BorderBrush = ParseBrush(borderHex),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 1),
        Margin = new Thickness(0, 0, 5, 3),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush(fgHex)
        }
    };

    private static (string BgHex, string BorderHex, string FgHex) GetConsoleBadgeColors(BlueprintItem bp)
    {
        if (string.Equals(bp.PlatformsLabel, "All", StringComparison.OrdinalIgnoreCase) || bp.Platforms.Count != 1)
        {
            return ("#475569", "#64748B", "#F8FAFC");
        }

        return bp.Platforms[0].Trim().ToLowerInvariant() switch
        {
            PlatformIds.N64 => ("#DC2626", "#EF4444", "#FFFFFF"),
            PlatformIds.Ps2 => ("#2563EB", "#3B82F6", "#FFFFFF"),
            PlatformIds.Ps1 => ("#9333EA", "#A855F7", "#FFFFFF"),
            PlatformIds.Saturn => ("#D97706", "#F59E0B", "#FFFFFF"),
            PlatformIds.Psp => ("#0891B2", "#06B6D4", "#FFFFFF"),
            PlatformIds.PsVita => ("#DB2777", "#EC4899", "#FFFFFF"),
            PlatformIds.WiiU => ("#0284C7", "#0EA5E9", "#FFFFFF"),
            PlatformIds.Pc  => ("#16A34A", "#22C55E", "#FFFFFF"),
            _               => ("#475569", "#64748B", "#F8FAFC")
        };
    }

    private static IBrush ParseBrush(string hex)
        => Brush.Parse(hex);
}
