using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using DecompObserver.Models;

namespace DecompObserver.Views;

public partial class ReferenceLibraryWorkspaceView : UserControl
{
    private const string TableColumns = "*,112,104,136,228";

    public const string SubTabAll = "all";
    public const string SubTabDecomps = "decomps";
    public const string SubTabPcPorts = "pcports";

    private readonly List<ReferenceLibraryEntry> _referenceEntries = [];
    private readonly List<string> _renderedTitles = [];
    private string _subTab = SubTabAll;
    private Action? _onOpenReferenceFolder;
    private Action? _onAddReferenceFolder;
    private Action<string>? _onRemoveReferenceFolder;
    private Action<ReferenceLibraryEntry>? _onOpenReferenceEntry;
    private string? _lastRenderSignature;
    private string _sortMode = "alphabet";
    private bool _sortAscending = true;

    public string ActiveSubTab => _subTab;
    public string SortMode => _sortMode;
    public bool SortAscending => _sortAscending;
    public bool IsReferenceTableVisible => ReferenceTableBorder.IsVisible;
    public bool IsCardsViewVisible => CardsScrollViewer.IsVisible;
    public bool IsEmptyStateVisible => EmptyStateBorder.IsVisible;

    public ReferenceLibraryWorkspaceView()
    {
        InitializeComponent();
    }

    public void Bind(
        IReadOnlyList<ReferenceLibraryEntry>? referenceEntries,
        string? subTab = null,
        Action? onOpenReferenceFolder = null,
        Action? onAddReferenceFolder = null,
        Action<string>? onRemoveReferenceFolder = null,
        Action<ReferenceLibraryEntry>? onOpenReferenceEntry = null)
    {
        _subTab = NormalizeSubTab(subTab);
        _onOpenReferenceFolder = onOpenReferenceFolder;
        _onAddReferenceFolder = onAddReferenceFolder;
        _onRemoveReferenceFolder = onRemoveReferenceFolder;
        _onOpenReferenceEntry = onOpenReferenceEntry;

        _referenceEntries.Clear();
        if (referenceEntries is not null)
        {
            _referenceEntries.AddRange(referenceEntries);
        }

        RenderReferenceLibraryViewIfChanged();
    }

    public static string NormalizeSubTab(string? raw)
        => (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "decomps" or "reference:decomps" or "ref:decomps" => SubTabDecomps,
            "pcports" or "pc_ports" or "ports" or "reference:pcports" or "ref:pcports" => SubTabPcPorts,
            _ => SubTabAll
        };

    public void SetSortMode(string mode, bool? ascending = null)
    {
        string norm = NormalizeSortMode(mode);
        _sortMode = norm;
        _sortAscending = ascending ?? GetDefaultAscendingForMode(norm);
        RenderReferenceLibraryViewIfChanged();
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

        RenderReferenceLibraryViewIfChanged();
    }

    public IReadOnlyList<string> GetRenderedTitles() => _renderedTitles;

