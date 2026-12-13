using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DecompObserver.Models;
using DecompObserver.Platforms;
using DecompObserver.Services;

namespace DecompObserver.Views;

public partial class WorkspaceWorkspaceView : UserControl
{
    private WorkspaceRegistryService _registry = new();
    private string _hubRoot = "";
    private List<ResolvedProjectRecord> _projects = [];
    private CancellationTokenSource? _copyCts;

    public event Action? WorkspaceChanged;
    public event Action<string, string>? OpenGameRequested;
    public event Action? OpenSettingsRequested;

    public WorkspaceWorkspaceView()
    {
        InitializeComponent();
    }

    public void Bind(string hubRoot, WorkspaceRegistryService registry, IReadOnlyList<ResolvedProjectRecord> projects, bool skipIfUnchanged = false)
    {
        _hubRoot = hubRoot;
        _registry = registry;
        _projects = projects.ToList();
    }

    public void OpenReconnectModalForSnapshot(GameCanvasSnapshot snap)
    {
        ResolvedProjectRecord? match = _projects.FirstOrDefault(p =>
            string.Equals(p.Title, snap.Title, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.Platform, snap.PlatformId, StringComparison.OrdinalIgnoreCase));

        string romId = match?.Id ?? "";
        ShowReconnectRomModal(
            romId,
            snap.Title,
            snap.RomFilePath ?? match?.RomFilePath,
            snap.RomSourceFolder ?? match?.RomSourceFolder);
    }

    public void ShowExternalNotice(string title, string message)
        => ShowNoticeModal(title, message);

    public void ShowSmartCollectionScanResult(SmartGameFolderScanResult scan)
    {
        if (scan.RomCandidates.Count > 0)
        {
            _registry.RememberRomSourceFolder(scan.FolderPath);
        }

        if (scan.RomCandidates.Count > 0 && scan.PcGameCandidates.Count == 0)
        {
            ShowRomFolderImportModal(new RomFolderScanResult
            {
                FolderPath = scan.FolderPath,
                Candidates = scan.RomCandidates,
                IgnoredNonRomCount = scan.IgnoredFileCount,
                TotalCandidateBytes = scan.RomCandidates.Sum(c => c.SizeBytes)
            });
            return;
        }

        ShowSmartCollectionImportModal(scan);
    }

    public async Task TriggerConnectGamesAsync()
    {
        string? folder = await PickFolderAsync("Select Game or Collection Folder (Read-Only)");
        if (string.IsNullOrWhiteSpace(folder)) return;

        try
        {
            GolemWorkspaceConfig cfg = _registry.LoadConfig();
            SmartGameFolderScanResult scan = await Task.Run(() => WorkspaceRegistryService.ScanGamesFolderSmart(folder, cfg));

            if (scan.RomCandidates.Count == 0 && scan.PcGameCandidates.Count == 0)
            {
                if (!scan.RecursiveUsed && scan.HadSubdirectories)
                {
                    ShowEmptySmartScanWithSettingsModal(scan);
                }
                else
                {
                    ShowNoticeModal(
                        "No Games Found",
                        $"No supported console ROMs (.z64/.v64/.n64/.iso/.chd/.cue/.bin/.img/.mdf) or Windows PC game executables were found in '{scan.FolderPath}'.");
                }
                return;
            }

            if (scan.RomCandidates.Count == 0 && scan.PcGameCandidates.Count == 1)
            {
                ShowLinkPcGameModal(scan.PcGameCandidates[0].ScanResult);
                return;
            }

            if (scan.RomCandidates.Count > 0 && scan.PcGameCandidates.Count == 0)
            {
                _registry.RememberRomSourceFolder(scan.FolderPath);
                ShowRomFolderImportModal(new RomFolderScanResult
                {
                    FolderPath = scan.FolderPath,
                    Candidates = scan.RomCandidates,
                    IgnoredNonRomCount = scan.IgnoredFileCount,
                    TotalCandidateBytes = scan.RomCandidates.Sum(c => c.SizeBytes)
                });
                return;
            }

            if (scan.RomCandidates.Count > 0)
            {
                _registry.RememberRomSourceFolder(scan.FolderPath);
            }
            ShowSmartCollectionImportModal(scan);
        }
        catch (Exception ex)
        {
            ShowNoticeModal("Could Not Scan Folder", ex.Message);
        }
    }

    public async Task TriggerConnectRomsFolderAsync()
    {
        string? folder = await PickFolderAsync("Select Your ROMs Folder (Read-Only)");
        if (string.IsNullOrWhiteSpace(folder)) return;
        ScanAndPromptRomsFolder(folder);
    }

    public async Task TriggerLinkPcGameAsync()
    {
        string? folder = await PickFolderAsync("Select Installed PC Game Folder (Steam / GOG / Standalone)");
        if (string.IsNullOrWhiteSpace(folder)) return;

        try
        {
            PcGameScanResult scan = PcGameDeployService.ScanPcGameFolder(folder);
            if (scan.CandidateExes.Count == 0)
            {
                ShowNoticeModal(
                    "No Game Executables Found",
                    $"No .exe executables found in '{scan.InstallDir}'. Point Golem at the root install folder of a Windows PC game.");
                return;
            }
            ShowLinkPcGameModal(scan);
        }
        catch (Exception ex)
        {
            ShowNoticeModal("Could Not Scan PC Game Folder", ex.Message);
        }
    }

