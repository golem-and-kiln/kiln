using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DecompObserver.Models;
using DecompObserver.Services;

namespace DecompObserver.Views;

public partial class ReferenceDetailWorkspaceView : UserControl
{
    private readonly Dictionary<string, (string Sig, ReferenceAppraisalReport Report)> _appraisalCache = new(StringComparer.OrdinalIgnoreCase);
    private Action<string>? _onOpenFolder;
    private Func<string, Task<bool>>? _onCopyPath;
    private DispatcherTimer? _copyFeedbackTimer;

    public ReferenceAppraisalReport? CurrentReport { get; private set; }

    public ReferenceDetailWorkspaceView()
    {
        InitializeComponent();
    }

    public void Bind(
        ReferenceLibraryEntry entry,
        Action<string>? onOpenFolder = null,
        Func<string, Task<bool>>? onCopyPath = null)
    {
        _onOpenFolder = onOpenFolder;
        _onCopyPath = onCopyPath;

        string sig = $"{entry.Path}|{entry.SizeBytes}|{entry.SourceFileCount}|{entry.Category}|{entry.MaterialType}|{entry.IsMissing}";
        ReferenceAppraisalReport report;
        if (_appraisalCache.TryGetValue(entry.Path, out var cached)
            && string.Equals(cached.Sig, sig, StringComparison.Ordinal))
        {
            report = cached.Report;
        }
        else
        {
            report = ReferenceAppraisalService.Appraise(entry);
            _appraisalCache[entry.Path] = (sig, report);
        }

        CurrentReport = report;
        RenderReport(report);
    }

    public void InvalidateCache() => _appraisalCache.Clear();

    private void RenderReport(ReferenceAppraisalReport report)
    {
        ContentStack.Children.Clear();

        ContentStack.Children.Add(BuildHeaderCard(report));

        if (report.IsMissing)
        {
            ContentStack.Children.Add(BuildNoticeCard(
                "Folder Unavailable",
                $"Could not find \"{report.Path}\" on disk. Check that the drive is connected or unlink it from Reference.",
                "#EF4444",
                "#241217",
                "#FCA5A5"));
            return;
        }

        ContentStack.Children.Add(BuildHeadlineMetricsRow(report));

        if (report.HasProgressData)
        {
            ContentStack.Children.Add(BuildDecompProgressCard(report));
        }

        if (report.Category is "pc_port" or "mixed" || report.PortArchitectureHighlights.Count > 0 || report.PortAuditReport is not null)
        {
            ContentStack.Children.Add(BuildPcPortAppraisalCard(report));
        }

        if (report.BuildTools.Count > 0 || report.DetectedLibraries.Count > 0 || report.TargetVersions.Count > 0)
        {
            ContentStack.Children.Add(BuildStackAndTargetsCard(report));
        }

        if (report.TopDirectories.Count > 0 || report.NotableDocs.Count > 0 || report.TotalFileCount > 0)
        {
            ContentStack.Children.Add(BuildStructureAndDocsRow(report));
        }
    }

    private Border BuildHeaderCard(ReferenceAppraisalReport report)
    {
        bool isPort = report.Category == "pc_port";
        (string platLabel, _, string platBadgeBgHex) = GetPlatformColors(report.Platform);
        bool isLeaked = report.MaterialType.Contains("Leaked", StringComparison.OrdinalIgnoreCase);
        bool isOpenEngine = report.MaterialType.Contains("Open-source engine", StringComparison.OrdinalIgnoreCase);
        string accentHex = report.IsMissing ? "#EF4444"
            : (isLeaked ? "#F59E0B" : (isOpenEngine ? "#10B981" : (isPort ? "#3B82F6" : "#A855F7")));
        string matBgHex = isLeaked ? "#2B1E0A" : (isOpenEngine ? "#0B291E" : (isPort ? "#13213D" : "#241738"));
        string matBorderHex = isLeaked ? "#B45309" : (isOpenEngine ? "#059669" : (isPort ? "#1E40AF" : "#7E22CE"));
        string matFgHex = isLeaked ? "#FCD34D" : (isOpenEngine ? "#6EE7B7" : (isPort ? "#93C5FD" : "#D8B4FE"));

        var card = new Border
        {
            Background = ParseBrush("#13151D", "#13151D"),
            BorderBrush = ParseBrush("#252834", "#252834"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 13)
        };

        var rootStack = new StackPanel { Spacing = 8 };
        var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };

