using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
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

public partial class GddsWorkspaceView : UserControl
{
    private sealed class FilterOption
    {
        public string Label { get; init; } = "";
        public string Value { get; init; } = "";
        public override string ToString() => Label;
    }

    private static readonly List<FilterOption> PlatformChoices =
    [
        new() { Label = "All", Value = "all" },
        new() { Label = "N64", Value = "n64" },
        new() { Label = "PS2", Value = "ps2" },
        new() { Label = "PS1", Value = "ps1" },
        new() { Label = "PC",  Value = "pc"  }
    ];

    private static readonly List<FilterOption> ShelfChoices =
    [
        new() { Label = "All Shelves",          Value = "all" },
        new() { Label = "000 · Catalog",        Value = "000" },
        new() { Label = "100 · Hardware",       Value = "100" },
        new() { Label = "200 · SDKs & VMs",     Value = "200" },
        new() { Label = "300 · Engines & Ports", Value = "300" }
    ];

    private static readonly IBrush SelectedCardBg = ParseBrush("#0D202A");
    private static readonly IBrush IdleCardBg = ParseBrush("#0D1017");
    private static readonly IBrush SelectedCardBorder = ParseBrush("#06B6D4");
    private static readonly IBrush HoverCardBorder = ParseBrush("#38BDF8");
    private static readonly IBrush IdleCardBorder = ParseBrush("#252834");
    private static readonly IBrush SelectedTitleFg = ParseBrush("#ECFEFF");
    private static readonly IBrush IdleTitleFg = ParseBrush("#F8FAFC");
    private static readonly IBrush TextSelectionBrush = ParseBrush("#2563EB");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Courier New, monospace");
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Regex TableSeparatorCellRegex = new(@"^:?-{2,}:?$", RegexOptions.Compiled);
    private static readonly Regex InlineLinkRegex = new(@"\[([^\]]+)\]\([^)]+\)", RegexOptions.Compiled);

    private string _hubRoot = "";
    private List<GddsDocument> _allDocs = [];
    private List<GddsDocument> _visibleDocs = [];
    private readonly List<(string Id, Border Surface, TextBlock TitleText)> _renderedCards = [];
    private string _platformFilter = "all";
    private string _shelfFilter = "all";
    private string _searchQuery = "";
    private string? _selectedDocId;
    private string _lastBindSignature = "";
    private bool _updatingUi;
    private readonly DispatcherTimer _toastTimer;

    public int BookCount => _allDocs.Count;
    public int VisibleBookCount => _visibleDocs.Count;
    public string? SelectedBookId => _selectedDocId;