    private void ShowLinkPcGameModal(PcGameScanResult scan)
    {
        ModalTitleText.Text = "Link Installed PC Game";
        ModalMessageText.Text =
            $"Golem keeps your link pointed at '{scan.InstallDir}' and copies ONLY the checked PE binaries (.exe / game .dlls) into semantic/<Game>/intake/ for read-only analysis. Nothing in your game folder is modified.";

        ModalBodyPanel.Children.Clear();
        ModalButtonsPanel.Children.Clear();

        var titleBox = new TextBox
        {
            Text = scan.SuggestedTitle,
            Watermark = "Game Title",
            FontSize = 12,
            Background = ParseBrush("#0D0F14"),
            Foreground = ParseBrush("#F8FAFC"),
            BorderBrush = ParseBrush("#252834")
        };

        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("110,*") };
        titleRow.Children.Add(new TextBlock
        {
            Text = "Game Title",
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#CBD5E1"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(titleBox, 1);
        titleRow.Children.Add(titleBox);
        ModalBodyPanel.Children.Add(titleRow);

        var exeCombo = new ComboBox
        {
            Classes = { "gameDropdown" },
            ItemsSource = scan.CandidateExes,
            SelectedItem = scan.RecommendedExe ?? scan.CandidateExes[0],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 11.5
        };
        exeCombo.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<PcBinaryCandidate>((cand, _) =>
            new TextBlock
            {
                Text = cand?.DisplayLabel ?? "",
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 11
            });

        var exeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("110,*") };
        exeRow.Children.Add(new TextBlock
        {
            Text = "Main EXE",
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#CBD5E1"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(exeCombo, 1);
        exeRow.Children.Add(exeCombo);
        ModalBodyPanel.Children.Add(exeRow);

        var dllSummaryText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#22C55E"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var dllChecks = new List<(PcBinaryCandidate Candidate, CheckBox Check)>();
        var dllStack = new StackPanel { Spacing = 5 };

        void UpdateDllSummary()
        {
            PcBinaryCandidate? mainExe = exeCombo.SelectedItem as PcBinaryCandidate ?? scan.CandidateExes[0];
            int checkedDlls = dllChecks.Count(x => x.Check.IsChecked == true);
            long totalBytes = mainExe.SizeBytes + dllChecks.Where(x => x.Check.IsChecked == true).Sum(x => x.Candidate.SizeBytes);
            dllSummaryText.Text = $"Snapshot: 1 EXE + {checkedDlls} DLL(s) · {ToolchainManagerService.FormatBytes(totalBytes)}";
        }

        void RebuildDllList()
        {
            dllChecks.Clear();
            dllStack.Children.Clear();
            PcBinaryCandidate? mainExe = exeCombo.SelectedItem as PcBinaryCandidate ?? scan.CandidateExes[0];
            List<PcBinaryCandidate> siblingDlls = PcGameDeployService.DiscoverSiblingDlls(scan.InstallDir, mainExe.RelativePath);

            if (siblingDlls.Count == 0)
            {
                dllStack.Children.Add(new TextBlock
                {
                    Text = "No sibling .dll files found beside this executable (single-binary game).",
                    FontSize = 11,
                    Foreground = ParseBrush("#64748B"),
                    Margin = new Thickness(4)
                });
                UpdateDllSummary();
                return;
            }

            foreach (PcBinaryCandidate dll in siblingDlls)
            {
                var chk = new CheckBox
                {
                    IsChecked = dll.SelectedByDefault,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                chk.IsCheckedChanged += (_, _) => UpdateDllSummary();

                var info = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock
                {
                    Text = dll.FileName,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ParseBrush("#E2E8F0")
                });
                info.Children.Add(MakeChip(dll.Architecture, "#161821", "#2C303D", "#94A3B8"));
                info.Children.Add(new TextBlock
                {
                    Text = ToolchainManagerService.FormatBytes(dll.SizeBytes),
                    FontSize = 10.5,
                    Foreground = ParseBrush("#64748B"),
                    VerticalAlignment = VerticalAlignment.Center
                });

                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                Grid.SetColumn(chk, 0);
                Grid.SetColumn(info, 1);
                row.Children.Add(chk);
                row.Children.Add(info);

                dllStack.Children.Add(new Border
                {
                    Background = ParseBrush("#0D0F14"),
                    BorderBrush = ParseBrush("#1E2230"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(9, 5),
                    Child = row
                });

                dllChecks.Add((dll, chk));
            }
            UpdateDllSummary();
        }

        exeCombo.SelectionChanged += (_, _) => RebuildDllList();

        Button checkAllBtn = MakeCompactButton("Check All DLLs", isPrimary: false);
        checkAllBtn.Click += (_, _) =>
        {
            foreach (var x in dllChecks) x.Check.IsChecked = true;
            UpdateDllSummary();
        };
        Button uncheckAllBtn = MakeCompactButton("Uncheck All", isPrimary: false);
        uncheckAllBtn.Click += (_, _) =>
        {
            foreach (var x in dllChecks) x.Check.IsChecked = false;
            UpdateDllSummary();
        };

        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,6,Auto,*,Auto") };
        Grid.SetColumn(checkAllBtn, 0);
        Grid.SetColumn(uncheckAllBtn, 2);
        Grid.SetColumn(dllSummaryText, 4);
        toolbar.Children.Add(checkAllBtn);
        toolbar.Children.Add(uncheckAllBtn);
        toolbar.Children.Add(dllSummaryText);
        ModalBodyPanel.Children.Add(toolbar);

        RebuildDllList();

        ModalBodyPanel.Children.Add(new ScrollViewer
        {
            MaxHeight = 230,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = dllStack
        });

        var pcProgressBar = new ProgressBar
        {
            IsIndeterminate = true,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = ParseBrush("#1A1E2B"),
            Foreground = ParseBrush("#22C55E")
        };
        var pcProgressText = new TextBlock
        {
            Text = "Snapshotting binaries & estimating PE code size...",
            FontSize = 11,
            Foreground = ParseBrush("#6EE7B7")
        };
        var pcProgressPanel = new StackPanel
        {
            IsVisible = false,
            Spacing = 4,
            Children = { pcProgressBar, pcProgressText }
        };
        ModalBodyPanel.Children.Add(pcProgressPanel);

        Button cancelBtn = MakeCompactButton("Cancel", isPrimary: false);
        cancelBtn.Click += (_, _) => CloseModal();

        Button linkBtn = MakeCompactButton("Link & Snapshot Binaries", isPrimary: true);
        linkBtn.Background = ParseBrush("#14532D");
        linkBtn.BorderBrush = ParseBrush("#22C55E");
        linkBtn.Foreground = ParseBrush("#DCFCE7");
        linkBtn.Click += async (_, _) =>
        {
            PcBinaryCandidate? mainExe = exeCombo.SelectedItem as PcBinaryCandidate ?? scan.CandidateExes[0];
            string gameTitle = string.IsNullOrWhiteSpace(titleBox.Text) ? scan.SuggestedTitle : titleBox.Text.Trim();
            var selectedBins = new List<string> { mainExe.RelativePath };
            selectedBins.AddRange(dllChecks.Where(x => x.Check.IsChecked == true).Select(x => x.Candidate.RelativePath));

            cancelBtn.IsEnabled = false;
            linkBtn.IsEnabled = false;
            checkAllBtn.IsEnabled = false;
            uncheckAllBtn.IsEnabled = false;
            exeCombo.IsEnabled = false;
            titleBox.IsEnabled = false;
            foreach (var x in dllChecks) x.Check.IsEnabled = false;
            pcProgressPanel.IsVisible = true;

            try
            {
                ConnectedRomEntry entry = await _registry.ConnectPcGameFolderAsync(
                    scan.InstallDir, gameTitle, mainExe.RelativePath, selectedBins);
                CloseModal();
                WorkspaceChanged?.Invoke();
                OpenGameRequested?.Invoke(PlatformIds.Pc, entry.Title);
            }
            catch (Exception ex)
            {
                ShowNoticeModal("Could Not Link PC Game", ex.Message);
            }
        };

        ModalButtonsPanel.Children.Add(cancelBtn);
        ModalButtonsPanel.Children.Add(linkBtn);
        this.IsVisible = true;
        ModalOverlay.IsVisible = true;
    }

    private void ScanAndPromptRomsFolder(string folder)
    {
        try
        {
            GolemWorkspaceConfig cfg = _registry.LoadConfig();
            RomFolderScanResult scan = WorkspaceRegistryService.ScanRomsFolder(folder, cfg);
            _registry.RememberRomSourceFolder(scan.FolderPath);

            if (scan.Candidates.Count == 0)
            {
                ShowNoticeModal(
                    "No Game ROMs Found",
                    $"No game ROMs (.z64/.v64/.n64/.iso/.chd/.cue/.bin/.img/.mdf) were found in '{scan.FolderPath}' ({scan.IgnoredNonRomCount} non-ROM files ignored).");
                return;
            }

            ShowRomFolderImportModal(scan);
        }
        catch (Exception ex)
        {
            ShowNoticeModal("Could Not Scan ROMs Folder", ex.Message);
        }
    }

    private void ShowRomFolderImportModal(RomFolderScanResult scan)
    {
        ModalTitleText.Text = "Connect ROMs into Golem";
        string ignoredNote = scan.IgnoredNonRomCount > 0
            ? $" ({scan.IgnoredNonRomCount} non-ROM files ignored)"
            : "";
        ModalMessageText.Text =
            $"Found {scan.Candidates.Count} game ROM(s){ignoredNote} in {scan.FolderPath}.\n" +
            "Do you want Golem to make a copy to keep in its console folders (roms/n64, roms/ps1, roms/ps2), or keep them linked in place? Golem never writes to or deletes anything in your ROMs folder.";

        ModalBodyPanel.Children.Clear();
        ModalButtonsPanel.Children.Clear();

        var itemStates = new List<(DiscoveredRomCandidate Candidate, CheckBox Check, ComboBox PlatBox, Border RowBorder, ProgressBar RowBar, TextBlock RowStatus, StackPanel RowProgressPanel)>();

        static string NormalizeCandKey(string p)
            => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var rowProgressMap = new Dictionary<string, (Border RowBorder, ProgressBar RowBar, TextBlock RowStatus, StackPanel RowProgressPanel)>(StringComparer.OrdinalIgnoreCase);

        var countText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#38BDF8"),
            VerticalAlignment = VerticalAlignment.Center
        };

        void UpdateSummary()
        {
            int checkedCnt = itemStates.Count(x => x.Check.IsChecked == true);
            long checkedBytes = itemStates.Where(x => x.Check.IsChecked == true).Sum(x => x.Candidate.SizeBytes);
            countText.Text = $"{checkedCnt} / {itemStates.Count} checked · {ToolchainManagerService.FormatBytes(checkedBytes)}";
        }

        Button checkAllBtn = MakeCompactButton("Check All", isPrimary: false);
        checkAllBtn.Click += (_, _) =>
        {
            foreach (var it in itemStates) it.Check.IsChecked = true;
            UpdateSummary();
        };

        Button uncheckAllBtn = MakeCompactButton("Uncheck All", isPrimary: false);
        uncheckAllBtn.Click += (_, _) =>
        {
            foreach (var it in itemStates) it.Check.IsChecked = false;
            UpdateSummary();
        };

        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,6,Auto,*,Auto") };
        Grid.SetColumn(checkAllBtn, 0);
        Grid.SetColumn(uncheckAllBtn, 2);
        Grid.SetColumn(countText, 4);
        toolbar.Children.Add(checkAllBtn);
        toolbar.Children.Add(uncheckAllBtn);
        toolbar.Children.Add(countText);
        ModalBodyPanel.Children.Add(toolbar);

        var listStack = new StackPanel { Spacing = 6 };
        foreach (DiscoveredRomCandidate cand in scan.Candidates)
        {
            var chk = new CheckBox
            {
                IsChecked = true,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            chk.IsCheckedChanged += (_, _) => UpdateSummary();

            var platBox = new ComboBox
            {
                Classes = { "gameDropdown" },
                ItemsSource = new[] { "N64", "PS1", "PS2" },
                SelectedItem = cand.DetectedPlatform.ToUpperInvariant() switch
                {
                    "N64" => "N64",
                    "PS1" => "PS1",
                    _ => "PS2"
                },
                MinWidth = 76,
                MinHeight = 26,
                Padding = new Thickness(8, 2),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };

            var info = new StackPanel { Spacing = 1, Margin = new Thickness(4, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            nameRow.Children.Add(new TextBlock
            {
                Text = cand.RomName,
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush("#F8FAFC")
            });
            if (cand.AlreadyConnected)
            {
                nameRow.Children.Add(MakeChip("Connected", "#0B2018", "#059669", "#6EE7B7"));
            }
            if (cand.CompanionFiles.Count > 0)
            {
                nameRow.Children.Add(MakeChip($"+{cand.CompanionFiles.Count} bin", "#161821", "#2C303D", "#94A3B8"));
            }
            info.Children.Add(nameRow);
            info.Children.Add(new TextBlock
            {
                Text = $"{cand.RelativeDisplayPath}  ·  {ToolchainManagerService.FormatBytes(cand.SizeBytes)}",
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 10.5,
                Foreground = ParseBrush("#64748B"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            Grid.SetColumn(chk, 0);
            Grid.SetColumn(info, 1);
            Grid.SetColumn(platBox, 2);
            rowGrid.Children.Add(chk);
            rowGrid.Children.Add(info);
            rowGrid.Children.Add(platBox);

            var rowBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = ParseBrush("#1A1E2B"),
                Foreground = ParseBrush("#38BDF8")
            };
            var rowStatus = new TextBlock
            {
                Text = "Queued...",
                FontSize = 10.5,
                Foreground = ParseBrush("#94A3B8"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var rowProgressPanel = new StackPanel
            {
                IsVisible = false,
                Spacing = 3,
                Children = { rowBar, rowStatus }
            };

            var rowBody = new StackPanel
            {
                Spacing = 5,
                Children = { rowGrid, rowProgressPanel }
            };

            var rowBorder = new Border
            {
                Background = ParseBrush("#0D0F14"),
                BorderBrush = ParseBrush("#1E2230"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 7),
                Child = rowBody
            };
            listStack.Children.Add(rowBorder);

            itemStates.Add((cand, chk, platBox, rowBorder, rowBar, rowStatus, rowProgressPanel));
            rowProgressMap[NormalizeCandKey(cand.FullPath)] = (rowBorder, rowBar, rowStatus, rowProgressPanel);
        }

        UpdateSummary();

        var scroll = new ScrollViewer
        {
            MaxHeight = 270,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = listStack
        };
        ModalBodyPanel.Children.Add(scroll);

        var progressPanel = new StackPanel { IsVisible = false, Spacing = 5 };
        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = ParseBrush("#1A1E2B"),
            Foreground = ParseBrush("#38BDF8")
        };
        var progressText = new TextBlock
        {
            Text = "",
            FontSize = 11.5,
            Foreground = ParseBrush("#38BDF8"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        progressPanel.Children.Add(progressBar);
        progressPanel.Children.Add(progressText);
        ModalBodyPanel.Children.Add(progressPanel);

        List<DiscoveredRomCandidate> GetSelectedCandidates()
        {
            var list = new List<DiscoveredRomCandidate>();
            foreach (var it in itemStates)
            {
                if (it.Check.IsChecked != true) continue;
                string plat = (it.PlatBox.SelectedItem?.ToString() ?? "PS2").ToLowerInvariant();
                list.Add(new DiscoveredRomCandidate
                {
                    RomName = it.Candidate.RomName,
                    FileName = it.Candidate.FileName,
                    FullPath = it.Candidate.FullPath,
                    RelativeDisplayPath = it.Candidate.RelativeDisplayPath,
                    DetectedPlatform = plat,
                    SizeBytes = it.Candidate.SizeBytes,
                    CompanionFiles = it.Candidate.CompanionFiles,
                    AlreadyConnected = it.Candidate.AlreadyConnected
                });
            }
            return list;
        }

        var cancelBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Cancel" };
        var linkBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Keep in Place (Link)" };
        var copyBtn = new Button { Classes = { "primaryPillBtn" }, Content = "Copy to roms/<console>" };

        cancelBtn.Click += (_, _) =>
        {
            if (_copyCts is not null)
            {
                cancelBtn.IsEnabled = false;
                cancelBtn.Content = "Cancelling...";
                try { _copyCts.Cancel(); } catch { }
            }
            else
            {
                CloseModal();
            }
        };

        async Task RunImportAsync(bool copyToGolem)
        {
            List<DiscoveredRomCandidate> selected = GetSelectedCandidates();
            if (selected.Count == 0)
            {
                progressText.Text = "Select at least one ROM first.";
                progressText.Foreground = ParseBrush("#FCA5A5");
                progressPanel.IsVisible = true;
                return;
            }

            linkBtn.IsEnabled = false;
            copyBtn.IsEnabled = false;
            checkAllBtn.IsEnabled = false;
            uncheckAllBtn.IsEnabled = false;
            foreach (var it in itemStates)
            {
                it.Check.IsEnabled = false;
                it.PlatBox.IsEnabled = false;
                if (it.Check.IsChecked == true)
                {
                    it.RowProgressPanel.IsVisible = true;
                    it.RowBar.Value = 0;
                    it.RowBar.Foreground = ParseBrush("#38BDF8");
                    it.RowStatus.Text = "Queued...";
                    it.RowStatus.Foreground = ParseBrush("#94A3B8");
                }
                else
                {
                    it.RowBorder.Opacity = 0.45;
                }
            }

            progressPanel.IsVisible = true;
            progressBar.Value = 0;
            progressText.Foreground = ParseBrush("#38BDF8");
            progressText.Text = copyToGolem
                ? "Starting copy & code-size estimation..."
                : "Linking ROMs & estimating code sizes...";

            _copyCts = new CancellationTokenSource();
            var prog = new Progress<RomCopyProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    progressBar.Value = p.OverallPercent;
                    progressText.Text = p.Message;

                    if (!string.IsNullOrWhiteSpace(p.ItemKey)
                        && rowProgressMap.TryGetValue(p.ItemKey, out var rowUi))
                    {
                        rowUi.RowProgressPanel.IsVisible = true;
                        rowUi.RowBar.Value = p.ItemPercent;
                        if (!string.IsNullOrWhiteSpace(p.ItemPhase))
                        {
                            rowUi.RowStatus.Text = p.ItemPhase;
                        }
                        if (p.ItemPercent >= 100.0)
                        {
                            rowUi.RowBar.Foreground = ParseBrush("#10B981");
                            rowUi.RowStatus.Foreground = ParseBrush("#34D399");
                        }
                        else
                        {
                            rowUi.RowBar.Foreground = ParseBrush("#38BDF8");
                            rowUi.RowStatus.Foreground = ParseBrush("#93C5FD");
                        }
                    }
                });
            });

            try
            {
                if (copyToGolem)
                {
                    await _registry.CopyRomsIntoGolemAsync(scan.FolderPath, selected, prog, _copyCts.Token);
                }
                else
                {
                    await _registry.LinkRomsInPlaceAsync(scan.FolderPath, selected, prog, _copyCts.Token);
                }
                CloseModal();
                WorkspaceChanged?.Invoke();
            }
            catch (OperationCanceledException)
            {
                progressText.Text = copyToGolem
                    ? "Copy cancelled (source ROMs untouched)."
                    : "Link cancelled.";
                progressText.Foreground = ParseBrush("#FCD34D");
                linkBtn.IsEnabled = true;
                copyBtn.IsEnabled = true;
                checkAllBtn.IsEnabled = true;
                uncheckAllBtn.IsEnabled = true;
                foreach (var it in itemStates)
                {
                    it.Check.IsEnabled = true;
                    it.PlatBox.IsEnabled = true;
                    it.RowBorder.Opacity = 1.0;
                }
                cancelBtn.IsEnabled = true;
                cancelBtn.Content = "Close";
            }
            catch (Exception ex)
            {
                progressText.Text = $"Import failed: {ex.Message}";
                progressText.Foreground = ParseBrush("#FCA5A5");
                linkBtn.IsEnabled = true;
                copyBtn.IsEnabled = true;
                checkAllBtn.IsEnabled = true;
                uncheckAllBtn.IsEnabled = true;
                foreach (var it in itemStates)
                {
                    it.Check.IsEnabled = true;
                    it.PlatBox.IsEnabled = true;
                    it.RowBorder.Opacity = 1.0;
                }
                cancelBtn.IsEnabled = true;
                cancelBtn.Content = "Close";
            }
            finally
            {
                _copyCts?.Dispose();
                _copyCts = null;
            }
        }

        linkBtn.Click += async (_, _) => await RunImportAsync(copyToGolem: false);
        copyBtn.Click += async (_, _) => await RunImportAsync(copyToGolem: true);

        ModalButtonsPanel.Children.Add(cancelBtn);
        ModalButtonsPanel.Children.Add(linkBtn);
        ModalButtonsPanel.Children.Add(copyBtn);
        this.IsVisible = true;
        ModalOverlay.IsVisible = true;
    }

    private void ShowReconnectRomModal(string romId, string title, string? lastPath, string? lastFolder)
    {
        ModalTitleText.Text = $"Reconnect · {title}";
        ModalMessageText.Text = "Golem can no longer find this ROM at its last linked location. Point to its new ROMs folder (batch-reconnects all matching ROMs) or pick the ROM file directly.";
        ModalBodyPanel.Children.Clear();
        ModalButtonsPanel.Children.Clear();

        if (!string.IsNullOrWhiteSpace(lastPath))
        {
            ModalBodyPanel.Children.Add(new Border
            {
                Background = ParseBrush("#0D0F14"),
                BorderBrush = ParseBrush("#1E2230"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(11, 8),
                Child = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "LAST KNOWN LOCATION",
                            FontSize = 9.5,
                            FontWeight = FontWeight.Bold,
                            LetterSpacing = 0.6,
                            Foreground = ParseBrush("#64748B")
                        },
                        new TextBlock
                        {
                            Text = lastPath,
                            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                            FontSize = 11,
                            Foreground = ParseBrush("#FCA5A5"),
                            TextWrapping = TextWrapping.Wrap
                        }
                    }
                }
            });
        }

        var statusTb = new TextBlock
        {
            IsVisible = false,
            FontSize = 11.5,
            Foreground = ParseBrush("#FCA5A5"),
            TextWrapping = TextWrapping.Wrap
        };
        ModalBodyPanel.Children.Add(statusTb);

        var cancelBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Cancel" };
        cancelBtn.Click += (_, _) => CloseModal();

        var pickFolderBtn = new Button { Classes = { "primaryPillBtn" }, Content = "Locate ROMs Folder..." };
        pickFolderBtn.Click += async (_, _) =>
        {
            string? folder = await PickFolderAsync("Locate Moved ROMs Folder", lastFolder);
            if (string.IsNullOrWhiteSpace(folder)) return;
            int count = _registry.ReconnectRomsFromFolder(folder, string.IsNullOrWhiteSpace(romId) ? null : romId);
            if (count == 0 && !string.IsNullOrWhiteSpace(romId))
            {
                statusTb.Text = $"No ROM matching '{title}' was found in {folder}.";
                statusTb.IsVisible = true;
                return;
            }
            CloseModal();
            WorkspaceChanged?.Invoke();
        };

        var pickFileBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Locate ROM File..." };
        pickFileBtn.IsEnabled = !string.IsNullOrWhiteSpace(romId);
        pickFileBtn.Click += async (_, _) =>
        {
            string? file = await PickFileAsync($"Locate {title} ROM", lastFolder);
            if (string.IsNullOrWhiteSpace(file)) return;
            try
            {
                _registry.ReconnectRomFile(romId, file);
                CloseModal();
                WorkspaceChanged?.Invoke();
            }
            catch (Exception ex)
            {
                statusTb.Text = ex.Message;
                statusTb.IsVisible = true;
            }
        };

        ModalButtonsPanel.Children.Add(cancelBtn);
        ModalButtonsPanel.Children.Add(pickFileBtn);
        ModalButtonsPanel.Children.Add(pickFolderBtn);
        this.IsVisible = true;
        ModalOverlay.IsVisible = true;
    }

    private void ShowEmptySmartScanWithSettingsModal(SmartGameFolderScanResult scan)
    {
        ModalTitleText.Text = "No Games Found in Top Folder";
        ModalMessageText.Text =
            $"No console ROMs or PC game executables were found directly in '{scan.FolderPath}', though subfolders exist. Recursive folder searching is currently Off in Settings.";

        ModalBodyPanel.Children.Clear();
        ModalButtonsPanel.Children.Clear();

        Button settingsBtn = MakeCompactButton("Open Settings", isPrimary: true);
        settingsBtn.Click += (_, _) =>
        {
            CloseModal();
            OpenSettingsRequested?.Invoke();
        };

        Button okBtn = MakeCompactButton("OK", isPrimary: false);
        okBtn.Click += (_, _) => CloseModal();

        ModalButtonsPanel.Children.Add(okBtn);
        ModalButtonsPanel.Children.Add(settingsBtn);
        this.IsVisible = true;
        ModalOverlay.IsVisible = true;
    }

    private void ShowSmartCollectionImportModal(SmartGameFolderScanResult scan)
    {
        ModalTitleText.Text = "Connect Game(s) into Golem";
        int totalFound = scan.PcGameCandidates.Count + scan.RomCandidates.Count;
        string recNote = scan.RecursiveUsed ? " (recursive scan)" : "";
        ModalMessageText.Text =
            $"Detected {scan.PcGameCandidates.Count} PC game(s) and {scan.RomCandidates.Count} console ROM(s){recNote} in {scan.FolderPath}. " +
            "Your original files are never modified.";

        ModalBodyPanel.Children.Clear();
        ModalButtonsPanel.Children.Clear();

        var pcItems = new List<(DiscoveredPcGameCandidate Candidate, CheckBox Check, Border RowBorder, ProgressBar RowBar, TextBlock RowStatus, StackPanel RowProgressPanel, string Key)>();
        var romItems = new List<(DiscoveredRomCandidate Candidate, CheckBox Check, ComboBox PlatBox, Border RowBorder, ProgressBar RowBar, TextBlock RowStatus, StackPanel RowProgressPanel, string Key)>();
        var romProgressMap = new Dictionary<string, (Border RowBorder, ProgressBar RowBar, TextBlock RowStatus, StackPanel RowProgressPanel)>(StringComparer.OrdinalIgnoreCase);

        static string NormalizeCandKey(string p)
            => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var countText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#38BDF8"),
            VerticalAlignment = VerticalAlignment.Center
        };

        void UpdateSummary()
        {
            int pcSel = pcItems.Count(x => x.Check.IsChecked == true);
            int romSel = romItems.Count(x => x.Check.IsChecked == true);
            long selBytes = pcItems.Where(x => x.Check.IsChecked == true).Sum(x => x.Candidate.SizeBytes)
                + romItems.Where(x => x.Check.IsChecked == true).Sum(x => x.Candidate.SizeBytes);
            countText.Text = $"{pcSel + romSel} / {totalFound} checked · {ToolchainManagerService.FormatBytes(selBytes)}";
        }

        Button checkAllBtn = MakeCompactButton("Check All", isPrimary: false);
        checkAllBtn.Click += (_, _) =>
        {
            foreach (var it in pcItems) it.Check.IsChecked = true;
            foreach (var it in romItems) it.Check.IsChecked = true;
            UpdateSummary();
        };

        Button uncheckAllBtn = MakeCompactButton("Uncheck All", isPrimary: false);
        uncheckAllBtn.Click += (_, _) =>
        {
            foreach (var it in pcItems) it.Check.IsChecked = false;
            foreach (var it in romItems) it.Check.IsChecked = false;
            UpdateSummary();
        };

        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,6,Auto,*,Auto") };
        Grid.SetColumn(checkAllBtn, 0);
        Grid.SetColumn(uncheckAllBtn, 2);
        Grid.SetColumn(countText, 4);
        toolbar.Children.Add(checkAllBtn);
        toolbar.Children.Add(uncheckAllBtn);
        toolbar.Children.Add(countText);
        ModalBodyPanel.Children.Add(toolbar);

        var listStack = new StackPanel { Spacing = 6 };

        foreach (DiscoveredPcGameCandidate pc in scan.PcGameCandidates)
        {
            var chk = new CheckBox
            {
                IsChecked = true,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            chk.IsCheckedChanged += (_, _) => UpdateSummary();

            var info = new StackPanel { Spacing = 1, Margin = new Thickness(4, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            nameRow.Children.Add(new TextBlock
            {
                Text = pc.Title,
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush("#F8FAFC")
            });
            nameRow.Children.Add(MakeChip("PC", "#0F2419", "#166534", "#4ADE80"));
            if (pc.AlreadyConnected)
            {
                nameRow.Children.Add(MakeChip("Connected", "#0B2018", "#059669", "#6EE7B7"));
            }
            int dllCnt = Math.Max(0, pc.SelectedBinaries.Count - 1);
            info.Children.Add(nameRow);
            info.Children.Add(new TextBlock
            {
                Text = $"{pc.RelativeDisplayPath}  ·  {pc.MainExeRelative} (+{dllCnt} DLL)  ·  {pc.Architecture} · {ToolchainManagerService.FormatBytes(pc.SizeBytes)}",
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 10.5,
                Foreground = ParseBrush("#64748B"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            Grid.SetColumn(chk, 0);
            Grid.SetColumn(info, 1);
            rowGrid.Children.Add(chk);
            rowGrid.Children.Add(info);

            var rowBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = ParseBrush("#1A1E2B"),
                Foreground = ParseBrush("#22C55E")
            };
            var rowStatus = new TextBlock
            {
                Text = "Queued...",
                FontSize = 10.5,
                Foreground = ParseBrush("#94A3B8"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var rowProgressPanel = new StackPanel
            {
                IsVisible = false,
                Spacing = 3,
                Children = { rowBar, rowStatus }
            };

            var rowBorder = new Border
            {
                Background = ParseBrush("#0D0F14"),
                BorderBrush = ParseBrush("#1E2230"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 7),
                Child = new StackPanel { Spacing = 5, Children = { rowGrid, rowProgressPanel } }
            };
            listStack.Children.Add(rowBorder);
            pcItems.Add((pc, chk, rowBorder, rowBar, rowStatus, rowProgressPanel, NormalizeCandKey(pc.InstallDir)));
        }

        foreach (DiscoveredRomCandidate cand in scan.RomCandidates)
        {
            var chk = new CheckBox
            {
                IsChecked = true,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            chk.IsCheckedChanged += (_, _) => UpdateSummary();

            var platBox = new ComboBox
            {
                Classes = { "gameDropdown" },
                ItemsSource = new[] { "N64", "PS1", "PS2" },
                SelectedItem = cand.DetectedPlatform.ToUpperInvariant() switch
                {
                    "N64" => "N64",
                    "PS1" => "PS1",
                    _ => "PS2"
                },
                MinWidth = 76,
                MinHeight = 26,
                Padding = new Thickness(8, 2),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };

            var info = new StackPanel { Spacing = 1, Margin = new Thickness(4, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            nameRow.Children.Add(new TextBlock
            {
                Text = cand.RomName,
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush("#F8FAFC")
            });
            if (cand.AlreadyConnected)
            {
                nameRow.Children.Add(MakeChip("Connected", "#0B2018", "#059669", "#6EE7B7"));
            }
            if (cand.CompanionFiles.Count > 0)
            {
                nameRow.Children.Add(MakeChip($"+{cand.CompanionFiles.Count} bin", "#161821", "#2C303D", "#94A3B8"));
            }
            info.Children.Add(nameRow);
            info.Children.Add(new TextBlock
            {
                Text = $"{cand.RelativeDisplayPath}  ·  {ToolchainManagerService.FormatBytes(cand.SizeBytes)}",
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 10.5,
                Foreground = ParseBrush("#64748B"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            Grid.SetColumn(chk, 0);
            Grid.SetColumn(info, 1);
            Grid.SetColumn(platBox, 2);
            rowGrid.Children.Add(chk);
            rowGrid.Children.Add(info);
            rowGrid.Children.Add(platBox);

            var rowBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = ParseBrush("#1A1E2B"),
                Foreground = ParseBrush("#38BDF8")
            };
            var rowStatus = new TextBlock
            {
                Text = "Queued...",
                FontSize = 10.5,
                Foreground = ParseBrush("#94A3B8"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var rowProgressPanel = new StackPanel
            {
                IsVisible = false,
                Spacing = 3,
                Children = { rowBar, rowStatus }
            };

            var rowBorder = new Border
            {
                Background = ParseBrush("#0D0F14"),
                BorderBrush = ParseBrush("#1E2230"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 7),
                Child = new StackPanel { Spacing = 5, Children = { rowGrid, rowProgressPanel } }
            };
            listStack.Children.Add(rowBorder);

            string candKey = NormalizeCandKey(cand.FullPath);
            romItems.Add((cand, chk, platBox, rowBorder, rowBar, rowStatus, rowProgressPanel, candKey));
            romProgressMap[candKey] = (rowBorder, rowBar, rowStatus, rowProgressPanel);
        }

        UpdateSummary();

        ModalBodyPanel.Children.Add(new ScrollViewer
        {
            MaxHeight = 270,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = listStack
        });

        var progressPanel = new StackPanel { IsVisible = false, Spacing = 5 };
        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = ParseBrush("#1A1E2B"),
            Foreground = ParseBrush("#38BDF8")
        };
        var progressText = new TextBlock
        {
            Text = "",
            FontSize = 11.5,
            Foreground = ParseBrush("#38BDF8"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        progressPanel.Children.Add(progressBar);
        progressPanel.Children.Add(progressText);
        ModalBodyPanel.Children.Add(progressPanel);

        var cancelBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Cancel" };
        Button? linkBtn = null;
        Button? copyBtn = null;

        cancelBtn.Click += (_, _) =>
        {
            if (_copyCts is not null)
            {
                cancelBtn.IsEnabled = false;
                cancelBtn.Content = "Cancelling...";
                try { _copyCts.Cancel(); } catch { }
            }
            else
            {
                CloseModal();
            }
        };

        async Task RunSmartImportAsync(bool copyRomsToGolem)
        {
            var selectedPcs = pcItems.Where(x => x.Check.IsChecked == true).ToList();
            var selectedRoms = romItems.Where(x => x.Check.IsChecked == true).ToList();
            int totalSteps = selectedPcs.Count + selectedRoms.Count;
            if (totalSteps == 0)
            {
                progressText.Text = "Select at least one game first.";
                progressText.Foreground = ParseBrush("#FCA5A5");
                progressPanel.IsVisible = true;
                return;
            }

            if (linkBtn is not null) linkBtn.IsEnabled = false;
            if (copyBtn is not null) copyBtn.IsEnabled = false;
            checkAllBtn.IsEnabled = false;
            uncheckAllBtn.IsEnabled = false;

            foreach (var it in pcItems)
            {
                it.Check.IsEnabled = false;
                if (it.Check.IsChecked == true)
                {
                    it.RowProgressPanel.IsVisible = true;
                    it.RowBar.Value = 0;
                    it.RowBar.Foreground = ParseBrush("#22C55E");
                    it.RowStatus.Text = "Queued...";
                    it.RowStatus.Foreground = ParseBrush("#94A3B8");
                }
                else
                {
                    it.RowBorder.Opacity = 0.45;
                }
            }
            foreach (var it in romItems)
            {
                it.Check.IsEnabled = false;
                it.PlatBox.IsEnabled = false;
                if (it.Check.IsChecked == true)
                {
                    it.RowProgressPanel.IsVisible = true;
                    it.RowBar.Value = 0;
                    it.RowBar.Foreground = ParseBrush("#38BDF8");
                    it.RowStatus.Text = "Queued...";
                    it.RowStatus.Foreground = ParseBrush("#94A3B8");
                }
                else
                {
                    it.RowBorder.Opacity = 0.45;
                }
            }

            progressPanel.IsVisible = true;
            progressBar.Value = 0;
            progressText.Foreground = ParseBrush("#38BDF8");
            progressText.Text = "Connecting selected games into Golem...";

            _copyCts = new CancellationTokenSource();
            int doneCount = 0;
            try
            {
                foreach (var pc in selectedPcs)
                {
                    _copyCts.Token.ThrowIfCancellationRequested();
                    pc.RowBar.Value = 40;
                    pc.RowStatus.Text = "Snapshotting PE binaries & estimating code size...";
                    pc.RowStatus.Foreground = ParseBrush("#86EFAC");
                    progressText.Text = $"Linking PC game {pc.Candidate.Title} ({doneCount + 1}/{totalSteps})...";

                    ConnectedRomEntry entry = await _registry.ConnectPcGameFolderAsync(
                        pc.Candidate.InstallDir,
                        pc.Candidate.Title,
                        pc.Candidate.MainExeRelative,
                        pc.Candidate.SelectedBinaries);

                    doneCount++;
                    pc.RowBar.Value = 100;
                    pc.RowBar.Foreground = ParseBrush("#10B981");
                    pc.RowStatus.Text = entry.EstimatedCodeBytes > 0
                        ? $"Done · ~{ToolchainManagerService.FormatBytes(entry.EstimatedCodeBytes)} code"
                        : "Done";
                    pc.RowStatus.Foreground = ParseBrush("#34D399");
                    progressBar.Value = Math.Clamp(100.0 * doneCount / totalSteps, 0, 100);
                }

                if (selectedRoms.Count > 0)
                {
                    var romCands = selectedRoms.Select(it => new DiscoveredRomCandidate
                    {
                        RomName = it.Candidate.RomName,
                        FileName = it.Candidate.FileName,
                        FullPath = it.Candidate.FullPath,
                        RelativeDisplayPath = it.Candidate.RelativeDisplayPath,
                        DetectedPlatform = (it.PlatBox.SelectedItem?.ToString() ?? "PS2").ToLowerInvariant(),
                        SizeBytes = it.Candidate.SizeBytes,
                        CompanionFiles = it.Candidate.CompanionFiles,
                        AlreadyConnected = it.Candidate.AlreadyConnected
                    }).ToList();

                    double pcShare = 100.0 * selectedPcs.Count / totalSteps;
                    double romShare = 100.0 - pcShare;

                    var prog = new Progress<RomCopyProgress>(p =>
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            progressBar.Value = Math.Clamp(pcShare + romShare * (p.OverallPercent / 100.0), 0, 100);
                            progressText.Text = p.Message;

                            if (!string.IsNullOrWhiteSpace(p.ItemKey)
                                && romProgressMap.TryGetValue(p.ItemKey, out var rowUi))
                            {
                                rowUi.RowProgressPanel.IsVisible = true;
                                rowUi.RowBar.Value = p.ItemPercent;
                                if (!string.IsNullOrWhiteSpace(p.ItemPhase))
                                {
                                    rowUi.RowStatus.Text = p.ItemPhase;
                                }
                                if (p.ItemPercent >= 100.0)
                                {
                                    rowUi.RowBar.Foreground = ParseBrush("#10B981");
                                    rowUi.RowStatus.Foreground = ParseBrush("#34D399");
                                }
                                else
                                {
                                    rowUi.RowBar.Foreground = ParseBrush("#38BDF8");
                                    rowUi.RowStatus.Foreground = ParseBrush("#93C5FD");
                                }
                            }
                        });
                    });

                    if (copyRomsToGolem)
                    {
                        await _registry.CopyRomsIntoGolemAsync(scan.FolderPath, romCands, prog, _copyCts.Token);
                    }
                    else
                    {
                        await _registry.LinkRomsInPlaceAsync(scan.FolderPath, romCands, prog, _copyCts.Token);
                    }
                }

                CloseModal();
                WorkspaceChanged?.Invoke();
            }
            catch (OperationCanceledException)
            {
                progressText.Text = "Import cancelled.";
                progressText.Foreground = ParseBrush("#FCD34D");
                if (linkBtn is not null) linkBtn.IsEnabled = true;
                if (copyBtn is not null) copyBtn.IsEnabled = true;
                checkAllBtn.IsEnabled = true;
                uncheckAllBtn.IsEnabled = true;
                foreach (var it in pcItems) { it.Check.IsEnabled = true; it.RowBorder.Opacity = 1.0; }
                foreach (var it in romItems) { it.Check.IsEnabled = true; it.PlatBox.IsEnabled = true; it.RowBorder.Opacity = 1.0; }
                cancelBtn.IsEnabled = true;
                cancelBtn.Content = "Close";
            }
            catch (Exception ex)
            {
                progressText.Text = $"Import failed: {ex.Message}";
                progressText.Foreground = ParseBrush("#FCA5A5");
                if (linkBtn is not null) linkBtn.IsEnabled = true;
                if (copyBtn is not null) copyBtn.IsEnabled = true;
                checkAllBtn.IsEnabled = true;
                uncheckAllBtn.IsEnabled = true;
                foreach (var it in pcItems) { it.Check.IsEnabled = true; it.RowBorder.Opacity = 1.0; }
                foreach (var it in romItems) { it.Check.IsEnabled = true; it.PlatBox.IsEnabled = true; it.RowBorder.Opacity = 1.0; }
                cancelBtn.IsEnabled = true;
                cancelBtn.Content = "Close";
            }
            finally
            {
                _copyCts?.Dispose();
                _copyCts = null;
            }
        }

        ModalButtonsPanel.Children.Add(cancelBtn);
        if (scan.RomCandidates.Count == 0)
        {
            linkBtn = new Button
            {
                Classes = { "primaryPillBtn" },
                Background = ParseBrush("#14532D"),
                BorderBrush = ParseBrush("#22C55E"),
                Foreground = ParseBrush("#DCFCE7"),
                Content = "Link Selected PC Games"
            };
            linkBtn.Click += async (_, _) => await RunSmartImportAsync(copyRomsToGolem: false);
            ModalButtonsPanel.Children.Add(linkBtn);
        }
        else
        {
            linkBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Keep ROMs in Place (Link)" };
            copyBtn = new Button { Classes = { "primaryPillBtn" }, Content = "Copy ROMs to roms/<console>" };
            linkBtn.Click += async (_, _) => await RunSmartImportAsync(copyRomsToGolem: false);
            copyBtn.Click += async (_, _) => await RunSmartImportAsync(copyRomsToGolem: true);
            ModalButtonsPanel.Children.Add(linkBtn);
            ModalButtonsPanel.Children.Add(copyBtn);
        }

        this.IsVisible = true;
        ModalOverlay.IsVisible = true;
    }

    private void ShowNoticeModal(string title, string message)
    {
        ModalTitleText.Text = title;
        ModalMessageText.Text = message;
        ModalBodyPanel.Children.Clear();
        ModalButtonsPanel.Children.Clear();
        var okBtn = new Button { Classes = { "primaryPillBtn" }, Content = "OK" };
        okBtn.Click += (_, _) => CloseModal();
        ModalButtonsPanel.Children.Add(okBtn);
        this.IsVisible = true;
        ModalOverlay.IsVisible = true;
    }

    private async Task<string?> PickFolderAsync(string title, string? startPath = null)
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

    private async Task<string?> PickFileAsync(string title, string? startPath = null)
    {
        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is null) return null;

        IStorageFolder? suggested = null;
        if (!string.IsNullOrWhiteSpace(startPath) && Directory.Exists(startPath))
        {
            suggested = await top.StorageProvider.TryGetFolderFromPathAsync(startPath);
        }

        IReadOnlyList<IStorageFile> picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = suggested
        });
        return picked.FirstOrDefault()?.TryGetLocalPath();
    }

    private void CloseModal()
    {
        ModalOverlay.IsVisible = false;
        this.IsVisible = false;
        ModalBodyPanel.Children.Clear();
        ModalButtonsPanel.Children.Clear();
    }

    private static Border MakeChip(string text, string bgHex, string bdHex, string fgHex) => new()
    {
        Background = ParseBrush(bgHex),
        BorderBrush = ParseBrush(bdHex),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 1.5),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 9.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush(fgHex)
        }
    };

    private static Button MakeCompactButton(string text, bool isPrimary, bool isDanger = false)
    {
        var btn = new Button
        {
            Classes = { isPrimary ? "primaryPillBtn" : "secondaryPillBtn" },
            Content = text,
            MinHeight = 27,
            Padding = new Thickness(10, 3),
            FontSize = 11
        };
        if (isDanger)
        {
            btn.Background = ParseBrush("#241217");
            btn.BorderBrush = ParseBrush("#991B1B");
            btn.Foreground = ParseBrush("#FCA5A5");
        }
        return btn;
    }

    private static IBrush ParseBrush(string hex, string fallback = "#38BDF8")
    {
        try { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse(fallback)); }
    }
}