    private void OnHeaderSortClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode })
        {
            ToggleSortMode(mode);
        }
    }

    private void OnOpenFolderClicked(object? sender, RoutedEventArgs e) => _onOpenReferenceFolder?.Invoke();

    private void OnAddFolderClicked(object? sender, RoutedEventArgs e) => _onAddReferenceFolder?.Invoke();

    private static string NormalizeSortMode(string? mode)
    {
        string norm = (mode ?? "").Trim().ToLowerInvariant();
        return norm switch
        {
            "alphabet" or "name" or "reference" or "title" => "alphabet",
            "console" or "platform" => "console",
            "size" => "size",
            "type" or "material" or "category" => "type",
            "source" or "files" or "src" => "source",
            _ => "alphabet"
        };
    }

    private static bool GetDefaultAscendingForMode(string norm)
        => norm is "alphabet" or "console" or "type";

    private void RenderReferenceLibraryViewIfChanged()
    {
        string renderSig = BuildRenderSignature();
        if (string.Equals(renderSig, _lastRenderSignature, StringComparison.Ordinal))
        {
            return;
        }
        _lastRenderSignature = renderSig;

        if (_subTab == SubTabAll)
        {
            RenderReferenceRows();
            return;
        }

        RenderReferenceCardSections();
    }

    private string BuildRenderSignature()
    {
        var sb = new StringBuilder(512);
        sb.Append(_subTab).Append('|');
        if (_subTab == SubTabAll)
        {
            sb.Append(_sortMode).Append('|').Append(_sortAscending ? '1' : '0').Append('|');
        }
        sb.Append(_referenceEntries.Count);
        foreach (ReferenceLibraryEntry entry in _referenceEntries)
        {
            sb.Append('\n')
              .Append(entry.Platform).Append('|')
              .Append(entry.Category).Append('|')
              .Append(entry.Title).Append('|')
              .Append(entry.RawFolderName).Append('|')
              .Append(entry.MaterialType).Append('|')
              .Append(entry.Path).Append('|')
              .Append(entry.SourceFileCount).Append('|')
              .Append(entry.SizeBytes).Append('|')
              .Append(entry.IsLinkedExternal ? '1' : '0').Append('|')
              .Append(entry.IsMissing ? '1' : '0');
        }
        return sb.ToString();
    }

    private void UpdateSortHeaderVisuals()
    {
        IBrush activeText = ParseBrush("#F8FAFC", "#F8FAFC");
        IBrush idleText = ParseBrush("#8E9AB0", "#8E9AB0");
        IBrush activeAccent = ParseBrush("#A855F7", "#A855F7");
        string arrow = _sortAscending ? "↑" : "↓";

        void ApplyHeader(string mode, TextBlock labelTb, TextBlock arrowTb, Border accentBorder)
        {
            bool active = string.Equals(_sortMode, mode, StringComparison.OrdinalIgnoreCase);
            labelTb.Foreground = active ? activeText : idleText;
            arrowTb.Text = active ? arrow : "";
            accentBorder.Background = active ? activeAccent : Brushes.Transparent;
        }

        ApplyHeader("alphabet", HeaderSortReferenceText, HeaderSortReferenceArrow, HeaderSortReferenceAccent);
        ApplyHeader("console", HeaderSortConsoleText, HeaderSortConsoleArrow, HeaderSortConsoleAccent);
        ApplyHeader("size", HeaderSortSizeText, HeaderSortSizeArrow, HeaderSortSizeAccent);
        ApplyHeader("type", HeaderSortTypeText, HeaderSortTypeArrow, HeaderSortTypeAccent);
        ApplyHeader("source", HeaderSortFilesText, HeaderSortFilesArrow, HeaderSortFilesAccent);
    }

    private void RenderReferenceRows()
    {
        UpdateSortHeaderVisuals();
        ReferenceRowsPanel.Children.Clear();
        SectionsPanel.Children.Clear();
        _renderedTitles.Clear();

        List<ReferenceLibraryEntry> sorted = SortEntries(_referenceEntries).ToList();
        foreach (ReferenceLibraryEntry entry in sorted)
        {
            _renderedTitles.Add(entry.Title);
        }

        if (sorted.Count == 0)
        {
            EmptyStateBorder.IsVisible = true;
            ReferenceTableBorder.IsVisible = false;
            CardsScrollViewer.IsVisible = false;
            return;
        }

        EmptyStateBorder.IsVisible = false;
        CardsScrollViewer.IsVisible = false;
        ReferenceTableBorder.IsVisible = true;

        IBrush cellDividerBrush = ParseBrush("#1E2230", "#1E2230");
        IBrush rowDividerBrush = ParseBrush("#1D202C", "#1D202C");
        IBrush titleBrush = ParseBrush("#F8FAFC", "#F8FAFC");
        IBrush sizeBrush = ParseBrush("#CBD5E1", "#CBD5E1");
        IBrush emptyDashBrush = ParseBrush("#475569", "#475569");

        for (int i = 0; i < sorted.Count; i++)
        {
            ReferenceLibraryEntry entry = sorted[i];
            ReferenceLibraryEntry capturedEntry = entry;
            (string platLabel, string platAccentHex, string platBadgeBgHex) = GetPlatformColors(entry.Platform);
            bool isPort = entry.Category == "pc_port";
            string materialText = GetMaterialText(entry, isPort);

            bool isLeaked = materialText.Contains("Leaked", StringComparison.OrdinalIgnoreCase);
            bool isOpenEngine = materialText.Contains("Open-source engine", StringComparison.OrdinalIgnoreCase);
            string pillBgHex = entry.IsMissing ? "#3B1219"
                : (isLeaked ? "#2B1E0A" : (isOpenEngine ? "#0B291E" : (isPort ? "#13213D" : "#241738")));
            string pillBorderHex = entry.IsMissing ? "#EF4444"
                : (isLeaked ? "#B45309" : (isOpenEngine ? "#059669" : (isPort ? "#1E40AF" : "#7E22CE")));
            string pillFgHex = entry.IsMissing ? "#FCA5A5"
                : (isLeaked ? "#FCD34D" : (isOpenEngine ? "#6EE7B7" : (isPort ? "#93C5FD" : "#D8B4FE")));

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions(TableColumns),
                MinHeight = 46
            };

            // Col 0: Reference (platform accent bar + clean game title)
            var titleInner = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var accentStrip = new Border
            {
                Width = 3,
                Height = 20,
                CornerRadius = new CornerRadius(1.5),
                Background = ParseBrush(entry.IsMissing ? "#DC2626" : platAccentHex, "#A855F7"),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var titleTb = new TextBlock
            {
                Text = entry.Title,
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
            titleInner.Children.Add(accentStrip);
            titleInner.Children.Add(titleTb);

            var titleCell = new Border
            {
                BorderBrush = cellDividerBrush,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(14, 8, 12, 8),
                Child = titleInner
            };
            Grid.SetColumn(titleCell, 0);
            rowGrid.Children.Add(titleCell);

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
            var sizeTb = new TextBlock
            {
                Text = !entry.IsMissing && entry.SizeBytes > 0 ? FormatBytes(entry.SizeBytes) : "—",
                FontSize = 12,
                FontWeight = FontWeight.Medium,
                Foreground = !entry.IsMissing && entry.SizeBytes > 0 ? sizeBrush : emptyDashBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            var sizeCell = new Border
            {
                BorderBrush = cellDividerBrush,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(12, 8),
                Child = sizeTb
            };
            Grid.SetColumn(sizeCell, 2);
            rowGrid.Children.Add(sizeCell);

            // Col 3: Source files count (+ optional Unlink for external links)
            var filesRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            filesRow.Children.Add(new TextBlock
            {
                Text = entry.IsMissing ? "Unplugged" : $"{entry.SourceFileCount:N0} src",
                FontSize = 12,
                FontWeight = FontWeight.Medium,
                Foreground = ParseBrush(entry.IsMissing ? "#FCA5A5" : "#CBD5E1", "#CBD5E1"),
                VerticalAlignment = VerticalAlignment.Center
            });
            if (entry.IsLinkedExternal)
            {
                string capturedRemovePath = entry.Path;
                var unlinkBtn = new Button
                {
                    Classes = { "secondaryPillBtn" },
                    Content = "Unlink",
                    MinHeight = 22,
                    Padding = new Thickness(7, 1),
                    FontSize = 10,
                    VerticalAlignment = VerticalAlignment.Center
                };
                unlinkBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    _onRemoveReferenceFolder?.Invoke(capturedRemovePath);
                };
                filesRow.Children.Add(unlinkBtn);
            }
            var filesCell = new Border
            {
                BorderBrush = cellDividerBrush,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(12, 8),
                Child = filesRow
            };
            Grid.SetColumn(filesCell, 3);
            rowGrid.Children.Add(filesCell);

            // Col 4: Reference Material Type
            var typePill = new Border
            {
                Background = ParseBrush(pillBgHex, "#241738"),
                BorderBrush = ParseBrush(pillBorderHex, "#7E22CE"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(9, 2.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = materialText,
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ParseBrush(pillFgHex, "#D8B4FE"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1
                }
            };
            var typeCell = new Border
            {
                Padding = new Thickness(12, 8, 14, 8),
                Child = typePill
            };
            Grid.SetColumn(typeCell, 4);
            rowGrid.Children.Add(typeCell);

            var rowSurface = new Border
            {
                Classes = { "projectRowSurface" },
                BorderBrush = rowDividerBrush,
                BorderThickness = i == sorted.Count - 1 ? new Thickness(0) : new Thickness(0, 0, 0, 1),
                Child = rowGrid
            };
            if (entry.IsMissing)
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
                Content = rowSurface
            };
            ToolTip.SetTip(btn, $"{entry.Title}\n{materialText}\n{entry.Path}");
            btn.Click += (_, _) => _onOpenReferenceEntry?.Invoke(capturedEntry);
            ReferenceRowsPanel.Children.Add(btn);
        }
    }

    private void RenderReferenceCardSections()
    {
        ReferenceTableBorder.IsVisible = false;
        EmptyStateBorder.IsVisible = false;
        CardsScrollViewer.IsVisible = true;
        ReferenceRowsPanel.Children.Clear();
        SectionsPanel.Children.Clear();
        _renderedTitles.Clear();

        List<ReferenceLibraryEntry> decomps = _referenceEntries
            .Where(e => !string.Equals(e.Category, "pc_port", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<ReferenceLibraryEntry> pcPorts = _referenceEntries
            .Where(e => string.Equals(e.Category, "pc_port", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (_subTab == SubTabDecomps)
        {
            foreach (ReferenceLibraryEntry e in decomps) _renderedTitles.Add(e.Title);
            SectionsPanel.Children.Add(BuildCardSection(
                "Decomps",
                "#A855F7",
                decomps.Select(e => BuildReferenceCard(e, isPortSection: false)),
                "Drop a vanilla decomp repo into reference_library/ or click + Link Folder."));
            return;
        }

        if (_subTab == SubTabPcPorts)
        {
            foreach (ReferenceLibraryEntry e in pcPorts) _renderedTitles.Add(e.Title);
            SectionsPanel.Children.Add(BuildCardSection(
                "PC Ports",
                "#3B82F6",
                pcPorts.Select(e => BuildReferenceCard(e, isPortSection: true)),
                "Drop a vanilla PC port repo into reference_library/ or click + Link Folder."));
        }
    }

    private IEnumerable<ReferenceLibraryEntry> SortEntries(IEnumerable<ReferenceLibraryEntry> source)
        => _sortMode switch
        {
            "console" => _sortAscending
                ? source.OrderBy(e => GetConsoleSortOrder(e.Platform)).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
                : source.OrderByDescending(e => GetConsoleSortOrder(e.Platform)).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase),
            "size" => _sortAscending
                ? source.OrderBy(e => e.IsMissing ? 1 : 0).ThenBy(e => e.SizeBytes).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(e => e.IsMissing ? 1 : 0).ThenByDescending(e => e.SizeBytes).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase),
            "type" => _sortAscending
                ? source.OrderBy(e => GetMaterialText(e, e.Category == "pc_port"), StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
                : source.OrderByDescending(e => GetMaterialText(e, e.Category == "pc_port"), StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase),
            "source" => _sortAscending
                ? source.OrderBy(e => e.IsMissing ? -1 : e.SourceFileCount).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
                : source.OrderByDescending(e => e.IsMissing ? -1 : e.SourceFileCount).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase),
            _ => _sortAscending
                ? source.OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
                : source.OrderByDescending(e => e.Title, StringComparer.OrdinalIgnoreCase)
        };

    private static int GetConsoleSortOrder(string platId)
        => platId switch
        {
            PlatformIds.N64 => 0,
            PlatformIds.Ps1 => 1,
            PlatformIds.Ps2 => 2,
            PlatformIds.Saturn => 3,
            PlatformIds.Psp => 4,
            PlatformIds.PsVita => 5,
            PlatformIds.WiiU => 6,
            PlatformIds.Pc => 7,
            _ => 8
        };

    private static string GetMaterialText(ReferenceLibraryEntry entry, bool isPort)
        => string.IsNullOrWhiteSpace(entry.MaterialType)
            ? (isPort ? "Native PC port" : "Decompilation")
            : entry.MaterialType;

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

    private Button BuildReferenceCard(ReferenceLibraryEntry entry, bool isPortSection)
    {
        (string platLabel, _, string platBadgeBgHex) = GetPlatformColors(entry.Platform);
        string topAccentHex = entry.IsMissing ? "#DC2626" : (isPortSection ? "#3B82F6" : "#A855F7");
        string pillBgHex = entry.IsMissing ? "#3B1219" : (isPortSection ? "#13213D" : "#241738");
        string pillBorderHex = entry.IsMissing ? "#EF4444" : (isPortSection ? "#1E40AF" : "#7E22CE");
        string pillFgHex = entry.IsMissing ? "#FCA5A5" : (isPortSection ? "#60A5FA" : "#D8B4FE");
        string pillText = entry.IsMissing ? "Missing" : "Vanilla";

        var cardGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto") };
        var topStrip = new Border
        {
            Height = 3,
            Background = ParseBrush(topAccentHex, "#A855F7")
        };
        Grid.SetRow(topStrip, 0);
        cardGrid.Children.Add(topStrip);

        var body = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(14, 12, 14, 12)
        };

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

        string statsText = entry.IsMissing
            ? "Unplugged"
            : (entry.SizeBytes > 0 ? $"{FormatBytes(entry.SizeBytes)} · {entry.SourceFileCount:N0} src" : $"{entry.SourceFileCount:N0} src");
        var statsTb = new TextBlock
        {
            Text = statsText,
            FontSize = 11,
            FontWeight = FontWeight.Medium,
            Foreground = ParseBrush("#64748B", "#64748B"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(statsTb, 1);
        metaRow.Children.Add(statsTb);

        var statusPill = new Border
        {
            Background = ParseBrush(pillBgHex, "#241738"),
            BorderBrush = ParseBrush(pillBorderHex, "#7E22CE"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = pillText,
                FontSize = 10.5,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush(pillFgHex, "#D8B4FE")
            }
        };
        Grid.SetColumn(statusPill, 3);
        metaRow.Children.Add(statusPill);
        body.Children.Add(metaRow);

        string materialText = GetMaterialText(entry, isPortSection);
        var titleBlock = new StackPanel { Spacing = 3 };
        titleBlock.Children.Add(new TextBlock
        {
            Text = entry.Title,
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1
        });
        titleBlock.Children.Add(new TextBlock
        {
            Text = materialText,
            FontSize = 11.5,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1
        });
        body.Children.Add(titleBlock);

        var footerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        badgeRow.Children.Add(new TextBlock
        {
            Text = entry.IsLinkedExternal ? "Linked · Read-only" : "Read-only",
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#64748B", "#64748B"),
            VerticalAlignment = VerticalAlignment.Center
        });
        if (entry.IsLinkedExternal)
        {
            string capturedRemovePath = entry.Path;
            var unlinkBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = "Unlink",
                MinHeight = 20,
                Padding = new Thickness(7, 1),
                FontSize = 10
            };
            unlinkBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                _onRemoveReferenceFolder?.Invoke(capturedRemovePath);
            };
            badgeRow.Children.Add(unlinkBtn);
        }
        Grid.SetColumn(badgeRow, 0);
        footerRow.Children.Add(badgeRow);
        body.Children.Add(footerRow);

        Grid.SetRow(body, 1);
        cardGrid.Children.Add(body);

        var surface = new Border
        {
            Classes = { "projectCardSurface", "reference" },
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
            Content = surface
        };
        ToolTip.SetTip(btn, $"{entry.Title}\n{materialText}\n{entry.Path}");
        ReferenceLibraryEntry capturedEntry = entry;
        btn.Click += (_, _) => _onOpenReferenceEntry?.Invoke(capturedEntry);
        return btn;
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

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }

    private static IBrush ParseBrush(string hex, string fallback)
    {
        try { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse(fallback)); }
    }
}