        var titleWrap = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleWrap.Children.Add(MakePill(platLabel, platBadgeBgHex, platBadgeBgHex, "#FFFFFF", bold: true, marginRight: 8));
        titleWrap.Children.Add(new TextBlock
        {
            Text = report.Title,
            FontSize = 16.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        });
        titleWrap.Children.Add(MakePill(report.MaterialType, matBgHex, matBorderHex, matFgHex, bold: true, marginRight: 8));
        titleWrap.Children.Add(MakePill(
            report.IsLinkedExternal ? "Linked · Read-Only" : "Vanilla · Read-Only",
            "#181B26",
            "#2D3244",
            "#94A3B8",
            bold: false,
            marginRight: 0));
        Grid.SetColumn(titleWrap, 0);
        topGrid.Children.Add(titleWrap);

        var actionsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (!report.IsMissing)
        {
            var copyBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = "Copy Path",
                MinHeight = 30,
                Padding = new Thickness(11, 4),
                FontSize = 11.5
            };
            copyBtn.Click += async (_, _) =>
            {
                if (_onCopyPath is not null && await _onCopyPath(report.Path))
                {
                    copyBtn.Content = "Copied ✓";
                    _copyFeedbackTimer?.Stop();
                    _copyFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
                    _copyFeedbackTimer.Tick += (_, _) =>
                    {
                        _copyFeedbackTimer.Stop();
                        copyBtn.Content = "Copy Path";
                    };
                    _copyFeedbackTimer.Start();
                }
            };
            actionsRow.Children.Add(copyBtn);

