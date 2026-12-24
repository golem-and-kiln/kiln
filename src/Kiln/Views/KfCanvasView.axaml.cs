using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DecompObserver.Models;
using DecompObserver.Services;

namespace DecompObserver.Views;

public interface ICanvasHost
{
    KfCanvasView CanvasView { get; }
}

public partial class KfCanvasView : UserControl
{
    private static readonly IBrush CardBg = new SolidColorBrush(Color.Parse("#161821"));
    private static readonly IBrush CardBorder = new SolidColorBrush(Color.Parse("#252834"));
    private static readonly IBrush TrackBg = new SolidColorBrush(Color.Parse("#252834"));
    private static readonly IBrush TextPrimary = new SolidColorBrush(Color.Parse("#F8FAFC"));
    private static readonly IBrush TextSecondary = new SolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly IBrush TextMuted = new SolidColorBrush(Color.Parse("#64748B"));

    private static readonly IBrush PillCleanBg = new SolidColorBrush(Color.Parse("#064E3B"));
    private static readonly IBrush PillCleanBorder = new SolidColorBrush(Color.Parse("#059669"));
    private static readonly IBrush PillCleanFg = new SolidColorBrush(Color.Parse("#6EE7B7"));

    private static readonly IBrush PillDebtBg = new SolidColorBrush(Color.Parse("#271A0C"));
    private static readonly IBrush PillDebtBorder = new SolidColorBrush(Color.Parse("#B45309"));
    private static readonly IBrush PillDebtFg = new SolidColorBrush(Color.Parse("#FCD34D"));

    private static readonly IBrush FilterActiveBg = new SolidColorBrush(Color.Parse("#1D4ED8"));
    private static readonly IBrush FilterIdleBg = new SolidColorBrush(Color.Parse("#151E2B"));

    private GameCanvasSnapshot? _currentSnapshot;
    private string _lastQuarantineHeadline = "";
    private List<UnitRow> _allUnits = [];
    private string _categoryFilter = "all";
    private string _searchText = "";
    private string? _boundGameTitle;
    private bool _suppressSearchEvent;
    private int? _userSelectedStepIndex;
    private int _activeStepIndex;
    private string? _lastStepsSignature;
    private string? _lastDetailSignature;

    public event Action<GameCanvasSnapshot>? GeneratePromptRequested;
    public event Action<GameCanvasSnapshot>? OpenDecompRequested;
    public event Action<string>? ActionFeedbackRequested;

    public int ActiveStepIndex => _activeStepIndex;
    public bool IsUnitsTableVisible => UnitsSectionGrid.IsVisible;
    public bool IsPortCapsVisible => PortCapsPanel.IsVisible;
    public bool IsQuarantineBreakdownVisible => QuarantineBreakdownSection.IsVisible;
    public string QuarantineBreakdownHeadline => _lastQuarantineHeadline;
    public string ActiveDetailKind
    {
        get
        {
            if (_currentSnapshot is null || _currentSnapshot.PipelineSteps.Count == 0)
            {
                return "";
            }
            int idx = Math.Clamp(_activeStepIndex, 0, _currentSnapshot.PipelineSteps.Count - 1);
            return _currentSnapshot.PipelineSteps[idx].DetailKind;
        }
    }

    public KfCanvasView()
    {
        InitializeComponent();
        UpdateFilterButtonVisuals();
    }

    public void ShowActionFeedback(string message)
        => ActionFeedbackRequested?.Invoke(message);

    public void Bind(GameCanvasSnapshot snapshot)
    {
        _currentSnapshot = snapshot;

        if (!string.Equals(_boundGameTitle, snapshot.Title, StringComparison.Ordinal))
        {
            _boundGameTitle = snapshot.Title;
            _categoryFilter = "all";
            _searchText = "";
            _suppressSearchEvent = true;
            try
            {
                SearchBox.Text = "";
            }
            finally
            {
                _suppressSearchEvent = false;
            }
            UpdateFilterButtonVisuals();
        }

        _allUnits = snapshot.Units;

        if (snapshot.PipelineSteps.Count > 0)
        {
            if (_userSelectedStepIndex.HasValue)
            {
                _activeStepIndex = Math.Clamp(_userSelectedStepIndex.Value, 0, snapshot.PipelineSteps.Count - 1);
            }
            else
            {
                int firstIncomplete = snapshot.PipelineSteps.FindIndex(s => s.Percent < 100.0);
                _activeStepIndex = firstIncomplete >= 0 ? firstIncomplete : snapshot.PipelineSteps.Count - 1;
            }
        }
        else
        {
            _activeStepIndex = 0;
        }

        string stepsSig = BuildStepsSignature(snapshot.PipelineSteps, _activeStepIndex);
        if (!string.Equals(stepsSig, _lastStepsSignature, StringComparison.Ordinal))
        {
            _lastStepsSignature = stepsSig;
            RenderPipelineSteps(snapshot.PipelineSteps);
        }

        string detailSig = BuildDetailSignature(snapshot, _activeStepIndex);
        if (!string.Equals(detailSig, _lastDetailSignature, StringComparison.Ordinal))
        {
            _lastDetailSignature = detailSig;
            RenderActiveStepDetail();
        }
    }

    public void SelectStep(int index, bool userInitiated = true)
    {
        if (_currentSnapshot is null || _currentSnapshot.PipelineSteps.Count == 0)
        {
            return;
        }

        int clamped = Math.Clamp(index, 0, _currentSnapshot.PipelineSteps.Count - 1);
        _activeStepIndex = clamped;
        if (userInitiated)
        {
            _userSelectedStepIndex = clamped;
        }

        _lastStepsSignature = BuildStepsSignature(_currentSnapshot.PipelineSteps, _activeStepIndex);
        RenderPipelineSteps(_currentSnapshot.PipelineSteps);

        _lastDetailSignature = BuildDetailSignature(_currentSnapshot, _activeStepIndex);
        RenderActiveStepDetail();
    }