    public GddsWorkspaceView()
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
        PlatformFilterCombo.ItemsSource = PlatformChoices;
        PlatformFilterCombo.SelectedIndex = 0;
        ShelfFilterCombo.ItemsSource = ShelfChoices;
        ShelfFilterCombo.SelectedIndex = 0;
        _updatingUi = false;
    }

    public Control? TakeTopbarToolbar()
    {
        if (GddsToolbarPanel is null || GddsToolbarPlaceholder is null) return null;
        GddsToolbarPlaceholder.Children.Remove(GddsToolbarPanel);
        GddsToolbarPlaceholder.IsVisible = false;
        return GddsToolbarPanel;
    }

    public void Bind(string golemRoot, bool skipIfUnchanged = false)
    {
        _hubRoot = golemRoot ?? "";
        List<GddsDocument> docs = GddsService.ScanDocuments(_hubRoot);
        string sig = $"{_hubRoot}#{docs.Count}#{string.Join(",", docs.Select(d => $"{d.Id}:{d.SizeBytes}"))}";
        if (skipIfUnchanged && _allDocs.Count > 0 && string.Equals(sig, _lastBindSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastBindSignature = sig;
        _allDocs = docs;
        ApplyFiltersAndRender(preserveSelection: true);
    }

    public void SelectPlatformFilter(string platformId)
    {
        _platformFilter = string.IsNullOrWhiteSpace(platformId) ? "all" : platformId.Trim().ToLowerInvariant();
        SyncPlatformCombo();
        ApplyFiltersAndRender(preserveSelection: true);
    }

    public void SelectShelfFilter(string shelfBand)
    {
        _shelfFilter = string.IsNullOrWhiteSpace(shelfBand) ? "all" : shelfBand.Trim().ToLowerInvariant();
        SyncShelfCombo();
        ApplyFiltersAndRender(preserveSelection: true);
    }

    public void SetSearchQuery(string query)
    {
        _searchQuery = query ?? "";
        _updatingUi = true;
        SearchBox.Text = _searchQuery;
        _updatingUi = false;
        ApplyFiltersAndRender(preserveSelection: true);
    }

    public void SelectBookById(string idOrCallNumber)
    {
        if (string.IsNullOrWhiteSpace(idOrCallNumber)) return;
        GddsDocument? match = _visibleDocs.FirstOrDefault(d => MatchesLookup(d, idOrCallNumber))
            ?? _allDocs.FirstOrDefault(d => MatchesLookup(d, idOrCallNumber));
        if (match is null) return;

        if (!_visibleDocs.Any(d => string.Equals(d.Id, match.Id, StringComparison.OrdinalIgnoreCase)))
        {
            _platformFilter = "all";
            _shelfFilter = "all";
            _searchQuery = "";
            _updatingUi = true;
            SearchBox.Text = "";
            _updatingUi = false;
            SyncPlatformCombo();
            SyncShelfCombo();
            _selectedDocId = match.Id;
            ApplyFiltersAndRender(preserveSelection: true);
            return;
        }

        _selectedDocId = match.Id;
        UpdateListSelectionVisuals();
        RenderDetail();
    }

    private static bool MatchesLookup(GddsDocument doc, string query)
        => string.Equals(doc.Id, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(doc.CallNumber, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileNameWithoutExtension(doc.FileName), query, StringComparison.OrdinalIgnoreCase);

    private GddsDocument? GetSelectedDocument()
        => _visibleDocs.FirstOrDefault(d => string.Equals(d.Id, _selectedDocId, StringComparison.OrdinalIgnoreCase));

    private void ApplyFiltersAndRender(bool preserveSelection)
    {
        string prevId = preserveSelection ? (_selectedDocId ?? "") : "";
        string q = (_searchQuery ?? "").Trim();

        _visibleDocs = _allDocs
            .Where(d => GddsService.MatchesPlatform(d, _platformFilter))
            .Where(d => string.IsNullOrWhiteSpace(_shelfFilter)
                || string.Equals(_shelfFilter, "all", StringComparison.OrdinalIgnoreCase)
                || string.Equals(d.ShelfBand, _shelfFilter, StringComparison.OrdinalIgnoreCase))
            .Where(d => string.IsNullOrWhiteSpace(q)
                || d.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || d.CallNumber.Contains(q, StringComparison.OrdinalIgnoreCase)
                || d.Summary.Contains(q, StringComparison.OrdinalIgnoreCase)
                || d.PlatformLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                || d.ShelfLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                || d.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase)
                || d.RawMarkdown.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (!string.IsNullOrWhiteSpace(prevId) && _visibleDocs.Any(d => string.Equals(d.Id, prevId, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedDocId = prevId;
        }
        else
        {
            _selectedDocId = _visibleDocs.FirstOrDefault()?.Id;
        }

        CountStatusText.Text = _visibleDocs.Count == _allDocs.Count
            ? $"{_allDocs.Count} books"
            : $"{_visibleDocs.Count} of {_allDocs.Count}";

        RenderList();
        RenderDetail();
    }

    private void SyncPlatformCombo()
    {
        bool prev = _updatingUi;
        _updatingUi = true;
        int idx = PlatformChoices.FindIndex(c => string.Equals(c.Value, _platformFilter, StringComparison.OrdinalIgnoreCase));
        PlatformFilterCombo.SelectedIndex = idx >= 0 ? idx : 0;
        _updatingUi = prev;
    }

    private void SyncShelfCombo()
    {
        bool prev = _updatingUi;
        _updatingUi = true;
        int idx = ShelfChoices.FindIndex(c => string.Equals(c.Value, _shelfFilter, StringComparison.OrdinalIgnoreCase));
        ShelfFilterCombo.SelectedIndex = idx >= 0 ? idx : 0;
        _updatingUi = prev;
    }

    private void RenderList()
    {
        BookListPanel.Children.Clear();
        _renderedCards.Clear();

        if (_visibleDocs.Count == 0)
        {
            BookListPanel.Children.Add(new TextBlock
            {
                Text = _allDocs.Count == 0
                    ? "No GDDS markdown files found under agent_docs/."
                    : "No books match this filter.",
                FontSize = 12,
                Foreground = ParseBrush("#64748B"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4)
            });
            return;
        }

        foreach (GddsDocument doc in _visibleDocs)
        {
            bool selected = string.Equals(doc.Id, _selectedDocId, StringComparison.OrdinalIgnoreCase);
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

            var badgeRow = new WrapPanel { Orientation = Orientation.Horizontal };
            badgeRow.Children.Add(MakePill(doc.CallNumber, "#082F49", "#0EA5E9", "#7DD3FC", mono: true));
            (string cBg, string cBorder, string cFg) = GetPlatformColors(doc.PlatformId);
            badgeRow.Children.Add(MakePill(doc.PlatformLabel, cBg, cBorder, cFg));
            badgeRow.Children.Add(MakePill(doc.ShelfBand, "#161924", "#272A35", "#94A3B8", mono: true));
            stack.Children.Add(badgeRow);

            var titleText = new TextBlock
            {
                Text = doc.Title,
                FontSize = 12.5,
                FontWeight = FontWeight.Bold,
                Foreground = selected ? SelectedTitleFg : IdleTitleFg,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            stack.Children.Add(titleText);

            if (!string.IsNullOrWhiteSpace(doc.Summary))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = doc.Summary,
                    FontSize = 11,
                    Foreground = ParseBrush("#94A3B8"),
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }

            surface.Child = stack;

            string docId = doc.Id;
            surface.PointerEntered += (_, _) =>
            {
                if (!string.Equals(_selectedDocId, docId, StringComparison.OrdinalIgnoreCase))
                {
                    surface.BorderBrush = HoverCardBorder;
                }
            };
            surface.PointerExited += (_, _) =>
            {
                if (!string.Equals(_selectedDocId, docId, StringComparison.OrdinalIgnoreCase))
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
                if (string.Equals(_selectedDocId, docId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _selectedDocId = docId;
                UpdateListSelectionVisuals();
                RenderDetail();
            };

            _renderedCards.Add((docId, surface, titleText));
            BookListPanel.Children.Add(surface);
        }
    }

    private void UpdateListSelectionVisuals()
    {
        foreach (var (id, surface, titleText) in _renderedCards)
        {
            bool selected = string.Equals(id, _selectedDocId, StringComparison.OrdinalIgnoreCase);
            surface.Background = selected ? SelectedCardBg : IdleCardBg;
            surface.BorderBrush = selected ? SelectedCardBorder : IdleCardBorder;
            titleText.Foreground = selected ? SelectedTitleFg : IdleTitleFg;
        }
    }

    private void RenderDetail()
    {
        GddsDocument? doc = GetSelectedDocument();
        if (doc is null)
        {
            EmptyDetailText.IsVisible = true;
            ReaderScrollViewer.IsVisible = false;
            return;
        }

        EmptyDetailText.IsVisible = false;
        ReaderScrollViewer.IsVisible = true;
        ReaderScrollViewer.Offset = new Vector(0, 0);

        DetailTitleText.Text = doc.Title;
        DetailCallText.Text = doc.CallNumber;
        (string pBg, string pBorder, string pFg) = GetPlatformColors(doc.PlatformId);
        DetailPlatformBadge.Background = ParseBrush(pBg);
        DetailPlatformBadge.BorderBrush = ParseBrush(pBorder);
        DetailPlatformText.Foreground = ParseBrush(pFg);
        DetailPlatformText.Text = doc.PlatformLabel;
        DetailShelfText.Text = doc.ShelfLabel;
        DetailPathText.Text = doc.RelativePath;

        string q = (_searchQuery ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(q))
        {
            int hits = CountSubstringHits(doc.RawMarkdown, q);
            MatchCountBadge.IsVisible = true;
            MatchCountText.Text = hits == 1 ? "1 match in text" : $"{hits} matches in text";
        }
        else
        {
            MatchCountBadge.IsVisible = false;
        }

        RenderMarkdownBody(doc.RawMarkdown);
    }

    private void RenderMarkdownBody(string rawMarkdown)
    {
        DocumentBodyPanel.Children.Clear();
        if (string.IsNullOrWhiteSpace(rawMarkdown))
        {
            return;
        }

        string[] lines = rawMarkdown.Replace("\r\n", "\n").Split('\n');
        bool skippedTopHeading = false;
        int i = 0;

        while (i < lines.Length)
        {
            string raw = lines[i];
            string trimmed = raw.Trim();

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                i++;
                continue;
            }

            // Skip top H1 heading because DetailTitleText already shows it
            if (!skippedTopHeading && trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                skippedTopHeading = true;
                i++;
                continue;
            }

            if (trimmed == "---" || trimmed == "***")
            {
                DocumentBodyPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = ParseBrush("#252834"),
                    Margin = new Thickness(0, 6)
                });
                i++;
                continue;
            }

            // Fenced code block
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                var codeLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    codeLines.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++;

                DocumentBodyPanel.Children.Add(new Border
                {
                    Background = ParseBrush("#0B0E14"),
                    BorderBrush = ParseBrush("#252834"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 10),
                    Margin = new Thickness(0, 2, 0, 4),
                    Child = new SelectableTextBlock
                    {
                        Text = string.Join("\n", codeLines),
                        FontFamily = MonoFont,
                        FontSize = 12,
                        LineHeight = 18,
                        Foreground = ParseBrush("#E2E8F0"),
                        SelectionBrush = TextSelectionBrush,
                        TextWrapping = TextWrapping.Wrap
                    }
                });
                continue;
            }

            // Headings
            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                DocumentBodyPanel.Children.Add(new SelectableTextBlock
                {
                    Text = CleanMarkdownText(trimmed[3..]),
                    FontSize = 15,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush("#38BDF8"),
                    SelectionBrush = TextSelectionBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 10, 0, 2)
                });
                i++;
                continue;
            }
            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                DocumentBodyPanel.Children.Add(new SelectableTextBlock
                {
                    Text = CleanMarkdownText(trimmed[4..]),
                    FontSize = 13.5,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush("#F8FAFC"),
                    SelectionBrush = TextSelectionBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 1)
                });
                i++;
                continue;
            }
            if (trimmed.StartsWith("#### ", StringComparison.Ordinal))
            {
                DocumentBodyPanel.Children.Add(new SelectableTextBlock
                {
                    Text = CleanMarkdownText(trimmed[5..]),
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ParseBrush("#CBD5E1"),
                    SelectionBrush = TextSelectionBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0)
                });
                i++;
                continue;
            }

            // Blockquote
            if (trimmed.StartsWith('>'))
            {
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].Trim().StartsWith('>'))
                {
                    string ql = lines[i].Trim().TrimStart('>').Trim();
                    if (!string.IsNullOrWhiteSpace(ql))
                    {
                        quoteLines.Add(ql);
                    }
                    i++;
                }

                var quoteStack = new StackPanel { Spacing = 4 };
                foreach (string ql in quoteLines)
                {
                    var tb = new SelectableTextBlock
                    {
                        FontSize = 12.5,
                        LineHeight = 19,
                        Foreground = ParseBrush("#CBD5E1"),
                        SelectionBrush = TextSelectionBrush,
                        TextWrapping = TextWrapping.Wrap
                    };
                    AppendFormattedInlines(tb, ql);
                    quoteStack.Children.Add(tb);
                }

                DocumentBodyPanel.Children.Add(new Border
                {
                    Background = ParseBrush("#0D1522"),
                    BorderBrush = ParseBrush("#0EA5E9"),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    CornerRadius = new CornerRadius(0, 6, 6, 0),
                    Padding = new Thickness(12, 8),
                    Margin = new Thickness(0, 2),
                    Child = quoteStack
                });
                continue;
            }

            // Markdown table
            if (trimmed.StartsWith('|') && i + 1 < lines.Length && IsTableSeparatorRow(lines[i + 1].Trim()))
            {
                var tableRows = new List<List<string>>();
                tableRows.Add(SplitTableCells(trimmed));
                i += 2; // skip header & separator row
                while (i < lines.Length && lines[i].Trim().StartsWith('|'))
                {
                    tableRows.Add(SplitTableCells(lines[i].Trim()));
                    i++;
                }
                DocumentBodyPanel.Children.Add(BuildTableControl(tableRows));
                continue;
            }

            // Bullet or numbered list
            if (IsListLine(trimmed))
            {
                var listStack = new StackPanel { Spacing = 5, Margin = new Thickness(0, 2) };
                while (i < lines.Length && IsListLine(lines[i].Trim()))
                {
                    string itemTrimmed = lines[i].Trim();
                    string marker = "•";
                    string content = itemTrimmed;
                    if (itemTrimmed.StartsWith("- ", StringComparison.Ordinal) || itemTrimmed.StartsWith("* ", StringComparison.Ordinal))
                    {
                        content = itemTrimmed[2..].Trim();
                    }
                    else
                    {
                        int dot = itemTrimmed.IndexOf(". ", StringComparison.Ordinal);
                        if (dot > 0 && dot <= 3)
                        {
                            marker = itemTrimmed[..(dot + 1)];
                            content = itemTrimmed[(dot + 2)..].Trim();
                        }
                    }

                    var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                    var markerTb = new TextBlock
                    {
                        Text = marker,
                        FontSize = 13,
                        FontWeight = FontWeight.Bold,
                        Foreground = ParseBrush("#38BDF8"),
                        Margin = new Thickness(2, 0, 9, 0),
                        VerticalAlignment = VerticalAlignment.Top
                    };
                    Grid.SetColumn(markerTb, 0);

                    var itemTb = new SelectableTextBlock
                    {
                        FontSize = 12.5,
                        LineHeight = 19,
                        Foreground = ParseBrush("#CBD5E1"),
                        SelectionBrush = TextSelectionBrush,
                        TextWrapping = TextWrapping.Wrap
                    };
                    AppendFormattedInlines(itemTb, content);
                    Grid.SetColumn(itemTb, 1);

                    rowGrid.Children.Add(markerTb);
                    rowGrid.Children.Add(itemTb);
                    listStack.Children.Add(rowGrid);
                    i++;
                }
                DocumentBodyPanel.Children.Add(listStack);
                continue;
            }

            // Paragraph
            var paraLines = new List<string>();
            while (i < lines.Length)
            {
                string t = lines[i].Trim();
                if (string.IsNullOrWhiteSpace(t)
                    || t.StartsWith('#')
                    || t.StartsWith('>')
                    || t.StartsWith("```", StringComparison.Ordinal)
                    || t.StartsWith('|')
                    || t == "---"
                    || t == "***"
                    || IsListLine(t))
                {
                    break;
                }
                paraLines.Add(t);
                i++;
            }

            if (paraLines.Count > 0)
            {
                var paraTb = new SelectableTextBlock
                {
                    FontSize = 12.8,
                    LineHeight = 20,
                    Foreground = ParseBrush("#CBD5E1"),
                    SelectionBrush = TextSelectionBrush,
                    TextWrapping = TextWrapping.Wrap
                };
                AppendFormattedInlines(paraTb, string.Join(" ", paraLines));
                DocumentBodyPanel.Children.Add(paraTb);
            }
            else
            {
                i++;
            }
        }
    }

    private Border BuildTableControl(List<List<string>> rows)
    {
        int colCount = Math.Max(1, rows.Max(r => r.Count));
        ColumnDefinitions MakeColDefs()
        {
            var colDefs = new ColumnDefinitions();
            for (int c = 0; c < colCount; c++)
            {
                double weight = c == 0 && colCount >= 3 ? 1.1 : (c == 1 && colCount >= 3 ? 1.5 : 1.0);
                colDefs.Add(new ColumnDefinition(weight, GridUnitType.Star));
            }
            return colDefs;
        }

        var stack = new StackPanel { Spacing = 0 };
        for (int r = 0; r < rows.Count; r++)
        {
            bool isHeader = r == 0;
            var rowGrid = new Grid { ColumnDefinitions = MakeColDefs() };
            List<string> cells = rows[r];
            for (int c = 0; c < colCount; c++)
            {
                string cellText = c < cells.Count ? cells[c] : "";
                var tb = new SelectableTextBlock
                {
                    FontSize = isHeader ? 11.5 : 12,
                    FontWeight = isHeader ? FontWeight.Bold : FontWeight.Normal,
                    LineHeight = 17,
                    Foreground = ParseBrush(isHeader ? "#38BDF8" : "#CBD5E1"),
                    SelectionBrush = TextSelectionBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(8, 6)
                };
                AppendFormattedInlines(tb, cellText);
                Grid.SetColumn(tb, c);
                rowGrid.Children.Add(tb);
            }

            stack.Children.Add(new Border
            {
                Background = ParseBrush(isHeader ? "#161B26" : (r % 2 == 0 ? "#0F131C" : "#0B0E14")),
                BorderBrush = ParseBrush("#252834"),
                BorderThickness = isHeader ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 0, 1),
                Child = rowGrid
            });
        }

        return new Border
        {
            BorderBrush = ParseBrush("#252834"),
            BorderThickness = new Thickness(1, 1, 1, 0),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Margin = new Thickness(0, 4, 0, 6),
            Child = stack
        };
    }

    private static bool IsTableSeparatorRow(string line)
    {
        if (!line.StartsWith('|')) return false;
        List<string> cells = SplitTableCells(line);
        return cells.Count > 0 && cells.All(c => TableSeparatorCellRegex.IsMatch(c.Trim()));
    }

    private static List<string> SplitTableCells(string row)
    {
        string trimmed = row.Trim().Trim('|');
        return trimmed.Split('|').Select(c => c.Trim()).ToList();
    }

    private static bool IsListLine(string trimmed)
    {
        if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
        {
            return true;
        }
        int dot = trimmed.IndexOf(". ", StringComparison.Ordinal);
        return dot > 0 && dot <= 3 && trimmed[..dot].All(char.IsDigit);
    }

    private static string CleanMarkdownText(string raw)
        => InlineLinkRegex.Replace((raw ?? "").Trim(), "$1").Replace("**", "").Replace("`", "");

    private static void AppendFormattedInlines(TextBlock target, string raw)
    {
        string text = InlineLinkRegex.Replace(raw ?? "", "$1");
        if (string.IsNullOrEmpty(text)) return;

        target.Inlines ??= new InlineCollection();
        int idx = 0;
        while (idx < text.Length)
        {
            int nextBold = text.IndexOf("**", idx, StringComparison.Ordinal);
            int nextCode = text.IndexOf('`', idx);
            int next = -1;
            bool isBold = false;
            if (nextBold >= 0 && (nextCode < 0 || nextBold < nextCode))
            {
                next = nextBold;
                isBold = true;
            }
            else if (nextCode >= 0)
            {
                next = nextCode;
            }

            if (next < 0)
            {
                target.Inlines.Add(new Run(text[idx..]));
                break;
            }

            if (next > idx)
            {
                target.Inlines.Add(new Run(text[idx..next]));
            }

            if (isBold)
            {
                int end = text.IndexOf("**", next + 2, StringComparison.Ordinal);
                if (end > next + 2)
                {
                    target.Inlines.Add(new Run(text[(next + 2)..end].Replace("`", ""))
                    {
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ParseBrush("#F8FAFC")
                    });
                    idx = end + 2;
                }
                else
                {
                    target.Inlines.Add(new Run("**"));
                    idx = next + 2;
                }
            }
            else
            {
                int end = text.IndexOf('`', next + 1);
                if (end > next + 1)
                {
                    target.Inlines.Add(new Run(text[(next + 1)..end])
                    {
                        FontFamily = MonoFont,
                        Foreground = ParseBrush("#7DD3FC")
                    });
                    idx = end + 1;
                }
                else
                {
                    target.Inlines.Add(new Run("`"));
                    idx = next + 1;
                }
            }
        }
    }

    private static int CountSubstringHits(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle)) return 0;
        int count = 0;
        int pos = 0;
        while ((pos = haystack.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            pos += needle.Length;
        }
        return count;
    }

    private void OnPlatformFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (PlatformFilterCombo.SelectedItem is FilterOption opt)
        {
            SelectPlatformFilter(opt.Value);
        }
    }

    private void OnShelfFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (ShelfFilterCombo.SelectedItem is FilterOption opt)
        {
            SelectShelfFilter(opt.Value);
        }
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_updatingUi) return;
        _searchQuery = SearchBox.Text ?? "";
        ApplyFiltersAndRender(preserveSelection: true);
    }

    private async void OnCopyPathClicked(object? sender, RoutedEventArgs e)
    {
        GddsDocument? doc = GetSelectedDocument();
        if (doc is null || string.IsNullOrWhiteSpace(doc.FilePath)) return;
        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is not null)
            {
                await top.Clipboard.SetTextAsync(doc.FilePath);
                ShowToast("Path copied ✓");
            }
        }
        catch { }
    }

    private void OnOpenFileClicked(object? sender, RoutedEventArgs e)
    {
        GddsDocument? doc = GetSelectedDocument();
        if (doc is null || string.IsNullOrWhiteSpace(doc.FilePath) || !File.Exists(doc.FilePath)) return;
        PlatformShell.OpenFile(doc.FilePath);
    }

    private void ShowToast(string message)
    {
        StatusToastText.Text = message;
        StatusToastText.IsVisible = !string.IsNullOrWhiteSpace(message);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static Border MakePill(string text, string bgHex, string borderHex, string fgHex, bool mono = false) => new()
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
            FontFamily = mono ? MonoFont : FontFamily.Default,
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush(fgHex)
        }
    };

    private static (string BgHex, string BorderHex, string FgHex) GetPlatformColors(string platformId) =>
        (platformId ?? "").Trim().ToLowerInvariant() switch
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

    private static IBrush ParseBrush(string hex)
        => Brush.Parse(hex);
}