            var openBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = "Open Folder",
                MinHeight = 30,
                Padding = new Thickness(11, 4),
                FontSize = 11.5
            };
            openBtn.Click += (_, _) => _onOpenFolder?.Invoke(report.Path);
            actionsRow.Children.Add(openBtn);
        }
        Grid.SetColumn(actionsRow, 1);
        topGrid.Children.Add(actionsRow);
        rootStack.Children.Add(topGrid);

        if (!string.IsNullOrWhiteSpace(report.ReadmeSummary))
        {
            rootStack.Children.Add(new TextBlock
            {
                Text = report.ReadmeSummary,
                FontSize = 12,
                Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17
            });
        }

        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(report.RawFolderName)
            && !string.Equals(report.RawFolderName, report.Title, StringComparison.OrdinalIgnoreCase))
        {
            metaParts.Add($"Folder: {report.RawFolderName}");
        }
        if (!string.IsNullOrWhiteSpace(report.UpstreamUrl))
        {
            metaParts.Add($"Upstream: {FormatUpstreamShort(report.UpstreamUrl!)}");
        }
        metaParts.Add($"Path: {report.Path}");

        rootStack.Children.Add(new TextBlock
        {
            Text = string.Join("   ·   ", metaParts),
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
            FontSize = 10.5,
            Foreground = ParseBrush("#64748B", "#64748B"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        card.Child = rootStack;
        return card;
    }

    private static Grid BuildHeadlineMetricsRow(ReferenceAppraisalReport report)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,10,*,10,*,10,*")
        };

        bool isPurePort = report.Category == "pc_port" && !report.HasProgressData;
        var cards = new List<(string Label, string Value, string Sub, string AccentHex)>(4);

        if (isPurePort)
        {
            string rendererVal = report.PortArchitectureHighlights.FirstOrDefault(h => h.Key == "Renderer")?.Value ?? "Unspecified";
            string uiOrAudio = report.PortArchitectureHighlights.FirstOrDefault(h => h.Key is "Window / HAL" or "Audio Stack")?.Value ?? "Native C/C++";
            cards.Add(("RENDERER", rendererVal, uiOrAudio, "#3B82F6"));

            if (report.PortAuditReport is not null)
            {
                cards.Add((
                    "CAPABILITIES",
                    $"{report.PortAuditReport.WiredCount} / {report.PortAuditReport.TotalCount}",
                    $"{report.PortAuditReport.PortPercent:0.0}% boilerplate coverage",
                    "#10B981"));
            }
            else
            {
                cards.Add((
                    "SUBSYSTEMS",
                    $"{report.TopDirectories.Count:N0} dirs",
                    $"{report.DetectedLibraries.Count:N0} detected libraries",
                    "#10B981"));
            }
        }
        else
        {
            if (report.HasProgressData && report.MatchedCodePercent.HasValue)
            {
                string fnSub = report.TotalFunctions is > 0 && report.MatchedFunctions.HasValue
                    ? $"{report.MatchedFunctions:N0} / {report.TotalFunctions:N0} functions"
                    : report.ProgressSourceLabel;
                cards.Add(("CODE MATCH", $"{report.MatchedCodePercent.Value:0.##}%", fnSub, "#10B981"));
            }
            else
            {
                cards.Add((
                    "NAMED SYMBOLS",
                    report.NamedSymbolCount > 0 ? $"{report.NamedSymbolCount:N0}" : "—",
                    "Detected in symbol config",
                    "#A855F7"));
            }

            if (report.TotalUnits is > 0 && report.CompleteUnits.HasValue)
            {
                string structSub = report.StructCount > 0 ? $"{report.StructCount:N0} structs in headers" : $"{report.HeaderFileCount:N0} header files";
                cards.Add(("TRANSLATION UNITS", $"{report.CompleteUnits:N0} / {report.TotalUnits:N0}", structSub, "#38BDF8"));
            }
            else
            {
                cards.Add((
                    "STRUCTS & SYMBOLS",
                    report.StructCount > 0 ? $"{report.StructCount:N0} structs" : $"{report.HeaderFileCount:N0} headers",
                    report.NamedSymbolCount > 0 ? $"{report.NamedSymbolCount:N0} named symbols" : "Parsed from C/C++ headers",
                    "#38BDF8"));
            }
        }

        string langParts = FormatSourceBreakdownCompact(report);
        cards.Add(("SOURCE FILES", $"{report.SourceFileCount:N0}", langParts, "#A855F7"));

        string targetsSub = report.TargetVersions.Count > 0
            ? $"{report.TotalFileCount:N0} files · {report.TargetVersions.Count} targets"
            : $"{report.TotalFileCount:N0} files · {report.DocFileCount:N0} docs";
        cards.Add(("FOOTPRINT", FormatBytes(report.TotalSizeBytes), targetsSub, "#F59E0B"));

        for (int i = 0; i < cards.Count; i++)
        {
            Border tile = MakeMetricTile(cards[i].Label, cards[i].Value, cards[i].Sub, cards[i].AccentHex);
            Grid.SetColumn(tile, i * 2);
            grid.Children.Add(tile);
        }

        return grid;
    }

    private static Border MakeMetricTile(string label, string value, string sub, string accentHex)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 10,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#64748B", "#64748B"),
            LetterSpacing = 0.5
        });
        stack.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 17,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush(accentHex, "#F8FAFC"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new TextBlock
        {
            Text = sub,
            FontSize = 11,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        return new Border
        {
            Background = ParseBrush("#13151D", "#13151D"),
            BorderBrush = ParseBrush("#252834", "#252834"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(13, 10),
            Child = stack
        };
    }

    private static Border BuildDecompProgressCard(ReferenceAppraisalReport report)
    {
        var stack = new StackPanel { Spacing = 10 };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titleLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        titleLeft.Children.Add(new TextBlock
        {
            Text = "DECOMPILATION PROGRESS & COVERAGE",
            FontSize = 10.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            LetterSpacing = 0.5,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (!string.IsNullOrWhiteSpace(report.ProgressSourceLabel))
        {
            titleLeft.Children.Add(MakePill(report.ProgressSourceLabel, "#181B26", "#2D3244", "#94A3B8", bold: false, marginRight: 0));
        }
        Grid.SetColumn(titleLeft, 0);
        header.Children.Add(titleLeft);

        var rightMeta = new List<string>();
        if (report.MatchedBytes.HasValue && report.TotalBytes is > 0)
        {
            rightMeta.Add($"{FormatBytes(report.MatchedBytes.Value)} / {FormatBytes(report.TotalBytes.Value)} code");
        }
        if (report.MatchedDataPercent.HasValue)
        {
            rightMeta.Add($"{report.MatchedDataPercent.Value:0.##}% data");
        }
        if (!string.IsNullOrWhiteSpace(report.ProgressGeneratedDate))
        {
            rightMeta.Add($"updated {report.ProgressGeneratedDate}");
        }
        header.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", rightMeta),
            FontSize = 11,
            Foreground = ParseBrush("#64748B", "#64748B"),
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = 1
        });
        stack.Children.Add(header);

        if (report.ProgressCategories.Count > 0)
        {
            var catStack = new StackPanel { Spacing = 8 };
            foreach (ReferenceProgressBand band in report.ProgressCategories)
            {
                catStack.Children.Add(BuildProgressBarRow(band.Name, band.Percent, band.Detail, "#A855F7"));
            }
            stack.Children.Add(catStack);
        }

        if (report.ModuleBreakdown.Count > 0)
        {
            var modGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,*") };
            var leftMods = new StackPanel { Spacing = 7 };
            var rightMods = new StackPanel { Spacing = 7 };
            int half = (report.ModuleBreakdown.Count + 1) / 2;
            for (int i = 0; i < report.ModuleBreakdown.Count; i++)
            {
                ReferenceProgressBand band = report.ModuleBreakdown[i];
                Control row = BuildProgressBarRow(band.Name, band.Percent, band.Detail, "#10B981");
                if (i < half) leftMods.Children.Add(row);
                else rightMods.Children.Add(row);
            }
            Grid.SetColumn(leftMods, 0);
            Grid.SetColumn(rightMods, 2);
            modGrid.Children.Add(leftMods);
            modGrid.Children.Add(rightMods);
            stack.Children.Add(modGrid);
        }

        if (report.SectionBreakdown.Count > 0 || report.ReadabilityStats.Count > 0)
        {
            var pillsWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
            foreach (ReferenceSectionStat sec in report.SectionBreakdown)
            {
                double pct = sec.TotalBytes > 0 ? Math.Round((sec.MatchedBytes * 100.0) / sec.TotalBytes, 1) : 0.0;
                pillsWrap.Children.Add(MakeStatChip(sec.Name, $"{pct:0.#}% ({FormatBytes(sec.MatchedBytes)} / {FormatBytes(sec.TotalBytes)})"));
            }
            foreach (ReferenceKeyValue kv in report.ReadabilityStats)
            {
                pillsWrap.Children.Add(MakeStatChip(kv.Key, kv.Value));
            }
            stack.Children.Add(pillsWrap);
        }

        return WrapSectionCard(stack);
    }

    private static StackPanel BuildProgressBarRow(string name, double percent, string detail, string barColorHex)
    {
        double clamped = Math.Clamp(percent, 0.0, 100.0);
        var stack = new StackPanel { Spacing = 3 };
        var rowTop = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        rowTop.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#E2E8F0", "#E2E8F0"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            [Grid.ColumnProperty] = 0
        });
        rowTop.Children.Add(new TextBlock
        {
            Text = $"{clamped:0.##}%  ·  {detail}",
            FontSize = 11,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = 1
        });
        stack.Children.Add(rowTop);

        var track = new Border
        {
            Height = 6,
            Background = ParseBrush("#1E2230", "#1E2230"),
            CornerRadius = new CornerRadius(3),
            ClipToBounds = true,
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions(
                    $"{Math.Max(0.1, clamped):0.##}*,{Math.Max(0.0, 100.0 - clamped):0.##}*"),
                Children =
                {
                    new Border
                    {
                        Background = ParseBrush(barColorHex, "#10B981"),
                        CornerRadius = new CornerRadius(3),
                        [Grid.ColumnProperty] = 0
                    }
                }
            }
        };
        stack.Children.Add(track);
        return stack;
    }

    private static Border BuildPcPortAppraisalCard(ReferenceAppraisalReport report)
    {
        var stack = new StackPanel { Spacing = 10 };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = "PC PORT ARCHITECTURE & CAPABILITIES",
            FontSize = 10.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            LetterSpacing = 0.5,
            [Grid.ColumnProperty] = 0
        });
        if (report.PortAuditReport is not null)
        {
            header.Children.Add(new TextBlock
            {
                Text = $"{report.PortAuditReport.PlatformLabel} · {report.PortAuditReport.WiredCount}/{report.PortAuditReport.TotalCount} wired",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = ParseBrush("#60A5FA", "#60A5FA"),
                [Grid.ColumnProperty] = 1
            });
        }
        stack.Children.Add(header);

        if (report.PortArchitectureHighlights.Count > 0)
        {
            var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (ReferenceKeyValue item in report.PortArchitectureHighlights)
            {
                wrap.Children.Add(MakeStatChip(item.Key, item.Value, accentHex: "#38BDF8"));
            }
            stack.Children.Add(wrap);
        }

        if (report.PortAuditReport is not null && report.PortAuditReport.Capabilities.Count > 0)
        {
            var capStack = new StackPanel { Spacing = 4 };
            foreach (PortCapabilityItem cap in report.PortAuditReport.Capabilities)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("95,210,80,*"), Margin = new Thickness(2, 2) };
                row.Children.Add(new TextBlock
                {
                    Text = cap.Category,
                    FontSize = 11,
                    Foreground = ParseBrush("#64748B", "#64748B"),
                    VerticalAlignment = VerticalAlignment.Center,
                    [Grid.ColumnProperty] = 0
                });
                row.Children.Add(new TextBlock
                {
                    Text = cap.Name,
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ParseBrush("#E2E8F0", "#E2E8F0"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    [Grid.ColumnProperty] = 1
                });
                row.Children.Add(new TextBlock
                {
                    Text = cap.IsWired ? "Detected" : "Not used",
                    FontSize = 10.5,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush(cap.IsWired ? "#34D399" : "#64748B", "#64748B"),
                    VerticalAlignment = VerticalAlignment.Center,
                    [Grid.ColumnProperty] = 2
                });
                row.Children.Add(new TextBlock
                {
                    Text = cap.IsWired ? cap.Detail : "—",
                    FontSize = 11,
                    Foreground = ParseBrush("#94A3B8", "#94A3B8"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    [Grid.ColumnProperty] = 3
                });
                capStack.Children.Add(row);
            }
            stack.Children.Add(capStack);
        }

        return WrapSectionCard(stack);
    }

    private static Border BuildStackAndTargetsCard(ReferenceAppraisalReport report)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock
        {
            Text = "TOOLCHAIN, LIBRARIES & TARGETS",
            FontSize = 10.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            LetterSpacing = 0.5
        });

        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (string tool in report.BuildTools)
        {
            wrap.Children.Add(MakeTagPill(tool, "#13213D", "#1E40AF", "#93C5FD"));
        }
        foreach (string lib in report.DetectedLibraries)
        {
            wrap.Children.Add(MakeTagPill(lib, "#241738", "#7E22CE", "#D8B4FE"));
        }
        foreach (string ver in report.TargetVersions)
        {
            wrap.Children.Add(MakeTagPill(ver, "#0F2922", "#065F46", "#6EE7B7"));
        }
        stack.Children.Add(wrap);
        return WrapSectionCard(stack);
    }

    private static Grid BuildStructureAndDocsRow(ReferenceAppraisalReport report)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("1.25*,12,*") };

        // Left: Subsystems & Directories
        var leftStack = new StackPanel { Spacing = 8 };
        leftStack.Children.Add(new TextBlock
        {
            Text = "CODEBASE LAYOUT",
            FontSize = 10.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            LetterSpacing = 0.5
        });

        if (report.TopDirectories.Count == 0)
        {
            leftStack.Children.Add(new TextBlock
            {
                Text = "No source subdirectories detected.",
                FontSize = 11.5,
                Foreground = ParseBrush("#64748B", "#64748B")
            });
        }
        else
        {
            int maxSrc = Math.Max(1, report.TopDirectories.Max(d => d.SourceFiles));
            foreach (ReferenceDirectoryStat dir in report.TopDirectories)
            {
                double ratio = Math.Clamp((dir.SourceFiles * 100.0) / maxSrc, 4.0, 100.0);
                var rowStack = new StackPanel { Spacing = 3, Margin = new Thickness(0, 1, 0, 3) };
                var topLine = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                topLine.Children.Add(new TextBlock
                {
                    Text = dir.Path,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ParseBrush("#E2E8F0", "#E2E8F0"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    [Grid.ColumnProperty] = 0
                });
                topLine.Children.Add(new TextBlock
                {
                    Text = $"{dir.Breakdown} · {FormatBytes(dir.SizeBytes)}",
                    FontSize = 10.5,
                    Foreground = ParseBrush("#94A3B8", "#94A3B8"),
                    [Grid.ColumnProperty] = 1
                });
                rowStack.Children.Add(topLine);
                rowStack.Children.Add(new Border
                {
                    Height = 4,
                    Background = ParseBrush("#1E2230", "#1E2230"),
                    CornerRadius = new CornerRadius(2),
                    ClipToBounds = true,
                    Child = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions($"{ratio:0.#}*,{Math.Max(0, 100.0 - ratio):0.#}*"),
                        Children =
                        {
                            new Border
                            {
                                Background = ParseBrush(report.Category == "pc_port" ? "#3B82F6" : "#A855F7", "#A855F7"),
                                CornerRadius = new CornerRadius(2),
                                [Grid.ColumnProperty] = 0
                            }
                        }
                    }
                });
                leftStack.Children.Add(rowStack);
            }
        }
        Border leftCard = WrapSectionCard(leftStack);
        Grid.SetColumn(leftCard, 0);
        grid.Children.Add(leftCard);

        // Right: File Composition & Notable Docs
        var rightStack = new StackPanel { Spacing = 8 };
        rightStack.Children.Add(new TextBlock
        {
            Text = "FILE COMPOSITION & DOCS",
            FontSize = 10.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            LetterSpacing = 0.5
        });

        var compWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        if (report.CFileCount > 0) compWrap.Children.Add(MakeStatChip("C", $"{report.CFileCount:N0}"));
        if (report.CppFileCount > 0) compWrap.Children.Add(MakeStatChip("C++", $"{report.CppFileCount:N0}"));
        if (report.HeaderFileCount > 0) compWrap.Children.Add(MakeStatChip("Headers", $"{report.HeaderFileCount:N0}"));
        if (report.AsmFileCount > 0) compWrap.Children.Add(MakeStatChip("ASM / VU", $"{report.AsmFileCount:N0}"));
        if (report.ShaderFileCount > 0) compWrap.Children.Add(MakeStatChip("Shaders", $"{report.ShaderFileCount:N0}"));
        if (report.ScriptFileCount > 0) compWrap.Children.Add(MakeStatChip("Scripts / CMake", $"{report.ScriptFileCount:N0}"));
        if (report.DocFileCount > 0) compWrap.Children.Add(MakeStatChip("Docs", $"{report.DocFileCount:N0}"));
        if (compWrap.Children.Count > 0) rightStack.Children.Add(compWrap);

        if (report.NotableDocs.Count > 0)
        {
            rightStack.Children.Add(new Border
            {
                Height = 1,
                Background = ParseBrush("#222634", "#222634"),
                Margin = new Thickness(0, 2, 0, 2)
            });

            foreach (ReferenceDocEntry doc in report.NotableDocs)
            {
                var docRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 1) };
                docRow.Children.Add(new TextBlock
                {
                    Text = doc.RelativePath,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                    FontSize = 11,
                    Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    [Grid.ColumnProperty] = 0
                });
                docRow.Children.Add(new TextBlock
                {
                    Text = FormatBytes(doc.SizeBytes),
                    FontSize = 10.5,
                    Foreground = ParseBrush("#64748B", "#64748B"),
                    [Grid.ColumnProperty] = 1
                });
                rightStack.Children.Add(docRow);
            }
        }

        Border rightCard = WrapSectionCard(rightStack);
        Grid.SetColumn(rightCard, 2);
        grid.Children.Add(rightCard);

        return grid;
    }

    private static Border BuildNoticeCard(string title, string body, string borderHex, string bgHex, string titleFgHex)
        => new()
        {
            Background = ParseBrush(bgHex, "#13151D"),
            BorderBrush = ParseBrush(borderHex, "#252834"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(15, 12),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = title,
                        FontSize = 13,
                        FontWeight = FontWeight.Bold,
                        Foreground = ParseBrush(titleFgHex, "#F8FAFC")
                    },
                    new TextBlock
                    {
                        Text = body,
                        FontSize = 12,
                        Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }
        };

    private static Border WrapSectionCard(Control child)
        => new()
        {
            Background = ParseBrush("#13151D", "#13151D"),
            BorderBrush = ParseBrush("#252834", "#252834"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(15, 12),
            Child = child
        };

    private static Border MakePill(string text, string bgHex, string borderHex, string fgHex, bool bold, double marginRight)
        => new()
        {
            Background = ParseBrush(bgHex, "#181B26"),
            BorderBrush = ParseBrush(borderHex, "#2D3244"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 2),
            Margin = new Thickness(0, 0, marginRight, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                FontWeight = bold ? FontWeight.Bold : FontWeight.SemiBold,
                Foreground = ParseBrush(fgHex, "#E2E8F0")
            }
        };

    private static Border MakeTagPill(string text, string bgHex, string borderHex, string fgHex)
        => new()
        {
            Background = ParseBrush(bgHex, "#181B26"),
            BorderBrush = ParseBrush(borderHex, "#2D3244"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(9, 3),
            Margin = new Thickness(0, 0, 7, 7),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = ParseBrush(fgHex, "#E2E8F0")
            }
        };

    private static Border MakeStatChip(string label, string val, string accentHex = "#CBD5E1")
        => new()
        {
            Background = ParseBrush("#101219", "#101219"),
            BorderBrush = ParseBrush("#222634", "#222634"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 5),
            Margin = new Thickness(0, 0, 7, 7),
            Child = new StackPanel
            {
                Spacing = 1,
                Children =
                {
                    new TextBlock
                    {
                        Text = label.ToUpperInvariant(),
                        FontSize = 9,
                        FontWeight = FontWeight.Bold,
                        Foreground = ParseBrush("#64748B", "#64748B"),
                        LetterSpacing = 0.4
                    },
                    new TextBlock
                    {
                        Text = val,
                        FontSize = 11.5,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ParseBrush(accentHex, "#E2E8F0")
                    }
                }
            }
        };

    private static string FormatSourceBreakdownCompact(ReferenceAppraisalReport report)
    {
        var parts = new List<string>(4);
        if (report.CFileCount > 0) parts.Add($"{report.CFileCount:N0} C");
        if (report.CppFileCount > 0) parts.Add($"{report.CppFileCount:N0} C++");
        if (report.HeaderFileCount > 0) parts.Add($"{report.HeaderFileCount:N0} H");
        if (report.AsmFileCount > 0) parts.Add($"{report.AsmFileCount:N0} ASM");
        if (report.ShaderFileCount > 0) parts.Add($"{report.ShaderFileCount:N0} Shader");
        return parts.Count > 0 ? string.Join(" · ", parts.Take(3)) : $"{report.TotalFileCount:N0} total files";
    }

    private static string FormatUpstreamShort(string upstreamUrl)
    {
        string s = upstreamUrl.Trim();
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s[8..];
        else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        return s;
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