    private static string BuildStepsSignature(List<PipelineStep> steps, int activeStepIndex)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append(activeStepIndex);
        foreach (PipelineStep s in steps)
        {
            sb.Append('|').Append(s.StepNumber).Append(':').Append(s.Label)
              .Append(':').Append(s.Value).Append(':').Append(s.Detail)
              .Append(':').Append(s.Percent.ToString("0.###")).Append(':').Append(s.AccentHex);
        }
        return sb.ToString();
    }

    private static string BuildDetailSignature(GameCanvasSnapshot snap, int activeStepIndex)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append(snap.PlatformId).Append('|').Append(snap.Title).Append('|')
          .Append(snap.DataSourceNote).Append('|').Append(activeStepIndex).Append('|')
          .Append(snap.Units.Count).Append('|').Append(snap.DebtPills.Count).Append('|')
          .Append(snap.PortReport?.WiredCount ?? -1).Append('|')
          .Append(snap.Appraisal?.SdkCodeBytes ?? 0).Append('|')
          .Append(snap.Appraisal?.SdkFunctions ?? 0).Append('|')
          .Append(snap.DecompDir);
        if (snap.PipelineSteps.Count > 0)
        {
            PipelineStep st = snap.PipelineSteps[Math.Clamp(activeStepIndex, 0, snap.PipelineSteps.Count - 1)];
            sb.Append('|').Append(st.StepNumber).Append(':').Append(st.Value)
              .Append(':').Append(st.Detail).Append(':').Append(st.SummaryHeadline)
              .Append(':').Append(st.Metrics.Count);
        }
        return sb.ToString();
    }

    private void RenderPipelineSteps(List<PipelineStep> steps)
    {
        PipelineStepsGrid.Children.Clear();
        PipelineStepsGrid.ColumnDefinitions.Clear();

        if (steps.Count == 0)
        {
            PipelineStepsGrid.IsVisible = false;
            return;
        }
        PipelineStepsGrid.IsVisible = true;

        var tileBg = new SolidColorBrush(Color.Parse("#141720"));
        var selectedTileBg = new SolidColorBrush(Color.Parse("#1A1F2D"));
        var doneBorder = ParseBrush("#065F46", "#252834");
        var activeBorder = ParseBrush("#274060", "#252834");
        var doneChevron = ParseBrush("#10B981", "#334155");
        var activeChevron = ParseBrush("#38BDF8", "#334155");
        var idleChevron = ParseBrush("#3F4454", "#3F4454");

        for (int i = 0; i < steps.Count; i++)
        {
            PipelineStepsGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            if (i < steps.Count - 1)
            {
                PipelineStepsGrid.ColumnDefinitions.Add(new ColumnDefinition(14, GridUnitType.Pixel));
            }
        }

        for (int i = 0; i < steps.Count; i++)
        {
            PipelineStep s = steps[i];
            int stepIndex = i;
            bool isSelected = i == _activeStepIndex;
            IBrush accent = ParseBrush(s.AccentHex, "#64748B");
            IBrush selectedBorderBrush = s.Percent >= 100.0
                ? ParseBrush("#10B981", "#3B82F6")
                : ParseBrush("#38BDF8", "#3B82F6");
            int colIdx = i * 2;

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), MinWidth = 0 };
            var lblTb = new TextBlock
            {
                Text = $"{s.StepNumber} · {s.Label.ToUpperInvariant()}",
                FontSize = 8.5,
                FontWeight = FontWeight.Bold,
                Foreground = isSelected ? TextPrimary : TextMuted,
                LetterSpacing = 0.15,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var valTb = new TextBlock
            {
                Text = s.Value,
                FontSize = 11.5,
                FontWeight = FontWeight.Bold,
                Foreground = s.Percent > 0 ? accent : TextSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0)
            };
            Grid.SetColumn(lblTb, 0);
            Grid.SetColumn(valTb, 1);
            header.Children.Add(lblTb);
            header.Children.Add(valTb);

            var stack = new StackPanel { Spacing = 0, MinWidth = 0 };
            stack.Children.Add(header);
            stack.Children.Add(BuildBar(s.Percent, accent, 3, new Thickness(0, 4, 0, 3)));
            stack.Children.Add(new TextBlock
            {
                Text = s.Detail,
                FontSize = 9.5,
                Foreground = isSelected ? ParseBrush("#CBD5E1", "#94A3B8") : TextSecondary,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var contentGrid = new Grid { RowDefinitions = new RowDefinitions("2,*"), MinWidth = 0 };
            var topAccentBar = new Border
            {
                Height = 2,
                Background = isSelected ? selectedBorderBrush : Brushes.Transparent
            };
            var bodyPad = new Border
            {
                Padding = new Thickness(8, 5, 8, 6),
                Child = stack
            };
            Grid.SetRow(topAccentBar, 0);
            Grid.SetRow(bodyPad, 1);
            contentGrid.Children.Add(topAccentBar);
            contentGrid.Children.Add(bodyPad);

            var border = new Border
            {
                Background = isSelected ? selectedTileBg : tileBg,
                BorderBrush = isSelected
                    ? selectedBorderBrush
                    : (s.Percent >= 100.0 ? doneBorder : (s.Percent > 0 ? activeBorder : CardBorder)),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(0),
                ClipToBounds = true,
                UseLayoutRounding = true,
                MinWidth = 0,
                Child = contentGrid
            };

            var btn = new Button
            {
                Classes = { "stepCardBtn" },
                MinWidth = 0,
                Content = border
            };
            ToolTip.SetTip(btn, $"{s.StepNumber} · {s.Label}: {s.Value}\n{s.Detail}\nClick to inspect stage details");
            btn.Click += (_, _) => SelectStep(stepIndex, userInitiated: true);
            Grid.SetColumn(btn, colIdx);
            PipelineStepsGrid.Children.Add(btn);

            if (i < steps.Count - 1)
            {
                var chevron = new TextBlock
                {
                    Text = "›",
                    FontSize = 14,
                    FontWeight = FontWeight.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = s.Percent >= 100.0 ? doneChevron : (s.Percent > 0 ? activeChevron : idleChevron)
                };
                Grid.SetColumn(chevron, colIdx + 1);
                PipelineStepsGrid.Children.Add(chevron);
            }
        }
    }

    private void RenderActiveStepDetail()
    {
        StepTopMetricsGrid.Children.Clear();
        StepMetricsBodyPanel.Children.Clear();
        PortCapsRowsPanel.Children.Clear();
        DebtPillsWrap.Children.Clear();
        QuarantineBreakdownContent.Children.Clear();
        _lastQuarantineHeadline = "";

        StepTopHost.IsVisible = false;
        QuarantineBreakdownSection.IsVisible = false;
        DebtPillsSection.IsVisible = false;
        StepMetricsScrollViewer.IsVisible = false;
        PortCapsPanel.IsVisible = false;
        UnitsSectionGrid.IsVisible = false;

        if (_currentSnapshot is null || _currentSnapshot.PipelineSteps.Count == 0)
        {
            StepDetailContainer.IsVisible = false;
            return;
        }
        StepDetailContainer.IsVisible = true;

        int idx = Math.Clamp(_activeStepIndex, 0, _currentSnapshot.PipelineSteps.Count - 1);
        PipelineStep step = _currentSnapshot.PipelineSteps[idx];
        IBrush accent = ParseBrush(step.AccentHex, "#38BDF8");

        StepDetailBadgeText.Text = $"STAGE {step.StepNumber}";
        StepDetailBadge.Background = step.Percent >= 100.0
            ? ParseBrush("#064E3B", "#1E3A5F")
            : (step.Percent > 0 ? ParseBrush("#163253", "#1E3A5F") : ParseBrush("#1E293B", "#1E293B"));
        StepDetailBadgeText.Foreground = step.Percent >= 100.0 ? PillCleanFg : TextPrimary;
        StepDetailTitle.Text = step.Label;
        StepDetailValue.Text = step.Value;
        StepDetailValue.Foreground = step.Percent > 0 ? accent : TextSecondary;
        StepDetailSourceNote.Text = _currentSnapshot.DataSourceNote;

        if (!string.IsNullOrWhiteSpace(step.SummaryNote))
        {
            StepDetailNoteBanner.IsVisible = true;
            StepDetailNoteText.Text = step.SummaryNote;
        }
        else
        {
            StepDetailNoteBanner.IsVisible = false;
            StepDetailNoteText.Text = "";
        }

        string kind = step.DetailKind;
        if (kind == "intake" || kind == "publish")
        {
            StepMetricsScrollViewer.IsVisible = true;
            RenderStepMetricCardsGrid(StepMetricsBodyPanel, step.Metrics, columns: kind == "publish" ? 3 : 2, compact: false);
            if (kind == "intake")
            {
                MaybeAddIntakeQuarantineJumpCallout(_currentSnapshot);
            }
            return;
        }

        if (kind == "types")
        {
            StepMetricsScrollViewer.IsVisible = true;
            RenderTypesBody(step);
            return;
        }

        if (kind == "port")
        {
            PortBoilerplateReport? port = _currentSnapshot.PortReport;
            if (port is not null && port.Capabilities.Count > 0)
            {
                if (step.Metrics.Count > 0)
                {
                    StepTopHost.IsVisible = true;
                    PopulateMetricUniformGrid(StepTopMetricsGrid, step.Metrics, compact: true);
                }
                PortCapsPanel.IsVisible = true;
                RenderPortCapabilities(port);
                return;
            }

            if (port is null && _currentSnapshot.PlatformId == PlatformIds.Pc && _currentSnapshot.Units.Count > 0)
            {
                if (step.Metrics.Count > 0)
                {
                    StepTopHost.IsVisible = true;
                    PopulateMetricUniformGrid(StepTopMetricsGrid, step.Metrics, compact: true);
                }
                UnitsSectionGrid.IsVisible = true;
                ApplyUnitFilter();
                return;
            }

            StepMetricsScrollViewer.IsVisible = true;
            RenderStepMetricCardsGrid(StepMetricsBodyPanel, step.Metrics, columns: 3, compact: false);
            return;
        }

        // "symbols", "clean_c", "verify"
        bool showMetrics = step.Metrics.Count > 0;
        bool showQuarantine = kind == "symbols" && RenderQuarantineBreakdownCard(_currentSnapshot);
        bool showDebt = (kind == "clean_c" || kind == "verify") && _currentSnapshot.DebtPills.Count > 0;
        if (showMetrics || showQuarantine || showDebt)
        {
            StepTopHost.IsVisible = true;
            if (showMetrics)
            {
                StepTopMetricsGrid.IsVisible = true;
                PopulateMetricUniformGrid(StepTopMetricsGrid, step.Metrics, compact: true);
            }
            else
            {
                StepTopMetricsGrid.IsVisible = false;
            }

            if (showQuarantine)
            {
                QuarantineBreakdownSection.IsVisible = true;
            }

            if (showDebt)
            {
                DebtPillsSection.IsVisible = true;
                RenderDebtPills(_currentSnapshot.DebtPills);
            }
        }

        UnitsSectionGrid.IsVisible = true;
        ApplyUnitFilter();
    }

    private void RenderTypesBody(PipelineStep step)
    {
        var nonReadabilityMetrics = step.Metrics
            .Where(m => !m.Label.Contains("Struct", StringComparison.OrdinalIgnoreCase)
                     && !m.Label.Contains("Field", StringComparison.OrdinalIgnoreCase)
                     && !m.Label.Contains("Global", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (nonReadabilityMetrics.Count > 0)
        {
            RenderStepMetricCardsGrid(StepMetricsBodyPanel, nonReadabilityMetrics, columns: Math.Min(3, nonReadabilityMetrics.Count), compact: true);
        }

        List<ReadabilityRow> rows = _currentSnapshot?.ReadabilityRows ?? [];
        if (rows.Count > 0)
        {
            var covStack = new StackPanel { Spacing = 8 };
            covStack.Children.Add(new TextBlock
            {
                Text = "TYPE & READABILITY COVERAGE",
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = TextMuted,
                LetterSpacing = 0.5
            });

            foreach (ReadabilityRow r in rows)
            {
                var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                var lbl = new TextBlock
                {
                    Text = r.Label,
                    FontSize = 11.5,
                    Foreground = TextPrimary,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                var val = new TextBlock
                {
                    Text = string.IsNullOrEmpty(r.Detail) ? r.ValueLabel : $"{r.ValueLabel}  ({r.Detail})",
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = TextSecondary
                };
                Grid.SetColumn(lbl, 0);
                Grid.SetColumn(val, 1);
                top.Children.Add(lbl);
                top.Children.Add(val);

                var rowPanel = new StackPanel { Spacing = 3 };
                rowPanel.Children.Add(top);
                if (r.Percent.HasValue)
                {
                    rowPanel.Children.Add(BuildBar(r.Percent.Value, ParseBrush("#38BDF8", "#38BDF8"), 5, new Thickness(0)));
                }
                covStack.Children.Add(rowPanel);
            }

            StepMetricsBodyPanel.Children.Add(new Border
            {
                Background = ParseBrush("#0F1724", "#151E2B"),
                BorderBrush = ParseBrush("#1E2C42", "#223044"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10),
                Child = covStack
            });
        }
        else if (step.Metrics.Count > 0 && nonReadabilityMetrics.Count == 0)
        {
            RenderStepMetricCardsGrid(StepMetricsBodyPanel, step.Metrics, columns: Math.Min(3, step.Metrics.Count), compact: false);
        }
    }

    private void RenderPortCapabilities(PortBoilerplateReport port)
    {
        var rowLineBrush = ParseBrush("#192334", "#192334");
        var rowAltBg = ParseBrush("#101723", "#101723");
        var catBrush = ParseBrush("#93C5FD", "#93C5FD");

        for (int i = 0; i < port.Capabilities.Count; i++)
        {
            PortCapabilityItem cap = port.Capabilities[i];
            var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("90,220,90,*") };

            var tbCat = new TextBlock
            {
                Text = cap.Category,
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = catBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            var tbName = new TextBlock
            {
                Text = cap.Name,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            var statusPill = new Border
            {
                Background = cap.IsWired ? PillCleanBg : PillDebtBg,
                BorderBrush = cap.IsWired ? PillCleanBorder : PillDebtBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = cap.IsWired ? "Wired" : "Pending",
                    FontSize = 9.5,
                    FontWeight = FontWeight.Bold,
                    Foreground = cap.IsWired ? PillCleanFg : PillDebtFg
                }
            };
            var tbDetail = new TextBlock
            {
                Text = cap.IsWired ? cap.Detail : cap.NeedsWhat,
                FontSize = 10.5,
                Foreground = TextSecondary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };

            Grid.SetColumn(tbCat, 0);
            Grid.SetColumn(tbName, 1);
            Grid.SetColumn(statusPill, 2);
            Grid.SetColumn(tbDetail, 3);
            rowGrid.Children.Add(tbCat);
            rowGrid.Children.Add(tbName);
            rowGrid.Children.Add(statusPill);
            rowGrid.Children.Add(tbDetail);

            PortCapsRowsPanel.Children.Add(new Border
            {
                Background = i % 2 == 1 ? rowAltBg : Brushes.Transparent,
                BorderBrush = rowLineBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(6, 4.5),
                Child = rowGrid
            });
        }
    }

    private static void RenderStepMetricCardsGrid(Panel host, List<StepDetailMetric> metrics, int columns, bool compact)
    {
        if (metrics.Count == 0) return;
        int cols = Math.Max(1, Math.Min(columns, metrics.Count));
        int rows = (int)Math.Ceiling(metrics.Count / (double)cols);
        var grid = new UniformGrid
        {
            Columns = cols,
            Rows = rows
        };
        PopulateMetricUniformGrid(grid, metrics, compact);
        host.Children.Add(grid);
    }

    private static void PopulateMetricUniformGrid(UniformGrid grid, List<StepDetailMetric> metrics, bool compact)
    {
        grid.Children.Clear();
        int count = metrics.Count;
        if (count == 0) return;
        if (grid.Rows <= 1)
        {
            grid.Columns = Math.Clamp(count, 1, 4);
        }

        var cardBg = ParseBrush("#0F1724", "#151E2B");
        var cardBorder = ParseBrush("#1E2C42", "#223044");

        for (int i = 0; i < count; i++)
        {
            StepDetailMetric m = metrics[i];
            IBrush accent = ParseBrush(m.AccentHex, "#38BDF8");

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var lbl = new TextBlock
            {
                Text = m.Label.ToUpperInvariant(),
                FontSize = 9.5,
                FontWeight = FontWeight.Bold,
                Foreground = TextMuted,
                LetterSpacing = 0.4,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var val = new TextBlock
            {
                Text = m.Value,
                FontSize = compact ? 13 : 15,
                FontWeight = FontWeight.Bold,
                Foreground = accent,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(val, 1);
            header.Children.Add(lbl);
            header.Children.Add(val);

            var stack = new StackPanel { Spacing = compact ? 3 : 5 };
            stack.Children.Add(header);

            if (m.Percent.HasValue)
            {
                stack.Children.Add(BuildBar(m.Percent.Value, accent, compact ? 3.5 : 4.5, new Thickness(0, 1, 0, 1)));
            }

            if (!string.IsNullOrWhiteSpace(m.Detail))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = m.Detail,
                    FontSize = compact ? 10 : 10.5,
                    Foreground = TextSecondary,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }

            int col = grid.Columns > 0 ? i % grid.Columns : i;
            bool isLastCol = grid.Columns > 0 ? col == grid.Columns - 1 : i == count - 1;
            grid.Children.Add(new Border
            {
                Background = cardBg,
                BorderBrush = cardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = compact ? new Thickness(10, 7) : new Thickness(12, 9),
                Margin = new Thickness(col == 0 ? 0 : 4, 0, isLastCol ? 0 : 4, grid.Rows > 1 ? 8 : 0),
                Child = stack
            });
        }
    }

    private void RenderDebtPills(List<DebtPill> pills)
    {
        DebtPillsWrap.Children.Clear();
        int cleanCount = pills.Count(p => p.IsClean);
        DebtSummaryText.Text = pills.Count > 0 ? $"{cleanCount} / {pills.Count} clean" : "";
        DebtSummaryText.Foreground = pills.Count > 0 && cleanCount == pills.Count ? PillCleanFg : TextMuted;

        foreach (DebtPill p in pills.OrderBy(p => p.IsClean ? 1 : 0))
        {
            DebtPillsWrap.Children.Add(new Border
            {
                Background = p.IsClean ? PillCleanBg : PillDebtBg,
                BorderBrush = p.IsClean ? PillCleanBorder : PillDebtBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 2.5),
                Margin = new Thickness(0, 0, 6, 4),
                Child = new TextBlock
                {
                    Text = p.DisplayText,
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = p.IsClean ? PillCleanFg : PillDebtFg
                }
            });
        }
    }

    private void ApplyUnitFilter()
    {
        IEnumerable<UnitRow> q = _allUnits;
        if (_categoryFilter != "all")
        {
            q = q.Where(u => string.Equals(u.Category, _categoryFilter, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(_searchText))
        {
            string needle = _searchText.Trim();
            q = q.Where(u => u.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
                          || u.StatusLabel.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        List<UnitRow> filtered = q.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase).ToList();
        const int MaxVisibleRows = 80;
        List<UnitRow> shown = filtered.Take(MaxVisibleRows).ToList();

        UnitsRowsPanel.Children.Clear();
        var rowLineBrush = new SolidColorBrush(Color.Parse("#192334"));
        var rowAltBg = new SolidColorBrush(Color.Parse("#101723"));
        var monoFont = new FontFamily("Cascadia Mono, Consolas, monospace");
        var colName = new SolidColorBrush(Color.Parse("#E2E8F0"));
        var colSize = new SolidColorBrush(Color.Parse("#CBD5E1"));
        var colCode = new SolidColorBrush(Color.Parse("#93C5FD"));
        var colDone = new SolidColorBrush(Color.Parse("#6EE7B7"));
        var colAsm = new SolidColorBrush(Color.Parse("#94A3B8"));
        var colWarn = new SolidColorBrush(Color.Parse("#38BDF8"));

        for (int idx = 0; idx < shown.Count; idx++)
        {
            UnitRow u = shown[idx];
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,64,78,70,82,82,102") };

            var tbName = new TextBlock { Text = u.Name, FontSize = 11.5, FontFamily = monoFont, Foreground = colName, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var tbCat = new TextBlock { Text = u.Category, FontSize = 10.5, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center };
            var tbSize = new TextBlock { Text = u.SizeLabel, FontSize = 11, Foreground = colSize, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            var tbCode = new TextBlock { Text = u.CodeLabel, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = colCode, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            var tbFuncs = new TextBlock { Text = u.FuncsLabel, FontSize = 11, Foreground = colSize, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            var tbNamed = new TextBlock { Text = u.NamedLabel, FontSize = 11, Foreground = TextSecondary, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            bool isGoodStatus = u.IsComplete
                || u.StatusLabel.StartsWith("Semantic", StringComparison.OrdinalIgnoreCase)
                || u.StatusLabel.StartsWith("Oracle", StringComparison.OrdinalIgnoreCase)
                || u.StatusLabel.StartsWith("Quarantined", StringComparison.OrdinalIgnoreCase)
                || u.StatusLabel.StartsWith("Clean", StringComparison.OrdinalIgnoreCase)
                || u.StatusLabel.StartsWith("Ref", StringComparison.OrdinalIgnoreCase);
            bool isWarnStatus = u.StatusLabel.Contains("Lint", StringComparison.OrdinalIgnoreCase)
                || u.StatusLabel.Contains("Compile", StringComparison.OrdinalIgnoreCase)
                || u.StatusLabel.StartsWith("C99", StringComparison.OrdinalIgnoreCase);
            IBrush statusBrush = isGoodStatus ? colDone : (isWarnStatus ? colWarn : colAsm);
            var tbStatus = new TextBlock { Text = u.StatusLabel, FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = statusBrush, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };

            Grid.SetColumn(tbName, 0);
            Grid.SetColumn(tbCat, 1);
            Grid.SetColumn(tbSize, 2);
            Grid.SetColumn(tbCode, 3);
            Grid.SetColumn(tbFuncs, 4);
            Grid.SetColumn(tbNamed, 5);
            Grid.SetColumn(tbStatus, 6);
            grid.Children.Add(tbName);
            grid.Children.Add(tbCat);
            grid.Children.Add(tbSize);
            grid.Children.Add(tbCode);
            grid.Children.Add(tbFuncs);
            grid.Children.Add(tbNamed);
            grid.Children.Add(tbStatus);

            UnitsRowsPanel.Children.Add(new Border
            {
                Background = idx % 2 == 1 ? rowAltBg : Brushes.Transparent,
                BorderBrush = rowLineBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(6, 3.5),
                Child = grid
            });
        }

        UnitsCountText.Text = filtered.Count > MaxVisibleRows
            ? $"(showing {MaxVisibleRows} of {filtered.Count:N0} — search to filter)"
            : filtered.Count == _allUnits.Count
                ? $"({filtered.Count:N0})"
                : $"({filtered.Count:N0} of {_allUnits.Count:N0})";
    }

    private void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressSearchEvent) return;
        _searchText = SearchBox.Text ?? "";
        ApplyUnitFilter();
    }

    private void OnFilterAllClicked(object? sender, RoutedEventArgs e)
    {
        _categoryFilter = "all";
        UpdateFilterButtonVisuals();
        ApplyUnitFilter();
    }

    private void OnFilterGameClicked(object? sender, RoutedEventArgs e)
    {
        _categoryFilter = "game";
        UpdateFilterButtonVisuals();
        ApplyUnitFilter();
    }

    private void OnFilterSceClicked(object? sender, RoutedEventArgs e)
    {
        _categoryFilter = "sce";
        UpdateFilterButtonVisuals();
        ApplyUnitFilter();
    }

    private void UpdateFilterButtonVisuals()
    {
        FilterAllBtn.Background = _categoryFilter == "all" ? FilterActiveBg : FilterIdleBg;
        FilterGameBtn.Background = _categoryFilter == "game" ? FilterActiveBg : FilterIdleBg;
        FilterSceBtn.Background = _categoryFilter == "sce" ? FilterActiveBg : FilterIdleBg;
        FilterAllBtn.Foreground = _categoryFilter == "all" ? TextPrimary : TextSecondary;
        FilterGameBtn.Foreground = _categoryFilter == "game" ? TextPrimary : TextSecondary;
        FilterSceBtn.Foreground = _categoryFilter == "sce" ? TextPrimary : TextSecondary;
    }

    private sealed record QuarantineTierEntry(long Functions, long CodeBytes, double PctFunctions, double PctBytes);
    private sealed record QuarantineSubBucket(string Key, long Functions, long CodeBytes);
    private sealed record QuarantineManifestData(
        long TotalFunctions,
        long TotalCodeBytes,
        List<string> StudioPrefixes,
        QuarantineTierEntry Studio,
        QuarantineTierEntry Engine,
        QuarantineTierEntry Middleware,
        QuarantineTierEntry Sdk,
        QuarantineTierEntry Crt,
        List<QuarantineSubBucket> SubBuckets);

    private static QuarantineManifestData? TryLoadQuarantineManifest(GameCanvasSnapshot snap)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(snap.DecompDir))
        {
            candidates.Add(Path.Combine(snap.DecompDir, "config", "quarantine_manifest.json"));
        }
        if (!string.IsNullOrWhiteSpace(snap.GameDir))
        {
            candidates.Add(Path.Combine(snap.GameDir, "decomp", "config", "quarantine_manifest.json"));
        }

        string? path = candidates.FirstOrDefault(File.Exists);
        if (path is null)
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            static long ReadLong(JsonElement obj, string key)
                => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out JsonElement v) && v.TryGetInt64(out long n) ? n : 0;
            static double ReadDouble(JsonElement obj, string key)
                => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out JsonElement v) && v.TryGetDouble(out double d) ? d : 0.0;
            static QuarantineTierEntry ReadTier(JsonElement tiers, string name)
            {
                if (tiers.ValueKind != JsonValueKind.Object || !tiers.TryGetProperty(name, out JsonElement t))
                {
                    return new(0, 0, 0, 0);
                }
                return new(
                    ReadLong(t, "functions"),
                    ReadLong(t, "code_bytes"),
                    ReadDouble(t, "pct_functions"),
                    ReadDouble(t, "pct_bytes"));
            }

            long totalFuncs = ReadLong(root, "total_functions");
            long totalBytes = ReadLong(root, "total_code_bytes");

            var prefixes = new List<string>();
            if (root.TryGetProperty("studio_prefixes", out JsonElement prefEl) && prefEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in prefEl.EnumerateArray())
                {
                    string? s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        prefixes.Add(s);
                    }
                }
            }

            JsonElement tiersEl = root.TryGetProperty("tiers", out JsonElement te) ? te : default;
            QuarantineTierEntry studio = ReadTier(tiersEl, "studio_game");
            QuarantineTierEntry engine = ReadTier(tiersEl, "engine_quarantined");
            QuarantineTierEntry middleware = ReadTier(tiersEl, "middleware_quarantined");
            QuarantineTierEntry sdk = ReadTier(tiersEl, "sdk_quarantined");
            QuarantineTierEntry crt = ReadTier(tiersEl, "crt_quarantined");

            var buckets = new List<QuarantineSubBucket>();
            if (root.TryGetProperty("sub_buckets", out JsonElement sbEl) && sbEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in sbEl.EnumerateObject())
                {
                    long bFuncs = ReadLong(prop.Value, "functions");
                    long bBytes = ReadLong(prop.Value, "code_bytes");
                    if (bBytes > 0 || bFuncs > 0)
                    {
                        buckets.Add(new(prop.Name, bFuncs, bBytes));
                    }
                }
                buckets.Sort((a, b) => b.CodeBytes.CompareTo(a.CodeBytes));
            }

            return new(totalFuncs, totalBytes, prefixes, studio, engine, middleware, sdk, crt, buckets);
        }
        catch
        {
            return null;
        }
    }

    private void MaybeAddIntakeQuarantineJumpCallout(GameCanvasSnapshot snap)
    {
        QuarantineManifestData? manifest = TryLoadQuarantineManifest(snap);
        long qBytes = 0;
        long totalBytes = 0;
        long targetBytes = snap.TotalCodeBytes;
        string text;

        if (manifest is not null)
        {
            qBytes = manifest.Engine.CodeBytes + manifest.Middleware.CodeBytes + manifest.Sdk.CodeBytes + manifest.Crt.CodeBytes;
            totalBytes = manifest.TotalCodeBytes > 0 ? manifest.TotalCodeBytes : (manifest.Studio.CodeBytes + qBytes);
            targetBytes = manifest.Studio.CodeBytes > 0 ? manifest.Studio.CodeBytes : snap.TotalCodeBytes;
            text = $"{FormatCompactCodeBytes(qBytes)} quarantined (of {FormatCompactCodeBytes(totalBytes)} total) — See why the target shrunk to {FormatCompactCodeBytes(targetBytes)} in Stage 1 →";
        }
        else if (snap.Appraisal is { SdkCodeBytes: > 0 } ap)
        {
            qBytes = ap.SdkCodeBytes;
            totalBytes = targetBytes + qBytes;
            text = $"{FormatCompactCodeBytes(qBytes)} SDK quarantined (of {FormatCompactCodeBytes(totalBytes)} total) — View scope breakdown in Stage 1 →";
        }
        else if (snap.Appraisal is { SdkFunctions: > 0 } apF)
        {
            text = $"{apF.SdkFunctions:N0} SDK functions quarantined — View scope breakdown in Stage 1 →";
        }
        else
        {
            return;
        }

        int symIdx = snap.PipelineSteps.FindIndex(s => string.Equals(s.DetailKind, "symbols", StringComparison.OrdinalIgnoreCase));
        if (symIdx < 0) symIdx = 1;

        var btn = new Button
        {
            Background = ParseBrush("#141B2B", "#141B2B"),
            BorderBrush = ParseBrush("#334155", "#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new Border
                    {
                        Background = ParseBrush("#271A0C", "#271A0C"),
                        BorderBrush = ParseBrush("#B45309", "#B45309"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 1),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = "SCOPE",
                            FontSize = 9,
                            FontWeight = FontWeight.Bold,
                            Foreground = ParseBrush("#FCD34D", "#FCD34D")
                        }
                    },
                    new TextBlock
                    {
                        Text = text,
                        FontSize = 11.5,
                        FontWeight = FontWeight.Medium,
                        Foreground = TextPrimary,
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };
        btn.Click += (_, _) => SelectStep(symIdx, userInitiated: true);
        StepMetricsBodyPanel.Children.Add(btn);
    }

    private bool RenderQuarantineBreakdownCard(GameCanvasSnapshot snap)
    {
        QuarantineManifestData? manifest = TryLoadQuarantineManifest(snap);
        if (manifest is not null)
        {
            RenderFullQuarantineCard(manifest);
            return true;
        }

        if (snap.Appraisal is { } ap && (ap.SdkCodeBytes > 0 || ap.SdkFunctions > 0))
        {
            RenderSimpleSdkQuarantineCard(snap, ap);
            return true;
        }

        return false;
    }

    private void RenderFullQuarantineCard(QuarantineManifestData m)
    {
        long qBytes = m.Engine.CodeBytes + m.Middleware.CodeBytes + m.Sdk.CodeBytes + m.Crt.CodeBytes;
        long qFuncs = m.Engine.Functions + m.Middleware.Functions + m.Sdk.Functions + m.Crt.Functions;
        long totalBytes = m.TotalCodeBytes > 0 ? m.TotalCodeBytes : (m.Studio.CodeBytes + qBytes);
        double qPct = totalBytes > 0 ? (qBytes * 100.0 / totalBytes) : 0.0;

        string studioFmt = FormatCompactCodeBytes(m.Studio.CodeBytes);
        string totalFmt = FormatCompactCodeBytes(totalBytes);
        string qFmt = FormatCompactCodeBytes(qBytes);
        _lastQuarantineHeadline = $"{studioFmt} studio target / {totalFmt} total binary ({qPct:0.1}% quarantined)";

        // Title row
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = "WHY WE SHRUNK THE TARGET",
            FontSize = 9.5,
            FontWeight = FontWeight.Bold,
            Foreground = TextSecondary,
            LetterSpacing = 0.5,
            VerticalAlignment = VerticalAlignment.Center
        });
        var summaryTb = new TextBlock
        {
            Text = _lastQuarantineHeadline,
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(summaryTb, 1);
        header.Children.Add(summaryTb);
        QuarantineBreakdownContent.Children.Add(header);

        // Plain-English explanation
        QuarantineBreakdownContent.Children.Add(new TextBlock
        {
            Text = $"The untouched static-recomp Truth Oracle (recomp/src/) already executes stock engine, middleware, and console SDK libraries natively. Quarantining those {qFmt} ({qFuncs:N0} fns) keeps semantic C99 decompilation focused strictly on the studio's {studioFmt} ({m.Studio.Functions:N0} fns) of custom gameplay code.",
            FontSize = 11,
            Foreground = TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 16
        });

        // Proportional 4-segment stacked bar
        var segments = new List<(string Label, long Bytes, long Funcs, string Hex)>
        {
            ("Studio Game", m.Studio.CodeBytes, m.Studio.Functions, "#22C55E"),
            ("Engine", m.Engine.CodeBytes, m.Engine.Functions, "#3B82F6"),
            ("Middleware", m.Middleware.CodeBytes, m.Middleware.Functions, "#A855F7"),
            ("SDK & CRT", m.Sdk.CodeBytes + m.Crt.CodeBytes, m.Sdk.Functions + m.Crt.Functions, "#F59E0B")
        }.Where(s => s.Funcs > 0 || s.Bytes > 0).ToList();

        QuarantineBreakdownContent.Children.Add(BuildStackedScopeBar(segments, totalBytes));
        QuarantineBreakdownContent.Children.Add(BuildScopeLegend(segments, totalBytes));

        // Top quarantined sub-bucket chips
        var subBuckets = m.SubBuckets
            .Where(b => !b.Key.StartsWith("studio_", StringComparison.OrdinalIgnoreCase))
            .Take(10)
            .ToList();
        if (subBuckets.Count > 0)
        {
            var chipsWrap = new WrapPanel { Orientation = Orientation.Horizontal };
            chipsWrap.Children.Add(new TextBlock
            {
                Text = "TOP QUARANTINED:",
                FontSize = 9,
                FontWeight = FontWeight.Bold,
                Foreground = TextMuted,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 7, 2)
            });
            foreach (QuarantineSubBucket b in subBuckets)
            {
                chipsWrap.Children.Add(BuildScopeChip(
                    $"{FormatSubBucketName(b.Key)} · {FormatCompactCodeBytes(b.CodeBytes)}",
                    "#171C28",
                    "#2B3347",
                    "#CBD5E1"));
            }
            QuarantineBreakdownContent.Children.Add(chipsWrap);
        }

        // Kept studio prefix chips
        if (m.StudioPrefixes.Count > 0)
        {
            var prefWrap = new WrapPanel { Orientation = Orientation.Horizontal };
            prefWrap.Children.Add(new TextBlock
            {
                Text = "KEPT STUDIO PREFIXES:",
                FontSize = 9,
                FontWeight = FontWeight.Bold,
                Foreground = TextMuted,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 7, 2)
            });
            foreach (string p in m.StudioPrefixes)
            {
                prefWrap.Children.Add(BuildScopeChip(p, "#062B20", "#059669", "#6EE7B7"));
            }
            QuarantineBreakdownContent.Children.Add(prefWrap);
        }
    }

    private void RenderSimpleSdkQuarantineCard(GameCanvasSnapshot snap, DecompAppraisalMetrics ap)
    {
        long studioBytes = snap.TotalCodeBytes > 0 ? snap.TotalCodeBytes : ap.GameCodeBytes;
        long sdkBytes = ap.SdkCodeBytes;
        long totalBytes = studioBytes + sdkBytes;

        string rightLabel;
        if (sdkBytes > 0 && totalBytes > 0)
        {
            double pct = sdkBytes * 100.0 / totalBytes;
            rightLabel = $"{FormatCompactCodeBytes(studioBytes)} studio target · {FormatCompactCodeBytes(sdkBytes)} SDK quarantined ({pct:0.1}% of binary)";
        }
        else
        {
            rightLabel = $"{ap.SdkFunctions:N0} SDK functions quarantined";
        }
        _lastQuarantineHeadline = rightLabel;

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = "BINARY SCOPE & SDK QUARANTINE",
            FontSize = 9.5,
            FontWeight = FontWeight.Bold,
            Foreground = TextSecondary,
            LetterSpacing = 0.5,
            VerticalAlignment = VerticalAlignment.Center
        });
        var summaryTb = new TextBlock
        {
            Text = rightLabel,
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(summaryTb, 1);
        header.Children.Add(summaryTb);
        QuarantineBreakdownContent.Children.Add(header);

        QuarantineBreakdownContent.Children.Add(new TextBlock
        {
            Text = "Standard vendor runtime and console SDK routines are quarantined so semantic C99 decompilation focuses strictly on the game's studio code.",
            FontSize = 11,
            Foreground = TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 16
        });

        if (totalBytes > 0 && sdkBytes > 0)
        {
            var segments = new List<(string Label, long Bytes, long Funcs, string Hex)>
            {
                ("Studio Code", studioBytes, ap.GameFunctions, "#22C55E"),
                ("SDK / Runtime", sdkBytes, ap.SdkFunctions, "#F59E0B")
            };
            QuarantineBreakdownContent.Children.Add(BuildStackedScopeBar(segments, totalBytes));
            QuarantineBreakdownContent.Children.Add(BuildScopeLegend(segments, totalBytes));
        }

        if (ap.MiddlewareTags.Count > 0)
        {
            var mwWrap = new WrapPanel { Orientation = Orientation.Horizontal };
            mwWrap.Children.Add(new TextBlock
            {
                Text = "DETECTED MIDDLEWARE:",
                FontSize = 9,
                FontWeight = FontWeight.Bold,
                Foreground = TextMuted,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 7, 2)
            });
            foreach (string tag in ap.MiddlewareTags)
            {
                mwWrap.Children.Add(BuildScopeChip(tag, "#171C28", "#2B3347", "#CBD5E1"));
            }
            QuarantineBreakdownContent.Children.Add(mwWrap);
        }
    }

    private static Border BuildStackedScopeBar(List<(string Label, long Bytes, long Funcs, string Hex)> segments, long totalBytes)
    {
        var barGrid = new Grid();
        long denom = Math.Max(totalBytes, 1);
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            double rawPct = seg.Bytes * 100.0 / denom;
            barGrid.ColumnDefinitions.Add(new ColumnDefinition(Math.Max(rawPct, 1.5), GridUnitType.Star));
            var cell = new Border
            {
                Background = ParseBrush(seg.Hex, "#64748B"),
                Margin = i < segments.Count - 1 ? new Thickness(0, 0, 1.5, 0) : new Thickness(0)
            };
            ToolTip.SetTip(cell, $"{seg.Label}: {FormatCompactCodeBytes(seg.Bytes)} ({seg.Funcs:N0} fns · {rawPct:0.1}%)");
            Grid.SetColumn(cell, i);
            barGrid.Children.Add(cell);
        }

        return new Border
        {
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = TrackBg,
            ClipToBounds = true,
            Child = barGrid
        };
    }

    private static WrapPanel BuildScopeLegend(List<(string Label, long Bytes, long Funcs, string Hex)> segments, long totalBytes)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        long denom = Math.Max(totalBytes, 1);
        foreach (var seg in segments)
        {
            double pct = seg.Bytes * 100.0 / denom;
            string fnPart = seg.Funcs > 0 ? $"{seg.Funcs:N0} fns · " : "";
            wrap.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Margin = new Thickness(0, 0, 14, 2),
                Children =
                {
                    new Border
                    {
                        Width = 8,
                        Height = 8,
                        CornerRadius = new CornerRadius(4),
                        Background = ParseBrush(seg.Hex, "#64748B"),
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = $"{seg.Label} {FormatCompactCodeBytes(seg.Bytes)} ({fnPart}{pct:0.1}%)",
                        FontSize = 10.5,
                        Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            });
        }
        return wrap;
    }

    private static Border BuildScopeChip(string text, string bgHex, string borderHex, string fgHex) => new()
    {
        Background = ParseBrush(bgHex, "#171C28"),
        BorderBrush = ParseBrush(borderHex, "#2B3347"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 2),
        Margin = new Thickness(0, 2, 5, 2),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeight.Medium,
            Foreground = ParseBrush(fgHex, "#CBD5E1")
        }
    };

    private static string FormatSubBucketName(string key) => key.ToLowerInvariant() switch
    {
        "ue3_engine" => "UE3 Engine",
        "ue3_studio_shaders" => "UE3 Shaders",
        "ue3_templates" => "UE3 Templates",
        "ue3_static_init" => "UE3 Static Init",
        "ue3_globals" => "UE3 Globals",
        "ue3_anon_helpers" => "UE3 Helpers",
        "middleware_scaleform" => "Scaleform",
        "middleware_physx" => "PhysX",
        "middleware_wwise" => "Wwise",
        "middleware_bink" => "Bink",
        "middleware_havok" => "Havok",
        "middleware_static_init" => "Middleware Init",
        "middleware_other" => "Other Middleware",
        "cafe_sdk_crt" => "Cafe SDK",
        "nintendo_nex" => "Nintendo NEX",
        "compiler_thunk" => "Compiler Thunks",
        _ => string.Join(" ", key.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]))
    };

    private static string FormatCompactCodeBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 10L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }

    private static Border BuildBar(double pct, IBrush fill, double height, Thickness margin)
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
            Background = TrackBg,
            CornerRadius = new CornerRadius(height / 2.0),
            Height = height,
            Margin = margin,
            ClipToBounds = true,
            Child = grid
        };
    }

    private static IBrush ParseBrush(string hex, string fallback)
    {
        try { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse(fallback)); }
    }
}
